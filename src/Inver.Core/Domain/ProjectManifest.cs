namespace Inver.Core.Domain;

/// <summary>
/// 单个工程上下文根目录中的工具托管清单（<c>manifest.json</c>），维护代码锚点、阶段、活跃证据与同步告警。
/// </summary>
public sealed class ProjectManifest
{
    /// <summary>
    /// 当前清单格式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 清单格式版本。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 归属的受管工程 ID。
    /// </summary>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>
    /// 归属受管工程的规范化相对路径。
    /// </summary>
    public string RelPath { get; set; } = string.Empty;

    /// <summary>
    /// 最近一次同步或检查点捕获的代码锚点快照。
    /// </summary>
    public RepoAnchor? Anchor { get; set; }

    /// <summary>
    /// 该工程登记的开发阶段列表。
    /// </summary>
    public List<PhaseEntry> Phases { get; set; } = [];

    /// <summary>
    /// 活跃证据目录中已登记的文件台账。
    /// </summary>
    public List<EvidenceEntry> Evidence { get; set; } = [];

    /// <summary>
    /// 跨设备同步告警台账。
    /// </summary>
    public List<SyncAlert> SyncAlerts { get; set; } = [];

    /// <summary>
    /// 经开发者审阅确认并非敏感信息而批准的防泄漏豁免台账（仅存路径、规则与摘要哈希，绝不存明文）。
    /// </summary>
    public List<LeakExemptionEntry> LeakExemptions { get; set; } = [];

    /// <summary>
    /// 计算归属已关闭或已归档阶段、尚未清理或降级的过期活跃证据数量。
    /// </summary>
    /// <returns>待处置的过期活跃证据条目数。</returns>
    public int CountStaleEvidence()
    {
        HashSet<string> closedPhaseIds = Phases
            .Where(phase => phase.Status is PhaseStatus.Completed or PhaseStatus.Archived)
            .Select(phase => phase.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (closedPhaseIds.Count == 0)
        {
            return 0;
        }

        return Evidence.Count(item => closedPhaseIds.Contains(item.PhaseId));
    }
}

/// <summary>
/// 工程上下文中记录的对应受管工程代码基准快照。
/// </summary>
public sealed class RepoAnchor
{
    /// <summary>
    /// 捕获快照时代码仓库所在的分支名；分离头指针时为 <c>(detached)</c>。
    /// </summary>
    public string Branch { get; set; } = string.Empty;

    /// <summary>
    /// 指示捕获快照时是否处于分离头指针状态。
    /// </summary>
    public bool IsDetached { get; set; }

    /// <summary>
    /// 指示捕获快照时代码仓库是否处于尚无任何提交的零提交初态（Unborn HEAD）。
    /// </summary>
    public bool IsUnborn { get; set; }

    /// <summary>
    /// 代码仓库 HEAD 的完整 40 位提交 SHA；零提交初态时为空字符串。
    /// </summary>
    public string CommitSha { get; set; } = string.Empty;

    /// <summary>
    /// 便于展示的短提交 SHA；零提交初态时为空字符串。
    /// </summary>
    public string ShortSha { get; set; } = string.Empty;

    /// <summary>
    /// 对应提交的 Committer UTC 时间；零提交初态时为 <c>null</c>。
    /// </summary>
    public DateTimeOffset? CommitTimeUtc { get; set; }

    /// <summary>
    /// 写入该锚点的来源设备唯一标识。
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 写入该锚点的来源设备展示名称。
    /// </summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// 捕获锚点的 UTC 时间。
    /// </summary>
    public DateTimeOffset CapturedAtUtc { get; set; }

    /// <summary>
    /// 指示写入该锚点时是否通过逃生口允许了未提交的工作区脏修改。
    /// </summary>
    public bool Dirty { get; set; }
}

/// <summary>
/// 工程上下文中记录的开发阶段条目。
/// </summary>
public sealed class PhaseEntry
{
    /// <summary>
    /// 阶段唯一标识（如 <c>phase-1</c>）。
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 阶段名称。
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// 阶段当前状态。
    /// </summary>
    public PhaseStatus Status { get; set; } = PhaseStatus.Active;

    /// <summary>
    /// 阶段创建 UTC 时间。
    /// </summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// 阶段关闭或归档 UTC 时间；活跃阶段为 <c>null</c>。
    /// </summary>
    public DateTimeOffset? ClosedAtUtc { get; set; }
}

/// <summary>
/// 开发阶段的生命周期状态。
/// </summary>
public enum PhaseStatus
{
    /// <summary>
    /// 正在进行的活跃阶段。
    /// </summary>
    Active,

    /// <summary>
    /// 已完成待清理收尾的阶段。
    /// </summary>
    Completed,

    /// <summary>
    /// 已归档的历史阶段。
    /// </summary>
    Archived,
}

/// <summary>
/// 活跃证据目录中受阶段生命周期治理的单个证据文件台账项。
/// </summary>
public sealed class EvidenceEntry
{
    /// <summary>
    /// 相对工程上下文根目录的 POSIX 路径（位于 <c>evidence/</c> 下）。
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// 该证据绑定的阶段 ID。
    /// </summary>
    public string PhaseId { get; set; } = string.Empty;

    /// <summary>
    /// 证据用途说明。
    /// </summary>
    public string Purpose { get; set; } = string.Empty;

    /// <summary>
    /// 登记的 UTC 时间。
    /// </summary>
    public DateTimeOffset AddedAtUtc { get; set; }
}

/// <summary>
/// 记录在工程上下文中的跨设备未决同步告警。
/// </summary>
public sealed class SyncAlert
{
    /// <summary>
    /// 告警唯一标识。
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 告警类别。
    /// </summary>
    public SyncAlertKind Kind { get; set; }

    /// <summary>
    /// 需要优先处理并消警的目标来源设备 ID。
    /// </summary>
    public string TargetDeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 目标来源设备名称。
    /// </summary>
    public string TargetDeviceName { get; set; } = string.Empty;

    /// <summary>
    /// 发起该告警的设备 ID。
    /// </summary>
    public string CreatedByDeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 发起该告警的设备名称。
    /// </summary>
    public string CreatedByDeviceName { get; set; } = string.Empty;

    /// <summary>
    /// 关联的异常或缺失代码锚点提交 SHA。
    /// </summary>
    public string? AnchorCommitSha { get; set; }

    /// <summary>
    /// 面向开发者的中文告警说明。
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// 创建告警的 UTC 时间。
    /// </summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// 指示该告警是否已解决消警。
    /// </summary>
    public bool Resolved { get; set; }

    /// <summary>
    /// 消警的 UTC 时间；未解决时为 <c>null</c>。
    /// </summary>
    public DateTimeOffset? ResolvedAtUtc { get; set; }
}

/// <summary>
/// 同步告警的具体分类。
/// </summary>
public enum SyncAlertKind
{
    /// <summary>
    /// 上下文锚点提交在代码远端缺失，疑似源设备漏执行推送。
    /// </summary>
    MissingAnchorCommit,

    /// <summary>
    /// 双端代码仓库存在分叉，需回到源设备核对合并。
    /// </summary>
    RepoDiverged,

    /// <summary>
    /// 源设备在存在未提交改动的状态下强制推送了上下文。
    /// </summary>
    DirtyAnchor,
}

/// <summary>
/// 泄漏豁免（Leak Exemption）的生效粒度。
/// </summary>
public enum LeakExemptionScope
{
    /// <summary>
    /// 仅放行指定路径中命中特定规则且匹配片段哈希一致的单条记录（行号偏移仍有效，新粘贴真实密钥仍拦截）。
    /// </summary>
    Finding,

    /// <summary>
    /// 放行指定文件的全部常规正则规则命中（高危已知真实加密凭据匹配仍需单独强确认）。
    /// </summary>
    WholeFile,

    /// <summary>
    /// 开发者显式确认某份加密凭据中的特定值（如裸文件里的公开用户名）属于非敏感内容，
    /// 不再在当前工程内触发 <c>KnownProjectSecretMatch</c>（仅保存来源凭据名与值哈希，绝不存明文）。
    /// </summary>
    KnownSecretValue,
}

/// <summary>
/// 单条跨设备同步的泄漏豁免记录（仅保存路径、规则名与匹配片段 SHA-256 哈希，绝不记录明文）。
/// </summary>
public sealed class LeakExemptionEntry
{
    /// <summary>
    /// 豁免记录唯一标识。
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 豁免生效粒度。
    /// </summary>
    public LeakExemptionScope Scope { get; set; } = LeakExemptionScope.Finding;

    /// <summary>
    /// 相对工程上下文根目录的规范化 POSIX 文件路径。
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>
    /// 命中的扫描规则名称；<see cref="LeakExemptionScope.WholeFile"/> 模式下为空。
    /// </summary>
    public string? RuleName { get; set; }

    /// <summary>
    /// 匹配片段 UTF-8 字节的 SHA-256 小写十六进制指纹；<see cref="LeakExemptionScope.WholeFile"/> 模式下为空。
    /// </summary>
    public string? MatchSha256 { get; set; }

    /// <summary>
    /// 便于人工审阅的打码预览片段（绝不含完整明文）。
    /// </summary>
    public string? MaskedPreview { get; set; }

    /// <summary>
    /// 可选的开发者审批说明。
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// 批准该豁免的设备名称。
    /// </summary>
    public string ApprovedByDeviceName { get; set; } = string.Empty;

    /// <summary>
    /// 批准该豁免的 UTC 时间。
    /// </summary>
    public DateTimeOffset ApprovedAtUtc { get; set; }
}
