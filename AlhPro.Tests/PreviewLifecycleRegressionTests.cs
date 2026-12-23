using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>【2026-12-18 · Item 31 Wave 2 Lane 4】视频预览生命周期 3 条 P1 + 4 条 P2 与输出目录提示回归契约。
/// 只读源码文本做契约断言，不启动 WinUI、不抢桌面焦点：
///  - P1-1 切换素材清理旧预览 + ApplyPreviewView 校验 _effForPath 归属；
///  - P1-2 关闭预览/离页后自动预览、起播与 ApplyPreviewView 受 IsPreviewOverlayActive 守卫，Unloaded 无条件停定时器/取消任务；
///  - P1-3 对齐原片阶段取消清理半成品并重新上抛，交付播放前再次校验取消/可见性；
///  - P2-1 keepOld 切源后再删旧成片与旧对齐片；
///  - P2-2 SeekCoalescer 槽位清空与旧 MediaPlayer 脱离释放；
///  - P2-3 隐藏日志面板短路 UI 日志写入与滚动入队；
///  - P2-4 CanRunPreview 统一守卫主按钮与空状态卡片按钮三入口；
///  - 视频输出目录不可用时给出可见弹窗提示而非静默 return。</summary>
public class PreviewLifecycleRegressionTests
{
    // ---------- P1-1 ----------

    [Fact]
    public void P1_1_switching_effect_video_cleans_old_preview_and_apply_view_checks_result_owner()
    {
        var code = CodeOnly(ReadVideoCode());

        string select = ExtractMethod(code, "private async void EffectVideoCombo_SelectionChanged(");
        Assert.Contains("StringComparison.OrdinalIgnoreCase", select);
        Assert.Contains("_effForPath", select);
        Assert.Contains("staleResult", select);
        Assert.Contains("_effCts?.Cancel()", select);
        Assert.Contains("await OpenPreviewPageAsync(it);", select);
        select = ExtractMethod(code, "private async Task OpenPreviewPageAsync(");
        Assert.Contains("CleanupEffectResult();", select);
        int cleanupAt = select.IndexOf("CleanupEffectResult();", StringComparison.Ordinal);
        int initAt = select.IndexOf("await InitEffectForAsync(item);", StringComparison.Ordinal);
        Assert.True(cleanupAt > 0 && initAt > cleanupAt, "切素材必须先清理旧预览结果，再初始化新素材");
        Assert.Contains("ApplyPreviewView();", select);

        string apply = ExtractMethod(code, "private void ApplyPreviewView()");
        int bodyAt = apply.IndexOf("int num = Math.Clamp(_previewViewMode, 0, 3);", StringComparison.Ordinal);
        Assert.True(bodyAt > 0, "ApplyPreviewView 缺少主体标记");
        string entry = apply.Substring(0, bodyAt);
        Assert.Contains("_effForPath", entry);
        Assert.Contains("_previewItem == null", entry);
        Assert.Contains("_previewItem?.Path", entry);
        Assert.Contains("_previewItem.Path", entry);
        Assert.Contains("StringComparison.OrdinalIgnoreCase", entry);
        Assert.Contains("CleanupEffectResult();", entry);
        int ownerAt = entry.IndexOf("_effForPath", StringComparison.Ordinal);
        int cleanupEntryAt = entry.IndexOf("CleanupEffectResult();", StringComparison.Ordinal);
        Assert.True(ownerAt >= 0 && cleanupEntryAt > ownerAt, "归属不匹配时必须先 CleanupEffectResult 再渲染");
        Assert.Contains("if (!IsPreviewOverlayActive)", entry);
    }

    // ---------- P1-2 ----------

    [Fact]
    public void P1_2_hidden_or_unloaded_preview_guards_auto_preview_playback_and_stops_timers_unconditionally()
    {
        var code = CodeOnly(ReadVideoCode());

        // 统一可见性判据：预览层可见 + 页面已加载 + 未被祖先隐藏。
        int propAt = code.IndexOf("private bool IsPreviewOverlayActive", StringComparison.Ordinal);
        Assert.True(propAt > 0, "找不到 IsPreviewOverlayActive 属性");
        int propEnd = code.IndexOf("private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seekTimer;", propAt, StringComparison.Ordinal);
        Assert.True(propEnd > propAt, "找不到 IsPreviewOverlayActive 属性结束位置");
        string prop = code.Substring(propAt, propEnd - propAt);
        Assert.Contains("VideoPreviewOverlay.Visibility == Visibility.Visible", prop);
        Assert.Contains("IsLoaded", prop);
        Assert.Contains("!IsHiddenByAncestor(VideoPreviewOverlay)", prop);

        // MarkPreviewDirty 入口与自动预览 Tick 都受 IsPreviewOverlayActive 守卫。
        string mark = ExtractMethod(code, "private void MarkPreviewDirty()");
        Assert.Contains("_effDirty = true;", mark);
        int markGuard = mark.IndexOf("if (!IsPreviewOverlayActive)", StringComparison.Ordinal);
        Assert.True(markGuard > 0, "MarkPreviewDirty 缺少可见性守卫");
        int markStop = mark.IndexOf("_autoPreviewTimer?.Stop();", markGuard, StringComparison.Ordinal);
        Assert.True(markStop > markGuard, "隐藏时 MarkPreviewDirty 必须停掉旧的自动预览定时器");
        int tickAt = mark.IndexOf("_autoPreviewTimer.Tick +=", StringComparison.Ordinal);
        Assert.True(tickAt > 0, "找不到自动预览 Tick");
        string tick = mark.Substring(tickAt);
        int tickGuard = tick.IndexOf("if (!IsPreviewOverlayActive)", StringComparison.Ordinal);
        Assert.True(tickGuard > 0, "自动预览 Tick 缺少可见性守卫");
        int startAt = tick.IndexOf("StartEffectPreviewAsync(", StringComparison.Ordinal);
        Assert.True(startAt < 0 || tickGuard < startAt, "自动预览 Tick 必须先判可见性再启动预览");

        // PlayEffectResult 与 ApplyPreviewView 在入口拦截隐藏/离页。
        string play = ExtractMethod(code, "private void PlayEffectResult(string path)");
        int playGuard = play.IndexOf("if (!IsPreviewOverlayActive)", StringComparison.Ordinal);
        int modeAt = play.IndexOf("_previewViewMode = Math.Clamp(_previewViewMode, 0, 3);", StringComparison.Ordinal);
        Assert.True(playGuard > 0 && modeAt > playGuard, "PlayEffectResult 必须在切视图/起播前判可见性");

        string apply = ExtractMethod(code, "private void ApplyPreviewView()");
        int applyGuard = apply.IndexOf("if (!IsPreviewOverlayActive)", StringComparison.Ordinal);
        int applyBody = apply.IndexOf("int num = Math.Clamp(_previewViewMode, 0, 3);", StringComparison.Ordinal);
        Assert.True(applyGuard > 0 && applyBody > applyGuard, "ApplyPreviewView 必须在渲染/起播前判可见性");

        // Unloaded 在 overlay 可见性早退之前无条件停定时器并取消在飞任务。
        string unloaded = ExtractBlockAfter(code, "this.Unloaded += (_, _) =>");
        int stop = unloaded.IndexOf("_autoPreviewTimer?.Stop()", StringComparison.Ordinal);
        int cancel = unloaded.IndexOf("_effCts?.Cancel()", StringComparison.Ordinal);
        int visibilityReturn = unloaded.IndexOf(
            "if (VideoPreviewOverlay?.Visibility != Visibility.Visible) return;", StringComparison.Ordinal);
        Assert.True(stop >= 0, "Unloaded 缺少 _autoPreviewTimer?.Stop()");
        Assert.True(cancel >= 0, "Unloaded 缺少 _effCts?.Cancel()");
        Assert.True(visibilityReturn > stop && visibilityReturn > cancel,
            "Unloaded 必须在可见性早退前无条件停定时器/取消任务");
        Assert.Contains("PreviewClose_Click(this, new RoutedEventArgs());", unloaded);
    }

    // ---------- P1-3 ----------

    [Fact]
    public void P1_3_aligned_original_clip_cancellation_rethrows_cleans_temp_and_delivery_checks_cancel_visibility()
    {
        var code = CodeOnly(ReadVideoCode());

        string build = ExtractMethod(code, "private static async Task<string?> BuildAlignedOrigPreviewClipAsync(");
        int oceAt = build.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal);
        Assert.True(oceAt > 0, "BuildAlignedOrigPreviewClipAsync 必须独立捕获 OperationCanceledException");
        int nextCatch = build.IndexOf("catch (Exception ex)", oceAt + 10, StringComparison.Ordinal);
        Assert.True(nextCatch > oceAt, "找不到普通异常 catch");
        string oceCatch = build.Substring(oceAt, nextCatch - oceAt);
        Assert.Contains("TryDeleteTempFile(clipOut, retries: 1);", oceCatch);
        Assert.Contains("throw;", oceCatch);
        Assert.Contains("TryDeleteTempFile(clipOut, retries: 1);", build.Substring(nextCatch));
        Assert.Contains("await VideoService.RunProbeAsync(psi, 60000, ct);", build);
        Assert.Contains("ct.ThrowIfCancellationRequested();", build);

        string start = ExtractMethod(code, "private async Task StartEffectPreviewAsync(");
        int runAt = start.IndexOf("await RunPreviewAsync(", StringComparison.Ordinal);
        int buildAt = start.IndexOf("producedOrig = await BuildAlignedOrigPreviewClipAsync(", StringComparison.Ordinal);
        int warmAt = start.IndexOf("WarmResultPlayer(text2);", StringComparison.Ordinal);
        Assert.True(runAt > 0 && buildAt > runAt && warmAt > buildAt, "找不到 RunPreview/对齐原片/交付播放顺序");
        string beforeBuild = start.Substring(runAt, buildAt - runAt);
        Assert.Contains("ct.ThrowIfCancellationRequested();", beforeBuild);
        Assert.Contains("if (!IsPreviewOverlayActive)", beforeBuild);
        string afterBuild = start.Substring(buildAt, warmAt - buildAt);
        Assert.Contains("ct.ThrowIfCancellationRequested();", afterBuild);
        Assert.Contains("if (!IsPreviewOverlayActive)", afterBuild);

        int startOce = start.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal);
        int startGeneric = start.IndexOf("catch (Exception ex5)", startOce + 10, StringComparison.Ordinal);
        Assert.True(startOce > 0 && startGeneric > startOce, "StartEffectPreviewAsync 缺少取消/异常清理分支");
        string cancelCleanup = start.Substring(startOce, startGeneric - startOce);
        Assert.Contains("if (!committed)", cancelCleanup);
        Assert.Contains("TryDeleteTempFile(producedOut, retries: 1);", cancelCleanup);
        Assert.Contains("TryDeleteTempFile(producedOrig, retries: 1);", cancelCleanup);
        Assert.Contains("_effHasResult = false;", cancelCleanup);
        Assert.Contains("_effForPath = null;", cancelCleanup);
    }

    // ---------- P2-1 ----------

    [Fact]
    public void P2_1_keep_old_replaces_old_aligned_clip_and_deletes_old_output_after_player_switch()
    {
        var code = CodeOnly(ReadVideoCode());
        string start = ExtractMethod(code, "private async Task StartEffectPreviewAsync(");

        Assert.Contains("string? replaceOut = _effOutPath;", start);
        Assert.Contains("string? replaceOrig = _effOrigClipPath;", start);
        int playAt = start.IndexOf("PlayEffectResult(text2);", StringComparison.Ordinal);
        int delOutAt = start.IndexOf("TryDeleteTempFile(replaceOut);", StringComparison.Ordinal);
        int delOrigAt = start.IndexOf("TryDeleteTempFile(replaceOrig);", StringComparison.Ordinal);
        Assert.True(playAt > 0, "找不到新结果起播调用");
        Assert.True(delOutAt > playAt, "旧成片必须在新源切换后才删除");
        Assert.True(delOrigAt > playAt, "旧对齐片必须在新源切换后才删除");
        Assert.Contains("string.Equals(replaceOrig, _effOrigClipPath, StringComparison.OrdinalIgnoreCase)", start);
        Assert.Contains("_effOrigClipPath = replaceOrig;", start);

        string helper = ExtractMethod(code, "private static void TryDeleteTempFile(string? path, int retries = 8)");
        Assert.Contains("File.Delete(path);", helper);
        Assert.Contains("Task.Delay(200)", helper);
    }

    // ---------- P2-2 ----------

    [Fact]
    public void P2_2_seek_coalescer_slots_and_detached_media_players_are_cleared_and_released()
    {
        var code = CodeOnly(ReadVideoCode());

        string cleanup = ExtractMethod(code, "private void CleanupEffectResult()");
        Assert.Contains("_seeks.ClearAll();", cleanup);
        Assert.Contains("_seekTimer?.Stop();", cleanup);
        Assert.Contains("ApplyBothMode(on: false);", cleanup);
        Assert.Contains("ApplySplitMode(on: false);", cleanup);

        string close = ExtractMethod(code, "private void PreviewClose_Click(object sender, RoutedEventArgs e)");
        Assert.Contains("_seeks.ClearAll();", close);
        Assert.Contains("_seekTimer?.Stop();", close);

        string release = ExtractMethod(code, "private void ReleaseDetachedMediaPlayer(MediaPlayer? mp)");
        Assert.Contains("_seeks.Clear(mp);", release);
        Assert.Contains("mp.Pause();", release);
        Assert.Contains("mp.Source = null;", release);
        Assert.Contains("\"Dispose\"", release);
        Assert.Contains("\"Close\"", release);

        string detach = ExtractMethod(code, "private void DetachAndReleaseMediaPlayer(MediaPlayerElement? element)");
        Assert.Contains("_seeks.Clear(oldMp);", detach);
        Assert.Contains("element.SetMediaPlayer(null);", detach);
        Assert.Contains("ReleaseDetachedMediaPlayer(oldMp);", detach);

        string split = ExtractMethod(code, "private bool ApplySplitMode(bool on)");
        Assert.Contains("DetachAndReleaseMediaPlayer(CmpPlayerTop);", split);
        Assert.Contains("DetachAndReleaseMediaPlayer(CmpPlayerBottom);", split);

        string both = ExtractMethod(code, "private bool ApplyBothMode(bool on)");
        Assert.Contains("BothPlayerL?.SetMediaPlayer(null);", both);
        Assert.Contains("BothPlayerR?.SetMediaPlayer(null);", both);
        Assert.Contains("ReleaseDetachedMediaPlayer(oldL);", both);
        Assert.Contains("ReleaseDetachedMediaPlayer(oldR);", both);

        string isActive = ExtractMethod(code, "private bool IsActivePreviewPlayer(MediaPlayer? mp)");
        foreach (var player in new[]
                 {
                     "PreviewPlayer", "EffectPlayer", "CmpPlayerTop", "CmpPlayerBottom", "BothPlayerL", "BothPlayerR",
                 })
            Assert.Contains($"{player}?.MediaPlayer", isActive);

        foreach (var signature in new[]
                 {
                     "private void SubmitSeek(MediaPlayer mp, double seconds, bool verify, bool immediate)",
                     "private void DoApplySeek(MediaPlayer mp, double seconds, bool verify)",
                     "private void ApplySeekOnUi(MediaPlayer mp, double seconds, bool verify)",
                     "private void NoteSeekMaybeLanded(MediaPlayer? mp, double pos)",
                 })
        {
            string body = ExtractMethod(code, signature);
            Assert.Contains("IsActivePreviewPlayer(mp)", body);
            Assert.Contains("_seeks.Clear(mp);", body);
        }
    }

    // ---------- P2-3 ----------

    [Fact]
    public void P2_3_hidden_log_panel_short_circuits_ui_log_writes_and_progress_updates()
    {
        var code = CodeOnly(ReadVideoCode());

        string helper = ExtractMethod(code, "internal static bool LogPanelHidden(FrameworkElement? logHost)");
        Assert.Contains("IsHiddenByAncestor(logHost)", helper);

        string log = ExtractMethod(code, "private void Log(string msg)");
        int fileLog = log.IndexOf("AppLogger.Info(msg);", StringComparison.Ordinal);
        int hiddenGuard = log.IndexOf("if (LogPanelHidden(VideoLogPanel)) return;", StringComparison.Ordinal);
        int uiText = log.IndexOf("VideoLogText.Text", StringComparison.Ordinal);
        Assert.True(fileLog >= 0 && hiddenGuard > fileLog, "Log 必须保留文件日志后在隐藏面板时短路");
        Assert.True(uiText < 0 || hiddenGuard < uiText, "Log 必须先判 LogPanelHidden 再写 VideoLogText");

        string flush = ExtractMethod(code, "private void FlushPendingLogLines()");
        int flushGuard = flush.IndexOf("if (LogPanelHidden(VideoLogPanel))", StringComparison.Ordinal);
        Assert.True(flushGuard > 0, "FlushPendingLogLines 缺少隐藏面板守卫");
        string flushHidden = flush.Substring(flushGuard);
        Assert.Contains("_pendingLogLines.Clear();", flushHidden);
        Assert.Contains("return;", flushHidden);

        string scroll = ExtractMethod(code, "private void ScrollLogToBottomDeferred()");
        int scrollGuard = scroll.IndexOf("if (LogPanelHidden(VideoLogPanel)) return;", StringComparison.Ordinal);
        int enqueueAt = scroll.IndexOf("q.TryEnqueue(", StringComparison.Ordinal);
        Assert.True(scrollGuard > 0 && (enqueueAt < 0 || scrollGuard < enqueueAt),
            "ScrollLogToBottomDeferred 必须在 TryEnqueue 前短路");

        // 进度回调与批次起始日志同样只在面板可见时写 VideoLogText。
        Assert.Contains("if (SuppressUiLogUpdates || LogPanelHidden(VideoLogPanel)) stepLogFull = stepNewFull;", code);
        Assert.Contains("if (!LogPanelHidden(VideoLogPanel))", code);
        Assert.Contains("if (!LogPanelHidden(VideoLogPanel)) VideoLogText.Text = \"\";", code);
    }

    // ---------- P2-4 ----------

    [Fact]
    public void P2_4_can_run_preview_guards_pending_quick_run_and_main_preview_buttons()
    {
        var code = CodeOnly(ReadVideoCode());
        var xaml = ReadVideoXaml();

        Assert.Contains("private bool CanRunPreview => !_effBusy && !_savingPreview && !_loadingPreview && HasVideoWork && !_effTooShort && _effRealLen >= 1.99;", code);

        string deck = ExtractMethod(code, "private void UpdatePreviewDeck()");
        Assert.Contains("EffectRunBtn.IsEnabled = CanRunPreview;", deck);

        string pending = ExtractMethod(code, "private void UpdatePendingCardState(bool busy, double? pct = null, string? stage = null)");
        Assert.Contains("PendingQuickRunBtn.IsEnabled = !busy && CanRunPreview;", pending);
        Assert.DoesNotContain("PendingQuickRunBtn.IsEnabled = !busy;", pending);

        string impl = ExtractMethod(code, "private async Task EffectRunBtn_ClickImpl(object sender, RoutedEventArgs e)");
        int guardAt = impl.IndexOf("if (!CanRunPreview)", StringComparison.Ordinal);
        int startAt = impl.IndexOf("await StartEffectPreviewAsync(", StringComparison.Ordinal);
        Assert.True(guardAt > 0 && startAt > guardAt, "主预览按钮入口必须先用 CanRunPreview 守卫");

        string start = ExtractMethod(code, "private async Task StartEffectPreviewAsync(");
        int finallyAt = start.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(finallyAt > 0, "StartEffectPreviewAsync 缺少 finally");
        string finallyBlock = start.Substring(finallyAt);
        Assert.Contains("PendingQuickRunBtn.IsEnabled = false;", start);
        Assert.Contains("PendingQuickRunBtn.IsEnabled = CanRunPreview;", finallyBlock);

        int pendingAt = xaml.IndexOf("x:Name=\"PendingQuickRunBtn\"", StringComparison.Ordinal);
        Assert.True(pendingAt > 0, "XAML 缺少 PendingQuickRunBtn");
        string pendingTag = xaml.Substring(pendingAt, Math.Min(400, xaml.Length - pendingAt));
        Assert.Contains("Click=\"EffectRunBtn_Click\"", pendingTag);
    }

    // ---------- 输出目录不可用提示 ----------

    [Fact]
    public void Video_output_directory_failure_shows_visible_dialog_instead_of_silent_return()
    {
        var code = CodeOnly(ReadVideoCode());
        Assert.Contains("await ShowMsgAsync(\"输出目录不可用\",", code);
        Assert.Contains("无法创建或写入输出目录", code);
        Assert.Contains("VideoStatus.Text = \"输出目录不可用，请重新选择输出文件夹\"", code);

        int logAt = code.IndexOf("Log($\"输出目录不可用:{baseDir}({ex.Message})\");", StringComparison.Ordinal);
        Assert.True(logAt > 0, "找不到输出目录创建失败分支");
        string branch = code.Substring(logAt, Math.Min(1600, code.Length - logAt));
        int dialogAt = branch.IndexOf("await ShowMsgAsync(\"输出目录不可用\",", StringComparison.Ordinal);
        int returnAt = branch.IndexOf("return;", StringComparison.Ordinal);
        Assert.True(dialogAt > 0, "输出目录不可用必须弹可见提示");
        Assert.True(returnAt > dialogAt, "必须先弹窗提示再中止本次处理");
    }

    // ---------- 小工具 ----------

    private static string ReadVideoCode() => ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
    private static string ReadVideoXaml() => ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");

    /// <summary>去掉整行 `//` 注释，避免注释里的说明文字满足代码契约断言。</summary>
    private static string CodeOnly(string src)
        => string.Join("\n", src.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    /// <summary>从方法签名起按大括号配对取整个方法体；字符串字面量里的花括号不参与配对。</summary>
    private static string ExtractMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到方法 {signature}");
        return ExtractBraceBlock(source, start, signature);
    }

    /// <summary>从标记后的第一个 `{` 起按括号配对取整块代码（用于 lambda 块）。</summary>
    private static string ExtractBlockAfter(string source, string marker)
    {
        int start = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到标记 {marker}");
        return ExtractBraceBlock(source, start, marker);
    }

    private static string ExtractBraceBlock(string source, int start, string label)
    {
        int open = source.IndexOf('{', start);
        Assert.True(open > start, $"{label} 缺少代码块");

        int depth = 0;
        bool inString = false;
        bool escaped = false;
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
        throw new InvalidOperationException($"{label} 的大括号不配对");
    }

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
