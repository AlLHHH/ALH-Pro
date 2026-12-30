using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionBlurOptionsTests
{
    // 默认测试读取 XAML 与控件接线，参数校验直接执行 Core。配置应用路径后另测实际运行快照。
    private static string UiFile(string path)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string file = Path.Combine(dir.FullName, "ImgUpscalerUI", path);
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        throw new FileNotFoundException(path);
    }

    private static string VideoCode => string.Join('\n', UiFile("Views/VideoView.xaml.cs")
        .Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    [Theory]
    [InlineData(0, 0, 1, 0, 0, 1)]
    [InlineData(32, 79, 2, 32, 79, 2)]
    [InlineData(-5, 140, 3, 0, 100, 0)]
    [InlineData(101, -1, -1, 100, 0, 0)]
    public void ImportedValuesKeepExplicitZeroAndFallBackToStandardSampling(
        int protect, int suppress, int sampling, int expectedProtect, int expectedSuppress, int expectedSampling)
    {
        var blur = new MotionBlurSettings(1, 50, 80, 2, protect, suppress, sampling);
        Assert.True(blur.Active);
        Assert.Equal((expectedProtect, expectedSuppress, expectedSampling),
            (blur.StaticProtection, blur.GhostSuppression, blur.Sampling));
    }

    [Fact]
    public void FreeBlurPanelOnlyExposesBasicOptionsAndPlainAlgorithmNames()
    {
        var defaults = new MotionBlurSettings(0, MotionBlurSettings.DefaultRate, 80, 2);
        Assert.Equal((55, 80, BlurDirection.Both), (defaults.Rate, defaults.Blend, defaults.Direction));
        Assert.Equal((50, 60, 0), (defaults.StaticProtection, defaults.GhostSuppression, defaults.Sampling));
        var xaml = XElement.Parse(UiFile("Views/VideoView.xaml"));
        XName name = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name";
        XElement Find(XElement root, string id) => root.Descendants().Single(e => (string?)e.Attribute(name) == id);
        var panel = Find(xaml, "BlurOptionsPanel");
        foreach (var (id, initial) in new[] { ("BlurRate", defaults.Rate), ("BlurBlend", defaults.Blend) })
        {
            var slider = Find(panel, id + "Slider");
            Assert.Equal(initial, (int)slider.Attribute("Value")!);
            Assert.Equal("Slider_Changed", (string?)slider.Attribute("ValueChanged"));
            Assert.Equal($"{initial}%", (string?)Find(panel, id + "Val").Attribute("Text"));
        }
        var alg = Find(panel, "BlurAlgorithmCombo");
        Assert.Equal(0, (int)alg.Attribute("SelectedIndex")!);
        Assert.Equal(new[] { "快速 ALH Frame", "高质量 RIFE" },
            alg.Elements().Select(item => item.Attribute("Content")!.Value));
        Assert.Equal(2, (int)Find(panel, "BlurDirectionCombo").Attribute("SelectedIndex")!);
        Assert.DoesNotContain("·", panel.ToString());
        Assert.DoesNotContain(panel.Descendants(), e => e.Name.LocalName == "Expander");
        foreach (string option in new[] { "BlurAdvanced", "BlurStaticProtection", "BlurGhostSuppression", "BlurSampling" })
        {
            Assert.DoesNotContain(option, xaml.ToString());
            Assert.DoesNotContain(option, VideoCode);
        }
        Assert.Contains("ApplyBlurOptions(new MotionBlurSettings(0, MotionBlurSettings.DefaultRate, 80, 2))", VideoCode);
        Assert.Matches(@"_paramRev\+\+;\s*MarkPreviewDirty\(\);", VideoCode);
    }

    [Fact]
    public void PresetsAndLastSettingsKeepBasicOptionsWhileOnlyEnabledBlurGoesToTheRunSnapshot()
    {
        string code = VideoCode;
        string collect = code[code.IndexOf("private VideoSettings CollectVideoParams()", StringComparison.Ordinal)..];
        Assert.Contains("var blur = CurrentBlurOptions;", collect);
        Assert.Contains("BlurEnabled = BlurToggle.IsChecked == true", collect);
        Assert.Contains("BlurAlgorithm = blur.HighQuality ? 1 : 0", collect);
        Assert.Contains("BlurDirection = (int)blur.Direction", collect);
        foreach (string option in new[] { "Rate", "Blend" })
        {
            Assert.Contains($"Blur{option} = blur.{option}", collect);
            Assert.Contains($"Blur{option}Slider.Value = blur.{option};", code);
        }
        Assert.Contains("ApplyBlurOptions(d.GetBlurOptions())", code);
        Assert.Contains("BlurToggle?.IsChecked == true ? CurrentBlurOptions : default", code);
        Assert.Contains("Blur = SelectedBlur,", code);
        Assert.Contains("motionBlur: snap.Blur,", code);
    }

    [Fact]
    public void SceneFollowsOnlyAnActiveCombinationAndKeepsManualChoices()
    {
        var active = new MotionBlurSettings(0, 55, 80, 2);
        Assert.True(MotionBlurRouting.SceneForBlur(true, false, true, active));
        Assert.False(MotionBlurRouting.SceneForBlur(true, true, false, active));
        Assert.False(MotionBlurRouting.SceneForBlur(true, true, true, default));
        Assert.False(MotionBlurRouting.SceneForBlur(true, true, true, new(1, 0, 80, 2)));
        Assert.False(MotionBlurRouting.SceneForBlur(true, true, true, new(1, 55, 0, 2)));
        Assert.False(MotionBlurRouting.SceneForBlur(false, false, true, active));
        Assert.True(MotionBlurRouting.SceneForBlur(false, true, false, default));
    }

    [MotionAppFact]
    public void SavedRatesAndManualSceneChoicesSurviveSettingsAndPresetRoundTrips()
    {
        var type = MotionAppFactAttribute.App.GetType("ALHPro.Views.VideoView+VideoSettings", true)!;
        void Check(string json, int rate, bool scene, bool follows)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var settings = System.Text.Json.JsonSerializer.Deserialize(json, type)!;
                var blur = (MotionBlurSettings)type.GetMethod("GetBlurOptions")!.Invoke(settings, null)!;
                Assert.Equal(rate, blur.Rate);
                Assert.Equal(scene, (bool)type.GetProperty("Scene")!.GetValue(settings)!);
                Assert.Equal(follows, (bool)type.GetMethod("ShouldFollowBlur")!.Invoke(settings, null)!);
                json = System.Text.Json.JsonSerializer.Serialize(settings, type);
            }
        }
        Check("{}", 55, false, true);
        Check("""{"BlurRate":0,"Scene":true}""", 0, true, false);
        Check("""{"BlurRate":90,"BlurEnabled":true,"Interp":true,"Scene":false}""", 90, false, false);
        Check("""{"BlurRate":68,"Scene":false,"SceneFollowsBlur":false}""", 68, false, false);
        Check("""{"BlurEnabled":true,"Interp":true,"Scene":true,"SceneFollowsBlur":true}""", 55, true, true);
    }

    [MotionAppFact]
    public void ImportedProSettingsCannotChangeFreeSamplingOrProtection()
    {
        var type = MotionAppFactAttribute.App.GetType("ALHPro.Views.VideoView+VideoSettings", true)!;
        const string json = """
            { "BlurEnabled":true, "BlurAlgorithm":1, "BlurRate":68, "BlurBlend":72, "BlurDirection":1,
              "BlurStaticProtection":0, "BlurGhostSuppression":99, "BlurSampling":2 }
            """;
        object preset = System.Text.Json.JsonSerializer.Deserialize(json, type)!;
        var blur = (MotionBlurSettings)type.GetMethod("GetBlurOptions")!.Invoke(preset, null)!;
        Assert.Equal(new MotionBlurSettings(1, 68, 72, 1, 50, 60, 0), blur);
        string roundTrip = System.Text.Json.JsonSerializer.Serialize(preset, type);
        Assert.DoesNotContain("BlurStaticProtection", roundTrip);
        Assert.DoesNotContain("BlurGhostSuppression", roundTrip);
        Assert.DoesNotContain("BlurSampling", roundTrip);
        Assert.Contains("\"BlurEnabled\":true", roundTrip);
    }

    [Fact]
    public void FreeSummariesOmitAdvancedControlsAndKeepDiagnosticDetailsSeparate()
    {
        var blur = new MotionBlurSettings(1, 50, 80, 2, 21, 73, 2);
        Assert.Equal("高质量 RIFE，模糊率 50%，融合效果 80%，前后双向", blur.BasicDescription);
        Assert.Contains("静态保护 21%", blur.ToString());
        Assert.Contains("重影抑制 73%", blur.ToString());
        Assert.Contains("精细", blur.ToString());
        Assert.Contains("运动模糊 {d.GetBlurOptions().BasicDescription}", VideoCode);
        Assert.Contains("运动模糊 {snap.Blur.BasicDescription}", VideoCode);
    }

    [Fact]
    public void PreflightPreviewAndBatchUseResolvedSnapshotAndActualTiming()
    {
        string code = VideoCode;
        int probe = code.IndexOf("await EngineService.EnsureAnime4kProbeAsync(", StringComparison.Ordinal);
        int resolved = code.IndexOf("snap = snap with { Model = model, Anime4k1x = anime4k1x", StringComparison.Ordinal);
        int diag = code.IndexOf("await ShowPreflightDiagAsync(items,", StringComparison.Ordinal);
        Assert.True(probe > 0 && resolved > probe && diag > resolved);
        Assert.Contains("return VideoService.PlanMemoryRoute(", code);
        Assert.Contains("bool expectStream = snap.ExpectStream(", code);
        Assert.Contains("VideoBatchTiming.HistoryKey(perfConfig, expectStream)", code);
        Assert.Contains("snap.ExpectStream(w, h, gpuId, fastNow, _backupEngineApproved)", code);
        Assert.Contains("MotionBlurRouting.RecordedHistoryKey(perfConfig, timings, okCount) is { } perfKey", code);
        Assert.Contains("PerfMemory.Record(perfKey, processSeconds", code);
        Assert.DoesNotContain("== expectStream", code);

        var calls = code.Split("VideoService.EstimateProcessSeconds(").Skip(1)
            .Select(s => s[..s.IndexOf(';')]).ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Contains("upOn, snap.EngineScale, snap.Engine", calls[0]);
        Assert.Contains("snap.VideoDenoise, snap.PostFx, SafeRender.FreeRamGB, historyKey: perfKey", calls[0]);
        Assert.Contains("double outMult = upOn ? snap.EngineScale : 1.0;", code);
        Assert.All(calls, call =>
        {
            Assert.Contains("snap.PostFx", call);
            Assert.Contains("historyKey:", call);
            Assert.Contains("blur: snap.Blur", call);
            Assert.Contains("blurOutputScale: snap.BlurOutputScale", call);
            Assert.Contains("blurTargetFps: targetFps", call);
        });
        Assert.All(calls.Skip(1), call => Assert.Contains("vdenoiseNow, snap.PostFx, SafeRender.FreeRamGB, historyKey: EstimateKey(", call));
    }

    [Fact]
    public void FallbackRecordsTheFileKeyAndMixedOrIncompleteBatchesStayOutOfHistory()
    {
        var timings = new VideoBatchTiming();
        timings.Add(new VideoRenderTiming(false, 2, 250, 1920, 1080));
        Assert.Equal("config", MotionBlurRouting.RecordedHistoryKey("config", timings, 1));
        Assert.Null(MotionBlurRouting.RecordedHistoryKey("config", timings, 2));
        timings.Add(new VideoRenderTiming(true, 20, 100, 1920, 1080));
        Assert.Null(MotionBlurRouting.RecordedHistoryKey("config", timings, 2));
        var streamed = new VideoBatchTiming();
        streamed.Add(new VideoRenderTiming(true, 20, 100, 1920, 1080));
        Assert.Equal("stream|config", MotionBlurRouting.RecordedHistoryKey("config", streamed, 1));
    }

    [MotionAppFact]
    public void ResolvedSnapshotUsesShaderOrFallbackScaleAndSeparatesPostFxDenoiseAndBlurCosts()
    {
        // 仅实例化快照，不需要创建窗口或启用硬件。用实际 PerfMemory 指纹验证诊断与记账输入。
        var type = MotionAppFactAttribute.App.GetType("ALHPro.Views.VideoView+VideoRunSnapshot", true)!;
        object snapshot = Activator.CreateInstance(type, nonPublic: true)!;
        void Set(string name, object value) => type.GetProperty(name)!.SetValue(snapshot, value);
        string Config() => (string)type.GetProperty("PerfConfig")!.GetValue(snapshot)!;
        bool Streams() => (bool)type.GetMethod("ExpectStream")!.Invoke(snapshot, [1920, 1080, 0, false, false])!;

        Set("Up", true);
        Set("Scale", 1);
        Set("Anime4k1x", true);
        Set("Shrink1xScale", 2d);
        Set("VideoDenoise", 2);
        Set("PostDetail", 20);
        Assert.False(Streams());
        string disabled = Config();
        Assert.Contains("|s1|", disabled);
        Assert.EndsWith("|n2|pTrue", disabled);
        Set("Blur", new MotionBlurSettings(1, 0, 80, 2));
        Assert.Equal(disabled, Config());
        Set("Blur", new MotionBlurSettings(0, 80, 80, 2));
        Assert.Contains("|mbalh-", Config());
        Assert.DoesNotContain("|out", Config());
        Set("Anime4k1x", false);
        Set("UpscaleShrink1x", true);
        Assert.False(Streams());
        Assert.Contains("|s2|", Config());
        Assert.Contains("|out1|mbalh-", Config());
        Set("UpscaleShrink1x", false);
        Set("Scale", 2);
        Set("Blur", new MotionBlurSettings(1, 80, 80, 2, 0, 0, 2));
        Assert.False(Streams());
        Assert.Contains("|mbrife-2-2|spFalse|gsFalse", Config());
        Assert.DoesNotContain("|out", Config());
    }
}
