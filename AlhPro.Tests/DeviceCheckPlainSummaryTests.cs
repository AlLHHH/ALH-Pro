using AlhPro.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

public class DeviceCheckPlainSummaryTests
{
    private static readonly string[] ExpectedTitles =
    {
        "显卡加速",
        "视频导出加速",
        "模型与组件",
        "系统与内存",
    };

    private static IReadOnlyList<DeviceCheckLine> Make(
        DeviceGpuState gpu = DeviceGpuState.Unknown,
        string? gpuName = null,
        DeviceEncoderState encoder = DeviceEncoderState.Unknown,
        bool allowCpuEncode = false,
        IReadOnlyList<string>? unavailableFeatures = null,
        double ramGB = 0,
        double vramGB = 0,
        int cpuCores = 0,
        bool weakDevice = false)
        => DeviceCheckPlainSummary.Build(
            gpu, gpuName, encoder, allowCpuEncode, unavailableFeatures, ramGB, vramGB, cpuCores, weakDevice);

    private static DeviceCheckLine Line(IReadOnlyList<DeviceCheckLine> lines, string title)
        => lines.Single(l => l.Title == title);

    [Fact]
    public void Build_returns_four_lines_in_fixed_order_for_a_normal_machine()
    {
        var lines = Make(
            DeviceGpuState.Available,
            "NVIDIA GeForce RTX 4060 Laptop",
            DeviceEncoderState.Available,
            allowCpuEncode: true,
            unavailableFeatures: Array.Empty<string>(),
            ramGB: 32,
            vramGB: 8,
            cpuCores: 10,
            weakDevice: false);

        Assert.Equal(4, lines.Count);
        Assert.Equal(ExpectedTitles, lines.Select(l => l.Title).ToArray());
        Assert.All(lines, l => Assert.Equal(DeviceCheckTone.Good, l.Tone));

        Assert.Equal("可用，当前使用 NVIDIA GeForce RTX 4060 Laptop", lines[0].Text);
        Assert.Equal("可用", lines[1].Text);
        Assert.DoesNotContain("CPU", lines[1].Text);
        Assert.Equal("必要组件齐全，未逐项实测", lines[2].Text);
        Assert.Equal("配置正常：32 GB 内存 / 8 GB 显存 / 10 核", lines[3].Text);
    }

    [Theory]
    [InlineData(DeviceGpuState.Unknown, DeviceCheckTone.Neutral, "尚未检测")]
    [InlineData(DeviceGpuState.Checking, DeviceCheckTone.Neutral, "检测中")]
    [InlineData(DeviceGpuState.Available, DeviceCheckTone.Good, "可用")]
    [InlineData(DeviceGpuState.Backup, DeviceCheckTone.Warning, "备用加速")]
    [InlineData(DeviceGpuState.CpuOnly, DeviceCheckTone.Error, "仅用 CPU")]
    [InlineData(DeviceGpuState.Failed, DeviceCheckTone.Error, "检测失败")]
    public void Gpu_states_use_expected_tone_and_plain_wording(
        DeviceGpuState state, DeviceCheckTone tone, string expectedSubstring)
    {
        var line = Line(Make(gpu: state), "显卡加速");

        Assert.Equal(tone, line.Tone);
        Assert.Contains(expectedSubstring, line.Text);
        Assert.DoesNotContain("坏了", line.Text);

        if (state is DeviceGpuState.Unknown or DeviceGpuState.Checking)
        {
            Assert.DoesNotContain("仅用 CPU", line.Text);
            Assert.DoesNotContain("失败", line.Text);
        }
        if (state is DeviceGpuState.Checking)
            Assert.Equal("检测中", line.Text);
        if (state == DeviceGpuState.Backup)
            Assert.DoesNotContain("仅用 CPU", line.Text);
        if (state == DeviceGpuState.Failed)
            Assert.DoesNotContain("仅用 CPU", line.Text);
    }

    [Fact]
    public void Unknown_and_unrecognized_gpu_state_never_report_red()
    {
        var unknown = Line(Make(gpu: DeviceGpuState.Unknown), "显卡加速");
        var bogus = Line(Make(gpu: (DeviceGpuState)999), "显卡加速");

        Assert.Equal(DeviceCheckTone.Neutral, unknown.Tone);
        Assert.NotEqual(DeviceCheckTone.Error, unknown.Tone);
        Assert.Contains("尚未检测", unknown.Text);
        Assert.Contains("重新检测", unknown.Text);

        Assert.Equal(DeviceCheckTone.Neutral, bogus.Tone);
        Assert.Contains("尚未检测", bogus.Text);
    }

    [Fact]
    public void Available_gpu_without_a_name_does_not_leave_a_dangling_name()
    {
        var line = Line(Make(gpu: DeviceGpuState.Available, gpuName: "   "), "显卡加速");

        Assert.Equal(DeviceCheckTone.Good, line.Tone);
        Assert.Equal("可用", line.Text);
    }

    [Fact]
    public void Gpu_name_is_trimmed_and_kept_on_one_line()
    {
        var line = Line(
            Make(gpu: DeviceGpuState.Available, gpuName: "  NVIDIA\n GeForce  RTX  "),
            "显卡加速");

        Assert.Contains("NVIDIA GeForce RTX", line.Text);
        Assert.DoesNotContain("\n", line.Text);
    }

    [Fact]
    public void Gpu_name_is_never_truncated()
    {
        const string longName = "NVIDIA GeForce RTX 5090 Ti Super Founders Edition Laptop GPU 超长硬件名称完整保留测试";
        var line = Line(
            Make(gpu: DeviceGpuState.Available, gpuName: longName),
            "显卡加速");

        Assert.Equal(DeviceCheckTone.Good, line.Tone);
        Assert.Equal("可用，当前使用 " + longName, line.Text);
        Assert.DoesNotContain("…", line.Text);
    }

    [Theory]
    [InlineData(DeviceEncoderState.Unknown, DeviceCheckTone.Neutral, "尚未检测（首次导出视频时自动检测）")]
    [InlineData(DeviceEncoderState.Checking, DeviceCheckTone.Neutral, "检测中")]
    [InlineData(DeviceEncoderState.Available, DeviceCheckTone.Good, "可用")]
    [InlineData(DeviceEncoderState.Unavailable, DeviceCheckTone.Warning, "本次未检测到，可开启 CPU 软编（较慢）")]
    [InlineData(DeviceEncoderState.Failed, DeviceCheckTone.Error, "检测失败，请重启软件后再试")]
    public void Encoder_states_use_expected_tone_and_short_exact_wording(
        DeviceEncoderState state, DeviceCheckTone tone, string expectedText)
    {
        var line = Line(Make(encoder: state, allowCpuEncode: false), "视频导出加速");

        Assert.Equal(tone, line.Tone);
        Assert.Equal(expectedText, line.Text);
        Assert.DoesNotContain("坏了", line.Text);
        Assert.DoesNotContain("使用显卡", line.Text);
    }

    [Fact]
    public void Encoder_available_never_promises_hardware_use_or_repeats_cpu_option()
    {
        foreach (bool allowCpuEncode in new[] { false, true })
        {
            var line = Line(
                Make(encoder: DeviceEncoderState.Available, allowCpuEncode: allowCpuEncode),
                "视频导出加速");

            Assert.Equal(DeviceCheckTone.Good, line.Tone);
            Assert.Equal("可用", line.Text);
            Assert.DoesNotContain("CPU", line.Text);
            Assert.DoesNotContain("会使用", line.Text);
        }
    }

    [Fact]
    public void Encoder_failure_is_distinct_from_confirmed_no_encoder()
    {
        var unavailable = Line(Make(encoder: DeviceEncoderState.Unavailable), "视频导出加速");
        var failed = Line(Make(encoder: DeviceEncoderState.Failed), "视频导出加速");

        Assert.Contains("本次未检测到", unavailable.Text);
        Assert.DoesNotContain("检测失败", unavailable.Text);
        Assert.Contains("检测失败", failed.Text);
        Assert.DoesNotContain("本次未检测到", failed.Text);
        Assert.NotEqual(unavailable.Text, failed.Text);
    }

    [Fact]
    public void Unavailable_encoder_is_scoped_to_this_run_not_permanent_hardware_incapacity()
    {
        var blocked = Line(
            Make(encoder: DeviceEncoderState.Unavailable, allowCpuEncode: false),
            "视频导出加速");
        var allowed = Line(
            Make(encoder: DeviceEncoderState.Unavailable, allowCpuEncode: true),
            "视频导出加速");

        Assert.Equal(DeviceCheckTone.Warning, blocked.Tone);
        Assert.Equal("本次未检测到，可开启 CPU 软编（较慢）", blocked.Text);
        Assert.Equal(DeviceCheckTone.Warning, allowed.Tone);
        Assert.Equal("本次未检测到，已允许 CPU 软编（较慢）", allowed.Text);

        foreach (var line in new[] { blocked, allowed })
        {
            Assert.DoesNotContain("不支持", line.Text);
            Assert.DoesNotContain("没有硬件", line.Text);
            Assert.DoesNotContain("重新检测", line.Text);
        }
    }

    [Fact]
    public void Failed_encoder_is_short_and_does_not_point_to_the_gpu_only_recheck_button()
    {
        foreach (bool allowCpuEncode in new[] { false, true })
        {
            var line = Line(
                Make(encoder: DeviceEncoderState.Failed, allowCpuEncode: allowCpuEncode),
                "视频导出加速");

            Assert.Equal(DeviceCheckTone.Error, line.Tone);
            Assert.Equal("检测失败，请重启软件后再试", line.Text);
            Assert.Contains("重启软件", line.Text);
            Assert.DoesNotContain("重新检测", line.Text);
            Assert.DoesNotContain("不支持", line.Text);
            Assert.DoesNotContain("CPU", line.Text);
        }
    }

    [Fact]
    public void Unknown_and_checking_encoder_do_not_repeat_cpu_option()
    {
        foreach (bool allowCpuEncode in new[] { false, true })
        {
            var unknown = Line(
                Make(encoder: DeviceEncoderState.Unknown, allowCpuEncode: allowCpuEncode),
                "视频导出加速");
            var checking = Line(
                Make(encoder: DeviceEncoderState.Checking, allowCpuEncode: allowCpuEncode),
                "视频导出加速");

            Assert.Equal(DeviceCheckTone.Neutral, unknown.Tone);
            Assert.Equal("尚未检测（首次导出视频时自动检测）", unknown.Text);
            Assert.Equal(DeviceCheckTone.Neutral, checking.Tone);
            Assert.Equal("检测中", checking.Text);

            foreach (var line in new[] { unknown, checking })
            {
                Assert.DoesNotContain("CPU", line.Text);
                Assert.DoesNotContain("失败", line.Text);
                Assert.DoesNotContain("不支持", line.Text);
                Assert.DoesNotContain("重新检测", line.Text);
                Assert.DoesNotContain("已完成", line.Text);
            }
        }
    }

    [Fact]
    public void Cpu_soft_encode_allowed_only_appears_when_encoder_is_unavailable()
    {
        foreach (var state in Enum.GetValues<DeviceEncoderState>())
        {
            var line = Line(Make(encoder: state, allowCpuEncode: true), "视频导出加速");

            if (state == DeviceEncoderState.Unavailable)
            {
                Assert.Equal("本次未检测到，已允许 CPU 软编（较慢）", line.Text);
                Assert.DoesNotContain("可开启", line.Text);
            }
            else
            {
                Assert.DoesNotContain("CPU", line.Text);
            }
        }
    }

    [Fact]
    public void Cpu_soft_encode_not_allowed_only_prompts_when_encoder_is_unavailable()
    {
        foreach (var state in Enum.GetValues<DeviceEncoderState>())
        {
            var line = Line(Make(encoder: state, allowCpuEncode: false), "视频导出加速");

            if (state == DeviceEncoderState.Unavailable)
            {
                Assert.Equal("本次未检测到，可开启 CPU 软编（较慢）", line.Text);
                Assert.DoesNotContain("已允许", line.Text);
                Assert.DoesNotContain("已开启", line.Text);
            }
            else
            {
                Assert.DoesNotContain("CPU", line.Text);
            }
        }
    }

    [Fact]
    public void Missing_features_unknown_and_complete_are_distinguished()
    {
        var unknown = Line(Make(unavailableFeatures: null), "模型与组件");
        Assert.Equal(DeviceCheckTone.Neutral, unknown.Tone);
        Assert.Equal("尚未检查，可在设置里重新检测", unknown.Text);
        Assert.Contains("尚未检查", unknown.Text);
        Assert.DoesNotContain("齐全", unknown.Text);
        Assert.DoesNotContain("缺失", unknown.Text);

        var complete = Line(Make(unavailableFeatures: Array.Empty<string>()), "模型与组件");
        Assert.Equal(DeviceCheckTone.Good, complete.Tone);
        Assert.Equal("必要组件齐全，未逐项实测", complete.Text);
        Assert.Contains("必要组件齐全", complete.Text);
        Assert.Contains("未逐项实测", complete.Text);
        Assert.DoesNotContain("缺失", complete.Text);
        Assert.DoesNotContain("全部功能", complete.Text);
    }

    [Fact]
    public void Missing_features_are_deduplicated_and_limited()
    {
        var line = Line(
            Make(unavailableFeatures: new[]
            {
                " 图片抠图模型 ",
                "图片抠图模型",
                "视频补帧组件",
                "图片放大组件",
                "音频增强模型",
                "视频解码组件",
            }),
            "模型与组件");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("图片抠图模型", line.Text);
        Assert.Contains("视频补帧组件", line.Text);
        Assert.Contains("图片放大组件", line.Text);
        Assert.Contains("等 5 项", line.Text);
        Assert.DoesNotContain("音频增强模型", line.Text);
        Assert.DoesNotContain("视频解码组件", line.Text);
        Assert.Equal(1, CountOccurrences(line.Text, "图片抠图模型"));
        Assert.Contains("重装完整版修复", line.Text);
    }

    [Fact]
    public void Missing_feature_lines_stay_within_about_40_chars()
    {
        var three = Line(
            Make(unavailableFeatures: new[]
            {
                "视频补帧（可替代）",
                "音频升采样（选装）",
                "图片放大（可替代）",
            }),
            "模型与组件");

        Assert.Equal(DeviceCheckTone.Warning, three.Tone);
        Assert.True(three.Text.Length <= 40, $"缺组件摘要过长({three.Text.Length}):{three.Text}");
        Assert.Contains("视频补帧（可替代）", three.Text);
        Assert.Contains("图片放大（可替代）", three.Text);
        Assert.Contains("重装完整版修复", three.Text);

        var five = Line(
            Make(unavailableFeatures: new[]
            {
                "视频超分（可替代）",
                "视频补帧（可替代）",
                "音频增强（选装）",
                "音频升采样（选装）",
                "图片放大（可替代）",
            }),
            "模型与组件");

        Assert.True(five.Text.Length <= 40, $"缺组件摘要过长({five.Text.Length}):{five.Text}");
        Assert.Contains("等 5 项", five.Text);
        Assert.Contains("重装完整版修复", five.Text);
    }

    [Fact]
    public void Missing_feature_names_are_length_capped_and_inline_sanitized()
    {
        const string longName = "这是一个特别特别特别长的影响功能名称";
        var line = Line(
            Make(unavailableFeatures: new[] { " \t\n ", longName, "音频\n模型", "音频 模型" }),
            "模型与组件");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("这是一个特别特别特别长…", line.Text);
        Assert.DoesNotContain(longName, line.Text);
        Assert.DoesNotContain("\n", line.Text);
        Assert.DoesNotContain("\t", line.Text);
        Assert.Equal(1, CountOccurrences(line.Text, "音频 模型"));
    }

    [Fact]
    public void Missing_feature_list_with_only_blank_entries_does_not_claim_complete()
    {
        var line = Line(
            Make(unavailableFeatures: new[] { "", "   ", "\t" }),
            "模型与组件");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.DoesNotContain("齐全", line.Text);
        Assert.Contains("缺失", line.Text);
        Assert.Contains("重装完整版修复", line.Text);
    }

    [Theory]
    [InlineData(32.0, 8.0, 10, "32 GB 内存", "8 GB 显存", "10 核")]
    [InlineData(31.96, 7.86, 6, "32 GB 内存", "7.9 GB 显存", "6 核")]
    [InlineData(16.0, 12.0, 0, "16 GB 内存", "12 GB 显存", null)]
    public void System_line_formats_compact_gb_and_omits_unusable_cores(
        double ram, double vram, int cores,
        string expectedRam, string expectedVram, string? expectedCores)
    {
        var line = Line(
            Make(ramGB: ram, vramGB: vram, cpuCores: cores, weakDevice: false),
            "系统与内存");

        Assert.Equal(DeviceCheckTone.Good, line.Tone);
        Assert.Contains(expectedRam, line.Text);
        Assert.Contains(expectedVram, line.Text);
        if (expectedCores is null)
            Assert.DoesNotContain("核", line.Text);
        else
            Assert.Contains(expectedCores, line.Text);
        Assert.DoesNotContain("1024", line.Text);
    }

    [Fact]
    public void Unknown_capacities_are_not_reported_as_zero_or_healthy()
    {
        var line = Line(Make(ramGB: 0, vramGB: 0, cpuCores: 0, weakDevice: false), "系统与内存");

        Assert.Equal(DeviceCheckTone.Neutral, line.Tone);
        Assert.NotEqual(DeviceCheckTone.Good, line.Tone);
        Assert.DoesNotContain("0 GB", line.Text);
        Assert.DoesNotContain("0 核", line.Text);
        Assert.DoesNotContain("正常", line.Text);
        Assert.Contains("暂未识别", line.Text);
        Assert.Contains("重新检测", line.Text);
    }

    [Theory]
    [InlineData(double.NaN, 8.0)]
    [InlineData(double.PositiveInfinity, 8.0)]
    [InlineData(double.NegativeInfinity, 8.0)]
    [InlineData(-4.0, 8.0)]
    [InlineData(16.0, double.NaN)]
    [InlineData(16.0, -1.0)]
    [InlineData(16.0, double.PositiveInfinity)]
    [InlineData(0.0, 0.0)]
    public void Invalid_capacity_is_treated_as_unknown_not_zero_or_good(double ram, double vram)
    {
        var line = Line(Make(ramGB: ram, vramGB: vram, weakDevice: false), "系统与内存");

        Assert.Equal(DeviceCheckTone.Neutral, line.Tone);
        Assert.DoesNotContain("0 GB", line.Text);
        Assert.DoesNotContain("正常", line.Text);
        Assert.Contains("暂未识别", line.Text);
    }

    [Fact]
    public void One_known_capacity_shows_it_and_marks_the_other_unknown()
    {
        var ramOnly = Line(Make(ramGB: 16, vramGB: 0, weakDevice: false), "系统与内存");
        Assert.Equal(DeviceCheckTone.Neutral, ramOnly.Tone);
        Assert.Contains("16 GB 内存", ramOnly.Text);
        Assert.Contains("显存暂未识别", ramOnly.Text);
        Assert.DoesNotContain("0 GB", ramOnly.Text);
        Assert.DoesNotContain("正常", ramOnly.Text);

        var vramOnly = Line(Make(ramGB: 0, vramGB: 8, weakDevice: false), "系统与内存");
        Assert.Equal(DeviceCheckTone.Neutral, vramOnly.Tone);
        Assert.Contains("内存暂未识别", vramOnly.Text);
        Assert.Contains("8 GB 显存", vramOnly.Text);
        Assert.DoesNotContain("0 GB", vramOnly.Text);
        Assert.DoesNotContain("正常", vramOnly.Text);
    }

    [Fact]
    public void Unknown_measured_vram_is_neutral_not_normal_or_low_spec()
    {
        var line = Line(Make(ramGB: 32, vramGB: 0, cpuCores: 10, weakDevice: false), "系统与内存");

        Assert.Equal(DeviceCheckTone.Neutral, line.Tone);
        Assert.Contains("32 GB 内存", line.Text);
        Assert.Contains("显存暂未识别", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
        Assert.DoesNotContain("配置偏弱", line.Text);
        Assert.DoesNotContain("0 GB", line.Text);
    }

    [Fact]
    public void True_measured_4gb_vram_is_low_spec_warning()
    {
        var line = Line(Make(ramGB: 16, vramGB: 4, cpuCores: 8, weakDevice: true), "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("配置偏弱", line.Text);
        Assert.Contains("4 GB 显存", line.Text);
        Assert.DoesNotContain("显存暂未识别", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
    }

    [Fact]
    public void Unknown_vram_with_reliable_weak_evidence_still_warns_without_faking_zero_gb()
    {
        var line = Line(Make(ramGB: 16, vramGB: 0, cpuCores: 8, weakDevice: true), "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("配置偏弱", line.Text);
        Assert.Contains("显存暂未识别", line.Text);
        Assert.DoesNotContain("0 GB", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
    }

    [Fact]
    public void Tiny_positive_capacity_is_not_rounded_down_to_zero_gb()
    {
        var line = Line(Make(ramGB: 16, vramGB: 0.02, weakDevice: false), "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("<0.1 GB", line.Text);
        Assert.DoesNotContain("0 GB", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
    }

    [Fact]
    public void Weak_device_shows_impact_and_action_without_saying_healthy()
    {
        var line = Line(
            Make(ramGB: 8, vramGB: 4, cpuCores: 8, weakDevice: true),
            "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("配置偏弱", line.Text);
        Assert.Contains("4 GB 显存", line.Text);
        Assert.DoesNotContain("8 GB 内存", line.Text);   // 只列偏弱项，避免摘要超长
        Assert.DoesNotContain("8 核", line.Text);
        Assert.Contains("可降倍率", line.Text);
        Assert.DoesNotContain("正常", line.Text);
        Assert.DoesNotContain("健康", line.Text);
        Assert.True(line.Text.Length <= 40, $"弱设备摘要过长({line.Text.Length}):{line.Text}");
    }

    [Fact]
    public void Low_values_are_not_reported_healthy_even_when_weak_flag_is_false()
    {
        var line = Line(
            Make(ramGB: 4, vramGB: 2, cpuCores: 4, weakDevice: false),
            "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("配置偏弱", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
        Assert.DoesNotContain("正常", line.Text);
    }

    [Fact]
    public void Weak_device_with_unknown_capacity_stays_warning_without_zero_gb()
    {
        var line = Line(
            Make(ramGB: 0, vramGB: 0, cpuCores: 0, weakDevice: true),
            "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.DoesNotContain("0 GB", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
        Assert.Contains("配置偏弱", line.Text);
        Assert.Contains("可降倍率", line.Text);
        Assert.True(line.Text.Length <= 40, $"弱设备摘要过长({line.Text.Length}):{line.Text}");
    }

    [Theory]
    [InlineData(32.0, 16.5, 12, true)]    // 仅因核显/无 GPU 等非容量证据判弱的大数值组合
    [InlineData(128.0, 32.0, 64, true)]
    [InlineData(4.0, 1024.0, 1024, false)] // 只列出真正偏弱的内存项，不被其它大数值撑长
    [InlineData(1024.0, 4.0, 1024, false)] // 只列出真正偏弱的显存项
    [InlineData(1024.0, 1024.0, 4, true)]  // 只列出真正偏弱的核数项
    [InlineData(0.0, 0.0, 0, true)]        // 容量未知且弱：不能报 0GB，也不能超长
    public void Weak_device_line_stays_within_40_chars_for_large_or_unknown_combinations(
        double ramGB, double vramGB, int cpuCores, bool weakDevice)
    {
        var line = Line(
            Make(ramGB: ramGB, vramGB: vramGB, cpuCores: cpuCores, weakDevice: weakDevice),
            "系统与内存");

        Assert.Equal(DeviceCheckTone.Warning, line.Tone);
        Assert.Contains("配置偏弱", line.Text);
        Assert.Contains("可降倍率", line.Text);
        Assert.DoesNotContain("配置正常", line.Text);
        Assert.DoesNotContain("0 GB", line.Text);
        Assert.True(line.Text.Length <= 40, $"弱设备摘要过长({line.Text.Length}):{line.Text}");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(100000)]
    public void Invalid_or_implausible_core_counts_are_omitted(int cores)
    {
        var line = Line(
            Make(ramGB: 32, vramGB: 8, cpuCores: cores, weakDevice: false),
            "系统与内存");

        Assert.Equal(DeviceCheckTone.Good, line.Tone);
        Assert.DoesNotContain("核", line.Text);
    }

    [Fact]
    public void Unrecognized_encoder_state_and_unknown_inputs_still_return_four_plain_lines()
    {
        var lines = Make(
            gpu: (DeviceGpuState)999,
            encoder: (DeviceEncoderState)999,
            unavailableFeatures: null,
            ramGB: 0,
            vramGB: 0,
            cpuCores: 0,
            weakDevice: false);

        Assert.Equal(4, lines.Count);
        Assert.Equal(ExpectedTitles, lines.Select(l => l.Title).ToArray());
        Assert.Equal(DeviceCheckTone.Neutral, lines[0].Tone);
        Assert.Equal(DeviceCheckTone.Neutral, lines[1].Tone);
        Assert.Equal(DeviceCheckTone.Neutral, lines[2].Tone);
        Assert.Equal(DeviceCheckTone.Neutral, lines[3].Tone);
    }

    [Fact]
    public void Plain_summary_avoids_internal_terms_absolute_promises_and_markdown()
    {
        string[] forbidden =
        {
            "Vulkan", "DirectML", "ONNX", "rembg", "waifu2x", "Real-ESRGAN", "Real-CUGAN",
            "RIFE", "ffmpeg", "NVENC", "ncnn", "GPU", "libx264", "TensorRT",
            "一定", "保证", "绝对", "**", "硬件坏了", "全部功能可用", "所有功能可用", "已完成",
            "不支持", "导出视频会使用显卡", "；", ";",
        };
        IReadOnlyList<string>?[] featureCases =
        {
            null,
            Array.Empty<string>(),
            new[] { "图片抠图模型" },
            new[] { "超长影响功能名称示例文本" },
        };

        foreach (var gpu in Enum.GetValues<DeviceGpuState>())
        foreach (var encoder in Enum.GetValues<DeviceEncoderState>())
        foreach (bool allowCpuEncode in new[] { false, true })
        foreach (var features in featureCases)
        {
            var lines = Make(
                gpu,
                "NVIDIA GeForce RTX 4060",
                encoder,
                allowCpuEncode,
                features,
                32,
                8,
                10,
                false);

            Assert.Equal(4, lines.Count);
            foreach (var line in lines)
            {
                Assert.False(string.IsNullOrWhiteSpace(line.Title));
                Assert.False(string.IsNullOrWhiteSpace(line.Text));
                Assert.DoesNotContain("*", line.Text);
                foreach (var bad in forbidden)
                {
                    Assert.False(
                        line.Text.Contains(bad, StringComparison.OrdinalIgnoreCase),
                        $"unexpected term '{bad}' in '{line.Text}'");
                }
            }
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
