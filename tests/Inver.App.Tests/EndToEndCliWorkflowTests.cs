using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Inver.Agents;
using Inver.App.Cli;
using Inver.Core;
using Inver.Core.Configuration;
using Inver.Core.Localization;
using Inver.Core.Update;
using Inver.Git;
using Inver.Mcp;
using Inver.Rules;
using Inver.Security;
using Xunit;

namespace Inver.App.Tests;

public sealed class EndToEndCliWorkflowTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _sandboxDir;
    private readonly GitCommandRunner _git = new();

    public EndToEndCliWorkflowTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-e2e-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public async Task FullCliLifecycle_SyncedModeAndOfflineResilience_EndToEnd()
    {
        string devRoot = Path.Combine(_sandboxDir, "dev");
        string repoPath = Path.Combine(devRoot, "Projects", "AppDemo");
        string remoteRepoBare = Path.Combine(_sandboxDir, "remote-repo.git");
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault.git");
        string vaultPath = Path.Combine(_sandboxDir, "vault");
        string configPath = Path.Combine(_sandboxDir, "config.json");
        string importSource = Path.Combine(_sandboxDir, "legacy-notes");

        await InitBareRepoAsync(remoteRepoBare);
        await InitBareRepoAsync(remoteVaultBare);
        await CreatePushedRepoAsync(repoPath, remoteRepoBare);

        Directory.CreateDirectory(importSource);
        await File.WriteAllTextAsync(Path.Combine(importSource, "PROGRESS.md"), "# Imported Progress\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(importSource, "design.md"), "# Design\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(importSource, ".env"), "SECRET=skip_me\n", Utf8NoBom);

        string? prevConfigEnv = Environment.GetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR);
        Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configPath);

        try
        {
            LocalizationService loc = new(LocalizationService.EN_US);
            CliDispatcher cli = new(loc);

            // 1. 初始化配置并连接基准远端。
            Assert.Equal(0, await cli.ExecuteAsync(
            [
                "--lang", "en-US", "setup",
                "--dev-root", devRoot,
                "--vault-path", vaultPath,
                "--remote", remoteVaultBare,
                "--device-name", "E2E-Host",
                "--lang", "en-US",
            ]));

            // 2. 扫描、纳管、建空白骨架、零 Token 静态体检、安全快速导入。
            Assert.Equal(0, await cli.ExecuteAsync(["scan"]));
            Assert.Equal(0, await cli.ExecuteAsync(["project", "add", "Projects/AppDemo"]));
            Assert.Equal(0, await cli.ExecuteAsync(["project", "blank", "Projects/AppDemo"]));
            Assert.Equal(0, await cli.ExecuteAsync(["init", "Projects/AppDemo", "--inspect-only"]));
            Assert.Equal(0, await cli.ExecuteAsync(["import", "Projects/AppDemo", "--from", importSource, "--fast", "--yes"]));

            // 3. 推送上下文并检查英文 --json 状态。
            Assert.Equal(0, await cli.ExecuteAsync(["push", "Projects/AppDemo"]));
            (int statusCode, string statusOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "en-US", "status", "Projects/AppDemo", "--json"]));
            Assert.Equal(0, statusCode);
            JsonArray statusArr = JsonNode.Parse(statusOut)!.AsArray();
            Assert.Equal("aligned", statusArr[0]!["health"]!.GetValue<string>());
            Assert.Contains("aligned", statusArr[0]!["summary"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

            // 3.5 验证独立 `inver config`、`inver secret status` 与 `inver leak list` CLI 命令。
            Assert.Equal(0, await cli.ExecuteAsync(["config", "set", "sync.assistedRepoPush", "auto"]));
            (int cfgCode, string cfgOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["config", "get", "sync.assistedRepoPush"]));
            Assert.Equal(0, cfgCode);
            Assert.Equal("auto", cfgOut.Trim());
            Assert.Equal(0, await cli.ExecuteAsync(["config", "reset", "sync.assistedRepoPush"]));
            Assert.Equal(0, await cli.ExecuteAsync(["secret", "status", "Projects/AppDemo"]));
            Assert.Equal(0, await cli.ExecuteAsync(["leak", "list", "Projects/AppDemo"]));

            // 4. 模拟断网（移除远端裸仓目录）：所有本地只读命令必须离线正常运行不崩溃！
            ForceDeleteDirectory(remoteVaultBare);
            Assert.Equal(0, await cli.ExecuteAsync(["status", "Projects/AppDemo"]));
            Assert.Equal(0, await cli.ExecuteAsync(["secret", "list", "Projects/AppDemo"]));
            Assert.Equal(0, await cli.ExecuteAsync(["conflict", "list", "Projects/AppDemo"]));
            Assert.Equal(0, await cli.ExecuteAsync(["init", "Projects/AppDemo", "--inspect-only"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, prevConfigEnv);
        }
    }

    [Fact]
    public async Task HeadlessSessionConsole_DoesNotDuplicateReply_AcrossDeltaMessageAndTurnCompleted()
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        HeadlessSessionConsole console = new(
            localization: new LocalizationService(LocalizationService.EN_US),
            output: stdout,
            errorOutput: stderr);

        // 模拟 Claude Code stream-json 真实事件顺序：delta -> assistant 完整消息 -> result 汇总文本。
        bool hadError = await console.RenderTurnEventsAsync(BuildMockTurnEventsAsync());

        Assert.False(hadError);
        Assert.Equal(string.Empty, stderr.ToString());
        string rendered = stdout.ToString();
        int occurrences = rendered.Split("Hello world!", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public void AllSolutionAssemblies_ShareSingleUnifiedVersion()
    {
        Assembly[] solutionAssemblies =
        [
            typeof(InverVersion).Assembly,
            typeof(SecretEnvelope).Assembly,
            typeof(GitCommandRunner).Assembly,
            typeof(RuleBlockPatcher).Assembly,
            typeof(AgentRunnerRegistry).Assembly,
            typeof(StdioMcpServer).Assembly,
            typeof(CliDispatcher).Assembly,
        ];

        foreach (Assembly assembly in solutionAssemblies)
        {
            Assert.Equal(InverVersion.Current, InverVersion.Resolve(assembly));
        }
    }

    [Fact]
    public async Task CliVersionAndHelpCommands_OutputUnifiedInverVersion()
    {
        CliDispatcher cli = new(new LocalizationService(LocalizationService.EN_US));

        string[] versionArgs = ["--version", "-v", "version"];
        foreach (string versionArg in versionArgs)
        {
            (int exitCode, string stdout) = await CaptureStdoutAsync(() => cli.ExecuteAsync([versionArg]));
            Assert.Equal(0, exitCode);
            Assert.Equal($"inver {InverVersion.Current}", stdout.Trim());
        }

        (int helpCode, string helpOut) = await CaptureStdoutAsync(() => cli.ExecuteAsync(["--help"]));
        Assert.Equal(0, helpCode);
        Assert.StartsWith($"Inver v{InverVersion.Current}", helpOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliScanAndArglessPull_AutoSyncMetaFromRemote_And_ScanDegradesOfflineWithWarning()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-cli-sync.git");
        string remoteRepoBare = Path.Combine(_sandboxDir, "remote-repo-cli-sync.git");
        string remoteLocalBBare = Path.Combine(_sandboxDir, "remote-localb.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(remoteRepoBare);
        await InitBareRepoAsync(remoteLocalBBare);

        string devRootA = Path.Combine(_sandboxDir, "devCliA");
        string devRootB = Path.Combine(_sandboxDir, "devCliB");
        string repoA = Path.Combine(devRootA, "Projects", "FromA");
        string repoB = Path.Combine(devRootB, "Projects", "FromA");
        string localOnlyB = Path.Combine(devRootB, "Projects", "LocalOnlyB");
        await CreatePushedRepoAsync(repoA, remoteRepoBare);
        (await _git.RunAsync(["clone", remoteRepoBare, repoB])).EnsureSuccess("克隆 FromA 到设备 B");
        await CreatePushedRepoAsync(localOnlyB, remoteLocalBBare);

        string configA = Path.Combine(_sandboxDir, "configA.json");
        string configB = Path.Combine(_sandboxDir, "configB.json");
        string vaultA = Path.Combine(_sandboxDir, "vaultA");
        string vaultB = Path.Combine(_sandboxDir, "vaultB");

        string? prevConfigEnv = Environment.GetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR);
        try
        {
            CliDispatcher cliA = new(new LocalizationService(LocalizationService.ZH_CN));
            CliDispatcher cliB = new(new LocalizationService(LocalizationService.ZH_CN));

            // 1. 两台设备先后初始化连接到同一基准远端（此时尚无工程）。
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configA);
            Assert.Equal(0, await cliA.ExecuteAsync(["setup", "--dev-root", devRootA, "--vault-path", vaultA, "--remote", remoteVaultBare, "--device-name", "Host-A", "--lang", "zh-CN"]));

            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configB);
            Assert.Equal(0, await cliB.ExecuteAsync(["setup", "--dev-root", devRootB, "--vault-path", vaultB, "--remote", remoteVaultBare, "--device-name", "Host-B", "--lang", "zh-CN"]));

            // 2. 设备 A 新纳管并初始化 FromA 后推送；设备 B 此时本地 meta 滞后。
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configA);
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "add", "Projects/FromA"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "blank", "Projects/FromA"]));

            // 3. 设备 B 直接执行 `inver scan`：应自动先同步 meta，将 FromA 正确标为 [已纳管]，仅 LocalOnlyB 为 [未纳管]。
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configB);
            (int scanCode, string scanOut) = await CaptureStdoutAsync(() => cliB.ExecuteAsync(["--lang", "zh-CN", "scan"]));
            Assert.Equal(0, scanCode);
            Assert.Contains("[已纳管] Projects/FromA", scanOut, StringComparison.Ordinal);
            Assert.Contains("[未纳管] Projects/LocalOnlyB", scanOut, StringComparison.Ordinal);

            // 4. 设备 A 再新增第二个工程 FromA2；设备 B 直接执行无参 `inver pull`，应自动同步 meta 并在首轮即拉取新工程。
            string remoteRepo2Bare = Path.Combine(_sandboxDir, "remote-repo2-cli-sync.git");
            await InitBareRepoAsync(remoteRepo2Bare);
            string repoA2 = Path.Combine(devRootA, "Projects", "FromA2");
            string repoB2 = Path.Combine(devRootB, "Projects", "FromA2");
            await CreatePushedRepoAsync(repoA2, remoteRepo2Bare);
            (await _git.RunAsync(["clone", remoteRepo2Bare, repoB2])).EnsureSuccess("克隆 FromA2 到设备 B");

            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configA);
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "add", "Projects/FromA2"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "blank", "Projects/FromA2"]));

            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configB);
            (int pullCode, string pullOut) = await CaptureStdoutAsync(() => cliB.ExecuteAsync(["pull"]));
            Assert.Equal(0, pullCode);
            Assert.Contains("Projects/FromA2", pullOut, StringComparison.Ordinal);

            // 5. 模拟基准远端离线：设备 B 执行 `inver scan` 仍应返回 0 并在首行输出离线降级警告。
            ForceDeleteDirectory(remoteVaultBare);
            (int offlineScanCode, string offlineScanOut) = await CaptureStdoutAsync(() => cliB.ExecuteAsync(["--lang", "zh-CN", "scan"]));
            Assert.Equal(0, offlineScanCode);
            Assert.StartsWith("[警告] 未能连接基准远端", offlineScanOut, StringComparison.Ordinal);
            Assert.Contains("[已纳管] Projects/FromA2", offlineScanOut, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, prevConfigEnv);
        }
    }

    [Fact]
    public async Task CliUpdateCheckRulesJsonAndDoctorLocalPrivacy_WorkEndToEnd()
    {
        string releaseDir = Path.Combine(_sandboxDir, "local-release");
        Directory.CreateDirectory(releaseDir);
        await File.WriteAllTextAsync(
            Path.Combine(releaseDir, ReleaseManifestClient.LATEST_MANIFEST_FILE_NAME),
            """
            {
              "tag_name": "v9.9.9",
              "name": "Inver v9.9.9",
              "body": "Test release notes",
              "prerelease": false,
              "html_url": "https://github.com/Hoshikawa-Kaguya/Inver/releases/tag/v9.9.9"
            }
            """,
            Utf8NoBom);

        string devRoot = Path.Combine(_sandboxDir, "dev-update-e2e");
        string vaultDir = Path.Combine(_sandboxDir, "vault-update-e2e");
        string configPath = Path.Combine(_sandboxDir, "config-update-e2e.json");
        Directory.CreateDirectory(devRoot);

        string? prevConfigEnv = Environment.GetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR);
        Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configPath);

        try
        {
            CliDispatcher cli = new();

            // 1. 即使尚未 setup，`inver update --check --json --source <dir>` 也应正常工作。
            (int checkCode, string checkOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "zh-CN", "update", "--check", "--json", "--source", releaseDir]));
            Assert.Equal(0, checkCode);
            using (JsonDocument checkDoc = JsonDocument.Parse(checkOut))
            {
                Assert.True(checkDoc.RootElement.GetProperty("updateAvailable").GetBoolean());
                Assert.Equal("9.9.9", checkDoc.RootElement.GetProperty("latestVersion").GetString());
            }

            // 2. `inver rules status --json` 返回结构化数组且含目标规则版本号。
            (int rulesCode, string rulesOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["rules", "status", "--json"]));
            Assert.Equal(0, rulesCode);
            using (JsonDocument rulesDoc = JsonDocument.Parse(rulesOut))
            {
                Assert.Equal(JsonValueKind.Array, rulesDoc.RootElement.ValueKind);
                Assert.Equal(3, rulesDoc.RootElement.GetArrayLength());
                Assert.True(rulesDoc.RootElement[0].GetProperty("targetRuleVersion").GetInt32() >= 3);
            }

            // 3. 纯本地保密模式下，默认 update.autoCheck=auto，inver doctor 应温和跳过联网版本检查并返回 0。
            Assert.Equal(0, await cli.ExecuteAsync([
                "setup",
                "--dev-root", devRoot,
                "--vault-path", vaultDir,
                "--device-name", "Local-Privacy-Box",
                "--local",
                "--lang", "zh-CN",
            ]));

            (int doctorCode, string doctorOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "zh-CN", "doctor"]));
            Assert.Equal(0, doctorCode);
            Assert.Contains("跳过联网检测", doctorOut, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, prevConfigEnv);
        }
    }

    [Fact]
    public async Task CliDoctorAndRulesStatus_WhenMcpCommandPathMissing_ReportBrokenPathAndRepairCleanly()
    {
        string fakeHome = Path.Combine(_sandboxDir, "fake-home-broken-mcp");
        string devRoot = Path.Combine(_sandboxDir, "dev-broken-mcp");
        string vaultDir = Path.Combine(_sandboxDir, "vault-broken-mcp");
        string configPath = Path.Combine(_sandboxDir, "config-broken-mcp.json");
        Directory.CreateDirectory(fakeHome);
        Directory.CreateDirectory(devRoot);

        string brokenExe = Path.Combine(fakeHome, "deleted-preview", "bin", "inver.exe");
        string validExe = Path.Combine(fakeHome, "installed", "bin", "inver.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(validExe)!); // SAFE: 标准测试目录。
        await File.WriteAllTextAsync(validExe, "stub", Utf8NoBom);

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        IReadOnlyList<AgentBindingTarget> targets = AgentBindingTarget.CreateBuiltInTargets(fakeHome);
        AgentBindingService bindingService = new(targets, zhLoc);
        _ = await bindingService.InjectAsync(brokenExe, languageCode: LocalizationService.ZH_CN);

        string? prevConfigEnv = Environment.GetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR);
        Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configPath);

        try
        {
            CliDispatcher cli = new(zhLoc, bindingService);
            Assert.Equal(0, await cli.ExecuteAsync([
                "setup",
                "--dev-root", devRoot,
                "--vault-path", vaultDir,
                "--device-name", "Doctor-BrokenMcp-Box",
                "--local",
                "--lang", "zh-CN",
            ]));

            // 1. `inver rules status` 与 `--json` 应准确报告失效路径与修复提示。
            (int statusCode, string statusOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "zh-CN", "rules", "status"]));
            Assert.Equal(0, statusCode);
            Assert.Contains("路径失效", statusOut, StringComparison.Ordinal);
            Assert.Contains(brokenExe, statusOut, StringComparison.Ordinal);
            Assert.Contains("inver rules inject", statusOut, StringComparison.Ordinal);

            (int jsonCode, string jsonOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["rules", "status", "--json"]));
            Assert.Equal(0, jsonCode);
            using (JsonDocument doc = JsonDocument.Parse(jsonOut))
            {
                Assert.Equal(3, doc.RootElement.GetArrayLength());
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    Assert.True(item.GetProperty("mcpRegistered").GetBoolean());
                    Assert.Equal(brokenExe, item.GetProperty("mcpCommand").GetString());
                    Assert.False(item.GetProperty("mcpCommandValid").GetBoolean());
                }
            }

            // 2. `inver doctor` 应标出 MCP=路径失效 及对应警告行，但不误报致命退出码。
            (int doctorBrokenCode, string doctorBrokenOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "zh-CN", "doctor"]));
            Assert.Equal(0, doctorBrokenCode);
            Assert.Contains("MCP=路径失效", doctorBrokenOut, StringComparison.Ordinal);
            Assert.Contains("[警告] MCP 路径失效:", doctorBrokenOut, StringComparison.Ordinal);
            Assert.Contains(brokenExe, doctorBrokenOut, StringComparison.Ordinal);

            // 3. 重新注入真实可执行路径后，`rules status --json` 与 `doctor` 均恢复正常。
            (int repairCode, string _) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "zh-CN", "rules", "inject", "--agent", "all", "--command", validExe]));
            Assert.Equal(0, repairCode);

            (int repairedJsonCode, string repairedJsonOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["rules", "status", "--json"]));
            Assert.Equal(0, repairedJsonCode);
            using (JsonDocument repairedDoc = JsonDocument.Parse(repairedJsonOut))
            {
                foreach (JsonElement item in repairedDoc.RootElement.EnumerateArray())
                {
                    Assert.True(item.GetProperty("mcpRegistered").GetBoolean());
                    Assert.Equal(validExe, item.GetProperty("mcpCommand").GetString());
                    Assert.True(item.GetProperty("mcpCommandValid").GetBoolean());
                }
            }

            (int doctorOkCode, string doctorOkOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "zh-CN", "doctor"]));
            Assert.Equal(0, doctorOkCode);
            Assert.Contains("MCP=已注册", doctorOkOut, StringComparison.Ordinal);
            Assert.DoesNotContain("[警告] MCP 路径失效:", doctorOkOut, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, prevConfigEnv);
        }
    }

    public void Dispose()
    {
        ForceDeleteDirectory(_sandboxDir);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> BuildMockTurnEventsAsync()
    {
        yield return new AgentStreamEvent { Kind = AgentEventKind.AssistantTextDelta, Text = "Hello " };
        yield return new AgentStreamEvent { Kind = AgentEventKind.AssistantTextDelta, Text = "world!" };
        yield return new AgentStreamEvent { Kind = AgentEventKind.AssistantMessage, Text = "Hello world!" };
        yield return new AgentStreamEvent { Kind = AgentEventKind.TurnCompleted, Text = "Hello world!", IsFinalTurnEvent = true };
        await Task.CompletedTask;
    }

    [Fact]
    public async Task CliRelocateAndUnbornWorkflow_BatchSyncSkipsMissingWithoutCloning()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-reloc-cli.git");
        await InitBareRepoAsync(remoteVaultBare);

        string devA = Path.Combine(_sandboxDir, "devCliA");
        string devB = Path.Combine(_sandboxDir, "devCliB");
        string unbornRepoA = Path.Combine(devA, "Projects", "FreshCli");
        string remoteOnlyRepoA = Path.Combine(devA, "Projects", "OnlyOnA");
        Directory.CreateDirectory(unbornRepoA);
        Directory.CreateDirectory(devB);
        (await _git.RunAsync(["init", "-b", "main", unbornRepoA])).EnsureSuccess("init unborn A");

        string remoteOnlyBare = Path.Combine(_sandboxDir, "only-on-a.git");
        await InitBareRepoAsync(remoteOnlyBare);
        await CreatePushedRepoAsync(remoteOnlyRepoA, remoteOnlyBare);

        // 设备 B 只有 FreshCli（0 提交），完全没有 OnlyOnA。
        string unbornRepoB = Path.Combine(devB, "Projects", "FreshCli");
        Directory.CreateDirectory(unbornRepoB);
        (await _git.RunAsync(["init", "-b", "master", unbornRepoB])).EnsureSuccess("init unborn B");

        string cfgA = Path.Combine(_sandboxDir, "cfgA.json");
        string cfgB = Path.Combine(_sandboxDir, "cfgB.json");
        string? prevConfigEnv = Environment.GetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR);

        try
        {
            // 设备 A：对零提交工程执行 add / blank / init --inspect-only / push，再移动两个工程。
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, cfgA);
            CliDispatcher cliA = new(new LocalizationService(LocalizationService.ZH_CN));
            Assert.Equal(0, await cliA.ExecuteAsync(["setup", "--dev-root", devA, "--vault-path", Path.Combine(_sandboxDir, "vCliA"), "--remote", remoteVaultBare, "--device-name", "CliA", "--lang", "zh-CN"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "add", "Projects/FreshCli"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "blank", "Projects/FreshCli"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["init", "Projects/FreshCli", "--inspect-only"]));
            await File.WriteAllTextAsync(Path.Combine(unbornRepoA, "untracked.txt"), "draft", Utf8NoBom);
            Assert.Equal(0, await cliA.ExecuteAsync(["push", "Projects/FreshCli"]));

            Assert.Equal(0, await cliA.ExecuteAsync(["project", "add", "Projects/OnlyOnA"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "blank", "Projects/OnlyOnA"]));

            // 使用末尾 `/` 父目录语法移动两个工程。
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "move", "Projects/FreshCli", "Workspace/"]));
            Assert.Equal(0, await cliA.ExecuteAsync(["project", "move", "Projects/OnlyOnA", "Archive/"]));
            Assert.True(Directory.Exists(Path.Combine(devA, "Workspace", "FreshCli")));
            Assert.True(Directory.Exists(Path.Combine(devA, "Archive", "OnlyOnA")));

            // 设备 B：配置同基准远端，先检查 status 显示新路径与「单词 — 文本说明」，再执行无参数批量 `inver sync`。
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, cfgB);
            CliDispatcher cliB = new(new LocalizationService(LocalizationService.ZH_CN));
            Assert.Equal(0, await cliB.ExecuteAsync(["setup", "--dev-root", devB, "--vault-path", Path.Combine(_sandboxDir, "vCliB"), "--remote", remoteVaultBare, "--device-name", "CliB", "--lang", "zh-CN"]));

            (int stCode, string stOut) = await CaptureStdoutAsync(() => cliB.ExecuteAsync(["status"]));
            Assert.Equal(0, stCode);
            Assert.Contains("Workspace/FreshCli", stOut, StringComparison.Ordinal);
            Assert.Contains("Relocating — ", stOut, StringComparison.Ordinal);
            Assert.Contains("Archive/OnlyOnA", stOut, StringComparison.Ordinal);
            Assert.Contains("Missing — ", stOut, StringComparison.Ordinal);

            // 批量同步必须返回 0：把本地存在的 FreshCli 迁至 Workspace/FreshCli，同时跳过缺失的 OnlyOnA 且绝不主动克隆。
            Assert.Equal(0, await cliB.ExecuteAsync(["sync"]));
            Assert.False(Directory.Exists(Path.Combine(devB, "Projects", "FreshCli")));
            Assert.True(Directory.Exists(Path.Combine(devB, "Workspace", "FreshCli")));
            Assert.False(Directory.Exists(Path.Combine(devB, "Archive", "OnlyOnA")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, prevConfigEnv);
        }
    }

    [Fact]
    public async Task CliBranchSwitch_PushPullSyncAndConfigAuto_WorkEndToEnd()
    {
        string devRoot = Path.Combine(_sandboxDir, "dev-branch-cli");
        string repoPath = Path.Combine(devRoot, "Projects", "BranchApp");
        string remoteRepoBare = Path.Combine(_sandboxDir, "remote-branch-repo.git");
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-branch-vault.git");
        string vaultPath = Path.Combine(_sandboxDir, "vault-branch-cli");
        string configPath = Path.Combine(_sandboxDir, "config-branch-cli.json");

        await InitBareRepoAsync(remoteRepoBare);
        await InitBareRepoAsync(remoteVaultBare);
        await CreatePushedRepoAsync(repoPath, remoteRepoBare);

        string? prevConfigEnv = Environment.GetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR);
        Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, configPath);

        try
        {
            CliDispatcher cli = new(new LocalizationService(LocalizationService.EN_US));
            Assert.Equal(0, await cli.ExecuteAsync(
            [
                "--lang", "en-US", "setup",
                "--dev-root", devRoot,
                "--vault-path", vaultPath,
                "--remote", remoteVaultBare,
                "--device-name", "Branch-Host",
                "--lang", "en-US",
            ]));
            Assert.Equal(0, await cli.ExecuteAsync(["project", "add", "Projects/BranchApp"]));
            Assert.Equal(0, await cli.ExecuteAsync(["project", "blank", "Projects/BranchApp"]));

            // 切到跟踪 origin/main 的新分支并提交修改。
            (await _git.RunAsync(["-C", repoPath, "checkout", "-b", "feat/cli-branch", "--track", "origin/main"]))
                .EnsureSuccess("切换新分支");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "feature.txt"), "cli feature\n", Utf8NoBom);
            (await _git.RunAsync(["-C", repoPath, "add", "feature.txt"])).EnsureSuccess("暂存");
            (await _git.RunAsync([
                "-C", repoPath,
                "-c", "user.name=E2E",
                "-c", "user.email=e2e@local",
                "commit", "-m", "feat: cli branch work",
            ])).EnsureSuccess("提交");

            // 默认 push 阻断（返回非 0）。
            Assert.NotEqual(0, await cli.ExecuteAsync(["push", "Projects/BranchApp"]));

            // 显式 --allow-branch-switch --push-repo 推送新分支并更新锚点至 feat/cli-branch。
            Assert.Equal(0, await cli.ExecuteAsync(["push", "Projects/BranchApp", "--allow-branch-switch", "--push-repo"]));

            (int statusCode, string statusOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "en-US", "status", "Projects/BranchApp", "--json"]));
            Assert.Equal(0, statusCode);
            JsonArray arr = JsonNode.Parse(statusOut)!.AsArray();
            Assert.Equal("aligned", arr[0]!["health"]!.GetValue<string>());
            Assert.Equal("feat/cli-branch", arr[0]!["context"]!["manifest"]!["anchor"]!["branch"]!.GetValue<string>());

            // 开启 sync.branchSwitchPush=auto 后，切回 main 可直接 `inver sync` 自动切回锚点。
            Assert.Equal(0, await cli.ExecuteAsync(["config", "set", "sync.branchSwitchPush", "auto"]));
            (await _git.RunAsync(["-C", repoPath, "checkout", "main"])).EnsureSuccess("切回 main");
            Assert.Equal(0, await cli.ExecuteAsync(["sync", "Projects/BranchApp"]));

            (int backCode, string backOut) = await CaptureStdoutAsync(() =>
                cli.ExecuteAsync(["--lang", "en-US", "status", "Projects/BranchApp", "--json"]));
            Assert.Equal(0, backCode);
            JsonArray backArr = JsonNode.Parse(backOut)!.AsArray();
            Assert.Equal("aligned", backArr[0]!["health"]!.GetValue<string>());
            Assert.Equal("main", backArr[0]!["context"]!["manifest"]!["anchor"]!["branch"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalConfigStore.CONFIG_PATH_ENV_VAR, prevConfigEnv);
        }
    }

    private static async Task<(int ExitCode, string Stdout)> CaptureStdoutAsync(Func<Task<int>> action)
    {
        TextWriter originalOut = Console.Out;
        using StringWriter buffer = new();
        Console.SetOut(buffer);
        try
        {
            int exitCode = await action();
            return (exitCode, buffer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    private async Task InitBareRepoAsync(string barePath)
    {
        Directory.CreateDirectory(barePath);
        (await _git.RunAsync(["init", "--bare", "-b", "main", barePath])).EnsureSuccess("初始化裸仓");
    }

    private async Task CreatePushedRepoAsync(string repoPath, string remoteBare)
    {
        Directory.CreateDirectory(repoPath);
        (await _git.RunAsync(["init", "-b", "main", repoPath])).EnsureSuccess("初始化代码仓");
        await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# AppDemo\n", Utf8NoBom);
        (await _git.RunAsync(["-C", repoPath, "add", "README.md"])).EnsureSuccess("暂存");
        (await _git.RunAsync([
            "-C", repoPath,
            "-c", "user.name=E2E",
            "-c", "user.email=e2e@local",
            "commit", "-m", "chore: init",
        ])).EnsureSuccess("提交");
        (await _git.RunAsync(["-C", repoPath, "remote", "add", "origin", remoteBare])).EnsureSuccess("添加远端");
        (await _git.RunAsync(["-C", repoPath, "push", "-u", "origin", "main"])).EnsureSuccess("推送代码");
    }

    private static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
