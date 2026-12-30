namespace AlhPro.Core;

/// <summary>单条视频的颜色转换。解码、JPG 中转、RGB 管道和编码标签共享同一组参数。</summary>
public sealed class VideoColorPlan
{
    public static VideoColorPlan Default { get; } = new(null, null, null, null);

    public string InputArgs { get; }
    public string? SdrFilter { get; }
    public string ColorArgs { get; }
    public string VuiCodes { get; }
    public string InputMatrix { get; }
    public string OutputMatrix { get; }
    public string OutputRange { get; }

    public VideoColorPlan(string? range, string? primaries, string? transfer, string? matrix, int width = 0, int height = 0)
    {
        string p = ColorTagPlan.Norm(primaries), t = ColorTagPlan.Norm(transfer), m = ColorTagPlan.Norm(matrix);
        bool hdr = t is "smpte2084" or "arib-std-b67";
        // SMPTE 170M 是标清 SDR 的 BT.601 矩阵，不能按名称前缀将它当成广色域。
        bool wide = p is "bt2020" or "smpte431" or "smpte432" or "film"
            || m is "bt2020nc" or "bt2020c" or "ycgco";
        // 显式矩阵优先。只有没有颜色依据时才按尺寸推断，横竖标清使用同一规则。
        bool sd = width > 0 && height > 0 && Math.Min(width, height) <= 576 && Math.Max(width, height) <= 1024;
        string inputMatrix = m.Length != 0 ? m : (p, t) switch
        {
            ("bt2020", _) or (_, "bt2020-10" or "bt2020-12") => "bt2020nc",
            ("bt709", _) => "bt709",
            ("smpte170m" or "bt470bg", _) => p,
            _ when hdr => "bt2020nc",
            (_, "smpte170m" or "bt470bg") => t,
            ("", "") when sd => Math.Min(width, height) > 480 ? "bt470bg" : "smpte170m",
            _ => "bt709"
        };
        string defaultPrimaries = inputMatrix switch
        {
            "bt2020nc" or "bt2020c" => "bt2020",
            "smpte170m" or "bt470bg" => inputMatrix,
            _ => hdr ? "bt2020" : "bt709"
        };
        InputArgs = (p.Length == 0 ? $" -color_primaries {defaultPrimaries}" : "")
                  + (t.Length == 0 ? " -color_trc bt709" : "")
                  + (m.Length == 0 ? $" -colorspace {inputMatrix}" : "");

        if (hdr || wide || inputMatrix is "bt2020nc" or "bt2020c")
        {
            // 解码器可能覆盖 -i 前的默认值。在进入 zscale 时也明确补齐缺失项。
            string hints = (p.Length == 0 ? $":color_primaries={defaultPrimaries}" : "")
                         + (t.Length == 0 ? ":color_trc=bt709" : "")
                         + (m.Length == 0 ? $":colorspace={inputMatrix}" : "");
            string prefix = hints.Length == 0 ? "" : $"setparams={hints[1..]},";
            const string to709 = "zscale=p=bt709:t=bt709:m=bt709:r=tv,format=yuv420p";
            SdrFilter = prefix + (hdr ? "zscale=t=linear:npl=100,tonemap=hable:desat=0," + to709 : to709);
        }

        InputMatrix = SdrFilter != null ? "bt709" : ScaleMatrix(inputMatrix);
        bool supportedSdr = m is "bt709" or "bt470bg" or "smpte170m" or "smpte240m" or "fcc";
        var tags = ColorTagPlan.Resolve(range, p, t, m, convertedToBt709: hdr || wide || !supportedSdr);
        ColorArgs = tags.args;
        VuiCodes = tags.vuiBsf;
        OutputMatrix = ScaleMatrix(tags.matrix);
        OutputRange = tags.range;
    }

    private static string ScaleMatrix(string matrix) => matrix switch
    {
        "smpte170m" or "bt470bg" => "bt601",
        "smpte240m" or "fcc" => matrix,
        "bt2020nc" or "bt2020c" => "bt2020",
        _ => "bt709"
    };

    // 色度重采样时保留小数精度，避免 709 ↔ 601 两次取整造成整体偏暗。
    private const string JpegFlags = "flags=accurate_rnd+full_chroma_int";

    /// <summary>SDR 复用链尾的偶数尺寸 scale。HDR 需要在色调映射完成后再转换。</summary>
    public string DecodeFilter(string scaleFilter, bool jpeg)
    {
        string filter = SdrFilter == null ? scaleFilter : $"{scaleFilter},{SdrFilter},scale=iw:ih";
        filter += $":in_color_matrix={InputMatrix}";
        // JPEG 解码器按全范围 BT.601 读回。仅设 yuvj420p 只会改变范围，矩阵仍可能是 709。
        return jpeg ? filter + $":{JpegFlags}:out_color_matrix=bt601:out_range=pc,format=yuvj420p" : filter + ",format=rgb24";
    }

    public string OutputScaleOptions => $"out_color_matrix={OutputMatrix}:out_range={OutputRange}";

    // 在后处理之前将 JPG 的全范围像素还原为编码器所需的矩阵和范围，软解和 NVDEC 共用。
    public string JpegToVideoFilter => $"scale=in_color_matrix=bt601:in_range=pc:{JpegFlags}:{OutputScaleOptions},format=yuv420p";
}
