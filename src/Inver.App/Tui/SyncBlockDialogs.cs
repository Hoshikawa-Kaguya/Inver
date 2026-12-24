using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Inver.Agents;
using Inver.App.Cli;
using Inver.Core.Configuration;
using Inver.Core.Discovery;
using Inver.Core.Domain;
using Inver.Core.Import;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Paths;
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
    /// 按文件相对路径将多条防泄漏命中归组并按行号升序排列，供审阅窗口左侧文件栏与右侧命中明细栏联动展示。
    /// </summary>
    /// <param name="findings">待展示的未豁免命中列表。</param>
    /// <returns>按路径排序的文件分组集合。</returns>
    internal static List<LeakFindingFileGroup> GroupFindingsByFile(IReadOnlyList<SecretLeakFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);

        Dictionary<string, List<SecretLeakFinding>> byPath = new(StringComparer.OrdinalIgnoreCase);
        foreach (SecretLeakFinding finding in findings)
        {
            string key = finding.RelativePath.Replace('\\', '/');
            if (!byPath.TryGetValue(key, out List<SecretLeakFinding>? bucket))
            {
                bucket = [];
                byPath[key] = bucket;
            }

            bucket.Add(finding);
        }

        List<LeakFindingFileGroup> groups = new(byPath.Count);
        foreach (KeyValuePair<string, List<SecretLeakFinding>> pair in byPath.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            List<SecretLeakFinding> orderedHits =
            [
                .. pair.Value
                    .OrderBy(f => f.LineNumber)
                    .ThenBy(f => f.RuleName, StringComparer.Ordinal),
            ];
            groups.Add(new LeakFindingFileGroup
            {
                RelativePath = pair.Key,
                Findings = orderedHits,
            });
        }

        return groups;
    }

    /// <summary>
    /// 为「整文件放行」构造待写入的豁免条目集合：始终包含整文件豁免，
    /// 并在开发者经高危二次确认同意时，附加该文件当前已知加密凭据命中的精确 SHA-256 指纹豁免。
    /// </summary>
    /// <param name="group">目标文件命中分组。</param>
    /// <param name="deviceName">当前批准设备名称。</param>
    /// <param name="includeKnownSecrets">是否连同当前文件已检出的已知凭据精确指纹一并放行。</param>
    /// <returns>待持久化至 <c>manifest.json</c> 的豁免条目列表。</returns>
    internal static List<LeakExemptionEntry> BuildWholeFileExemptions(
        LeakFindingFileGroup group,
        string deviceName,
        bool includeKnownSecrets)
    {
        ArgumentNullException.ThrowIfNull(group);

        List<LeakExemptionEntry> entries =
        [
            LeakExemptionMatcher.CreateWholeFileExemption(group.RelativePath, deviceName),
        ];

        if (!includeKnownSecrets)
        {
            return entries;
        }

        HashSet<string> seenKnownFingerprints = new(StringComparer.OrdinalIgnoreCase);
        foreach (SecretLeakFinding finding in group.Findings)
        {
            if (!finding.IsKnownProjectSecret)
            {
                continue;
            }

            string dedupeKey = $"{finding.RuleName}|{finding.MatchSha256}";
            if (seenKnownFingerprints.Add(dedupeKey))
            {
                entries.Add(LeakExemptionMatcher.CreateFindingExemption(finding, deviceName));
            }
        }

        return entries;
    }

    /// <summary>
    /// 按文件分组展示防泄漏拦截的全部具体命中文件与行号明细，支持开发者逐条或整文件放行（含已知凭据高危二次确认）或移入本机保留（绝不上云）。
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
        List<LeakFindingFileGroup> fileGroups = [];
        bool retryPush = false;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.Format("tui.leak.dialog_title", project.RelPath),
            Width = Dim.Percent(94),
            Height = Dim.Percent(86),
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
        };

        FrameView filesFrame = new()
        {
            Title = loc.Format("tui.leak.pane.files", 0),
            X = 0,
            Y = 3,
            Width = Dim.Percent(44),
            Height = Dim.Fill(8),
        };

        ListView fileList = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        filesFrame.Add(fileList);

        FrameView hitsFrame = new()
        {
            Title = loc.Format("tui.leak.pane.hits", 0),
            X = Pos.Right(filesFrame),
            Y = 3,
            Width = Dim.Fill(),
            Height = Dim.Fill(8),
        };

        ListView hitList = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };
        hitsFrame.Add(hitList);

#pragma warning disable CS0618
        TextView detailView = new()
#pragma warning restore CS0618
        {
            X = 0,
            Y = Pos.AnchorEnd(7),
            Width = Dim.Fill(),
            Height = 4,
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
        Button markNonSecretBtn = new()
        {
            X = Pos.Right(localSkipBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.leak.btn.mark_non_secret"),
            Enabled = false,
        };

        Button retryBtn = new()
        {
            Text = loc.GetString("tui.leak.btn.retry_push"),
        };
        Button closeBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        LeakFindingFileGroup? GetSelectedGroup()
        {
            int fileIdx = fileList.SelectedItem ?? -1;
            return fileIdx >= 0 && fileIdx < fileGroups.Count ? fileGroups[fileIdx] : null;
        }

        SecretLeakFinding? GetSelectedFinding()
        {
            LeakFindingFileGroup? group = GetSelectedGroup();
            if (group is null)
            {
                return null;
            }

            int hitIdx = hitList.SelectedItem ?? -1;
            return hitIdx >= 0 && hitIdx < group.Findings.Count ? group.Findings[hitIdx] : null;
        }

        void UpdateDetail()
        {
            LeakFindingFileGroup? group = GetSelectedGroup();
            SecretLeakFinding? f = GetSelectedFinding();
            if (group is null || f is null)
            {
                detailView.Text = loc.GetString("tui.leak.detail_empty");
                markNonSecretBtn.Enabled = false;
                return;
            }

            markNonSecretBtn.Enabled = f.IsKnownProjectSecret;

            List<int> sameLines =
            [
                .. group.Findings
                    .Where(item => string.Equals(item.RuleName, f.RuleName, StringComparison.Ordinal)
                        && string.Equals(item.MatchSha256, f.MatchSha256, StringComparison.OrdinalIgnoreCase))
                    .Select(item => item.LineNumber),
            ];
            string lineSummary = sameLines.Count > 1
                ? "\n" + loc.Format(
                    "tui.leak.same_fingerprint_lines",
                    sameLines.Count,
                    string.Join(", ", sameLines.Select(n => string.Create(CultureInfo.InvariantCulture, $"L{n}"))))
                : string.Empty;

            string sourceSuffix = f.IsKnownProjectSecret && !string.IsNullOrWhiteSpace(f.SourceSecretName)
                ? " | " + loc.Format("tui.leak.source_secret_tag", f.SourceSecretName)
                : string.Empty;

            string extra = f.IsKnownProjectSecret
                ? loc.GetString("tui.leak.known_secret_warning")
                : loc.GetString("tui.leak.finding_hint");
            detailView.Text = $"{f.RelativePath}:{f.LineNumber} | {f.RuleName}{sourceSuffix} | {f.MaskedPreview}{lineSummary}\n{extra}";
        }

        void RefreshHitList(int preferredHitIndex = 0)
        {
            LeakFindingFileGroup? group = GetSelectedGroup();
            ObservableCollection<string> hitRows = [];
            if (group is null)
            {
                hitsFrame.Title = loc.Format("tui.leak.pane.hits", 0);
                hitRows.Add("  " + loc.GetString("leak.cli.none"));
                hitList.SetSource(hitRows);
                hitList.SelectedItem = 0;
                UpdateDetail();
                return;
            }

            hitsFrame.Title = loc.Format("tui.leak.pane.hits", group.Findings.Count);
            foreach (SecretLeakFinding f in group.Findings)
            {
                string riskPrefix = f.IsKnownProjectSecret ? loc.GetString("tui.leak.high_risk_tag") + " " : string.Empty;
                string ruleOrSource = f.IsKnownProjectSecret && !string.IsNullOrWhiteSpace(f.SourceSecretName)
                    ? $"{f.RuleName} ({f.SourceSecretName})"
                    : f.RuleName;
                hitRows.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  L{f.LineNumber,-4} {riskPrefix}[{ruleOrSource}] -> {f.MaskedPreview}"));
            }

            hitList.SetSource(hitRows);
            hitList.SelectedItem = Math.Clamp(preferredHitIndex, 0, Math.Max(0, hitRows.Count - 1));
            UpdateDetail();
        }

        void RefreshGroups(string? preferredPath = null)
        {
            fileGroups = GroupFindingsByFile(remaining);
            headerView.Text = fileGroups.Count > 0
                ? loc.Format("tui.leak.dialog_header", fileGroups.Count, remaining.Count)
                : loc.GetString("tui.leak.dialog_all_handled");
            filesFrame.Title = loc.Format("tui.leak.pane.files", fileGroups.Count);

            ObservableCollection<string> fileRows = [];
            int selectedFileIdx = 0;
            for (int index = 0; index < fileGroups.Count; index++)
            {
                LeakFindingFileGroup group = fileGroups[index];
                string riskPrefix = group.HasKnownProjectSecret ? loc.GetString("tui.leak.high_risk_tag") + " " : string.Empty;
                string countTag = loc.Format("tui.leak.file_hit_count", group.Findings.Count);
                fileRows.Add($"  {riskPrefix}{group.RelativePath} ({countTag})");
                if (preferredPath is not null
                    && string.Equals(group.RelativePath, preferredPath, StringComparison.OrdinalIgnoreCase))
                {
                    selectedFileIdx = index;
                }
            }

            if (fileRows.Count == 0)
            {
                fileRows.Add("  " + loc.GetString("leak.cli.none"));
            }

            fileList.SetSource(fileRows);
            fileList.SelectedItem = Math.Clamp(selectedFileIdx, 0, Math.Max(0, fileRows.Count - 1));

            bool hasItems = fileGroups.Count > 0;
            allowFindingBtn.Enabled = hasItems;
            allowFileBtn.Enabled = hasItems;
            localSkipBtn.Enabled = hasItems;
            RefreshHitList(0);

            if (!hasItems)
            {
                retryBtn.SetFocus();
            }
        }

        fileList.ValueChanged += (_, _) => RefreshHitList(0);
        hitList.ValueChanged += (_, _) => UpdateDetail();

        allowFindingBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            SecretLeakFinding? f = GetSelectedFinding();
            if (f is null)
            {
                return;
            }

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
            _ = TuiAsyncBridge.RunOffUiContext(() => engine.ApproveLeakExemptionsAsync(project.Id, [exemption]));
            remaining.RemoveAll(item => LeakExemptionMatcher.IsExempted(item, [exemption]));
            RefreshGroups(f.RelativePath);
        };

        allowFileBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            LeakFindingFileGroup? group = GetSelectedGroup();
            if (group is null)
            {
                return;
            }

            int knownSecretCount = group.KnownProjectSecretCount;
            bool includeKnownSecrets = false;
            if (knownSecretCount > 0)
            {
                int? highRiskConfirm = MessageBox.ErrorQuery(
                    app,
                    loc.GetString("tui.leak.high_risk_title"),
                    loc.Format("tui.leak.allow_file_known_secret_confirm", group.RelativePath, knownSecretCount),
                    loc.GetString("tui.dialog.cancel"),
                    loc.GetString("tui.leak.high_risk_proceed"));
                if (highRiskConfirm != 1)
                {
                    return;
                }

                includeKnownSecrets = true;
            }
            else
            {
                int? confirm = MessageBox.Query(
                    app,
                    loc.GetString("tui.leak.btn.allow_file"),
                    loc.Format("tui.leak.allow_file_confirm", group.RelativePath),
                    loc.GetString("tui.dialog.cancel"),
                    loc.GetString("tui.leak.btn.allow_file"));
                if (confirm != 1)
                {
                    return;
                }
            }

            List<LeakExemptionEntry> exemptions = BuildWholeFileExemptions(group, config.DeviceName, includeKnownSecrets);
            _ = TuiAsyncBridge.RunOffUiContext(() => engine.ApproveLeakExemptionsAsync(project.Id, exemptions));
            remaining.RemoveAll(item => LeakExemptionMatcher.IsExempted(item, exemptions));
            RefreshGroups();
        };

        localSkipBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            LeakFindingFileGroup? group = GetSelectedGroup();
            if (group is null)
            {
                return;
            }

            int? confirm = MessageBox.Query(
                app,
                loc.GetString("tui.leak.btn.local_skip"),
                loc.Format("tui.leak.local_skip_confirm", group.RelativePath),
                loc.GetString("tui.dialog.cancel"),
                loc.GetString("tui.leak.btn.local_skip"));
            if (confirm != 1)
            {
                return;
            }

            LocalOnlySkipEntry quarantined = TuiAsyncBridge.RunOffUiContext(() =>
                engine.QuarantineFileAsLocalOnlySkipAsync(project.Id, group.RelativePath));
            remaining.RemoveAll(item => string.Equals(
                item.RelativePath.Replace('\\', '/'),
                group.RelativePath,
                StringComparison.OrdinalIgnoreCase));
            _ = MessageBox.Query(
                app,
                loc.GetString("tui.leak.btn.local_skip"),
                loc.Format("tui.leak.local_skip_moved", group.RelativePath, quarantined.LocalFilePath),
                loc.GetString("tui.dialog.ok"));
            RefreshGroups();
        };

        markNonSecretBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            SecretLeakFinding? f = GetSelectedFinding();
            if (f is null || !f.IsKnownProjectSecret)
            {
                return;
            }

            string sourceDisplay = string.IsNullOrWhiteSpace(f.SourceSecretName) ? "*" : f.SourceSecretName;
            int? confirm = MessageBox.Query(
                app,
                loc.GetString("tui.leak.mark_non_secret_title"),
                loc.Format("tui.leak.mark_non_secret_confirm", f.MaskedPreview, sourceDisplay),
                loc.GetString("tui.dialog.cancel"),
                loc.GetString("tui.leak.mark_non_secret_proceed"));
            if (confirm != 1)
            {
                return;
            }

            LeakExemptionEntry valueExemption = LeakExemptionMatcher.CreateKnownSecretValueExemption(
                sourceDisplay,
                f.MatchSha256,
                f.MaskedPreview,
                config.DeviceName);
            _ = TuiAsyncBridge.RunOffUiContext(() => engine.ApproveLeakExemptionsAsync(project.Id, [valueExemption]));
            remaining.RemoveAll(item => LeakExemptionMatcher.IsExempted(item, [valueExemption]));
            RefreshGroups(f.RelativePath);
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

        dialog.Add(headerView, filesFrame, hitsFrame, detailView, allowFindingBtn, allowFileBtn, localSkipBtn, markNonSecretBtn);
        dialog.AddButton(retryBtn);
        dialog.AddButton(closeBtn);
        RefreshGroups();
        fileList.SetFocus();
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
        int outdatedInstalledCount = statuses.Count(s => s.RulesInstalled && !s.RulesUpToDate);
        int brokenMcpCount = statuses.Count(s => s.HasBrokenMcpCommand);
        bool hasActionableIssue = outdatedInstalledCount > 0 || brokenMcpCount > 0;
        int rowY = 0;

        if (hasActionableIssue)
        {
            string noticeText = (outdatedInstalledCount > 0, brokenMcpCount > 0) switch
            {
                (true, true) => loc.Format("tui.rules.attention_banner", outdatedInstalledCount, brokenMcpCount),
                (false, true) => loc.Format("tui.rules.broken_mcp_banner", brokenMcpCount),
                _ => loc.Format("tui.rules.outdated_banner", outdatedInstalledCount),
            };
            Label noticeLabel = new()
            {
                X = 1,
                Y = rowY,
                Width = Dim.Fill(1),
                Height = 1,
                Text = noticeText,
            };
            dialog.Add(noticeLabel);
            rowY += 2;
        }

        StringBuilder pathSummary = new();

        foreach (AgentBindingStatus st in statuses)
        {
            string langLabel = st.RulesLanguageCode ?? "legacy";
            bool isOutdatedInstalled = st.RulesInstalled && !st.RulesUpToDate;
            bool needsAttention = isOutdatedInstalled || st.HasBrokenMcpCommand;
            string ruleText = st.RulesInstalled
                ? (st.RulesUpToDate
                    ? loc.Format("rules.state.installed", st.RulesVersion, langLabel)
                    : loc.Format("tui.rules.state.outdated_detail", st.RulesVersion, RuleBlockPatcher.CURRENT_RULE_VERSION, langLabel))
                : loc.GetString("rules.state.none");
            string mcpText = RulesCommands.FormatMcpStatusLabel(st, loc);

            if (st.Target.Kind is AgentKind kind)
            {
                // 存在待升级规则或失效 MCP 路径时，仅默认预勾选需修复项，避免误挂载用户未使用的其他 Agent。
                bool defaultChecked = hasActionableIssue ? needsAttention : true;
                CheckBox cb = new()
                {
                    X = 1,
                    Y = rowY,
                    Text = $"{st.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}",
                    AllowCheckStateNone = false,
                    Value = defaultChecked ? CheckState.Checked : CheckState.UnChecked,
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

            if (st.McpRegistered)
            {
                string cmdDisplay = RulesCommands.FormatMcpCommandDisplay(st, loc);
                string cmdLine = st.HasBrokenMcpCommand
                    ? loc.Format("tui.rules.mcp_cmd_broken", cmdDisplay)
                    : cmdDisplay;
                pathSummary.AppendLine(CultureInfo.InvariantCulture, $"  Cmd   : {cmdLine}");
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
    /// 展示扫描发现的未纳管 Git 仓库勾选清单（默认全不选，0 项勾选时禁用纳管按钮），支持全选/全不选/逐项切换后精准纳管选定仓库。
    /// </summary>
    /// <param name="app">Terminal.Gui 应用实例。</param>
    /// <param name="discovered">扫描发现的未纳管 Git 仓库清单。</param>
    /// <param name="loc">多语言服务。</param>
    /// <param name="metaSyncFallbackWarning">是否因无法连接基准远端而降级按本机缓存工程注册表过滤。</param>
    /// <returns>用户确认勾选的待纳管仓库清单；取消时返回空列表。</returns>
    public static List<DiscoveredRepo> ShowScanEnrollDialog(
        IApplication app,
        IReadOnlyList<DiscoveredRepo> discovered,
        ILocalizationService loc,
        bool metaSyncFallbackWarning = false)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(discovered);
        ArgumentNullException.ThrowIfNull(loc);

        // 扫描场景通常只需挑选其中少数工程纳管，因此默认全不选。
        bool[] selectedFlags = new bool[discovered.Count];
        bool confirmed = false;

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.scan.title"),
            Width = Dim.Percent(84),
            Height = Dim.Percent(76),
        };

        int CountSelected()
        {
            int count = 0;
            for (int i = 0; i < selectedFlags.Length; i++)
            {
                if (selectedFlags[i])
                {
                    count++;
                }
            }

            return count;
        }

        Label header = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Text = loc.Format("tui.scan.select_header", discovered.Count, 0),
        };

        Label? warningLabel = metaSyncFallbackWarning
            ? new Label
            {
                X = 0,
                Y = 1,
                Width = Dim.Fill(),
                Text = loc.GetString("tui.scan.meta_sync_fallback"),
            }
            : null;

        ListView repoList = new()
        {
            X = 0,
            Y = metaSyncFallbackWarning ? 3 : 2,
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
            Enabled = false,
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void RefreshRows(int keepIdx)
        {
            int selectedCount = CountSelected();
            header.Text = loc.Format("tui.scan.select_header", discovered.Count, selectedCount);
            enrollBtn.Enabled = selectedCount > 0;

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
            if (CountSelected() == 0)
            {
                return;
            }

            confirmed = true;
            app.RequestStop(dialog);
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        if (warningLabel is not null)
        {
            dialog.Add(header, warningLabel, repoList, selectAllBtn, selectNoneBtn, toggleBtn);
        }
        else
        {
            dialog.Add(header, repoList, selectAllBtn, selectNoneBtn, toggleBtn);
        }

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
            SyncOperationResult result = TuiAsyncBridge.RunOffUiContext(() => engine.ResolveConflictFileAsync(
                selected.Project.Id,
                target.RelativePath,
                strategy));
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

    /// <summary>
    /// 展示一键批量同步全部已初始化受管工程的动作选择弹窗（支持点击或直按 S / P / U）。
    /// </summary>
    /// <param name="app">当前 Terminal.Gui 应用实例。</param>
    /// <param name="statuses">全部受管工程状态快照。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>选中的批量模式（<c>"sync"</c> / <c>"pull"</c> / <c>"push"</c>），取消返回 <c>null</c>。</returns>
    public static string? ShowBatchSyncPickerDialog(
        IApplication app,
        IReadOnlyList<FourWayStatus> statuses,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(loc);

        int total = statuses.Count;
        int eligible = 0;
        int needPull = 0;
        int needPush = 0;
        int aligned = 0;
        foreach (FourWayStatus status in statuses)
        {
            if (!status.Project.Initialized && status.Health != SyncHealth.PendingRelocation)
            {
                continue;
            }

            eligible++;
            switch (status.Health)
            {
                case SyncHealth.NeedPull:
                case SyncHealth.PendingRelocation:
                    needPull++;
                    break;
                case SyncHealth.NeedPush:
                    needPush++;
                    break;
                case SyncHealth.Aligned:
                    aligned++;
                    break;
            }
        }

        int uninitialized = total - eligible;
        int attention = Math.Max(0, eligible - needPull - needPush - aligned);

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.batch.title"),
            Width = 80,
            Height = 13,
        };

#pragma warning disable CS0618
        TextView overviewView = new()
#pragma warning restore CS0618
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(3),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
            Text = loc.Format("tui.batch.overview", eligible, total, uninitialized, needPull, needPush, aligned, attention),
        };

        string? selectedMode = null;

        void Choose(string? mode)
        {
            selectedMode = mode;
            app.RequestStop(dialog);
        }

        Button syncBtn = new()
        {
            Text = loc.GetString("tui.batch.btn.sync"),
            IsDefault = true,
        };
        Button pullBtn = new()
        {
            Text = loc.GetString("tui.batch.btn.pull"),
        };
        Button pushBtn = new()
        {
            Text = loc.GetString("tui.batch.btn.push"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        syncBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Choose("sync");
        };
        pullBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Choose("pull");
        };
        pushBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Choose("push");
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Choose(null);
        };

        dialog.KeyDown += (_, key) =>
        {
            if (key.Handled || key.IsCtrl || key.IsAlt)
            {
                return;
            }

            KeyCode baseCode = key.KeyCode & ~(KeyCode.ShiftMask | KeyCode.CtrlMask | KeyCode.AltMask);
            switch (baseCode)
            {
                case KeyCode.S:
                    key.Handled = true;
                    Choose("sync");
                    break;
                case KeyCode.P:
                    key.Handled = true;
                    Choose("pull");
                    break;
                case KeyCode.U:
                    key.Handled = true;
                    Choose("push");
                    break;
            }
        };

        dialog.Add(overviewView);
        dialog.AddButton(syncBtn);
        dialog.AddButton(pullBtn);
        dialog.AddButton(pushBtn);
        dialog.AddButton(cancelBtn);
        syncBtn.SetFocus();
        app.Run(dialog);
        return selectedMode;
    }

    /// <summary>
    /// 展示批量 Sync / Pull / Push 的结构化汇总报告（含阻断/冲突/失败工程清单与后续处理提示）。
    /// </summary>
    /// <param name="app">当前 Terminal.Gui 应用实例。</param>
    /// <param name="summary">批量执行结果汇总对象。</param>
    /// <param name="loc">多语言服务。</param>
    internal static void ShowBatchSyncSummaryDialog(
        IApplication app,
        BatchSyncRunSummary summary,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(loc);

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.Format("tui.batch.summary.title", summary.Mode.ToUpperInvariant()),
            Width = Dim.Percent(82),
            Height = summary.Issues.Count > 0 ? Dim.Percent(68) : 11,
        };

#pragma warning disable CS0618
        TextView reportView = new()
#pragma warning restore CS0618
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(3),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
            Text = summary.FormatReport(loc),
        };

        Button okBtn = new()
        {
            Text = loc.GetString("tui.dialog.ok"),
            IsDefault = true,
        };
        okBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(reportView);
        dialog.AddButton(okBtn);
        okBtn.SetFocus();
        app.Run(dialog);
    }

    /// <summary>
    /// 解析受管工程迁移输入框内容：支持完整目标相对路径，或以斜杠结尾表示目标父目录（自动保留原目录末段名称）。
    /// </summary>
    /// <param name="currentRelPath">受管工程当前相对路径。</param>
    /// <param name="rawInput">用户输入的目标路径文本。</param>
    /// <returns>规范化后的完整目标相对路径；格式无效时返回 <c>null</c>。</returns>
    internal static string? TryResolveRelocateTargetInput(string currentRelPath, string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return null;
        }

        string trimmed = rawInput.Trim();
        try
        {
            bool endsWithSeparator = trimmed.EndsWith('/') || trimmed.EndsWith('\\');
            if (endsWithSeparator)
            {
                string currentNormalized = RelativePathNormalizer.NormalizeRelativePath(currentRelPath);
                string leafName = currentNormalized.Split('/').Last();
                string parentPart = trimmed.TrimEnd('/', '\\');
                string combined = string.IsNullOrWhiteSpace(parentPart)
                    ? leafName
                    : $"{parentPart}/{leafName}";
                return RelativePathNormalizer.NormalizeRelativePath(combined);
            }

            return RelativePathNormalizer.NormalizeRelativePath(trimmed);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 展示移动受管工程的目标相对路径输入与实时预览弹窗。
    /// </summary>
    /// <param name="app">当前 Terminal.Gui 应用实例。</param>
    /// <param name="project">待移动的受管工程条目。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>用户确认后的规范化目标相对路径；取消返回 <c>null</c>。</returns>
    public static string? ShowRelocateProjectDialog(
        IApplication app,
        ManagedProjectEntry project,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(loc);

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.relocate.title"),
            Width = 82,
            Height = 12,
        };

        Label currentLabel = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Text = loc.Format("tui.relocate.current", project.RelPath),
        };

        Label inputPromptLabel = new()
        {
            X = 1,
            Y = 3,
            Width = Dim.Fill(1),
            Text = loc.GetString("tui.relocate.label"),
        };

        TextField targetField = new()
        {
            X = 1,
            Y = 4,
            Width = Dim.Fill(1),
            Text = project.RelPath,
        };

        Label previewLabel = new()
        {
            X = 1,
            Y = 6,
            Width = Dim.Fill(1),
            Text = loc.Format("tui.relocate.preview", project.RelPath),
        };

        string? confirmedTarget = null;

        Button moveBtn = new()
        {
            Text = loc.GetString("tui.relocate.btn.move"),
            IsDefault = true,
            Enabled = false,
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void RefreshPreview()
        {
            string? resolved = TryResolveRelocateTargetInput(project.RelPath, targetField.Text ?? string.Empty);
            if (resolved is null)
            {
                previewLabel.Text = loc.GetString("tui.relocate.preview_invalid");
                moveBtn.Enabled = false;
                return;
            }

            previewLabel.Text = loc.Format("tui.relocate.preview", resolved);
            moveBtn.Enabled = !RelativePathNormalizer.AreEquivalent(project.RelPath, resolved);
        }

        targetField.TextChanged += (_, _) => RefreshPreview();

        moveBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            string? resolved = TryResolveRelocateTargetInput(project.RelPath, targetField.Text ?? string.Empty);
            if (resolved is null || RelativePathNormalizer.AreEquivalent(project.RelPath, resolved))
            {
                return;
            }

            confirmedTarget = resolved;
            app.RequestStop(dialog);
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            confirmedTarget = null;
            app.RequestStop(dialog);
        };

        dialog.Add(currentLabel, inputPromptLabel, targetField, previewLabel);
        dialog.AddButton(moveBtn);
        dialog.AddButton(cancelBtn);
        RefreshPreview();
        targetField.SetFocus();
        app.Run(dialog);

        return confirmedTarget;
    }

    /// <summary>
    /// 展示工程迁移中止回滚时遇到原位置同名新文件的冲突处理弹窗（覆盖 / 跳过 / 全部覆盖 / 全部跳过）。
    /// </summary>
    /// <param name="app">当前 Terminal.Gui 应用实例。</param>
    /// <param name="context">冲突文件上下文。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>用户选择的回滚冲突处理决策。</returns>
    public static RollbackConflictDecision ShowRollbackConflictDialog(
        IApplication app,
        RollbackConflictContext context,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(loc);

        using NonClosingModalDialog dialog = new()
        {
            Title = loc.GetString("tui.rollback.title"),
            Width = 82,
            Height = 14,
        };

#pragma warning disable CS0618
        TextView bodyView = new()
#pragma warning restore CS0618
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(3),
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
            Text = loc.Format(
                "tui.rollback.body",
                context.RelativePath,
                context.ExistingSourceSizeBytes,
                context.MovedFileSizeBytes),
        };

        RollbackConflictDecision chosen = RollbackConflictDecision.Skip;

        void Pick(RollbackConflictDecision decision)
        {
            chosen = decision;
            app.RequestStop(dialog);
        }

        Button skipBtn = new()
        {
            Text = loc.GetString("tui.rollback.btn.skip"),
            IsDefault = true,
        };
        Button overwriteBtn = new()
        {
            Text = loc.GetString("tui.rollback.btn.overwrite"),
        };
        Button overwriteAllBtn = new()
        {
            Text = loc.GetString("tui.rollback.btn.overwrite_all"),
        };
        Button skipAllBtn = new()
        {
            Text = loc.GetString("tui.rollback.btn.skip_all"),
        };

        skipBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Pick(RollbackConflictDecision.Skip);
        };
        overwriteBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Pick(RollbackConflictDecision.Overwrite);
        };
        overwriteAllBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Pick(RollbackConflictDecision.OverwriteAll);
        };
        skipAllBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Pick(RollbackConflictDecision.SkipAll);
        };

        dialog.Add(bodyView);
        dialog.AddButton(skipBtn);
        dialog.AddButton(overwriteBtn);
        dialog.AddButton(overwriteAllBtn);
        dialog.AddButton(skipAllBtn);
        skipBtn.SetFocus();
        app.Run(dialog);

        return chosen;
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

/// <summary>
/// 单个被拦截文件及其按行号排序的全部敏感命中分组模型，供防泄漏审阅窗口左右联动视图复用。
/// </summary>
internal sealed class LeakFindingFileGroup
{
    /// <summary>
    /// 规范化后的工程上下文相对路径。
    /// </summary>
    public required string RelativePath { get; init; }

    /// <summary>
    /// 该文件内按行号升序排列的全部未豁免命中记录。
    /// </summary>
    public required List<SecretLeakFinding> Findings { get; init; }

    /// <summary>
    /// 该文件内精确命中本工程已知加密凭据的条数。
    /// </summary>
    public int KnownProjectSecretCount => Findings.Count(f => f.IsKnownProjectSecret);

    /// <summary>
    /// 指示该文件是否包含至少一条本工程已知加密凭据命中。
    /// </summary>
    public bool HasKnownProjectSecret => KnownProjectSecretCount > 0;
}

/// <summary>
/// 批量 Sync / Pull / Push 中的单个阻断、冲突或异常工程条目。
/// </summary>
internal sealed class BatchSyncIssueItem
{
    public required string ProjectId { get; init; }

    public required string RelPath { get; init; }

    public required string OutcomeLabel { get; init; }

    public required string Detail { get; init; }
}

/// <summary>
/// 一键批量 Sync / Pull / Push 执行统计与纯文本报告生成器。
/// </summary>
internal sealed class BatchSyncRunSummary
{
    public required string Mode { get; init; }

    public int TotalTargets { get; init; }

    public int SkippedUninitialized { get; init; }

    public int SkippedMissingLocal { get; private set; }

    public int UpdatedCount { get; private set; }

    public int UpToDateCount { get; private set; }

    public List<BatchSyncIssueItem> Issues { get; } = [];

    public string? FirstIssueProjectId => Issues.Count > 0 ? Issues[0].ProjectId : null;

    public void RecordResult(FourWayStatus status, SyncOperationResult result)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Outcome == SyncOutcome.Skipped)
        {
            SkippedMissingLocal++;
            return;
        }

        if (result.Outcome == SyncOutcome.UpToDate)
        {
            UpToDateCount++;
            return;
        }

        if (result.IsSuccess)
        {
            UpdatedCount++;
            return;
        }

        string detail = string.IsNullOrWhiteSpace(result.NextStepHint)
            ? result.Message
            : $"{result.Message} ({result.NextStepHint})";
        Issues.Add(new BatchSyncIssueItem
        {
            ProjectId = status.Project.Id,
            RelPath = status.Project.RelPath,
            OutcomeLabel = result.Outcome.ToString(),
            Detail = detail,
        });
    }

    public void RecordError(FourWayStatus status, string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(status);
        Issues.Add(new BatchSyncIssueItem
        {
            ProjectId = status.Project.Id,
            RelPath = status.Project.RelPath,
            OutcomeLabel = "Error",
            Detail = errorMessage,
        });
    }

    public string FormatReport(ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        StringBuilder sb = new();
        sb.AppendLine(loc.Format(
            "tui.batch.summary.counts",
            Mode.ToUpperInvariant(),
            TotalTargets,
            UpdatedCount,
            UpToDateCount,
            Issues.Count,
            SkippedUninitialized));
        if (SkippedMissingLocal > 0)
        {
            sb.AppendLine(loc.Format("tui.batch.skipped_missing_line", SkippedMissingLocal));
        }

        sb.AppendLine();

        if (Issues.Count == 0)
        {
            sb.AppendLine(loc.GetString("tui.batch.summary.all_ok"));
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine(loc.Format("tui.batch.summary.issues_header", Issues.Count));
        foreach (BatchSyncIssueItem issue in Issues)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - [{issue.OutcomeLabel}] {issue.RelPath}: {issue.Detail}");
        }

        sb.AppendLine();
        sb.AppendLine(loc.GetString("tui.batch.summary.issues_hint"));
        return sb.ToString().TrimEnd();
    }
}
