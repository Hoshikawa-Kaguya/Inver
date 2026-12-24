using Inver.Core.Domain;

namespace Inver.Core.Sync;

/// <summary>
/// 单个受管工程的四方同步状态完整快照（本机代码、代码远端、本机上下文、基准远端）。
/// </summary>
public sealed class FourWayStatus
{
    /// <summary>
    /// 对应的受管工程注册项。
    /// </summary>
    public ManagedProjectEntry Project { get; set; } = new();

    /// <summary>
    /// 本机代码仓库绝对路径。
    /// </summary>
    public string LocalRepoPath { get; set; } = string.Empty;

    /// <summary>
    /// 本机工程上下文工作树绝对路径。
    /// </summary>
    public string WorktreePath { get; set; } = string.Empty;

    /// <summary>
    /// 本机代码仓库与代码远端的探测结果。
    /// </summary>
    public RepoGitState LocalRepo { get; set; } = new();

    /// <summary>
    /// 本机工程上下文与基准远端分支的探测结果。
    /// </summary>
    public ContextGitState Context { get; set; } = new();

    /// <summary>
    /// 跨设备工程迁移的本机检测状态（若存在待迁移旧目录或新旧路径并存冲突）。
    /// </summary>
    public RelocationState Relocation { get; set; } = new();

    /// <summary>
    /// 综合评估后的同步健康状态。
    /// </summary>
    public SyncHealth Health { get; set; }

    /// <summary>
    /// 一句话状态摘要。
    /// </summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// 给开发者的下一步建议动作。
    /// </summary>
    public string RecommendedAction { get; set; } = string.Empty;

    /// <summary>
    /// 指向当前设备、尚未解决的同步告警列表。
    /// </summary>
    public IReadOnlyList<SyncAlert> ActiveAlertsForThisDevice { get; set; } = [];

    /// <summary>
    /// 当前工程所有尚未解决的同步告警列表。
    /// </summary>
    public IReadOnlyList<SyncAlert> AllUnresolvedAlerts { get; set; } = [];

    /// <summary>
    /// 归属已关闭阶段、尚未清理或降级的过期活跃证据文件数。
    /// </summary>
    public int StaleEvidenceCount { get; set; }
}

/// <summary>
/// 受管工程本机代码仓库及其上游代码远端的 Git 状态快照。
/// </summary>
public sealed class RepoGitState
{
    /// <summary>
    /// 本机工程目录是否存在。
    /// </summary>
    public bool DirectoryExists { get; set; }

    /// <summary>
    /// 目录是否为有效的 Git 仓库（包含已 <c>git init</c> 但尚无提交的零提交仓库）。
    /// </summary>
    public bool IsValidGitRepo { get; set; }

    /// <summary>
    /// 指示该仓库是否处于已 <c>git init</c> 但尚无任何提交的零提交初态（Unborn HEAD）。
    /// </summary>
    public bool IsUnborn { get; set; }

    /// <summary>
    /// 非有效 Git 仓库时的诊断原因。
    /// </summary>
    public string? InvalidReason { get; set; }

    /// <summary>
    /// 当前检出的分支名；分离头指针时为 <c>(detached)</c>。
    /// </summary>
    public string Branch { get; set; } = string.Empty;

    /// <summary>
    /// 指示是否处于分离头指针状态。
    /// </summary>
    public bool IsDetached { get; set; }

    /// <summary>
    /// 当前 HEAD 的完整提交 SHA。
    /// </summary>
    public string HeadSha { get; set; } = string.Empty;

    /// <summary>
    /// 当前 HEAD 的短提交 SHA。
    /// </summary>
    public string ShortSha { get; set; } = string.Empty;

    /// <summary>
    /// 当前 HEAD 的 Committer UTC 时间。
    /// </summary>
    public DateTimeOffset? HeadCommitTimeUtc { get; set; }

    /// <summary>
    /// 当前 HEAD 的提交标题。
    /// </summary>
    public string HeadSubject { get; set; } = string.Empty;

    /// <summary>
    /// 代码仓库 <c>origin</c> 远端地址（若存在）。
    /// </summary>
    public string? OriginUrl { get; set; }

    /// <summary>
    /// 当前分支是否配置了上游跟踪分支。
    /// </summary>
    public bool HasUpstream { get; set; }

    /// <summary>
    /// 上游跟踪分支引用名（例如 <c>origin/main</c>）。
    /// </summary>
    public string? UpstreamRef { get; set; }

    /// <summary>
    /// 指示当前分支配置的上游跟踪分支指向异名远端分支（例如新分支跟踪 <c>origin/main</c>），不应视为当前分支自身的同名上游。
    /// </summary>
    public bool UpstreamTracksDifferentBranch { get; set; }

    /// <summary>
    /// 本机代码领先上游跟踪分支的提交数（尚未 push）。
    /// </summary>
    public int AheadCount { get; set; }

    /// <summary>
    /// 本机代码落后上游跟踪分支的提交数（可 pull）。
    /// </summary>
    public int BehindCount { get; set; }

    /// <summary>
    /// 指示本机代码仓已有提交且配置了 <c>origin</c>，但当前分支尚无上游跟踪分支且远端尚未包含当前 HEAD 提交。
    /// </summary>
    public bool HasUnpushedHeadWithoutUpstream { get; set; }

    /// <summary>
    /// 工作区是否存在未提交改动（含暂存区、工作树修改或未跟踪文件）。
    /// </summary>
    public bool IsDirty => StagedCount > 0 || UnstagedCount > 0 || UntrackedCount > 0;

    /// <summary>
    /// 暂存区变更文件数。
    /// </summary>
    public int StagedCount { get; set; }

    /// <summary>
    /// 工作区未暂存变更文件数。
    /// </summary>
    public int UnstagedCount { get; set; }

    /// <summary>
    /// 未跟踪文件数。
    /// </summary>
    public int UntrackedCount { get; set; }

    /// <summary>
    /// 上下文锚点提交在代码远端跟踪分支中是否可达；无锚点或无远端引用时为 <c>null</c>。
    /// </summary>
    public bool? AnchorExistsInRemote { get; set; }

    /// <summary>
    /// 上下文锚点提交在本机仓库对象库中是否存在；无锚点时为 <c>null</c>。
    /// </summary>
    public bool? AnchorExistsLocally { get; set; }
}

/// <summary>
/// 本机工程上下文工作树及其基准远端孤儿分支的状态快照。
/// </summary>
public sealed class ContextGitState
{
    /// <summary>
    /// 本机是否已挂载该工程的工作树目录。
    /// </summary>
    public bool WorktreeExists { get; set; }

    /// <summary>
    /// 基准库中是否存在对应的本地或远端孤儿分支。
    /// </summary>
    public bool BranchExists { get; set; }

    /// <summary>
    /// 基准远端是否存在对应的孤儿分支。
    /// </summary>
    public bool RemoteBranchExists { get; set; }

    /// <summary>
    /// 已读取的工程清单；工作树不存在或清单缺失时为 <c>null</c>。
    /// </summary>
    public ProjectManifest? Manifest { get; set; }

    /// <summary>
    /// 本机上下文工作树是否存在未提交修改。
    /// </summary>
    public bool HasLocalChanges { get; set; }

    /// <summary>
    /// 本机上下文工作树当前是否处于未解决的 Git 合并冲突状态。
    /// </summary>
    public bool HasMergeConflict { get; set; }

    /// <summary>
    /// 本地上下文分支的 HEAD SHA。
    /// </summary>
    public string? LocalCommitSha { get; set; }

    /// <summary>
    /// 基准远端上下文分支的最新 SHA。
    /// </summary>
    public string? RemoteCommitSha { get; set; }

    /// <summary>
    /// 本地上下文分支领先基准远端的提交数。
    /// </summary>
    public int AheadCount { get; set; }

    /// <summary>
    /// 本地上下文分支落后基准远端的提交数。
    /// </summary>
    public int BehindCount { get; set; }
}

/// <summary>
/// 工程四方状态的综合健康判定结果。
/// </summary>
public enum SyncHealth
{
    /// <summary>
    /// 本机代码、代码远端与工程上下文全部一致对齐。
    /// </summary>
    Aligned,

    /// <summary>
    /// 已登记在注册表中但尚未初始化工程上下文。
    /// </summary>
    PendingInit,

    /// <summary>
    /// 其他设备已更新该受管工程的相对路径，本机仍停留在旧目录（或新旧目录并存冲突），待显式同步执行迁移。
    /// </summary>
    PendingRelocation,

    /// <summary>
    /// 本机开发根目录下尚未克隆该受管工程。
    /// </summary>
    MissingLocalRepo,

    /// <summary>
    /// 本机目录存在但不是有效的 Git 仓库。
    /// </summary>
    InvalidRepo,

    /// <summary>
    /// 存在指向当前设备的未决同步告警，需优先回源处理并消警。
    /// </summary>
    AlertIntercepted,

    /// <summary>
    /// 工程上下文处于未解决的 Git 合并冲突状态。
    /// </summary>
    ContextConflict,

    /// <summary>
    /// 上下文记录的代码锚点提交在代码远端中缺失，疑似来源设备漏推代码。
    /// </summary>
    MissingAnchor,

    /// <summary>
    /// 本机代码分支与上下文锚点记录的分支不一致。
    /// </summary>
    BranchMismatch,

    /// <summary>
    /// 本机代码仓库与代码远端均存在独立新提交（代码分叉）。
    /// </summary>
    RepoDiverged,

    /// <summary>
    /// 本机代码存在未提交修改，且代码远端或基准远端存在待拉取更新。
    /// </summary>
    DirtyConflict,

    /// <summary>
    /// 本机上下文与基准远端上下文均存在独立新改动，需拉取合并。
    /// </summary>
    BothChanged,

    /// <summary>
    /// 代码远端或基准远端领先，本机工作区干净，可安全拉取对齐。
    /// </summary>
    NeedPull,

    /// <summary>
    /// 本机代码或上下文有新改动待提交或推送至基准远端。
    /// </summary>
    NeedPush,
}

/// <summary>
/// 单个受管工程在本机上的待迁移与路径冲突探测状态。
/// </summary>
public sealed class RelocationState
{
    /// <summary>
    /// 指示本机目录尚未与注册表最新路径对齐，需要在显式同步时执行迁移或人工解决冲突。
    /// </summary>
    public bool IsPending { get; set; }

    /// <summary>
    /// 指示新路径与旧路径在磁盘上同时存在（冲突状态，阻断自动移动）。
    /// </summary>
    public bool HasConflict { get; set; }

    /// <summary>
    /// 本机探测到的历史旧相对路径。
    /// </summary>
    public string? SourceRelPath { get; set; }

    /// <summary>
    /// 本机探测到的历史旧目录绝对路径。
    /// </summary>
    public string? SourceLocalPath { get; set; }
}
