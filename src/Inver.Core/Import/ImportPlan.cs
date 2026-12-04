namespace Inver.Core.Import;

/// <summary>
/// 外部文档目录预分类目标桶。
/// </summary>
public enum ImportCategory
{
    /// <summary>
    /// 入口进度或索引文档（如 PROGRESS.md / STATE.md / README.md）。
    /// </summary>
    StateEntry,

    /// <summary>
    /// 实施计划、路线图或任务清单文档（导入至 <c>plans/</c>）。
    /// </summary>
    Plan,

    /// <summary>
    /// 设计笔记、调研记录或常规技术文档（导入至 <c>notes/</c>）。
    /// </summary>
    Note,

    /// <summary>
    /// 已归档历史文档（导入至 <c>archive/</c>）。
    /// </summary>
    Archive,

    /// <summary>
    /// 轻量验证产物（若绑定活跃阶段则进入 <c>evidence/</c>，否则降级至本地 <c>scratch/</c>）。
    /// </summary>
    Evidence,

    /// <summary>
    /// 大体积文件、二进制产物或临时数据（仅复制至本机 <c>scratch/</c>，永不入库同步）。
    /// </summary>
    Scratch,

    /// <summary>
    /// 疑似包含明文凭据或敏感密钥的文件（硬拦截跳过，需由用户单独通过 <c>inver secret add</c> 加密导入）。
    /// </summary>
    SecretCandidate,
}

/// <summary>
/// 外部导入预分类计划中的单个文件条目。
/// </summary>
public sealed class ImportFileItem
{
    /// <summary>
    /// 相对外部源目录的 POSIX 路径。
    /// </summary>
    public string SourceRelativePath { get; set; } = string.Empty;

    /// <summary>
    /// 外部源文件本机绝对路径。
    /// </summary>
    public string SourceFullPath { get; set; } = string.Empty;

    /// <summary>
    /// 文件大小（字节）。
    /// </summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// 预分类目标类别。
    /// </summary>
    public ImportCategory Category { get; set; }

    /// <summary>
    /// 计划写入工程上下文的目标相对路径；当 <see cref="Category"/> 为 <see cref="ImportCategory.SecretCandidate"/> 时为空。
    /// </summary>
    public string? PlannedTargetRelativePath { get; set; }

    /// <summary>
    /// 触发该分类规则的简明原因标识。
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// 外部文档目录的只读预分类计划。
/// </summary>
public sealed class ImportPlan
{
    /// <summary>
    /// 外部源目录绝对路径。
    /// </summary>
    public string SourceDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 全部待处理文件条目。
    /// </summary>
    public List<ImportFileItem> Items { get; set; } = [];

    /// <summary>
    /// 扫描到的总字节数。
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// 按目标分类统计文件数量。
    /// </summary>
    /// <param name="category">目标分类。</param>
    /// <returns>属于该分类的文件数。</returns>
    public int CountByCategory(ImportCategory category) =>
        Items.Count(item => item.Category == category);
}

/// <summary>
/// 外部文档快速导入的执行选项。
/// </summary>
public sealed class ImportExecutionOptions
{
    /// <summary>
    /// 可选：若希望将 <see cref="ImportCategory.Evidence"/> 条目直接登记为活跃证据，则指定目标活跃阶段 ID；为空时自动安全降级至 <c>scratch/</c>。
    /// </summary>
    public string? ActivePhaseId { get; set; }

    /// <summary>
    /// 是否将识别到的首个根入口文档摘要合并进 <c>STATE.md</c>（超过行数上限时仅写入引用指针，完整内容保留在 <c>notes/</c>）。
    /// </summary>
    public bool UpdateStateEntry { get; set; } = true;
}

/// <summary>
/// 外部文档快速导入的执行结果。
/// </summary>
public sealed class ImportExecutionResult
{
    /// <summary>
    /// 成功写入工程上下文跟踪目录（<c>STATE.md</c> / <c>plans/</c> / <c>notes/</c> / <c>archive/</c> / <c>evidence/</c>）的文件相对路径。
    /// </summary>
    public List<string> ImportedTrackedFiles { get; set; } = [];

    /// <summary>
    /// 写入纯本地 <c>scratch/</c> 目录（不纳入 Git 同步）的文件相对路径。
    /// </summary>
    public List<string> ImportedScratchFiles { get; set; } = [];

    /// <summary>
    /// 因检测到疑似敏感凭据而被硬拦截跳过的源文件相对路径。
    /// </summary>
    public List<ImportFileItem> SkippedSecretCandidates { get; set; } = [];

    /// <summary>
    /// 因体积超限或未绑定活跃阶段而安全降级至本地 <c>scratch/</c> 的原证据文件数。
    /// </summary>
    public int DemotedEvidenceCount { get; set; }
}
