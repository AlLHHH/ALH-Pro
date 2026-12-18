using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>2026-12-08 深查后的免费版 UI 边界契约：
///  - 预览入口 Tooltip 的范围必须与代码常量一致（长度 2~15 秒，起点 0~时长-2）；
///  - 左上 Logo 有 44 触控高度，且品牌字不被系统文本缩放撑出 180 栏；
///  - HintText 对比度不低于 WCAG AA；
///  - 预览底部控制行在窄窗有横向滚动兜底；
///  - 视频/图片左栏的下拉都有滚轮锁（不只统一超分框）。
/// 这些是纯 XAML/源码契约，防止后续改布局时把边界修复又改回去。</summary>
public class UiBoundaryContractTests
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

    private static string VideoXaml() => RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
    private static string VideoCode() => RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");

    [Fact]
    public void Preview_tooltip_uses_the_real_length_and_start_limits()
    {
        var xaml = VideoXaml();
        Assert.Contains("起点 0 到时长减 2 秒、长度 2~15 秒", xaml);
        Assert.DoesNotContain("起点 2~15 秒、长度 1~10 秒", xaml);
    }

    [Fact]
    public void Nav_logo_has_touch_height_and_the_brand_text_does_not_scale_with_system_text()
    {
        var xaml = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml");
        Assert.Contains("x:Name=\"NavLogo\"", xaml);
        Assert.Contains("MinHeight=\"44\"", xaml);
        Assert.Contains("IsTextScaleFactorEnabled=\"False\"", xaml);
    }

    [Fact]
    public void Hint_text_meets_the_contrast_floor()
    {
        var app = RepoFile("ImgUpscalerUI", "App.xaml");
        var hint = app.Substring(app.IndexOf("x:Key=\"HintText\"", StringComparison.Ordinal));
        hint = hint.Substring(0, Math.Min(hint.Length, 400));
        Assert.Contains("Value=\"#9AA3B2\"", hint);
        Assert.DoesNotContain("Value=\"#667\"", hint);
    }

    [Fact]
    public void Preview_deck_has_horizontal_scroll_fallbacks_for_narrow_windows()
    {
        var xaml = VideoXaml();
        var count = xaml.Split('\n').Count(l => l.Contains("HorizontalScrollMode=\"Enabled\""));
        Assert.True(count >= 2, $"预览控制行至少需要 2 处横向滚动兜底，实际 {count}");
        Assert.Contains("AutomationProperties.Name=\"预览缩放\"", xaml);
    }

    [Fact]
    public void Both_left_columns_lock_their_own_dropdown_scroll()
    {
        Assert.Contains("HookComboScrollLock(VideoLeftScroll)", VideoCode());
        Assert.Contains("FindVisualChildren<Microsoft.UI.Xaml.Controls.ComboBox>", VideoCode());

        var imgXaml = RepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml");
        Assert.Contains("x:Name=\"ImageLeftScroll\"", imgXaml);
        Assert.Contains("DropDownOpened=\"UnifiedImageModelCombo_DropDownOpened\"", imgXaml);
        Assert.Contains("DropDownClosed=\"UnifiedImageModelCombo_DropDownClosed\"", imgXaml);
    }

    [Fact]
    public void Upscale_off_has_its_own_hint_state()
    {
        Assert.Contains("超分已关闭：模型与倍率设置暂不生效。", VideoCode());
    }
}
