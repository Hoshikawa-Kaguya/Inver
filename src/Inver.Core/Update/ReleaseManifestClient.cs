using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Inver.Core.Update;

/// <summary>
/// 负责从官方 GitHub Releases、自定义镜像基址或本地目录源查询版本元数据、解析校验清单并流式下载发布产物。
/// </summary>
public sealed class ReleaseManifestClient : IDisposable
{
    /// <summary>
    /// 官方 GitHub 仓库所有者。
    /// </summary>
    public const string DEFAULT_REPO_OWNER = "Hoshikawa-Kaguya";

    /// <summary>
    /// 官方 GitHub 仓库名称。
    /// </summary>
    public const string DEFAULT_REPO_NAME = "Inver";

    /// <summary>
    /// 官方 GitHub 仓库 Web 根地址。
    /// </summary>
    public const string DEFAULT_GITHUB_WEB_BASE = "https://github.com/Hoshikawa-Kaguya/Inver";

    /// <summary>
    /// 官方 GitHub Releases REST API 根地址。
    /// </summary>
    public const string DEFAULT_GITHUB_API_BASE = "https://api.github.com/repos/Hoshikawa-Kaguya/Inver";

    /// <summary>
    /// 用于覆写发布镜像源或本地测试目录源的环境变量名。
    /// </summary>
    public const string RELEASE_BASE_URL_ENV_VAR = "INVER_RELEASE_BASE_URL";

    /// <summary>
    /// 可选透传给 GitHub API 以提升限流配额的令牌环境变量名。
    /// </summary>
    public const string GITHUB_TOKEN_ENV_VAR = "GITHUB_TOKEN";

    /// <summary>
    /// 统一发布的 SHA-256 校验清单文件名。
    /// </summary>
    public const string CHECKSUM_FILE_NAME = "SHA256SUMS.txt";

    /// <summary>
    /// 自定义镜像或本地目录源可选提供的最新 release 清单文件名。
    /// </summary>
    public const string LATEST_MANIFEST_FILE_NAME = "latest.json";

    /// <summary>
    /// 默认版本元数据检查超时秒数。
    /// </summary>
    public const int DEFAULT_CHECK_TIMEOUT_SECONDS = 10;

    /// <summary>
    /// 默认单文件二进制下载超时分钟数。
    /// </summary>
    public const int DEFAULT_DOWNLOAD_TIMEOUT_MINUTES = 10;

    private const int DOWNLOAD_BUFFER_SIZE = 81_920;
    private const int MAX_RELEASE_NOTES_LENGTH = 2_400;
    private const int SHA256_HEX_LENGTH = 64;

    private readonly HttpClient _httpClient;
    private readonly HttpClient _noRedirectClient;
    private readonly bool _ownsHttpClients;
    private readonly string _userAgentVersion;

    /// <summary>
    /// 初始化发布清单客户端；未注入自定义消息处理器时自动创建遵循系统代理的 HTTP 客户端。
    /// </summary>
    /// <param name="httpClient">可选外部 HTTP 客户端（用于测试或调用方托管生命周期）。</param>
    /// <param name="noRedirectClient">可选禁用自动重定向的 HTTP 客户端（用于 GitHub API 限流回退）。</param>
    /// <param name="userAgentVersion">请求头中上报的当前 Inver 版本号。</param>
    public ReleaseManifestClient(
        HttpClient? httpClient = null,
        HttpClient? noRedirectClient = null,
        string? userAgentVersion = null)
    {
        _userAgentVersion = string.IsNullOrWhiteSpace(userAgentVersion)
            ? InverVersion.Current
            : userAgentVersion.Trim();

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _noRedirectClient = noRedirectClient ?? httpClient;
            _ownsHttpClients = false;
            return;
        }

        SocketsHttpHandler standardHandler = new()
        {
            UseProxy = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        _httpClient = new HttpClient(standardHandler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(DEFAULT_DOWNLOAD_TIMEOUT_MINUTES),
        };

        SocketsHttpHandler noRedirectHandler = new()
        {
            UseProxy = true,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        _noRedirectClient = new HttpClient(noRedirectHandler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(DEFAULT_CHECK_TIMEOUT_SECONDS),
        };
        _ownsHttpClients = true;
    }

    /// <summary>
    /// 解析当前运行环境对应的标准 .NET 发布 RID（6 平台之一）。
    /// </summary>
    /// <returns>标准 RID 字符串（如 <c>win-x64</c>、<c>linux-arm64</c>、<c>osx-arm64</c>）。</returns>
    public static string ResolveCurrentRuntimeIdentifier()
    {
        string osPrefix = ResolveOsPrefix();
        string archSuffix = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException($"不支持的处理器架构: {RuntimeInformation.OSArchitecture}"),
        };

        return $"{osPrefix}-{archSuffix}";
    }

    /// <summary>
    /// 按官方单文件发布命名规范构造指定 RID 对应的 Release 资产文件名。
    /// </summary>
    /// <param name="runtimeIdentifier">目标平台 RID。</param>
    /// <returns>资产文件名（如 <c>inver-win-x64.exe</c> 或 <c>inver-linux-x64</c>）。</returns>
    public static string GetAssetFileName(string runtimeIdentifier)
    {
        if (string.IsNullOrWhiteSpace(runtimeIdentifier))
        {
            throw new ArgumentException("目标平台 RID 不能为空。", nameof(runtimeIdentifier));
        }

        string normalized = runtimeIdentifier.Trim().ToLowerInvariant();
        return normalized.StartsWith("win-", StringComparison.Ordinal)
            ? $"inver-{normalized}.exe"
            : $"inver-{normalized}";
    }

    /// <summary>
    /// 解析生效的发布源覆写地址（优先级：显式参数 &gt; 环境变量 <see cref="RELEASE_BASE_URL_ENV_VAR"/> &gt; 官方 GitHub）。
    /// </summary>
    /// <param name="explicitSource">命令行或调用方显式传入的源地址或本地目录。</param>
    /// <returns>覆写源地址；使用官方 GitHub 时返回 <c>null</c>。</returns>
    public static string? ResolveSourceOverride(string? explicitSource)
    {
        if (!string.IsNullOrWhiteSpace(explicitSource))
        {
            return explicitSource.Trim();
        }

        string? envSource = Environment.GetEnvironmentVariable(RELEASE_BASE_URL_ENV_VAR);
        return string.IsNullOrWhiteSpace(envSource) ? null : envSource.Trim();
    }

    /// <summary>
    /// 解析标准 <c>SHA256SUMS.txt</c> 校验清单，返回「文件名 → 小写 64 位十六进制哈希」查找表。
    /// </summary>
    /// <param name="manifestContent">校验清单原始文本。</param>
    /// <returns>忽略大小写的文件名到 SHA-256 哈希映射。</returns>
    public static Dictionary<string, string> ParseChecksumManifest(string manifestContent)
    {
        Dictionary<string, string> checksums = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(manifestContent))
        {
            return checksums;
        }

        using StringReader reader = new(manifestContent);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int splitIdx = line.IndexOfAny([' ', '\t']);
            if (splitIdx <= 0)
            {
                continue;
            }

            string rawHash = line[..splitIdx].Trim();
            string rawName = line[(splitIdx + 1)..].Trim();
            if (rawName.StartsWith('*'))
            {
                rawName = rawName[1..].Trim();
            }

            if (!IsValidSha256Hex(rawHash) || string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            string fileName = Path.GetFileName(rawName.Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                checksums[fileName] = rawHash.ToLowerInvariant();
            }
        }

        return checksums;
    }

    /// <summary>
    /// 流式计算指定文件的 SHA-256 十六进制小写摘要，避免将整个单文件一次性读入内存。
    /// </summary>
    /// <param name="filePath">目标文件路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>64 位小写十六进制哈希字符串。</returns>
    public static async Task<string> ComputeFileSha256Async(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        await using FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: DOWNLOAD_BUFFER_SIZE,
            useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// 查询目标版本对应的发布元数据与下载链接。
    /// </summary>
    /// <param name="options">查询参数（通道、目标版本、源覆写、RID、超时）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>规范化的发布描述对象。</returns>
    public async Task<ReleaseDescriptor> FetchReleaseAsync(
        ReleaseQueryOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        string rid = string.IsNullOrWhiteSpace(options.RuntimeIdentifier)
            ? ResolveCurrentRuntimeIdentifier()
            : options.RuntimeIdentifier.Trim();
        string assetName = GetAssetFileName(rid);
        string? sourceOverride = ResolveSourceOverride(options.SourceOverride);
        TimeSpan timeout = options.Timeout ?? TimeSpan.FromSeconds(DEFAULT_CHECK_TIMEOUT_SECONDS);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        if (!string.IsNullOrWhiteSpace(sourceOverride))
        {
            if (TryResolveLocalDirectory(sourceOverride, out string? localDir))
            {
                return await FetchFromLocalDirectoryAsync(localDir!, options.TargetVersion, assetName, timeoutCts.Token); // SAFE: TryResolveLocalDirectory 返回 true 时 localDir 非空。
            }

            return await FetchFromCustomHttpSourceAsync(sourceOverride, options.TargetVersion, assetName, timeoutCts.Token);
        }

        return await FetchFromGitHubAsync(options.TargetVersion, options.IncludePrerelease, assetName, timeoutCts.Token);
    }

    /// <summary>
    /// 下载文本内容（统一兼容 HTTP/HTTPS 与本地 <c>file://</c> 源）。
    /// </summary>
    /// <param name="uriOrPath">目标链接或本地路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>UTF-8 文本内容。</returns>
    public async Task<string> DownloadTextAsync(string uriOrPath, CancellationToken cancellationToken = default)
    {
        if (TryResolveLocalFilePath(uriOrPath, out string? localFile))
        {
            if (!File.Exists(localFile))
            {
                throw new FileNotFoundException($"本地发布清单文件不存在: {localFile}", localFile);
            }

            return await File.ReadAllTextAsync(localFile!, Inver.Core.Configuration.InverFileStore.Utf8NoBom, cancellationToken); // SAFE: TryResolveLocalFilePath 为 true 时路径非空。
        }

        using HttpRequestMessage request = CreateHttpRequest(HttpMethod.Get, uriOrPath, acceptGitHubJson: false);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccessOrThrowReadable(response, uriOrPath);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>
    /// 将远端或本地源资产流式下载至目标临时文件并持续上报进度。
    /// </summary>
    /// <param name="uriOrPath">下载源地址。</param>
    /// <param name="destinationPath">目标本地文件路径。</param>
    /// <param name="progress">可选进度回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DownloadFileAsync(
        string uriOrPath,
        string destinationPath,
        IProgress<UpdateProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (TryResolveLocalFilePath(uriOrPath, out string? localFile))
        {
            if (!File.Exists(localFile))
            {
                throw new FileNotFoundException($"本地发布资产文件不存在: {localFile}", localFile);
            }

            await CopyStreamWithProgressAsync(localFile!, destinationPath, progress, cancellationToken); // SAFE: TryResolveLocalFilePath 为 true 时路径非空。
            return;
        }

        using HttpRequestMessage request = CreateHttpRequest(HttpMethod.Get, uriOrPath, acceptGitHubJson: false);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccessOrThrowReadable(response, uriOrPath);

        long? totalBytes = response.Content.Headers.ContentLength;
        await using Stream sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await WriteStreamWithProgressAsync(sourceStream, destinationPath, totalBytes, progress, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_ownsHttpClients)
        {
            return;
        }

        _httpClient.Dispose();
        _noRedirectClient.Dispose();
    }

    private async Task<ReleaseDescriptor> FetchFromGitHubAsync(
        string? targetVersion,
        bool includePrerelease,
        string assetName,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(targetVersion))
        {
            SemVersion parsedTarget = SemVersion.Parse(targetVersion);
            string tag = parsedTarget.TagName;
            string tagApiUrl = $"{DEFAULT_GITHUB_API_BASE}/releases/tags/{tag}";

            (ReleaseDescriptor? fromApi, bool rateLimited) = await TryFetchGitHubSingleReleaseApiAsync(
                tagApiUrl,
                assetName,
                cancellationToken);
            if (fromApi is not null)
            {
                return fromApi;
            }

            if (rateLimited)
            {
                return BuildDirectGitHubDescriptor(parsedTarget, assetName);
            }

            throw new InvalidOperationException($"未在官方 GitHub Releases 找到版本 {tag}。");
        }

        if (includePrerelease)
        {
            string listUrl = $"{DEFAULT_GITHUB_API_BASE}/releases?per_page=20";
            using HttpRequestMessage request = CreateHttpRequest(HttpMethod.Get, listUrl, acceptGitHubJson: true);
            using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            EnsureSuccessOrThrowReadable(response, listUrl);

            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            ReleaseDescriptor? best = ParseHighestReleaseFromArrayJson(json, assetName, DEFAULT_GITHUB_WEB_BASE);
            if (best is null)
            {
                throw new InvalidOperationException("官方 GitHub Releases 中尚未找到可解析的发布版本。");
            }

            return best;
        }

        string latestApiUrl = $"{DEFAULT_GITHUB_API_BASE}/releases/latest";
        (ReleaseDescriptor? latestFromApi, bool latestRateLimited) = await TryFetchGitHubSingleReleaseApiAsync(
            latestApiUrl,
            assetName,
            cancellationToken);
        if (latestFromApi is not null)
        {
            return latestFromApi;
        }

        if (latestRateLimited)
        {
            return await FetchLatestViaGitHubRedirectFallbackAsync(assetName, cancellationToken);
        }

        throw new InvalidOperationException("官方 GitHub Releases 尚未发布任何正式版本。");
    }

    private async Task<(ReleaseDescriptor? Release, bool RateLimited)> TryFetchGitHubSingleReleaseApiAsync(
        string apiUrl,
        string assetName,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = CreateHttpRequest(HttpMethod.Get, apiUrl, acceptGitHubJson: true);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            return (null, true);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return (null, false);
        }

        EnsureSuccessOrThrowReadable(response, apiUrl);
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        ReleaseDescriptor descriptor = ParseSingleReleaseJson(json, assetName, DEFAULT_GITHUB_WEB_BASE, "GitHub Releases");
        return (descriptor, false);
    }

    private async Task<ReleaseDescriptor> FetchLatestViaGitHubRedirectFallbackAsync(
        string assetName,
        CancellationToken cancellationToken)
    {
        string redirectProbeUrl = $"{DEFAULT_GITHUB_WEB_BASE}/releases/latest";
        using HttpRequestMessage request = CreateHttpRequest(HttpMethod.Get, redirectProbeUrl, acceptGitHubJson: false);
        using HttpResponseMessage response = await _noRedirectClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        Uri? location = response.Headers.Location;
        if (location is null)
        {
            throw new InvalidOperationException("GitHub API 限流且 releases/latest 重定向探测未返回目标标签。");
        }

        string locationText = location.IsAbsoluteUri
            ? location.AbsoluteUri
            : new Uri(new Uri(DEFAULT_GITHUB_WEB_BASE + "/"), location).AbsoluteUri;
        string? tag = ExtractTagFromReleaseUrl(locationText);
        if (string.IsNullOrWhiteSpace(tag) || !SemVersion.TryParse(tag, out SemVersion? version))
        {
            throw new InvalidOperationException($"无法从 GitHub 重定向地址解析版本号: {locationText}");
        }

        return BuildDirectGitHubDescriptor(version, assetName);
    }

    private static ReleaseDescriptor BuildDirectGitHubDescriptor(SemVersion version, string assetName)
    {
        string tag = version.TagName;
        string downloadBase = $"{DEFAULT_GITHUB_WEB_BASE}/releases/download/{tag}";
        return new ReleaseDescriptor
        {
            Version = version,
            TagName = tag,
            ReleaseName = tag,
            ReleaseNotes = string.Empty,
            IsPrerelease = version.IsPrerelease,
            ReleaseUrl = $"{DEFAULT_GITHUB_WEB_BASE}/releases/tag/{tag}",
            PublishedAtUtc = null,
            AssetName = assetName,
            AssetDownloadUrl = $"{downloadBase}/{assetName}",
            ChecksumDownloadUrl = $"{downloadBase}/{CHECKSUM_FILE_NAME}",
            SourceLabel = "GitHub Releases",
        };
    }

    private async Task<ReleaseDescriptor> FetchFromCustomHttpSourceAsync(
        string baseUrl,
        string? targetVersion,
        string assetName,
        CancellationToken cancellationToken)
    {
        string trimmedBase = baseUrl.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(targetVersion))
        {
            SemVersion parsed = SemVersion.Parse(targetVersion);
            string tag = parsed.TagName;
            string nestedChecksum = $"{trimmedBase}/releases/download/{tag}/{CHECKSUM_FILE_NAME}";
            bool useNested = await ProbeHttpExistsAsync(nestedChecksum, cancellationToken);
            string assetBase = useNested ? $"{trimmedBase}/releases/download/{tag}" : trimmedBase;

            return new ReleaseDescriptor
            {
                Version = parsed,
                TagName = tag,
                ReleaseName = tag,
                ReleaseNotes = string.Empty,
                IsPrerelease = parsed.IsPrerelease,
                ReleaseUrl = assetBase,
                PublishedAtUtc = null,
                AssetName = assetName,
                AssetDownloadUrl = $"{assetBase}/{assetName}",
                ChecksumDownloadUrl = $"{assetBase}/{CHECKSUM_FILE_NAME}",
                SourceLabel = trimmedBase,
            };
        }

        string manifestUrl = trimmedBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? trimmedBase
            : $"{trimmedBase}/{LATEST_MANIFEST_FILE_NAME}";
        string effectiveBase = trimmedBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? trimmedBase[..trimmedBase.LastIndexOf('/')]
            : trimmedBase;

        string json = await DownloadTextAsync(manifestUrl, cancellationToken);
        return ParseSingleReleaseJson(json, assetName, effectiveBase, effectiveBase);
    }

    private static async Task<ReleaseDescriptor> FetchFromLocalDirectoryAsync(
        string localDirectory,
        string? targetVersion,
        string assetName,
        CancellationToken cancellationToken)
    {
        string effectiveDir = localDirectory;
        if (!string.IsNullOrWhiteSpace(targetVersion))
        {
            SemVersion parsed = SemVersion.Parse(targetVersion);
            string versionSubDir = Path.Combine(localDirectory, parsed.TagName);
            if (Directory.Exists(versionSubDir))
            {
                effectiveDir = versionSubDir;
            }

            string manifestInDir = Path.Combine(effectiveDir, LATEST_MANIFEST_FILE_NAME);
            if (File.Exists(manifestInDir))
            {
                string jsonText = await File.ReadAllTextAsync(manifestInDir, Inver.Core.Configuration.InverFileStore.Utf8NoBom, cancellationToken);
                ReleaseDescriptor fromJson = ParseSingleReleaseJson(jsonText, assetName, new Uri(EnsureTrailingSeparator(effectiveDir)).AbsoluteUri, effectiveDir);
                if (fromJson.Version == parsed)
                {
                    return fromJson;
                }
            }

            return new ReleaseDescriptor
            {
                Version = parsed,
                TagName = parsed.TagName,
                ReleaseName = parsed.TagName,
                ReleaseNotes = string.Empty,
                IsPrerelease = parsed.IsPrerelease,
                ReleaseUrl = effectiveDir,
                PublishedAtUtc = null,
                AssetName = assetName,
                AssetDownloadUrl = new Uri(Path.Combine(effectiveDir, assetName)).AbsoluteUri,
                ChecksumDownloadUrl = new Uri(Path.Combine(effectiveDir, CHECKSUM_FILE_NAME)).AbsoluteUri,
                SourceLabel = effectiveDir,
            };
        }

        string latestManifestPath = Path.Combine(effectiveDir, LATEST_MANIFEST_FILE_NAME);
        if (!File.Exists(latestManifestPath))
        {
            throw new FileNotFoundException($"本地发布源缺少 {LATEST_MANIFEST_FILE_NAME}: {latestManifestPath}", latestManifestPath);
        }

        string json = await File.ReadAllTextAsync(latestManifestPath, Inver.Core.Configuration.InverFileStore.Utf8NoBom, cancellationToken);
        string baseUri = new Uri(EnsureTrailingSeparator(effectiveDir)).AbsoluteUri.TrimEnd('/');
        return ParseSingleReleaseJson(json, assetName, baseUri, effectiveDir);
    }

    private async Task<bool> ProbeHttpExistsAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage request = CreateHttpRequest(HttpMethod.Head, url, acceptGitHubJson: false);
            using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private static ReleaseDescriptor? ParseHighestReleaseFromArrayJson(
        string json,
        string assetName,
        string fallbackBaseUrl)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        ReleaseDescriptor? best = null;
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            if (GetOptionalBool(item, "draft"))
            {
                continue;
            }

            if (!TryParseReleaseElement(item, assetName, fallbackBaseUrl, "GitHub Releases", out ReleaseDescriptor? candidate))
            {
                continue;
            }

            if (best is null || candidate!.Version > best.Version) // SAFE: TryParseReleaseElement 为 true 时 candidate 非空。
            {
                best = candidate;
            }
        }

        return best;
    }

    private static ReleaseDescriptor ParseSingleReleaseJson(
        string json,
        string assetName,
        string fallbackBaseUrl,
        string sourceLabel)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!TryParseReleaseElement(doc.RootElement, assetName, fallbackBaseUrl, sourceLabel, out ReleaseDescriptor? descriptor))
        {
            throw new InvalidDataException($"无法解析发布清单中的有效语义版本号（源: {sourceLabel}）。");
        }

        return descriptor!; // SAFE: TryParseReleaseElement 返回 true 时 descriptor 非空。
    }

    private static bool TryParseReleaseElement(
        JsonElement element,
        string assetName,
        string fallbackBaseUrl,
        string sourceLabel,
        out ReleaseDescriptor? descriptor)
    {
        descriptor = null;
        string? rawTag = GetOptionalString(element, "tag_name") ?? GetOptionalString(element, "version");
        if (string.IsNullOrWhiteSpace(rawTag) || !SemVersion.TryParse(rawTag, out SemVersion? version))
        {
            return false;
        }

        string tag = rawTag.Trim();
        string releaseName = GetOptionalString(element, "name") ?? tag;
        string rawBody = GetOptionalString(element, "body") ?? string.Empty;
        string releaseNotes = TruncateReleaseNotes(rawBody);
        bool isPrerelease = GetOptionalBool(element, "prerelease") || version.IsPrerelease;
        string releaseUrl = GetOptionalString(element, "html_url") ?? $"{fallbackBaseUrl.TrimEnd('/')}/releases/tag/{tag}";
        DateTimeOffset? publishedAt = TryGetOptionalTimestamp(element, "published_at");

        string? assetUrl = null;
        string? checksumUrl = null;

        if (element.TryGetProperty("assets", out JsonElement assetsElem) && assetsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsElem.EnumerateArray())
            {
                string? name = GetOptionalString(asset, "name");
                string? downloadUrl = GetOptionalString(asset, "browser_download_url") ?? GetOptionalString(asset, "url");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl))
                {
                    continue;
                }

                if (string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase))
                {
                    assetUrl = downloadUrl;
                }
                else if (string.Equals(name, CHECKSUM_FILE_NAME, StringComparison.OrdinalIgnoreCase))
                {
                    checksumUrl = downloadUrl;
                }
            }
        }

        string trimmedBase = fallbackBaseUrl.TrimEnd('/');
        bool isGitHubWebBase = string.Equals(trimmedBase, DEFAULT_GITHUB_WEB_BASE, StringComparison.OrdinalIgnoreCase);
        string defaultAssetBase = isGitHubWebBase
            ? $"{trimmedBase}/releases/download/{tag}"
            : trimmedBase;

        descriptor = new ReleaseDescriptor
        {
            Version = version,
            TagName = tag,
            ReleaseName = releaseName,
            ReleaseNotes = releaseNotes,
            IsPrerelease = isPrerelease,
            ReleaseUrl = releaseUrl,
            PublishedAtUtc = publishedAt,
            AssetName = assetName,
            AssetDownloadUrl = assetUrl ?? $"{defaultAssetBase}/{assetName}",
            ChecksumDownloadUrl = checksumUrl ?? $"{defaultAssetBase}/{CHECKSUM_FILE_NAME}",
            SourceLabel = sourceLabel,
        };
        return true;
    }

    private HttpRequestMessage CreateHttpRequest(HttpMethod method, string url, bool acceptGitHubJson)
    {
        HttpRequestMessage request = new(method, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Inver", SanitizeUserAgentVersion(_userAgentVersion)));

        if (acceptGitHubJson)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            string? token = Environment.GetEnvironmentVariable(GITHUB_TOKEN_ENV_VAR);
            if (!string.IsNullOrWhiteSpace(token)
                && url.StartsWith(DEFAULT_GITHUB_API_BASE, StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            }
        }

        return request;
    }

    private static string SanitizeUserAgentVersion(string version)
    {
        ReadOnlySpan<char> span = version.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return "0.0.0";
        }

        foreach (char ch in span)
        {
            if (char.IsWhiteSpace(ch) || ch == '/')
            {
                return "0.0.0";
            }
        }

        return span.ToString();
    }

    private static void EnsureSuccessOrThrowReadable(HttpResponseMessage response, string url)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw new HttpRequestException(
            $"请求发布源失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）: {url}",
            inner: null,
            statusCode: response.StatusCode);
    }

    private static async Task CopyStreamWithProgressAsync(
        string sourcePath,
        string destinationPath,
        IProgress<UpdateProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        await using FileStream sourceStream = new(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: DOWNLOAD_BUFFER_SIZE,
            useAsync: true);
        await WriteStreamWithProgressAsync(sourceStream, destinationPath, sourceStream.Length, progress, cancellationToken);
    }

    private static async Task WriteStreamWithProgressAsync(
        Stream sourceStream,
        string destinationPath,
        long? totalBytes,
        IProgress<UpdateProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(DOWNLOAD_BUFFER_SIZE);
        try
        {
            await using FileStream destinationStream = new(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: DOWNLOAD_BUFFER_SIZE,
                useAsync: true);

            long downloadedBytes = 0;
            int readBytes;
            while ((readBytes = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                await destinationStream.WriteAsync(buffer.AsMemory(0, readBytes), cancellationToken);
                downloadedBytes += readBytes;
                progress?.Report(new UpdateProgressReport
                {
                    Stage = UpdateProgressStage.Downloading,
                    BytesReceived = downloadedBytes,
                    TotalBytes = totalBytes,
                });
            }

            await destinationStream.FlushAsync(cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ResolveOsPrefix()
    {
        if (OperatingSystem.IsWindows())
        {
            return "win";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "osx";
        }

        if (OperatingSystem.IsLinux())
        {
            return "linux";
        }

        throw new PlatformNotSupportedException($"不支持的操作系统平台: {RuntimeInformation.OSDescription}");
    }

    private static string? ExtractTagFromReleaseUrl(string url)
    {
        const string MARKER = "/releases/tag/";
        int idx = url.IndexOf(MARKER, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        string tail = url[(idx + MARKER.Length)..];
        int endIdx = tail.IndexOfAny(['?', '#', '/']);
        string rawTag = endIdx >= 0 ? tail[..endIdx] : tail;
        return Uri.UnescapeDataString(rawTag).Trim();
    }

    private static bool TryResolveLocalDirectory(string source, out string? localDirectory)
    {
        localDirectory = null;
        if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            string localPath = uri.LocalPath;
            if (Directory.Exists(localPath))
            {
                localDirectory = Path.GetFullPath(localPath);
                return true;
            }

            return false;
        }

        if (!source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(source))
        {
            localDirectory = Path.GetFullPath(source);
            return true;
        }

        return false;
    }

    private static bool TryResolveLocalFilePath(string uriOrPath, out string? localFilePath)
    {
        localFilePath = null;
        if (Uri.TryCreate(uriOrPath, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            localFilePath = Path.GetFullPath(uri.LocalPath);
            return true;
        }

        if (!uriOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !uriOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            localFilePath = Path.GetFullPath(uriOrPath);
            return true;
        }

        return false;
    }

    private static string EnsureTrailingSeparator(string directoryPath) =>
        directoryPath.EndsWith(Path.DirectorySeparatorChar) || directoryPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? directoryPath
            : directoryPath + Path.DirectorySeparatorChar;

    private static bool IsValidSha256Hex(string candidate)
    {
        if (candidate.Length != SHA256_HEX_LENGTH)
        {
            return false;
        }

        foreach (char ch in candidate)
        {
            bool isHex = (ch is >= '0' and <= '9')
                || (ch is >= 'a' and <= 'f')
                || (ch is >= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static string TruncateReleaseNotes(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (normalized.Length <= MAX_RELEASE_NOTES_LENGTH)
        {
            return normalized;
        }

        return normalized[..MAX_RELEASE_NOTES_LENGTH].TrimEnd() + "\n...";
    }

    private static string? GetOptionalString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool GetOptionalBool(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            && prop.GetBoolean();

    private static DateTimeOffset? TryGetOptionalTimestamp(JsonElement element, string propertyName)
    {
        string? raw = GetOptionalString(element, propertyName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
            ? parsed.ToUniversalTime()
            : null;
    }
}

/// <summary>
/// 发布元数据查询参数。
/// </summary>
public sealed class ReleaseQueryOptions
{
    /// <summary>
    /// 可选显式目标版本（支持降级回滚或预发布标签，如 <c>0.2.0</c> 或 <c>v0.2.0-rc.1</c>）。
    /// </summary>
    public string? TargetVersion { get; init; }

    /// <summary>
    /// 未指定 <see cref="TargetVersion"/> 时是否将预发布版本纳入最新版筛选。
    /// </summary>
    public bool IncludePrerelease { get; init; }

    /// <summary>
    /// 可选自定义镜像基址或本地目录源路径。
    /// </summary>
    public string? SourceOverride { get; init; }

    /// <summary>
    /// 可选目标平台 RID；为空时自动识别当前运行平台。
    /// </summary>
    public string? RuntimeIdentifier { get; init; }

    /// <summary>
    /// 可选网络请求超时时间。
    /// </summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>
/// 规范化的单个发布版本元数据与下载链接。
/// </summary>
public sealed class ReleaseDescriptor
{
    /// <summary>
    /// 解析后的语义版本号。
    /// </summary>
    public required SemVersion Version { get; init; }

    /// <summary>
    /// 发布标签名（如 <c>v0.2.0</c>）。
    /// </summary>
    public required string TagName { get; init; }

    /// <summary>
    /// 发布标题。
    /// </summary>
    public required string ReleaseName { get; init; }

    /// <summary>
    /// 发布说明摘要正文。
    /// </summary>
    public required string ReleaseNotes { get; init; }

    /// <summary>
    /// 是否为预发布版本。
    /// </summary>
    public bool IsPrerelease { get; init; }

    /// <summary>
    /// 发布页链接或源地址。
    /// </summary>
    public required string ReleaseUrl { get; init; }

    /// <summary>
    /// 发布时间（UTC）。
    /// </summary>
    public DateTimeOffset? PublishedAtUtc { get; init; }

    /// <summary>
    /// 当前平台对应的单文件资产名。
    /// </summary>
    public required string AssetName { get; init; }

    /// <summary>
    /// 当前平台单文件资产的下载链接。
    /// </summary>
    public required string AssetDownloadUrl { get; init; }

    /// <summary>
    /// 对应版本的 <c>SHA256SUMS.txt</c> 校验清单下载链接。
    /// </summary>
    public required string ChecksumDownloadUrl { get; init; }

    /// <summary>
    /// 发布源展示标识。
    /// </summary>
    public required string SourceLabel { get; init; }
}

/// <summary>
/// 自更新过程中的阶段枚举。
/// </summary>
public enum UpdateProgressStage
{
    /// <summary>
    /// 正在获取并解析 SHA-256 校验清单。
    /// </summary>
    FetchingChecksum,

    /// <summary>
    /// 正在流式下载新版本单文件可执行程序。
    /// </summary>
    Downloading,

    /// <summary>
    /// 正在校验下载文件的 SHA-256 完整性。
    /// </summary>
    VerifyingChecksum,

    /// <summary>
    /// 正在试跑新二进制核验可执行性与版本号。
    /// </summary>
    VerifyingBinary,

    /// <summary>
    /// 正在执行原地原子替换。
    /// </summary>
    ReplacingBinary,

    /// <summary>
    /// 正在由新二进制只读检测已挂载 AI Agent 规则状态。
    /// </summary>
    ProbingAgentRules,
}

/// <summary>
/// 自更新执行进度回报对象。
/// </summary>
public sealed class UpdateProgressReport
{
    /// <summary>
    /// 当前所处更新阶段。
    /// </summary>
    public required UpdateProgressStage Stage { get; init; }

    /// <summary>
    /// 已下载字节数（仅在下载阶段有效）。
    /// </summary>
    public long BytesReceived { get; init; }

    /// <summary>
    /// 已知总字节数（未知时为 <c>null</c>）。
    /// </summary>
    public long? TotalBytes { get; init; }
}
