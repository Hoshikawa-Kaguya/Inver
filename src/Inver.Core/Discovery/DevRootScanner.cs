using Inver.Core.Paths;

namespace Inver.Core.Discovery;

/// <summary>
/// 递归扫描本机开发根目录，发现尚未纳管的 Git 代码仓库。
/// </summary>
public static class DevRootScanner
{
    private const string GIT_MARKER_NAME = ".git";

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".vscode",
        ".idea",
        ".venv",
        "venv",
        "node_modules",
        "bin",
        "obj",
        "target",
        "dist",
        "build",
        "out",
        "packages",
        "__pycache__",
        "TestResults",
    };

    /// <summary>
    /// 扫描指定开发根目录下的所有 Git 仓库，并按需过滤已注册路径。
    /// </summary>
    /// <param name="devRoot">本机开发根目录绝对路径。</param>
    /// <param name="maxDepth">最大扫描目录深度（1 表示仅扫开发根目录直接子目录）。</param>
    /// <param name="registeredRelativePaths">可选的已纳管工程相对路径集合，用于标记是否已纳管。</param>
    /// <returns>按相对路径升序排列的发现结果列表。</returns>
    public static IReadOnlyList<DiscoveredRepo> Scan(
        string devRoot,
        int maxDepth,
        IEnumerable<string>? registeredRelativePaths = null)
    {
        if (string.IsNullOrWhiteSpace(devRoot))
        {
            throw new ArgumentException("开发根目录不能为空。", nameof(devRoot));
        }

        if (maxDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, "最大扫描深度必须大于或等于 1。");
        }

        string fullRoot = RelativePathNormalizer.NormalizeRootPath(devRoot);
        if (!Directory.Exists(fullRoot))
        {
            return [];
        }

        HashSet<string> registeredSet = new(StringComparer.OrdinalIgnoreCase);
        if (registeredRelativePaths is not null)
        {
            foreach (string relPath in registeredRelativePaths)
            {
                if (!string.IsNullOrWhiteSpace(relPath))
                {
                    registeredSet.Add(RelativePathNormalizer.NormalizeRelativePath(relPath));
                }
            }
        }

        List<DiscoveredRepo> results = [];
        ScanDirectory(fullRoot, fullRoot, currentDepth: 0, maxDepth, registeredSet, results);

        results.Sort((left, right) => string.Compare(left.RelPath, right.RelPath, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    private static void ScanDirectory(
        string rootPath,
        string currentPath,
        int currentDepth,
        int maxDepth,
        HashSet<string> registeredSet,
        List<DiscoveredRepo> results)
    {
        if (currentDepth >= maxDepth)
        {
            return;
        }

        IEnumerable<string> subDirectories;
        try
        {
            subDirectories = Directory.EnumerateDirectories(currentPath);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        foreach (string subDir in subDirectories)
        {
            string dirName = Path.GetFileName(subDir);
            if (ShouldSkipDirectory(dirName, subDir))
            {
                continue;
            }

            if (IsGitRepositoryDirectory(subDir))
            {
                string relPath = RelativePathNormalizer.ToRelativePath(rootPath, subDir);
                results.Add(new DiscoveredRepo
                {
                    RelPath = relPath,
                    FullPath = subDir,
                    DisplayName = dirName,
                    AlreadyRegistered = registeredSet.Contains(relPath),
                });

                // 命中 Git 仓库后不再深入其内部，避免遍历大型源码树或子模块。
                continue;
            }

            ScanDirectory(rootPath, subDir, currentDepth + 1, maxDepth, registeredSet, results);
        }
    }

    private static bool ShouldSkipDirectory(string dirName, string fullPath)
    {
        if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.'))
        {
            return true;
        }

        if (SkippedDirectoryNames.Contains(dirName))
        {
            return true;
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(fullPath);
            // 跳过符号链接/目录联接，防止循环引用导致无限递归。
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsGitRepositoryDirectory(string directoryPath)
    {
        string gitMarker = Path.Combine(directoryPath, GIT_MARKER_NAME);
        return Directory.Exists(gitMarker) || File.Exists(gitMarker);
    }
}

/// <summary>
/// 扫描开发根目录发现的单个本地 Git 仓库候选信息。
/// </summary>
public sealed class DiscoveredRepo
{
    /// <summary>
    /// 相对开发根目录的 POSIX 规范化路径。
    /// </summary>
    public string RelPath { get; set; } = string.Empty;

    /// <summary>
    /// 本机绝对目录路径。
    /// </summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>
    /// 目录末段名称。
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 指示该路径是否已经存在于基准库注册表中。
    /// </summary>
    public bool AlreadyRegistered { get; set; }
}
