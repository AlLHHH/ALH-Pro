using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ALHPro;

/// <summary>
/// ncnn C API 自定义层 “rife.Warp / ifrnet.Warp” 的纯托管实现。
///
/// 语义（与随包 ncnn 模型逐像素一致）：
///   bottomA = 图像 (w×h×C, float 0..1)
///   bottomB = 光流 (w×h×2, float；channel0=fx, channel1=fy)
///   对每个通道做「按光流的双线性反向采样」，输出同尺寸。
/// 两个模型族的 bottom 顺序不同（RIFE 图像在前，IFRNet 光流在前），
/// 因此这里按通道数 2 自动识别光流张量；识别不了就返回错误，绝不猜。
/// </summary>
internal static unsafe class NcnnWarpLayer
{
    private static readonly ConcurrentDictionary<IntPtr, NcnnNet.CustomLayerContext> LayerLibraries = new();

    private static readonly IntPtr Creator = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)&Create;
    private static readonly IntPtr Destroyer = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&Destroy;

    private static readonly IntPtr LoadParamPtr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)&OnLoadParam;
    private static readonly IntPtr LoadModelPtr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)&OnLoadModel;
    private static readonly IntPtr CreatePipelinePtr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)&OnCreatePipeline;
    private static readonly IntPtr DestroyPipelinePtr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)&OnDestroyPipeline;
    private static readonly IntPtr Forward1Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, int>)&OnForward1;
    private static readonly IntPtr ForwardNPtr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, int, IntPtr, int>)&OnForwardN;
    private static readonly IntPtr ForwardInplace1Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnForwardInplace1;
    private static readonly IntPtr ForwardInplaceNPtr = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, int>)&OnForwardInplaceN;

    internal static IntPtr CreatorPtr => Creator;

    internal static IntPtr DestroyerPtr => Destroyer;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeLayer
    {
        public IntPtr PThis;
        public IntPtr LoadParam;
        public IntPtr LoadModel;
        public IntPtr CreatePipeline;
        public IntPtr DestroyPipeline;
        public IntPtr Forward1;
        public IntPtr ForwardN;
        public IntPtr ForwardInplace1;
        public IntPtr ForwardInplaceN;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static IntPtr Create(IntPtr userdata)
    {
        try
        {
            NcnnNet.CustomLayerContext? ctx = Resolve(userdata);
            if (ctx == null)
            {
                return IntPtr.Zero;
            }
            IntPtr layerPtr = ctx.Lib.LayerCreate();
            if (layerPtr == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            NativeLayer layer = Marshal.PtrToStructure<NativeLayer>(layerPtr);
            layer.LoadParam = LoadParamPtr;
            layer.LoadModel = LoadModelPtr;
            layer.CreatePipeline = CreatePipelinePtr;
            layer.DestroyPipeline = DestroyPipelinePtr;
            layer.Forward1 = Forward1Ptr;
            layer.ForwardN = ForwardNPtr;
            layer.ForwardInplace1 = ForwardInplace1Ptr;
            layer.ForwardInplaceN = ForwardInplaceNPtr;
            Marshal.StructureToPtr(layer, layerPtr, false);
            LayerLibraries[layerPtr] = ctx;
            return layerPtr;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void Destroy(IntPtr layer, IntPtr userdata)
    {
        try
        {
            if (LayerLibraries.TryRemove(layer, out NcnnNet.CustomLayerContext? ctx))
            {
                ctx.Lib.LayerDestroy(layer);
                return;
            }
            Resolve(userdata)?.Lib.LayerDestroy(layer);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnLoadParam(IntPtr layer, IntPtr pd) => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnLoadModel(IntPtr layer, IntPtr mb) => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnCreatePipeline(IntPtr layer, IntPtr opt) => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnDestroyPipeline(IntPtr layer, IntPtr opt) => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnForward1(IntPtr layer, IntPtr bottom, IntPtr top, IntPtr opt) => -1;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnForwardN(IntPtr layer, IntPtr bottoms, int n, IntPtr tops, int n2, IntPtr opt)
    {
        IntPtr top = IntPtr.Zero;
        NcnnLibrary? lib = null;
        try
        {
            if (n < 2 || n2 < 1 || bottoms == IntPtr.Zero || tops == IntPtr.Zero)
            {
                return -1;
            }
            NcnnNet.CustomLayerContext? ctx = ResolveLayer(layer);
            if (ctx == null)
            {
                return -1;
            }
            lib = ctx.Lib;

            IntPtr a = Marshal.ReadIntPtr(bottoms, 0);
            IntPtr b = Marshal.ReadIntPtr(bottoms, IntPtr.Size);
            if (a == IntPtr.Zero || b == IntPtr.Zero)
            {
                return -1;
            }

            int ca = lib.MatGetC(a);
            int cb = lib.MatGetC(b);
            IntPtr image;
            IntPtr flow;
            if (ca == 2 && cb != 2)
            {
                flow = a;
                image = b;
            }
            else if (cb == 2 && ca != 2)
            {
                image = a;
                flow = b;
            }
            else
            {
                // 两个都不是 2 通道或两个都是 2 通道：无法可靠判断，明确失败。
                return -1;
            }

            int w = lib.MatGetW(image);
            int h = lib.MatGetH(image);
            int c = lib.MatGetC(image);
            if (w <= 0 || h <= 0 || c <= 0)
            {
                return -1;
            }
            if (lib.MatGetW(flow) != w || lib.MatGetH(flow) != h || lib.MatGetC(flow) != 2)
            {
                return -1;
            }

            top = lib.CreateMat3D(w, h, c, ctx.Allocator);
            if (top == IntPtr.Zero)
            {
                return -100;
            }
            float* outBase = (float*)lib.MatGetData(top);
            if (outBase == null)
            {
                lib.MatDestroy(top);
                return -100;
            }
            long cstep = (long)(ulong)lib.MatGetCStep(top);
            long plane = (long)w * h;
            if (cstep < plane)
            {
                lib.MatDestroy(top);
                return -1;
            }

            // 先确认所有输入通道指针可用，再并行；任何缺失都明确失败，不写半截结果。
            var imgPtrs = new IntPtr[c];
            for (int q = 0; q < c; q++)
            {
                imgPtrs[q] = lib.MatGetChannelData(image, q);
                if (imgPtrs[q] == IntPtr.Zero)
                {
                    lib.MatDestroy(top);
                    return -1;
                }
            }
            IntPtr fxPtr = lib.MatGetChannelData(flow, 0);
            IntPtr fyPtr = lib.MatGetChannelData(flow, 1);
            if (fxPtr == IntPtr.Zero || fyPtr == IntPtr.Zero)
            {
                lib.MatDestroy(top);
                return -1;
            }

            if (plane >= 65536)
            {
                int bands = Math.Clamp(Environment.ProcessorCount, 2, 16);
                int rowsPerBand = Math.Max(8, (h + bands - 1) / bands);
                int bandCount = (h + rowsPerBand - 1) / rowsPerBand;
                int totalTasks = c * bandCount;
                Parallel.For(0, totalTasks, taskIdx =>
                {
                    int q = taskIdx / bandCount;
                    int b = taskIdx % bandCount;
                    int yStart = b * rowsPerBand;
                    int yEnd = Math.Min(h, yStart + rowsPerBand);
                    WarpChannelRows((float*)imgPtrs[q], (float*)fxPtr, (float*)fyPtr,
                        outBase + q * cstep, w, h, yStart, yEnd);
                });
            }
            else
            {
                for (int q = 0; q < c; q++)
                {
                    WarpChannelRows((float*)imgPtrs[q], (float*)fxPtr, (float*)fyPtr,
                        outBase + q * cstep, w, h, 0, h);
                }
            }

            Marshal.WriteIntPtr(tops, 0, top);
            top = IntPtr.Zero;
            return 0;
        }
        catch
        {
            if (top != IntPtr.Zero && lib != null)
            {
                try { lib.MatDestroy(top); } catch { }
            }
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnForwardInplace1(IntPtr layer, IntPtr bottomTop, IntPtr opt) => -1;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnForwardInplaceN(IntPtr layer, IntPtr bottomTops, int n, IntPtr opt) => -1;

    private static void WarpChannelRows(float* image, float* fx, float* fy, float* output, int w, int h, int yStart, int yEnd)
    {
        int maxX = w - 1;
        int maxY = h - 1;
        for (int y = yStart; y < yEnd; y++)
        {
            int rowOff = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = rowOff + x;
                float sampleX = x + fx[idx];
                float sampleY = y + fy[idx];

                int x0 = (int)sampleX;
                if (sampleX < x0) x0--;
                int y0 = (int)sampleY;
                if (sampleY < y0) y0--;
                float alpha = sampleX - x0;
                float beta = sampleY - y0;

                int cx0 = x0 < 0 ? 0 : (x0 > maxX ? maxX : x0);
                int cy0 = y0 < 0 ? 0 : (y0 > maxY ? maxY : y0);
                int x1 = x0 + 1;
                int y1 = y0 + 1;
                int cx1 = x1 < 0 ? 0 : (x1 > maxX ? maxX : x1);
                int cy1 = y1 < 0 ? 0 : (y1 > maxY ? maxY : y1);

                int r0 = cy0 * w;
                int r1 = cy1 * w;
                float v0 = image[r0 + cx0] * (1f - alpha) + image[r0 + cx1] * alpha;
                float v1 = image[r1 + cx0] * (1f - alpha) + image[r1 + cx1] * alpha;
                output[idx] = v0 * (1f - beta) + v1 * beta;
            }
        }
    }

    private static NcnnNet.CustomLayerContext? Resolve(IntPtr userdata)
    {
        if (userdata == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return GCHandle.FromIntPtr(userdata).Target as NcnnNet.CustomLayerContext;
        }
        catch
        {
            return null;
        }
    }

    private static NcnnNet.CustomLayerContext? ResolveLayer(IntPtr layer)
    {
        if (LayerLibraries.TryGetValue(layer, out NcnnNet.CustomLayerContext? ctx))
        {
            return ctx;
        }
        return null;
    }
}
