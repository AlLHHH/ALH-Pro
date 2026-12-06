using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 免费版 6 处金色「专业版」占位与跳转门禁契约测试：
/// 确认只展示入口与金色徽章、点击后跳 https://alhpro.cn/pro.html，绝不引入 Max 独有权重或底层推理代码。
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
        Assert.Contains("专业版", gate);
        Assert.Contains("CreateGoldBadge", gate);
        Assert.Contains("ShowProDialogAsync", gate);
    }

    [Fact]
    public void All_six_pro_badge_entry_points_are_wired_and_free_repo_stays_isolated()
    {
        string videoXaml = Read("ImgUpscalerUI", "Views", "VideoView.xaml");
        string videoCs = Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        string upscaleXaml = Read("ImgUpscalerUI", "Views", "UpscaleView.xaml");
        string upscaleCs = Read("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        string audioXaml = Read("ImgUpscalerUI", "Views", "AudioView.xaml");
        string audioCs = Read("ImgUpscalerUI", "Views", "AudioView.xaml.cs");
        string mainCs = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");

        // 1 & 2: 视频超分(6支) + 视频补帧(5支) = 11 支 pro: 占位项
        Assert.Equal(11, Regex.Matches(videoXaml, "Tag=\"pro:").Count);
        Assert.Contains("ProFeatureGate.IsProItem", videoCs);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", videoCs);

        // 3 & 4: 图片超分 14 支 + 置灰「保留透明底」
        Assert.Contains("CreateProComboItem", upscaleCs);
        Assert.Contains("PreserveAlphaProCheck", upscaleXaml);
        Assert.Contains("PreserveAlphaProOverlay_PointerPressed", upscaleCs);

        // 5: 音频页置灰「AI 音乐超分」
        Assert.Contains("MusicSrProCheck", audioXaml);
        Assert.Contains("MusicSrProOverlay_PointerPressed", audioCs);

        // 6: 设置页置灰「TensorRT-RTX 加速」
        Assert.Contains("启用 NVIDIA TensorRT-RTX 加速", mainCs);
        Assert.Contains("ProFeatureGate.CreateGoldBadge", mainCs);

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
