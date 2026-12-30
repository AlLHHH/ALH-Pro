using System;
using System.IO;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class MemoryUpscaleSafetyTests
{
    [Theory]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", true, false)]
    [InlineData("NVIDIA GeForce RTX 4070 SUPER", true, false)]
    [InlineData("NVIDIA GeForce RTX 5070", true, false)]
    [InlineData("NVIDIA RTX 4000 Ada Generation", true, false)]
    [InlineData("NVIDIA RTX 5000 Ada Generation", true, false)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", false, true)]
    [InlineData("NVIDIA GeForce RTX 2060", false, true)]
    [InlineData("NVIDIA GeForce RTX 2080 Ti", false, true)]
    [InlineData("NVIDIA GeForce GTX 1660 Ti", false, true)]
    [InlineData("NVIDIA GeForce GTX 1060 6GB", false, true)]
    [InlineData("Quadro RTX 4000", false, true)]
    [InlineData("NVIDIA GeForce RTX 3060", false, false)]
    [InlineData("NVIDIA GeForce RTX 3080", false, false)]
    [InlineData("AMD Radeon RX 6700 XT", false, false)]
    [InlineData("Intel(R) UHD Graphics 630", false, false)]
    [InlineData("Microsoft Direct3D12 (NVIDIA GeForce RTX 4060 Laptop GPU)", false, false)]
    [InlineData("Microsoft Direct3D12 (NVIDIA GeForce RTX 2060 SUPER)", false, false)]
    public void GpuNameClassifiesLargeL2AndLegacyNvidiaAccurately(string name, bool expectedLargeL2, bool expectedLegacy)
    {
        Assert.Equal(expectedLargeL2, GpuName.IsLargeL2Nvidia(name));
        Assert.Equal(expectedLegacy, GpuName.IsLegacyNvidia(name));
    }

    [Theory]
    [InlineData("32.0.15.7283", 572.83)]
    [InlineData("32.0.15.6070", 560.70)]
    [InlineData("32.0.15.0520", 505.20)]
    [InlineData("31.0.15.1694", 516.94)]
    [InlineData("30.0.14.6089", 460.89)]
    [InlineData("27.21.14.5671", 456.71)]
    [InlineData("26.21.14.3200", 432.00)]
    [InlineData("23.21.13.8813", 388.13)]
    [InlineData("33.0.16.0120", 601.20)]
    public void ParseNvidiaDriverBranchHandlesAllWddmGenerationsIncludingPre460(string regVer, double expected)
    {
        double? parsed = GpuName.ParseNvidiaDriverBranch(regVer);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed!.Value, precision: 2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("1.2.3.4")]
    [InlineData("31.0.9.5671")]
    public void ParseNvidiaDriverBranchReturnsNullForMalformedVersion(string? regVer)
    {
        Assert.Null(GpuName.ParseNvidiaDriverBranch(regVer));
    }

    [Theory]
    // RTX 2060 SUPER (Turing 4MB L2)：轻模型走 1T 单流大块（384/320）；中/重模型实测 256×1T 又快又省显存
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", "realesr-animevideov3", 2, 6.0, 5.5, 384, 10, 1)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", "realesrgan-x4plus-anime", 4, 6.0, 5.5, 256, 12, 1)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", "realesrgan-x4plus", 4, 6.0, 5.5, 256, 12, 1)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", "realesr-animevideov3", 2, 6.0, 3.5, 320, 10, 1)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", "realesrgan-x4plus", 4, 6.0, 2.0, 256, 12, 1)]
    [InlineData("NVIDIA GeForce GTX 1660 Ti", "realesr-animevideov3", 2, 4.5, 4.5, 384, 10, 1)]
    // RTX 40/50 系 (大 L2)：轻模型 4T；中量级(x4plus-anime/general/Real-CUGAN) 5GB+ 恢复 2T；仅 32MB 超重 x4plus 7.5GB+ 开 2T
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "realesr-animevideov3", 2, 6.0, 6.0, 256, 10, 4)]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "realesr-animevideov3", 2, 6.0, 4.0, 256, 10, 2)]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "realesrgan-x4plus-anime", 4, 6.0, 6.0, 256, 12, 2)]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "realesr-general-x4v3", 4, 6.0, 5.5, 256, 12, 2)]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "realesrgan-x4plus", 4, 6.0, 6.0, 256, 12, 1)]
    [InlineData("NVIDIA GeForce RTX 4070", "realesrgan-x4plus", 4, 9.0, 8.0, 256, 12, 2)]
    [InlineData("NVIDIA GeForce RTX 4090", "realesrgan-x4plus", 4, 18.0, 16.0, 256, 12, 2)]
    [InlineData("NVIDIA GeForce RTX 5070", "realesr-animevideov3", 2, 9.0, null, 256, 10, 4)]
    // RTX 30 系 (Ampere)：大显存(7.5GB+ 如 3060 12G/3080/3090)轻模型 4T、超重 2T；8GB 3070 轻模型 2T、中量级 2T、超重 1T
    [InlineData("NVIDIA GeForce RTX 3090", "realesr-animevideov3", 2, 18.0, 16.0, 256, 10, 4)]
    [InlineData("NVIDIA GeForce RTX 3090", "realesrgan-x4plus", 4, 18.0, 16.0, 256, 12, 2)]
    [InlineData("NVIDIA GeForce RTX 3060", "realesr-animevideov3", 2, 9.0, 8.0, 256, 10, 4)]
    [InlineData("NVIDIA GeForce RTX 3070", "realesr-animevideov3", 2, 6.0, 6.0, 320, 10, 2)]
    [InlineData("NVIDIA GeForce RTX 3070", "realesrgan-x4plus-anime", 4, 6.0, 6.0, 256, 12, 2)]
    [InlineData("NVIDIA GeForce RTX 3070", "realesrgan-x4plus", 4, 6.0, 6.0, 256, 12, 1)]
    // AMD 独显：12GB+ 大卡中/重可开 2T，8GB 级超重保 1T
    [InlineData("AMD Radeon RX 6700 XT", "realesr-animevideov3", 2, 9.0, null, 320, 10, 2)]
    [InlineData("AMD Radeon RX 6700 XT", "realesrgan-x4plus-anime", 4, 9.0, null, 256, 12, 2)]
    [InlineData("AMD Radeon RX 6700 XT", "realesrgan-x4plus", 4, 9.0, null, 256, 12, 2)]
    [InlineData("AMD Radeon RX 6600", "realesrgan-x4plus", 4, 6.0, null, 256, 12, 1)]
    // 核显（即便 BIOS 划出 8GB 共享显存）：统一保守 1T 防带宽争抢和 TDR
    [InlineData("AMD Radeon(TM) 780M Graphics", "realesr-animevideov3", 2, 6.0, null, 256, 10, 1)]
    [InlineData("Intel(R) UHD Graphics 630", "realesrgan-x4plus-anime", 4, 6.0, null, 256, 12, 1)]
    public void ResolveTilePlanAdaptsByGpuArchitectureAndFreeVram(
        string gpuName, string model, int nativeScale, double effVram, double? freeVram,
        int expectedTile, int expectedOverlap, int expectedParallel)
    {
        var plan = MemoryVideoLimits.ResolveTilePlan(
            1920, 1080, "realesrgan", model, nativeScale, baseVideoTile: 512, effVram, gpuName, freeVram);
        Assert.Equal((expectedTile, expectedOverlap, expectedParallel), plan);
    }

    [Fact]
    public void ResolveNcnnDeviceIndexRemapsMismatchedDualGpuAndSkipsD3D12()
    {
        // 双卡机：外部枚举 0 号是 2060S，但 ncnn.dll 内 0 号是核显、1 号才是 2060S
        var dual = new[]
        {
            new GpuDeviceEntry(0, "Intel(R) UHD Graphics 630"),
            new GpuDeviceEntry(1, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        var res = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 2060 SUPER", dual);
        Assert.False(res.Rejected);
        Assert.True(res.Remapped);
        Assert.Equal(1, res.DeviceIndex);
        Assert.Contains("2060 SUPER", res.DeviceName, StringComparison.OrdinalIgnoreCase);

        // 含 D3D12 转译层：绝不选中转译层
        var withD3d12 = new[]
        {
            new GpuDeviceEntry(0, "Microsoft Direct3D12 (NVIDIA GeForce RTX 2060 SUPER)"),
            new GpuDeviceEntry(1, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        var res2 = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 2060 SUPER", withD3d12);
        Assert.False(res2.Rejected);
        Assert.True(res2.Remapped);
        Assert.Equal(1, res2.DeviceIndex);
    }

    [Fact]
    public void ResolveNcnnDeviceIndexRejectsMissingDiscreteGpuInsteadOfFallingBackToIgpu()
    {
        var igpuOnly = new[]
        {
            new GpuDeviceEntry(0, "Intel(R) UHD Graphics 630"),
        };
        var res = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 2060 SUPER", igpuOnly);
        Assert.True(res.Rejected);
        Assert.Equal(-1, res.DeviceIndex);

        var d3d12Only = new[]
        {
            new GpuDeviceEntry(0, "Microsoft Direct3D12 (NVIDIA GeForce RTX 2060 SUPER)"),
        };
        var resD3d = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "NVIDIA GeForce RTX 2060 SUPER", d3d12Only);
        Assert.True(resD3d.Rejected);
    }

    [Fact]
    public void ResolveNcnnDeviceIndexPrefersDiscreteWhenExpectedNameEmptyAndFallsBackWhenListEmpty()
    {
        var dual = new[]
        {
            new GpuDeviceEntry(0, "Intel(R) UHD Graphics 630"),
            new GpuDeviceEntry(1, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        var res = MemoryVideoLimits.ResolveNcnnDeviceIndex(0, "", dual);
        Assert.False(res.Rejected);
        Assert.True(res.Remapped);
        Assert.Equal(1, res.DeviceIndex);

        var empty = MemoryVideoLimits.ResolveNcnnDeviceIndex(2, "NVIDIA GeForce RTX 2060 SUPER", Array.Empty<GpuDeviceEntry>());
        Assert.False(empty.Rejected);
        Assert.False(empty.Remapped);
        Assert.Equal(2, empty.DeviceIndex);
    }

    [Fact]
    public void MemoryUpscaleProbeAcceptsValidScaledGradientAndRejectsDefects()
    {
        foreach (int scale in new[] { 1, 2, 4 })
        {
            int w = MemoryUpscaleProbe.ProbeWidth * scale;
            int h = MemoryUpscaleProbe.ProbeHeight * scale;
            byte[] ok = new byte[w * h * 3];
            MemoryUpscaleProbe.Paint(ok, w, h);
            Assert.True(MemoryUpscaleProbe.IsSane(ok, w, h, out string reason), reason);
        }

        int tw = MemoryUpscaleProbe.ProbeWidth * 2;
        int th = MemoryUpscaleProbe.ProbeHeight * 2;
        byte[] buf = new byte[tw * th * 3];

        // 全黑
        Assert.False(MemoryUpscaleProbe.IsSane(buf, tw, th, out _));

        // 底部半幅黑带
        MemoryUpscaleProbe.Paint(buf, tw, th);
        Array.Clear(buf, buf.Length / 2, buf.Length / 2);
        Assert.False(MemoryUpscaleProbe.IsSane(buf, tw, th, out _));

        // 纯平灰帧
        Array.Fill(buf, (byte)128);
        Assert.False(MemoryUpscaleProbe.IsSane(buf, tw, th, out _));

        // 严重偏色（整幅 R 通道被清零）
        MemoryUpscaleProbe.Paint(buf, tw, th);
        for (int i = 0; i < buf.Length; i += 3) buf[i] = 0;
        Assert.False(MemoryUpscaleProbe.IsSane(buf, tw, th, out _));

        // 长度异常
        Assert.False(MemoryUpscaleProbe.IsSane(new byte[16], tw, th, out _));
    }

    [Theory]
    // 探针帧 160x96 整帧失败 → 128 → 再失败立即停止(0)，绝不死循环
    [InlineData(0, 160, 96, 128)]
    [InlineData(128, 160, 96, 0)]
    // 极小图 <= 128 整帧失败 → 立即停止(0)
    [InlineData(0, 128, 96, 0)]
    [InlineData(0, 64, 64, 0)]
    // 小视频 480x270 整帧失败 → 240 → 128 → 0
    [InlineData(0, 480, 270, 240)]
    [InlineData(240, 480, 270, 128)]
    // 720p 整帧失败 → 512 → 256 → 128 → 0
    [InlineData(0, 1280, 720, 512)]
    [InlineData(512, 1280, 720, 256)]
    [InlineData(256, 1280, 720, 128)]
    // RTX 2060S 分块 384 失败 → 192 → 128 → 0
    [InlineData(384, 1920, 1080, 192)]
    [InlineData(192, 1920, 1080, 128)]
    public void NextFallbackTileShrinksStrictlyAndTerminates(int currentTile, int w, int h, int expectedNext)
    {
        Assert.Equal(expectedNext, MemoryVideoLimits.NextFallbackTile(currentTile, w, h));
    }

    [Fact]
    public void NextFallbackTileAlwaysConvergesWithinSixStepsForAnyResolution()
    {
        int[] dims = { 32, 96, 128, 160, 256, 360, 480, 512, 720, 1080, 1920, 3840 };
        int[] startTiles = { 0, 128, 192, 256, 320, 384, 512, 768, 1024 };
        foreach (int w in dims)
        foreach (int h in dims)
        foreach (int start in startTiles)
        {
            int cur = start;
            int steps = 0;
            while (steps < 10)
            {
                int next = MemoryVideoLimits.NextFallbackTile(cur, w, h);
                if (next == 0) break;
                Assert.True(next >= 128);
                Assert.True(cur <= 0 ? next < Math.Max(w, h) : next < cur);
                cur = next;
                steps++;
            }
            Assert.True(steps <= 6, $"({w}x{h}, start={start}) 未在 6 步内收敛");
        }
    }

    [Fact]
    public void MemoryVideoAndSafeRenderContractsAreWiredEndToEnd()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        string Read(string rel) => File.ReadAllText(Path.Combine(dir!.FullName, "ImgUpscalerUI", rel));

        string ncnn = Read("MemoryVideo/MemoryVideoModels.Ncnn.cs");
        Assert.Contains("?get_gpu_info@ncnn@@YAAEBVGpuInfo@1@H@Z", ncnn);
        Assert.Contains("?device_name@GpuInfo@ncnn@@QEBAPEBDXZ", ncnn);
        Assert.Contains("EnumerateVulkanDevices()", ncnn);

        string net = Read("MemoryVideo/MemoryVideoModels.NcnnNet.cs");
        Assert.Contains("EnumerateVulkanDevices()", net);
        Assert.Contains("ResolveNcnnDeviceIndex(", net);

        string mem = Read("MemoryVideo/VideoService.Memory.cs");
        Assert.Contains("MemoryUpscaleProbe.IsSane(", mem);
        Assert.Contains("if (j.Upscale) SafeRender.RefreshFreeVram();", mem);
        Assert.Contains("ResolveExpectedVulkanGpuName(j.Gpu)", mem);
        Assert.Contains("ExpectedGpuName = gpuName", mem);
        Assert.Contains("SafeRender.GetVideoTileSize(j.Gpu, gpuVram)", mem);
        int verifyIdx = mem.IndexOf("VerifyMemoryUpscaler(sr, j, ct);", StringComparison.Ordinal);
        int analyzeIdx = mem.IndexOf("MemoryAnalysis a = await AnalyzeMemoryAsync(j, ct);", StringComparison.Ordinal);
        Assert.True(verifyIdx > 0 && analyzeIdx > verifyIdx, "内存超分自检必须早于整片时间轴扫描");

        string video = Read("VideoService.cs");
        Assert.Contains("EngineService.TryGetNcnnVerdict(engine, gpuId, model) != false", video);
        Assert.Contains("SafeRender.GetVideoTileSize(upGpu, upVram)", video);

        string models = Read("MemoryVideo/MemoryVideoModels.Models.cs");
        Assert.Contains("NativeScale >= 4 ? 320_000 : 1_200_000", models);
        Assert.Contains("MemoryVideoLimits.NextFallbackTile(tile, width, height", models);
        Assert.DoesNotContain("int nextTile = tile <= 0 ? 512 : tile / 2;", models);

        Assert.Contains("new MemoryVideoPipe(j.Ffmpeg,", mem);
        Assert.Contains(", pToken);", mem);
        Assert.Contains(", pToken, encoder: true);", mem);
        Assert.Contains("MemoryVideoLimits.ShouldRecycleVulkanPool(", mem);
        Assert.Contains("MemoryNcnnRuntime.TryDestroyVulkanGpuInstance(ncnnOptionsForTeardown);", mem);

        string safe = Read("SafeRender.cs");
        Assert.Contains("ResolveTargetGpuName(gpuId)", safe);
        Assert.Contains("public static int GetVideoTileSize(int gpuId = -1)", safe);
        Assert.Contains("public static int GetOnnxTileSize(int gpuId = -1)", safe);
        int resolveStart = safe.IndexOf("private static string ResolveTargetGpuName(int gpuId)", StringComparison.Ordinal);
        int resolveEnd = safe.IndexOf("public static int GetOnnxTileSize", resolveStart, StringComparison.Ordinal);
        Assert.True(resolveStart > 0 && resolveEnd > resolveStart);
        Assert.DoesNotContain("GetEngineDeviceName", safe[resolveStart..resolveEnd]);

        string eng = Read("EngineService.cs");
        int plainStart = eng.IndexOf("private static bool TargetGpuIsPlainNvidia", StringComparison.Ordinal);
        int plainEnd = eng.IndexOf("catch { return false; }", plainStart, StringComparison.Ordinal);
        Assert.True(plainStart > 0 && plainEnd > plainStart);
        Assert.Contains("if (d.Id == gpuId)", eng[plainStart..plainEnd]);
        Assert.DoesNotContain("i++ == gpuId", eng[plainStart..plainEnd]);

        string onnx = Read("EsrganOnnxService.cs");
        Assert.Contains("SafeRender.GetOnnxTileSize(gpuId >= 0 ? gpuId : -1)", onnx);

        string vk = Read("VulkanCheck.cs");
        Assert.Contains("AlhPro.Core.GpuName.ParseNvidiaDriverBranch(ver)", vk);

        string vv = Read("Views/VideoView.xaml.cs");
        Assert.Contains("await Task.Run(() => ALHPro.VulkanCheck.EnsureEnumerated(3000)).WaitAsync(cts.Token);", vv);
        Assert.DoesNotContain("TryGetNcnnVerdict(\"realesrgan\", AppSettings.GpuIndex)", vv);

        string uv = Read("Views/UpscaleView.xaml.cs");
        Assert.Contains("await Task.Run(() => VulkanCheck.EnsureEnumerated(3000)).WaitAsync(ct);", uv);
    }
}
