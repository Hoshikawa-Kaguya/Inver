using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Core.Sync;

namespace Inver.Git;

/// <summary>
/// 完整的四方同步状态机引擎：执行前置护栏校验、代码快进、上下文增量合并、跨机 Sync Alert 记账消警与冲突解决。
/// </summary>
public sealed class SyncEngine
{
    private const string REMOTE_ORIGIN_NAME = "origin";
    private const string DEFAULT_COMMITTER_EMAIL = "inver@local";

    private readonly LocalConfig _config;
    private readonly GitCommandRunner _git;
    private readonly RepoInspector _repoInspector;
    private readonly VaultRepository _vault;
    private readonly ISecretLeakScanner? _leakScanner;
    private readonly IProjectSecretSyncHook? _secretSyncHook;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化四方同步引擎。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="git">Git 命令执行器。</param>
    /// <param name="vault">基准库孤儿分支仓储引擎。</param>
    /// <param name="repoInspector">可选的受管工程探测器。</param>
    /// <param name="leakScanner">可选的明文凭据防泄漏扫描器。</param>
    /// <param name="secretSyncHook">可选的加密凭据同步解密回调。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    public SyncEngine(
        LocalConfig config,
        GitCommandRunner git,
        VaultRepository vault,
        RepoInspector? repoInspector = null,
        ISecretLeakScanner? leakScanner = null,
        IProjectSecretSyncHook? secretSyncHook = null,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(vault);

        _config = config;
        _git = git;
        _vault = vault;
        _loc = localization ?? LocalizationService.Default;
        _repoInspector = repoInspector ?? new RepoInspector(git, _loc);
        _leakScanner = leakScanner;
        _secretSyncHook = secretSyncHook;
    }

    /// <summary>
    /// 执行离开本机前的上下文推送（纯本地模式下为创建本地检查点快照），全量校验前置护栏。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="options">可选的推送开关。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结构化推送结果。</returns>
    public Task<SyncOperationResult> PushProjectAsync(
        string projectIdentifier,
        PushOptions? options = null,
        CancellationToken cancellationToken = default) =>
        PushProjectCoreAsync(projectIdentifier, options, fetchRemotes: !_vault.IsLocalOnlyMode, cancellationToken);

    private async Task<SyncOperationResult> PushProjectCoreAsync(
        string projectIdentifier,
        PushOptions? options,
        bool fetchRemotes,
        CancellationToken cancellationToken)
    {
        PushOptions effectiveOptions = options ?? new PushOptions();
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        FourWayStatus status = await _vault.InspectFourWayStatusAsync(
            project,
            fetchRemotes: fetchRemotes,
            cancellationToken: cancellationToken);

        if (IsPushHardBlockedHealth(status.Health))
        {
            return Blocked(project, status.Health, status.Summary, status.RecommendedAction);
        }

        if (status.Health == SyncHealth.BranchMismatch)
        {
            SyncOperationResult? branchBlocker = ValidateBranchSwitchForPush(project, status, effectiveOptions);
            if (branchBlocker is not null)
            {
                return branchBlocker;
            }
        }

        SyncHealth nonBranchBlockedHealth = status.Health == SyncHealth.BranchMismatch
            ? SyncHealth.NeedPush
            : status.Health;

        // 零提交初态下尚无提交历史，豁免常规脏工作区阻断，仅同步上下文文档（不同步未提交代码）。
        if (!status.LocalRepo.IsUnborn && status.LocalRepo.IsDirty && !effectiveOptions.AllowDirty)
        {
            return Blocked(
                project,
                nonBranchBlockedHealth,
                _loc.GetString("sync.dirty_blocked"),
                _loc.GetString("sync.dirty_hint"));
        }

        (SyncOperationResult? codePushBlocker, FourWayStatus refreshedStatus) = await TryEnsureCodeRepoPushedAsync(
            project,
            status,
            effectiveOptions,
            cancellationToken);
        if (codePushBlocker is not null)
        {
            return codePushBlocker;
        }

        status = refreshedStatus;

        SyncOperationResult? preAlertBlocker = ValidateAlertAndContextBase(project, status);
        if (preAlertBlocker is not null)
        {
            return preAlertBlocker;
        }

        if (!status.Context.WorktreeExists)
        {
            return Blocked(
                project,
                SyncHealth.PendingInit,
                "本机尚未挂载该工程的上下文工作树。",
                "请先执行 inver pull 或初始化该工程上下文。");
        }

        string worktreePath = status.WorktreePath;
        ProjectManifest localManifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken)
            ?? new ProjectManifest
            {
                SchemaVersion = ProjectManifest.CURRENT_SCHEMA_VERSION,
                ProjectId = project.Id,
                RelPath = project.RelPath,
            };

        // 先执行过期证据与防泄漏校验，确保被拦时绝不提前修改或污染磁盘上的 manifest.json。
        SyncOperationResult? contentGuardBlocker = await ValidatePushContentGuardsAsync(
            project,
            nonBranchBlockedHealth,
            worktreePath,
            localManifest,
            effectiveOptions,
            cancellationToken);
        if (contentGuardBlocker is not null)
        {
            return contentGuardBlocker;
        }

        (SyncOperationResult? ffBlocker, ProjectManifest manifest, List<string> resolvedAlertIds) =
            await FastForwardAndMarkAlertsResolvedInMemoryAsync(project, status, localManifest, cancellationToken);
        if (ffBlocker is not null)
        {
            return ffBlocker;
        }

        bool anchorChanged = HasAnchorChanged(manifest.Anchor, status.LocalRepo, effectiveOptions.AllowDirty);
        bool needCommit = status.Context.HasLocalChanges || anchorChanged || resolvedAlertIds.Count > 0;
        if (!needCommit && (_vault.IsLocalOnlyMode || status.Context.AheadCount == 0))
        {
            return new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.UpToDate,
                Health = SyncHealth.Aligned,
                Message = _loc.GetString("sync.push_uptodate"),
            };
        }

        manifest.RelPath = project.RelPath;
        manifest.Anchor = RepoInspector.BuildAnchor(
            status.LocalRepo,
            _config.DeviceId,
            _config.DeviceName,
            allowDirty: effectiveOptions.AllowDirty);
        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);

        string displaySha = status.LocalRepo.IsUnborn
            ? _loc.GetString("health.unborn_sha")
            : status.LocalRepo.ShortSha;
        string commitShaLabel = status.LocalRepo.IsUnborn ? "unborn" : status.LocalRepo.ShortSha;
        string commitMessage = string.IsNullOrWhiteSpace(effectiveOptions.CommitMessage)
            ? BuildDefaultPushCommitMessage(project.RelPath, commitShaLabel, resolvedAlertIds.Count)
            : effectiveOptions.CommitMessage.Trim();

        _ = await _vault.CommitWorktreeUnlockedAsync(worktreePath, commitMessage, cancellationToken);

        if (!_vault.IsLocalOnlyMode)
        {
            await _vault.PushBranchAsync(project.Branch, cancellationToken);
        }

        string modeSummary = _vault.IsLocalOnlyMode
            ? _loc.Format("sync.push_local_ok", displaySha)
            : _loc.Format("sync.push_remote_ok", displaySha);
        if (status.LocalRepo.IsUnborn)
        {
            modeSummary += _loc.GetString("sync.push_unborn_note");
        }

        if (resolvedAlertIds.Count > 0)
        {
            modeSummary += _loc.Format("sync.push_alerts_resolved_suffix", resolvedAlertIds.Count);
        }

        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.Pushed,
            Health = SyncHealth.Aligned,
            Message = modeSummary,
            ResolvedAlertIds = resolvedAlertIds,
        };
    }

    /// <summary>
    /// 执行切换到本机后的拉取对齐：校验代码锚点与四方前置条件，安全快进代码仓、合并上下文分支并静默解密本机凭据。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="options">拉取选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结构化拉取结果（如遇文档三方冲突，将携带全部冲突文件的三方内容）。</returns>
    public Task<SyncOperationResult> PullProjectAsync(
        string projectIdentifier,
        PullOptions? options = null,
        CancellationToken cancellationToken = default) =>
        PullProjectCoreAsync(projectIdentifier, options, fetchRemotes: !_vault.IsLocalOnlyMode, cancellationToken);

    private async Task<SyncOperationResult> PullProjectCoreAsync(
        string projectIdentifier,
        PullOptions? options,
        bool fetchRemotes,
        CancellationToken cancellationToken)
    {
        PullOptions effectiveOptions = options ?? new PullOptions();
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        FourWayStatus status = await _vault.InspectFourWayStatusAsync(
            project,
            fetchRemotes: fetchRemotes,
            cancellationToken: cancellationToken);

        string? relocatedFromRelPath = null;
        DirectoryMoveResult? relocationMoveResult = null;

        if (status.Health == SyncHealth.PendingRelocation)
        {
            if (status.Relocation.HasConflict)
            {
                return Blocked(project, status.Health, status.Summary, status.RecommendedAction);
            }

            string sourceRel = status.Relocation.SourceRelPath ?? string.Empty;
            DirectoryMoveOptions moveOptions = new()
            {
                ResolveRollbackConflictAsync = effectiveOptions.ResolveRelocationRollbackConflictAsync,
            };

            relocationMoveResult = await _vault.ApplyPendingRelocationUnlockedAsync(
                project,
                status.Relocation,
                moveOptions,
                cancellationToken);
            if (!relocationMoveResult.Succeeded)
            {
                return new SyncOperationResult
                {
                    Project = project,
                    Outcome = relocationMoveResult.WasCancelled ? SyncOutcome.Blocked : SyncOutcome.Failed,
                    Health = SyncHealth.PendingRelocation,
                    Message = FormatRelocationFailureMessage(sourceRel, project.RelPath, relocationMoveResult),
                    NextStepHint = _loc.GetString("relocate.retry_hint"),
                    RelocationMoveResult = relocationMoveResult,
                };
            }

            relocatedFromRelPath = sourceRel;
            status = await _vault.InspectFourWayStatusAsync(
                project,
                fetchRemotes: false,
                cancellationToken: cancellationToken);

            // 未初始化的受管工程完成本机目录迁移即算成功，不因尚未初始化而报错阻断。
            if (status.Health == SyncHealth.PendingInit)
            {
                return new SyncOperationResult
                {
                    Project = project,
                    Outcome = SyncOutcome.Relocated,
                    Health = status.Health,
                    Message = _loc.Format("sync.relocated_ok", relocatedFromRelPath, project.RelPath),
                    RelocationMoveResult = relocationMoveResult,
                };
            }
        }

        if (IsPullBlockedHealth(status.Health))
        {
            return Blocked(project, status.Health, status.Summary, status.RecommendedAction);
        }

        if (status.Health == SyncHealth.BranchMismatch)
        {
            if (!effectiveOptions.SkipCodePull || !effectiveOptions.AllowBranchMismatch)
            {
                string anchorBranch = status.Context.Manifest?.Anchor?.Branch ?? string.Empty;
                string hint = effectiveOptions.SkipCodePull
                    ? _loc.Format("sync.pull_branch_mismatch_skip_code_hint", anchorBranch)
                    : _loc.Format("sync.pull_branch_mismatch_hint", anchorBranch);
                return Blocked(project, SyncHealth.BranchMismatch, status.Summary, hint);
            }
        }

        if (status.Health == SyncHealth.ContextConflict)
        {
            IReadOnlyList<ContextConflictFile> existingConflicts = await ReadConflictFilesDirectAsync(
                status.WorktreePath,
                cancellationToken);
            return BuildConflictResult(project, existingConflicts, $"工程上下文存在 {existingConflicts.Count} 个未解决的合并冲突文件。");
        }

        (SyncOperationResult? codePullError, bool codeFastForwarded) = await TryFastForwardCodeRepoAsync(
            project,
            status,
            effectiveOptions,
            cancellationToken);
        if (codePullError is not null)
        {
            return codePullError;
        }

        ContextPullStepResult contextStep = await SyncContextBranchOnPullAsync(project, status, cancellationToken);
        if (contextStep.ImmediateResult is not null)
        {
            return contextStep.ImmediateResult;
        }

        SecretSyncHookResult? secretHookResult = _secretSyncHook is not null && Directory.Exists(contextStep.WorktreePath)
            ? await _secretSyncHook.MaterializeSecretsAsync(contextStep.WorktreePath, project.Id, cancellationToken)
            : null;

        if (!codeFastForwarded && !contextStep.Updated)
        {
            if (relocatedFromRelPath is not null)
            {
                return new SyncOperationResult
                {
                    Project = project,
                    Outcome = SyncOutcome.Relocated,
                    Health = status.Health,
                    Message = _loc.Format("sync.relocated_ok", relocatedFromRelPath, project.RelPath),
                    SecretHookResult = secretHookResult,
                    RelocationMoveResult = relocationMoveResult,
                };
            }

            return new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.UpToDate,
                Health = status.Health,
                Message = _loc.GetString("sync.pull_uptodate"),
                SecretHookResult = secretHookResult,
            };
        }

        string pullMessage = BuildPullSummaryMessage(codeFastForwarded, contextStep, secretHookResult);
        if (relocatedFromRelPath is not null)
        {
            pullMessage = $"{_loc.Format("sync.relocated_ok", relocatedFromRelPath, project.RelPath)}；{pullMessage}";
        }

        return new SyncOperationResult
        {
            Project = project,
            Outcome = contextStep.Merged ? SyncOutcome.Merged : SyncOutcome.Pulled,
            Health = status.Health == SyncHealth.BranchMismatch ? SyncHealth.BranchMismatch : SyncHealth.Aligned,
            Message = pullMessage,
            SecretHookResult = secretHookResult,
            RelocationMoveResult = relocationMoveResult,
        };
    }

    /// <summary>
    /// 智能双向同步：根据当前四方状态自动判定执行 Pull、Push、或先合并再安全推送。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="options">同步选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>同步执行结果。</returns>
    public async Task<SyncOperationResult> SyncProjectAsync(
        string projectIdentifier,
        SyncOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        SyncOptions effectiveOptions = options ?? new SyncOptions();
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);

        FourWayStatus status = await _vault.InspectFourWayStatusAsync(
            project,
            fetchRemotes: !_vault.IsLocalOnlyMode,
            cancellationToken: cancellationToken);

        return status.Health switch
        {
            SyncHealth.Aligned => new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.UpToDate,
                Health = SyncHealth.Aligned,
                Message = _loc.GetString("sync.aligned_ok"),
            },
            SyncHealth.PendingRelocation => await SyncPendingRelocationAsync(project, status, effectiveOptions, cancellationToken),
            SyncHealth.NeedPull => await PullProjectCoreAsync(project.Id, effectiveOptions.Pull, fetchRemotes: false, cancellationToken),
            SyncHealth.NeedPush or SyncHealth.AlertIntercepted => await PushProjectCoreAsync(project.Id, effectiveOptions.Push, fetchRemotes: false, cancellationToken),
            SyncHealth.BothChanged => await SyncBothChangedAsync(project, effectiveOptions, cancellationToken),
            SyncHealth.BranchMismatch => await SyncBranchMismatchAsync(project, status, effectiveOptions, cancellationToken),
            _ => Blocked(project, status.Health, status.Summary, status.RecommendedAction),
        };
    }

    /// <summary>
    /// 当源设备离线或无法及时推送代码时，向共享上下文写入指向源设备的跨机 <see cref="SyncAlert"/> 并推送至基准远端。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="kind">告警类型。</param>
    /// <param name="customMessage">可选自定义中文说明。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>告警记录结果。</returns>
    public async Task<SyncOperationResult> RecordSyncAlertAsync(
        string projectIdentifier,
        SyncAlertKind kind,
        string? customMessage = null,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        if (!_vault.IsLocalOnlyMode)
        {
            await _vault.FetchVaultAsync(cancellationToken);
        }

        string worktreePath = await _vault.EnsureExistingWorktreeUnlockedAsync(project, cancellationToken);
        if (!_vault.IsLocalOnlyMode)
        {
            _ = await _git.RunAsync(
                ["-C", worktreePath, "merge", "--ff-only", $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}"],
                cancellationToken: cancellationToken);
        }

        ProjectManifest manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken)
            ?? new ProjectManifest
            {
                SchemaVersion = ProjectManifest.CURRENT_SCHEMA_VERSION,
                ProjectId = project.Id,
                RelPath = project.RelPath,
            };

        string targetDeviceId = manifest.Anchor?.DeviceId ?? _config.DeviceId;
        string targetDeviceName = manifest.Anchor?.DeviceName ?? _config.DeviceName;
        string shortSha = manifest.Anchor is { IsUnborn: true }
            ? _loc.GetString("health.unborn_sha")
            : (string.IsNullOrWhiteSpace(manifest.Anchor?.ShortSha) ? "unknown" : manifest.Anchor.ShortSha);

        string message = string.IsNullOrWhiteSpace(customMessage)
            ? $"代码远端缺失锚点提交 {shortSha}，请回到 {targetDeviceName} 先执行 git push 或处理分叉"
            : customMessage.Trim();

        SyncAlert alert = new()
        {
            Id = $"alert-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..24],
            Kind = kind,
            TargetDeviceId = targetDeviceId,
            TargetDeviceName = targetDeviceName,
            CreatedByDeviceId = _config.DeviceId,
            CreatedByDeviceName = _config.DeviceName,
            AnchorCommitSha = manifest.Anchor?.CommitSha,
            Message = message,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Resolved = false,
        };

        manifest.SyncAlerts.Add(alert);
        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        _ = await _vault.CommitWorktreeUnlockedAsync(worktreePath, $"inver: 记录跨机同步告警 ({targetDeviceName})", cancellationToken);

        if (!_vault.IsLocalOnlyMode)
        {
            await _vault.PushBranchAsync(project.Branch, cancellationToken);
        }

        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.AlertRecorded,
            Health = SyncHealth.MissingAnchor,
            Message = _loc.Format("sync.alert_recorded", targetDeviceName, alert.Id),
        };
    }

    /// <summary>
    /// 读取指定受管工程当前处于 Git 合并冲突状态的所有上下文文件及其三方内容（base / ours / theirs）。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>冲突文件列表。</returns>
    public async Task<IReadOnlyList<ContextConflictFile>> GetConflictFilesAsync(
        string projectIdentifier,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);
        string worktreePath = _vault.Paths.GetProjectWorktreePath(project.Id);
        return Directory.Exists(worktreePath)
            ? await ReadConflictFilesDirectAsync(worktreePath, cancellationToken)
            : [];
    }

    /// <summary>
    /// 按指定策略解决单个上下文冲突文件；当该工程所有冲突文件均已解决时自动完成 Git 合并提交并静默解密凭据。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="relativeFilePath">相对工程上下文根目录的冲突文件路径。</param>
    /// <param name="strategy">冲突解决策略。</param>
    /// <param name="mergedContent">当策略为 <see cref="ConflictResolutionStrategy.UseMergedContent"/> 时提供的最终合并文本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解决后的状态结果。</returns>
    public async Task<SyncOperationResult> ResolveConflictFileAsync(
        string projectIdentifier,
        string relativeFilePath,
        ConflictResolutionStrategy strategy,
        string? mergedContent = null,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);
        string worktreePath = _vault.Paths.GetProjectWorktreePath(project.Id);
        string normalizedPath = RelativePathNormalizer.NormalizeRelativePath(relativeFilePath);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        // 人工或 Agent 提交的合并稿在落盘与进入 Git 历史前同样执行防泄漏拦截。
        if (strategy == ConflictResolutionStrategy.UseMergedContent
            && mergedContent is not null
            && _leakScanner is not null)
        {
            ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
            IReadOnlyList<KnownSecretEntry> knownEntries = _secretSyncHook is not null
                ? await _secretSyncHook.LoadKnownSecretEntriesAsync(worktreePath, cancellationToken)
                : [];
            IReadOnlyList<SecretLeakFinding> rawLeaks = _leakScanner.ScanContent(normalizedPath, mergedContent, knownEntries);
            IReadOnlyList<SecretLeakFinding> leaks = LeakExemptionMatcher.FilterFindings(rawLeaks, manifest?.LeakExemptions);
            if (leaks.Count > 0)
            {
                return new SyncOperationResult
                {
                    Project = project,
                    Outcome = SyncOutcome.Blocked,
                    Health = SyncHealth.ContextConflict,
                    Message = _loc.Format("sync.leak_blocked", leaks.Count),
                    NextStepHint = _loc.GetString("sync.leak_hint"),
                    LeakFindings = leaks,
                };
            }
        }

        await ApplyConflictResolutionAsync(worktreePath, normalizedPath, strategy, mergedContent, cancellationToken);

        (await _git.RunAsync(["-C", worktreePath, "add", "--", normalizedPath], cancellationToken: cancellationToken))
            .EnsureSuccess($"标记冲突已解决 {normalizedPath}");

        IReadOnlyList<ContextConflictFile> remaining = await ReadConflictFilesDirectAsync(worktreePath, cancellationToken);
        if (remaining.Count > 0)
        {
            return BuildConflictResult(project, remaining, $"已解决 {normalizedPath}，还剩 {remaining.Count} 个冲突文件待处理。");
        }

        (await _git.RunAsync(
            [
                "-C", worktreePath,
                "-c", $"user.name={GetCommitterName()}",
                "-c", $"user.email={DEFAULT_COMMITTER_EMAIL}",
                "commit", "-m", $"inver: 解决工程上下文合并冲突 {project.RelPath}",
            ],
            cancellationToken: cancellationToken))
            .EnsureSuccess("提交合并冲突解决结果");

        SecretSyncHookResult? secretResult = _secretSyncHook is not null
            ? await _secretSyncHook.MaterializeSecretsAsync(worktreePath, project.Id, cancellationToken)
            : null;

        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.Merged,
            Health = SyncHealth.NeedPush,
            Message = "全部上下文合并冲突已解决并提交，可执行 inver push 推送合并结果。",
            SecretHookResult = secretResult,
        };
    }

    /// <summary>
    /// 在工程锁保护下将开发者显式批准的泄漏豁免（Leak Exemption）写入 <c>manifest.json</c>（跨设备同步，绝不存明文）。
    /// </summary>
    /// <param name="projectIdOrRelPath">受管工程 ID 或相对路径。</param>
    /// <param name="entries">待写入的豁免条目列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实际新增的豁免条目数。</returns>
    public async Task<int> ApproveLeakExemptionsAsync(
        string projectIdOrRelPath,
        IReadOnlyList<LeakExemptionEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return 0;
        }

        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdOrRelPath, cancellationToken);
        string worktreePath = await _vault.EnsureProjectWorktreeAsync(project, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken)
            ?? new ProjectManifest
            {
                ProjectId = project.Id,
                RelPath = project.RelPath,
            };

        int added = 0;
        foreach (LeakExemptionEntry entry in entries)
        {
            if (LeakExemptionMatcher.AddOrUpdate(manifest.LeakExemptions, entry))
            {
                added++;
            }
        }

        if (added > 0)
        {
            await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        }

        return added;
    }

    /// <summary>
    /// 在工程锁保护下同步单份加密凭据的「非敏感值忽略」配置（写入新增忽略项并移除重新勾选监控的项）。
    /// </summary>
    /// <param name="projectIdOrRelPath">受管工程 ID 或相对路径。</param>
    /// <param name="secretName">加密凭据逻辑名。</param>
    /// <param name="allCandidateHashes">该凭据当前全部候选值的 SHA-256 指纹集合。</param>
    /// <param name="excludedCandidates">开发者明确取消防泄漏监控的候选项列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次生效的忽略条目总数。</returns>
    public async Task<int> UpdateSecretWatchExclusionsAsync(
        string projectIdOrRelPath,
        string secretName,
        IReadOnlyCollection<string> allCandidateHashes,
        IReadOnlyList<SecretLeakCandidate> excludedCandidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(allCandidateHashes);
        ArgumentNullException.ThrowIfNull(excludedCandidates);

        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdOrRelPath, cancellationToken);
        string worktreePath = await _vault.EnsureProjectWorktreeAsync(project, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken)
            ?? new ProjectManifest
            {
                ProjectId = project.Id,
                RelPath = project.RelPath,
            };

        HashSet<string> candidateHashSet = allCandidateHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> excludedHashSet = excludedCandidates
            .Select(c => c.MatchSha256)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 先移除本次被用户重新勾选恢复监控的 KnownSecretValue 忽略条目。
        int removed = manifest.LeakExemptions.RemoveAll(entry =>
            entry.Scope == LeakExemptionScope.KnownSecretValue
            && !string.IsNullOrEmpty(entry.MatchSha256)
            && candidateHashSet.Contains(entry.MatchSha256)
            && !excludedHashSet.Contains(entry.MatchSha256));

        int added = 0;
        foreach (SecretLeakCandidate excluded in excludedCandidates)
        {
            LeakExemptionEntry entry = LeakExemptionMatcher.CreateKnownSecretValueExemption(
                secretName,
                excluded.MatchSha256,
                excluded.MaskedPreview,
                _config.DeviceName);
            if (LeakExemptionMatcher.AddOrUpdate(manifest.LeakExemptions, entry))
            {
                added++;
            }
        }

        if (removed > 0 || added > 0)
        {
            await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        }

        return excludedCandidates.Count;
    }

    /// <summary>
    /// 在工程锁保护下撤销 <c>manifest.json</c> 中指定的泄漏豁免条目。
    /// </summary>
    /// <param name="projectIdOrRelPath">受管工程 ID 或相对路径。</param>
    /// <param name="idOrRelativePath">豁免记录 ID 或文件路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实际移除的条目数。</returns>
    public async Task<int> RevokeLeakExemptionAsync(
        string projectIdOrRelPath,
        string idOrRelativePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idOrRelativePath))
        {
            return 0;
        }

        string needle = idOrRelativePath.Trim();
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdOrRelPath, cancellationToken);
        string worktreePath = await _vault.EnsureProjectWorktreeAsync(project, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        if (manifest is null || manifest.LeakExemptions.Count == 0)
        {
            return 0;
        }

        int removed = manifest.LeakExemptions.RemoveAll(entry =>
            string.Equals(entry.Id, needle, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.RelativePath, needle.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

        if (removed > 0)
        {
            await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        }

        return removed;
    }

    /// <summary>
    /// 将上下文工作树内已存在的文件标记为“本地跳过机密（Local-Only Skip）”：迁至受 <c>.gitignore</c> 排除且收紧权限的
    /// <c>secrets-local/</c> 目录、移出 Git 跟踪索引并记录至本机台账，物理杜绝被推送上云。
    /// </summary>
    /// <param name="projectIdOrRelPath">受管工程 ID 或相对路径。</param>
    /// <param name="relativeFilePath">原位于跟踪区内的上下文相对路径。</param>
    /// <param name="reason">可选备注说明。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>新登记的本机跳过记录。</returns>
    public async Task<LocalOnlySkipEntry> QuarantineFileAsLocalOnlySkipAsync(
        string projectIdOrRelPath,
        string relativeFilePath,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdOrRelPath, cancellationToken);
        string worktreePath = await _vault.EnsureProjectWorktreeAsync(project, cancellationToken);
        string normalizedRel = RelativePathNormalizer.NormalizeRelativePath(relativeFilePath);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        await ContextSpaceLayout.EnsureGitIgnoreContainsLocalSecretsAsync(worktreePath, cancellationToken);

        string sourceFullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedRel);
        string localSecretRel = $"{ContextSpaceLayout.SECRETS_LOCAL_DIR_NAME}/{normalizedRel}";
        string destFullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, localSecretRel);

        string localRoot = Path.Combine(worktreePath, ContextSpaceLayout.SECRETS_LOCAL_DIR_NAME);
        ContextSpaceLayout.EnsureRestrictedLocalDirectory(localRoot);

        string? destParent = Path.GetDirectoryName(destFullPath);
        if (!string.IsNullOrEmpty(destParent))
        {
            ContextSpaceLayout.EnsureRestrictedLocalDirectory(destParent);
        }

        if (File.Exists(sourceFullPath))
        {
            File.Move(sourceFullPath, destFullPath, overwrite: true);
            ContextSpaceLayout.RestrictLocalFilePermissions(destFullPath);
        }

        // 若该文件此前已被 Git 暂存或跟踪，必须从索引移除，防止后续提交保留历史引用或报错。
        _ = await _git.RunAsync(
            ["-C", worktreePath, "rm", "--cached", "--ignore-unmatch", "--", normalizedRel],
            cancellationToken: cancellationToken);

        // 若该文件曾登记在活跃证据台账中，同步清理台账引用。
        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        if (manifest is not null)
        {
            int removedEvidence = manifest.Evidence.RemoveAll(e =>
                string.Equals(e.Path, normalizedRel, StringComparison.OrdinalIgnoreCase));
            if (removedEvidence > 0)
            {
                await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
            }
        }

        LocalOnlySkipStore skipStore = new(_vault.Paths.VaultRoot);
        return await skipStore.AddOrUpdateAsync(
            new LocalOnlySkipEntry
            {
                ProjectId = project.Id,
                Kind = LocalOnlySkipKind.WorktreeQuarantined,
                OriginalPath = normalizedRel,
                LocalFilePath = destFullPath,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                MarkedAtUtc = DateTimeOffset.UtcNow,
            },
            cancellationToken);
    }

    /// <summary>
    /// 将指定工程全部归属已关闭/已归档阶段的过期活跃证据一键降级移入本机 <c>scratch/</c> 并更新台账。
    /// </summary>
    /// <param name="projectIdOrRelPath">受管工程 ID 或相对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功降级的文件数量。</returns>
    public async Task<int> DemoteAllStaleEvidenceAsync(
        string projectIdOrRelPath,
        CancellationToken cancellationToken = default)
    {
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdOrRelPath, cancellationToken);
        string worktreePath = await _vault.EnsureProjectWorktreeAsync(project, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken);
        if (manifest is null)
        {
            return 0;
        }

        HashSet<string> closedPhaseIds = manifest.Phases
            .Where(phase => phase.Status is PhaseStatus.Completed or PhaseStatus.Archived)
            .Select(phase => phase.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (closedPhaseIds.Count == 0)
        {
            return 0;
        }

        List<EvidenceEntry> staleEntries = [.. manifest.Evidence.Where(e => closedPhaseIds.Contains(e.PhaseId))];
        if (staleEntries.Count == 0)
        {
            return 0;
        }

        int demoted = 0;
        foreach (EvidenceEntry entry in staleEntries)
        {
            string normalizedRel = RelativePathNormalizer.NormalizeRelativePath(entry.Path);
            string sourcePath = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedRel);
            string subPath = normalizedRel.StartsWith(ContextSpaceLayout.EVIDENCE_DIR_NAME + "/", StringComparison.OrdinalIgnoreCase)
                ? normalizedRel[(ContextSpaceLayout.EVIDENCE_DIR_NAME.Length + 1)..]
                : normalizedRel;
            string destPath = ContextSpaceLayout.ResolveSafePath(worktreePath, $"{ContextSpaceLayout.SCRATCH_DIR_NAME}/{subPath}");

            if (File.Exists(sourcePath))
            {
                string? destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                File.Move(sourcePath, destPath, overwrite: true);
            }

            _ = await _git.RunAsync(
                ["-C", worktreePath, "rm", "--cached", "--ignore-unmatch", "--", normalizedRel],
                cancellationToken: cancellationToken);

            manifest.Evidence.Remove(entry);
            demoted++;
        }

        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);
        return demoted;
    }

    private async Task<SyncOperationResult> SyncPendingRelocationAsync(
        ManagedProjectEntry project,
        FourWayStatus initialStatus,
        SyncOptions options,
        CancellationToken cancellationToken)
    {
        if (initialStatus.Relocation.HasConflict)
        {
            return Blocked(project, initialStatus.Health, initialStatus.Summary, initialStatus.RecommendedAction);
        }

        SyncOperationResult pullResult = await PullProjectCoreAsync(project.Id, options.Pull, fetchRemotes: false, cancellationToken);
        if (!pullResult.IsSuccess)
        {
            return pullResult;
        }

        FourWayStatus postStatus = await _vault.InspectFourWayStatusAsync(project, fetchRemotes: false, cancellationToken);
        return postStatus.Health switch
        {
            SyncHealth.NeedPush or SyncHealth.AlertIntercepted => await PushProjectCoreAsync(project.Id, options.Push, fetchRemotes: false, cancellationToken),
            SyncHealth.BothChanged => await SyncBothChangedAsync(project, options, cancellationToken),
            _ => pullResult,
        };
    }

    private async Task<SyncOperationResult> SyncBothChangedAsync(
        ManagedProjectEntry project,
        SyncOptions options,
        CancellationToken cancellationToken)
    {
        SyncOperationResult pullResult = await PullProjectCoreAsync(project.Id, options.Pull, fetchRemotes: false, cancellationToken);
        if (pullResult.Outcome != SyncOutcome.Merged)
        {
            return pullResult;
        }

        SyncOperationResult pushResult = await PushProjectCoreAsync(project.Id, options.Push, fetchRemotes: false, cancellationToken);
        return pushResult.IsSuccess
            ? new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.Merged,
                Health = SyncHealth.Aligned,
                Message = _loc.GetString("sync.merged_and_pushed"),
                SecretHookResult = pullResult.SecretHookResult,
            }
            : pushResult;
    }

    private async Task<SyncOperationResult> SyncBranchMismatchAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        SyncOptions options,
        CancellationToken cancellationToken)
    {
        if (!options.Push.AllowBranchSwitch)
        {
            if (options.Pull.SkipCodePull && options.Pull.AllowBranchMismatch)
            {
                return await PullProjectCoreAsync(project.Id, options.Pull, fetchRemotes: false, cancellationToken);
            }

            string anchorBranch = status.Context.Manifest?.Anchor?.Branch ?? string.Empty;
            return Blocked(
                project,
                SyncHealth.BranchMismatch,
                status.Summary,
                _loc.Format("sync.branch_switch_hint", anchorBranch, status.LocalRepo.Branch));
        }

        SyncOperationResult? branchBlocker = ValidateBranchSwitchForPush(project, status, options.Push);
        if (branchBlocker is not null)
        {
            return branchBlocker;
        }

        bool needContextPull = (!status.Context.WorktreeExists && status.Context.RemoteBranchExists)
            || (!_vault.IsLocalOnlyMode && status.Context.BehindCount > 0);
        if (!needContextPull)
        {
            return await PushProjectCoreAsync(project.Id, options.Push, fetchRemotes: false, cancellationToken);
        }

        // 远端上下文领先时，先仅同步/合并工程上下文而不触碰不同分支的代码仓，再推送并将锚点切换至当前分支。
        PullOptions contextOnlyPull = new()
        {
            SkipCodePull = true,
            AllowBranchMismatch = true,
            ResolveRelocationRollbackConflictAsync = options.Pull.ResolveRelocationRollbackConflictAsync,
        };
        SyncOperationResult pullResult = await PullProjectCoreAsync(
            project.Id,
            contextOnlyPull,
            fetchRemotes: false,
            cancellationToken);
        if (!pullResult.IsSuccess)
        {
            return pullResult;
        }

        SyncOperationResult pushResult = await PushProjectCoreAsync(
            project.Id,
            options.Push,
            fetchRemotes: false,
            cancellationToken);
        if (pushResult.IsSuccess && pullResult.Outcome == SyncOutcome.Merged)
        {
            return new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.Merged,
                Health = SyncHealth.Aligned,
                Message = _loc.GetString("sync.merged_and_pushed"),
                SecretHookResult = pullResult.SecretHookResult,
            };
        }

        return pushResult;
    }

    private SyncOperationResult? ValidateBranchSwitchForPush(
        ManagedProjectEntry project,
        FourWayStatus status,
        PushOptions options)
    {
        if (!options.AllowBranchSwitch)
        {
            string anchorBranch = status.Context.Manifest?.Anchor?.Branch ?? string.Empty;
            return Blocked(
                project,
                SyncHealth.BranchMismatch,
                status.Summary,
                _loc.Format("sync.branch_switch_hint", anchorBranch, status.LocalRepo.Branch));
        }

        // BranchMismatch 优先级高于 RepoDiverged，放行分支切换后仍须校验当前分支自身是否与同名上游分叉。
        if (!status.LocalRepo.IsUnborn
            && status.LocalRepo.HasUpstream
            && status.LocalRepo.AheadCount > 0
            && status.LocalRepo.BehindCount > 0)
        {
            return Blocked(
                project,
                SyncHealth.RepoDiverged,
                _loc.Format("status.repo_diverged.summary", status.LocalRepo.AheadCount, status.LocalRepo.BehindCount),
                _loc.GetString("status.repo_diverged.action"));
        }

        return null;
    }

    private async Task<(SyncOperationResult? Blocker, FourWayStatus UpdatedStatus)> TryEnsureCodeRepoPushedAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        PushOptions options,
        CancellationToken cancellationToken)
    {
        if (_vault.IsLocalOnlyMode || status.LocalRepo.IsUnborn)
        {
            return (null, status);
        }

        bool hasUnpushedUpstream = status.LocalRepo.HasUpstream && status.LocalRepo.AheadCount > 0;
        bool hasUnpushedWithoutUpstream = status.LocalRepo.HasUnpushedHeadWithoutUpstream;
        if (!hasUnpushedUpstream && !hasUnpushedWithoutUpstream)
        {
            return (null, status);
        }

        if (!options.PushCodeRepo)
        {
            if (hasUnpushedWithoutUpstream)
            {
                return status.LocalRepo.UpstreamTracksDifferentBranch && !string.IsNullOrWhiteSpace(status.LocalRepo.UpstreamRef)
                    ? (
                        Blocked(
                            project,
                            SyncHealth.NeedPush,
                            _loc.Format("sync.unpushed_different_upstream_blocked", status.LocalRepo.Branch, status.LocalRepo.UpstreamRef),
                            _loc.Format("sync.unpushed_different_upstream_hint", status.LocalRepo.Branch)),
                        status)
                    : (
                        Blocked(
                            project,
                            SyncHealth.NeedPush,
                            _loc.GetString("sync.unpushed_no_upstream_blocked"),
                            _loc.Format("sync.unpushed_no_upstream_hint", status.LocalRepo.Branch)),
                        status);
            }

            return (
                Blocked(
                    project,
                    SyncHealth.NeedPush,
                    _loc.Format("sync.unpushed_blocked", status.LocalRepo.AheadCount),
                    _loc.GetString("sync.unpushed_hint")),
                status);
        }

        if (status.LocalRepo.IsDirty)
        {
            return (
                Blocked(
                    project,
                    SyncHealth.NeedPush,
                    "本机代码同时存在未提交改动与未推送提交，无法自动执行代码推送。",
                    "请先手动整理并提交代码改动后再推送。"),
                status);
        }

        string[] pushArgs = hasUnpushedWithoutUpstream
            ? ["-C", status.LocalRepoPath, "push", "-u", REMOTE_ORIGIN_NAME, status.LocalRepo.Branch]
            : ["-C", status.LocalRepoPath, "push"];
        GitCommandResult codePushRes = await _git.RunAsync(
            pushArgs,
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
        if (!codePushRes.IsSuccess)
        {
            return (Failed(project, status.Health, $"代执行代码仓 git push 失败: {codePushRes.StandardError.Trim()}"), status);
        }

        FourWayStatus refreshed = await _vault.InspectFourWayStatusAsync(project, fetchRemotes: true, cancellationToken);
        return (null, refreshed);
    }

    private SyncOperationResult? ValidateAlertAndContextBase(
        ManagedProjectEntry project,
        FourWayStatus status)
    {
        if (status.ActiveAlertsForThisDevice.Count == 0)
        {
            if (!_vault.IsLocalOnlyMode && status.Context.BehindCount > 0)
            {
                SyncHealth behindHealth = status.Context.HasLocalChanges || status.Context.AheadCount > 0
                    ? SyncHealth.BothChanged
                    : SyncHealth.NeedPull;
                return Blocked(
                    project,
                    behindHealth,
                    $"基准远端上下文领先本机 {status.Context.BehindCount} 个提交，不能直接推送。",
                    "请先执行 inver pull 拉取并合并最新上下文后再推送。");
            }

            return null;
        }

        bool canAutoResolve = !_vault.IsLocalOnlyMode
            && !status.LocalRepo.IsDirty
            && status.LocalRepo.AheadCount == 0
            && status.LocalRepo.BehindCount == 0
            && !status.Context.HasLocalChanges
            && status.Context.AheadCount == 0;

        if (!canAutoResolve)
        {
            return Blocked(
                project,
                SyncHealth.AlertIntercepted,
                status.Summary,
                "请先确保本机代码已提交并推送至代码远端（且无分叉与未合并上下文冲突），再执行推送以自动消警。");
        }

        return null;
    }

    private async Task<(SyncOperationResult? Blocker, ProjectManifest Manifest, List<string> ResolvedAlertIds)>
        FastForwardAndMarkAlertsResolvedInMemoryAsync(
            ManagedProjectEntry project,
            FourWayStatus status,
            ProjectManifest localManifest,
            CancellationToken cancellationToken)
    {
        List<string> resolvedIds = [];
        if (status.ActiveAlertsForThisDevice.Count == 0)
        {
            return (null, localManifest, resolvedIds);
        }

        if (status.Context.BehindCount > 0)
        {
            GitCommandResult ffAlertRes = await _git.RunAsync(
                ["-C", status.WorktreePath, "merge", "--ff-only", $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}"],
                cancellationToken: cancellationToken);
            if (!ffAlertRes.IsSuccess)
            {
                return (
                    Blocked(
                        project,
                        SyncHealth.AlertIntercepted,
                        "无法自动快进包含同步告警的上下文分支。",
                        "请先执行 inver pull 处理上下文差异后再消警。"),
                    localManifest,
                    resolvedIds);
            }
        }

        ProjectManifest alertManifest = await ContextSpaceLayout.LoadManifestAsync(status.WorktreePath, cancellationToken)
            ?? localManifest;

        foreach (SyncAlert alert in alertManifest.SyncAlerts)
        {
            if (!alert.Resolved
                && string.Equals(alert.TargetDeviceId, _config.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                alert.Resolved = true;
                alert.ResolvedAtUtc = DateTimeOffset.UtcNow;
                resolvedIds.Add(alert.Id);
            }
        }

        return (null, alertManifest, resolvedIds);
    }

    private async Task<SyncOperationResult?> ValidatePushContentGuardsAsync(
        ManagedProjectEntry project,
        SyncHealth health,
        string worktreePath,
        ProjectManifest manifest,
        PushOptions options,
        CancellationToken cancellationToken)
    {
        int staleCount = manifest.CountStaleEvidence();
        if (staleCount > 0 && !options.IgnoreStaleEvidence)
        {
            return Blocked(
                project,
                health,
                _loc.Format("sync.stale_evidence_blocked", staleCount),
                _loc.GetString("sync.stale_evidence_hint"));
        }

        if (_leakScanner is null)
        {
            return null;
        }

        IReadOnlyList<KnownSecretEntry> knownEntries = _secretSyncHook is not null
            ? await _secretSyncHook.LoadKnownSecretEntriesAsync(worktreePath, cancellationToken)
            : [];
        IReadOnlyList<SecretLeakFinding> rawLeaks = await _leakScanner.ScanWorktreeAsync(
            worktreePath,
            knownEntries,
            cancellationToken);
        IReadOnlyList<SecretLeakFinding> leaks = LeakExemptionMatcher.FilterFindings(rawLeaks, manifest.LeakExemptions);

        if (leaks.Count == 0)
        {
            return null;
        }

        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.Blocked,
            Health = health,
            Message = _loc.Format("sync.leak_blocked", leaks.Count),
            NextStepHint = _loc.GetString("sync.leak_hint"),
            LeakFindings = leaks,
        };
    }

    private async Task<(SyncOperationResult? Error, bool FastForwarded)> TryFastForwardCodeRepoAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        PullOptions options,
        CancellationToken cancellationToken)
    {
        if (options.SkipCodePull || status.LocalRepo.IsDirty)
        {
            return (null, false);
        }

        // 零提交空仓在远端出现首个提交锚点且工作区干净时，自动检出并跟踪远端分支以对齐首提交。
        if (status.LocalRepo.IsUnborn
            && status.Context.Manifest?.Anchor is { IsUnborn: false } anchor
            && !string.IsNullOrWhiteSpace(anchor.Branch)
            && !string.IsNullOrWhiteSpace(anchor.CommitSha)
            && status.LocalRepo.AnchorExistsInRemote == true)
        {
            bool remoteHasCommit = await _repoInspector.RemoteBranchContainsCommitAsync(
                status.LocalRepoPath,
                anchor.Branch,
                anchor.CommitSha,
                cancellationToken);
            if (!remoteHasCommit)
            {
                return (null, false);
            }

            GitCommandResult alignRes = await _git.RunAsync(
                ["-C", status.LocalRepoPath, "checkout", "-B", anchor.Branch, "--track", $"{REMOTE_ORIGIN_NAME}/{anchor.Branch}"],
                cancellationToken: cancellationToken);
            return alignRes.IsSuccess
                ? (null, true)
                : (Failed(project, status.Health, $"零提交代码仓首次对齐分支 {anchor.Branch} 失败: {alignRes.StandardError.Trim()}"), false);
        }

        bool shouldPullCode = status.LocalRepo.HasUpstream
            && status.LocalRepo.BehindCount > 0
            && status.LocalRepo.AheadCount == 0;

        if (!shouldPullCode)
        {
            return (null, false);
        }

        GitCommandResult pullCodeRes = await _git.RunAsync(
            ["-C", status.LocalRepoPath, "pull", "--ff-only"],
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);

        return pullCodeRes.IsSuccess
            ? (null, true)
            : (Failed(project, status.Health, $"代码仓执行 git pull --ff-only 失败: {pullCodeRes.StandardError.Trim()}"), false);
    }

    private async Task<ContextPullStepResult> SyncContextBranchOnPullAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        CancellationToken cancellationToken)
    {
        bool needCheckout = !status.Context.WorktreeExists && status.Context.RemoteBranchExists;
        bool needPullRemote = !_vault.IsLocalOnlyMode && status.Context.BehindCount > 0;
        bool needThreeWayMerge = status.Context.HasLocalChanges || status.Context.AheadCount > 0;

        switch ((needCheckout, needPullRemote, needThreeWayMerge))
        {
            case (true, _, _):
            {
                string mountedPath = await _vault.EnsureExistingWorktreeUnlockedAsync(project, cancellationToken);
                if (needPullRemote)
                {
                    string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}";
                    GitCommandResult ffAfterMount = await _git.RunAsync(
                        ["-C", mountedPath, "merge", "--ff-only", remoteRef],
                        cancellationToken: cancellationToken);
                    if (!ffAfterMount.IsSuccess)
                    {
                        return new ContextPullStepResult
                        {
                            WorktreePath = mountedPath,
                            ImmediateResult = Failed(project, status.Health, $"快进工程上下文失败: {ffAfterMount.StandardError.Trim()}"),
                        };
                    }
                }

                return new ContextPullStepResult
                {
                    WorktreePath = mountedPath,
                    Updated = true,
                    Merged = false,
                };
            }
            case (false, true, false):
            {
                string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}";
                GitCommandResult ffRes = await _git.RunAsync(
                    ["-C", status.WorktreePath, "merge", "--ff-only", remoteRef],
                    cancellationToken: cancellationToken);
                return ffRes.IsSuccess
                    ? new ContextPullStepResult
                    {
                        WorktreePath = status.WorktreePath,
                        Updated = true,
                        Merged = false,
                    }
                    : new ContextPullStepResult
                    {
                        WorktreePath = status.WorktreePath,
                        ImmediateResult = Failed(project, status.Health, $"快进工程上下文失败: {ffRes.StandardError.Trim()}"),
                    };
            }
            case (false, true, true):
                return await MergeRemoteContextBranchAsync(project, status, cancellationToken);

            default:
                return new ContextPullStepResult
                {
                    WorktreePath = status.WorktreePath,
                    Updated = false,
                    Merged = false,
                };
        }
    }

    private async Task<ContextPullStepResult> MergeRemoteContextBranchAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        CancellationToken cancellationToken)
    {
        if (status.Context.HasLocalChanges)
        {
            _ = await _vault.CommitWorktreeUnlockedAsync(
                status.WorktreePath,
                "inver: 合并远端前自动保存本机上下文改动",
                cancellationToken);
        }

        string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}";
        GitCommandResult mergeRes = await _git.RunAsync(
            [
                "-C", status.WorktreePath,
                "-c", $"user.name={GetCommitterName()}",
                "-c", $"user.email={DEFAULT_COMMITTER_EMAIL}",
                "merge", "--no-edit", remoteRef,
            ],
            cancellationToken: cancellationToken);

        if (mergeRes.IsSuccess)
        {
            return new ContextPullStepResult
            {
                WorktreePath = status.WorktreePath,
                Updated = true,
                Merged = true,
            };
        }

        IReadOnlyList<ContextConflictFile> conflicts = await ReadConflictFilesDirectAsync(
            status.WorktreePath,
            cancellationToken);

        SyncOperationResult failureOrConflict = conflicts.Count > 0
            ? BuildConflictResult(project, conflicts, $"上下文三方合并产生 {conflicts.Count} 个冲突文件，已暂停等待解决。")
            : Failed(project, status.Health, $"合并工程上下文失败: {mergeRes.StandardError.Trim()}");

        return new ContextPullStepResult
        {
            WorktreePath = status.WorktreePath,
            ImmediateResult = failureOrConflict,
        };
    }

    private async Task ApplyConflictResolutionAsync(
        string worktreePath,
        string normalizedPath,
        ConflictResolutionStrategy strategy,
        string? mergedContent,
        CancellationToken cancellationToken)
    {
        switch (strategy)
        {
            case ConflictResolutionStrategy.UseOurs:
                (await _git.RunAsync(["-C", worktreePath, "checkout", "--ours", "--", normalizedPath], cancellationToken: cancellationToken))
                    .EnsureSuccess($"选用本机版本解决冲突 {normalizedPath}");
                return;

            case ConflictResolutionStrategy.UseTheirs:
                (await _git.RunAsync(["-C", worktreePath, "checkout", "--theirs", "--", normalizedPath], cancellationToken: cancellationToken))
                    .EnsureSuccess($"采用远端版本解决冲突 {normalizedPath}");
                return;

            case ConflictResolutionStrategy.UseMergedContent:
                if (mergedContent is null)
                {
                    throw new ArgumentException("使用合并文本策略时必须提供 mergedContent。", nameof(mergedContent));
                }

                string fullTarget = ContextSpaceLayout.ResolveSafePath(worktreePath, normalizedPath);
                string? parent = Path.GetDirectoryName(fullTarget);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                await File.WriteAllTextAsync(fullTarget, mergedContent, InverFileStore.Utf8NoBom, cancellationToken);
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(strategy), strategy, "未知冲突解决策略。");
        }
    }

    private async Task<IReadOnlyList<ContextConflictFile>> ReadConflictFilesDirectAsync(
        string worktreePath,
        CancellationToken cancellationToken)
    {
        GitCommandResult lsUnmerged = await _git.RunAsync(
            ["-C", worktreePath, "diff", "--name-only", "--diff-filter=U"],
            cancellationToken: cancellationToken);
        if (!lsUnmerged.IsSuccess || string.IsNullOrWhiteSpace(lsUnmerged.StandardOutput))
        {
            return [];
        }

        string[] paths = lsUnmerged.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => !string.IsNullOrEmpty(line))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        List<ContextConflictFile> files = new(paths.Length);
        foreach (string relPath in paths)
        {
            string fullPath = ContextSpaceLayout.ResolveSafePath(worktreePath, relPath);
            files.Add(new ContextConflictFile
            {
                RelativePath = relPath,
                BaseContent = await TryShowStageContentAsync(worktreePath, stage: 1, relPath, cancellationToken),
                OursContent = await TryShowStageContentAsync(worktreePath, stage: 2, relPath, cancellationToken),
                TheirsContent = await TryShowStageContentAsync(worktreePath, stage: 3, relPath, cancellationToken),
                CurrentWorkingContent = File.Exists(fullPath)
                    ? await File.ReadAllTextAsync(fullPath, InverFileStore.Utf8NoBom, cancellationToken)
                    : string.Empty,
            });
        }

        return files;
    }

    private async Task<string?> TryShowStageContentAsync(
        string worktreePath,
        int stage,
        string relativePath,
        CancellationToken cancellationToken)
    {
        GitCommandResult res = await _git.RunAsync(
            ["-C", worktreePath, "show", $":{stage}:{relativePath}"],
            cancellationToken: cancellationToken);
        return res.IsSuccess ? res.StandardOutput : null;
    }

    private string GetCommitterName() =>
        string.IsNullOrWhiteSpace(_config.DeviceName) ? "Inver" : _config.DeviceName.Trim();

    private static bool IsPushHardBlockedHealth(SyncHealth health) => health is
        SyncHealth.PendingRelocation
        or SyncHealth.MissingLocalRepo
        or SyncHealth.InvalidRepo
        or SyncHealth.PendingInit
        or SyncHealth.ContextConflict
        or SyncHealth.RepoDiverged
        or SyncHealth.MissingAnchor;

    private static bool IsPullBlockedHealth(SyncHealth health) => health is
        SyncHealth.PendingRelocation
        or SyncHealth.MissingLocalRepo
        or SyncHealth.InvalidRepo
        or SyncHealth.PendingInit
        or SyncHealth.AlertIntercepted
        or SyncHealth.MissingAnchor
        or SyncHealth.DirtyConflict
        or SyncHealth.RepoDiverged;

    private static bool HasAnchorChanged(RepoAnchor? anchor, RepoGitState localRepo, bool allowDirty) =>
        anchor is null
        || anchor.IsUnborn != localRepo.IsUnborn
        || (!localRepo.IsUnborn && !string.Equals(anchor.CommitSha, localRepo.HeadSha, StringComparison.OrdinalIgnoreCase))
        || !string.Equals(anchor.Branch, localRepo.Branch, StringComparison.Ordinal)
        || (!localRepo.IsUnborn && anchor.Dirty != (allowDirty && localRepo.IsDirty));

    private string FormatRelocationFailureMessage(string sourceRelPath, string targetRelPath, DirectoryMoveResult moveResult)
    {
        string baseMsg = _loc.Format(
            "relocate.error.apply_failed",
            sourceRelPath,
            targetRelPath,
            moveResult.ErrorMessage ?? string.Empty);

        if (!moveResult.RolledBack)
        {
            return baseMsg;
        }

        string rollbackSummary = _loc.Format(
            "relocate.rollback.summary",
            moveResult.RestoredFileCount,
            moveResult.RollbackOverwrittenCount,
            moveResult.RollbackSkippedFiles.Count);
        return $"{baseMsg} {rollbackSummary}";
    }

    private static string BuildPullSummaryMessage(
        bool codeFastForwarded,
        ContextPullStepResult contextStep,
        SecretSyncHookResult? secretHookResult)
    {
        List<string> summaryParts = [];
        if (codeFastForwarded)
        {
            summaryParts.Add("代码仓已完成 ff-only 快进");
        }

        string? contextPart = (contextStep.Merged, contextStep.Updated) switch
        {
            (true, _) => "工程上下文已完成无冲突三方合并",
            (false, true) => "工程上下文已拉取对齐",
            _ => null,
        };
        if (contextPart is not null)
        {
            summaryParts.Add(contextPart);
        }

        string? secretPart = secretHookResult switch
        {
            { Executed: true, MaterializedCount: > 0 } => $"已静默解密 {secretHookResult.MaterializedCount} 份凭据",
            { Locked: true } => "加密凭据尚未解锁（请运行 inver secret unlock）",
            _ => null,
        };
        if (secretPart is not null)
        {
            summaryParts.Add(secretPart);
        }

        return string.Join("；", summaryParts);
    }

    private static string BuildDefaultPushCommitMessage(string relPath, string shortSha, int resolvedAlerts) =>
        resolvedAlerts > 0
            ? $"inver: 同步工程上下文 {relPath} ({shortSha}) [消警 {resolvedAlerts}]"
            : $"inver: 同步工程上下文 {relPath} ({shortSha})";

    private static SyncOperationResult BuildConflictResult(
        ManagedProjectEntry project,
        IReadOnlyList<ContextConflictFile> conflicts,
        string message)
    {
        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.Conflict,
            Health = SyncHealth.ContextConflict,
            Message = message,
            NextStepHint = "可选择保留本机、采用远端、手动编辑，或交由 Agent 协助语义合并。",
            ConflictFiles = conflicts,
        };
    }

    private static SyncOperationResult Blocked(
        ManagedProjectEntry project,
        SyncHealth health,
        string message,
        string nextStepHint)
    {
        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.Blocked,
            Health = health,
            Message = message,
            NextStepHint = nextStepHint,
        };
    }

    private static SyncOperationResult Failed(ManagedProjectEntry project, SyncHealth health, string message)
    {
        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.Failed,
            Health = health,
            Message = message,
        };
    }

    private sealed class ContextPullStepResult
    {
        public string WorktreePath { get; set; } = string.Empty;

        public bool Updated { get; set; }

        public bool Merged { get; set; }

        public SyncOperationResult? ImmediateResult { get; set; }
    }
}
