using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 契约：产品代码与界面中彻底移除「电池 / 插电供电状态检测」及对应提示。
/// 不依赖 Win32 电池 API、不再有 OnBatteryPower 分支、UI 不再出现电池供电文案。
/// </summary>
public class BatteryPowerRemovalContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            if (Directory.Exists(Path.Combine(d.FullName, "AlhPro.Core")) &&
                Directory.Exists(Path.Combine(d.FullName, "ImgUpscalerUI")))
                return d.FullName;
            d = d.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private static string[] ProductSourceFiles()
    {
        var roots = new[]
        {
            Path.Combine(RepoRoot, "ImgUpscalerUI"),
            Path.Combine(RepoRoot, "AlhPro.Core"),
        };
        return roots
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                         || p.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                         && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            .ToArray();
    }

    [Fact]
    public void Product_code_contains_no_battery_or_power_line_detection()
    {
        var files = ProductSourceFiles();
        Assert.NotEmpty(files);
        var forbidden = new[]
        {
            "GetSystemPowerStatus",
            "OnBatteryPower",
            "SYSTEM_POWER_STATUS",
            "ACLineStatus",
            "BatteryFlag",
            "BatteryLifePercent",
            "Win32_Battery",
        };
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var token in forbidden)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal),
                    $"产品源码 {Path.GetRelativePath(RepoRoot, file)} 不应再包含 {token}");
            }
        }
    }

    [Fact]
    public void Ui_contains_no_battery_power_hint_wording()
    {
        var files = ProductSourceFiles();
        Assert.NotEmpty(files);
        var forbidden = new[]
        {
            "正在用电池供电",
            "电池供电",
            "插电可获得最快速度",
        };
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var phrase in forbidden)
            {
                Assert.False(text.Contains(phrase, StringComparison.Ordinal),
                    $"产品源码 {Path.GetRelativePath(RepoRoot, file)} 不应再包含电池供电提示：{phrase}");
            }
        }
    }
}
