using Inver.Core.Domain;
using Inver.Core.Localization;

namespace Inver.Core.Sync;

/// <summary>
/// 将四方 Git 探测原始数据确定性地映射为统一的同步健康状态、多语言摘要与下一步建议动作。
/// </summary>
public static class FourWayStatusEvaluator
{
    /// <summary>
    /// 基于已采集的工程元信息、本地代码状态与上下文状态生成最终的 <see cref="FourWayStatus"/>。
    /// </summary>
    /// <param name="project">受管工程登记项。</param>
    /// <param name="localRepoPath">本机代码仓库绝对路径。</param>
    /// <param name="worktreePath">本机上下文工作树绝对路径。</param>
    /// <param name="localRepo">本机代码仓库探测快照。</param>
    /// <param name="context">工程上下文探测快照。</param>
    /// <param name="currentDeviceId">当前运行设备的唯一标识。</param>
    /// <param name="isLocalOnlyMode">是否运行在纯本地保密模式。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <param name="relocation">可选的本机待迁移探测状态。</param>
    /// <returns>评估后的完整四方状态。</returns>
    public static FourWayStatus Evaluate(
        ManagedProjectEntry project,
        string localRepoPath,
        string worktreePath,
        RepoGitState localRepo,
        ContextGitState context,
        string currentDeviceId,
        bool isLocalOnlyMode,
        ILocalizationService? localization = null,
        RelocationState? relocation = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(localRepo);
        ArgumentNullException.ThrowIfNull(context);

        ILocalizationService loc = localization ?? LocalizationService.Default;
        RelocationState effectiveRelocation = relocation ?? new RelocationState();

        List<SyncAlert> unresolvedAlerts = context.Manifest is null
            ? []
            : [.. context.Manifest.SyncAlerts.Where(alert => !alert.Resolved)];

        List<SyncAlert> alertsForThisDevice =
        [
            .. unresolvedAlerts.Where(alert =>
                string.Equals(alert.TargetDeviceId, currentDeviceId, StringComparison.OrdinalIgnoreCase)),
        ];

        int staleEvidenceCount = context.Manifest?.CountStaleEvidence() ?? 0;

        EvaluationSignals signals = BuildSignals(project, localRepo, context, effectiveRelocation, alertsForThisDevice, isLocalOnlyMode);
        (SyncHealth health, string summary, string action) = EvaluateSignals(
            signals,
            project,
            localRepo,
            context,
            effectiveRelocation,
            alertsForThisDevice,
            isLocalOnlyMode,
            loc);

        return new FourWayStatus
        {
            Project = project,
            LocalRepoPath = localRepoPath,
            WorktreePath = worktreePath,
            LocalRepo = localRepo,
            Context = context,
            Relocation = effectiveRelocation,
            Health = health,
            Summary = summary,
            RecommendedAction = action,
            ActiveAlertsForThisDevice = alertsForThisDevice,
            AllUnresolvedAlerts = unresolvedAlerts,
            StaleEvidenceCount = staleEvidenceCount,
        };
    }

    private static EvaluationSignals BuildSignals(
        ManagedProjectEntry project,
        RepoGitState localRepo,
        ContextGitState context,
        RelocationState relocation,
        List<SyncAlert> alertsForThisDevice,
        bool isLocalOnlyMode)
    {
        RepoAnchor? anchor = context.Manifest?.Anchor;
        bool needCheckoutWorktree = !context.WorktreeExists && context.RemoteBranchExists;
        bool needUnbornInitialCodeAlign = !isLocalOnlyMode
            && localRepo.IsValidGitRepo
            && localRepo.IsUnborn
            && anchor is { IsUnborn: false }
            && !string.IsNullOrWhiteSpace(anchor.CommitSha)
            && localRepo.AnchorExistsInRemote == true;
        bool hasRemoteCodeUpdate = localRepo.BehindCount > 0 || needUnbornInitialCodeAlign;
        bool hasRemoteUpdate = hasRemoteCodeUpdate || context.BehindCount > 0 || needCheckoutWorktree;
        bool hasLocalContextWork = context.HasLocalChanges || context.AheadCount > 0;
        bool anchorBehindHead = anchor is not null
            && (anchor.IsUnborn != localRepo.IsUnborn
                || (!anchor.IsUnborn
                    && !localRepo.IsUnborn
                    && !string.Equals(anchor.CommitSha, localRepo.HeadSha, StringComparison.OrdinalIgnoreCase)));
        bool hasLocalCodePending = !localRepo.IsUnborn
            && (localRepo.IsDirty || localRepo.AheadCount > 0 || localRepo.HasUnpushedHeadWithoutUpstream);

        // 零提交初态下若仅需拉取上下文文档而不动代码仓，不因未提交草稿触发脏冲突；若需对齐远端首次提交且本地有草稿，必须阻断。
        bool dirtyConflict = localRepo.IsUnborn
            ? localRepo.IsDirty && needUnbornInitialCodeAlign
            : localRepo.IsDirty && hasRemoteUpdate;

        return new EvaluationSignals
        {
            PendingRelocation = relocation.IsPending,
            MissingLocalRepo = !localRepo.DirectoryExists,
            InvalidRepo = !localRepo.IsValidGitRepo,
            PendingInit = !project.Initialized && !context.BranchExists && !context.RemoteBranchExists,
            HasMergeConflict = context.HasMergeConflict,
            HasDeviceAlert = alertsForThisDevice.Count > 0,
            MissingAnchor = !isLocalOnlyMode
                && anchor is not null
                && !anchor.IsUnborn
                && (localRepo.HasUpstream || !string.IsNullOrWhiteSpace(localRepo.OriginUrl))
                && localRepo.AnchorExistsInRemote == false
                && localRepo.AnchorExistsLocally == false,
            BranchMismatch = anchor is not null
                && !anchor.IsUnborn
                && !localRepo.IsUnborn
                && !anchor.IsDetached
                && !localRepo.IsDetached
                && !string.Equals(anchor.Branch, localRepo.Branch, StringComparison.Ordinal),
            RepoDiverged = !localRepo.IsUnborn && localRepo.HasUpstream && localRepo.AheadCount > 0 && localRepo.BehindCount > 0,
            DirtyConflict = dirtyConflict,
            ContextDiverged = hasLocalContextWork && context.BehindCount > 0,
            NeedPull = hasRemoteUpdate,
            NeedPush = hasLocalCodePending || hasLocalContextWork || anchorBehindHead,
            NeedCheckoutWorktree = needCheckoutWorktree,
            NeedUnbornInitialCodeAlign = needUnbornInitialCodeAlign,
            AnchorBehindHead = anchorBehindHead,
        };
    }

    private static (SyncHealth Health, string Summary, string Action) EvaluateSignals(
        EvaluationSignals signals,
        ManagedProjectEntry project,
        RepoGitState localRepo,
        ContextGitState context,
        RelocationState relocation,
        List<SyncAlert> alertsForThisDevice,
        bool isLocalOnlyMode,
        ILocalizationService loc)
    {
        RepoAnchor? anchor = context.Manifest?.Anchor;

        // 按阻塞严重程度自上而下匹配，确保最高优先级异常优先暴露。
        return signals switch
        {
            { PendingRelocation: true } => (
                SyncHealth.PendingRelocation,
                relocation.HasConflict
                    ? loc.Format("status.pending_relocation.conflict_summary", relocation.SourceRelPath ?? string.Empty, project.RelPath)
                    : loc.Format("status.pending_relocation.summary", relocation.SourceRelPath ?? string.Empty, project.RelPath),
                relocation.HasConflict
                    ? loc.Format("status.pending_relocation.conflict_action", relocation.SourceRelPath ?? string.Empty, project.RelPath)
                    : loc.GetString("status.pending_relocation.action")),

            { MissingLocalRepo: true } => (
                SyncHealth.MissingLocalRepo,
                loc.GetString("status.missing_local_repo.summary"),
                string.IsNullOrWhiteSpace(project.RepoUrl)
                    ? loc.Format("status.missing_local_repo.action_manual", project.RelPath)
                    : loc.Format("status.missing_local_repo.action_clone", project.RelPath)),

            { InvalidRepo: true } => (
                SyncHealth.InvalidRepo,
                string.IsNullOrWhiteSpace(localRepo.InvalidReason)
                    ? loc.GetString("status.invalid_repo.default_reason")
                    : localRepo.InvalidReason,
                loc.GetString("status.invalid_repo.action")),

            { PendingInit: true } => (
                SyncHealth.PendingInit,
                loc.GetString("status.pending_init.summary"),
                loc.GetString("status.pending_init.action")),

            { HasMergeConflict: true } => (
                SyncHealth.ContextConflict,
                loc.GetString("status.context_conflict.summary"),
                loc.GetString("status.context_conflict.action")),

            { HasDeviceAlert: true } => (
                SyncHealth.AlertIntercepted,
                loc.Format("status.alert_intercepted.summary", alertsForThisDevice.Count, alertsForThisDevice[0].Message),
                loc.GetString("status.alert_intercepted.action")),

            { MissingAnchor: true } => (
                SyncHealth.MissingAnchor,
                loc.Format("status.missing_anchor.summary", anchor?.ShortSha ?? string.Empty, anchor?.DeviceName ?? string.Empty),
                loc.GetString("status.missing_anchor.action")),

            { BranchMismatch: true } => (
                SyncHealth.BranchMismatch,
                loc.Format("status.branch_mismatch.summary", localRepo.Branch, anchor?.Branch ?? string.Empty),
                loc.Format("status.branch_mismatch.action", anchor?.Branch ?? string.Empty)),

            { RepoDiverged: true } => (
                SyncHealth.RepoDiverged,
                loc.Format("status.repo_diverged.summary", localRepo.AheadCount, localRepo.BehindCount),
                loc.GetString("status.repo_diverged.action")),

            { DirtyConflict: true } => (
                SyncHealth.DirtyConflict,
                loc.GetString("status.dirty_conflict.summary"),
                loc.GetString("status.dirty_conflict.action")),

            { ContextDiverged: true } => (
                SyncHealth.BothChanged,
                loc.GetString("status.both_changed.summary"),
                loc.GetString("status.both_changed.action")),

            { NeedPull: true } => (
                SyncHealth.NeedPull,
                BuildPullSummary(localRepo.BehindCount, context.BehindCount, signals.NeedCheckoutWorktree, signals.NeedUnbornInitialCodeAlign, loc),
                loc.GetString("status.need_pull.action")),

            { NeedPush: true } => (
                SyncHealth.NeedPush,
                BuildPushSummary(localRepo, context, signals.AnchorBehindHead, isLocalOnlyMode, loc),
                BuildPushAction(localRepo, isLocalOnlyMode, loc)),

            _ => (
                SyncHealth.Aligned,
                localRepo.IsUnborn
                    ? loc.GetString("status.aligned.unborn_summary")
                    : loc.GetString("status.aligned.summary"),
                loc.GetString("status.aligned.action")),
        };
    }

    private static string BuildPullSummary(
        int repoBehind,
        int contextBehind,
        bool needCheckoutWorktree,
        bool needUnbornInitialCodeAlign,
        ILocalizationService loc)
    {
        List<string> parts = [];
        if (needUnbornInitialCodeAlign)
        {
            parts.Add(loc.GetString("status.part.repo_unborn_align"));
        }
        else if (repoBehind > 0)
        {
            parts.Add(loc.Format("status.part.repo_behind", repoBehind));
        }

        string? contextPart = (needCheckoutWorktree, contextBehind > 0) switch
        {
            (true, _) => loc.GetString("status.part.checkout_worktree"),
            (false, true) => loc.Format("status.part.context_behind", contextBehind),
            _ => null,
        };
        if (contextPart is not null)
        {
            parts.Add(contextPart);
        }

        return string.Join(loc.GetString("common.list_separator"), parts);
    }

    private static string BuildPushSummary(
        RepoGitState localRepo,
        ContextGitState context,
        bool anchorBehindHead,
        bool isLocalOnlyMode,
        ILocalizationService loc)
    {
        List<string> parts = [];
        if (!localRepo.IsUnborn && localRepo.IsDirty)
        {
            parts.Add(loc.GetString("status.part.repo_dirty"));
        }

        if (!localRepo.IsUnborn && localRepo.AheadCount > 0)
        {
            parts.Add(loc.Format("status.part.repo_ahead", localRepo.AheadCount));
        }
        else if (!localRepo.IsUnborn && localRepo.HasUnpushedHeadWithoutUpstream)
        {
            parts.Add(localRepo.UpstreamTracksDifferentBranch && !string.IsNullOrWhiteSpace(localRepo.UpstreamRef)
                ? loc.Format("status.part.repo_unpushed_different_upstream", localRepo.UpstreamRef, localRepo.Branch)
                : loc.GetString("status.part.repo_unpushed_no_upstream"));
        }

        string? contextPart = (context.HasLocalChanges, !isLocalOnlyMode && context.AheadCount > 0) switch
        {
            (true, _) => loc.GetString("status.part.context_dirty"),
            (false, true) => loc.Format("status.part.context_ahead", context.AheadCount),
            _ => null,
        };
        if (contextPart is not null)
        {
            parts.Add(contextPart);
        }

        if (anchorBehindHead)
        {
            parts.Add(loc.GetString("status.part.anchor_behind"));
        }

        return string.Join(loc.GetString("common.list_separator"), parts);
    }

    private static string BuildPushAction(RepoGitState localRepo, bool isLocalOnlyMode, ILocalizationService loc)
    {
        if (localRepo.IsUnborn)
        {
            return isLocalOnlyMode
                ? loc.GetString("status.push_action.local_checkpoint")
                : loc.GetString("status.push_action.push_context");
        }

        return (localRepo.IsDirty, localRepo.AheadCount > 0 || localRepo.HasUnpushedHeadWithoutUpstream, isLocalOnlyMode) switch
        {
            (true, _, _) => loc.GetString("status.push_action.commit"),
            (false, true, _) => loc.GetString("status.push_action.push_code"),
            (false, false, true) => loc.GetString("status.push_action.local_checkpoint"),
            (false, false, false) => loc.GetString("status.push_action.push_context"),
        };
    }

    private readonly struct EvaluationSignals
    {
        public bool PendingRelocation { get; init; }

        public bool MissingLocalRepo { get; init; }

        public bool InvalidRepo { get; init; }

        public bool PendingInit { get; init; }

        public bool HasMergeConflict { get; init; }

        public bool HasDeviceAlert { get; init; }

        public bool MissingAnchor { get; init; }

        public bool BranchMismatch { get; init; }

        public bool RepoDiverged { get; init; }

        public bool DirtyConflict { get; init; }

        public bool ContextDiverged { get; init; }

        public bool NeedPull { get; init; }

        public bool NeedPush { get; init; }

        public bool NeedCheckoutWorktree { get; init; }

        public bool NeedUnbornInitialCodeAlign { get; init; }

        public bool AnchorBehindHead { get; init; }
    }
}
