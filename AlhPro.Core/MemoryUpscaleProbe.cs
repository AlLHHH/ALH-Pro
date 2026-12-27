using System;

namespace AlhPro.Core;

/// <summary>
/// 内存视频超分的事前画面健全性自检（纯逻辑，对标 <see cref="MemoryRifeProbe"/>）。
/// 只对程序合成的彩色渐变测试图判黑/判纯平/判严重失真，与用户素材完全无关，不会被黑色转场或暗场误伤。
/// </summary>
public static class MemoryUpscaleProbe
{
    public const int ProbeWidth = 160;
    public const int ProbeHeight = 96;

    /// <summary>生成带平滑渐变与温和三通道差异的 RGB24 测试帧，用于校验内存超分输出是否完整正常。</summary>
    public static void Paint(byte[] image, int width, int height)
    {
        if (width < 8 || height < 8 || image.Length != checked(width * height * 3))
            throw new ArgumentException("超分测试图尺寸不符");
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 3;
            int dy = 36 * y / (height - 1);
            for (int x = 0; x < width; x++)
            {
                int dx = 140 * x / (width - 1);
                byte r = (byte)(44 + dx + (dy / 2));
                byte g = (byte)(52 + (dx * 3 / 4) + dy);
                byte b = (byte)(64 + (dx / 2) + dy);
                int p = row + x * 3;
                image[p] = r;
                image[p + 1] = g;
                image[p + 2] = b;
            }
        }
    }

    /// <summary>
    /// 校验超分后的 RGB24 画面是否健全：拦截全黑、条带黑、纯平色块、严重偏色或空间错位。
    /// 容差留出充足余量，避免误杀锐化、降噪或风格化超分模型。
    /// </summary>
    public static bool IsSane(byte[] rgb, int width, int height, out string reason)
    {
        reason = "";
        if (width < 8 || height < 8 || rgb == null || rgb.Length != checked(width * height * 3))
        {
            reason = "输出尺寸或缓冲区长度异常";
            return false;
        }

        FrameInspect.SampleGrid(width, height, out int rows, out int cols);
        if (rows <= 0 || cols <= 0)
        {
            reason = "输出分辨率过小";
            return false;
        }

        int[] sumSamples = new int[rows * cols];
        int i = 0;
        long totalErr = 0;
        long sumLuma = 0;
        long sumLumaSq = 0;
        long sumR = 0, sumG = 0, sumB = 0;
        long expR = 0, expG = 0, expB = 0;

        FrameInspect.ForEachSample(width, height, (x, y) =>
        {
            int p = (y * width + x) * 3;
            int r = rgb[p];
            int g = rgb[p + 1];
            int b = rgb[p + 2];
            int sum = r + g + b;
            sumSamples[i++] = sum;

            int luma = sum / 3;
            sumLuma += luma;
            sumLumaSq += (long)luma * luma;
            sumR += r;
            sumG += g;
            sumB += b;

            int dx = 140 * x / (width - 1);
            int dy = 36 * y / (height - 1);
            int er = 44 + dx + (dy / 2);
            int eg = 52 + (dx * 3 / 4) + dy;
            int eb = 64 + (dx / 2) + dy;
            expR += er;
            expG += eg;
            expB += eb;
            totalErr += Math.Abs(r - er) + Math.Abs(g - eg) + Math.Abs(b - eb);
        });

        if (i <= 0)
        {
            reason = "未采到有效像素";
            return false;
        }

        if (FrameInspect.IsDefectiveFrame(sumSamples, i, width, height))
        {
            reason = "输出全黑或存在大面积黑带";
            return false;
        }

        double meanLuma = (double)sumLuma / i;
        double variance = (double)sumLumaSq / i - meanLuma * meanLuma;
        if (variance < 120.0)
        {
            reason = $"输出结构消失（方差 {variance:0.#} 过低，疑似纯平坏帧）";
            return false;
        }

        double mae = (double)totalErr / (i * 3.0);
        if (mae > 48.0)
        {
            reason = $"输出与预期渐变偏差过大（MAE={mae:0.#}）";
            return false;
        }

        double dr = Math.Abs((double)sumR / i - (double)expR / i);
        double dg = Math.Abs((double)sumG / i - (double)expG / i);
        double db = Math.Abs((double)sumB / i - (double)expB / i);
        if (Math.Max(dr, Math.Max(dg, db)) > 42.0)
        {
            reason = $"输出通道严重偏色（ΔR={dr:0.#}, ΔG={dg:0.#}, ΔB={db:0.#}）";
            return false;
        }

        return true;
    }
}
