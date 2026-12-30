using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using SolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ALHPro.Views;

public sealed partial class CutoutView : UserControl
{
    internal void RefreshProVisibility()
    {
        ProFeatureGate.RefreshCombo(ModelCombo);
    }

    private bool _running;
    private bool _suppressEvents = true;   // 构造期(XAML 解析 + 赋默认值 + LoadSettings)抑制 SaveSettings,防止默认值覆盖用户设置;
                                           // 必须"字段初始值就是 true":InitializeComponent() 解析 XAML 时 AutoThresholdCheck 的
                                           // IsChecked="True" 就会触发 Checked→OnParamsChanged→SaveSettings,那一刻若还是 false,
                                           // 默认值(含 Remember=false、OutDir="")会立刻覆盖用户的 cutout-settings.json,
                                           // 紧接着 LoadSettings() 读到的就是这份默认值 → 用户的参数永远恢复不了。
                                           // 故只在 LoadSettings() 返回后才置 false(见构造器),而不是在 XAML 里删 IsChecked="True"。
    private string? _customOutDir;
    private CancellationTokenSource? _cts;
    private int _gpuCount;
    private int _lastFreeModelIdx = 0;      // 上一次选中的免费抠图模型下标(0..4):误点专业版项时回滚到这里
    private bool _restoringFreeModel;       // 防重入:回滚 ModelCombo 时不再触发保存/刷新/弹窗

    // ---- 暂停/恢复:暂停后停在下一张之前,可删除"未处理"的项目 ----
    private bool _paused;
    private TaskCompletionSource<bool>? _resumeTcs;
    private ImageItem[]? _runItems;   // 本次任务的快照(删除列表项不影响遍历)

    // 更新顶部文件信息提示(添加/清空图片后)
    private void UpdateFileInfo()
    {
        var n = ToolGrid.Items.Count;
        FileInfo.Text = n == 0 ? "未添加图片"
            : n == 1 ? $"{ToolGrid.Items[0].Name} · 1 张"
            : $"{n} 张图片";
    }

    /// <summary>
    /// 【2026-11-16】窗口级拖放转过来用的入口:抠图页以前完全不接拖放,
    /// 把图拖到这一页等于什么都没发生。这里只负责收下,预览/参数/开始处理仍走页面原有逻辑。
    /// </summary>
    public Task AcceptDroppedFilesAsync(string[] paths) => ToolGrid.AddImagesAsync(paths);

    public CutoutView()
    {
        this.InitializeComponent();
        // 把专业版 U²-Net 人像收进模型下拉:追加在 5 个免费模型(索引 0..4)之后,
        // 走统一金标/标签工厂(ProFeatureGate.CreateProComboItem),不参与免费模型索引读写。
        ModelCombo.Items.Add(ProFeatureGate.CreateProComboItem(
            "U²-Net 人像",
            "cutout-u2net-portrait",
            "U²-Net 人像\n效果：面向人像主体提取，发丝与轮廓更自然。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
        ToolGrid.Items.CollectionChanged += (_, _) =>
        {
            UpdateRunState();
            UpdateFileInfo();
            // 暂停中删除未处理项目 → 进度条立即按剩余数量更新
            if (_running && _paused && _runItems != null)
                RefreshProgressBar(_runItems, "已暂停 · 可删除未处理的项目");
        };
        ToolGrid.ItemDoubleTapped += ToolGrid_ItemDoubleTapped;
        // 计算设备:统一在「设置」里选择(AppSettings.GpuIndex),页面不再显示下拉
        _gpuCount = GpuInfo.EngineDeviceCount;
        // 【修复"记住上次"永久失效的根因】抑制保存从字段初始值就是 true(见字段声明):
        // InitializeComponent() 解析期就会触发事件回调,赋默认值的这几行也必须仍然被抑制。
        // 参数默认值(在 InitializeComponent 之后设置,避免 XAML 解析期事件)
        FgSlider.Value = 128;
        BgSlider.Value = 64;
        FeatherSlider.Value = 0;
        EdgeSlider.Value = 0;
        // 默认模型按【key】选(不写死下标:XAML 里的 SelectedIndex="0" 只是占位,
        // 数组顺序一变默认就漂到别的模型上)。已存过偏好的用户在 LoadSettings() 里覆盖它。
        ModelCombo.SelectedIndex = CutoutService.DefaultModelIndex;
        LoadSettings();
        _suppressEvents = false;   // 恢复完成,此后用户改动才允许写盘
        UpdateOptions();
        UpdateRunState();
        // 「抠图前降噪」未勾选 → 降噪强度下拉与标签禁用并置灰(与超分页照片模式联动一致)
        void SetPreDenoiseLevelEnabled(bool on)
        {
            PreDenoiseLevelCombo.IsEnabled = on;
            PreDenoiseLevelCombo.Opacity = on ? 1.0 : 0.5;
            if (PreDenoiseLevelLabel != null)
                PreDenoiseLevelLabel.Opacity = on ? 0.7 : 0.35;
            // 强度行随「抠图前降噪」勾选状态折叠/展开(纯视觉,不改 CutoutSettings 字段)
            if (PreDenoiseLevelRow != null)
                PreDenoiseLevelRow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
        PreDenoiseCheck.Checked += (_, _) => SetPreDenoiseLevelEnabled(true);
        PreDenoiseCheck.Unchecked += (_, _) => SetPreDenoiseLevelEnabled(false);
        SetPreDenoiseLevelEnabled(PreDenoiseCheck.IsChecked == true);
        if (ModelMissingText != null)
            ModelMissingText.Text = $"安装包已内置全部免费抠图模型，如文件缺失或被安全软件误删，请重新运行 {CurrentSetupFileName()} 覆盖安装修复（不会丢失设置与输出文件）";
        UpdateModelMissingBar();
    }

    /// <summary>按当前程序集版本生成完整安装包文件名，避免硬编码旧版本号。</summary>
    private static string CurrentSetupFileName()
    {
        var v = typeof(CutoutView).Assembly.GetName().Version;
        int major = v?.Major ?? 1;
        int minor = v?.Minor ?? 5;
        int build = v?.Build is >= 0 ? v.Build : 0;
        return $"ALHPro_v{major}.{minor}.{build}_Setup.exe";
    }

    /// <summary>模型缺失提示条:当前选中的模型文件不存在时显示(含解决办法),存在时隐藏。</summary>
    private void UpdateModelMissingBar()
    {
        try
        {
            var key = CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)].Key;
            var m = CutoutService.GetModel(key);
            bool missing = EngineService.FindCutoutModel(m.FileName) == null;
            ModelMissingBar.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            if (missing)
                ModelMissingText.Text = $"未找到「{m.Label}」({m.FileName}) — 安装包已内置全部免费抠图模型，如文件缺失或被安全软件误删，请重新运行 {CurrentSetupFileName()} 覆盖安装修复(不会丢失设置与输出文件);也可换用其它已安装的模型";
        }
        catch
        {
            ModelMissingBar.Visibility = Visibility.Collapsed;
        }
    }

    // 参数滑条变化 → 刷新数值显示;记住开启时同步保存;蒙版预览显示中则自动刷新
    private void Params_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressEvents && sender is Microsoft.UI.Xaml.Controls.CheckBox cb)
        {
            bool on = cb.IsChecked == true;
            string? name = null;
            if (ReferenceEquals(cb, PreDenoiseCheck)) name = "抠图前降噪";
            else if (ReferenceEquals(cb, PreUpscaleCheck)) name = "抠图前超分 2x";
            else if (ReferenceEquals(cb, AutoThresholdCheck)) name = "自适应阈值";
            if (name != null) AppLogger.UserAction($"抠图:{(on ? "开启" : "关闭")}「{name}」");
        }
        OnParamsChanged();
    }

    // 事件参数类型各异,XBF 反射连接要求精确签名,分别提供专用处理器:
    private void ParamsSlider_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        => OnParamsChanged();

    private void ParamsCombo_Changed(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (!_suppressEvents && ReferenceEquals(sender, PreDenoiseLevelCombo))
            AppLogger.UserAction($"抠图:切换预处理降噪强度 → {(PreDenoiseLevelCombo.SelectedItem as ComboBoxItem)?.Content}");
        OnParamsChanged();
    }

    private async void ModelCombo_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (ModelCombo == null || _restoringFreeModel) return;
        var selected = ModelCombo.SelectedItem;
        // 专业版金标项(U²-Net 人像):立刻回滚到上一个免费索引,不写设置、不改引擎状态,只弹专业版引导
        if (ProFeatureGate.IsProItem(selected) || ProFeatureGate.IsProTag((selected as ComboBoxItem)?.Tag))
        {
            int fallback = Math.Clamp(_lastFreeModelIdx, 0, CutoutService.Models.Length - 1);
            _restoringFreeModel = true;
            try { ModelCombo.SelectedIndex = fallback; }
            finally { _restoringFreeModel = false; }
            try
            {
                string proName = ProFeatureGate.ExtractProDisplayName(selected, "U²-Net 人像");
                AppLogger.UserAction($"抠图:点击专业版模型「{proName}」");
                await ProFeatureGate.ShowProDialogAsync(this.XamlRoot, "U²-Net 人像抠图模型",
                    "专业版提供 U²-Net 人像专用抠图模型，适合人像主体提取。");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("打开专业版提示失败(U²-Net 人像抠图模型): " + ex.Message);
            }
            return;
        }
        // 免费范围 0..4 之外(未选中/越界):非构造加载期一律钳回上一个有效免费索引
        int idx = ModelCombo.SelectedIndex;
        if (idx < 0 || idx >= CutoutService.Models.Length)
        {
            if (_suppressEvents) return;
            _restoringFreeModel = true;
            try { ModelCombo.SelectedIndex = Math.Clamp(_lastFreeModelIdx, 0, CutoutService.Models.Length - 1); }
            finally { _restoringFreeModel = false; }
            return;
        }
        _lastFreeModelIdx = idx;
        if (_suppressEvents) return;
        AppLogger.UserAction($"抠图:选择抠图模型 → {(selected as ComboBoxItem)?.Content}");
        OnParamsChanged();
    }

    private void OnParamsChanged()
    {
        if (FgVal == null) return;   // XAML 解析期事件保护
        UpdateOptions();
        SaveSettings();   // 始终保存(与超分/视频页一致;恢复与否由 Load 侧按 Remember 决定)
        RefreshMaskDelayed();   // 调整参数 → AI 主体预览自动更新
        UpdateModelMissingBar();   // 模型下拉切换后刷新缺失提示
    }

    private void UpdateOptions()
    {
        if (FgVal == null) return;   // XAML 解析期事件保护
        if (FgSlider != null) FgVal.Text = ((int)FgSlider.Value).ToString();
        if (BgSlider != null && BgVal != null) BgVal.Text = ((int)BgSlider.Value).ToString();
        if (FeatherSlider != null && FeatherVal != null) FeatherVal.Text = ((int)FeatherSlider.Value).ToString();
        if (EdgeSlider != null && EdgeVal != null) EdgeVal.Text = ((int)EdgeSlider.Value).ToString();
        if (MorphSlider != null && MorphVal != null) MorphVal.Text = ((int)MorphSlider.Value).ToString();
        // 自适应阈值勾选时:手动阈值始终可见但禁用并置灰(自动定界接管);取消勾选后恢复可手动调整
        bool autoThr = AutoThresholdCheck != null && AutoThresholdCheck.IsChecked == true;
        if (ManualThresholdPanel != null)
            ManualThresholdPanel.Visibility = Visibility.Visible;
        double thrOpacity = autoThr ? 0.45 : 1.0;
        if (FgSlider != null) { FgSlider.IsEnabled = !autoThr; FgSlider.Opacity = thrOpacity; }
        if (BgSlider != null) { BgSlider.IsEnabled = !autoThr; BgSlider.Opacity = thrOpacity; }
        if (ResetFgBtn != null) { ResetFgBtn.IsEnabled = !autoThr; ResetFgBtn.Opacity = thrOpacity; }
        if (ResetBgBtn != null) { ResetBgBtn.IsEnabled = !autoThr; ResetBgBtn.Opacity = thrOpacity; }
        if (FgLabel != null) FgLabel.Opacity = thrOpacity;
        if (BgLabel != null) BgLabel.Opacity = thrOpacity;
        if (FgVal != null) FgVal.Opacity = thrOpacity;
        if (BgVal != null) BgVal.Opacity = thrOpacity;
    }

    // 当前计算设备(全局设置):-1 = CPU;≥0 = GPU 编号。
    private int CurrentGpuId
    {
        // 【H1 · 2026-09-13 自检修】这里原来自己写了一份"编号是否在设备表里"的解析 —— 图片页/抠图页/本页各一份,
        // 三份彼此重复。现已删掉:判定只保留唯一权威入口 EngineService.ResolveEngineGpu,它内部调已单测的
        // AlhPro.Core.DeviceRouting.ResolveEngineDevice(含"编号不在表→换表内设备、绝不落 CPU"与
        // "撞号到核显且表里另有独显→换最佳独显")。三份重复解析正是"选独显却跑核显"反复出现的成因:
        // 各改一半就会分叉,而分叉时没有任何测试能发现 —— 上一版公告说的"统一到 DeviceRouting"就是这么落空的。
        get => EngineService.ResolveEngineGpu(AppSettings.GpuIndex);
    }

    // 抠图推理设备:【强制 CPU】——图片抠图用 GPU(DirectML)会占满显卡,导致整个电脑卡顿(实测);
    // 宁慢勿卡,此功能不使用 GPU(引擎自动降级链也不走 GPU)。
    private const int CutoutGpuId = -1;

    // 重置为当前模型的最优参数预设
    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「重置参数」");
        var m = CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)];
        FgSlider.Value = m.FgPreset;
        BgSlider.Value = m.BgPreset;
        FeatherSlider.Value = m.FeatherPreset;
        EdgeSlider.Value = m.EdgePreset;
        MorphSlider.Value = m.MorphPreset;
        UpdateOptions();
        SaveSettings();
        Log($"已重置参数:模型={m.Label},前景={m.FgPreset},背景={m.BgPreset},羽化={m.FeatherPreset},增强={m.EdgePreset},边缘清理={m.MorphPreset}");
    }

    // 各滑条单独重置
    private void ResetFgBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AutoThresholdCheck?.IsChecked == true) return;
        var m = CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)];
        FgSlider.Value = m.FgPreset;
        UpdateOptions();
        SaveSettings();
    }

    private void ResetBgBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AutoThresholdCheck?.IsChecked == true) return;
        var m = CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)];
        BgSlider.Value = m.BgPreset;
        UpdateOptions();
        SaveSettings();
    }

    private void ResetFeatherBtn_Click(object sender, RoutedEventArgs e)
    {
        FeatherSlider.Value = 0;
        UpdateOptions();
        SaveSettings();
    }

    private void ResetEdgeBtn_Click(object sender, RoutedEventArgs e)
    {
        EdgeSlider.Value = 0;
        UpdateOptions();
        SaveSettings();
    }

    private void ResetMorphBtn_Click(object sender, RoutedEventArgs e)
    {
        var m = CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)];
        MorphSlider.Value = m.MorphPreset;
        UpdateOptions();
        SaveSettings();
    }

    private void Remember_Changed(object sender, RoutedEventArgs e) => SaveSettings();

    // ---------- 参数记忆 ----------
    private sealed class CutoutSettings
    {
        public int SettingsVersion { get; set; } = 0;
        public bool Remember { get; set; }
        public bool SelectedOnly { get; set; }
        public int Model { get; set; }
        public string ModelKey { get; set; } = "";
        public int Gpu { get; set; }
        public int Fg { get; set; }
        public int Bg { get; set; }
        public int Feather { get; set; }
        public int Edge { get; set; }
        public int Morph { get; set; }
        public bool AutoThreshold { get; set; }
        public bool PreDenoise { get; set; }
        public int PreDenoiseLevel { get; set; } = 1;
        public bool PreUpscale { get; set; }
        public int Tolerance { get; set; } = 20;   // 兼容旧文件(已删功能,不再读写)
        public int Spread { get; set; } = 180;     // 兼容旧文件(已删功能,不再读写)
        public string OutDir { get; set; } = "";
    }

    private static string SettingsFile => ParaPaths.SettingsFile("cutout-settings.json");

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return;
            var d = AlhPro.Core.LocalJson.Read<CutoutSettings>(SettingsFile, why => AppLogger.Warn("Cutout 设置损坏，尝试读取上次备份: " + why));
            if (d is null) return;
            RememberCheck.IsChecked = d.Remember;
            if (!d.Remember) return;
            SelectedOnlyCheck.IsChecked = d.SelectedOnly;
            // 优先按稳定 ModelKey 定位；仅当旧存档缺少 ModelKey 且版本 < 2 时，
            // 只把明确属于旧 6 项表的索引 5(u2netp) 迁移为 4，绝不对 3/4 无条件左移（避免把现行 3/4 免费模型改错）。
            int resolvedModel = -1;
            if (!string.IsNullOrWhiteSpace(d.ModelKey))
            {
                resolvedModel = Array.FindIndex(CutoutService.Models,
                    m => string.Equals(m.Key, d.ModelKey, StringComparison.Ordinal));
            }
            if (resolvedModel < 0)
            {
                int modelBefore = d.Model;
                if (string.IsNullOrWhiteSpace(d.ModelKey) && d.SettingsVersion < 2 && d.Model == 5)
                    d.Model = 4;
                if (d.Model != modelBefore)
                    AppLogger.Info($"[抠图] 旧存档越界模型下标已迁移:{modelBefore} → {d.Model}(现行列表:{string.Join(" / ", System.Linq.Enumerable.Select(CutoutService.Models, m => m.Key))})");
                if (d.Model is >= 0 && d.Model < CutoutService.Models.Length)
                    resolvedModel = d.Model;
            }
            if (resolvedModel >= 0)
            {
                _lastFreeModelIdx = resolvedModel;
                ModelCombo.SelectedIndex = resolvedModel;
            }
            else
            {
                ModelCombo.SelectedIndex = Math.Clamp(_lastFreeModelIdx, 0, CutoutService.Models.Length - 1);
            }
            // 计算设备已在全局设置(AppSettings),页面不再恢复旧 Gpu 值
            if (d.Fg is >= 0 and <= 255) FgSlider.Value = d.Fg;
            if (d.Bg is >= 0 and <= 255) BgSlider.Value = d.Bg;
            if (d.Feather is >= 0 and <= 20) FeatherSlider.Value = d.Feather;
            if (d.Edge is >= 0 and <= 100) EdgeSlider.Value = d.Edge;
            if (d.Morph is >= 0 and <= 100) MorphSlider.Value = d.Morph;
            AutoThresholdCheck.IsChecked = d.AutoThreshold;
            PreDenoiseCheck.IsChecked = d.PreDenoise;
            if (d.PreDenoiseLevel is >= 0 and <= 2) PreDenoiseLevelCombo.SelectedIndex = d.PreDenoiseLevel;
            PreUpscaleCheck.IsChecked = d.PreUpscale;
            // 输出目录恢复(此前只存不读 → 记忆双重丢失,已修)
            // 移动盘离线时也显示已保存的路径，执行时再检查。
            if (!string.IsNullOrWhiteSpace(d.OutDir))
            {
                OutDirBox.Text = d.OutDir;
                _customOutDir = d.OutDir;
            }
        }
        catch { /* 读取失败用默认值 */ }
        finally { UpdateOptions(); }   // 恢复设置后立即同步手动阈值的启用/置灰态
    }

    private void SaveSettings()
    {
        if (_suppressEvents) return;   // 【修复】构造器/加载期间抑制保存,防止默认值覆盖用户设置
        try
        {
            int modelIdx = Math.Clamp(_lastFreeModelIdx, 0, CutoutService.Models.Length - 1);
            var d = new CutoutSettings
            {
                SettingsVersion = 2,
                Remember = RememberCheck.IsChecked == true,
                SelectedOnly = SelectedOnlyCheck.IsChecked == true,
                Model = modelIdx,
                ModelKey = CutoutService.Models[modelIdx].Key,
                Fg = (int)FgSlider.Value,
                Bg = (int)BgSlider.Value,
                Feather = (int)FeatherSlider.Value,
                Edge = (int)EdgeSlider.Value,
                Morph = (int)MorphSlider.Value,
                AutoThreshold = AutoThresholdCheck.IsChecked == true,
                PreDenoise = PreDenoiseCheck.IsChecked == true,
                PreDenoiseLevel = PreDenoiseLevelCombo.SelectedIndex,
                PreUpscale = PreUpscaleCheck.IsChecked == true,
                OutDir = _customOutDir ?? "",
            };
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            AppSettings.WriteAtomic(SettingsFile, System.Text.Json.JsonSerializer.Serialize(d), flushToDisk: false);
        }
        catch (Exception ex) { AppLogger.Warn("CutoutView 保存上次参数失败: " + ex.Message); }
    }

    private void UpdateRunState()
    {
        RunBtn.IsEnabled = ToolGrid.Items.Count > 0 && !_running;
        PauseBtn.IsEnabled = _running && !_paused;
        ResumeBtn.IsEnabled = _running && _paused;
        UpdatePauseButtonVisual();
    }

    // 当前要突出的操作高亮蓝:运行中未暂停→「暂停」蓝;已暂停→「恢复」蓝
    private void UpdatePauseButtonVisual()
    {
        var accent = Application.Current.Resources.TryGetValue("AccentButtonStyle", out var s) && s is Style st ? st : null;
        if (_paused)
        {
            ResumeBtn.Style = accent;
            PauseBtn.Style = null;
        }
        else
        {
            PauseBtn.Style = accent;
            ResumeBtn.Style = null;
        }
    }

    // 暂停:处理完当前张后停在下一张之前;暂停期间可删除未处理的项目
    private void PauseBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「暂停」");
        if (!_running || _paused) return;
        _paused = true;
        _resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ToolGrid.IsPaused = true;   // 解锁列表「删除」(只删未处理项)
        VideoService.SuspendActiveProcess();   // 冻结当前处理进程:随点随停,零丢失
        TaskStatus.Text = "已暂停(进程已冻结,可点「恢复」继续)";
        Log("⏸ 已暂停:已冻结当前处理进程,点「恢复」从原处继续");
        UpdateRunState();
    }

    // 恢复:立即放行(解冻进程 + 放行等待的循环)
    private void ResumeBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「恢复」");
        if (!_running || !_paused) return;
        _paused = false;
        VideoService.ResumeActiveProcess();   // 解冻:从冻结点继续,不重算
        _resumeTcs?.TrySetResult(true);
        _resumeTcs = null;
        ToolGrid.IsPaused = false;
        TaskStatus.Text = "继续处理...";
        Log("▶ 已恢复,继续处理");
        UpdateRunState();
    }

    // ---------- 单击仅选中;双击打开大图预览 ----------
    private void ToolGrid_SelectionChanged(System.Collections.Generic.IReadOnlyList<ImageItem> items)
    {
        // 单击/框选只改变选中状态,预览由双击打开
    }

    // ---------- 预览:原图 / AI 主体蒙版 / 框选主体 / 智能涂抹 ----------
    private ImageItem? _previewItem;
    private bool _maskPreviewShown;      // 当前显示的是蒙版图

    // 主体标记持久化(按图片路径):框选 + 涂抹



    // 按住查看原图:隐藏框选/涂抹标记;若正在显示 AI 蒙版,临时切回原图,松开恢复。
    // 支持两个入口:预览图本身 或 「按住查看原图」按钮(共用同一逻辑)
    private bool _peeking;
    private bool _peekWasMask;   // 按住时是否正处于 AI 蒙版显示(松开需恢复蒙版)
    private BitmapImage? _lastSourceImage;   // 进入预览时的原图源(按住查看原图时判断/恢复用)
    private Microsoft.UI.Xaml.Media.ImageSource? _peekPrevSource;   // 按住前的实际显示源(松开精确恢复,防"松手变黑白")
    private void PeekStart()
    {
        if (_peeking) return;
        _peeking = true;
        _peekWasMask = _maskPreviewShown;
        _peekPrevSource = PreviewImage.Source;
        var item = _previewItem;
        if (item == null) return;
        bool isRawOriginal = _lastSourceImage != null && ReferenceEquals(PreviewImage.Source, _lastSourceImage);
        if (_maskPreviewShown || !isRawOriginal)
        {
            try { PreviewImage.Source = new BitmapImage(new Uri(item.Path)); } catch { }
        }
    }

    private void PeekEnd()
    {
        if (!_peeking) return;
        _peeking = false;
        // 精确恢复按住前的显示源(可能是彩色预览/蒙版/原图)——原先无脑恢复蒙版,
        // 若按住前显示的是"彩色预览"(ComposeColorPreviewAsync 生成),松手会变黑白蒙版(用户反馈 问题)
        var prev = _peekPrevSource;
        _peekPrevSource = null;
        if (prev != null)
        {
            try { PreviewImage.Source = prev; } catch { }
        }
        else if (_peekWasMask && _maskPreviewShown)
        {
            var maskPath = _lastMaskPath;
            if (!string.IsNullOrEmpty(maskPath) && File.Exists(maskPath))
            {
                try { PreviewImage.Source = new BitmapImage(new Uri(maskPath)); } catch { }
            }
        }
    }

    // 「按住查看原图」按钮:按住隐藏框选/涂抹标记(或 AI 蒙版临时切回原图),松开恢复。
    // 捕获指针到按钮:按住期间指针被锁定,不会因移出/捕获丢失而误触发"松开"(表现为按住一闪即恢复)。
    private void PeekBtn_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        try { (sender as Microsoft.UI.Xaml.UIElement)?.CapturePointer(e.Pointer); } catch { }
        PeekStart();
    }

    private void PeekBtn_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        try { (sender as Microsoft.UI.Xaml.UIElement)?.ReleasePointerCapture(e.Pointer); } catch { }
        PeekEnd();
    }

    // 预览图本身也可按住查看原图(涂抹/框选模式时画布在最上层拦截,天然不冲突)
    private void PreviewImage_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => PeekStart();

    private void PreviewImage_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => PeekEnd();


    // 预览图片尺寸确定后:重置缩放比
    private void PreviewImage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCanvasRects();
    }

    private void ToolGrid_ItemDoubleTapped(ImageItem item)
    {
        try
        {
            _previewItem = item;
            _maskPreviewShown = false;
            _peeking = false;
            PreviewHint.Text = "";
            var rawSrc = new BitmapImage(new Uri(item.Path));
            _lastSourceImage = rawSrc;
            PreviewImage.Source = rawSrc;
            PreviewOverlay.Visibility = Visibility.Visible;
        }
        catch (Exception) { }
    }

    private void PreviewClose_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:关闭预览");
        _previewItem = null;
        PreviewOverlay.Visibility = Visibility.Collapsed;
    }

    // 棋盘格画刷功能已改为"合成进图"方案(ComposeColorPreviewAsync),不再需要布局定位
    /// <summary>合成彩色预览:原图×蒙版(alpha)=彩色主体+透明背景,再叠棋盘格(16px)输出一张完整图。
    /// 棋盘=图片像素本身,位置天然精确;失败返回 false(调用方回退黑白蒙版)。</summary>
    private async Task<bool> ComposeColorPreviewAsync(ImageItem item, string maskPath, string colorPath)
    {
        try
        {
            var ff = VideoService.FfmpegPath;
            if (ff == null || item.PixelWidth <= 0) return false;
            // 1) 生成与原图同尺寸的棋盘格 PNG
            int w = Math.Min(4096, item.PixelWidth), h = Math.Min(4096, item.PixelHeight);
            var chessPath = Path.Combine(EngineService.TempRoot, $"imgup_chess_{Guid.NewGuid():N}.png");
            EngineService.RegisterTempFile(chessPath);
            await Task.Run(() =>
            {
                int s = 16;
                using var bmp = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    var c1 = System.Drawing.Color.FromArgb(255, 205, 205, 205);
                    var c2 = System.Drawing.Color.FromArgb(255, 255, 255, 255);
                    g.Clear(c1);
                    using var b1 = new System.Drawing.SolidBrush(c2);
                    for (int y = 0; y < h; y += s)
                        for (int x = 0; x < w; x += s)
                            if (((x / s) + (y / s)) % 2 == 0)
                                g.FillRectangle(b1, x, y, Math.Min(s, w - x), Math.Min(s, h - y));
                }
                bmp.Save(chessPath, System.Drawing.Imaging.ImageFormat.Png);
            });
            // 2) ffmpeg:原图×蒙版=彩色透明 → 叠在棋盘上 → 输出(一步)
            await Task.Run(() =>
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ff,
                    Arguments = $"-y -v error -i \"{ALHPro.AudioService.FfmpegSafePath(chessPath)}\" -i \"{ALHPro.AudioService.FfmpegSafePath(item.Path)}\" -i \"{ALHPro.AudioService.FfmpegSafePath(maskPath)}\" " +
                        $"-filter_complex \"[1:v][2:v]alphamerge,format=rgba[col];[0:v][col]overlay=format=auto\" " +
                        $"-frames:v 1 \"{ALHPro.AudioService.FfmpegSafePath(colorPath)}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null) { _ = p.StandardError.ReadToEndAsync(); p.WaitForExit(); }
            });
            return File.Exists(colorPath) && new FileInfo(colorPath).Length > 100;
        }
        catch { return false; }
    }

    // AI 主体预览:显示模型识别的黑白蒙版(白=主体);再点恢复原图
    private async void MaskPreview_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「抠图预览」");
        var item = _previewItem;
        if (item == null || _running) return;
        if (_maskPreviewShown)
        {
            // 切回原图
            _maskPreviewShown = false;
            try { PreviewImage.Source = new BitmapImage(new Uri(item.Path)); } catch { }
            PreviewHint.Text = "";
            return;
        }
        await GenerateMaskAsync();
    }

    // 生成主体蒙版(参数调整后自动刷新用);防并发:同一时间只允许一个生成任务
    private bool _maskGenRunning;
    private bool _maskRefreshQueued;   // 生成期间参数又变了:生成完用最新参数再跑一次(调整即预览)
    private string? _lastMaskPath;   // 当前显示的蒙版文件路径(按住查看原图后恢复用)
    private async Task GenerateMaskAsync()
    {
        var item = _previewItem;
        if (item == null || _running) return;
        if (_maskGenRunning) { _maskRefreshQueued = true; return; }   // 正在生成:排队,完成后自动补跑
        _maskGenRunning = true;
        try
        {
            var modelKey = CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)].Key;
            var maskPath = Path.Combine(EngineService.TempRoot, $"imgup_mask_{Guid.NewGuid():N}.png");
            EngineService.RegisterTempFile(maskPath);   // 注册:退出时统一清理,防 temp 累积
            _lastMaskPath = maskPath;
            MaskPreviewBtn.IsEnabled = false;
            MaskPreviewBtn.Content = "预览处理中…";
            PreviewHint.Text = "预览处理中…";
            await CutoutService.PreviewMaskAsync(item.Path, maskPath, modelKey,
                (int)FgSlider.Value, (int)BgSlider.Value, CutoutGpuId,
                null, null, null, null, null, 0, null, 0,
                (int)FeatherSlider.Value, (int)EdgeSlider.Value,
                (int)MorphSlider.Value, AutoThresholdCheck.IsChecked == true);
            // 彩色预览:原图×蒙版(主体彩、背景透明)+ 棋盘格直接合成进图(棋盘=图片像素,绝不偏位)
            var colorPath = Path.Combine(EngineService.TempRoot, $"imgup_mask_color_{Guid.NewGuid():N}.png");
            EngineService.RegisterTempFile(colorPath);
            bool colorOk = await ComposeColorPreviewAsync(item, maskPath, colorPath);
            try { PreviewImage.Source = new BitmapImage(new Uri(colorOk ? colorPath : maskPath)); } catch { }
            _maskPreviewShown = true;
            PreviewHint.Text = "再点一次返回原图 · 调整参数自动刷新";
        }
        catch (Exception ex)
        {
            PreviewHint.Text = "预览失败: " + ex.Message;
        }
        finally
        {
            MaskPreviewBtn.IsEnabled = true;
            MaskPreviewBtn.Content = "抠图预览";
            _maskGenRunning = false;
            // 生成期间参数/涂抹/框选又变了 → 用最新状态自动再跑一次(连续调整也始终跟上)
            if (_maskRefreshQueued)
            {
                _maskRefreshQueued = false;
                RefreshMaskDelayed();
            }
        }
    }

    // 参数调整(容差/阈值/羽化/增强)后:若蒙版预览正显示,自动刷新(0.4 秒防抖)
    private DispatcherQueueTimer? _maskRefreshTimer;
    private void RefreshMaskDelayed()
    {
        if (!_maskPreviewShown || _running) return;
        _maskRefreshTimer?.Stop();
        _maskRefreshTimer ??= CreateMaskRefreshTimer();
        _maskRefreshTimer.Start();
    }

    private DispatcherQueueTimer CreateMaskRefreshTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(400);
        t.IsRepeating = false;
        t.Tick += async (_, _) => await GenerateMaskAsync();
        return t;
    }

    // 框选主体模式开关(与智能涂抹互斥,已废弃功能)

    // (框选主体 / 智能涂抹 / 保存标记 功能已移除 2026-08-29;如未来需要请从 git 历史恢复)

    // 记录预览缩放比(图片显示尺寸/原图像素尺寸)。
    private double _scale;
    private void UpdateCanvasRects()
    {
        var item = _previewItem;
        if (item == null || item.PixelWidth <= 0 || PreviewImage.ActualWidth <= 0)
        {
            _scale = 0;
            return;
        }
        _scale = Math.Min(PreviewImage.ActualWidth / item.PixelWidth, PreviewImage.ActualHeight / item.PixelHeight);
    }

    // ---------- 选择 ----------
    public void PickImage() => PickBtn_Click(this, new RoutedEventArgs());
    public void Run() => RunBtn_Click(this, new RoutedEventArgs());

    private async void PickBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「添加图片」");
        // 【2026-12-01 全面自检】async void 里必须有 catch:选择器初始化会抛,
        // 解码超大图也会抛,没人接就直接退进程(图片页早就有,这两处漏了)。
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".tif");
            picker.FileTypeFilter.Add(".tiff");
            picker.FileTypeFilter.Add(".heic");
            picker.FileTypeFilter.Add(".heif");
            picker.FileTypeFilter.Add(".avif");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var files = await picker.PickMultipleFilesAsync();
            if (files != null && files.Count > 0)
            {
                await ToolGrid.AddImagesAsync(files.Select(f => f.Path));
                Log($"添加了 {files.Count} 张图片到列表");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("抠图:添加图片失败", ex);
            Log($"添加失败:{ex.Message.Split('\n')[0]}");
        }
    }

    private async void BrowseOut_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:选择输出文件夹");
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                OutDirBox.Text = folder.Path;
                _customOutDir = folder.Path;
                SaveSettings();   // 选择后立即记住(此前遗失)
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("抠图:选择输出目录失败", ex);
            Log($"选择输出目录失败:{ex.Message.Split('\n')[0]}");
        }
    }

    // 手动编辑输出目录也生效(留空=源图目录)
    private void OutDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var t = OutDirBox.Text.Trim();
        _customOutDir = t.Length > 0 ? t : null;
        SaveSettings();   // 编辑后立即记住(此前遗失)
    }

    /// <summary>输出目录合法性预检:目录路径允许「:」(盘符)与「\」(分隔符),但不允许 " &lt; &gt; | * ? 与控制字符。
    /// 用于在开始处理前拦住会让 Path.Combine/CreateDirectory 抛异常的路径(如从聊天软件粘来的含 * 的路径)。
    /// 返回第一个非法字符,合法则返回 null。</summary>
    internal static char? FindIllegalDirChar(string dir)
    {
        foreach (var c in dir)
        {
            if (c < 32) return c;
            if (c is '"' or '<' or '>' or '|' or '*' or '?') return c;
        }
        return null;
    }

    // ---------- 批量抠图 ----------
    private async void RunBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「开始处理」");
        // 只处理选中的项(勾选后):否则处理全部
        bool onlySelected = SelectedOnlyCheck.IsChecked == true;
        var items = (onlySelected ? ToolGrid.SelectedItems : ToolGrid.Items).ToArray();
        if (onlySelected && items.Length == 0)
        {
            await ShowErrorAsync("请先在右侧选中要处理的图片(可框选多张)");
            return;
        }
        if (items.Length == 0 || _running) return;
        // 模型缺失前置校验:必须在 _running=true 之前——否则 return 会绕过 finally,界面锁死(只能重启)
        var cutModel = CutoutService.GetModel(CutoutService.Models[Math.Clamp(ModelCombo.SelectedIndex, 0, CutoutService.Models.Length - 1)].Key);
        if (EngineService.FindCutoutModel(cutModel.FileName) == null)
        {
            await ShowErrorAsync($"未找到抠图模型「{cutModel.Label}」({cutModel.FileName}) — 安装包已内置全部免费抠图模型，如文件缺失或被安全软件误删，请重新运行 {CurrentSetupFileName()} 覆盖安装修复(不会丢失设置与输出文件);或换用其它已安装的模型");
            return;
        }
        // 预处理(抠图前降噪/超分 2x)固定走 CPU,依赖可选组件 waifu2x:开启时在 _running=true 之前预检,
        // 避免整批跑到预处理才逐张失败(waifu2x 不在 CheckEngines 必检项里,缺失时页面仍可正常抠图)。
        if (PreDenoiseCheck.IsChecked == true || PreUpscaleCheck.IsChecked == true)
        {
            var waifuExe = EngineService.FindWaifu2x();
            if (waifuExe == null)
            {
                await ShowErrorAsync($"已开启「抠图前降噪 / 抠图前超分 2x」预处理，但未找到所需的 waifu2x 引擎(engines\\waifu2x 缺失) — 请关闭预处理，或重新运行 {CurrentSetupFileName()} 完整安装包修复引擎文件");
                return;
            }
            var waifuModelDir = Path.Combine(Path.GetDirectoryName(waifuExe)!, "models-cunet");
            if (!Directory.Exists(waifuModelDir))
            {
                await ShowErrorAsync($"已开启「抠图前降噪 / 抠图前超分 2x」预处理，但缺少 waifu2x 模型 models-cunet — 请关闭预处理，或重新运行 {CurrentSetupFileName()} 完整安装包修复模型文件");
                return;
            }
        }
        // 输出目录:多张时创建子文件夹(WebP 转码件优先用原始目录,避免落到应用私有目录)
        // 【修复 进程退出+永久长时间无响应】目录创建/路径拼接原先在 _running=true 之后、且在 try 之外:
        // 用户手填的路径含非法字符或盘满/只读时,Path.Combine/Directory.CreateDirectory 抛异常,
        // 异常从 async void 逃逸 → 进程进程退出;即便不崩,_running 已 true 而 finally 在更内侧的 try 里
        // → 列表锁死、RunBtn 永久灰(只能重启)。与超分页 UpscaleView 的正确写法保持一致:
        // 全部移到 _running=true 之前,失败给出可行动提示后直接 return。
        var firstSrc = items[0].OriginalPath.Length > 0 ? items[0].OriginalPath : items[0].Path;
        string outDir;
        try
        {
            var customDir = _customOutDir;
            if (!string.IsNullOrWhiteSpace(customDir))
            {
                // 手填的输出目录先做非法字符校验,给出"哪个字符不合法"的可行动提示(而不是让它抛 ArgumentException)
                var bad = FindIllegalDirChar(customDir);
                if (bad != null)
                    throw new ArgumentException($"路径里含 Windows 不允许的字符「{bad}」({customDir})");
            }
            var baseDir = customDir ?? Path.GetDirectoryName(firstSrc);
            if (string.IsNullOrWhiteSpace(baseDir))
                throw new ArgumentException("无法确定输出目录(源图所在目录为空),请在「输出」里手动选择一个文件夹");
            outDir = items.Length >= 2
                ? Path.Combine(baseDir, $"抠图输出_{DateTime.Now:yyyyMMdd_HHmmss}")
                : baseDir;
            Directory.CreateDirectory(outDir);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync($"无法创建输出目录,请在「输出」里重新选择/修改输出文件夹(或留空用源图目录):{ex.Message}");
            return;
        }
        _running = true;
        _paused = false;
        _resumeTcs = null;
        _runItems = items;
        var taskStart = DateTime.Now;   // 任务耗时统计
        foreach (var it in items) { it.Progress = 0; it.StatusText = ""; }   // 重跑时清掉上次状态
        RunBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        PauseBtn.IsEnabled = true;
        ResumeBtn.IsEnabled = false;
        UpdatePauseButtonVisual();   // 运行中未暂停:暂停按钮高亮蓝
        ToolGrid.IsProcessing = true;   // 处理中锁死右侧列表的删除/清空等操作(暂停时解锁删除)
        TaskProgress.Value = 0;
        TaskStatus.Text = "准备中...";

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        // 抠图参数:模型 + 前后景阈值 + 羽化 + 边缘增强 + 预处理 + 主体框选(模型前置校验已在 _running 前完成)
        var modelKey = cutModel.Key;
        var fgThreshold = (int)FgSlider.Value;
        var bgThreshold = (int)BgSlider.Value;
        var featherRadius = (int)FeatherSlider.Value;
        var edgeStrength = (int)EdgeSlider.Value;
        var morphStrength = (int)MorphSlider.Value;
        var autoThreshold = AutoThresholdCheck.IsChecked == true;
        var preDenoise = PreDenoiseCheck.IsChecked == true;
        var preDenoiseLevel = Math.Max(1, Math.Min(3, PreDenoiseLevelCombo.SelectedIndex + 1));   // 防护:combo 无选中(-1)时按 1 档,不越界
        var preUpscale = PreUpscaleCheck.IsChecked == true;
        // 大图内存提示:抠图按原分辨率分配数组(48MP 峰值>1.3GB),超阈值(24MP)时提前提示用户
        try
        {
            using (var probe = new System.Drawing.Bitmap(items.Length > 0 ? items[0].Path : ""))
            {
                if (probe.Width > 0 && (long)probe.Width * probe.Height > 24_000_000)
                    Log($"⚠ 图片较大({probe.Width}×{probe.Height}),抠图占用内存可能超过 1GB — 若处理失败/卡顿,建议先用图片超分页缩小图片再抠");
            }
        }
        catch { }
        Log($"模型={modelKey},前景阈值={fgThreshold},背景阈值={bgThreshold},羽化={featherRadius},边缘增强={edgeStrength}" +
            (preDenoise ? $",预处理降噪({preDenoiseLevel})" : "") +
            (preUpscale ? ",预处理超分 2x" : ""));
        int progressIndex = 0;
        int okCount = 0, failCount = 0;
        var outputFiles = new System.Collections.Generic.List<string>();   // 本次成功输出(弹窗高亮用)
        IProgress<(int pct, string msg)> progress =
            new System.Progress<(int pct, string msg)>(t =>
            {
                // 整体进度 = (已完成张数 + 当前张内部进度) / 当前剩余总张数;
                // 暂停删除未处理项后,已完成数不变、剩余变少 → 进度条直接跳变更新
                int done = _runItems?.Count(it => IsItemDone(it) && ToolGrid.Items.Contains(it)) ?? 0;
                int active = _runItems?.Count(it => ToolGrid.Items.Contains(it) && !IsItemDone(it)) ?? 0;
                var overall = done + active > 0
                    ? Math.Min(100.0, (done + t.pct / 100.0) / (done + active) * 100.0)
                    : t.pct;
                TaskProgress.Value = Math.Max(TaskProgress.Value, (int)Math.Round(overall));
                TaskStatus.Text = done + active > 0
                    ? $"({done + 1}/{done + active}) {t.msg}"
                    : t.msg;
                SafeRender.ApplyRestUi(TaskStatus, CancelBtn, t.msg);   // 休息时:黄字加粗;「跳过休息」是窗口底部那个专用按钮 —— 本面板的取消按钮不变文案(2026-09-23 按实现校正:ApplyRestUi 根本不用 cancelBtn)
                // 当前张的列表状态(暂停删除判断:处理中的项不可删)
                if (_runItems != null && progressIndex >= 0 && progressIndex < _runItems.Length)
                {
                    var it = _runItems[progressIndex];
                    if (ToolGrid.Items.Contains(it) && !IsItemDone(it))
                    {
                        it.Progress = Math.Max(it.Progress, t.pct);
                        it.StatusText = t.msg;
                    }
                }
            });
        try
        {
            int total = items.Length;
            TaskLogText.Text = "";
            Log($"开始抠图任务:共 {total} 张,设备=CPU");
            Log("⚠ 图片抠图强制使用 CPU:用 GPU 会占满显卡、整个电脑卡顿;CPU 较慢但稳定流畅(设置里选 GPU 对图片抠图无效)。");
            Log($"输出目录:{outDir}");
            for (int i = 0; i < total; i++)
            {
                var item = items[i];
                progressIndex = i;

                // 暂停门控:暂停时停在这里,点「恢复」立即续上;取消会从这里抛出
                while (_resumeTcs != null)
                    await _resumeTcs.Task.WaitAsync(ct);
                // 暂停期间被删除的项目:直接跳过,不再处理
                if (!ToolGrid.Items.Contains(item))
                {
                    Log($"  已跳过:{item.Name}(暂停时已从列表删除)");
                    continue;
                }
                item.Progress = 0;
                item.StatusText = "等待处理...";

                // 降温休息(每小时/温度墙):处理下一张前检查
                await SafeRender.RestIfDueAsync(i * 100 / Math.Max(1, total), progress, ct);
                Log($"→ ({i + 1}/{total}) 处理 {item.Name}");
                progress.Report((0, $"正在抠图 {item.Name}..."));
                var baseName = !string.IsNullOrWhiteSpace(item.CustomName)
                    ? item.CustomName
                    : Path.GetFileNameWithoutExtension(item.Path) + "_抠图";
                var outPath = Path.Combine(outDir, baseName + "_" + UpscaleView.ModelShort(modelKey) + ".png");
                string? tmpDenoise = null, tmpUp = null, tmpExif = null;
                try
                {
                    // 预处理(可选):先降噪/超分,再抠图(输出分辨率=预处理后尺寸)
                    // 有 EXIF 旋转的图先标准化方向,否则标记坐标与处理结果错位
                    // NormalizeExif 内部会 new Bitmap(input) 解码整张图(仅为读 EXIF)—— 大图会停住 UI 线程
                    // (这正是"开始处理时卡顿"的根因,每张都同步解码),故放到后台线程执行。
                    string srcPath = await Task.Run(() => EngineService.NormalizeExif(item.Path));
                    if (!ReferenceEquals(srcPath, item.Path))
                    {
                        tmpExif = srcPath;
                        Log("  检测到 EXIF 旋转,已先旋转为标准方向...");
                    }
                    if (preDenoise)
                    {
                        tmpDenoise = Path.Combine(EngineService.TempRoot, $"imgup_cut_denoise_{Guid.NewGuid():N}.png");
                        progress.Report((0, $"预处理降噪 {item.Name}..."));
                        Log($"  预处理降噪(1x 降噪,强度{"弱中强"[preDenoiseLevel - 1]})...");
                        await EngineService.UpscaleAsync(srcPath, tmpDenoise, "waifu2x",
                            "models-cunet", 1, preDenoiseLevel, CutoutGpuId, false, progress, ct);
                        srcPath = tmpDenoise;
                    }
                    if (preUpscale)
                    {
                        tmpUp = Path.Combine(EngineService.TempRoot, $"imgup_cut_up_{Guid.NewGuid():N}.png");
                        progress.Report((0, $"预处理超分 {item.Name}..."));
                        Log("  预处理超分(2x)...");
                        await EngineService.UpscaleAsync(srcPath, tmpUp, "waifu2x",
                            "models-cunet", 2, 0, CutoutGpuId, false, progress, ct);
                        srcPath = tmpUp;
                    }
                    using var pending = new PendingImageOutput(outDir);
                    await CutoutService.CutoutAsync(srcPath, pending.TempPath, modelKey,
                        fgThreshold, bgThreshold, featherRadius, edgeStrength, CutoutGpuId,
                        morphStrength: morphStrength,
                        autoThreshold: autoThreshold,
                        progress: progress, ct: ct);
                    outPath = await pending.PublishAsync(outPath, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLogger.Error($"抠图失败: {item.Name}", ex);
                    Log($"  ✗ 失败:{ex.Message}");
                    item.StatusText = "✗ 失败";
                    failCount++;
                    continue;   // 单张失败,继续下一张
                }
                finally
                {
                    try { if (tmpDenoise != null) File.Delete(tmpDenoise); } catch { }
                    try { if (tmpUp != null) File.Delete(tmpUp); } catch { }
                    try { if (tmpExif != null) File.Delete(tmpExif); } catch { }
                }
                item.Info = await Task.Run(() =>
                {
                    try
                    {
                        using var b = new System.Drawing.Bitmap(outPath);
                        return $"✓ {b.Width}×{b.Height} · {new FileInfo(outPath).Length / 1048576.0:0.0} MB";
                    }
                    catch { return $"✓ {Path.GetFileName(outPath)}"; }
                });
                item.Progress = 100;
                item.StatusText = "✓ 完成";
                ScheduleAutoRemove(item);   // 设置开启时:3 秒后自动删除该项目
                RefreshProgressBar(items, $"完成 {item.Name}");
                outputFiles.Add(outPath);   // 记录成功输出(弹窗高亮/列名用)
                Log($"  ✓ 完成 → {Path.GetFileName(outPath)}");
                okCount++;
            }
            TaskProgress.Value = 100;
            TaskStatus.Text = $"完成 {okCount} 张";
            Log($"任务结束:成功 {okCount} 张,失败 {failCount} 张,耗时 {(int)(DateTime.Now - taskStart).TotalMinutes}分{(DateTime.Now - taskStart).Seconds}秒");
            StatusChanged?.Invoke($"完成 {okCount} 张 → {outDir}");
            await ShowResultAsync(okCount, outDir, outputFiles);
        }
        catch (OperationCanceledException)
        {
            TaskStatus.Text = "已取消";
            Log($"任务已取消(已完成 {okCount} 张,失败 {failCount} 张,耗时 {(int)(DateTime.Now - taskStart).TotalMinutes}分{(DateTime.Now - taskStart).Seconds}秒)");
            StatusChanged?.Invoke("已取消");
        }
        catch (Exception ex)
        {
            TaskStatus.Text = "失败";
            AppLogger.Error("抠图任务中断", ex);
            Log($"任务中断:{ex.Message}");
            StatusChanged?.Invoke("失败: " + ex.Message);
            await ShowErrorAsync(ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _running = false;
            _paused = false;
            _resumeTcs = null;
            _runItems = null;
            CancelBtn.IsEnabled = false;
            ToolGrid.IsProcessing = false;   // 处理结束,恢复右侧列表删除/清空
            ToolGrid.IsPaused = false;
            UpdateRunState();
        }
    }

    /// <summary>是否已处理完(成功或失败),用于动态总进度/暂停删除判断。</summary>
    private static bool IsItemDone(ImageItem it)
        => it.Progress >= 100 || it.StatusText.StartsWith("✗");

    /// <summary>按当前列表重新计算进度(暂停删除未处理项后,总数变小,进度条直接跳变更新)。</summary>
    private void RefreshProgressBar(ImageItem[] items, string statusText)
    {
        int done = items.Count(it => IsItemDone(it) && ToolGrid.Items.Contains(it));
        int active = items.Count(it => ToolGrid.Items.Contains(it) && !IsItemDone(it));
        if (done + active > 0)
        {
            TaskProgress.Value = Math.Max(TaskProgress.Value,
                (int)Math.Round(done * 100.0 / (done + active)));
            TaskStatus.Text = $"({done}/{done + active}) {statusText}";
        }
        else
        {
            TaskProgress.Value = 100;
            TaskStatus.Text = statusText;
        }
    }

    /// <summary>设置开启「完成后自动删除」时:项目完成 3 秒后自动从列表删除(留时间看完成信息)。</summary>
    private void ScheduleAutoRemove(ImageItem item)
    {
        if (!AppSettings.AutoRemoveDone) return;
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(3);
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (AppSettings.AutoRemoveDone && ToolGrid.Items.Contains(item) && item.Progress >= 100)
            {
                ToolGrid.Items.Remove(item);
                UpdateFileInfo();
                UpdateRunState();
                Log($"已完成项目自动删除(等 3 秒):{item.Name}");
            }
        };
        t.Start();
    }

    /// <summary>追加一行日志(带时间戳),自动滚动到底部,超限自动清理最旧部分。</summary>
    private void Log(string msg)
    {
        AppLogger.Info(msg);   // 同步写诊断日志文件
        TaskLogDisplay.Append(TaskLogScroll, TaskLogText, msg);
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「强制结束」");
        // 「强制结束」始终停止当前任务(包括休息中);跳过休息请用底部右侧专属「跳过休息」按钮
        TaskStatus.Text = "正在停止...";
        Log("用户点击「强制结束」,正在停止任务");
        _cts?.Cancel();
    }

    private async Task ShowResultAsync(int count, string dir, System.Collections.Generic.List<string>? outputFiles = null)
    {
        outputFiles ??= new System.Collections.Generic.List<string>();
        var listText = outputFiles.Count > 0
            ? "\n\n输出文件:\n" + string.Join("\n", outputFiles.Take(10).Select(f => "· " + System.IO.Path.GetFileName(f)))
                + (outputFiles.Count > 10 ? "...(共 " + outputFiles.Count + " 个)" : "")
            : "";
        var dlg = new ContentDialog
        {
            Title = "处理完成",
            Content = new TextBlock
            {
                Text = $"已处理 {count} 张图片\n输出目录:\n{dir}{listText}",
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            },
            PrimaryButtonText = "打开输出文件夹",
            CloseButtonText = "关闭",
            XamlRoot = this.XamlRoot,
        };
        // 【2026-10-16】走串行闸门:处理完成框开着时再弹同页的提示/失败框不会抛 0x80000019。
        var (shown, result) = await ALHPro.SafeDialog.TryShowAsync(dlg, "处理完成");
        if (shown && result == ContentDialogResult.Primary)
            ProcessStartHelper.OpenSelect(outputFiles.Count > 0 ? outputFiles : new System.Collections.Generic.List<string> { dir });
    }

    private async Task ShowErrorAsync(string msg)
    {
        var dlg = new ContentDialog
        {
            Title = "处理失败",
            Content = new TextBlock { Text = msg, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
            CloseButtonText = "关闭",
            XamlRoot = this.XamlRoot,
        };
        await ALHPro.SafeDialog.ShowAsync(dlg, "处理失败");
    }

    /// <summary>模型缺失提示条「查看修复方法」:弹窗给出覆盖安装修复步骤(不再引导下载模型包/完整版网盘)。</summary>
    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 ShowModelHelp_ClickImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void ShowModelHelp_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
{
    try
    {
        await ShowModelHelp_ClickImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(CutoutView.xaml.cs::ShowModelHelp_Click)", ex);
    }
}

private async Task ShowModelHelp_ClickImpl(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        AppLogger.UserAction("抠图:点击「查看修复方法」(模型缺失帮助)");
        var txt = new TextBlock
        {
            FontSize = 12,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            LineHeight = 20,
            Text =
                "抠图模型已内置在安装包中，不需要单独下载。按下面步骤修复:\n\n" +
                "① 完全退出 ALH Pro:关闭主窗口后，再检查右下角托盘图标，右键退出。\n\n" +
                $"② 重新运行 {CurrentSetupFileName()} 完整版安装包，直接点「下一步」覆盖安装。\n" +
                "　 无需卸载，设置、预设与输出文件都不会丢失。\n\n" +
                "③ 如果程序目录 engines\\rembg 下的模型文件被安全软件隔离/删除，\n" +
                "　 请先从安全软件隔离区恢复或把程序目录加入信任，再重新运行安装包覆盖安装。\n\n" +
                "④ 重新打开抠图页，上方黄色提示消失 = 修复成功。",
        };
        var dlg = new ContentDialog
        {
            Title = "抠图模型缺失怎么修复",
            Content = txt,
            CloseButtonText = "知道了",
            XamlRoot = this.XamlRoot,
        };
        await ALHPro.SafeDialog.ShowAsync(dlg, "抠图模型怎么装");
    }

    public event Action<string>? StatusChanged;
}
