using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;

namespace Inver.Security;

/// <summary>
/// 管理单个受管工程的加密凭据密文（<c>secrets/*.invsec</c>）与本机隔离明文区（<c>secrets-plain/</c>），全程复用池化缓冲避免大块临时数组分配。
/// </summary>
public sealed class ProjectSecretManager : IProjectSecretSyncHook
{
    private const int MIN_KNOWN_SECRET_MATCH_LENGTH = 8;
    private const int MIN_HIGH_ENTROPY_VALUE_LENGTH = 16;
    private const int MIN_PEM_BODY_LINE_LENGTH = 24;
    private const int MAX_BARE_SECRET_LINES = 3;
    private const double MIN_HIGH_ENTROPY_BITS = 3.4;
    private const int BINARY_PROBE_BYTES = 2048;
    private const long MAX_KNOWN_SECRET_TEXT_BYTES = 256L * 1024L;

    private static readonly string[] SensitiveFieldKeywords =
    [
        "key",
        "secret",
        "token",
        "pass",
        "pwd",
        "auth",
        "cred",
        "private",
        "jwt",
        "bearer",
        "cookie",
        "cert",
        "sig",
        "salt",
        "dsn",
        "conn",
    ];

    private readonly Func<CancellationToken, Task<VaultMeta>> _metaLoader;
    private readonly IVaultKeyStore _keyStore;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 使用基准库元信息加载器与密钥存储初始化工程凭据管理器。
    /// </summary>
    /// <param name="metaLoader">异步读取当前 <c>vault.meta.json</c> 的委托。</param>
    /// <param name="keyStore">跨平台 VDK 密钥存储。</param>
    /// <param name="localization">可选语言服务。</param>
    public ProjectSecretManager(
        Func<CancellationToken, Task<VaultMeta>> metaLoader,
        IVaultKeyStore keyStore,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(metaLoader);
        ArgumentNullException.ThrowIfNull(keyStore);

        _metaLoader = metaLoader;
        _keyStore = keyStore;
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 添加或更新单份工程凭据：通过池化缓冲区加密落盘至 <c>secrets/</c>，同时直接写出本机隔离明文区并收紧权限。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="secretRelPath">凭据相对名（如 <c>gemini_api_key.txt</c> 或 <c>deploy/token.json</c>）。</param>
    /// <param name="plaintext">明文只读内存切片。</param>
    /// <param name="vdk">已解锁的 32 字节库数据密钥。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>生成的凭据描述对象。</returns>
    public static async Task<SecretDescriptor> AddOrUpdateAsync(
        string worktreePath,
        string projectId,
        string secretRelPath,
        ReadOnlyMemory<byte> plaintext,
        ReadOnlyMemory<byte> vdk,
        CancellationToken cancellationToken = default)
    {
        string normalizedName = NormalizeSecretRelativePath(secretRelPath);
        string cipherPath = ResolveCipherPath(worktreePath, normalizedName);
        string plainPath = ResolvePlainPath(worktreePath, normalizedName);

        int cipherLength = SecretEnvelope.GetEncryptedLength(plaintext.Length);
        byte[] cipherBuffer = ArrayPool<byte>.Shared.Rent(cipherLength);
        try
        {
            int written = SecretEnvelope.Encrypt(
                vdk.Span,
                projectId,
                normalizedName,
                plaintext.Span,
                cipherBuffer.AsSpan(0, cipherLength));

            EnsureParentDirectory(cipherPath, restrictPermissions: false);
            await WriteMemoryToFileAsync(cipherPath, cipherBuffer.AsMemory(0, written), restrictUnixCreateMode: false, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cipherBuffer.AsSpan(0, cipherLength));
            ArrayPool<byte>.Shared.Return(cipherBuffer, clearArray: false);
        }

        EnsureDirectoryRestricted(Path.Combine(worktreePath, ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME));
        EnsureParentDirectory(plainPath, restrictPermissions: true);
        await WriteMemoryToFileAsync(plainPath, plaintext, restrictUnixCreateMode: true, cancellationToken);
        RestrictPlainFilePermissions(plainPath);

        FileInfo cipherInfo = new(cipherPath);
        return new SecretDescriptor
        {
            Name = normalizedName,
            CipherRelativePath = $"{ContextSpaceLayout.SECRETS_DIR_NAME}/{normalizedName}{SecretEnvelope.SECRET_FILE_EXTENSION}",
            LocalPlaintextPath = plainPath,
            CipherSizeBytes = cipherInfo.Length,
            UpdatedAtUtc = cipherInfo.LastWriteTimeUtc,
            IsMaterializedLocally = true,
        };
    }

    /// <summary>
    /// 删除指定工程凭据的密文与本机明文副本。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="secretRelPath">凭据相对名。</param>
    /// <returns>若至少删除了一个文件则返回 <c>true</c>。</returns>
    public static bool Remove(string worktreePath, string secretRelPath)
    {
        string normalizedName = NormalizeSecretRelativePath(secretRelPath);
        string cipherPath = ResolveCipherPath(worktreePath, normalizedName);
        string plainPath = ResolvePlainPath(worktreePath, normalizedName);

        bool deleted = false;
        if (File.Exists(cipherPath))
        {
            File.Delete(cipherPath);
            deleted = true;
        }

        if (File.Exists(plainPath))
        {
            File.Delete(plainPath);
            deleted = true;
        }

        return deleted;
    }

    /// <summary>
    /// 列出指定工程上下文中所有已登记的加密凭据元信息（仅索引与路径，绝不返回明文内容）。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <returns>按名称排序的凭据描述列表。</returns>
    public static IReadOnlyList<SecretDescriptor> ListSecrets(string worktreePath)
    {
        string secretsDir = Path.Combine(worktreePath, ContextSpaceLayout.SECRETS_DIR_NAME);
        if (!Directory.Exists(secretsDir))
        {
            return [];
        }

        List<SecretDescriptor> items = [];
        foreach (string cipherPath in Directory.EnumerateFiles(
            secretsDir,
            "*" + SecretEnvelope.SECRET_FILE_EXTENSION,
            SearchOption.AllDirectories))
        {
            string relInsideSecrets = RelativePathNormalizer.ToRelativePath(secretsDir, cipherPath);
            string logicalName = relInsideSecrets[..^SecretEnvelope.SECRET_FILE_EXTENSION.Length];
            string plainPath = ResolvePlainPath(worktreePath, logicalName);
            FileInfo cipherInfo = new(cipherPath);

            items.Add(new SecretDescriptor
            {
                Name = logicalName,
                CipherRelativePath = $"{ContextSpaceLayout.SECRETS_DIR_NAME}/{relInsideSecrets}",
                LocalPlaintextPath = plainPath,
                CipherSizeBytes = cipherInfo.Length,
                UpdatedAtUtc = cipherInfo.LastWriteTimeUtc,
                IsMaterializedLocally = File.Exists(plainPath),
            });
        }

        items.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return items;
    }

    /// <summary>
    /// 使用指定 VDK 复用池化缓冲将工程 <c>secrets/</c> 下全部密文解密到 <c>secrets-plain/</c>，并清理远端已移除的过期本机明文。
    /// </summary>
    /// <param name="worktreePath">工程上下文工作树根目录。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功解密的文件数量。</returns>
    public static async Task<int> MaterializeAllWithVdkAsync(
        string worktreePath,
        string projectId,
        ReadOnlyMemory<byte> vdk,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SecretDescriptor> descriptors = ListSecrets(worktreePath);
        string plainRoot = Path.Combine(worktreePath, ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME);
        EnsureDirectoryRestricted(plainRoot);

        HashSet<string> validPlainPaths = new(StringComparer.FromComparison(RelativePathNormalizer.PathComparison));
        int count = 0;

        foreach (SecretDescriptor descriptor in descriptors)
        {
            string cipherPath = ContextSpaceLayout.ResolveSafePath(worktreePath, descriptor.CipherRelativePath);
            int cipherLength = checked((int)new FileInfo(cipherPath).Length);
            int plainLength = SecretEnvelope.GetDecryptedLength(cipherLength);

            byte[] cipherBuffer = ArrayPool<byte>.Shared.Rent(cipherLength);
            byte[] plainBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, plainLength));
            try
            {
                await ReadExactFromFileAsync(cipherPath, cipherBuffer.AsMemory(0, cipherLength), cancellationToken);
                int written = SecretEnvelope.Decrypt(
                    vdk.Span,
                    projectId,
                    descriptor.Name,
                    cipherBuffer.AsSpan(0, cipherLength),
                    plainBuffer.AsSpan(0, plainLength));

                EnsureParentDirectory(descriptor.LocalPlaintextPath, restrictPermissions: true);
                await WriteMemoryToFileAsync(
                    descriptor.LocalPlaintextPath,
                    plainBuffer.AsMemory(0, written),
                    restrictUnixCreateMode: true,
                    cancellationToken);
                RestrictPlainFilePermissions(descriptor.LocalPlaintextPath);

                validPlainPaths.Add(Path.GetFullPath(descriptor.LocalPlaintextPath));
                count++;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBuffer.AsSpan(0, plainLength));
                ArrayPool<byte>.Shared.Return(plainBuffer, clearArray: false);
                ArrayPool<byte>.Shared.Return(cipherBuffer, clearArray: false);
            }
        }

        // 清理已从密文库中删除的残留本机明文文件，保持双侧一致。
        if (Directory.Exists(plainRoot))
        {
            foreach (string existingPlain in Directory.EnumerateFiles(plainRoot, "*", SearchOption.AllDirectories))
            {
                string fullExisting = Path.GetFullPath(existingPlain);
                if (!validPlainPaths.Contains(fullExisting))
                {
                    File.Delete(fullExisting);
                }
            }
        }

        return count;
    }

    /// <summary>
    /// 尝试按顺序解析当前已解锁的 VDK：本机密钥存储优先，其次尝试环境变量 <c>INVER_PASSPHRASE</c>。
    /// </summary>
    /// <param name="meta">基准库元信息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功时返回 32 字节 VDK，未解锁返回 <c>null</c>。</returns>
    public async Task<byte[]?> TryResolveUnlockedVdkAsync(VaultMeta meta, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);
        if (!meta.EncryptionEnabled)
        {
            return null;
        }

        byte[]? stored = await _keyStore.TryLoadVdkAsync(meta.VaultId, cancellationToken);
        if (stored is not null)
        {
            return stored;
        }

        string? envPassphrase = Environment.GetEnvironmentVariable(CrossPlatformKeyStore.PASSPHRASE_ENV_VAR);
        if (!string.IsNullOrEmpty(envPassphrase))
        {
            return VaultKeyService.UnlockWithPassphrase(meta, envPassphrase);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<SecretSyncHookResult> MaterializeSecretsAsync(
        string worktreePath,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SecretDescriptor> descriptors = ListSecrets(worktreePath);
        if (descriptors.Count == 0)
        {
            return new SecretSyncHookResult
            {
                Executed = false,
                Locked = false,
                MaterializedCount = 0,
            };
        }

        VaultMeta meta = await _metaLoader(cancellationToken);
        if (!meta.EncryptionEnabled)
        {
            return new SecretSyncHookResult
            {
                Executed = false,
                Locked = true,
                Message = _loc.GetString("secret.hook.encryption_disabled"),
            };
        }

        byte[]? vdk = await TryResolveUnlockedVdkAsync(meta, cancellationToken);
        if (vdk is null)
        {
            return new SecretSyncHookResult
            {
                Executed = false,
                Locked = true,
                Message = _loc.Format("secret.hook.locked", descriptors.Count),
            };
        }

        try
        {
            int count = await MaterializeAllWithVdkAsync(worktreePath, projectId, vdk, cancellationToken);
            return new SecretSyncHookResult
            {
                Executed = true,
                Locked = false,
                MaterializedCount = count,
                Message = _loc.Format("secret.hook.materialized", count),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> LoadKnownPlaintextValuesAsync(
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        string plainRoot = Path.Combine(worktreePath, ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME);
        if (!Directory.Exists(plainRoot))
        {
            return [];
        }

        HashSet<string> values = new(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(plainRoot, "*", SearchOption.AllDirectories))
        {
            FileInfo info = new(filePath);
            if (info.Length == 0 || info.Length > MAX_KNOWN_SECRET_TEXT_BYTES)
            {
                continue;
            }

            if (await IsLikelyBinaryFileAsync(filePath, cancellationToken))
            {
                continue;
            }

            string text = await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
            ExtractKnownSecretValues(text, values);
        }

        return [.. values];
    }

    /// <summary>
    /// 创建并收紧纯本地机密目录权限（供 <c>secrets-plain/</c> 与 <c>secrets-local/</c> 复用）。
    /// </summary>
    /// <param name="directoryPath">目录绝对路径。</param>
    public static void EnsureRestrictedLocalDirectory(string directoryPath) => EnsureDirectoryRestricted(directoryPath);

    /// <summary>
    /// 收紧单个本机明文或本地跳过机密文件的访问权限。
    /// </summary>
    /// <param name="filePath">文件绝对路径。</param>
    public static void RestrictLocalFilePermissions(string filePath) => RestrictPlainFilePermissions(filePath);

    private static void ExtractKnownSecretValues(string content, HashSet<string> values)
    {
        string trimmedAll = content.Trim();
        if (trimmedAll.Length < MIN_KNOWN_SECRET_MATCH_LENGTH)
        {
            return;
        }

        // 1. JSON 结构化文件：仅提取敏感键名或高熵长字符串值，避免将 "enabled": true 等普通字段行当全局密钥。
        if ((trimmedAll.StartsWith('{') && trimmedAll.EndsWith('}'))
            || (trimmedAll.StartsWith('[') && trimmedAll.EndsWith(']')))
        {
            if (TryExtractFromJson(trimmedAll, values))
            {
                return;
            }
        }

        string[] rawLines = trimmedAll.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        List<string> nonEmptyLines = [];
        bool inPemBlock = false;
        bool sawPemBlock = false;

        foreach (string rawLine in rawLines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("-----BEGIN ", StringComparison.Ordinal) && line.Contains("PRIVATE KEY", StringComparison.Ordinal))
            {
                inPemBlock = true;
                sawPemBlock = true;
                continue;
            }

            if (line.StartsWith("-----END ", StringComparison.Ordinal))
            {
                inPemBlock = false;
                continue;
            }

            if (inPemBlock)
            {
                if (line.Length >= MIN_PEM_BODY_LINE_LENGTH)
                {
                    values.Add(line);
                }

                continue;
            }

            nonEmptyLines.Add(line);
        }

        if (sawPemBlock && nonEmptyLines.Count == 0)
        {
            return;
        }

        // 2. 识别键值型文本（.env / INI / YAML）：仅采集敏感键名或高熵值右侧内容。
        bool looksStructuredKeyValue = false;
        foreach (string line in nonEmptyLines)
        {
            if (TrySplitKeyValueLine(line, out string key, out string val))
            {
                looksStructuredKeyValue = true;
                if (ShouldIndexStructuredSecretValue(key, val))
                {
                    values.Add(val);
                }
            }
        }

        if (looksStructuredKeyValue)
        {
            return;
        }

        // 3. 极短裸密钥文件（1~3 行纯 Token/密码文本）：直接采集各行作为精确比对值。
        if (nonEmptyLines.Count <= MAX_BARE_SECRET_LINES)
        {
            foreach (string line in nonEmptyLines)
            {
                if (line.Length >= MIN_KNOWN_SECRET_MATCH_LENGTH)
                {
                    values.Add(line);
                }
            }
        }
    }

    private static bool TryExtractFromJson(string json, HashSet<string> values)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            CollectJsonSecrets(doc.RootElement, currentKey: null, values);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void CollectJsonSecrets(JsonElement element, string? currentKey, HashSet<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    CollectJsonSecrets(prop.Value, prop.Name, values);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectJsonSecrets(item, currentKey, values);
                }

                break;

            case JsonValueKind.String:
                string? text = element.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text) && ShouldIndexStructuredSecretValue(currentKey, text))
                {
                    values.Add(text);
                }

                break;
        }
    }

    private static bool TrySplitKeyValueLine(string line, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;

        int eqIdx = line.IndexOf('=');
        int colonIdx = line.IndexOf(':');
        int sepIdx = eqIdx > 0 && (colonIdx < 0 || eqIdx < colonIdx) ? eqIdx : colonIdx;
        if (sepIdx <= 0 || sepIdx + 1 >= line.Length)
        {
            return false;
        }

        string candidateKey = line[..sepIdx].Trim();
        if (candidateKey.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
        {
            candidateKey = candidateKey["export ".Length..].Trim();
        }

        // 排除 URL 协议前缀（如 https://...）误拆。
        if (candidateKey.Length == 0
            || candidateKey.Contains(' ', StringComparison.Ordinal)
            || string.Equals(candidateKey, "http", StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidateKey, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string candidateVal = line[(sepIdx + 1)..].Trim().Trim('"', '\'');
        key = candidateKey;
        value = candidateVal;
        return true;
    }

    private static bool ShouldIndexStructuredSecretValue(string? key, string value)
    {
        if (value.Length < MIN_KNOWN_SECRET_MATCH_LENGTH)
        {
            return false;
        }

        if (value.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://localhost", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(key))
        {
            foreach (string keyword in SensitiveFieldKeywords)
            {
                if (key.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return value.Length >= MIN_HIGH_ENTROPY_VALUE_LENGTH
            && !value.Contains(' ', StringComparison.Ordinal)
            && SecretLeakScanner.ComputeShannonEntropy(value) >= MIN_HIGH_ENTROPY_BITS;
    }

    private static async Task<bool> IsLikelyBinaryFileAsync(string filePath, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BINARY_PROBE_BYTES);
        try
        {
            await using FileStream stream = new(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: BINARY_PROBE_BYTES,
                useAsync: true);
            int read = await stream.ReadAsync(buffer.AsMemory(0, BINARY_PROBE_BYTES), cancellationToken);
            return buffer.AsSpan(0, read).IndexOf((byte)0) >= 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
        }
    }

    private static async Task WriteMemoryToFileAsync(
        string filePath,
        ReadOnlyMemory<byte> data,
        bool restrictUnixCreateMode,
        CancellationToken cancellationToken)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 4096,
            Options = FileOptions.Asynchronous,
        };
        if (restrictUnixCreateMode && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using FileStream stream = new(filePath, options);
        await stream.WriteAsync(data, cancellationToken);
    }

    private static async Task ReadExactFromFileAsync(
        string filePath,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);
        await stream.ReadExactlyAsync(destination, cancellationToken);
    }

    private static string NormalizeSecretRelativePath(string secretRelPath)
    {
        string normalized = RelativePathNormalizer.NormalizeRelativePath(secretRelPath);
        if (normalized.EndsWith(SecretEnvelope.SECRET_FILE_EXTENSION, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^SecretEnvelope.SECRET_FILE_EXTENSION.Length];
        }

        return normalized;
    }

    private static string ResolveCipherPath(string worktreePath, string normalizedName)
    {
        return ContextSpaceLayout.ResolveSafePath(
            worktreePath,
            $"{ContextSpaceLayout.SECRETS_DIR_NAME}/{normalizedName}{SecretEnvelope.SECRET_FILE_EXTENSION}");
    }

    private static string ResolvePlainPath(string worktreePath, string normalizedName)
    {
        return ContextSpaceLayout.ResolveSafePath(
            worktreePath,
            $"{ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME}/{normalizedName}");
    }

    private static void EnsureParentDirectory(string filePath, bool restrictPermissions)
    {
        string? parent = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(parent))
        {
            return;
        }

        if (restrictPermissions)
        {
            EnsureDirectoryRestricted(parent);
        }
        else
        {
            Directory.CreateDirectory(parent);
        }
    }

    private static void EnsureDirectoryRestricted(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                directoryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else if (OperatingSystem.IsWindows())
        {
            FileAttributes current = File.GetAttributes(directoryPath);
            File.SetAttributes(directoryPath, current | FileAttributes.NotContentIndexed);
        }
    }

    private static void RestrictPlainFilePermissions(string filePath)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        else if (OperatingSystem.IsWindows())
        {
            FileAttributes current = File.GetAttributes(filePath);
            File.SetAttributes(filePath, current | FileAttributes.NotContentIndexed);
        }
    }
}

/// <summary>
/// 面向 CLI、TUI 与 MCP 的加密凭据只读元信息（不包含任何明文内容）。
/// </summary>
public sealed class SecretDescriptor
{
    /// <summary>
    /// 凭据逻辑相对名（例如 <c>gemini_api_key.txt</c>）。
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 密文文件相对工程上下文根目录的路径。
    /// </summary>
    public string CipherRelativePath { get; set; } = string.Empty;

    /// <summary>
    /// 解密后的本机隔离文件绝对路径。
    /// </summary>
    public string LocalPlaintextPath { get; set; } = string.Empty;

    /// <summary>
    /// 密文信封字节大小。
    /// </summary>
    public long CipherSizeBytes { get; set; }

    /// <summary>
    /// 密文最后更新的 UTC 时间。
    /// </summary>
    public DateTimeOffset UpdatedAtUtc { get; set; }

    /// <summary>
    /// 本机隔离区中是否已解密生成明文副本。
    /// </summary>
    public bool IsMaterializedLocally { get; set; }
}
