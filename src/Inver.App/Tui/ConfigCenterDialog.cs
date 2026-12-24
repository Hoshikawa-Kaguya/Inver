using System.Collections.ObjectModel;
using System.Globalization;
using Inver.Core.Configuration;
using Inver.Core.Localization;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// 独立本机配置中心弹窗结果，供主窗口判断是否需要实时刷新主题、语言与界面文本。
/// </summary>
public sealed class ConfigCenterResult
{
    /// <summary>
    /// 指示用户是否确认保存了修改。
    /// </summary>
    public bool Saved { get; init; }

    /// <summary>
    /// 指示 TUI 主题是否发生变化。
    /// </summary>
    public bool ThemeChanged { get; init; }

    /// <summary>
    /// 指示界面语言是否发生变化。
    /// </summary>
    public bool LanguageChanged { get; init; }

    /// <summary>
    /// 指示终端驱动偏好是否发生变化（下次重启 TUI 生效）。
    /// </summary>
    public bool DriverChanged { get; init; }

    /// <summary>
    /// 指示用户请求关闭配置中心并立即打开「版本与更新」弹窗。
    /// </summary>
    public bool OpenUpdateDialogRequested { get; init; }
}

/// <summary>
/// TUI 独立 <c>Config</c> 配置中心（与 CLI <c>inver config</c> 共用 <see cref="LocalConfigSettingCatalog"/>），
/// 集中管理同步与权限授权策略、运行与界面偏好以及体积/体检阈值。
/// </summary>
public static class ConfigCenterDialog
{
    /// <summary>
    /// 打开模态配置中心并在保存时原子写回 <c>config.json</c>。
    /// </summary>
    /// <param name="app">Terminal.Gui 应用实例。</param>
    /// <param name="config">当前本机配置对象。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>配置保存结果。</returns>
    public static ConfigCenterResult ShowModal(
        IApplication app,
        LocalConfig config,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(loc);

        TuiThemeMode originalTheme = config.Tui.Theme;
        string originalLanguage = config.Language;
        TerminalDriverMode originalDriver = config.Tui.TerminalDriver;

        // 先在草稿字典中编辑，用户取消时绝不污染内存中的 LocalConfig。
        Dictionary<string, string> draftValues = new(StringComparer.OrdinalIgnoreCase);
        foreach (ConfigSettingDefinition item in LocalConfigSettingCatalog.All)
        {
            draftValues[item.Key] = item.Getter(config);
        }

        ConfigSection currentSection = ConfigSection.Sync;
        IReadOnlyList<ConfigSettingDefinition> currentItems = LocalConfigSettingCatalog.GetBySection(currentSection);
        bool saved = false;
        bool openUpdateRequested = false;

        using ConfigModalDialog dialog = new()
        {
            Title = loc.GetString("tui.config.title"),
            Width = Dim.Percent(88),
            Height = Dim.Percent(84),
        };

        Button syncTabBtn = new()
        {
            X = 0,
            Y = 0,
            Text = loc.GetString("config.section.sync"),
        };
        Button runtimeTabBtn = new()
        {
            X = Pos.Right(syncTabBtn) + 1,
            Y = 0,
            Text = loc.GetString("config.section.runtime"),
        };
        Button limitsTabBtn = new()
        {
            X = Pos.Right(runtimeTabBtn) + 1,
            Y = 0,
            Text = loc.GetString("config.section.limits"),
        };
        Button checkUpdateBtn = new()
        {
            X = Pos.AnchorEnd(),
            Y = 0,
            Text = loc.GetString("tui.config.btn.check_update"),
        };

        ListView settingsList = new()
        {
            X = 0,
            Y = 2,
            Width = Dim.Fill(),
            Height = Dim.Fill(8),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

#pragma warning disable CS0618
        // Terminal.Gui 2.6.0 内置只读自动换行说明区复用 TextView，避免引入额外编辑器包。
        TextView descView = new()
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

        Label editLabel = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
            Width = 14,
            Height = 1,
            Text = loc.GetString("tui.config.value_label"),
        };

        TextField editField = new()
        {
            X = Pos.Right(editLabel) + 1,
            Y = Pos.AnchorEnd(3),
            Width = Dim.Fill(34),
        };

        Button applyOrCycleBtn = new()
        {
            X = Pos.Right(editField) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.config.apply_item"),
        };

        Button resetItemBtn = new()
        {
            X = Pos.Right(applyOrCycleBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.config.reset_item"),
        };

        Button saveBtn = new()
        {
            Text = loc.GetString("tui.config.save"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        ConfigSettingDefinition? GetSelectedItem()
        {
            int idx = settingsList.SelectedItem ?? -1;
            return idx >= 0 && idx < currentItems.Count ? currentItems[idx] : null;
        }

        void RefreshList(int keepIndex)
        {
            ObservableCollection<string> rows = [];
            foreach (ConfigSettingDefinition item in currentItems)
            {
                string val = draftValues[item.Key];
                string label = loc.GetString(item.LabelKey);
                rows.Add($"  {label} ({item.Key}) : [{val}]");
            }

            settingsList.SetSource(rows);
            if (rows.Count > 0)
            {
                settingsList.SelectedItem = Math.Clamp(keepIndex, 0, rows.Count - 1);
            }
        }

        void RefreshSelectionEditor()
        {
            ConfigSettingDefinition? item = GetSelectedItem();
            if (item is null)
            {
                descView.Text = string.Empty;
                editField.Text = string.Empty;
                return;
            }

            IReadOnlyList<string>? choices = LocalConfigSettingCatalog.GetChoices(item, loc);
            string choicesLine = choices is not null
                ? loc.Format("tui.config.allowed_values", string.Join(" | ", choices), item.DefaultValue)
                : loc.Format("tui.config.default_value", item.DefaultValue);
            descView.Text = $"{loc.GetString(item.DescriptionKey)}\n{choicesLine}";
            editField.Text = draftValues[item.Key];
            applyOrCycleBtn.Text = choices is not null
                ? loc.GetString("tui.config.cycle_value")
                : loc.GetString("tui.config.apply_item");
        }

        void SwitchSection(ConfigSection section)
        {
            currentSection = section;
            currentItems = LocalConfigSettingCatalog.GetBySection(section);
            syncTabBtn.Text = FormatTabTitle(loc.GetString("config.section.sync"), section == ConfigSection.Sync);
            runtimeTabBtn.Text = FormatTabTitle(loc.GetString("config.section.runtime"), section == ConfigSection.Runtime);
            limitsTabBtn.Text = FormatTabTitle(loc.GetString("config.section.limits"), section == ConfigSection.Limits);
            RefreshList(0);
            RefreshSelectionEditor();
        }

        void ApplyOrCycleSelected()
        {
            ConfigSettingDefinition? item = GetSelectedItem();
            if (item is null)
            {
                return;
            }

            int idx = settingsList.SelectedItem ?? 0;
            IReadOnlyList<string>? choices = LocalConfigSettingCatalog.GetChoices(item, loc);
            if (choices is not null && choices.Count > 0)
            {
                string current = draftValues[item.Key];
                int curPos = -1;
                for (int i = 0; i < choices.Count; i++)
                {
                    if (string.Equals(choices[i], current, StringComparison.OrdinalIgnoreCase))
                    {
                        curPos = i;
                        break;
                    }
                }

                string nextValue = choices[(curPos + 1) % choices.Count];
                draftValues[item.Key] = nextValue;
                RefreshList(idx);
                RefreshSelectionEditor();
                return;
            }

            string candidate = (editField.Text ?? string.Empty).Trim();
            try
            {
                LocalConfig probe = CloneForValidation(config);
                string normalized = LocalConfigSettingCatalog.SetValue(probe, item.Key, candidate, loc);
                draftValues[item.Key] = normalized;
                RefreshList(idx);
                RefreshSelectionEditor();
            }
            catch (ArgumentException ex)
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.config.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        }

        syncTabBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            SwitchSection(ConfigSection.Sync);
        };
        runtimeTabBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            SwitchSection(ConfigSection.Runtime);
        };
        limitsTabBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            SwitchSection(ConfigSection.Limits);
        };
        checkUpdateBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            openUpdateRequested = true;
            app.RequestStop(dialog);
        };

        settingsList.ValueChanged += (_, _) => RefreshSelectionEditor();
        settingsList.KeyDown += (_, key) =>
        {
            if (key.KeyCode is KeyCode.Space or KeyCode.Enter)
            {
                ConfigSettingDefinition? item = GetSelectedItem();
                if (item is not null && LocalConfigSettingCatalog.GetChoices(item, loc) is not null)
                {
                    key.Handled = true;
                    ApplyOrCycleSelected();
                }
            }
        };

        editField.Accepting += (_, args) =>
        {
            args.Handled = true;
            ApplyOrCycleSelected();
        };

        applyOrCycleBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ApplyOrCycleSelected();
        };

        resetItemBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ConfigSettingDefinition? item = GetSelectedItem();
            if (item is null)
            {
                return;
            }

            int idx = settingsList.SelectedItem ?? 0;
            draftValues[item.Key] = item.DefaultValue;
            RefreshList(idx);
            RefreshSelectionEditor();
        };

        saveBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            // 若用户刚在输入框改过数值尚未点“应用”，在保存前自动纳入校验。
            ConfigSettingDefinition? focusedItem = GetSelectedItem();
            if (focusedItem is not null && LocalConfigSettingCatalog.GetChoices(focusedItem, loc) is null)
            {
                string rawInput = (editField.Text ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(rawInput))
                {
                    draftValues[focusedItem.Key] = rawInput;
                }
            }

            try
            {
                LocalConfig probe = CloneForValidation(config);
                foreach (KeyValuePair<string, string> pair in draftValues)
                {
                    _ = LocalConfigSettingCatalog.SetValue(probe, pair.Key, pair.Value, loc);
                }

                // 全部校验通过后再一次性写回原配置对象并持久化到磁盘。
                foreach (KeyValuePair<string, string> pair in draftValues)
                {
                    _ = LocalConfigSettingCatalog.SetValue(config, pair.Key, pair.Value, loc);
                }

                LocalConfigStore store = new();
                TuiAsyncBridge.RunOffUiContext(() => store.SaveAsync(config));
                saved = true;
                app.RequestStop(dialog);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException)
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.config.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };

        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(syncTabBtn, runtimeTabBtn, limitsTabBtn, checkUpdateBtn, settingsList, descView, editLabel, editField, applyOrCycleBtn, resetItemBtn);
        dialog.AddButton(saveBtn);
        dialog.AddButton(cancelBtn);

        SwitchSection(ConfigSection.Sync);
        settingsList.SetFocus();
        app.Run(dialog);

        return new ConfigCenterResult
        {
            Saved = saved,
            ThemeChanged = saved && config.Tui.Theme != originalTheme,
            LanguageChanged = saved && !string.Equals(config.Language, originalLanguage, StringComparison.OrdinalIgnoreCase),
            DriverChanged = saved && config.Tui.TerminalDriver != originalDriver,
            OpenUpdateDialogRequested = openUpdateRequested,
        };
    }

    private static string FormatTabTitle(string label, bool active) =>
        active ? string.Create(CultureInfo.InvariantCulture, $"* {label}") : label;

    private static LocalConfig CloneForValidation(LocalConfig source) => new()
    {
        SchemaVersion = source.SchemaVersion,
        Language = source.Language,
        DeviceId = source.DeviceId,
        DeviceName = source.DeviceName,
        DevRoot = source.DevRoot,
        VaultPath = source.VaultPath,
        VaultRemote = source.VaultRemote,
        Mode = source.Mode,
        DefaultAgent = source.DefaultAgent,
        AutoLaunchTui = source.AutoLaunchTui,
        ScanMaxDepth = source.ScanMaxDepth,
        EnabledProjects = [.. source.EnabledProjects],
        Limits = new InverLimits
        {
            MaxEvidenceFileBytes = source.Limits.MaxEvidenceFileBytes,
            MaxEvidenceTotalBytes = source.Limits.MaxEvidenceTotalBytes,
            MaxStateLines = source.Limits.MaxStateLines,
            LowRiskMaxLoc = source.Limits.LowRiskMaxLoc,
            LowRiskMaxFiles = source.Limits.LowRiskMaxFiles,
            HighRiskMinLoc = source.Limits.HighRiskMinLoc,
            HighRiskMinFiles = source.Limits.HighRiskMinFiles,
        },
        Sync = new SyncPolicyConfig
        {
            AssistedRepoPush = source.Sync.AssistedRepoPush,
            DirtyWorktreePush = source.Sync.DirtyWorktreePush,
            StaleEvidence = source.Sync.StaleEvidence,
            BranchSwitchPush = source.Sync.BranchSwitchPush,
            AutoPullCode = source.Sync.AutoPullCode,
            AutoSyncMetaOnStartup = source.Sync.AutoSyncMetaOnStartup,
        },
        Tui = new TuiConfig
        {
            Theme = source.Tui.Theme,
            TerminalDriver = source.Tui.TerminalDriver,
        },
        Update = new UpdatePolicyConfig
        {
            AutoCheck = source.Update.AutoCheck,
        },
    };

    private sealed class ConfigModalDialog : Dialog
    {
        protected override bool OnAccepting(CommandEventArgs args)
        {
            args.Handled = true;
            return true;
        }
    }
}
