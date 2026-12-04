using System.Text.Json;
using System.Text.Json.Nodes;
using Inver.Core.Configuration;
using Inver.Core.Localization;

namespace Inver.Mcp;

/// <summary>
/// 标准 Model Context Protocol（JSON-RPC 2.0 over stdio NDJSON）服务端实现。
/// </summary>
public sealed class StdioMcpServer
{
    private const string PROTOCOL_VERSION = "2024-11-05";
    private const string SERVER_NAME = "inver";
    private const string SERVER_VERSION = "0.1.0";
    private const int JSON_RPC_PARSE_ERROR = -32700;
    private const int JSON_RPC_METHOD_NOT_FOUND = -32601;
    private const int JSON_RPC_INVALID_PARAMS = -32602;
    private const int JSON_RPC_INTERNAL_ERROR = -32603;

    private readonly ContextToolService _toolService;
    private readonly ILocalizationService _localization;
    private readonly TextReader _input;
    private readonly TextWriter _output;

    /// <summary>
    /// 初始化 stdio MCP 服务端。
    /// </summary>
    /// <param name="toolService">上下文工具业务逻辑服务。</param>
    /// <param name="input">标准输入读取器（默认 <see cref="Console.In"/>）。</param>
    /// <param name="output">标准输出写入器（默认 <see cref="Console.Out"/>）。</param>
    /// <param name="localization">可选语言服务；未提供时继承 <paramref name="toolService"/> 的语言服务。</param>
    public StdioMcpServer(
        ContextToolService toolService,
        TextReader? input = null,
        TextWriter? output = null,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(toolService);
        _toolService = toolService;
        _localization = localization ?? toolService.Localization;
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
    }

    /// <summary>
    /// 持续读取标准输入上的每行 JSON-RPC 2.0 消息并输出对应响应，直至 EOF 或取消。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await _input.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject? response = await HandleRawLineAsync(line, cancellationToken);
            if (response is null)
            {
                continue;
            }

            await _output.WriteLineAsync(response.ToJsonString(InverJsonOptions.Compact));
            await _output.FlushAsync(cancellationToken);
        }
    }

    private async Task<JsonObject?> HandleRawLineAsync(string rawLine, CancellationToken cancellationToken)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawLine);
        }
        catch (JsonException ex)
        {
            return BuildErrorResponse(null, JSON_RPC_PARSE_ERROR, $"JSON 解析失败: {ex.Message}");
        }

        if (parsed is not JsonObject request)
        {
            return BuildErrorResponse(null, JSON_RPC_PARSE_ERROR, "JSON-RPC 请求根节点必须为对象。");
        }

        JsonNode? idNode = request["id"]?.DeepClone();
        JsonNode? methodNode = request["method"];
        JsonObject? paramsObj = request["params"] as JsonObject;

        // 通知类消息（无 id）按 JSON-RPC 2.0 规范不返回响应体。
        if (idNode is null)
        {
            return null;
        }

        if (methodNode is not JsonValue methodValue
            || !methodValue.TryGetValue(out string? method)
            || string.IsNullOrWhiteSpace(method))
        {
            return BuildErrorResponse(idNode, JSON_RPC_INVALID_PARAMS, "缺少或无效的字符串 method 字段。");
        }

        try
        {
            return method switch
            {
                "initialize" => BuildSuccessResponse(idNode, BuildInitializeResult(paramsObj)),
                "ping" => BuildSuccessResponse(idNode, new JsonObject()),
                "tools/list" => BuildSuccessResponse(idNode, new JsonObject
                {
                    ["tools"] = McpToolCatalog.BuildToolsArray(_localization),
                }),
                "tools/call" => BuildSuccessResponse(idNode, await HandleToolCallAsync(paramsObj, cancellationToken)),
                _ => BuildErrorResponse(idNode, JSON_RPC_METHOD_NOT_FOUND, $"不支持的 MCP 方法: {method}"),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return BuildSuccessResponse(idNode, FormatToolResult(McpToolResult.Fail(ex.Message)));
        }
        catch (Exception ex)
        {
            return BuildErrorResponse(idNode, JSON_RPC_INTERNAL_ERROR, ex.Message);
        }
    }

    private static JsonObject BuildInitializeResult(JsonObject? paramsObj)
    {
        string requestedVersion = paramsObj?["protocolVersion"]?.GetValue<string>() ?? PROTOCOL_VERSION;
        return new JsonObject
        {
            ["protocolVersion"] = requestedVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false,
                },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = SERVER_NAME,
                ["version"] = SERVER_VERSION,
            },
        };
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonObject? paramsObj, CancellationToken cancellationToken)
    {
        string? toolName = paramsObj?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return FormatToolResult(McpToolResult.Fail("tools/call 缺少工具名 name。"));
        }

        JsonObject args = paramsObj?["arguments"] as JsonObject ?? new JsonObject();
        McpToolResult result = toolName switch
        {
            "inver_bootstrap" => await _toolService.BootstrapAsync(
                RequireString(args, "projectPath"),
                cancellationToken),

            "inver_list" => await _toolService.ListFilesAsync(
                RequireString(args, "projectPath"),
                OptionalString(args, "category"),
                cancellationToken),

            "inver_read" => await _toolService.ReadFileAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "relativePath"),
                OptionalInt(args, "startLine"),
                OptionalInt(args, "endLine"),
                cancellationToken),

            "inver_write" => await _toolService.WriteFileAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "relativePath"),
                RequireString(args, "content"),
                cancellationToken),

            "inver_search" => await _toolService.SearchAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "query"),
                OptionalInt(args, "maxResults"),
                cancellationToken),

            "inver_archive" => await _toolService.ArchiveFileAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "sourceRelativePath"),
                cancellationToken),

            "inver_phase_update" => await _toolService.UpdatePhaseAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "phaseId"),
                RequireString(args, "title"),
                cancellationToken: cancellationToken),

            "inver_phase_close" => await _toolService.ClosePhaseAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "phaseId"),
                cancellationToken),

            "inver_evidence_register" => await _toolService.RegisterEvidenceAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "relativePath"),
                RequireString(args, "phaseId"),
                RequireString(args, "purpose"),
                OptionalString(args, "content"),
                OptionalString(args, "sourceFilePath"),
                cancellationToken),

            "inver_evidence_demote" => await _toolService.DemoteEvidenceAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "relativePath"),
                cancellationToken),

            "inver_evidence_clean" => await _toolService.CleanEvidenceAsync(
                RequireString(args, "projectPath"),
                RequireString(args, "relativePath"),
                cancellationToken),

            "inver_secret_list" => await _toolService.ListSecretsAsync(
                RequireString(args, "projectPath"),
                cancellationToken),

            "inver_sync_status" => await _toolService.GetSyncStatusAsync(
                RequireString(args, "projectPath"),
                OptionalBool(args, "fetchRemotes") ?? false,
                cancellationToken),

            _ => McpToolResult.Fail($"未知 MCP 工具: {toolName}"),
        };

        return FormatToolResult(result);
    }

    private static JsonObject FormatToolResult(McpToolResult result)
    {
        // 面向 AI Agent 的工具响应使用紧凑单行 JSON，消除多行缩进与转义换行带来的额外 Token 开销。
        string serializedPayload = JsonSerializer.Serialize(result.Payload, InverJsonOptions.Compact);
        return new JsonObject
        {
            ["isError"] = result.IsError,
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = serializedPayload,
                },
            },
        };
    }

    private static JsonObject BuildSuccessResponse(JsonNode id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject BuildErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static string RequireString(JsonObject args, string key)
    {
        string? value = OptionalString(args, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"缺少必需字符串参数: {key}");
        }

        return value;
    }

    private static string? OptionalString(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        return node.GetValue<string>();
    }

    private static int? OptionalInt(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        return node.GetValue<int>();
    }

    private static bool? OptionalBool(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        return node.GetValue<bool>();
    }
}
