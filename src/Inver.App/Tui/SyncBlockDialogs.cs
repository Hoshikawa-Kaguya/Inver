using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Inver.Agents;
using Inver.Core.Configuration;
using Inver.Core.Discovery;
using Inver.Core.Domain;
using Inver.Core.Import;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Rules;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// 同步防泄漏审阅、外部导入预分类、体检初始化、规则挂载、冲突处置与扫描纳管的交互式 TUI 弹窗集合。
/// </summary>
public static class SyncBlockDialogs
{
    /// <summary>
    /// 展示防泄漏拦截的全部具体命中文件与行号明细，支持开发者逐项批准泄漏豁免（跨机同步）或标记本地跳过机密（迁入 <c>secrets-local/</c> 绝不上云）。
    /// </summary>
    /// <param name="app">Terminal.Gui 应用实例。</param>
    /// <param name="config">本机配置。</param>
    /// <param name="project">目标受管工程。</param>
    /// <param name="initialFindings">本次拦截的脱敏命中清单。</param>
    /// <param name="engine">同步引擎。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>若用户点击「重试推送」返回 <c>true</c>。</returns>
    public static bool ShowLeakBlockedDialog(
        IApplication app,
        LocalConfig config,
        ManagedProjectEntry project,
        IReadOnlyList<SecretLeakFinding> initialFindings,
        SyncEngine engine,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(initialFindings);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(loc);

        List<SecretLeakFinding> remaining = [.. initialFindings];
        bool retryPush = false;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.Format("tui.leak.dialog_title", project.RelPath),
            Width = Dim.Percent(92),
            Height = Dim.Percent(84),
        };

#pragma warning disable CS0618
        TextView headerView = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 3,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
            Text = loc.Format("tui.leak.dialog_header", remaining.Count),
        };

        ListView findingList = new()
        {
            X = 0,
            Y = 3,
            Width = Dim.Fill(),
            Height = Dim.Fill(7),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

#pragma warning disable CS0618
        TextView detailView = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = Pos.AnchorEnd(6),
            Width = Dim.Fill(),
            Height = 3,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
        };

        Button allowFindingBtn = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.leak.btn.allow_finding"),
        };
        Button allowFileBtn = new()
        {
            X = Pos.Right(allowFindingBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.leak.btn.allow_file"),
        };
        Button localSkipBtn = new()
        {
            X = Pos.Right(allowFileBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.leak.btn.local_skip"),
        };

        Button retryBtn = new()
        {
            Text = loc.GetString("tui.leak.btn.retry_push"),
        };
        Button closeBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void RefreshList()
        {
            headerView.Text = remaining.Count > 0
                ? loc.Format("tui.leak.dialog_header", remaining.Count)
                : loc.GetString("tui.leak.dialog_all_handled");

            ObservableCollection<string> rows = [];
            foreach (SecretLeakFinding f in remaining)
            {
                string riskPrefix = f.IsKnownProjectSecret ? loc.GetString("tui.leak.high_risk_tag") + " " : string.Empty;
                rows.Add($"  {riskPrefix}{f.RelativePath}:{f.LineNumber}  [{f.RuleName}] -> {f.MaskedPreview}");
            }

            if (rows.Count == 0)
            {
                rows.Add("  " + loc.GetString("leak.cli.none"));
            }

            findingList.SetSource(rows);
            findingList.SelectedItem = 0;

            bool hasItems = remaining.Count > 0;
            allowFindingBtn.Enabled = hasItems;
            allowFileBtn.Enabled = hasItems;
            localSkipBtn.Enabled = hasItems;
            UpdateDetail();
        }

        void UpdateDetail()
        {
            int idx = findingList.SelectedItem ?? -1;
            if (idx < 0 || idx >= remaining.Count)
            {
                detailView.Text = loc.GetString("tui.leak.detail_empty");
                return;
            }

            SecretLeakFinding f = remaining[idx];
            string extra = f.IsKnownProjectSecret
                ? loc.GetString("tui.leak.known_secret_warning")
                : loc.GetString("tui.leak.finding_hint");
            detailView.Text = $"{f.RelativePath}:{f.LineNumber} | {f.RuleName} | {f.MaskedPreview}\n{extra}";
        }

        findingList.ValueChanged += (_, _) => UpdateDetail();

        allowFindingBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int idx = findingList.SelectedItem ?? -1;
            if (idx < 0 || idx >= remaining.Count)
            {
                return;
            }

            SecretLeakFinding f = remaining[idx];
            if (f.IsKnownProjectSecret)
            {
                int? highRiskConfirm = MessageBox.ErrorQuery(
                    app,
                    loc.GetString("tui.leak.high_risk_title"),
                    loc.Format("tui.leak.high_risk_confirm", f.RelativePath, f.LineNumber),
                    loc.GetString("tui.dialog.cancel"),
                    loc.GetString("tui.leak.high_risk_proceed"));
                if (highRiskConfirm != 1)
                {
                    return;
                }
            }

            LeakExemptionEntry exemption = LeakExemptionMatcher.CreateFindingExemption(f, config.DeviceName);
            _ = engine.ApproveLeakExemptionsAsync(project.Id, [exemption]).GetAwaiter().GetResult();
            remaining.RemoveAll(item => LeakExemptionMatcher.IsExempted(item, [exemption]));
            RefreshList();
        };

        allowFileBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int idx = findingList.SelectedItem ?? -1;
            if (idx < 0 || idx >= remaining.Count)
            {
                return;
            }

            SecretLeakFinding f = remaining[idx];
            int? confirm = MessageBox.Query(
                app,
                loc.GetString("tui.leak.btn.allow_file"),
                loc.Format("tui.leak.allow_file_confirm", f.RelativePath),
                loc.GetString("tui.dialog.cancel"),
                loc.GetString("tui.leak.btn.allow_file"));
            if (confirm != 1)
            {
                return;
            }

            LeakExemptionEntry fileExemption = LeakExemptionMatcher.CreateWholeFileExemption(f.RelativePath, config.DeviceName);
            _ = engine.ApproveLeakExemptionsAsync(project.Id, [fileExemption]).GetAwaiter().GetResult();
            remaining.RemoveAll(item => LeakExemptionMatcher.IsExempted(item, [fileExemption]));
            RefreshList();
        };

        localSkipBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int idx = findingList.SelectedItem ?? -1;
            if (idx < 0 || idx >= remaining.Count)
            {
                return;
            }

            SecretLeakFinding f = remaining[idx];
            int? confirm = MessageBox.Query(
                app,
                loc.GetString("tui.leak.btn.local_skip"),
                loc.Format("tui.leak.local_skip_confirm", f.RelativePath),
                loc.GetString("tui.dialog.cancel"),
                loc.GetString("tui.leak.btn.local_skip"));
            if (confirm != 1)
            {
                return;
            }

            LocalOnlySkipEntry quarantined = engine.QuarantineFileAsLocalOnlySkipAsync(project.Id, f.RelativePath).GetAwaiter().GetResult();
            remaining.RemoveAll(item => string.Equals(item.RelativePath, f.RelativePath, StringComparison.OrdinalIgnoreCase));
            _ = MessageBox.Query(
                app,
                loc.GetString("tui.leak.btn.local_skip"),
                loc.Format("tui.leak.local_skip_moved", f.RelativePath, quarantined.LocalFilePath),
                loc.GetString("tui.dialog.ok"));
            RefreshList();
        };

        retryBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            retryPush = true;
            app.RequestStop(dialog);
        };

        closeBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(headerView, findingList, detailView, allowFindingBtn, allowFileBtn, localSkipBtn);
        dialog.AddButton(retryBtn);
        dialog.AddButton(closeBtn);
        RefreshList();
        findingList.SetFocus();
        app.Run(dialog);
        return retryPush;
    }

    /// <summary>
    /// 展示外部文档目录导入预分类详情（总字节数、7 类统计、活跃阶段选择及疑似凭据逐文件三态处置）。
    /// </summary>
    public static (bool Confirmed, string? ActivePhaseId) ShowImportPreviewDialog(
        IApplication app,
        FourWayStatus selected,
        ImportPlan plan,
        IReadOnlyList<string> activePhaseIds,
        bool vaultSecretsUnlocked,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(activePhaseIds);
        ArgumentNullException.ThrowIfNull(loc);

        List<ImportFileItem> interactiveSecrets =
        [
            .. plan.Items.Where(i => i.Category == ImportCategory.SecretCandidate && !i.IsPreSkippedLocalOnly),
        ];
        int preSkippedLocalCount = plan.Items.Count(i => i.Category == ImportCategory.SecretCandidate && i.IsPreSkippedLocalOnly);

        List<string?> phaseChoices = [null];
        phaseChoices.AddRange(activePhaseIds);
        int selectedPhaseIdx = activePhaseIds.Count > 0 ? 1 : 0;

        bool confirmed = false;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.import.confirm_title"),
            Width = Dim.Percent(92),
            Height = Dim.Percent(86),
        };

        string overwriteNote = selected.Project.Initialized
            ? loc.GetString("tui.dialog.import.confirm_overwrite_note")
            : string.Empty;

#pragma warning disable CS0618
        TextView summaryView = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 6,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
            Text = loc.Format(
                "tui.import.preview_summary_rich",
                selected.Project.RelPath,
                plan.SourceDirectory,
                FormatBytes(plan.TotalBytes),
                plan.CountByCategory(ImportCategory.StateEntry),
                plan.CountByCategory(ImportCategory.Plan),
                plan.CountByCategory(ImportCategory.Note),
                plan.CountByCategory(ImportCategory.Archive),
                plan.CountByCategory(ImportCategory.Evidence),
                plan.CountByCategory(ImportCategory.Scratch),
                interactiveSecrets.Count,
                preSkippedLocalCount,
                overwriteNote),
        };

        Button phaseBtn = new()
        {
            X = 0,
            Y = 6,
        };

        Label secretListHeader = new()
        {
            X = 0,
            Y = 8,
            Width = Dim.Fill(),
            Text = loc.Format("tui.import.secret_list_header", interactiveSecrets.Count),
        };

        ListView secretList = new()
        {
            X = 0,
            Y = 9,
            Width = Dim.Fill(),
            Height = Dim.Fill(6),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

#pragma warning disable CS0618
        TextView secretDetail = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = Pos.AnchorEnd(5),
            Width = Dim.Fill(),
            Height = 2,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
        };

        Button cycleDispositionBtn = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.import.btn.cycle_disposition"),
            Enabled = interactiveSecrets.Count > 0,
        };

        Button proceedBtn = new()
        {
            Text = loc.GetString("tui.dialog.import.proceed"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void RefreshPhaseButton()
        {
            string? phase = phaseChoices[selectedPhaseIdx];
            string phaseLabel = string.IsNullOrWhiteSpace(phase)
                ? loc.GetString("tui.import.phase_none")
                : phase;
            phaseBtn.Text = loc.Format("tui.import.phase_selector", phaseLabel);
        }

        void RefreshSecretList(int keepIndex)
        {
            ObservableCollection<string> rows = [];
            foreach (ImportFileItem item in interactiveSecrets)
            {
                string disp = FormatDisposition(item.SecretDisposition, loc);
                rows.Add($"  [{disp}] {item.SourceRelativePath} — {item.Reason}");
            }

            if (rows.Count == 0)
            {
                rows.Add("  " + loc.GetString("leak.cli.none"));
            }

            secretList.SetSource(rows);
            if (rows.Count > 0)
            {
                secretList.SelectedItem = Math.Clamp(keepIndex, 0, rows.Count - 1);
            }

            UpdateSecretDetail();
        }

        void UpdateSecretDetail()
        {
            int idx = secretList.SelectedItem ?? -1;
            if (idx < 0 || idx >= interactiveSecrets.Count)
            {
                secretDetail.Text = loc.GetString("tui.import.secret_detail_empty");
                return;
            }

            ImportFileItem item = interactiveSecrets[idx];
            if (item.LeakFindings.Count > 0)
            {
                SecretLeakFinding first = item.LeakFindings[0];
                secretDetail.Text = $"{item.SourceRelativePath} ({FormatBytes(item.SizeBytes)})\nL{first.LineNumber} [{first.RuleName}] -> {first.MaskedPreview}";
            }
            else
            {
                secretDetail.Text = $"{item.SourceRelativePath} ({FormatBytes(item.SizeBytes)})\n{item.Reason}";
            }
        }

        void CycleSelectedDisposition()
        {
            int idx = secretList.SelectedItem ?? -1;
            if (idx < 0 || idx >= interactiveSecrets.Count)
            {
                return;
            }

            ImportFileItem item = interactiveSecrets[idx];
            ImportSecretDisposition next = item.SecretDisposition switch
            {
                ImportSecretDisposition.Skip => ImportSecretDisposition.AllowWithExemption,
                ImportSecretDisposition.AllowWithExemption => ImportSecretDisposition.MarkLocalOnlySkip,
                ImportSecretDisposition.MarkLocalOnlySkip => vaultSecretsUnlocked
                    ? ImportSecretDisposition.ConvertToSealedSecret
                    : ImportSecretDisposition.Skip,
                _ => ImportSecretDisposition.Skip,
            };

            item.SecretDisposition = next;
            RefreshSecretList(idx);
        }

        phaseBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            selectedPhaseIdx = (selectedPhaseIdx + 1) % phaseChoices.Count;
            RefreshPhaseButton();
        };

        secretList.ValueChanged += (_, _) => UpdateSecretDetail();
        secretList.KeyDown += (_, key) =>
        {
            if (key.KeyCode is KeyCode.Space or KeyCode.Enter && interactiveSecrets.Count > 0)
            {
                key.Handled = true;
                CycleSelectedDisposition();
            }
        };

        cycleDispositionBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            CycleSelectedDisposition();
        };

        proceedBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            confirmed = true;
            app.RequestStop(dialog);
        };

        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(summaryView, phaseBtn, secretListHeader, secretList, secretDetail, cycleDispositionBtn);
        dialog.AddButton(proceedBtn);
        dialog.AddButton(cancelBtn);

        RefreshPhaseButton();
        RefreshSecretList(0);
        if (interactiveSecrets.Count > 0)
        {
            secretList.SetFocus();
        }
        else
        {
            proceedBtn.SetFocus();
        }

        app.Run(dialog);
        return (confirmed, phaseChoices[selectedPhaseIdx]);
    }

    /// <summary>
    /// 展示完整的零 Token 静态体检卡片（含语言占比与 Git 历史），按推荐模式高亮按钮并允许临时切换无头 Agent。
    /// </summary>
    public static (AgentWorkflowKind? Workflow, AgentKind? AgentOverride) ShowInitDialog(
        IApplication app,
        FourWayStatus selected,
        CodebaseInspectionReport report,
        AgentKind defaultAgent,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(loc);

        StringBuilder sb = new();
        if (selected.Project.Initialized)
        {
            sb.AppendLine(loc.GetString("tui.dialog.init.overwrite_warning"));
        }

        sb.AppendLine(loc.Format("inspect.card.header", selected.Project.RelPath));
        sb.AppendLine(loc.Format(
            "inspect.card.volume",
            report.TotalLinesOfCode,
            report.SourceFileCount,
            report.TopLevelDirCount,
            report.SecondLevelDirCount));

        if (report.LanguageBreakdown.Count > 0)
        {
            string langs = string.Join(
                ", ",
                report.LanguageBreakdown.Select(l => string.Create(CultureInfo.InvariantCulture, $"{l.Language} {l.SharePercent:0.0}%")));
            sb.AppendLine(loc.Format("inspect.card.languages", langs));
        }

        string yesLabel = loc.GetString("common.state.yes");
        string noLabel = loc.GetString("common.state.no");
        sb.AppendLine(loc.Format(
            "inspect.card.clarity",
            report.ClarityScore,
            report.HasReadme ? yesLabel : noLabel,
            report.HasArchitectureDocs ? yesLabel : noLabel,
            report.HasAutomatedTests ? yesLabel : noLabel));

        if (report.GitHistory is not null)
        {
            sb.AppendLine(loc.Format(
                "inspect.card.history",
                report.GitHistory.TotalCommitCount,
                report.GitHistory.Recent30DayCommitCount,
                report.GitHistory.AverageRecentCommitMessageLength));
        }

        sb.AppendLine(loc.Format("inspect.card.risk", report.RiskLevel, report.RecommendedInitMode));
        foreach (string reason in report.RiskReasons)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {reason}");
        }

        AgentKind?[] agentChoices = [null, AgentKind.Antigravity, AgentKind.ClaudeCode, AgentKind.Codex];
        int agentIdx = 0;
        AgentWorkflowKind? chosenWorkflow = null;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.init.title"),
            Width = Dim.Percent(86),
            Height = Dim.Percent(78),
        };

#pragma warning disable CS0618
        TextView reportView = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(5),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
            Text = sb.ToString().TrimEnd(),
        };

        Button agentBtn = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
        };

        void RefreshAgentBtn()
        {
            AgentKind? ov = agentChoices[agentIdx];
            string label = ov is null
                ? loc.Format("tui.agent.selector_default", defaultAgent)
                : ov.Value.ToString();
            agentBtn.Text = loc.Format("tui.agent.selector_label", label);
        }

        agentBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            agentIdx = (agentIdx + 1) % agentChoices.Length;
            RefreshAgentBtn();
        };

        bool recommendLight = report.RecommendedInitMode == InitMode.Lightweight;
        Button lightBtn = new()
        {
            Text = recommendLight
                ? loc.GetString("tui.dialog.init.light")
                : loc.GetString("tui.dialog.init.light_plain"),
        };
        Button fullBtn = new()
        {
            Text = !recommendLight
                ? loc.GetString("tui.dialog.init.full_recommended")
                : loc.GetString("tui.dialog.init.full"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        lightBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            chosenWorkflow = AgentWorkflowKind.InitLightweight;
            app.RequestStop(dialog);
        };
        fullBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            chosenWorkflow = AgentWorkflowKind.InitFull;
            app.RequestStop(dialog);
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(reportView, agentBtn);
        if (recommendLight)
        {
            dialog.AddButton(lightBtn);
            dialog.AddButton(fullBtn);
        }
        else
        {
            dialog.AddButton(fullBtn);
            dialog.AddButton(lightBtn);
        }

        dialog.AddButton(cancelBtn);
        RefreshAgentBtn();
        (recommendLight ? lightBtn : fullBtn).SetFocus();
        app.Run(dialog);

        return (chosenWorkflow, agentChoices[agentIdx]);
    }

    /// <summary>
    /// 展示多 Agent 规则挂载与 MCP 状态（准确区分旧版可升级状态与配置文件路径），支持单 Agent 勾选与规则语言选择。
    /// </summary>
    public static (string? Action, List<AgentKind> SelectedAgents, string TargetLanguage) ShowRulesDialog(
        IApplication app,
        IReadOnlyList<AgentBindingStatus> statuses,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(loc);

        List<string> languages = [.. loc.AvailableLanguages];
        int langIdx = Math.Max(0, languages.FindIndex(l => string.Equals(l, loc.CurrentLanguage, StringComparison.OrdinalIgnoreCase)));
        string? chosenAction = null;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.rules.title"),
            Width = Dim.Percent(88),
            Height = Dim.Percent(78),
        };

        List<(AgentKind Kind, CheckBox Check)> checkboxes = [];
        int rowY = 0;
        StringBuilder pathSummary = new();

        foreach (AgentBindingStatus st in statuses)
        {
            string langLabel = st.RulesLanguageCode ?? "legacy";
            string ruleText = st.RulesInstalled
                ? (st.RulesUpToDate
                    ? loc.Format("rules.state.installed", st.RulesVersion, langLabel)
                    : loc.Format("rules.state.outdated", st.RulesVersion, langLabel))
                : loc.GetString("rules.state.none");
            string mcpText = st.McpRegistered
                ? loc.GetString("rules.mcp.registered")
                : loc.GetString("rules.mcp.none");

            if (st.Target.Kind is AgentKind kind)
            {
                CheckBox cb = new()
                {
                    X = 1,
                    Y = rowY,
                    Text = $"{st.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}",
                    AllowCheckStateNone = false,
                    Value = CheckState.Checked,
                };
                checkboxes.Add((kind, cb));
                dialog.Add(cb);
                rowY++;
            }

            pathSummary.AppendLine(CultureInfo.InvariantCulture, $"{st.Target.Name}:");
            pathSummary.AppendLine(CultureInfo.InvariantCulture, $"  Rules : {st.Target.RulesFilePath}");
            if (!string.IsNullOrWhiteSpace(st.Target.McpConfigFilePath))
            {
                pathSummary.AppendLine(CultureInfo.InvariantCulture, $"  MCP   : {st.Target.McpConfigFilePath}");
            }
        }

#pragma warning disable CS0618
        TextView pathView = new()
#pragma warning restore CS0618
        {
            X = 1,
            Y = rowY + 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(5),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
            Text = pathSummary.ToString().TrimEnd(),
        };

        Button langBtn = new()
        {
            X = 1,
            Y = Pos.AnchorEnd(3),
        };

        void RefreshLangBtn()
        {
            string currentLang = languages.Count > 0 ? languages[langIdx] : loc.CurrentLanguage;
            langBtn.Text = loc.Format("tui.rules.lang_selector", currentLang);
        }

        langBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            if (languages.Count > 0)
            {
                langIdx = (langIdx + 1) % languages.Count;
                RefreshLangBtn();
            }
        };

        Button injectBtn = new()
        {
            Text = loc.GetString("tui.rules.btn.inject_selected"),
        };
        Button ejectBtn = new()
        {
            Text = loc.GetString("tui.rules.btn.eject_selected"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        injectBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            chosenAction = "inject";
            app.RequestStop(dialog);
        };
        ejectBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int? confirm = MessageBox.Query(
                app,
                loc.GetString("tui.dialog.rules.title"),
                loc.GetString("tui.dialog.rules.eject_confirm"),
                loc.GetString("tui.dialog.cancel"),
                loc.GetString("tui.dialog.rules.eject_proceed"));
            if (confirm == 1)
            {
                chosenAction = "eject";
                app.RequestStop(dialog);
            }
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(pathView, langBtn);
        dialog.AddButton(injectBtn);
        dialog.AddButton(ejectBtn);
        dialog.AddButton(cancelBtn);
        RefreshLangBtn();
        injectBtn.SetFocus();
        app.Run(dialog);

        List<AgentKind> selectedKinds =
        [
            .. checkboxes.Where(item => item.Check.Value == CheckState.Checked).Select(item => item.Kind),
        ];
        string targetLang = languages.Count > 0 ? languages[langIdx] : loc.CurrentLanguage;
        return (chosenAction, selectedKinds, targetLang);
    }

    /// <summary>
    /// 展示扫描发现的未纳管 Git 仓库勾选清单，支持全选/反选后精准纳管选定仓库。
    /// </summary>
    public static List<DiscoveredRepo> ShowScanEnrollDialog(
        IApplication app,
        IReadOnlyList<DiscoveredRepo> discovered,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(discovered);
        ArgumentNullException.ThrowIfNull(loc);

        bool[] selectedFlags = Enumerable.Repeat(true, discovered.Count).ToArray();
        bool confirmed = false;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.scan.title"),
            Width = Dim.Percent(84),
            Height = Dim.Percent(76),
        };

        Label header = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Text = loc.Format("tui.scan.select_header", discovered.Count),
        };

        ListView repoList = new()
        {
            X = 0,
            Y = 2,
            Width = Dim.Fill(),
            Height = Dim.Fill(5),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

        Button selectAllBtn = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.scan.btn.select_all"),
        };
        Button selectNoneBtn = new()
        {
            X = Pos.Right(selectAllBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.scan.btn.select_none"),
        };
        Button toggleBtn = new()
        {
            X = Pos.Right(selectNoneBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.scan.btn.toggle"),
        };

        Button enrollBtn = new()
        {
            Text = loc.GetString("tui.scan.btn.enroll_selected"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void RefreshRows(int keepIdx)
        {
            ObservableCollection<string> rows = [];
            for (int i = 0; i < discovered.Count; i++)
            {
                string mark = selectedFlags[i] ? "[x]" : "[ ]";
                rows.Add($"  {mark} {discovered[i].RelPath}");
            }

            repoList.SetSource(rows);
            if (rows.Count > 0)
            {
                repoList.SelectedItem = Math.Clamp(keepIdx, 0, rows.Count - 1);
            }
        }

        void ToggleCurrent()
        {
            int idx = repoList.SelectedItem ?? -1;
            if (idx >= 0 && idx < selectedFlags.Length)
            {
                selectedFlags[idx] = !selectedFlags[idx];
                RefreshRows(idx);
            }
        }

        repoList.KeyDown += (_, key) =>
        {
            if (key.KeyCode is KeyCode.Space or KeyCode.Enter)
            {
                key.Handled = true;
                ToggleCurrent();
            }
        };
        toggleBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ToggleCurrent();
        };
        selectAllBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Array.Fill(selectedFlags, true);
            RefreshRows(repoList.SelectedItem ?? 0);
        };
        selectNoneBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Array.Fill(selectedFlags, false);
            RefreshRows(repoList.SelectedItem ?? 0);
        };
        enrollBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            confirmed = true;
            app.RequestStop(dialog);
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(header, repoList, selectAllBtn, selectNoneBtn, toggleBtn);
        dialog.AddButton(enrollBtn);
        dialog.AddButton(cancelBtn);
        RefreshRows(0);
        repoList.SetFocus();
        app.Run(dialog);

        if (!confirmed)
        {
            return [];
        }

        List<DiscoveredRepo> picked = [];
        for (int i = 0; i < discovered.Count; i++)
        {
            if (selectedFlags[i])
            {
                picked.Add(discovered[i]);
            }
        }

        return picked;
    }

    /// <summary>
    /// 展示上下文冲突文件列表，支持逐文件选「保留本机 (--ours)」「采用远端 (--theirs)」或启动无头 Agent 语义合并（可选临时切换 Agent）。
    /// </summary>
    public static (bool LaunchAgent, AgentKind? AgentOverride, bool ResolvedAny) ShowContextConflictDialog(
        IApplication app,
        FourWayStatus selected,
        IReadOnlyList<ContextConflictFile> initialConflicts,
        SyncEngine engine,
        AgentKind defaultAgent,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(initialConflicts);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(loc);

        List<ContextConflictFile> files = [.. initialConflicts];
        AgentKind?[] agentChoices = [null, AgentKind.Antigravity, AgentKind.ClaudeCode, AgentKind.Codex];
        int agentIdx = 0;
        bool launchAgent = false;
        bool resolvedAny = false;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.conflict.title"),
            Width = Dim.Percent(88),
            Height = Dim.Percent(78),
        };

        Label header = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Text = loc.Format("tui.conflict.header", selected.Project.RelPath, files.Count),
        };

        ListView fileList = new()
        {
            X = 0,
            Y = 2,
            Width = Dim.Fill(),
            Height = Dim.Fill(6),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

        Button oursBtn = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.conflict.btn.ours"),
        };
        Button theirsBtn = new()
        {
            X = Pos.Right(oursBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.conflict.btn.theirs"),
        };
        Button agentSelectorBtn = new()
        {
            X = Pos.Right(theirsBtn) + 1,
            Y = Pos.AnchorEnd(3),
        };

        Button assistBtn = new()
        {
            Text = loc.GetString("tui.conflict.btn.agent_merge"),
        };
        Button closeBtn = new()
        {
            Text = loc.GetString("tui.dialog.ok"),
        };

        void RefreshAgentLabel()
        {
            AgentKind? ov = agentChoices[agentIdx];
            string label = ov is null ? loc.Format("tui.agent.selector_default", defaultAgent) : ov.Value.ToString();
            agentSelectorBtn.Text = loc.Format("tui.agent.selector_label", label);
        }

        void RefreshFiles()
        {
            header.Text = loc.Format("tui.conflict.header", selected.Project.RelPath, files.Count);
            ObservableCollection<string> rows = [];
            string yes = loc.GetString("common.state.yes");
            string no = loc.GetString("common.state.no");
            foreach (ContextConflictFile file in files)
            {
                string b = file.BaseContent is not null ? yes : no;
                string o = file.OursContent is not null ? yes : no;
                string t = file.TheirsContent is not null ? yes : no;
                rows.Add($"  {file.RelativePath}  (base:{b} | ours:{o} | theirs:{t})");
            }

            if (rows.Count == 0)
            {
                rows.Add("  " + loc.GetString("tui.conflict.all_resolved"));
            }

            fileList.SetSource(rows);
            fileList.SelectedItem = 0;

            bool hasFiles = files.Count > 0;
            oursBtn.Enabled = hasFiles;
            theirsBtn.Enabled = hasFiles;
            assistBtn.Enabled = hasFiles;
        }

        void ResolveSelected(ConflictResolutionStrategy strategy)
        {
            int idx = fileList.SelectedItem ?? -1;
            if (idx < 0 || idx >= files.Count)
            {
                return;
            }

            ContextConflictFile target = files[idx];
            SyncOperationResult result = engine.ResolveConflictFileAsync(
                selected.Project.Id,
                target.RelativePath,
                strategy).GetAwaiter().GetResult();
            resolvedAny = true;

            if (result.Outcome == SyncOutcome.Merged)
            {
                files.Clear();
                RefreshFiles();
                _ = MessageBox.Query(app, loc.GetString("tui.dialog.conflict.title"), result.Message, loc.GetString("tui.dialog.ok"));
                app.RequestStop(dialog);
                return;
            }

            files = [.. result.ConflictFiles];
            RefreshFiles();
        }

        oursBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ResolveSelected(ConflictResolutionStrategy.UseOurs);
        };
        theirsBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ResolveSelected(ConflictResolutionStrategy.UseTheirs);
        };
        agentSelectorBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            agentIdx = (agentIdx + 1) % agentChoices.Length;
            RefreshAgentLabel();
        };
        assistBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            launchAgent = true;
            app.RequestStop(dialog);
        };
        closeBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(header, fileList, oursBtn, theirsBtn, agentSelectorBtn);
        dialog.AddButton(assistBtn);
        dialog.AddButton(closeBtn);
        RefreshAgentLabel();
        RefreshFiles();
        fileList.SetFocus();
        app.Run(dialog);

        return (launchAgent, agentChoices[agentIdx], resolvedAny);
    }

    private static string FormatDisposition(ImportSecretDisposition disposition, ILocalizationService loc) => disposition switch
    {
        ImportSecretDisposition.ConvertToSealedSecret => loc.GetString("tui.import.disp.seal"),
        ImportSecretDisposition.AllowWithExemption => loc.GetString("tui.import.disp.exempt"),
        ImportSecretDisposition.MarkLocalOnlySkip => loc.GetString("tui.import.disp.local_skip"),
        _ => loc.GetString("tui.import.disp.skip"),
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        if (bytes < 1024L * 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.1} KiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.2} MiB");
    }

    private sealed class NonClosingModalDialog : Dialog
    {
        protected override bool OnAccepting(CommandEventArgs args)
        {
            args.Handled = true;
            return true;
        }
    }
}
