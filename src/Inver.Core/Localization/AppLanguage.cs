using System.Globalization;

namespace Inver.Core.Localization;

/// <summary>
/// 供本机配置持久化的语言偏好设置。
/// </summary>
public enum AppLanguage
{
    /// <summary>
    /// 自动跟随操作系统区域性（中文区域采用简体中文，其余采用英文）。
    /// </summary>
    Auto,

    /// <summary>
    /// 强制使用简体中文（zh-CN）。
    /// </summary>
    ZhCn,

    /// <summary>
    /// 强制使用英文（en-US）。
    /// </summary>
    EnUs,
}

/// <summary>
/// 已解析落地的具体运行语言。
/// </summary>
public enum ResolvedLanguage
{
    /// <summary>
    /// 简体中文（zh-CN）。
    /// </summary>
    ZhCn,

    /// <summary>
    /// 英文（en-US）。
    /// </summary>
    EnUs,
}

/// <summary>
/// 负责按优先级（命令行参数 &gt; 环境变量 &gt; 本机配置 &gt; 操作系统区域性）解析最终运行语言与标准语言代码。
/// </summary>
public static class LanguageResolver
{
    /// <summary>
    /// 用于覆盖运行语言的环境变量名。
    /// </summary>
    public const string LANG_ENV_VAR = "INVER_LANG";

    /// <summary>
    /// 简体中文标准标签。
    /// </summary>
    public const string ZH_CN_CODE = "zh-CN";

    /// <summary>
    /// 英文标准标签。
    /// </summary>
    public const string EN_US_CODE = "en-US";

    /// <summary>
    /// 按优先级解析最终生效的具体语言。
    /// </summary>
    /// <param name="cliLanguageOverride">可选的命令行显式语言参数（如 <c>zh</c>、<c>en</c>、<c>zh-CN</c>、<c>en-US</c>）。</param>
    /// <param name="configLanguage">本机配置中保存的语言偏好。</param>
    /// <param name="environmentOverride">可选的环境变量覆盖值；为 <c>null</c> 时自动读取 <c>INVER_LANG</c>。</param>
    /// <param name="uiCulture">可选的操作系统 UI 区域性；为 <c>null</c> 时读取 <see cref="CultureInfo.CurrentUICulture"/>。</param>
    /// <returns>最终生效语言。</returns>
    public static ResolvedLanguage Resolve(
        string? cliLanguageOverride = null,
        AppLanguage configLanguage = AppLanguage.Auto,
        string? environmentOverride = null,
        CultureInfo? uiCulture = null)
    {
        if (!string.IsNullOrWhiteSpace(cliLanguageOverride))
        {
            return ParseResolved(cliLanguageOverride);
        }

        string? envValue = environmentOverride ?? Environment.GetEnvironmentVariable(LANG_ENV_VAR);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            return ParseResolved(envValue);
        }

        return configLanguage switch
        {
            AppLanguage.ZhCn => ResolvedLanguage.ZhCn,
            AppLanguage.EnUs => ResolvedLanguage.EnUs,
            _ => ResolveFromCulture(uiCulture ?? CultureInfo.CurrentUICulture),
        };
    }

    /// <summary>
    /// 解析可为 <c>auto</c> 的配置级语言字符串。
    /// </summary>
    /// <param name="raw">原始语言字符串。</param>
    /// <returns>对应的 <see cref="AppLanguage"/>。</returns>
    public static AppLanguage ParseConfigLanguage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("语言参数不能为空（支持 auto / zh / en）。", nameof(raw));
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "auto" => AppLanguage.Auto,
            "zh" or "zh-cn" or "zh_cn" or "cn" => AppLanguage.ZhCn,
            "en" or "en-us" or "en_us" => AppLanguage.EnUs,
            _ => throw new ArgumentException($"不支持的语言设置: {raw}（支持 auto、zh/zh-CN、en/en-US）", nameof(raw)),
        };
    }

    /// <summary>
    /// 解析具体语言字符串（不允许 <c>auto</c>）。
    /// </summary>
    /// <param name="raw">原始语言字符串。</param>
    /// <returns>具体语言枚举。</returns>
    public static ResolvedLanguage ParseResolved(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("语言参数不能为空（支持 zh / en）。", nameof(raw));
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "zh" or "zh-cn" or "zh_cn" or "zh-hans" or "cn" => ResolvedLanguage.ZhCn,
            "en" or "en-us" or "en_us" or "en-gb" => ResolvedLanguage.EnUs,
            _ => throw new ArgumentException($"不支持的语言代码: {raw}（支持 zh/zh-CN、en/en-US）", nameof(raw)),
        };
    }

    /// <summary>
    /// 将已解析语言转为标准 BCP-47 标签（<c>zh-CN</c> 或 <c>en-US</c>）。
    /// </summary>
    /// <param name="language">已解析语言。</param>
    /// <returns>标准语言标签。</returns>
    public static string ToCode(ResolvedLanguage language) => language switch
    {
        ResolvedLanguage.ZhCn => ZH_CN_CODE,
        ResolvedLanguage.EnUs => EN_US_CODE,
        _ => EN_US_CODE,
    };

    private static ResolvedLanguage ResolveFromCulture(CultureInfo culture)
    {
        string name = culture.Name;
        return name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? ResolvedLanguage.ZhCn
            : ResolvedLanguage.EnUs;
    }
}
