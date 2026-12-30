using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AlhPro.Tests")]

namespace AlhPro.Core;

/// <summary>ALH Frame 5.1 ABI 2. Each video owns an independent flow history; use from one thread per instance.</summary>
internal sealed unsafe class AlhFrameSampler : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "alhframe.dll";
    private readonly int area;

    // Layout from MotionBlur/Native/alh_api.h.
    [StructLayout(LayoutKind.Sequential)]
    private struct Config
    {
        public int Abi, Size, Tier, Width, Height, Threads, Flags;
        public float CutThreshold, DedupThreshold;
        public fixed int Reserved[6];
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr alh_create(ref Config config);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void alh_destroy(IntPtr ctx);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void alh_reset_sequence(AlhFrameSampler ctx);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int alh_interp_planes(AlhFrameSampler ctx, byte* y0, byte* u0, byte* v0,
        byte* y1, byte* u1, byte* v1, int count, float* times, byte* output, nuint capacity);

    internal static int ThreadCount(long area) =>
        area < 4096 ? 1 : Math.Clamp(Environment.ProcessorCount - 1, 1, 8);

    public AlhFrameSampler(int width, int height) : base(true)
    {
        area = checked(width * height);
        var config = new Config
        {
            Abi = 2, Size = sizeof(Config), Tier = 0, Width = width, Height = height,
            Threads = ThreadCount(area),
            Flags = (1 << 1) | (1 << 3), // dedup and shot boundaries handled by caller
            DedupThreshold = -1
        };
        SetHandle(alh_create(ref config));
        if (IsInvalid) throw new InvalidOperationException("ALH Frame 运动模糊初始化失败");
    }

    public void Reset() => alh_reset_sequence(this);
    protected override bool ReleaseHandle() { alh_destroy(handle); return true; }

    public void Sample(byte[] a, byte[] b, float[] phases, byte[] samples)
    {
        int frame = checked(area * 3 / 2);
        if (a.Length < frame || b.Length < frame || samples.Length < checked(phases.Length * frame))
            throw new ArgumentException("ALH Frame 采样缓冲区过小");
        if (phases.Length == 0) return;
        int v = area + area / 4;
        fixed (byte* p = a, q = b, dst = samples)
        fixed (float* times = phases)
        {
            int n = alh_interp_planes(this, p, p + area, p + v, q, q + area, q + v,
                phases.Length, times, dst, (nuint)samples.Length);
            if (n != phases.Length) throw new InvalidDataException($"ALH Frame 运动模糊采样失败 ({n})");
        }
    }
}
