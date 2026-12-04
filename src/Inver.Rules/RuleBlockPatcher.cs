using System.Globalization;
using System.Text.RegularExpressions;
using Inver.Core.Localization;

namespace Inver.Rules;

/// <summary>
/// 负责在全局规则 Markdown 文件中幂等注入、跨语言原地切换/升级与无痕卸载带版本和语言标记的 Inver 规则块；规则正文统一由语言服务提供。
/// </summary>
public static partial class RuleBlockPatcher
{
    /// <summary>
    /// 当前内置规则块的版本号。
    /// </summary>
    public const int CURRENT_RULE_VERSION = 3;

    private const string RULE_BODY_RESOURCE_KEY = "rules.template.body";
    private const string END_MARKER = "<!-- inver:rules:end -->";
    private const string LEGACY_LANG_CODE = "legacy";

    /// <summary>
    /// 从统一语言服务获取指定语言的正文，并封装为带版本与语言起止标记的标准 Inver 规则块。
    /// </summary>
    /// <param name="languageCode">目标规则提示词语言代码（未提供时跟随语言服务当前语言）。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <returns>完整带起止标记的规则块。</returns>
    public static string BuildCurrentBlock(
        string? languageCode = null,
        ILocalizationService? localization = null)
    {
        ILocalizationService loc = localization ?? LocalizationService.Default;
        string canonicalLang = string.IsNullOrWhiteSpace(languageCode)
            ? loc.CurrentLanguage
            : loc.NormalizeSupportedLanguage(languageCode);

        string body = NormalizeLineEndings(loc.GetString(RULE_BODY_RESOURCE_KEY, canonicalLang)).TrimEnd('\n');
        string startMarker = $"<!-- inver:rules:start version={CURRENT_RULE_VERSION} lang={canonicalLang} -->";
        return $"{startMarker}\n{body}\n{END_MARKER}";
    }

    /// <summary>
    /// 检测给定规则文件内容中是否已挂载 Inver 规则块、其版本号与语言标签，并判断是否与期望语言版本一致。
    /// </summary>
    /// <param name="content">现有规则文件内容。</param>
    /// <param name="expectedLanguageCode">可选的期望语言代码；为 <c>null</c> 时只要与已装语言的当前模板一致即视为最新。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <returns>规则块检测状态。</returns>
    public static RuleBlockInspection Inspect(
        string? content,
        string? expectedLanguageCode = null,
        ILocalizationService? localization = null)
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

        ILocalizationService loc = localization ?? LocalizationService.Default;
        int version = int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;

        string? rawLang = match.Groups[2].Success && !string.IsNullOrWhiteSpace(match.Groups[2].Value)
            ? match.Groups[2].Value.Trim()
            : null;

        string? installedCanonicalLang = rawLang is not null && loc.IsSupported(rawLang)
            ? loc.NormalizeSupportedLanguage(rawLang)
            : null;

        string compareLang = !string.IsNullOrWhiteSpace(expectedLanguageCode)
            ? loc.NormalizeSupportedLanguage(expectedLanguageCode)
            : installedCanonicalLang ?? loc.CurrentLanguage;

        string expectedBlock = BuildCurrentBlock(compareLang, loc);
        string actualNormalized = NormalizeLineEndings(match.Value);

        return new RuleBlockInspection
        {
            IsInstalled = true,
            InstalledVersion = version,
            InstalledLanguageCode = installedCanonicalLang ?? rawLang ?? LEGACY_LANG_CODE,
            IsUpToDate = version == CURRENT_RULE_VERSION
                && string.Equals(actualNormalized, expectedBlock, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// 将指定语言与当前版本的规则块幂等注入、升级或跨语言原地替换到指定文本内容中，绝不修改标记块外的用户内容。
    /// </summary>
    /// <param name="existingContent">原文件内容；文件不存在时可传空字符串。</param>
    /// <param name="languageCode">目标规则提示词语言代码（未提供时跟随语言服务当前语言）。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <returns>补丁后的新内容及是否发生了变更。</returns>
    public static (string UpdatedContent, bool Changed) InjectOrUpgrade(
        string existingContent,
        string? languageCode = null,
        ILocalizationService? localization = null)
    {
        string normalized = NormalizeLineEndings(existingContent);
        string currentBlock = BuildCurrentBlock(languageCode, localization);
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

    // 同时兼容无 lang 属性的历史标记头与新版带 lang=zh-CN / lang=en-US 等任意 BCP-47 标签的标记头。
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
    /// 已识别的标准语言代码（如 <c>zh-CN</c>、<c>en-US</c> 或历史标记 <c>legacy</c>）。
    /// </summary>
    public string? InstalledLanguageCode { get; set; }

    /// <summary>
    /// 已注入规则块是否与目标语言和当前最新版本完全一致。
    /// </summary>
    public bool IsUpToDate { get; set; }
}
