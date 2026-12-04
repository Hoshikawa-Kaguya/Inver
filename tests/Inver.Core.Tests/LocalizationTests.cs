using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Xunit;

namespace Inver.Core.Tests;

public sealed partial class LocalizationTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public void BuiltInLanguageResources_HaveIdenticalKeysNonEmptyValuesAndMatchingPlaceholders()
    {
        LocalizationService service = new(LocalizationService.EN_US);
        Assert.Contains(LocalizationService.ZH_CN, service.AvailableLanguages);
        Assert.Contains(LocalizationService.EN_US, service.AvailableLanguages);

        IReadOnlyDictionary<string, string> baseline = service.GetCatalog(LocalizationService.EN_US);
        HashSet<string> baselineKeys = [.. baseline.Keys];
        Assert.Contains("rules.template.body", baselineKeys);
        Assert.Contains("mcp.tool.inver_bootstrap.desc", baselineKeys);

        foreach (string langCode in service.AvailableLanguages)
        {
            IReadOnlyDictionary<string, string> catalog = service.GetCatalog(langCode);
            HashSet<string> langKeys = [.. catalog.Keys];
            Assert.Equal(baselineKeys, langKeys);

            foreach (string key in baselineKeys)
            {
                string baselineText = baseline[key];
                string text = catalog[key];

                Assert.False(string.IsNullOrWhiteSpace(text), $"语言包 {langCode} 词条为空: {key}");
                Assert.Equal(ExtractPlaceholders(baselineText), ExtractPlaceholders(text));
            }
        }
    }

    [Fact]
    public void LocalizationService_ResolveLanguage_FollowsPrecedenceAndNormalizesAliases()
    {
        LocalizationService service = new(LocalizationService.EN_US);
        CultureInfo zhCulture = new("zh-CN");
        CultureInfo enCulture = new("en-US");

        // 1. CLI 优先级最高，且支持别名与区域变体规范化。
        Assert.Equal(
            LocalizationService.EN_US,
            service.ResolveLanguage("en", LocalizationService.ZH_CN, LocalizationService.ZH_CN, zhCulture));
        Assert.Equal(
            LocalizationService.ZH_CN,
            service.ResolveLanguage("zh_CN", LocalizationService.EN_US, LocalizationService.EN_US, enCulture));
        Assert.Equal(
            LocalizationService.ZH_CN,
            service.NormalizeSupportedLanguage("zhCn"));
        Assert.Equal(
            LocalizationService.ZH_CN,
            service.NormalizeSupportedLanguage("cn"));
        Assert.Equal(
            LocalizationService.EN_US,
            service.NormalizeSupportedLanguage("en-GB"));

        // 2. 环境变量高于本机配置。
        Assert.Equal(
            LocalizationService.ZH_CN,
            service.ResolveLanguage(null, LocalizationService.EN_US, "zh", enCulture));

        // 3. 本机显式配置高于系统区域性。
        Assert.Equal(
            LocalizationService.EN_US,
            service.ResolveLanguage(null, LocalizationService.EN_US, string.Empty, zhCulture));

        // 4. Auto 模式按系统区域性自动回落。
        Assert.Equal(
            LocalizationService.ZH_CN,
            service.ResolveLanguage(null, LocalizationService.AUTO_LANGUAGE, string.Empty, zhCulture));
        Assert.Equal(
            LocalizationService.EN_US,
            service.ResolveLanguage(null, LocalizationService.AUTO_LANGUAGE, string.Empty, enCulture));

        // 5. 未知 CLI 语言代码必须显式报错。
        Assert.Throws<ArgumentException>(() => service.ResolveLanguage("xx-UNKNOWN", LocalizationService.AUTO_LANGUAGE, string.Empty, enCulture));
    }

    [Fact]
    public async Task LocalizationService_DiscoversExternalJsonLanguagePack_And_FallsBackToEnglishForMissingKeys()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "inver-i18n-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            const string JA_JSON =
                "{\n" +
                "  \"doctor.title\": \"=== Inver 環境診断 ===\",\n" +
                "  \"rules.template.body\": \"# Inver プロジェクト文脈プロトコル\"\n" +
                "}\n";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "ja-JP.json"), JA_JSON, Utf8NoBom);

            LocalizationService service = new(initialLanguage: "ja", externalResourcesDirectory: tempDir);
            Assert.Contains("ja-JP", service.AvailableLanguages);
            Assert.Equal("ja-JP", service.CurrentLanguage);
            Assert.Equal("=== Inver 環境診断 ===", service.GetString("doctor.title"));

            // 未翻译的词条自动安全回退到 en-US 基准包，而非返回裸键或崩溃。
            Assert.Equal("Ready to continue development", service.GetString("status.aligned.action"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void FourWayStatusEvaluator_RespectsInjectedLocalizationService()
    {
        ManagedProjectEntry project = new()
        {
            Id = "demo-1",
            RelPath = "Projects/Demo",
            Initialized = true,
        };
        RepoGitState repo = new()
        {
            DirectoryExists = true,
            IsValidGitRepo = true,
            Branch = "main",
            HeadSha = "1111111111111111111111111111111111111111",
            ShortSha = "1111111",
        };
        ContextGitState context = new()
        {
            WorktreeExists = true,
            BranchExists = true,
            Manifest = new ProjectManifest
            {
                ProjectId = "demo-1",
                RelPath = "Projects/Demo",
                Anchor = new RepoAnchor
                {
                    Branch = "main",
                    CommitSha = repo.HeadSha,
                    ShortSha = repo.ShortSha,
                },
            },
        };

        FourWayStatus zhStatus = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Projects\Demo",
            @"C:\v\demo",
            repo,
            context,
            "dev-1",
            true,
            new LocalizationService(LocalizationService.ZH_CN));
        FourWayStatus enStatus = FourWayStatusEvaluator.Evaluate(
            project,
            @"D:\DEV\Projects\Demo",
            @"C:\v\demo",
            repo,
            context,
            "dev-1",
            true,
            new LocalizationService(LocalizationService.EN_US));

        Assert.Contains("完全对齐", zhStatus.Summary, StringComparison.Ordinal);
        Assert.Contains("fully aligned", enStatus.Summary, StringComparison.Ordinal);
    }

    private static HashSet<string> ExtractPlaceholders(string template)
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        foreach (Match match in PlaceholderRegex().Matches(template))
        {
            result.Add(match.Value);
        }

        return result;
    }

    [GeneratedRegex(@"\{\d+\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();
}
