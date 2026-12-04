using Inver.Core.Discovery;
using Inver.Core.Domain;
using Xunit;

namespace Inver.Core.Tests;

public sealed class DevRootScannerAndLayoutTests : IDisposable
{
    private readonly string _tempDir;

    public DevRootScannerAndLayoutTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "inver-scan-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void DevRootScanner_DiscoversNestedGitReposAndSkipsIgnoredDirectories()
    {
        CreateFakeGitRepo(Path.Combine(_tempDir, "Projects", "Alpha"));
        CreateFakeGitRepo(Path.Combine(_tempDir, "Projects", "Alpha", "nested-submodule"));
        CreateFakeGitRepo(Path.Combine(_tempDir, "Projects", "Tool", "Beta"));
        CreateFakeGitRepo(Path.Combine(_tempDir, "node_modules", "ShouldSkip"));
        CreateFakeGitRepo(Path.Combine(_tempDir, ".hidden", "ShouldSkip"));
        CreateFakeGitRepo(Path.Combine(_tempDir, "A", "B", "C", "D", "TooDeep"));

        IReadOnlyList<DiscoveredRepo> repos = DevRootScanner.Scan(
            _tempDir,
            maxDepth: 4,
            registeredRelativePaths: ["Projects/Alpha"]);

        Assert.Equal(2, repos.Count);

        DiscoveredRepo alpha = repos[0];
        Assert.Equal("Projects/Alpha", alpha.RelPath);
        Assert.True(alpha.AlreadyRegistered);

        DiscoveredRepo beta = repos[1];
        Assert.Equal("Projects/Tool/Beta", beta.RelPath);
        Assert.False(beta.AlreadyRegistered);
    }

    [Fact]
    public async Task ContextSpaceLayout_CreatesStandardSkeletonAndCountsStaleEvidence()
    {
        string worktreeDir = Path.Combine(_tempDir, "ctx-worktree");
        ProjectManifest manifest = new()
        {
            ProjectId = "demo-123456",
            RelPath = "Projects/Demo",
            Phases =
            [
                new PhaseEntry
                {
                    Id = "phase-1",
                    Title = "已完成阶段",
                    Status = PhaseStatus.Completed,
                },
                new PhaseEntry
                {
                    Id = "phase-2",
                    Title = "当前活跃阶段",
                    Status = PhaseStatus.Active,
                },
            ],
            Evidence =
            [
                new EvidenceEntry
                {
                    Path = "evidence/old.log",
                    PhaseId = "phase-1",
                    Purpose = "旧阶段验证日志",
                },
                new EvidenceEntry
                {
                    Path = "evidence/new.log",
                    PhaseId = "phase-2",
                    Purpose = "当前阶段验证日志",
                },
            ],
        };

        await ContextSpaceLayout.EnsureSkeletonAsync(worktreeDir, manifest, "Demo");

        Assert.True(File.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.STATE_FILE_NAME)));
        Assert.True(File.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.MANIFEST_FILE_NAME)));
        Assert.True(File.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.GITIGNORE_FILE_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.PLANS_DIR_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.NOTES_DIR_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.ARCHIVE_DIR_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.EVIDENCE_DIR_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.SECRETS_DIR_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.SCRATCH_DIR_NAME)));
        Assert.True(Directory.Exists(Path.Combine(worktreeDir, ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME)));

        ProjectManifest? loaded = await ContextSpaceLayout.LoadManifestAsync(worktreeDir);
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded.CountStaleEvidence());

        Assert.Throws<ArgumentException>(() => ContextSpaceLayout.ResolveSafePath(worktreeDir, "../escape.txt"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static void CreateFakeGitRepo(string repoDir)
    {
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
    }
}
