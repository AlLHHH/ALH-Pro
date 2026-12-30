using System;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>v1.5.3 W3（fix-ui-persistence）回归测试：覆盖 audit1 #1–#12、audit0 #9（UpscaleView 侧）、audit2 #9。</summary>
public sealed class AuditFix153UiPersistenceTests
{
    // ───────── audit1 #1: SavePreviewCopy 空原片禁覆盖 + VideoView 归属绑定与移除清理 ─────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SavePreviewCopy_rejects_overwrite_when_original_path_is_missing(string? original)
    {
        var dir = Directory.CreateTempSubdirectory("alh_w3_save_preview_");
        try
        {
            var preview = Path.Combine(dir.FullName, "preview.mp4");
            var existing = Path.Combine(dir.FullName, "existing.mp4");
            var fresh = Path.Combine(dir.FullName, "fresh.mp4");
            File.WriteAllText(preview, "preview-data");
            File.WriteAllText(existing, "original-data");

            var ex = Assert.Throws<IOException>(() =>
                OutputCommitRules.SavePreviewCopy(preview, existing, original, overwrite: true));
            Assert.Contains("禁止覆盖保存", ex.Message);
            Assert.Equal("original-data", File.ReadAllText(existing));
            Assert.Empty(dir.GetFiles("*.alhstage*"));

            // 非覆盖模式在原片路径缺失时仍允许写出到新文件，但不能覆盖既有文件。
            Assert.Throws<IOException>(() =>
                OutputCommitRules.SavePreviewCopy(preview, existing, original, overwrite: false));
            OutputCommitRules.SavePreviewCopy(preview, fresh, original, overwrite: false);
            Assert.Equal("preview-data", File.ReadAllText(fresh));
            Assert.Equal("original-data", File.ReadAllText(existing));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Video_save_preview_binds_effForPath_and_remove_cleans_active_preview()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        var save = ExtractMethod(code, "private async void SavePreview_Click(");
        Assert.Contains("!string.IsNullOrWhiteSpace(_effForPath) ? _effForPath : _previewItem?.Path", save);
        Assert.Contains("无法确认预览对应的原片，已停止保存", save);
        Assert.Contains("string.Equals(originalPath, _effForPath, StringComparison.OrdinalIgnoreCase)", save);
        Assert.Contains("Path.GetFileNameWithoutExtension(originalPath)", save);

        var remove = ExtractMethod(code, "private void RemoveVideoItem(VideoItem item)");
        Assert.Contains("ReferenceEquals(_previewItem, item)", remove);
        Assert.Contains("string.Equals(_effForPath, item.Path, StringComparison.OrdinalIgnoreCase)", remove);
        Assert.Contains("if (VideoPreviewOverlay?.Visibility == Visibility.Visible)", remove);
        Assert.DoesNotContain("VideoPreviewOverlay?.Visibility == Visibility.Visible && _videos.Count == 0", remove);
        Assert.Contains("CleanupEffectResult();", remove);
        Assert.Contains("PreviewClose_Click(this, new RoutedEventArgs());", remove);
    }

    // ───────── audit1 #2: 重置视频参数不强写 30 fps ─────────

    [Fact]
    public void Video_reset_preserves_selected_probe_fps_or_clears_instead_of_forcing_30()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        var reset = ExtractMethod(code, "private void VideoResetBtn_Click(");

        Assert.DoesNotContain("InputFpsBox.Text = \"30\"", reset);
        Assert.Contains("FfprobeFps.Display(_selected.FpsProbe)", reset);
        Assert.Contains("_inputFpsOwner = _selected;", reset);
        Assert.Contains("InputFpsBox.Text = \"\";", reset);
        Assert.Contains("_inputFpsOwner = null;", reset);
        Assert.Contains("FpsModeRadios.SelectedIndex = 0;", reset);
        Assert.Contains("FpsOffsetSlider.Value = 0;", reset);
        Assert.Contains("PostAdjustToggle.IsChecked = false;", reset);
    }

    // ───────── audit1 #3 + audit0 #9: UpscaleView 锁定/快照/设备等待/ONNX 取消清理 ─────────

    [Fact]
    public void Upscale_region_and_batch_lock_before_first_await_and_pass_real_ct_to_onnx()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs"));

        var region = ExtractMethod(code, "private async void RegionUpscaleAsync(");
        int regionLock = region.IndexOf("_running = true;", StringComparison.Ordinal);
        int regionCts = region.IndexOf("_cts = new CancellationTokenSource();", StringComparison.Ordinal);
        int regionAwait = region.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(regionLock > 0 && regionCts > 0 && regionAwait > regionLock && regionAwait > regionCts);
        Assert.Contains("if (wantGpuEnum && VulkanCheck.Devices.Count == 0 && (!VulkanCheck.Done || !VulkanCheck.ProbeConcluded))", region);
        Assert.Contains("await Task.Run(() => VulkanCheck.EnsureEnumerated(3000)).WaitAsync(ct);", region);
        Assert.Contains("ct.ThrowIfCancellationRequested();", region);
        Assert.Contains("RestIfDueAsync(0, null, ct)", region);
        Assert.Contains("ToolGrid.IsProcessing = true;", region);
        Assert.Contains("CancelBtn.IsEnabled = true;", region);
        Assert.Contains("RunBtn.IsEnabled = false;", region);

        var run = ExtractMethod(code, "private async void RunBtn_Click(");
        int runLock = run.IndexOf("_running = true;", StringComparison.Ordinal);
        int runCts = run.IndexOf("_cts = new CancellationTokenSource();", StringComparison.Ordinal);
        int runSnap = run.IndexOf("string customQualityText = ImgQualityCustomBox.Text.Trim();", StringComparison.Ordinal);
        int runAwait = run.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(runLock > 0 && runCts > 0 && runSnap > 0 && runAwait > runLock && runAwait > runCts && runAwait > runSnap);
        Assert.Contains("if (wantGpuEnum && VulkanCheck.Devices.Count == 0 && (!VulkanCheck.Done || !VulkanCheck.ProbeConcluded))", run);
        Assert.Contains("await Task.Run(() => VulkanCheck.EnsureEnumerated(3000)).WaitAsync(ct);", run);
        Assert.DoesNotContain("CancellationToken.None", run);
        Assert.Contains("StartOnnxWithCancelCleanup(", run);
        Assert.Contains("4 => customQualityVal,", run);
        Assert.DoesNotContain("ParseImgQualityCustom()", run);

        var helper = ExtractMethod(code, "private static Task StartOnnxWithCancelCleanup(");
        Assert.Contains("ContinueWith(", helper);
        Assert.Contains("ct.IsCancellationRequested", helper);
        Assert.Contains("File.Delete(tempOutputPath)", helper);
    }

    // ───────── audit1 #4: VideoView 校验与实际处理共用不可变快照 ─────────

    [Fact]
    public void Video_run_batch_snapshots_all_parameters_before_first_await_and_reuses_snapshot()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        var run = ExtractMethod(code, "private async Task RunBatchCoreAsync(");

        int snapAt = run.IndexOf("var snap = CaptureRunSnapshot(", StringComparison.Ordinal);
        int lockAt = run.IndexOf("_running = true;", StringComparison.Ordinal);
        int ctsAt = run.IndexOf("_cts = cts;", StringComparison.Ordinal);
        int firstAwait = run.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(snapAt > 0 && lockAt > snapAt && ctsAt > lockAt && firstAwait > ctsAt);
        Assert.Contains("if (snap.WantGpuEnum && ALHPro.VulkanCheck.Devices.Count == 0 && (!ALHPro.VulkanCheck.Done || !ALHPro.VulkanCheck.ProbeConcluded))", run);
        Assert.Contains("await Task.Run(() => ALHPro.VulkanCheck.EnsureEnumerated(3000)).WaitAsync(cts.Token);", run);
        Assert.Contains("ShowPreflightDiagAsync(items, cts.Token, snap, () => fastNow = true)", run);

        // 确认 RunBatchCoreAsync 在快照之后不再二次回读关键 UI 控件。
        string afterSnap = run.Substring(snapAt + 30);
        foreach (var forbidden in new[]
        {
            "CodecCombo.SelectedIndex",
            "FormatCombo.SelectedIndex",
            "MuteCheck.IsChecked",
            "FastModeCheck.IsChecked",
            "DenoiseToggle.IsChecked",
            "SharpenSlider.Value",
            "ClaritySlider.Value",
            "UsmSlider.Value",
            "DetailSlider.Value",
            "PostEdgeSlider.Value",
            "DedupPhaseAlignManualCheck.IsChecked",
            "DedupPhaseAlignAnimeCheck.IsChecked",
            "ManualProtectSmallMotionCheck.IsChecked",
            "DedupSmartCombo.SelectedIndex",
            "IsV4ModelSelected()",
            "SelectedEngineIsReal",
            "SelectedEngineName",
            "InputFpsBox.Text",
        })
        {
            Assert.DoesNotContain(forbidden, afterSnap);
        }
    }

    // ───────── audit1 #5: 抠图模型按 ModelKey + SettingsVersion 持久化，不再左移 3/4 ─────────

    [Fact]
    public void Cutout_settings_persist_model_key_and_version_without_shifting_free_models_3_or_4()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "CutoutView.xaml.cs"));

        var settings = ExtractMethod(code, "private sealed class CutoutSettings");
        Assert.Contains("public int SettingsVersion { get; set; } = 0;", settings);
        Assert.Contains("public string ModelKey { get; set; } = \"\";", settings);

        var save = ExtractMethod(code, "private void SaveSettings()");
        Assert.Contains("SettingsVersion = 2,", save);
        Assert.Contains("ModelKey = CutoutService.Models[modelIdx].Key,", save);

        var load = ExtractMethod(code, "private void LoadSettings()");
        Assert.Contains("Array.FindIndex(CutoutService.Models", load);
        Assert.Contains("d.ModelKey", load);
        Assert.Contains("string.IsNullOrWhiteSpace(d.ModelKey) && d.SettingsVersion < 2 && d.Model == 5", load);
        Assert.Contains("d.Model = 4;", load);
        Assert.DoesNotContain("3 => 2", load);
        Assert.DoesNotContain("4 => 3", load);
    }

    // ───────── audit1 #6: 手动生成预览保留旧结果，取消/校验失败/冲突恢复 ─────────

    [Fact]
    public void Manual_preview_validates_before_clearing_keeps_old_result_and_restores_view_on_failure()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));

        var click = ExtractMethod(code, "private async Task EffectRunBtn_ClickImpl(");
        Assert.Contains("if (_running || _runItems != null)", click);
        Assert.Contains("IsTargetFpsMode() && SelectedTargetFps() is null", click);
        Assert.Contains("await StartEffectPreviewAsync(item, _effStart, _effRealLen, keepOld: true);", click);

        var start = ExtractMethod(code, "private async Task StartEffectPreviewAsync(");
        Assert.Contains("bool keepOld = true)", start);
        int guardBusy = start.IndexOf("if (_running || _runItems != null)", StringComparison.Ordinal);
        int guardWork = start.IndexOf("if (!HasVideoWork)", StringComparison.Ordinal);
        int guardFps = start.IndexOf("IsTargetFpsMode() && SelectedTargetFps() is null", StringComparison.Ordinal);
        int cleanupAt = start.IndexOf("CleanupEffectResult();", StringComparison.Ordinal);
        Assert.True(guardBusy > 0 && guardWork > guardBusy && guardFps > guardWork && cleanupAt > guardFps);
        Assert.Contains("ApplyPreviewView();", start);
        // N4: keepOld 保留旧结果时取消/失败均隐藏 EffectPlayerHint，且失败不覆写保留态提示文字。
        int cancelKeep = start.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal);
        int failKeep = start.IndexOf("catch (Exception ex5)", cancelKeep + 1, StringComparison.Ordinal);
        int finallyAt = start.IndexOf("finally", failKeep + 1, StringComparison.Ordinal);
        Assert.True(cancelKeep > 0 && failKeep > cancelKeep && finallyAt > failKeep);
        Assert.Contains("if (EffectPlayerHint != null) EffectPlayerHint.Visibility = Visibility.Collapsed;", start.Substring(cancelKeep, failKeep - cancelKeep));
        string failBlock = start.Substring(failKeep, finallyAt - failKeep);
        Assert.Contains("keptOld = true;", failBlock);
        Assert.Contains("if (EffectPlayerHint != null) EffectPlayerHint.Visibility = Visibility.Collapsed;", failBlock);
        Assert.Contains("if (!keptOld && EffectPlayerHint != null) EffectPlayerHint.Text = \"预览失败，详见左下角日志\";", failBlock);
    }

    // ───────── audit1 #7: 无结果时「两者/左右」模式声音绑定 PreviewPlayer ─────────

    [Fact]
    public void Mute_state_forces_preview_player_when_no_effect_result_exists()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        var mute = ExtractMethod(code, "private void ApplyMuteState()");

        Assert.Contains("bool hasResult = _effHasResult || !string.IsNullOrEmpty(_effOutPath);", mute);
        Assert.Contains("!hasResult ? PreviewPlayer :", mute);
        Assert.Contains("_instantPairActive ? (_previewViewMode == 0 ? PreviewPlayer : EffectPlayer)", mute);
    }

    // ───────── audit1 #8: CommitFps 未编辑（null）不清空批量统一帧率 ─────────

    [Fact]
    public void VideoItem_CommitFps_keeps_custom_fps_when_draft_is_null_and_checks_finite()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        var commit = ExtractMethod(code, "public void CommitFps()");

        Assert.Contains("if (_draftFps is null) return;", commit);
        Assert.Contains("if (string.IsNullOrWhiteSpace(_draftFps))", commit);
        Assert.Contains("CustomFps = null;", commit);
        Assert.Contains("double.IsFinite(f) && f > 0", commit);
        Assert.Contains("_draftFps = null;", commit);
    }

    // ───────── audit1 #9: 音频与抠图批处理前一次性快照 ─────────

    [Fact]
    public void Audio_and_cutout_snapshot_loop_parameters_before_processing()
    {
        var audio = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "AudioView.xaml.cs"));
        var audioRun = ExtractMethod(audio, "private async void RunBtn_Click(");
        int loopAt = audioRun.IndexOf("foreach (var item in batch)", StringComparison.Ordinal);
        int fmtAt = audioRun.IndexOf("int outFmt = FmtRadios.SelectedIndex;", StringComparison.Ordinal);
        int maskCheckAt = audioRun.IndexOf("if (customMask == 0)", StringComparison.Ordinal);
        int volVAt = audioRun.IndexOf("double volV = Math.Clamp(CmVolV?.Value ?? 100, 0, 200) / 100.0;", StringComparison.Ordinal);
        Assert.True(fmtAt > 0 && maskCheckAt > fmtAt && volVAt > maskCheckAt && loopAt > volVAt);
        string audioLoop = audioRun.Substring(loopAt);
        foreach (var forbidden in new[]
        {
            "FmtRadios.SelectedIndex",
            "DemucsRadios.SelectedIndex",
            "SrRadios.SelectedIndex",
            "DenoiseRadios.SelectedIndex",
            "LoudnessCheck.IsChecked",
            "LowcutCheck.IsChecked",
            "EqCheck.IsChecked",
            "CmVocals.IsChecked",
            "CmAcc.IsChecked",
            "CmOther1.IsChecked",
            "CmOther2.IsChecked",
            "CmVolV",
            "CmVolA",
            "CmVolO1",
            "CmVolO2",
        })
        {
            Assert.DoesNotContain(forbidden, audioLoop);
        }

        var cutout = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "CutoutView.xaml.cs"));
        var cutoutRun = ExtractMethod(cutout, "private async void RunBtn_Click(");
        int cutLoopAt = cutoutRun.IndexOf("for (int i = 0; i < total; i++)", StringComparison.Ordinal);
        int morphSnap = cutoutRun.IndexOf("var morphStrength = (int)MorphSlider.Value;", StringComparison.Ordinal);
        int autoSnap = cutoutRun.IndexOf("var autoThreshold = AutoThresholdCheck.IsChecked == true;", StringComparison.Ordinal);
        Assert.True(morphSnap > 0 && autoSnap > morphSnap && cutLoopAt > autoSnap);
        string cutLoop = cutoutRun.Substring(cutLoopAt);
        Assert.DoesNotContain("MorphSlider.Value", cutLoop);
        Assert.DoesNotContain("AutoThresholdCheck.IsChecked", cutLoop);
        Assert.Contains("morphStrength: morphStrength,", cutLoop);
        Assert.Contains("autoThreshold: autoThreshold,", cutLoop);
    }

    // ───────── audit1 #10: 「启用增强」成为真正总开关并持久化 ─────────

    [Fact]
    public void Post_adjust_toggle_acts_as_master_switch_and_persists_in_settings()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        Assert.Contains("未勾选时，锐化、清晰、钝化蒙版、保留细节、边缘增强在预览与导出中均不生效", xaml);

        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        var settings = ExtractMethod(code, "private sealed class VideoSettings");
        Assert.Contains("public bool? PostAdjustEnabled { get; set; }", settings);

        var collect = ExtractMethod(code, "private VideoSettings CollectVideoParams()");
        Assert.Contains("PostAdjustEnabled = PostAdjustToggle?.IsChecked == true,", collect);

        var apply = ExtractMethod(code, "private void ApplyVideoParams(VideoSettings d)");
        Assert.Contains("bool anyPost = d.PostSharpen > 0 || d.PostClarity > 0 || d.PostUsm > 0", apply);
        Assert.Contains("PostAdjustToggle.IsChecked = d.PostAdjustEnabled ?? anyPost;", apply);

        var snap = ExtractMethod(code, "private VideoRunSnapshot CaptureRunSnapshot(");
        Assert.Contains("PostSharpen = postAdjustEnabled ? (int)SharpenSlider.Value : 0,", snap);
        Assert.Contains("PostClarity = postAdjustEnabled ? (int)ClaritySlider.Value : 0,", snap);
        Assert.Contains("PostUsm = postAdjustEnabled ? (int)UsmSlider.Value : 0,", snap);
        Assert.Contains("PostDetail = postAdjustEnabled ? (int)DetailSlider.Value : 0,", snap);
        Assert.Contains("PostEdge = postAdjustEnabled ? (int)PostEdgeSlider.Value : 0,", snap);

        // N1: 构造函数在 LoadSettings() 之后不得再按 anyPost 覆盖 PostAdjustToggle.IsChecked；
        //     ApplyRecommendedEdgeBoost 仅在总开关勾选时改写滑块；预设摘要停用时标注「（已停用）」。
        var ctor = ExtractMethod(code, "public VideoView()");
        int loadSettingsAt = ctor.IndexOf("LoadSettings();", StringComparison.Ordinal);
        Assert.True(loadSettingsAt > 0);
        string afterLoadSettings = ctor.Substring(loadSettingsAt);
        Assert.DoesNotContain("PostAdjustToggle.IsChecked = anyPost", afterLoadSettings);
        Assert.Contains("SyncFoldPanels(instant: true);", afterLoadSettings);

        var recBoost = ExtractMethod(code, "private void ApplyRecommendedEdgeBoost()");
        Assert.Contains("if (PostAdjustToggle?.IsChecked != true) return;", recBoost);

        var summary = ExtractMethod(code, "private static string BuildPresetSummary(VideoPreset p)");
        Assert.Contains("d.PostAdjustEnabled == false && hasAnyPost ? \"（已停用）\" : \"\"", summary);
        Assert.Contains("$\"后处理{postDisabledNote}: \"", summary);
    }

    // ───────── audit1 #11: 结果视图按成片帧率步进且下限放宽到 1ms ─────────

    [Fact]
    public void Result_view_steps_by_probed_result_fps_with_1ms_floor()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        Assert.Contains("private double _effResultFps;", code);

        var refresh = ExtractMethod(code, "private async Task RefreshResultSpecAsync(");
        Assert.Contains("VideoService.ProbeFps(path, token)", refresh);
        Assert.Contains("_effResultFps = AlhPro.Core.FfprobeFps.TryParsePositiveFinite(fpsRaw, out var resFps) ? resFps : 0;", refresh);

        var cleanup = ExtractMethod(code, "private void CleanupEffectResult()");
        Assert.Contains("_effResultFps = 0;", cleanup);

        var step = ExtractMethod(code, "private void StepPreviewFrame(int delta)");
        Assert.Contains("if (hasRes && _previewViewMode == 1 && _effResultFps > 1.0)", step);
        Assert.Contains("fps = _effResultFps;", step);
        Assert.Contains("Math.Clamp(1.0 / fps, 0.001, 0.2) * delta", step);
    }

    // ───────── audit1 #12: 指定帧率 R 精度与有限数解析 ─────────

    [Theory]
    [InlineData("23.9764", true, 23.9764)]
    [InlineData("0.0004", true, 0.0004)]
    [InlineData("60", true, 60.0)]
    [InlineData("0", false, 0)]
    [InlineData("-24", false, 0)]
    [InlineData("NaN", false, 0)]
    [InlineData("Infinity", false, 0)]
    [InlineData("-Infinity", false, 0)]
    [InlineData("", false, 0)]
    [InlineData("abc", false, 0)]
    public void FfprobeFps_TryParsePositiveFinite_validates_strictly(string raw, bool expectedOk, double expectedVal)
    {
        bool ok = FfprobeFps.TryParsePositiveFinite(raw, out double value);
        Assert.Equal(expectedOk, ok);
        if (expectedOk) Assert.Equal(expectedVal, value, precision: 10);
    }

    [Fact]
    public void Video_target_fps_round_trips_with_R_format_and_all_fps_apply_checks_finite()
    {
        var code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        var setTarget = ExtractMethod(code, "private void SetTargetFpsSelection(");
        Assert.Contains("v.ToString(\"R\", CultureInfo.InvariantCulture)", setTarget);
        Assert.DoesNotContain("v.ToString(\"0.###\"", setTarget);

        var collect = ExtractMethod(code, "private VideoSettings CollectVideoParams()");
        Assert.Contains("targetFpsStored?.ToString(\"R\", CultureInfo.InvariantCulture)", collect);
        Assert.DoesNotContain("targetFpsStored?.ToString(\"0.###\"", collect);

        var applyAll = ExtractMethod(code, "private void AllFpsApplyBtn_Click(");
        Assert.Contains("FfprobeFps.TryParsePositiveFinite(AllFpsBox.Text, out var f)", applyAll);

        var snap = ExtractMethod(code, "private VideoRunSnapshot CaptureRunSnapshot(");
        Assert.Contains("FfprobeFps.TryParsePositiveFinite(rawInFps, out var parsedInFps)", snap);

        // N5: UpdateTargetFpsHint、BuildPresetSummary、StepPreviewFrame 补齐有限正数校验。
        var hint = ExtractMethod(code, "private void UpdateTargetFpsHint(");
        Assert.Contains("FfprobeFps.TryParsePositiveFinite(_inputFpsOwner?.FpsProbe ?? InputFpsBox.Text, out var f)", hint);

        var summary = ExtractMethod(code, "private static string BuildPresetSummary(VideoPreset p)");
        Assert.Contains("FfprobeFps.TryParsePositiveFinite(d.TargetFps, out var tfPre)", summary);

        var step = ExtractMethod(code, "private void StepPreviewFrame(int delta)");
        Assert.Contains("FfprobeFps.TryParsePositiveFinite(_previewItem.FpsProbe.Trim().Split(' ')[0], out double parsedFps)", step);
    }

    // ───────── audit2 #9: 抠图页零硬编码 ALHPro_v1.5.0_Setup.exe ─────────

    [Fact]
    public void Cutout_view_has_no_hardcoded_v150_installer_name()
    {
        var xaml = ReadRepoFile("ImgUpscalerUI", "Views", "CutoutView.xaml");
        var cs = ReadRepoFile("ImgUpscalerUI", "Views", "CutoutView.xaml.cs");

        Assert.DoesNotContain("ALHPro_v1.5.0_Setup.exe", xaml);
        Assert.DoesNotContain("ALHPro_v1.5.0_Setup.exe", cs);
        Assert.DoesNotContain("v1.5.0", xaml);
        Assert.DoesNotContain("v1.5.0", cs);
        Assert.Contains("private static string CurrentSetupFileName()", cs);
        Assert.Contains("typeof(CutoutView).Assembly.GetName().Version", cs);
        Assert.Contains("ModelMissingText.Text = $\"安装包已内置全部免费抠图模型", cs);
    }

    // ───────────────────────── 工具 ─────────────────────────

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

    private static string CodeOnly(string src)
        => string.Join("\n", src.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static string ExtractMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到签名 {signature}");
        int open = source.IndexOf('{', start);
        Assert.True(open > start, $"签名 {signature} 缺少代码块");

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
        throw new InvalidOperationException($"{signature} 的大括号不配对");
    }
}
