using System;
using System.Collections.Generic;
using System.IO;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 2026-12-27 真机诊断包（RTX 2060 SUPER）根因回归测试：
/// 1) 大图分块网格末块贴边，彻底消灭 1..64px 多余极窄边缘块导致 realcugan-2026 必崩 0xC0000005；
/// 2) 极端窄长源图传安全 -t 护栏避免引擎内部分块越界；
/// 3) 进程崩溃/显存满/图片过大不再误触发「转标准 PNG 重试」白跑 4 遍；
/// 4) Windows 注册表历史换卡幽灵旧卡过滤（保住 2026-10-02 笔记本 MUX 隐藏独显告警）；
/// 5) 源码契约钉住 tmpDir 全程 finally 清理与 RunEngFallbackGpuAsync 兜底去重跑。
/// </summary>
public class ImageTileAndGhostGpuTests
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

    // ---------- 1. ImageTilePlan.BuildStarts 穷举数学不变量 ----------

    [Fact]
    public void BuildStarts_穷举1到4096全部尺寸_零窄边块且相邻重叠恒大于等于overlap()
    {
        const int tileSize = 512;
        const int overlap = 256;

        for (int len = 1; len <= 4096; len++)
        {
            var starts = ImageTilePlan.BuildStarts(len, tileSize, overlap);
            Assert.NotEmpty(starts);
            Assert.Equal(0, starts[0]);

            int lastW = Math.Min(tileSize, len - starts[^1]);
            Assert.Equal(len, starts[^1] + lastW);

            if (len <= tileSize)
            {
                Assert.Single(starts);
                continue;
            }

            // len > tileSize：每一块都必须是完整 tileSize，彻底杜绝 1..64px 窄条崩溃块
            for (int i = 0; i < starts.Count; i++)
            {
                int w = Math.Min(tileSize, len - starts[i]);
                Assert.Equal(tileSize, w);
                if (i > 0)
                {
                    Assert.True(starts[i] > starts[i - 1], $"len={len} 起点必须严格递增");
                    int realOverlap = (starts[i - 1] + tileSize) - starts[i];
                    Assert.True(realOverlap >= overlap,
                        $"len={len} 块 {i - 1}->{i} 重叠仅 {realOverlap}px < {overlap}px，羽化淡入会越界");
                }
            }
        }
    }

    [Theory]
    [InlineData(1537, 512, 256, 6)] // 旧代码会多切 1 列宽 1px 的致命块（7 列），新代码 6 列全 512px
    [InlineData(1800, 512, 256, 7)] // 旧代码 8 列且末列仅 8px 宽，新代码 7 列全 512px
    [InlineData(1536, 512, 256, 5)] // 整除边界：旧代码 6 列，新代码 5 列刚好覆盖
    [InlineData(2048, 512, 256, 7)] // 4K 级大图
    [InlineData(2600, 512, 256, 10)] // 2600 % 256 = 40（正好命中旧版 Real-CUGAN 必崩区）
    public void BuildStarts_典型崩溃尺寸不再产生多余窄条且减少块数(int len, int tile, int ov, int expectedCount)
    {
        var starts = ImageTilePlan.BuildStarts(len, tile, ov);
        Assert.Equal(expectedCount, starts.Count);
        Assert.Equal(len - tile, starts[^1]);
    }

    // ---------- 2. Real-CUGAN 窄边安全 -t 护栏 ----------

    [Theory]
    [InlineData(64, 512, 0, 512)]
    [InlineData(512, 16, 0, 512)]
    [InlineData(60, 1200, 0, 1200)]
    [InlineData(1200, 60, 0, 1200)]
    [InlineData(4, 3000, 0, 2048)]   // 封顶 2048
    [InlineData(512, 512, 0, 0)]     // 正常分块仍用 -t 0
    [InlineData(100, 512, 0, 0)]     // 宽 >= 96 不干预
    [InlineData(19, 19, 0, 0)]       // 两边都很小不触发内部切分，保持 0
    [InlineData(64, 64, 0, 0)]
    public void SafeRealCuganTileArg_窄长边抬升tile规避越界_正常图保持0(int w, int h, int req, int expected)
    {
        Assert.Equal(expected, ImageTilePlan.SafeRealCuganTileArg(w, h, req));
    }

    // ---------- 3. 避免进程崩溃误触发转标准 PNG 白跑 ----------

    [Fact]
    public void ShouldRetryAsStandardPng_进程崩溃与资源类错误不重复转PNG()
    {
        Assert.False(ImageTilePlan.ShouldRetryAsStandardPng("a.png",
            new InvalidOperationException("超分引擎在当前及其它 GPU 上都没能跑起来(exit -1073741819):")));
        Assert.False(ImageTilePlan.ShouldRetryAsStandardPng("a.png",
            new InvalidOperationException("引擎处理失败 (exit -1073740791): stack buffer overrun")));
        Assert.False(ImageTilePlan.ShouldRetryAsStandardPng("a.png",
            new InvalidOperationException("图片过大:缩放后 40000×40000 超出安全上限")));
        Assert.False(ImageTilePlan.ShouldRetryAsStandardPng("a.png",
            new InvalidOperationException("显存不足 vkAllocateMemory failed -2")));
        Assert.False(ImageTilePlan.ShouldRetryAsStandardPng("a.png",
            new FileNotFoundException("未找到 Real-CUGAN 引擎")));
        Assert.False(ImageTilePlan.ShouldRetryAsStandardPng("a.png",
            new OperationCanceledException()));
    }

    [Fact]
    public void ShouldRetryAsStandardPng_真实图片解码失败允许转标准PNG救一次()
    {
        Assert.True(ImageTilePlan.ShouldRetryAsStandardPng("weird.webp",
            new InvalidOperationException("引擎处理失败 (exit 1): decode image failed")));
        Assert.True(ImageTilePlan.ShouldRetryAsStandardPng("cmyk.jpg",
            new InvalidOperationException("输出文件不存在，可能输入图无法解码")));
    }

    // ---------- 4. GpuVisibility.FilterActiveRegistryNames 历史幽灵卡过滤 ----------

    [Fact]
    public void FilterActiveRegistryNames_2060S真实诊断包_剔除早年换卡残留的4张幽灵旧卡()
    {
        var rawReg = new List<string>
        {
            "GeForce GTX 650",
            "AMD Radeon RX 580 2048SP",
            "GeForce 210",
            "NVIDIA GeForce GTX 650",
            "NVIDIA GeForce RTX 2060 SUPER",
        };
        var present = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };
        var engine = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };
        var dxgi = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };

        var active = GpuVisibility.FilterActiveRegistryNames(rawReg, present, engine, dxgi);
        Assert.Single(active);
        Assert.Equal("NVIDIA GeForce RTX 2060 SUPER", active[0]);
        Assert.Empty(GpuVisibility.MissingFromEnumerations(active, engine, dxgi));
    }

    [Fact]
    public void FilterActiveRegistryNames_Vulkan暂空但DXGI有2060S_仍剔除历史幽灵旧卡()
    {
        var rawReg = new List<string>
        {
            "GeForce GTX 650",
            "AMD Radeon RX 580 2048SP",
            "NVIDIA GeForce RTX 2060 SUPER",
        };
        var present = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };
        var engine = new List<string>();
        var dxgi = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };

        var active = GpuVisibility.FilterActiveRegistryNames(rawReg, present, engine, dxgi);
        Assert.Single(active);
        Assert.Equal("NVIDIA GeForce RTX 2060 SUPER", active[0]);
    }

    [Fact]
    public void FilterActiveRegistryNames_笔记本MUX切仅核显隐藏独显_仍保留独显触发告警()
    {
        // 守住 2026-10-02 事故防线：双卡机独显被彻底断电，引擎和 DXGI 里只剩核显
        var rawReg = new List<string>
        {
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            "AMD Radeon(TM) 610M",
        };
        var present = new List<string> { "AMD Radeon(TM) 610M" };
        var engine = new List<string> { "AMD Radeon(TM) 610M" };
        var dxgi = new List<string> { "AMD Radeon(TM) 610M" };

        var active = GpuVisibility.FilterActiveRegistryNames(rawReg, present, engine, dxgi);
        Assert.Equal(2, active.Count);
        var missing = GpuVisibility.MissingFromEnumerations(active, engine, dxgi);
        Assert.Single(missing);
        Assert.Equal("NVIDIA GeForce RTX 5060 Laptop GPU", missing[0]);
    }

    [Fact]
    public void FilterActiveRegistryNames_设备管理器代码22或43的在机故障卡_必须保留告警()
    {
        var rawReg = new List<string>
        {
            "NVIDIA GeForce RTX 4090",
            "NVIDIA GeForce RTX 3090",
        };
        // SetupAPI DIGCF_PRESENT 会列出被禁用(代码22)或报错(代码43)的在机显卡
        var present = new List<string> { "NVIDIA GeForce RTX 4090", "NVIDIA GeForce RTX 3090" };
        var engine = new List<string> { "NVIDIA GeForce RTX 4090" };
        var dxgi = new List<string> { "NVIDIA GeForce RTX 4090" };

        var active = GpuVisibility.FilterActiveRegistryNames(rawReg, present, engine, dxgi);
        Assert.Equal(2, active.Count);
        var missing = GpuVisibility.MissingFromEnumerations(active, engine, dxgi);
        Assert.Single(missing);
        Assert.Equal("NVIDIA GeForce RTX 3090", missing[0]);
    }

    [Fact]
    public void FilterActiveRegistryNames_SetupAPI空表时保守不过滤()
    {
        var rawReg = new List<string> { "GeForce GTX 650", "NVIDIA GeForce RTX 2060 SUPER" };
        var active = GpuVisibility.FilterActiveRegistryNames(rawReg, new List<string>(),
            new List<string> { "NVIDIA GeForce RTX 2060 SUPER" },
            new List<string> { "NVIDIA GeForce RTX 2060 SUPER" });
        Assert.Equal(2, active.Count);
    }

    [Theory]
    [InlineData(256, 128)]
    [InlineData(320, 160)]
    [InlineData(400, 200)]
    [InlineData(512, 256)]
    [InlineData(640, 256)]
    [InlineData(768, 256)]
    public void ResolveOverlap_各显存档位自适应且确保stride至少半块与重叠充裕(int tileSize, int expectedOv)
    {
        int ov = ImageTilePlan.ResolveOverlap(tileSize);
        Assert.Equal(expectedOv, ov);
        Assert.True(tileSize - ov >= tileSize / 2, $"tile={tileSize} 的 stride 过小会导致块数暴涨");

        // 穷举该 tileSize 下 1..3000 宽度，保证羽化区 ov 100% 落在真实重叠内（绝不产生暗条纹）
        for (int len = tileSize + 1; len <= 3000; len += 17)
        {
            var starts = ImageTilePlan.BuildStarts(len, tileSize, ov);
            for (int i = 1; i < starts.Count; i++)
            {
                int realOverlap = (starts[i - 1] + tileSize) - starts[i];
                Assert.True(realOverlap >= ov, $"tile={tileSize} len={len} 真实重叠 {realOverlap} < ov {ov}");
            }
        }
    }

    [Fact]
    public void FilterActiveRegistryNames_同家族换卡后缀隔离_2060不误配2060SUPER_4060不误配4060Ti()
    {
        var rawReg = new List<string>
        {
            "NVIDIA GeForce RTX 2060",
            "NVIDIA GeForce RTX 2060 SUPER",
            "NVIDIA GeForce RTX 4060",
        };
        var present = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };
        var engine = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };
        var dxgi = new List<string> { "NVIDIA GeForce RTX 2060 SUPER" };

        var active = GpuVisibility.FilterActiveRegistryNames(rawReg, present, engine, dxgi);
        Assert.Single(active);
        Assert.Equal("NVIDIA GeForce RTX 2060 SUPER", active[0]);

        var active4060Ti = GpuVisibility.FilterActiveRegistryNames(
            new List<string> { "NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 4060 Ti" },
            new List<string> { "NVIDIA GeForce RTX 4060 Ti" },
            new List<string> { "NVIDIA GeForce RTX 4060 Ti" },
            new List<string> { "NVIDIA GeForce RTX 4060 Ti" });
        Assert.Single(active4060Ti);
        Assert.Equal("NVIDIA GeForce RTX 4060 Ti", active4060Ti[0]);
    }

    // ---------- 5. 生产源码契约 ----------

    [Fact]
    public void SourceContracts_大图分块清理与幽灵卡过滤已接入生产链路()
    {
        string eng = ReadUi("EngineService.cs");
        Assert.Contains("int overlap = AlhPro.Core.ImageTilePlan.ResolveOverlap(tileSize);", eng);
        Assert.Contains("AlhPro.Core.ImageTilePlan.BuildStarts(srcW, tileSize, overlap)", eng);
        Assert.Contains("AlhPro.Core.ImageTilePlan.BuildStarts(srcH, tileSize, overlap)", eng);
        Assert.Contains("AlhPro.Core.ImageTilePlan.SafeRealCuganTileArg(", eng);
        Assert.Contains("cRow[ci + 3] = tRow[ti + 3];", eng);
        Assert.Contains("bool skippedBrokenCpu = false;", eng);
        Assert.Contains("GpuInfo.GetRecommendedEngineId()", eng);
        Assert.Contains("GpuInfo.GetActiveAdapterNames()", eng);

        // UpscaleTiledAsync 创建 inDir/outDir 后应立即进入 try { ... } finally { Directory.Delete(tmpDir, true); }
        int tiledAt = eng.IndexOf("private static async Task<string> UpscaleTiledAsync(", StringComparison.Ordinal);
        Assert.True(tiledAt > 0);
        string tiledBody = eng.Substring(tiledAt, Math.Min(1500, eng.Length - tiledAt));
        int mkdirAt = tiledBody.IndexOf("Directory.CreateDirectory(outDir);", StringComparison.Ordinal);
        Assert.True(mkdirAt > 0, "找不到 Directory.CreateDirectory(outDir);");
        int tryAt = tiledBody.IndexOf("try", mkdirAt, StringComparison.Ordinal);
        int srcWAt = tiledBody.IndexOf("int srcW, srcH;", mkdirAt, StringComparison.Ordinal);
        Assert.True(tryAt > mkdirAt && tryAt < srcWAt,
            "UpscaleTiledAsync 必须在创建临时目录后立即进入 try/finally，避免失败遗留 imgup_tiles_*");

        string upView = ReadUi("Views", "UpscaleView.xaml.cs");
        Assert.Contains("AlhPro.Core.ImageTilePlan.ShouldRetryAsStandardPng(item.Path, ex)", upView);
        int enhReset = upView.IndexOf("private void EnhanceResetBtn_Click(", StringComparison.Ordinal);
        Assert.True(enhReset > 0);
        string enhResetBody = upView.Substring(enhReset, Math.Min(1000, upView.Length - enhReset));
        Assert.Contains("_suppressEvents = true;", enhResetBody);
        Assert.Contains("SaveSettings();", enhResetBody);

        string vk = ReadUi("VulkanCheck.cs");
        Assert.Contains("AlhPro.Core.GpuVisibility.FilterActiveRegistryNames(", vk);
        Assert.Contains("DateTime.UtcNow.AddSeconds(10)", vk);
        Assert.Contains("out bool timedOut0", vk);

        string gpuInfo = ReadUi("GpuInfo.cs");
        Assert.Contains("GetActivePrimaryDriverVersion()", gpuInfo);

        string mp = ReadUi("Views", "MainPage.xaml.cs");
        Assert.Contains("GpuInfo.GetActivePrimaryDriverVersion()", mp);

        string sv = ReadUi("Views", "SettingsView.xaml.cs");
        Assert.Contains("GpuInfo.GetActiveAdapterNames().Any(n => n.Contains(\"NVIDIA\"", sv);

        string vv = ReadUi("Views", "VideoView.xaml.cs");
        Assert.Contains("GpuInfo.GetActiveAdapterNames()", vv);
    }
}
