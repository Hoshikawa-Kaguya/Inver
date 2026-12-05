using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Security;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Inver.App.Tui;

/// <summary>
/// TUI 完整加密凭据（Sealed Secret）、泄漏豁免（Leak Exemption）与本地跳过机密（Local-Only Skip）交互管理窗口。
/// </summary>
public static class SecretSecurityDialog
{
    private enum SecurityTab
    {
        Secrets,
        Exemptions,
        LocalSkips,
    }

    /// <summary>
    /// 打开凭据与防泄漏治理交互弹窗；若发生变更且用户点击「立即推送」，则返回 <c>true</c>。
    /// </summary>
    /// <param name="app">Terminal.Gui 应用实例。</param>
    /// <param name="config">本机配置。</param>
    /// <param name="selected">当前选中的受管工程状态（可为空，为空时仍可查看与解锁基准库）。</param>
    /// <param name="vault">基准库仓库实例。</param>
    /// <param name="engine">同步引擎实例。</param>
    /// <param name="keyStore">跨平台密钥托管存储。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>指示关闭窗口后是否立即触发推送同步。</returns>
    public static bool ShowModal(
        IApplication app,
        LocalConfig config,
        FourWayStatus? selected,
        VaultRepository vault,
        SyncEngine engine,
        CrossPlatformKeyStore keyStore,
        ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(keyStore);
        ArgumentNullException.ThrowIfNull(loc);

        SecurityTab activeTab = SecurityTab.Secrets;
        VaultMeta meta = vault.LoadVaultMetaAsync().GetAwaiter().GetResult();
        ProjectSecretManager secretManager = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, loc);
        LocalOnlySkipStore skipStore = new(vault.Paths.VaultRoot);

        bool isUnlocked = CheckUnlocked(secretManager, meta);
        bool requestPushAfterClose = false;

        List<SecretDescriptor> secrets = [];
        List<LeakExemptionEntry> exemptions = [];
        List<LocalOnlySkipEntry> localSkips = [];

        void ReloadState()
        {
            meta = vault.LoadVaultMetaAsync().GetAwaiter().GetResult();
            isUnlocked = CheckUnlocked(secretManager, meta);
            secrets = [];
            exemptions = [];
            localSkips = [];

            if (selected is not null)
            {
                if (Directory.Exists(selected.WorktreePath))
                {
                    secrets = [.. ProjectSecretManager.ListSecrets(selected.WorktreePath)];
                    ProjectManifest? manifest = ContextSpaceLayout.LoadManifestAsync(selected.WorktreePath).GetAwaiter().GetResult();
                    if (manifest is not null)
                    {
                        exemptions = [.. manifest.LeakExemptions];
                    }
                }

                localSkips = [.. skipStore.ListForProjectAsync(selected.Project.Id).GetAwaiter().GetResult()];
            }
        }

        ReloadState();

        using SecurityModalDialog dialog = new()
        {
            Title = loc.GetString("tui.dialog.secret.title"),
            Width = Dim.Percent(92),
            Height = Dim.Percent(86),
        };

#pragma warning disable CS0618
        TextView statusBox = new()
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

        Button tabSecretsBtn = new()
        {
            X = 0,
            Y = 3,
        };
        Button tabExemptionsBtn = new()
        {
            X = Pos.Right(tabSecretsBtn) + 1,
            Y = 3,
        };
        Button tabLocalSkipsBtn = new()
        {
            X = Pos.Right(tabExemptionsBtn) + 1,
            Y = 3,
        };

        ListView itemList = new()
        {
            X = 0,
            Y = 5,
            Width = Dim.Fill(),
            Height = Dim.Fill(6),
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

#pragma warning disable CS0618
        TextView detailBox = new()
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

        // 操作按钮行（动态适配当前标签与加密解锁态）
        Button primaryBtn = new()
        {
            X = 0,
            Y = Pos.AnchorEnd(3),
        };
        Button secondaryBtn = new()
        {
            X = Pos.Right(primaryBtn) + 1,
            Y = Pos.AnchorEnd(3),
        };
        Button tertiaryBtn = new()
        {
            X = Pos.Right(secondaryBtn) + 1,
            Y = Pos.AnchorEnd(3),
        };
        Button quaternaryBtn = new()
        {
            X = Pos.Right(tertiaryBtn) + 1,
            Y = Pos.AnchorEnd(3),
        };
        Button passwdBtn = new()
        {
            X = Pos.Right(quaternaryBtn) + 1,
            Y = Pos.AnchorEnd(3),
            Text = loc.GetString("tui.secret.btn.passwd"),
        };

        Button pushNowBtn = new()
        {
            Text = loc.GetString("tui.secret.btn.push_now"),
        };
        Button closeBtn = new()
        {
            Text = loc.GetString("tui.dialog.ok"),
        };

        void RefreshUi()
        {
            KeyStoreStatus ks = keyStore.GetStatus();
            string encState = meta.EncryptionEnabled ? loc.GetString("secret.state.enabled") : loc.GetString("secret.state.disabled");
            string lockState = !meta.EncryptionEnabled
                ? loc.GetString("secret.state.not_applicable")
                : (isUnlocked ? loc.GetString("secret.state.unlocked") : loc.GetString("secret.state.locked"));
            string projectLine = selected is not null
                ? loc.Format("tui.secret.status_project", selected.Project.RelPath, secrets.Count, exemptions.Count, localSkips.Count)
                : loc.GetString("tui.secret.status_no_project");

            statusBox.Text =
                $"{ks.BackendName}: {ks.SecurityNote}\n" +
                loc.Format("tui.secret.status_vault", encState, lockState) + "\n" +
                projectLine;

            tabSecretsBtn.Text = FormatTab(loc.Format("tui.secret.tab.secrets", secrets.Count), activeTab == SecurityTab.Secrets);
            tabExemptionsBtn.Text = FormatTab(loc.Format("tui.secret.tab.exemptions", exemptions.Count), activeTab == SecurityTab.Exemptions);
            tabLocalSkipsBtn.Text = FormatTab(loc.Format("tui.secret.tab.local_skips", localSkips.Count), activeTab == SecurityTab.LocalSkips);

            ObservableCollection<string> rows = [];
            if (activeTab == SecurityTab.Secrets)
            {
                foreach (SecretDescriptor s in secrets)
                {
                    string matState = s.IsMaterializedLocally
                        ? loc.GetString("secret.state.materialized")
                        : loc.GetString("secret.state.not_materialized");
                    rows.Add($"  {s.Name}  ({s.CipherSizeBytes} B | {matState})");
                }
            }
            else if (activeTab == SecurityTab.Exemptions)
            {
                foreach (LeakExemptionEntry ex in exemptions)
                {
                    string scope = ex.Scope == LeakExemptionScope.WholeFile
                        ? loc.GetString("leak.scope.whole_file")
                        : $"{ex.RuleName} ({ex.MaskedPreview})";
                    rows.Add($"  [{ex.Id}] {ex.RelativePath} | {scope}");
                }
            }
            else
            {
                foreach (LocalOnlySkipEntry ls in localSkips)
                {
                    rows.Add($"  [{ls.Id}] ({ls.Kind}) {ls.OriginalPath}");
                }
            }

            if (rows.Count == 0)
            {
                rows.Add("  " + loc.GetString("leak.cli.none"));
            }

            itemList.SetSource(rows);
            itemList.SelectedItem = 0;

            ConfigureActionButtons();
            UpdateSelectionDetail();
            dialog.Layout();
        }

        void ConfigureActionButtons()
        {
            if (activeTab == SecurityTab.Secrets)
            {
                if (!meta.EncryptionEnabled)
                {
                    primaryBtn.Text = loc.GetString("tui.secret.btn.init");
                    primaryBtn.Visible = true;
                    primaryBtn.Enabled = true;
                    secondaryBtn.Visible = false;
                    tertiaryBtn.Visible = false;
                    quaternaryBtn.Visible = false;
                    passwdBtn.Visible = false;
                }
                else if (!isUnlocked)
                {
                    primaryBtn.Text = loc.GetString("tui.secret.btn.unlock");
                    primaryBtn.Visible = true;
                    primaryBtn.Enabled = true;
                    secondaryBtn.Visible = false;
                    tertiaryBtn.Visible = false;
                    quaternaryBtn.Visible = false;
                    passwdBtn.Visible = false;
                }
                else
                {
                    bool hasProject = selected is not null;
                    primaryBtn.Text = loc.GetString("tui.secret.btn.add_new");
                    primaryBtn.Visible = true;
                    primaryBtn.Enabled = hasProject;

                    secondaryBtn.Text = loc.GetString("tui.secret.btn.add_file");
                    secondaryBtn.Visible = true;
                    secondaryBtn.Enabled = hasProject;

                    tertiaryBtn.Text = loc.GetString("tui.secret.btn.remove");
                    tertiaryBtn.Visible = true;
                    tertiaryBtn.Enabled = hasProject && secrets.Count > 0;

                    quaternaryBtn.Text = loc.GetString("tui.secret.btn.materialize");
                    quaternaryBtn.Visible = true;
                    quaternaryBtn.Enabled = hasProject && secrets.Count > 0;

                    passwdBtn.Visible = true;
                    passwdBtn.Enabled = true;
                }
            }
            else if (activeTab == SecurityTab.Exemptions)
            {
                primaryBtn.Text = loc.GetString("tui.secret.btn.revoke");
                primaryBtn.Visible = true;
                primaryBtn.Enabled = selected is not null && exemptions.Count > 0;
                secondaryBtn.Visible = false;
                tertiaryBtn.Visible = false;
                quaternaryBtn.Visible = false;
                passwdBtn.Visible = false;
            }
            else
            {
                primaryBtn.Text = loc.GetString("tui.secret.btn.revoke");
                primaryBtn.Visible = true;
                primaryBtn.Enabled = selected is not null && localSkips.Count > 0;
                secondaryBtn.Visible = false;
                tertiaryBtn.Visible = false;
                quaternaryBtn.Visible = false;
                passwdBtn.Visible = false;
            }

            pushNowBtn.Enabled = selected is not null;
        }

        void UpdateSelectionDetail()
        {
            int idx = itemList.SelectedItem ?? -1;
            if (activeTab == SecurityTab.Secrets)
            {
                if (idx >= 0 && idx < secrets.Count)
                {
                    SecretDescriptor item = secrets[idx];
                    detailBox.Text = $"{item.CipherRelativePath}\n{item.LocalPlaintextPath}";
                }
                else
                {
                    detailBox.Text = loc.GetString("tui.secret.detail_hint_secrets");
                }
            }
            else if (activeTab == SecurityTab.Exemptions)
            {
                if (idx >= 0 && idx < exemptions.Count)
                {
                    LeakExemptionEntry item = exemptions[idx];
                    detailBox.Text = $"{item.RelativePath} | {item.ApprovedByDeviceName} @ {item.ApprovedAtUtc:yyyy-MM-dd HH:mm} UTC\n{item.Reason ?? string.Empty}";
                }
                else
                {
                    detailBox.Text = loc.GetString("tui.secret.detail_hint_exemptions");
                }
            }
            else
            {
                if (idx >= 0 && idx < localSkips.Count)
                {
                    LocalOnlySkipEntry item = localSkips[idx];
                    detailBox.Text = $"{item.LocalFilePath}\n{item.Reason ?? loc.GetString("tui.secret.local_skip_never_cloud")}";
                }
                else
                {
                    detailBox.Text = loc.GetString("tui.secret.detail_hint_local_skips");
                }
            }
        }

        tabSecretsBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            activeTab = SecurityTab.Secrets;
            RefreshUi();
        };
        tabExemptionsBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            activeTab = SecurityTab.Exemptions;
            RefreshUi();
        };
        tabLocalSkipsBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            activeTab = SecurityTab.LocalSkips;
            RefreshUi();
        };

        itemList.ValueChanged += (_, _) => UpdateSelectionDetail();

        primaryBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            try
            {
                if (activeTab == SecurityTab.Secrets)
                {
                    if (!meta.EncryptionEnabled)
                    {
                        if (RunInitEncryptionFlow(app, vault, keyStore, loc))
                        {
                            ReloadState();
                            RefreshUi();
                        }
                    }
                    else if (!isUnlocked)
                    {
                        if (RunUnlockFlow(app, vault, keyStore, meta, selected, secretManager, loc))
                        {
                            ReloadState();
                            RefreshUi();
                        }
                    }
                    else if (selected is not null)
                    {
                        if (RunAddNewSecretFlow(app, vault, secretManager, meta, selected, loc))
                        {
                            ReloadState();
                            RefreshUi();
                        }
                    }
                }
                else if (activeTab == SecurityTab.Exemptions && selected is not null)
                {
                    int idx = itemList.SelectedItem ?? -1;
                    if (idx >= 0 && idx < exemptions.Count)
                    {
                        LeakExemptionEntry target = exemptions[idx];
                        _ = engine.RevokeLeakExemptionAsync(selected.Project.Id, target.Id).GetAwaiter().GetResult();
                        ReloadState();
                        RefreshUi();
                    }
                }
                else if (activeTab == SecurityTab.LocalSkips && selected is not null)
                {
                    int idx = itemList.SelectedItem ?? -1;
                    if (idx >= 0 && idx < localSkips.Count)
                    {
                        LocalOnlySkipEntry target = localSkips[idx];
                        _ = skipStore.RemoveAsync(selected.Project.Id, target.Id).GetAwaiter().GetResult();
                        ReloadState();
                        RefreshUi();
                    }
                }
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.dialog.secret.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };

        secondaryBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            if (selected is null)
            {
                return;
            }

            try
            {
                if (RunAddExistingFileSecretFlow(app, vault, secretManager, meta, selected, loc))
                {
                    ReloadState();
                    RefreshUi();
                }
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.dialog.secret.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };

        tertiaryBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            if (selected is null)
            {
                return;
            }

            int idx = itemList.SelectedItem ?? -1;
            if (idx < 0 || idx >= secrets.Count)
            {
                return;
            }

            SecretDescriptor target = secrets[idx];
            int? confirm = MessageBox.Query(
                app,
                loc.GetString("tui.secret.btn.remove"),
                loc.Format("tui.secret.remove_confirm", target.Name),
                loc.GetString("tui.dialog.cancel"),
                loc.GetString("tui.secret.btn.remove"));
            if (confirm != 1)
            {
                return;
            }

            using ProjectLock projectLock = ProjectLock.AcquireAsync(vault.Paths.VaultRoot, selected.Project.Id).GetAwaiter().GetResult();
            _ = ProjectSecretManager.Remove(selected.WorktreePath, target.Name);
            ReloadState();
            RefreshUi();
        };

        quaternaryBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            if (selected is null)
            {
                return;
            }

            try
            {
                SecretSyncHookResult result = secretManager.MaterializeSecretsAsync(selected.WorktreePath, selected.Project.Id)
                    .GetAwaiter()
                    .GetResult();
                _ = MessageBox.Query(
                    app,
                    loc.GetString("tui.secret.btn.materialize"),
                    result.Message ?? loc.GetString("tui.dialog.ok"),
                    loc.GetString("tui.dialog.ok"));
                ReloadState();
                RefreshUi();
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.dialog.secret.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };

        passwdBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            try
            {
                if (RunRotatePassphraseFlow(app, vault, secretManager, meta, loc))
                {
                    ReloadState();
                    RefreshUi();
                }
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.dialog.secret.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };

        pushNowBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            requestPushAfterClose = true;
            app.RequestStop(dialog);
        };

        closeBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(
            statusBox,
            tabSecretsBtn,
            tabExemptionsBtn,
            tabLocalSkipsBtn,
            itemList,
            detailBox,
            primaryBtn,
            secondaryBtn,
            tertiaryBtn,
            quaternaryBtn,
            passwdBtn);
        dialog.AddButton(pushNowBtn);
        dialog.AddButton(closeBtn);

        RefreshUi();
        itemList.SetFocus();
        app.Run(dialog);
        return requestPushAfterClose;
    }

    private static bool CheckUnlocked(ProjectSecretManager secretManager, VaultMeta meta)
    {
        if (!meta.EncryptionEnabled)
        {
            return false;
        }

        byte[]? vdk = secretManager.TryResolveUnlockedVdkAsync(meta).GetAwaiter().GetResult();
        if (vdk is null)
        {
            return false;
        }

        CryptographicOperations.ZeroMemory(vdk);
        return true;
    }

    private static bool RunInitEncryptionFlow(
        IApplication app,
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        ILocalizationService loc)
    {
        string? passphrase = PromptConfirmedPassphrase(
            app,
            loc.GetString("tui.secret.btn.init"),
            loc.GetString("secret.cli.prompt_new_passphrase"),
            loc);
        if (string.IsNullOrEmpty(passphrase))
        {
            return false;
        }

        VaultMeta currentMeta = vault.LoadVaultMetaAsync().GetAwaiter().GetResult();
        VaultKeyCreationResult created = VaultKeyService.InitializeEncryption(currentMeta, passphrase);
        try
        {
            keyStore.SaveVdkAsync(created.UpdatedMeta.VaultId, created.RawVdk).GetAwaiter().GetResult();
            vault.SaveVaultMetaAsync(
                created.UpdatedMeta,
                "inver: enable Vault E2EE secret encryption",
                pushMetaIfSynced: true).GetAwaiter().GetResult();

            ShowRecoveryKeyModal(app, created.RecoveryKey, loc);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(created.RawVdk);
        }
    }

    private static void ShowRecoveryKeyModal(IApplication app, string recoveryKey, ILocalizationService loc)
    {
        using SecurityModalDialog recDialog = new()
        {
            Title = loc.GetString("tui.secret.recovery.title"),
            Width = Dim.Percent(82),
            Height = 12,
        };

        Label warnLabel = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 3,
            Text = loc.GetString("secret.cli.init_recovery_warning"),
        };

        TextField keyField = new()
        {
            X = 1,
            Y = 5,
            Width = Dim.Fill(1),
            ReadOnly = true,
            Text = recoveryKey,
        };

        Button confirmBtn = new()
        {
            Text = loc.GetString("tui.secret.recovery.backed_up"),
        };
        confirmBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(recDialog);
        };

        recDialog.Add(warnLabel, keyField);
        recDialog.AddButton(confirmBtn);
        keyField.SetFocus();
        app.Run(recDialog);
    }

    private static bool RunUnlockFlow(
        IApplication app,
        VaultRepository vault,
        CrossPlatformKeyStore keyStore,
        VaultMeta meta,
        FourWayStatus? selected,
        ProjectSecretManager secretManager,
        ILocalizationService loc)
    {
        using SecurityModalDialog unlockDialog = new()
        {
            Title = loc.GetString("tui.secret.btn.unlock"),
            Width = 72,
            Height = 12,
        };

        CheckBox useRecoveryCheck = new()
        {
            X = 1,
            Y = 1,
            Text = loc.GetString("tui.secret.unlock.use_recovery"),
            AllowCheckStateNone = false,
            Value = CheckState.UnChecked,
        };

        Label inputLabel = new()
        {
            X = 1,
            Y = 3,
            Width = Dim.Fill(1),
            Text = loc.GetString("secret.cli.prompt_passphrase") + ":",
        };

        TextField secretInput = new()
        {
            X = 1,
            Y = 4,
            Width = Dim.Fill(1),
            Secret = true,
        };

        useRecoveryCheck.ValueChanged += (_, _) =>
        {
            bool recovery = useRecoveryCheck.Value == CheckState.Checked;
            secretInput.Secret = !recovery;
            inputLabel.Text = recovery
                ? loc.GetString("tui.secret.unlock.recovery_label")
                : loc.GetString("secret.cli.prompt_passphrase") + ":";
        };

        bool unlocked = false;
        Button okBtn = new()
        {
            Text = loc.GetString("tui.secret.btn.unlock"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void DoUnlock()
        {
            string raw = (secretInput.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw))
            {
                return;
            }

            byte[] vdk = useRecoveryCheck.Value == CheckState.Checked
                ? VaultKeyService.UnlockWithRecoveryKey(meta, raw)
                : VaultKeyService.UnlockWithPassphrase(meta, raw);
            try
            {
                keyStore.SaveVdkAsync(meta.VaultId, vdk).GetAwaiter().GetResult();
                if (selected is not null && Directory.Exists(selected.WorktreePath))
                {
                    _ = secretManager.MaterializeSecretsAsync(selected.WorktreePath, selected.Project.Id).GetAwaiter().GetResult();
                }

                unlocked = true;
                app.RequestStop(unlockDialog);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(vdk);
            }
        }

        okBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            try
            {
                DoUnlock();
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.secret.btn.unlock"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };
        secretInput.Accepting += (_, args) =>
        {
            args.Handled = true;
            try
            {
                DoUnlock();
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.secret.btn.unlock"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(unlockDialog);
        };

        unlockDialog.Add(useRecoveryCheck, inputLabel, secretInput);
        unlockDialog.AddButton(okBtn);
        unlockDialog.AddButton(cancelBtn);
        secretInput.SetFocus();
        app.Run(unlockDialog);
        return unlocked;
    }

    private static bool RunRotatePassphraseFlow(
        IApplication app,
        VaultRepository vault,
        ProjectSecretManager secretManager,
        VaultMeta meta,
        ILocalizationService loc)
    {
        byte[]? vdk = secretManager.TryResolveUnlockedVdkAsync(meta).GetAwaiter().GetResult();
        if (vdk is null)
        {
            throw new InvalidOperationException(loc.GetString("secret.cli.unlock_required"));
        }

        try
        {
            string? newPassphrase = PromptConfirmedPassphrase(
                app,
                loc.GetString("tui.secret.btn.passwd"),
                loc.GetString("secret.cli.prompt_rotate_passphrase"),
                loc);
            if (string.IsNullOrEmpty(newPassphrase))
            {
                return false;
            }

            VaultMeta rotated = VaultKeyService.RotatePassphrase(meta, vdk, newPassphrase);
            vault.SaveVaultMetaAsync(
                rotated,
                "inver: rotate Vault master passphrase",
                pushMetaIfSynced: true).GetAwaiter().GetResult();
            _ = MessageBox.Query(
                app,
                loc.GetString("tui.secret.btn.passwd"),
                loc.GetString("secret.cli.passwd_done"),
                loc.GetString("tui.dialog.ok"));
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vdk);
        }
    }

    private static bool RunAddNewSecretFlow(
        IApplication app,
        VaultRepository vault,
        ProjectSecretManager secretManager,
        VaultMeta meta,
        FourWayStatus selected,
        ILocalizationService loc)
    {
        using SecurityModalDialog addDialog = new()
        {
            Title = loc.GetString("tui.secret.add_new.title"),
            Width = Dim.Percent(82),
            Height = Dim.Percent(72),
        };

        Label nameLabel = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Text = loc.GetString("tui.secret.add.name_label"),
        };

        TextField nameField = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
        };

        Label contentLabel = new()
        {
            X = 1,
            Y = 4,
            Width = Dim.Fill(24),
            Text = loc.GetString("tui.secret.add_new.content_label"),
        };

        CheckBox maskModeCheck = new()
        {
            X = Pos.Right(contentLabel) + 1,
            Y = 4,
            Text = loc.GetString("tui.secret.add_new.mask_toggle"),
            AllowCheckStateNone = false,
            Value = CheckState.UnChecked,
        };

#pragma warning disable CS0618
        TextView multiLineContent = new()
#pragma warning restore CS0618
        {
            X = 1,
            Y = 5,
            Width = Dim.Fill(1),
            Height = Dim.Fill(4),
            Multiline = true,
            WordWrap = true,
            EnterKeyAddsLine = true,
            TabKeyAddsTab = false,
            ViewportSettings = ViewportSettingsFlags.HasVerticalScrollBar,
        };

        TextField maskedSingleLine = new()
        {
            X = 1,
            Y = 5,
            Width = Dim.Fill(1),
            Secret = true,
            Visible = false,
        };

        maskModeCheck.ValueChanged += (_, _) =>
        {
            bool masked = maskModeCheck.Value == CheckState.Checked;
            if (masked)
            {
                maskedSingleLine.Text = (multiLineContent.Text ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
                multiLineContent.Visible = false;
                maskedSingleLine.Visible = true;
                maskedSingleLine.SetFocus();
            }
            else
            {
                multiLineContent.Text = maskedSingleLine.Text ?? string.Empty;
                maskedSingleLine.Visible = false;
                multiLineContent.Visible = true;
                multiLineContent.SetFocus();
            }
        };

        Label zeroHint = new()
        {
            X = 1,
            Y = Pos.AnchorEnd(3),
            Width = Dim.Fill(1),
            Text = loc.GetString("tui.secret.add_new.memory_hint"),
        };

        bool saved = false;
        Button saveBtn = new()
        {
            Text = loc.GetString("tui.secret.add.save_btn"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        saveBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            string name = (nameField.Text ?? string.Empty).Trim();
            string rawContent = maskModeCheck.Value == CheckState.Checked
                ? (maskedSingleLine.Text ?? string.Empty)
                : (multiLineContent.Text ?? string.Empty);

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(rawContent))
            {
                _ = MessageBox.ErrorQuery(
                    app,
                    loc.GetString("tui.secret.add_new.title"),
                    loc.GetString("tui.secret.add.missing_fields"),
                    loc.GetString("tui.dialog.ok"));
                return;
            }

            byte[] plaintext = Encoding.UTF8.GetBytes(rawContent);
            byte[]? vdk = secretManager.TryResolveUnlockedVdkAsync(meta).GetAwaiter().GetResult();
            try
            {
                if (vdk is null)
                {
                    throw new InvalidOperationException(loc.GetString("secret.cli.unlock_required"));
                }

                string worktree = vault.EnsureProjectWorktreeAsync(selected.Project).GetAwaiter().GetResult();
                using ProjectLock projectLock = ProjectLock.AcquireAsync(vault.Paths.VaultRoot, selected.Project.Id).GetAwaiter().GetResult();
                SecretDescriptor descriptor = ProjectSecretManager.AddOrUpdateAsync(
                    worktree,
                    selected.Project.Id,
                    name,
                    plaintext,
                    vdk).GetAwaiter().GetResult();

                saved = true;
                _ = MessageBox.Query(
                    app,
                    loc.GetString("tui.secret.add_new.title"),
                    loc.Format("tui.secret.add.saved_notice", descriptor.Name, descriptor.LocalPlaintextPath),
                    loc.GetString("tui.dialog.ok"));
                app.RequestStop(addDialog);
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.secret.add_new.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (vdk is not null)
                {
                    CryptographicOperations.ZeroMemory(vdk);
                }
            }
        };

        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(addDialog);
        };

        addDialog.Add(nameLabel, nameField, contentLabel, maskModeCheck, multiLineContent, maskedSingleLine, zeroHint);
        addDialog.AddButton(saveBtn);
        addDialog.AddButton(cancelBtn);
        nameField.SetFocus();
        app.Run(addDialog);
        return saved;
    }

    private static bool RunAddExistingFileSecretFlow(
        IApplication app,
        VaultRepository vault,
        ProjectSecretManager secretManager,
        VaultMeta meta,
        FourWayStatus selected,
        ILocalizationService loc)
    {
        using SecurityModalDialog fileDialog = new()
        {
            Title = loc.GetString("tui.secret.add_file.title"),
            Width = Dim.Percent(84),
            Height = 16,
        };

#pragma warning disable CS0618
        TextView warningBanner = new()
#pragma warning restore CS0618
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 3,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            CanFocus = false,
            Text = loc.GetString("tui.secret.add_file.whole_file_warning"),
        };

        Label pathLabel = new()
        {
            X = 1,
            Y = 5,
            Width = Dim.Fill(1),
            Text = loc.GetString("tui.secret.add_file.path_label"),
        };

        Button browseBtn = new()
        {
            Y = 6,
            Text = loc.GetString("tui.secret.add_file.browse_btn"),
        };

        TextField pathField = new()
        {
            X = 1,
            Y = 6,
            Width = Dim.Fill(Dim.Width(browseBtn) + 3),
        };
        browseBtn.X = Pos.Right(pathField) + 1;

        Label nameLabel = new()
        {
            X = 1,
            Y = 8,
            Width = Dim.Fill(1),
            Text = loc.GetString("tui.secret.add.name_label"),
        };

        TextField nameField = new()
        {
            X = 1,
            Y = 9,
            Width = Dim.Fill(1),
        };

        browseBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            using OpenDialog openDlg = new()
            {
                Title = loc.GetString("tui.secret.add_file.browse_title"),
                AllowsMultipleSelection = false,
                Path = Directory.Exists(selected.LocalRepoPath) ? selected.LocalRepoPath : Environment.CurrentDirectory,
            };
            app.Run(openDlg);
            if (!openDlg.Canceled && openDlg.FilePaths.Count > 0)
            {
                string picked = openDlg.FilePaths[0];
                pathField.Text = picked;
                if (string.IsNullOrWhiteSpace(nameField.Text))
                {
                    nameField.Text = Path.GetFileName(picked);
                }
            }
        };

        bool saved = false;
        Button encryptBtn = new()
        {
            Text = loc.GetString("tui.secret.add.save_btn"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        encryptBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            string sourcePath = (pathField.Text ?? string.Empty).Trim();
            string logicalName = (nameField.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                _ = MessageBox.ErrorQuery(
                    app,
                    loc.GetString("tui.secret.add_file.title"),
                    loc.GetString("tui.secret.add.missing_fields"),
                    loc.GetString("tui.dialog.ok"));
                return;
            }

            if (!File.Exists(sourcePath))
            {
                _ = MessageBox.ErrorQuery(
                    app,
                    loc.GetString("tui.secret.add_file.title"),
                    loc.Format("tui.secret.add_file.not_found", sourcePath),
                    loc.GetString("tui.dialog.ok"));
                return;
            }

            if (string.IsNullOrWhiteSpace(logicalName))
            {
                logicalName = Path.GetFileName(sourcePath);
            }

            byte[] plaintext = File.ReadAllBytes(sourcePath);
            byte[]? vdk = secretManager.TryResolveUnlockedVdkAsync(meta).GetAwaiter().GetResult();
            try
            {
                if (vdk is null)
                {
                    throw new InvalidOperationException(loc.GetString("secret.cli.unlock_required"));
                }

                string worktree = vault.EnsureProjectWorktreeAsync(selected.Project).GetAwaiter().GetResult();
                using ProjectLock projectLock = ProjectLock.AcquireAsync(vault.Paths.VaultRoot, selected.Project.Id).GetAwaiter().GetResult();
                SecretDescriptor descriptor = ProjectSecretManager.AddOrUpdateAsync(
                    worktree,
                    selected.Project.Id,
                    logicalName,
                    plaintext,
                    vdk).GetAwaiter().GetResult();

                saved = true;
                _ = MessageBox.Query(
                    app,
                    loc.GetString("tui.secret.add_file.title"),
                    loc.Format("tui.secret.add.saved_notice", descriptor.Name, descriptor.LocalPlaintextPath),
                    loc.GetString("tui.dialog.ok"));
                app.RequestStop(fileDialog);
            }
            catch (Exception ex) when (IsHandledException(ex))
            {
                _ = MessageBox.ErrorQuery(app, loc.GetString("tui.secret.add_file.title"), ex.Message, loc.GetString("tui.dialog.ok"));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (vdk is not null)
                {
                    CryptographicOperations.ZeroMemory(vdk);
                }
            }
        };

        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(fileDialog);
        };

        fileDialog.Add(warningBanner, pathLabel, pathField, browseBtn, nameLabel, nameField);
        fileDialog.AddButton(encryptBtn);
        fileDialog.AddButton(cancelBtn);
        pathField.SetFocus();
        app.Run(fileDialog);
        return saved;
    }

    private static string? PromptConfirmedPassphrase(
        IApplication app,
        string title,
        string prompt,
        ILocalizationService loc)
    {
        using SecurityModalDialog pwdDialog = new()
        {
            Title = title,
            Width = 68,
            Height = 11,
        };

        Label p1Label = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Text = prompt + ":",
        };
        TextField p1Field = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
            Secret = true,
        };

        Label p2Label = new()
        {
            X = 1,
            Y = 4,
            Width = Dim.Fill(1),
            Text = loc.GetString("tui.secret.confirm_passphrase_label"),
        };
        TextField p2Field = new()
        {
            X = 1,
            Y = 5,
            Width = Dim.Fill(1),
            Secret = true,
        };

        string? result = null;
        Button okBtn = new()
        {
            Text = loc.GetString("tui.dialog.ok"),
        };
        Button cancelBtn = new()
        {
            Text = loc.GetString("tui.dialog.cancel"),
        };

        void Submit()
        {
            string first = p1Field.Text ?? string.Empty;
            string second = p2Field.Text ?? string.Empty;
            if (string.IsNullOrEmpty(first))
            {
                return;
            }

            if (!string.Equals(first, second, StringComparison.Ordinal))
            {
                _ = MessageBox.ErrorQuery(app, title, loc.GetString("tui.secret.passphrase_mismatch"), loc.GetString("tui.dialog.ok"));
                return;
            }

            result = first;
            app.RequestStop(pwdDialog);
        }

        okBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            Submit();
        };
        p2Field.Accepting += (_, args) =>
        {
            args.Handled = true;
            Submit();
        };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(pwdDialog);
        };

        pwdDialog.Add(p1Label, p1Field, p2Label, p2Field);
        pwdDialog.AddButton(okBtn);
        pwdDialog.AddButton(cancelBtn);
        p1Field.SetFocus();
        app.Run(pwdDialog);
        return result;
    }

    private static string FormatTab(string label, bool active) =>
        active ? string.Create(CultureInfo.InvariantCulture, $"* {label}") : label;

    private static bool IsHandledException(Exception ex) => ex is
        IOException
        or InvalidOperationException
        or ArgumentException
        or CryptographicException
        or UnauthorizedAccessException
        or TimeoutException;

    private sealed class SecurityModalDialog : Dialog
    {
        protected override bool OnAccepting(CommandEventArgs args)
        {
            args.Handled = true;
            return true;
        }
    }
}
