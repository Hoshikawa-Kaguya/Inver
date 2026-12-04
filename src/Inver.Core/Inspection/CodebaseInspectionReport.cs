namespace Inver.Core.Inspection;

/// <summary>
/// 静态体检评估出的 Token 消耗风险等级。
/// </summary>
public enum TokenRiskLevel
{
    /// <summary>
    /// 绿色低风险：体量可控，可直接全量深度初始化。
    /// </summary>
    Low,

    /// <summary>
    /// 黄色中风险：中等规模或缺少文档，建议向用户确认读取范围后继续。
    /// </summary>
    Medium,

    /// <summary>
    /// 红色高风险：超大代码体量且结构/文档清晰度偏低，强制预警并推荐降级为轻量初始化。
    /// </summary>
    High,
}

/// <summary>
/// 工程上下文初始化执行模式。
/// </summary>
public enum InitMode
{
    /// <summary>
    /// 全量深度初始化（结合静态摘要与 Agent 问答构建完整上下文）。
    /// </summary>
    Full,

    /// <summary>
    /// 轻量初始化（硬约束 Agent 仅读根目录结构、关键入口、近 30 条提交与问答，严禁全仓扫描）。
    /// </summary>
    Lightweight,

    /// <summary>
    /// 零 Token 空白规范骨架。
    /// </summary>
    Blank,
}

/// <summary>
/// 单种编程语言在代码仓库中的文件与行数统计。
/// </summary>
public sealed class LanguageStat
{
    /// <summary>
    /// 编程语言名称（如 C#、Rust、TypeScript）。
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// 该语言的源码文件数。
    /// </summary>
    public int FileCount { get; set; }

    /// <summary>
    /// 该语言的有效非空代码行数。
    /// </summary>
    public long LinesOfCode { get; set; }

    /// <summary>
    /// 占全仓有效代码行数的百分比（0–100）。
    /// </summary>
    public double SharePercent { get; set; }
}

/// <summary>
/// 从本地 Git 历史零 Token 采集的只读提交指标。
/// </summary>
public sealed class GitHistoryMetrics
{
    /// <summary>
    /// 当前分支可达总提交数。
    /// </summary>
    public int TotalCommitCount { get; set; }

    /// <summary>
    /// 近 30 天内的提交数。
    /// </summary>
    public int Recent30DayCommitCount { get; set; }

    /// <summary>
    /// 近期提交说明标题的平均字符长度（用于衡量提交信息量）。
    /// </summary>
    public double AverageRecentCommitMessageLength { get; set; }

    /// <summary>
    /// 最近提交摘要列表（最多 30 条，供轻量初始化直接注入上下文）。
    /// </summary>
    public List<string> RecentCommitSummaries { get; set; } = [];
}

/// <summary>
/// 面向 <c>inver init</c> 的零 Token 静态代码体检与三级风险评估报告。
/// </summary>
public sealed class CodebaseInspectionReport
{
    /// <summary>
    /// 被体检代码仓库的绝对路径。
    /// </summary>
    public string RepoPath { get; set; } = string.Empty;

    /// <summary>
    /// 有效源码文件总数。
    /// </summary>
    public int SourceFileCount { get; set; }

    /// <summary>
    /// 有效非空代码总行数（LOC）。
    /// </summary>
    public long TotalLinesOfCode { get; set; }

    /// <summary>
    /// 忽略构建/缓存目录后的顶级目录数量。
    /// </summary>
    public int TopLevelDirCount { get; set; }

    /// <summary>
    /// 二级子目录数量。
    /// </summary>
    public int SecondLevelDirCount { get; set; }

    /// <summary>
    /// 按代码行数降序排列的主要语言占比。
    /// </summary>
    public List<LanguageStat> LanguageBreakdown { get; set; } = [];

    /// <summary>
    /// 是否存在 README 文档。
    /// </summary>
    public bool HasReadme { get; set; }

    /// <summary>
    /// 是否存在架构/设计文档（如 <c>docs/</c>、<c>DESIGN.md</c>、<c>ARCHITECTURE.md</c>）。
    /// </summary>
    public bool HasArchitectureDocs { get; set; }

    /// <summary>
    /// 是否存在术语表（<c>GLOSSARY.md</c>）。
    /// </summary>
    public bool HasGlossary { get; set; }

    /// <summary>
    /// 是否存在自动化测试目录。
    /// </summary>
    public bool HasAutomatedTests { get; set; }

    /// <summary>
    /// 有效代码行数超过 1000 行的超大源码文件数。
    /// </summary>
    public int LargeFileCount { get; set; }

    /// <summary>
    /// 超大源码文件占源码总数的比例（0.0–1.0）。
    /// </summary>
    public double LargeFileRatio { get; set; }

    /// <summary>
    /// 仓库根目录下的直接文件数量（用于判断目录是否扁平杂乱）。
    /// </summary>
    public int RootClutterFileCount { get; set; }

    /// <summary>
    /// 仓库根目录条目快照（用于轻量初始化直接提供结构视角）。
    /// </summary>
    public List<string> SampleRootEntries { get; set; } = [];

    /// <summary>
    /// 本地 Git 提交历史线索。
    /// </summary>
    public GitHistoryMetrics GitHistory { get; set; } = new();

    /// <summary>
    /// 综合结构与文档清晰度评分（0–100）。
    /// </summary>
    public int ClarityScore { get; set; }

    /// <summary>
    /// 评估出的 Token 消耗风险等级。
    /// </summary>
    public TokenRiskLevel RiskLevel { get; set; }

    /// <summary>
    /// 可解释的风险触发原因列表（已按语言服务本地化）。
    /// </summary>
    public List<string> RiskReasons { get; set; } = [];

    /// <summary>
    /// 推荐执行的初始化模式。
    /// </summary>
    public InitMode RecommendedInitMode { get; set; } = InitMode.Full;
}
