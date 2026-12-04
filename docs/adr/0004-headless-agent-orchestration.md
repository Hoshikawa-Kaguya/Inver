---
status: accepted
---

# Zero-LLM 核心与托管本机无头 Agent 初始化编排

Inver 核心保持零 LLM API 密钥与推理依赖，专注执行确定性的本地静态体检、token 风险分级评估与上下文骨架校验；当新工程初始化、已有目录规范化重构或冲突需要语义协助时，由 Inver 客户端直接以无头（Headless）JSON 事件流模式托管本机已安装的主流 Agent CLI（Antigravity `agy`、Claude Code `claude`、Codex `codex`），在 TUI 中完成多轮问答与进度接管，直到目标产物通过完整性验收。

## Considered Options

- **工具内置 LLM 客户端并直接调用厂商 API**：需要自行维护多厂商协议、模型参数、上下文窗口裁剪、代码读取工具集与独立 API 计费账单。
- **仅生成脚手架并要求用户手动打开 Agent 粘贴提示词**：跨工具操作割裂，缺乏进度监控、阶段验收与只读代码权限边界约束。

## Consequences

- 完全复用用户既有的 Agent 订阅与本机模型配置，零额外 API 密钥管理负担，核心二进制轻量且不绑定单一模型厂商。
- 初始化与代码冲突诊断期间，客户端可将无头 Agent 限制在“只读代码仓库 + 通过内置 MCP 写入受控上下文”的安全边界内。
- 需为各主流 Agent CLI 维护轻量适配器（`IAgentRunner`）以屏蔽其无头流式协议与会话续接参数差异，并通过 `inver doctor` 检测 CLI 可用性。
