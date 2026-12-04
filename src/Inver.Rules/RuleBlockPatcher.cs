using System.Globalization;
using System.Text.RegularExpressions;
using Inver.Core.Localization;

namespace Inver.Rules;

/// <summary>
/// 负责在全局规则 Markdown 文件中幂等注入、跨语言原地切换/升级与无痕卸载带版本和语言标记的 Inver 规则块。
/// </summary>
public static partial class RuleBlockPatcher
{
    /// <summary>
    /// 当前内置规则块的版本号。
    /// </summary>
    public const int CURRENT_RULE_VERSION = 1;

    private const string END_MARKER = "<!-- inver:rules:end -->";

    /// <summary>
    /// 生成指定语言与当前版本的标准极简 Inver 规则块文本（统一 LF 换行）。
    /// </summary>
    /// <param name="language">目标规则提示词语言（默认简体中文）。</param>
    /// <returns>完整带起止标记的规则块。</returns>
    public static string BuildCurrentBlock(ResolvedLanguage language = ResolvedLanguage.ZhCn)
    {
        string langCode = LanguageResolver.ToCode(language);
        string startMarker = $"<!-- inver:rules:start version={CURRENT_RULE_VERSION} lang={langCode} -->";

        return language switch
        {
            ResolvedLanguage.EnUs =>
                $"{startMarker}\n" +
                "# Inver Project Context Protocol\n\n" +
                "- Before starting or resuming work in a Managed Project, call `inver_bootstrap` via the `inver` MCP server to load the current phase, Repo Anchor status, active Sync Alerts, `STATE.md`, and file index; read specific plans or notes on demand via `inver_read` instead of scanning everything.\n" +
                "- Maintain plans, research notes, progress updates, and archives through `inver_write` and `inver_archive`; never create ad-hoc untracked context folders inside the code repository.\n" +
                "- Register lightweight cross-device verification artifacts via `inver_evidence_register` bound to the active phase; call `inver_phase_close` when finishing a phase and demote or clean stale evidence via `inver_evidence_demote` / `inver_evidence_clean`.\n" +
                "- Query local isolated paths for Sealed Secrets via `inver_secret_list` only; never write plaintext secrets or tokens into regular context documents or source files.\n" +
                END_MARKER,

            _ =>
                $"{startMarker}\n" +
                "# Inver 工程上下文规范\n\n" +
                "- 开展或恢复受管工程任务前，优先调用 `inver` MCP 的 `inver_bootstrap` 获取当前阶段、代码锚点、未决告警与文档索引，按需调用 `inver_read` 定向读取，避免全量扫描。\n" +
                "- 涉及实施计划、调研笔记、阶段进度与交接信息时，通过 `inver_write` / `inver_archive` 维护；不要在代码仓库内自行创建未跟踪的上下文目录。\n" +
                "- 验证期产生的轻量跨机证据通过 `inver_evidence_register` 绑定当前阶段；阶段结束时必须调用 `inver_phase_close`，并将过期证据降级至本机临时区或清理。\n" +
                "- 敏感凭据仅通过 `inver_secret_list` 查询本地路径，严禁将任何密钥明文写入普通文档或代码。\n" +
                END_MARKER,
        };
    }

    /// <summary>
    /// 检测给定规则文件内容中是否已挂载 Inver 规则块、其版本号与语言标签，并判断是否与期望语言版本一致。
    /// </summary>
    /// <param name="content">现有规则文件内容。</param>
    /// <param name="expectedLanguage">可选的期望语言；为 <c>null</c> 时只要与已装语言的当前模板一致即视为最新。</param>
    /// <returns>规则块检测状态。</returns>
    public static RuleBlockInspection Inspect(string? content, ResolvedLanguage? expectedLanguage = null)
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

        string? rawLang = match.Groups[2].Success && !string.IsNullOrWhiteSpace(match.Groups[2].Value)
            ? match.Groups[2].Value.Trim()
            : null;
        ResolvedLanguage? installedLang = TryParseInstalledLanguage(rawLang);

        ResolvedLanguage compareLang = expectedLanguage ?? installedLang ?? ResolvedLanguage.ZhCn;
        string expectedBlock = BuildCurrentBlock(compareLang);
        string actualNormalized = NormalizeLineEndings(match.Value);

        return new RuleBlockInspection
        {
            IsInstalled = true,
            InstalledVersion = version,
            InstalledLanguage = installedLang,
            InstalledLanguageCode = rawLang ?? "legacy",
            IsUpToDate = version == CURRENT_RULE_VERSION
                && string.Equals(actualNormalized, expectedBlock, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// 将指定语言与当前版本的规则块幂等注入、升级或跨语言原地替换到指定文本内容中，绝不修改标记块外的用户内容。
    /// </summary>
    /// <param name="existingContent">原文件内容；文件不存在时可传空字符串。</param>
    /// <param name="language">目标规则提示词语言（默认简体中文）。</param>
    /// <returns>补丁后的新内容及是否发生了变更。</returns>
    public static (string UpdatedContent, bool Changed) InjectOrUpgrade(
        string existingContent,
        ResolvedLanguage language = ResolvedLanguage.ZhCn)
    {
        string normalized = NormalizeLineEndings(existingContent);
        string currentBlock = BuildCurrentBlock(language);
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

    private static ResolvedLanguage? TryParseInstalledLanguage(string? rawLang)
    {
        if (string.IsNullOrWhiteSpace(rawLang))
        {
            return null;
        }

        try
        {
            return LanguageResolver.ParseResolved(rawLang);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string EnsureTrailingNewline(string text) =>
        string.IsNullOrEmpty(text) || text.EndsWith('\n') ? text : text + "\n";

    // 同时兼容无 lang 属性的历史标记头与新版带 lang=zh-CN / lang=en-US 的标记头。
    [GeneratedRegex(@"<!--\s*inver:rules:start\s+version=(\d+)(?:\s+lang=([A-Za-z0-9_-]+))?\s*-->[\s\S]*?<!--\s*inver:rules:end\s*-->", RegexOptions.Compiled)]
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
    /// 已识别的规则块语言；未标明语言的历史块为 <c>null</c>。
    /// </summary>
    public ResolvedLanguage? InstalledLanguage { get; set; }

    /// <summary>
    /// 原始语言标签（如 <c>zh-CN</c>、<c>en-US</c> 或 <c>legacy</c>）。
    /// </summary>
    public string? InstalledLanguageCode { get; set; }

    /// <summary>
    /// 已注入规则块是否与目标语言和当前最新版本完全一致。
    /// </summary>
    public bool IsUpToDate { get; set; }
}
