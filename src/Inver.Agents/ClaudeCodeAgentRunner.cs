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
        string executable = ResolveExecutableOrThrow(request);
        string workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Directory.GetCurrentDirectory()
            : request.WorkingDirectory;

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

        if (isReadOnlyDiagnose)
        {
            args.Add("--permission-mode");
            args.Add("plan");
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.Add("--resume");
            args.Add(resumeSessionId);
        }

        return args;
    }

    private string ResolveExecutableOrThrow(AgentSessionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ExecutableOverride))
        {
            return request.ExecutableOverride;
        }

        if (TryResolveExecutable(out string? path) && path is not null)
        {
            return path;
        }

        throw new InvalidOperationException($"未在本机 PATH 中找到 {BinaryName}，请先安装 Claude Code CLI 或改用其他已安装的 Agent。");
    }
}
