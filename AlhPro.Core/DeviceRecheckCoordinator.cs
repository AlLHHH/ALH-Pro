using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlhPro.Core;

/// <summary>
/// 设备复查的并发协调器：同一时刻只允许一次手动复查，并发请求返回同一个在途 Task。
/// 只负责单飞、收尾复位与通知隔离，不涉及 UI 或设备探测本身。
/// 约定：work 在后台线程执行；无论成功、同步抛错还是异步异常，都会先复位在途状态，
/// 再执行一次完成通知，最后完成返回的 Task（失败时 faulted）。
/// </summary>
public sealed class DeviceRecheckCoordinator
{
    private readonly object _gate = new();
    private Task? _current;
    private bool _running;

    /// <summary>当前是否有一次手动复查在途（从启动请求到收尾通知完成前均为 true）。</summary>
    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    /// <summary>等待在途复查结束（吞掉异常，仅用于串行等待/复用结果，不负责报错）。</summary>
    public void WaitIfRunning()
    {
        Task? task;
        lock (_gate) task = _running ? _current : null;
        if (task is null) return;
        try { task.GetAwaiter().GetResult(); } catch { }
    }

    /// <summary>
    /// 启动一次手动复查；已有在途复查时直接返回同一个 Task（同一实例，不重复执行也不重复通知）。
    /// 启动同步失败也会在此可靠收尾：复位在途状态、调用一次 onFinished，并返回 faulted Task。
    /// </summary>
    public Task RunAsync(Func<Task?> work, Action? onFinished = null, Action<Exception>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(work);

        TaskCompletionSource<object?> completion;
        lock (_gate)
        {
            if (_running && _current is not null) return _current;
            _running = true;
            completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _current = completion.Task;
        }

        void Finish(Exception? failure)
        {
            lock (_gate)
            {
                _running = false;
                _current = null;
            }
            // 完成通知在状态复位之后执行；通知本身抛错也不能影响收尾、报错与后续重试。
            try { onFinished?.Invoke(); } catch { }
            if (failure is not null)
            {
                try { onFailure?.Invoke(failure); } catch { }
                completion.TrySetException(failure);
                // 保留 Task 的 faulted 语义给 await 调用者，同时标记为已观察，避免 void 调用路径产生未观察异常。
                _ = completion.Task.ContinueWith(
                    t => { _ = t.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                completion.TrySetResult(null);
            }
        }

        try
        {
            _ = Task.Run(async () =>
            {
                Exception? failure = null;
                try
                {
                    Task? pending = work();
                    if (pending is not null) await pending.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                Finish(failure);
            });
        }
        catch (Exception ex)
        {
            // Task.Run 本身同步失败（极少见）：同样完整收尾，且不让调用方卡在在途状态。
            Finish(ex);
        }
        return completion.Task;
    }

    /// <summary>逐个调用多播委托里的监听器；单个监听器抛异常不影响其余监听器。</summary>
    public static void InvokeAllSafely(Action? handlers, Action<Exception>? onListenerError = null)
    {
        if (handlers is null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch (Exception ex)
            {
                try { onListenerError?.Invoke(ex); } catch { }
            }
        }
    }
}
