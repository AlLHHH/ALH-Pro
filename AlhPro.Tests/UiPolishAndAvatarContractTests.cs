using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// v1.5.0 界面打磨与头像修复的契约测试：
/// · 设备摘要待测行：空心圆 + 正文显式 AppTextBrush；
/// · 左栏 6 个入口共用 SidebarEntryButtonStyle(有边框/淡填充)，不再透明无边框；
/// · 设置页顶部「导出诊断包」与底部入口复用同一防重入方法；
/// · 作者头像资源随包、deploy.ps1 校验并覆盖旧默认图、About 头像流式加载 + 默认图兜底。
/// </summary>
public class UiPolishAndAvatarContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            if (Directory.Exists(Path.Combine(d.FullName, "AlhPro.Core")) &&
                Directory.Exists(Path.Combine(d.FullName, "ImgUpscalerUI")) &&
                Directory.Exists(Path.Combine(d.FullName, "assets")))
                return d.FullName;
            d = d.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private static string RepoFile(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    private static string Slice(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, "找不到起始标记：" + start);
        int b = text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        Assert.True(b > a, "找不到结束标记：" + end);
        return text.Substring(a, b - a);
    }

    [Fact]
    public void Device_summary_neutral_row_uses_hollow_dot_and_explicit_body_brush()
    {
        string code = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string row = Slice(code,
            "private static UIElement CreateDeviceCheckRow(AlhPro.Core.DeviceCheckLine line)",
            "private string ComposeDeviceCheckTechnicalText()");
        Assert.Contains("line.Tone == AlhPro.Core.DeviceCheckTone.Neutral ? \"○\" : \"●\"", row);
        Assert.Contains("Foreground = SafeBrush(\"AppTextBrush\")", row);

        string summary = RepoFile("AlhPro.Core", "DeviceCheckPlainSummary.cs");
        Assert.Contains("private const string EncoderUnknownText = \"尚未检测（首次导出视频时自动检测）\";", summary);
    }

    [Fact]
    public void Image_list_heading_has_no_filled_toolbar_or_extra_border()
    {
        var doc = XDocument.Parse(RepoFile("ImgUpscalerUI", "Views", "ImageToolGrid.xaml"));
        var title = doc.Descendants().Single(e => (string?)e.Attribute("Text") == "图片列表");
        var toolbar = title.Parent!;
        Assert.Equal("Grid", toolbar.Name.LocalName);
        Assert.Null(toolbar.Attribute("Background"));
        Assert.Equal("Grid", toolbar.Parent!.Name.LocalName);
        Assert.Contains(toolbar.Elements(), e => (string?)e.Attribute("Click") == "BatchRenameBtn_Click");
    }

    [Theory]
    [InlineData("UpscaleView", "TaskLog")]
    [InlineData("CutoutView", "TaskLog")]
    [InlineData("VideoView", "VideoLog")]
    [InlineData("AudioView", "Log")]
    public void Task_log_is_visible_selectable_and_scrollable(string page, string prefix)
    {
        var doc = XDocument.Parse(RepoFile("ImgUpscalerUI", "Views", page + ".xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var log = doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == prefix + "Text");
        Assert.DoesNotContain(log.AncestorsAndSelf(), e => (string?)e.Attribute("Visibility") == "Collapsed");
        Assert.Equal("True", (string?)log.Attribute("IsTextSelectionEnabled"));
        var scroll = log.Parent!;
        Assert.Equal(prefix + "Scroll", (string?)scroll.Attribute(x + "Name"));
        Assert.Equal("Visible", (string?)scroll.Attribute("VerticalScrollBarVisibility"));
        Assert.True((int?)scroll.Attribute("Height") >= 80);
        var code = RepoFile("ImgUpscalerUI", "Views", page + ".xaml.cs");
        if (page == "VideoView")
            Assert.DoesNotContain("VideoLogPanel.Visibility = Visibility.Collapsed", code);
        else
            Assert.Contains($"TaskLogDisplay.Append({prefix}Scroll, {prefix}Text, msg)", code);
    }

    [Fact]
    public void Launch_splash_uses_the_main_window_and_yields_before_navigation()
    {
        var app = RepoFile("ImgUpscalerUI", "App.xaml.cs");
        var launch = Slice(app, "protected override async void OnLaunched(", "ShellDrop.Attach(hwndMain)");
        Assert.Single(Regex.Matches(launch, @"window\.Activate\(\);"));
        Assert.Single(Regex.Matches(launch, @"rootFrame\.Navigate\(typeof\(MainPage\)"));
        Assert.Contains("window.Content = splash;", Slice(launch, "splash = new LaunchSplash();", "window.Activate();"));
        var transition = Slice(launch, "window.Activate();", "rootFrame.Navigate(typeof(MainPage)");
        Assert.Contains("await splash.WaitForFirstFrameAsync();", transition);
        Assert.Contains("if (closed) return;", transition);
        Assert.Contains("window.Content = rootFrame;", transition);
        Assert.Contains("catch (Exception exNav)", launch);
        Assert.Contains("rootFrame.Content = new Microsoft.UI.Xaml.Controls.ScrollViewer", launch);
        var view = RepoFile("ImgUpscalerUI", "Views", "LaunchSplash.xaml");
        Assert.Contains("ms-appx:///Assets/ALHPro_icon.png", view);
        Assert.Contains("Text=\"正在加载…\"", view);
        Assert.Contains("<ProgressRing", view);
        var code = RepoFile("ImgUpscalerUI", "Views", "LaunchSplash.xaml.cs");
        Assert.Contains("Task.WhenAny(ready.Task, Task.Delay(", code);
        Assert.Contains("finally { CompositionTarget.Rendering -= OnRendering; }", code);
    }

    [Fact]
    public void Desktop_motion_respects_system_preferences_and_can_be_interrupted()
    {
        string View(string file) => RepoFile("ImgUpscalerUI", "Views", file + ".cs");
        var main = View("MainPage.xaml");
        var splash = View("LaunchSplash.xaml");
        var folds = View("FoldAnimator");
        foreach (var source in new[] { main, splash, folds })
            Assert.Contains("UISettings().AnimationsEnabled", source);
        Assert.Contains("ContentRoot.Loaded += OnContentReady;", main);
        Assert.Contains("FillBehavior = FillBehavior.Stop", main);
        Assert.Contains("Animate(ContentRoot, \"Opacity\", 0, 1)", main);
        Assert.Contains("StopContentTransition();", Slice(main, "private void ShowView(", "ContentRoot.Children.Clear();"));
        Assert.Contains("BeginContentTransition();", Slice(main, "ContentRoot.Children.Clear();", "private void OnStatusChanged("));
        Assert.Contains("PlayBrandEntrance();", splash);
        Assert.Contains("StartAnimation(\"Opacity\"", splash);
        Assert.Single(Regex.Matches(splash, @"Task\.Delay\("));
        Assert.Contains("ReferenceEquals(state.Story, story)", folds);
        Assert.Contains("previous?.Stop()", folds);
        Assert.Contains("panel.Opacity = 1;", folds);
    }

    [Fact]
    public void Sidebar_entry_style_defines_border_and_six_bottom_buttons_use_it()
    {
        string app = RepoFile("ImgUpscalerUI", "App.xaml");
        string style = Slice(app, "<Style x:Key=\"SidebarEntryButtonStyle\"", "</Style>");
        Assert.Contains("TargetType=\"Button\"", style);
        Assert.Contains("BasedOn=\"{StaticResource DefaultButtonStyle}\"", style);
        Assert.Contains("Background\" Value=\"{StaticResource AppHoverBrush}\"", style);
        Assert.Contains("BorderThickness\" Value=\"1\"", style);
        Assert.Contains("CornerRadius\" Value=\"5\"", style);
        Assert.Contains("Padding\" Value=\"0,7\"", style);
        Assert.Contains("FontSize\" Value=\"12\"", style);
        Assert.Contains("Margin\" Value=\"0,1,0,0\"", style);
        Assert.Contains("HorizontalAlignment\" Value=\"Stretch\"", style);
        Assert.Contains("BorderBrush\" Value=\"#22FFFFFF\"", style);

        string xaml = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml");
        string bottom = Slice(xaml, "<StackPanel Grid.Row=\"2\"", "<!-- ============ 左栏底部");
        Assert.Equal(6, Regex.Matches(bottom, "<Button Content=\"").Count);
        Assert.Equal(6, Regex.Matches(bottom, "Style=\"\\{StaticResource SidebarEntryButtonStyle\\}\"").Count);
        string afterSettings = Slice(bottom, "Content=\"设置\"", "Content=\"关于\"");
        Assert.Contains("Content=\"导出诊断包\"", afterSettings);
        Assert.Contains("Click=\"ExportDiagnostic_Click\"", afterSettings);
        Assert.DoesNotContain("Background=\"Transparent\"", bottom);
        Assert.DoesNotContain("BorderThickness=\"0\"", bottom);
        Assert.DoesNotContain("<FontIcon", bottom);
    }

    [Fact]
    public void Settings_top_export_button_reuses_shared_guarded_export_method()
    {
        string code = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string settings = Slice(code,
            "private void Settings_Click(object sender, RoutedEventArgs e)",
            "private void CoffeeCard_Click");

        int topIdx = settings.IndexOf("var topExportBtn = new Button", StringComparison.Ordinal);
        int firstSectionIdx = settings.IndexOf("content.Children.Add(SectionTitle(\"默认打开应用时界面\"));", StringComparison.Ordinal);
        Assert.True(topIdx >= 0, "找不到顶部导出诊断包按钮");
        Assert.True(firstSectionIdx > topIdx, "顶部导出诊断包按钮必须在『默认打开应用时界面』之前");

        string topBlock = Slice(settings, "var topExportBtn = new Button", "// ================= 常用：默认打开应用时界面");
        Assert.Contains("Content = \"导出诊断包\"", topBlock);
        Assert.Contains("HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left", topBlock);
        Assert.Contains("ToolTipService.SetToolTip(topExportBtn", topBlock);
        Assert.Contains("content.Children.Add(topExportBtn);", topBlock);
        Assert.Contains("content.Children.Add(Divider());", topBlock);
        Assert.DoesNotContain("AccentButtonStyle", topBlock);

        string fn = Slice(code, "private async void ExportDiagnostic_Click", "private void Settings_Click");
        Assert.Contains("await ExportDiagnosticPackageAsync();", fn);
        Assert.Contains("if (_diagExporting) return;", fn);
        Assert.Contains("_diagExporting = true;", fn);
        Assert.Contains("SidebarDiagnosticButton.IsEnabled = false;", fn);
        Assert.Contains("topExportBtn.IsEnabled = false;", fn);
        Assert.Contains("exportBtn.IsEnabled = false;", fn);
        Assert.Contains("_diagExporting = false;", fn);
        Assert.Contains("SidebarDiagnosticButton.IsEnabled = true;", fn);
        Assert.Contains("topExportBtn.IsEnabled = true;", fn);
        Assert.Contains("exportBtn.IsEnabled = true;", fn);
        Assert.Contains("topExportBtn.Click += async (_, _) => await ExportDiagnosticPackageAsync(topExportBtn, exportBtn);", settings);
        Assert.Contains("exportBtn.Click += async (_, _) => await ExportDiagnosticPackageAsync(topExportBtn, exportBtn);", settings);

        // 原有底部按钮保留，提示串不变(DeviceCheckUiRegressionTests 也钉住)。
        Assert.Contains("var exportBtn = new Button { Content = \"导出诊断包(zip)\"", settings);
        Assert.Contains("排查问题可导出诊断包(zip)，重新检测只查显卡与组件，不探测视频硬编码。", settings);
    }

    [Fact]
    public void Avatar_asset_is_real_photo_and_linked_into_output_and_publish()
    {
        string avatarPath = Path.Combine(RepoRoot, "assets", "avatar.jpg");
        Assert.True(File.Exists(avatarPath), "缺少真实作者头像 assets/avatar.jpg");
        var bytes = File.ReadAllBytes(avatarPath);
        Assert.True(bytes.Length > 30000, $"assets/avatar.jpg 疑似仍是 9495 B 的默认图(实际 {bytes.Length} B)");
        Assert.True(bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8, "assets/avatar.jpg 不是有效 JPEG");

        string csproj = RepoFile("ImgUpscalerUI", "ImgUpscalerUI.csproj");
        Assert.Contains("<None Include=\"..\\assets\\avatar.jpg\" Link=\"avatar.jpg\" CopyToOutputDirectory=\"PreserveNewest\" CopyToPublishDirectory=\"PreserveNewest\"/>", csproj);

        string deploy = RepoFile("deploy.ps1");
        Assert.Contains("$avatarPub = Join-Path $pub 'avatar.jpg'", deploy);
        Assert.Contains("if (-not (Test-Path -LiteralPath $avatarPub -PathType Leaf)) { throw", deploy);
        Assert.Contains("Copy-Item -LiteralPath $avatarPub -Destination (Join-Path $dst 'avatar.jpg') -Force", deploy);
    }

    [Fact]
    public void About_avatar_loads_by_stream_with_128_decode_and_default_fallback_never_empty()
    {
        string code = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        Assert.Contains("private static string? EnsureDefaultAvatarFile()", code);
        string ensure = Slice(code, "private static string? EnsureDefaultAvatarFile()", "// 底部状态栏「跳过休息」");
        Assert.Contains("\"avatar_default.jpg\"", ensure);
        Assert.Contains("Environment.SpecialFolder.LocalApplicationData", ensure);

        string about = Slice(code, "// 作者 + 头像(参照专业版", "// 「赞助作者」:与左下角入口同一张赞助卡片");
        Assert.Contains("TryReadAvatarBitmap", about);
        Assert.Contains("using var stream = System.IO.File.OpenRead(path);", about);
        Assert.Contains("await bmp.SetSourceAsync(stream.AsRandomAccessStream());", about);
        Assert.DoesNotContain("bmp.SetSource(stream.AsRandomAccessStream());", about);
        Assert.Contains("DecodePixelWidth = 128", about);
        Assert.Contains("bmp.ImageFailed +=", about);
        Assert.Contains("EnsureDefaultAvatarFile()", about);
        Assert.Contains("avatarFallbackFill", about);
        Assert.Contains("authorGroup.Children.Add(avatarEllipse);", about);
        Assert.DoesNotContain("new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(avatarFile))", about);
        Assert.DoesNotContain("new BitmapImage(new Uri(avatarFile))", about);
    }
}
