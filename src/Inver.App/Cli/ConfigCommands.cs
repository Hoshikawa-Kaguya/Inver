using Inver.Core.Configuration;
using Inver.Core.Localization;

namespace Inver.App.Cli;

/// <summary>
/// 独立本机配置子命令处理器（<c>inver config list|get|set|reset</c>），与 TUI 配置中心共用键名与校验规则。
/// </summary>
public sealed class ConfigCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_USAGE = 2;

    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化配置命令处理器。
    /// </summary>
    /// <param name="localization">可选语言服务。</param>
    public ConfigCommands(ILocalizationService? localization = null)
    {
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 执行 <c>inver config</c> 子命令。
    /// </summary>
    /// <param name="config">已加载的本机配置。</param>
    /// <param name="args">子命令参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>进程退出码。</returns>
    public async Task<int> RunAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            return RunList(config);
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        return sub switch
        {
            "list" or "ls" => RunList(config),
            "get" => RunGet(config, rest),
            "set" => await RunSetAsync(config, rest, cancellationToken),
            "reset" => await RunResetAsync(config, rest, cancellationToken),
            "--help" or "-h" or "help" => PrintUsage(EXIT_OK),
            _ => PrintUnknown(sub),
        };
    }

    private int PrintUsage(int exitCode)
    {
        Console.WriteLine(_loc.GetString("config.cli.usage"));
        return exitCode;
    }

    private int PrintUnknown(string sub)
    {
        Console.Error.WriteLine(_loc.Format("config.cli.unknown_sub", sub));
        Console.WriteLine(_loc.GetString("config.cli.usage"));
        return EXIT_USAGE;
    }

    private int RunList(LocalConfig config)
    {
        Console.WriteLine(_loc.GetString("config.cli.list_header"));
        foreach (ConfigSection section in Enum.GetValues<ConfigSection>())
        {
            string sectionTitle = GetSectionTitle(section);
            Console.WriteLine();
            Console.WriteLine($"[{sectionTitle}]");
            foreach (ConfigSettingDefinition item in LocalConfigSettingCatalog.GetBySection(section))
            {
                string currentValue = item.Getter(config);
                string label = _loc.GetString(item.LabelKey);
                Console.WriteLine($"  {item.Key,-28} = {currentValue,-14} ({label})");
            }
        }

        return EXIT_OK;
    }

    private int RunGet(LocalConfig config, string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine(_loc.GetString("config.cli.get_usage"));
            return EXIT_USAGE;
        }

        string value = LocalConfigSettingCatalog.GetValue(config, args[0]);
        Console.WriteLine(value);
        return EXIT_OK;
    }

    private async Task<int> RunSetAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine(_loc.GetString("config.cli.set_usage"));
            return EXIT_USAGE;
        }

        string normalized = LocalConfigSettingCatalog.SetValue(config, args[0], args[1], _loc);
        LocalConfigStore store = new();
        await store.SaveAsync(config, cancellationToken);
        Console.WriteLine(_loc.Format("config.cli.updated", args[0].Trim(), normalized));
        return EXIT_OK;
    }

    private async Task<int> RunResetAsync(LocalConfig config, string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine(_loc.GetString("config.cli.reset_usage"));
            return EXIT_USAGE;
        }

        string resetValue = LocalConfigSettingCatalog.ResetValue(config, args[0]);
        LocalConfigStore store = new();
        await store.SaveAsync(config, cancellationToken);
        Console.WriteLine(_loc.Format("config.cli.reset_done", args[0].Trim(), resetValue));
        return EXIT_OK;
    }

    private string GetSectionTitle(ConfigSection section) => section switch
    {
        ConfigSection.Sync => _loc.GetString("config.section.sync"),
        ConfigSection.Runtime => _loc.GetString("config.section.runtime"),
        ConfigSection.Limits => _loc.GetString("config.section.limits"),
        _ => section.ToString(),
    };
}
