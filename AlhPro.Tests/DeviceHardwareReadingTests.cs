using AlhPro.Core;
using System;
using System.IO;
using Xunit;

namespace AlhPro.Tests;

/// <summary>未知显存与展示口径弱设备判断的回归测试。
/// 钉住的边界：内部 4GB 保守兜底与真实 4GB 显存必须分开；未实测时展示摘要不能把它当低配或正常。</summary>
public class DeviceHardwareReadingTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Failed_or_invalid_vram_probe_uses_4gb_internally_but_reports_unmeasured(double? measured)
    {
        VramTotalReading reading = DeviceHardwareReading.ResolveTotalVram(measured);

        Assert.Equal(4.0, reading.TotalGb);
        Assert.Equal(0.0, reading.MeasuredGb);
        Assert.False(reading.IsMeasured);
        Assert.Equal(DeviceHardwareReading.FallbackVramGb, reading.TotalGb);
    }

    [Fact]
    public void Real_4gb_vram_is_preserved_as_measured_not_mistaken_for_fallback()
    {
        VramTotalReading reading = DeviceHardwareReading.ResolveTotalVram(4.0);

        Assert.Equal(4.0, reading.TotalGb);
        Assert.Equal(4.0, reading.MeasuredGb);
        Assert.True(reading.IsMeasured);
        Assert.NotEqual(0.0, reading.MeasuredGb);
    }

    [Fact]
    public void Unknown_vram_does_not_create_a_false_weak_device_verdict()
    {
        // 与内部 TotalVramGB 兜底同为 4GB 的未实测机器：好内存/够用核数/可用独显 → 不算弱。
        Assert.False(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 0, ramGb: 16, cores: 8, onlyIntegratedGpu: false));
        Assert.False(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Unknown, measuredVramGb: 0, ramGb: 31.8, cores: 10, onlyIntegratedGpu: false));
        // 无效/未知的读数本身也不算低配证据。
        Assert.False(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 0, ramGb: 0, cores: 8, onlyIntegratedGpu: false));
        Assert.False(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: double.NaN, ramGb: double.NaN, cores: 0, onlyIntegratedGpu: false));
    }

    [Fact]
    public void Real_measured_low_vram_still_marks_a_weak_device()
    {
        Assert.True(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 4.0, ramGb: 16, cores: 8, onlyIntegratedGpu: false));
        Assert.True(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 5.9, ramGb: 16, cores: 8, onlyIntegratedGpu: false));
        Assert.False(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 6.0, ramGb: 16, cores: 8, onlyIntegratedGpu: false));
    }

    [Fact]
    public void Unknown_vram_keeps_all_existing_reliable_weak_evidence()
    {
        // 内存小（标称 < 8GB）
        Assert.True(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 0, ramGb: 4, cores: 8, onlyIntegratedGpu: false));
        // 核数少（<= 4）
        Assert.True(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 0, ramGb: 16, cores: 4, onlyIntegratedGpu: false));
        // 只有核显
        Assert.True(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, measuredVramGb: 0, ramGb: 16, cores: 8, onlyIntegratedGpu: true));
        // 自检有结论：没有可用 GPU
        Assert.True(DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Absent, measuredVramGb: 0, ramGb: 16, cores: 8, onlyIntegratedGpu: false));
    }

    [Fact]
    public void Summary_distinguishes_normal_unknown_and_true_low_spec_from_measured_reading()
    {
        var normalReading = DeviceHardwareReading.ResolveTotalVram(8.0);
        bool normalWeak = DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, normalReading.MeasuredGb, ramGb: 32, cores: 10, onlyIntegratedGpu: false);
        DeviceCheckLine normal = SystemLine(ramGb: 32, vramGb: normalReading.MeasuredGb, cores: 10, normalWeak);
        Assert.Equal(DeviceCheckTone.Good, normal.Tone);
        Assert.Contains("配置正常", normal.Text);
        Assert.Contains("8 GB 显存", normal.Text);

        // 兜底值只进内部 TotalGb=4；展示拿 MeasuredGb=0（未实测）→ 中性“暂未识别”，不能冒充正常，也不能谎报低配。
        var unknownReading = DeviceHardwareReading.ResolveTotalVram(null);
        Assert.Equal(4.0, unknownReading.TotalGb);
        bool unknownWeak = DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, unknownReading.MeasuredGb, ramGb: 32, cores: 10, onlyIntegratedGpu: false);
        DeviceCheckLine unknown = SystemLine(ramGb: 32, vramGb: unknownReading.MeasuredGb, cores: 10, unknownWeak);
        Assert.Equal(DeviceCheckTone.Neutral, unknown.Tone);
        Assert.Contains("显存暂未识别", unknown.Text);
        Assert.DoesNotContain("配置正常", unknown.Text);
        Assert.DoesNotContain("配置偏弱", unknown.Text);
        Assert.DoesNotContain("0 GB", unknown.Text);

        // 真实 4GB 实测值：展示与判弱都按真正低配走。
        var real4Reading = DeviceHardwareReading.ResolveTotalVram(4.0);
        bool real4Weak = DeviceHardwareReading.IsWeakDeviceForDisplay(
            GpuPresence.Usable, real4Reading.MeasuredGb, ramGb: 16, cores: 8, onlyIntegratedGpu: false);
        DeviceCheckLine real4 = SystemLine(ramGb: 16, vramGb: real4Reading.MeasuredGb, cores: 8, real4Weak);
        Assert.Equal(DeviceCheckTone.Warning, real4.Tone);
        Assert.Contains("配置偏弱", real4.Text);
        Assert.Contains("4 GB 显存", real4.Text);
        Assert.DoesNotContain("显存暂未识别", real4.Text);
        Assert.DoesNotContain("配置正常", real4.Text);

        // 显存未知但已有可靠低配证据（这里传 IsWeakDeviceForDisplay=true）→ 仍提示偏弱，且不伪造 0GB。
        DeviceCheckLine weakWithUnknownVram = SystemLine(ramGb: 32, vramGb: 0, cores: 10, weakDevice: true);
        Assert.Equal(DeviceCheckTone.Warning, weakWithUnknownVram.Tone);
        Assert.Contains("配置偏弱", weakWithUnknownVram.Text);
        Assert.Contains("显存暂未识别", weakWithUnknownVram.Text);
        Assert.DoesNotContain("0 GB", weakWithUnknownVram.Text);
        Assert.DoesNotContain("配置正常", weakWithUnknownVram.Text);
    }

    [Fact]
    public void SafeRender_exposes_measured_vram_and_display_weakness_without_guessing_by_value()
    {
        string src = ReadSafeRender();
        Assert.Contains("internal static double MeasuredVramGB", src);
        Assert.Contains("internal static bool IsWeakDeviceForDisplay", src);
        Assert.Contains("public static double TotalVramGB", src);
        Assert.Contains("public static double TotalVramGB => EnsureTotalVramProbed().TotalGb;", src);
        Assert.Contains("internal static double MeasuredVramGB => EnsureTotalVramProbed().MeasuredGb;", src);

        string ensure = Slice(src,
            "private static AlhPro.Core.VramTotalReading EnsureTotalVramProbed()",
            "/// <summary>当前空闲显存(GB)");
        Assert.Contains("ProbeTotalVramGb(out bool measured)", ensure);
        Assert.Contains("AlhPro.Core.DeviceHardwareReading.ResolveTotalVram(measured ? total : (double?)null)", ensure);
        Assert.Contains("Interlocked.CompareExchange(ref _vramTotalReading, reading, null)", ensure);
        Assert.Contains("return published ?? reading;", ensure);
        Assert.DoesNotContain("TotalVramGB == 4", ensure);
        Assert.DoesNotContain("== 4.0", ensure);

        string probe = Slice(src,
            "private static double ProbeTotalVramGb(out bool measured)",
            "// ---------- 生效中的\"墙\"");
        Assert.Contains("measured = false;", probe);
        Assert.Contains("measured = true; return smi.Value;", probe);
        Assert.Contains("return 4.0;", probe);

        string displayWeak = Slice(src,
            "internal static bool IsWeakDeviceForDisplay",
            "private static bool ComputeWeakDevice()");
        Assert.Contains("AlhPro.Core.DeviceHardwareReading.IsWeakDeviceForDisplay(", displayWeak);
        Assert.Contains("CurrentGpuPresence(), MeasuredVramGB, TotalRamGB, CpuCoreCount, OnlyIntegratedGpu());", displayWeak);
        Assert.DoesNotContain("TotalVramGB", displayWeak);
    }

    private static DeviceCheckLine SystemLine(double ramGb, double vramGb, int cores, bool weakDevice)
    {
        var lines = DeviceCheckPlainSummary.Build(
            DeviceGpuState.Unknown, null, DeviceEncoderState.Unknown, allowCpuEncode: false,
            unavailableFeatures: null, ramGB: ramGb, vramGB: vramGb, cpuCores: cores, weakDevice: weakDevice);
        return lines[3];
    }

    private static string ReadSafeRender()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string cand = Path.Combine(dir.FullName, "ImgUpscalerUI", "SafeRender.cs");
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到 ImgUpscalerUI/SafeRender.cs");
    }

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到起始标记 {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"找不到结束标记 {endMarker}");
        return source.Substring(start, end - start);
    }
}
