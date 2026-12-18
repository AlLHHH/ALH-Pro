using System;
using System.IO;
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

        // 视频超分展示项由统一列表构建，XAML 只保留补帧的 5 个专业版项。
        Assert.Equal(11, Regex.Matches(videoCs, @"CreateProComboItem\(").Count);
        Assert.Equal(5, Regex.Matches(videoXaml, "Tag=\"pro:").Count);
        Assert.Contains("ProFeatureGate.IsProItem(InterpModelCombo.SelectedItem)", videoCs);
        Assert.Contains("ProFeatureGate.IsProTag(", videoCs);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", videoCs);
        // 全收紧：视频页非模型独立专业版占位不再保留。
        Assert.DoesNotContain("ProAdvToggleBtn", videoXaml);
        Assert.DoesNotContain("ProAdvancedPanel", videoXaml);

        // 图片超分模型统一入口仍受门禁保护；非模型的独立专业版占位已移除。
        Assert.Contains("CreateProComboItem", upscaleCs);
        Assert.Contains("ProFeatureGate.IsProTag(", upscaleCs);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", upscaleCs);
        Assert.Contains("UnifiedImageModelCombo", upscaleXaml);
        Assert.DoesNotContain("PreserveAlphaProCheck", upscaleXaml);
        Assert.DoesNotContain("PreserveAlphaProOverlay", upscaleXaml);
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
        Assert.DoesNotContain("appearanceProBtn", mainCs);
        Assert.DoesNotContain("外观与语言", mainCs);
        Assert.DoesNotContain("启用 NVIDIA TensorRT-RTX 加速", mainCs);
        Assert.DoesNotContain("TensorRT", mainCs);
        Assert.Contains("无硬件编码器时允许 CPU 软编导出（较慢）", mainCs);
        Assert.Contains("AppSettings.AllowCpuVideoEncode", mainCs);
        Assert.Contains("CpuFallbackPolicy.SetCpuFallbackAllowed(true)", mainCs);

        // 红线：免费版绝不带入 Max 独有底层文件
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "ImgUpscalerUI", "ZeroDiskPipeline.cs")));
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "ImgUpscalerUI", "TensorRtRtxEp.cs")));
        Assert.Contains("<Version>1.5.0</Version>", Read("ImgUpscalerUI", "ImgUpscalerUI.csproj"));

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
