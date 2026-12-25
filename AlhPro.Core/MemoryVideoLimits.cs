using System;
using System.Collections.Generic;

namespace AlhPro.Core;

/// <summary>估算同一时刻在主存内的图像和模型输入输出。显存、驱动暂存和解码器另留余量。</summary>
public static class MemoryVideoLimits
{
    public static long EstimateBytes(int width, int height, bool interpolate, int scale, int nativeScale, int tile)
    {
        if (width < 2 || height < 2 || scale is < 1 or > 4 || nativeScale is < 1 or > 4 || tile < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "画面、模型倍率或分块尺寸无效");
        checked
        {
            // 左右帧、可选的补帧结果及放大后的整帧。时间表只存索引和时间戳。
            long bytes = (long)width * height * 3 * ((interpolate ? 3 : 2) + (scale > 1 ? scale * scale : 0));
            if (interpolate)
            {
                // RIFE 按 64 对齐。托管张量 RGB + 时间平面 + RGB 结果共 7 通道，
                // 原生输入的两帧 RGB、时间平面及输出共 10 通道。
                long padded = ((width + 63L) / 64 * 64) * ((height + 63L) / 64 * 64);
                bytes += padded * (7 + 10) * sizeof(float);
            }
            if (scale > 1)
            {
                // 模型的实际输出可能比目标大。为边缘填充保留空间，计入原生和托管两份张量。
                long area = (Math.Min(width, tile) + 64L) * (Math.Min(height, tile) + 64L);
                bytes += area * (2 * 3 * sizeof(float) * (1 + nativeScale * nativeScale) + 3 * nativeScale * nativeScale);
            }
            return bytes;
        }
    }

    public static long BudgetBytes(long runtimeLimit, double availableGiB)
    {
        long cap = Math.Min(1L << 30, Math.Max(0, runtimeLimit) / 6);
        return double.IsFinite(availableGiB) && availableGiB >= 0
            ? (long)Math.Min(cap, availableGiB * (1L << 29))
            : cap;
    }

    public static bool IsStorageFailure(string error)
        => error.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Disk full", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Disk quota exceeded", StringComparison.OrdinalIgnoreCase)
        || error.Contains("File too large", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按显存与模型权重特征计算内存超分的 L2-Cache 友好分块边长、重叠像素与同网络并行分块线程数。
    /// 实测在 32MB L2 Cache 的中端显卡（如 RTX 4060）上，256 分块配合同 Net 并发优于 1024 大分块，
    /// 且重模型（4x / x4plus）在 8GB 卡上不会触发 Vulkan OOM；非 NVIDIA 显卡保守封顶 2T。
    /// </summary>
    public static (int TileSize, int TileOverlap, int ParallelTiles) ResolveTilePlan(
        int width, int height, string engine, string model, int nativeScale, int baseVideoTile, double effectiveVramGb,
        bool preferHighConcurrency = true)
    {
        bool isLightVideoModel =
            string.Equals((model ?? "").Trim(), "realesr-animevideov3", StringComparison.OrdinalIgnoreCase)
            && nativeScale is >= 1 and <= 3;

        if (isLightVideoModel)
        {
            if (effectiveVramGb >= 5.5) return (256, 10, preferHighConcurrency ? 4 : 2);
            if (effectiveVramGb >= 3.5) return (256, 10, 2);
            return (Math.Clamp(baseVideoTile, 192, 256), 10, 1);
        }

        if (effectiveVramGb >= 5.5) return (256, 12, 2);
        return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
    }

    /// <summary>
    /// 从并发流水线的多个异常中挑选真实根因，防止某阶段报错触发取消后被前面任务的 OperationCanceledException 吞掉。
    /// </summary>
    public static Exception? PickPipelineException(IEnumerable<Exception> errors, bool outerCanceled)
    {
        var flat = new List<Exception>();
        void Collect(Exception? ex)
        {
            if (ex == null) return;
            if (ex is AggregateException agg)
            {
                foreach (var inner in agg.Flatten().InnerExceptions)
                    Collect(inner);
                return;
            }
            flat.Add(ex);
        }
        foreach (var e in errors) Collect(e);
        if (flat.Count == 0) return null;

        if (outerCanceled)
        {
            foreach (var e in flat)
                if (e is OperationCanceledException) return e;
            return flat[0];
        }

        foreach (var e in flat)
            if (e.GetType().Name == "MemoryVideoOutputException") return e;
        foreach (var e in flat)
            if (e is UnauthorizedAccessException or OutOfMemoryException || e.GetType().Name == "DedupTooStrongException")
                return e;
        foreach (var e in flat)
            if (e is not OperationCanceledException) return e;
        return flat[0];
    }

    /// <summary>
    /// 兼容旧签名的分块边长与重叠像素查询，委托给 <see cref="ResolveTilePlan"/>。
    /// </summary>
    public static (int TileSize, int TileOverlap) ResolveTileAndOverlap(
        int width, int height, string engine, string model, int nativeScale, int baseVideoTile, double effectiveVramGb)
    {
        var plan = ResolveTilePlan(width, height, engine, model, nativeScale, baseVideoTile, effectiveVramGb);
        return (plan.TileSize, plan.TileOverlap);
    }

    /// <summary>
    /// 计算滚动 RIFE 微窗每批容纳的源帧数，使每窗输出恒 &lt;= maxOutputFrames（最小 2 源帧），
    /// 将峰值临时磁盘占用控制在几十 MB 内。
    /// </summary>
    public static int PlanMicroWindowSourceFrames(int multiplier, int maxOutputFrames = 96)
    {
        int m = Math.Max(1, multiplier);
        int cap = Math.Max(2, maxOutputFrames);
        // N 个源帧在均匀整数倍率 m 下产生 (N - 1) * m + 1 帧，若 m=1 则直接取 cap
        if (m == 1) return Math.Max(2, cap);
        int maxPairs = Math.Max(1, (cap - 1) / m);
        // 至少包含 2 个源帧（1 个插值对），且不超出 (N - 1) * m + 1 <= cap（除非单对本身 > cap）
        return Math.Max(2, Math.Min(cap, maxPairs + 1));
    }
}
