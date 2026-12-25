using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 免费版保留的专业版模型、透明底与设置入口使用统一门禁和官方链接。
/// 免费版保留对比预览，并与 Max 独有底层实现隔离。
/// </summary>
public class ProFeatureGateTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")) &&
                Directory.Exists(Path.Combine(dir.FullName, "AlhPro.Core")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot(), Path.Combine(parts)));

    [Fact]
    public void HideProFeatures_is_global_persisted_and_applies_to_cached_and_new_views()
    {
        var settings = Read("ImgUpscalerUI", "AppSettings.cs");
        Assert.Contains("public static bool HideProFeatures { get; set; }", settings);
        Assert.Contains("public bool HideProFeatures { get; set; }", settings);
        Assert.Contains("HideProFeatures = d.HideProFeatures;", settings);
        Assert.Contains("HideProFeatures = HideProFeatures,", settings);
        var main = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        var settingsXaml = Read("ImgUpscalerUI", "Views", "SettingsView.xaml");
        var settingsCs = Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        Assert.Contains("Text=\"隐藏专业版功能\"", settingsXaml);
        Assert.Contains("HideProToggle.IsOn = AppSettings.HideProFeatures;", settingsCs);
        Assert.Matches(@"AppSettings\.HideProFeatures = HideProToggle\.IsOn;\s*AppSettings\.Save\(\);", settingsCs);
        Assert.Contains("_host.RefreshAllProVisibility();", settingsCs);
        foreach (var field in new[] { "_videoView", "_upView", "_cutView", "_audioView" })
        {
            Assert.Contains(field + "?.RefreshProVisibility();", main);
            Assert.Contains(field + ".RefreshProVisibility();", main);
        }
        var gate = Read("ImgUpscalerUI", "ProFeatureGate.cs");
        Assert.Contains("AppSettings.HideProFeatures ? Visibility.Collapsed : Visibility.Visible", gate);
        Assert.Contains("item.IsEnabled = !AppSettings.HideProFeatures", gate);
        Assert.Contains("hasFreeItem ? Visibility.Visible : EntryVisibility", gate);
        Assert.Contains("if (IsProItem(item))", gate);
    }

    [Theory]
    [InlineData("VideoView", "UnifiedVideoModelCombo InterpModelCombo DedupModelCombo QualityCombo")]
    [InlineData("UpscaleView", "UnifiedImageModelCombo")]
    [InlineData("CutoutView", "ModelCombo")]
    [InlineData("AudioView", "AudioSepModelCombo")]
    public void Pro_controls_follow_the_setting_without_changing_free_indices(string page, string combos)
    {
        var view = Read("ImgUpscalerUI", "Views", page + ".xaml.cs");
        foreach (var combo in combos.Split(' '))
            Assert.Contains($"ProFeatureGate.RefreshCombo({combo});", view);
        if (page is "VideoView" or "UpscaleView")
            Assert.Contains("BlurRepairRow.Visibility = ProFeatureGate.EntryVisibility;", view);
        if (page == "UpscaleView")
            Assert.Contains("PreserveAlphaProRow.Visibility = ProFeatureGate.EntryVisibility;", view);
        var xaml = Read("ImgUpscalerUI", "Views", page + ".xaml");
        Assert.DoesNotContain("1x 保持原尺寸", xaml);
        Assert.DoesNotContain("悬停可查看模型说明", xaml + view);
        Assert.DoesNotContain("金色项需专业版", xaml + view);
    }

    [Fact]
    public void Audio_actions_and_log_share_the_settings_scroller()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var page = XDocument.Parse(Read("ImgUpscalerUI", "Views", "AudioView.xaml"));
        XElement Named(string id) => page.Descendants().Single(el => (string?)el.Attribute(x + "Name") == id);
        var scroll = Named("RememberAudioCheck").Ancestors().First(el => el.Name.LocalName == "ScrollViewer");
        foreach (var id in new[] { "RunBtn", "CancelBtn", "AudioProgress", "AudioStatus", "LogScroll" })
            Assert.Contains(scroll, Named(id).Ancestors());
        Assert.True(XNode.DocumentOrderComparer.Compare(Named("RunBtn"), Named("LogScroll")) < 0);
    }

    [Fact]
    public void Badges_are_compact_and_blur_field_is_disabled()
    {
        foreach (var page in new[] { "VideoView", "UpscaleView", "BlurRepairProEntry" })
        {
            var xml = XDocument.Parse(Read("ImgUpscalerUI", "Views", page + ".xaml"));
            var labels = xml.Descendants().Where(el => (string?)el.Attribute("Text") == "专业版").ToList();
            Assert.NotEmpty(labels);
            foreach (var label in labels)
            {
                Assert.Equal("9", (string?)label.Attribute("FontSize"));
                Assert.Equal("4,0", (string?)label.Parent!.Attribute("Padding"));
            }
            if (page == "BlurRepairProEntry")
            {
                var field = xml.Descendants().Single(el => (string?)el.Attribute("Text") == "自动");
                Assert.Contains(field.Ancestors(), el => (string?)el.Attribute("IsEnabled") == "False");
            }
        }
        var gate = Read("ImgUpscalerUI", "ProFeatureGate.cs");
        Assert.Contains("FontSize = 9,", gate);
        Assert.Contains("Padding = new Thickness(4, 0, 4, 0)", gate);
    }

    [Fact]
    public void Disabled_blur_field_and_muted_pro_labels_leave_the_pro_guide_reachable()
    {
        var entry = XDocument.Parse(Read("ImgUpscalerUI", "Views", "BlurRepairProEntry.xaml"));
        var buttons = entry.Descendants().Where(e => e.Name.LocalName == "Button").ToArray();
        var field = buttons.Single(e => (string?)e.Attribute("IsEnabled") == "False");
        Assert.Null(field.Attribute("Click"));
        var glyphs = field.Descendants().Where(e => e.Name.LocalName is "TextBlock" or "FontIcon").ToArray();
        Assert.Equal(2, glyphs.Length);
        Assert.All(glyphs, glyph => Assert.Equal("{ThemeResource TextFillColorDisabledBrush}", (string?)glyph.Attribute("Foreground")));
        var badge = buttons.Single(e => (string?)e.Attribute("Click") == "ShowPro_Click");
        Assert.NotEqual("False", (string?)badge.Attribute("IsEnabled"));

        var video = XDocument.Parse(Read("ImgUpscalerUI", "Views", "VideoView.xaml"));
        var pro = video.Descendants().Where(e => e.Name.LocalName == "ComboBoxItem" &&
            ((string?)e.Attribute("Tag"))?.StartsWith("pro:", StringComparison.Ordinal) == true).ToList();
        Assert.NotEmpty(pro);
        foreach (var item in pro)
        {
            var label = item.Elements().Single(e => e.Name.LocalName == "StackPanel")
                .Elements().Single(e => e.Name.LocalName == "TextBlock");
            Assert.InRange((double)label.Attribute("Opacity")!, 0.5, 0.65);
            Assert.NotEqual("False", (string?)item.Attribute("IsEnabled"));
        }
        Assert.Contains("Opacity = 0.58", Read("ImgUpscalerUI", "ProFeatureGate.cs"));
    }

    [Fact]
    public void Pro_quality_releases_the_settings_scroller_before_opening_a_dialog()
    {
        var video = Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        int handler = video.IndexOf("private void QualityCombo_Changed", StringComparison.Ordinal);
        int dialog = video.IndexOf("_ = ShowQualityProDialogSafeAsync(name);", handler, StringComparison.Ordinal);
        Assert.Contains("ReleaseComboScrollLock(sender);", video[handler..dialog]);
    }

    [Fact]
    public void ProFeatureGate_uses_official_pro_url_and_gold_badge()
    {
        string gate = Read("ImgUpscalerUI", "ProFeatureGate.cs");
        Assert.Contains("https://alhpro.cn/pro.html", gate);
        Assert.Contains("ProTagPrefix = \"pro:\"", gate);
        Assert.Contains("CreateProComboItem", gate);
        Assert.Contains("CreateGroupHeader", gate);
        Assert.Contains("IsProItem", gate);
        Assert.Contains("专业版", gate);
        Assert.Contains("CreateGoldBadge", gate);
        Assert.Contains("ShowProDialogAsync", gate);
    }

    [Fact]
    public void Retained_pro_entries_are_wired_and_free_repo_stays_isolated()
    {
        string videoXaml = Read("ImgUpscalerUI", "Views", "VideoView.xaml");
        string videoCs = Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        string upscaleXaml = Read("ImgUpscalerUI", "Views", "UpscaleView.xaml");
        string upscaleCs = Read("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        string cutoutXaml = Read("ImgUpscalerUI", "Views", "CutoutView.xaml");
        string cutoutCs = Read("ImgUpscalerUI", "Views", "CutoutView.xaml.cs");
        string mainCs = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string settingsUi = Read("ImgUpscalerUI", "Views", "SettingsView.xaml")
            + Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");

        // 视频超分展示项由统一列表构建；XAML 保留补帧的 5 个专业版模型项，
        // 以及 2 个专业版导出码率项和去重的“更多”（帧率/8x 及以上保持免费）。
        Assert.Equal(11, Regex.Matches(videoCs, @"CreateProComboItem\(").Count);
        Assert.Equal(8, Regex.Matches(videoXaml, "Tag=\"pro:").Count);
        foreach (var tag in new[] { "pro:quality-extreme", "pro:quality-custom", "pro:dedup-more" })
            Assert.Contains($"Tag=\"{tag}\"", videoXaml);
        Assert.Contains("ProFeatureGate.IsProItem(InterpModelCombo.SelectedItem)", videoCs);
        Assert.Contains("ProFeatureGate.IsProItem(QualityCombo.SelectedItem)", videoCs);
        Assert.Contains("ProFeatureGate.IsProTag(", videoCs);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", videoCs);
        // 全收紧：视频页非模型独立专业版占位不再保留。
        Assert.DoesNotContain("ProAdvToggleBtn", videoXaml);
        Assert.DoesNotContain("ProAdvancedPanel", videoXaml);

        // 图片超分模型统一入口仍受门禁保护；保留透明底专业版占位按 Item 33 加回并走统一引导。
        Assert.Contains("CreateProComboItem", upscaleCs);
        Assert.Contains("ProFeatureGate.IsProTag(", upscaleCs);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", upscaleCs);
        Assert.Contains("UnifiedImageModelCombo", upscaleXaml);
        Assert.Contains("PreserveAlphaProCheck", upscaleXaml);
        Assert.Contains("PreserveAlphaProOverlay", upscaleXaml);
        Assert.Contains("PreserveAlphaProOverlay_PointerPressed", upscaleCs);
        Assert.Contains("PointerPressed=\"PreserveAlphaProOverlay_PointerPressed\"", upscaleXaml);
        Assert.DoesNotContain("TileSizeProRow", upscaleXaml);

        // 抠图页 U²-Net 人像通过统一模型下拉金标入口展示；旧的独立卡片/按钮已移除。
        Assert.Contains("ProFeatureGate.CreateProComboItem(", cutoutCs);
        Assert.Contains("\"U²-Net 人像\"", cutoutCs);
        Assert.Contains("\"cutout-u2net-portrait\"", cutoutCs);
        Assert.Contains("ProFeatureGate.IsProItem(selected)", cutoutCs);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", cutoutCs);
        Assert.DoesNotContain("ProMoreModelBtn", cutoutXaml + cutoutCs);
        Assert.DoesNotContain("ProBrushFixBtn", cutoutXaml + cutoutCs);

        // 设置页非模型独立专业版占位（外观/TensorRT）已移除，保留默认关闭的 CPU 软编开关。
        Assert.DoesNotContain("appearanceProBtn", mainCs + settingsUi);
        Assert.DoesNotContain("外观与语言", mainCs + settingsUi);
        Assert.DoesNotContain("启用 NVIDIA TensorRT-RTX 加速", mainCs + settingsUi);
        Assert.DoesNotContain("TensorRT", mainCs + settingsUi);
        Assert.Contains("无硬件编码器时允许 CPU 软编导出（较慢）", settingsUi);
        Assert.Contains("AppSettings.AllowCpuVideoEncode", settingsUi);
        Assert.Contains("CpuFallbackPolicy.SetCpuFallbackAllowed(on)", settingsUi);

        // 红线：免费版绝不带入 Max 独有底层文件
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "ImgUpscalerUI", "ZeroDiskPipeline.cs")));
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "ImgUpscalerUI", "TensorRtRtxEp.cs")));
        Assert.Contains("<Version>1.5.1</Version>", Read("ImgUpscalerUI", "ImgUpscalerUI.csproj"));

        // 新版视频对比预览 UI 已迁移到免费版
        Assert.Contains("x:Name=\"PreviewSegHost\"", videoXaml);
        Assert.Contains("x:Name=\"SegViewOriginalBtn\" Content=\"原片\"", videoXaml);
        Assert.Contains("x:Name=\"SegViewEffectBtn\" Content=\"效果\"", videoXaml);
        Assert.Contains("x:Name=\"SegViewBothBtn\" Content=\"两者\"", videoXaml);
        Assert.Contains("x:Name=\"SegViewSplitBtn\" Content=\"左右\"", videoXaml);
        Assert.Contains("x:Name=\"ZoomScroll\"", videoXaml);
        Assert.Contains("x:Name=\"EffectPendingCard\"", videoXaml);
        Assert.Contains("x:Name=\"CmpStepBackBtn\"", videoXaml);
        Assert.Contains("x:Name=\"LoopSegBtn\"", videoXaml);
        Assert.Contains("Background=\"#FF0D0F14\"", videoXaml);

        // 专业版同款统一大展开模型选择框（视频页 + 图片页均隐藏引擎单选，合并为一个大展开框）
        Assert.Contains("x:Name=\"UnifiedVideoModelCombo\"", videoXaml);
        Assert.Contains("MaxDropDownHeight=\"600\"", videoXaml);
        Assert.Contains("x:Name=\"UnifiedImageModelCombo\"", upscaleXaml);
        Assert.Contains("MaxDropDownHeight=\"540\"", upscaleXaml);
        Assert.Contains("CreateGroupHeader", Read("ImgUpscalerUI", "ProFeatureGate.cs"));
    }
}
