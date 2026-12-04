using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Inver.Core.Localization;

/// <summary>
/// 基于嵌入式 JSON 语言包的统一多语言服务，自动发现所有内置与可选外挂语言资源并按需缓存为不可变查找表。
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    /// <summary>
    /// 覆盖运行语言的环境变量名。
    /// </summary>
    public const string LANG_ENV_VAR = "INVER_LANG";

    /// <summary>
    /// 自动跟随系统区域性的配置标识。
    /// </summary>
    public const string AUTO_LANGUAGE = "auto";

    /// <summary>
    /// 简体中文标准语言代码。
    /// </summary>
    public const string ZH_CN = "zh-CN";

    /// <summary>
    /// 英文标准语言代码（同时作为全局缺省回退语言）。
    /// </summary>
    public const string EN_US = "en-US";

    private const string EMBEDDED_RESOURCE_PREFIX = "Inver.Core.Localization.Resources.";
    private const string JSON_EXTENSION = ".json";

    private readonly Lock _stateLock = new();
    private readonly FrozenDictionary<string, FrozenDictionary<string, string>> _catalogs;
    private readonly FrozenDictionary<string, string> _aliasMap;
    private readonly FrozenDictionary<string, string> _fallbackCatalog;
    private string _currentLanguage;

    /// <summary>
    /// 进程级默认多语言服务单例。
    /// </summary>
    public static LocalizationService Default { get; } = new();

    /// <summary>
    /// 加载全部内嵌语言资源（及可选外置语言包目录）并初始化统一多语言服务。
    /// </summary>
    /// <param name="initialLanguage">可选初始语言代码；为 <c>null</c> 时自动按环境与系统区域性解析。</param>
    /// <param name="externalResourcesDirectory">可选外置语言包目录（存放额外 <c>&lt;lang&gt;.json</c> 文件用于扩展或覆盖）。</param>
    public LocalizationService(string? initialLanguage = null, string? externalResourcesDirectory = null)
    {
        Dictionary<string, FrozenDictionary<string, string>> loaded = LoadAllCatalogs(externalResourcesDirectory);
        if (!loaded.ContainsKey(EN_US))
        {
            throw new InvalidOperationException($"内置语言资源缺少默认回退语言包: {EN_US}");
        }

        _catalogs = loaded.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _fallbackCatalog = _catalogs[EN_US];
        _aliasMap = BuildAliasMap(_catalogs.Keys);
        AvailableLanguages = [.. _catalogs.Keys.OrderBy(code => code, StringComparer.OrdinalIgnoreCase)];

        _currentLanguage = string.IsNullOrWhiteSpace(initialLanguage)
            ? ResolveLanguage()
            : NormalizeSupportedLanguage(initialLanguage);
    }

    /// <inheritdoc />
    public string CurrentLanguage
    {
        get
        {
            lock (_stateLock)
            {
                return _currentLanguage;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> AvailableLanguages { get; }

    /// <inheritdoc />
    public void SetLanguage(string languageCode)
    {
        string normalized = NormalizeSupportedLanguage(languageCode);
        lock (_stateLock)
        {
            _currentLanguage = normalized;
        }
    }

    /// <inheritdoc />
    public bool IsSupported(string languageCode) => TryNormalizeSupported(languageCode) is not null;

    /// <inheritdoc />
    public string NormalizeSupportedLanguage(string rawLanguage)
    {
        string? normalized = TryNormalizeSupported(rawLanguage);
        if (normalized is null)
        {
            string supportedList = string.Join(", ", AvailableLanguages);
            throw new ArgumentException($"不支持的语言代码: {rawLanguage}（当前可用: {supportedList}）", nameof(rawLanguage));
        }

        return normalized;
    }

    /// <inheritdoc />
    public string NormalizeConfigSetting(string rawSetting)
    {
        if (string.IsNullOrWhiteSpace(rawSetting))
        {
            return AUTO_LANGUAGE;
        }

        string trimmed = rawSetting.Trim();
        if (string.Equals(trimmed, AUTO_LANGUAGE, StringComparison.OrdinalIgnoreCase))
        {
            return AUTO_LANGUAGE;
        }

        return NormalizeSupportedLanguage(trimmed);
    }

    /// <inheritdoc />
    public string ResolveLanguage(
        string? cliOverride = null,
        string? configLanguage = null,
        string? environmentOverride = null,
        CultureInfo? uiCulture = null)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            return NormalizeSupportedLanguage(cliOverride);
        }

        string? envValue = environmentOverride ?? Environment.GetEnvironmentVariable(LANG_ENV_VAR);
        if (!string.IsNullOrWhiteSpace(envValue)
            && !string.Equals(envValue.Trim(), AUTO_LANGUAGE, StringComparison.OrdinalIgnoreCase))
        {
            return TryNormalizeSupported(envValue) ?? EN_US;
        }

        if (!string.IsNullOrWhiteSpace(configLanguage)
            && !string.Equals(configLanguage.Trim(), AUTO_LANGUAGE, StringComparison.OrdinalIgnoreCase))
        {
            return TryNormalizeSupported(configLanguage) ?? EN_US;
        }

        return ResolveFromCulture(uiCulture ?? CultureInfo.CurrentUICulture);
    }

    /// <inheritdoc />
    public string GetString(string key) => GetString(key, CurrentLanguage);

    /// <inheritdoc />
    public string GetString(string key, string languageCode)
    {
        string targetCode = TryNormalizeSupported(languageCode) ?? EN_US;
        if (_catalogs.TryGetValue(targetCode, out FrozenDictionary<string, string>? catalog)
            && catalog.TryGetValue(key, out string? value))
        {
            return value;
        }

        return _fallbackCatalog.TryGetValue(key, out string? fallbackValue)
            ? fallbackValue
            : key;
    }

    /// <inheritdoc />
    public string Format(string key, params object[] args) => FormatForLanguage(key, CurrentLanguage, args);

    /// <inheritdoc />
    public string FormatForLanguage(string key, string languageCode, params object[] args)
    {
        string template = GetString(key, languageCode);
        return args.Length == 0
            ? template
            : string.Format(CultureInfo.InvariantCulture, template, args);
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> GetCatalog(string languageCode)
    {
        string normalized = NormalizeSupportedLanguage(languageCode);
        return _catalogs[normalized];
    }

    private string? TryNormalizeSupported(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string canonicalCandidate = raw.Trim().Replace('_', '-');
        if (_aliasMap.TryGetValue(canonicalCandidate, out string? aliased))
        {
            return aliased;
        }

        // 支持按主语言前缀自动匹配（例如 en-GB -> en-US、zh-Hans -> zh-CN）。
        int dashIndex = canonicalCandidate.IndexOf('-');
        string primarySubtag = dashIndex > 0 ? canonicalCandidate[..dashIndex] : canonicalCandidate;
        return _aliasMap.TryGetValue(primarySubtag, out string? byPrimary)
            ? byPrimary
            : null;
    }

    private string ResolveFromCulture(CultureInfo culture)
    {
        return TryNormalizeSupported(culture.Name)
            ?? TryNormalizeSupported(culture.TwoLetterISOLanguageName)
            ?? EN_US;
    }

    private static Dictionary<string, FrozenDictionary<string, string>> LoadAllCatalogs(string? externalDir)
    {
        Dictionary<string, Dictionary<string, string>> rawByLang = new(StringComparer.OrdinalIgnoreCase);
        Assembly assembly = typeof(LocalizationService).Assembly;

        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(EMBEDDED_RESOURCE_PREFIX, StringComparison.Ordinal)
                || !resourceName.EndsWith(JSON_EXTENSION, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string langCode = resourceName[EMBEDDED_RESOURCE_PREFIX.Length..^JSON_EXTENSION.Length];
            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            Dictionary<string, string>? entries = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
            if (entries is not null)
            {
                rawByLang[langCode] = entries;
            }
        }

        if (!string.IsNullOrWhiteSpace(externalDir) && Directory.Exists(externalDir))
        {
            foreach (string filePath in Directory.EnumerateFiles(externalDir, "*" + JSON_EXTENSION, SearchOption.TopDirectoryOnly))
            {
                string langCode = Path.GetFileNameWithoutExtension(filePath);
                using FileStream stream = File.OpenRead(filePath);
                Dictionary<string, string>? externalEntries = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
                if (externalEntries is null)
                {
                    continue;
                }

                if (!rawByLang.TryGetValue(langCode, out Dictionary<string, string>? target))
                {
                    target = new Dictionary<string, string>(StringComparer.Ordinal);
                    rawByLang[langCode] = target;
                }

                foreach (KeyValuePair<string, string> pair in externalEntries)
                {
                    target[pair.Key] = pair.Value;
                }
            }
        }

        Dictionary<string, FrozenDictionary<string, string>> frozen = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, Dictionary<string, string>> pair in rawByLang)
        {
            frozen[pair.Key] = pair.Value.ToFrozenDictionary(StringComparer.Ordinal);
        }

        return frozen;
    }

    private static FrozenDictionary<string, string> BuildAliasMap(IEnumerable<string> availableCodes)
    {
        Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);

        foreach (string code in availableCodes)
        {
            aliases[code] = code;
            aliases[code.Replace("-", string.Empty, StringComparison.Ordinal)] = code;

            int dashIndex = code.IndexOf('-');
            if (dashIndex > 0)
            {
                string primary = code[..dashIndex];
                aliases.TryAdd(primary, code);
            }
        }

        if (aliases.ContainsKey(ZH_CN))
        {
            aliases.TryAdd("cn", ZH_CN);
        }

        return aliases.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
