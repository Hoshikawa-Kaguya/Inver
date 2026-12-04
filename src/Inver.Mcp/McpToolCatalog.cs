using System.Text.Json.Nodes;
using Inver.Core.Localization;

namespace Inver.Mcp;

/// <summary>
/// 声明式维护 Inver MCP Server 暴露的全部 13 个工具元数据与 JSON Schema，文案统一由 <see cref="ILocalizationService"/> 提供。
/// </summary>
public static class McpToolCatalog
{
    /// <summary>
    /// 按指定语言服务与语言代码构建用于响应 MCP <c>tools/list</c> 的完整工具定义数组。
    /// </summary>
    /// <param name="localization">可选语言服务；未提供时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <param name="languageCode">可选语言代码；未提供时使用语言服务当前激活语言。</param>
    /// <returns>工具定义 JSON 数组。</returns>
    public static JsonArray BuildToolsArray(
        ILocalizationService? localization = null,
        string? languageCode = null)
    {
        ILocalizationService loc = localization ?? LocalizationService.Default;
        string lang = string.IsNullOrWhiteSpace(languageCode)
            ? loc.CurrentLanguage
            : loc.NormalizeSupportedLanguage(languageCode);

        string projectPathDesc = loc.GetString("mcp.param.project_path", lang);

        return
        [
            BuildTool(
                "inver_bootstrap",
                loc.GetString("mcp.tool.inver_bootstrap.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                    },
                    "projectPath")),

            BuildTool(
                "inver_list",
                loc.GetString("mcp.tool.inver_list.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["category"] = StringProp(loc.GetString("mcp.tool.inver_list.param.category", lang)),
                    },
                    "projectPath")),

            BuildTool(
                "inver_read",
                loc.GetString("mcp.tool.inver_read.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["relativePath"] = StringProp(loc.GetString("mcp.tool.inver_read.param.relative_path", lang)),
                        ["startLine"] = IntProp(loc.GetString("mcp.tool.inver_read.param.start_line", lang)),
                        ["endLine"] = IntProp(loc.GetString("mcp.tool.inver_read.param.end_line", lang)),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_write",
                loc.GetString("mcp.tool.inver_write.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["relativePath"] = StringProp(loc.GetString("mcp.tool.inver_write.param.relative_path", lang)),
                        ["content"] = StringProp(loc.GetString("mcp.tool.inver_write.param.content", lang)),
                    },
                    "projectPath",
                    "relativePath",
                    "content")),

            BuildTool(
                "inver_search",
                loc.GetString("mcp.tool.inver_search.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["query"] = StringProp(loc.GetString("mcp.tool.inver_search.param.query", lang)),
                        ["maxResults"] = IntProp(loc.GetString("mcp.tool.inver_search.param.max_results", lang)),
                    },
                    "projectPath",
                    "query")),

            BuildTool(
                "inver_archive",
                loc.GetString("mcp.tool.inver_archive.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["sourceRelativePath"] = StringProp(loc.GetString("mcp.tool.inver_archive.param.source_relative_path", lang)),
                    },
                    "projectPath",
                    "sourceRelativePath")),

            BuildTool(
                "inver_phase_update",
                loc.GetString("mcp.tool.inver_phase_update.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["phaseId"] = StringProp(loc.GetString("mcp.tool.inver_phase_update.param.phase_id", lang)),
                        ["title"] = StringProp(loc.GetString("mcp.tool.inver_phase_update.param.title", lang)),
                    },
                    "projectPath",
                    "phaseId",
                    "title")),

            BuildTool(
                "inver_phase_close",
                loc.GetString("mcp.tool.inver_phase_close.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["phaseId"] = StringProp(loc.GetString("mcp.tool.inver_phase_close.param.phase_id", lang)),
                    },
                    "projectPath",
                    "phaseId")),

            BuildTool(
                "inver_evidence_register",
                loc.GetString("mcp.tool.inver_evidence_register.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["relativePath"] = StringProp(loc.GetString("mcp.tool.inver_evidence_register.param.relative_path", lang)),
                        ["phaseId"] = StringProp(loc.GetString("mcp.tool.inver_evidence_register.param.phase_id", lang)),
                        ["purpose"] = StringProp(loc.GetString("mcp.tool.inver_evidence_register.param.purpose", lang)),
                        ["content"] = StringProp(loc.GetString("mcp.tool.inver_evidence_register.param.content", lang)),
                        ["sourceFilePath"] = StringProp(loc.GetString("mcp.tool.inver_evidence_register.param.source_file_path", lang)),
                    },
                    "projectPath",
                    "relativePath",
                    "phaseId",
                    "purpose")),

            BuildTool(
                "inver_evidence_demote",
                loc.GetString("mcp.tool.inver_evidence_demote.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["relativePath"] = StringProp(loc.GetString("mcp.tool.inver_evidence_demote.param.relative_path", lang)),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_evidence_clean",
                loc.GetString("mcp.tool.inver_evidence_clean.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["relativePath"] = StringProp(loc.GetString("mcp.tool.inver_evidence_clean.param.relative_path", lang)),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_secret_list",
                loc.GetString("mcp.tool.inver_secret_list.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                    },
                    "projectPath")),

            BuildTool(
                "inver_sync_status",
                loc.GetString("mcp.tool.inver_sync_status.desc", lang),
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(projectPathDesc),
                        ["fetchRemotes"] = BoolProp(loc.GetString("mcp.tool.inver_sync_status.param.fetch_remotes", lang)),
                    },
                    "projectPath")),
        ];
    }

    private static JsonObject BuildTool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
    };

    private static JsonObject BuildSchema(Dictionary<string, JsonObject> properties, params string[] required)
    {
        JsonObject propsObj = new();
        foreach (KeyValuePair<string, JsonObject> pair in properties)
        {
            propsObj[pair.Key] = pair.Value;
        }

        JsonArray requiredArray = new();
        foreach (string req in required)
        {
            requiredArray.Add(req);
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = propsObj,
            ["required"] = requiredArray,
        };
    }

    private static JsonObject StringProp(string description) => new()
    {
        ["type"] = "string",
        ["description"] = description,
    };

    private static JsonObject IntProp(string description) => new()
    {
        ["type"] = "integer",
        ["description"] = description,
    };

    private static JsonObject BoolProp(string description) => new()
    {
        ["type"] = "boolean",
        ["description"] = description,
    };
}
