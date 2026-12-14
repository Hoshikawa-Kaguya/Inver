using System.Text.Json;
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
    /// <param name="bindingService">可选规则挂载服务（便于测试注入隔离目录与校验器）。</param>
    /// <returns>退出码。</returns>
    public static async Task<int> RunAsync(
        string[] args,
        CancellationToken cancellationToken,
        ILocalizationService? localization = null,
        AgentBindingService? bindingService = null)
    {
        ILocalizationService loc = localization ?? LocalizationService.Default;
        if (args.Length == 0)
        {
            Console.WriteLine(loc.GetString("rules.usage"));
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        (AgentKind? filter, string? ruleLanguage, string? customCommand, bool asJson) = ParseOptions(rest, loc);
        AgentBindingService service = bindingService ?? new AgentBindingService(localization: loc);

        return sub switch
        {
            "status" => await RunStatusAsync(service, loc, filter, ruleLanguage, asJson, cancellationToken),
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
        bool asJson,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentBindingStatus> statuses = await service.InspectAsync(filter, expectedLanguage, cancellationToken);
        if (asJson)
        {
            List<RuleStatusJsonItem> payload =
            [
                .. statuses.Select(status => new RuleStatusJsonItem
                {
                    AgentName = status.Target.Name,
                    RulesInstalled = status.RulesInstalled,
                    RulesVersion = status.RulesVersion,
                    TargetRuleVersion = RuleBlockPatcher.CURRENT_RULE_VERSION,
                    RulesLanguageCode = status.RulesLanguageCode,
                    RulesUpToDate = status.RulesUpToDate,
                    McpRegistered = status.McpRegistered,
                    McpCommand = status.McpCommand,
                    McpCommandValid = status.McpCommandValid,
                    RulesFilePath = status.Target.RulesFilePath,
                    McpConfigFilePath = status.Target.McpConfigFilePath,
                }),
            ];
            Console.WriteLine(JsonSerializer.Serialize(payload, InverJsonOptions.Default));
            return EXIT_OK;
        }

        Console.WriteLine(loc.GetString("rules.status.header"));

        foreach (AgentBindingStatus status in statuses)
        {
            string langLabel = status.RulesLanguageCode ?? "legacy";
            string ruleState = status.RulesInstalled
                ? (status.RulesUpToDate
                    ? loc.Format("rules.state.installed", status.RulesVersion, langLabel)
                    : loc.Format("rules.state.outdated", status.RulesVersion, langLabel))
                : loc.GetString("rules.state.none");

            string mcpState = FormatMcpStatusLabel(status, loc);

            Console.WriteLine($"  {status.Target.Name,-12} | Rules: {ruleState,-26} | MCP: {mcpState}");
            Console.WriteLine($"               | Rules File : {status.Target.RulesFilePath}");
            if (!string.IsNullOrWhiteSpace(status.Target.McpConfigFilePath))
            {
                Console.WriteLine($"               | MCP Config : {status.Target.McpConfigFilePath}");
            }

            if (status.McpRegistered)
            {
                string cmdDisplay = FormatMcpCommandDisplay(status, loc);
                string cmdLine = status.HasBrokenMcpCommand
                    ? loc.Format("rules.mcp.command_broken_detail", cmdDisplay)
                    : cmdDisplay;
                Console.WriteLine($"               | MCP Cmd    : {cmdLine}");
            }
        }

        return EXIT_OK;
    }

    internal static string FormatMcpStatusLabel(AgentBindingStatus status, ILocalizationService loc)
    {
        if (!status.McpRegistered)
        {
            return loc.GetString("rules.mcp.none");
        }

        return status.McpCommandValid
            ? loc.GetString("rules.mcp.registered")
            : loc.GetString("rules.mcp.broken");
    }

    internal static string FormatMcpCommandDisplay(AgentBindingStatus status, ILocalizationService loc) =>
        string.IsNullOrWhiteSpace(status.McpCommand)
            ? loc.GetString("rules.mcp.command_missing")
            : status.McpCommand;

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
            ? CliDispatcher.ResolveCurrentExecutable()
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

    private static (AgentKind? Filter, string? RuleLanguage, string? CustomCommand, bool AsJson) ParseOptions(
        string[] args,
        ILocalizationService loc)
    {
        AgentKind? filter = null;
        string? ruleLanguage = null;
        string? customCommand = null;
        bool asJson = false;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--json":
                    asJson = true;
                    break;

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

        return (filter, ruleLanguage, customCommand, asJson);
    }

    private sealed class RuleStatusJsonItem
    {
        public required string AgentName { get; init; }

        public bool RulesInstalled { get; init; }

        public int RulesVersion { get; init; }

        public int TargetRuleVersion { get; init; }

        public string? RulesLanguageCode { get; init; }

        public bool RulesUpToDate { get; init; }

        public bool McpRegistered { get; init; }

        public string? McpCommand { get; init; }

        public bool McpCommandValid { get; init; }

        public required string RulesFilePath { get; init; }

        public string? McpConfigFilePath { get; init; }
    }
}
