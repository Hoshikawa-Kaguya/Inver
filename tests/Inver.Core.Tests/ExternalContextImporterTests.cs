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

        // 确认疑似凭据被严格跳过，未写入任何目标位置。
        Assert.Equal(2, fastResult.SkippedSecretCandidates.Count);
        Assert.False(File.Exists(Path.Combine(worktree, "notes", "imported", "design", "leaked.md")));
        Assert.False(File.Exists(Path.Combine(worktree, "notes", "imported", ".env.local")));

        // 无活跃阶段绑定时，证据候选应自动安全降级至本地 scratch/。
        Assert.Equal(1, fastResult.DemotedEvidenceCount);
        Assert.True(File.Exists(Path.Combine(worktree, "scratch", "imported", "screenshots", "check.log")));
        Assert.True(File.Exists(Path.Combine(worktree, "plans", "imported", "plans", "roadmap.md")));
        Assert.True(File.Exists(Path.Combine(worktree, "archive", "imported", "archive", "old.md")));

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
        Assert.True(File.Exists(Path.Combine(worktree, "evidence", "imported", "screenshots", "check.log")));

        ProjectManifest? updatedManifest = await ContextSpaceLayout.LoadManifestAsync(worktree);
        Assert.NotNull(updatedManifest);
        Assert.Contains(updatedManifest.Evidence, e => e.PhaseId == "phase-1" && e.Path.EndsWith("check.log", StringComparison.Ordinal));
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
