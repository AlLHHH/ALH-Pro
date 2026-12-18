using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>2026-12-08 免费版模型列表对齐专业版：
/// 只做“展示 + 专业版引导”，绝不把 Max 独占权重接进免费版推理。
/// 这些契约钉住：新模型都在列表里、都带专业版标识、都走 pro: 占位、免费引擎表不被污染。</summary>
public class ModelListAlignmentTests
{
    private static string RepoFile(params string[] parts)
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

    [Fact]
    public void Video_unified_list_has_all_five_new_pro_models()
    {
        var code = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        foreach (var key in new[]
                 {
                     "4xLSDIRCompactCR3", "4xLSDIRCompactN", "4xLSDIRCompactv2",
                     "4xLSDIRCompact", "4xHFA2k",
                 })
        {
            Assert.Contains($"\"{key}\"", code);
        }
        Assert.Contains("通用 · LSDIR-CR3（快）", code);
        Assert.Contains("通用 · LSDIR-N3（快）", code);
        Assert.Contains("通用 · LSDIR-v2（快）", code);
        Assert.Contains("通用 · LSDIR 原版（快）", code);
        Assert.Contains("动漫 · HFA2k（快）", code);
    }

    [Fact]
    public void Every_pro_item_gets_the_pro_suffix_in_its_accessible_name()
    {
        var gate = RepoFile("ImgUpscalerUI", "ProFeatureGate.cs");
        Assert.Contains("label + \"（专业版）\"", gate);
        Assert.Contains("ALH Pro Max 专业版专属模型", gate);
    }

    [Fact]
    public void Interp_pro_items_have_real_tooltips_and_pro_names()
    {
        var xaml = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        foreach (var tag in new[]
                 {
                     "pro:rife-v4.9", "pro:rife-v4.13-lite", "pro:rife-v4.26-large",
                     "pro:IFRNet_S_GoPro", "pro:ema-vfi",
                 })
        {
            var at = xaml.IndexOf($"Tag=\"{tag}\"", StringComparison.Ordinal);
            Assert.True(at >= 0, $"缺少补帧专业版项 {tag}");
            var line = xaml.Substring(at, Math.Min(900, xaml.Length - at));
            Assert.Contains("（专业版）", line);
            Assert.Contains("效果", line);
            Assert.Contains("ALH Pro Max 专业版专属模型", line);
        }
    }

    [Fact]
    public void Image_unified_list_has_all_pro_models_but_they_stay_placeholders()
    {
        var code = RepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        foreach (var key in new[]
                 {
                     "4xNomos8kSC", "4xLSDIRCompactC3", "4xLSDIRCompactR3",
                     "4xLSDIRCompactCR3", "4xLSDIRCompactN", "4xLSDIRCompactv2",
                     "4xLSDIRCompact", "4xBSRGAN", "4xNomosWebPhotoRealPLKSR",
                     "4xNomosUni_span_multijpg", "4xHFA2k", "4xNomos8kDAT",
                     "4xRealWebPhoto_v4_dat2", "4xNomos8kHAT-L_otf",
                 })
        {
            Assert.Contains($"\"{key}\"", code);
        }

        // 免费版真实引擎表不能被 Max 独占模型污染：Pro 项只存在于 UI 构建里。
        var engine = RepoFile("ImgUpscalerUI", "EngineService.cs");
        Assert.DoesNotContain("4xLSDIRCompactCR3", engine);
        Assert.DoesNotContain("4xHFA2k", engine);
        Assert.DoesNotContain("4xNomos8kDAT", engine);
    }

    [Fact]
    public void Collapsed_model_combos_mirror_the_selected_tooltip()
    {
        var video = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Contains("ModelTooltipMirror.Apply(UnifiedVideoModelCombo)", video);
        var img = RepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        Assert.Contains("ModelTooltipMirror.Apply(UnifiedImageModelCombo)", img);
        var mirror = RepoFile("ImgUpscalerUI", "Views", "ModelTooltipMirror.cs");
        Assert.Contains("SetToolTip(combo", mirror);
    }
}
