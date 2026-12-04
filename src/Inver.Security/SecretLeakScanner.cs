using System.Text;
using System.Text.RegularExpressions;
using Inver.Core.Domain;
using Inver.Core.Paths;
using Inver.Core.Security;

namespace Inver.Security;

/// <summary>
/// 双保险明文凭据防泄漏扫描器：结合已知凭据字面精确匹配与高危密钥正则检测，拦截密钥写入普通上下文文档。
/// </summary>
public sealed partial class SecretLeakScanner : ISecretLeakScanner
{
    private const long MAX_SCANNED_FILE_BYTES = 2L * 1024L * 1024L;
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
        string[] lines = content.Split('\n');

        for (int index = 0; index < lines.Length; index++)
        {
            int lineNumber = index + 1;
            string line = lines[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (knownSecretValues is not null)
            {
                foreach (string knownValue in knownSecretValues)
                {
                    if (knownValue.Length >= MIN_KNOWN_SECRET_LENGTH
                        && line.Contains(knownValue, StringComparison.Ordinal))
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
                Match match = regex.Match(line);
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

    private async Task ScanSingleFileAsync(
        string fullPath,
        string relPath,
        IReadOnlyList<string>? knownSecretValues,
        List<SecretLeakFinding> findings,
        CancellationToken cancellationToken)
    {
        FileInfo fileInfo = new(fullPath);
        if (fileInfo.Length == 0 || fileInfo.Length > MAX_SCANNED_FILE_BYTES)
        {
            return;
        }

        byte[] bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        if (IsLikelyBinary(bytes))
        {
            return;
        }

        string text = Encoding.UTF8.GetString(bytes);
        IReadOnlyList<SecretLeakFinding> fileHits = ScanContent(relPath, text, knownSecretValues);
        findings.AddRange(fileHits);
    }

    private static bool IsLikelyBinary(byte[] bytes)
    {
        int checkLen = Math.Min(bytes.Length, 4096);
        for (int index = 0; index < checkLen; index++)
        {
            if (bytes[index] == 0)
            {
                return true;
            }
        }

        return false;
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
