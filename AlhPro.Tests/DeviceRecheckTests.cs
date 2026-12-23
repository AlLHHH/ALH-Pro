using AlhPro.Core;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlhPro.Tests;

/// <summary>设备复查并发收尾（B 路）的可执行回归测试：单飞复用、失败重试、通知隔离与状态复位。</summary>
public class DeviceRecheckCoordinatorTests
{
    [Fact]
    public async Task Concurrent_manual_rechecks_share_the_same_in_flight_task_and_notify_once()
    {
        var coordinator = new DeviceRecheckCoordinator();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int workRuns = 0, finished = 0;

        async Task Work()
        {
            Interlocked.Increment(ref workRuns);
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
        }

        Task first = coordinator.RunAsync(Work, () => Interlocked.Increment(ref finished));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task second = coordinator.RunAsync(Work, () => Interlocked.Increment(ref finished));
        Task third = coordinator.RunAsync(Work, () => Interlocked.Increment(ref finished));

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.True(coordinator.IsRunning);
        Assert.Equal(1, Volatile.Read(ref workRuns));

        release.TrySetResult(true);
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(coordinator.IsRunning);
        Assert.Equal(1, Volatile.Read(ref workRuns));
        Assert.Equal(1, Volatile.Read(ref finished));
    }

    [Fact]
    public async Task Async_failure_releases_state_notifies_once_and_retry_starts_a_new_task()
    {
        var coordinator = new DeviceRecheckCoordinator();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int runs = 0, finished = 0, failures = 0;

        async Task Work()
        {
            int n = Interlocked.Increment(ref runs);
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            if (n == 1) throw new InvalidOperationException("probe-boom");
        }

        Task first = coordinator.RunAsync(
            Work,
            () => Interlocked.Increment(ref finished),
            _ => Interlocked.Increment(ref failures));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coordinator.IsRunning);
        release.TrySetResult(true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("probe-boom", ex.Message);
        Assert.False(coordinator.IsRunning);
        Assert.Equal(1, Volatile.Read(ref finished));
        Assert.Equal(1, Volatile.Read(ref failures));

        Task retry = coordinator.RunAsync(
            () => { Interlocked.Increment(ref runs); return Task.CompletedTask; },
            () => Interlocked.Increment(ref finished));
        Assert.NotSame(first, retry);
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TaskStatus.RanToCompletion, retry.Status);
        Assert.Equal(2, Volatile.Read(ref runs));
        Assert.Equal(2, Volatile.Read(ref finished));
        Assert.Equal(1, Volatile.Read(ref failures));
    }

    [Fact]
    public async Task Synchronous_work_failure_is_captured_reset_notified_and_retryable()
    {
        var coordinator = new DeviceRecheckCoordinator();
        int finished = 0, failures = 0;

        Task failed = coordinator.RunAsync(
            () => { throw new InvalidOperationException("sync-boom"); },
            () => Interlocked.Increment(ref finished),
            _ => Interlocked.Increment(ref failures));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => failed.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("sync-boom", ex.Message);
        Assert.False(coordinator.IsRunning);
        Assert.Equal(1, Volatile.Read(ref finished));
        Assert.Equal(1, Volatile.Read(ref failures));

        Task retry = coordinator.RunAsync(() => Task.CompletedTask, () => Interlocked.Increment(ref finished));
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref finished));
    }

    [Fact]
    public async Task Throwing_completion_callback_cannot_skip_error_report_or_next_retry()
    {
        var coordinator = new DeviceRecheckCoordinator();
        int failures = 0;

        Task failed = coordinator.RunAsync(
            () => Task.FromException(new InvalidOperationException("work-failed")),
            () => { throw new Exception("listener-boom"); },
            _ => Interlocked.Increment(ref failures));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => failed.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("work-failed", ex.Message);
        Assert.False(coordinator.IsRunning);
        Assert.Equal(1, Volatile.Read(ref failures));

        Task retry = coordinator.RunAsync(() => Task.CompletedTask, () => { throw new Exception("listener-boom-2"); });
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TaskStatus.RanToCompletion, retry.Status);
        Assert.False(coordinator.IsRunning);
    }

    [Fact]
    public void Multicast_listener_failure_does_not_skip_remaining_listeners()
    {
        int safeCalls = 0, errors = 0;
        Action? handlers = (Action)(() => { throw new InvalidOperationException("bad-listener"); })
            + (Action)(() => Interlocked.Increment(ref safeCalls));

        DeviceRecheckCoordinator.InvokeAllSafely(handlers, _ => Interlocked.Increment(ref errors));

        Assert.Equal(1, safeCalls);
        Assert.Equal(1, errors);
    }

    [Fact]
    public async Task Completion_notification_runs_after_state_reset_and_may_start_a_retry()
    {
        var coordinator = new DeviceRecheckCoordinator();
        bool runningInsideCallback = true;
        Task? nested = null;

        Task first = coordinator.RunAsync(
            () => Task.CompletedTask,
            () =>
            {
                runningInsideCallback = coordinator.IsRunning;
                nested = coordinator.RunAsync(() => Task.CompletedTask);
            });
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(runningInsideCallback);
        Assert.NotNull(nested);
        await nested!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(coordinator.IsRunning);
    }

    [Fact]
    public async Task WaitIfRunning_waits_for_completion_and_swallows_fault()
    {
        var coordinator = new DeviceRecheckCoordinator();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task failed = coordinator.RunAsync(async () =>
        {
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            throw new InvalidOperationException("wait-boom");
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var waited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = Task.Run(() =>
        {
            coordinator.WaitIfRunning();
            waited.TrySetResult(true);
        });
        release.TrySetResult(true);
        await waited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => failed.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(coordinator.IsRunning);
    }
}

/// <summary>B 路源码契约（AlhPro.Tests 引用不到 WinUI 的 ALHPro 程序集，沿用仓库源码契约口径）。</summary>
public class DeviceRecheckWiringTests
{
    [Fact]
    public void VulkanCheck_exposes_awaitable_single_flight_recheck_and_hides_old_report_while_running()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "VulkanCheck.cs"));
        Assert.Contains("internal static Task RecheckAsync()", code);
        Assert.Contains("internal static bool IsRechecking", code);
        Assert.Contains("public static void Recheck()", code);
        Assert.Contains("public static event Action? Completed;", code);
        Assert.Contains("_recheckCoordinator.RunAsync(", code);
        Assert.Contains("GetInvocationList()", CodeOnly(ReadRepoFile("AlhPro.Core", "DeviceRecheckCoordinator.cs")));
        Assert.Contains("get => IsRechecking ? \"\" : _report;", code);
        Assert.Contains("AlhPro.Core.DeviceRecheckCoordinator.InvokeAllSafely(handlers", code);
        Assert.Contains("Task.FromException(ex)", code);
    }

    [Fact]
    public void VulkanCheck_keeps_current_failure_report_and_success_only_cache_semantics()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "VulkanCheck.cs"));
        Assert.Contains("if (!GpuAvailable) return;", code);
        Assert.Contains("AppSettings.VulkanReport = _report;", code);
        Assert.Contains("未找到 waifu2x 引擎,无法检测 GPU 加速支持", code);
        Assert.Contains("无法启动 waifu2x 引擎进行 GPU 检测", code);
        Assert.Contains("检测过程出错: ", code);
        Assert.Contains("_lastProbeFailed = true;", code);
        // 过程失败必须让可等待调用者可区分（Task 报错）而不是伪装成“确证无 GPU”正常完成。
        Assert.Contains("if (_lastProbeFailed)", code);
        Assert.Contains("Task.FromException(_lastProbeFailure", code);
        // 手动复查失败不能把持久化缓存标成成功；成功缓存仍只由 Cache() 写入。
        Assert.DoesNotContain("AppSettings.VulkanGpuOk = true;", Block(code, "public static void Recheck()", "public static bool TryRecoverVulkan()"));
    }

    [Fact]
    public void AppSettings_persists_self_check_display_version_independently_with_old_config_defaults()
    {
        string settings = CodeOnly(ReadRepoFile("ImgUpscalerUI", "AppSettings.cs"));
        Assert.Contains("public static string SelfCheckDisplayVersion { get; set; } = \"\";", settings);
        Assert.Contains("SelfCheckDisplayVersion = d.SelfCheckDisplayVersion ?? \"\";", settings);
        Assert.Contains("SelfCheckDisplayVersion = SelfCheckDisplayVersion ?? \"\",", settings);
        Assert.Contains("public string SelfCheckDisplayVersion { get; set; } = \"\";", settings);
        // 无配置文件与读取异常都回到默认空串；UI 判断/赋值由 A 负责，这里只持久化。
        Assert.True(Count(settings, "SelfCheckDisplayVersion = \"\";") >= 2,
            "无配置文件/读取失败路径应把 SelfCheckDisplayVersion 复位为空串");
        // 绝不与设备探测通过标志混用
        Assert.DoesNotContain("SelfCheckDisplayVersion = d.VulkanGpuOk", settings);
        Assert.DoesNotContain("VulkanGpuOk = SelfCheckDisplayVersion", settings);
    }

    private static int Count(string src, string needle)
    {
        int n = 0, at = 0;
        while ((at = src.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    private static string Block(string src, string start, string end)
    {
        int a = src.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, "找不到起点:" + start);
        int b = src.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        Assert.True(b > a, "找不到终点:" + end);
        return src[a..b];
    }

    private static string CodeOnly(string src)
    {
        var sb = new System.Text.StringBuilder(src.Length);
        foreach (var line in src.Split('\n'))
        {
            bool inStr = false, inChar = false;
            int cut = line.Length;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inStr)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (inChar)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '\'') inChar = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == '\'') { inChar = true; continue; }
                if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') { cut = i; break; }
            }
            sb.Append(line[..cut]).Append('\n');
        }
        return sb.ToString();
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }
}
