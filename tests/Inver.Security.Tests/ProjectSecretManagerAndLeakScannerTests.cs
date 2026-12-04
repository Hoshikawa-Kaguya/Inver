using System.Security.Cryptography;
using System.Text;
using Inver.Core.Domain;
using Inver.Core.Security;
using Inver.Security;
using Xunit;

namespace Inver.Security.Tests;

public sealed class ProjectSecretManagerAndLeakScannerTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _tempDir;

    public ProjectSecretManagerAndLeakScannerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "inver-sec-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task ProjectSecretManager_EncryptsMaterializesAndCleansRemovedPlaintexts()
    {
        string worktree = Path.Combine(_tempDir, "wt");
        ProjectManifest manifest = new()
        {
            ProjectId = "demo-01",
            RelPath = "Projects/Demo",
        };
        await ContextSpaceLayout.EnsureSkeletonAsync(worktree, manifest, "Demo");

        byte[] vdk = RandomNumberGenerator.GetBytes(SecretEnvelope.VDK_BYTE_LENGTH);
        byte[] apiKeyBytes = Encoding.UTF8.GetBytes("my-custom-project-secret-991122");
        byte[] deployBytes = Encoding.UTF8.GetBytes("{\"token\":\"deploy-secret-value-5566\"}");

        SecretDescriptor d1 = await ProjectSecretManager.AddOrUpdateAsync(worktree, "demo-01", "gemini.txt", apiKeyBytes, vdk);
        _ = await ProjectSecretManager.AddOrUpdateAsync(worktree, "demo-01", "deploy/prod.json", deployBytes, vdk);

        Assert.True(File.Exists(d1.LocalPlaintextPath));
        IReadOnlyList<SecretDescriptor> list = ProjectSecretManager.ListSecrets(worktree);
        Assert.Equal(2, list.Count);

        // 模拟另一台设备只有密文目录，删除本机明文后通过 MaterializeAllWithVdkAsync 全量解密恢复。
        Directory.Delete(Path.Combine(worktree, ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME), recursive: true);
        int count = await ProjectSecretManager.MaterializeAllWithVdkAsync(worktree, "demo-01", vdk);
        Assert.Equal(2, count);
        Assert.Equal("my-custom-project-secret-991122", await File.ReadAllTextAsync(d1.LocalPlaintextPath, Utf8NoBom));

        // 模拟远端移除一个密文后，再次 Materialize 应同步清理本地多余明文。
        string staleCipher = ContextSpaceLayout.ResolveSafePath(worktree, "secrets/deploy/prod.json.invsec");
        File.Delete(staleCipher);
        int afterDeleteCount = await ProjectSecretManager.MaterializeAllWithVdkAsync(worktree, "demo-01", vdk);
        Assert.Equal(1, afterDeleteCount);
        Assert.False(File.Exists(ContextSpaceLayout.ResolveSafePath(worktree, "secrets-plain/deploy/prod.json")));
    }

    [Fact]
    public async Task SecretLeakScanner_DetectsKnownSecretsAndHighRiskPatternsWithMaskedPreview()
    {
        string worktree = Path.Combine(_tempDir, "wt-scan");
        ProjectManifest manifest = new()
        {
            ProjectId = "demo-02",
            RelPath = "Projects/Demo",
        };
        await ContextSpaceLayout.EnsureSkeletonAsync(worktree, manifest, "Demo");

        string customSecret = "super_unique_internal_token_8848";
        string fakeGitHubToken = "ghp_" + new string('A', 36);
        string fakeAwsKey = "AKIA1234567890ABCDEF";

        await File.WriteAllTextAsync(
            Path.Combine(worktree, ContextSpaceLayout.NOTES_DIR_NAME, "debug.md"),
            $"正常说明行\n不小心粘贴了 {customSecret}\n另一个令牌 {fakeGitHubToken}\nAWS={fakeAwsKey}\n",
            Utf8NoBom);

        // 写入 scratch 与 secrets-plain 的明文不应触发误报。
        await File.WriteAllTextAsync(
            Path.Combine(worktree, ContextSpaceLayout.SCRATCH_DIR_NAME, "local.log"),
            customSecret,
            Utf8NoBom);

        SecretLeakScanner scanner = new();
        IReadOnlyList<SecretLeakFinding> findings = await scanner.ScanWorktreeAsync(worktree, [customSecret]);

        Assert.Equal(3, findings.Count);
        Assert.Contains(findings, f => f.RuleName == "KnownProjectSecretMatch" && f.LineNumber == 2);
        Assert.Contains(findings, f => f.RuleName == "GitHubToken" && f.LineNumber == 3);
        Assert.Contains(findings, f => f.RuleName == "AwsAccessKeyId" && f.LineNumber == 4);

        // 任何打码摘要中都严禁出现完整明文密钥。
        foreach (SecretLeakFinding finding in findings)
        {
            Assert.DoesNotContain(customSecret, finding.MaskedPreview, StringComparison.Ordinal);
            Assert.DoesNotContain(fakeGitHubToken, finding.MaskedPreview, StringComparison.Ordinal);
            Assert.DoesNotContain(fakeAwsKey, finding.MaskedPreview, StringComparison.Ordinal);
        }

        // 超过 2 MiB 的大文本文件不得静默跳过防泄漏扫描。
        string largeLogPath = Path.Combine(worktree, ContextSpaceLayout.NOTES_DIR_NAME, "large-2mb.log");
        string paddingLine = new string('x', 1023) + "\n";
        await using (StreamWriter writer = new(largeLogPath, append: false, Utf8NoBom))
        {
            for (int lineIdx = 0; lineIdx < 2300; lineIdx++)
            {
                await writer.WriteAsync(paddingLine);
            }

            await writer.WriteLineAsync($"leaked_at_tail={fakeGitHubToken}");
        }

        Assert.True(new FileInfo(largeLogPath).Length > 2L * 1024L * 1024L);
        IReadOnlyList<SecretLeakFinding> largeFindings = await scanner.ScanFileAsync(largeLogPath, "notes/large-2mb.log");
        Assert.Contains(largeFindings, f => f.RuleName == "GitHubToken" && f.LineNumber == 2301);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
