using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Inver.Core.Configuration;
using Inver.Core.Localization;

namespace Inver.Security;

/// <summary>
/// 跨平台基准库密钥存储实现：在构造期解析平台原生密钥链后端，并在无头环境提供受限权限文件退路。
/// </summary>
public sealed class CrossPlatformKeyStore : IVaultKeyStore
{
    /// <summary>
    /// 无头环境临时传入主口令的环境变量名。
    /// </summary>
    public const string PASSPHRASE_ENV_VAR = "INVER_PASSPHRASE";

    private const string TARGET_PREFIX = "Inver:VaultKey:";
    private const string SERVICE_NAME = "InverVaultKey";
    private const string FALLBACK_KEY_FILE_NAME = ".vdk.key";

    private readonly IKeyStoreBackend _primaryBackend;
    private readonly FallbackFileBackend? _fallbackBackend;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化跨平台密钥存储。
    /// </summary>
    /// <param name="vaultRoot">本机基准库根目录（用于无头降级文件定位）。</param>
    /// <param name="allowHeadlessFileFallback">当操作系统密钥链不可用时是否允许使用受限权限本地密钥文件退路。</param>
    /// <param name="forceFileFallback">是否强制仅使用本地文件退路（主要用于隔离测试或受限无头服务器）。</param>
    /// <param name="localization">可选语言服务。</param>
    public CrossPlatformKeyStore(
        string vaultRoot,
        bool allowHeadlessFileFallback = true,
        bool forceFileFallback = false,
        ILocalizationService? localization = null)
    {
        if (string.IsNullOrWhiteSpace(vaultRoot))
        {
            throw new ArgumentException("基准库根目录不能为空。", nameof(vaultRoot));
        }

        _loc = localization ?? LocalizationService.Default;
        string normalizedVaultRoot = Path.GetFullPath(vaultRoot);
        FallbackFileBackend? fileBackend = allowHeadlessFileFallback || forceFileFallback
            ? new FallbackFileBackend(normalizedVaultRoot, _loc)
            : null;

        IKeyStoreBackend? osBackend = forceFileFallback ? null : TryCreateOsKeyringBackend(_loc);
        _primaryBackend = osBackend ?? (IKeyStoreBackend?)fileBackend ?? new UnavailableKeyringBackend(_loc);
        _fallbackBackend = osBackend is not null ? fileBackend : null;
    }

    /// <inheritdoc />
    public KeyStoreStatus GetStatus() => _primaryBackend.Status;

    /// <inheritdoc />
    public async Task<byte[]?> TryLoadVdkAsync(string vaultId, CancellationToken cancellationToken = default)
    {
        ValidateVaultId(vaultId);

        byte[]? primary = await _primaryBackend.TryLoadAsync(vaultId, cancellationToken);
        if (primary is not null || _fallbackBackend is null)
        {
            return primary;
        }

        return await _fallbackBackend.TryLoadAsync(vaultId, cancellationToken);
    }

    /// <inheritdoc />
    public Task SaveVdkAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken = default)
    {
        ValidateVaultId(vaultId);
        ArgumentNullException.ThrowIfNull(vdk);
        if (vdk.Length != SecretEnvelope.VDK_BYTE_LENGTH)
        {
            throw new ArgumentException($"VDK 长度必须为 {SecretEnvelope.VDK_BYTE_LENGTH} 字节。", nameof(vdk));
        }

        return _primaryBackend.SaveAsync(vaultId, vdk, cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteVdkAsync(string vaultId, CancellationToken cancellationToken = default)
    {
        ValidateVaultId(vaultId);
        await _primaryBackend.DeleteAsync(vaultId, cancellationToken);

        if (_fallbackBackend is not null)
        {
            await _fallbackBackend.DeleteAsync(vaultId, cancellationToken);
        }
    }

    private static IKeyStoreBackend? TryCreateOsKeyringBackend(ILocalizationService loc)
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsKeyringBackend(loc);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacKeychainBackend(loc);
        }

        if (OperatingSystem.IsLinux() && IsLinuxSecretToolAvailable())
        {
            return new LinuxSecretToolBackend(loc);
        }

        return null;
    }

    private static void ValidateVaultId(string vaultId)
    {
        if (string.IsNullOrWhiteSpace(vaultId))
        {
            throw new ArgumentException("基准库 ID 不能为空。", nameof(vaultId));
        }
    }

    private static bool IsLinuxSecretToolAvailable()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            return false;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        return pathEnv
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir.Trim(), "secret-tool")));
    }

    private static async Task<(int ExitCode, string StandardOutput)> RunToolAsync(
        string fileName,
        IReadOnlyList<string> args,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            CreateNoWindow = true,
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process process = new()
        {
            StartInfo = startInfo,
        };

        if (!process.Start())
        {
            return (-1, string.Empty);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(cancellationToken);
        string stdout = await stdoutTask;
        _ = await stderrTask;
        return (process.ExitCode, stdout);
    }

    private static byte[]? DecodeVdkBase64(string rawBase64)
    {
        string trimmed = rawBase64.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        Span<byte> decoded = stackalloc byte[SecretEnvelope.VDK_BYTE_LENGTH];
        try
        {
            if (!Convert.TryFromBase64String(trimmed, decoded, out int bytesWritten)
                || bytesWritten != SecretEnvelope.VDK_BYTE_LENGTH)
            {
                return null;
            }

            return decoded.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    private interface IKeyStoreBackend
    {
        KeyStoreStatus Status { get; }

        Task<byte[]?> TryLoadAsync(string vaultId, CancellationToken cancellationToken);

        Task SaveAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken);

        Task DeleteAsync(string vaultId, CancellationToken cancellationToken);
    }

    private sealed class WindowsKeyringBackend : IKeyStoreBackend
    {
        private readonly ILocalizationService _loc;

        public WindowsKeyringBackend(ILocalizationService loc)
        {
            _loc = loc;
        }

        public KeyStoreStatus Status => new()
        {
            BackendName = "Windows Credential Manager",
            IsOsKeyring = true,
            IsAvailable = true,
            SecurityNote = _loc.GetString("secret.keystore.windows.note"),
        };

        public Task<byte[]?> TryLoadAsync(string vaultId, CancellationToken cancellationToken)
        {
            return Task.FromResult(WindowsCredentialInterop.Read(TARGET_PREFIX + vaultId));
        }

        public Task SaveAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
        {
            WindowsCredentialInterop.Write(TARGET_PREFIX + vaultId, vdk);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string vaultId, CancellationToken cancellationToken)
        {
            WindowsCredentialInterop.Delete(TARGET_PREFIX + vaultId);
            return Task.CompletedTask;
        }
    }

    private sealed class MacKeychainBackend : IKeyStoreBackend
    {
        private readonly ILocalizationService _loc;

        public MacKeychainBackend(ILocalizationService loc)
        {
            _loc = loc;
        }

        public KeyStoreStatus Status => new()
        {
            BackendName = "macOS Keychain",
            IsOsKeyring = true,
            IsAvailable = true,
            SecurityNote = _loc.GetString("secret.keystore.macos.note"),
        };

        public async Task<byte[]?> TryLoadAsync(string vaultId, CancellationToken cancellationToken)
        {
            (int exitCode, string stdout) = await RunToolAsync(
                "security",
                ["find-generic-password", "-s", SERVICE_NAME, "-a", vaultId, "-w"],
                standardInput: null,
                cancellationToken);
            return exitCode == 0 ? DecodeVdkBase64(stdout) : null;
        }

        public async Task SaveAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
        {
            // 通过 security -i 标准输入传入凭据，避免将 VDK 暴露在进程命令行参数（ps / 审计日志）中。
            string escapedVaultId = vaultId.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
            string stdinScript = $"add-generic-password -U -s \"{SERVICE_NAME}\" -a \"{escapedVaultId}\" -w \"{Convert.ToBase64String(vdk)}\"\n";
            (int exitCode, _) = await RunToolAsync(
                "security",
                ["-i"],
                standardInput: stdinScript,
                cancellationToken);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"写入 macOS Keychain 失败（exit={exitCode}）。");
            }
        }

        public async Task DeleteAsync(string vaultId, CancellationToken cancellationToken)
        {
            _ = await RunToolAsync(
                "security",
                ["delete-generic-password", "-s", SERVICE_NAME, "-a", vaultId],
                standardInput: null,
                cancellationToken);
        }
    }

    private sealed class LinuxSecretToolBackend : IKeyStoreBackend
    {
        private readonly ILocalizationService _loc;

        public LinuxSecretToolBackend(ILocalizationService loc)
        {
            _loc = loc;
        }

        public KeyStoreStatus Status => new()
        {
            BackendName = "Linux Secret Service (libsecret)",
            IsOsKeyring = true,
            IsAvailable = true,
            SecurityNote = _loc.GetString("secret.keystore.linux.note"),
        };

        public async Task<byte[]?> TryLoadAsync(string vaultId, CancellationToken cancellationToken)
        {
            (int exitCode, string stdout) = await RunToolAsync(
                "secret-tool",
                ["lookup", "service", SERVICE_NAME, "vault", vaultId],
                standardInput: null,
                cancellationToken);
            return exitCode == 0 ? DecodeVdkBase64(stdout) : null;
        }

        public async Task SaveAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
        {
            (int exitCode, _) = await RunToolAsync(
                "secret-tool",
                ["store", $"--label=Inver Vault {vaultId}", "service", SERVICE_NAME, "vault", vaultId],
                standardInput: Convert.ToBase64String(vdk),
                cancellationToken);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"写入 Linux Secret Service 失败（exit={exitCode}）。");
            }
        }

        public async Task DeleteAsync(string vaultId, CancellationToken cancellationToken)
        {
            _ = await RunToolAsync(
                "secret-tool",
                ["clear", "service", SERVICE_NAME, "vault", vaultId],
                standardInput: null,
                cancellationToken);
        }
    }

    private sealed class FallbackFileBackend : IKeyStoreBackend
    {
        private readonly string _vaultRoot;
        private readonly ILocalizationService _loc;

        public FallbackFileBackend(string vaultRoot, ILocalizationService loc)
        {
            _vaultRoot = vaultRoot;
            _loc = loc;
        }

        public KeyStoreStatus Status => new()
        {
            BackendName = _loc.GetString("secret.keystore.fallback.name"),
            IsOsKeyring = false,
            IsAvailable = true,
            SecurityNote = _loc.GetString("secret.keystore.fallback.note"),
        };

        public async Task<byte[]?> TryLoadAsync(string vaultId, CancellationToken cancellationToken)
        {
            string path = GetFilePath(vaultId);
            if (!File.Exists(path))
            {
                return null;
            }

            string text = await File.ReadAllTextAsync(path, InverFileStore.Utf8NoBom, cancellationToken);
            return DecodeVdkBase64(text);
        }

        public async Task SaveAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_vaultRoot);
            string path = GetFilePath(vaultId);
            byte[] encoded = InverFileStore.Utf8NoBom.GetBytes(Convert.ToBase64String(vdk) + "\n");
            try
            {
                FileStreamOptions options = new()
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                };
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                await using FileStream stream = new(path, options);
                await stream.WriteAsync(encoded, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encoded);
            }

            RestrictFilePermissions(path);
        }

        public Task DeleteAsync(string vaultId, CancellationToken cancellationToken)
        {
            string path = GetFilePath(vaultId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return Task.CompletedTask;
        }

        private string GetFilePath(string vaultId) => Path.Combine(_vaultRoot, $"{vaultId}{FALLBACK_KEY_FILE_NAME}");

        private static void RestrictFilePermissions(string filePath)
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                FileAttributes current = File.GetAttributes(filePath);
                File.SetAttributes(filePath, current | FileAttributes.Hidden | FileAttributes.NotContentIndexed);
            }
        }
    }

    private sealed class UnavailableKeyringBackend : IKeyStoreBackend
    {
        private readonly ILocalizationService _loc;

        public UnavailableKeyringBackend(ILocalizationService loc)
        {
            _loc = loc;
        }

        public KeyStoreStatus Status => new()
        {
            BackendName = _loc.GetString("secret.keystore.unavailable.name"),
            IsOsKeyring = false,
            IsAvailable = false,
            SecurityNote = _loc.GetString("secret.keystore.unavailable.note"),
        };

        public Task<byte[]?> TryLoadAsync(string vaultId, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(null);

        public Task SaveAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("当前环境无可用操作系统密钥链，且未启用本地受限文件降级。");

        public Task DeleteAsync(string vaultId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static class WindowsCredentialInterop
    {
        private const uint CRED_TYPE_GENERIC = 1;
        private const uint CRED_PERSIST_LOCAL_MACHINE = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NativeCredential
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string? Comment;
            public long LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string? UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredWrite(ref NativeCredential userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredDelete(string target, uint type, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void CredFree(IntPtr buffer);

        public static byte[]? Read(string targetName)
        {
            if (!CredRead(targetName, CRED_TYPE_GENERIC, 0, out IntPtr credPtr) || credPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                NativeCredential credential = Marshal.PtrToStructure<NativeCredential>(credPtr);
                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize != SecretEnvelope.VDK_BYTE_LENGTH)
                {
                    return null;
                }

                byte[] blob = new byte[SecretEnvelope.VDK_BYTE_LENGTH];
                Marshal.Copy(credential.CredentialBlob, blob, 0, SecretEnvelope.VDK_BYTE_LENGTH);
                return blob;
            }
            finally
            {
                CredFree(credPtr);
            }
        }

        public static void Write(string targetName, byte[] vdk)
        {
            IntPtr blobPtr = Marshal.AllocHGlobal(vdk.Length);
            try
            {
                Marshal.Copy(vdk, 0, blobPtr, vdk.Length);
                NativeCredential credential = new()
                {
                    Type = CRED_TYPE_GENERIC,
                    TargetName = targetName,
                    Comment = "Inver Vault Data Key",
                    CredentialBlobSize = (uint)vdk.Length,
                    CredentialBlob = blobPtr,
                    Persist = CRED_PERSIST_LOCAL_MACHINE,
                    UserName = Environment.UserName,
                };

                if (!CredWrite(ref credential, 0))
                {
                    int win32Error = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"写入 Windows Credential Manager 失败（Win32Error={win32Error}）。");
                }
            }
            finally
            {
                for (int offset = 0; offset < vdk.Length; offset++)
                {
                    Marshal.WriteByte(blobPtr, offset, 0);
                }

                Marshal.FreeHGlobal(blobPtr);
            }
        }

        public static void Delete(string targetName)
        {
            _ = CredDelete(targetName, CRED_TYPE_GENERIC, 0);
        }
    }
}
