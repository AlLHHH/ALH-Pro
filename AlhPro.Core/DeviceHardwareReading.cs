namespace AlhPro.Core;

/// <summary>显存总量的一轮读数：TotalGb 可供内部策略使用（未实测时保留 4GB 保守兜底），
/// MeasuredGb 只记录真正实测到的值（未知为 0）。两者必须分开记录，不能凭“值等于 4GB”猜是不是兜底。</summary>
public sealed record VramTotalReading(double TotalGb, double MeasuredGb)
{
    public bool IsMeasured => MeasuredGb > 0;
}

/// <summary>设备硬件读取与展示判据的纯逻辑（不探测硬件、不读设置；本机探测接线在 SafeRender）。</summary>
public static class DeviceHardwareReading
{
    /// <summary>所有显存探测都失败时，内部策略仍使用的保守显存值（GB）。</summary>
    public const double FallbackVramGb = 4.0;

    /// <summary>把一次实测结果归一成“内部兜底值 + 实测值”：真实 4GB 必须保留 MeasuredGb=4，
    /// 只有完全没测到时才给 TotalGb=4、MeasuredGb=0。</summary>
    public static VramTotalReading ResolveTotalVram(double? measuredVramGb)
    {
        if (measuredVramGb is > 0 && double.IsFinite(measuredVramGb.Value))
            return new VramTotalReading(measuredVramGb.Value, measuredVramGb.Value);
        return new VramTotalReading(FallbackVramGb, 0);
    }

    /// <summary>展示口径的弱设备判据：显存未实测时不让兜底 4GB 制造“小显存”假警报；
    /// 但显存之外已有的可靠低配证据（没有 GPU、仅核显、内存小、核数少）以及真实实测到的小显存仍照常判弱。
    /// 无效/未知的内存与核数读数不当作低配证据。</summary>
    public static bool IsWeakDeviceForDisplay(GpuPresence presence, double measuredVramGb, double ramGb, int cores,
        bool onlyIntegratedGpu)
    {
        double reliableVramGb = double.IsFinite(measuredVramGb) && measuredVramGb > 0
            ? measuredVramGb
            : WeakDeviceRules.MinVramGb;
        double reliableRamGb = double.IsFinite(ramGb) && ramGb > 0
            ? ramGb
            : WeakDeviceRules.MinNominalRamGb;
        int reliableCores = cores > 0 ? cores : int.MaxValue;
        return WeakDeviceRules.IsWeak(presence, reliableVramGb, reliableRamGb, reliableCores, onlyIntegratedGpu);
    }
}
