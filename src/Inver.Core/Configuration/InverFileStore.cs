using System.Text;
using System.Text.Json;

namespace Inver.Core.Configuration;

/// <summary>
/// 提供全工程共享的无 BOM UTF-8 编码实例与基于临时文件替换的原子持久化写入方法。
/// </summary>
public static class InverFileStore
{
    /// <summary>
    /// 统一采用的无 BOM UTF-8 文本编码。
    /// </summary>
    public static UTF8Encoding Utf8NoBom { get; } = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 以同目录临时文件替换的方式原子写入 UTF-8 文本文件，避免中途中断破坏原文件。
    /// </summary>
    /// <param name="filePath">目标文件绝对路径。</param>
    /// <param name="content">待写入完整文本内容。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task WriteTextAtomicAsync(
        string filePath,
        string content,
        CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, content, Utf8NoBom, cancellationToken);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>
    /// 将对象序列化为带尾随换行的标准缩进 JSON 并原子写入磁盘。
    /// </summary>
    /// <typeparam name="T">序列化对象类型。</typeparam>
    /// <param name="filePath">目标 JSON 文件路径。</param>
    /// <param name="value">要写入的对象实例。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static Task WriteJsonAtomicAsync<T>(
        string filePath,
        T value,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(value, InverJsonOptions.Default) + "\n";
        return WriteTextAtomicAsync(filePath, json, cancellationToken);
    }
}
