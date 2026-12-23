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
}
