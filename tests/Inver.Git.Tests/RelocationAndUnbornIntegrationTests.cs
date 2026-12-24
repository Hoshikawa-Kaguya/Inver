using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Paths;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Security;
using Xunit;

namespace Inver.Git.Tests;

public sealed class RelocationAndUnbornIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly KdfParameters FastTestKdf = new()
    {
        MemoryKiB = 8192,
        Iterations = 1,
        Parallelism = 1,
    };

    private readonly string _sandboxDir;
    private readonly GitCommandRunner _git = new();

    public RelocationAndUnbornIntegrationTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-reloc-unborn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public async Task ProjectRelocation_MultiHopWithSecrets_MovesSyncedDeviceAndNeverClonesMissingDevice()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault.git");
        string remoteCodeBare = Path.Combine(_sandboxDir, "remote-alpha.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(remoteCodeBare);

        string devA = Path.Combine(_sandboxDir, "devA");
        string devB = Path.Combine(_sandboxDir, "devB");
        string devC = Path.Combine(_sandboxDir, "devC");
        Directory.CreateDirectory(devC);

        await CreatePushedRepoAsync(Path.Combine(devA, "Projects", "Alpha"), remoteCodeBare);
        await CloneRepoAsync(remoteCodeBare, Path.Combine(devB, "Projects", "Alpha"));

        (VaultRepository vaultA, SyncEngine engineA, CrossPlatformKeyStore ksA) = await CreateDeviceAsync("dev-a", "PC-A", devA, "vaultA", remoteVaultBare);
        (VaultRepository vaultB, SyncEngine engineB, CrossPlatformKeyStore ksB) = await CreateDeviceAsync("dev-b", "PC-B", devB, "vaultB", remoteVaultBare);
        (VaultRepository vaultC, _, _) = await CreateDeviceAsync("dev-c", "PC-C", devC, "vaultC", remoteVaultBare);

        ManagedProjectEntry projA = await vaultA.RegisterProjectAsync("Projects/Alpha");
        string originalId = projA.Id;
        (string wtA, _) = await vaultA.InitializeProjectSpaceAsync(projA.Id);

        // 启用 E2EE 并写入加密凭据，验证多次迁移后 ProjectId 与 AAD 保持不变、密文仍可跨机正常解密。
        VaultMeta metaA = await vaultA.LoadVaultMetaAsync();
        VaultKeyCreationResult keyRes = VaultKeyService.InitializeEncryption(metaA, "reloc-pass-2026", FastTestKdf);
        await ksA.SaveVdkAsync(keyRes.UpdatedMeta.VaultId, keyRes.RawVdk);
        await vaultA.SaveVaultMetaAsync(keyRes.UpdatedMeta, "enable encryption", pushMetaIfSynced: true);
        _ = await ProjectSecretManager.AddOrUpdateAsync(
            wtA,
            originalId,
            "deploy/api.key",
            Utf8NoBom.GetBytes("secret-survives-relocation-999"),
            keyRes.RawVdk);
        Assert.Equal(SyncOutcome.Pushed, (await engineA.PushProjectAsync(originalId)).Outcome);

        // 设备 B 先拉取初始状态并解锁凭据。
        await vaultB.FetchVaultAsync();
        VaultMeta metaB = await vaultB.LoadVaultMetaAsync();
        await ksB.SaveVdkAsync(metaB.VaultId, VaultKeyService.UnlockWithPassphrase(metaB, "reloc-pass-2026"));
        Assert.Equal(SyncOutcome.Pulled, (await engineB.PullProjectAsync(originalId)).Outcome);

        // 设备 A 连续两跳迁移：Projects/Alpha -> Archive/AlphaV2 -> Apps/AlphaFinal（同时改目录名）。
        ProjectMoveOperationResult move1 = await vaultA.MoveProjectAsync(originalId, "Archive/AlphaV2");
        Assert.True(move1.Succeeded);
        Assert.Equal(originalId, move1.Project.Id);
        Assert.Equal("Archive/AlphaV2", move1.Project.RelPath);
        Assert.Equal("AlphaV2", move1.Project.DisplayName);
        Assert.True(Directory.Exists(Path.Combine(devA, "Projects"))); // 不删除原空父目录。

        ProjectMoveOperationResult move2 = await vaultA.MoveProjectAsync(originalId, "Apps/AlphaFinal");
        Assert.True(move2.Succeeded);
        Assert.Equal(originalId, move2.Project.Id);
        Assert.Equal("Apps/AlphaFinal", move2.Project.RelPath);
        Assert.Equal("AlphaFinal", move2.Project.DisplayName);
        Assert.Equal(2, move2.Project.RelPathRevision);

        ProjectRelocationHistory historyA = await vaultA.LoadRelocationHistoryAsync();
        Assert.Equal(2, historyA.Entries.Count);

        // 1. 设备 B 仅同步 meta：绝不静默移动磁盘上的 Projects/Alpha，状态识别为 PendingRelocation。
        VaultMetaSyncResult metaSyncB = await vaultB.TrySyncMetaWithRemoteAsync(pushIfAhead: true);
        Assert.True(metaSyncB.IsSuccess);
        Assert.True(Directory.Exists(Path.Combine(devB, "Projects", "Alpha")));
        Assert.False(Directory.Exists(Path.Combine(devB, "Apps", "AlphaFinal")));

        ManagedProjectEntry entryB = await vaultB.ResolveRegisteredProjectAsync(originalId);
        Assert.Equal("Apps/AlphaFinal", entryB.RelPath);
        FourWayStatus preSyncB = await vaultB.InspectFourWayStatusAsync(entryB, fetchRemotes: false);
        Assert.Equal(SyncHealth.PendingRelocation, preSyncB.Health);
        Assert.False(preSyncB.Relocation.HasConflict);
        Assert.Equal("Projects/Alpha", preSyncB.Relocation.SourceRelPath);

        // 设备 B 显式 Sync：自动从多跳起点 Projects/Alpha 迁至 Apps/AlphaFinal，凭据仍完好解密，状态回归 Aligned。
        SyncOperationResult syncB = await engineB.SyncProjectAsync(originalId);
        Assert.True(syncB.IsSuccess);
        Assert.False(Directory.Exists(Path.Combine(devB, "Projects", "Alpha")));
        Assert.True(Directory.Exists(Path.Combine(devB, "Apps", "AlphaFinal")));
        Assert.Equal(SyncHealth.Aligned, (await vaultB.InspectFourWayStatusAsync(entryB, fetchRemotes: false)).Health);

        string wtB = vaultB.Paths.GetProjectWorktreePath(originalId);
        string plainSecretB = ContextSpaceLayout.ResolveSafePath(wtB, "secrets-plain/deploy/api.key");
        Assert.Equal("secret-survives-relocation-999", await File.ReadAllTextAsync(plainSecretB, Utf8NoBom));

        // 2. 设备 C 本机根本没有该工程：同步 meta 后列表路径更新为 Apps/AlphaFinal，不主动克隆目录，状态为 MissingLocalRepo。
        await vaultC.FetchVaultAsync();
        IReadOnlyList<FourWayStatus> statusesC = await vaultC.InspectAllStatusesAsync(fetchRemotes: false);
        Assert.Single(statusesC);
        Assert.Equal("Apps/AlphaFinal", statusesC[0].Project.RelPath);
        Assert.Equal(SyncHealth.MissingLocalRepo, statusesC[0].Health);
        Assert.False(Directory.Exists(Path.Combine(devC, "Apps", "AlphaFinal")));
        Assert.False(Directory.Exists(Path.Combine(devC, "Projects", "Alpha")));
    }

    [Fact]
    public async Task ProjectRelocation_RemoteConflictAndConcurrentOfflineMoves_And_UninitializedMove()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-edge.git");
        await InitBareRepoAsync(remoteVaultBare);

        string devA = Path.Combine(_sandboxDir, "devEdgeA");
        string devB = Path.Combine(_sandboxDir, "devEdgeB");

        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devA, "Projects", "Beta"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devB, "Projects", "Beta"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devA, "Projects", "Gamma"));
        await CreateLocalRepoWithInitialCommitAsync(Path.Combine(devB, "Projects", "Gamma"));

        (VaultRepository vaultA, _, _) = await CreateDeviceAsync("dev-a", "PC-A", devA, "vaultEdgeA", remoteVaultBare);
        (VaultRepository vaultB, SyncEngine engineB, _) = await CreateDeviceAsync("dev-b", "PC-B", devB, "vaultEdgeB", remoteVaultBare);

        // 1. 未初始化（PendingInit）工程迁移 + 目标路径已存在冲突保护。
        ManagedProjectEntry beta = await vaultA.RegisterProjectAsync("Projects/Beta");
        ManagedProjectEntry gamma = await vaultA.RegisterProjectAsync("Projects/Gamma");
        await vaultB.FetchVaultAsync();

        // 设备 A 迁移未初始化的 Beta -> Tools/Beta；设备 B 同步前在 Tools/Beta 放一个冲突目录。
        Assert.True((await vaultA.MoveProjectAsync(beta.Id, "Tools/Beta")).Succeeded);
        string conflictDirB = Path.Combine(devB, "Tools", "Beta");
        Directory.CreateDirectory(conflictDirB);
        await File.WriteAllTextAsync(Path.Combine(conflictDirB, "keep.txt"), "do-not-overwrite", Utf8NoBom);

        await vaultB.FetchVaultAsync();
        ManagedProjectEntry betaOnB = await vaultB.ResolveRegisteredProjectAsync(beta.Id);
        FourWayStatus conflictStatus = await vaultB.InspectFourWayStatusAsync(betaOnB, fetchRemotes: false);
        Assert.Equal(SyncHealth.PendingRelocation, conflictStatus.Health);
        Assert.True(conflictStatus.Relocation.HasConflict);
        Assert.Equal(SyncOutcome.Blocked, (await engineB.PullProjectAsync(beta.Id)).Outcome);
        Assert.Equal("do-not-overwrite", await File.ReadAllTextAsync(Path.Combine(conflictDirB, "keep.txt"), Utf8NoBom));

        // 清理冲突目录后，设备 B 再次 Pull 应平滑搬迁未初始化的 Beta 并返回 Relocated（不报错）。
        Directory.Delete(conflictDirB, recursive: true);
        SyncOperationResult relocatedPending = await engineB.PullProjectAsync(beta.Id);
        Assert.Equal(SyncOutcome.Relocated, relocatedPending.Outcome);
        Assert.True(Directory.Exists(Path.Combine(devB, "Tools", "Beta")));
        Assert.False(Directory.Exists(Path.Combine(devB, "Projects", "Beta")));

        // 2. 双机离线并发迁移同一工程 Gamma：较晚迁移胜出（LWW），落败机同步后自动跟迁。
        Assert.True((await vaultA.MoveProjectAsync(gamma.Id, "GroupA/Gamma", pushMetaIfSynced: false)).Succeeded);
        await Task.Delay(50);
        Assert.True((await vaultB.MoveProjectAsync(gamma.Id, "GroupB/Gamma", pushMetaIfSynced: true)).Succeeded);

        await vaultA.FetchVaultAsync();
        ManagedProjectEntry gammaOnA = await vaultA.ResolveRegisteredProjectAsync(gamma.Id);
        Assert.Equal("GroupB/Gamma", gammaOnA.RelPath);
        FourWayStatus statusGammaA = await vaultA.InspectFourWayStatusAsync(gammaOnA, fetchRemotes: false);
        Assert.Equal(SyncHealth.PendingRelocation, statusGammaA.Health);
        Assert.Equal("GroupA/Gamma", statusGammaA.Relocation.SourceRelPath);

        SyncEngine engineA = new(
            new LocalConfig
            {
                DeviceId = "dev-a",
                DeviceName = "PC-A",
                DevRoot = devA,
                VaultPath = vaultA.Paths.VaultRoot,
                VaultRemote = remoteVaultBare,
                Mode = VaultMode.Synced,
            },
            _git,
            vaultA);
        SyncOperationResult relocateLoserA = await engineA.SyncProjectAsync(gamma.Id);
        Assert.Equal(SyncOutcome.Relocated, relocateLoserA.Outcome);
        Assert.True(Directory.Exists(Path.Combine(devA, "GroupB", "Gamma")));
        Assert.False(Directory.Exists(Path.Combine(devA, "GroupA", "Gamma")));
    }

    [Fact]
    public async Task UnbornZeroCommitRepo_FullLifecycle_CrossDeviceSync_FirstCommitPushGuardAndAutoAlign()
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, "remote-vault-unborn.git");
        string emptyCodeBare = Path.Combine(_sandboxDir, "empty-code-remote.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(emptyCodeBare);

        string devA = Path.Combine(_sandboxDir, "devUnbornA");
        string devB = Path.Combine(_sandboxDir, "devUnbornB");
        string repoA = Path.Combine(devA, "Projects", "NewApp");
        string repoB = Path.Combine(devB, "Projects", "NewApp");

        // 设备 A 与设备 B 均新建 0 提交仓库，并刻意使用不同的默认分支名（master vs main）且指向同一个空远端。
        await InitEmptyUnbornRepoAsync(repoA, "master", emptyCodeBare);
        await InitEmptyUnbornRepoAsync(repoB, "main", emptyCodeBare);
        await File.WriteAllTextAsync(Path.Combine(repoA, "draft-spec.txt"), "uncommitted planning draft", Utf8NoBom);

        (VaultRepository vaultA, SyncEngine engineA, _) = await CreateDeviceAsync("dev-a", "PC-A", devA, "vaultUnbornA", remoteVaultBare);
        (VaultRepository vaultB, SyncEngine engineB, _) = await CreateDeviceAsync("dev-b", "PC-B", devB, "vaultUnbornB", remoteVaultBare);

        // 1. 纳管与初始化零提交工程：必须保留 origin URL 且创建 IsUnborn=true、CommitTimeUtc=null 的锚点。
        ManagedProjectEntry entryA = await vaultA.RegisterProjectAsync("Projects/NewApp");
        Assert.Equal(emptyCodeBare, entryA.RepoUrl);

        (string wtA, ProjectManifest manifestA) = await vaultA.InitializeProjectSpaceAsync(entryA.Id);
        Assert.NotNull(manifestA.Anchor);
        Assert.True(manifestA.Anchor!.IsUnborn);
        Assert.Equal("master", manifestA.Anchor.Branch);
        Assert.Equal(string.Empty, manifestA.Anchor.CommitSha);
        Assert.Null(manifestA.Anchor.CommitTimeUtc);

        // 2. 零提交阶段存在未提交草稿文件时仍可正常推送上下文（豁免脏区阻断）。
        await File.WriteAllTextAsync(Path.Combine(wtA, ContextSpaceLayout.NOTES_DIR_NAME, "architecture.md"), "# Initial Design\n", Utf8NoBom);
        SyncOperationResult pushUnbornA = await engineA.PushProjectAsync(entryA.Id);
        Assert.Equal(SyncOutcome.Pushed, pushUnbornA.Outcome);

        // 3. 设备 B（不同默认分支 main，也有未提交草稿）可无阻断拉取零提交上下文。
        await File.WriteAllTextAsync(Path.Combine(repoB, "local-idea.txt"), "draft on B", Utf8NoBom);
        await vaultB.FetchVaultAsync();
        SyncOperationResult pullUnbornB = await engineB.PullProjectAsync(entryA.Id);
        Assert.Equal(SyncOutcome.Pulled, pullUnbornB.Outcome);
        string wtB = vaultB.Paths.GetProjectWorktreePath(entryA.Id);
        Assert.Equal("# Initial Design\n", await File.ReadAllTextAsync(Path.Combine(wtB, ContextSpaceLayout.NOTES_DIR_NAME, "architecture.md"), Utf8NoBom));

        // 4. 设备 A 做出首次提交但尚未 git push -u：必须触发未推拦截，授权 PushCodeRepo=true 时自动 git push -u origin master 并升级锚点。
        (await _git.RunAsync(["-C", repoA, "add", "draft-spec.txt"])).EnsureSuccess("add first file");
        (await _git.RunAsync([
            "-C", repoA,
            "-c", "user.name=DevA",
            "-c", "user.email=a@local",
            "commit", "-m", "feat: initial commit",
        ])).EnsureSuccess("first commit");

        SyncOperationResult blockedFirstCommit = await engineA.PushProjectAsync(entryA.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedFirstCommit.Outcome);

        SyncOperationResult pushedFirstCommit = await engineA.PushProjectAsync(entryA.Id, new PushOptions
        {
            PushCodeRepo = true,
        });
        Assert.Equal(SyncOutcome.Pushed, pushedFirstCommit.Outcome);

        ProjectManifest? upgradedManifest = await ContextSpaceLayout.LoadManifestAsync(wtA);
        Assert.NotNull(upgradedManifest?.Anchor);
        Assert.False(upgradedManifest!.Anchor!.IsUnborn);
        Assert.False(string.IsNullOrWhiteSpace(upgradedManifest.Anchor.CommitSha));
        Assert.NotNull(upgradedManifest.Anchor.CommitTimeUtc);

        // 5. 设备 B 仍处于零提交状态：有未提交草稿文件时必须阻断（DirtyConflict），清理草稿后 Pull 自动检出跟踪远端首个提交并对齐。
        ManagedProjectEntry entryB = await vaultB.ResolveRegisteredProjectAsync(entryA.Id);
        FourWayStatus dirtyConflictB = await vaultB.InspectFourWayStatusAsync(entryB, fetchRemotes: true);
        Assert.Equal(SyncHealth.DirtyConflict, dirtyConflictB.Health);

        File.Delete(Path.Combine(repoB, "local-idea.txt"));
        SyncOperationResult alignedPullB = await engineB.PullProjectAsync(entryA.Id);
        Assert.Equal(SyncOutcome.Pulled, alignedPullB.Outcome);
        Assert.True(File.Exists(Path.Combine(repoB, "draft-spec.txt")));
        Assert.Equal(SyncHealth.Aligned, (await vaultB.InspectFourWayStatusAsync(entryB, fetchRemotes: false)).Health);
    }

    private async Task<(VaultRepository Vault, SyncEngine Engine, CrossPlatformKeyStore KeyStore)> CreateDeviceAsync(
        string deviceId,
        string deviceName,
        string devRoot,
        string vaultFolderName,
        string remoteVaultBare)
    {
        Directory.CreateDirectory(devRoot);
        LocalConfig config = new()
        {
            DeviceId = deviceId,
            DeviceName = deviceName,
            DevRoot = devRoot,
            VaultPath = Path.Combine(_sandboxDir, vaultFolderName),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        LocalizationService loc = new(LocalizationService.ZH_CN);
        RepoInspector inspector = new(_git, loc);
        VaultRepository vault = new(config, _git, inspector, loc);
        await vault.InitializeVaultAsync();

        CrossPlatformKeyStore keyStore = new(config.VaultPath, forceFileFallback: true, localization: loc);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, loc);
        SyncEngine engine = new(config, _git, vault, inspector, new SecretLeakScanner(), secretHook, loc);
        return (vault, engine, keyStore);
    }

    private async Task InitBareRepoAsync(string path)
    {
        Directory.CreateDirectory(path);
        (await _git.RunAsync(["init", "--bare", path])).EnsureSuccess("init bare");
    }

    private async Task InitEmptyUnbornRepoAsync(string path, string branch, string remoteBare)
    {
        Directory.CreateDirectory(path);
        (await _git.RunAsync(["init", "-b", branch, path])).EnsureSuccess("init unborn repo");
        (await _git.RunAsync(["-C", path, "remote", "add", "origin", remoteBare])).EnsureSuccess("add origin");
    }

    private async Task CreateLocalRepoWithInitialCommitAsync(string path)
    {
        Directory.CreateDirectory(path);
        (await _git.RunAsync(["init", "-b", "main", path])).EnsureSuccess("init repo");
        await File.WriteAllTextAsync(Path.Combine(path, "README.md"), "# Demo\n", Utf8NoBom);
        (await _git.RunAsync(["-C", path, "add", "."])).EnsureSuccess("add");
        (await _git.RunAsync([
            "-C", path,
            "-c", "user.name=Test",
            "-c", "user.email=test@local",
            "commit", "-m", "init",
        ])).EnsureSuccess("commit");
    }

    private async Task CreatePushedRepoAsync(string path, string remoteBare)
    {
        await CreateLocalRepoWithInitialCommitAsync(path);
        (await _git.RunAsync(["-C", path, "remote", "add", "origin", remoteBare])).EnsureSuccess("add origin");
        (await _git.RunAsync(["-C", path, "push", "-u", "origin", "main"])).EnsureSuccess("push init");
    }

    private async Task CloneRepoAsync(string remoteBare, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!); // SAFE: 临时目录必有父级。
        (await _git.RunAsync(["clone", remoteBare, targetPath])).EnsureSuccess("clone");
    }

    public void Dispose()
    {
        if (!Directory.Exists(_sandboxDir))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(_sandboxDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (IOException)
            {
            }
        }

        try
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
