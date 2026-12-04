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

        args.Add("-p");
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

        throw new InvalidOperationException($"未在本机 PATH 中找到 {BinaryName}，请先安装 Antigravity CLI 或改用其他已安装的 Agent。");
    }
}
