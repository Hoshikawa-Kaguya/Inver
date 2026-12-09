using System.Net;
using System.Text;
using System.Text.Json;
using Inver.Core.Configuration;
using Inver.Core.Update;
using Xunit;

namespace Inver.Core.Tests;

public sealed class UpdateEngineTests : IDisposable
{
    private readonly string _sandboxDir;

    public UpdateEngineTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), $"inver-update-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public void SemVersion_ParsesAndOrdersStrictlyPerSemVer2()
    {
        string[] ordered =
        [
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
            "1.0.1",
            "1.1.0",
            "2.0.0-rc.1",
            "2.0.0",
        ];

        List<SemVersion> parsed = [.. ordered.Select(SemVersion.Parse)];
        for (int index = 1; index < parsed.Count; index++)
        {
            Assert.True(parsed[index - 1] < parsed[index], $"{parsed[index - 1]} should be < {parsed[index]}");
            Assert.True(parsed[index] > parsed[index - 1]);
        }

        SemVersion withPrefixAndMeta = SemVersion.Parse("v0.2.0-rc.1+20261209.abc");
        Assert.Equal("0.2.0-rc.1", withPrefixAndMeta.Normalized);
        Assert.Equal("v0.2.0-rc.1", withPrefixAndMeta.TagName);
        Assert.True(withPrefixAndMeta.IsPrerelease);
        Assert.Equal(SemVersion.Parse("0.2.0-rc.1"), withPrefixAndMeta);

        Assert.True(SemVersion.Parse("2.0.0").IsMajorUpgradeFrom(SemVersion.Parse("1.9.9")));
        Assert.False(SemVersion.Parse("1.9.9").IsMajorUpgradeFrom(SemVersion.Parse("1.2.0")));
        Assert.True(SemVersion.Parse("0.1.0").IsDowngradeFrom(SemVersion.Parse("0.2.0")));

        Assert.False(SemVersion.TryParse("", out _));
        Assert.False(SemVersion.TryParse("1.0", out _));
        Assert.False(SemVersion.TryParse("01.0.0", out _));
        Assert.False(SemVersion.TryParse("1.0.0-", out _));
        Assert.False(SemVersion.TryParse("1.0.0+", out _));
        Assert.False(SemVersion.TryParse("1.0.0-01", out _));
    }

    [Fact]
    public void UpdateStateStore_And_ConfigCatalog_EnforceTriStateLocalPrivacyPolicy()
    {
        LocalConfig syncedConfig = new()
        {
            Mode = VaultMode.Synced,
        };
        LocalConfig localConfig = new()
        {
            Mode = VaultMode.Local,
        };

        Assert.Equal("auto", LocalConfigSettingCatalog.GetValue(syncedConfig, "update.autoCheck"));
        Assert.True(UpdateStateStore.ShouldAutoCheck(syncedConfig));
        Assert.False(UpdateStateStore.ShouldAutoCheck(localConfig));

        Assert.Equal("on", LocalConfigSettingCatalog.SetValue(localConfig, "update.autoCheck", "on"));
        Assert.True(UpdateStateStore.ShouldAutoCheck(localConfig));

        Assert.Equal("off", LocalConfigSettingCatalog.SetValue(syncedConfig, "update.autoCheck", "off"));
        Assert.False(UpdateStateStore.ShouldAutoCheck(syncedConfig));

        Assert.Equal("auto", LocalConfigSettingCatalog.ResetValue(syncedConfig, "update.autoCheck"));
        Assert.True(UpdateStateStore.ShouldAutoCheck(syncedConfig));

        DateTimeOffset now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        UpdateStateSnapshot freshSnapshot = new()
        {
            LastCheckedUtc = now.AddHours(-23),
        };
        UpdateStateSnapshot expiredSnapshot = new()
        {
            LastCheckedUtc = now.AddHours(-25),
        };
        Assert.True(UpdateStateStore.IsCooldownActive(freshSnapshot, now));
        Assert.False(UpdateStateStore.IsCooldownActive(expiredSnapshot, now));
    }

    [Fact]
    public void ReleaseManifestClient_ParsesChecksumManifest_And_HandlesGitHubApiRateLimitFallback()
    {
        const string MANIFEST = """
            # SHA-256 sums
            aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  inver-win-x64.exe
            BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB *./dist/inver-linux-x64
            invalid-short-hash  ignored.bin
            """;

        Dictionary<string, string> parsed = ReleaseManifestClient.ParseChecksumManifest(MANIFEST);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(new string('a', 64), parsed["inver-win-x64.exe"]);
        Assert.Equal(new string('b', 64), parsed["inver-linux-x64"]);
    }

    [Fact]
    public async Task ReleaseManifestClient_FallsBackToRedirectWhenGitHubApiIsRateLimited()
    {
        using StubHttpMessageHandler apiHandler = new(request =>
        {
            if (request.RequestUri?.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    ReasonPhrase = "rate limit exceeded",
                };
            }

            if (request.RequestUri?.AbsoluteUri.Equals(
                    "https://github.com/Hoshikawa-Kaguya/Inver/releases/latest",
                    StringComparison.OrdinalIgnoreCase) == true)
            {
                HttpResponseMessage redirect = new(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/Hoshikawa-Kaguya/Inver/releases/tag/v0.3.1");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using HttpClient apiClient = new(apiHandler, disposeHandler: false);
        using HttpClient redirectClient = new(apiHandler, disposeHandler: false);
        using ReleaseManifestClient client = new(apiClient, redirectClient, "0.1.0");

        ReleaseDescriptor release = await client.FetchReleaseAsync(new ReleaseQueryOptions
        {
            RuntimeIdentifier = "win-x64",
        });

        Assert.Equal("0.3.1", release.Version.Normalized);
        Assert.Equal("v0.3.1", release.TagName);
        Assert.Equal("inver-win-x64.exe", release.AssetName);
        Assert.Equal(
            "https://github.com/Hoshikawa-Kaguya/Inver/releases/download/v0.3.1/inver-win-x64.exe",
            release.AssetDownloadUrl);
        Assert.Equal(
            "https://github.com/Hoshikawa-Kaguya/Inver/releases/download/v0.3.1/SHA256SUMS.txt",
            release.ChecksumDownloadUrl);
    }

    [Fact]
    public async Task ReleaseManifestClient_SelectsHighestPrereleaseAndSkipsDrafts()
    {
        const string RELEASES_JSON = """
            [
              {
                "tag_name": "v0.3.0-draft.1",
                "draft": true,
                "prerelease": true,
                "html_url": "https://github.com/Hoshikawa-Kaguya/Inver/releases/tag/v0.3.0-draft.1"
              },
              {
                "tag_name": "v0.2.0-rc.2",
                "draft": false,
                "prerelease": true,
                "body": "RC2 notes",
                "html_url": "https://github.com/Hoshikawa-Kaguya/Inver/releases/tag/v0.2.0-rc.2"
              },
              {
                "tag_name": "v0.2.0-rc.10",
                "draft": false,
                "prerelease": true,
                "body": "RC10 notes",
                "html_url": "https://github.com/Hoshikawa-Kaguya/Inver/releases/tag/v0.2.0-rc.10"
              }
            ]
            """;

        using StubHttpMessageHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(RELEASES_JSON, Encoding.UTF8, "application/json"),
        });

        using HttpClient http = new(handler, disposeHandler: false);
        using ReleaseManifestClient client = new(http, http, "0.1.0");

        ReleaseDescriptor release = await client.FetchReleaseAsync(new ReleaseQueryOptions
        {
            IncludePrerelease = true,
            RuntimeIdentifier = "linux-x64",
        });

        Assert.Equal("0.2.0-rc.10", release.Version.Normalized);
        Assert.True(release.IsPrerelease);
        Assert.Equal("RC10 notes", release.ReleaseNotes);
        Assert.Equal("inver-linux-x64", release.AssetName);
    }

    [Fact]
    public async Task SelfUpdateService_EndToEndLocalRelease_VerifiesChecksumReplacesAndCleansBackup()
    {
        string releaseDir = Path.Combine(_sandboxDir, "release-v0.2.0");
        string installDir = Path.Combine(_sandboxDir, "install-bin");
        Directory.CreateDirectory(releaseDir);
        Directory.CreateDirectory(installDir);

        string rid = ReleaseManifestClient.ResolveCurrentRuntimeIdentifier();
        string assetName = ReleaseManifestClient.GetAssetFileName(rid);
        string targetExe = Path.Combine(installDir, OperatingSystem.IsWindows() ? "inver.exe" : "inver");

        await File.WriteAllTextAsync(targetExe, "OLD-BINARY-0.1.0", InverFileStore.Utf8NoBom);

        string newAssetPath = Path.Combine(releaseDir, assetName);
        await File.WriteAllTextAsync(newAssetPath, "NEW-BINARY-0.2.0-PAYLOAD", InverFileStore.Utf8NoBom);
        string expectedHash = await ReleaseManifestClient.ComputeFileSha256Async(newAssetPath);

        await File.WriteAllTextAsync(
            Path.Combine(releaseDir, ReleaseManifestClient.CHECKSUM_FILE_NAME),
            $"{expectedHash}  {assetName}\n",
            InverFileStore.Utf8NoBom);

        string latestJson = JsonSerializer.Serialize(new
        {
            tag_name = "v0.2.0",
            name = "Inver v0.2.0",
            body = "Added self-update support.",
            prerelease = false,
            html_url = "https://github.com/Hoshikawa-Kaguya/Inver/releases/tag/v0.2.0",
            published_at = "2026-12-09T10:00:00Z",
        });
        await File.WriteAllTextAsync(
            Path.Combine(releaseDir, ReleaseManifestClient.LATEST_MANIFEST_FILE_NAME),
            latestJson,
            InverFileStore.Utf8NoBom);

        string stateFile = Path.Combine(_sandboxDir, "update-state.json");
        UpdateStateStore stateStore = new(stateFile);

        using SelfUpdateService service = new(
            stateStore: stateStore,
            currentVersion: "0.1.0",
            currentExecutablePath: targetExe,
            runtimeIdentifier: rid,
            binaryProber: (_, _) => Task.FromResult(new BinaryProbeResult
            {
                IsSuccess = true,
                ReportedVersion = SemVersion.Parse("0.2.0"),
            }),
            postUpdateRulesProber: (_, _) => Task.FromResult<IReadOnlyList<OutdatedAgentRuleHint>>(
            [
                new OutdatedAgentRuleHint
                {
                    AgentName = "Antigravity",
                    InstalledRuleVersion = 3,
                    TargetRuleVersion = 4,
                },
            ]));

        UpdateCheckResult check = await service.CheckForUpdateAsync(new UpdateCheckOptions
        {
            SourceOverride = releaseDir,
            UseCooldownCache = false,
            PersistState = true,
        });

        Assert.True(check.UpdateAvailable);
        Assert.Equal("0.2.0", check.LatestVersion);
        Assert.False(check.FromCache);

        // 冷却缓存命中验证：立即可从 update-state.json 返回缓存结果。
        UpdateCheckResult cachedCheck = await service.CheckForUpdateAsync(new UpdateCheckOptions
        {
            SourceOverride = releaseDir,
            UseCooldownCache = true,
            PersistState = true,
        });
        Assert.True(cachedCheck.FromCache);
        Assert.Equal("0.2.0", cachedCheck.LatestVersion);

        // 执行安全原地替换。
        SelfUpdateApplyResult apply = await service.ApplyUpdateAsync(check);
        Assert.Equal("0.1.0", apply.PreviousVersion);
        Assert.Equal("0.2.0", apply.InstalledVersion);
        Assert.Equal(expectedHash, apply.VerifiedSha256);
        Assert.Single(apply.OutdatedAgentRules);
        Assert.Equal("NEW-BINARY-0.2.0-PAYLOAD", await File.ReadAllTextAsync(targetExe, InverFileStore.Utf8NoBom));

        if (OperatingSystem.IsWindows())
        {
            Assert.NotNull(apply.BackupPath);
            Assert.True(File.Exists(apply.BackupPath));
            int cleaned = SelfUpdateService.TryCleanupStaleBackupFiles(targetExe);
            Assert.Equal(1, cleaned);
            Assert.False(File.Exists(apply.BackupPath));
        }
    }

    [Fact]
    public async Task SelfUpdateService_RejectsTamperedChecksumAndVersionMismatchWithoutTouchingOriginal()
    {
        string releaseDir = Path.Combine(_sandboxDir, "release-tampered");
        string installDir = Path.Combine(_sandboxDir, "install-safe");
        Directory.CreateDirectory(releaseDir);
        Directory.CreateDirectory(installDir);

        string rid = ReleaseManifestClient.ResolveCurrentRuntimeIdentifier();
        string assetName = ReleaseManifestClient.GetAssetFileName(rid);
        string targetExe = Path.Combine(installDir, OperatingSystem.IsWindows() ? "inver.exe" : "inver");
        await File.WriteAllTextAsync(targetExe, "ORIGINAL-CLEAN-BINARY", InverFileStore.Utf8NoBom);

        string assetPath = Path.Combine(releaseDir, assetName);
        await File.WriteAllTextAsync(assetPath, "TAMPERED-PAYLOAD", InverFileStore.Utf8NoBom);
        await File.WriteAllTextAsync(
            Path.Combine(releaseDir, ReleaseManifestClient.CHECKSUM_FILE_NAME),
            $"{new string('0', 64)}  {assetName}\n",
            InverFileStore.Utf8NoBom);
        await File.WriteAllTextAsync(
            Path.Combine(releaseDir, ReleaseManifestClient.LATEST_MANIFEST_FILE_NAME),
            """{"tag_name":"v0.2.0"}""",
            InverFileStore.Utf8NoBom);

        using SelfUpdateService service = new(
            stateStore: new UpdateStateStore(Path.Combine(_sandboxDir, "state-tamper.json")),
            currentVersion: "0.1.0",
            currentExecutablePath: targetExe,
            runtimeIdentifier: rid,
            binaryProber: (_, _) => Task.FromResult(new BinaryProbeResult
            {
                IsSuccess = true,
                ReportedVersion = SemVersion.Parse("0.2.0"),
            }));

        UpdateCheckResult check = await service.CheckForUpdateAsync(new UpdateCheckOptions
        {
            SourceOverride = releaseDir,
            UseCooldownCache = false,
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyUpdateAsync(check));
        Assert.Equal("ORIGINAL-CLEAN-BINARY", await File.ReadAllTextAsync(targetExe, InverFileStore.Utf8NoBom));
        Assert.Single(Directory.GetFiles(installDir));

        // 修正校验和但探针回报错误版本时，也必须拒绝替换且清理临时文件。
        string validHash = await ReleaseManifestClient.ComputeFileSha256Async(assetPath);
        await File.WriteAllTextAsync(
            Path.Combine(releaseDir, ReleaseManifestClient.CHECKSUM_FILE_NAME),
            $"{validHash}  {assetName}\n",
            InverFileStore.Utf8NoBom);

        using SelfUpdateService wrongProbeService = new(
            stateStore: new UpdateStateStore(Path.Combine(_sandboxDir, "state-probe.json")),
            currentVersion: "0.1.0",
            currentExecutablePath: targetExe,
            runtimeIdentifier: rid,
            binaryProber: (_, _) => Task.FromResult(new BinaryProbeResult
            {
                IsSuccess = true,
                ReportedVersion = SemVersion.Parse("0.1.0"),
            }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => wrongProbeService.ApplyUpdateAsync(check));
        Assert.Equal("ORIGINAL-CLEAN-BINARY", await File.ReadAllTextAsync(targetExe, InverFileStore.Utf8NoBom));
        Assert.Single(Directory.GetFiles(installDir));
    }

    [Fact]
    public void SelfUpdateService_GuardsNonSingleFileAndParsesOutdatedRulesJson()
    {
        string devDir = Path.Combine(_sandboxDir, "dev-build");
        Directory.CreateDirectory(devDir);
        string devExe = Path.Combine(devDir, "inver.exe");
        File.WriteAllText(devExe, "dev");
        File.WriteAllText(Path.Combine(devDir, "Inver.App.deps.json"), "{}");

        SelfUpdateTargetGuard devGuard = SelfUpdateService.ValidateSelfUpdateTarget(devExe);
        Assert.False(devGuard.CanSelfUpdate);
        Assert.Equal(SelfUpdateGuardReason.NotSingleFileBuild, devGuard.Reason);

        string dotnetDir = Path.Combine(_sandboxDir, "dotnet-host");
        Directory.CreateDirectory(dotnetDir);
        string fakeDotnet = Path.Combine(dotnetDir, "dotnet.exe");
        File.WriteAllText(fakeDotnet, "host");

        SelfUpdateTargetGuard dotnetGuard = SelfUpdateService.ValidateSelfUpdateTarget(fakeDotnet);
        Assert.False(dotnetGuard.CanSelfUpdate);
        Assert.Equal(SelfUpdateGuardReason.RunningUnderDotnetHost, dotnetGuard.Reason);

        const string RULES_JSON = """
            [
              { "agentName": "Antigravity", "rulesInstalled": true, "rulesVersion": 2, "targetRuleVersion": 3, "rulesUpToDate": false },
              { "agentName": "Claude Code", "rulesInstalled": true, "rulesVersion": 3, "targetRuleVersion": 3, "rulesUpToDate": true },
              { "agentName": "Codex", "rulesInstalled": false, "rulesVersion": 0, "targetRuleVersion": 3, "rulesUpToDate": false }
            ]
            """;

        IReadOnlyList<OutdatedAgentRuleHint> outdated = SelfUpdateService.ParseOutdatedRulesFromJson(RULES_JSON);
        Assert.Single(outdated);
        Assert.Equal("Antigravity", outdated[0].AgentName);
        Assert.Equal(2, outdated[0].InstalledRuleVersion);
        Assert.Equal(3, outdated[0].TargetRuleVersion);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxDir))
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
