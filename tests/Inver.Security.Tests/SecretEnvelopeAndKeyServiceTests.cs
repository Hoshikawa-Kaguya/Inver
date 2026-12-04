using System.Security.Cryptography;
using System.Text;
using Inver.Core.Domain;
using Inver.Security;
using Xunit;

namespace Inver.Security.Tests;

public sealed class SecretEnvelopeAndKeyServiceTests : IDisposable
{
    private static readonly KdfParameters FastTestKdf = new()
    {
        MemoryKiB = 8192,
        Iterations = 1,
        Parallelism = 1,
    };

    private readonly string _tempDir;

    public SecretEnvelopeAndKeyServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "inver-sec-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SecretEnvelope_EncryptDecryptRoundTrip_And_RejectsTamperingOrCrossProjectSwap()
    {
        byte[] vdk = RandomNumberGenerator.GetBytes(SecretEnvelope.VDK_BYTE_LENGTH);
        byte[] plaintext = Encoding.UTF8.GetBytes("top-secret-token-998877");

        byte[] cipher1 = SecretEnvelope.Encrypt(vdk, "proj-a", "api/token.txt", plaintext);
        byte[] cipher2 = SecretEnvelope.Encrypt(vdk, "proj-a", "api/token.txt", plaintext);

        // 每次加密必须使用全新随机 Nonce，密文不重复。
        Assert.NotEqual(cipher1, cipher2);

        byte[] decrypted = SecretEnvelope.Decrypt(vdk, "proj-a", "api/token.txt", cipher1);
        Assert.Equal(plaintext, decrypted);

        // 跨工程替换或修改凭据相对路径必须触发 AAD 校验拒绝。
        Assert.ThrowsAny<CryptographicException>(() => SecretEnvelope.Decrypt(vdk, "proj-b", "api/token.txt", cipher1));
        Assert.ThrowsAny<CryptographicException>(() => SecretEnvelope.Decrypt(vdk, "proj-a", "api/other.txt", cipher1));

        // 任意篡改密文字节必须触发 GCM 标签校验拒绝。
        byte[] tampered = [.. cipher1];
        tampered[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => SecretEnvelope.Decrypt(vdk, "proj-a", "api/token.txt", tampered));
    }

    [Fact]
    public void SecretEnvelope_SpanOverloads_SupportEmptyPayloadAndLongPooledAad()
    {
        Span<byte> vdk = stackalloc byte[SecretEnvelope.VDK_BYTE_LENGTH];
        RandomNumberGenerator.Fill(vdk);

        // 空明文与超长 AAD（超过 512B 栈上限，覆盖 ArrayPool 租借路径）
        string longRelPath = new string('a', 600) + "/secret.key";
        Span<byte> emptyCipher = stackalloc byte[SecretEnvelope.GetEncryptedLength(0)];
        int encryptedLen = SecretEnvelope.Encrypt(vdk, "proj-long", longRelPath, ReadOnlySpan<byte>.Empty, emptyCipher);
        Assert.Equal(emptyCipher.Length, encryptedLen);

        int decryptedLen = SecretEnvelope.Decrypt(vdk, "proj-long", longRelPath, emptyCipher, Span<byte>.Empty);
        Assert.Equal(0, decryptedLen);
    }

    [Fact]
    public void VaultKeyService_SupportsUnlockByPassphrase_RecoveryKey_And_PassphraseRotationWithoutReencryptingSecrets()
    {
        VaultMeta initial = new()
        {
            VaultId = "vault-test-01",
            CreatedAtUtc = DateTimeOffset.UtcNow,
        };

        VaultKeyCreationResult created = VaultKeyService.InitializeEncryption(initial, "old-master-pass", FastTestKdf);
        Assert.True(created.UpdatedMeta.EncryptionEnabled);
        Assert.False(string.IsNullOrWhiteSpace(created.RecoveryKey));

        byte[] sampleCipher = SecretEnvelope.Encrypt(created.RawVdk, "proj-1", "key.txt", Encoding.UTF8.GetBytes("hello-secret"));

        // 原主口令与应急恢复密钥均能正确解封 VDK；错误口令必须被拒。
        byte[] fromPass = VaultKeyService.UnlockWithPassphrase(created.UpdatedMeta, "old-master-pass");
        byte[] fromRecovery = VaultKeyService.UnlockWithRecoveryKey(created.UpdatedMeta, created.RecoveryKey);
        Assert.Equal(created.RawVdk, fromPass);
        Assert.Equal(created.RawVdk, fromRecovery);
        Assert.Throws<CryptographicException>(() => VaultKeyService.UnlockWithPassphrase(created.UpdatedMeta, "wrong-pass"));

        // 轮换主口令后，旧口令失效、新口令解封出的仍是同一把 VDK，历史密文无需重写即可直接解密。
        VaultMeta rotated = VaultKeyService.RotatePassphrase(created.UpdatedMeta, created.RawVdk, "new-stronger-pass");
        Assert.Throws<CryptographicException>(() => VaultKeyService.UnlockWithPassphrase(rotated, "old-master-pass"));

        byte[] fromNewPass = VaultKeyService.UnlockWithPassphrase(rotated, "new-stronger-pass");
        byte[] decrypted = SecretEnvelope.Decrypt(fromNewPass, "proj-1", "key.txt", sampleCipher);
        Assert.Equal("hello-secret", Encoding.UTF8.GetString(decrypted));
    }

    [Fact]
    public async Task CrossPlatformKeyStore_FileFallback_And_OsKeyringRoundTrip()
    {
        byte[] vdk = RandomNumberGenerator.GetBytes(SecretEnvelope.VDK_BYTE_LENGTH);
        string fallbackVaultId = "vault-fallback-" + Guid.NewGuid().ToString("N")[..8];

        CrossPlatformKeyStore fallbackStore = new(_tempDir, allowHeadlessFileFallback: true, forceFileFallback: true);
        Assert.False(fallbackStore.GetStatus().IsOsKeyring);
        Assert.Null(await fallbackStore.TryLoadVdkAsync(fallbackVaultId));

        await fallbackStore.SaveVdkAsync(fallbackVaultId, vdk);
        byte[]? loadedFallback = await fallbackStore.TryLoadVdkAsync(fallbackVaultId);
        Assert.Equal(vdk, loadedFallback);

        await fallbackStore.DeleteVdkAsync(fallbackVaultId);
        Assert.Null(await fallbackStore.TryLoadVdkAsync(fallbackVaultId));

        // 损坏的降级密钥文件应安全返回 null，而非抛出未处理 FormatException。
        string corruptedPath = Path.Combine(_tempDir, $"{fallbackVaultId}.vdk.key");
        await File.WriteAllTextAsync(corruptedPath, "not-valid-base64!!!");
        Assert.Null(await fallbackStore.TryLoadVdkAsync(fallbackVaultId));
        File.Delete(corruptedPath);

        // 在 Windows 环境下顺带验证原生 Windows Credential Manager 写/读/删闭环，并确保测试后彻底清理。
        if (OperatingSystem.IsWindows())
        {
            string winVaultId = "inver-test-" + Guid.NewGuid().ToString("N")[..10];
            CrossPlatformKeyStore osStore = new(_tempDir, allowHeadlessFileFallback: false, forceFileFallback: false);
            Assert.True(osStore.GetStatus().IsOsKeyring);

            try
            {
                await osStore.SaveVdkAsync(winVaultId, vdk);
                byte[]? loadedOs = await osStore.TryLoadVdkAsync(winVaultId);
                Assert.Equal(vdk, loadedOs);
            }
            finally
            {
                await osStore.DeleteVdkAsync(winVaultId);
            }

            Assert.Null(await osStore.TryLoadVdkAsync(winVaultId));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
