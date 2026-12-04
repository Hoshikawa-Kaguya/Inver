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
    /// <param name="localizer">可选本地化器；未提供时使用 <see cref="InverLocalizer.Current"/>。</param>
    /// <returns>评估后的完整四方状态。</returns>
    public static FourWayStatus Evaluate(
        ManagedProjectEntry project,
        string localRepoPath,
        string worktreePath,
        RepoGitState localRepo,
        ContextGitState context,
        string currentDeviceId,
        bool isLocalOnlyMode,
        InverLocalizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(localRepo);
        ArgumentNullException.ThrowIfNull(context);

        InverLocalizer loc = localizer ?? InverLocalizer.Current;

        List<SyncAlert> unresolvedAlerts = context.Manifest is null
            ? []
            : [.. context.Manifest.SyncAlerts.Where(alert => !alert.Resolved)];

        List<SyncAlert> alertsForThisDevice =
        [
            .. unresolvedAlerts.Where(alert =>
                string.Equals(alert.TargetDeviceId, currentDeviceId, StringComparison.OrdinalIgnoreCase)),
        ];

        int staleEvidenceCount = context.Manifest?.CountStaleEvidence() ?? 0;

        EvaluationSignals signals = BuildSignals(project, localRepo, context, alertsForThisDevice, isLocalOnlyMode);
        (SyncHealth health, string summary, string action) = EvaluateSignals(
            signals,
            project,
            localRepo,
            context,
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
        List<SyncAlert> alertsForThisDevice,
        bool isLocalOnlyMode)
    {
        RepoAnchor? anchor = context.Manifest?.Anchor;
        bool needCheckoutWorktree = !context.WorktreeExists && context.RemoteBranchExists;
        bool hasRemoteUpdate = localRepo.BehindCount > 0 || context.BehindCount > 0 || needCheckoutWorktree;
        bool hasLocalContextWork = context.HasLocalChanges || context.AheadCount > 0;
        bool anchorBehindHead = anchor is not null
            && !string.Equals(anchor.CommitSha, localRepo.HeadSha, StringComparison.OrdinalIgnoreCase);

        return new EvaluationSignals
        {
            MissingLocalRepo = !localRepo.DirectoryExists,
            InvalidRepo = !localRepo.IsValidGitRepo,
            PendingInit = !project.Initialized && !context.BranchExists && !context.RemoteBranchExists,
            HasMergeConflict = context.HasMergeConflict,
            HasDeviceAlert = alertsForThisDevice.Count > 0,
            MissingAnchor = !isLocalOnlyMode
                && anchor is not null
                && localRepo.HasUpstream
                && localRepo.AnchorExistsInRemote == false
                && localRepo.AnchorExistsLocally == false,
            BranchMismatch = anchor is not null
                && !anchor.IsDetached
                && !localRepo.IsDetached
                && !string.Equals(anchor.Branch, localRepo.Branch, StringComparison.Ordinal),
            RepoDiverged = localRepo.HasUpstream && localRepo.AheadCount > 0 && localRepo.BehindCount > 0,
            DirtyConflict = localRepo.IsDirty && hasRemoteUpdate,
            ContextDiverged = hasLocalContextWork && context.BehindCount > 0,
            NeedPull = hasRemoteUpdate,
            NeedPush = localRepo.IsDirty || localRepo.AheadCount > 0 || hasLocalContextWork || anchorBehindHead,
            NeedCheckoutWorktree = needCheckoutWorktree,
            AnchorBehindHead = anchorBehindHead,
        };
    }

    private static (SyncHealth Health, string Summary, string Action) EvaluateSignals(
        EvaluationSignals signals,
        ManagedProjectEntry project,
        RepoGitState localRepo,
        ContextGitState context,
        List<SyncAlert> alertsForThisDevice,
        bool isLocalOnlyMode,
        InverLocalizer loc)
    {
        RepoAnchor? anchor = context.Manifest?.Anchor;

        // 按阻塞严重程度自上而下匹配，确保最高优先级异常优先暴露。
        return signals switch
        {
            { MissingLocalRepo: true } => (
                SyncHealth.MissingLocalRepo,
                loc.Get("status.missing_local_repo.summary"),
                string.IsNullOrWhiteSpace(project.RepoUrl)
                    ? loc.Format("status.missing_local_repo.action_manual", project.RelPath)
                    : loc.Format("status.missing_local_repo.action_clone", project.RelPath)),

            { InvalidRepo: true } => (
                SyncHealth.InvalidRepo,
                string.IsNullOrWhiteSpace(localRepo.InvalidReason)
                    ? loc.Get("status.invalid_repo.default_reason")
                    : localRepo.InvalidReason,
                loc.Get("status.invalid_repo.action")),

            { PendingInit: true } => (
                SyncHealth.PendingInit,
                loc.Get("status.pending_init.summary"),
                loc.Get("status.pending_init.action")),

            { HasMergeConflict: true } => (
                SyncHealth.ContextConflict,
                loc.Get("status.context_conflict.summary"),
                loc.Get("status.context_conflict.action")),

            { HasDeviceAlert: true } => (
                SyncHealth.AlertIntercepted,
                loc.Format("status.alert_intercepted.summary", alertsForThisDevice.Count, alertsForThisDevice[0].Message),
                loc.Get("status.alert_intercepted.action")),

            { MissingAnchor: true } => (
                SyncHealth.MissingAnchor,
                loc.Format("status.missing_anchor.summary", anchor?.ShortSha ?? string.Empty, anchor?.DeviceName ?? string.Empty),
                loc.Get("status.missing_anchor.action")),

            { BranchMismatch: true } => (
                SyncHealth.BranchMismatch,
                loc.Format("status.branch_mismatch.summary", localRepo.Branch, anchor?.Branch ?? string.Empty),
                loc.Format("status.branch_mismatch.action", anchor?.Branch ?? string.Empty)),

            { RepoDiverged: true } => (
                SyncHealth.RepoDiverged,
                loc.Format("status.repo_diverged.summary", localRepo.AheadCount, localRepo.BehindCount),
                loc.Get("status.repo_diverged.action")),

            { DirtyConflict: true } => (
                SyncHealth.DirtyConflict,
                loc.Get("status.dirty_conflict.summary"),
                loc.Get("status.dirty_conflict.action")),

            { ContextDiverged: true } => (
                SyncHealth.BothChanged,
                loc.Get("status.both_changed.summary"),
                loc.Get("status.both_changed.action")),

            { NeedPull: true } => (
                SyncHealth.NeedPull,
                BuildPullSummary(localRepo.BehindCount, context.BehindCount, signals.NeedCheckoutWorktree, loc),
                loc.Get("status.need_pull.action")),

            { NeedPush: true } => (
                SyncHealth.NeedPush,
                BuildPushSummary(localRepo, context, signals.AnchorBehindHead, isLocalOnlyMode, loc),
                BuildPushAction(localRepo, isLocalOnlyMode, loc)),

            _ => (
                SyncHealth.Aligned,
                loc.Get("status.aligned.summary"),
                loc.Get("status.aligned.action")),
        };
    }

    private static string BuildPullSummary(
        int repoBehind,
        int contextBehind,
        bool needCheckoutWorktree,
        InverLocalizer loc)
    {
        List<string> parts = [];
        if (repoBehind > 0)
        {
            parts.Add(loc.Format("status.part.repo_behind", repoBehind));
        }

        string? contextPart = (needCheckoutWorktree, contextBehind > 0) switch
        {
            (true, _) => loc.Get("status.part.checkout_worktree"),
            (false, true) => loc.Format("status.part.context_behind", contextBehind),
            _ => null,
        };
        if (contextPart is not null)
        {
            parts.Add(contextPart);
        }

        string separator = loc.Language == ResolvedLanguage.ZhCn ? "；" : "; ";
        return string.Join(separator, parts);
    }

    private static string BuildPushSummary(
        RepoGitState localRepo,
        ContextGitState context,
        bool anchorBehindHead,
        bool isLocalOnlyMode,
        InverLocalizer loc)
    {
        List<string> parts = [];
        if (localRepo.IsDirty)
        {
            parts.Add(loc.Get("status.part.repo_dirty"));
        }

        if (localRepo.AheadCount > 0)
        {
            parts.Add(loc.Format("status.part.repo_ahead", localRepo.AheadCount));
        }

        string? contextPart = (context.HasLocalChanges, !isLocalOnlyMode && context.AheadCount > 0) switch
        {
            (true, _) => loc.Get("status.part.context_dirty"),
            (false, true) => loc.Format("status.part.context_ahead", context.AheadCount),
            _ => null,
        };
        if (contextPart is not null)
        {
            parts.Add(contextPart);
        }

        if (anchorBehindHead)
        {
            parts.Add(loc.Get("status.part.anchor_behind"));
        }

        string separator = loc.Language == ResolvedLanguage.ZhCn ? "；" : "; ";
        return string.Join(separator, parts);
    }

    private static string BuildPushAction(RepoGitState localRepo, bool isLocalOnlyMode, InverLocalizer loc)
    {
        return (localRepo.IsDirty, localRepo.AheadCount > 0, isLocalOnlyMode) switch
        {
            (true, _, _) => loc.Get("status.push_action.commit"),
            (false, true, _) => loc.Get("status.push_action.push_code"),
            (false, false, true) => loc.Get("status.push_action.local_checkpoint"),
            (false, false, false) => loc.Get("status.push_action.push_context"),
        };
    }

    private readonly struct EvaluationSignals
    {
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

        public bool AnchorBehindHead { get; init; }
    }
}
