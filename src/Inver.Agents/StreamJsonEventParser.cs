using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Inver.Agents;

/// <summary>
/// 解析 Antigravity / Claude Code（<c>stream-json</c>）与 Codex（<c>exec --json</c>）无头输出行的纯协议解析器。
/// </summary>
public static class StreamJsonEventParser
{
    /// <summary>
    /// 解析一行 Antigravity / Claude Code 的 NDJSON <c>stream-json</c> 事件。
    /// </summary>
    /// <param name="rawLine">标准输出单行文本。</param>
    /// <returns>零条或多条标准化事件。</returns>
    public static IReadOnlyList<AgentStreamEvent> ParseStreamJsonLine(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return [];
        }

        JsonObject? obj = TryParseObject(rawLine);
        if (obj is null)
        {
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.Status,
                    Text = rawLine.Trim(),
                },
            ];
        }

        string? type = GetString(obj, "type");
        string? agyEvent = GetString(obj, "event");
        if (type is null && !string.IsNullOrWhiteSpace(agyEvent))
        {
            return ParseAntigravityEvent(obj, agyEvent, rawLine);
        }

        string? sessionId = GetString(obj, "session_id") ?? GetString(obj, "conversation_id");

        return type switch
        {
            "system" => ParseSystemEvent(obj, sessionId),
            "stream_event" => ParseStreamDeltaEvent(obj, sessionId),
            "assistant" => ParseAssistantMessageEvent(obj, sessionId),
            "tool_use" =>
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.ToolUse,
                    ToolName = GetString(obj, "name") ?? "tool",
                    Text = GetString(obj, "name") ?? "tool",
                    SessionId = sessionId,
                },
            ],
            "result" => ParseResultEvent(obj, sessionId),
            "error" =>
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.Error,
                    Text = GetString(obj, "message") ?? GetString(obj, "error") ?? rawLine.Trim(),
                    SessionId = sessionId,
                    IsFinalTurnEvent = true,
                },
            ],
            _ => [],
        };
    }

    /// <summary>
    /// 解析一行 Codex（<c>codex exec --json</c>）的 JSONL 事件。
    /// </summary>
    /// <param name="rawLine">标准输出单行文本。</param>
    /// <returns>零条或多条标准化事件。</returns>
    public static IReadOnlyList<AgentStreamEvent> ParseCodexJsonLine(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return [];
        }

        JsonObject? obj = TryParseObject(rawLine);
        if (obj is null)
        {
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.Status,
                    Text = rawLine.Trim(),
                },
            ];
        }

        string? type = GetString(obj, "type");
        return type switch
        {
            "thread.started" or "session.started" => ParseCodexSessionStarted(obj),
            // 仅在 item.completed 时产出完整消息与工具事件，避免 item.updated 造成重复刷屏。
            "item.completed" => ParseCodexItemEvent(obj),
            "turn.completed" =>
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.TurnCompleted,
                    IsFinalTurnEvent = true,
                },
            ],
            "turn.failed" => ParseCodexTurnFailed(obj),
            "error" =>
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.Error,
                    Text = GetString(obj, "message") ?? rawLine.Trim(),
                    IsFinalTurnEvent = true,
                },
            ],
            _ => [],
        };
    }

    private static IReadOnlyList<AgentStreamEvent> ParseAntigravityEvent(
        JsonObject obj,
        string eventName,
        string rawLine)
    {
        string? conversationId = GetString(obj, "conversation_id");
        return eventName switch
        {
            "init" => !string.IsNullOrWhiteSpace(conversationId)
                ?
                [
                    new AgentStreamEvent
                    {
                        Kind = AgentEventKind.SessionStarted,
                        SessionId = conversationId,
                        Text = "init",
                    },
                ]
                : [],
            "step_update" => ParseAntigravityStepUpdate(obj, conversationId),
            "result" => ParseAntigravityResult(obj, conversationId),
            "error" =>
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.Error,
                    Text = GetString(obj, "message") ?? GetString(obj, "error") ?? rawLine.Trim(),
                    SessionId = conversationId,
                    IsFinalTurnEvent = true,
                },
            ],
            _ => [],
        };
    }

    private static IReadOnlyList<AgentStreamEvent> ParseAntigravityStepUpdate(JsonObject obj, string? outerConversationId)
    {
        if (obj["step_update"] is not JsonObject step)
        {
            return [];
        }

        string? sessionId = GetString(step, "conversation_id") ?? outerConversationId;
        string? textDelta = GetString(step, "text_delta");
        if (!string.IsNullOrEmpty(textDelta))
        {
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.AssistantTextDelta,
                    Text = textDelta,
                    SessionId = sessionId,
                },
            ];
        }

        string? stepType = GetString(step, "step_type");
        string? state = GetString(step, "state");
        string? toolName = GetString(step, "tool_name") ?? GetString(step, "name");
        bool isToolStep = !string.IsNullOrWhiteSpace(toolName)
            || (!string.IsNullOrWhiteSpace(stepType)
                && !string.Equals(stepType, "user_input", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(stepType, "agent_response", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(stepType, "thinking", StringComparison.OrdinalIgnoreCase));

        if (isToolStep && string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            string label = toolName ?? stepType ?? "tool";
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.ToolUse,
                    ToolName = label,
                    Text = label,
                    SessionId = sessionId,
                },
            ];
        }

        return [];
    }

    private static IReadOnlyList<AgentStreamEvent> ParseAntigravityResult(JsonObject obj, string? outerConversationId)
    {
        JsonObject resultObj = obj["result"] as JsonObject ?? obj;
        string? sessionId = GetString(resultObj, "conversation_id") ?? outerConversationId;
        string? status = GetString(resultObj, "status");
        string? errorText = GetString(resultObj, "error");
        string responseText = GetString(resultObj, "response") ?? string.Empty;

        bool isError = string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(errorText);

        return
        [
            new AgentStreamEvent
            {
                Kind = isError ? AgentEventKind.Error : AgentEventKind.TurnCompleted,
                Text = isError ? (errorText ?? "Antigravity turn failed") : responseText,
                SessionId = sessionId,
                IsFinalTurnEvent = true,
            },
        ];
    }

    private static IReadOnlyList<AgentStreamEvent> ParseSystemEvent(JsonObject obj, string? sessionId)
    {
        string? subtype = GetString(obj, "subtype");
        bool isInitSubtype = string.IsNullOrWhiteSpace(subtype)
            || string.Equals(subtype, "init", StringComparison.OrdinalIgnoreCase);
        if (isInitSubtype && !string.IsNullOrWhiteSpace(sessionId))
        {
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.SessionStarted,
                    SessionId = sessionId,
                    Text = subtype ?? "init",
                },
            ];
        }

        return [];
    }

    private static IReadOnlyList<AgentStreamEvent> ParseStreamDeltaEvent(JsonObject obj, string? sessionId)
    {
        if (obj["event"] is not JsonObject inner)
        {
            return [];
        }

        if (string.Equals(GetString(inner, "type"), "content_block_delta", StringComparison.Ordinal)
            && inner["delta"] is JsonObject delta
            && GetString(delta, "text") is string text
            && text.Length > 0)
        {
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.AssistantTextDelta,
                    Text = text,
                    SessionId = sessionId,
                },
            ];
        }

        return [];
    }

    private static List<AgentStreamEvent> ParseAssistantMessageEvent(JsonObject obj, string? sessionId)
    {
        if (obj["message"] is not JsonObject message || message["content"] is not JsonArray contentArray)
        {
            return [];
        }

        List<AgentStreamEvent> events = [];
        StringBuilder textBuilder = new();

        foreach (JsonNode? blockNode in contentArray)
        {
            if (blockNode is not JsonObject block)
            {
                continue;
            }

            string? blockType = GetString(block, "type");
            if (string.Equals(blockType, "text", StringComparison.Ordinal))
            {
                string? chunk = GetString(block, "text");
                if (!string.IsNullOrEmpty(chunk))
                {
                    textBuilder.Append(chunk);
                }
            }
            else if (string.Equals(blockType, "tool_use", StringComparison.Ordinal))
            {
                string toolName = GetString(block, "name") ?? "tool";
                events.Add(new AgentStreamEvent
                {
                    Kind = AgentEventKind.ToolUse,
                    ToolName = toolName,
                    Text = toolName,
                    SessionId = sessionId,
                });
            }
        }

        if (textBuilder.Length > 0)
        {
            events.Add(new AgentStreamEvent
            {
                Kind = AgentEventKind.AssistantMessage,
                Text = textBuilder.ToString(),
                SessionId = sessionId,
            });
        }

        return events;
    }

    private static IReadOnlyList<AgentStreamEvent> ParseResultEvent(JsonObject obj, string? sessionId)
    {
        bool isError = obj["is_error"] is JsonValue errVal && errVal.TryGetValue(out bool flag) && flag;
        string resultText = GetString(obj, "result") ?? string.Empty;

        return
        [
            new AgentStreamEvent
            {
                Kind = isError ? AgentEventKind.Error : AgentEventKind.TurnCompleted,
                Text = resultText,
                SessionId = sessionId,
                IsFinalTurnEvent = true,
            },
        ];
    }

    private static IReadOnlyList<AgentStreamEvent> ParseCodexSessionStarted(JsonObject obj)
    {
        string? threadId = GetString(obj, "thread_id") ?? GetString(obj, "session_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return [];
        }

        return
        [
            new AgentStreamEvent
            {
                Kind = AgentEventKind.SessionStarted,
                SessionId = threadId,
                Text = "started",
            },
        ];
    }

    private static IReadOnlyList<AgentStreamEvent> ParseCodexItemEvent(JsonObject obj)
    {
        if (obj["item"] is not JsonObject item)
        {
            return [];
        }

        string? itemType = GetString(item, "type");
        if (string.Equals(itemType, "agent_message", StringComparison.Ordinal)
            || string.Equals(itemType, "message", StringComparison.Ordinal))
        {
            string? text = GetString(item, "text");
            if (!string.IsNullOrWhiteSpace(text))
            {
                return
                [
                    new AgentStreamEvent
                    {
                        Kind = AgentEventKind.AssistantMessage,
                        Text = text,
                    },
                ];
            }
        }

        if (string.Equals(itemType, "command_execution", StringComparison.Ordinal)
            || string.Equals(itemType, "mcp_tool_call", StringComparison.Ordinal))
        {
            string tool = GetString(item, "tool") ?? GetString(item, "command") ?? itemType ?? "tool";
            return
            [
                new AgentStreamEvent
                {
                    Kind = AgentEventKind.ToolUse,
                    ToolName = tool,
                    Text = tool,
                },
            ];
        }

        return [];
    }

    private static IReadOnlyList<AgentStreamEvent> ParseCodexTurnFailed(JsonObject obj)
    {
        string? message = obj["error"] is JsonObject errObj
            ? GetString(errObj, "message")
            : GetString(obj, "message");
        return
        [
            new AgentStreamEvent
            {
                Kind = AgentEventKind.Error,
                Text = message ?? "Codex turn failed",
                IsFinalTurnEvent = true,
            },
        ];
    }

    private static JsonObject? TryParseObject(string rawLine)
    {
        try
        {
            return JsonNode.Parse(rawLine) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonObject obj, string propertyName)
    {
        if (obj[propertyName] is JsonValue val && val.TryGetValue(out string? str))
        {
            return str;
        }

        return null;
    }
}
