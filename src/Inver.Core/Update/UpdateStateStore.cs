using System.Text.Json;
using Inver.Core.Configuration;

namespace Inver.Core.Update;

/// <summary>
/// 管理与 <c>config.json</c> 同级存放的版本检查冷却缓存（<c>update-state.json</c>），绝不写入配置文件或基准库。
/// </summary>
public sealed class UpdateStateStore
{
    /// <summary>
    /// 版本检查缓存文件名。
    /// </summary>
    public const string STATE_FILE_NAME = "update-state.json";

    /// <summary>
    /// 后台自动版本检查的默认冷却小时数。
    /// </summary>
    public const int DEFAULT_COOLDOWN_HOURS = 24;

    private readonly string _statePath;

    /// <summary>
    /// 使用显式路径或默认本机配置同级路径初始化缓存存取器。
    /// </summary>
    /// <param name="statePath">可选显式缓存文件路径；为空时存放于默认配置目录下。</param>
    public UpdateStateStore(string? statePath = null)
    {
        _statePath = string.IsNullOrWhiteSpace(statePath)
            ? GetDefaultStatePath()
            : Path.GetFullPath(statePath);
    }

    /// <summary>
    /// 当前缓存文件的绝对路径。
    /// </summary>
    public string StatePath => _statePath;

    /// <summary>
    /// 解析默认版本检查缓存文件的绝对路径（始终与当前生效的 <c>config.json</c> 同级）。
    /// </summary>
    /// <returns>缓存文件绝对路径。</returns>
    public static string GetDefaultStatePath()
    {
        string configPath = LocalConfigStore.GetDefaultConfigPath();
        string configDir = Path.GetDirectoryName(configPath) ?? Environment.CurrentDirectory;
        return Path.Combine(configDir, STATE_FILE_NAME);
    }

    /// <summary>
    /// 根据本机配置策略判定当前是否允许在 TUI 启动时执行后台自动版本检查。
    /// </summary>
    /// <param name="config">当前本机配置。</param>
    /// <returns>允许后台自动检查时返回 <c>true</c>。</returns>
    public static bool ShouldAutoCheck(LocalConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.Update.AutoCheck switch
        {
            AutoUpdateCheckMode.On => true,
            AutoUpdateCheckMode.Off => false,
            _ => config.Mode == VaultMode.Synced,
        };
    }

    /// <summary>
    /// 判定给定缓存快照是否仍处于冷却窗口内。
    /// </summary>
    /// <param name="snapshot">已保存的检查快照。</param>
    /// <param name="nowUtc">当前 UTC 时间。</param>
    /// <param name="cooldown">冷却时长；为空时使用默认 24 小时。</param>
    /// <returns>在冷却期内返回 <c>true</c>。</returns>
    public static bool IsCooldownActive(
        UpdateStateSnapshot? snapshot,
        DateTimeOffset nowUtc,
        TimeSpan? cooldown = null)
    {
        if (snapshot?.LastCheckedUtc is null)
        {
            return false;
        }

        TimeSpan effectiveCooldown = cooldown ?? TimeSpan.FromHours(DEFAULT_COOLDOWN_HOURS);
        if (effectiveCooldown <= TimeSpan.Zero)
        {
            return false;
        }

        TimeSpan elapsed = nowUtc - snapshot.LastCheckedUtc.Value;
        return elapsed >= TimeSpan.Zero && elapsed < effectiveCooldown;
    }

    /// <summary>
    /// 异步读取缓存快照；若文件不存在或损坏则安全返回 <c>null</c>。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>反序列化后的快照对象，或不可用时返回 <c>null</c>。</returns>
    public async Task<UpdateStateSnapshot?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_statePath))
        {
            return null;
        }

        try
        {
            string json = await File.ReadAllTextAsync(_statePath, InverFileStore.Utf8NoBom, cancellationToken);
            return JsonSerializer.Deserialize<UpdateStateSnapshot>(json, InverJsonOptions.Default);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 原子保存版本检查缓存快照。
    /// </summary>
    /// <param name="snapshot">最新检查快照。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task SaveAsync(UpdateStateSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return InverFileStore.WriteJsonAtomicAsync(_statePath, snapshot, cancellationToken);
    }
}

/// <summary>
/// 持久化在 <c>update-state.json</c> 中的最近一次版本检查快照。
/// </summary>
public sealed class UpdateStateSnapshot
{
    /// <summary>
    /// 最近一次完成远端版本检查的 UTC 时间。
    /// </summary>
    public DateTimeOffset? LastCheckedUtc { get; set; }

    /// <summary>
    /// 最近一次探测到的最新规范化版本号（如 <c>0.2.0</c>）。
    /// </summary>
    public string? LatestVersion { get; set; }

    /// <summary>
    /// 最近一次探测到的 Release 标签名（如 <c>v0.2.0</c>）。
    /// </summary>
    public string? LatestTag { get; set; }

    /// <summary>
    /// 对应发布页或镜像源链接。
    /// </summary>
    public string? ReleaseUrl { get; set; }

    /// <summary>
    /// 对应版本的发布时间（UTC）。
    /// </summary>
    public DateTimeOffset? PublishedAtUtc { get; set; }

    /// <summary>
    /// 截断后的发布说明摘要。
    /// </summary>
    public string? ReleaseNotes { get; set; }

    /// <summary>
    /// 该版本是否为预发布版本。
    /// </summary>
    public bool IsPrerelease { get; set; }

    /// <summary>
    /// 检查所使用的发布源标识，用于切换自定义源时自动失效旧缓存。
    /// </summary>
    public string? Source { get; set; }
}
