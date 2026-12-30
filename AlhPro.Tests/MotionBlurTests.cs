using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionBlurTests
{
    private const int W = 192, H = 128;
    private static byte[] Frame(int x)
    {
        var rgb = new byte[W * H * 3];
        for (int y = 0; y < H; ++y)
        for (int i = 0; i < W; ++i)
        {
            int p = (y * W + i) * 3;
            byte v = (byte)(i >= x && i < x + 54 && y >= 32 && y < 96 ? 230 - (i - x) % 8 * 5 : 24);
            rgb[p] = y < 16 ? (byte)(i % 2 * 255) : v;
            rgb[p + 1] = y < 16 ? (byte)(255 - rgb[p]) : v;
            rgb[p + 2] = v;
        }
        return rgb;
    }

    [Fact]
    public void ExplicitSwitchAndAlgorithmRequired()
    {
        Assert.False(default(MotionBlurSettings).Active);
        Assert.False(new MotionBlurSettings(1, 0, 80, 2).Active);
        Assert.False(new MotionBlurSettings(0, 50, -1, 0).Active);
        var settings = new MotionBlurSettings(1, 200, 80, 42);
        Assert.True(settings.HighQuality);
        Assert.Equal(100, settings.Rate);
        Assert.Equal(BlurDirection.Both, settings.Direction);
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(W, H, 25, settings));
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(1, H, 25, settings, (_, _, _, _) => { }));
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(W, 1, 25, settings, (_, _, _, _) => { }));
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(16385, 2, 25, settings, (_, _, _, _) => { }));
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(2, 16385, 25, settings, (_, _, _, _) => { }));
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(8193, 8192, 25, settings, (_, _, _, _) => { }));
        Assert.Throws<ArgumentException>(() => new MotionBlurProcessor(16384, 16384, 25, settings, (_, _, _, _) => { }));
    }

    private static byte[] MakeSizedFrame(int w, int h, int shift)
    {
        var rgb = new byte[w * h * 3];
        int bx0 = Math.Max(4, w / 5 + shift);
        int bx1 = Math.Min(w - 4, bx0 + Math.Max(12, w / 3));
        int by0 = Math.Max(4, h / 4);
        int by1 = Math.Min(h - 4, h * 3 / 4);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int p = (y * w + x) * 3;
            bool border = y < 2 || x >= w - 2 || y >= h - 2;
            if (border)
            {
                // 高对比彩色静态边条，用于检测边缘黑边或色度渗漏。
                rgb[p] = (byte)(x % 2 == 0 ? 250 : 20);
                rgb[p + 1] = (byte)(y % 2 == 0 ? 235 : 40);
                rgb[p + 2] = (byte)((x + y) % 2 == 0 ? 15 : 220);
            }
            else if (x >= bx0 && x < bx1 && y >= by0 && y < by1)
            {
                rgb[p] = (byte)(210 - (x - bx0) % 8 * 10);
                rgb[p + 1] = (byte)(120 + (y - by0) % 6 * 15);
                rgb[p + 2] = 60;
            }
            else
            {
                rgb[p] = 28;
                rgb[p + 1] = 32;
                rgb[p + 2] = 38;
            }
        }
        return rgb;
    }

    private static void AssertEdgeClamped(byte[] src, byte[] padded, int w, int h, int pw, int ph)
    {
        Assert.Equal(pw * ph * 3, padded.Length);
        for (int y = 0; y < h; y++)
        {
            Assert.True(src.AsSpan(y * w * 3, w * 3).SequenceEqual(padded.AsSpan(y * pw * 3, w * 3)));
            if (pw > w)
            {
                int sp = (y * w + w - 1) * 3;
                int dp = (y * pw + w) * 3;
                Assert.Equal((src[sp], src[sp + 1], src[sp + 2]), (padded[dp], padded[dp + 1], padded[dp + 2]));
            }
        }
        if (ph > h)
        {
            Assert.True(padded.AsSpan((h - 1) * pw * 3, pw * 3).SequenceEqual(padded.AsSpan(h * pw * 3, pw * 3)));
        }
    }

    private static void AssertStaticBordersExact(byte[] expected, byte[] actual, int w, int h)
    {
        Assert.Equal(w * h * 3, actual.Length);
        // 顶部 2 行、最右 1 列、最底 1 行必须与原输入逐字节一致。
        Assert.True(expected.AsSpan(0, w * 2 * 3).SequenceEqual(actual.AsSpan(0, w * 2 * 3)));
        Assert.True(expected.AsSpan((h - 1) * w * 3, w * 3).SequenceEqual(actual.AsSpan((h - 1) * w * 3, w * 3)));
        for (int y = 0; y < h; y++)
        {
            int p = (y * w + w - 1) * 3;
            Assert.Equal((expected[p], expected[p + 1], expected[p + 2]), (actual[p], actual[p + 1], actual[p + 2]));
        }
    }

    [Theory]
    [InlineData(95, 64)]
    [InlineData(96, 63)]
    [InlineData(63, 47)]
    public void OddDimensionsWorkWithAlhAndPreserveStaticBorders(int w, int h)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return;
        using var proc = new MotionBlurProcessor(w, h, 25, new(0, 85, 90, 2));
        byte[] a = MakeSizedFrame(w, h, 0);
        byte[] b = MakeSizedFrame(w, h, 10);
        byte[] white = Enumerable.Repeat((byte)245, w * h * 3).ToArray();

        Assert.False(proc.Push(a, 0, default));
        Assert.True(proc.Push(b, 40000, default));
        Assert.Equal(0, proc.OutputPtsUs);
        Assert.True(proc.OutputChanged);
        AssertStaticBordersExact(a, proc.Output, w, h);

        // hold 帧输出上一帧的尾曝光，且不应越界或崩坏。
        Assert.True(proc.Push(b, 80000, default));
        Assert.Equal(40000, proc.OutputPtsUs);
        Assert.Equal(w * h * 3, proc.Output.Length);

        // 切镜后的静态帧与 flush 均零误差。
        Assert.True(proc.Push(white, 120000, default));
        Assert.Equal(80000, proc.OutputPtsUs);
        Assert.False(proc.OutputChanged);
        Assert.True(b.SequenceEqual(proc.Output));

        Assert.True(proc.Flush(default));
        Assert.Equal(120000, proc.OutputPtsUs);
        Assert.False(proc.OutputChanged);
        Assert.True(white.SequenceEqual(proc.Output));
        Assert.False(proc.Flush(default));
    }

    [Theory]
    [InlineData(95, 64)]
    [InlineData(96, 63)]
    [InlineData(63, 47)]
    public void OddDimensionsPadForRifeSingleAndPairAndMatchBitExact(int w, int h)
    {
        int pw = (w + 1) & ~1, ph = (h + 1) & ~1;
        var spec = new MotionBlurSettings(1, 80, 90, 2);
        byte[] f0 = MakeSizedFrame(w, h, 0);
        byte[] f1 = MakeSizedFrame(w, h, 10);
        byte[] cut = Enumerable.Repeat((byte)242, w * h * 3).ToArray();
        // 使用带尾部哨兵脏字节的复用缓冲，确保补边与 hold 比较不越出有效长度。
        byte[] pooled = Enumerable.Repeat((byte)0xA5, w * h * 3 + 17).ToArray();

        Assert.Equal(MotionBlurProcessor.EstimateBytes(pw, ph, false), MotionBlurProcessor.EstimateBytes(w, h, false));
        Assert.Equal(MotionBlurProcessor.EstimateBytes(pw, ph, true), MotionBlurProcessor.EstimateBytes(w, h, true));
        Assert.Equal(MotionBlurProcessor.EstimateBytes(pw, ph, spec), MotionBlurProcessor.EstimateBytes(w, h, spec));
        Assert.Equal(0, MotionBlurProcessor.EstimateBytes(w, h, default(MotionBlurSettings)));

        byte[] PaddedTap(float t)
        {
            byte[] src = MakeSizedFrame(w, h, (int)Math.Round(10 * t));
            byte[] dst = new byte[pw * ph * 3];
            for (int y = 0; y < h; y++)
            {
                Buffer.BlockCopy(src, y * w * 3, dst, y * pw * 3, w * 3);
                if (pw > w)
                {
                    int sp = (y * w + w - 1) * 3, dp = (y * pw + w) * 3;
                    dst[dp] = src[sp]; dst[dp + 1] = src[sp + 1]; dst[dp + 2] = src[sp + 2];
                }
            }
            if (ph > h) Buffer.BlockCopy(dst, (h - 1) * pw * 3, dst, h * pw * 3, pw * 3);
            return dst;
        }

        int singleCalls = 0, pairCalls = 0;
        using var single = new MotionBlurProcessor(w, h, 25, spec, (left, right, t, dst) =>
        {
            singleCalls++;
            AssertEdgeClamped(f0, left, w, h, pw, ph);
            AssertEdgeClamped(f1, right, w, h, pw, ph);
            PaddedTap(t).CopyTo(dst, 0);
        });
        using var pair = new MotionBlurProcessor(w, h, 25, spec, null, (left, right, cw, ch, times, dst) =>
        {
            pairCalls++;
            Assert.Equal((pw, ph), (cw, ch));
            Assert.NotSame(left, right);
            AssertEdgeClamped(f0, left, w, h, pw, ph);
            AssertEdgeClamped(f1, right, w, h, pw, ph);
            for (int i = 0; i < times.Length; i++)
                MotionBlurProcessor.ConvertToI420(PaddedTap(times[i]), dst, cw, ch, i * cw * ch * 3 / 2, default);
        });

        f0.CopyTo(pooled, 0);
        Assert.False(single.Push(pooled, 0, default));
        Assert.False(pair.Push(pooled, 0, default));

        f1.CopyTo(pooled, 0);
        Assert.True(single.Push(pooled, 40000, default));
        Assert.True(pair.Push(pooled, 40000, default));
        Assert.True(single.OutputChanged);
        Assert.True(pair.OutputChanged);
        Assert.True(single.Output.AsSpan().SequenceEqual(pair.Output));
        AssertStaticBordersExact(f0, pair.Output, w, h);

        // hold（同一像素再次送入）不应触发采样，输出与单相位逐字节一致。
        Assert.True(single.Push(pooled, 80000, default));
        Assert.True(pair.Push(pooled, 80000, default));
        Assert.True(single.Output.AsSpan().SequenceEqual(pair.Output));
        Assert.Equal(6, singleCalls);
        Assert.Equal(1, pairCalls);

        // cut 不应触发采样且输出逐字节等于原输入。
        cut.CopyTo(pooled, 0);
        Assert.True(single.Push(pooled, 120000, default));
        Assert.True(pair.Push(pooled, 120000, default));
        Assert.False(pair.OutputChanged);
        Assert.True(f1.SequenceEqual(pair.Output));
        Assert.Equal(6, singleCalls);
        Assert.Equal(1, pairCalls);

        // gap（> 4 倍标称间隔）不应触发采样。
        f0.CopyTo(pooled, 0);
        Assert.True(single.Push(pooled, 400000, default));
        Assert.True(pair.Push(pooled, 400000, default));
        Assert.False(pair.OutputChanged);
        Assert.True(cut.SequenceEqual(pair.Output));
        Assert.Equal(6, singleCalls);
        Assert.Equal(1, pairCalls);

        Assert.True(single.Flush(default));
        Assert.True(pair.Flush(default));
        Assert.False(pair.OutputChanged);
        Assert.True(f0.SequenceEqual(pair.Output));
        Assert.False(pair.Flush(default));
    }

    [Fact]
    public void ActualAlhFrameSamplesMovingEdgesAndProtectsStaticDetail()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return;
        using var proc = new MotionBlurProcessor(W, H, 25, new(0, 85, 90, 2));
        byte[] a = Frame(40), b = Frame(54);
        Assert.False(proc.Push(a, 0, default));
        Assert.True(proc.Push(b, 40000, default));
        Assert.Equal(0, proc.OutputPtsUs);
        Assert.True(proc.OutputChanged);
        Assert.True(proc.Output.AsSpan(0, W * 16 * 3).SequenceEqual(a.AsSpan(0, W * 16 * 3)));
        Assert.True(proc.Flush(default));
        Assert.Equal(40000, proc.OutputPtsUs);
        Assert.False(proc.Flush(default));
    }

    [Theory]
    [InlineData(0, true, false, 5)]
    [InlineData(1, false, true, 5)]
    [InlineData(2, true, true, 6)]
    public void RifePhasesAndDirectionUseOriginalInputAndKeepVfrTimes(int direction, bool opening, bool tail, int count)
    {
        var phases = new List<float>();
        byte[] a = Frame(40), b = Frame(56);
        using var proc = new MotionBlurProcessor(W, H, 25, new(1, 100, 90, direction),
            (left, right, t, dst) =>
            {
                phases.Add(t);
                Assert.True(left.SequenceEqual(Frame(40)));
                Assert.Same(b, right);
                Frame(40 + (int)Math.Round(t * 16)).CopyTo(dst, 0);
            });
        Assert.False(proc.Push(a, 1500, default));
        Array.Clear(a); // simulate immediate pool reuse
        Assert.True(proc.Push(b, 81500, default));
        Assert.Equal(1500, proc.OutputPtsUs);
        Assert.Equal(opening, proc.OutputChanged);
        Assert.Equal(count, phases.Count);
        Assert.Equal(phases.Order().Distinct(), phases);
        Assert.All(phases, t => Assert.InRange(t, .001f, .999f));
        if (direction == 0) Assert.True(phases.Last() < .5);
        if (direction == 1) Assert.True(phases.First() > .5);
        Assert.True(proc.Flush(default));
        Assert.Equal(tail, proc.OutputChanged);
        Assert.Equal(81500, proc.OutputPtsUs);
    }

    [Fact]
    public void StillCutGapAndSingleFrameArePixelExactAndNeverSampled()
    {
        using var proc = new MotionBlurProcessor(W, H, 25, new(1, 70, 90, 2),
            (_, _, _, _) => throw new Exception("unexpected interpolation"));
        byte[] a = Frame(40), b = Frame(48), c = Enumerable.Repeat((byte)240, a.Length).ToArray();
        Assert.False(proc.Push(a, 0, default));
        Assert.True(proc.Push(a, 40000, default));
        Assert.True(a.SequenceEqual(proc.Output));
        Assert.True(proc.Push(b, 300000, default));
        Assert.True(a.SequenceEqual(proc.Output));
        Assert.True(proc.Push(c, 340000, default));
        Assert.True(b.SequenceEqual(proc.Output));
        Assert.True(proc.Flush(default));
        Assert.True(c.SequenceEqual(proc.Output));
        Assert.False(proc.Push(a, 0, default));
        Assert.True(proc.Flush(default));
        Assert.True(a.SequenceEqual(proc.Output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CloselySpacedWindowCutsMatchBetweenFileAndStreamingRoutes(bool blur)
    {
        // 原录屏 23→24 首次弹窗，28→29 窗口移动，47→48 窗口关闭。
        var differences = new double[50];
        (differences[23], differences[24], differences[25]) = (50.02, 23.34, 4.88);
        (differences[26], differences[27], differences[28]) = (2.04, .72, 75.61);
        differences[47] = 51.97;
        int[] expected = blur ? [23, 28, 47] : [23, 47];
        Assert.Equal(expected, SceneCutJudge.Detect(differences, protectBlur: blur));
        var stream = new SceneCutJudge.Tracker(SceneCutThresholds.BuiltIn, blur);
        var cuts = new List<int>();
        for (int n = 1; n <= differences.Length; n++)
            if (stream.NeedsSample(n) && stream.Accept(n, differences[n - 1], null, null)) cuts.Add(n - 1);
        Assert.Equal(expected, cuts);
    }

    [Fact]
    public void BlurStillMergesFlashAndRespectsTheChosenStrongCutThreshold()
    {
        Assert.Equal(new[] { 0 }, SceneCutJudge.Detect([128, 127, 130, 120, 0, 99], protectBlur: true));
        Assert.Equal(new[] { 0 }, SceneCutJudge.Detect([80, 0, 1, 35], protectBlur: true));
        Assert.Equal(new[] { 0 }, SceneCutJudge.Detect([100, 0, 1, 70],
            thresholds: new SceneCutThresholds(40, 80, .6), protectBlur: true));
        Assert.Equal(new[] { 0, 3 }, SceneCutJudge.Detect([100, 0, 1, 70], protectBlur: true));
    }

    [Theory]
    [InlineData(55)]
    [InlineData(90)]
    public void AbruptWindowChangesDoNotBlendAndSmallTranslationsStillSample(int rate)
    {
        // 静止桌面上占 1/10 画面的白窗，跳位时整帧均差仍小于 64，而且亮暗变化相抵。
        byte[] Window(int left)
        {
            var frame = Enumerable.Repeat((byte)25, W * H * 3).ToArray();
            if (left >= 0)
                for (int y = 32; y < 96; y++)
                    frame.AsSpan((y * W + left) * 3, 40 * 3).Fill(235);
            return frame;
        }
        int samples = 0;
        using var proc = new MotionBlurProcessor(W, H, 40, new(1, rate, 80, 2),
            (left, _, _, dst) => { samples++; left.CopyTo(dst, 0); });
        var frames = new[] { Window(-1), Window(24), Window(106), Window(-1), Window(24) };
        Assert.False(proc.Push(frames[0], 0, default));
        for (int i = 1; i < frames.Length; i++)
        {
            Assert.True(proc.Push(frames[i], i * 25000L, default));
            Assert.Equal((i - 1) * 25000L, proc.OutputPtsUs);
            Assert.True(frames[i - 1].SequenceEqual(proc.Output));
            Assert.Equal(0, samples);
        }
        Assert.True(proc.Push(Window(32), 125000, default));
        Assert.True(samples > 0);
    }

    [Fact]
    public void TranslatingFineLinesAndStripesKeepSamplingAtEveryPhase()
    {
        const int w = 1920, h = 1080;
        byte[] previous = new byte[w * h * 3], current = new byte[w * h * 3];
        foreach (int shift in new[] { 2, 5, 10, 20 })
        {
            int samples = 0;
            using var proc = new MotionBlurProcessor(w, h, 40, new(1, 55, 80, 2),
                (left, _, _, dst) => { samples++; left.CopyTo(dst, 0); });
            for (int frame = 0; frame <= 4; frame++)
            {
                bool lines = shift == 2;
                var row = current.AsSpan(0, w * 3);
                for (int x = 0; x < w; x++)
                {
                    int pos = x + 1520 - shift * frame;
                    int value = lines ? (pos % 19 < 2 ? 25 : 235) : (pos % 80 < 40 ? 225 : 25);
                    row.Slice(x * 3, 3).Fill((byte)value);
                }
                for (int y = 1; y < h; y++) row.CopyTo(current.AsSpan(y * w * 3));
                if (!lines)
                {
                    current.AsSpan(0, w * h * 3 / 4).Fill(80);
                    current.AsSpan(w * h * 3 * 3 / 4).Fill(80);
                }
                samples = 0;
                proc.Push(current, frame * 25000L, default);
                if (frame > 0) Assert.True(samples > 0, $"shift={shift}, frame={frame}");
                (previous, current) = (current, previous);
            }
        }
    }

    [Fact]
    public void DesktopDefaultBlursMoreThanHalfShutterWithoutExposingAcrossCuts()
    {
        byte[] a = Frame(40), b = Frame(56), white = Enumerable.Repeat((byte)245, a.Length).ToArray();
        long Difference(int rate, int blend)
        {
            int calls = 0;
            using var proc = new MotionBlurProcessor(W, H, 25, new(1, rate, blend, 2),
                (_, _, t, dst) =>
                {
                    calls++;
                    Frame(40 + (int)Math.Round(t * 16)).CopyTo(dst, 0);
                });
            proc.Push(a, 0, default);
            proc.Push(b, 40000, default);
            long delta = 0;
            for (int i = 0; i < a.Length; i++) delta += Math.Abs(a[i] - proc.Output[i]);
            Assert.True(proc.Push(white, 80000, default));
            Assert.True(proc.OutputChanged); // the last frame retains its incoming half
            Assert.True(proc.Flush(default));
            Assert.True(white.SequenceEqual(proc.Output));
            Assert.Equal(6, calls);
            return delta;
        }
        var previous = Difference(50, 80);
        var normal = Difference(MotionBlurSettings.DefaultRate, 80);
        Assert.True(previous > Difference(50, 20));
        Assert.True(normal > previous);
        Assert.True(normal < Difference(100, 80));
    }

    [Fact]
    public void CancellationStopsDuringSampling()
    {
        using var cts = new CancellationTokenSource();
        int calls = 0;
        using var proc = new MotionBlurProcessor(W, H, 25, new(1, 70, 90, 2),
            (_, _, _, _) => { calls++; cts.Cancel(); });
        proc.Push(Frame(40), 0, cts.Token);
        Assert.Throws<OperationCanceledException>(() => proc.Push(Frame(50), 40000, cts.Token));
        Assert.Equal(1, calls);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [Fact]
    public async Task SharedReadAndIoRetryAtomicReplacePreserveHardLinksAndAvoidShareConflicts()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"alh-blur-share-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string frame0 = Path.Combine(dir, "frame_0001.jpg");
            string frame1 = Path.Combine(dir, "frame_0002.jpg");
            string temp = Path.Combine(dir, "blur-test.tmp");
            byte[] original = Enumerable.Range(0, 64 * 1024).Select(i => (byte)(i * 31 + 7)).ToArray();
            byte[] updated = Enumerable.Range(0, 64 * 1024).Select(i => (byte)(i * 17 + 193)).ToArray();
            File.WriteAllBytes(frame0, original);
            if (OperatingSystem.IsWindows())
                Assert.True(CreateHardLink(frame1, frame0, IntPtr.Zero));
            else
                File.Copy(frame0, frame1);

            // 模拟 ReadRgb24Shared：以共享读/写/删除模式一次性读入内存并立即释放句柄。
            static byte[] ReadShared(string path)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
                var buf = new byte[(int)fs.Length];
                fs.ReadExactly(buf);
                return buf;
            }

            // 预读线程持有相邻硬链接 frame1（对应 paths[i+1]）时，原子替换 frame0（对应 paths[i-1]）必须成功，
            // 且 frame1 的原文件内容与已打开快照保持完整不受影响（NTFS 实测语义）。
            using (var held = new FileStream(frame1, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                File.WriteAllBytes(temp, updated);
                IO_RETRY.Run("替换运动模糊帧", frame0, () => File.Move(temp, frame0, true));
                var snapshot = new byte[(int)held.Length];
                held.ReadExactly(snapshot);
                Assert.True(original.AsSpan().SequenceEqual(snapshot));
            }
            Assert.True(updated.AsSpan().SequenceEqual(ReadShared(frame0)));
            Assert.True(original.AsSpan().SequenceEqual(ReadShared(frame1)));

            // 并发共享读取硬链接 frame1，同时反复建立并原子替换 hard-link 到 frame1 的 frame0：
            // 每次替换都必须成功且不撕裂 frame1。
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    byte[] data = ReadShared(frame1);
                    Assert.True(data.AsSpan().SequenceEqual(original));
                }
            });
            for (int i = 0; i < 40; i++)
            {
                File.Delete(frame0);
                if (OperatingSystem.IsWindows())
                    Assert.True(CreateHardLink(frame0, frame1, IntPtr.Zero));
                else
                    File.Copy(frame1, frame0);
                byte[] next = (i & 1) == 0 ? updated : original;
                File.WriteAllBytes(temp, next);
                IO_RETRY.Run("替换运动模糊帧", frame0, () => File.Move(temp, frame0, true));
                Assert.True(next.AsSpan().SequenceEqual(ReadShared(frame0)));
            }
            stop.Cancel();
            await reader;
            Assert.False(File.Exists(temp));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
