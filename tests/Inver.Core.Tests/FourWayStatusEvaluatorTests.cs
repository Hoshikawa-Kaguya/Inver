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
    public void Evaluate_AlignedAndMissingLocalAndPendingInit()
    {
        Assert.Equal(SyncHealth.Aligned, EvaluateCase().Health);

        Assert.Equal(
            SyncHealth.MissingLocalRepo,
            EvaluateCase(modifyRepo: r =>
            {
                r.DirectoryExists = false;
                r.IsValidGitRepo = false;
            }).Health);

        Assert.Equal(
            SyncHealth.PendingInit,
            EvaluateCase(
                initialized: false,
                modifyContext: c =>
                {
                    c.WorktreeExists = false;
                    c.BranchExists = false;
                    c.RemoteBranchExists = false;
                }).Health);
    }

    [Fact]
    public void Evaluate_BlockingConditions_FollowStrictPriorityOrder()
    {
        FourWayStatus alerted = EvaluateCase(modifyContext: c =>
        {
            c.Manifest!.SyncAlerts.Add(new SyncAlert // SAFE: CreateCleanContext 必初始化 Manifest。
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
        });
        Assert.Equal(SyncHealth.AlertIntercepted, alerted.Health);
        Assert.Single(alerted.ActiveAlertsForThisDevice);

        Assert.Equal(
            SyncHealth.ContextConflict,
            EvaluateCase(modifyContext: c => c.HasMergeConflict = true).Health);

        Assert.Equal(
            SyncHealth.MissingAnchor,
            EvaluateCase(
                anchorSha: OTHER_SHA,
                modifyRepo: r =>
                {
                    r.AnchorExistsLocally = false;
                    r.AnchorExistsInRemote = false;
                }).Health);

        Assert.Equal(
            SyncHealth.BranchMismatch,
            EvaluateCase(modifyRepo: r => r.Branch = "feature/new").Health);

        Assert.Equal(
            SyncHealth.RepoDiverged,
            EvaluateCase(modifyRepo: r =>
            {
                r.AheadCount = 2;
                r.BehindCount = 1;
            }).Health);

        Assert.Equal(
            SyncHealth.DirtyConflict,
            EvaluateCase(modifyRepo: r =>
            {
                r.UnstagedCount = 1;
                r.BehindCount = 1;
            }).Health);
    }

    [Fact]
    public void Evaluate_SyncDirections_DistinguishBothChangedNeedPushAndNeedPull()
    {
        Assert.Equal(
            SyncHealth.BothChanged,
            EvaluateCase(modifyContext: c =>
            {
                c.HasLocalChanges = true;
                c.BehindCount = 1;
            }).Health);

        Assert.Equal(
            SyncHealth.NeedPush,
            EvaluateCase(modifyContext: c => c.HasLocalChanges = true).Health);

        Assert.Equal(
            SyncHealth.NeedPull,
            EvaluateCase(modifyContext: c => c.BehindCount = 2).Health);

        // 上游跟踪分支指向异名主分支且存在未推送提交时，摘要应清晰提示原上游与目标分支。
        FourWayStatus differentUpstream = EvaluateCase(
            modifyRepo: r =>
            {
                r.Branch = "feat/topic";
                r.HasUpstream = false;
                r.UpstreamRef = "origin/main";
                r.UpstreamTracksDifferentBranch = true;
                r.HasUnpushedHeadWithoutUpstream = true;
            },
            modifyContext: c => c.Manifest!.Anchor!.Branch = "feat/topic"); // SAFE: EvaluateCase 必构造 Manifest 与 Anchor。
        Assert.Equal(SyncHealth.NeedPush, differentUpstream.Health);
        Assert.Contains("origin/main", differentUpstream.Summary, StringComparison.Ordinal);
        Assert.Contains("feat/topic", differentUpstream.Summary, StringComparison.Ordinal);
    }

    private static FourWayStatus EvaluateCase(
        bool initialized = true,
        string anchorSha = HEAD_SHA,
        Action<RepoGitState>? modifyRepo = null,
        Action<ContextGitState>? modifyContext = null)
    {
        ManagedProjectEntry project = new()
        {
            Id = "demo-123456",
            RelPath = "Projects/Demo",
            DisplayName = "Demo",
            Branch = "ctx/demo-123456",
            RepoUrl = "https://example.com/demo.git",
            Initialized = initialized,
        };
        RepoGitState repo = new()
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            Branch = "main",
            IsDetached = false,
            HeadSha = HEAD_SHA,
            ShortSha = HEAD_SHA[..7],
            HasUpstream = true,
            UpstreamRef = "origin/main",
            AnchorExistsLocally = true,
            AnchorExistsInRemote = true,
        };
        ContextGitState context = new()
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

        modifyRepo?.Invoke(repo);
        modifyContext?.Invoke(context);

        return FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Projects\Demo",
            @"C:\vault\projects\demo",
            repo,
            context,
            DEVICE_A,
            isLocalOnlyMode: false);
    }
}
