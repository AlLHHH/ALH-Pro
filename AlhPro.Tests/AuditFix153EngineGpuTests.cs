using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// v1.5.3 audit0 #6/#7/#8/#9(引擎与 ONNX 侧)/#10 回归测试。
/// </summary>
public class AuditFix153EngineGpuTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ReadUi(params string[] parts)
    {
        var all = new string[parts.Length + 2];
        all[0] = RepoRoot();
        all[1] = "ImgUpscalerUI";
        Array.Copy(parts, 0, all, 2, parts.Length);
        return File.ReadAllText(Path.Combine(all));
    }

    // ---------- #6 Real-CUGAN 窄边保护缺口 ----------

    [Theory]
    [InlineData(64, 2200, 768, true)]
    [InlineData(2200, 64, 768, true)]
    [InlineData(95, 2049, 512, true)]
    [InlineData(96, 2200, 768, false)]   // 窄边 >= 96 不强制
    [InlineData(64, 2048, 768, false)]   // 长边 <= 2048 可由 -t 完整覆盖
    [InlineData(64, 1200, 768, false)]
    [InlineData(1920, 1080, 768, false)]
    [InlineData(0, 2200, 768, false)]
    public void NeedsExternalTilingForRealCugan_窄长边超2048强制外部分块(int w, int h, int tileSize, bool expected)
    {
        Assert.Equal(expected, ImageTilePlan.NeedsExternalTilingForRealCugan(w, h, tileSize));
    }

    [Theory]
    [InlineData(64, 512, 512)]
    [InlineData(64, 1200, 1200)]
    [InlineData(1200, 64, 1200)]
    [InlineData(64, 2200, 2048)]
    [InlineData(64, 400, 512)]
    [InlineData(64, 320, 0)]
    [InlineData(96, 1200, 0)]
    [InlineData(512, 512, 0)]
    [InlineData(0, 1200, 0)]
    public void RealCuganMinSafeTile_返回窄边安全下限(int w, int h, int expected)
    {
        Assert.Equal(expected, ImageTilePlan.RealCuganMinSafeTile(w, h));
    }

    [Fact]
    public void RealCugan64x2200_分块后每块均满足SafeRealCuganTileArg且不超2048()
    {
        const int w = 64, h = 2200, tileSize = 768;
        Assert.True(ImageTilePlan.NeedsExternalTilingForRealCugan(w, h, tileSize));

        int ov = ImageTilePlan.ResolveOverlap(tileSize);
        var xs = ImageTilePlan.BuildStarts(w, tileSize, ov);
        var ys = ImageTilePlan.BuildStarts(h, tileSize, ov);
        Assert.Single(xs);
        Assert.True(ys.Count > 1);

        foreach (int y0 in ys)
        {
            int tw = Math.Min(tileSize, w - xs[0]);
            int th = Math.Min(tileSize, h - y0);
            int safeT = ImageTilePlan.SafeRealCuganTileArg(tw, th, 0);
            Assert.True(safeT >= Math.Max(tw, th), $"块 {tw}×{th} 的安全 -t={safeT} 未覆盖长边");
            Assert.InRange(safeT, 1, 2048);
            Assert.Equal(safeT, ImageTilePlan.RealCuganMinSafeTile(tw, th));
        }
    }

    [Fact]
    public void SourceContracts_RealCugan单图与目录与OOM下限保护已接线()
    {
        string eng = ReadUi("EngineService.cs");

        // 单图入口：NeedsExternalTilingForRealCugan 无视 safeWholeTile 强制走 UpscaleTiledAsync
        Assert.Contains("ImageTilePlan.NeedsExternalTilingForRealCugan(probedW, probedH, tileSize)", eng);
        Assert.Contains("if (iw > safeWholeTile || ih > safeWholeTile || forceRealCuganTiling)", eng);

        // RunEngFallbackGpuAsync：具备 minSafeTile 可选参数与减半拦截
        int fbAt = eng.IndexOf("private static async Task RunEngFallbackGpuAsync(", StringComparison.Ordinal);
        Assert.True(fbAt > 0);
        string fbSig = eng.Substring(fbAt, Math.Min(500, eng.Length - fbAt));
        Assert.Contains("int minSafeTile = 0", fbSig);
        Assert.Contains("if (minSafeTile > 0 && tHalved < minSafeTile)", eng);

        // 目录模式：Real-CUGAN 先探测首帧尺寸并传安全 -t 与 minSafeTile，OOM 不降破下限
        int dirAt = eng.IndexOf("public static async Task UpscaleDirAsync(", StringComparison.Ordinal);
        Assert.True(dirAt > 0);
        string dirBody = eng.Substring(dirAt, Math.Min(12000, eng.Length - dirAt));
        Assert.Contains("EnumerateImageFiles(inputDir).FirstOrDefault()", dirBody);
        Assert.Contains("ImageTilePlan.SafeRealCuganTileArg(frameW, frameH, requestedTile: tileSize)", dirBody);
        Assert.Contains("ImageTilePlan.RealCuganMinSafeTile(frameW, frameH)", dirBody);
        Assert.Contains("initialTile: rcInitialTile, minSafeTile: rcMinSafeTile", dirBody);
        Assert.Contains("RenderPolicy.VideoDirectoryTile(engine, exe, tileSize)", dirBody);
        Assert.Contains("RenderPolicy.VideoDirectoryTile(engine, exe, SafeRender.GetVideoTileSize(gpuId))", eng);
        Assert.Equal(384, RenderPolicy.VideoDirectoryTile("realesrgan", "realesrgan-ncnn-vulkan-2026.exe", 384));
        Assert.Equal(0, RenderPolicy.VideoDirectoryTile("realesrgan", "realesrgan-ncnn-vulkan.exe", 384));
        Assert.Equal(256, RenderPolicy.VideoDirectoryTile("waifu2x", "waifu2x-ncnn-vulkan.exe", 256));
        Assert.Contains("if (minSafeTile > 0 && nextT < minSafeTile)", dirBody);
        Assert.Contains("if (t <= minSafeTile)", dirBody);
    }

    // ---------- #7 幽灵显卡子串误配旧卡 + 同名记录错配驱动/显存 ----------

    [Fact]
    public void MatchesAnyDistinct_严格型号后缀隔离_2060不配2060SUPER_4060不配4060Ti()
    {
        var active2060S = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };
        Assert.False(GpuVisibility.MatchesAnyDistinct(active2060S, "NVIDIA GeForce RTX 2060"));
        Assert.True(GpuVisibility.MatchesAnyDistinct(active2060S, "NVIDIA GeForce RTX 2060 SUPER"));
        Assert.True(GpuVisibility.MatchesAnyDistinct(active2060S, "GeForce RTX 2060 SUPER"));

        var active4060Ti = new List<string> { "NVIDIA GeForce RTX 4060 Ti" };
        Assert.False(GpuVisibility.MatchesAnyDistinct(active4060Ti, "NVIDIA GeForce RTX 4060"));
        Assert.True(GpuVisibility.MatchesAnyDistinct(active4060Ti, "NVIDIA GeForce RTX 4060 Ti"));

        // 保留既有 ContainsName 子串行为不破坏旧契约
        Assert.True(GpuVisibility.ContainsName(active2060S, "NVIDIA GeForce RTX 2060"));
    }

    [Fact]
    public void FilterActiveRegistryRows_2060旧驱动与2060SUPER新驱动共存严格隔离()
    {
        var raw = new List<(string Name, string DriverVersion, double? VramGb)>
        {
            ("NVIDIA GeForce RTX 2060", "27.21.14.5671", 6.0),
            ("NVIDIA GeForce RTX 2060 SUPER", "32.0.15.7283", 8.0),
        };
        var active = GpuVisibility.FilterActiveRegistryRows(
            raw,
            presentDeviceNames: new[] { "NVIDIA GeForce RTX 2060 SUPER" },
            engineNames: new[] { "NVIDIA GeForce RTX 2060 SUPER" },
            dxgiNames: new[] { "NVIDIA GeForce RTX 2060 SUPER" });

        Assert.Single(active);
        Assert.Equal("NVIDIA GeForce RTX 2060 SUPER", active[0].Name);
        Assert.Equal("32.0.15.7283", active[0].DriverVersion);
        Assert.Equal(8.0, active[0].VramGb);
        Assert.True(GpuName.ParseNvidiaDriverBranch(active[0].DriverVersion) > 460.0);
    }

    [Fact]
    public void MergeRegistryRows_同名A_A_B合并去重优先保留非空驱动与显存且B不错配()
    {
        var raw = new List<(string Name, string DriverVersion, double? VramGb)>
        {
            ("NVIDIA GeForce RTX 4060", "", null),
            ("NVIDIA GeForce RTX 4060", "32.0.15.6070", 8.0),
            ("AMD Radeon(TM) 610M", "31.0.22023.1014", 0.5),
        };

        var merged = GpuVisibility.MergeRegistryRows(raw);
        Assert.Equal(2, merged.Count);
        Assert.Equal("NVIDIA GeForce RTX 4060", merged[0].Name);
        Assert.Equal("32.0.15.6070", merged[0].DriverVersion);
        Assert.Equal(8.0, merged[0].VramGb);
        Assert.Equal("AMD Radeon(TM) 610M", merged[1].Name);
        Assert.Equal("31.0.22023.1014", merged[1].DriverVersion);
        Assert.Equal(0.5, merged[1].VramGb);

        // 先出现非空值时不被后条覆盖
        var rawKeepFirst = new List<(string Name, string DriverVersion, double? VramGb)>
        {
            ("Card A", "1.0.0.1", 6.0),
            ("Card A", "2.0.0.2", 8.0),
            ("Card B", "3.0.0.3", 12.0),
        };
        var merged2 = GpuVisibility.MergeRegistryRows(rawKeepFirst);
        Assert.Equal(2, merged2.Count);
        Assert.Equal("1.0.0.1", merged2[0].DriverVersion);
        Assert.Equal(6.0, merged2[0].VramGb);
        Assert.Equal("3.0.0.3", merged2[1].DriverVersion);
        Assert.Equal(12.0, merged2[1].VramGb);
    }

    [Fact]
    public void SourceContracts_GpuInfo与VulkanCheck改用结构化活跃行()
    {
        string gpuInfo = ReadUi("GpuInfo.cs");
        Assert.Contains("public readonly record struct RegistryGpuEntry(string Name, string DriverVersion, double? VramGb);", gpuInfo);
        Assert.Contains("public static List<RegistryGpuEntry> GetRegistryAdapters()", gpuInfo);
        Assert.Contains("public static List<RegistryGpuEntry> GetActiveRegistryAdapters(", gpuInfo);
        Assert.Contains("=> GetRegistryAdapters().ConvertAll(e => e.Name);", gpuInfo);
        Assert.Contains("=> GetRegistryAdapters().ConvertAll(e => e.DriverVersion);", gpuInfo);
        Assert.Contains("=> GetRegistryAdapters().ConvertAll(e => e.VramGb);", gpuInfo);
        Assert.DoesNotContain("GpuVisibility.ContainsName(active, names[i])", gpuInfo);

        string vk = ReadUi("VulkanCheck.cs");
        Assert.Contains("AlhPro.Core.GpuVisibility.FilterActiveRegistryNames(", vk);
        Assert.Contains("AlhPro.Core.GpuName.ParseNvidiaDriverBranch(ver)", vk);
        Assert.Contains("GpuInfo.GetActiveRegistryAdapters(", vk);
        Assert.DoesNotContain("GpuVisibility.ContainsName(active, n)", vk);
        Assert.DoesNotContain("GpuVisibility.ContainsName(regNames, rawRegNames[i])", vk);
    }

    // ---------- #8 同编号换卡后旧失败结论失效 ----------

    [Fact]
    public void NcnnVerdictKey_DeviceMatches_换卡失效_同卡与空端兼容()
    {
        // 同编号换卡/换序或后缀不同 → 失效
        Assert.False(NcnnVerdictKey.DeviceMatches("AMD Radeon RX 580", "NVIDIA GeForce RTX 4060"));
        Assert.False(NcnnVerdictKey.DeviceMatches("NVIDIA GeForce RTX 2060", "NVIDIA GeForce RTX 2060 SUPER"));
        Assert.False(NcnnVerdictKey.DeviceMatches("NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 4060 Ti"));

        // 同型号（含厂商/通用后缀写法差异）→ 命中
        Assert.True(NcnnVerdictKey.DeviceMatches("NVIDIA GeForce RTX 4060 Laptop GPU", "GeForce RTX 4060 Laptop GPU"));
        Assert.True(NcnnVerdictKey.DeviceMatches("NVIDIA GeForce RTX 2060 SUPER", "nvidia geforce rtx 2060 super"));

        // 任一端为空 → 兼容旧无设备名记录或设备表未就绪
        Assert.True(NcnnVerdictKey.DeviceMatches("", "NVIDIA GeForce RTX 4060"));
        Assert.True(NcnnVerdictKey.DeviceMatches(null, "NVIDIA GeForce RTX 4060"));
        Assert.True(NcnnVerdictKey.DeviceMatches("AMD Radeon RX 580", ""));
        Assert.True(NcnnVerdictKey.DeviceMatches("AMD Radeon RX 580", null));
        Assert.True(NcnnVerdictKey.DeviceMatches("   ", "   "));
    }

    [Fact]
    public void SourceContracts_EngineService在所有verdict读取路径校验DeviceMatches()
    {
        string eng = ReadUi("EngineService.cs");

        int tryGetAt = eng.IndexOf("public static bool? TryGetNcnnVerdict(", StringComparison.Ordinal);
        Assert.True(tryGetAt > 0);
        string tryGetBody = eng.Substring(tryGetAt, Math.Min(700, eng.Length - tryGetAt));
        Assert.Contains("NcnnVerdictKey.DeviceMatches(e.Device, currentDevice)", tryGetBody);

        int entriesAt = eng.IndexOf("private static System.Collections.Generic.List<AlhPro.Core.NcnnModelVerdicts.Entry> NcnnVerdictEntries(int gpuId, string currentDevice)", StringComparison.Ordinal);
        Assert.True(entriesAt > 0);
        string entriesBody = eng.Substring(entriesAt, Math.Min(1000, eng.Length - entriesAt));
        Assert.Contains("NcnnVerdictKey.DeviceMatches(kv.Value.Device, currentDevice)", entriesBody);

        int summaryAt = eng.IndexOf("public static bool? TryGetEngineVerdictSummary(", StringComparison.Ordinal);
        Assert.True(summaryAt > 0);
        string summaryBody = eng.Substring(summaryAt, Math.Min(600, eng.Length - summaryAt));
        Assert.Contains("NcnnVerdictEntries(gpuId, SafeDeviceName(gpuId))", summaryBody);

        int plainAt = eng.IndexOf("private static bool TargetGpuIsPlainNvidia(", StringComparison.Ordinal);
        Assert.True(plainAt > 0);
        string plainBody = eng.Substring(plainAt, Math.Min(600, eng.Length - plainAt));
        Assert.Contains("if (d.Id == gpuId)", plainBody);
        Assert.DoesNotContain("i++ == gpuId", plainBody);
    }

    // ---------- #9 引擎与 ONNX 侧取消与建目录清理 ----------

    [Fact]
    public void SourceContracts_UpscaleTiledAsync建目录在try内_切块与启动进程前检查取消()
    {
        string eng = ReadUi("EngineService.cs");

        int tiledAt = eng.IndexOf("private static async Task<string> UpscaleTiledAsync(", StringComparison.Ordinal);
        Assert.True(tiledAt > 0);
        string tiledBody = eng.Substring(tiledAt, Math.Min(4000, eng.Length - tiledAt));
        int tryAt = tiledBody.IndexOf("try", StringComparison.Ordinal);
        int mkdirInAt = tiledBody.IndexOf("Directory.CreateDirectory(inDir);", StringComparison.Ordinal);
        int mkdirOutAt = tiledBody.IndexOf("Directory.CreateDirectory(outDir);", StringComparison.Ordinal);
        Assert.True(tryAt > 0 && mkdirInAt > tryAt && mkdirOutAt > mkdirInAt,
            "UpscaleTiledAsync 建目录必须位于 try/finally 保护内");
        int cropLoopAt = tiledBody.IndexOf("for (int c = 0; c < cols; c++)", StringComparison.Ordinal);
        Assert.True(cropLoopAt > 0);
        string cropInner = tiledBody.Substring(cropLoopAt, Math.Min(180, tiledBody.Length - cropLoopAt));
        Assert.Contains("ct.ThrowIfCancellationRequested();", cropInner);
        Assert.Contains("if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);", eng);

        int runAt = eng.IndexOf("private static async Task<string> RunAsync(", StringComparison.Ordinal);
        Assert.True(runAt > 0);
        string runBody = eng.Substring(runAt, Math.Min(900, eng.Length - runAt));
        int startAt = runBody.IndexOf("App.ActiveProcesses.Start(psi)", StringComparison.Ordinal);
        int cancelBeforeStart = runBody.IndexOf("ct.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        Assert.True(cancelBeforeStart > 0 && cancelBeforeStart < startAt,
            "RunAsync 必须在启动子进程前检查取消令牌");
    }

    // ---------- #10 ONNX 透明图共走降档阶梯与直通边缘扩色 ----------

    [Fact]
    public void AlphaColorBleed_保留半透明黑与全不透明直通色且透明区无白边扩散()
    {
        // 5x1: [全透明, 全透明, 半透明纯黑(A=128), 半透明纯红(A=128), 全不透明纯绿(A=255)]
        const int w = 5, h = 1, stride = w * 4;
        var bgra = new byte[stride * h];
        // x=0,1: 全透明 (0,0,0,0)
        // x=2: 半透明纯黑 (B=0, G=0, R=0, A=128)
        bgra[2 * 4 + 3] = 128;
        // x=3: 半透明纯红 (B=0, G=0, R=255, A=128)
        bgra[3 * 4 + 2] = 255;
        bgra[3 * 4 + 3] = 128;
        // x=4: 全不透明纯绿 (B=0, G=255, R=0, A=255)
        bgra[4 * 4 + 1] = 255;
        bgra[4 * 4 + 3] = 255;

        var bgr = AlphaColorBleed.BleedTransparentEdgesToBgr24(bgra, w, h, stride);
        Assert.Equal(w * h * 3, bgr.Length);

        // x=2 半透明纯黑：绝不能被铺白混成 127 灰
        Assert.Equal(0, bgr[2 * 3 + 0]);
        Assert.Equal(0, bgr[2 * 3 + 1]);
        Assert.Equal(0, bgr[2 * 3 + 2]);

        // x=3 半透明纯红：直通原色完整保留
        Assert.Equal(0, bgr[3 * 3 + 0]);
        Assert.Equal(0, bgr[3 * 3 + 1]);
        Assert.Equal(255, bgr[3 * 3 + 2]);

        // x=4 全不透明纯绿：直通原色完整保留
        Assert.Equal(0, bgr[4 * 3 + 0]);
        Assert.Equal(255, bgr[4 * 3 + 1]);
        Assert.Equal(0, bgr[4 * 3 + 2]);

        // x=0,1 全透明：从 x=2 的纯黑扩散而来，绝不能出现白边(255)或灰边(127)
        Assert.Equal(0, bgr[1 * 3 + 0]);
        Assert.Equal(0, bgr[1 * 3 + 1]);
        Assert.Equal(0, bgr[1 * 3 + 2]);
        Assert.Equal(0, bgr[0 * 3 + 0]);
        Assert.Equal(0, bgr[0 * 3 + 1]);
        Assert.Equal(0, bgr[0 * 3 + 2]);
    }

    [Fact]
    public void AlphaColorBleed_全透明图全零无白底_彩色边缘向外均匀扩散_支持取消()
    {
        // 全透明图：返回全 0，绝不铺白底
        var allTransparent = new byte[4 * 4 * 4];
        var bgrZero = AlphaColorBleed.BleedTransparentEdgesToBgr24(allTransparent, 4, 4, 16);
        Assert.All(bgrZero, b => Assert.Equal(0, b));

        // 3x3 中心纯青色(B=255, G=200, R=20, A=255)，其余 8 像素全透明 → 第 1 轮全部扩散为同色
        var bgra = new byte[3 * 3 * 4];
        int center = (1 * 3 + 1) * 4;
        bgra[center + 0] = 255;
        bgra[center + 1] = 200;
        bgra[center + 2] = 20;
        bgra[center + 3] = 255;

        var bled = AlphaColorBleed.BleedTransparentEdgesToBgr24(bgra, 3, 3, 12, maxIterations: 2);
        for (int i = 0; i < 9; i++)
        {
            Assert.Equal(255, bled[i * 3 + 0]);
            Assert.Equal(200, bled[i * 3 + 1]);
            Assert.Equal(20, bled[i * 3 + 2]);
        }

        // 响应取消令牌
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            AlphaColorBleed.BleedTransparentEdgesToBgr24(bgra, 3, 3, 12, ct: cts.Token));
    }

    [Fact]
    public void SourceContracts_EsrganOnnx透明图进入OnnxTileLadder且去掉白底填充并保留TileSize契约()
    {
        string onnx = ReadUi("EsrganOnnxService.cs");

        Assert.Contains("SafeRender.GetOnnxTileSize(gpuId >= 0 ? gpuId : -1)", onnx);

        // RunCore 中 hasAlpha 必须在进入 OnnxTileLadder 之前只预处理一次，并在循环内复用 (alphaBmp, rgbSrc) 与统一 Dispose
        int runCoreAt = onnx.IndexOf("private static void RunCore(", StringComparison.Ordinal);
        int runCoreEnd = onnx.IndexOf("private static int TileFor(", runCoreAt, StringComparison.Ordinal);
        Assert.True(runCoreAt > 0 && runCoreEnd > runCoreAt);
        string runCoreBody = onnx.Substring(runCoreAt, runCoreEnd - runCoreAt);
        int prepCallAt = runCoreBody.IndexOf("PrepareAlphaSafeBitmaps(src, ct)", StringComparison.Ordinal);
        int ladderAt = runCoreBody.IndexOf("var tileLadder = AlhPro.Core.RenderPolicy.OnnxTileLadder(autoTile);", StringComparison.Ordinal);
        int alphaCallAt = runCoreBody.IndexOf("RunCoreAlphaSafe(alphaBmp!, rgbSrc!,", StringComparison.Ordinal);
        Assert.True(prepCallAt > 0 && ladderAt > prepCallAt && alphaCallAt > ladderAt,
            "hasAlpha 必须在 OnnxTileLadder 之前一次性预处理扩色，并在循环内复用降档重试");
        Assert.Contains("rgbSrc?.Dispose();", runCoreBody);
        Assert.Contains("alphaBmp?.Dispose();", runCoreBody);

        // N10: PrepareAlphaSafeBitmaps 负责扩色并提前释放中间字节数组，异常路径释放位图
        int prepAt = onnx.IndexOf("private static (System.Drawing.Bitmap alphaBmp, System.Drawing.Bitmap rgbSrc) PrepareAlphaSafeBitmaps(", StringComparison.Ordinal);
        int alphaAt = onnx.IndexOf("private static void RunCoreAlphaSafe(", StringComparison.Ordinal);
        Assert.True(prepAt > 0 && alphaAt > prepAt);
        string prepBody = onnx.Substring(prepAt, alphaAt - prepAt);
        Assert.DoesNotContain("Color.White", prepBody);
        Assert.Contains("AlhPro.Core.AlphaColorBleed.BleedTransparentEdgesToBgr24(", prepBody);
        Assert.Contains("bgraBytes = null;", prepBody);
        Assert.Contains("bledBgr = null;", prepBody);
        Assert.Contains("rgbSrc?.Dispose();", prepBody);
        Assert.Contains("alphaBmp?.Dispose();", prepBody);

        // N9 + N10: RunCoreAlphaSafe 不再重复扩色/铺白底，且单块分支严格校验宽高等于 (ow, oh)
        int tiledAt = onnx.IndexOf("private static void RunCoreTiled(", StringComparison.Ordinal);
        Assert.True(tiledAt > alphaAt);
        string alphaBody = onnx.Substring(alphaAt, tiledAt - alphaAt);
        Assert.DoesNotContain("Color.White", alphaBody);
        Assert.DoesNotContain("AlphaColorBleed", alphaBody);
        Assert.DoesNotContain("src.Clone(", alphaBody);
        Assert.Contains("if (tileBmp.Width != ow || tileBmp.Height != oh)", alphaBody);
        Assert.DoesNotContain("Math.Abs(tileBmp.Width - ow) > 1", alphaBody);
        Assert.Contains("ct.ThrowIfCancellationRequested();", alphaBody);
        Assert.Contains("if (File.Exists(tmpRgb)) File.Delete(tmpRgb);", alphaBody);

        // RunCoreTiled 末尾兜底同样严格对齐 (ow, oh)
        int tiledEnd = onnx.IndexOf("private static double SmoothStep(", tiledAt, StringComparison.Ordinal);
        Assert.True(tiledEnd > tiledAt);
        string tiledBody = onnx.Substring(tiledAt, tiledEnd - tiledAt);
        Assert.Contains("if (ow != outBmp.Width || oh != outBmp.Height)", tiledBody);
        Assert.DoesNotContain("Math.Abs(ow - outBmp.Width) > 1", tiledBody);
    }
}
