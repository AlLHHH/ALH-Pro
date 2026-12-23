using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class MemoryFramePlanTests
{
    private static List<MemoryFramePlan.Slot> Render(MemoryFramePlan p, int cutAfter = -1)
    {
        var result = new List<MemoryFramePlan.Slot>();
        for (int i = 0; i < p.Kept.Count; i++)
            result.AddRange(p.ForPair(i, result.Count, i == cutAfter));
        Assert.Equal(p.Count, result.Count);
        return result;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public void MultipliersProduceExactCadenceAndHoldLastFrame(int multiplier)
    {
        var p = new MemoryFramePlan([0, 100_000, 200_000, 300_000], [0, 1, 2, 3], 400_000,
            10, true, multiplier, null, false);
        var slots = Render(p);
        Assert.Equal(4 * multiplier, slots.Count);
        Assert.Equal(1f / multiplier, slots[1].Fraction, 4);
        Assert.Equal(0f, slots[multiplier].Fraction);
        Assert.All(slots.TakeLast(multiplier), s => Assert.Equal(0f, s.Fraction));
        Assert.True(slots.Zip(slots.Skip(1)).All(x => x.First.PtsUs < x.Second.PtsUs));
        Assert.False(p.Timed);
    }

    [Fact]
    public void DroppedPicturesDoNotCompressTimeOrCrossCuts()
    {
        var plan = new MemoryFramePlan([0, 100_000, 200_000, 300_000], [0, 2, 3],
            400_000, 10, true, 2, null, false);
        var slots = Render(plan, cutAfter: 1);
        Assert.Equal(0.5f, slots[2].Fraction);
        Assert.Equal(0.75f, slots[3].Fraction);
        Assert.Equal(0f, slots[5].Fraction);
        Assert.Equal(350_000L, slots[^1].PtsUs);
    }

    [Fact]
    public void VfrPreservesEveryKeptTimestampAndTail()
    {
        long[] times = [0, 40_000, 99_999, 500_001, 875_000];
        var plan = new MemoryFramePlan(times, [0, 2, 3], 1_000_000, 30, false, 16, 240, false);
        Assert.True(plan.Timed);
        Assert.Equal(new long[] { 0, 99_999, 500_001 }, Render(plan).Select(x => x.PtsUs));
        Assert.Equal(1_000_000L, plan.DurationUs);
        var all = new MemoryFramePlan(times, [0, 1, 2, 3, 4], 1_000_000, 30, false, 2, null, false);
        Assert.True(all.Timed);
        Assert.Equal(times, Render(all).Select(x => x.PtsUs));
    }

    [Theory]
    [InlineData(23.976, 72)]
    [InlineData(60, 180)]
    [InlineData(8.5, 26)]
    [InlineData(2, 6)]
    public void TargetOverridesMultiplierAndContentBase(double rate, int expected)
    {
        var plan = new MemoryFramePlan([0, 40_000, 99_999, 1_625_000, 2_750_000],
            [0, 1, 3, 4], 3_000_000, 24, true, 16, rate, true);
        var slots = Render(plan);
        Assert.Equal(expected, slots.Count);
        Assert.Equal(rate, plan.Rate);
        Assert.True(slots[^1].PtsUs < plan.DurationUs);
    }

    [Fact]
    public void ContentBaseUsesKeptCountOnlyWhenSelected()
    {
        var plan = new MemoryFramePlan([0, 125_000, 250_000, 375_000], [0, 2], 500_000, 8, true, 2, null, true);
        Assert.Equal(8, plan.Rate);
        Assert.Equal(4, Render(plan).Count);
    }

    [Fact]
    public void GridNeverLosesEndsOrEmitsOutOfRangeRoundedIndex()
    {
        Assert.Equal(new[] { 0, 1, 3, 5, 6 }, MemoryFramePlan.Grid(7, 2, 1));
        Assert.Equal(new[] { 0, 2, 5, 7 }, MemoryFramePlan.Grid(8, 2.5, 0));
        Assert.Equal(new[] { 0 }, MemoryFramePlan.Grid(1, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryFramePlan.Grid(8, double.NaN, 0));
    }

    [Fact]
    public void RejectBadSourceClockBeforeWritingOutput()
    {
        static MemoryFramePlan Bad(long[] t, int[] k) => new(t, k, 300_000, 10, false, 1, null, false);
        Assert.Throws<InvalidDataException>(() => Bad([], []));
        Assert.Throws<InvalidDataException>(() => Bad([0, 0], [0, 1]));
        Assert.Throws<InvalidDataException>(() => Bad([0, 200_000, 100_000], [0, 2]));
        Assert.Throws<InvalidDataException>(() => Bad([0, 300_000], [0]));
        Assert.Throws<InvalidDataException>(() => Bad([0, 100_000], [0, 2]));
        Assert.Throws<InvalidDataException>(() => Bad([0, 100_000], [1]));
    }
}
