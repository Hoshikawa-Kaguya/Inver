using System.Text;
using System.Text.Json;

namespace Inver.Core.Configuration;

/// <summary>
/// 负责本机配置文件路径解析与原子持久化读写。
/// </summary>
public sealed class LocalConfigStore
{
    /// <summary>
    /// 用于显式覆盖本机配置文件路径的环境变量名。
    /// </summary>
    public const string CONFIG_PATH_ENV_VAR = "INVER_CONFIG_PATH";

    private const string APP_DIR_NAME = "inver";
    private const string CONFIG_FILE_NAME = "config.json";
    private const string DEFAULT_VAULT_DIR_NAME = "vault";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _configPath;

    /// <summary>
    /// 使用显式路径或默认平台配置路径初始化配置存取器。
    /// </summary>
    /// <param name="configPath">可选的显式配置文件路径；为 <c>null</c> 时按平台约定解析。</param>
    public LocalConfigStore(string? configPath = null)
    {
        _configPath = string.IsNullOrWhiteSpace(configPath)
            ? GetDefaultConfigPath()
            : Path.GetFullPath(configPath);
    }

    /// <summary>
    /// 当前存取器管理的本机配置文件绝对路径。
    /// </summary>
    public string ConfigPath => _configPath;

    /// <summary>
    /// 指示本机配置文件是否已存在。
    /// </summary>
    public bool Exists => File.Exists(_configPath);

    /// <summary>
    /// 解析当前操作系统下的默认本机配置文件路径。
    /// </summary>
    /// <returns>配置文件绝对路径。</returns>
    public static string GetDefaultConfigPath()
    {
        string? envOverride = Environment.GetEnvironmentVariable(CONFIG_PATH_ENV_VAR);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride);
        }

        return Path.Combine(GetDefaultAppDirectory(), CONFIG_FILE_NAME);
    }

    /// <summary>
    /// 解析当前操作系统下的默认基准库存储目录。
    /// </summary>
    /// <returns>基准库绝对路径。</returns>
    public static string GetDefaultVaultPath()
    {
        return Path.Combine(GetDefaultAppDirectory(), DEFAULT_VAULT_DIR_NAME);
    }

    /// <summary>
    /// 异步读取本机配置；若文件不存在则返回 <c>null</c>。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>反序列化后的配置对象，或在文件不存在时返回 <c>null</c>。</returns>
    public async Task<LocalConfig?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_configPath))
        {
            return null;
        }

        string json = await File.ReadAllTextAsync(_configPath, Utf8NoBom, cancellationToken);
        LocalConfig? config = JsonSerializer.Deserialize<LocalConfig>(json, InverJsonOptions.Default);
        if (config is null)
        {
            throw new InvalidDataException($"配置文件反序列化结果为空: {_configPath}");
        }

        return config;
    }

    /// <summary>
    /// 以临时文件替换的方式原子写入本机配置，避免写入中断导致文件损坏。
    /// </summary>
    /// <param name="config">要持久化的配置对象。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SaveAsync(LocalConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        string? directory = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(config, InverJsonOptions.Default) + "\n";
        string tempPath = $"{_configPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken);
            File.Move(tempPath, _configPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static string GetDefaultAppDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, APP_DIR_NAME);
        }

        string? xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdgConfigHome))
        {
            return Path.Combine(xdgConfigHome, APP_DIR_NAME);
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".config", APP_DIR_NAME);
    }
}
