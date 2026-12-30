using System;
using System.Collections.Generic;
using AlhPro.Core;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Storage.Pickers;

namespace ALHPro.Views;

public sealed partial class AudioView : UserControl
{
    internal void RefreshProVisibility()
    {
        ProFeatureGate.RefreshCombo(AudioSepModelCombo);
    }

    /// <summary>音频页设置(升采样率/降噪/AI分离/响亮/低切/清晰/输出格式),存 %LOCALAPPDATA%\ALHPro\settings\audio-settings.json。</summary>
    public class AudioSettings
    {
        public bool Remember { get; set; } = true;   // 记住上次参数:true=启动时自动恢复
        public int Sr { get; set; } = 0;           // 0关 1柔和 2标准 3强力(增强:人声/伴奏分别优化重混)
        public bool Srs { get; set; }              // 采样率修复(AI 升采样率,低采样率源→48k)
        public int Denoise { get; set; } = 0;        // 0关 1弱 2中 3强
        public int Demucs { get; set; } = 0;         // 0关 1人声 2去人声 3分离 4自定义组合
        public bool CmVocals { get; set; }
        public bool CmAcc { get; set; }
        public bool CmOther1 { get; set; }
        public bool CmOther2 { get; set; }
        public double VolV { get; set; } = 100;      // 自定义组合:人声音量 %
        public double VolA { get; set; } = 100;      // 自定义组合:伴奏音量 %
        public double VolO1 { get; set; } = 100;
        public double VolO2 { get; set; } = 100;
        public bool Loudness { get; set; }
        public bool Lowcut { get; set; }
        public bool Eq { get; set; }
        public int OutputFmt { get; set; } = 0;      // 0=MP3 1=WAV 2=FLAC
        public string OutDir { get; set; } = "";     // 留空时逐个使用原音频或视频所在目录
    }

    private static string SettingsFile => ParaPaths.SettingsFile("audio-settings.json");
    // 【初值必须是 true】理由(2026-09-12 自检发现):InitializeComponent() 在 LoadSettings() 之前,
    // XAML 里 IsChecked="True" 这类默认值在解析期就会触发 Checked → SaveSettings(),瞬间把**默认值写盘**,
    // 随后 LoadSettings 读到的正是这份刚被覆盖的文件 → 音频页的「记住上次参数」永远恢复不了。
    // 抠图页早就用"字段初值 true + LoadSettings 末尾置 false"修过同一个坑,这里对齐。
    private bool _suppressSave = true;   // 加载/重置期间抑制写盘,避免默认值被中途覆盖写回
    private bool _suppressAudioSep;      // 防重入:回滚分离模型下拉专业版项时不触发保存/弹窗

    /// <summary>音频列表项。【C4 · 2026-09-23】实现 <see cref="System.ComponentModel.INotifyPropertyChanged"/>:
    /// 任务跑完会把 <see cref="Display"/> 改成"文件名 (已处理)"、并置 IsDone/Status,而列表模板绑定的正是
    /// Display —— 不通知的话这些赋值**不会反映到界面**(旧文字一直挂着,用户只能重新点选列表或重开页面才看到),
    /// 这正是本轮核查里"音频列表完成后文字不刷新"那条。所有会变的值都走 get/set + 通知,值没变则不通知。</summary>
    public sealed class AudioItem : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string name)
            => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

        // Path 供解码与试听，导入视频时它指向缓存 WAV。成品始终以原始路径为准。
        public required string SourcePath { get; init; }
        private string _path = "";
        public string Path
        {
            get => _path;
            set { if (_path == value) return; _path = value; Raise(nameof(Path)); Raise(nameof(Name)); }
        }
        public string Name => System.IO.Path.GetFileName(Path);

        private string _display = "";
        public string Display
        {
            get => _display;
            set { if (_display == value) return; _display = value; Raise(nameof(Display)); }
        }

        private bool _isDone;
        public bool IsDone
        {
            get => _isDone;
            set { if (_isDone == value) return; _isDone = value; Raise(nameof(IsDone)); }
        }

        private string _status = "";
        public string Status
        {
            get => _status;
            set { if (_status == value) return; _status = value; Raise(nameof(Status)); }
        }

        // 预览/裁剪(IsTrimmed 是由这几个算出来的 ⇒ 任一变化都要连带通知它)
        private float _durationSec;
        public float DurationSec
        {
            get => _durationSec;
            set
            {
                if (_durationSec.Equals(value)) return;
                _durationSec = value;
                Raise(nameof(DurationSec)); Raise(nameof(IsTrimmed));
            }
        }

        private double _trimStart;
        public double TrimStart
        {
            get => _trimStart;
            set
            {
                if (_trimStart.Equals(value)) return;
                _trimStart = value;
                Raise(nameof(TrimStart)); Raise(nameof(IsTrimmed));
            }
        }

        private double _trimEnd;
        public double TrimEnd
        {
            get => _trimEnd;
            set
            {
                if (_trimEnd.Equals(value)) return;
                _trimEnd = value;
                Raise(nameof(TrimEnd)); Raise(nameof(IsTrimmed));
            }
        }

        public bool IsTrimmed => TrimStart > 0.1 || (DurationSec > 0 && TrimEnd > 0.1 && TrimEnd < DurationSec - 0.1);
    }

    private readonly List<AudioItem> _items = new();
    private bool _running;
    private CancellationTokenSource? _cts;
    private AudioItem? _previewItem;
    private Windows.Media.Playback.MediaPlayer? _mediaPlayer;
    private Windows.Foundation.TypedEventHandler<Windows.Media.Playback.MediaPlaybackSession, object>? _previewHandler;

    /// <summary>
    /// MediaPlayer 惰性获取(必要时重建)。
    /// 为什么必须有重建路径:Unloaded 里释放 MediaPlayer 是必要的(WinRT COM 对象持有解码/渲染管线),
    /// 但 MainPage 是 `_audioView ??= new AudioView()` 缓存页面实例 —— 切走再切回【不会】重新构造页面,
    /// 所以只 Dispose 不置 null 会让 _mediaPlayer 变成"非 null 但已释放"的死对象:
    /// 双击预览后播放/暂停/拖音量直接抛 RO_E_CLOSED/ObjectDisposedException,
    /// 落到 App.xaml.cs 的全局兜底弹"程序遇到问题"(波形能画出来,所以看起来"预览坏了")。
    /// </summary>
    private Windows.Media.Playback.MediaPlayer GetMediaPlayer()
    {
        if (_mediaPlayer != null) return _mediaPlayer;
        var mp = new Windows.Media.Playback.MediaPlayer
        {
            AutoPlay = false,              // 打开预览不自动播,由用户点 ▶
            Volume = _lastVolume,          // 恢复上次音量
        };
        mp.MediaOpened += (s, _) =>
        {
            try
            {
                if (_previewItem != null && _previewItem.TrimStart > 0.1 && s.PlaybackSession.CanSeek)
                    s.PlaybackSession.Position = TimeSpan.FromSeconds(_previewItem.TrimStart);
            }
            catch (Exception ex) { LogPlaybackIssue("打开预览后定位", ex); }
        };
        _mediaPlayer = mp;
        // 只在真正重建时记一条(不放在每次调用处,免得切页回来刷日志);UserAction 不会在 UI 线程上做文件 IO
        AppLogger.UserAction("音频:重建 MediaPlayer(页面被缓存复用,Unloaded 时已释放过)");
        return mp;
    }

    /// <summary>播放相关异常统一记录:已知的"对象已释放"要能一眼看出来,不要落到全局错误框。</summary>
    private void LogPlaybackIssue(string what, Exception ex)
    {
        AppLogger.Warn($"音频:预览{what}失败({ex.GetType().Name}: {ex.Message})");
        Log($"⚠ 预览{what}失败:{ex.Message}");
    }

    /// <summary>状态变化(底部状态栏显示)。</summary>
    public event Action<string>? StatusChanged;

    public AudioView()
    {
        this.InitializeComponent();
        BuildAudioSepModelCombo();   // 分离模型下拉:免费项 + 4 个专业版金标占位项
        LoadSettings();   // 恢复上次:降噪/AI分离/响亮/低切/清晰/输出格式
        _playStateHandler = PlayStateChanged;
        // 【2026-11-02】首次创建延后到页面进可视树(Loaded),不在构造函数里建。
        // 原因:设了「启动即恢复上次界面」且上次停在音频页时,构造期 new MediaPlayer()(WinRT COM)
        // 会赶在窗口/合成器就绪之前执行,实测偶发抛 XAML 层未捕获异常(0xC000027B),
        // 表现就是"软件一打开就退出、什么提示都没有"。Loaded 之后再建,PreviewAudio 里
        // GetMediaPlayer() 也会惰性补建,功能不受影响。
        Loaded += (_, _) =>
        {
            try { GetMediaPlayer(); }
            catch (Exception ex) { LogPlaybackIssue("初始化", ex); }
        };
        // 页面卸载时释放 MediaPlayer(WinRT COM 对象,持有解码/渲染管线;不释放会泄漏,页面重建即多一个实例)。
        // 【必须同时置 null】:页面实例被 MainPage 缓存复用,不置 null 就没有任何重建路径(见 GetMediaPlayer)。
        Unloaded += (_, _) =>
        {
            try { RemovePreviewHandler(); } catch { }
            try { _mediaPlayer?.Dispose(); } catch { }
            _mediaPlayer = null;
            _previewHandler = null;
        };
        UpdateRunState();
        UpdateDropHint();
    }

    /// <summary>构建分离模型下拉:保留 XAML 里的免费默认项(索引 0),追加 4 个专业版金标占位项。</summary>
    private void BuildAudioSepModelCombo()
    {
        if (AudioSepModelCombo == null) return;
        AudioSepModelCombo.Items.Add(ProFeatureGate.CreateProComboItem(
            "HT-Demucs 均衡 · 4轨",
            "audio-sep-htdemucs",
            "HT-Demucs 均衡 · 4轨\n效果：均衡通用，人声、鼓、贝斯、其他四轨分离。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
        AudioSepModelCombo.Items.Add(ProFeatureGate.CreateProComboItem(
            "HT-Demucs 六轨全乐器 · 6轨",
            "audio-sep-htdemucs-6s",
            "HT-Demucs 六轨全乐器 · 6轨\n效果：鼓、贝斯、其他、人声、吉他、钢琴六轨全乐器分离（含派生伴奏），体积较大。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
        AudioSepModelCombo.Items.Add(ProFeatureGate.CreateProComboItem(
            "SCNet 高速 · 4轨",
            "audio-sep-scnet",
            "SCNet 高速 · 4轨\n效果：频域高速分离，显存占用低，四轨输出。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
        AudioSepModelCombo.Items.Add(ProFeatureGate.CreateProComboItem(
            "Mel-Band RoFormer 旗舰人声 · 2轨",
            "audio-sep-mel-roformer",
            "Mel-Band RoFormer 旗舰人声 · 2轨\n效果：旗舰人声与伴奏分离，双轨输出。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
        AudioSepModelCombo.SelectedIndex = 0;
        if (AudioSepModelSummary != null)
            AudioSepModelSummary.Text = "人声优先 · 四轨分离，适合翻唱、配音与伴奏提取";
    }

    private async void AudioSepModelCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSave || _suppressAudioSep || AudioSepModelCombo == null) return;
        if (AudioSepModelCombo.SelectedItem is not ComboBoxItem it) return;
        if (!ProFeatureGate.IsProTag(it.Tag)) return;
        string name = ProFeatureGate.ExtractProDisplayName(it, "专业版音频分离模型");
        try
        {
            _suppressAudioSep = true;
            try { AudioSepModelCombo.SelectedIndex = 0; }
            finally { _suppressAudioSep = false; }
            await ProFeatureGate.ShowProDialogAsync(this.XamlRoot, name, "该音频分离模型仅在 ALH Pro 专业版中内置与调优。");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("音频分离模型专业版引导失败: " + ex.Message);
        }
    }

    // ---------- 音量(滑动条,拖到最左=静音) ----------
    private double _lastVolume = 1.0;   // 0~1

    private void VolSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // 音量值先记住(重建 MediaPlayer 时要用);写 Volume 可能抛已释放异常,单独兜住
        var v = e.NewValue / 100.0;
        _lastVolume = v;
        try
        {
            GetMediaPlayer().Volume = v;
        }
        catch (Exception ex) { LogPlaybackIssue("调整音量", ex); }
    }

    private void Log(string msg)
    {
        AppLogger.Info(msg);   // 同步写诊断日志文件(与视频页一致)
        TaskLogDisplay.Append(LogScroll, LogText, msg);
        StatusChanged?.Invoke(msg);
    }
    public static string FormatTime(double s) => s <= 0 ? "0:00" : $"{(int)s / 60}:{(int)s % 60:00}";

    private void UpdateRunState()
    {
        RunBtn.IsEnabled = _items.Count > 0 && !_running;
        CancelBtn.IsEnabled = _running;
        AudioOutDirBox.IsEnabled = PickAudioOutDirBtn.IsEnabled = !_running;
        ResetAllAudioBtn.IsEnabled = !_running;
        RunBtn.Content = _running ? "处理中..." : "开始处理";
    }

    /// <summary>右侧列表空状态提示:纯视觉,仅在列表为空时显示;不拦截拖放。</summary>
    private void UpdateDropHint()
    {
        if (AudioDropHint == null) return;
        AudioDropHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>高级处理折叠区(降噪/音色调整):纯视觉展开收起,不改任何参数与保存逻辑。</summary>
    private void AudioAdvToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool open = AudioAdvPanel.Visibility != Visibility.Visible;
            AudioAdvPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            AudioAdvToggleBtn.Content = open ? "高级处理 ▴" : "高级处理 ▾";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("音频页高级处理折叠切换失败: " + ex.Message);
        }
    }

    private async void PickAudioOutDir_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null && !_running)
                AudioOutDirBox.Text = folder.Path;
        }
        catch (Exception ex)
        {
            AppLogger.Error("音频页选择输出目录失败", ex);
            AudioStatus.Text = "无法打开文件夹选择器，请直接粘贴输出目录。";
        }
    }

    private void AudioOutDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        ToolTipService.SetToolTip(box, string.IsNullOrWhiteSpace(box.Text)
            ? "留空则与源音频或视频同目录" : box.Text);
        if (!_suppressSave) SaveSettings();
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        // 「自定义组合」选中 → 显示轨道勾选 + 音量滑块面板
        if (CustomMixPanel != null)
            CustomMixPanel.Visibility = DemucsRadios.SelectedIndex == 4
                ? Visibility.Visible : Visibility.Collapsed;
        if (SrsHint != null)
            SrsHint.Text = LavaSrService.Available()
                ? "适用于低采样率录音，44.1 kHz 及以上自动跳过。"
                : "未安装升采样率模型，处理时将跳过此项。";
        // 自定义组合提示:最终只输出 1 个混合文件(按音量);升采样率/增强作为效果并入
        if (CmHint != null && CustomMixPanel != null && CustomMixPanel.Visibility == Visibility.Visible)
        {
            bool accC = CmAcc.IsChecked == true;
            bool subC = CmOther1.IsChecked == true || CmOther2.IsChecked == true;
            CmHint.Text = accC && subC
                ? "伴奏已含鼓、贝斯等乐器。同时选中其他分轨会重复叠加。"
                : "按所选音轨和音量混合，导出一个文件。";
        }
        if (!_suppressSave) SaveSettings();
    }

    /// <summary>自定义组合:轨道音量滑块(0~200%,100%=原音量)。</summary>
    private void CmVol_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        TextBlock? t = null;
        if (ReferenceEquals(sender, CmVolV)) t = CmVolVText;
        else if (ReferenceEquals(sender, CmVolA)) t = CmVolAText;
        else if (ReferenceEquals(sender, CmVolO1)) t = CmVolO1Text;
        else if (ReferenceEquals(sender, CmVolO2)) t = CmVolO2Text;
        if (t != null) t.Text = $"{(int)e.NewValue}%";
        if (!_suppressSave) SaveSettings();
    }

    private void LoadSettings()
    {
        _suppressSave = true;   // 恢复期间不写盘,避免默认值被覆盖写回
        try
        {
            if (!File.Exists(SettingsFile)) return;
            var d = AlhPro.Core.LocalJson.Read<AudioSettings>(SettingsFile, why => AppLogger.Warn("Audio 设置损坏，尝试读取上次备份: " + why));
            if (d is null) return;
            if (RememberAudioCheck != null) RememberAudioCheck.IsChecked = d.Remember;
            if (!d.Remember)
            {
                // 未勾「记住上次」:不应用保存的参数,控件保持 XAML 默认值
                return;
            }
            SrRadios.SelectedIndex = Math.Clamp(d.Sr, 0, 3);
            if (SrsCheck != null) SrsCheck.IsChecked = d.Srs;
            DenoiseRadios.SelectedIndex = Math.Clamp(d.Denoise, 0, 3);
            DemucsRadios.SelectedIndex = Math.Clamp(d.Demucs, 0, 4);
            CmVocals.IsChecked = d.CmVocals;
            CmAcc.IsChecked = d.CmAcc;
            CmOther1.IsChecked = d.CmOther1;
            CmOther2.IsChecked = d.CmOther2;
            if (CmVolV != null) CmVolV.Value = Math.Clamp(d.VolV, 0, 200);
            if (CmVolA != null) CmVolA.Value = Math.Clamp(d.VolA, 0, 200);
            if (CmVolO1 != null) CmVolO1.Value = Math.Clamp(d.VolO1, 0, 200);
            if (CmVolO2 != null) CmVolO2.Value = Math.Clamp(d.VolO2, 0, 200);
            LoudnessCheck.IsChecked = d.Loudness;
            LowcutCheck.IsChecked = d.Lowcut;
            EqCheck.IsChecked = d.Eq;
            FmtRadios.SelectedIndex = Math.Clamp(d.OutputFmt, 0, 2);
            AudioOutDirBox.Text = d.OutDir ?? "";
        }
        catch { /* 读取失败用默认 */ }
        finally { _suppressSave = false; }
    }

    /// <summary>「记住上次」勾选状态变化:立即写盘(勾上=下次恢复;取消=下次用默认)。加载期间抑制。</summary>
    private void RememberAudio_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSave) return;
        SaveSettings();
    }

    /// <summary>重置所有参数:恢复全部默认(采样率/增强/AI分离/降噪/音色/输出格式)。</summary>
    private void ResetAllAudioBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressSave = true;
        SrRadios.SelectedIndex = 0;
        if (SrsCheck != null) SrsCheck.IsChecked = false;
        DenoiseRadios.SelectedIndex = 0;
        DemucsRadios.SelectedIndex = 0;
        CmVocals.IsChecked = false;
        CmAcc.IsChecked = false;
        CmOther1.IsChecked = false;
        CmOther2.IsChecked = false;
        if (CmVolV != null) CmVolV.Value = 100;
        if (CmVolA != null) CmVolA.Value = 100;
        if (CmVolO1 != null) CmVolO1.Value = 100;
        if (CmVolO2 != null) CmVolO2.Value = 100;
        LoudnessCheck.IsChecked = false;
        LowcutCheck.IsChecked = false;
        EqCheck.IsChecked = false;
        FmtRadios.SelectedIndex = 0;
        AudioOutDirBox.Text = "";
        _suppressSave = false;
        Options_Changed(this, new RoutedEventArgs());   // 刷新自定义组合面板/提示并写盘
        Log("已重置所有音频参数为默认值");
    }

    private void SaveSettings()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile)!);
            AppSettings.WriteAtomic(SettingsFile, System.Text.Json.JsonSerializer.Serialize(new AudioSettings
                {
                    Remember = RememberAudioCheck?.IsChecked == true,
                    Sr = SrRadios.SelectedIndex,
                    Srs = SrsCheck?.IsChecked == true,
                    Denoise = DenoiseRadios.SelectedIndex,
                    Demucs = DemucsRadios.SelectedIndex,
                    CmVocals = CmVocals?.IsChecked == true,
                    CmAcc = CmAcc?.IsChecked == true,
                    CmOther1 = CmOther1?.IsChecked == true,
                    CmOther2 = CmOther2?.IsChecked == true,
                    VolV = CmVolV?.Value ?? 100,
                    VolA = CmVolA?.Value ?? 100,
                    VolO1 = CmVolO1?.Value ?? 100,
                    VolO2 = CmVolO2?.Value ?? 100,
                    Loudness = LoudnessCheck.IsChecked == true,
                    Lowcut = LowcutCheck.IsChecked == true,
                    Eq = EqCheck.IsChecked == true,
                    OutputFmt = FmtRadios.SelectedIndex,
                    OutDir = RememberAudioCheck?.IsChecked == true ? AudioOutDirBox.Text.Trim() : "",
                }), flushToDisk: false);
        }
        catch (Exception ex) { AppLogger.Warn("AudioView 保存上次参数失败: " + ex.Message); }
    }

    // ---------- Delete 键删除选中 ----------
    private void AudioList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Delete)
        {
            e.Handled = true;
            if (_running) { Log("处理中不能删除(可先暂停/强制结束)"); return; }
            RemoveAudio_Click(sender, new RoutedEventArgs());
        }
    }

    private void RemoveAudio_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「删除选中」");
        if (_running) { Log("处理中不能删除(可先暂停/强制结束)"); return; }
        var selected = AudioList.SelectedItems.Cast<AudioItem>().ToArray();
        if (selected.Length == 0) return;
        foreach (var it in selected)
        {
            _items.Remove(it);
            AudioList.Items.Remove(it);
        }
        if (_previewItem != null && selected.Contains(_previewItem)) ClosePreview();
        UpdateListButtons();
        AudioInfo.Text = _items.Count == 0 ? "未选择音频" : $"{_items.Count} 个音频";
        Log($"删除了 {selected.Length} 个音频(列表剩 {_items.Count} 个)");
    }

    private void ClearAudio_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「清空」列表");
        if (_running) { Log("处理中不能清空(可先暂停/强制结束)"); return; }
        _items.Clear();
        AudioList.Items.Clear();
        ClosePreview();
        UpdateListButtons();
        AudioInfo.Text = "未选择音频";
        Log($"清空了音频列表");
    }

    private void ClearDoneAudio_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「清除已完成」");
        if (_running) { Log("处理中不能清除(可先暂停/强制结束)"); return; }
        var done = _items.Where(it => it.IsDone).ToArray();
        foreach (var it in done)
        {
            _items.Remove(it);
            AudioList.Items.Remove(it);
        }
        UpdateListButtons();
        AudioInfo.Text = _items.Count == 0 ? "未选择音频" : $"{_items.Count} 个音频";
        Log($"清除了 {done.Length} 个已完成");
    }

    private void UpdateListButtons()
    {
        bool hasList = _items.Count > 0;
        bool hasSel = AudioList.SelectedItems.Count > 0;
        RemoveAudioBtn.IsEnabled = hasSel && !_running;
        ClearAudioBtn.IsEnabled = hasList && !_running;
        ClearDoneAudioBtn.IsEnabled = _items.Any(it => it.IsDone) && !_running;
        UpdateRunState();
        UpdateDropHint();
    }

    // ---------- 鼠标框选(橡皮筋,与视频/图片页一致) ----------
    private const double RbThreshold = 4;
    private bool _rbBanding;
    private bool _rbMoved;
    private Windows.Foundation.Point _rbStart;

    private void AudioListHost_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (IsPressOnAudioItem(e.GetCurrentPoint(AudioListHost).Position)) return;
        _rbBanding = true;
        _rbMoved = false;
        _rbStart = e.GetCurrentPoint(AudioListHost).Position;
        RbRectA.Visibility = Visibility.Visible;
        RbRectA.Width = 0;
        RbRectA.Height = 0;
        Canvas.SetLeft(RbRectA, _rbStart.X);
        Canvas.SetTop(RbRectA, _rbStart.Y);
        AudioListHost.CapturePointer(e.Pointer);
    }

    private bool IsPressOnAudioItem(Windows.Foundation.Point pt)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (AudioList.ContainerFromIndex(i) is FrameworkElement c && c.ActualWidth > 0)
            {
                var tl = c.TransformToVisual(AudioListHost).TransformPoint(new Windows.Foundation.Point(0, 0));
                var r = new Windows.Foundation.Rect(tl.X, tl.Y, c.ActualWidth, c.ActualHeight);
                if (r.Contains(pt)) return true;
            }
        }
        return false;
    }

    private void AudioListHost_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_rbBanding) return;
        var cur = e.GetCurrentPoint(AudioListHost).Position;
        if (!_rbMoved && Math.Abs(cur.X - _rbStart.X) < RbThreshold && Math.Abs(cur.Y - _rbStart.Y) < RbThreshold)
            return;
        _rbMoved = true;
        UpdateRbRectA(cur);
    }

    private void AudioListHost_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_rbBanding) return;
        _rbBanding = false;
        AudioListHost.ReleasePointerCapture(e.Pointer);
        if (_rbMoved)
        {
            UpdateRbRectA(e.GetCurrentPoint(AudioListHost).Position);
            ApplyRubberSelectionA();
        }
        else
        {
            AudioList.SelectedItems.Clear();
            UpdateListButtons();
        }
        RbRectA.Visibility = Visibility.Collapsed;
    }

    private void AudioListHost_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _rbBanding = false;
        RbRectA.Visibility = Visibility.Collapsed;
    }

    private void UpdateRbRectA(Windows.Foundation.Point cur)
    {
        double x = Math.Min(_rbStart.X, cur.X);
        double y = Math.Min(_rbStart.Y, cur.Y);
        Canvas.SetLeft(RbRectA, x);
        Canvas.SetTop(RbRectA, y);
        RbRectA.Width = Math.Abs(cur.X - _rbStart.X);
        RbRectA.Height = Math.Abs(cur.Y - _rbStart.Y);
        RbRectA.Visibility = RbRectA.Width > 2 && RbRectA.Height > 2
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyRubberSelectionA()
    {
        var rect = new Windows.Foundation.Rect(Canvas.GetLeft(RbRectA), Canvas.GetTop(RbRectA),
            RbRectA.Width, RbRectA.Height);
        if (rect.Width < 2 || rect.Height < 2) return;
        AudioList.SelectedItems.Clear();
        for (int i = 0; i < _items.Count; i++)
        {
            if (AudioList.ContainerFromIndex(i) is FrameworkElement c)
            {
                var tf = c.TransformToVisual(AudioListHost);
                var topLeft = tf.TransformPoint(new Windows.Foundation.Point(0, 0));
                var itemRect = new Windows.Foundation.Rect(topLeft.X, topLeft.Y, c.ActualWidth, c.ActualHeight);
                if (RectIntersects(itemRect, rect))
                    AudioList.SelectedItems.Add(_items[i]);
            }
        }
        UpdateListButtons();
    }

    private bool RectIntersects(Windows.Foundation.Rect a, Windows.Foundation.Rect b)
        => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    // ---------- 拖拽添加 ----------
    private void DropAudio_DragOver(object sender, DragEventArgs e)
        => e.AcceptedOperation = DataPackageOperation.Copy;

    private async void DropAudio_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        // 【2026-12-01 全面自检】async void 缺 catch = 拖一个压缩包里的文件就退进程:
        // 虚拟 StorageItem 会让 GetStorageItemsAsync 抛 COMException,大 wav 落盘失败也会抛。
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                var files = items.OfType<Windows.Storage.StorageFile>()
                    .Where(f => IsAudioExt(f.Path))
                    .Select(f => f.Path).ToArray();
                if (files.Length > 0)
                    await AddFilesAsync(files);
                else
                    Log("拖入的文件既不是音频也不是视频:支持 mp3/wav/flac/m4a 等,以及 mp4/mkv/mov 等视频");
            }
        }
        catch (Exception ex)
        {
            Log($"拖入失败(已忽略):{ex.GetType().Name} {ex.Message}");
            AudioStatus.Text = "读取拖进来的文件失败。若文件还在压缩包里、或在网盘上没下载完,先存到本地再拖。";
        }
    }

    // 文件选择器与拖放使用相同的格式，视频在导入时提取音轨。
    private static readonly HashSet<string> AudioInputs = new(
        AlhPro.DroppedPaths.AudioExtensions.Concat(AlhPro.DroppedPaths.VideoExtensions),
        StringComparer.OrdinalIgnoreCase);

    private static bool IsAudioExt(string p) => AudioInputs.Contains(Path.GetExtension(p));

    /// <summary>把视频里的音轨提取成 WAV(保持原采样率与声道,pcm_s16le 无损)。
    /// 成功返回 wav 全路径;失败返回 null(由调用方回落成"视频"条目,不打断导入)。</summary>
    private static async Task<string?> ExtractAudioToWavAsync(string videoPath)
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ALHPro", "audio-src", PathFingerprint(videoPath));
            System.IO.Directory.CreateDirectory(dir);
            string wav = System.IO.Path.Combine(dir,
                System.IO.Path.GetFileNameWithoutExtension(videoPath) + ".wav");
            // 【2026-11-27 审查发现】原来只判「文件在、超过 1KB」就复用,不看源文件有没有变:
            // 源视频剪过/重新导出后仍拿旧 WAV(音画对不上),上次中途取消留下的半截 WAV 也会被当成品。
            // 现在把「源文件大小 + 修改时间」记在 .stamp 里,对不上就重新提取。
            string stamp = wav + ".stamp";
            string want = "";
            try
            {
                var fi = new FileInfo(videoPath);
                if (fi.Exists) want = fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            }
            catch { }
            bool fresh = want.Length > 0
                && File.Exists(wav) && new FileInfo(wav).Length > 1024
                && File.Exists(stamp) && File.ReadAllText(stamp) == want;
            if (fresh) return wav;               // 同一个视频、同一份源文件:直接复用
            try { if (File.Exists(wav)) File.Delete(wav); } catch { }
            await AudioService.ConvertToWavSameRateAsync(videoPath, wav);
            if (File.Exists(wav) && new FileInfo(wav).Length > 1024)
            {
                try { if (want.Length > 0) File.WriteAllText(stamp, want); } catch { }
                return wav;
            }
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("音频页:从视频提取音频失败", ex);
            return null;
        }
    }

    /// <summary>源路径的短指纹。不能用 string.GetHashCode —— 它每次进程启动都变,
    /// 会导致每次开软件都重新提取一遍。</summary>
    private static string PathFingerprint(string path)
    {
        uint h = 2166136261;                      // FNV-1a 32 位
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant()))
        {
            h ^= b;
            h *= 16777619;
        }
        return h.ToString("x8");
    }

    /// <summary>【2026-11-19 用户要求】视频拖进音频页时,导入当下就把音轨无损提取成 WAV,
    /// 列表里看到的直接是音频文件(而不是一条写着 .mp4 的"视频")。
    /// 提取结果放在 %LOCALAPPDATA%\ALHPro\audio-src\&lt;源路径指纹&gt;\&lt;原名&gt;.wav:
    /// 同一个视频再拖一次会直接复用,不重复跑 ffmpeg。</summary>
    private async Task AddFilesAsync(string[] paths)
    {
        var videoExts = new System.Collections.Generic.HashSet<string>(
            AlhPro.DroppedPaths.VideoExtensions, StringComparer.OrdinalIgnoreCase);
        int videos = 0;
        int extracted = 0;
        int done = 0;
        foreach (var p in paths)
        {
            done++;
            string usePath = p;
            bool isVideo = videoExts.Contains(System.IO.Path.GetExtension(p));
            double probedDur = 0;
            string display;
            if (isVideo)
            {
                videos++;
                // 先看这个视频到底有没有音轨 —— 没有音轨的视频提不出东西,
                // 硬跑一次 ffmpeg 只会失败并给用户一句"提取失败"(实测撞到过)。
                // 【2026-11-27 审查发现】Probe 是同步 `Process.WaitForExit`,以前在 UI 线程逐个跑:
                // 一次拖 5 个 4K 视频进来,窗口会定格好几秒,用户以为没反应又拖一遍。
                if (paths.Length > 1)
                {
                    ShowImportProgress($"正在读取 {done}/{paths.Length}:{System.IO.Path.GetFileName(p)}",
                        done * 100.0 / paths.Length);
                    await Task.Yield();
                }
                var (vdur, ch, _, _, _) = await Task.Run(() => AudioService.Probe(p));
                probedDur = vdur;
                if (ch <= 0)
                {
                    display = System.IO.Path.GetFileName(p) + " · 视频(没有音轨,不需要提取)";
                    AppLogger.Info($"音频页:视频没有音轨,保持原样 —— {System.IO.Path.GetFileName(p)}");
                    var itNoAudio = new AudioItem { Path = p, SourcePath = p };
                    itNoAudio.Display = display;
                    itNoAudio.DurationSec = (float)vdur;
                    _items.Add(itNoAudio);
                    AudioList.Items.Add(itNoAudio);
                    continue;
                }
                ShowImportProgress(paths.Length > 1
                    ? $"正在从视频里提取音频 {done}/{paths.Length}:{System.IO.Path.GetFileName(p)}"
                    : $"正在从视频里提取音频:{System.IO.Path.GetFileName(p)}(大文件要几秒)",
                    paths.Length > 1 ? done * 100.0 / paths.Length : -1);
                await Task.Yield();
                string? wav = await ExtractAudioToWavAsync(p);
                if (wav != null)
                {
                    usePath = wav;
                    extracted++;
                    AppLogger.Info($"音频页:已把视频转成 WAV —— {System.IO.Path.GetFileName(p)} → {System.IO.Path.GetFileName(wav)}");
                }
                display = usePath == p
                    ? System.IO.Path.GetFileName(p) + " · 视频(提取失败,点开始会再试)"
                    : System.IO.Path.GetFileName(usePath);
            }
            else
            {
                display = System.IO.Path.GetFileName(p);
            }
            var it = new AudioItem { Path = usePath, SourcePath = p };
            it.Display = display;
            // 探测时长(用于裁剪滑块与展示)—— 同样挪到后台线程,别卡 UI
            var (dur, _, _, _, _) = await Task.Run(() => AudioService.Probe(usePath));
            it.DurationSec = (float)(dur > 0 ? dur : probedDur);
            _items.Add(it);
            AudioList.Items.Add(it);
        }
        HideImportProgress();
        if (videos > 0)
        {
            try { FmtRadios.SelectedIndex = 1; } catch { }   // 1 = WAV,无损
        }
        AudioInfo.Text = extracted > 0
            ? $"{_items.Count} 个音频 · {extracted} 个视频已转成 WAV(无损)"
            : $"{_items.Count} 个音频";
        Log($"已添加 {paths.Length} 个音频({videos} 个来自视频)");
        // 【2026-09-23 修 A3】加完文件必须刷按钮 —— 原来这里只调 UpdateRunState()(它只管「开始处理」),
        // 于是"列表里已经有音频了,但「清空」还是灰的"(真机实测:同场景视频页/图片页都是亮的)。
        UpdateListButtons();
    }

    /// <summary>
    /// 【2026-11-19】把视频/音频拖到音频页时直接进列表(提取音频)。
    /// 和「选择音频文件」走同一个 AddFiles,不另开一条处理链。
    /// </summary>
    /// <summary>
    /// 【2026-11-19】提取音轨时占住列表顶上那一行(和视频页导入同款极简条),
    /// 让用户看到"正在提取 2/3"而不是干等。percent &lt; 0 表示不确定进度。
    /// </summary>
    private void ShowImportProgress(string text, double percent)
    {
        try
        {
            AudioImportText.Text = text;
            if (percent < 0)
            {
                AudioImportBar.IsIndeterminate = true;
            }
            else
            {
                AudioImportBar.IsIndeterminate = false;
                AudioImportBar.Value = Math.Max(0, Math.Min(100, percent));
            }
            AudioImportBox.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private void HideImportProgress()
    {
        try { AudioImportBox.Visibility = Visibility.Collapsed; } catch { }
    }

    public async Task AcceptDroppedFilesAsync(string[] paths)
    {
        try
        {
            if (paths == null || paths.Length == 0) return;
            await AddFilesAsync(paths);
            AppLogger.Info($"音频页收到拖放:{paths.Length} 个文件");
        }
        catch (Exception ex)
        {
            AppLogger.Error("音频页拖放导入失败", ex);
        }
    }

    // ---------- 选择文件 ----------
    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 PickAudioBtn_ClickImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void PickAudioBtn_Click(object sender, RoutedEventArgs e)
{
    try
    {
        await PickAudioBtn_ClickImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(AudioView.xaml.cs::PickAudioBtn_Click)", ex);
    }
}

private async Task PickAudioBtn_ClickImpl(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「选择音频文件」");
        var picker = new FileOpenPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        foreach (string extension in AudioInputs)
            picker.FileTypeFilter.Add(extension);
        var files = await picker.PickMultipleFilesAsync();
        if (files == null || files.Count == 0) return;
        await AddFilesAsync(files.Select(f => f.Path).ToArray());
    }

    // ---------- 预览/裁剪(双击才展开) ----------
    private void AudioList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 单击只更新选中状态;预览区保留(双击会打开;这里不清除以免闪)
        // 【2026-09-23 修 A3】但按钮状态必须跟着选中走 —— 原来这是个空方法,于是「删除选中」永远灰:
        // 判据 `RemoveAudioBtn.IsEnabled = hasSel && !_running`(见 UpdateListButtons),没有这行就没人去点它。
        UpdateListButtons();
    }

    private void AudioList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && fe.DataContext is AudioItem item)
        {
            // 【处理中不可预览】任务处理中,输出未就绪/被占用 → 明确提示
            if (_running)
            {
                try
                {
                    var dlgBusy = new Microsoft.UI.Xaml.Controls.ContentDialog
                    {
                        Title = "处理中",
                        Content = "音频正在处理中,暂不可预览。请等待处理完成后再双击预览。",
                        CloseButtonText = "好的",
                        XamlRoot = this.XamlRoot,
                    };
                    // 【2026-10-16】走串行闸门:别的对话框开着时排队/降级,不再抛 0x80000019。
                    _ = ALHPro.SafeDialog.ShowAsync(dlgBusy, "处理中提示");
                }
                catch { }
                return;
            }
            _ = ShowPreviewAsync(item);
        }
    }

    private async Task ShowPreviewAsync(AudioItem it)
    {
        try
        {
            RemovePreviewHandler();
            _previewItem = it;
            PreviewPanel.Visibility = Visibility.Visible;   // 双击展开预览区
            var (dur, ch, sampleRate, _, _) = AudioService.Probe(it.Path);
            it.DurationSec = (float)(dur > 0 ? dur : it.DurationSec);
            PreviewName.Text = $"{it.Name}";
            PreviewMeta.Text = $"{FormatTime(it.DurationSec)} · {sampleRate}Hz · {(ch == 1 ? "单声道" : ch == 2 ? "立体声" : $"{ch} 声道")}";
            // 波形:解码 → 绘制
            var samples = await AudioService.DecodeWaveformAsync(it.Path, 1200);
            _waveSamples = samples;
            DrawWaveform();
            // 裁剪:把手显示(拖动),不再是滑条
            it.TrimEnd = it.TrimEnd > 0.1 ? it.TrimEnd : it.DurationSec;
            TrimStartThumb.Visibility = Visibility.Visible;
            TrimEndThumb.Visibility = Visibility.Visible;
            UpdateTrimUI();
            // 播放:自绘控制(纯 MediaPlayer,不再用 MediaPlayerElement 自带控件)
            // GetMediaPlayer():页面被缓存复用后 _mediaPlayer 已释放 → 这里惰性重建(否则整个预览报废)
            try
            {
                var mp = GetMediaPlayer();
                _previewHandler = (s, _) =>
                {
                    try
                    {
                        var pos = s.Position.TotalSeconds;
                        var end = it.TrimEnd > 0.1 && it.DurationSec > 0 ? it.TrimEnd : 0;
                        if (end > 0.1 && pos >= end - 0.05)
                            mp.Pause();
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            UpdatePlayLine(pos);
                            TimeText.Text = $"{FormatTime(pos)} / {FormatTime(it.DurationSec)}";
                        });
                    }
                    catch { }
                };
                mp.Source = MediaSource.CreateFromUri(new Uri(it.Path));
                mp.PlaybackSession.PositionChanged += _previewHandler;
                mp.PlaybackSession.PlaybackStateChanged += _playStateHandler;
                if (it.TrimStart > 0.1)
                    mp.PlaybackSession.Position = TimeSpan.FromSeconds(it.TrimStart);
                TimeText.Text = $"0:00 / {FormatTime(it.DurationSec)}";
            }
            catch (Exception ex) { LogPlaybackIssue("准备播放", ex); }
        }
        catch { }
    }

    private void PlayStateChanged(Windows.Media.Playback.MediaPlaybackSession s, object _)
    {
        try
        {
            var playing = s.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing;
            DispatcherQueue.TryEnqueue(() => PlayIcon.Glyph = playing ? "\uE769" : "\uE768");
        }
        catch (Exception ex) { LogPlaybackIssue("同步播放状态", ex); }
    }

    private readonly Windows.Foundation.TypedEventHandler<Windows.Media.Playback.MediaPlaybackSession, object> _playStateHandler;

    private void PlayBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击预览「播放/暂停」");
        try
        {
            var mp = GetMediaPlayer();
            if (mp.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing)
            {
                mp.Pause();
                PlayIcon.Glyph = "\uE768";
            }
            else
            {
                var it = _previewItem;
                var pos = mp.PlaybackSession.Position.TotalSeconds;
                // 没在播:若已到裁剪末尾或起点之后,回到起点再听(不然点播放没反应)
                if (it != null)
                {
                    var end = it.TrimEnd > 0.1 && it.DurationSec > 0 ? it.TrimEnd : 0;
                    if ((end > 0.1 && pos >= end - 0.05) || pos < it.TrimStart - 0.1)
                        mp.PlaybackSession.Position = TimeSpan.FromSeconds(it.TrimStart > 0.1 ? it.TrimStart : 0);
                }
                mp.Play();
                PlayIcon.Glyph = "\uE769";
            }
        }
        catch (Exception ex) { LogPlaybackIssue("播放/暂停", ex); }
    }

    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「再听一次」");
        try
        {
            if (_previewItem == null) return;
            var mp = GetMediaPlayer();
            // 再听一次 = 从头(0:00)开始播放
            mp.PlaybackSession.Position = TimeSpan.Zero;
            mp.Play();
            PlayIcon.Glyph = "\uE769";
            UpdatePlayLine(0);
        }
        catch (Exception ex) { LogPlaybackIssue("重新播放", ex); }
    }

    // ---------- 波形绘制 ----------
    private float[] _waveSamples = Array.Empty<float>();

    private void WaveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) { DrawWaveform(); UpdateTrimUI(); }

    private void DrawWaveform()
    {
        if (WaveCanvas == null || _waveSamples.Length == 0) return;
        var w = WaveCanvas.ActualWidth;
        var h = WaveCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;
        WaveCanvas.Children.Clear();
        int n = _waveSamples.Length;
        for (int i = 0; i < n; i++)
        {
            var rect = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = Math.Max(1, w / n - 0.5),
                Height = Math.Max(1, _waveSamples[i] * h * 0.9),
                Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 120, 160, 220)),
            };
            Canvas.SetLeft(rect, i * (w / n));
            Canvas.SetTop(rect, (h - rect.Height) / 2);
            WaveCanvas.Children.Add(rect);
        }
    }

    // ---------- 裁剪把手(拖动首尾,与视频页时间线一致) ----------
    private bool _dragStartThumb, _dragEndThumb;

    private void TrimThumb_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _dragStartThumb = ReferenceEquals(sender, TrimStartThumb);
        _dragEndThumb = ReferenceEquals(sender, TrimEndThumb);
        ((UIElement)sender).CapturePointer(e.Pointer);
        UpdateTrimFromPointer(e);
        e.Handled = true;
    }

    private void TrimThumb_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_dragStartThumb || _dragEndThumb)
        {
            UpdateTrimFromPointer(e);
            e.Handled = true;
        }
    }

    private void TrimThumb_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _dragStartThumb = false;
        _dragEndThumb = false;
        try { ((UIElement)sender).ReleasePointerCapture(e.Pointer); } catch { }
    }

    private void UpdateTrimFromPointer(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_previewItem == null || _previewItem.DurationSec <= 0) return;
        var w = WaveHost.ActualWidth;
        if (w <= 0) return;
        var sec = Math.Clamp(e.GetCurrentPoint(WaveHost).Position.X / w * _previewItem.DurationSec,
            0, _previewItem.DurationSec);
        if (_dragStartThumb)
            _previewItem.TrimStart = Math.Min(sec, Math.Max(0, _previewItem.TrimEnd - 0.1));
        else if (_dragEndThumb)
            _previewItem.TrimEnd = Math.Max(sec, Math.Min(_previewItem.DurationSec, _previewItem.TrimStart + 0.1));
        UpdateTrimUI();
    }

    private void UpdateTrimUI()
    {
        if (_previewItem == null || _previewItem.DurationSec <= 0 || WaveHost.ActualWidth <= 0) return;
        var w = WaveHost.ActualWidth;
        var sx = Math.Clamp(_previewItem.TrimStart / _previewItem.DurationSec * w, 0, w);
        var ex = Math.Clamp(_previewItem.TrimEnd / _previewItem.DurationSec * w, 0, w);
        // 把手中心对准裁剪边界(半宽 5,贴边时不会露出)
        TrimStartThumb.Margin = new Thickness(Math.Clamp(sx - 5, 0, Math.Max(0, w - 10)), 0, 0, 0);
        TrimEndThumb.Margin = new Thickness(Math.Clamp(ex - 5, 0, Math.Max(0, w - 10)), 0, 0, 0);
        TrimRange.Margin = new Thickness(sx, 0, 0, 0);
        TrimRange.Width = Math.Max(0, ex - sx);
        TrimRange.Visibility = Visibility.Visible;
        TrimHint.Text = $"裁剪: {FormatTime(_previewItem.TrimStart)} ~ {FormatTime(_previewItem.TrimEnd)} / 总 {FormatTime(_previewItem.DurationSec)}";
    }

    // ---------- 波形点击:拖动调整播放位置 ----------
    private bool _waveSeeking;
    private double _mutedVolumeBeforeSeek;

    private void WaveHost_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_previewItem == null || _previewItem.DurationSec <= 0) return;
        try
        {
            // GetMediaPlayer() 而不是 _mediaPlayer?.Volume:切页回来时旧实例已释放,
            // "非 null 但已释放"的 ?. 防不住(访问属性即抛 RO_E_CLOSED)
            var mp = GetMediaPlayer();
            _waveSeeking = true;
            // 拖动进度条时静音,防止边拖边播的刮擦声;松手恢复
            _mutedVolumeBeforeSeek = mp.Volume;
            mp.Volume = 0;
            WaveHost.CapturePointer(e.Pointer);
            SeekWave(e);
            e.Handled = true;
        }
        catch (Exception ex)
        {
            _waveSeeking = false;
            LogPlaybackIssue("拖动定位", ex);
        }
    }

    private void WaveHost_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_waveSeeking) return;
        SeekWave(e);
        e.Handled = true;
    }

    private void WaveHost_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _waveSeeking = false;
        try
        {
            WaveHost.ReleasePointerCapture(e.Pointer);
            var mp = GetMediaPlayer();
            mp.Volume = _mutedVolumeBeforeSeek;   // 恢复音量
        }
        catch (Exception ex) { LogPlaybackIssue("恢复音量", ex); }
    }

    private void SeekWave(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_previewItem == null || _previewItem.DurationSec <= 0 || WaveHost.ActualWidth <= 0) return;
        var sec = Math.Clamp(e.GetCurrentPoint(WaveHost).Position.X / WaveHost.ActualWidth * _previewItem.DurationSec,
            0, _previewItem.DurationSec);
        try
        {
            GetMediaPlayer().PlaybackSession.Position = TimeSpan.FromSeconds(sec);
        }
        catch (Exception ex) { LogPlaybackIssue("定位播放位置", ex); }
        UpdatePlayLine(sec);
    }

    private void UpdatePlayLine(double pos)
    {
        if (_previewItem == null || _previewItem.DurationSec <= 0 || WaveHost == null) return;
        var w = WaveHost.ActualWidth;
        var x = w * pos / _previewItem.DurationSec;
        PlayLine.Visibility = Visibility.Visible;
        PlayLine.Margin = new Thickness(x, 0, 0, 0);
    }

    private void RemovePreviewHandler()
    {
        // 用 mediaPlayer:已释放的实例上解订阅同样会抛 RO_E_CLOSED,
        // 而异常被 catch 吞掉后 _previewHandler 永远清不掉(切页回来会重复订阅)
        var mp = _mediaPlayer;
        if (_previewHandler != null && mp != null)
        {
            try { mp.PlaybackSession.PositionChanged -= _previewHandler; } catch { }
            try { mp.PlaybackSession.PlaybackStateChanged -= _playStateHandler; } catch { }
        }
        _previewHandler = null;
    }

    private void ClosePreview()
    {
        RemovePreviewHandler();
        var mp = _mediaPlayer;
        if (mp != null)
        {
            try { mp.Pause(); mp.Source = null; } catch { }
        }
        _previewItem = null;
        PlayIcon.Glyph = "\uE768";
        PreviewPanel.Visibility = Visibility.Collapsed;
    }

    private void PreviewCloseBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:关闭预览");
        ClosePreview();
    }

    // ---------- 裁剪把手(波形上拖首尾)见上方 ----------

    // ---------- 开始处理 ----------
    private async void RunBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「开始处理」");
        if (_running || _items.Count == 0) return;
        var batch = _items.ToArray();
        var outputs = new List<string>();
        var requestedDir = AudioOutDirBox.Text;
        // 进循环前一次性快照全部本批参数，防止处理中途改控件导致同一批混用新旧参数。
        int outFmt = FmtRadios.SelectedIndex;   // 0=MP3 1=WAV 2=FLAC
        string ext = outFmt == 0 ? ".mp3" : outFmt == 1 ? ".wav" : ".flac";
        int demucsSel = DemucsRadios.SelectedIndex;   // 0=关 1=人声 2=去人声 3=分离(两文件) 4=自定义组合
        int srSel = SrRadios.SelectedIndex;           // 0=关 1=柔和 2=标准 3=强力(增强)
        bool doSrs = SrsCheck?.IsChecked == true && LavaSrService.Available();
        bool wantSep = demucsSel > 0;
        bool wantRemaster = srSel > 0;
        int denoiseSel = DenoiseRadios.SelectedIndex;
        bool loudSel = LoudnessCheck.IsChecked == true;
        bool lowcutSel = LowcutCheck.IsChecked == true;
        bool eqSel = EqCheck.IsChecked == true;
        int customMask = 0;
        if (demucsSel == 4)
        {
            if (CmVocals.IsChecked == true) customMask |= 1;
            if (CmAcc.IsChecked == true) customMask |= 2;
            if (CmOther1.IsChecked == true) customMask |= 4;
            if (CmOther2.IsChecked == true) customMask |= 8;
            if (customMask == 0)
            {
                const string maskErr = "自定义组合未勾选任何轨道 — 请至少勾选人声/伴奏/其他1/其他2中的一项";
                Log(maskErr);
                AudioStatus.Text = maskErr;
                await SafeDialog.ShowAsync(new ContentDialog
                {
                    Title = "无法开始处理",
                    Content = maskErr,
                    CloseButtonText = "知道了",
                    XamlRoot = XamlRoot,
                }, "音频自定义组合");
                return;
            }
        }
        double volV = Math.Clamp(CmVolV?.Value ?? 100, 0, 200) / 100.0;
        double volA = Math.Clamp(CmVolA?.Value ?? 100, 0, 200) / 100.0;
        double volO1 = Math.Clamp(CmVolO1?.Value ?? 100, 0, 200) / 100.0;
        double volO2 = Math.Clamp(CmVolO2?.Value ?? 100, 0, 200) / 100.0;
        int aiGpuIndex = AppSettings.GpuIndex;
        bool aiGpu = aiGpuIndex >= 0;   // 设置里选了显卡 → 尝试 DML;没选/无显卡 → 直接 CPU

        _running = true;
        _cts = new CancellationTokenSource();
        UpdateListButtons();
        AudioProgress.Value = 0;
        AudioStatus.Text = "正在检查输出目录…";
        int total = batch.Length, done = 0, fail = 0;
        bool cancelled = false;
        string? outputDir;
        try
        {
            try
            {
                outputDir = await Task.Run(() => AudioOutputPaths.PrepareDirectory(requestedDir));
            }
            catch (Exception ex)
            {
                AppLogger.Error("音频输出目录不可用", ex);
                AudioStatus.Text = "输出目录不可用，请重新选择文件夹或清空路径。";
                await SafeDialog.ShowAsync(new ContentDialog
                {
                    Title = "输出目录不可用",
                    Content = $"{ex.Message}\n\n请重新选择可写的文件夹，或清空路径以保存到源文件旁。",
                    CloseButtonText = "知道了",
                    XamlRoot = XamlRoot,
                }, "音频输出目录");
                AudioOutDirBox.StartBringIntoView();
                return;
            }

            foreach (var item in batch)
            {
                if (_cts.IsCancellationRequested) break;
                Log($"处理中: {item.Name}");
                StatusChanged?.Invoke($"音频处理 {done + 1}/{total}: {item.Name}");
                AudioStatus.Text = $"正在开始处理: {item.Name}...";
                string? rawWav = null, srsWav = null, tmpWav = null, aiDir = null;
                try
                {
                    var paths = new AudioOutputPaths(item.SourcePath, outputDir, ext);
                    var prog = new Progress<(int pct, string msg)>(t =>
                    {
                        AudioProgress.Value = t.pct;
                        AudioStatus.Text = t.msg;
                    });
                    // 升采样率和增强可叠加到分离结果上，全部使用本批快照参数。
                    double trS = item.TrimStart > 0.1 ? item.TrimStart : 0;
                    double trE = (item.TrimEnd > 0.1 && item.DurationSec > 0.2) ? item.TrimEnd : 0;

                    // 所有成品共用同一个出口，普通转码、裁剪也要计入完成窗口。
                    // 先写同目录临时文件(保留原扩展名让 ffmpeg 识别封装),成功后再原子改名到最终路径;
                    // 失败/取消时 finally 删临时文件,输出目录不会留下半成品。
                    async Task ExportAsync(string input, string output, int rate = 0)
                    {
                        var outDir = System.IO.Path.GetDirectoryName(output) ?? "";
                        var outExt = System.IO.Path.GetExtension(output);
                        var tmpOut = System.IO.Path.Combine(outDir,
                            $".{System.IO.Path.GetFileNameWithoutExtension(output)}.{Guid.NewGuid():N}{outExt}");
                        EngineService.RegisterTempFile(tmpOut);
                        try
                        {
                            await AudioService.EnhanceAsync(input, tmpOut, denoiseSel, loudSel, lowcutSel, eqSel,
                                outFmt, 320, prog, _cts.Token, trS, trE, rate);
                            if (!File.Exists(tmpOut) || new FileInfo(tmpOut).Length < 100)
                                throw new IOException($"未生成输出文件：{output}");
                            File.Move(tmpOut, output);
                            outputs.Add(output);
                        }
                        finally
                        {
                            try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
                        }
                    }

                    // 源采样率探测(AI 板块需要;分离/增强在 44.1k 完成,最终输出回到源率)
                    int srcRate = 0;
                    if (doSrs || wantSep || wantRemaster)
                    {
                        try { srcRate = AudioService.Probe(item.Path).SampleRate; } catch { srcRate = 0; }
                    }

                    // ---- ① 升采样率(独立):低采样率源 → 48kHz;44.1k 全频带源自动跳过 ----
                    bool srsApplied = false;
                    if (doSrs)
                    {
                        if (srcRate >= 44000 || srcRate <= 0)
                        {
                            Log($"⚠ 源已是 {srcRate}Hz(全频带),升采样率仅对低采样率源(8k/16k/22k/32k)有效——已跳过");
                        }
                        else
                        {
                            Log($"🔄 升采样率: {srcRate}Hz → 48kHz(AI 补高频)...");
                            AudioStatus.Text = $"升采样率中(补高频 → 48kHz): {item.Name}...";
                            rawWav = System.IO.Path.Combine(EngineService.TempRoot, $"alh_src_{Guid.NewGuid():N}.wav");
                            srsWav = System.IO.Path.Combine(EngineService.TempRoot, $"alh_srs_{Guid.NewGuid():N}.wav");
                            EngineService.RegisterTempFile(rawWav);
                            EngineService.RegisterTempFile(srsWav);
                            await AudioService.ConvertToWavSameRateAsync(item.Path, rawWav, _cts.Token);
                            var srBytes = await LavaSrService.UpscaleWavAsync(rawWav, srcRate, prog, _cts.Token);
                            _cts.Token.ThrowIfCancellationRequested();
                            System.IO.File.WriteAllBytes(srsWav, srBytes);
                            try { System.IO.File.Delete(rawWav); } catch { }
                            srsApplied = true;
                            Log("✅ 升采样率完成 → 48kHz");
                        }
                    }
                    // 分离/增强最终输出采样率:升采样率生效→48k;源≥44.1k 保持源率(48k 源处理后仍是 48k);仅低采样率源才用 44.1k
                    int aiOutRate = srsApplied ? 48000 : (srcRate >= 44100 ? srcRate : 44100);

                    // ---- ② 增强 / AI 分离:共用一次分轨(升采样率生效时,分轨用升采样率后的 48k 源,频带更宽) ----
                    bool didAi = false;
                    if (wantSep || wantRemaster)
                    {
                        tmpWav = System.IO.Path.Combine(EngineService.TempRoot, $"alh_demucs_{Guid.NewGuid():N}.wav");
                        EngineService.RegisterTempFile(tmpWav);
                        Log("转为 44.1kHz 立体声 WAV...");
                        AudioStatus.Text = $"正在准备: {item.Name}(转为 44.1kHz 立体声)...";
                        await AudioService.ConvertToWav44kAsync(srsApplied ? srsWav! : item.Path, tmpWav, _cts.Token);
                        // 【B6 · 2026-09-23】这里只是在**尝试** DML:建会话失败就自动改 CPU 会话,所以文案不许断言
                        // "正在用显卡加速" —— 说"显卡加速中"而实际跑在 CPU 上就是假话(本轮核查发现的第 3 处)。
                        // 没有显卡加速(未选显卡或本机没有可用显卡)时直接改用 CPU,状态行同样如实说明。
                        string accel = aiGpu
                            ? "优先显卡加速,本机撑不住时自动改用 CPU"
                            : "CPU 较慢:约 1.5 分钟/分钟音频,可先离开本页处理其它任务";
                        Log($"AI 分轨处理中({accel}...)");
                        AudioStatus.Text = $"AI 分离中({accel}): {item.Name}...";
                        // 【一次分轨】输出 4 轨(人声=轨3,伴奏=原曲−人声,其他1/2=轨1/2)——增强和分离共用,不重复推理
                        aiDir = System.IO.Path.Combine(EngineService.TempRoot, $"alh_ai_{Guid.NewGuid():N}");
                        System.IO.Directory.CreateDirectory(aiDir);
                        var stemBase = System.IO.Path.Combine(aiDir, "stems");
                        var vWav = stemBase + "_人声.wav";
                        var aWav = stemBase + "_伴奏.wav";
                        var o1Wav = stemBase + "_其他1.wav";
                        var o2Wav = stemBase + "_其他2.wav";
                        // 推理写出前先注册:中途退出/取消也由统一清理兜底
                        EngineService.RegisterTempFile(vWav);
                        EngineService.RegisterTempFile(aWav);
                        EngineService.RegisterTempFile(o1Wav);
                        EngineService.RegisterTempFile(o2Wav);
                        await AudioEnhanceService.SeparateAsync(tmpWav, stemBase + ".wav", 7,
                            aiGpu ? aiGpuIndex : -1, 100f, prog, _cts.Token);   // 选卡则 DML,否则 CPU

                        // ===== 最终输出:链式——升采样率(上游已作用)/增强(效果并入),最终文件只由「AI分离」决定 =====
                        if (wantSep)
                        {
                            if (demucsSel == 1)   // 提取人声(增强并入:人声链优化)
                            {
                                Log("AI 分离完成(人声)" + (wantRemaster ? ",应用增强(人声优化)" : "") + ",应用降噪/音色调整并转换 " + ext + "(" + aiOutRate + "Hz) ...");
                                AudioStatus.Text = "分离完成,转换输出(人声)...";
                                var src = vWav;
                                if (wantRemaster)
                                {
                                    var sw = System.IO.Path.Combine(aiDir, "opt_v.wav");
                                    EngineService.RegisterTempFile(sw);
                                    await AudioService.OptimizeStemAsync(vWav, sw, true, srSel, prog, _cts.Token);
                                    src = sw;
                                }
                                await ExportAsync(src, paths.ForEffect("人声"), aiOutRate);
                            }
                            else if (demucsSel == 2)   // 去人声(卡拉OK伴奏)(增强并入:伴奏链优化)
                            {
                                Log("AI 分离完成(伴奏)" + (wantRemaster ? ",应用增强(伴奏优化)" : "") + ",应用降噪/音色调整并转换 " + ext + "(" + aiOutRate + "Hz) ...");
                                AudioStatus.Text = "分离完成,转换输出(伴奏)...";
                                var src = aWav;
                                if (wantRemaster)
                                {
                                    var sw = System.IO.Path.Combine(aiDir, "opt_a.wav");
                                    EngineService.RegisterTempFile(sw);
                                    await AudioService.OptimizeStemAsync(aWav, sw, false, srSel, prog, _cts.Token);
                                    src = sw;
                                }
                                await ExportAsync(src, paths.ForEffect("伴奏"), aiOutRate);
                            }
                            else if (demucsSel == 3)   // 分离两文件 → "音频名_分离"文件夹(人声/伴奏各走各的优化链)
                            {
                                Log("AI 分离完成(两文件)" + (wantRemaster ? ",应用增强(人声/伴奏分别优化)" : "") + ",应用降噪/音色调整并转换 " + ext + "(" + aiOutRate + "Hz) ...");
                                AudioStatus.Text = "分离完成,转换输出(人声+伴奏 两个文件)...";
                                var sv = vWav;
                                var sa = aWav;
                                if (wantRemaster)
                                {
                                    var ov = System.IO.Path.Combine(aiDir, "opt_v.wav");
                                    var oa = System.IO.Path.Combine(aiDir, "opt_a.wav");
                                    EngineService.RegisterTempFile(ov);
                                    EngineService.RegisterTempFile(oa);
                                    await AudioService.OptimizeStemAsync(vWav, ov, true, srSel, prog, _cts.Token);
                                    await AudioService.OptimizeStemAsync(aWav, oa, false, srSel, prog, _cts.Token);
                                    sv = ov;
                                    sa = oa;
                                }
                                var (vocals, accompaniment) = paths.ForSeparation();
                                await ExportAsync(sv, vocals, aiOutRate);
                                await ExportAsync(sa, accompaniment, aiOutRate);
                            }
                            else   // demucsSel == 4 自定义组合:按各轨音量混合成 1 个文件(升采样率/增强作为效果并入)
                            {
                                // 勾选要输出的轨(bitmask 1=人声 2=伴奏 4=其他1 8=其他2):进循环前已快照并校验非空
                                int mask = customMask;
                                var stems = new (string path, double gain, string nm)[]
                                {
                                    (vWav, volV, "人声"),
                                    (aWav, volA, "伴奏"),
                                    (o1Wav, volO1, "其他1"),
                                    (o2Wav, volO2, "其他2"),
                                };
                                var sel = new System.Collections.Generic.List<(string path, double gain, string nm)>();
                                for (int i = 0; i < 4; i++) if ((mask & (1 << i)) != 0) sel.Add(stems[i]);
                                Log("AI 分离完成(自定义组合):调音量" + (wantRemaster ? "+增强(人声/伴奏分别优化)" : "") + ",混合所选轨道...");
                                AudioStatus.Text = "分离完成,按音量混合中...";
                                // 每轨:音量滑块 → (增强)人声链/伴奏链优化 → 求和限幅 → 1 个文件
                                var work = new System.Collections.Generic.List<string>();
                                foreach (var s in sel)
                                {
                                    var gWav = System.IO.Path.Combine(aiDir, "stem_g_" + s.nm + ".wav");
                                    EngineService.RegisterTempFile(gWav);
                                    await AudioService.MixWavsAsync(new System.Collections.Generic.List<string> { s.path },
                                        gWav, prog, _cts.Token, new double[] { s.gain });
                                    var cur = gWav;
                                    if (wantRemaster)
                                    {
                                        var oWav = System.IO.Path.Combine(aiDir, "stem_o_" + s.nm + ".wav");
                                        EngineService.RegisterTempFile(oWav);
                                        await AudioService.OptimizeStemAsync(gWav, oWav, s.nm == "人声", srSel, prog, _cts.Token);
                                        cur = oWav;
                                    }
                                    work.Add(cur);
                                }
                                var mixWav = System.IO.Path.Combine(aiDir, "custom.wav");
                                EngineService.RegisterTempFile(mixWav);
                                await AudioService.MixWavsAsync(work, mixWav, prog, _cts.Token, null);
                                Log("应用降噪/音色调整并转换 " + ext + "(" + aiOutRate + "Hz) ...");
                                await ExportAsync(mixWav, paths.ForEffect("自定义"), aiOutRate);
                            }
                        }
                        else if (wantRemaster)
                        {
                            // 无分离:增强 = 整曲(人声/伴奏分别优化后重混),只出 1 个「_增强」文件(升采样率作为效果已在上游)
                            Log("增强:人声/伴奏分别优化,重新混音...");
                            AudioStatus.Text = $"增强中(人声/伴奏优化重混): {item.Name}...";
                            var mixWav = System.IO.Path.Combine(aiDir, "remix.wav");
                            EngineService.RegisterTempFile(mixWav);
                            await AudioService.RemasterAsync(vWav, aWav, mixWav, srSel, prog, _cts.Token);
                            Log("增强完成,应用降噪/音色调整并转换 " + ext + "(" + aiOutRate + "Hz) ...");
                            await ExportAsync(mixWav, paths.ForEffect("增强"), aiOutRate);
                        }
                        // 清理临时文件
                        try { System.IO.File.Delete(tmpWav); } catch { }
                        try { System.IO.Directory.Delete(aiDir, true); } catch { }
                        didAi = true;
                    }

                    // ---- ③ 升采样率只在"单独勾选"时输出「_升采样率」文件;与分离/增强一起时作为效果并入不单独出 ----
                    if (srsApplied && !wantSep && !wantRemaster)
                    {
                        Log("升采样率输出:应用降噪/音色调整并转换 " + ext + "(48000Hz) ...");
                        AudioStatus.Text = $"升采样率完成,转换输出: {item.Name}...";
                        await ExportAsync(srsWav!, paths.ForEffect("升采样率"), aiOutRate);
                    }
                    if (srsApplied)
                    {
                        try { System.IO.File.Delete(srsWav!); } catch { }
                    }

                    // ---- ④ 无任何 AI 生效时的普通增强(降噪/音色/裁剪) ----
                    if (!srsApplied && !didAi)
                    {
                        await ExportAsync(item.Path, paths.ForEffect("增强"));
                    }
                    item.IsDone = true;
                    item.Status = "✅ 完成";
                    item.Display = item.Name + "  (已处理)";
                    done++;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    Log("⚠ 已取消");
                    break;
                }
                catch (Exception ex)
                {
                    fail++;
                    item.IsDone = false;
                    item.Status = "❌ 失败:" + ex.Message.Split('\n')[0];
                    item.Display = item.Name + "  (失败)";
                    Log($"失败: {item.Name} — {ex.Message.Split('\n')[0]}");
                    AppLogger.Error($"音频处理失败: {item.Name}", ex);
                }
                finally
                {
                    // 每个文件无论成功/失败/取消都清掉本次临时 WAV、分轨目录与残留输出;
                    // 已注册到 EngineService.RegisterTempFile 的路径同时由退出清理兜底。
                    try { if (rawWav != null && System.IO.File.Exists(rawWav)) System.IO.File.Delete(rawWav); } catch { }
                    try { if (srsWav != null && System.IO.File.Exists(srsWav)) System.IO.File.Delete(srsWav); } catch { }
                    try { if (tmpWav != null && System.IO.File.Exists(tmpWav)) System.IO.File.Delete(tmpWav); } catch { }
                    try { if (aiDir != null && System.IO.Directory.Exists(aiDir)) System.IO.Directory.Delete(aiDir, true); } catch { }
                }
                AudioProgress.Value = (done + fail) * 100.0 / total;
            }
        }
        // 【2026-12-01 全面自检】这里原来只有 try + finally,没有 catch:循环体里的界面写法
        // (Log / StatusChanged / AudioStatus.Text / AudioProgress.Value)全在内层单文件 try 之外,
        // 一旦处理中切页让预览对象被释放、或列表被清空,异常就穿过 async void 直接把进程带走 ——
        // 而且用户正在跑批处理,损失最大。补一层 catch:记日志、把状态行改成中断,任务不再继续。
        catch (Exception ex)
        {
            AppLogger.Error("音频处理中断", ex);
            Log($"✗ 处理中断:{ex.GetType().Name} {ex.Message.Split('\n')[0]}");
            try { AudioStatus.Text = "✗ 处理中断:" + ex.Message.Split('\n')[0]; } catch { }
            try { StatusChanged?.Invoke("音频处理已中断"); } catch { }
            return;
        }
        finally
        {
            cancelled |= _cts?.IsCancellationRequested == true;
            _running = false;
            _cts?.Dispose();
            _cts = null;
            UpdateListButtons();
        }

        string result = cancelled ? "已停止" : "处理完成";
        AudioStatus.Text = $"{result}，成功 {done} 个，失败 {fail} 个";
        Log(AudioStatus.Text);
        if (outputs.Count == 0) return;
        try
        {
            bool multipleDirs = outputs.Select(Path.GetDirectoryName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
            var directory = multipleDirs ? outputDir : Path.GetDirectoryName(outputs[0]);
            var files = outputs.Take(8).Select(f => "· " + (multipleDirs ? f : Path.GetFileName(f)));
            var heading = directory == null ? "各源文件所在目录" : directory;
            var dlg = new ContentDialog
            {
                Title = result,
                Content = new TextBlock
                {
                    Text = $"成功 {done} 个，失败 {fail} 个\n输出目录　{heading}\n\n{string.Join("\n", files)}"
                        + (outputs.Count > 8 ? $"\n共 {outputs.Count} 个文件" : ""),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
                PrimaryButtonText = directory == null ? "打开首个文件夹" : "打开输出文件夹",
                CloseButtonText = "关闭",
                XamlRoot = XamlRoot,
            };
            var (shown, choice) = await SafeDialog.TryShowAsync(dlg, "音频处理结果");
            if (shown && choice == ContentDialogResult.Primary)
            {
                if (multipleDirs && outputDir != null) ProcessStartHelper.OpenFolder(outputDir);
                else ProcessStartHelper.OpenSelect(outputs);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("显示音频输出结果失败", ex);
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        AppLogger.UserAction("音频:点击「强制结束」");
        Log("用户点击「强制结束」,正在停止...");
        _cts?.Cancel();
    }
}
