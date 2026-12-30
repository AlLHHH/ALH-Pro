namespace AlhPro.Core;

/// <summary>
/// One frame of lookahead. Push returns the preceding frame with its original timestamp.
/// Flush closes the last exposure. Input can be returned to the decoder immediately.
/// </summary>
public sealed class MotionBlurProcessor : IDisposable
{
    private static readonly ParallelOptions[] UncancellableParallelOptions =
    [
        new() { MaxDegreeOfParallelism = 1 },
        new() { MaxDegreeOfParallelism = 2 },
        new() { MaxDegreeOfParallelism = 3 },
        new() { MaxDegreeOfParallelism = 4 }
    ];

    private readonly int width, height, paddedWidth, paddedHeight, rawLength, paddedLength, area, size, workers;
    private readonly bool padded;
    private readonly double nominalUs;
    private readonly MotionExposure exposure;
    private readonly AlhFrameSampler? alh;
    private readonly Action<byte[], byte[], float, byte[]>? rife;
    private readonly Action<byte[], byte[], int, int, float[], byte[]>? rifePair;
    private readonly byte[] previous, mixed, samples, prediction;
    private readonly float[] phases;
    private byte[] a, b;
    private byte[]? paddedPrevious, paddedCurrent;
    private long previousPts;
    private bool pending;
    public byte[] Output { get; }
    public bool OutputChanged { get; private set; }
    public long OutputPtsUs { get; private set; }

    private static long AlignEvenLong(int v) => v > 0 ? ((long)v + 1) & ~1L : v;

    // 仅对足够大的图像启用 2–4 路条带并行，小图串行避免调度与分配开销。
    private static int WorkerCount(int width, int height) =>
        width < 64 || height < 64 ? 1 :
        Math.Clamp(Math.Min(Environment.ProcessorCount - 1, (int)((long)width * height / (320L * 240))), 1, 4);

    // Includes RGB frames, I420 exposures/samples and headroom for optical flow or DML tensors.
    // 奇数尺寸按补齐后的偶数尺寸估算，避免低估内存占用。
    public static long EstimateBytes(int width, int height, bool highQuality)
    {
        long w = AlignEvenLong(width), h = AlignEvenLong(height);
        long pixels = checked(w * h);
        long baseline = checked(pixels * (highQuality ? 72 : 56));
        if (highQuality || w <= 0 || h <= 0 || Math.Min(w, h) >= 120) return baseline;

        // alh_flow_v4.h 在短边不足 120 时按原分辨率计算光流。保留原帧、历史和
        // 临时向量预算，另计双向流场、深度和中点可见性 (48 B/像素) 及 arena 分块余量。
        // 每个并发条带有 6 个 float 平面，即使最后不足 32 行仍分配整条。
        const int bandHeight = 32;
        long bands = Math.Min(AlhFrameSampler.ThreadCount(pixels), (h + bandHeight - 1) / bandHeight);
        long scratch = checked(6 * sizeof(float) * w * bandHeight * bands);
        return checked(baseline + 48 * pixels + scratch + (16L << 20));
    }

    // 文件路线独立内存预算：此时拆帧/超分/补帧进程均已退出，上限放宽至 min(4 GiB, runtimeLimit/3)
    // 且不超过当前可用内存的 60%；availableGiB == 0 时返回 0，正值时保证不低于内存路线基准。
    public static long FileRouteBudgetBytes(long runtimeLimit, double availableGiB)
    {
        long cap = Math.Min(4L << 30, Math.Max(0, runtimeLimit) / 3);
        // 缺少有效测量时沿用流式处理的保守上限，不能推断有 4 GiB 可用。
        if (!double.IsFinite(availableGiB) || availableGiB < 0)
            return MemoryVideoLimits.BudgetBytes(runtimeLimit, availableGiB);
        if (availableGiB == 0) return 0;
        double scaled = availableGiB * 0.60 * (1L << 30);
        long avail = scaled >= cap ? cap : (long)scaled;
        long budget = Math.Min(cap, avail);
        return Math.Max(budget, MemoryVideoLimits.BudgetBytes(runtimeLimit, availableGiB));
    }

    // Density only changes temporal sampling inside the shutter, never the output clock.
    public static int SampleCount(MotionBlurSettings settings)
    {
        if (!settings.Active) return 0;
        int standard = settings.HighQuality ? (settings.Direction == BlurDirection.Both ? 6 : 5) : 4;
        return standard + (settings.Sampling switch { 1 => -2, 2 => 2, _ => 0 });
    }

    public static long EstimateBytes(int width, int height, MotionBlurSettings settings)
    {
        if (!settings.Active) return 0;
        long pw = AlignEvenLong(width), ph = AlignEvenLong(height);
        // The original allowance includes 4 ALH or 6 RIFE samples. Keep the headroom
        // for the model and any tile scratch even with a lighter shutter.
        int extra = Math.Max(0, SampleCount(settings) - (settings.HighQuality ? 6 : 4));
        return checked(EstimateBytes(width, height, settings.HighQuality) + pw * ph * 3 * extra / 2);
    }

    public static double EstimateFrameCount(double duration, double fps, bool interpolate, int multiplier,
        double? targetFps, int uniqueFrames)
    {
        if (!interpolate && uniqueFrames > 0) return uniqueFrames;
        double rate = !interpolate ? fps : targetFps is > 0 && double.IsFinite(targetFps.Value)
            ? targetFps.Value : fps * Math.Max(1, multiplier);
        double count = duration * rate;
        return double.IsFinite(count) ? Math.Max(1, Math.Round(count)) : 1;
    }

    // Cold-start fallback before device history is available. Include fixed costs
    // as well as per-pixel work. ALH shares flow across all shutter samples.
    public static double EstimateSeconds(int width, int height, double scale, double outputFrames,
        MotionBlurSettings settings, int rifeTiles = 1) =>
        EstimateSecondsForDevice(width, height, scale, outputFrames, settings, rifeTiles,
            Environment.ProcessorCount, System.Runtime.Intrinsics.X86.Avx2.IsSupported);

    internal static double EstimateSecondsForDevice(int width, int height, double scale, double outputFrames,
        MotionBlurSettings settings, int rifeTiles, int processorCount, bool avx2)
    {
        if (!settings.Active || !double.IsFinite(outputFrames) || outputFrames <= 1) return 0;
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        double area = Math.Max(0.04, (double)width * height * scale * scale / 2_073_600);
        int count = SampleCount(settings);
        double perPair;
        if (settings.HighQuality)
        {
            // 每块都要提交一次推理。只放大固定部分，像素部分已按整幅面积计算。
            perPair = (0.09 * Math.Max(1, rifeTiles) + 0.20 * area) * count;
        }
        else
        {
            // 与 AlhFrameSampler 一样为系统留一核。AVX2 仅影响逐采样曝光，光流本身为 SSE2。
            double cpuFactor = 8.0 / Math.Clamp(processorCount - 1, 1, 8);
            double exposure = (avx2 ? 0.04 : 0.05) * count;
            perPair = (0.025 + (0.14 + exposure) * area) * cpuFactor;
        }
        return (outputFrames - 1) * perPair;
    }

    public MotionBlurProcessor(int width, int height, double fps, MotionBlurSettings settings,
        Action<byte[], byte[], float, byte[]>? rife = null)
        : this(width, height, fps, settings, rife, null) { }

    // A pair callback consumes both input buffers synchronously. Its packed I420
    // result is owned by the processor and reused only after integration finishes.
    public MotionBlurProcessor(int width, int height, double fps, MotionBlurSettings settings,
        Action<byte[], byte[], float, byte[]>? rife,
        Action<byte[], byte[], int, int, float[], byte[]>? rifePair)
    {
        if (!settings.Active || !double.IsFinite(fps) || fps <= 0)
            throw new ArgumentException("请检查运动模糊参数与帧率");
        if (width < 2 || height < 2 || width > 16384 || height > 16384)
            throw new ArgumentException("运动模糊需要宽高在 2 到 16384 之间的视频");
        int pw = (width + 1) & ~1;
        int ph = (height + 1) & ~1;
        if (pw > 16384 || ph > 16384 || (long)pw * ph > (64L << 20))
            throw new ArgumentException("运动模糊补齐偶数尺寸后超出分辨率上限");
        if (settings.HighQuality != (rife != null || rifePair != null) || (rife != null && rifePair != null))
            throw new ArgumentException("运动模糊算法与采样引擎不一致");
        this.width = width;
        this.height = height;
        paddedWidth = pw;
        paddedHeight = ph;
        padded = pw != width || ph != height;
        this.rife = rife;
        this.rifePair = rifePair;
        rawLength = checked(width * height * 3);
        area = checked(pw * ph);
        paddedLength = checked(area * 3);
        size = area * 3 / 2;
        workers = WorkerCount(pw, ph);
        nominalUs = 1e6 / fps;
        exposure = new MotionExposure(pw, ph, settings);
        phases = exposure.Phases(SampleCount(settings), 1);
        previous = new byte[rawLength];
        Output = new byte[rawLength];
        a = new byte[size];
        b = new byte[size];
        mixed = new byte[size];
        samples = new byte[size * phases.Length];
        prediction = rife != null ? new byte[paddedLength] : Array.Empty<byte>();
        if (padded)
        {
            paddedPrevious = new byte[paddedLength];
            paddedCurrent = new byte[paddedLength];
        }
        if (!settings.HighQuality) alh = new AlhFrameSampler(pw, ph);
    }

    public bool Push(byte[] rgb, long ptsUs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (rgb.Length < rawLength) throw new ArgumentException("运动模糊输入帧不完整");
        bool ready = pending;
        // The decoder can reuse buffers. Compare the pixels, never the array identity.
        // On a hold, 'a', 'previous' (and 'paddedPrevious' when padded) already contain the incoming frame.
        if (pending && previous.AsSpan().SequenceEqual(rgb.AsSpan(0, rawLength)))
        {
            OutputPtsUs = previousPts;
            exposure.Finish(a, mixed, ct);
            alh?.Reset();
            ApplyDelta(ct);
            previousPts = ptsUs;
            return true;
        }
        // 偶数宽高零额外拷贝直通；奇数宽高以边缘复制补齐到偶数尺寸后送入下层采样与曝光。
        byte[] currFrame;
        if (padded)
        {
            PadToEven(rgb, paddedCurrent!, width, height, paddedWidth, paddedHeight);
            currFrame = paddedCurrent!;
        }
        else currFrame = rgb;
        ConvertToI420(currFrame, b, paddedWidth, paddedHeight, 0, ct);
        if (pending)
        {
            OutputPtsUs = previousPts;
            double duration = ptsUs - (double)previousPts;
            if (duration <= 0 || duration > 4 * nominalUs || IsCut(previous, rgb))
            {
                exposure.Finish(a, mixed, ct);
                alh?.Reset();
            }
            else
            {
                double ratio = Math.Min(1, nominalUs / duration);
                float[] times = ratio >= .999 ? phases : exposure.Phases(phases.Length, ratio);
                if (alh != null) alh.Sample(a, b, times, samples);
                else if (rifePair != null)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] left = padded ? paddedPrevious! : previous;
                    rifePair(left, currFrame, paddedWidth, paddedHeight, times, samples);
                }
                else
                {
                    byte[] left = padded ? paddedPrevious! : previous;
                    for (int i = 0; i < times.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        rife!(left, currFrame, times[i], prediction);
                        ConvertToI420(prediction, samples, paddedWidth, paddedHeight, i * size, ct);
                    }
                }
                if (!exposure.Accumulate(a, b, mixed, samples, times.Length, ct, ratio)) alh?.Reset();
            }
            ApplyDelta(ct);
        }
        (a, b) = (b, a);
        if (padded) (paddedPrevious, paddedCurrent) = (paddedCurrent, paddedPrevious);
        Buffer.BlockCopy(rgb, 0, previous, 0, rawLength);
        previousPts = ptsUs;
        pending = true;
        return ready;
    }

    public bool Flush(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!pending) return false;
        OutputPtsUs = previousPts;
        exposure.Finish(a, mixed, ct);
        ApplyDelta(ct);
        pending = false;
        alh?.Reset();
        return true;
    }

    public void Dispose() => alh?.Dispose();

    // 以 clamp-to-edge 将 (width, height) RGB24 补齐到偶数 (paddedWidth, paddedHeight)。
    private static unsafe void PadToEven(byte[] src, byte[] dst, int width, int height, int paddedWidth, int paddedHeight)
    {
        int srcStride = width * 3;
        int dstStride = paddedWidth * 3;
        bool padX = paddedWidth > width;
        fixed (byte* sBase = src, dBase = dst)
        {
            for (int y = 0; y < height; y++)
            {
                byte* sp = sBase + (long)y * srcStride;
                byte* dp = dBase + (long)y * dstStride;
                Buffer.MemoryCopy(sp, dp, dstStride, srcStride);
                if (padX)
                {
                    dp[srcStride] = sp[srcStride - 3];
                    dp[srcStride + 1] = sp[srcStride - 2];
                    dp[srcStride + 2] = sp[srcStride - 1];
                }
            }
            if (paddedHeight > height)
            {
                byte* lastSrcRow = dBase + (long)(height - 1) * dstStride;
                byte* padDstRow = dBase + (long)height * dstStride;
                Buffer.MemoryCopy(lastSrcRow, padDstRow, dstStride, dstStride);
            }
        }
    }

    // Reject abrupt luma or colour changes, including equal-luma chromatic cuts.
    private bool IsCut(byte[] left, byte[] right)
    {
        int dr = 0, dg = 0, db = 0, diff = 0, count = 0;
        int stable = 0, brighter = 0, darker = 0;
        int dx = Math.Max(1, width / 96), dy = Math.Max(1, height / 54);
        for (int y = dy / 2; y < height; y += dy)
        for (int x = dx / 2; x < width; x += dx)
        {
            int yi = y * paddedWidth + x, p = (y * width + x) * 3;
            int delta = b[yi] - a[yi];
            int magnitude = Math.Abs(delta);
            diff += magnitude;
            if (magnitude <= 6) stable++;
            else if (delta >= 144) brighter++;
            else if (delta <= -144) darker++;
            dr += left[p] - right[p];
            dg += left[p + 1] - right[p + 1];
            db += left[p + 2] - right[p + 2];
            count++;
        }
        if (diff >= 64 * count || Math.Abs(dr) + Math.Abs(dg) + Math.Abs(db) >= 150 * count)
            return true;

        // 窗口弹出、关闭或跳位时，静止桌面会稀释整帧均差。亮暗点总数只能
        // 筛出候选，栅栏、细线平移也会改变同样多的像素，需再确认成片的同向突变。
        return count >= 64 && stable * 5 >= count * 3
            && ((brighter + darker) * 6 >= count || Math.Abs(brighter - darker) * 16 >= count)
            && HasAbruptRegion();
    }

    private bool HasAbruptRegion()
    {
        // 只复查候选帧对。每格分层取样，逐行错开横坐标，避免再与第一轮的
        // 固定步长同步。要求相邻格各有至少 3/4 的样本向同一方向跳变。
        const int columns = 16, rows = 12, side = 8;
        Span<int> above = stackalloc int[columns];
        above.Clear();
        for (int ty = 0; ty < rows; ty++)
        {
            int left = 0;
            for (int tx = 0; tx < columns; tx++)
            {
                int lighter = 0, darker = 0;
                for (int j = 0; j < side; j++)
                {
                    int y = ((ty * side + j) * 2 + 1) * height / (rows * side * 2);
                    int offset = (j * 3) % side;
                    for (int i = 0; i < side; i++)
                    {
                        int x = ((tx * side + i) * side + offset) * width / (columns * side * side);
                        int p = y * paddedWidth + x;
                        int change = b[p] - a[p];
                        if (change >= 144) lighter++;
                        else if (change <= -144) darker++;
                    }
                }
                const int dense = side * side * 3 / 4;
                int sign = lighter >= dense ? 1 : darker >= dense ? -1 : 0;
                if (sign != 0 && (sign == left || sign == above[tx])) return true;
                above[tx] = left = sign;
            }
        }
        return false;
    }

    private static byte Clamp(int v) => (byte)Math.Clamp(v, 0, 255);

    private static ParallelOptions GetParallelOptions(int workers, CancellationToken ct) =>
        ct.CanBeCanceled
            ? new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }
            : UncancellableParallelOptions[workers - 1];

    // Full-range working planes shared by both exposure engines. Decode and encode
    // still use the video's original colour plan. Chroma is averaged over each 2x2.
    public static unsafe void ConvertToI420(byte[] rgb, byte[] dst, int width, int height, int offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (width < 2 || height < 2 || ((width | height) & 1) != 0 || offset < 0 ||
            (long)width * height > rgb.Length / 3 || (long)width * height * 3 / 2 > dst.Length - offset ||
            ReferenceEquals(rgb, dst))
            throw new ArgumentException("运动模糊 RGB 或 I420 缓冲区无效");
        int area = width * height;
        int pairRows = height >> 1;
        int workers = WorkerCount(width, height);
        fixed (byte* srcPtr = rgb, dstPtr = dst)
        {
            nint rgbBase = (nint)srcPtr, dstBase = (nint)dstPtr;
            if (workers == 1)
            {
                ConvertToI420Rows(rgbBase, dstBase, offset, width, area, 0, pairRows, ct);
            }
            else
            {
                int chunk = (pairRows + workers - 1) / workers;
                Parallel.For(0, workers, GetParallelOptions(workers, ct), w =>
                {
                    int r0 = w * chunk;
                    int r1 = Math.Min(pairRows, r0 + chunk);
                    if (r0 < r1) ConvertToI420Rows(rgbBase, dstBase, offset, width, area, r0, r1, ct);
                });
            }
        }
    }

    private static unsafe void ConvertToI420Rows(nint rgbBase, nint dstBase, int offset,
        int width, int area, int startPairRow, int endPairRow, CancellationToken ct)
    {
        int rgbStride = width * 3;
        int halfWidth = width >> 1;
        byte* srcRoot = (byte*)rgbBase;
        byte* yRoot = (byte*)dstBase + offset;
        byte* uRoot = yRoot + area;
        byte* vRoot = uRoot + (area >> 2);
        for (int pr = startPairRow; pr < endPairRow; pr++)
        {
            ct.ThrowIfCancellationRequested();
            int y = pr << 1;
            byte* sp0 = srcRoot + (long)y * rgbStride;
            byte* sp1 = sp0 + rgbStride;
            byte* yp0 = yRoot + (long)y * width;
            byte* yp1 = yp0 + width;
            byte* up = uRoot + (long)pr * halfWidth;
            byte* vp = vRoot + (long)pr * halfWidth;
            for (int cx = 0; cx < halfWidth; cx++, sp0 += 6, sp1 += 6, yp0 += 2, yp1 += 2, up++, vp++)
            {
                int r0 = sp0[0], g0 = sp0[1], b0 = sp0[2];
                int r1 = sp0[3], g1 = sp0[4], b1 = sp0[5];
                int r2 = sp1[0], g2 = sp1[1], b2 = sp1[2];
                int r3 = sp1[3], g3 = sp1[4], b3 = sp1[5];
                yp0[0] = (byte)((77 * r0 + 150 * g0 + 29 * b0 + 128) >> 8);
                yp0[1] = (byte)((77 * r1 + 150 * g1 + 29 * b1 + 128) >> 8);
                yp1[0] = (byte)((77 * r2 + 150 * g2 + 29 * b2 + 128) >> 8);
                yp1[1] = (byte)((77 * r3 + 150 * g3 + 29 * b3 + 128) >> 8);
                int r = r0 + r1 + r2 + r3, g = g0 + g1 + g2 + g3, b = b0 + b1 + b2 + b3;
                *up = Clamp(128 + ((-43 * r - 85 * g + 128 * b + 512) >> 10));
                *vp = Clamp(128 + ((128 * r - 107 * g - 21 * b + 512) >> 10));
            }
        }
    }

    // Add only the exposure difference to the original RGB. A zero delta is
    // bit-exact, even at saturated edges where a 4:2:0 round trip would be lossy.
    private unsafe void ApplyDelta(CancellationToken ct)
    {
        OutputChanged = !a.AsSpan().SequenceEqual(mixed);
        if (!OutputChanged)
        {
            previous.CopyTo(Output, 0);
            return;
        }
        int pairRows = paddedHeight >> 1;
        int anyValidDelta = padded ? 0 : 1;
        fixed (byte* aPtr = a, mPtr = mixed, pPtr = previous, oPtr = Output)
        {
            nint aBase = (nint)aPtr, mBase = (nint)mPtr, pBase = (nint)pPtr, oBase = (nint)oPtr;
            if (workers == 1)
            {
                if (ApplyDeltaRows(aBase, mBase, pBase, oBase, 0, pairRows, ct))
                    anyValidDelta = 1;
            }
            else
            {
                int chunk = (pairRows + workers - 1) / workers;
                Parallel.For(0, workers, GetParallelOptions(workers, ct), w =>
                {
                    int r0 = w * chunk;
                    int r1 = Math.Min(pairRows, r0 + chunk);
                    if (r0 < r1 && ApplyDeltaRows(aBase, mBase, pBase, oBase, r0, r1, ct))
                        Volatile.Write(ref anyValidDelta, 1);
                });
            }
        }
        // 奇数尺寸若仅补边哑像素 Y 变化而有效区未变，不标记为已改变，避免无谓重编码。
        if (padded) OutputChanged = anyValidDelta != 0;
    }

    private unsafe bool ApplyDeltaRows(nint aBase, nint mBase, nint pBase, nint oBase,
        int startPairRow, int endPairRow, CancellationToken ct)
    {
        int halfPaddedW = paddedWidth >> 1;
        int pairWidth = width & ~1;
        int pairCols = pairWidth >> 1;
        bool oddWidth = (width & 1) != 0;
        int rgbStride = width * 3;
        byte* aRoot = (byte*)aBase;
        byte* mRoot = (byte*)mBase;
        byte* pRoot = (byte*)pBase;
        byte* oRoot = (byte*)oBase;
        byte* aURoot = aRoot + area;
        byte* aVRoot = aURoot + (area >> 2);
        byte* mURoot = mRoot + area;
        byte* mVRoot = mURoot + (area >> 2);
        bool changed = false;

        for (int pr = startPairRow; pr < endPairRow; pr++)
        {
            ct.ThrowIfCancellationRequested();
            int y = pr << 1;
            bool hasBottom = y + 1 < height;
            long yOff = (long)y * paddedWidth;
            long uvOff = (long)pr * halfPaddedW;
            byte* aY0 = aRoot + yOff;
            byte* mY0 = mRoot + yOff;
            byte* aY1 = aY0 + paddedWidth;
            byte* mY1 = mY0 + paddedWidth;
            byte* aU = aURoot + uvOff;
            byte* mU = mURoot + uvOff;
            byte* aV = aVRoot + uvOff;
            byte* mV = mVRoot + uvOff;
            byte* pRgb0 = pRoot + (long)y * rgbStride;
            byte* oRgb0 = oRoot + (long)y * rgbStride;

            bool same = padded
                ? new ReadOnlySpan<byte>(aY0, width).SequenceEqual(new ReadOnlySpan<byte>(mY0, width)) &&
                  (!hasBottom || new ReadOnlySpan<byte>(aY1, width).SequenceEqual(new ReadOnlySpan<byte>(mY1, width))) &&
                  new ReadOnlySpan<byte>(aU, halfPaddedW).SequenceEqual(new ReadOnlySpan<byte>(mU, halfPaddedW)) &&
                  new ReadOnlySpan<byte>(aV, halfPaddedW).SequenceEqual(new ReadOnlySpan<byte>(mV, halfPaddedW))
                : new ReadOnlySpan<byte>(aY0, paddedWidth << 1).SequenceEqual(new ReadOnlySpan<byte>(mY0, paddedWidth << 1)) &&
                  new ReadOnlySpan<byte>(aU, halfPaddedW).SequenceEqual(new ReadOnlySpan<byte>(mU, halfPaddedW)) &&
                  new ReadOnlySpan<byte>(aV, halfPaddedW).SequenceEqual(new ReadOnlySpan<byte>(mV, halfPaddedW));

            if (same)
            {
                long bytes = hasBottom ? (long)rgbStride << 1 : rgbStride;
                Buffer.MemoryCopy(pRgb0, oRgb0, bytes, bytes);
                continue;
            }
            changed = true;
            byte* pRgb1 = pRgb0 + rgbStride;
            byte* oRgb1 = oRgb0 + rgbStride;
            if (hasBottom)
            {
                for (int cx = 0; cx < pairCols; cx++, aY0 += 2, mY0 += 2, aY1 += 2, mY1 += 2,
                     pRgb0 += 6, oRgb0 += 6, pRgb1 += 6, oRgb1 += 6)
                {
                    int du = mU[cx] - aU[cx], dv = mV[cx] - aV[cx];
                    int red = (359 * dv + 128) >> 8;
                    int green = (-88 * du - 183 * dv + 128) >> 8;
                    int blue = (454 * du + 128) >> 8;
                    int dy0 = mY0[0] - aY0[0];
                    oRgb0[0] = Clamp(pRgb0[0] + dy0 + red);
                    oRgb0[1] = Clamp(pRgb0[1] + dy0 + green);
                    oRgb0[2] = Clamp(pRgb0[2] + dy0 + blue);
                    int dy1 = mY0[1] - aY0[1];
                    oRgb0[3] = Clamp(pRgb0[3] + dy1 + red);
                    oRgb0[4] = Clamp(pRgb0[4] + dy1 + green);
                    oRgb0[5] = Clamp(pRgb0[5] + dy1 + blue);
                    int dy2 = mY1[0] - aY1[0];
                    oRgb1[0] = Clamp(pRgb1[0] + dy2 + red);
                    oRgb1[1] = Clamp(pRgb1[1] + dy2 + green);
                    oRgb1[2] = Clamp(pRgb1[2] + dy2 + blue);
                    int dy3 = mY1[1] - aY1[1];
                    oRgb1[3] = Clamp(pRgb1[3] + dy3 + red);
                    oRgb1[4] = Clamp(pRgb1[4] + dy3 + green);
                    oRgb1[5] = Clamp(pRgb1[5] + dy3 + blue);
                }
                if (oddWidth)
                {
                    int du = mU[pairCols] - aU[pairCols], dv = mV[pairCols] - aV[pairCols];
                    int red = (359 * dv + 128) >> 8;
                    int green = (-88 * du - 183 * dv + 128) >> 8;
                    int blue = (454 * du + 128) >> 8;
                    int dy0 = mY0[0] - aY0[0];
                    oRgb0[0] = Clamp(pRgb0[0] + dy0 + red);
                    oRgb0[1] = Clamp(pRgb0[1] + dy0 + green);
                    oRgb0[2] = Clamp(pRgb0[2] + dy0 + blue);
                    int dy2 = mY1[0] - aY1[0];
                    oRgb1[0] = Clamp(pRgb1[0] + dy2 + red);
                    oRgb1[1] = Clamp(pRgb1[1] + dy2 + green);
                    oRgb1[2] = Clamp(pRgb1[2] + dy2 + blue);
                }
            }
            else
            {
                // 仅在奇数高的最后一行进入此分支，不触碰超出 height 的行。
                for (int cx = 0; cx < pairCols; cx++, aY0 += 2, mY0 += 2, pRgb0 += 6, oRgb0 += 6)
                {
                    int du = mU[cx] - aU[cx], dv = mV[cx] - aV[cx];
                    int red = (359 * dv + 128) >> 8;
                    int green = (-88 * du - 183 * dv + 128) >> 8;
                    int blue = (454 * du + 128) >> 8;
                    int dy0 = mY0[0] - aY0[0];
                    oRgb0[0] = Clamp(pRgb0[0] + dy0 + red);
                    oRgb0[1] = Clamp(pRgb0[1] + dy0 + green);
                    oRgb0[2] = Clamp(pRgb0[2] + dy0 + blue);
                    int dy1 = mY0[1] - aY0[1];
                    oRgb0[3] = Clamp(pRgb0[3] + dy1 + red);
                    oRgb0[4] = Clamp(pRgb0[4] + dy1 + green);
                    oRgb0[5] = Clamp(pRgb0[5] + dy1 + blue);
                }
                if (oddWidth)
                {
                    int du = mU[pairCols] - aU[pairCols], dv = mV[pairCols] - aV[pairCols];
                    int red = (359 * dv + 128) >> 8;
                    int green = (-88 * du - 183 * dv + 128) >> 8;
                    int blue = (454 * du + 128) >> 8;
                    int dy0 = mY0[0] - aY0[0];
                    oRgb0[0] = Clamp(pRgb0[0] + dy0 + red);
                    oRgb0[1] = Clamp(pRgb0[1] + dy0 + green);
                    oRgb0[2] = Clamp(pRgb0[2] + dy0 + blue);
                }
            }
        }
        return changed;
    }
}
