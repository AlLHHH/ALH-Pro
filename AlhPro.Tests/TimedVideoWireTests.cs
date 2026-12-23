using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 零落盘 VFR 时间戳输入（NUT / V_UNCOMPRESSED）的字节契约与随包 FFmpeg 实测。
/// 这些测试不依赖 WinUI 主程序，可在离线 `dotnet test --no-restore` 下运行；
/// 找不到随包 FFmpeg 时集成用例直接跳过（不算失败），其余用例始终生效。
/// </summary>
public class TimedVideoWireTests
{
    private const int Width = 64;
    private const int Height = 48;

    private static readonly long[] VfrPts = { 0, 40_000, 100_000, 133_333, 200_000 };

    [Fact]
    public void Preamble_UsesNutVersion4PipeAndRgb24StreamHeader()
    {
        byte[] preamble = TimedVideoWire.BuildPreamble(Width, Height);
        Assert.True(preamble.Length > 32);
        Assert.Equal((byte)'n', preamble[0]);
        Assert.Equal((byte)'u', preamble[1]);
        Assert.Equal((byte)'t', preamble[2]);
        Assert.Equal((byte)'/', preamble[3]);
        Assert.Equal(0, preamble[24]);

        // 主头起始码 "NMzV\x1f_\x04\xad"，紧随其后是 version=4 / minor=1。
        Assert.Equal(new byte[] { 0x4E, 0x4D, 0x7A, 0x56, 0x1F, 0x5F, 0x04, 0xAD },
            preamble.Skip(25).Take(8).ToArray());
    }

    [Fact]
    public void Preamble_WithNominalFrameRate_AppendsInfoPacket_AndRejectsBadRational()
    {
        byte[] plain = TimedVideoWire.BuildPreamble(Width, Height);
        byte[] withRate = TimedVideoWire.BuildPreamble(Width, Height, "30000/1001");
        Assert.True(withRate.Length > plain.Length);
        Assert.Contains("r_frame_rate", Encoding.ASCII.GetString(withRate));
        Assert.Contains("30000/1001", Encoding.ASCII.GetString(withRate));

        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.BuildPreamble(Width, Height, "0/1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.BuildPreamble(Width, Height, "1000/1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.BuildPreamble(Width, Height, "60"));

        // FFmpeg 对最后一个视频包的猜测时长 = 1/名义帧率，末帧哨兵按它反推位置。
        Assert.Equal(40_000L, TimedVideoWire.GuessFrameDurationMicros("25/1"));
        Assert.InRange(TimedVideoWire.GuessFrameDurationMicros("30000/1001"), 33_366L, 33_368L);
        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.GuessFrameDurationMicros("0/0"));
    }

    [Fact]
    public void Crc32_AppendingItsOwnChecksum_YieldsZero()
    {
        byte[] payload = Encoding.ASCII.GetBytes("alh-timed-video-wire");
        uint crc = TimedVideoWire.Crc32(payload, 0, payload.Length);

        byte[] full = new byte[payload.Length + 4];
        Buffer.BlockCopy(payload, 0, full, 0, payload.Length);
        full[payload.Length] = (byte)crc;
        full[payload.Length + 1] = (byte)(crc >> 8);
        full[payload.Length + 2] = (byte)(crc >> 16);
        full[payload.Length + 3] = (byte)(crc >> 24);

        Assert.Equal(0u, TimedVideoWire.Crc32(full, 0, full.Length));
    }

    [Fact]
    public void FrameHeader_CarriesExactPtsAndSize_AndRejectsBadInput()
    {
        const int payloadBytes = Width * Height * 3;
        byte[] header = TimedVideoWire.BuildFrameHeader(133_333, payloadBytes);

        Assert.Equal(1, header[0]); // 1 号帧码（FLAG_CODED）
        int offset = 1;
        long flags = ReadVarInt(header, ref offset);
        Assert.Equal(0x29L, flags); // KEY | CODED_PTS | SIZE_MSB
        long codedPts = ReadVarInt(header, ref offset);
        Assert.Equal(133_333L + (1L << TimedVideoWire.PtsShift), codedPts);
        long size = ReadVarInt(header, ref offset);
        Assert.Equal(payloadBytes, size);
        Assert.Equal(header.Length, offset);

        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.BuildFrameHeader(-1, payloadBytes));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.BuildFrameHeader(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimedVideoWire.BuildPreamble(0, Height));
    }

    [Fact]
    public void BundledFfmpeg_PreservesExactVfrPts_FromTimedWire()
    {
        string? ffmpeg = FindRepoFile("engines", "ffmpeg", "ffmpeg.exe");
        string? ffprobe = FindRepoFile("engines", "ffmpeg", "ffprobe.exe");

        if (ffmpeg == null || ffprobe == null)
        {
            return; // 无随包 FFmpeg 的环境跳过真实链路，字节契约用例仍然生效。
        }

        string workDir = CreateWorkDir();
        try
        {
            string output = EncodeSample(ffmpeg, workDir, "timed", VfrPts, sentinelPts: -1, rate: null);
            double[] packets = ProbeValues(ffprobe, output, "packet", "pts_time");
            Assert.Equal(VfrPts.Length, packets.Length);
            for (int i = 0; i < VfrPts.Length; i++)
            {
                Assert.Equal(VfrPts[i], ToMicros(packets[i]));
            }
        }
        finally
        {
            Cleanup(workDir);
        }
    }

    [Fact]
    public void BundledFfmpeg_AcceptsLongVfrHold_OverOneSecond()
    {
        string? ffmpeg = FindRepoFile("engines", "ffmpeg", "ffmpeg.exe");
        string? ffprobe = FindRepoFile("engines", "ffmpeg", "ffprobe.exe");
        if (ffmpeg == null || ffprobe == null)
        {
            return;
        }
        // 中间一次 1.96s 的保持：旧实现 max_pts_distance=1s 时这一帧会被 NUT 解复用器直接丢弃。
        long[] pts = { 0, 40_000, 2_000_000 };
        string workDir = CreateWorkDir();
        try
        {
            string output = EncodeSample(ffmpeg, workDir, "longhold", pts, sentinelPts: -1, rate: null);
            double[] packets = ProbeValues(ffprobe, output, "packet", "pts_time");
            Assert.Equal(3, packets.Length);
            Assert.Equal(pts[2], ToMicros(packets[2]));

            double[] durations = ProbeValues(ffprobe, output, "frame", "duration_time");
            Assert.Equal(3, durations.Length);
            Assert.InRange(durations[1], 1.95, 1.97); // 第二帧被下一帧 PTS 定义为 1.96s
            double container = ProbeFormatDuration(ffprobe, output);
            Assert.InRange(container, 2.0, 2.1);
        }
        finally
        {
            Cleanup(workDir);
        }
    }

    [Fact]
    public void BundledFfmpeg_TailSentinel_DefinesLastFrameDuration()
    {
        string? ffmpeg = FindRepoFile("engines", "ffmpeg", "ffmpeg.exe");
        string? ffprobe = FindRepoFile("engines", "ffmpeg", "ffprobe.exe");
        if (ffmpeg == null || ffprobe == null)
        {
            return;
        }
        // NUT 不能携带 duration：在 end 处补一张同内容哨兵帧，末帧保持时长才会变成 2s。
        long[] pts = { 0, 40_000, 2_000_000 };
        string workDir = CreateWorkDir();
        try
        {
            string output = EncodeSample(ffmpeg, workDir, "tailsentinel", pts, sentinelPts: 4_000_000, rate: "25/1");
            double[] packets = ProbeValues(ffprobe, output, "packet", "pts_time");
            Assert.Equal(4, packets.Length);
            Assert.Equal(4_000_000L, ToMicros(packets[3]));

            double[] durations = ProbeValues(ffprobe, output, "frame", "duration_time");
            Assert.Equal(4, durations.Length);
            Assert.InRange(durations[2], 1.95, 2.05); // 末帧真实保持 2s（由哨兵 PTS 定义）
            // 哨兵自身再占 1/25s，容器结束 = 4.04s，不再是错误的 2.04s。
            Assert.InRange(ProbeFormatDuration(ffprobe, output), 4.03, 4.06);
        }
        finally
        {
            Cleanup(workDir);
        }
    }

    [Fact]
    public void BundledFfmpeg_NominalFrameRate_ControlsTailGuessDuration()
    {
        string? ffmpeg = FindRepoFile("engines", "ffmpeg", "ffmpeg.exe");
        string? ffprobe = FindRepoFile("engines", "ffmpeg", "ffprobe.exe");
        if (ffmpeg == null || ffprobe == null)
        {
            return;
        }
        long[] pts = { 0, 40_000 };
        string workDir = CreateWorkDir();
        try
        {
            string output = EncodeSample(ffmpeg, workDir, "rate50", pts, sentinelPts: -1, rate: "50/1");
            double[] durations = ProbeValues(ffprobe, output, "frame", "duration_time");
            Assert.Equal(2, durations.Length);
            // INFO r_frame_rate=50/1 -> 末帧猜测时长 = 1/50s（默认是 1/25s）。
            Assert.InRange(durations[1], 0.019, 0.021);
        }
        finally
        {
            Cleanup(workDir);
        }
    }

    private static string EncodeSample(string ffmpeg, string workDir, string name, IReadOnlyList<long> pts, long sentinelPts, string? rate)
    {
        string output = Path.Combine(workDir, name + ".mp4");
        var startInfo = new ProcessStartInfo(ffmpeg,
            $"-hide_banner -loglevel error -y -f nut -i pipe:0 -c:v ffv1 -enc_time_base 1/1000000 -fps_mode passthrough \"{output}\"")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using Process producer = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动随包 ffmpeg");
        var stderr = producer.StandardError.ReadToEndAsync();
        var stdout = producer.StandardOutput.ReadToEndAsync();
        using (Stream stdin = producer.StandardInput.BaseStream)
        {
            WriteAll(stdin, TimedVideoWire.BuildPreamble(Width, Height, rate));
            WriteAll(stdin, TimedVideoWire.BuildSyncPoint(pts[0]));
            for (int i = 0; i < pts.Count; i++)
            {
                byte[] frame = MakeFrame(i);
                WriteAll(stdin, TimedVideoWire.BuildFrameHeader(pts[i], frame.Length));
                WriteAll(stdin, frame);
            }
            if (sentinelPts > pts[pts.Count - 1])
            {
                byte[] tail = MakeFrame(pts.Count - 1);
                WriteAll(stdin, TimedVideoWire.BuildFrameHeader(sentinelPts, tail.Length));
                WriteAll(stdin, tail);
            }
        }
        if (!producer.WaitForExit(30_000))
        {
            producer.Kill(true);
            throw new TimeoutException("随包 ffmpeg 读取时间戳 NUT 超时");
        }
        stdout.GetAwaiter().GetResult();
        string message = stderr.GetAwaiter().GetResult();
        Assert.True(producer.ExitCode == 0, "ffmpeg 编码失败: " + message);
        return output;
    }

    private static byte[] MakeFrame(int index)
    {
        byte[] frame = new byte[Width * Height * 3];
        byte r = (byte)(index * 40);
        byte g = (byte)(index * 20);
        byte b = (byte)(index * 90);
        for (int i = 0; i < frame.Length; i += 3)
        {
            frame[i] = r;
            frame[i + 1] = g;
            frame[i + 2] = b;
        }
        return frame;
    }

    private static double[] ProbeValues(string ffprobe, string path, string entry, string field)
    {
        string json = RunProbe(ffprobe, path, $"-show_entries {entry} -of json");
        using var document = JsonDocument.Parse(json);
        // ffprobe JSON 的集合键是复数：packet -> packets，frame -> frames。
        string key = entry == "packet" ? "packets" : entry == "frame" ? "frames" : entry;
        if (!document.RootElement.TryGetProperty(key, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<double>();
        }
        var values = new List<double>();
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.TryGetProperty(field, out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                values.Add(parsed);
            }
        }
        return values.ToArray();
    }

    private static double ProbeFormatDuration(string ffprobe, string path)
    {
        string json = RunProbe(ffprobe, path, "-show_entries format=duration -of json");
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("format", out JsonElement format)
            && format.TryGetProperty("duration", out JsonElement duration)
            && double.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            return parsed;
        }
        return 0.0;
    }

    private static string RunProbe(string ffprobe, string path, string args)
    {
        var startInfo = new ProcessStartInfo(ffprobe, $"-v error -select_streams v:0 {args} \"{path}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using Process probe = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动随包 ffprobe");
        var readOut = probe.StandardOutput.ReadToEndAsync();
        var readError = probe.StandardError.ReadToEndAsync();
        if (!probe.WaitForExit(30_000))
        {
            probe.Kill(true);
            throw new TimeoutException("随包 ffprobe 超时");
        }
        string output = readOut.GetAwaiter().GetResult();
        string error = readError.GetAwaiter().GetResult();
        Assert.True(probe.ExitCode == 0, "ffprobe 失败: " + error);
        return output;
    }

    private static long ToMicros(double seconds)
    {
        return (long)Math.Round(seconds * 1_000_000.0);
    }

    private static string CreateWorkDir()
    {
        string workDir = Path.Combine(Path.GetTempPath(), "alh-timed-wire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        return workDir;
    }

    private static void Cleanup(string workDir)
    {
        try
        {
            Directory.Delete(workDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void WriteAll(Stream stream, byte[] bytes)
    {
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static long ReadVarInt(byte[] data, ref int offset)
    {
        long value = 0;
        while (true)
        {
            byte b = data[offset++];
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }
    }

    private static string? FindRepoFile(params string[] relative)
    {
        foreach (string root in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            {
                string path = Path.Combine(new[] { dir.FullName }.Concat(relative).ToArray());
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }
        return null;
    }
}
