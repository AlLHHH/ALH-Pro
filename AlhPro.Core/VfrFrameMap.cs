using System.Globalization;
using System.Text;

namespace AlhPro.Core;

/// <summary>为文件兼容流程生成 FFmpeg fsync 时间表，避免长视频的逐段表达式超过 Windows 命令行限制。</summary>
public static class VfrFrameMap
{
    public const int InlineLimit = 16_000;

    // 第一列是 image2 顺序帧号，第二列是以微秒为单位的目标起点。
    // fsync 同时使用第三列作为默认帧时长，按真实尾帧设定该值，后续滤镜将起点换算回微秒。
    public static int Write(TextWriter output, IReadOnlyList<double> durations, CancellationToken ct)
    {
        if (durations.Count == 0) throw new InvalidDataException("帧时长表为空");
        int lastUs = checked((int)Math.Round(durations[^1] * 1e6));
        if (lastUs <= 0) throw new InvalidDataException("末帧时长无效");
        double seconds = 0;
        long previous = -1;
        for (int i = 0; i < durations.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long startUs = checked((long)Math.Round(seconds * 1e6));
            if (startUs <= previous || !double.IsFinite(durations[i]) || durations[i] <= 0)
                throw new InvalidDataException($"第 {i + 1} 帧的时间戳无效");
            output.WriteLine(FormattableString.Invariant($"{i} {startUs} {lastUs}/1000000"));
            seconds += durations[i];
            previous = startUs;
        }
        return lastUs;
    }

    // NVDEC 解码图片时可能不传帧时长。MP4 末帧没有下一帧来推导时长，必须明确给出。
    // 沿用编码器已有的颜色元数据过滤器，只改最后一个包，其他包的时长不动。
    public static string LastPacketFilter(int count, double duration)
    {
        if (count < 1 || !double.IsFinite(duration) || duration <= 0)
            throw new InvalidDataException("末帧时长无效");
        return FormattableString.Invariant($@",setts=duration=if(eq(N\,{count - 1})\,round({duration:0.######}/TB)\,DURATION)");
    }

    public static string Filter(string file, int lastUs)
    {
        // 先转义滤镜参数，再转义整个 filtergraph。工作目录可能包含引号、空格、逗号和方括号。
        string path = file.Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'");
        var escaped = new StringBuilder(path.Length);
        foreach (char ch in path)
        {
            if (ch is '\\' or '\'' or '[' or ']' or ',' or ';') escaped.Append('\\');
            escaped.Append(ch);
        }
        return $"setpts=N,fsync=file={escaped},settb=AVTB,setpts=round(PTS/{lastUs.ToString(CultureInfo.InvariantCulture)})";
    }
}
