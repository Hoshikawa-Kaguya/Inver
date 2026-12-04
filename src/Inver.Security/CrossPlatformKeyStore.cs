using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Inver.Security;

/// <summary>
/// 跨平台基准库密钥存储实现：优先使用操作系统原生密钥链，并在无头环境提供受限权限文件退路。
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

    private readonly string _vaultRoot;
    private readonly bool _allowHeadlessFileFallback;
    private readonly bool _forceFileFallback;

    /// <summary>
    /// 初始化跨平台密钥存储。
    /// </summary>
    /// <param name="vaultRoot">本机基准库根目录（用于无头降级文件定位）。</param>
    /// <param name="allowHeadlessFileFallback">当操作系统密钥链不可用时是否允许使用受限权限本地密钥文件退路。</param>
    /// <param name="forceFileFallback">是否强制仅使用本地文件退路（主要用于隔离测试或受限无头服务器）。</param>
    public CrossPlatformKeyStore(
        string vaultRoot,
        bool allowHeadlessFileFallback = true,
        bool forceFileFallback = false)
    {
        if (string.IsNullOrWhiteSpace(vaultRoot))
        {
            throw new ArgumentException("基准库根目录不能为空。", nameof(vaultRoot));
        }

        _vaultRoot = Path.GetFullPath(vaultRoot);
        _allowHeadlessFileFallback = allowHeadlessFileFallback;
        _forceFileFallback = forceFileFallback;
    }

    /// <inheritdoc />
    public KeyStoreStatus GetStatus()
    {
        if (!_forceFileFallback)
        {
            if (OperatingSystem.IsWindows())
            {
                return new KeyStoreStatus
                {
                    BackendName = "Windows Credential Manager",
                    IsOsKeyring = true,
                    IsAvailable = true,
                    SecurityNote = "原生系统凭据管理器托管（当前用户加密保护）",
                };
            }

            if (OperatingSystem.IsMacOS())
            {
                return new KeyStoreStatus
                {
                    BackendName = "macOS Keychain",
                    IsOsKeyring = true,
                    IsAvailable = true,
                    SecurityNote = "原生系统钥匙串托管",
                };
            }

            if (OperatingSystem.IsLinux() && IsLinuxSecretToolAvailable())
            {
                return new KeyStoreStatus
                {
                    BackendName = "Linux Secret Service (libsecret)",
                    IsOsKeyring = true,
                    IsAvailable = true,
                    SecurityNote = "桌面密钥环托管",
                };
            }
        }

        if (_allowHeadlessFileFallback || _forceFileFallback)
        {
            return new KeyStoreStatus
            {
                BackendName = "本地受限密钥文件降级",
                IsOsKeyring = false,
                IsAvailable = true,
                SecurityNote = "无桌面密钥链降级模式：仅当前用户可读权限文件（也可通过 INVER_PASSPHRASE 环境变量解锁）",
            };
        }

        return new KeyStoreStatus
        {
            BackendName = "未启用持久化密钥托管",
            IsOsKeyring = false,
            IsAvailable = false,
            SecurityNote = "请通过 INVER_PASSPHRASE 环境变量或交互输入主口令解锁",
        };
    }

    /// <inheritdoc />
    public async Task<byte[]?> TryLoadVdkAsync(string vaultId, CancellationToken cancellationToken = default)
    {
        ValidateVaultId(vaultId);

        if (!_forceFileFallback)
        {
            if (OperatingSystem.IsWindows())
            {
                byte[]? winVdk = WindowsCredentialInterop.Read(BuildTargetName(vaultId));
                if (winVdk is not null)
                {
                    return winVdk;
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                byte[]? macVdk = await ReadFromMacKeychainAsync(vaultId, cancellationToken);
                if (macVdk is not null)
                {
                    return macVdk;
                }
            }
            else if (OperatingSystem.IsLinux() && IsLinuxSecretToolAvailable())
            {
                byte[]? linuxVdk = await ReadFromLinuxSecretToolAsync(vaultId, cancellationToken);
                if (linuxVdk is not null)
                {
                    return linuxVdk;
                }
            }
        }

        if (_allowHeadlessFileFallback || _forceFileFallback)
        {
            return await ReadFallbackFileAsync(vaultId, cancellationToken);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SaveVdkAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken = default)
    {
        ValidateVaultId(vaultId);
        ArgumentNullException.ThrowIfNull(vdk);
        if (vdk.Length != SecretEnvelope.VDK_BYTE_LENGTH)
        {
            throw new ArgumentException($"VDK 长度必须为 {SecretEnvelope.VDK_BYTE_LENGTH} 字节。", nameof(vdk));
        }

        if (!_forceFileFallback)
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsCredentialInterop.Write(BuildTargetName(vaultId), vdk);
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                await WriteToMacKeychainAsync(vaultId, vdk, cancellationToken);
                return;
            }

            if (OperatingSystem.IsLinux() && IsLinuxSecretToolAvailable())
            {
                await WriteToLinuxSecretToolAsync(vaultId, vdk, cancellationToken);
                return;
            }
        }

        if (_allowHeadlessFileFallback || _forceFileFallback)
        {
            await WriteFallbackFileAsync(vaultId, vdk, cancellationToken);
            return;
        }

        throw new InvalidOperationException("当前环境无可用操作系统密钥链，且未启用本地受限文件降级。");
    }

    /// <inheritdoc />
    public async Task DeleteVdkAsync(string vaultId, CancellationToken cancellationToken = default)
    {
        ValidateVaultId(vaultId);

        if (!_forceFileFallback)
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsCredentialInterop.Delete(BuildTargetName(vaultId));
            }
            else if (OperatingSystem.IsMacOS())
            {
                await RunToolAsync(
                    "security",
                    ["delete-generic-password", "-s", SERVICE_NAME, "-a", vaultId],
                    standardInput: null,
                    cancellationToken);
            }
            else if (OperatingSystem.IsLinux() && IsLinuxSecretToolAvailable())
            {
                await RunToolAsync(
                    "secret-tool",
                    ["clear", "service", SERVICE_NAME, "vault", vaultId],
                    standardInput: null,
                    cancellationToken);
            }
        }

        string fallbackPath = GetFallbackFilePath(vaultId);
        if (File.Exists(fallbackPath))
        {
            File.Delete(fallbackPath);
        }
    }

    private async Task<byte[]?> ReadFallbackFileAsync(string vaultId, CancellationToken cancellationToken)
    {
        string path = GetFallbackFilePath(vaultId);
        if (!File.Exists(path))
        {
            return null;
        }

        string base64 = (await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken)).Trim();
        if (string.IsNullOrEmpty(base64))
        {
            return null;
        }

        byte[] decoded = Convert.FromBase64String(base64);
        return decoded.Length == SecretEnvelope.VDK_BYTE_LENGTH ? decoded : null;
    }

    private async Task WriteFallbackFileAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_vaultRoot);
        string path = GetFallbackFilePath(vaultId);
        string base64 = Convert.ToBase64String(vdk) + "\n";

        await File.WriteAllTextAsync(path, base64, new UTF8Encoding(false), cancellationToken);
        RestrictFilePermissions(path);
    }

    private string GetFallbackFilePath(string vaultId)
    {
        return Path.Combine(_vaultRoot, $"{vaultId}{FALLBACK_KEY_FILE_NAME}");
    }

    private static string BuildTargetName(string vaultId) => TARGET_PREFIX + vaultId;

    private static void ValidateVaultId(string vaultId)
    {
        if (string.IsNullOrWhiteSpace(vaultId))
        {
            throw new ArgumentException("基准库 ID 不能为空。", nameof(vaultId));
        }
    }

    private static void RestrictFilePermissions(string filePath)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        else if (OperatingSystem.IsWindows())
        {
            FileAttributes current = File.GetAttributes(filePath);
            File.SetAttributes(filePath, current | FileAttributes.Hidden | FileAttributes.NotContentIndexed);
        }
    }

    private static bool IsLinuxSecretToolAvailable()
    {
        bool hasDesktopSession = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"));
        if (!hasDesktopSession)
        {
            return false;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir.Trim(), "secret-tool")))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<byte[]?> ReadFromMacKeychainAsync(string vaultId, CancellationToken cancellationToken)
    {
        (int exitCode, string stdout) = await RunToolAsync(
            "security",
            ["find-generic-password", "-s", SERVICE_NAME, "-a", vaultId, "-w"],
            standardInput: null,
            cancellationToken);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        byte[] bytes = Convert.FromBase64String(stdout.Trim());
        return bytes.Length == SecretEnvelope.VDK_BYTE_LENGTH ? bytes : null;
    }

    private static async Task WriteToMacKeychainAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
    {
        string base64 = Convert.ToBase64String(vdk);
        (int exitCode, _) = await RunToolAsync(
            "security",
            ["add-generic-password", "-U", "-s", SERVICE_NAME, "-a", vaultId, "-w", base64],
            standardInput: null,
            cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"写入 macOS Keychain 失败（exit={exitCode}）。");
        }
    }

    private static async Task<byte[]?> ReadFromLinuxSecretToolAsync(string vaultId, CancellationToken cancellationToken)
    {
        (int exitCode, string stdout) = await RunToolAsync(
            "secret-tool",
            ["lookup", "service", SERVICE_NAME, "vault", vaultId],
            standardInput: null,
            cancellationToken);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        byte[] bytes = Convert.FromBase64String(stdout.Trim());
        return bytes.Length == SecretEnvelope.VDK_BYTE_LENGTH ? bytes : null;
    }

    private static async Task WriteToLinuxSecretToolAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken)
    {
        string base64 = Convert.ToBase64String(vdk);
        (int exitCode, _) = await RunToolAsync(
            "secret-tool",
            ["store", $"--label=Inver Vault {vaultId}", "service", SERVICE_NAME, "vault", vaultId],
            standardInput: base64,
            cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"写入 Linux Secret Service 失败（exit={exitCode}）。");
        }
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
                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
                {
                    return null;
                }

                byte[] blob = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, blob, 0, (int)credential.CredentialBlobSize);
                return blob.Length == SecretEnvelope.VDK_BYTE_LENGTH ? blob : null;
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
