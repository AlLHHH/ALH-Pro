using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;
using static AlhPro.Tests.MotionWorkflowAuditTests;

namespace AlhPro.Tests;

// 这些集成测试会实际操作测试进程内的暂停开关和 FFmpeg 子进程。
[CollectionDefinition(nameof(MotionRunStateTests), DisableParallelization = true)]
public sealed class VideoRunStateCollection { }

[Collection(nameof(MotionRunStateTests))]
public sealed class MotionRunStateTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static Type AppType(string name) => MotionAppFactAttribute.App.GetType("ALHPro." + name, true)!;
    private static FieldInfo GlobalPause => AppType("VideoService").GetField("IsPaused", Static)!;
    private static bool Paused => (bool)GlobalPause.GetValue(null)!;

    [Theory]
    [InlineData("vkQueueSubmit failed -4")]
    [InlineData("vkWaitForFences failed -4")]
    [InlineData("VK_ERROR_DEVICE_LOST")]
    public void RifeRejectsGpuFailuresSplitAcrossReadsEvenWithLongTrailingOutput(string marker)
    {
        for (int i = 0; i <= marker.Length; i++)
        {
            var log = new RifeVulkanLog();
            log.Append("queueC=2[8] queueG=0[16] queueT=1[2]\n");
            log.ThrowIfFailed();
            log.Append(marker[..i]);
            log.Append(marker[i..]);
            log.Append(new string(' ', 12000));
            Assert.Throws<InvalidOperationException>(log.ThrowIfFailed);
        }
    }

    [MotionAppFact]
    public async Task RifeZeroExitWithQueueFailureDoesNotDeliverFrames()
    {
        var run = AppType("VideoService").GetMethod("RunAsync", Static)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (string redirect in new[] { "", " 1>&2" })
        {
            var attempt = (Task)run.Invoke(null, [
                System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /c echo vkQueueSubmit failed -4" + redirect,
                null, timeout.Token, "补帧", 47, null, null, null])!;
            var err = await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
            Assert.Contains("vkQueueSubmit failed", err.Message);
        }
    }

    [MotionAppFact]
    public void RifeWindowUsesSafeThreadsAndRejectsGpuErrorsBeforeReturningPixels()
    {
        var safe = AppType("SafeRender").GetMethod("GetEngineThreadArgs", BindingFlags.Static | BindingFlags.Public)!;
        Assert.Equal("-j 1:1:1", ((string)safe.Invoke(null, null)!).Trim());
        string source = ReadRepoFile("ImgUpscalerUI", "MemoryVideo", "MemoryRifeMicroWindow.cs");
        Assert.Contains("SafeRender.GetEngineThreadArgs()", source);
        Assert.DoesNotContain("-j 1:2:2", source);
        int check = source.IndexOf("diagnostics.ThrowIfFailed()", StringComparison.Ordinal);
        Assert.True(check > 0 && check < source.IndexOf("await onInterpolatedFrame(", StringComparison.Ordinal));
    }

    private sealed class PauseHandle : IDisposable
    {
        private readonly object _run = Activator.CreateInstance(AppType("VideoService+VideoRunPause"), nonPublic: true)!;
        public void Pause() => _run.GetType().GetMethod("Pause", Instance)!.Invoke(_run, null);
        public void Resume() => _run.GetType().GetMethod("Resume", Instance)!.Invoke(_run, null);
        public Task WaitAsync(CancellationToken ct) =>
            (Task)_run.GetType().GetMethod("WaitAsync", Instance)!.Invoke(_run, [ct])!;
        public void Dispose() => Resume();
    }

    [MotionAppFact]
    public async Task Managed_pause_has_one_owner_per_batch_and_preserves_a_foreign_pause()
    {
        Assert.False(Paused);
        using var first = new PauseHandle();
        using var second = new PauseHandle();
        first.Pause();
        first.Pause();
        second.Pause();
        Task pending = first.WaitAsync(default);
        Assert.False(pending.IsCompleted);
        first.Resume();
        first.Resume();
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(Paused);
        second.Resume();
        Assert.False(Paused);
        GlobalPause.SetValue(null, true);
        try
        {
            first.Pause();
            first.Resume();
            second.Resume();
            Assert.True(Paused);
        }
        finally { GlobalPause.SetValue(null, false); }
    }

    [MotionAppFact(needsFfmpeg: true)]
    public async Task Cancelling_without_a_child_releases_the_next_pipe_watchdog()
    {
        using var run = new PauseHandle();
        using var cts = new CancellationTokenSource();
        run.Pause();
        var io = new FrameIoTasks();
        Task frame = io.BeforeFrameAsync(() => run.WaitAsync(cts.Token), cts.Token);
        Assert.False(frame.IsCompleted);
        Assert.True(Paused);
        cts.Cancel();
        run.Resume(); // 强制结束
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => frame);
        run.Resume(); // 批次 finally
        Assert.False(Paused);

        // 启动不出视频帧的真实管道，立即触发生产计时器回调，避免等待 90 秒。
        var pipeType = AppType("MemoryVideoPipe");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var pipe = (IAsyncDisposable)Activator.CreateInstance(pipeType, "ffmpeg.exe",
            "-re -f lavfi -i anullsrc -t 10 -f null -", timeout.Token, false, null)!;
        var process = (Process)pipeType.GetField("_process", Instance)!.GetValue(pipe)!;
        Assert.False(process.HasExited);
        pipeType.GetMethod("CheckStall", Instance)!.Invoke(pipe, [null]);
        var finish = (Task)pipeType.GetMethod("FinishAsync")!.Invoke(pipe, null)!;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => finish.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("视频管道", error.Message);
        Assert.True(process.HasExited);
    }

    [MotionAppFact]
    public async Task A_second_commit_cannot_replace_a_report_waiting_for_output_probe()
    {
        Type reportType = AppType("VideoRunReport");
        var publish = AppType("VideoService").GetMethod("PublishReport", Static)!;
        object first = Activator.CreateInstance(reportType, "h264_nvenc", "24→12", "去重 50%", "HDR")!;
        object second = Activator.CreateInstance(reportType, "libx264", null, null, null)!;
        object? receivedA = null, receivedB = null;
        Action<object> collectA = value => receivedA = value;
        Action<object> collectB = value => receivedB = value;
        publish.Invoke(null, [first, collectA]);
        await Task.Run(() => publish.Invoke(null, [second, collectB]));
        Assert.Same(first, receivedA);
        Assert.Same(second, receivedB);
        Assert.Equal("h264_nvenc", reportType.GetProperty("EncoderInfo")!.GetValue(receivedA));
        Assert.Equal("24→12", reportType.GetProperty("DedupShort")!.GetValue(receivedA));
        Assert.Equal("去重 50%", reportType.GetProperty("DedupReport")!.GetValue(receivedA));
        Assert.Equal("HDR", reportType.GetProperty("SourceColorSummary")!.GetValue(receivedA));
        Assert.Null(reportType.GetProperty("SourceColorSummary")!.GetValue(receivedB));
    }

    [Fact]
    public void Both_commits_and_preview_use_the_run_snapshot_and_cancellation_releases_only_its_pause()
    {
        string service = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        string memory = ReadRepoFile("ImgUpscalerUI", "MemoryVideo", "VideoService.Memory.cs");
        string view = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Equal(2, service.Split("PublishReport(new VideoRunReport(").Length - 1);
        Assert.Contains("onReport: value => report = value", view);
        Assert.Contains("new PreviewResult(outPath, report?.SourceColorSummary)", view);
        Assert.Contains("_previewColor = previewResult?.SourceColorSummary", view);
        foreach (string name in new[] { "LastSourceColorSummary", "LastDedupShort", "LastDedupReport", "LastVideoEncoderInfo" })
        {
            Assert.DoesNotContain("VideoService." + name, view);
            Assert.DoesNotContain(name, memory);
        }
        Assert.Contains("finally { pause?.Resume(); }", view);
        Assert.Contains("_runPause?.Resume();", view[view.IndexOf("private void ReleaseVideoRun()", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("ResumeActiveProcess();", service);
        Assert.Equal(4, service.Split("KillVideoChild(p);").Length - 1);
    }

    [Theory]
    [InlineData(641, 359, 640, 358)]
    [InlineData(641, 360, 640, 360)]
    [InlineData(640, 359, 640, 358)]
    [InlineData(4097, 2160, 4096, 2160)]
    public void Odd_rgb_frames_keep_the_requested_size_and_encoding_uses_the_even_preflight_size(int w, int h, int ew, int eh)
    {
        var blur = new MotionBlurSettings(0, 90, 80, 2);
        var rgb = VideoEncodeGuard.PlanOutputSize(ew, eh, 1, false, w, h);
        Assert.Equal((w, h), rgb);
        var plan = MotionBlurRouting.PlanEncoding(rgb.Width, rgb.Height, blur);
        Assert.Equal((ew, eh), (plan.Width, plan.Height));
        Assert.Equal($"scale={ew}:{eh},setsar=1", plan.AlignmentFilter);
        Assert.False(VideoEncodeGuard.ExceedsH264Limit(plan.Width, plan.Height));
        Assert.Contains($"testsrc=size={ew}x{eh}:", VideoEncodeGuard.BuildPreflightCommand(
            plan.Width, plan.Height, 30, "-c:v libx264 -pix_fmt yuv420p", "check.mp4"));
        Assert.False(MotionBlurRouting.PlanMemory(ew, eh, rgb.Width, rgb.Height, false, false, 1, false, false,
            blur, 0, false, false, "realesrgan").Eligible);
        Assert.Null(MotionBlurRouting.PlanEncoding(ew, eh, blur).AlignmentFilter);
        Assert.Null(MotionBlurRouting.PlanEncoding(w, h, default).AlignmentFilter);
    }

    [MotionAppFact(needsFfmpeg: true)]
    public async Task Odd_and_decoder_padded_frames_encode_at_the_same_planned_size_and_square_sar()
    {
        var plan = MotionBlurRouting.PlanEncoding(641, 359, new(1, 90, 80, 2));
        foreach (string size in new[] { "641x359", "642x360" })
        {
            var start = new ProcessStartInfo("ffmpeg.exe", $"-nostdin -hide_banner -f lavfi -i testsrc=size={size}:rate=1 "
                + $"-frames:v 1 -vf {plan.AlignmentFilter},format=yuv420p,showinfo -f null -")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            };
            using var process = Process.Start(start)!;
            Task<string> read = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            string log = await read;
            Assert.True(process.ExitCode == 0, log);
            Assert.Contains("sar:1/1 s:640x358", log);
        }
    }
}
