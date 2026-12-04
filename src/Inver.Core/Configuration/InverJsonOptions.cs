using System.Text.Json;
using System.Text.Json.Serialization;

namespace Inver.Core.Configuration;

/// <summary>
/// Inver 全局共享的 JSON 序列化配置，统一采用 camelCase 与字符串枚举。
/// </summary>
public static class InverJsonOptions
{
    /// <summary>
    /// 面向磁盘持久化文件与可读输出的标准 JSON 选项。
    /// </summary>
    public static JsonSerializerOptions Default { get; } = CreateDefault();

    private static JsonSerializerOptions CreateDefault()
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NewLine = "\n",
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
