using System.Globalization;
using System.Text;
using Inver.Core.Import;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Inver.Core.Sync;

namespace Inver.Agents;

/// <summary>
/// 基于统一多语言服务（<see cref="ILocalizationService"/>）为五种无头 Agent 编排工作流构造结构化、带硬边界约束的初始提示词。
/// </summary>
public sealed class AgentWorkflowPromptBuilder
{
    private const int MAX_CONFLICT_SNIPPET_CHARS = 6_000;
    private const int MAX_TOTAL_CONFLICT_PROMPT_CHARS = 24_000;
    private const int MAX_IMPORTED_LIST_ITEMS = 50;

    private readonly ILocalizationService _loc;

    /// <summary>
    /// 使用指定语言服务初始化工作流提示词构造器。
    /// </summary>
    /// <param name="localization">可选语言服务；为空时使用 <see cref="LocalizationService.Default"/>。</param>
    public AgentWorkflowPromptBuilder(ILocalizationService? localization = null)
    {
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 构造全量深度初始化（<c>InitFull</c>）任务提示词。
    /// </summary>
    /// <param name="projectRelPath">受管工程相对路径。</param>
    /// <param name="repoPath">工程代码仓库绝对路径。</param>
    /// <param name="report">本地零 Token 静态体检报告。</param>
    /// <param name="languageCode">可选目标提示词语言代码。</param>
    /// <returns>完整提示词文本。</returns>
    public string BuildInitFullPrompt(
        string projectRelPath,
        string repoPath,
        CodebaseInspectionReport report,
        string? languageCode = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        string lang = ResolveLanguage(languageCode);
        string facts = FormatInspectionFacts(report);
        return _loc.FormatForLanguage("agent.prompt.init_full", lang, projectRelPath, repoPath, facts);
    }

    /// <summary>
    /// 构造高风险仓库降级后的轻量初始化（<c>InitLightweight</c>）任务提示词，显式禁止全仓地毯式扫描。
    /// </summary>
    /// <param name="projectRelPath">受管工程相对路径。</param>
    /// <param name="repoPath">工程代码仓库绝对路径。</param>
    /// <param name="report">本地零 Token 静态体检报告（内含根目录清单与近 30 条提交摘要）。</param>
    /// <param name="languageCode">可选目标提示词语言代码。</param>
    /// <returns>完整轻量初始化提示词文本。</returns>
    public string BuildInitLightweightPrompt(
        string projectRelPath,
        string repoPath,
        CodebaseInspectionReport report,
        string? languageCode = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        string lang = ResolveLanguage(languageCode);
        string facts = FormatInspectionFacts(report);
        string rootEntries = report.SampleRootEntries.Count > 0
            ? string.Join(", ", report.SampleRootEntries)
            : "(empty)";
        string commits = report.GitHistory.RecentCommitSummaries.Count > 0
            ? string.Join('\n', report.GitHistory.RecentCommitSummaries.Select(c => $"- {c}"))
            : "- (no recent git commits)";

        return _loc.FormatForLanguage(
            "agent.prompt.init_lightweight",
            lang,
            projectRelPath,
            repoPath,
            facts,
            rootEntries,
            commits);
    }

    /// <summary>
    /// 构造外部文档导入后的语义整理与提炼（<c>ImportReorganize</c>）提示词。
    /// </summary>
    /// <param name="projectRelPath">受管工程相对路径。</param>
    /// <param name="repoPath">工程代码仓库绝对路径。</param>
    /// <param name="importResult">快速安全落盘的执行摘要。</param>
    /// <param name="languageCode">可选目标提示词语言代码。</param>
    /// <returns>完整整理提示词文本。</returns>
    public string BuildImportReorganizePrompt(
        string projectRelPath,
        string repoPath,
        ImportExecutionResult importResult,
        string? languageCode = null)
    {
        ArgumentNullException.ThrowIfNull(importResult);
        string lang = ResolveLanguage(languageCode);
        string trackedList;
        if (importResult.ImportedTrackedFiles.Count == 0)
        {
            trackedList = "- (none)";
        }
        else if (importResult.ImportedTrackedFiles.Count <= MAX_IMPORTED_LIST_ITEMS)
        {
            trackedList = string.Join('\n', importResult.ImportedTrackedFiles.Select(f => $"- {f}"));
        }
        else
        {
            int omitted = importResult.ImportedTrackedFiles.Count - MAX_IMPORTED_LIST_ITEMS;
            trackedList = string.Join('\n', importResult.ImportedTrackedFiles.Take(MAX_IMPORTED_LIST_ITEMS).Select(f => $"- {f}"))
                + $"\n- ... (+{omitted} more; call inver_list)";
        }

        return _loc.FormatForLanguage(
            "agent.prompt.import_reorganize",
            lang,
            projectRelPath,
            repoPath,
            importResult.ImportedTrackedFiles.Count,
            importResult.ImportedScratchFiles.Count,
            importResult.SkippedSecretCandidates.Count,
            trackedList);
    }

    /// <summary>
    /// 构造工程上下文三方合并冲突语义协助（<c>ContextConflictMerge</c>）提示词。
    /// </summary>
    /// <param name="projectRelPath">受管工程相对路径。</param>
    /// <param name="repoPath">工程代码仓库绝对路径。</param>
    /// <param name="conflicts">冲突文件三方内容列表。</param>
    /// <param name="languageCode">可选目标提示词语言代码。</param>
    /// <returns>完整冲突协助提示词文本。</returns>
    public string BuildContextConflictMergePrompt(
        string projectRelPath,
        string repoPath,
        IReadOnlyList<ContextConflictFile> conflicts,
        string? languageCode = null)
    {
        ArgumentNullException.ThrowIfNull(conflicts);
        string lang = ResolveLanguage(languageCode);
        StringBuilder details = new();
        List<string> omittedPaths = [];

        foreach (ContextConflictFile file in conflicts)
        {
            if (details.Length >= MAX_TOTAL_CONFLICT_PROMPT_CHARS)
            {
                omittedPaths.Add(file.RelativePath);
                continue;
            }

            details.Append(CultureInfo.InvariantCulture, $"### File: {file.RelativePath}\n");

            // 当 BASE 与某一侧完全相同时省略重复正文以节省首轮 Token。
            bool includeBase = !string.IsNullOrEmpty(file.BaseContent)
                && !string.Equals(file.BaseContent, file.OursContent, StringComparison.Ordinal)
                && !string.Equals(file.BaseContent, file.TheirsContent, StringComparison.Ordinal);
            if (includeBase)
            {
                details.Append("--- BASE ---\n");
                details.Append(TruncateSnippet(file.BaseContent));
                details.Append('\n');
            }

            details.Append("--- OURS (Local) ---\n");
            details.Append(TruncateSnippet(file.OursContent));
            details.Append("\n--- THEIRS (Remote) ---\n");
            details.Append(TruncateSnippet(file.TheirsContent));
            details.Append("\n\n");
        }

        if (omittedPaths.Count > 0)
        {
            details.Append("Additional conflicting files omitted for token budget (use inver_read):\n");
            foreach (string path in omittedPaths)
            {
                details.Append(CultureInfo.InvariantCulture, $"- {path}\n");
            }
        }

        return _loc.FormatForLanguage(
            "agent.prompt.context_conflict_merge",
            lang,
            projectRelPath,
            repoPath,
            conflicts.Count,
            details.ToString().TrimEnd());
    }

    /// <summary>
    /// 构造代码仓库分叉/脏冲突严格只读诊断（<c>CodeConflictDiagnose</c>）提示词，严禁 Agent 修改代码仓或执行写操作。
    /// </summary>
    /// <param name="projectRelPath">受管工程相对路径。</param>
    /// <param name="repoPath">工程代码仓库绝对路径。</param>
    /// <param name="statusSummary">四方状态摘要。</param>
    /// <param name="gitSnapshot">只读 Git 状态与分叉日志快照。</param>
    /// <param name="languageCode">可选目标提示词语言代码。</param>
    /// <returns>完整只读诊断提示词文本。</returns>
    public string BuildCodeConflictDiagnosePrompt(
        string projectRelPath,
        string repoPath,
        string statusSummary,
        string gitSnapshot,
        string? languageCode = null)
    {
        string lang = ResolveLanguage(languageCode);
        return _loc.FormatForLanguage(
            "agent.prompt.code_conflict_diagnose",
            lang,
            projectRelPath,
            repoPath,
            statusSummary,
            gitSnapshot);
    }

    private string ResolveLanguage(string? languageCode) =>
        string.IsNullOrWhiteSpace(languageCode)
            ? _loc.CurrentLanguage
            : _loc.NormalizeSupportedLanguage(languageCode);

    private static string FormatInspectionFacts(CodebaseInspectionReport report)
    {
        string languages = report.LanguageBreakdown.Count > 0
            ? string.Join(", ", report.LanguageBreakdown.Select(l => $"{l.Language} {l.SharePercent:F1}% ({l.LinesOfCode} LOC)"))
            : "N/A";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Files={report.SourceFileCount}, LOC={report.TotalLinesOfCode}, TopDirs={report.TopLevelDirCount}, Clarity={report.ClarityScore}/100, Risk={report.RiskLevel}, Languages=[{languages}], HasReadme={report.HasReadme}, HasArchDocs={report.HasArchitectureDocs}, HasTests={report.HasAutomatedTests}, TotalCommits={report.GitHistory.TotalCommitCount}, Recent30dCommits={report.GitHistory.Recent30DayCommitCount}");
    }

    private static string TruncateSnippet(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "(empty)";
        }

        return text.Length <= MAX_CONFLICT_SNIPPET_CHARS
            ? text
            : text[..MAX_CONFLICT_SNIPPET_CHARS] + "\n... (truncated)";
    }
}
