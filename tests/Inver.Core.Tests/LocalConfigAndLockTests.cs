using Inver.Core.Concurrency;
using Inver.Core.Configuration;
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
        Assert.True(loaded.Sync.AutoPullCode);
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
        Assert.Equal("false", LocalConfigSettingCatalog.SetValue(config, "sync.autoPullCode", "false", loc));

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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
