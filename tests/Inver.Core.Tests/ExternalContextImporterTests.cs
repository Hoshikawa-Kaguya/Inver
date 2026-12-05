using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Import;
using Inver.Core.Localization;
using Inver.Core.Security;
using Xunit;

namespace Inver.Core.Tests;

public sealed class ExternalContextImporterTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _sandboxDir;

    public ExternalContextImporterTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-import-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public async Task PreviewAndFastImport_ClassifiesGenericFolder_BlocksSecrets_And_DemotesOrphanEvidence()
    {
        string sourceDir = Path.Combine(_sandboxDir, "external-docs");
        Directory.CreateDirectory(Path.Combine(sourceDir, "plans"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "design"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "archive"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "screenshots"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "temp"));

        await File.WriteAllTextAsync(Path.Combine(sourceDir, "PROGRESS.md"), "# Current Status\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "plans", "roadmap.md"), "# Roadmap\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "design", "notes.md"), "# Notes\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "archive", "old.md"), "# Old\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "screenshots", "check.log"), "OK 200\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "temp", "dump.txt"), "temporary\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, ".env.local"), "API_KEY=plain_value\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "design", "leaked.md"), "SECRET_LINE_MARKER\n", Utf8NoBom);

        InverLimits limits = new()
        {
            MaxEvidenceFileBytes = 1024,
            MaxEvidenceTotalBytes = 4096,
        };

        StubLeakScanner leakScanner = new("SECRET_LINE_MARKER");
        LocalizationService loc = new(LocalizationService.EN_US);

        ImportPlan plan = await ExternalContextImporter.PreviewAsync(sourceDir, limits, leakScanner, loc);

        Assert.Equal(1, plan.CountByCategory(ImportCategory.StateEntry));
        Assert.Equal(1, plan.CountByCategory(ImportCategory.Plan));
        Assert.Equal(1, plan.CountByCategory(ImportCategory.Note));
        Assert.Equal(1, plan.CountByCategory(ImportCategory.Archive));
        Assert.Equal(1, plan.CountByCategory(ImportCategory.Evidence));
        Assert.Equal(1, plan.CountByCategory(ImportCategory.Scratch));
        Assert.Equal(2, plan.CountByCategory(ImportCategory.SecretCandidate));

        // 准备目标工程上下文骨架并执行不带活跃阶段的快速导入。
        string worktree = Path.Combine(_sandboxDir, "ctx-worktree");
        ProjectManifest manifest = new()
        {
            ProjectId = "p1",
            RelPath = "Demo",
            Phases =
            [
                new PhaseEntry
                {
                    Id = "phase-1",
                    Title = "Active",
                    Status = PhaseStatus.Active,
                },
            ],
        };
        await ContextSpaceLayout.EnsureSkeletonAsync(worktree, manifest, "Demo");

        ImportExecutionResult fastResult = await ExternalContextImporter.ExecuteFastImportAsync(
            plan,
            worktree,
            limits,
            new ImportExecutionOptions
            {
                ActivePhaseId = null,
                UpdateStateEntry = true,
            });

        // 确认疑似凭据被严格跳过，未写入任何目标位置，且不存在任何二级 imported/ 目录。
        Assert.Equal(2, fastResult.SkippedSecretCandidates.Count);
        Assert.False(File.Exists(Path.Combine(worktree, "notes", "design", "leaked.md")));
        Assert.False(File.Exists(Path.Combine(worktree, "notes", ".env.local")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "notes", "imported")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "plans", "imported")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "archive", "imported")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "scratch", "imported")));

        // 无活跃阶段绑定时，证据候选应自动安全降级至本地 scratch/；同名顶层目录不产生 plans/plans 或 archive/archive 嵌套。
        Assert.Equal(1, fastResult.DemotedEvidenceCount);
        Assert.True(File.Exists(Path.Combine(worktree, "notes", "PROGRESS.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "notes", "design", "notes.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "scratch", "screenshots", "check.log")));
        Assert.True(File.Exists(Path.Combine(worktree, "scratch", "temp", "dump.txt")));
        Assert.True(File.Exists(Path.Combine(worktree, "plans", "roadmap.md")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "plans", "plans")));
        Assert.True(File.Exists(Path.Combine(worktree, "archive", "old.md")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "archive", "archive")));

        // 无根 STATE.md 时，应向 STATE.md 补录清晰的入口文档链接（不含 Imported Context Index 痕迹）。
        string stateContent = await File.ReadAllTextAsync(Path.Combine(worktree, ContextSpaceLayout.STATE_FILE_NAME), Utf8NoBom);
        Assert.Contains("`notes/PROGRESS.md`", stateContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Imported Context Index", stateContent, StringComparison.Ordinal);

        // 源目录文件必须保持只读无损。
        Assert.True(File.Exists(Path.Combine(sourceDir, ".env.local")));

        // 若显式绑定活跃阶段，轻量证据应写入 evidence/ 并登记到 manifest.json。
        ImportExecutionResult phasedResult = await ExternalContextImporter.ExecuteFastImportAsync(
            plan,
            worktree,
            limits,
            new ImportExecutionOptions
            {
                ActivePhaseId = "phase-1",
                UpdateStateEntry = false,
            });
        Assert.Equal(0, phasedResult.DemotedEvidenceCount);
        Assert.True(File.Exists(Path.Combine(worktree, "evidence", "screenshots", "check.log")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "evidence", "imported")));

        ProjectManifest? updatedManifest = await ContextSpaceLayout.LoadManifestAsync(worktree);
        Assert.NotNull(updatedManifest);
        Assert.Contains(updatedManifest.Evidence, e => e.PhaseId == "phase-1" && e.Path.EndsWith("check.log", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preview_AvoidsFalsePositiveSecretsOnBinariesScreenshotsAndDocs_WhileCatchingRealSecrets()
    {
        string sourceDir = Path.Combine(_sandboxDir, "mixed-legacy");
        Directory.CreateDirectory(Path.Combine(sourceDir, "publish-final"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "scratch", "svc-ui"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "uv-cache", "yaml"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "credentials", "deploy"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "credentials", "api"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "design"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "tmp"));

        // 易误报的非机密文件：构建产物 DLL/JSON、缓存源码、UI 截图、讨论 token 的纯设计文档。
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "publish-final", "Microsoft.AspNetCore.Authentication.BearerToken.dll"),
            [0x4D, 0x5A, 0x00, 0x00]);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "publish-final", "app.deps.json"), "{}\n", Utf8NoBom);
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "scratch", "svc-ui", "Microsoft.Extensions.Configuration.UserSecrets.dll"),
            [0x4D, 0x5A, 0x00, 0x00]);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "uv-cache", "yaml", "tokens.py"), "class Token: pass\n", Utf8NoBom);
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "password-desktop.png"),
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, "design", "token-budget-design.md"),
            "# Token Budget Design\nNo real secret here.\n",
            Utf8NoBom);

        // 普通含 token/key 词元但不含真实密钥的普通文本文件（如配置或笔记）不应按文件名一刀切误拦。
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "token-budget-config.json"), "{\"maxTokens\": 4096}\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "credentials", "deploy", "readme-notes.txt"), "vm-a\n", Utf8NoBom);

        // 真实凭据拦截校验：.env* / .pem 硬密钥后缀与内容扫描命中的文档。
        await File.WriteAllTextAsync(Path.Combine(sourceDir, ".env.prod"), "SECRET=abc\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "tmp", "id_rsa.pem"), "pem-placeholder\n", Utf8NoBom);
        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, "design", "token-budget-leaked.md"),
            "SECRET_LINE_MARKER\n",
            Utf8NoBom);

        StubLeakScanner leakScanner = new("SECRET_LINE_MARKER");
        ImportPlan plan = await ExternalContextImporter.PreviewAsync(sourceDir, new InverLimits(), leakScanner);

        // uv-cache 目录应被直接忽略。
        Assert.DoesNotContain(plan.Items, i => i.SourceRelativePath.StartsWith("uv-cache/", StringComparison.OrdinalIgnoreCase));

        // 误报修正校验。
        Assert.Equal(ImportCategory.Scratch, plan.Items.Single(i => i.SourceRelativePath.EndsWith("BearerToken.dll", StringComparison.Ordinal)).Category);
        Assert.Equal(ImportCategory.Scratch, plan.Items.Single(i => i.SourceRelativePath == "publish-final/app.deps.json").Category);
        Assert.Equal(ImportCategory.Scratch, plan.Items.Single(i => i.SourceRelativePath.EndsWith("UserSecrets.dll", StringComparison.Ordinal)).Category);
        Assert.Equal(ImportCategory.Evidence, plan.Items.Single(i => i.SourceRelativePath == "password-desktop.png").Category);
        Assert.Equal(ImportCategory.Note, plan.Items.Single(i => i.SourceRelativePath == "design/token-budget-design.md").Category);
        Assert.Equal(ImportCategory.Note, plan.Items.Single(i => i.SourceRelativePath == "token-budget-config.json").Category);
        Assert.Equal(ImportCategory.Note, plan.Items.Single(i => i.SourceRelativePath == "credentials/deploy/readme-notes.txt").Category);

        // 硬密钥后缀与内容命中仍精确拦截，且保留详细 LeakFindings。
        string[] expectedSecrets =
        [
            ".env.prod",
            "tmp/id_rsa.pem",
            "design/token-budget-leaked.md",
        ];
        List<ImportFileItem> secretItems = [.. plan.Items.Where(i => i.Category == ImportCategory.SecretCandidate)];
        Assert.Equal(expectedSecrets.Length, secretItems.Count);
        foreach (string expected in expectedSecrets)
        {
            Assert.Contains(secretItems, item => item.SourceRelativePath == expected);
        }

        ImportFileItem leakedDoc = secretItems.Single(i => i.SourceRelativePath == "design/token-budget-leaked.md");
        Assert.Single(leakedDoc.LeakFindings);
        Assert.Equal("StubSecretMarker", leakedDoc.LeakFindings[0].RuleName);
        Assert.Equal(1, leakedDoc.LeakFindings[0].LineNumber);
    }

    [Fact]
    public async Task PreviewAndImport_RespectsLeakExemptionsAndLocalOnlySkips()
    {
        string sourceDir = Path.Combine(_sandboxDir, "three-state");
        Directory.CreateDirectory(sourceDir);

        string exemptedFile = Path.Combine(sourceDir, "example.md");
        string localOnlyFile = Path.Combine(sourceDir, ".env.local");
        await File.WriteAllTextAsync(exemptedFile, "SECRET_LINE_MARKER\n", Utf8NoBom);
        await File.WriteAllTextAsync(localOnlyFile, "LOCAL_SECRET=123\n", Utf8NoBom);

        StubLeakScanner leakScanner = new("SECRET_LINE_MARKER");
        LeakExemptionEntry exemption = new()
        {
            Id = "ex-1",
            Scope = LeakExemptionScope.Finding,
            RelativePath = "notes/example.md",
            RuleName = "StubSecretMarker",
            MatchSha256 = LeakExemptionMatcher.ComputeMatchSha256("SECRET_LINE_MARKER"),
            ApprovedByDeviceName = "TestBox",
            ApprovedAtUtc = DateTimeOffset.UtcNow,
        };
        HashSet<string> localSkips = [Path.GetFullPath(localOnlyFile)];

        ImportPlan plan = await ExternalContextImporter.PreviewAsync(
            sourceDir,
            new InverLimits(),
            leakScanner,
            exemptions: [exemption],
            localOnlySkippedSourcePaths: localSkips);

        Assert.Equal(ImportCategory.Note, plan.Items.Single(i => i.SourceRelativePath == "example.md").Category);
        ImportFileItem localSkipItem = plan.Items.Single(i => i.SourceRelativePath == ".env.local");
        Assert.True(localSkipItem.IsPreSkippedLocalOnly);
        Assert.Equal(ImportSecretDisposition.MarkLocalOnlySkip, localSkipItem.SecretDisposition);
    }

    [Fact]
    public async Task FastImport_SeamlesslyReplacesRootStateAndPreservesCanonicalDirectoryLayout()
    {
        string sourceDir = Path.Combine(_sandboxDir, "existing-context");
        Directory.CreateDirectory(Path.Combine(sourceDir, "plans"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "notes"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "archive", "legacy"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "evidence"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "scratch"));

        const string EXPECTED_STATE = "# Project Live State\n\n- Active milestone: M2\n";
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "STATE.md"), EXPECTED_STATE, Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "README.md"), "# Extra Readme\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "plans", "m2.md"), "# M2 Plan\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "notes", "task-design.md"), "# Task Design Note\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "archive", "legacy", "m1.md"), "# M1 Done\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "evidence", "verify.log"), "PASS\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "scratch", "tmp.txt"), "scratch\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "notes", ".gitkeep"), string.Empty, Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, ".gitignore"), "scratch/\n", Utf8NoBom);

        string worktree = Path.Combine(_sandboxDir, "seamless-wt");
        ProjectManifest manifest = new()
        {
            ProjectId = "p-seamless",
            RelPath = "Projects/Seamless",
            Phases =
            [
                new PhaseEntry
                {
                    Id = "phase-m2",
                    Title = "M2",
                    Status = PhaseStatus.Active,
                },
            ],
        };
        await ContextSpaceLayout.EnsureSkeletonAsync(worktree, manifest, "Seamless");

        ImportPlan plan = await ExternalContextImporter.PreviewAsync(sourceDir, new InverLimits());
        ImportExecutionResult result = await ExternalContextImporter.ExecuteFastImportAsync(
            plan,
            worktree,
            new InverLimits(),
            new ImportExecutionOptions
            {
                ActivePhaseId = "phase-m2",
                UpdateStateEntry = true,
            });

        // 根 STATE.md 无痕覆盖成为工程最新 STATE.md，且不追加多余索引段。
        string actualState = await File.ReadAllTextAsync(Path.Combine(worktree, ContextSpaceLayout.STATE_FILE_NAME), Utf8NoBom);
        Assert.Equal(EXPECTED_STATE, actualState);

        // 各标准目录 1:1 无痕落位，无任何 imported/ 或重复嵌套目录。
        Assert.True(File.Exists(Path.Combine(worktree, "notes", "README.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "plans", "m2.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "notes", "task-design.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "archive", "legacy", "m1.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "evidence", "verify.log")));
        Assert.True(File.Exists(Path.Combine(worktree, "scratch", "tmp.txt")));
        Assert.False(File.Exists(Path.Combine(worktree, "notes", ".gitignore")));
        Assert.DoesNotContain(result.ImportedTrackedFiles, p => p.Contains("imported/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.ImportedScratchFiles, p => p.Contains("imported/", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxDir))
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
    }

    private sealed class StubLeakScanner : ISecretLeakScanner
    {
        private readonly string _marker;

        public StubLeakScanner(string marker)
        {
            _marker = marker;
        }

        public IReadOnlyList<SecretLeakFinding> ScanContent(
            string relativePath,
            string content,
            IReadOnlyList<string>? knownSecretValues = null)
        {
            if (content.Contains(_marker, StringComparison.Ordinal))
            {
                return
                [
                    new SecretLeakFinding
                    {
                        RelativePath = relativePath,
                        LineNumber = 1,
                        RuleName = "StubSecretMarker",
                        MaskedPreview = "***",
                        MatchSha256 = LeakExemptionMatcher.ComputeMatchSha256(_marker),
                    },
                ];
            }

            return [];
        }

        public async Task<IReadOnlyList<SecretLeakFinding>> ScanFileAsync(
            string fullFilePath,
            string relativePath,
            IReadOnlyList<string>? knownSecretValues = null,
            CancellationToken cancellationToken = default)
        {
            string content = await File.ReadAllTextAsync(fullFilePath, Utf8NoBom, cancellationToken);
            return ScanContent(relativePath, content, knownSecretValues);
        }

        public Task<IReadOnlyList<SecretLeakFinding>> ScanWorktreeAsync(
            string worktreePath,
            IReadOnlyList<string>? knownSecretValues = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SecretLeakFinding>>([]);
    }
}
