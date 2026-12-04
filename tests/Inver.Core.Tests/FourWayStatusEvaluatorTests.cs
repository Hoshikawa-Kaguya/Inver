using Inver.Core.Domain;
using Inver.Core.Sync;
using Xunit;

namespace Inver.Core.Tests;

public sealed class FourWayStatusEvaluatorTests
{
    private const string DEVICE_A = "dev-a";
    private const string HEAD_SHA = "1111111111111111111111111111111111111111";
    private const string OTHER_SHA = "2222222222222222222222222222222222222222";

    [Fact]
    public void Evaluate_ReturnsAligned_WhenRepoAndContextMatchCleanly()
    {
        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            CreateCleanContext(HEAD_SHA),
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.Aligned, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsMissingLocalRepo_WhenDirectoryAbsent()
    {
        RepoGitState repo = new()
        {
            DirectoryExists = false,
            IsValidGitRepo = false,
        };

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            repo,
            CreateCleanContext(HEAD_SHA),
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.MissingLocalRepo, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsPendingInit_WhenNotInitializedAndNoBranchExists()
    {
        ContextGitState context = new()
        {
            WorktreeExists = false,
            BranchExists = false,
            RemoteBranchExists = false,
        };

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: false),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            context,
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.PendingInit, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsAlertIntercepted_WhenUnresolvedAlertTargetsCurrentDevice()
    {
        ContextGitState context = CreateCleanContext(HEAD_SHA);
        context.Manifest!.SyncAlerts.Add(new SyncAlert // SAFE: CreateCleanContext 必初始化 Manifest。
        {
            Id = "alert-1",
            Kind = SyncAlertKind.MissingAnchorCommit,
            TargetDeviceId = DEVICE_A,
            TargetDeviceName = "Desktop-A",
            CreatedByDeviceId = "dev-b",
            CreatedByDeviceName = "Laptop-B",
            Message = "请回源补推",
            Resolved = false,
        });

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            context,
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.AlertIntercepted, status.Health);
        Assert.Single(status.ActiveAlertsForThisDevice);
    }

    [Fact]
    public void Evaluate_ReturnsMissingAnchor_WhenAnchorAbsentInOriginAndLocal()
    {
        RepoGitState repo = CreateCleanRepo();
        repo.AnchorExistsLocally = false;
        repo.AnchorExistsInRemote = false;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            repo,
            CreateCleanContext(OTHER_SHA),
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.MissingAnchor, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsBranchMismatch_WhenLocalBranchDiffersFromAnchor()
    {
        RepoGitState repo = CreateCleanRepo();
        repo.Branch = "feature/new";

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            repo,
            CreateCleanContext(HEAD_SHA),
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.BranchMismatch, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsRepoDiverged_WhenAheadAndBehindBothPositive()
    {
        RepoGitState repo = CreateCleanRepo();
        repo.AheadCount = 2;
        repo.BehindCount = 1;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            repo,
            CreateCleanContext(HEAD_SHA),
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.RepoDiverged, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsDirtyConflict_WhenLocalDirtyAndRemoteAhead()
    {
        RepoGitState repo = CreateCleanRepo();
        repo.UnstagedCount = 1;
        repo.BehindCount = 1;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            repo,
            CreateCleanContext(HEAD_SHA),
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.DirtyConflict, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsBothChanged_WhenLocalAndRemoteContextDiverged()
    {
        ContextGitState context = CreateCleanContext(HEAD_SHA);
        context.HasLocalChanges = true;
        context.BehindCount = 1;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            context,
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.BothChanged, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsNeedPush_WhenOnlyContextChangedWithoutCodeChanges()
    {
        ContextGitState context = CreateCleanContext(HEAD_SHA);
        context.HasLocalChanges = true;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            context,
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.NeedPush, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsNeedPull_WhenRemoteContextAheadAndLocalClean()
    {
        ContextGitState context = CreateCleanContext(HEAD_SHA);
        context.BehindCount = 2;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            context,
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.NeedPull, status.Health);
    }

    [Fact]
    public void Evaluate_ReturnsContextConflict_WhenMergeConflictActive()
    {
        ContextGitState context = CreateCleanContext(HEAD_SHA);
        context.HasMergeConflict = true;

        FourWayStatus status = FourWayStatusEvaluator.Evaluate(
            CreateProject(initialized: true),
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            CreateCleanRepo(),
            context,
            DEVICE_A,
            isLocalOnlyMode: false);

        Assert.Equal(SyncHealth.ContextConflict, status.Health);
    }

    private static ManagedProjectEntry CreateProject(bool initialized)
    {
        return new ManagedProjectEntry
        {
            Id = "demo-123456",
            RelPath = "Projects/Demo",
            DisplayName = "Demo",
            Branch = "ctx/demo-123456",
            RepoUrl = "https://example.com/demo.git",
            Initialized = initialized,
        };
    }

    private static RepoGitState CreateCleanRepo()
    {
        return new RepoGitState
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            Branch = "main",
            IsDetached = false,
            HeadSha = HEAD_SHA,
            ShortSha = HEAD_SHA[..7],
            HasUpstream = true,
            UpstreamRef = "origin/main",
            AheadCount = 0,
            BehindCount = 0,
            AnchorExistsLocally = true,
            AnchorExistsInRemote = true,
        };
    }

    private static ContextGitState CreateCleanContext(string anchorSha)
    {
        return new ContextGitState
        {
            WorktreeExists = true,
            BranchExists = true,
            RemoteBranchExists = true,
            Manifest = new ProjectManifest
            {
                ProjectId = "demo-123456",
                RelPath = "Projects/Demo",
                Anchor = new RepoAnchor
                {
                    Branch = "main",
                    IsDetached = false,
                    CommitSha = anchorSha,
                    ShortSha = anchorSha[..7],
                    DeviceId = "dev-other",
                    DeviceName = "Other-PC",
                },
            },
        };
    }
}
