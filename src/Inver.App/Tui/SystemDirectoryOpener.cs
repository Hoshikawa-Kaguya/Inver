using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Inver.Core.Localization;

namespace Inver.App.Tui;

/// <summary>
/// 跨平台系统文件管理器目录打开工具（Windows 使用 <c>explorer.exe</c>，macOS 使用 <c>open</c>，Linux 使用 <c>xdg-open</c>）。
/// </summary>
public static class SystemDirectoryOpener
{
    /// <summary>
    /// 检测当前运行环境是否具备拉起系统文件管理器的基本条件（例如 Linux 无头 SSH 会话缺少图形会话时返回 <c>false</c>）。
    /// </summary>
    /// <returns>若可尝试拉起图形文件管理器则返回 <c>true</c>。</returns>
    public static bool CanOpenInFileManager()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return true;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD())
        {
            return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        }

        return false;
    }

    /// <summary>
    /// 尝试使用系统默认文件管理器打开指定本地目录；所有可预期错误均转换为友好提示而非抛出异常。
    /// </summary>
    /// <param name="directoryPath">目标目录路径。</param>
    /// <param name="loc">多语言服务。</param>
    /// <returns>操作是否成功及面向用户的状态说明。</returns>
    public static (bool Opened, string Message) TryOpenDirectory(string directoryPath, ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return (false, loc.Format("tui.open_dir.missing", "-"));
        }

        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath.Trim()));
        if (!Directory.Exists(fullPath))
        {
            return (false, loc.Format("tui.open_dir.missing", fullPath));
        }

        if (!CanOpenInFileManager())
        {
            return (false, loc.Format("tui.open_dir.no_gui", fullPath));
        }

        try
        {
            OSPlatform platform = ResolveCurrentPlatform();
            ProcessStartInfo startInfo = BuildOpenDirectoryStartInfo(fullPath, platform);
            using Process? started = Process.Start(startInfo);
            if (started is null)
            {
                return (false, loc.Format("tui.open_dir.failed", fullPath));
            }

            return (true, loc.Format("tui.open_dir.opened", fullPath));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            return (false, loc.Format("tui.open_dir.failed", ex.Message));
        }
    }

    /// <summary>
    /// 按目标操作系统构造打开目录所需的进程启动信息（使用参数列表避免空格与特殊字符注入，且不抢占 TUI 终端流）。
    /// </summary>
    /// <param name="directoryPath">目标目录绝对路径。</param>
    /// <param name="platform">目标操作系统平台。</param>
    /// <returns>可直接传给 <see cref="Process.Start(ProcessStartInfo)"/> 的启动信息。</returns>
    public static ProcessStartInfo BuildOpenDirectoryStartInfo(string directoryPath, OSPlatform platform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        string normalized = NormalizeDirectoryPathForPlatform(directoryPath, platform);

        if (platform == OSPlatform.Windows)
        {
            ProcessStartInfo winInfo = new()
            {
                FileName = "explorer.exe",
                UseShellExecute = false,
            };
            winInfo.ArgumentList.Add(normalized);
            return winInfo;
        }

        if (platform == OSPlatform.OSX)
        {
            ProcessStartInfo macInfo = new()
            {
                FileName = "open",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            macInfo.ArgumentList.Add(normalized);
            return macInfo;
        }

        if (platform == OSPlatform.Linux || platform == OSPlatform.FreeBSD)
        {
            // 重定向标准流防止无头或异常配置下 xdg-open 向当前终端输出字符破坏 TUI 画面。
            ProcessStartInfo linuxInfo = new()
            {
                FileName = "xdg-open",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            linuxInfo.ArgumentList.Add(normalized);
            return linuxInfo;
        }

        throw new PlatformNotSupportedException($"Unsupported platform: {platform}");
    }

    private static string NormalizeDirectoryPathForPlatform(string directoryPath, OSPlatform platform)
    {
        string trimmed = directoryPath.Trim();
        if (platform == OSPlatform.Windows)
        {
            // 去除末尾多余路径分隔符（保留驱动器根目录如 C:\），避免 explorer.exe 在引号包裹带空格路径末尾出现反斜杠转义问题。
            if (trimmed.Length == 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/'))
            {
                return $"{trimmed[0]}:\\";
            }

            return trimmed.TrimEnd('\\', '/');
        }

        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static OSPlatform ResolveCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return OSPlatform.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return OSPlatform.OSX;
        }

        if (OperatingSystem.IsFreeBSD())
        {
            return OSPlatform.FreeBSD;
        }

        return OSPlatform.Linux;
    }
}
