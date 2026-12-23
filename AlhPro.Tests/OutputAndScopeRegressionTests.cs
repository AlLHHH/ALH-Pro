using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class OutputAndScopeRegressionTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("alh-publish-");
    private string Item(string name) => Path.Combine(_dir.FullName, name);
    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData(".mp4")]
    [InlineData(".png")]
    public void Existing_files_and_directories_are_skipped_without_replacement(string ext)
    {
        var tmp = Item(".owned.tmp" + ext);
        var target = Item("片段" + ext);
        File.WriteAllText(tmp, "new");
        File.WriteAllText(target, "existing");
        Directory.CreateDirectory(Item("片段 (2)" + ext));
        var published = OutputCommitRules.PublishUnique(tmp, target);
        Assert.Equal(Item("片段 (3)" + ext), published);
        Assert.Equal("existing", File.ReadAllText(target));
        Assert.True(Directory.Exists(Item("片段 (2)" + ext)));
        Assert.Equal("new", File.ReadAllText(published));
        Assert.False(File.Exists(tmp));
    }

    [Fact]
    public async Task Concurrent_exports_keep_every_distinct_payload_and_return_their_actual_paths()
    {
        var target = Item("result.mp4");
        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            var tmp = Item($"task{i}.tmp.mp4");
            File.WriteAllText(tmp, $"video-{i}");
            var actual = OutputCommitRules.PublishUnique(tmp, target);
            Assert.Equal($"video-{i}", File.ReadAllText(actual));
            return actual;
        })).ToArray();
        var paths = await Task.WhenAll(tasks);
        Assert.Equal(tasks.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(target, paths);
        Assert.Equal(tasks.Length, Directory.GetFiles(_dir.FullName).Length);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.tmp.mp4"));
    }

    [Fact]
    public void Failed_or_canceled_publication_never_deletes_an_existing_destination()
    {
        var tmp = Item("new.tmp.mp4");
        var target = Item("clip.mp4");
        File.WriteAllText(target, "someone else");
        Assert.ThrowsAny<IOException>(() => OutputCommitRules.PublishUnique(tmp, target));
        File.WriteAllText(tmp, "owned");
        Assert.Throws<OperationCanceledException>(() =>
            OutputCommitRules.PublishUnique(tmp, target, new CancellationToken(canceled: true)));
        Assert.Throws<ArgumentException>(() => OutputCommitRules.PublishUnique(tmp, tmp));
        Assert.Throws<ArgumentException>(() => OutputCommitRules.PublishUnique(tmp, Item(Path.Combine("other", "video.mp4"))));
        Assert.Equal("someone else", File.ReadAllText(target));
        Assert.Equal("owned", File.ReadAllText(tmp));
        Assert.Equal(2, Directory.GetFiles(_dir.FullName).Length);
    }

    [Fact]
    public void Logging_after_a_recovered_move_cannot_repeat_it_or_report_failure()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Item("active.tmp.mp4");
        var target = Item("recovered.mp4");
        File.WriteAllText(source, "valid");
        using var locked = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cts = new CancellationTokenSource();
        int logged = 0;
        string actual = OutputCommitRules.PublishUnique(source, target, cts.Token, _ =>
        {
            if (++logged == 1) locked.Dispose();
            else
            {
                cts.Cancel();
                throw new IOException("log failed after commit");
            }
        });
        Assert.Equal(2, logged);
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(target, actual);
        Assert.Equal("valid", File.ReadAllText(actual));
        Assert.Single(Directory.GetFiles(_dir.FullName));
    }

    [Fact]
    public void Cancellation_interrupts_a_windows_sharing_violation_retry()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource();
        var source = Item("locked.tmp.mp4");
        var target = Item("result.mp4");
        File.WriteAllText(source, "ready");
        using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<OperationCanceledException>(() =>
                OutputCommitRules.PublishUnique(source, target, cts.Token, _ => cts.Cancel()));
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal("ready", File.ReadAllText(source));
        Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData("UpscaleView", "OutDirBox")]
    [InlineData("VideoView", "OutFileBox")]
    [InlineData("CutoutView", "OutDirBox")]
    public void Startup_keeps_an_offline_directory_and_presets_do_not_change_scope(string name, string box)
    {
        var view = ReadUi("Views", name + ".xaml.cs");
        Assert.DoesNotContain("Directory.Exists(d.OutDir)", view);
        Assert.Contains($"{box}.Text = d.OutDir;", view);
        Assert.Contains("_customOutDir = d.OutDir;", view);
        Assert.DoesNotContain("preset.Params.SelectedOnly =", view);
        Assert.DoesNotContain("preset.Params.OutDir =", view);
        Assert.Contains("Directory.CreateDirectory(", view);
    }

    [Fact]
    public void Cutout_and_region_processing_publish_only_their_own_staged_png()
    {
        var cut = ReadUi("Views", "CutoutView.xaml.cs");
        var region = ReadUi("Views", "UpscaleView.xaml.cs");
        Assert.Contains("CutoutAsync(srcPath, pending.TempPath,", cut);
        Assert.Contains("UpscaleRegionAsync(regionSrc, pending.TempPath,", region);
        Assert.Contains("await pending.PublishAsync(outPath, ct)", cut);
        Assert.Contains("await pending.PublishAsync(outPath)", region);
        Assert.DoesNotContain("File.Delete(outPath)", cut);
        var pending = ReadUi("PendingImageOutput.cs");
        Assert.Contains("OutputCommitRules.PublishUnique(TempPath, requestedPath", pending);
        Assert.Contains("if (!_published) App.ActiveProcesses.DiscardOutput(TempPath);", pending);
    }

    [Fact]
    public void A_completed_selection_is_skipped_and_the_hint_names_the_actual_action()
    {
        string view = ReadUi("Views", "VideoView.xaml.cs");
        string xaml = ReadUi("Views", "VideoView.xaml");
        Assert.Contains("new[] { pv.Item }", view);
        Assert.Contains("(onlySelected ? VideoList.SelectedItems.Cast<VideoItem>() : _videos)", view);
        Assert.Contains(".Where(v => !v.IsDone).ToArray();", view);
        Assert.Contains("选中的视频都已完成。再次处理前，请先点「重新激活」。", view);
        Assert.Contains("Content=\"重新激活\"", xaml);
        Assert.Contains("Click=\"ReRunVideoBtn_Click\"", xaml);
    }

    [Fact]
    public void A_batch_has_one_high_rate_warning_and_only_offers_usable_options()
    {
        string view = ReadUi("Views", "VideoView.xaml.cs");
        Assert.DoesNotContain("Title = \"高倍率补帧提醒\"", view);
        Assert.Contains("bool resourceRisk = interpOn && (highRate ||", view);
        Assert.Contains("bool offerCompatibility = FastModeCheck.IsChecked != true && (resourceRisk || weakDevice);", view);
        Assert.Contains("SecondaryButtonText = offerCompatibility ?", view);
        Assert.Contains("if (upOn && interpOn && dedupOn)", view);
        Assert.Contains("if (interpOn && (upOn || dedupOn))", view);
        Assert.Contains("if (peakUpMult > 1.0001 && (interpOn || dedupOn))", view);
    }

    private static string ReadUi(params string[] parts)
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root != null; root = root.Parent)
        {
            var file = Path.Combine(root.FullName, "ImgUpscalerUI", Path.Combine(parts));
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }
}
