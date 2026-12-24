using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Inver.App.Tui;
using Inver.Core;
using Inver.Core.Configuration;
using Inver.Core.Discovery;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Inver.Rules;
using Inver.Security;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Xunit;

namespace Inver.App.Tests;

[Collection("TerminalGui")]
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

        string zhTitle = TuiDashboardFormatter.BuildHeaderTitle(InverVersion.Current, config, zhLoc);
        string enTitle = TuiDashboardFormatter.BuildHeaderTitle(InverVersion.Current, config, enLoc);
        Assert.Contains($"Inver v{InverVersion.Current}", zhTitle, StringComparison.Ordinal);
        Assert.Contains("设备: Desktop-Win", zhTitle, StringComparison.Ordinal);
        Assert.Contains($"Inver v{InverVersion.Current}", enTitle, StringComparison.Ordinal);
        Assert.Contains("Device: Desktop-Win", enTitle, StringComparison.Ordinal);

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
        Assert.Contains(@"Context Path    : C:\vault\wt\proj-1", enDetails, StringComparison.Ordinal);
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
        Assert.Contains(@"存放路径 : C:\vault\wt\proj-1", zhDetails, StringComparison.Ordinal);
        Assert.Contains("有未提交改动 (3)", zhDetails, StringComparison.Ordinal);
        Assert.Contains("有未提交改动)", zhDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("脏=", zhDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("True", zhDetails, StringComparison.Ordinal);

        alertedStatus.Context.WorktreeExists = false;
        string zhPendingPath = TuiDashboardFormatter.BuildProjectDetailText(alertedStatus, keyStatus, 0, zhLoc);
        string enPendingPath = TuiDashboardFormatter.BuildProjectDetailText(alertedStatus, keyStatus, 0, enLoc);
        Assert.Contains(@"存放路径 : 尚未创建 (C:\vault\wt\proj-1)", zhPendingPath, StringComparison.Ordinal);
        Assert.Contains(@"Context Path    : Not created yet (C:\vault\wt\proj-1)", enPendingPath, StringComparison.Ordinal);

        (_, bool emptyAlerts) = TuiDashboardFormatter.BuildAlertBanner([], enLoc);
        Assert.False(emptyAlerts);
    }

    [Fact]
    public void BindMainWindowShortcuts_FiresOnceEvenWhenListViewFocused_And_DoesNotHijackModalTextField()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");

        List<string> fired = [];
        using Window window = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };

        FrameView leftFrame = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Percent(40),
            Height = Dim.Fill(1),
        };
        ListView projectList = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };
        projectList.SetSource(new ObservableCollection<string>(
        [
            "[↑] Projects/Agent/Inver",
            "[○] Projects/BotProjects/Sora",
            "[↑] Projects/Hsin",
        ]));
        leftFrame.Add(projectList);

        FrameView rightFrame = new()
        {
            X = Pos.Right(leftFrame),
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(1),
        };
        ListView detailList = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };
        detailList.SetSource(new ObservableCollection<string>(["uncommitted changes", "Under test"]));
        rightFrame.Add(detailList);

        StatusBar statusBar = new(
        [
            new Shortcut(Key.U, "Push", () => fired.Add("U")),
            new Shortcut(Key.B, "Blank", () => fired.Add("B")),
            new Shortcut(Key.F5, "Refresh", () => fired.Add("F5")),
        ]);

        Dictionary<KeyCode, Action> handlers = new()
        {
            [KeyCode.U] = () => fired.Add("U"),
            [KeyCode.B] = () => fired.Add("B"),
            [KeyCode.F5] = () => fired.Add("F5"),
        };
        InverTuiHost.BindMainWindowShortcuts(window, app, handlers);

        window.Add(leftFrame, rightFrame, statusBar);
        app.Begin(window);
        projectList.SelectedItem = 0;

        // 1. 焦点在 ProjectList 时按 u / Shift+U / b / F5 均应恰好触发一次，不被 ListView 吞键也不重复触发。
        projectList.SetFocus();
        foreach ((Key key, string expected) in new (Key, string)[]
        {
            (Key.U, "U"),
            (Key.U.WithShift, "U"),
            (Key.B, "B"),
            (Key.F5, "F5"),
        })
        {
            fired.Clear();
            Assert.True(app.Keyboard.RaiseKeyDownEvent(key));
            Assert.Equal([expected], fired);
        }

        // 2. 焦点在 DetailList（含 u 开头文本行）时按 u 仍应精确触发 Push 一次。
        detailList.SetFocus();
        fired.Clear();
        Assert.True(app.Keyboard.RaiseKeyDownEvent(Key.U));
        Assert.Equal(["U"], fired);

        // 3. 弹出模态对话框且焦点在 TextField 时，按 u / b 必须输入进文本框，绝不劫持触发主窗口快捷键。
        using Dialog modal = new()
        {
            Width = 40,
            Height = 8,
        };
        TextField field = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
        };
        modal.Add(field);
        app.Begin(modal);
        field.SetFocus();

        fired.Clear();
        _ = app.Keyboard.RaiseKeyDownEvent(Key.U);
        _ = app.Keyboard.RaiseKeyDownEvent(Key.B);
        Assert.Empty(fired);
        Assert.Equal("ub", field.Text);
    }

    [Fact]
    public void TuiThemeManager_AppliesUnderlinedMnemonicMenuAndCreatesCleanShortcuts()
    {
        TuiThemeManager.ApplyTheme(TuiThemeMode.Dark);
        Terminal.Gui.Drawing.Scheme menuScheme = Terminal.Gui.Configuration.SchemeManager.GetScheme(Terminal.Gui.Drawing.Schemes.Menu);
        Assert.True((menuScheme.HotNormal.Style & Terminal.Gui.Drawing.TextStyle.Underline) != 0);

        Shortcut configShortcut = TuiThemeManager.CreateMnemonicShortcut("C_onfig", () => { });
        Assert.False(configShortcut.BindKeyToApplication);
        Assert.NotNull(configShortcut.KeyView);
        Assert.False(configShortcut.KeyView!.Visible);
        Assert.NotNull(configShortcut.CommandView);
        Assert.Equal(new System.Text.Rune('_'), configShortcut.CommandView!.HotKeySpecifier);

        Shortcut refreshShortcut = TuiThemeManager.CreateFunctionKeyShortcut(Key.F5, "Refresh", () => { });
        Assert.Equal(Key.F5, refreshShortcut.Key);
        Assert.False(refreshShortcut.BindKeyToApplication);

        Assert.Equal("ansi", TuiThemeManager.ResolveDriverName(TerminalDriverMode.Auto));
        Assert.Equal("ansi", TuiThemeManager.ResolveDriverName(TerminalDriverMode.Ansi));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("windows", TuiThemeManager.ResolveDriverName(TerminalDriverMode.Windows));
        }
    }

    [Fact]
    public void TuiAsyncBridge_DoesNotDeadlockInsideMainLoopSyncContext()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");
        using Window window = new();

        int observedValue = 0;
        bool syncContextPresent = false;
        app.AddTimeout(TimeSpan.FromMilliseconds(20), () =>
        {
            syncContextPresent = SynchronizationContext.Current is not null;
            observedValue = TuiAsyncBridge.RunOffUiContext(async () =>
            {
                await Task.Delay(25);
                return 73;
            });
            app.RequestStop(window);
            return false;
        });

        app.Run(window);

        Assert.True(syncContextPresent);
        Assert.Equal(73, observedValue);
    }

    [Fact]
    public void LeakBlockedDialog_GroupsMultiLineFindingsByFile_And_WholeFileWithKnownSecretsClearsCurrentMatchesOnly()
    {
        string knownHash1 = Inver.Core.Security.LeakExemptionMatcher.ComputeMatchSha256("sample-handle-1");
        string knownHash2 = Inver.Core.Security.LeakExemptionMatcher.ComputeMatchSha256("other-real-secret-2");
        string regexHash = Inver.Core.Security.LeakExemptionMatcher.ComputeMatchSha256("sk-proj-fake12345678901234567890");

        List<Inver.Core.Security.SecretLeakFinding> rawFindings =
        [
            new()
            {
                RelativePath = "archive/research.md",
                LineNumber = 93,
                RuleName = Inver.Core.Security.SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE,
                MaskedPreview = "samp***-1",
                MatchSha256 = knownHash1,
            },
            new()
            {
                RelativePath = "notes/other.md",
                LineNumber = 12,
                RuleName = "OpenAiApiKey",
                MaskedPreview = "sk-p***90",
                MatchSha256 = regexHash,
            },
            new()
            {
                RelativePath = "archive\\research.md",
                LineNumber = 83,
                RuleName = Inver.Core.Security.SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE,
                MaskedPreview = "samp***-1",
                MatchSha256 = knownHash1,
            },
            new()
            {
                RelativePath = "archive/research.md",
                LineNumber = 85,
                RuleName = Inver.Core.Security.SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE,
                MaskedPreview = "samp***-1",
                MatchSha256 = knownHash1,
            },
        ];

        List<LeakFindingFileGroup> groups = SyncBlockDialogs.GroupFindingsByFile(rawFindings);
        Assert.Equal(2, groups.Count);
        Assert.Equal("archive/research.md", groups[0].RelativePath);
        Assert.Equal([83, 85, 93], [.. groups[0].Findings.Select(f => f.LineNumber)]);
        Assert.True(groups[0].HasKnownProjectSecret);
        Assert.Equal(3, groups[0].KnownProjectSecretCount);
        Assert.Equal("notes/other.md", groups[1].RelativePath);
        Assert.False(groups[1].HasKnownProjectSecret);

        // 开发者经高危二次确认同意整文件放行后：生成 1 条 WholeFile + 去重后的 1 条精确已知凭据指纹豁免。
        List<LeakExemptionEntry> approved = SyncBlockDialogs.BuildWholeFileExemptions(groups[0], "Desktop-Win", includeKnownSecrets: true);
        Assert.Equal(2, approved.Count);
        Assert.Contains(approved, e => e.Scope == LeakExemptionScope.WholeFile);
        Assert.Contains(approved, e => e.Scope == LeakExemptionScope.Finding && e.MatchSha256 == knownHash1);

        // 重试推送扫描：同一文件原有 3 行均放行，另一文件不受影响；且后续在该文件粘入的新真实密钥仍会被拦截。
        IReadOnlyList<Inver.Core.Security.SecretLeakFinding> afterRetry =
            Inver.Core.Security.LeakExemptionMatcher.FilterFindings(rawFindings, approved);
        Assert.Single(afterRetry);
        Assert.Equal("notes/other.md", afterRetry[0].RelativePath);

        Inver.Core.Security.SecretLeakFinding futureSecret = new()
        {
            RelativePath = "archive/research.md",
            LineNumber = 120,
            RuleName = Inver.Core.Security.SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE,
            MaskedPreview = "othe***-2",
            MatchSha256 = knownHash2,
        };
        Assert.False(Inver.Core.Security.LeakExemptionMatcher.IsExempted(futureSecret, approved));
    }

    [Fact]
    public void SystemDirectoryOpener_BuildsCrossPlatformStartInfo_And_HandlesMissingDirectory()
    {
        ProcessStartInfo winInfo = SystemDirectoryOpener.BuildOpenDirectoryStartInfo(
            @"C:\Users\Demo User\vault\worktrees\projects\demo\",
            OSPlatform.Windows);
        Assert.Equal("explorer.exe", winInfo.FileName);
        Assert.False(winInfo.UseShellExecute);
        Assert.Single(winInfo.ArgumentList);
        Assert.Equal(@"C:\Users\Demo User\vault\worktrees\projects\demo", winInfo.ArgumentList[0]);

        ProcessStartInfo winDriveRoot = SystemDirectoryOpener.BuildOpenDirectoryStartInfo(@"C:\", OSPlatform.Windows);
        Assert.Equal(@"C:\", winDriveRoot.ArgumentList[0]);

        ProcessStartInfo macInfo = SystemDirectoryOpener.BuildOpenDirectoryStartInfo(
            "/Users/demo/inver vault/",
            OSPlatform.OSX);
        Assert.Equal("open", macInfo.FileName);
        Assert.Equal("/Users/demo/inver vault", macInfo.ArgumentList[0]);

        ProcessStartInfo linuxInfo = SystemDirectoryOpener.BuildOpenDirectoryStartInfo(
            "/home/demo/inver vault/",
            OSPlatform.Linux);
        Assert.Equal("xdg-open", linuxInfo.FileName);
        Assert.True(linuxInfo.RedirectStandardInput);
        Assert.True(linuxInfo.RedirectStandardOutput);
        Assert.True(linuxInfo.RedirectStandardError);
        Assert.Equal("/home/demo/inver vault", linuxInfo.ArgumentList[0]);

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        string missingDir = Path.Combine(Path.GetTempPath(), $"inver-missing-{Guid.NewGuid():N}");
        (bool opened, string message) = SystemDirectoryOpener.TryOpenDirectory(missingDir, zhLoc);
        Assert.False(opened);
        Assert.Contains("尚未创建", message, StringComparison.Ordinal);
    }

    [Fact]
    public void BannerOmitsTranslatedBrandName_And_BatchSyncSummaryFormatsCountsAndIssues()
    {
        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        LocalizationService enLoc = new(LocalizationService.EN_US);

        string zhBanner = zhLoc.Format("cli.banner", InverVersion.Current);
        Assert.StartsWith($"Inver v{InverVersion.Current}", zhBanner, StringComparison.Ordinal);
        Assert.DoesNotContain("逆元", zhBanner, StringComparison.Ordinal);

        FourWayStatus projA = new()
        {
            Project = new ManagedProjectEntry { Id = "proj-a", RelPath = "Projects/Alpha", Initialized = true },
            Health = SyncHealth.NeedPush,
        };
        FourWayStatus projB = new()
        {
            Project = new ManagedProjectEntry { Id = "proj-b", RelPath = "Projects/Beta", Initialized = true },
            Health = SyncHealth.Aligned,
        };
        FourWayStatus projC = new()
        {
            Project = new ManagedProjectEntry { Id = "proj-c", RelPath = "Projects/Gamma", Initialized = true },
            Health = SyncHealth.MissingLocalRepo,
        };

        BatchSyncRunSummary summary = new()
        {
            Mode = "sync",
            TotalTargets = 3,
            SkippedUninitialized = 1,
        };
        summary.RecordResult(projA, new SyncOperationResult { Project = projA.Project, Outcome = SyncOutcome.Pushed, Message = "ok" });
        summary.RecordResult(projB, new SyncOperationResult { Project = projB.Project, Outcome = SyncOutcome.UpToDate, Message = "up-to-date" });
        summary.RecordResult(projC, new SyncOperationResult { Project = projC.Project, Outcome = SyncOutcome.Blocked, Message = "not cloned", NextStepHint = "clone first" });

        Assert.Equal(1, summary.UpdatedCount);
        Assert.Equal(1, summary.UpToDateCount);
        Assert.Single(summary.Issues);
        Assert.Equal("proj-c", summary.FirstIssueProjectId);

        string zhReport = summary.FormatReport(zhLoc);
        Assert.Contains("批量 SYNC", zhReport, StringComparison.Ordinal);
        Assert.Contains("Projects/Gamma", zhReport, StringComparison.Ordinal);
        Assert.Contains("clone first", zhReport, StringComparison.Ordinal);

        string enReport = summary.FormatReport(enLoc);
        Assert.Contains("Batch SYNC", enReport, StringComparison.Ordinal);
        Assert.Contains("Projects/Gamma", enReport, StringComparison.Ordinal);

        BatchSyncRunSummary cleanSummary = new() { Mode = "pull", TotalTargets = 1, SkippedUninitialized = 0 };
        cleanSummary.RecordResult(projB, new SyncOperationResult { Project = projB.Project, Outcome = SyncOutcome.UpToDate, Message = "ok" });
        Assert.Null(cleanSummary.FirstIssueProjectId);
        Assert.Contains("无阻断或异常", cleanSummary.FormatReport(zhLoc), StringComparison.Ordinal);
        Assert.Contains("no blocks or errors", cleanSummary.FormatReport(enLoc), StringComparison.Ordinal);
    }

    [Fact]
    public void BatchSyncPickerDialog_DispatchesKeyboardShortcuts_S_P_U_AndEsc()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(100, 30);

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        List<FourWayStatus> statuses =
        [
            new() { Project = new ManagedProjectEntry { Id = "p1", RelPath = "Projects/P1", Initialized = true }, Health = SyncHealth.NeedPull },
            new() { Project = new ManagedProjectEntry { Id = "p2", RelPath = "Projects/P2", Initialized = true }, Health = SyncHealth.NeedPush },
            new() { Project = new ManagedProjectEntry { Id = "p3", RelPath = "Projects/P3", Initialized = false }, Health = SyncHealth.PendingInit },
        ];

        string? RunWithKey(Key keyToPress)
        {
            string? picked = "UNSET";
            using Window host = new() { Width = Dim.Fill(), Height = Dim.Fill() };
            bool launched = false;
            bool keySent = false;

            app.AddTimeout(TimeSpan.FromMilliseconds(30), () =>
            {
                if (!launched && ReferenceEquals(app.TopRunnableView, host))
                {
                    launched = true;
                    _ = Task.Run(() => app.Invoke(() =>
                    {
                        picked = SyncBlockDialogs.ShowBatchSyncPickerDialog(app, statuses, zhLoc);
                        app.RequestStop(host);
                    }));
                    return true;
                }

                if (launched && !keySent && app.TopRunnableView is Dialog)
                {
                    keySent = true;
                    _ = app.Keyboard.RaiseKeyDownEvent(keyToPress);
                    return false;
                }

                return true;
            });

            app.Run(host);
            return picked;
        }

        Assert.Equal("sync", RunWithKey(Key.S));
        Assert.Equal("pull", RunWithKey(Key.P));
        Assert.Equal("push", RunWithKey(Key.U));
        Assert.Null(RunWithKey(Key.Esc));
    }

    [Fact]
    public void ScanEnrollDialog_DefaultsAllUnchecked_DisablesEnrollAtZero_AndShowsOfflineWarning()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(100, 30);

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        List<DiscoveredRepo> discovered =
        [
            new() { RelPath = "Projects/Alpha", FullPath = @"D:\DEV\Projects\Alpha", DisplayName = "Alpha" },
            new() { RelPath = "Projects/Beta", FullPath = @"D:\DEV\Projects\Beta", DisplayName = "Beta" },
        ];

        string enrollText = zhLoc.GetString("tui.scan.btn.enroll_selected");
        string fallbackWarningText = zhLoc.GetString("tui.scan.meta_sync_fallback");

        // 1. 默认全不选：0 项勾选时「纳管选中」必须禁用，且开启离线降级标志时顶部须渲染提示文案。
        bool? initialEnrollEnabled = null;
        bool warningVisible = false;
        string? initialHeaderText = null;
        List<DiscoveredRepo> cancelledPick = RunScanDialogScenario(
            app,
            discovered,
            zhLoc,
            metaSyncFallbackWarning: true,
            dialog =>
            {
                Button? enrollBtn = FindDescendant<Button>(dialog, b => string.Equals(b.Text, enrollText, StringComparison.Ordinal));
                initialEnrollEnabled = enrollBtn?.Enabled;
                warningVisible = FindDescendant<Label>(dialog, l => string.Equals(l.Text, fallbackWarningText, StringComparison.Ordinal)) is not null;
                Label? header = FindDescendant<Label>(dialog, l => l.Text.Contains("0 / 2", StringComparison.Ordinal));
                initialHeaderText = header?.Text;
                _ = app.Keyboard.RaiseKeyDownEvent(Key.Esc);
            });

        Assert.False(initialEnrollEnabled);
        Assert.True(warningVisible);
        Assert.NotNull(initialHeaderText);
        Assert.Empty(cancelledPick);

        // 2. 仅用 Space 勾选首项后：「纳管选中」恢复可用，点击确认只返回这 1 项而非全部。
        bool? enabledAfterToggle = null;
        string? headerAfterToggle = null;
        List<DiscoveredRepo> picked = RunScanDialogScenario(
            app,
            discovered,
            zhLoc,
            metaSyncFallbackWarning: false,
            dialog =>
            {
                _ = app.Keyboard.RaiseKeyDownEvent(Key.Space);
                Button? enrollBtn = FindDescendant<Button>(dialog, b => string.Equals(b.Text, enrollText, StringComparison.Ordinal));
                enabledAfterToggle = enrollBtn?.Enabled;
                headerAfterToggle = FindDescendant<Label>(dialog, l => l.Text.Contains("1 / 2", StringComparison.Ordinal))?.Text;
                Assert.NotNull(enrollBtn);
                enrollBtn!.SetFocus();
                _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
            });

        Assert.True(enabledAfterToggle);
        Assert.NotNull(headerAfterToggle);
        Assert.Single(picked);
        Assert.Equal("Projects/Alpha", picked[0].RelPath);
    }

    [Fact]
    public void HeaderAndBanner_RespectsSyncAlertOverUpdateAndOutdatedRulesPriority()
    {
        LocalConfig config = new()
        {
            DeviceId = "dev-win",
            DeviceName = "Desktop-Win",
            Mode = VaultMode.Synced,
            VaultRemote = "git@host:user/inver-vault.git",
        };
        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        LocalizationService enLoc = new(LocalizationService.EN_US);

        string titleWithBadges = TuiDashboardFormatter.BuildHeaderTitle("0.1.0", config, zhLoc, "0.2.0", 2);
        Assert.Contains("[↑v0.2.0]", titleWithBadges, StringComparison.Ordinal);
        Assert.Contains("[R↑]", titleWithBadges, StringComparison.Ordinal);

        // 1. 仅有新版本时：顶部横幅展示新版本提示。
        (string updateBanner, bool hasAlert1) = TuiDashboardFormatter.BuildAlertBanner([], zhLoc, "0.1.0", "0.2.0", 0);
        Assert.False(hasAlert1);
        Assert.Contains("0.2.0", updateBanner, StringComparison.Ordinal);
        Assert.Contains("[V]", updateBanner, StringComparison.Ordinal);

        // 2. 仅有规则待更新时：顶部横幅展示规则待更新提示。
        (string rulesBanner, bool hasAlert2) = TuiDashboardFormatter.BuildAlertBanner([], enLoc, "0.1.0", null, 2);
        Assert.False(hasAlert2);
        Assert.Contains("2", rulesBanner, StringComparison.Ordinal);
        Assert.Contains("[R]", rulesBanner, StringComparison.Ordinal);

        // 3. 新版本与规则待更新并存时：合并为一行紧凑提示。
        (string bothBanner, bool hasAlert3) = TuiDashboardFormatter.BuildAlertBanner([], zhLoc, "0.1.0", "0.2.0", 1);
        Assert.False(hasAlert3);
        Assert.Contains("[V]", bothBanner, StringComparison.Ordinal);
        Assert.Contains("[R]", bothBanner, StringComparison.Ordinal);

        // 4. 存在未决跨机同步告警时：同步告警必须优先占横幅，不被更新或规则提示覆盖。
        FourWayStatus alerted = new()
        {
            Project = new ManagedProjectEntry
            {
                Id = "p-alert",
                RelPath = "Projects/Critical",
                Initialized = true,
            },
            Health = SyncHealth.AlertIntercepted,
            AllUnresolvedAlerts =
            [
                new SyncAlert
                {
                    Id = "a-1",
                    TargetDeviceId = "dev-win",
                    TargetDeviceName = "Desktop-Win",
                    Message = "push required",
                },
            ],
        };
        (string priorityBanner, bool hasAlert4) = TuiDashboardFormatter.BuildAlertBanner([alerted], zhLoc, "0.1.0", "0.2.0", 2);
        Assert.True(hasAlert4);
        Assert.Contains("同步告警 (1)", priorityBanner, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesDialog_WhenOutdatedRulesExist_ShowsNoticeAndPreselectsOnlyOutdatedInstalledAgents()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(110, 30);

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        List<AgentBindingStatus> statuses =
        [
            new()
            {
                Target = new AgentBindingTarget
                {
                    Kind = AgentKind.Antigravity,
                    Name = "Antigravity",
                    CliBinaryName = "agy",
                    RulesFilePath = @"C:\demo\GEMINI.md",
                    McpConfigFilePath = @"C:\demo\mcp.json",
                },
                RulesInstalled = true,
                RulesVersion = 2,
                RulesLanguageCode = "zh-CN",
                RulesUpToDate = false,
                McpRegistered = true,
                McpCommand = @"C:\Tools\inver.exe",
                McpCommandValid = true,
            },
            new()
            {
                Target = new AgentBindingTarget
                {
                    Kind = AgentKind.ClaudeCode,
                    Name = "Claude Code",
                    CliBinaryName = "claude",
                    RulesFilePath = @"C:\demo\CLAUDE.md",
                    McpConfigFilePath = @"C:\demo\claude.json",
                },
                RulesInstalled = true,
                RulesVersion = RuleBlockPatcher.CURRENT_RULE_VERSION,
                RulesLanguageCode = "zh-CN",
                RulesUpToDate = true,
                McpRegistered = true,
                McpCommand = @"C:\Tools\inver.exe",
                McpCommandValid = true,
            },
            new()
            {
                Target = new AgentBindingTarget
                {
                    Kind = AgentKind.Codex,
                    Name = "Codex",
                    CliBinaryName = "codex",
                    RulesFilePath = @"C:\demo\AGENTS.md",
                    McpConfigFilePath = @"C:\demo\config.toml",
                },
                RulesInstalled = false,
                RulesVersion = 0,
                RulesUpToDate = false,
                McpRegistered = false,
            },
        ];

        bool noticeVisible = false;
        (string? action, List<AgentKind> selected, string _) = (null, [], string.Empty);

        using Window host = new()
        {
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };
        bool launched = false;
        bool interacted = false;

        app.AddTimeout(TimeSpan.FromMilliseconds(30), () =>
        {
            if (!launched && ReferenceEquals(app.TopRunnableView, host))
            {
                launched = true;
                _ = Task.Run(() => app.Invoke(() =>
                {
                    (action, selected, _) = SyncBlockDialogs.ShowRulesDialog(app, statuses, zhLoc);
                    app.RequestStop(host);
                }));
                return true;
            }

            if (launched && !interacted && app.TopRunnableView is Dialog dialog)
            {
                interacted = true;
                noticeVisible = FindDescendant<Label>(dialog, l => l.Text.Contains("[待更新]", StringComparison.Ordinal)) is not null;
                Button? injectBtn = FindDescendant<Button>(
                    dialog,
                    b => string.Equals(b.Text, zhLoc.GetString("tui.rules.btn.inject_selected"), StringComparison.Ordinal));
                Assert.NotNull(injectBtn);
                injectBtn!.SetFocus();
                _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
                return false;
            }

            return true;
        });

        app.Run(host);

        Assert.True(noticeVisible);
        Assert.Equal("inject", action);
        Assert.Single(selected);
        Assert.Equal(AgentKind.Antigravity, selected[0]);
    }

    [Fact]
    public void HeaderAndAlertBanner_WhenBrokenMcpExists_ShowsMcpBadgeAndRepairBannerWithoutOverridingAlerts()
    {
        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        LocalConfig config = new()
        {
            DeviceName = "Desk-Test",
            Mode = VaultMode.Local,
        };

        string header = TuiDashboardFormatter.BuildHeaderTitle(
            "0.1.0",
            config,
            zhLoc,
            availableUpdateVersion: "0.2.0",
            outdatedRuleCount: 0,
            brokenMcpCount: 2);
        Assert.Contains("[↑v0.2.0]", header, StringComparison.Ordinal);
        Assert.Contains("[MCP!]", header, StringComparison.Ordinal);

        (string brokenOnlyBanner, bool hasAlerts1) = TuiDashboardFormatter.BuildAlertBanner(
            [],
            zhLoc,
            currentVersion: "0.1.0",
            availableUpdateVersion: null,
            outdatedRuleCount: 0,
            brokenMcpCount: 2);
        Assert.False(hasAlerts1);
        Assert.Contains("2 个 AI Agent 的 MCP 路径已失效", brokenOnlyBanner, StringComparison.Ordinal);

        (string combinedBanner, bool hasAlerts2) = TuiDashboardFormatter.BuildAlertBanner(
            [],
            zhLoc,
            currentVersion: "0.1.0",
            availableUpdateVersion: "0.2.0",
            outdatedRuleCount: 1,
            brokenMcpCount: 2);
        Assert.False(hasAlerts2);
        Assert.Contains("v0.2.0", combinedBanner, StringComparison.Ordinal);
        Assert.Contains("2 个 Agent MCP 路径失效", combinedBanner, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesDialog_WhenBrokenMcpExists_ShowsBrokenNoticeAndPreselectsOnlyBrokenAgents()
    {
        using IApplication app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(110, 30);

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        List<AgentBindingStatus> statuses =
        [
            new()
            {
                Target = new AgentBindingTarget
                {
                    Kind = AgentKind.Antigravity,
                    Name = "Antigravity",
                    CliBinaryName = "agy",
                    RulesFilePath = @"C:\demo\GEMINI.md",
                    McpConfigFilePath = @"C:\demo\mcp.json",
                },
                RulesInstalled = true,
                RulesVersion = RuleBlockPatcher.CURRENT_RULE_VERSION,
                RulesLanguageCode = "zh-CN",
                RulesUpToDate = true,
                McpRegistered = true,
                McpCommand = @"C:\missing\inver.exe",
                McpCommandValid = false,
            },
            new()
            {
                Target = new AgentBindingTarget
                {
                    Kind = AgentKind.ClaudeCode,
                    Name = "Claude Code",
                    CliBinaryName = "claude",
                    RulesFilePath = @"C:\demo\CLAUDE.md",
                    McpConfigFilePath = @"C:\demo\claude.json",
                },
                RulesInstalled = true,
                RulesVersion = RuleBlockPatcher.CURRENT_RULE_VERSION,
                RulesLanguageCode = "zh-CN",
                RulesUpToDate = true,
                McpRegistered = true,
                McpCommand = @"C:\Tools\inver.exe",
                McpCommandValid = true,
            },
            new()
            {
                Target = new AgentBindingTarget
                {
                    Kind = AgentKind.Codex,
                    Name = "Codex",
                    CliBinaryName = "codex",
                    RulesFilePath = @"C:\demo\AGENTS.md",
                    McpConfigFilePath = @"C:\demo\config.toml",
                },
                RulesInstalled = false,
                RulesVersion = 0,
                RulesUpToDate = false,
                McpRegistered = false,
                McpCommandValid = false,
            },
        ];

        bool noticeVisible = false;
        bool brokenCheckLabelVisible = false;
        (string? action, List<AgentKind> selected, string _) = (null, [], string.Empty);

        using Window host = new()
        {
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };
        bool launched = false;
        bool interacted = false;

        app.AddTimeout(TimeSpan.FromMilliseconds(30), () =>
        {
            if (!launched && ReferenceEquals(app.TopRunnableView, host))
            {
                launched = true;
                _ = Task.Run(() => app.Invoke(() =>
                {
                    (action, selected, _) = SyncBlockDialogs.ShowRulesDialog(app, statuses, zhLoc);
                    app.RequestStop(host);
                }));
                return true;
            }

            if (launched && !interacted && app.TopRunnableView is Dialog dialog)
            {
                interacted = true;
                noticeVisible = FindDescendant<Label>(dialog, l => l.Text.Contains("[路径失效]", StringComparison.Ordinal)) is not null;
                brokenCheckLabelVisible = FindDescendant<CheckBox>(dialog, cb => cb.Text.Contains("路径失效", StringComparison.Ordinal)) is not null;
                Button? injectBtn = FindDescendant<Button>(
                    dialog,
                    b => string.Equals(b.Text, zhLoc.GetString("tui.rules.btn.inject_selected"), StringComparison.Ordinal));
                Assert.NotNull(injectBtn);
                injectBtn!.SetFocus();
                _ = app.Keyboard.RaiseKeyDownEvent(Key.Enter);
                return false;
            }

            return true;
        });

        app.Run(host);

        Assert.True(noticeVisible);
        Assert.True(brokenCheckLabelVisible);
        Assert.Equal("inject", action);
        Assert.Single(selected);
        Assert.Equal(AgentKind.Antigravity, selected[0]);
    }

    [Fact]
    public void HealthTextFormatting_InvalidAndUnbornDetails_And_RelocateTargetPreview()
    {
        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        LocalizationService enLoc = new(LocalizationService.EN_US);

        // 1. 全部 14 种 SyncHealth 均具备「单词 — 文本说明」格式的双语展示文本，且 PendingRelocation 使用 [→] 徽章。
        Assert.Equal("[→]", TuiDashboardFormatter.GetHealthBadge(SyncHealth.PendingRelocation, zhLoc));
        foreach (SyncHealth health in Enum.GetValues<SyncHealth>())
        {
            string zhText = TuiDashboardFormatter.FormatHealthText(health, zhLoc);
            string enText = TuiDashboardFormatter.FormatHealthText(health, enLoc);
            Assert.Contains(" — ", zhText, StringComparison.Ordinal);
            Assert.Contains(" — ", enText, StringComparison.Ordinal);
        }

        KeyStoreStatus ks = new() { IsAvailable = true, BackendName = "Keyring" };

        // 2. 目录存在但无效 Git 仓库（InvalidRepo）绝不能再误显示为「本机未克隆」。
        FourWayStatus invalidStatus = new()
        {
            Project = new ManagedProjectEntry { Id = "inv-1", RelPath = "Projects/PlainDir", Branch = "ctx/inv-1" },
            LocalRepoPath = @"D:\DEV\Projects\PlainDir",
            LocalRepo = new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = false,
                InvalidReason = zhLoc.GetString("repo.invalid.not_git"),
            },
            Health = SyncHealth.InvalidRepo,
            Summary = zhLoc.GetString("repo.invalid.not_git"),
            RecommendedAction = zhLoc.GetString("status.invalid_repo.action"),
        };
        string invalidDetail = TuiDashboardFormatter.BuildProjectDetailText(invalidStatus, ks, 0, zhLoc);
        Assert.DoesNotContain("本机未克隆", invalidDetail, StringComparison.Ordinal);
        Assert.Contains("无效仓库", invalidDetail, StringComparison.Ordinal);
        Assert.Contains("Invalid — ", invalidDetail, StringComparison.Ordinal);

        // 3. 零提交仓库与待迁移工程详情展示清晰占位与旧/新路径。
        FourWayStatus unbornPendingMove = new()
        {
            Project = new ManagedProjectEntry { Id = "new-1", RelPath = "Archive/NewProj", Branch = "ctx/new-1", Initialized = true },
            LocalRepoPath = @"D:\DEV\Archive\NewProj",
            WorktreePath = @"C:\vault\new-1",
            LocalRepo = new RepoGitState
            {
                DirectoryExists = true,
                IsValidGitRepo = true,
                IsUnborn = true,
                Branch = "main",
            },
            Context = new ContextGitState
            {
                WorktreeExists = true,
                BranchExists = true,
                Manifest = new ProjectManifest
                {
                    ProjectId = "new-1",
                    RelPath = "Archive/NewProj",
                    Anchor = new RepoAnchor
                    {
                        Branch = "main",
                        IsUnborn = true,
                        DeviceName = "PC-A",
                    },
                },
            },
            Relocation = new RelocationState
            {
                IsPending = true,
                HasConflict = false,
                SourceRelPath = "Projects/NewProj",
                SourceLocalPath = @"D:\DEV\Projects\NewProj",
            },
            Health = SyncHealth.PendingRelocation,
        };
        string zhUnbornDetail = TuiDashboardFormatter.BuildProjectDetailText(unbornPendingMove, ks, 0, zhLoc);
        string enUnbornDetail = TuiDashboardFormatter.BuildProjectDetailText(unbornPendingMove, ks, 0, enLoc);
        Assert.Contains("(未提交)", zhUnbornDetail, StringComparison.Ordinal);
        Assert.Contains("Relocating — ", zhUnbornDetail, StringComparison.Ordinal);
        Assert.Contains("Projects/NewProj -> 目标 Archive/NewProj", zhUnbornDetail, StringComparison.Ordinal);
        Assert.Contains("(unborn)", enUnbornDetail, StringComparison.Ordinal);
        Assert.Contains("Relocating — ", enUnbornDetail, StringComparison.Ordinal);

        // 4. 移动弹窗输入框解析：支持 `/` 结尾按目标父目录自动保留原目录名、直接完整重命名与非法输入拦截。
        Assert.Equal("Archive/Inver", SyncBlockDialogs.TryResolveRelocateTargetInput("Projects/Agent/Inver", "Archive/"));
        Assert.Equal("Inver", SyncBlockDialogs.TryResolveRelocateTargetInput("Projects/Agent/Inver", "/"));
        Assert.Equal("Archive/InverV2", SyncBlockDialogs.TryResolveRelocateTargetInput("Projects/Agent/Inver", "Archive/InverV2"));
        Assert.Null(SyncBlockDialogs.TryResolveRelocateTargetInput("Projects/Agent/Inver", "../Escape"));
        Assert.Null(SyncBlockDialogs.TryResolveRelocateTargetInput("Projects/Agent/Inver", "   "));

        // 5. 批量同步汇总：MissingLocalRepo 记录为 Skipped 不计入阻断异常。
        BatchSyncRunSummary skipSummary = new() { Mode = "sync", TotalTargets = 1, SkippedUninitialized = 0 };
        FourWayStatus missingProj = new()
        {
            Project = new ManagedProjectEntry { Id = "m1", RelPath = "Archive/RemoteOnly", Initialized = true },
            Health = SyncHealth.MissingLocalRepo,
        };
        skipSummary.RecordResult(missingProj, new SyncOperationResult
        {
            Project = missingProj.Project,
            Outcome = SyncOutcome.Skipped,
            Health = SyncHealth.MissingLocalRepo,
            Message = zhLoc.GetString("sync.batch_skipped_missing"),
        });
        Assert.Equal(1, skipSummary.SkippedMissingLocal);
        Assert.Empty(skipSummary.Issues);
        Assert.Contains("跳过未克隆 : 1", skipSummary.FormatReport(zhLoc), StringComparison.Ordinal);
    }

    private static List<DiscoveredRepo> RunScanDialogScenario(
        IApplication app,
        IReadOnlyList<DiscoveredRepo> discovered,
        ILocalizationService loc,
        bool metaSyncFallbackWarning,
        Action<Dialog> interactWithDialog)
    {
        List<DiscoveredRepo> picked = [];
        using Window host = new() { Width = Dim.Fill(), Height = Dim.Fill() };
        bool launched = false;
        bool interacted = false;

        app.AddTimeout(TimeSpan.FromMilliseconds(30), () =>
        {
            if (!launched && ReferenceEquals(app.TopRunnableView, host))
            {
                launched = true;
                _ = Task.Run(() => app.Invoke(() =>
                {
                    picked = SyncBlockDialogs.ShowScanEnrollDialog(app, discovered, loc, metaSyncFallbackWarning);
                    app.RequestStop(host);
                }));
                return true;
            }

            if (launched && !interacted && app.TopRunnableView is Dialog dialog)
            {
                interacted = true;
                interactWithDialog(dialog);
                return false;
            }

            return true;
        });

        app.Run(host);
        return picked;
    }

    private static TView? FindDescendant<TView>(View root, Func<TView, bool> predicate)
        where TView : View
    {
        if (root is Dialog dialog && typeof(Button).IsAssignableFrom(typeof(TView)))
        {
            foreach (Button btn in dialog.Buttons)
            {
                if (btn is TView typedBtn && predicate(typedBtn))
                {
                    return typedBtn;
                }
            }
        }

        foreach (View child in root.SubViews)
        {
            if (child is TView typed && predicate(typed))
            {
                return typed;
            }

            TView? nested = FindDescendant(child, predicate);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
