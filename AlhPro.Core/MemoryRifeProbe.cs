using System;

namespace AlhPro.Core;

/// <summary>RIFE 有时退出码为零且帧数正确，却在 Vulkan 提交失败后写出错位图像。
/// 每条输出流单独记住失败标记，处理跨块日志，避免长片尾部统计挤掉早期错误。</summary>
public sealed class RifeVulkanLog
{
    private static readonly string[] Failures =
        ["vkQueueSubmit failed", "vkWaitForFences failed", "VK_ERROR_DEVICE_LOST"];
    private string tail = "";
    private string? failure;

    public void Append(string chunk)
    {
        if (failure != null || chunk.Length == 0) return;
        string text = tail + chunk;
        foreach (string marker in Failures)
        {
            if (!text.Contains(marker, StringComparison.OrdinalIgnoreCase)) continue;
            failure = marker;
            return;
        }
        tail = text.Length > 32 ? text[^32..] : text;
    }

    public void ThrowIfFailed()
    {
        if (failure != null)
            throw new InvalidOperationException($"RIFE 补帧时显卡执行失败（{failure}），已丢弃本次输出以避免画面错位。");
    }
}

/// <summary>只对已知的测试图判黑，素材自带的黑场不会影响设备选择。</summary>
public static class MemoryRifeProbe
{
    public static void Paint(byte[] image, int width, int height, int shift)
    {
        if (width < 2 || height < 2 || image.Length != checked(width * height * 3))
            throw new ArgumentException("补帧测试图尺寸不符");
        for (int x = 0; x < width; x++)
        {
            byte v = (byte)(32 + 191 * Math.Clamp(x - shift, 0, width - 1) / (width - 1));
            image[3 * x] = image[3 * x + 1] = image[3 * x + 2] = v;
        }
        for (int y = 1; y < height; y++) Buffer.BlockCopy(image, 0, image, 3 * width * y, 3 * width);
    }

    public static bool IsSane(byte[] rgb, int width, int height)
    {
        if (width < 2 || height < 2 || rgb.Length != checked(width * height * 3)) return false;
        FrameInspect.SampleGrid(width, height, out int rows, out int cols);
        int[] sample = new int[rows * cols];
        int i = 0;
        long error = 0;
        FrameInspect.ForEachSample(width, height, (x, y) =>
        {
            int p = (y * width + x) * 3;
            int expected = 32 + 191 * Math.Max(0, x - 1) / (width - 1);
            int sum = rgb[p] + rgb[p + 1] + rgb[p + 2];
            sample[i++] = sum;
            error += Math.Abs(sum - expected * 3);
        });
        return i > 0 && !FrameInspect.IsDefectiveFrame(sample, i, width, height) && error < 36L * i * 3;
    }
}
