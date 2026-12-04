using Inver.Core.Configuration;

namespace Inver.Rules;

/// <summary>
/// 描述单个 AI Agent 工具的全局规则文件与 MCP 配置文件挂载目标。
/// </summary>
public sealed class AgentBindingTarget
{
    /// <summary>
    /// 对应的 AI Agent 枚举类别（自定义扩展目标时为 <c>null</c>）。
    /// </summary>
    public AgentKind? Kind { get; set; }

    /// <summary>
    /// 用于 CLI 与界面展示的短标识名（如 <c>antigravity</c>、<c>claude</c>、<c>codex</c>）。
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 对应 CLI 可执行文件名称（用于体检探测是否已安装）。
    /// </summary>
    public string CliBinaryName { get; set; } = string.Empty;

    /// <summary>
    /// 全局规则 Markdown 文件的绝对路径。
    /// </summary>
    public string RulesFilePath { get; set; } = string.Empty;

    /// <summary>
    /// MCP 配置文件的绝对路径（可选）。
    /// </summary>
    public string? McpConfigFilePath { get; set; }

    /// <summary>
    /// MCP 配置文件的格式类型。
    /// </summary>
    public McpConfigFormat McpFormat { get; set; } = McpConfigFormat.JsonMcpServers;

    /// <summary>
    /// 按指定用户主目录构建三款内置主流 Agent 的标准挂载目标列表。
    /// </summary>
    /// <param name="userHomeDirectory">可选的用户主目录；为 <c>null</c> 时读取当前用户主目录。</param>
    /// <returns>内置挂载目标只读列表。</returns>
    public static IReadOnlyList<AgentBindingTarget> CreateBuiltInTargets(string? userHomeDirectory = null)
    {
        string home = string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userHomeDirectory);

        return
        [
            new AgentBindingTarget
            {
                Kind = AgentKind.Antigravity,
                Name = "antigravity",
                CliBinaryName = "agy",
                RulesFilePath = Path.Combine(home, ".gemini", "GEMINI.md"),
                McpConfigFilePath = Path.Combine(home, ".gemini", "config", "mcp_config.json"),
                McpFormat = McpConfigFormat.JsonMcpServers,
            },
            new AgentBindingTarget
            {
                Kind = AgentKind.ClaudeCode,
                Name = "claude",
                CliBinaryName = "claude",
                RulesFilePath = Path.Combine(home, ".claude", "CLAUDE.md"),
                McpConfigFilePath = Path.Combine(home, ".claude.json"),
                McpFormat = McpConfigFormat.JsonMcpServers,
            },
            new AgentBindingTarget
            {
                Kind = AgentKind.Codex,
                Name = "codex",
                CliBinaryName = "codex",
                RulesFilePath = Path.Combine(home, ".codex", "AGENTS.md"),
                McpConfigFilePath = Path.Combine(home, ".codex", "config.toml"),
                McpFormat = McpConfigFormat.TomlMcpServers,
            },
        ];
    }

    /// <summary>
    /// 按命令行别名（<c>agy</c>/<c>antigravity</c>/<c>claude</c>/<c>codex</c>）解析单个 <see cref="AgentKind"/>。
    /// </summary>
    /// <param name="alias">命令行别名。</param>
    /// <returns>对应的枚举值。</returns>
    public static AgentKind ParseAgentAlias(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new ArgumentException("Agent 名称不能为空。", nameof(alias));
        }

        return alias.Trim().ToLowerInvariant() switch
        {
            "agy" or "antigravity" or "gemini" => AgentKind.Antigravity,
            "claude" or "claudecode" or "claude-code" => AgentKind.ClaudeCode,
            "codex" => AgentKind.Codex,
            _ => throw new ArgumentException($"不支持的 Agent 名称: {alias}（支持 agy/antigravity、claude、codex）", nameof(alias)),
        };
    }
}

/// <summary>
/// MCP 配置文件采用的文本格式。
/// </summary>
public enum McpConfigFormat
{
    /// <summary>
    /// 标准 JSON 格式的 <c>mcpServers</c> 映射。
    /// </summary>
    JsonMcpServers,

    /// <summary>
    /// Codex 使用的 TOML <c>[mcp_servers.inver]</c> 节格式。
    /// </summary>
    TomlMcpServers,
}
