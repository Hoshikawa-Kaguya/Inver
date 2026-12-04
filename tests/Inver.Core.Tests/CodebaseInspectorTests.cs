using System.Text;
using Inver.Core.Configuration;
using Inver.Core.Inspection;
using Inver.Core.Localization;
using Xunit;

namespace Inver.Core.Tests;

public sealed class CodebaseInspectorTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _sandboxDir;

    public CodebaseInspectorTests()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "inver-inspect-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandboxDir);
    }

    [Fact]
    public void Inspect_CleanSmallRepo_IgnoresBuildDirsAndReturnsLowRisk()
    {
        string repo = Path.Combine(_sandboxDir, "clean-repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        Directory.CreateDirectory(Path.Combine(repo, "tests"));
        Directory.CreateDirectory(Path.Combine(repo, "node_modules", "huge-pkg"));
        Directory.CreateDirectory(Path.Combine(repo, "bin", "Debug"));

        File.WriteAllText(Path.Combine(repo, "README.md"), "# Clean Repo\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(repo, "docs", "DESIGN.md"), "# Design\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(repo, "src", "Program.cs"), "namespace Demo;\npublic class App\n{\n    public static void Main() {}\n}\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(repo, "tests", "AppTests.cs"), "namespace Demo.Tests;\npublic class AppTests {}\n", Utf8NoBom);

        // 写入构建目录中的超大文件与二进制文件，验证静态体检必须完全忽略它们。
        string giantIgnored = string.Join('\n', Enumerable.Range(1, 5000).Select(i => $"const x{i} = {i};"));
        File.WriteAllText(Path.Combine(repo, "node_modules", "huge-pkg", "bundle.js"), giantIgnored, Utf8NoBom);
        File.WriteAllBytes(Path.Combine(repo, "src", "fake.cs"), [0x00, 0x01, 0x02, 0x03]);

        LocalizationService loc = new(LocalizationService.ZH_CN);
        CodebaseInspectionReport report = CodebaseInspector.Inspect(repo, localization: loc);

        Assert.Equal(2, report.SourceFileCount);
        Assert.Equal(7, report.TotalLinesOfCode);
        Assert.True(report.HasReadme);
        Assert.True(report.HasArchitectureDocs);
        Assert.True(report.HasAutomatedTests);
        Assert.Equal(TokenRiskLevel.Low, report.RiskLevel);
        Assert.Equal(InitMode.Full, report.RecommendedInitMode);
        Assert.Single(report.LanguageBreakdown);
        Assert.Equal("C#", report.LanguageBreakdown[0].Language);
    }

    [Fact]
    public void Inspect_RepoWithoutReadme_TriggersMediumRisk()
    {
        string repo = Path.Combine(_sandboxDir, "no-readme");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(Path.Combine(repo, "src", "main.rs"), "fn main() {\n    println!(\"hi\");\n}\n", Utf8NoBom);

        LocalizationService loc = new(LocalizationService.EN_US);
        CodebaseInspectionReport report = CodebaseInspector.Inspect(repo, localization: loc);

        Assert.False(report.HasReadme);
        Assert.Equal(TokenRiskLevel.Medium, report.RiskLevel);
        Assert.Contains(report.RiskReasons, reason => reason.Contains("README", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Inspect_LargeLowClarityRepo_TriggersHighRiskAndRecommendsLightweightMode()
    {
        string repo = Path.Combine(_sandboxDir, "huge-legacy");
        Directory.CreateDirectory(repo);

        // 通过低阈值配置模拟超大老旧仓库（无 README、根目录杂乱、超长单文件）而保持单测毫秒级执行。
        string longFile = string.Join('\n', Enumerable.Range(1, 1200).Select(i => $"int v{i} = {i};"));
        for (int index = 0; index < 16; index++)
        {
            File.WriteAllText(Path.Combine(repo, $"legacy_{index}.cs"), index < 3 ? longFile : "int x = 1;\n", Utf8NoBom);
        }

        InverLimits strictLimits = new()
        {
            LowRiskMaxLoc = 500,
            LowRiskMaxFiles = 5,
            HighRiskMinLoc = 2000,
            HighRiskMinFiles = 10,
        };

        LocalizationService loc = new(LocalizationService.ZH_CN);
        CodebaseInspectionReport report = CodebaseInspector.Inspect(repo, strictLimits, localization: loc);

        Assert.Equal(TokenRiskLevel.High, report.RiskLevel);
        Assert.Equal(InitMode.Lightweight, report.RecommendedInitMode);
        Assert.True(report.LargeFileCount >= 3);
        Assert.True(report.RootClutterFileCount >= 16);
        Assert.True(report.ClarityScore < CodebaseInspector.LOW_CLARITY_SCORE_THRESHOLD);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxDir))
        {
            Directory.Delete(_sandboxDir, recursive: true);
        }
    }
}
