using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>免费版超分组件可用性(图片照片 / 图片动漫 / 视频超分)的实质行为测试。
/// 判据必须对照真实页面与引擎分发:
///   · 图片照片 = Real-ESRGAN(单图固定按 4x 跑;备用 ONNX 只在引擎存在时的回退分支生效);
///   · 图片动漫 = Real-CUGAN(只有 ncnn、没有 ONNX;models-se 三档都需 2x/3x/4x 完整配对);
///   · 视频超分 = Real-ESRGAN 或 Real-CUGAN(不含 ffmpeg,由主控另行 `ff && Video`);
///   · waifu2x 已不在视频页、图片动漫也已改用 Real-CUGAN,只剩可选预处理降噪 ⇒ 不能单独让任何路线可用;
///   · 不同模型的 param/bin 不能互相凑数,不相关引擎/目录/未登记模型名不算。</summary>
public class UpscaleComponentAvailabilityTests
{
    private static readonly string[] EsrganModels =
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
        bool onnxX4Plus = false, bool onnxAnimeVideo = false, bool onnxWdn = false,
        bool waifu2xExe = false, bool waifu2xOnnx = false)
    {
        var re = new HashSet<string>(esrganFiles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var rc = new HashSet<string>(cuganFiles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        return new UpscaleComponentInputs
        {
            RealEsrganExePresent = esrganExe,
            RealEsrganModels = EsrganModels,
            RealEsrganFileExists = rel => re.Contains(rel),
            RealCuganExePresent = cuganExe,
            RealCuganTags = CuganTags,
            RealCuganFileExists = rel => rc.Contains(rel),
            RealEsrganOnnxX4PlusPresent = onnxX4Plus,
            RealEsrganOnnxAnimeVideoPresent = onnxAnimeVideo,
            RealEsrganOnnxWdnPresent = onnxWdn,
            Waifu2xExePresent = waifu2xExe,
            Waifu2xOnnxPresent = waifu2xOnnx,
        };
    }

    private static RealCuganSelectionResult CheckCuganSelection(
        bool cuganExe, IEnumerable<string>? cuganFiles, string? tag, double targetScale)
        => UpscaleComponentAvailability.CheckRealCuganSelection(
            Input(cuganExe: cuganExe, cuganFiles: cuganFiles), tag, targetScale);

    private static string[] Pair(string dir, string stem) => new[]
    {
        $"{dir}/{stem}.param",
        $"{dir}/{stem}.bin",
    };

    private static IEnumerable<string> RealEsrganModelFiles(string model)
    {
        string dir = EsrganModelDir.For(model).Replace('\\', '/');
        if (model.Contains("animevideov3", StringComparison.OrdinalIgnoreCase))
            return new[] { "x2", "x3", "x4" }.SelectMany(s => Pair(dir, model + "-" + s));
        return Pair(dir, model);
    }

    private static IEnumerable<string> RealEsrganParamOnlyFiles(string model)
    {
        string dir = EsrganModelDir.For(model).Replace('\\', '/');
        if (model.Contains("animevideov3", StringComparison.OrdinalIgnoreCase))
            return new[] { $"{dir}/{model}-x2.param", $"{dir}/{model}-x3.param", $"{dir}/{model}-x4.param" };
        return new[] { $"{dir}/{model}.param" };
    }

    private static IEnumerable<string> AllRealEsrganFiles()
        => EsrganModels.SelectMany(RealEsrganModelFiles);

    private static string CuganWeightName(string tag) => RealCugan.Noise(tag) switch
    {
        -1 => "conservative",
        0 => "no-denoise",
        3 => "denoise3x",
        _ => throw new InvalidOperationException("unexpected tag: " + tag),
    };

    private static IEnumerable<string> RealCuganTagFiles(string tag)
    {
        string dir = RealCugan.ModelDir(tag);
        string weight = CuganWeightName(tag);
        return new[] { 2, 3, 4 }.SelectMany(s => Pair(dir, $"up{s}x-{weight}"));
    }

    private static IEnumerable<string> AllRealCuganFiles()
        => CuganTags.SelectMany(RealCuganTagFiles);

    [Fact]
    public void Only_waifu2x_never_reports_any_upscale_route()
    {
        var availability = UpscaleComponentAvailability.Evaluate(
            Input(waifu2xExe: true, waifu2xOnnx: true));
        Assert.Equal(new UpscaleAvailability(false, false, false), availability);
    }

    [Fact]
    public void Only_realcugan_makes_anime_and_video_available_but_not_photo()
    {
        var availability = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: true, cuganFiles: RealCuganTagFiles(CuganTags[0])));
        Assert.Equal(new UpscaleAvailability(false, true, true), availability);
    }

    [Fact]
    public void Only_real_esrgan_makes_photo_and_video_available_but_not_anime()
    {
        var availability = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, esrganFiles: Pair("models", "realesrgan-x4plus")));
        Assert.Equal(new UpscaleAvailability(true, false, true), availability);
    }

    [Fact]
    public void Real_esrgan_animevideov3_requires_x4_for_photo_and_all_scales_for_video()
    {
        var x4Only = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: Pair("models", "realesr-animevideov3-x4")));
        // 图片单图固定 -s 4 只吃 x4 权重;视频还缺 x2/x3 档,默认 2x/3x 会静默出无效画面。
        Assert.Equal(new UpscaleAvailability(true, false, false), x4Only);

        var x2AndX3 = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: Pair("models", "realesr-animevideov3-x2")
                .Concat(Pair("models", "realesr-animevideov3-x3"))));
        // 照片单图固定按 -s 4 跑(没有 x4 权重会静默出无效画面);视频也缺 x4 档权重。
        Assert.Equal(new UpscaleAvailability(false, false, false), x2AndX3);

        var allScales = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: Pair("models", "realesr-animevideov3-x2")
                .Concat(Pair("models", "realesr-animevideov3-x3"))
                .Concat(Pair("models", "realesr-animevideov3-x4"))));
        Assert.Equal(new UpscaleAvailability(true, false, true), allScales);
    }

    [Fact]
    public void Backup_onnx_alone_is_blocked_by_the_engine_gate()
    {
        var availability = UpscaleComponentAvailability.Evaluate(
            Input(onnxX4Plus: true, onnxAnimeVideo: true, onnxWdn: true));
        Assert.Equal(new UpscaleAvailability(false, false, false), availability);
    }

    [Fact]
    public void Backup_onnx_with_real_esrgan_engine_enables_photo_and_video_but_never_anime()
    {
        var x4plusOnly = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, onnxX4Plus: true));
        Assert.Equal(new UpscaleAvailability(true, false, true), x4plusOnly);

        var animeOnly = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, onnxAnimeVideo: true));
        // 图片页备用分支以 FindModel()(通用 x4plus)为门;视频页选定动漫模型可走动漫 ONNX。
        Assert.Equal(new UpscaleAvailability(false, false, true), animeOnly);

        var wdnOnly = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, onnxWdn: true));
        Assert.Equal(new UpscaleAvailability(false, false, true), wdnOnly);

        var withCuganExeButNoWeights = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, cuganExe: true, onnxX4Plus: true));
        Assert.Equal(new UpscaleAvailability(true, false, true), withCuganExeButNoWeights);
    }

    [Fact]
    public void Missing_executable_disables_route_even_when_weights_exist()
    {
        var esrgan = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: false, esrganFiles: AllRealEsrganFiles()));
        Assert.Equal(new UpscaleAvailability(false, false, false), esrgan);

        var cugan = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: false, cuganFiles: AllRealCuganFiles()));
        Assert.Equal(new UpscaleAvailability(false, false, false), cugan);
    }

    [Fact]
    public void Missing_required_pair_or_mismatched_models_do_not_count_as_complete()
    {
        // 只有 .param 没有同名 .bin
        var paramsOnly = EsrganModels.SelectMany(RealEsrganParamOnlyFiles);
        var missingBin = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, esrganFiles: paramsOnly));
        Assert.False(missingBin.Photo);
        Assert.False(missingBin.Video);

        // 不同模型的 param 与 bin 不能凑成一套
        var mixedModels = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: new[] { "models/realesrgan-x4plus.param", "models/realesrgan-x4plus-anime.bin" }));
        Assert.False(mixedModels.Photo);
        Assert.False(mixedModels.Video);

        // 放在不支持/未登记的模型名上不算
        var unsupportedModel = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: Pair("models", "realesrgan-x2-debug")));
        Assert.False(unsupportedModel.Photo);
        Assert.False(unsupportedModel.Video);

        // 不同目录拆开也不配对
        var splitDirs = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: new[] { "models/realesrgan-x4plus.param", "models/alhpro/realesrgan-x4plus.bin" }));
        Assert.False(splitDirs.Photo);
        Assert.False(splitDirs.Video);
    }

    [Fact]
    public void Realcugan_requires_all_supported_scales_with_matching_param_and_bin()
    {
        var partial = RealCuganTagFiles("models-se:-1")
            .Where(f => !f.EndsWith("up4x-conservative.bin", StringComparison.OrdinalIgnoreCase));
        var missingOneBin = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: true, cuganFiles: partial));
        Assert.Equal(new UpscaleAvailability(false, false, false), missingOneBin);

        var mixedStems = Pair("models-se", "up2x-conservative")
            .Concat(Pair("models-se", "up3x-conservative"))
            .Concat(new[] { "models-se/up4x-conservative.param", "models-se/up4x-denoise3x.bin" });
        var mismatch = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: true, cuganFiles: mixedStems));
        Assert.Equal(new UpscaleAvailability(false, false, false), mismatch);

        var completeOneTag = RealCuganTagFiles("models-se:3");
        var ok = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: true, cuganFiles: completeOneTag));
        Assert.Equal(new UpscaleAvailability(false, true, true), ok);

        var missingOptionalTag = AllRealCuganFiles()
            .Where(f => !f.Contains("conservative", StringComparison.OrdinalIgnoreCase));
        var otherTagStillComplete = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: true, cuganFiles: missingOptionalTag));
        Assert.True(otherTagStillComplete.Anime);
    }

    [Fact]
    public void Unrelated_engine_files_do_not_satisfy_real_esrgan_or_realcugan_routes()
    {
        var cuganFilesInEsrgan = UpscaleComponentAvailability.Evaluate(
            Input(esrganExe: true, esrganFiles: AllRealCuganFiles()));
        Assert.Equal(new UpscaleAvailability(false, false, false), cuganFilesInEsrgan);

        var esrganFilesInCugan = UpscaleComponentAvailability.Evaluate(
            Input(cuganExe: true, cuganFiles: AllRealEsrganFiles()));
        Assert.Equal(new UpscaleAvailability(false, false, false), esrganFilesInCugan);

        var waifuFilesInEsrgan = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true,
            esrganFiles: Pair("models-cunet", "scale2.0x_model"),
            waifu2xExe: true, waifu2xOnnx: true));
        Assert.Equal(new UpscaleAvailability(false, false, false), waifuFilesInEsrgan);
    }

    [Fact]
    public void Selected_realcugan_checks_the_chosen_tag_not_any_other_available_tag()
    {
        var onlyConservative = RealCuganTagFiles("models-se:-1");
        var selectedNoDenoise = CheckCuganSelection(true, onlyConservative, "models-se:0", 2.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, selectedNoDenoise.Status);
        Assert.Equal(2, selectedNoDenoise.EngineScale);
        Assert.Equal("up2x-no-denoise", selectedNoDenoise.WeightStem);

        var selectedConservative = CheckCuganSelection(true, onlyConservative, "models-se:-1", 2.0);
        Assert.Equal(RealCuganSelectionStatus.Ready, selectedConservative.Status);
        Assert.Equal(2, selectedConservative.EngineScale);
        Assert.Equal("up2x-conservative", selectedConservative.WeightStem);
    }

    [Fact]
    public void Selected_realcugan_reuses_the_scale_decision_for_the_pair_it_requires()
    {
        var only2x = Pair("models-se", "up2x-conservative");
        var at1 = CheckCuganSelection(true, only2x, "models-se:-1", 1.0);
        Assert.Equal(RealCuganSelectionStatus.Ready, at1.Status);
        Assert.Equal(EngineScalePolicy.Decide(RealCugan.EngineName, "models-se:-1", 1.0).EngineScale, at1.EngineScale);
        Assert.Equal("up2x-conservative", at1.WeightStem);

        Assert.Equal(RealCuganSelectionStatus.Ready,
            CheckCuganSelection(true, only2x, "models-se:-1", 2.0).Status);

        var at3 = CheckCuganSelection(true, only2x, "models-se:-1", 3.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, at3.Status);
        Assert.Equal(EngineScalePolicy.Decide(RealCugan.EngineName, "models-se:-1", 3.0).EngineScale, at3.EngineScale);
        Assert.Equal("up3x-conservative", at3.WeightStem);

        var with3x = only2x.Concat(Pair("models-se", "up3x-conservative"));
        Assert.Equal(RealCuganSelectionStatus.Ready,
            CheckCuganSelection(true, with3x, "models-se:-1", 3.0).Status);
        var at4 = CheckCuganSelection(true, with3x, "models-se:-1", 4.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, at4.Status);
        Assert.Equal(4, at4.EngineScale);
        Assert.Equal("up4x-conservative", at4.WeightStem);
    }

    [Fact]
    public void Selected_realcugan_reports_missing_program_separately_from_missing_weights()
    {
        var missingEngine = CheckCuganSelection(false, AllRealCuganFiles(), "models-se:-1", 2.0);
        Assert.Equal(RealCuganSelectionStatus.EngineMissing, missingEngine.Status);
        Assert.Equal(2, missingEngine.EngineScale);
    }

    [Fact]
    public void Selected_realcugan_requires_matching_param_and_bin_for_that_tag_and_scale()
    {
        var missingBin = CheckCuganSelection(
            true,
            AllRealCuganFiles().Where(f => !f.EndsWith("up2x-conservative.bin", StringComparison.OrdinalIgnoreCase)),
            "models-se:-1", 2.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, missingBin.Status);
        Assert.Equal("up2x-conservative", missingBin.WeightStem);

        var only3x = Pair("models-se", "up3x-conservative");
        var at2WithOtherScale = CheckCuganSelection(true, only3x, "models-se:-1", 2.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, at2WithOtherScale.Status);

        var mismatched = new[] { "models-se/up2x-conservative.param", "models-se/up2x-denoise3x.bin" };
        var mixed = CheckCuganSelection(true, mismatched, "models-se:-1", 2.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, mixed.Status);

        var unsupportedTag = CheckCuganSelection(true, AllRealCuganFiles(), "models-se:1", 2.0);
        Assert.Equal(RealCuganSelectionStatus.WeightsMissing, unsupportedTag.Status);
    }

    [Fact]
    public void Image_entry_gate_checks_selected_realcugan_and_keeps_photo_branch()
    {
        string up = ReadRepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        string dev = ReadRepoFile("ImgUpscalerUI", "DeviceUpscaleAvailability.cs");

        Assert.DoesNotContain("EngineService.FindWaifu2x()", up);
        Assert.Contains("internal static AlhPro.Core.RealCuganSelectionResult CheckRealCuganSelection(string? tag, double targetScale)", dev);
        Assert.Contains("EngineService.FindRealCugan()", dev);
        Assert.Contains("AlhPro.Core.UpscaleComponentAvailability.CheckRealCuganSelection(inputs, tag, targetScale)", dev);

        int helperAt = up.IndexOf("private async Task<bool> ShowSelectedRealCuganMissingAsync()", StringComparison.Ordinal);
        int regionAt = up.IndexOf("private async void RegionUpscaleAsync(", StringComparison.Ordinal);
        int runAt = up.IndexOf("private async void RunBtn_Click(", StringComparison.Ordinal);
        Assert.True(helperAt > 0 && regionAt > helperAt && runAt > regionAt);
        string helperBody = up.Substring(helperAt, regionAt - helperAt);
        string regionBody = up.Substring(regionAt, runAt - regionAt);
        string runBody = up.Substring(runAt);

        Assert.Contains("AlhPro.Core.RealCugan.Tags", helperBody);
        Assert.Contains("Math.Clamp(ModelCombo.SelectedIndex", helperBody);
        Assert.Contains("EngineScaleOf(ScaleRadios.SelectedIndex)", helperBody);
        Assert.Contains("DeviceUpscaleAvailability.CheckRealCuganSelection(tag, targetScale)", helperBody);
        Assert.Contains("Real-CUGAN 引擎", helperBody);
        Assert.Contains("配套权重", helperBody);
        Assert.Contains("AlhPro.Core.RealCugan.Label(tag)", helperBody);
        Assert.Contains("AlhPro.Core.RealCugan.ModelDir(tag)", helperBody);
        Assert.DoesNotContain("FindWaifu2x", helperBody);
        Assert.DoesNotContain("Onnx", helperBody);

        Assert.Contains("if (isCugan && await ShowSelectedRealCuganMissingAsync()) return;", regionBody);
        Assert.Contains("if (await ShowSelectedRealCuganMissingAsync()) return;", runBody);
        Assert.Contains("EngineService.FindRealESRGAN() is null", runBody);
        Assert.Contains("未找到Real-ESRGAN 引擎", runBody);
    }

    [Fact]
    public void Complete_components_work_without_optional_onnx_or_waifu2x()
    {
        var availability = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true, esrganFiles: AllRealEsrganFiles(),
            cuganExe: true, cuganFiles: AllRealCuganFiles()));
        Assert.Equal(new UpscaleAvailability(true, true, true), availability);
    }

    [Fact]
    public void Complete_components_with_backup_onnx_still_work()
    {
        var availability = UpscaleComponentAvailability.Evaluate(Input(
            esrganExe: true, esrganFiles: AllRealEsrganFiles(),
            cuganExe: true, cuganFiles: AllRealCuganFiles(),
            onnxX4Plus: true, onnxAnimeVideo: true, onnxWdn: true,
            waifu2xExe: true, waifu2xOnnx: true));
        Assert.Equal(new UpscaleAvailability(true, true, true), availability);
    }

    [Fact]
    public void Device_detect_uses_real_engine_and_onnx_finders_not_legacy_loose_checks()
    {
        string src = ReadRepoFile("ImgUpscalerUI", "DeviceUpscaleAvailability.cs");
        Assert.Contains("internal static (bool Photo, bool Anime, bool Video) Detect()", src);
        Assert.Contains("EngineService.FindRealESRGAN()", src);
        Assert.Contains("EngineService.FindRealCugan()", src);
        Assert.Contains("EngineService.PhotoModels", src);
        Assert.Contains("AlhPro.Core.RealCugan.Tags", src);
        Assert.Contains("EsrganOnnxService.FindModel()", src);
        Assert.Contains("EsrganOnnxService.FindAnimeVideoModel()", src);
        Assert.Contains("EsrganOnnxService.FindWdnModel()", src);
        Assert.Contains("AlhPro.Core.UpscaleComponentAvailability.Evaluate(", src);
        Assert.Contains("AlhPro.Core.UpscaleComponentAvailability.CheckRealCuganSelection(", src);
        Assert.DoesNotContain("HasNcnnWeights(", src);
        Assert.DoesNotContain("Process.Start", src);
        Assert.DoesNotContain("HttpClient", src);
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
