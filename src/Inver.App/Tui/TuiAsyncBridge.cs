namespace Inver.App.Tui;

/// <summary>
/// 在 <c>Terminal.Gui v2</c> 主循环（已安装 <c>MainLoopSyncContext</c>）上同步等待异步操作时的线程桥接工具。
/// 始终通过线程池执行异步任务以避免 <c>SynchronizationContext</c> 捕获导致的 UI 线程死锁。
/// </summary>
internal static class TuiAsyncBridge
{
    /// <summary>
    /// 在无 <see cref="SynchronizationContext"/> 的线程池上下文中执行异步操作并同步等待其完成。
    /// </summary>
    /// <param name="work">待执行的异步委托（不得直接操作 UI 控件）。</param>
    public static void RunOffUiContext(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task.Run(work).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 在无 <see cref="SynchronizationContext"/> 的线程池上下文中执行带返回值的异步操作并同步等待结果。
    /// </summary>
    /// <typeparam name="T">返回值类型。</typeparam>
    /// <param name="work">待执行的异步委托（不得直接操作 UI 控件）。</param>
    /// <returns>异步任务完成后的返回值。</returns>
    public static T RunOffUiContext<T>(Func<Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return Task.Run(work).GetAwaiter().GetResult();
    }
}
