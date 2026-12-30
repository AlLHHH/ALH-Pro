using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AlhPro.Core;

/// <summary>按原始时间戳安排输出。只保存源帧索引，不展开 16x 输出表，也不持有图像。</summary>
public sealed class MemoryFramePlan
{
    public const int MaxInputFrames = 2_000_000;
    public readonly record struct Slot(long PtsUs, float Fraction);
    public IReadOnlyList<int> Kept { get; }
    public IReadOnlyList<long> Pts { get; }
    public double Rate { get; }
    public long DurationUs { get; }
    public int Count { get; }
    public bool Interpolate { get; }
    public bool Timed { get; }

    public MemoryFramePlan(IReadOnlyList<long> pts, IReadOnlyList<int> kept, long endUs,
        double inputRate, bool interpolate, int multiplier, double? targetRate, bool useContentRate)
    {
        if (pts.Count is 0 or > MaxInputFrames || kept.Count == 0 || kept[0] != 0 ||
            pts[0] != 0 || endUs <= pts[^1] || !double.IsFinite(inputRate) || inputRate <= 0)
            throw new InvalidDataException("不能确定视频首帧、尾帧或帧率");
        for (int i = 1; i < pts.Count; ++i)
            if (pts[i] <= pts[i - 1]) throw new InvalidDataException("视频时间戳没有严格递增");
        for (int i = 1; i < kept.Count; ++i)
            if (kept[i] <= kept[i - 1] || kept[i] >= pts.Count)
                throw new InvalidDataException("保留帧顺序有误");

        Pts = pts;
        Kept = kept;
        DurationUs = endUs;
        Interpolate = interpolate;
        Rate = !interpolate ? inputRate : targetRate is > 0 ? targetRate.Value :
            (useContentRate ? kept.Count * 1_000_000d / endUs : inputRate) * multiplier;
        if (!double.IsFinite(Rate) || Rate <= 0 || Rate > 1_000_000)
            throw new InvalidDataException("目标帧率无效");
        Count = interpolate ? checked((int)Math.Max(1, Math.Round(endUs * Rate / 1_000_000d))) : kept.Count;
        if (interpolate) return;
        // 容器以毫秒计时会有少量舍入。去重或实际 PTS 不均匀时必须走带时间戳的管道。
        Timed = kept.Count != pts.Count || Math.Abs(endUs - Clock(Count)) > 1000;
        for (int i = 0; i < pts.Count && !Timed; ++i)
            Timed = Math.Abs(pts[i] - Clock(i)) > 1000;
    }

    private long Clock(int index) => checked((long)Math.Round(index * 1_000_000d / Rate));

    /// <summary>只处理 [左帧,右帧) 区间。切镜前保持左帧，尾段保持末帧。</summary>
    public IEnumerable<Slot> ForPair(int left, int emitted, bool cut)
    {
        long start = Pts[Kept[left]];
        if (!Interpolate)
        {
            yield return new Slot(start, 0);
            yield break;
        }
        bool last = left + 1 == Kept.Count;
        long end = last ? DurationUs : Pts[Kept[left + 1]];
        for (int i = emitted; i < Count; ++i)
        {
            long t = Clock(i);
            if (t >= end) break;
            if (t < start) throw new InvalidDataException("补帧时钟退回到上一段");
            yield return new Slot(t, cut || last ? 0 : (float)((double)(t - start) / (end - start)));
        }
    }

    // sad[i] 比较 i 与 i+1。投票必须使用新画面 i+1，保持段的末帧不属于下一拍。
    public static int GridPhase(IReadOnlyList<double> sad, double step, int length)
    {
        if (!double.IsFinite(step) || step < 1.5 || step > length || sad.Count < 3) return 0;
        int stride = (int)Math.Round(step);
        if (Math.Abs(step - stride) > 0.35 || length < 3L * stride + 4) return 0;
        var sorted = sad.OrderBy(v => v).ToArray();
        // 每两帧变化一次时，偶数个样本的上中位数可能正好落在变化帧里。
        double baseline = sorted[stride == 2 ? sorted.Length / 4 : (sorted.Length - 1) / 2];
        double threshold = Math.Max(1.4, baseline * 1.5);
        var votes = new Dictionary<int, int>();
        var gaps = new List<int>();
        int last = 0, count = 0, best = 0, highest = 0;
        for (int i = 0; i < sad.Count; i++)
        {
            if (sad[i] <= threshold) continue;
            int next = i + 1;
            if (last != 0) gaps.Add(next - last);
            last = next;
            count++;
            int phase = next % stride;
            int bucket = votes[phase] = votes.GetValueOrDefault(phase) + 1;
            if (bucket > highest) (highest, best) = (bucket, phase);
        }
        if (count < 3 || highest < count * 0.6) return 0;
        gaps.Sort();
        return Math.Abs(gaps[gaps.Count / 2] - step) <= 1 ? best : 0;
    }

    // 文件流程里按源序号合并停留时间。首尾不足一整拍时，平均摊分会平移全片的换画面时间。
    public static List<double>? GridDurations(IReadOnlyList<int> kept, int sourceCount, double rate,
        IReadOnlyList<double>? sourceDurations = null)
    {
        if (kept.Count < 2 || kept[0] != 0 || kept[^1] >= sourceCount || !double.IsFinite(rate) || rate <= 0)
            return null;
        var durations = new List<double>(kept.Count);
        bool uniform = true;
        for (int i = 0; i < kept.Count; i++)
        {
            int end = i + 1 < kept.Count ? kept[i + 1] : sourceCount;
            if (end <= kept[i]) return null;
            double duration = (end - kept[i]) / rate;
            if (sourceDurations?.Count == sourceCount)
            {
                duration = 0;
                for (int j = kept[i]; j < end; j++)
                {
                    if (!double.IsFinite(sourceDurations[j]) || sourceDurations[j] <= 0) return null;
                    duration += sourceDurations[j];
                }
            }
            if (i > 0 && Math.Abs(duration - durations[0]) > 1e-9) uniform = false;
            durations.Add(duration);
        }
        return uniform ? null : durations;
    }

    public static List<int> Grid(int length, double step, int phase, int? lastHoldStart = null)
    {
        var result = GridSamples(length, step, phase);
        // 默认保留结尾。只有确认最后一格已经覆盖完整的末尾静止段才跳过额外的尾帧。
        if (result[^1] != length - 1 && !(lastHoldStart is >= 0 && lastHoldStart <= result[^1]))
            result.Add(length - 1);
        return result;
    }

    public static List<int> GridSamples(int length, double step, int phase)
    {
        if (length < 1 || !double.IsFinite(step) || step < 1 || phase < 0)
            throw new ArgumentOutOfRangeException(nameof(step));
        var result = new List<int> { 0 };
        for (double t = phase; t < length; t += step)
        {
            int frame = (int)Math.Round(t);
            if (frame > result[^1] && frame < length) result.Add(frame);
        }
        return result;
    }

    /// <summary>
    /// 按时间表逐帧消费解码流：读完 <see cref="Kept"/> 后继续消费被去重合法省略的末尾帧直至 <see cref="Pts"/> 计数，
    /// 提前 EOF 抛 <see cref="EndOfStreamException"/>；仅在消费满 <see cref="Pts"/> 帧后额外再读一帧仍成功时，
    /// 才抛 <see cref="InvalidDataException"/>("解码帧数超过时间表")。
    /// </summary>
    public async Task ConsumeDecodedFramesAsync(
        Func<Task<bool>> readDiscardAsync,
        Func<int, bool, Task<bool>> readKeptAndEmitAsync,
        Func<Task>? pause,
        CancellationToken ct,
        IReadOnlySet<int>? cuts = null)
    {
        int decoded = 0;
        for (int k = 0; k < Kept.Count; k++)
        {
            int targetIdx = Kept[k];
            bool hasCut = false;
            if (k > 0 && cuts != null && cuts.Count != 0)
            {
                for (int i = Kept[k - 1] + 1; i <= targetIdx; i++)
                    if (cuts.Contains(i)) { hasCut = true; break; }
            }
            while (decoded < targetIdx)
            {
                ct.ThrowIfCancellationRequested();
                if (pause != null) await pause().WaitAsync(ct).ConfigureAwait(false);
                if (!await readDiscardAsync().ConfigureAwait(false))
                    throw new EndOfStreamException($"解码提前结束 {decoded}/{Pts.Count}");
                decoded++;
            }
            ct.ThrowIfCancellationRequested();
            if (pause != null) await pause().WaitAsync(ct).ConfigureAwait(false);
            if (!await readKeptAndEmitAsync(k, hasCut).ConfigureAwait(false))
                throw new EndOfStreamException($"解码提前结束 {decoded}/{Pts.Count}");
            decoded++;
        }
        // 消费被去重合法省略的末尾帧（例如 Grid + lastHoldStart 省略了末尾重复帧）
        while (decoded < Pts.Count)
        {
            ct.ThrowIfCancellationRequested();
            if (pause != null) await pause().WaitAsync(ct).ConfigureAwait(false);
            if (!await readDiscardAsync().ConfigureAwait(false))
                throw new EndOfStreamException($"解码提前结束 {decoded}/{Pts.Count}");
            decoded++;
        }
        ct.ThrowIfCancellationRequested();
        if (await readDiscardAsync().ConfigureAwait(false))
            throw new InvalidDataException("解码帧数超过时间表");
    }
}
