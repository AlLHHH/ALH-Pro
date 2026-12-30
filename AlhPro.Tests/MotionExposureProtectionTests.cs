using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionExposureProtectionTests
{
    private static byte[] Gray(int w, int h, Func<int, int, int> value)
    {
        var frame = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int p = (y * w + x) * 3;
            frame[p] = frame[p + 1] = frame[p + 2] = (byte)value(x, y);
        }
        return frame;
    }

    // Inject deterministic phases through the same RGB -> I420 -> RGB path
    // as the renderer. Inspect both sides, including the deferred exposure.
    private static (byte[] First, byte[] Last) Pair(int w, int h, byte[] a, byte[] b,
        Func<float, byte[]> phase, int protect, int suppress, int direction = 2,
        int sampling = 0, long interval = 40_000)
    {
        using var processor = new MotionBlurProcessor(w, h, 25,
            new(1, 80, 100, direction, protect, suppress, sampling),
            (_, _, t, dst) => phase(t).CopyTo(dst, 0));
        Assert.False(processor.Push(a, 0, default));
        Assert.True(processor.Push(b, interval, default));
        var first = processor.Output.ToArray();
        Assert.True(processor.Flush(default));
        Assert.Equal(interval, processor.OutputPtsUs);
        return (first, processor.Output.ToArray());
    }

    [Fact]
    public void FourArgumentsUseTheSameDefaultsAsExplicitSettings()
    {
        var defaults = new MotionBlurSettings(1, 80, 90, 2);
        Assert.Equal(new MotionBlurSettings(1, 80, 90, 2, 50, 60, 0), defaults);
        var custom = new MotionBlurSettings(0, 75, 60, 1, -3, 400, 2);
        Assert.Equal(0, custom.StaticProtection);
        Assert.Equal(100, custom.GhostSuppression);
        Assert.Contains("静态保护 0%", custom.ToString());
        Assert.Contains("重影抑制 100%", custom.ToString());
        Assert.Contains("精细", custom.ToString());
        Assert.Equal(0, new MotionBlurSettings(0, 50, 50, 1, 20, 30, 17).Sampling);
    }

    [Fact]
    public void NoisyStaticStrokeIsGraduallyRestoredAtBothEnds()
    {
        const int w = 64, h = 32;
        byte[] Stroke(int value) => Gray(w, h, (x, _) => x == 19 ? value : 220);
        byte[] a = Stroke(20), b = Stroke(28), smeared = Stroke(164);
        var old = Pair(w, h, a, b, _ => smeared, 0, 0);
        var mid = Pair(w, h, a, b, _ => smeared, 50, 0);
        var full = Pair(w, h, a, b, _ => smeared, 100, 0);
        int p = (16 * w + 19) * 3;
        // The legacy gate gives a difference of 8 five eighths weight.
        Assert.Equal(65, old.First[p]);
        Assert.Equal(71, old.Last[p]);
        Assert.InRange(mid.First[p], 21, old.First[p] - 1);
        Assert.InRange(mid.Last[p], 29, old.Last[p] - 1);
        Assert.Equal(a, full.First);
        Assert.Equal(b, full.Last);
    }

    [Fact]
    public void StationaryColourStrokePreservesAllRgbChannels()
    {
        const int w = 32, h = 12;
        byte[] Stroke(byte r, byte g, byte b)
        {
            var rgb = Gray(w, h, (_, _) => 230);
            for (int y = 0; y < h; y++)
            for (int x = 6; x < 8; x++)
            {
                int p = (y * w + x) * 3;
                rgb[p] = r;
                rgb[p + 1] = g;
                rgb[p + 2] = b;
            }
            return rgb;
        }
        byte[] a = Stroke(210, 35, 30), b = Stroke(209, 47, 48), faded = Stroke(210, 174, 162);
        var off = Pair(w, h, a, b, _ => faded, 0, 0);
        var on = Pair(w, h, a, b, _ => faded, 100, 0);
        Assert.NotEqual(a[19], off.First[19]);
        Assert.Equal(a, on.First);
        Assert.Equal(b, on.Last);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ReversedPhasesPullTowardTheirOwnSourceWithoutDisturbingValidMotion(int direction)
    {
        const int w = 16, h = 12;
        byte[] Patches(int bad, int good) =>
            Gray(w, h, (x, _) => x is >= 2 and <= 4 ? bad : x is >= 10 and <= 12 ? good : 40);
        byte[] a = Patches(40, 40), b = Patches(140, 140);
        byte[] Phase(float t) => Patches(t < .5 ? 140 : 40, 40 + (int)Math.Round(100 * t));
        var off = Pair(w, h, a, b, Phase, 0, 0, direction);
        var mid = Pair(w, h, a, b, Phase, 0, 40, direction);
        var on = Pair(w, h, a, b, Phase, 0, 100, direction);
        const int bad = 3 * 3, good = 11 * 3;
        Assert.Equal(a[bad], on.First[bad]);
        Assert.Equal(b[bad], on.Last[bad]);
        Assert.Equal(off.First[good], on.First[good]);
        Assert.Equal(off.Last[good], on.Last[good]);
        if (direction != 1)
        {
            Assert.InRange(mid.First[bad], a[bad] + 1, off.First[bad] - 1);
            Assert.True(on.First[good] > a[good]);
        }
        else Assert.Equal(a, on.First);
        if (direction != 0)
        {
            Assert.InRange(mid.Last[bad], off.Last[bad] + 1, b[bad] - 1);
            Assert.True(on.Last[good] < b[good]);
        }
        else Assert.Equal(b, on.Last);
    }

    [Fact]
    public void AnIsolatedBadMiddlePhaseCanHideInsideTheAverage()
    {
        const int w = 16, h = 12;
        byte[] Patch(int level) => Gray(w, h, (x, _) => x is >= 3 and <= 6 ? level : 40);
        byte[] a = Patch(40), b = Patch(140);
        byte[] Bad(float t) => Patch(t is > .4f and < .5f ? 240 : 40 + (int)Math.Round(t * 100));
        var old = Pair(w, h, a, b, Bad, 0, 0);
        var guarded = Pair(w, h, a, b, Bad, 0, 100);
        int p = (6 * w + 4) * 3;
        Assert.InRange(old.First[p], 65, 89);
        Assert.Equal(40, guarded.First[p]);
        Assert.Equal(old.Last[p], guarded.Last[p]);
        Assert.True(guarded.Last[p] < 140);
    }

    [Fact]
    public void ARealLineCrossingMatchingBackgroundSurvivesBothProtections()
    {
        const int w = 16, h = 12;
        byte[] Line(int pos) => Gray(w, h, (x, _) => x == pos ? 20 : 210);
        var (first, last) = Pair(w, h, Line(6), Line(8),
            t => Line(6 + (int)Math.Round(t * 2)), 100, 100);
        int p = (6 * w + 7) * 3;
        Assert.InRange(first[p], 30, 190);
        Assert.Equal(first[p], last[p]);
        Assert.Equal(210, first[p - 9]);
    }

    [Fact]
    public void UnmatchedRevealOnSharedBackgroundIsSuppressedWithoutAFullFrameCut()
    {
        const int w = 64, h = 64;
        byte[] Scene(float t) => Gray(w, h, (x, y) => x < 32 ? 220 :
            220 - (int)Math.Round(t * ((y & 4) == 0 ? 100 : 60)));
        byte[] a = Scene(0), b = Scene(1);
        var old = Pair(w, h, a, b, Scene, 0, 0);
        var guarded = Pair(w, h, a, b, Scene, 50, 60);
        int p = (16 * w + 48) * 3;
        Assert.True(a[p] - old.First[p] > 8);
        Assert.True(b[p] + 8 < old.Last[p]);
        Assert.InRange(a[p] - guarded.First[p], 0, (a[p] - old.First[p]) / 2);
        Assert.InRange(guarded.Last[p] - b[p], 0, (old.Last[p] - b[p]) / 2);
        Assert.Equal(a[0], guarded.First[0]);
        Assert.Equal(b[0], guarded.Last[0]);
    }

    [Fact]
    public void CoherentPanKeepsMostOfItsExposureEvenAtFullProtection()
    {
        const int w = 128, h = 64;
        byte[] Pan(float t) => Gray(w, h, (x, _) =>
        {
            int u = x - (int)Math.Round(t * 8);
            return u is >= 36 and < 84 ? 180 : 36;
        });
        byte[] a = Pan(0), b = Pan(1);
        var old = Pair(w, h, a, b, Pan, 0, 0);
        var guarded = Pair(w, h, a, b, Pan, 100, 100);
        int Energy(byte[] frame) => frame.Select((v, i) => Math.Abs(v - a[i])).Sum();
        int delta = Energy(old.First);
        Assert.True(delta > 1000);
        Assert.InRange(Energy(guarded.First), delta * 2 / 3, delta);
        Assert.Equal(180, guarded.First[3 * 50]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void TinyVfrFrameRemainsNeutralAndUsesTheShorterExposure(int sampling)
    {
        byte[] Ramp(float t) => Gray(2, 2, (_, _) => 40 + (int)Math.Round(t * 40));
        var (first, last) = Pair(2, 2, Ramp(0), Ramp(1), Ramp, 100, 100,
            sampling: sampling, interval: 80_000);
        Assert.All(first, v => Assert.Equal(42, v));
        Assert.All(last, v => Assert.Equal(78, v));
    }

    // SHA-256 over the three RGB outputs of the original serial renderer.
    // The changing colour pattern crosses band and partial confidence cells,
    // and neither chroma plane ends on a whole band.
    [Theory]
    [InlineData(2, 0, "91126B0FB59FF417B3D27633DAC13476D47C1548B2E06947351372FEAE8E4BBE")]
    [InlineData(0, 2, "15027AC1B06E58DD44B6E28D9D86AB4AF51E2A0A86FD2C540053592877B58215")]
    [InlineData(1, 1, "951C73FA938C11638482A8D31DB0FB39E4578A1520F443C0344C7CBAD04484CA")]
    public void LargeVfrSequenceMatchesSerialBytesIncludingDeferredTail(int direction, int sampling, string digest)
    {
        const int w = 642, h = 638;
        static void Paint(byte[] rgb, int shift)
        {
            int i = 0;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int z = (x + 3 * y + shift * (1 + (x / 53 + y / 47) % 3)) & 63;
                rgb[i++] = (byte)(40 + 2 * z);
                rgb[i++] = (byte)(30 + ((3 * z + x) & 127));
                rgb[i++] = (byte)(210 - 2 * z);
            }
        }
        int offset = 0;
        using var processor = new MotionBlurProcessor(w, h, 25,
            new(1, 80, 90, direction, 50, 60, sampling),
            (_, _, t, dst) => Paint(dst, offset + (int)Math.Round(11d * t)));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rgb = new byte[w * h * 3];
        Paint(rgb, 0);
        Assert.False(processor.Push(rgb, 0, default));
        foreach (long pts in new long[] { 40_000, 100_000 })
        {
            Paint(rgb, offset + 11);
            Assert.True(processor.Push(rgb, pts, default));
            hash.AppendData(processor.Output);
            offset += 11;
        }
        Assert.True(processor.Flush(default));
        hash.AppendData(processor.Output);
        Assert.Equal(digest, Convert.ToHexString(hash.GetHashAndReset()));
    }

    [Fact]
    public void CancellationAtTheStartOfLargeIntegrationPreservesTheToken()
    {
        const int w = 640, h = 640;
        using var cts = new CancellationTokenSource();
        using var processor = new MotionBlurProcessor(w, h, 25, new(1, 80, 90, 2),
            rife: null, rifePair: (_, _, _, _, _, _) => cts.Cancel());
        Assert.False(processor.Push(Gray(w, h, (_, _) => 60), 0, cts.Token));
        var ex = Assert.Throws<OperationCanceledException>(() =>
            processor.Push(Gray(w, h, (_, _) => 80), 40_000, cts.Token));
        Assert.Equal(cts.Token, ex.CancellationToken);
    }

    [Fact]
    public void NewDefaultRateIsFiftyFiveAndExplicitRatesRemainUnchanged()
    {
        Assert.Equal(55, MotionBlurSettings.DefaultRate);
        Assert.Equal(90, new MotionBlurSettings(0, 90, 80, 2).Rate);
        Assert.False(new MotionBlurSettings(0, 0, 80, 2).Active);
    }

    // 覆盖极窄、32 像素边界、空尾格（含最右下角）、显式 90 模糊率及持续/脉冲离群点混合场景的逐字节 SHA-256。
    [Theory]
    [InlineData(2, 34, 90, 90, 2, 50, 60, 6, 0, "BC87E4E9A3EDB73A6C5698E26CF086D649EFC2E5385018A805FC5308D04C501A")]
    [InlineData(34, 2, 90, 90, 2, 50, 60, 6, 0, "F754A00B4BF997E5B1C3A51776167B2ED29713D01E5907EFD37C1FC11D0BE77F")]
    [InlineData(30, 32, 90, 90, 2, 50, 60, 4, 0, "FE248C1AA382307598CB7124C16F14EF18354379D258A591E26D42DBD623D876")]
    [InlineData(32, 30, 90, 90, 2, 50, 60, 4, 0, "841FE7067C2B9DF1F29EA0492148380821A685A09929083E2788D4591C280E64")]
    [InlineData(32, 32, 90, 90, 2, 50, 60, 6, 0, "F11DF0DD9E56CB1733773D7A69CB64AD01A34AB9726FC343F5C85CD9C2AB6004")]
    [InlineData(32, 34, 90, 90, 2, 50, 60, 6, 0, "A14E13AB341EB0C4DAB9006DF1D8DB0CB39795B4F8EE0F4D20F2041BDF1AA93B")]
    [InlineData(34, 32, 90, 90, 2, 50, 60, 6, 0, "C1F6337E2D4242259C7744FA82F5B8E4A6428B5F2F2D67763FCB4B4C9D414709")]
    [InlineData(34, 34, 90, 90, 2, 50, 60, 6, 0, "4C95FC9E000D1E42CD1BABD90D8A2FF031C8D94154EC68E2D9CE0FE354B1989A")]
    [InlineData(36, 36, 90, 90, 2, 50, 60, 4, 0, "2BE5E185AB2F2933B5E94A5CA8B92DF45A6D4B6F5F90AFDB39FB18345C0C2AED")]
    [InlineData(38, 38, 90, 90, 2, 50, 60, 4, 0, "F0C378ABBF91FA0AA29D58CB46CFD64D525538D65F3B48DD9B67258B77FBAB8B")]
    [InlineData(66, 66, 90, 90, 2, 50, 60, 6, 0, "D4DFA8AFA6B8287F9DC265F929DAEB0963CD524494F98458973FC39CB4263DD4")]
    [InlineData(34, 200, 90, 90, 2, 50, 60, 4, 0, "DEF7E7159B9C0F29D71A3861D8FBCA70D894CD94B9B2502AD7968A1251AB0391")]
    [InlineData(200, 34, 90, 90, 2, 50, 60, 4, 0, "2B9A83E0DFDB29D16A8007DBB760356A82E69A9DE4CCBE7DC8C1F1432B032687")]
    [InlineData(66, 66, 90, 100, 2, 50, 60, 6, 1, "FD9A1D152C3CA82BF3A94D2B59689F19B4A5E71F15D1F5589FFFDA2DB664AEE5")]
    [InlineData(128, 98, 90, 90, 2, 50, 60, 6, 2, "C9435B8E5737C4381C292C2AB795918C96B8F1AFD22B0E8397072A81A2D9F736")]
    [InlineData(128, 98, 90, 100, 0, 100, 100, 5, 2, "F9C5CA94F96C3F3B857D34359D253FD386E887434992CF6C15B6348D10B84412")]
    public void BoundaryAndDefault90SequencesMatchOriginalBytes(int w, int h, int rate, int blend,
        int dir, int protect, int suppress, int count, int mode, string digest)
    {
        int area = w * h, size = area * 3 / 2;
        var a = new byte[size];
        var b = new byte[size];
        var c = new byte[size];
        var samples = new byte[size * count];
        void Fill(byte[] dst, int off, int sh)
        {
            if (mode == 1)
            {
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    bool fg = x >= w / 3 + sh && x < w * 2 / 3 + sh && y >= h / 4 && y < h * 3 / 4;
                    dst[off + y * w + x] = fg ? (byte)(40 + (((x - sh) * 5 + y * 3) & 191)) : (byte)(120 + ((x + y + sh) & 1));
                }
                for (int i = area; i < size; i++) dst[off + i] = (byte)(128 + ((i + sh) & 1));
            }
            else if (mode == 2)
            {
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int z = ((x + sh) + 3 * y + ((x + sh) / 53 + y / 47) * 11) & 63;
                    dst[off + y * w + x] = (byte)(48 + 2 * z);
                }
                int u = off + area, v = u + area / 4;
                for (int y = 0; y < h / 2; y++)
                for (int x = 0; x < w / 2; x++)
                {
                    int z = ((x + sh / 2) * 3 + y * 5) & 63;
                    dst[u + y * (w / 2) + x] = (byte)(80 + z);
                    dst[v + y * (w / 2) + x] = (byte)(180 - z);
                }
            }
            else
            {
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    dst[off + y * w + x] = (byte)(24 + (((x + sh) * 9 + y * 11 + (x * y) / Math.Max(1, w)) & 191));
                for (int i = area; i < size; i++)
                    dst[off + i] = (byte)(48 + ((i * 23 + sh * 13) & 159));
            }
        }
        Fill(a, 0, 0);
        Fill(b, 0, 10);
        Fill(c, 0, 20);
        for (int k = 0; k < count; k++)
            Fill(samples, k * size, mode == 2 ? (k + 1) * 10 / (count + 1) : k + 1);
        if (mode == 2)
        {
            for (int y = 1; y < h - 1; y += 11)
            for (int x = 1; x < w - 1; x += 13)
            {
                int i = y * w + x;
                bool persist = ((x + y) & 1) == 0;
                for (int k = 0; k < count; k++)
                    samples[k * size + i] = (byte)(persist ? 5 : (k == 0 || k == count - 1 ? 5 : 250));
            }
        }

        var exposure = new MotionExposure(w, h, new(1, rate, blend, dir, protect, suppress, 0));
        var output = new byte[size];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool ok1 = exposure.Accumulate(a, b, output, samples, count, default, 1.0);
        Assert.True(ok1);
        hash.AppendData(new[] { (byte)1 });
        hash.AppendData(output);
        bool ok2 = exposure.Accumulate(b, c, output, samples, count, default, 1.0);
        Assert.True(ok2);
        hash.AppendData(new[] { (byte)1 });
        hash.AppendData(output);
        exposure.Finish(c, output, default);
        hash.AppendData(output);
        Assert.Equal(digest, Convert.ToHexString(hash.GetHashAndReset()));
    }
}
