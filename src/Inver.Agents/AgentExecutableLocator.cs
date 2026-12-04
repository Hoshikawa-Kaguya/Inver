using System.Diagnostics;

namespace Inver.Agents;

/// <summary>
/// 负责跨平台解析本机 Agent CLI 可执行路径，并构造带防递归 TUI 拉起环境变量的安全子进程启动配置。
/// </summary>
public static class AgentExecutableLocator
{
    /// <summary>
    /// 通知嵌套子进程内的 <c>inver mcp</c> 禁止再次自动拉起 TUI 窗口的环境变量名。
    /// </summary>
    public const string HEADLESS_CHILD_ENV_VAR = "INVER_HEADLESS_CHILD";

    /// <summary>
    /// 在当前进程 PATH 中查找指定 Agent CLI 的可执行文件路径。
    /// </summary>
    /// <param name="commandName">命令名（例如 <c>agy</c>、<c>claude</c>、<c>codex</c>）。</param>
    /// <returns>解析到的完整路径；未找到返回 <c>null</c>。</returns>
    public static string? FindInPath(string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName))
        {
            return null;
        }

        if (Path.IsPathRooted(commandName) && File.Exists(commandName))
        {
            return commandName;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        string[] extensions = OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ".ps1"]
            : [string.Empty];

        string[] directories = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawDir in directories)
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, commandName + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 构造标准无头 Agent 子进程 <see cref="ProcessStartInfo"/>：自动兼容 Windows <c>.cmd/.bat</c> 包装脚本并注入 <c>INVER_HEADLESS_CHILD=1</c>。
    /// </summary>
    /// <param name="executablePath">可执行文件绝对路径或命令名。</param>
    /// <param name="arguments">参数列表。</param>
    /// <param name="workingDirectory">工作目录。</param>
    /// <returns>可直接用于启动重定向 stdio 子进程的 <see cref="ProcessStartInfo"/>。</returns>
    public static ProcessStartInfo CreateStartInfo(
        string executablePath,
        IEnumerable<string> arguments,
        string workingDirectory)
    {
        ProcessStartInfo startInfo = new()
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Directory.GetCurrentDirectory()
                : workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        startInfo.Environment[HEADLESS_CHILD_ENV_VAR] = "1";

        bool isWindowsBatchScript = OperatingSystem.IsWindows()
            && (executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        bool isWindowsPowerShellScript = OperatingSystem.IsWindows()
            && executablePath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);

        if (isWindowsBatchScript)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(executablePath);
        }
        else if (isWindowsPowerShellScript)
        {
            startInfo.FileName = FindInPath("pwsh") ?? FindInPath("powershell") ?? "powershell.exe";
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(executablePath);
        }
        else
        {
            startInfo.FileName = executablePath;
        }

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    internal static string ResolveExecutableOrThrow(AgentSessionRequest request, string binaryName, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(request.ExecutableOverride))
        {
            return request.ExecutableOverride;
        }

        string? path = FindInPath(binaryName);
        if (path is not null)
        {
            return path;
        }

        throw new InvalidOperationException($"未在本机 PATH 中找到 {binaryName}，请先安装 {displayName} CLI 或改用其他已安装的 Agent。");
    }

    internal static string ResolveWorkingDirectory(string? workingDirectory) =>
        string.IsNullOrWhiteSpace(workingDirectory)
            ? Directory.GetCurrentDirectory()
            : workingDirectory;
}
