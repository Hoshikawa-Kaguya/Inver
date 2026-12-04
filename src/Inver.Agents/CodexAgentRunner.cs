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
        string executable = ResolveExecutableOrThrow(request);
        string workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Directory.GetCurrentDirectory()
            : request.WorkingDirectory;

        IAgentSession session = new CodexAgentSession(
            executable,
            workingDir,
            request.ResumeSessionId,
            request.CustomLeadingArguments);

        return Task.FromResult(session);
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

        throw new InvalidOperationException($"未在本机 PATH 中找到 {BinaryName}，请先安装 Codex CLI 或改用其他已安装的 Agent。");
    }
}
