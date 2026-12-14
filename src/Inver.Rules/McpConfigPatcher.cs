using System.Globalization;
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

    private static readonly string[] WindowsExecutableExtensions = [".exe", ".cmd", ".bat", ".ps1"];

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// 检测给定 MCP 配置文件文本中 <c>inver</c> 服务器的注册状态并提取其 <c>command</c> 值。
    /// </summary>
    /// <param name="format">配置文件格式。</param>
    /// <param name="content">现有配置文件文本。</param>
    /// <returns>包含是否注册与已配置命令字符串的检测结果。</returns>
    public static McpRegistrationInspection Inspect(McpConfigFormat format, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return McpRegistrationInspection.NotRegistered;
        }

        return format switch
        {
            McpConfigFormat.JsonMcpServers => InspectInJson(content),
            McpConfigFormat.TomlMcpServers => InspectInToml(content),
            _ => McpRegistrationInspection.NotRegistered,
        };
    }

    /// <summary>
    /// 检测给定 MCP 配置文件文本中是否已注册 <c>inver</c> 服务器条目。
    /// </summary>
    /// <param name="format">配置文件格式。</param>
    /// <param name="content">现有配置文件文本。</param>
    /// <returns>若已注册则返回 <c>true</c>。</returns>
    public static bool IsRegistered(McpConfigFormat format, string? content) =>
        Inspect(format, content).IsRegistered;

    /// <summary>
    /// 校验已注册的 MCP <c>command</c> 在本机是否指向真实存在的可执行文件或可在 <c>PATH</c> 中解析的命令。
    /// </summary>
    /// <param name="command">配置文件中提取出的可执行路径或命令名。</param>
    /// <returns>若可执行目标存在则返回 <c>true</c>；为空或路径/命令失效则返回 <c>false</c>。</returns>
    public static bool IsCommandAvailable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string trimmed = command.Trim();
        bool hasPathSeparator = Path.IsPathRooted(trimmed)
            || trimmed.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || trimmed.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

        if (hasPathSeparator)
        {
            return IsExecutableFilePresent(trimmed);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        string[] directories = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawDir in directories)
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            string candidate = Path.Combine(dir, trimmed);
            if (IsExecutableFilePresent(candidate))
            {
                return true;
            }
        }

        return false;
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

    private static McpRegistrationInspection InspectInJson(string content)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(content);
            if (root is not JsonObject rootObj
                || rootObj[JSON_SERVERS_PROPERTY] is not JsonObject servers
                || !servers.ContainsKey(SERVER_KEY))
            {
                return McpRegistrationInspection.NotRegistered;
            }

            string? command = null;
            if (servers[SERVER_KEY] is JsonObject entry
                && entry["command"] is JsonValue cmdVal
                && cmdVal.TryGetValue(out string? rawCmd)
                && !string.IsNullOrWhiteSpace(rawCmd))
            {
                command = rawCmd.Trim();
            }

            return new McpRegistrationInspection
            {
                IsRegistered = true,
                Command = command,
            };
        }
        catch (JsonException)
        {
            return McpRegistrationInspection.NotRegistered;
        }
    }

    private static McpRegistrationInspection InspectInToml(string content)
    {
        string normalized = NormalizeLf(content);
        (int startLine, int endLineExclusive, string[] lines) = FindTomlSectionLineRange(normalized);
        if (startLine < 0)
        {
            return McpRegistrationInspection.NotRegistered;
        }

        for (int index = startLine + 1; index < endLineExclusive; index++)
        {
            string trimmed = lines[index].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            // 命中 [mcp_servers.inver.*] 子表后即结束对顶层 command 键的扫描。
            if (trimmed.StartsWith('['))
            {
                break;
            }

            if (TryExtractTomlCommandValue(trimmed, out string? command))
            {
                return new McpRegistrationInspection
                {
                    IsRegistered = true,
                    Command = string.IsNullOrWhiteSpace(command) ? null : command.Trim(),
                };
            }
        }

        return new McpRegistrationInspection
        {
            IsRegistered = true,
            Command = null,
        };
    }

    private static bool TryExtractTomlCommandValue(string trimmedLine, out string? command)
    {
        command = null;
        Match keyMatch = TomlCommandAssignmentRegex().Match(trimmedLine);
        if (!keyMatch.Success)
        {
            return false;
        }

        ReadOnlySpan<char> rawValue = trimmedLine.AsSpan(keyMatch.Length).TrimStart();
        if (rawValue.IsEmpty)
        {
            return true;
        }

        if (rawValue[0] == '"')
        {
            return TryParseTomlBasicString(rawValue, out command);
        }

        if (rawValue[0] == '\'')
        {
            return TryParseTomlLiteralString(rawValue, out command);
        }

        return false;
    }

    private static bool TryParseTomlBasicString(ReadOnlySpan<char> rawValue, out string? value)
    {
        value = null;
        if (rawValue.Length < 2 || rawValue[0] != '"')
        {
            return false;
        }

        StringBuilder sb = new(rawValue.Length);
        for (int index = 1; index < rawValue.Length; index++)
        {
            char ch = rawValue[index];
            if (ch == '"')
            {
                if (!HasOnlyTrailingWhitespaceOrComment(rawValue[(index + 1)..]))
                {
                    return false;
                }

                value = sb.ToString();
                return true;
            }

            if (ch != '\\')
            {
                sb.Append(ch);
                continue;
            }

            if (index + 1 >= rawValue.Length)
            {
                return false;
            }

            index++;
            char escaped = rawValue[index];
            switch (escaped)
            {
                case '\\':
                    sb.Append('\\');
                    break;
                case '"':
                    sb.Append('"');
                    break;
                case 't':
                    sb.Append('\t');
                    break;
                case 'n':
                    sb.Append('\n');
                    break;
                case 'r':
                    sb.Append('\r');
                    break;
                case 'b':
                    sb.Append('\b');
                    break;
                case 'f':
                    sb.Append('\f');
                    break;
                case 'u':
                    if (!TryAppendUnicodeEscape(rawValue, ref index, 4, sb))
                    {
                        return false;
                    }

                    break;
                case 'U':
                    if (!TryAppendUnicodeEscape(rawValue, ref index, 8, sb))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool TryAppendUnicodeEscape(ReadOnlySpan<char> rawValue, ref int index, int hexDigits, StringBuilder sb)
    {
        if (index + hexDigits >= rawValue.Length)
        {
            return false;
        }

        ReadOnlySpan<char> hex = rawValue.Slice(index + 1, hexDigits);
        if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codePoint)
            || !Rune.TryCreate(codePoint, out Rune rune))
        {
            return false;
        }

        sb.Append(rune.ToString());
        index += hexDigits;
        return true;
    }

    private static bool TryParseTomlLiteralString(ReadOnlySpan<char> rawValue, out string? value)
    {
        value = null;
        if (rawValue.Length < 2 || rawValue[0] != '\'')
        {
            return false;
        }

        int closingIndex = rawValue[1..].IndexOf('\'');
        if (closingIndex < 0)
        {
            return false;
        }

        int endQuotePos = closingIndex + 1;
        if (!HasOnlyTrailingWhitespaceOrComment(rawValue[(endQuotePos + 1)..]))
        {
            return false;
        }

        value = rawValue.Slice(1, closingIndex).ToString();
        return true;
    }

    private static bool HasOnlyTrailingWhitespaceOrComment(ReadOnlySpan<char> remainder)
    {
        ReadOnlySpan<char> trimmed = remainder.TrimStart();
        return trimmed.IsEmpty || trimmed[0] == '#';
    }

    private static bool IsExecutableFilePresent(string candidatePath)
    {
        if (File.Exists(candidatePath))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows() || HasKnownWindowsExecutableExtension(candidatePath))
        {
            return false;
        }

        foreach (string ext in WindowsExecutableExtensions)
        {
            if (File.Exists(candidatePath + ext))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasKnownWindowsExecutableExtension(string path)
    {
        foreach (string ext in WindowsExecutableExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    [GeneratedRegex(@"^command\s*=\s*", RegexOptions.Compiled)]
    private static partial Regex TomlCommandAssignmentRegex();
}

/// <summary>
/// MCP 配置文件中 <c>inver</c> 条目的静态解析快照。
/// </summary>
public sealed class McpRegistrationInspection
{
    /// <summary>
    /// 表示未在配置文件中发现 <c>inver</c> 条目的单例结果。
    /// </summary>
    public static McpRegistrationInspection NotRegistered { get; } = new()
    {
        IsRegistered = false,
        Command = null,
    };

    /// <summary>
    /// 是否已在配置中注册 <c>inver</c> 服务器条目。
    /// </summary>
    public bool IsRegistered { get; init; }

    /// <summary>
    /// 配置的 <c>command</c> 值；未注册或缺少有效 <c>command</c> 字段时为 <c>null</c>。
    /// </summary>
    public string? Command { get; init; }
}
