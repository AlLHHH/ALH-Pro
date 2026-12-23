using System.Collections.Generic;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 「注册表里看得见、枚举里不见了」的显卡诊断纯逻辑测试。
/// 形状取自 2026-10-02 真机诊断包:注册表枚举[#0 NVIDIA GeForce RTX 5060 Laptop GPU | #1 AMD Radeon(TM) 610M],
/// 而当天引擎枚举只剩[#0 AMD Radeon(TM) 610M]、DXGI 枚举[#0 AMD | #1 Microsoft Basic Render Driver]。
/// </summary>
public class GpuVisibilityTests
{
    private static readonly List<string> Registry = new()
    {
        "NVIDIA GeForce RTX 5060 Laptop GPU",
        "AMD Radeon(TM) 610M",
    };

    [Fact]
    public void MissingFromEnumerations_能识别注册表可见但两套枚举都不见的独显()
    {
        var missing = GpuVisibility.MissingFromEnumerations(
            Registry,
            new List<string> { "AMD Radeon(TM) 610M" },
            new List<string> { "AMD Radeon(TM) 610M", "Microsoft Basic Render Driver" });

        Assert.Single(missing);
        Assert.Equal("NVIDIA GeForce RTX 5060 Laptop GPU", missing[0]);
    }

    [Fact]
    public void MissingFromEnumerations_两套枚举都齐全时没有任何缺失()
    {
        var missing = GpuVisibility.MissingFromEnumerations(
            Registry,
            new List<string> { "AMD Radeon(TM) 610M", "NVIDIA GeForce RTX 5060 Laptop GPU" },
            new List<string> { "AMD Radeon(TM) 610M", "NVIDIA GeForce RTX 5060 Laptop GPU", "Microsoft Basic Render Driver" });

        Assert.Empty(missing);
    }

    [Fact]
    public void MissingFromEnumerations_只在DXGI里出现也算可见()
    {
        // 引擎没枚举到、但 DXGI 里有 → 不算"消失"(DirectML 这条路还能用)
        var missing = GpuVisibility.MissingFromEnumerations(
            new List<string> { "NVIDIA GeForce RTX 5060 Laptop GPU" },
            new List<string>(),
            new List<string> { "NVIDIA GeForce RTX 5060 Laptop GPU" });

        Assert.Empty(missing);
    }

    [Fact]
    public void MissingFromEnumerations_同一张卡重复出现只报一次()
    {
        var missing = GpuVisibility.MissingFromEnumerations(
            new List<string> { "NVIDIA GeForce RTX 5060 Laptop GPU", "NVIDIA GeForce RTX 5060 Laptop GPU" },
            new List<string>(),
            new List<string>());

        Assert.Single(missing);
    }

    [Fact]
    public void MissingFromEnumerations_null表不炸()
    {
        Assert.Empty(GpuVisibility.MissingFromEnumerations(null, null, null));
        Assert.Empty(GpuVisibility.MissingFromEnumerations(new List<string>(), null, null));
    }

    [Fact]
    public void MissingFromEnumerations_null引擎表时仍能报出缺失()
    {
        var missing = GpuVisibility.MissingFromEnumerations(
            new List<string> { "NVIDIA GeForce RTX 5060 Laptop GPU" }, null, null);
        Assert.Single(missing);
    }

    // 【2026-11-27】「Microsoft Remote Display Adapter」等系统虚拟适配器只存在于设备表,
    // 永远不会出现在 Vulkan/DXGI 硬件枚举里 —— 不排掉就每台机器一开软件就弹「显卡不见了」。
    [Fact]
    public void MissingFromEnumerations_系统虚拟适配器不参与比对()
    {
        var missing = GpuVisibility.MissingFromEnumerations(
            new List<string>
            {
                "AMD Radeon(TM) 610M",
                "Microsoft Remote Display Adapter",
                "Microsoft Basic Render Driver",
            },
            new List<string> { "AMD Radeon(TM) 610M" },
            new List<string>());

        Assert.Empty(missing);
    }

    [Fact]
    public void IsSystemVirtualAdapter_认得微软与串流投屏的适配器()
    {
        Assert.True(GpuVisibility.IsSystemVirtualAdapter("Microsoft Remote Display Adapter"));
        Assert.True(GpuVisibility.IsSystemVirtualAdapter("microsoft basic render driver"));
        Assert.True(GpuVisibility.IsSystemVirtualAdapter("Parsec Virtual Display Adapter"));
        Assert.True(GpuVisibility.IsSystemVirtualAdapter("Spacedesk Indirect Display"));
        Assert.False(GpuVisibility.IsSystemVirtualAdapter("AMD Radeon(TM) 610M"));
        Assert.False(GpuVisibility.IsSystemVirtualAdapter("NVIDIA GeForce RTX 5060 Laptop GPU"));
        Assert.False(GpuVisibility.IsSystemVirtualAdapter("Intel(R) UHD Graphics 630"));
        Assert.False(GpuVisibility.IsSystemVirtualAdapter(null));
    }

    [Fact]
    public void Same_大小写与包含都算同一张卡()
    {
        Assert.True(GpuVisibility.Same("NVIDIA GeForce RTX 5060 Laptop GPU", "nvidia geforce rtx 5060 laptop gpu"));
        Assert.True(GpuVisibility.Same("AMD Radeon(TM) 610M", "AMD Radeon(TM) 610M"));
    }

    [Fact]
    public void Same_太短或空的名字不算同一张卡()
    {
        Assert.False(GpuVisibility.Same("NVIDIA", "NVIDIA GeForce RTX 5060 Laptop GPU"));
        Assert.False(GpuVisibility.Same("", "AMD Radeon(TM) 610M"));
        Assert.False(GpuVisibility.Same(null, null));
    }

    [Fact]
    public void ExplainProblemCode_禁用与驱动异常给出可执行解释()
    {
        Assert.Contains("禁用", GpuVisibility.ExplainProblemCode(22));
        Assert.Contains("启用设备", GpuVisibility.ExplainProblemCode(22));
        Assert.Contains("43", GpuVisibility.ExplainProblemCode(43));
        Assert.Contains("正常", GpuVisibility.ExplainProblemCode(0));
        Assert.Contains("设备管理器", GpuVisibility.ExplainProblemCode(null));
        Assert.Contains("789", GpuVisibility.ExplainProblemCode(789));
    }

    [Fact]
    public void DescribeMissingGpu_包含卡名状态码与逐步处置()
    {
        var text = GpuVisibility.DescribeMissingGpu("NVIDIA GeForce RTX 5060 Laptop GPU", 22);
        Assert.Contains("NVIDIA GeForce RTX 5060 Laptop GPU", text);
        Assert.Contains("设备管理器", text);
        Assert.Contains("GPU 模式", text);
        Assert.Contains("计算设备", text);
        Assert.Contains("重启", text);
        Assert.DoesNotContain("插电", text);
        Assert.DoesNotContain("电池", text);
        Assert.DoesNotContain("设备本身没有提示", text);
    }

    [Fact]
    public void DescribeMissingGpu_设备没有提示时点明GPU模式与显卡模式()
    {
        var text = GpuVisibility.DescribeMissingGpu("NVIDIA GeForce RTX 5060 Laptop GPU", 0);
        Assert.Contains("设备本身没有提示", text);
        Assert.Contains("GPU 模式", text);
        Assert.Contains("仅核显", text);
        Assert.Contains("重新检测", text);
        Assert.DoesNotContain("插电", text);
        Assert.DoesNotContain("电池", text);
    }

    /// <summary>给界面看的文案【不许出现具体型号】(用户要求:提示要覆盖所有显卡,不能像在说某一款),
    /// 但卡名仍必须进日志 —— 所以默认(不给名字)是通用说法,传 includeName:true 才带卡名。</summary>
    [Fact]
    public void DescribeMissingGpu_界面文案不点具体型号()
    {
        var ui = GpuVisibility.DescribeMissingGpu("NVIDIA GeForce RTX 5060 Laptop GPU", 22, includeName: false);
        Assert.DoesNotContain("NVIDIA", ui);
        Assert.DoesNotContain("5060", ui);
        Assert.Contains("有一张显卡", ui);
        Assert.Contains("设备管理器", ui);          // 处置步骤仍然完整
        Assert.Contains("GPU 模式", ui);
        Assert.DoesNotContain("插电", ui);
        Assert.DoesNotContain("电池", ui);
        Assert.Contains("日志", ui);                // 明确告诉用户"细节在日志里"

        var log = GpuVisibility.DescribeMissingGpu("NVIDIA GeForce RTX 5060 Laptop GPU", 22, includeName: true);
        Assert.Contains("NVIDIA GeForce RTX 5060 Laptop GPU", log);
    }
}
