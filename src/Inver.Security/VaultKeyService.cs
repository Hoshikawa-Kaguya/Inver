using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Inver.Core.Domain;
using Konscious.Security.Cryptography;

namespace Inver.Security;

/// <summary>
/// 负责基准库主口令 Argon2id 派生、库数据密钥（VDK）封装解封、主口令轮换与应急恢复密钥管理。
/// </summary>
public static class VaultKeyService
{
    private const int SALT_BYTE_LENGTH = 16;
    private const int RECOVERY_KEY_GROUP_SIZE = 4;
    private const int RECOVERY_KEY_HEX_LENGTH = SecretEnvelope.VDK_BYTE_LENGTH * 2;

    /// <summary>
    /// 为基准库生成全新库数据密钥（VDK）与应急恢复密钥，并使用主口令封装写入 <see cref="VaultMeta"/>。
    /// </summary>
    /// <param name="existingMeta">现有的基准库元信息（沿用其 VaultId 与创建时间）。</param>
    /// <param name="masterPassphrase">用户设定的主口令。</param>
    /// <param name="kdfOverride">可选的 Argon2id 参数覆盖。</param>
    /// <returns>包含更新后元信息、原始 VDK 与一次性应急恢复密钥的结果。</returns>
    public static VaultKeyCreationResult InitializeEncryption(
        VaultMeta existingMeta,
        string masterPassphrase,
        KdfParameters? kdfOverride = null)
    {
        ArgumentNullException.ThrowIfNull(existingMeta);
        ValidatePassphrase(masterPassphrase);

        string vaultId = string.IsNullOrWhiteSpace(existingMeta.VaultId)
            ? $"vault-{Guid.NewGuid():N}"[..14]
            : existingMeta.VaultId;

        byte[] vdk = new byte[SecretEnvelope.VDK_BYTE_LENGTH];
        RandomNumberGenerator.Fill(vdk);

        Span<byte> recoveryKeyBytes = stackalloc byte[SecretEnvelope.VDK_BYTE_LENGTH];
        Span<byte> salt = stackalloc byte[SALT_BYTE_LENGTH];
        RandomNumberGenerator.Fill(recoveryKeyBytes);
        RandomNumberGenerator.Fill(salt);

        KdfParameters kdf = new()
        {
            Algorithm = KdfParameters.DEFAULT_ALGORITHM,
            MemoryKiB = kdfOverride?.MemoryKiB ?? KdfParameters.DEFAULT_MEMORY_KIB,
            Iterations = kdfOverride?.Iterations ?? KdfParameters.DEFAULT_ITERATIONS,
            Parallelism = kdfOverride?.Parallelism ?? KdfParameters.DEFAULT_PARALLELISM,
            SaltBase64 = Convert.ToBase64String(salt),
        };

        byte[] kek = DeriveKek(masterPassphrase, kdf);
        try
        {
            string wrappedVdk = SecretEnvelope.WrapKeyToBase64(kek, BuildPassphraseAad(vaultId), vdk);
            string recoveryWrappedVdk = SecretEnvelope.WrapKeyToBase64(
                recoveryKeyBytes,
                BuildRecoveryAad(vaultId),
                vdk);

            VaultMeta updatedMeta = new()
            {
                SchemaVersion = VaultMeta.CURRENT_SCHEMA_VERSION,
                VaultId = vaultId,
                EncryptionEnabled = true,
                Kdf = kdf,
                WrappedVdk = wrappedVdk,
                RecoveryWrappedVdk = recoveryWrappedVdk,
                CreatedAtUtc = existingMeta.CreatedAtUtc == default ? DateTimeOffset.UtcNow : existingMeta.CreatedAtUtc,
            };

            return new VaultKeyCreationResult
            {
                UpdatedMeta = updatedMeta,
                RawVdk = vdk,
                RecoveryKey = FormatRecoveryKey(recoveryKeyBytes),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(recoveryKeyBytes);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    /// <summary>
    /// 使用主口令解封基准库数据密钥（VDK）。
    /// </summary>
    /// <param name="meta">基准库元信息。</param>
    /// <param name="masterPassphrase">主口令。</param>
    /// <returns>32 字节原始 VDK。</returns>
    public static byte[] UnlockWithPassphrase(VaultMeta meta, string masterPassphrase)
    {
        ArgumentNullException.ThrowIfNull(meta);
        EnsureEncryptionEnabled(meta);
        ValidatePassphrase(masterPassphrase);

        if (meta.Kdf is null || string.IsNullOrWhiteSpace(meta.WrappedVdk))
        {
            throw new InvalidOperationException("基准库元信息缺少 KDF 参数或密钥封装头。");
        }

        byte[] kek = DeriveKek(masterPassphrase, meta.Kdf);
        byte[] vdk = new byte[SecretEnvelope.VDK_BYTE_LENGTH];
        try
        {
            SecretEnvelope.UnwrapKeyFromBase64(kek, BuildPassphraseAad(meta.VaultId), meta.WrappedVdk, vdk);
            return vdk;
        }
        catch (CryptographicException ex)
        {
            CryptographicOperations.ZeroMemory(vdk);
            throw new CryptographicException("主口令不正确或密钥头校验失败。", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>
    /// 使用离线备份的应急恢复密钥解封基准库数据密钥（VDK）。
    /// </summary>
    /// <param name="meta">基准库元信息。</param>
    /// <param name="recoveryKey">应急恢复密钥文本（允许含连字符与空白）。</param>
    /// <returns>32 字节原始 VDK。</returns>
    public static byte[] UnlockWithRecoveryKey(VaultMeta meta, string recoveryKey)
    {
        ArgumentNullException.ThrowIfNull(meta);
        EnsureEncryptionEnabled(meta);

        if (string.IsNullOrWhiteSpace(meta.RecoveryWrappedVdk))
        {
            throw new InvalidOperationException("当前基准库未配置应急恢复密钥头。");
        }

        Span<byte> recoveryKeyBytes = stackalloc byte[SecretEnvelope.VDK_BYTE_LENGTH];
        ParseRecoveryKeyInto(recoveryKey, recoveryKeyBytes);

        byte[] vdk = new byte[SecretEnvelope.VDK_BYTE_LENGTH];
        try
        {
            SecretEnvelope.UnwrapKeyFromBase64(
                recoveryKeyBytes,
                BuildRecoveryAad(meta.VaultId),
                meta.RecoveryWrappedVdk,
                vdk);
            return vdk;
        }
        catch (CryptographicException ex)
        {
            CryptographicOperations.ZeroMemory(vdk);
            throw new CryptographicException("应急恢复密钥不正确或密钥头校验失败。", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recoveryKeyBytes);
        }
    }

    /// <summary>
    /// 轮换主口令：生成新盐并仅重新封装 VDK 头，不重写任何历史凭据密文文件。
    /// </summary>
    /// <param name="meta">当前基准库元信息。</param>
    /// <param name="rawVdk">已解锁的原始 32 字节 VDK。</param>
    /// <param name="newPassphrase">新主口令。</param>
    /// <returns>更新后的基准库元信息。</returns>
    public static VaultMeta RotatePassphrase(VaultMeta meta, ReadOnlySpan<byte> rawVdk, string newPassphrase)
    {
        ArgumentNullException.ThrowIfNull(meta);
        EnsureEncryptionEnabled(meta);
        ValidatePassphrase(newPassphrase);

        Span<byte> newSalt = stackalloc byte[SALT_BYTE_LENGTH];
        RandomNumberGenerator.Fill(newSalt);

        KdfParameters newKdf = new()
        {
            Algorithm = meta.Kdf?.Algorithm ?? KdfParameters.DEFAULT_ALGORITHM,
            MemoryKiB = meta.Kdf?.MemoryKiB ?? KdfParameters.DEFAULT_MEMORY_KIB,
            Iterations = meta.Kdf?.Iterations ?? KdfParameters.DEFAULT_ITERATIONS,
            Parallelism = meta.Kdf?.Parallelism ?? KdfParameters.DEFAULT_PARALLELISM,
            SaltBase64 = Convert.ToBase64String(newSalt),
        };
        CryptographicOperations.ZeroMemory(newSalt);

        byte[] newKek = DeriveKek(newPassphrase, newKdf);
        try
        {
            string wrappedVdk = SecretEnvelope.WrapKeyToBase64(newKek, BuildPassphraseAad(meta.VaultId), rawVdk);
            return new VaultMeta
            {
                SchemaVersion = meta.SchemaVersion,
                VaultId = meta.VaultId,
                EncryptionEnabled = true,
                Kdf = newKdf,
                WrappedVdk = wrappedVdk,
                RecoveryWrappedVdk = meta.RecoveryWrappedVdk,
                CreatedAtUtc = meta.CreatedAtUtc,
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newKek);
        }
    }

    private static byte[] DeriveKek(string passphrase, KdfParameters kdf)
    {
        // Konscious.Security.Cryptography.Argon2 构造参数与 Salt 仅接受 byte[]，使用后立即在 finally 清零。
        byte[] passwordBytes = Encoding.UTF8.GetBytes(passphrase);
        byte[] saltBytes = Convert.FromBase64String(kdf.SaltBase64);

        try
        {
            using Argon2id argon2 = new(passwordBytes)
            {
                Salt = saltBytes,
                DegreeOfParallelism = Math.Max(1, kdf.Parallelism),
                Iterations = Math.Max(1, kdf.Iterations),
                MemorySize = Math.Max(8, kdf.MemoryKiB),
            };
            return argon2.GetBytes(SecretEnvelope.VDK_BYTE_LENGTH);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(saltBytes);
        }
    }

    private static string FormatRecoveryKey(ReadOnlySpan<byte> keyBytes)
    {
        Span<char> hexChars = stackalloc char[RECOVERY_KEY_HEX_LENGTH];
        _ = Convert.TryToHexString(keyBytes, hexChars, out _);

        int separatorCount = (RECOVERY_KEY_HEX_LENGTH / RECOVERY_KEY_GROUP_SIZE) - 1;
        Span<char> formatted = stackalloc char[RECOVERY_KEY_HEX_LENGTH + separatorCount];
        int dst = 0;

        for (int index = 0; index < RECOVERY_KEY_HEX_LENGTH; index++)
        {
            if (index > 0 && index % RECOVERY_KEY_GROUP_SIZE == 0)
            {
                formatted[dst++] = '-';
            }

            formatted[dst++] = hexChars[index];
        }

        string result = new(formatted);
        hexChars.Clear();
        formatted.Clear();
        return result;
    }

    private static void ParseRecoveryKeyInto(string formattedKey, Span<byte> destination)
    {
        if (string.IsNullOrWhiteSpace(formattedKey))
        {
            throw new ArgumentException("应急恢复密钥不能为空。", nameof(formattedKey));
        }

        Span<char> hexBuffer = stackalloc char[RECOVERY_KEY_HEX_LENGTH];
        int hexLength = 0;
        try
        {
            foreach (char ch in formattedKey)
            {
                if (ch == '-' || char.IsWhiteSpace(ch))
                {
                    continue;
                }

                if (hexLength >= RECOVERY_KEY_HEX_LENGTH)
                {
                    throw new CryptographicException("应急恢复密钥长度无效。");
                }

                hexBuffer[hexLength++] = ch;
            }

            if (hexLength != RECOVERY_KEY_HEX_LENGTH)
            {
                throw new CryptographicException("应急恢复密钥长度无效。");
            }

            OperationStatus status = Convert.FromHexString(hexBuffer, destination, out _, out int bytesWritten);
            if (status != OperationStatus.Done || bytesWritten != SecretEnvelope.VDK_BYTE_LENGTH)
            {
                throw new CryptographicException("应急恢复密钥格式无效。");
            }
        }
        finally
        {
            hexBuffer.Clear();
        }
    }

    private static string BuildPassphraseAad(string vaultId) => $"inver:vdk:passphrase:{vaultId}";

    private static string BuildRecoveryAad(string vaultId) => $"inver:vdk:recovery:{vaultId}";

    private static void ValidatePassphrase(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("主口令不能为空。", nameof(passphrase));
        }
    }

    private static void EnsureEncryptionEnabled(VaultMeta meta)
    {
        if (!meta.EncryptionEnabled)
        {
            throw new InvalidOperationException("当前基准库尚未启用凭据加密。");
        }
    }
}

/// <summary>
/// 基准库首次启用加密时的输出集合。
/// </summary>
public sealed class VaultKeyCreationResult
{
    /// <summary>
    /// 写入了 KDF 参数与 VDK 封装头的最新基准库元信息。
    /// </summary>
    public VaultMeta UpdatedMeta { get; set; } = new();

    /// <summary>
    /// 刚生成的 32 字节原始库数据密钥（应尽快写入密钥链并在使用后清零）。
    /// </summary>
    public byte[] RawVdk { get; set; } = [];

    /// <summary>
    /// 供开发者离线抄写备份的一次性应急恢复密钥。
    /// </summary>
    public string RecoveryKey { get; set; } = string.Empty;
}
