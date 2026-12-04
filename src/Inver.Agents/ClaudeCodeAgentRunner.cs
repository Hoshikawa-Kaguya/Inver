using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// Claude Code CLI（<c>claude</c>）无头驱动适配器：基于单进程双向 <c>stream-json</c> NDJSON，并显式收窄允许工具至只读代码工具与 <c>mcp__inver__*</c>。
/// </summary>
public sealed class ClaudeCodeAgentRunner : IAgentRunner
{
    /// <summary>
    /// 默认可执行命令名。
    /// </summary>
    public const string DEFAULT_BINARY = "claude";

    private const string CONTEXT_WORKFLOW_ALLOWED_TOOLS = "Read,Grep,Glob,LS,mcp__inver__*";
    private const string READONLY_DIAGNOSE_ALLOWED_TOOLS = "Read,Grep,Glob,LS";

    /// <inheritdoc />
    public AgentKind Kind => AgentKind.ClaudeCode;

    /// <inheritdoc />
    public string BinaryName => DEFAULT_BINARY;

    /// <inheritdoc />
    public bool TryResolveExecutable(out string? executablePath)
    {
        executablePath = AgentExecutableLocator.FindInPath(BinaryName);
        return executablePath is not null;
    }

    /// <inheritdoc />
    public Task<IAgentSession> StartSessionAsync(
        AgentSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string executable = AgentExecutableLocator.ResolveExecutableOrThrow(request, BinaryName, "Claude Code");
        string workingDir = AgentExecutableLocator.ResolveWorkingDirectory(request.WorkingDirectory);

        IAgentSession session = new StreamJsonAgentSession(
            Kind,
            executable,
            workingDir,
            resumeId => BuildArguments(request, resumeId),
            request.ResumeSessionId);

        return Task.FromResult(session);
    }

    private static List<string> BuildArguments(AgentSessionRequest request, string? resumeSessionId)
    {
        List<string> args = [];
        if (request.CustomLeadingArguments is not null)
        {
            args.AddRange(request.CustomLeadingArguments);
        }

        bool isReadOnlyDiagnose = request.Workflow == AgentWorkflowKind.CodeConflictDiagnose;

        args.Add("-p");
        args.Add("--verbose");
        args.Add("--input-format");
        args.Add("stream-json");
        args.Add("--output-format");
        args.Add("stream-json");
        args.Add("--include-partial-messages");
        args.Add("--allowedTools");
        args.Add(isReadOnlyDiagnose ? READONLY_DIAGNOSE_ALLOWED_TOOLS : CONTEXT_WORKFLOW_ALLOWED_TOOLS);

        // 无头模式强制非交互权限策略：只读诊断用 plan，常规上下文工作流用 dontAsk 仅放行白名单工具而不阻塞等待人工确认。
        args.Add("--permission-mode");
        args.Add(isReadOnlyDiagnose ? "plan" : "dontAsk");

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.Add("--resume");
            args.Add(resumeSessionId);
        }

        return args;
    }
}
