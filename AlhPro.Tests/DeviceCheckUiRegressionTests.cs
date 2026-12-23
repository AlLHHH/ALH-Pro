using AlhPro.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>设置页重新检测宿主、启动自检进度/版本确认与设备报告口径的回归测试。
/// 测试项目只引用 AlhPro.Core（不引用 WinUI），所以：
///   · 纯逻辑/口径部分直接执行 Core 判据（未知显存不报 4GB、路线可用性）；
///   · 涉及 MainPage 的接线与 XAML 可达性用源码/XAML 契约钉住真实实现，不启动界面、不引入伪代码。</summary>
public class DeviceCheckUiRegressionTests
{
    // ───────────────────────── 可执行行为验证（Core 纯逻辑） ─────────────────────────

    [Fact]
    public void Unknown_measured_vram_is_neutral_and_never_reported_as_4gb_or_success()
    {
        var normal = DeviceCheckPlainSummary.Build(
            DeviceGpuState.Available, "NVIDIA GeForce RTX 4060", DeviceEncoderState.Unknown,
            allowCpuEncode: false, unavailableFeatures: Array.Empty<string>(),
            ramGB: 32, vramGB: 0, cpuCores: 10, weakDevice: false);
        var sys = normal.Single(l => l.Title == "系统与内存");
        Assert.Equal(DeviceCheckTone.Neutral, sys.Tone);
        Assert.NotEqual(DeviceCheckTone.Good, sys.Tone);
        Assert.Contains("显存暂未识别", sys.Text);
        Assert.DoesNotContain("4 GB", sys.Text);
        Assert.DoesNotContain("配置正常", sys.Text);

        var weak = DeviceCheckPlainSummary.Build(
            DeviceGpuState.Available, "NVIDIA GeForce RTX 4060", DeviceEncoderState.Unknown,
            allowCpuEncode: false, unavailableFeatures: Array.Empty<string>(),
            ramGB: 32, vramGB: 0, cpuCores: 4, weakDevice: true);
        Assert.Equal(DeviceCheckTone.Warning, weak.Single(l => l.Title == "系统与内存").Tone);
        Assert.DoesNotContain("4 GB", weak.Single(l => l.Title == "系统与内存").Text);
        Assert.DoesNotContain("配置正常", weak.Single(l => l.Title == "系统与内存").Text);
    }

    [Fact]
    public void Waifu2x_alone_satisfies_no_upscale_route_but_real_engines_keep_their_own_routes()
    {
        var waifuOnly = UpscaleComponentAvailability.Evaluate(new UpscaleComponentInputs
        {
            Waifu2xExePresent = true,
            Waifu2xOnnxPresent = true,
        });
        Assert.False(waifuOnly.Photo);
        Assert.False(waifuOnly.Anime);
        Assert.False(waifuOnly.Video);

        var esrgan = UpscaleComponentAvailability.Evaluate(new UpscaleComponentInputs
        {
            RealEsrganExePresent = true,
            RealEsrganModels = new[] { "realesrgan-x4plus" },
            RealEsrganFileExists = rel => rel.EndsWith("realesrgan-x4plus.param", StringComparison.Ordinal)
                                          || rel.EndsWith("realesrgan-x4plus.bin", StringComparison.Ordinal),
        });
        Assert.True(esrgan.Photo);
        Assert.False(esrgan.Anime);
        Assert.True(esrgan.Video);

        var cugan = UpscaleComponentAvailability.Evaluate(new UpscaleComponentInputs
        {
            RealCuganExePresent = true,
            RealCuganTags = new[] { "models-se:-1" },
            RealCuganFileExists = rel =>
            {
                string f = rel.Replace('\\', '/');
                return f.Contains("models-se/up", StringComparison.Ordinal)
                       && f.EndsWith("-conservative.param", StringComparison.Ordinal)
                       || f.Contains("models-se/up", StringComparison.Ordinal)
                       && f.EndsWith("-conservative.bin", StringComparison.Ordinal);
            },
        });
        Assert.False(cugan.Photo);
        Assert.True(cugan.Anime);
        Assert.True(cugan.Video);
    }

    // ───────────────────────── 设置页重检：稳定宿主/单飞/防泄漏 ─────────────────────────

    [Fact]
    public void Manual_recheck_completion_and_report_save_live_on_a_stable_host_not_the_popup()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        Assert.Contains("VulkanCheck.RecheckAsync()", code);
        Assert.Contains("VulkanCheck.IsRechecking", code);
        Assert.DoesNotContain("VulkanCheck.Completed", code);
        Assert.DoesNotContain("VulkanCheck.Recheck()", code);
        Assert.DoesNotContain("recheckInProgress", code);
        Assert.DoesNotContain("OnVulkanRecheckDone", code);

        string start = Slice(code, "private Task StartDeviceRecheckHostFlow()",
            "private async Task RunDeviceRecheckHostAsync(long generation)");
        string run = Slice(code, "private async Task RunDeviceRecheckHostAsync(long generation)",
            "private enum CheckFeatureKind");
        string host = start + "\n" + run;
        Assert.Contains("Task.Run(() => RunDeviceRecheckHostAsync(generation))", host);
        Assert.Contains("VulkanCheck.RecheckAsync()", host);
        Assert.Contains("BuildSelfCheckReport(enginesOk)", host);
        Assert.Contains("AppSettings.SelfCheckReport = report;", host);
        Assert.Contains("AppSettings.Save();", host);
        Assert.Contains("finally", host);
        Assert.Contains("_deviceRecheckRunning = false;", host);
        Assert.Contains("_manualRecheckReportSaved = reportSaved;", host);
        Assert.Contains("_deviceRecheckFailure = failure;", host);
        Assert.Contains("_deviceRecheckHostTask = null;", host);
        Assert.Contains("组件检查或自检报告保存失败", host);
        Assert.DoesNotContain("popupClosed", host);
        Assert.Contains("!ReferenceEquals(postReport, preReport)", host);
    }

    [Fact]
    public void Settings_view_registers_and_unregisters_one_listener_and_guards_late_callbacks()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string settings = Slice(code, "private void Settings_Click(object sender, RoutedEventArgs e)",
            "private void CoffeeCard_Click");
        Assert.Contains("Action hostRecheckListener = OnHostRecheckStateChanged;", settings);
        Assert.Contains("RegisterSettingsRecheckListener(hostRecheckListener);", settings);
        Assert.Contains("UnregisterSettingsRecheckListener(hostRecheckListener);", settings);
        Assert.Contains("if (popupClosed) return;", settings);
        Assert.Contains("void ApplyRecheckUiState()", settings);
        Assert.Contains("recheckBtn.IsEnabled = !running;", settings);
        Assert.Contains("检测中（显卡与组件）…", settings);
        Assert.Contains("ReloadGpuChoices(running);", settings);
        Assert.Contains("RenderDeviceSummary(running);", settings);
        Assert.Contains("StartDeviceRecheckHostFlow();", settings);
        // 旧视图的晚到回调在 popupClosed 后直接返回；宿主通知走界面线程调度且处理失败结果。
        string notify = Slice(code, "private void NotifySettingsRecheckListeners()",
            "private Task StartDeviceRecheckHostFlow()");
        Assert.Contains("if (!dq.TryEnqueue(", notify);
        Assert.Contains("状态已复位", notify);
        Assert.Contains("catch (Exception ex)", notify);
        string listeners = Slice(code, "private void RegisterSettingsRecheckListener(Action listener)",
            "private void NotifySettingsRecheckListeners()");
        Assert.Contains("_settingsRecheckListeners.Add(listener)", listeners);
        Assert.Contains("_settingsRecheckListeners.Remove(listener)", listeners);
    }

    [Fact]
    public void Recheck_ui_shows_checking_and_never_exposes_old_card_names_or_registry_guesses()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string build = Slice(code, "private System.Collections.Generic.IReadOnlyList<AlhPro.Core.DeviceCheckLine> BuildDeviceCheckLines(bool gpuChecking = false)",
            "private static UIElement CreateDeviceCheckRow(");
        Assert.Contains("bool checking = gpuChecking || recheck.Running;", build);
        Assert.Contains("string? gpuName = checking ? null : ResolveSelectedGpuName();", build);
        Assert.Contains("if (!checking)", build);
        Assert.Contains("new AlhPro.Core.DeviceCheckLine(\"显卡加速\", \"检测中\", AlhPro.Core.DeviceCheckTone.Neutral)", build);
        Assert.Contains("new AlhPro.Core.DeviceCheckLine(\"模型与组件\", \"检测中\", AlhPro.Core.DeviceCheckTone.Neutral)", build);

        string choices = Slice(code,
            "private static (System.Collections.Generic.List<(int Id, string? Name, string Label)> Items, int RecommendedId) BuildGpuChoices()",
            "private static (System.Collections.Generic.List<string> labels, int recommended, System.Collections.Generic.List<int> ids) BuildGpuLabels()");
        Assert.Contains("if (ALHPro.VulkanCheck.IsRechecking) return (items, recommendedId);", choices);
        Assert.Contains("if (ALHPro.VulkanCheck.ProbeConcluded || ALHPro.VulkanCheck.Done) return (items, recommendedId);", choices);

        string settings = Slice(code, "private void Settings_Click(object sender, RoutedEventArgs e)",
            "private void CoffeeCard_Click");
        Assert.Contains("gpuCombo.Items.Add(new ComboBoxItem { Content = \"检测中…\" });", settings);
        Assert.Contains("gpuCombo.IsEnabled = false;", settings);
        Assert.Contains("return;", settings);
        string gpuReload = Slice(settings, "void ReloadGpuChoices(bool checking)", "gpuCombo.SelectionChanged");
        Assert.Contains("if (checking)", gpuReload);
        Assert.Contains("gpuCombo.Items.Clear();", gpuReload);
        Assert.True(gpuReload.IndexOf("if (checking)", StringComparison.Ordinal)
                    < gpuReload.IndexOf("BuildGpuChoices()", StringComparison.Ordinal),
            "检测中分支必须先于 BuildGpuChoices 的注册表回退");
    }

    [Fact]
    public void Recheck_running_and_failure_never_keep_stale_state_or_block_retry()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string run = Slice(code, "private async Task RunDeviceRecheckHostAsync(long generation)",
            "private enum CheckFeatureKind");
        // 设备复查异常/组件检查或保存异常都落到 failure，finally 复位运行位并通知可重试。
        Assert.Contains("failure = \"显卡检测失败：\" + BriefErrorText(ex);", run);
        Assert.Contains("failure = \"组件检查或自检报告保存失败：\" + BriefErrorText(ex);", run);
        Assert.Contains("NotifySettingsRecheckListeners();", run);
        string start = Slice(code, "private Task StartDeviceRecheckHostFlow()",
            "private async Task RunDeviceRecheckHostAsync(long generation)");
        Assert.Contains("catch (Exception ex)", start);
        Assert.Contains("_deviceRecheckRunning = false;", start);
        Assert.Contains("_deviceRecheckFailure = \"重新检测启动失败：\" + BriefErrorText(ex);", start);
        Assert.Contains("NotifySettingsRecheckListeners();", start);
        string settings = Slice(code, "private void Settings_Click(object sender, RoutedEventArgs e)",
            "private void CoffeeCard_Click");
        string apply = Slice(settings, "void ApplyRecheckUiState()", "void OnHostRecheckStateChanged()");
        Assert.Contains("recheckBtn.IsEnabled = !running;", apply);
        Assert.Contains("catch (Exception ex)", apply);
        Assert.Contains("try { recheckBtn.IsEnabled = !running; } catch { }", apply);
        Assert.DoesNotContain("DispatcherQueue.TryEnqueue(() =>\n                {\n                    recheckInProgress", settings);
    }

    // ───────────────────────── 报告来源：手动重检 vs 已保存快照 ─────────────────────────

    [Fact]
    public void Technical_details_and_diagnostic_package_use_the_live_report_or_explicit_failure()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string compose = Slice(code, "private string ComposeDeviceCheckTechnicalText()",
            "private void AppendDiagnosticVulkanReport(System.Text.StringBuilder info)");
        Assert.Contains("重新检测进行中", compose);
        Assert.Contains("本次手动重检失败", compose);
        Assert.Contains("VulkanCheck.Report", compose);
        Assert.Contains("AppSettings.VulkanReport", compose);
        Assert.Contains("已保存的设备层快照", compose);
        Assert.Contains("非本次手动重检结果", compose);
        // 运行中直接返回检测中说明，不显示旧卡名/旧报告。
        Assert.True(compose.IndexOf("if (state.Running)", StringComparison.Ordinal)
                    < compose.IndexOf("VulkanCheck.Report", StringComparison.Ordinal),
            "进行中提示须先于读取旧报告");

        string diag = Slice(code, "private void AppendDiagnosticVulkanReport(System.Text.StringBuilder info)",
            "private static void AppendSelectableReportBlock");
        Assert.Contains("VulkanCheck.Report", diag);
        Assert.Contains("AppSettings.VulkanReport", diag);
        Assert.Contains("本次手动重检失败", diag);
        Assert.Contains("以下为本次手动重检的设备层结果", diag);
        Assert.Contains("非本次手动重检结果", diag);
        Assert.Contains("手动重检进行中", diag);
        Assert.Contains("已保存的设备层快照", diag);
        Assert.Contains("AppendDiagnosticVulkanReport(info);", code);
        Assert.Contains("MeasuredVramGBText(false)", code);
        // 探测台账/落盘汇总/预览/导出 ZIP 逻辑仍在。
        Assert.Contains("ncnn 实测结论(导出时实时)", code);
        Assert.Contains("DescribeProbeAttempt(eng, probeGpu)", code);
        Assert.Contains("AppSettings.PreviewDiag", code);
        Assert.Contains("ncnn-probe.txt", code);
        Assert.Contains("ZipArchive(ms", code);
    }

    [Fact]
    public void Populated_report_details_label_current_vs_saved_sources_and_categories()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string pop = Slice(code, "private void PopulateSelfCheckReport(bool enginesOk)",
            "private static bool GpuNameMatches");
        Assert.Contains("Vulkan 自检报告（当前最新设备层结果）", pop);
        Assert.Contains("Vulkan 自检报告（已保存快照）", pop);
        Assert.Contains("完整自检报告文本（已保存）", pop);
        Assert.Contains("FormatFeatureLine(name, okk, kind)", pop);
        Assert.Contains("FormatEngineLine(name, present, kind)", pop);
        Assert.Contains("CheckFeatureKindOf(name)", pop);
        Assert.Contains("EngineKindOf(name)", pop);
        Assert.Contains("MeasuredVramGBText(true)", pop);
        Assert.DoesNotContain("SafeRender.TotalVramGB", pop);
    }

    // ───────────────────────── 功能判定/分类与显存口径 ─────────────────────────

    [Fact]
    public void CheckFunctionsCore_uses_route_detection_and_removes_waifu2x_misjudgement()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string fn = Slice(code, "private static (string name, bool ok)[] CheckFunctionsCore(out bool complete)",
            "private static (System.Collections.Generic.List<(int Id, string? Name, string Label)> Items, int RecommendedId) BuildGpuChoices()");
        Assert.Contains("ALHPro.DeviceUpscaleAvailability.Detect()", fn);
        Assert.Contains("bool ff = VideoService.FfmpegPath != null;", fn);
        Assert.Contains("list.Add((\"图片放大\", upscale.Photo));", fn);
        Assert.Contains("list.Add((\"动漫放大\", upscale.Anime));", fn);
        Assert.Contains("list.Add((\"视频超分\", ff && upscale.Video));", fn);
        Assert.Contains("list.Add((\"视频补帧\", rife));", fn);
        Assert.Contains("list.Add((\"图片抠图\", EngineService.CheckCutoutModel(out _)));", fn);
        Assert.Contains("list.Add((\"音频增强\", audioModel));", fn);
        Assert.Contains("list.Add((\"音频升采样\", lavasr));", fn);
        Assert.DoesNotContain("waifu2x", fn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FindWaifu2x", fn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wfOk", fn);
        Assert.DoesNotContain("waifuModel", fn);
        Assert.DoesNotContain("reModel", fn);
        Assert.DoesNotContain("HasNcnnWeights", fn);
    }

    [Fact]
    public void Feature_and_component_categories_are_distinguished_in_summary_list_marker_and_details()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string kinds = Slice(code, "private enum CheckFeatureKind",
            "private static string MeasuredVramGBText(bool includeFree)");
        Assert.Contains("CheckFeatureKind.Required => \"必需\"", kinds);
        Assert.Contains("CheckFeatureKind.Replaceable => \"可替代\"", kinds);
        Assert.Contains("_ => \"选装\"", kinds);
        Assert.Contains("name.StartsWith(\"waifu2x\"", kinds);
        Assert.Contains("name.Contains(\"ONNX\"", kinds);
        Assert.Contains("name.StartsWith(\"音频\"", kinds);
        Assert.Contains("FormatFeatureLine", kinds);
        Assert.Contains("（{FeatureKindLabel(kind)}）", kinds);
        Assert.Contains("private static string FormatEngineLine", kinds);
        Assert.Contains("private static string FormatFeatureLine", kinds);

        string build = Slice(code, "private System.Collections.Generic.IReadOnlyList<AlhPro.Core.DeviceCheckLine> BuildDeviceCheckLines(bool gpuChecking = false)",
            "private static UIElement CreateDeviceCheckRow(");
        Assert.Contains("FeatureSummaryName(name)", build);
        Assert.Contains("onlyOptionalMissing", build);
        Assert.Contains("\"选装未装：\"", build);
        Assert.Contains("AlhPro.Core.DeviceCheckTone.Neutral", build);
        Assert.Contains("组件检查失败，可在设置里重新检测", build);

        string startupComponents = Slice(code, "BeginSelfCheckStep(\"components\"", "BeginSelfCheckStep(\"system\"");
        Assert.Contains("RefreshCheckFunctionsCache(out bool checkFuncsComplete)", startupComponents);
        Assert.Contains("CheckFeatureKindOf(name)", startupComponents);
        Assert.Contains("CheckFeatureKind.Optional", startupComponents);
        Assert.Contains("missingRequired", startupComponents);
        Assert.Contains("missingOptional", startupComponents);
        Assert.Contains("SetSelfCheckStepState(\"components\"", startupComponents);
        Assert.DoesNotContain("checkFuncs.All(f => f.ok)", startupComponents);

        string report = Slice(code, "private string BuildSelfCheckReport(bool enginesOk)",
            "private static (string name, bool present)[] EngineHealth()");
        Assert.Contains("FormatFeatureLine(name, okk, CheckFeatureKindOf(name))", report);
        Assert.Contains("FormatEngineLine(name, present, EngineKindOf(name))", report);
        Assert.Contains("功能自检（必需 / 可替代 / 选装）", report);
        Assert.Contains("引擎 / 模型（必需 / 可替代 / 选装）", report);
    }

    [Fact]
    public void Display_vram_and_weak_device_come_from_measured_evidence_not_fallback_4gb()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string build = Slice(code, "private System.Collections.Generic.IReadOnlyList<AlhPro.Core.DeviceCheckLine> BuildDeviceCheckLines(bool gpuChecking = false)",
            "private static UIElement CreateDeviceCheckRow(");
        Assert.Contains("SafeRender.MeasuredVramGB", build);
        Assert.Contains("SafeRender.IsWeakDeviceForDisplay", build);
        Assert.DoesNotContain("SafeRender.TotalVramGB", build);
        Assert.DoesNotContain("SafeRender.IsWeakDevice;", build);
        Assert.DoesNotContain("SafeRender.IsWeakDevice)", build);

        string measured = Slice(code, "private static string MeasuredVramGBText(bool includeFree)",
            "private static string DeviceComboEmptyText");
        Assert.Contains("SafeRender.MeasuredVramGB", measured);
        Assert.Contains("暂未识别（未实测）", measured);
        Assert.DoesNotContain("TotalVramGB", measured);
        Assert.DoesNotContain("4.0", measured);

        string report = Slice(code, "private string BuildSelfCheckReport(bool enginesOk)",
            "private static (string name, bool present)[] EngineHealth()");
        Assert.Contains("MeasuredVramGBText(true)", report);
        Assert.DoesNotContain("SafeRender.TotalVramGB", report);
        string settings = Slice(code, "private async Task ExportDiagnosticPackageAsync(",
            "private void Settings_Click");
        Assert.Contains("显存 {MeasuredVramGBText(false)}", settings);
        Assert.DoesNotContain("显存 {SafeRender.TotalVramGB", settings);
    }

    [Fact]
    public void Settings_summary_uses_cached_component_scan_and_manual_recheck_forces_rescan()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        Assert.Contains("private readonly object _checkFunctionsCacheLock = new();", code);
        Assert.Contains("private (string name, bool ok)[]? _checkFunctionsCache;", code);
        Assert.Contains("private long _checkFunctionsCacheVersion;", code);
        Assert.Contains("private (string name, bool ok)[] GetCheckFunctionsCached(out bool complete)", code);
        Assert.Contains("private (string name, bool ok)[] RefreshCheckFunctionsCache(out bool complete)", code);
        Assert.Contains("private void InvalidateCheckFunctionsCache()", code);

        string build = Slice(code,
            "private System.Collections.Generic.IReadOnlyList<AlhPro.Core.DeviceCheckLine> BuildDeviceCheckLines(bool gpuChecking = false)",
            "private static UIElement CreateDeviceCheckRow(");
        Assert.Contains("GetCheckFunctionsCached(out funcsComplete)", build);
        Assert.DoesNotContain("CheckFunctionsCore(", build);

        string pop = Slice(code, "private void PopulateSelfCheckReport(bool enginesOk)",
            "private static bool GpuNameMatches");
        Assert.Contains("GetCheckFunctionsCached(out bool funcsComplete)", pop);
        Assert.DoesNotContain("CheckFunctionsCore(", pop);

        string report = Slice(code, "private string BuildSelfCheckReport(bool enginesOk)",
            "private static (string name, bool present)[] EngineHealth()");
        Assert.Contains("GetCheckFunctionsCached(out bool funcsComplete)", report);
        Assert.DoesNotContain("CheckFunctionsCore(", report);

        string start = Slice(code, "private Task StartDeviceRecheckHostFlow()",
            "private async Task RunDeviceRecheckHostAsync(long generation)");
        Assert.Contains("InvalidateCheckFunctionsCache();", start);
        string run = Slice(code, "private async Task RunDeviceRecheckHostAsync(long generation)",
            "private enum CheckFeatureKind");
        Assert.Contains("RefreshCheckFunctionsCache(out _)", run);
        Assert.True(run.IndexOf("await recheckTask.ConfigureAwait(false);", StringComparison.Ordinal)
                    < run.IndexOf("RefreshCheckFunctionsCache(out _)", StringComparison.Ordinal),
            "手动重新检测须在复查完成后强制重扫，不能沿用旧缓存");
        Assert.True(run.IndexOf("RefreshCheckFunctionsCache(out _)", StringComparison.Ordinal)
                    < run.IndexOf("BuildSelfCheckReport(enginesOk)", StringComparison.Ordinal),
            "组件快照必须先刷新再生成保存报告");
        string cached = Slice(code, "private (string name, bool ok)[] GetCheckFunctionsCached(out bool complete)",
            "private static (System.Collections.Generic.List<(int Id, string? Name, string Label)> Items, int RecommendedId) BuildGpuChoices()");
        Assert.Contains("if (_checkFunctionsCache is { } cached)", cached);
        Assert.Contains("complete = _checkFunctionsCacheComplete;", cached);
        string getCached = Slice(cached, "private (string name, bool ok)[] GetCheckFunctionsCached(out bool complete)",
            "private (string name, bool ok)[] RefreshCheckFunctionsCache(out bool complete)");
        Assert.Contains("if (_checkFunctionsCache is { } cached)", getCached);
        Assert.Contains("if (version == _checkFunctionsCacheVersion && _checkFunctionsCache is null)", getCached);
        Assert.Contains("var funcs = CheckFunctionsCore(out complete);", getCached);
        Assert.DoesNotContain("RefreshCheckFunctionsCacheLocked", cached);
        string refresh = Slice(cached, "private (string name, bool ok)[] RefreshCheckFunctionsCache(out bool complete)",
            "private void InvalidateCheckFunctionsCache()");
        Assert.Contains("version = _checkFunctionsCacheVersion;", refresh);
        Assert.Contains("var funcs = CheckFunctionsCore(out complete);", refresh);
        Assert.Contains("if (version == _checkFunctionsCacheVersion)", refresh);
        string invalidate = Slice(code, "private void InvalidateCheckFunctionsCache()",
            "private static (System.Collections.Generic.List<(int Id, string? Name, string Label)> Items, int RecommendedId) BuildGpuChoices()");
        Assert.Contains("_checkFunctionsCacheVersion++;", invalidate);
        Assert.Contains("_checkFunctionsCache = null;", invalidate);
        // 扫描必须在锁外：文件扫描调用不能出现在任何缓存锁块内。
        var lockBodies = LockBodies(cached, "_checkFunctionsCacheLock").ToList();
        Assert.NotEmpty(lockBodies);
        Assert.All(lockBodies, body =>
        {
            Assert.DoesNotContain("CheckFunctionsCore", body);
            Assert.DoesNotContain("Detect()", body);
        });
        Assert.Contains("var funcs = CheckFunctionsCore(out complete);", getCached);
        Assert.Contains("var funcs = CheckFunctionsCore(out complete);", refresh);
        Assert.True(getCached.IndexOf("version = _checkFunctionsCacheVersion;", StringComparison.Ordinal)
                    < getCached.IndexOf("var funcs = CheckFunctionsCore(out complete);", StringComparison.Ordinal));
        Assert.True(getCached.IndexOf("var funcs = CheckFunctionsCore(out complete);", StringComparison.Ordinal)
                    < getCached.IndexOf("if (version == _checkFunctionsCacheVersion && _checkFunctionsCache is null)", StringComparison.Ordinal));
        Assert.True(refresh.IndexOf("version = _checkFunctionsCacheVersion;", StringComparison.Ordinal)
                    < refresh.IndexOf("var funcs = CheckFunctionsCore(out complete);", StringComparison.Ordinal));
        Assert.True(refresh.IndexOf("var funcs = CheckFunctionsCore(out complete);", StringComparison.Ordinal)
                    < refresh.IndexOf("if (version == _checkFunctionsCacheVersion)", StringComparison.Ordinal));
    }

    [Fact]
    public void Plain_summary_and_hints_fit_short_copy_budget()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        const string settingsHint = "排查问题可导出诊断包(zip)，重新检测只查显卡与组件，不探测视频硬编码。";
        const string selfCheckHint = "看不懂参数没关系：点「确定」后可在设置里导出诊断包发给作者。";
        Assert.Contains(settingsHint, code);
        Assert.Contains(selfCheckHint, code);
        Assert.DoesNotContain("需要排查时点「导出诊断包(zip)」发给作者即可", code);
        Assert.DoesNotContain("需要排查时点下方「确定」", code);
        Assert.True(settingsHint.Length <= 40, $"设置页提示过长({settingsHint.Length})");
        Assert.True(selfCheckHint.Length <= 40, $"自检提示过长({selfCheckHint.Length})");
    }

    [Fact]
    public void Vulkan_report_uses_measured_vram_and_never_display_fallback_4gb()
    {
        string vk = CodeOnly(ReadRepoFile("ImgUpscalerUI", "VulkanCheck.cs"));
        string report = Slice(vk, "private static string BuildReport(", "private static void Cache()");
        Assert.Contains("SafeRender.MeasuredVramGB", report);
        Assert.Contains("显存:未实测", report);
        Assert.DoesNotContain("SafeRender.TotalVramGB", report);
        Assert.DoesNotContain("显存:未知", report);
    }

    [Fact]
    public void Optional_waifu2x_is_not_required_by_engine_check_or_upscale_error_copy()
    {
        string engine = CodeOnly(ReadRepoFile("ImgUpscalerUI", "EngineService.cs"));
        string check = Slice(engine, "public static bool CheckEngines(out string missing)",
            "public static bool CheckCutoutModel(out string missing)");
        Assert.DoesNotContain("FindWaifu2x", check);
        Assert.DoesNotContain("waifu2x 引擎", check);
        Assert.Contains("if (FindRealESRGAN() is null) list.Add(\"Real-ESRGAN 引擎\");", check);
        Assert.Contains("if (VideoService.FfmpegPath is null) list.Add(\"ffmpeg\");", check);
        Assert.Contains("if (VideoService.RifePath is null) list.Add(\"RIFE 补帧引擎\");", check);
        Assert.Contains("if (FindRealCugan() is null) list.Add(\"Real-CUGAN 引擎\");", check);

        string up = ReadRepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        int at = up.IndexOf("未找到Real-ESRGAN 引擎(engines 目录缺失)", StringComparison.Ordinal);
        Assert.True(at > 0, "找不到 Real-ESRGAN 缺失提示");
        string line = up.Substring(at, up.IndexOf('\n', at) - at);
        Assert.Contains("realesrgan", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("waifu2x", line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Upscale_view_drops_stale_waifu2x_upscale_copy()
    {
        string up = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs"));
        Assert.Contains("Real-CUGAN(动漫)", up);
        Assert.DoesNotContain("waifu2x(动漫)", up);
        Assert.DoesNotContain("建议改用 waifu2x", up);

        int at = up.IndexOf("Log(\"⚠ 自检:老引擎不兼容且无稳定版", StringComparison.Ordinal);
        Assert.True(at > 0, "找不到旧引擎回退日志");
        int q1 = up.IndexOf('"', at);
        int q2 = up.IndexOf('"', q1 + 1);
        Assert.True(q1 > at && q2 > q1, "无法提取旧引擎回退提示");
        string message = up.Substring(q1 + 1, q2 - q1 - 1);
        Assert.Contains("回退旧引擎", message);
        Assert.DoesNotContain("waifu2x", message, StringComparison.OrdinalIgnoreCase);
        Assert.True(message.Length <= 40, $"回退提示过长({message.Length}):{message}");
    }

    // ───────────────────────── 启动自检：版本确认/编码器进度/小窗可达 ─────────────────────────

    [Fact]
    public void Startup_self_check_uses_confirmed_display_version_and_keeps_background_retry()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string gate = Slice(code, "string selfCheckVersion = UpdateChecker.CurrentVersion;", "var selfCheckTask = Task.Run");
        Assert.Contains("AppSettings.SelfCheckDisplayVersion", gate);
        Assert.Contains("needSelfCheckOverlay", gate);
        Assert.Contains("needFullProbe", gate);
        Assert.Contains("if (needSelfCheckOverlay) ShowSelfCheckOverlay();", gate);
        Assert.Contains("if (needSelfCheckOverlay) await FinishSelfCheckOverlayAsync(ok);", code);
        Assert.Contains("else await MaybeShowUpdateSurveyAsync();", code);
        Assert.Contains("if (VulkanCheck.Devices.Count == 0) VulkanCheck.ReProbe(); else VulkanCheck.RunOnce();", code);
        Assert.Contains("if (needFullProbe || !curValid || curIgpu)", code);
        Assert.Contains("int selfBest = await EngineService.FindBestWorkingGpuAsync();", code);

        string ok = Slice(code, "private void SelfCheckOk_Click", "private async Task MaybeShowUpdateSurveyAsync");
        Assert.Contains("AppSettings.SelfCheckDisplayVersion = UpdateChecker.CurrentVersion;", ok);
        Assert.DoesNotContain("VulkanCheckDone", ok);
        Assert.DoesNotContain("VulkanGpuOk", ok);
        Assert.DoesNotContain("VulkanReportVersion", ok);
        Assert.DoesNotContain("VulkanReport", ok);
        Assert.DoesNotContain("SelfCheckDisplayVersion = Vulkan", ok);
    }

    [Fact]
    public void Startup_encoder_step_ticks_only_available_and_never_probes_hardware_encoder()
    {
        string code = CodeOnly(ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        string reader = Slice(code, "private static AlhPro.Core.DeviceEncoderState ReadHardwareEncoderState()",
            "private void ApplyEncoderSelfCheckStep");
        Assert.Contains("VideoService.GetHardwareEncoderState()", reader);
        string enc = Slice(code, "private void ApplyEncoderSelfCheckStep", "private void FailPendingSelfCheckSteps()");
        Assert.Contains("case AlhPro.Core.DeviceEncoderState.Available:", enc);
        Assert.Contains("case AlhPro.Core.DeviceEncoderState.Checking:", enc);
        Assert.Contains("case AlhPro.Core.DeviceEncoderState.Unavailable:", enc);
        Assert.Contains("case AlhPro.Core.DeviceEncoderState.Failed:", enc);
        Assert.Equal(1, Count(enc, "SetSelfCheckStepState(\"encoder\", \"✓\""));
        Assert.Contains("SetSelfCheckStepState(\"encoder\", \"✓\", \"（硬件编码可用）\", AlhPro.Core.DeviceCheckTone.Good)", enc);
        Assert.Contains("SetSelfCheckStepState(\"encoder\", \"◌\", \"（检测中）\", AlhPro.Core.DeviceCheckTone.Neutral)", enc);
        Assert.Contains("SetSelfCheckStepState(\"encoder\", \"○\", \"（待测：首次导出视频时自动检测）\", AlhPro.Core.DeviceCheckTone.Neutral)", enc);
        Assert.Contains("SetSelfCheckStepState(\"encoder\", \"—\", \"（本次未检测到，可开启 CPU 软编）\", AlhPro.Core.DeviceCheckTone.Warning)", enc);
        Assert.Contains("SetSelfCheckStepState(\"encoder\", \"✗\", \"（检测失败，请重启软件后再试）\", AlhPro.Core.DeviceCheckTone.Error)", enc);
        Assert.Contains("ApplyEncoderSelfCheckStep(ReadHardwareEncoderState());", code);
        Assert.DoesNotContain("GetHardwareEncoderState() != AlhPro.Core.DeviceEncoderState.Failed", code);
        Assert.DoesNotContain("EnsureHwProbe", code);
        Assert.DoesNotContain("TryProbeEncoder", code);
        Assert.DoesNotContain("RecoverHwEncoder", code);
    }

    [Fact]
    public void Self_check_overlay_scrolls_so_ok_button_is_reachable_on_small_windows()
    {
        string xaml = ReadRepoFile("ImgUpscalerUI", "Views", "MainPage.xaml");
        var doc = XDocument.Parse(xaml);
        XName name = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name";
        var overlay = doc.Descendants().Single(e => (string?)e.Attribute(name) == "SelfCheckOverlay");
        var ok = doc.Descendants().Single(e => (string?)e.Attribute(name) == "SelfCheckOkBtn");
        var scrolls = ok.Ancestors().OfType<XElement>()
            .Where(e => e.Name.LocalName == "ScrollViewer").ToList();
        Assert.NotEmpty(scrolls);
        var outer = scrolls.Last();
        Assert.NotEqual("SelfCheckScroll", (string?)outer.Attribute(name));
        Assert.Equal("Auto", (string?)outer.Attribute("VerticalScrollBarVisibility"));
        Assert.Contains(outer, overlay.Descendants());
        Assert.DoesNotContain("MaxHeight=\"560\"", overlay.ToString(SaveOptions.DisableFormatting));
        Assert.Equal("SelfCheckScroll", (string?)doc.Descendants()
            .Single(e => (string?)e.Attribute(name) == "SelfCheckScroll").Attribute(name));
    }

    // ───────────────────────── 工具 ─────────────────────────

    private static int Count(string source, string needle)
    {
        int n = 0, at = 0;
        while ((at = source.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    private static string Slice(string source, string start, string end)
    {
        int a = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, "找不到起点:" + start);
        int b = source.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        Assert.True(b > a, $"在 {start} 后找不到终点:{end}");
        return source[a..b];
    }

    /// <summary>取出源码中每个 lock (expr) { ... } 的块体，用于断言锁内只做短暂读写、不跑文件扫描。</summary>
    private static IEnumerable<string> LockBodies(string source, string lockExpression)
    {
        string marker = "lock (" + lockExpression + ")";
        int at = 0;
        while ((at = source.IndexOf(marker, at, StringComparison.Ordinal)) >= 0)
        {
            int open = source.IndexOf('{', at + marker.Length);
            if (open < 0) yield break;
            int depth = 0, end = open;
            for (; end < source.Length; end++)
            {
                if (source[end] == '{') depth++;
                else if (source[end] == '}')
                {
                    depth--;
                    if (depth == 0) break;
                }
            }
            if (end >= source.Length) yield break;
            yield return source[open..(end + 1)];
            at = end + 1;
        }
    }

    /// <summary>剥掉 // 行注释（逐字符扫引号：字符串里的 // 不算注释），与仓库既有源码契约测试同口径。</summary>
    private static string CodeOnly(string src)
    {
        var sb = new StringBuilder(src.Length);
        foreach (var line in src.Split('\n'))
        {
            bool inStr = false, inChar = false;
            int cut = line.Length;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inStr)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (inChar)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '\'') inChar = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == '\'') { inChar = true; continue; }
                if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') { cut = i; break; }
            }
            sb.Append(line[..cut]).Append('\n');
        }
        return sb.ToString();
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }
}
