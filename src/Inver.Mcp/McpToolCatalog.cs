using System.Text.Json.Nodes;

namespace Inver.Mcp;

/// <summary>
/// 声明式维护 Inver MCP Server 暴露的全部 13 个工具元数据与输入 JSON Schema。
/// </summary>
public static class McpToolCatalog
{
    /// <summary>
    /// 构建用于响应 MCP <c>tools/list</c> 请求的完整工具定义数组。
    /// </summary>
    /// <returns>工具定义 JSON 数组。</returns>
    public static JsonArray BuildToolsArray()
    {
        return
        [
            BuildTool(
                "inver_bootstrap",
                "低 Token 启动复原：一次性获取受管工程的锚点对齐状态、未决 Sync Alert、STATE.md 全文、活跃阶段、目录文件标题索引与加密凭据名称列表。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程根目录或子目录路径（或受管工程 ID）。"),
                    },
                    "projectPath")),

            BuildTool(
                "inver_list",
                "按分类（plans / notes / archive / evidence）列出工程上下文中的受管文件索引。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["category"] = StringProp("可选分类过滤：plans、notes、archive 或 evidence。"),
                    },
                    "projectPath")),

            BuildTool(
                "inver_read",
                "按相对路径读取工程上下文中的指定文档（支持行范围分片），禁止读取加密凭据与明文隔离区。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp("相对工程上下文根目录的路径（如 STATE.md 或 plans/p1.md）。"),
                        ["startLine"] = IntProp("可选起始行号（1-based）。"),
                        ["endLine"] = IntProp("可选结束行号（1-based，含）。"),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_write",
                "创建或更新 STATE.md、plans/* 或 notes/* 文档；服务端强制执行明文凭据防泄漏拦截与 STATE.md 行数提醒。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp("目标相对路径（仅限 STATE.md、plans/*、notes/*）。"),
                        ["content"] = StringProp("完整 UTF-8 文档内容。"),
                    },
                    "projectPath",
                    "relativePath",
                    "content")),

            BuildTool(
                "inver_search",
                "在当前工程的持久上下文（STATE.md / plans / notes / archive）内按关键词全文检索。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["query"] = StringProp("检索关键词（忽略大小写）。"),
                        ["maxResults"] = IntProp("可选最大返回条数（默认 30，上限 100）。"),
                    },
                    "projectPath",
                    "query")),

            BuildTool(
                "inver_archive",
                "将已完结的 plans/* 或 notes/* 文档归档至 archive/ 目录。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["sourceRelativePath"] = StringProp("待归档源相对路径（位于 plans/ 或 notes/ 下）。"),
                    },
                    "projectPath",
                    "sourceRelativePath")),

            BuildTool(
                "inver_phase_update",
                "新增或激活工程的开发阶段（manifest.json）；关闭阶段请使用 inver_phase_close。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["phaseId"] = StringProp("阶段唯一标识（如 phase-3）。"),
                        ["title"] = StringProp("阶段展示名称。"),
                    },
                    "projectPath",
                    "phaseId",
                    "title")),

            BuildTool(
                "inver_phase_close",
                "关闭指定开发阶段；若该阶段下仍有未降级或未清理的活跃证据，服务端将拒绝关闭并返回待处置清单。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["phaseId"] = StringProp("要关闭的阶段 ID。"),
                    },
                    "projectPath",
                    "phaseId")),

            BuildTool(
                "inver_evidence_register",
                "写入或登记跨机活跃证据至 evidence/，强制绑定活跃阶段 ID 与用途，并校验体积上限与防泄漏。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp("相对 evidence/ 的目标文件名或路径。"),
                        ["phaseId"] = StringProp("所属活跃阶段 ID（必须为已存在的 Active 阶段）。"),
                        ["purpose"] = StringProp("该验证证据的简明用途说明。"),
                        ["content"] = StringProp("文本型验证证据内容（与 sourceFilePath 二选一）。"),
                        ["sourceFilePath"] = StringProp("已有本机验证产物文件路径（如脚本或截图，与 content 二选一）。"),
                    },
                    "projectPath",
                    "relativePath",
                    "phaseId",
                    "purpose")),

            BuildTool(
                "inver_evidence_demote",
                "将指定活跃证据降级移入本机 scratch/（退出跨设备同步，但文件保留在本机）。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp("待降级的活跃证据相对路径。"),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_evidence_clean",
                "删除不再需要的活跃证据文件并移除台账项。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp("待删除的活跃证据相对路径。"),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_secret_list",
                "仅列出本工程已登记加密凭据的索引与本机解密隔离路径，绝不返回明文内容。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                    },
                    "projectPath")),

            BuildTool(
                "inver_sync_status",
                "只读查询当前工程的四方同步健康状态、锚点偏差、过期活跃证据数与未决同步告警。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp("当前代码工程路径或受管工程 ID。"),
                        ["fetchRemotes"] = BoolProp("可选：是否在探测前先执行只读 fetch（默认 false）。"),
                    },
                    "projectPath")),
        ];
    }

    private static JsonObject BuildTool(string name, string description, JsonObject inputSchema)
    {
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema,
        };
    }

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
