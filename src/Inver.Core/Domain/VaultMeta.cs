namespace Inver.Core.Domain;

/// <summary>
/// 保存在基准库 <c>meta</c> 分支中的基准库元信息与凭据密钥封装头。
/// </summary>
public sealed class VaultMeta
{
    /// <summary>
    /// 当前基准库元信息格式版本。
    /// </summary>
    public const int CURRENT_SCHEMA_VERSION = 1;

    /// <summary>
    /// 元信息格式版本。
    /// </summary>
    public int SchemaVersion { get; set; } = CURRENT_SCHEMA_VERSION;

    /// <summary>
    /// 基准库唯一标识。
    /// </summary>
    public string VaultId { get; set; } = string.Empty;

    /// <summary>
    /// 指示当前基准库是否启用了端到端凭据加密。
    /// </summary>
    public bool EncryptionEnabled { get; set; }

    /// <summary>
    /// 主口令密钥派生参数；未启用加密时为 <c>null</c>。
    /// </summary>
    public KdfParameters? Kdf { get; set; }

    /// <summary>
    /// 由主口令派生密钥包装后的库数据密钥（Base64 编码）。
    /// </summary>
    public string? WrappedVdk { get; set; }

    /// <summary>
    /// 可选的由应急恢复密钥包装后的库数据密钥（Base64 编码）。
    /// </summary>
    public string? RecoveryWrappedVdk { get; set; }

    /// <summary>
    /// 基准库创建的 UTC 时间。
    /// </summary>
    public DateTimeOffset CreatedAtUtc { get; set; }
}

/// <summary>
/// 主口令密钥派生函数（Argon2id）参数集。
/// </summary>
public sealed class KdfParameters
{
    /// <summary>
    /// 默认密钥派生算法名称。
    /// </summary>
    public const string DEFAULT_ALGORITHM = "argon2id";

    /// <summary>
    /// 默认内存成本（64 MiB，单位 KiB）。
    /// </summary>
    public const int DEFAULT_MEMORY_KIB = 65_536;

    /// <summary>
    /// 默认时间迭代次数。
    /// </summary>
    public const int DEFAULT_ITERATIONS = 3;

    /// <summary>
    /// 默认并行度。
    /// </summary>
    public const int DEFAULT_PARALLELISM = 4;

    /// <summary>
    /// 密钥派生算法标识。
    /// </summary>
    public string Algorithm { get; set; } = DEFAULT_ALGORITHM;

    /// <summary>
    /// 内存消耗（单位 KiB）。
    /// </summary>
    public int MemoryKiB { get; set; } = DEFAULT_MEMORY_KIB;

    /// <summary>
    /// 迭代次数。
    /// </summary>
    public int Iterations { get; set; } = DEFAULT_ITERATIONS;

    /// <summary>
    /// 并行线程度。
    /// </summary>
    public int Parallelism { get; set; } = DEFAULT_PARALLELISM;

    /// <summary>
    /// 随机盐值（Base64 编码）。
    /// </summary>
    public string SaltBase64 { get; set; } = string.Empty;
}
