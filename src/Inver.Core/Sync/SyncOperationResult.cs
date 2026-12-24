using Inver.Core.Domain;
using Inver.Core.Paths;
using Inver.Core.Security;

namespace Inver.Core.Sync;

/// <summary>
/// 推送工程上下文时的可控选项与逃生开关。
/// </summary>
public sealed class PushOptions
{
    /// <summary>
    /// 极端中途换机时是否允许在代码仓库存在未提交改动的前提下推送（将在锚点中标记 <c>dirty=true</c>）。
    /// </summary>
    public bool AllowDirty { get; set; }

    /// <summary>
    /// 当代码仓库领先上游尚未推送时，是否经用户明确授权先代执行 <c>git push</c> 代码仓。
    /// </summary>
    public bool PushCodeRepo { get; set; }

    /// <summary>
    /// 是否临时忽略归属已关闭阶段的过期活跃证据提醒。
    /// </summary>
    public bool IgnoreStaleEvidence { get; set; }

    /// <summary>
    /// 当本机代码分支与上下文锚点分支不一致时，是否经开发者明确确认将锚点切换至当前分支并继续推送。
    /// </summary>
    public bool AllowBranchSwitch { get; set; }

    /// <summary>
    /// 可选的自定义上下文提交说明。
    /// </summary>
    public string? CommitMessage { get; set; }
}

/// <summary>
/// 拉取工程上下文与对齐代码时的选项。
/// </summary>
public sealed class PullOptions
{
    /// <summary>
    /// 是否跳过代码仓库的 <c>git pull --ff-only</c>，仅同步工程上下文。
    /// </summary>
    public bool SkipCodePull { get; set; }

    /// <summary>
    /// 当跳过代码仓库拉取（<see cref="SkipCodePull"/> 为 <c>true</c>）且本机分支与锚点分支不一致时，是否允许继续拉取工程上下文。
    /// </summary>
    public bool AllowBranchMismatch { get; set; }

    /// <summary>
    /// 若本次拉取触发本机目录迁移并在中止回滚时遇到原位同名新文件，用于决定覆盖或跳过的交互回调。
    /// </summary>
    public Func<RollbackConflictContext, CancellationToken, ValueTask<RollbackConflictDecision>>? ResolveRelocationRollbackConflictAsync { get; set; }
}

/// <summary>
/// 智能双向同步的组合选项。
/// </summary>
public sealed class SyncOptions
{
    /// <summary>
    /// 推送阶段选项。
    /// </summary>
    public PushOptions Push { get; set; } = new();

    /// <summary>
    /// 拉取阶段选项。
    /// </summary>
    public PullOptions Pull { get; set; } = new();
}

/// <summary>
/// 单次 Pull / Push / Sync / Alert 操作的结构化执行结果。
/// </summary>
public sealed class SyncOperationResult
{
    /// <summary>
    /// 目标受管工程注册项。
    /// </summary>
    public ManagedProjectEntry Project { get; set; } = new();

    /// <summary>
    /// 操作最终结果分类。
    /// </summary>
    public SyncOutcome Outcome { get; set; }

    /// <summary>
    /// 操作执行前或完成后评估的四方健康状态。
    /// </summary>
    public SyncHealth Health { get; set; }

    /// <summary>
    /// 面向开发者的中文结果说明。
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// 当发生阻断或冲突时的建议下一步操作。
    /// </summary>
    public string? NextStepHint { get; set; }

    /// <summary>
    /// 若因明文凭据防泄漏被阻断，包含全部脱敏命中详情。
    /// </summary>
    public IReadOnlyList<SecretLeakFinding> LeakFindings { get; set; } = [];

    /// <summary>
    /// 若发生上下文三方合并冲突，包含全部冲突文件的三方内容。
    /// </summary>
    public IReadOnlyList<ContextConflictFile> ConflictFiles { get; set; } = [];

    /// <summary>
    /// 本次操作顺带自动消警的跨机同步告警 ID 列表。
    /// </summary>
    public IReadOnlyList<string> ResolvedAlertIds { get; set; } = [];

    /// <summary>
    /// 拉取后本机凭据静默解密回调的执行结果（若触发）。
    /// </summary>
    public SecretSyncHookResult? SecretHookResult { get; set; }

    /// <summary>
    /// 若本次同步顺带执行了本机目录迁移，记录迁移与潜在回滚详情。
    /// </summary>
    public DirectoryMoveResult? RelocationMoveResult { get; set; }

    /// <summary>
    /// 指示本次操作是否成功落地（不含阻断、冲突与失败）。
    /// </summary>
    public bool IsSuccess => Outcome is
        SyncOutcome.UpToDate
        or SyncOutcome.Pulled
        or SyncOutcome.Pushed
        or SyncOutcome.Merged
        or SyncOutcome.AlertRecorded
        or SyncOutcome.Relocated
        or SyncOutcome.Skipped;
}

/// <summary>
/// 同步操作的终态分类。
/// </summary>
public enum SyncOutcome
{
    /// <summary>
    /// 本机与远端已完全一致，无需变更。
    /// </summary>
    UpToDate,

    /// <summary>
    /// 成功拉取并快进对齐了代码或上下文。
    /// </summary>
    Pulled,

    /// <summary>
    /// 成功刷新锚点并提交推送了工程上下文（纯本地模式下为本地检查点提交）。
    /// </summary>
    Pushed,

    /// <summary>
    /// 成功完成了双向上下文无冲突合并或合并后推送。
    /// </summary>
    Merged,

    /// <summary>
    /// 已将本机受管工程目录迁移至最新相对路径。
    /// </summary>
    Relocated,

    /// <summary>
    /// 批量同步中已安全跳过该工程（例如本机尚未克隆且不主动拉取）。
    /// </summary>
    Skipped,

    /// <summary>
    /// 已向共享上下文写入跨机同步告警并推送至基准远端。
    /// </summary>
    AlertRecorded,

    /// <summary>
    /// 命中前置安全护栏（脏工作区、未推代码、漏推锚点、明文泄漏、过期证据或告警拦截）已阻断。
    /// </summary>
    Blocked,

    /// <summary>
    /// 上下文文档发生行级三方冲突，等待用户或 Agent 介入解决。
    /// </summary>
    Conflict,

    /// <summary>
    /// 底层执行失败（如网络异常或命令失败）。
    /// </summary>
    Failed,
}

/// <summary>
/// 单个发生三方合并冲突的上下文文档详情（提供共同祖先、本机与远端三版本内容）。
/// </summary>
public sealed class ContextConflictFile
{
    /// <summary>
    /// 相对工程上下文根目录的 POSIX 文件路径。
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>
    /// 共同祖先版本（Git stage 1）；双侧新增同名文件时为 <c>null</c>。
    /// </summary>
    public string? BaseContent { get; set; }

    /// <summary>
    /// 本机当前版本（Git stage 2）；本机删除时为 <c>null</c>。
    /// </summary>
    public string? OursContent { get; set; }

    /// <summary>
    /// 基准远端版本（Git stage 3）；远端删除时为 <c>null</c>。
    /// </summary>
    public string? TheirsContent { get; set; }

    /// <summary>
    /// 工作树磁盘上当前含冲突标记的文件文本。
    /// </summary>
    public string CurrentWorkingContent { get; set; } = string.Empty;
}

/// <summary>
/// 解决单个上下文合并冲突文件的策略。
/// </summary>
public enum ConflictResolutionStrategy
{
    /// <summary>
    /// 保留本机版本。
    /// </summary>
    UseOurs,

    /// <summary>
    /// 采用基准远端版本。
    /// </summary>
    UseTheirs,

    /// <summary>
    /// 写入人工或 Agent 语义合并后的最终文本内容。
    /// </summary>
    UseMergedContent,
}
