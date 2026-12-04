using System.Collections.Frozen;
using System.Globalization;

namespace Inver.Core.Localization;

/// <summary>
/// 轻量、无外部文件依赖的多语言字符串解析器，支持进程级默认语言与实例级覆写。
/// </summary>
public sealed class InverLocalizer
{
    private static readonly Lock GlobalLock = new();
    private static InverLocalizer _current = new(LanguageResolver.Resolve());

    private readonly FrozenDictionary<string, string> _primary;
    private readonly FrozenDictionary<string, string> _fallback;

    /// <summary>
    /// 按指定落地语言初始化本地化器。
    /// </summary>
    /// <param name="language">已解析语言。</param>
    public InverLocalizer(ResolvedLanguage language)
    {
        Language = language;
        _primary = LocalizationCatalog.GetCatalog(language);
        _fallback = LocalizationCatalog.EnUs;
    }

    /// <summary>
    /// 当前进程默认的全局本地化器实例。
    /// </summary>
    public static InverLocalizer Current
    {
        get
        {
            lock (GlobalLock)
            {
                return _current;
            }
        }
    }

    /// <summary>
    /// 当前本地化器生效的语言。
    /// </summary>
    public ResolvedLanguage Language { get; }

    /// <summary>
    /// 切换当前进程默认的全局本地化器语言。
    /// </summary>
    /// <param name="language">目标语言。</param>
    public static void SetCurrentLanguage(ResolvedLanguage language)
    {
        lock (GlobalLock)
        {
            _current = new InverLocalizer(language);
        }
    }

    /// <summary>
    /// 按键获取本地化文本；若主键缺失则优雅回退至英文词条，最终回退至键名本身。
    /// </summary>
    /// <param name="key">词条键名。</param>
    /// <returns>本地化文本。</returns>
    public string Get(string key)
    {
        if (_primary.TryGetValue(key, out string? value))
        {
            return value;
        }

        return _fallback.TryGetValue(key, out string? fallbackValue)
            ? fallbackValue
            : key;
    }

    /// <summary>
    /// 按键获取模板文本并使用 <see cref="CultureInfo.InvariantCulture"/> 格式化参数。
    /// </summary>
    /// <param name="key">词条键名。</param>
    /// <param name="args">格式化参数。</param>
    /// <returns>格式化后的本地化文本。</returns>
    public string Format(string key, params object[] args)
    {
        string template = Get(key);
        return args.Length == 0
            ? template
            : string.Format(CultureInfo.InvariantCulture, template, args);
    }
}
