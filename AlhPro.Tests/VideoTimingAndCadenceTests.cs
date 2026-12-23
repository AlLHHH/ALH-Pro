using System;
using System.Globalization;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class VideoTimingAndCadenceTests
{
    [Theory]
    [InlineData(3, 0, 72)]
    [InlineData(3, 2, 71)]
    [InlineData(2, 1, 36)]
    [InlineData(2, 0, 36)]
    [InlineData(4, 3, 39)]
    public void GridSamplesStartOnTheNewPicture(int stride, int phase, int length)
    {
        // sad[i] 对比源帧 i 和 i+1，换画面时保留后者。
        var sad = Enumerable.Range(1, length - 1).Select(i => i % stride == phase ? 12.0 : 0.1).ToArray();
        int offset = MemoryFramePlan.GridPhase(sad, stride, length);
        Assert.Equal(phase, offset);
        var changes = Enumerable.Range(0, length).Where(i => i == 0 || i % stride == phase).ToArray();
        Assert.Equal(changes, MemoryFramePlan.Grid(length, stride, offset, changes[^1]));
    }

    [Fact]
    public void WeakOrIrregularChangesDoNotShiftTheGrid()
    {
        Assert.Equal(0, MemoryFramePlan.GridPhase(new double[39], 3, 40));
        Assert.Equal(0, MemoryFramePlan.GridPhase(Enumerable.Repeat(10d, 29).ToArray(), 2, 30));
        Assert.Equal(0, MemoryFramePlan.GridPhase(new[] { 8d, 0, 0, 8, 0, 0, 8 }, 3, 8));
        Assert.Equal(0, MemoryFramePlan.GridPhase(new double[29], double.NaN, 30));
    }

    [Fact]
    public void OmitOnlyAConfirmedOffGridRepeatAndKeepUniqueLastFrame()
    {
        var kept = MemoryFramePlan.Grid(72, 3, 0, 69);
        Assert.Equal(24, kept.Count);
        Assert.Equal(69, kept[^1]);
        Assert.Equal(71, MemoryFramePlan.Grid(72, 3, 0, 71)[^1]);
        Assert.Equal(71, MemoryFramePlan.Grid(72, 3, 0)[^1]);
        Assert.Equal(69, MemoryFramePlan.Grid(70, 3, 0, 66)[^1]);
        var pts = Enumerable.Range(0, 72).Select(i => (long)Math.Round(i * 1e6 / 24)).ToArray();
        var plan = new MemoryFramePlan(pts, kept, 3_000_000, 24, false, 1, null, false);
        var actual = Enumerable.Range(0, plan.Count).Select(i => plan.ForPair(i, i, false).Single().PtsUs).ToArray();
        Assert.Equal(Enumerable.Range(0, 24).Select(i => 125000L * i), actual);
        Assert.Equal(125000, plan.DurationUs - actual[^1]);
    }

    [Fact]
    public void AShortLastPictureDoesNotShiftAnyEarlierFrame()
    {
        var gaps = Enumerable.Repeat(3d, 22).Append(2d).ToArray();
        var score = ContentFpsConfidence.Compute(gaps, 24, changeOnLastFrame: true);
        var kept = MemoryFramePlan.Grid(72, 24 / score.ContentFps, 0, 71);
        Assert.Equal(Enumerable.Range(0, 24).Select(i => i * 3).Append(71), kept);
        Assert.Equal(8, score.ContentFps);
        Assert.NotEqual(8, ContentFpsConfidence.Compute(gaps, 24).ContentFps);
        gaps[12] = 2;
        Assert.NotEqual(8, ContentFpsConfidence.Compute(gaps, 24, changeOnLastFrame: true).ContentFps);
    }

    [Fact]
    public void LegacyGridPreservesShortFirstAndLastPicture()
    {
        var shifted = MemoryFramePlan.GridDurations(MemoryFramePlan.Grid(71, 3, 2, 68), 71, 24)!;
        Assert.Equal(2d / 24, shifted[0], 10);
        Assert.Equal(3d / 24, shifted[^1], 10);
        Assert.Equal(71d / 24, shifted.Sum(), 10);
        var ending = MemoryFramePlan.GridDurations(MemoryFramePlan.Grid(72, 3, 0, 71), 72, 24)!;
        Assert.Equal(71d / 24, ending.Take(24).Sum(), 10);
        Assert.Equal(1d / 24, ending[^1], 10);
        Assert.Null(MemoryFramePlan.GridDurations(MemoryFramePlan.Grid(72, 3, 0, 69), 72, 24));
        Assert.Null(MemoryFramePlan.GridDurations(new[] { 0, 4, 4 }, 5, 24));
    }

    [Fact]
    public void GridSumsVariableIntervalsInsteadOfApplyingAMean()
    {
        var durations = MemoryFramePlan.GridDurations(new[] { 0, 2, 4 }, 5, 10,
            new[] { 0.05, 0.1, 0.1, 0.12, 0.13 })!;
        Assert.Equal(0.15, durations[0], 10);
        Assert.Equal(0.22, durations[1], 10);
        Assert.Equal(0.13, durations[2], 10);
    }

    [Theory]
    [InlineData("rotation=0", 360, 288, "16/15:max=65535")]
    [InlineData("rotation=-90", 288, 360, "15/16:max=65535")]
    [InlineData("TAG:rotate=270", 288, 360, "15/16:max=65535")]
    [InlineData("rotation=180", 360, 288, "16/15:max=65535")]
    public void SampleAspectFollowsAutoRotationAndExplicitResize(string angle, int width, int height, string sar)
    {
        var g = MediaProbe.Geometry($"width=360\nheight=288\nsample_aspect_ratio=16:15\n{angle}\n");
        Assert.Equal((width, height), (g.Width, g.Height));
        Assert.Equal(sar, g.SampleAspect(false));
        Assert.Equal("1", g.SampleAspect(true));
    }

    [Theory]
    [InlineData("N/A")]
    [InlineData("0:1")]
    [InlineData("65536:1")]
    [InlineData("1:-3")]
    [InlineData("1:1")]
    [InlineData("15:16,scale=1")]
    public void InvalidOrSquareAspectIsSafe(string input)
        => Assert.Equal("1", MediaProbe.Geometry($"width=16\nheight=16\nsample_aspect_ratio={input}").SampleAspect(false));

    [Theory]
    [InlineData(24000, 2, "23.976", "48000/1001")]
    [InlineData(30000, 2, "29.97", "60000/1001")]
    [InlineData(24000, 8, "23.976", "192000/1001")]
    [InlineData(24000, 12, "23.976", "288000/1001")]
    [InlineData(24000, 16, "23.976", "384000/1001")]
    public void FractionalProbeAndMultiplierKeepTheOriginalTimeBase(int num, int multiplier, string display, string argument)
    {
        double source = FfprobeFps.PreferAverageFps($"r_frame_rate=60/1\navg_frame_rate={num}/1001\n")!.Value;
        string raw = source.ToString("R", CultureInfo.InvariantCulture);
        Assert.Equal(display, FfprobeFps.Display(raw));
        double fps = double.Parse(raw, CultureInfo.InvariantCulture);
        var pts = Enumerable.Range(0, num / 100).Select(i => (long)Math.Round(i * 1e6 / fps)).ToArray();
        var plan = new MemoryFramePlan(pts, Enumerable.Range(0, pts.Length).ToArray(), 10_010_000,
            fps, true, multiplier, null, false);
        Assert.Equal(argument, FfprobeFps.RateArgument(plan.Rate));
        Assert.Equal(pts.Length * multiplier, plan.Count);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(8, 7)]
    [InlineData(12, 11)]
    [InlineData(16, 15)]
    public void TailHoldsOnlyForTheLastSourcePicture(int multiplier, int expectedTail)
    {
        double fps = 24000d / 1001;
        long engine = VideoPipeline.ExpectedInterpFrames(24, multiplier);
        int missing = checked((int)(Math.Round(1.001 * fps * multiplier) - engine));
        Assert.Equal(expectedTail, missing);
        Assert.True(VideoPipeline.CanPadLastPicture(missing, fps, fps * multiplier));
        Assert.False(VideoPipeline.CanPadLastPicture(Math.Max(4, multiplier), fps, fps * multiplier));
        Assert.False(VideoPipeline.CanPadLastPicture(0, fps, fps * multiplier));
    }

    [Fact]
    public void UserDecimalsAreNotConvertedToNtsc()
    {
        Assert.Equal("2997/50", FfprobeFps.RateArgument(59.94));
        Assert.Equal("2997/125", FfprobeFps.RateArgument(23.976));
        Assert.Equal("24/1", FfprobeFps.RateArgument(24));
        Assert.Throws<ArgumentOutOfRangeException>(() => FfprobeFps.RateArgument(double.NaN));
    }

    [Fact]
    public void StreamingDoesNotCountASecondEncoderStageAndMixedBatchesDoNotTrainEta()
    {
        var batch = new VideoBatchTiming();
        batch.Add(new(true, 7, 24, 1920, 1080));
        batch.Add(new(true, 8, 24, 1920, 1080));
        Assert.True(batch.CanRecord(2));
        Assert.False(batch.CanRecord(3));
        Assert.Equal(15, batch.StreamSeconds);
        Assert.Equal(48, batch.SourceFrames);
        Assert.Equal(1, batch.AverageArea);
        Assert.Equal(0, batch.FileEncoderSeconds);
        Assert.Contains("含并行编码", batch.Describe(17, 1));
        Assert.DoesNotContain("文件流程", batch.Describe(17, 1));
        Assert.NotEqual(VideoBatchTiming.HistoryKey("same", true), VideoBatchTiming.HistoryKey("same", false));
        batch.Add(new(false, 2, 24, 1920, 1080));
        Assert.False(batch.CanRecord(3));
        Assert.Contains("其余处理及等待 3 秒", batch.Describe(21, 1));
    }

    [Fact]
    public void TrimmedSamplesAreWeightedByProcessedFrames()
    {
        var batch = new VideoBatchTiming();
        batch.Add(new(true, 12, 24, 1920, 1080));
        batch.Add(new(true, 30, 72, 3840, 2160));
        Assert.Equal(96, batch.SourceFrames);
        Assert.Equal(3.25, batch.AverageArea);
        batch.Add(new(true, 10, 0, 300, 200));
        Assert.False(batch.CanRecord(3));
    }

    [Fact]
    public void FileEncoderSamplesSumAndRejectInvalidValues()
    {
        var batch = new VideoBatchTiming();
        batch.Add(new(false, 2.5, 24, 1920, 1080));
        batch.Add(new(false, 3.5, 24, 1920, 1080));
        batch.Add(new(false, double.NaN, 24, 1920, 1080));
        batch.Add(new(true, -1, 24, 1920, 1080));
        Assert.True(batch.CanRecord(2));
        Assert.Equal(6, batch.FileEncoderSeconds);
        Assert.DoesNotContain("内存流式", batch.Describe(25, 0));
    }

    [Fact]
    public void ViewAndBothRenderersUseUnroundedRateAndMeasuredTimings()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "ImgUpscalerUI", "VideoService.cs")))
            root = root.Parent;
        Assert.NotNull(root);
        string ui = Path.Combine(root.FullName, "ImgUpscalerUI");
        var view = File.ReadAllText(Path.Combine(ui, "Views", "VideoView.xaml.cs"));
        var file = File.ReadAllText(Path.Combine(ui, "VideoService.cs"));
        var stream = File.ReadAllText(Path.Combine(ui, "MemoryVideo", "VideoService.Memory.cs"));
        Assert.Contains("_inputFpsOwner?.FpsProbe ?? InputFpsBox.Text", view);
        Assert.Contains("fps.Value.ToString(\"R\"", file);
        Assert.Contains("FfprobeFps.RateArgument(frBase)", file);
        Assert.Contains("FfprobeFps.RateArgument(plan.Rate)", stream);
        Assert.Contains("frame_{globalIdx:D6}.jpg", file);
        Assert.DoesNotContain("frame_{globalIdx + 1:D6}.jpg", file);
        Assert.Contains("ReportTiming(new VideoRenderTiming(false, encSec", file);
        Assert.Contains("ReportTiming(streamTiming)", file);
        Assert.Contains("new VideoRenderTiming(true, streamTimer.Elapsed.TotalSeconds, a.SourceCount", stream);
        Assert.Contains("(int)timings.SourceFrames", view);
        Assert.Contains("onTiming: timings.Add", view);
        Assert.DoesNotContain("encSegStart", view);
    }
}
