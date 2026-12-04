using System.Text.Json.Nodes;
using Inver.Core.Localization;

namespace Inver.Mcp;

/// <summary>
/// 声明式维护 Inver MCP Server 暴露的全部 13 个工具元数据与中英文输入 JSON Schema。
/// </summary>
public static class McpToolCatalog
{
    /// <summary>
    /// 按指定语言（默认跟随当前全局本地化语言）构建用于响应 MCP <c>tools/list</c> 的完整工具定义数组。
    /// </summary>
    /// <param name="language">可选目标语言。</param>
    /// <returns>工具定义 JSON 数组。</returns>
    public static JsonArray BuildToolsArray(ResolvedLanguage? language = null)
    {
        bool isEn = (language ?? InverLocalizer.Current.Language) == ResolvedLanguage.EnUs;

        return
        [
            BuildTool(
                "inver_bootstrap",
                isEn
                    ? "Low-token session bootstrap: returns Repo Anchor alignment, unresolved Sync Alerts, STATE.md, active phases, file title index, and secret names."
                    : "低 Token 启动复原：一次性获取受管工程的锚点对齐状态、未决 Sync Alert、STATE.md 全文、活跃阶段、目录文件标题索引与加密凭据名称列表。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Path to the code repository (root or subdir) or Managed Project ID." : "当前代码工程根目录或子目录路径（或受管工程 ID）。"),
                    },
                    "projectPath")),

            BuildTool(
                "inver_list",
                isEn
                    ? "List managed files inside Context Space by category (plans / notes / archive / evidence)."
                    : "按分类（plans / notes / archive / evidence）列出工程上下文中的受管文件索引。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["category"] = StringProp(isEn ? "Optional category filter: plans, notes, archive, or evidence." : "可选分类过滤：plans、notes、archive 或 evidence。"),
                    },
                    "projectPath")),

            BuildTool(
                "inver_read",
                isEn
                    ? "Read a Context Space document by relative path (supports line ranges). Reading secrets directories is forbidden."
                    : "按相对路径读取工程上下文中的指定文档（支持行范围分片），禁止读取加密凭据与明文隔离区。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp(isEn ? "Relative path inside Context Space (e.g. STATE.md or plans/p1.md)." : "相对工程上下文根目录的路径（如 STATE.md 或 plans/p1.md）。"),
                        ["startLine"] = IntProp(isEn ? "Optional 1-based start line." : "可选起始行号（1-based）。"),
                        ["endLine"] = IntProp(isEn ? "Optional 1-based inclusive end line." : "可选结束行号（1-based，含）。"),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_write",
                isEn
                    ? "Create or update STATE.md, plans/*, or notes/* with server-side secret leak blocking and STATE.md length warnings."
                    : "创建或更新 STATE.md、plans/* 或 notes/* 文档；服务端强制执行明文凭据防泄漏拦截与 STATE.md 行数提醒。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp(isEn ? "Target relative path (STATE.md, plans/*, or notes/* only)." : "目标相对路径（仅限 STATE.md、plans/*、notes/*）。"),
                        ["content"] = StringProp(isEn ? "Full UTF-8 document text." : "完整 UTF-8 文档内容。"),
                    },
                    "projectPath",
                    "relativePath",
                    "content")),

            BuildTool(
                "inver_search",
                isEn
                    ? "Full-text keyword search across Durable Context (STATE.md / plans / notes / archive)."
                    : "在当前工程的持久上下文（STATE.md / plans / notes / archive）内按关键词全文检索。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["query"] = StringProp(isEn ? "Case-insensitive search keyword." : "检索关键词（忽略大小写）。"),
                        ["maxResults"] = IntProp(isEn ? "Optional maximum matches (default 30, max 100)." : "可选最大返回条数（默认 30，上限 100）。"),
                    },
                    "projectPath",
                    "query")),

            BuildTool(
                "inver_archive",
                isEn
                    ? "Move completed plans/* or notes/* documents into archive/."
                    : "将已完结的 plans/* 或 notes/* 文档归档至 archive/ 目录。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["sourceRelativePath"] = StringProp(isEn ? "Relative path under plans/ or notes/ to archive." : "待归档源相对路径（位于 plans/ 或 notes/ 下）。"),
                    },
                    "projectPath",
                    "sourceRelativePath")),

            BuildTool(
                "inver_phase_update",
                isEn
                    ? "Create or activate a development phase in manifest.json; use inver_phase_close to finish a phase."
                    : "新增或激活工程的开发阶段（manifest.json）；关闭阶段请使用 inver_phase_close。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["phaseId"] = StringProp(isEn ? "Unique phase identifier (e.g. phase-3)." : "阶段唯一标识（如 phase-3）。"),
                        ["title"] = StringProp(isEn ? "Human-readable phase title." : "阶段展示名称。"),
                    },
                    "projectPath",
                    "phaseId",
                    "title")),

            BuildTool(
                "inver_phase_close",
                isEn
                    ? "Close a phase; refuses closing if any Active Evidence remains bound to that phase until demoted or cleaned."
                    : "关闭指定开发阶段；若该阶段下仍有未降级或未清理的活跃证据，服务端将拒绝关闭并返回待处置清单。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["phaseId"] = StringProp(isEn ? "Phase ID to close." : "要关闭的阶段 ID。"),
                    },
                    "projectPath",
                    "phaseId")),

            BuildTool(
                "inver_evidence_register",
                isEn
                    ? "Write or register cross-device Active Evidence under evidence/ bound to an Active phase, enforcing size and secret-leak guards."
                    : "写入或登记跨机活跃证据至 evidence/，强制绑定活跃阶段 ID 与用途，并校验体积上限与防泄漏。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp(isEn ? "Target filename or relative path inside evidence/." : "相对 evidence/ 的目标文件名或路径。"),
                        ["phaseId"] = StringProp(isEn ? "Active phase ID this artifact belongs to." : "所属活跃阶段 ID（必须为已存在的 Active 阶段）。"),
                        ["purpose"] = StringProp(isEn ? "Brief purpose of this verification artifact." : "该验证证据的简明用途说明。"),
                        ["content"] = StringProp(isEn ? "Text content (provide either content or sourceFilePath)." : "文本型验证证据内容（与 sourceFilePath 二选一）。"),
                        ["sourceFilePath"] = StringProp(isEn ? "Existing local file path (provide either content or sourceFilePath)." : "已有本机验证产物文件路径（如脚本或截图，与 content 二选一）。"),
                    },
                    "projectPath",
                    "relativePath",
                    "phaseId",
                    "purpose")),

            BuildTool(
                "inver_evidence_demote",
                isEn
                    ? "Demote Active Evidence into local-only scratch/ (removed from cross-device sync while preserved locally)."
                    : "将指定活跃证据降级移入本机 scratch/（退出跨设备同步，但文件保留在本机）。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp(isEn ? "Relative path of the Active Evidence file to demote." : "待降级的活跃证据相对路径。"),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_evidence_clean",
                isEn
                    ? "Delete an obsolete Active Evidence file and remove its manifest entry."
                    : "删除不再需要的活跃证据文件并移除台账项。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["relativePath"] = StringProp(isEn ? "Relative path of the Active Evidence file to delete." : "待删除的活跃证据相对路径。"),
                    },
                    "projectPath",
                    "relativePath")),

            BuildTool(
                "inver_secret_list",
                isEn
                    ? "List Sealed Secret metadata and local isolated plaintext file paths only; never returns secret contents."
                    : "仅列出本工程已登记加密凭据的索引与本机解密隔离路径，绝不返回明文内容。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                    },
                    "projectPath")),

            BuildTool(
                "inver_sync_status",
                isEn
                    ? "Read-only query of four-way sync health, Repo Anchor alignment, stale evidence count, and unresolved Sync Alerts."
                    : "只读查询当前工程的四方同步健康状态、锚点偏差、过期活跃证据数与未决同步告警。",
                BuildSchema(
                    new Dictionary<string, JsonObject>
                    {
                        ["projectPath"] = StringProp(isEn ? "Code repository path or Managed Project ID." : "当前代码工程路径或受管工程 ID。"),
                        ["fetchRemotes"] = BoolProp(isEn ? "Optional: run read-only fetch before inspection (default false)." : "可选：是否在探测前先执行只读 fetch（默认 false）。"),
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
