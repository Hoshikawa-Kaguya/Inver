using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Inver.Agents;
using Inver.App.Cli;
using Inver.Core;
using Inver.Core.Configuration;
using Inver.Core.Localization;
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
