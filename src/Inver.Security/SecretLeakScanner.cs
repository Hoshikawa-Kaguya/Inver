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
        IReadOnlyList<string>? knownSecretValues = null)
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
            ScanLine(relativePath, lineNumber, line, knownSecretValues, findings);
        }

        return findings;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecretLeakFinding>> ScanFileAsync(
        string fullFilePath,
        string relativePath,
        IReadOnlyList<string>? knownSecretValues = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(fullFilePath))
        {
            return [];
        }

        List<SecretLeakFinding> findings = [];
        await ScanSingleFileAsync(fullFilePath, relativePath, knownSecretValues, findings, cancellationToken);
        return findings;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecretLeakFinding>> ScanWorktreeAsync(
        string worktreePath,
        IReadOnlyList<string>? knownSecretValues = null,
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
                knownSecretValues,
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
                await ScanSingleFileAsync(filePath, relPath, knownSecretValues, findings, cancellationToken);
            }
        }

        return findings;
    }

    private static async Task ScanSingleFileAsync(
        string fullPath,
        string relPath,
        IReadOnlyList<string>? knownSecretValues,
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
            ScanLine(relPath, lineNumber, line, knownSecretValues, findings);
        }
    }

    private static void ScanLine(
        string relativePath,
        int lineNumber,
        string line,
        IReadOnlyList<string>? knownSecretValues,
        List<SecretLeakFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (line.Length <= MAX_SCAN_CHUNK_CHARS)
        {
            ScanSegment(relativePath, lineNumber, line, knownSecretValues, findings);
            return;
        }

        // 超长单行按带重叠窗口分段扫描，既避免正则在超大字符串上退化，又不遗漏跨边界密钥。
        int step = MAX_SCAN_CHUNK_CHARS - CHUNK_OVERLAP_CHARS;
        int initialCount = findings.Count;
        for (int offset = 0; offset < line.Length; offset += step)
        {
            int len = Math.Min(MAX_SCAN_CHUNK_CHARS, line.Length - offset);
            ScanSegment(relativePath, lineNumber, line.Substring(offset, len), knownSecretValues, findings);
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
        IReadOnlyList<string>? knownSecretValues,
        List<SecretLeakFinding> findings)
    {
        if (knownSecretValues is not null)
        {
            foreach (string knownValue in knownSecretValues)
            {
                if (knownValue.Length >= MIN_KNOWN_SECRET_LENGTH
                    && segment.Contains(knownValue, StringComparison.Ordinal))
                {
                    findings.Add(new SecretLeakFinding
                    {
                        RelativePath = relativePath,
                        LineNumber = lineNumber,
                        RuleName = "KnownProjectSecretMatch",
                        MaskedPreview = MaskSecret(knownValue),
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

            findings.Add(new SecretLeakFinding
            {
                RelativePath = relativePath,
                LineNumber = lineNumber,
                RuleName = ruleName,
                MaskedPreview = MaskSecret(matchedToken),
            });
        }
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
