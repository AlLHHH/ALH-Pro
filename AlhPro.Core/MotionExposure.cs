#nullable enable
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace AlhPro.Core;

public enum BlurDirection { Forward, Backward, Both }

public readonly record struct MotionBlurSettings
{
    // Only used for new settings and reset. An explicit rate, including zero, wins.
    public const int DefaultRate = 55;

    public bool HighQuality { get; }
    public int Rate { get; }
    public int Blend { get; }
    public BlurDirection Direction { get; }
    public int StaticProtection { get; }
    public int GhostSuppression { get; }
    public int Sampling { get; }
    public bool Active => Rate > 0 && Blend > 0;
    public bool Forward => Direction != BlurDirection.Backward;
    public bool Backward => Direction != BlurDirection.Forward;
    public MotionBlurSettings(int algorithm, int rate, int blend, int direction)
        : this(algorithm, rate, blend, direction, 50, 60, 0) { }

    public MotionBlurSettings(int algorithm, int rate, int blend, int direction,
        int staticProtection, int ghostSuppression, int sampling)
    {
        HighQuality = algorithm == 1;
        Rate = Math.Clamp(rate, 0, 100);
        Blend = Math.Clamp(blend, 0, 100);
        Direction = direction is 0 or 1 ? (BlurDirection)direction : BlurDirection.Both;
        StaticProtection = Math.Clamp(staticProtection, 0, 100);
        GhostSuppression = Math.Clamp(ghostSuppression, 0, 100);
        Sampling = sampling is 1 or 2 ? sampling : 0;
    }

    public string BasicDescription =>
        $"{(HighQuality ? "高质量 RIFE" : "快速 ALH Frame")}，模糊率 {Rate}%，融合效果 {Blend}%，" +
        (Direction switch { BlurDirection.Forward => "向前", BlurDirection.Backward => "向后", _ => "前后双向" });

    public override string ToString() =>
        $"{BasicDescription}，静态保护 {StaticProtection}%，重影抑制 {GhostSuppression}%，采样 " +
        (Sampling switch { 1 => "轻量", 2 => "精细", _ => "标准" });
}

// A pair contributes the opening half of B's exposure and the closing half
// of A's. Retain only B's contribution, never an already blurred image.
internal sealed class MotionExposure
{
    private readonly MotionBlurSettings settings;
    private readonly int width, height, size, workers;
    private readonly byte[] past;
    private bool hasPast;
    private readonly int weight, staticStrength, ghostStrength;
    private const int Scale = 4096;

    internal MotionExposure(int width, int height, MotionBlurSettings settings)
    {
        if (width < 2 || height < 2 || ((width | height) & 1) != 0)
            throw new ArgumentException("运动模糊需要宽高均为偶数的视频");
        this.width = width;
        this.height = height;
        this.settings = settings;
        size = checked(width * height * 3 / 2);
        // Leave CPU headroom for decode/encode. Do not schedule tiny jobs
        // or allocate additional scanlines for small or narrow images.
        workers = width < 32 || height < 32 ? 1 :
            Math.Clamp(Math.Min(Environment.ProcessorCount - 1, width * height / (320 * 240)), 1, 4);
        past = settings.Backward ? new byte[size] : Array.Empty<byte>();
        weight = (settings.Blend * Scale + 50) / 100;
        if (settings.Direction == BlurDirection.Both) weight /= 2;
        staticStrength = (settings.StaticProtection * 256 + 50) / 100;
        // Ease in strong corrections for unreliable phases; 0 is the original integration.
        int ghost = settings.GhostSuppression;
        ghostStrength = (ghost * (200 - ghost) * 256 + 5000) / 10000;
    }

    // Preserve the half-shutter preset. Above it, progressively expose up to
    // one neighbouring frame on EACH side, without extrapolating through cuts.
    private double Reach(double intervalRatio)
    {
        double rate = settings.Rate * .01 * Math.Clamp(intervalRatio, 0, 1);
        if (settings.Direction != BlurDirection.Both) return rate;
        double extra = Math.Max(0, rate - .5);
        return .5 * rate + 2 * extra * extra;
    }

    // A single-sided shutter already spans the whole pair at 100%. Shift
    // some exposure towards the far end instead of sampling beyond it.
    private double Tap(double t, double reach)
    {
        if (settings.Direction != BlurDirection.Both && reach > .5)
            t += (reach - .5) * t * (1 - t);
        return t * reach;
    }

    internal float[] Phases(int capacity, double intervalRatio)
    {
        int sides = settings.Direction == BlurDirection.Both ? 2 : 1;
        int count = Math.Min(capacity / sides, sides == 2 ? 4 : 7);
        if (count < 1) throw new InvalidOperationException("运动模糊采样容量不足");
        var times = new float[count * sides];
        // If the shutters overlap, both integrations share the same ordered
        // midpoint samples. Never ask the flow kernel to produce duplicates.
        double reach = Math.Min(Reach(intervalRatio), 1.0 / sides);
        for (int i = 0; i < count; i++)
        {
            float t = (float)Tap((i + .5) / count, reach);
            if (settings.Forward) times[i] = t;
            if (settings.Backward) times[times.Length - 1 - i] = 1 - t;
        }
        return times;
    }

    // Close a shot with the part that belongs to it. Never mix a cut,
    // seek gap, or last frame with the next shot.
    internal void Finish(byte[] current, byte[] output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (hasPast)
        {
            int invW = Scale - weight;
            for (int i = 0; i < size; i++)
                output[i] = (byte)((current[i] * invW + past[i] * weight + Scale / 2) >> 12);
        }
        else current.AsSpan(0, size).CopyTo(output);
        hasPast = false;
    }

    private const int Left = 1, Right = 2, Up = 4, Down = 8;
    private const int Horizontal = 16, Vertical = 32;
    private const int ClampDark = 64, ClampLight = 128, Texture = 256;

    // In moving texture two unrelated endpoints may have almost identical
    // values. Freezing just those pixels leaves dotted outlines. Require
    // motion on at least three sides, with a ramp instead of a hard switch.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int MotionSupport(byte* a, byte* b, int i, int stride)
    {
        int l = AbsDiff(a[i - 1], b[i - 1]), r = AbsDiff(a[i + 1], b[i + 1]);
        int u = AbsDiff(a[i - stride], b[i - stride]), d = AbsDiff(a[i + stride], b[i + stride]);
        // The two middle differences in either order. Ignore the strongest
        // outlier and allow one neighbour to match by coincidence.
        int m = Math.Max(Math.Min(l, r), Math.Min(u, d));
        int n = Math.Min(Math.Max(l, r), Math.Max(u, d));
        int support = Math.Min(2 * Math.Min(m, n) - 3, Math.Max(m, n));
        if (support <= 3) return 0;
        // Keep fixed diagonal strokes even with motion on both sides.
        int ai = a[i], bi = b[i];
        int j0 = i - stride - 1, j1 = i + stride + 1;
        if (AbsDiff(a[j0], b[j0]) <= 3 && AbsDiff(a[j0], ai) <= 8 && AbsDiff(b[j0], bi) <= 8 &&
            AbsDiff(a[j1], b[j1]) <= 3 && AbsDiff(a[j1], ai) <= 8 && AbsDiff(b[j1], bi) <= 8)
            return 0;
        int j2 = i - stride + 1, j3 = i + stride - 1;
        if (AbsDiff(a[j2], b[j2]) <= 3 && AbsDiff(a[j2], ai) <= 8 && AbsDiff(b[j2], bi) <= 8 &&
            AbsDiff(a[j3], b[j3]) <= 3 && AbsDiff(a[j3], ai) <= 8 && AbsDiff(b[j3], bi) <= 8)
            return 0;
        return support;
    }

    // Two moving surfaces may happen to have the same colour at an
    // endpoint. Require motion in this plane too, not just in the luma
    // cell. Keep a stationary stroke even beside a moving subject.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool MovingPatch(byte* a, byte* b, int i, int stride, bool wide)
    {
        int s4 = stride << 2;
        if (AbsDiff(a[i - 4], b[i - 4]) <= 5 && AbsDiff(a[i + 4], b[i + 4]) <= 5 &&
            AbsDiff(a[i - s4], b[i - s4]) <= 5 && AbsDiff(a[i + s4], b[i + s4]) <= 5)
        {
            // Fast pans can overlap a whole lock of hair, not just a
            // single dot. Look farther only in a dense moving region.
            if (!wide) return false;
            int s12 = stride * 12;
            if (AbsDiff(a[i - 12], b[i - 12]) <= 5 && AbsDiff(a[i + 12], b[i + 12]) <= 5 &&
                AbsDiff(a[i - s12], b[i - s12]) <= 5 && AbsDiff(a[i + s12], b[i + s12]) <= 5)
                return false;
        }
        int ai = a[i], bi = b[i];
        bool Edge(int j) => AbsDiff(a[j], ai) > 10 && AbsDiff(b[j], bi) > 10;
        if (!Edge(i - 1) && !Edge(i + 1) && !Edge(i - stride) && !Edge(i + stride)) return true;
        bool Fixed(int j) => AbsDiff(a[j], b[j]) <= 5 && AbsDiff(a[j], ai) <= 8 && AbsDiff(b[j], bi) <= 8;
        if (Fixed(i - 1) && Fixed(i + 1)) return false;
        if (Fixed(i - stride) && Fixed(i + stride)) return false;
        int d1 = stride - 1, d2 = stride + 1;
        if (Fixed(i - d1) && Fixed(i + d1)) return false;
        if (Fixed(i - d2) && Fixed(i + d2)) return false;
        return true;
    }

    // A thin moving line can pass through a pixel with identical endpoints.
    // Admit it only if the old and new positions straddle this pixel and
    // both expose the same background. Never unlock a stationary region
    // based on the flow estimate alone.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int CrossingPtr(byte* a, byte* b, int i, int step, int bg)
    {
        int l = i - step, r = i + step;
        int al = a[l], ar = a[r], bl = b[l], br = b[r];
        if (Math.Abs(bl - bg) <= 6 && Math.Abs(ar - bg) <= 6 && Math.Abs(al - br) <= 12)
            return (al + br + 1) >> 1;
        if (Math.Abs(al - bg) <= 6 && Math.Abs(br - bg) <= 6 && Math.Abs(bl - ar) <= 12)
            return (bl + ar + 1) >> 1;
        return bg;
    }

    // Feather phase quantization only within the same moving edge. A
    // neighbour must agree in BOTH original frames, including chroma planes.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int TapValuePtr(byte* sp, int lo, int hi, int stride, int mask)
    {
        int v = *sp;
        if ((uint)(v - lo) > (uint)(hi - lo))
        {
            if ((mask & (v < lo ? ClampDark : ClampLight)) != 0)
            {
                // Borrow only from the same edge at the same time. Otherwise
                // a one-pixel ghost can turn into a visible line at lo/hi.
                int total = 0, n = 0;
                if ((mask & Left) != 0) { int u = sp[-1]; if (u >= lo && u <= hi) { total += u; n++; } }
                if ((mask & Right) != 0) { int u = sp[1]; if (u >= lo && u <= hi) { total += u; n++; } }
                if ((mask & Up) != 0) { int u = sp[-stride]; if (u >= lo && u <= hi) { total += u; n++; } }
                if ((mask & Down) != 0) { int u = sp[stride]; if (u >= lo && u <= hi) { total += u; n++; } }
                return n > 0 ? (total + (n >> 1)) / n : (v < lo ? lo : hi);
            }
            if ((mask & Texture) != 0)
            {
                // A real texture can cross the endpoints' intensity interval
                // on a diagonal. Use the same phase, not a blurred neighbour.
                int l = sp[-1], r = sp[1], u = sp[-stride], d = sp[stride];
                if (v < lo)
                    return Math.Max(v, Math.Min(lo, Math.Min(Math.Min(l, r), Math.Min(u, d))));
                return Math.Min(v, Math.Max(hi, Math.Max(Math.Max(l, r), Math.Max(u, d))));
            }
            // A real contour can be darker than both endpoints. Retain it
            // when it continues on both sides in the same temporal slice.
            int spread = 255;
            if ((mask & Horizontal) != 0)
                spread = Math.Max(Math.Abs(sp[-1] - v), Math.Abs(sp[1] - v));
            if ((mask & Vertical) != 0)
                spread = Math.Min(spread, Math.Max(Math.Abs(sp[-stride] - v), Math.Abs(sp[stride] - v)));
            // Fade the correction in to avoid flicker around the threshold.
            if (spread <= 16) return v;
            int clamped = v < lo ? lo : hi;
            if (spread < 48)
                return v + (clamped - v) * (spread - 16) / 32;
            v = clamped;
        }
        if ((mask & (Left | Right | Up | Down)) == 0) return v;
        int sum = v << 3;
        if ((mask & Left) != 0) sum += Math.Clamp((int)sp[-1], lo, hi) - v;
        if ((mask & Right) != 0) sum += Math.Clamp((int)sp[1], lo, hi) - v;
        if ((mask & Up) != 0) sum += Math.Clamp((int)sp[-stride], lo, hi) - v;
        if ((mask & Down) != 0) sum += Math.Clamp((int)sp[stride], lo, hi) - v;
        return (sum + 4) >> 3;
    }

    // A failed warp can erase a rotating subject across a large area without
    // producing a flat frame. Per-pixel halo guards cannot catch that case.
    // Check both central samples symmetrically, on a sparse luma grid.
    private static bool LostSubject(byte[] a, byte[] b, byte[] samples, int area, int left, int right)
    {
        if (area < 1024) return false;
        int step = (area / 8192) | 1;
        long n = 0, change = 0, sumA = 0, sumB = 0, sqA = 0, sqB = 0;
        for (int i = step / 2; i < area; i += step)
        {
            int x = a[i], y = b[i];
            change += Math.Abs(x - y);
            sumA += x; sqA += x*x;
            sumB += y; sqB += y*y;
            n++;
        }
        if (change < 12*n) return false;
        long variance = Math.Min(sqA*n - sumA*sumA, sqB*n - sumB*sumB);
        if (variance < 16*16*n*n) return false;

        // Require a mean outside BOTH originals and a large contrast loss.
        // A normal fade between endpoints or a softened edge alone is valid.
        int Drift(int offset)
        {
            long sum = 0, sq = 0;
            for (int i = step / 2; i < area; i += step)
            {
                // Static pixels are protected during integration. A bad warp
                // over a fixed subtitle must not cancel valid object motion.
                int v = Math.Abs(a[i] - b[i]) <= 3
                    ? (a[i] + b[i] + 1) >> 1 : samples[offset+i];
                sum += v; sq += v*v;
            }
            if ((sq*n - sum*sum)*3 >= variance*2) return 0;
            if (sum > Math.Max(sumA, sumB) + 4*n) return 1;
            if (sum < Math.Min(sumA, sumB) - 4*n) return -1;
            return 0;
        }
        int drift = Drift(left);
        return drift != 0 && (left == right || drift == Drift(right));
    }

    // Evaluate the native warp before integrating it. On a failed match,
    // especially at an occlusion, ALH can invent tiny corners in both
    // middle phases. A moving straight edge by itself is not a corner.
    private const int Cell = 32;
    private readonly record struct Confidence(int Motion, int Risk, int Mismatch);
    private struct FragTotals
    {
        public long Change, SourceA, SourceB, MidA, MidB, Total, Unmatched, Activity, Drift;
    }
    private Confidence[]? confidence;
    private FragTotals[]? fragTotals;
    private byte[]? scanMotion;
    private ushort[]? scanRisk;
    private ushort[]? scanMismatch;

    // A large same-position difference can be a perfectly good pan. Check
    // how much of a sparse 6x6 patch survives translation in the other real
    // frame. This only estimates reliability, it never resamples the image.
    private unsafe int MatchError(byte* from, byte* to, int x, int y)
    {
        const int span = 26;
        int w = width, h = height;
        int maxTx = w - span, maxTy = h - span;
        int left = Math.Min(x + 4, maxTx), top = Math.Min(y + 4, maxTy);
        int origin = top * w + left;
        // 预提取 6x6 采样点，避免在最多 49 次候选偏移搜索中反复跨行读取源帧。
        byte* fp = from + origin;
        int s1 = w * 5, s2 = w * 10, s3 = w * 15, s4 = w * 20, s5 = w * 25;
        int f00 = fp[0], f01 = fp[5], f02 = fp[10], f03 = fp[15], f04 = fp[20], f05 = fp[25];
        int f10 = fp[s1], f11 = fp[s1 + 5], f12 = fp[s1 + 10], f13 = fp[s1 + 15], f14 = fp[s1 + 20], f15 = fp[s1 + 25];
        int f20 = fp[s2], f21 = fp[s2 + 5], f22 = fp[s2 + 10], f23 = fp[s2 + 15], f24 = fp[s2 + 20], f25 = fp[s2 + 25];
        int f30 = fp[s3], f31 = fp[s3 + 5], f32 = fp[s3 + 10], f33 = fp[s3 + 15], f34 = fp[s3 + 20], f35 = fp[s3 + 25];
        int f40 = fp[s4], f41 = fp[s4 + 5], f42 = fp[s4 + 10], f43 = fp[s4 + 15], f44 = fp[s4 + 20], f45 = fp[s4 + 25];
        int f50 = fp[s5], f51 = fp[s5 + 5], f52 = fp[s5 + 10], f53 = fp[s5 + 15], f54 = fp[s5 + 20], f55 = fp[s5 + 25];

        byte* t0 = to + origin;
        int best =
            AbsDiff(f00, t0[0]) + AbsDiff(f01, t0[5]) + AbsDiff(f02, t0[10]) + AbsDiff(f03, t0[15]) + AbsDiff(f04, t0[20]) + AbsDiff(f05, t0[25]) +
            AbsDiff(f10, t0[s1]) + AbsDiff(f11, t0[s1 + 5]) + AbsDiff(f12, t0[s1 + 10]) + AbsDiff(f13, t0[s1 + 15]) + AbsDiff(f14, t0[s1 + 20]) + AbsDiff(f15, t0[s1 + 25]) +
            AbsDiff(f20, t0[s2]) + AbsDiff(f21, t0[s2 + 5]) + AbsDiff(f22, t0[s2 + 10]) + AbsDiff(f23, t0[s2 + 15]) + AbsDiff(f24, t0[s2 + 20]) + AbsDiff(f25, t0[s2 + 25]) +
            AbsDiff(f30, t0[s3]) + AbsDiff(f31, t0[s3 + 5]) + AbsDiff(f32, t0[s3 + 10]) + AbsDiff(f33, t0[s3 + 15]) + AbsDiff(f34, t0[s3 + 20]) + AbsDiff(f35, t0[s3 + 25]) +
            AbsDiff(f40, t0[s4]) + AbsDiff(f41, t0[s4 + 5]) + AbsDiff(f42, t0[s4 + 10]) + AbsDiff(f43, t0[s4 + 15]) + AbsDiff(f44, t0[s4 + 20]) + AbsDiff(f45, t0[s4 + 25]) +
            AbsDiff(f50, t0[s5]) + AbsDiff(f51, t0[s5 + 5]) + AbsDiff(f52, t0[s5 + 10]) + AbsDiff(f53, t0[s5 + 15]) + AbsDiff(f54, t0[s5 + 20]) + AbsDiff(f55, t0[s5 + 25]);
        int bx = left, by = top;
        int initial = Math.Max(w, h) >= 640 ? 32 : 16;
        for (int step = initial; step > 0 && best > 36 * 3; step >>= 1)
        {
            int cx = bx, cy = by;
            for (int dy = -step; dy <= step; dy += step)
            {
                int ty = cy + dy;
                if ((uint)ty > (uint)maxTy) continue;
                byte* rowBase = to + ty * w;
                for (int dx = -step; dx <= step; dx += step)
                {
                    if ((dx | dy) == 0) continue;
                    int tx = cx + dx;
                    if ((uint)tx > (uint)maxTx) continue;
                    byte* tp = rowBase + tx;
                    int sum = AbsDiff(f00, tp[0]) + AbsDiff(f01, tp[5]) + AbsDiff(f02, tp[10]) + AbsDiff(f03, tp[15]) + AbsDiff(f04, tp[20]) + AbsDiff(f05, tp[25]);
                    if (sum >= best) continue;
                    tp += s1;
                    sum += AbsDiff(f10, tp[0]) + AbsDiff(f11, tp[5]) + AbsDiff(f12, tp[10]) + AbsDiff(f13, tp[15]) + AbsDiff(f14, tp[20]) + AbsDiff(f15, tp[25]);
                    if (sum >= best) continue;
                    tp += s1;
                    sum += AbsDiff(f20, tp[0]) + AbsDiff(f21, tp[5]) + AbsDiff(f22, tp[10]) + AbsDiff(f23, tp[15]) + AbsDiff(f24, tp[20]) + AbsDiff(f25, tp[25]);
                    if (sum >= best) continue;
                    tp += s1;
                    sum += AbsDiff(f30, tp[0]) + AbsDiff(f31, tp[5]) + AbsDiff(f32, tp[10]) + AbsDiff(f33, tp[15]) + AbsDiff(f34, tp[20]) + AbsDiff(f35, tp[25]);
                    if (sum >= best) continue;
                    tp += s1;
                    sum += AbsDiff(f40, tp[0]) + AbsDiff(f41, tp[5]) + AbsDiff(f42, tp[10]) + AbsDiff(f43, tp[15]) + AbsDiff(f44, tp[20]) + AbsDiff(f45, tp[25]);
                    if (sum >= best) continue;
                    tp += s1;
                    sum += AbsDiff(f50, tp[0]) + AbsDiff(f51, tp[5]) + AbsDiff(f52, tp[10]) + AbsDiff(f53, tp[15]) + AbsDiff(f54, tp[20]) + AbsDiff(f55, tp[25]);
                    if (sum < best) { best = sum; bx = tx; by = ty; }
                }
            }
        }
        return best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AbsDiff(int x, int y)
    {
        int d = x - y;
        int m = d >> 31;
        return (d ^ m) - m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int CornerPtr(byte* plane, int i, int w2)
    {
        int v = plane[i] << 1;
        int h = AbsDiff(v, plane[i - 2] + plane[i + 2]);
        int d = AbsDiff(v, plane[i - w2] + plane[i + w2]);
        int c = h < d ? h : d;
        return c > 20 ? c - 20 : 0;
    }

    private unsafe void IsFragmentedRows(byte[] a, byte[] b, byte[] samples, int count,
        int left, int right, int cols, int rowStart, int rowEnd, Confidence[] grid,
        CancellationToken token, ref FragTotals totals)
    {
        int w = width, h = height, w2 = w << 1;
        int last = (count - 1) * size;
        bool forwardOn = settings.Forward, backwardOn = settings.Backward;
        int sides = settings.Direction == BlurDirection.Both ? 2 : 1;
        bool sameMiddle = left == right;
        bool checkGhost = ghostStrength != 0;

        fixed (byte* pA = a, pB = b, pS = samples)
        {
            byte* pSL = pS + left, pSR = pS + right, pSLast = pS + last;
            for (int row = rowStart; row < rowEnd; row++)
            {
                token.ThrowIfCancellationRequested();
                int yStart = row * Cell + 2;
                int bottom = Math.Min(h - 2, (row + 1) * Cell);
                if (yStart >= bottom) continue; // 本行所有 cell 均 n == 0，稍后按原顺序回填。
                int rowGrid = row * cols;
                for (int col = 0; col < cols; col++)
                {
                    int xStart = col * Cell + 2;
                    int end = Math.Min(w - 2, (col + 1) * Cell);
                    if (xStart >= end) continue; // 最右侧窄格 n == 0，稍后按原顺序回填。

                    int n = 0, delta = 0, moving = 0, residual = 0, low = 255, high = -255;
                    int ca = 0, cb = 0, cl = 0, cr = 0;
                    int rowDrift = 0;
                    for (int y = yStart; y < bottom; y += 3)
                    {
                        int rowOff = y * w;
                        for (int x = xStart; x < end; x += 3)
                        {
                            int i = rowOff + x;
                            int av = pA[i], bv = pB[i];
                            int raw = av - bv;
                            int diff = raw < 0 ? -raw : raw;
                            n++;
                            delta += diff;
                            rowDrift += raw;
                            if (raw < low) low = raw;
                            if (raw > high) high = raw;
                            if (diff > 5) moving += diff < 29 ? diff - 5 : 24;
                            // Only compare phases at the open end of each shutter.
                            // The far end of a one-sided shutter need not resemble B.
                            if (forwardOn) residual += AbsDiff(pS[i], av);
                            if (backwardOn) residual += AbsDiff(pSLast[i], bv);
                            ca += CornerPtr(pA, i, w2);
                            cb += CornerPtr(pB, i, w2);
                            int cMid = CornerPtr(pSL, i, w2);
                            cl += cMid;
                            cr += sameMiddle ? cMid : CornerPtr(pSR, i, w2);
                        }
                    }

                    totals.Change += delta;
                    totals.Drift += rowDrift;
                    totals.SourceA += ca;
                    totals.SourceB += cb;
                    totals.MidA += cl;
                    totals.MidB += cr;
                    totals.Total += n;

                    // Uniform brightness ramps do not move texture.
                    int variation = Math.Max(0, high - low - 8);
                    int miss = residual / (n * sides);
                    int motion = Math.Clamp(Math.Min(moving * 2 / n - 5, variation), 0, 12);
                    int excess = Math.Min(cl, cr) - Math.Max(ca, cb);
                    int damage = Math.Clamp(excess * 100 / n - 20, 0, 256);
                    int risk = Math.Clamp((Math.Min(miss, variation) - 8) * 8 + damage, 0, 256);
                    int mismatch = 0;
                    int average = delta / n;
                    if (checkGhost && average > 6 && variation > 0)
                    {
                        // A flat background may match in one direction during a
                        // reveal. Check both, and discount small relative errors
                        // around a rapidly moving, high-contrast silhouette.
                        int e1 = MatchError(pA, pB, col * Cell, row * Cell);
                        int satError = Math.Max(22, (320 * (average + 6) + 1023) >> 10);
                        if (e1 + 36 >= satError * 72)
                        {
                            mismatch = 256;
                        }
                        else
                        {
                            int e2 = MatchError(pB, pA, col * Cell, row * Cell);
                            int error = (e1 + e2 + 36) / 72;
                            mismatch = Math.Clamp(Math.Min((error - 6) * 16, error * 1024 / (average + 6) - 64), 0, 256);
                        }
                        int importance = Math.Min(average - 6, 48);
                        totals.Unmatched += importance * mismatch;
                        totals.Activity += importance;
                    }
                    grid[rowGrid + col] = new(motion, risk, mismatch);
                }
            }
        }
    }

    private bool IsFragmented(byte[] a, byte[] b, byte[] samples, int count,
        int left, int right, CancellationToken token, out int transition)
    {
        int cols = (width + Cell - 1) / Cell, rows = (height + Cell - 1) / Cell;
        var grid = confidence ??= new Confidence[cols * rows];
        if (scanMotion == null)
        {
            scanMotion = new byte[width * workers];
            scanRisk = new ushort[width * workers];
            scanMismatch = new ushort[width * workers];
        }
        FragTotals totals = default;
        if (workers == 1 || rows < 2)
        {
            IsFragmentedRows(a, b, samples, count, left, right, cols, 0, rows, grid, token, ref totals);
        }
        else
        {
            int tasks = Math.Min(workers, rows);
            var perWorker = fragTotals ??= new FragTotals[workers];
            Array.Clear(perWorker, 0, tasks);
            Parallel.For(0, tasks, new ParallelOptions
            {
                MaxDegreeOfParallelism = tasks,
                CancellationToken = token
            }, worker =>
            {
                int r0 = worker * rows / tasks;
                int r1 = (worker + 1) * rows / tasks;
                IsFragmentedRows(a, b, samples, count, left, right, cols, r0, r1, grid, token, ref perWorker[worker]);
            });
            for (int w = 0; w < tasks; w++)
            {
                ref readonly var t = ref perWorker[w];
                totals.Change += t.Change;
                totals.SourceA += t.SourceA;
                totals.SourceB += t.SourceB;
                totals.MidA += t.MidA;
                totals.MidB += t.MidB;
                totals.Total += t.Total;
                totals.Unmatched += t.Unmatched;
                totals.Activity += t.Activity;
                totals.Drift += t.Drift;
            }
        }

        // 部分尾格（如宽度/高度为 34、36、66 等）宽度或高度不足采样模板，按原顺序从左侧或上方回填。
        bool narrowLastCol = (cols - 1) * Cell + 2 >= Math.Min(width - 2, cols * Cell);
        bool shortLastRow = (rows - 1) * Cell + 2 >= Math.Min(height - 2, rows * Cell);
        if (narrowLastCol)
        {
            int col = cols - 1;
            int validRows = shortLastRow ? rows - 1 : rows;
            for (int row = 0; row < validRows; row++)
                grid[row * cols + col] = grid[row * cols + col - 1];
        }
        if (shortLastRow)
        {
            int row = rows - 1;
            int rowGrid = row * cols;
            for (int col = 0; col < cols; col++)
            {
                bool emptyX = narrowLastCol && col == cols - 1;
                if (emptyX) grid[rowGrid + col] = grid[rowGrid + col - 1];
                else grid[rowGrid + col] = grid[rowGrid + col - cols];
            }
        }

        // Edits on a common background can be well below the cut threshold.
        // Require both widespread failed matches and a shift in brightness.
        // This is a soft prior; each side still keeps its own source pixels.
        transition = totals.Activity == 0 ? 0 : (int)Math.Clamp(Math.Min(
            (totals.Unmatched / totals.Activity - 144) * 6,
            Math.Min((totals.Change - totals.Total * 12) * 24 / totals.Total,
                Math.Abs(totals.Drift) * 96 / totals.Total)), 0, 256);
        // A hard edit on a common background can escape the video cut
        // detector. Require widespread change AND new detail in BOTH
        // middle samples. Do not reject a pan or an ordinary dissolve.
        return totals.Change > totals.Total * 24 &&
            Math.Min(totals.MidA, totals.MidB) * 100 > Math.Max(totals.SourceA, totals.SourceB) * 115 + totals.Total * 4;
    }

    // Interpolate between cell centres. Y and the subsampled U/V planes
    // share the same confidence field, with no per-frame scratch images.
    private void FillScan(int y, int divisor, Span<byte> sMotion, Span<ushort> sRisk, Span<ushort> sMismatch,
        out bool allMotionLe3, out bool allMotionGe8, out bool anyRisk)
    {
        int cols = (width + Cell - 1) / Cell;
        int rows = (height + Cell - 1) / Cell;
        int stride = width / divisor;
        var grid = confidence!;
        int top = (y / Cell) * cols, bottom = Math.Min(top + cols, (rows - 1) * cols);
        int fy = y % Cell, invFy = Cell - fy;

        var ga = grid[top]; var gb = grid[bottom];
        int lM = ga.Motion * invFy + gb.Motion * fy;
        int lR = ga.Risk * invFy + gb.Risk * fy;
        int lMm = ga.Mismatch * invFy + gb.Mismatch * fy;

        allMotionLe3 = true;
        allMotionGe8 = true;
        anyRisk = false;
        int maxCol = cols - 1;
        for (int c = 0, x = 0; x < stride; c++)
        {
            int rc = c < maxCol ? c : maxCol;
            ga = grid[top + rc]; gb = grid[bottom + rc];
            int rM = ga.Motion * invFy + gb.Motion * fy;
            int rR = ga.Risk * invFy + gb.Risk * fy;
            int rMm = ga.Mismatch * invFy + gb.Mismatch * fy;

            int end = Math.Min(width, c * Cell + Cell / 2);
            int endX = Math.Min(stride, (end + divisor - 1) / divisor);
            if (x < endX)
            {
                if (lM == rM && lR == rR && lMm == rMm)
                {
                    byte m = (byte)((lM * Cell + 512) >> 10);
                    ushort r = (ushort)((lR * Cell + 512) >> 10);
                    ushort mm = (ushort)((lMm * Cell + 512) >> 10);
                    sMotion.Slice(x, endX - x).Fill(m);
                    sRisk.Slice(x, endX - x).Fill(r);
                    sMismatch.Slice(x, endX - x).Fill(mm);
                    if (m > 3) allMotionLe3 = false;
                    if (m < 8) allMotionGe8 = false;
                    if (r > 0) anyRisk = true;
                    x = endX;
                }
                else
                {
                    int fx = x * divisor - c * Cell + Cell / 2;
                    for (; x < endX; x++, fx += divisor)
                    {
                        int invFx = Cell - fx;
                        byte m = (byte)((lM * invFx + rM * fx + 512) >> 10);
                        ushort r = (ushort)((lR * invFx + rR * fx + 512) >> 10);
                        ushort mm = (ushort)((lMm * invFx + rMm * fx + 512) >> 10);
                        sMotion[x] = m;
                        sRisk[x] = r;
                        sMismatch[x] = mm;
                        if (m > 3) allMotionLe3 = false;
                        if (m < 8) allMotionGe8 = false;
                        if (r > 0) anyRisk = true;
                    }
                }
            }
            lM = rM; lR = rR; lMm = rMm;
        }
    }

    // Under uncertain flow move exposure towards the current real frame,
    // never towards the other face of the occlusion.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Anchor(int mean, int source, int nearest, int second, int risk)
    {
        int local = (source + (nearest << 1) + second + 2) >> 2;
        return (mean * (256 - risk) + local * risk + 128) >> 8;
    }

    // A caption or a fine stroke can fluctuate by several levels in a
    // compressed source. Require a persistent edge of the same polarity,
    // so a chance colour match inside moving texture does not punch holes.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private unsafe int StaticWeightPtr(byte* a, byte* b, int i, int col, int stride,
        bool interior, bool hasTop, bool hasBot, int change)
    {
        int ai = a[i], bi = b[i];
        int edge = 0;
        if (col > 0)
        {
            int da = ai - a[i - 1], db = bi - b[i - 1];
            edge = Math.Max(edge, Math.Max(Math.Min(da, db), Math.Min(-da, -db)));
        }
        if (col + 1 < stride)
        {
            int da = ai - a[i + 1], db = bi - b[i + 1];
            edge = Math.Max(edge, Math.Max(Math.Min(da, db), Math.Min(-da, -db)));
        }
        if (interior || hasTop)
        {
            int da = ai - a[i - stride], db = bi - b[i - stride];
            edge = Math.Max(edge, Math.Max(Math.Min(da, db), Math.Min(-da, -db)));
        }
        if (interior || hasBot)
        {
            int da = ai - a[i + stride], db = bi - b[i + stride];
            edge = Math.Max(edge, Math.Max(Math.Min(da, db), Math.Min(-da, -db)));
        }
        // Cover the entire original noise ramp, then taper off by 24 levels.
        int stability = Math.Clamp(Math.Min((24 - change) * 4 / 3, edge - 8), 0, 16);
        return (staticStrength * stability + 8) >> 4;
    }

    // Constrain only this side of the shutter to its own real endpoint.
    // A bad early phase can lie *inside* the two source values (e.g. a
    // revealed background). Allow the expected time-dependent change first.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Constrain(int mean, int source, int nearest, int middle, int lo, int hi,
        int expected, int sensitivity, int risk, int still)
    {
        if (mean == source) return source;
        int keep = 256 - still;
        if (ghostStrength != 0)
        {
            if (risk < sensitivity)
            {
                int miss = AbsDiff(nearest, source) - expected;
                int outside = Math.Max(lo - mean, mean - hi);
                // A single bad middle tap may be hidden by a plausible mean.
                // Give a passing outline more latitude than a sustained halo.
                int pulse = Math.Max(lo - middle, middle - hi);
                int suspect = Math.Clamp(Math.Max(Math.Max(outside - 6, miss - 12), pulse - 24) * 6, 0, 256);
                risk = Math.Max(risk, (suspect * sensitivity) >> 8);
            }
            int reject = (ghostStrength * risk + 128) >> 8;
            keep = (keep * (256 - reject) + 128) >> 8;
        }
        return (source * (256 - keep) + mean * keep + 128) >> 8;
    }

    // All samples are borrowed from the same native call in time order.
    // Consume all samples before the renderer reuses its buffers.
    // A false return closes this exposure and invalidates native flow history.
    internal bool Accumulate(byte[] a, byte[] b, byte[] output, byte[] samples, int count,
        CancellationToken token, double intervalRatio = 1)
    {
        int sides = settings.Direction == BlurDirection.Both ? 2 : 1;
        if (count < sides || count % sides != 0 || samples.Length < checked(size * count))
            throw new ArgumentException("运动模糊采样不完整");
        int n = count / sides;
        // For a long exposure, integrate full bins plus the fractional bin at
        // the shutter edge. Both halves can use the same sum at full reach.
        int coverage = sides == 2 ? (int)Math.Round(Reach(intervalRatio) * count * 256) : 0;
        coverage = Math.Max(n * 256, coverage);
        int area = width * height;
        int middleLeft = (count - 1) / 2 * size, middleRight = count / 2 * size;
        int nearestTime = (int)Math.Round(256 * Tap(.5 / n, Math.Min(Reach(intervalRatio), 1.0 / sides)));
        int transition = 0;
        token.ThrowIfCancellationRequested();
        bool measure = width >= 32 && height >= 32 && count >= 2;
        if (LostSubject(a, b, samples, area, middleLeft, middleRight) ||
            (measure && IsFragmented(a, b, samples, count, middleLeft, middleRight, token, out transition)))
        {
            // Keep valid exposure from the previous pair and clear the next
            // one, just as for an invalid luma plane in MotionBlurRenderer.
            Finish(a, output, token);
            return false;
        }
        var pair = new Pair(a, b, output, samples, count, coverage, nearestTime, transition, measure, token);
        if (workers == 1) IntegrateRows(pair, 0);
        else IntegrateParallel(pair);
        hasPast = settings.Backward;
        return true;
    }

    private readonly record struct Pair(byte[] A, byte[] B, byte[] Output, byte[] Samples,
        int Count, int Coverage, int NearestTime, int Transition, bool Measure, CancellationToken Token);

    // Keep the delegate and scheduling allocations off the serial path.
    // The confidence grid is now read-only. Each pixel reads and replaces
    // only its own past value, and hasPast changes after all lanes join.
    private void IntegrateParallel(Pair pair)
    {
        Parallel.For(0, workers, new ParallelOptions
        {
            MaxDegreeOfParallelism = workers,
            CancellationToken = pair.Token
        }, worker => IntegrateRows(pair, worker));
    }

    private void IntegrateRows(in Pair pair, int worker)
    {
        // Interleave bands to distribute motion concentrated at the centre
        // or bottom of the frame. Neighbour reads use the full plane bounds.
        const int band = 16;
        bool measure = pair.Measure;
        var sm = measure ? scanMotion.AsSpan(worker * width, width) : default;
        var sr = measure ? scanRisk.AsSpan(worker * width, width) : default;
        var smm = measure ? scanMismatch.AsSpan(worker * width, width) : default;

        // 亮度平面（divisor = 1）
        int yRows = height, yStride = width;
        int lastScanY = -1;
        bool allLe3 = true, allGe8 = false, anyRisk = false;
        for (int first = worker * band; first < yRows; first += workers * band)
        {
            int last = Math.Min(first + band, yRows);
            for (int row = first; row < last; row++)
            {
                pair.Token.ThrowIfCancellationRequested();
                if (measure)
                {
                    int cy = row > Cell / 2 ? row - Cell / 2 : 0;
                    if (cy != lastScanY)
                    {
                        FillScan(cy, 1, sm, sr, smm, out allLe3, out allGe8, out anyRisk);
                        lastScanY = cy;
                    }
                }
                IntegrateRow(pair, sm, sr, smm, allLe3, allGe8, anyRisk, row, yRows, yStride, row * yStride);
            }
        }

        // 色度平面 U/V（divisor = 2）共享完全相同的置信度扫描线，同一行只插值一次。
        int cStart = yRows * yStride;
        int cRows = height >> 1, cStride = width >> 1;
        int cSize = cRows * cStride;
        int vStart = cStart + cSize;
        lastScanY = -1;
        allLe3 = true;
        allGe8 = false;
        anyRisk = false;
        for (int first = worker * band; first < cRows; first += workers * band)
        {
            int last = Math.Min(first + band, cRows);
            for (int row = first; row < last; row++)
            {
                pair.Token.ThrowIfCancellationRequested();
                if (measure)
                {
                    int cy = row * 2 > Cell / 2 ? row * 2 - Cell / 2 : 0;
                    if (cy != lastScanY)
                    {
                        FillScan(cy, 2, sm, sr, smm, out allLe3, out allGe8, out anyRisk);
                        lastScanY = cy;
                    }
                }
                int rowOff = row * cStride;
                IntegrateRow(pair, sm, sr, smm, allLe3, allGe8, anyRisk, row, cRows, cStride, cStart + rowOff);
                pair.Token.ThrowIfCancellationRequested();
                IntegrateRow(pair, sm, sr, smm, allLe3, allGe8, anyRisk, row, cRows, cStride, vStart + rowOff);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<int> LoadU8AsI32(byte* p) =>
        Avx2.ConvertToVector256Int32(Vector128.CreateScalar(*(ulong*)p).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Store8Bytes(byte* p, Vector256<int> v)
    {
        var s = Avx2.PackSignedSaturate(v, v);
        var packed = Avx2.Permute4x64(s.AsInt64(), 0b_11_10_10_00).AsInt16();
        *(ulong*)p = Sse2.PackUnsignedSaturate(packed.GetLower(), packed.GetLower()).AsUInt64().ToScalar();
    }

    // 对任意 coverage ∈ [1, 3584] 和非负 numerator <= 256 * coverage + coverage/2，
    // ((ulong)numerator * invCov32) >> 32 严格等于 numerator / coverage。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> DivByCov8(Vector256<int> num, Vector256<uint> invCov32)
    {
        var even = Avx2.ShiftRightLogical(Avx2.Multiply(num.AsUInt32(), invCov32), 32).AsInt32();
        var oddNum = Avx2.ShiftRightLogical(num.AsUInt64(), 32).AsUInt32();
        var odd = Avx2.Multiply(oddNum, invCov32).AsInt32();
        return Avx2.Blend(even, odd, 0b_10_10_10_10);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DivByCov(int num, int coverage, uint invCov32) =>
        coverage <= 3584 ? (int)(((ulong)(uint)num * invCov32) >> 32) : num / coverage;

    private unsafe void IntegrateRow(in Pair pair, ReadOnlySpan<byte> sm, ReadOnlySpan<ushort> sr,
        ReadOnlySpan<ushort> smm, bool allMotionLe3, bool allMotionGe8, bool anyRisk,
        int row, int rows, int stride, int offset)
    {
        var (a, b, output, samples, count, coverage, nearestTime, transition, measure, _) = pair;
        int bins = coverage >> 8, fraction = coverage & 255;
        int halfCoverage = coverage >> 1;
        uint invCov32 = coverage <= 3584 ? (uint)(((1UL << 32) + (uint)coverage - 1) / (uint)coverage) : 0;
        bool forwardOn = settings.Forward, backwardOn = settings.Backward;
        bool both = settings.Direction == BlurDirection.Both;
        bool shared = both && bins == count;
        int localSize = size;
        int middleLeft = ((count - 1) >> 1) * localSize;
        int middleRight = (count >> 1) * localSize;
        bool sameMiddle = middleLeft == middleRight;
        int lastSampleOff = (count - 1) * localSize;
        bool usePast = hasPast;
        int w = weight;
        int invW = Scale - w;
        int inv2W = Scale - (w << 1);
        int sStrength = staticStrength, gStrength = ghostStrength;
        bool anyProtect = (sStrength | gStrength) != 0;
        bool hasStatic = sStrength != 0;
        bool hasGhost = gStrength != 0;

        bool hasTop = row > 0;
        bool hasBot = row < rows - 1;
        bool interior = hasTop && hasBot;
        bool yFar = row >= 4 && row < rows - 4;
        bool yWide = row >= 12 && row < rows - 12;
        bool fastCov = fraction == 0;
        bool canDirect8 = Avx2.IsSupported && measure && count >= 2 && coverage <= 3584;

        fixed (byte* pA = a, pB = b, pOut = output, pS = samples, pPast = past, pSm = sm)
        fixed (ushort* pSr = sr, pSmm = smm)
        {
            byte* pML = pS + middleLeft;
            byte* pMR = pS + middleRight;
            byte* pLast = pS + lastSampleOff;
            Vector256<byte> v3b = Vector256.Create((byte)3);
            Vector128<byte> v12b = Vector128.Create((byte)12);
            Vector256<int> vZero = Vector256<int>.Zero;
            Vector256<int> v6 = Vector256.Create(6);
            Vector256<int> v8 = Vector256.Create(8);
            Vector256<int> v11 = Vector256.Create(11);
            Vector256<int> v12 = Vector256.Create(12);
            Vector256<int> v16 = Vector256.Create(16);
            Vector256<int> v24 = Vector256.Create(24);
            Vector256<int> v128 = Vector256.Create(128);
            Vector256<int> v256 = Vector256.Create(256);
            Vector256<int> v684 = Vector256.Create(684);
            Vector256<int> vW = Vector256.Create(w);
            Vector256<int> vInvW = Vector256.Create(invW);
            Vector256<int> vInv2W = Vector256.Create(inv2W);
            Vector256<int> vHalf = Vector256.Create(Scale / 2);
            Vector256<int> vFrac = Vector256.Create(fraction);
            Vector256<int> vHalfCov = Vector256.Create(halfCoverage);
            Vector256<uint> vInvCov32 = Vector256.Create(invCov32);
            Vector256<int> vNearestTime = Vector256.Create(nearestTime);
            Vector256<int> vTrans = Vector256.Create(transition);
            Vector256<int> vStaticStrength = Vector256.Create(sStrength);
            Vector256<int> vGhostStrength = Vector256.Create(gStrength);
            int* effArr = stackalloc int[8];

            for (int col = 0, i = offset; col < stride;)
            {
                // AVX2 批量处理连续 32 个低变化静态像素（先做单像素廉价守卫，避免运动区白跑加载）。
                if (Avx2.IsSupported && col + 32 <= stride &&
                    (allMotionLe3 || (!measure && AbsDiff(pA[i], pB[i]) <= 3) ||
                     (measure && pSm[col] <= 3 && AbsDiff(pA[i], pB[i]) <= 3)))
                {
                    bool motionOk = !measure || allMotionLe3;
                    if (!motionOk)
                    {
                        var vm = Avx.LoadVector256(pSm + col);
                        var overM = Avx2.SubtractSaturate(vm, v3b);
                        motionOk = Avx.TestZ(overM, overM);
                    }
                    if (motionOk)
                    {
                        var va = Avx.LoadVector256(pA + i);
                        var vb = Avx.LoadVector256(pB + i);
                        var dab = Avx2.Or(Avx2.SubtractSaturate(va, vb), Avx2.SubtractSaturate(vb, va));
                        var over = Avx2.SubtractSaturate(dab, v3b);
                        if (Avx.TestZ(over, over))
                        {
                            var vml = Avx.LoadVector256(pML + i);
                            var dml = Avx2.Or(Avx2.SubtractSaturate(vml, va), Avx2.SubtractSaturate(va, vml));
                            var vmr = sameMiddle ? vml : Avx.LoadVector256(pMR + i);
                            var dmr = Avx2.Or(Avx2.SubtractSaturate(vmr, vb), Avx2.SubtractSaturate(vb, vmr));
                            var o2 = Avx2.SubtractSaturate(Avx2.Max(dml, dmr), v3b);
                            if (Avx.TestZ(o2, o2))
                            {
                                if (!usePast)
                                {
                                    Avx.Store(pOut + i, va);
                                }
                                else if (w == 2048)
                                {
                                    Avx.Store(pOut + i, Avx2.Average(va, Avx.LoadVector256(pPast + i)));
                                }
                                else if (w == 4096)
                                {
                                    Avx.Store(pOut + i, Avx.LoadVector256(pPast + i));
                                }
                                else
                                {
                                    var vp = Avx.LoadVector256(pPast + i);
                                    var loA = va.GetLower();
                                    var hiA = va.GetUpper();
                                    var loP = vp.GetLower();
                                    var hiP = vp.GetUpper();

                                    var r0 = Avx2.ShiftRightLogical(
                                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(loA), vInvW),
                                            Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(loP), vW)), vHalf), 12);
                                    var r1 = Avx2.ShiftRightLogical(
                                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(loA, 8)), vInvW),
                                            Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(loP, 8)), vW)), vHalf), 12);
                                    var r2 = Avx2.ShiftRightLogical(
                                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(hiA), vInvW),
                                            Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(hiP), vW)), vHalf), 12);
                                    var r3 = Avx2.ShiftRightLogical(
                                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(hiA, 8)), vInvW),
                                            Avx2.MultiplyLow(Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(hiP, 8)), vW)), vHalf), 12);

                                    var p01 = Avx2.Permute4x64(Avx2.PackSignedSaturate(r0, r1).AsInt64(), 0b_11_01_10_00).AsInt16();
                                    var p23 = Avx2.Permute4x64(Avx2.PackSignedSaturate(r2, r3).AsInt64(), 0b_11_01_10_00).AsInt16();
                                    var res = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p01, p23).AsInt64(), 0b_11_01_10_00).AsByte();
                                    Avx.Store(pOut + i, res);
                                }
                                if (backwardOn) Avx.Store(pPast + i, vb);
                                col += 32;
                                i += 32;
                                continue;
                            }
                        }
                    }
                }

                // AVX2 8-lane 批量处理密集运动 direct 像素（无需 TapValue，逐位等价）。
                if (canDirect8 && col + 8 <= stride && (allMotionGe8 || pSm[col] >= 8))
                {
                    var vMot = LoadU8AsI32(pSm + col);
                    if (allMotionGe8 || Avx.TestZ(Avx2.CompareGreaterThan(v8, vMot), Avx2.CompareGreaterThan(v8, vMot)))
                    {
                        var va8 = Vector128.CreateScalar(*(ulong*)(pA + i)).AsByte();
                        var vb8 = Vector128.CreateScalar(*(ulong*)(pB + i)).AsByte();
                        var vFirst8 = Vector128.CreateScalar(*(ulong*)(pS + i)).AsByte();
                        var vLast8 = Vector128.CreateScalar(*(ulong*)(pLast + i)).AsByte();
                        var vLo8 = Sse2.Min(va8, vb8);
                        var vHi8 = Sse2.Max(va8, vb8);
                        var darkCand = Sse2.SubtractSaturate(Sse2.SubtractSaturate(vLo8, v12b), Sse2.Max(vFirst8, vLast8));
                        var lightCand = Sse2.SubtractSaturate(Sse2.SubtractSaturate(Sse2.Min(vFirst8, vLast8), v12b), vHi8);
                        var anyCand = Sse2.Or(darkCand, lightCand);
                        bool clampOk = anyCand.AsUInt64().ToScalar() == 0;
                        if (!clampOk)
                        {
                            // 在 moving 模式下，只有两端点与中间相位均相差 <= 12 的持续离群值才可能触发 ClampDark/ClampLight。
                            var vml8 = Vector128.CreateScalar(*(ulong*)(pML + i)).AsByte();
                            var vmr8 = sameMiddle ? vml8 : Vector128.CreateScalar(*(ulong*)(pMR + i)).AsByte();
                            var dFL = Sse2.Or(Sse2.SubtractSaturate(vFirst8, vLast8), Sse2.SubtractSaturate(vLast8, vFirst8));
                            var dFM = Sse2.Or(Sse2.SubtractSaturate(vFirst8, vml8), Sse2.SubtractSaturate(vml8, vFirst8));
                            var dLM = Sse2.Or(Sse2.SubtractSaturate(vLast8, vmr8), Sse2.SubtractSaturate(vmr8, vLast8));
                            var maxD = Sse2.Max(dFL, Sse2.Max(dFM, dLM));
                            var persist = Sse2.CompareEqual(Sse2.SubtractSaturate(maxD, v12b), Vector128<byte>.Zero);
                            clampOk = Sse2.And(anyCand, persist).AsUInt64().ToScalar() == 0;
                        }
                        if (clampOk)
                        {
                            var va = Avx2.ConvertToVector256Int32(va8);
                            var vb = Avx2.ConvertToVector256Int32(vb8);
                            var vLo = Avx2.ConvertToVector256Int32(vLo8);
                            var vHi = Avx2.ConvertToVector256Int32(vHi8);
                            var vChange = Avx2.Subtract(vHi, vLo);
                            int lt11Mask = Avx.MoveMask(Avx2.CompareGreaterThan(v11, vChange).AsSingle());
                            int lt24Mask = hasStatic && anyProtect
                                ? Avx.MoveMask(Avx2.CompareGreaterThan(v24, vChange).AsSingle()) : 0;

                            bool boundaryStatic = lt24Mask != 0 && (!interior || col == 0 || col + 8 >= stride);
                            if (!boundaryStatic)
                            {
                                bool hasCrossing = false;
                                var vEffChange = vChange;
                                if (lt11Mask != 0)
                                {
                                    Avx.Store(effArr, vChange);
                                    int m = lt11Mask;
                                    while (m != 0)
                                    {
                                        int lane = BitOperations.TrailingZeroCount(m);
                                        m &= m - 1;
                                        int cIdx = col + lane;
                                        int ch = effArr[lane];
                                        int sup = 0;
                                        if (yFar && cIdx >= 4 && cIdx < stride - 4 &&
                                            MovingPatch(pA, pB, i + lane, stride, yWide && cIdx >= 12 && cIdx < stride - 12))
                                            sup = pSm[cIdx];
                                        if (ch <= 3 && sup <= 3)
                                        {
                                            hasCrossing = true;
                                            break;
                                        }
                                        if (sup > ch) effArr[lane] = sup;
                                    }
                                    if (!hasCrossing) vEffChange = Avx.LoadVector256(effArr);
                                }

                                if (!hasCrossing)
                                {
                                    var vFirst = Avx2.ConvertToVector256Int32(vFirst8);
                                    var vLast = Avx2.ConvertToVector256Int32(vLast8);
                                    var vFwd = vZero;
                                    var vBwd = vZero;
                                    var vF0 = vZero;
                                    var vF1 = vZero;
                                    var vB0 = vZero;
                                    var vB1 = vZero;
                                    byte* spF8 = pS + i;
                                    byte* spB8 = pLast + i;

                                    if (forwardOn)
                                    {
                                        vF0 = vFirst;
                                        vFwd = vFirst;
                                        byte* sp = spF8;
                                        if (bins >= 2)
                                        {
                                            sp += localSize;
                                            vF1 = LoadU8AsI32(sp);
                                            vFwd = Avx2.Add(vFwd, vF1);
                                            if (shared)
                                            {
                                                var tv = vF1;
                                                var prevTv = vF0;
                                                for (int k = 2; k < bins; k++)
                                                {
                                                    sp += localSize;
                                                    prevTv = tv;
                                                    tv = LoadU8AsI32(sp);
                                                    vFwd = Avx2.Add(vFwd, tv);
                                                }
                                                vB0 = tv;
                                                vB1 = prevTv;
                                            }
                                            else
                                            {
                                                for (int k = 2; k < bins; k++)
                                                {
                                                    sp += localSize;
                                                    vFwd = Avx2.Add(vFwd, LoadU8AsI32(sp));
                                                }
                                            }
                                        }
                                    }
                                    if (backwardOn && !shared)
                                    {
                                        vB0 = vLast;
                                        vBwd = vLast;
                                        byte* sp = spB8;
                                        if (bins >= 2)
                                        {
                                            sp -= localSize;
                                            vB1 = LoadU8AsI32(sp);
                                            vBwd = Avx2.Add(vBwd, vB1);
                                            for (int k = 2; k < bins; k++)
                                            {
                                                sp -= localSize;
                                                vBwd = Avx2.Add(vBwd, LoadU8AsI32(sp));
                                            }
                                        }
                                    }
                                    if (shared) vBwd = vFwd;

                                    Vector256<int> vAhead, vBehind;
                                    if (fastCov)
                                    {
                                        if (bins == 4)
                                        {
                                            vAhead = Avx2.ShiftRightLogical(Avx2.Add(vFwd, Vector256.Create(2)), 2);
                                            vBehind = shared ? vAhead : Avx2.ShiftRightLogical(Avx2.Add(vBwd, Vector256.Create(2)), 2);
                                        }
                                        else if (bins == 8)
                                        {
                                            vAhead = Avx2.ShiftRightLogical(Avx2.Add(vFwd, Vector256.Create(4)), 3);
                                            vBehind = shared ? vAhead : Avx2.ShiftRightLogical(Avx2.Add(vBwd, Vector256.Create(4)), 3);
                                        }
                                        else
                                        {
                                            var vHalfB = Vector256.Create(bins >> 1);
                                            vAhead = forwardOn ? DivByCov8(Avx2.ShiftLeftLogical(Avx2.Add(vFwd, vHalfB), 8), vInvCov32) : vZero;
                                            vBehind = shared ? vAhead : (backwardOn ? DivByCov8(Avx2.ShiftLeftLogical(Avx2.Add(vBwd, vHalfB), 8), vInvCov32) : vZero);
                                        }
                                    }
                                    else
                                    {
                                        vAhead = forwardOn
                                            ? DivByCov8(Avx2.Add(Avx2.Add(Avx2.ShiftLeftLogical(vFwd, 8), Avx2.MultiplyLow(LoadU8AsI32(spF8 + bins * localSize), vFrac)), vHalfCov), vInvCov32)
                                            : vZero;
                                        vBehind = backwardOn
                                            ? DivByCov8(Avx2.Add(Avx2.Add(Avx2.ShiftLeftLogical(vBwd, 8), Avx2.MultiplyLow(LoadU8AsI32(spB8 - bins * localSize), vFrac)), vHalfCov), vInvCov32)
                                            : vZero;
                                    }

                                    var vCellRisk = anyRisk ? Avx2.ConvertToVector256Int32(Sse2.LoadVector128(pSr + col)) : vZero;
                                    if (anyRisk && bins >= 2 && !Avx.TestZ(vCellRisk, vCellRisk))
                                    {
                                        var vInvRisk = Avx2.Subtract(v256, vCellRisk);
                                        if (forwardOn)
                                        {
                                            var vLocal = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(va, Avx2.ShiftLeftLogical(vF0, 1)), Avx2.Add(vF1, Vector256.Create(2))), 2);
                                            vAhead = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vAhead, vInvRisk), Avx2.MultiplyLow(vLocal, vCellRisk)), v128), 8);
                                        }
                                        if (backwardOn)
                                        {
                                            var vLocal = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(vb, Avx2.ShiftLeftLogical(vB0, 1)), Avx2.Add(vB1, Vector256.Create(2))), 2);
                                            vBehind = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vBehind, vInvRisk), Avx2.MultiplyLow(vLocal, vCellRisk)), v128), 8);
                                        }
                                    }

                                    if (anyProtect)
                                    {
                                        var vBaseKeep = v256;
                                        if (lt24Mask != 0)
                                        {
                                            var vEdge = vZero;
                                            Vector256<int> da, db;
                                            da = Avx2.Subtract(va, LoadU8AsI32(pA + i - 1));
                                            db = Avx2.Subtract(vb, LoadU8AsI32(pB + i - 1));
                                            vEdge = Avx2.Max(vEdge, Avx2.Max(Avx2.Min(da, db), Avx2.Min(Avx2.Subtract(vZero, da), Avx2.Subtract(vZero, db))));
                                            da = Avx2.Subtract(va, LoadU8AsI32(pA + i + 1));
                                            db = Avx2.Subtract(vb, LoadU8AsI32(pB + i + 1));
                                            vEdge = Avx2.Max(vEdge, Avx2.Max(Avx2.Min(da, db), Avx2.Min(Avx2.Subtract(vZero, da), Avx2.Subtract(vZero, db))));
                                            da = Avx2.Subtract(va, LoadU8AsI32(pA + i - stride));
                                            db = Avx2.Subtract(vb, LoadU8AsI32(pB + i - stride));
                                            vEdge = Avx2.Max(vEdge, Avx2.Max(Avx2.Min(da, db), Avx2.Min(Avx2.Subtract(vZero, da), Avx2.Subtract(vZero, db))));
                                            da = Avx2.Subtract(va, LoadU8AsI32(pA + i + stride));
                                            db = Avx2.Subtract(vb, LoadU8AsI32(pB + i + stride));
                                            vEdge = Avx2.Max(vEdge, Avx2.Max(Avx2.Min(da, db), Avx2.Min(Avx2.Subtract(vZero, da), Avx2.Subtract(vZero, db))));
                                            var vRamp = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(Avx2.Subtract(v24, vChange), v684), 9);
                                            var vStab = Avx2.Max(vZero, Avx2.Min(v16, Avx2.Min(vRamp, Avx2.Subtract(vEdge, v8))));
                                            var vStill = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(vStaticStrength, vStab), v8), 4);
                                            vBaseKeep = Avx2.Subtract(v256, vStill);
                                        }

                                        if (hasGhost)
                                        {
                                            var vCellMm = Avx2.ConvertToVector256Int32(Sse2.LoadVector128(pSmm + col));
                                            var vTrust = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(vMot, Avx2.Subtract(v256, vCellMm)), 4);
                                            var vSens = Avx2.Subtract(v256, vTrust);
                                            var vR1 = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(vCellMm, Avx2.Add(v256, vCellRisk)), 10);
                                            var vR2 = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(vTrans, Avx2.Subtract(v256, Avx2.ShiftLeftLogical(Avx2.Max(vZero, Avx2.Subtract(vTrust, v128)), 1))), 8);
                                            var vRisk = Avx2.Max(vR1, vR2);
                                            var vExpected = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(vChange, vNearestTime), v128), 8);

                                            if (forwardOn)
                                            {
                                                var vML = LoadU8AsI32(pML + i);
                                                var vMiss = Avx2.Subtract(Avx2.Abs(Avx2.Subtract(vFirst, va)).AsInt32(), vExpected);
                                                var vOutside = Avx2.Max(Avx2.Subtract(vLo, vAhead), Avx2.Subtract(vAhead, vHi));
                                                var vPulse = Avx2.Max(Avx2.Subtract(vLo, vML), Avx2.Subtract(vML, vHi));
                                                var vMaxS = Avx2.Max(Avx2.Max(Avx2.Subtract(vOutside, v6), Avx2.Subtract(vMiss, v12)), Avx2.Subtract(vPulse, v24));
                                                var vSuspect = Avx2.Max(vZero, Avx2.Min(v256, Avx2.MultiplyLow(vMaxS, v6)));
                                                var vEffRisk = Avx2.Max(vRisk, Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(vSuspect, vSens), 8));
                                                var vReject = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(vGhostStrength, vEffRisk), v128), 8);
                                                var vKeep = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(vBaseKeep, Avx2.Subtract(v256, vReject)), v128), 8);
                                                vAhead = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(va, Avx2.Subtract(v256, vKeep)), Avx2.MultiplyLow(vAhead, vKeep)), v128), 8);
                                            }
                                            if (backwardOn)
                                            {
                                                var vMR = LoadU8AsI32(pMR + i);
                                                var vMiss = Avx2.Subtract(Avx2.Abs(Avx2.Subtract(vLast, vb)).AsInt32(), vExpected);
                                                var vOutside = Avx2.Max(Avx2.Subtract(vLo, vBehind), Avx2.Subtract(vBehind, vHi));
                                                var vPulse = Avx2.Max(Avx2.Subtract(vLo, vMR), Avx2.Subtract(vMR, vHi));
                                                var vMaxS = Avx2.Max(Avx2.Max(Avx2.Subtract(vOutside, v6), Avx2.Subtract(vMiss, v12)), Avx2.Subtract(vPulse, v24));
                                                var vSuspect = Avx2.Max(vZero, Avx2.Min(v256, Avx2.MultiplyLow(vMaxS, v6)));
                                                var vEffRisk = Avx2.Max(vRisk, Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(vSuspect, vSens), 8));
                                                var vReject = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(vGhostStrength, vEffRisk), v128), 8);
                                                var vKeep = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(vBaseKeep, Avx2.Subtract(v256, vReject)), v128), 8);
                                                vBehind = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vb, Avx2.Subtract(v256, vKeep)), Avx2.MultiplyLow(vBehind, vKeep)), v128), 8);
                                            }
                                        }
                                        else
                                        {
                                            var vInvBase = Avx2.Subtract(v256, vBaseKeep);
                                            if (forwardOn)
                                                vAhead = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(va, vInvBase), Avx2.MultiplyLow(vAhead, vBaseKeep)), v128), 8);
                                            if (backwardOn)
                                                vBehind = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(vb, vInvBase), Avx2.MultiplyLow(vBehind, vBaseKeep)), v128), 8);
                                        }
                                    }

                                    var vFp = vAhead;
                                    var vBp = vBehind;
                                    if (lt11Mask != 0)
                                    {
                                        var vEffM3 = Avx2.Max(vZero, Avx2.Min(v8, Avx2.Subtract(vEffChange, Vector256.Create(3))));
                                        var v7 = Vector256.Create(7);
                                        if (forwardOn)
                                        {
                                            var d = Avx2.MultiplyLow(Avx2.Subtract(vAhead, va), vEffM3);
                                            var bias = Avx2.And(Avx2.ShiftRightArithmetic(d, 31), v7);
                                            vFp = Avx2.Add(va, Avx2.ShiftRightArithmetic(Avx2.Add(d, bias), 3));
                                        }
                                        if (backwardOn)
                                        {
                                            var d = Avx2.MultiplyLow(Avx2.Subtract(vBehind, vb), vEffM3);
                                            var bias = Avx2.And(Avx2.ShiftRightArithmetic(d, 31), v7);
                                            vBp = Avx2.Add(vb, Avx2.ShiftRightArithmetic(Avx2.Add(d, bias), 3));
                                        }
                                    }

                                    Vector256<int> vOut;
                                    if (usePast)
                                    {
                                        var vPast = LoadU8AsI32(pPast + i);
                                        vOut = forwardOn
                                            ? Avx2.ShiftRightLogical(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(va, vInv2W), Avx2.MultiplyLow(Avx2.Add(vPast, vFp), vW)), vHalf), 12)
                                            : Avx2.ShiftRightLogical(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(va, vInvW), Avx2.MultiplyLow(vPast, vW)), vHalf), 12);
                                    }
                                    else
                                    {
                                        vOut = forwardOn
                                            ? Avx2.ShiftRightLogical(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(va, vInvW), Avx2.MultiplyLow(vFp, vW)), vHalf), 12)
                                            : va;
                                    }
                                    Store8Bytes(pOut + i, vOut);
                                    if (backwardOn) Store8Bytes(pPast + i, vBp);
                                    col += 8;
                                    i += 8;
                                    continue;
                                }
                            }
                        }
                    }
                }

                int cellMotion = measure ? pSm[col] : 0;
                int cellRisk = measure && anyRisk ? pSr[col] : 0;
                int cellMismatch = measure ? pSmm[col] : 0;

                int x = pA[i], y = pB[i];
                int change = AbsDiff(x, y);
                int ml = pML[i];
                int mr = sameMiddle ? ml : pMR[i];
                if (change <= 3 && cellMotion <= 3 && AbsDiff(ml, x) <= 3 && AbsDiff(mr, y) <= 3)
                {
                    if (usePast) pOut[i] = (byte)((x * invW + pPast[i] * w + Scale / 2) >> 12);
                    else pOut[i] = (byte)x;
                    if (backwardOn) pPast[i] = (byte)y;
                    col++;
                    i++;
                    continue;
                }

                int lo = x < y ? x : y, hi = x > y ? x : y, mask = 0;
                int support = 0;
                bool notEdgeX = col > 0 && col < stride - 1;
                bool moving = measure && (allMotionGe8 || cellMotion >= 8);
                if (!moving && interior && notEdgeX &&
                    (change < 11 || ml < lo || ml > hi || mr < lo || mr > hi) &&
                    (AbsDiff(ml, x) > 3 || AbsDiff(mr, y) > 3))
                {
                    support = MotionSupport(pA, pB, i, stride);
                    if (support > 3) mask |= Texture;
                }
                if (cellMotion > 3 && change < 11 && support < cellMotion && yFar &&
                    col >= 4 && col < stride - 4 &&
                    MovingPatch(pA, pB, i, stride, moving && yWide && col >= 12 && col < stride - 12))
                {
                    support = cellMotion;
                    mask |= Texture;
                }
                bool crossing = change <= 3 && support <= 3;
                if (crossing)
                {
                    // Use the same background estimate in either playback direction.
                    int bg = (x + y + 1) >> 1;
                    int ink = bg;
                    if (AbsDiff(ml, bg) >= 12 || (!sameMiddle && AbsDiff(mr, bg) >= 12))
                    {
                        if (notEdgeX) ink = CrossingPtr(pA, pB, i, 1, bg);
                        if (AbsDiff(ink, bg) < 12 && interior)
                            ink = CrossingPtr(pA, pB, i, stride, bg);
                    }
                    if (AbsDiff(ink, bg) < 12)
                    {
                        if (usePast) pOut[i] = (byte)((x * invW + pPast[i] * w + Scale / 2) >> 12);
                        else pOut[i] = (byte)x;
                        if (backwardOn) pPast[i] = (byte)y;
                        col++;
                        i++;
                        continue;
                    }
                    if (ink < lo) lo = ink;
                    if (ink > hi) hi = ink;
                    support = 11;
                }
                else
                {
                    if (notEdgeX) mask |= Horizontal;
                    if (interior) mask |= Vertical;
                    // A real passing outline can be outside the endpoint range
                    // for a few taps. A displaced edge already present at BOTH
                    // ends of the shutter needs support in the source frames.
                    if (count >= 2)
                    {
                        int first = pS[i], last = pLast[i];
                        bool dark = Math.Max(first, last) < lo - 12;
                        bool light = Math.Min(first, last) > hi + 12;
                        // A real moving contour can cross the interval and
                        // return. Clamp persistent outliers, not that excursion.
                        if ((dark || light) && (!moving || (AbsDiff(first, last) <= 12 &&
                            AbsDiff(first, ml) <= 12 && AbsDiff(last, mr) <= 12)))
                        {
                            if (dark)
                            {
                                int thr = lo - 8;
                                if (!(col > 0 && Math.Min(pA[i - 1], pB[i - 1]) < thr) &&
                                    !(col < stride - 1 && Math.Min(pA[i + 1], pB[i + 1]) < thr) &&
                                    !(hasTop && Math.Min(pA[i - stride], pB[i - stride]) < thr) &&
                                    !(hasBot && Math.Min(pA[i + stride], pB[i + stride]) < thr))
                                    mask |= ClampDark;
                            }
                            else
                            {
                                int thr = hi + 8;
                                if (!(col > 0 && Math.Max(pA[i - 1], pB[i - 1]) > thr) &&
                                    !(col < stride - 1 && Math.Max(pA[i + 1], pB[i + 1]) > thr) &&
                                    !(hasTop && Math.Max(pA[i - stride], pB[i - stride]) > thr) &&
                                    !(hasBot && Math.Max(pA[i + stride], pB[i + stride]) > thr))
                                    mask |= ClampLight;
                            }
                        }
                    }
                    if ((!moving && change >= 40) || (mask & (ClampDark | ClampLight)) != 0)
                    {
                        if (col > 0 && AbsDiff(pA[i - 1], x) <= 8 && AbsDiff(pB[i - 1], y) <= 8) mask |= Left;
                        if (col < stride - 1 && AbsDiff(pA[i + 1], x) <= 8 && AbsDiff(pB[i + 1], y) <= 8) mask |= Right;
                        if (hasTop && AbsDiff(pA[i - stride], x) <= 8 && AbsDiff(pB[i - stride], y) <= 8) mask |= Up;
                        if (hasBot && AbsDiff(pA[i + stride], x) <= 8 && AbsDiff(pB[i + stride], y) <= 8) mask |= Down;
                    }
                }

                // A fast object can traverse the full pixel between exposures.
                // Where motion is dense, keep the trajectory continuous instead
                // of clipping it to each pair of endpoint colours.
                bool direct = moving && !crossing && (mask & (ClampDark | ClampLight)) == 0;
                int forward = 0, backward = 0;
                int f0 = 0, f1 = 0, b0 = 0, b1 = 0;
                byte* spF = pS + i;
                byte* spB = pLast + i;

                if (direct)
                {
                    if (forwardOn)
                    {
                        byte* sp = spF;
                        f0 = *sp;
                        if (bins == 4 && fastCov)
                        {
                            sp += localSize; f1 = *sp;
                            sp += localSize; int f2 = *sp;
                            sp += localSize; int f3 = *sp;
                            forward = f0 + f1 + f2 + f3;
                            if (shared) { b0 = f3; b1 = f2; }
                        }
                        else if (bins == 6 && fastCov)
                        {
                            sp += localSize; f1 = *sp;
                            sp += localSize; int f2 = *sp;
                            sp += localSize; int f3 = *sp;
                            sp += localSize; int f4 = *sp;
                            sp += localSize; int f5 = *sp;
                            forward = f0 + f1 + f2 + f3 + f4 + f5;
                            if (shared) { b0 = f5; b1 = f4; }
                        }
                        else
                        {
                            forward = f0;
                            if (bins >= 2)
                            {
                                sp += localSize; f1 = *sp; forward += f1;
                                for (int k = 2; k < bins; k++)
                                {
                                    sp += localSize;
                                    forward += *sp;
                                }
                            }
                            if (shared && bins >= 2) { b0 = *sp; b1 = *(sp - localSize); }
                        }
                    }
                    if (backwardOn && !shared)
                    {
                        byte* sp = spB;
                        b0 = *sp;
                        backward = b0;
                        if (bins >= 2)
                        {
                            sp -= localSize; b1 = *sp; backward += b1;
                            for (int k = 2; k < bins; k++)
                            {
                                sp -= localSize;
                                backward += *sp;
                            }
                        }
                    }
                    if (shared) backward = forward;
                    if (fastCov)
                    {
                        int halfBins = bins >> 1;
                        forward = bins == 4 ? (forward + 2) >> 2 :
                            bins == 8 ? (forward + 4) >> 3 :
                            DivByCov((forward + halfBins) << 8, coverage, invCov32);
                        backward = shared ? forward :
                            (bins == 4 ? (backward + 2) >> 2 :
                             bins == 8 ? (backward + 4) >> 3 :
                             DivByCov((backward + halfBins) << 8, coverage, invCov32));
                    }
                    else
                    {
                        forward = DivByCov((forward << 8) + spF[bins * localSize] * fraction + halfCoverage, coverage, invCov32);
                        backward = DivByCov((backward << 8) + spB[-bins * localSize] * fraction + halfCoverage, coverage, invCov32);
                    }
                }
                else
                {
                    if (forwardOn)
                    {
                        byte* sp = spF;
                        f0 = TapValuePtr(sp, lo, hi, stride, mask);
                        forward = f0;
                        if (bins >= 2)
                        {
                            sp += localSize; f1 = TapValuePtr(sp, lo, hi, stride, mask); forward += f1;
                            if (shared)
                            {
                                int tv = f1;
                                int prevTv = f0;
                                for (int k = 2; k < bins; k++)
                                {
                                    sp += localSize;
                                    prevTv = tv;
                                    tv = TapValuePtr(sp, lo, hi, stride, mask);
                                    forward += tv;
                                }
                                b0 = tv;
                                b1 = prevTv;
                            }
                            else
                            {
                                for (int k = 2; k < bins; k++)
                                {
                                    sp += localSize;
                                    forward += TapValuePtr(sp, lo, hi, stride, mask);
                                }
                            }
                        }
                    }
                    if (backwardOn && !shared)
                    {
                        byte* sp = spB;
                        b0 = TapValuePtr(sp, lo, hi, stride, mask);
                        backward = b0;
                        if (bins >= 2)
                        {
                            sp -= localSize; b1 = TapValuePtr(sp, lo, hi, stride, mask); backward += b1;
                            for (int k = 2; k < bins; k++)
                            {
                                sp -= localSize;
                                backward += TapValuePtr(sp, lo, hi, stride, mask);
                            }
                        }
                    }
                    if (shared) backward = forward;
                    if (fastCov)
                    {
                        int halfBins = bins >> 1;
                        forward = bins == 4 ? (forward + 2) >> 2 :
                            bins == 8 ? (forward + 4) >> 3 :
                            DivByCov((forward + halfBins) << 8, coverage, invCov32);
                        backward = shared ? forward :
                            (bins == 4 ? (backward + 2) >> 2 :
                             bins == 8 ? (backward + 4) >> 3 :
                             DivByCov((backward + halfBins) << 8, coverage, invCov32));
                    }
                    else
                    {
                        forward = DivByCov((forward << 8) + TapValuePtr(spF + bins * localSize, lo, hi, stride, mask) * fraction + halfCoverage, coverage, invCov32);
                        backward = DivByCov((backward << 8) + TapValuePtr(spB - bins * localSize, lo, hi, stride, mask) * fraction + halfCoverage, coverage, invCov32);
                    }
                }

                int ahead = forward, behind = backward;
                if (cellRisk > 0 && bins >= 2)
                {
                    if (forwardOn) ahead = Anchor(ahead, x, f0, f1, cellRisk);
                    if (backwardOn) behind = Anchor(behind, y, b0, b1, cellRisk);
                }
                if (!crossing && anyProtect &&
                    ((forwardOn && ahead != x) || (backwardOn && behind != y)))
                {
                    int still = change < 24 && hasStatic
                        ? StaticWeightPtr(pA, pB, i, col, stride, interior, hasTop, hasBot, change) : 0;
                    int expected = (change * nearestTime + 128) >> 8;
                    // A matched pan may carry a third colour through this pixel.
                    // Retain that local motion even if another part of the frame cuts.
                    int trust = (cellMotion * (256 - cellMismatch)) >> 4;
                    int risk = Math.Max((cellMismatch * (256 + cellRisk)) >> 10,
                        (transition * (256 - Math.Max(0, trust - 128) * 2)) >> 8);
                    int sensitivity = 256 - trust;
                    if (forwardOn)
                        ahead = Constrain(ahead, x, *spF, ml, lo, hi, expected, sensitivity, risk, still);
                    if (backwardOn)
                        behind = Constrain(behind, y, *spB, mr, lo, hi, expected, sensitivity, risk, still);
                }

                int effChange = support > change ? support : change;
                int fp = ahead;
                if (forwardOn)
                {
                    if (effChange <= 3) fp = x;
                    else if (effChange < 11) fp = x + (ahead - x) * (effChange - 3) / 8;
                }
                if (usePast)
                {
                    if (forwardOn) pOut[i] = (byte)((x * inv2W + (pPast[i] + fp) * w + Scale / 2) >> 12);
                    else pOut[i] = (byte)((x * invW + pPast[i] * w + Scale / 2) >> 12);
                }
                else
                {
                    if (forwardOn) pOut[i] = (byte)((x * invW + fp * w + Scale / 2) >> 12);
                    else pOut[i] = (byte)x;
                }
                if (backwardOn)
                {
                    if (effChange <= 3) pPast[i] = (byte)y;
                    else if (effChange >= 11) pPast[i] = (byte)behind;
                    else pPast[i] = (byte)(y + (behind - y) * (effChange - 3) / 8);
                }
                col++;
                i++;
            }
        }
    }
}
