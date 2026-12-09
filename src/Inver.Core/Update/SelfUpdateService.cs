using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Inver.Core.Update;

/// <summary>
/// 提供 Inver 端到端版本检查、SHA-256 强制校验、新二进制试跑验证、跨平台原地安全替换与旧备份清理服务。
/// </summary>
public sealed class SelfUpdateService : IDisposable
{
    /// <summary>
    /// Windows 原地替换后旧可执行文件的备份扩展名前缀。
    /// </summary>
    public const string WINDOWS_OLD_BACKUP_SUFFIX = ".old";

    private const int BINARY_PROBE_TIMEOUT_SECONDS = 10;
    private const int RULES_PROBE_TIMEOUT_SECONDS = 5;
    private const string HEADLESS_CHILD_ENV_VAR = "INVER_HEADLESS_CHILD";

    private readonly ReleaseManifestClient _client;
    private readonly bool _ownsClient;
    private readonly UpdateStateStore _stateStore;
    private readonly string _currentVersionRaw;
    private readonly string? _explicitExecutablePath;
    private readonly string? _explicitRuntimeIdentifier;
    private readonly Func<string, CancellationToken, Task<BinaryProbeResult>> _binaryProber;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<OutdatedAgentRuleHint>>> _postUpdateRulesProber;

    /// <summary>
    /// 初始化自更新服务（支持注入客户端、缓存存储、当前版本与探针委托以便测试隔离）。
    /// </summary>
    /// <param name="client">可选发布清单客户端；为空时创建默认实例并由本服务负责释放。</param>
    /// <param name="stateStore">可选检查缓存存取器；为空时使用默认 <c>update-state.json</c>。</param>
    /// <param name="currentVersion">可选当前版本覆盖；为空时读取 <see cref="InverVersion.Current"/>。</param>
    /// <param name="currentExecutablePath">可选当前可执行文件路径覆盖；为空时读取 <see cref="Environment.ProcessPath"/>。</param>
    /// <param name="runtimeIdentifier">可选平台 RID 覆盖；为空时自动探测。</param>
    /// <param name="binaryProber">可选下载后新二进制试跑探针委托。</param>
    /// <param name="postUpdateRulesProber">可选替换完成后由新二进制只读检测 Agent 规则状态的委托。</param>
    public SelfUpdateService(
        ReleaseManifestClient? client = null,
        UpdateStateStore? stateStore = null,
        string? currentVersion = null,
        string? currentExecutablePath = null,
        string? runtimeIdentifier = null,
        Func<string, CancellationToken, Task<BinaryProbeResult>>? binaryProber = null,
        Func<string, CancellationToken, Task<IReadOnlyList<OutdatedAgentRuleHint>>>? postUpdateRulesProber = null)
    {
        if (client is null)
        {
            _client = new ReleaseManifestClient(userAgentVersion: currentVersion);
            _ownsClient = true;
        }
        else
        {
            _client = client;
            _ownsClient = false;
        }

        _stateStore = stateStore ?? new UpdateStateStore();
        _currentVersionRaw = string.IsNullOrWhiteSpace(currentVersion)
            ? InverVersion.Current
            : currentVersion.Trim();
        _explicitExecutablePath = currentExecutablePath;
        _explicitRuntimeIdentifier = runtimeIdentifier;
        _binaryProber = binaryProber ?? ProbeDownloadedBinaryAsync;
        _postUpdateRulesProber = postUpdateRulesProber ?? ProbeOutdatedAgentRulesAsync;
    }

    /// <summary>
    /// 在进程启动阶段静默清理同目录下由历史 Windows 原地更新遗留的 <c>inver.exe.old*</c> 文件；
    /// 若旧文件仍被后台驻留的 <c>inver mcp</c> 进程占用则静默跳过，绝不影响正常启动。
    /// </summary>
    /// <param name="executablePath">可选可执行文件路径；为空时读取 <see cref="Environment.ProcessPath"/>。</param>
    /// <returns>本次成功清理的旧备份文件数量。</returns>
    public static int TryCleanupStaleBackupFiles(string? executablePath = null)
    {
        string? resolvedPath = ResolveTargetExecutablePath(executablePath);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return 0;
        }

        string? directory = Path.GetDirectoryName(resolvedPath);
        string fileName = Path.GetFileName(resolvedPath);
        if (string.IsNullOrWhiteSpace(directory)
            || string.IsNullOrWhiteSpace(fileName)
            || !Directory.Exists(directory))
        {
            return 0;
        }

        int removedCount = 0;
        string pattern = fileName + WINDOWS_OLD_BACKUP_SUFFIX + "*";
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(candidate);
                    removedCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 旧二进制仍被其他进程（如后台 MCP Server）映射占锁，留待下次启动再清理。
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return removedCount;
        }

        return removedCount;
    }

    /// <summary>
    /// 校验当前运行进程对应的可执行文件是否允许执行原地自更新（拦截 <c>dotnet</c> 宿主、开发态非单文件构建及无写权限目录）。
    /// </summary>
    /// <param name="executablePath">可选待校验可执行文件路径；为空时读取 <see cref="Environment.ProcessPath"/>。</param>
    /// <returns>环境门禁检查结果。</returns>
    public static SelfUpdateTargetGuard ValidateSelfUpdateTarget(string? executablePath = null)
    {
        string? resolvedPath = ResolveTargetExecutablePath(executablePath);
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
        {
            return new SelfUpdateTargetGuard
            {
                CanSelfUpdate = false,
                Reason = SelfUpdateGuardReason.ExecutablePathUnknown,
                ExecutablePath = resolvedPath ?? string.Empty,
            };
        }

        string fileNameWithoutExt = Path.GetFileNameWithoutExtension(resolvedPath);
        if (string.Equals(fileNameWithoutExt, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return new SelfUpdateTargetGuard
            {
                CanSelfUpdate = false,
                Reason = SelfUpdateGuardReason.RunningUnderDotnetHost,
                ExecutablePath = resolvedPath,
            };
        }

        string directory = Path.GetDirectoryName(resolvedPath) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(directory)
            || File.Exists(Path.Combine(directory, "Inver.App.deps.json"))
            || File.Exists(Path.Combine(directory, "Inver.App.runtimeconfig.json"))
            || File.Exists(Path.Combine(directory, "inver.deps.json"))
            || File.Exists(Path.Combine(directory, "inver.runtimeconfig.json")))
        {
            return new SelfUpdateTargetGuard
            {
                CanSelfUpdate = false,
                Reason = SelfUpdateGuardReason.NotSingleFileBuild,
                ExecutablePath = resolvedPath,
            };
        }

        if (!CanWriteToDirectory(directory))
        {
            return new SelfUpdateTargetGuard
            {
                CanSelfUpdate = false,
                Reason = SelfUpdateGuardReason.TargetDirectoryNotWritable,
                ExecutablePath = resolvedPath,
            };
        }

        return new SelfUpdateTargetGuard
        {
            CanSelfUpdate = true,
            Reason = SelfUpdateGuardReason.Ready,
            ExecutablePath = resolvedPath,
        };
    }

    /// <summary>
    /// 检查当前安装版本与发布源目标版本的差异，并按选项读写 <c>update-state.json</c> 冷却缓存。
    /// </summary>
    /// <param name="options">检查选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>版本检查结果。</returns>
    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        UpdateCheckOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        UpdateCheckOptions effective = options ?? new UpdateCheckOptions();
        SemVersion currentVersion = SemVersion.Parse(_currentVersionRaw);
        string rid = string.IsNullOrWhiteSpace(_explicitRuntimeIdentifier)
            ? ReleaseManifestClient.ResolveCurrentRuntimeIdentifier()
            : _explicitRuntimeIdentifier;
        string assetName = ReleaseManifestClient.GetAssetFileName(rid);
        string? sourceOverride = ReleaseManifestClient.ResolveSourceOverride(effective.SourceOverride);
        string sourceKey = sourceOverride ?? ReleaseManifestClient.DEFAULT_GITHUB_WEB_BASE;
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        bool canUseCache = effective.UseCooldownCache
            && string.IsNullOrWhiteSpace(effective.TargetVersion)
            && !effective.IncludePrerelease;

        if (canUseCache)
        {
            UpdateStateSnapshot? cached = await _stateStore.LoadAsync(cancellationToken);
            if (cached is not null
                && string.Equals(cached.Source, sourceKey, StringComparison.OrdinalIgnoreCase)
                && UpdateStateStore.IsCooldownActive(cached, nowUtc, effective.Cooldown)
                && SemVersion.TryParse(cached.LatestVersion, out SemVersion? cachedLatest))
            {
                return BuildCheckResultFromCache(currentVersion, cachedLatest, cached, assetName, sourceKey);
            }
        }

        ReleaseDescriptor release = await _client.FetchReleaseAsync(
            new ReleaseQueryOptions
            {
                TargetVersion = effective.TargetVersion,
                IncludePrerelease = effective.IncludePrerelease,
                SourceOverride = sourceOverride,
                RuntimeIdentifier = rid,
                Timeout = effective.Timeout,
            },
            cancellationToken);

        if (effective.PersistState
            && string.IsNullOrWhiteSpace(effective.TargetVersion)
            && !effective.IncludePrerelease)
        {
            await TryPersistStateAsync(release, sourceKey, nowUtc, cancellationToken);
        }

        return BuildCheckResult(currentVersion, release, fromCache: false, checkedAtUtc: nowUtc);
    }

    /// <summary>
    /// 读取本机已缓存的最近一次版本检查结果（零网络请求），用于 TUI 首次展示前的快速恢复。
    /// </summary>
    /// <param name="sourceOverride">可选源覆写。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若存在有效缓存且当前版本小于缓存版本时返回检查结果，否则返回 <c>null</c>。</returns>
    public async Task<UpdateCheckResult?> LoadCachedResultAsync(
        string? sourceOverride = null,
        CancellationToken cancellationToken = default)
    {
        UpdateStateSnapshot? cached = await _stateStore.LoadAsync(cancellationToken);
        if (cached is null || !SemVersion.TryParse(cached.LatestVersion, out SemVersion? cachedLatest))
        {
            return null;
        }

        string effectiveSource = ReleaseManifestClient.ResolveSourceOverride(sourceOverride)
            ?? ReleaseManifestClient.DEFAULT_GITHUB_WEB_BASE;
        if (!string.Equals(cached.Source, effectiveSource, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        SemVersion currentVersion = SemVersion.Parse(_currentVersionRaw);
        string rid = string.IsNullOrWhiteSpace(_explicitRuntimeIdentifier)
            ? ReleaseManifestClient.ResolveCurrentRuntimeIdentifier()
            : _explicitRuntimeIdentifier;
        string assetName = ReleaseManifestClient.GetAssetFileName(rid);
        return BuildCheckResultFromCache(currentVersion, cachedLatest, cached, assetName, effectiveSource);
    }

    /// <summary>
    /// 下载目标版本资产、强制校验 SHA-256、试跑验证新二进制并原地替换当前可执行文件。
    /// </summary>
    /// <param name="checkResult">由 <see cref="CheckForUpdateAsync"/> 得到的目标发布结果。</param>
    /// <param name="progress">可选阶段与下载进度回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>替换完成结果与更新后的 Agent 规则探测摘要。</returns>
    public async Task<SelfUpdateApplyResult> ApplyUpdateAsync(
        UpdateCheckResult checkResult,
        IProgress<UpdateProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkResult);

        if (string.IsNullOrWhiteSpace(checkResult.AssetDownloadUrl)
            || string.IsNullOrWhiteSpace(checkResult.ChecksumDownloadUrl))
        {
            throw new InvalidOperationException("当前检查结果缺少下载地址或校验清单地址，请重新执行实时版本检查后再更新。");
        }

        SelfUpdateTargetGuard guard = ValidateSelfUpdateTarget(_explicitExecutablePath);
        if (!guard.CanSelfUpdate)
        {
            throw new SelfUpdateGuardException(guard);
        }

        string targetExecutable = guard.ExecutablePath;
        string targetDirectory = Path.GetDirectoryName(targetExecutable)
            ?? throw new InvalidOperationException($"无法确定目标安装目录: {targetExecutable}");

        progress?.Report(new UpdateProgressReport
        {
            Stage = UpdateProgressStage.FetchingChecksum,
        });

        string checksumContent = await _client.DownloadTextAsync(checkResult.ChecksumDownloadUrl, cancellationToken);
        Dictionary<string, string> checksums = ReleaseManifestClient.ParseChecksumManifest(checksumContent);
        if (!checksums.TryGetValue(checkResult.AssetName, out string? expectedSha256))
        {
            throw new InvalidDataException($"校验清单 {ReleaseManifestClient.CHECKSUM_FILE_NAME} 中缺少目标资产 {checkResult.AssetName} 的 SHA-256 记录，已中止更新。");
        }

        string tempFileName = $"{Path.GetFileName(targetExecutable)}.new.{Guid.NewGuid():N}.tmp";
        string tempFilePath = Path.Combine(targetDirectory, tempFileName);

        try
        {
            await _client.DownloadFileAsync(checkResult.AssetDownloadUrl, tempFilePath, progress, cancellationToken);

            progress?.Report(new UpdateProgressReport
            {
                Stage = UpdateProgressStage.VerifyingChecksum,
            });
            string actualSha256 = await ReleaseManifestClient.ComputeFileSha256Async(tempFilePath, cancellationToken);
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"SHA-256 校验失败，已拒绝替换可执行文件（预期: {expectedSha256}，实际: {actualSha256}）。");
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    tempFilePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            progress?.Report(new UpdateProgressReport
            {
                Stage = UpdateProgressStage.VerifyingBinary,
            });
            BinaryProbeResult probe = await _binaryProber(tempFilePath, cancellationToken);
            if (!probe.IsSuccess)
            {
                throw new InvalidOperationException($"下载的新版本可执行文件自检失败，已中止替换: {probe.ErrorMessage}");
            }

            if (probe.ReportedVersion is null
                || !SemVersion.TryParse(checkResult.LatestVersion, out SemVersion? expectedVersion)
                || probe.ReportedVersion != expectedVersion)
            {
                throw new InvalidOperationException(
                    $"新版本可执行文件上报的版本号与目标不一致（预期: {checkResult.LatestVersion}，实际: {probe.ReportedVersion?.Normalized ?? "unknown"}），已中止替换。");
            }

            progress?.Report(new UpdateProgressReport
            {
                Stage = UpdateProgressStage.ReplacingBinary,
            });
            string? backupPath = ReplaceExecutableAtomically(targetExecutable, tempFilePath);

            progress?.Report(new UpdateProgressReport
            {
                Stage = UpdateProgressStage.ProbingAgentRules,
            });
            IReadOnlyList<OutdatedAgentRuleHint> outdatedRules = await SafeProbeRulesAsync(targetExecutable, cancellationToken);

            await TryPersistInstalledStateAsync(checkResult, cancellationToken);

            return new SelfUpdateApplyResult
            {
                PreviousVersion = checkResult.CurrentVersion,
                InstalledVersion = checkResult.LatestVersion,
                InstalledTag = checkResult.LatestTag,
                ExecutablePath = targetExecutable,
                BackupPath = backupPath,
                VerifiedSha256 = actualSha256,
                OutdatedAgentRules = outdatedRules,
            };
        }
        finally
        {
            if (File.Exists(tempFilePath))
            {
                try
                {
                    File.Delete(tempFilePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 临时文件清理失败不影响主流程结果。
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    internal static string? ReplaceExecutableAtomically(string targetExecutable, string stagedTempFile)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(stagedTempFile, targetExecutable, overwrite: true);
            return null;
        }

        // Windows 上正在运行的可执行文件（含常驻 inver mcp 进程）无法被直接删除，但可在同卷原位重命名。
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        string backupPath = $"{targetExecutable}{WINDOWS_OLD_BACKUP_SUFFIX}.{timestamp}";

        File.Move(targetExecutable, backupPath, overwrite: true);
        try
        {
            File.Move(stagedTempFile, targetExecutable, overwrite: false);
            return backupPath;
        }
        catch
        {
            // 若移入新文件失败，尽最大努力将旧可执行文件移回原位保证本机命令可用。
            if (!File.Exists(targetExecutable) && File.Exists(backupPath))
            {
                try
                {
                    File.Move(backupPath, targetExecutable, overwrite: true);
                }
                catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
                {
                    // 保留原始异常向外抛出。
                }
            }

            throw;
        }
    }

    internal static async Task<BinaryProbeResult> ProbeDownloadedBinaryAsync(
        string binaryPath,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(TimeSpan.FromSeconds(BINARY_PROBE_TIMEOUT_SECONDS));

        ProcessStartInfo startInfo = new()
        {
            FileName = binaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--version");
        startInfo.Environment[HEADLESS_CHILD_ENV_VAR] = "1";

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return new BinaryProbeResult
                {
                    IsSuccess = false,
                    ErrorMessage = "无法拉起新二进制进程。",
                };
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(probeCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(probeCts.Token);
            await process.WaitForExitAsync(probeCts.Token);

            string stdout = (await stdoutTask).Trim();
            string stderr = (await stderrTask).Trim();
            if (process.ExitCode != 0)
            {
                return new BinaryProbeResult
                {
                    IsSuccess = false,
                    ErrorMessage = string.IsNullOrWhiteSpace(stderr)
                        ? $"退出码 {process.ExitCode}"
                        : stderr,
                };
            }

            SemVersion? parsed = ExtractVersionFromVersionOutput(stdout);
            if (parsed is null)
            {
                return new BinaryProbeResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"无法从 `--version` 输出解析版本号: {stdout}",
                };
            }

            return new BinaryProbeResult
            {
                IsSuccess = true,
                ReportedVersion = parsed,
            };
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return new BinaryProbeResult
            {
                IsSuccess = false,
                ErrorMessage = ex.Message,
            };
        }
    }

    internal static async Task<IReadOnlyList<OutdatedAgentRuleHint>> ProbeOutdatedAgentRulesAsync(
        string newBinaryPath,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(TimeSpan.FromSeconds(RULES_PROBE_TIMEOUT_SECONDS));

        ProcessStartInfo startInfo = new()
        {
            FileName = newBinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("rules");
        startInfo.ArgumentList.Add("status");
        startInfo.ArgumentList.Add("--json");
        startInfo.Environment[HEADLESS_CHILD_ENV_VAR] = "1";

        using Process? process = Process.Start(startInfo);
        if (process is null)
        {
            return [];
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(probeCts.Token);
        _ = process.StandardError.ReadToEndAsync(probeCts.Token);
        await process.WaitForExitAsync(probeCts.Token);
        if (process.ExitCode != 0)
        {
            return [];
        }

        string json = (await stdoutTask).Trim();
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        return ParseOutdatedRulesFromJson(json);
    }

    internal static IReadOnlyList<OutdatedAgentRuleHint> ParseOutdatedRulesFromJson(string json)
    {
        List<OutdatedAgentRuleHint> outdated = [];
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return outdated;
        }

        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            bool installed = item.TryGetProperty("rulesInstalled", out JsonElement instProp)
                && instProp.ValueKind == JsonValueKind.True;
            bool upToDate = item.TryGetProperty("rulesUpToDate", out JsonElement updProp)
                && updProp.ValueKind == JsonValueKind.True;
            if (!installed || upToDate)
            {
                continue;
            }

            string agentName = item.TryGetProperty("agentName", out JsonElement nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString() ?? "Unknown"
                : "Unknown";
            int installedVersion = item.TryGetProperty("rulesVersion", out JsonElement verProp) && verProp.TryGetInt32(out int parsedVer)
                ? parsedVer
                : 0;
            int targetVersion = item.TryGetProperty("targetRuleVersion", out JsonElement targetProp) && targetProp.TryGetInt32(out int parsedTarget)
                ? parsedTarget
                : installedVersion;

            outdated.Add(new OutdatedAgentRuleHint
            {
                AgentName = agentName,
                InstalledRuleVersion = installedVersion,
                TargetRuleVersion = targetVersion,
            });
        }

        return outdated;
    }

    internal static SemVersion? ExtractVersionFromVersionOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string[] tokens = output.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (int index = tokens.Length - 1; index >= 0; index--)
        {
            if (SemVersion.TryParse(tokens[index], out SemVersion? version))
            {
                return version;
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<OutdatedAgentRuleHint>> SafeProbeRulesAsync(
        string newBinaryPath,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _postUpdateRulesProber(newBinaryPath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or JsonException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return [];
        }
    }

    private async Task TryPersistStateAsync(
        ReleaseDescriptor release,
        string sourceKey,
        DateTimeOffset checkedAtUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            await _stateStore.SaveAsync(
                new UpdateStateSnapshot
                {
                    LastCheckedUtc = checkedAtUtc,
                    LatestVersion = release.Version.Normalized,
                    LatestTag = release.TagName,
                    ReleaseUrl = release.ReleaseUrl,
                    PublishedAtUtc = release.PublishedAtUtc,
                    ReleaseNotes = release.ReleaseNotes,
                    IsPrerelease = release.IsPrerelease,
                    Source = sourceKey,
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存落盘失败不阻断版本检查结果返回。
        }
    }

    private async Task TryPersistInstalledStateAsync(
        UpdateCheckResult checkResult,
        CancellationToken cancellationToken)
    {
        try
        {
            await _stateStore.SaveAsync(
                new UpdateStateSnapshot
                {
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    LatestVersion = checkResult.LatestVersion,
                    LatestTag = checkResult.LatestTag,
                    ReleaseUrl = checkResult.ReleaseUrl,
                    PublishedAtUtc = checkResult.PublishedAtUtc,
                    ReleaseNotes = checkResult.ReleaseNotes,
                    IsPrerelease = checkResult.IsPrerelease,
                    Source = checkResult.SourceLabel,
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 更新已完成，缓存写入失败忽略即可。
        }
    }

    private static UpdateCheckResult BuildCheckResult(
        SemVersion currentVersion,
        ReleaseDescriptor release,
        bool fromCache,
        DateTimeOffset checkedAtUtc)
    {
        int cmp = release.Version.CompareTo(currentVersion);
        return new UpdateCheckResult
        {
            CurrentVersion = currentVersion.Normalized,
            LatestVersion = release.Version.Normalized,
            LatestTag = release.TagName,
            UpdateAvailable = cmp > 0,
            IsDowngrade = cmp < 0,
            IsMajorUpgrade = release.Version.IsMajorUpgradeFrom(currentVersion),
            IsPrerelease = release.IsPrerelease,
            ReleaseName = release.ReleaseName,
            ReleaseNotes = release.ReleaseNotes,
            ReleaseUrl = release.ReleaseUrl,
            PublishedAtUtc = release.PublishedAtUtc,
            AssetName = release.AssetName,
            AssetDownloadUrl = release.AssetDownloadUrl,
            ChecksumDownloadUrl = release.ChecksumDownloadUrl,
            SourceLabel = release.SourceLabel,
            FromCache = fromCache,
            CheckedAtUtc = checkedAtUtc,
        };
    }

    private static UpdateCheckResult BuildCheckResultFromCache(
        SemVersion currentVersion,
        SemVersion cachedLatest,
        UpdateStateSnapshot cached,
        string assetName,
        string sourceKey)
    {
        int cmp = cachedLatest.CompareTo(currentVersion);
        string tag = string.IsNullOrWhiteSpace(cached.LatestTag) ? cachedLatest.TagName : cached.LatestTag;
        return new UpdateCheckResult
        {
            CurrentVersion = currentVersion.Normalized,
            LatestVersion = cachedLatest.Normalized,
            LatestTag = tag,
            UpdateAvailable = cmp > 0,
            IsDowngrade = cmp < 0,
            IsMajorUpgrade = cachedLatest.IsMajorUpgradeFrom(currentVersion),
            IsPrerelease = cached.IsPrerelease,
            ReleaseName = tag,
            ReleaseNotes = cached.ReleaseNotes ?? string.Empty,
            ReleaseUrl = cached.ReleaseUrl ?? string.Empty,
            PublishedAtUtc = cached.PublishedAtUtc,
            AssetName = assetName,
            AssetDownloadUrl = string.Empty,
            ChecksumDownloadUrl = string.Empty,
            SourceLabel = sourceKey,
            FromCache = true,
            CheckedAtUtc = cached.LastCheckedUtc ?? DateTimeOffset.UtcNow,
        };
    }

    private static string? ResolveTargetExecutablePath(string? explicitPath)
    {
        string? raw = string.IsNullOrWhiteSpace(explicitPath) ? Environment.ProcessPath : explicitPath;
        return string.IsNullOrWhiteSpace(raw) ? null : Path.GetFullPath(raw);
    }

    private static bool CanWriteToDirectory(string directory)
    {
        string probePath = Path.Combine(directory, $".inver-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using FileStream stream = new(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Close();
            File.Delete(probePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// 版本检查选项。
/// </summary>
public sealed class UpdateCheckOptions
{
    /// <summary>
    /// 可选显式目标版本（支持指定版本或回滚）。
    /// </summary>
    public string? TargetVersion { get; init; }

    /// <summary>
    /// 是否将预发布版本纳入检查范围。
    /// </summary>
    public bool IncludePrerelease { get; init; }

    /// <summary>
    /// 可选镜像或本地测试目录源覆写。
    /// </summary>
    public string? SourceOverride { get; init; }

    /// <summary>
    /// 是否启用 24 小时冷却缓存（仅对常规稳定版检查生效）。
    /// </summary>
    public bool UseCooldownCache { get; init; }

    /// <summary>
    /// 检查成功后是否更新本地 <c>update-state.json</c> 缓存。
    /// </summary>
    public bool PersistState { get; init; } = true;

    /// <summary>
    /// 可选自定义冷却时长；为空时使用默认 24 小时。
    /// </summary>
    public TimeSpan? Cooldown { get; init; }

    /// <summary>
    /// 可选网络超时时间。
    /// </summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>
/// 版本检查结果（可供 CLI、TUI 与 JSON 输出直接消费）。
/// </summary>
public sealed class UpdateCheckResult
{
    /// <summary>
    /// 当前运行版本号。
    /// </summary>
    public required string CurrentVersion { get; init; }

    /// <summary>
    /// 目标/最新版本号。
    /// </summary>
    public required string LatestVersion { get; init; }

    /// <summary>
    /// 目标 Release 标签名。
    /// </summary>
    public required string LatestTag { get; init; }

    /// <summary>
    /// 目标版本是否严格高于当前版本。
    /// </summary>
    public bool UpdateAvailable { get; init; }

    /// <summary>
    /// 目标版本是否严格低于当前版本（回滚场景）。
    /// </summary>
    public bool IsDowngrade { get; init; }

    /// <summary>
    /// 目标版本相对于当前版本是否跨主版本升级。
    /// </summary>
    public bool IsMajorUpgrade { get; init; }

    /// <summary>
    /// 目标版本是否为预发布版本。
    /// </summary>
    public bool IsPrerelease { get; init; }

    /// <summary>
    /// Release 标题。
    /// </summary>
    public string ReleaseName { get; init; } = string.Empty;

    /// <summary>
    /// Release 说明摘要。
    /// </summary>
    public string ReleaseNotes { get; init; } = string.Empty;

    /// <summary>
    /// Release 页面地址。
    /// </summary>
    public string ReleaseUrl { get; init; } = string.Empty;

    /// <summary>
    /// 发布时间（UTC）。
    /// </summary>
    public DateTimeOffset? PublishedAtUtc { get; init; }

    /// <summary>
    /// 对应当前平台的资产文件名。
    /// </summary>
    public string AssetName { get; init; } = string.Empty;

    /// <summary>
    /// 资产下载地址（纯缓存命中结果可能为空，需要实时刷新后下载）。
    /// </summary>
    public string AssetDownloadUrl { get; init; } = string.Empty;

    /// <summary>
    /// 校验清单下载地址。
    /// </summary>
    public string ChecksumDownloadUrl { get; init; } = string.Empty;

    /// <summary>
    /// 发布源展示标识。
    /// </summary>
    public string SourceLabel { get; init; } = string.Empty;

    /// <summary>
    /// 本次结果是否命中本地冷却缓存。
    /// </summary>
    public bool FromCache { get; init; }

    /// <summary>
    /// 检查时间（UTC）。
    /// </summary>
    public DateTimeOffset CheckedAtUtc { get; init; }
}

/// <summary>
/// 原地自更新环境门禁判定原因。
/// </summary>
public enum SelfUpdateGuardReason
{
    /// <summary>
    /// 满足全部安全条件，允许原地自更新。
    /// </summary>
    Ready,

    /// <summary>
    /// 无法定位当前进程对应的可执行文件路径。
    /// </summary>
    ExecutablePathUnknown,

    /// <summary>
    /// 当前通过 <c>dotnet</c> 宿主运行（例如 <c>dotnet run</c>），禁止原地覆盖宿主程序。
    /// </summary>
    RunningUnderDotnetHost,

    /// <summary>
    /// 当前目录存在开发态或非单文件部署标识文件（<c>.deps.json</c> / <c>.runtimeconfig.json</c>），禁止原地替换。
    /// </summary>
    NotSingleFileBuild,

    /// <summary>
    /// 当前用户对目标安装目录缺少写入权限。
    /// </summary>
    TargetDirectoryNotWritable,
}

/// <summary>
/// 原地自更新环境安全检查结果。
/// </summary>
public sealed class SelfUpdateTargetGuard
{
    /// <summary>
    /// 是否允许执行原地自更新。
    /// </summary>
    public bool CanSelfUpdate { get; init; }

    /// <summary>
    /// 允许或阻断的具体原因。
    /// </summary>
    public SelfUpdateGuardReason Reason { get; init; }

    /// <summary>
    /// 解析到的目标可执行文件绝对路径。
    /// </summary>
    public string ExecutablePath { get; init; } = string.Empty;
}

/// <summary>
/// 当运行环境不满足原地自更新安全门禁时抛出的结构化异常。
/// </summary>
public sealed class SelfUpdateGuardException : InvalidOperationException
{
    /// <summary>
    /// 使用门禁结果初始化异常。
    /// </summary>
    /// <param name="guard">门禁检查结果。</param>
    public SelfUpdateGuardException(SelfUpdateTargetGuard guard)
        : base(BuildDefaultMessage(guard))
    {
        Guard = guard;
    }

    /// <summary>
    /// 触发阻断的门禁结果详情。
    /// </summary>
    public SelfUpdateTargetGuard Guard { get; }

    private static string BuildDefaultMessage(SelfUpdateTargetGuard guard) => guard.Reason switch
    {
        SelfUpdateGuardReason.RunningUnderDotnetHost => "当前处于 dotnet 宿主开发运行态，禁止执行原地自更新。",
        SelfUpdateGuardReason.NotSingleFileBuild => "当前运行目录为非单文件构建，禁止执行原地自更新。",
        SelfUpdateGuardReason.TargetDirectoryNotWritable => $"当前用户对安装目录没有写入权限: {guard.ExecutablePath}",
        _ => "无法识别当前可执行文件路径，无法执行原地自更新。",
    };
}

/// <summary>
/// 新下载二进制试跑 <c>--version</c> 的结果。
/// </summary>
public sealed class BinaryProbeResult
{
    /// <summary>
    /// 试跑是否成功且解析出合法版本号。
    /// </summary>
    public bool IsSuccess { get; init; }

    /// <summary>
    /// 新二进制实际回报的语义版本号。
    /// </summary>
    public SemVersion? ReportedVersion { get; init; }

    /// <summary>
    /// 失败时的错误摘要。
    /// </summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 更新后由新二进制只读检测到的待升级 AI Agent 规则挂载条目。
/// </summary>
public sealed class OutdatedAgentRuleHint
{
    /// <summary>
    /// Agent 显示名称。
    /// </summary>
    public required string AgentName { get; init; }

    /// <summary>
    /// 本机已挂载的旧规则块版本号。
    /// </summary>
    public int InstalledRuleVersion { get; init; }

    /// <summary>
    /// 新版本 Inver 内置的目标规则块版本号。
    /// </summary>
    public int TargetRuleVersion { get; init; }
}

/// <summary>
/// 原地自更新完成后的结构化结果摘要。
/// </summary>
public sealed class SelfUpdateApplyResult
{
    /// <summary>
    /// 更新前的旧版本号。
    /// </summary>
    public required string PreviousVersion { get; init; }

    /// <summary>
    /// 已安装的新版本号。
    /// </summary>
    public required string InstalledVersion { get; init; }

    /// <summary>
    /// 已安装的新标签名。
    /// </summary>
    public required string InstalledTag { get; init; }

    /// <summary>
    /// 被替换的可执行文件绝对路径。
    /// </summary>
    public required string ExecutablePath { get; init; }

    /// <summary>
    /// Windows 替换生成的旧文件备份路径（Unix 为 <c>null</c>）。
    /// </summary>
    public string? BackupPath { get; init; }

    /// <summary>
    /// 校验通过的 64 位 SHA-256 哈希。
    /// </summary>
    public required string VerifiedSha256 { get; init; }

    /// <summary>
    /// 由新二进制只读探测到的已挂载但需升级的 AI Agent 规则列表。
    /// </summary>
    public IReadOnlyList<OutdatedAgentRuleHint> OutdatedAgentRules { get; init; } = [];
}
