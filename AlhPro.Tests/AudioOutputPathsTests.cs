using System;
using System.IO;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class AudioOutputPathsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("alh-audio-out-");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_destination_uses_each_original_directory(string? input)
    {
        var output = AudioOutputPaths.PrepareDirectory(input);
        Assert.Null(output);
        var first = Path.Combine(_root.FullName, "影片", "样片.mp4");
        var second = Path.Combine(_root.FullName, "录音", "样片.wav");
        Assert.Equal(Path.Combine(_root.FullName, "影片", "样片_增强.wav"),
            new AudioOutputPaths(first, output, ".wav").ForEffect("增强"));
        Assert.Equal(Path.Combine(_root.FullName, "录音", "样片_增强.wav"),
            new AudioOutputPaths(second, output, ".wav").ForEffect("增强"));
    }

    [Fact]
    public void Pasted_folder_is_created_without_leaving_a_probe_and_all_effects_use_it()
    {
        var target = Path.Combine(_root.FullName, "分轨 导出", "批次 1");
        var output = AudioOutputPaths.PrepareDirectory($"  \"{target}\"  ");
        Assert.Equal(target, output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        var paths = new AudioOutputPaths(Path.Combine(_root.FullName, "a.b.mov"), output, ".flac");
        foreach (string effect in new[] { "增强", "人声", "伴奏", "升采样率", "自定义" })
            Assert.Equal(Path.Combine(target, $"a.b_{effect}.flac"), paths.ForEffect(effect));
        var (vocals, music) = paths.ForSeparation();
        Assert.Equal(Path.Combine(target, "a.b_分离", "人声.flac"), vocals);
        Assert.Equal(Path.Combine(target, "a.b_分离", "伴奏.flac"), music);
        Assert.True(Directory.Exists(Path.GetDirectoryName(vocals)));
    }

    [Fact]
    public void Repeated_names_in_one_folder_do_not_replace_outputs()
    {
        var first = new AudioOutputPaths(Path.Combine(_root.FullName, "A", "音乐.wav"), _root.FullName, ".mp3");
        var next = new AudioOutputPaths(Path.Combine(_root.FullName, "B", "音乐.mp4"), _root.FullName, ".mp3");
        File.WriteAllText(first.ForEffect("增强"), "existing");
        Assert.Equal(Path.Combine(_root.FullName, "音乐_增强 (2).mp3"), next.ForEffect("增强"));
        var stems = first.ForSeparation();
        File.WriteAllText(stems.Vocals, "existing");
        File.WriteAllText(stems.Accompaniment, "existing");
        var pair = next.ForSeparation();
        Assert.Equal("人声 (2).mp3", Path.GetFileName(pair.Vocals));
        Assert.Equal("伴奏 (2).mp3", Path.GetFileName(pair.Accompaniment));
        Assert.Equal("existing", File.ReadAllText(stems.Vocals));
    }

    [Fact]
    public void Invalid_destination_is_not_silently_replaced_with_the_source_directory()
    {
        var file = Path.Combine(_root.FullName, "already.wav");
        File.WriteAllText(file, "existing");
        Assert.Throws<IOException>(() => AudioOutputPaths.PrepareDirectory(file));
        Assert.Throws<ArgumentException>(() => AudioOutputPaths.PrepareDirectory("relative"));
        Assert.Throws<ArgumentException>(() => AudioOutputPaths.PrepareDirectory(_root.FullName + "\0bad"));
        Assert.Equal("existing", File.ReadAllText(file));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
