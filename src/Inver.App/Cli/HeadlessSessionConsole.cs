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
    private readonly TextWriter _output;
    private readonly TextWriter _errorOutput;

    /// <summary>
    /// 初始化无头会话控制台宿主。
    /// </summary>
    /// <param name="registry">Agent 驱动注册表。</param>
    /// <param name="localization">多语言服务。</param>
    /// <param name="output">标准输出写入器（默认 <see cref="Console.Out"/>）。</param>
    /// <param name="errorOutput">标准错误写入器（默认 <see cref="Console.Error"/>）。</param>
    public HeadlessSessionConsole(
        AgentRunnerRegistry? registry = null,
        ILocalizationService? localization = null,
        TextWriter? output = null,
        TextWriter? errorOutput = null)
    {
        _registry = registry ?? new AgentRunnerRegistry();
        _loc = localization ?? LocalizationService.Default;
        _output = output ?? Console.Out;
        _errorOutput = errorOutput ?? Console.Error;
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
        _output.WriteLine(_loc.Format(
            "agent.session.starting",
            runner.BinaryName,
            Tui.AgentSessionDialog.FormatWorkflowName(request.Workflow, _loc)));

        await using IAgentSession session = await runner.StartSessionAsync(request, cancellationToken);
        string? currentPrompt = initialPrompt;
        bool hadError = false;

        while (!string.IsNullOrWhiteSpace(currentPrompt) && !cancellationToken.IsCancellationRequested)
        {
            hadError = await RenderTurnEventsAsync(session.SendTurnAsync(currentPrompt, cancellationToken), cancellationToken);
            if (hadError || Console.IsInputRedirected)
            {
                break;
            }

            _output.WriteLine();
            _output.Write(_loc.GetString("agent.session.prompt_input"));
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

        _output.WriteLine(_loc.GetString("agent.session.finished"));
        return !hadError;
    }

    /// <summary>
    /// 消费单轮结构化事件流并向输出流去重渲染文本与工具调用；若出现错误事件返回 <c>true</c>。
    /// </summary>
    /// <param name="events">结构化事件流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若本轮发生错误事件返回 <c>true</c>。</returns>
    public async Task<bool> RenderTurnEventsAsync(
        IAsyncEnumerable<AgentStreamEvent> events,
        CancellationToken cancellationToken = default)
    {
        bool emittedDelta = false;
        bool emittedAssistantOutput = false;
        bool hadError = false;

        await foreach (AgentStreamEvent evt in events.WithCancellation(cancellationToken))
        {
            switch (evt.Kind)
            {
                case AgentEventKind.SessionStarted:
                    _output.WriteLine(_loc.Format("agent.session.started", evt.SessionId ?? "N/A"));
                    break;

                case AgentEventKind.ToolUse:
                    if (emittedDelta)
                    {
                        _output.WriteLine();
                        emittedDelta = false;
                    }

                    _output.WriteLine(_loc.Format("agent.session.tool", evt.ToolName ?? evt.Text));
                    break;

                case AgentEventKind.AssistantTextDelta:
                    _output.Write(evt.Text);
                    emittedDelta = true;
                    emittedAssistantOutput = true;
                    break;

                case AgentEventKind.AssistantMessage:
                    if (!emittedDelta && !string.IsNullOrEmpty(evt.Text))
                    {
                        _output.WriteLine(evt.Text);
                        emittedAssistantOutput = true;
                    }
                    else if (emittedDelta)
                    {
                        _output.WriteLine();
                        emittedDelta = false;
                    }

                    break;

                case AgentEventKind.Status:
                    if (!string.IsNullOrWhiteSpace(evt.Text))
                    {
                        _output.WriteLine($"  {evt.Text}");
                    }

                    break;

                case AgentEventKind.Error:
                    if (emittedDelta)
                    {
                        _output.WriteLine();
                        emittedDelta = false;
                    }

                    _errorOutput.WriteLine(_loc.Format("agent.session.error", evt.Text));
                    hadError = true;
                    break;

                case AgentEventKind.TurnCompleted:
                    if (emittedDelta)
                    {
                        _output.WriteLine();
                        emittedDelta = false;
                    }
                    else if (!emittedAssistantOutput && !string.IsNullOrWhiteSpace(evt.Text))
                    {
                        _output.WriteLine(evt.Text);
                    }

                    break;
            }
        }

        return hadError;
    }
}
