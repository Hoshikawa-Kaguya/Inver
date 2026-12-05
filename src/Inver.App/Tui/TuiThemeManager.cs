using System.Text;
using Inver.Core.Configuration;
using Markdig;
using Terminal.Gui.Configuration;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.Views;
using TuiAttribute = Terminal.Gui.Drawing.Attribute;

namespace Inver.App.Tui;

/// <summary>
/// 统一托管 Terminal.Gui v2 主题配色、终端驱动选择、CJK 友好 Markdown 管线与底部下划线快捷键构造。
/// </summary>
public static class TuiThemeManager
{
    private const string DARK_THEME_NAME = "Dark";

    private static readonly Lock ThemeLock = new();

    private static readonly Lazy<MarkdownPipeline> CjkFriendlyPipeline = new(() =>
        new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .UseCjkFriendlyEmphasis()
            .Build());

    /// <summary>
    /// 获取已启用 <c>UseCjkFriendlyEmphasis</c> 与常用 GFM 扩展的共享 Markdown 解析管线。
    /// </summary>
    /// <returns>线程安全的不可变 <see cref="MarkdownPipeline"/> 实例。</returns>
    public static MarkdownPipeline GetCjkFriendlyMarkdownPipeline() => CjkFriendlyPipeline.Value;

    /// <summary>
    /// 按配置与操作系统解析 Terminal.Gui 驱动名称。
    /// </summary>
    /// <param name="mode">终端驱动选择策略。</param>
    /// <returns>传给 <c>IApplication.Init(driverName)</c> 的驱动标识。</returns>
    public static string ResolveDriverName(TerminalDriverMode mode) => mode switch
    {
        TerminalDriverMode.Windows => OperatingSystem.IsWindows() ? "windows" : "ansi",
        TerminalDriverMode.Ansi => "ansi",
        // Terminal.Gui 2.6.0 全平台默认采用 ansi 驱动（Windows 下由 WindowsVTInputHelper + AnsiInputProcessor 驱动，
        // 完整支持 Kitty CSI-u 协议与按键去重）；仅当用户显式指定 windows 时才启用旧版 Win32 ReadConsoleInput 驱动。
        _ => "ansi",
    };

    /// <summary>
    /// 应用 TUI 配色主题，并强化菜单/状态栏热键的下划线样式使词内助记字母清晰可辨。
    /// </summary>
    /// <param name="themeMode">目标配色主题。</param>
    public static void ApplyTheme(TuiThemeMode themeMode)
    {
        lock (ThemeLock)
        {
            string themeName = themeMode == TuiThemeMode.Dark
                ? DARK_THEME_NAME
                : ThemeManager.DEFAULT_THEME_NAME;
            ThemeManager.Theme = themeName;

            // 强化 Menu 方案的 HotNormal / HotFocus 下划线，确保底部快捷键的词内单字母下划线在深/浅主题下都醒目可见。
            string menuName = SchemeManager.SchemesToSchemeName(Schemes.Menu) ?? "Menu";
            Scheme baseMenu = SchemeManager.GetScheme(Schemes.Menu);
            Scheme underlinedMenu = new(baseMenu)
            {
                HotNormal = new TuiAttribute(
                    baseMenu.HotNormal.Foreground,
                    baseMenu.HotNormal.Background,
                    baseMenu.HotNormal.Style | TextStyle.Underline),
                HotFocus = new TuiAttribute(
                    baseMenu.HotFocus.Foreground,
                    baseMenu.HotFocus.Background,
                    baseMenu.HotFocus.Style | TextStyle.Underline),
                HotActive = new TuiAttribute(
                    baseMenu.HotActive.Foreground,
                    baseMenu.HotActive.Background,
                    baseMenu.HotActive.Style | TextStyle.Underline),
            };
            SchemeManager.AddScheme(menuName, underlinedMenu);
        }
    }

    /// <summary>
    /// 创建词内单字母下划线助记快捷项（例如 <c>C_onfig</c> 显示为带下划线 <c>o</c> 的 Config，不显示括号或多余键位前缀）。
    /// </summary>
    /// <param name="titleWithHotKey">含 <c>_</c> 助记符前缀的展示文本。</param>
    /// <param name="action">点击或触发时的回调。</param>
    /// <returns>配置完成的 <see cref="Shortcut"/> 实例。</returns>
    public static Shortcut CreateMnemonicShortcut(string titleWithHotKey, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        Shortcut shortcut = new(Key.Empty, titleWithHotKey, action)
        {
            BindKeyToApplication = false,
            MinimumKeyTextSize = 0,
        };
        if (shortcut.CommandView is not null)
        {
            shortcut.CommandView.HotKeySpecifier = new Rune('_');
        }

        if (shortcut.KeyView is not null)
        {
            shortcut.KeyView.Visible = false;
        }

        return shortcut;
    }

    /// <summary>
    /// 创建显式保留键名的功能键快捷项（如 <c>F5 Refresh</c>）。
    /// </summary>
    /// <param name="key">功能键（如 <see cref="Key.F5"/>）。</param>
    /// <param name="title">展示名称。</param>
    /// <param name="action">回调动作。</param>
    /// <returns>配置完成的 <see cref="Shortcut"/> 实例。</returns>
    public static Shortcut CreateFunctionKeyShortcut(Key key, string title, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        return new Shortcut(key, title, action)
        {
            BindKeyToApplication = false,
        };
    }
}
