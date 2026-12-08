using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Paths;
using Inver.Core.Sync;
using Inver.Git;
using Xunit;

namespace Inver.Git.Tests;

public sealed class VaultRepositoryIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _sandboxDir;
    private readonly GitCommandRunner _git;

    public VaultRepositoryIntegrationTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-git-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
        _git = new GitCommandRunner();
    }

    [Fact]
    public async Task LocalOnlyVault_CreatesTrulyIsolatedOrphanBranchesAndIgnoresScratch()
    {
        string devRoot = Path.Combine(_sandboxDir, "dev");
        string repoA = Path.Combine(devRoot, "Projects", "Alpha");
        string repoB = Path.Combine(devRoot, "Projects", "Beta");
        await CreateLocalRepoWithInitialCommitAsync(repoA);
        await CreateLocalRepoWithInitialCommitAsync(repoB);

        LocalConfig config = new()
        {
            DeviceId = "dev-local",
            DeviceName = "Local-Box",
            DevRoot = devRoot,
            VaultPath = Path.Combine(_sandboxDir, "vault-local"),
            Mode = VaultMode.Local,
        };

        VaultRepository vault = new(config, _git);
        await vault.InitializeVaultAsync();

        ManagedProjectEntry entryA = await vault.RegisterProjectAsync("Projects/Alpha");
        ManagedProjectEntry entryB = await vault.RegisterProjectAsync("Projects/Beta");

        (string worktreeA, ProjectManifest manifestA) = await vault.InitializeProjectSpaceAsync(entryA.Id);
        (string worktreeB, ProjectManifest manifestB) = await vault.InitializeProjectSpaceAsync(entryB.Id);

        Assert.NotNull(manifestA.Anchor);
        Assert.NotNull(manifestB.Anchor);
        Assert.True(File.Exists(Path.Combine(worktreeA, ContextSpaceLayout.STATE_FILE_NAME)));
        Assert.True(File.Exists(Path.Combine(worktreeB, ContextSpaceLayout.STATE_FILE_NAME)));

        // 验证三条分支均为真正孤儿分支，彼此无任何共同祖先。
        GitCommandResult mergeBaseAB = await _git.RunAsync(
            ["--git-dir", vault.Paths.BareRepoPath, "merge-base", entryA.Branch, entryB.Branch]);
        GitCommandResult mergeBaseAMeta = await _git.RunAsync(
            ["--git-dir", vault.Paths.BareRepoPath, "merge-base", entryA.Branch, ProjectIdGenerator.META_BRANCH_NAME]);

        Assert.False(mergeBaseAB.IsSuccess);
        Assert.False(mergeBaseAMeta.IsSuccess);

        // 验证 scratch 与 secrets-plain 写入文件不会污染工作树或进入 Git 跟踪。
        await File.WriteAllTextAsync(Path.Combine(worktreeA, ContextSpaceLayout.SCRATCH_DIR_NAME, "dump.bin"), "ignored", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(worktreeA, ContextSpaceLayout.SECRETS_PLAIN_DIR_NAME, "api.key"), "secret", Utf8NoBom);

        bool committed = await vault.CommitProjectContextAsync(entryA.Id, "不应提交被忽略文件");
        Assert.False(committed);
    }

    [Fact]
    public async Task TwoDevices_ConcurrentPushOnDifferentProjects_HasZeroCrossProjectConflict()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault.git");
        string remoteRepoABare = Path.Combine(_sandboxDir, "remote-alpha.git");
        string remoteRepoBBare = Path.Combine(_sandboxDir, "remote-beta.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(remoteRepoABare);
        await InitBareRepoAsync(remoteRepoBBare);

        string devRoot1 = Path.Combine(_sandboxDir, "dev1");
        string devRoot2 = Path.Combine(_sandboxDir, "dev2");

        await CreateRepoPushedToRemoteAsync(Path.Combine(devRoot1, "Projects", "Alpha"), remoteRepoABare);
        await CreateRepoPushedToRemoteAsync(Path.Combine(devRoot1, "Projects", "Beta"), remoteRepoBBare);
        await CloneRepoAsync(remoteRepoABare, Path.Combine(devRoot2, "Projects", "Alpha"));
        await CloneRepoAsync(remoteRepoBBare, Path.Combine(devRoot2, "Projects", "Beta"));

        LocalConfig config1 = new()
        {
            DeviceId = "dev-1",
            DeviceName = "Desktop-1",
            DevRoot = devRoot1,
            VaultPath = Path.Combine(_sandboxDir, "vault-1"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };
        LocalConfig config2 = new()
        {
            DeviceId = "dev-2",
            DeviceName = "Laptop-2",
            DevRoot = devRoot2,
            VaultPath = Path.Combine(_sandboxDir, "vault-2"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        VaultRepository vault1 = new(config1, _git);
        await vault1.InitializeVaultAsync();
        ManagedProjectEntry projA = await vault1.RegisterProjectAsync("Projects/Alpha");
        ManagedProjectEntry projB = await vault1.RegisterProjectAsync("Projects/Beta");
        (string wt1A, _) = await vault1.InitializeProjectSpaceAsync(projA.Id);
        _ = await vault1.InitializeProjectSpaceAsync(projB.Id);

        // 设备 2 全新接入同一个基准远端，应自动带出全部工程注册表并检出 Beta 工作树。
        VaultRepository vault2 = new(config2, _git);
        await vault2.InitializeVaultAsync();
        VaultRegistry reg2 = await vault2.LoadRegistryAsync();
        Assert.Equal(2, reg2.Projects.Count);

        string wt2B = await vault2.EnsureProjectWorktreeAsync(projB);

        // 两台设备并行分别修改工程 A 与工程 B 的上下文并推送，不应产生任何冲突。
        await File.WriteAllTextAsync(Path.Combine(wt1A, ContextSpaceLayout.NOTES_DIR_NAME, "dev1.md"), "# Dev1 note\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(wt2B, ContextSpaceLayout.NOTES_DIR_NAME, "dev2.md"), "# Dev2 note\n", Utf8NoBom);

        bool pushedA = await vault1.CommitProjectContextAsync(projA.Id, "dev1 更新 Alpha 上下文", pushIfSynced: true);
        bool pushedB = await vault2.CommitProjectContextAsync(projB.Id, "dev2 更新 Beta 上下文", pushIfSynced: true);

        Assert.True(pushedA);
        Assert.True(pushedB);

        FourWayStatus status2A = await vault2.InspectFourWayStatusAsync(projA, fetchRemotes: true);
        Assert.Equal(SyncHealth.NeedPull, status2A.Health);
    }

    [Fact]
    public async Task TwoDevices_DivergedMetaBranch_AutoMergesRegistriesOnFetch()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-meta.git");
        await InitBareRepoAsync(remoteVaultBare);

        string devRootA = Path.Combine(_sandboxDir, "devMetaA");
        string devRootB = Path.Combine(_sandboxDir, "devMetaB");
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootA, "Projects", "FromA"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootB, "Projects", "FromB"));

        LocalConfig configA = new()
        {
            DeviceId = "dev-a",
            DeviceName = "Desktop-A",
            DevRoot = devRootA,
            VaultPath = Path.Combine(_sandboxDir, "vaultMetaA"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };
        LocalConfig configB = new()
        {
            DeviceId = "dev-b",
            DeviceName = "Laptop-B",
            DevRoot = devRootB,
            VaultPath = Path.Combine(_sandboxDir, "vaultMetaB"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        VaultRepository vaultA = new(configA, _git);
        await vaultA.InitializeVaultAsync();
        VaultRepository vaultB = new(configB, _git);
        await vaultB.InitializeVaultAsync();

        // 设备 A 离线纳管 FromA（未推远端），同时设备 B 纳管 FromB 并推送至远端，制造真实 meta 分叉。
        _ = await vaultA.RegisterProjectAsync("Projects/FromA", pushMetaIfSynced: false);
        _ = await vaultB.RegisterProjectAsync("Projects/FromB", pushMetaIfSynced: true);

        // 设备 A 执行 FetchVaultAsync 应自动按工程 ID 并集自愈合并两个注册表并双向补推，使设备 B 随即可拉回 FromA。
        await vaultA.FetchVaultAsync();
        VaultRegistry merged = await vaultA.LoadRegistryAsync();
        Assert.Equal(2, merged.Projects.Count);
        Assert.NotNull(merged.FindByRelativePath("Projects/FromA"));
        Assert.NotNull(merged.FindByRelativePath("Projects/FromB"));

        VaultMetaSyncResult syncB = await vaultB.TrySyncMetaWithRemoteAsync(pushIfAhead: true);
        Assert.True(syncB.IsSuccess);
        Assert.True(syncB.MetaUpdatedFromRemote);
        Assert.False(syncB.MetaPushedToRemote);

        VaultRegistry regB = await vaultB.LoadRegistryAsync();
        Assert.Equal(2, regB.Projects.Count);
        Assert.NotNull(regB.FindByRelativePath("Projects/FromA"));
        Assert.NotNull(regB.FindByRelativePath("Projects/FromB"));
    }

    [Fact]
    public async Task TrySyncMetaWithRemoteAsync_PushesOfflineRegistration_And_DegradesGracefullyWhenOffline()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-bidir.git");
        await InitBareRepoAsync(remoteVaultBare);

        string devRootA = Path.Combine(_sandboxDir, "devBidirA");
        string devRootB = Path.Combine(_sandboxDir, "devBidirB");
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootA, "Projects", "OfflineA"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootB, "Projects", "RemoteB"));

        LocalConfig configA = new()
        {
            DeviceId = "dev-a",
            DeviceName = "Desktop-A",
            DevRoot = devRootA,
            VaultPath = Path.Combine(_sandboxDir, "vaultBidirA"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };
        LocalConfig configB = new()
        {
            DeviceId = "dev-b",
            DeviceName = "Laptop-B",
            DevRoot = devRootB,
            VaultPath = Path.Combine(_sandboxDir, "vaultBidirB"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        VaultRepository vaultA = new(configA, _git);
        await vaultA.InitializeVaultAsync();
        VaultRepository vaultB = new(configB, _git);
        await vaultB.InitializeVaultAsync();

        // 设备 A 离线登记工程（仅提交本地 meta），随后恢复联网执行双向 meta 同步应自动补推至基准远端。
        _ = await vaultA.RegisterProjectAsync("Projects/OfflineA", pushMetaIfSynced: false);
        VaultMetaSyncResult pushBackResult = await vaultA.TrySyncMetaWithRemoteAsync(
            networkTimeout: TimeSpan.FromSeconds(VaultRepository.DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
            pushIfAhead: true);
        Assert.True(pushBackResult.IsSuccess);
        Assert.True(pushBackResult.MetaPushedToRemote);
        Assert.False(pushBackResult.MetaPushFailed);

        // 设备 B 同步后应立即可见 OfflineA。
        VaultMetaSyncResult pullOnB = await vaultB.TrySyncMetaWithRemoteAsync(pushIfAhead: true);
        Assert.True(pullOnB.IsSuccess);
        Assert.True(pullOnB.MetaUpdatedFromRemote);
        Assert.NotNull((await vaultB.LoadRegistryAsync()).FindByRelativePath("Projects/OfflineA"));

        // 模拟断网（删除远端裸仓）：非抛错接口应优雅降级返回失败，而本地状态探测保持可用。
        ForceDeleteDirectory(remoteVaultBare);
        VaultMetaSyncResult offlineResult = await vaultA.TrySyncMetaWithRemoteAsync(
            networkTimeout: TimeSpan.FromSeconds(VaultRepository.DEFAULT_AUTO_META_SYNC_TIMEOUT_SECONDS),
            pushIfAhead: true);
        Assert.False(offlineResult.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(offlineResult.ErrorMessage));

        IReadOnlyList<FourWayStatus> localStatuses = await vaultA.InspectAllStatusesAsync(
            fetchVault: false,
            fetchCodeRemotes: false);
        Assert.Single(localStatuses);
        Assert.Equal("Projects/OfflineA", localStatuses[0].Project.RelPath);
    }

    [Fact]
    public async Task RegisterProjectsAsync_MergesRemoteMetaBeforeBatchPush_WithoutDuplicateEntries()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-batch-reg.git");
        await InitBareRepoAsync(remoteVaultBare);

        string devRootA = Path.Combine(_sandboxDir, "devBatchRegA");
        string devRootB = Path.Combine(_sandboxDir, "devBatchRegB");
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootA, "Projects", "Shared"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootA, "Projects", "OnlyA"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootB, "Projects", "Shared"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devRootB, "Projects", "OnlyB"));

        VaultRepository vaultA = new(
            new LocalConfig
            {
                DeviceId = "dev-a",
                DeviceName = "Desktop-A",
                DevRoot = devRootA,
                VaultPath = Path.Combine(_sandboxDir, "vaultBatchRegA"),
                VaultRemote = remoteVaultBare,
                Mode = VaultMode.Synced,
            },
            _git);
        VaultRepository vaultB = new(
            new LocalConfig
            {
                DeviceId = "dev-b",
                DeviceName = "Laptop-B",
                DevRoot = devRootB,
                VaultPath = Path.Combine(_sandboxDir, "vaultBatchRegB"),
                VaultRemote = remoteVaultBare,
                Mode = VaultMode.Synced,
            },
            _git);

        await vaultA.InitializeVaultAsync();
        await vaultB.InitializeVaultAsync();

        // 设备 B 先登记 Shared 与 OnlyB 并推送；设备 A 在本地 meta 滞后时批量纳管含重复大小写路径的工程，绝不应因 non-ff 失败或产生重复条目。
        _ = await vaultB.RegisterProjectsAsync(["Projects/Shared", "Projects/OnlyB"], pushMetaIfSynced: true);
        IReadOnlyList<ManagedProjectEntry> enrolledOnA = await vaultA.RegisterProjectsAsync(
            ["Projects/Shared", "Projects/OnlyA", "projects\\onlya"],
            pushMetaIfSynced: true);

        Assert.Equal(2, enrolledOnA.Count);

        VaultRegistry regA = await vaultA.LoadRegistryAsync();
        Assert.Equal(3, regA.Projects.Count);

        VaultMetaSyncResult syncB = await vaultB.TrySyncMetaWithRemoteAsync(pushIfAhead: true);
        Assert.True(syncB.IsSuccess);
        VaultRegistry regB = await vaultB.LoadRegistryAsync();
        Assert.Equal(3, regB.Projects.Count);
        Assert.NotNull(regB.FindByRelativePath("Projects/OnlyA"));
        Assert.NotNull(regB.FindByRelativePath("Projects/OnlyB"));
        Assert.NotNull(regB.FindByRelativePath("Projects/Shared"));
    }

    [Fact]
    public async Task FourWayInspection_DetectsRepoDiverged_And_BranchMismatch()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-div.git");
        string remoteRepoBare = Path.Combine(_sandboxDir, "remote-demo-div.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(remoteRepoBare);

        string devRootA = Path.Combine(_sandboxDir, "devDivA");
        string devRootB = Path.Combine(_sandboxDir, "devDivB");
        string repoA = Path.Combine(devRootA, "Projects", "Demo");
        string repoB = Path.Combine(devRootB, "Projects", "Demo");

        await CreateRepoPushedToRemoteAsync(repoA, remoteRepoBare);
        await CloneRepoAsync(remoteRepoBare, repoB);

        LocalConfig configB = new()
        {
            DeviceId = "dev-b",
            DeviceName = "Laptop-B",
            DevRoot = devRootB,
            VaultPath = Path.Combine(_sandboxDir, "vaultDivB"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        VaultRepository vaultB = new(configB, _git);
        await vaultB.InitializeVaultAsync();
        ManagedProjectEntry project = await vaultB.RegisterProjectAsync("Projects/Demo");
        _ = await vaultB.InitializeProjectSpaceAsync(project.Id);

        // 设备 A 推送新提交到 origin，同时设备 B 在本地也产生独立提交形成真实分叉。
        await CommitFileInRepoAsync(repoA, "a.txt", "from A", "feat: A 提交");
        (await _git.RunAsync(["-C", repoA, "push"])).EnsureSuccess("推送 A 提交");

        await CommitFileInRepoAsync(repoB, "b.txt", "from B", "feat: B 独立提交");

        FourWayStatus diverged = await vaultB.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Equal(SyncHealth.RepoDiverged, diverged.Health);
        Assert.Equal(1, diverged.LocalRepo.AheadCount);
        Assert.Equal(1, diverged.LocalRepo.BehindCount);

        // 在设备 B 切换到另一分支，应精准命中 BranchMismatch。
        (await _git.RunAsync(["-C", repoB, "checkout", "-b", "feature/experiment"])).EnsureSuccess("切换新分支");
        FourWayStatus mismatch = await vaultB.InspectFourWayStatusAsync(project, fetchRemotes: false);
        Assert.Equal(SyncHealth.BranchMismatch, mismatch.Health);
    }

    [Fact]
    public async Task SyncedVault_UsesMetaAsDefaultBranchWithReadme_WithoutCreatingMainOrMaster()
    {
        string remoteBare = Path.Combine(_sandboxDir, "vault-meta-default.git");
        await InitBareRepoAsync(remoteBare);

        LocalConfig config = new()
        {
            DeviceId = "dev-meta-1",
            DeviceName = "MetaBox",
            DevRoot = Path.Combine(_sandboxDir, "dev1"),
            VaultPath = Path.Combine(_sandboxDir, "vault1"),
            VaultRemote = remoteBare,
            Mode = VaultMode.Synced,
        };
        Directory.CreateDirectory(config.DevRoot);

        VaultRepository vault = new(config, _git);
        await vault.InitializeVaultAsync(fetchRemote: true);

        // 本地裸仓 HEAD 应直接指向 meta，且不创建 main 或 master 分支。
        GitCommandResult localHead = await _git.RunAsync(["--git-dir", vault.Paths.BareRepoPath, "symbolic-ref", "HEAD"]);
        Assert.True(localHead.IsSuccess);
        Assert.Equal("refs/heads/meta", localHead.StandardOutput.Trim());

        GitCommandResult remoteMain = await _git.RunAsync(["--git-dir", remoteBare, "show-ref", "--verify", "refs/heads/main"]);
        GitCommandResult remoteMaster = await _git.RunAsync(["--git-dir", remoteBare, "show-ref", "--verify", "refs/heads/master"]);
        Assert.False(remoteMain.IsSuccess);
        Assert.False(remoteMaster.IsSuccess);

        // meta 分支内应自带 README.md 以便托管平台设为默认分支后正常展示首页。
        GitCommandResult metaReadme = await _git.RunAsync(["--git-dir", remoteBare, "show", "meta:README.md"]);
        Assert.True(metaReadme.IsSuccess);
        Assert.Contains("# Inver Vault", metaReadme.StandardOutput, StringComparison.Ordinal);

        // 当远端 HEAD 仍指向未创建的 main 时，探测器应返回 null 以便 setup 提示用户在远端将默认分支设为 meta。
        Assert.Null(await vault.TryDetectRemoteDefaultBranchAsync());

        // 将远端 HEAD 指向 meta 后，探测器应准确返回 "meta"。
        (await _git.RunAsync(["--git-dir", remoteBare, "symbolic-ref", "HEAD", "refs/heads/meta"])).EnsureSuccess("设置远端默认分支为 meta");
        Assert.Equal("meta", await vault.TryDetectRemoteDefaultBranchAsync());
    }

    [Fact]
    public async Task SyncedVault_AutoMatchesSha256Remote_And_SelfHealsUnpushedSha1LocalVault()
    {
        string sha256Remote = Path.Combine(_sandboxDir, "vault-sha256-remote.git");
        Directory.CreateDirectory(sha256Remote);
        (await _git.RunAsync(["init", "--bare", "--object-format=sha256", "-b", "main", sha256Remote]))
            .EnsureSuccess("初始化 SHA-256 测试远端裸仓");

        string devRoot = Path.Combine(_sandboxDir, "dev-sha256");
        string repoPath = Path.Combine(devRoot, "DemoSha256");
        await CreateLocalRepoWithInitialCommitAsync(repoPath);

        // 1. 全新初始化应自动通过 git clone --bare 匹配远端 sha256 哈希算法并成功推送 meta 与工程孤儿分支。
        LocalConfig freshConfig = new()
        {
            DeviceId = "dev-sha256-1",
            DeviceName = "Sha256Box",
            DevRoot = devRoot,
            VaultPath = Path.Combine(_sandboxDir, "vault-sha256-fresh"),
            VaultRemote = sha256Remote,
            Mode = VaultMode.Synced,
        };

        VaultRepository freshVault = new(freshConfig, _git);
        await freshVault.InitializeVaultAsync(fetchRemote: true);

        GitCommandResult fmt = await _git.RunAsync(["--git-dir", freshVault.Paths.BareRepoPath, "rev-parse", "--show-object-format"]);
        Assert.Equal("sha256", fmt.StandardOutput.Trim());

        ManagedProjectEntry entry = await freshVault.RegisterProjectAsync("DemoSha256");
        _ = await freshVault.InitializeProjectSpaceAsync(entry.Id, pushIfSynced: true);
        GitCommandResult remoteBranch = await _git.RunAsync(["--git-dir", sha256Remote, "show-ref", "--verify", $"refs/heads/{entry.Branch}"]);
        Assert.True(remoteBranch.IsSuccess);

        // 2. 模拟此前以默认 sha1 建库并推送失败的残留空裸仓：再次运行初始化应自动按远端 sha256 重建并推送成功。
        string sha256Remote2 = Path.Combine(_sandboxDir, "vault-sha256-remote2.git");
        Directory.CreateDirectory(sha256Remote2);
        (await _git.RunAsync(["init", "--bare", "--object-format=sha256", "-b", "main", sha256Remote2]))
            .EnsureSuccess("初始化第二个 SHA-256 远端裸仓");

        LocalConfig brokenConfig = new()
        {
            DeviceId = "dev-sha256-2",
            DeviceName = "HealBox",
            DevRoot = devRoot,
            VaultPath = Path.Combine(_sandboxDir, "vault-sha256-heal"),
            VaultRemote = sha256Remote2,
            Mode = VaultMode.Synced,
        };

        VaultPaths healPaths = new(brokenConfig.VaultPath);
        Directory.CreateDirectory(healPaths.VaultRoot);
        (await _git.RunAsync(["init", "--bare", "--object-format=sha1", "-b", "meta", healPaths.BareRepoPath]))
            .EnsureSuccess("构造旧 sha1 残留空裸仓");

        VaultRepository healVault = new(brokenConfig, _git);
        await healVault.InitializeVaultAsync(fetchRemote: true);

        GitCommandResult healedFmt = await _git.RunAsync(["--git-dir", healVault.Paths.BareRepoPath, "rev-parse", "--show-object-format"]);
        Assert.Equal("sha256", healedFmt.StandardOutput.Trim());
        GitCommandResult healedMeta = await _git.RunAsync(["--git-dir", sha256Remote2, "show-ref", "--verify", "refs/heads/meta"]);
        Assert.True(healedMeta.IsSuccess);
    }

    public void Dispose()
    {
        ForceDeleteDirectory(_sandboxDir);
    }

    private async Task InitBareRepoAsync(string barePath)
    {
        Directory.CreateDirectory(barePath);
        (await _git.RunAsync(["init", "--bare", "-b", "main", barePath])).EnsureSuccess("初始化临时裸仓");
    }

    private async Task CreateLocalRepoWithInitialCommitAsync(string repoPath)
    {
        Directory.CreateDirectory(repoPath);
        (await _git.RunAsync(["init", "-b", "main", repoPath])).EnsureSuccess("初始化临时仓库");
        await CommitFileInRepoAsync(repoPath, "README.md", "# Demo\n", "chore: initial commit");
    }

    private async Task CreateRepoPushedToRemoteAsync(string repoPath, string remoteBarePath)
    {
        await CreateLocalRepoWithInitialCommitAsync(repoPath);
        (await _git.RunAsync(["-C", repoPath, "remote", "add", "origin", remoteBarePath])).EnsureSuccess("添加 origin");
        (await _git.RunAsync(["-C", repoPath, "push", "-u", "origin", "main"])).EnsureSuccess("推送初始分支");
    }

    private async Task CloneRepoAsync(string remoteBarePath, string targetPath)
    {
        string? parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        (await _git.RunAsync(["clone", remoteBarePath, targetPath])).EnsureSuccess("克隆临时仓库");
    }

    private async Task CommitFileInRepoAsync(string repoPath, string fileName, string content, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(repoPath, fileName), content, Utf8NoBom);
        (await _git.RunAsync(["-C", repoPath, "add", fileName])).EnsureSuccess("暂存文件");
        (await _git.RunAsync([
            "-C", repoPath,
            "-c", "user.name=TestUser",
            "-c", "user.email=test@inver.local",
            "commit", "-m", message,
        ])).EnsureSuccess("提交临时文件");
    }

    private static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // Git 在 .git/objects 下创建只读包文件，清理临时目录前先剥离只读属性。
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
