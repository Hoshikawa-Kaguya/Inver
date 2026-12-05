using Inver.Core.Security;

namespace Inver.Core.Import;

/// <summary>
/// 外部导入预分类命中疑似凭据文件时的开发者处置方式。
/// </summary>
public enum ImportSecretDisposition
{
    /// <summary>
    /// 保持默认安全跳过（不复制到跟踪区，也不记录永久跳过）。
    /// </summary>
    Skip,

    /// <summary>
    /// 经开发者确认转为加密凭据（Sealed Secret）加密保存。
    /// </summary>
    ConvertToSealedSecret,

    /// <summary>
    /// 经开发者确认并非真实机密，添加泄漏豁免后按常规文档导入。
    /// </summary>
    AllowWithExemption,

    /// <summary>
    /// 经开发者标记为仅限本地的本地跳过机密（保留源位，永不上云，后续静默跳过）。
    /// </summary>
    MarkLocalOnlySkip,
}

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

    /// <summary>
    /// 若该文件因内容防泄漏扫描被归类为疑似凭据，保存全部脱敏命中详情（含行号、规则名、打码片段与哈希指纹）。
    /// </summary>
    public List<SecretLeakFinding> LeakFindings { get; set; } = [];

    /// <summary>
    /// 指示是否因高确定性密钥文件名/扩展名（如 <c>.env*</c>、<c>.pem</c>、<c>.key</c>）触发疑似凭据拦截。
    /// </summary>
    public bool IsHardSecretFilename { get; set; }

    /// <summary>
    /// 指示该源文件已在本地跳过机密台账中登记（本次预览自动静默跳过）。
    /// </summary>
    public bool IsPreSkippedLocalOnly { get; set; }

    /// <summary>
    /// 若开发者选择批准豁免放行，该文件将归入的常规目标分类。
    /// </summary>
    public ImportCategory? FallbackCategory { get; set; }

    /// <summary>
    /// 若开发者选择批准豁免放行，该文件对应的常规目标相对路径。
    /// </summary>
    public string? FallbackTargetRelativePath { get; set; }

    /// <summary>
    /// 开发者对疑似凭据候选文件的最终处置方式（默认安全跳过）。
    /// </summary>
    public ImportSecretDisposition SecretDisposition { get; set; } = ImportSecretDisposition.Skip;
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
    /// 因检测到疑似敏感凭据而被跳过的文件列表。
    /// </summary>
    public List<ImportFileItem> SkippedSecretCandidates { get; set; } = [];

    /// <summary>
    /// 已标记为本地跳过机密（绝不上云）而跳过的源文件列表。
    /// </summary>
    public List<ImportFileItem> SkippedLocalOnlyFiles { get; set; } = [];

    /// <summary>
    /// 经开发者批准泄漏豁免后按常规文档成功导入的条目列表。
    /// </summary>
    public List<ImportFileItem> ApprovedExemptedItems { get; set; } = [];

    /// <summary>
    /// 经开发者选择转为加密凭据导入的候选条目列表（由上层加密保存）。
    /// </summary>
    public List<ImportFileItem> PendingSealedSecretConversions { get; set; } = [];

    /// <summary>
    /// 因体积超限或未绑定活跃阶段而安全降级至本地 <c>scratch/</c> 的原证据文件数。
    /// </summary>
    public int DemotedEvidenceCount { get; set; }
}
