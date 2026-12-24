using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Inver.Core;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Git;
using Inver.Mcp;
using Inver.Security;
using Xunit;

namespace Inver.Mcp.Tests;

public sealed class StdioMcpServerAndIpcTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _sandboxDir;
    private readonly GitCommandRunner _git;

    public StdioMcpServerAndIpcTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-mcp-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
        _git = new GitCommandRunner();
    }

    [Fact]
    public async Task StdioMcpServer_EndToEndProtocol_EnforcesAllGuardsAndEvidenceLifecycle()
    {
        (LocalConfig config, VaultRepository vault, string repoPath, ManagedProjectEntry project, string wtPath) =
            await CreateProjectSetupAsync();

        // 添加一条加密凭据以测试防泄漏精确匹配与 inver_secret_list 脱敏边界。
        byte[] vdk = RandomNumberGenerator.GetBytes(SecretEnvelope.VDK_BYTE_LENGTH);
        string realSecretValue = "inver_mcp_secret_value_778899";
        _ = await ProjectSecretManager.AddOrUpdateAsync(
            wtPath,
            project.Id,
            "service.token",
            Utf8NoBom.GetBytes(realSecretValue),
            vdk);

        CrossPlatformKeyStore keyStore = new(config.VaultPath, forceFileFallback: true);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore);
        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        ContextToolService toolService = new(config, vault, new SecretLeakScanner(), secretHook, localization: zhLoc);

        // 预先放入归档文件、空文件、长文件和超长单行，用于验证低 Token 优化与边界截断行为。
        await File.WriteAllTextAsync(Path.Combine(wtPath, ContextSpaceLayout.ARCHIVE_DIR_NAME, "old.md"), "# Old\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "empty.md"), string.Empty, Utf8NoBom);
        string longDoc = string.Join('\n', Enumerable.Range(1, 450).Select(i => $"doc-line-{i}"));
        await File.WriteAllTextAsync(Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "long.md"), longDoc + "\n", Utf8NoBom);
        string wideLine = new string('a', 300) + " 逆元宽行 " + new string('b', 300) + "\n";
        await File.WriteAllTextAsync(Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "wide.md"), wideLine, Utf8NoBom);

        // 构造真实 JSON-RPC 2.0 请求流覆盖 initialize -> tools/list -> 关键工具全链路及畸形请求容错。
        string longStateLines = string.Join('\n', Enumerable.Range(1, 160).Select(i => $"- line {i}"));
        string[] requests =
        [
            BuildRpc(1, "initialize", new { protocolVersion = "2024-11-05" }),
            BuildRpc(2, "tools/list", new { }),
            BuildRpc(3, "tools/call", new { name = "inver_bootstrap", arguments = new { projectPath = repoPath } }),
            BuildRpc(4, "tools/call", new { name = "inver_write", arguments = new { projectPath = repoPath, relativePath = "notes/leak.md", content = $"泄漏: {realSecretValue}" } }),
            BuildRpc(5, "tools/call", new { name = "inver_write", arguments = new { projectPath = repoPath, relativePath = "STATE.md", content = longStateLines } }),
            BuildRpc(6, "tools/call", new { name = "inver_read", arguments = new { projectPath = repoPath, relativePath = "secrets-plain/service.token" } }),
            BuildRpc(7, "tools/call", new { name = "inver_secret_list", arguments = new { projectPath = repoPath } }),
            BuildRpc(8, "tools/call", new { name = "inver_phase_update", arguments = new { projectPath = repoPath, phaseId = "phase-1", title = "核心验证" } }),
            BuildRpc(9, "tools/call", new { name = "inver_evidence_register", arguments = new { projectPath = repoPath, relativePath = "verify.log", phaseId = "phase-1", purpose = "冒烟日志", content = "PASS 100%" } }),
            BuildRpc(10, "tools/call", new { name = "inver_phase_close", arguments = new { projectPath = repoPath, phaseId = "phase-1" } }),
            BuildRpc(11, "tools/call", new { name = "inver_evidence_demote", arguments = new { projectPath = repoPath, relativePath = "evidence/verify.log" } }),
            BuildRpc(12, "tools/call", new { name = "inver_phase_close", arguments = new { projectPath = repoPath, phaseId = "phase-1" } }),
            BuildRpc(13, "tools/call", new { name = "inver_write", arguments = new { projectPath = repoPath, relativePath = "plans/p1.md", content = "# 阶段计划\n关键字: 逆元装置\n" } }),
            BuildRpc(14, "tools/call", new { name = "inver_search", arguments = new { projectPath = repoPath, query = "逆元" } }),
            BuildRpc(15, "tools/call", new { name = "inver_archive", arguments = new { projectPath = repoPath, sourceRelativePath = "plans/p1.md" } }),
            BuildRpc(16, "tools/call", new { name = "inver_sync_status", arguments = new { projectPath = repoPath } }),
            BuildRpc(17, "tools/call", new { name = "inver_read", arguments = new { projectPath = repoPath, relativePath = "notes/empty.md" } }),
            BuildRpc(18, "tools/call", new { name = "inver_read", arguments = new { projectPath = repoPath, relativePath = "notes/long.md" } }),
            """{"jsonrpc":"2.0","id":19,"method":123}""",
            BuildRpc(20, "ping", new { }),
        ];

        using StringReader input = new(string.Join('\n', requests) + "\n");
        using StringWriter output = new();
        StdioMcpServer server = new(toolService, input, output);
        await server.RunAsync();

        Dictionary<int, JsonObject> responses = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()) // SAFE: 服务端输出标准 JSON-RPC。
            .ToDictionary(obj => obj["id"]!.GetValue<int>());

        Assert.Equal(requests.Length, responses.Count);

        // 1 & 2: 初始化握手与 13 个工具声明。
        Assert.Equal("inver", responses[1]["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Equal(InverVersion.Current, responses[1]["result"]!["serverInfo"]!["version"]!.GetValue<string>());
        Assert.Equal(13, responses[2]["result"]!["tools"]!.AsArray().Count);

        // 3: bootstrap 返回紧凑 JSON、STATE.md、项目信息与 archiveCount，且不展开 archive/ 文件条目。
        (bool err3, string text3) = ExtractToolResponse(responses[3]);
        Assert.False(err3);
        Assert.DoesNotContain("\n  \"", text3, StringComparison.Ordinal);
        Assert.Contains("Projects/McpDemo", text3, StringComparison.Ordinal);
        JsonObject bootstrapJson = JsonNode.Parse(text3)!.AsObject();
        Assert.Equal(1, bootstrapJson["archiveCount"]!.GetValue<int>());
        Assert.Null(bootstrapJson["fileIndex"]!["archive"]);

        // 4: 写入已知明文凭据必须硬拦截且绝不暴露完整明文。
        (bool err4, string text4) = ExtractToolResponse(responses[4]);
        Assert.True(err4);
        Assert.Contains("KnownProjectSecretMatch", text4, StringComparison.Ordinal);
        Assert.DoesNotContain(realSecretValue, text4, StringComparison.Ordinal);

        // 5: STATE.md 超过 150 行必须给出精简警告。
        (bool err5, string text5) = ExtractToolResponse(responses[5]);
        Assert.False(err5);
        Assert.Contains("超过推荐上限", text5, StringComparison.Ordinal);

        // 6: inver_read 严禁读取 secrets-plain。
        (bool err6, _) = ExtractToolResponse(responses[6]);
        Assert.True(err6);

        // 7: inver_secret_list 只返回索引与路径，绝不包含明文。
        (bool err7, string text7) = ExtractToolResponse(responses[7]);
        Assert.False(err7);
        Assert.Contains("service.token", text7, StringComparison.Ordinal);
        Assert.DoesNotContain(realSecretValue, text7, StringComparison.Ordinal);

        // 8-12: 活跃证据阶段收尾硬约束：未处置前拒绝关闭 -> demote 移入本地 scratch -> 关闭成功。
        Assert.False(ExtractToolResponse(responses[8]).IsError);
        Assert.False(ExtractToolResponse(responses[9]).IsError);

        (bool err10, string text10) = ExtractToolResponse(responses[10]);
        Assert.True(err10);
        Assert.Contains("verify.log", text10, StringComparison.Ordinal);

        Assert.False(ExtractToolResponse(responses[11]).IsError);
        Assert.True(File.Exists(Path.Combine(wtPath, ContextSpaceLayout.SCRATCH_DIR_NAME, "demoted", "verify.log")));
        Assert.False(File.Exists(Path.Combine(wtPath, ContextSpaceLayout.EVIDENCE_DIR_NAME, "verify.log")));

        Assert.False(ExtractToolResponse(responses[12]).IsError);

        // 13-16: 写入、检索（含超长行片段截断）、归档与只读同步状态。
        Assert.False(ExtractToolResponse(responses[13]).IsError);
        (bool err14, string text14) = ExtractToolResponse(responses[14]);
        Assert.False(err14);
        Assert.Contains("plans/p1.md", text14, StringComparison.Ordinal);
        JsonArray searchMatches = JsonNode.Parse(text14)!["matches"]!.AsArray();
        JsonObject wideMatch = searchMatches.Select(n => n!.AsObject()).Single(m => m["path"]!.GetValue<string>() == "notes/wide.md");
        Assert.True(wideMatch["snippet"]!.GetValue<string>().Length <= 206);

        Assert.False(ExtractToolResponse(responses[15]).IsError);
        Assert.True(File.Exists(Path.Combine(wtPath, ContextSpaceLayout.ARCHIVE_DIR_NAME, "plans", "p1.md")));

        (bool err16, string text16) = ExtractToolResponse(responses[16]);
        Assert.False(err16);
        Assert.Contains("NeedPush", text16, StringComparison.Ordinal);

        // 17-18: 空文件与超长文件默认分片截断。
        (bool err17, string text17) = ExtractToolResponse(responses[17]);
        Assert.False(err17);
        JsonObject emptyRead = JsonNode.Parse(text17)!.AsObject();
        Assert.Equal(0, emptyRead["totalLines"]!.GetValue<int>());
        Assert.Equal(0, emptyRead["endLine"]!.GetValue<int>());

        (bool err18, string text18) = ExtractToolResponse(responses[18]);
        Assert.False(err18);
        JsonObject longRead = JsonNode.Parse(text18)!.AsObject();
        Assert.True(longRead["truncated"]!.GetValue<bool>());
        Assert.Equal(400, longRead["endLine"]!.GetValue<int>());
        Assert.Equal(401, longRead["nextStartLine"]!.GetValue<int>());

        // 19-20: 非字符串 method 返回 JSON-RPC -32602 且服务保持存活继续响应 ping。
        Assert.Equal(-32602, responses[19]["error"]!["code"]!.GetValue<int>());
        Assert.NotNull(responses[20]["result"]);
    }

    [Fact]
    public async Task TuiIpcCoordinator_FocusesExistingTuiWithoutRelaunch_And_LaunchesOnceWhenAbsent()
    {
        string vaultDir = Path.Combine(_sandboxDir, "ipc-vault");
        Directory.CreateDirectory(vaultDir);

        LocalConfig config = new()
        {
            VaultPath = vaultDir,
            AutoLaunchTui = AutoLaunchTuiMode.Always,
        };

        // 0. 无桌面终端环境时应安全跳过拉起，不调用终端启动器。
        int headlessLaunchCount = 0;
        TuiIpcCoordinator headlessCoordinator = new(
            vaultDir,
            (_, _) => headlessLaunchCount++,
            desktopCapabilityProbe: () => false);
        TuiEnsureOutcome headlessOutcome = await headlessCoordinator.EnsureTuiRunningAsync(config, "proj-0", false, "inver");
        Assert.Equal(TuiEnsureOutcome.SkippedNoDesktopEnvironment, headlessOutcome);
        Assert.Equal(0, headlessLaunchCount);

        int launchCount = 0;
        string? launchedFocusId = null;
        TuiIpcCoordinator coordinator = new(
            vaultDir,
            (_, focusId) =>
            {
                launchCount++;
                launchedFocusId = focusId;
            },
            desktopCapabilityProbe: () => true);

        // 1. TUI 未运行时，首次调用拉起一次；同会话第二次调用不再重复拉起。
        TuiEnsureOutcome first = await coordinator.EnsureTuiRunningAsync(config, "proj-1", false, "inver");
        TuiEnsureOutcome second = await coordinator.EnsureTuiRunningAsync(config, "proj-1", false, "inver");

        Assert.Equal(TuiEnsureOutcome.LaunchedNewInstance, first);
        Assert.Equal(TuiEnsureOutcome.SkippedAlreadyLaunchedInSession, second);
        Assert.Equal(1, launchCount);
        Assert.Equal("proj-1", launchedFocusId);

        // 2. 启动真实本机 IPC 服务端模拟已打开的 Inver TUI：新协调器应直接通知聚焦而绝不启动新窗。
        TaskCompletionSource<TuiIpcMessage> receivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using TuiIpcServer server = new(vaultDir, msg => receivedTcs.TrySetResult(msg));
        server.Start();

        int secondLaunchCount = 0;
        TuiIpcCoordinator secondCoordinator = new(
            vaultDir,
            (_, _) => secondLaunchCount++,
            desktopCapabilityProbe: () => true);

        TuiEnsureOutcome focused = await secondCoordinator.EnsureTuiRunningAsync(config, "proj-2", false, "inver");
        TuiIpcMessage received = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TuiEnsureOutcome.FocusedExistingInstance, focused);
        Assert.Equal(0, secondLaunchCount);
        Assert.Equal("focus", received.Command);
        Assert.Equal("proj-2", received.ProjectId);
        Assert.True(received.Refresh);
    }

    [Fact]
    public void McpToolCatalog_ProducesLocalizedSchemasFromUnifiedLocalizationService()
    {
        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        LocalizationService enLoc = new(LocalizationService.EN_US);

        JsonArray zhTools = McpToolCatalog.BuildToolsArray(zhLoc);
        JsonArray enTools = McpToolCatalog.BuildToolsArray(enLoc);

        Assert.Equal(13, zhTools.Count);
        Assert.Equal(13, enTools.Count);

        string zhBootstrapDesc = zhTools[0]!["description"]!.GetValue<string>(); // SAFE: 固定首项为 inver_bootstrap。
        string enBootstrapDesc = enTools[0]!["description"]!.GetValue<string>(); // SAFE: 固定首项为 inver_bootstrap。
        Assert.Contains("低 Token", zhBootstrapDesc, StringComparison.Ordinal);
        Assert.Contains("Low-token", enBootstrapDesc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BootstrapAsync_OnLocalRegistryMiss_SyncsMetaFromRemoteBeforeResolving()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-mcp-vault.git");
        Directory.CreateDirectory(remoteVaultBare);
        (await _git.RunAsync(["init", "--bare", "-b", "meta", remoteVaultBare])).EnsureSuccess("初始化远端基准裸仓");

        string devRootA = Path.Combine(_sandboxDir, "devMcpA");
        string devRootB = Path.Combine(_sandboxDir, "devMcpB");
        string repoA = Path.Combine(devRootA, "Projects", "RemoteAdded");
        string repoB = Path.Combine(devRootB, "Projects", "RemoteAdded");
        await InitSimpleRepoAsync(repoA);
        await InitSimpleRepoAsync(repoB);

        LocalConfig configA = new()
        {
            DeviceId = "dev-mcp-a",
            DeviceName = "McpBox-A",
            DevRoot = devRootA,
            VaultPath = Path.Combine(_sandboxDir, "vaultMcpA"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };
        LocalConfig configB = new()
        {
            DeviceId = "dev-mcp-b",
            DeviceName = "McpBox-B",
            DevRoot = devRootB,
            VaultPath = Path.Combine(_sandboxDir, "vaultMcpB"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        VaultRepository vaultA = new(configA, _git);
        await vaultA.InitializeVaultAsync();
        VaultRepository vaultB = new(configB, _git);
        await vaultB.InitializeVaultAsync();

        // 设备 A 新增并初始化 RemoteAdded；设备 B 本地工程注册表尚未刷新。
        ManagedProjectEntry entryA = await vaultA.RegisterProjectAsync("Projects/RemoteAdded", pushMetaIfSynced: true);
        _ = await vaultA.InitializeProjectSpaceAsync(entryA.Id, pushIfSynced: true);
        Assert.Null((await vaultB.LoadRegistryAsync()).FindByRelativePath("Projects/RemoteAdded"));

        CrossPlatformKeyStore keyStoreB = new(configB.VaultPath, forceFileFallback: true);
        ProjectSecretManager secretHookB = new(ct => vaultB.LoadVaultMetaAsync(ct), keyStoreB);
        ContextToolService toolServiceB = new(configB, vaultB, new SecretLeakScanner(), secretHookB);

        // MCP 在本机未命中时应自动回源同步 meta，识别该工程已纳管并给出拉取上下文提示，而非误报 KeyNotFoundException。
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            toolServiceB.BootstrapAsync(repoB));
        Assert.Contains("inver pull", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull((await vaultB.LoadRegistryAsync()).FindByRelativePath("Projects/RemoteAdded"));
    }

    private async Task InitSimpleRepoAsync(string repoPath)
    {
        Directory.CreateDirectory(repoPath);
        (await _git.RunAsync(["init", "-b", "main", repoPath])).EnsureSuccess("初始化测试仓库");
        await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# Demo\n", Utf8NoBom);
        (await _git.RunAsync(["-C", repoPath, "add", "README.md"])).EnsureSuccess("暂存");
        (await _git.RunAsync([
            "-C", repoPath,
            "-c", "user.name=McpTest",
            "-c", "user.email=mcp@inver.local",
            "commit", "-m", "chore: init",
        ])).EnsureSuccess("提交");
    }

    [Fact]
    public async Task McpTools_SupportUnbornZeroCommitRepo_And_DetectLaggingOldPathAfterRemoteRelocation()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-mcp.git");
        Directory.CreateDirectory(remoteVaultBare);
        (await _git.RunAsync(["init", "--bare", remoteVaultBare])).EnsureSuccess("init bare vault");

        string devA = Path.Combine(_sandboxDir, "devMcpA");
        string devB = Path.Combine(_sandboxDir, "devMcpB");
        string repoA = Path.Combine(devA, "Projects", "FreshMcp");
        string repoB = Path.Combine(devB, "Projects", "FreshMcp");
        Directory.CreateDirectory(repoA);
        Directory.CreateDirectory(repoB);
        (await _git.RunAsync(["init", "-b", "main", repoA])).EnsureSuccess("init unborn A");
        (await _git.RunAsync(["init", "-b", "main", repoB])).EnsureSuccess("init unborn B");

        LocalConfig configA = new()
        {
            DeviceId = "dev-a",
            DeviceName = "McpA",
            DevRoot = devA,
            VaultPath = Path.Combine(_sandboxDir, "vaultMcpA"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };
        LocalConfig configB = new()
        {
            DeviceId = "dev-b",
            DeviceName = "McpB",
            DevRoot = devB,
            VaultPath = Path.Combine(_sandboxDir, "vaultMcpB"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        LocalizationService zhLoc = new(LocalizationService.ZH_CN);
        VaultRepository vaultA = new(configA, _git, localization: zhLoc);
        await vaultA.InitializeVaultAsync();
        ManagedProjectEntry proj = await vaultA.RegisterProjectAsync("Projects/FreshMcp");
        _ = await vaultA.InitializeProjectSpaceAsync(proj.Id);

        CrossPlatformKeyStore ksA = new(configA.VaultPath, forceFileFallback: true, localization: zhLoc);
        ContextToolService toolsA = new(
            configA,
            vaultA,
            new SecretLeakScanner(),
            new ProjectSecretManager(ct => vaultA.LoadVaultMetaAsync(ct), ksA, zhLoc),
            localization: zhLoc);

        // 1. 零提交仓库上 inver_bootstrap 与 inver_write 必须完全可用且返回 Aligned + isUnbornRepo=true。
        McpToolResult unbornBoot = await toolsA.BootstrapAsync(repoA);
        Assert.False(unbornBoot.IsError);
        string unbornJson = JsonSerializer.Serialize(unbornBoot.Payload);
        Assert.Contains("\"syncHealth\":\"Aligned\"", unbornJson, StringComparison.Ordinal);
        Assert.Contains("\"isUnbornRepo\":true", unbornJson, StringComparison.Ordinal);

        McpToolResult writeRes = await toolsA.WriteFileAsync(repoA, "notes/plan.md", "# Unborn Plan\n");
        Assert.False(writeRes.IsError);

        // 2. 设备 B 先同步上下文，随后设备 A 将工程迁移至 Archive/FreshMcp，设备 B 同步 meta 但尚未执行 pull 迁移本机目录。
        VaultRepository vaultB = new(configB, _git, localization: zhLoc);
        await vaultB.InitializeVaultAsync();
        _ = await vaultB.EnsureProjectWorktreeAsync(proj);

        Assert.True((await vaultA.MoveProjectAsync(proj.Id, "Archive/FreshMcp")).Succeeded);
        await vaultB.FetchVaultAsync();

        CrossPlatformKeyStore ksB = new(configB.VaultPath, forceFileFallback: true, localization: zhLoc);
        ContextToolService toolsB = new(
            configB,
            vaultB,
            new SecretLeakScanner(),
            new ProjectSecretManager(ct => vaultB.LoadVaultMetaAsync(ct), ksB, zhLoc),
            localization: zhLoc);

        // AI Agent 仍在旧路径 Projects/FreshMcp 打开时，MCP 必须通过 relocations.json 命中工程并返回 PendingRelocation 门禁状态。
        McpToolResult laggingBoot = await toolsB.BootstrapAsync(repoB);
        Assert.False(laggingBoot.IsError);
        string laggingJson = JsonSerializer.Serialize(laggingBoot.Payload);
        Assert.Contains("\"syncHealth\":\"PendingRelocation\"", laggingJson, StringComparison.Ordinal);
        Assert.Contains("Archive/FreshMcp", laggingJson, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        ForceDeleteDirectory(_sandboxDir);
    }

    private async Task<(LocalConfig Config, VaultRepository Vault, string RepoPath, ManagedProjectEntry Project, string WorktreePath)>
        CreateProjectSetupAsync()
    {
        string devRoot = Path.Combine(_sandboxDir, "dev");
        string repoPath = Path.Combine(devRoot, "Projects", "McpDemo");
        Directory.CreateDirectory(repoPath);

        (await _git.RunAsync(["init", "-b", "main", repoPath])).EnsureSuccess("初始化测试仓库");
        await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# McpDemo\n", Utf8NoBom);
        (await _git.RunAsync(["-C", repoPath, "add", "README.md"])).EnsureSuccess("暂存");
        (await _git.RunAsync([
            "-C", repoPath,
            "-c", "user.name=Test",
            "-c", "user.email=test@local",
            "commit", "-m", "chore: init",
        ])).EnsureSuccess("提交");

        LocalConfig config = new()
        {
            DeviceId = "dev-mcp",
            DeviceName = "McpBox",
            DevRoot = devRoot,
            VaultPath = Path.Combine(_sandboxDir, "vault"),
            Mode = VaultMode.Local,
        };

        VaultRepository vault = new(config, _git);
        await vault.InitializeVaultAsync();
        ManagedProjectEntry project = await vault.RegisterProjectAsync("Projects/McpDemo");
        (string wtPath, _) = await vault.InitializeProjectSpaceAsync(project.Id);

        return (config, vault, repoPath, project, wtPath);
    }

    private static string BuildRpc(int id, string method, object parameters)
    {
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params = parameters,
        });
    }

    private static (bool IsError, string Text) ExtractToolResponse(JsonObject rpcResponse)
    {
        JsonObject result = rpcResponse["result"]!.AsObject(); // SAFE: tools/call 始终返回 result 对象。
        bool isError = result["isError"]!.GetValue<bool>();
        string text = result["content"]![0]!["text"]!.GetValue<string>();
        return (isError, text);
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
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
