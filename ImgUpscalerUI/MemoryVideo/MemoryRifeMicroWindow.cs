using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ALHPro;

/// <summary>
/// 极速无压缩 PNG（zlib Stored 模式）写入器与 BGR→RGB 读回工具，专供 RIFE 原生 GPU 滚动微窗使用。
/// 写入 OS 页缓存毫秒级完成、100% 无损且零外部依赖。
/// </summary>
internal static class FastStorePng
{
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly byte[] IhdrType = { (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
    private static readonly byte[] IdatType = { (byte)'I', (byte)'D', (byte)'A', (byte)'T' };
    private static readonly byte[] IendType = { (byte)'I', (byte)'E', (byte)'N', (byte)'D' };
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = crc;
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c;
    }

    private static uint Adler32Update(uint adler, ReadOnlySpan<byte> data)
    {
        const uint mod = 65521;
        uint s1 = adler & 0xFFFF;
        uint s2 = (adler >> 16) & 0xFFFF;
        int i = 0;
        int len = data.Length;
        while (len > 0)
        {
            int n = Math.Min(len, 5552);
            len -= n;
            while (n-- > 0)
            {
                s1 += data[i++];
                s2 += s1;
            }
            s1 %= mod;
            s2 %= mod;
        }
        return (s2 << 16) | s1;
    }

    private static void WriteChunk(Stream fs, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], (uint)payload.Length);
        type.CopyTo(header[4..]);
        fs.Write(header);
        if (!payload.IsEmpty) fs.Write(payload);
        uint crc = UpdateCrc(0xFFFFFFFFu, type);
        if (!payload.IsEmpty) crc = UpdateCrc(crc, payload);
        crc ^= 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        fs.Write(crcBytes);
    }

    /// <summary>以无压缩 RGB24 PNG 写出帧文件（单次顺序写盘，几乎零 CPU 耗时）。</summary>
    internal static void WriteRgb24(string path, byte[] rgb, int width, int height)
    {
        int rowBytes = checked(width * 3);
        int rawRowLen = checked(rowBytes + 1);
        long rawLen = (long)rawRowLen * height;
        const int maxBlock = 65535;
        long blockCount = (rawLen + maxBlock - 1) / maxBlock;
        long zlibLen = checked(2 + rawLen + blockCount * 5 + 4);

        byte[] raw = ArrayPool<byte>.Shared.Rent(checked((int)rawLen));
        byte[] zlib = ArrayPool<byte>.Shared.Rent(checked((int)zlibLen));
        try
        {
            // 1) 构造滤镜字节=0 的原始行数据
            for (int y = 0; y < height; y++)
            {
                int dst = y * rawRowLen;
                raw[dst] = 0;
                Buffer.BlockCopy(rgb, y * rowBytes, raw, dst + 1, rowBytes);
            }
            // 2) 计算 Adler32 并封装 zlib Stored 块（CMF=0x78, FLG=0x01）
            int zPos = 0;
            zlib[zPos++] = 0x78;
            zlib[zPos++] = 0x01;
            int offset = 0;
            int remaining = (int)rawLen;
            uint adler = 1;
            while (remaining > 0)
            {
                int take = Math.Min(remaining, maxBlock);
                bool final = take == remaining;
                zlib[zPos++] = (byte)(final ? 1 : 0);
                BinaryPrimitives.WriteUInt16LittleEndian(zlib.AsSpan(zPos, 2), (ushort)take);
                BinaryPrimitives.WriteUInt16LittleEndian(zlib.AsSpan(zPos + 2, 2), (ushort)(~take));
                zPos += 4;
                var slice = raw.AsSpan(offset, take);
                slice.CopyTo(zlib.AsSpan(zPos, take));
                adler = Adler32Update(adler, slice);
                zPos += take;
                offset += take;
                remaining -= take;
            }
            BinaryPrimitives.WriteUInt32BigEndian(zlib.AsSpan(zPos, 4), adler);
            zPos += 4;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            fs.Write(PngSignature);
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
            ihdr[8] = 8; // bit depth
            ihdr[9] = 2; // RGB color type
            ihdr[10] = 0;
            ihdr[11] = 0;
            ihdr[12] = 0;
            WriteChunk(fs, IhdrType, ihdr);
            WriteChunk(fs, IdatType, zlib.AsSpan(0, zPos));
            WriteChunk(fs, IendType, ReadOnlySpan<byte>.Empty);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
            ArrayPool<byte>.Shared.Return(zlib);
        }
    }

    /// <summary>将 PNG 读取为紧致 RGB24 字节数组（自动转换 GDI+ 内部的 BGR 顺序）。</summary>
    internal static unsafe void ReadRgb24(string path, byte[] dst, int expectedW, int expectedH)
    {
        using var bmp = new Bitmap(path);
        if (bmp.Width != expectedW || bmp.Height != expectedH)
            throw new InvalidDataException($"微窗补帧输出尺寸异常 {bmp.Width}x{bmp.Height}，预期 {expectedW}x{expectedH}");
        var rect = new Rectangle(0, 0, expectedW, expectedH);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            byte* baseSrc = (byte*)data.Scan0;
            fixed (byte* baseDst = dst)
            {
                byte* dPtr = baseDst;
                void ConvertRow(int y)
                {
                    byte* sp = baseSrc + (long)y * stride;
                    byte* dp = dPtr + (long)y * expectedW * 3;
                    for (int x = 0; x < expectedW; x++, sp += 3, dp += 3)
                    {
                        // GDI+ Format24bppRgb 在小端 x64 上实际存储为 B, G, R
                        dp[0] = sp[2];
                        dp[1] = sp[1];
                        dp[2] = sp[0];
                    }
                }
                if (expectedH >= 128) Parallel.For(0, expectedH, ConvertRow);
                else for (int y = 0; y < expectedH; y++) ConvertRow(y);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}

/// <summary>
/// RIFE 原生 GPU 滚动微窗执行器：每次仅在 TempRoot 暂存极少量源帧与输出帧（峰值 &lt; 50MB），
/// 调 rife-ncnn-vulkan-2026.exe 全程 GPU Vulkan 完成 rife.Warp 补帧，彻底避开 ncnn.dll 的 CPU Warp 回读瓶颈。
/// 每次窗口消费完毕立刻清空文件，任务结束/取消/异常在 Dispose 中删除整个目录。
/// </summary>
internal sealed class MemoryRifeMicroWindow : IDisposable
{
    private readonly string _rifeExe;
    private readonly string _modelDir;
    private readonly int _gpuId;
    private readonly string _rootDir;
    private readonly string _inDir;
    private readonly string _outDir;
    private bool _disposed;

    internal static bool CanUse(string? rifeExe, string model, bool rifeFailedProbe, out string modelDir)
    {
        modelDir = "";
        if (rifeFailedProbe || string.IsNullOrWhiteSpace(rifeExe) || !File.Exists(rifeExe)) return false;
        if (model is not ("rife-v4.6" or "rife-v4.13" or "rife-v4.26")) return false;
        string dir = Path.Combine(EngineService.EnginesDir, "rife", model);
        if (!File.Exists(Path.Combine(dir, "flownet.param")) || !File.Exists(Path.Combine(dir, "flownet.bin")))
            return false;
        modelDir = dir;
        return true;
    }

    internal MemoryRifeMicroWindow(string rifeExe, string modelDir, int gpuId)
    {
        _rifeExe = rifeExe;
        _modelDir = modelDir;
        _gpuId = gpuId;
        _rootDir = Path.Combine(EngineService.TempRoot, $"alh_rwin_{Guid.NewGuid():N}");
        _inDir = Path.Combine(_rootDir, "in");
        _outDir = Path.Combine(_rootDir, "out");
        Directory.CreateDirectory(_inDir);
        Directory.CreateDirectory(_outDir);
    }

    private static void ClearDirectoryFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// 对一批连续源帧（count &gt;= 2）执行整数倍率 multiplier 的原生 GPU 补帧。
    /// 调用方通过 onInterpolatedFrame(pairIndex, subStep, frameBuffer) 逐个接收 j = 1..multiplier-1 的插值帧；
    /// j = 0 直接使用内存中的原始左帧，无需重复读盘。
    /// </summary>
    internal async Task RunWindowAsync(
        byte[][] sourceFrames, int count, int width, int height, int multiplier,
        Func<Task>? pause, CancellationToken ct,
        Func<int, int, byte[], Task> onInterpolatedFrame)
    {
        if (count < 2 || multiplier < 2) return;
        ClearDirectoryFiles(_inDir);
        ClearDirectoryFiles(_outDir);
        int expectedOut = checked((count - 1) * multiplier + 1);
        byte[] readBuf = ArrayPool<byte>.Shared.Rent(checked(width * height * 3));
        try
        {
            // 1) 并行写出无压缩 PNG 源帧到 OS 页缓存
            Parallel.For(0, count, i =>
            {
                ct.ThrowIfCancellationRequested();
                FastStorePng.WriteRgb24(Path.Combine(_inDir, $"frame_{i + 1:D6}.png"), sourceFrames[i], width, height);
            });
            ct.ThrowIfCancellationRequested();
            if (pause != null) await pause().WaitAsync(ct).ConfigureAwait(false);

            // 2) 调用原厂 rife-ncnn-vulkan（接入 App.ActiveProcesses 统一管控取消/暂停，异步排空 stderr）
            string args = $"-i \"{_inDir}\" -o \"{_outDir}\" -n {expectedOut} -m \"{_modelDir}\" -g {_gpuId} -j 1:2:2 -f \"frame_%06d.png\"";
            var psi = new System.Diagnostics.ProcessStartInfo(_rifeExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(_rifeExe) ?? ".",
            };
            using var proc = App.ActiveProcesses.Start(psi) ?? throw new IOException("无法启动 RIFE GPU 补帧进程");
            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });
            var outDrain = proc.StandardOutput.ReadToEndAsync();
            var errDrain = proc.StandardError.ReadToEndAsync();
            try
            {
                // 超时按输出帧数给宽松上界（每帧 5s，最低 120s），暂停期间不计超时
                var deadline = Environment.TickCount64 + Math.Max(120_000L, expectedOut * 5_000L);
                while (!proc.HasExited)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref VideoService.IsPaused))
                    {
                        deadline = Environment.TickCount64 + Math.Max(120_000L, expectedOut * 5_000L);
                    }
                    else if (Environment.TickCount64 >= deadline)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        throw new TimeoutException("RIFE GPU 微窗补帧超时");
                    }
                    await Task.WhenAny(proc.WaitForExitAsync(ct), Task.Delay(250, ct)).ConfigureAwait(false);
                }
                await Task.WhenAll(outDrain, errDrain).ConfigureAwait(false);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            if (proc.ExitCode != 0)
            {
                string err = errDrain.IsCompletedSuccessfully ? errDrain.Result : "";
                throw new IOException($"RIFE GPU 微窗异常退出({proc.ExitCode}): {AlhPro.Core.VideoEncodeGuard.ExtractErrorSummary(err, 2, 240)}");
            }

            // 3) 校验输出文件齐全并按序回传插值帧（j = 1..multiplier-1）
            for (int pair = 0; pair < count - 1; pair++)
            {
                for (int step = 1; step < multiplier; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    int frameIdx = pair * multiplier + step + 1;
                    string framePath = Path.Combine(_outDir, $"frame_{frameIdx:D6}.png");
                    if (!File.Exists(framePath))
                        throw new InvalidDataException($"RIFE 微窗缺少输出帧 {frameIdx}/{expectedOut}");
                    FastStorePng.ReadRgb24(framePath, readBuf, width, height);
                    await onInterpolatedFrame(pair, step, readBuf).ConfigureAwait(false);
                }
            }
            // 校验末尾锚点帧存在且未提前截短
            string tailPath = Path.Combine(_outDir, $"frame_{expectedOut:D6}.png");
            if (!File.Exists(tailPath))
                throw new InvalidDataException($"RIFE 微窗缺少末尾锚点帧 {expectedOut}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            ClearDirectoryFiles(_inDir);
            ClearDirectoryFiles(_outDir);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (Directory.Exists(_rootDir)) Directory.Delete(_rootDir, recursive: true); } catch { }
    }
}
