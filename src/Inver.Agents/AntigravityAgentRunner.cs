using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// Antigravity CLI（<c>agy</c>）无头驱动适配器：基于单进程双向 <c>stream-json</c> NDJSON 实现多轮交互与会话恢复。
/// </summary>
public sealed class AntigravityAgentRunner : IAgentRunner
{
    /// <summary>
    /// 默认可执行命令名。
    /// </summary>
    public const string DEFAULT_BINARY = "agy";

    /// <inheritdoc />
    public AgentKind Kind => AgentKind.Antigravity;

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
        string executable = AgentExecutableLocator.ResolveExecutableOrThrow(request, BinaryName, "Antigravity");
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

        // agy 的 -p/--print 为带值单轮参数，与 --input-format stream-json 互斥；直接传流式输入/输出选项即可启动多轮双向会话。
        args.Add("--input-format");
        args.Add("stream-json");
        args.Add("--output-format");
        args.Add("stream-json");

        // 代码冲突诊断强制使用 plan 只读模式，防止任何自动改动代码仓行为。
        args.Add("--mode");
        args.Add(request.Workflow == AgentWorkflowKind.CodeConflictDiagnose ? "plan" : "auto");

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.Add("--resume");
            args.Add(resumeSessionId);
        }

        return args;
    }
}
