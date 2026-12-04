using Inver.Core.Configuration;
using Inver.Core.Localization;
using Inver.Rules;

namespace Inver.App.Cli;

/// <summary>
/// 多 AI Agent 全局规则与 MCP 挂载管理 CLI 子命令处理器（<c>inver rules</c>），支持按语言服务动态指定任意已内置或外置语言版本。
/// </summary>
public sealed class RulesCommands
{
    private const int EXIT_OK = 0;
    private const int EXIT_USAGE = 2;

    /// <summary>
    /// 执行 <c>inver rules status|inject|eject</c> 子命令。
    /// </summary>
    /// <param name="args">子命令参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <returns>退出码。</returns>
    public static async Task<int> RunAsync(
        string[] args,
        CancellationToken cancellationToken,
        ILocalizationService? localization = null)
    {
        ILocalizationService loc = localization ?? LocalizationService.Default;
        if (args.Length == 0)
        {
            Console.WriteLine(loc.GetString("rules.usage"));
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        (AgentKind? filter, string? ruleLanguage, string? customCommand) = ParseOptions(rest, loc);
        AgentBindingService service = new(localization: loc);

        return sub switch
        {
            "status" => await RunStatusAsync(service, loc, filter, ruleLanguage, cancellationToken),
            "inject" => await RunInjectAsync(service, loc, filter, ruleLanguage, customCommand, cancellationToken),
            "eject" => await RunEjectAsync(service, loc, filter, cancellationToken),
            _ => PrintUnknown(sub, loc),
        };
    }

    private static int PrintUnknown(string sub, ILocalizationService loc)
    {
        Console.Error.WriteLine(loc.Format("rules.unknown_sub", sub));
        Console.WriteLine(loc.GetString("rules.usage"));
        return EXIT_USAGE;
    }

    private static async Task<int> RunStatusAsync(
        AgentBindingService service,
        ILocalizationService loc,
        AgentKind? filter,
        string? expectedLanguage,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentBindingStatus> statuses = await service.InspectAsync(filter, expectedLanguage, cancellationToken);
        Console.WriteLine(loc.GetString("rules.status.header"));

        foreach (AgentBindingStatus status in statuses)
        {
            string langLabel = status.RulesLanguageCode ?? "legacy";
            string ruleState = status.RulesInstalled
                ? (status.RulesUpToDate
                    ? loc.Format("rules.state.installed", status.RulesVersion, langLabel)
                    : loc.Format("rules.state.outdated", status.RulesVersion, langLabel))
                : loc.GetString("rules.state.none");

            string mcpState = status.McpRegistered
                ? loc.GetString("rules.mcp.registered")
                : loc.GetString("rules.mcp.none");

            Console.WriteLine($"  {status.Target.Name,-12} | Rules: {ruleState,-26} | MCP: {mcpState}");
            Console.WriteLine($"               | Rules File : {status.Target.RulesFilePath}");
            if (!string.IsNullOrWhiteSpace(status.Target.McpConfigFilePath))
            {
                Console.WriteLine($"               | MCP Config : {status.Target.McpConfigFilePath}");
            }
        }

        return EXIT_OK;
    }

    private static async Task<int> RunInjectAsync(
        AgentBindingService service,
        ILocalizationService loc,
        AgentKind? filter,
        string? ruleLanguage,
        string? customCommand,
        CancellationToken cancellationToken)
    {
        string targetLang = ruleLanguage ?? loc.CurrentLanguage;
        string inverCommand = string.IsNullOrWhiteSpace(customCommand)
            ? ResolveCurrentInverCommand()
            : customCommand.Trim();

        IReadOnlyList<AgentBindingActionResult> results = await service.InjectAsync(
            inverCommand,
            filter,
            targetLang,
            cancellationToken);

        Console.WriteLine(loc.Format("rules.inject.done", targetLang, inverCommand));
        foreach (AgentBindingActionResult item in results)
        {
            string ruleText = item.RulesChanged ? loc.GetString("rules.action.updated") : loc.GetString("rules.action.uptodate");
            string mcpText = item.McpChanged ? loc.GetString("rules.action.updated") : loc.GetString("rules.action.uptodate");
            Console.WriteLine($"  {item.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}");
        }

        return EXIT_OK;
    }

    private static async Task<int> RunEjectAsync(
        AgentBindingService service,
        ILocalizationService loc,
        AgentKind? filter,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentBindingActionResult> results = await service.EjectAsync(filter, cancellationToken);
        Console.WriteLine(loc.GetString("rules.eject.done"));

        foreach (AgentBindingActionResult item in results)
        {
            string ruleText = item.RulesChanged ? loc.GetString("rules.action.removed") : loc.GetString("rules.action.absent");
            string mcpText = item.McpChanged ? loc.GetString("rules.action.removed") : loc.GetString("rules.action.absent");
            Console.WriteLine($"  {item.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}");
        }

        return EXIT_OK;
    }

    private static (AgentKind? Filter, string? RuleLanguage, string? CustomCommand) ParseOptions(
        string[] args,
        ILocalizationService loc)
    {
        AgentKind? filter = null;
        string? ruleLanguage = null;
        string? customCommand = null;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--agent":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException("参数 --agent 缺少值。");
                    }

                    index++;
                    string rawAgent = args[index].Trim().ToLowerInvariant();
                    filter = rawAgent == "all" ? null : AgentBindingTarget.ParseAgentAlias(rawAgent);
                    break;

                case "--lang":
                    if (index + 1 >= args.Length)
                    {
                        string available = string.Join(" / ", loc.AvailableLanguages);
                        throw new ArgumentException($"参数 --lang 缺少语言代码（可用: {available}）。");
                    }

                    index++;
                    ruleLanguage = loc.NormalizeSupportedLanguage(args[index]);
                    break;

                case "--command":
                    if (index + 1 >= args.Length)
                    {
                        throw new ArgumentException("参数 --command 缺少可执行路径值。");
                    }

                    index++;
                    customCommand = args[index];
                    break;

                default:
                    throw new ArgumentException($"rules 不支持参数: {arg}");
            }
        }

        return (filter, ruleLanguage, customCommand);
    }

    private static string ResolveCurrentInverCommand()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        return "inver";
    }
}
