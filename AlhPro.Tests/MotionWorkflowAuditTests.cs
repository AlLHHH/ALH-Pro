using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

// 可选的 WinUI 集成测试沿用其他运动模糊测试的应用路径，不要求测试项目引用 Windows App SDK。
internal sealed class MotionAppFactAttribute : FactAttribute
{
    public MotionAppFactAttribute(bool needsFfmpeg = false)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")))
            Skip = "需设置 ALH_RIFE_TEST_APP 指向 x64 版 ALHPro.dll";
        else if (needsFfmpeg && !(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(dir => File.Exists(Path.Combine(dir, "ffmpeg.exe"))))
            Skip = "需在 PATH 中提供 ffmpeg.exe";
    }

    internal static Assembly App => Assembly.LoadFrom(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")!);
}

public sealed class MotionWorkflowAuditTests
{
    internal static string ReadRepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }

    private static string CodeOnly(string source) =>
        string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    // 只用源码验证 WinUI 的调用边界与顺序，路径选择和时间轴直接执行生产函数。
    private static void InOrder(string code, params string[] fragments)
    {
        int start = 0;
        foreach (string fragment in fragments)
        {
            int index = code.IndexOf(fragment, start, StringComparison.Ordinal);
            Assert.True(index >= 0, $"未在指定位置找到 {fragment}");
            start = index + fragment.Length;
        }
    }

    [Fact]
    public void Every_file_entry_including_memory_fallback_checks_its_own_budget_before_extraction()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "VideoService.cs"));
        InOrder(code, "VideoEncodeGuard.PlanNominalOutputFps(", "encoderFromPreflight = await PreflightEncodeOrThrowAsync(",
            "if (motionBlur.Active && (srcW < 2 || srcH < 2))", "var route = PlanMemoryRoute(",
            "if (route.Eligible)", "TryMemoryVideoAsync(job, ct)", "return committed;",
            "if (motionBlur.Active)", "PreflightMotionBlur(blurW, blurH, plannedNominalFps, motionBlur, blurGpu,",
            "isMemoryRoute: false, ct);", "EvalTempSpaceGate(true)", "Directory.CreateDirectory(framesIn);",
            "await ExtractFramesCoreAsync(");
        Assert.DoesNotContain("isMemoryRoute: true", code);
        string memory = CodeOnly(ReadRepoFile("ImgUpscalerUI", "MemoryVideo", "VideoService.Memory.cs"));
        InOrder(memory, "MotionBlurProcessor.EstimateBytes(j.OutW, j.OutH, j.Blur)", "if (frameBytes > budget)",
            "if (diskWinMax < 2)", "PreflightMotionBlur(j.OutW, j.OutH, j.NominalFps, j.Blur, j.BlurGpu, isMemoryRoute: true, ct);",
            "VerifyMemoryUpscaler(sr, j, ct);", "await AnalyzeMemoryAsync(j, ct);");
        Assert.Equal(1, memory.Split("PreflightMotionBlur(").Length - 1);
        Assert.Contains("and not BlurEngineException { AllowRouteFallback: false }", memory);
        Assert.Contains("blur.Push(item.Buffer, item.PtsUs, pToken)", memory);
        Assert.Contains("blur.Flush(pToken)", memory);
        Assert.DoesNotContain("blur.Processor.Push(", memory);
        Assert.DoesNotContain("blur.Processor.Flush(", memory);
    }

    private delegate void Preflight(int width, int height, double fps, MotionBlurSettings settings,
        int gpu, bool memory, CancellationToken ct);

    [MotionAppFact]
    public void Memory_eligible_job_over_file_cap_fails_file_preflight_before_opening_a_device()
    {
        // 8192² 在尺寸上限内，RIFE 所需缓冲超过文件路线的 4 GiB 硬上限，测试不分配这些缓冲。
        const int side = 8192;
        var blur = new MotionBlurSettings(1, 90, 80, 2);
        var route = MotionBlurRouting.PlanMemory(side, side, side, side, false, false, 1, false, false,
            blur, 0, false, false, "realesrgan");
        Assert.True(route.Eligible);
        var preflight = MotionAppFactAttribute.App.GetType("ALHPro.VideoService", true)!
            .GetMethod("PreflightMotionBlur", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<Preflight>();
        var ex = Assert.Throws<InvalidOperationException>(() => preflight(side, side, 25, blur, 0, false, default));
        Assert.Contains("运动模糊内存不足", ex.Message);
    }

    [Theory]
    // 1080p 1x 缩回（内部 2x/4x）→ 必须绕开内存路线
    [InlineData(1920, 1080, true, true, 2.0, null, null, false, false, true, false)]
    [InlineData(1920, 1080, true, true, 4.0, null, null, false, false, true, false)]
    // 1080p 1.5x 非整数超分 → ceil(1.5)=2，中间尺寸与目标尺寸不一致
    [InlineData(1920, 1080, true, false, 1.5, null, null, false, false, true, false)]
    // 自定义输出尺寸与中间尺寸不同 → 必须绕开内存路线
    [InlineData(1920, 1080, false, false, 1.0, 1280, 720, false, false, true, false)]
    // 1080p 无超分 + ALH Frame → 尺寸一致、无 GPU 争抢，允许内存路线
    [InlineData(1920, 1080, false, false, 1.0, null, null, false, false, false, false)]
    // 1080p 2x 整数超分 + ALH Frame → 中间尺寸等于目标尺寸，无 GPU 争抢
    [InlineData(1920, 1080, true, false, 2.0, null, null, false, false, false, false)]
    // 1080p 超分或补帧 + 高质量 RIFE → 同卡并发冲突，必须绕开内存路线
    [InlineData(1920, 1080, true, false, 2.0, null, null, false, true, false, true)]
    [InlineData(1920, 1080, false, false, 1.0, null, null, true, true, false, true)]
    // 1080p 仅开高质量 RIFE 运动模糊（无超分无补帧）→ 无同卡争抢
    [InlineData(1920, 1080, false, false, 1.0, null, null, false, true, false, false)]
    public void Memory_route_respects_dimensions_and_device_contention(
        int srcW, int srcH, bool upscaleRuns, bool upscaleShrink1x, double shrink1xScale,
        int? outW, int? outH, bool frameInterp, bool highQuality,
        bool expectedSizeMismatch, bool expectedGpuConflict)
    {
        var (plannedOutW, plannedOutH) = VideoEncodeGuard.PlanOutputSize(
            srcW, srcH, upscaleShrink1x ? 1.0 : shrink1xScale, upscaleRuns, outW, outH);
        var blur = new MotionBlurSettings(highQuality ? 1 : 0, 50, 80, 2);
        var plan = MotionBlurRouting.PlanMemory(srcW, srcH, plannedOutW, plannedOutH,
            upscaleRuns, upscaleShrink1x, shrink1xScale, false, frameInterp, blur, 0, false, false, "realesrgan");
        Assert.Equal(expectedSizeMismatch, plan.SizeMismatch);
        Assert.Equal(expectedGpuConflict, plan.GpuConflict);
        Assert.Equal(!expectedSizeMismatch && !expectedGpuConflict, plan.Eligible);
    }

    [Fact]
    public void Shader_odd_source_and_inactive_blur_choose_the_correct_route()
    {
        var fast = new MotionBlurSettings(0, 90, 80, 2);
        var anime = MotionBlurRouting.PlanMemory(1920, 1080, 1920, 1080, false, false, 1,
            true, false, fast, 0, false, false, "realesrgan");
        Assert.False(anime.Eligible);
        Assert.False(anime.SizeMismatch);
        var odd = MotionBlurRouting.PlanMemory(1921, 1081, 3842, 2162, true, false, 2,
            false, false, fast, 0, false, false, "realesrgan");
        Assert.True(odd.SizeMismatch);
        Assert.Equal((3840L, 2160L), (odd.Width, odd.Height));
        var disabled = MotionBlurRouting.PlanMemory(1921, 1081, 3842, 2162, true, false, 2,
            false, true, new(1, 0, 80, 2), 0, false, false, "realesrgan");
        Assert.True(disabled.Eligible);
        Assert.False(MotionBlurRouting.RunsUpscaler(false, 2, true));
        Assert.False(MotionBlurRouting.RunsUpscaler(true, 1, false));
        Assert.True(MotionBlurRouting.RunsUpscaler(true, 1, true));
    }

    [Theory]
    [InlineData(50, 200, 2, 0, 100)]
    [InlineData(50, 98, 2, 0, 50)]
    [InlineData(50, 98, 2, 0.04, 49)]
    [InlineData(50, 1, 0.05, 0, 50)]
    [InlineData(50, 200, 0, 0, 50)]
    public void Sequence_rate_is_corrected_only_for_valid_timing_or_a_short_tail(
        double nominal, int count, double duration, double tailGap, double expected)
        => Assert.Equal(expected, MotionBlurRouting.SequenceFps(nominal, count, duration, tailGap));

    [Fact]
    public void One_in_five_dedup_blurs_adjacent_beats_but_still_rejects_a_long_pause()
    {
        long[] pts = Enumerable.Range(0, 25).Select(i => i * 40_000L).ToArray();
        var plan = new MemoryFramePlan(pts, [0, 5, 10, 15, 20], 1_000_000, 25, false, 1, null, false);
        Assert.True(plan.Timed);
        Assert.Equal(25, plan.Rate);
        Assert.Equal(5, MotionBlurRouting.MemoryBlurFps(plan));
        var interpolated = new MemoryFramePlan(pts, plan.Kept, 1_000_000, 25, true, 2, 59.94, false);
        Assert.Equal(59.94, MotionBlurRouting.MemoryBlurFps(interpolated));

        int samples = 0;
        var settings = new MotionBlurSettings(1, 90, 80, 2);
        using var processor = new MotionBlurProcessor(32, 32, MotionBlurRouting.MemoryBlurFps(plan), settings,
            (left, right, phase, output) => { samples++; left.CopyTo(output, 0); });
        byte[] frame = new byte[32 * 32 * 3];
        Assert.False(processor.Push(frame, 0, default));
        Array.Fill(frame, (byte)20);
        Assert.True(processor.Push(frame, plan.ForPair(1, 1, false).Single().PtsUs, default));
        Assert.Equal(MotionBlurProcessor.SampleCount(settings), samples);
        Assert.Equal(0, processor.OutputPtsUs);
        Array.Fill(frame, (byte)40);
        Assert.True(processor.Push(frame, 1_100_000, default));
        Assert.Equal(MotionBlurProcessor.SampleCount(settings), samples);
        Assert.Equal(200_000, processor.OutputPtsUs);
        Assert.Contains("new BlurSession(w, h, MotionBlurRouting.MemoryBlurFps(plan)",
            CodeOnly(ReadRepoFile("ImgUpscalerUI", "MemoryVideo", "VideoService.Memory.cs")));
    }

    [Fact]
    public void File_route_uses_dynamic_progress_baseFps_alignment_anime4k_log_and_odd_output_even_scale()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "VideoService.cs"));

        // 1) 动态进度区间
        Assert.Contains("bool blurOnly = !upscaleRuns && !frameInterp;", code);
        Assert.Contains("int blurPctFrom = blurOnly ? 8 : 85;", code);
        Assert.Contains("int blurPctTo = blurOnly ? 94 : 95;", code);
        Assert.Contains("pctFrom: blurPctFrom, pctTo: blurPctTo", code);

        // 2) 重映射前的均匀序列必须与编码输入同速，VFR 保留逐帧时长。
        InOrder(code, "postParts.Add($\"fps=", "addedFpsRemap = true;", "double frBase = MotionBlurRouting.SequenceFps(",
            "double blurFps = timedOutput ? outFps : frBase;", "await ApplyMotionBlurAsync(framesFinal, blurFps, timedOutput ? finalDurs : null,",
            "FfprobeFps.RateArgument(frBase)");

        // 3) 着色器属于合帧阶段，进度必须标在实际执行滤镜的命令上。
        InOrder(code, "preParts.Add(AlhPro.Core.Anime4k.FilterArgument());", "chainParts.AddRange(preParts);",
            "string encodeStage = anime4k1x ?", "RunAsync(encFfmpeg, encCmdArgs, progress, ct, encodeStage, encTotal, frameRange: (96, 99))");
        Assert.DoesNotContain("ExtractStageLabel(", code);
        Assert.Equal(ProgressBands.Of(ProgressBands.Stage.Encode), ProgressBands.OfStageName("编码 · 1x 修复(Anime4K)"));

        // 4) 奇数自定义输出尺寸在 format=yuv420p 前补偶数对齐
        int oddAlign = code.IndexOf("preParts.Add(alignmentFilter);", StringComparison.Ordinal);
        int yuv420p = code.IndexOf("if (preParts.Count > 0) chainParts.Add(\"format=yuv420p\");", StringComparison.Ordinal);
        Assert.True(oddAlign > 0 && yuv420p > oddAlign);
        InOrder(code, "MotionBlurRouting.PlanEncoding(blurW, blurH, motionBlur)",
            "RecoverHwEncoderByPreflightResultAsync(ffmpeg, gpuId, plannedOutW, plannedOutH,",
            "PickVideoEncoder(gpuId, codecPref, plannedOutW, plannedOutH)", "plannedOutW, plannedOutH, plannedNominalFps, ct);",
            "PlanMemoryRoute(srcW, srcH, blurW, blurH,", "PreflightMotionBlur(blurW, blurH,");
        InOrder(code, "if (alignmentFilter == null && _hwJpegDecode == HwJpegDecode.Usable", "muxInput = \"-c:v mjpeg_cuvid \" + muxInput;");
    }

    [Theory]
    [InlineData(1, 60, -15, 120d, 45d)]
    [InlineData(1, 55, -5, 24d, 50d)]
    [InlineData(1, 12, -20, null, 1d)]
    [InlineData(2, 30, -5, 70d, 70d)]
    [InlineData(0, 30, -5, 70d, null)]
    [InlineData(1, 0, -5, null, null)]
    public void Batch_input_rate_uses_only_the_selected_override(
        int mode, double probe, double offset, double? custom, double? expected)
        => Assert.Equal(expected, MotionBlurRouting.ListInputFps(mode, probe, offset, custom));

    [Fact]
    public void Explicit_cpu_blocks_only_active_rife_before_preview_cleanup_or_any_probe()
    {
        Assert.True(MotionBlurRouting.RequiresGpu(new(1, 90, 80, 2), -1));
        Assert.False(MotionBlurRouting.RequiresGpu(new(1, 90, 80, 2), 0));
        Assert.False(MotionBlurRouting.RequiresGpu(new(0, 90, 80, 2), -1));
        Assert.False(MotionBlurRouting.RequiresGpu(new(1, 0, 80, 2), -1));

        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        InOrder(code, "this.Loaded +=", "UpdateBlurHint(", "if (_dupRefreshRun) return;");
        InOrder(code, "private double EstimateBlurOutputFps(", "MotionBlurRouting.ListInputFps(mode, probe, FpsOffsetSlider.Value",
            "EstimateBlurOutputFps(interp) >= 100");
        InOrder(code, "private async Task StartEffectPreviewAsync(", "MotionBlurRouting.RequiresGpu(SelectedBlur, AppSettings.GpuIndex)",
            "PreviewDeckStatus(CpuBlurMessage);", "return;", "CleanupEffectResult();");
        InOrder(code, "private async Task RunBatchCoreAsync(", "if (MotionBlurRouting.RequiresGpu(snap.Blur, snap.RequestedGpu))",
            "if (pv != null) throw new InvalidOperationException(CpuBlurMessage);", "VideoStatus.Text = CpuBlurMessage;",
            "await ShowPauseHintAsync(CpuBlurMessage);", "return;", "if (snap.WantGpuEnum", "AskBackupEngineAsync(",
            "requestedBlurGpu: snap.RequestedGpu,");
    }

    [MotionAppFact]
    public async Task ProcessVideo_rejects_cpu_only_rife_before_reading_any_input_or_enumerating_adapters()
    {
        var process = MotionAppFactAttribute.App.GetType("ALHPro.VideoService", true)!.GetMethod("ProcessVideoAsync")!;
        object?[] args = process.GetParameters().Select(p => p.Name switch
        {
            "gpuId" => -1,
            "motionBlur" => new MotionBlurSettings(1, 90, 80, 2),
            _ => p.HasDefaultValue ? p.DefaultValue : null
        }).ToArray();
        var result = (Task<string>)process.Invoke(null, args)!;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => result);
        Assert.Contains("仅 CPU", error.Message);
        Assert.Contains("RIFE", error.Message);
    }
}
