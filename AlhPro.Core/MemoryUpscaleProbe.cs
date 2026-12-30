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

    /// <summary>
    /// 按归一化坐标计算期望的 RGB 像素：三段平滑过渡的 R/G/B 独立高饱和色带叠加纵向亮度渐变。
    /// 纵向渐变保证充足亮度方差（避免误触纯平检测）且各横向条带均明亮（避免误触黑带检测）；
    /// 独立 R/G/B 主导区让任意通道置换（R↔G、R↔B、G↔B 及轮换）均产生巨幅反向偏差。
    /// </summary>
    private static void SampleExpected(int x, int y, int width, int height, out int er, out int eg, out int eb)
    {
        double u = (double)x / (width - 1);
        double v = (double)y / (height - 1);
        int hi = (int)Math.Round(150.0 + 95.0 * v);
        int lo1 = (int)Math.Round(24.0 + 66.0 * v);
        int lo2 = (int)Math.Round(30.0 + 66.0 * v);

        if (u <= 0.28)
        {
            er = hi; eg = lo1; eb = lo2;
        }
        else if (u < 0.36)
        {
            double t = (u - 0.28) / 0.08;
            er = (int)Math.Round(hi + (lo1 - hi) * t);
            eg = (int)Math.Round(lo1 + (hi - lo1) * t);
            eb = lo2;
        }
        else if (u <= 0.64)
        {
            er = lo1; eg = hi; eb = lo2;
        }
        else if (u < 0.72)
        {
            double t = (u - 0.64) / 0.08;
            er = (int)Math.Round(lo1 + (lo2 - lo1) * t);
            eg = (int)Math.Round(hi + (lo1 - hi) * t);
            eb = (int)Math.Round(lo2 + (hi - lo2) * t);
        }
        else
        {
            er = lo2; eg = lo1; eb = hi;
        }
    }

    /// <summary>生成带平滑渐变与三段独立高饱和 R/G/B 色带的 RGB24 测试帧，用于校验内存超分输出是否完整且通道正确。</summary>
    public static void Paint(byte[] image, int width, int height)
    {
        if (width < 8 || height < 8 || image.Length != checked(width * height * 3))
            throw new ArgumentException("超分测试图尺寸不符");
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 3;
            for (int x = 0; x < width; x++)
            {
                SampleExpected(x, y, width, height, out int er, out int eg, out int eb);
                int p = row + x * 3;
                image[p] = (byte)er;
                image[p + 1] = (byte)eg;
                image[p + 2] = (byte)eb;
            }
        }
    }

    /// <summary>
    /// 校验超分后的 RGB24 画面是否健全：拦截全黑、条带黑、纯平色块、严重偏色、通道交换或空间错位。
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
        long[] regR = new long[3], regG = new long[3], regB = new long[3];
        int[] regCount = new int[3];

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

            SampleExpected(x, y, width, height, out int er, out int eg, out int eb);
            expR += er;
            expG += eg;
            expB += eb;
            totalErr += Math.Abs(r - er) + Math.Abs(g - eg) + Math.Abs(b - eb);

            double u = (double)x / (width - 1);
            int region = u <= 0.28 ? 0 : (u >= 0.36 && u <= 0.64) ? 1 : u >= 0.72 ? 2 : -1;
            if (region >= 0)
            {
                regR[region] += r;
                regG[region] += g;
                regB[region] += b;
                regCount[region]++;
            }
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

        // 逐分区校验独立 R/G/B 主导优势（正常值约 +135，留宽容差 40 以兼容轻度风格化/降饱和，任意两通道交换必为负值）
        const double minDominance = 40.0;
        for (int reg = 0; reg < 3; reg++)
        {
            if (regCount[reg] <= 0) continue;
            double mr = (double)regR[reg] / regCount[reg];
            double mg = (double)regG[reg] / regCount[reg];
            double mb = (double)regB[reg] / regCount[reg];
            double dom = reg switch
            {
                0 => mr - Math.Max(mg, mb),
                1 => mg - Math.Max(mr, mb),
                _ => mb - Math.Max(mr, mg),
            };
            if (dom < minDominance)
            {
                string label = reg switch { 0 => "红", 1 => "绿", _ => "蓝" };
                reason = $"输出{label}色分区通道错乱或交换（优势={dom:0.#}，R={mr:0.#}, G={mg:0.#}, B={mb:0.#}）";
                return false;
            }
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
