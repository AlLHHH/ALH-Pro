using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 预览双路同步契约（2026-12 对齐专业版新架构）。
///
/// 旧版「遮罩双播放器 + 暂停态周期硬对齐 RealignMaskIfIdle」的字面量断言已淘汰；
/// 新架构的核心是：
///   ① 对齐原片短片（BuildAlignedOrigPreviewClipAsync / _effOrigClipPath）让原片与成片同轴同帧；
///   ② 常驻同步双流瞬切（_instantPairActive / PreviewPlayer + EffectPlayer）；
///   ③ 两者同时用 BothViewports 原生双视口（BothPlayerL/R）；
///   ④ 双路保持设定速度，不做周期 seek；
///   ⑤ 单 Owner 热回绕：段尾同拍回卷 + 起跑线等待 + 500ms 静默窗防闪黑；
///   ⑥ 定位合并器按播放器分槽（SeekCoalescer）。
/// </summary>
public class PreviewPairSyncTests
{
    // ---------- ① 对齐原片短片 + 常驻双流瞬切 ----------

    [Fact]
    public void Aligned_original_clip_and_persistent_dual_stream_enable_instant_switch()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        Assert.Contains("private static async Task<string?> BuildAlignedOrigPreviewClipAsync(", code);
        Assert.Contains("producedOrig = await BuildAlignedOrigPreviewClipAsync(", code);
        Assert.Contains("private bool HasAlignedOrigClip =>", code);
        Assert.Contains("private double EffectiveOrigStart => HasAlignedOrigClip ? 0.0 : PlaybackStart;", code);
        Assert.Contains("private string EffectiveOrigSourcePath => HasAlignedOrigClip ? _effOrigClipPath! : (_previewItem?.Path ?? \"\");", code);

        // 有成片时 原片(0)/效果(1)/左右(3) 共用常驻同步双流，0ms 瞬切、不重新装片。
        Assert.Contains("bool useInstantPair = !_trimMode && flag && (num == 0 || num == 1 || num == 3);", code);
        Assert.Contains("_instantPairActive = useInstantPair;", code);
        Assert.Contains("private void SyncInstantPairPositionAndState(double relSec, bool play)", code);
        Assert.Contains("SyncInstantPairPositionAndState(resumeT, resumePlay);", code);
        Assert.Contains("bool seamlessInstantSwitch = useInstantPair && wasInstantPair", code);
        Assert.Contains("keepA = PreviewPlayer;", code);
        Assert.Contains("keepB = EffectPlayer;", code);
        Assert.Contains("常驻同步双流", ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        // 退出清理时删掉对齐原片短片，不泄漏临时文件。
        Assert.Contains("string? effOrigClipPath = _effOrigClipPath;", code);
        Assert.Contains("TryDeleteTempFile(effOrigClipPath)", code);
    }

    // ---------- ② BothViewports 原生双视口 ----------

    [Fact]
    public void Both_viewports_run_two_native_players_and_disable_native_loop()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        Assert.Contains("x:Name=\"BothViewports\"", xaml);
        Assert.Contains("x:Name=\"BothColL\" Width=\"*\"", xaml);
        Assert.Contains("x:Name=\"BothColR\" Width=\"*\"", xaml);
        Assert.Contains("x:Name=\"BothPlayerL\"", xaml);
        Assert.Contains("x:Name=\"BothPlayerR\"", xaml);

        Assert.Contains("private bool ApplyBothMode(bool on)", code);
        Assert.Contains("BothViewports.Visibility = ((!on) ? Visibility.Collapsed : Visibility.Visible);", code);
        Assert.Contains("if (BothPlayerL != null && BothPlayerL.MediaPlayer == null", code);
        Assert.Contains("if (BothPlayerR != null && BothPlayerR.MediaPlayer == null", code);
        // 进 A/B 时原生循环必须关掉，统一由同步时钟驱动回绕，禁止单边抢跑频闪。
        Assert.Contains("mediaPlayer4.IsLoopingEnabled = false;", code);
        Assert.Contains("mediaPlayer5.IsLoopingEnabled = false;", code);
        Assert.Contains("StartBothSync", ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
    }

    // ---------- ③ 双路使用同一倍率，单独采样偏差 ----------

    [Fact]
    public void Both_players_keep_the_user_rate_when_sampling_drift()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        int at = code.IndexOf("private void ObservePairClock(", StringComparison.Ordinal);
        Assert.True(at > 0, "找不到 ObservePairClock");
        int end = code.IndexOf("\n\tprivate ", at + 10, StringComparison.Ordinal);
        Assert.True(end > at, "找不到 ObservePairClock 方法结体");
        var body = code.Substring(at, end - at);

        Assert.Contains("double want = left.Position.TotalSeconds - EffectiveOrigStart;", body);
        Assert.Contains("double signed = actual - want;", body);
        Assert.Contains("clock.Observe(signed, Environment.TickCount64);", body);
        Assert.DoesNotContain("baseRate *", body);
        Assert.Contains("SetPlayerRate(left, baseRate);", body);
        Assert.Contains("SetPlayerRate(right, baseRate);", body);
        // 偏差采样不写 Position（那会 flush 解码器 100~300ms 造成卡顿/闪黑）。
        Assert.DoesNotContain(".Position =", body);
        Assert.Contains("_bothClock.NeedsRealignment", code);

        // 双视口与对比看门狗都真的调用它。
        Assert.Contains("ObservePairClock(playbackSession, playbackSession2, (_cmpRate > 0.0) ? _cmpRate : 1.0);", code);
        Assert.Contains("ObservePairClock(mediaPlaybackSession2, mediaPlaybackSession, baseRate, isCmp: true);", code);
        Assert.Contains("private void SyncBothRateOnly(MediaPlayer? left, MediaPlayer? right)", code);
    }

    // ---------- ④ 单 Owner 热回绕防闪黑 ----------

    [Fact]
    public void Single_owner_hot_wrap_arms_once_and_uses_quiet_window()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        // 每段只回绕一次（武装锁），且有 320ms 冷却。
        Assert.Contains("_cmpWrapArmed = true;", code);
        Assert.Contains("bool shouldWrap = _loopSeg && _cmpUserPlaying && (effWrapped || srcWrapped || (nearEnd && _cmpWrapArmed)) && (nowTick - _cmpLastWrapAt >= 320);", code);
        Assert.Contains("_cmpWrapArmed = false;", code);
        Assert.Contains("_bothWrapArmed = false;", code);
        Assert.Contains("_splitWrapArmed = false;", code);
        // 回绕在撞到 MediaEnded 前同拍热回绕，保持 Playing 态。
        Assert.Contains("在真正撞到 MediaEnded（卸载解码表面闪黑）前同拍双路热回绕，保持 Playing 态", ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        Assert.Contains("bool inCmpWrapQuiet = (nowTick - _cmpLastWrapAt) < 500;", code);
        Assert.Contains("bool inBothWrapQuiet = (nowBoth - _bothLastWrapAt) < 500;", code);
        Assert.Contains("[双视口] 段尾同拍回绕", code);
        // 对齐片一起恢复，后备原片需等待主时钟离开旧片尾。
        Assert.Contains("bool pairedStart = HasAlignedOrigClip && !rNativeWrapped;", code);
        Assert.Contains("if (pairedStart) mediaPlayer2.Pause();", code);
        Assert.Contains("leftWaitStartAt = nowBoth;", code);
        Assert.Contains("PreviewPairClock.CanResumeOriginal(rRel, num3, nowBoth - leftWaitStartAt)", code);
        Assert.Contains("bottomWaitStartAt = nowSplit;", code);
        Assert.Contains("num2 >= 0.02 || (nowSplit - bottomWaitStartAt) >= 350", code);
        Assert.Contains("nowSplit - _splitLastWrapAt >= 500", code);
    }

    [Fact]
    public void Applying_user_speed_only_writes_a_changed_rate_and_targets_the_visible_pair()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        int at = code.IndexOf("private void ApplyCmpRateToAll(", StringComparison.Ordinal);
        int end = code.IndexOf("private void ApplyMuteState(", at, StringComparison.Ordinal);
        var body = code[at..end];
        Assert.Contains("else if (_compareMode || _instantPairActive)", body);
        foreach (var element in new[] { "PreviewPlayer", "EffectPlayer", "BothPlayerL", "BothPlayerR" })
            Assert.Contains("ApplyCmpRate(" + element + "?.MediaPlayer);", body);
        Assert.Contains("if (Math.Abs(num - _cmpRate) < 0.001)", code);
        Assert.DoesNotContain("if (!force && Math.Abs(num - _cmpRate)", code);
    }

    [Fact]
    public void Replacing_a_source_in_an_instant_view_keeps_the_shared_players_and_watchdog()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        Assert.Contains("bool sharedPair = _compareMode || _instantPairActive;", code);
        Assert.Contains("(sharedPair ? PreviewPlayer : _srcPlayer)?.MediaPlayer", code);
        Assert.Contains("sharedPair ? (_barOnOriginal ? PreviewPlayer : EffectPlayer)?.MediaPlayer", code);
        Assert.DoesNotContain("SetCompareSync(_compareMode);", code);
        Assert.Contains("SetCompareSync(_compareMode || _instantPairActive);", code);
        Assert.Contains("ResetPairPositionHistory();", code);
    }

    [Fact]
    public void Old_sessions_are_detached_and_dual_playback_callbacks_cannot_rewind_either_player()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        Assert.Contains("old.PositionChanged -= ComparePositionChanged;", code);
        Assert.Contains("old.PlaybackStateChanged -= CompareStateChanged;", code);
        int start = code.IndexOf("private void ComparePositionChanged(", StringComparison.Ordinal);
        int single = code.IndexOf("if (!_cmpSingle) return;", start, StringComparison.Ordinal);
        int state = code.IndexOf("private void CompareStateChanged(", single, StringComparison.Ordinal);
        int end = code.IndexOf("private bool PowerShellHintDue()", state, StringComparison.Ordinal);
        foreach (var body in new[] { code[start..single], code[state..end] })
        {
            Assert.Contains("!ReferenceEquals(s, _observedCompareSession)", body);
            Assert.Contains("UserSeeking", body);
            Assert.DoesNotContain(".Position =", body);
            Assert.DoesNotContain(".PlaybackRate =", body);
            Assert.DoesNotContain(".Play();", body);
            Assert.DoesNotContain(".Pause();", body);
        }
        Assert.Contains("(_maskSplitActive ? clipPos : (EffectiveOrigStart + clipPos))", code);
        Assert.Contains("_cmpLastEffRel = _cmpLastSrcRel = _bothLastLRel = _bothLastRRel = -1;", code);
    }

    [Fact]
    public void Delayed_seek_checks_the_source_view_revision_and_paused_state_before_writing()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        int at = code.IndexOf("private async Task VerifySeekOnceAsync(", StringComparison.Ordinal);
        Assert.True(at > 0);
        int end = code.IndexOf("\n\tprivate ", at + 10, StringComparison.Ordinal);
        var body = code[at..end];
        Assert.Contains("generation != _previewLoadGen || view != _viewGen || _cmpSeekDrag", body);
        Assert.Contains("!_seeks.CanVerify(mp, revision)", body);
        Assert.Contains("!ReferenceEquals(source, mp.Source)", body);
        Assert.Contains("session.PlaybackState == MediaPlaybackState.Paused", body);
        Assert.Contains("if (UserSeeking) return;", code);
        Assert.Contains("if (!_compareMode || _bothMode || UserSeeking)", code);
        Assert.DoesNotContain("s.Position = TimeSpan.FromSeconds(Math.Clamp(wantPos", code);
    }

    // ---------- ⑤ 定位合并：按播放器分槽 ----------

    [Fact]
    public void Seek_coalescing_is_per_player_not_one_global_slot()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        // 旧全局槽字段彻底消失
        Assert.DoesNotContain("_seekWantMp", code);
        Assert.DoesNotContain("_seekWantSec", code);
        Assert.DoesNotContain("_seekInFlight", code);
        Assert.DoesNotContain("_seekBeforePos", code);

        Assert.Contains("private readonly AlhPro.Core.SeekCoalescer _seeks = new AlhPro.Core.SeekCoalescer(110L, 900L);", code);
        Assert.Contains("SeekCoalescer.Decision.ApplyNow", code);
        Assert.Contains("_seeks.TakeAnyWant()", code);
        Assert.Contains("_seeks.NotePosition(", code);
        Assert.Contains("_seeks.Request(mp, seconds, verify, Environment.TickCount64, beforePos, immediate)", code);
        Assert.Contains("if (_seeks.Request(", code);
        Assert.Contains("else", code);
        Assert.Contains("StartSeekTimer();", code);

        Assert.Contains("private void NoteSeekMaybeLanded(MediaPlayer? mp, double pos)", code);
        Assert.Contains("NoteSeekMaybeLanded(_cmpPosMpCache, clipPos)", code);
        Assert.Contains("NoteSeekMaybeLanded(_barMpCache, pos)", code);
        Assert.Contains("private void FlushPendingSeeks()", code);
        Assert.Contains("SubmitSeek(mp, item.Seconds, item.Verify, immediate: true);", code);
        // 真正 Position= 投到 Low 优先级队列，输入回调里不直接 flush 解码器。
        Assert.Contains("DispatcherQueuePriority.Low", code);
    }

    // ---------- ⑥ 播放器引用重抓（防孤儿会话）----------

    [Fact]
    public void Player_references_are_recaptured_after_source_changes()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        Assert.Contains("private void RecacheMediaRefs(string why)", code);
        Assert.Contains("private bool RefsLookStale(MediaPlayer? liveOrig, MediaPlaybackSession? liveOrigSession, MediaPlayer? liveEff, MediaPlaybackSession? liveEffSession, double liveBarDur)", code);
        Assert.Contains("if (num > 0.05 && num2 <= 0.05)", code);
        Assert.Contains("if (_cmpPosMpCache == null && liveEff != null)", code);
        Assert.Contains("if (_barMpCache == null && liveBarDur > 0.05)", code);
        Assert.Contains("if (tickCount - _lastRefHealAt > 2000)", code);
        foreach (var site in new[]
                 {
                     "RecacheMediaRefs(\"成片条装片后\");",
                     "RecacheMediaRefs(\"常驻瞬切双流装原片后\");",
                     "RecacheMediaRefs(\"没结果时的对比视图装原片后\");",
                     "RecacheMediaRefs(\"两文件并排装上原片后\");",
                     "RecacheMediaRefs(\"裁剪页装原片后\");",
                 })
            Assert.Contains(site, code);
        // 对账发现缓存与活体不一致时重抓
        Assert.Contains("RecacheMediaRefs(\"看门狗对账:缓存引用与活体不一致\");", code);
    }

    // ---------- ⑦ 起播/暂停/倍率路径（回归保留）----------

    [Fact]
    public void Pause_and_mode_switches_stop_or_release_all_players()
    {
        var code = StripComments(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        // 暂停非活动播放器时覆盖六条播放器（含 BothPlayerL/R）
        Assert.Contains("MediaPlayerElement?[] all = { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom, BothPlayerL, BothPlayerR };", code);
        Assert.Contains("internal void PauseAllForPageLeave()", code);
        Assert.Contains("视频页离开:已暂停全部预览播放器并停止预览定时器", code);
        // 退出预览：先停四路 + 清 Source，再关双视口/分屏与定时器、释放播放条同步。
        Assert.Contains("MediaPlayerElement[] array = new MediaPlayerElement[4] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom };", code);
        Assert.Contains("ApplyBothMode(on: false);", code);
        Assert.Contains("ApplySplitMode(on: false);", code);
        Assert.Contains("StopBothSync();", code);
        Assert.Contains("StopSplitSync();", code);
        Assert.Contains("EnsureCompareWatchdog(on: false);", code);
        Assert.Contains("ReleaseBarSync();", code);
    }

    // ---------- 工具 ----------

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
