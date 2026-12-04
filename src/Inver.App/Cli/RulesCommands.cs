using Inver.Core.Configuration;
using Inver.Rules;

namespace Inver.App.Cli;

/// <summary>
/// 多 AI Agent 全局规则与 MCP 挂载管理 CLI 子命令处理器（<c>inver rules</c>）。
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
            PrintUsage();
            return EXIT_USAGE;
        }

        string sub = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        (AgentKind? filter, string? customCommand) = ParseOptions(rest);
        AgentBindingService service = new();

        return sub switch
        {
            "status" => await RunStatusAsync(service, filter, cancellationToken),
            "inject" => await RunInjectAsync(service, filter, customCommand, cancellationToken),
            "eject" => await RunEjectAsync(service, filter, cancellationToken),
            _ => PrintUnknown(sub),
        };
    }

    private static int PrintUnknown(string sub)
    {
        Console.Error.WriteLine($"[Inver] 未知 rules 子命令: {sub}");
        PrintUsage();
        return EXIT_USAGE;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("用法: inver rules <status|inject|eject> [--agent agy|claude|codex|all] [--command <inver路径>]");
    }

    private static async Task<int> RunStatusAsync(
        AgentBindingService service,
        AgentKind? filter,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentBindingStatus> statuses = await service.InspectAsync(filter, cancellationToken);
        Console.WriteLine("=== AI Agent 规则挂载与 MCP 状态 ===");
        foreach (AgentBindingStatus status in statuses)
        {
            string ruleState = status.RulesInstalled
                ? (status.RulesUpToDate ? $"已挂载 v{status.RulesVersion}" : $"旧版本 v{status.RulesVersion}（可升级）")
                : "未挂载";
            string mcpState = status.McpRegistered ? "已注册" : "未注册";
            Console.WriteLine($"  {status.Target.Name,-12} | 规则: {ruleState,-18} | MCP: {mcpState}");
            Console.WriteLine($"               | 规则文件: {status.Target.RulesFilePath}");
            if (!string.IsNullOrWhiteSpace(status.Target.McpConfigFilePath))
            {
                Console.WriteLine($"               | MCP 配置: {status.Target.McpConfigFilePath}");
            }
        }

        return EXIT_OK;
    }

    private static async Task<int> RunInjectAsync(
        AgentBindingService service,
        AgentKind? filter,
        string? customCommand,
        CancellationToken cancellationToken)
    {
        string inverCommand = string.IsNullOrWhiteSpace(customCommand)
            ? ResolveCurrentInverCommand()
            : customCommand.Trim();

        IReadOnlyList<AgentBindingActionResult> results = await service.InjectAsync(
            inverCommand,
            filter,
            cancellationToken);

        Console.WriteLine($"[Inver] 已完成规则与 MCP 挂载（命令: {inverCommand}）:");
        foreach (AgentBindingActionResult item in results)
        {
            string ruleText = item.RulesChanged ? "已更新/写入" : "已是最新";
            string mcpText = item.McpChanged ? "已注册/更新" : "已是最新";
            Console.WriteLine($"  {item.Target.Name,-12} | 规则: {ruleText} | MCP: {mcpText}");
        }

        return EXIT_OK;
    }

    private static async Task<int> RunEjectAsync(
        AgentBindingService service,
        AgentKind? filter,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentBindingActionResult> results = await service.EjectAsync(filter, cancellationToken);
        Console.WriteLine("[Inver] 已执行无痕规则与 MCP 卸载:");
        foreach (AgentBindingActionResult item in results)
        {
            string ruleText = item.RulesChanged ? "已移除" : "未发现";
            string mcpText = item.McpChanged ? "已移除" : "未发现";
            Console.WriteLine($"  {item.Target.Name,-12} | 规则: {ruleText} | MCP: {mcpText}");
        }

        return EXIT_OK;
    }

    private static (AgentKind? Filter, string? CustomCommand) ParseOptions(string[] args)
    {
        AgentKind? filter = null;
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

        return (filter, customCommand);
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
