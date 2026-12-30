using System;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class MemoryVideoLimitsTests
{
    [Fact]
    public void RifeBudgetsPaddedRgbAndNativeFloatPlanes()
    {
        long bytes = MemoryVideoLimits.EstimateBytes(160, 96, true, 1, 1, 384);
        Assert.Equal(160L * 96 * 9 + 192L * 128 * 17 * 4, bytes);
        Assert.Equal(160L * 96 * 6, MemoryVideoLimits.EstimateBytes(160, 96, false, 1, 1, 384));
    }

    [Fact]
    public void NativeFourTimesWeightCostsMoreEvenForTwoTimesOutput()
    {
        long fast = MemoryVideoLimits.EstimateBytes(1920, 1080, false, 2, 2, 384);
        long wdn = MemoryVideoLimits.EstimateBytes(1920, 1080, false, 2, 4, 384);
        Assert.True(wdn > fast);
        Assert.True(MemoryVideoLimits.EstimateBytes(1920, 1080, false, 2, 4, 128) < wdn);
        Assert.Throws<OverflowException>(() => MemoryVideoLimits.EstimateBytes(int.MaxValue, int.MaxValue, true, 4, 4, 128));
    }

    [Fact]
    public void CurrentFreeRamConstrainsTheJobEvenOnLargeSystems()
    {
        long bytes = MemoryVideoLimits.EstimateBytes(3840, 2160, true, 2, 2, 384);
        Assert.True(bytes > MemoryVideoLimits.BudgetBytes(32L << 30, 1));
        Assert.True(bytes < MemoryVideoLimits.BudgetBytes(32L << 30, 10));
        Assert.Equal(1L << 30, MemoryVideoLimits.BudgetBytes(32L << 30, 10));
        Assert.Equal(512L << 20, MemoryVideoLimits.BudgetBytes(3L << 30, 10));
        Assert.Equal(0, MemoryVideoLimits.BudgetBytes(8L << 30, 0));
    }

    [Theory]
    [InlineData("[out#0/mp4] Error writing trailer: No space left on device", true)]
    [InlineData("av_interleaved_write_frame(): DISK FULL", true)]
    [InlineData("File too large", true)]
    [InlineData("Disk quota exceeded", true)]
    [InlineData("No capable devices found", false)]
    [InlineData("Failed to initialise encoder", false)]
    public void OnlyStorageFailuresSuppressCompatibilityRetry(string line, bool permanent)
        => Assert.Equal(permanent, MemoryVideoLimits.IsStorageFailure(line));

    [Theory]
    [InlineData("realesr-animevideov3", 2, 512, 6.0, 256, 10, 4)]
    [InlineData("realesr-animevideov3", 3, 512, 4.0, 256, 10, 2)]
    [InlineData("realesr-animevideov3", 2, 384, 3.0, 256, 10, 1)]
    [InlineData("realesr-animevideov3", 2, 160, 3.0, 192, 10, 1)]
    [InlineData("realesrgan-x4plus", 4, 512, 6.0, 256, 12, 2)]
    [InlineData("realesrgan-x4plus-anime", 4, 512, 8.0, 256, 12, 2)]
    [InlineData("realesrgan-x4plus", 4, 512, 3.0, 256, 12, 1)]
    [InlineData("models-se:-1", 2, 512, 6.0, 256, 12, 2)]
    public void ResolveTilePlanUsesL2FriendlyTilesAndSafeConcurrency(
        string model, int nativeScale, int baseTile, double vramGb, int expectedTile, int expectedOverlap, int expectedParallel)
    {
        var plan = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", model, nativeScale, baseTile, vramGb);
        Assert.Equal(expectedTile, plan.TileSize);
        Assert.Equal(expectedOverlap, plan.TileOverlap);
        Assert.Equal(expectedParallel, plan.ParallelTiles);

        var (tile, overlap) = MemoryVideoLimits.ResolveTileAndOverlap(
            1920, 1080, "realesrgan", model, nativeScale, baseTile, vramGb);
        Assert.Equal(expectedTile, tile);
        Assert.Equal(expectedOverlap, overlap);
    }

    [Theory]
    [InlineData(24, 2, 47, 48)]
    [InlineData(24, 3, 70, 72)]
    [InlineData(2, 2, 3, 4)]
    [InlineData(24, 2, 40, 40)]
    [InlineData(24, 2, 48, 48)]
    [InlineData(855, 2, 1709, 1710)]
    public void RifeDirectoryInputKeepsOriginalFramesOnIntegerPositions(int n, int m, int logical, int engine)
    {
        int count = MemoryVideoLimits.RifeEngineCount("rife-ncnn-vulkan-2026.exe", n, m, logical);
        Assert.Equal(engine, count);
        Assert.Equal(logical, MemoryVideoLimits.RifeEngineCount("rife-ncnn-vulkan.exe", n, m, logical));
        if (engine > logical)
        {
            Assert.Equal(m - 1, engine - logical);
            for (int i = 0; i < n; i++) Assert.Equal(i, (double)(i * m * n) / count);
        }
    }

    [Theory]
    [InlineData(5, 96, 19)]
    [InlineData(2, 96, 48)]
    [InlineData(4, 96, 24)]
    [InlineData(8, 96, 12)]
    [InlineData(12, 96, 8)]
    [InlineData(16, 96, 6)]
    public void MicroWindowSourceFramesCapsOutputFramesAndKeepsAtLeastTwo(int multiplier, int cap, int expectedSources)
    {
        int sources = MemoryVideoLimits.PlanMicroWindowSourceFrames(multiplier, cap);
        Assert.Equal(expectedSources, sources);
        Assert.True(sources >= 2);
        Assert.True((sources - 1) * multiplier + 1 <= cap);
    }

    private sealed class MemoryVideoOutputException(string message) : System.IO.IOException(message);

    [Fact]
    public void ResolveTilePlanCapsConcurrencyOnNonNvidiaAdapters()
    {
        var nv = MemoryVideoLimits.ResolveTilePlan(1920, 1080, "realesrgan", "realesr-animevideov3", 2, 512, 6.0, preferHighConcurrency: true);
        var other = MemoryVideoLimits.ResolveTilePlan(1920, 1080, "realesrgan", "realesr-animevideov3", 2, 512, 6.0, preferHighConcurrency: false);
        Assert.Equal((256, 10, 4), nv);
        Assert.Equal((256, 10, 2), other);
    }

    [Fact]
    public void PickPipelineExceptionPrioritizesRootCauseOverCascadedCancellation()
    {
        var cancel = new OperationCanceledException("decode canceled");
        var ioErr = new System.IO.IOException("generic io");
        var diskFull = new MemoryVideoOutputException("disk full");

        Assert.Same(diskFull, MemoryVideoLimits.PickPipelineException(new Exception[] { cancel, ioErr, diskFull }, outerCanceled: false));
        Assert.Same(ioErr, MemoryVideoLimits.PickPipelineException(new Exception[] { cancel, ioErr }, outerCanceled: false));
        Assert.Same(cancel, MemoryVideoLimits.PickPipelineException(new Exception[] { diskFull, cancel }, outerCanceled: true));
        Assert.Null(MemoryVideoLimits.PickPipelineException(Array.Empty<Exception>(), outerCanceled: false));
    }
}
