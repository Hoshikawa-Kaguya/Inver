using System.Text;
using Inver.Core.Domain;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Sync;
using Xunit;

namespace Inver.Core.Tests;

public sealed class ProjectRelocationAndUnbornTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _sandboxDir;

    public ProjectRelocationAndUnbornTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-reloc-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public void ProjectRelocationHistory_MultiHopAndMerge_TracksCandidatesAndExcludesOccupiedPaths()
    {
        DateTimeOffset t1 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset t2 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        ProjectRelocationHistory local = new();
        local.AddRecord(new ProjectRelocationRecord
        {
            ProjectId = "alpha-111111",
            FromRelPath = "Projects/Alpha",
            ToRelPath = "Tools/Alpha",
            Revision = 1,
            MovedAtUtc = t1,
            DeviceId = "dev-a",
            DeviceName = "PC-A",
        });

        ProjectRelocationHistory remote = new();
        remote.AddRecord(new ProjectRelocationRecord
        {
            ProjectId = "alpha-111111",
            FromRelPath = "Projects/Alpha",
            ToRelPath = "Tools/Alpha",
            Revision = 1,
            MovedAtUtc = t1,
            DeviceId = "dev-a",
            DeviceName = "PC-A",
        });
        remote.AddRecord(new ProjectRelocationRecord
        {
            ProjectId = "alpha-111111",
            FromRelPath = "Tools/Alpha",
            ToRelPath = "Archive/AlphaV2",
            Revision = 2,
            MovedAtUtc = t2,
            DeviceId = "dev-a",
            DeviceName = "PC-A",
        });

        ProjectRelocationHistory merged = ProjectRelocationHistory.Merge(local, remote);
        Assert.Equal(2, merged.Entries.Count);

        // 最新旧路径优先，且自动排除已被其他活跃工程占用的路径。
        IReadOnlyList<string> candidates = merged.GetCandidateSourcePaths(
            "alpha-111111",
            "Archive/AlphaV2",
            occupiedActiveRelPaths: ["Projects/Alpha"]);
        Assert.Equal(["Tools/Alpha"], candidates);

        IReadOnlyList<string> allCandidates = merged.GetCandidateSourcePaths(
            "alpha-111111",
            "Archive/AlphaV2");
        Assert.Equal(["Tools/Alpha", "Projects/Alpha"], allCandidates);

        // 支持按历史路径及其子目录反查活跃受管工程。
        ManagedProjectEntry activeAlpha = new()
        {
            Id = "alpha-111111",
            RelPath = "Archive/AlphaV2",
            DisplayName = "AlphaV2",
            Branch = "ctx/alpha-111111",
        };
        (ManagedProjectEntry Project, string MatchedHistoricalRelPath)? found =
            merged.FindActiveProjectByHistoricalPath("Projects/Alpha/src/Core", [activeAlpha]);
        Assert.NotNull(found);
        Assert.Equal("alpha-111111", found.Value.Project.Id);
        Assert.Equal("Projects/Alpha", found.Value.MatchedHistoricalRelPath);
    }

    [Fact]
    public void VaultRegistry_MergeWithRelocations_ResolvesConcurrentMovesByLwwAndEmitsLoserTrail()
    {
        DateTimeOffset earlier = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        DateTimeOffset later = new(2026, 12, 22, 9, 30, 0, TimeSpan.Zero);

        VaultRegistry local = new()
        {
            Projects =
            [
                new ManagedProjectEntry
                {
                    Id = "demo-abcdef",
                    RelPath = "GroupA/Demo",
                    DisplayName = "Demo",
                    Branch = "ctx/demo-abcdef",
                    Initialized = true,
                    RelPathRevision = 1,
                    RelPathUpdatedAtUtc = earlier,
                },
            ],
        };

        VaultRegistry remote = new()
        {
            Projects =
            [
                new ManagedProjectEntry
                {
                    Id = "demo-abcdef",
                    RelPath = "GroupB/DemoNew",
                    DisplayName = "DemoNew",
                    Branch = "ctx/demo-abcdef",
                    Initialized = true,
                    RelPathRevision = 1,
                    RelPathUpdatedAtUtc = later,
                },
            ],
        };

        VaultRegistryMergeResult merged = VaultRegistry.MergeWithRelocations(local, remote);
        Assert.Single(merged.Registry.Projects);
        Assert.Equal("GroupB/DemoNew", merged.Registry.Projects[0].RelPath);
        Assert.Equal("DemoNew", merged.Registry.Projects[0].DisplayName);
        Assert.Single(merged.SyntheticRelocations);
        Assert.Equal("GroupA/Demo", merged.SyntheticRelocations[0].FromRelPath);
        Assert.Equal("GroupB/DemoNew", merged.SyntheticRelocations[0].ToRelPath);
    }

    [Fact]
    public async Task ProjectDirectoryMover_AtomicMove_PreservesEmptyParentDirsAndBlocksUnsafeTargets()
    {
        string sourceParent = Path.Combine(_sandboxDir, "OldCategory");
        string sourceDir = Path.Combine(sourceParent, "MyApp");
        string targetDir = Path.Combine(_sandboxDir, "NewCategory", "MyAppRenamed");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "hello.txt"), "world", Utf8NoBom);

        // 禁止移入自身子目录。
        DirectoryMoveResult nestedRes = await ProjectDirectoryMover.MoveAsync(
            sourceDir,
            Path.Combine(sourceDir, "nested"));
        Assert.False(nestedRes.Succeeded);

        // 正常原子迁移：成功且不删除原路径遗留的空父目录 OldCategory。
        DirectoryMoveResult okRes = await ProjectDirectoryMover.MoveAsync(sourceDir, targetDir);
        Assert.True(okRes.Succeeded);
        Assert.True(okRes.UsedAtomicMove);
        Assert.False(Directory.Exists(sourceDir));
        Assert.True(Directory.Exists(sourceParent));
        Assert.Equal("world", await File.ReadAllTextAsync(Path.Combine(targetDir, "hello.txt"), Utf8NoBom));

        // 目标已存在时必须阻断。
        string anotherSource = Path.Combine(_sandboxDir, "OtherApp");
        Directory.CreateDirectory(anotherSource);
        DirectoryMoveResult existsRes = await ProjectDirectoryMover.MoveAsync(anotherSource, targetDir);
        Assert.False(existsRes.Succeeded);
    }

    [Fact]
    public async Task ProjectDirectoryMover_CancelledMidMove_RollsBackAndHonorsSkipAndOverwriteConflictDecisions()
    {
        // 场景 1：回滚时遇到原位置同名新文件，选择 Skip（保留新文件，不丢待恢复文件副本）。
        string srcSkip = Path.Combine(_sandboxDir, "src-skip");
        string dstSkip = Path.Combine(_sandboxDir, "dst-skip");
        Directory.CreateDirectory(srcSkip);
        await File.WriteAllTextAsync(Path.Combine(srcSkip, "a.txt"), "old-a", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(srcSkip, "b.txt"), "old-b", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(srcSkip, "c.txt"), "old-c", Utf8NoBom);

        using CancellationTokenSource ctsSkip = new();
        int skipPrompts = 0;
        DirectoryMoveResult skipRes = await ProjectDirectoryMover.MoveAsync(
            srcSkip,
            dstSkip,
            new DirectoryMoveOptions
            {
                ForceFileByFile = true,
                OnProgress = (moved, _, rel) =>
                {
                    if (moved == 2)
                    {
                        // 模拟其他进程在迁移中途于原路径新生成了同名文件 a.txt，随后用户中止迁移。
                        File.WriteAllText(Path.Combine(srcSkip, "a.txt"), "newly-generated-a", Utf8NoBom);
                        ctsSkip.Cancel();
                    }
                },
                ResolveRollbackConflictAsync = (ctx, _) =>
                {
                    skipPrompts++;
                    Assert.Equal("a.txt", ctx.RelativePath);
                    return ValueTask.FromResult(RollbackConflictDecision.Skip);
                },
            },
            ctsSkip.Token);

        Assert.False(skipRes.Succeeded);
        Assert.True(skipRes.WasCancelled);
        Assert.True(skipRes.RolledBack);
        Assert.Equal(1, skipPrompts);
        Assert.Equal(1, skipRes.RestoredFileCount);
        Assert.Equal(0, skipRes.RollbackOverwrittenCount);
        Assert.Equal(["a.txt"], skipRes.RollbackSkippedFiles);
        Assert.Equal("newly-generated-a", await File.ReadAllTextAsync(Path.Combine(srcSkip, "a.txt"), Utf8NoBom));
        Assert.Equal("old-b", await File.ReadAllTextAsync(Path.Combine(srcSkip, "b.txt"), Utf8NoBom));
        Assert.Equal("old-c", await File.ReadAllTextAsync(Path.Combine(srcSkip, "c.txt"), Utf8NoBom));
        Assert.Equal("old-a", await File.ReadAllTextAsync(Path.Combine(dstSkip, "a.txt"), Utf8NoBom));

        // 场景 2：回滚时遇到多个同名新文件，选择 OverwriteAll（仅询问一次即全部覆盖恢复并清空目标目录）。
        string srcOver = Path.Combine(_sandboxDir, "src-over");
        string dstOver = Path.Combine(_sandboxDir, "dst-over");
        Directory.CreateDirectory(srcOver);
        await File.WriteAllTextAsync(Path.Combine(srcOver, "1.txt"), "orig-1", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(srcOver, "2.txt"), "orig-2", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(srcOver, "3.txt"), "orig-3", Utf8NoBom);

        using CancellationTokenSource ctsOver = new();
        int overwritePrompts = 0;
        DirectoryMoveResult overRes = await ProjectDirectoryMover.MoveAsync(
            srcOver,
            dstOver,
            new DirectoryMoveOptions
            {
                ForceFileByFile = true,
                OnProgress = (moved, _, _) =>
                {
                    if (moved == 2)
                    {
                        File.WriteAllText(Path.Combine(srcOver, "1.txt"), "temp-1", Utf8NoBom);
                        File.WriteAllText(Path.Combine(srcOver, "2.txt"), "temp-2", Utf8NoBom);
                        ctsOver.Cancel();
                    }
                },
                ResolveRollbackConflictAsync = (_, _) =>
                {
                    overwritePrompts++;
                    return ValueTask.FromResult(RollbackConflictDecision.OverwriteAll);
                },
            },
            ctsOver.Token);

        Assert.False(overRes.Succeeded);
        Assert.True(overRes.RolledBack);
        Assert.Equal(1, overwritePrompts);
        Assert.Equal(2, overRes.RestoredFileCount);
        Assert.Equal(2, overRes.RollbackOverwrittenCount);
        Assert.Empty(overRes.RollbackSkippedFiles);
        Assert.False(Directory.Exists(dstOver));
        Assert.Equal("orig-1", await File.ReadAllTextAsync(Path.Combine(srcOver, "1.txt"), Utf8NoBom));
        Assert.Equal("orig-2", await File.ReadAllTextAsync(Path.Combine(srcOver, "2.txt"), Utf8NoBom));
        Assert.Equal("orig-3", await File.ReadAllTextAsync(Path.Combine(srcOver, "3.txt"), Utf8NoBom));
    }

    [Fact]
    public void FourWayStatusEvaluator_UnbornAndPendingRelocation_FollowsAllRules()
    {
        ManagedProjectEntry project = new()
        {
            Id = "fresh-123456",
            RelPath = "Archive/Fresh",
            DisplayName = "Fresh",
            Branch = "ctx/fresh-123456",
            Initialized = true,
        };

        // 1. 待迁移优先级高于本机新路径缺失。
        FourWayStatus pendingMove = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Archive\Fresh",
            @"C:\vault\fresh",
            new RepoGitState { DirectoryExists = false, IsValidGitRepo = false },
            new ContextGitState { WorktreeExists = true, BranchExists = true },
            "dev-b",
            isLocalOnlyMode: false,
            relocation: new RelocationState
            {
                IsPending = true,
                HasConflict = false,
                SourceRelPath = "Projects/Fresh",
                SourceLocalPath = @"D:\DEV\Projects\Fresh",
            });
        Assert.Equal(SyncHealth.PendingRelocation, pendingMove.Health);

        // 2. 零提交仓库 + 零提交锚点 + 不同默认分支名 + 有未跟踪草稿文件 => 仍为 Aligned（不误报 BranchMismatch 或 NeedPush）。
        RepoGitState unbornDirtyRepo = new()
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            IsUnborn = true,
            Branch = "main",
            UntrackedCount = 3,
        };
        ContextGitState unbornContext = new()
        {
            WorktreeExists = true,
            BranchExists = true,
            RemoteBranchExists = true,
            Manifest = new ProjectManifest
            {
                ProjectId = project.Id,
                RelPath = project.RelPath,
                Anchor = new RepoAnchor
                {
                    Branch = "master",
                    IsUnborn = true,
                    DeviceId = "dev-a",
                    DeviceName = "PC-A",
                },
            },
        };
        FourWayStatus unbornAligned = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Archive\Fresh",
            @"C:\vault\fresh",
            unbornDirtyRepo,
            unbornContext,
            "dev-b",
            isLocalOnlyMode: false);
        Assert.Equal(SyncHealth.Aligned, unbornAligned.Health);

        // 3. 远端升级为真实提交锚点：零提交仓干净时为 NeedPull，有未提交草稿时为 DirtyConflict。
        unbornContext.Manifest.Anchor = new RepoAnchor
        {
            Branch = "master",
            IsUnborn = false,
            CommitSha = new string('a', 40),
            ShortSha = "aaaaaaa",
            DeviceId = "dev-a",
            DeviceName = "PC-A",
        };
        unbornDirtyRepo.OriginUrl = "https://example.com/fresh.git";
        unbornDirtyRepo.AnchorExistsLocally = false;
        unbornDirtyRepo.AnchorExistsInRemote = true;

        FourWayStatus unbornDirtyConflict = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Archive\Fresh",
            @"C:\vault\fresh",
            unbornDirtyRepo,
            unbornContext,
            "dev-b",
            isLocalOnlyMode: false);
        Assert.Equal(SyncHealth.DirtyConflict, unbornDirtyConflict.Health);

        unbornDirtyRepo.UntrackedCount = 0;
        FourWayStatus unbornCanAlign = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Archive\Fresh",
            @"C:\vault\fresh",
            unbornDirtyRepo,
            unbornContext,
            "dev-b",
            isLocalOnlyMode: false);
        Assert.Equal(SyncHealth.NeedPull, unbornCanAlign.Health);

        // 4. 首次提交完成但尚未 push -u 建立上游跟踪分支 => NeedPush。
        RepoGitState firstCommitNoUpstream = new()
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            IsUnborn = false,
            Branch = "master",
            HeadSha = new string('b', 40),
            ShortSha = "bbbbbbb",
            OriginUrl = "https://example.com/fresh.git",
            HasUpstream = false,
            HasUnpushedHeadWithoutUpstream = true,
        };
        FourWayStatus needFirstPush = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Archive\Fresh",
            @"C:\vault\fresh",
            firstCommitNoUpstream,
            unbornContext,
            "dev-a",
            isLocalOnlyMode: false);
        Assert.Equal(SyncHealth.NeedPush, needFirstPush.Health);
    }

    [Fact]
    public void CodebaseInspector_EmptyNewlyCreatedRepo_ReturnsLowRisk()
    {
        string emptyRepo = Path.Combine(_sandboxDir, "brand-new-empty");
        Directory.CreateDirectory(emptyRepo);

        CodebaseInspectionReport report = CodebaseInspector.Inspect(
            emptyRepo,
            localization: new LocalizationService(LocalizationService.ZH_CN));

        Assert.Equal(0, report.SourceFileCount);
        Assert.Equal(0, report.TotalLinesOfCode);
        Assert.Equal(TokenRiskLevel.Low, report.RiskLevel);
        Assert.Equal(InitMode.Full, report.RecommendedInitMode);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxDir))
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
    }
}
