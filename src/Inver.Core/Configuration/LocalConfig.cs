using Inver.Core.Localization;

namespace Inver.Core.Configuration;

/// <summary>
/// 仅保存在当前开发机本地的 Inver 运行配置。
/// </summary>
public sealed class LocalConfig
{
    /// <summary>
    /// 当前本地配置的模式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 默认扫描开发根目录的最大目录深度。
    /// </summary>
    public const int DEFAULT_SCAN_MAX_DEPTH = 4;

    /// <summary>
    /// 配置文件模式版本。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 本机界面、CLI 输出与默认规则提示词的语言偏好（<c>auto</c> 或任意受支持 BCP-47 代码，如 <c>zh-CN</c>、<c>en-US</c>）。
    /// </summary>
    public string Language { get; set; } = LocalizationService.AUTO_LANGUAGE;

    /// <summary>
    /// 当前设备的唯一稳定标识。
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 面向界面和同步告警展示的当前设备名称。
    /// </summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// 本机开发根目录的绝对路径。
    /// </summary>
    public string DevRoot { get; set; } = string.Empty;

    /// <summary>
    /// 本机基准库存储目录的绝对路径。
    /// </summary>
    public string VaultPath { get; set; } = string.Empty;

    /// <summary>
    /// 可选的基准远端 Git 地址；纯本地模式下为 <c>null</c>。
    /// </summary>
    public string? VaultRemote { get; set; }

    /// <summary>
    /// 基准库运行模式（远端同步或纯本地）。
    /// </summary>
    public VaultMode Mode { get; set; } = VaultMode.Local;

    /// <summary>
    /// 执行无头初始化与冲突协助时的默认 AI Agent。
    /// </summary>
    public AgentKind DefaultAgent { get; set; } = AgentKind.Antigravity;

    /// <summary>
    /// 启动 AI Agent 时是否自动拉起 Inver TUI 的策略。
    /// </summary>
    public AutoLaunchTuiMode AutoLaunchTui { get; set; } = AutoLaunchTuiMode.Always;

    /// <summary>
    /// 扫描开发根目录发现未纳管工程的最大层级深度。
    /// </summary>
    public int ScanMaxDepth { get; set; } = DEFAULT_SCAN_MAX_DEPTH;

    /// <summary>
    /// 可选的本机启用工程 ID 白名单；为空列表表示启用注册表中的全部未归档工程。
    /// </summary>
    public List<string> EnabledProjects { get; set; } = [];

    /// <summary>
    /// 体积护栏与静态体检阈值配置。
    /// </summary>
    public InverLimits Limits { get; set; } = new();

    /// <summary>
    /// 同步护栏与权限授权策略配置。
    /// </summary>
    public SyncPolicyConfig Sync { get; set; } = new();

    /// <summary>
    /// 交互式 TUI 主题与终端输入驱动偏好配置。
    /// </summary>
    public TuiConfig Tui { get; set; } = new();

    /// <summary>
    /// 版本检查与更新策略配置。
    /// </summary>
    public UpdatePolicyConfig Update { get; set; } = new();
}

/// <summary>
/// 同步前置护栏与受控授权策略配置。
/// </summary>
public sealed class SyncPolicyConfig
{
    /// <summary>
    /// 代码仓存在已提交未推送提交时的代码仓辅助推送策略。
    /// </summary>
    public AssistedRepoPushPolicy AssistedRepoPush { get; set; } = AssistedRepoPushPolicy.Ask;

    /// <summary>
    /// 代码仓存在未提交改动时推送工程上下文的交互策略。
    /// </summary>
    public DirtyWorktreePushPolicy DirtyWorktreePush { get; set; } = DirtyWorktreePushPolicy.Ask;

    /// <summary>
    /// 存在归属已完结阶段的过期活跃证据时的处置策略。
    /// </summary>
    public StaleEvidencePolicy StaleEvidence { get; set; } = StaleEvidencePolicy.Ask;

    /// <summary>
    /// 本机代码分支与上下文锚点分支不一致时的推送切换策略。
    /// </summary>
    public BranchSwitchPushPolicy BranchSwitchPush { get; set; } = BranchSwitchPushPolicy.Ask;

    /// <summary>
    /// 拉取工程上下文时是否默认协同执行代码仓库 <c>git pull --ff-only</c>。
    /// </summary>
    public bool AutoPullCode { get; set; } = true;

    /// <summary>
    /// 启动交互式 TUI 时是否在后台自动双向同步基准远端的工程注册表（<c>meta</c>）与上下文远端引用。
    /// </summary>
    public bool AutoSyncMetaOnStartup { get; set; } = true;
}

/// <summary>
/// 代码仓辅助推送（Assisted Repo Push）策略。
/// </summary>
public enum AssistedRepoPushPolicy
{
    /// <summary>
    /// 遇到已提交未推送代码时弹窗请求开发者单次确认。
    /// </summary>
    Ask,

    /// <summary>
    /// 代码仓工作区干净且领先上游时自动代执行 <c>git push</c>（绝不自动 commit）。
    /// </summary>
    Auto,

    /// <summary>
    /// 严格阻断，要求开发者手动推送代码仓。
    /// </summary>
    Off,
}

/// <summary>
/// 代码仓存在未提交改动时推送上下文的策略。
/// </summary>
public enum DirtyWorktreePushPolicy
{
    /// <summary>
    /// 在 TUI 中弹窗二次确认是否临时允许脏工作区推送。
    /// </summary>
    Ask,

    /// <summary>
    /// 严格阻断，不在 TUI 中提供临时放行。
    /// </summary>
    Off,
}

/// <summary>
/// 推送前检测到过期活跃证据时的处置策略。
/// </summary>
public enum StaleEvidencePolicy
{
    /// <summary>
    /// 弹窗提示开发者一键降级至本地临时区或临时放行。
    /// </summary>
    Ask,

    /// <summary>
    /// 自动忽略过期活跃证据提醒并继续推送。
    /// </summary>
    Ignore,

    /// <summary>
    /// 严格阻断，要求先手动清理或降级过期证据。
    /// </summary>
    Off,
}

/// <summary>
/// 本机代码分支与上下文锚点分支不一致时的推送切换策略。
/// </summary>
public enum BranchSwitchPushPolicy
{
    /// <summary>
    /// 在 TUI 中弹窗请求开发者单次确认是否将上下文锚点切换至当前分支；CLI 需显式传参确认。
    /// </summary>
    Ask,

    /// <summary>
    /// 推送时自动允许将上下文锚点切换至当前分支（仍受未推代码、脏工作区、远端上下文领先与防泄漏护栏约束）。
    /// </summary>
    Auto,

    /// <summary>
    /// 严格阻断，不在 TUI 中提供分支切换确认。
    /// </summary>
    Off,
}

/// <summary>
/// 交互式 TUI 界面与输入驱动偏好配置。
/// </summary>
public sealed class TuiConfig
{
    /// <summary>
    /// TUI 全局配色主题。
    /// </summary>
    public TuiThemeMode Theme { get; set; } = TuiThemeMode.Dark;

    /// <summary>
    /// 终端输入输出驱动选择策略。
    /// </summary>
    public TerminalDriverMode TerminalDriver { get; set; } = TerminalDriverMode.Auto;
}

/// <summary>
/// TUI 内置配色主题选项。
/// </summary>
public enum TuiThemeMode
{
    /// <summary>
    /// 统一深色主题，保持主界面与弹窗一致的暗色底。
    /// </summary>
    Dark,

    /// <summary>
    /// Terminal.Gui 默认主题。
    /// </summary>
    Default,
}

/// <summary>
/// Terminal.Gui 终端驱动选择策略。
/// </summary>
public enum TerminalDriverMode
{
    /// <summary>
    /// 自动适配（Windows 优先原生 windows 驱动以支持 Shift+Enter / Ctrl+Enter，其他平台使用 ansi 驱动并协商 Kitty CSI-u）。
    /// </summary>
    Auto,

    /// <summary>
    /// 强制使用 Windows 原生控制台驱动。
    /// </summary>
    Windows,

    /// <summary>
    /// 强制使用跨平台 ANSI / Kitty CSI-u 驱动。
    /// </summary>
    Ansi,
}

/// <summary>
/// 版本检查与更新偏好配置。
/// </summary>
public sealed class UpdatePolicyConfig
{
    /// <summary>
    /// 启动交互式 TUI 时的后台自动版本检查策略。
    /// </summary>
    public AutoUpdateCheckMode AutoCheck { get; set; } = AutoUpdateCheckMode.Auto;
}

/// <summary>
/// TUI 后台自动版本检查策略。
/// </summary>
public enum AutoUpdateCheckMode
{
    /// <summary>
    /// 自动模式：远端同步模式（<see cref="VaultMode.Synced"/>）下启用后台冷却检查，纯本地保密模式（<see cref="VaultMode.Local"/>）下默认关闭不主动外联。
    /// </summary>
    Auto,

    /// <summary>
    /// 始终在 TUI 启动时执行后台冷却检查（不受纯本地模式限制）。
    /// </summary>
    On,

    /// <summary>
    /// 全局关闭自动后台检查，仅在手动执行检查或更新命令时联网。
    /// </summary>
    Off,
}

/// <summary>
/// 基准库的同步运行模式。
/// </summary>
public enum VaultMode
{
    /// <summary>
    /// 关联自定义基准远端以跨设备同步。
    /// </summary>
    Synced,

    /// <summary>
    /// 纯本地保密模式，不关联远端仓库。
    /// </summary>
    Local,
}

/// <summary>
/// 原生支持的 AI Agent 类型。
/// </summary>
public enum AgentKind
{
    /// <summary>
    /// Antigravity CLI（agy）。
    /// </summary>
    Antigravity,

    /// <summary>
    /// Claude Code CLI（claude）。
    /// </summary>
    ClaudeCode,

    /// <summary>
    /// Codex CLI（codex）。
    /// </summary>
    Codex,
}

/// <summary>
/// 统一解析命令行与配置中的 AI Agent 别名（<c>agy</c> / <c>antigravity</c> / <c>gemini</c> / <c>claude</c> / <c>codex</c>）。
/// </summary>
public static class AgentKindParser
{
    /// <summary>
    /// 将用户输入别名规范化为 <see cref="AgentKind"/>，不合法时抛出 <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="alias">Agent 命令行别名。</param>
    /// <returns>对应的枚举值。</returns>
    public static AgentKind ParseAlias(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new ArgumentException("Agent 名称不能为空。", nameof(alias));
        }

        return alias.Trim().ToLowerInvariant() switch
        {
            "agy" or "antigravity" or "gemini" => AgentKind.Antigravity,
            "claude" or "claudecode" or "claude-code" => AgentKind.ClaudeCode,
            "codex" => AgentKind.Codex,
            _ => throw new ArgumentException($"不支持的 Agent 名称: {alias}（支持 agy/antigravity、claude、codex）", nameof(alias)),
        };
    }
}

/// <summary>
/// 启动 AI Agent 时自动拉起 TUI 窗口的策略。
/// </summary>
public enum AutoLaunchTuiMode
{
    /// <summary>
    /// TUI 未运行时始终自动拉起一次。
    /// </summary>
    Always,

    /// <summary>
    /// 仅当前工程存在待同步、冲突或同步告警时拉起。
    /// </summary>
    OnAttention,

    /// <summary>
    /// 关闭自动拉起，仅由用户手动打开 TUI。
    /// </summary>
    Off,
}

/// <summary>
/// 工程上下文内容治理与静态体检的阈值集合。
/// </summary>
public sealed class InverLimits
{
    /// <summary>
    /// 单个活跃证据文件的默认体积上限（5 MiB）。
    /// </summary>
    public const long DEFAULT_MAX_EVIDENCE_FILE_BYTES = 5L * 1024L * 1024L;

    /// <summary>
    /// 单个工程活跃证据目录的默认总体积上限（30 MiB）。
    /// </summary>
    public const long DEFAULT_MAX_EVIDENCE_TOTAL_BYTES = 30L * 1024L * 1024L;

    /// <summary>
    /// 入口文件 STATE.md 的默认推荐最大行数。
    /// </summary>
    public const int DEFAULT_MAX_STATE_LINES = 150;

    /// <summary>
    /// 静态体检低风险档位的默认最大代码行数。
    /// </summary>
    public const int DEFAULT_LOW_RISK_MAX_LOC = 20_000;

    /// <summary>
    /// 静态体检低风险档位的默认最大源码文件数。
    /// </summary>
    public const int DEFAULT_LOW_RISK_MAX_FILES = 200;

    /// <summary>
    /// 静态体检高风险预警的默认最小代码行数。
    /// </summary>
    public const int DEFAULT_HIGH_RISK_MIN_LOC = 80_000;

    /// <summary>
    /// 静态体检高风险预警的默认最小源码文件数。
    /// </summary>
    public const int DEFAULT_HIGH_RISK_MIN_FILES = 600;

    /// <summary>
    /// 单个活跃证据文件允许的最大字节数。
    /// </summary>
    public long MaxEvidenceFileBytes { get; set; } = DEFAULT_MAX_EVIDENCE_FILE_BYTES;

    /// <summary>
    /// 单个工程活跃证据目录允许的最大总字节数。
    /// </summary>
    public long MaxEvidenceTotalBytes { get; set; } = DEFAULT_MAX_EVIDENCE_TOTAL_BYTES;

    /// <summary>
    /// 入口文件 STATE.md 触发精简提醒的行数阈值。
    /// </summary>
    public int MaxStateLines { get; set; } = DEFAULT_MAX_STATE_LINES;

    /// <summary>
    /// 静态体检判定为低风险的最大代码行数。
    /// </summary>
    public int LowRiskMaxLoc { get; set; } = DEFAULT_LOW_RISK_MAX_LOC;

    /// <summary>
    /// 静态体检判定为低风险的最大源码文件数。
    /// </summary>
    public int LowRiskMaxFiles { get; set; } = DEFAULT_LOW_RISK_MAX_FILES;

    /// <summary>
    /// 静态体检触发高 Token 风险预警的最小代码行数。
    /// </summary>
    public int HighRiskMinLoc { get; set; } = DEFAULT_HIGH_RISK_MIN_LOC;

    /// <summary>
    /// 静态体检触发高 Token 风险预警的最小源码文件数。
    /// </summary>
    public int HighRiskMinFiles { get; set; } = DEFAULT_HIGH_RISK_MIN_FILES;
}
