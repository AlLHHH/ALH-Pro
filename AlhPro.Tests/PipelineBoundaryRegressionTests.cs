using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 跨模块边界与状态机回归测试：覆盖设备路由、预设隔离、倍率护栏、编码错误摘要、
/// 时间戳线协议以及原子输出提交（含真实文件系统并发冲突防覆盖）。
/// </summary>
public class PipelineBoundaryRegressionTests
{
    private sealed class DummyPreset
    {
        public string Name { get; set; } = "";
        public Dictionary<string, object?> Params { get; set; } = new();
    }

    [Fact]
    public void DeviceRoutingNeverSilentlyDropsToCpuOrIgpuWhenDiscreteExists()
    {
        // 非连续 ID（例如剔除 #1 D3D12 后剩下 #0 核显、#2 2060S）
        var devices = new List<(int Id, string Name)>
        {
            (0, "Intel(R) UHD Graphics 630"),
            (2, "NVIDIA GeForce RTX 2060 SUPER"),
        };

        // 设置里存了 0（撞号核显）→ 自动纠正到 #2 独显
        var (id0, remapped0) = DeviceRouting.ResolveEngineDevice(0, devices, devices.Count);
        Assert.Equal(2, id0);
        Assert.True(remapped0);

        // 设置里存了 1（原转译层已被剔除）→ 自动纠正到 #2 独显
        var (id1, remapped1) = DeviceRouting.ResolveEngineDevice(1, devices, devices.Count);
        Assert.Equal(2, id1);
        Assert.True(remapped1);

        // 设置里正好是 #2 独显 → 原样保留，不标记重映射
        var (id2, remapped2) = DeviceRouting.ResolveEngineDevice(2, devices, devices.Count);
        Assert.Equal(2, id2);
        Assert.False(remapped2);

        // 用户主动选 CPU (-1) → 原样尊重
        var (idCpu, remappedCpu) = DeviceRouting.ResolveEngineDevice(-1, devices, devices.Count);
        Assert.Equal(-1, idCpu);
        Assert.False(remappedCpu);

        // 空表（未枚举）→ 不盲猜，仅按表内数量判合法（0 → 返回 -1）
        var (idEmpty, _) = DeviceRouting.ResolveEngineDevice(0, Array.Empty<(int, string)>(), 0);
        Assert.Equal(-1, idEmpty);
    }

    [Fact]
    public void GpuSelectionRulesRecoversRenamedAndReorderedCardSafely()
    {
        var devices = new[]
        {
            new GpuDeviceEntry(0, "Intel(R) UHD Graphics 630"),
            new GpuDeviceEntry(1, "NVIDIA GeForce RTX 2060 SUPER"),
        };
        bool ok = GpuSelectionRules.TryPickRecoverySelection("GeForce RTX 2060 SUPER", devices, preferredId: 0, out var sel);
        Assert.True(ok);
        Assert.Equal(1, sel.Id);
        Assert.Contains("2060 SUPER", sel.Name);

        // 历史名字丢失时回退首选已知设备
        Assert.True(GpuSelectionRules.TryPickRecoverySelection("Unknown Old Card", devices, preferredId: 1, out var fb));
        Assert.Equal(1, fb.Id);

        // 空表返回 false，不伪造名称
        Assert.False(GpuSelectionRules.TryPickRecoverySelection("RTX 2060 SUPER", Array.Empty<GpuDeviceEntry>(), 0, out _));
    }

    [Fact]
    public void PresetPolicyStripsMachineBoundFieldsAndBlocksCrossPageImport()
    {
        var presets = new[]
        {
            new DummyPreset
            {
                Name = "测试视频预设",
                Params = new Dictionary<string, object?>
                {
                    ["Up"] = true,
                    ["OutDir"] = @"D:\MySecretDir",
                    ["Gpu"] = 1,
                    ["Remember"] = true,
                    ["SelectedOnly"] = true,
                }
            }
        };
        string json = PresetPolicy.Serialize(presets);
        using (var doc = JsonDocument.Parse(json))
        {
            var p = doc.RootElement[0].GetProperty("Params");
            Assert.True(p.TryGetProperty("Up", out _));
            Assert.False(p.TryGetProperty("OutDir", out _));
            Assert.False(p.TryGetProperty("Gpu", out _));
            Assert.False(p.TryGetProperty("Remember", out _));
            Assert.False(p.TryGetProperty("SelectedOnly", out _));
        }

        // 视频预设能被视频端正常读回，但被图片端严格拒绝
        var loadedVideo = PresetPolicy.ReadEntries<DummyPreset>(json, image: false);
        Assert.Single(loadedVideo);
        Assert.Throws<JsonException>(() => PresetPolicy.ReadEntries<DummyPreset>(json, image: true));

        // 唯一命名保留官方名不冲突
        string uniq = PresetPolicy.UniqueName("日常高清", new[] { "日常高清", "日常高清 (2)" });
        Assert.Equal("日常高清 (3)", uniq);

        // 旧 5 档图片倍率迁移，4 档不误移
        Assert.Equal(1, PresetPolicy.ImageScale(2, optionCount: 5));
        Assert.Equal(2, PresetPolicy.ImageScale(2, optionCount: 4));
    }

    [Theory]
    [InlineData("realesrgan", "realesr-animevideov3", 1.0, 2, true)]
    [InlineData("realesrgan", "realesr-animevideov3", 2.0, 2, false)]
    [InlineData("realesrgan", "realesrgan-x4plus", 2.0, 4, true)]
    [InlineData("realesrgan", "realesr-general-wdn-x4v3", 2.0, 4, true)]
    [InlineData("realcugan", "models-se:0", 1.0, 2, true)]
    [InlineData("realcugan", "models-se:3", 3.0, 3, false)]
    public void EngineScalePolicyNeverIssuesSilentBlack1xAndEnforces4xOnlyModels(
        string engine, string model, double requested, int expectedEngineScale, bool expectedShrink)
    {
        var dec = EngineScalePolicy.Decide(engine, model, requested);
        Assert.Equal(expectedEngineScale, dec.EngineScale);
        Assert.Equal(expectedShrink, dec.NeedsShrinkBack);
    }

    [Fact]
    public void VideoEncodeGuardExtractsRealNvencRootCauseFromVerboseFfmpegBanner()
    {
        string verboseStderr = """
            ffmpeg version 7.1-essentials_build Copyright (c) 2000-2024 the FFmpeg developers
              built with gcc 14.2.0
            Input #0, rawvideo, from 'pipe:0':
              Stream #0:0: Video: rawvideo, rgb24, 3840x2160, 24 tbr
            [h264_nvenc @ 000001] Driver does not support the required nvenc API version. Required: 12.2 Found: 12.1
            [h264_nvenc @ 000001] The minimum required Nvidia driver for nvenc is 551.76 or newer
            [vost#0:0/h264_nvenc @ 000002] Error while opening encoder - maybe incorrect parameters
            Conversion failed!
            """;
        string summary = VideoEncodeGuard.ExtractErrorSummary(verboseStderr, maxLines: 2, maxChars: 260);
        Assert.Contains("Driver does not support the required nvenc API version", summary);
        Assert.DoesNotContain("Copyright (c)", summary);
    }

    [Fact]
    public void OutputCommitRulesPublishesAtomicallyAndAvoidsOverwritingExistingFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"alh_commit_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string target = Path.Combine(dir, "video_out.mp4");
            File.WriteAllText(target, "existing");

            string tmp1 = Path.Combine(dir, "video_out.tmp1.mp4");
            File.WriteAllText(tmp1, "new-payload-1");
            string published1 = OutputCommitRules.PublishUnique(tmp1, target, default, null);

            Assert.NotEqual(target, published1);
            Assert.True(File.Exists(published1));
            Assert.False(File.Exists(tmp1));
            Assert.Equal("existing", File.ReadAllText(target));
            Assert.Equal("new-payload-1", File.ReadAllText(published1));

            // 再次提交同目标名，应自动再递增，互不覆盖
            string tmp2 = Path.Combine(dir, "video_out.tmp2.mp4");
            File.WriteAllText(tmp2, "new-payload-2");
            string published2 = OutputCommitRules.PublishUnique(tmp2, target, default, null);
            Assert.NotEqual(published1, published2);
            Assert.Equal("new-payload-2", File.ReadAllText(published2));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TimedVideoWireBuildsValidPreambleAndTailSentinel()
    {
        byte[] preamble = TimedVideoWire.BuildPreamble(1920, 1080, "1000000/41667");
        Assert.True(preamble.Length > 32);
        byte[] sync = TimedVideoWire.BuildSyncPoint(0);
        Assert.True(sync.Length > 0);
        byte[] hdr = TimedVideoWire.BuildFrameHeader(41667, 1920 * 1080 * 3);
        Assert.True(hdr.Length > 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.GuessFrameDurationMicros("24"));
        long nominal = TimedVideoWire.GuessFrameDurationMicros("24/1");
        Assert.InRange(nominal, 40_000, 43_000);
        long? sentinel = TimedVideoWire.PlanTailSentinelPts(lastFramePtsMicroseconds: 1_000_000, tailHoldMicroseconds: 300_000, nominalFrameDurationMicroseconds: nominal);
        Assert.NotNull(sentinel);
        Assert.True(sentinel!.Value > 1_000_000 && sentinel.Value < 1_300_000);
    }
}
