using Inver.App.Tui;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Inver.Security;
using Xunit;

namespace Inver.App.Tests;

public sealed class TuiDashboardFormatterTests
{
    [Fact]
    public void BuildHeaderBadgesBannerAndDetails_HonorsUnifiedLocalizationService()
    {
        LocalConfig config = new()
        {
            DeviceId = "dev-win",
            DeviceName = "Desktop-Win",
            Mode = VaultMode.Synced,
            VaultRemote = "git@host:user/inver-vault.git",
        };

        FourWayStatus alertedStatus = new()
        {
            Project = new ManagedProjectEntry
            {
                Id = "proj-1",
                RelPath = "Projects/Tool/ProcMaid",
                Branch = "ctx/proj-1",
                Initialized = true,
            },
            LocalRepoPath = @"D:\DEV\Projects\Tool\ProcMaid",
            WorktreePath = @"C:\vault\wt\proj-1",
            LocalRepo = new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = true,
                Branch = "main",
                ShortSha = "9f8e7d6",
                AheadCount = 2,
            },
            Context = new ContextGitState
            {
                WorktreeExists = true,
                BranchExists = true,
                Manifest = new ProjectManifest
                {
                    ProjectId = "proj-1",
                    RelPath = "Projects/Tool/ProcMaid",
                    Anchor = new RepoAnchor
                    {
                        Branch = "main",
                        ShortSha = "9f8e7d6",
                        DeviceName = "Desktop-Win",
                    },
                },
            },
            Health = SyncHealth.AlertIntercepted,
            Summary = "pending alert",
            RecommendedAction = "push code first",
            AllUnresolvedAlerts =
            [
                new SyncAlert
                {
                    Id = "alert-1",
                    TargetDeviceId = "dev-win",
                    TargetDeviceName = "Desktop-Win",
                    Message = "missing anchor commit",
                },
            ],
        };

        KeyStoreStatus keyStatus = new()
        {
            IsAvailable = true,
            BackendName = "Windows Credential Manager",
            SecurityNote = "OS keyring active",
        };

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        LocalizationService enLoc = new(LocalizationService.EN_US);

        Assert.Contains("设备: Desktop-Win", TuiDashboardFormatter.BuildHeaderTitle("0.1.0", config, zhLoc), StringComparison.Ordinal);
        Assert.Contains("Device: Desktop-Win", TuiDashboardFormatter.BuildHeaderTitle("0.1.0", config, enLoc), StringComparison.Ordinal);

        Assert.Equal("[未克隆]", TuiDashboardFormatter.GetHealthBadge(SyncHealth.MissingLocalRepo, zhLoc));
        Assert.Equal("[NoClone]", TuiDashboardFormatter.GetHealthBadge(SyncHealth.MissingLocalRepo, enLoc));
        Assert.Equal("[!]", TuiDashboardFormatter.GetHealthBadge(SyncHealth.AlertIntercepted, enLoc));

        (string zhBanner, bool hasZhAlerts) = TuiDashboardFormatter.BuildAlertBanner([alertedStatus], zhLoc);
        (string enBanner, bool hasEnAlerts) = TuiDashboardFormatter.BuildAlertBanner([alertedStatus], enLoc);
        Assert.True(hasZhAlerts);
        Assert.True(hasEnAlerts);
        Assert.Contains("同步告警 (1)", zhBanner, StringComparison.Ordinal);
        Assert.Contains("SYNC ALERT (1)", enBanner, StringComparison.Ordinal);

        string enDetails = TuiDashboardFormatter.BuildProjectDetailText(alertedStatus, keyStatus, 3, enLoc);
        Assert.Contains("Projects/Tool/ProcMaid", enDetails, StringComparison.Ordinal);
        Assert.Contains("9f8e7d6", enDetails, StringComparison.Ordinal);
        Assert.Contains("Windows Credential Manager", enDetails, StringComparison.Ordinal);
        Assert.Contains("missing anchor commit", enDetails, StringComparison.Ordinal);
        Assert.Contains("clean", enDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("dirty=", enDetails, StringComparison.OrdinalIgnoreCase);

        // 验证存在未提交改动时清晰展示语义文案与改动文件数，不再出现单字“脏”与裸 True/False。
        alertedStatus.LocalRepo.UnstagedCount = 2;
        alertedStatus.LocalRepo.UntrackedCount = 1;
        alertedStatus.Context.HasLocalChanges = true;
        string zhDetails = TuiDashboardFormatter.BuildProjectDetailText(alertedStatus, keyStatus, 3, zhLoc);
        Assert.Contains("有未提交改动 (3)", zhDetails, StringComparison.Ordinal);
        Assert.Contains("有未提交改动)", zhDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("脏=", zhDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("True", zhDetails, StringComparison.Ordinal);

        (_, bool emptyAlerts) = TuiDashboardFormatter.BuildAlertBanner([], enLoc);
        Assert.False(emptyAlerts);
    }
}
