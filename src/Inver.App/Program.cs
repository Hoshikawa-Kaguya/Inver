using System.Text;
using Inver.App.Cli;
using Inver.Core.Update;

namespace Inver.App;

/// <summary>
/// Inver 应用程序主入口。
/// </summary>
public static class Program
{
    /// <summary>
    /// 进程异步入口点。
    /// </summary>
    /// <param name="args">命令行参数数组。</param>
    /// <returns>进程退出码（0 表示成功）。</returns>
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        _ = SelfUpdateService.TryCleanupStaleBackupFiles();

        CliDispatcher dispatcher = new();
        return await dispatcher.ExecuteAsync(args);
    }
}
