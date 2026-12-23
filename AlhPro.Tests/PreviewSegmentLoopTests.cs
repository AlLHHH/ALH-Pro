using AlhPro.Core;
using System;
using System.IO;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 预览选段循环契约（2026-12 新版）：
///   ① 段尾自动循环默认开启且有开关（LoopSegBtn）；
///   ② 条播放路径都守选段边界，成片播完回段首；
///   ③ 未生成结果时播放也只在选段内；
///   ④ 预览页保留一体化胶片缩略图轨；
///   ⑤ 关闭原生 IsLoopingEnabled，改由同步时钟单 Owner 热回绕；
///   ⑥ 回绕后的起跑线等待 + 500ms 静默窗防闪黑。
/// </summary>
public class PreviewSegmentLoopTests
{
    private static string Xaml() => ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
    private static string Cs() => ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs").Replace("\r\n", "\n");

    [Fact]
    public void Segment_loop_is_on_by_default_and_has_a_switch()
    {
        string x = Xaml(), cs = Cs();
        Assert.Contains("x:Name=\"LoopSegBtn\"", x, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"True\"", x, StringComparison.Ordinal);
        Assert.Contains("Click=\"LoopSeg_Click\"", x, StringComparison.Ordinal);
        Assert.Contains("private bool _loopSeg = true;", cs, StringComparison.Ordinal);
        Assert.Contains("_loopSeg = LoopSegBtn?.IsChecked == true;", cs, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_playback_paths_enforce_the_segment_bounds()
    {
        string cs = Cs();
        Assert.Contains("private bool EnforceSegmentBounds(", cs, StringComparison.Ordinal);
        // 单播/对比播控路径和双视口路径都守选段边界。
        Assert.Contains("EnforceSegmentBounds(_barMpCache", cs, StringComparison.Ordinal);
        Assert.Contains("EnforceSegmentBounds(origMp", cs, StringComparison.Ordinal);
        // 对比视图成片播到片尾要回段首，且带「每段一次」武装锁与冷却。
        Assert.Contains("bool loop = _loopSeg && atEnd && (clipPlaying || _cmpSegPlayedToEnd)", cs, StringComparison.Ordinal);
        Assert.Contains("if (!_cmpSingle) return;", cs, StringComparison.Ordinal);
        Assert.Contains("if (_instantPairActive || !EnforceSegmentBounds(_barMpCache", cs, StringComparison.Ordinal);
        Assert.Contains("&& _cmpWrapArmed && Environment.TickCount64 - _cmpLastWrapAt >= 320;", cs, StringComparison.Ordinal);
        Assert.Contains("s.Position = TimeSpan.Zero;", cs, StringComparison.Ordinal);
    }

    [Fact]
    public void Playing_before_any_result_stays_inside_the_selection()
    {
        string cs = Cs();
        int a = cs.IndexOf("private bool EnforceSegmentBounds(", StringComparison.Ordinal);
        int b = cs.IndexOf("private void LoopSeg_Click(", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, "EnforceSegmentBounds 定义区没找到，契约失效。");
        string block = cs.Substring(a, b - a);
        // 段外播放 -> 拉回段首，而不是让原片从头播到尾。
        Assert.Contains("pos < segStart - 0.35", block, StringComparison.Ordinal);
        // 原片轴 = 预览起点；成片轴 = 0。
        Assert.Contains("double segStart = sourceAxis ? EffectiveOrigStart : 0;", block, StringComparison.Ordinal);
        // 不循环就停住，不许越过选区。
        Assert.Contains("mp.Pause();", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_page_keeps_the_thumbnail_strip()
    {
        string x = Xaml(), cs = Cs();
        Assert.Contains("x:Name=\"PrevTimeline\"", x, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PrevThumbs\"", x, StringComparison.Ordinal);
        Assert.Contains("TimelineThumbCount", cs, StringComparison.Ordinal);
        Assert.Contains("EnsureTimelineThumbsAsync", cs, StringComparison.Ordinal);
        Assert.Contains("await RunFfmpegQuietAsync(", cs, StringComparison.Ordinal);
    }

    [Fact]
    public void Native_IsLoopingEnabled_is_disabled_for_single_owner_hot_wrap()
    {
        string cs = Cs();
        int at = cs.IndexOf("private void LoopSeg_Click(", StringComparison.Ordinal);
        Assert.True(at >= 0);
        int end = cs.IndexOf("private ", at + 20, StringComparison.Ordinal);
        string body = end > at ? cs.Substring(at, end - at) : cs.Substring(at, 2500);
        Assert.Contains("单 owner", body, StringComparison.OrdinalIgnoreCase);
        // 原生循环始终关闭，由同步时钟统一回绕。
        Assert.Contains("BothPlayerL.MediaPlayer.IsLoopingEnabled = false;", body, StringComparison.Ordinal);
        Assert.Contains("BothPlayerR.MediaPlayer.IsLoopingEnabled = false;", body, StringComparison.Ordinal);
        Assert.Contains("CmpPlayerBottom.MediaPlayer.IsLoopingEnabled = false;", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Hot_wrap_waits_at_start_line_and_keeps_500ms_quiet_window()
    {
        string cs = Cs();
        // 双视口起跑线等待：左栏归零暂停，等右栏 75fps 主时钟 >=0.02s 或 350ms 超时。
        Assert.Contains("leftWaitStartAt = nowBoth;", cs, StringComparison.Ordinal);
        Assert.Contains("PreviewPairClock.CanResumeOriginal(rRel, num3, nowBoth - leftWaitStartAt)", cs, StringComparison.Ordinal);
        Assert.Contains("bool inBothWrapQuiet = (nowBoth - _bothLastWrapAt) < 500;", cs, StringComparison.Ordinal);
        // 分界线起跑线等待：顶栏等底栏主时钟出帧。
        Assert.Contains("bottomWaitStartAt = nowSplit;", cs, StringComparison.Ordinal);
        Assert.Contains("num2 >= 0.02 || (nowSplit - bottomWaitStartAt) >= 350", cs, StringComparison.Ordinal);
        Assert.Contains("nowSplit - _splitLastWrapAt >= 500", cs, StringComparison.Ordinal);
        // 对比看门狗同样 500ms 静默窗内不改倍率/不硬对齐。
        Assert.Contains("bool inCmpWrapQuiet = (nowTick - _cmpLastWrapAt) < 500;", cs, StringComparison.Ordinal);
        Assert.Contains("if (!inCmpWrapQuiet)", cs, StringComparison.Ordinal);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string probe = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(probe)) return File.ReadAllText(probe);
            dir = Path.GetFullPath(Path.Combine(dir, ".."));
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }
}
