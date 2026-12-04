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
