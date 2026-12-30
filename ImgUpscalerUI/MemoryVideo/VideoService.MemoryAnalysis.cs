using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;

namespace ALHPro;

public static partial class VideoService
{
    private sealed record MemoryDedup(int Mode, int Algorithm, double SceneThreshold, int Hi, int Lo, double Fraction,
        double Sad, double Ssim, double Protect, int Window, int Scale, double Block, bool Segment, double SegSsim,
        double SegSad, bool ProtectMotion, bool PhaseAlign, int Strategy, bool MotionComp, bool TrueHold,
        double ContentRate, double AnimeHold, bool AllowFew)
    {
        public string BeforeScale => (Mode, Algorithm) switch
        {
            (3, 0) => FormattableString.Invariant($"mpdecimate=hi=64*{Math.Clamp(Hi, 4, 24)}:lo=64*{Math.Clamp(Lo, 2, 10)}:frac={Math.Clamp(Fraction, 0.1, 0.6):0.##},"),
            (3, 1) => FormattableString.Invariant($"select='eq(n,0)+gt(scene,{Math.Clamp(SceneThreshold, 0.001, 0.5):0.###})',"),
            _ => ""
        };

        public SsimHistory? History()
        {
            if (Mode == 3 && Algorithm == 2)
                return new(Math.Clamp(Sad, 0.5, 10), Math.Clamp(Ssim, 0.90, 0.999), Protect, Window, Block,
                    Segment ? Math.Clamp(SegSsim, 0.80, 0.99) : 0, Math.Clamp(SegSad, 2, 10), true, ProtectMotion);
            if (Mode != 1 || Strategy == 2) return null;
            double k = DedupTier.Force(Strategy);
            return new(DedupTier.ScaleSad(3, k), DedupTier.ScaleSsim(TrueHold ? 0.995 : 0.97, k, Strategy),
                DedupTier.ScaleProtect(0.30, k), 6, 4, 0, DedupTier.ScaleSegSad(5, k), MotionComp, true);
        }
    }

    // showinfo 只消费时间戳，绝不把整片日志攒到内存。读完 stderr 后才跨线程访问列表。
    private sealed class MemoryClock
    {
        public readonly List<long> Pts = new();
        public readonly List<double> Scores = new();
        public long OriginUs, EndUs, LastDuration;
        public int RawCount;
        public int? LastHoldStart;
        private uint? _previousChecksum;

        // 在预扫中只记最后一段连续相同画面的起点，避免因为缩小后的灰度相同丢掉彩色小动作。
        private void TrackHold(string line)
        {
            const string marker = " checksum:";
            int start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) { LastHoldStart = null; _previousChecksum = null; return; }
            var text = line.AsSpan(start + marker.Length).TrimStart();
            if (text.Length < 8 || !uint.TryParse(text[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint checksum))
            { LastHoldStart = null; _previousChecksum = null; return; }
            if (checksum != _previousChecksum) LastHoldStart = Pts.Count;
            _previousChecksum = checksum;
        }

        public void Accept(string line)
        {
            const string score = "lavfi.scd.score=";
            int p = line.IndexOf(score, StringComparison.Ordinal);
            if (p >= 0 && Scores.Count < MemoryFramePlan.MaxInputFrames &&
                double.TryParse(line.AsSpan(p + score.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                Scores.Add(v);
            if (!line.Contains(" pts:", StringComparison.Ordinal)) return;
            if (line.StartsWith("[showinfo@before ", StringComparison.Ordinal))
            {
                if (++RawCount > MemoryFramePlan.MaxInputFrames) throw new InvalidDataException("视频超过内存时间表上限");
                EndUs = checked(MediaProbe.ReadShowInfoTime(line) + MediaProbe.ReadShowInfoTime(line, " duration:"));
            }
            if (!line.StartsWith("[showinfo@clock ", StringComparison.Ordinal)) return;
            if (Pts.Count >= MemoryFramePlan.MaxInputFrames) throw new InvalidDataException("视频超过内存时间表上限");
            // FFmpeg 已按容器起点和实际裁剪位置换算。画面从零排，音轨也要平移相同的时间。
            long pts = MediaProbe.ReadShowInfoTime(line);
            if (Pts.Count == 0) OriginUs = pts;
            TrackHold(line);
            Pts.Add(checked(pts - OriginUs));
            LastDuration = MediaProbe.ReadShowInfoTime(line, " duration:");
        }
    }

    private sealed record MemoryAnalysis(MemoryFramePlan Plan, HashSet<int> Cuts, int SourceCount, long LastDurationUs, long OriginUs, bool FastProbed = false);

    private static bool IsNeutralAnalysisFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        // 仅允许标准偶数化缩放滤镜，任何会改变帧数/帧率的滤镜（fps/select/mpdecimate/tonemap 等以外未知项）均走精确扫描
        string trimmed = filter.Trim();
        return trimmed == "scale=trunc(iw/2)*2:trunc(ih/2)*2";
    }

    private static async Task<MemoryAnalysis?> TryFastProbeMemoryAnalysisAsync(MemoryJob j, CancellationToken ct)
    {
        if (j.Dedup.Mode != 0 || j.Dedup.BeforeScale.Length != 0) return null;
        if (j.Interpolate && j.Scene != null) return null;
        if (j.Vfr || j.Trimmed) return null;
        if (!IsNeutralAnalysisFilter(j.AnalysisFilter)) return null;
        string? ffDir = Path.GetDirectoryName(j.Ffmpeg);
        string? ffprobe = ffDir == null ? null : Path.Combine(ffDir, "ffprobe.exe");
        if (ffprobe == null || !File.Exists(ffprobe)) return null;

        try
        {
            var psi = AudioService.NewFfmpegPsi(ffprobe,
                $"-v error -select_streams v:0 -count_packets -show_entries stream=nb_read_packets,r_frame_rate,avg_frame_rate,duration,start_time:format=duration,start_time -of default=noprint_wrappers=0 \"{j.Input}\"");
            var res = await RunProbeAsync(psi, 45000, ct).ConfigureAwait(false);
            if (res.Code != 0 || string.IsNullOrWhiteSpace(res.Output)) return null;

            long nbPackets = 0;
            double? rFps = null, avgFps = null, streamDur = null, formatDur = null, streamStart = null, formatStart = null;
            string section = "";
            foreach (var rawLine in res.Output.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line.ToUpperInvariant();
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq];
                string val = line[(eq + 1)..];
                if (section == "[FORMAT]")
                {
                    if (key == "duration" && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double fd) && double.IsFinite(fd) && fd > 0)
                        formatDur = fd;
                    else if (key == "start_time" && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double fst) && double.IsFinite(fst))
                        formatStart = fst;
                    continue;
                }
                switch (key)
                {
                    case "nb_read_packets":
                        long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out nbPackets);
                        break;
                    case "r_frame_rate":
                        if (double.TryParse(FfprobeFps.Parse(val), NumberStyles.Float, CultureInfo.InvariantCulture, out double rf) && double.IsFinite(rf) && rf > 0)
                            rFps = rf;
                        break;
                    case "avg_frame_rate":
                        if (double.TryParse(FfprobeFps.Parse(val), NumberStyles.Float, CultureInfo.InvariantCulture, out double af) && double.IsFinite(af) && af > 0)
                            avgFps = af;
                        break;
                    case "duration":
                        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double dur) && double.IsFinite(dur) && dur > 0)
                            streamDur = dur;
                        break;
                    case "start_time":
                        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double st) && double.IsFinite(st))
                            streamStart = st;
                        break;
                }
            }

            double? durationSec = streamDur ?? formatDur;
            double? startTimeSec = streamStart ?? formatStart;
            if (nbPackets < 2 || nbPackets > MemoryFramePlan.MaxInputFrames) return null;
            if (rFps is not > 0 || avgFps is not > 0) return null;
            // r_frame_rate 与 avg_frame_rate 必须一致（< 0.5% 偏差），排除隐性 VFR
            if (Math.Abs(rFps.Value - avgFps.Value) / Math.Max(rFps.Value, avgFps.Value) >= 0.005) return null;
            if (Math.Abs(j.InRate - rFps.Value) / rFps.Value >= 0.005) return null;
            if (durationSec is not > 0) return null;
            double expectedDur = nbPackets / j.InRate;
            if (Math.Abs(durationSec.Value - expectedDur) > Math.Max(0.15, 2.5 / j.InRate)) return null;
            // 允许常见 B 帧/音轨微偏移（[-0.001, 0.25]s）并透传 originUs 以保持音频对齐；更大偏移回退精确扫描
            if (!startTimeSec.HasValue || startTimeSec.Value < -0.001 || startTimeSec.Value > 0.25) return null;
            long originUs = Math.Abs(startTimeSec.Value) <= 0.001 ? 0 : (long)Math.Round(startTimeSec.Value * 1_000_000d);

            int n = (int)nbPackets;
            var pts = new List<long>(n);
            var kept = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                pts.Add((long)Math.Round(i * 1_000_000d / j.InRate));
                kept.Add(i);
            }
            long endUs = (long)Math.Round(n * 1_000_000d / j.InRate);
            if (endUs <= pts[^1]) endUs = pts[^1] + Math.Max(1, (long)Math.Round(1_000_000d / j.InRate));
            long lastDurationUs = endUs - pts[^1];
            var plan = new MemoryFramePlan(pts, kept, endUs, j.InRate, j.Interpolate,
                j.Multiplier, j.Target, false);
            if (plan.Timed) return null;
            AppLogger.Info($"内存处理 · 快速时间轴探测完成（跳过二次解码）：{n} 帧 · {j.InRate:0.###} fps · {endUs / 1e6:0.###}s · 起点偏移 {originUs / 1e3:0.#}ms");
            return new MemoryAnalysis(plan, new HashSet<int>(), n, lastDurationUs, originUs, FastProbed: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static async Task<MemoryAnalysis> AnalyzeMemoryAsync(MemoryJob j, CancellationToken ct, bool allowFastProbe = true)
    {
        if (allowFastProbe)
        {
            var fast = await TryFastProbeMemoryAnalysisAsync(j, ct).ConfigureAwait(false);
            if (fast != null) return fast;
        }
        var d = j.Dedup;
        var clock = new MemoryClock();
        var history = d.History();
        bool checkCuts = j.Interpolate && j.Scene != null;
        bool grid = d.Mode is 1 or 2 || (d.Mode == 3 && d.Algorithm == 3);
        int scale = d.Mode == 3 && d.Algorithm == 2 ? d.Scale : 16;
        int sw = Math.Max(1, j.W / scale), sh = Math.Max(1, j.H / scale);
        if (checkCuts && history == null) (sw, sh) = SceneCutMetrics.SampleSize(j.W, j.H);
        if (!checkCuts && !grid && history == null) sw = sh = 2;
        var sads = new List<double>();
        var drop = new HashSet<int>();
        var cuts = new HashSet<int>();
        string before = d.BeforeScale.Length == 0 ? "" : "settb=AVTB,showinfo@before=checksum=0,";
        if (d.Mode == 1) before += "scdet=threshold=0,metadata=print:key=lavfi.scd.score,";
        string vf = $"{before}{d.BeforeScale}{j.AnalysisFilter},settb=AVTB,showinfo@clock=checksum={(grid ? 1 : 0)},scale={sw}:{sh}:flags=area,format=gray";
        await using var reader = new MemoryVideoPipe(j.Ffmpeg,
            $"-v info {j.Source} -map 0:v:0 -an -sn -dn -vf \"{vf}\" -fps_mode passthrough -f rawvideo pipe:1", ct, metadata: clock.Accept);
        byte[]? prev = null;
        byte[] sample = new byte[checked(sw * sh)];
        int n = 0;
        var cutTracker = checkCuts ? new SceneCutJudge.Tracker(j.Scene!.Thresholds, j.Blur.Active) : null;
        while (true)
        {
            if (j.Pause != null) await j.Pause().WaitAsync(ct);
            var gray = sample;
            if (!await reader.ReadFrameAsync(gray)) break;
            if (n >= MemoryFramePlan.MaxInputFrames) throw new InvalidDataException("视频超过内存时间表上限");
            if (history?.Test(gray, sw, sh) == true) drop.Add(n);
            if (prev != null)
            {
                if (grid && sads.Count < 10000) sads.Add(MeanAbsDiff(prev, gray));
                if (cutTracker != null && cutTracker.NeedsSample(n))
                {
                    SceneCutMetrics.MeasurePair(prev, gray, sw, sh, out var diff, out var lp, out var lc);
                    if (cutTracker.Accept(n, diff, lp, lc)) cuts.Add(n);
                }
            }
            // SSIM 窗口持有近期帧，其他算法只需反复交换两块灰度缓冲。
            sample = history == null && prev != null ? prev : new byte[gray.Length];
            prev = gray;
            if ((++n & 63) == 0) j.Progress?.Report((5, $"内存处理 · 分析时间轴 {n} 帧"));
        }
        await reader.FinishAsync();
        if (n == 0 || n != clock.Pts.Count) throw new InvalidDataException("采样数和时间戳数量不符");
        int sourceCount = Math.Max(n, clock.RawCount);
        long end = Math.Max(clock.RawCount > 0 ? checked(clock.EndUs - clock.OriginUs) : 0, clock.Pts[^1] + (clock.LastDuration > 0 ? clock.LastDuration : (long)Math.Round(1e6 / j.InRate)));
        if (j.TrimUs > clock.Pts[^1] && j.TrimUs < end) end = j.TrimUs;
        double step = d.Mode == 2 ? d.AnimeHold : 0;
        if (d.Mode == 3 && d.Algorithm == 3)
            step = j.InRate / Math.Clamp(d.ContentRate, 1, Math.Max(2, j.InRate));
        if (d.Mode == 1)
        {
            if (clock.Scores.Count != n) throw new InvalidDataException("内容节奏采样不全");
            var info = ContentFromScores(clock.Scores, j.InRate);
            double gate = d.Strategy switch { 1 => 0.35, 2 => 0.70, _ => 0.50 };
            if (info.Fps > 0.5 && info.Confidence >= gate && (d.Strategy != 2 || IsCommonContentFps(info.Fps, j.InRate)))
            {
                step = j.InRate / Math.Clamp(info.Fps, 1, Math.Max(2, j.InRate));
                drop.Clear();
            }
            else if (d.Strategy == 2 || info.Fps <= 0.5 || info.Fps >= j.InRate * 0.95 ||
                     drop.Count < n * (d.Strategy == 1 ? 0.05 : 0.10)) drop.Clear();
            AppLogger.Info($"内存处理 · 智能去重 {info.Summary}，置信度 {info.Confidence:0%}");
        }
        List<int> kept;
        if (step > 1.01)
        {
            int w = Math.Min(sads.Count, Math.Max(18, (int)Math.Round(step) * 10));
            int phase = d.PhaseAlign ? EstimateGridPhase(sads.Take(w).ToArray(), step, 0, n) : 0;
            kept = MemoryFramePlan.Grid(n, step, phase, clock.LastHoldStart);
        }
        else kept = Enumerable.Range(0, n).Where(i => !drop.Contains(i)).ToList();
        if (d.Mode != 0 && !d.AllowFew) EnsureDedupResultSane(kept.Count, sourceCount);
        double sourceRate = j.Vfr && j.Interpolate ? sourceCount * 1e6 / end : j.InRate;
        var plan = new MemoryFramePlan(clock.Pts, kept, end, sourceRate, j.Interpolate,
            j.Multiplier, j.Target, j.ContentRateBase && d.Mode > 0);
        // 合并保持帧后，最后一张图要维持到原片结束。按该段时长封装，不再补一张重复的占位图。
        long lastDuration = end - clock.Pts[kept[^1]];
        return new(plan, cuts, sourceCount, lastDuration, clock.OriginUs);
    }
}
