namespace Inver.Core.Concurrency;

/// <summary>
/// 基于基准库锁目录的跨进程工程级排他文件锁，确保前台 TUI 与后台 MCP 并发读写安全。
/// </summary>
public sealed class ProjectLock : IAsyncDisposable, IDisposable
{
    private const string LOCK_DIR_NAME = "locks";
    private const string LOCK_FILE_EXTENSION = ".lock";
    private const int RETRY_DELAY_MILLISECONDS = 50;
    private const int DEFAULT_TIMEOUT_SECONDS = 15;

    private FileStream? _lockStream;

    private ProjectLock(FileStream lockStream, string lockFilePath)
    {
        _lockStream = lockStream;
        LockFilePath = lockFilePath;
    }

    /// <summary>
    /// 当前持有的锁文件绝对路径。
    /// </summary>
    public string LockFilePath { get; }

    /// <summary>
    /// 异步获取指定资源键（工程 ID 或 <c>_meta</c>）的跨进程排他锁。
    /// </summary>
    /// <param name="vaultPath">本机基准库根目录。</param>
    /// <param name="lockKey">锁标识键（例如工程 ID 或 <c>_meta</c>）。</param>
    /// <param name="timeout">获取超时时间；为 <c>null</c> 时默认 15 秒。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已获取的锁句柄，释放后自动解锁。</returns>
    public static async Task<ProjectLock> AcquireAsync(
        string vaultPath,
        string lockKey,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(vaultPath))
        {
            throw new ArgumentException("基准库路径不能为空。", nameof(vaultPath));
        }

        if (string.IsNullOrWhiteSpace(lockKey))
        {
            throw new ArgumentException("锁标识键不能为空。", nameof(lockKey));
        }

        string locksDir = Path.Combine(vaultPath, LOCK_DIR_NAME);
        Directory.CreateDirectory(locksDir);

        string safeKey = SanitizeKey(lockKey);
        string lockFilePath = Path.Combine(locksDir, safeKey + LOCK_FILE_EXTENSION);
        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(DEFAULT_TIMEOUT_SECONDS);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + effectiveTimeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                FileStream stream = new(
                    lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
                return new ProjectLock(stream, lockFilePath);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(RETRY_DELAY_MILLISECONDS, cancellationToken);
            }
            catch (IOException ex)
            {
                throw new TimeoutException($"等待工程锁超时（{effectiveTimeout.TotalSeconds:F1}s）: {lockKey}", ex);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lockStream?.Dispose();
        _lockStream = null;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static string SanitizeKey(string lockKey)
    {
        char[] invalidChars = Path.GetInvalidFileNameChars();
        char[] buffer = lockKey.Trim().ToCharArray();
        for (int index = 0; index < buffer.Length; index++)
        {
            if (Array.IndexOf(invalidChars, buffer[index]) >= 0 || buffer[index] == '/' || buffer[index] == '\\')
            {
                buffer[index] = '_';
            }
        }

        return new string(buffer);
    }
}
