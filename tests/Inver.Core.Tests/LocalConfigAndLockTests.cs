using Inver.Core.Concurrency;
using Inver.Core.Configuration;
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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
