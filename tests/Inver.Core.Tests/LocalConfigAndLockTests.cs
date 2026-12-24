using Inver.Core.Concurrency;
using Inver.Core.Configuration;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Xunit;

namespace Inver.Core.Tests;

public sealed class LocalConfigAndLockTests : IDisposable
{
    private readonly string _tempDir;

    public LocalConfigAndLockTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "inver-core-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task LocalConfigStore_RoundTripsAllFieldsAtomically()
    {
        string configFile = Path.Combine(_tempDir, "nested", "config.json");
        LocalConfigStore store = new(configFile);
        Assert.False(store.Exists);

        LocalConfig expected = new()
        {
            DeviceId = "dev-01",
            DeviceName = "Desktop-Win",
            DevRoot = Path.Combine(_tempDir, "dev"),
            VaultPath = Path.Combine(_tempDir, "vault"),
            VaultRemote = "git@example.com:user/vault.git",
            Mode = VaultMode.Synced,
            DefaultAgent = AgentKind.ClaudeCode,
            AutoLaunchTui = AutoLaunchTuiMode.OnAttention,
            ScanMaxDepth = 5,
            EnabledProjects = ["demo-123456"],
        };

        await store.SaveAsync(expected);
        Assert.True(store.Exists);

        LocalConfig? loaded = await store.LoadAsync();
        Assert.NotNull(loaded);
        Assert.Equal(expected.DeviceId, loaded.DeviceId);
        Assert.Equal(expected.DeviceName, loaded.DeviceName);
        Assert.Equal(expected.VaultRemote, loaded.VaultRemote);
        Assert.Equal(VaultMode.Synced, loaded.Mode);
        Assert.Equal(AgentKind.ClaudeCode, loaded.DefaultAgent);
        Assert.Equal(AutoLaunchTuiMode.OnAttention, loaded.AutoLaunchTui);
        Assert.Equal(5, loaded.ScanMaxDepth);
        Assert.Equal(["demo-123456"], loaded.EnabledProjects);
    }

    [Fact]
    public async Task ProjectLock_BlocksConcurrentHolderUntilReleased()
    {
        string vaultDir = Path.Combine(_tempDir, "vault");

        await using (ProjectLock first = await ProjectLock.AcquireAsync(vaultDir, "demo-a1b2c3", TimeSpan.FromSeconds(2)))
        {
            Assert.True(File.Exists(first.LockFilePath));

            await Assert.ThrowsAsync<TimeoutException>(async () =>
            {
                await using ProjectLock _ = await ProjectLock.AcquireAsync(
                    vaultDir,
                    "demo-a1b2c3",
                    TimeSpan.FromMilliseconds(150));
            });
        }

        await using ProjectLock reacquired = await ProjectLock.AcquireAsync(vaultDir, "demo-a1b2c3", TimeSpan.FromSeconds(2));
        Assert.True(File.Exists(reacquired.LockFilePath));
    }

    [Fact]
    public async Task LocalConfigStore_LegacyJsonWithoutSyncOrTui_DeserializesWithSafeDefaults()
    {
        string configFile = Path.Combine(_tempDir, "legacy-config.json");
        await File.WriteAllTextAsync(configFile, """{"schemaVersion":1,"deviceId":"dev-old","deviceName":"OldBox"}""");

        LocalConfigStore store = new(configFile);
        LocalConfig? loaded = await store.LoadAsync();
        Assert.NotNull(loaded);
        Assert.Equal(AssistedRepoPushPolicy.Ask, loaded.Sync.AssistedRepoPush);
        Assert.Equal(DirtyWorktreePushPolicy.Ask, loaded.Sync.DirtyWorktreePush);
        Assert.Equal(StaleEvidencePolicy.Ask, loaded.Sync.StaleEvidence);
        Assert.Equal(BranchSwitchPushPolicy.Ask, loaded.Sync.BranchSwitchPush);
        Assert.True(loaded.Sync.AutoPullCode);
        Assert.True(loaded.Sync.AutoSyncMetaOnStartup);
        Assert.Equal(TuiThemeMode.Dark, loaded.Tui.Theme);
        Assert.Equal(TerminalDriverMode.Auto, loaded.Tui.TerminalDriver);
    }

    [Fact]
    public void LocalConfigSettingCatalog_GetSetResetAndValidateAllSections()
    {
        LocalConfig config = new();
        LocalizationService loc = new(LocalizationService.EN_US);

        Assert.Equal("auto", LocalConfigSettingCatalog.SetValue(config, "sync.assistedRepoPush", "auto", loc));
        Assert.Equal(AssistedRepoPushPolicy.Auto, config.Sync.AssistedRepoPush);

        Assert.Equal("off", LocalConfigSettingCatalog.SetValue(config, "sync.dirtyWorktreePush", "off", loc));
        Assert.Equal("ignore", LocalConfigSettingCatalog.SetValue(config, "sync.staleEvidence", "ignore", loc));
        Assert.Equal("auto", LocalConfigSettingCatalog.SetValue(config, "sync.branchSwitchPush", "auto", loc));
        Assert.Equal(BranchSwitchPushPolicy.Auto, config.Sync.BranchSwitchPush);
        Assert.Equal("ask", LocalConfigSettingCatalog.ResetValue(config, "sync.branchSwitchPush"));
        Assert.Equal(BranchSwitchPushPolicy.Ask, config.Sync.BranchSwitchPush);
        Assert.Equal("false", LocalConfigSettingCatalog.SetValue(config, "sync.autoPullCode", "false", loc));
        Assert.Equal("false", LocalConfigSettingCatalog.SetValue(config, "sync.autoSyncMetaOnStartup", "false", loc));
        Assert.False(config.Sync.AutoSyncMetaOnStartup);
        Assert.Equal("true", LocalConfigSettingCatalog.ResetValue(config, "sync.autoSyncMetaOnStartup"));
        Assert.True(config.Sync.AutoSyncMetaOnStartup);

        Assert.Equal("claudeCode", LocalConfigSettingCatalog.SetValue(config, "agent.default", "claude", loc));
        Assert.Equal("default", LocalConfigSettingCatalog.SetValue(config, "tui.theme", "default", loc));
        Assert.Equal("windows", LocalConfigSettingCatalog.SetValue(config, "tui.driver", "windows", loc));
        Assert.Equal("onAttention", LocalConfigSettingCatalog.SetValue(config, "tui.autoLaunch", "on-attention", loc));
        Assert.Equal("zh-CN", LocalConfigSettingCatalog.SetValue(config, "language", "zh", loc));
        Assert.Equal("8", LocalConfigSettingCatalog.SetValue(config, "scan.maxDepth", "8", loc));
        Assert.Equal("200", LocalConfigSettingCatalog.SetValue(config, "limits.maxStateLines", "200", loc));

        Assert.Equal("ask", LocalConfigSettingCatalog.ResetValue(config, "sync.assistedRepoPush"));
        Assert.Equal(AssistedRepoPushPolicy.Ask, config.Sync.AssistedRepoPush);

        Assert.Throws<ArgumentException>(() => LocalConfigSettingCatalog.SetValue(config, "unknown.key", "1", loc));
        Assert.Throws<ArgumentException>(() => LocalConfigSettingCatalog.SetValue(config, "scan.maxDepth", "99", loc));
        Assert.Throws<ArgumentException>(() => LocalConfigSettingCatalog.SetValue(config, "sync.assistedRepoPush", "yolo", loc));
    }

    [Fact]
    public void VaultRegistry_DeduplicateAndMerge_PreventsDuplicateRelativePathsAndPreservesInitializedIdentity()
    {
        VaultRegistry remote = new()
        {
            Projects =
            [
                new ManagedProjectEntry
                {
                    Id = "app-remote-uninit",
                    RelPath = "Projects\\Foo",
                    DisplayName = "Foo",
                    Branch = "ctx/app-remote-uninit",
                    Initialized = false,
                    CreatedAtUtc = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero),
                },
                new ManagedProjectEntry
                {
                    Id = "work-app-111111",
                    RelPath = "Work/App",
                    DisplayName = "App",
                    Branch = "ctx/work-app-111111",
                    Initialized = true,
                    CreatedAtUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                },
            ],
        };

        VaultRegistry local = new()
        {
            Projects =
            [
                new ManagedProjectEntry
                {
                    Id = "foo-local-init",
                    RelPath = "projects/foo",
                    DisplayName = "Foo",
                    RepoUrl = "git@host:team/foo.git",
                    Branch = "ctx/foo-local-init",
                    Initialized = true,
                    CreatedAtUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                },
                new ManagedProjectEntry
                {
                    Id = "personal-app-222222",
                    RelPath = "Personal/App",
                    DisplayName = "App",
                    Branch = "ctx/personal-app-222222",
                    Initialized = false,
                    CreatedAtUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
                },
            ],
        };

        VaultRegistry merged = VaultRegistry.Merge(local, remote);

        // 同相对路径（忽略大小写与斜杠差异）必须折叠为单一条目且保留已初始化身份；不同子目录下同名目录允许共存。
        Assert.Equal(3, merged.Projects.Count);

        ManagedProjectEntry? foo = merged.FindByRelativePath("Projects/Foo");
        Assert.NotNull(foo);
        Assert.Equal("foo-local-init", foo.Id);
        Assert.Equal("ctx/foo-local-init", foo.Branch);
        Assert.True(foo.Initialized);
        Assert.Equal("git@host:team/foo.git", foo.RepoUrl);

        Assert.NotNull(merged.FindByRelativePath("Work/App"));
        Assert.NotNull(merged.FindByRelativePath("Personal/App"));

        // 原地 Deduplicate 也应折叠重复路径条目。
        VaultRegistry duplicated = new()
        {
            Projects =
            [
                new ManagedProjectEntry { Id = "dup-1", RelPath = "Projects/Alpha", Branch = "ctx/dup-1", Initialized = false },
                new ManagedProjectEntry { Id = "dup-2", RelPath = "projects\\alpha", Branch = "ctx/dup-2", Initialized = true },
            ],
        };
        Assert.True(duplicated.Deduplicate());
        Assert.Single(duplicated.Projects);
        Assert.Equal("dup-2", duplicated.Projects[0].Id);
        Assert.True(duplicated.Projects[0].Initialized);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
