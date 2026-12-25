using System;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>全页现代设置视图的接线与精简契约测试。</summary>
public class SettingsViewContractTests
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

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    [Fact]
    public void Settings_view_is_full_page_with_three_tabs_and_never_persisted_as_last_page()
    {
        Assert.Equal(-1, StartupPageMap.PageForTag("settings"));

        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        Assert.Contains("private SettingsView? _settingsView;", mp);
        Assert.Contains("ShowView(\"settings\");", mp);
        Assert.Contains("else if (tag == \"settings\")", mp);
        Assert.Contains("_settingsView?.OnNavigatedFrom();", mp);
        Assert.Contains("_settingsView?.FlushPendingSave();", mp);

        string xaml = Read("ImgUpscalerUI", "Views", "SettingsView.xaml");
        Assert.Contains("x:Name=\"TabGeneralBtn\"", xaml);
        Assert.Contains("x:Name=\"TabPerfBtn\"", xaml);
        Assert.Contains("x:Name=\"TabCacheBtn\"", xaml);
        Assert.Contains("Content=\"常规\"", xaml);
        Assert.Contains("Content=\"设备与性能\"", xaml);
        Assert.Contains("Content=\"缓存与排查\"", xaml);
        Assert.DoesNotContain("FontSize=\"10\"", xaml);
        Assert.DoesNotContain("Opacity=\"0.55\"", xaml);
        Assert.DoesNotContain("topExportBtn", xaml);
        Assert.DoesNotContain("按时间清理", xaml);
        Assert.DoesNotContain("按大小清理", xaml);
    }

    [Fact]
    public void Settings_sliders_initialize_within_range_and_suppress_events_during_load()
    {
        string cs = Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        string xaml = Read("ImgUpscalerUI", "Views", "SettingsView.xaml");
        Assert.Contains("private bool _suppressEvents = true;", cs);
        Assert.Contains("x:Name=\"VramSlider\" Grid.Column=\"1\" Minimum=\"1\" Maximum=\"24\" Value=\"8\"", xaml);
        Assert.Contains("x:Name=\"RamSlider\" Grid.Column=\"1\" Minimum=\"2\" Maximum=\"64\" Value=\"16\"", xaml);
        Assert.Contains("x:Name=\"CpuCapSlider\" Grid.Column=\"1\" Minimum=\"50\" Maximum=\"95\" Value=\"85\"", xaml);
    }
}
