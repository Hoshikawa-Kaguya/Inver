using System.Globalization;
using System.Text;
using Inver.App.Cli;
using Inver.Core.Localization;
using Inver.Core.Update;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// TUI 独立「版本检查与原地更新」模态弹窗的结果摘要。
/// </summary>
public sealed class UpdateDialogResult
{
    /// <summary>
    /// 指示用户是否已成功完成原地替换。
    /// </summary>
    public bool Updated { get; init; }

    /// <summary>
    /// 指示用户是否点击了「立即退出 TUI」以重启进入新版本。
    /// </summary>
    public bool ExitRequested { get; init; }

    /// <summary>
    /// 本次弹窗关闭时最新的版本检查快照（供主窗口同步刷新标题栏与横幅）。
    /// </summary>
    public UpdateCheckResult? LatestCheckResult { get; init; }

    /// <summary>
    /// 成功更新时的目标版本号。
    /// </summary>
    public string? InstalledVersion { get; init; }
}

/// <summary>
/// TUI 独立「版本检查与原地更新」模态弹窗（按 <c>V</c> 或从 <c>Config</c> 配置中心打开），
/// 支持手动检查最新版本、查看 Release 说明摘要以及带实时进度与安全门禁的原地更新。
/// </summary>
public static class UpdateDialog
{
    /// <summary>
    /// 打开模态版本更新窗口，并在关闭时返回检查与更新状态。
    /// </summary>
    /// <param name="app">Terminal.Gui 应用实例。</param>
    /// <param name="currentVersion">当前运行版本号。</param>
    /// <param name="initialResult">可选的后台已缓存或已拉取的检查结果。</param>
    /// <param name="loc">多语言服务。</param>
    /// <param name="sourceOverride">可选发布源覆写（默认遵循环境变量与官方 GitHub）。</param>
    /// <returns>弹窗执行结果。</returns>
    public static UpdateDialogResult ShowModal(
        IApplication app,
        string currentVersion,
        UpdateCheckResult? initialResult,
        ILocalizationService loc,
        string? sourceOverride = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(loc);

        UpdateCheckResult? currentResult = initialResult;
        bool updated = false;
        bool exitRequested = false;
        string? installedVersion = null;
        int isBusy = 0;

        using CancellationTokenSource dialogCts = new();
        using UpdateModalDialog dialog = new()
        {
            Title = loc.GetString("tui.update.title"),
            Width = Dim.Percent(84),
            Height = Dim.Percent(80),
        };

        Label currentLabel = new()
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
            Height = 1,
            Text = loc.Format("tui.update.current_version", currentVersion),
        };

        Label latestLabel = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 1,
        };

        Label sourceLabel = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
            Height = 1,
        };

#pragma warning disable CS0618
        TextView statusView = new()
        {
            X = 1,
            Y = 4,
            Width = Dim.Fill(1),
            Height = 2,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
        };

        FrameView notesFrame = new()
        {
            Title = loc.GetString("tui.update.notes_header"),
            X = 1,
            Y = 6,
            Width = Dim.Fill(1),
            Height = Dim.Fill(3),
        };

        TextView notesView = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
#pragma warning restore CS0618
        notesFrame.Add(notesView);

        Button checkBtn = new()
        {
            Text = loc.GetString("tui.update.btn.check_now"),
        };
        Button installBtn = new()
        {
            Text = loc.GetString("tui.update.btn.install"),
            Enabled = false,
        };
        Button closeBtn = new()
        {
            Text = loc.GetString("tui.update.btn.close"),
        };

        SelfUpdateTargetGuard envGuard = SelfUpdateService.ValidateSelfUpdateTarget();

        void RenderState(string? overrideStatus = null)
        {
            string sourceDisplay = currentResult is not null && !string.IsNullOrWhiteSpace(currentResult.SourceLabel)
                ? currentResult.SourceLabel
                : ReleaseManifestClient.ResolveSourceOverride(sourceOverride) ?? "GitHub Releases";

            sourceLabel.Text = loc.Format("tui.update.source", sourceDisplay);

            if (currentResult is null)
            {
                latestLabel.Text = loc.GetString("tui.update.latest_unknown");
                notesView.Text = loc.GetString("tui.update.notes_empty");
                statusView.Text = overrideStatus ?? loc.GetString("tui.update.status_checking");
                installBtn.Enabled = false;
                return;
            }

            string publishedDisplay = currentResult.PublishedAtUtc.HasValue
                ? currentResult.PublishedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : currentResult.LatestTag;
            latestLabel.Text = loc.Format("tui.update.latest_version", currentResult.LatestVersion, publishedDisplay);

            StringBuilder notesBuilder = new();
            if (!string.IsNullOrWhiteSpace(currentResult.ReleaseUrl))
            {
                notesBuilder.AppendLine(currentResult.ReleaseUrl);
                notesBuilder.AppendLine();
            }

            notesBuilder.Append(string.IsNullOrWhiteSpace(currentResult.ReleaseNotes)
                ? loc.GetString("tui.update.notes_empty")
                : currentResult.ReleaseNotes);
            notesView.Text = notesBuilder.ToString().TrimEnd();

            if (!string.IsNullOrWhiteSpace(overrideStatus))
            {
                statusView.Text = overrideStatus;
            }
            else if (currentResult.UpdateAvailable)
            {
                statusView.Text = envGuard.CanSelfUpdate
                    ? loc.Format("tui.update.status_available", currentResult.LatestVersion)
                    : loc.Format("tui.update.status_guard_blocked", UpdateCommands.FormatGuardReason(envGuard, loc));
            }
            else if (currentResult.IsDowngrade)
            {
                statusView.Text = loc.Format("tui.update.status_downgrade", currentResult.LatestVersion, currentResult.CurrentVersion);
            }
            else
            {
                statusView.Text = loc.Format("tui.update.status_uptodate", currentResult.CurrentVersion);
            }

            bool busy = Volatile.Read(ref isBusy) != 0;
            checkBtn.Enabled = !busy;
            installBtn.Enabled = !busy && !updated && currentResult.UpdateAvailable && envGuard.CanSelfUpdate;
        }

        void RunCheckInBackground()
        {
            if (Interlocked.CompareExchange(ref isBusy, 1, 0) != 0)
            {
                return;
            }

            checkBtn.Enabled = false;
            installBtn.Enabled = false;
            statusView.Text = loc.GetString("tui.update.status_checking");

            _ = Task.Run(async () =>
            {
                try
                {
                    using SelfUpdateService service = new(currentVersion: currentVersion);
                    UpdateCheckResult fresh = await service.CheckForUpdateAsync(
                        new UpdateCheckOptions
                        {
                            SourceOverride = sourceOverride,
                            UseCooldownCache = false,
                            PersistState = true,
                        },
                        dialogCts.Token);

                    if (dialogCts.IsCancellationRequested)
                    {
                        return;
                    }

                    app.Invoke(() =>
                    {
                        currentResult = fresh;
                        Interlocked.Exchange(ref isBusy, 0);
                        RenderState();
                        if (installBtn.Enabled)
                        {
                            installBtn.SetFocus();
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref isBusy, 0);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or InvalidDataException or FormatException or TimeoutException or PlatformNotSupportedException)
                {
                    if (dialogCts.IsCancellationRequested)
                    {
                        return;
                    }

                    app.Invoke(() =>
                    {
                        Interlocked.Exchange(ref isBusy, 0);
                        RenderState(loc.Format("tui.update.status_failed", ex.Message));
                    });
                }
            });
        }

        void RunInstallInBackground()
        {
            if (currentResult is null || !currentResult.UpdateAvailable)
            {
                return;
            }

            if (!envGuard.CanSelfUpdate)
            {
                _ = MessageBox.ErrorQuery(
                    app,
                    loc.GetString("tui.update.title"),
                    UpdateCommands.FormatGuardReason(envGuard, loc),
                    loc.GetString("tui.dialog.ok"));
                return;
            }

            if (currentResult.IsMajorUpgrade)
            {
                int? confirm = MessageBox.Query(
                    app,
                    loc.GetString("tui.update.title"),
                    loc.Format("tui.update.confirm_major", currentResult.CurrentVersion, currentResult.LatestVersion),
                    loc.GetString("tui.dialog.cancel"),
                    loc.GetString("tui.update.confirm_proceed"));
                if (confirm != 1)
                {
                    return;
                }
            }

            if (Interlocked.CompareExchange(ref isBusy, 1, 0) != 0)
            {
                return;
            }

            checkBtn.Enabled = false;
            installBtn.Enabled = false;
            closeBtn.Enabled = false;
            statusView.Text = loc.GetString("update.cli.stage.checksum");

            UpdateCheckResult seedResult = currentResult;
            _ = Task.Run(async () =>
            {
                try
                {
                    using SelfUpdateService service = new(currentVersion: currentVersion);
                    UpdateCheckResult actionable = seedResult;
                    if (string.IsNullOrWhiteSpace(actionable.AssetDownloadUrl)
                        || string.IsNullOrWhiteSpace(actionable.ChecksumDownloadUrl))
                    {
                        actionable = await service.CheckForUpdateAsync(
                            new UpdateCheckOptions
                            {
                                SourceOverride = sourceOverride,
                                UseCooldownCache = false,
                                PersistState = true,
                            },
                            dialogCts.Token);
                    }

                    int lastPercent = -5;
                    IProgress<UpdateProgressReport> progress = new CallbackProgress(report =>
                    {
                        string text = FormatProgressText(report, loc, ref lastPercent);
                        if (string.IsNullOrEmpty(text) || dialogCts.IsCancellationRequested)
                        {
                            return;
                        }

                        app.Invoke(() => statusView.Text = text);
                    });

                    SelfUpdateApplyResult applyResult = await service.ApplyUpdateAsync(actionable, progress, dialogCts.Token);

                    if (dialogCts.IsCancellationRequested)
                    {
                        return;
                    }

                    app.Invoke(() =>
                    {
                        updated = true;
                        installedVersion = applyResult.InstalledVersion;
                        currentResult = new UpdateCheckResult
                        {
                            CurrentVersion = applyResult.InstalledVersion,
                            LatestVersion = applyResult.InstalledVersion,
                            LatestTag = applyResult.InstalledTag,
                            UpdateAvailable = false,
                            IsDowngrade = false,
                            IsMajorUpgrade = false,
                            IsPrerelease = actionable.IsPrerelease,
                            ReleaseName = actionable.ReleaseName,
                            ReleaseNotes = actionable.ReleaseNotes,
                            ReleaseUrl = actionable.ReleaseUrl,
                            PublishedAtUtc = actionable.PublishedAtUtc,
                            AssetName = actionable.AssetName,
                            AssetDownloadUrl = actionable.AssetDownloadUrl,
                            ChecksumDownloadUrl = actionable.ChecksumDownloadUrl,
                            SourceLabel = actionable.SourceLabel,
                            FromCache = false,
                            CheckedAtUtc = DateTimeOffset.UtcNow,
                        };

                        Interlocked.Exchange(ref isBusy, 0);
                        closeBtn.Enabled = true;
                        RenderState(loc.Format("tui.update.activity_updated", applyResult.InstalledVersion));

                        string rulesHint = applyResult.OutdatedAgentRules.Count > 0
                            ? loc.Format(
                                "tui.update.done_rules_hint",
                                string.Join(", ", applyResult.OutdatedAgentRules.Select(item => item.AgentName)))
                            : string.Empty;

                        int? exitChoice = MessageBox.Query(
                            app,
                            loc.GetString("tui.update.done_title"),
                            loc.Format("tui.update.done_body", applyResult.InstalledVersion, applyResult.ExecutablePath, rulesHint),
                            loc.GetString("tui.update.done_exit_btn"),
                            loc.GetString("tui.update.done_stay_btn"));

                        if (exitChoice == 0)
                        {
                            exitRequested = true;
                            app.RequestStop(dialog);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref isBusy, 0);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or InvalidDataException or FormatException or TimeoutException or PlatformNotSupportedException)
                {
                    if (dialogCts.IsCancellationRequested)
                    {
                        return;
                    }

                    app.Invoke(() =>
                    {
                        Interlocked.Exchange(ref isBusy, 0);
                        closeBtn.Enabled = true;
                        string message = ex is SelfUpdateGuardException guardEx
                            ? UpdateCommands.FormatGuardReason(guardEx.Guard, loc)
                            : ex.Message;
                        RenderState(loc.Format("tui.update.status_failed", message));
                        _ = MessageBox.ErrorQuery(app, loc.GetString("tui.update.title"), message, loc.GetString("tui.dialog.ok"));
                    });
                }
            });
        }

        checkBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            RunCheckInBackground();
        };

        installBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            RunInstallInBackground();
        };

        closeBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            if (Volatile.Read(ref isBusy) == 0)
            {
                app.RequestStop(dialog);
            }
        };

        dialog.Add(currentLabel, latestLabel, sourceLabel, statusView, notesFrame);
        dialog.AddButton(checkBtn);
        dialog.AddButton(installBtn);
        dialog.AddButton(closeBtn);

        RenderState();
        if (currentResult is null)
        {
            RunCheckInBackground();
        }
        else if (installBtn.Enabled)
        {
            installBtn.SetFocus();
        }
        else
        {
            checkBtn.SetFocus();
        }

        app.Run(dialog);
        dialogCts.Cancel();

        return new UpdateDialogResult
        {
            Updated = updated,
            ExitRequested = exitRequested,
            LatestCheckResult = currentResult,
            InstalledVersion = installedVersion,
        };
    }

    private static string FormatProgressText(
        UpdateProgressReport report,
        ILocalizationService loc,
        ref int lastPercent)
    {
        if (report.Stage == UpdateProgressStage.Downloading)
        {
            if (report.TotalBytes is > 0)
            {
                int percent = (int)Math.Clamp((report.BytesReceived * 100L) / report.TotalBytes.Value, 0L, 100L);
                if (percent < 100 && percent - lastPercent < 5)
                {
                    return string.Empty;
                }

                lastPercent = percent;
                return loc.Format(
                    "update.cli.stage.downloading",
                    UpdateCommands.FormatByteSize(report.BytesReceived),
                    UpdateCommands.FormatByteSize(report.TotalBytes.Value),
                    percent);
            }

            return loc.Format("update.cli.stage.downloading_unknown", UpdateCommands.FormatByteSize(report.BytesReceived));
        }

        return report.Stage switch
        {
            UpdateProgressStage.FetchingChecksum => loc.GetString("update.cli.stage.checksum"),
            UpdateProgressStage.VerifyingChecksum => loc.GetString("update.cli.stage.verifying_checksum"),
            UpdateProgressStage.VerifyingBinary => loc.GetString("update.cli.stage.verifying_binary"),
            UpdateProgressStage.ReplacingBinary => loc.GetString("update.cli.stage.replacing"),
            UpdateProgressStage.ProbingAgentRules => loc.GetString("update.cli.stage.probing_rules"),
            _ => string.Empty,
        };
    }

    private sealed class UpdateModalDialog : Dialog
    {
        protected override bool OnAccepting(CommandEventArgs args)
        {
            args.Handled = true;
            return true;
        }
    }

    private sealed class CallbackProgress : IProgress<UpdateProgressReport>
    {
        private readonly Action<UpdateProgressReport> _handler;

        public CallbackProgress(Action<UpdateProgressReport> handler)
        {
            _handler = handler;
        }

        public void Report(UpdateProgressReport value) => _handler(value);
    }
}
