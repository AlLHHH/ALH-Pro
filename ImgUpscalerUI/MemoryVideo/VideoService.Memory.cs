using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AlhPro.Core;

namespace ALHPro;

public static partial class VideoService
{
    private sealed record MemoryJob(string Ffmpeg, string Input, string Source, VideoColorPlan Colors, string Filter, string AnalysisFilter, string Output, string SampleAspect,
        int W, int H, int OutW, int OutH, long TrimUs, double InRate, bool Vfr, bool Interpolate, int Multiplier,
        double? Target, bool ContentRateBase, string InterpModel, SceneCutOptions? Scene, bool Upscale,
        string Engine, string Model, int Scale, int Gpu, string Encoder, int Quality, string? PostFilter,
        bool Mute, bool Trimmed, MemoryDedup Dedup, IProgress<(int pct, string msg)>? Progress, Func<Task>? Pause, bool RifeFailedProbe,
        Func<string, Task<bool>> ApproveBackup, MotionBlurSettings Blur, int BlurGpu, double NominalFps);

    internal static bool MemoryVideoEnabled =>
        Environment.GetEnvironmentVariable("ALH_ZERO_DISK") != "0";

    private static readonly ConcurrentDictionary<(string model, int gpu, int w, int h), bool>
        RifeMemoryChecks = new();

    private static readonly ConcurrentDictionary<(string engine, string model, int scale, int gpu), bool>
        UpscaleMemoryChecks = new();

    /// <summary>
    /// 内存视频超分首次使用前做一次 160×96 合成彩色渐变探针（仅约数十毫秒，按引擎/模型/倍率/GPU 缓存），
    /// 若输出全黑、黑带、纯平或严重偏色，立刻抛 NotSupportedException 自动回退到 2026 引擎/ONNX 兼容路线，
    /// 绝不等到整片跑完才出坏片。只检合成图，不会被用户黑屏转场误伤。
    /// </summary>
    private static void VerifyMemoryUpscaler(IMemoryUpscaler sr, MemoryJob j, CancellationToken ct)
    {
        int actualGpu = sr.VulkanDeviceIndex >= 0 ? sr.VulkanDeviceIndex : j.Gpu;
        var key = (j.Engine, j.Model, j.Scale, actualGpu);
        if (UpscaleMemoryChecks.TryGetValue(key, out bool cachedOk))
        {
            if (cachedOk) return;
            throw new NotSupportedException($"内存超分 {j.Engine}/{j.Model} ({sr.BackendName}) 先前画面自检未通过，改用常规处理");
        }
        ct.ThrowIfCancellationRequested();
        const int pw = MemoryUpscaleProbe.ProbeWidth;
        const int ph = MemoryUpscaleProbe.ProbeHeight;
        byte[] probeIn = new byte[pw * ph * 3];
        MemoryUpscaleProbe.Paint(probeIn, pw, ph);
        int outW = checked(pw * sr.TargetScale);
        int outH = checked(ph * sr.TargetScale);
        byte[] probeOut = new byte[checked(outW * outH * 3)];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        sr.Upscale(probeIn, pw, ph, probeOut);
        sw.Stop();
        ct.ThrowIfCancellationRequested();
        bool ok = MemoryUpscaleProbe.IsSane(probeOut, outW, outH, out string reason);
        UpscaleMemoryChecks[key] = ok;
        AppLogger.Info($"内存超分画面自检 {key} ({sr.BackendName})，通过={ok}，耗时 {sw.Elapsed.TotalMilliseconds:0.#} ms"
            + (ok ? "" : $"，原因={reason}"));
        if (!ok)
            throw new NotSupportedException($"内存超分画面自检未通过（{reason}），自动改用常规处理");
    }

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

    /// <summary>
    /// 解析供 ncnn.dll 核对的期望显卡名：绝不回退读取注册表下标（双卡机注册表序与 Vulkan 序常相反，
    /// 拿注册表 #0 核显去匹配反而会把独显重定位到核显）。先确保 VulkanCheck.Devices 已枚举并按精确 Id 取名；
    /// 仍为空表时仅在编号与设置一致时使用已落盘的真实卡名，否则留空交由 ResolveNcnnDeviceIndex 自动挑独显。
    /// </summary>
    private static string ResolveExpectedVulkanGpuName(int gpuId)
    {
        if (gpuId < 0) return "";
        try
        {
            if (VulkanCheck.Devices.Count == 0)
                VulkanCheck.EnsureEnumerated(1500);
            var devices = VulkanCheck.Devices;
            foreach (var d in devices)
                if (d.Id == gpuId) return d.Name ?? "";
            if (devices.Count > 0) return "";
        }
        catch { }
        if (gpuId == AppSettings.GpuIndex && !string.IsNullOrWhiteSpace(AppSettings.GpuName)
            && !GpuName.IsD3D12Translation(AppSettings.GpuName))
            return AppSettings.GpuName;
        return "";
    }

    private static async Task<(string? Output, VideoRenderTiming Timing, string? DedupSummary)> TryMemoryVideoAsync(MemoryJob j, CancellationToken ct)
    {
        string tmp = Path.Combine(Path.GetDirectoryName(j.Output)!,
            Path.GetFileNameWithoutExtension(j.Output) + $".tmp{Guid.NewGuid():N}" + Path.GetExtension(j.Output));
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(tmp))))
            throw new DirectoryNotFoundException("输出目录不存在或不可访问，请重新选择输出目录。");
        bool moved = false, validated = false;
        VideoRenderTiming timing;
        string? dedupSummary = null;
        MemoryVideoModelOptions? ncnnOptionsForTeardown = null;
        int ncnnNativeScaleForTeardown = 1;
        string ncnnGpuNameForTeardown = "";
        App.ActiveProcesses.TrackOutput(tmp);
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                string? rifeExe = RifePath;
                string rifeModelDir = "";
                bool rifeGpuAvailable = j.Interpolate && !j.RifeFailedProbe &&
                    MemoryRifeMicroWindow.CanUse(rifeExe, j.InterpModel, false, out rifeModelDir);
                bool useMicroWindow = rifeGpuAvailable && !j.Target.HasValue && j.Multiplier >= 2 &&
                    j.Dedup.Mode == 0 && !j.Vfr && !j.ContentRateBase &&
                    (long)j.W * j.H <= 3840L * 2160L;

                // 非均匀补帧（指定帧率/去重/VFR/超4K）前置短路：无需白跑整片时间轴解码或刷新显存/建网，直接交回分批 GPU 补帧
                if (j.Interpolate && !useMicroWindow && rifeGpuAvailable)
                {
                    AppLogger.Info("内存处理 · 当前补帧为非均匀时间轴/指定帧率/去重组合，改用分批 GPU 补帧以避免进程内 CPU Warp 降速");
                    return default;
                }

                int nativeScale = j.Upscale ? EngineScalePolicy.Decide(j.Engine, j.Model, j.Scale).EngineScale : 1;
                ncnnNativeScaleForTeardown = nativeScale;
                string gpuName = (j.Upscale || j.Interpolate) ? ResolveExpectedVulkanGpuName(j.Gpu) : "";
                ncnnGpuNameForTeardown = gpuName;
                if (j.Upscale) SafeRender.RefreshFreeVram();
                var gpuVram = j.Upscale
                    ? SafeRender.GetVramSnapshotForGpu(j.Gpu, gpuName, refreshFree: false)
                    : default;
                double? freeVramMeasured = (j.Upscale && gpuVram.FreeMeasured) ? gpuVram.FreeGb : null;
                double effectiveVramForPlan = gpuVram.EffectiveGb;
                var (tile, overlap, parallelTiles) = MemoryVideoLimits.ResolveTilePlan(
                    j.W, j.H, j.Engine, j.Model, nativeScale, SafeRender.GetVideoTileSize(j.Gpu, gpuVram), effectiveVramForPlan,
                    gpuName, freeVramMeasured);
                int threads = Math.Clamp(SafeRender.CpuCoreCount / 2, 2, 8);
                long frameBytes = MemoryVideoLimits.EstimateBytes(j.W, j.H, j.Interpolate, j.Scale, nativeScale, tile);
                long budget = MemoryVideoLimits.BudgetBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                    SafeRender.AvailableRamNowGB());
                if (j.Blur.Active)
                {
                    // PlanMemoryRoute 已保证开启模糊时中间帧尺寸与最终输出一致。
                    budget -= MotionBlurProcessor.EstimateBytes(j.OutW, j.OutH, j.Blur);
                    if (budget <= 0) throw new NotSupportedException("运动模糊与其他处理同时运行时内存不足");
                }
                if (frameBytes > budget)
                    throw new NotSupportedException($"帧与模型缓冲预计 {frameBytes >> 20} MB，超过可用预算 {budget >> 20} MB");
                int winWriteConc = MemoryVideoLimits.MicroWindowWriteConcurrency(Environment.ProcessorCount);
                int microOutputScale = j.Upscale ? Math.Max(1, j.Scale) : 1;
                int microWinMax = 0;
                if (useMicroWindow)
                {
                    microWinMax = MemoryVideoLimits.PlanMicroWindowSourceFrames(
                        j.Multiplier, j.W, j.H, budget, outputScale: microOutputScale);
                    long microPeak = MemoryVideoLimits.EstimateMicroWindowBytes(
                        j.W, j.H, j.Multiplier, microWinMax, winWriteConc, microOutputScale);
                    if (microPeak > budget)
                    {
                        AppLogger.Info($"内存处理 · RIFE GPU 微窗峰值预计 {microPeak >> 20} MB 超过可用预算 {budget >> 20} MB，改用常规处理");
                        return default;
                    }
                    long? tempFreeBytes = TryGetAvailableDiskBytes(EngineService.TempRoot);
                    if (tempFreeBytes.HasValue)
                    {
                        int diskWinMax = MemoryVideoLimits.ClampMicroWindowByDiskFree(
                            microWinMax, j.W, j.H, j.Multiplier, tempFreeBytes.Value);
                        if (diskWinMax < 2)
                        {
                            long minNeed = MemoryVideoLimits.EstimateMicroWindowDiskBytes(j.W, j.H, j.Multiplier, 2);
                            AppLogger.Info($"内存处理 · 临时盘可用空间 {tempFreeBytes.Value >> 20} MB 不足以容纳最小微窗（预计需 {minNeed >> 20} MB），改用常规处理");
                            return default;
                        }
                        if (diskWinMax < microWinMax)
                        {
                            AppLogger.Info($"内存处理 · 临时盘可用空间 {tempFreeBytes.Value >> 20} MB 偏紧，微窗源帧数从 {microWinMax} 收缩至 {diskWinMax}");
                            microWinMax = diskWinMax;
                        }
                    }
                }
                // 联合预算和微窗检查通过后才创建探测会话，资源异常仍可由本路线捕获并回退。
                if (j.Blur.Active)
                    PreflightMotionBlur(j.OutW, j.OutH, j.NominalFps, j.Blur, j.BlurGpu, isMemoryRoute: true, ct);
                j.Progress?.Report((4, "内存处理 · 准备模型和时间轴"));
                var options = new MemoryVideoModelOptions
                {
                    EnginesRoot = EngineService.EnginesDir,
                    GpuId = j.Gpu,
                    ExpectedGpuName = gpuName,
                    UseVulkan = true,
                    RequireVulkan = true,
                    Threads = threads,
                    TileSize = tile,
                    TileOverlap = overlap,
                    ParallelTiles = parallelTiles,
                    Log = AppLogger.Info,
                    CancellationToken = ct
                };

                // 先建网并完成数十毫秒画面自检，再做可能耗时的时间轴扫描：若显卡拒绑或自检不通过，零浪费立即回退常规路线
                IMemoryUpscaler? upscale = null;
                if (j.Upscale)
                {
                    ncnnOptionsForTeardown = options;
                    if (!MemoryVideoModels.TryCreateUpscaler(j.Engine, j.Model, j.Scale, options, out upscale, out var err))
                        throw new NotSupportedException(err);
                }
                using var sr = upscale;
                if (sr != null)
                    VerifyMemoryUpscaler(sr, j, ct);

                MemoryAnalysis a = await AnalyzeMemoryAsync(j, ct);
                ct.ThrowIfCancellationRequested();

                // 若满足微窗条件且时间轴计划为均匀整数倍率，则优先走原厂 RIFE GPU 微窗（避开 CPU Warp 瓶颈）
                if (useMicroWindow && (a.Plan.Count < 8 || a.Plan.Timed || a.Plan.Kept.Count != a.Plan.Pts.Count))
                    useMicroWindow = false;

                // 精确扫描后确认短片/变帧率无法走微窗：同样交回分批 GPU 补帧（using var sr 会自动释放）
                if (j.Interpolate && !useMicroWindow && rifeGpuAvailable)
                {
                    AppLogger.Info("内存处理 · 当前补帧为非均匀时间轴/指定帧率/去重组合，改用分批 GPU 补帧以避免进程内 CPU Warp 降速");
                    return default;
                }

                if (j.Interpolate && !useMicroWindow) ncnnOptionsForTeardown = options;
                if (useMicroWindow)
                {
                    await MemoryRifeMicroWindow.EnsureProbedAsync(rifeExe!, j.InterpModel, rifeModelDir, j.Gpu, j.W, j.H, ct);
                }
                using var rife = useMicroWindow ? null : await OpenMemoryRifeAsync(j, options, ct);
                string rifeDesc = useMicroWindow ? $"{j.InterpModel} GPU 滚动微窗" : (rife?.Model ?? "关") + " " + rife?.BackendName;
                string freeVramDesc = freeVramMeasured.HasValue ? $"{freeVramMeasured.Value:0.#} GB ({gpuVram.Source})" : "未实测";
                AppLogger.Info($"内存处理 · 补帧 {rifeDesc}，超分 {sr?.Model ?? "关"} {sr?.BackendName}，目标卡 {(string.IsNullOrEmpty(gpuName) ? $"GPU #{j.Gpu}" : gpuName)}，有效显存 {effectiveVramForPlan:0.#} GB，空闲显存 {freeVramDesc}，帧缓冲 {frameBytes / 1048576d:0.#} MB，分块 {options.TileSize}，边缘 {options.TileOverlap}，并发分块 {options.ParallelTiles}，线程 {options.Threads}");

                var streamTimer = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await StreamMemoryAsync(j, a, rife, useMicroWindow ? rifeExe : null, rifeModelDir, options, sr, tmp, budget, microWinMax, ct);
                }
                catch (Exception ex) when (a.FastProbed && !ct.IsCancellationRequested &&
                    ex is InvalidDataException or EndOfStreamException &&
                    (ex.Message.Contains("解码提前结束", StringComparison.Ordinal) ||
                     ex.Message.Contains("解码帧数超过时间表", StringComparison.Ordinal) ||
                     ex.Message.Contains("编码帧数不符", StringComparison.Ordinal)))
                {
                    // 快速探测极少数情况下与实际解码帧数不符，自动回退一次精确扫描重跑
                    AppLogger.Warn($"内存处理 · 快速时间轴探测与实际解码不一致（{ex.Message}），改用精确扫描重跑");
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    a = await AnalyzeMemoryAsync(j, ct, allowFastProbe: false);
                    if (j.Interpolate && rifeGpuAvailable &&
                        (!useMicroWindow || a.Plan.Count < 8 || a.Plan.Timed || a.Plan.Kept.Count != a.Plan.Pts.Count))
                    {
                        AppLogger.Info("内存处理 · 精确扫描确认补帧时间轴非均匀，改用分批 GPU 补帧以避免进程内 CPU Warp 降速");
                        return default;
                    }
                    streamTimer.Restart();
                    await StreamMemoryAsync(j, a, rife, useMicroWindow ? rifeExe : null, rifeModelDir, options, sr, tmp, budget, microWinMax, ct);
                }

                timing = new VideoRenderTiming(true, streamTimer.Elapsed.TotalSeconds, a.SourceCount, j.W, j.H);
                AppLogger.Info($"内存流式处理（三段异步重叠）实测 {timing.Seconds:0.###} 秒");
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
                    dedupSummary = $"内容帧率 {j.InRate:0.##}→{kept * 1e6 / a.Plan.DurationUs:0.##} fps · 去重 {a.SourceCount}→{kept} 帧";
                    AppLogger.Info(dedupSummary);
                }
                LastFramePostProcSeconds = 0;
                string encoderInfo = DescribeVideoEncoder(j.Encoder, j.OutW, j.OutH);
                AppLogger.Info($"内存处理完成 · {a.SourceCount}→{a.Plan.Count} 帧，{a.Plan.DurationUs / 1e6:0.######} 秒，{encoderInfo}，时间戳管道 {a.Plan.Timed}，补帧模式 {(useMicroWindow ? "GPU微窗" : "全内存")}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DedupTooStrongException
                and not UnauthorizedAccessException and not OutOfMemoryException and not MemoryVideoOutputException
                and not BlurEngineException { AllowRouteFallback: false })
            {
                // 只允许在提交前回退。关闭程序时不能再启动另一轮拆帧。
                ct.ThrowIfCancellationRequested();
                AppLogger.Warn($"内存处理未完成，改用常规处理 · {ex.GetType().Name} {ex.Message}");
                j.Progress?.Report((3, "内存处理不可用，改用常规处理"));
                return default;
            }
            ct.ThrowIfCancellationRequested();
            validated = true;
            try
            {
                string actual = OutputCommitRules.PublishUnique(tmp, j.Output, ct, AppLogger.Info);
                moved = true;
                return (actual, timing, dedupSummary);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new IOException($"无法保存成片，已编码结果保留在 {tmp}。{ex.Message}", ex);
            }
        }
        finally
        {
            // 按需回收 ncnn 全局 Vulkan 显存池（using var sr/rife 均已释放）：
            // 仅当任务失败/取消、跑过超重/4x 重模型，或实测剩余空闲显存 < 3.5GB 时才回收，
            // 既杜绝 8GB 卡重模型 3.8GB+ 显存池滞留换页，又保留轻模型连续批处理的热实例复用。
            if (ncnnOptionsForTeardown != null)
            {
                bool needRecycle = MemoryVideoLimits.ShouldRecycleVulkanPool(
                    j.Engine, j.Model, ncnnNativeScaleForTeardown, moved, freeVramGbAfterTask: null);
                if (!needRecycle)
                {
                    var afterSnap = SafeRender.GetVramSnapshotForGpu(j.Gpu, ncnnGpuNameForTeardown, refreshFree: true);
                    double? freeAfter = afterSnap.FreeMeasured ? afterSnap.FreeGb : null;
                    needRecycle = MemoryVideoLimits.ShouldRecycleVulkanPool(
                        j.Engine, j.Model, ncnnNativeScaleForTeardown, moved, freeAfter);
                }
                if (needRecycle)
                    MemoryNcnnRuntime.TryDestroyVulkanGpuInstance(ncnnOptionsForTeardown);
            }
            if (moved || (validated && !ct.IsCancellationRequested))
            {
                App.ActiveProcesses.ReleaseOutput(tmp);
                if (!moved) AppLogger.Warn($"成片改名失败，已保留校验通过的视频 {tmp}");
            }
            else App.ActiveProcesses.DiscardOutput(tmp);
        }
    }

    private readonly record struct DecodedFrameItem(int KeptIndex, byte[] Buffer, bool HasCutBefore);
    private readonly record struct EncodedFrameItem(byte[] Buffer, long PtsUs, bool IsSentinel);

    private static bool IsUniformIntegerSlots(List<MemoryFramePlan.Slot> slots, int multiplier)
    {
        if (slots.Count != multiplier || multiplier < 2) return false;
        for (int i = 0; i < multiplier; i++)
        {
            float expected = (float)i / multiplier;
            if (MathF.Abs(slots[i].Fraction - expected) > 1e-3f) return false;
        }
        return true;
    }

    private static long? TryGetAvailableDiskBytes(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch { return null; }
    }

    private static async Task StreamMemoryAsync(
        MemoryJob j, MemoryAnalysis a,
        IMemoryFrameInterpolator? rifeInProc, string? rifeMicroExe, string rifeModelDir,
        MemoryVideoModelOptions options, IMemoryUpscaler? sr, string tmp, long budget, int precomputedMicroWinMax, CancellationToken ct)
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
        // 输出宽高未变化时省掉昂贵的二维 Lanczos 重采样，仅保留色彩矩阵与格式转换
        string scalePart = (w == j.OutW && h == j.OutH)
            ? $"scale={j.Colors.OutputScaleOptions}"
            : $"scale={j.OutW}:{j.OutH}:flags=lanczos:{j.Colors.OutputScaleOptions}";
        string vf = $"{scalePart},setsar={j.SampleAspect},{post}format=yuv420p";
        string timeBase = plan.Timed ? "-enc_time_base:v 1:1000000 -bf 0" : "";
        string duration = (plan.DurationUs / 1e6).ToString("0.######", CultureInfo.InvariantCulture);
        string enc = EncoderArgs(j.Encoder, j.Quality, colors: j.Colors) + (IsPreviewOutput(j.Output) ? " -g 12" : "");
        string args = $"-v error -n -progress pipe:1 {raw} {audioShift}{j.Source} -map 0:v:0 -map_metadata 1 -map_chapters 1 " +
            $"{sound} {enc} -vf \"{vf}\" -fps_mode passthrough {timeBase} -metadata:s:v:0 rotate=0 " +
            $"-t {duration} {(fastStart ? "-movflags +faststart" : "")} \"{tmp}\"";

        // 与解码/编码子进程共用联动令牌：任一并发阶段出错触发 pipeCts.Cancel() 时立刻中断另一端的阻塞管道读写，防止收尾卡顿
        using var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pToken = pipeCts.Token;

        await using var decoder = new MemoryVideoPipe(j.Ffmpeg,
            $"-v error {j.Source} -map 0:v:0 -an -sn -dn -vf \"{j.Dedup.BeforeScale}{j.Filter}\" -fps_mode passthrough -f rawvideo pipe:1", pToken);
        var recipe = GetHwRecipe(j.Encoder);
        if (recipe?.NoPreset == true) args = StripPreset(args);
        await using var encoder = new MemoryVideoPipe(recipe?.Ffmpeg ?? j.Ffmpeg, args, pToken, encoder: true);
        if (plan.Timed)
        {
            await encoder.WriteAsync(TimedVideoWire.BuildPreamble(w, h, rate));
            await encoder.WriteAsync(TimedVideoWire.BuildSyncPoint(0));
        }

        int srcBytes = checked(j.W * j.H * 3);
        int outBytes = checked(w * h * 3);
        // 复用有界缓冲池：控制内存峰值同时让解码/推理/编码三段真正并行重叠
        var srcPool = new ConcurrentBag<byte[]>();
        var outPool = new ConcurrentBag<byte[]>();
        byte[] RentSrc() => srcPool.TryTake(out var b) ? b : new byte[srcBytes];
        void ReturnSrc(byte[] b) { if (srcPool.Count < 8) srcPool.Add(b); }
        byte[] RentOut() => outPool.TryTake(out var b) ? b : new byte[outBytes];
        void ReturnOut(byte[] b) { if (outPool.Count < 6) outPool.Add(b); }

        var decodedCh = Channel.CreateBounded<DecodedFrameItem>(new BoundedChannelOptions(3)
        {
            SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        var encodeCh = Channel.CreateBounded<EncodedFrameItem>(new BoundedChannelOptions(3)
        {
            SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });

        int emitted = 0, sentinels = 0;
        var interpTime = new System.Diagnostics.Stopwatch();
        var upscaleTime = new System.Diagnostics.Stopwatch();
        long nextProgress = 0, nextRestCheck = Environment.TickCount64 + 30_000;

        // 1) 解码任务：按 Kept 索引顺序从 ffmpeg 管道读出帧并推入 decodedCh（全部缓冲分配纳入 try 以联动取消下游）
        var decodeTask = Task.Run(async () =>
        {
            try
            {
                byte[] discard = new byte[srcBytes];
                await plan.ConsumeDecodedFramesAsync(
                    () => decoder.ReadFrameAsync(discard),
                    async (k, hasCut) =>
                    {
                        byte[] frameBuf = RentSrc();
                        if (!await decoder.ReadFrameAsync(frameBuf).ConfigureAwait(false))
                        {
                            ReturnSrc(frameBuf);
                            return false;
                        }
                        await decodedCh.Writer.WriteAsync(new DecodedFrameItem(k, frameBuf, hasCut), pToken).ConfigureAwait(false);
                        return true;
                    },
                    j.Pause, pToken, a.Cuts).ConfigureAwait(false);
                await decoder.FinishAsync().ConfigureAwait(false);
                decodedCh.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                decodedCh.Writer.TryComplete(ex);
                pipeCts.Cancel();
                throw;
            }
        }, pToken);

        // 2) 编码任务：消费 encodeCh，按序写入 encoder 并立刻归还缓冲
        var encodeTask = Task.Run(async () =>
        {
            try
            {
                using var blur = j.Blur.Active
                    ? new BlurSession(w, h, MotionBlurRouting.MemoryBlurFps(plan), j.Blur, j.BlurGpu, pToken)
                    : null;
                async Task WriteFrameAsync(byte[] data, long ptsUs)
                {
                    if (plan.Timed)
                        await encoder.WriteAsync(TimedVideoWire.BuildFrameHeader(ptsUs, data.Length)).ConfigureAwait(false);
                    await encoder.WriteAsync(data).ConfigureAwait(false);
                }

                long? tailPts = null;
                await foreach (var item in encodeCh.Reader.ReadAllAsync(pToken).ConfigureAwait(false))
                {
                    try
                    {
                        if (blur == null) await WriteFrameAsync(item.Buffer, item.PtsUs).ConfigureAwait(false);
                        else if (item.IsSentinel) tailPts = item.PtsUs;
                        else
                        {
                            if (j.Pause != null) await j.Pause().WaitAsync(pToken).ConfigureAwait(false);
                            if (blur.Push(item.Buffer, item.PtsUs, pToken))
                                await WriteFrameAsync(blur.Processor.Output, blur.Processor.OutputPtsUs).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        if (outBytes == item.Buffer.Length && sr != null) ReturnOut(item.Buffer);
                        else if (sr == null && srcBytes == item.Buffer.Length) ReturnSrc(item.Buffer);
                    }
                }
                if (blur != null && blur.Flush(pToken))
                {
                    await WriteFrameAsync(blur.Processor.Output, blur.Processor.OutputPtsUs).ConfigureAwait(false);
                    // A VFR duration sentinel repeats the processed last frame. It is not a new exposure.
                    if (tailPts.HasValue) await WriteFrameAsync(blur.Processor.Output, tailPts.Value).ConfigureAwait(false);
                }
                await encoder.FinishAsync().ConfigureAwait(false);
            }
            catch
            {
                pipeCts.Cancel();
                throw;
            }
        }, pToken);

        // 3) 推理任务：支持 RIFE GPU 滚动微窗与进程内全内存双路径，统一对接超分与 encodeCh
        var inferTask = Task.Run(async () =>
        {
            IMemoryFrameInterpolator? fallbackRife = rifeInProc;
            bool ownsFallbackRife = false;
            MemoryRifeMicroWindow? microWindow = null;

            try
            {
                microWindow = !string.IsNullOrEmpty(rifeMicroExe)
                    ? new MemoryRifeMicroWindow(rifeMicroExe, rifeModelDir, j.Gpu)
                    : null;
                byte[] middleBuf = new byte[srcBytes];
                bool microActive = microWindow != null;

                async ValueTask EmitFrameAsync(byte[] rgbFrame, long ptsUs, bool lastOfAll, bool callerKeepsBuffer)
                {
                    pToken.ThrowIfCancellationRequested();
                    if (j.Pause != null) await j.Pause().WaitAsync(pToken).ConfigureAwait(false);
                    if (Environment.TickCount64 >= nextRestCheck)
                    {
                        await SafeRender.RestIfDueAsync(7 + (int)(88L * emitted / plan.Count), j.Progress, pToken).ConfigureAwait(false);
                        nextRestCheck = Environment.TickCount64 + 30_000;
                    }
                    byte[] outFrame;
                    if (sr != null)
                    {
                        outFrame = RentOut();
                        upscaleTime.Start();
                        sr.Upscale(rgbFrame, j.W, j.H, outFrame);
                        upscaleTime.Stop();
                    }
                    else
                    {
                        if (callerKeepsBuffer)
                        {
                            outFrame = RentSrc();
                            Buffer.BlockCopy(rgbFrame, 0, outFrame, 0, srcBytes);
                        }
                        else
                        {
                            outFrame = rgbFrame;
                        }
                    }
                    long? sentinelPts = null;
                    if (plan.Timed && lastOfAll)
                    {
                        long tail = plan.DurationUs - ptsUs;
                        long nominal = TimedVideoWire.GuessFrameDurationMicros(rate);
                        if (tail > nominal + 1000 && TimedVideoWire.PlanTailSentinelPts(ptsUs, tail, nominal) is long sp)
                            sentinelPts = sp;
                    }
                    byte[]? copy = null;
                    if (sentinelPts.HasValue)
                    {
                        // 先完成拷贝再入队 outFrame，避免 encodeTask 抢先归还并复用缓冲导致覆盖竞态
                        copy = sr != null ? RentOut() : RentSrc();
                        Buffer.BlockCopy(outFrame, 0, copy, 0, outFrame.Length);
                    }
                    await encodeCh.Writer.WriteAsync(new EncodedFrameItem(outFrame, ptsUs, false), pToken).ConfigureAwait(false);
                    emitted++;
                    if (sentinelPts.HasValue && copy != null)
                    {
                        await encodeCh.Writer.WriteAsync(new EncodedFrameItem(copy, sentinelPts.Value, true), pToken).ConfigureAwait(false);
                        sentinels++;
                    }
                    if (Environment.TickCount64 >= nextProgress || emitted == plan.Count)
                    {
                        j.Progress?.Report((7 + (int)(88L * emitted / plan.Count), $"内存处理{(j.Blur.Active ? " 运动模糊" : "")} 已处理 {emitted} 帧 / 共 {plan.Count} 帧"));
                        nextProgress = Environment.TickCount64 + 250;
                    }
                }

                async Task EnsureFallbackRifeAsync()
                {
                    if (fallbackRife != null) return;
                    fallbackRife = await OpenMemoryRifeAsync(j, options, pToken).ConfigureAwait(false);
                    ownsFallbackRife = true;
                }

                async Task RunPairInProcAsync(byte[] left, byte[] right, List<MemoryFramePlan.Slot> slots, bool lastPair, bool cut)
                {
                    for (int s = 0; s < slots.Count; s++)
                    {
                        var slot = slots[s];
                        byte[] src = left;
                        bool keep = true;
                        if (slot.Fraction > 0)
                        {
                            await EnsureFallbackRifeAsync().ConfigureAwait(false);
                            interpTime.Start();
                            fallbackRife!.Interpolate(left, right, j.W, j.H, slot.Fraction, middleBuf);
                            interpTime.Stop();
                            src = middleBuf;
                        }
                        bool isLast = lastPair && s + 1 == slots.Count;
                        await EmitFrameAsync(src, slot.PtsUs, isLast, keep).ConfigureAwait(false);
                    }
                }

                if (!microActive)
                {
                    // 全内存模式（无补帧 / 变帧率 / 进程内补帧）
                    if (!await decodedCh.Reader.WaitToReadAsync(pToken).ConfigureAwait(false) ||
                        !decodedCh.Reader.TryRead(out var cur))
                    {
                        encodeCh.Writer.TryComplete();
                        return;
                    }
                    var slotBuf = new List<MemoryFramePlan.Slot>(Math.Max(4, j.Multiplier + 2));
                    for (int k = 0; k < plan.Kept.Count; k++)
                    {
                        bool last = k + 1 == plan.Kept.Count;
                        DecodedFrameItem next = default;
                        bool hasNext = !last;
                        if (hasNext) next = await decodedCh.Reader.ReadAsync(pToken).ConfigureAwait(false);
                        slotBuf.Clear();
                        slotBuf.AddRange(plan.ForPair(k, emitted, hasNext && next.HasCutBefore));
                        if (!j.Interpolate)
                        {
                            // 无补帧直接消费缓冲（若无超分则零拷贝移交编码队列）
                            await EmitFrameAsync(cur.Buffer, slotBuf[0].PtsUs, last, callerKeepsBuffer: false).ConfigureAwait(false);
                            if (sr != null) ReturnSrc(cur.Buffer);
                        }
                        else
                        {
                            await RunPairInProcAsync(cur.Buffer, hasNext ? next.Buffer : cur.Buffer, slotBuf, last, hasNext && next.HasCutBefore).ConfigureAwait(false);
                            ReturnSrc(cur.Buffer);
                        }
                        cur = next;
                    }
                }
                else
                {
                    // RIFE 原生 GPU 滚动微窗模式：复用已按主存预算、超分输出帧池与临时盘剩余空间收敛后的源帧上限
                    int winMax = precomputedMicroWinMax >= 2
                        ? precomputedMicroWinMax
                        : MemoryVideoLimits.PlanMicroWindowSourceFrames(
                            j.Multiplier, j.W, j.H, budget, outputScale: j.Upscale ? Math.Max(1, j.Scale) : 1);
                    var winFrames = new byte[winMax][];
                    var winCutAfter = new bool[winMax];
                    var winSlots = new List<MemoryFramePlan.Slot>[winMax];
                    for (int i = 0; i < winMax; i++) winSlots[i] = new List<MemoryFramePlan.Slot>(j.Multiplier + 1);
                    int winCount = 0;
                    int plannedEmitted = 0;
                    int winBaseK = 0;

                    if (!await decodedCh.Reader.WaitToReadAsync(pToken).ConfigureAwait(false) ||
                        !decodedCh.Reader.TryRead(out var carry))
                    {
                        encodeCh.Writer.TryComplete();
                        return;
                    }
                    winFrames[0] = carry.Buffer;
                    winCount = 1;

                    async Task FlushWindowAsync(bool isFinalWindow)
                    {
                        if (winCount <= 0) return;
                        int pairCount = isFinalWindow ? winCount : winCount - 1;
                        if (winCount >= 2)
                        {
                            // 计算窗口内每对帧的 Slot，检查是否全部为均匀整数倍率且无切镜
                            bool allUniform = true;
                            for (int p = 0; p < winCount - 1; p++)
                            {
                                winSlots[p].Clear();
                                winSlots[p].AddRange(plan.ForPair(winBaseK + p, plannedEmitted, winCutAfter[p]));
                                plannedEmitted += winSlots[p].Count;
                                if (winCutAfter[p] || !IsUniformIntegerSlots(winSlots[p], j.Multiplier))
                                    allUniform = false;
                            }
                            if (allUniform)
                            {
                                bool windowSucceeded = false;
                                try
                                {
                                    interpTime.Start();
                                    // 逐对流式回调：pair==p 时先发内存中无损左帧（step=0），再从微窗发 step=1..M-1 插值帧
                                    int nextPairToEmitLeft = 0;
                                    await microWindow!.RunWindowAsync(winFrames, winCount, j.W, j.H, j.Multiplier,
                                        j.Pause, pToken, async (pair, step, interpBuf) =>
                                        {
                                            if (pair == nextPairToEmitLeft)
                                            {
                                                interpTime.Stop();
                                                await EmitFrameAsync(winFrames[pair], winSlots[pair][0].PtsUs, false, callerKeepsBuffer: true).ConfigureAwait(false);
                                                interpTime.Start();
                                                nextPairToEmitLeft++;
                                            }
                                            interpTime.Stop();
                                            await EmitFrameAsync(interpBuf, winSlots[pair][step].PtsUs, false, callerKeepsBuffer: true).ConfigureAwait(false);
                                            interpTime.Start();
                                        }).ConfigureAwait(false);
                                    interpTime.Stop();
                                    windowSucceeded = true;
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException && !pToken.IsCancellationRequested)
                                {
                                    if (interpTime.IsRunning) interpTime.Stop();
                                    AppLogger.Warn($"内存处理 · RIFE GPU 微窗失败，将改用常规处理重试：{ex.Message}");
                                    microActive = false;
                                    // 当前窗可能已发出部分帧，抛出让上层干净回退兼容性路径（避免输出错位）
                                    throw;
                                }
                                if (windowSucceeded)
                                {
                                    // 归还窗口内非锚点源帧（末帧留给下一窗做首帧）
                                    for (int i = 0; i < winCount - 1; i++) ReturnSrc(winFrames[i]);
                                }
                            }
                            else
                            {
                                // 含切镜或非均匀时间槽：本窗逐对走进程内补帧（避免跨切镜误插）
                                for (int p = 0; p < winCount - 1; p++)
                                {
                                    await RunPairInProcAsync(winFrames[p], winFrames[p + 1], winSlots[p], false, winCutAfter[p]).ConfigureAwait(false);
                                    ReturnSrc(winFrames[p]);
                                }
                            }
                        }

                        if (isFinalWindow)
                        {
                            var lastSlots = plan.ForPair(winBaseK + winCount - 1, plannedEmitted, false);
                            var list = lastSlots.ToList();
                            plannedEmitted += list.Count;
                            await RunPairInProcAsync(winFrames[winCount - 1], winFrames[winCount - 1], list, true, false).ConfigureAwait(false);
                            ReturnSrc(winFrames[winCount - 1]);
                            winCount = 0;
                        }
                        else
                        {
                            winFrames[0] = winFrames[winCount - 1];
                            winBaseK += winCount - 1;
                            winCount = 1;
                            Array.Clear(winCutAfter, 0, winCutAfter.Length);
                        }
                        _ = pairCount;
                    }

                    for (int k = 1; k < plan.Kept.Count; k++)
                    {
                        var item = await decodedCh.Reader.ReadAsync(pToken).ConfigureAwait(false);
                        if (item.HasCutBefore)
                        {
                            if (winCount >= 2)
                                await FlushWindowAsync(isFinalWindow: false).ConfigureAwait(false);
                            var cutSlots = plan.ForPair(winBaseK, plannedEmitted, cut: true).ToList();
                            plannedEmitted += cutSlots.Count;
                            await RunPairInProcAsync(winFrames[0], item.Buffer, cutSlots, lastPair: false, cut: true).ConfigureAwait(false);
                            ReturnSrc(winFrames[0]);
                            winFrames[0] = item.Buffer;
                            winBaseK += 1;
                            winCount = 1;
                            Array.Clear(winCutAfter, 0, winCutAfter.Length);
                        }
                        else
                        {
                            winCutAfter[winCount - 1] = false;
                            winFrames[winCount] = item.Buffer;
                            winCount++;
                            if (winCount == winMax)
                                await FlushWindowAsync(isFinalWindow: false).ConfigureAwait(false);
                        }
                    }
                    await FlushWindowAsync(isFinalWindow: true).ConfigureAwait(false);
                }
                encodeCh.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                encodeCh.Writer.TryComplete(ex);
                pipeCts.Cancel();
                throw;
            }
            finally
            {
                microWindow?.Dispose();
                if (ownsFallbackRife) fallbackRife?.Dispose();
            }
        }, pToken);

        var allTasks = Task.WhenAll(decodeTask, inferTask, encodeTask);
        try
        {
            await allTasks.ConfigureAwait(false);
        }
        catch
        {
            var errors = new List<Exception>();
            foreach (var t in new[] { encodeTask, inferTask, decodeTask })
            {
                if (t.IsFaulted && t.Exception != null) errors.AddRange(t.Exception.Flatten().InnerExceptions);
                else if (t.IsCanceled) errors.Add(new OperationCanceledException(ct));
            }
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            var root = MemoryVideoLimits.PickPipelineException(errors, outerCanceled: false);
            if (root != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(root).Throw();
            throw;
        }
        AppLogger.Info($"内存处理耗时 · 补帧 {interpTime.Elapsed.TotalSeconds:0.###}s，超分含缩回 {upscaleTime.Elapsed.TotalSeconds:0.###}s，输出 {emitted} 帧");
        if (emitted != plan.Count || encoder.EncodedFrames != emitted + sentinels)
            throw new InvalidDataException($"编码帧数不符，计划 {plan.Count}，管道 {emitted}，实际 {encoder.EncodedFrames}");
    }
}
