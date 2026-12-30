using System;
using System.Collections.Generic;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionDedupRegressionTests
{
    [Fact]
    public void RestoreHoldsUntilOriginalCutAndStillInterpolatesWithinScene()
    {
        // 20 fps 录屏，窗口在第 4、9、28 帧分别弹出、跳位、关闭。
        int[] kept = [0, 4, 5, 9, 28, 31];
        var cuts = SceneCutJudge.Detect([52, 23, 76, 52, 5], protectBlur: true, keptSourceIndices: kept);
        Assert.Equal(new[] { 0, 2, 3 }, cuts);
        var right = cuts.Select(i => i + 1).ToHashSet();
        var slots = VideoPipeline.RestoreSlots(kept, right).ToArray();
        Assert.Equal(32, slots.Length);
        foreach (int k in right)
        {
            for (int t = kept[k - 1]; t < kept[k]; t++)
                Assert.Equal((k - 1, 0d), slots[t]);
            Assert.Equal((k, 0d), slots[kept[k]]);
        }
        Assert.Equal((4, 1d / 3), slots[29]);
        Assert.Equal((5, 0d), slots[^1]);
        Assert.Equal((0, .5d), VideoPipeline.RestoreSlots(kept, null).ElementAt(2));
    }

    [Fact]
    public void LongDuplicateHoldProtectsTheNextCleanCutWithoutAffectingRegularGridSampling()
    {
        int[] kept = [0, 4, 9, 28, 36, 37];
        double[] diff = [52, 76, 52, 40, 9];
        double[] lap = [50, 50, 50, 50, 50, 50];
        var held = SceneCutJudge.Detect(diff, lap, keptSourceIndices: kept, duplicateHolds: true);
        Assert.Equal(new[] { 0, 1, 2, 3 }, held);
        Assert.Equal(new[] { 0, 2 }, SceneCutJudge.Detect(diff, lap, keptSourceIndices: kept));
        Assert.DoesNotContain(3, SceneCutJudge.Detect(diff, lap, thresholds: SceneThresholdMap.For(.6),
            keptSourceIndices: kept, duplicateHolds: true));
        Assert.Empty(SceneCutJudge.Detect([40], [50, 50], keptSourceIndices: [0, 1], duplicateHolds: true));
        // mpdecimate 保留了窗口跳位之前的每一帧。关闭模糊后也要防止 1.425 秒跨切插值。
        Assert.Equal(new[] { 0, 5 }, SceneCutJudge.Detect([52, 23, 4, 2, 1, 76],
            keptSourceIndices: [22, 24, 25, 26, 27, 28, 29], duplicateHolds: true));
    }

    [Fact]
    public void MpdecimateAndPaddingKeepTheThreeSourceTimestamps()
    {
        double[] durations = [.25,.3,.3,.2,.05,.1,.05,.05,.05,.05,.05,.05,.1,.1,.15,.15,
            .05,.35,.05,.2,.05,.05,.5,.15,.05,.05,.05,.05,.25,.05,.05];
        var indices = VideoPipeline.KeptCfrIndices(durations, 31, 20)!;
        Assert.Equal(78, indices[^1]);
        Assert.Equal(new[] { 24, 29, 48 }, new[] { indices[6], indices[11], indices[18] });
        // 引擎未补回时，151 个真实槽外另有 8 张末帧副本。
        var clock = new List<double>();
        VideoPipeline.AppendExpandedDurationsExact(clock, durations, 0, 31, 151, true);
        VideoPipeline.FitFrameDurations(clock, 4, 159, preserveStarts: true);
        Assert.Equal(159, clock.Count);
        Assert.Equal(1.20, clock.Take(30).Sum(), 8);
        Assert.Equal(1.45, clock.Take(55).Sum(), 8);
        Assert.Equal(2.40, clock.Take(90).Sum(), 8);
        Assert.Equal(3.90, clock.Take(150).Sum(), 8);
        Assert.Equal(4, clock.Sum(), 8);
        Assert.All(clock, d => Assert.True(d > 0));
    }

    [Fact]
    public void OffGridOrIncompletePtsCannotForceCfrRestoration()
    {
        Assert.Null(VideoPipeline.KeptCfrIndices([.05, .05], 3, 20));
        Assert.Null(VideoPipeline.KeptCfrIndices([.075, .05], 2, 20));
        Assert.Null(VideoPipeline.KeptCfrIndices([.05, double.NaN], 2, 20));
        Assert.Null(VideoPipeline.KeptCfrIndices([.001, .05], 2, 20));
        Assert.Equal(new[] { 0, 1, 4 }, VideoPipeline.KeptCfrIndices([.033367, .100100, .033366], 3, 30000d / 1001));
    }

    [Fact]
    public void StricterSceneSliderCannotUnlockMoreShortCuts()
    {
        double[] sample = [110, 10, 1, 120];
        Assert.Equal(new[] { 0 }, SceneCutJudge.Detect(sample, protectBlur: true));
        var random = new Random(802);
        foreach (double[] diffs in new[] { sample, new double[] { 170, 170, 0, 1, 100, 0, 0, 151 },
            Enumerable.Range(0, 3000).Select(_ => random.Next(3) == 0 ? random.NextDouble() * 180 : random.NextDouble() * 20).ToArray() })
        {
            int last = int.MaxValue;
            for (int k = 0; k <= SceneThresholdMap.MaxSteps; k++)
            {
                var thresholds = SceneThresholdMap.For(SceneThresholdMap.SliderMin + k * SceneThresholdMap.SliderStep);
                var cuts = SceneCutJudge.Detect(diffs, thresholds: thresholds, protectBlur: true);
                Assert.True(cuts.Count <= last);
                last = cuts.Count;
                var tracker = new SceneCutJudge.Tracker(thresholds, true);
                Assert.Equal(cuts, Enumerable.Range(0, diffs.Length).Where(i => tracker.Accept(i, diffs[i], null, null)));
            }
        }
    }
}
