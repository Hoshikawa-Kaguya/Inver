namespace Inver.Core.Paths;

/// <summary>
/// 统一将受管工程相对路径规范化为 POSIX 正斜杠格式，并提供防路径穿越的本机路径解析。
/// </summary>
public static class RelativePathNormalizer
{
    private const char POSIX_SEPARATOR = '/';
    private const string PARENT_SEGMENT = "..";
    private const string CURRENT_SEGMENT = ".";

    /// <summary>
    /// 当前操作系统用于路径等价比较的字符串比较器。
    /// </summary>
    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// 将相对路径字符串规范化为 POSIX 格式（如 <c>Projects/Tool/ProcMaid</c>），并拒绝绝对路径或路径穿越段。
    /// </summary>
    /// <param name="rawRelativePath">原始相对路径。</param>
    /// <returns>规范化后的相对路径。</returns>
    public static string NormalizeRelativePath(string rawRelativePath)
    {
        if (string.IsNullOrWhiteSpace(rawRelativePath))
        {
            throw new ArgumentException("受管工程相对路径不能为空。", nameof(rawRelativePath));
        }

        string trimmed = rawRelativePath.Trim();
        if (Path.IsPathRooted(trimmed) || trimmed.StartsWith('/') || trimmed.StartsWith('\\'))
        {
            throw new ArgumentException($"受管工程路径必须为相对路径，不能使用绝对路径: {rawRelativePath}", nameof(rawRelativePath));
        }

        string replaced = trimmed.Replace('\\', POSIX_SEPARATOR);
        string[] rawSegments = replaced.Split(POSIX_SEPARATOR, StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            throw new ArgumentException($"无效的受管工程相对路径: {rawRelativePath}", nameof(rawRelativePath));
        }

        List<string> normalizedSegments = new(rawSegments.Length);
        foreach (string segment in rawSegments)
        {
            string clean = segment.Trim();
            if (string.IsNullOrEmpty(clean) || clean == CURRENT_SEGMENT)
            {
                continue;
            }

            if (clean == PARENT_SEGMENT)
            {
                throw new ArgumentException($"受管工程相对路径不允许包含上层穿越段 '..': {rawRelativePath}", nameof(rawRelativePath));
            }

            if (clean.Contains(':', StringComparison.Ordinal))
            {
                throw new ArgumentException($"受管工程相对路径包含非法盘符或冒号: {rawRelativePath}", nameof(rawRelativePath));
            }

            normalizedSegments.Add(clean);
        }

        if (normalizedSegments.Count == 0)
        {
            throw new ArgumentException($"受管工程相对路径不能指向开发根目录本身: {rawRelativePath}", nameof(rawRelativePath));
        }

        return string.Join(POSIX_SEPARATOR, normalizedSegments);
    }

    /// <summary>
    /// 根据本机开发根目录，将用户输入（相对路径或位于开发根目录内的绝对路径）转换为规范化相对路径。
    /// </summary>
    /// <param name="devRoot">本机开发根目录绝对路径。</param>
    /// <param name="inputPath">相对路径或绝对路径。</param>
    /// <returns>规范化的 POSIX 相对路径。</returns>
    public static string ToRelativePath(string devRoot, string inputPath)
    {
        if (string.IsNullOrWhiteSpace(devRoot))
        {
            throw new ArgumentException("开发根目录不能为空。", nameof(devRoot));
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException("目标路径不能为空。", nameof(inputPath));
        }

        string fullRoot = NormalizeRootPath(devRoot);
        string trimmedInput = inputPath.Trim();

        if (!Path.IsPathRooted(trimmedInput))
        {
            string normalized = NormalizeRelativePath(trimmedInput);
            _ = ResolveLocalPath(fullRoot, normalized);
            return normalized;
        }

        string fullTarget = NormalizeRootPath(trimmedInput);
        string rootWithSeparator = EnsureTrailingSeparator(fullRoot);
        if (!fullTarget.StartsWith(rootWithSeparator, PathComparison))
        {
            throw new ArgumentException(
                $"目标路径不在本机开发根目录下: {inputPath}（开发根目录: {fullRoot}）",
                nameof(inputPath));
        }

        string relativePart = fullTarget[rootWithSeparator.Length..];
        return NormalizeRelativePath(relativePart);
    }

    /// <summary>
    /// 将规范化相对路径与本机开发根目录安全拼装为绝对路径，并验证结果未越出根目录。
    /// </summary>
    /// <param name="devRoot">本机开发根目录绝对路径。</param>
    /// <param name="normalizedRelativePath">规范化相对路径。</param>
    /// <returns>解析后的本机绝对路径。</returns>
    public static string ResolveLocalPath(string devRoot, string normalizedRelativePath)
    {
        string fullRoot = NormalizeRootPath(devRoot);
        string cleanRel = NormalizeRelativePath(normalizedRelativePath);
        string[] segments = cleanRel.Split(POSIX_SEPARATOR);

        string combined = fullRoot;
        foreach (string segment in segments)
        {
            combined = Path.Combine(combined, segment);
        }

        string fullCombined = NormalizeRootPath(combined);
        string rootWithSeparator = EnsureTrailingSeparator(fullRoot);
        if (!fullCombined.StartsWith(rootWithSeparator, PathComparison))
        {
            throw new InvalidOperationException($"路径解析越出了开发根目录边界: {normalizedRelativePath}");
        }

        return fullCombined;
    }

    /// <summary>
    /// 判断两个规范化相对路径是否指向同一工程。
    /// </summary>
    /// <param name="left">左侧相对路径。</param>
    /// <param name="right">右侧相对路径。</param>
    /// <returns>若等价则返回 <c>true</c>。</returns>
    public static bool AreEquivalent(string left, string right)
    {
        string normalizedLeft = NormalizeRelativePath(left);
        string normalizedRight = NormalizeRelativePath(right);
        return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断两个规范化相对路径是否重合或互为父子嵌套目录关系。
    /// </summary>
    /// <param name="left">左侧相对路径。</param>
    /// <param name="right">右侧相对路径。</param>
    /// <returns>若相同或互为嵌套路径则返回 <c>true</c>。</returns>
    public static bool AreOverlappingOrNested(string left, string right)
    {
        string normalizedLeft = NormalizeRelativePath(left);
        string normalizedRight = NormalizeRelativePath(right);

        return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase)
            || normalizedLeft.StartsWith(normalizedRight + POSIX_SEPARATOR, StringComparison.OrdinalIgnoreCase)
            || normalizedRight.StartsWith(normalizedLeft + POSIX_SEPARATOR, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 规范化目录根路径，去除尾部多余分隔符（保留盘符根目录如 <c>D:\</c> 或 <c>/</c>）。
    /// </summary>
    /// <param name="directoryPath">目录路径。</param>
    /// <returns>完整规范路径。</returns>
    public static string NormalizeRootPath(string directoryPath)
    {
        string fullPath = Path.GetFullPath(directoryPath.Trim());
        string? root = Path.GetPathRoot(fullPath);
        if (string.Equals(fullPath, root, PathComparison))
        {
            return fullPath;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string EnsureTrailingSeparator(string normalizedRoot) =>
        normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
}
