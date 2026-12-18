using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 预览播放诊断与防闪黑契约（2026-12 对齐专业版新同步架构）。
///
/// 旧版「遮罩双播放器 + 暂停态周期硬对齐 RealignMaskIfIdle」的硬对齐/死变量历史断言已淘汰；
/// 现在钉住的是新架构真正依赖的可观测性：
///   · 起播首帧用 CompositionTarget.Rendering（~16ms）测量，不再退回 250ms 事件地板；
///   · 地面数据无条件、节流上报，能看到回调频率/漂移/同步动作/倍率写入；
///   · 起播路径分步计时 + 倍率写入可见；
///   · 热回绕与 PLL 同步的防闪黑静默窗/起跑线等待/大漂移纠偏诊断可核对。
/// </summary>
public class PreviewPlaybackDiagnosticsTests
{
    /// <summary>首帧延迟量程必须比 PositionChanged 的 ~250ms 节拍细，并且用完摘掉渲染监听。</summary>
    [Fact]
    public void First_frame_latency_beats_the_250ms_event_floor()
    {
        var src = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var code = StripComments(src);

        Assert.Contains("PlayWatchArmFirstFrame()", code);
        Assert.Contains("CompositionTarget.Rendering += _frameTick;", code);
        Assert.Contains("CompositionTarget.Rendering -= _frameTick;", code);
        Assert.Contains("④点下去→位置开始前进 {tickCount - _playT0} ms", code);
        // 四条播放器一起盯（first-fire 胜出）
        Assert.Contains("private MediaPlaybackSession? FrameWatchSession(int i)", code);
        Assert.Contains("0 => EffectPlayer?.MediaPlayer,", code);
        Assert.Contains("_ => CmpPlayerBottom?.MediaPlayer,", code);
        // 快照按下那一刻的位置：只有越过它才算“开始走”
        Assert.Contains("_framePos0[i] = FrameWatchSession(i)?.Position.TotalSeconds ?? (-1.0);", code);
        Assert.Contains("num > _framePos0[j] + 0.001", code);
        // 超时自摘（5 秒后不再占每个渲染帧）
        Assert.Contains("_frameWatchDeadline = _playT0 + 5000;", code);
        // 不许退回不触发的事件方案
        Assert.DoesNotContain("mp.VideoFrameAvailable +=", code);
        Assert.DoesNotContain("VideoFrameAvailable", code);
        // 旧口径 ③ 保留但标明量程地板，不许再被当成延迟数字引用
        Assert.Contains("PositionChanged 200~250ms 节拍限制,只能当地板看", code);
    }

    /// <summary>地面数据必须无条件节流上报，并带上渲染轴与诊断动作。</summary>
    [Fact]
    public void Playback_ground_data_is_logged_unconditionally()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        int ev = code.IndexOf("_cmpPosEvents++;", StringComparison.Ordinal);
        int branch = code.IndexOf("if (!_cmpSingle)", ev, StringComparison.Ordinal);
        Assert.True(ev > 0, "找不到位置回调计数器");
        Assert.True(branch > ev, "计数器必须在进入同步分支之前");

        Assert.Contains("private void MaybeLogGroundData(string from,", code);
        Assert.Contains("MaybeLogGroundData(\"位置回调\"", code);
        Assert.Contains("MaybeLogGroundData(\"看门狗\"", code);

        foreach (var token in new[]
                 {
                     "[地面] 预览播放({from}):位置回调 {_cmpPosEvents} 次/5s",
                     "遮罩={_maskSplitActive}", "片段[", "原片[", "漂移 {value2:0}ms",
                     "进同步分支={_cmpSyncBranchEntered}", "同步动作={_cmpSyncAction}",
                     "倍率写入/跳过 {_rateWrites}/{_rateSkip}",
                     "上次位置回调 {((_cmpPosLastAt == 0L) ? (-1) : (tickCount - _cmpPosLastAt))} ms 前"
                 })
            Assert.Contains(token, code);
        // 打完清零（否则下一行报的是累计值）
        Assert.Contains("_cmpPosEvents = 0L;", code);
        Assert.Contains("_rateWrites = 0L;", code);
        Assert.Contains("_rateSkip = 0L;", code);
    }

    /// <summary>起播路径必须分步计时；倍率写入/跳过都可见，且带写耗时 + 起播累计。</summary>
    [Fact]
    public void Play_path_is_step_timed_and_rate_writes_are_visible()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        Assert.Contains("private void PlayWatchStep(string what)", code);
        Assert.Contains("· 起播分步[{what}] 累计 {num} ms", code);
        Assert.Contains("if (num > 30)", code);
        Assert.Contains("AppLogger.Info($\"[性能] {_playTag}:· 起播分步[{what}] 累计 {num} ms\");", code);

        Assert.Contains("PlayWatchStep(\"单播放器·已给按钮反馈\")", code);
        Assert.Contains("PlayWatchStep(\"单播放器·片尾归零(seek)\")", code);
        Assert.Contains("PlayWatchStep(\"单播放器·补倍率(可能触发管线重定时)\")", code);
        Assert.Contains("PlayWatchStep(\"单播放器·Play() 返回\")", code);
        Assert.Contains("PlayWatchStep(\"左右对比·补倍率(可能触发管线重定时)\")", code);
        Assert.Contains("PlayWatchStep(\"左右对比·两条 Play() 返回\")", code);

        Assert.Contains("_rateSkip++;", code);
        Assert.Contains("_rateWrites++;", code);
        Assert.Contains("[性能] 倍率写入 {MpName(mp)} {value:0.###}→{_cmpRate:0.###} · 写耗时 ", code);
        Assert.Contains("起播累计 {(_playWatch ? (Environment.TickCount64 - _playT0) : (-1))} ms", code);
        Assert.Contains("倍率写入/跳过 {_rateWrites}/{_rateSkip}", code);
        Assert.Contains("private string MpName(MediaPlayer? mp)", code);
    }

    /// <summary>防闪黑诊断：热回绕、500ms 静默窗、起跑线等待与大漂移纠偏动作都可核对。</summary>
    [Fact]
    public void Hot_wrap_and_anti_flash_diagnostics_are_present()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        // 单播/对比看门狗：回绕后 500ms 静默窗内不改倍率/不硬对齐
        Assert.Contains("bool inCmpWrapQuiet = (nowTick - _cmpLastWrapAt) < 500;", code);
        Assert.Contains("if (!inCmpWrapQuiet)", code);
        // 双视口：热回绕 + 1000ms 掉队拉起 + 500ms 静默窗
        Assert.Contains("[双视口] 段尾同拍回绕", code);
        Assert.Contains("bool inBothWrapQuiet = (nowBoth - _bothLastWrapAt) < 500;", code);
        Assert.Contains("double wantL = origBase + Math.Clamp(rRel, 0.0, Math.Max(0.0, num3 - 0.03));", code);
        Assert.Contains("_cmpSyncAction = \"大漂移一次性硬对齐\";", code);
        Assert.Contains("[双视口] 掉队拉起 L停={leftStopped} R停={rightStopped}", code);
        Assert.Contains("_cmpSyncAction = \"重启起播(掉队拉起)\";", code);
        // 分界线：起跑线等待主时钟出帧（>=0.02s 或 350ms 超时）+ 500ms 静默窗
        Assert.Contains(">= 0.02 || (nowSplit - bottomWaitStartAt) >= 350", code);
        Assert.Contains("nowSplit - _splitLastWrapAt >= 500", code);
        // 双视口/分界线起跑线字段在源码中真实存在
        Assert.Contains("leftWaitStartAt = nowBoth;", code);
        Assert.Contains("bottomWaitStartAt = nowSplit;", code);
    }

    private static string StripComments(string text)
        => string.Join("\n", text.Split('\n').Where(l => !l.TrimStart().StartsWith("//")));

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
