using Inver.Core.Configuration;
using Inver.Core.Localization;
using Inver.Rules;

namespace Inver.App.Cli;

/// <summary>
/// 多 AI Agent 全局规则与 MCP 挂载管理 CLI 子命令处理器（<c>inver rules</c>），支持独立指定中英文提示词版本。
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
    /// <returns>退出码。</returns>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(InverLocalizer.Current.Get("rules.usage"));
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        (AgentKind? filter, ResolvedLanguage? ruleLanguage, string? customCommand) = ParseOptions(rest);
        AgentBindingService service = new();

        return sub switch
        {
            "status" => await RunStatusAsync(service, filter, ruleLanguage, cancellationToken),
            "inject" => await RunInjectAsync(service, filter, ruleLanguage, customCommand, cancellationToken),
            "eject" => await RunEjectAsync(service, filter, cancellationToken),
            _ => PrintUnknown(sub),
        };
    }

    private static int PrintUnknown(string sub)
    {
        Console.Error.WriteLine(InverLocalizer.Current.Format("rules.unknown_sub", sub));
        Console.WriteLine(InverLocalizer.Current.Get("rules.usage"));
        return EXIT_USAGE;
    }

    private static async Task<int> RunStatusAsync(
        AgentBindingService service,
        AgentKind? filter,
        ResolvedLanguage? expectedLanguage,
        CancellationToken cancellationToken)
    {
        InverLocalizer loc = InverLocalizer.Current;
        IReadOnlyList<AgentBindingStatus> statuses = await service.InspectAsync(filter, expectedLanguage, cancellationToken);
        Console.WriteLine(loc.Get("rules.status.header"));

        foreach (AgentBindingStatus status in statuses)
        {
            string langLabel = status.RulesLanguageCode ?? "legacy";
            string ruleState = status.RulesInstalled
                ? (status.RulesUpToDate
                    ? loc.Format("rules.state.installed", status.RulesVersion, langLabel)
                    : loc.Format("rules.state.outdated", status.RulesVersion, langLabel))
                : loc.Get("rules.state.none");

            string mcpState = status.McpRegistered
                ? loc.Get("rules.mcp.registered")
                : loc.Get("rules.mcp.none");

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
        AgentKind? filter,
        ResolvedLanguage? ruleLanguage,
        string? customCommand,
        CancellationToken cancellationToken)
    {
        InverLocalizer loc = InverLocalizer.Current;
        ResolvedLanguage targetLang = ruleLanguage ?? loc.Language;
        string inverCommand = string.IsNullOrWhiteSpace(customCommand)
            ? ResolveCurrentInverCommand()
            : customCommand.Trim();

        IReadOnlyList<AgentBindingActionResult> results = await service.InjectAsync(
            inverCommand,
            filter,
            targetLang,
            cancellationToken);

        Console.WriteLine(loc.Format("rules.inject.done", LanguageResolver.ToCode(targetLang), inverCommand));
        foreach (AgentBindingActionResult item in results)
        {
            string ruleText = item.RulesChanged ? loc.Get("rules.action.updated") : loc.Get("rules.action.uptodate");
            string mcpText = item.McpChanged ? loc.Get("rules.action.updated") : loc.Get("rules.action.uptodate");
            Console.WriteLine($"  {item.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}");
        }

        return EXIT_OK;
    }

    private static async Task<int> RunEjectAsync(
        AgentBindingService service,
        AgentKind? filter,
        CancellationToken cancellationToken)
    {
        InverLocalizer loc = InverLocalizer.Current;
        IReadOnlyList<AgentBindingActionResult> results = await service.EjectAsync(filter, cancellationToken);
        Console.WriteLine(loc.Get("rules.eject.done"));

        foreach (AgentBindingActionResult item in results)
        {
            string ruleText = item.RulesChanged ? loc.Get("rules.action.removed") : loc.Get("rules.action.absent");
            string mcpText = item.McpChanged ? loc.Get("rules.action.removed") : loc.Get("rules.action.absent");
            Console.WriteLine($"  {item.Target.Name,-12} | Rules: {ruleText} | MCP: {mcpText}");
        }

        return EXIT_OK;
    }

    private static (AgentKind? Filter, ResolvedLanguage? RuleLanguage, string? CustomCommand) ParseOptions(string[] args)
    {
        AgentKind? filter = null;
        ResolvedLanguage? ruleLanguage = null;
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
                        throw new ArgumentException("参数 --lang 缺少语言代码（zh / en）。");
                    }

                    index++;
                    ruleLanguage = LanguageResolver.ParseResolved(args[index]);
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
