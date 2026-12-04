using Inver.Agents;
using Inver.Core.Configuration;
using Inver.Core.Localization;

namespace Inver.App.Cli;

/// <summary>
/// 面向 CLI 的无头 Agent 多轮流式对话宿主：渲染结构化事件流并支持用户连续回答与追问，直至会话收敛或主动退出。
/// </summary>
public sealed class HeadlessSessionConsole
{
    private readonly AgentRunnerRegistry _registry;
    private readonly ILocalizationService _loc;

    /// <summary>
    /// 初始化无头会话控制台宿主。
    /// </summary>
    /// <param name="registry">Agent 驱动注册表。</param>
    /// <param name="localization">多语言服务。</param>
    public HeadlessSessionConsole(
        AgentRunnerRegistry? registry = null,
        ILocalizationService? localization = null)
    {
        _registry = registry ?? new AgentRunnerRegistry();
        _loc = localization ?? LocalizationService.Default;
    }

    /// <summary>
    /// 启动指定无头 Agent 工作流并执行首轮及后续交互式问答循环。
    /// </summary>
    /// <param name="config">本机配置。</param>
    /// <param name="explicitAgent">可选命令行显式指定 Agent。</param>
    /// <param name="request">会话启动请求。</param>
    /// <param name="initialPrompt">首轮任务提示词。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>是否顺利完成（无致命错误）。</returns>
    public async Task<bool> RunInteractiveAsync(
        LocalConfig config,
        AgentKind? explicitAgent,
        AgentSessionRequest request,
        string initialPrompt,
        CancellationToken cancellationToken = default)
    {
        IAgentRunner runner = _registry.ResolveAvailableRunner(explicitAgent, config.DefaultAgent);
        Console.WriteLine(_loc.Format("agent.session.starting", runner.BinaryName, request.Workflow));

        await using IAgentSession session = await runner.StartSessionAsync(request, cancellationToken);
        string? currentPrompt = initialPrompt;
        bool hadError = false;

        while (!string.IsNullOrWhiteSpace(currentPrompt) && !cancellationToken.IsCancellationRequested)
        {
            bool emittedDelta = false;
            await foreach (AgentStreamEvent evt in session.SendTurnAsync(currentPrompt, cancellationToken))
            {
                switch (evt.Kind)
                {
                    case AgentEventKind.SessionStarted:
                        Console.WriteLine(_loc.Format("agent.session.started", evt.SessionId ?? "N/A"));
                        break;

                    case AgentEventKind.ToolUse:
                        if (emittedDelta)
                        {
                            Console.WriteLine();
                            emittedDelta = false;
                        }

                        Console.WriteLine(_loc.Format("agent.session.tool", evt.ToolName ?? evt.Text));
                        break;

                    case AgentEventKind.AssistantTextDelta:
                        Console.Write(evt.Text);
                        emittedDelta = true;
                        break;

                    case AgentEventKind.AssistantMessage:
                        if (!emittedDelta && !string.IsNullOrEmpty(evt.Text))
                        {
                            Console.WriteLine(evt.Text);
                        }
                        else if (emittedDelta)
                        {
                            Console.WriteLine();
                            emittedDelta = false;
                        }

                        break;

                    case AgentEventKind.Status:
                        if (!string.IsNullOrWhiteSpace(evt.Text))
                        {
                            Console.WriteLine($"  {evt.Text}");
                        }

                        break;

                    case AgentEventKind.Error:
                        if (emittedDelta)
                        {
                            Console.WriteLine();
                            emittedDelta = false;
                        }

                        Console.Error.WriteLine(_loc.Format("agent.session.error", evt.Text));
                        hadError = true;
                        break;

                    case AgentEventKind.TurnCompleted:
                        if (emittedDelta)
                        {
                            Console.WriteLine();
                            emittedDelta = false;
                        }
                        else if (!string.IsNullOrWhiteSpace(evt.Text))
                        {
                            Console.WriteLine(evt.Text);
                        }

                        break;
                }
            }

            if (hadError || Console.IsInputRedirected)
            {
                break;
            }

            Console.WriteLine();
            Console.Write(_loc.GetString("agent.session.prompt_input"));
            string? nextReply = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(nextReply)
                || string.Equals(nextReply.Trim(), "/done", StringComparison.OrdinalIgnoreCase)
                || string.Equals(nextReply.Trim(), "/exit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(nextReply.Trim(), "/quit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            currentPrompt = nextReply.Trim();
        }

        Console.WriteLine(_loc.GetString("agent.session.finished"));
        return !hadError;
    }
}
