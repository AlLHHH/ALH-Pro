using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 新版视频对比预览提示与兜底合成契约。
///
/// 2026-12 对齐专业版 Max 后：
///   · 「两者同时」使用 BothViewports 原生双视口（BothPlayerL/R），不再依赖烘焙后的并排合成片；
///   · 未生成预览时用 EffectPendingHost / EffectPendingCard 引导卡，旧纯文本对比片合成提示已淘汰；
///   · VideoService.BuildCompareClipAsync 仍作为回退/兼容能力保留（布局感知、lanczos、不硬编码 2048 封顶）。
/// </summary>
public class CompareBuildHintTests
{
    private static string Xaml => ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
    private static string Cs => ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
    private static string VideoService => ReadRepoFile("ImgUpscalerUI", "VideoService.cs");

    [Fact]
    public void The_view_tooltip_tells_four_views_and_sync()
    {
        var m = Regex.Match(Xaml, "PreviewViewRadios[^>]*ToolTipService\\.ToolTip=\"([^\"]*)\"", RegexOptions.Singleline);
        Assert.True(m.Success, "找不到视角选择器的提示文字");
        var tip = m.Groups[1].Value;
        Assert.Contains("看原片", tip);
        Assert.Contains("看处理效果", tip);
        Assert.Contains("两者同时", tip);
        Assert.Contains("等宽视口", tip);
        Assert.Contains("分割线", tip);
    }

    [Fact]
    public void Both_view_uses_native_viewports_and_pending_host_card()
    {
        var xaml = Xaml;
        Assert.Contains("x:Name=\"BothViewports\"", xaml);
        Assert.Contains("x:Name=\"BothPlayerL\"", xaml);
        Assert.Contains("x:Name=\"BothPlayerR\"", xaml);
        Assert.Contains("x:Name=\"BothColL\" Width=\"*\"", xaml);
        Assert.Contains("x:Name=\"BothColR\" Width=\"*\"", xaml);
        Assert.Contains("x:Name=\"EffectPendingHost\"", xaml);
        Assert.Contains("x:Name=\"EffectPendingCard\"", xaml);
        Assert.Contains("x:Name=\"PendingQuickRunBtn\"", xaml);
        Assert.Contains("Click=\"EffectRunBtn_Click\"", xaml);
        // 分段胶囊四个视图 + 新版提示文案在分段按钮上。
        Assert.Contains("x:Name=\"SegViewOriginalBtn\" Content=\"原片\"", xaml);
        Assert.Contains("x:Name=\"SegViewEffectBtn\" Content=\"效果\"", xaml);
        Assert.Contains("x:Name=\"SegViewBothBtn\" Content=\"两者\"", xaml);
        Assert.Contains("x:Name=\"SegViewSplitBtn\" Content=\"左右\"", xaml);
        Assert.Contains("左右双屏同步并排对比，缩放与平移同步", xaml);

        var code = StripCsComments(Cs);
        Assert.Contains("if (BothViewports == null)", code);
        Assert.Contains("BothViewports.Visibility = ((!on) ? Visibility.Collapsed : Visibility.Visible);", code);
        Assert.Contains("if (EffectPendingHost != null)", code);
        Assert.Contains("EffectPendingHost.Visibility = (showPending ? Visibility.Visible : Visibility.Collapsed);", code);
        Assert.Contains("private bool ApplyBothMode(bool on)", code);
        Assert.Contains("private void SyncInstantPairPositionAndState(double relSec, bool play)", code);
    }

    [Fact]
    public void Compare_clip_build_is_kept_as_layout_aware_fallback()
    {
        var svc = StripCsComments(VideoService);
        Assert.Contains("public static async Task<CompareClipResult> BuildCompareClipAsync(", svc);
        Assert.Contains("CompareLayout layout = CompareLayout.WholeFrames, double splitPct = 0.5", svc);
        Assert.Contains("public const int MaxCompareCompositeWidth = 4096;", svc);
        Assert.Contains("int perSideFactor = layout == CompareLayout.SplitLine ? 1 : 2;", svc);
        Assert.Contains("scale={w}:{h}:flags=lanczos:force_divisible_by=2,", svc);
        Assert.DoesNotContain("Math.Min(pw2, 2048)", svc);
        Assert.DoesNotContain("Math.Min(pw, 2048)", svc);
        // 兜底合成片也保持「超出整条上限才缩 + 留日志」的行为。
        Assert.Contains("if (cap < 1.0)", svc);
        Assert.Contains("超过合成片上限 {MaxCompareCompositeWidth}px", svc);
    }

    [Fact]
    public void Stale_background_compose_hint_does_not_come_back()
    {
        var cs = StripCsComments(Cs);
        var xaml = StripXmlComments(Xaml);
        Assert.DoesNotContain("处的对比画面", cs);
        Assert.DoesNotContain("正在生成对比画面", cs);
        Assert.DoesNotContain("正在生成对比画面", xaml);
        Assert.DoesNotMatch(new Regex(@"正在生成\s*\{[^}]*\}\s*%"), cs);
        // 旧提示控件保留为已折叠占位，不会再显示后台合成文案。
        Assert.Contains("x:Name=\"CmpBuildingText\"", xaml);
        Assert.Contains("x:Name=\"CmpBuildingLabel\"", xaml);
        Assert.DoesNotContain("CmpBuildingLabel.Text = CompareBuildText(", cs);
    }

    private static string StripCsComments(string s)
    {
        s = Regex.Replace(s, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"//[^\n]*", " ");
        return s;
    }

    private static string StripXmlComments(string s)
        => Regex.Replace(s, @"<!--.*?-->", " ", RegexOptions.Singleline);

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
