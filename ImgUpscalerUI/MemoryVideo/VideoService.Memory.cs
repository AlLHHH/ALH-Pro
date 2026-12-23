using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;

namespace ALHPro;

public static partial class VideoService
{
    private sealed record MemoryJob(string Ffmpeg, string Input, string Source, string Filter, string AnalysisFilter, string Output, string SampleAspect,
        int W, int H, int OutW, int OutH, long TrimUs, double InRate, bool Vfr, bool Interpolate, int Multiplier,
        double? Target, bool ContentRateBase, string InterpModel, SceneCutOptions? Scene, bool Upscale,
        string Engine, string Model, int Scale, int Gpu, string Encoder, int Quality, string? PostFilter,
        bool Mute, bool Trimmed, MemoryDedup Dedup, IProgress<(int pct, string msg)>? Progress, Func<Task>? Pause, bool RifeFailedProbe, Func<string, Task<bool>> ApproveBackup);

    internal static bool MemoryVideoEnabled =>
        Environment.GetEnvironmentVariable("ALH_ZERO_DISK") != "0";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string model, int gpu, int w, int h), bool>
        RifeMemoryChecks = new();

    private static async Task<IMemoryFrameInterpolator?> OpenMemoryRifeAsync(MemoryJob j, MemoryVideoModelOptions options, CancellationToken ct)
    {
        if (!j.Interpolate) return null;
        var key = (j.InterpModel, j.Gpu, j.W, j.H);
        bool known = RifeMemoryChecks.TryGetValue(key, out bool valid);
        if (!j.RifeFailedProbe && (!known || valid))
        {
            if (!MemoryVideoModels.TryCreateInterpolator(j.InterpModel, options, out var rife, out string why) || rife == null)
                throw new NotSupportedException(why);
            try
            {
                if (known) return rife;
                ct.ThrowIfCancellationRequested();
                var a = new byte[checked(j.W * j.H * 3)];
                var b = new byte[a.Length];
                var mid = new byte[a.Length];
                MemoryRifeProbe.Paint(a, j.W, j.H, 0);
                MemoryRifeProbe.Paint(b, j.W, j.H, 2);
                rife.Interpolate(a, b, j.W, j.H, 0.5f, mid);
                ct.ThrowIfCancellationRequested();
                valid = MemoryRifeProbe.IsSane(mid, j.W, j.H);
                RifeMemoryChecks[key] = valid;
                AppLogger.Info($"内存补帧画面自检 {key}，通过={valid}");
                if (valid) return rife;
            }
            catch { rife.Dispose(); throw; }
            rife.Dispose();
        }
        string reason = $"当前显卡上的 {j.InterpModel} 未通过画面检测，使用备用补帧引擎可能较慢。";
        if (!RifeOnnxService.Available()) throw new NotSupportedException(reason + "缺少 rife49.onnx");
        if (!await j.ApproveBackup(reason)) throw new OperationCanceledException("已取消备用引擎补帧", ct);
        ct.ThrowIfCancellationRequested();
        j.Progress?.Report((5, "内存处理 · 使用备用补帧引擎 DirectML"));
        return new MemoryDmlRife(j.Gpu, j.W, j.H, ct);
    }

    private static async Task<(string? Output, VideoRenderTiming Timing)> TryMemoryVideoAsync(MemoryJob j, CancellationToken ct)
    {
        string tmp = Path.Combine(Path.GetDirectoryName(j.Output)!,
            Path.GetFileNameWithoutExtension(j.Output) + $".tmp{Guid.NewGuid():N}" + Path.GetExtension(j.Output));
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(tmp))))
            throw new DirectoryNotFoundException("输出目录不存在或不可访问，请重新选择输出目录。");
        bool moved = false, validated = false;
        VideoRenderTiming timing;
        App.ActiveProcesses.TrackOutput(tmp);
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                int tile = Math.Clamp(SafeRender.GetVideoTileSize(), 128, 512);
                int nativeScale = j.Upscale ? EngineScalePolicy.Decide(j.Engine, j.Model, j.Scale).EngineScale : 1;
                long frameBytes = MemoryVideoLimits.EstimateBytes(j.W, j.H, j.Interpolate, j.Scale, nativeScale, tile);
                long budget = MemoryVideoLimits.BudgetBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                    SafeRender.AvailableRamNowGB());
                if (frameBytes > budget)
                    throw new NotSupportedException($"帧与模型缓冲预计 {frameBytes >> 20} MB，超过可用预算 {budget >> 20} MB");
                j.Progress?.Report((4, "内存处理 · 准备模型和时间轴"));
                var options = new MemoryVideoModelOptions
                {
                    EnginesRoot = EngineService.EnginesDir, GpuId = j.Gpu,
                    UseVulkan = true, RequireVulkan = true, Threads = 2,
                    TileSize = tile,
                    TileOverlap = j.Model == "realesr-animevideov3" ? 20 : 32,
                    Log = AppLogger.Info, CancellationToken = ct
                };
                using var rife = await OpenMemoryRifeAsync(j, options, ct);
                IMemoryUpscaler? upscale = null;
                if (j.Upscale && !MemoryVideoModels.TryCreateUpscaler(j.Engine, j.Model, j.Scale, options, out upscale, out var err))
                    throw new NotSupportedException(err);
                using var sr = upscale;
                AppLogger.Info($"内存处理 · 补帧 {rife?.Model ?? "关"} {rife?.BackendName}，超分 {sr?.Model ?? "关"} {sr?.BackendName}，帧缓冲 {frameBytes / 1048576d:0.#} MB，分块 {options.TileSize}，边缘 {options.TileOverlap}");
                MemoryAnalysis a = await AnalyzeMemoryAsync(j, ct);
                ct.ThrowIfCancellationRequested();
                var streamTimer = System.Diagnostics.Stopwatch.StartNew();
                await StreamMemoryAsync(j, a, rife, sr, tmp, ct);
                timing = new VideoRenderTiming(true, streamTimer.Elapsed.TotalSeconds, a.SourceCount, j.W, j.H);
                AppLogger.Info($"内存流式处理（解码、推理和编码重叠）实测 {timing.Seconds:0.###} 秒");
                if (!await ValidateVideoFileAsync(tmp, 1, ct)) throw new InvalidDataException("内存编码结果不能解码");
                var size = await ProbeSizeAsync(tmp, ct);
                if (size != (j.OutW, j.OutH)) throw new InvalidDataException($"输出尺寸异常 {size}");
                double actualDuration = await ProbeDurationSeconds(tmp, ct);
                double expectedDuration = a.Plan.DurationUs * 1e-6;
                if (actualDuration > 0 && Math.Abs(actualDuration - expectedDuration) > Math.Max(0.10, 1.0 / a.Plan.Rate))
                    throw new InvalidDataException($"编码时长异常 {actualDuration:0.######} s，预期 {expectedDuration:0.######} s");
                if (j.Dedup.Mode != 0)
                {
                    int kept = a.Plan.Kept.Count;
                    LastDedupShort = $"内容帧率 {j.InRate:0.##}→{kept * 1e6 / a.Plan.DurationUs:0.##} fps · 去重 {a.SourceCount}→{kept} 帧";
                    LastDedupReport = LastDedupShort;
                    AppLogger.Info(LastDedupReport);
                }
                LastFramePostProcSeconds = 0;
                LastVideoEncoderInfo = $"{j.Encoder} ({(j.Encoder is "libx264" or "libx265" ? "CPU 软编" : "GPU 硬编")})";
                AppLogger.Info($"内存处理完成 · {a.SourceCount}→{a.Plan.Count} 帧，{a.Plan.DurationUs / 1e6:0.######} 秒，{LastVideoEncoderInfo}，时间戳管道 {a.Plan.Timed}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DedupTooStrongException
                and not UnauthorizedAccessException and not OutOfMemoryException and not MemoryVideoOutputException)
            {
                // 只允许在提交前回退。关闭程序时不能再启动另一轮拆帧。
                ct.ThrowIfCancellationRequested();
                AppLogger.Warn($"内存处理未完成，改用常规处理 · {ex.GetType().Name} {ex.Message}");
                j.Progress?.Report((3, "内存处理不可用，改用常规处理"));
                return (null, default);
            }
            ct.ThrowIfCancellationRequested();
            validated = true;
            try
            {
                string actual = OutputCommitRules.PublishUnique(tmp, j.Output, ct, AppLogger.Info);
                moved = true;
                return (actual, timing);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new IOException($"无法保存成片，已编码结果保留在 {tmp}。{ex.Message}", ex);
            }
        }
        finally
        {
            if (moved || (validated && !ct.IsCancellationRequested))
            {
                App.ActiveProcesses.ReleaseOutput(tmp);
                if (!moved) AppLogger.Warn($"成片改名失败，已保留校验通过的视频 {tmp}");
            }
            else App.ActiveProcesses.DiscardOutput(tmp);
        }
    }

    private static async Task StreamMemoryAsync(MemoryJob j, MemoryAnalysis a, IMemoryFrameInterpolator? rife,
        IMemoryUpscaler? sr, string tmp, CancellationToken ct)
    {
        var plan = a.Plan;
        int factor = sr?.TargetScale ?? 1;
        int w = checked(j.W * factor), h = checked(j.H * factor);
        string rate = FfprobeFps.RateArgument(plan.Rate);
        // NUT 没有逐帧时长字段，封装器按名义帧率补末帧时长。VFR 不能用全片平均值。
        if (plan.Timed && a.LastDurationUs is > 1000 and <= int.MaxValue)
            rate = $"1000000/{a.LastDurationUs}";
        string raw = plan.Timed ? "-f nut -i pipe:0" :
            $"-f rawvideo -pixel_format rgb24 -video_size {w}x{h} -framerate {rate} -i pipe:0";
        bool mp4 = tmp.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        bool fastStart = mp4 && new FileInfo(j.Input).Length < 2L * 1024 * 1024 * 1024;
        string sound = "-an";
        if (!j.Mute)
        {
            bool transcode = j.Trimmed || (mp4 && await ProbeAudioCodec(j.Input, ct) is not ("aac" or "mp3" or "ac3" or "eac3"));
            sound = $"-map 1:a:0? -c:a {(transcode ? "aac" : "copy")}";
        }
        string audioShift = j.Mute ? "" : VideoEncodeGuard.AudioOffsetArgs(a.OriginUs / 1e6);
        if (audioShift.Length > 0) AppLogger.Info($"内存处理 · 按首帧对齐音频 {audioShift.Trim()}");
        string post = string.IsNullOrWhiteSpace(j.PostFilter) ? "" : j.PostFilter + ",";
        string matrix = _outputColorPlan.args.Contains("bt709", StringComparison.Ordinal) ? "bt709" : "bt601";
        string vf = $"scale={j.OutW}:{j.OutH}:flags=lanczos:out_color_matrix={matrix},setsar={j.SampleAspect},{post}format=yuv420p";
        string timeBase = plan.Timed ? "-enc_time_base:v 1:1000000 -bf 0" : "";
        string duration = (plan.DurationUs / 1e6).ToString("0.######", CultureInfo.InvariantCulture);
        string enc = EncoderArgs(j.Encoder, j.Quality) + (IsPreviewOutput(j.Output) ? " -g 12" : "");
        string args = $"-v error -n -progress pipe:1 {raw} {audioShift}{j.Source} -map 0:v:0 -map_metadata 1 -map_chapters 1 " +
            $"{sound} {enc} -vf \"{vf}\" -fps_mode passthrough {timeBase} -metadata:s:v:0 rotate=0 " +
            $"-t {duration} {(fastStart ? "-movflags +faststart" : "")} \"{tmp}\"";
        await using var decoder = new MemoryVideoPipe(j.Ffmpeg,
            $"-v error {j.Source} -map 0:v:0 -an -sn -dn -vf \"{j.Dedup.BeforeScale}{j.Filter},format=rgb24\" -fps_mode passthrough -f rawvideo pipe:1", ct);
        var recipe = GetHwRecipe(j.Encoder);
        if (recipe?.NoPreset == true) args = StripPreset(args);
        await using var encoder = new MemoryVideoPipe(recipe?.Ffmpeg ?? j.Ffmpeg, args, ct, encoder: true);
        if (plan.Timed)
        {
            await encoder.WriteAsync(TimedVideoWire.BuildPreamble(w, h, rate));
            await encoder.WriteAsync(TimedVideoWire.BuildSyncPoint(0));
        }

        byte[] left = new byte[checked(j.W * j.H * 3)], right = new byte[left.Length];
        byte[] middle = rife == null ? Array.Empty<byte>() : new byte[left.Length];
        byte[] scaled = sr == null ? Array.Empty<byte>() : new byte[checked(w * h * 3)];
        int decoded = 0, emitted = 0, sentinels = 0;
        async Task ReadToAsync(int index, byte[] dest)
        {
            while (decoded <= index)
            {
                if (j.Pause != null) await j.Pause().WaitAsync(ct);
                if (!await decoder.ReadFrameAsync(dest)) throw new EndOfStreamException($"解码提前结束 {decoded}/{plan.Pts.Count}");
                decoded++;
            }
        }
        await ReadToAsync(0, left);
        long nextProgress = 0, nextRestCheck = Environment.TickCount64 + 30_000;
        var interpTime = new System.Diagnostics.Stopwatch();
        var upscaleTime = new System.Diagnostics.Stopwatch();
        for (int k = 0; k < plan.Kept.Count; k++)
        {
            bool last = k + 1 == plan.Kept.Count;
            int next = last ? plan.Pts.Count - 1 : plan.Kept[k + 1];
            await ReadToAsync(next, right);
            bool cut = false;
            if (a.Cuts.Count != 0)
                for (int i = plan.Kept[k] + 1; i <= next; i++) if (a.Cuts.Contains(i)) { cut = true; break; }
            foreach (var slot in plan.ForPair(k, emitted, cut))
            {
                ct.ThrowIfCancellationRequested();
                if (j.Pause != null) await j.Pause().WaitAsync(ct);
                if (Environment.TickCount64 >= nextRestCheck)
                {
                    await SafeRender.RestIfDueAsync(7 + (int)(88L * emitted / plan.Count), j.Progress, ct);
                    nextRestCheck = Environment.TickCount64 + 30_000;
                }
                byte[] frame = left;
                if (slot.Fraction > 0)
                {
                    interpTime.Start();
                    rife!.Interpolate(left, right, j.W, j.H, slot.Fraction, middle);
                    interpTime.Stop();
                    frame = middle;
                }
                if (sr != null)
                {
                    upscaleTime.Start();
                    sr.Upscale(frame, j.W, j.H, scaled);
                    upscaleTime.Stop();
                    frame = scaled;
                }
                if (plan.Timed) await encoder.WriteAsync(TimedVideoWire.BuildFrameHeader(slot.PtsUs, frame.Length));
                await encoder.WriteAsync(frame);
                emitted++;
                if (plan.Timed && last)
                {
                    long tail = plan.DurationUs - slot.PtsUs;
                    long nominal = TimedVideoWire.GuessFrameDurationMicros(rate);
                    if (tail > nominal + 1000 && TimedVideoWire.PlanTailSentinelPts(slot.PtsUs, tail, nominal) is long sentinel)
                    {
                        await encoder.WriteAsync(TimedVideoWire.BuildFrameHeader(sentinel, frame.Length));
                        await encoder.WriteAsync(frame);
                        sentinels++;
                    }
                }
                if (Environment.TickCount64 >= nextProgress || emitted == plan.Count)
                {
                    j.Progress?.Report((7 + (int)(88L * emitted / plan.Count), $"内存处理 已处理 {emitted} 帧 / 共 {plan.Count} 帧"));
                    nextProgress = Environment.TickCount64 + 250;
                }
            }
            (left, right) = (right, left);
        }
        if (await decoder.ReadFrameAsync(left)) throw new InvalidDataException("解码帧数超过时间表");
        await decoder.FinishAsync();
        await encoder.FinishAsync();
        AppLogger.Info($"内存处理耗时 · 补帧 {interpTime.Elapsed.TotalSeconds:0.###}s，超分含缩回 {upscaleTime.Elapsed.TotalSeconds:0.###}s，输出 {emitted} 帧");
        if (emitted != plan.Count || encoder.EncodedFrames != emitted + sentinels)
            throw new InvalidDataException($"编码帧数不符，计划 {plan.Count}，管道 {emitted}，实际 {encoder.EncodedFrames}");
    }
}
