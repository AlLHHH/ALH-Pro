using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;

namespace ALHPro;

/// <summary>随本次成片提交的不可变摘要。界面探测输出文件期间，其他任务可以继续运行。</summary>
public sealed record VideoRunReport(string EncoderInfo, string? DedupShort, string? DedupReport, string? SourceColorSummary);

public static partial class VideoService
{
    // 每个批次有独立等待信号。子进程暂停开关是全局的，最后一个视频持有者只释放本组取得的暂停。
    internal sealed class VideoRunPause
    {
        private static readonly object Gate = new();
        private static int _holders;
        private static bool _ownsProcessPause;
        private TaskCompletionSource<bool>? _resume;
        internal bool Paused => Volatile.Read(ref _resume) != null;

        internal void Pause()
        {
            lock (Gate)
            {
                if (_resume != null) return;
                Volatile.Write(ref _resume, new(TaskCreationOptions.RunContinuationsAsynchronously));
                if (++_holders > 1 || Volatile.Read(ref IsPaused)) return;
                _ownsProcessPause = true;
                try { SuspendActiveProcess(); }
                catch (InvalidOperationException) { /* 枚举时子进程刚退出，仍要在恢复时清理暂停态。 */ }
            }
        }

        internal void Resume()
        {
            lock (Gate)
            {
                if (_resume is not { } signal) return;
                try
                {
                    if (--_holders == 0 && _ownsProcessPause)
                    {
                        _ownsProcessPause = false;
                        if (Volatile.Read(ref IsPaused)) ResumeActiveProcess();
                    }
                }
                catch (InvalidOperationException) { /* 子进程已退出或释放。 */ }
                finally
                {
                    Volatile.Write(ref _resume, null);
                    signal.TrySetResult(true);
                }
            }
        }

        internal async Task WaitAsync(CancellationToken ct)
        {
            while (Volatile.Read(ref _resume) is { } signal)
                await signal.Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    // 看门狗和取消回调只处理自己持有的进程。批次结束时才由暂停持有者释放全局暂停。
    private static void KillVideoChild(Process child)
    {
        if (Volatile.Read(ref IsPaused))
            try { NtResumeProcess(child.Handle); } catch { }
        try { child.Kill(entireProcessTree: true); } catch { }
    }

    private static string DescribeVideoEncoder(string encoder, int width, int height)
    {
        bool cpu = encoder is "libx264" or "libx265";
        string info = $"{encoder} ({(cpu ? "CPU 软编" : "GPU 硬编")})";
        if (encoder == "libx265" || encoder.StartsWith("hevc", StringComparison.OrdinalIgnoreCase))
        {
            info += " (H.265 更省空间，极老设备可能无法播放)";
            if (VideoEncodeGuard.ExceedsH264Limit(width, height))
                info += $" — 输出 {width}×{height} 超过 H.264 上限 {VideoEncodeGuard.H264MaxDimension}，已按尺寸改用 HEVC";
        }
        return info;
    }

    private static void PublishReport(VideoRunReport report, Action<VideoRunReport>? onReport)
    {
        // 兼容旧调用方的最近一次结果。任务自身只使用本次回传的快照。
        LastSourceColorSummary = report.SourceColorSummary;
        LastDedupReport = report.DedupReport;
        LastDedupShort = report.DedupShort;
        LastVideoEncoderInfo = report.EncoderInfo;
        try { onReport?.Invoke(report); }
        catch (Exception ex) { AppLogger.Warn($"成片已提交，处理摘要回调失败 · {ex.Message}"); }
    }
}
