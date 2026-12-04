namespace Inver.Security;

/// <summary>
/// 跨平台基准库数据密钥（VDK）托管存储契约。
/// </summary>
public interface IVaultKeyStore
{
    /// <summary>
    /// 获取当前密钥存储后端的可读状态与安全级别说明。
    /// </summary>
    KeyStoreStatus GetStatus();

    /// <summary>
    /// 尝试从本机密钥存储中加载指定基准库的 32 字节 VDK；未找到时返回 <c>null</c>。
    /// </summary>
    /// <param name="vaultId">基准库唯一标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>32 字节 VDK 或 <c>null</c>。</returns>
    Task<byte[]?> TryLoadVdkAsync(string vaultId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 将 32 字节 VDK 安全写入本机密钥存储。
    /// </summary>
    /// <param name="vaultId">基准库唯一标识。</param>
    /// <param name="vdk">32 字节库数据密钥。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SaveVdkAsync(string vaultId, byte[] vdk, CancellationToken cancellationToken = default);

    /// <summary>
    /// 从本机密钥存储中删除指定基准库的 VDK 缓存。
    /// </summary>
    /// <param name="vaultId">基准库唯一标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task DeleteVdkAsync(string vaultId, CancellationToken cancellationToken = default);
}

/// <summary>
/// 当前设备密钥托管后端的可用性与安全级别描述。
/// </summary>
public sealed class KeyStoreStatus
{
    /// <summary>
    /// 后端名称（如 Windows Credential Manager / macOS Keychain / Linux Secret Service / 本地文件降级）。
    /// </summary>
    public string BackendName { get; set; } = string.Empty;

    /// <summary>
    /// 是否运行在操作系统原生密钥链之上。
    /// </summary>
    public bool IsOsKeyring { get; set; }

    /// <summary>
    /// 当前后端是否可用。
    /// </summary>
    public bool IsAvailable { get; set; }

    /// <summary>
    /// 面向体检与用户的安全级别说明。
    /// </summary>
    public string SecurityNote { get; set; } = string.Empty;
}
