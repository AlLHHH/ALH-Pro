using AlhPro.Core;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>2026-12-21 免费版 UI / 专业版权限调整契约（最终范围：前 3 项；帧率/8x+ 保持免费）：
///  1) 左侧导航顶部恢复并可靠发布 ALHPro_icon.png（Assets 资源随输出/发布目录复制，ms-appx 路径有效）；
///  2) 视频页移除去重提示与「输出帧率 = 输入帧率」提示区（核心逻辑不受影响）；
///  3) 导出质量/码率删除「自动」，低/中/高免费可用，极高与自定义码率仅限专业版且不可使用，旧配置安全回落；
///  4) 回归钉住：8x/12x/16x 与指定帧率保持免费可用，不添加专业版小标/禁用/回落限制。
/// 源码/XAML 契约只读文件，不启动 WinUI、不拉起 GUI；纯策略部分直接执行 AlhPro.Core 真实现。</summary>
public class FreeEditionUiLockTests
{
    // ═══════════════════════ 1) 左侧栏顶部图标（发布路径可靠加载） ═══════════════════════

    [Fact]
    public void Nav_logo_icon_asset_is_copied_to_output_and_publish_and_referenced_with_valid_uri()
    {
        var csproj = ReadRepoFile("ImgUpscalerUI", "ImgUpscalerUI.csproj");
        var main = ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml");

        // 资源本身存在且是有效 PNG（非空壳/死路径）
        var iconPath = Path.Combine(RepoRoot(), "ImgUpscalerUI", "Assets", "ALHPro_icon.png");
        Assert.True(File.Exists(iconPath), "缺少 ImgUpscalerUI/Assets/ALHPro_icon.png");
        var bytes = File.ReadAllBytes(iconPath);
        Assert.True(bytes.Length > 100, "ALHPro_icon.png 不应为空文件");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes.Take(4).ToArray());

        // csproj：Assets\ALHPro_icon.png 必须同时复制到输出目录与发布目录（否则发布版 ms-appx 加载失败导致图标消失）
        var content = Regex.Match(csproj,
            "<Content[^>]*Include=\"Assets\\\\ALHPro_icon\\.png\"[^>]*/>");
        Assert.True(content.Success, "csproj 缺少 Content Include=\"Assets\\ALHPro_icon.png\"");
        Assert.Contains("CopyToOutputDirectory=\"PreserveNewest\"", content.Value);
        Assert.Contains("CopyToPublishDirectory=\"PreserveNewest\"", content.Value);

        // 根目录图标也随发布目录输出（历史沿用）
        var rootIcon = Regex.Match(csproj,
            "<None[^>]*Include=\"ALHPro_icon\\.png\"[^>]*/>");
        Assert.True(rootIcon.Success, "csproj 缺少根目录 ALHPro_icon.png 输出项");
        Assert.Contains("CopyToPublishDirectory=\"PreserveNewest\"", rootIcon.Value);

        // 左侧导航顶部 NavLogo 内：图标 + 标题同块，使用打包资源 URI、等比不裁切
        var logo = Regex.Match(main,
            "<StackPanel x:Name=\"NavLogo\"[\\s\\S]*?</StackPanel>");
        Assert.True(logo.Success, "找不到左侧栏顶部 NavLogo 区域");
        Assert.Contains("x:Name=\"NavLogoIcon\"", logo.Value);
        Assert.Contains("Source=\"ms-appx:///Assets/ALHPro_icon.png\"", logo.Value);
        Assert.Contains("Width=\"32\" Height=\"32\"", logo.Value);
        Assert.Contains("Stretch=\"Uniform\"", logo.Value);
        Assert.Contains("Text=\"ALH Pro\"", logo.Value);
        Assert.Contains("VerticalAlignment=\"Center\"", logo.Value);
    }

    // ═══════════════════════ 2) 提示文案区移除（详细契约在 DedupTargetFpsRhythmTests） ═══════════════════════

    [Fact]
    public void Video_hint_area_removal_cleans_xaml_and_code_but_keeps_core_controls()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        var cs = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var visible = Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);

        Assert.DoesNotContain("DedupHint", visible);
        Assert.DoesNotContain("InterpHint", visible);
        Assert.DoesNotContain("口型、眨眼等细微动作可能被删", visible);
        Assert.DoesNotContain("输出帧率 = 输入帧率", visible);
        // 注释允许留沿革，活代码里不得再引用这两个已删控件
        var codeOnly = string.Join("\n", cs.Split('\n').Where(l => !l.TrimStart().StartsWith("//")));
        Assert.DoesNotContain("DedupHint", codeOnly);
        Assert.DoesNotContain("InterpHint", codeOnly);
        // 去重/补帧/帧率核心选项与计算仍完整保留
        foreach (var name in new[] { "DedupCheck", "DedupOptionsPanel", "InterpToggle", "InterpScaleRadios", "FpsModeRadios" })
            Assert.Contains($"x:Name=\"{name}\"", visible);
        Assert.Contains("if (dedup && dedupModel == 2)", cs);
        Assert.Contains("AlhPro.Core.InterpScaleMap.Multiplier(CurrentScaleIndex())", cs);
    }

    // ═══════════════════════ 3) 导出质量/码率：删自动 + 专业版锁定 + 旧配置回落 ═══════════════════════

    [Theory]
    [InlineData(0, 3)]   // 自动（已删除）→ 高
    [InlineData(1, 1)]   // 低保留
    [InlineData(2, 2)]   // 中保留
    [InlineData(3, 3)]   // 高保留
    [InlineData(4, 3)]   // 极高（专业版）→ 高
    [InlineData(5, 3)]   // 自定义码率（专业版）→ 高
    [InlineData(-1, 3)]
    [InlineData(99, 3)]
    public void Quality_policy_normalizes_history_values_to_free_tiers(int stored, int expected)
    {
        Assert.Equal(expected, VideoQualityPolicy.NormalizeStored(stored));
    }

    [Fact]
    public void Quality_policy_ui_mapping_and_encoder_parameters_are_stable()
    {
        Assert.Equal(3, VideoQualityPolicy.DefaultStored);
        Assert.Equal(2, VideoQualityPolicy.DefaultUiIndex);

        // 新界面 0=低 1=中 2=高 3=极高(占位) 4=自定义(占位)
        Assert.Equal(1, VideoQualityPolicy.UiIndexToStored(0));
        Assert.Equal(2, VideoQualityPolicy.UiIndexToStored(1));
        Assert.Equal(3, VideoQualityPolicy.UiIndexToStored(2));
        Assert.Equal(4, VideoQualityPolicy.UiIndexToStored(3));
        Assert.Equal(5, VideoQualityPolicy.UiIndexToStored(4));
        Assert.Equal(3, VideoQualityPolicy.UiIndexToStored(-1));
        Assert.Equal(3, VideoQualityPolicy.UiIndexToStored(99));

        // 旧存盘值 → 新界面序号（自动/极高/自定义都落到「高」=2）
        Assert.Equal(0, VideoQualityPolicy.StoredToUiIndex(1));
        Assert.Equal(1, VideoQualityPolicy.StoredToUiIndex(2));
        Assert.Equal(2, VideoQualityPolicy.StoredToUiIndex(3));
        Assert.Equal(2, VideoQualityPolicy.StoredToUiIndex(0));
        Assert.Equal(2, VideoQualityPolicy.StoredToUiIndex(4));
        Assert.Equal(2, VideoQualityPolicy.StoredToUiIndex(5));

        Assert.True(VideoQualityPolicy.IsProStored(4));
        Assert.True(VideoQualityPolicy.IsProStored(5));
        Assert.False(VideoQualityPolicy.IsProStored(0));
        Assert.False(VideoQualityPolicy.IsProStored(3));
        Assert.True(VideoQualityPolicy.IsProUiIndex(3));
        Assert.True(VideoQualityPolicy.IsProUiIndex(4));
        Assert.False(VideoQualityPolicy.IsProUiIndex(2));

        Assert.Equal("高", VideoQualityPolicy.ShortLabelStored(0));
        Assert.Equal("低", VideoQualityPolicy.ShortLabelStored(1));
        Assert.Equal("中", VideoQualityPolicy.ShortLabelStored(2));
        Assert.Equal("高", VideoQualityPolicy.ShortLabelStored(4));
        Assert.Equal(0.7, VideoQualityPolicy.EstimateFactorStored(1));
        Assert.Equal(1.0, VideoQualityPolicy.EstimateFactorStored(2));
        Assert.Equal(1.4, VideoQualityPolicy.EstimateFactorStored(3));
        Assert.Equal(1.4, VideoQualityPolicy.EstimateFactorStored(5));
        Assert.Equal(26, VideoQualityPolicy.CrfForStored(1));
        Assert.Equal(24, VideoQualityPolicy.CrfForStored(2));
        Assert.Equal(20, VideoQualityPolicy.CrfForStored(3));
        Assert.Equal(20, VideoQualityPolicy.CrfForStored(0));
        Assert.Equal(20, VideoQualityPolicy.CrfForStored(4));
    }

    [Fact]
    public void Quality_dropdown_removes_auto_and_locks_extreme_and_custom_as_pro()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        var cs = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var svc = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");

        // XAML：自动项彻底消失；低/中/高为免费可选项；极高/自定义为金色专业版占位项
        var combo = Slice(xaml, "<ComboBox x:Name=\"QualityCombo\"", "</ComboBox>");
        Assert.DoesNotContain("自动", combo);
        Assert.DoesNotContain("Content=\"自动 (推荐)\"", xaml);
        Assert.Contains("Content=\"低 (文件小)\"", combo);
        Assert.Contains("Content=\"中\"", combo);
        Assert.Contains("Content=\"高\"", combo);
        Assert.Contains("Tag=\"pro:quality-extreme\"", combo);
        Assert.Contains("Tag=\"pro:quality-custom\"", combo);
        Assert.Contains("Text=\"极高 (文件大)\"", combo);
        Assert.Contains("Text=\"自定义码率...\"", combo);
        Assert.Contains("Text=\"专业版\"", combo);
        Assert.Contains("Foreground=\"#FFF5C84C\"", combo);

        // 自定义码率输入行恒收起、输入框禁用（永不激活）
        var bitrateRow = Regex.Match(xaml, "<Grid x:Name=\"BitrateRow\"[\\s\\S]*?</Grid>");
        Assert.True(bitrateRow.Success);
        Assert.Contains("Visibility=\"Collapsed\"", bitrateRow.Value);
        var bitrateBox = Regex.Match(xaml, "<TextBox x:Name=\"BitrateBox\"[\\s\\S]*?/>");
        Assert.True(bitrateBox.Success);
        Assert.Contains("IsEnabled=\"False\"", bitrateBox.Value);

        // 代码：点击专业版占位项立即回滚上次免费档 + 统一引导；输入行永不展开
        Assert.Contains("private int _lastFreeQualityIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;", cs);
        Assert.Contains("ProFeatureGate.IsProItem(QualityCombo.SelectedItem)", cs);
        Assert.Contains("_lastFreeQualityIndex is >= 0 and <= 2", cs);
        Assert.Contains("QualityCombo.SelectedIndex = back;", cs);
        Assert.Contains("_ = ShowQualityProDialogSafeAsync(name);", cs);
        Assert.Contains("BitrateRow.Visibility = Visibility.Collapsed;", cs);
        Assert.DoesNotContain("BitrateRow.Visibility = Visibility.Visible", cs);
        Assert.DoesNotContain("QualityCombo.SelectedIndex == 5", cs);
        Assert.DoesNotContain("new ContentDialog", ExtractMethod(cs, "private async Task ShowQualityProDialogSafeAsync("));

        // 默认档改为「高」（构造、重置全部、码率重置）
        Assert.Contains("QualityCombo.SelectedIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;", cs);
        Assert.Contains("码率已重置为高", cs);

        // 读取/归一化：旧自动/极高/自定义回落「高」，自定义码率清零
        Assert.Contains("private static bool MigrateFreeEditionOptions(VideoSettings d)", cs);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.NormalizeStored(qBefore)", cs);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.StoredToUiIndex(qualityStored)", cs);
        Assert.Contains("QualityCombo.SelectedIndex = qualityUiIndex;", cs);
        Assert.Contains("BitrateBox.Text = \"\";", cs);
        Assert.Contains("if (MigrateFreeEditionOptions(d)) migrated = true;", cs);
        Assert.Contains("if (MigrateFreeEditionOptions(p.Params)) changed = true;", cs);

        // 写盘/预设摘要/估算统一走策略，不再把界面序号直接当历史码率存盘
        Assert.Contains("Quality = AlhPro.Core.VideoQualityPolicy.UiIndexToStored(", cs);
        Assert.Contains("BitrateMbps = 0,", cs);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.ShortLabelStored(d.Quality)", cs);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.EstimateFactorStored(", cs);

        // 处理入口与编码底层双防线：归一化码率、忽略自定义码率、CRF 走策略
        Assert.Contains("var qualityNow = AlhPro.Core.VideoQualityPolicy.NormalizeStored(", cs);
        Assert.Contains("var bitrateNow = 0.0;", cs);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.LabelStored(qualityNow)", cs);
        int guardAnchor = svc.IndexOf("int normQuality = AlhPro.Core.VideoQualityPolicy.NormalizeStored(quality);", StringComparison.Ordinal);
        Assert.True(guardAnchor > 0, "VideoService 缺免费版导出码率归一化防线");
        var guard = svc.Substring(Math.Max(0, guardAnchor - 500), Math.Min(2500, svc.Length - Math.Max(0, guardAnchor - 500)));
        Assert.Contains("免费版防线", guard);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.NormalizeStored(quality)", guard);
        Assert.Contains("customBitrateMbps = 0;", guard);
        var enc = ExtractMethod(svc,
            "internal static string EncoderArgs(string encoder, int quality = 0, double bitrateKbps = 0, VideoColorPlan? colors = null)");
        Assert.Contains("quality = AlhPro.Core.VideoQualityPolicy.NormalizeStored(quality);", enc);
        Assert.Contains("bitrateKbps = 0;", enc);
        Assert.Contains("AlhPro.Core.VideoQualityPolicy.CrfForStored(quality)", enc);
    }

    // ═══════════════════════ 4) 回归：帧率 / 8x 及以上保持免费（不加专业版限制） ═══════════════════════

    [Fact]
    public void Interp_scale_and_target_fps_remain_free_without_pro_locks_or_fallbacks()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        var cs = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var svc = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");

        // Core 映射保持原样：0..5 = 2x/3x/4x/8x/12x/16x
        Assert.Equal(2, InterpScaleMap.Multiplier(0));
        Assert.Equal(3, InterpScaleMap.Multiplier(1));
        Assert.Equal(4, InterpScaleMap.Multiplier(2));
        Assert.Equal(8, InterpScaleMap.Multiplier(3));
        Assert.Equal(12, InterpScaleMap.Multiplier(4));
        Assert.Equal(16, InterpScaleMap.Multiplier(5));

        // XAML：InterpScaleRadios 全是免费普通选项，无 pro: 标签/专业版角标；TargetFpsBox 不在 XAML 禁用
        var group = Slice(xaml, "x:Name=\"InterpScaleRadios\"", "</RadioButtons>");
        foreach (var label in new[] { "Content=\"2x\"", "Content=\"3x\"", "Content=\"4x\"", "Content=\"8x\"", "Content=\"12x\"", "Content=\"16x\"", "Content=\"指定帧率\"" })
            Assert.Contains(label, group);
        Assert.DoesNotContain("pro:", group);
        Assert.DoesNotContain("专业版", group);
        Assert.DoesNotContain("IsEnabled=\"False\"", group);
        var targetBox = Regex.Match(xaml, "<TextBox x:Name=\"TargetFpsBox\"[\\s\\S]*?/>");
        Assert.True(targetBox.Success);
        Assert.DoesNotContain("IsEnabled=\"False\"", targetBox.Value);
        Assert.DoesNotContain("IsReadOnly=\"True\"", targetBox.Value);

        // 代码：原免费逻辑完整保留（12x/16x 按 v4 模型可用、指定帧率可输入并记忆/预设往返）
        Assert.Contains("private const int TargetFpsScaleIndex = 6;", cs);
        Assert.Contains("private bool IsTargetFpsMode() => (InterpScaleRadios?.SelectedIndex ?? 0) == TargetFpsScaleIndex;", cs);
        Assert.Contains("private double? SelectedTargetFps()", cs);
        Assert.Contains("TargetFpsBox.IsEnabled = targetMode;", cs);
        Assert.Contains("Scale12xRadio.IsEnabled = v4Model;", cs);
        Assert.Contains("Scale16xRadio.IsEnabled = v4Model;", cs);
        Assert.Contains("Target = targetFpsStored is > 0,", cs);
        Assert.Contains("SetTargetFpsSelection(d.Target, d.TargetFps);", cs);
        Assert.Contains("if (d.InterpScale is >= 0 and <= 5)", cs);
        Assert.DoesNotContain("ShowInterpOptionProDialogSafeAsync", cs);
        Assert.DoesNotContain("NormalizeFree", cs);
        Assert.DoesNotContain("pro:interp", xaml);

        // 处理入口不再对补帧倍率/指定帧率做专业版回落拦截
        Assert.DoesNotContain("NormalizeFreeMultiplier", svc);
        Assert.DoesNotContain("补帧倍率/指定帧率回落", cs);
    }

    // ═══════════════════════ 工具 ═══════════════════════

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")) &&
                Directory.Exists(Path.Combine(dir.FullName, "AlhPro.Core")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录");
    }

    private static string ReadRepoFile(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到起始标记 {startMarker}");
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"找不到结束标记 {endMarker}");
        return source.Substring(start, end - start);
    }

    private static string ExtractMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到方法 {signature}");
        int open = source.IndexOf('{', start);
        Assert.True(open > start, $"方法 {signature} 缺少方法体");
        int depth = 0;
        bool inString = false, escaped = false;
        for (int i = open; i < source.Length; i++)
        {
            char c = source[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(start, i - start + 1);
            }
        }
        throw new InvalidOperationException($"方法 {signature} 的大括号不配对");
    }
}
