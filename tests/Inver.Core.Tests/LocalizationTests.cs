using System.Globalization;
using System.Text.RegularExpressions;
using Inver.Core.Domain;
using Inver.Core.Localization;
using Inver.Core.Sync;
using Xunit;

namespace Inver.Core.Tests;

public sealed partial class LocalizationTests
{
    [Fact]
    public void LocalizationCatalog_ZhCnAndEnUs_HaveIdenticalKeysNonEmptyValuesAndMatchingPlaceholders()
    {
        HashSet<string> zhKeys = [.. LocalizationCatalog.ZhCn.Keys];
        HashSet<string> enKeys = [.. LocalizationCatalog.EnUs.Keys];

        Assert.Equal(zhKeys, enKeys);

        foreach (string key in zhKeys)
        {
            string zhText = LocalizationCatalog.ZhCn[key];
            string enText = LocalizationCatalog.EnUs[key];

            Assert.False(string.IsNullOrWhiteSpace(zhText), $"中文词条为空: {key}");
            Assert.False(string.IsNullOrWhiteSpace(enText), $"英文词条为空: {key}");

            HashSet<string> zhPlaceholders = ExtractPlaceholders(zhText);
            HashSet<string> enPlaceholders = ExtractPlaceholders(enText);
            Assert.Equal(zhPlaceholders, enPlaceholders);
        }
    }

    [Fact]
    public void LanguageResolver_FollowsPrecedence_CliOverEnvOverConfigOverCulture()
    {
        CultureInfo zhCulture = new("zh-CN");
        CultureInfo enCulture = new("en-US");

        // 1. CLI 优先级最高。
        Assert.Equal(
            ResolvedLanguage.EnUs,
            LanguageResolver.Resolve("en", AppLanguage.ZhCn, "zh-CN", zhCulture));

        // 2. 环境变量高于本机配置。
        Assert.Equal(
            ResolvedLanguage.ZhCn,
            LanguageResolver.Resolve(null, AppLanguage.EnUs, "zh", enCulture));

        // 3. 本机显式配置高于系统区域性。
        Assert.Equal(
            ResolvedLanguage.EnUs,
            LanguageResolver.Resolve(null, AppLanguage.EnUs, string.Empty, zhCulture));

        // 4. Auto 模式按系统区域性自动回落。
        Assert.Equal(
            ResolvedLanguage.ZhCn,
            LanguageResolver.Resolve(null, AppLanguage.Auto, string.Empty, zhCulture));
        Assert.Equal(
            ResolvedLanguage.EnUs,
            LanguageResolver.Resolve(null, AppLanguage.Auto, string.Empty, enCulture));
    }

    [Fact]
    public void FourWayStatusEvaluator_RespectsExplicitLocalizerLanguage()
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
            project, @"D:\DEV\Projects\Demo", @"C:\v\demo", repo, context, "dev-1", true, new InverLocalizer(ResolvedLanguage.ZhCn));
        FourWayStatus enStatus = FourWayStatusEvaluator.Evaluate(
            project, @"D:\DEV\Projects\Demo", @"C:\v\demo", repo, context, "dev-1", true, new InverLocalizer(ResolvedLanguage.EnUs));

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
