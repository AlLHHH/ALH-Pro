using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ALHPro.Views;

/// <summary>全页现代卡片式设置视图：分为「常规 / 设备与性能 / 缓存与排查」三个分区。
/// 设备重检宿主与弹窗调度留在 MainPage，本视图仅负责呈现与安全触发保存。</summary>
public sealed partial class SettingsView : UserControl
{
    private readonly MainPage _host;
    private bool _suppressEvents = true;
    private bool _isUnloaded;
    private string _activeTab = "general";
    private readonly Action _hostRecheckListener;

    // 滑杆拖动防抖保存（停手 450ms 后写盘，切离/关窗强制落盘）
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _safeRenderSaveTimer;
    private bool _safeRenderSavePending;

    internal SettingsView(MainPage host)
    {
        _host = host;
        InitializeComponent();
        _hostRecheckListener = OnHostRecheckStateChanged;
        Loaded += SettingsView_Loaded;
        Unloaded += SettingsView_Unloaded;
        SelectTab("general");
        RefreshFromHost();
    }

    private void SettingsView_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        _host.RegisterSettingsRecheckListener(_hostRecheckListener);
        RefreshFromHost();
    }

    private void SettingsView_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        FlushSafeRenderSave();
        _host.UnregisterSettingsRecheckListener(_hostRecheckListener);
    }

    /// <summary>离开设置页或关闭窗口时调用，确保防抖队列中的参数落盘。</summary>
    internal void OnNavigatedFrom()
    {
        FlushSafeRenderSave();
    }

    internal void FlushPendingSave()
    {
        FlushSafeRenderSave();
    }

    internal void RefreshFromHost()
    {
        _suppressEvents = true;
        try
        {
            StartupPageCombo.SelectedIndex = Math.Clamp(_host.StartupPage + 1, 0, 4);
            AutoRemoveToggle.IsOn = AppSettings.AutoRemoveDone;
            HideProToggle.IsOn = AppSettings.HideProFeatures;
            HideUpdateToggle.IsOn = AppSettings.HideUpdatePopup;
            HideAdsToggle.IsOn = _host.IsAdHiddenNow;
            AllowCpuEncodeToggle.IsOn = AppSettings.AllowCpuVideoEncode;

            SafeModeCombo.SelectedIndex = SafeRender.Mode == 1 ? 1 : 0;
            int maxVram = Math.Min(24, Math.Max(2, (int)Math.Round(SafeRender.TotalVramGB)));
            VramSlider.Maximum = maxVram;
            VramSlider.Value = SafeRender.VramCapGB > 0
                ? Math.Clamp(SafeRender.VramCapGB, 1, maxVram)
                : Math.Min(8, maxVram);

            int maxRam = Math.Min(64, Math.Max(4, (int)Math.Round(SafeRender.TotalRamGB)));
            RamSlider.Maximum = maxRam;
            RamSlider.Value = SafeRender.RamCapGB > 0
                ? Math.Clamp(SafeRender.RamCapGB, 2, maxRam)
                : Math.Min(16, maxRam);

            CpuCapSlider.Value = Math.Clamp(SafeRender.CpuCapPct, 50, 95);
            CpuLevelCombo.SelectedIndex = SafeRender.CpuLevel > 0 ? Math.Clamp(SafeRender.CpuLevel - 1, 0, 2) : 1;

            LowPriToggle.IsOn = SafeRender.LowPriorityEnabled;
            RestToggle.IsOn = SafeRender.RestEnabled;
            RestIntervalCombo.SelectedIndex = SafeRender.RestIntervalMin >= 45 ? 1 : 0;
            RestDurationCombo.SelectedIndex = SafeRender.RestDurationMin switch { 10 => 0, 30 => 2, _ => 1 };

            bool hasNvidia = GpuInfo.GetActiveAdapterNames().Any(n => n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            TempWallToggle.IsOn = SafeRender.TempWallEnabled;
            TempWallToggle.IsEnabled = hasNvidia;
            TempWallDescText.Text = hasNvidia
                ? "N 卡温度超过 85°C 自动暂停，降到 70°C 恢复"
                : "未检测到 NVIDIA 显卡，暂不支持读取 GPU 温度";

            ElevatedRowPanel.Visibility = DeElevate.IsElevated() ? Visibility.Visible : Visibility.Collapsed;
            SyncSafeRenderUi();
            RefreshTempUi();
            RefreshLogSummary();
            ApplyRecheckUiState();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("设置页刷新失败: " + ex.Message);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    // ==================== 顶部 3 分区 Tab 切换 ====================
    private void TabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab })
            SelectTab(tab);
    }

    private void SelectTab(string tab)
    {
        _activeTab = tab;
        GeneralTabPanel.Visibility = tab == "general" ? Visibility.Visible : Visibility.Collapsed;
        PerfTabPanel.Visibility = tab == "perf" ? Visibility.Visible : Visibility.Collapsed;
        CacheTabPanel.Visibility = tab == "cache" ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabStyle(TabGeneralBtn, tab == "general");
        ApplyTabStyle(TabPerfBtn, tab == "perf");
        ApplyTabStyle(TabCacheBtn, tab == "cache");

        if (tab == "cache")
        {
            RefreshTempUi();
            RefreshLogSummary();
            RefreshTechnicalDetails();
        }
    }

    private static void ApplyTabStyle(Button btn, bool active)
    {
        if (active)
        {
            btn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(46, 78, 131, 235));
            btn.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(110, 78, 131, 235));
            btn.Foreground = (Brush)Application.Current.Resources["AppTextBrush"];
        }
        else
        {
            btn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            btn.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            btn.Foreground = (Brush)Application.Current.Resources["AppSubTextBrush"];
        }
    }

    // ==================== Tab 1: 常规 ====================
    private void StartupPageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        int page = StartupPageCombo.SelectedIndex - 1;
        _host.SetStartupPage(page);
    }

    private void AutoRemoveToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = AutoRemoveToggle.IsOn;
        AppSettings.AutoRemoveDone = on;
        AppSettings.Save();
        AppLogger.Info(on ? "已开启「完成后从列表移除」(等 3 秒)" : "已关闭「完成后从列表移除」");
    }

    private void HideProToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        AppSettings.HideProFeatures = HideProToggle.IsOn;
        AppSettings.Save();
        _host.RefreshAllProVisibility();
    }

    private void HideUpdateToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = HideUpdateToggle.IsOn;
        AppSettings.HideUpdatePopup = on;
        if (on)
        {
            AppSettings.PendingUpdateTag = "";
            AppSettings.Save();
            _host.CollapseUpdateBarIfHidden();
            AppLogger.Info("已开启「不再提示更新」(更新提示条立即隐藏且不再显示)");
        }
        else
        {
            AppSettings.Save();
            AppLogger.Info("已关闭「不再提示更新」(恢复更新提示条提醒)");
        }
    }

    private void HideAdsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _host.SetHideAdsThisRun(HideAdsToggle.IsOn);
    }

    // ==================== Tab 2: 设备与性能 ====================
    private void RenderDeviceSummary(bool checkingOverride = false)
    {
        try
        {
            DeviceSummaryPanel.Children.Clear();
            var lines = _host.BuildDeviceCheckLines(checkingOverride);
            foreach (var line in lines)
                DeviceSummaryPanel.Children.Add(MainPage.CreateDeviceCheckRow(line));
        }
        catch
        {
            DeviceSummaryPanel.Children.Clear();
            DeviceSummaryPanel.Children.Add(MainPage.CreateDeviceCheckRow(new AlhPro.Core.DeviceCheckLine(
                "设备检查", "暂时无法读取检测结果，请点「重新检测」或导出诊断包发给作者。", AlhPro.Core.DeviceCheckTone.Neutral)));
        }
    }

    private void RefreshTechnicalDetails()
    {
        try { ReportText.Text = _host.ComposeDeviceCheckTechnicalText(); }
        catch { ReportText.Text = "尚无检测报告。点「重新检测」后查看，或导出诊断包发给作者。"; }
    }

    private void ReloadGpuChoices(bool checking)
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            GpuCombo.Items.Clear();
            GpuNoticeText.Visibility = Visibility.Collapsed;
            GpuNoticeText.Text = "";
            if (checking)
            {
                GpuCombo.Items.Add(new ComboBoxItem { Content = "检测中…" });
                GpuCombo.SelectedIndex = 0;
                GpuCombo.IsEnabled = false;
                return;
            }
            var state = _host.CaptureDeviceRecheckState();
            var (choices, recommendedId) = MainPage.BuildGpuChoices();
            if (choices.Count == 0)
            {
                GpuCombo.Items.Add(new ComboBoxItem { Content = _host.DeviceComboEmptyText(state) });
                GpuCombo.SelectedIndex = 0;
                GpuCombo.IsEnabled = false;
                return;
            }
            int currentId = AppSettings.GpuIndex;
            foreach (var choice in choices)
            {
                string label = choice.Label;
                if (choice.Id == recommendedId) label += "（推荐）";
                GpuCombo.Items.Add(new ComboBoxItem
                {
                    Content = label,
                    Tag = new MainPage.GpuChoiceItem(choice.Id, choice.Name, choice.Label),
                });
            }
            int sel = choices.FindIndex(c => c.Id == currentId);
            bool unmatched = sel < 0;
            if (unmatched)
            {
                sel = choices.FindIndex(c => c.Id == recommendedId);
                GpuNoticeText.Text = $"当前设置 GPU {currentId} 未匹配当前设备表，已改为推荐设备{(sel >= 0 ? "：" + choices[sel].Label : "")}";
                GpuNoticeText.Visibility = Visibility.Visible;
            }
            if (sel < 0 && choices.Count > 0) sel = 0;
            if (sel >= 0)
            {
                GpuCombo.SelectedIndex = sel;
                if (unmatched)
                {
                    var chosen = choices[sel];
                    AppSettings.GpuIndex = chosen.Id;
                    AppSettings.GpuName = chosen.Name ?? "";
                    try { AppSettings.Save(); } catch { }
                    AppLogger.Info($"计算设备设置未匹配当前设备表(旧编号 {currentId}),已同步为界面选择 GPU {chosen.Id}({chosen.Name ?? "未知名称"})");
                }
            }
            GpuCombo.IsEnabled = true;
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    private void GpuCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (GpuCombo.SelectedItem is ComboBoxItem { Tag: MainPage.GpuChoiceItem chosen })
        {
            AppSettings.GpuIndex = chosen.Id;
            AppSettings.GpuName = chosen.Name ?? "";
            AppSettings.Save();
            AppLogger.Info($"计算设备已设为:{(string.IsNullOrWhiteSpace(chosen.Name) ? $"GPU {chosen.Id}" : chosen.Name)}");
            RenderDeviceSummary();
        }
    }

    private void ApplyRecheckUiState()
    {
        var state = _host.CaptureDeviceRecheckState();
        bool running = state.Running;
        try
        {
            RecheckBtn.IsEnabled = !running;
            RecheckBtn.Content = running ? "检测中…" : "重新检测";
            ReloadGpuChoices(running);
            RenderDeviceSummary(running);
            RefreshTechnicalDetails();
        }
        catch (Exception ex)
        {
            try { RecheckBtn.IsEnabled = !running; } catch { }
            AppLogger.Warn("重新检测界面刷新失败: " + ex.Message);
        }
    }

    private void OnHostRecheckStateChanged()
    {
        if (_isUnloaded) return;
        try { ApplyRecheckUiState(); }
        catch (Exception ex)
        {
            try { RecheckBtn.IsEnabled = true; RecheckBtn.Content = "重新检测"; } catch { }
            AppLogger.Warn("重新检测界面回调失败: " + ex.Message);
        }
    }

    private void RecheckBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isUnloaded) return;
        try
        {
            _host.StartDeviceRecheckHostFlow();
            ApplyRecheckUiState();
        }
        catch (Exception ex)
        {
            try { RecheckBtn.IsEnabled = true; RecheckBtn.Content = "重新检测"; } catch { }
            AppLogger.Warn("重新检测显卡与组件启动失败: " + ex.Message);
        }
    }

    private void AllowCpuEncodeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = AllowCpuEncodeToggle.IsOn;
        AppSettings.AllowCpuVideoEncode = on;
        AlhPro.Core.CpuFallbackPolicy.SetCpuFallbackAllowed(on);
        AppSettings.Save();
        AppLogger.Info(on
            ? "已开启「无硬件编码器时允许 CPU 软编导出（较慢）」(无可用硬编时回退 libx264/libx265)"
            : "已关闭「无硬件编码器时允许 CPU 软编导出（较慢）」(恢复视频不落 CPU 默认策略)");
        RenderDeviceSummary();
    }

    private void SyncSafeRenderUi()
    {
        if (SafeModeCombo is null || ManualLimitPanel is null || VramSlider is null || RamSlider is null ||
            CpuCapSlider is null || VramValText is null || RamValText is null || CpuCapValText is null ||
            RestToggle is null || RestDetailRow is null || TempWallToggle is null) return;
        bool manual = SafeModeCombo.SelectedIndex == 1;
        ManualLimitPanel.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        VramValText.Text = $"{VramSlider.Value:0} GB";
        RamValText.Text = $"{RamSlider.Value:0} GB";
        CpuCapSlider.IsEnabled = manual;
        CpuCapSlider.Opacity = manual ? 1.0 : 0.5;
        CpuCapValText.Text = $"{SafeRender.GetEffectiveCpuCapPct():0}%";

        bool restOn = RestToggle.IsOn;
        RestDetailRow.Visibility = restOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveSafeRenderNow()
    {
        _safeRenderSavePending = false;
        try { _safeRenderSaveTimer?.Stop(); } catch { }
        SafeRender.Save();
        AppLogger.Info($"安全渲染设置已保存:模式={(SafeRender.Mode == 0 ? "自动" : "自定义")}," +
            $"显存上限 {SafeRender.EffectiveVramGB:0.#} GB,内存上限 {SafeRender.EffectiveRamGB:0.#} GB," +
            $"CPU {SafeRender.EffectiveCpuLevel},休息={(SafeRender.RestEnabled ? $"{SafeRender.RestIntervalMin:0}分钟/{SafeRender.RestDurationMin}分钟" : "关")}," +
            $"温度墙={(SafeRender.TempWallEnabled ? "开" : "关")},后台流畅优先={(SafeRender.LowPriorityEnabled ? "开" : "关")}");
    }

    private void ScheduleSafeRenderSave()
    {
        _safeRenderSavePending = true;
        try
        {
            if (_safeRenderSaveTimer is null)
            {
                _safeRenderSaveTimer = DispatcherQueue.CreateTimer();
                _safeRenderSaveTimer.Interval = TimeSpan.FromMilliseconds(450);
                _safeRenderSaveTimer.IsRepeating = false;
                _safeRenderSaveTimer.Tick += (_, _) =>
                {
                    if (!_safeRenderSavePending) return;
                    try { SaveSafeRenderNow(); }
                    catch (Exception ex) { AppLogger.Warn("安全渲染设置延迟保存失败: " + ex.Message); }
                };
            }
            _safeRenderSaveTimer.Stop();
            _safeRenderSaveTimer.Start();
        }
        catch
        {
            try { SaveSafeRenderNow(); } catch { }
        }
    }

    private void FlushSafeRenderSave()
    {
        if (!_safeRenderSavePending) return;
        try { SaveSafeRenderNow(); }
        catch (Exception ex) { AppLogger.Warn("安全渲染设置收尾保存失败: " + ex.Message); }
    }

    private void ApplySafeRender(bool debounceSave = false)
    {
        if (SafeModeCombo is null || ManualLimitPanel is null || VramSlider is null || RamSlider is null ||
            CpuCapSlider is null || VramValText is null || RamValText is null || CpuCapValText is null ||
            RestToggle is null || RestDetailRow is null || TempWallToggle is null) return;
        SafeRender.Mode = SafeModeCombo.SelectedIndex == 1 ? 1 : 0;
        SafeRender.RestEnabled = RestToggle.IsOn;
        SafeRender.TempWallEnabled = TempWallToggle.IsOn;
        if (SafeRender.Mode == 1)
        {
            SafeRender.VramCapGB = (int)Math.Round(VramSlider.Value);
            SafeRender.RamCapGB = (int)Math.Round(RamSlider.Value);
            SafeRender.CpuLevel = Math.Clamp(CpuLevelCombo.SelectedIndex + 1, 1, 3);
        }
        else
        {
            SafeRender.CpuLevel = 0;
        }
        SyncSafeRenderUi();
        if (debounceSave) ScheduleSafeRenderSave();
        else SaveSafeRenderNow();
    }

    private void SafeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        ApplySafeRender();
    }

    private void VramSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents || SafeRender.Mode != 1) return;
        ApplySafeRender(debounceSave: true);
    }

    private void RamSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents || SafeRender.Mode != 1) return;
        ApplySafeRender(debounceSave: true);
    }

    private void VramResetBtn_Click(object sender, RoutedEventArgs e)
    {
        VramSlider.Value = Math.Clamp((int)Math.Round(SafeRender.TotalVramGB * 0.75), VramSlider.Minimum, VramSlider.Maximum);
        ApplySafeRender();
    }

    private void RamResetBtn_Click(object sender, RoutedEventArgs e)
    {
        RamSlider.Value = Math.Clamp((int)Math.Round(SafeRender.TotalRamGB * 0.75), RamSlider.Minimum, RamSlider.Maximum);
        ApplySafeRender();
    }

    private void CpuCapSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents || CpuCapSlider is null || CpuCapValText is null) return;
        SafeRender.CpuCapPct = Math.Clamp(CpuCapSlider.Value, 50, 95);
        ScheduleSafeRenderSave();
        CpuCapValText.Text = $"{SafeRender.GetEffectiveCpuCapPct():0}%";
    }

    private void CpuLevelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || SafeRender.Mode != 1) return;
        ApplySafeRender();
    }

    private void LowPriToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        SafeRender.LowPriorityEnabled = LowPriToggle.IsOn;
        SafeRender.Save();
    }

    private void RestToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        ApplySafeRender();
    }

    private void RestIntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (RestIntervalCombo.SelectedItem is ComboBoxItem { Tag: string raw }
            && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double m))
        {
            SafeRender.RestIntervalMin = m;
            SafeRender.Save();
        }
    }

    private void RestDurationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (RestDurationCombo.SelectedItem is ComboBoxItem { Tag: string raw } && int.TryParse(raw, out int m))
        {
            SafeRender.RestDurationMin = m;
            SafeRender.Save();
        }
    }

    private void TempWallToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        ApplySafeRender();
    }

    // ==================== Tab 3: 缓存与排查 ====================
    private void RefreshTempUi()
    {
        bool custom = !string.IsNullOrWhiteSpace(AppSettings.TempDir);
        TempPathText.Text = custom
            ? AppSettings.TempDir
            : "自动（剩余空间最大盘）· " + EngineService.TempRoot;
        TempAutoBtn.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
    }

    private static (AlhPro.Core.CustomTempRoot.Verdict Verdict, string Full, string Suggested) InspectTempDir(string dir)
    {
        string full = dir.TrimEnd('\\', '/');
        try { full = Path.GetFullPath(full).TrimEnd('\\', '/'); } catch { }
        bool exists = Directory.Exists(full);
        string? root = null;
        try { root = Path.GetPathRoot(full)?.TrimEnd('\\', '/'); } catch { }
        bool isDriveRoot = !string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
        bool hasMarker = false, isEmpty = false;
        if (exists && !isDriveRoot)
        {
            try { hasMarker = File.Exists(Path.Combine(full, AlhPro.Core.CustomTempRoot.MarkerFileName)); } catch { }
            if (!hasMarker)
            {
                try { isEmpty = !Directory.EnumerateFileSystemEntries(full).Any(); } catch { isEmpty = false; }
            }
        }
        return (AlhPro.Core.CustomTempRoot.Check(exists, isDriveRoot, isEmpty, hasMarker),
                full, Path.Combine(full, AlhPro.Core.CustomTempRoot.SuggestedSubDirName));
    }

    private static void AcceptTempDir(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var marker = Path.Combine(dir, AlhPro.Core.CustomTempRoot.MarkerFileName);
            if (!File.Exists(marker))
                File.WriteAllText(marker, AlhPro.Core.CustomTempRoot.MarkerContent, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) { AppLogger.Warn($"⚠ 临时目录标记文件没写成(不影响使用):{ex.Message}"); }
        AppSettings.TempDir = dir;
        AppSettings.Save();
    }

    private async Task RejectTempDirAsync(AlhPro.Core.CustomTempRoot.Verdict v)
    {
        var dlg = new ContentDialog
        {
            Title = "这个位置不能当临时目录",
            Content = new TextBlock
            {
                Text = AlhPro.Core.CustomTempRoot.Describe(v) + "\n\n临时文件位置没有改动。",
                TextWrapping = TextWrapping.Wrap,
            },
            CloseButtonText = "好的",
            XamlRoot = this.XamlRoot,
        };
        await ALHPro.SafeDialog.ShowAsync(dlg, "临时目录选择");
    }

    private async void TempPickBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            var (verdict, full, suggested) = InspectTempDir(folder.Path);
            if (verdict == AlhPro.Core.CustomTempRoot.Verdict.Ok)
            {
                AcceptTempDir(full);
                RefreshTempUi();
                AppLogger.Info($"临时文件目录已设为: {full}");
                return;
            }
            if (verdict == AlhPro.Core.CustomTempRoot.Verdict.NotEmpty)
            {
                var dlg = new ContentDialog
                {
                    Title = "这个文件夹不是空的",
                    Content = new TextBlock
                    {
                        Text = "临时文件会直接写在这里、清理残留时也会扫这里，所以只能选空文件夹。\n\n"
                             + "要在这里新建一个专用子文件夹来用吗？\n" + suggested,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    PrimaryButtonText = "新建并改用这里",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                };
                var (shown, r) = await ALHPro.SafeDialog.TryShowAsync(dlg, "临时目录选择");
                if (!shown)
                {
                    AppLogger.Warn($"⚠ 临时目录没换成:{full} 里已经有别的文件,而询问框没能弹出来(设置保持不变)");
                    return;
                }
                if (r != ContentDialogResult.Primary)
                {
                    AppLogger.Info($"临时目录没换(用户取消):{full} 里已经有别的文件");
                    return;
                }
                try { Directory.CreateDirectory(suggested); } catch { }
                var (v2, full2, _) = InspectTempDir(suggested);
                if (v2 == AlhPro.Core.CustomTempRoot.Verdict.Ok)
                {
                    AcceptTempDir(full2);
                    RefreshTempUi();
                    AppLogger.Info($"临时文件目录已设为: {full2}(在原文件夹里新建的专用子目录)");
                }
                else
                {
                    AppLogger.Warn($"⚠ 临时目录没换成:{AlhPro.Core.CustomTempRoot.Describe(v2)}");
                    await RejectTempDirAsync(v2);
                }
                return;
            }
            AppLogger.Warn($"⚠ 临时目录没换成:{AlhPro.Core.CustomTempRoot.Describe(verdict)}");
            await RejectTempDirAsync(verdict);
        }
        catch (Exception ex) { AppLogger.Info("选择临时目录失败: " + ex.Message); }
    }

    private void TempAutoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AppSettings.TempDir)) return;
        AppSettings.TempDir = "";
        AppSettings.Save();
        RefreshTempUi();
        AppLogger.Info("临时文件目录已恢复自动(剩余空间最大的盘)");
    }

    private static (int dirs, int files, long bytes, bool skipped) RunCleanupOffUi()
    {
        var (dirs, files, bytes, skipped) = App.CleanupTempDirs();
        return (dirs, files, bytes, skipped);
    }

    private async void TempCleanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!TempCleanBtn.IsEnabled) return;
        TempCleanBtn.IsEnabled = false;
        TempCleanBtn.Content = "正在清理…";
        try
        {
            var (dirs, files, bytes, skipped) = await Task.Run(RunCleanupOffUi);
            string liveNote = (App.LastKeptLiveDirs > 0 || App.LastKeptLiveFiles > 0)
                ? $"\n另外 {App.LastKeptLiveDirs} 个临时目录、{App.LastKeptLiveFiles} 个临时文件最近还在写，这次没清 —— 它们可能是另一个窗口或 ALH Pro Max 正在跑的任务。"
                : "";
            AppLogger.Info(skipped
                ? "清理临时文件残留:已整轮跳过(有处理任务在跑,不删正在使用的临时文件/临时目录)"
                : $"已清理临时文件残留:目录 {dirs} 个、文件 {files} 个,释放 {bytes / 1048576.0:0.#} MB"
                  + (App.LastKeptLiveDirs > 0 || App.LastKeptLiveFiles > 0
                      ? $";保留 {App.LastKeptLiveDirs} 个最近还在写的临时目录 / {App.LastKeptLiveFiles} 个文件" : ""));
            var dlg = new ContentDialog
            {
                Title = skipped ? "已跳过清理" : "清理完成",
                Content = new TextBlock
                {
                    Text = skipped
                        ? "当前有任务正在处理，已跳过这次清理。\n任务结束后再点一次「清理残留」即可。"
                        : $"已清理：目录 {dirs} 个 · 文件 {files} 个，释放 {bytes / 1048576.0:0.#} MB\n当前临时位置：{(string.IsNullOrWhiteSpace(AppSettings.TempDir) ? "自动" : AppSettings.TempDir)}" + liveNote,
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "好的",
                XamlRoot = this.XamlRoot,
            };
            await ALHPro.SafeDialog.ShowAsync(dlg, "清理结果");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("立即清理残留失败: " + ex.Message);
            try
            {
                var failDlg = new ContentDialog
                {
                    Title = "清理失败",
                    Content = new TextBlock
                    {
                        Text = "清理临时文件残留时出错：" + MainPage.BriefErrorText(ex) + "\n\n请稍后重试。",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    CloseButtonText = "好的",
                    XamlRoot = this.XamlRoot,
                };
                await ALHPro.SafeDialog.ShowAsync(failDlg, "清理失败");
            }
            catch { }
        }
        finally
        {
            try { TempCleanBtn.IsEnabled = true; TempCleanBtn.Content = "清理残留"; } catch { }
        }
    }

    private void RefreshLogSummary()
    {
        try
        {
            double sizeMb = AppLogger.CurrentSize / 1048576.0;
            LogSummaryText.Text = $"自动滚动清理旧日志 · 当前占用 {sizeMb:0.0} MB";
        }
        catch
        {
            LogSummaryText.Text = "自动滚动清理旧日志";
        }
    }

    private void OpenLogBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppLogger.LogFile)
            { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenLogDirBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.OpenInExplorer();
    }

    private void OpenEngDirBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = EngineService.EnginesDir;
            if (Directory.Exists(dir))
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            else
                AppLogger.Warn("未找到引擎目录: " + dir);
        }
        catch { }
    }

    private void CleanLogBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.Cleanup();
        AppLogger.Info("手动清理日志");
        RefreshLogSummary();
    }

    private void FixDropBtn_Click(object sender, RoutedEventArgs e)
    {
        FixDropBtn.IsEnabled = false;
        FixDropBtn.Content = "正在重启…";
        if (DeElevate.TryRelaunchAsMediumIntegrity())
        {
            Application.Current.Exit();
            return;
        }
        FixDropBtn.IsEnabled = true;
        FixDropBtn.Content = "以普通权限重启";
        TechPanel.Visibility = Visibility.Visible;
        TechToggleBtn.Content = "▾ 收起技术详情";
        ReportText.Text = "这台电脑没能自动降到普通权限。拖放请改用页面上的「添加视频 / 添加图片」按钮，或在资源管理器复制文件后按 Ctrl+V。\n\n"
            + _host.ComposeDeviceCheckTechnicalText();
    }

    private void TechToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        bool open = TechPanel.Visibility != Visibility.Visible;
        TechPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        TechToggleBtn.Content = open ? "▾ 收起技术详情" : "▸ 查看技术详情";
        if (open) RefreshTechnicalDetails();
    }
}
