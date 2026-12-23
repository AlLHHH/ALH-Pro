using System;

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
}
