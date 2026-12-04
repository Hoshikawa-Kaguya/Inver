using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Inver.Security;

/// <summary>
/// 逐文件端到端加密信封编解码器，采用 AES-256-GCM 并绑定工程与路径关联数据（AAD）。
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
    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("INVSEC");

    /// <summary>
    /// 使用库数据密钥与工程路径关联数据加密单份凭据明文，输出自描述 <c>.invsec</c> 信封字节。
    /// </summary>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="projectId">受管工程 ID（参与 AAD 防跨工程密文替换）。</param>
    /// <param name="secretRelPath">凭据规范化相对路径（参与 AAD 防路径篡改）。</param>
    /// <param name="plaintext">原始明文字节。</param>
    /// <returns>完整信封密文字节数组。</returns>
    public static byte[] Encrypt(
        ReadOnlySpan<byte> vdk,
        string projectId,
        string secretRelPath,
        ReadOnlySpan<byte> plaintext)
    {
        ValidateKeyLength(vdk);
        byte[] aad = BuildSecretAad(projectId, secretRelPath);
        return SealWithAad(vdk, aad, plaintext);
    }

    /// <summary>
    /// 解密并认证校验 <c>.invsec</c> 信封字节；若密文、版本或关联数据被篡改将抛出 <see cref="CryptographicException"/>。
    /// </summary>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="secretRelPath">凭据规范化相对路径。</param>
    /// <param name="envelopeBytes">完整信封密文字节。</param>
    /// <returns>认证解密后的原始明文字节。</returns>
    public static byte[] Decrypt(
        ReadOnlySpan<byte> vdk,
        string projectId,
        string secretRelPath,
        ReadOnlySpan<byte> envelopeBytes)
    {
        ValidateKeyLength(vdk);
        byte[] aad = BuildSecretAad(projectId, secretRelPath);
        return OpenWithAad(vdk, aad, envelopeBytes);
    }

    /// <summary>
    /// 使用包装密钥（KEK 或恢复密钥）将目标密钥材料密封为标准信封并转为 Base64。
    /// </summary>
    /// <param name="wrappingKey">32 字节包装密钥。</param>
    /// <param name="aadContext">明确标识密钥用途的关联上下文。</param>
    /// <param name="targetKey">待包装密钥字节。</param>
    /// <returns>Base64 编码的加密信封。</returns>
    internal static string WrapKeyToBase64(
        ReadOnlySpan<byte> wrappingKey,
        string aadContext,
        ReadOnlySpan<byte> targetKey)
    {
        ValidateKeyLength(wrappingKey);
        byte[] aad = Encoding.UTF8.GetBytes(aadContext);
        byte[] sealedBytes = SealWithAad(wrappingKey, aad, targetKey);
        return Convert.ToBase64String(sealedBytes);
    }

    /// <summary>
    /// 使用包装密钥解封 Base64 编码的密钥信封。
    /// </summary>
    /// <param name="wrappingKey">32 字节包装密钥。</param>
    /// <param name="aadContext">加密时使用的相同关联上下文。</param>
    /// <param name="wrappedBase64">Base64 密文信封。</param>
    /// <returns>解封得到的原始密钥字节。</returns>
    internal static byte[] UnwrapKeyFromBase64(
        ReadOnlySpan<byte> wrappingKey,
        string aadContext,
        string wrappedBase64)
    {
        ValidateKeyLength(wrappingKey);
        byte[] envelopeBytes = Convert.FromBase64String(wrappedBase64);
        byte[] aad = Encoding.UTF8.GetBytes(aadContext);
        return OpenWithAad(wrappingKey, aad, envelopeBytes);
    }

    private static byte[] SealWithAad(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> plaintext)
    {
        byte[] output = new byte[HEADER_BYTE_LENGTH + plaintext.Length];
        MagicBytes.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(MAGIC_BYTE_LENGTH, VERSION_BYTE_LENGTH), CURRENT_VERSION);

        Span<byte> nonce = output.AsSpan(MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH, NONCE_BYTE_LENGTH);
        RandomNumberGenerator.Fill(nonce);

        Span<byte> tag = output.AsSpan(MAGIC_BYTE_LENGTH + VERSION_BYTE_LENGTH + NONCE_BYTE_LENGTH, TAG_BYTE_LENGTH);
        Span<byte> ciphertext = output.AsSpan(HEADER_BYTE_LENGTH, plaintext.Length);

        using AesGcm aes = new(key, TAG_BYTE_LENGTH);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return output;
    }

    private static byte[] OpenWithAad(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> envelopeBytes)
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

        byte[] plaintext = new byte[ciphertext.Length];
        using AesGcm aes = new(key, TAG_BYTE_LENGTH);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }

    private static byte[] BuildSecretAad(string projectId, string secretRelPath)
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
        return Encoding.UTF8.GetBytes($"inver:v{CURRENT_VERSION}:{projectId.Trim().ToLowerInvariant()}:{normalizedRel}");
    }

    private static void ValidateKeyLength(ReadOnlySpan<byte> key)
    {
        if (key.Length != VDK_BYTE_LENGTH)
        {
            throw new ArgumentException($"加密密钥长度必须为 {VDK_BYTE_LENGTH} 字节。", nameof(key));
        }
    }
}
