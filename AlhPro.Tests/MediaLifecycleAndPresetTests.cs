using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class MediaLifecycleAndPresetTests
{
    private static string Source(string path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, path))) dir = dir.Parent;
        Assert.NotNull(dir);
        return string.Join("\n", File.ReadLines(Path.Combine(dir!.FullName, path))
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
    }

    private static string Video => Source("ImgUpscalerUI/Views/VideoView.xaml.cs");
    private static ProcessStartInfo Child(bool flood)
    {
        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh");
        if (OperatingSystem.IsWindows())
        {
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add(flood
                ? "[Console]::Out.Write('A'*262144); [Console]::Error.Write('B'*262144)"
                : "Start-Sleep -Seconds 30");
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(flood ? "head -c 262144 /dev/zero; head -c 262144 /dev/zero >&2" : "exec sleep 30");
        }
        return info;
    }

    [Fact]
    public async Task Tracked_probe_releases_the_same_instance_once_when_disposed()
    {
        Process? registered = null;
        int released = 0;
        var result = await MediaProbe.RunAsync(Child(true), 15000, default, info =>
            TrackedProcess.Launch(info, p => registered = p, (id, p) =>
            {
                Assert.Same(registered, p);
                Assert.Equal(p.Id, id);
                released++;
            }));
        Assert.Equal(0, result.Code);
        Assert.NotNull(registered);
        registered.Dispose();
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task Probe_drains_both_pipes_even_after_capture_limit()
    {
        var result = await MediaProbe.RunAsync(Child(true), 15000, default, Process.Start);
        Assert.Equal(0, result.Code);
        Assert.Equal(65536, result.Output.Length);
        Assert.Equal(65536, result.Error.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hung_probe_is_reaped_on_timeout_or_cancellation(bool cancel)
    {
        int pid = 0;
        using var cts = new CancellationTokenSource();
        var job = MediaProbe.RunAsync(Child(false), cancel ? 30000 : 500, cts.Token, psi =>
        {
            var process = Process.Start(psi)!;
            pid = process.Id;
            return process;
        });
        if (cancel)
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => job);
        Assert.True(pid > 0);
        try { using var child = Process.GetProcessById(pid); Assert.True(child.HasExited); }
        catch (ArgumentException) { } // Already reaped.
    }

    [Theory]
    [InlineData("rotation=-90",360,640)]
    [InlineData("rotation=180",640,360)]
    [InlineData("TAG:rotate=270",360,640)]
    [InlineData("rotation=90",360,640)]
    public void Display_size_respects_rotation(string rotation, int w, int h)
        => Assert.Equal((w,h), MediaProbe.DisplaySize($"height=360\r\n{rotation}\r\nwidth=640"));

    [Fact]
    public void All_preview_and_engine_processes_are_tracked_and_pending_outputs_have_exit_cleanup()
    {
        var app = Source("ImgUpscalerUI/App.xaml.cs");
        var svc = Source("ImgUpscalerUI/VideoService.cs");
        foreach (var code in new[] { Video, svc, Source("ImgUpscalerUI/VideoService.Encode.cs"), Source("ImgUpscalerUI/EngineService.cs"),
            Source("ImgUpscalerUI/StreamMux.cs"), Source("ImgUpscalerUI/VulkanCheck.cs") })
            Assert.DoesNotContain("Process.Start(", code);
        Assert.Contains("TrackedProcess.Launch(psi, Register, Unregister)", app);
        Assert.Contains("foreach (string path in PendingOutputs.Keys) DiscardOutput(path);", app);
        Assert.Contains("App.ActiveProcesses.TrackOutput(outTmp);", svc);
        Assert.Contains("else App.ActiveProcesses.DiscardOutput(outTmp);", svc);
        Assert.Contains("ValidateVideoFileAsync(outTmp, 1, ct)", svc);
        Assert.Contains("RunProbeAsync(psi, 6000, ct)", Video);
        Assert.Contains("RunProbeAsync(startInfo, timeoutMs, ct)", Video);
        Assert.Contains("RunProbeAsync(psi, 60000, ct)", Video);
        Assert.Contains("_pageProbes.Cancel();", Video);
        Assert.Contains("_previewLoad?.Cancel();", Video);
    }

    [Fact]
    public void Preview_snapshot_preserves_range_revision_and_audio_selection()
    {
        var v = Video;
        Assert.Contains("if (!up && !interp && !dedupOn)", v);
        Assert.Contains("_instantPairActive ? (_previewViewMode == 0 ? PreviewPlayer : EffectPlayer)", v);
        Assert.Contains("mediaPlayer.IsMuted = !flag || previewMuted;", v);
        Assert.Contains("BuildAlignedOrigPreviewClipAsync(item.Path, startSec, lenSec, ct)", v);
        Assert.Contains("_effResultStart = startSec;", v);
        Assert.Contains("_effResultLen = lenSec;", v);
        Assert.Contains("EffTime(_effResultStart).Replace", v);
        Assert.Contains("revision != _paramRev", v);
        Assert.Contains("if (committed && _effDirty && generation == _previewLoadGen", v);
        Assert.Contains("if (generation != _previewLoadGen || !IsPreviewOverlayActive) return;", v);
        Assert.DoesNotContain("alh_test_split.txt", v);
        Assert.Contains("await Task.Run(() => AlhPro.Core.OutputCommitRules.SavePreviewCopy(sourcePath", v);
        Assert.Contains("if (StillCurrent() && _effDirty) MarkPreviewDirty();", v);
        Assert.DoesNotContain("ResetCompareToStartWhenReadyAsync", v);
    }

    [Fact]
    public void Preview_save_preserves_original_cache_and_previous_destination_on_failure()
    {
        var dir = Directory.CreateTempSubdirectory("alh_preview_save_");
        try
        {
            string FileAt(string name) => Path.Combine(dir.FullName, name);
            var preview = FileAt("preview.mp4");
            var original = FileAt("original.mp4");
            var target = FileAt("saved.mp4");
            File.WriteAllText(original, "source");
            File.WriteAllText(preview, "clip");
            File.WriteAllText(target, "previous");
            Assert.Throws<IOException>(() => OutputCommitRules.SavePreviewCopy(preview, original, original, true));
            Assert.Throws<IOException>(() => OutputCommitRules.SavePreviewCopy(preview, preview, original, true));
            Assert.Throws<IOException>(() => OutputCommitRules.SavePreviewCopy(preview, target, original, false));
            File.WriteAllText(FileAt("empty.mp4"), "");
            Assert.Throws<IOException>(() => OutputCommitRules.SavePreviewCopy(FileAt("empty.mp4"), target, original, true));
            Assert.Equal("previous", File.ReadAllText(target));
            OutputCommitRules.SavePreviewCopy(preview, target, original, true);
            Assert.Equal("source", File.ReadAllText(original));
            Assert.Equal("clip", File.ReadAllText(preview));
            Assert.Equal("clip", File.ReadAllText(target));
            Assert.Empty(dir.GetFiles("*.alhstage*"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("")]
    [InlineData("null")]
    public void Damaged_settings_read_the_last_good_backup_without_resurrecting_deleted_settings(string damaged)
    {
        var dir = Directory.CreateTempSubdirectory("alh_remember_");
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(path, damaged);
            File.WriteAllText(path + ".bak", "{\"Remember\":true,\"SelectedOnly\":true}");
            bool reported = false;
            var settings = LocalJson.Read<System.Collections.Generic.Dictionary<string,bool>>(path, _ => reported = true);
            Assert.True(reported && settings["Remember"] && settings["SelectedOnly"]);
            Assert.Equal(damaged, File.ReadAllText(path));
            File.Delete(path);
            Assert.Throws<FileNotFoundException>(() => LocalJson.Read<object>(path, _ => { }));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Import_checks_each_entry_before_inserting_any_presets()
    {
        const string img = """{"Name":"image","Params":{"W2xModel":0,"ImgQualityCustom":87}}""";
        const string video = """{"Name":"clip","Params":{"Up":false,"DedupOn":true}}""";
        Assert.Single(PresetPolicy.ReadEntries<object>("[" + img + "]", true));
        Assert.Single(PresetPolicy.ReadEntries<object>("[" + video + "]", false));
        foreach (bool image in new[] { true, false })
        {
            var first = image ? img : video;
            foreach (var invalid in new[] { "null", "{}", "{\"Params\":null}", "{\"Params\":{}}", image ? video : img })
                Assert.Throws<JsonException>(() => PresetPolicy.ReadEntries<object>("[" + first + "," + invalid + "]", image));
        }
    }

    [Fact]
    public void Content_fps_edits_refresh_preview_and_round_trip_without_two_digit_rounding()
    {
        var xaml = Source("ImgUpscalerUI/Views/VideoView.xaml");
        var start = xaml.IndexOf("x:Name=\"ContentFpsBox\"", StringComparison.Ordinal);
        Assert.Contains("TextChanged=\"Text_Changed\"", xaml[start..xaml.IndexOf("/>", start, StringComparison.Ordinal)]);
        var code = Video;
        Assert.Contains("double.IsFinite(fps) && fps > 0", code);
        Assert.Contains("ContentFps = ReadContentFps()", code);
        Assert.Contains("d.ContentFps.ToString(\"R\", CultureInfo.InvariantCulture)", code);
        Assert.Contains("ContentFpsHint.Text = TrySaveSettings()", code);
        Assert.Contains("double.IsFinite(tf) && tf > 0", code);
    }

    [Fact]
    public void Official_rows_are_read_only_and_apply_uses_the_displayed_sort_order()
    {
        var image = Source("ImgUpscalerUI/Views/UpscaleView.xaml.cs");
        foreach (var page in new[] { Video, image })
        {
            Assert.Contains("!x.IsOfficial && x.Name == presetName", page);
            Assert.Contains("displayed = cur;", page);
            Assert.Contains("displayed[s]", page);
            Assert.Contains("WithOfficialPresets(new())", page);
            Assert.Contains("PresetPolicy.ReadEntries<", page);
            Assert.Contains("预设未保存", page);
            Assert.Contains(".corrupt", page);
        }
        Assert.Contains("if (!SaveImgPresets(existing))", image);
        Assert.Contains("if (!SavePresets(existing))", Video);
        Assert.Contains("2 => \"手动模式\"", Video);
        foreach (var view in new[] { "Upscale", "Video", "Audio", "Cutout" })
        {
            var page = Source($"ImgUpscalerUI/Views/{view}View.xaml.cs");
            Assert.Contains("LocalJson.Read<", page);
            Assert.Contains("AppSettings.WriteAtomic(SettingsFile", page);
            Assert.DoesNotContain("File.WriteAllText(SettingsFile", page);
        }
    }

    [Fact]
    public void Dual_view_samples_the_pair_without_resetting_rates_every_timer_tick()
    {
        var v = Video;
        int timer = v.IndexOf("private void StartBothSync()", StringComparison.Ordinal);
        int wrap = v.IndexOf("_bothWrapArmed = false;", timer, StringComparison.Ordinal);
        int reset = v.IndexOf("SyncBothRateOnly(mediaPlayer, mediaPlayer2);", wrap, StringComparison.Ordinal);
        int restart = v.IndexOf("leftWaitStartAt = nowBoth;", wrap, StringComparison.Ordinal);
        int follow = v.IndexOf("ObservePairClock(playbackSession, playbackSession2,", restart, StringComparison.Ordinal);
        Assert.True(timer < wrap && wrap < reset && reset < restart && restart < follow);
        Assert.DoesNotContain("SyncBothRateOnly(", v[restart..follow]);
        Assert.Contains("Math.Abs(session.PlaybackRate - rate) < 0.001", v);
        Assert.DoesNotContain("SetPlayerRate(right, baseRate *", v);
    }

    [Fact]
    public void Nonlooping_pair_clears_play_intent_before_seeking_both_at_end()
    {
        var v = Video;
        int timer = v.IndexOf("private void CmpTick(", StringComparison.Ordinal);
        int end = v.IndexOf("if (!_loopSeg)", timer, StringComparison.Ordinal);
        int stop = v.IndexOf("_cmpUserPlaying = false;", end, StringComparison.Ordinal);
        int seek = v.IndexOf("src.Position = TimeSpan.FromSeconds(origBase + last);", stop, StringComparison.Ordinal);
        int restart = v.IndexOf("bool bothStopped", end, StringComparison.Ordinal);
        Assert.True(timer < end && end < stop && stop < seek && seek < restart);
        Assert.Contains("eff.Position = TimeSpan.FromSeconds(last);", v[stop..restart]);
    }

    [Fact]
    public void List_rhythm_sample_is_cleaned_on_early_return_and_shutdown()
    {
        var service = Source("ImgUpscalerUI/VideoService.cs");
        var sample = service[service.IndexOf("Task<DupProfile> ProbeRhythmAsync(", StringComparison.Ordinal)..];
        sample = sample[..sample.IndexOf("Task<DupProfile> ProbeDupAsync(", StringComparison.Ordinal)];
        Assert.Contains("App.ActiveProcesses.TrackOutput(raw);", sample);
        Assert.Contains("finally", sample);
        Assert.Contains("if (raw != null) App.ActiveProcesses.DiscardOutput(raw);", sample);
    }

    [Fact]
    public void Disabled_interpolation_does_not_advertise_stale_target_fps()
    {
        Assert.Contains("double? targetFps = interp ? SelectedTargetFps() : null;", Video);
        Assert.Contains("!interp && DedupCheck.IsChecked == true", Video);
        Assert.Contains("去重后按内容帧率输出", Video);
    }

    [Fact]
    public void First_single_view_after_dual_view_resumes_even_if_only_original_was_reloaded()
    {
        var code = Video;
        Assert.Contains("ResumeLoadedPairAsync(viewGen, resumeT)", code);
        Assert.Contains("viewGen != _viewGen || !_instantPairActive", code);
        Assert.Contains("SyncInstantPairPositionAndState(resumeT, _cmpUserPlaying);", code);
        Assert.Contains("!_cmpUserPlaying || !IsPreviewOverlayActive", code);
        Assert.Contains("_effOpenedHandler = (s, _) => OnUiThread(", code);
        Assert.Contains("s == EffectPlayer?.MediaPlayer", code);
        Assert.Contains("if (!mediaPlayer.IsMuted) unmuted++;", code);
    }

    [Fact]
    public void Vfr_is_resolved_before_freezing_input_for_preview_and_export()
    {
        var v = Video;
        Assert.Contains("private bool? _isVfr;", v);
        Assert.Contains("item.IsVfr = vfr.Value;", v);
        int wait = v.IndexOf("await EnsureVfrAsync(it, cts.Token)", StringComparison.Ordinal);
        int freeze = v.IndexOf("var vfrSnapshot =", StringComparison.Ordinal);
        int pass = v.IndexOf("vfrPassthrough: vfrSnapshot[item]", StringComparison.Ordinal);
        Assert.True(wait > 0 && freeze > wait && pass > freeze);
        Assert.DoesNotContain("_ = ProbeVfrAsync", v);
        Assert.Contains("bool useListFps = _videos.Count > 1;", v);
    }

    [Fact]
    public void Portable_presets_exclude_machine_state_but_preserve_custom_parameters()
    {
        var value = new { OutDir = @"D:\private", Gpu = 9, Remember = true, SelectedOnly = true, TargetFps = "144", ImgQualityCustom = 63 };
        var json = PresetPolicy.Serialize(new[] { new { Name = "测试", Params = value } });
        using var doc = JsonDocument.Parse(json);
        var d = doc.RootElement[0].GetProperty("Params");
        foreach (var key in new[] { "OutDir","Remember","Gpu","SelectedOnly" }) Assert.False(d.TryGetProperty(key, out _));
        Assert.Equal("144", d.GetProperty("TargetFps").GetString());
        Assert.Equal(63, d.GetProperty("ImgQualityCustom").GetInt32());
        Assert.Equal(@"D:\private",value.OutDir);
        Assert.Equal("清晰max (3)", PresetPolicy.UniqueName(" 清晰max ", new[] {"清晰MAX","清晰MAX (2)"}));
    }

    [Theory]
    [InlineData(1,5,0)]
    [InlineData(2,5,1)]
    [InlineData(3,5,2)]
    [InlineData(4,5,3)]
    [InlineData(3,0,3)]
    [InlineData(4,0,3)]
    [InlineData(1,4,1)]
    public void Image_scale_migrates_only_when_old_layout_is_known(int index, int count, int expected)
        => Assert.Equal(expected, PresetPolicy.ImageScale(index,count));

    [Fact]
    public void Remember_reenable_audio_mix_selection_and_preset_wiring()
    {
        var i = Source("ImgUpscalerUI/Views/UpscaleView.xaml.cs");
        var a = Source("ImgUpscalerUI/Views/AudioView.xaml.cs");
        var c = Source("ImgUpscalerUI/Views/CutoutView.xaml.cs");
        Assert.Contains("finally { _settingsLoaded = true; }", i);
        Assert.Contains("SelectedOnlyCheck.Checked +=", i);
        Assert.Contains("SelectedOnlyCheck.Unchecked +=", i);
        Assert.Contains("ImgQualityCustomBox.Text = (d.ImgQualityCustom", i);
        Assert.Contains("SelectedOnly = SelectedOnlyCheck.IsChecked == true", c);
        Assert.Contains("SelectedOnlyCheck.IsChecked = d.SelectedOnly", c);
        foreach (var track in new[] {"CmVocals","CmAcc","CmOther1","CmOther2"})
        {
            Assert.Contains($"public bool {track} ", a);
            Assert.Contains($"{track}.IsChecked = d.{track};", a);
            Assert.Contains($"{track}.IsChecked = false;", a);
            Assert.Contains($"{track} = {track}?.IsChecked == true,", a);
        }
        foreach (var page in new[] { i, Video })
        {
            Assert.Contains("x.IsOfficial && x.Name == name", page);
            Assert.Contains("UniquePresetName(name, list)", page);
            Assert.Contains("AlhPro.Core.PresetPolicy.Serialize(", page);
        }
        var xaml = Source("ImgUpscalerUI/Views/VideoView.xaml");
        Assert.Contains("ManualProtectSmallMotionCheck\" Checked=\"Options_Changed\" Unchecked=\"Options_Changed\"", xaml);
        Assert.Contains("SelectedOnlyCheck\" Checked=\"Remember_Changed\" Unchecked=\"Remember_Changed\"", xaml);
        var shell = Source("ImgUpscalerUI/Views/MainPage.xaml.cs");
        Assert.Contains("_videoView?.FlushPendingSave();", shell);
        Assert.DoesNotContain("if (page0 == 3)", shell);
    }
}
