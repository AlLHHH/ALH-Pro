namespace AlhPro.Core;

/// <summary>决定成片颜色标记。FFmpeg 输出参数与 H.264 / H.265 VUI 数值必须相符，
/// 同时将实际矩阵和范围提供给 <see cref="VideoColorPlan"/> 做像素转换。</summary>
public static class ColorTagPlan
{
    /// <summary>今天的口径,也是所有"说不清"情况的兜底:BT.709 / tv(与改动前逐字一致)。</summary>
    public const string Bt709Args = " -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709";

    /// <summary>BT.709 的 VUI 码(bits 过滤器参数片段,不含 `-bsf:v xxx_metadata=` 前缀)。</summary>
    public const string Bt709VuiBsf = "colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1";

    /// <summary>色彩原色(primaries)名字 → H.273 码。**认不出一律给 1(bt709)**,与今天的输出一致。</summary>
    public static int PrimariesCode(string? name) => Norm(name) switch
    {
        "bt709" => 1,
        "bt470m" => 4,
        "bt470bg" => 5,
        "smpte170m" => 6,
        "smpte240m" => 7,
        "film" => 8,
        "bt2020" => 9,
        _ => 1,
    };

    /// <summary>传递特性(transfer)名字 → H.273 码。认不出一律 1(bt709)。</summary>
    public static int TransferCode(string? name) => Norm(name) switch
    {
        "bt709" => 1,
        "bt470m" => 4,
        "bt470bg" => 5,
        "smpte170m" => 6,
        "smpte240m" => 7,
        "linear" => 8,
        "log100" => 9,
        "log316" => 10,
        "iec61966-2-4" => 11,
        "bt2020-10" => 14,
        "bt2020-12" => 15,
        "smpte2084" => 16,
        "smpte428" => 17,
        "arib-std-b67" => 18,
        _ => 1,
    };

    /// <summary>矩阵系数(color_space / matrix)名字 → H.273 码。认不出一律 1(bt709)。</summary>
    public static int MatrixCode(string? name) => Norm(name) switch
    {
        "bt709" => 1,
        "fcc" => 4,
        "bt470bg" => 5,
        "smpte170m" => 6,
        "smpte240m" => 7,
        "ycgco" => 8,
        "bt2020nc" => 9,
        "bt2020c" => 10,
        _ => 1,
    };

    /// <summary>保留既有的三元组接口。完整 SDR 标签跟随源，其他情况使用 BT.709 有限范围。</summary>
    public static (string args, string vuiBsf, string describe) ForSource(
        string? range, string? primaries, string? transfer, string? matrix, bool convertedToBt709)
    {
        var result = Resolve(range, primaries, transfer, matrix, convertedToBt709);
        return (result.args, result.vuiBsf, result.describe);
    }

    internal static (string args, string vuiBsf, string describe, string matrix, string range) Resolve(
        string? range, string? primaries, string? transfer, string? matrix, bool convertedToBt709)
    {
        string p = Norm(primaries), t = Norm(transfer), m = Norm(matrix);
        if (convertedToBt709 || (p == "bt709" && t == "bt709" && m == "bt709"))
            return (Bt709Args, Bt709VuiBsf, "输出 BT.709", "bt709", "tv");
        if (p.Length == 0 || t.Length == 0 || m.Length == 0)
            return (Bt709Args, Bt709VuiBsf, "源色彩标记不完整，输出 BT.709", "bt709", "tv");

        string rng = Norm(range) == "pc" ? "pc" : "tv";
        string args = $" -color_range {rng} -colorspace {m} -color_primaries {p} -color_trc {t}";
        string bsf = $"colour_primaries={PrimariesCode(p)}:transfer_characteristics={TransferCode(t)}"
                   + $":matrix_coefficients={MatrixCode(m)}";
        return (args, bsf, $"输出跟随源 {p}/{t}/{m} · range={rng}", m, rng);
    }

    internal static string Norm(string? tag) => tag?.Trim().ToLowerInvariant() switch
    {
        null or "unknown" or "unspecified" or "reserved" or "none" or "na" => "",
        var value => value
    };
}
