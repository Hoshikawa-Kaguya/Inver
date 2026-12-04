using System.Globalization;

namespace Inver.Core.Localization;

/// <summary>
/// 统一多语言服务契约：管理可用语言包、当前激活语言、优先级解析与按需跨语言文案查找。
/// </summary>
public interface ILocalizationService
{
    /// <summary>
    /// 当前激活的标准 BCP-47 语言代码（例如 <c>zh-CN</c>、<c>en-US</c>）。
    /// </summary>
    string CurrentLanguage { get; }

    /// <summary>
    /// 所有已内置及外挂发现的可用语言代码列表。
    /// </summary>
    IReadOnlyList<string> AvailableLanguages { get; }

    /// <summary>
    /// 切换当前激活语言。
    /// </summary>
    /// <param name="languageCode">目标语言代码或别名（例如 <c>zh</c>、<c>en</c>、<c>zh-CN</c>、<c>en-US</c>）。</param>
    void SetLanguage(string languageCode);

    /// <summary>
    /// 判断给定语言代码或别名是否对应一个可用语言包。
    /// </summary>
    /// <param name="languageCode">待检查语言代码。</param>
    /// <returns>若受支持则返回 <c>true</c>。</returns>
    bool IsSupported(string languageCode);

    /// <summary>
    /// 将用户输入的语言别名规范化为标准受支持语言代码；不受支持时抛出 <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="rawLanguage">原始语言输入。</param>
    /// <returns>标准 BCP-47 语言代码。</returns>
    string NormalizeSupportedLanguage(string rawLanguage);

    /// <summary>
    /// 规范化配置级语言设置（允许 <c>auto</c> 或任意受支持语言代码）。
    /// </summary>
    /// <param name="rawSetting">配置输入字符串。</param>
    /// <returns><c>auto</c> 或标准受支持语言代码。</returns>
    string NormalizeConfigSetting(string rawSetting);

    /// <summary>
    /// 按优先级（命令行参数 &gt; 环境变量 &gt; 配置文件 &gt; 系统区域性）解析最终应使用的受支持语言代码。
    /// </summary>
    /// <param name="cliOverride">命令行显式传入的语言参数。</param>
    /// <param name="configLanguage">本机配置文件中的语言偏好（如 <c>auto</c> 或具体语言代码）。</param>
    /// <param name="environmentOverride">可选环境变量覆盖值；为 <c>null</c> 时读取 <c>INVER_LANG</c>。</param>
    /// <param name="uiCulture">可选系统 UI 区域性；为 <c>null</c> 时读取 <see cref="CultureInfo.CurrentUICulture"/>。</param>
    /// <returns>解析后的标准语言代码。</returns>
    string ResolveLanguage(
        string? cliOverride = null,
        string? configLanguage = null,
        string? environmentOverride = null,
        CultureInfo? uiCulture = null);

    /// <summary>
    /// 使用当前激活语言按键获取本地化文本。
    /// </summary>
    /// <param name="key">词条键名。</param>
    /// <returns>本地化文本。</returns>
    string GetString(string key);

    /// <summary>
    /// 按显式指定语言获取单条本地化文本（适用于全局界面与注入规则采用不同语言的场景）。
    /// </summary>
    /// <param name="key">词条键名。</param>
    /// <param name="languageCode">目标语言代码或别名。</param>
    /// <returns>本地化文本。</returns>
    string GetString(string key, string languageCode);

    /// <summary>
    /// 使用当前激活语言获取模板文本并格式化参数。
    /// </summary>
    /// <param name="key">词条键名。</param>
    /// <param name="args">格式化参数。</param>
    /// <returns>格式化后的文本。</returns>
    string Format(string key, params object[] args);

    /// <summary>
    /// 使用指定语言获取模板文本并格式化参数。
    /// </summary>
    /// <param name="key">词条键名。</param>
    /// <param name="languageCode">目标语言代码或别名。</param>
    /// <param name="args">格式化参数。</param>
    /// <returns>格式化后的文本。</returns>
    string FormatForLanguage(string key, string languageCode, params object[] args);

    /// <summary>
    /// 读取指定语言包的只读词条快照（供诊断与完整性测试校验）。
    /// </summary>
    /// <param name="languageCode">目标语言代码。</param>
    /// <returns>键到文本的只读字典。</returns>
    IReadOnlyDictionary<string, string> GetCatalog(string languageCode);
}
