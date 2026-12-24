using System.Globalization;
using Inver.Core.Localization;

namespace Inver.Core.Configuration;

/// <summary>
/// 本机配置项在 CLI 与 TUI 配置中心中的所属分组。
/// </summary>
public enum ConfigSection
{
    /// <summary>
    /// 同步护栏与权限授权策略。
    /// </summary>
    Sync,

    /// <summary>
    /// Agent、主题、语言与终端运行偏好。
    /// </summary>
    Runtime,

    /// <summary>
    /// 体积护栏与静态体检阈值（高级项）。
    /// </summary>
    Limits,
}

/// <summary>
/// 单个可配置项的元数据、读写委托与校验规则。
/// </summary>
public sealed class ConfigSettingDefinition
{
    /// <summary>
    /// 规范点分键名（如 <c>sync.assistedRepoPush</c>）。
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// 所属配置分组。
    /// </summary>
    public required ConfigSection Section { get; init; }

    /// <summary>
    /// 展示标签对应的多语言资源键。
    /// </summary>
    public required string LabelKey { get; init; }

    /// <summary>
    /// 详细说明对应的多语言资源键。
    /// </summary>
    public required string DescriptionKey { get; init; }

    /// <summary>
    /// 合法枚举或布尔候选值集合；自由数值或语言项为空。
    /// </summary>
    public IReadOnlyList<string>? AllowedValues { get; init; }

    /// <summary>
    /// 默认值字符串表示。
    /// </summary>
    public required string DefaultValue { get; init; }

    /// <summary>
    /// 读取配置对象中当前值的委托。
    /// </summary>
    public required Func<LocalConfig, string> Getter { get; init; }

    /// <summary>
    /// 解析校验并写回配置对象的委托。
    /// </summary>
    public required Action<LocalConfig, string, ILocalizationService> Setter { get; init; }

    /// <summary>
    /// 重置为默认值的委托。
    /// </summary>
    public required Action<LocalConfig> Resetter { get; init; }
}

/// <summary>
/// 统一托管 <see cref="LocalConfig"/> 全部可配项的定义、解析校验与默认值，供 CLI <c>inver config</c> 与 TUI <c>Config</c> 共用。
/// </summary>
public static class LocalConfigSettingCatalog
{
    private const int MIN_SCAN_DEPTH = 1;
    private const int MAX_SCAN_DEPTH = 16;
    private const long MIN_EVIDENCE_BYTES = 1024L;
    private const int MIN_STATE_LINES = 20;
    private const int MIN_LOW_RISK_LOC = 100;
    private const int MIN_LOW_RISK_FILES = 1;
    private const int MIN_HIGH_RISK_LOC = 1_000;
    private const int MIN_HIGH_RISK_FILES = 10;

    private static readonly IReadOnlyList<ConfigSettingDefinition> Definitions =
    [
        new()
        {
            Key = "sync.assistedRepoPush",
            Section = ConfigSection.Sync,
            LabelKey = "config.key.sync.assistedRepoPush.label",
            DescriptionKey = "config.key.sync.assistedRepoPush.desc",
            AllowedValues = ["ask", "auto", "off"],
            DefaultValue = "ask",
            Getter = cfg => FormatCamelEnum(cfg.Sync.AssistedRepoPush),
            Setter = (cfg, raw, _) => cfg.Sync.AssistedRepoPush = ParseEnum<AssistedRepoPushPolicy>(raw, "sync.assistedRepoPush"),
            Resetter = cfg => cfg.Sync.AssistedRepoPush = AssistedRepoPushPolicy.Ask,
        },
        new()
        {
            Key = "sync.dirtyWorktreePush",
            Section = ConfigSection.Sync,
            LabelKey = "config.key.sync.dirtyWorktreePush.label",
            DescriptionKey = "config.key.sync.dirtyWorktreePush.desc",
            AllowedValues = ["ask", "off"],
            DefaultValue = "ask",
            Getter = cfg => FormatCamelEnum(cfg.Sync.DirtyWorktreePush),
            Setter = (cfg, raw, _) => cfg.Sync.DirtyWorktreePush = ParseEnum<DirtyWorktreePushPolicy>(raw, "sync.dirtyWorktreePush"),
            Resetter = cfg => cfg.Sync.DirtyWorktreePush = DirtyWorktreePushPolicy.Ask,
        },
        new()
        {
            Key = "sync.staleEvidence",
            Section = ConfigSection.Sync,
            LabelKey = "config.key.sync.staleEvidence.label",
            DescriptionKey = "config.key.sync.staleEvidence.desc",
            AllowedValues = ["ask", "ignore", "off"],
            DefaultValue = "ask",
            Getter = cfg => FormatCamelEnum(cfg.Sync.StaleEvidence),
            Setter = (cfg, raw, _) => cfg.Sync.StaleEvidence = ParseEnum<StaleEvidencePolicy>(raw, "sync.staleEvidence"),
            Resetter = cfg => cfg.Sync.StaleEvidence = StaleEvidencePolicy.Ask,
        },
        new()
        {
            Key = "sync.branchSwitchPush",
            Section = ConfigSection.Sync,
            LabelKey = "config.key.sync.branchSwitchPush.label",
            DescriptionKey = "config.key.sync.branchSwitchPush.desc",
            AllowedValues = ["ask", "auto", "off"],
            DefaultValue = "ask",
            Getter = cfg => FormatCamelEnum(cfg.Sync.BranchSwitchPush),
            Setter = (cfg, raw, _) => cfg.Sync.BranchSwitchPush = ParseEnum<BranchSwitchPushPolicy>(raw, "sync.branchSwitchPush"),
            Resetter = cfg => cfg.Sync.BranchSwitchPush = BranchSwitchPushPolicy.Ask,
        },
        new()
        {
            Key = "sync.autoPullCode",
            Section = ConfigSection.Sync,
            LabelKey = "config.key.sync.autoPullCode.label",
            DescriptionKey = "config.key.sync.autoPullCode.desc",
            AllowedValues = ["true", "false"],
            DefaultValue = "true",
            Getter = cfg => cfg.Sync.AutoPullCode ? "true" : "false",
            Setter = (cfg, raw, _) => cfg.Sync.AutoPullCode = ParseBool(raw, "sync.autoPullCode"),
            Resetter = cfg => cfg.Sync.AutoPullCode = true,
        },
        new()
        {
            Key = "sync.autoSyncMetaOnStartup",
            Section = ConfigSection.Sync,
            LabelKey = "config.key.sync.autoSyncMetaOnStartup.label",
            DescriptionKey = "config.key.sync.autoSyncMetaOnStartup.desc",
            AllowedValues = ["true", "false"],
            DefaultValue = "true",
            Getter = cfg => cfg.Sync.AutoSyncMetaOnStartup ? "true" : "false",
            Setter = (cfg, raw, _) => cfg.Sync.AutoSyncMetaOnStartup = ParseBool(raw, "sync.autoSyncMetaOnStartup"),
            Resetter = cfg => cfg.Sync.AutoSyncMetaOnStartup = true,
        },
        new()
        {
            Key = "agent.default",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.agent.default.label",
            DescriptionKey = "config.key.agent.default.desc",
            AllowedValues = ["antigravity", "claudeCode", "codex"],
            DefaultValue = "antigravity",
            Getter = cfg => FormatCamelEnum(cfg.DefaultAgent),
            Setter = (cfg, raw, _) => cfg.DefaultAgent = AgentKindParser.ParseAlias(raw),
            Resetter = cfg => cfg.DefaultAgent = AgentKind.Antigravity,
        },
        new()
        {
            Key = "tui.theme",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.tui.theme.label",
            DescriptionKey = "config.key.tui.theme.desc",
            AllowedValues = ["dark", "default"],
            DefaultValue = "dark",
            Getter = cfg => FormatCamelEnum(cfg.Tui.Theme),
            Setter = (cfg, raw, _) => cfg.Tui.Theme = ParseEnum<TuiThemeMode>(raw, "tui.theme"),
            Resetter = cfg => cfg.Tui.Theme = TuiThemeMode.Dark,
        },
        new()
        {
            Key = "tui.driver",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.tui.driver.label",
            DescriptionKey = "config.key.tui.driver.desc",
            AllowedValues = ["auto", "windows", "ansi"],
            DefaultValue = "auto",
            Getter = cfg => FormatCamelEnum(cfg.Tui.TerminalDriver),
            Setter = (cfg, raw, _) => cfg.Tui.TerminalDriver = ParseEnum<TerminalDriverMode>(raw, "tui.driver"),
            Resetter = cfg => cfg.Tui.TerminalDriver = TerminalDriverMode.Auto,
        },
        new()
        {
            Key = "tui.autoLaunch",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.tui.autoLaunch.label",
            DescriptionKey = "config.key.tui.autoLaunch.desc",
            AllowedValues = ["always", "onAttention", "off"],
            DefaultValue = "always",
            Getter = cfg => FormatCamelEnum(cfg.AutoLaunchTui),
            Setter = (cfg, raw, _) => cfg.AutoLaunchTui = ParseAutoLaunch(raw),
            Resetter = cfg => cfg.AutoLaunchTui = AutoLaunchTuiMode.Always,
        },
        new()
        {
            Key = "update.autoCheck",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.update.autoCheck.label",
            DescriptionKey = "config.key.update.autoCheck.desc",
            AllowedValues = ["auto", "on", "off"],
            DefaultValue = "auto",
            Getter = cfg => FormatCamelEnum(cfg.Update.AutoCheck),
            Setter = (cfg, raw, _) => cfg.Update.AutoCheck = ParseEnum<AutoUpdateCheckMode>(raw, "update.autoCheck"),
            Resetter = cfg => cfg.Update.AutoCheck = AutoUpdateCheckMode.Auto,
        },
        new()
        {
            Key = "language",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.language.label",
            DescriptionKey = "config.key.language.desc",
            AllowedValues = null,
            DefaultValue = LocalizationService.AUTO_LANGUAGE,
            Getter = cfg => string.IsNullOrWhiteSpace(cfg.Language) ? LocalizationService.AUTO_LANGUAGE : cfg.Language,
            Setter = (cfg, raw, loc) => cfg.Language = ParseLanguage(raw, loc),
            Resetter = cfg => cfg.Language = LocalizationService.AUTO_LANGUAGE,
        },
        new()
        {
            Key = "scan.maxDepth",
            Section = ConfigSection.Runtime,
            LabelKey = "config.key.scan.maxDepth.label",
            DescriptionKey = "config.key.scan.maxDepth.desc",
            AllowedValues = null,
            DefaultValue = LocalConfig.DEFAULT_SCAN_MAX_DEPTH.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.ScanMaxDepth.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.ScanMaxDepth = ParseIntRange(raw, "scan.maxDepth", MIN_SCAN_DEPTH, MAX_SCAN_DEPTH),
            Resetter = cfg => cfg.ScanMaxDepth = LocalConfig.DEFAULT_SCAN_MAX_DEPTH,
        },
        new()
        {
            Key = "limits.maxEvidenceFileBytes",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.maxEvidenceFileBytes.label",
            DescriptionKey = "config.key.limits.maxEvidenceFileBytes.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_MAX_EVIDENCE_FILE_BYTES.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.MaxEvidenceFileBytes.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.MaxEvidenceFileBytes = ParseMinLong(raw, "limits.maxEvidenceFileBytes", MIN_EVIDENCE_BYTES),
            Resetter = cfg => cfg.Limits.MaxEvidenceFileBytes = InverLimits.DEFAULT_MAX_EVIDENCE_FILE_BYTES,
        },
        new()
        {
            Key = "limits.maxEvidenceTotalBytes",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.maxEvidenceTotalBytes.label",
            DescriptionKey = "config.key.limits.maxEvidenceTotalBytes.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_MAX_EVIDENCE_TOTAL_BYTES.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.MaxEvidenceTotalBytes.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.MaxEvidenceTotalBytes = ParseMinLong(raw, "limits.maxEvidenceTotalBytes", MIN_EVIDENCE_BYTES),
            Resetter = cfg => cfg.Limits.MaxEvidenceTotalBytes = InverLimits.DEFAULT_MAX_EVIDENCE_TOTAL_BYTES,
        },
        new()
        {
            Key = "limits.maxStateLines",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.maxStateLines.label",
            DescriptionKey = "config.key.limits.maxStateLines.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_MAX_STATE_LINES.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.MaxStateLines.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.MaxStateLines = ParseMinInt(raw, "limits.maxStateLines", MIN_STATE_LINES),
            Resetter = cfg => cfg.Limits.MaxStateLines = InverLimits.DEFAULT_MAX_STATE_LINES,
        },
        new()
        {
            Key = "limits.lowRiskMaxLoc",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.lowRiskMaxLoc.label",
            DescriptionKey = "config.key.limits.lowRiskMaxLoc.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_LOW_RISK_MAX_LOC.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.LowRiskMaxLoc.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.LowRiskMaxLoc = ParseMinInt(raw, "limits.lowRiskMaxLoc", MIN_LOW_RISK_LOC),
            Resetter = cfg => cfg.Limits.LowRiskMaxLoc = InverLimits.DEFAULT_LOW_RISK_MAX_LOC,
        },
        new()
        {
            Key = "limits.lowRiskMaxFiles",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.lowRiskMaxFiles.label",
            DescriptionKey = "config.key.limits.lowRiskMaxFiles.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_LOW_RISK_MAX_FILES.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.LowRiskMaxFiles.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.LowRiskMaxFiles = ParseMinInt(raw, "limits.lowRiskMaxFiles", MIN_LOW_RISK_FILES),
            Resetter = cfg => cfg.Limits.LowRiskMaxFiles = InverLimits.DEFAULT_LOW_RISK_MAX_FILES,
        },
        new()
        {
            Key = "limits.highRiskMinLoc",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.highRiskMinLoc.label",
            DescriptionKey = "config.key.limits.highRiskMinLoc.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_HIGH_RISK_MIN_LOC.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.HighRiskMinLoc.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.HighRiskMinLoc = ParseMinInt(raw, "limits.highRiskMinLoc", MIN_HIGH_RISK_LOC),
            Resetter = cfg => cfg.Limits.HighRiskMinLoc = InverLimits.DEFAULT_HIGH_RISK_MIN_LOC,
        },
        new()
        {
            Key = "limits.highRiskMinFiles",
            Section = ConfigSection.Limits,
            LabelKey = "config.key.limits.highRiskMinFiles.label",
            DescriptionKey = "config.key.limits.highRiskMinFiles.desc",
            AllowedValues = null,
            DefaultValue = InverLimits.DEFAULT_HIGH_RISK_MIN_FILES.ToString(CultureInfo.InvariantCulture),
            Getter = cfg => cfg.Limits.HighRiskMinFiles.ToString(CultureInfo.InvariantCulture),
            Setter = (cfg, raw, _) => cfg.Limits.HighRiskMinFiles = ParseMinInt(raw, "limits.highRiskMinFiles", MIN_HIGH_RISK_FILES),
            Resetter = cfg => cfg.Limits.HighRiskMinFiles = InverLimits.DEFAULT_HIGH_RISK_MIN_FILES,
        },
    ];

    private static readonly Dictionary<string, ConfigSettingDefinition> Lookup =
        Definitions.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 全部受支持的配置项定义（按分组顺序排列）。
    /// </summary>
    public static IReadOnlyList<ConfigSettingDefinition> All => Definitions;

    /// <summary>
    /// 按分组筛选配置项定义。
    /// </summary>
    /// <param name="section">配置分组。</param>
    /// <returns>该分组下的配置项列表。</returns>
    public static IReadOnlyList<ConfigSettingDefinition> GetBySection(ConfigSection section) =>
        [.. Definitions.Where(item => item.Section == section)];

    /// <summary>
    /// 按键名（忽略大小写）查找配置项定义。
    /// </summary>
    /// <param name="key">点分配置键名。</param>
    /// <returns>找到时返回定义对象，否则返回 <c>null</c>。</returns>
    public static ConfigSettingDefinition? Find(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        return Lookup.TryGetValue(key.Trim(), out ConfigSettingDefinition? definition)
            ? definition
            : null;
    }

    /// <summary>
    /// 返回配置项当前候选值列表（对 <c>language</c> 动态拼接可用语言代码）。
    /// </summary>
    /// <param name="definition">配置项定义。</param>
    /// <param name="localization">多语言服务。</param>
    /// <returns>候选值列表；无固定枚举时返回 <c>null</c>。</returns>
    public static IReadOnlyList<string>? GetChoices(ConfigSettingDefinition definition, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(localization);

        if (string.Equals(definition.Key, "language", StringComparison.OrdinalIgnoreCase))
        {
            List<string> choices = [LocalizationService.AUTO_LANGUAGE];
            choices.AddRange(localization.AvailableLanguages);
            return choices;
        }

        return definition.AllowedValues;
    }

    /// <summary>
    /// 读取指定配置键的当前字符串值。
    /// </summary>
    /// <param name="config">本机配置对象。</param>
    /// <param name="key">配置键名。</param>
    /// <returns>当前值字符串。</returns>
    public static string GetValue(LocalConfig config, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ConfigSettingDefinition definition = RequireDefinition(key);
        return definition.Getter(config);
    }

    /// <summary>
    /// 校验并更新指定配置键的值。
    /// </summary>
    /// <param name="config">本机配置对象。</param>
    /// <param name="key">配置键名。</param>
    /// <param name="value">新值字符串。</param>
    /// <param name="localization">可选多语言服务。</param>
    /// <returns>规范化写入后的最终字符串值。</returns>
    public static string SetValue(
        LocalConfig config,
        string key,
        string value,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ConfigSettingDefinition definition = RequireDefinition(key);
        ILocalizationService loc = localization ?? LocalizationService.Default;
        definition.Setter(config, value, loc);
        return definition.Getter(config);
    }

    /// <summary>
    /// 将指定配置键重置为默认值。
    /// </summary>
    /// <param name="config">本机配置对象。</param>
    /// <param name="key">配置键名。</param>
    /// <returns>重置后的默认值字符串。</returns>
    public static string ResetValue(LocalConfig config, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ConfigSettingDefinition definition = RequireDefinition(key);
        definition.Resetter(config);
        return definition.Getter(config);
    }

    private static ConfigSettingDefinition RequireDefinition(string key)
    {
        ConfigSettingDefinition? definition = Find(key);
        if (definition is null)
        {
            throw new ArgumentException($"Unknown config key: {key}", nameof(key));
        }

        return definition;
    }

    private static string FormatCamelEnum<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        string raw = value.ToString();
        return raw.Length <= 1
            ? raw.ToLowerInvariant()
            : char.ToLowerInvariant(raw[0]) + raw[1..];
    }

    private static TEnum ParseEnum<TEnum>(string raw, string key)
        where TEnum : struct, Enum
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (Enum.TryParse<TEnum>(trimmed, ignoreCase: true, out TEnum parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        string allowed = string.Join(" | ", Enum.GetValues<TEnum>().Select(FormatCamelEnum));
        throw new ArgumentException($"Invalid value '{raw}' for '{key}'. Allowed: {allowed}");
    }

    private static AutoLaunchTuiMode ParseAutoLaunch(string raw)
    {
        string normalized = (raw ?? string.Empty).Trim().Replace("-", string.Empty, StringComparison.Ordinal);
        return ParseEnum<AutoLaunchTuiMode>(normalized, "tui.autoLaunch");
    }

    private static bool ParseBool(string raw, string key)
    {
        string normalized = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => throw new ArgumentException($"Invalid boolean value '{raw}' for '{key}'. Allowed: true | false"),
        };
    }

    private static string ParseLanguage(string raw, ILocalizationService loc)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)
            || string.Equals(trimmed, LocalizationService.AUTO_LANGUAGE, StringComparison.OrdinalIgnoreCase))
        {
            return LocalizationService.AUTO_LANGUAGE;
        }

        return loc.NormalizeSupportedLanguage(trimmed);
    }

    private static int ParseIntRange(string raw, string key, int min, int max)
    {
        if (!int.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            || value < min
            || value > max)
        {
            throw new ArgumentException($"Invalid integer '{raw}' for '{key}'. Expected {min}..{max}.");
        }

        return value;
    }

    private static int ParseMinInt(string raw, string key, int min)
    {
        if (!int.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            || value < min)
        {
            throw new ArgumentException($"Invalid integer '{raw}' for '{key}'. Expected >= {min}.");
        }

        return value;
    }

    private static long ParseMinLong(string raw, string key, long min)
    {
        if (!long.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
            || value < min)
        {
            throw new ArgumentException($"Invalid integer '{raw}' for '{key}'. Expected >= {min}.");
        }

        return value;
    }
}
