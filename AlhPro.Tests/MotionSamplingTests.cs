using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionSamplingTests
{
    private const int W = 96, H = 64;

    private static byte[] Frame(int shift)
    {
        byte[] rgb = new byte[W * H * 3];
        for (int y = 8; y < H - 8; ++y)
        for (int x = 18; x < 41; ++x)
        {
            int p = (y * W + x + shift) * 3;
            rgb[p] = 215;
            rgb[p + 1] = (byte)(x % 2 == 0 ? 175 : 58);
            rgb[p + 2] = 42;
        }
        return rgb;
    }

    [Theory]
    [InlineData(0, 2, 6)]
    [InlineData(1, 2, 4)]
    [InlineData(2, 2, 8)]
    [InlineData(0, 1, 5)]
    [InlineData(1, 0, 3)]
    [InlineData(2, 1, 7)]
    public void PairSamplingMatchesSinglePhaseAndPreservesHolds(int density, int direction, int count)
    {
        var spec = new MotionBlurSettings(1, 80, 90, direction, 50, 60, density);
        var phaseCalls = new List<float>();
        static byte[] Tap(float t) => Frame((int)Math.Round(12 * t));
        using var scalar = new MotionBlurProcessor(W, H, 25, spec, (_, _, t, dst) =>
        {
            phaseCalls.Add(t);
            Tap(t).CopyTo(dst, 0);
        });
        int pairs = 0;
        using var batch = new MotionBlurProcessor(W, H, 25, spec, null, (left, right, w, h, times, dst) =>
        {
            pairs++;
            Assert.Equal(W, w);
            Assert.Equal(H, h);
            Assert.NotSame(left, right);
            Assert.Equal(count, times.Length);
            Assert.Equal(phaseCalls.TakeLast(count), times);
            Assert.Equal(times.Order().Distinct(), times);
            for (int i = 0; i < count; ++i)
                MotionBlurProcessor.ConvertToI420(Tap(times[i]), dst, w, h, i * w * h * 3 / 2, default);
        });
        // The decoder overwrites the same array. One hold, one long gap, two valid pairs.
        var input = Frame(0);
        long? previous = null;
        foreach (var (x, pts) in new[] { (0, 0), (12, 40000), (12, 85000), (0, 300000), (12, 380000) })
        {
            Frame(x).CopyTo(input, 0);
            Assert.Equal(previous.HasValue, scalar.Push(input, pts, default));
            Assert.Equal(previous.HasValue, batch.Push(input, pts, default));
            if (previous.HasValue)
            {
                Assert.Equal(previous.Value, batch.OutputPtsUs);
                Assert.True(scalar.Output.AsSpan().SequenceEqual(batch.Output));
            }
            previous = pts;
        }
        Assert.Equal(2, pairs);
        Assert.Equal(2 * count, phaseCalls.Count);
        Assert.True(batch.Flush(default));
        Assert.True(scalar.Flush(default));
        Assert.Equal(380000, batch.OutputPtsUs);
        Assert.True(scalar.Output.AsSpan().SequenceEqual(batch.Output));
        Assert.False(batch.Flush(default));
    }

    [Fact]
    public void PackedI420UsesRoundedTwoByTwoChromaAndKeepsAdjacentBytes()
    {
        const int w = 46, h = 22, area = w * h, prefix = 17;
        var rgb = new byte[area * 3];
        new Random(153).NextBytes(rgb);
        Array.Fill(rgb, (byte)0, 0, w * 3 * 2);
        for (int i = 0; i < 2 * w; i++) rgb[i * 3] = 255;
        var dst = Enumerable.Repeat((byte)248, prefix + area * 3 / 2 + 5).ToArray();
        var expected = (byte[])dst.Clone();
        for (int y = 0; y < h; y += 2)
        for (int x = 0; x < w; x += 2)
        {
            int r = 0, g = 0, b = 0;
            foreach (var i in new[] { y * w + x, y * w + x + 1, (y + 1) * w + x, (y + 1) * w + x + 1 })
            {
                int p = i * 3;
                r += rgb[p]; g += rgb[p + 1]; b += rgb[p + 2];
                expected[prefix + i] = (byte)((77 * rgb[p] + 150 * rgb[p + 1] + 29 * rgb[p + 2] + 128) >> 8);
            }
            int uv = prefix + area + y / 2 * (w / 2) + x / 2;
            expected[uv] = (byte)Math.Clamp(128 + ((-43 * r - 85 * g + 128 * b + 512) >> 10), 0, 255);
            expected[uv + area / 4] = (byte)Math.Clamp(128 + ((128 * r - 107 * g - 21 * b + 512) >> 10), 0, 255);
        }
        MotionBlurProcessor.ConvertToI420(rgb, dst, w, h, prefix, default);
        Assert.Equal(expected, dst);
        Assert.Throws<ArgumentException>(() => MotionBlurProcessor.ConvertToI420(rgb, dst, w, h, prefix + 6, default));
        Assert.Throws<OperationCanceledException>(() => MotionBlurProcessor.ConvertToI420(rgb, dst, w, h, prefix, new CancellationToken(true)));
    }

    [Fact]
    public void EstimateUsesTargetClockAndOnlyCountsDeduplicatedFramesWithoutInterpolation()
    {
        Assert.Equal(600, MotionBlurProcessor.EstimateFrameCount(10, 24, true, 8, 60, 120));
        Assert.Equal(480, MotionBlurProcessor.EstimateFrameCount(10, 24, true, 2, double.NaN, 0));
        Assert.Equal(120, MotionBlurProcessor.EstimateFrameCount(10, 24, false, 8, 60, 120));
        Assert.Equal(240, MotionBlurProcessor.EstimateFrameCount(10, 24, false, 8, 60, 0));
        Assert.Equal(1, MotionBlurProcessor.EstimateFrameCount(0, 24, true, 8, null, 0));
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 6)]
    public void MoreSamplesRaiseMemoryAndTimeEstimatesWithoutChangingDefault(int algorithm, int baseline)
    {
        MotionBlurSettings Spec(int density) => new(algorithm, 50, 80, 2, 50, 60, density);
        double Cost(int density, double scale = 1, int frames = 30) =>
            MotionBlurProcessor.EstimateSeconds(1920, 1080, scale, frames, Spec(density));
        Assert.Equal(baseline, MotionBlurProcessor.SampleCount(new(algorithm, 50, 80, 2)));
        Assert.Equal(baseline - 2, MotionBlurProcessor.SampleCount(Spec(1)));
        Assert.Equal(baseline + 2, MotionBlurProcessor.SampleCount(Spec(2)));
        Assert.True(Cost(1) < Cost(0) && Cost(0) < Cost(2));
        Assert.True(Cost(0, 2) > Cost(0));
        Assert.True(Cost(0, 1, 60) > Cost(0));
        Assert.Equal(0, MotionBlurProcessor.EstimateSeconds(W, H, 1, 30, default));
        Assert.Equal(0, Cost(0, 1, 1));
        Assert.Equal(W * H * 3L, MotionBlurProcessor.EstimateBytes(W, H, Spec(2))
            - MotionBlurProcessor.EstimateBytes(W, H, Spec(0)));
    }

    [Theory]
    [InlineData(16384, 118, 144343040)]
    [InlineData(16384, 2, 14155776)]
    [InlineData(3840, 118, 33830400)]
    public void ShortAlhFramesCoverMeasuredNativePeakAndLiveFrames(int width, int height, long nativePeak)
    {
        long estimate = MotionBlurProcessor.EstimateBytes(width, height, false);
        // Native statistics exclude simultaneous managed frame buffers.
        Assert.True(estimate >= nativePeak + (long)width * height * 23);
        Assert.Equal(estimate, MotionBlurProcessor.EstimateBytes(width - 1, height - 1, false));
        Assert.True(estimate >= MotionBlurProcessor.EstimateBytes(height, width, false));
        Assert.Equal(72L * width * height, MotionBlurProcessor.EstimateBytes(width, height, true));
    }

    [Fact]
    public void ShortAlhBudgetSwitchesAtPaddedFinestLevel()
    {
        long budget = MotionBlurProcessor.FileRouteBudgetBytes(8L << 30, 180d / 1024);
        Assert.True(MotionBlurProcessor.EstimateBytes(16384, 118, false) > budget);
        Assert.True(MotionBlurProcessor.EstimateBytes(118, 16384, false) > budget);
        Assert.Equal(56L * 16384 * 120, MotionBlurProcessor.EstimateBytes(16384, 119, false));
        Assert.Equal(56L * 16384 * 120, MotionBlurProcessor.EstimateBytes(120, 16384, false));
        Assert.Equal(56L * 3840 * 2160, MotionBlurProcessor.EstimateBytes(3840, 2160, false));
    }

    private static void ConvertToI420Reference(byte[] rgb, byte[] dst, int width, int height, int offset)
    {
        int area = width * height, u = offset + area, v = u + area / 4;
        for (int y = 0; y < height; y += 2)
        for (int x = 0; x < width; x += 2)
        {
            int i = y * width + x, p = i * 3, q = p + width * 3;
            int r0 = rgb[p], g0 = rgb[p + 1], b0 = rgb[p + 2];
            int r1 = rgb[p + 3], g1 = rgb[p + 4], b1 = rgb[p + 5];
            int r2 = rgb[q], g2 = rgb[q + 1], b2 = rgb[q + 2];
            int r3 = rgb[q + 3], g3 = rgb[q + 4], b3 = rgb[q + 5];
            dst[offset + i] = (byte)((77 * r0 + 150 * g0 + 29 * b0 + 128) >> 8);
            dst[offset + i + 1] = (byte)((77 * r1 + 150 * g1 + 29 * b1 + 128) >> 8);
            dst[offset + i + width] = (byte)((77 * r2 + 150 * g2 + 29 * b2 + 128) >> 8);
            dst[offset + i + width + 1] = (byte)((77 * r3 + 150 * g3 + 29 * b3 + 128) >> 8);
            int r = r0 + r1 + r2 + r3, g = g0 + g1 + g2 + g3, b = b0 + b1 + b2 + b3;
            dst[u++] = (byte)Math.Clamp(128 + ((-43 * r - 85 * g + 128 * b + 512) >> 10), 0, 255);
            dst[v++] = (byte)Math.Clamp(128 + ((128 * r - 107 * g - 21 * b + 512) >> 10), 0, 255);
        }
    }

    private static void ApplyDeltaReference(byte[] previous, byte[] a, byte[] mixed, byte[] output, int width, int height)
    {
        int pw = (width + 1) & ~1, ph = (height + 1) & ~1, area = pw * ph;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int yi = y * pw + x;
            int u = area + (y / 2) * (pw / 2) + x / 2;
            int v = u + area / 4;
            int du = mixed[u] - a[u], dv = mixed[v] - a[v];
            int dy = mixed[yi] - a[yi];
            int red = (359 * dv + 128) >> 8;
            int green = (-88 * du - 183 * dv + 128) >> 8;
            int blue = (454 * du + 128) >> 8;
            int p = (y * width + x) * 3;
            output[p] = (byte)Math.Clamp(previous[p] + dy + red, 0, 255);
            output[p + 1] = (byte)Math.Clamp(previous[p + 1] + dy + green, 0, 255);
            output[p + 2] = (byte)Math.Clamp(previous[p + 2] + dy + blue, 0, 255);
        }
    }

    [Theory]
    [InlineData(2, 2, 0)]
    [InlineData(46, 22, 17)]
    [InlineData(66, 64, 5)]
    [InlineData(98, 66, 13)]
    [InlineData(318, 242, 7)]
    [InlineData(640, 640, 19)]
    [InlineData(1920, 1080, 11)]
    public void ConvertToI420MatchesReferenceAcrossSizesAndKeepsSentinels(int w, int h, int offset)
    {
        int area = w * h, size = area * 3 / 2;
        var rgb = new byte[area * 3 + 9];
        new Random(w * 31 + h).NextBytes(rgb);
        // 放入极值像素覆盖色度钳位边界（0/255 饱和）。
        for (int i = 0; i < Math.Min(w, 8); i++)
        {
            rgb[i * 3] = 255; rgb[i * 3 + 1] = 0; rgb[i * 3 + 2] = 255;
            int last = ((h - 1) * w + i) * 3;
            rgb[last] = 0; rgb[last + 1] = 255; rgb[last + 2] = 0;
        }
        var actual = Enumerable.Repeat((byte)0xD7, offset + size + 13).ToArray();
        var expected = (byte[])actual.Clone();
        ConvertToI420Reference(rgb, expected, w, h, offset);
        MotionBlurProcessor.ConvertToI420(rgb, actual, w, h, offset, default);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
        Assert.Throws<OperationCanceledException>(() =>
            MotionBlurProcessor.ConvertToI420(rgb, actual, w, h, offset, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(16, 12)]
    [InlineData(63, 47)]
    [InlineData(95, 64)]
    [InlineData(96, 63)]
    [InlineData(640, 640)]
    [InlineData(639, 637)]
    [InlineData(1920, 1080)]
    public void ApplyDeltaMatchesReferenceHandlesZeroDeltaAndHonorsCancellation(int w, int h)
    {
        int pw = (w + 1) & ~1, ph = (h + 1) & ~1;
        using var proc = new MotionBlurProcessor(w, h, 25, new(1, 80, 90, 2), (_, _, _, _) => { });
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var prevBuf = (byte[])typeof(MotionBlurProcessor).GetField("previous", flags)!.GetValue(proc)!;
        var aBuf = (byte[])typeof(MotionBlurProcessor).GetField("a", flags)!.GetValue(proc)!;
        var mixedBuf = (byte[])typeof(MotionBlurProcessor).GetField("mixed", flags)!.GetValue(proc)!;
        var apply = typeof(MotionBlurProcessor).GetMethod("ApplyDelta", flags)!
            .CreateDelegate<Action<CancellationToken>>(proc);

        var rng = new Random(w * 97 + h);
        rng.NextBytes(prevBuf);
        rng.NextBytes(aBuf);
        Array.Copy(aBuf, mixedBuf, aBuf.Length);

        // 全零 delta 路径：输出逐字节等于原 RGB，OutputChanged 为 false。
        apply(default);
        Assert.False(proc.OutputChanged);
        Assert.True(prevBuf.AsSpan().SequenceEqual(proc.Output));

        // 仅修改奇数补边哑像素 Y：有效区未变，应报告 OutputChanged = false 且原样保留 RGB。
        if (pw > w || ph > h)
        {
            if (pw > w) mixedBuf[w] ^= 0x55;
            if (ph > h) mixedBuf[h * pw] ^= 0x55;
            apply(default);
            Assert.False(proc.OutputChanged);
            Assert.True(prevBuf.AsSpan().SequenceEqual(proc.Output));
            Array.Copy(aBuf, mixedBuf, aBuf.Length);
        }

        // 混合场景：中间条带大幅变化（覆盖 0/255 钳位），上下条带保持零 delta。
        int uStart = pw * ph, vStart = uStart + pw * ph / 4, halfW = pw / 2;
        int yStart = Math.Max(0, h / 4) & ~1;
        int yEnd = Math.Min(ph, (h * 3 / 4 + 1) & ~1);
        for (int y = yStart; y < yEnd; y++)
        {
            int row = y * pw;
            for (int x = 0; x < pw; x++)
                mixedBuf[row + x] = (byte)(aBuf[row + x] ^ 0x5A);
            if ((y & 1) == 0)
            {
                int uv = (y / 2) * halfW;
                for (int cx = 0; cx < halfW; cx++)
                {
                    mixedBuf[uStart + uv + cx] = (byte)(aBuf[uStart + uv + cx] ^ 0x3C);
                    mixedBuf[vStart + uv + cx] = (byte)(aBuf[vStart + uv + cx] ^ 0x66);
                }
            }
        }
        // 确保偶数宽高之外的奇数边像素（如最后一行/最后一列）也被测试到。
        if (pw > w) mixedBuf[(h - 1) * pw + w - 1] ^= 0x2F;
        if (ph > h) mixedBuf[(h - 1) * pw] ^= 0x33;

        var expected = new byte[prevBuf.Length];
        ApplyDeltaReference(prevBuf, aBuf, mixedBuf, expected, w, h);
        apply(default);
        Assert.True(proc.OutputChanged);
        Assert.True(expected.AsSpan().SequenceEqual(proc.Output));

        Assert.Throws<OperationCanceledException>(() => apply(new CancellationToken(true)));
    }

    [Fact]
    public void FileRouteBudgetBytesHandlesLowHighZeroNaNAndOverflowBoundaries()
    {
        // 不改变既有内存路线 1 GiB 硬帽契约。
        Assert.Equal(1L << 30, MemoryVideoLimits.BudgetBytes(64L << 30, 32.0));

        // 8 GiB 机器剩 1.2 GiB 可用内存：预算约 737 MiB（可覆盖 4K RIFE 597–622 MiB），且高于原内存路线基准。
        long low = MotionBlurProcessor.FileRouteBudgetBytes(8L << 30, 1.2);
        Assert.Equal((long)(1.2 * 0.60 * (1L << 30)), low);
        Assert.True(low > MemoryVideoLimits.BudgetBytes(8L << 30, 1.2));
        Assert.True(low > (622L << 20));

        // 32–128 GiB 工作站：上限 4 GiB（放开原 1 GiB 限制）。
        Assert.Equal(4L << 30, MotionBlurProcessor.FileRouteBudgetBytes(32L << 30, 20.0));
        Assert.Equal(4L << 30, MotionBlurProcessor.FileRouteBudgetBytes(64L << 30, 32.0));
        Assert.Equal(4L << 30, MotionBlurProcessor.FileRouteBudgetBytes(128L << 30, 100.0));

        // 零可用内存返回 0；非法/超大浮点与零/负上限安全收敛不溢出。
        Assert.Equal(0, MotionBlurProcessor.FileRouteBudgetBytes(64L << 30, 0.0));
        foreach (double unknown in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -2.0 })
        {
            Assert.Equal(1L << 30, MotionBlurProcessor.FileRouteBudgetBytes(64L << 30, unknown));
            Assert.Equal(512L << 20, MotionBlurProcessor.FileRouteBudgetBytes(3L << 30, unknown));
        }
        Assert.Equal(4L << 30, MotionBlurProcessor.FileRouteBudgetBytes(64L << 30, 1e20));
        Assert.Equal(0, MotionBlurProcessor.FileRouteBudgetBytes(0, 16.0));
        Assert.Equal(0, MotionBlurProcessor.FileRouteBudgetBytes(-1, 16.0));

        // 正可用内存但受 runtimeLimit/3 限制时仍不低于原基准。
        long tight = MotionBlurProcessor.FileRouteBudgetBytes(1L << 30, 10.0);
        Assert.Equal((1L << 30) / 3, tight);
        Assert.True(tight >= MemoryVideoLimits.BudgetBytes(1L << 30, 10.0));
    }

    [Fact]
    public void EstimateSecondsAppliesCpuFactorToAlhOnlyAndKeepsMonotonicity()
    {
        var alhStd = new MotionBlurSettings(0, 80, 90, 2, 50, 60, 0);
        var alhLight = new MotionBlurSettings(0, 80, 90, 2, 50, 60, 1);
        var alhFine = new MotionBlurSettings(0, 80, 90, 2, 50, 60, 2);
        var rifeStd = new MotionBlurSettings(1, 80, 90, 2, 50, 60, 0);

        static double Cost(MotionBlurSettings s, int cpu, bool avx2, int tiles = 1) =>
            MotionBlurProcessor.EstimateSecondsForDevice(1920, 1080, 1, 30, s, tiles, cpu, avx2);
        Assert.Equal(8 * Cost(alhStd, 16, true), Cost(alhStd, 2, true), 9);
        Assert.True(Cost(alhStd, 2, false) > Cost(alhStd, 2, true));
        Assert.Equal(Cost(alhStd, 2, false), Cost(alhStd, 1, false, 12));
        Assert.Equal(Cost(rifeStd, 16, true), Cost(rifeStd, 2, false));
        double single = Cost(rifeStd, 16, true);
        double tiled = Cost(rifeStd, 16, true, 12);
        Assert.InRange(tiled, single + 0.01, 12 * single - 0.01);
        Assert.Equal(tiled, MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, 30, rifeStd, 12), 9);
        Assert.Equal(MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, 30, alhStd),
            MotionBlurProcessor.EstimateSeconds(1920, 1080, double.NaN, 30, alhStd), 9);
        Assert.Equal(0, MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, double.NaN, alhStd));
        Assert.True(MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, 30, alhLight)
            < MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, 30, alhStd));
        Assert.True(MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, 30, alhStd)
            < MotionBlurProcessor.EstimateSeconds(1920, 1080, 1, 30, alhFine));
    }

    [MotionAppFact]
    public void RifeEstimateUsesSelectedAdapterEvenWhenDxgiOrderChanges()
    {
        var tiles = MotionAppFactAttribute.App.GetType("ALHPro.VideoService", true)!
            .GetMethod("EstimateRifeTiles", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, int, string, IReadOnlyList<DxgiAdapterInfo>, int>>();
        var integrated = new DxgiAdapterInfo(1, "Intel(R) Arc(TM) 140V", 128L << 20, false);
        var large = new DxgiAdapterInfo(0, "NVIDIA GeForce RTX 4090", 24L << 30, false);
        var small = new DxgiAdapterInfo(2, "NVIDIA GeForce GTX 1050", 2L << 30, false);
        DxgiAdapterInfo[] adapters = [large, integrated, small];
        int Count(DxgiAdapterInfo gpu) => tiles(1920, 1080, gpu.Name, adapters);
        Assert.Equal(1, Count(large));
        Assert.True(Count(small) > Count(large));
        int igpuTiles = Count(integrated);
        Assert.True(igpuTiles >= 12);
        Array.Reverse(adapters);
        Assert.Equal(igpuTiles, Count(integrated));
        Assert.Equal(1, tiles(1920, 1080, "", [large]));
        Assert.Equal(igpuTiles, tiles(1920, 1080, "", [integrated]));
    }
}
