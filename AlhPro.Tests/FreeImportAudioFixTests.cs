using System;
using System.IO;
using System.Text.RegularExpressions;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 免费版 2026-12-07 两项修复的回归测试:
///   1) 图片页批量导入:缩略图只解码 240 DIP、尺寸探测走后台只读容器头,不再整图解码;
///   2) 音频分频点:8kHz 分频必须真的落在 8kHz(修复前 FirKaiserLowpass 收到 fc/nyq,
///      实际截止频率翻倍到 16kHz,12kHz 原声几乎无衰减地留在输出里)。
/// </summary>
public class FreeImportAudioFixTests
{
    // ---------- 1. 音频分频点数值判据 ----------

    [Fact]
    public void SpectralMerge_at_8kHz_rejects_both_12k_original_and_6k_enhanced_tones()
    {
        const int n = 65536;
        const int sr = 44100;
        const double amp = 0.5;

        var original = Sine(n, 12000.0, sr, amp);   // 只放 12kHz(分频点以上,应被低通压掉)
        var enhanced = Sine(n, 6000.0, sr, amp);    // 只放 6kHz(分频点以下,应被互补高通压掉)

        var merged = AudioResample.SpectralMerge(original, enhanced, sr, 8000.0, 1024);
        Assert.Equal(n, merged.Length);

        // 避开首尾各 2000 样本的滤波器边缘效应,中段加 Hann 窗测单频幅度
        const int skip = 2000;
        double db12 = 20 * Math.Log10(ToneAmpMiddle(merged, 12000.0, sr, skip) / amp);
        double db6 = 20 * Math.Log10(ToneAmpMiddle(merged, 6000.0, sr, skip) / amp);

        // 修复前:fc/nyq 让实际截止 = 16kHz → 12kHz 原声几乎原样通过(实测 0.0 dB)→ 本断言必然红。
        // 修复后:两路都进入阻带(实测约 −87dB / −97dB),这里只要求 < −20dB,给足数值余量。
        Assert.True(db12 < -20.0, $"8kHz 分频后 12kHz 原声仍残留 {db12:F1} dB(应 < −20 dB):分频点没有落在 8kHz");
        Assert.True(db6 < -20.0, $"8kHz 分频后 6kHz 增强源仍残留 {db6:F1} dB(应 < −20 dB):互补高通没有挡住分频点以下");
    }

    private static double[] Sine(int len, double hz, int sr, double amp)
    {
        var x = new double[len];
        for (int i = 0; i < len; i++) x[i] = amp * Math.Sin(2 * Math.PI * hz * i / sr);
        return x;
    }

    /// <summary>中段(skip..len-skip)加 Hann 窗的单频 DFT 幅度;避开滤波器首尾瞬态。</summary>
    private static double ToneAmpMiddle(double[] y, double hz, int sr, int skip)
    {
        int seg = y.Length - 2 * skip;
        double re = 0, im = 0, wsum = 0;
        for (int i = 0; i < seg; i++)
        {
            double w = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (seg - 1)));
            double ph = 2 * Math.PI * hz * (skip + i) / sr;
            re += y[skip + i] * w * Math.Cos(ph);
            im += y[skip + i] * w * Math.Sin(ph);
            wsum += w;
        }
        return 2.0 * Math.Sqrt(re * re + im * im) / wsum;
    }

    // ---------- 2. 图片页缩略图/批量探测源码契约 ----------

    [Fact]
    public void ImageToolGrid_thumbnails_are_downscaled_and_probe_runs_off_ui_thread()
    {
        string src = ReadRepoFile("ImgUpscalerUI", "Views", "ImageToolGrid.xaml.cs");

        // 必备实现:缩略图降采样、释放、后台探测
        Assert.Contains("CreateThumbnail", src);
        Assert.Contains("ReleaseThumb", src);
        Assert.Contains("DecodePixelWidth = 240", src);
        Assert.Contains("ProbeImageAsync", src);

        // 旧的整图缩略图写法必须消失(裁剪大图预览用的是 _cropItem.Path,不在本禁令内)
        Assert.DoesNotContain("new BitmapImage(new Uri(item.Path))", src);
        Assert.DoesNotContain("new BitmapImage(new Uri(path))", src);
        Assert.DoesNotContain("new BitmapImage(new Uri(newPath))", src);

        // AddImagesAsync 只负责收集候选 + await 探测结果,不在 UI 线程同步整图解码/等进程
        string add = Slice(src, "public async Task AddImagesAsync", "/// <summary>后台轻量探测宽高");
        Assert.Contains("ProbeImageAsync", add);
        Assert.Contains("CreateThumbnail", add);
        Assert.DoesNotContain("new System.Drawing.Bitmap", add);
        Assert.DoesNotContain("new Bitmap(path)", add);
        Assert.DoesNotContain("WaitForExit", add);

        // 探测:Task.Run 包裹 WIC 读头 → ffprobe → GDI+ 兜底,全程在线程池
        string probe = Slice(src, "private static Task<(bool Ok, int Width, int Height)> ProbeImageAsync", "private static (bool Available, bool Readable, int Width, int Height) ProbeWithFfprobe");
        Assert.Contains("Task.Run", probe);
        // WinRT/WinUI 的 BitmapDecoder 只读容器头;不要误用 WPF 的 BitmapCreateOptions/BitmapCacheOption。
        Assert.Contains("BitmapDecoder.CreateAsync", probe);
        Assert.DoesNotContain("BitmapCreateOptions", probe);
        Assert.DoesNotContain("BitmapCacheOption", probe);
        Assert.Contains("OrientedPixelWidth", probe);    // EXIF 方向后的宽高,与预览方向一致
        Assert.Contains("OrientedPixelHeight", probe);
        Assert.Contains("ProbeWithFfprobe", probe);
        Assert.Contains("ProbeWithGdi", probe);

        string gdi = Slice(src, "private static bool ProbeWithGdi", "private static BitmapImage CreateThumbnail");
        Assert.Contains("new System.Drawing.Bitmap(path)", gdi);
        Assert.Contains("using var b", gdi);   // 读完尺寸立即 Dispose,不把整图驻留

        // 删除选中(2 条路径)/清空列表/裁剪替换都必须释放旧缩略图
        Assert.True(Regex.Matches(src, @"ReleaseThumb\(").Count >= 5,
            "ReleaseThumb 至少应覆盖:定义 + 删除(处理中暂停)+ 删除 + 清空 + 裁剪替换");
    }

    private static string Slice(string text, string startMarker, string endMarker)
    {
        int start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到源码起点标记:" + startMarker);
        int end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, "找不到源码终点标记:" + endMarker);
        return text.Substring(start, end - start);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI")) &&
                Directory.Exists(Path.Combine(dir.FullName, "AlhPro.Core")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录");
    }

    private static string ReadRepoFile(params string[] parts)
        => File.ReadAllText(Path.Combine(RepoRoot(), Path.Combine(parts)));
}
