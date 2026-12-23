using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class VfrFrameMapTests
{
    [Fact]
    public void ClippingChangesOnlyTheLastDuration()
    {
        var durations = new List<double> { .083333, .083334, .041666, .083333 };
        VideoPipeline.FitFrameDurations(durations, .24, true);
        Assert.Equal(.083333, durations[0]);
        Assert.Equal(.083334, durations[1]);
        Assert.Equal(.041666, durations[2]);
        Assert.Equal(.031667, durations[^1], 10);
        Assert.Equal(.24, durations.Sum(), 10);
    }

    [Fact]
    public void RetimeAndShortWindowsNeverCreateANegativeTail()
    {
        var durs = new List<double> { .04, .08, .04 };
        VideoPipeline.FitFrameDurations(durs, .08, true);
        Assert.All(durs, x => Assert.True(x > 0));
        Assert.Equal(.08, durs.Sum(), 10);
        VideoPipeline.FitFrameDurations(durs, .24, false);
        Assert.Equal(.06, durs[0], 10);
        Assert.Equal(.12, durs[1], 10);
        Assert.Equal(.06, durs[2], 10);
    }

    [Fact]
    public void ALongRegularSectionDoesNotAccumulateMicrosecondRounding()
    {
        var durations = Enumerable.Range(0, 24000)
            .Select(i => (Math.Round((i + 1) * 1e6 / 24) - Math.Round(i * 1e6 / 24)) / 1e6).ToList();
        durations.Add(.125);
        string? expr = VideoPipeline.BuildVfrSetptsExpr(durations);
        Assert.NotNull(expr);
        Assert.Contains("1000+(N-24000)", expr);
        Assert.Contains("0.041666666667", expr);
    }

    [Fact]
    public void AlternatingFrameDurationsHaveAnExactExternalMapBeyond400Segments()
    {
        var durs = Enumerable.Range(0, 432).Select(i => (i % 2 == 0 ? 2 : 1) / 60d).ToList();
        Assert.Null(VideoPipeline.BuildVfrSetptsExpr(durs));
        using var output = new StringWriter(CultureInfo.GetCultureInfo("de-DE"));
        int last = VfrFrameMap.Write(output, durs, CancellationToken.None);
        Assert.Equal(16667, last);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(432, lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            long us = (long)Math.Round((i / 2 * 3 + i % 2 * 2) * 1e6 / 60);
            Assert.Equal($"{i} {us} 16667/1000000", lines[i]);
        }
    }

    [Fact]
    public void FilterEscapesTheWorkingDirectoryAtBothFfmpegParsingLevels()
    {
        string filter = VfrFrameMap.Filter(@"C:\jobs\a's [1],; 视频\frame-clock.txt", 16667);
        Assert.Equal(@"setpts=N,fsync=file=C\\:/jobs/a\\\'s \[1\]\,\; 视频/frame-clock.txt,settb=AVTB,setpts=round(PTS/16667)", filter);
    }

    [Fact]
    public void HardwareDecodingAlwaysHasAnExplicitLastPacketDuration()
    {
        Assert.Equal(@",setts=duration=if(eq(N\,431)\,round(0.016667/TB)\,DURATION)",
            VfrFrameMap.LastPacketFilter(432, 1d / 60));
        Assert.Throws<InvalidDataException>(() => VfrFrameMap.LastPacketFilter(0, .1));
        Assert.Throws<InvalidDataException>(() => VfrFrameMap.LastPacketFilter(1, double.NaN));
    }

    [Fact]
    public void MapRejectsInvalidTimesAndHonorsCancellation()
    {
        using var output = new StringWriter();
        Assert.Throws<InvalidDataException>(() => VfrFrameMap.Write(output, Array.Empty<double>(), default));
        Assert.Throws<InvalidDataException>(() => VfrFrameMap.Write(output, new[] { .04, -1, .04 }, default));
        Assert.Throws<OperationCanceledException>(() =>
            VfrFrameMap.Write(output, new[] { .04, .04 }, new CancellationToken(true)));
    }

    [Fact]
    public void CompatibilityOutputHonorsSourceClockAndTrimmedAudio()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "ImgUpscalerUI", "VideoService.cs")))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "ImgUpscalerUI", "VideoService.cs"));
        Assert.Contains("settb=AVTB,showinfo@dur=checksum=0", source);
        Assert.Contains("FitFrameDurations(finalDurs, muxDur", source);
        Assert.Contains("VfrFrameMap.Write(writer, durs, ct)", source);
        Assert.Contains("return \"settb=AVTB,\" + inline;", source);
        Assert.DoesNotContain("vfrSetpts = \"settb=AVTB,\" + vfrSetpts", source);
        Assert.Contains("-fps_mode passthrough -enc_time_base:v 1:1000000", source);
        Assert.Contains("if (!mute && (trimStart is > 0 || trimEnd is > 0))", source);
        Assert.Contains("gridSourceCount > 0 ? gridSourceCount : dedup ? origCountEst : frameCount", source);
        Assert.Contains("alignedFrameTarget > 0 ? alignedFrameTarget : expectLedger", source);
        Assert.Contains("outFps = baseFps = finalDurs!.Count / muxDur", source);
        Assert.Contains("muxBase = MuxBase(softwareInput)", source);
        Assert.Contains("失败后允许 CPU 软编", source);
        Assert.DoesNotContain("共 {total} 次尝试;不退回 CPU 软编", source);
        Assert.Contains("if (!CpuFallbackPolicy.IsCpuEncoder(encoder)) encCmdArgs = SeamBreakHwEncode", source);
    }
}
