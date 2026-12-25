using System;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>【2026-12-15 · Item 15】无硬件编码器的老卡电脑(如 GeForce GT 710 / GT 1030)可通过设置里
/// 默认关闭的显式开关「无硬件编码器时允许 CPU 软编导出（较慢）」继续导出视频。</summary>
[Collection("CpuFallbackPolicy")]
public class CpuFallbackOptInTests
{
    [Fact]
    public void Default_is_off_and_only_explicit_opt_in_turns_cpu_fallback_on()
    {
        try
        {
            CpuFallbackPolicy.SetCpuFallbackAllowed(false);
            Assert.False(CpuFallbackPolicy.AllowsCpuFallback());
            Assert.False(CpuFallbackPolicy.CpuFallbackEnabled);
            Assert.False(CpuFallbackPolicy.AllowsCpuFallback(false));

            Assert.True(CpuFallbackPolicy.AllowsCpuFallback(true));
            CpuFallbackPolicy.SetCpuFallbackAllowed(true);
            Assert.True(CpuFallbackPolicy.AllowsCpuFallback());
            Assert.True(CpuFallbackPolicy.CpuFallbackEnabled);
        }
        finally
        {
            CpuFallbackPolicy.SetCpuFallbackAllowed(false);
        }
        Assert.False(CpuFallbackPolicy.AllowsCpuFallback());
    }

    [Fact]
    public void Cpu_encoder_selection_maps_h264_hevc_and_unknown_safely()
    {
        Assert.Equal("libx264", CpuFallbackPolicy.SelectCpuEncoder("h264_nvenc", 0));
        Assert.Equal("libx264", CpuFallbackPolicy.SelectCpuEncoder("h264_amf", 1));
        Assert.Equal("libx264", CpuFallbackPolicy.SelectCpuEncoder("h264_qsv", 0));
        Assert.Equal("libx265", CpuFallbackPolicy.SelectCpuEncoder("hevc_nvenc", 0));
        Assert.Equal("libx265", CpuFallbackPolicy.SelectCpuEncoder("hevc_qsv", 0));
        Assert.Equal("libx265", CpuFallbackPolicy.SelectCpuEncoder("h264_nvenc", 2));
        // 认不出的编码器安全回退到 libx264
        Assert.Equal("libx264", CpuFallbackPolicy.SelectCpuEncoder("av1_nvenc", 0));
        // 超过 H.264 尺寸上限(4096)时只能选 libx265
        Assert.Equal("libx265", CpuFallbackPolicy.SelectCpuEncoder("h264_nvenc", 0, 5000, 3000));
        Assert.True(CpuFallbackPolicy.IsCpuEncoder("libx264"));
        Assert.True(CpuFallbackPolicy.IsCpuEncoder("libx265"));
        Assert.False(CpuFallbackPolicy.IsCpuEncoder("h264_nvenc"));
    }

    [Fact]
    public void Cpu_encode_args_keep_real_cpu_options_and_never_include_hardware_only_options()
    {
        string[] forbidden = { "-rc ", "-cq ", "-gpu ", "-spatial_aq", "-quality ", "-qp_i ", "-global_quality " };
        foreach (var enc in new[] { "libx264", "libx265" })
        {
            string crfArgs = CpuFallbackPolicy.BuildCpuEncoderCoreArgs(enc, 22, 0, 4);
            Assert.Contains($"-c:v {enc}", crfArgs);
            Assert.Contains("-preset veryfast", crfArgs);
            Assert.Contains("-crf 22", crfArgs);
            Assert.Contains("-pix_fmt yuv420p", crfArgs);
            if (enc == "libx265") Assert.Contains("-x265-params pools=4", crfArgs);
            foreach (var bad in forbidden)
                Assert.DoesNotContain(bad, crfArgs, StringComparison.OrdinalIgnoreCase);

            string bitrateArgs = CpuFallbackPolicy.BuildCpuEncoderCoreArgs(enc, 22, 2500, 4);
            Assert.Contains($"-c:v {enc}", bitrateArgs);
            Assert.Contains("-preset veryfast", bitrateArgs);
            Assert.Contains("-b:v 2500K", bitrateArgs);
            Assert.Contains("-maxrate 2500K", bitrateArgs);
            Assert.Contains("-bufsize 5000K", bitrateArgs);
            Assert.Contains("-pix_fmt yuv420p", bitrateArgs);
            foreach (var bad in forbidden)
                Assert.DoesNotContain(bad, bitrateArgs, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void No_hw_encoder_message_explains_old_cards_and_points_to_the_setting()
    {
        string msg = CpuFallbackPolicy.DescribeNoHwEncoder();
        Assert.Contains("GT 710", msg);
        Assert.Contains("GT 1030", msg);
        Assert.Contains("入门/老款显卡", msg);
        Assert.Contains("本身不含硬件编码器", msg);
        Assert.Contains("驱动版本过旧/核显未启用", msg);
        Assert.Contains("【设置】", msg);
        Assert.Contains("无硬件编码器时允许 CPU 软编导出（较慢）", msg);
        Assert.Contains("如需继续导出，可在【设置】中开启『无硬件编码器时允许 CPU 软编导出（较慢）』后重试", msg);
        Assert.Contains("图片放大", msg);
        Assert.Contains("抠图", msg);
        Assert.Contains("音频处理", msg);
        Assert.Contains("不受影响", msg);
        // 旧红线仍保持:不许指向不存在的「CPU 计算」设置项
        Assert.DoesNotContain("CPU 计算", msg);
        Assert.Contains("不提供", msg);
    }

    /// <summary>【2026-12-18 · Item 31 P2-5】开启 CPU 软编后预检/编码失败文案绝不能再自相矛盾地声称
    /// “不提供 CPU 软编”或“不会退回 CPU 软编”；关闭时仍保留原有默认不落 CPU 的提示关键词。</summary>
    [Fact]
    public void Cpu_fallback_enabled_failure_messages_never_contradict_the_setting_and_disabled_keeps_old_wording()
    {
        string preflightOn = VideoEncodeGuard.DescribePreflightFailure(
            "h264_nvenc", 1920, 1080, 60, "exit -40", "h264_nvenc", cpuFallbackEnabled: true);
        string retryOn = CpuFallbackPolicy.DescribeHwEncodeFailure(
            "h264_nvenc", 3, "exit -40", false, cpuFallbackEnabled: true);
        string initOn = CpuFallbackPolicy.DescribeHwEncodeInitFailure(
            "h264_nvenc", "h264_nvenc", "exit -40", cpuFallbackEnabled: true);

        foreach (var msg in new[] { preflightOn, retryOn, initOn })
        {
            Assert.Contains("已开启", msg);
            Assert.Contains("CPU 软编", msg);
            Assert.DoesNotContain("不提供", msg);
            Assert.DoesNotContain("不会退回 CPU 软编", msg);
            Assert.DoesNotContain("不退回 CPU 软编", msg);
            Assert.DoesNotContain("CPU 计算", msg);
        }
        Assert.Contains("h264_nvenc", retryOn);
        Assert.Contains("exit -40", retryOn);
        Assert.Contains("h264_nvenc", initOn);
        Assert.Contains("exit -40", preflightOn);

        string preflightOff = VideoEncodeGuard.DescribePreflightFailure(
            "h264_nvenc", 1920, 1080, 60, "exit -40", "h264_nvenc", cpuFallbackEnabled: false);
        string retryOff = CpuFallbackPolicy.DescribeHwEncodeFailure(
            "h264_nvenc", 3, "exit -40", false, cpuFallbackEnabled: false);
        string initOff = CpuFallbackPolicy.DescribeHwEncodeInitFailure(
            "h264_nvenc", "h264_nvenc", "exit -40", cpuFallbackEnabled: false);

        Assert.Contains("不提供", preflightOff);
        Assert.Contains("不会退回 CPU 软编", retryOff);
        Assert.Contains("不退回 CPU 软编", initOff);
        Assert.Contains("【设置】", retryOff);
        Assert.Contains("【设置】", initOff);
    }

    [Fact]
    public void Preflight_call_passes_cpu_fallback_enabled_explicitly()
    {
        string en = ReadRepoFile("ImgUpscalerUI", "VideoService.Encode.cs");
        int at = en.IndexOf("DescribePreflightFailure(", StringComparison.Ordinal);
        Assert.True(at > 0, "找不到 DescribePreflightFailure 调用");
        int end = en.IndexOf("));", at, StringComparison.Ordinal);
        Assert.True(end > at, "DescribePreflightFailure 调用未闭合");
        string call = en.Substring(at, end - at);
        Assert.Contains("cpuFallbackEnabled:", call);
        Assert.Contains("AllowsCpuFallback()", call);
        Assert.Contains("IsCpuEncoder(finalEncoder)", call);
    }

    [Fact]
    public void Settings_and_ui_wire_the_default_off_switch_and_cpu_fallback_wiring_exists()
    {
        string settings = ReadRepoFile("ImgUpscalerUI", "AppSettings.cs");
        Assert.Contains("public static bool AllowCpuVideoEncode { get; set; }", settings);
        Assert.Contains("AllowCpuVideoEncode = d.AllowCpuVideoEncode;", settings);
        Assert.Contains("AllowCpuVideoEncode = AllowCpuVideoEncode,", settings);
        Assert.Contains("public bool AllowCpuVideoEncode { get; set; }", settings);
        Assert.Contains("CpuFallbackPolicy.SetCpuFallbackAllowed(AllowCpuVideoEncode)", settings);

        string ui = ReadRepoFile("ImgUpscalerUI", "Views", "SettingsView.xaml")
            + ReadRepoFile("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        Assert.Contains("无硬件编码器时允许 CPU 软编导出（较慢）", ui);
        Assert.Contains("默认关闭防误变慢", ui);
        Assert.Contains("AppSettings.AllowCpuVideoEncode", ui);
        Assert.Contains("CpuFallbackPolicy.SetCpuFallbackAllowed(on)", ui);

        // 接线:无硬编闸门/硬编预检全败/编码阶段失败都只在显式开启时回退 CPU
        string vs = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains("CpuFallbackPolicy.AllowsCpuFallback()", vs);
        Assert.Contains("CpuFallbackPolicy.SelectCpuEncoder(", vs);
        Assert.Contains("CpuFallbackPolicy.BuildCpuEncoderCoreArgs", vs);
        Assert.Contains("用户已开启「允许 CPU 软编」", vs);
        Assert.Contains("CpuFallbackPolicy.DescribeNoHwEncoder()", vs);

        string en = ReadRepoFile("ImgUpscalerUI", "VideoService.Encode.cs");
        Assert.Contains("GpuName.IsNvidia(name)", en);
        Assert.DoesNotContain("name.Contains(\"NVIDIA\"", en, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CpuFallbackPolicy.SelectCpuEncoder", en);
        Assert.Contains("用户已开启「允许 CPU 软编」", en);
        Assert.Contains("CpuFallbackPolicy.AllowsCpuFallback()", en);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }
}
