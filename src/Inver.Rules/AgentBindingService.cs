using Inver.Core.Configuration;
using Inver.Core.Localization;

namespace Inver.Rules;

/// <summary>
/// 统一管理多 AI Agent 全局规则标记块与 MCP 服务器配置的检测、幂等注入、升级、备份与无痕卸载。
/// </summary>
public sealed class AgentBindingService
{
    private const string BACKUP_SUFFIX = ".inver.bak";

    private readonly IReadOnlyList<AgentBindingTarget> _targets;
    private readonly ILocalizationService _localization;
    private readonly Func<string?, bool> _commandAvailabilityChecker;

    /// <summary>
    /// 使用内置目标或自定义目标列表初始化规则挂载服务。
    /// </summary>
    /// <param name="targets">可选目标列表；为 <c>null</c> 时自动加载当前用户主目录下的三款内置 Agent 目标。</param>
    /// <param name="localization">可选语言服务；为 <c>null</c> 时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <param name="commandAvailabilityChecker">可选的 MCP 命令可用性校验器；为 <c>null</c> 时使用 <see cref="McpConfigPatcher.IsCommandAvailable"/>。</param>
    public AgentBindingService(
        IReadOnlyList<AgentBindingTarget>? targets = null,
        ILocalizationService? localization = null,
        Func<string?, bool>? commandAvailabilityChecker = null)
    {
        _targets = targets ?? AgentBindingTarget.CreateBuiltInTargets();
        _localization = localization ?? LocalizationService.Default;
        _commandAvailabilityChecker = commandAvailabilityChecker ?? McpConfigPatcher.IsCommandAvailable;
    }

    /// <summary>
    /// 查询全部或指定 Agent 的规则块与 MCP 挂载状态。
    /// </summary>
    /// <param name="filter">可选的单个 Agent 过滤条件。</param>
    /// <param name="expectedLanguageCode">可选的期望规则语言代码，用于判断是否需要跨语言更新。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>状态报告列表。</returns>
    public async Task<IReadOnlyList<AgentBindingStatus>> InspectAsync(
        AgentKind? filter = null,
        string? expectedLanguageCode = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentBindingTarget> selected = SelectTargets(filter);
        List<AgentBindingStatus> statuses = new(selected.Count);

        foreach (AgentBindingTarget target in selected)
        {
            string? rulesContent = File.Exists(target.RulesFilePath)
                ? await File.ReadAllTextAsync(target.RulesFilePath, InverFileStore.Utf8NoBom, cancellationToken)
                : null;
            RuleBlockInspection ruleInspection = RuleBlockPatcher.Inspect(rulesContent, expectedLanguageCode, _localization);

            bool mcpExists = !string.IsNullOrWhiteSpace(target.McpConfigFilePath) && File.Exists(target.McpConfigFilePath);
            string? mcpContent = mcpExists
                ? await File.ReadAllTextAsync(target.McpConfigFilePath!, InverFileStore.Utf8NoBom, cancellationToken) // SAFE: mcpExists 为 true 时路径非空。
                : null;
            McpRegistrationInspection mcpInspection = McpConfigPatcher.Inspect(target.McpFormat, mcpContent);
            bool mcpCommandValid = mcpInspection.IsRegistered
                && !string.IsNullOrWhiteSpace(mcpInspection.Command)
                && _commandAvailabilityChecker(mcpInspection.Command);

            statuses.Add(new AgentBindingStatus
            {
                Target = target,
                RulesFileExists = rulesContent is not null,
                RulesInstalled = ruleInspection.IsInstalled,
                RulesVersion = ruleInspection.InstalledVersion,
                RulesLanguageCode = ruleInspection.InstalledLanguageCode,
                RulesUpToDate = ruleInspection.IsUpToDate,
                McpConfigFileExists = mcpExists,
                McpRegistered = mcpInspection.IsRegistered,
                McpCommand = mcpInspection.Command,
                McpCommandValid = mcpCommandValid,
            });
        }

        return statuses;
    }

    /// <summary>
    /// 为全部或指定 Agent 执行幂等规则挂载（注入/升级/切换指定语言规则标记块 + 注册 <c>inver</c> stdio MCP）。
    /// </summary>
    /// <param name="inverCommand">Inver 可执行文件绝对路径或命令名。</param>
    /// <param name="filter">可选的单个 Agent 过滤条件。</param>
    /// <param name="languageCode">规则提示词语言代码（未提供时跟随语言服务当前语言）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>逐目标操作结果列表。</returns>
    public async Task<IReadOnlyList<AgentBindingActionResult>> InjectAsync(
        string inverCommand,
        AgentKind? filter = null,
        string? languageCode = null,
        CancellationToken cancellationToken = default)
    {
        string targetLanguage = string.IsNullOrWhiteSpace(languageCode)
            ? _localization.CurrentLanguage
            : _localization.NormalizeSupportedLanguage(languageCode);
        IReadOnlyList<AgentBindingTarget> selected = SelectTargets(filter);
        List<AgentBindingActionResult> results = new(selected.Count);

        foreach (AgentBindingTarget target in selected)
        {
            string existingRules = File.Exists(target.RulesFilePath)
                ? await File.ReadAllTextAsync(target.RulesFilePath, InverFileStore.Utf8NoBom, cancellationToken)
                : string.Empty;

            (string updatedRules, bool rulesChanged) = RuleBlockPatcher.InjectOrUpgrade(
                existingRules,
                targetLanguage,
                _localization);
            if (rulesChanged)
            {
                await WriteWithBackupAsync(target.RulesFilePath, updatedRules, cancellationToken);
            }

            bool mcpChanged = false;
            if (!string.IsNullOrWhiteSpace(target.McpConfigFilePath))
            {
                string existingMcp = File.Exists(target.McpConfigFilePath)
                    ? await File.ReadAllTextAsync(target.McpConfigFilePath, InverFileStore.Utf8NoBom, cancellationToken)
                    : string.Empty;

                (string updatedMcp, bool changed) = McpConfigPatcher.Register(
                    target.McpFormat,
                    existingMcp,
                    inverCommand);
                mcpChanged = changed;
                if (mcpChanged)
                {
                    await WriteWithBackupAsync(target.McpConfigFilePath, updatedMcp, cancellationToken);
                }
            }

            results.Add(new AgentBindingActionResult
            {
                Target = target,
                RulesChanged = rulesChanged,
                McpChanged = mcpChanged,
            });
        }

        return results;
    }

    /// <summary>
    /// 无痕卸载全部或指定 Agent 的 Inver 规则标记块与 MCP 配置条目，不触碰用户原有配置。
    /// </summary>
    /// <param name="filter">可选的单个 Agent 过滤条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>逐目标卸载结果列表。</returns>
    public async Task<IReadOnlyList<AgentBindingActionResult>> EjectAsync(
        AgentKind? filter = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentBindingTarget> selected = SelectTargets(filter);
        List<AgentBindingActionResult> results = new(selected.Count);

        foreach (AgentBindingTarget target in selected)
        {
            bool rulesRemoved = false;
            if (File.Exists(target.RulesFilePath))
            {
                string existingRules = await File.ReadAllTextAsync(target.RulesFilePath, InverFileStore.Utf8NoBom, cancellationToken);
                (string updatedRules, bool removed) = RuleBlockPatcher.Eject(existingRules);
                rulesRemoved = removed;
                if (rulesRemoved)
                {
                    await WriteWithBackupAsync(target.RulesFilePath, updatedRules, cancellationToken);
                }
            }

            bool mcpRemoved = false;
            if (!string.IsNullOrWhiteSpace(target.McpConfigFilePath) && File.Exists(target.McpConfigFilePath))
            {
                string existingMcp = await File.ReadAllTextAsync(target.McpConfigFilePath, InverFileStore.Utf8NoBom, cancellationToken);
                (string updatedMcp, bool removed) = McpConfigPatcher.Unregister(target.McpFormat, existingMcp);
                mcpRemoved = removed;
                if (mcpRemoved)
                {
                    await WriteWithBackupAsync(target.McpConfigFilePath, updatedMcp, cancellationToken);
                }
            }

            results.Add(new AgentBindingActionResult
            {
                Target = target,
                RulesChanged = rulesRemoved,
                McpChanged = mcpRemoved,
            });
        }

        return results;
    }

    private IReadOnlyList<AgentBindingTarget> SelectTargets(AgentKind? filter) =>
        filter is null
            ? _targets
            : [.. _targets.Where(target => target.Kind == filter)];

    private static Task WriteWithBackupAsync(
        string filePath,
        string content,
        CancellationToken cancellationToken)
    {
        if (File.Exists(filePath))
        {
            File.Copy(filePath, filePath + BACKUP_SUFFIX, overwrite: true);
        }

        return InverFileStore.WriteTextAtomicAsync(filePath, content, cancellationToken);
    }
}

/// <summary>
/// 单个 Agent 目标当前的规则挂载状态快照。
/// </summary>
public sealed class AgentBindingStatus
{
    /// <summary>
    /// 目标定义。
    /// </summary>
    public AgentBindingTarget Target { get; set; } = new();

    /// <summary>
    /// 全局规则文件是否存在。
    /// </summary>
    public bool RulesFileExists { get; set; }

    /// <summary>
    /// 是否已注入 Inver 规则标记块。
    /// </summary>
    public bool RulesInstalled { get; set; }

    /// <summary>
    /// 已注入规则块版本号。
    /// </summary>
    public int RulesVersion { get; set; }

    /// <summary>
    /// 已注入规则块语言标签（如 <c>zh-CN</c>、<c>en-US</c> 或 <c>legacy</c>）。
    /// </summary>
    public string? RulesLanguageCode { get; set; }

    /// <summary>
    /// 规则块是否为最新版本。
    /// </summary>
    public bool RulesUpToDate { get; set; }

    /// <summary>
    /// MCP 配置文件是否存在。
    /// </summary>
    public bool McpConfigFileExists { get; set; }

    /// <summary>
    /// 是否已注册 <c>inver</c> MCP 服务器条目。
    /// </summary>
    public bool McpRegistered { get; set; }

    /// <summary>
    /// 已注册的 <c>inver</c> MCP <c>command</c> 配置值；未注册或缺少有效字段时为 <c>null</c>。
    /// </summary>
    public string? McpCommand { get; set; }

    /// <summary>
    /// 当已注册 <c>inver</c> MCP 时，其 <c>command</c> 指向的可执行路径或命令在本机是否有效可用。
    /// </summary>
    public bool McpCommandValid { get; set; }

    /// <summary>
    /// 是否处于「已注册 MCP 但可执行路径/命令已失效」的异常状态。
    /// </summary>
    public bool HasBrokenMcpCommand => McpRegistered && !McpCommandValid;
}

/// <summary>
/// 单次规则挂载或卸载操作的变更结果。
/// </summary>
public sealed class AgentBindingActionResult
{
    /// <summary>
    /// 操作目标。
    /// </summary>
    public AgentBindingTarget Target { get; set; } = new();

    /// <summary>
    /// 规则文件是否发生实际写入变更。
    /// </summary>
    public bool RulesChanged { get; set; }

    /// <summary>
    /// MCP 配置文件是否发生实际写入变更。
    /// </summary>
    public bool McpChanged { get; set; }
}
