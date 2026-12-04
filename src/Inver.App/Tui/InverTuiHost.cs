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
using Inver.Core.Sync;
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
/// Inver 基于 <c>Terminal.Gui v2</c> 的全屏交互式 TUI 主控制台宿主，集成单实例 IPC 聚焦刷新与无头 Agent 托管会话窗。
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
    private List<DiscoveredRepo> _unregisteredRepos = [];
    private KeyStoreStatus _keyStoreStatus = new();
    private int _isBusy;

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

        using IApplication app = Application.Create();
        _app = app;
        app.Init();

        using Window mainWindow = BuildMainWindow(app, out TuiViewHandles views);
        _views = views;
        TriggerRefresh(initialFocusProject, fetchRemotes: false);

        app.Run(mainWindow);
        _views = null;
        _app = null;
        return 0;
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

        ListView detailView = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(ACTIVITY_LOG_HEIGHT),
        };
        detailView.SetSource(new ObservableCollection<string>([_loc.GetString("tui.status.loading")]));

        ListView activityView = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(ACTIVITY_LOG_HEIGHT),
            Width = Dim.Fill(),
            Height = ACTIVITY_LOG_HEIGHT,
        };

        detailFrame.Add(detailView, activityView);

        StatusBar statusBar = new(
        [
            new Shortcut(Key.A, _loc.GetString("tui.bar.scan"), TriggerScan),
            new Shortcut(Key.S, _loc.GetString("tui.bar.sync"), () => TriggerSyncOperation("sync")),
            new Shortcut(Key.P, _loc.GetString("tui.bar.pull"), () => TriggerSyncOperation("pull")),
            new Shortcut(Key.U, _loc.GetString("tui.bar.push"), () => TriggerSyncOperation("push")),
            new Shortcut(Key.I, _loc.GetString("tui.bar.init"), TriggerInit),
            new Shortcut(Key.B, _loc.GetString("tui.bar.blank"), TriggerBlankInit),
            new Shortcut(Key.M, _loc.GetString("tui.bar.import"), TriggerImport),
            new Shortcut(Key.C, _loc.GetString("tui.bar.conflict"), TriggerConflict),
            new Shortcut(Key.K, _loc.GetString("tui.bar.secret"), TriggerSecrets),
            new Shortcut(Key.R, _loc.GetString("tui.bar.rules"), TriggerRules),
            new Shortcut(Key.F5, _loc.GetString("tui.bar.refresh"), () => TriggerRefresh(null, fetchRemotes: true)),
            new Shortcut(Key.Q, _loc.GetString("tui.bar.quit"), () => app.RequestStop(window)),
        ]);

        Dictionary<KeyCode, Action> shortcutHandlers = new()
        {
            [KeyCode.A] = TriggerScan,
            [KeyCode.S] = () => TriggerSyncOperation("sync"),
            [KeyCode.P] = () => TriggerSyncOperation("pull"),
            [KeyCode.U] = () => TriggerSyncOperation("push"),
            [KeyCode.I] = TriggerInit,
            [KeyCode.B] = TriggerBlankInit,
            [KeyCode.M] = TriggerImport,
            [KeyCode.C] = TriggerConflict,
            [KeyCode.K] = TriggerSecrets,
            [KeyCode.R] = TriggerRules,
            [KeyCode.F5] = () => TriggerRefresh(null, fetchRemotes: true),
            [KeyCode.Q] = () => app.RequestStop(window),
        };
        BindMainWindowShortcuts(window, app, shortcutHandlers);

        window.Add(alertBanner, projectsFrame, detailFrame, statusBar);

        views = new TuiViewHandles
        {
            AlertBanner = alertBanner,
            ProjectsFrame = projectsFrame,
            ProjectListView = projectListView,
            DetailView = detailView,
            ActivityView = activityView,
        };

        return window;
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

    private void TriggerRefresh(string? focusTarget, bool fetchRemotes)
    {
        if (!TryBeginBusy())
        {
            return;
        }

        AppendActivity(_loc.GetString("tui.status.loading"));

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                IReadOnlyList<FourWayStatus> loaded = await vault.InspectAllStatusesAsync(fetchRemotes: fetchRemotes);
                KeyStoreStatus keyStatus = new CrossPlatformKeyStore(_config.VaultPath).GetStatus();

                _app?.Invoke(() =>
                {
                    _statuses = [.. loaded];
                    _keyStoreStatus = keyStatus;
                    RebuildProjectList(focusTarget);
                    AppendActivity(_loc.Format("tui.status.ready", _statuses.Count));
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

        foreach (DiscoveredRepo repo in _unregisteredRepos)
        {
            rows.Add(TuiDashboardFormatter.BuildUnregisteredListEntry(repo, _loc));
        }

        _views.ProjectsFrame.Title = _loc.Format("tui.pane.projects", _statuses.Count);
        (string bannerText, _) = TuiDashboardFormatter.BuildAlertBanner(_statuses, _loc);
        _views.AlertBanner.Text = bannerText;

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
        if (selected < 0 || (_statuses.Count == 0 && _unregisteredRepos.Count == 0))
        {
            text = _loc.GetString("tui.detail.empty");
        }
        else if (selected >= _statuses.Count)
        {
            int unregIdx = selected - _statuses.Count;
            text = unregIdx < _unregisteredRepos.Count
                ? _loc.Format("tui.detail.unregistered", _unregisteredRepos[unregIdx].RelPath, _unregisteredRepos[unregIdx].FullPath)
                : _loc.GetString("tui.detail.empty");
        }
        else
        {
            FourWayStatus status = _statuses[selected];
            int secretCount = CountProjectSecrets(status.WorktreePath);
            text = TuiDashboardFormatter.BuildProjectDetailText(status, _keyStoreStatus, secretCount, _loc);
        }

        List<string> detailLines = TuiDashboardFormatter.SplitLines(text);
        _views.DetailView.SetSource(new ObservableCollection<string>(detailLines));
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
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                VaultRegistry registry = await vault.LoadRegistryAsync();
                IEnumerable<string> registered = registry.Projects
                    .Where(entry => !entry.Archived)
                    .Select(entry => entry.RelPath);

                IReadOnlyList<DiscoveredRepo> repos = DevRootScanner.Scan(_config.DevRoot, _config.ScanMaxDepth, registered);
                List<DiscoveredRepo> unregistered = [.. repos.Where(r => !r.AlreadyRegistered)];

                _app.Invoke(() =>
                {
                    _unregisteredRepos = unregistered;
                    RebuildProjectList(null);

                    if (unregistered.Count == 0)
                    {
                        _ = MessageBox.Query(
                            _app,
                            _loc.GetString("tui.dialog.scan.title"),
                            _loc.GetString("tui.dialog.scan.none"),
                            _loc.GetString("tui.dialog.ok"));
                        return;
                    }

                    string preview = string.Join('\n', unregistered.Take(12).Select(r => $"  [+] {r.RelPath}"));
                    int? choice = MessageBox.Query(
                        _app,
                        _loc.GetString("tui.dialog.scan.title"),
                        _loc.Format("tui.dialog.scan.prompt", unregistered.Count, preview),
                        _loc.GetString("tui.dialog.ok"),
                        _loc.GetString("tui.dialog.cancel"));

                    if (choice == 0)
                    {
                        EnrollRepositoriesInBackground(unregistered);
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

    private void EnrollRepositoriesInBackground(List<DiscoveredRepo> repos)
    {
        if (!TryBeginBusy())
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                VaultRepository vault = new(_config, _git, _repoInspector, _loc);
                foreach (DiscoveredRepo repo in repos)
                {
                    _ = await vault.RegisterProjectAsync(repo.RelPath, pushMetaIfSynced: false);
                }

                if (!vault.IsLocalOnlyMode && repos.Count > 0)
                {
                    await vault.PushBranchAsync(ProjectIdGenerator.META_BRANCH_NAME);
                }

                EndBusy();
                _app?.Invoke(() =>
                {
                    _unregisteredRepos = [];
                    AppendActivity(_loc.Format("tui.dialog.scan.enrolled", repos.Count));
                    TriggerRefresh(null, fetchRemotes: false);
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

    private void TriggerSyncOperation(string mode)
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null)
        {
            ShowSelectProjectNotice();
            return;
        }

        if (!TryBeginBusy())
        {
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
            return;
        }

        AppendActivity(_loc.Format("tui.status.busy", $"{mode} {selected.Project.RelPath}"));

        _ = Task.Run(async () =>
        {
            try
            {
                SyncEngine engine = await CreateSyncEngineAsync();
                SyncOperationResult result = mode switch
                {
                    "pull" => await engine.PullProjectAsync(selected.Project.Id),
                    "push" => await engine.PushProjectAsync(selected.Project.Id),
                    _ => await engine.SyncProjectAsync(selected.Project.Id),
                };

                EndBusy();
                _app?.Invoke(() =>
                {
                    string summary = string.IsNullOrWhiteSpace(result.NextStepHint)
                        ? $"[{result.Outcome}] {result.Message}"
                        : $"[{result.Outcome}] {result.Message}\n{result.NextStepHint}";
                    AppendActivity(summary);
                    if (!result.IsSuccess)
                    {
                        _ = MessageBox.ErrorQuery(_app, mode.ToUpperInvariant(), summary, _loc.GetString("tui.dialog.ok"));
                    }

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

        // 将取消置于默认第 0 项，防止手滑误触快捷键或连按回车直接创建/覆盖空白骨架。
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
            AppendActivity(_loc.GetString("tui.status.busy_ignored"));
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
                _app?.Invoke(() =>
                {
                    AppendActivity(_loc.Format("inspect.init_done", selected.Project.RelPath));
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

    private void TriggerInit()
    {
        FourWayStatus? selected = GetSelectedManagedStatus();
        if (selected is null || _app is null)
        {
            ShowSelectProjectNotice();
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
                    string summary = FormatInspectionPopupSummary(selected.Project.RelPath, report);
                    if (selected.Project.Initialized)
                    {
                        summary = _loc.GetString("tui.dialog.init.overwrite_warning") + "\n" + summary;
                    }

                    int? choice = MessageBox.Query(
                        _app,
                        _loc.GetString("tui.dialog.init.title"),
                        summary,
                        _loc.GetString("tui.dialog.init.light"),
                        _loc.GetString("tui.dialog.init.full"),
                        _loc.GetString("tui.dialog.cancel"));

                    if (choice is null or 2)
                    {
                        return;
                    }

                    AgentWorkflowKind workflow = choice == 0
                        ? AgentWorkflowKind.InitLightweight
                        : AgentWorkflowKind.InitFull;
                    string prompt = workflow == AgentWorkflowKind.InitLightweight
                        ? _promptBuilder.BuildInitLightweightPrompt(selected.Project.RelPath, selected.LocalRepoPath, report)
                        : _promptBuilder.BuildInitFullPrompt(selected.Project.RelPath, selected.LocalRepoPath, report);

                    PrepareSpaceAndLaunchAgent(selected, workflow, prompt);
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
    private void PrepareSpaceAndLaunchAgent(FourWayStatus selected, AgentWorkflowKind workflow, string prompt)
    {
        if (selected.Project.Initialized)
        {
            LaunchAgentModal(selected.Project.Id, selected.LocalRepoPath, workflow, prompt);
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
                _app?.Invoke(() => LaunchAgentModal(selected.Project.Id, selected.LocalRepoPath, workflow, prompt));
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
            Width = 76,
            Height = 10,
        };

        Label label = new()
        {
            X = 1,
            Y = 1,
            Text = _loc.GetString("tui.dialog.import.label"),
        };

        TextField pathField = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
        };

        int selectedAction = -1;
        Button fastBtn = new()
        {
            Text = _loc.GetString("tui.dialog.import.fast"),
            IsDefault = true,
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

        inputDialog.Add(label, pathField);
        inputDialog.AddButton(fastBtn);
        inputDialog.AddButton(agentBtn);
        inputDialog.AddButton(cancelBtn);

        _app.Run(inputDialog);

        string sourceDir = (pathField.Text ?? string.Empty).Trim();
        if (selectedAction < 0 || string.IsNullOrWhiteSpace(sourceDir))
        {
            return;
        }

        RunImportInBackground(selected, sourceDir, launchAgent: selectedAction == 1);
    }

    private void RunImportInBackground(FourWayStatus selected, string sourceDir, bool launchAgent)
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
                ImportPlan plan = await ExternalContextImporter.PreviewAsync(
                    sourceDir,
                    _config.Limits,
                    new SecretLeakScanner(),
                    _loc);

                EndBusy();
                _app?.Invoke(() =>
                {
                    string overwriteNote = selected.Project.Initialized
                        ? _loc.GetString("tui.dialog.import.confirm_overwrite_note")
                        : string.Empty;
                    string body = _loc.Format(
                        "tui.dialog.import.confirm_body",
                        selected.Project.RelPath,
                        sourceDir,
                        plan.CountByCategory(ImportCategory.StateEntry),
                        plan.CountByCategory(ImportCategory.Plan),
                        plan.CountByCategory(ImportCategory.Note),
                        plan.CountByCategory(ImportCategory.Archive),
                        plan.CountByCategory(ImportCategory.Evidence),
                        plan.CountByCategory(ImportCategory.Scratch),
                        plan.CountByCategory(ImportCategory.SecretCandidate),
                        overwriteNote);

                    int? confirm = MessageBox.Query(
                        _app,
                        _loc.GetString("tui.dialog.import.confirm_title"),
                        body,
                        _loc.GetString("tui.dialog.cancel"),
                        _loc.GetString("tui.dialog.import.proceed"));
                    if (confirm != 1)
                    {
                        AppendActivity(_loc.GetString("import.cancelled"));
                        return;
                    }

                    ExecuteConfirmedImportInBackground(selected, plan, launchAgent);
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

    private void ExecuteConfirmedImportInBackground(FourWayStatus selected, ImportPlan plan, bool launchAgent)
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
                await using (ProjectLock projectLock = await ProjectLock.AcquireAsync(vault.Paths.VaultRoot, selected.Project.Id))
                {
                    result = await ExternalContextImporter.ExecuteFastImportAsync(
                        plan,
                        wtPath,
                        _config.Limits);
                }

                EndBusy();
                _app?.Invoke(() =>
                {
                    AppendActivity(_loc.Format(
                        "import.done",
                        result.ImportedTrackedFiles.Count,
                        result.ImportedScratchFiles.Count,
                        result.SkippedSecretCandidates.Count));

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
                            prompt);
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
            _ = Task.Run(async () =>
            {
                try
                {
                    SyncEngine engine = await CreateSyncEngineAsync();
                    IReadOnlyList<ContextConflictFile> files = await engine.GetConflictFilesAsync(selected.Project.Id);
                    string prompt = _promptBuilder.BuildContextConflictMergePrompt(
                        selected.Project.RelPath,
                        selected.LocalRepoPath,
                        files);

                    _app.Invoke(() => LaunchAgentModal(
                        selected.Project.Id,
                        selected.LocalRepoPath,
                        AgentWorkflowKind.ContextConflictMerge,
                        prompt));
                }
                catch (Exception ex) when (IsHandledOperationalException(ex))
                {
                    AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
                }
            });
            return;
        }

        if (selected.Health is SyncHealth.RepoDiverged or SyncHealth.DirtyConflict or SyncHealth.BranchMismatch)
        {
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

                    _app.Invoke(() => LaunchAgentModal(
                        selected.Project.Id,
                        selected.LocalRepoPath,
                        AgentWorkflowKind.CodeConflictDiagnose,
                        prompt));
                }
                catch (Exception ex) when (IsHandledOperationalException(ex))
                {
                    AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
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
        StringBuilder sb = new();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{_keyStoreStatus.BackendName}: {_keyStoreStatus.SecurityNote}");

        if (selected is not null)
        {
            IReadOnlyList<SecretDescriptor> secrets = ProjectSecretManager.ListSecrets(selected.WorktreePath);
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"{selected.Project.RelPath} ({secrets.Count}):");
            foreach (SecretDescriptor descriptor in secrets)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  - {descriptor.Name} -> {descriptor.LocalPlaintextPath}");
            }
        }

        _ = MessageBox.Query(
            _app,
            _loc.GetString("tui.dialog.secret.title"),
            sb.ToString().TrimEnd(),
            _loc.GetString("tui.dialog.ok"));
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
                StringBuilder sb = new();
                foreach (AgentBindingStatus st in statuses)
                {
                    string ruleText = st.RulesInstalled
                        ? _loc.Format("rules.state.installed", st.RulesVersion, st.RulesLanguageCode ?? "legacy")
                        : _loc.GetString("rules.state.none");
                    string mcpText = st.McpRegistered
                        ? _loc.GetString("rules.mcp.registered")
                        : _loc.GetString("rules.mcp.none");
                    sb.AppendLine(CultureInfo.InvariantCulture, $"{st.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}");
                }

                EndBusy();
                _app.Invoke(() =>
                {
                    int? choice = MessageBox.Query(
                        _app,
                        _loc.GetString("tui.dialog.rules.title"),
                        sb.ToString().TrimEnd(),
                        _loc.GetString("tui.dialog.rules.inject"),
                        _loc.GetString("tui.dialog.rules.eject"),
                        _loc.GetString("tui.dialog.cancel"));

                    if (choice == 0)
                    {
                        RunRulesActionInBackground(inject: true);
                    }
                    else if (choice == 1)
                    {
                        int? confirmEject = MessageBox.Query(
                            _app,
                            _loc.GetString("tui.dialog.rules.title"),
                            _loc.GetString("tui.dialog.rules.eject_confirm"),
                            _loc.GetString("tui.dialog.cancel"),
                            _loc.GetString("tui.dialog.rules.eject_proceed"));
                        if (confirmEject == 1)
                        {
                            RunRulesActionInBackground(inject: false);
                        }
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

    private void RunRulesActionInBackground(bool inject)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                AgentBindingService service = new(localization: _loc);
                if (inject)
                {
                    string cmd = CliDispatcher.ResolveCurrentExecutable();
                    _ = await service.InjectAsync(cmd, languageCode: _loc.CurrentLanguage);
                    AppendActivity(_loc.Format("rules.inject.done", _loc.CurrentLanguage, cmd));
                }
                else
                {
                    _ = await service.EjectAsync();
                    AppendActivity(_loc.GetString("rules.eject.done"));
                }
            }
            catch (Exception ex) when (IsHandledOperationalException(ex))
            {
                AppendActivity(_loc.Format("cli.error.prefix", ex.Message));
            }
        });
    }

    private void LaunchAgentModal(
        string projectId,
        string repoPath,
        AgentWorkflowKind workflow,
        string prompt)
    {
        if (_app is null)
        {
            return;
        }

        try
        {
            IAgentRunner runner = _agentRegistry.ResolveAvailableRunner(null, _config.DefaultAgent);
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
        VaultRepository vault = new(_config, _git, _repoInspector, _loc);
        await vault.InitializeVaultAsync();
        CrossPlatformKeyStore keyStore = new(_config.VaultPath);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore);
        return new SyncEngine(_config, _git, vault, _repoInspector, new SecretLeakScanner(), secretHook, _loc);
    }

    private bool TryBeginBusy() => Interlocked.CompareExchange(ref _isBusy, 1, 0) == 0;

    private void EndBusy() => Volatile.Write(ref _isBusy, 0);

    private static bool IsHandledOperationalException(Exception ex) => ex is
        IOException
        or InvalidOperationException
        or ArgumentException
        or KeyNotFoundException
        or TimeoutException
        or CryptographicException;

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
        List<string> snapshot;
        lock (_logLock)
        {
            _activityLines.Add(timestamped);
            snapshot = [.. _activityLines];
        }

        _app?.Invoke(() =>
        {
            if (_views is not null)
            {
                _views.ActivityView.SetSource(new ObservableCollection<string>(snapshot));
                _views.ActivityView.MoveEnd(false);
            }
        });
    }

    private string FormatInspectionPopupSummary(string relPath, CodebaseInspectionReport report)
    {
        StringBuilder sb = new();
        sb.AppendLine(_loc.Format("inspect.card.header", relPath));
        sb.AppendLine(_loc.Format(
            "inspect.card.volume",
            report.TotalLinesOfCode,
            report.SourceFileCount,
            report.TopLevelDirCount,
            report.SecondLevelDirCount));
        string yesLabel = _loc.GetString("common.state.yes");
        string noLabel = _loc.GetString("common.state.no");
        sb.AppendLine(_loc.Format(
            "inspect.card.clarity",
            report.ClarityScore,
            report.HasReadme ? yesLabel : noLabel,
            report.HasArchitectureDocs ? yesLabel : noLabel,
            report.HasAutomatedTests ? yesLabel : noLabel));
        sb.AppendLine(_loc.Format("inspect.card.risk", report.RiskLevel, report.RecommendedInitMode));
        foreach (string reason in report.RiskReasons)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {reason}");
        }

        return sb.ToString().TrimEnd();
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
        public required Label AlertBanner { get; init; }

        public required FrameView ProjectsFrame { get; init; }

        public required ListView ProjectListView { get; init; }

        public required ListView DetailView { get; init; }

        public required ListView ActivityView { get; init; }
    }
}
