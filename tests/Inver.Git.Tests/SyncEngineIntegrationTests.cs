using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Security;
using Inver.Core.Sync;
using Inver.Git;
using Inver.Security;
using Xunit;

namespace Inver.Git.Tests;

public sealed class SyncEngineIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly KdfParameters FastTestKdf = new()
    {
        MemoryKiB = 8192,
        Iterations = 1,
        Parallelism = 1,
    };

    private readonly string _sandboxDir;
    private readonly GitCommandRunner _git;

    public SyncEngineIntegrationTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-sync-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
        _git = new GitCommandRunner();
    }

    [Fact]
    public async Task PushGuards_BlockDirtyUnpushedStaleAndLeaks_AndAllowDocsOnlyPush()
    {
        (VaultRepository vault, SyncEngine engine, string repoPath, ManagedProjectEntry project, string wtPath) =
            await CreateSingleDeviceSyncedSetupAsync("guards");

        // 1. 代码一行未改，仅更新笔记应正常放行推送。
        string notePath = Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "research.md");
        await File.WriteAllTextAsync(notePath, "# 仅做架构调研\n", Utf8NoBom);
        SyncOperationResult docsOnlyRes = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, docsOnlyRes.Outcome);

        // 2. 笔记中写入疑似明文密钥必须硬阻断并报告打码命中。
        string fakeToken = "ghp_" + new string('Z', 36);
        await File.WriteAllTextAsync(notePath, $"泄漏测试: {fakeToken}\n", Utf8NoBom);
        SyncOperationResult leakRes = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, leakRes.Outcome);
        Assert.NotEmpty(leakRes.LeakFindings);
        await File.WriteAllTextAsync(notePath, "# 清理泄漏后的正常笔记\n", Utf8NoBom);

        // 3. 存在归属已关闭阶段的过期活跃证据时必须拦截提醒。
        ProjectManifest manifest = (await ContextSpaceLayout.LoadManifestAsync(wtPath))!; // SAFE: 已完成初始化必存在 manifest。
        manifest.Phases.Add(new PhaseEntry
        {
            Id = "phase-old",
            Title = "历史阶段",
            Status = PhaseStatus.Completed,
        });
        manifest.Evidence.Add(new EvidenceEntry
        {
            Path = "evidence/stale.log",
            PhaseId = "phase-old",
            Purpose = "过期验证日志",
        });
        await ContextSpaceLayout.SaveManifestAsync(wtPath, manifest);

        SyncOperationResult staleRes = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, staleRes.Outcome);
        Assert.Contains("活跃证据", staleRes.Message, StringComparison.Ordinal);

        // 清理过期台账后恢复正常。
        manifest.Evidence.Clear();
        await ContextSpaceLayout.SaveManifestAsync(wtPath, manifest);

        // 4. 代码存在未 commit 改动默认阻断；显式 AllowDirty 放行并标记 anchor.Dirty=true。
        await File.WriteAllTextAsync(Path.Combine(repoPath, "wip.txt"), "unfinished", Utf8NoBom);
        SyncOperationResult dirtyBlocked = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, dirtyBlocked.Outcome);

        SyncOperationResult dirtyAllowed = await engine.PushProjectAsync(project.Id, new PushOptions
        {
            AllowDirty = true,
        });
        Assert.Equal(SyncOutcome.Pushed, dirtyAllowed.Outcome);
        ProjectManifest afterDirty = (await ContextSpaceLayout.LoadManifestAsync(wtPath))!; // SAFE: manifest 必存在。
        Assert.True(afterDirty.Anchor?.Dirty);

        // 5. 代码已 commit 但未 push：默认阻断；显式 PushCodeRepo=true 自动代推代码后再推上下文。
        (await _git.RunAsync(["-C", repoPath, "add", "wip.txt"])).EnsureSuccess("暂存 wip");
        (await _git.RunAsync([
            "-C", repoPath,
            "-c", "user.name=DevA",
            "-c", "user.email=a@local",
            "commit", "-m", "feat: commit wip",
        ])).EnsureSuccess("提交 wip");

        SyncOperationResult unpushedBlocked = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, unpushedBlocked.Outcome);

        SyncOperationResult withCodePush = await engine.PushProjectAsync(project.Id, new PushOptions
        {
            PushCodeRepo = true,
        });
        Assert.Equal(SyncOutcome.Pushed, withCodePush.Outcome);

        FourWayStatus finalStatus = await vault.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Equal(SyncHealth.Aligned, finalStatus.Health);
    }

    [Fact]
    public async Task EndToEnd_PullAlignsCodeAndMaterializesEncryptedSecretsOnSecondDevice()
    {
        (VaultRepository vaultA, SyncEngine engineA, string repoA, string wtA,
         VaultRepository vaultB, SyncEngine engineB, string repoB,
         ManagedProjectEntry project,
         CrossPlatformKeyStore keyStoreA, CrossPlatformKeyStore keyStoreB) =
            await CreateTwoDeviceSetupAsync("e2ee");

        // 设备 A 启用加密并添加加密凭据，再提交新代码并推送。
        VaultMeta metaA = await vaultA.LoadVaultMetaAsync();
        VaultKeyCreationResult createdKeys = VaultKeyService.InitializeEncryption(metaA, "shared-pass-2026", FastTestKdf);
        await keyStoreA.SaveVdkAsync(createdKeys.UpdatedMeta.VaultId, createdKeys.RawVdk);
        await vaultA.SaveVaultMetaAsync(createdKeys.UpdatedMeta, "启用加密", pushMetaIfSynced: true);

        _ = await ProjectSecretManager.AddOrUpdateAsync(
            wtA,
            project.Id,
            "api/gemini.txt",
            Encoding.UTF8.GetBytes("gemini-real-key-424242"),
            createdKeys.RawVdk);

        await CommitAndPushCodeAsync(repoA, "app.cs", "// v2\n", "feat: v2");
        SyncOperationResult pushA = await engineA.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, pushA.Outcome);

        // 设备 B 拉取 meta 并用同一主口令解锁入本地密钥存储。
        await vaultB.FetchVaultAsync();
        VaultMeta metaB = await vaultB.LoadVaultMetaAsync();
        byte[] vdkB = VaultKeyService.UnlockWithPassphrase(metaB, "shared-pass-2026");
        await keyStoreB.SaveVdkAsync(metaB.VaultId, vdkB);

        // 设备 B 执行 Pull：应同步快进代码仓、同步上下文并静默解密明文凭据。
        SyncOperationResult pullB = await engineB.PullProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pulled, pullB.Outcome);
        Assert.True(File.Exists(Path.Combine(repoB, "app.cs")));
        Assert.NotNull(pullB.SecretHookResult);
        Assert.True(pullB.SecretHookResult.Executed);
        Assert.Equal(1, pullB.SecretHookResult.MaterializedCount);

        string wtB = vaultB.Paths.GetProjectWorktreePath(project.Id);
        string decryptedPathB = ContextSpaceLayout.ResolveSafePath(wtB, "secrets-plain/api/gemini.txt");
        Assert.Equal("gemini-real-key-424242", await File.ReadAllTextAsync(decryptedPathB, Utf8NoBom));
    }

    [Fact]
    public async Task SyncAlert_RoundTrip_DeviceBRecordsMissingPush_And_DeviceAAutoResolvesAfterPushingCode()
    {
        (VaultRepository vaultA, SyncEngine engineA, string repoA, string wtA,
         _, SyncEngine engineB, _,
         ManagedProjectEntry project, _, _) =
            await CreateTwoDeviceSetupAsync("alert-loop");

        // 模拟设备 A 提交代码但忘 push，且把更新后的锚点推上了基准远端。
        await CommitCodeOnlyAsync(repoA, "unpushed.cs", "// forgot push\n", "feat: forgot push");
        RepoInspector inspector = new(_git);
        RepoGitState repoStateA = await inspector.InspectAsync(repoA);
        ProjectManifest manifestA = (await ContextSpaceLayout.LoadManifestAsync(wtA))!; // SAFE: manifest 必存在。
        manifestA.Anchor = RepoInspector.BuildAnchor(repoStateA, "dev-a", "Desktop-A");
        await ContextSpaceLayout.SaveManifestAsync(wtA, manifestA);
        await vaultA.CommitProjectContextAsync(project.Id, "模拟源机未推代码却推了上下文", pushIfSynced: true);

        // 1. 设备 B 拉取必须命中 MissingAnchor 阻断。
        SyncOperationResult blockedB = await engineB.PullProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedB.Outcome);
        Assert.Equal(SyncHealth.MissingAnchor, blockedB.Health);

        // 2. 设备 B 写入跨机 Sync Alert 记账并推送到基准远端。
        SyncOperationResult alertRecorded = await engineB.RecordSyncAlertAsync(
            project.Id,
            SyncAlertKind.MissingAnchorCommit,
            "请回到 Desktop-A 补推 unpushed.cs");
        Assert.Equal(SyncOutcome.AlertRecorded, alertRecorded.Outcome);

        // 3. 回到设备 A：探测（尚未拉取工作树）即命中 AlertIntercepted；未补推前 Push 被拦。
        FourWayStatus prePullAlertA = await vaultA.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Equal(SyncHealth.AlertIntercepted, prePullAlertA.Health);
        Assert.Single(prePullAlertA.ActiveAlertsForThisDevice);

        SyncOperationResult interceptedA = await engineA.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, interceptedA.Outcome);

        // 4. 设备 A 补推代码后，若同时存在明文泄漏被内容护栏阻断，绝不能提前落盘把告警标为已解决。
        (await _git.RunAsync(["-C", repoA, "push"])).EnsureSuccess("设备 A 补推代码");
        string leakNote = Path.Combine(wtA, ContextSpaceLayout.NOTES_DIR_NAME, "temp-leak.md");
        await File.WriteAllTextAsync(leakNote, "token=ghp_" + new string('X', 36) + "\n", Utf8NoBom);
        SyncOperationResult blockedByLeak = await engineA.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedByLeak.Outcome);
        FourWayStatus stillAlerted = await vaultA.InspectFourWayStatusAsync(project, fetchRemotes: false);
        Assert.Single(stillAlerted.ActiveAlertsForThisDevice);
        File.Delete(leakNote);

        // 清理泄漏后再次 Push：自动快进告警提交并消警成功！
        SyncOperationResult resolvedPushA = await engineA.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, resolvedPushA.Outcome);
        Assert.Single(resolvedPushA.ResolvedAlertIds);

        // 5. 切回设备 B 拉取：代码与上下文全部对齐且告警已消警！
        SyncOperationResult finalPullB = await engineB.PullProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pulled, finalPullB.Outcome);
        FourWayStatus finalStatusA = await vaultA.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Empty(finalStatusA.AllUnresolvedAlerts);
        Assert.Equal(SyncHealth.Aligned, finalStatusA.Health);
    }

    [Fact]
    public async Task ContextThreeWayConflict_ExtractsBaseOursTheirs_And_ResolvesWithMergedContent()
    {
        (_, SyncEngine engineA, _, string wtA,
         VaultRepository vaultB, SyncEngine engineB, _,
         ManagedProjectEntry project, _, _) =
            await CreateTwoDeviceSetupAsync("conflict");

        string wtB = await vaultB.EnsureProjectWorktreeAsync(project);

        // 设备 A 与设备 B 离线同时改写 STATE.md 的同一内容制造真实行级冲突。
        string stateA = Path.Combine(wtA, ContextSpaceLayout.STATE_FILE_NAME);
        string stateB = Path.Combine(wtB, ContextSpaceLayout.STATE_FILE_NAME);

        await File.WriteAllTextAsync(stateA, "# Demo\n当前目标：设备 A 方案\n", Utf8NoBom);
        SyncOperationResult pushA = await engineA.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, pushA.Outcome);

        await File.WriteAllTextAsync(stateB, "# Demo\n当前目标：设备 B 方案\n", Utf8NoBom);

        SyncOperationResult conflictPull = await engineB.PullProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Conflict, conflictPull.Outcome);
        Assert.Equal(SyncHealth.ContextConflict, conflictPull.Health);
        Assert.Single(conflictPull.ConflictFiles);

        ContextConflictFile conflictFile = conflictPull.ConflictFiles[0];
        Assert.Equal(ContextSpaceLayout.STATE_FILE_NAME, conflictFile.RelativePath);
        Assert.NotNull(conflictFile.BaseContent);
        Assert.Contains("设备 B 方案", conflictFile.OursContent, StringComparison.Ordinal);
        Assert.Contains("设备 A 方案", conflictFile.TheirsContent, StringComparison.Ordinal);

        // 合并稿若包含疑似明文密钥，必须在写盘和提交历史之前硬拦截。
        SyncOperationResult leakBlocked = await engineB.ResolveConflictFileAsync(
            project.Id,
            ContextSpaceLayout.STATE_FILE_NAME,
            ConflictResolutionStrategy.UseMergedContent,
            "# Demo\nkey=ghp_" + new string('Q', 36) + "\n");
        Assert.Equal(SyncOutcome.Blocked, leakBlocked.Outcome);
        Assert.NotEmpty(leakBlocked.LeakFindings);

        // 模拟人工或 Agent 生成干净语义合并稿后提交解决。
        SyncOperationResult resolved = await engineB.ResolveConflictFileAsync(
            project.Id,
            ContextSpaceLayout.STATE_FILE_NAME,
            ConflictResolutionStrategy.UseMergedContent,
            "# Demo\n当前目标：合并设备 A 与设备 B 方案\n");
        Assert.Equal(SyncOutcome.Merged, resolved.Outcome);

        SyncOperationResult pushMerged = await engineB.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, pushMerged.Outcome);
    }

    [Fact]
    public async Task Push_LeakExemptionAndLocalOnlyQuarantineAndDemoteStaleEvidence_WorkEndToEnd()
    {
        (VaultRepository vault, SyncEngine engine, _, ManagedProjectEntry project, string wtPath) =
            await CreateSingleDeviceSyncedSetupAsync("leak-gov");

        string docPath = Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "oauth-sample.md");
        string localOnlyPath = Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "local-root.txt");
        await File.WriteAllTextAsync(docPath, "api_key = \"a9F2kL8mQp3Rz7Vx1Yb4Nw6C\"\n", Utf8NoBom);
        await File.WriteAllTextAsync(localOnlyPath, "access_token = \"z8M1nB4vC7xK2jL9pQ5wR3tY\"\n", Utf8NoBom);

        // 1. 初次推送应拦截并附带两个具体文件的明细与指纹。
        SyncOperationResult blocked = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blocked.Outcome);
        Assert.Equal(2, blocked.LeakFindings.Count);

        SecretLeakFinding docFinding = blocked.LeakFindings.Single(f => f.RelativePath == "notes/oauth-sample.md");
        int approvedCount = await engine.ApproveLeakExemptionsAsync(
            project.Id,
            [LeakExemptionMatcher.CreateFindingExemption(docFinding, "Desktop-A", "测试文档示例")]);
        Assert.Equal(1, approvedCount);

        // 2. 将另一个真机密标记为本地跳过机密：自动迁至 secrets-local/ 且移出跟踪区。
        LocalOnlySkipEntry skipEntry = await engine.QuarantineFileAsLocalOnlySkipAsync(
            project.Id,
            "notes/local-root.txt",
            "仅限本机存放");
        Assert.False(File.Exists(localOnlyPath));
        Assert.True(File.Exists(skipEntry.LocalFilePath));
        Assert.Contains(ContextSpaceLayout.SECRETS_LOCAL_DIR_NAME, skipEntry.LocalFilePath, StringComparison.OrdinalIgnoreCase);

        // 3. 再次推送应顺利成功，且远端分支绝不含 local-root.txt，但包含跨机同步的 LeakExemption。
        SyncOperationResult pushed = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, pushed.Outcome);

        GitCommandResult lsTree = await _git.RunAsync(["--git-dir", vault.Paths.BareRepoPath, "ls-tree", "-r", "--name-only", project.Branch]);
        Assert.True(lsTree.IsSuccess);
        Assert.Contains("notes/oauth-sample.md", lsTree.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("local-root.txt", lsTree.StandardOutput, StringComparison.Ordinal);

        // 4. 校验过期证据一键降级。
        ProjectManifest? manifest = await ContextSpaceLayout.LoadManifestAsync(wtPath);
        Assert.NotNull(manifest);
        Assert.Single(manifest.LeakExemptions);
        manifest.Phases.Add(new PhaseEntry
        {
            Id = "phase-done",
            Title = "Done",
            Status = PhaseStatus.Completed,
        });
        string staleEvidenceFile = Path.Combine(wtPath, ContextSpaceLayout.EVIDENCE_DIR_NAME, "old-log.txt");
        await File.WriteAllTextAsync(staleEvidenceFile, "ok\n", Utf8NoBom);
        manifest.Evidence.Add(new EvidenceEntry
        {
            Path = "evidence/old-log.txt",
            PhaseId = "phase-done",
            Purpose = "old check",
            AddedAtUtc = DateTimeOffset.UtcNow,
        });
        await ContextSpaceLayout.SaveManifestAsync(wtPath, manifest);

        SyncOperationResult staleBlocked = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, staleBlocked.Outcome);

        int demoted = await engine.DemoteAllStaleEvidenceAsync(project.Id);
        Assert.Equal(1, demoted);
        Assert.False(File.Exists(staleEvidenceFile));
        Assert.True(File.Exists(Path.Combine(wtPath, ContextSpaceLayout.SCRATCH_DIR_NAME, "old-log.txt")));

        SyncOperationResult afterDemote = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, afterDemote.Outcome);
    }

    [Fact]
    public async Task PushProject_KnownSecretSourceAttribution_And_WatchExclusionsRoundTrip()
    {
        (_, SyncEngine engine, _, ManagedProjectEntry project, string wtPath) =
            await CreateSingleDeviceSyncedSetupAsync("known-secret-watch");

        // 写入一份两行裸文本凭据（首行为公开账号名，次行为真实密码），两行默认都纳入监控。
        byte[] vdk = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SecretEnvelope.VDK_BYTE_LENGTH);
        string twoLineSecret = "public_account_name\nreal_pass_x9K2\n";
        _ = await ProjectSecretManager.AddOrUpdateAsync(
            wtPath,
            project.Id,
            "sankaku-creds",
            Encoding.UTF8.GetBytes(twoLineSecret),
            vdk);

        IReadOnlyList<SecretLeakCandidate> candidates = ProjectSecretManager.InspectSecretCandidates(twoLineSecret);
        Assert.Equal(2, candidates.Count);

        string researchDoc = Path.Combine(wtPath, ContextSpaceLayout.NOTES_DIR_NAME, "research.md");
        await File.WriteAllTextAsync(researchDoc, "账号示例：public_account_name\n", Utf8NoBom);

        SyncOperationResult blockedFirst = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedFirst.Outcome);
        Assert.Contains(
            blockedFirst.LeakFindings,
            f => f.RuleName == SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE
                && f.SourceSecretName == "sankaku-creds");

        // 将第一行标为非敏感（排除监控）后，manifest 中只保存哈希且推送放行。
        int excludedCount = await engine.UpdateSecretWatchExclusionsAsync(
            project.Id,
            "sankaku-creds",
            [.. candidates.Select(c => c.MatchSha256)],
            [candidates[0]]);
        Assert.Equal(1, excludedCount);

        string manifestRaw = await File.ReadAllTextAsync(Path.Combine(wtPath, ContextSpaceLayout.MANIFEST_FILE_NAME), Utf8NoBom);
        Assert.DoesNotContain("public_account_name", manifestRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("real_pass_x9K2", manifestRaw, StringComparison.Ordinal);

        SyncOperationResult pushedAfterExclude = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Pushed, pushedAfterExclude.Outcome);

        // 同一份凭据的第二行真实密码若出现在文档中，依然被准确拦截并标明来源凭据。
        await File.WriteAllTextAsync(researchDoc, "账号示例：public_account_name\n误贴密码：real_pass_x9K2\n", Utf8NoBom);
        SyncOperationResult blockedSecondLine = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedSecondLine.Outcome);
        Assert.Single(blockedSecondLine.LeakFindings);
        Assert.Equal("sankaku-creds", blockedSecondLine.LeakFindings[0].SourceSecretName);

        // 移除第二行后重新启用第一行监控，推送应再次被拦截。
        await File.WriteAllTextAsync(researchDoc, "账号示例：public_account_name\n", Utf8NoBom);
        _ = await engine.UpdateSecretWatchExclusionsAsync(
            project.Id,
            "sankaku-creds",
            [.. candidates.Select(c => c.MatchSha256)],
            []);
        SyncOperationResult blockedAfterReenable = await engine.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedAfterReenable.Outcome);
        Assert.Single(blockedAfterReenable.LeakFindings);
        Assert.Equal("sankaku-creds", blockedAfterReenable.LeakFindings[0].SourceSecretName);
    }

    [Fact]
    public async Task BranchSwitchPush_AllowsControlledAnchorUpdate_And_SafelyPublishesBranchTrackingMain()
    {
        (VaultRepository vaultA, SyncEngine engineA, string repoA, string wtA,
         VaultRepository vaultB, SyncEngine engineB, string repoB,
         ManagedProjectEntry project, _, _) =
            await CreateTwoDeviceSetupAsync("branch-switch");

        // 1. 在设备 B 先切到新分支并显式跟踪 origin/main（模拟上游是主分支的场景），且主分支同时前进 1 个提交。
        (await _git.RunAsync(["-C", repoB, "checkout", "-b", "feat/work", "--track", "origin/main"]))
            .EnsureSuccess("基于 origin/main 创建跟踪分支");
        await CommitAndPushCodeAsync(repoA, "main-only.txt", "main update\n", "chore: advance main");
        await CommitCodeOnlyAsync(repoB, "feat.txt", "work in progress\n", "feat: branch commit");

        // 先让设备 B 检出上下文工作树并完成同步基线。
        SyncOperationResult pullBlocked = await engineB.PullProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, pullBlocked.Outcome);
        Assert.Equal(SyncHealth.BranchMismatch, pullBlocked.Health);

        // 仅拉取上下文（--skip-code --allow-branch-switch）：不动代码分支，成功挂载/拉取工作树。
        SyncOperationResult contextOnlyPull = await engineB.PullProjectAsync(project.Id, new PullOptions
        {
            SkipCodePull = true,
            AllowBranchMismatch = true,
        });
        Assert.True(contextOnlyPull.IsSuccess);
        Assert.Equal(SyncHealth.BranchMismatch, contextOnlyPull.Health);

        // 探测状态：异名上游不应误判为 RepoDiverged，且记录 UpstreamTracksDifferentBranch=true。
        FourWayStatus statusB = await vaultB.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Equal(SyncHealth.BranchMismatch, statusB.Health);
        Assert.True(statusB.LocalRepo.UpstreamTracksDifferentBranch);
        Assert.False(statusB.LocalRepo.HasUpstream);
        Assert.Equal("origin/main", statusB.LocalRepo.UpstreamRef);
        Assert.True(statusB.LocalRepo.HasUnpushedHeadWithoutUpstream);

        string wtB = vaultB.Paths.GetProjectWorktreePath(project.Id);
        await File.WriteAllTextAsync(Path.Combine(wtB, ContextSpaceLayout.NOTES_DIR_NAME, "branch-note.md"), "# feat/work 进展\n", Utf8NoBom);

        // 2. 默认推送被 BranchMismatch 阻断。
        SyncOperationResult blockedDefault = await engineB.PushProjectAsync(project.Id);
        Assert.Equal(SyncOutcome.Blocked, blockedDefault.Outcome);
        Assert.Equal(SyncHealth.BranchMismatch, blockedDefault.Health);
        Assert.Contains("--allow-branch-switch", blockedDefault.NextStepHint ?? string.Empty, StringComparison.Ordinal);

        // 3. 仅放行分支切换、未授权推代码：必须停在未推代码护栏，且明确指出原上游为 origin/main。
        SyncOperationResult blockedUnpushed = await engineB.PushProjectAsync(project.Id, new PushOptions
        {
            AllowBranchSwitch = true,
        });
        Assert.Equal(SyncOutcome.Blocked, blockedUnpushed.Outcome);
        Assert.Equal(SyncHealth.NeedPush, blockedUnpushed.Health);
        Assert.Contains("origin/main", blockedUnpushed.Message, StringComparison.Ordinal);

        // 记录远端 origin/main 推送前 SHA，确保代推绝不会污染主分支。
        string mainShaBefore = (await _git.RunAsync(["-C", repoB, "rev-parse", "refs/remotes/origin/main"]))
            .StandardOutput.Trim();

        // 4. 授权切换锚点 + 代推代码：应执行 git push -u origin feat/work，更新锚点至 feat/work 并对齐。
        SyncOperationResult pushedB = await engineB.PushProjectAsync(project.Id, new PushOptions
        {
            AllowBranchSwitch = true,
            PushCodeRepo = true,
        });
        Assert.Equal(SyncOutcome.Pushed, pushedB.Outcome);
        Assert.Equal(SyncHealth.Aligned, pushedB.Health);

        string mainShaAfter = (await _git.RunAsync(["-C", repoB, "rev-parse", "refs/remotes/origin/main"]))
            .StandardOutput.Trim();
        Assert.Equal(mainShaBefore, mainShaAfter);

        FourWayStatus alignedB = await vaultB.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Equal(SyncHealth.Aligned, alignedB.Health);
        Assert.Equal("feat/work", alignedB.Context.Manifest?.Anchor?.Branch);
        Assert.True(alignedB.LocalRepo.HasUpstream);
        Assert.Equal("origin/feat/work", alignedB.LocalRepo.UpstreamRef);
        Assert.False(alignedB.LocalRepo.UpstreamTracksDifferentBranch);

        // 5. 验证 SyncProjectAsync 在远端上下文领先 + 分支不一致时：先无冲突合并上下文再切锚点并推送。
        await File.WriteAllTextAsync(Path.Combine(wtB, ContextSpaceLayout.NOTES_DIR_NAME, "from-b.md"), "# B 更新\n", Utf8NoBom);
        Assert.Equal(SyncOutcome.Pushed, (await engineB.PushProjectAsync(project.Id)).Outcome);

        // 设备 A 留在 main 并写入另一份独立笔记，执行 Sync(AllowBranchSwitch: true) 应自动先合并 B 的笔记再把锚点切回 main。
        await File.WriteAllTextAsync(Path.Combine(wtA, ContextSpaceLayout.NOTES_DIR_NAME, "from-a.md"), "# A 更新\n", Utf8NoBom);
        SyncOperationResult syncedA = await engineA.SyncProjectAsync(project.Id, new SyncOptions
        {
            Push = new PushOptions
            {
                AllowBranchSwitch = true,
            },
        });
        Assert.Equal(SyncOutcome.Merged, syncedA.Outcome);
        Assert.Equal(SyncHealth.Aligned, syncedA.Health);
        Assert.True(File.Exists(Path.Combine(wtA, ContextSpaceLayout.NOTES_DIR_NAME, "from-b.md")));

        FourWayStatus alignedA = await vaultA.InspectFourWayStatusAsync(project, fetchRemotes: true);
        Assert.Equal(SyncHealth.Aligned, alignedA.Health);
        Assert.Equal("main", alignedA.Context.Manifest?.Anchor?.Branch);
    }

    [Fact]
    public async Task BranchSwitchPush_StillBlocksRealSameBranchDivergence_And_DirtyWorktree()
    {
        (_, SyncEngine engineA, string repoA, _,
         _, SyncEngine engineB, string repoB,
         ManagedProjectEntry project, _, _) =
            await CreateTwoDeviceSetupAsync("branch-switch-guards");

        // 两台设备都基于同一新分支 feat/shared 建立同名上游并制造真实分叉（+1 / -1）。
        (await _git.RunAsync(["-C", repoA, "checkout", "-b", "feat/shared"])).EnsureSuccess("A 创建 feat/shared");
        await CommitCodeOnlyAsync(repoA, "shared-base.txt", "base\n", "feat: base");
        (await _git.RunAsync(["-C", repoA, "push", "-u", "origin", "feat/shared"])).EnsureSuccess("A 推送 feat/shared");

        (await _git.RunAsync(["-C", repoB, "fetch", "origin"])).EnsureSuccess("B 拉取远端");
        (await _git.RunAsync(["-C", repoB, "checkout", "-b", "feat/shared", "--track", "origin/feat/shared"]))
            .EnsureSuccess("B 检出同名跟踪分支");

        // A 推送 1 个新提交，B 本地也提交 1 个独立提交，此时锚点仍在 main。
        await CommitAndPushCodeAsync(repoA, "shared-a.txt", "from a\n", "feat: a");
        await CommitCodeOnlyAsync(repoB, "shared-b.txt", "from b\n", "feat: b");

        // 先仅拉取上下文让 B 挂载工作树（锚点仍在 main）。
        Assert.True((await engineB.PullProjectAsync(project.Id, new PullOptions
        {
            SkipCodePull = true,
            AllowBranchMismatch = true,
        })).IsSuccess);

        // 即使允许切换锚点分支，也绝不能绕过真实同分支代码分叉（RepoDiverged）。
        SyncOperationResult divergedBlocked = await engineB.PushProjectAsync(project.Id, new PushOptions
        {
            AllowBranchSwitch = true,
            PushCodeRepo = true,
        });
        Assert.Equal(SyncOutcome.Blocked, divergedBlocked.Outcome);
        Assert.Equal(SyncHealth.RepoDiverged, divergedBlocked.Health);

        // 切到干净新分支后制造未提交改动：放行分支切换后仍须命中脏工作区护栏。
        (await _git.RunAsync(["-C", repoB, "checkout", "-b", "feat/dirty", "origin/main"])).EnsureSuccess("切到干净新分支");
        await File.WriteAllTextAsync(Path.Combine(repoB, "dirty.txt"), "uncommitted\n", Utf8NoBom);

        SyncOperationResult dirtyBlocked = await engineB.PushProjectAsync(project.Id, new PushOptions
        {
            AllowBranchSwitch = true,
        });
        Assert.Equal(SyncOutcome.Blocked, dirtyBlocked.Outcome);
        Assert.Equal(SyncHealth.NeedPush, dirtyBlocked.Health);

        SyncOperationResult dirtyAllowed = await engineB.PushProjectAsync(project.Id, new PushOptions
        {
            AllowBranchSwitch = true,
            AllowDirty = true,
        });
        Assert.Equal(SyncOutcome.Pushed, dirtyAllowed.Outcome);
        Assert.Equal(SyncHealth.Aligned, dirtyAllowed.Health);
    }

    public void Dispose()
    {
        ForceDeleteDirectory(_sandboxDir);
    }

    private async Task<(VaultRepository Vault, SyncEngine Engine, string RepoPath, ManagedProjectEntry Project, string WorktreePath)>
        CreateSingleDeviceSyncedSetupAsync(string tag)
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, $"remote-vault-{tag}.git");
        string remoteRepoBare = Path.Combine(_sandboxDir, $"remote-repo-{tag}.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(remoteRepoBare);

        string devRoot = Path.Combine(_sandboxDir, $"dev-{tag}");
        string repoPath = Path.Combine(devRoot, "Projects", "Demo");
        await CreateRepoPushedToRemoteAsync(repoPath, remoteRepoBare);

        LocalConfig config = new()
        {
            DeviceId = "dev-a",
            DeviceName = "Desktop-A",
            DevRoot = devRoot,
            VaultPath = Path.Combine(_sandboxDir, $"vault-{tag}"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        LocalizationService loc = new(LocalizationService.ZH_CN);
        RepoInspector inspector = new(_git, loc);
        VaultRepository vault = new(config, _git, inspector, loc);
        await vault.InitializeVaultAsync();
        ManagedProjectEntry project = await vault.RegisterProjectAsync("Projects/Demo");
        (string wtPath, _) = await vault.InitializeProjectSpaceAsync(project.Id);

        CrossPlatformKeyStore keyStore = new(config.VaultPath, forceFileFallback: true, localization: loc);
        ProjectSecretManager secretHook = new(ct => vault.LoadVaultMetaAsync(ct), keyStore, loc);
        SyncEngine engine = new(
            config,
            _git,
            vault,
            repoInspector: inspector,
            leakScanner: new SecretLeakScanner(),
            secretSyncHook: secretHook,
            localization: loc);

        return (vault, engine, repoPath, project, wtPath);
    }

    private async Task<(
        VaultRepository VaultA,
        SyncEngine EngineA,
        string RepoA,
        string WorktreeA,
        VaultRepository VaultB,
        SyncEngine EngineB,
        string RepoB,
        ManagedProjectEntry Project,
        CrossPlatformKeyStore KeyStoreA,
        CrossPlatformKeyStore KeyStoreB)> CreateTwoDeviceSetupAsync(string tag)
    {
        string remoteVaultBare = Path.Combine(_sandboxDir, $"remote-vault-{tag}.git");
        string remoteRepoBare = Path.Combine(_sandboxDir, $"remote-repo-{tag}.git");
        await InitBareRepoAsync(remoteVaultBare);
        await InitBareRepoAsync(remoteRepoBare);

        string devRootA = Path.Combine(_sandboxDir, $"devA-{tag}");
        string devRootB = Path.Combine(_sandboxDir, $"devB-{tag}");
        string repoA = Path.Combine(devRootA, "Projects", "Demo");
        string repoB = Path.Combine(devRootB, "Projects", "Demo");

        await CreateRepoPushedToRemoteAsync(repoA, remoteRepoBare);
        await CloneRepoAsync(remoteRepoBare, repoB);

        LocalConfig configA = new()
        {
            DeviceId = "dev-a",
            DeviceName = "Desktop-A",
            DevRoot = devRootA,
            VaultPath = Path.Combine(_sandboxDir, $"vaultA-{tag}"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };
        LocalConfig configB = new()
        {
            DeviceId = "dev-b",
            DeviceName = "Laptop-B",
            DevRoot = devRootB,
            VaultPath = Path.Combine(_sandboxDir, $"vaultB-{tag}"),
            VaultRemote = remoteVaultBare,
            Mode = VaultMode.Synced,
        };

        LocalizationService loc = new(LocalizationService.ZH_CN);
        RepoInspector inspector = new(_git, loc);

        VaultRepository vaultA = new(configA, _git, inspector, loc);
        await vaultA.InitializeVaultAsync();
        ManagedProjectEntry project = await vaultA.RegisterProjectAsync("Projects/Demo");
        (string wtA, _) = await vaultA.InitializeProjectSpaceAsync(project.Id);

        VaultRepository vaultB = new(configB, _git, inspector, loc);
        await vaultB.InitializeVaultAsync();

        CrossPlatformKeyStore keyStoreA = new(configA.VaultPath, forceFileFallback: true, localization: loc);
        CrossPlatformKeyStore keyStoreB = new(configB.VaultPath, forceFileFallback: true, localization: loc);

        SyncEngine engineA = new(
            configA,
            _git,
            vaultA,
            repoInspector: inspector,
            leakScanner: new SecretLeakScanner(),
            secretSyncHook: new ProjectSecretManager(ct => vaultA.LoadVaultMetaAsync(ct), keyStoreA, loc),
            localization: loc);
        SyncEngine engineB = new(
            configB,
            _git,
            vaultB,
            repoInspector: inspector,
            leakScanner: new SecretLeakScanner(),
            secretSyncHook: new ProjectSecretManager(ct => vaultB.LoadVaultMetaAsync(ct), keyStoreB, loc),
            localization: loc);

        return (vaultA, engineA, repoA, wtA, vaultB, engineB, repoB, project, keyStoreA, keyStoreB);
    }

    private async Task InitBareRepoAsync(string barePath)
    {
        Directory.CreateDirectory(barePath);
        (await _git.RunAsync(["init", "--bare", "-b", "main", barePath])).EnsureSuccess("初始化临时裸仓");
    }

    private async Task CreateRepoPushedToRemoteAsync(string repoPath, string remoteBarePath)
    {
        Directory.CreateDirectory(repoPath);
        (await _git.RunAsync(["init", "-b", "main", repoPath])).EnsureSuccess("初始化仓库");
        await CommitCodeOnlyAsync(repoPath, "README.md", "# Demo\n", "chore: initial");
        (await _git.RunAsync(["-C", repoPath, "remote", "add", "origin", remoteBarePath])).EnsureSuccess("添加 origin");
        (await _git.RunAsync(["-C", repoPath, "push", "-u", "origin", "main"])).EnsureSuccess("推送初始分支");
    }

    private async Task CloneRepoAsync(string remoteBarePath, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!); // SAFE: 测试路径必含父目录。
        (await _git.RunAsync(["clone", remoteBarePath, targetPath])).EnsureSuccess("克隆仓库");
    }

    private async Task CommitCodeOnlyAsync(string repoPath, string fileName, string content, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(repoPath, fileName), content, Utf8NoBom);
        (await _git.RunAsync(["-C", repoPath, "add", fileName])).EnsureSuccess("暂存代码文件");
        (await _git.RunAsync([
            "-C", repoPath,
            "-c", "user.name=TestDev",
            "-c", "user.email=test@inver.local",
            "commit", "-m", message,
        ])).EnsureSuccess("提交代码文件");
    }

    private async Task CommitAndPushCodeAsync(string repoPath, string fileName, string content, string message)
    {
        await CommitCodeOnlyAsync(repoPath, fileName, content, message);
        (await _git.RunAsync(["-C", repoPath, "push"])).EnsureSuccess("推送代码文件");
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
