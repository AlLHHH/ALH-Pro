namespace AlhPro.Core;

/// <summary>视频预估与实际渲染共用的路线和时间轴判据。设备枚举、探测和资源预算由调用方负责。</summary>
public static class MotionBlurRouting
{
    // 仅在用户组合补帧和模糊时联动已有的转场复选框。手动选择优先，处理端仍只读复选框。
    public static bool SceneForBlur(bool followBlur, bool scene, bool interpolate, MotionBlurSettings blur)
        => followBlur ? interpolate && blur.Active : scene;

    public static bool RequiresGpu(MotionBlurSettings blur, int requestedGpu)
        => blur.Active && blur.HighQuality && requestedGpu < 0;

    public static bool RunsUpscaler(bool upscale, double scale, bool shrink1x)
        => upscale && (shrink1x || scale > 1.001);

    // 模糊对原尺寸 RGB 工作。最终 yuv420p 编码在滤镜链中向下取偶，预检必须使用相同尺寸。
    public static (int Width, int Height, string? AlignmentFilter) PlanEncoding(int width, int height, MotionBlurSettings blur)
    {
        if (!blur.Active) return (width, height, null);
        if (width < 2 || height < 2) throw new ArgumentException("运动模糊输出至少需要 2×2 像素。");
        if (((width | height) & 1) == 0) return (width, height, null);
        int w = width & ~1, h = height & ~1;
        // 解码器可能给 JPG 补边，不能再用 iw/ih 推断自定义目标。scale 会修改像素宽高比。
        return (w, h, $"scale={w}:{h},setsar=1");
    }

    public readonly record struct MemoryPlan(
        int Factor, long Width, long Height, bool SizeMismatch, bool GpuConflict, bool Eligible);

    public static MemoryPlan PlanMemory(int srcW, int srcH, int outW, int outH,
        bool upscaleRuns, bool shrink1x, double engineScale, bool anime4k1x, bool interpolate,
        MotionBlurSettings blur, int gpuId, bool fastMode, bool backupUpscaleApproved, string engine)
    {
        // 内存路线在编码器的最终缩放前处理 RGB 帧，必须保证模糊发生在目标尺寸上。
        int factor = upscaleRuns ? (int)Math.Ceiling(engineScale) : 1;
        long width = (long)(srcW & ~1) * factor;
        long height = (long)(srcH & ~1) * factor;
        bool mismatch = blur.Active && (shrink1x || width != outW || height != outH);
        bool conflict = blur.Active && blur.HighQuality && (upscaleRuns || interpolate);
        bool eligible = !anime4k1x && !mismatch && !conflict
            && (!(upscaleRuns || interpolate) || (gpuId >= 0 && !fastMode))
            && (!interpolate || !InterpSizePolicy.JudgeInputSize(srcW, srcH).RefuseNcnn)
            && (!upscaleRuns || (!backupUpscaleApproved && engineScale is > 1 and <= 4
                && engine is "realesrgan" or "realcugan"));
        return new(factor, width, height, mismatch, conflict, eligible);
    }

    /// <summary>多视频模式的有效输入帧率。偏移后的最低帧率和实际重采样一致。</summary>
    public static double? ListInputFps(int mode, double probe, double offset, double? custom)
        => mode switch
        {
            1 when probe > 0 && double.IsFinite(probe) => Math.Max(1, probe + offset),
            2 when custom is > 0 && double.IsFinite(custom.Value) => custom,
            _ => null
        };

    // 仅去重时 plan.Rate 仍是源帧率。与文件路线的逐帧时长表一致，快门按保留帧的平均间隔定标。
    public static double MemoryBlurFps(MemoryFramePlan plan)
        => plan.Timed && !plan.Interpolate ? plan.Count * 1_000_000d / plan.DurationUs : plan.Rate;

    /// <summary>回退后只以实际提交的路线为准。混合批次或缺失计时无法可靠归到单个键。</summary>
    public static string? RecordedHistoryKey(string config, VideoBatchTiming timings, int expected)
        => timings.CanRecord(expected) ? VideoBatchTiming.HistoryKey(config, timings.StreamCount > 0) : null;

    /// <summary>均匀序列在 fps 滤镜之前的播放帧率，运动模糊和 image2 输入必须共用。</summary>
    public static double SequenceFps(double nominal, int frameCount, double duration, double tailGap)
    {
        if (frameCount <= 1 || !(duration > 0.01) || !double.IsFinite(duration)) return nominal;
        // image2 的 N 帧占 N/R 秒。尾部存在未补齐的空隙时，即使偏差不足 3% 也须修正。
        double actual = frameCount / duration;
        return tailGap > 0 || Math.Abs(actual - nominal) / Math.Max(0.01, nominal) > 0.03
            ? actual : nominal;
    }
}
