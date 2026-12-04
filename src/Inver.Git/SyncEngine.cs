using System.Text;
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
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
        _repoInspector = repoInspector ?? new RepoInspector(git);
        _leakScanner = leakScanner;
        _secretSyncHook = secretSyncHook;
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 执行离开本机前的上下文推送（纯本地模式下为创建本地检查点快照），全量校验前置护栏。
    /// </summary>
    /// <param name="projectIdentifier">受管工程 ID 或路径。</param>
    /// <param name="options">可选的推送开关。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结构化推送结果。</returns>
    public async Task<SyncOperationResult> PushProjectAsync(
        string projectIdentifier,
        PushOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        PushOptions effectiveOptions = options ?? new PushOptions();
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        FourWayStatus status = await _vault.InspectFourWayStatusAsync(
            project,
            fetchRemotes: !_vault.IsLocalOnlyMode,
            cancellationToken: cancellationToken);

        if (IsPushHardBlockedHealth(status.Health))
        {
            return Blocked(project, status.Health, status.Summary, status.RecommendedAction);
        }

        if (status.LocalRepo.IsDirty && !effectiveOptions.AllowDirty)
        {
            return Blocked(
                project,
                status.Health,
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

        (SyncOperationResult? alertBlocker, List<string> resolvedAlertIds) = await TryResolveAlertsAndVerifyContextBaseAsync(
            project,
            status,
            cancellationToken);
        if (alertBlocker is not null)
        {
            return alertBlocker;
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
        ProjectManifest manifest = await ContextSpaceLayout.LoadManifestAsync(worktreePath, cancellationToken)
            ?? new ProjectManifest
            {
                SchemaVersion = ProjectManifest.CURRENT_SCHEMA_VERSION,
                ProjectId = project.Id,
                RelPath = project.RelPath,
            };

        SyncOperationResult? contentGuardBlocker = await ValidatePushContentGuardsAsync(
            project,
            status.Health,
            worktreePath,
            manifest,
            effectiveOptions,
            cancellationToken);
        if (contentGuardBlocker is not null)
        {
            return contentGuardBlocker;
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

        manifest.Anchor = RepoInspector.BuildAnchor(
            status.LocalRepo,
            _config.DeviceId,
            _config.DeviceName,
            allowDirty: effectiveOptions.AllowDirty);
        await ContextSpaceLayout.SaveManifestAsync(worktreePath, manifest, cancellationToken);

        string commitMessage = string.IsNullOrWhiteSpace(effectiveOptions.CommitMessage)
            ? BuildDefaultPushCommitMessage(project.RelPath, status.LocalRepo.ShortSha, resolvedAlertIds.Count)
            : effectiveOptions.CommitMessage.Trim();

        _ = await CommitWorktreeDirectAsync(worktreePath, commitMessage, cancellationToken);

        if (!_vault.IsLocalOnlyMode)
        {
            await _vault.PushBranchAsync(project.Branch, cancellationToken);
        }

        string modeSummary = _vault.IsLocalOnlyMode
            ? _loc.Format("sync.push_local_ok", status.LocalRepo.ShortSha)
            : _loc.Format("sync.push_remote_ok", status.LocalRepo.ShortSha);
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
    public async Task<SyncOperationResult> PullProjectAsync(
        string projectIdentifier,
        PullOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        PullOptions effectiveOptions = options ?? new PullOptions();
        ManagedProjectEntry project = await _vault.ResolveRegisteredProjectAsync(projectIdentifier, cancellationToken);

        await using ProjectLock projectLock = await ProjectLock.AcquireAsync(
            _vault.Paths.VaultRoot,
            project.Id,
            cancellationToken: cancellationToken);

        FourWayStatus status = await _vault.InspectFourWayStatusAsync(
            project,
            fetchRemotes: !_vault.IsLocalOnlyMode,
            cancellationToken: cancellationToken);

        if (IsPullBlockedHealth(status.Health))
        {
            return Blocked(project, status.Health, status.Summary, status.RecommendedAction);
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
            return new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.UpToDate,
                Health = status.Health,
                Message = _loc.GetString("sync.pull_uptodate"),
                SecretHookResult = secretHookResult,
            };
        }

        return new SyncOperationResult
        {
            Project = project,
            Outcome = contextStep.Merged ? SyncOutcome.Merged : SyncOutcome.Pulled,
            Health = SyncHealth.Aligned,
            Message = BuildPullSummaryMessage(codeFastForwarded, contextStep, secretHookResult),
            SecretHookResult = secretHookResult,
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
                Message = "代码与工程上下文已完全对齐。",
            },
            SyncHealth.NeedPull => await PullProjectAsync(project.Id, effectiveOptions.Pull, cancellationToken),
            SyncHealth.NeedPush or SyncHealth.AlertIntercepted => await PushProjectAsync(project.Id, effectiveOptions.Push, cancellationToken),
            SyncHealth.BothChanged => await SyncBothChangedAsync(project, effectiveOptions, cancellationToken),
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

        string worktreePath = await EnsureWorktreeDirectAsync(project, cancellationToken);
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
        string shortSha = manifest.Anchor?.ShortSha ?? "unknown";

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
        _ = await CommitWorktreeDirectAsync(worktreePath, $"inver: 记录跨机同步告警 ({targetDeviceName})", cancellationToken);

        if (!_vault.IsLocalOnlyMode)
        {
            await _vault.PushBranchAsync(project.Branch, cancellationToken);
        }

        return new SyncOperationResult
        {
            Project = project,
            Outcome = SyncOutcome.AlertRecorded,
            Health = SyncHealth.MissingAnchor,
            Message = $"已记录指向 {targetDeviceName} 的跨机同步告警（{alert.Id}），回到该设备时将第一时间拦截提醒。",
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

    private async Task<SyncOperationResult> SyncBothChangedAsync(
        ManagedProjectEntry project,
        SyncOptions options,
        CancellationToken cancellationToken)
    {
        SyncOperationResult pullResult = await PullProjectAsync(project.Id, options.Pull, cancellationToken);
        if (pullResult.Outcome != SyncOutcome.Merged)
        {
            return pullResult;
        }

        SyncOperationResult pushResult = await PushProjectAsync(project.Id, options.Push, cancellationToken);
        return pushResult.IsSuccess
            ? new SyncOperationResult
            {
                Project = project,
                Outcome = SyncOutcome.Merged,
                Health = SyncHealth.Aligned,
                Message = "已完成上下文双向无冲突合并并推送至基准远端。",
                SecretHookResult = pullResult.SecretHookResult,
            }
            : pushResult;
    }

    private async Task<(SyncOperationResult? Blocker, FourWayStatus UpdatedStatus)> TryEnsureCodeRepoPushedAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        PushOptions options,
        CancellationToken cancellationToken)
    {
        if (_vault.IsLocalOnlyMode || !status.LocalRepo.HasUpstream || status.LocalRepo.AheadCount == 0)
        {
            return (null, status);
        }

        if (!options.PushCodeRepo)
        {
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

        GitCommandResult codePushRes = await _git.RunAsync(
            ["-C", status.LocalRepoPath, "push"],
            timeout: TimeSpan.FromSeconds(GitCommandRunner.DEFAULT_NETWORK_TIMEOUT_SECONDS),
            cancellationToken: cancellationToken);
        if (!codePushRes.IsSuccess)
        {
            return (Failed(project, status.Health, $"代执行代码仓 git push 失败: {codePushRes.StandardError.Trim()}"), status);
        }

        FourWayStatus refreshed = await _vault.InspectFourWayStatusAsync(project, fetchRemotes: true, cancellationToken);
        return (null, refreshed);
    }

    private async Task<(SyncOperationResult? Blocker, List<string> ResolvedAlertIds)> TryResolveAlertsAndVerifyContextBaseAsync(
        ManagedProjectEntry project,
        FourWayStatus status,
        CancellationToken cancellationToken)
    {
        List<string> resolvedIds = [];
        if (status.ActiveAlertsForThisDevice.Count == 0)
        {
            if (!_vault.IsLocalOnlyMode && status.Context.BehindCount > 0)
            {
                SyncHealth behindHealth = status.Context.HasLocalChanges || status.Context.AheadCount > 0
                    ? SyncHealth.BothChanged
                    : SyncHealth.NeedPull;
                return (
                    Blocked(
                        project,
                        behindHealth,
                        $"基准远端上下文领先本机 {status.Context.BehindCount} 个提交，不能直接推送。",
                        "请先执行 inver pull 拉取并合并最新上下文后再推送。"),
                    resolvedIds);
            }

            return (null, resolvedIds);
        }

        bool canAutoResolve = !_vault.IsLocalOnlyMode
            && !status.LocalRepo.IsDirty
            && status.LocalRepo.AheadCount == 0
            && status.LocalRepo.BehindCount == 0
            && !status.Context.HasLocalChanges
            && status.Context.AheadCount == 0;

        if (!canAutoResolve)
        {
            return (
                Blocked(
                    project,
                    SyncHealth.AlertIntercepted,
                    status.Summary,
                    "请先确保本机代码已提交并推送至代码远端（且无分叉与未合并上下文冲突），再执行推送以自动消警。"),
                resolvedIds);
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
                    resolvedIds);
            }
        }

        ProjectManifest? alertManifest = await ContextSpaceLayout.LoadManifestAsync(status.WorktreePath, cancellationToken);
        if (alertManifest is null)
        {
            return (null, resolvedIds);
        }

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

        await ContextSpaceLayout.SaveManifestAsync(status.WorktreePath, alertManifest, cancellationToken);
        return (null, resolvedIds);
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

        IReadOnlyList<string> knownPlaintexts = _secretSyncHook is not null
            ? await _secretSyncHook.LoadKnownPlaintextValuesAsync(worktreePath, cancellationToken)
            : [];
        IReadOnlyList<SecretLeakFinding> leaks = await _leakScanner.ScanWorktreeAsync(
            worktreePath,
            knownPlaintexts,
            cancellationToken);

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
        bool shouldPullCode = !options.SkipCodePull
            && status.LocalRepo.HasUpstream
            && status.LocalRepo.BehindCount > 0
            && status.LocalRepo.AheadCount == 0
            && !status.LocalRepo.IsDirty;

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
                string mountedPath = await EnsureWorktreeDirectAsync(project, cancellationToken);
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
            _ = await CommitWorktreeDirectAsync(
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

                await File.WriteAllTextAsync(fullTarget, mergedContent, Utf8NoBom, cancellationToken);
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(strategy), strategy, "未知冲突解决策略。");
        }
    }

    private async Task<string> EnsureWorktreeDirectAsync(ManagedProjectEntry project, CancellationToken cancellationToken)
    {
        string worktreePath = _vault.Paths.GetProjectWorktreePath(project.Id);
        if (Directory.Exists(worktreePath) && File.Exists(Path.Combine(worktreePath, ".git")))
        {
            return worktreePath;
        }

        _ = await _git.RunAsync(["--git-dir", _vault.Paths.BareRepoPath, "worktree", "prune"], cancellationToken: cancellationToken);

        string localRef = $"refs/heads/{project.Branch}";
        string remoteRef = $"refs/remotes/{REMOTE_ORIGIN_NAME}/{project.Branch}";

        GitCommandResult localCheck = await _git.RunAsync(
            ["--git-dir", _vault.Paths.BareRepoPath, "show-ref", "--verify", "--quiet", localRef],
            cancellationToken: cancellationToken);
        if (!localCheck.IsSuccess)
        {
            (await _git.RunAsync(
                ["--git-dir", _vault.Paths.BareRepoPath, "branch", "--track", project.Branch, remoteRef],
                cancellationToken: cancellationToken))
                .EnsureSuccess($"创建本地跟踪分支 {project.Branch}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!); // SAFE: GetProjectWorktreePath 位于 worktrees/projects/ 子目录必有父目录。
        (await _git.RunAsync(
            ["--git-dir", _vault.Paths.BareRepoPath, "worktree", "add", worktreePath, project.Branch],
            cancellationToken: cancellationToken))
            .EnsureSuccess($"挂载工作树 {project.Branch}");

        return worktreePath;
    }

    private async Task<bool> CommitWorktreeDirectAsync(
        string worktreePath,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        (await _git.RunAsync(["-C", worktreePath, "add", "-A"], cancellationToken: cancellationToken))
            .EnsureSuccess("暂存工程上下文改动");

        GitCommandResult diffCached = await _git.RunAsync(
            ["-C", worktreePath, "diff", "--cached", "--quiet"],
            cancellationToken: cancellationToken);
        if (diffCached.ExitCode == 0)
        {
            return false;
        }

        (await _git.RunAsync(
            [
                "-C", worktreePath,
                "-c", $"user.name={GetCommitterName()}",
                "-c", $"user.email={DEFAULT_COMMITTER_EMAIL}",
                "commit", "-m", commitMessage,
            ],
            cancellationToken: cancellationToken))
            .EnsureSuccess("提交工程上下文改动");
        return true;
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
                    ? await File.ReadAllTextAsync(fullPath, Utf8NoBom, cancellationToken)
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
        SyncHealth.MissingLocalRepo
        or SyncHealth.InvalidRepo
        or SyncHealth.PendingInit
        or SyncHealth.ContextConflict
        or SyncHealth.RepoDiverged
        or SyncHealth.BranchMismatch
        or SyncHealth.MissingAnchor;

    private static bool IsPullBlockedHealth(SyncHealth health) => health is
        SyncHealth.MissingLocalRepo
        or SyncHealth.InvalidRepo
        or SyncHealth.PendingInit
        or SyncHealth.AlertIntercepted
        or SyncHealth.MissingAnchor
        or SyncHealth.BranchMismatch
        or SyncHealth.DirtyConflict
        or SyncHealth.RepoDiverged;

    private static bool HasAnchorChanged(RepoAnchor? anchor, RepoGitState localRepo, bool allowDirty) =>
        anchor is null
        || !string.Equals(anchor.CommitSha, localRepo.HeadSha, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(anchor.Branch, localRepo.Branch, StringComparison.Ordinal)
        || anchor.Dirty != (allowDirty && localRepo.IsDirty);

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
