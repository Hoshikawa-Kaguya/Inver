using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Inver.Core.Domain;
using Inver.Core.Paths;
using Inver.Core.Security;

namespace Inver.Security;

/// <summary>
/// 双保险明文凭据防泄漏扫描器：采用流式逐行扫描避免大文件整块读入内存，结合已知凭据精确匹配与高危密钥正则检测。
/// </summary>
public sealed partial class SecretLeakScanner : ISecretLeakScanner
{
    private const int BINARY_PROBE_BYTES = 4096;
    private const int MAX_SCAN_CHUNK_CHARS = 65_536;
    private const int CHUNK_OVERLAP_CHARS = 256;
    private const int MIN_KNOWN_SECRET_LENGTH = 8;
    private const int MASK_PREFIX_LENGTH = 4;
    private const int MASK_SUFFIX_LENGTH = 2;
    private const double MIN_GENERIC_ENTROPY = 2.8;
    private const double MIN_LONG_GENERIC_ENTROPY = 2.5;
    private const int LONG_GENERIC_LENGTH = 32;

    private static readonly string[] PlaceholderKeywords =
    [
        "placeholder",
        "example",
        "sample",
        "dummy",
        "fake",
        "mock",
        "changeme",
        "replace_me",
        "replaceme",
        "your_",
        "your-",
        "insert_",
        "redacted",
        "todo",
        "invalid_",
        "test_key",
        "test-key",
        "test_token",
        "test-token",
        "test_secret",
        "test-secret",
    ];

    private static readonly string[] ScannedSubDirectories =
    [
        ContextSpaceLayout.PLANS_DIR_NAME,
        ContextSpaceLayout.NOTES_DIR_NAME,
        ContextSpaceLayout.ARCHIVE_DIR_NAME,
        ContextSpaceLayout.EVIDENCE_DIR_NAME,
    ];

    private static readonly (string RuleName, Regex Pattern)[] BuiltInRules =
    [
        ("PrivateKeyPemBlock", PrivateKeyPemRegex()),
        ("OpenAiApiKey", OpenAiKeyRegex()),
        ("AnthropicApiKey", AnthropicKeyRegex()),
        ("GoogleApiKey", GoogleApiKeyRegex()),
        ("GitHubToken", GitHubTokenRegex()),
        ("AwsAccessKeyId", AwsAccessKeyRegex()),
        ("SlackToken", SlackTokenRegex()),
        ("BearerTokenHeader", BearerTokenRegex()),
        ("GenericSecretAssignment", GenericSecretAssignmentRegex()),
    ];

    /// <inheritdoc />
    public IReadOnlyList<SecretLeakFinding> ScanContent(
        string relativePath,
        string content,
        IReadOnlyList<string>? knownSecretValues = null) =>
        ScanContent(relativePath, content, WrapKnownValues(knownSecretValues));

    /// <inheritdoc />
    public IReadOnlyList<SecretLeakFinding> ScanContent(
        string relativePath,
        string content,
        IReadOnlyList<KnownSecretEntry> knownSecretEntries)
    {
        if (string.IsNullOrEmpty(content))
        {
            return [];
        }

        List<SecretLeakFinding> findings = [];
        int lineNumber = 0;

        using StringReader reader = new(content);
        while (reader.ReadLine() is string line)
        {
            lineNumber++;
            ScanLine(relativePath, lineNumber, line, knownSecretEntries, findings);
        }

        return findings;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SecretLeakFinding>> ScanFileAsync(
        string fullFilePath,
        string relativePath,
        IReadOnlyList<string>? knownSecretValues = null,
        CancellationToken cancellationToken = default) =>
        ScanFileAsync(fullFilePath, relativePath, WrapKnownValues(knownSecretValues), cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecretLeakFinding>> ScanFileAsync(
        string fullFilePath,
        string relativePath,
        IReadOnlyList<KnownSecretEntry> knownSecretEntries,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(fullFilePath))
        {
            return [];
        }

        List<SecretLeakFinding> findings = [];
        await ScanSingleFileAsync(fullFilePath, relativePath, knownSecretEntries, findings, cancellationToken);
        return findings;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SecretLeakFinding>> ScanWorktreeAsync(
        string worktreePath,
        IReadOnlyList<string>? knownSecretValues = null,
        CancellationToken cancellationToken = default) =>
        ScanWorktreeAsync(worktreePath, WrapKnownValues(knownSecretValues), cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecretLeakFinding>> ScanWorktreeAsync(
        string worktreePath,
        IReadOnlyList<KnownSecretEntry> knownSecretEntries,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(worktreePath))
        {
            return [];
        }

        List<SecretLeakFinding> findings = [];

        string stateFilePath = Path.Combine(worktreePath, ContextSpaceLayout.STATE_FILE_NAME);
        if (File.Exists(stateFilePath))
        {
            await ScanSingleFileAsync(
                stateFilePath,
                ContextSpaceLayout.STATE_FILE_NAME,
                knownSecretEntries,
                findings,
                cancellationToken);
        }

        foreach (string subDirName in ScannedSubDirectories)
        {
            string fullSubDir = Path.Combine(worktreePath, subDirName);
            if (!Directory.Exists(fullSubDir))
            {
                continue;
            }

            foreach (string filePath in Directory.EnumerateFiles(fullSubDir, "*", SearchOption.AllDirectories))
            {
                string fileName = Path.GetFileName(filePath);
                if (string.Equals(fileName, ".gitkeep", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string relPath = RelativePathNormalizer.ToRelativePath(worktreePath, filePath);
                await ScanSingleFileAsync(filePath, relPath, knownSecretEntries, findings, cancellationToken);
            }
        }

        return findings;
    }

    private static IReadOnlyList<KnownSecretEntry> WrapKnownValues(IReadOnlyList<string>? knownSecretValues) =>
        knownSecretValues is null || knownSecretValues.Count == 0
            ? []
            : [.. knownSecretValues.Select(value => new KnownSecretEntry { SecretName = string.Empty, Value = value })];

    private static async Task ScanSingleFileAsync(
        string fullPath,
        string relPath,
        IReadOnlyList<KnownSecretEntry>? knownSecretEntries,
        List<SecretLeakFinding> findings,
        CancellationToken cancellationToken)
    {
        FileInfo fileInfo = new(fullPath);
        if (fileInfo.Length == 0)
        {
            return;
        }

        await using FileStream stream = new(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        if (await IsLikelyBinaryStreamAsync(stream, cancellationToken))
        {
            return;
        }

        stream.Position = 0;
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        int lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken) is string line)
        {
            lineNumber++;
            ScanLine(relPath, lineNumber, line, knownSecretEntries, findings);
        }
    }

    private static void ScanLine(
        string relativePath,
        int lineNumber,
        string line,
        IReadOnlyList<KnownSecretEntry>? knownSecretEntries,
        List<SecretLeakFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (line.Length <= MAX_SCAN_CHUNK_CHARS)
        {
            ScanSegment(relativePath, lineNumber, line, knownSecretEntries, findings);
            return;
        }

        // 超长单行按带重叠窗口分段扫描，既避免正则在超大字符串上退化，又不遗漏跨边界密钥。
        int step = MAX_SCAN_CHUNK_CHARS - CHUNK_OVERLAP_CHARS;
        int initialCount = findings.Count;
        for (int offset = 0; offset < line.Length; offset += step)
        {
            int len = Math.Min(MAX_SCAN_CHUNK_CHARS, line.Length - offset);
            ScanSegment(relativePath, lineNumber, line.Substring(offset, len), knownSecretEntries, findings);
            if (findings.Count > initialCount)
            {
                break;
            }
        }
    }

    private static void ScanSegment(
        string relativePath,
        int lineNumber,
        string segment,
        IReadOnlyList<KnownSecretEntry>? knownSecretEntries,
        List<SecretLeakFinding> findings)
    {
        if (knownSecretEntries is not null && knownSecretEntries.Count > 0)
        {
            HashSet<string>? matchedKnownValues = null;
            foreach (KnownSecretEntry entry in knownSecretEntries)
            {
                string knownValue = entry.Value;
                if (knownValue.Length >= MIN_KNOWN_SECRET_LENGTH
                    && segment.Contains(knownValue, StringComparison.Ordinal))
                {
                    matchedKnownValues ??= new HashSet<string>(StringComparer.Ordinal);
                    if (!matchedKnownValues.Add(knownValue))
                    {
                        continue;
                    }

                    findings.Add(new SecretLeakFinding
                    {
                        RelativePath = relativePath,
                        LineNumber = lineNumber,
                        RuleName = SecretLeakFinding.KNOWN_PROJECT_SECRET_RULE,
                        MaskedPreview = MaskSecret(knownValue),
                        MatchSha256 = LeakExemptionMatcher.ComputeMatchSha256(knownValue),
                        SourceSecretName = string.IsNullOrWhiteSpace(entry.SecretName) ? null : entry.SecretName,
                    });
                }
            }
        }

        foreach ((string ruleName, Regex regex) in BuiltInRules)
        {
            Match match = regex.Match(segment);
            if (!match.Success)
            {
                continue;
            }

            string matchedToken = match.Groups.Count > 1 && match.Groups[1].Success
                ? match.Groups[1].Value
                : match.Value;

            if (IsLikelyPlaceholderOrLowEntropy(ruleName, matchedToken))
            {
                continue;
            }

            findings.Add(new SecretLeakFinding
            {
                RelativePath = relativePath,
                LineNumber = lineNumber,
                RuleName = ruleName,
                MaskedPreview = MaskSecret(matchedToken),
                MatchSha256 = LeakExemptionMatcher.ComputeMatchSha256(matchedToken),
            });
        }
    }

    private static bool IsLikelyPlaceholderOrLowEntropy(string ruleName, string candidate)
    {
        if (string.Equals(ruleName, "PrivateKeyPemBlock", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return true;
        }

        if (candidate.Contains("${", StringComparison.Ordinal)
            || candidate.Contains("{{", StringComparison.Ordinal)
            || candidate.Contains("}}", StringComparison.Ordinal)
            || candidate.Contains('<', StringComparison.Ordinal)
            || candidate.Contains('>', StringComparison.Ordinal))
        {
            return true;
        }

        foreach (string keyword in PlaceholderKeywords)
        {
            if (candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string payload = StripKnownPrefix(candidate);
        if (IsRepeatedMaskPayload(payload))
        {
            return true;
        }

        bool isGenericRule = string.Equals(ruleName, "GenericSecretAssignment", StringComparison.Ordinal)
            || string.Equals(ruleName, "BearerTokenHeader", StringComparison.Ordinal);
        if (!isGenericRule)
        {
            return false;
        }

        if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith('/')
            || candidate.StartsWith("./", StringComparison.Ordinal)
            || candidate.StartsWith("../", StringComparison.Ordinal))
        {
            return true;
        }

        double entropy = ComputeShannonEntropy(payload);
        int charClasses = CountCharacterClasses(payload);
        if (charClasses <= 1 && entropy < MIN_GENERIC_ENTROPY)
        {
            return true;
        }

        double threshold = payload.Length >= LONG_GENERIC_LENGTH ? MIN_LONG_GENERIC_ENTROPY : MIN_GENERIC_ENTROPY;
        return entropy < threshold;
    }

    private static string StripKnownPrefix(string token)
    {
        string[] prefixes = ["sk-proj-", "sk-live-", "sk-test-", "sk-ant-", "sk-", "github_pat_", "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "AIza", "AKIA", "xoxb-", "xoxa-", "xoxp-", "xoxr-", "xoxs-"];
        foreach (string prefix in prefixes)
        {
            if (token.StartsWith(prefix, StringComparison.Ordinal))
            {
                return token[prefix.Length..];
            }
        }

        return token;
    }

    private static bool IsRepeatedMaskPayload(string payload)
    {
        if (payload.Length == 0)
        {
            return true;
        }

        int maskCharCount = 0;
        foreach (char ch in payload)
        {
            if (ch is 'x' or 'X' or '*' or '0' or '_' or '-')
            {
                maskCharCount++;
            }
        }

        return maskCharCount * 10 >= payload.Length * 8;
    }

    private static int CountCharacterClasses(string value)
    {
        bool hasLower = false;
        bool hasUpper = false;
        bool hasDigit = false;
        bool hasSymbol = false;

        foreach (char ch in value)
        {
            if (char.IsAsciiLetterLower(ch))
            {
                hasLower = true;
            }
            else if (char.IsAsciiLetterUpper(ch))
            {
                hasUpper = true;
            }
            else if (char.IsAsciiDigit(ch))
            {
                hasDigit = true;
            }
            else
            {
                hasSymbol = true;
            }
        }

        return (hasLower ? 1 : 0) + (hasUpper ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);
    }

    /// <summary>
    /// 计算字符串的香农信息熵（bits/char），供防泄漏启发式过滤与已知凭据值提取复用。
    /// </summary>
    /// <param name="value">待计算文本。</param>
    /// <returns>每字符信息熵。</returns>
    internal static double ComputeShannonEntropy(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0.0;
        }

        Dictionary<char, int> counts = [];
        foreach (char ch in value)
        {
            counts[ch] = counts.TryGetValue(ch, out int current) ? current + 1 : 1;
        }

        double length = value.Length;
        double entropy = 0.0;
        foreach (int count in counts.Values)
        {
            double probability = count / length;
            entropy -= probability * Math.Log2(probability);
        }

        return entropy;
    }

    private static async Task<bool> IsLikelyBinaryStreamAsync(FileStream stream, CancellationToken cancellationToken)
    {
        byte[] probe = ArrayPool<byte>.Shared.Rent(BINARY_PROBE_BYTES);
        try
        {
            int read = await stream.ReadAsync(probe.AsMemory(0, BINARY_PROBE_BYTES), cancellationToken);
            return probe.AsSpan(0, read).IndexOf((byte)0) >= 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probe, clearArray: false);
        }
    }

    /// <summary>
    /// 生成脱敏打码摘要片段，供扫描报告与凭据监控行确认界面的统一脱敏展示。
    /// </summary>
    /// <param name="raw">原始敏感片段。</param>
    /// <returns>仅保留首尾少量字符的打码文本。</returns>
    internal static string MaskSecretValue(string raw) => MaskSecret(raw);

    private static string MaskSecret(string raw)
    {
        if (raw.Length <= MASK_PREFIX_LENGTH + MASK_SUFFIX_LENGTH)
        {
            return "***";
        }

        return $"{raw[..MASK_PREFIX_LENGTH]}***{raw[^MASK_SUFFIX_LENGTH..]}";
    }

    [GeneratedRegex(@"-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY-----", RegexOptions.Compiled)]
    private static partial Regex PrivateKeyPemRegex();

    [GeneratedRegex(@"\b(sk-(?:proj-|live-|test-)?[A-Za-z0-9_-]{20,})\b", RegexOptions.Compiled)]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"\b(sk-ant-[A-Za-z0-9_-]{20,})\b", RegexOptions.Compiled)]
    private static partial Regex AnthropicKeyRegex();

    [GeneratedRegex(@"\b(AIza[0-9A-Za-z\-_]{35})\b", RegexOptions.Compiled)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\b((?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})\b", RegexOptions.Compiled)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\b(AKIA[0-9A-Z]{16})\b", RegexOptions.Compiled)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\b(xox[baprs]-[0-9A-Za-z-]{16,})\b", RegexOptions.Compiled)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"Authorization\s*:\s*Bearer\s+([A-Za-z0-9._\-]{20,})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?:api[_-]?key|secret[_-]?key|access[_-]?token|private[_-]?token)\s*[:=]\s*[""']?([A-Za-z0-9/+=._\-]{20,})[""']?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GenericSecretAssignmentRegex();
}
