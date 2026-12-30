using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;

namespace ALHPro;

public static partial class VideoService
{
    private sealed class BlurEngineException(string message, Exception inner, bool allowRouteFallback = false) : Exception(message, inner)
    {
        public bool AllowRouteFallback { get; } = allowRouteFallback;
    }

    private static bool CanRetryBlurOnFileRoute(Exception ex, bool usesDml)
        => usesDml && ex.GetBaseException() is not (OperationCanceledException or OutOfMemoryException)
            && GpuFault.IsVramShortage(ex) && !EsrganOnnxService.DmlDeviceDead;

    // 每张实际使用的卡只保留当前权重通过自检的档位。并发任务共用自检结果，独立持有会话。
    private sealed class RifeProbeState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public (string Path, long Size, DateTime Written)? Model;
        public readonly HashSet<int> PassedTiles = new();
    }

    private static readonly ConcurrentDictionary<(int Index, string Name), RifeProbeState> RifeBlurProbeCache = new();

    // 预检和编码可能跨 Task.Run。只随当前异步流程传递核对过的适配器身份，不让全局设备表的临时空窗改变选择。
    private static readonly AsyncLocal<(int Requested, DxgiAdapterInfo Adapter)?> VerifiedBlurAdapter = new();

    internal static int ResolveBlurDmlDevice(int requestedGpu)
        => ResolveBlurAdapter(requestedGpu, null, default).Index;

    private static DxgiAdapterInfo ResolveBlurAdapter(int requestedGpu, DxgiAdapterInfo? verified, CancellationToken ct)
        => SelectBlurAdapter(requestedGpu, verified, () => VulkanCheck.Devices.ToArray(),
            () => VulkanCheck.EnsureEnumerated(1500), EngineService.HardwareDxgiAdapters, ct);

    private static DxgiAdapterInfo SelectBlurAdapter(int requestedGpu, DxgiAdapterInfo? verified,
        Func<(int Id, string Name)[]> snapshot, Action waitForDevices, Func<List<DxgiAdapterInfo>> hardware,
        CancellationToken ct)
    {
        // 先尊重仅 CPU 的请求。即使 Vulkan 未枚举或只有 DXGI 可用，也不能擅自选卡。
        if (requestedGpu < 0)
            throw new InvalidOperationException("当前设备设为仅 CPU，高质量 RIFE 运动模糊需要显卡，请在设置中切换显卡或改用快速 (ALH Frame)");

        bool sawDevices = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            (int Id, string Name)[] before, after;
            List<DxgiAdapterInfo> adapters;
            try
            {
                before = snapshot();
                if (attempt == 0 && before.Length == 0 && !verified.HasValue)
                {
                    waitForDevices();
                    ct.ThrowIfCancellationRequested();
                    before = snapshot();
                }
                // 映射与是否允许 DXGI 兜底使用同一份快照。填表恰好跨过 DXGI 枚举时重取一次。
                adapters = hardware();
                after = snapshot();
            }
            catch (ArgumentException) when (attempt == 0)
            {
                // List.ToArray 与 VulkanCheck 的 Clear/AddRange 交错。
                sawDevices = true;
                continue;
            }
            sawDevices |= before.Length != 0 || after.Length != 0;
            if (!before.AsSpan().SequenceEqual(after)) continue;
            if (before.Length > 0)
            {
                // 用户明确指定的核显也应按名称映射，不能因另外一张卡显存更大而改选它。
                string? name = Array.Find(before, x => x.Id == requestedGpu).Name;
                foreach (var adapter in adapters)
                    if (adapter.IsHardware && GpuSelectionRules.NameMatches(adapter.Name, name)) return adapter;
                throw new InvalidOperationException($"无法将所选显卡 #{requestedGpu}（{name ?? "未枚举到"}）匹配到 DirectML 硬件，请重新选择显卡");
            }
            if (verified is { } previous)
            {
                foreach (var adapter in adapters)
                    if (adapter.IsHardware && adapter.Index == previous.Index && adapter.Name == previous.Name) return adapter;
                throw new InvalidOperationException("运动模糊预检时的显卡已不可用，请重新选择显卡");
            }
            if (sawDevices) break;
            var pick = DmlDeviceRouting.PickFallback(adapters);
            if (pick.Index < 0) throw new InvalidOperationException($"未找到可用的 DirectML 显卡（{pick.Reason}）");
            AppLogger.Info($"运动模糊 使用 DXGI 硬件枚举选择 DirectML #{pick.Index}，{pick.Reason}");
            return adapters.First(a => a.Index == pick.Index);
        }
        throw new InvalidOperationException("显卡枚举结果正在变化，请稍后重试");
    }

    private static (string Path, long Size, DateTime Written) BlurModelFingerprint(string path)
    {
        var file = new FileInfo(path);
        return (file.FullName, file.Length, file.LastWriteTimeUtc);
    }

    private static MemoryDmlRife OpenBlurRife(int width, int height, int gpu, CancellationToken ct, bool preflight = false)
    {
        ct.ThrowIfCancellationRequested();
        var previous = VerifiedBlurAdapter.Value;
        var adapter = ResolveBlurAdapter(gpu, previous?.Requested == gpu ? previous.Value.Adapter : null, ct);
        int dml = adapter.Index;
        var model = BlurModelFingerprint(RifeOnnxService.RequireModelPath());
        // 即便已通过画面自检，也要验证当前可以在目标卡建会话。下层只接收已解析的 DML 号及补偶后的宽高。
        var rife = MemoryDmlRife.FromDmlDevice(dml, (width + 1) & ~1, (height + 1) & ~1, ct);
        try
        {
            VerifyBlurRife(adapter, model, () => rife.TileLimit, rife.Interpolate, ct);
            if (preflight) VerifiedBlurAdapter.Value = (gpu, adapter);
            return rife;
        }
        catch
        {
            rife.Dispose();
            throw;
        }
    }

    private static void VerifyBlurRife(DxgiAdapterInfo adapter, (string Path, long Size, DateTime Written) model,
        Func<int> tileLimit, Action<byte[], byte[], int, int, float, byte[]> interpolate, CancellationToken ct)
    {
        int dml = adapter.Index;
        var state = RifeBlurProbeCache.GetOrAdd((dml, adapter.Name), static _ => new RifeProbeState());
        state.Gate.Wait(ct);
        try
        {
            int tile = tileLimit();
            if (state.Model != model) state.PassedTiles.Clear();
            if (state.PassedTiles.Contains(tile) && BlurModelFingerprint(model.Path) == model)
            {
                AppLogger.Info($"运动模糊 复用 RIFE 画面自检结论 (DirectML #{dml} / {model.Path} / 分块 {tile})");
                return;
            }
            // 始终使用已知渐变图。分块模式用超过单块边长上限的窄条覆盖实际切分和拼接，无需整张 4K 探针。
            int w = tile > 0 ? tile + tile / 2 : 192;
            const int h = 128;
            byte[] left = new byte[w * h * 3], right = new byte[left.Length], mid = new byte[left.Length];
            MemoryRifeProbe.Paint(left, w, h, 0);
            MemoryRifeProbe.Paint(right, w, h, 2);
            interpolate(left, right, w, h, .5f, mid);
            ct.ThrowIfCancellationRequested();
            if (!MemoryRifeProbe.IsSane(mid, w, h))
            {
                AppLogger.Warn($"运动模糊 RIFE 画面自检未通过，渐变测试图出现黑帧、黑带或亮度偏差过大 (DirectML #{dml} / {model.Path} / {w}×{h} / 分块 {tileLimit()})");
                throw new InvalidDataException("RIFE 画面自检未通过");
            }
            if (BlurModelFingerprint(model.Path) != model)
                throw new InvalidDataException("自检期间 RIFE 模型文件已变更，请重试");
            // 显存不足后若缩块重试成功，不能据此认定更大的原分块档位也已通过。
            if (tileLimit() == tile)
            {
                state.Model = model;
                state.PassedTiles.Add(tile);
            }
        }
        finally { state.Gate.Release(); }
    }

    private static void ValidateBlurDimensionsAndFps(int width, int height, double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0)
            throw new ArgumentException("请检查运动模糊帧率设置");
        if (width < 2 || height < 2 || width > 16384 || height > 16384)
            throw new ArgumentException("运动模糊需要宽高在 2 到 16384 之间的视频");
        int pw = (width + 1) & ~1, ph = (height + 1) & ~1;
        if (pw > 16384 || ph > 16384 || (long)pw * ph > (64L << 20))
            throw new ArgumentException("运动模糊补齐偶数尺寸后超出分辨率上限");
    }

    private static void CheckBlurFileBudget(int width, int height, MotionBlurSettings settings)
    {
        long budget = MotionBlurProcessor.FileRouteBudgetBytes(
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, SafeRender.AvailableRamNowGB());
        long need = MotionBlurProcessor.EstimateBytes(width, height, settings);
        if (need > budget)
            throw new InvalidOperationException(
                $"运动模糊内存不足 ({width}×{height}，预计 {need >> 20} MB，可用预算 {budget >> 20} MB)，请降低输出分辨率或关闭其他占用内存的程序");
    }

    private static void PreflightMotionBlur(int width, int height, double fps,
        MotionBlurSettings settings, int gpu, bool isMemoryRoute, CancellationToken ct)
    {
        VerifiedBlurAdapter.Value = null;
        if (!settings.Active) return;
        ct.ThrowIfCancellationRequested();
        ValidateBlurDimensionsAndFps(width, height, fps);

        // 内存路线由 TryMemoryVideoAsync 联合精算预算；文件路线此时其他阶段已退出，使用独立预算。
        if (!isMemoryRoute) CheckBlurFileBudget(width, height, settings);

        if (settings.HighQuality)
        {
            try
            {
                // 在长时间拆帧、分析、补帧、超分开始之前，实际建会话并验证画面，随后立即释放。
                using var probe = OpenBlurRife(width, height, gpu, ct, preflight: true);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                bool vramShort = CanRetryBlurOnFileRoute(ex, usesDml: true);
                string msg = ex.Message.Contains("当前设备设为仅 CPU", StringComparison.Ordinal)
                    ? ex.Message
                    : $"运动模糊预检失败，请检查显卡和 RIFE 模型，或改用快速 (ALH Frame)。{ex.Message}";
                throw new BlurEngineException(msg, ex, allowRouteFallback: vramShort);
            }
        }
        else
        {
            try
            {
                // 通过最小尺寸处理器轻量验证 alhframe.dll 可加载且可初始化（不常驻）。
                using var probe = new MotionBlurProcessor(32, 32, 25, new MotionBlurSettings(0, 50, 80, 0));
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new BlurEngineException(
                    $"运动模糊预检失败，请检查安装目录中的 alhframe.dll 是否完整或被安全软件拦截。{ex.Message}", ex);
            }
        }
    }

    private sealed class BlurSession : IDisposable
    {
        private readonly MemoryDmlRife? _rife;
        public MotionBlurProcessor Processor { get; }

        public BlurSession(int w, int h, double fps, MotionBlurSettings settings, int gpu, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            AppLogger.Info($"运动模糊 {settings}，{w}×{h}，{fps:0.###} fps");
            try
            {
                if (settings.HighQuality)
                {
                    _rife = OpenBlurRife(w, h, gpu, ct);
                    Processor = new MotionBlurProcessor(w, h, fps, settings,
                        rife: null, rifePair: _rife.InterpolatePair);
                }
                else Processor = new MotionBlurProcessor(w, h, fps, settings);
            }
            catch (Exception ex)
            {
                _rife?.Dispose();
                if (ex is OperationCanceledException or OutOfMemoryException) throw;
                bool vramShort = CanRetryBlurOnFileRoute(ex, settings.HighQuality);
                string msg = ex.Message.Contains("当前设备设为仅 CPU", StringComparison.Ordinal)
                    ? ex.Message
                    : $"运动模糊启动失败，{(settings.HighQuality ? "请检查显卡和 RIFE 模型，或改用快速 (ALH Frame)" : "请检查安装目录中的 alhframe.dll 和视频尺寸")}。{ex.Message}";
                throw new BlurEngineException(msg, ex, allowRouteFallback: vramShort);
            }
        }

        public bool Push(byte[] rgb, long ptsUs, CancellationToken ct)
            => ProcessBlurFrame(Processor, _rife != null, rgb, ptsUs, ct);

        public bool Flush(CancellationToken ct)
            => ProcessBlurFrame(Processor, _rife != null, null, 0, ct);

        public void Dispose()
        {
            try { Processor.Dispose(); }
            finally { _rife?.Dispose(); }
        }
    }

    // 只转换处理器自身的错误，读写、编码与提交异常仍交给各自的流水线处理。
    private static bool ProcessBlurFrame(MotionBlurProcessor processor, bool usesDml, byte[]? rgb,
        long ptsUs, CancellationToken ct)
    {
        try { return rgb == null ? processor.Flush(ct) : processor.Push(rgb, ptsUs, ct); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or BlurEngineException))
        {
            throw new BlurEngineException(
                $"运动模糊推理失败 ({(usesDml ? "RIFE" : "ALH Frame")})。{ex.Message}", ex,
                allowRouteFallback: CanRetryBlurOnFileRoute(ex, usesDml));
        }
    }

    private static async Task ApplyMotionBlurAsync(string directory, double fps, IReadOnlyList<double>? durations,
        MotionBlurSettings settings, int gpu, IProgress<(int pct, string msg)>? progress, Func<Task>? pause, CancellationToken ct,
        int pctFrom = 85, int pctTo = 95)
    {
        string[] paths = Directory.EnumerateFiles(directory, "frame_*.jpg")
            .OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length < 2) return;
        if (pctTo < pctFrom) pctTo = pctFrom;
        int CalcPct(int done) => pctFrom + (int)((long)(pctTo - pctFrom) * done / paths.Length);

        // 首帧只解码一次，同时核对文件路线的实际尺寸与内存预算。
        int w = 0, h = 0;
        byte[] curr = [];
        ReadBlurBitmap(paths[0], ct, first =>
        {
            (w, h) = (first.Width, first.Height);
            ValidateBlurDimensionsAndFps(w, h, fps);
            CheckBlurFileBudget(w, h, settings);
            curr = new byte[checked(w * h * 3)];
            ReadRgb24(first, curr);
        });
        using var session = new BlurSession(w, h, fps, settings, gpu, ct);
        var blur = session.Processor;
        var next = new byte[curr.Length];
        using var bitmap = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var jpeg = ImageCodecInfo.GetImageEncoders().First(x => x.FormatID == ImageFormat.Jpeg.Guid);
        using var quality = new EncoderParameters(1);
        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 100L);
        string temp = Path.Combine(directory, $"blur-{Guid.NewGuid():N}.tmp");
        double time = 0;
        long nextUpdate = 0;
        long nextRestCheck = Environment.TickCount64 + 30_000;
        var io = new FrameIoTasks();
        using var ioStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken ioToken = ioStop.Token;
        try
        {
            for (int i = 0; i <= paths.Length; i++)
            {
                await io.BeforeFrameAsync(pause, ct).ConfigureAwait(false);
                if (Environment.TickCount64 >= nextRestCheck)
                {
                    // BeforeFrameAsync 已取回预读帧，休息降温前还需排空回写。
                    await io.FinishWriteAsync().ConfigureAwait(false);
                    await SafeRender.RestIfDueAsync(CalcPct(i), progress, ct).ConfigureAwait(false);
                    nextRestCheck = Environment.TickCount64 + 30_000;
                }
                if (i < paths.Length)
                {
                    if (i > 0) (curr, next) = (next, curr);
                    // 预读下一帧与当前帧 blur.Push 并行；上一帧的 JPEG 编码与原子替换亦在后台重叠进行。
                    if (i + 1 < paths.Length)
                    {
                        string nextPath = paths[i + 1];
                        byte[] nextBuf = next;
                        io.StartRead(() => ReadBlurBitmap(nextPath, ioToken, bmp =>
                        {
                            if (bmp.Width != w || bmp.Height != h)
                                throw new InvalidDataException($"运动模糊输入帧尺寸异常 {bmp.Width}×{bmp.Height}，预期 {w}×{h}，文件 {nextPath}");
                            ReadRgb24(bmp, nextBuf);
                        }), ioToken);
                    }
                    session.Push(curr, (long)Math.Round(time * 1e6), ct);
                    // 缺少时长表时使用标称帧率。无效的 VFR 间隔保留重复 PTS，交由处理器关闭该次曝光。
                    double duration = durations != null && i < durations.Count ? durations[i] : 1 / fps;
                    if (double.IsFinite(duration) && duration > 0) time += duration;
                }
                else session.Flush(ct);
                if (i > 0 && blur.OutputChanged)
                {
                    // 仅保留单个在飞写任务，确保严格按顺序原子替换 paths[i - 1]（保护相邻 hold 硬链接）。
                    await io.FinishWriteAsync().ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    CopyBlurFrame(bitmap, blur.Output);
                    string targetPath = paths[i - 1];
                    io.StartWrite(() => SaveBlurFrame(bitmap, temp, targetPath, jpeg, quality, ioToken), ioToken);
                }
                if (i < paths.Length && Environment.TickCount64 >= nextUpdate)
                {
                    progress?.Report((CalcPct(i), $"运动模糊 {(settings.HighQuality ? "RIFE" : "ALH Frame")} {i}/{paths.Length} 帧"));
                    nextUpdate = Environment.TickCount64 + 250;
                }
            }
            await io.FinishWriteAsync().ConfigureAwait(false);
            progress?.Report((pctTo, $"运动模糊 {(settings.HighQuality ? "RIFE" : "ALH Frame")} {paths.Length}/{paths.Length} 帧"));
        }
        catch
        {
            // 中断并发的退避，等待读写退出后才能释放位图或删除临时文件。保留主异常及并发失败的诊断。
            ioStop.Cancel();
            await io.DrainAfterErrorAsync((message, ex) => AppLogger.Error($"运动模糊 {message}", ex)).ConfigureAwait(false);
            throw;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static byte[] ReadFileBytesShared(string path, CancellationToken ct)
    {
        byte[] result = Array.Empty<byte>();
        IO_RETRY.Run("读取运动模糊帧", path, () =>
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            long len = fs.Length;
            if (len <= 0 || len > int.MaxValue)
                throw new InvalidDataException($"运动模糊输入帧大小异常 ({len} 字节): {path}");
            var buf = new byte[(int)len];
            try { fs.ReadExactly(buf); }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException($"运动模糊输入帧读取不完整，文件 {path}", ex);
            }
            result = buf;
        }, AppLogger.Info, ct);
        return result;
    }

    private static void ReadBlurBitmap(string path, CancellationToken ct, Action<Bitmap> read)
    {
        // 共享读入内存后立即释放文件句柄，避免相邻硬链接替换与杀软扫描时的共享冲突。
        byte[] encoded = ReadFileBytesShared(path, ct);
        ct.ThrowIfCancellationRequested();
        // GDI+ 可能将截断 JPEG 的缺失像素补灰。按魔数检查，允许上游兜底复制的 PNG 以及 EOI 后的附加数据。
        ReadOnlySpan<byte> eoi = [0xff, 0xd9];
        if (encoded.Length >= 2 && encoded[0] == 0xff && encoded[1] == 0xd8 && encoded.AsSpan().LastIndexOf(eoi) < 0)
            throw new InvalidDataException($"运动模糊输入帧不完整，JPEG 缺少结束标记，文件 {path}");
        using var ms = new MemoryStream(encoded, writable: false);
        Bitmap bmp;
        try { bmp = new Bitmap(ms); }
        catch (Exception ex) when (ex is ArgumentException or ExternalException)
        {
            throw new InvalidDataException($"运动模糊输入帧损坏或无法解码，文件 {path}", ex);
        }
        using (bmp) read(bmp);
    }

    private static unsafe void ReadRgb24(Bitmap bmp, byte[] dst)
    {
        int expectedW = bmp.Width, expectedH = bmp.Height;
        int rowBytes = checked(expectedW * 3);
        if (dst.Length < (long)rowBytes * expectedH)
            throw new ArgumentException("运动模糊读取缓冲区过小", nameof(dst));
        var rect = new Rectangle(0, 0, expectedW, expectedH);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            nint srcBase = data.Scan0;
            fixed (byte* dstPtr = dst)
            {
                nint dstBase = (nint)dstPtr;
                int workers = expectedW < 64 || expectedH < 64 ? 1 :
                    Math.Clamp(Math.Min(Environment.ProcessorCount - 1, (int)((long)expectedW * expectedH / (320L * 240))), 1, 4);
                if (workers == 1)
                {
                    SwapBgrRows(srcBase, dstBase, 0, expectedH, expectedW, stride, rowBytes);
                }
                else
                {
                    int chunk = (expectedH + workers - 1) / workers;
                    Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, w =>
                    {
                        int y0 = w * chunk;
                        int y1 = Math.Min(expectedH, y0 + chunk);
                        if (y0 < y1) SwapBgrRows(srcBase, dstBase, y0, y1, expectedW, stride, rowBytes);
                    });
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    private static long? TryGetFreeDiskBytesForPath(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch { return null; }
    }

    private static void SaveBlurFrame(Bitmap bitmap, string temp, string targetPath,
        ImageCodecInfo jpeg, EncoderParameters quality, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            bitmap.Save(temp, jpeg, quality);
            // 只原子替换目录项，保护相邻的硬链接帧。
            IO_RETRY.Run("替换运动模糊帧", targetPath, () => File.Move(temp, targetPath, true), AppLogger.Info, ct);
        }
        catch (Exception ex) when (ex is ExternalException or IOException or UnauthorizedAccessException)
        {
            long? free = TryGetFreeDiskBytesForPath(temp);
            if (ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
                || (ex is ExternalException && free is < (64L << 20)) || MemoryVideoLimits.IsStorageFailure(ex.Message))
                throw new IOException($"临时盘空间不足，无法写入运动模糊帧 {targetPath}，请清理临时目录或更换临时盘。", ex);
            throw new IOException($"写入运动模糊帧失败，文件 {targetPath}。{ex.Message}", ex);
        }
    }

    private static unsafe void CopyBlurFrame(Bitmap bitmap, byte[] rgb)
    {
        int width = bitmap.Width, height = bitmap.Height;
        int rowBytes = checked(width * 3);
        if (rgb.Length < (long)rowBytes * height)
            throw new ArgumentException("运动模糊输出 RGB 缓冲区过小", nameof(rgb));
        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            nint dstBase = data.Scan0;
            fixed (byte* srcPtr = rgb)
            {
                nint srcBase = (nint)srcPtr;
                int workers = width < 64 || height < 64 ? 1 :
                    Math.Clamp(Math.Min(Environment.ProcessorCount - 1, (int)((long)width * height / (320L * 240))), 1, 4);
                if (workers == 1)
                {
                    SwapBgrRows(srcBase, dstBase, 0, height, width, rowBytes, stride);
                }
                else
                {
                    int chunk = (height + workers - 1) / workers;
                    Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, w =>
                    {
                        int y0 = w * chunk;
                        int y1 = Math.Min(height, y0 + chunk);
                        if (y0 < y1) SwapBgrRows(srcBase, dstBase, y0, y1, width, rowBytes, stride);
                    });
                }
            }
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static unsafe void SwapBgrRows(nint srcBase, nint dstBase, int y0, int y1, int width, int srcStride, int dstStride)
    {
        for (int y = y0; y < y1; y++)
        {
            byte* sp = (byte*)srcBase + (long)y * srcStride;
            byte* dp = (byte*)dstBase + (long)y * dstStride;
            int x = 0;
            for (; x + 4 <= width; x += 4, sp += 12, dp += 12)
            {
                dp[0] = sp[2]; dp[1] = sp[1]; dp[2] = sp[0];
                dp[3] = sp[5]; dp[4] = sp[4]; dp[5] = sp[3];
                dp[6] = sp[8]; dp[7] = sp[7]; dp[8] = sp[6];
                dp[9] = sp[11]; dp[10] = sp[10]; dp[11] = sp[9];
            }
            for (; x < width; x++, sp += 3, dp += 3)
            {
                dp[0] = sp[2];
                dp[1] = sp[1];
                dp[2] = sp[0];
            }
        }
    }
}
