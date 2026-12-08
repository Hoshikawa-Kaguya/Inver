using Inver.Core.Paths;

namespace Inver.Core.Domain;

/// <summary>
/// 保存在基准库 <c>meta</c> 分支中的跨设备共享受管工程注册表。
/// </summary>
public sealed class VaultRegistry
{
    /// <summary>
    /// 当前注册表格式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 注册表格式版本。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 所有纳入管理的工程清单。
    /// </summary>
    public List<ManagedProjectEntry> Projects { get; set; } = [];

    /// <summary>
    /// 按规范化相对路径查找对应的受管工程条目。
    /// </summary>
    /// <param name="relativePath">相对路径（自动规范化后匹配）。</param>
    /// <returns>匹配的工程条目，不存在则返回 <c>null</c>。</returns>
    public ManagedProjectEntry? FindByRelativePath(string relativePath)
    {
        string normalized = RelativePathNormalizer.NormalizeRelativePath(relativePath);
        return Projects.FirstOrDefault(entry => RelativePathNormalizer.AreEquivalent(entry.RelPath, normalized));
    }

    /// <summary>
    /// 按受管工程 ID 查找对应的工程条目。
    /// </summary>
    /// <param name="projectId">受管工程 ID。</param>
    /// <returns>匹配的工程条目，不存在则返回 <c>null</c>。</returns>
    public ManagedProjectEntry? FindById(string projectId)
    {
        return Projects.FirstOrDefault(entry => string.Equals(entry.Id, projectId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 按规范化相对路径（忽略大小写与斜杠差异）及受管工程 ID 对当前清单执行原地防重与排序。
    /// </summary>
    /// <returns>若存在重复条目并被折叠则返回 <c>true</c>。</returns>
    public bool Deduplicate()
    {
        List<ManagedProjectEntry> deduplicated = MergeEntries(Projects, []);
        bool changed = deduplicated.Count != Projects.Count;
        Projects = deduplicated;
        return changed;
    }

    /// <summary>
    /// 按规范化相对路径与工程 ID 双重键语义合并本地与远端工程注册表，避免跨设备合并产生重复工程条目。
    /// </summary>
    /// <param name="local">本机工程注册表。</param>
    /// <param name="remote">基准远端工程注册表。</param>
    /// <returns>去重并按相对路径升序排列的新注册表实例。</returns>
    public static VaultRegistry Merge(VaultRegistry local, VaultRegistry remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        return new VaultRegistry
        {
            SchemaVersion = Math.Max(local.SchemaVersion, remote.SchemaVersion),
            Projects = MergeEntries(remote.Projects, local.Projects),
        };
    }

    private static List<ManagedProjectEntry> MergeEntries(
        IEnumerable<ManagedProjectEntry> primaryEntries,
        IEnumerable<ManagedProjectEntry> secondaryEntries)
    {
        List<ManagedProjectEntry> merged = [];
        Dictionary<string, int> indexById = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> indexByRelPath = new(StringComparer.OrdinalIgnoreCase);

        void AddOrMerge(ManagedProjectEntry raw)
        {
            if (raw is null)
            {
                return;
            }

            ManagedProjectEntry normalized = NormalizeEntry(raw);
            int existingIndex = FindExistingIndex(normalized, indexById, indexByRelPath);
            if (existingIndex < 0)
            {
                int newIndex = merged.Count;
                merged.Add(normalized);
                RegisterKeys(normalized, newIndex, indexById, indexByRelPath);
                return;
            }

            ManagedProjectEntry combined = CombineEntries(merged[existingIndex], normalized);
            merged[existingIndex] = combined;
            RegisterKeys(normalized, existingIndex, indexById, indexByRelPath);
            RegisterKeys(combined, existingIndex, indexById, indexByRelPath);
        }

        foreach (ManagedProjectEntry entry in primaryEntries)
        {
            AddOrMerge(entry);
        }

        foreach (ManagedProjectEntry entry in secondaryEntries)
        {
            AddOrMerge(entry);
        }

        merged.Sort((left, right) => string.Compare(left.RelPath, right.RelPath, StringComparison.OrdinalIgnoreCase));
        return merged;
    }

    private static int FindExistingIndex(
        ManagedProjectEntry entry,
        Dictionary<string, int> indexById,
        Dictionary<string, int> indexByRelPath)
    {
        if (!string.IsNullOrWhiteSpace(entry.RelPath)
            && indexByRelPath.TryGetValue(entry.RelPath, out int relIndex))
        {
            return relIndex;
        }

        if (!string.IsNullOrWhiteSpace(entry.Id)
            && indexById.TryGetValue(entry.Id, out int idIndex))
        {
            return idIndex;
        }

        return -1;
    }

    private static void RegisterKeys(
        ManagedProjectEntry entry,
        int index,
        Dictionary<string, int> indexById,
        Dictionary<string, int> indexByRelPath)
    {
        if (!string.IsNullOrWhiteSpace(entry.Id))
        {
            indexById[entry.Id] = index;
        }

        if (!string.IsNullOrWhiteSpace(entry.RelPath))
        {
            indexByRelPath[entry.RelPath] = index;
        }
    }

    private static ManagedProjectEntry NormalizeEntry(ManagedProjectEntry source)
    {
        string relPath = TryNormalizeRelPath(source.RelPath);
        string id = string.IsNullOrWhiteSpace(source.Id) && !string.IsNullOrWhiteSpace(relPath)
            ? ProjectIdGenerator.Generate(relPath)
            : source.Id.Trim();
        string displayName = string.IsNullOrWhiteSpace(source.DisplayName) && !string.IsNullOrWhiteSpace(relPath)
            ? relPath.Split('/').Last()
            : source.DisplayName.Trim();
        string branch = string.IsNullOrWhiteSpace(source.Branch) && !string.IsNullOrWhiteSpace(id)
            ? ProjectIdGenerator.GetContextBranchName(id)
            : source.Branch.Trim();

        return new ManagedProjectEntry
        {
            Id = id,
            RelPath = relPath,
            DisplayName = displayName,
            RepoUrl = string.IsNullOrWhiteSpace(source.RepoUrl) ? null : source.RepoUrl.Trim(),
            Branch = branch,
            Initialized = source.Initialized,
            CreatedAtUtc = source.CreatedAtUtc,
            Archived = source.Archived,
        };
    }

    private static ManagedProjectEntry CombineEntries(ManagedProjectEntry preferred, ManagedProjectEntry incoming)
    {
        // 若两份记录因手工编辑出现 ID 差异但指向同一相对路径，优先保留已初始化的条目，避免孤立已有 ctx/<id> 分支。
        bool preferIncomingIdentity = !preferred.Initialized && incoming.Initialized;
        ManagedProjectEntry identitySource = preferIncomingIdentity ? incoming : preferred;
        ManagedProjectEntry fallbackSource = preferIncomingIdentity ? preferred : incoming;

        return new ManagedProjectEntry
        {
            Id = string.IsNullOrWhiteSpace(identitySource.Id) ? fallbackSource.Id : identitySource.Id,
            RelPath = string.IsNullOrWhiteSpace(identitySource.RelPath) ? fallbackSource.RelPath : identitySource.RelPath,
            DisplayName = string.IsNullOrWhiteSpace(identitySource.DisplayName) ? fallbackSource.DisplayName : identitySource.DisplayName,
            RepoUrl = identitySource.RepoUrl ?? fallbackSource.RepoUrl,
            Branch = string.IsNullOrWhiteSpace(identitySource.Branch) ? fallbackSource.Branch : identitySource.Branch,
            Initialized = preferred.Initialized || incoming.Initialized,
            CreatedAtUtc = PickEarlierTimestamp(preferred.CreatedAtUtc, incoming.CreatedAtUtc),
            Archived = preferred.Archived && incoming.Archived,
        };
    }

    private static DateTimeOffset PickEarlierTimestamp(DateTimeOffset left, DateTimeOffset right)
    {
        if (left == default)
        {
            return right;
        }

        if (right == default)
        {
            return left;
        }

        return left <= right ? left : right;
    }

    private static string TryNormalizeRelPath(string rawRelPath)
    {
        if (string.IsNullOrWhiteSpace(rawRelPath))
        {
            return string.Empty;
        }

        try
        {
            return RelativePathNormalizer.NormalizeRelativePath(rawRelPath);
        }
        catch (ArgumentException)
        {
            return rawRelPath.Trim();
        }
    }
}

/// <summary>
/// 注册表中的单个受管工程登记项。
/// </summary>
public sealed class ManagedProjectEntry
{
    /// <summary>
    /// 确定性生成的受管工程唯一短 ID。
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 相对开发根目录的 POSIX 规范化路径（如 <c>Projects/Tool/ProcMaid</c>）。
    /// </summary>
    public string RelPath { get; set; } = string.Empty;

    /// <summary>
    /// 面向界面展示的工程简称。
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 可选的代码远端参考地址（用于新设备一键补克隆缺失工程）。
    /// </summary>
    public string? RepoUrl { get; set; }

    /// <summary>
    /// 该工程在基准库中独占的孤儿分支名（如 <c>ctx/procmaid-a3f1c2</c>）。
    /// </summary>
    public string Branch { get; set; } = string.Empty;

    /// <summary>
    /// 指示该工程是否已完成上下文骨架或初始化落地。
    /// </summary>
    public bool Initialized { get; set; }

    /// <summary>
    /// 首次登记的 UTC 时间。
    /// </summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// 指示该工程是否已归档停用。
    /// </summary>
    public bool Archived { get; set; }
}
