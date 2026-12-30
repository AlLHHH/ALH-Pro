using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>视频页「开始处理」前的超分选择精确校验回归测试。
/// 判据对照真实视频分发:
///   · Real-ESRGAN animevideov3:当前目标倍率按 EngineScalePolicy 落到 x2/x3/x4 的一套权重;
///   · 其余 Real-ESRGAN 模型：始终原生 4x，查裸模型名的 param+bin；
///   · Real-CUGAN:按当前选中档位与 EngineScalePolicy.Decide 精确查 models-se up{scale}x-{档位权重}；
///   · 缺程序与缺权重分别给 ≤40 字短提示；无关引擎/模型/其它倍率/ONNX 缺失不拦，ONNX 也不当作放行条件；
///   · Anime4K 着色器项与 1x 缩回默认模型不要求 ncnn 权重。</summary>
public class VideoUpscaleSelectionCheckTests
{
    private static readonly string[] RealEsrganModels =
    {
        "realesr-animevideov3",
        "realesrgan-x4plus-anime",
        "realesrgan-x4plus",
        "realesr-general-x4v3",
        "realesr-general-wdn-x4v3",
    };

    private static readonly string[] CuganTags = RealCugan.Tags.Select(t => t.Tag).ToArray();

    private static UpscaleComponentInputs Input(
        bool esrganExe = false, IEnumerable<string>? esrganFiles = null,
        bool cuganExe = false, IEnumerable<string>? cuganFiles = null,
        bool onnx = false)
    {
        var re = new HashSet<string>(esrganFiles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var rc = new HashSet<string>(cuganFiles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        return new UpscaleComponentInputs
        {
            RealEsrganExePresent = esrganExe,
            RealEsrganModels = RealEsrganModels,
            RealEsrganFileExists = rel => re.Contains(rel),
            RealCuganExePresent = cuganExe,
            RealCuganTags = CuganTags,
            RealCuganFileExists = rel => rc.Contains(rel),
            RealEsrganOnnxX4PlusPresent = onnx,
            RealEsrganOnnxAnimeVideoPresent = onnx,
            RealEsrganOnnxWdnPresent = onnx,
        };
    }

    private static UpscaleSelectionResult Check(
        bool esrganExe, IEnumerable<string>? esrganFiles,
        bool cuganExe, IEnumerable<string>? cuganFiles,
        string engine, string? model, double scale, bool onnx = false)
        => UpscaleComponentAvailability.CheckVideoUpscaleSelection(
            Input(esrganExe, esrganFiles, cuganExe, cuganFiles, onnx), engine, model, scale);

    private static string[] Pair(string dir, string stem) => new[]
    {
        $"{dir}/{stem}.param",
        $"{dir}/{stem}.bin",
    };

    private static IEnumerable<string> CuganFilePairs(string tag, params int[] scales)
    {
        string dir = RealCugan.ModelDir(tag);
        string weight = RealCugan.Noise(tag) switch
        {
            -1 => "conservative",
            0 => "no-denoise",
            3 => "denoise3x",
            _ => throw new InvalidOperationException("unexpected tag: " + tag),
        };
        return scales.SelectMany(s => Pair(dir, $"up{s}x-{weight}"));
    }

    [Fact]
    public void Real_esrgan_animevideov3_checks_only_the_selected_scale_pair()
    {
        var only2x = Pair("models", "realesr-animevideov3-x2");

        var at2 = Check(true, only2x, false, null, "realesrgan", "realesr-animevideov3", 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, at2.Status);
        Assert.Equal(2, at2.EngineScale);
        Assert.Equal("realesr-animevideov3-x2", at2.WeightStem);

        // 1x 档缩回按 animevideov3 的原生 2x 权重,不是 x1。
        var at1 = Check(true, only2x, false, null, "realesrgan", "realesr-animevideov3", 1.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, at1.Status);
        Assert.Equal(2, at1.EngineScale);
        Assert.Equal("realesr-animevideov3-x2", at1.WeightStem);

        var at3Missing = Check(true, only2x, false, null, "realesrgan", "realesr-animevideov3", 3.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, at3Missing.Status);
        Assert.Equal(3, at3Missing.EngineScale);
        Assert.Equal("realesr-animevideov3-x3", at3Missing.WeightStem);

        var with3x = only2x.Concat(Pair("models", "realesr-animevideov3-x3"));
        Assert.Equal(UpscaleSelectionStatus.Ready, Check(
            true, with3x, false, null, "realesrgan", "realesr-animevideov3", 3.0).Status);

        var at4Missing = Check(true, with3x, false, null, "realesrgan", "realesr-animevideov3", 4.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, at4Missing.Status);
        Assert.Equal(4, at4Missing.EngineScale);
        Assert.Equal("realesr-animevideov3-x4", at4Missing.WeightStem);

        var allScales = with3x.Concat(Pair("models", "realesr-animevideov3-x4"));
        Assert.Equal(UpscaleSelectionStatus.Ready, Check(
            true, allScales, false, null, "realesrgan", "realesr-animevideov3", 4.0).Status);
    }

    [Theory]
    [InlineData("realesrgan-x4plus")]
    [InlineData("realesrgan-x4plus-anime")]
    [InlineData("realesr-general-x4v3")]
    [InlineData("realesr-general-wdn-x4v3")]
    public void Real_esrgan_x4_only_models_always_use_native_4x_weights(string model)
    {
        var files = Pair("models", model);
        foreach (double selectedScale in new[] { 1.0, 2.0, 3.0, 4.0 })
        {
            var r = Check(true, files, false, null, "realesrgan", model, selectedScale);
            Assert.Equal(UpscaleSelectionStatus.Ready, r.Status);
            Assert.Equal(4, r.EngineScale);
            Assert.Equal(model, r.WeightStem);
        }

        // 少了 x4-compatible 裸模型权重(即使误放了别的倍率后缀)不能顶替。
        var wrong = Check(true, Pair("models", model + "-x2"), false, null, "realesrgan", model, 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, wrong.Status);
    }

    [Fact]
    public void Selected_realcugan_uses_tag_and_scale_decision_for_its_weight_pair()
    {
        var only2xConservative = CuganFilePairs("models-se:-1", 2);

        var at1 = Check(false, null, true, only2xConservative, "realcugan", "models-se:-1", 1.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, at1.Status);
        Assert.Equal(2, at1.EngineScale);
        Assert.Equal("up2x-conservative", at1.WeightStem);

        var at2 = Check(false, null, true, only2xConservative, "realcugan", "models-se:-1", 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, at2.Status);
        Assert.Equal(2, at2.EngineScale);

        var at3Missing = Check(false, null, true, only2xConservative, "realcugan", "models-se:-1", 3.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, at3Missing.Status);
        Assert.Equal(3, at3Missing.EngineScale);
        Assert.Equal("up3x-conservative", at3Missing.WeightStem);

        var at4Missing = Check(false, null, true, only2xConservative, "realcugan", "models-se:-1", 4.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, at4Missing.Status);
        Assert.Equal(4, at4Missing.EngineScale);
        Assert.Equal("up4x-conservative", at4Missing.WeightStem);

        // 选了另一档位时不能用 conservative 的权重凑数(即使该倍率相同)。
        var otherTag = Check(false, null, true, only2xConservative, "realcugan", "models-se:0", 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, otherTag.Status);
        Assert.Equal("up2x-no-denoise", otherTag.WeightStem);
    }

    [Fact]
    public void Missing_selected_engine_reports_engine_missing_for_both_engines()
    {
        var esrgan = Check(false, Pair("models", "realesrgan-x4plus"), false, null,
            "realesrgan", "realesrgan-x4plus", 2.0);
        Assert.Equal(UpscaleSelectionStatus.EngineMissing, esrgan.Status);

        var cugan = Check(false, null, false, CuganFilePairs("models-se:-1", 2),
            "realcugan", "models-se:-1", 2.0);
        Assert.Equal(UpscaleSelectionStatus.EngineMissing, cugan.Status);
    }

    [Fact]
    public void Missing_or_mismatched_param_bin_blocks_the_current_scale()
    {
        var paramOnly = Check(true, new[] { "models/realesr-animevideov3-x2.param" }, false, null,
            "realesrgan", "realesr-animevideov3", 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, paramOnly.Status);

        var binOnly = Check(true, new[] { "models/realesr-animevideov3-x2.bin" }, false, null,
            "realesrgan", "realesr-animevideov3", 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, binOnly.Status);

        // param/bin 来自不同倍率
        var mixedScale = Check(true, new[]
        {
            "models/realesr-animevideov3-x2.param",
            "models/realesr-animevideov3-x3.bin",
        }, false, null, "realesrgan", "realesr-animevideov3", 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, mixedScale.Status);

        // param/bin 来自不同模型
        var mixedModels = Check(true, new[]
        {
            "models/realesrgan-x4plus.param",
            "models/realesrgan-x4plus-anime.bin",
        }, false, null, "realesrgan", "realesrgan-x4plus", 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, mixedModels.Status);

        // Real-CUGAN 不同降噪档的 param/bin 也不能凑对
        var mixedCugan = Check(false, null, true, new[]
        {
            "models-se/up2x-conservative.param",
            "models-se/up2x-denoise3x.bin",
        }, "realcugan", "models-se:-1", 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, mixedCugan.Status);
    }

    [Fact]
    public void Unrelated_missing_components_do_not_block_the_current_selection()
    {
        // 选 Real-ESRGAN:Real-CUGAN 引擎/权重完全没有,不拦。
        var esrganSelected = Check(true, Pair("models", "realesrgan-x4plus"), false, null,
            "realesrgan", "realesrgan-x4plus", 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, esrganSelected.Status);

        // 选 Real-CUGAN:Real-ESRGAN 引擎/权重完全没有,不拦。
        var cuganSelected = Check(false, null, true, CuganFilePairs("models-se:0", 2),
            "realcugan", "models-se:0", 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, cuganSelected.Status);

        // 其它模型/其它倍率的权重缺失与当前选择无关。
        var onlyCurrentScale = Check(true, Pair("models", "realesr-animevideov3-x2"), false, null,
            "realesrgan", "realesr-animevideov3", 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, onlyCurrentScale.Status);

        var onlyCurrentTagScale = Check(false, null, true, CuganFilePairs("models-se:-1", 2),
            "realcugan", "models-se:-1", 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, onlyCurrentTagScale.Status);
    }

    [Fact]
    public void Backup_onnx_cannot_bypass_missing_ncnn_program_or_weights()
    {
        var missingWeights = Check(true, Array.Empty<string>(), false, null,
            "realesrgan", "realesr-animevideov3", 2.0, onnx: true);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, missingWeights.Status);

        var missingExe = Check(false, Pair("models", "realesrgan-x4plus"), false, null,
            "realesrgan", "realesrgan-x4plus", 2.0, onnx: true);
        Assert.Equal(UpscaleSelectionStatus.EngineMissing, missingExe.Status);

        var missingCuganWeights = Check(false, null, true, Array.Empty<string>(),
            "realcugan", "models-se:-1", 2.0, onnx: true);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, missingCuganWeights.Status);

        // 没有 ONNX 备份时,完整 ncnn 权重照样通过。
        var noOnnx = Check(true, Pair("models", "realesrgan-x4plus"), false, null,
            "realesrgan", "realesrgan-x4plus", 2.0, onnx: false);
        Assert.Equal(UpscaleSelectionStatus.Ready, noOnnx.Status);
    }

    [Fact]
    public void Anime4k_shader_entry_does_not_require_esrgan_exe_or_weights()
    {
        // 1x 默认 Anime4K 着色器项成功路径只用 ffmpeg libplacebo:没有 exe/权重也不拦。
        var anime4kWithExe = Check(true, Array.Empty<string>(), false, null, "realesrgan", "anime4k", 1.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, anime4kWithExe.Status);

        var anime4kWithoutExe = Check(false, Array.Empty<string>(), false, null,
            "realesrgan", "anime4k", 1.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, anime4kWithoutExe.Status);

        var anime4kWithoutExeOrWeights = Check(false, null, false, null,
            "realesrgan", "anime4k", 1.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, anime4kWithoutExeOrWeights.Status);
    }

    [Fact]
    public void Anime4k_fallback_to_animevideov3_2x_requires_exe_and_x2_pair()
    {
        // 回退条件齐全:Real-ESRGAN exe + realesr-animevideov3-x2 param/bin 成对存在 ⇒ 放行。
        var ready = Check(true, Pair("models", "realesr-animevideov3-x2"), false, null,
            "realesrgan", Upscale1x.RealEngineModel, 2.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, ready.Status);
        Assert.Equal(2, ready.EngineScale);
        Assert.Equal("realesr-animevideov3-x2", ready.WeightStem);

        // 缺 x2 权重(仅有别的模型/倍率权重)⇒ 拦下并给短提示。
        var missingWeights = Check(true, Pair("models", "realesrgan-x4plus"), false, null,
            "realesrgan", Upscale1x.RealEngineModel, 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, missingWeights.Status);
        Assert.Equal(2, missingWeights.EngineScale);
        Assert.Equal("realesr-animevideov3-x2", missingWeights.WeightStem);
        string? weightMsg = UpscaleComponentAvailability.FormatVideoSelectionMessage("realesrgan", missingWeights);
        Assert.NotNull(weightMsg);
        Assert.True(weightMsg!.Length <= 40, $"回退缺权重提示超过 40 字({weightMsg.Length}):{weightMsg}");
        Assert.Contains("2x", weightMsg);
        Assert.Contains("权重", weightMsg);

        // 缺 param/bin 任意一项(不成对)同样拦下。
        var paramOnly = Check(true, new[] { "models/realesr-animevideov3-x2.param" }, false, null,
            "realesrgan", Upscale1x.RealEngineModel, 2.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, paramOnly.Status);

        // 缺 Real-ESRGAN exe ⇒ 即使 x2 权重齐全也拦下并给程序缺失短提示。
        var missingExe = Check(false, Pair("models", "realesr-animevideov3-x2"), false, null,
            "realesrgan", Upscale1x.RealEngineModel, 2.0);
        Assert.Equal(UpscaleSelectionStatus.EngineMissing, missingExe.Status);
        string? exeMsg = UpscaleComponentAvailability.FormatVideoSelectionMessage("realesrgan", missingExe);
        Assert.NotNull(exeMsg);
        Assert.True(exeMsg!.Length <= 40, $"回退缺程序提示超过 40 字({exeMsg.Length}):{exeMsg}");
        Assert.Contains("引擎", exeMsg);
    }

    [Fact]
    public void Legacy_real1x_tag_still_uses_official_animevideov3_2x_weights()
    {
        // 老存档的现实 1x Tag 仍按官方 animevideov3 的 2x 权重核对(与主流程替换一致)。
        var legacyWith2x = Check(true, Pair("models", "realesr-animevideov3-x2"), false, null,
            "realesrgan", Upscale1x.RealTag, 1.0);
        Assert.Equal(UpscaleSelectionStatus.Ready, legacyWith2x.Status);
        Assert.Equal("realesr-animevideov3-x2", legacyWith2x.WeightStem);

        var legacyWithout2x = Check(true, Pair("models", "realesrgan-x4plus"), false, null,
            "realesrgan", Upscale1x.RealTag, 1.0);
        Assert.Equal(UpscaleSelectionStatus.WeightsMissing, legacyWithout2x.Status);
        Assert.Equal("realesr-animevideov3-x2", legacyWithout2x.WeightStem);
    }

    [Fact]
    public void Missing_engine_and_missing_weights_give_distinct_short_prompts()
    {
        foreach (string engine in new[] { "realesrgan", RealCugan.EngineName })
        {
            string label = engine == "realesrgan" ? "Real-ESRGAN" : "Real-CUGAN";

            var engineMissing = Check(false, null, false, null, engine,
                engine == "realesrgan" ? "realesr-animevideov3" : "models-se:-1", 2.0);
            Assert.Equal(UpscaleSelectionStatus.EngineMissing, engineMissing.Status);
            string? engineMsg = UpscaleComponentAvailability.FormatVideoSelectionMessage(engine, engineMissing);
            Assert.NotNull(engineMsg);
            Assert.True(engineMsg!.Length <= 40, $"{engine} 缺程序提示超过 40 字({engineMsg.Length}):{engineMsg}");
            Assert.Contains(label, engineMsg);
            Assert.Contains("引擎", engineMsg);
            Assert.DoesNotContain("权重", engineMsg);

            var weightsMissing = Check(true, Array.Empty<string>(), true, Array.Empty<string>(),
                engine, engine == "realesrgan" ? "realesr-animevideov3" : "models-se:-1", 2.0);
            Assert.Equal(UpscaleSelectionStatus.WeightsMissing, weightsMissing.Status);
            string? weightMsg = UpscaleComponentAvailability.FormatVideoSelectionMessage(engine, weightsMissing);
            Assert.NotNull(weightMsg);
            Assert.True(weightMsg!.Length <= 40, $"{engine} 缺权重提示超过 40 字({weightMsg.Length}):{weightMsg}");
            Assert.Contains(label, weightMsg);
            Assert.Contains("2x", weightMsg);
            Assert.Contains("权重", weightMsg);
            Assert.NotEqual(engineMsg, weightMsg);
        }

        Assert.Null(UpscaleComponentAvailability.FormatVideoSelectionMessage(
            "realesrgan", new UpscaleSelectionResult(UpscaleSelectionStatus.Ready, 2, "realesr-animevideov3-x2")));
    }

    [Fact]
    public void Video_start_gate_wires_the_exact_selection_check_and_keeps_other_checks_separate()
    {
        string video = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        string device = ReadRepoFile("ImgUpscalerUI", "DeviceUpscaleAvailability.cs");

        Assert.Contains("internal static AlhPro.Core.UpscaleSelectionResult CheckVideoUpscaleSelection(", device);
        Assert.Contains("AlhPro.Core.UpscaleComponentAvailability.CheckVideoUpscaleSelection(", device);
        Assert.Contains("EngineService.FindRealESRGAN()", device);
        Assert.Contains("EngineService.FindRealCugan()", device);

        int gateAt = video.IndexOf(
            "DeviceUpscaleAvailability.CheckVideoUpscaleSelection(selEngine, selModel, targetScale)",
            StringComparison.Ordinal);
        Assert.True(gateAt > 0);
        int start = Math.Max(0, gateAt - 2200);
        int length = Math.Min(video.Length - start, 4200);
        string around = video.Substring(start, length);

        int snapAt = video.IndexOf("private VideoRunSnapshot CaptureRunSnapshot(", StringComparison.Ordinal);
        Assert.True(snapAt > 0);
        string snapBlock = video.Substring(snapAt, Math.Min(2600, video.Length - snapAt));
        Assert.Contains("VideoRealcuganModelCombo", snapBlock);
        Assert.Contains("VideoEsrganModelCombo", snapBlock);
        Assert.Contains("scaleIdx switch { 1 => 2, 2 => 3, 3 => 4, _ => 1 }", snapBlock);

        Assert.Contains("if (up)", around);
        Assert.Contains("string selEngine = snap.Engine;", around);
        Assert.Contains("string selModel = snap.Model;", around);
        Assert.Contains("double targetScale = snap.Scale;", around);
        Assert.Contains("FormatVideoSelectionMessage(selEngine, selCheck)", around);
        Assert.Contains("ShowPauseHintAsync(selIssue)", around);
        Assert.Contains("if (interp && VideoService.RifePath is null)", around);
        Assert.Contains("if (VideoService.FfmpegPath is null)", around);
        Assert.DoesNotContain("EsrganOnnxService", around);
        Assert.DoesNotContain("FindWaifu2x", around);

        // Anime4K 着色器失败回退到 animevideov3 2x 前,必须用同一套判定核对 exe + x2 权重并可在不满足时停下。
        int fallbackCheckAt = video.IndexOf(
            "var fallbackCheck = DeviceUpscaleAvailability.CheckVideoUpscaleSelection(",
            StringComparison.Ordinal);
        Assert.True(fallbackCheckAt > gateAt);
        int fallbackModelAt = video.IndexOf(
            "model = AlhPro.Core.Upscale1x.RealEngineModel;", fallbackCheckAt, StringComparison.Ordinal);
        Assert.True(fallbackModelAt > fallbackCheckAt);
        string fallbackBlock = video.Substring(fallbackCheckAt, fallbackModelAt - fallbackCheckAt);
        Assert.Contains("\"realesrgan\"", fallbackBlock);
        Assert.Contains("AlhPro.Core.Upscale1x.RealEngineModel", fallbackBlock);
        Assert.Contains("2.0", fallbackBlock);
        Assert.Contains("FormatVideoSelectionMessage(", fallbackBlock);
        Assert.Contains("ShowPauseHintAsync(fallbackIssue)", fallbackBlock);
        Assert.Contains("return;", fallbackBlock);
        Assert.DoesNotContain("EsrganOnnxService", fallbackBlock);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }
}
