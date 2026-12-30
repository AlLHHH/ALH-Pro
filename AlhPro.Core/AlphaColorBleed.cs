using System;
using System.Collections.Generic;
using System.Threading;

namespace AlhPro.Core;

/// <summary>
/// 透明图片直通 RGB 边缘颜色扩展（纯算法，零 GDI+/UI 依赖，可单测）。
/// 替代旧实现「铺白底再画半透明源图」，防止：
/// 1) 半透明黑像素在推理前被混成灰色（恢复 Alpha 后在深色底上出现浅色白边）；
/// 2) 透明区域在卷积推理时吸入黑/白脏边。
/// 规则：
/// · 所有 <c>A &gt; 0</c> 像素严格保留原始直通 <c>(R, G, B)</c>，绝不铺白或预乘；
/// · 所有 <c>A == 0</c> 像素按分层 8 邻域 BFS 向外扩散已知颜色均值（零递归），覆盖卷积感受野。
/// </summary>
public static class AlphaColorBleed
{
    /// <summary>默认扩散轮数（覆盖常见超分卷积感受野 16~32 像素）。</summary>
    public const int DefaultIterations = 24;

    private static readonly int[] NeighborDx = { -1, 0, 1, -1, 1, -1, 0, 1 };
    private static readonly int[] NeighborDy = { -1, -1, -1, 0, 0, 1, 1, 1 };

    /// <summary>
    /// 从 32bpp Argb 内存字节（小端排列 B,G,R,A）生成紧致 24bpp BGR 字节数组（每像素 B,G,R，供 <c>Format24bppRgb</c> 直接写入）。
    /// </summary>
    /// <param name="bgra">源 BGRA 字节数组。</param>
    /// <param name="width">图像宽度（像素）。</param>
    /// <param name="height">图像高度（像素）。</param>
    /// <param name="stride">源行步长（字节，须 &gt;= width * 4）。</param>
    /// <param name="maxIterations">透明边缘向外扩散最大轮数（默认 24；0 表示仅剥离 Alpha 不扩色）。</param>
    /// <param name="ct">取消令牌。</param>
    public static byte[] BleedTransparentEdgesToBgr24(
        byte[] bgra,
        int width,
        int height,
        int stride,
        int maxIterations = DefaultIterations,
        CancellationToken ct = default)
    {
        if (bgra == null) throw new ArgumentNullException(nameof(bgra));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        long minStride = (long)width * 4;
        if (stride < minStride) throw new ArgumentOutOfRangeException(nameof(stride));
        long requiredBytes = (long)(height - 1) * stride + minStride;
        if (bgra.Length < requiredBytes)
            throw new ArgumentException($"源缓冲区长度不足: 需要至少 {requiredBytes} 字节，实际 {bgra.Length} 字节。", nameof(bgra));

        int totalPixels = checked(width * height);
        int bgrLength = checked(totalPixels * 3);
        var bgr = new byte[bgrLength];
        int iterations = Math.Max(0, maxIterations);

        // 先提取直通 RGB，并按需记录状态（0=透明未知, 1=已知, 2=已入待扩队）
        bool hasKnown = false;
        bool hasUnknown = false;
        byte[]? state = iterations > 0 ? new byte[totalPixels] : null;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int srcRow = y * stride;
            int dstRow = y * width * 3;
            int pixRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + x * 3;
                byte a = bgra[si + 3];
                if (a > 0)
                {
                    // 严格保留原始直通 (B, G, R)，绝不铺白底或预乘
                    bgr[di] = bgra[si];
                    bgr[di + 1] = bgra[si + 1];
                    bgr[di + 2] = bgra[si + 2];
                    hasKnown = true;
                    if (state != null) state[pixRow + x] = 1;
                }
                else
                {
                    hasUnknown = true;
                }
            }
        }

        // 无扩色轮数、全不透明或全透明（无已知色可扩散）时直接返回
        if (state == null || !hasKnown || !hasUnknown)
            return bgr;

        // 初始化第 1 层边界：所有与已知像素 8 邻域相邻的透明像素
        var frontier = new List<int>();
        var nextFrontier = new List<int>();
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int pixRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = pixRow + x;
                if (state[idx] != 1) continue;
                EnqueueUnknownNeighbors(x, y, width, height, state, frontier);
            }
        }

        // 按层同步扩散：本层所有像素仅读取上一层已完成像素（state == 1），算完后再统一提交
        var roundBgr = new List<byte>();
        for (int iter = 0; iter < iterations && frontier.Count > 0; iter++)
        {
            ct.ThrowIfCancellationRequested();
            int count = frontier.Count;
            roundBgr.Clear();
            if (roundBgr.Capacity < count * 3)
                roundBgr.Capacity = count * 3;

            for (int i = 0; i < count; i++)
            {
                if ((i & 16383) == 0) ct.ThrowIfCancellationRequested();
                int idx = frontier[i];
                int y = idx / width;
                int x = idx - y * width;

                int sumB = 0, sumG = 0, sumR = 0, n = 0;
                for (int k = 0; k < 8; k++)
                {
                    int nx = x + NeighborDx[k];
                    int ny = y + NeighborDy[k];
                    if ((uint)nx >= (uint)width || (uint)ny >= (uint)height) continue;
                    int nIdx = ny * width + nx;
                    if (state[nIdx] != 1) continue;
                    int nDi = nIdx * 3;
                    sumB += bgr[nDi];
                    sumG += bgr[nDi + 1];
                    sumR += bgr[nDi + 2];
                    n++;
                }

                if (n > 0)
                {
                    roundBgr.Add((byte)((sumB + (n / 2)) / n));
                    roundBgr.Add((byte)((sumG + (n / 2)) / n));
                    roundBgr.Add((byte)((sumR + (n / 2)) / n));
                }
                else
                {
                    roundBgr.Add(0);
                    roundBgr.Add(0);
                    roundBgr.Add(0);
                }
            }

            // 统一提交本层颜色并标记为已知（state = 1），避免同轮扩散偏斜
            for (int i = 0; i < count; i++)
            {
                int idx = frontier[i];
                int di = idx * 3;
                int ri = i * 3;
                bgr[di] = roundBgr[ri];
                bgr[di + 1] = roundBgr[ri + 1];
                bgr[di + 2] = roundBgr[ri + 2];
                state[idx] = 1;
            }

            // 若还有下一轮，收集本层新像素周围仍未知的邻居
            if (iter + 1 < iterations)
            {
                nextFrontier.Clear();
                for (int i = 0; i < count; i++)
                {
                    if ((i & 16383) == 0) ct.ThrowIfCancellationRequested();
                    int idx = frontier[i];
                    int y = idx / width;
                    int x = idx - y * width;
                    EnqueueUnknownNeighbors(x, y, width, height, state, nextFrontier);
                }
                (frontier, nextFrontier) = (nextFrontier, frontier);
            }
        }

        return bgr;
    }

    private static void EnqueueUnknownNeighbors(
        int x, int y, int width, int height, byte[] state, List<int> queue)
    {
        for (int k = 0; k < 8; k++)
        {
            int nx = x + NeighborDx[k];
            int ny = y + NeighborDy[k];
            if ((uint)nx >= (uint)width || (uint)ny >= (uint)height) continue;
            int nIdx = ny * width + nx;
            if (state[nIdx] != 0) continue;
            state[nIdx] = 2;
            queue.Add(nIdx);
        }
    }
}
