using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace AlhPro.Core;

/// <summary>
/// 大图重叠分块网格规划与引擎安全参数（纯逻辑，便于单测）。
/// 根治旧循环 <c>for (x = 0; x &lt; srcW; x += stride)</c> 在末块之后多切出 1..64px 极窄多余边缘块、
/// 导致 <c>realcugan-ncnn-vulkan-2026 -t 0</c> 必发 0xC0000005 (exit -1073741819) 崩溃的问题。
/// </summary>
public static class ImageTilePlan
{
    /// <summary>
    /// Real-CUGAN 在内部自动分块（-t 0，默认 400）下对超窄长条边存在内存越界缺陷（实测 <= 64px 必崩，72px 起通过）。
    /// 留足安全余量：凡窄边 &lt; 96px 且长边 &gt; 320px 时，显式把 -t 提升到覆盖长边，避免引擎内部二次切分。
    /// </summary>
    public const int RealCuganNarrowEdgeGuard = 96;

    /// <summary>
    /// 按分块边长自适应计算相邻块重叠像素：
    /// 以前写死 256px，在 2GB/核显(tile=256) 或 4GB 显存卡(tile=320) 上会让 stride 退化到 32/64px，
    /// 导致分块数暴涨 10~16× 且羽化区 ovFade 超出真实重叠产生暗条纹。
    /// 收敛为 tileSize / 2（上限 256、下限 32，超小 tile 取 tileSize / 4），确保 stride >= tileSize / 2
    /// 且大显存(512/640/768)仍保持 256px 无痕重叠。
    /// </summary>
    public static int ResolveOverlap(int tileSize)
    {
        if (tileSize <= 64) return Math.Max(8, tileSize / 4);
        return Math.Clamp(tileSize / 2, 32, 256);
    }

    /// <summary>
    /// 计算单轴（宽或高）的分块起点列表：
    /// · <paramref name="totalLength"/> &lt;= <paramref name="tileSize"/> 时仅返回 [0]；
    /// · 否则按 <c>stride = max(tileSize - overlap, 32)</c> 步进，并在覆盖到终点前把末块回退贴齐
    ///   <c>totalLength - tileSize</c>，保证：
    ///   1) 每一块都是完整的 <paramref name="tileSize"/>，绝不切出多余的极窄边缘块；
    ///   2) 相邻任意两块（含末块与倒数第二块）真实重叠区恒 &gt;= <paramref name="overlap"/>，羽化淡入完全有效。
    /// </summary>
    public static List<int> BuildStarts(int totalLength, int tileSize, int overlap)
    {
        if (totalLength < 1) throw new ArgumentOutOfRangeException(nameof(totalLength));
        if (tileSize < 1) throw new ArgumentOutOfRangeException(nameof(tileSize));
        int ov = Math.Clamp(overlap, 0, Math.Max(0, tileSize - 1));
        var starts = new List<int>();
        if (totalLength <= tileSize)
        {
            starts.Add(0);
            return starts;
        }

        int stride = Math.Max(tileSize - ov, 32);
        int lastStart = totalLength - tileSize;
        for (int pos = 0; pos < lastStart; pos += stride)
            starts.Add(pos);
        if (starts.Count == 0 || starts[^1] != lastStart)
            starts.Add(lastStart);
        return starts;
    }

    /// <summary>
    /// 为 Real-CUGAN CLI 决定安全的 <c>-t</c> 分块参数。
    /// 当图像（或切出的分块）本身有一边很窄（&lt; 96px）且另一边超过引擎内部分块阈值时，
    /// 强制提高 <c>-t</c> 覆盖长边（上限 2048，窄图总像素极小），防止引擎内部二次切块触发 0xC0000005。
    /// </summary>
    public static int SafeRealCuganTileArg(int tileWidth, int tileHeight, int requestedTile = 0)
    {
        if (tileWidth <= 0 || tileHeight <= 0) return Math.Max(0, requestedTile);
        int minSide = Math.Min(tileWidth, tileHeight);
        int maxSide = Math.Max(tileWidth, tileHeight);
        if (minSide < RealCuganNarrowEdgeGuard && maxSide > 320)
        {
            int needed = Math.Min(Math.Max(maxSide, 512), 2048);
            return Math.Max(requestedTile, needed);
        }
        return Math.Max(0, requestedTile);
    }

    /// <summary>
    /// 判断 Real-CUGAN 输入是否必须强制走外部分块（无视常规整图阈值 <c>tileSize * 3</c>）。
    /// 当窄边 &lt; <see cref="RealCuganNarrowEdgeGuard"/> (96) 且长边 &gt; 2048 时，
    /// <see cref="SafeRealCuganTileArg"/> 封顶的 <c>-t 2048</c> 仍小于长边，引擎内部仍会二次分块导致越界崩溃，
    /// 必须先在外部分块后再对每块施加安全 <c>-t</c>。
    /// </summary>
    public static bool NeedsExternalTilingForRealCugan(int width, int height, int tileSize)
    {
        _ = tileSize;
        if (width <= 0 || height <= 0) return false;
        int minSide = Math.Min(width, height);
        int maxSide = Math.Max(width, height);
        return minSide < RealCuganNarrowEdgeGuard && maxSide > 2048;
    }

    /// <summary>
    /// 计算 Real-CUGAN 窄边保护下的最小安全 <c>-t</c> 下限：
    /// 窄边 &lt; <see cref="RealCuganNarrowEdgeGuard"/> (96) 且长边 &gt; 320 时返回 <see cref="SafeRealCuganTileArg"/>(w, h, 0)，
    /// 否则返回 0（无窄边保护下限，允许正常 OOM 减半重试）。
    /// </summary>
    public static int RealCuganMinSafeTile(int width, int height)
    {
        if (width <= 0 || height <= 0) return 0;
        int minSide = Math.Min(width, height);
        int maxSide = Math.Max(width, height);
        if (minSide < RealCuganNarrowEdgeGuard && maxSide > 320)
            return SafeRealCuganTileArg(width, height, 0);
        return 0;
    }

    private static readonly Regex ExitCodeRegex =
        new(@"exit\s+(-?\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 判断单张图片超分失败后，是否值得「转码为标准 PNG 后重试一次」。
    /// 真正的解码/格式问题（如怪异 WebP/CMYK/损坏头）值得转标准 PNG 救一次；
    /// 进程崩溃（NTSTATUS 0xC000xxxx，如 exit -1073741819）、尺寸超限、缺引擎/模型、显存/磁盘满等
    /// 转成 PNG 毫无帮助，只会白白重跑整轮重试浪费用户数分钟。
    /// </summary>
    public static bool ShouldRetryAsStandardPng(string? sourcePath, Exception? ex)
    {
        if (ex == null) return false;
        if (ex is OperationCanceledException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or OutOfMemoryException)
            return false;

        string msg = ex.Message ?? "";
        if (msg.Contains("图片过大", StringComparison.Ordinal)
            || msg.Contains("未找到", StringComparison.Ordinal)
            || msg.Contains("缺少", StringComparison.Ordinal)
            || msg.Contains("全黑", StringComparison.Ordinal)
            || msg.Contains("显存不足", StringComparison.Ordinal)
            || msg.Contains("空间不足", StringComparison.Ordinal)
            || msg.Contains("No space left", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("vkAllocateMemory", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Out of memory", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (Match m in ExitCodeRegex.Matches(msg))
        {
            if (long.TryParse(m.Groups[1].Value, out long code) && code < 0 && code >= -1073741824L)
                return false;
        }
        return true;
    }
}
