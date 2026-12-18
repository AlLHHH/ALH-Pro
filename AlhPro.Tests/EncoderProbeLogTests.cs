using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>硬编探测的失败原因必须带得住 ffmpeg 的原话。
///
/// 【真机事故 2026-11-16】那位 RTX 3060 用户的诊断包里,六档编码器的失败原因全长这样:
///   `h264_nvenc:[命令] 命令失败 (exit -40):`
/// 冒号后面是空的 —— 因为日志只留了 stderr 的**第一行**,而 ffmpeg 把真因写在第二行往后
/// (例如 `[h264_nvenc @ ...] Cannot load nvcuda.dll` / `Driver does not support the required
/// nvenc API version`)。
/// 结果:用户在 QQ 群里只能被问"再跑一次给我看日志",我们也只能猜。
/// 所以这里钉死两件事:①取头部要取多行;②探测失败的原因不许再退回"只取一行"。</summary>
public class EncoderProbeLogTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ImgUpscalerUI", "Views", "MainPage.xaml")))
            d = d.Parent;
        Assert.NotNull(d);
        return d!.FullName;
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void Multi_line_ffmpeg_error_keeps_the_three_head_lines()
    {
        string stderr =
            "[h264_nvenc @ 000001] Cannot load nvcuda.dll\r\n"
            + "[h264_nvenc @ 000001] Driver does not support the required nvenc API version. Required: 13.1 Found: 12.2\r\n"
            + "[h264_nvenc @ 000001] The minimum required Nvidia driver for nvenc is 610.00 or newer\r\n"
            + "Conversion failed!\r\n";

        string head = AlhPro.Core.VideoEncodeGuard.HeadOf(stderr, 3, 300);

        Assert.Contains("Cannot load nvcuda.dll", head);
        Assert.Contains("nvenc API version", head);           // 真因常在第二行
        Assert.DoesNotContain("Conversion failed!", head);     // 只取前 3 行,不把整段倒进日志
    }

    [Fact]
    public void Probe_failure_reason_is_built_from_three_lines_not_one()
    {
        string code = Read("ImgUpscalerUI", "VideoService.Encode.cs");

        // 三处给用户/日志看的原因都走 OneLineHead(多行)
        Assert.Contains("lastWhy = OneLineHead(ex.Message);", code);
        Assert.Contains("{OneLineHead(detail)}", code);
        Assert.Contains("OneLineHead(lastDetail)", code);

        // 【2026-12-15 修】OneLineHead 改走 ExtractErrorSummary(过滤 banner/Input #0,优先取真实错误行),
        // 不再对已拼装的 DescribeProcessFailure 文本做二次头部截断。
        Assert.Contains("VideoEncodeGuard.ExtractErrorSummary(text, 3, 300)", code);
        // 每次探测尝试(主/备 ffmpeg、去 preset)的原因都要汇总留下,不许只保留最后一次
        Assert.Contains("attemptReasons.Add(", code);
        Assert.Contains("attemptReasons.Distinct()", code);
        // 探测命令必须带 -hide_banner,别让版本横幅吃掉头部预算
        Assert.Contains("-y -hide_banner -f lavfi", code);

        // 不许再出现"只取第一行"的写法(事故根因)
        Assert.DoesNotContain("Split('\\n')[0]", code);
        Assert.DoesNotContain("private static string FirstLine", code);
    }

    /// <summary>【2026-12-15】真实诊断包里 OneLineHead 只取到「命令失败」+「ffmpeg version」/「Input #0」,
    /// 真正报错行在 DescribeProcessFailure 拼出来的尾部 500 字符里被二次截断丢掉。
    /// 这里钉住:ExtractErrorSummary 必须提取出尾部真实错误行,并过滤横幅/输入信息。</summary>
    [Fact]
    public void Error_summary_keeps_the_real_tail_error_and_filters_banner_and_input_lines()
    {
        string stderr =
            "ffmpeg version N-126247-gb79d4c4c0a-20260823 Copyright (c) 2000-2026 the FFmpeg developers\n"
            + "built with gcc 15.2.0 (GCC)\n"
            + "configuration: --enable-gpl --enable-libx264\n"
            + "libavutil      59. 55.100 / 59. 55.100\n"
            + "Input #0, lavfi, from 'testsrc=size=1280x720:rate=30:duration=0.4':\n"
            + "  Duration: 00:00:00.40, start: 0.000000, bitrate: N/A\n"
            + "  Stream #0:0: Video: rawvideo (RGB[24]), rgb24, 1280x720, 30 fps, 30 tbr, 30 tbn\n"
            + "Stream mapping:\n"
            + "  Stream #0:0 -> #0:0 (rawvideo (native) -> h264 (h264_nvenc))\n"
            + new string('x', 700) + "\n"
            + "[h264_nvenc @ 000001] Cannot load nvcuda.dll\n"
            + "[h264_nvenc @ 000001] Driver does not support the required nvenc API version. Required: 13.1 Found: 12.2\n"
            + "[h264_nvenc @ 000001] No capable devices found\n"
            + "Conversion failed!\n";

        string described = AlhPro.Core.VideoEncodeGuard.DescribeProcessFailure("探测", -40, stderr);
        string summary = AlhPro.Core.VideoEncodeGuard.ExtractErrorSummary(described, 3, 300);

        Assert.Contains("Cannot load nvcuda.dll", summary);
        Assert.Contains("nvenc API version", summary);
        Assert.Contains("No capable devices found", summary);
        Assert.DoesNotContain("ffmpeg version", summary);
        Assert.DoesNotContain("Input #0", summary);
        Assert.DoesNotContain("Stream #", summary);
        Assert.DoesNotContain("命令失败 (exit -40)", summary);
        Assert.True(summary.Length <= 300, $"摘要必须受 300 字符上限约束,实际 {summary.Length}");

        // 未截断(完整输出)形态同样要过滤横幅/Input #0,直接给真因
        string shortDescribed = AlhPro.Core.VideoEncodeGuard.DescribeProcessFailure(
            "探测", -40,
            "ffmpeg version 8.1 Copyright (c) 2000-2026\nInput #0, lavfi, from 'testsrc':\n  Stream #0:0: Video: rawvideo\n"
            + "[h264_nvenc @ 0x1] Driver does not support the required nvenc API version\nConversion failed!");
        string shortSummary = AlhPro.Core.VideoEncodeGuard.ExtractErrorSummary(shortDescribed, 3, 300);
        Assert.Contains("nvenc API version", shortSummary);
        Assert.DoesNotContain("ffmpeg version", shortSummary);
        Assert.DoesNotContain("Input #0", shortSummary);
    }
}