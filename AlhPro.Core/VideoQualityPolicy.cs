namespace AlhPro.Core;

/// <summary>
/// 免费版导出画质/码率档位政策（2026-12-21 用户要求）。
/// <para>
/// 【存盘口径保持历史值不变】<c>VideoSettings.Quality</c> 仍沿用历史档位码：
/// 0=自动(已从界面彻底删除)、1=低、2=中、3=高、4=极高(仅限专业版)、5=自定义码率(仅限专业版)。
/// 界面下拉的新顺序是 0=低、1=中、2=高、3=极高(专业版占位)、4=自定义码率(专业版占位)，
/// 显示序号与存盘码**不是同一套值** ⇒ 必须经本类换算，禁止直接把下拉 SelectedIndex 写进设置。
/// </para>
/// <para>
/// 【旧配置兜底】自动档已删除，极高/自定义码率为专业版不可用；读到这些历史值一律回落到
/// 免费默认档「高」(存盘码 3)，不报错、不显示空项。自定义码率(Mbps)在免费版一律忽略。
/// </para>
/// </summary>
public static class VideoQualityPolicy
{
    /// <summary>历史存盘码：0=自动（已删除；旧配置读到时回落「高」）。</summary>
    public const int StoredAuto = 0;
    public const int StoredLow = 1;
    public const int StoredMedium = 2;
    public const int StoredHigh = 3;
    /// <summary>历史存盘码：4=极高（仅限专业版，免费版回落「高」）。</summary>
    public const int StoredExtreme = 4;
    /// <summary>历史存盘码：5=自定义码率（仅限专业版，免费版回落「高」）。</summary>
    public const int StoredCustom = 5;

    /// <summary>免费默认档 = 高（存盘码 3）。原默认「自动」删除后由「高」接替。</summary>
    public const int DefaultStored = StoredHigh;
    /// <summary>免费默认档在界面下拉中的序号（新顺序：0=低 1=中 2=高）。</summary>
    public const int DefaultUiIndex = 2;

    /// <summary>该存盘码是否是仅限专业版的导出档位（极高 / 自定义码率）。</summary>
    public static bool IsProStored(int stored) => stored is StoredExtreme or StoredCustom;

    /// <summary>该界面下拉序号是否是仅限专业版的占位项（3=极高 4=自定义码率）。</summary>
    public static bool IsProUiIndex(int uiIndex) => uiIndex is 3 or 4;

    /// <summary>把任意存盘/历史值归一化为免费版合法存盘码（低/中/高）。
    /// 自动(0)、极高(4)、自定义(5)、越界值一律回落「高」(3)。</summary>
    public static int NormalizeStored(int stored) => stored is StoredLow or StoredMedium or StoredHigh
        ? stored
        : DefaultStored;

    /// <summary>界面下拉序号 → 存盘码。越界回落默认「高」。</summary>
    public static int UiIndexToStored(int uiIndex) => uiIndex switch
    {
        0 => StoredLow,
        1 => StoredMedium,
        2 => StoredHigh,
        3 => StoredExtreme,
        4 => StoredCustom,
        _ => DefaultStored,
    };

    /// <summary>存盘码（含旧值）→ 界面下拉序号（自动/极高/自定义都落到「高」=2）。</summary>
    public static int StoredToUiIndex(int stored) => NormalizeStored(stored) switch
    {
        StoredLow => 0,
        StoredMedium => 1,
        _ => DefaultUiIndex,
    };

    /// <summary>存盘码 → 界面显示名（用于日志/预设摘要；调用方通常先 NormalizeStored 得到实际生效档）。</summary>
    public static string LabelStored(int stored) => NormalizeStored(stored) switch
    {
        StoredLow => "低 (文件小)",
        StoredMedium => "中",
        _ => "高",
    };

    /// <summary>存盘码 → 预设摘要短名（实际生效档，自动/极高/自定义都显示回落后的「高」）。</summary>
    public static string ShortLabelStored(int stored) => NormalizeStored(stored) switch
    {
        StoredLow => "低",
        StoredMedium => "中",
        _ => "高",
    };

    /// <summary>成片体积粗估倍率（原实现：低 0.7 / 中 1.0 / 高 1.4）。</summary>
    public static double EstimateFactorStored(int stored) => NormalizeStored(stored) switch
    {
        StoredLow => 0.7,
        StoredMedium => 1.0,
        _ => 1.4,
    };

    /// <summary>存盘码 → 编码 CRF（数值越小画质越高；低=26 / 中=24 / 高=20）。</summary>
    public static int CrfForStored(int stored) => NormalizeStored(stored) switch
    {
        StoredLow => 26,
        StoredMedium => 24,
        _ => 20,
    };
}
