using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// ALH Pro v1.5.3 audit0 修复回归测试（覆盖 #1, #2, #3, #4, #5, #11）。
/// </summary>
public class AuditFix153MemoryVideoTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ReadUiSource(string relPath)
        => File.ReadAllText(Path.Combine(FindRepoRoot(), "ImgUpscalerUI", relPath));

    // ===================== audit0 #1：微窗建目录失败清理与流水线异常联动退出 =====================

    [Fact]
    public void CreateMicroWindowDirs_SecondDirectoryFailureCleansUpRootAndFirstDir()
    {
        string baseTemp = Path.Combine(Path.GetTempPath(), $"alh_audit1_{Guid.NewGuid():N}");
        string rootDir = Path.Combine(baseTemp, "alh_rwin_test");
        string inDir = Path.Combine(rootDir, "in");
        string outDir = Path.Combine(rootDir, "out");
        try
        {
            // 用同名普通文件阻塞第二次 CreateDirectory(outDir)，在真实文件系统上复现半截初始化失败
            Directory.CreateDirectory(rootDir);
            File.WriteAllText(outDir, "block");

            Assert.Throws<IOException>(() =>
                MemoryVideoLimits.CreateMicroWindowDirs(rootDir, inDir, outDir));
            Assert.False(Directory.Exists(rootDir), "第二次建目录失败后必须递归清理 rootDir，绝不残留 in/ 或半截目录");
        }
        finally
        {
            try { if (Directory.Exists(baseTemp)) Directory.Delete(baseTemp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CreateMicroWindowDirs_InjectedSecondFailureRethrowsOriginalAndCleansUp()
    {
        string rootDir = Path.Combine(Path.GetTempPath(), $"alh_audit1_inj_{Guid.NewGuid():N}");
        string inDir = Path.Combine(rootDir, "in");
        string outDir = Path.Combine(rootDir, "out");
        int calls = 0;

        var ex = Assert.Throws<UnauthorizedAccessException>(() =>
            MemoryVideoLimits.CreateMicroWindowDirs(rootDir, inDir, outDir, dir =>
            {
                calls++;
                if (calls == 1) Directory.CreateDirectory(dir);
                else throw new UnauthorizedAccessException("disk read-only");
            }));

        Assert.Equal("disk read-only", ex.Message);
        Assert.Equal(2, calls);
        Assert.False(Directory.Exists(rootDir));
    }

    [Fact]
    public async Task PipelineInitFailure_CancelsDownstreamAndCompletesWithinTimeout()
    {
        // 验证与 VideoService.Memory.cs StreamMemoryAsync 一致的三段通道联动退出语义
        using var pipeCts = new CancellationTokenSource();
        var pToken = pipeCts.Token;
        var decodedCh = Channel.CreateBounded<int>(new BoundedChannelOptions(3) { FullMode = BoundedChannelFullMode.Wait });
        var encodeCh = Channel.CreateBounded<int>(new BoundedChannelOptions(3) { FullMode = BoundedChannelFullMode.Wait });
        bool disposed = false;

        var decodeTask = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 100; i++)
                    await decodedCh.Writer.WriteAsync(i, pToken);
                decodedCh.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                decodedCh.Writer.TryComplete(ex);
                pipeCts.Cancel();
                throw;
            }
        }, pToken);

        var encodeTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in encodeCh.Reader.ReadAllAsync(pToken)) { }
            }
            catch
            {
                pipeCts.Cancel();
                throw;
            }
        }, pToken);

        var inferTask = Task.Run(async () =>
        {
            try
            {
                await Task.Yield();
                throw new IOException("模拟微窗第二次建目录失败");
            }
            catch (Exception ex)
            {
                encodeCh.Writer.TryComplete(ex);
                pipeCts.Cancel();
                throw;
            }
            finally
            {
                disposed = true;
            }
        }, pToken);

        var allTask = Task.WhenAll(decodeTask, inferTask, encodeTask);
        var finished = await Task.WhenAny(allTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(allTask, finished);
        Assert.True(pipeCts.IsCancellationRequested);
        Assert.True(disposed);

        var errors = new List<Exception>();
        foreach (var t in new[] { encodeTask, inferTask, decodeTask })
        {
            if (t.IsFaulted && t.Exception != null) errors.AddRange(t.Exception.Flatten().InnerExceptions);
            else if (t.IsCanceled) errors.Add(new OperationCanceledException());
        }
        var root = MemoryVideoLimits.PickPipelineException(errors, outerCanceled: false);
        Assert.IsType<IOException>(root);
    }

    // ===================== audit0 #2：多卡显存解析、同型号保守值与实测 0 GB =====================

    [Fact]
    public void ParseAndMatchNvidiaSmiCsv_SelectsTargetGpuInReverseOrder()
    {
        const string csv =
            "0, NVIDIA GeForce RTX 4090, 24564, 16384\r\n" +
            "1, NVIDIA GeForce RTX 4060, 8188, 2048\r\n";

        var rows = GpuMemCounters.ParseNvidiaSmiCsv(csv);
        Assert.Equal(2, rows.Count);

        var match = GpuMemCounters.MatchNvidiaSmiGpu(rows, "NVIDIA GeForce RTX 4060", gpuId: 1);
        Assert.True(match.Found);
        Assert.Equal(8188.0 / 1024.0, match.TotalGb, precision: 4);
        Assert.Equal(2048.0 / 1024.0, match.FreeGb, precision: 4);

        // 即使 Vulkan 编号与 nvidia-smi 顺序相反，仍按目标卡名精确命中 4060，绝不误用 4090 的 16 GB 空闲
        var reverse = GpuMemCounters.MatchNvidiaSmiGpu(rows, "RTX 4060", gpuId: 0);
        Assert.True(reverse.Found);
        Assert.Equal(8188.0 / 1024.0, reverse.TotalGb, precision: 4);
        Assert.Equal(2048.0 / 1024.0, reverse.FreeGb, precision: 4);
    }

    [Fact]
    public void MatchNvidiaSmiCsv_SameModelReturnsConservativeMinimum()
    {
        const string csv =
            "0, NVIDIA GeForce RTX 4060, 8188, 6144\n" +
            "1, NVIDIA GeForce RTX 4060, 8188, 1536\n";

        var match = GpuMemCounters.MatchNvidiaSmiCsv(csv, "NVIDIA GeForce RTX 4060", gpuId: 0);
        Assert.True(match.Found);
        Assert.Equal(8188.0 / 1024.0, match.TotalGb, precision: 4);
        Assert.Equal(1536.0 / 1024.0, match.FreeGb, precision: 4);
    }

    [Fact]
    public void MatchNvidiaSmiCsv_MissingTargetOrAmbiguousMultiGpuReturnsNotFound()
    {
        const string multiCsv =
            "0, NVIDIA GeForce RTX 4090, 24564, 16384\n" +
            "1, NVIDIA GeForce RTX 4060, 8188, 2048\n";

        Assert.False(GpuMemCounters.MatchNvidiaSmiCsv(multiCsv, "AMD Radeon RX 6700 XT", gpuId: 1).Found);
        Assert.False(GpuMemCounters.MatchNvidiaSmiCsv(multiCsv, "", gpuId: 0).Found);
        Assert.False(GpuMemCounters.MatchNvidiaSmiCsv(multiCsv, "Microsoft Direct3D12 (NVIDIA GeForce RTX 4060)", gpuId: 0).Found);

        const string singleCsv = "0, NVIDIA GeForce RTX 4060, 8188, 4096\n";
        var single = GpuMemCounters.MatchNvidiaSmiCsv(singleCsv, "", gpuId: 0);
        Assert.False(single.Found); // 一行 NVIDIA 数据也可能来自混合显卡机器。
        Assert.False(GpuMemCounters.MatchNvidiaSmiCsv(singleCsv, null, gpuId: 1).Found);
        Assert.False(GpuMemCounters.MatchNvidiaSmiCsv(singleCsv, "Microsoft Direct3D12 (NVIDIA GeForce RTX 4060)", 0).Found);
        Assert.Equal(4.0, GpuMemCounters.MatchNvidiaSmiCsv(singleCsv, "RTX 4060").FreeGb, precision: 4);
    }

    [Fact]
    public void ParseAndMatchNvidiaSmiCsv_PreservesMeasuredZeroFreeVram()
    {
        const string csv = "0, NVIDIA GeForce RTX 4060, 8188, 0\n";
        var match = GpuMemCounters.MatchNvidiaSmiCsv(csv, "NVIDIA GeForce RTX 4060", gpuId: 0);
        Assert.True(match.Found);
        Assert.Equal(8188.0 / 1024.0, match.TotalGb, precision: 4);
        Assert.Equal(0.0, match.FreeGb, precision: 6);
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "realesr-animevideov3", 2, 10)]
    [InlineData("NVIDIA GeForce RTX 4090", "realesrgan-x4plus", 4, 12)]
    [InlineData("NVIDIA GeForce RTX 3090", "realesr-animevideov3", 2, 10)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", "realesr-animevideov3", 2, 10)]
    [InlineData("AMD Radeon RX 6700 XT", "realesr-animevideov3", 2, 10)]
    public void ResolveTilePlan_TreatsMeasuredZeroFreeVramAsTightestTier(
        string gpuName, string model, int nativeScale, int expectedOverlap)
    {
        var zeroFree = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", model, nativeScale, baseVideoTile: 512, effectiveVramGb: 18.0,
            gpuName, freeVramGbMeasured: 0.0);
        Assert.Equal((256, expectedOverlap, 1), zeroFree);

        var zeroFreeSmallBase = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", model, nativeScale, baseVideoTile: 160, effectiveVramGb: 18.0,
            gpuName, freeVramGbMeasured: 0.0);
        Assert.Equal((192, expectedOverlap, 1), zeroFreeSmallBase);
    }

    // ===================== audit0 #3：4K 2× 微窗预算自动缩窗与峰值约束 =====================

    [Fact]
    public void MicroWindow4K2xUnder1GiB_ShrinksSourceFramesAndFitsWithinBudget()
    {
        const int w = 3840, h = 2160, mult = 2;
        const long oneGiB = 1L << 30;
        long frameBytes = (long)w * h * 3;

        int legacyWinMax = MemoryVideoLimits.PlanMicroWindowSourceFrames(mult, maxOutputFrames: 96);
        Assert.Equal(48, legacyWinMax);
        Assert.True(legacyWinMax * frameBytes > oneGiB);

        int budgetedWinMax = MemoryVideoLimits.PlanMicroWindowSourceFrames(mult, w, h, oneGiB, maxOutputFrames: 96);
        int conc = MemoryVideoLimits.MicroWindowWriteConcurrency(4);
        long peak = MemoryVideoLimits.EstimateMicroWindowBytes(w, h, mult, budgetedWinMax, conc);

        // 含 ArrayPool 2 的幂取整（raw/zlib/readBuf 各 32 MiB）与 sourceFrames+8 并发源帧后，4K 2× 必须收紧至 23 帧
        Assert.Equal(23, budgetedWinMax);
        Assert.True(budgetedWinMax * frameBytes < oneGiB, "4K 2× 微窗仅源帧数组必须显著低于 1 GiB");
        Assert.True(peak <= oneGiB, $"4K 2× 微窗估算峰值 {peak} 必须 <= 1 GiB ({oneGiB})");
        Assert.True(MemoryVideoLimits.EstimateMicroWindowBytes(w, h, mult, budgetedWinMax + 1, conc) > oneGiB,
            "多 1 源帧即应超出 1 GiB 预算，确保估算贴合真实 2 的幂桶上限");
    }

    [Fact]
    public void MicroWindow1080p2xWith4xUpscaleUnder1GiB_ShrinksToFitOutputPool()
    {
        const int w = 1920, h = 1080, mult = 2;
        const long oneGiB = 1L << 30;

        int noUpscaleWin = MemoryVideoLimits.PlanMicroWindowSourceFrames(mult, w, h, oneGiB, maxOutputFrames: 96, outputScale: 1);
        Assert.Equal(48, noUpscaleWin);

        int up4xWin = MemoryVideoLimits.PlanMicroWindowSourceFrames(mult, w, h, oneGiB, maxOutputFrames: 96, outputScale: 4);
        long up4xPeak = MemoryVideoLimits.EstimateMicroWindowBytes(w, h, mult, up4xWin, writeConcurrency: 4, outputScale: 4);
        long noUpPeakAtSameWin = MemoryVideoLimits.EstimateMicroWindowBytes(w, h, mult, up4xWin, writeConcurrency: 4, outputScale: 1);

        Assert.InRange(up4xWin, 2, noUpscaleWin - 1);
        Assert.True(up4xPeak > noUpPeakAtSameWin, "启用 4× 超分后估算峰值必须额外计入 9 份放大输出帧池");
        Assert.True(up4xPeak <= oneGiB, $"1080p 2×+4× 超分微窗峰值 {up4xPeak} 必须 <= 1 GiB ({oneGiB})");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MemoryVideoLimits.EstimateMicroWindowBytes(w, h, mult, 2, 4, outputScale: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MemoryVideoLimits.EstimateMicroWindowBytes(w, h, mult, 2, 4, outputScale: 5));
        Assert.Throws<OverflowException>(() =>
            MemoryVideoLimits.EstimateMicroWindowBytes(int.MaxValue, int.MaxValue, 2, 2, 4, outputScale: 4));
    }

    [Fact]
    public void MicroWindowDiskFree_ShrinksWindowAndFallsBackWhenBelowTwoFrames()
    {
        const int w = 3840, h = 2160, mult = 2;
        long fullNeed = MemoryVideoLimits.EstimateMicroWindowDiskBytes(w, h, mult, 23);
        Assert.Equal(23, MemoryVideoLimits.ClampMicroWindowByDiskFree(23, w, h, mult, fullNeed + 1));

        // 仅够 5 源帧无压缩 in+out 及余量时自动收缩，且估算 <= 可用空间
        long fiveNeed = MemoryVideoLimits.EstimateMicroWindowDiskBytes(w, h, mult, 5);
        int shrunk = MemoryVideoLimits.ClampMicroWindowByDiskFree(23, w, h, mult, fiveNeed);
        Assert.Equal(5, shrunk);
        Assert.True(MemoryVideoLimits.EstimateMicroWindowDiskBytes(w, h, mult, shrunk) <= fiveNeed);

        // 连 2 源帧都放不下时返回 0（回退常规路线）
        long twoNeed = MemoryVideoLimits.EstimateMicroWindowDiskBytes(w, h, mult, 2);
        Assert.Equal(0, MemoryVideoLimits.ClampMicroWindowByDiskFree(23, w, h, mult, twoNeed - 1));
        Assert.Equal(0, MemoryVideoLimits.ClampMicroWindowByDiskFree(23, w, h, mult, 0));
    }

    [Fact]
    public void MicroWindow1080p2xUnder1GiB_KeepsFull48SourceFrames()
    {
        const long oneGiB = 1L << 30;
        int winMax = MemoryVideoLimits.PlanMicroWindowSourceFrames(2, 1920, 1080, oneGiB, maxOutputFrames: 96);
        Assert.Equal(48, winMax);
        Assert.True(MemoryVideoLimits.EstimateMicroWindowBytes(1920, 1080, 2, winMax, 4) <= oneGiB);
    }

    [Fact]
    public void MicroWindowTightBudget_ClampsAtTwoAndDetectsOverBudget()
    {
        const long tightBudget = 200L << 20;
        int winMax = MemoryVideoLimits.PlanMicroWindowSourceFrames(2, 3840, 2160, tightBudget);
        Assert.Equal(2, winMax);
        Assert.True(MemoryVideoLimits.EstimateMicroWindowBytes(3840, 2160, 2, winMax, 4) > tightBudget);
        Assert.Equal(1, MemoryVideoLimits.MicroWindowWriteConcurrency(0));
        Assert.Equal(1, MemoryVideoLimits.MicroWindowWriteConcurrency(1));
        Assert.Equal(2, MemoryVideoLimits.MicroWindowWriteConcurrency(2));
        Assert.Equal(4, MemoryVideoLimits.MicroWindowWriteConcurrency(16));
    }

    // ===================== audit0 #4：外部 RIFE 微窗首次合成画面探测 =====================

    [Fact]
    public async Task EnsureMicroWindowProbedAsync_RejectsAllBlackValidSizeFrameAndCachesFailure()
    {
        var cache = new ConcurrentDictionary<(string exe, string model, int gpuId, string sizeBucket), bool>();
        int invocations = 0;

        Task<byte[]> FakeBlackEngine(byte[] a, byte[] b, int w, int h, CancellationToken ct)
        {
            invocations++;
            // 返回尺寸合法但全黑的插值帧，模拟 exit 0 的坏引擎
            return Task.FromResult(new byte[w * h * 3]);
        }

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            MemoryVideoLimits.EnsureMicroWindowProbedAsync(
                cache, @"C:\fake\rife.exe", "rife-v4.26", gpuId: 0, width: 320, height: 192, FakeBlackEngine, CancellationToken.None));
        Assert.Equal(1, invocations);

        // 二次调用应直接命中失败缓存，不再重复拉起坏引擎
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            MemoryVideoLimits.EnsureMicroWindowProbedAsync(
                cache, @"C:\fake\rife.exe", "rife-v4.26", gpuId: 0, width: 320, height: 192, FakeBlackEngine, CancellationToken.None));
        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task EnsureMicroWindowProbedAsync_AcceptsValidMiddleFrameAndCachesPass()
    {
        var cache = new ConcurrentDictionary<(string exe, string model, int gpuId, string sizeBucket), bool>();
        int invocations = 0;

        Task<byte[]> FakeGoodEngine(byte[] a, byte[] b, int w, int h, CancellationToken ct)
        {
            invocations++;
            byte[] mid = new byte[w * h * 3];
            MemoryRifeProbe.Paint(mid, w, h, 1);
            return Task.FromResult(mid);
        }

        await MemoryVideoLimits.EnsureMicroWindowProbedAsync(
            cache, @"C:\fake\rife.exe", "rife-v4.26", gpuId: 0, width: 320, height: 192, FakeGoodEngine, CancellationToken.None);
        await MemoryVideoLimits.EnsureMicroWindowProbedAsync(
            cache, @"C:\fake\rife.exe", "rife-v4.26", gpuId: 0, width: 320, height: 192, FakeGoodEngine, CancellationToken.None);
        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task EnsureMicroWindowProbedAsync_IsolatesCacheAndSkipsCacheOnCancellation()
    {
        var cache = new ConcurrentDictionary<(string exe, string model, int gpuId, string sizeBucket), bool>();
        int calls = 0;

        Task<byte[]> BlackEngine(byte[] a, byte[] b, int w, int h, CancellationToken ct)
        {
            calls++;
            return Task.FromResult(new byte[w * h * 3]);
        }
        Task<byte[]> GoodEngine(byte[] a, byte[] b, int w, int h, CancellationToken ct)
        {
            calls++;
            byte[] mid = new byte[w * h * 3];
            MemoryRifeProbe.Paint(mid, w, h, 1);
            return Task.FromResult(mid);
        }

        // 失败记录按 (exe, model, gpuId, sizeBucket) 隔离
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            MemoryVideoLimits.EnsureMicroWindowProbedAsync(cache, @"C:\fake\rife1.exe", "rife-v4.6", 0, 1920, 1080, BlackEngine, CancellationToken.None));
        await MemoryVideoLimits.EnsureMicroWindowProbedAsync(cache, @"C:\fake\rife1.exe", "rife-v4.6", 1, 1920, 1080, GoodEngine, CancellationToken.None);
        await MemoryVideoLimits.EnsureMicroWindowProbedAsync(cache, @"C:\fake\rife1.exe", "rife-v4.26", 0, 1920, 1080, GoodEngine, CancellationToken.None);
        await MemoryVideoLimits.EnsureMicroWindowProbedAsync(cache, @"C:\fake\rife2.exe", "rife-v4.6", 0, 1920, 1080, GoodEngine, CancellationToken.None);
        await MemoryVideoLimits.EnsureMicroWindowProbedAsync(cache, @"C:\fake\rife1.exe", "rife-v4.6", 0, 3840, 2160, GoodEngine, CancellationToken.None);
        Assert.Equal(5, calls);

        // 取消探测绝不写入失败缓存
        using var cts = new CancellationTokenSource();
        var cancelCache = new ConcurrentDictionary<(string exe, string model, int gpuId, string sizeBucket), bool>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MemoryVideoLimits.EnsureMicroWindowProbedAsync(cancelCache, @"C:\fake\rife.exe", "rife-v4.26", 0, 320, 192,
                (a, b, w, h, token) =>
                {
                    cts.Cancel();
                    return Task.FromCanceled<byte[]>(cts.Token);
                },
                cts.Token));
        Assert.Empty(cancelCache);
    }

    // ===================== audit0 #5：合法去重尾帧消费与真缺/真多帧拦截 =====================

    private static MemoryFramePlan BuildDedupTrailingHoldPlan(int totalFrames = 120)
    {
        var pts = Enumerable.Range(0, totalFrames).Select(i => (long)Math.Round(i * 1_000_000d / 24.0)).ToList();
        long endUs = (long)Math.Round(totalFrames * 1_000_000d / 24.0);
        // 一拍二且关闭相位对齐，最后两帧（118、119）相同 → Grid 允许省略 119，末尾保留索引为 118
        var kept = MemoryFramePlan.Grid(totalFrames, step: 2, phase: 0, lastHoldStart: totalFrames - 2);
        Assert.Equal(totalFrames - 2, kept[^1]);
        return new MemoryFramePlan(pts, kept, endUs, 24.0, interpolate: false, multiplier: 1, targetRate: null, useContentRate: false);
    }

    [Fact]
    public async Task ConsumeDecodedFramesAsync_TrailingDedupHoldFramesSucceed()
    {
        var plan = BuildDedupTrailingHoldPlan(120);
        int available = 120;
        int readCount = 0;
        var keptEmitted = new List<int>();
        int pauseCalls = 0;

        Task<bool> ReadDiscard()
        {
            if (readCount >= available) return Task.FromResult(false);
            readCount++;
            return Task.FromResult(true);
        }

        Task<bool> ReadKept(int k, bool hasCut)
        {
            if (readCount >= available) return Task.FromResult(false);
            keptEmitted.Add(readCount);
            readCount++;
            return Task.FromResult(true);
        }

        await plan.ConsumeDecodedFramesAsync(
            ReadDiscard, ReadKept,
            () => { pauseCalls++; return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(120, readCount);
        Assert.Equal(plan.Kept, keptEmitted);
        Assert.Equal(120, pauseCalls);
    }

    [Fact]
    public async Task ConsumeDecodedFramesAsync_RealMissingTrailingFrameThrowsEndOfStream()
    {
        var plan = BuildDedupTrailingHoldPlan(120);
        int available = 119; // 真缺少末尾第 120 帧（索引 119）
        int readCount = 0;

        var ex = await Assert.ThrowsAsync<EndOfStreamException>(() =>
            plan.ConsumeDecodedFramesAsync(
                () => Task.FromResult(readCount++ < available),
                (k, hasCut) => Task.FromResult(readCount++ < available),
                pause: null, CancellationToken.None));

        Assert.Contains("119/120", ex.Message);
    }

    [Fact]
    public async Task ConsumeDecodedFramesAsync_RealExtraFrameBeyondPtsCountThrowsInvalidData()
    {
        var plan = BuildDedupTrailingHoldPlan(120);
        int available = 121; // 真多出一帧（第 121 帧）
        int readCount = 0;

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            plan.ConsumeDecodedFramesAsync(
                () => Task.FromResult(readCount++ < available),
                (k, hasCut) => Task.FromResult(readCount++ < available),
                pause: null, CancellationToken.None));

        Assert.Contains("解码帧数超过时间表", ex.Message);
    }

    // ===================== audit0 #11：MemoryUpscaleProbe 通道交换与容差 =====================

    private static byte[] SwapChannels(byte[] src, int c1, int c2)
    {
        var dst = (byte[])src.Clone();
        for (int i = 0; i < dst.Length; i += 3)
            (dst[i + c1], dst[i + c2]) = (dst[i + c2], dst[i + c1]);
        return dst;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void MemoryUpscaleProbe_RejectsAllChannelSwapsAndRotations(int scale)
    {
        int w = MemoryUpscaleProbe.ProbeWidth * scale;
        int h = MemoryUpscaleProbe.ProbeHeight * scale;
        byte[] valid = new byte[w * h * 3];
        MemoryUpscaleProbe.Paint(valid, w, h);
        Assert.True(MemoryUpscaleProbe.IsSane(valid, w, h, out string okReason), okReason);

        // R↔G、R↔B、G↔B 三种两两交换必须全部拦截
        Assert.False(MemoryUpscaleProbe.IsSane(SwapChannels(valid, 0, 1), w, h, out string rgReason));
        Assert.NotEmpty(rgReason);
        Assert.False(MemoryUpscaleProbe.IsSane(SwapChannels(valid, 0, 2), w, h, out string rbReason));
        Assert.NotEmpty(rbReason);
        Assert.False(MemoryUpscaleProbe.IsSane(SwapChannels(valid, 1, 2), w, h, out string gbReason));
        Assert.NotEmpty(gbReason);

        // (G,B,R) 与 (B,R,G) 两种循环置换也必须全部拦截
        byte[] gbr = new byte[valid.Length];
        byte[] brg = new byte[valid.Length];
        for (int i = 0; i < valid.Length; i += 3)
        {
            gbr[i] = valid[i + 1]; gbr[i + 1] = valid[i + 2]; gbr[i + 2] = valid[i];
            brg[i] = valid[i + 2]; brg[i + 1] = valid[i]; brg[i + 2] = valid[i + 1];
        }
        Assert.False(MemoryUpscaleProbe.IsSane(gbr, w, h, out _));
        Assert.False(MemoryUpscaleProbe.IsSane(brg, w, h, out _));

        // 局部单分区 R↔G 交换也必须拦截
        byte[] leftSwap = (byte[])valid.Clone();
        int bandW = (int)(w * 0.28);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < bandW; x++)
            {
                int p = (y * w + x) * 3;
                (leftSwap[p], leftSwap[p + 1]) = (leftSwap[p + 1], leftSwap[p]);
            }
        Assert.False(MemoryUpscaleProbe.IsSane(leftSwap, w, h, out _));
    }

    [Fact]
    public void MemoryUpscaleProbe_AcceptsScaledAndMildlyStylizedOutputs()
    {
        const int sw = MemoryUpscaleProbe.ProbeWidth, sh = MemoryUpscaleProbe.ProbeHeight;
        byte[] src = new byte[sw * sh * 3];
        MemoryUpscaleProbe.Paint(src, sw, sh);

        // 模拟 2× 双线性超分输出
        const int dw = sw * 2, dh = sh * 2;
        byte[] bilinear = new byte[dw * dh * 3];
        for (int y = 0; y < dh; y++)
        {
            double sy = y * (sh - 1.0) / (dh - 1.0);
            int y0 = (int)Math.Floor(sy), y1 = Math.Min(sh - 1, y0 + 1);
            double fy = sy - y0;
            for (int x = 0; x < dw; x++)
            {
                double sx = x * (sw - 1.0) / (dw - 1.0);
                int x0 = (int)Math.Floor(sx), x1 = Math.Min(sw - 1, x0 + 1);
                double fx = sx - x0;
                for (int c = 0; c < 3; c++)
                {
                    double v00 = src[(y0 * sw + x0) * 3 + c];
                    double v10 = src[(y0 * sw + x1) * 3 + c];
                    double v01 = src[(y1 * sw + x0) * 3 + c];
                    double v11 = src[(y1 * sw + x1) * 3 + c];
                    double top = v00 + (v10 - v00) * fx;
                    double bot = v01 + (v11 - v01) * fx;
                    bilinear[(y * dw + x) * 3 + c] = (byte)Math.Round(top + (bot - top) * fy);
                }
            }
        }
        Assert.True(MemoryUpscaleProbe.IsSane(bilinear, dw, dh, out string r1), r1);

        // 模拟轻度暖色偏移 / 亮度调整 / 35% 降饱和（避免误杀风格化或降噪模型）
        byte[] warm = (byte[])bilinear.Clone();
        byte[] bright = (byte[])bilinear.Clone();
        byte[] desat = (byte[])bilinear.Clone();
        for (int i = 0; i < bilinear.Length; i += 3)
        {
            warm[i] = (byte)Math.Clamp(bilinear[i] + 15, 0, 255);
            warm[i + 2] = (byte)Math.Clamp(bilinear[i + 2] - 15, 0, 255);
            bright[i] = (byte)Math.Clamp(bilinear[i] + 20, 0, 255);
            bright[i + 1] = (byte)Math.Clamp(bilinear[i + 1] + 20, 0, 255);
            bright[i + 2] = (byte)Math.Clamp(bilinear[i + 2] + 20, 0, 255);
            int luma = (bilinear[i] + bilinear[i + 1] + bilinear[i + 2]) / 3;
            desat[i] = (byte)Math.Round(bilinear[i] * 0.65 + luma * 0.35);
            desat[i + 1] = (byte)Math.Round(bilinear[i + 1] * 0.65 + luma * 0.35);
            desat[i + 2] = (byte)Math.Round(bilinear[i + 2] * 0.65 + luma * 0.35);
        }
        Assert.True(MemoryUpscaleProbe.IsSane(warm, dw, dh, out string r2), r2);
        Assert.True(MemoryUpscaleProbe.IsSane(bright, dw, dh, out string r3), r3);
        Assert.True(MemoryUpscaleProbe.IsSane(desat, dw, dh, out string r4), r4);
    }

    [Theory]
    [InlineData(0, null, null, false)]
    [InlineData(0, 0, 0, false)]
    [InlineData(0, 0, null, false)]
    [InlineData(1, 2, null, false)]
    [InlineData(1, null, 2, false)]
    [InlineData(2, 1, 1, false)]
    [InlineData(1, 0, 0, true)]
    [InlineData(0, 1, null, true)]
    [InlineData(0, null, 1, false)]
    [InlineData(0, 2, 1, false)]
    [InlineData(1, 1, 1, true)]
    public void SingleGpuFallbackRequiresConfirmedSingleAndNoMulti(
        int vkCount, int? dxgiCount, int? smiCount, bool expectedSingle)
    {
        Assert.Equal(expectedSingle, GpuMemCounters.CanUseSingleGpuFallback(vkCount, dxgiCount, smiCount));
    }

    [Fact]
    public void Both_gpu_backends_use_the_device_selected_for_the_job()
    {
        string video = ReadUiSource("VideoService.cs");
        Assert.Contains("SafeRender.GetVramSnapshotForGpu(upGpu)", video);
        Assert.Contains("SafeRender.GetVideoConcurrency(upVram)", video);
        Assert.Contains("SafeRender.GetVramSnapshotForDml(dmlGpu)", video);
        Assert.Contains("CreateSessions(concurrency, dmlGpu, dmlVram.BudgetGb)", video);
        string onnx = ReadUiSource("EsrganOnnxService.cs");
        Assert.Contains("SafeRender.GetVramSnapshotForDml(dmDevice)", onnx);
        Assert.Contains("SafeRender.GetOnnxTileSize(dmlVram)", onnx);
        foreach (string source in new[] { video, onnx, ReadUiSource("RifeOnnxService.cs") })
        {
            Assert.DoesNotContain("SafeRender.EffectiveVramGB", source);
            Assert.DoesNotContain("SafeRender.FreeVramMeasured", source);
        }
    }

    [Fact]
    public void Disabled_interpolation_does_not_apply_hidden_single_or_batch_fps_overrides()
    {
        string view = ReadUiSource("Views/VideoView.xaml.cs");
        Assert.Contains("int fpsMode = interp ? FpsModeRadios.SelectedIndex : 0;", view);
        Assert.Contains("if (interp && !useListFps)", view);
        Assert.Contains("if (interp && useListFps)", view);
        string video = ReadUiSource("VideoService.cs");
        int clear = video.IndexOf("if (!frameInterp) inFpsOverride = null;", StringComparison.Ordinal);
        Assert.True(clear > 0 && clear < video.IndexOf("if (inFpsOverride is > 0)", StringComparison.Ordinal));
    }

    // ===================== UI 接线契约核查 =====================

    [Fact]
    public void UiLayerWiresAllSixFixesCorrectly()
    {
        string micro = ReadUiSource("MemoryVideo/MemoryRifeMicroWindow.cs");
        Assert.Contains("MemoryVideoLimits.CreateMicroWindowDirs(_rootDir, _inDir, _outDir)", micro);
        Assert.Contains("MaxDegreeOfParallelism = MemoryVideoLimits.MicroWindowWriteConcurrency(Environment.ProcessorCount)", micro);
        Assert.Contains("internal static Task EnsureProbedAsync(", micro);
        Assert.Contains("var exitTask = proc.WaitForExitAsync(ct);", micro);
        Assert.DoesNotContain("Task.WhenAny(proc.WaitForExitAsync(ct)", micro);
        // 防回归：RunWindowAsync 的 readBuf 来自 ArrayPool.Rent（可能 > w*h*3），探测回调必须按精确帧长拷贝，避免 MemoryRifeProbe.IsSane 误杀
        Assert.Contains("int frameBytes = checked(w * h * 3);", micro);
        Assert.Contains("captured = new byte[frameBytes];", micro);
        Assert.DoesNotContain("captured = new byte[interpBuf.Length];", micro);

        string mem = ReadUiSource("MemoryVideo/VideoService.Memory.cs");
        Assert.Contains("SafeRender.GetVramSnapshotForGpu(j.Gpu, gpuName, refreshFree: false)", mem);
        Assert.Contains("SafeRender.GetVramSnapshotForGpu(j.Gpu, ncnnGpuNameForTeardown, refreshFree: true)", mem);
        Assert.Contains("outputScale: microOutputScale", mem);
        Assert.Contains("MemoryVideoLimits.EstimateMicroWindowBytes(", mem);
        Assert.Contains("MemoryVideoLimits.ClampMicroWindowByDiskFree(", mem);
        Assert.Contains("TryGetAvailableDiskBytes(EngineService.TempRoot)", mem);
        Assert.Contains("await MemoryRifeMicroWindow.EnsureProbedAsync(rifeExe!, j.InterpModel, rifeModelDir, j.Gpu, j.W, j.H, ct);", mem);
        Assert.Contains("await plan.ConsumeDecodedFramesAsync(", mem);

        // 确认 decodeTask 的 discard 分配及 inferTask 的 microWindow/middleBuf 均在各自的 try 块之内
        int decodeTry = mem.IndexOf("var decodeTask = Task.Run", StringComparison.Ordinal);
        int discardAlloc = mem.IndexOf("byte[] discard = new byte[srcBytes];", decodeTry, StringComparison.Ordinal);
        int decodeTryBrace = mem.IndexOf("try", decodeTry, StringComparison.Ordinal);
        Assert.True(decodeTryBrace > decodeTry && discardAlloc > decodeTryBrace, "decodeTask 的 discard 分配必须位于 try 内");

        int inferStart = mem.IndexOf("var inferTask = Task.Run", StringComparison.Ordinal);
        int inferTry = mem.IndexOf("try", inferStart, StringComparison.Ordinal);
        int microCtor = mem.IndexOf("new MemoryRifeMicroWindow(rifeMicroExe, rifeModelDir, j.Gpu)", inferStart, StringComparison.Ordinal);
        int midAlloc = mem.IndexOf("byte[] middleBuf = new byte[srcBytes];", inferStart, StringComparison.Ordinal);
        Assert.True(inferTry > inferStart && microCtor > inferTry && midAlloc > inferTry, "inferTask 的 microWindow 与 middleBuf 必须在 try 内");

        string safe = ReadUiSource("SafeRender.cs");
        Assert.Contains("public static GpuVramSnapshot GetVramSnapshotForGpu(", safe);
        Assert.Contains("GpuMemCounters.CanUseSingleGpuFallback(vkCount, dxgiHw?.Count, smiRows?.Count)", safe);
        Assert.Contains("FirstOrDefault(a => a.Index == dmlDevice)", safe);
        Assert.Contains("if (pdh is >= 0)", safe);
        Assert.Contains("mb >= 0", safe);
        Assert.Contains("_lastSmiSnapshot", safe);

        string pdh = ReadUiSource("GpuMemoryPdh.cs");
        Assert.Contains("CreateDXGIFactory1", pdh);
        Assert.Contains("EnumAdapters1", pdh);
        Assert.Contains("GetDesc1", pdh);
        Assert.Contains("HasMatchingLuid", pdh);
        int createFactoryIdx = pdh.IndexOf("CreateDXGIFactory1(ref riid, out factoryPtr)", StringComparison.Ordinal);
        int tryIdx = pdh.IndexOf("try", createFactoryIdx, StringComparison.Ordinal);
        int getDelIdx = pdh.IndexOf("GetDelegateForFunctionPointer<DxgiEnumAdapters1Fn>", createFactoryIdx, StringComparison.Ordinal);
        Assert.True(tryIdx > createFactoryIdx && getDelIdx > tryIdx, "GetDelegateForFunctionPointer 必须位于 try 内以确保异常时释放 factoryPtr");
    }
}
