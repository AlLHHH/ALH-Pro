namespace AlhPro.Core;

/// <summary>每个成功提交的成片只上报一次。流式处理与编码重叠，文件流程单独计编码。</summary>
public readonly record struct VideoRenderTiming(bool Streaming, double Seconds, int SourceFrames, int Width, int Height);

/// <summary>按批次汇总实际经过时间。只把同一流程、全部成功的样本写入对应 ETA 历史。</summary>
public sealed class VideoBatchTiming
{
    public int StreamCount { get; private set; }
    public int FileCount { get; private set; }
    public double StreamSeconds { get; private set; }
    public double FileEncoderSeconds { get; private set; }
    public long SourceFrames { get; private set; }
    private double _weightedFrames;
    public double AverageArea => SourceFrames == 0 ? 1 : _weightedFrames / SourceFrames;

    public static double FrameArea(int width, int height) => Math.Max(0.25, (double)width * height / 2_073_600);

    // 批次按顺序处理，每次 await 完成后才会开始下一项。
    public void Add(VideoRenderTiming value)
    {
        if (!double.IsFinite(value.Seconds) || value.Seconds < 0 || value.SourceFrames < 1
            || value.Width < 1 || value.Height < 1) return;
        SourceFrames += value.SourceFrames;
        _weightedFrames += value.SourceFrames * FrameArea(value.Width, value.Height);
        if (value.Streaming)
        {
            StreamCount++;
            StreamSeconds += value.Seconds;
        }
        else
        {
            FileCount++;
            FileEncoderSeconds += value.Seconds;
        }
    }

    public static string HistoryKey(string fingerprint, bool streaming)
        => streaming ? "stream|" + fingerprint : fingerprint;

    public bool CanRecord(int expected)
        => expected > 0 && SourceFrames is > 0 and <= int.MaxValue && StreamCount + FileCount == expected && (FileCount == 0 || StreamCount == 0);

    public string Describe(double total, double calibration)
    {
        var parts = new List<string>();
        if (StreamCount > 0) parts.Add($"内存流式处理（含并行编码）{StreamSeconds:0.###} 秒");
        if (FileCount > 0) parts.Add($"文件流程编码及封装校验 {FileEncoderSeconds:0.###} 秒");
        if (calibration > 0) parts.Add($"超分标定 {calibration:0.###} 秒");
        double other = Math.Max(0, total - StreamSeconds - FileEncoderSeconds - calibration);
        parts.Add($"其余处理及等待 {other:0.###} 秒");
        return $"阶段耗时拆分 · {string.Join(" + ", parts)}，总计 {total:0.###} 秒";
    }
}
