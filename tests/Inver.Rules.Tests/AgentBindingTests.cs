using System.Text;
using System.Text.Json.Nodes;
using Inver.Core.Configuration;
using Inver.Core.Localization;
using Inver.Rules;
using Xunit;

namespace Inver.Rules.Tests;

public sealed class AgentBindingTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _fakeHomeDir;

    public AgentBindingTests()
    {
        _fakeHomeDir = Path.Combine(Path.GetTempPath(), "inver-rules-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fakeHomeDir);
    }

    [Fact]
    public void RuleBlockPatcher_InjectsUpgradesAndEjectsCleanlyWithoutTouchingUserRules()
    {
        const string ORIGINAL = "# 我的全局规则\n\n- 使用简体中文回答。\n";

        (string injected, bool changed1) = RuleBlockPatcher.InjectOrUpgrade(ORIGINAL);
        Assert.True(changed1);
        Assert.Contains("# 我的全局规则", injected, StringComparison.Ordinal);
        Assert.True(RuleBlockPatcher.Inspect(injected).IsUpToDate);

        // 幂等重注入不得重复追加。
        (string reinjected, bool changed2) = RuleBlockPatcher.InjectOrUpgrade(injected);
        Assert.False(changed2);
        Assert.Equal(injected, reinjected);

        // 旧版本规则块原地升级为当前版本。
        string legacyDoc = ORIGINAL + "\n<!-- inver:rules:start version=0 -->\nold body\n<!-- inver:rules:end -->\n";
        (string upgraded, bool changed3) = RuleBlockPatcher.InjectOrUpgrade(legacyDoc);
        Assert.True(changed3);
        Assert.Equal(RuleBlockPatcher.CURRENT_RULE_VERSION, RuleBlockPatcher.Inspect(upgraded).InstalledVersion);
        Assert.DoesNotContain("old body", upgraded, StringComparison.Ordinal);

        // 无痕卸载应完整还原原始用户规则。
        (string ejected, bool removed) = RuleBlockPatcher.Eject(upgraded);
        Assert.True(removed);
        Assert.Equal(ORIGINAL, ejected);
        Assert.False(RuleBlockPatcher.Inspect(ejected).IsInstalled);
    }

    [Fact]
    public void RuleBlockPatcher_SwitchesBetweenEnglishAndChineseInPlace_And_UpgradesLegacyHeader()
    {
        const string USER_RULES = "# Custom Rules\n\n- Keep diffs small.\n";
        LocalizationService loc = new(LocalizationService.EN_US);

        // 注入英文版规则块，并校验核心语义红线（同步门禁、源码核实、入库边界与凭据隔离）。
        (string enDoc, bool changedEn) = RuleBlockPatcher.InjectOrUpgrade(USER_RULES, LocalizationService.EN_US, loc);
        Assert.True(changedEn);
        Assert.Contains($"version={RuleBlockPatcher.CURRENT_RULE_VERSION} lang=en-US", enDoc, StringComparison.Ordinal);
        Assert.Contains("# Inver Project Context Protocol", enDoc, StringComparison.Ordinal);
        Assert.Contains("Sync & Alert Gate", enDoc, StringComparison.Ordinal);
        Assert.Contains("Repo Boundary", enDoc, StringComparison.Ordinal);

        RuleBlockInspection inspectEn = RuleBlockPatcher.Inspect(enDoc, LocalizationService.EN_US, loc);
        Assert.True(inspectEn.IsInstalled);
        Assert.True(inspectEn.IsUpToDate);
        Assert.Equal(LocalizationService.EN_US, inspectEn.InstalledLanguageCode);

        // 检查若期望语言改为中文，应判定为非最新并原地切换为中文块而不重复追加。
        Assert.False(RuleBlockPatcher.Inspect(enDoc, LocalizationService.ZH_CN, loc).IsUpToDate);
        (string zhDoc, bool changedZh) = RuleBlockPatcher.InjectOrUpgrade(enDoc, LocalizationService.ZH_CN, loc);
        Assert.True(changedZh);
        Assert.Contains($"version={RuleBlockPatcher.CURRENT_RULE_VERSION} lang=zh-CN", zhDoc, StringComparison.Ordinal);
        Assert.Contains("# Inver 工程上下文规范", zhDoc, StringComparison.Ordinal);
        Assert.Contains("同步与告警门禁", zhDoc, StringComparison.Ordinal);
        Assert.Contains("入库边界", zhDoc, StringComparison.Ordinal);
        Assert.DoesNotContain("# Inver Project Context Protocol", zhDoc, StringComparison.Ordinal);

        // 历史 version=2 同语言规则块应被识别为非最新并可自动原地升级至当前版本。
        string legacyV2 = USER_RULES + "\n<!-- inver:rules:start version=2 lang=zh-CN -->\nold v2\n<!-- inver:rules:end -->\n";
        RuleBlockInspection inspectV2 = RuleBlockPatcher.Inspect(legacyV2, LocalizationService.ZH_CN, loc);
        Assert.True(inspectV2.IsInstalled);
        Assert.False(inspectV2.IsUpToDate);
        Assert.Equal(2, inspectV2.InstalledVersion);
        (string upgradedFromV2, bool changedV2) = RuleBlockPatcher.InjectOrUpgrade(legacyV2, LocalizationService.ZH_CN, loc);
        Assert.True(changedV2);
        Assert.True(RuleBlockPatcher.Inspect(upgradedFromV2, LocalizationService.ZH_CN, loc).IsUpToDate);

        // 兼容无 lang= 属性的历史标记块并能无痕卸载还原。
        string legacyNoLang = USER_RULES + "\n<!-- inver:rules:start version=1 -->\nlegacy\n<!-- inver:rules:end -->\n";
        Assert.Equal("legacy", RuleBlockPatcher.Inspect(legacyNoLang, localization: loc).InstalledLanguageCode);
        (string upgradedEn, bool changedLegacy) = RuleBlockPatcher.InjectOrUpgrade(legacyNoLang, LocalizationService.EN_US, loc);
        Assert.True(changedLegacy);
        Assert.Contains("lang=en-US", upgradedEn, StringComparison.Ordinal);

        (string restored, bool removed) = RuleBlockPatcher.Eject(upgradedEn);
        Assert.True(removed);
        Assert.Equal(USER_RULES, restored);
    }

    [Fact]
    public void McpConfigPatcher_Json_PreservesExistingKeysAndOtherServers()
    {
        const string EXISTING =
            "{\n" +
            "  \"theme\": \"dark\",\n" +
            "  \"mcpServers\": {\n" +
            "    \"playwright\": {\n" +
            "      \"command\": \"npx\",\n" +
            "      \"args\": [\"@playwright/mcp\"]\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        (string updated, bool changed) = McpConfigPatcher.Register(
            McpConfigFormat.JsonMcpServers,
            EXISTING,
            @"C:\Tools\inver.exe");

        Assert.True(changed);
        Assert.True(McpConfigPatcher.IsRegistered(McpConfigFormat.JsonMcpServers, updated));

        JsonObject root = JsonNode.Parse(updated)!.AsObject(); // SAFE: 刚生成的标准 JSON。
        Assert.Equal("dark", root["theme"]!.GetValue<string>()); // SAFE: 保留既有字段。
        Assert.NotNull(root["mcpServers"]!["playwright"]);
        Assert.Equal(@"C:\Tools\inver.exe", root["mcpServers"]!["inver"]!["command"]!.GetValue<string>());

        // 卸载后仅移除 inver，保留 playwright 与 theme。
        (string ejected, bool removed) = McpConfigPatcher.Unregister(McpConfigFormat.JsonMcpServers, updated);
        Assert.True(removed);
        Assert.False(McpConfigPatcher.IsRegistered(McpConfigFormat.JsonMcpServers, ejected));

        JsonObject afterRoot = JsonNode.Parse(ejected)!.AsObject(); // SAFE: 刚生成的标准 JSON。
        Assert.Equal("dark", afterRoot["theme"]!.GetValue<string>());
        Assert.NotNull(afterRoot["mcpServers"]!["playwright"]);
        Assert.Null(afterRoot["mcpServers"]!["inver"]);
    }

    [Fact]
    public void McpConfigPatcher_Toml_PreservesCodexCommentsAndSectionsExactly()
    {
        const string EXISTING_TOML =
            "# Codex 用户配置\n" +
            "model = \"gpt-5\"\n\n" +
            "[features]\n" +
            "plan_tool = true\n\n" +
            "[windows]\n" +
            "sandbox = \"elevated\"\n";

        (string injected, bool changed) = McpConfigPatcher.Register(
            McpConfigFormat.TomlMcpServers,
            EXISTING_TOML,
            @"C:\Tools\inver.exe");
        Assert.True(changed);
        Assert.True(McpConfigPatcher.IsRegistered(McpConfigFormat.TomlMcpServers, injected));
        Assert.Contains("[mcp_servers.inver]", injected, StringComparison.Ordinal);
        Assert.Contains(@"command = ""C:\\Tools\\inver.exe""", injected, StringComparison.Ordinal);
        Assert.Contains("# Codex 用户配置", injected, StringComparison.Ordinal);

        // 卸载后逐字符还原原 TOML 内容。
        (string ejected, bool removed) = McpConfigPatcher.Unregister(McpConfigFormat.TomlMcpServers, injected);
        Assert.True(removed);
        Assert.Equal(EXISTING_TOML, ejected);
    }

    [Fact]
    public void McpConfigPatcher_Inspect_ExtractsJsonAndTomlCommandsIncludingLiteralAndMissingCases()
    {
        const string JSON_VALID =
            "{\n" +
            "  \"mcpServers\": {\n" +
            "    \"inver\": {\n" +
            "      \"command\": \"C:\\\\Tools\\\\inver.exe\",\n" +
            "      \"args\": [\"mcp\"]\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        McpRegistrationInspection jsonValid = McpConfigPatcher.Inspect(McpConfigFormat.JsonMcpServers, JSON_VALID);
        Assert.True(jsonValid.IsRegistered);
        Assert.Equal(@"C:\Tools\inver.exe", jsonValid.Command);

        const string JSON_NO_CMD = "{\"mcpServers\":{\"inver\":{\"args\":[\"mcp\"]}}}";
        McpRegistrationInspection jsonMissing = McpConfigPatcher.Inspect(McpConfigFormat.JsonMcpServers, JSON_NO_CMD);
        Assert.True(jsonMissing.IsRegistered);
        Assert.Null(jsonMissing.Command);

        const string TOML_ESCAPED =
            "[mcp_servers.inver]\n" +
            "command = \"C:\\\\Users\\\\dev\\\\inver.exe\" # inline comment\n" +
            "args = [\"mcp\"]\n";
        McpRegistrationInspection tomlEscaped = McpConfigPatcher.Inspect(McpConfigFormat.TomlMcpServers, TOML_ESCAPED);
        Assert.True(tomlEscaped.IsRegistered);
        Assert.Equal(@"C:\Users\dev\inver.exe", tomlEscaped.Command);

        const string TOML_LITERAL =
            "[mcp_servers.inver]\n" +
            "command = 'C:\\Users\\dev\\inver.exe'\n" +
            "args = [\"mcp\"]\n";
        McpRegistrationInspection tomlLiteral = McpConfigPatcher.Inspect(McpConfigFormat.TomlMcpServers, TOML_LITERAL);
        Assert.True(tomlLiteral.IsRegistered);
        Assert.Equal(@"C:\Users\dev\inver.exe", tomlLiteral.Command);

        // 子表 [mcp_servers.inver.env] 中的同名键不应被误读为顶层 command。
        const string TOML_SUBTABLE_ONLY =
            "[mcp_servers.inver]\n" +
            "args = [\"mcp\"]\n\n" +
            "[mcp_servers.inver.env]\n" +
            "command = \"should-not-match\"\n";
        McpRegistrationInspection tomlSubtable = McpConfigPatcher.Inspect(McpConfigFormat.TomlMcpServers, TOML_SUBTABLE_ONLY);
        Assert.True(tomlSubtable.IsRegistered);
        Assert.Null(tomlSubtable.Command);
    }

    [Fact]
    public void McpConfigPatcher_IsCommandAvailable_DetectsExistingAndMissingFilePaths()
    {
        string existingBinary = Path.Combine(_fakeHomeDir, "inver-test.exe");
        File.WriteAllText(existingBinary, "stub", Utf8NoBom);
        string missingBinary = Path.Combine(_fakeHomeDir, "deleted-dir", "inver.exe");

        Assert.True(McpConfigPatcher.IsCommandAvailable(existingBinary));
        Assert.False(McpConfigPatcher.IsCommandAvailable(missingBinary));
        Assert.False(McpConfigPatcher.IsCommandAvailable(_fakeHomeDir));
        Assert.False(McpConfigPatcher.IsCommandAvailable(null));
        Assert.False(McpConfigPatcher.IsCommandAvailable("   "));
    }

    [Fact]
    public async Task AgentBindingService_InspectAsync_FlagsBrokenMcpPathAndClearsAfterReinject()
    {
        IReadOnlyList<AgentBindingTarget> targets = AgentBindingTarget.CreateBuiltInTargets(_fakeHomeDir);
        AgentBindingService service = new(targets);

        string brokenPath = Path.Combine(_fakeHomeDir, "missing-scratch", "bin", "inver.exe");
        _ = await service.InjectAsync(brokenPath);

        IReadOnlyList<AgentBindingStatus> brokenStatuses = await service.InspectAsync();
        Assert.Equal(3, brokenStatuses.Count);
        Assert.All(brokenStatuses, status =>
        {
            Assert.True(status.McpRegistered);
            Assert.Equal(brokenPath, status.McpCommand);
            Assert.False(status.McpCommandValid);
            Assert.True(status.HasBrokenMcpCommand);
        });

        string validBinary = Path.Combine(_fakeHomeDir, "bin", "inver.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(validBinary)!); // SAFE: 标准子目录。
        await File.WriteAllTextAsync(validBinary, "stub", Utf8NoBom);

        _ = await service.InjectAsync(validBinary);

        IReadOnlyList<AgentBindingStatus> repairedStatuses = await service.InspectAsync();
        Assert.All(repairedStatuses, status =>
        {
            Assert.True(status.McpRegistered);
            Assert.Equal(validBinary, status.McpCommand);
            Assert.True(status.McpCommandValid);
            Assert.False(status.HasBrokenMcpCommand);
        });
    }

    [Fact]
    public async Task AgentBindingService_FullLifecycleAcrossAllThreeAgents_CreatesBackupsAndRestoresCleanly()
    {
        IReadOnlyList<AgentBindingTarget> targets = AgentBindingTarget.CreateBuiltInTargets(_fakeHomeDir);
        AgentBindingService service = new(targets);

        // 预先在 Claude 与 Codex 写入模拟已有配置，Antigravity 保持文件不存在以测试自动新建。
        AgentBindingTarget claude = targets.Single(t => t.Kind == AgentKind.ClaudeCode);
        Directory.CreateDirectory(Path.GetDirectoryName(claude.RulesFilePath)!); // SAFE: 标准子目录。
        await File.WriteAllTextAsync(claude.RulesFilePath, "# Claude 原有规则\n", Utf8NoBom);
        await File.WriteAllTextAsync(claude.McpConfigFilePath!, "{\"mcpServers\":{\"other\":{\"command\":\"foo\"}}}\n", Utf8NoBom);

        AgentBindingTarget codex = targets.Single(t => t.Kind == AgentKind.Codex);
        Directory.CreateDirectory(Path.GetDirectoryName(codex.McpConfigFilePath!)!); // SAFE: 标准子目录。
        await File.WriteAllTextAsync(codex.McpConfigFilePath!, "model = \"o3\"\n", Utf8NoBom);

        IReadOnlyList<AgentBindingActionResult> injectResults = await service.InjectAsync("inver");
        Assert.Equal(3, injectResults.Count);
        Assert.All(injectResults, r =>
        {
            Assert.True(r.RulesChanged);
            Assert.True(r.McpChanged);
        });

        // 确认已有配置文件写前生成了 .inver.bak 备份。
        Assert.True(File.Exists(claude.RulesFilePath + ".inver.bak"));
        Assert.True(File.Exists(claude.McpConfigFilePath + ".inver.bak"));
        Assert.True(File.Exists(codex.McpConfigFilePath + ".inver.bak"));

        IReadOnlyList<AgentBindingStatus> afterInject = await service.InspectAsync();
        Assert.All(afterInject, s =>
        {
            Assert.True(s.RulesInstalled);
            Assert.True(s.RulesUpToDate);
            Assert.True(s.McpRegistered);
        });

        // 再次注入应全部幂等无变更。
        IReadOnlyList<AgentBindingActionResult> secondInject = await service.InjectAsync("inver");
        Assert.All(secondInject, r =>
        {
            Assert.False(r.RulesChanged);
            Assert.False(r.McpChanged);
        });

        // 全部无痕卸载。
        IReadOnlyList<AgentBindingActionResult> ejectResults = await service.EjectAsync();
        Assert.All(ejectResults, r =>
        {
            Assert.True(r.RulesChanged);
            Assert.True(r.McpChanged);
        });

        Assert.Equal("# Claude 原有规则\n", await File.ReadAllTextAsync(claude.RulesFilePath, Utf8NoBom));
        Assert.Equal("model = \"o3\"\n", await File.ReadAllTextAsync(codex.McpConfigFilePath!, Utf8NoBom));
    }

    public void Dispose()
    {
        if (Directory.Exists(_fakeHomeDir))
        {
            Directory.Delete(_fakeHomeDir, recursive: true);
        }
    }
}
