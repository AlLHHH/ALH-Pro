using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace ALHPro;

/// <summary>
/// RIFE ncnn 内存补帧。时间步 in2 为与图像同尺寸的 1 通道平面（t 常数），
/// 兼容 v4.6 的 Concat 语义与 v4.13/v4.26 的 BinaryOp 广播；warp 层由 NcnnWarpLayer 注册。
/// </summary>
internal sealed class RifeMemoryInterpolator : IMemoryFrameInterpolator
{
    private readonly NcnnNet _net;
    private readonly MemoryVideoModelOptions _options;
    private NcnnMat? _cachedTimeMat;
    private int _cachedTimeW;
    private int _cachedTimeH;
    private float _cachedTimeVal = float.NaN;
    private bool _disposed;

    internal RifeMemoryInterpolator(MemoryModelProbe probe, MemoryVideoModelOptions options)
    {
        _options = options;
        Engine = probe.Engine;
        Model = probe.Model;
        NcnnLibrary lib = NcnnLibrary.Get(options);
        _net = new NcnnNet(lib, probe.RequiredCustomLayers, options);
        try
        {
            _net.LoadModel(probe.ParamPath!, probe.BinPath!);
            if (_net.InputCount != 3)
            {
                throw new InvalidOperationException($"RIFE 模型输入数异常：期望 3，实际 {_net.InputCount}");
            }
        }
        catch
        {
            _net.Dispose();
            throw;
        }
    }

    public string Engine { get; }

    public string Model { get; }

    public MemoryTimestepMode TimestepMode => MemoryTimestepMode.Scalar;

    public bool UsesVulkan => _net.UsesVulkan;

    public int VulkanDeviceIndex => _net.VulkanDeviceIndex;

    public string BackendName => _net.BackendName;

    public void Interpolate(byte[] rgb0, byte[] rgb1, int width, int height, float time, byte[] rgbOut)
    {
        ThrowIfDisposed();
        MemoryModelMath.ValidateRgb(rgb0, width, height, nameof(rgb0));
        MemoryModelMath.ValidateRgb(rgb1, width, height, nameof(rgb1));
        MemoryModelMath.ValidateRgb(rgbOut, width, height, nameof(rgbOut));

        // RIFE 输入对齐 64 而不是 32：2026-12-13 实测 rife-v4.26 在任一维只对齐到 32 时
        // （128x96、448x288、512x288、512x352）原生 AccessViolation 0xC0000005，
        // 两维都对齐到 64（128x128、448x320、512x320）则稳定；v4.13 虽然 /32 也能跑，
        // 但统一 /64 只增加不到 4% 像素，换来全 RIFE 档位一致的安全边界。
        int tensorW = MemoryModelMath.AlignUp(width, 64);
        int tensorH = MemoryModelMath.AlignUp(height, 64);
        using NcnnMat m0 = _net.CreateMat3D(tensorW, tensorH, 3);
        using NcnnMat m1 = _net.CreateMat3D(tensorW, tensorH, 3);
        // 时间步 in2 必须是“与图像同尺寸的 1 通道平面”，不能只给 1x1 标量（v4.6 Concat 按 w*h 读）。
        // 复用尺寸与值相同的原生时间平面 Mat，免去每帧重复分配与填充。
        float tv = Math.Clamp(time, 0f, 1f);
        if (_cachedTimeMat == null || _cachedTimeW != tensorW || _cachedTimeH != tensorH)
        {
            _cachedTimeMat?.Dispose();
            _cachedTimeMat = _net.CreateMat3D(tensorW, tensorH, 1);
            _cachedTimeW = tensorW;
            _cachedTimeH = tensorH;
            _cachedTimeVal = float.NaN;
        }
        if (_cachedTimeVal != tv)
        {
            _cachedTimeMat.Fill(tv);
            _cachedTimeVal = tv;
        }
        m0.WriteRgbTile(rgb0, width, height, 0, 0, width, height, 0, 0);
        m1.WriteRgbTile(rgb1, width, height, 0, 0, width, height, 0, 0);

        _net.RunAndConsume(new[] { m0, m1, _cachedTimeMat }, _options.CancellationToken,
            (dataPtr, ow, oh, oc, cstep) =>
            {
                if (oc != 3 || ow < width || oh < height)
                {
                    throw new InvalidOperationException($"RIFE 输出尺寸异常 {ow}x{oh}x{oc}（期望至少 {width}x{height}x3）");
                }
                unsafe
                {
                    MemoryModelMath.CropPtrToRgb((float*)dataPtr, ow, oh, cstep, 0, 0, width, height, rgbOut, width, 0, 0);
                }
            });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cachedTimeMat?.Dispose();
        _cachedTimeMat = null;
        _net.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RifeMemoryInterpolator));
        }
    }
}

/// <summary>超分公共骨架：模型特定 padding + 分块 + 目标倍率缩放。</summary>
internal abstract class NcnnUpscalerBase : IMemoryUpscaler
{
    protected readonly NcnnNet Net;

    protected readonly MemoryVideoModelOptions Options;

    private volatile int _runtimeTileCap;
    private volatile int _runtimeParallelCap;
    private bool _disposed;

    protected NcnnUpscalerBase(MemoryModelProbe probe, MemoryVideoModelOptions options)
    {
        Options = options;
        Engine = probe.Engine;
        Model = probe.Model;
        NativeScale = probe.NativeScale;
        TargetScale = probe.ShrinkRatio > 0
            ? Math.Max(1, (int)Math.Round(probe.NativeScale * probe.ShrinkRatio))
            : probe.NativeScale;
        NcnnLibrary lib = NcnnLibrary.Get(options);
        Net = new NcnnNet(lib, probe.RequiredCustomLayers, options);
        try
        {
            Net.LoadModel(probe.ParamPath!, probe.BinPath!);
            if (Net.InputCount != 1)
            {
                throw new InvalidOperationException($"{Engine}/{Model} 期望 1 个输入，实际 {Net.InputCount}");
            }
            if (NativeScale < 1 || NativeScale > 8 || TargetScale < 1 || TargetScale > 8)
            {
                throw new InvalidOperationException($"倍率异常：原生 {NativeScale}x / 目标 {TargetScale}x");
            }
        }
        catch
        {
            Net.Dispose();
            throw;
        }
    }

    public string Engine { get; }

    public string Model { get; }

    public int NativeScale { get; }

    public int TargetScale { get; }

    public bool UsesVulkan => Net.UsesVulkan;

    public int VulkanDeviceIndex => Net.VulkanDeviceIndex;

    public string BackendName => Net.BackendName;

    /// <summary>返回 (padLeft, padTop, tensorW, tensorH)。tensor 尺寸必须包含输入内容和全部 padding。</summary>
    protected abstract (int PadLeft, int PadTop, int TensorW, int TensorH) Layout(int tileW, int tileH);

    /// <summary>
    /// true 表示模型内部的固定 Crop 已把 prepadding 吃掉：输出尺寸 = 输入内容 × 倍率，
    /// 输出里不再有 padding 边（Real-CUGAN）。false 表示输出尺寸 = tensor × 倍率（Real-ESRGAN）。
    /// </summary>
    protected virtual bool PaddingIsCompensated => false;

    /// <summary>
    /// 模型实际输出的宽高。Real-ESRGAN 是 tensor×倍率；Real-CUGAN 2x 是内容×倍率。
    /// </summary>
    protected virtual (int Width, int Height) ExpectedOutputSize(
        int tileW, int tileH, (int PadLeft, int PadTop, int TensorW, int TensorH) layout)
        => PaddingIsCompensated
            ? (checked(tileW * NativeScale), checked(tileH * NativeScale))
            : (checked(layout.TensorW * NativeScale), checked(layout.TensorH * NativeScale));

    public void Upscale(byte[] rgbIn, int width, int height, byte[] rgbOut)
    {
        ThrowIfDisposed();
        MemoryModelMath.ValidateRgb(rgbIn, width, height, nameof(rgbIn));
        MemoryModelMath.ValidateOutput(rgbOut, width, height, TargetScale, nameof(rgbOut));

        int outW = checked(width * TargetScale);
        int outH = checked(height * TargetScale);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            int tile = ResolveTile(width, height);
            int requestedPar = UsesVulkan ? Math.Clamp(Options.ParallelTiles, 1, 4) : 1;
            int par = _runtimeParallelCap > 0 ? Math.Min(requestedPar, _runtimeParallelCap) : requestedPar;
            try
            {
                if (tile <= 0)
                {
                    RunTile(rgbIn, width, height, 0, 0, width, height, rgbOut, outW, outH, 0, 0, width, height, allowInnerParallel: true);
                    return;
                }

                int overlap = ResolveOverlap(tile);
                int core = Math.Max(16, tile - 2 * overlap);
                var tiles = new List<(int x0, int y0, int tileW, int tileH, int vx, int vy, int validX1, int validY1)>();
                for (int vy = 0; vy < height; vy += core)
                {
                    int validY1 = Math.Min(height, vy + core);
                    for (int vx = 0; vx < width; vx += core)
                    {
                        int validX1 = Math.Min(width, vx + core);
                        int x0 = Math.Max(0, vx - overlap);
                        int y0 = Math.Max(0, vy - overlap);
                        int x1 = Math.Min(width, validX1 + overlap);
                        int y1 = Math.Min(height, validY1 + overlap);
                        tiles.Add((x0, y0, x1 - x0, y1 - y0, vx, vy, validX1, validY1));
                    }
                }

                if (par <= 1 || tiles.Count <= 1)
                {
                    for (int i = 0; i < tiles.Count; i++)
                    {
                        Options.CancellationToken.ThrowIfCancellationRequested();
                        var t = tiles[i];
                        RunTile(rgbIn, width, height, t.x0, t.y0, t.tileW, t.tileH, rgbOut, outW, outH,
                            t.vx, t.vy, t.validX1, t.validY1, allowInnerParallel: true);
                    }
                }
                else
                {
                    Parallel.For(0, tiles.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = par, CancellationToken = Options.CancellationToken },
                        i =>
                        {
                            var t = tiles[i];
                            RunTile(rgbIn, width, height, t.x0, t.y0, t.tileW, t.tileH, rgbOut, outW, outH,
                                t.vx, t.vy, t.validX1, t.validY1, allowInnerParallel: false);
                        });
                }
                return;
            }
            catch (Exception ex)
            {
                Exception root = ex is AggregateException agg ? agg.Flatten() : ex;
                if (root is OperationCanceledException || root is ObjectDisposedException || Options.CancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                if (root is AggregateException flatAgg && flatAgg.InnerExceptions.Any(e => e is OperationCanceledException or ObjectDisposedException))
                {
                    throw;
                }
                // 并行分块失败时先降级为单线程，再按分块严格单调收缩重试（杜绝小图/探针帧整帧失败死循环）。
                if (par > 1 && tile > 0)
                {
                    _runtimeParallelCap = 1;
                    Options.Log?.Invoke($"[内存模型] {Engine}/{Model} 并行分块({par}T)推理失败（{root.Message}），降级为单线程重试");
                    continue;
                }
                int nextTile = AlhPro.Core.MemoryVideoLimits.NextFallbackTile(tile, width, height, minTile: 128);
                if (nextTile <= 0 || (_runtimeTileCap > 0 && nextTile >= _runtimeTileCap)) throw;
                _runtimeTileCap = nextTile;
                Options.Log?.Invoke($"[内存模型] {Engine}/{Model} 分块 {(tile <= 0 ? "整帧" : tile.ToString())} 推理失败（{root.Message}），自动收缩分块至 {nextTile} 重试");
            }
        }
        throw new InvalidOperationException($"{Engine}/{Model} 分块降档重试已达上限，仍无法完成推理");
    }

    private void RunTile(
        byte[] rgbIn, int fullW, int fullH,
        int x0, int y0, int tileW, int tileH,
        byte[] rgbOut, int outW, int outH,
        int validX0, int validY0, int validX1, int validY1,
        bool allowInnerParallel = true)
    {
        var layout = Layout(tileW, tileH);
        if (layout.TensorW < tileW || layout.TensorH < tileH || layout.PadLeft < 0 || layout.PadTop < 0)
        {
            throw new InvalidOperationException($"分块布局异常 {tileW}x{tileH} -> {layout.TensorW}x{layout.TensorH}");
        }

        using NcnnMat mat = Net.CreateMat3D(layout.TensorW, layout.TensorH, 3);
        mat.WriteRgbTile(rgbIn, fullW, fullH, x0, y0, tileW, tileH, layout.PadLeft, layout.PadTop, allowInnerParallel);

        int validW = validX1 - validX0;
        int validH = validY1 - validY0;
        int nativeW = checked(validW * NativeScale);
        int nativeH = checked(validH * NativeScale);
        int srcX = PaddingIsCompensated ? 0 : checked(layout.PadLeft * NativeScale);
        int srcY = PaddingIsCompensated ? 0 : checked(layout.PadTop * NativeScale);
        srcX = checked(srcX + (validX0 - x0) * NativeScale);
        srcY = checked(srcY + (validY0 - y0) * NativeScale);

        Net.RunAndConsume(new[] { mat }, Options.CancellationToken, (dataPtr, ow, oh, oc, cstep) =>
        {
            (int expectedW, int expectedH) = ExpectedOutputSize(tileW, tileH, layout);
            if (oc != 3 || ow != expectedW || oh != expectedH)
            {
                throw new InvalidOperationException(
                    $"{Engine}/{Model} 输出尺寸异常 {ow}x{oh}x{oc}（期望 {expectedW}x{expectedH}x3）");
            }

            unsafe
            {
                float* outputPtr = (float*)dataPtr;
                // 原生倍率直接写进最终帧。4x 模型选 2x 时在浮点输出指针上直接缩回，零托管 float[] 往返。
                if (this is RealEsrganMemoryUpscaler)
                {
                    if (NativeScale == TargetScale)
                    {
                        MemoryModelMath.CropPtrToRgb(outputPtr, ow, oh, cstep, srcX, srcY, nativeW, nativeH,
                            rgbOut, outW, validX0 * TargetScale, validY0 * TargetScale, allowInnerParallel);
                        return;
                    }
                    if (NativeScale == 4 && TargetScale == 2)
                    {
                        MemoryModelMath.HalfSizePtrToRgb(outputPtr, ow, oh, cstep, srcX, srcY, nativeW, nativeH,
                            rgbOut, outW, validX0 * TargetScale, validY0 * TargetScale, allowInnerParallel);
                        return;
                    }
                }
                int nativeBytes = checked(nativeW * nativeH * 3);
                byte[] native = ArrayPool<byte>.Shared.Rent(nativeBytes);
                try
                {
                    WriteNativeRgbPtr(outputPtr, ow, oh, cstep, srcX, srcY, rgbIn, fullW, x0, y0, tileW, tileH,
                        validX0, validY0, validW, validH, native, nativeW, allowInnerParallel);
                    if (TargetScale == NativeScale)
                    {
                        MemoryModelMath.CopyRgbRect(native, nativeW, nativeW, nativeH, rgbOut, outW,
                            checked(validX0 * TargetScale), checked(validY0 * TargetScale));
                    }
                    else
                    {
                        MemoryModelMath.ResizeRgb24ToRect(native, nativeW, nativeH, rgbOut, outW,
                            checked(validX0 * TargetScale), checked(validY0 * TargetScale),
                            checked(validW * TargetScale), checked(validH * TargetScale));
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(native);
                }
            }
        });
    }

    /// <summary>
    /// 直接从原生 float* 输出指针合成 RGB24 的 validW×validH 内容。默认直接按需并行裁剪；
    /// Real-CUGAN 4x 残差模型会覆盖此方法做按需并行残差合成。
    /// </summary>
    protected virtual unsafe void WriteNativeRgbPtr(
        float* output, int ow, int oh, long cstep, int srcX, int srcY,
        byte[] rgbIn, int fullW, int x0, int y0, int tileW, int tileH,
        int validX0, int validY0, int validW, int validH,
        byte[] native, int nativeStride, bool allowParallel = true)
    {
        MemoryModelMath.CropPtrToRgb(output, ow, oh, cstep, srcX, srcY,
            checked(validW * NativeScale), checked(validH * NativeScale),
            native, nativeStride, 0, 0, allowParallel);
    }

    protected int ResolveTile(int width, int height)
    {
        int tile = Options.TileSize;
        if (tile <= 0)
        {
            long pixels = (long)width * height;
            // 原生 4x 模型输出像素是输入的 16 倍：720p(92万像素)整帧 FP32 张量可达 5120×2880，
            // 极易把 6~8GB 显卡（如 RTX 2060S）挤爆到共享系统内存，因此 4x 收紧免分块门槛。
            long noTileLimit = NativeScale >= 4 ? 320_000 : 1_200_000;
            if (pixels <= noTileLimit)
            {
                tile = 0;
            }
            else
            {
                tile = NativeScale >= 4 ? 256 : 320;
            }
        }
        if (_runtimeTileCap > 0)
        {
            tile = tile <= 0 ? _runtimeTileCap : Math.Min(tile, _runtimeTileCap);
        }
        if (tile <= 0) return 0;
        tile = Math.Clamp(tile, 32, 2048);
        return width <= tile && height <= tile ? 0 : tile;
    }

    protected int ResolveOverlap(int tile)
    {
        int overlap = Options.TileOverlap;
        if (overlap <= 0)
        {
            // 自动重叠控制在约 1/16（10~24px）：此前 tile/4 会让 256 分块产生 64px 边缘、块数暴涨 2.5 倍。
            overlap = Math.Clamp(tile / 16, 10, 24);
        }
        if (overlap * 2 >= tile)
        {
            overlap = Math.Max(4, (tile - 16) / 2);
        }
        return overlap;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Net.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(GetType().Name);
        }
    }
}

internal sealed class RealEsrganMemoryUpscaler : NcnnUpscalerBase
{
    internal RealEsrganMemoryUpscaler(MemoryModelProbe probe, MemoryVideoModelOptions options)
        : base(probe, options)
    {
    }

    protected override (int PadLeft, int PadTop, int TensorW, int TensorH) Layout(int tileW, int tileH)
        => (0, 0, MemoryModelMath.AlignUp(tileW, 4), MemoryModelMath.AlignUp(tileH, 4));
}

internal sealed class RealCuganMemoryUpscaler : NcnnUpscalerBase
{
    // 2026-12-09 实测：up4x 权重输出的是“0.5×残差”（常量输入时输出≈0），
    // 用 0.5×残差 + 输入双线性 4x 底座，4x 输出回缩到原尺寸的 MAE 最低（0.020，对比 1.0×残差 0.041）。
    // 2x/3x 是直接图像输出，不叠加底座。
    private const float Cugan4ResidualScale = 0.5f;

    internal RealCuganMemoryUpscaler(MemoryModelProbe probe, MemoryVideoModelOptions options)
        : base(probe, options)
    {
    }

    protected override bool PaddingIsCompensated => true;

    protected override unsafe void WriteNativeRgbPtr(
        float* output, int ow, int oh, long cstep, int srcX, int srcY,
        byte[] rgbIn, int fullW, int x0, int y0, int tileW, int tileH,
        int validX0, int validY0, int validW, int validH,
        byte[] native, int nativeStride, bool allowParallel = true)
    {
        if (NativeScale != 4)
        {
            base.WriteNativeRgbPtr(output, ow, oh, cstep, srcX, srcY, rgbIn, fullW, x0, y0, tileW, tileH,
                validX0, validY0, validW, validH, native, nativeStride, allowParallel);
            return;
        }

        // 实测：up4x 权重输出的是 0.5×残差（常量输入时输出≈0），必须叠加到输入的双线性 4x 底座上。
        int nativeW = checked(validW * 4);
        int nativeH = checked(validH * 4);
        int tileLocalX = validX0 - x0;
        int tileLocalY = validY0 - y0;
        float* c0 = output;
        float* c1 = output + cstep;
        float* c2 = output + cstep * 2;
        int bad = 0;

        fixed (byte* nativeBase = native)
        {
            byte* nPtr = nativeBase;
            void ProcessRow(int y)
            {
                if (Volatile.Read(ref bad) != 0) return;
                float v = tileLocalY + (y + 0.5f) / 4f - 0.5f;
                int sRow = (srcY + y) * ow + srcX;
                byte* dRow = nPtr + (long)y * nativeStride * 3;
                for (int x = 0; x < nativeW; x++)
                {
                    int si = sRow + x;
                    float rr = c0[si];
                    float gg = c1[si];
                    float bb = c2[si];
                    if (!float.IsFinite(rr) || !float.IsFinite(gg) || !float.IsFinite(bb))
                    {
                        Volatile.Write(ref bad, 1);
                        return;
                    }
                    float u = tileLocalX + (x + 0.5f) / 4f - 0.5f;
                    MemoryModelMath.SampleRgbBilinear(rgbIn, fullW, x0, y0, tileW, tileH, u, v,
                        out float br, out float bg, out float bl);
                    byte* dp = dRow + x * 3;
                    dp[0] = MemoryModelMath.ToByte(Cugan4ResidualScale * rr + br);
                    dp[1] = MemoryModelMath.ToByte(Cugan4ResidualScale * gg + bg);
                    dp[2] = MemoryModelMath.ToByte(Cugan4ResidualScale * bb + bl);
                }
            }

            if (allowParallel && nativeH >= 128) Parallel.For(0, nativeH, ProcessRow);
            else for (int y = 0; y < nativeH; y++) ProcessRow(y);
        }
        if (bad != 0)
        {
            throw new InvalidOperationException("Real-CUGAN 4x 残差含 NaN/Inf，拒绝输出坏帧");
        }
    }

    protected override (int PadLeft, int PadTop, int TensorW, int TensorH) Layout(int tileW, int tileH)
    {
        // 由 2x/3x/4x 权重内部固定的 Crop 偏置反推，实测 2x=18、3x=14、4x=19。
        int pad = NativeScale switch
        {
            2 => 18,
            3 => 14,
            4 => 19,
            _ => 18
        };
        return (pad, pad, checked(tileW + 2 * pad), checked(tileH + 2 * pad));
    }
}

/// <summary>RGB24 / NCHW / 裁剪 / 缩放 / 分块相关的纯内存工具。</summary>
internal static class MemoryModelMath
{
    private const float Inv255 = 1f / 255f;

    internal static int AlignUp(int value, int alignment)
    {
        if (alignment <= 1)
        {
            return value;
        }
        int rem = value % alignment;
        return rem == 0 ? value : checked(value + (alignment - rem));
    }

    internal static void ValidateRgb(byte[] rgb, int width, int height, string name)
    {
        if (rgb == null)
        {
            throw new ArgumentNullException(name);
        }
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(name, $"无效尺寸 {width}x{height}");
        }
        long need = (long)width * height * 3;
        if (rgb.Length < need)
        {
            throw new ArgumentException($"{name} 缓冲不足：需要 {need} 字节，实际 {rgb.Length}", name);
        }
    }

    internal static void ValidateOutput(byte[] rgb, int width, int height, int scale, string name)
    {
        if (rgb == null)
        {
            throw new ArgumentNullException(name);
        }
        if (scale < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), $"无效倍率 {scale}");
        }
        long need = (long)width * height * scale * scale * 3;
        if (need > int.MaxValue)
        {
            throw new InvalidOperationException($"输出过大：{width}x{height} @ {scale}x 需要 {need} 字节");
        }
        if (rgb.Length < need)
        {
            throw new ArgumentException($"{name} 缓冲不足：需要 {need} 字节，实际 {rgb.Length}", name);
        }
    }

    /// <summary>
    /// 把完整帧中的一块 RGB24 [x0,y0,tileW,tileH) 转成 ncnn 的 NCHW float32（0..1）。
    /// 边界按“块内边缘复制”处理；模型内部需要的外扩 padding 由 padLeft/padTop 指定。
    /// </summary>
    internal static float[] BuildImageTensor(ref float[] dst,
        byte[] rgb, int fullW, int fullH,
        int x0, int y0, int tileW, int tileH,
        int padLeft, int padTop, int tensorW, int tensorH)
    {
        if (tensorW < tileW + padLeft || tensorH < tileH + padTop)
        {
            throw new ArgumentException($"tensor {tensorW}x{tensorH} 小于块 {tileW}x{tileH}+pad({padLeft},{padTop})");
        }
        long plane = (long)tensorW * tensorH;
        if (plane * 3 > int.MaxValue)
        {
            throw new InvalidOperationException($"张量过大：{tensorW}x{tensorH}x3");
        }
        if (dst.Length < plane * 3) dst = new float[(int)(plane * 3)];
        int maxX = x0 + tileW - 1;
        int maxY = y0 + tileH - 1;
        int planeI = (int)plane;
        for (int ty = 0; ty < tensorH; ty++)
        {
            int sy = y0 + ty - padTop;
            if (sy < y0) sy = y0; else if (sy > maxY) sy = maxY;
            int srcRow = sy * fullW;
            int dstRow = ty * tensorW;
            for (int tx = 0; tx < tensorW; tx++)
            {
                int sx = x0 + tx - padLeft;
                if (sx < x0) sx = x0; else if (sx > maxX) sx = maxX;
                int so = (srcRow + sx) * 3;
                int di = dstRow + tx;
                dst[di] = rgb[so] * Inv255;
                dst[planeI + di] = rgb[so + 1] * Inv255;
                dst[planeI * 2 + di] = rgb[so + 2] * Inv255;
            }
        }
        return dst;
    }

    /// <summary>直接从原生 float* 输出指针并行向量化裁剪并写出 RGB24（含 NaN/Inf 校验）。</summary>
    internal static unsafe void CropPtrToRgb(
        float* src, int srcW, int srcH, long cstep,
        int srcX, int srcY, int copyW, int copyH,
        byte[] dst, int dstStridePixels, int dstX, int dstY, bool allowParallel = true)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        long plane = (long)srcW * srcH;
        if (cstep < plane) throw new InvalidOperationException($"输出通道步长异常 cstep={cstep}, plane={plane}");
        if (srcX < 0 || srcY < 0 || copyW <= 0 || copyH <= 0 ||
            srcX + copyW > srcW || srcY + copyH > srcH)
        {
            throw new ArgumentOutOfRangeException(nameof(copyW),
                $"裁剪越界 src={srcW}x{srcH}, rect=({srcX},{srcY},{copyW},{copyH})");
        }
        float* c0 = src;
        float* c1 = src + cstep;
        float* c2 = src + cstep * 2;
        int bad = 0;
        int vecSize = Vector<float>.Count;
        var vZero = Vector<float>.Zero;
        var vOne = Vector<float>.One;
        var v255 = new Vector<float>(255f);
        var vHalf = new Vector<float>(0.5f);

        fixed (byte* dstBase = dst)
        {
            byte* dBase = dstBase;
            void ProcessRow(int y)
            {
                if (Volatile.Read(ref bad) != 0) return;
                int sOff = (srcY + y) * srcW + srcX;
                float* rPtr = c0 + sOff;
                float* gPtr = c1 + sOff;
                float* bPtr = c2 + sOff;
                byte* dp = dBase + ((long)(dstY + y) * dstStridePixels + dstX) * 3;
                int x = 0;
                if (Vector.IsHardwareAccelerated && copyW >= vecSize)
                {
                    int vecEnd = copyW - vecSize;
                    for (; x <= vecEnd; x += vecSize)
                    {
                        var vr = *(Vector<float>*)(rPtr + x);
                        var vg = *(Vector<float>*)(gPtr + x);
                        var vb = *(Vector<float>*)(bPtr + x);
                        var sum = vr + vg + vb;
                        if (!Vector.EqualsAll(sum - sum, vZero))
                        {
                            Volatile.Write(ref bad, 1);
                            return;
                        }
                        var qr = Vector.Min(Vector.Max(vr, vZero), vOne) * v255 + vHalf;
                        var qg = Vector.Min(Vector.Max(vg, vZero), vOne) * v255 + vHalf;
                        var qb = Vector.Min(Vector.Max(vb, vZero), vOne) * v255 + vHalf;
                        for (int k = 0; k < vecSize; k++, dp += 3)
                        {
                            dp[0] = (byte)qr[k];
                            dp[1] = (byte)qg[k];
                            dp[2] = (byte)qb[k];
                        }
                    }
                }
                for (; x < copyW; x++, dp += 3)
                {
                    float r = rPtr[x];
                    float g = gPtr[x];
                    float b = bPtr[x];
                    if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                    {
                        Volatile.Write(ref bad, 1);
                        return;
                    }
                    dp[0] = ToByte(r);
                    dp[1] = ToByte(g);
                    dp[2] = ToByte(b);
                }
            }

            if (allowParallel && copyH >= 128) Parallel.For(0, copyH, ProcessRow);
            else for (int y = 0; y < copyH; y++) ProcessRow(y);
        }
        if (bad != 0)
        {
            throw new InvalidOperationException("模型输出含 NaN/Inf，拒绝把坏帧写入成片");
        }
    }

    /// <summary>直接从原生 float* 输出指针并行做 2×2 均值缩回并写出 RGB24（含 NaN/Inf 校验）。</summary>
    internal static unsafe void HalfSizePtrToRgb(
        float* src, int w, int h, long cstep,
        int sx, int sy, int width, int height,
        byte[] dst, int stride, int dx, int dy, bool allowParallel = true)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        if (sx < 0 || sy < 0 || sx + width > w || sy + height > h || ((width | height) & 1) != 0)
            throw new InvalidOperationException("模型缩回范围不合法");
        float* c0 = src;
        float* c1 = src + cstep;
        float* c2 = src + cstep * 2;
        int outH = height / 2;
        int outW = width / 2;
        int bad = 0;

        fixed (byte* dstBase = dst)
        {
            byte* dBase = dstBase;
            void ProcessRow(int y)
            {
                if (Volatile.Read(ref bad) != 0) return;
                int s = (sy + 2 * y) * w + sx;
                byte* dp = dBase + ((long)(dy + y) * stride + dx) * 3;
                for (int x = 0; x < outW; x++, s += 2, dp += 3)
                {
                    float r = (c0[s] + c0[s + 1] + c0[s + w] + c0[s + w + 1]) * 0.25f;
                    float g = (c1[s] + c1[s + 1] + c1[s + w] + c1[s + w + 1]) * 0.25f;
                    float b = (c2[s] + c2[s + 1] + c2[s + w] + c2[s + w + 1]) * 0.25f;
                    if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                    {
                        Volatile.Write(ref bad, 1);
                        return;
                    }
                    dp[0] = ToByte(r);
                    dp[1] = ToByte(g);
                    dp[2] = ToByte(b);
                }
            }

            if (allowParallel && outH >= 128) Parallel.For(0, outH, ProcessRow);
            else for (int y = 0; y < outH; y++) ProcessRow(y);
        }
        if (bad != 0)
        {
            throw new InvalidOperationException("模型输出含 NaN/Inf，拒绝把坏帧写入成片");
        }
    }

    internal static void HalfSizeToRgb(float[] src, int w, int h, int sx, int sy, int width, int height,
        byte[] dst, int stride, int dx, int dy)
    {
        if (sx < 0 || sy < 0 || sx + width > w || sy + height > h || ((width | height) & 1) != 0)
            throw new InvalidOperationException("模型缩回范围不合法");
        int plane = checked(w * h);
        for (int y = 0; y < height / 2; y++)
        {
            int s = (sy + 2 * y) * w + sx;
            int d = ((dy + y) * stride + dx) * 3;
            for (int x = 0; x < width / 2; x++, s += 2)
                for (int k = s; k < s + 3 * plane; k += plane)
                    dst[d++] = ToByte((src[k] + src[k + 1] + src[k + w] + src[k + w + 1]) * 0.25f);
        }
    }

    /// <summary>把 NCHW float32 输出的一块裁剪成 RGB24，写入目标缓冲的指定像素位置。</summary>
    internal static void CropToRgb(
        float[] src, int srcW, int srcH,
        int srcX, int srcY, int copyW, int copyH,
        byte[] dst, int dstStridePixels, int dstX, int dstY)
    {
        if (src == null)
        {
            throw new ArgumentNullException(nameof(src));
        }
        long plane = (long)srcW * srcH;
        if (plane * 3 > src.Length)
        {
            throw new ArgumentException($"输出张量不足：{src.Length} < {plane * 3}", nameof(src));
        }
        if (srcX < 0 || srcY < 0 || copyW <= 0 || copyH <= 0 ||
            srcX + copyW > srcW || srcY + copyH > srcH)
        {
            throw new ArgumentOutOfRangeException(nameof(copyW),
                $"裁剪越界 src={srcW}x{srcH}, rect=({srcX},{srcY},{copyW},{copyH})");
        }
        int planeI = (int)plane;
        int plane2 = planeI * 2;
        for (int y = 0; y < copyH; y++)
        {
            int si = (srcY + y) * srcW + srcX;
            int di = ((dstY + y) * dstStridePixels + dstX) * 3;
            for (int x = 0; x < copyW; x++, si++, di += 3)
            {
                float r = src[si];
                float g = src[planeI + si];
                float b = src[plane2 + si];
                if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                {
                    throw new InvalidOperationException("模型输出含 NaN/Inf，拒绝把坏帧写入成片");
                }
                dst[di] = ToByte(r);
                dst[di + 1] = ToByte(g);
                dst[di + 2] = ToByte(b);
            }
        }
    }

    /// <summary>对象素矩形做纯拷贝（源/目标都按像素步长）。</summary>
    internal static void CopyRgbRect(
        byte[] src, int srcStridePixels, int copyW, int copyH,
        byte[] dst, int dstStridePixels, int dstX, int dstY)
    {
        if (src == null)
        {
            throw new ArgumentNullException(nameof(src));
        }
        if (dst == null)
        {
            throw new ArgumentNullException(nameof(dst));
        }
        long needSrc = (long)copyH * srcStridePixels * 3;
        if (src.Length < needSrc)
        {
            throw new ArgumentException($"源缓冲不足：{src.Length} < {needSrc}", nameof(src));
        }
        for (int y = 0; y < copyH; y++)
        {
            int sRow = y * srcStridePixels * 3;
            int dRow = ((dstY + y) * dstStridePixels + dstX) * 3;
            Buffer.BlockCopy(src, sRow, dst, dRow, copyW * 3);
        }
    }

    /// <summary>从完整帧的块内坐标 (u,v) 双线性取 RGB（0..1），用于残差模型与底层图合成。</summary>
    internal static void SampleRgbBilinear(
        byte[] rgb, int fullW, int x0, int y0, int tileW, int tileH,
        float u, float v, out float r, out float g, out float b)
    {
        if (u < 0f) u = 0f; else if (u > tileW - 1) u = tileW - 1;
        if (v < 0f) v = 0f; else if (v > tileH - 1) v = tileH - 1;
        int xl = (int)u;
        int yl = (int)v;
        int xh = Math.Min(xl + 1, tileW - 1);
        int yh = Math.Min(yl + 1, tileH - 1);
        float ax = u - xl;
        float ay = v - yl;
        int i00 = ((y0 + yl) * fullW + (x0 + xl)) * 3;
        int i01 = ((y0 + yl) * fullW + (x0 + xh)) * 3;
        int i10 = ((y0 + yh) * fullW + (x0 + xl)) * 3;
        int i11 = ((y0 + yh) * fullW + (x0 + xh)) * 3;
        r = LerpRgb(rgb, i00, i01, i10, i11, 0, ax, ay) * Inv255;
        g = LerpRgb(rgb, i00, i01, i10, i11, 1, ax, ay) * Inv255;
        b = LerpRgb(rgb, i00, i01, i10, i11, 2, ax, ay) * Inv255;
    }

    private static float LerpRgb(byte[] rgb, int i00, int i01, int i10, int i11, int ch, float ax, float ay)
    {
        float v0 = rgb[i00 + ch];
        float v1 = rgb[i01 + ch];
        float v2 = rgb[i10 + ch];
        float v3 = rgb[i11 + ch];
        float top = v0 + (v1 - v0) * ax;
        float bottom = v2 + (v3 - v2) * ax;
        return top + (bottom - top) * ay;
    }

    /// <summary>把源 RGB24 双线性缩放到目标缓冲的指定矩形（像素中心对齐）。</summary>
    internal static void ResizeRgb24ToRect(
        byte[] src, int srcW, int srcH,
        byte[] dst, int dstStridePixels, int dstX, int dstY, int dstW, int dstH)
    {
        if (src == null)
        {
            throw new ArgumentNullException(nameof(src));
        }
        if (dst == null)
        {
            throw new ArgumentNullException(nameof(dst));
        }
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dstW), $"无效缩放 {srcW}x{srcH} -> {dstW}x{dstH}");
        }
        long needSrc = (long)srcW * srcH * 3;
        if (src.Length < needSrc)
        {
            throw new ArgumentException($"源缓冲不足：{src.Length} < {needSrc}", nameof(src));
        }
        long needDst = ((long)dstY + dstH - 1) * dstStridePixels * 3 + ((long)dstX + dstW) * 3;
        if (dst.Length < needDst)
        {
            throw new ArgumentException($"目标缓冲不足：{dst.Length} < {needDst}", nameof(dst));
        }

        if (srcW == dstW && srcH == dstH)
        {
            for (int y = 0; y < dstH; y++)
            {
                int sRow = y * srcW * 3;
                int dRow = ((dstY + y) * dstStridePixels + dstX) * 3;
                Buffer.BlockCopy(src, sRow, dst, dRow, dstW * 3);
            }
            return;
        }

        void ResizeRow(int y)
        {
            float sy = (y + 0.5f) * srcH / dstH - 0.5f;
            if (sy < 0f) sy = 0f;
            int y0 = (int)sy;
            if (y0 >= srcH) y0 = srcH - 1;
            int y1 = Math.Min(y0 + 1, srcH - 1);
            float ay = sy - y0;
            int sRow0 = y0 * srcW * 3;
            int sRow1 = y1 * srcW * 3;
            int dRow = ((dstY + y) * dstStridePixels + dstX) * 3;
            for (int x = 0; x < dstW; x++)
            {
                float sx = (x + 0.5f) * srcW / dstW - 0.5f;
                if (sx < 0f) sx = 0f;
                int x0 = (int)sx;
                if (x0 >= srcW) x0 = srcW - 1;
                int x1 = Math.Min(x0 + 1, srcW - 1);
                float ax = sx - x0;
                int s00 = sRow0 + x0 * 3;
                int s01 = sRow0 + x1 * 3;
                int s10 = sRow1 + x0 * 3;
                int s11 = sRow1 + x1 * 3;
                int di = dRow + x * 3;
                for (int ch = 0; ch < 3; ch++)
                {
                    float v00 = src[s00 + ch];
                    float v01 = src[s01 + ch];
                    float v10 = src[s10 + ch];
                    float v11 = src[s11 + ch];
                    float top = v00 + (v01 - v00) * ax;
                    float bottom = v10 + (v11 - v10) * ax;
                    float v = top + (bottom - top) * ay;
                    dst[di + ch] = ToByte(v * Inv255);
                }
            }
        }
        if (dstH >= 128) Parallel.For(0, dstH, ResizeRow);
        else for (int y = 0; y < dstH; y++) ResizeRow(y);
    }

    internal static byte ToByte(float value)
    {
        if (value <= 0f)
        {
            return 0;
        }
        if (value >= 1f)
        {
            return 255;
        }
        return (byte)(value * 255f + 0.5f);
    }
}
