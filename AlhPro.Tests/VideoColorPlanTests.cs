using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public class VideoColorPlanTests
{
    private const string Scale = "scale=trunc(iw/2)*2:trunc(ih/2)*2";

    [Fact]
    public void Missing_tags_followed_by_known_tags_do_not_change_either_job()
    {
        var unknown = new VideoColorPlan(null, "reserved", "unspecified", "unknown");
        var sd = new VideoColorPlan("pc", "smpte170m", "smpte170m", "smpte170m");
        var hd = new VideoColorPlan("pc", "bt709", "bt709", "bt709");
        Assert.Contains("-colorspace bt709", unknown.InputArgs);
        Assert.Equal("bt709", unknown.InputMatrix);
        Assert.Equal(ColorTagPlan.Bt709Args, unknown.ColorArgs);
        Assert.Empty(sd.InputArgs);
        Assert.Null(sd.SdrFilter);
        Assert.Equal("bt601", sd.InputMatrix);
        Assert.Equal("out_color_matrix=bt601:out_range=pc", sd.OutputScaleOptions);
        Assert.Contains("matrix_coefficients=6", sd.VuiCodes);
        Assert.Empty(hd.InputArgs);
        Assert.Equal("out_color_matrix=bt709:out_range=tv", hd.OutputScaleOptions);
        Assert.Equal(ColorTagPlan.Bt709Args, hd.ColorArgs);
    }

    [Theory]
    [InlineData("bt709", "bt709", "smpte170m", "bt601")]
    [InlineData("bt709", "bt709", "bt470bg", "bt601")]
    [InlineData(null, "unknown", "bt470bg", "bt709")]
    public void Known_matrix_is_preserved_even_when_other_tags_are_mixed_or_missing(
        string? primaries, string? transfer, string matrix, string output)
    {
        var plan = new VideoColorPlan("tv", primaries, transfer, matrix);
        Assert.Null(plan.SdrFilter);
        Assert.DoesNotContain("-colorspace", plan.InputArgs);
        Assert.Contains("in_color_matrix=bt601", plan.DecodeFilter(Scale, jpeg: false));
        Assert.Equal(output, plan.OutputMatrix);
    }

    [Theory]
    [InlineData("smpte2084")]
    [InlineData("arib-std-b67")]
    public void Hdr_is_tonemapped_once_before_jpeg_or_rgb_conversion(string transfer)
    {
        var plan = new VideoColorPlan("tv", "bt2020", transfer, "bt2020nc");
        foreach (bool jpeg in new[] { false, true })
        {
            string filter = plan.DecodeFilter(Scale, jpeg);
            Assert.Equal(2, filter.Split("tonemap=").Length);
            Assert.Contains("format=yuv420p,scale=iw:ih:in_color_matrix=bt709", filter);
        }
        Assert.Equal(ColorTagPlan.Bt709Args, plan.ColorArgs);
        var partial = new VideoColorPlan("tv", "bt2020", transfer, null);
        Assert.Contains("setparams=colorspace=bt2020nc", partial.SdrFilter);
        Assert.Contains("tonemap=", partial.SdrFilter);
        Assert.DoesNotContain("color_trc", partial.InputArgs);
    }

    [Theory]
    [InlineData(720, 480, "bt601")]
    [InlineData(576, 720, "bt601")]
    [InlineData(1024, 576, "bt601")]
    [InlineData(1280, 720, "bt709")]
    [InlineData(1080, 1920, "bt709")]
    [InlineData(0, 0, "bt709")]
    public void Only_untagged_sd_uses_the_sd_default(int w, int h, string matrix)
    {
        Assert.Equal(matrix, new VideoColorPlan(null, null, null, null, w, h).InputMatrix);
        Assert.Equal("bt709", new VideoColorPlan(null, "bt709", null, null, w, h).InputMatrix);
        Assert.Equal("bt709", new VideoColorPlan(null, null, null, "bt709", w, h).InputMatrix);
        Assert.Equal("bt601", new VideoColorPlan(null, "smpte170m", null, null, w, h).InputMatrix);
    }

    [Theory]
    [InlineData("smpte2084", false)]
    [InlineData("smpte2084", true)]
    [InlineData("arib-std-b67", false)]
    [InlineData("arib-std-b67", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task Missing_metadata_matches_reference_pixels(string? hdr, bool jpeg)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "engines", "ffmpeg", "ffmpeg.exe")))
            dir = dir.Parent;
        if (dir == null) return;
        string ffmpeg = Path.Combine(dir.FullName, "engines", "ffmpeg", "ffmpeg.exe");
        var reference = hdr == null
            ? new VideoColorPlan("tv", "smpte170m", "smpte170m", "smpte170m")
            : new VideoColorPlan("tv", "bt2020", hdr, "bt2020nc");
        var actual = new VideoColorPlan("tv", null, hdr, null, 720, 480);
        byte[] pixels = Enumerable.Repeat((ushort)509, 8192)
            .Concat(Enumerable.Repeat((ushort)410, 2048))
            .Concat(Enumerable.Repeat((ushort)320, 2048)).SelectMany(BitConverter.GetBytes).ToArray();
        async Task<byte[]> Decode(VideoColorPlan plan, string tags)
        {
            var mid = await Run(ffmpeg, pixels, $"-f rawvideo -pix_fmt yuv420p10le -s 128x64 -color_range tv {tags} -i pipe:0 " +
                $"-vf {plan.DecodeFilter(Scale, jpeg)} " +
                (jpeg ? "-c:v mjpeg -q:v 2 -f image2pipe" : "-pix_fmt rgb24 -f rawvideo"));
            return jpeg ? await Run(ffmpeg, mid, "-f mjpeg -i pipe:0 -pix_fmt rgb24 -f rawvideo") : mid;
        }
        string full = hdr == null ? "-colorspace smpte170m -color_primaries smpte170m -color_trc smpte170m"
            : $"-colorspace bt2020nc -color_primaries bt2020 -color_trc {hdr}";
        byte[] expected = await Decode(reference, full);
        byte[] result = await Decode(actual, hdr == null ? actual.InputArgs : $"-color_trc {hdr}");
        Assert.Equal(128 * 64 * 3, result.Length);
        Assert.Equal(expected.Length, result.Length);
        Assert.True(expected.Any(c => c > 30));
        Assert.InRange(expected.Zip(result, (a, b) => Math.Abs(a - b)).Max(), 0, 2);
    }

    // 用随包 FFmpeg 真实往返一帧。分别覆盖无标记 RGB 管道和已标记 709 → JPG → 709。
    // 色块中心应接近原始 YUV，单测只检查输出标签无法发现 JPG 中间帧的矩阵错误。
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Bt709_pixels_survive_a_real_round_trip(bool jpeg, bool tagged)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "engines", "ffmpeg", "ffmpeg.exe")))
            dir = dir.Parent;
        if (dir == null) return; // 源码检出可以不含引擎。
        string ffmpeg = Path.Combine(dir.FullName, "engines", "ffmpeg", "ffmpeg.exe");
        var plan = tagged ? new VideoColorPlan("tv", "bt709", "bt709", "bt709") : VideoColorPlan.Default;
        // 128×64，四个 32 像素宽的红、绿、蓝、灰色块。YUV420p 的色度平面为半宽半高。
        byte[][] planes = [[84, 145, 86, 126], [105, 92, 187, 128], [201, 61, 107, 128]];
        byte[] src = planes.SelectMany((values, i) =>
        {
            int w = i == 0 ? 128 : 64;
            return Enumerable.Range(0, w * w / 2).Select(k => values[(k % w) / (w / 4)]);
        }).ToArray();
        string inputTags = tagged ? ColorTagPlan.Bt709Args : plan.InputArgs;
        var mid = await Run(ffmpeg, src, $"-f rawvideo -pix_fmt yuv420p -s 128x64{inputTags} -i pipe:0 " +
            $"-vf {plan.DecodeFilter(Scale, jpeg)} " +
            (jpeg ? "-c:v mjpeg -q:v 2 -f image2pipe" : "-pix_fmt rgb24 -f rawvideo"));
        var dst = await Run(ffmpeg, mid, (jpeg ? "-f mjpeg" : "-f rawvideo -pix_fmt rgb24 -s 128x64") +
            " -i pipe:0 -vf " + (jpeg ? plan.JpegToVideoFilter : $"scale={plan.OutputScaleOptions},format=yuv420p") +
            " -pix_fmt yuv420p -f rawvideo");
        Assert.Equal(src.Length, dst.Length);
        foreach (int start in new[] { 0, 8192, 10240 })
        {
            int w = start == 0 ? 128 : 64;
            for (int x = w / 8; x < w; x += w / 4)
            {
                int i = start + (w / 4) * w + x;
                Assert.InRange(Math.Abs(src[i] - dst[i]), 0, 4);
            }
        }
    }

    private static async Task<byte[]> Run(string ffmpeg, byte[] input, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(ffmpeg, $"-v error {args} pipe:1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var output = new MemoryStream();
        try
        {
            var read = proc.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            var errors = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
            proc.StandardInput.Close();
            await Task.WhenAll(read, errors, proc.WaitForExitAsync(timeout.Token));
            Assert.True(proc.ExitCode == 0, await errors);
            return output.ToArray();
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }
}
