using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Inver.Agents;
using Inver.App.Cli;
using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Discovery;
using Inver.Core.Domain;
using Inver.Core.Import;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Core.Update;
using Inver.Git;
using Inver.Mcp;
using Inver.Rules;
using Inver.Security;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// Inver 基于 <c>Terminal.Gui v2</c> 的全屏交互式 TUI 主控制台宿主，集成单实例 IPC 聚焦刷新、
/// 深色主题、词内下划线快捷键、自动换行详情与日志、无头 Agent 会话窗、完整凭据/防泄漏管理与独立 Config 配置中心。
/// </summary>
public sealed class InverTuiHost
{
    private const int ACTIVITY_LOG_HEIGHT = 6;

    private readonly LocalConfig _config;
    private readonly string _version;
    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly ILocalizationService _loc;
    private readonly AgentRunnerRegistry _agentRegistry;
    private readonly AgentWorkflowPromptBuilder _promptBuilder;
    private readonly List<string> _activityLines = [];
    private readonly Lock _logLock = new();

    private IApplication? _app;
    private TuiViewHandles? _views;
    private List<FourWayStatus> _statuses = [];
    private KeyStoreStatus _keyStoreStatus = new();
    private UpdateCheckResult? _latestUpdateResult;
    private int _outdatedRuleCount;
    private int _brokenMcpCount;
    private int _isBusy;
    private long _refreshGeneration;

    /// <summary>
    /// 初始化 TUI 主控制台宿主。
    /// </summary>
    /// <param name="config">已初始化的本机配置。</param>
    /// <param name="version">Inver 版本字符串。</param>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="repoInspector">代码仓探测器。</param>
    /// <param name="localization">多语言服务。</param>
    public InverTuiHost(
        LocalConfig config,
        string version,
        GitCommandRunner git,
        RepoInspector repoInspector,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(repoInspector);
        ArgumentNullException.ThrowIfNull(localization);

        _config = config;
        _version = version;
        _git = git;
        _repoInspector = repoInspector;
        _loc = localization;
        _agentRegistry = new AgentRunnerRegistry();
        _promptBuilder = new AgentWorkflowPromptBuilder(_loc);
    }

    /// <summary>
    /// 启动单实例 IPC 监听并运行交互式 TUI 主循环，直至用户退出。
    /// </summary>
    /// <param name="initialFocusProject">可选的启动初始聚焦受管工程 ID 或相对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>进程退出码。</returns>
    public async Task<int> RunAsync(
        string? initialFocusProject = null,
        CancellationToken cancellationToken = default)
    {
        VaultRepository vault = new(_config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync(cancellationToken);

        await using TuiIpcServer ipcServer = new(_config.VaultPath, HandleIpcMessage);
        ipcServer.Start();

        TuiThemeManager.ApplyTheme(_config.Tui.Theme);

        using IApplication app = Application.Create();
        _app = app;
        InitializeApplicationDriver(app, _config.Tui.TerminalDriver);

        using Window mainWindow = BuildMainWindow(app, out TuiViewHandles views);
        _views = views;
        TriggerStartupRefresh(initialFocusProject);

        app.Run(mainWindow);
        _views = null;
        _app = null;
        return 0;
    }

    private static void InitializeApplicationDriver(IApplication app, TerminalDriverMode mode)
    {
        string driverName = TuiThemeManager.ResolveDriverName(mode);
        try
        {
            app.Init(driverName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            // 若首选驱动在当前终端初始化失败，按平台自动降级至备选驱动。
            string fallback = string.Equals(driverName, "ansi", StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsWindows()
                ? "windows"
                : "ansi";
            if (!string.Equals(driverName, fallback, StringComparison.OrdinalIgnoreCase))
            {
                app.Init(fallback);
            }
            else
            {
                throw;
            }
        }
    }

    private Window BuildMainWindow(IApplication app, out TuiViewHandles views)
    {
        Window window = new()
        {
            Title = TuiDashboardFormatter.BuildHeaderTitle(_version, _config, _loc),
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };

        Label alertBanner = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            Text = _loc.GetString("tui.status.loading"),
        };

        FrameView projectsFrame = new()
        {
            Title = _loc.Format("tui.pane.projects", 0),
            X = 0,
            Y = 1,
            Width = Dim.Percent(36),
            Height = Dim.Fill(2),
        };

        ListView projectListView = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        projectListView.ValueChanged += (_, _) => RenderSelectedDetails();
        projectsFrame.Add(projectListView);

        FrameView detailFrame = new()
        {
            Title = _loc.GetString("tui.pane.details"),
            X = Pos.Right(projectsFrame),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(2),
        };

        // 将主窗口快捷键与状态栏动作统一推迟至当轮主循环定时器阶段执行，
        // 避免模态弹窗在 AnsiResponseParser 持锁解析键盘/鼠标事件栈内重入，同时防止快速连击叠加弹窗。
        Action Defer(Action action) => () => app.AddTimeout(TimeSpan.Zero, () =>
        {
            if (ReferenceEquals(app.TopRunnable, window))
            {
                action();
            }

            return false;
        });

#pragma warning disable CS0618
        // 使用自动换行只读 TextView 替代单行 ListView，确保长路径、状态摘要与报错信息绝不横向截断。
        TextView detailView = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(ACTIVITY_LOG_HEIGHT + 2),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
            Text = _loc.GetString("tui.status.loading"),
        };

        Button openContextButton = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(ACTIVITY_LOG_HEIGHT + 2),
            Text = _loc.GetString("tui.detail.btn.open_context"),
            Enabled = false,
            ShadowStyle = ShadowStyles.None,
            HotKeySpecifier = (Rune)0xffff,
        };
        openContextButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            Defer(TriggerOpenContextDirectory)();
        };

        Button relocateProjectButton = new()
        {
            X = Pos.Right(openContextButton) + 2,
            Y = Pos.AnchorEnd(ACTIVITY_LOG_HEIGHT + 2),
            Text = _loc.GetString("tui.detail.btn.relocate"),
            Enabled = false,
            ShadowStyle = ShadowStyles.None,
            HotKeySpecifier = (Rune)0xffff,
        };
        relocateProjectButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            Defer(TriggerRelocateProject)();
        };

        TextView activityView = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(ACTIVITY_LOG_HEIGHT),
            Width = Dim.Fill(),
            Height = ACTIVITY_LOG_HEIGHT,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
#pragma warning restore CS0618

        detailFrame.Add(detailView, openContextButton, relocateProjectButton, activityView);

        StatusBar statusBar = BuildStatusBar(app, window);

        Dictionary<KeyCode, Action> shortcutHandlers = new()
        {
            [KeyCode.A] = Defer(TriggerScan),
            [KeyCode.S] = Defer(() => TriggerSyncOperation("sync")),
            [KeyCode.P] = Defer(() => TriggerSyncOperation("pull")),
            [KeyCode.U] = Defer(() => TriggerSyncOperation("push")),
            [KeyCode.L] = Defer(TriggerBatchSync),
            [KeyCode.I] = Defer(TriggerInit),
            [KeyCode.B] = Defer(TriggerBlankInit),
            [KeyCode.M] = Defer(TriggerImport),
            [KeyCode.C] = Defer(TriggerConflict),
            [KeyCode.E] = Defer(TriggerSecrets),
            // 静默兼容旧版 Secret 快捷键 K，减少既有肌肉记忆切换摩擦。
            [KeyCode.K] = Defer(TriggerSecrets),
            [KeyCode.R] = Defer(TriggerRules),
            [KeyCode.O] = Defer(TriggerConfig),
            [KeyCode.V] = Defer(TriggerUpdate),
            [KeyCode.F] = Defer(TriggerOpenContextDirectory),
            [KeyCode.T] = Defer(TriggerRelocateProject),
            [KeyCode.F5] = Defer(() => TriggerRefresh(null, fetchRemotes: true)),
            [KeyCode.Q] = Defer(() => app.RequestStop(window)),
        };
        BindMainWindowShortcuts(window, app, shortcutHandlers);

        window.Add(alertBanner, projectsFrame, detailFrame, statusBar);

        views = new TuiViewHandles
        {
            MainWindow = window,
            AlertBanner = alertBanner,
            ProjectsFrame = projectsFrame,
            DetailFrame = detailFrame,
            ProjectListView = projectListView,
            DetailView = detailView,
            OpenContextButton = openContextButton,
            RelocateProjectButton = relocateProjectButton,
            ActivityView = activityView,
            StatusBar = statusBar,
        };

        return window;
    }

    private StatusBar BuildStatusBar(IApplication app, Window window)
    {
        Action Defer(Action action) => () => app.AddTimeout(TimeSpan.Zero, () =>
        {
            if (ReferenceEquals(app.TopRunnable, window))
            {
                action();
            }

            return false;
        });

        return new StatusBar(
        [
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.scan"), Defer(TriggerScan)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.sync"), Defer(() => TriggerSyncOperation("sync"))),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.pull"), Defer(() => TriggerSyncOperation("pull"))),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.push"), Defer(() => TriggerSyncOperation("push"))),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.batch"), Defer(TriggerBatchSync)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.init"), Defer(TriggerInit)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.blank"), Defer(TriggerBlankInit)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.import"), Defer(TriggerImport)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.conflict"), Defer(TriggerConflict)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.secret"), Defer(TriggerSecrets)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.rules"), Defer(TriggerRules)),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.config"), Defer(TriggerConfig)),
            TuiThemeManager.CreateFunctionKeyShortcut(Key.F5, _loc.GetString("tui.bar.refresh"), Defer(() => TriggerRefresh(null, fetchRemotes: true))),
            TuiThemeManager.CreateMnemonicShortcut(_loc.GetString("tui.bar.quit"), Defer(() => app.RequestStop(window))),
        ]);
    }

    /// <summary>
    /// 在应用键盘管线入口为主窗口绑定快捷键分派（先于 <see cref="ListView"/> 字符导航执行），
    /// 仅当主窗口为当前顶层可运行视图时生效，绝不干扰任何模态对话框或文本输入控件。
    /// </summary>
    internal static void BindMainWindowShortcuts(
        Window window,
        IApplication app,
        IReadOnlyDictionary<KeyCode, Action> handlers)
    {
        void HandleKeyDown(object? sender, Key key)
        {
            if (key.Handled || !ReferenceEquals(app.TopRunnable, window))
            {
                return;
            }

            // 仅响应无 Ctrl/Alt 修饰的裸快捷键（兼容大小写字母与 CapsLock，不截获 Ctrl+C 等组合键）。
            if (key.IsCtrl || key.IsAlt)
            {
                return;
            }

            KeyCode baseCode = key.KeyCode & ~(KeyCode.ShiftMask | KeyCode.CtrlMask | KeyCode.AltMask);
            if (!handlers.TryGetValue(baseCode, out Action? action))
            {
                return;
            }

            key.Handled = true;
            action();
        }

        app.Keyboard.KeyDown += HandleKeyDown;
        window.Disposing += (_, _) => app.Keyboard.KeyDown -= HandleKeyDown;
    }

    private void HandleIpcMessage(TuiIpcMessage message)
    {
        if (_app is null)
        {
            return;
        }

        string focusTarget = message.ProjectId ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(focusTarget))
        {
            AppendActivity(_loc.Format("tui.status.ipc_focus", focusTarget));
        }

        if (message.Refresh || !string.IsNullOrWhiteSpace(focusTarget))
        {
            TriggerRefresh(focusTarget, fetchRemotes: false);
        }
    }

    private void TriggerStartupRefresh(string? initialFocusProject)
    {
        bool shouldAutoSyncMeta = _config.Mode == VaultMode.Synced
            && _config.Sync.AutoSyncMetaOnStartup
            && !string.IsNullOrWhiteSpace(_config.VaultRemote);

        TriggerRefresh(
            initialFocusProject,
            fetchRemotes: false,
            onLocalCompleted: shouldAutoSyncMeta
                ? generation => StartBackgroundStartupMetaSync(initialFocusProject, generation)
                : null);

        StartBackgroundAgentRulesCheck(logActivityWhenOutdated: true);
        StartBackgroundUpdateCheck();
    }

    private void StartBackgroundAgentRulesCheck(bool logActivityWhenOutdated)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                AgentBindingService service = new(localization: _loc);
                IReadOnlyList<AgentBindingStatus> statuses = await service.InspectAsync();
                int outdatedCount = statuses.Count(item => item.RulesInstalled && !item.RulesUpToDate);
                int brokenMcpCount = statuses.Count(item => item.HasBrokenMcpCommand);

                _app?.Invoke(() =>
                {
                    int previousOutdated = _outdatedRuleCount;
                    int previousBrokenMcp = _brokenMcpCount;
                    _outdatedRuleCount = outdatedCount;
                    _brokenMcpCount = brokenMcpCount;
                    RefreshHeaderAndBanner();

                    if (logActivityWhenOutdated && outdatedCount > 0 && outdatedCount != previousOutdated)
                    {
                        AppendActivity(_loc.Format("tui.update.activity_rules_outdated", outdatedCount));
                    }

                    if (logActivityWhenOutdated && brokenMcpCount > 0 && brokenMcpCount != previousBrokenMcp)
                    {
                        AppendActivity(_loc.Format("tui.update.activity_mcp_broken", brokenMcpCount));
                    }
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 纯本地规则状态检测失败静默忽略，绝不打断主控制台启动。
            }
        });
    }

    private void StartBackgroundUpdateCheck()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using SelfUpdateService updateService = new(currentVersion: _version);

                // 若当前允许后台自动检查则走 24h 冷却网络探针；否则仍静默读取已有本机缓存供标题栏展示（绝不外联）。
                UpdateCheckResult? result = UpdateStateStore.ShouldAutoCheck(_config)
                    ? await updateService.CheckForUpdateAsync(new UpdateCheckOptions
                    {
                        UseCooldownCache = true,
                        PersistState = true,
                    })
                    : await updateService.LoadCachedResultAsync();

                if (result is null)
                {
                    return;
                }

                _app?.Invoke(() =>
                {
                    _latestUpdateResult = result;
                    RefreshHeaderAndBanner();

                    if (result.UpdateAvailable)
                    {
                        AppendActivity(_loc.Format("tui.update.activity_available", result.LatestVersion, result.CurrentVersion));
                    }
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException or InvalidOperationException or InvalidDataException or FormatException or PlatformNotSupportedException)
            {
                // 后台版本检查遇到离线或超时一律静默降级，不弹错也不影响主流程。
            }
        });
    }

    private string? GetAvailableUpdateVersion() =>
        _latestUpdateResult is { UpdateAvailable: true } ? _latestUpdateResult.LatestVersion : null;

    private void RefreshHeaderAndBanner()
    {
        if (_views is null)
        {
            return;
        }

        string? availableUpdate = GetAvailableUpdateVersion();
        _views.MainWindow.Title = TuiDashboardFormatter.BuildHeaderTitle(
            _version,
            _config,
            _loc,
            availableUpdate,
            _outdatedRuleCount,
            _brokenMcpCount);

        (string bannerText, _) = TuiDashboardFormatter.BuildAlertBanner(
            _statuses,
            _loc,
            _version,
            availableUpdate,
            _outdatedRuleCount,
            _brokenMcpCount);
        _views.AlertBanner.Text = bannerText;
    }

    private void StartBackgroundStartupMetaSync(string? initialFocusProject, long expectedGeneration)
    {
        // 启动后台同步仅拉取基准远端（meta + ctx/* 引用），使用短超时且不占用主操作 _isBusy，避免阻塞用户交互。
        AppendActivity(_loc.GetString("tui.status.meta_syncing"));

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                VaultMetaSyncResult metaResult = await vault.TrySyncMetaWithRemoteAsync(
                    networkTimeout: TimeSpan.FromSeconds(VaultRepository.DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
                    pushIfAhead: true);

                if (!metaResult.IsSuccess)
                {
                    AppendActivity(_loc.Format("tui.status.meta_sync_offline_warn", metaResult.ErrorMessage ?? string.Empty));
                    return;
                }

                if (metaResult.MetaPushFailed)
                {
                    AppendActivity(_loc.Format("tui.status.meta_push_warn", metaResult.PushWarningMessage ?? string.Empty));
                }

                IReadOnlyList<FourWayStatus> loaded = await vault.InspectAllStatusesAsync(
                    fetchVault: false,
                    fetchCodeRemotes: false);
                KeyStoreStatus keyStatus = new CrossPlatformKeyStore(_config.VaultPath, localization: _loc).GetStatus();

                _app?.Invoke(() =>
                {
                    if (Interlocked.Read(ref _refreshGeneration) != expectedGeneration)
                    {
                        return;
                    }

                    string? keepFocus = GetSelectedManagedStatus()?.Project.Id ?? initialFocusProject;
                    _statuses = [.. loaded];
                    _keyStoreStatus = keyStatus;
                    RebuildProjectList(keepFocus);

                    string readyMsg = metaResult.MetaPushedToRemote
                        ? _loc.Format("tui.status.meta_sync_ready_pushed", _statuses.Count)
                        : _loc.Format("tui.status.meta_sync_ready", _statuses.Count);
                    AppendActivity(readyMsg);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("tui.status.meta_sync_offline_warn", ex.Message));
            }
        });
    }

    private void TriggerRefresh(
        string? focusTarget,
        bool fetchRemotes,
        Action<long>? onLocalCompleted = null)
    {
        if (!TryBeginBusy())
        {
            return;
        }

        long myGeneration = Interlocked.Increment(ref _refreshGeneration);
        bool syncRemoteVault = fetchRemotes
            && _config.Mode == VaultMode.Synced
            && !string.IsNullOrWhiteSpace(_config.VaultRemote);
        AppendActivity(_loc.GetString(syncRemoteVault ? "tui.status.refreshing_remote" : "tui.status.loading"));

        _ = Task.Run(async () =>
        {
            bool busyReleased = false;
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                if (syncRemoteVault)
                {
                    VaultMetaSyncResult metaResult = await vault.TrySyncMetaWithRemoteAsync(
                        networkTimeout: null,
                        pushIfAhead: true);
                    if (!metaResult.IsSuccess)
                    {
                        AppendActivity(_loc.Format("tui.status.meta_sync_offline_warn", metaResult.ErrorMessage ?? string.Empty));
                    }
                    else if (metaResult.MetaPushFailed)
                    {
                        AppendActivity(_loc.Format("tui.status.meta_push_warn", metaResult.PushWarningMessage ?? string.Empty));
                    }
                    else if (metaResult.MetaPushedToRemote)
                    {
                        AppendActivity(_loc.GetString("tui.status.meta_pushed"));
                    }
                }

                IReadOnlyList<FourWayStatus> loaded = await vault.InspectAllStatusesAsync(
                    fetchVault: false,
                    fetchCodeRemotes: fetchRemotes);
                KeyStoreStatus keyStatus = new CrossPlatformKeyStore(_config.VaultPath, localization: _loc).GetStatus();

                EndBusy();
                busyReleased = true;
                _app?.Invoke(() =>
                {
                    string? keepFocus = focusTarget ?? GetSelectedManagedStatus()?.Project.Id;
                    _statuses = [.. loaded];
                    _keyStoreStatus = keyStatus;
                    RebuildProjectList(keepFocus);
                    AppendActivity(_loc.Format("tui.status.ready", _statuses.Count));
                    onLocalCompleted?.Invoke(myGeneration);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                if (!busyReleased)
                {
                    EndBusy();
                }
            }
        });
    }

    private void RebuildProjectList(string? focusTarget)
    {
        if (_views is null)
        {
            return;
        }

        int previousIndex = _views.ProjectListView.SelectedItem ?? 0;
        ObservableCollection<string> rows = [];

        foreach (FourWayStatus status in _statuses)
        {
            rows.Add(TuiDashboardFormatter.BuildProjectListEntry(status, _loc));
        }

        _views.ProjectsFrame.Title = _loc.Format("tui.pane.projects", _statuses.Count);
        RefreshHeaderAndBanner();

        _views.ProjectListView.SetSource(rows);

        int targetIndex = FindFocusIndex(focusTarget, previousIndex, rows.Count);
        if (targetIndex >= 0 && rows.Count > 0)
        {
            _views.ProjectListView.SelectedItem = targetIndex;
        }

        RenderSelectedDetails();
    }

    private int FindFocusIndex(string? focusTarget, int fallbackIndex, int totalRows)
    {
        if (totalRows == 0)
        {
            return -1;
        }

        if (!string.IsNullOrWhiteSpace(focusTarget))
        {
            for (int index = 0; index < _statuses.Count; index++)
            {
                ManagedProjectEntry project = _statuses[index].Project;
                if (string.Equals(project.Id, focusTarget, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(project.RelPath, focusTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }
        }

        return Math.Clamp(fallbackIndex, 0, totalRows - 1);
    }

    private void RenderSelectedDetails()
    {
        if (_views is null)
        {
            return;
        }

        int selected = _views.ProjectListView.SelectedItem ?? -1;
        string text;
        bool canOpenContext = false;
        bool canRelocate = false;
        if (selected < 0 || selected >= _statuses.Count)
        {
            text = _loc.GetString("tui.detail.empty");
        }
        else
        {
            FourWayStatus status = _statuses[selected];
            int secretCount = CountProjectSecrets(status.WorktreePath);
            text = TuiDashboardFormatter.BuildProjectDetailText(status, _keyStoreStatus, secretCount, _loc);
            canOpenContext = status.Context.WorktreeExists
                && !string.IsNullOrWhiteSpace(status.WorktreePath)
                && Directory.Exists(status.WorktreePath);
            canRelocate = status.LocalRepo.DirectoryExists
                && status.Health != SyncHealth.MissingLocalRepo
                && status.Health != SyncHealth.PendingRelocation;
        }

        _views.DetailView.Text = text;
        _views.DetailView.MoveHome();
        _views.OpenContextButton.Enabled = canOpenContext;
        _views.RelocateProjectButton.Enabled = canRelocate;
    }

    private void TriggerRelocateProject()
    {
        if (_app is null)
        {
            return;
        }

        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        if (!selected.LocalRepo.DirectoryExists || selected.Health == SyncHealth.MissingLocalRepo)
        {
            _ = MessageBox.ErrorQuery(
                _app,
                _loc.GetString("tui.relocate.title"),
                _loc.Format("tui.relocate.missing_local", selected.Project.RelPath),
                _loc.GetString("tui.dialog.ok"));
            return;
        }

        if (selected.Health == SyncHealth.PendingRelocation)
        {
            _ = MessageBox.Query(
                _app,
                _loc.GetString("tui.relocate.title"),
                $"{selected.Summary}\n\n{selected.RecommendedAction}",
                _loc.GetString("tui.dialog.ok"));
            return;
        }

        string? targetRelPath = SyncBlockDialogs.ShowRelocateProjectDialog(_app, selected.Project, _loc);
        if (string.IsNullOrWhiteSpace(targetRelPath))
        {
            return;
        }

        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"move {selected.Project.RelPath} -> {targetRelPath}"));

        _ = Task.Run(async () =>
        {
            bool busyReleased = false;
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                DirectoryMoveOptions moveOptions = new()
                {
                    ResolveRollbackConflictAsync = CreateTuiRollbackConflictResolver(),
                };

                ProjectMoveOperationResult result = await vault.MoveProjectAsync(
                    selected.Project.Id,
                    targetRelPath,
                    moveOptions,
                    pushMetaIfSynced: true);

                EndBusy();
                busyReleased = true;

                _app.Invoke(() =>
                {
                    if (result.Succeeded)
                    {
                        AppendActivity(_loc.Format("tui.relocate.done", result.OldRelPath, result.NewRelPath));
                        TriggerRefresh(selected.Project.Id, fetchRemotes: false);
                        return;
                    }

                    string errText = result.ErrorMessage ?? _loc.GetString("relocate.error.move_failed");
                    if (result.MoveResult is { RolledBack: true } rollback)
                    {
                        errText += "\n" + _loc.Format(
                            "relocate.rollback.summary",
                            rollback.RestoredFileCount,
                            rollback.RollbackOverwrittenCount,
                            rollback.RollbackSkippedFiles.Count);
                    }

                    AppendActivity(_loc.Format("cli.error.prefix", errText));
                    _ = MessageBox.ErrorQuery(
                        _app,
                        _loc.GetString("tui.relocate.title"),
                        errText,
                        _loc.GetString("tui.dialog.ok"));
                    TriggerRefresh(selected.Project.Id, fetchRemotes: false);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
                EndBusy();
                busyReleased = true;
                _app.Invoke(() =>
                {
                    _ = MessageBox.ErrorQuery(
                        _app,
                        _loc.GetString("tui.relocate.title"),
                        ex.Message,
                        _loc.GetString("tui.dialog.ok"));
                });
            }
            finally
            {
                if (!busyReleased)
                {
                    EndBusy();
                }
            }
        });
    }

    private Func<RollbackConflictContext, CancellationToken, ValueTask<RollbackConflictDecision>> CreateTuiRollbackConflictResolver()
    {
        return async (context, _) =>
        {
            if (_app is null)
            {
                return RollbackConflictDecision.Skip;
            }

            TaskCompletionSource<RollbackConflictDecision> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _app.Invoke(() =>
            {
                try
                {
                    RollbackConflictDecision chosen = SyncBlockDialogs.ShowRollbackConflictDialog(_app, context, _loc);
                    tcs.TrySetResult(chosen);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return await tcs.Task;
        };
    }

    private void TriggerOpenContextDirectory()
    {
        if (_app is null)
        {
            return;
        }

        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        (bool opened, string message) = SystemDirectoryOpener.TryOpenDirectory(selected.WorktreePath, _loc);
        AppendActivity(message);
        if (opened)
        {
            _views?.ProjectListView.SetFocus();
        }
        else
        {
            _ = MessageBox.Query(
                _app,
                _loc.GetString("tui.detail.btn.open_context"),
                message,
                _loc.GetString("tui.dialog.ok"));
        }
    }

    private void TriggerConfig()
    {
        if (_app is null || _views is null)
        {
            return;
        }

        ConfigCenterResult result = ConfigCenterDialog.ShowModal(_app, _config, _loc);
        if (result.OpenUpdateDialogRequested)
        {
            _ = _app.AddTimeout(TimeSpan.Zero, () =>
            {
                if (_views is not null && ReferenceEquals(_app.TopRunnable, _views.MainWindow))
                {
                    TriggerUpdate();
                }

                return false;
            });
            return;
        }

        if (!result.Saved)
        {
            return;
        }

        if (result.LanguageChanged)
        {
            string resolvedLang = _loc.ResolveLanguage(null, _config.Language);
            _loc.SetLanguage(resolvedLang);
        }

        if (result.ThemeChanged)
        {
            TuiThemeManager.ApplyTheme(_config.Tui.Theme);
        }

        // 实时刷新主窗口标题、横幅、面板标题与底部快捷栏（语言或主题变更即刻生效，无需重启）。
        RefreshHeaderAndBanner();
        _views.DetailFrame.Title = _loc.GetString("tui.pane.details");
        _views.OpenContextButton.Text = _loc.GetString("tui.detail.btn.open_context");
        _views.MainWindow.Remove(_views.StatusBar);
        _views.StatusBar.Dispose();
        StatusBar refreshedBar = BuildStatusBar(_app, _views.MainWindow);
        _views.StatusBar = refreshedBar;
        _views.MainWindow.Add(refreshedBar);
        _views.MainWindow.SetNeedsDraw();

        AppendActivity(_loc.GetString("tui.config.saved_activity"));
        if (result.DriverChanged)
        {
            AppendActivity(_loc.GetString("tui.config.driver_restart_hint"));
        }

        TriggerRefresh(GetSelectedManagedStatus()?.Project.Id, fetchRemotes: false);
    }

    private void TriggerScan()
    {
        if (_app is null || !TryBeginBusy())
        {
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", "scan"));

        _ = Task.Run(async () =>
        {
            bool busyReleased = false;
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                bool metaSyncFailed = false;
                IReadOnlyList<FourWayStatus>? refreshedStatuses = null;
                KeyStoreStatus? refreshedKeyStatus = null;

                if (_config.Mode == VaultMode.Synced && !string.IsNullOrWhiteSpace(_config.VaultRemote))
                {
                    VaultMetaSyncResult metaResult = await vault.TrySyncMetaWithRemoteAsync(
                        networkTimeout: TimeSpan.FromSeconds(VaultRepository.DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
                        pushIfAhead: true);
                    if (!metaResult.IsSuccess)
                    {
                        metaSyncFailed = true;
                        AppendActivity(_loc.Format("tui.status.meta_sync_offline_warn", metaResult.ErrorMessage ?? string.Empty));
                    }
                    else
                    {
                        if (metaResult.MetaPushFailed)
                        {
                            AppendActivity(_loc.Format("tui.status.meta_push_warn", metaResult.PushWarningMessage ?? string.Empty));
                        }

                        if (metaResult.MetaUpdatedFromRemote)
                        {
                            refreshedStatuses = await vault.InspectAllStatusesAsync(
                                fetchVault: false,
                                fetchCodeRemotes: false);
                            refreshedKeyStatus = new CrossPlatformKeyStore(_config.VaultPath, localization: _loc).GetStatus();
                        }
                    }
                }

                VaultRegistry registry = await vault.LoadRegistryAsync();
                IEnumerable<string> registered = registry.Projects
                    .Where(p => !p.Archived)
                    .Select(p => p.RelPath);

                IReadOnlyList<DiscoveredRepo> allRepos = DevRootScanner.Scan(
                    _config.DevRoot,
                    _config.ScanMaxDepth,
                    registered);
                List<DiscoveredRepo> discovered = [.. allRepos.Where(r => !r.AlreadyRegistered)];

                EndBusy();
                busyReleased = true;
                _app.Invoke(() =>
                {
                    if (refreshedStatuses is not null && refreshedKeyStatus is not null)
                    {
                        _ = Interlocked.Increment(ref _refreshGeneration);
                        string? keepFocus = GetSelectedManagedStatus()?.Project.Id;
                        _statuses = [.. refreshedStatuses];
                        _keyStoreStatus = refreshedKeyStatus;
                        RebuildProjectList(keepFocus);
                    }

                    if (discovered.Count == 0)
                    {
                        _ = MessageBox.Query(
                            _app,
                            _loc.GetString("tui.dialog.scan.title"),
                            _loc.GetString("tui.dialog.scan.none"),
                            _loc.GetString("tui.dialog.ok"));
                        return;
                    }

                    List<DiscoveredRepo> chosen = SyncBlockDialogs.ShowScanEnrollDialog(
                        _app,
                        discovered,
                        _loc,
                        metaSyncFallbackWarning: metaSyncFailed);
                    if (chosen.Count > 0)
                    {
                        EnrollReposInBackground(chosen);
                    }
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                if (!busyReleased)
                {
                    EndBusy();
                }
            }
        });
    }

    private void EnrollReposInBackground(IReadOnlyList<DiscoveredRepo> repos)
    {
        if (!TryBeginBusy())
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            bool busyReleased = false;
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                IReadOnlyList<ManagedProjectEntry> enrolled = await vault.RegisterProjectsAsync(
                    repos.Select(r => r.RelPath),
                    pushMetaIfSynced: true);

                EndBusy();
                busyReleased = true;
                _app?.Invoke(() =>
                {
                    AppendActivity(_loc.Format("tui.dialog.scan.enrolled", enrolled.Count));
                    string? focusId = enrolled.Count > 0 ? enrolled[0].Id : null;
                    TriggerRefresh(focusId, fetchRemotes: false);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                if (!busyReleased)
                {
                    EndBusy();
                }
            }
        });
    }

    private void TriggerSyncOperation(
        string mode,
        PushOptions? explicitPushOptions = null,
        PullOptions? explicitPullOptions = null)
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null || _app is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        // 场景内聚动作 1：本机缺失代码仓时，Pull/Sync 直接引导一键补克隆。
        if (selected.Health == SyncHealth.MissingLocalRepo && mode is "pull" or "sync")
        {
            HandleMissingLocalRepoClonePrompt(selected);
            return;
        }

        // 场景内聚动作 2：远端缺失代码锚点时，Pull/Sync 直接引导记录并推送跨机 Sync Alert。
        if (selected.Health == SyncHealth.MissingAnchor && mode is "pull" or "sync")
        {
            HandleMissingAnchorAlertPrompt(selected);
            return;
        }

        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        PushOptions pushOptions = explicitPushOptions ?? new PushOptions
        {
            PushCodeRepo = _config.Sync.AssistedRepoPush == AssistedRepoPushPolicy.Auto,
            IgnoreStaleEvidence = _config.Sync.StaleEvidence == StaleEvidencePolicy.Ignore,
            AllowBranchSwitch = _config.Sync.BranchSwitchPush == BranchSwitchPushPolicy.Auto,
        };
        PullOptions pullOptions = explicitPullOptions ?? new PullOptions
        {
            SkipCodePull = !_config.Sync.AutoPullCode,
            ResolveRelocationRollbackConflictAsync = CreateTuiRollbackConflictResolver(),
        };
        pullOptions.ResolveRelocationRollbackConflictAsync ??= CreateTuiRollbackConflictResolver();

        AppendActivity(_loc.Format("tui.status.busy", $"{mode} {selected.Project.RelPath}"));

        _ = Task.Run(async () =>
        {
            try
            {
                (VaultRepository vault, SyncEngine engine) = await CreateVaultAndSyncEngineAsync();
                SyncOperationResult result = mode switch
                {
                    "pull" => await engine.PullProjectAsync(selected.Project.Id, pullOptions),
                    "push" => await engine.PushProjectAsync(selected.Project.Id, pushOptions),
                    _ => await engine.SyncProjectAsync(
                        selected.Project.Id,
                        new SyncOptions
                        {
                            Push = pushOptions,
                            Pull = pullOptions,
                        }),
                };

                FourWayStatus effectiveStatus = result.IsSuccess
                    ? selected
                    : await vault.InspectFourWayStatusAsync(selected.Project, fetchRemotes: false);

                EndBusy();
                _app.Invoke(() => HandleSyncOperationResult(effectiveStatus, mode, engine, result, pushOptions, pullOptions));
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void HandleSyncOperationResult(
        FourWayStatus selected,
        string mode,
        SyncEngine engine,
        SyncOperationResult result,
        PushOptions pushOptions,
        PullOptions pullOptions)
    {
        if (_app is null)
        {
            return;
        }

        string summary = string.IsNullOrWhiteSpace(result.NextStepHint)
            ? $"[{result.Outcome}] {result.Message}"
            : $"[{result.Outcome}] {result.Message}\n{result.NextStepHint}";
        AppendActivity(summary);

        if (result.IsSuccess)
        {
            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            return;
        }

        // 1. 明文防泄漏拦截：打开专用明细审阅弹窗（展示全部具体文件/行号/规则/打码片段，支持豁免与本地跳过）。
        if (result.LeakFindings.Count > 0)
        {
            bool retry = SyncBlockDialogs.ShowLeakBlockedDialog(
                _app,
                _config,
                selected.Project,
                result.LeakFindings,
                engine,
                _loc);
            if (retry)
            {
                TriggerSyncOperation(mode, pushOptions, pullOptions);
            }
            else
            {
                TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            }

            return;
        }

        // 2. 上下文合并冲突：直接引导打开冲突处理弹窗。
        if (result.Outcome == SyncOutcome.Conflict && result.ConflictFiles.Count > 0)
        {
            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            (bool launchAgent, AgentKind? agentOverride, _) = SyncBlockDialogs.ShowContextConflictDialog(
                _app,
                selected,
                result.ConflictFiles,
                engine,
                _config.DefaultAgent,
                _loc);
            if (launchAgent)
            {
                string prompt = _promptBuilder.BuildContextConflictMergePrompt(
                    selected.Project.RelPath,
                    selected.LocalRepoPath,
                    result.ConflictFiles);
                LaunchAgentModal(
                    selected.Project.Id,
                    selected.LocalRepoPath,
                    AgentWorkflowKind.ContextConflictMerge,
                    prompt,
                    agentOverride);
            }

            return;
        }

        // 2.5. 分支不一致阻断：push/sync 模式下按配置策略确认切换上下文锚点分支；pull 模式下提供仅拉取上下文选项。
        if (result.Outcome == SyncOutcome.Blocked
            && result.Health == SyncHealth.BranchMismatch
            && mode is "push" or "sync"
            && !pushOptions.AllowBranchSwitch
            && _config.Sync.BranchSwitchPush == BranchSwitchPushPolicy.Ask)
        {
            string anchorBranch = selected.Context.Manifest?.Anchor?.Branch ?? string.Empty;
            int? confirm = MessageBox.Query(
                _app,
                _loc.GetString("tui.sync.prompt.branch_switch_title"),
                _loc.Format(
                    "tui.sync.prompt.branch_switch_body",
                    selected.Project.RelPath,
                    selected.LocalRepo.Branch,
                    anchorBranch),
                _loc.GetString("tui.dialog.cancel"),
                _loc.GetString("tui.sync.prompt.branch_switch_proceed"));
            if (confirm == 1)
            {
                pushOptions.AllowBranchSwitch = true;
                TriggerSyncOperation(mode, pushOptions, pullOptions);
                return;
            }

            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            return;
        }

        if (result.Outcome == SyncOutcome.Blocked
            && result.Health == SyncHealth.BranchMismatch
            && mode == "pull"
            && !(pullOptions.SkipCodePull && pullOptions.AllowBranchMismatch))
        {
            string anchorBranch = selected.Context.Manifest?.Anchor?.Branch ?? string.Empty;
            int? confirm = MessageBox.Query(
                _app,
                _loc.GetString("tui.sync.prompt.pull_branch_mismatch_title"),
                _loc.Format(
                    "tui.sync.prompt.pull_branch_mismatch_body",
                    selected.Project.RelPath,
                    selected.LocalRepo.Branch,
                    anchorBranch),
                _loc.GetString("tui.dialog.cancel"),
                _loc.GetString("tui.sync.prompt.pull_branch_mismatch_proceed"));
            if (confirm == 1)
            {
                pullOptions.SkipCodePull = true;
                pullOptions.AllowBranchMismatch = true;
                TriggerSyncOperation(mode, pushOptions, pullOptions);
                return;
            }

            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            return;
        }

        bool isHigherPriorityHardBlock = result.Health is SyncHealth.BranchMismatch
            or SyncHealth.RepoDiverged
            or SyncHealth.MissingAnchor
            or SyncHealth.AlertIntercepted;

        // 3. 代码仓已提交未推送阻断（含首次提交尚未建立上游跟踪分支或上游指向异名主分支）：若策略为 Ask，弹窗一键授权代码仓辅助推送（绝不自动 commit）。
        if (result.Outcome == SyncOutcome.Blocked
            && !isHigherPriorityHardBlock
            && mode is "push" or "sync"
            && !pushOptions.PushCodeRepo
            && _config.Sync.AssistedRepoPush == AssistedRepoPushPolicy.Ask
            && !selected.LocalRepo.IsUnborn
            && !selected.LocalRepo.IsDirty
            && (selected.LocalRepo.AheadCount > 0 || selected.LocalRepo.HasUnpushedHeadWithoutUpstream))
        {
            string pushRepoBody;
            if (selected.LocalRepo.HasUnpushedHeadWithoutUpstream)
            {
                pushRepoBody = selected.LocalRepo.UpstreamTracksDifferentBranch && !string.IsNullOrWhiteSpace(selected.LocalRepo.UpstreamRef)
                    ? _loc.Format(
                        "tui.sync.prompt.push_repo_different_upstream_body",
                        selected.Project.RelPath,
                        selected.LocalRepo.Branch,
                        selected.LocalRepo.UpstreamRef)
                    : _loc.Format(
                        "tui.sync.prompt.push_repo_new_branch_body",
                        selected.Project.RelPath,
                        selected.LocalRepo.Branch);
            }
            else
            {
                int aheadDisplayCount = selected.LocalRepo.AheadCount > 0 ? selected.LocalRepo.AheadCount : 1;
                pushRepoBody = _loc.Format("tui.sync.prompt.push_repo_body", selected.Project.RelPath, aheadDisplayCount);
            }

            int? confirm = MessageBox.Query(
                _app,
                _loc.GetString("tui.sync.prompt.push_repo_title"),
                pushRepoBody,
                _loc.GetString("tui.dialog.cancel"),
                _loc.GetString("tui.sync.prompt.push_repo_proceed"));
            if (confirm == 1)
            {
                pushOptions.PushCodeRepo = true;
                TriggerSyncOperation(mode, pushOptions, pullOptions);
                return;
            }

            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            return;
        }

        // 4. 脏工作区阻断：若策略为 Ask，提供二次确认放行（零提交初态已豁免）。
        if (result.Outcome == SyncOutcome.Blocked
            && !isHigherPriorityHardBlock
            && mode is "push" or "sync"
            && !pushOptions.AllowDirty
            && _config.Sync.DirtyWorktreePush == DirtyWorktreePushPolicy.Ask
            && !selected.LocalRepo.IsUnborn
            && selected.LocalRepo.IsDirty)
        {
            int? confirm = MessageBox.Query(
                _app,
                _loc.GetString("tui.sync.prompt.dirty_title"),
                _loc.Format("tui.sync.prompt.dirty_body", selected.Project.RelPath),
                _loc.GetString("tui.dialog.cancel"),
                _loc.GetString("tui.sync.prompt.dirty_proceed"));
            if (confirm == 1)
            {
                pushOptions.AllowDirty = true;
                TriggerSyncOperation(mode, pushOptions, pullOptions);
                return;
            }

            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            return;
        }

        // 5. 过期活跃证据阻断：若策略为 Ask，提供「一键降级至 scratch/」「本次临时忽略」「取消」。
        if (result.Outcome == SyncOutcome.Blocked
            && !isHigherPriorityHardBlock
            && mode is "push" or "sync"
            && !pushOptions.IgnoreStaleEvidence
            && _config.Sync.StaleEvidence == StaleEvidencePolicy.Ask
            && selected.StaleEvidenceCount > 0)
        {
            int? choice = MessageBox.Query(
                _app,
                _loc.GetString("tui.sync.prompt.stale_title"),
                _loc.Format("tui.sync.prompt.stale_body", selected.Project.RelPath, selected.StaleEvidenceCount),
                _loc.GetString("tui.sync.prompt.stale_demote"),
                _loc.GetString("tui.sync.prompt.stale_ignore"),
                _loc.GetString("tui.dialog.cancel"));
            if (choice == 0)
            {
                _ = TuiAsyncBridge.RunOffUiContext(() => engine.DemoteAllStaleEvidenceAsync(selected.Project.Id));
                TriggerSyncOperation(mode, pushOptions, pullOptions);
                return;
            }

            if (choice == 1)
            {
                pushOptions.IgnoreStaleEvidence = true;
                TriggerSyncOperation(mode, pushOptions, pullOptions);
                return;
            }

            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
            return;
        }

        _ = MessageBox.ErrorQuery(_app, mode.ToUpperInvariant(), summary, _loc.GetString("tui.dialog.ok"));
        TriggerRefresh(selected.Project.Id, fetchRemotes: false);
    }

    private void TriggerBatchSync()
    {
        if (_app is null)
        {
            return;
        }

        if (_config.Mode != VaultMode.Synced || string.IsNullOrWhiteSpace(_config.VaultRemote))
        {
            OpenBatchSyncPickerForCurrentStatuses();
            return;
        }

        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        AppendActivity(_loc.GetString("tui.status.meta_syncing"));

        _ = Task.Run(async () =>
        {
            bool busyReleased = false;
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                VaultMetaSyncResult metaResult = await vault.TrySyncMetaWithRemoteAsync(
                    networkTimeout: null,
                    pushIfAhead: true);
                if (!metaResult.IsSuccess)
                {
                    AppendActivity(_loc.Format("tui.status.meta_sync_offline_warn", metaResult.ErrorMessage ?? string.Empty));
                }
                else if (metaResult.MetaPushFailed)
                {
                    AppendActivity(_loc.Format("tui.status.meta_push_warn", metaResult.PushWarningMessage ?? string.Empty));
                }

                IReadOnlyList<FourWayStatus> loaded = await vault.InspectAllStatusesAsync(
                    fetchVault: false,
                    fetchCodeRemotes: false);
                KeyStoreStatus keyStatus = new CrossPlatformKeyStore(_config.VaultPath, localization: _loc).GetStatus();

                EndBusy();
                busyReleased = true;
                _app.Invoke(() =>
                {
                    _ = Interlocked.Increment(ref _refreshGeneration);
                    string? keepFocus = GetSelectedManagedStatus()?.Project.Id;
                    _statuses = [.. loaded];
                    _keyStoreStatus = keyStatus;
                    RebuildProjectList(keepFocus);
                    OpenBatchSyncPickerForCurrentStatuses();
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                if (!busyReleased)
                {
                    EndBusy();
                }
            }
        });
    }

    private void OpenBatchSyncPickerForCurrentStatuses()
    {
        if (_app is null)
        {
            return;
        }

        List<FourWayStatus> snapshot = [.. _statuses];
        List<FourWayStatus> eligible = [.. snapshot.Where(s => s.Project.Initialized || s.Health == SyncHealth.PendingRelocation)];
        if (eligible.Count == 0)
        {
            _ = MessageBox.Query(
                _app,
                _loc.GetString("tui.batch.title"),
                _loc.GetString("tui.batch.no_projects"),
                _loc.GetString("tui.dialog.ok"));
            return;
        }

        string? mode = SyncBlockDialogs.ShowBatchSyncPickerDialog(_app, snapshot, _loc);
        if (string.IsNullOrEmpty(mode))
        {
            return;
        }

        List<FourWayStatus> targets = mode == "push"
            ? [.. snapshot.Where(s => s.Project.Initialized)]
            : eligible;
        RunBatchSyncInBackground(mode, targets, snapshot.Count - targets.Count);
    }

    private void RunBatchSyncInBackground(string mode, List<FourWayStatus> targets, int skippedUninitialized)
    {
        if (_app is null)
        {
            return;
        }

        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        PushOptions pushOptions = new()
        {
            PushCodeRepo = _config.Sync.AssistedRepoPush == AssistedRepoPushPolicy.Auto,
            IgnoreStaleEvidence = _config.Sync.StaleEvidence == StaleEvidencePolicy.Ignore,
            AllowBranchSwitch = _config.Sync.BranchSwitchPush == BranchSwitchPushPolicy.Auto,
        };
        PullOptions pullOptions = new()
        {
            SkipCodePull = !_config.Sync.AutoPullCode,
            ResolveRelocationRollbackConflictAsync = CreateTuiRollbackConflictResolver(),
        };

        string modeLabel = mode.ToUpperInvariant();
        AppendActivity(_loc.Format("tui.status.busy", $"{mode} all ({targets.Count})"));

        _ = Task.Run(async () =>
        {
            BatchSyncRunSummary summary = new()
            {
                Mode = mode,
                TotalTargets = targets.Count,
                SkippedUninitialized = skippedUninitialized,
            };

            bool engineInitialized = false;
            try
            {
                SyncEngine engine = await CreateSyncEngineAsync();
                engineInitialized = true;
                for (int index = 0; index < targets.Count; index++)
                {
                    FourWayStatus item = targets[index];
                    AppendActivity(_loc.Format("tui.batch.progress", modeLabel, index + 1, targets.Count, item.Project.RelPath));

                    try
                    {
                        if (item.Health == SyncHealth.MissingLocalRepo && mode is "pull" or "sync")
                        {
                            SyncOperationResult skippedResult = new()
                            {
                                Project = item.Project,
                                Outcome = SyncOutcome.Skipped,
                                Health = item.Health,
                                Message = _loc.GetString("sync.batch_skipped_missing"),
                            };
                            summary.RecordResult(item, skippedResult);
                            AppendActivity($"[{skippedResult.Outcome}] {item.Project.RelPath}: {skippedResult.Message}");
                            continue;
                        }

                        SyncOperationResult result = mode switch
                        {
                            "pull" => await engine.PullProjectAsync(item.Project.Id, pullOptions),
                            "push" => await engine.PushProjectAsync(item.Project.Id, pushOptions),
                            _ => await engine.SyncProjectAsync(
                                item.Project.Id,
                                new SyncOptions
                                {
                                    Push = pushOptions,
                                    Pull = pullOptions,
                                }),
                        };

                        summary.RecordResult(item, result);
                        AppendActivity($"[{result.Outcome}] {item.Project.RelPath}: {result.Message}");
                    }
                    catch (Exception ex) when (IsHandledOperationalException(ex))
                    {
                        summary.RecordError(item, ex.Message);
                        AppendActivity(_loc.Format("cli.error.prefix", $"{item.Project.RelPath}: {ex.Message}"));
                    }
                }
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                string errText = _loc.Format("cli.error.prefix", ex.Message);
                AppendActivity(errText);
                EndBusy();
                _app.Invoke(() =>
                {
                    _ = MessageBox.ErrorQuery(_app, _loc.GetString("tui.batch.title"), ex.Message, _loc.GetString("tui.dialog.ok"));
                });
                return;
            }
            finally
            {
                EndBusy();
            }

            if (engineInitialized)
            {
                _app.Invoke(() =>
                {
                    SyncBlockDialogs.ShowBatchSyncSummaryDialog(_app, summary, _loc);
                    TriggerRefresh(summary.FirstIssueProjectId ?? GetSelectedManagedStatus()?.Project.Id, fetchRemotes: false);
                });
            }
        });
    }

    private void HandleMissingLocalRepoClonePrompt(FourWayStatus selected)
    {
        if (_app is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(selected.Project.RepoUrl))
        {
            _ = MessageBox.ErrorQuery(
                _app,
                _loc.GetString("tui.sync.prompt.clone_title"),
                selected.RecommendedAction,
                _loc.GetString("tui.dialog.ok"));
            return;
        }

        int? confirm = MessageBox.Query(
            _app,
            _loc.GetString("tui.sync.prompt.clone_title"),
            _loc.Format("tui.sync.prompt.clone_body", selected.Project.RelPath, selected.Project.RepoUrl),
            _loc.GetString("tui.dialog.cancel"),
            _loc.GetString("tui.sync.prompt.clone_proceed"));
        if (confirm != 1 || !TryBeginBusy())
        {
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"clone {selected.Project.RelPath}"));
        _ = Task.Run(async () =>
        {
            try
            {
                string localPath = RelativePathNormalizer.ResolveLocalPath(_config.DevRoot, selected.Project.RelPath);
                GitCommandResult cloneRes = await _repoInspector.CloneAsync(selected.Project.RepoUrl!, localPath); // SAFE: 上方已检查 RepoUrl 非空。
                cloneRes.EnsureSuccess($"clone {selected.Project.RelPath}");
                EndBusy();
                _app.Invoke(() =>
                {
                    AppendActivity(_loc.Format("tui.sync.clone_done", selected.Project.RelPath, localPath));
                    TriggerRefresh(selected.Project.Id, fetchRemotes: false);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void HandleMissingAnchorAlertPrompt(FourWayStatus selected)
    {
        if (_app is null)
        {
            return;
        }

        RepoAnchor? anchor = selected.Context.Manifest?.Anchor;
        string shortSha = anchor is { IsUnborn: true }
            ? _loc.GetString("health.unborn_sha")
            : (string.IsNullOrWhiteSpace(anchor?.ShortSha) ? "unknown" : anchor.ShortSha);
        int? confirm = MessageBox.Query(
            _app,
            _loc.GetString("tui.sync.prompt.alert_title"),
            _loc.Format("tui.sync.prompt.alert_body", selected.Project.RelPath, shortSha),
            _loc.GetString("tui.dialog.cancel"),
            _loc.GetString("tui.sync.prompt.alert_proceed"));
        if (confirm != 1 || !TryBeginBusy())
        {
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"alert {selected.Project.RelPath}"));
        _ = Task.Run(async () =>
        {
            try
            {
                SyncEngine engine = await CreateSyncEngineAsync();
                SyncOperationResult result = await engine.RecordSyncAlertAsync(
                    selected.Project.Id,
                    SyncAlertKind.MissingAnchorCommit);
                EndBusy();
                _app.Invoke(() =>
                {
                    AppendActivity($"[{result.Outcome}] {result.Message}");
                    TriggerRefresh(selected.Project.Id, fetchRemotes: false);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void TriggerBlankInit()
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null || _app is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        string confirmMessage = selected.Project.Initialized
            ? _loc.Format("tui.dialog.blank.confirm_overwrite", selected.Project.RelPath)
            : _loc.Format("tui.dialog.blank.confirm_new", selected.Project.RelPath);

        int? choice = MessageBox.Query(
            _app,
            _loc.GetString("tui.dialog.blank.title"),
            confirmMessage,
            _loc.GetString("tui.dialog.cancel"),
            _loc.GetString("tui.dialog.blank.proceed"));
        if (choice != 1)
        {
            return;
        }

        if (!TryBeginBusy())
        {
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"blank {selected.Project.RelPath}"));

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                _ = await vault.InitializeProjectSpaceAsync(selected.Project.Id);
                EndBusy();
                _app.Invoke(() => TriggerRefresh(selected.Project.Id, fetchRemotes: false));
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void TriggerInit()
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null || _app is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        if (selected.Health == SyncHealth.MissingLocalRepo || !Directory.Exists(selected.LocalRepoPath))
        {
            _ = MessageBox.ErrorQuery(
                _app,
                _loc.GetString("tui.dialog.init.title"),
                _loc.Format("tui.dialog.init.missing_repo", selected.LocalRepoPath),
                _loc.GetString("tui.dialog.ok"));
            return;
        }

        if (!TryBeginBusy())
        {
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"inspect {selected.Project.RelPath}"));

        _ = Task.Run(async () =>
        {
            try
            {
                GitHistoryMetrics history = await _repoInspector.InspectHistoryMetricsAsync(selected.LocalRepoPath);
                CodebaseInspectionReport report = CodebaseInspector.Inspect(
                    selected.LocalRepoPath,
                    _config.Limits,
                    history,
                    _loc);

                EndBusy();
                _app.Invoke(() =>
                {
                    (AgentWorkflowKind? workflow, AgentKind? agentOverride) = SyncBlockDialogs.ShowInitDialog(
                        _app,
                        selected,
                        report,
                        _config.DefaultAgent,
                        _loc);
                    if (workflow is null)
                    {
                        return;
                    }

                    string prompt = workflow == AgentWorkflowKind.InitLightweight
                        ? _promptBuilder.BuildInitLightweightPrompt(selected.Project.RelPath, selected.LocalRepoPath, report)
                        : _promptBuilder.BuildInitFullPrompt(selected.Project.RelPath, selected.LocalRepoPath, report);

                    PrepareSpaceAndLaunchAgent(selected, workflow.Value, prompt, agentOverride);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    // 仅在用户确认初始化模式后才创建孤儿分支与骨架，避免取消弹窗时产生副作用写入。
    private void PrepareSpaceAndLaunchAgent(
        FourWayStatus selected,
        AgentWorkflowKind workflow,
        string prompt,
        AgentKind? explicitAgent = null)
    {
        if (selected.Project.Initialized)
        {
            LaunchAgentModal(selected.Project.Id, selected.LocalRepoPath, workflow, prompt, explicitAgent);
            return;
        }

        if (!TryBeginBusy())
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                _ = await vault.InitializeProjectSpaceAsync(selected.Project.Id);
                EndBusy();
                _app?.Invoke(() => LaunchAgentModal(selected.Project.Id, selected.LocalRepoPath, workflow, prompt, explicitAgent));
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void TriggerImport()
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null || _app is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        using Dialog inputDialog = new()
        {
            Title = _loc.GetString("tui.dialog.import.title"),
            Width = 78,
            Height = 12,
        };

        Label label = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Text = _loc.GetString("tui.dialog.import.label"),
        };

        TextField pathField = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
            Text = string.Empty,
        };

        AgentKind?[] agentChoices = [null, AgentKind.Antigravity, AgentKind.ClaudeCode, AgentKind.Codex];
        int agentIdx = 0;
        Button agentSelectorBtn = new()
        {
            X = 1,
            Y = 4,
        };

        void RefreshAgentSelector()
        {
            AgentKind? ov = agentChoices[agentIdx];
            string text = ov is null ? _loc.Format("tui.agent.selector_default", _config.DefaultAgent) : ov.Value.ToString();
            agentSelectorBtn.Text = _loc.Format("tui.agent.selector_label", text);
        }

        agentSelectorBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            agentIdx = (agentIdx + 1) % agentChoices.Length;
            RefreshAgentSelector();
        };

        int selectedAction = -1;
        Button fastBtn = new()
        {
            Text = _loc.GetString("tui.dialog.import.fast"),
        };
        Button agentBtn = new()
        {
            Text = _loc.GetString("tui.dialog.import.agent"),
        };
        Button cancelBtn = new()
        {
            Text = _loc.GetString("tui.dialog.cancel"),
        };

        fastBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            selectedAction = 0;
            _app.RequestStop(inputDialog);
        };
        agentBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            selectedAction = 1;
            _app.RequestStop(inputDialog);
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            selectedAction = -1;
            _app.RequestStop(inputDialog);
        };

        inputDialog.Add(label, pathField, agentSelectorBtn);
        inputDialog.AddButton(fastBtn);
        inputDialog.AddButton(agentBtn);
        inputDialog.AddButton(cancelBtn);
        RefreshAgentSelector();
        pathField.SetFocus();

        _app.Run(inputDialog);

        string sourceDir = (pathField.Text ?? string.Empty).Trim();
        if (selectedAction < 0 || string.IsNullOrWhiteSpace(sourceDir))
        {
            return;
        }

        RunImportInBackground(selected, sourceDir, launchAgent: selectedAction == 1, agentChoices[agentIdx]);
    }

    private void RunImportInBackground(
        FourWayStatus selected,
        string sourceDir,
        bool launchAgent,
        AgentKind? explicitAgent)
    {
        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"preview import {sourceDir}"));

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                await vault.InitializeVaultAsync();
                CrossPlatformKeyStore keyStore = new(_config.VaultPath, localization: _loc);
                ProjectSecretManager secretManager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
                VaultMeta vaultMeta = await vault.LoadVaultMetaAsync();

                bool vaultUnlocked = false;
                if (vaultMeta.EncryptionEnabled)
                {
                    byte[]? probeVdk = await secretManager.TryResolveUnlockedVdkAsync(vaultMeta);
                    if (probeVdk is not null)
                    {
                        vaultUnlocked = true;
                        CryptographicOperations.ZeroMemory(probeVdk);
                    }
                }

                List<LeakExemptionEntry>? existingExemptions = null;
                List<string> activePhaseIds = [];
                IReadOnlyList<string>? knownSecrets = null;

                if (Directory.Exists(selected.WorktreePath))
                {
                    ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(selected.WorktreePath);
                    if (manifest is not null)
                    {
                        existingExemptions = manifest.LeakExemptions;
                        activePhaseIds =
                        [
                            .. manifest.Phases
                                .Where(p => p.Status == PhaseStatus.Active)
                                .Select(p => p.Id),
                        ];
                    }

                    knownSecrets = await secretManager.LoadKnownPlaintextValuesAsync(selected.WorktreePath);
                }

                LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);
                HashSet<string> skippedSources = await skipStore.GetSkippedImportSourcePathsAsync(selected.Project.Id);

                ImportPlan plan = await ExternalContextImporter.PreviewAsync(
                    sourceDir,
                    _config.Limits,
                    new SecretLeakScanner(),
                    _loc,
                    existingExemptions,
                    skippedSources,
                    knownSecrets);

                EndBusy();
                _app?.Invoke(() =>
                {
                    (bool confirmed, string? activePhaseId) = SyncBlockDialogs.ShowImportPreviewDialog(
                        _app,
                        selected,
                        plan,
                        activePhaseIds,
                        vaultUnlocked,
                        _loc);
                    if (!confirmed)
                    {
                        AppendActivity(_loc.GetString("import.cancelled"));
                        return;
                    }

                    ExecuteConfirmedImportInBackground(selected, plan, activePhaseId, launchAgent, explicitAgent);
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void ExecuteConfirmedImportInBackground(
        FourWayStatus selected,
        ImportPlan plan,
        string? activePhaseId,
        bool launchAgent,
        AgentKind? explicitAgent)
    {
        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"import {plan.SourceDirectory}"));

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                string wtPath = selected.Project.Initialized
                    ? await vault.EnsureProjectWorktreeAsync(selected.Project)
                    : (await vault.InitializeProjectSpaceAsync(selected.Project.Id)).WorktreePath;

                ImportExecutionResult result;
                int sealedConvertedCount = 0;

                await using (ProjectLock projectLock = await ProjectLock.AcquireAsync(vault.Paths.VaultRoot, selected.Project.Id))
                {
                    result = await ExternalContextImporter.ExecuteFastImportAsync(
                        plan,
                        wtPath,
                        _config.Limits,
                        new ImportExecutionOptions
                        {
                            ActivePhaseId = activePhaseId,
                            UpdateStateEntry = true,
                        });

                    // 1. 将开发者批准放行的误报记录为跨设备同步的泄漏豁免。
                    if (result.ApprovedExemptedItems.Count > 0)
                    {
                        ProjectManifest manifest = await ContextSpaceLayout.LoadManifestAsync(wtPath)
                            ?? new ProjectManifest
                            {
                                ProjectId = selected.Project.Id,
                                RelPath = selected.Project.RelPath,
                            };

                        foreach (ImportFileItem approved in result.ApprovedExemptedItems)
                        {
                            string targetRel = approved.FallbackTargetRelativePath ?? approved.SourceRelativePath;
                            if (approved.IsHardSecretFilename || approved.LeakFindings.Count == 0)
                            {
                                _ = LeakExemptionMatcher.AddOrUpdate(
                                    manifest.LeakExemptions,
                                    LeakExemptionMatcher.CreateWholeFileExemption(targetRel, _config.DeviceName));
                            }
                            else
                            {
                                foreach (SecretLeakFinding finding in approved.LeakFindings)
                                {
                                    _ = LeakExemptionMatcher.AddOrUpdate(
                                        manifest.LeakExemptions,
                                        LeakExemptionMatcher.CreateFindingExemption(finding, _config.DeviceName));
                                }
                            }
                        }

                        await ContextSpaceLayout.SaveManifestAsync(wtPath, manifest);
                    }

                    // 2. 将开发者标记为“本地跳过机密”的新源文件写入纯本机台账（绝不上云）。
                    LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);
                    foreach (ImportFileItem skipped in result.SkippedLocalOnlyFiles)
                    {
                        if (skipped.IsPreSkippedLocalOnly)
                        {
                            continue;
                        }

                        _ = await skipStore.AddOrUpdateAsync(new LocalOnlySkipEntry
                        {
                            ProjectId = selected.Project.Id,
                            Kind = LocalOnlySkipKind.ImportSource,
                            OriginalPath = skipped.SourceFullPath,
                            LocalFilePath = skipped.SourceFullPath,
                            MarkedAtUtc = DateTimeOffset.UtcNow,
                        });
                    }

                    // 3. 将开发者选择转为加密凭据的候选文件用已解锁 VDK 逐文件加密保存。
                    if (result.PendingSealedSecretConversions.Count > 0)
                    {
                        CrossPlatformKeyStore keyStore = new(_config.VaultPath, localization: _loc);
                        ProjectSecretManager secretManager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
                        VaultMeta meta = await vault.LoadVaultMetaAsync();
                        byte[]? vdk = await secretManager.TryResolveUnlockedVdkAsync(meta);
                        if (vdk is not null)
                        {
                            try
                            {
                                foreach (ImportFileItem toSeal in result.PendingSealedSecretConversions)
                                {
                                    byte[] rawBytes = await File.ReadAllBytesAsync(toSeal.SourceFullPath);
                                    try
                                    {
                                        _ = await ProjectSecretManager.AddOrUpdateAsync(
                                            wtPath,
                                            selected.Project.Id,
                                            toSeal.SourceRelativePath,
                                            rawBytes,
                                            vdk);
                                        sealedConvertedCount++;
                                    }
                                    finally
                                    {
                                        CryptographicOperations.ZeroMemory(rawBytes);
                                    }
                                }
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(vdk);
                            }
                        }
                    }
                }

                EndBusy();
                _app?.Invoke(() =>
                {
                    AppendActivity(_loc.Format(
                        "import.done",
                        result.ImportedTrackedFiles.Count,
                        result.ImportedScratchFiles.Count,
                        result.SkippedSecretCandidates.Count));
                    if (sealedConvertedCount > 0)
                    {
                        AppendActivity(_loc.Format("tui.import.converted_secrets_done", sealedConvertedCount));
                    }

                    if (launchAgent && result.ImportedTrackedFiles.Count > 0)
                    {
                        string prompt = _promptBuilder.BuildImportReorganizePrompt(
                            selected.Project.RelPath,
                            selected.LocalRepoPath,
                            result);
                        LaunchAgentModal(
                            selected.Project.Id,
                            selected.LocalRepoPath,
                            AgentWorkflowKind.ImportReorganize,
                            prompt,
                            explicitAgent);
                    }
                    else
                    {
                        TriggerRefresh(selected.Project.Id, fetchRemotes: false);
                    }
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void TriggerConflict()
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null || _app is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        if (selected.Health == SyncHealth.ContextConflict)
        {
            if (!TryBeginBusy())
            {
                AppendActivity(_loc.GetString("tui.status.busy_ignored"));
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    SyncEngine engine = await CreateSyncEngineAsync();
                    IReadOnlyList<ContextConflictFile> files = await engine.GetConflictFilesAsync(selected.Project.Id);
                    EndBusy();

                    _app.Invoke(() =>
                    {
                        (bool launchAgent, AgentKind? agentOverride, bool resolvedAny) = SyncBlockDialogs.ShowContextConflictDialog(
                            _app,
                            selected,
                            files,
                            engine,
                            _config.DefaultAgent,
                            _loc);

                        if (launchAgent)
                        {
                            string prompt = _promptBuilder.BuildContextConflictMergePrompt(
                                selected.Project.RelPath,
                                selected.LocalRepoPath,
                                files);
                            LaunchAgentModal(
                                selected.Project.Id,
                                selected.LocalRepoPath,
                                AgentWorkflowKind.ContextConflictMerge,
                                prompt,
                                agentOverride);
                        }
                        else if (resolvedAny)
                        {
                            TriggerRefresh(selected.Project.Id, fetchRemotes: false);
                        }
                    });
                }
                catch (Exception ex) when (IsHandledOperationalException(ex))
                {
                    AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
                }
                finally
                {
                    EndBusy();
                }
            });
            return;
        }

        if (selected.Health is SyncHealth.RepoDiverged or SyncHealth.DirtyConflict or SyncHealth.BranchMismatch)
        {
            if (!TryBeginBusy())
            {
                AppendActivity(_loc.GetString("tui.status.busy_ignored"));
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    string snapshot = await _repoInspector.CaptureDivergenceSnapshotAsync(selected.LocalRepoPath);
                    string prompt = _promptBuilder.BuildCodeConflictDiagnosePrompt(
                        selected.Project.RelPath,
                        selected.LocalRepoPath,
                        selected.Summary,
                        snapshot);
                    EndBusy();

                    _app.Invoke(() =>
                    {
                        int? confirm = MessageBox.Query(
                            _app,
                            _loc.GetString("tui.dialog.conflict.title"),
                            _loc.Format("tui.conflict.code_diagnose_prompt", selected.Project.RelPath, selected.Health),
                            _loc.GetString("tui.conflict.btn.agent_diagnose"),
                            _loc.GetString("tui.dialog.cancel"));
                        if (confirm == 0)
                        {
                            LaunchAgentModal(
                                selected.Project.Id,
                                selected.LocalRepoPath,
                                AgentWorkflowKind.CodeConflictDiagnose,
                                prompt);
                        }
                    });
                }
                catch (Exception ex) when (IsHandledOperationalException(ex))
                {
                    AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
                }
                finally
                {
                    EndBusy();
                }
            });
            return;
        }

        _ = MessageBox.Query(
            _app,
            _loc.GetString("tui.dialog.conflict.title"),
            _loc.Format("agent.conflict.no_issue", selected.Project.RelPath, selected.Health),
            _loc.GetString("tui.dialog.ok"));
    }

    private void TriggerSecrets()
    {
        if (_app is null)
        {
            return;
        }

        FourWayStatus? selected = GetSelectedManagedStatus();
        try
        {
            VaultRepository vault = new(_config, _git, _repoInspector, _loc);
            TuiAsyncBridge.RunOffUiContext(() => vault.InitializeVaultAsync());
            CrossPlatformKeyStore keyStore = new(_config.VaultPath, localization: _loc);
            ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
            SyncEngine engine = new(_config, _git, vault, _repoInspector, new SecretLeakScanner(), secretHook, _loc);

            bool requestPush = SecretSecurityDialog.ShowModal(_app, _config, selected, vault, engine, keyStore, _loc);
            if (requestPush && selected is not null)
            {
                TriggerSyncOperation("push");
            }
            else
            {
                TriggerRefresh(selected?.Project.Id, fetchRemotes: false);
            }
        }
        catch (Exception ex) when (IsHandledOperationalException(ex))
        {
            _ = MessageBox.ErrorQuery(_app, _loc.GetString("tui.dialog.secret.title"), ex.Message, _loc.GetString("tui.dialog.ok"));
        }
    }

    private void TriggerRules()
    {
        if (_app is null || !TryBeginBusy())
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                AgentBindingService service = new(localization: _loc);
                IReadOnlyList<AgentBindingStatus> statuses = await service.InspectAsync();
                EndBusy();

                _app.Invoke(() =>
                {
                    (string? action, List<AgentKind> selectedAgents, string targetLang) =
                        SyncBlockDialogs.ShowRulesDialog(_app, statuses, _loc);
                    if (action is not null && selectedAgents.Count > 0)
                    {
                        RunRulesActionInBackground(action == "inject", selectedAgents, targetLang);
                    }
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void RunRulesActionInBackground(bool inject, IReadOnlyList<AgentKind> agents, string targetLanguage)
    {
        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                AgentBindingService service = new(localization: _loc);
                string cmd = CliDispatcher.ResolveCurrentExecutable();
                if (inject)
                {
                    foreach (AgentKind kind in agents)
                    {
                        _ = await service.InjectAsync(cmd, kind, targetLanguage);
                    }

                    AppendActivity(_loc.Format("rules.inject.done", targetLanguage, cmd));
                }
                else
                {
                    foreach (AgentKind kind in agents)
                    {
                        _ = await service.EjectAsync(kind);
                    }

                    AppendActivity(_loc.GetString("rules.eject.done"));
                }

                IReadOnlyList<AgentBindingStatus> refreshedStatuses = await service.InspectAsync();
                int refreshedOutdated = refreshedStatuses.Count(item => item.RulesInstalled && !item.RulesUpToDate);
                int refreshedBrokenMcp = refreshedStatuses.Count(item => item.HasBrokenMcpCommand);
                _app?.Invoke(() =>
                {
                    _outdatedRuleCount = refreshedOutdated;
                    _brokenMcpCount = refreshedBrokenMcp;
                    RefreshHeaderAndBanner();
                });
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
            finally
            {
                EndBusy();
            }
        });
    }

    private void TriggerUpdate()
    {
        if (_app is null || _views is null)
        {
            return;
        }

        UpdateDialogResult result = UpdateDialog.ShowModal(_app, _version, _latestUpdateResult, _loc);
        if (result.LatestCheckResult is not null)
        {
            _latestUpdateResult = result.LatestCheckResult;
            RefreshHeaderAndBanner();
        }

        if (result.Updated && !string.IsNullOrWhiteSpace(result.InstalledVersion))
        {
            AppendActivity(_loc.Format("tui.update.activity_updated", result.InstalledVersion));
        }

        if (result.ExitRequested)
        {
            _app.RequestStop(_views.MainWindow);
        }
    }

    private void LaunchAgentModal(
        string projectId,
        string repoPath,
        AgentWorkflowKind workflow,
        string prompt,
        AgentKind? explicitAgent = null)
    {
        if (_app is null)
        {
            return;
        }

        try
        {
            IAgentRunner runner = _agentRegistry.ResolveAvailableRunner(explicitAgent, _config.DefaultAgent);
            AgentSessionRequest request = new()
            {
                WorkingDirectory = repoPath,
                ProjectId = projectId,
                Workflow = workflow,
            };

            using AgentSessionDialog dialog = new(_app, runner, request, prompt, _loc);
            dialog.ShowModal();
            TriggerRefresh(projectId, fetchRemotes: false);
        }
        catch (InvalidOperationException ex)
        {
            _ = MessageBox.ErrorQuery(_app, "Agent", ex.Message, _loc.GetString("tui.dialog.ok"));
        }
    }

    private async Task<SyncEngine> CreateSyncEngineAsync()
    {
        (_, SyncEngine engine) = await CreateVaultAndSyncEngineAsync();
        return engine;
    }

    private async Task<(VaultRepository Vault, SyncEngine Engine)> CreateVaultAndSyncEngineAsync()
    {
        VaultRepository vault = new(_config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync();
        CrossPlatformKeyStore keyStore = new(_config.VaultPath, localization: _loc);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, _loc);
        SyncEngine engine = new(_config, _git, vault, _repoInspector, new SecretLeakScanner(), secretHook, _loc);
        return (vault, engine);
    }

    private bool TryBeginBusy() => Interlocked.CompareExchange(ref _isBusy, 1, 0) == 0;

    private void EndBusy() => Volatile.Write(ref _isBusy, 0);

    private static bool IsHandledOperationalException(Exception ex) => ex is
        IOException
        or InvalidOperationException
        or ArgumentException
        or KeyNotFoundException
        or TimeoutException
        or CryptographicException
        or UnauthorizedAccessException;

    private FourWayStatus? GetSelectedManagedStatus()
    {
        int selected = _views?.ProjectListView.SelectedItem ?? -1;
        return selected >= 0 && selected < _statuses.Count
            ? _statuses[selected]
            : null;
    }

    private void ShowSelectProjectNotice()
    {
        if (_app is null)
        {
            return;
        }

        _ = MessageBox.Query(
            _app,
            "Inver",
            _loc.GetString("tui.dialog.select_project_first"),
            _loc.GetString("tui.dialog.ok"));
    }

    private void AppendActivity(string line)
    {
        string timestamped = $"[{DateTime.Now:HH:mm:ss}] {line}";
        string combined;
        lock (_logLock)
        {
            _activityLines.Add(timestamped);
            if (_activityLines.Count > 200)
            {
                _activityLines.RemoveRange(0, _activityLines.Count - 200);
            }

            combined = string.Join('\n', _activityLines);
        }

        _app?.Invoke(() =>
        {
            if (_views is not null)
            {
                _views.ActivityView.Text = combined;
                _views.ActivityView.MoveEnd();
            }
        });
    }

    private static int CountProjectSecrets(string? worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
        {
            return 0;
        }

        return ProjectSecretManager.ListSecrets(worktreePath).Count;
    }

    private sealed class TuiViewHandles
    {
        public required Window MainWindow { get; init; }

        public required Label AlertBanner { get; init; }

        public required FrameView ProjectsFrame { get; init; }

        public required FrameView DetailFrame { get; init; }

        public required ListView ProjectListView { get; init; }

#pragma warning disable CS0618
        public required TextView DetailView { get; init; }

        public required Button OpenContextButton { get; init; }

        public required Button RelocateProjectButton { get; init; }

        public required TextView ActivityView { get; init; }
#pragma warning restore CS0618

        public required StatusBar StatusBar { get; set; }
    }
}
