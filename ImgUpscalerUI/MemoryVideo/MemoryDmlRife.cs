using System;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Microsoft.ML.OnnxRuntime;

namespace ALHPro;

/// <summary>随包的 rife49.onnx。用于高质量运动模糊以及用户同意的备用补帧引擎。</summary>
internal sealed class MemoryDmlRife : IMemoryFrameInterpolator
{
    private const int MinRetryTile = 128;
    private const int MaxTileRetries = 4;
    private static readonly int[] RetryTileCandidates = [1024, 512, 256, 128];

    private InferenceSession? _session;
    private readonly CancellationToken _ct;
    private readonly int _device;
    private readonly double _budgetGb;
    private readonly bool _integrated;
    private int _tile;
    internal int TileLimit => _tile;
    private bool _disposed;
    private float[] _left = Array.Empty<float>(), _right = Array.Empty<float>(), _result = Array.Empty<float>();
    private readonly float[] _time = new float[1];

    internal readonly record struct TileGrid(int Cols, int Rows, int MaxPw, int MaxPh)
    {
        public long MaxTileArea => (long)MaxPw * MaxPh;
    }

    public MemoryDmlRife(int engineGpu, int width, int height, CancellationToken ct, bool allowDxgiFallback = false)
        : this(width, height, ct, ResolveDevice(engineGpu, ct, allowDxgiFallback)) { }

    private static int ResolveDevice(int engineGpu, CancellationToken ct, bool allowDxgiFallback)
    {
        ct.ThrowIfCancellationRequested();
        return allowDxgiFallback
            ? VideoService.ResolveBlurDmlDevice(engineGpu)
            : EngineService.ResolveDmlDevice(engineGpu);
    }

    // 调用方的画面自检缓存已按 DXGI 序号选定设备，不能再按引擎编号解析一次。
    internal static MemoryDmlRife FromDmlDevice(int dmlDevice, int width, int height, CancellationToken ct)
        => new(width, height, ct, dmlDevice);

    private MemoryDmlRife(int width, int height, CancellationToken ct, int dmlDevice)
    {
        _ct = ct;
        ct.ThrowIfCancellationRequested();
        RifeOnnxService.RequireModelPath();
        _device = dmlDevice;
        if (_device < 0) throw new InvalidOperationException("补帧没有可用的 DirectML 设备");
        RifeOnnxService.EnsureDeviceUsable(_device);
        var vram = SafeRender.GetVramSnapshotForDml(_device, refreshFree: true);
        _budgetGb = vram.BudgetGb;
        _integrated = vram.Integrated;
        _tile = RifeOnnxService.ResolveInterpTile(width, height, 1, _budgetGb, _integrated);
        AppLogger.Info($"DirectML 补帧 · GPU #{_device} · {(vram.Integrated ? "核显" : "独显")} · 有效显存 {_budgetGb:0.##} GB（{vram.Source}） · {width}×{height} 初始分块 {(_tile > 0 ? _tile.ToString() : "整帧")}");
        try
        {
            _session = CreateSession();
        }
        catch (Exception ex) when (GpuFault.IsPersistentDeviceError(ex))
        {
            EsrganOnnxService.TripDmlDead(_device, ex);
            throw;
        }
    }

    public string Engine => "ONNX";
    public string Model => "rife49.onnx";
    public bool UsesVulkan => false;
    public int VulkanDeviceIndex => -1;
    public MemoryTimestepMode TimestepMode => MemoryTimestepMode.Scalar;
    public string BackendName => $"DirectML GPU #{_device}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session?.Dispose();
        _session = null;
        _left = Array.Empty<float>();
        _right = Array.Empty<float>();
        _result = Array.Empty<float>();
    }

    private void RebuildSessionAfterOom()
    {
        // 先释放旧 DirectML 会话及其残留显存池/命令分配器，并收缩过大的托管缓冲让下一轮按小块重分配。
        _session?.Dispose();
        _session = null;
        _left = Array.Empty<float>();
        _right = Array.Empty<float>();
        _result = Array.Empty<float>();

        _session = CreateSession();
    }

    private InferenceSession CreateSession()
    {
        _ct.ThrowIfCancellationRequested();
        RifeOnnxService.EnsureDeviceUsable(_device);
        var session = RifeOnnxService.CreateRequiredDmlSession(_device, _budgetGb, _integrated);
        if (_ct.IsCancellationRequested)
        {
            session.Dispose();
            _ct.ThrowIfCancellationRequested();
        }
        if (RifeOnnxService.ActualDmlDeviceOfSession(session) != _device)
        {
            session.Dispose();
            throw new InvalidOperationException("备用补帧会话未使用所选 DirectML 设备");
        }
        return session;
    }

    public void Interpolate(byte[] rgb0, byte[] rgb1, int width, int height, float time, byte[] rgbOut)
        => InterpolateCore(rgb0, rgb1, width, height, [time], rgbOut, i420: false);

    /// <summary>按 times 的顺序连续写入 I420 帧。调用返回后解码器可立即复用两个输入缓冲。</summary>
    public void InterpolatePair(byte[] left, byte[] right, int width, int height, float[] times, byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(times);
        InterpolateCore(left, right, width, height, times, destination, i420: true);
    }

    private void InterpolateCore(byte[] left, byte[] right, int width, int height,
        ReadOnlySpan<float> times, byte[] destination, bool i420)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_session == null) throw new InvalidOperationException("DirectML 补帧会话已失效，请重新启动任务");
        _ct.ThrowIfCancellationRequested();
        MemoryModelMath.ValidateRgb(left, width, height, nameof(left));
        MemoryModelMath.ValidateRgb(right, width, height, nameof(right));
        ArgumentNullException.ThrowIfNull(destination);
        int frameSize = checked(width * height * 3) / (i420 ? 2 : 1);
        if (i420 && (((width | height) & 1) != 0 || destination == left || destination == right))
            throw new ArgumentException("运动模糊需要偶数宽高和独立的 I420 输出缓冲");
        if (destination.Length < (long)frameSize * times.Length)
            throw new ArgumentException("补帧输出缓冲不足", nameof(destination));
        foreach (float time in times)
            if (!float.IsFinite(time) || time < 0 || time > 1)
                throw new ArgumentOutOfRangeException(nameof(times));
        if (times.IsEmpty) return;

        RifeOnnxService.EnsureDeviceUsable(_device);
        int margin = RifeOnnxService.TileMargin;
        int initialTile = _tile;
        float[] timeCopy = times.ToArray();
        using var run = new RunOptions();
        using var cancel = _ct.UnsafeRegister(static state => ((RunOptions)state!).Terminate = true, run);
        using var timestep = OrtValue.CreateTensorValueFromMemory(_time, [1]);

        int settledTile = RunWithTileRetry(
            initialTile, width, height, margin, _ct,
            () => RifeOnnxService.EnsureDeviceUsable(_device),
            ex => EsrganOnnxService.TripDmlDead(_device, ex),
            () => EsrganOnnxService.NoteDmlTransientFailure(_device),
            () => EsrganOnnxService.ClearDmlStrikes(_device),
            ex => ex is OnnxRuntimeException,
            (fromGrid, toGrid, ex) =>
                AppLogger.Warn($"DirectML 补帧显存紧张，缩块并重建会话重试: {fromGrid.MaxPw}×{fromGrid.MaxPh}({fromGrid.Cols}×{fromGrid.Rows}) → {toGrid.MaxPw}×{toGrid.MaxPh}({toGrid.Cols}×{toGrid.Rows}) · {ex.Message.Split('\n')[0]}"),
            grid => RunGrid(left, right, width, height, timeCopy, destination, frameSize, i420, margin, grid, run, timestep),
            RebuildSessionAfterOom, _integrated, static () => EsrganOnnxService.DmlDeviceDead);

        // 仅在当前实例内收紧有效分块上限，避免后续帧反复撞墙；绝不写入任何持久全局 GPU 缓存。
        if (settledTile > 0 && (_tile <= 0 || settledTile < _tile))
            _tile = settledTile;
    }

    private void RunGrid(byte[] left, byte[] right, int width, int height,
        float[] times, byte[] destination, int frameSize, bool i420, int margin, TileGrid grid,
        RunOptions run, OrtValue timestep)
    {
        var session = _session ?? throw new InvalidOperationException("DirectML 补帧会话已失效");
        for (int row = 0; row < grid.Rows; row++)
        {
            int y = AxisStart(height, grid.Rows, row);
            int th = AxisStart(height, grid.Rows, row + 1) - y;
            for (int col = 0; col < grid.Cols; col++)
            {
                _ct.ThrowIfCancellationRequested();
                int x = AxisStart(width, grid.Cols, col);
                int tw = AxisStart(width, grid.Cols, col + 1) - x;
                int ox = Math.Max(0, x - margin), oy = Math.Max(0, y - margin);
                int bw = Math.Min(width, x + tw + margin) - ox, bh = Math.Min(height, y + th + margin) - oy;
                int pw = AlignUp4(bw), ph = AlignUp4(bh);
                int length = checked(pw * ph * 3);
                long[] shape = [1, 3, ph, pw];
                // Only storage survives the call. Rebuild and bind the pixels once per tile
                // even if the decoder hands us the same two arrays again.
                MemoryModelMath.BuildImageTensor(ref _left, left, width, height, ox, oy, bw, bh, 0, 0, pw, ph);
                _ct.ThrowIfCancellationRequested();
                MemoryModelMath.BuildImageTensor(ref _right, right, width, height, ox, oy, bw, bh, 0, 0, pw, ph);
                if (_result.Length < length) _result = new float[length];
                _ct.ThrowIfCancellationRequested();

                // ORT checks the bound output shape at Run and writes directly into
                // _result. Dispose the binding before unpinning its three buffers.
                using var img0 = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance, _left.AsMemory(0, length), shape);
                using var img1 = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance, _right.AsMemory(0, length), shape);
                using var output = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance, _result.AsMemory(0, length), shape);
                using var binding = session.CreateIoBinding();
                binding.BindInput("img0", img0);
                binding.BindInput("img1", img1);
                binding.BindOutput(session.OutputNames[0], output);
                for (int i = 0; i < times.Length; i++)
                {
                    _ct.ThrowIfCancellationRequested();
                    _time[0] = times[i];
                    // A provider may copy an input at bind time. Always rebind the scalar.
                    binding.BindInput("timestep", timestep);
                    session.RunWithBinding(run, binding);
                    _ct.ThrowIfCancellationRequested();
                    if (i420)
                        WriteI420FromTensor(_result, pw, ph, x - ox, y - oy, tw, th, destination, i * frameSize, width, height, x, y, _ct);
                    else
                        CropToRgbFast(_result, pw, ph, x - ox, y - oy, tw, th, destination, width, x, y);
                }
            }
        }
    }

    internal static int RunWithTileRetry(
        int initialTile, int width, int height, int margin, CancellationToken ct,
        Action ensureDeviceUsable,
        Action<Exception> tripDeviceDead,
        Action noteTransientFailure,
        Action clearStrikes,
        Func<Exception, bool> isCancelWrappedException,
        Action<TileGrid, TileGrid, Exception>? logRetry,
        Action<TileGrid> runGrid,
        Action? resetSessionForRetry,
        bool integrated,
        Func<bool> isDeviceDead)
    {
        int currentTile = initialTile;
        TileGrid currentGrid = PlanTileGrid(width, height, currentTile, margin, integrated);
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            ensureDeviceUsable();
            try
            {
                runGrid(currentGrid);
                clearStrikes();
                return currentTile;
            }
            catch (Exception ex) when (GpuFault.IsPersistentDeviceError(ex))
            {
                tripDeviceDead(ex);
                throw;
            }
            catch (Exception ex) when (isCancelWrappedException(ex) && ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("补帧已取消", ex, ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or OutOfMemoryException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxTileRetries && !ct.IsCancellationRequested && GpuFault.IsVramShortage(ex))
            {
                ct.ThrowIfCancellationRequested();
                ensureDeviceUsable();
                if (!TryNextFallbackTile(currentTile, currentGrid, width, height, margin, out int nextTile, out TileGrid nextGrid, integrated))
                {
                    if (!isDeviceDead()) noteTransientFailure();
                    throw;
                }
                logRetry?.Invoke(currentGrid, nextGrid, ex);
                if (resetSessionForRetry != null)
                {
                    try
                    {
                        resetSessionForRetry();
                    }
                    catch (Exception resetEx) when (GpuFault.IsPersistentDeviceError(resetEx))
                    {
                        tripDeviceDead(resetEx);
                        throw;
                    }
                    catch (Exception resetEx) when (ct.IsCancellationRequested && isCancelWrappedException(resetEx))
                    {
                        throw new OperationCanceledException("补帧已取消", resetEx, ct);
                    }
                    catch (Exception resetEx)
                    {
                        // 另一线程可能已熔断设备。建会话时的 OOM 也不能当作一次新的推理故障。
                        if (!isDeviceDead() && resetEx is not (OperationCanceledException or OutOfMemoryException)
                            && !GpuFault.IsVramShortage(resetEx))
                            noteTransientFailure();
                        throw;
                    }
                }
                currentTile = nextTile;
                currentGrid = nextGrid;
            }
            catch
            {
                if (!isDeviceDead() && !ct.IsCancellationRequested) noteTransientFailure();
                throw;
            }
        }
    }

    internal static int AlignUp4(int value) => Math.Max(4, (value + 3) & ~3);

    /// <summary>按偶数边界均分坐标轴，消除极薄尾块并保证 I420 色度 2×2 不跨块。</summary>
    internal static int AxisStart(int length, int count, int index)
    {
        if (index <= 0) return 0;
        if (index >= count) return length;
        return 2 * (int)(((long)index * (length / 2)) / count);
    }

    /// <summary>
    /// 规划均衡分块网格：单块张量面积严格不超 (tileLimit + 2*margin)^2（不突破显存预算），
    /// 同时消除过薄尾块并压低形状种类（实测 DirectML 多形状切换与薄尾块开销极大）。
    /// </summary>
    internal static TileGrid PlanTileGrid(int width, int height, int tileLimit, int margin, bool integrated = false)
    {
        // 自检与正式帧可能尺寸不同，即便构造时选了整帧，也按本次真实输入复核上限。
        if (integrated && (tileLimit <= 0 || tileLimit > RifeOnnxService.IntegratedMaxSide))
            tileLimit = RifeOnnxService.IntegratedMaxSide;
        int fullPw = AlignUp4(width), fullPh = AlignUp4(height);
        if (tileLimit <= 0 || (width <= tileLimit && height <= tileLimit))
            return new TileGrid(1, 1, fullPw, fullPh);

        int safeLimit = Math.Max(4, (tileLimit + 1) & ~1);
        int maxSide = Math.Max(4, safeLimit + 2 * Math.Max(0, margin));
        // 核显以实际张量边长防 TDR，低显存/最小重试档也不允许通过缩短另一轴换取长边放宽。
        // 此时两轴可独立求最少分段数，EvaluateAxis 和 RunGrid 使用相同的补边及向上对齐。
        if (integrated || tileLimit <= 256)
        {
            int cap = integrated ? Math.Min(maxSide, RifeOnnxService.IntegratedMaxSide) : maxSide;
            int cols = PlanCappedAxis(width, margin, cap, out int pw);
            int rows = PlanCappedAxis(height, margin, cap, out int ph);
            return new TileGrid(cols, rows, pw, ph);
        }
        long maxArea = (long)maxSide * maxSide;
        if (fullPw <= maxSide && fullPh <= maxSide && (long)fullPw * fullPh <= maxArea)
            return new TileGrid(1, 1, fullPw, fullPh);

        int sideCap = Math.Max(maxSide, Math.Min(Math.Max(width, height), maxSide + maxSide / 4));
        int maxCols = Math.Max(1, width / 2);
        int maxRows = Math.Max(1, height / 2);
        int minCols = Math.Clamp((width + sideCap - 1) / sideCap, 1, maxCols);
        int minRows = Math.Clamp((height + sideCap - 1) / sideCap, 1, maxRows);

        bool found = false;
        TileGrid best = default;
        int bestCount = int.MaxValue;
        int bestShapes = int.MaxValue;
        long bestArea = long.MaxValue;
        int bestAspectDiff = int.MaxValue;

        for (int cols = minCols; cols <= maxCols; cols++)
        {
            if (found && cols > bestCount) break;
            EvaluateAxis(width, cols, margin, out int maxPw, out int colShapes);
            if (maxPw > sideCap) continue;

            int rowFloor = Math.Max(minRows, (int)Math.Ceiling(height / (double)Math.Max(1, maxArea / Math.Max(1, maxPw))) - 2);
            rowFloor = Math.Clamp(rowFloor, minRows, maxRows);
            for (int rows = rowFloor; rows <= maxRows; rows++)
            {
                int count = cols * rows;
                if (found && count > bestCount) break;
                EvaluateAxis(height, rows, margin, out int maxPh, out int rowShapes);
                if (maxPh > sideCap) continue;
                long area = (long)maxPw * maxPh;
                if (area > maxArea) continue;

                int shapes = colShapes * rowShapes;
                int aspectDiff = Math.Abs(maxPw - maxPh);
                if (!found
                    || count < bestCount
                    || (count == bestCount && shapes < bestShapes)
                    || (count == bestCount && shapes == bestShapes && area < bestArea)
                    || (count == bestCount && shapes == bestShapes && area == bestArea && aspectDiff < bestAspectDiff))
                {
                    found = true;
                    best = new TileGrid(cols, rows, maxPw, maxPh);
                    bestCount = count;
                    bestShapes = shapes;
                    bestArea = area;
                    bestAspectDiff = aspectDiff;
                }
                break; // 更大的 rows 只会增加总块数
            }
        }

        if (found) return best;
        int fallbackCols = Math.Clamp((width + safeLimit - 1) / safeLimit, 1, maxCols);
        int fallbackRows = Math.Clamp((height + safeLimit - 1) / safeLimit, 1, maxRows);
        EvaluateAxis(width, fallbackCols, margin, out int fPw, out _);
        EvaluateAxis(height, fallbackRows, margin, out int fPh, out _);
        return new TileGrid(fallbackCols, fallbackRows, fPw, fPh);
    }

    private static int PlanCappedAxis(int length, int margin, int cap, out int maxPadded)
    {
        for (int count = (length + cap - 1) / cap; count <= Math.Max(1, length / 2); count++)
        {
            EvaluateAxis(length, count, margin, out maxPadded, out _);
            if (maxPadded <= cap) return count;
        }
        throw new InvalidOperationException($"补帧分块含边缘余量后无法满足 {cap} 像素上限");
    }

    private static void EvaluateAxis(int length, int count, int margin, out int maxPadded, out int distinctPadded)
    {
        maxPadded = 0;
        // 均分边界最多产生几种不同的 (净长 + 左右边距) 组合；用固定标量槽去重避免堆分配。
        int s0 = -1, s1 = -1, s2 = -1, s3 = -1;
        distinctPadded = 0;
        for (int i = 0; i < count; i++)
        {
            int start = AxisStart(length, count, i);
            int end = AxisStart(length, count, i + 1);
            int o0 = Math.Max(0, start - margin);
            int o1 = Math.Min(length, end + margin);
            int padded = AlignUp4(o1 - o0);
            if (padded > maxPadded) maxPadded = padded;
            if (padded == s0 || padded == s1 || padded == s2 || padded == s3) continue;
            if (s0 < 0) { s0 = padded; distinctPadded++; }
            else if (s1 < 0) { s1 = padded; distinctPadded++; }
            else if (s2 < 0) { s2 = padded; distinctPadded++; }
            else if (s3 < 0) { s3 = padded; distinctPadded++; }
            else distinctPadded++;
        }
    }

    /// <summary>选择严格降低单块张量面积的下一档分块；无法再缩时返回 false。</summary>
    internal static bool TryNextFallbackTile(
        int currentTile, TileGrid currentGrid, int width, int height, int margin,
        out int nextTile, out TileGrid nextGrid, bool integrated = false)
    {
        long currentArea = currentGrid.MaxTileArea;
        foreach (int candidate in RetryTileCandidates)
        {
            if (currentTile > 0 && candidate >= currentTile) continue;
            if (candidate < MinRetryTile) continue;
            TileGrid grid = PlanTileGrid(width, height, candidate, margin, integrated);
            if (grid.MaxTileArea < currentArea)
            {
                nextTile = candidate;
                nextGrid = grid;
                return true;
            }
        }
        nextTile = 0;
        nextGrid = default;
        return false;
    }

    private static unsafe void CropToRgbFast(
        float[] src, int srcW, int srcH, int srcX, int srcY, int copyW, int copyH,
        byte[] dst, int dstStridePixels, int dstX, int dstY)
    {
        fixed (float* p = src)
        {
            MemoryModelMath.CropPtrToRgb(p, srcW, srcH, (long)srcW * srcH,
                srcX, srcY, copyW, copyH, dst, dstStridePixels, dstX, dstY, allowParallel: true);
        }
    }

    /// <summary>单趟从 NCHW float 张量融合裁剪并直接写出 I420（与 CropToRgb + ConvertToI420 逐字节一致）。</summary>
    internal static unsafe void WriteI420FromTensor(
        float[] src, int srcW, int srcH, int srcX, int srcY, int copyW, int copyH,
        byte[] dst, int offset, int fullW, int fullH, int dstX, int dstY, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(dst);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcW);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcH);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fullW);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fullH);
        // 在固定指针前证明三平面、裁剪和完整 I420 帧都在数组内。两个 int 的乘积能放入 long，
        // 再乘三则可能溢出；坐标也用剩余空间比较，避免起点加宽高回绕。
        long plane = (long)srcW * srcH;
        if (plane > src.LongLength / 3)
            throw new ArgumentException("输出张量不足", nameof(src));
        if (((fullW | fullH | dstX | dstY | copyW | copyH) & 1) != 0)
            throw new ArgumentException("I420 融合写出需要偶数尺寸与偶数边界");
        if (srcX < 0 || srcY < 0 || copyW <= 0 || copyH <= 0 || srcX > srcW - copyW || srcY > srcH - copyH
            || dstX < 0 || dstY < 0 || dstX > fullW - copyW || dstY > fullH - copyH)
            throw new ArgumentOutOfRangeException(nameof(copyW), "I420 融合裁剪越界");
        long pixels = (long)fullW * fullH;
        if (offset < 0 || pixels + pixels / 2 > dst.LongLength - offset)
            throw new ArgumentException("I420 目标缓冲不足", nameof(dst));

        int area = (int)pixels;
        int halfFullW = fullW / 2;
        int halfCopyW = copyW / 2;
        int pairRows = copyH / 2;
        int uBase = offset + area + (dstY / 2) * halfFullW + dstX / 2;
        int vBase = uBase + area / 4;
        int bad = 0;
        int canceled = 0;

        fixed (float* srcPtr = src)
        fixed (byte* dstPtr = dst)
        {
            float* c0 = srcPtr;
            float* c1 = srcPtr + plane;
            float* c2 = srcPtr + plane * 2;
            byte* dPtr = dstPtr;

            void ProcessPairRow(int pairRow, ParallelLoopState? state)
            {
                if (Volatile.Read(ref bad) != 0 || Volatile.Read(ref canceled) != 0)
                {
                    state?.Stop();
                    return;
                }
                if (ct.IsCancellationRequested)
                {
                    Volatile.Write(ref canceled, 1);
                    state?.Stop();
                    return;
                }
                int yy = pairRow * 2;
                int s0 = (srcY + yy) * srcW + srcX;
                int s1 = s0 + srcW;
                byte* y0 = dPtr + offset + (long)(dstY + yy) * fullW + dstX;
                byte* y1 = y0 + fullW;
                byte* uPtr = dPtr + uBase + (long)pairRow * halfFullW;
                byte* vPtr = dPtr + vBase + (long)pairRow * halfFullW;
                for (int px = 0; px < halfCopyW; px++, s0 += 2, s1 += 2, y0 += 2, y1 += 2)
                {
                    float r0f = c0[s0], g0f = c1[s0], b0f = c2[s0];
                    float r1f = c0[s0 + 1], g1f = c1[s0 + 1], b1f = c2[s0 + 1];
                    float r2f = c0[s1], g2f = c1[s1], b2f = c2[s1];
                    float r3f = c0[s1 + 1], g3f = c1[s1 + 1], b3f = c2[s1 + 1];
                    // 用减法一次性检验 12 个通道是否含 NaN/Inf，命中再设标志避免分支污染热路径。
                    float check = (r0f + g0f + b0f) + (r1f + g1f + b1f) + (r2f + g2f + b2f) + (r3f + g3f + b3f);
                    if (check - check != 0f)
                    {
                        Volatile.Write(ref bad, 1);
                        state?.Stop();
                        return;
                    }
                    int r0 = MemoryModelMath.ToByte(r0f), g0 = MemoryModelMath.ToByte(g0f), b0 = MemoryModelMath.ToByte(b0f);
                    int r1 = MemoryModelMath.ToByte(r1f), g1 = MemoryModelMath.ToByte(g1f), b1 = MemoryModelMath.ToByte(b1f);
                    int r2 = MemoryModelMath.ToByte(r2f), g2 = MemoryModelMath.ToByte(g2f), b2 = MemoryModelMath.ToByte(b2f);
                    int r3 = MemoryModelMath.ToByte(r3f), g3 = MemoryModelMath.ToByte(g3f), b3 = MemoryModelMath.ToByte(b3f);
                    y0[0] = (byte)((77 * r0 + 150 * g0 + 29 * b0 + 128) >> 8);
                    y0[1] = (byte)((77 * r1 + 150 * g1 + 29 * b1 + 128) >> 8);
                    y1[0] = (byte)((77 * r2 + 150 * g2 + 29 * b2 + 128) >> 8);
                    y1[1] = (byte)((77 * r3 + 150 * g3 + 29 * b3 + 128) >> 8);
                    int r = r0 + r1 + r2 + r3, g = g0 + g1 + g2 + g3, b = b0 + b1 + b2 + b3;
                    uPtr[px] = (byte)Math.Clamp(128 + ((-43 * r - 85 * g + 128 * b + 512) >> 10), 0, 255);
                    vPtr[px] = (byte)Math.Clamp(128 + ((128 * r - 107 * g - 21 * b + 512) >> 10), 0, 255);
                }
            }

            if (copyH >= 128) Parallel.For(0, pairRows, ProcessPairRow);
            else for (int row = 0; row < pairRows; row++) ProcessPairRow(row, null);
        }

        ct.ThrowIfCancellationRequested();
        if (bad != 0)
            throw new InvalidOperationException("模型输出含 NaN/Inf，拒绝把坏帧写入成片");
    }
}
