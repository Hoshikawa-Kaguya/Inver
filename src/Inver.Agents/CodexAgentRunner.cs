using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// Codex CLI（<c>codex</c>）无头驱动适配器：基于 <c>codex exec --sandbox read-only --json</c> 与 <c>resume</c> 实现严格只读沙箱下的多轮会话。
/// </summary>
public sealed class CodexAgentRunner : IAgentRunner
{
    /// <summary>
    /// 默认可执行命令名。
    /// </summary>
    public const string DEFAULT_BINARY = "codex";

    /// <inheritdoc />
    public AgentKind Kind => AgentKind.Codex;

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
        string executable = AgentExecutableLocator.ResolveExecutableOrThrow(request, BinaryName, "Codex");
        string workingDir = AgentExecutableLocator.ResolveWorkingDirectory(request.WorkingDirectory);

        IAgentSession session = new CodexAgentSession(
            executable,
            workingDir,
            request.ResumeSessionId,
            request.CustomLeadingArguments);

        return Task.FromResult(session);
    }
}
