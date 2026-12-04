using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Inver.Rules;

/// <summary>
/// 针对 JSON 与 TOML 格式的 MCP 配置文件执行结构化局部精准补丁，仅增删 <c>inver</c> 条目并保留原有其他配置与注释。
/// </summary>
public static partial class McpConfigPatcher
{
    /// <summary>
    /// 注册在各 Agent MCP 配置中的固定服务器键名。
    /// </summary>
    public const string SERVER_KEY = "inver";

    private const string JSON_SERVERS_PROPERTY = "mcpServers";
    private const string TOML_SECTION_HEADER = "[mcp_servers.inver]";

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// 检测给定 MCP 配置文件文本中是否已注册 <c>inver</c> 服务器条目。
    /// </summary>
    /// <param name="format">配置文件格式。</param>
    /// <param name="content">现有配置文件文本。</param>
    /// <returns>若已注册则返回 <c>true</c>。</returns>
    public static bool IsRegistered(McpConfigFormat format, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        return format switch
        {
            McpConfigFormat.JsonMcpServers => IsRegisteredInJson(content),
            McpConfigFormat.TomlMcpServers => TomlSectionHeaderRegex().IsMatch(NormalizeLf(content)),
            _ => false,
        };
    }

    /// <summary>
    /// 在配置文件文本中幂等注入或更新 <c>inver</c> stdio MCP 服务器定义。
    /// </summary>
    /// <param name="format">配置文件格式。</param>
    /// <param name="existingContent">原文件内容；文件不存在时传空字符串。</param>
    /// <param name="inverCommand">Inver 可执行文件绝对路径或命令名。</param>
    /// <returns>更新后的文本与是否发生变更。</returns>
    public static (string UpdatedContent, bool Changed) Register(
        McpConfigFormat format,
        string existingContent,
        string inverCommand)
    {
        if (string.IsNullOrWhiteSpace(inverCommand))
        {
            throw new ArgumentException("Inver 可执行命令不能为空。", nameof(inverCommand));
        }

        return format switch
        {
            McpConfigFormat.JsonMcpServers => RegisterInJson(existingContent, inverCommand.Trim()),
            McpConfigFormat.TomlMcpServers => RegisterInToml(existingContent, inverCommand.Trim()),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "不支持的 MCP 配置格式。"),
        };
    }

    /// <summary>
    /// 从配置文件文本中精准移除 <c>inver</c> 条目，保留其他所有配置项与注释。
    /// </summary>
    /// <param name="format">配置文件格式。</param>
    /// <param name="existingContent">原文件内容。</param>
    /// <returns>更新后的文本与是否实际移除了条目。</returns>
    public static (string UpdatedContent, bool Removed) Unregister(McpConfigFormat format, string existingContent)
    {
        if (string.IsNullOrWhiteSpace(existingContent))
        {
            return (existingContent, false);
        }

        return format switch
        {
            McpConfigFormat.JsonMcpServers => UnregisterFromJson(existingContent),
            McpConfigFormat.TomlMcpServers => UnregisterFromToml(existingContent),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "不支持的 MCP 配置格式。"),
        };
    }

    private static bool IsRegisteredInJson(string content)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(content);
            return root is JsonObject rootObj
                && rootObj[JSON_SERVERS_PROPERTY] is JsonObject servers
                && servers.ContainsKey(SERVER_KEY);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (string UpdatedContent, bool Changed) RegisterInJson(string existingContent, string inverCommand)
    {
        JsonObject rootObj;
        if (string.IsNullOrWhiteSpace(existingContent))
        {
            rootObj = new JsonObject();
        }
        else
        {
            JsonNode? parsed = JsonNode.Parse(existingContent);
            rootObj = parsed as JsonObject
                ?? throw new InvalidDataException("目标 MCP JSON 配置文件根节点必须是对象。");
        }

        if (rootObj[JSON_SERVERS_PROPERTY] is not JsonObject serversObj)
        {
            serversObj = new JsonObject();
            rootObj[JSON_SERVERS_PROPERTY] = serversObj;
        }

        JsonObject desiredEntry = new()
        {
            ["command"] = inverCommand,
            ["args"] = new JsonArray("mcp"),
        };

        if (serversObj[SERVER_KEY] is JsonNode existingEntry
            && JsonNode.DeepEquals(existingEntry, desiredEntry))
        {
            return (existingContent, false);
        }

        serversObj[SERVER_KEY] = desiredEntry;
        string serialized = NormalizeLf(rootObj.ToJsonString(PrettyJsonOptions)) + "\n";
        return (serialized, true);
    }

    private static (string UpdatedContent, bool Removed) UnregisterFromJson(string existingContent)
    {
        JsonNode? parsed = JsonNode.Parse(existingContent);
        if (parsed is not JsonObject rootObj
            || rootObj[JSON_SERVERS_PROPERTY] is not JsonObject serversObj
            || !serversObj.Remove(SERVER_KEY))
        {
            return (existingContent, false);
        }

        string serialized = NormalizeLf(rootObj.ToJsonString(PrettyJsonOptions)) + "\n";
        return (serialized, true);
    }

    private static (string UpdatedContent, bool Changed) RegisterInToml(string existingContent, string inverCommand)
    {
        string normalized = NormalizeLf(existingContent);
        string sectionBlock = BuildTomlSection(inverCommand);
        (int startLine, int endLineExclusive, string[] lines) = FindTomlSectionLineRange(normalized);

        if (startLine >= 0)
        {
            string currentSlice = string.Join('\n', lines[startLine..endLineExclusive]).TrimEnd('\n');
            if (string.Equals(currentSlice, sectionBlock, StringComparison.Ordinal))
            {
                return (EnsureTrailingLf(normalized), false);
            }

            List<string> rebuilt =
            [
                .. lines[..startLine],
                sectionBlock,
                .. lines[endLineExclusive..],
            ];
            return (EnsureTrailingLf(string.Join('\n', rebuilt)), true);
        }

        string trimmed = normalized.TrimEnd('\n');
        string appended = string.IsNullOrEmpty(trimmed)
            ? sectionBlock + "\n"
            : trimmed + "\n\n" + sectionBlock + "\n";
        return (appended, true);
    }

    private static (string UpdatedContent, bool Removed) UnregisterFromToml(string existingContent)
    {
        string normalized = NormalizeLf(existingContent);
        (int startLine, int endLineExclusive, string[] lines) = FindTomlSectionLineRange(normalized);
        if (startLine < 0)
        {
            return (existingContent, false);
        }

        string before = string.Join('\n', lines[..startLine]).TrimEnd('\n');
        string after = string.Join('\n', lines[endLineExclusive..]).TrimStart('\n');

        string combined = (string.IsNullOrEmpty(before), string.IsNullOrEmpty(after)) switch
        {
            (true, true) => string.Empty,
            (false, true) => before + "\n",
            (true, false) => EnsureTrailingLf(after),
            (false, false) => before + "\n\n" + EnsureTrailingLf(after),
        };
        return (combined, true);
    }

    private static (int StartLine, int EndLineExclusive, string[] Lines) FindTomlSectionLineRange(string normalizedContent)
    {
        if (string.IsNullOrEmpty(normalizedContent))
        {
            return (-1, -1, []);
        }

        string[] lines = normalizedContent.Split('\n');
        int start = -1;

        for (int index = 0; index < lines.Length; index++)
        {
            string trimmed = lines[index].Trim();
            if (start < 0)
            {
                if (string.Equals(trimmed, TOML_SECTION_HEADER, StringComparison.Ordinal))
                {
                    start = index;
                }

                continue;
            }

            // 命中下一个独立 TOML 表头（但排除子表 [mcp_servers.inver.*]）即结束当前段落。
            if (trimmed.StartsWith('[') && !trimmed.StartsWith("[mcp_servers.inver.", StringComparison.Ordinal))
            {
                return (start, index, lines);
            }
        }

        return start >= 0 ? (start, lines.Length, lines) : (-1, -1, lines);
    }

    private static string BuildTomlSection(string inverCommand)
    {
        string escapedCommand = EscapeTomlBasicString(inverCommand);
        return
            $"{TOML_SECTION_HEADER}\n" +
            $"command = \"{escapedCommand}\"\n" +
            "args = [\"mcp\"]";
    }

    private static string EscapeTomlBasicString(string value)
    {
        StringBuilder sb = new(value.Length + 8);
        foreach (char ch in value)
        {
            _ = ch switch
            {
                '\\' => sb.Append(@"\\"),
                '"' => sb.Append(@"\"""),
                _ => sb.Append(ch),
            };
        }

        return sb.ToString();
    }

    private static string NormalizeLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string EnsureTrailingLf(string text) =>
        string.IsNullOrEmpty(text) || text.EndsWith('\n') ? text : text + "\n";

    [GeneratedRegex(@"^\s*\[mcp_servers\.inver\]\s*$", RegexOptions.Multiline | RegexOptions.Compiled)]
    private static partial Regex TomlSectionHeaderRegex();
}
