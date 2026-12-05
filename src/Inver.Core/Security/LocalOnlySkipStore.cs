using System.Text.Json;
using Inver.Core.Configuration;
using Inver.Core.Paths;

namespace Inver.Core.Security;

/// <summary>
/// 本地跳过机密（Local-Only Skip）的来源分类。
/// </summary>
public enum LocalOnlySkipKind
{
    /// <summary>
    /// 外部导入源目录中的本机机密文件（保留在源位置，导入时静默跳过）。
    /// </summary>
    ImportSource,

    /// <summary>
    /// 原位于工程上下文跟踪区内的文件，已迁入本机隔离目录 <c>secrets-local/</c> 并移出 Git 跟踪。
    /// </summary>
    WorktreeQuarantined,
}

/// <summary>
/// 单条仅存本机的本地跳过机密记录（绝不写入跨设备同步的 <c>manifest.json</c>）。
/// </summary>
public sealed class LocalOnlySkipEntry
{
    /// <summary>
    /// 本地跳过记录唯一标识。
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 所属受管工程 ID。
    /// </summary>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>
    /// 跳过来源分类。
    /// </summary>
    public LocalOnlySkipKind Kind { get; set; }

    /// <summary>
    /// 原始路径标识（导入源为完整路径，工作树隔离项为原上下文相对路径）。
    /// </summary>
    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>
    /// 当前留在本地磁盘上的绝对文件路径。
    /// </summary>
    public string LocalFilePath { get; set; } = string.Empty;

    /// <summary>
    /// 可选的开发者备注说明。
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// 标记为本地跳过的 UTC 时间。
    /// </summary>
    public DateTimeOffset MarkedAtUtc { get; set; }
}

/// <summary>
/// 存放在本机基准库根目录的本地跳过机密总台账（不纳入任何 Git 分支）。
/// </summary>
public sealed class LocalOnlySkipCatalog
{
    /// <summary>
    /// 当前台账模式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 模式版本。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 全部本机跳过记录。
    /// </summary>
    public List<LocalOnlySkipEntry> Entries { get; set; } = [];
}

/// <summary>
/// 负责读写本机 <c>&lt;VaultPath&gt;/local-skips.json</c> 的本地跳过机密台账存储（严禁上云同步）。
/// </summary>
public sealed class LocalOnlySkipStore
{
    private const string STORE_FILE_NAME = "local-skips.json";

    private readonly string _storePath;

    /// <summary>
    /// 使用本机基准库根目录初始化本地跳过台账存储。
    /// </summary>
    /// <param name="vaultRoot">本机基准库根目录。</param>
    public LocalOnlySkipStore(string vaultRoot)
    {
        if (string.IsNullOrWhiteSpace(vaultRoot))
        {
            throw new ArgumentException("Vault root cannot be empty.", nameof(vaultRoot));
        }

        _storePath = Path.Combine(Path.GetFullPath(vaultRoot), STORE_FILE_NAME);
    }

    /// <summary>
    /// 本机台账文件的绝对路径。
    /// </summary>
    public string StorePath => _storePath;

    /// <summary>
    /// 读取全部本地跳过台账；文件不存在时返回空台账。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>台账对象。</returns>
    public async Task<LocalOnlySkipCatalog> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_storePath))
        {
            return new LocalOnlySkipCatalog();
        }

        string json = await File.ReadAllTextAsync(_storePath, InverFileStore.Utf8NoBom, cancellationToken);
        LocalOnlySkipCatalog? catalog = JsonSerializer.Deserialize<LocalOnlySkipCatalog>(json, InverJsonOptions.Default);
        if (catalog is null)
        {
            return new LocalOnlySkipCatalog();
        }

        catalog.Entries ??= [];
        return catalog;
    }

    /// <summary>
    /// 列出指定受管工程的全部本地跳过机密条目。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>该工程下的本地跳过记录。</returns>
    public async Task<IReadOnlyList<LocalOnlySkipEntry>> ListForProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        LocalOnlySkipCatalog catalog = await LoadAsync(cancellationToken);
        return
        [
            .. catalog.Entries
                .Where(e => string.Equals(e.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.MarkedAtUtc),
        ];
    }

    /// <summary>
    /// 返回指定工程已标记永久跳过的外部导入源完整路径集合。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>标准化后的绝对路径集合。</returns>
    public async Task<HashSet<string>> GetSkippedImportSourcePathsAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LocalOnlySkipEntry> entries = await ListForProjectAsync(projectId, cancellationToken);
        HashSet<string> set = new(StringComparer.FromComparison(RelativePathNormalizer.PathComparison));
        foreach (LocalOnlySkipEntry entry in entries)
        {
            if (entry.Kind == LocalOnlySkipKind.ImportSource && !string.IsNullOrWhiteSpace(entry.LocalFilePath))
            {
                set.Add(Path.GetFullPath(entry.LocalFilePath));
            }
        }

        return set;
    }

    /// <summary>
    /// 幂等登记或更新一条本地跳过机密记录。
    /// </summary>
    /// <param name="entry">待记录的条目。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已落盘的条目。</returns>
    public async Task<LocalOnlySkipEntry> AddOrUpdateAsync(
        LocalOnlySkipEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        LocalOnlySkipCatalog catalog = await LoadAsync(cancellationToken);

        string normalizedFull = string.IsNullOrWhiteSpace(entry.LocalFilePath)
            ? string.Empty
            : Path.GetFullPath(entry.LocalFilePath);
        entry.LocalFilePath = normalizedFull;

        if (string.IsNullOrWhiteSpace(entry.Id))
        {
            string hash = LeakExemptionMatcher.ComputeMatchSha256($"{entry.ProjectId}|{entry.Kind}|{entry.OriginalPath}|{normalizedFull}")[..8];
            entry.Id = $"lskip-{hash}";
        }

        if (entry.MarkedAtUtc == default)
        {
            entry.MarkedAtUtc = DateTimeOffset.UtcNow;
        }

        catalog.Entries.RemoveAll(existing =>
            string.Equals(existing.ProjectId, entry.ProjectId, StringComparison.OrdinalIgnoreCase)
            && existing.Kind == entry.Kind
            && (string.Equals(existing.LocalFilePath, normalizedFull, RelativePathNormalizer.PathComparison)
                || string.Equals(existing.OriginalPath, entry.OriginalPath, StringComparison.OrdinalIgnoreCase)));
        catalog.Entries.Add(entry);

        await InverFileStore.WriteJsonAtomicAsync(_storePath, catalog, cancellationToken);
        return entry;
    }

    /// <summary>
    /// 撤销指定工程的一条本地跳过记录（按 ID 或路径匹配；不删除磁盘文件）。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <param name="idOrPath">记录 ID、原始路径或本地路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若找到并移除返回 <c>true</c>。</returns>
    public async Task<bool> RemoveAsync(
        string projectId,
        string idOrPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idOrPath))
        {
            return false;
        }

        string needle = idOrPath.Trim();
        LocalOnlySkipCatalog catalog = await LoadAsync(cancellationToken);
        int removed = catalog.Entries.RemoveAll(entry =>
            string.Equals(entry.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(entry.Id, needle, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.OriginalPath, needle, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.LocalFilePath, needle, RelativePathNormalizer.PathComparison)));

        if (removed == 0)
        {
            return false;
        }

        await InverFileStore.WriteJsonAtomicAsync(_storePath, catalog, cancellationToken);
        return true;
    }
}
