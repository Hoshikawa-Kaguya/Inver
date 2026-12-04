using Inver.Core.Configuration;

namespace Inver.Agents;

/// <summary>
/// 统一管理全部内置无头 Agent 驱动器的注册、可用性探测与优先级选择。
/// </summary>
public sealed class AgentRunnerRegistry
{
    private readonly IReadOnlyDictionary<AgentKind, IAgentRunner> _runners;

    /// <summary>
    /// 初始化包含 Antigravity、Claude Code 与 Codex 的默认无头驱动注册表。
    /// </summary>
    /// <param name="runners">可选自定义驱动集合（便于扩展或单测替身）。</param>
    public AgentRunnerRegistry(IEnumerable<IAgentRunner>? runners = null)
    {
        IEnumerable<IAgentRunner> source = runners ??
        [
            new AntigravityAgentRunner(),
            new ClaudeCodeAgentRunner(),
            new CodexAgentRunner(),
        ];

        _runners = source.ToDictionary(runner => runner.Kind);
    }

    /// <summary>
    /// 按类型获取指定无头驱动器。
    /// </summary>
    /// <param name="kind">Agent 类型。</param>
    /// <returns>对应的驱动实例。</returns>
    public IAgentRunner GetRunner(AgentKind kind)
    {
        if (_runners.TryGetValue(kind, out IAgentRunner? runner))
        {
            return runner;
        }

        throw new ArgumentOutOfRangeException(nameof(kind), kind, "未注册对应的 Agent 无头驱动。");
    }

    /// <summary>
    /// 按用户显式指定、本机默认配置或首款已安装驱动的优先级解析可用驱动器。
    /// </summary>
    /// <param name="explicitKind">可选命令行显式指定类型。</param>
    /// <param name="preferredDefault">配置文件首选类型。</param>
    /// <returns>可用驱动器；若全部未安装则抛出异常。</returns>
    public IAgentRunner ResolveAvailableRunner(
        AgentKind? explicitKind,
        AgentKind preferredDefault)
    {
        if (explicitKind is not null)
        {
            return GetRunner(explicitKind.Value);
        }

        if (_runners.TryGetValue(preferredDefault, out IAgentRunner? preferred)
            && preferred.TryResolveExecutable(out _))
        {
            return preferred;
        }

        foreach (IAgentRunner candidate in _runners.Values)
        {
            if (candidate.TryResolveExecutable(out _))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("本机未探测到任何可用的 AI Agent CLI（agy / claude / codex），请先安装后再运行无头编排命令。");
    }

    /// <summary>
    /// 解析命令行 Agent 别名（支持 <c>agy</c> / <c>antigravity</c> / <c>claude</c> / <c>codex</c>）。
    /// </summary>
    /// <param name="alias">用户输入别名。</param>
    /// <returns>对应 <see cref="AgentKind"/>。</returns>
    public static AgentKind ParseAlias(string alias)
    {
        return alias.Trim().ToLowerInvariant() switch
        {
            "agy" or "antigravity" => AgentKind.Antigravity,
            "claude" or "claude-code" or "claudecode" => AgentKind.ClaudeCode,
            "codex" => AgentKind.Codex,
            _ => throw new ArgumentException($"不支持的 Agent 名称: {alias}（支持: agy / claude / codex）", nameof(alias)),
        };
    }
}
