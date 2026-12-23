using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>Item 33 六项实机精修的离线契约/逻辑回归测试：
/// 1) 抠图自适应阈值滑块置灰不隐藏；2) 模型下拉标签去 MB；
/// 3) 音频 AI 分离模型下拉与专业版门禁；4) 图片保留透明底专业版占位；
/// 5) 视频 1x 全模型放开与按模型原生倍率缩回；6) 视频左栏排版对齐专业版。</summary>
public class Item33PolishTests
{
    private static XName XNameAttr(string local) => XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + local;

    // ---------- 1) 抠图自适应阈值置灰不隐藏 ----------

    [Fact]
    public void Cutout_manual_threshold_panel_stays_visible_and_grays_out_instead_of_collapsing()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "CutoutView.xaml");
        var doc = XDocument.Parse(xaml);
        var panel = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "ManualThresholdPanel");
        Assert.NotEqual("Collapsed", (string?)panel.Attribute("Visibility"));

        var code = ReadRepoFile("ImgUpscalerUI", "Views", "CutoutView.xaml.cs");
        var update = Slice(code, "private void UpdateOptions()", "// 当前计算设备(全局设置)");
        Assert.DoesNotContain("Visibility.Collapsed", update);
        Assert.Contains("ManualThresholdPanel.Visibility = Visibility.Visible;", update);

        foreach (var control in new[] { "FgSlider", "BgSlider", "ResetFgBtn", "ResetBgBtn" })
            Assert.Contains($"{control}.IsEnabled = !autoThr;", update);
        Assert.Contains("double thrOpacity = autoThr ? 0.45 : 1.0;", update);
        foreach (var control in new[] { "FgSlider", "BgSlider", "ResetFgBtn", "ResetBgBtn", "FgLabel", "BgLabel", "FgVal", "BgVal" })
            Assert.Contains($"{control}.Opacity = thrOpacity;", update);

        // 重置按钮有双保险守卫；LoadSettings 恢复后立即同步置灰态。
        Assert.Equal(2, Regex.Matches(code, @"if \(AutoThresholdCheck\?\.IsChecked == true\) return;").Count);
        Assert.Contains("finally { UpdateOptions(); }", code);
    }

    // ---------- 2) 模型下拉标签去掉 MB 大小 ----------

    [Fact]
    public void Engine_model_dropdown_labels_have_no_mb_file_size()
    {
        var code = ReadRepoFile("ImgUpscalerUI", "EngineService.cs");

        string anime = Slice(code,
            "public static readonly (string Label, string Engine, string Model)[] AnimeModels =",
            "};");
        string photo = Slice(code,
            "public static readonly (string Label, string Name)[] PhotoModels =",
            "};");

        var animeLabels = ExtractTupleLabels(anime);
        var photoLabels = ExtractTupleLabels(photo);
        Assert.Equal(3, animeLabels.Count);
        Assert.Equal(5, photoLabels.Count);

        foreach (var label in animeLabels.Concat(photoLabels))
            Assert.False(Regex.IsMatch(label, @"\d+\s*MB"), $"模型下拉标签不应再含 MB 大小：{label}");

        Assert.Contains("通用 · models-cunet（中）", animeLabels);
        Assert.Contains("动漫 · models-upconv_7_anime_style_art_rgb（快）", animeLabels);
        Assert.Contains("实拍/照片 · models-upconv_7_photo（快）", animeLabels);
        Assert.Contains("动漫 · animevideov3（快）", photoLabels);
        Assert.Contains("动漫 · x4plus-anime（慢）", photoLabels);
        Assert.Contains("通用 · x4plus（极慢）", photoLabels);
        Assert.Contains("通用 · general-x4v3（快）", photoLabels);
        Assert.Contains("通用 · wdn-x4v3（快）", photoLabels);
    }

    private static List<string> ExtractTupleLabels(string block)
    {
        // 去掉整行注释（注释里可能保留历史体积说明），只检查真正展示的标签字符串。
        var clean = Regex.Replace(block, @"//.*$", "", RegexOptions.Multiline);
        return Regex.Matches(clean, "\\(\"([^\"]+)\"")
            .Cast<Match>()
            .Select(m => m.Groups[1].Value)
            .ToList();
    }

    // ---------- 3) 音频分离模型下拉 ----------

    [Fact]
    public void Audio_page_has_separation_model_combo_with_pro_items_and_guarded_rollback()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "AudioView.xaml");
        var doc = XDocument.Parse(xaml);
        var combo = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "AudioSepModelCombo");
        var freeItem = combo.Elements().Single(e => e.Name.LocalName == "ComboBoxItem");
        Assert.Equal("HT-Demucs 人声精调 · 4轨", (string?)freeItem.Attribute("Content"));
        Assert.Equal("htdemucs_ft_vocals", (string?)freeItem.Attribute("Tag"));
        Assert.Equal("AudioSepModelCombo_Changed", (string?)combo.Attribute("SelectionChanged"));

        // DemucsRadios 原有 5 项不动。
        var demucs = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "DemucsRadios");
        Assert.Equal(5, demucs.Elements().Count(e => e.Name.LocalName == "RadioButton"));

        var code = ReadRepoFile("ImgUpscalerUI", "Views", "AudioView.xaml.cs");
        var build = Slice(code, "private void BuildAudioSepModelCombo()", "private async void AudioSepModelCombo_Changed(");
        Assert.Equal(4, Regex.Matches(build, @"ProFeatureGate\.CreateProComboItem\(").Count);
        Assert.Contains("HT-Demucs 均衡 · 4轨", build);
        Assert.Contains("audio-sep-htdemucs", build);
        Assert.Contains("HT-Demucs 六轨全乐器 · 6轨", build);
        Assert.Contains("audio-sep-htdemucs-6s", build);
        Assert.Contains("SCNet 高速 · 4轨", build);
        Assert.Contains("audio-sep-scnet", build);
        Assert.Contains("Mel-Band RoFormer 旗舰人声 · 2轨", build);
        Assert.Contains("audio-sep-mel-roformer", build);
        Assert.Contains("人声优先 · 四轨分离，适合翻唱、配音与伴奏提取", build);

        var handler = Slice(code, "private async void AudioSepModelCombo_Changed(", "// ---------- 音量(滑动条");
        Assert.Contains("ProFeatureGate.IsProTag(it.Tag)", handler);
        Assert.Contains("AudioSepModelCombo.SelectedIndex = 0;", handler);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", handler);
        Assert.Contains("try", handler);
        Assert.Contains("catch (Exception ex)", handler);
        Assert.Contains("AppLogger.Warn", handler);
        Assert.DoesNotContain("SaveSettings", handler);
        Assert.DoesNotContain("AudioSettings", handler);
        Assert.DoesNotContain("SettingsFile", handler);
        Assert.DoesNotContain("File.WriteAllText", handler);
        Assert.DoesNotContain("new ContentDialog", handler);
    }

    // ---------- 4) 图片保留透明底专业版 ----------

    [Fact]
    public void Upscale_page_restores_disabled_preserve_alpha_pro_overlay_with_guarded_handler()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml");
        var doc = XDocument.Parse(xaml);
        var check = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "PreserveAlphaProCheck");
        Assert.Equal("保留透明底", (string?)check.Attribute("Content"));
        Assert.Equal("False", (string?)check.Attribute("IsChecked"));
        Assert.Equal("False", (string?)check.Attribute("IsEnabled"));

        var overlay = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "PreserveAlphaProOverlay");
        Assert.Equal("PreserveAlphaProOverlay_PointerPressed", (string?)overlay.Attribute("PointerPressed"));

        var code = ReadRepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        var handler = Slice(code, "private async void PreserveAlphaProOverlay_PointerPressed(", "// ---------- 选择 ----------");
        Assert.Contains("e.Handled = true;", handler);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", handler);
        Assert.Contains("try", handler);
        Assert.Contains("catch (Exception ex)", handler);
        Assert.Contains("AppLogger.Warn", handler);
        Assert.DoesNotContain("SaveSettings", handler);
        Assert.DoesNotContain("SettingsFile", handler);
        Assert.DoesNotContain("Presets", handler);
        Assert.DoesNotContain("File.WriteAllText", handler);
        Assert.DoesNotContain("new ContentDialog", handler);
    }

    // ---------- 5) 视频 1x 全模型放开与原生倍率缩回 ----------

    [Fact]
    public void Video_1x_logic_allows_all_real_models_and_uses_native_shrink_scale()
    {
        Assert.True(AlhPro.Core.Upscale1x.IsSelectableAt1x("realesrgan-x4plus"));
        Assert.True(AlhPro.Core.Upscale1x.IsSelectableAt1x("models-se:-1"));
        Assert.True(AlhPro.Core.Upscale1x.IsSelectableAt1x("anime4k"));

        Assert.Equal(4.0, AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale("realesrgan", "realesrgan-x4plus"));
        Assert.Equal(2.0, AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale("realesrgan", "realesr-animevideov3"));
        Assert.Equal(2.0, AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale("realcugan", "models-se:-1"));

        var videoService = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        Assert.DoesNotContain("upscaleShrink1x ? 2.0", videoService);
        Assert.Contains("EngineScalePolicy.Shrink1xEngineScale", videoService);

        var videoCode = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var sync = Slice(videoCode, "private void SyncUnifiedVideoModelSelection()", "private void UnifiedVideoModelCombo_SelectionChanged(");
        int pro = sync.IndexOf("ProFeatureGate.IsProTag(tag)", StringComparison.Ordinal);
        Assert.True(pro >= 0, "SyncUnifiedVideoModelSelection 必须保留专业版项分支");
        int proContinue = sync.IndexOf("continue;", pro, StringComparison.Ordinal);
        Assert.True(proContinue > pro);
        string proBranch = sync.Substring(pro, proContinue - pro);
        Assert.Contains("ProFeatureGate.ApplyProItemVisibility(it);", proBranch);
        Assert.DoesNotContain("is1x", proBranch);
    }

    // ---------- 6) 视频左栏排版对齐专业版 ----------

    [Fact]
    public void Video_left_column_matches_pro_layout_and_wording()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        var doc = XDocument.Parse(xaml);

        var scaleRadios = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "VideoScaleRadios");
        Assert.NotNull(scaleRadios.Attribute("MaxColumns"));
        Assert.Equal("Left", (string?)scaleRadios.Attribute("HorizontalAlignment"));

        var interpRadios = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "InterpScaleRadios");
        Assert.Null(interpRadios.Attribute("MaxColumns"));

        // 旧冗余括号文案不得回归。
        foreach (var old in new[]
        {
            "启用超分(逐帧放大)",
            "补帧 (RIFE)",
            "启用补帧(生成中间帧)",
            "视频调整 (后处理)",
            "转场识别(转场处不插帧)",
            "转场识别（转场处不插帧）",
        })
            Assert.DoesNotContain(old, xaml);

        // 新的简洁文案。
        foreach (var concise in new[]
        {
            "Content=\"启用超分\"",
            "Content=\"启用降噪\"",
            "Content=\"启用增强\"",
            "Content=\"启用补帧\"",
            "Content=\"启用转场识别\"",
        })
            Assert.Contains(concise, xaml);

        // 转场识别已移入补帧选项面板内部。
        var interpPanel = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "InterpOptionsPanel");
        var sceneCheck = doc.Descendants().Single(e => (string?)e.Attribute(XNameAttr("Name")) == "SceneCheck");
        Assert.True(sceneCheck.Ancestors().Contains(interpPanel), "SceneCheck 必须位于 InterpOptionsPanel 内部");
        Assert.Equal("Options_Changed", (string?)sceneCheck.Attribute("Checked"));
        Assert.Equal("Options_Changed", (string?)sceneCheck.Attribute("Unchecked"));
    }

    // ---------- 辅助 ----------

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到起始标记 {startMarker}");
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"找不到结束标记 {endMarker}");
        return source.Substring(start, end - start);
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
