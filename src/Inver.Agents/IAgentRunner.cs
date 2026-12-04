using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// Inver 托管无头 Agent 的业务工作流类型。
/// </summary>
public enum AgentWorkflowKind
{
    /// <summary>
    /// 全量深度初始化（结合静态体检摘要与多轮问答建立初始工程上下文）。
    /// </summary>
    InitFull,

    /// <summary>
    /// 轻量初始化（严格限制仅读取根目录结构、入口文件、近 30 条提交与用户问答，禁止全仓扫描）。
    /// </summary>
    InitLightweight,

    /// <summary>
    /// 外部导入文档的语义归类与精简整理。
    /// </summary>
    ImportReorganize,

    /// <summary>
    /// 工程上下文三方冲突的语义合并协助。
    /// </summary>
    ContextConflictMerge,

    /// <summary>
    /// 代码仓库分叉或合并冲突的严格只读诊断与手工步骤建议。
    /// </summary>
    CodeConflictDiagnose,
}

/// <summary>
/// 无头 Agent 结构化事件流中的事件类别。
/// </summary>
public enum AgentEventKind
{
    /// <summary>
    /// 会话已建立并分配或恢复了会话 ID。
    /// </summary>
    SessionStarted,

    /// <summary>
    /// 过程状态与进度提示。
    /// </summary>
    Status,

    /// <summary>
    /// Agent 调用了只读代码工具或 Inver MCP 工具。
    /// </summary>
    ToolUse,

    /// <summary>
    /// 助手回复的增量文本片段（用于实时流式渲染）。
    /// </summary>
    AssistantTextDelta,

    /// <summary>
    /// 助手输出的完整文本消息块。
    /// </summary>
    AssistantMessage,

    /// <summary>
    /// 当前对话轮次执行完毕，可继续发送下一轮追问或结束会话。
    /// </summary>
    TurnCompleted,

    /// <summary>
    /// 进程异常或协议级错误事件。
    /// </summary>
    Error,
}

/// <summary>
/// 无头 Agent 向 CLI/TUI 推送的单条标准化结构化事件。
/// </summary>
public sealed class AgentStreamEvent
{
    /// <summary>
    /// 事件类别。
    /// </summary>
    public AgentEventKind Kind { get; set; }

    /// <summary>
    /// 面向界面展示的文本内容或错误说明。
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// 当 <see cref="Kind"/> 为 <see cref="AgentEventKind.ToolUse"/> 时记录的工具名。
    /// </summary>
    public string? ToolName { get; set; }

    /// <summary>
    /// 会话/线程 ID（若当前事件携带）。
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// 指示当前事件是否标志着本轮交互结束。
    /// </summary>
    public bool IsFinalTurnEvent { get; set; }
}

/// <summary>
/// 创建无头 Agent 托管会话的参数对象。
/// </summary>
public sealed class AgentSessionRequest
{
    /// <summary>
    /// 代码仓库工作目录绝对路径。
    /// </summary>
    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 当前受管工程 ID（供上下文提示与审计）。
    /// </summary>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>
    /// 本次托管任务所属工作流。
    /// </summary>
    public AgentWorkflowKind Workflow { get; set; }

    /// <summary>
    /// 可选：恢复已有会话 ID。
    /// </summary>
    public string? ResumeSessionId { get; set; }

    /// <summary>
    /// 可选：覆盖可执行文件路径（主要用于自动化测试或自定义 CLI 路径）。
    /// </summary>
    public string? ExecutableOverride { get; set; }

    /// <summary>
    /// 可选：覆盖传给自定义测试可执行文件的固定前置参数。
    /// </summary>
    public IReadOnlyList<string>? CustomLeadingArguments { get; set; }
}

/// <summary>
/// 单个无头 Agent 多轮托管会话契约。
/// </summary>
public interface IAgentSession : IAsyncDisposable
{
    /// <summary>
    /// 底层 Agent 类型。
    /// </summary>
    AgentKind Kind { get; }

    /// <summary>
    /// 由底层 CLI 分配或恢复的会话/线程 ID。
    /// </summary>
    string? SessionId { get; }

    /// <summary>
    /// 向当前无头会话发送一轮用户输入并流式异步产出结构化事件。
    /// </summary>
    /// <param name="prompt">本轮提示词或用户回答。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>事件流。</returns>
    IAsyncEnumerable<AgentStreamEvent> SendTurnAsync(
        string prompt,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 面向 Antigravity、Claude Code、Codex 的统一无头驱动契约。
/// </summary>
public interface IAgentRunner
{
    /// <summary>
    /// 支持的 Agent 类型。
    /// </summary>
    AgentKind Kind { get; }

    /// <summary>
    /// 可执行文件名（如 <c>agy</c>、<c>claude</c>、<c>codex</c>）。
    /// </summary>
    string BinaryName { get; }

    /// <summary>
    /// 探测本机 PATH 中是否已安装对应 Agent CLI。
    /// </summary>
    /// <param name="executablePath">若找到则输出绝对路径。</param>
    /// <returns>是否已就绪。</returns>
    bool TryResolveExecutable(out string? executablePath);

    /// <summary>
    /// 按指定请求初始化一个无头多轮会话。
    /// </summary>
    /// <param name="request">会话参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>可多轮交互的会话对象。</returns>
    Task<IAgentSession> StartSessionAsync(
        AgentSessionRequest request,
        CancellationToken cancellationToken = default);
}
