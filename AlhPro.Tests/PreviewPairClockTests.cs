using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class PreviewPairClockTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void One_long_frame_cannot_force_a_seek(int sign)
    {
        var clock = new PreviewPairClock();
        long now = 0;
        foreach (var delta in new[] { 0.01, 0.125, 0.017, -0.4, 0.01, 0.42, -0.45, 0.007 })
        {
            clock.Observe(sign * delta, now += 50);
            Assert.False(clock.NeedsRealignment);
        }
    }

    [Theory]
    [InlineData(0.123)]
    [InlineData(-0.125)]
    public void A_stable_bias_causes_only_one_correction_per_loop(double delta)
    {
        var clock = new PreviewPairClock();
        for (long t = 0; t <= 2500; t += 50)
        {
            clock.Observe(delta, t);
            Assert.Equal(t == 100, clock.NeedsRealignment);
        }
        // A decoder fault must remain recoverable even after the one small correction.
        for (long t = 2550; t <= 2650; t += 50) clock.Observe(0.50, t);
        Assert.True(clock.NeedsRealignment);
        clock.Reset();
        for (long t = 4500; t <= 4600; t += 50) clock.Observe(delta, t);
        Assert.True(clock.NeedsRealignment);
    }

    [Fact]
    public void Transient_drift_sign_changes_and_gaps_do_not_seek_short_previews()
    {
        var clock = new PreviewPairClock();
        foreach (var (time, drift) in new[] { (0, .125), (50, .125), (100, -.125), (150, -.125),
                                             (400, -.125), (450, .05), (500, .075), (550, .07) })
        {
            clock.Observe(drift, time);
            Assert.False(clock.NeedsRealignment);
        }
    }

    [Fact]
    public void View_changes_and_user_seeks_clear_partial_evidence_of_drift()
    {
        var clock = new PreviewPairClock();
        clock.Observe(0.101, 0);
        clock.Observe(0.102, 50);
        clock.Reset();
        clock.Observe(0.104, 100);
        Assert.False(clock.NeedsRealignment);
        clock.Observe(0.015, 150);
        clock.Observe(0.104, 200);
        Assert.False(clock.NeedsRealignment);
    }

    [Fact]
    public void Large_error_needs_consistent_samples_and_respects_the_cooldown()
    {
        var clock = new PreviewPairClock();
        for (long t = 0; t <= 1600; t += 50)
        {
            clock.Observe(0.55, t);
            Assert.Equal(t == 100 || t == 1600, clock.NeedsRealignment);
        }
        clock.Observe(double.NaN, 1650);
        Assert.False(clock.NeedsRealignment);
    }

    [Fact]
    public void A_stale_tail_position_after_looping_cannot_release_the_original_early()
    {
        Assert.False(PreviewPairClock.CanResumeOriginal(2.91, 3, 50));
        Assert.False(PreviewPairClock.CanResumeOriginal(0, 3, 100));
        Assert.True(PreviewPairClock.CanResumeOriginal(0.042, 3, 150));
        Assert.True(PreviewPairClock.CanResumeOriginal(0, 3, 350));
    }

    [Fact]
    public void Delayed_seek_verification_belongs_only_to_the_latest_request_for_that_player()
    {
        var coalescer = new SeekCoalescer();
        var original = new object();
        var effect = new object();
        Assert.False(coalescer.InFlight(original, 0));
        Assert.Equal(0, coalescer.TrackedKeys);
        coalescer.Request(original, 1, true, 1, 0, immediate: true);
        coalescer.Request(effect, 1, true, 1, 0, immediate: true);
        long first = coalescer.CurrentRevision(original);
        long other = coalescer.CurrentRevision(effect);
        Assert.True(coalescer.CanVerify(original, first));
        Assert.Equal(SeekCoalescer.Decision.Parked, coalescer.Request(original, 2, true, 4, 0));
        Assert.False(coalescer.CanVerify(original, first));
        Assert.True(coalescer.CanVerify(effect, other));
        coalescer.NotePosition(original, 1, 50);
        coalescer.Request(original, 2, true, 51, 1, immediate: true);
        Assert.False(coalescer.CanVerify(original, first));
        var second = coalescer.CurrentRevision(original);
        coalescer.ClearAll();
        coalescer.Request(original, 2, true, 55, 1, immediate: true);
        Assert.False(coalescer.CanVerify(original, second));
        Assert.False(coalescer.CanVerify(effect, other));
        Assert.True(coalescer.CanVerify(original, coalescer.CurrentRevision(original)));
    }
}
