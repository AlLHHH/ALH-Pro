using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionAlhSamplerTests
{
    private static bool Supported => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("alhframe.dll", EntryPoint = "alh_interp_planes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InterpolatePlanes(AlhFrameSampler context,
        byte[] y0, byte[] u0, byte[] v0, byte[] y1, byte[] u1, byte[] v1,
        int count, IntPtr times, [In, Out] byte[] output, nuint capacity);

    // Moving coloured patch, static fine overlay and nonuniform background in I420.
    private static byte[] Frame(int w, int h, int k)
    {
        int size = w * h;
        byte[] frame = new byte[size * 3 / 2];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int u = x - 13 * k, v = y - 3 * k;
            bool moving = u >= w / 6 && u < 2 * w / 3 && v >= h / 8 && v < h * 4 / 5;
            int value = moving ? 25 + (u * 7 + v * 9) % 202
                               : 50 + (x / 14 + y / 12) % 2 * 29 + (x + y * 3) % 91;
            frame[y * w + x] = (byte)(y >= h / 2 && y < h / 2 + 6 && x % 4 < 2 ? 236 : value);
            if (((x | y) & 1) != 0) continue;
            int i = size + y / 2 * (w / 2) + x / 2;
            frame[i] = (byte)(moving ? 75 : 100 + (x * 2 + y) % 42);
            frame[i + size / 4] = (byte)(moving ? 192 : 156 - (x + y * 2) % 42);
        }
        return frame;
    }

    // Golden hashes of every Y/U/V byte from the original g83c733a7 ABI 2 DLL.
    // Cover the quarter grid, fractional dimensions, half grid and full grid.
    [Theory]
    [InlineData(320, 240, 2, "7308B7850B9B6A98F41B6A536ECDE77EDC6E3B21CABC517828F7C395F19C27C0")]
    [InlineData(320, 240, 4, "44C6319FE48BF30A5F8226858472E2F6B5AFC36C0A008F6672085C61BBC1E392")]
    [InlineData(320, 240, 6, "BDDB70C88FB47B352CBBF332E1563B70093D4E0B728DB04F60CFE18AFFDE6D39")]
    [InlineData(326, 242, 6, "056982ACC291841D5EDDAB439A3FF2AB0BF1B7C21CE034571E1911EFA21CC6F4")]
    [InlineData(192, 128, 4, "D45D4D364D5FEF03E5BA3774304AA4026C58A518C683C7AD68A493D49035B75E")]
    [InlineData(110, 82, 2, "F983C6A1CF3A665BF6B1BA16E0AB0D5E3218DEB4B5EA6732C61857AC30F60237")]
    // Small, ultra-wide/tall and unaligned even dimensions from original g83c733a7 ABI 2 DLL.
    [InlineData(2, 2, 4, "CBE04E7FE685A73080E61EBF6E32FC7EF51E374D78FCBDD913612DFFBE539B2B")]
    [InlineData(16, 16, 4, "F280316E8FE9FA7DDD12D459CE2003134899E03582548E7101263CAD990C7F01")]
    [InlineData(32, 32, 4, "0AB0FB730A6C173C77312BFD3B2A84902ED054977F8FFB3B260FF961604C9A24")]
    [InlineData(64, 64, 4, "83165A386FB14E45353D53703E05C36B43DBCFB36E50A1067C26752099FEBDE5")]
    [InlineData(642, 362, 4, "BC8B63DD6F7E1E911F149EFEF7E28C94BF831D030143FE45CE8F682320ADF01F")]
    [InlineData(854, 480, 4, "DE0869896F4E0DB70FAAC63C9A2A19EFA4C12E2472B168D58F7806E5D7AEDFB5")]
    [InlineData(1282, 722, 4, "73CD9FF5DAA10CA110E00CEBB15BB81EE00D206D48A54F5BF819EEABCAD9BF33")]
    [InlineData(2560, 32, 4, "8246E274452F76928160E94C79C2FAC87E6BE9F8EF0AD37ABB3987D83606122B")]
    [InlineData(32, 2560, 4, "9588CAEA570DBA44E2D56E5D8FA070CCFF90C9C5160F15133CE2F3E6B3C6F9B5")]
    public void FractionalPhasesMatchOriginalSampler(int w, int h, int count, string expected)
    {
        if (!Supported) return;
        using var sampler = new AlhFrameSampler(w, h);
        float[] phases = count switch
        {
            2 => [.12731f, .87361f],
            4 => [.0351f, .17177f, .81934f, .9447f],
            _ => [.0123f, .15427f, .24163f, .7231f, .81876f, .95142f]
        };
        int bytes = w * h * 3 / 2 * count;
        byte[] output = new byte[bytes + 19];
        Array.Fill(output, (byte)0xa5);
        sampler.Sample(Frame(w, h, 0), Frame(w, h, 1), phases, output);
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(output.AsSpan(0, bytes))));
        Assert.True(output.AsSpan(bytes).IndexOfAnyExcept((byte)0xa5) < 0);
    }

    [Fact]
    public void CutResetsMotionPriorAndPreservesPhaseOrder()
    {
        if (!Supported) return;
        const int w = 320, h = 240, bytes = w * h * 3 / 2;
        using var sampler = new AlhFrameSampler(w, h);
        using var fresh = new AlhFrameSampler(w, h);
        byte[] a = Frame(w, h, 0), b = Frame(w, h, 1), c = Frame(w, h, 2);
        float[] phases = [.0351f, .17177f, .81934f, .9447f];
        byte[] expected = new byte[bytes * 4], actual = new byte[bytes * 4];
        sampler.Sample(a, b, phases, actual);
        sampler.Sample(b, c, phases, actual);
        Assert.Equal("6EE095E513370BEA2270758D955BF41DF5D7ED7F2A8E11C0EDA27273C833CEEC",
            Convert.ToHexString(SHA256.HashData(actual)));
        sampler.Reset();
        sampler.Sample(b, c, [phases[2], phases[0], phases[2], phases[1]], actual);
        fresh.Sample(b, c, phases, expected);
        int[] order = [2, 0, 2, 1];
        for (int i = 0; i < order.Length; ++i)
            Assert.True(actual.AsSpan(bytes * i, bytes).SequenceEqual(expected.AsSpan(bytes * order[i], bytes)));
    }

    [Fact]
    public void InvalidInputCannotWritePastTheRequestedFrames()
    {
        if (!Supported) return;
        using var sampler = new AlhFrameSampler(32, 32);
        byte[] a = Frame(32, 32, 0), b = Frame(32, 32, 1);
        byte[] dst = new byte[a.Length * 2];
        Assert.Throws<ArgumentException>(() => sampler.Sample(a, b, [.1f, .3f, .7f, .9f], dst));
        Assert.Throws<InvalidDataException>(() => sampler.Sample(a, b, [.2f, float.NaN], dst));
        Assert.True(dst.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        sampler.Sample(a, b, [], []);
        Assert.Throws<InvalidOperationException>(() => new AlhFrameSampler(33, 32));
        Assert.Throws<InvalidOperationException>(() => new AlhFrameSampler(32, 33));
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 7)]
    public void NativeUniformPhasesRespectCapacityAndMatchExplicitPhases(bool stationary, int count)
    {
        if (!Supported) return;
        const int w = 110, h = 82, area = w * h, v = area + area / 4;
        using var sampler = new AlhFrameSampler(w, h);
        byte[] a = Frame(w, h, 0), b = stationary ? a : Frame(w, h, 1);
        byte[] actual = new byte[a.Length * count], expected = new byte[actual.Length];
        int Run(int n) => InterpolatePlanes(sampler, a, a[area..v], a[v..], b, b[area..v], b[v..],
            n, IntPtr.Zero, actual, (nuint)actual.Length);

        Array.Fill(actual, (byte)0xa5);
        Assert.Equal(-4, Run(int.MaxValue)); // ALH_ERR_CAP before phase generation or output writes
        Assert.True(actual.AsSpan().IndexOfAnyExcept((byte)0xa5) < 0);
        Assert.Equal(count, Run(count));
        sampler.Reset();
        float[] phases = new float[count];
        for (int i = 0; i < count; i++) phases[i] = (i + 1f) / (count + 1);
        sampler.Sample(a, b, phases, expected);
        Assert.True(actual.AsSpan().SequenceEqual(expected));
    }

    [Fact]
    public void IndependentInstancesMatchConcurrently()
    {
        if (!Supported) return;
        const int w = 326, h = 242;
        const string expected = "056982ACC291841D5EDDAB439A3FF2AB0BF1B7C21CE034571E1911EFA21CC6F4";
        byte[] a = Frame(w, h, 0), b = Frame(w, h, 1);
        float[] phases = [.0123f, .15427f, .24163f, .7231f, .81876f, .95142f];
        int bytes = w * h * 3 / 2 * phases.Length;
        Parallel.For(0, 4, _ =>
        {
            using var sampler = new AlhFrameSampler(w, h);
            byte[] output = new byte[bytes];
            for (int r = 0; r < 3; ++r)
            {
                sampler.Reset();
                sampler.Sample(a, b, phases, output);
                Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(output)));
            }
        });
    }
}
