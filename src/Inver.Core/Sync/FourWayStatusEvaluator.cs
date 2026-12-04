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

        (SyncHealth health, string summary, string action) = DetermineOutcome(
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

    private static (SyncHealth Health, string Summary, string Action) DetermineOutcome(
        ManagedProjectEntry project,
        RepoGitState localRepo,
        ContextGitState context,
        List<SyncAlert> alertsForThisDevice,
        bool isLocalOnlyMode)
    {
        if (!localRepo.DirectoryExists)
        {
            string cloneHint = string.IsNullOrWhiteSpace(project.RepoUrl)
                ? $"请先将代码仓库克隆至 {project.RelPath}"
                : $"可执行 inver project clone {project.RelPath} 按相对路径一键补克隆";
            return (SyncHealth.MissingLocalRepo, "本机尚未克隆该受管工程", cloneHint);
        }

        if (!localRepo.IsValidGitRepo)
        {
            string reason = string.IsNullOrWhiteSpace(localRepo.InvalidReason)
                ? "目录不是有效的 Git 仓库"
                : localRepo.InvalidReason;
            return (SyncHealth.InvalidRepo, reason, "请确认该目录已初始化 Git 仓库并至少包含一次提交");
        }

        if (!project.Initialized && !context.BranchExists && !context.RemoteBranchExists)
        {
            return (
                SyncHealth.PendingInit,
                "已纳管但尚未初始化工程上下文",
                "可选择 Init（体检问答初始化）、Import（导入已有目录）或 Blank（创建空白骨架）");
        }

        if (context.HasMergeConflict)
        {
            return (
                SyncHealth.ContextConflict,
                "工程上下文存在未解决的 Git 合并冲突",
                "请进入冲突视图选择保留本机、采用远端、手动合并或交由 Agent 协助合并");
        }

        if (alertsForThisDevice.Count > 0)
        {
            SyncAlert primaryAlert = alertsForThisDevice[0];
            return (
                SyncHealth.AlertIntercepted,
                $"存在 {alertsForThisDevice.Count} 条指向本机的未决同步告警：{primaryAlert.Message}",
                "请优先在本机补推代码或处理分叉，对齐后将自动消警");
        }

        RepoAnchor? anchor = context.Manifest?.Anchor;

        if (!isLocalOnlyMode
            && anchor is not null
            && localRepo.HasUpstream
            && localRepo.AnchorExistsInRemote == false
            && localRepo.AnchorExistsLocally == false)
        {
            return (
                SyncHealth.MissingAnchor,
                $"锚点提交 {anchor.ShortSha}（来源：{anchor.DeviceName}）在代码远端缺失，疑似源设备未执行 git push",
                "可写入跨机 Sync Alert 记账，待回到源设备补推代码后再对齐");
        }

        if (anchor is not null && !anchor.IsDetached && !localRepo.IsDetached
            && !string.Equals(anchor.Branch, localRepo.Branch, StringComparison.Ordinal))
        {
            return (
                SyncHealth.BranchMismatch,
                $"分支不一致（本机：{localRepo.Branch}，上下文锚点：{anchor.Branch}）",
                $"请先核对工作进度并将本机分支切换至 {anchor.Branch}，或确认在当前分支重新更新锚点");
        }

        bool repoDiverged = localRepo.HasUpstream && localRepo.AheadCount > 0 && localRepo.BehindCount > 0;
        if (repoDiverged)
        {
            return (
                SyncHealth.RepoDiverged,
                $"代码仓与远端分叉（领先 {localRepo.AheadCount} 提交，落后 {localRepo.BehindCount} 提交）",
                "请先手动合并/变基，或在 TUI 唤起 Agent 只读诊断风险与建议步骤");
        }

        bool hasRemoteUpdate = localRepo.BehindCount > 0 || context.BehindCount > 0
            || (!context.WorktreeExists && context.RemoteBranchExists);
        bool hasLocalContextWork = context.HasLocalChanges || context.AheadCount > 0;

        if (localRepo.IsDirty && hasRemoteUpdate)
        {
            return (
                SyncHealth.DirtyConflict,
                "本机代码存在未提交改动，且远端存在待拉取更新",
                "请先在代码仓库中 commit 或 stash 本地改动后再执行拉取");
        }

        bool contextDiverged = hasLocalContextWork && context.BehindCount > 0;
        if (contextDiverged)
        {
            return (
                SyncHealth.BothChanged,
                "本机与基准远端上下文均存在未同步改动",
                "请先执行 Pull 尝试自动合并上下文，如遇冲突可由 Agent 协助合并");
        }

        if (hasRemoteUpdate)
        {
            return (
                SyncHealth.NeedPull,
                BuildPullSummary(localRepo.BehindCount, context.BehindCount, !context.WorktreeExists && context.RemoteBranchExists),
                "可执行 inver pull 安全快进对齐代码与上下文");
        }

        bool anchorBehindHead = anchor is not null
            && !string.Equals(anchor.CommitSha, localRepo.HeadSha, StringComparison.OrdinalIgnoreCase);

        if (localRepo.IsDirty || localRepo.AheadCount > 0 || hasLocalContextWork || anchorBehindHead)
        {
            return (
                SyncHealth.NeedPush,
                BuildPushSummary(localRepo, context, anchorBehindHead, isLocalOnlyMode),
                BuildPushAction(localRepo, isLocalOnlyMode));
        }

        return (SyncHealth.Aligned, "代码与工程上下文已完全对齐", "可直接开始开发");
    }

    private static string BuildPullSummary(int repoBehind, int contextBehind, bool needCheckoutWorktree)
    {
        List<string> parts = [];
        if (repoBehind > 0)
        {
            parts.Add($"代码落后远端 {repoBehind} 提交");
        }

        if (needCheckoutWorktree)
        {
            parts.Add("本机尚未检出上下文工作树");
        }
        else if (contextBehind > 0)
        {
            parts.Add($"上下文落后基准远端 {contextBehind} 提交");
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

        if (context.HasLocalChanges)
        {
            parts.Add("本机上下文有未提交修改");
        }
        else if (!isLocalOnlyMode && context.AheadCount > 0)
        {
            parts.Add($"上下文领先基准远端 {context.AheadCount} 提交");
        }

        if (anchorBehindHead)
        {
            parts.Add("代码锚点需刷新至最新 HEAD");
        }

        return string.Join("；", parts);
    }

    private static string BuildPushAction(RepoGitState localRepo, bool isLocalOnlyMode)
    {
        if (localRepo.IsDirty)
        {
            return "请先在代码仓库执行 git commit，再执行 inver push";
        }

        if (localRepo.AheadCount > 0)
        {
            return "请先在代码仓库执行 git push，再执行 inver push 推送上下文";
        }

        return isLocalOnlyMode
            ? "可执行 inver push 创建本地上下文检查点快照"
            : "可执行 inver push 刷新锚点并推送工程上下文";
    }
}
