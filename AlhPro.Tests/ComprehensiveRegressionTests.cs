using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 全面自动化与回归测试套件：覆盖 GPU 架构/显存瓦片不变量、双卡/D3D12/非连续 ID 设备映射、
/// 内存超分画面探针对抗样本、并发异常优先级、旋转视频几何探测、渲染与码率策略以及全链路源码契约。
/// </summary>
public class ComprehensiveRegressionTests
{
    private static readonly string[] AllRepresentativeGpus =
    {
        "NVIDIA GeForce RTX 5090",
        "NVIDIA GeForce RTX 5070 Ti",
        "NVIDIA GeForce RTX 5060 Laptop GPU",
        "NVIDIA RTX PRO 6000 Blackwell",
        "NVIDIA GeForce RTX 4090",
        "NVIDIA GeForce RTX 4070 SUPER",
        "NVIDIA GeForce RTX 4060 Laptop GPU",
        "NVIDIA RTX 4000 Ada Generation",
        "NVIDIA RTX 5000 Ada Generation",
        "NVIDIA GeForce RTX 3090",
        "NVIDIA GeForce RTX 3060",
        "NVIDIA GeForce RTX 2080 Ti",
        "NVIDIA GeForce RTX 2060 SUPER",
        "NVIDIA GeForce RTX 2060",
        "NVIDIA GeForce GTX 1660 Ti",
        "NVIDIA GeForce GTX 1060 6GB",
        "NVIDIA GeForce GTX 1050 Ti",
        "Quadro RTX 4000",
        "Quadro RTX 5000",
        "AMD Radeon RX 7900 XTX",
        "AMD Radeon RX 6700 XT",
        "AMD Radeon(TM) 780M Graphics",
        "AMD Radeon(TM) RX Vega 64",
        "AMD Radeon(TM) Vega 8 Graphics",
        "Intel(R) Arc(TM) A770 Graphics",
        "Intel(R) UHD Graphics 630",
        "Microsoft Direct3D12 (NVIDIA GeForce RTX 4060 Laptop GPU)",
        "Microsoft Direct3D12 (NVIDIA GeForce RTX 2060 SUPER)",
        "",
    };

    [Fact]
    public void ResolveTilePlanInvariantsHoldAcrossAllGpusModelsAndVramLevels()
    {
        var models = new (string engine, string model, int nativeScale, bool isLight)[]
        {
            ("realesrgan", "realesr-animevideov3", 2, true),
            ("realesrgan", "realesr-animevideov3", 3, true),
            ("realesrgan", "realesr-animevideov3", 4, false),
            ("realesrgan", "realesrgan-x4plus", 4, false),
            ("realesrgan", "realesrgan-x4plus-anime", 4, false),
            ("realesrgan", "realesr-general-x4v3", 4, false),
            ("realcugan", "models-se:-1", 2, false),
            ("realcugan", "models-se:0", 4, false),
        };
        double[] effVrams = { 2.0, 4.0, 6.0, 9.0, 12.0, 18.0 };
        double?[] freeVrams = { null, 1.5, 3.0, 5.5, 8.0, 12.0 };

        foreach (string gpu in AllRepresentativeGpus)
        foreach (var (engine, model, nativeScale, isLight) in models)
        foreach (double eff in effVrams)
        foreach (double? free in freeVrams)
        {
            var plan = MemoryVideoLimits.ResolveTilePlan(
                1920, 1080, engine, model, nativeScale, baseVideoTile: 512, eff, gpu, free);

            Assert.InRange(plan.TileSize, 192, 512);
            Assert.InRange(plan.TileOverlap, 8, 24);
            Assert.InRange(plan.ParallelTiles, 1, 4);

            // 旧架构 NVIDIA（20/16/10/Quadro Turing）或明确识别的核显绝不开多线程并发，避免队列/带宽争抢和 TDR
            if (GpuName.IsLegacyNvidia(gpu) || (!string.IsNullOrWhiteSpace(gpu) && GpuName.IsIntegrated(gpu)))
                Assert.Equal(1, plan.ParallelTiles);

            // 超重 32MB realesrgan-x4plus 在 <7.5GB 预算（覆盖所有 6GB/8GB 显卡）下必须 1T 且 tile <= 256，防止显存换页暴跌
            double budget = free.HasValue ? Math.Min(eff, free.Value) : eff;
            bool isUltraHeavy = string.Equals(model, "realesrgan-x4plus", StringComparison.OrdinalIgnoreCase);
            if (isUltraHeavy && budget < 7.5)
            {
                Assert.Equal(1, plan.ParallelTiles);
                Assert.True(plan.TileSize <= 256, $"{gpu} {model} budget={budget} tile={plan.TileSize}");
            }
        }
    }

    [Theory]
    // 失败/取消必须回收（防止后续切常规路线/ONNX 被滞留显存顶爆）
    [InlineData("realesrgan", "realesr-animevideov3", 2, false, 6.0, true)]
    // 超重 x4plus 或 4x 非轻模型必须回收（实测滞留 2.5~3.8GB）
    [InlineData("realesrgan", "realesrgan-x4plus", 4, true, 6.0, true)]
    [InlineData("realcugan", "models-se:0", 4, true, 6.0, true)]
    // 轻模型正常结束但剩余显存已偏低 (<3.5GB) → 回收
    [InlineData("realesrgan", "realesr-animevideov3", 2, true, 2.8, true)]
    // 轻模型正常结束且空闲显存充裕 (>=3.5GB) → 保留热复用，不反复建毁
    [InlineData("realesrgan", "realesr-animevideov3", 2, true, 5.0, false)]
    [InlineData("realesrgan", "realesr-animevideov3", 2, true, null, false)]
    [InlineData("realcugan", "models-se:0", 2, true, 5.5, false)]
    public void ShouldRecycleVulkanPoolBalancesVramSafetyAndHotReuse(
        string engine, string model, int nativeScale, bool succeeded, double? freeAfter, bool expectedRecycle)
    {
        Assert.Equal(expectedRecycle, MemoryVideoLimits.ShouldRecycleVulkanPool(engine, model, nativeScale, succeeded, freeAfter));
    }

    [Fact]
    public void ResolveTilePlanFootprintIsMonotoneNonIncreasingAsFreeVramDrops()
    {
        double[] descendingFree = { 16.0, 10.0, 8.0, 6.0, 4.5, 3.5, 3.0, 2.0, 1.0 };
        var models = new[]
        {
            ("realesrgan", "realesr-animevideov3", 2),
            ("realesrgan", "realesrgan-x4plus", 4),
            ("realcugan", "models-se:0", 4),
        };
        foreach (string gpu in AllRepresentativeGpus)
        foreach (var (eng, mod, ns) in models)
        {
            long prevFootprint = long.MaxValue;
            foreach (double free in descendingFree)
            {
                var plan = MemoryVideoLimits.ResolveTilePlan(1920, 1080, eng, mod, ns, 512, 18.0, gpu, free);
                long footprint = (long)plan.TileSize * plan.TileSize * plan.ParallelTiles;
                Assert.True(footprint <= prevFootprint,
                    $"空闲显存下降但显存足迹增大：{gpu} {mod} free={free} cur={footprint} prev={prevFootprint}");
                prevFootprint = footprint;
            }
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-3.5)]
    public void ResolveTilePlanIgnoresInvalidMeasuredFreeVram(double badFree)
    {
        var baseline = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", "realesr-animevideov3", 2, 512, 6.0,
            "NVIDIA GeForce RTX 4060 Laptop GPU", null);
        var withBad = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", "realesr-animevideov3", 2, 512, 6.0,
            "NVIDIA GeForce RTX 4060 Laptop GPU", badFree);
        Assert.Equal(baseline, withBad);
    }

    [Fact]
    public void ResolveTilePlanTreatsMeasuredZeroFreeVramAsConservative()
    {
        var withZero = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", "realesr-animevideov3", 2, 512, 6.0,
            "NVIDIA GeForce RTX 4060 Laptop GPU", 0.0);
        Assert.Equal((256, 10, 1), withZero);
    }

    [Fact]
    public void ResolveNcnnDeviceIndexHandlesMultiGpuNonContiguousAndStrictModelSuffixes()
    {
        // 1) 同型号双卡：尊重请求编号，仅在越界时回退首卡
        var twin = new[]
        {
            new GpuDeviceEntry(0, "NVIDIA GeForce RTX 2060 SUPER"),
            new GpuDeviceEntry(1, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        var keep1 = MemoryVideoLimits.ResolveNcnnDeviceIndex(1, "NVIDIA GeForce RTX 2060 SUPER", twin);
        Assert.False(keep1.Rejected);
        Assert.False(keep1.Remapped);
        Assert.Equal(1, keep1.DeviceIndex);

        var oob = MemoryVideoLimits.ResolveNcnnDeviceIndex(3, "NVIDIA GeForce RTX 2060 SUPER", twin);
        Assert.False(oob.Rejected);
        Assert.True(oob.Remapped);
        Assert.Equal(0, oob.DeviceIndex);

        // 2) 非连续 ID + D3D12 夹心：#0 核显, #1 D3D12(2060S), #2 原生 2060S
        var sandwich = new[]
        {
            new GpuDeviceEntry(0, "Intel(R) UHD Graphics 630"),
            new GpuDeviceEntry(1, "Microsoft Direct3D12 (NVIDIA GeForce RTX 2060 SUPER)"),
            new GpuDeviceEntry(2, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        var hit2 = MemoryVideoLimits.ResolveNcnnDeviceIndex(1, "RTX 2060 SUPER", sandwich);
        Assert.False(hit2.Rejected);
        Assert.True(hit2.Remapped);
        Assert.Equal(2, hit2.DeviceIndex);

        // 3) 型号后缀严格隔离：期望 RTX 2060 不能误配到 RTX 2060 SUPER，期望 4060 不能误配到 4060 Ti
        var onlySuper = new[] { new GpuDeviceEntry(0, "NVIDIA GeForce RTX 2060 SUPER") };
        Assert.True(MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 2060", onlySuper).Rejected);

        var onlyTi = new[] { new GpuDeviceEntry(0, "NVIDIA GeForce RTX 4060 Ti") };
        Assert.True(MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 4060", onlyTi).Rejected);

        // 4) 混插双独显（NVIDIA + AMD）：各自精准定位，缺失第三张卡则拒绝
        var mixed = new[]
        {
            new GpuDeviceEntry(0, "AMD Radeon RX 6700 XT"),
            new GpuDeviceEntry(1, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        Assert.Equal(0, MemoryVideoLimits.ResolveNcnnDeviceIndex(1, "AMD Radeon RX 6700 XT", mixed).DeviceIndex);
        Assert.Equal(1, MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 2060 SUPER", mixed).DeviceIndex);
        Assert.True(MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 4090", mixed).Rejected);

        // 5) 纯核显主机显式使用核显：允许通过，不误拒纯核显用户
        var igpuHost = new[] { new GpuDeviceEntry(0, "Intel(R) UHD Graphics 630") };
        var igpuOk = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "Intel(R) UHD Graphics 630", igpuHost);
        Assert.False(igpuOk.Rejected);
        Assert.Equal(0, igpuOk.DeviceIndex);

        // 6) 请求号正好落在 D3D12 转译层且无期望名：跳过转译层，切到最佳原生独显
        var d3dFirst = new[]
        {
            new GpuDeviceEntry(0, "Microsoft Direct3D12 (NVIDIA GeForce RTX 2060 SUPER)"),
            new GpuDeviceEntry(1, "Intel(R) UHD Graphics 630"),
            new GpuDeviceEntry(2, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        var skipD3d = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, null, d3dFirst);
        Assert.False(skipD3d.Rejected);
        Assert.True(skipD3d.Remapped);
        Assert.Equal(2, skipD3d.DeviceIndex);
    }

    [Fact]
    public void MemoryUpscaleProbeToleratesMildModelStyleShiftAndRejectsAllRealFailureModes()
    {
        const int w = MemoryUpscaleProbe.ProbeWidth * 3;  // 480 (测试 3x 非 2 的幂)
        const int h = MemoryUpscaleProbe.ProbeHeight * 3; // 288
        byte[] clean = new byte[w * h * 3];
        MemoryUpscaleProbe.Paint(clean, w, h);

        // 模拟 AI 模型锐化/轻微风格偏移（±8 灰度抖动）必须通过，绝不误杀健康模型
        byte[] styled = (byte[])clean.Clone();
        for (int i = 0; i < styled.Length; i++)
        {
            int delta = (i % 5 - 2) * 4;
            styled[i] = (byte)Math.Clamp(styled[i] + delta, 0, 255);
        }
        Assert.True(MemoryUpscaleProbe.IsSane(styled, w, h, out string okReason), okReason);

        // 1) 全黑 / 全白 / 纯色平场
        Assert.False(MemoryUpscaleProbe.IsSane(new byte[w * h * 3], w, h, out _));
        byte[] white = new byte[w * h * 3];
        Array.Fill(white, (byte)255);
        Assert.False(MemoryUpscaleProbe.IsSane(white, w, h, out _));
        byte[] flatGreen = new byte[w * h * 3];
        for (int i = 0; i < flatGreen.Length; i += 3) flatGreen[i + 1] = 180;
        Assert.False(MemoryUpscaleProbe.IsSane(flatGreen, w, h, out _));

        // 2) 上半黑带 / 下半黑带 / 左半黑带 / 右半黑带
        foreach (int mode in new[] { 0, 1, 2, 3 })
        {
            byte[] band = (byte[])clean.Clone();
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool zero = mode switch
                {
                    0 => y < h / 2,
                    1 => y >= h / 2,
                    2 => x < w / 2,
                    _ => x >= w / 2,
                };
                if (!zero) continue;
                int p = (y * w + x) * 3;
                band[p] = band[p + 1] = band[p + 2] = 0;
            }
            Assert.False(MemoryUpscaleProbe.IsSane(band, w, h, out _), $"黑带模式 {mode} 未拦截");
        }

        // 3) 单通道丢失（R/G/B 任一通道全零导致严重偏色）
        for (int ch = 0; ch < 3; ch++)
        {
            byte[] tint = (byte[])clean.Clone();
            for (int i = ch; i < tint.Length; i += 3) tint[i] = 0;
            Assert.False(MemoryUpscaleProbe.IsSane(tint, w, h, out _), $"通道 {ch} 缺失未拦截");
        }

        // 4) 反色坏帧
        byte[] inverted = new byte[clean.Length];
        for (int i = 0; i < clean.Length; i++) inverted[i] = (byte)(255 - clean[i]);
        Assert.False(MemoryUpscaleProbe.IsSane(inverted, w, h, out _));

        // 5) 随机雪花噪点
        byte[] noise = new byte[clean.Length];
        new Random(20261227).NextBytes(noise);
        Assert.False(MemoryUpscaleProbe.IsSane(noise, w, h, out _));

        // 6) 非法尺寸与异常参数
        Assert.False(MemoryUpscaleProbe.IsSane(clean, 4, 4, out _));
        Assert.Throws<ArgumentException>(() => MemoryUpscaleProbe.Paint(new byte[10], 160, 96));
    }

    [Theory]
    [InlineData("width=1920\nheight=1080\nsample_aspect_ratio=1:1\n", 1920, 1080, 1, 1, "1")]
    [InlineData("width=640\nheight=360\nsample_aspect_ratio=1:1\nTAG:rotate=90\n", 360, 640, 1, 1, "1")]
    [InlineData("width=640\nheight=360\nsample_aspect_ratio=1:1\nrotation=-90\n", 360, 640, 1, 1, "1")]
    [InlineData("width=1920\nheight=1080\nsample_aspect_ratio=4:3\nrotation=270\n", 1080, 1920, 3, 4, "3/4:max=65535")]
    [InlineData("width=1920\nheight=1080\nsample_aspect_ratio=1:1\nrotation=180\n", 1920, 1080, 1, 1, "1")]
    [InlineData("corrupted_output\n", 1920, 1080, 1, 1, "1")]
    public void MediaProbeGeometryHandlesRotationSideDataAndSarAccurately(
        string ffprobeOut, int expW, int expH, int expSarW, int expSarH, string expSarArg)
    {
        var g = MediaProbe.Geometry(ffprobeOut);
        Assert.Equal((expW, expH, expSarW, expSarH), (g.Width, g.Height, g.PixelWidth, g.PixelHeight));
        Assert.Equal(expSarArg, g.SampleAspect(customSize: false));
        Assert.Equal("1", g.SampleAspect(customSize: true));
    }

    [Fact]
    public void GpuNameCrossClassificationGuardsSpecialCardsAndIntegratedApus()
    {
        // RX Vega 56/64 是独显；Vega 3~11 与 680M/780M 是核显
        Assert.False(GpuName.IsIntegrated("AMD Radeon RX Vega 56"));
        Assert.False(GpuName.IsIntegrated("AMD Radeon RX Vega 64"));
        Assert.True(GpuName.IsIntegrated("AMD Radeon(TM) Vega 8 Graphics"));
        Assert.True(GpuName.IsIntegrated("AMD Radeon(TM) 780M Graphics"));
        Assert.True(GpuName.IsIntegrated("Intel(R) UHD Graphics 770"));
        Assert.False(GpuName.IsIntegrated("Intel(R) Arc(TM) A770 Graphics"));

        // Blackwell 与 Ada 专业卡互不串台
        Assert.True(GpuName.IsBlackwell("NVIDIA GeForce RTX 5070"));
        Assert.True(GpuName.IsBlackwell("NVIDIA RTX PRO 6000 Blackwell"));
        Assert.False(GpuName.IsBlackwell("NVIDIA RTX 5000 Ada Generation"));
        Assert.False(GpuName.IsBlackwell("Quadro RTX 5000"));
        Assert.True(GpuName.IsLargeL2Nvidia("NVIDIA RTX 5000 Ada Generation"));
        Assert.True(GpuName.IsLegacyNvidia("Quadro RTX 5000"));
        Assert.True(GpuName.IsAmpereNvidia("NVIDIA GeForce RTX 3090"));
        Assert.True(GpuName.IsAmpereNvidia("NVIDIA RTX A4000"));
        Assert.False(GpuName.IsAmpereNvidia("NVIDIA GeForce RTX 4060 Laptop GPU"));
        Assert.False(GpuName.IsAmpereNvidia("NVIDIA GeForce RTX 2060 SUPER"));

        // D3D12 转译层绝不被归入现代或旧架构 NVIDIA
        const string d3d = "Microsoft Direct3D12 (NVIDIA GeForce RTX 5070)";
        Assert.True(GpuName.IsD3D12Translation(d3d));
        Assert.False(GpuName.IsLargeL2Nvidia(d3d));
        Assert.False(GpuName.IsLegacyNvidia(d3d));
    }

    private sealed class DedupTooStrongException(string msg) : Exception(msg);
    private sealed class MemoryVideoOutputException(string msg) : IOException(msg);

    [Fact]
    public void PickPipelineExceptionRespectsStrictPriorityAcrossNestedAggregates()
    {
        var cancel = new OperationCanceledException("cancel");
        var io = new IOException("io");
        var oom = new OutOfMemoryException("oom");
        var unauth = new UnauthorizedAccessException("denied");
        var dedup = new DedupTooStrongException("too strong");
        var diskFull = new MemoryVideoOutputException("disk full");

        var nested = new AggregateException(cancel, new AggregateException(io, oom));
        Assert.Same(oom, MemoryVideoLimits.PickPipelineException(new Exception[] { nested }, outerCanceled: false));
        Assert.Same(diskFull, MemoryVideoLimits.PickPipelineException(new Exception[] { cancel, oom, unauth, dedup, diskFull }, outerCanceled: false));
        Assert.Same(unauth, MemoryVideoLimits.PickPipelineException(new Exception[] { cancel, io, unauth }, outerCanceled: false));
        Assert.Same(dedup, MemoryVideoLimits.PickPipelineException(new Exception[] { cancel, io, dedup }, outerCanceled: false));
        Assert.Same(cancel, MemoryVideoLimits.PickPipelineException(new Exception[] { diskFull, cancel }, outerCanceled: true));
    }

    [Fact]
    public void EstimateBytesAndMicroWindowBoundsHandleExtremeResolutionsSafely()
    {
        // 4K 4x 超分 + 补帧不溢出且大于 1080p
        long b1080 = MemoryVideoLimits.EstimateBytes(1920, 1080, true, 2, 2, 256);
        long b4k = MemoryVideoLimits.EstimateBytes(3840, 2160, true, 4, 4, 256);
        Assert.True(b4k > b1080 && b1080 > 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryVideoLimits.EstimateBytes(1, 1080, false, 2, 2, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryVideoLimits.EstimateBytes(1920, 1080, false, 5, 4, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryVideoLimits.EstimateBytes(1920, 1080, false, 2, 2, 0));

        // 微窗源帧数覆盖 1x..16x 所有倍率
        for (int mult = 1; mult <= 16; mult++)
        {
            int src = MemoryVideoLimits.PlanMicroWindowSourceFrames(mult, maxOutputFrames: 96);
            Assert.True(src >= 2);
            if (mult > 1) Assert.True((src - 1) * mult + 1 <= 96);
        }
    }

    [Fact]
    public void FreeEditionQualityGateAndRenderPolicyStayIntact()
    {
        // 免费版码率防线：旧 0(自动)/4(极高)/5(自定义) 必须安全回落到高(3)，低(1)/中(2)/高(3) 原样保留
        Assert.Equal(3, VideoQualityPolicy.NormalizeStored(0));
        Assert.Equal(1, VideoQualityPolicy.NormalizeStored(1));
        Assert.Equal(2, VideoQualityPolicy.NormalizeStored(2));
        Assert.Equal(3, VideoQualityPolicy.NormalizeStored(3));
        Assert.Equal(3, VideoQualityPolicy.NormalizeStored(4));
        Assert.Equal(3, VideoQualityPolicy.NormalizeStored(5));

        // 8GB 独显 ONNX 分块应达 1024，核显封顶 512，降档阶梯严格递减至 128
        Assert.Equal(1024, RenderPolicy.OnnxTileSize(8.0, 6.0, integrated: false));
        Assert.Equal(512, RenderPolicy.OnnxTileSize(8.0, 6.0, integrated: true));
        var ladder = RenderPolicy.OnnxTileLadder(1024);
        Assert.Equal(new[] { 1024, 512, 256, 128 }, ladder);
        Assert.Equal(1, RenderPolicy.OnnxSessionConcurrency(wantGpu: true, effectiveVramGB: 6.0, freeVramGBMeasured: 5.5));
        Assert.Equal(2, RenderPolicy.OnnxSessionConcurrency(wantGpu: true, effectiveVramGB: 9.0, freeVramGBMeasured: 8.5));
    }

    [Fact]
    public void EndToEndSourceContractsGuardVramTeardownNullSafetyAndNoPipeRegression()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        string Read(string rel) => File.ReadAllText(Path.Combine(dir!.FullName, "ImgUpscalerUI", rel));

        // 1) DestroyVulkanGpuInstance 必须同步清空 _vulkanDevices，防止二次初始化读到旧设备缓存
        string ncnn = Read("MemoryVideo/MemoryVideoModels.Ncnn.cs");
        int destroyStart = ncnn.IndexOf("private void DestroyVulkanGpuInstance()", StringComparison.Ordinal);
        int destroyEnd = ncnn.IndexOf("private static readonly Dictionary<nint, NcnnLibrary>", destroyStart, StringComparison.Ordinal);
        Assert.True(destroyStart > 0 && destroyEnd > destroyStart);
        string destroyBlock = ncnn[destroyStart..destroyEnd];
        Assert.Contains("_gpuCount = int.MinValue;", destroyBlock);
        Assert.Contains("_vulkanDevices = null;", destroyBlock);

        // 2) TryMemoryVideoAsync 必须在 using var sr/rife 释放后的外层 finally 归还 Vulkan 显存池
        string mem = Read("MemoryVideo/VideoService.Memory.cs");
        int finallyIdx = mem.IndexOf("MemoryNcnnRuntime.TryDestroyVulkanGpuInstance(ncnnOptionsForTeardown);", StringComparison.Ordinal);
        int discardIdx = mem.IndexOf("App.ActiveProcesses.DiscardOutput(tmp);", StringComparison.Ordinal);
        Assert.True(finallyIdx > 0 && discardIdx > finallyIdx, "显存池回收必须在任务外层 finally 中执行");
        Assert.Contains("!GpuName.IsD3D12Translation(AppSettings.GpuName)", mem);

        // 3) NcnnUpscalerBase 必须有有限次循环上限与优化后的自动重叠，杜绝死循环与 64px 冗余重叠
        string models = Read("MemoryVideo/MemoryVideoModels.Models.cs");
        Assert.Contains("for (int attempt = 0; attempt < 8; attempt++)", models);
        Assert.Contains("Math.Clamp(tile / 16, 10, 24)", models);

        // 4) VideoService.IsV4Model 必须防 null，防止只超分不补帧外部调用抛 NullReferenceException
        string video = Read("VideoService.cs");
        Assert.Contains("internal static bool IsV4Model(string? model)", video);
        Assert.Contains("!string.IsNullOrEmpty(model)", video);

        // 5) SafeRender.ResolveTargetGpuName 必须过滤 D3D12 转译层脏缓存
        string safe = Read("SafeRender.cs");
        Assert.Contains("!AlhPro.Core.GpuName.IsD3D12Translation(AppSettings.GpuName)", safe);
    }
}
