using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Inver.Security;

/// <summary>
/// 逐文件端到端加密信封编解码器，采用 AES-256-GCM 并绑定工程与路径关联数据（AAD），核心路径基于 Span 零多余堆分配。
/// </summary>
public static class SecretEnvelope
{
    /// <summary>
    /// 加密凭据密文文件的固定扩展名。
    /// </summary>
    public const string SECRET_FILE_EXTENSION = ".invsec";

    /// <summary>
    /// 库数据密钥（VDK）的固定字节长度（256-bit）。
    /// </summary>
    public const int VDK_BYTE_LENGTH = 32;

    /// <summary>
    /// AES-GCM 随机数（Nonce）的固定字节长度（96-bit）。
    /// </summary>
    public const int NONCE_BYTE_LENGTH = 12;

    /// <summary>
    /// AES-GCM 认证标签的固定字节长度（128-bit）。
    /// </summary>
    public const int TAG_BYTE_LENGTH = 16;

    /// <summary>
    /// 当前信封二进制格式版本号。
    /// </summary>
    public const ushort CURRENT_VERSION = 1;

    private const int MAGIC_BYTE_LENGTH = 6;
    private const int VERSION_BYTE_LENGTH = 2;
    private const int HEADER_BYTE_LENGTH = MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH + NONCE_BYTE_LENGTH + TAG_BYTE_LENGTH;
    private const int STACK_AAD_BUFFER_LIMIT = 512;

    private static ReadOnlySpan<byte> MagicBytes => "INVSEC"u8;

    /// <summary>
    /// 计算给定明文长度加密为完整 <c>.invsec</c> 信封后的精确字节长度。
    /// </summary>
    /// <param name="plaintextLength">明文字节数。</param>
    /// <returns>完整密文信封字节数。</returns>
    public static int GetEncryptedLength(int plaintextLength)
    {
        if (plaintextLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintextLength), plaintextLength, "明文长度不能为负数。");
        }

        return checked(HEADER_BYTE_LENGTH + plaintextLength);
    }

    /// <summary>
    /// 计算给定完整 <c>.invsec</c> 信封字节数对应的明文字节长度。
    /// </summary>
    /// <param name="envelopeLength">信封总字节数。</param>
    /// <returns>解密后的明文字节数。</returns>
    public static int GetDecryptedLength(int envelopeLength)
    {
        if (envelopeLength < HEADER_BYTE_LENGTH)
        {
            throw new CryptographicException("密文信封长度不足，数据已损坏或格式无效。");
        }

        return envelopeLength - HEADER_BYTE_LENGTH;
    }

    /// <summary>
    /// 零堆分配重载：将明文直接加密并写入调用方提供的目标缓冲区（长度至少为 <see cref="GetEncryptedLength"/>）。
    /// </summary>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="projectId">受管工程 ID（参与 AAD 防跨工程密文替换）。</param>
    /// <param name="secretRelPath">凭据规范化相对路径（参与 AAD 防路径篡改）。</param>
    /// <param name="plaintext">原始明文只读切片。</param>
    /// <param name="destination">目标信封写入缓冲区。</param>
    /// <returns>实际写入的信封总字节数。</returns>
    public static int Encrypt(
        ReadOnlySpan<byte> vdk,
        string projectId,
        string secretRelPath,
        ReadOnlySpan<byte> plaintext,
        Span<byte> destination)
    {
        ValidateKeyLength(vdk);
        int requiredLength = GetEncryptedLength(plaintext.Length);
        if (destination.Length < requiredLength)
        {
            throw new ArgumentException($"目标缓冲区长度不足，至少需要 {requiredLength} 字节。", nameof(destination));
        }

        string aadText = BuildSecretAadString(projectId, secretRelPath);
        return SealWithAadString(vdk, aadText, plaintext, destination[..requiredLength]);
    }

    /// <summary>
    /// 便捷重载：使用库数据密钥与工程路径关联数据加密单份凭据明文，返回完整 <c>.invsec</c> 信封字节数组。
    /// </summary>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="secretRelPath">凭据规范化相对路径。</param>
    /// <param name="plaintext">原始明文字节。</param>
    /// <returns>完整信封密文字节数组。</returns>
    public static byte[] Encrypt(
        ReadOnlySpan<byte> vdk,
        string projectId,
        string secretRelPath,
        ReadOnlySpan<byte> plaintext)
    {
        byte[] output = new byte[GetEncryptedLength(plaintext.Length)];
        _ = Encrypt(vdk, projectId, secretRelPath, plaintext, output);
        return output;
    }

    /// <summary>
    /// 零堆分配重载：解密并认证校验 <c>.invsec</c> 信封字节，直接写入调用方提供的明文缓冲区。
    /// </summary>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="secretRelPath">凭据规范化相对路径。</param>
    /// <param name="envelopeBytes">完整信封密文切片。</param>
    /// <param name="destination">目标明文写入缓冲区（长度至少为 <see cref="GetDecryptedLength"/>）。</param>
    /// <returns>实际写入的明文字节数。</returns>
    public static int Decrypt(
        ReadOnlySpan<byte> vdk,
        string projectId,
        string secretRelPath,
        ReadOnlySpan<byte> envelopeBytes,
        Span<byte> destination)
    {
        ValidateKeyLength(vdk);
        int requiredLength = GetDecryptedLength(envelopeBytes.Length);
        if (destination.Length < requiredLength)
        {
            throw new ArgumentException($"目标明文缓冲区长度不足，至少需要 {requiredLength} 字节。", nameof(destination));
        }

        string aadText = BuildSecretAadString(projectId, secretRelPath);
        return OpenWithAadString(vdk, aadText, envelopeBytes, destination[..requiredLength]);
    }

    /// <summary>
    /// 便捷重载：解密并认证校验 <c>.invsec</c> 信封字节，返回明文字节数组。
    /// </summary>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="secretRelPath">凭据规范化相对路径。</param>
    /// <param name="envelopeBytes">完整信封密文字节。</param>
    /// <returns>认证解密后的原始明文字节数组。</returns>
    public static byte[] Decrypt(
        ReadOnlySpan<byte> vdk,
        string projectId,
        string secretRelPath,
        ReadOnlySpan<byte> envelopeBytes)
    {
        byte[] plaintext = new byte[GetDecryptedLength(envelopeBytes.Length)];
        _ = Decrypt(vdk, projectId, secretRelPath, envelopeBytes, plaintext);
        return plaintext;
    }

    /// <summary>
    /// 在栈缓冲区中将 32 字节目标密钥密封为标准信封并转为 Base64，零临时密文数组分配。
    /// </summary>
    /// <param name="wrappingKey">32 字节包装密钥。</param>
    /// <param name="aadContext">明确标识密钥用途的关联上下文。</param>
    /// <param name="targetKey">待包装密钥字节（32 字节）。</param>
    /// <returns>Base64 编码的加密信封。</returns>
    internal static string WrapKeyToBase64(
        ReadOnlySpan<byte> wrappingKey,
        string aadContext,
        ReadOnlySpan<byte> targetKey)
    {
        ValidateKeyLength(wrappingKey);
        ValidateKeyLength(targetKey);

        Span<byte> sealedBuffer = stackalloc byte[HEADER_BYTE_LENGTH + VDK_BYTE_LENGTH];
        try
        {
            int written = SealWithAadString(wrappingKey, aadContext, targetKey, sealedBuffer);
            return Convert.ToBase64String(sealedBuffer[..written]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sealedBuffer);
        }
    }

    /// <summary>
    /// 使用栈缓冲区解码 Base64 密钥信封并直接解封至目标切片。
    /// </summary>
    /// <param name="wrappingKey">32 字节包装密钥。</param>
    /// <param name="aadContext">加密时使用的相同关联上下文。</param>
    /// <param name="wrappedBase64">Base64 密文信封。</param>
    /// <param name="destination">32 字节目标密钥切片。</param>
    internal static void UnwrapKeyFromBase64(
        ReadOnlySpan<byte> wrappingKey,
        string aadContext,
        string wrappedBase64,
        Span<byte> destination)
    {
        ValidateKeyLength(wrappingKey);
        if (destination.Length != VDK_BYTE_LENGTH)
        {
            throw new ArgumentException($"解封目标缓冲区必须为 {VDK_BYTE_LENGTH} 字节。", nameof(destination));
        }

        Span<byte> envelopeBuffer = stackalloc byte[HEADER_BYTE_LENGTH + VDK_BYTE_LENGTH];
        try
        {
            if (!Convert.TryFromBase64String(wrappedBase64, envelopeBuffer, out int decodedBytes)
                || decodedBytes != HEADER_BYTE_LENGTH + VDK_BYTE_LENGTH)
            {
                throw new CryptographicException("密钥信封 Base64 格式或长度无效。");
            }

            _ = OpenWithAadString(wrappingKey, aadContext, envelopeBuffer[..decodedBytes], destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelopeBuffer);
        }
    }

    private static int SealWithAadString(
        ReadOnlySpan<byte> key,
        string aadText,
        ReadOnlySpan<byte> plaintext,
        Span<byte> destination)
    {
        int maxAadBytes = Encoding.UTF8.GetMaxByteCount(aadText.Length);
        byte[]? rentedAad = null;
        Span<byte> aadBuffer = maxAadBytes <= STACK_AAD_BUFFER_LIMIT
            ? stackalloc byte[STACK_AAD_BUFFER_LIMIT]
            : (rentedAad = ArrayPool<byte>.Shared.Rent(maxAadBytes));

        try
        {
            int aadLen = Encoding.UTF8.GetBytes(aadText, aadBuffer);
            SealCore(key, aadBuffer[..aadLen], plaintext, destination);
            return HEADER_BYTE_LENGTH + plaintext.Length;
        }
        finally
        {
            if (rentedAad is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedAad, clearArray: false);
            }
        }
    }

    private static int OpenWithAadString(
        ReadOnlySpan<byte> key,
        string aadText,
        ReadOnlySpan<byte> envelopeBytes,
        Span<byte> destination)
    {
        int maxAadBytes = Encoding.UTF8.GetMaxByteCount(aadText.Length);
        byte[]? rentedAad = null;
        Span<byte> aadBuffer = maxAadBytes <= STACK_AAD_BUFFER_LIMIT
            ? stackalloc byte[STACK_AAD_BUFFER_LIMIT]
            : (rentedAad = ArrayPool<byte>.Shared.Rent(maxAadBytes));

        try
        {
            int aadLen = Encoding.UTF8.GetBytes(aadText, aadBuffer);
            OpenCore(key, aadBuffer[..aadLen], envelopeBytes, destination);
            return envelopeBytes.Length - HEADER_BYTE_LENGTH;
        }
        finally
        {
            if (rentedAad is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedAad, clearArray: false);
            }
        }
    }

    private static void SealCore(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> plaintext,
        Span<byte> destination)
    {
        MagicBytes.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(MAGIC_BYTE_LENGTH, VERSION_BYTE_LENGTH), CURRENT_VERSION);

        Span<byte> nonce = destination.Slice(MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH, NONCE_BYTE_LENGTH);
        RandomNumberGenerator.Fill(nonce);

        Span<byte> tag = destination.Slice(MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH + NONCE_BYTE_LENGTH, TAG_BYTE_LENGTH);
        Span<byte> ciphertext = destination.Slice(HEADER_BYTE_LENGTH, plaintext.Length);

        using AesGcm aes = new(key, TAG_BYTE_LENGTH);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
    }

    private static void OpenCore(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> envelopeBytes,
        Span<byte> destination)
    {
        if (envelopeBytes.Length < HEADER_BYTE_LENGTH)
        {
            throw new CryptographicException("密文信封长度不足，数据已损坏或格式无效。");
        }

        if (!envelopeBytes[..MAGIC_BYTE_LENGTH].SequenceEqual(MagicBytes))
        {
            throw new CryptographicException("密文信封魔数不匹配，不是有效的 Inver 加密文件。");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(
            envelopeBytes.Slice(MAGIC_BYTE_LENGTH, VERSION_BYTE_LENGTH));
        if (version != CURRENT_VERSION)
        {
            throw new CryptographicException($"不支持的密文信封版本: {version}。");
        }

        ReadOnlySpan<byte> nonce = envelopeBytes.Slice(MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH, NONCE_BYTE_LENGTH);
        ReadOnlySpan<byte> tag = envelopeBytes.Slice(
            MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH + NONCE_BYTE_LENGTH,
            TAG_BYTE_LENGTH);
        ReadOnlySpan<byte> ciphertext = envelopeBytes[HEADER_BYTE_LENGTH..];

        using AesGcm aes = new(key, TAG_BYTE_LENGTH);
        aes.Decrypt(nonce, ciphertext, tag, destination[..ciphertext.Length], aad);
    }

    private static string BuildSecretAadString(string projectId, string secretRelPath)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("工程 ID 不能为空。", nameof(projectId));
        }

        if (string.IsNullOrWhiteSpace(secretRelPath))
        {
            throw new ArgumentException("凭据相对路径不能为空。", nameof(secretRelPath));
        }

        string normalizedRel = secretRelPath.Trim().Replace('\\', '/').ToLowerInvariant();
        return $"inver:v{CURRENT_VERSION}:{projectId.Trim().ToLowerInvariant()}:{normalizedRel}";
    }

    private static void ValidateKeyLength(ReadOnlySpan<byte> key)
    {
        if (key.Length != VDK_BYTE_LENGTH)
        {
            throw new ArgumentException($"加密密钥长度必须为 {VDK_BYTE_LENGTH} 字节。", nameof(key));
        }
    }
}
