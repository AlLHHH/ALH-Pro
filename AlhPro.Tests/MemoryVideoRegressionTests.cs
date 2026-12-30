using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class MemoryVideoRegressionTests
{
    [Fact]
    public void TestPatternRejectsAllBlackBandsAndFlatOutput()
    {
        const int width = 320, height = 192;
        byte[] b = new byte[width * height * 3];
        Assert.False(MemoryRifeProbe.IsSane(b, width, height));
        MemoryRifeProbe.Paint(b, width, height, 1);
        Assert.True(MemoryRifeProbe.IsSane(b, width, height));
        Array.Clear(b, 0, b.Length / 2);
        Assert.False(MemoryRifeProbe.IsSane(b, width, height));
        Array.Fill(b, (byte)127);
        Assert.False(MemoryRifeProbe.IsSane(b, width, height));
    }

    [Fact]
    public void MemoryAndCompatibilityPathsRespectTheSameSafetyChecks()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir.FullName, "ImgUpscalerUI")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        string Read(string path) => System.IO.File.ReadAllText(System.IO.Path.Combine(dir!.FullName, "ImgUpscalerUI", path));
        var pipeline = Read("MemoryVideo/VideoService.Memory.cs");
        int validate = pipeline.IndexOf("ValidateVideoFileAsync(tmp", StringComparison.Ordinal);
        int publish = pipeline.IndexOf("OutputCommitRules.PublishUnique(tmp", StringComparison.Ordinal);
        Assert.True(validate > 0 && publish > validate);
        Assert.Contains("App.ActiveProcesses.DiscardOutput(tmp)", pipeline);
        Assert.Contains("RequireVulkan = true", pipeline);
        Assert.Contains("if (!j.RifeFailedProbe", pipeline);
        Assert.Contains("MemoryRifeProbe.IsSane", pipeline);
        Assert.Contains("App.ActiveProcesses.Start(", Read("MemoryVideo/MemoryVideoPipe.cs"));
        // 初建和 OOM 重建共用同一处检查。错误设备的会话必须先释放，不能交给后续推理。
        Assert.Matches(@"ActualDmlDeviceOfSession\((\w+)\)\s*!=\s*_device\)\s*\{\s*\1\.Dispose\(\);\s*throw\b",
            Read("MemoryVideo/MemoryDmlRife.cs"));
        Assert.Contains("needProbe.Count > 0 && ALHPro.EngineService.AnyProcessing", Read("Views/MainPage.xaml.cs"));
        Assert.Contains("ResizeVideoJpeg(f, ratio)", Read("EngineService.cs"));
        Assert.Contains("MemoryVideo\\ncnn.dll", Read("ImgUpscalerUI.csproj"));
        Assert.Contains("ncnn-BSD-3-Clause-Tencent-2017.txt", Read("ImgUpscalerUI.csproj"));
    }

    private sealed class Sink : IProgress<(int pct, string msg)>
    {
        public readonly List<(int pct, string msg)> Values = new();
        public void Report((int pct, string msg) value) => Values.Add(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InferenceOrderPreservesContiguousProgressAndCleanEta(bool upscaleFirst)
    {
        var bands = ProgressBands.ForInference(upscaleFirst);
        Assert.Equal(upscaleFirst ? bands.UpscaleHi : bands.InterpHi,
                     upscaleFirst ? bands.InterpLo : bands.UpscaleLo);
        Assert.Equal((int)ProgressBands.UpscaleEnd, Math.Max(bands.InterpHi, bands.UpscaleHi));
        var sink = new Sink();
        var progress = new ParallelUpscaleProgress([47], bands.UpscaleLo, bands.UpscaleHi,
            (_, _) => " · 本阶段即将结束", sink);
        Assert.Equal(upscaleFirst ? 10 : bands.InterpHi, progress.Percent);
        progress.ForBatch(0).Report((0, "超分 第 34 帧 / 共 47 帧"));
        Assert.Equal("超分 第 34 帧 / 共 47 帧，本阶段即将结束", sink.Values.Single().msg);
        progress.Finish(0);
        Assert.Equal(bands.UpscaleHi, progress.Percent);
    }

    [Theory]
    [InlineData(10, 19, 47)]
    [InlineData(55, 57, 24)]
    [InlineData(64, 66, 24)]
    [InlineData(96, 99, 48)]
    public void FileStageReachesItsEndpointOnlyOnTheLastFrame(int start, int end, int frames)
    {
        Assert.Equal(start, ProgressBands.FramePercent(start, end, 0, frames));
        Assert.InRange(ProgressBands.FramePercent(start, end, frames - 1, frames), start, end - 1);
        Assert.Equal(end, ProgressBands.FramePercent(start, end, frames, frames));
        Assert.Equal(end, ProgressBands.FramePercent(start, end, frames + 1, frames));
    }

    [Fact]
    public void TwoOverlappingBatchesDoNotCountOffsetsOrOverwriteShrinkCounters()
    {
        var sink = new Sink();
        var progress = new ParallelUpscaleProgress([560, 520], 19, 66, (n, t) => "", sink);
        var first = progress.ForBatch(0);
        var second = progress.ForBatch(1);
        second.Report((66, "超分 第 25 帧 / 共 520 帧"));
        Assert.Equal("超分 第 25 帧 / 共 1080 帧", sink.Values[^1].msg);
        first.Report((38, "超分 第 560 帧 / 共 560 帧"));
        second.Report((66, "超分 第 520 帧 / 共 520 帧"));
        second.Report((66, "超分 缩放回 2x 第 4 帧 / 共 520 帧"));
        Assert.Equal("超分 缩放回 2x 第 4 帧 / 共 1080 帧", sink.Values[^1].msg);
        first.Report((66, "超分 缩放回 2x 第 9 帧 / 共 560 帧"));
        Assert.Equal("超分 缩放回 2x 第 13 帧 / 共 1080 帧", sink.Values[^1].msg);
        second.Report((66, "超分 缩放回 2x 第 1 帧 / 共 520 帧"));
        Assert.Equal(sink.Values[^2], sink.Values[^1]);
        progress.Finish(0);
        progress.Finish(1);
        Assert.Equal((66, "超分 已处理 1080 帧 / 共 1080 帧"), sink.Values[^1]);
    }

    [Fact]
    public void ConcurrentProgressIsMonotoneEvenIfCallbacksArriveOutOfOrder()
    {
        var sink = new Sink();
        var progress = new ParallelUpscaleProgress([40, 40], 10, 75, (_, _) => "", sink);
        var batches = new[] { progress.ForBatch(0), progress.ForBatch(1) };
        Parallel.For(0, 80, i => batches[i % 2].Report((0, $"超分 第 {1 + i / 2} 帧 / 共 40 帧")));
        Assert.True(sink.Values.Zip(sink.Values.Skip(1)).All(x => x.First.pct <= x.Second.pct));
        Assert.Equal(75, progress.Percent);
        Assert.EndsWith("80 帧 / 共 80 帧", sink.Values[^1].msg);
    }
}
