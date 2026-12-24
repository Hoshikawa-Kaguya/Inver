using System.Collections.Frozen;
using Inver.Core.Configuration;
using Inver.Core.Localization;

namespace Inver.Core.Inspection;

/// <summary>
/// 本地零 Token 代码仓库静态体检引擎：流式扫描源码体量、文档清晰度与目录结构，并依据阈值输出三级 Token 风险评估。
/// </summary>
public static class CodebaseInspector
{
    /// <summary>
    /// 判定单个源码文件为超大文件的有效行数阈值。
    /// </summary>
    public const int LARGE_FILE_LOC_THRESHOLD = 1_000;

    /// <summary>
    /// 触发高超大文件占比扣分的比例阈值。
    /// </summary>
    public const double HIGH_LARGE_FILE_RATIO_THRESHOLD = 0.15;

    /// <summary>
    /// 触发根目录杂乱扣分的根文件数量阈值。
    /// </summary>
    public const int ROOT_CLUTTER_FILE_THRESHOLD = 15;

    /// <summary>
    /// 判定清晰度偏低的分界分数。
    /// </summary>
    public const int LOW_CLARITY_SCORE_THRESHOLD = 60;

    private const int BINARY_SNIFF_BYTES = 512;
    private const int READ_BUFFER_BYTES = 8_192;
    private const long MAX_SCANNABLE_SOURCE_FILE_BYTES = 8L * 1024L * 1024L;
    private const int MAX_ROOT_SAMPLE_ENTRIES = 40;
    private const int MAX_LANGUAGE_BREAKDOWN_ITEMS = 8;

    private static readonly FrozenSet<string> IgnoredDirectoryNames = new[]
    {
        ".git",
        ".hg",
        ".svn",
        "bin",
        "obj",
        "node_modules",
        "target",
        "dist",
        "build",
        "out",
        ".vs",
        ".idea",
        ".vscode",
        ".venv",
        "venv",
        "__pycache__",
        "vendor",
        "packages",
        ".next",
        ".nuxt",
        ".gradle",
        "coverage",
        "TestResults",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> TestDirectoryHints = new[]
    {
        "test",
        "tests",
        "__tests__",
        "spec",
        "specs",
        "e2e",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> ExtensionToLanguage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#",
        [".csx"] = "C#",
        [".fs"] = "F#",
        [".rs"] = "Rust",
        [".ts"] = "TypeScript",
        [".tsx"] = "TypeScript",
        [".mts"] = "TypeScript",
        [".js"] = "JavaScript",
        [".jsx"] = "JavaScript",
        [".mjs"] = "JavaScript",
        [".cjs"] = "JavaScript",
        [".py"] = "Python",
        [".go"] = "Go",
        [".java"] = "Java",
        [".kt"] = "Kotlin",
        [".kts"] = "Kotlin",
        [".c"] = "C",
        [".h"] = "C/C++",
        [".cpp"] = "C++",
        [".cc"] = "C++",
        [".cxx"] = "C++",
        [".hpp"] = "C++",
        [".vue"] = "Vue",
        [".svelte"] = "Svelte",
        [".ps1"] = "PowerShell",
        [".psm1"] = "PowerShell",
        [".sh"] = "Shell",
        [".bash"] = "Shell",
        [".zsh"] = "Shell",
        [".sql"] = "SQL",
        [".swift"] = "Swift",
        [".dart"] = "Dart",
        [".rb"] = "Ruby",
        [".php"] = "PHP",
        [".xaml"] = "XAML",
        [".html"] = "HTML",
        [".htm"] = "HTML",
        [".css"] = "CSS",
        [".scss"] = "SCSS",
        [".less"] = "LESS",
        [".lua"] = "Lua",
        [".zig"] = "Zig",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 对指定代码仓库执行零 Token 静态体检与三级风险评估。
    /// </summary>
    /// <param name="repoPath">代码仓库根目录绝对路径。</param>
    /// <param name="limits">可选体检阈值配置；为空时使用默认阈值。</param>
    /// <param name="gitHistory">可选的 Git 历史只读指标。</param>
    /// <param name="localization">可选语言服务；为空时使用 <see cref="LocalizationService.Default"/>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>完整的可解释静态体检报告。</returns>
    public static CodebaseInspectionReport Inspect(
        string repoPath,
        InverLimits? limits = null,
        GitHistoryMetrics? gitHistory = null,
        ILocalizationService? localization = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            throw new DirectoryNotFoundException($"待体检的代码仓库目录不存在: {repoPath}");
        }

        InverLimits effectiveLimits = limits ?? new InverLimits();
        GitHistoryMetrics effectiveHistory = gitHistory ?? new GitHistoryMetrics();
        ILocalizationService loc = localization ?? LocalizationService.Default;

        ScanAccumulator acc = new();
        ScanDirectoryTree(repoPath, acc, cancellationToken);

        double largeFileRatio = acc.SourceFileCount > 0
            ? (double)acc.LargeFileCount / acc.SourceFileCount
            : 0.0;

        int clarityScore = ComputeClarityScore(acc, largeFileRatio, effectiveHistory);
        (TokenRiskLevel riskLevel, InitMode recommendedMode, List<string> reasons) = EvaluateRisk(
            acc,
            largeFileRatio,
            clarityScore,
            effectiveLimits,
            loc);

        List<LanguageStat> breakdown = BuildLanguageBreakdown(acc.ByLanguage, acc.TotalLoc);

        return new CodebaseInspectionReport
        {
            RepoPath = Path.GetFullPath(repoPath),
            SourceFileCount = acc.SourceFileCount,
            TotalLinesOfCode = acc.TotalLoc,
            TopLevelDirCount = acc.TopLevelDirCount,
            SecondLevelDirCount = acc.SecondLevelDirCount,
            LanguageBreakdown = breakdown,
            HasReadme = acc.HasReadme,
            HasArchitectureDocs = acc.HasArchitectureDocs,
            HasGlossary = acc.HasGlossary,
            HasAutomatedTests = acc.HasAutomatedTests,
            LargeFileCount = acc.LargeFileCount,
            LargeFileRatio = Math.Round(largeFileRatio, 4),
            RootClutterFileCount = acc.RootClutterFileCount,
            SampleRootEntries = acc.SampleRootEntries,
            GitHistory = effectiveHistory,
            ClarityScore = clarityScore,
            RiskLevel = riskLevel,
            RiskReasons = reasons,
            RecommendedInitMode = recommendedMode,
        };
    }

    private static void ScanDirectoryTree(
        string rootPath,
        ScanAccumulator acc,
        CancellationToken cancellationToken)
    {
        Stack<(string Path, int Depth)> pending = new();
        pending.Push((rootPath, 0));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string currentDir, int depth) = pending.Pop();

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (string subDir in subDirs.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string dirName = Path.GetFileName(subDir);
                if (ShouldIgnoreDirectory(dirName, subDir))
                {
                    continue;
                }

                if (depth == 0)
                {
                    acc.TopLevelDirCount++;
                    AddRootSample(acc.SampleRootEntries, dirName + "/");
                }
                else if (depth == 1)
                {
                    acc.SecondLevelDirCount++;
                }

                InspectDirectorySignals(dirName, acc);
                pending.Push((subDir, depth + 1));
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (string filePath in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fileName = Path.GetFileName(filePath);
                if (depth == 0)
                {
                    acc.RootClutterFileCount++;
                    AddRootSample(acc.SampleRootEntries, fileName);
                }

                InspectDocumentSignals(fileName, depth, acc);
                InspectSourceFile(filePath, acc);
            }
        }
    }

    private static bool ShouldIgnoreDirectory(string dirName, string fullPath)
    {
        if (IgnoredDirectoryNames.Contains(dirName))
        {
            return true;
        }

        // 跳过符号链接/重解析点目录以防循环扫描或逃逸仓库边界。
        try
        {
            FileAttributes attrs = File.GetAttributes(fullPath);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void InspectDirectorySignals(string dirName, ScanAccumulator acc)
    {
        if (TestDirectoryHints.Contains(dirName)
            || dirName.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || dirName.EndsWith(".Test", StringComparison.OrdinalIgnoreCase))
        {
            acc.HasAutomatedTests = true;
        }

        if (string.Equals(dirName, "docs", StringComparison.OrdinalIgnoreCase)
            || string.Equals(dirName, "doc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(dirName, "adr", StringComparison.OrdinalIgnoreCase))
        {
            acc.HasArchitectureDocs = true;
        }
    }

    private static void InspectDocumentSignals(string fileName, int depth, ScanAccumulator acc)
    {
        if (depth <= 1 && fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase))
        {
            acc.HasReadme = true;
        }

        if (string.Equals(fileName, "GLOSSARY.md", StringComparison.OrdinalIgnoreCase))
        {
            acc.HasGlossary = true;
            acc.HasArchitectureDocs = true;
        }

        if (depth <= 2
            && (string.Equals(fileName, "DESIGN.md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "ARCHITECTURE.md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "CONTRIBUTING.md", StringComparison.OrdinalIgnoreCase)))
        {
            acc.HasArchitectureDocs = true;
        }
    }

    private static void InspectSourceFile(string filePath, ScanAccumulator acc)
    {
        string ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext) || !ExtensionToLanguage.TryGetValue(ext, out string? language))
        {
            return;
        }

        int loc = TryCountNonBinaryEffectiveLines(filePath, acc.ReadBuffer);
        if (loc < 0)
        {
            return;
        }

        acc.SourceFileCount++;
        acc.TotalLoc += loc;
        if (loc > LARGE_FILE_LOC_THRESHOLD)
        {
            acc.LargeFileCount++;
        }

        if (!acc.ByLanguage.TryGetValue(language, out LanguageBucket? bucket))
        {
            bucket = new LanguageBucket();
            acc.ByLanguage[language] = bucket;
        }

        bucket.FileCount++;
        bucket.LinesOfCode += loc;
    }

    // 单次打开流并复用字节缓冲：前 512 字节嗅探 NUL 排除二进制，同流统计非空行以避免逐行分配字符串。
    private static int TryCountNonBinaryEffectiveLines(string filePath, byte[] buffer)
    {
        try
        {
            using FileStream stream = File.OpenRead(filePath);
            long fileLength = stream.Length;
            if (fileLength <= 0 || fileLength > MAX_SCANNABLE_SOURCE_FILE_BYTES)
            {
                return -1;
            }

            int lines = 0;
            bool lineHasContent = false;
            int totalRead = 0;

            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                int offset = 0;
                if (totalRead == 0)
                {
                    int sniffLen = Math.Min(bytesRead, BINARY_SNIFF_BYTES);
                    if (buffer.AsSpan(0, sniffLen).IndexOf((byte)0) >= 0)
                    {
                        return -1;
                    }

                    // 跳过文件开头的 UTF-8 BOM，避免纯空 BOM 行被误计为有效代码行。
                    if (bytesRead >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                    {
                        offset = 3;
                    }
                }
                else if (totalRead < BINARY_SNIFF_BYTES)
                {
                    int remainingSniff = Math.Min(bytesRead, BINARY_SNIFF_BYTES - totalRead);
                    if (buffer.AsSpan(0, remainingSniff).IndexOf((byte)0) >= 0)
                    {
                        return -1;
                    }
                }

                totalRead += bytesRead;

                for (int index = offset; index < bytesRead; index++)
                {
                    byte b = buffer[index];
                    if (b == (byte)'\n')
                    {
                        if (lineHasContent)
                        {
                            lines++;
                            lineHasContent = false;
                        }
                    }
                    else if (b > (byte)' ')
                    {
                        lineHasContent = true;
                    }
                }
            }

            if (lineHasContent)
            {
                lines++;
            }

            return lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static int ComputeClarityScore(
        ScanAccumulator acc,
        double largeFileRatio,
        GitHistoryMetrics history)
    {
        int score = 40;
        if (acc.HasReadme)
        {
            score += 20;
        }

        if (acc.HasArchitectureDocs)
        {
            score += 15;
        }

        if (acc.HasGlossary)
        {
            score += 5;
        }

        if (acc.HasAutomatedTests)
        {
            score += 15;
        }

        if (history.AverageRecentCommitMessageLength >= 15.0)
        {
            score += 5;
        }

        if (largeFileRatio >= HIGH_LARGE_FILE_RATIO_THRESHOLD)
        {
            score -= 15;
        }

        if (acc.RootClutterFileCount >= ROOT_CLUTTER_FILE_THRESHOLD)
        {
            score -= 15;
        }

        return Math.Clamp(score, 0, 100);
    }

    private static (TokenRiskLevel RiskLevel, InitMode RecommendedMode, List<string> Reasons) EvaluateRisk(
        ScanAccumulator acc,
        double largeFileRatio,
        int clarityScore,
        InverLimits limits,
        ILocalizationService loc)
    {
        List<string> reasons = [];
        if (acc.SourceFileCount == 0 && acc.TotalLoc == 0)
        {
            reasons.Add(loc.GetString("inspect.reason.empty_repo"));
            return (TokenRiskLevel.Low, InitMode.Full, reasons);
        }

        bool exceedsHighVolume = acc.TotalLoc > limits.HighRiskMinLoc || acc.SourceFileCount > limits.HighRiskMinFiles;
        bool exceedsLowVolume = acc.TotalLoc >= limits.LowRiskMaxLoc || acc.SourceFileCount >= limits.LowRiskMaxFiles;
        bool lowClarity = clarityScore < LOW_CLARITY_SCORE_THRESHOLD
            || !acc.HasReadme
            || largeFileRatio >= HIGH_LARGE_FILE_RATIO_THRESHOLD
            || acc.RootClutterFileCount >= ROOT_CLUTTER_FILE_THRESHOLD;

        if (exceedsHighVolume)
        {
            reasons.Add(loc.Format("inspect.reason.high_volume", acc.TotalLoc, acc.SourceFileCount));
        }
        else if (exceedsLowVolume)
        {
            reasons.Add(loc.Format("inspect.reason.medium_volume", acc.TotalLoc, acc.SourceFileCount));
        }

        if (!acc.HasReadme)
        {
            reasons.Add(loc.GetString("inspect.reason.no_readme"));
        }

        if (!acc.HasArchitectureDocs)
        {
            reasons.Add(loc.GetString("inspect.reason.no_arch_docs"));
        }

        if (largeFileRatio >= HIGH_LARGE_FILE_RATIO_THRESHOLD)
        {
            reasons.Add(loc.Format("inspect.reason.large_files", acc.LargeFileCount, Math.Round(largeFileRatio * 100.0, 1)));
        }

        if (acc.RootClutterFileCount >= ROOT_CLUTTER_FILE_THRESHOLD)
        {
            reasons.Add(loc.Format("inspect.reason.root_clutter", acc.RootClutterFileCount));
        }

        if (exceedsHighVolume && lowClarity)
        {
            return (TokenRiskLevel.High, InitMode.Lightweight, reasons);
        }

        if (exceedsHighVolume || exceedsLowVolume || !acc.HasReadme)
        {
            return (TokenRiskLevel.Medium, InitMode.Full, reasons);
        }

        if (reasons.Count == 0)
        {
            reasons.Add(loc.GetString("inspect.reason.low_risk_clean"));
        }

        return (TokenRiskLevel.Low, InitMode.Full, reasons);
    }

    private static List<LanguageStat> BuildLanguageBreakdown(
        Dictionary<string, LanguageBucket> byLanguage,
        long totalLoc)
    {
        return
        [
            .. byLanguage
                .OrderByDescending(pair => pair.Value.LinesOfCode)
                .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Take(MAX_LANGUAGE_BREAKDOWN_ITEMS)
                .Select(pair => new LanguageStat
                {
                    Language = pair.Key,
                    FileCount = pair.Value.FileCount,
                    LinesOfCode = pair.Value.LinesOfCode,
                    SharePercent = totalLoc > 0
                        ? Math.Round(pair.Value.LinesOfCode * 100.0 / totalLoc, 1)
                        : 0.0,
                }),
        ];
    }

    private static void AddRootSample(List<string> samples, string entry)
    {
        if (samples.Count < MAX_ROOT_SAMPLE_ENTRIES)
        {
            samples.Add(entry);
        }
    }

    private sealed class LanguageBucket
    {
        public int FileCount { get; set; }

        public long LinesOfCode { get; set; }
    }

    private sealed class ScanAccumulator
    {
        public int SourceFileCount { get; set; }

        public long TotalLoc { get; set; }

        public int TopLevelDirCount { get; set; }

        public int SecondLevelDirCount { get; set; }

        public bool HasReadme { get; set; }

        public bool HasArchitectureDocs { get; set; }

        public bool HasGlossary { get; set; }

        public bool HasAutomatedTests { get; set; }

        public int LargeFileCount { get; set; }

        public int RootClutterFileCount { get; set; }

        public List<string> SampleRootEntries { get; } = [];

        public Dictionary<string, LanguageBucket> ByLanguage { get; } = new(StringComparer.OrdinalIgnoreCase);

        public byte[] ReadBuffer { get; } = new byte[READ_BUFFER_BYTES];
    }
}
