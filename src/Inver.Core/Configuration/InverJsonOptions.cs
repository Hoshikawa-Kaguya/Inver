using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Inver.Core.Configuration;

/// <summary>
/// Inver 全局共享的 JSON 序列化配置，统一采用 camelCase、字符串枚举与原生 UTF-8 中文直出。
/// </summary>
public static class InverJsonOptions
{
    /// <summary>
    /// 面向磁盘持久化文件与可读输出的标准缩进 JSON 选项。
    /// </summary>
    public static JsonSerializerOptions Default { get; } = Create(writeIndented: true);

    /// <summary>
    /// 面向 NDJSON 协议流（MCP stdio 与本机 IPC 管道）的单行紧凑 JSON 选项。
    /// </summary>
    public static JsonSerializerOptions Compact { get; } = Create(writeIndented: false);

    private static JsonSerializerOptions Create(bool writeIndented)
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = writeIndented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            NewLine = "\n",
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
