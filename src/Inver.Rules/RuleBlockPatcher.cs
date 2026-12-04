using System.Globalization;
using System.Text.RegularExpressions;

namespace Inver.Rules;

/// <summary>
/// 负责在全局规则 Markdown 文件中幂等注入、原地升级与无痕卸载带版本标记的 Inver 规则块。
/// </summary>
public static partial class RuleBlockPatcher
{
    /// <summary>
    /// 当前内置规则块的版本号。
    /// </summary>
    public const int CURRENT_RULE_VERSION = 1;

    private const string START_MARKER_PREFIX = "<!-- inver:rules:start version=";
    private const string END_MARKER = "<!-- inver:rules:end -->";

    /// <summary>
    /// 生成当前版本的标准极简 Inver 规则块文本（统一 LF 换行）。
    /// </summary>
    /// <returns>完整带起止标记的规则块。</returns>
    public static string BuildCurrentBlock()
    {
        return
            $"{START_MARKER_PREFIX}{CURRENT_RULE_VERSION} -->\n" +
            "# Inver 工程上下文规范\n\n" +
            "- 开展或恢复受管工程任务前，优先调用 `inver` MCP 的 `inver_bootstrap` 获取当前阶段、代码锚点、未决告警与文档索引，按需调用 `inver_read` 定向读取，避免全量扫描。\n" +
            "- 涉及实施计划、调研笔记、阶段进度与交接信息时，通过 `inver_write` / `inver_archive` 维护；不要在代码仓库内自行创建未跟踪的上下文目录。\n" +
            "- 验证期产生的轻量跨机证据通过 `inver_evidence_register` 绑定当前阶段；阶段结束时必须调用 `inver_phase_close`，并将过期证据降级至本机临时区或清理。\n" +
            "- 敏感凭据仅通过 `inver_secret_list` 查询本地路径，严禁将任何密钥明文写入普通文档或代码。\n" +
            END_MARKER;
    }

    /// <summary>
    /// 检测给定规则文件内容中是否已挂载 Inver 规则块及其版本号。
    /// </summary>
    /// <param name="content">现有规则文件内容。</param>
    /// <returns>规则块检测状态。</returns>
    public static RuleBlockInspection Inspect(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return new RuleBlockInspection
            {
                IsInstalled = false,
            };
        }

        Match match = RuleBlockRegex().Match(content);
        if (!match.Success)
        {
            return new RuleBlockInspection
            {
                IsInstalled = false,
            };
        }

        int version = int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;

        string expectedBlock = BuildCurrentBlock();
        string actualNormalized = NormalizeLineEndings(match.Value);

        return new RuleBlockInspection
        {
            IsInstalled = true,
            InstalledVersion = version,
            IsUpToDate = version == CURRENT_RULE_VERSION && string.Equals(actualNormalized, expectedBlock, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// 将当前版本规则块幂等注入或原地升级到指定文本内容中，绝不修改标记块外的用户内容。
    /// </summary>
    /// <param name="existingContent">原文件内容；文件不存在时可传空字符串。</param>
    /// <returns>补丁后的新内容及是否发生了变更。</returns>
    public static (string UpdatedContent, bool Changed) InjectOrUpgrade(string existingContent)
    {
        string normalized = NormalizeLineEndings(existingContent);
        string currentBlock = BuildCurrentBlock();
        Match match = RuleBlockRegex().Match(normalized);

        if (match.Success)
        {
            if (string.Equals(match.Value, currentBlock, StringComparison.Ordinal))
            {
                return (EnsureTrailingNewline(normalized), false);
            }

            string replaced = string.Concat(
                normalized.AsSpan(0, match.Index),
                currentBlock,
                normalized.AsSpan(match.Index + match.Length));
            return (EnsureTrailingNewline(replaced), true);
        }

        string trimmedEnd = normalized.TrimEnd('\n');
        string appended = string.IsNullOrEmpty(trimmedEnd)
            ? currentBlock + "\n"
            : trimmedEnd + "\n\n" + currentBlock + "\n";
        return (appended, true);
    }

    /// <summary>
    /// 无痕卸载规则文件中的 Inver 标记块并清理因插入而产生的多余空行。
    /// </summary>
    /// <param name="existingContent">原文件内容。</param>
    /// <returns>卸载后的新内容及是否移除了标记块。</returns>
    public static (string UpdatedContent, bool Removed) Eject(string existingContent)
    {
        string normalized = NormalizeLineEndings(existingContent);
        Match match = RuleBlockRegex().Match(normalized);
        if (!match.Success)
        {
            return (existingContent, false);
        }

        string before = normalized[..match.Index].TrimEnd('\n');
        string after = normalized[(match.Index + match.Length)..].TrimStart('\n');

        string combined = (string.IsNullOrEmpty(before), string.IsNullOrEmpty(after)) switch
        {
            (true, true) => string.Empty,
            (false, true) => before + "\n",
            (true, false) => after.EndsWith('\n') ? after : after + "\n",
            (false, false) => before + "\n\n" + (after.EndsWith('\n') ? after : after + "\n"),
        };

        return (combined, true);
    }

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string EnsureTrailingNewline(string text) =>
        string.IsNullOrEmpty(text) || text.EndsWith('\n') ? text : text + "\n";

    [GeneratedRegex(@"<!--\s*inver:rules:start\s+version=(\d+)\s*-->[\s\S]*?<!--\s*inver:rules:end\s*-->", RegexOptions.Compiled)]
    private static partial Regex RuleBlockRegex();
}

/// <summary>
/// 全局规则文件中 Inver 标记块的检测结果。
/// </summary>
public sealed class RuleBlockInspection
{
    /// <summary>
    /// 是否已注入 Inver 规则标记块。
    /// </summary>
    public bool IsInstalled { get; set; }

    /// <summary>
    /// 已注入规则块的版本号；未注入时为 0。
    /// </summary>
    public int InstalledVersion { get; set; }

    /// <summary>
    /// 已注入规则块是否与当前最新版本完全一致。
    /// </summary>
    public bool IsUpToDate { get; set; }
}
