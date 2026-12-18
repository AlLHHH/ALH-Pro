using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>【2026-11-22 用户反馈】「全屏模式下预览界面底下按钮都没了,普通情况下预览界面下方也是被覆盖了」。
///
/// 实测复现(把窗口缩到 884×481,等价于 1366×768 笔记本 + 125% 缩放后的可视区):
///   ① 画面那一行写死 `MinHeight="140"` —— 窗口不够高时它不肯让位,**后面三条 Auto 行被挤出可视区**,
///      而且画面还会和底下的播放条/时间线**重叠**;
///   ② 顶上那一条是「名字 | 视图四选一 | 退出」一行四列,单选项这一列是 Auto 不肯压窄 ⇒ 整行右溢,
///      「左右对比」被切、连右上角的「退出」都被顶到窗口外面;
///   ③ 对比播放条底行挤了「播放键 + 四个倍速 + 静音 + 时间码」,而播放区在窄窗口里只有三百多像素
///      (左边导航 178 + 参数栏 300 就吃掉了)⇒ 慢动作4×/8× 和时间码被切。
///
/// 本文件把三条契约钉住:画面行可以让位、顶栏始终是单行三段式(素材 | 四段胶囊 | 退出)、
/// 四档倍速同一行且时间码在进度条右侧的独立列、不挤占倍速组 —— 谁再把这些值改回去,测试会立刻红。
public class PreviewLayoutTests
{
    private static string Xaml() => StripBom(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml"));

    /// <summary>画面那一行必须是「可以让位」的 * 行:MinHeight 只能 0。</summary>
    [Fact]
    public void The_picture_row_can_shrink_so_the_controls_are_never_pushed_out()
    {
        var xaml = Xaml();
        Assert.Contains("<RowDefinition Height=\"*\" MinHeight=\"0\"/>", xaml);
        Assert.DoesNotContain("MinHeight=\"140\"", xaml);
    }

    /// <summary>顶栏是单行三段式:左素材/规格 + 中四段视图胶囊 + 右退出,全部在同一条顶栏容器里。
    /// 2026-12-08 对齐 Max 监视器后,旧的「退出第一行、四段第二行」两行结构已被废弃。</summary>
    [Fact]
    public void The_top_bar_keeps_material_segments_and_exit_on_one_single_row()
    {
        var xaml = Xaml();

        int overlayAt = xaml.IndexOf("x:Name=\"VideoPreviewOverlay\"", StringComparison.Ordinal);
        Assert.True(overlayAt >= 0, "找不到 VideoPreviewOverlay");
        int topStart = xaml.IndexOf("x:Name=\"PreviewTopBarScroll\"", overlayAt, StringComparison.Ordinal);
        Assert.True(topStart > overlayAt, "顶栏应使用 PreviewTopBarScroll 做窄窗横向兜底");
        int topEnd = xaml.IndexOf("</ScrollViewer>", topStart, StringComparison.Ordinal);
        Assert.True(topEnd > topStart, "PreviewTopBarScroll 未闭合");
        var top = xaml.Substring(topStart, topEnd - topStart);

        // 单行:顶栏里所有内容都不写 Grid.Row；旧的“退出第一行 / 四段第二行”结构不许回来。
        Assert.DoesNotContain("Grid.Row=", top);
        Assert.DoesNotContain("Grid.ColumnSpan", top);

        // 三段式列: * | Auto | *。
        int defStart = top.IndexOf("<Grid.ColumnDefinitions>", StringComparison.Ordinal);
        Assert.True(defStart >= 0, "顶栏缺少列定义");
        int defEnd = top.IndexOf("</Grid.ColumnDefinitions>", defStart, StringComparison.Ordinal);
        Assert.True(defEnd > defStart, "顶栏列定义未闭合");
        var widths = Regex.Matches(top.Substring(defStart, defEnd - defStart),
                "<ColumnDefinition\\s+Width=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToArray();
        Assert.Equal(new[] { "*", "Auto", "*" }, widths);

        // 三段顺序:左素材(0) -> 中四段(1) -> 右退出(2)。
        int left = top.IndexOf("<Grid Grid.Column=\"0\"", StringComparison.Ordinal);
        int seg = top.IndexOf("x:Name=\"PreviewSegHost\"", StringComparison.Ordinal);
        int right = top.IndexOf("<Grid Grid.Column=\"2\"", StringComparison.Ordinal);
        Assert.True(left >= 0 && seg > left && right > seg,
            "顶栏顺序应为 左素材 | 中四段胶囊 | 右退出");

        var leftBlock = top.Substring(left, seg - left);
        Assert.Contains("EffectVideoCombo", leftBlock);
        Assert.Contains("PreviewName", leftBlock);
        Assert.Contains("PreviewMeta", leftBlock);

        var middle = top.Substring(seg, right - seg);
        Assert.Contains("Grid.Column=\"1\"", middle);
        foreach (var name in new[]
                 {
                     "SegViewOriginalBtn", "SegViewEffectBtn", "SegViewBothBtn", "SegViewSplitBtn",
                 })
        {
            Assert.Contains($"x:Name=\"{name}\"", middle);
        }
        Assert.Equal(4, Regex.Matches(middle, "Click=\"SegViewBtn_Click\"").Count);

        // 旧 RadioButtons 保留说明，不参与视图切换，也不单独占一行。
        Assert.Contains("x:Name=\"PreviewViewRadios\"", middle);
        Assert.Contains("Visibility=\"Collapsed\"", middle);
        Assert.DoesNotContain("PreviewViewRadios_SelectionChanged", middle);
        Assert.DoesNotContain("Grid.Row=", middle);
        var code = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Matches(@"_previewViewMode = idx;\s+ApplyPreviewView\(\);", code);

        var rightBlock = top.Substring(right);
        Assert.Contains("PreviewLoadWarn", rightBlock);
        Assert.Contains("Content=\"退出\"", rightBlock);
        Assert.Contains("PreviewClose_Click", rightBlock);
        Assert.DoesNotContain("Grid.Row=", rightBlock);
    }

    /// <summary>新版「2 层控制舱 (PreviewDeck) + 极简悬浮播控胶囊 (CompareBar)」：
    /// 倍速按钮组迁到 PreviewDeck 第 2 层右侧（同一横向 StackPanel，与缩放/循环同栏），
    /// 悬浮胶囊 CompareBar 只保留逐帧播控 + 进度条 + 等宽时间码（CmpTime 在进度条右侧第 3 列），
    /// 不再出现旧的 CmpBarScroll / 2×2 倍速。所有按钮事件保持原样。</summary>
    [Fact]
    public void The_four_speeds_share_one_row_and_the_time_code_stays_out_of_the_speed_group()
    {
        var xaml = Xaml();
        Assert.DoesNotContain("CmpBarScroll", xaml);

        // ---- 极简悬浮播控胶囊：CompareBar ----
        int capStart = xaml.IndexOf("x:Name=\"CompareBar\"", StringComparison.Ordinal);
        Assert.True(capStart > 0, "找不到悬浮播控胶囊 CompareBar");
        int capClose = xaml.IndexOf("x:Name=\"TrimTimeline\"", capStart, StringComparison.Ordinal);
        Assert.True(capClose > capStart, "CompareBar 未闭合");
        var capsule = xaml.Substring(capStart, capClose - capStart);

        Assert.DoesNotContain("CmpRate1Btn", capsule);
        Assert.DoesNotContain("CmpRate2Btn", capsule);
        Assert.DoesNotContain("CmpRate4Btn", capsule);
        Assert.DoesNotContain("CmpRate8Btn", capsule);
        var timeLine = capsule.Split('\n').FirstOrDefault(l => l.Contains("x:Name=\"CmpTime\""));
        Assert.NotNull(timeLine);
        Assert.Contains("Grid.Column=\"2\"", timeLine);
        Assert.DoesNotContain("Grid.Column=\"1\"", timeLine);
        int seek = capsule.IndexOf("x:Name=\"CmpSeek\"", StringComparison.Ordinal);
        int time = capsule.IndexOf("x:Name=\"CmpTime\"", StringComparison.Ordinal);
        Assert.True(seek > 0 && seek < time, "时间码应排在进度条右侧");
        foreach (var handler in new[]
                 {
                     "CmpStepBackBtn_Click", "CmpPlayBtn_Click", "CmpStepFwdBtn_Click",
                     "CmpSeek_ValueChanged", "CmpMute_Click",
                 })
        {
            Assert.Contains(handler, capsule);
        }

        // ---- 第 2 层控制舱：PreviewDeck（含 PreviewDeckScroll 窄窗横向兜底）----
        int deckStart = xaml.IndexOf("x:Name=\"PreviewDeck\"", StringComparison.Ordinal);
        Assert.True(deckStart > 0, "找不到 2 层控制舱 PreviewDeck");
        int deckEnd = xaml.IndexOf("<!-- ④", deckStart, StringComparison.Ordinal);
        Assert.True(deckEnd > deckStart, "PreviewDeck 未闭合");
        var deck = xaml.Substring(deckStart, deckEnd - deckStart);
        Assert.Contains("x:Name=\"PrevTimeline\"", deck);
        Assert.Contains("x:Name=\"PrevThumbs\"", deck);
        Assert.Contains("x:Name=\"PreviewDeckScroll\"", deck);

        int rate1 = deck.IndexOf("x:Name=\"CmpRate1Btn\"", StringComparison.Ordinal);
        int rate2 = deck.IndexOf("x:Name=\"CmpRate2Btn\"", StringComparison.Ordinal);
        int rate4 = deck.IndexOf("x:Name=\"CmpRate4Btn\"", StringComparison.Ordinal);
        int rate8 = deck.IndexOf("x:Name=\"CmpRate8Btn\"", StringComparison.Ordinal);
        Assert.True(rate1 > 0 && rate2 > rate1 && rate4 > rate2 && rate8 > rate4,
            "四档倍速缺失或顺序变了");

        // 2×2 的判据消失:2× 与 4× 之间不再隔着“闭合 StackPanel + 新开 StackPanel”。
        var between = deck.Substring(rate2, rate4 - rate2);
        Assert.DoesNotContain("</StackPanel>", between);
        Assert.DoesNotContain("<StackPanel", between);

        // 四档倍速共用一个横向 StackPanel，且时间码不在这个组里。
        int speedOpen = deck.LastIndexOf("<StackPanel", rate1, StringComparison.Ordinal);
        int speedClose = deck.IndexOf("</StackPanel>", rate8, StringComparison.Ordinal);
        Assert.True(speedOpen >= 0 && speedClose > rate8, "找不到倍速按钮组");
        var speedGroup = deck.Substring(speedOpen, speedClose - speedOpen);
        foreach (var name in new[] { "CmpRate1Btn", "CmpRate2Btn", "CmpRate4Btn", "CmpRate8Btn" })
        {
            Assert.Contains($"x:Name=\"{name}\"", speedGroup);
        }
        Assert.DoesNotContain("CmpTime", speedGroup);

        // 倍速组位于第 2 层右侧检视栏（Grid.Column="2"），与 ZoomSlider/LoopSegBtn 同栏。
        var rightColumn = deck.Substring(deck.IndexOf("<!-- 右：", StringComparison.Ordinal));
        Assert.Contains("CmpRate1Btn", rightColumn);
        Assert.Contains("ZoomSlider", rightColumn);
        Assert.Contains("ZoomResetBtn", rightColumn);
        Assert.Contains("LoopSegBtn", rightColumn);
        Assert.Contains("CmpStepBackBtn_Click", capsule);
        Assert.Equal(4, Regex.Matches(deck, "Click=\"CmpRate_Click\"").Count);
        foreach (var tag in new[] { "Tag=\"1\"", "Tag=\"0.5\"", "Tag=\"0.25\"", "Tag=\"0.125\"" })
        {
            Assert.Contains(tag, speedGroup);
        }
        foreach (var name in new[] { "CmpRate1Btn", "CmpRate2Btn", "CmpRate4Btn", "CmpRate8Btn" })
        {
            Assert.DoesNotContain(name, capsule);
        }
    }

    // ---------- 小工具 ----------

    private static string StripBom(string s) => s.Length > 0 && s[0] == '\uFEFF' ? s.Substring(1) : s;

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
