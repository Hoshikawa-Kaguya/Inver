using Inver.Core.Domain;

namespace Inver.Core.Sync;

/// <summary>
/// 将四方 Git 探测原始数据确定性地映射为统一的同步健康状态、摘要与下一步建议动作。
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
    /// <returns>评估后的完整四方状态。</returns>
    public static FourWayStatus Evaluate(
        ManagedProjectEntry project,
        string localRepoPath,
        string worktreePath,
        RepoGitState localRepo,
        ContextGitState context,
        string currentDeviceId,
        bool isLocalOnlyMode)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(localRepo);
        ArgumentNullException.ThrowIfNull(context);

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
            isLocalOnlyMode);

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
        bool isLocalOnlyMode)
    {
        RepoAnchor? anchor = context.Manifest?.Anchor;

        // 按阻塞严重程度自上而下匹配，确保最高优先级异常优先暴露。
        return signals switch
        {
            { MissingLocalRepo: true } => (
                SyncHealth.MissingLocalRepo,
                "本机尚未克隆该受管工程",
                string.IsNullOrWhiteSpace(project.RepoUrl)
                    ? $"请先将代码仓库克隆至 {project.RelPath}"
                    : $"可执行 inver project clone {project.RelPath} 按相对路径一键补克隆"),

            { InvalidRepo: true } => (
                SyncHealth.InvalidRepo,
                string.IsNullOrWhiteSpace(localRepo.InvalidReason)
                    ? "目录不是有效的 Git 仓库"
                    : localRepo.InvalidReason,
                "请确认该目录已初始化 Git 仓库并至少包含一次提交"),

            { PendingInit: true } => (
                SyncHealth.PendingInit,
                "已纳管但尚未初始化工程上下文",
                "可选择 Init（体检问答初始化）、Import（导入已有目录）或 Blank（创建空白骨架）"),

            { HasMergeConflict: true } => (
                SyncHealth.ContextConflict,
                "工程上下文存在未解决的 Git 合并冲突",
                "请进入冲突视图选择保留本机、采用远端、手动合并或交由 Agent 协助合并"),

            { HasDeviceAlert: true } => (
                SyncHealth.AlertIntercepted,
                $"存在 {alertsForThisDevice.Count} 条指向本机的未决同步告警：{alertsForThisDevice[0].Message}",
                "请优先在本机补推代码或处理分叉，对齐后将自动消警"),

            { MissingAnchor: true } => (
                SyncHealth.MissingAnchor,
                $"锚点提交 {anchor?.ShortSha}（来源：{anchor?.DeviceName}）在代码远端缺失，疑似源设备未执行 git push",
                "可写入跨机 Sync Alert 记账，待回到源设备补推代码后再对齐"),

            { BranchMismatch: true } => (
                SyncHealth.BranchMismatch,
                $"分支不一致（本机：{localRepo.Branch}，上下文锚点：{anchor?.Branch}）",
                $"请先核对工作进度并将本机分支切换至 {anchor?.Branch}，或确认在当前分支重新更新锚点"),

            { RepoDiverged: true } => (
                SyncHealth.RepoDiverged,
                $"代码仓与远端分叉（领先 {localRepo.AheadCount} 提交，落后 {localRepo.BehindCount} 提交）",
                "请先手动合并/变基，或在 TUI 唤起 Agent 只读诊断风险与建议步骤"),

            { DirtyConflict: true } => (
                SyncHealth.DirtyConflict,
                "本机代码存在未提交改动，且远端存在待拉取更新",
                "请先在代码仓库中 commit 或 stash 本地改动后再执行拉取"),

            { ContextDiverged: true } => (
                SyncHealth.BothChanged,
                "本机与基准远端上下文均存在未同步改动",
                "请先执行 Pull 尝试自动合并上下文，如遇冲突可由 Agent 协助合并"),

            { NeedPull: true } => (
                SyncHealth.NeedPull,
                BuildPullSummary(localRepo.BehindCount, context.BehindCount, signals.NeedCheckoutWorktree),
                "可执行 inver pull 安全快进对齐代码与上下文"),

            { NeedPush: true } => (
                SyncHealth.NeedPush,
                BuildPushSummary(localRepo, context, signals.AnchorBehindHead, isLocalOnlyMode),
                BuildPushAction(localRepo, isLocalOnlyMode)),

            _ => (SyncHealth.Aligned, "代码与工程上下文已完全对齐", "可直接开始开发"),
        };
    }

    private static string BuildPullSummary(int repoBehind, int contextBehind, bool needCheckoutWorktree)
    {
        List<string> parts = [];
        if (repoBehind > 0)
        {
            parts.Add($"代码落后远端 {repoBehind} 提交");
        }

        string? contextPart = (needCheckoutWorktree, contextBehind > 0) switch
        {
            (true, _) => "本机尚未检出上下文工作树",
            (false, true) => $"上下文落后基准远端 {contextBehind} 提交",
            _ => null,
        };
        if (contextPart is not null)
        {
            parts.Add(contextPart);
        }

        return string.Join("；", parts);
    }

    private static string BuildPushSummary(
        RepoGitState localRepo,
        ContextGitState context,
        bool anchorBehindHead,
        bool isLocalOnlyMode)
    {
        List<string> parts = [];
        if (localRepo.IsDirty)
        {
            parts.Add("本机代码有未提交改动");
        }

        if (localRepo.AheadCount > 0)
        {
            parts.Add($"代码领先远端 {localRepo.AheadCount} 提交（未 push）");
        }

        string? contextPart = (context.HasLocalChanges, !isLocalOnlyMode && context.AheadCount > 0) switch
        {
            (true, _) => "本机上下文有未提交修改",
            (false, true) => $"上下文领先基准远端 {context.AheadCount} 提交",
            _ => null,
        };
        if (contextPart is not null)
        {
            parts.Add(contextPart);
        }

        if (anchorBehindHead)
        {
            parts.Add("代码锚点需刷新至最新 HEAD");
        }

        return string.Join("；", parts);
    }

    private static string BuildPushAction(RepoGitState localRepo, bool isLocalOnlyMode)
    {
        return (localRepo.IsDirty, localRepo.AheadCount > 0, isLocalOnlyMode) switch
        {
            (true, _, _) => "请先在代码仓库执行 git commit，再执行 inver push",
            (false, true, _) => "请先在代码仓库执行 git push，再执行 inver push 推送上下文",
            (false, false, true) => "可执行 inver push 创建本地上下文检查点快照",
            (false, false, false) => "可执行 inver push 刷新锚点并推送工程上下文",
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
