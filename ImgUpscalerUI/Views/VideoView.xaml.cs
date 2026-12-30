// 【2026-11-16 清理】本文件有 6 处 CS0162:用户明确停用的旧实现(实时缩放、裁切、烘焙对比片等),保留是为了以后一行恢复入口;
// 它们结构上包在 try/catch 里,整段删会破坏大括号配对,故在此显式关掉该告警。
#pragma warning disable CS0162
// VideoView.xaml.cs — 视频超分 + 补帧 + 裁剪板块
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Storage.Pickers;
using AlhPro.Core;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI;

namespace ALHPro.Views;

/// <summary>视频列表项:缩略图 + 名称 + 信息 + 裁剪状态(支持 UI 自动刷新)。</summary>
public sealed class VideoItem : System.ComponentModel.INotifyPropertyChanged
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string BaseInfo { get; init; } = "";
    public double Duration { get; set; }

    private BitmapImage? _thumb;
    public BitmapImage? Thumb
    {
        get => _thumb;
        set { _thumb = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumb))); }
    }

    // 裁剪范围(秒);0=未裁剪
    private double _trimStart;
    private double _trimEnd;
    public double TrimStart { get => _trimStart; set { _trimStart = value; RaiseTrim(); } }
    public double TrimEnd { get => _trimEnd; set { _trimEnd = value; RaiseTrim(); } }

    // 单独指定的输入帧率(null=用原帧率/偏移)
    private double? _customFps;
    public double? CustomFps { get => _customFps; set { _customFps = value; RaiseTrim(); PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditText))); } }

    // 探测到的原帧率文本(用于显示/恢复)
    private string _fpsProbe = "";
    /// <summary>探测到的源分辨率(0 = 还没探到)。**只用于界面提示**(如补帧兼容性预检),
    /// 由已有的探测流程写入 —— 不许在 UI 回调里现跑 ffprobe(那会卡界面)。</summary>
    public int ProbeWidth { get; set; }
    public int ProbeHeight { get; set; }

    public string FpsProbe
    {
        get => _fpsProbe;
        set
        {
            _fpsProbe = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsProbe)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditText)));
        }
    }

    // 是否为可变帧率(VFR)素材:加入列表时后台探测;True 时 Info 标注 + 自动启用 VFR 拆帧
    private bool? _isVfr;
    internal bool VfrKnown => _isVfr.HasValue;
    internal void ResetVfr() => _isVfr = null;
    public bool IsVfr
    {
        get => _isVfr == true;
        set
        {
            _isVfr = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsVfr)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(VfrBadgeVisibility)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Info)));
        }
    }

    public Microsoft.UI.Xaml.Visibility VfrBadgeVisibility
        => IsVfr ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    // 列表项帧率编辑框文本(暂存输入,点"保存"后正式应用)
    private string? _draftFps;
    public string FpsEditText
    {
        get => CustomFps?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
            ?? _draftFps ?? FfprobeFps.Display(FpsProbe);
        set
        {
            _draftFps = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditText)));
        }
    }

    /// <summary>把暂存输入正式应用到 CustomFps。</summary>
    public void CommitFps()
    {
        // 未编辑该行（_draftFps 为 null）时保留现有 CustomFps，避免清空批量统一设置。
        if (_draftFps is null) return;
        if (string.IsNullOrWhiteSpace(_draftFps))
            CustomFps = null;
        else if (double.TryParse(_draftFps, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var f) && double.IsFinite(f) && f > 0)
            CustomFps = f;
        _draftFps = null;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditText)));
    }

    /// <summary>清空暂存输入(恢复显示原帧率)。</summary>
    public void ClearDraft()
    {
        _draftFps = null;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditText)));
    }

    // 单独调整模式下的帧率编辑行可见性(由视图统一控制)
    private Microsoft.UI.Xaml.Visibility _fpsEditVisibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility FpsEditVisibility
    {
        get => _fpsEditVisibility;
        set { _fpsEditVisibility = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditVisibility))); }
    }

    // 帧率编辑框锁定:保存/统一应用后 true(只能看,想改先点「恢复」解锁)
    private bool _fpsEditEnabled = true;
    public bool FpsEditEnabled
    {
        get => _fpsEditEnabled;
        set { _fpsEditEnabled = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditEnabled))); }
    }

    // 处理进度(0-100)与状态小字,处理时显示在列表项上
    private double _progress;
    public double Progress
    {
        get => _progress;
        set { _progress = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Progress))); }
    }

    private bool _isProcessing;
    public bool IsProcessing
    {
        get => _isProcessing;
        set { _isProcessing = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsProcessing))); }
    }

    private bool _isDone;
    /// <summary>已完成(项目变灰):默认不再处理;点「重新激活」按钮调起。</summary>
    public bool IsDone
    {
        get => _isDone;
        set
        {
            _isDone = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsDone)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DoneItemOpacity)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ReRunBtnVisibility)));
        }
    }

    /// <summary>已完成项变暗(灰掉),未完成的正常。</summary>
    public double DoneItemOpacity => _isDone ? 0.45 : 1.0;

    /// <summary>「重新激活」按钮:仅已完成(灰)时显示;且必须是真实视频项(有路径),压制空列表/幽灵项浮出「删除」。</summary>
    public Microsoft.UI.Xaml.Visibility ReRunBtnVisibility
        => _isDone && !string.IsNullOrEmpty(Path) ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility ProgressVisibility
        => IsProcessing ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusText))); }
    }

    // 处理完成后的输出信息(帧率/分辨率/大小)
    private string _outputInfo = "";
    public string OutputInfo
    {
        get => _outputInfo;
        set { _outputInfo = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(OutputInfo))); }
    }

    // 预计剩余时间(处理中显示,如"预计剩余 12:34")
    private string _etaText = "";
    public string EtaText
    {
        get => _etaText;
        set { _etaText = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(EtaText))); }
    }

    /// <summary>本视频开始处理的时间(ETA 估算基准)。</summary>
    public DateTime StartTime { get; set; }

    /// <summary>是否还有未执行的任务(暂停时判断能否删除:未处理且未开始才算)。</summary>
    public bool IsPending => !IsProcessing && Progress <= 0 && StatusText.Length == 0;

    public bool IsTrimmed => TrimStart > 0.1 || (Duration > 0 && TrimEnd > 0.1 && TrimEnd < Duration - 0.1);

    public Microsoft.UI.Xaml.Visibility TrimBadgeVisibility
        => IsTrimmed ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public string Info
    {
        get
        {
            var parts = new System.Collections.Generic.List<string> { BaseInfo };
            if (IsTrimmed)
                parts.Add($"已裁剪 {VideoView.FormatTime(TrimStart)}~{VideoView.FormatTime(TrimEnd)}");
            // 帧率显示改由下方醒目的"有效输入帧率"徽标承担(随模式/偏移/手动实时联动),此处不再重复。
            return string.Join(" · ", parts);
        }
    }

    private void RaiseTrim()
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Info)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TrimBadgeVisibility)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FpsEditText)));
    }

    // 有效输入帧率(视图按"默认/偏移/单独调整"模式实时计算并回填):随滑条/模式/手动值联动刷新,预览更直观。
    private double? _effFps;
    public void SetEffFps(double? v)
    {
        if (Math.Abs((_effFps ?? 0) - (v ?? 0)) < 0.0001) return;
        _effFps = v;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(EffFpsText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(EffFpsVisibility)));
    }
    public string EffFpsText => _effFps is > 0 ? $"帧率 {_effFps.Value:0.##}" : "";
    public Microsoft.UI.Xaml.Visibility EffFpsVisibility
        => _effFps is > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>IsProcessing 变化时同步进度条可见性;开始时重置 ETA。</summary>
    public void SetProcessing(bool on)
    {
        if (on) { StartTime = DateTime.Now; EtaText = ""; }
        IsProcessing = on;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ProgressVisibility)));
    }

    // ---- 重复帧预览(轻量预估+全文分析) ----
    private double _dupRatioPct;
    public double DupRatioPct { get => _dupRatioPct; set { _dupRatioPct = value; RaiseDup(); } }
    private double _contentFps;
    public double ContentFps { get => _contentFps; set { _contentFps = value; RaiseDup(); } }
    public System.Collections.Generic.List<VideoService.DupSegInfo> DupSegs { get; set; } = new();
    private string _dupSummary = "";
    public string DupSummary { get => _dupSummary; set { _dupSummary = value; RaiseDup(); } }
    private string _dupBadgeText = "";
    public string DupBadgeText { get => _dupBadgeText; set { _dupBadgeText = value; RaiseDup(); } }
    private Microsoft.UI.Xaml.Visibility _dupBadgeVisibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility DupBadgeVisibility { get => _dupBadgeVisibility; set { _dupBadgeVisibility = value; RaiseDup(); } }
    private Microsoft.UI.Xaml.Media.SolidColorBrush? _dupBadgeBrush;
    public Microsoft.UI.Xaml.Media.SolidColorBrush? DupBadgeBrush { get => _dupBadgeBrush; set { _dupBadgeBrush = value; RaiseDup(); } }

    private void RaiseDup()
    {
        var e = new System.ComponentModel.PropertyChangedEventArgs(nameof(DupRatioPct));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DupBadgeText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DupBadgeVisibility)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DupBadgeBrush)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DupSummary)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Info)));
    }

    /// <summary>写入重复帧画像 → 更新徽标文本/颜色/可见性。</summary>
    public void SetDupProfile(VideoService.DupProfile p)
    {
        DupRatioPct = p.DupRatioPct;
        ContentFps = p.ContentFps;
        DupSegs = p.Segs;
        DupSummary = p.Summary;
        double dup = p.DupRatioPct;
        // 徽标口吻:"内容≈20fps(删67%)"——先说结果(去重后内容多少帧率),括号里是删了多少,
        // 普通用户一看就懂;没有内容帧率时才退回只显示重复百分比。
        string badge = p.ContentFps > 0.5
            ? $"内容≈{p.ContentFps:0.#}fps(删{dup:0}%)" + (p.Estimated ? "·预估" : "")
            : $"重复≈{dup:0}%" + (p.Estimated ? "·预估" : "");
        if (p.Estimated)
        {
            DupBadgeText = badge;
            DupBadgeBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x6C, 0x5C, 0xE7));   // 紫(预估)
        }
        else
        {
            DupBadgeText = badge;
            var (r, g, b) = dup >= 30 ? (0xD9, 0x53, 0x4F) : dup >= 12 ? (0xE8, 0xA3, 0x3D) : (0x3F, 0xA4, 0x5A);
            DupBadgeBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)r, (byte)g, (byte)b));
        }
        DupBadgeVisibility = dup > 0.5 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class VideoView : UserControl
{
    internal void RefreshProVisibility()
    {
        ProFeatureGate.RefreshCombo(UnifiedVideoModelCombo);
        ProFeatureGate.RefreshCombo(InterpModelCombo);
        ProFeatureGate.RefreshCombo(DedupModelCombo);
        ProFeatureGate.RefreshCombo(QualityCombo);
        BlurRepairRow.Visibility = ProFeatureGate.EntryVisibility;
    }

    private bool _enginesOk = true;
    private string _enginesMissing = "";
    private double _effStart;
    private double _effLen = 3.0;
    private double _effDuration;
    private double _effRealLen;
    private double _effTimelineSpan = 30.0;
    private bool _effTooShort;
    private bool _effBusy;
    private bool _savingPreview;
    private bool _zmOn;
    private bool _zmWant;
    private string? _zmWantPath;
    private Rect? _baseClipPrev;
    private CancellationTokenSource _pageProbes = new();
    private CancellationTokenSource? _previewLoad;
    private int _previewLoadGen, _paramRev;
    private bool _loadingPreview;
    private double _effResultStart, _effResultLen;
    private double PlaybackStart => _effHasResult ? _effResultStart : _effStart;
    private double PlaybackLength => _effHasResult ? _effResultLen : _effRealLen;
    private string? _previewColor;

    private void CancelPreviewLoad()
    {
        ++_previewLoadGen;
        ++_tlThumbToken;
        _previewLoad?.Cancel();
        _previewLoad?.Dispose();
        _previewLoad = null;
        _loadingPreview = false;
    }

    private void BeginPreviewLoad()
    {
        CancelPreviewLoad();
        _previewLoad = CancellationTokenSource.CreateLinkedTokenSource(_pageProbes.Token);
        _previewColor = null;
        _loadingPreview = true;
    }
    private double _zmScale = 1.0;
    private double _zmCx = 0.5;
    private double _zmCy = 0.5;
    private string? _zmLoadedPath;
    private bool _zmDragging;
    private double _zmDragX;
    private double _zmDragY;
    private double _zmOrigCx;
    private double _zmOrigCy;
    private bool _zoomUiSync;
    private int _zoomPixW;
    private int _zoomPixH;
    private double _zoomZ = 1.0;
    private bool _keepZoomOnce;
    private bool _zoomPanning;
    private uint _zoomPanPointerId;
    private double _zoomPanDragX;
    private double _zoomPanDragY;
    private double _zoomPanStartH;
    private double _zoomPanStartV;
    private double _zoomScale = 1.0;
    private double _zoomPanX;
    private double _zoomPanY;
    private double _splitterContentX = double.NaN;
    private int _zoomPct;
    private bool _panDragging;
    private double _panStartX;
    private double _panStartY;
    private double _panOrigX;
    private double _panOrigY;
    private bool _viewSyncing;
    private bool _effHasResult;
    private string? _effForPath;
    private double _effResultFps;
    private string _muteStateKey = "";
    private bool _loopSeg = true;
    private long _cmpLastWrapAt;
    private long _bothLastWrapAt;
    private long _splitLastWrapAt;
    private long _bothRestartAt;
    private long _splitUiTick;
    private long _cmpWatchdogUiTick;
    private bool _bothWrapArmed = true;
    private double _bothLastLRel = -1.0;
    private double _bothLastRRel = -1.0;
    private bool _splitWrapArmed = true;
    private double _splitLastBRel = -1.0;
    private bool _cmpWrapArmed = true;
    private double _cmpLastEffRel = -1.0;
    private double _cmpLastSrcRel = -1.0;
    private bool _effDirty;
    private DispatcherTimer? _autoPreviewTimer;
    private readonly AlhPro.Core.SeekCoalescer _seeks = new AlhPro.Core.SeekCoalescer(110L, 900L);

    // 收起或关闭运动模糊时仍保存调好的值，只有处理快照和估时需要考虑开关。
    private MotionBlurSettings CurrentBlurOptions => new(BlurAlgorithmCombo.SelectedIndex,
        (int)BlurRateSlider.Value, (int)BlurBlendSlider.Value, BlurDirectionCombo.SelectedIndex);

    private MotionBlurSettings SelectedBlur => BlurToggle?.IsChecked == true ? CurrentBlurOptions : default;
    private const string CpuBlurMessage = VideoService.CpuBlurMessage;

    private void ApplyBlurOptions(MotionBlurSettings blur)
    {
        BlurAlgorithmCombo.SelectedIndex = blur.HighQuality ? 1 : 0;
        BlurRateSlider.Value = blur.Rate;
        BlurBlendSlider.Value = blur.Blend;
        BlurDirectionCombo.SelectedIndex = (int)blur.Direction;
    }

    private bool HasVideoWork => UpscaleToggle.IsChecked == true || InterpToggle.IsChecked == true
        || DedupCheck.IsChecked == true || SelectedBlur.Active;
    /// <summary>预览入口统一门槛：非忙碌、素材不短于 2.5 秒、有效片段不短于 1.99 秒。</summary>
    private bool CanRunPreview => !_effBusy && !_savingPreview && !_loadingPreview && HasVideoWork && !_effTooShort && _effRealLen >= 1.99;

    /// <summary>预览覆盖层是否真的可见且宿主页面已加载（避免隐藏/离页后后台自动预览、起播或出声）。</summary>
    private bool IsPreviewOverlayActive
    {
        get
        {
            try
            {
                return VideoPreviewOverlay != null
                    && VideoPreviewOverlay.Visibility == Visibility.Visible
                    && IsLoaded
                    && !IsHiddenByAncestor(VideoPreviewOverlay);
            }
            catch
            {
                return false;
            }
        }
    }
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seekTimer;
    private volatile bool _cmpSeekDrag;
    private long _seekQuietUntil;
    private bool UserSeeking => _cmpSeekDrag || Environment.TickCount64 < System.Threading.Volatile.Read(ref _seekQuietUntil);
    private bool _splitHandleDrag;
    private long _bothUiTick;
    private bool _cmpSeekHooked;
    private long _playReqAt;
    private int _seekEvtCount;
    private int _seekDoCount;
    private bool _compareMode;
    private double _compareSplit = 0.5;
    private long _splitDragTick;
    private bool _dividerDrag;
    private MediaPlaybackSession? _observedCompareSession;
    private bool _cmpSeekSync;
    private long _cmpUiTick;
    private long _splitterTouchTick;
    private RectangleGeometry? _playerClip;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _cmpWatchdog;
    private long _maskAlignAt;
    private int _maskAlignTries;
    private bool _maskAlignBusy;
    private CancellationTokenSource? _effCts;
    private string? _effOutPath;
    private string? _effStarted;
    private string? _effLoadedPath;
    private bool _effAutoPlay;
    private const int ViewOriginal = 0;
    private const int ViewEffect = 1;
    private const int ViewBoth = 2;
    private const int ViewSplit = 3;
    private string? _cmpClipPath;
    private bool _cmpClipReady;
    private int _cmpClipW;
    private int _cmpClipH;
    private int _resNativeW;
    private int _resNativeH;
    private string _resNativeLogged = "";
    private string? _cmpSplitPath;
    private bool _cmpSplitReady;
    private double _cmpSplitBaked = 0.5;
    private string? _cmpSegPath;
    private double _cmpSegOffset;
    private int _cmpSplitW;
    private int _cmpSplitH;
    private int _cmpLoadedW;
    private int _cmpLoadedH;
    private bool _cmpSingle;
    private bool _cmpClipRendering;
    private int _cmpClipPct;
    private long _cmpClipGen;
    private CancellationTokenSource? _cmpCts;
    private double _cmpPendingSeek;
    private bool _cmpPendingPlay;
    private long _effGen;
    private readonly object _cmpBakeLock = new object();
    private int _cmpBakePendingPct = -1;
    private readonly Dictionary<int, string> _cmpSplitCache = new Dictionary<int, string>();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _cmpSplitDebounce;
    private double _cmpRate = 1.0;
    private bool _previewMuted = true;
    private long _cmpPosEvents;
    private bool _cmpSyncBranchEntered;
    private string _cmpSyncAction = "未触发";
    private long _groundLogAt;
    private long _cmpPosLastAt;
    private long _rateWrites;
    private long _bothSyncLogAt;
    private readonly AlhPro.Core.PreviewPairClock _bothClock = new();
    private long _splitClipLogAt;
    private readonly AlhPro.Core.PreviewPairClock _compareClock = new();
    private int _ptlDrag;
    private readonly List<Image> _tlThumbImgs = new List<Image>();
    private int _tlThumbToken;
    private DispatcherTimer? _cmpTimer;
    private bool _cmpUserPlaying = true;
    private long _cmpWrapAt;
    private long _cmpRestartAt;
    private int _cmpStoppedTicks;
    private bool _cmpSegPlayedToEnd;
    private long _rateSkip;
    private MediaPlayer? _origMpCache;
    private MediaPlaybackSession? _origSessionCache;
    private MediaPlayer? _cmpPosMpCache;
    private bool _origHalfLeft;
    private string _cmpSrcSpec = "";
    private string _cmpOutSpec = "";
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;
    private int _lastViewMode;
    private ulong _lastWheelTs;
    private string? _effOrigClipPath;
    private bool _instantPairActive;
    private bool _hasPendingResume;
    private double _pendingResumeRelSec;
    private bool _pendingResumePlaying = true;
    private long _bothSyncSuppressUntil;
    private double _prevDragGrabOffsetSec;
    private double _prevDragFixedEndSec;
    private long _lastPrevScrubSeekAt;
    private long _origSegLastWrapAt;
    private bool _barOnOriginal;
    private MediaPlaybackSession? _barSession;
    private MediaPlayer? _barMpCache;
    private TypedEventHandler<MediaPlaybackSession, object>? _barPosHandler;
    private TypedEventHandler<MediaPlaybackSession, object>? _barStateHandler;
    private TypedEventHandler<MediaPlayer, object>? _barOpenedHandler;
    private bool _barSyncOn;
    private TypedEventHandler<MediaPlayer, object>? _effOpenedHandler;
    private MediaPlayerElement? _srcPlayer;
    private MediaPlayerElement? _resPlayer;
    private Grid? _srcHost;
    private Grid? _resHost;
    private string? _srcLoadedPath;
    private string? _resLoadedPath;
    private long _viewGen;
    private long _lastRefHealAt;
    private long _playT0;
    private long _playT1;
    private long _playT2;
    private bool _playWatch;
    private string _playTag = "";
    private EventHandler<object>? _frameTick;
    private readonly double[] _framePos0 = new double[4];
    private long _frameWatchDeadline;
    private bool _frameLogged;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _cmpBarTimer;
    private bool _maskSplitActive;
    private double _maskPad;
    private double _maskVw;
    private double _maskVh;
    private string _maskGeoLogged = "";
    private string? _previewLoadedPath;
    private bool _maskSplitPlaying;
    private string? _maskOnPath;
    private MediaTimelineController? _tlCtrl;
    private long _psHintTick;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _previewBusyTimer;
    private double _panX;
    private double _panY;
    private bool _zoomApplyQueued;
    private bool _bothMode;
    private bool _bothSyncScroll;
    private bool _bothPanning;
    private uint _bothPanPointerId;
    private double _bothPanDragX;
    private double _bothPanDragY;
    private double _bothPanStartH;
    private double _bothPanStartV;
    private DispatcherTimer? _bothTimer;
    private bool _bothWheelHooked;
    private bool _bothSizeHooked;
    private string _bothSrcL = "";
    private string _bothSrcR = "";
    private bool _bothUserPlaying;
    private string _bothLogOnce = "";
    private bool _splitMode;
    private double _splitRatio = 0.5;
    private bool _splitDragging;
    private DispatcherTimer? _splitTimer;
    private bool _splitUserPlaying;
    private string _splitSrcL = "";
    private string _splitSrcR = "";
    private long _spaceToggleAt;
    private bool _twoFileBoth;
    private bool _twoFileWant;
    private string? _twoFileSrc;
    private string? _twoFileProc;
    private double _splitFramePadX;
    private double _splitFrameVw;
    private RectangleGeometry? _splitClipTop;
    private RectangleGeometry? _splitClipBottom;
    private bool _splitFrameWaitBusy;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _previewCtrlTimer;
    private double _trimStart;
    private double _trimEnd;
    private double _duration;
    private int _trimDrag;
    private bool _dupOpen;
    private int _previewViewMode = 2;


    private const int TimelineThumbCount = 12;
    private bool UseSelectedRangeBar => !_trimMode && !_effHasResult && string.IsNullOrEmpty(_effOutPath) && _effRealLen > 0.2;
    private bool HasAlignedOrigClip => !string.IsNullOrEmpty(_effOrigClipPath) && File.Exists(_effOrigClipPath);
    private double EffectiveOrigStart => HasAlignedOrigClip ? 0.0 : PlaybackStart;
    private string EffectiveOrigSourcePath => HasAlignedOrigClip ? _effOrigClipPath! : (_previewItem?.Path ?? "");
    private Grid? SplitOverlay;
    private Microsoft.UI.Xaml.Shapes.Rectangle? SplitLine;
    private Border? SplitGrip;

    private bool TlActive
    {
        get
        {
            if (_tlCtrl != null && !_cmpSingle)
            {
                if (_previewViewMode == 3 && _compareMode)
                {
                    if (_cmpSegPath == null)
                    {
                        return _maskSplitActive;
                    }
                    return true;
                }
            }
            return false;
        }
    }

    private static void QuietWarn(string tag, Exception ex)
    {
        try { AppLogger.Warn(tag + ": " + (ex?.Message ?? "")); } catch { }
    }

    private static Microsoft.UI.Xaml.Media.Brush? AppBrush(string key, DependencyObject? _ = null)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out object? o) && o is Microsoft.UI.Xaml.Media.Brush b) return b;
        }
        catch { }
        return null;
    }

    private bool _foldReady;
    #if DEBUG
    private static readonly bool TestKeepBar = Environment.GetEnvironmentVariable("ALH_TEST_KEEP_BAR") == "1";
    #else
    private static readonly bool TestKeepBar = false;
    #endif
    private readonly ObservableCollection<VideoItem> _videos = new();
    private bool _backupEngineApproved;   // 本次任务:用户已同意走备用引擎(ONNX,慢 20~60 倍)
    private bool _dupRefreshRun;   // 进入页面自动重估(防重复:每次页面实例只跑一次)

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct DEVMODEW
    {
        public short dmDeviceNameOffset;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);
    private readonly System.Collections.Generic.List<string> _failReasons = new();   // 本次任务每个失败项 + 原因(供完成弹窗展示)
    private bool _running;
    private long _lastUiTick;   // 进度回调节流:100ms 内只刷一次界面(防长视频每帧报告淹没 UI 线程)
    private CancellationTokenSource? _cts;
    private string? _customOutDir;
    private bool _suppressEvents;
    // 2026-12-08 深查：左栏下拉滚轮锁的“仍打开”记账（多个下拉依次打开时只有全部关闭才恢复外层滚动）。
    private readonly System.Collections.Generic.HashSet<Microsoft.UI.Xaml.Controls.ComboBox> _scrollLockOpenCombos = new();
    private bool _comboScrollLockHooked;
    private bool _settingsLoaded;   // LoadSettings 完成后才允许保存(防构造/加载期的 -1 值污染 video-settings.json)
    // 【启动进程退出修复 · 2026-09-14】XAML 解析是否已完成(解析期 = InitializeComponent() 还没返回)。
    //   InitializeComponent() 是**同步**加载 XBF:逐个元素创建 + 赋初值。只要元素在 XAML 里带了初值
    //   (IsChecked="True" / SelectedIndex="0" / Value=...),WinUI 就在赋值那一刻**同步**派发
    //   Checked/SelectionChanged/ValueChanged —— 而此刻"排在它后面"的控件**还没被创建**,事件链路里
    //   任何读那些控件的代码都是空引用。实测(带符号构建真启动,堆栈带行号):
    //     XAML:691 SmoothTimelineCheck IsChecked="True" → Options_Changed → OnOptionChanged()
    //     → UpdateOptions() → UpdateRunState() → VideoView.xaml.cs:528 `RunBtn.IsEnabled`
    //     (RunBtn 声明在 XAML:734,解析到 691 时还不存在)→ NullReferenceException
    //     → 异常从 IsChecked 的 setter 冒出 → WinUI 报 "Failed to assign to property
    //       'ToggleButton.IsChecked'" → XamlParseException 0x802B000A → 视频页加载失败
    //     → 进程退出码 0xC000027B(stowed exception)。
    //   (当时的触发源 SmoothTimelineCheck 已于 2026-09-15 从界面移除,但**同类风险依旧存在** ——
    //    例如 UpscaleToggle(XAML:41)仍带 IsChecked="True" + Options_Changed,故本标志位必须保留。)
    //   故:解析期一律不处理参数变化事件 —— 这样整条链路(含今后新增控件的读点)永远不会在控件没建好时
    //   被触发;InitializeComponent() 一返回就置 true,设置恢复与用户点勾选框/滑块/下拉的行为和日志完全不变。
    //   (为什么不用 _suppressEvents 的初值来挡:LoadSettings 有两条提前 return 的路径不会把它复位成 false,
    //    会让交互永久失效;本标志位在构造函数里无条件置 true,没有任何"忘了复位"的风险。)
    private bool _uiReady;
    // ===== 【2026-09-23 修】进页面那一刻的日志:控件还没进可视树,写 TextBlock.Text 会抛 E_POINTER =====
    // 【证据】每次"进入页面:视频处理"都紧跟一条
    //   `⚠ 界面刷新失败,已忽略并继续:视频日志追加/自动滚动 — NullReferenceException 0x80004003`
    //   (触发它的是紧随其后的那句 `倍率切换:放大档只用放大模型…` = 构造/恢复设置阶段的那次 Log)。
    // 【后果】① 诊断包每次启动都多一条看起来像故障的 WARN;② **那一行日志在屏幕上的日志框里是丢的**
    //   (文件日志有,界面没有) ⇒ 用户报"界面日志少一行"。
    // 【修法】进可视树之前先把日志行**缓冲**起来,Loaded 之后一次性补进文本框(内容不丢、也不再抛)。
    private readonly List<string> _pendingLogLines = new();
    private bool _uiLogReady;
    private VideoItem? _selected;
    // 「输入帧率」框里那个值是从哪个视频探测来的(null = 无来源/用户手填):
    // 用于在开始处理时识别"框里还留着上一个视频的帧率"的残留(输入帧率参与节奏换算,残留会算错结果)。
    private VideoItem? _inputFpsOwner;
    // 【任务 P】"用户刚点过的那个视频"(含已完成的)。列表是多选模式,点一个"已选中"的项会变成"取消选中",
    // 而选择变化回调在"没选中"时按设计清空帧率框 —— 记住它才能在取消选中的情况下仍显示它的帧率。
    // 该字段只在"列表清空 / 删掉该项 / 列表已不含它"时被清掉(清掉后框才允许为空)。
    private VideoItem? _lastClickedItem;
    private int _gpuCount;

    // ---- 暂停/恢复:暂停后停在下一个视频之前,可删除"未处理"的项目 ----
    private VideoService.VideoRunPause? _runPause;
    private bool _paused => _runPause?.Paused == true;
    private VideoItem[]? _runItems;   // 本次任务的快照(删除列表项不影响遍历)

    public VideoView()
    {
        _uiQueue = DispatcherQueue;
        this.InitializeComponent();
        _uiReady = true;   // XAML 解析已完成(此后所有控件都已创建);见 _uiReady 字段说明
        // 【2026-11-12】"拖到某一行上面没反应"的修法在 XAML:列表行(ItemTemplate 根 Grid)
        // 自己也挂一份拖放处理,事件在行上就被接住并 e.Handled,不会再冒泡成重复添加。
        // 【第 3 项】确保"DirectML 是否可用"这件事已经有结论(幂等兜底):
        // MainPage 的启动自检只在"存在超分 ONNX 模型(ESRGAN x4plus)"时才调用 EnsureDmlProbeAsync,
        // 而那台机器若只装了 waifu2x/动漫模型(视频超分实际用的就是它们),探测从未发生 →
        // DmlProbeCompleted 恒为 false → 视频页永远给不出"超分将落到 CPU"的醒目提示。
        // 本页自己补跑一次(后台线程,不阻塞 UI;MainPage 已跑过时立即返回),完成后再刷新内联提示。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await ALHPro.EsrganOnnxService.EnsureDmlProbeAsync().ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() => _ = RefreshVideoOutSpec());
            }
            catch { }
        });
        // 进入页面自动重估列表项的"内容≈Xfps"徽标:列表恢复/旧项目不会再"没有显示"
        // (预估只在"拖入列表"时触发,重启后旧项不重算 → 徽标空白;这里统一补上,后台串行,不卡界面)
        this.Loaded += async (_, _) =>
        {
            if (_pageProbes.IsCancellationRequested)
            {
                _pageProbes.Dispose();
                _pageProbes = new();
            }
            try { HookComboScrollLock(VideoLeftScroll); } catch { }
            // 【2026-09-23】到这一刻控件才真的在可视树里 ⇒ 允许写日志框,并把之前缓冲的行补齐。
            // 必须放在**最前面**(下面有 `if (_dupRefreshRun) return;` 的提前返回路径)。
            _uiLogReady = true;
            try { FlushPendingLogLines(); } catch { }
            // 设置页切换计算设备后会重新挂载视频页，即使素材探测已跑过也要刷新设备提示。
            UpdateBlurHint(InterpToggle.IsChecked == true, CurrentBlurOptions);
            // 【2026-11-12】提权运行时 Windows 会直接掐掉资源管理器拖入(光标是个叉),事件根本进不来,
            // 日志里也不会有任何一行 ⇒ 只能在这里主动说一句,否则用户只看到「拖不进去」。
            try
            {
                if (App.IsRunningElevated)
                    ShowDropHint("当前以管理员权限运行:Windows 会拦掉从资源管理器拖进来的文件。拖放想用,请关掉后用桌面快捷方式以普通权限打开;急用点上面的「添加视频」。");
            }
            catch { }
            if (_dupRefreshRun) return;
            _dupRefreshRun = true;
            try
            {
                foreach (var it in _videos.ToList())
                {
                    try { await ProbeDupAsync(it); } catch { }
                    await System.Threading.Tasks.Task.Delay(50);
                }
            }
            catch { }
            #if DEBUG
            await TestSeamOpenVideoAsync();
            #endif
        };
        // 【A5 · 切页自动停播】换到其它功能页时本页会被移出可视树：预览还开着就先隐藏/关停，
        // 释放四个播放器源并取消预览任务，避免后台继续解码、出声或留下打不开的死画面。
        this.Unloaded += (_, _) =>
        {
            try
            {
                // 【P1-2】离页/卸载时无论预览层是否还显示，都必须先停掉自动预览定时器并取消在飞的预览任务；
                // 原实现先判 overlay 是否可见再提前 return，导致 1.3s 后仍在后台启动完整预览编码/起播。
                FlushPendingSave();
                _pageProbes.Cancel();
                CancelPreviewLoad();
                try { _autoPreviewTimer?.Stop(); } catch { }
                try { _effCts?.Cancel(); } catch { }
                if (VideoPreviewOverlay?.Visibility != Visibility.Visible) return;
                VideoPreviewOverlay.Visibility = Visibility.Collapsed;   // 先藏：即使清理中途异常也不留死画面
                PreviewClose_Click(this, new RoutedEventArgs());
                AppLogger.Info("视频页离开:预览已关停并释放四个播放器源");
            }
            catch (Exception ex)
            {
                AppLogger.Info("视频页离开:预览清理失败(已忽略) " + ex.Message);
            }
        };
        // 日志区滚轮只滚日志(含 handledEventsToo:ScrollViewer 内部已处理也拦得到);
        // 滚到顶/底也吃掉滚轮,不带动外层页面滚动(用户习惯:鼠标在日志里滚动时"只滚日志")
        VideoLogScroll.AddHandler(Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((s, e) =>
            {
                if (e.Handled) return;
                try
                {
                    double delta = e.GetCurrentPoint(VideoLogScroll).Properties.MouseWheelDelta;   // >0=向上,<0=向下
                    double maxOff = VideoLogScroll.ScrollableHeight;
                    double target = Math.Max(0, Math.Min(maxOff, VideoLogScroll.VerticalOffset - delta));
                    VideoLogScroll.ChangeView(null, target, null, true);
                }
                catch { /* 布局未就绪时忽略 */ }
                e.Handled = true;
            }),
            handledEventsToo: true);
        // 新版监视器：滚轮缩放由 XAML 的 ZoomScroll_PointerWheelChanged / ZoomPane_PointerWheelChanged 直接接管。
        VideoList.ItemsSource = _videos;
        // Del 快捷键:全局(框选后焦点不在 VideoGridHost 内也能删;限定 ScopeOwner 会导致
        // 框选释放后 Del 失效)。排除输入框焦点(避免删文本时误删列表项)。
        // KeyboardAcceleratorPlacementMode=Hidden(宿主 UIElement 属性):
        // 关掉 Delete 键加速器的自动悬停提示(即"删除"浮字根源),快捷键仍生效。
        VideoGridHost.KeyboardAcceleratorPlacementMode =
            Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;
        var delAcc = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Delete };
        delAcc.Invoked += (_, e) =>
        {
            if (VideoPreviewOverlay?.Visibility == Visibility.Visible) { e.Handled = true; return; }
            if (IsTextInputFocused()) { e.Handled = false; return; }
            if (VideoList.SelectedItems.Count > 0)
            {
                RemoveVideo_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        };
        VideoGridHost.KeyboardAccelerators.Add(delAcc);

        // 屏幕刷新率探测:仅保留给提示用(2026-09-16 起「跟随屏幕刷新率」那一档已随下拉一起删除 ——
        // 用户要的是"两个单选按钮 + 一个输入框";这个数还用来在提示里提醒"填的值超过屏幕刷新率"）。
        try
        {
            var dm = new DEVMODEW { dmSize = (short)System.Runtime.InteropServices.Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, -1, ref dm) && dm.dmDisplayFrequency > 24)
                _screenHz = dm.dmDisplayFrequency;
        }
        catch { }
        UpdateComponentStatus();
        // 计算设备:统一在「设置」里选择(AppSettings.GpuIndex),页面不再显示下拉
        _gpuCount = GpuInfo.EngineDeviceCount;
        // 参数默认值(InitializeComponent 后设置,避免 XAML 解析期事件)
        DedupHiSlider.Value = 12;      // 手动-重复帧检测:默认=动漫模式参数(研究校准值)
        DedupLoSlider.Value = 5;
        DedupFracSlider.Value = 0.33;
        DedupSceneSlider.Value = 0.01; // 手动-画面变化阈值
        DedupSadSlider.Value = 3.0;    // 手动-帧差+SSIM:快筛阈值
        DedupSsimSlider.Value = 0.97;  // 手动-帧差+SSIM:SSIM 阈值
        DedupAlgoCombo.SelectedIndex = 0;
        // 【转场识别】勾选框保留(默认不勾);阈值滑条已删 ⇒ 这里没有要重置的阈值控件。
        // 【2026-12-21】导出码率：删除「自动」后默认档改为「高」(界面序号 2，存盘码 3)；极高/自定义码率为专业版占位项。
        QualityCombo.SelectedIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
        _lastFreeQualityIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
        FormatCombo.SelectedIndex = 0;
        CodecCombo.SelectedIndex = 0;   // 默认 H.264(必须在 InitializeComponent 后设置,否则解析期触发事件崩页面)
        // 【默认档位 = 自动(先体检素材)】⚠ **必须放在 LoadSettings() 之前** —— 2026-09-21 踩过:
        // 一开始把它写在 LoadSettings() 之后,于是每次启动都用"自动"覆盖用户恢复出来的档位,
        // 紧接着 OnOptionChanged 又把被覆盖的值写回 video-settings.json ⇒ **用户的档位被静默清掉**
        // (日志铁证:13:04:03 加载设置 → 13:04:04 写回 Strong=0)。默认值属于"初始化",不能跟在恢复之后。
        SetDenoiseStrengthIndex(AlhPro.Core.DenoiseStrengthOrder.Weak);
        LoadSettings();
        EnsureBuiltinPresets();   // 确保自带预设(画质通用增强)存在
        UpdateOptions();
        UpdateDropHint();
        // 视频降噪联动:未勾选「启用视频降噪」时,强度置灰禁用
        void SetDenoiseUi(bool on)
        {
            // 【注意】IsEnabled 定义在 Control 上,StackPanel 没有(2026-09-21 编译期直接提示错误 CS1061)⇒ 逐项设;
            // 容器只能改透明度(灰显)。
            foreach (var rb in new[] { DenoiseWeakRadio, DenoiseMediumRadio, DenoiseStrongRadio })
                if (rb != null) rb.IsEnabled = on;
            DenoiseStrongPanel.Opacity = on ? 1.0 : 0.5;
            DenoiseStrongLabel.Opacity = on ? 1.0 : 0.5;
        }
        DenoiseToggle.Checked += (_, _) => SetDenoiseUi(true);
        DenoiseToggle.Unchecked += (_, _) => SetDenoiseUi(false);
        SetDenoiseUi(DenoiseToggle.IsChecked == true);
        // 档位默认值已在 LoadSettings() **之前**设过(见那里的说明与踩坑记录);这里只刷新那行说明。
        // Item 28 Lane D：6 大模块勾选折叠 / 展开（FoldAnimator；首屏 instant 零闪烁）。
        try
        {
            FoldAnimator.Attach(UpscaleOptionsPanel);
            FoldAnimator.Attach(DenoiseOptionsPanel);
            FoldAnimator.Attach(PostOptionsPanel);
            FoldAnimator.Attach(BlurOptionsPanel);
            FoldAnimator.Attach(InterpOptionsPanel);
            FoldAnimator.Attach(DedupOptionsPanel);
            FoldAnimator.Attach(SceneOptionsPanel);
            SyncFoldPanels(instant: true);
            _foldReady = true;
        }
        catch (Exception exFold)
        {
            try { AppLogger.Warn("视频页折叠面板初始化失败:" + exFold.Message); } catch { }
        }
    }

    /// <summary>Item 28 Lane D：6 大模块「勾选即折叠展开」统一同步（走公共 FoldAnimator）。</summary>
    private void SyncFoldPanels(bool instant = false)
    {
        try
        {
            FoldAnimator.SetOpen(UpscaleOptionsPanel, UpscaleToggle?.IsChecked == true, instant);
            FoldAnimator.SetOpen(DenoiseOptionsPanel, DenoiseToggle?.IsChecked == true, instant);
            FoldAnimator.SetOpen(PostOptionsPanel, PostAdjustToggle?.IsChecked == true, instant);
            FoldAnimator.SetOpen(BlurOptionsPanel, BlurToggle?.IsChecked == true, instant);
            FoldAnimator.SetOpen(InterpOptionsPanel, InterpToggle?.IsChecked == true, instant);
            FoldAnimator.SetOpen(DedupOptionsPanel, DedupCheck?.IsChecked == true, instant);
            FoldAnimator.SetOpen(SceneOptionsPanel, InterpToggle?.IsChecked == true && SceneCheck?.IsChecked == true, instant);
        }
        catch (Exception ex)
        {
            try { AppLogger.Warn("视频页折叠同步失败:" + ex.Message); } catch { }
        }
    }

    /// <summary>「降噪强度」当前档位 = <see cref="AlhPro.Core.DenoiseStrengthOrder"/> 的序号
    /// (**0=弱 1=中 2=强**;Rev2 起自动档已下线)。没选中任何一项时按**弱**算(最轻的一档,不会白掉细节)。
    /// 【为什么是 IsChecked 而不是 SelectedIndex】控件是显式 StackPanel + 3 个单选项,档位直接读选中状态。</summary>
    private int DenoiseStrengthIndex()
        => DenoiseMediumRadio?.IsChecked == true ? AlhPro.Core.DenoiseStrengthOrder.Medium
         : DenoiseStrongRadio?.IsChecked == true ? AlhPro.Core.DenoiseStrengthOrder.Strong
         : AlhPro.Core.DenoiseStrengthOrder.Weak;

    /// <summary>设置「降噪强度」档位(传 <see cref="AlhPro.Core.DenoiseStrengthOrder"/> 的序号);越界值当「弱」。
    /// 【2026-09-21 自查修复 · 必读】上一版这里**漏了 `case Strong`** —— 传 2(强) 会掉进 default 被设成「弱」,
    ///   也就是"所有选了强的用户被静默降成弱" ✗。是迁移验收(存 3/Rev1 ⇒ 期望 2)把它抓出来的,
    ///   所以这条 switch 的三个 case 一个都不能少(有单测按"三档往返"钉住)。</summary>
    private void SetDenoiseStrengthIndex(int idx)
    {
        switch (idx)
        {
            case AlhPro.Core.DenoiseStrengthOrder.Weak: if (DenoiseWeakRadio != null) DenoiseWeakRadio.IsChecked = true; break;
            case AlhPro.Core.DenoiseStrengthOrder.Medium: if (DenoiseMediumRadio != null) DenoiseMediumRadio.IsChecked = true; break;
            case AlhPro.Core.DenoiseStrengthOrder.Strong: if (DenoiseStrongRadio != null) DenoiseStrongRadio.IsChecked = true; break;
            // Rev2:越界/未知值一律当最轻的「弱」(自动档已下线,不再有"什么都不选"的状态)
            default: if (DenoiseWeakRadio != null) DenoiseWeakRadio.IsChecked = true; break;
        }
    }

    /// <summary>三个档位单选项共用(等价于原来 RadioButtons 的 SelectionChanged → Combo_Changed)。
    /// Rev2 起没有"自动"档 ⇒ 不再需要刷新那行"自动会做什么"的说明。</summary>
    private void DenoiseStrong_Checked(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => OnOptionChanged();

    /// <summary>当前计算设备是否为核显(名字识别:Intel UHD / Iris / Intel(R) Graphics / AMD Radeon(TM) Graphics)。
    /// 用引擎真实枚举按 -g 编号取名字(不能用注册表顺序索引——AMD 核显+NVIDIA 独显双卡机上两者顺序相反)。</summary>
    private bool CurrentIsIntegratedGpu()
    {
        try
        {
            var idx = CurrentGpuId;
            if (idx < 0) return false;   // CPU 模式,不算核显
            var n = GpuInfo.GetEngineDeviceName(idx);
            if (n.Length == 0) return false;
            return GpuInfo.IsIntegratedGPU(n);
        }
        catch { }
        return false;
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

    /// <summary>焦点是否在文本输入控件上(此时 Del/PasDel 应交给输入框,不触发列表删除)。</summary>
    private bool IsTextInputFocused()
    {
        var f = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as Microsoft.UI.Xaml.DependencyObject;
        return f switch
        {
            TextBox or Microsoft.UI.Xaml.Controls.PasswordBox or Microsoft.UI.Xaml.Controls.RichEditBox => true,
            _ => false,
        };
    }

    private void UpdateComponentStatus()
    {
        var (ffmpeg, rife) = VideoService.CheckComponents();
        var parts = new System.Collections.Generic.List<string>
        {
            ffmpeg ? "ffmpeg ✓" : "ffmpeg ✗",
            rife ? "RIFE ✓" : "RIFE ✗",
        };
        var lines = new System.Collections.Generic.List<string> { "组件：" + string.Join(" · ", parts) };
        if (!ffmpeg) lines.Add("缺少 ffmpeg(视频处理必需)请放入 engines/ffmpeg/");
        if (!rife) lines.Add("缺少 RIFE(补帧必需)请放入 engines/rife/");
        CompStatus.Text = string.Join("\n", lines);
    }

    private void UpdateDropHint()
    {
        VideoDropHint.Visibility = _videos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 注意:不能折叠 ListView 也不能关 IsHitTestVisible——空列表还要能拖入(video 列表空时可拖)。
        // WinUI 空列表"幽灵项"悬停浮出模板「删除」按钮:用 FallbackValue=Collapsed 抑制(模板层)。
        // 若仍冒「删除」,根治需在模板层把该按钮绑定到一个"真实完成项才可见"的强条件(而非仅 IsDone)。
    }

    private void UpdateRunState()
    {
        // 【任务 M2 · 2026-09-13】去重可以单独跑(不超分、不补帧):只勾去重也允许开始处理。
        // 下游本来就支持"只去重导出"(拆帧→去重→按内容帧率合帧,时长不变),这里只是把入口放开。
        bool anyWork = HasVideoWork;
        // 【2026-09-16 用户裁决:帧率框不许留空】启动期(构造/恢复设置)还没填值时也先锁住按钮 + 给提示。
        // 与 RunBtn_Click 里那道拦截是同一个判据,两道都在:这里负责"让用户看得见为什么不能点",
        // 那里负责"已经点下去也要拦住"(用户可能先填了值再清空)。
        bool targetFpsMissing = InterpToggle.IsChecked == true && IsTargetFpsMode() && SelectedTargetFps() is null;
        RunBtn.IsEnabled = _videos.Count > 0 && !_running && anyWork && !targetFpsMissing;
        // 「预览效果」:同样要求至少启用一项处理(预览跑的就是这套参数);只要有视频就能点 ——
        // 没在右侧选中时会取第一个待处理的,并可在预览面板里直接换
        if (PreviewBtn != null)
            PreviewBtn.IsEnabled = _videos.Count > 0 && !_running && anyWork && !targetFpsMissing;
        if (RunHint != null)
        {
            bool showRunHint = _videos.Count > 0 && !_running && (!anyWork || targetFpsMissing);
            RunHint.Visibility = showRunHint ? Visibility.Visible : Visibility.Collapsed;
            if (showRunHint)
                RunHint.Text = targetFpsMissing && anyWork
                    ? "输出帧率选了「指定帧率」,请填一个目标帧率(如 60 / 120),或改回「按倍率」"
                    : "⚠ 至少启用一项处理(超分、补帧、去重或运动模糊)";   // 与 XAML 里的默认文案逐字一致
        }
        // 只勾去重(超分/补帧都关)时说明会导出什么:帧率变成内容帧率、时长不变
        if (DedupOnlyHint != null)
            DedupOnlyHint.Visibility = _videos.Count > 0 && !_running && anyWork
                && UpscaleToggle.IsChecked != true && InterpToggle.IsChecked != true && !SelectedBlur.Active
                ? Visibility.Visible : Visibility.Collapsed;
        // 耗时提示(黄色):启用耗时的功能时,提示处理时间会增加(开什么显示什么)
        if (SpeedHint != null)
        {
            var slow = new System.Collections.Generic.List<string>();
            bool interp = InterpToggle.IsChecked == true;
            if (UpscaleToggle.IsChecked == true) slow.Add("超分");
            if (interp && AlhPro.Core.InterpScaleMap.IsHighRate(CurrentScaleIndex())) slow.Add("高倍率补帧");
            if (interp && SceneCheck.IsChecked == true) slow.Add("转场识别");
            if (DenoiseToggle.IsChecked == true) slow.Add("视频降噪");
            if (SelectedBlur.Active && SelectedBlur.HighQuality) slow.Add("高质量运动模糊");
            if (PostAdjustToggle?.IsChecked == true
                && ((int)SharpenSlider.Value > 0 || (int)ClaritySlider.Value > 0 || (int)UsmSlider.Value > 0
                    || (int)DetailSlider.Value > 0
                    || PostEdgeSlider.Value > 0))
                slow.Add("后处理");
            // 【2026-09-21 已删】原先这里还有两行:「运动模糊」「画面去抖」(果冻修复)。整块功能按用户要求删除。
            if (_videos.Count > 0 && slow.Count > 0 && anyWork && !_running)
            {
                SpeedHint.Text = $"{string.Join("、", slow)} 会增加处理时间。";
                SpeedHint.Visibility = Visibility.Visible;
            }
            else SpeedHint.Visibility = Visibility.Collapsed;
        }
        // 弱设备 + 未开兼容模式 → 显示黄字提示(建议开启);否则隐藏
        if (CompatHintPanel != null)
        {
            bool weak = SafeRender.IsWeakDevice && FastModeCheck.IsChecked != true;
            // 引擎兼容自检(不限 50 系):结论【一律以真机实测为准】,不按显卡型号猜。
            // · Real-ESRGAN:本机实测 ncnn 不可用 → 处理时会自动改用 ONNX 稳定引擎(视频页已无 waifu2x 可换)
            // · RIFE:补帧下拉现在是 v4.13 / v4.6 / v4.26 三支,三支本机实测都可用 ⇒ 不再需要按模型提示
            //   (v4.26 的唯一限制是 TTA 长时间无响应,那一项由 v426TtaBroken 在控件层置灰,不进这条兼容提示)
            string? compatMsg = null;
            bool upOn = UpscaleToggle.IsChecked == true;
            bool interpOn = InterpToggle.IsChecked == true;
            // 【以实测为准,不再按型号猜】只有真测出"本机 realesrgan ncnn 不可用"才提示;没测过不提示
            // (原先用 OldNcnnGpuRisky() → 50 系一律提示,而实际探测往往是能跑的,等于对用户说反话)
            int curGpuForCompat = CurrentGpuId;
            if (upOn && SelectedEngineIsReal
                && curGpuForCompat >= 0
                && EngineService.TryGetNcnnVerdict("realesrgan", curGpuForCompat) == false)
            {
                // 【2026-09-25】原来这里写"建议改用 waifu2x";视频页已移除它(且另一支 Real-CUGAN 也是
                // 官方 GPU 引擎,同卡大概率同样不可用)⇒ 如实说"会自动改用 ONNX 稳定引擎"。
                compatMsg = $"⚠ 本机实测「{EngineService.EngineLabel("realesrgan")}」无法用 GPU 加速,处理时会自动改用 ONNX 稳定引擎(兼容性更好)";
            }
            // 补帧那 4 支非 v4 老模型(动漫/高清/超高清/经典兼容)已下架 ⇒ 它们的"ncnn 不可用"提示条件恒不成立,整段已删。
            // 引擎兼容提示只留上面 realesrgan 那一条(它是唯一还可能实测失败的引擎;
            // RIFE 的三支 v4.13/v4.6/v4.26 都已通过本机实测)。
            // 【2026-09-16 用户裁决:全黑画面检测已删除 ⇒ 兼容性提示成为**唯一防线**】
            // 补帧这条链路上,已知会"静默出全黑画面"的组合必须在使用者**开始处理之前**就说清楚:
            //   ① 8K 级输入(实测 117/119 全黑)② RTX 50 系(Blackwell)③ 无独显 / Vulkan 不可用
            // 判据在 Core.InterpSizePolicy.JudgeEngineRisk(纯逻辑、有单测),和管线里那道预检**同源** ——
            // 界面说的和真跑时做的是同一件事,不会各说各话。
            if (compatMsg == null && interpOn)
            {
                try
                {
                    int pw = 0, ph = 0;
                    foreach (var v in _videos)
                        if (v.ProbeWidth > 0 && v.ProbeHeight > 0) { pw = v.ProbeWidth; ph = v.ProbeHeight; break; }
                    bool noVulkan;
                    // 【2026-10-17】"Vulkan 不可用"同样要等自检给出结论(旧写法把"还没测"当成"不可用",
                    // 于是启动早期会多出一条"补帧兼容性:无独显/Vulkan 不可用"的假警报)。
                    try { noVulkan = VulkanCheck.NoGpuDetected; } catch { noVulkan = false; }
                    var risk = AlhPro.Core.InterpSizePolicy.JudgeEngineRisk(pw, ph,
                        // 【2026-11-15】补帧黄字改成只看实测结论:50 系规则早就按实测路由了,
                        // 这里却还按型号一律提示 ⇒ 明明跑得通也挂一条"会出无效画面"的黄字(用户当场抓到)。
                        // 没测过(null)不提示;测过通过(true)不提示;只有真测出不可用(false)才提示。
                        ncnnAvailable: EngineService.TryGetEngineVerdictSummary("rife", AppSettings.GpuIndex),
                        gpuRiskyOldNcnn: noVulkan,
                        onnxModelAvailable: RifeOnnxService.Available());
                    if (risk.Warn)
                        compatMsg = risk.UseStableEngine
                            ? $"※ 补帧兼容性:{risk.Reason}(已自动改用稳定引擎)"
                            : $"⚠ 补帧兼容性:{risk.Reason}";
                }
                catch { }
            }
            if (compatMsg != null)
            {
                CompatHintPanel.Visibility = Visibility.Visible;
                if (CompatHint != null) CompatHint.Text = compatMsg;
                // 日志只记一次(提示条本身常显;避免切页面/点控件反复刷屏日志)
                if (!_compatWarnLogged)
                {
                    _compatWarnLogged = true;
                    AppLogger.Info(compatMsg);
                }
            }
            else
            {
                CompatHintPanel.Visibility = weak ? Visibility.Visible : Visibility.Collapsed;
                if (weak && CompatHint != null)
                {
                    // 【2026-10-17】不再硬编码「(核显/小显存/内存小)」:那是三类可能的合并说法,而这次误报
                    // 正是"只有一条理由、还把'还不知道'写成'没有 GPU'"。理由串由 Core 统一给,写什么就是什么。
                    string weakWhy = SafeRender.WeakDeviceReason;
                    CompatHint.Text = weakWhy.Length > 0
                        ? $"⚠ 检测到设备偏弱({weakWhy}),建议勾选「兼容模式」防止爆显存/卡顿。"
                        : "⚠ 检测到设备偏弱,建议勾选「兼容模式」防止爆显存/卡顿。";
                    if (!_compatWarnLogged)
                    {
                        _compatWarnLogged = true;
                        AppLogger.Info(weakWhy.Length > 0
                            ? $"⚠ 检测到设备偏弱({weakWhy}),建议勾选「兼容模式」防止爆显存/卡顿"
                            : "⚠ 检测到设备偏弱,建议勾选「兼容模式」防止爆显存/卡顿");
                    }
                }
            }
        }
        // 预览不接受暂停(_previewRun != null):按钮一律不可点,避免"点了没反应"
        PauseBtn.IsEnabled = _running && !_paused && _previewRun == null;
        ResumeBtn.IsEnabled = _running && _paused && _previewRun == null;
        UpdatePauseButtonVisual();
    }


    // 弱设备提示:一键开启「兼容模式」
    private void EnableCompatBtn_Click(object sender, RoutedEventArgs e)
    {
        FastModeCheck.IsChecked = true;      // 触发 Options_Changed → UpdateRunState 刷新,黄字自动消失
        Log("已为你开启「兼容模式」(弱设备保护)");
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

    // 暂停:当前批次(几秒~十几秒)跑完即停;暂停期间可删除未处理的项目
    private void PauseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_running || _paused || _previewRun != null || _cts?.IsCancellationRequested != false) return;
        _runPause?.Pause();
        VideoStatus.Text = "已暂停(进程已冻结,可点「恢复」继续)";
        Log("⏸ 已暂停:已冻结当前处理进程,点「恢复」从原处继续");
        UpdateRunState();
    }

    // 恢复:立即放行(解冻进程 + 放行等待的循环)
    private void ResumeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_running || !_paused || _previewRun != null) return;
        _runPause?.Resume();
        VideoStatus.Text = "继续处理...";
        Log("▶ 已恢复,继续处理");
        UpdateRunState();
    }

    /// <summary>是否已处理完(成功或失败),用于动态总进度/暂停删除判断。</summary>
    private static bool IsItemDone(VideoItem v)
        => v.Progress >= 100 || v.StatusText.StartsWith("✗");

    private bool _sceneFollowsBlur = true;

    // 只联动界面上的开关，预览、估时和导出用同一份可见设置。手动改过开关后不再联动。
    private void UpdateBlurSceneChoice(object sender)
    {
        if (!_uiReady || _suppressEvents) return;
        if (ReferenceEquals(sender, SceneCheck))
        {
            _sceneFollowsBlur = false;
            return;
        }
        if (!ReferenceEquals(sender, BlurToggle) && !ReferenceEquals(sender, InterpToggle)
            && !ReferenceEquals(sender, BlurRateSlider) && !ReferenceEquals(sender, BlurBlendSlider)) return;
        bool scene = MotionBlurRouting.SceneForBlur(_sceneFollowsBlur, SceneCheck.IsChecked == true,
            InterpToggle.IsChecked == true, SelectedBlur);
        if (scene == SceneCheck.IsChecked) return;
        _suppressEvents = true;
        try { SceneCheck.IsChecked = scene; }
        finally { _suppressEvents = false; }
    }

    // 所有参数变化统一刷新(CheckBox Checked/Unchecked 等 RoutedEventArgs 事件)
    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        UpdateBlurSceneChoice(sender);
        OnOptionChanged();
    }

    // 以下事件参数类型各不相同,XBF 反射连接要求精确签名,必须分别提供专用处理器:
    private void Slider_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        UpdateBlurSceneChoice(sender);
        OnOptionChanged();
    }

    /// <summary>按超分模型给「边缘增强」推荐强度(用户 2026-09-15 定的:v3 用 0.3,其它四支用 0.6)。
    /// 【依据】实测 1080p→2x 游戏帧:官方 animevideov3 边缘宽度 2.23px、强边缘对比 52.3,
    /// 加 0.3 档后 2.15px / 58.0(+11%),过冲 1.05%→1.40%;其它几支模型边缘本来就偏弱,
    /// 用 0.6 档:2.24→2.16px、56.6→69.3(+22%),过冲 1.23%→1.96%。
    /// 模型名走 Tag(realesr-animevideov3 / realesr-general-x4v3 / …),和管线用的是同一个字符串。
    /// 【2026-09-20 刻度改定标后同步】老刻度里"0.30 / 0.60 档"= 滑块 30 / 60;新刻度 100 = 安全上限 0.70
    /// ⇒ 等效值 0.30/0.70=43、0.60/0.70=86(画面强度与以前一模一样,只是刻度换了)。</summary>
    private static int RecommendedEdgeBoost(string? model)
        => model != null && model.Contains("animevideov3", StringComparison.OrdinalIgnoreCase) ? 43 : 86;

    /// <summary>切模型时把「边缘增强」带成推荐值。
    /// 【判据:当前值是不是"推荐值的集合"】等于 0 / 43 / 86 就认为用户没自定义过 → 跟着模型走;
    /// 其它数值(如用户手调成 45)一律保留。
    /// 【为什么不用"用户是否拖过滑条"的标记】实测踩坑:初始化/载入设置时会**程序化**给滑条赋 0,
    /// 那也会触发 Slider_Changed → 标记被误置 → 自动默认全被挡掉(真机 UIA 验证时发现切模型后仍是 0)。
    /// 现在改成只看数值,确定性强、与初始化顺序无关。</summary>
    private void ApplyRecommendedEdgeBoost()
    {
        if (PostEdgeSlider == null || VideoEsrganModelCombo == null) return;
        if (PostAdjustToggle?.IsChecked != true) return;
        var cur = (int)PostEdgeSlider.Value;
        if (cur != 0 && cur != 43 && cur != 86) return;      // 用户自定义过 → 不动(43/86 = 新刻度下的推荐档)
        var tag = (VideoEsrganModelCombo.SelectedItem as Microsoft.UI.Xaml.Controls.ComboBoxItem)?.Tag as string;
        var want = RecommendedEdgeBoost(tag);
        if (cur != want)
        {
            PostEdgeSlider.Value = want;
            // 【不许静默改参数 · 2026-10-16】这条自动改写原先一句日志都没有:用户反馈"边缘那个数一直在 86"
            //   时,日志里完全看不出是它干的(只看得到存盘值变成 86)。留一行痕,下次能一眼归因。
            Log($"边缘增强:跟随当前模型给推荐档 {want}(0/43/86 视为未自定义,可手动改)");
        }
    }

    private void Combo_Changed(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(sender, DedupModelCombo))
        {
            if (_suppressEvents) return;
            if (ALHPro.ProFeatureGate.IsProItem(DedupModelCombo.SelectedItem))
            {
                // “更多”只打开引导，沿用切换前的实际选项（含预设恢复的模式）。
                int previous = e.RemovedItems.Count > 0 ? DedupModelCombo.Items.IndexOf(e.RemovedItems[0]) : -1;
                _suppressEvents = true;
                try { DedupModelCombo.SelectedIndex = previous is >= 0 and <= 2 ? previous : 0; }
                finally { _suppressEvents = false; }
                ReleaseComboScrollLock(sender);
                _ = ALHPro.ProFeatureGate.ShowProDialogAsync(this.XamlRoot, "更多去重模式");
                return;
            }
        }
        if (!_suppressEvents && ReferenceEquals(sender, InterpModelCombo))
        {
            if (ALHPro.ProFeatureGate.IsProItem(InterpModelCombo.SelectedItem))
            {
                string name = ALHPro.ProFeatureGate.ExtractProDisplayName(InterpModelCombo.SelectedItem, "专业版补帧模型");
                _suppressEvents = true;
                try
                {
                    int back = (_lastFreeInterpModelIdx >= 0 && _lastFreeInterpModelIdx <= 2
                                && _lastFreeInterpModelIdx < InterpModelCombo.Items.Count
                                && !ALHPro.ProFeatureGate.IsProItem(InterpModelCombo.Items[_lastFreeInterpModelIdx]))
                        ? _lastFreeInterpModelIdx : 0;
                    InterpModelCombo.SelectedIndex = back;
                }
                finally { _suppressEvents = false; }
                ReleaseComboScrollLock(sender);   // 弹窗前先放锁：ContentDialog 抢焦点时 DropDownClosed 可能延后
                ModelTooltipMirror.Apply(InterpModelCombo);
                // 立即回滚、不触发 OnOptionChanged/不写任何设置；弹窗异常由统一包装兜底记日志。
                _ = ShowInterpProDialogSafeAsync(name);
                return;
            }
            if (InterpModelCombo.SelectedIndex >= 0) _lastFreeInterpModelIdx = InterpModelCombo.SelectedIndex;
        }
        if (!_syncingScaleModel) SyncScaleAndAnime4k(sender);
        ModelTooltipMirror.Apply(VideoEsrganModelCombo);
        ModelTooltipMirror.Apply(InterpModelCombo);
        // 【Rev9 · 2026-09-21 修】锁定/解锁会改模型下拉的选中项(插入临时项、恢复原选择)——
        // 那**不是**"用户换了模型",不许触发"推荐边缘增强":否则切一下 1x 就会把用户的后处理参数改掉
        // (真机验证时实测「边缘增强」被从 0 改成 86 ✗)。_syncingScaleModel 在联动期间为 true,正好当守卫。
        // 【2026-10-16 修 · 用户反馈"记住上次参数有问题:边缘那个数一直在 86"】还要排除"恢复设置/套预设"期:
        //   `ApplyVideoParams` 先回填 `PostEdgeSlider.Value = d.PostEdge`,**之后**才赋
        //   `VideoEsrganModelCombo.SelectedIndex`(含越界回退 0 那一句)—— 恢复的模型序号与下拉当前项不同时,
        //   那句赋值就会触发本函数;而 `ApplyVideoParams` 的两个调用点(`LoadSettings` 载入设置 /
        //   `ApplyPreset` 套预设)都在 `_suppressEvents = true` 块里。少了这个守卫,用户存下的 0 会被换成
        //   该模型的推荐档(非 animevideov3 → 86),紧接着 `SaveSettings()`/`OnOptionChanged` 又把它写回盘
        //   ⇒ 用户看到的是"永远是 86、关不掉",而且只在重启/套预设那一瞬间发生(所以很难归因)。
        //   回归测试:AlhPro.Tests.RememberParamsPresetTests.Restoring_settings_must_not_get_overwritten_by_the_recommended_edge_boost
        if (ReferenceEquals(sender, VideoEsrganModelCombo) && !_syncingScaleModel && !_suppressEvents) ApplyRecommendedEdgeBoost();
        OnOptionChanged();
    }

    /// <summary>点击补帧专业版占位项时的统一引导（try/catch + AppLogger.Warn，绝不写设置）。</summary>
    private async Task ShowInterpProDialogSafeAsync(string name)
    {
        try
        {
            await ALHPro.ProFeatureGate.ShowProDialogAsync(this.XamlRoot, name, "该补帧模型仅在 ALH Pro 专业版中内置与调优。");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("打开补帧专业版模型提示失败: " + ex.Message);
        }
    }

    private bool _syncingScaleModel;
    /// <summary>【金标专业版 · 2026-12-06】用户上一次选中的**免费**视频超分模型序号。
    /// 免费版下拉末尾有专业版占位项(pro:),用户点到它们时立即还原到这里 —— 不落盘、不改状态。</summary>
    /// <summary>【金标专业版 · 2026-12-06】用户上一次选中的**免费**补帧模型序号(同上)。</summary>
    private int _lastFreeInterpModelIdx = 0;
    /// <summary>用户上一次在"放大档(2x/3x/4x/自定义)"里选的模型序号 —— 从 1x 切回来时恢复它。</summary>
    private int _lastUpscaleModelIndex = -1;
    /// <summary>用户上一次在 1x 档里选的模型序号(Anime4K 或任意真实模型)—— 再切到 1x 时恢复它。</summary>
    private int _last1xModelIndex = -1;

    /// <summary>**按倍率决定哪些模型可选**(Item 33 放开 1x 全模型):
    ///   · 1x   ⇒ Anime4K 修复条目 + 所有真实模型都可用(真实模型按各自原生倍率超分后缩回原尺寸,与专业版同口径);
    ///   · 2x+  ⇒ 放大模型全可用,只隐藏 Anime4K 着色器条目;
    ///   · 1x 不再强制锁引擎/禁用 VideoEngineRadios(Real-CUGAN 模型在 1x 也可选);
    ///   · 切换倍率时当前选中项若仍可用则保留,不可用才自动切到该档"上次用的那支"(1x 优先 Anime4K,再首个可用项)并写日志。
    ///
    /// 【只改项自身的属性,不动集合】上一版往 Items 里增删过临时项,踩到 WinRT 的 E_INVALIDARG 直接把应用搞崩
    ///   (见 Anime4kWiringTests 的契约测试)。这里只对**已存在**的项设 Visibility/IsEnabled,永远不碰集合。</summary>
    private void UpdateModelScaleAvailability()
    {
        if (VideoEsrganModelCombo == null || VideoScaleRadios == null) return;
        bool is1x = VideoScaleRadios.SelectedIndex == 0;

        // 1x 不再强制把引擎锁到 Real-ESRGAN:所有真实模型(含 Real-CUGAN)都有 1x 缩回路线,
        // 引擎由当前选中的模型下拉(统一下拉的 free:0:* / free:1:*)决定;不再禁用 VideoEngineRadios。
        int count = VideoEsrganModelCombo.Items.Count;
        if (count == 0) return;
        bool IsUsableTag(string t)
            => is1x ? AlhPro.Core.Upscale1x.IsSelectableAt1x(t) : !AlhPro.Core.Upscale1x.Is1xEntry(t);

        for (int i = 0; i < count; i++)
        {
            if (VideoEsrganModelCombo.Items[i] is not Microsoft.UI.Xaml.Controls.ComboBoxItem it) continue;
            string tag = (it.Tag as string) ?? "";
            if (ALHPro.ProFeatureGate.IsProTag(tag))
            {
                ProFeatureGate.ApplyProItemVisibility(it);
                continue;
            }
            bool is1xEntry = AlhPro.Core.Upscale1x.Is1xEntry(tag);
            bool usable = is1x ? AlhPro.Core.Upscale1x.IsSelectableAt1x(tag) : !is1xEntry;
            // 【自审后的改法】不支持的项**直接隐藏**,不只是置灰 —— 用户抱怨"要滚过 8 个用不了的才看到能用的"。
            //   1x 下所有真实模型都可用 ⇒ 隐藏的只有 2x+ 下的 Anime4K 条目。
            //   隐藏只改项自己的 Visibility(不动集合 ⇒ 不会碰 WinRT 那个 E_INVALIDARG 的雷)。
            //   同时保留 IsEnabled/Opacity:万一某些 WinUI 版本对项 Visibility 不生效,至少还是"灰而不可选"。
            it.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
            it.IsEnabled = usable;
            it.Opacity = usable ? 1.0 : 0.35;
        }

        int cur = VideoEsrganModelCombo.SelectedIndex;
        bool curOk = cur >= 0 && cur < count
                     && VideoEsrganModelCombo.Items[cur] is Microsoft.UI.Xaml.Controls.ComboBoxItem cit
                     && !ALHPro.ProFeatureGate.IsProTag(cit.Tag)
                     && IsUsableTag((cit.Tag as string) ?? "");
        if (curOk)
        {
            // 记下"这一档上次用的是哪支"
            if (is1x) _last1xModelIndex = cur; else _lastUpscaleModelIndex = cur;
            SyncUnifiedVideoModelSelection();
            return;
        }

        // 当前这项在新倍率下不可用 ⇒ 换成该档上次用的那支(找不到就选第一个可用的)
        int want = is1x ? _last1xModelIndex : _lastUpscaleModelIndex;
        int pick = -1;
        if (want >= 0 && want < count
            && VideoEsrganModelCombo.Items[want] is Microsoft.UI.Xaml.Controls.ComboBoxItem wit
            && !ALHPro.ProFeatureGate.IsProTag(wit.Tag)
            && IsUsableTag((wit.Tag as string) ?? ""))
            pick = want;
        if (pick < 0 && is1x)
        {
            // 1x 的默认落点优先 Anime4K(最快、真不放大);用户主动选其他模型时上面的 curOk 会保留其选择。
            for (int i = 0; i < count; i++)
            {
                if (VideoEsrganModelCombo.Items[i] is Microsoft.UI.Xaml.Controls.ComboBoxItem ai
                    && !ALHPro.ProFeatureGate.IsProTag(ai.Tag)
                    && AlhPro.Core.Upscale1x.UsesAnime4kShader(ai.Tag as string))
                { pick = i; break; }
            }
        }
        if (pick < 0)
            for (int i = 0; i < count; i++)
                if (VideoEsrganModelCombo.Items[i] is Microsoft.UI.Xaml.Controls.ComboBoxItem ci
                    && !ALHPro.ProFeatureGate.IsProTag(ci.Tag)
                    && IsUsableTag((ci.Tag as string) ?? ""))
                { pick = i; break; }
        if (pick < 0) return;
        var before = (VideoEsrganModelCombo.SelectedItem as Microsoft.UI.Xaml.Controls.ComboBoxItem)?.Content?.ToString();
        VideoEsrganModelCombo.SelectedIndex = pick;
        var after = (VideoEsrganModelCombo.SelectedItem as Microsoft.UI.Xaml.Controls.ComboBoxItem)?.Content?.ToString();
        Log($"倍率切换:{(is1x ? "1x 档可用修复条目/真实模型" : "放大档只用放大模型")} —— 模型已自动从「{before}」切到「{after}」");
        SyncUnifiedVideoModelSelection();
    }

    /// <summary>兼容旧名(调用点见 Combo_Changed):现在只做"按倍率刷新模型可选性"。</summary>
    private void SyncScaleAndAnime4k(object sender)
    {
        if (_syncingScaleModel) return;
        _syncingScaleModel = true;
        try { UpdateModelScaleAvailability(); }
        finally { _syncingScaleModel = false; }
    }

    /// <summary>当前选中的引擎与模型(1x 提示/估算共用;兼容隐藏的 Real-ESRGAN / Real-CUGAN 两份下拉)。</summary>
    private (string Engine, string Model) CurrentEngineModelForDisplay()
    {
        if (SelectedEngineIsRealCugan)
            return (AlhPro.Core.RealCugan.EngineName,
                (VideoRealcuganModelCombo?.SelectedItem as Microsoft.UI.Xaml.Controls.ComboBoxItem)?.Tag as string
                ?? AlhPro.Core.RealCugan.DefaultTag);
        return ("realesrgan",
            (VideoEsrganModelCombo?.SelectedItem as Microsoft.UI.Xaml.Controls.ComboBoxItem)?.Tag as string
            ?? "realesr-animevideov3");
    }

    /// <summary>1x 档的倍率提示:跟着当前选中的引擎/模型说。
    /// Anime4K → 原分辨率着色器修复;其他模型 → 按原生倍率(2x 或 4x)超分后缩回原尺寸。</summary>
    private string OneXScaleHint()
    {
        var (eng, model) = CurrentEngineModelForDisplay();
        if (AlhPro.Core.Upscale1x.UsesAnime4kShader(model))
            return "1x 不放大:用 Anime4K 着色器在原分辨率修复+锐化";
        double sc = AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale(eng, model);
        return $"1x 不放大:本次按 {sc:0.##}x 超分后缩回原尺寸";
    }

    private static void SetScaleRadioEnabled(RadioButton rb, bool on)
    {
        if (rb == null) return;
        rb.IsEnabled = on;
        rb.Opacity = on ? 1.0 : 0.5;
    }

    /// <summary>用户上一次选中的免费导出画质档位（界面序号 0=低 1=中 2=高）。
    /// 点击金色专业版占位项（极高 / 自定义码率）时立即还原到这里，不写设置。</summary>
    private int _lastFreeQualityIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;

    // 码率下拉：极高 / 自定义码率为专业版占位项 —— 点击即回滚到上次免费档并弹出统一引导；
    // 自定义码率输入行永远是收起且禁用的（免费版不提供自定义码率）。
    private void QualityCombo_Changed(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (!_suppressEvents && ALHPro.ProFeatureGate.IsProItem(QualityCombo.SelectedItem))
        {
            string name = ALHPro.ProFeatureGate.ExtractProDisplayName(QualityCombo.SelectedItem, "专业版导出码率");
            _suppressEvents = true;
            try
            {
                int back = _lastFreeQualityIndex is >= 0 and <= 2
                    ? _lastFreeQualityIndex : AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
                QualityCombo.SelectedIndex = back;
            }
            finally { _suppressEvents = false; }
            if (BitrateRow != null) BitrateRow.Visibility = Visibility.Collapsed;
            if (BitrateBox != null) BitrateBox.Text = "";
            ReleaseComboScrollLock(sender);
            _ = ShowQualityProDialogSafeAsync(name);
            return;
        }
        if (QualityCombo.SelectedIndex is >= 0 and <= 2)
            _lastFreeQualityIndex = QualityCombo.SelectedIndex;
        // 自定义码率仅限专业版：无论何时都不展开输入行
        if (BitrateRow != null) BitrateRow.Visibility = Visibility.Collapsed;
        OnOptionChanged();
    }

    /// <summary>点击专业版导出画质档位时的统一引导（try/catch + AppLogger.Warn，绝不写设置）。</summary>
    private async Task ShowQualityProDialogSafeAsync(string name)
    {
        try
        {
            await ALHPro.ProFeatureGate.ShowProDialogAsync(this.XamlRoot, name, "极高画质与自定义码率为 ALH Pro 专业版专属导出选项。");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("打开导出码率专业版提示失败: " + ex.Message);
        }
    }

    // 自定义码率输入变化:内容有效则保存,无效提示但不拦截(运行前再校验)
    private void BitrateBox_TextChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
        => OnOptionChanged();

    /// <summary>解析自定义码率输入(Mbps);非法/空返回 0(0=未启用自定义码率)。</summary>
    private double ParseBitrate()
    {
        if (double.TryParse(BitrateBox.Text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v)
            && v >= 0.1 && v <= 200)
            return v;
        return 0;
    }

    private double ReadContentFps() =>
        double.TryParse(ContentFpsBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps)
            && double.IsFinite(fps) && fps > 0 ? fps : 0;

    private void ContentFpsSaveBtn_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        double fps = ReadContentFps();
        if (fps <= 0) { ContentFpsHint.Text = "请先填写有效数字"; return; }
        _saveTimer?.Stop();
        ContentFpsHint.Text = TrySaveSettings()
            ? $"已保存 {fps.ToString("R", CultureInfo.InvariantCulture)} fps"
            : "未能保存，请检查磁盘空间和写入权限。";
    }

    /// <summary>相位自动对齐:动漫/手动两个开关互通(同一设置,值相同不触发事件,无递归)。
    /// 用 Click(而非 Checked/Unchecked):Checked 会在 XAML 解析期/设置恢复期被赋值触发,
    /// 此时另一个控件可能尚未创建 → 空引用导致「视频页加载失败」(XamlParseException 0x802B000A 教训)。</summary>
    private void PhaseAlign_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        if (DedupPhaseAlignAnimeCheck == null || DedupPhaseAlignManualCheck == null) return;
        bool v = ReferenceEquals(sender, DedupPhaseAlignAnimeCheck)
            ? DedupPhaseAlignAnimeCheck.IsChecked == true
            : DedupPhaseAlignManualCheck.IsChecked == true;
        if (DedupPhaseAlignAnimeCheck.IsChecked != v) DedupPhaseAlignAnimeCheck.IsChecked = v;
        if (DedupPhaseAlignManualCheck.IsChecked != v) DedupPhaseAlignManualCheck.IsChecked = v;
        OnOptionChanged();
    }

    private void Text_Changed(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
    {
        // 用户手改「输入帧率」框 = 显式覆盖(要跟"程序探测来的值"区分开:探测值带 owner,
        // 开始处理时若发现 owner 不是本次要处理的视频就会被丢弃,手填值则原样保留)。
        // 必须判 _suppressEvents:程序写入(SetInputFpsText)同样会触发本回调。
        if (!_suppressEvents && ReferenceEquals(sender, InputFpsBox)) _inputFpsOwner = null;
        if (ReferenceEquals(sender, ContentFpsBox) && ContentFpsHint != null)
            ContentFpsHint.Text = "24 fps 的动画，一拍二填 12，一拍三填 8。";
        OnOptionChanged();
    }

    private void OnOptionChanged()
    {
        // 【启动进程退出修复 · 2026-09-14】XAML 解析期一律直接返回 —— 根因与证据见 _uiReady 字段说明。
        //   解析期(XBF 边创建边赋初值)派发的事件不能处理:此刻排在后面的控件还没建好,
        //   链路里读它们(RunBtn/PauseBtn/ResumeBtn/VideoList/SpeedHint… 都在 XAML 611 行之后)
        //   就是空引用,异常会从属性赋值里冒出来 → 整页加载失败 → 应用启动即崩。
        //   解析期不做参数联动/写盘是本页**既有语义**(修复前靠 InterpHint 哨兵拦掉 611 行之前的全部事件);
        //   本标志位把它变成"拦掉全部",于是新增控件再也不会引入这类进程退出。
        if (!_uiReady) return;
        if (_suppressEvents) return;
        // 【2026-12-21】原 InterpHint 哨兵已随视频页提示文案区一并移除；启动期仍由 _uiReady 拦截。
        // 【2026-09-17】预览页开着且已经跑出过成片时,左侧参数一改就提示"参数已改动 · 点重新预览"
        // (方法自身判空,不看预览页也安全)
        _paramRev++;
        MarkPreviewDirty();
        if (IsPreviewOverlayActive) UpdatePreviewDeck();
        // 处理中修改参数:只提示一次(本批是开始时快照,不追溯;避免刷屏)
        if (_cts != null && !_midRunWarned)
        {
            _midRunWarned = true;
            Log("⚠ 处理中修改了参数:本批已按「开始处理」时的快照执行,不追溯;新参数将在下次「开始处理」生效。");
        }
        UpdateOptions();
        UpdateAnimeFpsHint();   // 动漫档位变化 → 刷新"内容帧率≈X fps"提示
        UpdateVideoModelVisibility();   // 引擎切换 → 显示/隐藏对应引擎的模型下拉
        if (_foldReady) SyncFoldPanels();
        ScheduleSave();   // 参数记忆:变化后防抖写盘
    }

    // ===== 超分引擎:视频页**只剩两项** —— Real-ESRGAN(上,默认) / Real-CUGAN(下,2026-09-24 追加) =====
    // 【2026-09-25 用户裁定:视频页移除 waifu2x】原话「禁用吧 直接删掉在视频页面」。
    // 【为什么要这层映射】界面顺序按用户要求是 real 在上,但**存盘沿用旧约定**
    // (0=waifu2x、1=realesrgan、2=更早的 Real-CUGAN):老用户存过的选择不会被顺序调整翻转。
    // ⚠ 【Real-CUGAN 复活时的取值决策 · 2026-09-24】它**不用**历史值 2,而是用新值 3:
    //   历史值 2 从 v1.1.0 移除 Real-CUGAN 起就**一直被解释成 Real-ESRGAN**(见下面的 FromStored),
    //   若现在把 2 改解释回 Real-CUGAN,那些还存着 2 的老用户会在升级后**静默换引擎**
    //   (他们上次看到的是 Real-ESRGAN)—— 本仓库明令禁止静默换模型。所以:2 继续=Real-ESRGAN,Real-CUGAN=3。
    /// <summary>界面索引 → 存盘值(旧约定 + 追加 3=Real-CUGAN)。**真相在 `AlhPro.Core.EngineChoice`**
    /// (纯逻辑 + 单测);这里只保留转发,免得历史调用点改名。
    /// ⚠ 别再在这里写第二份 switch:它已经害过一次真机事故(见 VideoView 恢复设置处的守卫)。</summary>
    private static int EngineToStored(int uiIndex) => AlhPro.Core.EngineChoice.ToStored(uiIndex);
    /// <summary>存盘值(旧约定) → 界面索引。真相同样在 `AlhPro.Core.EngineChoice.FromStored`:
    /// `3 → Real-CUGAN`、`1` / **历史值 2** / 越界 一律 Real-ESRGAN,
    /// 而 **`0`(waifu2x)是显式迁移**到 Real-ESRGAN(视频页没这个档位了;恢复设置时会写日志)。</summary>
    private static int EngineFromStored(int stored) => AlhPro.Core.EngineChoice.FromStored(stored);
    /// <summary>当前选中的超分引擎名(**唯一来源**;界面索引 → 引擎名)。</summary>
    private string SelectedEngineName => AlhPro.Core.EngineChoice.EngineNameOf(VideoEngineRadios.SelectedIndex);
    /// <summary>当前选中的超分引擎是否是 Real-ESRGAN(界面上排第一个 = 索引 0)。</summary>
    private bool SelectedEngineIsReal => SelectedEngineName == "realesrgan";
    /// <summary>当前选中的是不是 Real-CUGAN(2026-09-24 追加;2026-09-25 起是最后一项)。</summary>
    private bool SelectedEngineIsRealCugan => SelectedEngineName == AlhPro.Core.RealCugan.EngineName;
    /// <summary>选 Real-ESRGAN / Real-CUGAN 显示各自的模型下拉;并确保默认选中首个模型。
    /// 【2026-09-25】waifu2x 那个模型下拉已随引擎项一起删除,这里不再有它的分支。</summary>
    private void UpdateVideoModelVisibility()
    {
        if (VideoEsrganModelCombo == null) return;
        // 【Rev9】1x 修复锁定期:模型框让位给"Anime4K 锁定牌",这里不许把它又显示回来
        // (原先无条件 `= waifu2x ? Collapsed : Visible`,会把锁定的牌面覆盖掉 ⇒ 用户看到的是普通下拉)。
        VideoEsrganModelCombo.Visibility = SelectedEngineIsReal ? Visibility.Visible : Visibility.Collapsed;
        // 【2026-09-24】Real-CUGAN 有自己的一份模型下拉(它的 Tag 是 `models-se:<降噪档>`,
        // 与 realesrgan 的模型名不同域,绝不能混进同一个下拉)。
        if (VideoRealcuganModelCombo != null)
        {
            VideoRealcuganModelCombo.Visibility = SelectedEngineIsRealCugan ? Visibility.Visible : Visibility.Collapsed;
            if (VideoRealcuganModelCombo.SelectedIndex < 0) VideoRealcuganModelCombo.SelectedIndex = 0;
        }
        // 确保各下拉有默认选中项(首次/恢复时)
        if (VideoEsrganModelCombo.SelectedIndex < 0) VideoEsrganModelCombo.SelectedIndex = 0;
        EnsureUnifiedVideoModelComboBuilt();
        SyncUnifiedVideoModelSelection();
    }

    private bool _unifiedVideoBuilt;
    private bool _syncingUnifiedVideo;
    private string _lastFreeUnifiedVideoKey = "free:0:0";

    private static ComboBoxItem MakeFreeUnifiedVideoItem(string label, string key, string tip)
    {
        var it = new ComboBoxItem { Content = label, Tag = key };
        ToolTipService.SetToolTip(it, tip);
        return it;
    }

    private void EnsureUnifiedVideoModelComboBuilt()
    {
        if (_unifiedVideoBuilt || UnifiedVideoModelCombo == null) return;
        _unifiedVideoBuilt = true;
        _syncingUnifiedVideo = true;
        try
        {
            UnifiedVideoModelCombo.Items.Clear();
            // 分组一：通用
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateGroupHeader("通用"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("通用 · general-x4v3（快）", "free:0:1",
                "通用 · general-x4v3（快）\n效果：通用轻量模型，速度快、显存占用低，适合长视频。\n性能：1080p 约 0.46 秒/帧。\n权重 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("通用 · wdn-x4v3（快）", "free:0:2",
                "通用 · wdn-x4v3（快）\n效果：官方通用模型，带去噪训练，细节保留略多。\n性能：与 general-x4v3 同档。\n权重 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("通用 · x4plus（慢）", "free:0:4",
                "通用 · x4plus（慢）\n效果：官方高画质通用模型，细节强但速度较慢。\n性能：1080p 约 15.9 秒/帧。\n权重 4x。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · Nomos8kSC（慢）", "4xNomos8kSC",
                "通用 · Nomos8kSC（慢）\n效果：通用高细节恢复，观感接近通用 · x4plus，权重体积约两倍。\n实现：RRDBNet / Nomos8k，官方 GPU 引擎。\n性能：1080p 约 13.5 秒/帧，仅适合图片或短片段。\n模型大小：66.8 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · LSDIR-C3（快）", "4xLSDIRCompactC3",
                "通用 · LSDIR-C3（快）\n效果：轻量快速，明显增强纹理与细节；速度与 general-x4v3 同档。\n实现：LSDIR Compact C3，官方 GPU 引擎。\n性能：1080p 约 0.33 秒/帧。\n模型大小：2.49 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · LSDIR-R3（快）", "4xLSDIRCompactR3",
                "通用 · LSDIR-R3（快）\n效果：与 LSDIR-C3 同族，纹理取向更稳，速度同档。\n实现：LSDIR Compact R3，官方 GPU 引擎。\n性能：1080p 约 0.55 秒/帧。\n模型大小：2.49 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · LSDIR-CR3（快）", "4xLSDIRCompactCR3",
                "通用 · LSDIR-CR3（快）\n效果：C3 与 R3 的折中，额外能扛一点噪点。\n实现：LSDIR Compact CR3，官方 GPU 引擎。\n性能：快速档，耗时随源分辨率变化。\n模型大小：2.49 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · LSDIR-N3（快）", "4xLSDIRCompactN",
                "通用 · LSDIR-N3（快）\n效果：给干净的高质量源用，不处理压缩块与噪点，纹理最自然；源带压缩痕迹时换 CR3。\n实现：LSDIR Compact N3，官方 GPU 引擎。\n性能：快速档，耗时随源分辨率变化。\n模型大小：2.49 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · LSDIR-v2（快）", "4xLSDIRCompactv2",
                "通用 · LSDIR-v2（快）\n效果：比初代细节稍多，取向接近 R3。\n实现：LSDIR Compact v2，官方 GPU 引擎。\n性能：快速档，耗时随源分辨率变化。\n模型大小：2.49 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · LSDIR 原版（快）", "4xLSDIRCompact",
                "通用 · LSDIR 原版（快）\n效果：本组里最保守的一支，细节最少但最不容易出怪纹。\n实现：LSDIR Compact 原版，官方 GPU 引擎。\n性能：快速档，耗时随源分辨率变化。\n模型大小：2.49 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · BSRGAN（慢）", "4xBSRGAN",
                "通用 · BSRGAN（慢）\n效果：与通用 · x4plus 同架构，对模糊、噪声、压缩等退化源更宽容；上游唯一带人像标签的档。\n来源：BSRGAN / KAIR 权重（Apache-2.0 / MIT）。\n性能：1080p 约 15.4 秒/帧。\n模型大小：33.4 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · RealPLKSR（慢）", "4xNomosWebPhotoRealPLKSR",
                "通用 · RealPLKSR（慢）\n效果：实拍人像与自然照片的细节和保真在本表内 PSNR 最高，耗时比 x4plus 快约 2.5 倍。\n来源：RealPLKSR / Nomos-v2（Apache-2.0 和 CC BY 4.0）。\n性能：1080p 约 6.1 秒/帧。\n模型大小：16.6 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("通用 · SPAN（快）", "4xNomosUni_span_multijpg",
                "通用 · SPAN（快）\n效果：通用快速档，训练覆盖 JPEG 压缩与轻度退化，适合已被压缩过的网络源。\n运行：使用稳定引擎。\n性能：1080p 约 0.54 秒/帧。\n模型大小：1.7 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));

            // 分组二：动漫
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateGroupHeader("动漫"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("动漫 · animevideov3（快）", "free:0:0",
                "动漫 · animevideov3（快）\n效果：官方动漫视频模型，本表最快的一档，适合动漫长视频。\n性能：1080p 约 0.26~0.30 秒/帧。\n模型大小：4.0 MB。\n权重 2x / 3x / 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("动漫 · x4plus-anime（慢）", "free:0:3",
                "动漫 · x4plus-anime（慢）\n效果：官方动漫插画模型，线条与平涂色块边缘最干净，适合静态图。\n性能：1080p 约 3.85 秒/帧。\n模型大小：9.0 MB。\n权重 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("动漫 · Real-CUGAN 保守（中）", "free:1:0",
                "动漫 · Real-CUGAN 保守（中）\n效果：保留原纹理为主，线条锐利、噪点压制强，适合干净或轻压缩动漫源。\n性能：1080p 2x 约 1.65 秒/帧。\n模型大小：25.4 MB。\n权重 2x / 3x / 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("动漫 · Real-CUGAN 不降噪（快）", "free:1:1",
                "动漫 · Real-CUGAN 不降噪（快）\n效果：线条锐利但不降噪，源里的噪点与压缩块会一起被放大。\n性能：与保守档同档，1080p 约 1.63~1.74 秒/帧。\n模型大小：25.4 MB。\n权重 2x / 3x / 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("动漫 · Real-CUGAN 强降噪（慢）", "free:1:2",
                "动漫 · Real-CUGAN 强降噪（慢）\n效果：噪点与压缩块压制最彻底，代价是部分纹理会被一起抹掉。\n性能：1080p 2x 约 1.61~1.65 秒/帧。\n模型大小：25.4 MB。\n权重 2x / 3x / 4x。"));
            UnifiedVideoModelCombo.Items.Add(MakeFreeUnifiedVideoItem("动漫 · Anime4K 修复（快）", "free:0:5",
                "动漫 · Anime4K 修复（快）\n效果：开源着色器，在原分辨率上做线条修复与锐化，不放大。\n性能：全部模型中最快；需要可用 Vulkan 显卡。\n着色器（无权重）。"));
            UnifiedVideoModelCombo.Items.Add(ALHPro.ProFeatureGate.CreateProComboItem("动漫 · HFA2k（快）", "4xHFA2k",
                "动漫 · HFA2k（快）\n效果：动漫线条与色块边缘最锐利，平涂区域也不会被抹平；文字与界面截图会被抹花，这类素材别选。\n实现：稳定引擎专用权重，固定走稳定引擎，装载约一秒。\n模型大小：67.1 MB。\n权重 4x。\nALH Pro Max 专业版专属模型，点击前往了解专业版。"));
        }
        finally { _syncingUnifiedVideo = false; }
    }

    private void SyncUnifiedVideoModelSelection()
    {
        if (UnifiedVideoModelCombo == null) return;
        EnsureUnifiedVideoModelComboBuilt();
        bool is1x = VideoScaleRadios?.SelectedIndex == 0;
        int eng = SelectedEngineIsRealCugan ? 1 : 0;
        int idx = eng == 1
            ? Math.Max(0, VideoRealcuganModelCombo?.SelectedIndex ?? 0)
            : Math.Max(0, VideoEsrganModelCombo?.SelectedIndex ?? 0);
        string wantKey = $"free:{eng}:{idx}";
        _syncingUnifiedVideo = true;
        try
        {
            int targetIdx = -1;
            for (int i = 0; i < UnifiedVideoModelCombo.Items.Count; i++)
            {
                if (UnifiedVideoModelCombo.Items[i] is not ComboBoxItem it) continue;
                string tag = (it.Tag as string) ?? "";
                // 保留分组标题的禁用状态和“隐藏专业版功能”计算出的可见性。
                if (tag.StartsWith("hdr:", StringComparison.Ordinal)) continue;
                if (ALHPro.ProFeatureGate.IsProTag(tag))
                {
                    ProFeatureGate.ApplyProItemVisibility(it);
                    continue;
                }
                bool is1xItem = tag == "free:0:5";
                // 1x 档放开全部免费模型(通用/动漫/Real-CUGAN/Anime4K);2x+ 只隐藏 Anime4K 条目。
                bool usable = is1x ? true : !is1xItem;
                it.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
                it.IsEnabled = usable;
                if (tag == wantKey) targetIdx = i;
            }
            if (targetIdx >= 0)
            {
                UnifiedVideoModelCombo.SelectedIndex = targetIdx;
                _lastFreeUnifiedVideoKey = wantKey;
            }
        }
        finally { _syncingUnifiedVideo = false; }
        ModelTooltipMirror.Apply(UnifiedVideoModelCombo);   // 收起态悬停：直接显示当前模型的完整说明
    }

    private void UnifiedVideoModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUnifiedVideo || _suppressEvents || UnifiedVideoModelCombo == null) return;
        if (UnifiedVideoModelCombo.SelectedItem is not ComboBoxItem it) return;
        string tag = (it.Tag as string) ?? "";
        if (tag.StartsWith("hdr:", StringComparison.Ordinal)) return;
        if (ALHPro.ProFeatureGate.IsProTag(tag))
        {
            string name = ALHPro.ProFeatureGate.ExtractProDisplayName(it, "专业版视频超分模型");
            SyncUnifiedVideoModelSelection();
            ReleaseComboScrollLock(sender);   // 弹窗前先放锁：ContentDialog 抢焦点时 DropDownClosed 可能延后
            _ = ALHPro.ProFeatureGate.ShowProDialogAsync(this.XamlRoot, name, "该视频超分模型仅在 ALH Pro 专业版中内置与调优。");
            return;
        }
        if (tag.StartsWith("free:", StringComparison.Ordinal))
        {
            var parts = tag.Split(':');
            if (parts.Length == 3 && int.TryParse(parts[1], out int eng) && int.TryParse(parts[2], out int idx))
            {
                _lastFreeUnifiedVideoKey = tag;
                _syncingUnifiedVideo = true;
                try
                {
                    if (VideoEngineRadios != null && VideoEngineRadios.SelectedIndex != eng)
                        VideoEngineRadios.SelectedIndex = eng;
                    if (eng == 1)
                    {
                        if (VideoRealcuganModelCombo != null && idx >= 0 && idx < VideoRealcuganModelCombo.Items.Count)
                            VideoRealcuganModelCombo.SelectedIndex = idx;
                    }
                    else
                    {
                        if (VideoEsrganModelCombo != null && idx >= 0 && idx < VideoEsrganModelCombo.Items.Count)
                            VideoEsrganModelCombo.SelectedIndex = idx;
                    }
                }
                finally { _syncingUnifiedVideo = false; }
            }
        }
        ModelTooltipMirror.Apply(UnifiedVideoModelCombo);
    }

    // 【2026-12-08 滚轮防振】下拉展开期间锁住左栏纵向滚动:弹层自己的 ScrollViewer 滚到底后,
    // 滚轮事件会继续传给外层左栏 ScrollViewer;左栏一滚,下拉框与弹层跟着移动,视觉上就是抖动/振动。
    // 关闭路径(选择某项、Esc、点外面)都会走 DropDownClosed;页面卸载时 Unloaded 再兜底恢复一次,
    // 避免左栏永久不能滚。这里只动 VerticalScrollMode,不碰弹层内部滚动,也不影响选择逻辑。
    // 【2026-12-08 深查】原来只锁 UnifiedVideoModelCombo;同栏补帧/去重/码率等下拉一样会把滚轮传给外层。
    // 现在给左栏内所有 ComboBox 挂同一组事件,并用“仍打开的下拉集合”记账:
    //   · 先开 A 再开 B 时,A 的关闭不会把 B 的锁提前放掉;
    //   · 只有全部关闭/卸载后才恢复 Auto,避免第二个下拉未防护或左栏被永久锁死。
    private void HookComboScrollLock(Microsoft.UI.Xaml.Controls.ScrollViewer? root)
    {
        if (root == null || _comboScrollLockHooked) return;
        _comboScrollLockHooked = true;
        foreach (var cb in FindVisualChildren<Microsoft.UI.Xaml.Controls.ComboBox>(root))
        {
            cb.DropDownOpened += ComboScrollLock_Opened;
            cb.DropDownClosed += ComboScrollLock_Closed;
            cb.Unloaded += ComboScrollLock_Unloaded;
        }
    }

    private static System.Collections.Generic.IEnumerable<T> FindVisualChildren<T>(
        Microsoft.UI.Xaml.DependencyObject root) where T : Microsoft.UI.Xaml.DependencyObject
    {
        int n = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit) yield return hit;
            foreach (var sub in FindVisualChildren<T>(child)) yield return sub;
        }
    }

    private void ComboScrollLock_Opened(object? sender, object e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.ComboBox cb) _scrollLockOpenCombos.Add(cb);
        if (VideoLeftScroll != null) VideoLeftScroll.VerticalScrollMode = ScrollMode.Disabled;
    }

    private void ComboScrollLock_Closed(object? sender, object e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.ComboBox cb) _scrollLockOpenCombos.Remove(cb);
        if (_scrollLockOpenCombos.Count == 0) RestoreVideoLeftScroll();
    }

    private void ComboScrollLock_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.ComboBox cb) _scrollLockOpenCombos.Remove(cb);
        if (_scrollLockOpenCombos.Count == 0) RestoreVideoLeftScroll();
    }

    /// <summary>金色专业版项会弹 ContentDialog;弹窗抢焦点时 DropDownClosed 可能延后/漏发。弹窗前主动释放该下拉的锁。</summary>
    private void ReleaseComboScrollLock(object? combo)
    {
        if (combo is Microsoft.UI.Xaml.Controls.ComboBox cb) _scrollLockOpenCombos.Remove(cb);
        if (_scrollLockOpenCombos.Count == 0) RestoreVideoLeftScroll();
    }

    private void UnifiedVideoModelCombo_DropDownOpened(object sender, object e) => ComboScrollLock_Opened(sender, e);

    private void UnifiedVideoModelCombo_DropDownClosed(object sender, object e) => ComboScrollLock_Closed(sender, e);

    private void UnifiedVideoModelCombo_Unloaded(object sender, RoutedEventArgs e) => ComboScrollLock_Unloaded(sender, e);

    private void RestoreVideoLeftScroll()
    {
        if (VideoLeftScroll == null) return;
        VideoLeftScroll.VerticalScrollMode = ScrollMode.Auto;
    }

    /// <summary>动漫去重档位 → 内容帧率提示:内容帧率 = 输入帧率 ÷ 拍N(31:0→2, 3, 2.5, 1.6, 4)。</summary>
    private void UpdateAnimeFpsHint()
    {
        try
        {
            if (AnimeFpsHint == null) return;
            double inFps = 30;
            var selected = _videos.Count > 0 && VideoList.SelectedIndex >= 0 && VideoList.SelectedIndex < _videos.Count
                ? _videos[VideoList.SelectedIndex] : null;
            if (selected != null && double.TryParse(selected.FpsProbe,
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pf) && pf > 0)
                inFps = pf;
            double n = DedupAnimeCombo.SelectedIndex switch { 0 => 2, 1 => 3, 2 => 2.5, 3 => 1.6, _ => 4 };
            double fc = inFps / n;
            AnimeFpsHint.Text = $"内容帧率 ≈ {fc:0.#} fps(输入 {inFps:0.##} fps ÷ 拍{n:0.##})";
        }
        catch
        {
            if (AnimeFpsHint != null) AnimeFpsHint.Text = "";
        }
    }

    // 参数写盘防抖(滑条拖动会高频触发 Options_Changed,合并为一次保存)
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _saveTimer;
    internal void FlushPendingSave()
    {
        if (_saveTimer?.IsRunning != true) return;
        _saveTimer.Stop();
        SaveSettings();
    }
    private void ScheduleSave()
    {
        _saveTimer ??= CreateSaveTimer();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateSaveTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(500);
        t.IsRepeating = false;
        t.Tick += (_, _) => SaveSettings();
        return t;
    }

    // ===== 「输出倍率」这一组按钮 = 6 档倍率 + 「指定帧率」共 7 项(2026-09-16 用户第三次反馈定稿)=====
    // 用户原话:「就是放在倍率下面 就和倍率一样的感觉」「不要这个多出来的界面 就像是多出来一个倍率的单选按钮
    // 输入框置灰 选择这个指定帧率的时候输入框可以输入 而不是多此一举的多一个选倍率和选指定的按钮」。
    // ⇒ **没有**单独的模式按钮组:那 7 个单选按钮里,前 6 个是倍率、第 7 个是「指定帧率」;
    //   下面的输入框选倍率时**置灰**、选中「指定帧率」时才可输入。
    // 【序号契约】0~5 = 2x/3x/4x/8x/12x/16x 与 Core.InterpScaleMap 同一张表(它有单测);
    //   6 = 指定帧率 —— **不许**把 6 丢给 InterpScaleMap(它会按越界落回 2x),一律走 CurrentScaleIndex()。
    private const int TargetFpsScaleIndex = 6;
    /// <summary>切到「指定帧率」之前用户选的那个真实倍率序号(0~5)。切回去用它还原,不丢用户的选择。</summary>
    private int _lastScaleIndex;
    /// <summary>显示器刷新率(初始化时探测;0 = 没探到)。**只用于提示**(提醒"填的值超过屏幕刷新率")。</summary>
    private int _screenHz;

    /// <summary>当前选中的补帧模型是不是「通用画质」系列(V4 = 下拉三项:0/1/2)。
    /// 【2026-09-24】第 3 项 rife-v4.26 也是 v4 架构(见 VideoService.IsV4Model)⇒ 一并算进来 ——
    /// 漏了它会让「指定帧率」被误判成不可用。</summary>
    private bool IsV4ModelSelected() => InterpModelCombo?.SelectedIndex is 0 or 1 or 2;

    /// <summary>「输出倍率」这组按钮当前代表的**真实倍率序号**(0~5)。
    /// 选中「指定帧率」(6)时返回用户上一个真实倍率 —— 因为那时倍率由目标帧率反推、这组按钮不再决定补帧倍率,
    /// 但"置灰但值保留"的语义要求我们记住它(用户切回来时还在)。</summary>
    private int CurrentScaleIndex()
    {
        int i = InterpScaleRadios?.SelectedIndex ?? 0;
        if (i == TargetFpsScaleIndex) return Math.Clamp(_lastScaleIndex, 0, 5);
        return i is >= 0 and <= 5 ? i : 0;
    }

    /// <summary>当前是不是选中了「指定帧率」那一项(控件缺失时按默认"没选"处理,防初始化期空引用)。</summary>
    private bool IsTargetFpsMode() => (InterpScaleRadios?.SelectedIndex ?? 0) == TargetFpsScaleIndex;

    /// <summary>选中的目标输出帧率(null = 没选「指定帧率」/ 框是空的 / 模型不支持)。
    /// **取值只此一处**,别在别处再解析控件。</summary>
    private double? SelectedTargetFps()
    {
        if (!IsTargetFpsMode()) return null;
        if (!IsV4ModelSelected()) return null;   // 老架构模型做不到任意目标帧率,按"没指定"处理(那一项也会被置灰)
        return double.TryParse(TargetFpsBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var tf) && double.IsFinite(tf) && tf > 0
            ? tf : null;
    }

    /// <summary>把保存的帧率值回填到界面:有效值 → 选中「指定帧率」+ 填进框;否则 → 回到上一个真实倍率。</summary>
    private void SetTargetFpsSelection(bool on, string? raw)
    {
        if (!on || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v <= 0)
        {
            if (TargetFpsBox != null) TargetFpsBox.Text = "";
            if (InterpScaleRadios != null && IsTargetFpsMode())
                InterpScaleRadios.SelectedIndex = Math.Clamp(_lastScaleIndex, 0, 5);
            return;
        }
        if (InterpScaleRadios != null) InterpScaleRadios.SelectedIndex = TargetFpsScaleIndex;
        if (TargetFpsBox != null) TargetFpsBox.Text = v.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>「指定输出帧率」下面那行提示:把"会自动补多少倍 / 大约输出多少"提前摆出来给用户看。
    /// 【口径与处理端同源】所需倍率**只调** `VideoPipeline.InterpScaleForTargetFps`(Core 里那一份);
    /// 这里不再自己算,免得界面说"自动 4x"、实跑却是别的倍率。
    /// 【为什么必须写倍率】用户的原话是"选 200 帧就自动补帧到 200 往上的倍率"—— 倍率是软件算的,不告诉他就等于黑箱。</summary>
    private void UpdateTargetFpsHint(bool interp, bool v4Model)
    {
        if (TargetFpsHint == null) return;
        var inv = CultureInfo.InvariantCulture;
        double? tf = interp ? SelectedTargetFps() : null;
        // 【模式 ≠ 有效值】选了「指定帧率」但框是空的(或填了非正数):必须提示,不能静默当"按倍率"跑 ——
        // 用户裁决"不能留空、总得有个值",所以这里把"还没填"当成待完成项明确写出来。
        if (tf is not > 0)
        {
            if (IsTargetFpsMode() && interp)
            {
                TargetFpsHint.Visibility = Visibility.Visible;
                TargetFpsHint.Text = $"⚠ 请填一个目标帧率(如 60 / {(_screenHz > 0 ? _screenHz.ToString(CultureInfo.InvariantCulture) : "120")}),不填不能开始";
            }
            else
            {
                TargetFpsHint.Visibility = Visibility.Collapsed;
                TargetFpsHint.Text = "";
            }
            return;
        }
        TargetFpsHint.Visibility = Visibility.Visible;
        if (!v4Model)
        {
            TargetFpsHint.Text = "该模型不支持指定帧率(老架构只能 2x 级联):换「通用画质」系列的模型才可用";
            return;
        }
        double baseFps = 0;
        // 基准帧率:多视频「单独调整」模式下用输入帧率框;否则用该视频探测到的帧率(与处理端口径一致)
        if (FpsModeRadios.SelectedIndex == 2
            && AlhPro.Core.FfprobeFps.TryParsePositiveFinite(_inputFpsOwner?.FpsProbe ?? InputFpsBox.Text, out var f))
            baseFps = f;
        else
            foreach (var v in _videos)
                if (double.TryParse(v.FpsProbe, NumberStyles.Float, inv, out var p) && p > 0) { baseFps = p; break; }
        if (baseFps <= 0)
        {
            TargetFpsHint.Text = $"输出 {tf.Value:0.##} fps(倍率按该视频的内容帧率自动算够)";
            return;
        }
        // 【唯一一份判据】倍率必须与处理端同源(2026-09-16 审计第 4 条):这里以前又内联了一遍
        // `max(2, min(8, ceil(目标 ÷ 基准)))` —— 与 VideoService 里那份各自维护,谁改了都会让界面与实跑对不上。
        int need = AlhPro.Core.VideoPipeline.InterpScaleForTargetFps(tf.Value, baseFps, baseFps, v4Model);
        double got = baseFps * need;
        // 【必须把"自动抬上去的那个倍率"单独说出来】原先这行只印 `{baseFps} × {need}`,而页面下方「输出倍率」
        // 那组单选还亮着用户手选的那个数(比如 2x)。用户看到的就是"界面写 2x、提示写 3x"——
        // 要么以为提示算错了,要么以为软件没按自己选的跑。两个数不一致时就把话说全:自动 Nx ≠ 下方所选 Mx。
        int chosen = AlhPro.Core.InterpScaleMap.Multiplier(CurrentScaleIndex());
        string auto = chosen != need ? $"(自动 {need}x,不是下方所选的 {chosen}x)" : $"({baseFps:0.##}fps × {need})";
        // 【末尾那句必须说清"不会先多补再裁尾"】`need` 是整数倍率(为了"够用"取上界),而实际产出帧数按
        // 目标帧率精确分配(分数步长),否则多补出来的帧只能从尾部删掉 = 尾部内容丢失。用户看不出这一层,
        // 只会发现"成片比源短一截",所以这里直接写明白。
        TargetFpsHint.Text = got >= tf.Value - 0.5
            ? $"自动 {need}x 补帧{auto} → 约 {got:0.##} fps;实际按目标帧率精确补足(不会先多补再裁尾)"
            : $"⚠ 指定 {tf.Value:0.##} fps 达不到:倍率上限 8x,最高约 {got:0.##} fps(成片仍标指定值,但多出来的是重复帧)";
    }

    private double EstimateBlurOutputFps(bool interp)
    {
        if (interp && IsTargetFpsMode() && SelectedTargetFps() is { } tf && tf > 0 && double.IsFinite(tf))
            return tf;
        double srcFps = 0;
        if (interp && _videos.Count == 1
            && AlhPro.Core.FfprobeFps.TryParsePositiveFinite(_inputFpsOwner?.FpsProbe ?? InputFpsBox?.Text, out var overrideFps))
            srcFps = overrideFps;
        if (srcFps <= 0)
        {
            int mode = interp && _videos.Count > 1 ? FpsModeRadios.SelectedIndex : 0;
            foreach (var v in _videos)
            {
                AlhPro.Core.FfprobeFps.TryParsePositiveFinite(v.FpsProbe, out var probe);
                double input = MotionBlurRouting.ListInputFps(mode, probe, FpsOffsetSlider.Value, v.CustomFps) ?? probe;
                srcFps = Math.Max(srcFps, input);
            }
        }
        if (srcFps <= 0) return 0;
        return interp ? srcFps * Math.Max(1, AlhPro.Core.InterpScaleMap.Multiplier(CurrentScaleIndex())) : srcFps;
    }

    private void UpdateBlurHint(bool interp, MotionBlurSettings blur)
    {
        bool cpuOnly = MotionBlurRouting.RequiresGpu(blur, AppSettings.GpuIndex);
        string hint = !blur.Active
            ? "模糊率或融合效果为 0，运动模糊不生效。"
            : cpuOnly ? CpuBlurMessage
            : blur.HighQuality
                ? "使用显卡运行 RIFE 多次采样，耗时较长。建议先预览短片段。"
                : "使用 CPU 估算运动轨迹，不改变输出帧率。";
        if (blur.Active && !cpuOnly && EstimateBlurOutputFps(interp) >= 100)
            hint += "高帧率下帧间间隔较短，运动模糊耗时增加且拖影较轻。";
        if (interp && SelectedBlur.Active && !cpuOnly)
        {
            if (SceneCheck.IsChecked != true)
                hint += "转场识别已关闭，窗口跳变或切镜时可能出现补帧重影。";
            else if (_sceneFollowsBlur)
                hint += "已联动开启转场识别以减少重影，可在补帧选项中关闭。";
        }
        BlurHint.Text = hint;
    }

    private void UpdateOptions()
    {
        var up = UpscaleToggle.IsChecked == true;
        var interp = InterpToggle.IsChecked == true;
        // 去重可单独使用,不依赖补帧开关(UI 联动与门控用同一条件)
        var dedup = DedupCheck.IsChecked == true;
        var dedupModel = DedupModelCombo.SelectedIndex;   // 0智能检测 1动漫模式 2手动模式，“更多”不参与处理。
        // ⚠ 历史上曾有一版是 7 项(智能/动漫/标准/温和/敏感/手动/内容帧率),注释没跟着改过,别再照旧注释写分支
        var multi = _videos.Count > 1;

        VideoEngineRadios.IsEnabled = up;
        VideoScaleRadios.IsEnabled = up;
        // 超分模型:未启用超分时一并置灰(与引擎/倍率一致,避免"没开超分还能选模型"的困惑)
        VideoModelLabel.Opacity = up ? 1.0 : 0.5;
        // 【历史】Rev9 时代这里要写成 `up && !Anime4kLocked`(否则会把"锁定牌"的禁用状态覆盖掉)。
        //   Rev10 起锁定牌那套机制已删(1x 有自己的模型条目 ⇒ 靠"隐藏不支持的项"实现),这里恢复成 `= up` 即可;
        //   但**下拉整体可用性**仍由 UpdateModelScaleAvailability 按倍率管(它在下面紧接着被调用)。
        VideoEsrganModelCombo.IsEnabled = up;
        VideoEsrganModelCombo.Opacity = up ? 1.0 : 0.5;
        // 【2026-09-21】按当前倍率刷新"哪些模型可选"(1x 只留 1x 修复条目,其余放大模型置灰)
        UpdateModelScaleAvailability();
        // 倍率后果提示:索引 0=1x 修复 1=2x 2=3x 3=4x(旧的隐藏倍率提示控件已删除;1x 说明挂在 EsrganModelHint/悬停提示)
        var scaleIdx = VideoScaleRadios.SelectedIndex;
        // 超分倍率可用性:Real-ESRGAN / Real-CUGAN 都有对应权重(且实测 -s 3/-s 4 正常)⇒ 全亮
        // 【2026-09-25】waifu2x 已从视频页移除,这里不再有"它的 2x 权重能不能用 3x"那条判断。
        SetScaleRadioEnabled(VScale3xRadio, true);
        SetScaleRadioEnabled(VScale4xRadio, true);
        // 【4x-only 权重模型 × 倍率】realesrgan-x4plus / x4plus-anime 只有 4x 权重:选 2x/3x 时引擎会按非原生倍率
        // 贴图,实测【画面整体位移】(1080p 源约偏 56×40 像素:与源帧相关 0.71;原生 4x 时 0.999)。
        // 所以不再置灰禁用(用户要求放开),而是照常可选 —— 由超分引擎层统一按【原生 4x】执行、再由 App 精确缩回
        // (与图片路径既有做法一致,见 EngineService 的视频/图片 dir 路径 engineScale 处理),几何与画质都正确,
        // 耗时可忽略(-s 2 = 17.5s vs -s 4 = 18.1s)。此处只负责把这件事讲清楚。
        string esrModel = (VideoEsrganModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        // 【4x 专用权重】x4plus / x4plus-anime / 自转的 general-x4v3 / 自转的 general-wdn-x4v3 都只有 4x 权重:
        // 选 2x/3x 会内部按 4x 跑再缩回(画面正确,但耗时与 4x 相同)。提示直接放在模型下拉正下方(用户要求)。
        // 【2026-09-14 补 wdn】名字是 general-**wdn**-x4v3,既不含 "x4plus" 也不含 "general-x4v3",必须单独判,
        // 否则这条提示不显示、且 Core.EngineScalePolicy 会误判成普通模型(那条已同步修)。
        bool x4plusModel = up && SelectedEngineIsReal
            && (esrModel.Contains("x4plus") || esrModel.Contains("general-x4v3") || esrModel.Contains("wdn-x4v3"));
        // 【2026-10-14 删掉一段】原先这里还有"自训的三支(现实 · alhreal2x / 游戏 · alhgame2x-v2 / -v3)"专用的
        // 下拉下方提示:那三支权重已按用户要求删除(用户:"还有那几个测试的模型可以删掉了"),
        // 连带 Core 登记、XAML 三项与这段接线一并删除。历史见 VideoModelOrder Rev12 与 git 历史。
        if (EsrganModelHint != null)
        {
            if (!up)
            {
                // 关闭超分后不再显示“1x/4x 正在生效”的口吻；相关控件已置灰，这里明确说明不生效。
                EsrganModelHint.Text = "超分已关闭：模型与倍率设置暂不生效。";
            }
            else if (scaleIdx == 0)
            {
                var (_, selModel) = CurrentEngineModelForDisplay();
                if (AlhPro.Core.Upscale1x.UsesAnime4kShader(selModel))
                    EsrganModelHint.Text = "1x 不放大:用 Anime4K 着色器在原分辨率修复+锐化;着色器不可用时自动按 2x 超分再缩回原尺寸。";
                else
                    EsrganModelHint.Text = OneXScaleHint() + "。";
            }
            else if (x4plusModel)
            {
                // 【2026-09-13 用户要求】去掉 ⚠ 图标(红色告警样式也一并去掉,见 VideoView.xaml 里改用 HintText 样式)。
                // 两分支原本是两套说法,现统一为同一句,原因:
                //   ①「轻量通用」是旧称呼(v1.3.5 起该模型已改名「通用」,耗时档现为「快」);
                //   ②「4x 直出反而更划算」与实测不符 —— 2x 目标下引擎照样全量算 4x、耗时与直接出 4x 完全相同
                //      (本机 1080p 实测 general-x4v3 4.62 秒/帧、x4plus-anime 11.4 秒/帧、x4plus 33.8 秒/帧),
                //      唯一差别只是输出尺寸更大、写盘与编码更久。
                EsrganModelHint.Text = "该模型只有 4x 权重:选 2x/3x 会按 4x 超分后再缩回(画面不变形,耗时与 4x 相同)";
            }
            else EsrganModelHint.Text = string.Empty;
            EsrganModelHint.Visibility = string.IsNullOrEmpty(EsrganModelHint.Text)
                ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(EsrganModelHint, new TextBlock
            {
                Text = EsrganModelHint.Text,
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                MaxWidth = 440,
            });
        }
        InterpModelCombo.IsEnabled = interp;
        // 非 2 的幂倍率(3x/12x/16x)仅 v4 架构模型支持;其余模型按 2x 级联(置灰+已选回退)。
        // 【2026-09-16 下拉精简 / 2026-09-24 加回 v4.26】下拉三支(v4.13 / v4.6 / v4.26)**都是 v4 架构**
        // ⇒ 倍率与「指定帧率」这两个门槛恒为"可用";判断保留不动:一是改动面最小(牵动 TTA 与 3x/12x/16x、
        // 指定帧率共五处开关),二是将来若再放回非 v4 老模型,门槛会自动重新生效 —— 而不是静默把限制放开。
        bool v4Model = InterpModelCombo.SelectedIndex is 0 or 1 or 2;
        // TTA 已于 2026-11-22 整体下架(用户裁决:只是让导出慢十几倍,没有别的作用)。
        Scale3xRadio.IsEnabled = v4Model;
        Scale3xRadio.Opacity = v4Model ? 1.0 : 0.5;
        Scale12xRadio.IsEnabled = v4Model;
        Scale12xRadio.Opacity = v4Model ? 1.0 : 0.5;
        Scale16xRadio.IsEnabled = v4Model;
        Scale16xRadio.Opacity = v4Model ? 1.0 : 0.5;
        // 非 v4 模型够不到的档位 → 回落到 2x。这里把「指定帧率」(序号 6)也算进去:它本来就置灰,
        // 但不能留着选中态(否则下游 CurrentScaleIndex() 会按上一个真实倍率算,而界面还亮着"指定帧率"字样)。
        if (!v4Model && (AlhPro.Core.InterpScaleMap.NeedsV4Model(InterpScaleRadios.SelectedIndex)
                         || InterpScaleRadios.SelectedIndex == TargetFpsScaleIndex))
            InterpScaleRadios.SelectedIndex = 0;
        // 根据当前补帧模型显示选择建议。
        {
            string hint = InterpModelCombo.SelectedIndex switch
            {
                0 => "推荐 v4.13，支持指定帧率。",
                1 => "v4.13 运行异常时，可改用同架构的 v4.6。",
                2 => "v4.26 支持指定帧率，速度与 v4.13 接近。",
                _ => "请选择补帧模型。",
            };
            InterpModelHint.Text = hint;
        }
        // 「输出倍率」这组按钮 = 6 档倍率 + 「指定帧率」。v2/老架构模型(只能 2 的幂级联)做不到任意目标帧率
        // ⇒ 「指定帧率」那一项置灰;若用户正选着它,回退到上一个真实倍率(值仍保留,换回 v4 模型还能用)。
        bool fpsPickable = interp && v4Model;
        if (TargetFpsRadio != null)
        {
            TargetFpsRadio.IsEnabled = fpsPickable;
            TargetFpsRadio.Opacity = fpsPickable ? 1.0 : 0.5;
        }
        if (!v4Model && IsTargetFpsMode() && InterpScaleRadios != null)
            InterpScaleRadios.SelectedIndex = Math.Clamp(_lastScaleIndex, 0, 5);
        bool targetMode = fpsPickable && IsTargetFpsMode();
        // 记下用户选的"真实倍率",供"切到指定帧率再切回来"还原(选中 6 时不覆盖)
        if (InterpScaleRadios != null && InterpScaleRadios.SelectedIndex is >= 0 and <= 5)
            _lastScaleIndex = InterpScaleRadios.SelectedIndex;
        // 这组按钮本身**始终可用**(否则点了「指定帧率」以后就再也点不回倍率了);
        // 「指定帧率」选中时把倍率那几项压暗,让"现在由帧率说了算"看得见 —— 用户要求的就是这个观感。
        InterpScaleRadios.IsEnabled = interp;
        InterpScaleRadios.Opacity = interp ? 1.0 : 0.5;
        // 帧率输入框:只有选中「指定帧率」时才能输入(选倍率时置灰)—— 用户原话「输入框置灰」
        TargetFpsBox.IsEnabled = targetMode;
        TargetFpsBox.Opacity = targetMode ? 1.0 : 0.5;
        // 把"会自动补多少倍、大约输出多少帧率"提前显示出来(这就是用户要的"自动倍率")
        UpdateTargetFpsHint(interp, v4Model);
        // 【2026-09-21 「果冻修复」整块已删】原先这里有三行:两个控件的启用/置灰 + 那条橙色
        // 「果冻修复为 CPU 逐帧滤镜…」提示的显隐。控件本身已从 XAML 删除,这三行随之删除。
        // 视频帧率:三选一(0=各视频默认帧率 1=帧率偏移 2=单独调整)仅【多视频】才展开选择;
        // 单视频只直接改「输入帧率」框,不出现那 3 个模式选项(那是多视频才有意义的"批量"概念)。
        int fpsMode = interp ? FpsModeRadios.SelectedIndex : 0;
        bool single = !multi;
        // 切到「单独调整各视频帧率」(模式2)自动进入逐条编辑,免去再点一次按钮;切走再切回会重新进入。
        if (multi && fpsMode == 2 && _lastFpsMode != 2)
            _fpsIndividualMode = true;
        // 关键修复:离开「单独调整」模式(切到默认/帧率偏移)必须清除独立调整状态,
        // 否则帧率偏移滑条被误判为"单独调整已失效"而禁用(用户实测"第二个模式用不了"的根因)
        if (fpsMode != 2)
            _fpsIndividualMode = false;
        _lastFpsMode = fpsMode;
        // 同步各视频「帧率编辑行」可见性(与 FpsIndividualBtn_Click 一致)
        for (int i = 0; i < _videos.Count; i++)
            _videos[i].FpsEditVisibility = _fpsIndividualMode && multi && fpsMode == 2
                ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        FpsModeRadios.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        // 实时刷新每项的"有效输入帧率"徽标:默认=原帧率;偏移=原-|偏移|;单独调整=CustomFps。随滑条/模式立即联动。
        double offset = FpsOffsetSlider.Value;
        foreach (var it in _videos)
        {
            double probe = 0;
            double.TryParse(it.FpsProbe, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out probe);
            double? eff = MotionBlurRouting.ListInputFps(fpsMode, probe, offset, it.CustomFps);
            if (fpsMode == 2 && eff == null && probe > 0) eff = probe;
            it.SetEffFps(eff);
        }
        // 单视频:只显示「输入帧率」框(默认=该视频探测帧率,可写数字覆盖);多视频走下方模式选择。
        FpsDefaultHint.Visibility = single
            ? Visibility.Visible
            : (fpsMode == 0 ? Visibility.Visible : Visibility.Collapsed);
        FpsDefaultHint.Text = single
            ? "自动识别输入帧率，也可在下方修改。"
            : "每个视频使用自己的原始帧率。";
        FpsSingleRow.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        InputFpsBox.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        FpsOffsetPanel.Visibility = multi && fpsMode == 1 && interp ? Visibility.Visible : Visibility.Collapsed;
        FpsOffsetVal.Visibility = multi && fpsMode == 1 && interp ? Visibility.Visible : Visibility.Collapsed;
        FpsIndividualBtn.Visibility = multi && fpsMode == 2 && interp ? Visibility.Visible : Visibility.Collapsed;
        SaveFpsBtn.Visibility = multi && fpsMode == 2 && interp && _fpsIndividualMode
            ? Visibility.Visible : Visibility.Collapsed;
        // 多视频:批量统一帧率(仅「单独调整」模式显示;已固定"统一帧率",无展开选项)
        AllFpsRow.Visibility = multi && fpsMode == 2 ? Visibility.Visible : Visibility.Collapsed;
        // 单独调整模式:偏移滑条失效(置灰)
        FpsOffsetSlider.IsEnabled = multi && fpsMode == 1 && interp && !_fpsIndividualMode;
        FpsOffsetVal.Text = _fpsIndividualMode
            ? "单独调整模式:偏移已失效,直接在右侧每个视频上输入帧率"
            : FpsOffsetSlider.Value == 0
                ? "0 = 各视频用原帧率;拖滑条统一减帧率,或选「单独调整」逐个设置"
                : $"当前 {FpsOffsetSlider.Value:0}:各视频原帧率 {FpsOffsetSlider.Value:0}(如 24→{24 + FpsOffsetSlider.Value:0})";
        // 指定帧率时倍率无意义 → 置灰已经在上面的「输出帧率」块里统一处理(那里同时管 v4Model 闸门),
        // 这里**不要**再赋值一次 —— 那会覆盖掉"目标帧率模式下倍率置灰"的口径。
        // 去重可单独使用(不勾补帧也能只去重导出);但去重内容帧率依赖补帧逻辑,不开补帧时用"标准/手动"更直观
        DedupCheck.IsEnabled = true;
        DedupModelCombo.IsEnabled = dedup;
        // 动漫模式:动画帧率变种(一拍N)仅动漫模式显示
        DedupAnimeRow.Visibility = dedup && dedupModel == 1 ? Visibility.Visible : Visibility.Collapsed;
        // 智能策略:仅智能模式显示(均衡/激进/保守)
        DedupSmartRow.Visibility = dedup && dedupModel == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 去重手动面板:仅"手动模式"展开显示,其他模式收起隐藏(带动画)
        AnimateShowHide(DedupManualPanel, dedup && dedupModel == 2);
        // 内容帧率采样:手动模式(dedupModel==2)默认算法(UI 第 1 项,核心语义 3)时显示(行在手动面板内,随面板带动画)
        int algoUiIdx = Math.Clamp(DedupAlgoCombo.SelectedIndex, 0, _algoUiToCore.Length - 1);
        int algoCoreNow = _algoUiToCore[algoUiIdx];
        bool showFc = dedup && dedupModel == 2 && algoCoreNow == 3;
        ContentFpsRow.Visibility = showFc ? Visibility.Visible : Visibility.Collapsed;
        // 相位自动对齐(随各自面板显示):动漫网格 / 手动-内容帧率采样
        DedupPhaseAlignAnimeCheck.Visibility = dedup && dedupModel == 1 ? Visibility.Visible : Visibility.Collapsed;
        DedupPhaseAlignManualCheck.Visibility = showFc ? Visibility.Visible : Visibility.Collapsed;

        if (dedup && dedupModel == 2)   // 手动:按算法显示(用核心语义判断)
        {
            DedupAlgoCombo.IsEnabled = true;
            DedupAlgoCombo.Opacity = 1.0;
            DedupHiRow.Visibility = algoCoreNow == 0 ? Visibility.Visible : Visibility.Collapsed;
            DedupLoRow.Visibility = algoCoreNow == 0 ? Visibility.Visible : Visibility.Collapsed;
            DedupFracRow.Visibility = algoCoreNow == 0 ? Visibility.Visible : Visibility.Collapsed;
            DedupSceneRow.Visibility = algoCoreNow == 1 ? Visibility.Visible : Visibility.Collapsed;
            DedupSadRow.Visibility = algoCoreNow == 2 ? Visibility.Visible : Visibility.Collapsed;
            DedupSsimRow.Visibility = algoCoreNow == 2 ? Visibility.Visible : Visibility.Collapsed;
            ManualProtectSmallMotionCheck.Visibility = algoCoreNow == 2 ? Visibility.Visible : Visibility.Collapsed;
            // 内容帧率采样(core 3):上面的行全部隐藏,只显示内容帧率行(showFc 控制)
        }
        // 【2026-09-21 转场阈值滑块已恢复 ⇒ 它跟着「转场识别」一起启用/禁用】
        // ⚠ 这里的判据是 `interp && SceneCheck.IsChecked == true` —— **必须带上勾选框本身**:
        // 滑块 2026-09-15 被删的理由就是"拉它没反应"(假控件)。它现在真的进判定,但那份判定**只在勾上
        // 「转场识别」时才跑**(不勾 ⇒ 处理端拿到 null,根本不做切点检测)。若这里只按 interp 置灰,
        // 用户在不勾的情况下拖它照样"没反应" —— 又变回那条被删掉的理由。置灰 + tooltip 说明才是诚实的做法。
        SceneCheck.IsEnabled = interp;
        bool sceneOn = interp && SceneCheck.IsChecked == true;
        SceneSlider.IsEnabled = sceneOn;
        SceneSlider.Opacity = sceneOn ? 1.0 : 0.5;
        // 【2026-09-22 已删】这里原来还有「最短补帧段 60 帧」勾选框的启用/置灰 —— 整块按用户裁决撤掉。
        // 【2026-09-21 已删】原先这里还有「果冻修复」三个控件的启用/置灰 + 那条橙色"会明显增加导出时间"提示。
        // 整块按用户要求删除 —— 连提示一起清掉,免得界面上还留着"果冻修复"字样。
        var fast = FastModeCheck.IsChecked == true;
        FastModeHint.Text = fast
            ? "已启用：降低显存占用，防止爆显存；画质与功能基本不受影响"
            : "降低显存占用，防止爆显存；画质与功能基本不受影响";

        // 选择去重模式时自动把内置预设同步到手滑条(方便切到手动后继续微调);只在模式切换时生效
        if (dedup && dedupModel != _lastDedupModel)
        {
            if (dedupModel == 1) { DedupHiSlider.Value = 12; DedupLoSlider.Value = 5; DedupFracSlider.Value = 0.33; }   // 动漫模式预设(研究校准值)
        }
        _lastDedupModel = dedupModel;

        DedupHiVal.Text = DedupHiSlider.Value.ToString("0", CultureInfo.InvariantCulture);
        DedupLoVal.Text = DedupLoSlider.Value.ToString("0", CultureInfo.InvariantCulture);
        DedupFracVal.Text = DedupFracSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        DedupSceneVal.Text = DedupSceneSlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
        DedupSadVal.Text = DedupSadSlider.Value.ToString("0.0", CultureInfo.InvariantCulture);
        DedupSsimVal.Text = DedupSsimSlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
        // 【2026-09-21 转场阈值数值框随滑条一起恢复】显示的是**吸附到刻度后的值**(与真正送进判据的那个数一致):
        // 界面的 Slider 会把值算成 0.30000000000000004 这类带浮点尾巴的数,直接 ToString 会显示成
        // "0.30000000000000004" 或看不出差别的 0.30 —— 统一走 Core 的 Snap,显示值 = 生效值。
        SceneVal.Text = AlhPro.Core.SceneThresholdMap.Snap(SceneSlider.Value)
            .ToString("0.00", CultureInfo.InvariantCulture);

        // 视频调整数值
        var blur = CurrentBlurOptions;
        BlurRateVal.Text = $"{blur.Rate}%";
        BlurBlendVal.Text = $"{blur.Blend}%";
        UpdateBlurHint(interp, blur);
        SharpenVal.Text = SharpenSlider.Value.ToString("0");
        ClarityVal.Text = ClaritySlider.Value.ToString("0");
        UsmVal.Text = UsmSlider.Value.ToString("0");
        DetailVal.Text = DetailSlider.Value.ToString("0");
        PostEdgeVal.Text = PostEdgeSlider.Value.ToString("0");

        // 【2026-12-21 用户要求】参数区的去重提示与「输出帧率 = 输入帧率 / 输出:…」提示区
        // (原 DedupHint / InterpHint)已整块从 XAML 移除，这里不再做任何提示文本更新。
        // 去重/补帧/帧率核心计算与目标帧率提示仍在各自逻辑与处理端照常工作。
        // 【2026-09-16 下拉精简 / 2026-09-24 加回 v4.26】原意是"选了非 v4 老模型 + 3x 时提示 3x 需要 v4 模型";
        // 老模型已全部下架、剩下三支都是 v4 ⇒ 这个组合不可能出现,整段删除(含它下一行的语句)。
        // 3x 的可用性判断仍在上面 v4Model 那一处(它才是真正置灰开关的地方)。
        UpdateRunState();
        _ = RefreshVideoOutSpec();   // 超分/补帧/目标帧率变化时刷新左下角输出规格
    }

    // 重置为默认参数
    private void VideoResetBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        UpscaleToggle.IsChecked = true;
        VideoEngineRadios.SelectedIndex = 0;
        VideoScaleRadios.SelectedIndex = 1;   // 默认 2x
        BlurToggle.IsChecked = false;
        ApplyBlurOptions(new MotionBlurSettings(0, MotionBlurSettings.DefaultRate, 80, 2));
        InterpToggle.IsChecked = false;
        InterpModelCombo.SelectedIndex = 0;
        // 重置不强制改写为 30 fps：有当前选中项探测帧率时恢复并保留归属，否则清空走自动探测。
        if (_selected != null && !string.IsNullOrWhiteSpace(_selected.FpsProbe))
        {
            InputFpsBox.Text = AlhPro.Core.FfprobeFps.Display(_selected.FpsProbe);
            _inputFpsOwner = _selected;
        }
        else
        {
            InputFpsBox.Text = "";
            _inputFpsOwner = null;
        }
        InterpScaleRadios.SelectedIndex = 0;    // 输出倍率 = 2x(「指定帧率」已并进这一组,选 0 即"不指定")
        _lastScaleIndex = 0;
        TargetFpsBox.Text = "";
        FpsModeRadios.SelectedIndex = 0;   // 视频帧率:默认「各视频默认帧率」
        FpsOffsetSlider.Value = 0;
        DedupCheck.IsChecked = false;
        // 【默认档 = 智能检测(2026-09-12 用户反馈)】此前这里与 XAML 的启动默认都写的是 2=手动模式,
        // 用户一开去重看到的就是"手动模式"(还要自己挑算法、调一堆滑条),而三种模式里智能检测才是该默认的那个
        // (自动识别拍数;识别不出来就原样保留、不乱删帧)。XAML 的 SelectedIndex 已同步改成 0。
        DedupModelCombo.SelectedIndex = 0;
        DedupAnimeCombo.SelectedIndex = 0;   // 动漫模式:动画帧率变种,默认一拍二(最常用)
        DedupAlgoCombo.SelectedIndex = 0;   // 手动算法默认=内容帧率采样(UI 第 1 项)
        DedupHiSlider.Value = 12;
        DedupLoSlider.Value = 5;
        DedupFracSlider.Value = 0.33;
        DedupSceneSlider.Value = 0.01;
        ContentFpsBox.Text = "";
        // 【默认关(2026-09-15 用户定调)】重置 = 回到默认值,而「转场识别」现在的默认值就是**不勾**
        // (与 XAML 启动默认、AlhPro.Core.SceneDefaultPolicy.DefaultScene 三处必须一致)。
        // 这是"用户主动点重置"⇒ 回到默认(关)是正确语义;要保护的人自己勾上(勾了以后两条路径都生效)。
        SceneCheck.IsChecked = AlhPro.Core.SceneDefaultPolicy.DefaultScene;
        _sceneFollowsBlur = true;
        // 【2026-09-21 滑块恢复 ⇒ 重置也要把它带回默认档】0.30 = 内置判据(1 倍),
        // 即"没拉过滑块"的那个位置。(原先这里还要把「最短补帧段」开关回默认 —— 那条整块已撤,见 XAML 注释。)
        SceneSlider.Value = SceneThresholdDefault;
        if (PostAdjustToggle != null) PostAdjustToggle.IsChecked = false;
        SharpenSlider.Value = 0;
        ClaritySlider.Value = 0;
        UsmSlider.Value = 0;
        DetailSlider.Value = 0;
        PostEdgeSlider.Value = 0;
        // 【2026-09-21 果冻修复整块已删】原先这里重置 MotionBlurCombo / DeShakeCheck 两个控件;
        // 控件已不存在,VideoSettings 的 Jello/MotionBlur/DeShake 三个字段也不再有任何读写点(保留仅作老文件兼容)。
        QualityCombo.SelectedIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;   // 默认「高」（自动已删除）
        _lastFreeQualityIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
        BitrateBox.Text = "";
        CodecCombo.SelectedIndex = 0;
        if (BitrateRow != null) BitrateRow.Visibility = Visibility.Collapsed;
        FormatCombo.SelectedIndex = 0;
        FastModeCheck.IsChecked = false;
        // 【平滑时间轴已从界面移除(2026-09-15 用户定调),固定为启用】重置不再需要管它 —— 没有控件可重置,
        // 处理侧恒传 smoothTimeline: true(见 RunBtn_Click 的快照变量)。
        // 补全剩余参数(真正"重置所有"):视频降噪/后处理杂色/去频闪/VFR/去重智能/微动防线/静音
        // (「抗锯齿」已不在重置范围内:该滑条 2026-09-19 从视频页移除)
        DenoiseToggle.IsChecked = false;
        // 【2026-09-21 降噪整改】重置时强度默认落在「自动(先体检素材)」= 索引 3(追加在最后,老设置的 0/1/2 含义不变)。
        // 开关本身仍默认关(2026-09-13 用户的裁决:"降噪感太强、发假、塑料感" ⇒ 不替用户默认开);
        // 用户一旦打开开关,默认就是"自动" —— 干净素材会自动跳过,不会再白糊一层。
        SetDenoiseStrengthIndex(AlhPro.Core.DenoiseStrengthOrder.Weak);
        if (DenoiseKindCombo != null) DenoiseKindCombo.SelectedIndex = 0;
        PostEdgeSlider.Value = 0;
        // （「可变帧率保护」面板已删:固定为自动 — 源是 VFR 就按真实时间戳排帧,没有可重置的开关）
        DedupSmartCombo.SelectedIndex = 0;
        ManualProtectSmallMotionCheck.IsChecked = true;
        MuteCheck.IsChecked = false;
        if (AllFpsBox != null) AllFpsBox.Text = "30";   // 多视频输入帧率框
        _suppressEvents = false;
        OnOptionChanged();
        SaveSettings();
        Log("已重置所有参数为默认值");
    }

    // 只重置视频调整(后处理)参数
    private void PostResetBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        if (PostAdjustToggle != null) PostAdjustToggle.IsChecked = false;
        SharpenSlider.Value = 0;
        ClaritySlider.Value = 0;
        UsmSlider.Value = 0;
        DetailSlider.Value = 0;
        PostEdgeSlider.Value = 0;
        _suppressEvents = false;
        OnOptionChanged();
        SaveSettings();
        Log("已重置视频调整参数");
    }

    // 各滑条板块的单独重置
    private void QualityReset_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        QualityCombo.SelectedIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
        _lastFreeQualityIndex = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
        BitrateBox.Text = "";
        _suppressEvents = false;
        if (BitrateRow != null) BitrateRow.Visibility = Visibility.Collapsed;
        OnOptionChanged();
        SaveSettings();
        Log("码率已重置为高（默认）");
    }

    // 去重手动面板的"重置"按钮:每个按钮只重置自己那一项(按钮 Tag 指定),不再一键清整套
    private void ResetDedupBtn_Click(object sender, RoutedEventArgs e)
    {
        string key = (sender as FrameworkElement)?.Tag as string ?? "";
        _suppressEvents = true;
        switch (key)
        {
            case "hi": DedupHiSlider.Value = 12; break;
            case "lo": DedupLoSlider.Value = 5; break;
            case "frac": DedupFracSlider.Value = 0.33; break;
            case "scene": DedupSceneSlider.Value = 0.01; break;
            case "sad": DedupSadSlider.Value = 3.0; break;
            case "ssim": DedupSsimSlider.Value = 0.97; break;
            default:
                // 无 Tag(兜底):整组回默认
                DedupHiSlider.Value = 12; DedupLoSlider.Value = 5; DedupFracSlider.Value = 0.33;
                DedupSceneSlider.Value = 0.01; DedupSadSlider.Value = 3.0; DedupSsimSlider.Value = 0.97;
                break;
        }
        _suppressEvents = false;
        OnOptionChanged();
        SaveSettings();
        Log($"去重参数「{key}」已重置为默认");
    }

    /// <summary>「转场阈值」的重置按钮(2026-09-21 随滑块一起恢复)。只重置这一项 + 同步界面与写盘,
    /// 与去重那边"每个按钮只重置自己那一项"的口径一致(见 ResetDedupBtn_Click)。
    /// 默认档 = 0.30 = 一直以来的内置判据 —— 重置后画面与"从没动过滑块"完全一样。</summary>
    private void ResetSceneBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        SceneSlider.Value = SceneThresholdDefault;
        _suppressEvents = false;
        OnOptionChanged();
        SaveSettings();
        Log($"转场阈值已重置为默认 {SceneThresholdDefault:0.00}(= 内置判据 "
            + $"{AlhPro.Core.SceneCutThresholds.BuiltIn.Text})");
    }

    // 多视频「统一输入帧率」:一键把所有视频的输入帧率设为同一个值,并锁定右侧编辑(想个别改:点「恢复」解锁)
    private void AllFpsApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AlhPro.Core.FfprobeFps.TryParsePositiveFinite(AllFpsBox.Text, out var f))
        {
            int n = 0;
            foreach (var it in _videos)
            {
                if (!(it.CustomFps is > 0 && Math.Abs(it.CustomFps.Value - f) < 0.01))
                {
                    it.CustomFps = f;
                    it.ClearDraft();   // 清暂存输入,让右侧帧率框立即显示已应用的值(否则看似"没生效")
                    n++;
                }
                it.FpsEditEnabled = false;   // 统一后锁定:只能看,个别调整先点「恢复」
            }
            Log($"统一输入帧率:所有视频设为 {f:0.##} fps(共 {_videos.Count} 个,已锁定;个别调整请先点「恢复」)");
            OnOptionChanged();
        }
        else
        {
            Log("⚠ 统一帧率无效:请输入正数(如 24/30/60)");
        }
    }

    private void ResetOffsetBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        FpsOffsetSlider.Value = 0;
        _suppressEvents = false;
        OnOptionChanged();
        SaveSettings();
    }

    private void Remember_Changed(object sender, RoutedEventArgs e)
    {
        // 关键:加载设置期间(控件恢复中)不能触发保存,否则会把默认值覆盖写盘
        if (_suppressEvents) return;
        SaveSettings();
    }

    // ---------- 参数记忆 ----------
    // 【老字段兼容转换器 · 保留】果冻/运动模糊早期在设置文件里是 bool 开关(`true`/`false`),
    // 后来改成 0-3 档位整数;老文件里的 `true`/`false` 必须还能反序列化成功,否则整份设置直接读不出来。
    // 【2026-09-21 果冻修复整块已删,它为什么还留着】两件与"功能是否还在"无关的事:
    //   ① `VideoSettings.Jello` / `MotionBlur` 两个字段按本仓库规矩**必须保留**(老文件反序列化兼容、
    //      预设快照结构不丢字段),而它们上面挂着 `[JsonConverter(typeof(BoolOrIntConverter))]` ⇒ 转换器也得留着,
    //      删掉会让老文件里那种 `"MotionBlur": true` 直接抛异常;
    //   ② 用户自建的预设 JSON 里同样可能存着这几行。
    // 它现在**没有任何读写点**(读设置时忽略、写回时写 0/false),只是"让老 JSON 还能读进来"。
    private sealed class BoolOrIntConverter : System.Text.Json.Serialization.JsonConverter<int>
    {
        public override int Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert,
            System.Text.Json.JsonSerializerOptions options)
        {
            if (reader.TokenType == System.Text.Json.JsonTokenType.True) return 1;
            if (reader.TokenType == System.Text.Json.JsonTokenType.False) return 0;
            return reader.GetInt32();
        }

        public override void Write(System.Text.Json.Utf8JsonWriter writer, int value,
            System.Text.Json.JsonSerializerOptions options)
            => writer.WriteNumberValue(value);
    }

    private sealed class VideoSettings
    {
        public bool Remember { get; set; }
        public bool Up { get; set; } = true;
        public int Engine { get; set; }
        public int Scale { get; set; } = 1;
        public int Gpu { get; set; }
        public bool Interp { get; set; }
        public int Model { get; set; }         // 补帧模型索引(InterpModelCombo)
        public int UpWaifu2xModel { get; set; }   // 【已退役 · 2026-09-25】视频页 waifu2x 模型索引;字段只为兼容旧 JSON 保留,程序内不再读取/写入(恒 0)
        public int UpEsrganModel { get; set; }    // 视频超分 Real-ESRGAN 模型索引(VideoEsrganModelCombo)
        /// <summary>视频超分 Real-CUGAN 模型索引(VideoRealcuganModelCombo)。【2026-09-24 新增】
        /// 与其它两个下拉的索引一样,含义 = 界面里的序号(0=保守 / 1=不降噪 / 2=强降噪)。
        /// 老设置文件里没有这个字段 ⇒ 反序列化后是 0(保守档),正是我们想要的默认。</summary>
        public int RealCuganModel { get; set; }
        // 【序号迁移标记(2026-09-12 起,共两次调整)】视频超分模型下拉换过两次顺序:
        //   Rev1(09-12):general-x4v3 从序号 3 上移到 2(x4plus「超慢」对调);
        //   Rev2(09-13):general-x4v3 再上移到 1(x4plus-anime 对调),即 animevideov3 正下方。
        // 下拉存的是序号,老文件必须逐级换算;读到 Rev<2 就补做缺的那几步并写回 2 —— 只换一次,之后不再改动。
        public int ModelOrderRev { get; set; }
        public int InterpScale { get; set; }
        public bool Target { get; set; }
        public string TargetFps { get; set; } = "";
        // 可变帧率检测优化:VfrMode=0 自动(检测到才启用) 1 不启用;VfrExpanded=面板是否展开(默认收起)
        public int VfrMode { get; set; }
        public bool VfrExpanded { get; set; }
        // 补帧输出帧率基准:0=真实时间轴插值(推荐) 1=匀速帧速率插值
        public int FpsBase { get; set; }
        // 视频帧率面板:FpsMode=0 各视频默认帧率 1 帧率偏移 2 单独调整;FpsExpanded=面板是否展开
        public int FpsMode { get; set; }
        public double FpsOffset { get; set; }
        public bool FpsExpanded { get; set; } = true;   // 默认展开视频帧率面板(用户点「视频帧率」可收起)
        public bool DedupOn { get; set; }
        public int DedupModel { get; set; }   // 0智能 1动漫 2手动
        public int DedupAnime { get; set; } = 0;   // 动漫模式:0=去除一拍二(默认) 1=去除一拍二与一拍三(混合)
        public int DedupSmart { get; set; }        // 智能策略:0均衡(默认) 1激进 2保守
        public double DedupThr { get; set; } = 0.01;
        public bool Scene { get; set; }
        public bool? SceneFollowsBlur { get; set; }

        // 旧预设已有转场选择或已在同时使用补帧和模糊时，保持原选择。
        public bool ShouldFollowBlur() => SceneFollowsBlur ?? (!Scene && !(Interp && BlurEnabled && GetBlurOptions().Active));
        /// <summary>「转场阈值」滑块值(0.15~0.90,默认 0.30)。**一个数两层含义**:
        /// ① 换算成切点判据(帧差/强切/拉普拉斯比)—— 唯一换算处 <c>AlhPro.Core.SceneThresholdMap</c>;
        /// ② 采样判据不可用时,回退 ffmpeg `scene` 判据的阈值(ffmpeg 的 scene 分数本来就是 0~1)。
        /// 【0.3 这个默认值的来历】它一直是这个字段的默认值,也是 2026-09-15 删滑块时被写死进代码的
        /// "内置阈值";现在滑块回来了,默认档仍然是它 ⇒ 老文件里的 0.3 与新用户的默认档完全一样,
        /// 谁都不会因为这次改动而改变画面。
        /// 【读取时 clamp + 吸附】老文件里可能有 0~1 范围内的其它值(旧滑块时代留下的),统一吸附到刻度;
        /// 越界值夹进刻度范围(Snap 内部做),不让一个坏数字直接影响判定。</summary>
        public double SceneThr { get; set; } = 0.3;
        // 【2026-09-22 已删】这里原来是 `public bool SceneMinSegment`(「最短补帧段 60 帧」开关)——
        // 用户裁决整块撤掉(规则 + 开关),见 VideoView.xaml 里那段留档。字段一并删除:
        // 它只在我这台开发机的两次部署里落过盘,**从未发布给任何用户**;System.Text.Json 反序列化时
        // 忽略未知属性 ⇒ 本机设置文件里若还留着 "SceneMinSegment": true,读盘不受影响、也不会提示错误。
        // (⚠ 若哪天要删的是**已发布过**的字段,规矩是"保留字段、只停止读取" —— 这条不适用,因为它没发布过。)
        // 【「转场识别」默认口径的**版本标记**(2026-09-15 定稿)】**不是**"要把 Scene 改成什么"的动作指令。
        // 当前口径(SceneDefaultPolicy Rev2):**默认关**,且升级**绝不改变用户已有的勾选状态**。
        // ⚠ 历史遗留提醒:Rev1 曾一度把默认改成"开"、并强制把老用户的 Scene=false 改成 true,该口径已被用户
        //   明确撤回(原话意思:转场识别要可开可关,不要替他决定)。所以这里的字段名与"迁移"二字容易让人误读成
        //   "会自动开" —— 实际 Migrate 的返回值**恒等于传入值**,工程里不存在任何把 Scene 置真的迁移路径。
        // 【它现在唯一的作用】版本标记:读到 SceneDefaultRev < AlhPro.Core.SceneDefaultPolicy.CurrentRev 时,
        // 只把 Rev 对齐到当前值并写回盘一次(免得每次启动都重写设置文件),Scene 本身一个字节都不动。
        // 见 MigrateSceneDefault(日志里明写"历史遗留值一律保留、不改用户勾选")。
        // 【向后兼容依据】老设置文件里**没有**这个字段 → System.Text.Json 不赋值 → 反序列化后取默认值 **0**
        // → 0 < CurrentRev 成立 → 正好触发**一次**Rev 对齐(仅对齐版本号)。
        // 新写出的文件一定带当前 Rev(见 SaveSettings/SavePresets 的"盖章"),所以不会反复迁移。
        // 禁止写死具体的 Rev 数字做判断,理由同 ModelOrderRev(写死 = Rev 一变就埋一颗定时炸弹)。
        public int SceneDefaultRev { get; set; }
        public double TimeStep { get; set; } = 0.5;
        public bool Tta { get; set; } = false;   // TTA 已于 2026-11-22 下架:界面没有开关,写盘恒 false —— 字段保留只为旧设置文件能反序列化
        public string OutDir { get; set; } = "";
        public string CustomW { get; set; } = "1920";
        public string CustomH { get; set; } = "1080";
        // 手动去重:算法(0=重复帧检测 1=画面变化阈值 2=帧差+SSIM)+ 自由参数
        public int DedupAlgo { get; set; } = 0;
        public int DedupHi { get; set; } = 12;
        public int DedupLo { get; set; } = 5;
        public double DedupFrac { get; set; } = 0.33;
        public double DedupSadThr { get; set; } = 3.0;
        public double DedupSsimThr { get; set; } = 0.97;
        // (以下高级字段已无 UI/无读写,2026-08-29 清理:处理参数均为硬编码默认值,删除零影响)
        public double ContentFps { get; set; }      // 内容帧率模式:用户指定内容帧率(0=处理时自动检测)
        public bool DedupMotionComp { get; set; } = true;    // 镜头运动补偿(背景 pan 下识别人物定格):研究推荐默认开
        public bool DedupOnlyTrueHold { get; set; } = true;  // 只删"真定格"(SSIM≥0.995):研究推荐默认开(低阈值是"虚高+跳帧"根因)
        public bool ManualProtectSmallMotion { get; set; } = true;  // 手动模式"微动防线":默认开(防口型/眨眼误删)
        public bool DedupPhaseAlign { get; set; } = true;   // 网格模式"相位自动对齐":默认开(高置信才启用)
        public bool? PostAdjustEnabled { get; set; }
        // Independent of the retired MotionBlur/Jello post-filter fields in legacy presets.
        public bool BlurEnabled { get; set; }
        public int BlurAlgorithm { get; set; }
        public int BlurRate { get; set; } = MotionBlurSettings.DefaultRate;
        public int BlurBlend { get; set; } = 80;
        public int BlurDirection { get; set; } = 2;
        // 免费版只读写基础参数。旧预设中的高级字段由 JSON 反序列化器忽略。
        public MotionBlurSettings GetBlurOptions() => new(BlurAlgorithm, BlurRate, BlurBlend, BlurDirection);

        public int PostSharpen { get; set; }
        public int PostClarity { get; set; }
        public int PostUsm { get; set; }
        public int PostDetail { get; set; }
        public int PostDeblur { get; set; }
        public int PostFlicker { get; set; }
        public int PostDenoise { get; set; }
        public int PostAa { get; set; }
        /// <summary>「边缘增强」强度 0-100(0=关)。实测依据见 VideoPostFilters.Build 注释;
        /// 默认按模型给(animevideov3 → 43,其它四支 → 86;新刻度 100 = 安全上限 0.70),
        /// 用户手动调过则以用户为准。</summary>
        public int PostEdge { get; set; }
        /// <summary>【果冻修复 · 2026-09-21 整块功能已删除】三个字段(`Jello` / `MotionBlur` / `DeShake`)
        /// **只保留、不再使用** —— 老设置文件与老预设里可能有它们,删字段会让反序列化多出"多余属性"
        /// (违背本仓库"老文件字段一律保留、只停止读取"的既定规矩)。
        /// 【读取端】`ApplyVideoParams` 故意不读它们(老值再也不能把 CPU 逐帧滤镜悄悄打开);
        /// 【写入端】`CollectVideoParams` 不再写它们 ⇒ 落盘为 0/false = 关。
        /// 处理端连形参都已删除(见 VideoService.ProcessVideoAsync 的 postDeshake 说明),不可能再有第二条生效路径。</summary>
        [System.Text.Json.Serialization.JsonConverter(typeof(BoolOrIntConverter))]
        public int Jello { get; set; }
        /// <summary>【果冻修复 · 已删除】见 <see cref="Jello"/>。</summary>
        [System.Text.Json.Serialization.JsonConverter(typeof(BoolOrIntConverter))]
        public int MotionBlur { get; set; }
        /// <summary>【果冻修复 · 已删除】见 <see cref="Jello"/>。</summary>
        public bool DeShake { get; set; }
        /// <summary>【2026-12-21 兼容】历史码率环:0=自动(界面已删) 1=低 2=中 3=高 4=极高(专业版) 5=自定义(专业版)。
        /// 一律经 <see cref="AlhPro.Core.VideoQualityPolicy"/> 归一化;自动/极高/自定义读到时回落「高」(3)。</summary>
        public int Quality { get; set; }
        /// <summary>【2026-12-21】自定义码率(Mbps)仅限专业版;免费版读取时忽略并清零,字段保留用于兼容旧 JSON。</summary>
        public double BitrateMbps { get; set; }
        public int Codec { get; set; }
        public int Format { get; set; }
        public bool FastMode { get; set; }
        /// <summary>【任务 S3 · 2026-09-15 起语义收窄】平滑时间轴:统一输出帧率并按场景切换对齐。
        /// **界面上的勾选框已移除,功能固定启用** —— 本字段只为两件事保留:
        ///   ① 反序列化兼容(老设置文件里有它,删字段会让旧文件多一个"多余属性",保留最省事);
        ///   ② 参数预设快照的字段不丢(预设=整套参数的快照,字段结构保持稳定)。
        /// 【读取时一律忽略】`ApplyVideoParams` 故意不读它(老文件里的 `false` 不再能把功能关掉);
        /// 【写盘时一律写 true】`CollectVideoParams` 恒写 true(见那里的注释),避免"删了控件却被老 false 关掉"。
        /// 处理侧由 `RunBtn_Click` 恒传 `smoothTimeline: true`。</summary>
        public bool SmoothTimeline { get; set; } = true;
        public bool Mute { get; set; }
        public bool VideoDenoiseOn { get; set; }
        public int VideoDenoiseStrong { get; set; }

        /// <summary>降噪强度**档位顺序**的版本(见 <see cref="AlhPro.Core.DenoiseStrengthOrder"/>)。
        /// 0/缺省 = 旧顺序(0=弱 1=中 2=强 3=自动);1 = 新顺序(0=自动 1=弱 2=中 3=强,用户要求"自动放在最上面")。
        /// 【为什么必须有这个字段】VideoDenoiseStrong 存的是**序号** ⇒ 顺序一改,老数据的含义就变了。
        /// 不盖章的话每次启动都会把老序号再换一遍(来回横跳),这与 ModelOrderRev / PostScaleRev 是同一套模式。</summary>
        public int VideoDenoiseRev { get; set; }
        /// <summary>降噪方式:0=空间+时间结合(默认,兼容旧设置) 1=仅空间 nlmeans 2=仅时间 hqdn3d。</summary>
        public int DenoiseKind { get; set; }

        /// <summary>**后处理刻度的版本号**(0/缺省 = 旧刻度;1 = 2026-09-20 的新刻度)。
        /// 【为什么需要】新刻度把滑块 100 改成"该档实测安全上限"(锐化 0.70 / 清晰 0.25 / 钝化蒙版 0.50 /
        /// 保留细节 0.30 / 边缘增强 0.70),而旧刻度每个滑块 100 处的强度不同 ⇒ 同一份老设置/老预设
        /// 直接按新刻度解释会**静默改画面**(本仓库禁止)。所以按 VideoModelOrder 的老办法:
        /// 版本落后的数据先做"等效强度换算"再写回,写回时带上版本号 ⇒ 只迁移一次、幂等。</summary>
        public int PostScaleRev { get; set; }

        /// <summary>只随「记住上次」恢复处理范围。应用官方或自定义预设时保持当前勾选。</summary>
        public bool SelectedOnly { get; set; }
    }

    private static string SettingsFile => ParaPaths.SettingsFile("video-settings.json");

    /// <summary>「转场识别」默认档的滑块值(0.30)。**从 Core 取,不写第二份字面量** ——
    /// 默认档必须与 <c>AlhPro.Core.SceneCutJudge</c> 的内置判据(帧差 25 / 强切 50 / 拉普拉斯比 0.60)
    /// 逐字对应,而那个对应关系只写在 <c>AlhPro.Core.SceneThresholdMap</c> 里(有单测钉住)。
    /// 【2026-09-21 之前这里叫 SceneThresholdBuiltIn】那时滑块被删、这个常量被当成"内置阈值"顶替滑块值;
    /// 现在滑块回来了,它只表示"默认档的滑块位置",判据由 SceneThresholdMap 从滑块值换算。</summary>
    private const double SceneThresholdDefault = AlhPro.Core.SceneThresholdMap.DefaultSlider;

    /// <summary>后处理刻度的当前版本(见 <see cref="VideoSettings.PostScaleRev"/>)。
    /// 1 = 2026-09-20 起:滑块 100 = 该档实测安全上限(依据 `_qa\post_filter_audit.py` 的实测)。</summary>
    private const int PostScaleCurrentRev = 1;

    /// <summary>把老刻度的 5 档后处理强度换算到新刻度(等效强度不变 ⇒ 画面不变)。
    /// 幂等:带版本号判断,只迁移一次;迁移结果会立刻写回(调用方把我们返回的 true 当"需要保存")。
    /// 【三个调用点,别再漏】设置加载(<see cref="LoadSettings"/> 里直接调)、预设加载、预设导入
    /// (后两者经 <see cref="MigratePresetParams"/> 这一个入口,不许各写一份 —— F2 当初就是漏了预设这两条路,
    /// 而 AlhPro.Core/VideoPostFilters.cs 明确写着"老设置/老预设必须按它做等效换算")。
    /// 所以迁移日志写在这里、不写在调用点(与 <see cref="MigrateEsrganModelOrder"/> 同一套办法)。
    /// ⚠ 本函数**不适用于官方内置预设**:它们的 5 个强度由 BuiltinPresets 基线负责,调用方按 IsOfficial 跳过
    /// (理由:基线里 Rev8 之后的数值本来就是新刻度,再换算一次会静默改画面)。</summary>
    private static bool MigratePostStrengths(VideoSettings d)
    {
        if (d.PostScaleRev >= PostScaleCurrentRev) return false;
        var before = (d.PostSharpen, d.PostClarity, d.PostUsm, d.PostDetail, d.PostEdge);
        d.PostSharpen = AlhPro.Core.VideoPostFilters.MigrateStrength("sharpen", d.PostSharpen);
        d.PostClarity = AlhPro.Core.VideoPostFilters.MigrateStrength("clarity", d.PostClarity);
        d.PostUsm = AlhPro.Core.VideoPostFilters.MigrateStrength("usm", d.PostUsm);
        d.PostDetail = AlhPro.Core.VideoPostFilters.MigrateStrength("detail", d.PostDetail);
        d.PostEdge = AlhPro.Core.VideoPostFilters.MigrateStrength("edge", d.PostEdge);
        d.PostScaleRev = PostScaleCurrentRev;
        var after = (d.PostSharpen, d.PostClarity, d.PostUsm, d.PostDetail, d.PostEdge);
        if (before != after)
            AppLogger.Info($"[迁移] 后处理刻度按等效强度换算(滑块 100 = 安全上限):" +
                           $"锐化 {before.Item1}→{after.Item1} · 清晰 {before.Item2}→{after.Item2} · " +
                           $"钝化蒙版 {before.Item3}→{after.Item3} · 保留细节 {before.Item4}→{after.Item4} · " +
                           $"边缘增强 {before.Item5}→{after.Item5}(同一份设置的画面强度不变)");
        else
            AppLogger.Info("[迁移] 后处理刻度版本号补写到 v1(5 档数值无需换算)");
        return true;
    }

    /// <summary>降噪强度档位顺序迁移(2026-09-21「自动放在最上面」)。
    /// 旧:0=弱 1=中 2=强 3=自动 → 新:0=自动 1=弱 2=中 3=强;-1(关)与越界值原样不动。
    /// 幂等(带版本号),迁移结果立刻写回;设置与预设**两条读路径**都要调用 —— 准确说是**三个调用点**:
    /// 设置加载(<see cref="LoadSettings"/> 直接调)、预设加载 / 预设导入(经 <see cref="MigratePresetParams"/>)。
    /// 【为什么不能省】不迁移的话:老"弱(0)"会变成"自动"、"中(1)"变"弱"、"强(2)"变"中"、
    /// 老"自动(3)"变"强" —— 处理结果静默改变,界面上完全看不出来(本仓库在超分模型下拉上踩过同类坑)。</summary>
    private static bool MigrateDenoiseStrength(VideoSettings d)
    {
        if (d is null || d.VideoDenoiseRev >= AlhPro.Core.DenoiseStrengthOrder.CurrentRev) return false;
        int before = d.VideoDenoiseStrong;
        d.VideoDenoiseStrong = AlhPro.Core.DenoiseStrengthOrder.Migrate(before, d.VideoDenoiseRev);
        d.VideoDenoiseRev = AlhPro.Core.DenoiseStrengthOrder.CurrentRev;
        if (before != d.VideoDenoiseStrong)
            AppLogger.Info($"[迁移] 降噪档位序号换算(Rev{d.VideoDenoiseRev} → Rev{AlhPro.Core.DenoiseStrengthOrder.CurrentRev}):"
                + $"{before} → {d.VideoDenoiseStrong}(实际档位:{AlhPro.Core.DenoiseStrengthOrder.Label(d.VideoDenoiseStrong)})");
        else
            AppLogger.Info($"[迁移] 降噪档位版本号补写到 v{AlhPro.Core.DenoiseStrengthOrder.CurrentRev}(序号无需换算)");
        return true;
    }

    // ---------- 参数预设 ----------
    /// <summary>一个视频参数预设:命名 + 保存时间 + 一套 VideoSettings 快照。上限 100 个。</summary>
    private sealed class VideoPreset
    {
        public string Name { get; set; } = "";
        public string SavedAt { get; set; } = "";
        public bool IsOfficial { get; set; }   // 官方预设(程序内置):悬停显示"官方"、不显示日期时间;用户预设=普通条目
        /// <summary>官方预设的"参数基线版本"。0 = 早期版本(没有这个字段时写入的老预设)。
        /// 用途:内置预设改了默认参数后,要在【下一次启动时把老的官方预设覆盖成新基线】——
        /// 否则老用户永远带着旧参数(例如已删除的去频闪/去杂色、或旧的一拍二去重档)。
        /// 只在 OfficialRev &lt; 当前基线 时才覆盖一次,之后用户自己的改动会被尊重,直到下次基线提升。</summary>
        public int OfficialRev { get; set; }
        public VideoSettings Params { get; set; } = null!;
    }

    /// <summary>预设文件路径(%LOCALAPPDATA%\ALHPro\settings\video-presets.json)。</summary>
    private static string PresetFile => ParaPaths.SettingsFile("video-presets.json");

    /// <summary>视频超分模型下拉的**一次性序号迁移**。
    /// 【为什么必须做】这个下拉存的是**序号**:不迁移的话,老用户"存的 3 = 轻量模型"会静默变成
    /// "3 = 超慢(x4plus)"——1080p 实测 14.5 秒/帧、比 animevideov3 慢 17 倍,用户什么都没改却突然慢十几倍,
    /// 而界面上完全看不出异常(下拉里那一项就叫"通用")。
    /// 【为什么带标记】不能每次读都换:换完会写回文件,标记前进后就不再动 —— 否则每次启动来回横跳。
    /// 【序号映射本身已抽到 AlhPro.Core.VideoModelOrder】纯函数 + 单测(Rev0/1/2 → 3、幂等、越界兜底),
    /// 这里只负责读写设置字段;Rev 历史与每次换位的原因写在那个类的注释里。
    /// 【必须留日志】迁移一旦发生就**静默改了用户存下来的模型**(可能从"最快"变成"最慢"),
    /// 排查"为何突然慢十几倍"时唯一的线索就是这行日志;没发生迁移时**不写**(避免每次启动刷屏)。
    /// 【三个调用点】设置加载(<see cref="LoadSettings"/>)直接调;预设加载 / 预设导入经
    /// <see cref="MigratePresetParams"/> 这一个入口调。迁移日志写在这里、不写在调用点,正因为三处共用它。
    /// 返回 true 表示"做过改动"(调用方据此决定是否立即写回盘)。</summary>
    private static bool MigrateEsrganModelOrder(VideoSettings d)
    {
        if (d is null || d.ModelOrderRev >= AlhPro.Core.VideoModelOrder.CurrentRev) return false;
        int oldModel = d.UpEsrganModel, oldRev = d.ModelOrderRev;
        d.UpEsrganModel = AlhPro.Core.VideoModelOrder.Migrate(d.UpEsrganModel, d.ModelOrderRev, out int rev);
        d.ModelOrderRev = rev;
        AppLogger.Info($"[记忆] 超分模型序号已迁移(下拉顺序调整):序号 {oldModel} → {d.UpEsrganModel}、Rev {oldRev} → {rev}");
        return true;
    }

    /// <summary>「转场识别」的口径标记迁移(纯换算在 AlhPro.Core.SceneDefaultPolicy)。
    /// 【2026-09-15 用户最终定调 · 本方法的语义已反转】原先它会把老用户的 `Scene = false` **强制改成 true**
    /// (口径曾是"默认开,让老用户也吃到切点保护")。用户随后明确:**转场识别要可开可关,不要替他决定** ⇒
    /// 现在**只对齐版本号、绝不改用户的值**:升级前勾着的还是勾着、没勾的还是没勾(单测有契约钉住
    /// "工程里不存在任何把 Scene 置真的路径")。
    /// 【为什么还留 Rev】只当版本标记用:让"已按当前口径结算过"的文件不再被每次都改写一遍
    /// (没有它,每次启动都会重写一次设置文件)。Rev 只前进不回退。
    /// 【日志口径】只在版本真的前进时写一行,并且**明确写出"值没被改"**,免得日后有人看到这行
    /// 以为又是"偷偷打开"那种动作;没前进(含新用户无文件那条路)**不写**,避免每次启动刷屏。
    /// 返回 true 表示 Rev 前进过(调用方据此立刻写回盘)。</summary>
    private static bool MigrateSceneDefault(VideoSettings d)
    {
        if (d is null || d.SceneDefaultRev >= AlhPro.Core.SceneDefaultPolicy.CurrentRev) return false;
        bool oldScene = d.Scene;
        int oldRev = d.SceneDefaultRev;
        d.Scene = AlhPro.Core.SceneDefaultPolicy.Migrate(d.Scene, d.SceneDefaultRev, out int rev);
        d.SceneDefaultRev = rev;
        AppLogger.Info($"[记忆] 转场识别:口径标记已更新(默认关;历史遗留值一律保留、不改用户勾选)"
            + $"Scene {(oldScene ? "开" : "关")} → {(d.Scene ? "开" : "关")}、Rev {oldRev} → {rev}");
        return true;
    }

    /// <summary>预设文件"存在但读不出来"(写入被截断/手改坏)时的**只读保护**标志。
    /// 【为什么必须】原来解析失败就 catch { return new(); },紧接着 EnsureBuiltinPresets 看到"一条预设都没有"
    /// 就把内置预设写回去 —— 整份文件被覆盖,用户自己攒的预设**无声消失**(文件里的原内容就这么没了)。
    /// 现在:①先把坏文件留一份 .corrupt;②本次运行拒绝再写这个文件;③日志明确写出来。
    /// 宁可这一次预设列表是空的,也不覆盖掉唯一的那份数据。</summary>
    private static bool _presetFileUnreadable;

    /// <summary>预设文件损坏时的统一处置:备份 + 置只读保护 + 留痕(只做一次)。</summary>
    private static void ProtectCorruptPresetFile(string why)
    {
        if (_presetFileUnreadable) return;
        _presetFileUnreadable = true;
        try
        {
            var bak = PresetFile + ".corrupt";
            File.Copy(PresetFile, bak, overwrite: false);
            AppLogger.Warn($"⚠ 视频预设文件读不出来({why})——已把它备份为 {Path.GetFileName(bak)},"
                + "本次运行不再写入该文件(避免把你原有预设覆盖掉);原有 .bak 备份会保留");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"⚠ 视频预设文件读不出来({why}),且备份失败:{ex.Message.Split('\n')[0]}");
        }
    }

    /// <summary>预设读路径的**统一迁移入口**(预设加载 LoadPresets 与预设导入两条路共用它)。
    /// 【为什么必须是一个入口】原来"三处 Rev"是散着调的:设置加载那条路调了三个,而预设这条路只调了两个
    /// 后处理刻度那一处**从来没在预设上跑过**(t47 审计 F2)—— 与 AlhPro.Core/VideoPostFilters.cs 里
    /// 「老设置/老预设必须按 MigrateStrength 做等效换算,否则同一份预设的画面会变」自相矛盾。收成一个入口后,
    /// 以后再加 Rev 只会漏一处(而不是漏两条路)。
    /// 三处各管什么(不迁会怎么静默变,见各函数的注释):
    ///   ① <see cref="MigrateEsrganModelOrder"/> —— 超分模型下拉换过顺序,预设里存的是**序号**;
    ///   ② <see cref="MigrateDenoiseStrength"/> —— 降噪档位顺序换过两次,存的也是序号;
    ///   ③ <see cref="MigratePostStrengths"/> —— 5 档后处理刻度 2026-09-20 重新定标。
    /// 【为什么官方预设不做刻度迁移(③)】官方预设那 5 个强度**由代码基线负责**,不由 PostScaleRev 负责:
    /// 它们的值就是 `BuiltinPresets()` 里那一版定义的口径(Rev8 之后写下去的就是**新刻度**数值),而基线
    /// 一旦改动会走 `OfficialRev &lt; 当前基线` 的整份覆盖机制(见 EnsureBuiltinPresets)。若这里再按刻度
    /// 换算一次,等于把**已经是新刻度**的 15 当旧值变成 21/30/30/30/21(锐化 15→21、清晰 15→30,
    /// 见 VideoPostFilters.MigrateStrength),用户点一下官方预设画面就变了 ✗。
    /// 【为什么这个坑必然存在于老机器上】本版之前 SavePresets 从来没盖过 PostScaleRev ⇒ 用户机器上那份
    /// OfficialRev=8 的官方预设就是「新刻度数值 + PostScaleRev=0」这种组合,肉眼与字段都看不出新旧。
    /// 所以判据不能只看 Rev,必须结合"这份参数归谁负责":官方预设只迁 ①②(序号类,与刻度无关)。
    /// 【幂等】三处都带版本判断(Rev 不落后就原样返回),而 <see cref="SavePresets"/> 每次写盘都把当前 Rev
    /// 盖上 ⇒ "读了写、写了读"不会反复换算(连读两次第二次一定是全 false)。
    /// 返回 true = 改过(调用方据此立刻写回盘)。</summary>
    private static bool MigratePresetParams(VideoPreset p)
    {
        if (p?.Params == null) return false;
        bool changed = MigrateEsrganModelOrder(p.Params);          // ① 超分模型序号(Rev 落后才换算)
        if (MigrateDenoiseStrength(p.Params)) changed = true;      // ② 降噪档位序号(Rev 落后才换算)
        // ③ 后处理刻度:官方预设跳过(理由见上),用户自建预设照迁
        if (!p.IsOfficial && MigratePostStrengths(p.Params)) changed = true;
        // ④ 【2026-12-21】导出码率免费版兜底:自动码率已删除、极高/自定义码率仅限专业版
        if (MigrateFreeEditionOptions(p.Params)) changed = true;
        if (!string.IsNullOrEmpty(p.Params.OutDir) || p.Params.Gpu != 0) changed = true;
        p.Params.OutDir = "";
        p.Params.Gpu = 0;
        return changed;
    }

    /// <summary>【2026-12-21 · 免费版导出码率兜底】旧设置/旧预设 / 导入预设里可能存着：
    ///   · Quality = 0(自动，已彻底删除) / 4(极高，仅专业版) / 5(自定义码率，仅专业版) ⇒ 回落「高」(存盘码 3)；
    ///   · BitrateMbps &gt; 0(自定义码率) ⇒ 清零忽略；
    /// 返回 true 表示改过。幂等：归一化后的合法值再次调用不会再改，所以不需要新 Rev。</summary>
    private static bool MigrateFreeEditionOptions(VideoSettings d)
    {
        if (d is null) return false;
        bool changed = false;
        int qBefore = d.Quality;
        int qAfter = AlhPro.Core.VideoQualityPolicy.NormalizeStored(qBefore);
        if (qAfter != qBefore)
        {
            d.Quality = qAfter;
            changed = true;
            AppLogger.Info($"[迁移] 导出码率档位回落:旧值 {qBefore}(0=自动已删除;4=极高/5=自定义码率为专业版功能) → {AlhPro.Core.VideoQualityPolicy.LabelStored(qAfter)}");
        }
        if (d.BitrateMbps != 0)
        {
            d.BitrateMbps = 0;
            changed = true;
            AppLogger.Info("[迁移] 自定义码率(Mbps)为 ALH Pro 专业版功能,免费版已忽略并回落为当前免费码率档");
        }
        return changed;
    }

    /// <summary>读取全部预设(按创建时间排序;坏项跳过)。失败/空返回空列表。
    /// 【顺带迁移】预设里同样按序号/旧刻度存着(超分模型序号 · 降噪档位序号 · 5 档后处理刻度),读出来后
    /// 统一过一遍 <see cref="MigratePresetParams"/>(预设加载与预设导入共用同一个入口,不许各写一份),
    /// 有改动就立刻写回 —— 用户自建预设也必须在"读"这一步被换算,不能只迁移设置文件那一条路。
    /// 【损坏保护】文件存在但解析失败时:备份成 .bak 并置只读保护(见 ProtectCorruptPresetFile / SavePresets)。</summary>
    private static List<VideoPreset> LoadPresets()
    {
        try
        {
            if (!File.Exists(PresetFile)) return new();
            var list = AlhPro.Core.LocalJson.Read<List<VideoPreset>>(PresetFile, ProtectCorruptPresetFile);
            if (list.Any(p => p?.Params == null)) ProtectCorruptPresetFile("预设参数缺失");
            list.RemoveAll(p => p?.Params == null);
            bool changed = false;
            var reserved = BuiltinPresets().Select(p => p.Name).ToArray();
            var taken = new HashSet<string>(reserved, StringComparer.OrdinalIgnoreCase);
            var restored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in list)
            {
                if (p.IsOfficial && reserved.Contains(p.Name) && restored.Add(p.Name)) continue;
                string name = AlhPro.Core.PresetPolicy.UniqueName(p.Name, taken);
                if (p.IsOfficial || name != p.Name) changed = true;
                p.Name = name;
                p.IsOfficial = false;
                p.OfficialRev = 0;
                taken.Add(name);
            }
            foreach (var p in list)
            {
                // 【三处 Rev 一次说完】模型序号 / 降噪档位(预设里存的都是序号,不迁移就会把"存的 0(弱)"
                // 当成"自动"、把"轻量模型"当成"超慢")+ 后处理刻度(官方预设按基线负责,见 MigratePresetParams)。
                if (MigratePresetParams(p)) changed = true;
            }
            if (changed) SavePresets(list);
            return _presetFileUnreadable ? WithOfficialPresets(list) : list;
        }
        catch (Exception ex)
        {
            ProtectCorruptPresetFile(ex.Message.Split('\n')[0]);   // 文件损坏/无法反序列化 → 备份 + 只读保护(不进程退出、不覆盖)
            return WithOfficialPresets(new());
        }
    }

    // 文件处于只读保护时也能使用内置预设，不将默认值写回受损文件。
    private static List<VideoPreset> WithOfficialPresets(List<VideoPreset> list)
    {
        foreach (var (name, rev, make) in BuiltinPresets())
        {
            var item = list.FirstOrDefault(p => p.IsOfficial && p.Name == name);
            if (item == null)
            {
                item = new VideoPreset { Name = name, IsOfficial = true };
                list.Insert(0, item);
            }
            if (item.Params == null || item.OfficialRev < rev)
            {
                item.OfficialRev = rev;
                item.Params = make();
            }
        }
        return list;
    }

    /// <summary>把预设列表写盘。空列表则删除文件。
    /// 【盖章】写盘前给每个预设的 Params 盖上**四枚**版本标记(ModelOrderRev / SceneDefaultRev /
    /// VideoDenoiseRev / PostScaleRev):预设里的 VideoSettings 也是从界面收集来的(那些 Rev 默认 0),
    /// 不盖章的话下次读预设时 MigratePresetParams 会把它当老数据再换一遍(序号来回横跳 / 刻度被二次换算)。
    /// 【损坏保护】若本会话此前读这个文件失败过(_presetFileUnreadable),一律拒绝写入 —— 否则会把用户那份
    /// 读不出来但可能还能救的数据直接顶掉。</summary>
    private static bool SavePresets(List<VideoPreset> list)
    {
        try
        {
            if (_presetFileUnreadable)
            {
                AppLogger.Warn("视频预设文件本次运行处于只读保护(先前读不出来),已跳过这次写入;重启软件后若文件已修好会恢复正常");
                return false;
            }
            if (list.Count == 0) { if (File.Exists(PresetFile)) File.Delete(PresetFile); return true; }
            // 盖章用当前 Rev(不能写死数字,理由同 SaveSettings 里那段:Rev 一变,写死的值会让新序号被再迁移一次)
            // 【SceneDefaultRev 一起盖】预设的快照里也有 Scene;预设**刻意不迁移**它(预设是用户主动保存的
            // 显式快照,不该被"默认口径"改动 —— 用户存的是勾着的,应用时就该是勾着的)。盖章只是把它钉成
            // "按当前口径写入"的版本标记,免得将来有人给它加迁移时误伤(本版迁移不改值,盖不盖都不影响结果)。
            // 【2026-09-25 补上另外两枚章 · t47 审计 F1/F2】预设读侧本来就会跑这三处 Rev 迁移(见
            // MigratePresetParams),而写侧原先只盖了模型序号与转场口径这两枚 ⇒ 每存一次预设,
            // VideoDenoiseRev / PostScaleRev 又被打回 0,下一次读出来就被当成"老数据"再换算一遍:
            //   · 降噪档位:Rev0 的「弱(0)」经 Rev0→Rev1→Rev2 两跳成了「中(1)」—— 用户没动过却变了;
            //   · 后处理刻度:5 个强度被按旧刻度等效换算,数字与画面都变了。
            // 盖当前 Rev 是"这份预设就是按本版口径写的"的唯一凭据:漏一枚 = 一处静默改画面(本仓库禁止)。
            // ⚠ 同样禁止写死数字:Rev 一变,写死的值会让刚写出的数据立刻"版本落后"。
            foreach (var p in list) if (p?.Params != null)
            {
                p.Params.ModelOrderRev = AlhPro.Core.VideoModelOrder.CurrentRev;
                p.Params.SceneDefaultRev = AlhPro.Core.SceneDefaultPolicy.CurrentRev;
                p.Params.VideoDenoiseRev = AlhPro.Core.DenoiseStrengthOrder.CurrentRev;   // F1:降噪档位顺序版本
                p.Params.PostScaleRev = PostScaleCurrentRev;                              // F2:后处理刻度版本
            }
            Directory.CreateDirectory(Path.GetDirectoryName(PresetFile)!);
            AppSettings.WriteAtomic(PresetFile, AlhPro.Core.PresetPolicy.Serialize(list));
            return true;
        }
        catch (Exception ex) { AppLogger.Warn("保存视频预设失败: " + ex.Message); return false; }
    }

    private const int MaxPresets = 100;   // 上限 100 个预设

    private static string UniquePresetName(string? name, List<VideoPreset> list)
        => AlhPro.Core.PresetPolicy.UniqueName(name, list.Select(p => p.Name).Concat(BuiltinPresets().Select(p => p.Name)));


    /// <summary>官方内置预设定义(名字 + 参数基线版本 Rev + 一套默认参数)。
    /// 以后要加官方预设,在这里加一项即可,下次启动自动带上。
    /// 【Rev 怎么用】官方预设的参数基线一旦改动(增删项、调默认值),就把该项的 Rev 加 1 ——
    /// 下次启动时 EnsureBuiltinPresets 会把老用户的同名官方预设覆盖成新基线(只覆盖一次),
    /// 不然老用户永远带着旧参数。**只改这一项的 Rev,不要动其它项**,否则会连带覆盖用户对它们的自定义。
    /// 约定:Rev = 0 表示"早期版本写入的老预设"(那时还没有 OfficialRev 字段)。
    /// 【Rev 1 / Rev 2:超分引擎由 waifu2x 换成 Real-ESRGAN · realesr-animevideov3】
    /// 依据(2026-09-11 本机 4060 Laptop 实测,源 1920×1080 → 2x=4K,每帧):
    ///   realesrgan-x4plus 14.48s · realesrgan-x4plus-anime 4.84s · **realesr-animevideov3 0.84s** · waifu2x cunet 0.71s。
    /// 前两者都慢在"4x-only 权重":要 2x 也照样全量算 4x 再缩回(实测 -s 2 = 17.5s vs -s 4 = 18.1s,输出分别
    /// 3840×2160 与 7680×4320 —— **输出尺寸是对的,白付的是算力**)。animevideov3 同为 4x 权重但网络极轻,
    /// 同样的 2x=4K 输出快 17 倍。取舍:它是动漫向模型,写实素材若觉得不如 x4plus 可手动换回(或折中用
    /// realesrgan-x4plus-anime,约为 x4plus 的 3 倍速)。</summary>
    private static (string Name, int Rev, Func<VideoSettings> Make)[] BuiltinPresets() => new[]
    {
        // 【Rev 2 · 2026-09】后处理全部重做后同步预设值(每一档换了机制,见 VideoService.BuildPostFilter):
        //   钝化蒙版给最多(唯一实测不伤边缘结构的锐化档:边缘 SSIM 反升),保留细节用 CAS(全档最干净),
        //   边缘抗锯齿给到能真正生效的强度(旧参数实测空转),去模糊整项移除(视频侧 ffmpeg 无反卷积)。
        // 【Rev 3 · 2026-09】这个预设名字是「通用」,但原模型是动漫向的 animevideov3 —— 语义不符。
        // 现在有了自转的轻量通用模型 realesr-general-x4v3(4.85MB / 960x540→4K 1.7s / PSNR 33.13),
        // 它才是"通用"的正解,故本预设改用 it。
        // 【Rev 4 · 2026-09-12】下拉顺序调整:general-x4v3 上移到「超慢」之前(序号 3 → 2)。
        // ⚠ 这里必须跟着改成 2,并且**【必须提 Rev】** —— 否则老用户机器上那份 Rev3 的官方预设不会被刷新,
        //   它记的还是旧序号 3,而新列表里 3 已经是「超慢」(x4plus,慢 17 倍):用户点一下这个预设就突然变超慢。
        // 【Rev 5 · 2026-09-13】按用户要求:超分模型改用「动漫通用」那支 realesr-animevideov3(序号 0)。
        //   直接诱因:摘要里印着「通用·general-x4v3(轻量)」,用户看到"轻量"就认为这支不行 —— 那是 v1.3.5
        //   改名时漏改的旧标签(已在 UpEsrganModelNames 改成「(中)」),但模型本身照用户要求换掉。
        //   这一条与 Rev 3 的取舍相反(Rev 3 以"预设名叫「通用」就该配通用模型"为由换成 general-x4v3),
        //   本次以用户偏好为准。若要退回:把下面 UpEsrganModel 改回 2 并**再提一次 Rev**,不提则老机器不刷新。
        // 【Rev 6 · 2026-09-13】按用户要求:官方预设的「边缘抗锯齿」一律清零(PostAa 45 → 0)。
        //   理由:该档是当前唯一"纯为观感"的高成本项 —— 它跑在最终最大分辨率上(4x = 4320p),
        //   每帧要做"解码 → 逐像素 3×3 边缘平滑 → 重编码 JPG",4K 单帧约 1.19 秒(并行后约 0.1 秒/帧),
        //   用户实测长素材上这一步占掉可观时间。默认不再替用户开,想开的人在界面里自己拉这条滑条
        //   (「边缘抗锯齿」滑条与全部实现都保留,只是不再默认给 45)。
        //   【必须提 Rev · 与 Rev 4 同理】EnsureBuiltinPresets 只在 OfficialRev < rev 时才覆盖老用户的
        //   同名官方预设;不提 Rev,老机器上那份 Rev5 预设会继续带着 PostAa=45 生效,用户改了也白改。
        //   只提这两个真的改了 PostAa 的预设(通用画质增强/anime通用);「去重补帧4x」的 PostAa 本来就是 0,
        //   没改就不提 Rev —— 提了只会白白覆盖用户对它其它参数的自定义(见 EnsureBuiltinPresets 注释)。
        //   【口径收窄(用户 2026-09-13 明确)】只清「边缘抗锯齿」这一项 ——
        //   锐化 20 / 清晰 25 / 钝化蒙版 35 / 保留细节 40【全部保持原值,不许顺手清零】:
        //   用户说的"导出视频自带去雾"的观感来源正是清晰/锐化这类后处理(视频页本来就没有去雾功能,
        //   去雾只存在于图片页),那几档要保留;真正要去掉的只有最后那一项边缘抗锯齿。
        // 【Rev 7 · 2026-09-15】「转场识别」默认由关改开:预设里的 Scene 也从 false 跟着改成 true。
        //   【必须提 Rev · 与 Rev 4/6 同理】预设存的是"一整套参数快照",里面就带着 Scene=false;
        //   不提 Rev 的话,老机器上那份 Rev6 的老快照会在用户**点一下这个预设**时把刚打开的切点保护又关掉
        //   (而且界面上只是那个勾自己消失,用户不会意识到"点了预设 = 关掉了防鬼影")。
        //   代价照实说:这次覆盖会把用户对这**三个官方预设**的其它自定义一并重置(用户自建的预设一律不碰,
        //   见 EnsureBuiltinPresets 的规则)—— 与 Rev4/Rev6 那次同样的取舍,为的是不让预设把新默认悄悄推翻。
        // 【Rev 退回 6 · 2026-09-15 当天定稿】上面那条(Rev7 = Scene 改 true)随用户"转场识别默认关、要可开可关"
        //   的定调**整体撤销**:Scene 改回 false,Rev 也**退回到 6**。为什么退而不是再提到 8:
        //   ① 基线本身回到了 Rev6 的内容(Scene=false),再提 Rev 只会**第二次**白白覆盖用户对官方预设的自定义;
        //   ② 退回后,用户文件里那份 Rev6 的官方预设 `OfficialRev < rev` 不成立 → **不会被覆盖**,它本来存的
        //      就是 Scene=false,与新的定义逐字一致 ⇒ 方向怎么变都不会"点一下预设莫名打开/关掉转场识别";
        //   ③ 只有比 Rev6 更老(Rev5 及以前)的官方预设会按老规则被刷新一次到新基线,这正是原有设计意图。
        //   (注:Rev7 那份定义**从未打包发布**,但**在本机开发版里跑过** —— 2026-09-22 查用户预设文件时
        //    发现它写着 OfficialRev=7/7/2,正是 09-15 那份 dev 版写进去的 ✗。原注释说"不存在已是 Rev7 的机器"
        //    是**错的**,已按事实改正 —— 这条很要紧:因为 Rev 机制是 `existing.OfficialRev < rev` 才覆盖,
        //    存量若已是 7,那么新基线提 6→7 就**一次都不会生效**。)
        //
        // 【Rev 8 · 2026-09-22 用户裁决:后处理四项降到 15】用户原话:「通用画质增强那个 那几个项目效果变成15
        //   动漫也是 并且用户更新时也要覆盖」⇒ 锐化 / 清晰 / 钝化蒙版 / 保留细节 四项从 29/50/70/80 统一改到 **15**。
        //   换算成实际滤镜强度(新刻度 100 = 该档安全上限):0.203/0.125/0.35/0.24 → **0.105/0.038/0.075/0.045**,
        //   即整体明显更轻(清晰那档不到原来一半)。
        //   【为什么提的是 8 而不是 7】① 提 7 对本机那份 OfficialRev=7 的预设**不生效**(7 < 7 不成立);
        //   ② 对 Rev6 及更老的老用户,7 与 8 效果一样(都覆盖)。⇒ 取 8 才能**两类机器一起覆盖**,这正是用户要的
        //   ("用户更新时也要覆盖")。
        //   【代价照实说】这次覆盖会把用户对**这两个**官方预设的其它自定义一并重置(用户自建的预设一律不碰,
        //   见 EnsureBuiltinPresets)。这与 Rev4/Rev6 是同一类取舍,而且是用户明确要求的。
        ( "通用画质增强 不含补帧", 8, new Func<VideoSettings>(() => new VideoSettings
        {
            Remember = false, Up = true, Engine = 1, Scale = 1, Gpu = 0,
            Interp = false, Model = 0, UpWaifu2xModel = 0, UpEsrganModel = 0, InterpScale = 0,
            Target = false, TargetFps = "", VfrMode = 0, VfrExpanded = false, FpsBase = 0, FpsMode = 0, FpsOffset = 0, FpsExpanded = true,
            DedupOn = false, DedupModel = 0, DedupAnime = 0, DedupSmart = 0, DedupThr = 0.01,
            Scene = false, SceneThr = 0.3, TimeStep = 0.5, Tta = false, OutDir = "", CustomW = "1920", CustomH = "1080",
            DedupAlgo = 0, DedupHi = 12, DedupLo = 5, DedupFrac = 0.33, DedupSadThr = 3, DedupSsimThr = 0.97, ContentFps = 0,
            DedupMotionComp = true, DedupOnlyTrueHold = true, ManualProtectSmallMotion = true, DedupPhaseAlign = true,
            PostSharpen = 15, PostClarity = 15, PostUsm = 15, PostDetail = 15, PostDeblur = 0, PostAa = 0,
            Jello = 0, MotionBlur = 0, DeShake = false, Quality = AlhPro.Core.VideoQualityPolicy.StoredHigh, BitrateMbps = 0, Codec = 0, Format = 0,
            FastMode = false, Mute = false, VideoDenoiseOn = false, VideoDenoiseStrong = -1, DenoiseKind = 0,
        })),
        // 【Rev 1】去重由「智能 + 去除一拍二」改为「动漫模式 + 去除一拍四」。
        // 理由:动漫素材绝大多数是一拍二/一拍三,而"去除一拍四"才是把"一拍四的片子"还原成内容帧率的正解;
        // 用智能模式则依赖拍数识别,识别不出就原样保留(等于没去重)。改档后按内容帧率均匀采样,不会误删细节帧。
        // 同时清理已删除的 PostFlicker / PostDenoise(去频闪/去杂色两项已从管线移除,不再被读取)。
        // 【Rev 2】超分引擎同样换成 Real-ESRGAN · realesr-animevideov3(理由见上,实测 17 倍速、输出仍是 2x=4K)。
        // 【Rev 3 · 2026-09】后处理重做后同步:钝化蒙版 40(实测唯一不伤边缘的锐化档,动漫线条收益最大)、
        //   保留细节 40(CAS)、边缘抗锯齿 45(新参数才真的在削锯齿)、去模糊归零(视频侧已移除)、锐化收到 20。
        // 【Rev 4 · 2026-09】降噪方式入选预设:结合模式(空间+时间)已证实优于单一方式
        // (仅时间擦不掉单帧噪点:实测把 hqdn3d 空间参数翻倍,平坦噪点 0.77→0.77 无变化)。
        // 【Rev 5 · 2026-09-13】降噪改为默认【关闭】(用户反馈"降噪感太强、发假、塑料感、没有棱角")。
        // 实测依据(同一动漫帧 / 1080p+JPEG q35 输入 / 输出归一到 2160p 与 8K 真值比,棱角=真值强边缘上的平均梯度):
        //   不降噪 + animevideov3 : 棱角 78.3 / detail 36.2
        //   降噪(结合·弱)+ 同模型 : 棱角 71.7 / detail 33.1   ← 弱档就削掉 8.4% 棱角
        //   降噪(结合·中)+ x4plus-anime : 棱角 84.9(不降噪同模型 90.7)→ 削 6.4%
        // 结论:降噪对本预设的目标素材(动漫)是"净损棱角"的一步,故默认关掉;压缩严重/噪点明显的素材
        //       用户可自行在「视频降噪」里打开(开关与三档、三种方式都保留,只是不再默认替用户开)。
        // 【Rev 6 · 2026-09-13】按用户要求:「边缘抗锯齿」清零(45 → 0),与本文件另一个官方预设同批改。
        //   这一档在 4K/4320p 上每帧"解码 → 逐像素 3×3 边缘平滑 → 重编码 JPG",是纯观感项、又是最贵的一步;
        //   默认不再替用户开,想开的人自己拉滑条(实现与滑条都保留)。
        //   【必须提 Rev】不提则老机器上的 Rev5 预设继续按 PostAa=45 跑(见 EnsureBuiltinPresets)。
        //   【口径收窄】只清 AA:锐化 20 / 清晰 25 / 钝化蒙版 40 / 保留细节 40 保持原值(用户明确要保留)。
        // 【Rev 7 → 退回 6 · 2026-09-15 当天定稿】同上面那个预设:Scene 改回 false(「转场识别」最终定为默认关、
        //   由用户自己开关),Rev 一并退回 6 —— 退回的完整理由见上一个预设处那段(核心:基线回到 Rev6 的内容,
        //   退回就不会二次覆盖用户对官方预设的自定义,也不会让"点预设"改变转场识别的勾选状态)。
        // 【Rev 8 · 2026-09-22】与上一个预设同批:后处理四项 → 15(用户要求"动漫也是"),
        //   理由与"为什么提 8 而不是 7"见上面「通用画质增强 不含补帧」处那段。
        ( "动漫通用", 8, new Func<VideoSettings>(() => new VideoSettings
        {
            Remember = true, Up = true, Engine = 1, Scale = 1, Gpu = 0,
            // 【2026-09-25 · 只改出厂值】UpWaifu2xModel 原写 1(那是 waifu2x 时代的模型序号);该字段已随
            //   视频页 waifu2x 档位一起退役(程序内不再读取/写入,见 VideoSettings 上的说明)⇒ 写成 0,
            //   免得看快照的人以为这个预设还在用 waifu2x。不影响任何行为。
            Interp = true, Model = 0, UpWaifu2xModel = 0, UpEsrganModel = 0, InterpScale = 2,
            Target = false, TargetFps = "", VfrMode = 0, VfrExpanded = false, FpsBase = 0, FpsMode = 0, FpsOffset = 0, FpsExpanded = true,
            DedupOn = true, DedupModel = 1, DedupAnime = 4, DedupSmart = 0, DedupThr = 0.01,
            Scene = false, SceneThr = 0.3, TimeStep = 0.5, Tta = false, OutDir = "", CustomW = "1920", CustomH = "1080",
            DedupAlgo = 3, DedupHi = 12, DedupLo = 5, DedupFrac = 0.33, DedupSadThr = 3, DedupSsimThr = 0.97, ContentFps = 0,
            DedupMotionComp = true, DedupOnlyTrueHold = true, ManualProtectSmallMotion = true, DedupPhaseAlign = true,
            PostSharpen = 15, PostClarity = 15, PostUsm = 15, PostDetail = 15, PostDeblur = 0, PostAa = 0,
            Jello = 0, MotionBlur = 0, DeShake = false, Quality = AlhPro.Core.VideoQualityPolicy.StoredHigh, BitrateMbps = 0, Codec = 0, Format = 0,
            FastMode = false, Mute = false, VideoDenoiseOn = false, VideoDenoiseStrong = -1, DenoiseKind = 0,
        })),
        // 【Rev 保持 1 · 2026-09-13 核过】这个预设的「边缘抗锯齿」本来就是 0(PostAa = 0,整组后处理全 0),
        //   本次"官方预设 AA 一律清零"对它【没有任何改动】,故【刻意不提 Rev】:
        //   提 Rev 只会把用户对它其它参数的自定义整份覆盖掉(EnsureBuiltinPresets 的覆盖规则),得不偿失。
        // 【Rev 2 → 退回 1 · 2026-09-15 当天定稿】当时为了"转场识别默认改开"提过一次 Rev(1 → 2);
        //   该口径已被用户撤回(默认关、可开可关)⇒ Scene 改回 false、Rev 退回 1,理由同上一个预设处那段。
        // 【2026-09-25 · 只改出厂值,Rev 一个字都不动】(t46 复核留下的唯一 low)下面这行原写 `Engine = 0` ——
        //   那是 waifu2x 的**退役存值**(视频页 2026-09-25 已按用户裁定删掉这个档位)。本预设 `Up = false`
        //   (不超分)⇒ **不会跑错引擎**(t46 已实测),但点一下它就会多打一行「视频页已移除 waifu2x…已改用
        //   Real-ESRGAN」的迁移日志 —— 对一个"根本没开超分"的预设是多余的解释。现在按 Real-ESRGAN 的存值
        //   (1)写,推荐值与界面现状一致。
        //   ⚠ **不许为此提 Rev**:一提,`OfficialRev < 基线` 成立,就会把老用户对这个官方预设的其它自定义
        //   (去重档位、帧率基准等)整份覆盖掉 —— 那正是要避免的。代价照实说:老机器上**已经存在**的那份
        //   同名官方预设仍是 Engine=0(不会被刷新),点它照旧多一行迁移日志,但不会跑错引擎。这个取舍是刻意的。
        ( "去重补帧4x", 1, new Func<VideoSettings>(() => new VideoSettings
        {
            Remember = true, Up = false, Engine = 1, Scale = 1, Gpu = 0,
            Interp = true, Model = 0, UpWaifu2xModel = 0, UpEsrganModel = 0, InterpScale = 2,
            Target = false, TargetFps = "", VfrMode = 0, VfrExpanded = false, FpsBase = 0, FpsMode = 0, FpsOffset = 0, FpsExpanded = false,
            DedupOn = true, DedupModel = 0, DedupAnime = 0, DedupSmart = 1, DedupThr = 0.01,
            Scene = false, SceneThr = 0.3, TimeStep = 0.5, Tta = false, OutDir = "", CustomW = "1920", CustomH = "1080",
            DedupAlgo = 3, DedupHi = 12, DedupLo = 5, DedupFrac = 0.33, DedupSadThr = 3, DedupSsimThr = 0.97, ContentFps = 0,
            DedupMotionComp = true, DedupOnlyTrueHold = true, ManualProtectSmallMotion = true, DedupPhaseAlign = true,
            PostSharpen = 0, PostClarity = 0, PostUsm = 0, PostDetail = 0, PostDeblur = 0, PostAa = 0,
            Jello = 0, MotionBlur = 0, DeShake = false, Quality = AlhPro.Core.VideoQualityPolicy.StoredHigh, BitrateMbps = 0, Codec = 0, Format = 0,
            FastMode = false, Mute = false, VideoDenoiseOn = false, VideoDenoiseStrong = -1, DenoiseKind = 0,
        })),
        // 【2026-09-22 用户裁决:删掉这条官方预设】用户原话:「1x修复那个我不是给他删掉了吗 怎么还有」。
        // 【查实】它确实是 2026-09-21 22:27:09 由上一个会话**新加**的官方预设(日志:
        //   `[内置预设] 已创建官方预设「1x 修复（不放大）」(基线 Rev 1)`),不是用户自己建的;
        //   用户今天 12:58:43 在界面上把它删了 —— 但**删不掉**:`EnsureBuiltinPresets` 的规则是
        //   「缺失 → 用官方默认创建」⇒ 官方预设**下次启动会自己回来** ✗。
        // 【所以正确的删除位置就在这里,不在界面上】从 BuiltinPresets() 里删掉这条,它才真正不再出现
        //   (已在用户机器上删掉的那份也不会被重建,因为基线里已经没有它了)。
        // 【留下的教训(写给后来人)】官方预设是"自愈"的:**在界面上删只会让它下次启动时回来**。
        //   要真正移除一条官方预设,必须从这里删。若哪天要做"用户删了就别再建",那需要一个 tombstone
        //   (记住"用户删过哪些官方预设"),而不是靠界面删除 —— 那是另一趟活。
        //
        // ~~【新增官方预设 · 2026-09-21】「1x 修复（不放大）」的原始设计与理由~~(已随本条一起删除):
        //   1x 修复档此前没有任何官方预设覆盖,而它连超分阶段都不走(Anime4K 着色器 / 2x 缩回两条路),
        //   用户很难看出该选哪个模型 → 给一条一键配好的。用 VideoModelOrder.Anime4kIndex(= 8) 具名常量。
    };

    /// <summary>确保每个官方内置预设存在,并把【参数基线过旧】的官方预设更新到新基线。
    /// 规则:
    ///   · 缺失 → 用官方默认创建(标记官方 + 记下当前 Rev)。
    ///   · 自建同名保留参数并自动加后缀，官方名保留给内置项。
    ///   · 同名、是官方、且 OfficialRev &lt; 当前 Rev → 用新基线【覆盖参数】并记下新 Rev(只覆盖这一次)。
    ///     这条是刻意为之:老用户手里的"老动漫通用"必须被更新,否则永远带着旧档位(如旧的"智能+一拍二"去重)。
    ///   · 用户自建的其它预设(名字不同)一律不碰、不删、不改参数。
    /// 以后想再更新某项默认参数:把 BuiltinPresets() 里【那一项】的 Rev 加 1 即可 —— 只加那一项,
    /// 否则会连带覆盖用户对其它官方预设的自定义。</summary>
    private void EnsureBuiltinPresets()
    {
        try
        {
            var list = LoadPresets();
            bool changed = false;
            int updated = 0;
            foreach (var (name, rev, make) in BuiltinPresets())
            {
                var existing = list.FirstOrDefault(x => x.IsOfficial && x.Name == name);
                if (existing == null)
                {
                    // 缺失 → 用官方默认参数创建,标记官方,排在已有预设之前(官方靠前)
                    list.Insert(0, new VideoPreset
                    {
                        Name = name,
                        SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " · 内置",
                        IsOfficial = true,
                        OfficialRev = rev,
                        Params = make(),
                    });
                    changed = true;
                    AppLogger.Info($"[内置预设] 已创建官方预设「{name}」(基线 Rev {rev})");
                    continue;
                }
                if (existing.OfficialRev < rev)
                {
                    existing.Params = make();
                    existing.OfficialRev = rev;
                    changed = true;
                    updated++;
                    AppLogger.Info($"[内置预设] 已把官方预设「{name}」更新到新基线(Rev {rev}):"
                        + "该预设参数已按新版重置;其余官方预设与你自建的预设未动");
                }
            }
            if (changed)
            {
                if (!SavePresets(list)) return;
                AppLogger.Info($"[内置预设] 官方预设检查完成(缺失已补 / 重名已分开 / 基线过旧已更新 {updated} 项;用户自建预设未动)");
            }
        }
        catch { }
    }

    /// <summary>【2026-09-15 · 界面清理的兼容日志】老设置/老预设里可能带着**已被删除的选项**的旧值
    /// (`VfrMode=1` 不启用、`FpsBase=1` 匀速、`SmoothTimeline=false`、`VfrExpanded=true`;
    /// 2026-09-21 起又多了「果冻修复」那三个字段 `Jello`/`MotionBlur`/`DeShake`)。
    /// 这些值现在一律**按内建口径处理**(不采纳),所以只在"旧值与内建值不一致"时写一行 `[记忆] …`,
    /// 把"哪几项被忽略了"说清楚 —— 排查"我明明设过怎么没生效"时唯一的线索就是这行。
    /// **不写不发生**(值本来就是内建口径时不刷屏),**不需要新 Rev**(语义是"永久内建",写回内建值即幂等)。
    /// 返回 true 表示写过日志(供 QA 工具断言)。</summary>
    private static bool WarnIfLegacyTimelineOptions(VideoSettings d)
    {
        if (d is null) return false;
        var items = new System.Collections.Generic.List<string>();
        if (d.VfrMode != 0) items.Add($"可变帧率保护={d.VfrMode}(0=自动)");
        if (d.VfrExpanded) items.Add("可变帧率保护面板=展开");
        if (!d.SmoothTimeline) items.Add("平滑时间轴=关");
        if (d.FpsBase != 0) items.Add($"输出帧率基准={d.FpsBase}(0=真实时间轴)");
        // 【2026-09-21】「转场阈值」已从"被删选项"里移除:滑块恢复 ⇒ 它重新是用户的选项,
        // 老值会被正常采纳(见 ApplyVideoParams),不能再报"已按内建口径忽略"。
        // 【2026-09-21 果冻修复那三个老字段也归到这一类,但**故意只写字段名、不写功能名**】
        // 用户确认过的验收判据之一是「用老设置文件启动一次,日志里不再出现果冻/去抖相关的参数行」——
        // 那句"参数行"指的是处理端真的把这两个滤镜挂上去时打的那一行(已删)。这里这一行是**另一回事**:
        // 它说的是"老文件里存的这个值被忽略了",属于本仓库"不许静默改变行为"的兼容日志(同族的
        // VfrMode/FpsBase/SmoothTimeline 都在这一行里)。所以留着它,但把措辞换成设置文件里的**字段名**:
        // 既让用户查得到"我明明开过去抖怎么没生效",又不让日志里再出现那个已删除功能的名字。
        if (d.MotionBlur != 0) items.Add($"MotionBlur={d.MotionBlur}(该选项已从界面删除,处理端不再使用)");
        if (d.Jello != 0) items.Add($"Jello={d.Jello}(该选项已从界面删除,处理端不再使用)");
        if (d.DeShake) items.Add("DeShake=开(该选项已从界面删除,处理端不再使用)");
        if (items.Count == 0) return false;
        AppLogger.Info($"[记忆] 设置里有已删除的选项,已按内建口径忽略(这些选项现在固定/不需要用户设置):"
            + string.Join("、", items));
        return true;
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile))
            {
                _settingsLoaded = true;   // 首次使用(无文件):放行保存,否则永远记不住
                AppLogger.Warn("[记忆] 视频设置加载: 文件不存在(首次使用),放行保存");
                return;
            }
            var d = AlhPro.Core.LocalJson.Read<VideoSettings>(SettingsFile, why => AppLogger.Warn("Video 设置损坏，尝试读取上次备份: " + why));
            if (d is null) { _settingsLoaded = true; AppLogger.Warn("[记忆] 视频设置加载: 反序列化返回 null,放弃恢复"); return; }
            // 【界面清理的兼容日志】老设置里若带着"已被删掉的选项"的旧值,这里说清楚它们被忽略了(不写不发生)
            WarnIfLegacyTimelineOptions(d);
            // 超分模型下拉改过顺序:先把老序号换算成新序号,并立刻写回(只做一次,见 MigrateEsrganModelOrder)
            // 「转场识别」默认口径由关改开:同样是**一次性**迁移 + 立刻写回(见 MigrateSceneDefault)。
            // 【必须在 ApplyVideoParams 之前】下面恢复界面时会用 d.Scene 覆盖 SceneCheck,
            // 迁移得先改完 d.Scene,否则界面恢复的还是老值(false)。
            bool migrated = MigrateEsrganModelOrder(d);
            if (MigrateSceneDefault(d)) migrated = true;
            // 【后处理刻度 2026-09-20 重新定标】老设置里的 5 档强度按"等效强度"换算到新刻度
            // (新刻度:滑块 100 = 该档实测安全上限)⇒ 同一份设置的**画面强度不变**,只是数字变了。
            if (MigratePostStrengths(d)) migrated = true;
            if (MigrateDenoiseStrength(d)) migrated = true;
            // 【2026-12-21】导出码率免费版兜底:自动码率已删除、极高/自定义码率仅限专业版
            if (MigrateFreeEditionOptions(d)) migrated = true;
            if (migrated)
            {
                // 迁移日志已在各自方法里统一写过(含前后值/前后 Rev),此处只负责立刻写回盘
                try { AppSettings.WriteAtomic(SettingsFile, System.Text.Json.JsonSerializer.Serialize(d), flushToDisk: false); } catch { }
            }
            AppLogger.Info($"[记忆] 视频设置加载: Remember={d.Remember}, Up={d.Up}, Engine={d.Engine}, Scale={d.Scale}, UpEsrganModel={d.UpEsrganModel}, RealCuganModel={d.RealCuganModel}, InterpModel={d.Model}, InterpScale={d.InterpScale}, Quality={d.Quality}, Format={d.Format}, Codec={d.Codec}, 文件时间={File.GetLastWriteTime(SettingsFile):HH:mm:ss}");
            _suppressEvents = true;
            VideoRememberCheck.IsChecked = d.Remember;
            if (d.Remember)
            {
                try
                {
                    // 只在启动恢复本机偏好。移动盘暂时离线时保留路径，导出时再校验。
                    SelectedOnlyCheck.IsChecked = d.SelectedOnly;
                    if (!string.IsNullOrWhiteSpace(d.OutDir))
                    {
                        _customOutDir = d.OutDir;
                        OutFileBox.Text = d.OutDir;
                    }
                    ApplyVideoParams(d);
                    AppLogger.Info($"[记忆] 视频设置恢复完成: 界面 Engine={VideoEngineRadios.SelectedIndex}, Scale={VideoScaleRadios.SelectedIndex}, 超分模型={CurrentEngineModelForDisplay().Model}, InterpModel={InterpModelCombo.SelectedIndex}, Quality={QualityCombo.SelectedIndex}, Format={FormatCombo.SelectedIndex}, Codec={CodecCombo.SelectedIndex}");
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[记忆] ApplyVideoParams 恢复中断: {ex.Message} | 堆栈 {ex.StackTrace}");
                }
            }
            else
            {
                AppLogger.Info("[记忆] 已关闭记住上次，使用默认视频参数");
            }
            _suppressEvents = false;
            _settingsLoaded = true;   // 加载完成,此后才允许保存(防构造/加载期 -1 污染)
            UpdateOptions();   // 恢复后刷新 UI 状态(提示/滑条数值等)
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[记忆] 视频设置加载异常: {ex.Message} | {ex.StackTrace}");
            _suppressEvents = false;
            _settingsLoaded = true;
        }
    }

    /// <summary>把一份 VideoSettings 快照应用到当前页面 UI(校验范围后赋值,避免越界)。
    /// 供「记住上次参数加载」(d.Remember)与「应用参数预设」共用。
    /// 调用方负责用 _suppressEvents 抑制事件回写(避免应用过程中触发 SaveSettings)。</summary>
    private void ApplyVideoParams(VideoSettings d)
    {
        UpscaleToggle.IsChecked = d.Up;
        // 兼容旧设置:存盘沿用旧约定 0=waifu2x / 1=Real-ESRGAN / **2=历史值(自 v1.1.0 起按 Real-ESRGAN 解释)**
        // / 3=Real-CUGAN(2026-09-24 重新随包后新增)。界面**只剩两项**:Real-ESRGAN(0)/ Real-CUGAN(1),
        // 所以必须经 EngineFromStored 换算,否则老用户存的选择会被顺序调整翻转。
        // 【真机事故 · 2026-09-24 修】原先这里的守卫写的是 `d.Engine is >= 0 and <= 2` ——
        // **把新值 3 挡在外面**,于是"选 Real-CUGAN → 重启 → 静默变回 Real-ESRGAN"(实测两次:
        // 文件里 Engine=3、日志"恢复完成: 界面 Engine=0"、那次预览实跑 engine=realesrgan)。
        // 判据现在收进 AlhPro.Core.EngineChoice.IsKnownStored(纯逻辑 + 单测),别再在这里写区间。
        if (AlhPro.Core.EngineChoice.IsKnownStored(d.Engine))
        {
            // 【2026-09-25 用户裁定:视频页移除 waifu2x】**显式迁移**:旧存档里的 Engine=0(waifu2x)
            // 现在落到 Real-ESRGAN(FromStored),并在这里写一行可读日志说明为什么 ——
            // 不许让它只是"越界兜底碰巧变成 Real-ESRGAN"(那样用户看到的只有自己的设置悄悄变了)。
            if (AlhPro.Core.EngineChoice.IsRetiredWaifu2x(d.Engine))
            {
                AppLogger.Info($"[记忆] {AlhPro.Core.EngineChoice.Waifu2xRetiredNotice}(日志/文件里的 Engine=0 已规范化)");
                Log("ℹ " + AlhPro.Core.EngineChoice.Waifu2xRetiredNotice);
            }
            VideoEngineRadios.SelectedIndex = EngineFromStored(d.Engine);
        }
        // 放大倍数索引:0=1x 修复 1=2x 2=3x 3=4x(第 5 项「自定义分辨率」已于 2026-09-25 按用户要求移除)。
        // 【迁移动机】用户原话:自定义分辨率鸡肋、容易出问题 ⇒ 入口与面板一并删掉。
        // 老设置里存着 4 的用户**明确回退到 2x**(与历史上第一次删除时的规则一致),下次保存会自动规范化成 1,
        // 不会再出现"面板不存在却仍停在自定义档"的悬挂状态。CustomW/CustomH 两个字段仍留在设置模型里(仅为兼容旧文件),
        // 程序内已不再读取它们。
        if (d.Scale is >= 0 and <= 3) VideoScaleRadios.SelectedIndex = d.Scale;
        else if (d.Scale == 4) VideoScaleRadios.SelectedIndex = 1;   // 旧的「自定义分辨率」→ 2x
        if (d.PostSharpen is >= 0 and <= 100) SharpenSlider.Value = d.PostSharpen;
        if (d.PostClarity is >= 0 and <= 100) ClaritySlider.Value = d.PostClarity;
        if (d.PostUsm is >= 0 and <= 100) UsmSlider.Value = d.PostUsm;
        if (d.PostDetail is >= 0 and <= 100) DetailSlider.Value = d.PostDetail;
        // 【已移除 去模糊】视频页没有该滑杆了(ffmpeg 无反卷积,那档名不副实);旧设置里的值忽略即可。
        // 【已移除 边缘抗锯齿 · 2026-09-19】滑条按用户要求删除(实测肉眼不可见、4K 每帧仍要 27~35ms);
        //   旧预设/旧设置文件里的 PostAa 一律忽略(见 VideoSettings.PostAa 的兼容说明)。
        if (d.PostEdge is >= 0 and <= 100) PostEdgeSlider.Value = d.PostEdge;
        // 【2026-09-21 果冻修复整块已删】**故意不读 d.MotionBlur / d.DeShake**(原先这两行就是读它们的)。
        // 界面控件与处理端滤镜链都已删除 ⇒ 即使老设置文件里存着"中/强"或"去抖=开",也**一个字节都不采纳** ——
        // 否则就会出现"界面上没有了、处理时还在偷偷加 CPU 逐帧滤镜"的静默行为(本仓库最忌讳的一类 问题)。
        // 字段本身保留在 VideoSettings 里(反序列化兼容 + 预设快照结构稳定)。
        // 【2026-12-21】导出码率：旧值 0=自动(已删)、4=极高/5=自定义(专业版)统一回落「高」;
        // 界面序号与存盘码分离(新界面 0=低 1=中 2=高 / 3=极高 4=自定义占位)。
        int qualityStored = AlhPro.Core.VideoQualityPolicy.NormalizeStored(d.Quality);
        int qualityUiIndex = AlhPro.Core.VideoQualityPolicy.StoredToUiIndex(qualityStored);
        QualityCombo.SelectedIndex = qualityUiIndex;
        _lastFreeQualityIndex = qualityUiIndex;
        BitrateBox.Text = "";
        if (BitrateRow != null) BitrateRow.Visibility = Visibility.Collapsed;
        if (d.Quality != qualityStored)
            AppLogger.Info($"[记忆] 导出码率档位回落:旧值 {d.Quality} → {AlhPro.Core.VideoQualityPolicy.LabelStored(qualityStored)}(自动已删除;极高/自定义码率为专业版功能)");
        if (d.Codec is >= 0 and <= 1) CodecCombo.SelectedIndex = d.Codec;
        if (d.Format is 0 or 1) FormatCombo.SelectedIndex = d.Format;
        FastModeCheck.IsChecked = d.FastMode;
        // 【平滑时间轴:控件已移除(2026-09-15 用户定调)】**故意忽略 d.SmoothTimeline** ——
        // 老设置文件里存的 `false` 不再能把功能关掉:该功能固定启用(处理侧恒传 smoothTimeline: true)。
        // 字段本身保留在 VideoSettings 里(反序列化兼容、预设快照不丢字段),但读取时一律不采纳;
        // 写盘时由 CollectVideoParams 按"启用"盖章,避免"老 false 又把它关掉"。
        MuteCheck.IsChecked = d.Mute;
        DenoiseToggle.IsChecked = d.VideoDenoiseOn;
        // 【2026-09-21】强度多了第 4 项「自动」(索引 3,追加在最后 ⇒ 老的 0/1/2 含义不变、无需迁移)。
        if (d.VideoDenoiseStrong is >= 0 and <= 3) SetDenoiseStrengthIndex(d.VideoDenoiseStrong);
        else SetDenoiseStrengthIndex(AlhPro.Core.DenoiseStrengthOrder.Weak);
        if (d.DenoiseKind is >= 0 and <= 2 && DenoiseKindCombo != null) DenoiseKindCombo.SelectedIndex = d.DenoiseKind;
        ApplyBlurOptions(d.GetBlurOptions());
        BlurToggle.IsChecked = d.BlurEnabled;
        InterpToggle.IsChecked = d.Interp;
        // 0~2=免费 RIFE 模型；3 起为专业版占位项，老设置/旧预设即使写了 3+ 也绝不真正选中。
        if (d.Model is >= 0 and <= 2 && d.Model < InterpModelCombo.Items.Count) InterpModelCombo.SelectedIndex = d.Model;
        else InterpModelCombo.SelectedIndex = 0;
        // 恢复超分模型(Real-ESRGAN 的模型下拉,越界回退 0)。
        // 【2026-09-25】waifu2x 的模型下拉已随引擎项删除 ⇒ 它的 `UpWaifu2xModel` 字段不再被读取
        // (字段留在设置模型里只为兼容旧 JSON,程序内不再用它)。
        if (VideoEsrganModelCombo.Items.Count > 0 && d.UpEsrganModel is >= 0 && d.UpEsrganModel < VideoEsrganModelCombo.Items.Count)
            VideoEsrganModelCombo.SelectedIndex = d.UpEsrganModel;
        else VideoEsrganModelCombo.SelectedIndex = 0;
        // 【2026-09-24】Real-CUGAN 的模型下拉同样按序号恢复;越界(或老文件没这个字段)落到 0 = 保守档。
        if (VideoRealcuganModelCombo is { } cuganCombo)
            cuganCombo.SelectedIndex = d.RealCuganModel >= 0 && d.RealCuganModel < cuganCombo.Items.Count
                ? d.RealCuganModel : 0;
        // 旧设置的补帧序号若指向专业版占位项，回到免费默认模型。
        if (ALHPro.ProFeatureGate.IsProItem(InterpModelCombo.SelectedItem)) InterpModelCombo.SelectedIndex = 0;
        // 恢复期抑制事件，手动记录最后选中的免费补帧模型。
        if (InterpModelCombo.SelectedIndex >= 0) _lastFreeInterpModelIdx = InterpModelCombo.SelectedIndex;
        // 【顺序有讲究:必须先落 `_lastScaleIndex`,再动下拉选中项】
        // 若这里直接 `InterpScaleRadios.SelectedIndex = d.InterpScale`,紧接着 `SetTargetFpsSelection` 把选中项
        // 切到「指定帧率」(6),而 `UpdateOptions()` 里那句"记下用户选的真实倍率(选中 6 时不覆盖)"就变成
        // "一个都不记" ⇒ `_lastScaleIndex` 停在初值 0。后果有两处,都是静默的:
        //   ① 重启后点回任一倍率(或换回不支持指定帧率的老模型)= 高倍率设置被悄悄降成 2x;
        //   ② `CollectVideoParams()` 用 `CurrentScaleIndex()` 存档 ⇒ 下次写盘把 2x 写进预设/记忆参数里。
        // 所以:先赋值 `_lastScaleIndex`(它就是"上一个真实倍率",与控件选中项解耦),再让选中项去驱动界面联动。
        if (d.InterpScale is >= 0 and <= 5)   // 补帧倍率 0~5=2x/3x/4x/8x/12x/16x(旧只<=3,漏了12x/16x导致选高倍率重开回默认2x)
        {
            _lastScaleIndex = d.InterpScale;
            InterpScaleRadios.SelectedIndex = d.InterpScale;
        }
        // 指定输出帧率:老设置里存的是"是否指定 + 那个数",回填到下拉(能对上屏幕刷新率/预设档就选那一档)
        SetTargetFpsSelection(d.Target, d.TargetFps);
        // 【2026-09-15 起:以下三个"已被删掉的选项"一律**忽略**老设置里的值】
        //   · d.VfrMode / d.VfrExpanded —— 「可变帧率保护」面板已删,固定为"自动";
        //   · d.FpsBase —— 「补帧输出帧率基准」已删,固定为"真实时间轴";
        //   · d.SmoothTimeline —— 「平滑时间轴」勾选框已删(见上面那行注释),固定为开。
        // 【d.SceneThr 已从这一组里移出 · 2026-09-21】「转场阈值」滑块恢复了 ⇒ 它**重新成为用户的选项**,
        // 所以下面恢复界面时按老值回填(见 SceneThr 那行);不再是"读了也要忽略"的字段。
        // 其余三个字段本身保留(反序列化兼容);写盘时由 CollectVideoParams 写回内建值 ⇒ 老文件里的旧值不会被反复改写,
        // 也不会让"删了控件却没删功能"这类事故发生。有旧值时写一行 [记忆] 日志(见 WarnIfLegacyTimelineOptions)。
        if (d.FpsMode is 0 or 1 or 2) FpsModeRadios.SelectedIndex = d.FpsMode;
        if (d.FpsOffset is >= -20 and <= 0) FpsOffsetSlider.Value = d.FpsOffset;
        // 【Item 33 对齐专业版】视频帧率面板常显(不再支持折叠);VideoSettings.FpsExpanded 字段保留兼容旧 JSON,读取忽略。
        FpsPanel.Visibility = Visibility.Visible;
        DedupCheck.IsChecked = d.DedupOn;   // 预设里去重开关,勾/不勾都要设置(否则关的预设不会取消勾选)
        // 去重仅有 3 个可保存模式(0智能/1动漫/2手动)，“更多”只作专业版引导。
        // 动漫档位只有 5 项。原来这里写的是 <=5 / <=6:老文件或别的预设里只要出现 3~5(早期版本确实有过更多档),
        // 就会给 ComboBox 赋一个越界下标 → WinUI 把 SelectedIndex 清成 -1 → 保存时写 -1、
        // 或运行时 `SelectedIndex + 1 = 0` 表示"去重关闭" → **用户勾着去重却被静默关掉**。
        // 越界值一律回退到安全档(模式=智能检测 0 / 动漫档=一拍二 0),不再静默关功能。
        if (d.DedupModel is >= 0 and <= 2)
            DedupModelCombo.SelectedIndex = d.DedupModel;   // 预设存当前去重模式索引,直接赋
        else
            DedupModelCombo.SelectedIndex = 0;
        if (d.DedupAnime is >= 0 and <= 4)
            DedupAnimeCombo.SelectedIndex = d.DedupAnime;   // 预设存当前档位索引,直接赋
        else
            DedupAnimeCombo.SelectedIndex = 0;
        if (d.DedupSmart is 0 or 1 or 2) DedupSmartCombo.SelectedIndex = d.DedupSmart;
        if (d.DedupAlgo is >= 0 and <= 3) DedupAlgoCombo.SelectedIndex = _algoCoreToUi[d.DedupAlgo];
        if (d.DedupHi is >= 4 and <= 24) DedupHiSlider.Value = d.DedupHi;
        if (d.DedupLo is >= 2 and <= 10) DedupLoSlider.Value = d.DedupLo;
        if (d.DedupFrac is >= 0.1 and <= 0.6) DedupFracSlider.Value = d.DedupFrac;
        if (d.DedupSadThr is >= 0.5 and <= 10) DedupSadSlider.Value = d.DedupSadThr;
        if (d.DedupSsimThr is >= 0.9 and <= 0.999) DedupSsimSlider.Value = d.DedupSsimThr;
        ManualProtectSmallMotionCheck.IsChecked = d.ManualProtectSmallMotion;
        var pa = d.DedupPhaseAlign;
        DedupPhaseAlignAnimeCheck.IsChecked = pa;
        DedupPhaseAlignManualCheck.IsChecked = pa;
        // 【空值必须显式清空(2026-09-12 自检)】原来只有"值合法"时才赋值,快照里是 0/空就不管 →
        // 界面上**上一个预设(或手填)的残留值会渗进这一次运行**。内容帧率这一项尤其致命:
        // 手动-内容帧率采样算法读的就是这个输入框,残留一个旧值 = 按错误的帧率抽帧,画面被抽稀,
        // 而界面上看不出任何异常。现在:合法就填,非法/为空一律清空(回到"待填写"语义)。
        if (double.IsFinite(d.ContentFps) && d.ContentFps > 0)
            ContentFpsBox.Text = d.ContentFps.ToString("R", CultureInfo.InvariantCulture);
        else
            ContentFpsBox.Text = "";
        if (d.DedupThr is >= 0.001 and <= 0.5) DedupSceneSlider.Value = d.DedupThr;
        // 【d.Scene = 用户自己存的值,原样采纳】迁移(MigrateSceneDefault)只对齐版本号、**不改用户的勾选** ——
        // 升级前是勾的就还是勾的、没勾的就还是没勾的(默认值是 false,只作用于"没有历史值"的新用户/重置)。
        SceneCheck.IsChecked = d.Scene;
        _sceneFollowsBlur = d.ShouldFollowBlur();
        // 【转场阈值滑块 · 2026-09-21 恢复读取】老设置/老预设里的 SceneThr 原样采纳(那是用户自己的选择),
        // 只做两件保护:① 吸附到刻度(老值可能是 0~1 之间的任意数,不是刻度上的点);② Snap 内部把越界值夹进
        // [0.15, 0.90](旧滑块时代的极小值如 0.01 会被夹到 0.15,否则判据会被拉到极端)。
        // 【这一步为什么必须"读回来"】上一版是"忽略 d.SceneThr、写盘写内置 0.3" —— 那时的滑块不存在,
        // 忽略是对的;现在滑块回来了,再忽略就等于"用户调过的值每次启动都被重置",那才是静默改行为。
        SceneSlider.Value = AlhPro.Core.SceneThresholdMap.Snap(d.SceneThr);
        bool anyPost = d.PostSharpen > 0 || d.PostClarity > 0 || d.PostUsm > 0
            || d.PostDetail > 0 || d.PostEdge > 0;
        if (PostAdjustToggle != null) PostAdjustToggle.IsChecked = d.PostAdjustEnabled ?? anyPost;
        if (_foldReady) SyncFoldPanels(instant: true);
    }

    // ---------- 参数预设 UI 逻辑 ----------
    /// <summary>把当前页面全部参数存为一个预设(命名对话框;上限 100)。</summary>
    private async void SavePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        var list = LoadPresets();
        if (list.Count >= MaxPresets)
        {
            AppLogger.UserAction("视频:存为预设被拒(已达上限 100)");
            await ShowPresetHintAsync($"已达上限 {MaxPresets} 个预设,请先删除部分预设再新建。");
            return;
        }
        // 命名对话框(带默认名"预设 N")
        string defaultName = "预设 " + (list.Count + 1);
        var box = new TextBox { Text = defaultName, PlaceholderText = "给它起个名字(如:动漫 4x 补帧优)" };
        var dlg = new ContentDialog
        {
            Title = "保存为预设",
            Content = new StackPanel
            {
                Spacing = 10,
                Children = {
                    new TextBlock { Text = "记录当前全部处理参数(超分/后处理/补帧/去重/码率/格式等,不含输出路径)。", TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
                    box,
                },
            },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        try { if (await ALHPro.SafeDialog.ShowAsync(dlg, "确认框") != ContentDialogResult.Primary) return; } catch { return; }
        string name = box.Text.Trim();
        if (name.Length == 0) name = defaultName;
        name = UniquePresetName(name, list);
        var preset = new VideoPreset
        {
            Name = name,
            SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Params = CollectVideoParams(),
        };
        list.Add(preset);
        if (!SavePresets(list))
        {
            await ShowPresetHintAsync("预设未保存。请检查预设文件是否损坏、磁盘空间和写入权限。");
            return;
        }
        AppLogger.UserAction($"视频:存为预设「{name}」(共 {list.Count} 个)");
        await ShowPresetHintAsync($"已保存预设「{name}」。点「使用预设」可查看、应用、删除。");
    }

    /// <summary>打开预设窗口:一个独立弹窗,可滚动列表选择预设(点选高亮)、排序、应用、删除。
    /// 注意:ContentDialog 不能嵌套显示,应用/删除的确认与反馈都先关闭本窗口再弹(避免同窗口冲突)。</summary>
    private async void OpenPresetWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        var list = LoadPresets();
        if (list.Count == 0)
        {
            await ShowPresetHintAsync("还没有任何预设。先点「保存预设」保存一个。");
            return;
        }
        string? pendingDel = null;   // 行内删除二次确认:记录待确认的预设名(非 null = 已点一次删除)
        bool exportMode = false;     // 导出多选模式:true=行显示复选框(勾选导出),false=垃圾桶
        var exportChecks = new System.Collections.Generic.List<(VideoPreset p, Microsoft.UI.Xaml.Controls.CheckBox cb)>();
        var sortCombo = new ComboBox { HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch };
        sortCombo.Items.Add("按创建时间(默认)");
        sortCombo.Items.Add("按名字 A→Z");
        sortCombo.Items.Add("按最近修改");
        sortCombo.SelectedIndex = 0;
        var topBar = new Grid { ColumnSpacing = 8 };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
        var sortLabel = new TextBlock { Text = "排序:", VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        var exportBtn = new Button { Content = "导出", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4) };
        var importBtn = new Button { Content = "导入", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4) };
        Grid.SetColumn(sortLabel, 0); Grid.SetColumn(sortCombo, 1); Grid.SetColumn(exportBtn, 2); Grid.SetColumn(importBtn, 3);
        topBar.Children.Add(sortLabel); topBar.Children.Add(sortCombo); topBar.Children.Add(exportBtn); topBar.Children.Add(importBtn);

        // 预设列表:用 ListView 系统原生选中高亮(保留 WinUI3 自带蓝色选中标识);
        // 不重设 ItemContainerStyle(否则会丢掉系统原生选中视觉),item 内容自己控制 padding
        var listView = new ListView { SelectionMode = Microsoft.UI.Xaml.Controls.ListViewSelectionMode.Single, MaxHeight = 360 };

        // 底部按钮:左「关闭」(灰) 右「应用预设」(蓝),自己控制位置/颜色(不用系统按钮,避免位置反转)
        var closeBtn = new Button { Content = "关闭", HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch };
        var applyBtn = new Button
        {
            Content = "应用预设",
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            Style = (Microsoft.UI.Xaml.Style)App.Current.Resources["AccentButtonStyle"],
        };
        var bottomBar = new Grid { ColumnSpacing = 8 };
        bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        Grid.SetColumn(closeBtn, 0); Grid.SetColumn(applyBtn, 1);
        bottomBar.Children.Add(closeBtn); bottomBar.Children.Add(applyBtn);

        // 底部按钮随模式切换:普通态=[关闭|应用预设],导出态=[取消|确定导出]
        void SetBottomMode()
        {
            if (exportMode)
            {
                closeBtn.Content = "取消";
                applyBtn.Content = "确定导出";
            }
            else
            {
                closeBtn.Content = "关闭";
                applyBtn.Content = "应用预设";
            }
        }

        var inner = new StackPanel { Spacing = 12 };
        inner.Children.Add(topBar);
        inner.Children.Add(listView);
        inner.Children.Add(bottomBar);

        // 系统按钮留空(自定义按钮接管)
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        inner.Children.Add(feedback);
        void Notify(string message)
        {
            feedback.Text = message;
            feedback.Visibility = Visibility.Visible;
        }
        if (_presetFileUnreadable) Notify("预设文件异常，当前为只读模式。可先导出可用预设，原文件已保留。");
        var displayed = new List<VideoPreset>();
        ContentDialog dlg = new()
        {
            Title = "选项",
            Content = inner,
            CloseButtonText = "",
            XamlRoot = this.XamlRoot,
        };

        // 刷新列表:每行=预设名(撑满)+ 最右小删除图标;行间分隔线(放在 item 内底部);悬停看摘要(限宽换行)
        void RebuildList()
        {
            var cur = SortedPresets(sortCombo.SelectedIndex);
            exportChecks.Clear();   // 每次重建都清空勾选记录(会随行重建重新填充）
            switch (sortCombo.SelectedIndex)
            {
                case 1: cur = cur.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList(); break;
                case 2: cur = cur.OrderByDescending(x => x.SavedAt, StringComparer.OrdinalIgnoreCase).ToList(); break;
            }
            displayed = cur;
            listView.Items.Clear();
            for (int i = 0; i < cur.Count; i++)            {
                var itemPanel = new StackPanel { Padding = new Microsoft.UI.Xaml.Thickness(12, 8, 4, 8) };
                // 行:预设名(撑满)+ 最右小删除图标
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
                // 行右侧:普通态=删除按钮;确认态=「确定删除?」+ ✓/✕
                var name = new TextBlock { Text = cur[i].Name + (cur[i].IsOfficial ? "  [官方]" : ""), FontSize = 14, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
                var tipText = new TextBlock { Text = BuildPresetSummary(cur[i]), TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, MaxWidth = 300 };
                ToolTipService.SetToolTip(name, tipText);
                var presetName = cur[i].Name;
                if (!cur[i].IsOfficial && pendingDel == presetName)
                {
                    // 确认态:预设名被覆盖为「确定要删除此预设吗?」,右侧放 ✓(确认)/✕(取消)
                    name.Text = "确定要删除此预设吗?";
                    name.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 229, 72, 77));
                    var confirmSpan = new StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 6, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
                    var okBtn = new Button { Content = "✓", FontSize = 14, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 168, 0)), MinWidth = 0, Padding = new Microsoft.UI.Xaml.Thickness(6, 2, 6, 2), Background = null, BorderThickness = new Microsoft.UI.Xaml.Thickness(0) };
                    var cancelBtn = new Button { Content = "✕", FontSize = 14, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 229, 72, 77)), MinWidth = 0, Padding = new Microsoft.UI.Xaml.Thickness(6, 2, 6, 2), Background = null, BorderThickness = new Microsoft.UI.Xaml.Thickness(0) };
                    ToolTipService.SetToolTip(okBtn, "确认删除");
                    ToolTipService.SetToolTip(cancelBtn, "取消");
                    okBtn.Click += (_, _) =>
                    {
                        var latest = LoadPresets();
                        var hit = latest.FirstOrDefault(x => !x.IsOfficial && x.Name == presetName);
                        if (hit == null || !latest.Remove(hit) || !SavePresets(latest)) { Notify("删除失败，请重新打开预设列表并检查写入权限。"); return; }
                        AppLogger.UserAction($"视频:删除预设「{presetName}」");
                        pendingDel = null;
                        if (latest.Count == 0) { try { dlg.Hide(); } catch { } return; }
                        RebuildList();
                    };
                    cancelBtn.Click += (_, _) => { pendingDel = null; RebuildList(); };
                    confirmSpan.Children.Add(okBtn); confirmSpan.Children.Add(cancelBtn);
                    Grid.SetColumn(confirmSpan, 1);
                    row.Children.Add(confirmSpan);
                }
                else
                {
                    if (exportMode)
                    {
                        // 导出多选模式:右侧显示【复选框】(勾选要导出的预设),替代垃圾桶
                        var cb = new Microsoft.UI.Xaml.Controls.CheckBox
                        {
                            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                            IsChecked = false,   // 默认不选,由用户勾选要导出的预设
                        };
                        exportChecks.Add((cur[i], cb));
                        Grid.SetColumn(cb, 1);
                        row.Children.Add(cb);
                    }
                    else if (!cur[i].IsOfficial)
                    {
                        // 普通态:垃圾桶图标(点一下进入确认态)
                        var delBtn = new Button
                        {
                            Content = "\uE74D",
                            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"),
                            FontSize = 13,
                            Background = null,
                            BorderThickness = new Microsoft.UI.Xaml.Thickness(0),
                            Padding = new Microsoft.UI.Xaml.Thickness(6, 2, 6, 2),
                            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                            MinWidth = 0,
                        };
                        delBtn.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 229, 72, 77));
                        ToolTipService.SetToolTip(delBtn, "删除该预设");
                        Grid.SetColumn(delBtn, 1);
                        delBtn.Click += (_, _) => { pendingDel = presetName; RebuildList(); };
                        row.Children.Add(delBtn);
                    }
                }
                row.Children.Add(name);
                Grid.SetColumn(name, 0);
                itemPanel.Children.Add(row);
                // 行间分隔线(非最后一行):放在 item 底部,与高亮边界对齐
                if (i < cur.Count - 1)
                    itemPanel.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 1, Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 44, 52)), Margin = new Microsoft.UI.Xaml.Thickness(0, 6, 0, 0) });
                listView.Items.Add(itemPanel);
            }
        }
        RebuildList();
        sortCombo.SelectionChanged += (_, _) => RebuildList();

        // 「应用预设」(右蓝):应用选中的预设后正常关窗
        applyBtn.Click += async (_, _) =>
        {
            if (exportMode)
            {
                // 「确定导出」:收集勾选的预设导出,然后退回普通态
                var selected = exportChecks.Where(x => x.cb.IsChecked == true).Select(x => x.p).ToList();
                if (selected.Count == 0)
                {
                    Notify("请先勾选要导出的预设。");
                    return;
                }
                await ExportPresetsAsync(selected, selected.Count == 1);
                exportMode = false;
                pendingDel = null;
                SetBottomMode();
                RebuildList();
                return;
            }
            int s = listView.SelectedIndex;
            if (s < 0) return;
            if (s >= displayed.Count) return;
            ApplyPreset(displayed[s]);
            try { dlg.Hide(); } catch { }
        };
        // 「关闭」(左灰):普通态=直接关窗;导出态=取消导出,退回普通态
        closeBtn.Click += (_, _) =>
        {
            if (exportMode)
            {
                exportMode = false;
                pendingDel = null;
                SetBottomMode();
                RebuildList();
                return;
            }
            try { dlg.Hide(); } catch { }
        };
        // 导出:进入多选模式(行显示复选框),底部按钮切「取消/确定导出」
        exportBtn.Click += (_, _) =>
        {
            exportMode = true;
            pendingDel = null;
            SetBottomMode();
            RebuildList();
        };
        // 导入:选文件导入,【不关窗】留在预设界面,刷新列表(导入后的新项出现在列表里即反馈)
        importBtn.Click += async (_, _) =>
        {
            try
            {
                int n = await ImportPresetsAsync(Notify);
                if (n <= 0) return;
                pendingDel = null;
                RebuildList();
            }
            catch (Exception ex) { AppLogger.Warn("打开视频预设失败: " + ex.Message); Notify("无法打开预设文件。"); }
        };
        try { await ALHPro.SafeDialog.ShowAsync(dlg, "提示"); } catch { }
    }

    /// <summary>按当前排序方式取预设列表(与预设窗口 listView 的显示顺序**严格一致**)。
    /// 【为什么必须抽成一处】"显示顺序"只能有一个定义:原先 RebuildList 自己排一次、而点「应用预设」时
    /// 又按原始(未排序)顺序去取,于是排序一切到「按名字」/「按最近修改」就会套错预设(2026-09-12 自检发现)。
    /// 现在两边都调它,显示序与取数序不可能再错位。新增排序方式:只改这里 + 排序下拉的文案。</summary>
    private static List<VideoPreset> SortedPresets(int sortIdx)
    {
        var cur = LoadPresets();
        return sortIdx switch
        {
            1 => cur.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            2 => cur.OrderByDescending(x => x.SavedAt, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => cur,   // 0 = 按创建时间(存储顺序)
        };
    }

    /// <summary>导出预设为一个 .alhpreset 文件(JSON 数组)。导出内容只含处理参数,不含输出路径/设备。</summary>
    private async Task ExportPresetsAsync(List<VideoPreset> presets, bool onlyOne)
    {
        if (presets.Count == 0) return;   // 无内容直接返回(窗口保持)
        var picker = new FileSavePicker();
        picker.FileTypeChoices.Add("ALH Pro 预设", new List<string> { ".alhpreset" });
        // 导出文件名带预设名:单个=该预设名;全部=第一个预设名+"等N个"。清洗非法文件名字符(\/:*?"<>|)
        picker.SuggestedFileName = presets.Count == 1
            ? UpscaleView.SafePresetFileName(presets[0].Name)
            : UpscaleView.SafePresetFileName(presets[0].Name) + $"等{presets.Count}个";
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        try
        {
            // 只保留要导出的处理参数(外层 VideoPreset 存 Name/SavedAt/Params;Params 已不含输出路径/设备)
            var json = AlhPro.Core.PresetPolicy.Serialize(presets);
            await File.WriteAllTextAsync(file.Path, json);
            AppLogger.UserAction($"视频:导出 {presets.Count} 个预设到 {file.Path}");
        }
        catch (Exception ex) { AppLogger.Warn("导出预设失败:" + ex.Message); }
    }

    /// <summary>导入 .alhpreset 文件(JSON 数组),合并到已有预设(重名自动加后缀;超上限 100 只取前 100)。返回导入数量。</summary>
    private async Task<int> ImportPresetsAsync(Action<string> notify)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".alhpreset");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return 0;
        // 【格式校验】视频预设必须是 .alhpreset(或内容含视频专属字段)。若误选图片预设(.alhimg),
        // 公开字段(如 Scale/Tta)会错读成视频参数且不提示——必须显式校验并明确提示,绝不静默混入。
        if (!file.FileType.Equals(".alhpreset", StringComparison.OrdinalIgnoreCase))
        {
            notify("文件不是视频预设格式。请导入「ALH Pro 视频预设」(.alhpreset)文件;图片预设(.alhimg)请在图片页导入。");
            return -1;
        }
        try
        {
            var json = await File.ReadAllTextAsync(file.Path);
            // 再校验内容确实含视频专属字段(Up/Interp 等),防"后缀对但内容是图片预设"的伪装
            var imported = AlhPro.Core.PresetPolicy.ReadEntries<VideoPreset>(json, image: false);
            int migrated = 0;
            foreach (var p in imported)
            {
                if (MigratePresetParams(p)) migrated++;
            }
            if (migrated > 0) AppLogger.Info($"导入预设:已按当前口径换算 {migrated} 个预设"
                + "(超分模型序号 / 降噪档位序号 / 后处理刻度;官方预设只迁前两项,刻度由官方基线负责)");
            var existing = LoadPresets();
            int added = 0;
            foreach (var p in imported)
            {
                if (existing.Count >= MaxPresets) break;
                // 去重:同名加后缀 " (2)", " (3)"...
                p.Name = UniquePresetName(p.Name, existing);
                p.IsOfficial = false;
                p.OfficialRev = 0;
                if (string.IsNullOrEmpty(p.SavedAt)) p.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                existing.Add(p);
                added++;
            }
            if (added == 0) { notify("没有可导入的预设，或已达到预设数量上限。"); return 0; }
            if (!SavePresets(existing)) { notify("导入未保存，请检查预设文件和写入权限。"); return -1; }
            notify($"已导入 {added} 个视频预设。" + (added < imported.Count ? "已达预设上限，其余未导入。" : ""));
            AppLogger.UserAction($"视频:导入 {added} 个预设(来自 {file.Path})");
            return added;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("导入预设失败: " + ex.Message);
            notify("导入失败，请确认文件是有效的视频预设。");
            return 0;
        }
    }

    /// <summary>应用一份预设:把快照套回当前页面(抑制事件回写),并给出应用反馈。</summary>
    private async void ApplyPreset(VideoPreset preset)
    {
        try
        {
            _suppressEvents = true;
            ApplyVideoParams(preset.Params);
            _suppressEvents = false;
            // 【界面清理的兼容日志】老预设里若带着"已被删掉的选项"的旧值,同样说清楚它们被忽略了
            // (预设是显式快照,别的参数照常套用;只有这几个已删除的选项按内建口径处理)
            WarnIfLegacyTimelineOptions(preset.Params);
            UpdateOptions();
            OnOptionChanged();   // 再触发一次完整联动:超分/补帧/引擎面板与模型下拉刷新,确保超分开关等真正生效
            Log($"已应用预设「{preset.Name}」");
            AppLogger.UserAction($"视频:应用预设「{preset.Name}」");
            await ShowPresetHintAsync($"已应用预设「{preset.Name}」——超分/后处理/补帧/去重等参数已按该预设套用。");
        }
        catch (Exception ex)
        {
            _suppressEvents = false;
            AppLogger.Error("应用视频预设失败", ex);
            await ShowPresetHintAsync("预设应用失败，请检查参数是否有效。");
        }
    }

    private static string DedupModelName(int idx) => idx switch
    {
        1 => "动漫模式",
        2 => "手动模式",
        _ => "智能检测",
    };

    /// <summary>动漫去重档位显示名 —— 与 DedupAnimeCombo 的 5 项一一对应。
    /// 一拍N 是有限动画的绘制节奏(每 N 帧才有一帧真内容),选错档位就采不到内容帧。</summary>
    private static string DedupAnimeName(int idx) => idx switch
    {
        0 => "去除一拍二",
        1 => "去除一拍三",
        2 => "去除一拍二与一拍三",
        3 => "半拍二",
        4 => "去除一拍四",
        _ => $"档位{idx}",
    };

    /// <summary>生成预设参数摘要(悬停提示):引擎/倍率/补帧/去重/后处理/码率等,多行文本。</summary>
    private static string BuildPresetSummary(VideoPreset p)
    {
        var d = p.Params;
        var sb = new System.Text.StringBuilder();
        // 官方预设:显示「官方」标记、不显示日期时间;用户自建预设显示保存时间
        sb.AppendLine(p.IsOfficial
            ? $"「{p.Name}」[官方]"
            : $"「{p.Name}」({p.SavedAt})");
        sb.AppendLine("超分: " + (d.Up
            // 【2026-09-24】引擎由两选一改成三选一(Real-ESRGAN / waifu2x / Real-CUGAN)。
            // 【2026-09-25】视频页又回到**两选一**(Real-ESRGAN / Real-CUGAN):waifu2x 已按用户裁定移除 ⇒
            // 摘要里的引擎名只可能是这两支(存档里的 0 走迁移,显示成 Real-ESRGAN)。
            // 存盘值口径见 EngineToStored:1=realesrgan、3=realcugan、0=退役 waifu2x(迁移)、历史的 2 仍按 Real-ESRGAN)。
            ? $"{EngineDisplayName(d.Engine)} · 倍率 {d.Scale switch { 0 => "1x", 1 => "2x", 2 => "3x", 3 => "4x", _ => "自定义" }} · 模型 {EngineModelDisplayName(d.Engine, d.UpWaifu2xModel, d.UpEsrganModel, d.RealCuganModel)}"
            : "关闭"));
        // 【2026-09-13 修 · 用户报告「去重补帧4x 的提示显示成 2x」】原实现直接印 {d.InterpScale}x ——
        // 那是下拉【序号】(0~5)不是倍率:「去重补帧4x」存的序号 2 就被打成 "2x";序号为 0 时更会打成 "0x",
        // 用户会以为自己选错了档。现在统一走 InterpScaleMap.Label(与实跑共用同一份映射,另有单测钉住)。
        // 【2026-09-16 补 · 指定帧率这一档要写全】只印 "60 fps(指定)" 会漏掉一件用户必须知道的事:
        // 真正补几倍是**按每个视频的内容帧率现算**的(同一份预设套到 24fps 与 30fps 素材上倍率不同)。
        // 所以把当时手选的倍率一并写出来,并点明"自动":用户一眼能看出该预设与「补帧 2x」那类预设的区别。
        sb.AppendLine("补帧: " + (d.Interp
            ? $"{(d.Model < 0 ? "?" : InterpModelName(d.Model))} · " +
              (d.Target && AlhPro.Core.FfprobeFps.TryParsePositiveFinite(d.TargetFps, out var tfPre)
                  ? $"{tfPre.ToString("0.##", CultureInfo.InvariantCulture)} fps(指定,倍率按各片帧率自动定)"
                  : AlhPro.Core.InterpScaleMap.Label(d.InterpScale)) +
              $"{(d.Tta ? " · TTA" : "")}"
            : "关闭"));
        sb.AppendLine("去重: " + (d.DedupOn
            ? DedupModelName(d.DedupModel) + (d.DedupModel == 1 ? "·" + DedupAnimeName(d.DedupAnime) : "")
            : "关闭"));
        bool hasAnyPost = d.PostSharpen > 0 || d.PostClarity > 0 || d.PostUsm > 0
            || d.PostDetail > 0 || d.PostEdge > 0;
        string postDisabledNote = d.PostAdjustEnabled == false && hasAnyPost ? "（已停用）" : "";
        sb.AppendLine($"后处理{postDisabledNote}: " +
            $"锐化{d.PostSharpen} 清晰{d.PostClarity} 钝化蒙版{d.PostUsm} 保留细节{d.PostDetail} " +
            $"边缘增强{d.PostEdge}");
        // 【2026-12-21】自动已删、极高/自定义仅限专业版：摘要显示实际生效的免费档（低/中/高）。
        sb.AppendLine("码率: " + AlhPro.Core.VideoQualityPolicy.ShortLabelStored(d.Quality));
        sb.AppendLine("格式: " + (d.Format == 1 ? "MKV" : "MP4") + " · " + (d.Codec == 1 ? "H.265" : "H.264"));
        if (d.BlurEnabled) sb.AppendLine($"运动模糊 {d.GetBlurOptions().BasicDescription}");
        if (d.FastMode) sb.AppendLine("兼容模式: 开");
        // 【2026-09-21 整改】摘要里必须写清档位 —— 光写"开"看不出是自动还是手动,而这两者行为完全不同
        // (自动会先体检、干净素材直接跳过;手动手不看素材一律降)。
        if (d.VideoDenoiseOn)
            sb.AppendLine("视频降噪: 开 · " + AlhPro.Core.DenoiseStrengthOrder.Label(d.VideoDenoiseStrong) + " · " + (d.DenoiseKind switch
            {
                1 => "仅去单帧噪点",
                2 => "仅去帧间闪烁",
                _ => "去噪点+去闪烁",
            }));
        return sb.ToString().TrimEnd();
    }

    // 【2026-09-16 下拉精简为两支 / 2026-09-24 加回 v4.26 ⇒ 三支】名字表必须与下拉同长度(契约测试断言);
    // 兜底给 0 的名字 —— 因为越界时真正跑的模型就是 SelectedInterpModel 兜底的 rife-v4.13,
    // 报表里写它的名字是对的(原先兜底 "?" 反而看不出实跑哪支)。
    private static string InterpModelName(int idx) => idx switch
    {
        0 => "通用 · RIFE v4.13",
        1 => "通用 · RIFE v4.6",
        2 => "通用 · RIFE v4.26",
        _ => "通用 · RIFE v4.13",
    };

    // 视频超分模型下拉选项文本(与 VideoView.xaml 里 ComboBoxItem.Content 一致;x4plus 那项是富文本+红字"超慢",
    // 这里只用于预设摘要显示,故仍是纯文本)
    // 【2026-09-25】waifu2x 的模型名数组与 `UpWaifu2xModelName` 已随视频页那个下拉一起删除
    // (引擎项没了 ⇒ 摘要里也不会再有 waifu2x 的模型名;`UpWaifu2xModel` 字段只留在设置模型里兼容旧 JSON)。
    /// <summary>视频超分 Real-ESRGAN 模型的显示名(必须与 VideoView.xaml 里 ComboBoxItem 的**顺序**一一对应)。
    /// 【2026-09-12】补上第 4 项 general-x4v3:此前数组只有 3 项(漏了它),序号 3 会落到兜底值上、显示成别的模型;
    /// 同时顺序随下拉调整:2=general-x4v3、3=超慢(x4plus)。改这里必须与 XAML 同步改,否则显示与实跑不符。
    /// 【2026-09-13】去掉末尾的"(轻量)":v1.3.5 已把该项在下拉里改叫「通用 · realesr-general-x4v3(5MB · 中)」,
    /// 摘要却还印着「(轻量)」—— 用户正是看到"轻量"以为这支不行,才要求把预设模型换成动漫那支。摘要必须与下拉同口径。
    /// 【2026-09-14 Rev3】下拉改为**按速度与体积排**(快/小 → 慢/大):
    ///   0 动漫·animevideov3(4MB) 1 通用·general-x4v3(5MB) 2 通用·wdn-x4v3(5MB) 3 动漫·x4plus-anime(9MB) 4 通用·x4plus(41MB 超慢)。
    /// 换位对应 VideoModelOrder Rev3 的迁移(2→3、3→4、4→2);这里必须与 XAML 的项顺序严格一一对应,
    /// 否则预设摘要会印出与实际不同的模型(此前就踩过:数组漏了一项,序号 3 显示成别的模型)。
    /// 【Rev12 · 2026-10-14】末尾那三支自训 2x(现实 · alhreal2x / 游戏 · alhgame2x-v2 / -v3)已按用户要求删除
    ///   ⇒ 现在是 5 支官方放大模型 + 末尾 1 个 1x 修复条目(动漫·Anime4K 修复)。
    /// 【不能手抄字面量】末尾那格由 Core 常量取名 ⇒ 移除/追加会**自动**跟上下拉与摘要。
    ///   ⚠ 别在这里手抄名字:手抄的名字列表就是漂移源头(本仓库踩过"数组漏一项、序号显示成别的模型")。用户定名
    ///   只有 Core 那一份,这里跟着走。</summary>
    private static readonly string[] UpEsrganModelNames = BuildUpEsrganModelNames();

    private static string[] BuildUpEsrganModelNames()
    {
        var names = new System.Collections.Generic.List<string>
        {
            "动漫·animevideov3", "通用·general-x4v3(快)", "通用·wdn-x4v3(快)", "动漫·x4plus-anime", "通用·x4plus(超慢)",
        };
        // 【2026-10-14 · Rev12】原先这里还有 `foreach (var m in Core.ExperimentalEsrgan.All)` 追加三支自训 2x
        // 模型的名字:那三支已按用户要求删除(权重、下拉项、登记与文案一并删)⇒ 循环随之去掉。
        // 【2026-09-27 · Rev11】最后一格是 1x 档的 Anime4K(下拉序号 5 = VideoModelOrder.Anime4kIndex)。
        // 不带它的话,选了 Anime4K 的预设摘要会落到越界兜底、显示成「动漫·animevideov3」——
        // 那是**假话**(用户选的是 1x 修复,摘要却印一个 2x/4x 放大模型);名字取 Core 常量,别再抄一份措辞。
        names.Add(AlhPro.Core.Anime4k.MenuText);
        return names.ToArray();
    }
    private static string UpEsrganModelName(int idx) => idx >= 0 && idx < UpEsrganModelNames.Length ? UpEsrganModelNames[idx] : "动漫·animevideov3";

    // 【2026-09-24 Real-CUGAN 追加】预设摘要里的引擎名与模型名(与下拉同口径,别再各写一份)。
    /// <summary>存盘值(1=realesrgan / 3=realcugan / 0=**已退役的 waifu2x** / 2=历史 Real-CUGAN)→ 显示名。
    /// 【2026-09-25】0(waifu2x)在视频页已退役:老预设摘要里那一行必须显示**实际会跑的引擎**
    /// (= Real-ESRGAN,与 `EngineChoice.FromStored` 的迁移一致),不能还印"waifu2x"(那是页面已经做不到的事)。</summary>
    private static string EngineDisplayName(int stored) => stored switch
    {
        3 => "Real-CUGAN",
        _ => "Real-ESRGAN",   // 1 / 2(历史)/ 0(退役 waifu2x → 实际跑 Real-ESRGAN)/ 越界
    };
    /// <summary>预设摘要里的模型显示名(按引擎取对应的那个下拉的显示名)。
    /// 参数收三个序号而不是 <c>Params</c>(它嵌套在预设类型内部,外面拿不到这个名字)。
    /// 【2026-09-25】`storedEngine = 0`(退役的 waifu2x)同样按 Real-ESRGAN 取模型名 —— 与
    /// <see cref="EngineDisplayName"/> / `EngineChoice.FromStored` 的口径一致(显示 = 实际会跑的)。</summary>
    private static string EngineModelDisplayName(int storedEngine, int upWaifu2xModel, int upEsrganModel, int realCuganModel) => storedEngine switch
    {
        3 => AlhPro.Core.RealCugan.Tags[
                Math.Clamp(realCuganModel, 0, AlhPro.Core.RealCugan.Tags.Length - 1)].Label,
        _ => UpEsrganModelName(upEsrganModel),   // 1 / 2 / 0(退役 waifu2x)/ 越界
    };

    /// <summary>删除确认对话框:点「删除」返回 true。</summary>
    private async Task<bool> ConfirmDeletePresetAsync(string name)
    {
        var dlg = new ContentDialog
        {
            Title = "删除预设",
            Content = new TextBlock { Text = $"确定删除预设「{name}」吗?此操作不可恢复。", TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        try { return await ALHPro.SafeDialog.ShowAsync(dlg, "确认框") == ContentDialogResult.Primary; }
        catch { return false; }
    }

    /// <summary>轻量提示对话框(占位/上限/保存成功等)。</summary>
    private async Task ShowPresetHintAsync(string msg)
    {
        var dlg = new ContentDialog
        {
            Title = "参数预设",
            Content = new TextBlock { Text = msg, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
            CloseButtonText = "知道了",
            XamlRoot = this.XamlRoot,
        };
        try { await ALHPro.SafeDialog.ShowAsync(dlg, "提示"); } catch { }
    }

    private void SaveSettings() => TrySaveSettings();

    private bool TrySaveSettings()
    {
        // 加载完成前禁止保存:构造/加载期控件默认赋值或未恢复时 SelectedIndex=-1,会污染 video-settings.json
        // (日志实测 [记忆] 视频设置加载 Quality=-1/Format=-1/Codec=-1 的根因:构造期 SaveSettings 把 -1 写盘)
        if (!_settingsLoaded || _suppressEvents) return false;
        try
        {
            var d = CollectVideoParams();
            // 【盖章:本版写出来的文件一律是**当前 Rev** 的序号】CollectVideoParams 每次都 new 一个 VideoSettings,
            // ModelOrderRev 默认 0;若不在这里盖章,下次启动 LoadSettings 的迁移会以为"这还是老文件"→
            // 又按老映射换一遍序号,模型在两次启动之间来回横跳(实测过一次,必须钉住)。
            // ⚠ 这里**必须**引用 VideoModelOrder.CurrentRev,不能写死数字 —— 2026-09-14 换顺序(Rev3)时,
            //   写死的 2 会让"用户新选的 wdn(新序 2)"在下次启动被当成 Rev2 的 2 再换一次 → 变成 x4plus-anime,
            //   即"什么都没改却换了模型"。写死版本号 = 埋一颗定时炸弹。
            d.ModelOrderRev = AlhPro.Core.VideoModelOrder.CurrentRev;
            // 降噪档位顺序版本同样盖章:否则每次启动都会被当成老数据再迁一次(来回横跳)。
            d.VideoDenoiseRev = AlhPro.Core.DenoiseStrengthOrder.CurrentRev;
            // 【同样的盖章:SceneDefaultRev】**本版语义已改**:迁移只对齐版本号、不改用户的勾选值,
            // 所以盖章不再承担"防止被迁回去"的职责;保留它只是让"已结算过"这件事写进文件,
            // 免得每次启动都因为版本落后而重写一遍设置文件(与 ModelOrderRev 那份理由同源)。
            // ⚠ 同样禁止写死数字:Rev 一变,写死的值会让文件立刻"版本落后"。
            d.SceneDefaultRev = AlhPro.Core.SceneDefaultPolicy.CurrentRev;
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            AppSettings.WriteAtomic(SettingsFile, System.Text.Json.JsonSerializer.Serialize(d), flushToDisk: false);
            return true;
        }
        catch (Exception ex) { AppLogger.Warn("VideoView 保存上次参数失败: " + ex.Message); return false; }
    }

    /// <summary>从当前页面 UI 收集全部视频处理参数为 VideoSettings 快照。
    /// 供「记住上次参数」与「保存为预设」共用(参数预设=用户主动命名保存的同一份快照)。</summary>
    private VideoSettings CollectVideoParams()
    {
        // 「指定输出帧率」写盘:下拉「不限」= 没指定;「跟随屏幕刷新率」存的是当时那个数(重开时按它对回那一档)
        double? targetFpsStored = SelectedTargetFps();
        var blur = CurrentBlurOptions;
        return new VideoSettings
        {
            Remember = VideoRememberCheck.IsChecked == true,
            Up = UpscaleToggle.IsChecked == true,
            SelectedOnly = SelectedOnlyCheck.IsChecked == true,
            // 1x 不再强制锁引擎,SelectedIndex 始终是用户当前选择/统一下拉同步后的真实引擎(Real-ESRGAN / Real-CUGAN)。
            // 【2026-09-25】视频页只剩 Real-ESRGAN / Real-CUGAN ⇒ 新写出去的值只有 1 与 3(0 再也不会被写出来)。
            Engine = EngineToStored(VideoEngineRadios.SelectedIndex),
            Scale = VideoScaleRadios.SelectedIndex,
            Gpu = AppSettings.GpuIndex,
            Interp = InterpToggle.IsChecked == true,
            Model = InterpModelCombo.SelectedIndex,
            // 【2026-09-25】waifu2x 的模型下拉已删 ⇒ 不再写这个字段(它留在设置模型里只为兼容旧 JSON;
            //   写 0 会让"视频页已移除 waifu2x"的事实看起来还没落地,也免得以后有人以为这个字段还在用)。
            UpWaifu2xModel = 0,
            // 【Rev10 · 2026-09-21】1x 也有自己的模型条目了(Anime4K / 现实 1x)⇒ 直接存选中项即可:
            //   下拉里每一项都是**真实存在**的模型序号(不再有"锁定期临时插入的项",那个坑已随构架去掉)。
            UpEsrganModel = VideoEsrganModelCombo.SelectedIndex,    // 超分 Real-ESRGAN 模型
            RealCuganModel = VideoRealcuganModelCombo?.SelectedIndex ?? 0,   // 超分 Real-CUGAN 模型(2026-09-24)
            // 【2026-09-16 修复 · 评审 Critical 8】这里必须存**真实倍率序号**(0~5),不许把"指定帧率"那一项(序号 6)存进去:
            //   ① 读取端只认 0~5(见加载处的 `is >= 0 and <= 5`),存 6 会被静默丢弃 ⇒ 重启后真实倍率回退成 2x;
            //   ② 预设摘要会拿它去 InterpScaleMap.Label(6) → 打印成 "2x"(又是一次"序号当倍率"的显示错误)。
            // 用 CurrentScaleIndex()(选中"指定帧率"时返回上一个真实倍率)。是否指定帧率由 Target/TargetFps 单独记录。
            InterpScale = CurrentScaleIndex(),
            Target = targetFpsStored is > 0,
            TargetFps = targetFpsStored?.ToString("R", CultureInfo.InvariantCulture) ?? "",
            // 【被删掉的三个选项:一律写**内建值**(不再读控件 —— 控件已不存在)】
            //   VfrMode=0(自动) / VfrExpanded=false(面板已删) / FpsBase=0(=真实时间轴插值)。
            // 这样老文件里曾经存过的 1/true 会被就地修正,不会"删了控件却被老值关掉"。
            VfrMode = 0,
            VfrExpanded = false,
            FpsBase = 0,
            FpsMode = FpsModeRadios.SelectedIndex,
            FpsOffset = FpsOffsetSlider.Value,
            FpsExpanded = true,
            DedupOn = DedupCheck.IsChecked == true,
            DedupModel = DedupModelCombo.SelectedIndex,
            DedupAnime = DedupAnimeCombo.SelectedIndex,
            DedupSmart = DedupSmartCombo.SelectedIndex,
            DedupAlgo = _algoUiToCore[Math.Clamp(DedupAlgoCombo.SelectedIndex, 0, _algoUiToCore.Length - 1)],   // 存核心语义(0=重复帧检测 1=变化阈值 2=帧差+SSIM 3=内容帧率采样)
            DedupHi = (int)DedupHiSlider.Value,
            DedupLo = (int)DedupLoSlider.Value,
            DedupFrac = DedupFracSlider.Value,
            DedupSadThr = DedupSadSlider.Value,
            DedupSsimThr = DedupSsimSlider.Value,
            ManualProtectSmallMotion = ManualProtectSmallMotionCheck.IsChecked == true,
            DedupPhaseAlign = DedupPhaseAlignManualCheck.IsChecked == true,
            ContentFps = ReadContentFps(),
            DedupThr = DedupSceneSlider.Value,
            Scene = SceneCheck.IsChecked == true,
            SceneFollowsBlur = _sceneFollowsBlur,
            // 【转场阈值滑块恢复后按真实值写盘】写的是**吸附到刻度后的值** —— 与送进判据的那个数逐字一致
            // (界面 Slider 的裸值带浮点尾巴)。这样"文件里存的是什么、下次跑的就是什么"永远对得上。
            SceneThr = AlhPro.Core.SceneThresholdMap.Snap(SceneSlider.Value),
            // 2026-11-22:TTA 已下架,写盘恒 false(字段保留,只为旧设置文件能反序列化)
            Tta = false,
            OutDir = _customOutDir ?? "",
            // 【2026-09-25】CustomW/CustomH 不再写入:自定义分辨率已移除(字段仍留在设置模型里,仅为兼容旧文件)。
            BlurEnabled = BlurToggle.IsChecked == true,
            BlurAlgorithm = blur.HighQuality ? 1 : 0,
            BlurRate = blur.Rate,
            BlurBlend = blur.Blend,
            BlurDirection = (int)blur.Direction,
            PostAdjustEnabled = PostAdjustToggle?.IsChecked == true,
            PostSharpen = (int)SharpenSlider.Value,
            PostClarity = (int)ClaritySlider.Value,
            PostUsm = (int)UsmSlider.Value,
            PostDetail = (int)DetailSlider.Value,
            PostDeblur = 0,   // 视频页已移除「去模糊」(ffmpeg 无反卷积滤镜);字段保留仅为兼容旧设置文件
            PostAa = 0,       // 视频页已移除「边缘抗锯齿」滑条(2026-09-19);字段保留仅为兼容旧设置文件
            PostEdge = (int)PostEdgeSlider.Value,
            // 【2026-09-20 必须带上版本号,否则迁移会反复执行】写盘是按界面控件重建设置对象的,
            // 这里如果不写 rev,文件里永远是 0 ⇒ 每次启动都再乘一遍倍数(真机日志实测:
            // 锐化 20→29→41→59…清晰 25→50→100,强度越滚越大)。rev 只在**迁移函数**里前进,
            // 这里恒写"当前版本",保证"迁移只做一次"。
            PostScaleRev = PostScaleCurrentRev,
            VideoDenoiseRev = AlhPro.Core.DenoiseStrengthOrder.CurrentRev,
            // 【2026-09-21 果冻修复整块已删】原先这里写 `MotionBlur = MotionBlurCombo.SelectedIndex,`
            // 与 `DeShake = …`。现在**不写**这两个字段(以及同族的 Jello)= 重建出来的对象上它们是 0/false,
            // 即"永远关着";老文件里存过的档位不会被反复带回去。字段本身保留(见 VideoSettings 的兼容说明)。
            // 【2026-12-21】存盘沿用历史码率环(1=低 2=中 3=高)；界面序号经 VideoQualityPolicy 换算，
            // 极高/自定义码率为专业版占位项(点击已拦截)，自定义码率在免费版恒为 0。
            Quality = AlhPro.Core.VideoQualityPolicy.UiIndexToStored(QualityCombo.SelectedIndex >= 0 ? QualityCombo.SelectedIndex : AlhPro.Core.VideoQualityPolicy.DefaultUiIndex),
            BitrateMbps = 0,
            Codec = CodecCombo.SelectedIndex >= 0 ? CodecCombo.SelectedIndex : 0,
            Format = FormatCombo.SelectedIndex >= 0 ? FormatCombo.SelectedIndex : 0,
            FastMode = FastModeCheck.IsChecked == true,
            // 【2026-09-14 启动进程退出修复】这个复选框是较晚新增的,这里保留"控件未创建时按界面默认值记"的兜底
            //   (平滑时间轴默认开),避免万一有别的路径在控件没建好时收集参数、
            //   把 null 记成"关"而覆盖用户设置。
            //   ⚠ 注意:它**不是**本次启动进程退出的解 —— 真正抛异常的是 VideoView.xaml.cs:528
            //   `RunBtn.IsEnabled`(经 XAML:691 → OnOptionChanged → UpdateOptions → UpdateRunState),
            //   而 SaveSettings/CollectVideoParams 这条路在解析期已被 `!_settingsLoaded` 提前拦掉。
            //   根因证据与整体拦截见 _uiReady 字段说明。
            // 【平滑时间轴:恒为「开」(2026-09-15 用户定调)】控件已从界面移除,这里**不读控件**、一律写 true;
            // 这是"移除控件但功能照旧生效"的关键一步 —— 若仍读某个已不存在/被忽略的控件,老设置里的 false
            // 会被再次写盘,功能就被"删控件"顺手关掉了。字段保留只为兼容旧文件与预设快照。
            SmoothTimeline = true,
            Mute = MuteCheck.IsChecked == true,
            VideoDenoiseOn = DenoiseToggle.IsChecked == true,
            VideoDenoiseStrong = DenoiseToggle.IsChecked == true ? DenoiseStrengthIndex() : -1,
            DenoiseKind = DenoiseKindCombo?.SelectedIndex ?? 0,
        };
    }

    /// <summary>按元素缓存当前展开/收起 Storyboard,开始新动画前先停旧的(避免两个动画抢 Height 导致顿)。</summary>
    private readonly System.Collections.Generic.Dictionary<Microsoft.UI.Xaml.UIElement, Microsoft.UI.Xaml.Media.Animation.Storyboard> _showHideSbs = new();

    /// <summary>展开/收起动画:高度从 0 渐增/渐减 + 淡入淡出,把下方内容平稳推下去/收上来(不生硬跳动)。
    /// 状态没变时不重播(否则滑条拖动等触发 UpdateOptions 会让动画一闪一闪)。</summary>
    private void AnimateShowHide(Microsoft.UI.Xaml.UIElement el, bool show)
    {
        // 【整体兜底】这类"高度+淡入淡出"动画会在布局线程上跑:Begin() 与 Completed 回调都可能抛
        // COMException(0x80070490)或 LayoutCycleException(该机器 2026-09-11 崩过一次)。
        // 动画只是观感,失败就退化成"直接显示/隐藏" —— 绝不能让它把界面或任务带崩。
        try
        {
            AnimateShowHideCore(el, show);
        }
        catch (Exception ex)
        {
            NoteUiRefreshFailure("展开/收起动画", ex);
            try { el.Visibility = show ? Visibility.Visible : Visibility.Collapsed; } catch { }
            if (el is Microsoft.UI.Xaml.FrameworkElement fe2) { try { fe2.Height = double.NaN; } catch { } }
        }
    }

    private void AnimateShowHideCore(Microsoft.UI.Xaml.UIElement el, bool show)
    {
        if ((el.Visibility == Visibility.Visible) == show) return;   // 目标状态已达成,跳过动画
        var fe = el as Microsoft.UI.Xaml.FrameworkElement;
        if (fe == null) { el.Visibility = show ? Visibility.Visible : Visibility.Collapsed; return; }
        if (_showHideSbs.TryGetValue(el, out var oldSb)) { try { oldSb.Stop(); } catch { } }
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        _showHideSbs[el] = sb;
        // 曲线:展开用 QuarticEase EaseOut(先快后慢,优雅落定);
        // 收回不设曲线=默认线性匀速——EaseOut 尾部极平缓(最后 30% 时间几乎不动),是"顿"的元凶
        var ease = show
            ? (Microsoft.UI.Xaml.Media.Animation.EasingFunctionBase?)new Microsoft.UI.Xaml.Media.Animation.QuarticEase
            {
                EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
            }
            : null;
        if (show)
        {
            // 【2026-09-12 起:不再给 Height 做动画 —— 这是布局循环的经典成因】
            // 依据:那台 50 系笔记本 22:31 的退出诊断是 **LayoutCycleException**("Layout cycle detected"),
            // 而且进程退出文件里【没有】「最近界面操作」面包屑 → 说明异常是从 XAML 的布局过程本身抛出的,
            // 不是从我们某次控件调用里抛的,**外面包 try/catch 根本拦不到**。
            // 给 Height/Width 这类"参与测量排布"的属性做动画,会在动画每一帧都让下游重新测量;
            // 面板下面又挂着会自增长的日志区与滚动条,两者互相触发就成环 → WinUI 直接判布局循环崩掉。
            // 现在:显示/隐藏的高度变化一次性完成(布局只算一遍),观感交给透明度渐变(不参与布局,绝不会成环)。
            el.Visibility = Visibility.Visible;
            el.Opacity = 0;
            fe.Height = double.NaN;   // 恢复自适应高度(绝不再对它做动画)
        }
        else
        {
            // 收起:只淡出,高度同样交给布局一次搞定;淡出结束后再真正隐藏
            sb.Completed += (_, _) =>
            {
                try { el.Visibility = Visibility.Collapsed; }
                catch (Exception ex) { NoteUiRefreshFailure("收起动画收尾", ex); }
            };
        }
        var oa = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(show ? 220 : 90)),
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(oa, el);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(oa, "Opacity");
        sb.Children.Add(oa);
        sb.Begin();
    }

    // （「可变帧率保护」面板与它的展开/收起处理函数 VfrToggleBtn_Click 已于 2026-09-15 按用户裁决删除:
    //   固定为"自动" —— 源是 VFR 就按真实时间戳排帧,普通素材走常规路径,用户无须也不该为此决策。）

    // 【Item 33 对齐专业版】「视频帧率」折叠按钮已移除:改为普通小节标题 + FpsPanel 常显;
    // VideoSettings.FpsExpanded 字段保留仅兼容旧 JSON。

    /// <summary>输出文件名中的去重后缀:模式名 + 强度(智能无强度;动漫弱/中/强;手动带算法名)。</summary>
    private string DedupSuffix(int dedupModel, double dedupAnimeThr, double contentFps, double animeHoldN)
    {
        string name = dedupModel switch
        {
            1 => "智能",
            2 => "动漫-" + (animeHoldN switch
            {
                1 => "全动画", 1.6 => "半拍二(15fps)", 2 => "一拍二",
                2.5 => "混合拍二+三", 3 => "一拍三", 4 => "一拍四", _ => "拍N",
            }),
            _ => _algoUiToCore[Math.Clamp(DedupAlgoCombo.SelectedIndex, 0, 3)] switch
            {
                1 => "手动-变化阈值",
                2 => "手动-帧差SSIM",
                3 => "手动-内容帧率" + (contentFps > 0 ? contentFps.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "fps" : ""),
                _ => "手动-重复帧",
            },
        };
        return "_去重-" + name;
    }

    /// <summary>【界面日志刷新抑制(2026-09-12)】一旦本次运行检出"布局循环"(LayoutCycleException),就把它置 true:
    /// 之后日志**只写文件、不再改界面文本框与滚动条** —— 因为继续高频改那个会自增长的日志区,
    /// 只会让布局再次成环,界面永久长时间无响应(而那台 50 系笔记本的实测是:界面死了、后台任务其实还在正常跑,
    /// 用户只能重启软件把任务一起打断 —— 代价比"少刷几行界面日志"大得多)。
    /// 只在内存里生效,重启软件自动恢复。</summary>
    internal static volatile bool SuppressUiLogUpdates;
    /// <summary>把"日志滚到底部"推迟到当前布局收尾之后再执行(2026-09-12)。
    /// 【为什么必须推迟】直接在调用里 ChangeView:若此刻 XAML 正在测量/排布(日志区边填边量、又正值面板显隐),
    /// 就会在布局过程中再次改动滚动位置 → 布局失效 → 重测 → 成环,WinUI 抛 **LayoutCycleException**。
    /// 该异常是在框架布局代码里抛的,**外面包 try/catch 根本拦不到** —— 那台 50 系笔记本 22:31 的退出诊断
    /// 正是 LayoutCycleException,且进程退出文件里连「最近界面操作」面包屑都没有(因为异常不来自我们的调用栈)。
    /// TryEnqueue 让滚动发生在下一次空闲,脱离布局过程;入队回调里仍包 try/catch(队列里抛同样会成未处理异常)。
    /// 观感上无差别:滚到底只是"下一帧"完成,人眼看不出。</summary>
    private void ScrollLogToBottomDeferred()
    {
        // 【P2-3】日志面板折叠时根本不入队 ChangeView，避免隐藏控件的布局/滚动开销。
        if (LogPanelHidden(VideoLogPanel)) return;
        try
        {
            App.UiBreadcrumb = "日志滚动到底(延迟执行)";
            var q = DispatcherQueue;
            if (q == null) return;
            q.TryEnqueue(() =>
            {
                try { VideoLogScroll.ChangeView(null, VideoLogScroll.ScrollableHeight, null, true); }
                catch (Exception ex) { NoteUiRefreshFailure("日志滚动到底(延迟)", ex); }
            });
        }
        catch { }
    }

    /// <summary>【2026-09-23】把"进可视树之前"缓冲下来的日志行一次补进日志框(见 _pendingLogLines)。
    /// 只在 Loaded 里调用一次;失败也不抛(补不上就只是那几行不在界面上)。</summary>
    private void FlushPendingLogLines()
    {
        try
        {
            if (LogPanelHidden(VideoLogPanel))
            {
                lock (_pendingLogLines) { _pendingLogLines.Clear(); }
                return;
            }
            List<string> pending;
            lock (_pendingLogLines)
            {
                if (_pendingLogLines.Count == 0) return;
                pending = new List<string>(_pendingLogLines);
                _pendingLogLines.Clear();
            }
            var text = VideoLogText.Text;
            if (text == "日志:等待任务...") text = "";
            var sb = new System.Text.StringBuilder(text.Length + pending.Count * 32);
            sb.Append(text);
            foreach (var m in pending)
            {
                sb.Append(sb.Length == 0 ? "" : "\n").Append($"[{DateTime.Now:HH:mm:ss}] {m}");
            }
            var next = sb.ToString();
            var lines = next.Split('\n');
            if (lines.Length > 200) next = string.Join("\n", lines.Skip(80)) + "\n";
            VideoLogText.Text = next;
            ScrollLogToBottomDeferred();
        }
        catch { }
    }
    private static string DescribeFailureForUi(Exception ex)
    {
        try { return AlhPro.Core.CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(ex.Message ?? ""); }
        catch { return ex.Message ?? ""; }
    }

    /// <summary>界面/结果窗展示用的失败异常:无硬编短提示会补上 DescribeNoHwEncoder 的完整指引
    /// (含如何开启 CPU 软编),其他异常原样返回不改变类型。</summary>
    private static Exception UiFailureException(Exception ex)
    {
        string full = DescribeFailureForUi(ex);
        return string.Equals(full, ex.Message ?? "", StringComparison.Ordinal)
            ? ex : new InvalidOperationException(full, ex);
    }

    private void Log(string msg)
    {
        AppLogger.Info(msg);   // 同步写诊断日志文件
        // 【2026-09-23】还没进可视树 ⇒ 只缓冲,不碰控件(碰了就抛 0x80004003,见 _pendingLogLines 的说明)。
        if (!_uiLogReady)
        {
            lock (_pendingLogLines) { if (_pendingLogLines.Count < 50) _pendingLogLines.Add(msg); }
            return;
        }
        // 【UI 刷新绝不许把任务带崩】下面两句是 WinRT/原生控件操作:文本越长布局越贵,
        // 而 ScrollViewer.ChangeView 在布局进行中/文本高速增长时会抛 COMException(实测 0x80070490
        // "找不到元素")或 LayoutCycleException —— 50 系笔记本一天内崩两次,两次都紧跟在"刷新日志行"
        // 之后,崩完界面不再更新、用户只看到"停住"。日志文件已经落了盘(上面那行),界面刷不动就少刷一次,
        // 绝不能让它把正在跑的任务拖死。
        if (SuppressUiLogUpdates) return;   // 布局循环已检出:界面日志停刷(文件日志上面已落盘)
        // 页面隐藏时跳过界面更新，文件日志照常写入。
        if (LogPanelHidden(VideoLogPanel)) return;
        try
        {
            App.UiBreadcrumb = "日志行追加(界面文本框)";
            var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            // 【一次赋值:先拼好、裁好,只改一次 Text(2026-09-12)】原来是"先追加、再裁剪",一次刷新里连着改两次 Text。
            // 这段文本是自动折行的,每改一次就要重新测量一次;日志快速变长时(开去重)正是把布局推向成环的推手之一。
            // 现在:字符串上拼好、裁好,只赋一次值。
            var next = VideoLogText.Text == "日志:等待任务..." ? line : VideoLogText.Text + "\n" + line;
            var lines = next.Split('\n');
            if (lines.Length > 200) next = string.Join("\n", lines.Skip(80)) + "\n";
            VideoLogText.Text = next;
            ScrollLogToBottomDeferred();
        }
        catch (Exception ex) { NoteUiRefreshFailure("视频日志追加/自动滚动", ex); }
    }

    /// <summary>界面刷新失败只记一次(避免每帧一条把日志刷爆),并记下"是哪一处 UI 操作":
    /// 退出诊断里会带上这条面包屑,下次再崩就能直接指到具体调用,不用像这次一样靠时间线推断。</summary>
    private static int _uiFailLogged;
    internal static void NoteUiRefreshFailure(string where, Exception ex)
    {
        try
        {
            App.UiBreadcrumb = where + " 抛 " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8");
            if (System.Threading.Interlocked.Increment(ref _uiFailLogged) <= 5)
                AppLogger.Warn($"⚠ 界面刷新失败,已忽略并继续(不影响处理结果):{where} — {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message.Split('\n')[0]}");
        }
        catch { }
    }

    // ---------- 视频添加 ----------
    /// <summary>导入取消信号:点「取消导入」时置位,循环下一轮就退出并清掉这一批已入列的项。</summary>
    private System.Threading.CancellationTokenSource? _importCts;

    private void ImportCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _importCts?.Cancel();
            ImportCancelBtn.IsEnabled = false;
            ImportText.Text = "正在取消导入…";
            ImportBar.IsIndeterminate = true;
        }
        catch { }
    }

    private async Task AddVideosAsync(string[] paths)
    {
        int added = 0;
        // 【2026-11-19】视频页只收视频。以前不判类型,图片拖进来会被当成视频塞进列表
        // (用户当场质问「图片还能放在视频页」),这里挡掉并说清该去哪页。
        var _imgExts = new System.Collections.Generic.HashSet<string>(AlhPro.DroppedPaths.ImageExtensions, System.StringComparer.OrdinalIgnoreCase);
        var _imgs = paths.Where(p => _imgExts.Contains(System.IO.Path.GetExtension(p))).ToArray();
        if (_imgs.Length > 0)
        {
            paths = paths.Where(p => !_imgExts.Contains(System.IO.Path.GetExtension(p))).ToArray();
            try
            {
                VideoStatus.Text = _imgs.Length == 1
                    ? "这是图片:拖到「图片超分」或「智能抠图」页(视频页只收视频)"
                    : $"{_imgs.Length} 个图片被跳过:图片请拖到「图片超分」或「智能抠图」页";
            }
            catch { }
            AppLogger.Info($"视频页跳过 {_imgs.Length} 个图片:{string.Join(" | ", _imgs.Select(System.IO.Path.GetFileName))}");
            if (paths.Length == 0) return;
        }
        // 【2026-11-05】批量导入时逐文件 ffprobe,可能几十秒没动静(用户以为卡死)⇒ 列表上方给一个进度框,
        // 带「取消导入」:取消时【已经导入成功的保留】,只丢掉正在探测的这一条(用户 2026-11-05 要求)。
        int importTotal = paths.Length;
        int importIndex = 0;
        bool multi = importTotal > 1;
        // 【2026-11-19】单个大视频读信息要几秒,以前界面一片静止(用户反馈"跟卡了一样")。
        // 不加框、不占额外位置:就用状态行那一行临时显示进度,读完恢复原来那句。
        string? _oneStatusBackup = null;
        var batchItems = new System.Collections.Generic.List<VideoItem>();
        if (multi)
        {
            _importCts = new System.Threading.CancellationTokenSource();
            ImportText.Text = $"正在导入 1 / {importTotal}…";
            ImportBar.Value = 0;
            ImportBar.IsIndeterminate = false;
            ImportCancelBtn.IsEnabled = true;
            ImportBox.Visibility = Visibility.Visible;
        }
        bool cancelled = false;
        using var import = CancellationTokenSource.CreateLinkedTokenSource(_pageProbes.Token, _importCts?.Token ?? default);
        try
        {
        foreach (var p in paths)
        {
            if (_importCts?.IsCancellationRequested == true) { cancelled = true; break; }
            importIndex++;
            if (multi)
            {
                if (importTotal > 1)
                    ImportText.Text = $"正在导入 {importIndex} / {importTotal} · {Path.GetFileName(p)}";
                ImportBar.Value = Math.Round(100.0 * (importIndex - 1) / importTotal);
                await Task.Yield();   // 让进度框先画出来,再开始 ffprobe
                if (_importCts?.IsCancellationRequested == true) { cancelled = true; break; }
            }
            var existing = _videos.FirstOrDefault(v => v.Path == p);
            if (existing != null)
            {
                // 同名文件被覆盖导出(同名重命名导出很常见):刷新探测信息,不沿用旧数据
                // 必须 await:下面「输入帧率」框会按 FpsProbe 同步,不等它就等于把旧帧率又写回界面
                await RefreshItemProbeAsync(existing);
                continue;
            }
            if (importTotal == 1)
            {
                _oneStatusBackup ??= VideoStatus.Text;
                VideoStatus.Text = $"正在读取「{Path.GetFileName(p)}」的信息…(大文件要几秒)";
                await Task.Yield();
            }
            var info = await VideoService.ProbeVideoInfoAsync(p, import.Token);
            var item = new VideoItem
            {
                Path = p,
                Name = Path.GetFileName(p),
                BaseInfo = info,
                FpsProbe = await Task.Run(() => VideoService.ProbeFps(p, import.Token) ?? ""),   // 后台跑 ffprobe,避免逐文件卡 UI 线程
                Thumb = null,
            };
            // 探测期间点了「取消导入」:这一条算"导入一半",不入列;前面已经导入成功的照常保留
                await EnsureVfrAsync(item, import.Token);
                import.Token.ThrowIfCancellationRequested();
            if (_importCts?.IsCancellationRequested == true) { cancelled = true; break; }
            _videos.Add(item);
            batchItems.Add(item);
            added++;
            // 异步生成缩略图 + 探测时长 + 探测是否为可变帧率(VFR,防变速)
            _ = GenerateThumbAsync(item, _pageProbes.Token);
            _ = LoadItemDurationAsync(item);
            _ = RefreshItemSizeAsync(item);   // 源分辨率(补帧兼容性预检要用;缓存到 item,不在 UI 回调里现探)
            _ = ProbeDupAsync(item);   // 入列:轻量预估重复帧(标"预估"),选中才全文分析
        }
        }
        catch (OperationCanceledException) when (import.IsCancellationRequested) { cancelled = true; }
        finally
        {
            if (importTotal == 1 && _oneStatusBackup != null
                && (VideoStatus.Text ?? "").StartsWith("正在读取", System.StringComparison.Ordinal))
            {
                try { VideoStatus.Text = _oneStatusBackup; } catch { }
            }
            if (multi)
            {
                if (cancelled)
                {
                    // 取消:只丢"导入一半"的那一条(它本来就没入列),已导入成功的全部保留
                    int skippedTail = Math.Max(0, importTotal - batchItems.Count);
                    AppLogger.Info($"导入已取消:保留已导入 {batchItems.Count} 个,未导入 {skippedTail} 个(共 {importTotal} 个)");
                }
                ImportBox.Visibility = Visibility.Collapsed;
                ImportBar.IsIndeterminate = false;
            }
            try { _importCts?.Dispose(); } catch { }
            _importCts = null;
        }
        if (cancelled)
        {
            // 回滚后把界面状态刷回来(空列表提示、开始按钮、单/多视频 UI)
            try { UpdateDropHint(); UpdateRunState(); UpdateOptions(); } catch { }
            return;
        }
        if (added > 0) Log($"添加了 {added} 个视频到列表");
        // 仅第一个视频(单视频)自动选中以填充帧率;多视频不自动选中
        if (_videos.Count == 1)
            VideoList.SelectedIndex = 0;
        // 「输入帧率」框必须归【新加入的待处理视频】所有,不能沿用上一个条目。
        // 只在"待处理(未完成)视频恰好一个"时同步:这时它是单视频语义,框里的值就是该视频实际用的输入帧率;
        // 而"上一个视频已完成变灰 + 新拖入一个"时列表有 2 项、框已被隐藏,但「开始处理」只处理未完成的那一个
        // → 框里的旧值会被当成新视频的输入帧率参与节奏换算(内容帧率 = 输入帧率 ÷ 拍数),直接算错去重/补帧。
        // FpsProbe 与入列时用的是同一个 VideoService.ProbeFps,口径一致;探测失败=空串(不沿用旧值)。
        // 这里会覆盖"拖入之前手填的值"—— 与既有语义一致(选中项一变该框就按新视频重写);拖入之后手填仍然有效。
        var actives = _videos.Where(v => !v.IsDone).ToArray();
        if (actives.Length == 1) SetInputFpsText(actives[0].FpsProbe, actives[0]);
        UpdateDropHint();
        UpdateRunState();
        UpdateOptions();   // 单/多视频 UI 切换
    }

    /// <summary>同名文件被覆盖导出后重拖入:刷新该项目的帧率/去重预估(不沿用旧数据)。</summary>
    private async Task RefreshItemProbeAsync(VideoItem item)
    {
        try
        {
            item.ResetVfr();
            var ct = _pageProbes.Token;
            item.FpsProbe = await Task.Run(() => VideoService.ProbeFps(item.Path, ct) ?? "");
            await EnsureVfrAsync(item, ct);
            // 【补帧兼容性预检要用源分辨率】顺手在这里探一次并缓存 —— 这条路本来就在做 ffprobe,
            // 不额外起进程;绝不在 UpdateOptions 里现探(那会在每次点控件时卡界面)。
            _ = RefreshItemSizeAsync(item);
            // 【任务 P】这个视频正好是「输入帧率」框的来源(框里那个值的 owner,或用户刚点过的那个)→ 同步刷新框,
            // 否则重拖/覆盖同名文件后,框里会留着旧帧率(而它参与节奏换算)。
            if (ReferenceEquals(_inputFpsOwner, item) || ReferenceEquals(_lastClickedItem, item))
                SetInputFpsText(item.FpsProbe, item);
            _ = LoadItemDurationAsync(item);
            _ = ProbeDupAsync(item);
        }
        catch { }
    }

    private async Task LoadItemDurationAsync(VideoItem item)
    {
        double dur;
        try { dur = await VideoService.ProbeDurationSeconds(item.Path, _pageProbes.Token); }
        catch (OperationCanceledException) { return; }
        if (dur > 0) item.Duration = dur;
    }

    /// <summary>后台探测源分辨率并缓存到 item(补帧兼容性预检要用)。
    /// 只在"入列/刷新"时跑一次,UI 回调只读缓存值 —— 绝不在 UpdateOptions 里现跑 ffprobe。</summary>
    private async Task RefreshItemSizeAsync(VideoItem item)
    {
        try
        {
            var (w, h) = await VideoService.ProbeSizeAsync(item.Path, _pageProbes.Token);
            if (w > 0 && h > 0) { item.ProbeWidth = w; item.ProbeHeight = h; }
        }
        catch { }
    }

    /// <summary>后台探测素材是否为可变帧率(VFR):是 → 列表标注「可变帧率」,
    /// 「自动检测」模式下处理时自动按原节奏拆帧(防时快时慢)。</summary>
    private static async Task EnsureVfrAsync(VideoItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (item.VfrKnown) return;
        bool? vfr = await VideoService.ProbeVfrAsync(item.Path, ct);
        ct.ThrowIfCancellationRequested();
        if (vfr.HasValue) item.IsVfr = vfr.Value;
    }

    // ---- 重复帧预览:入列轻量预估(标"预估");选中全文分析(与处理同口径) ----
    // 手动算法:UI 顺序(内容帧率采样=默认/帧差+SSIM/重复帧检测/画面变化阈值)
    // ↔ 核心语义(0=重复帧检测 1=画面变化阈值 2=帧差+SSIM 3=内容帧率采样,与服务端/设置文件一致)。
    private static readonly int[] _algoUiToCore = { 3, 2, 0, 1 };
    private static readonly int[] _algoCoreToUi = { 2, 3, 1, 0 };
    private (int dedupMode, double dedupAnimeThr, int dedupSmartMode) GetDedupParams()
    {
        int dedupMode = DedupModelCombo.SelectedIndex + 1;   // 1智能 2动漫 3手动(手动内含内容帧率采样算法)
        double dedupAnimeThr = 0.0;   // 动漫模式已改为"一拍N"预设,SSIM 强度档已废弃(仅历史字段保留)
        int dedupSmartMode = DedupSmartCombo.SelectedIndex;
        return (dedupMode, dedupAnimeThr, dedupSmartMode);
    }

    private async Task ProbeDupAsync(VideoItem item)
    {
        try
        {
            var (dm, dThr, dSmart) = GetDedupParams();
            // 用户定案:徽标 = 原视频真实内容帧率的【自动识别】(参考),与手填值/算法无关——
            // 全部去重模式统一走"节奏探测预估"(快且口径一致);
            // 旧"逐帧全文分析"不再用于入列预估(慢,且手动算法徽标口径不一/容易失败空白)。
            {
                double probe = 0;
                double.TryParse(item.FpsProbe, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out probe);
                if (probe <= 0) probe = 30;
                var p = await Task.Run(() => VideoService.ProbeRhythmAsync(item.Path, probe, _pageProbes.Token));
                item.SetDupProfile(p);
                if (p.ContentFps > 0.01)
                {
                    item.DupBadgeText = p.DupRatioPct > 0.5
                        ? $"内容≈{p.ContentFps:0.#}fps(删{p.DupRatioPct:0}%)·预估"
                        : $"内容≈{p.ContentFps:0.#}fps·预估";
                }
                else
                {
                    // 预估失败也留痕(不空白):常见=极短视频/画面全静态(估算帧率≈0.5fps 兜底)
                    item.DupBadgeText = string.IsNullOrWhiteSpace(p.Summary) || p.Summary.Contains("预估失败")
                        ? "无法预估"
                        : $"无法预估({p.Summary.Replace("预估:", "")})";
                }
                item.DupBadgeVisibility = Microsoft.UI.Xaml.Visibility.Visible;
                return;
            }
        }
        catch { }
    }

    /// <summary>动漫模式(一拍N)/ 手动-内容帧率采样 的预览画像:由预设直接得出内容帧率,与处理管线同口径。
    /// 一拍N:内容帧率 = 素材帧率 ÷ N;手动-内容帧率采样:取输入框手动值(空=0,提示待填写)。</summary>
    private VideoService.DupProfile BuildFcProfile(int dm, string fpsProbe)
    {
        double probe = 0;
        double.TryParse(fpsProbe, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out probe);
        if (probe <= 0) probe = 30;
        if (dm == 2)
        {
            double n = DedupAnimeCombo.SelectedIndex switch { 0 => 2, 1 => 3, 2 => 2.5, 3 => 1.6, _ => 4 };
            double fc = n >= 2 ? probe / n : probe;
            string holdTxt = n switch { 2 => "一拍二", 3 => "一拍三", 2.5 => "混合一拍二+三", 1.6 => "半拍二(≈15fps)", _ => "全动画" };
            return new VideoService.DupProfile
            {
                DupRatioPct = 0, ContentFps = fc, Estimated = true, Segs = new(),
                Summary = $"动画帧率:{holdTxt} → 内容帧率 ≈{fc:0.##} fps(素材 {probe:0.##}fps),按此均匀采样+补帧",
            };
        }
        // dm == 3(手动-内容帧率采样):读输入框手动值
        var fc7 = ReadContentFps();
        return new VideoService.DupProfile
        {
            DupRatioPct = 0, ContentFps = fc7, Estimated = true, Segs = new(),
            Summary = fc7 > 0
                ? $"内容帧率(手动) {fc7:0.##} fps:按此均匀采样+补帧"
                : "内容帧率未填写:请先填写素材真实内容帧率(如 12),或改用「动漫模式」选一拍N",
        };
    }

    /// <summary>在预览覆盖层的重复帧条上用红色矩形标注重复集中时段。</summary>
    private void RenderDupStrip(VideoItem item)
    {
        DupStrip.Children.Clear();
        double w = DupStrip.ActualWidth;
        if (w <= 10) return;
        DupStrip.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
        {
            Text = "重复帧时间分布",
            FontSize = 9, Opacity = 0.45, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        });
        if (item.DupSegs.Count == 0 || item.Duration <= 0) return;
        double dur = item.Duration;
        foreach (var s in item.DupSegs)
        {
            var r = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Height = 6,
                Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD9, 0x53, 0x4F)),
                RadiusX = 2, RadiusY = 2,
                VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Bottom,
            };
            double x0 = s.Start / dur * w;
            double x1 = s.End / dur * w;
            Microsoft.UI.Xaml.Controls.Canvas.SetLeft(r, Math.Max(0, x0));
            r.Width = Math.Max(3, x1 - x0);
            DupStrip.Children.Add(r);
        }
    }

    private void DupStrip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_previewItem != null) RenderDupStrip(_previewItem);
    }

    /// <summary>动漫模式「动画帧率(一拍N)」/「内容帧率」:预览即结果,无需后台分析;其它模式仍走全文分析。</summary>
    private async void AnalyzeDupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem == null) return;
        var item = _previewItem;
        DupSummaryText.Text = "分析中...";
        AnalyzeDupBtn.IsEnabled = false;
        try
        {
            var (m, athr, sm) = GetDedupParams();
            int algoCoreAt = _algoUiToCore[Math.Clamp(DedupAlgoCombo.SelectedIndex, 0, 3)];
            if (m == 2 || (m == 3 && algoCoreAt == 3))
            {
                var p = BuildFcProfile(m, item.FpsProbe);
                item.SetDupProfile(p);
                DupSummaryText.Text = p.Summary;
                if (p.ContentFps > 0.01)
                {
                    item.DupBadgeText = $"内容≈{p.ContentFps:0.#}fps";
                    item.DupBadgeVisibility = Microsoft.UI.Xaml.Visibility.Visible;
                }
                return;
            }
            int generation = _previewLoadGen;
            var p2 = await VideoService.AnalyzeDupAsync(item.Path, m, athr, sm,
                false, false, _previewLoad?.Token ?? _pageProbes.Token);
            if (generation != _previewLoadGen || !IsPreviewOverlayActive) return;
            item.SetDupProfile(p2);
            DupSummaryText.Text = p2.Summary;
            RenderDupStrip(item);
        }
        catch (OperationCanceledException) { }
        catch { DupSummaryText.Text = "分析失败"; }
        finally { AnalyzeDupBtn.IsEnabled = true; }
    }

    private void ApplyDupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem == null) return;
        double dup = _previewItem.DupRatioPct;
        DedupCheck.IsChecked = true;
        // 按预估重复率推荐去重模式。下拉【只有 3 项】:0 智能检测 / 1 动漫模式 / 2 手动模式。
        // 【修复越界】这里原来在"重复很少"那一支赋 SelectedIndex = 3(越界)→ ComboBox 变成未选中(-1)
        // → 传下去 dedupMode = 0 → 【去重被静默关掉】,而日志还写着早已删除的"温和模式"。
        // 现在用「智能 + 保守策略」表达当年的"温和"意图:保守 = 置信度门槛 0.70 且必须是常见拍数才采用,
        // 也就是【几乎不误删】。三支的索引都在 0..2 内,且日志文案与实际一致。
        if (dup >= 25)
        {
            DedupModelCombo.SelectedIndex = 1;   // 动漫模式:按拍型均匀采样
            Log($"已按预览设置去重(重复≈{dup:0}%):动漫模式(按拍型均匀采样,不做逐帧判定)");
        }
        else if (dup >= 8)
        {
            DedupModelCombo.SelectedIndex = 0;   // 智能检测
            DedupSmartCombo.SelectedIndex = 0;   // 均衡
            Log($"已按预览设置去重(重复≈{dup:0}%):智能检测 · 均衡(识别得出拍数才采样)");
        }
        else
        {
            DedupModelCombo.SelectedIndex = 0;   // 智能检测
            DedupSmartCombo.SelectedIndex = 2;   // 保守:几乎不误删
            Log($"已按预览设置去重(重复≈{dup:0}%):智能检测 · 保守(重复很少,宁可不删也不误删细节)");
        }
        UpdateOptions();
        SaveSettings();
    }

    private async Task GenerateThumbAsync(VideoItem item, CancellationToken ct)
    {
        var tmp = Path.Combine(EngineService.TempRoot, $"imgup_thumb_{Guid.NewGuid():N}.jpg");
        try
        {
            var ffmpeg = VideoService.FfmpegPath;
            if (ffmpeg == null) return;
            // 进程启动/等待放后台线程(ffmpeg 取缩略图慢/卡时不冻结 UI)
            await Task.Run(async () =>
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = $"-y -ss 0.5 -i \"{ALHPro.AudioService.FfmpegSafePath(item.Path)}\" -frames:v 1 -vf \"scale=240:-2\" -q:v 3 \"{ALHPro.AudioService.FfmpegSafePath(tmp)}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                };
                await VideoService.RunProbeAsync(psi, 6000, ct);
            });
            if (!File.Exists(tmp) || new FileInfo(tmp).Length == 0) return;
            var bmp = new BitmapImage();
            using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read))
            {
                await bmp.SetSourceAsync(fs.AsRandomAccessStream());
            }
            // 属性通知会自动刷新列表缩略图
            item.Thumb = bmp;
        }
        catch { }
        finally { TryDeleteTempFile(tmp); }
    }

    private void VideoList_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        // 只在「列表项」上双击才打开预览;双击空白不响应(避免误开之前选中的项)
        if (e.OriginalSource is FrameworkElement fe && fe.DataContext is VideoItem item)
        {
            // 【处理中不可预览】任务处理中,预览目标文件未就绪/被占用 → 明确提示,不尝试打开
            if (_running)
            {
                try
                {
                    var dlgBusy = new Microsoft.UI.Xaml.Controls.ContentDialog
                    {
                        Title = "处理中",
                        Content = "视频正在处理中,暂不可预览。请等待处理完成后再双击预览。",
                        CloseButtonText = "好的",
                        XamlRoot = this.XamlRoot,
                    };
                    // 【2026-10-16】走串行闸门:别处(公告/完成框)开着时排队,不再抛 0x80000019。
                    _ = ALHPro.SafeDialog.ShowAsync(dlgBusy, "处理中提示");
                }
                catch { }
                return;
            }
            OpenTrimPage(item);   // 双击 = 裁剪页(只有裁剪:时间线首尾两个把手,拖动时画面跟着跳)
        }
    }

    // ---------- 视频框选(与图片放大一致) ----------
    private const double RbThreshold = 4;
    private bool _rbBanding;
    private bool _rbMoved;
    private Windows.Foundation.Point _rbStart;

    private void VideoGridHost_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // 指针按在任何列表项上:交回 ListView(点击选中 / 拖拽排序),不启动橡皮筋框选
        if (IsPressOnVideoItem(e.GetCurrentPoint(VideoGridHost).Position)) return;
        _rbBanding = true;
        _rbMoved = false;
        _rbStart = e.GetCurrentPoint(VideoGridHost).Position;
        RbRectV.Visibility = Visibility.Visible;
        RbRectV.Width = 0;
        RbRectV.Height = 0;
        Canvas.SetLeft(RbRectV, _rbStart.X);
        Canvas.SetTop(RbRectV, _rbStart.Y);
        VideoGridHost.CapturePointer(e.Pointer);
    }

    /// <summary>按下位置是否落在某个视频列表项上(拖拽排序/点击选中应交给 ListView,避免与框选打架)。</summary>
    private bool IsPressOnVideoItem(Windows.Foundation.Point pt)
    {
        for (int i = 0; i < _videos.Count; i++)
        {
            if (VideoList.ContainerFromIndex(i) is FrameworkElement c && c.ActualWidth > 0)
            {
                var tl = c.TransformToVisual(VideoGridHost).TransformPoint(new Windows.Foundation.Point(0, 0));
                var r = new Windows.Foundation.Rect(tl.X, tl.Y, c.ActualWidth, c.ActualHeight);
                if (r.Contains(pt)) return true;
            }
        }
        return false;
    }

    private void VideoGridHost_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_rbBanding) return;
        var cur = e.GetCurrentPoint(VideoGridHost).Position;
        if (!_rbMoved && Math.Abs(cur.X - _rbStart.X) < RbThreshold && Math.Abs(cur.Y - _rbStart.Y) < RbThreshold)
            return;
        _rbMoved = true;
        UpdateRbRectV(cur);
    }

    private void VideoGridHost_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_rbBanding) return;
        _rbBanding = false;
        VideoGridHost.ReleasePointerCapture(e.Pointer);
        if (_rbMoved)
        {
            UpdateRbRectV(e.GetCurrentPoint(VideoGridHost).Position);
            ApplyRubberSelectionV();
        }
        else
        {
            // 单击空白:取消选中(不再保留之前的选择)
            VideoList.SelectedItems.Clear();
            UpdateListButtons();
        }
        RbRectV.Visibility = Visibility.Collapsed;
    }

    private void VideoGridHost_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _rbBanding = false;
        RbRectV.Visibility = Visibility.Collapsed;
    }

    private void UpdateRbRectV(Windows.Foundation.Point cur)
    {
        double x = Math.Min(_rbStart.X, cur.X);
        double y = Math.Min(_rbStart.Y, cur.Y);
        Canvas.SetLeft(RbRectV, x);
        Canvas.SetTop(RbRectV, y);
        RbRectV.Width = Math.Abs(cur.X - _rbStart.X);
        RbRectV.Height = Math.Abs(cur.Y - _rbStart.Y);
        RbRectV.Visibility = RbRectV.Width > 2 && RbRectV.Height > 2
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyRubberSelectionV()
    {
        var rect = new Windows.Foundation.Rect(Canvas.GetLeft(RbRectV), Canvas.GetTop(RbRectV),
            RbRectV.Width, RbRectV.Height);
        if (rect.Width < 2 || rect.Height < 2) return;
        VideoList.SelectedItems.Clear();
        for (int i = 0; i < _videos.Count; i++)
        {
            if (VideoList.ContainerFromIndex(i) is FrameworkElement c)
            {
                var tf = c.TransformToVisual(VideoGridHost);
                var topLeft = tf.TransformPoint(new Windows.Foundation.Point(0, 0));
                var itemRect = new Windows.Foundation.Rect(topLeft.X, topLeft.Y, c.ActualWidth, c.ActualHeight);
                if (RectIntersects(itemRect, rect))
                    VideoList.SelectedItems.Add(_videos[i]);
            }
        }
    }

    private static bool RectIntersects(Windows.Foundation.Rect a, Windows.Foundation.Rect b)
        => a.X < b.X + b.Width && a.X + a.Width > b.X
            && a.Y < b.Y + b.Height && a.Y + a.Height > b.Y;

    // ---------- 删除/清空 ----------
    // Del 键删除选中的视频(列表获得焦点时);灰色(已完成)项目任何时刻都可删
    private void VideoList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Delete)
        {
            e.Handled = true;
            if (VideoPreviewOverlay?.Visibility != Visibility.Visible && VideoList.SelectedItems.Count > 0)
                RemoveVideo_Click(sender, e);   // 删除规则统一由 RemoveVideo_Click 判定(灰项随时可删,其余处理中需暂停)
        }
    }

    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 RemoveVideo_ClickImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void RemoveVideo_Click(object sender, RoutedEventArgs e)
{
    try
    {
        await RemoveVideo_ClickImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(VideoView.xaml.cs::RemoveVideo_Click)", ex);
    }
}

private async Task RemoveVideo_ClickImpl(object sender, RoutedEventArgs e)
    {
        var selected = VideoList.SelectedItems.Cast<VideoItem>().ToArray();
        if (selected.Length == 0) return;
        // 已完成(灰)的项目任何时候都可删除(它们不参与当前任务);未完成的在任务处理中受锁限制
        var doneSel = selected.Where(v => v.IsDone).ToArray();
        var rest = selected.Where(v => !v.IsDone).ToArray();
        if (_running && rest.Length > 0)
        {
            if (!_paused)
            {
                if (doneSel.Length > 0)
                {
                    foreach (var v in doneSel) RemoveVideoItem(v);
                    ApplyListRefresh();
                    await ShowPauseHintAsync($"已删除 {doneSel.Length} 个已完成(灰)项目;\n其余项目处理中,需先暂停才能删除未执行的。");
                }
                else
                {
                    await ShowPauseHintAsync("任务处理中,需先暂停才能删除未执行的项目。\n(已完成/灰色的项目可以直接删除)");
                }
                return;
            }
            // 暂停中:灰项 + 未处理项可删;已处理/处理中的提示
            var pending = rest.Where(it => it.IsPending).ToArray();
            var blocked = rest.Where(it => !it.IsPending).ToArray();
            foreach (var v in doneSel) RemoveVideoItem(v);
            foreach (var v in pending) RemoveVideoItem(v);
            ApplyListRefresh();
            RefreshVideoProgress(_runItems ?? _videos.ToArray(), "已暂停 · 可删除未处理的项目");   // 删除后进度条立即更新
            if (blocked.Length > 0)
                await ShowPauseHintAsync($"已删除 {doneSel.Length + pending.Length} 个项目;\n其余 {blocked.Length} 个已处理/处理中的项目不能删除。");
            else if (doneSel.Length + pending.Length == 0)
                await ShowPauseHintAsync("选中的项目已处理或正在处理,不能删除;\n只能删除还没处理的项目(暂停状态下)。");
            return;
        }
        foreach (var item in selected) RemoveVideoItem(item);
        ApplyListRefresh();
        if (selected.Length > 0)
        {
            VideoInfo.Text = "未选择视频";
            Log($"删除了 {selected.Length} 个视频");
        }
    }

    private void RemoveVideoItem(VideoItem item)
    {
        bool removingPreview = ReferenceEquals(_previewItem, item)
            || (!string.IsNullOrEmpty(_effForPath) && string.Equals(_effForPath, item.Path, StringComparison.OrdinalIgnoreCase));
        // 先置回未完成态:模板的 ReRunBtnVisibility 绑定随之立即 Collapsed,
        // 避免 WinUI 列表移除项后残留"幽灵项"悬停时浮出「删除」按钮(模板绑定值未刷新)
        item.IsDone = false;
        _videos.Remove(item);
        if (ReferenceEquals(_selected, item)) _selected = null;
        if (ReferenceEquals(_previewItem, item)) _previewItem = null;
        if (removingPreview)
        {
            if (VideoPreviewOverlay?.Visibility == Visibility.Visible)
                PreviewClose_Click(this, new RoutedEventArgs());
            else
                CleanupEffectResult();
        }
        // 【任务 P】删掉的正是"用户点过的那个视频"→ 清掉记忆,否则框会一直显示一个已删除视频的帧率
        if (ReferenceEquals(_lastClickedItem, item)) _lastClickedItem = null;
        // 删掉的正是「当前选中项」或「输入帧率框当前值的来源视频」→ 这两处派生值立刻清空。
        // 该框是"某个视频"的派生值,删完后若还留着(选中事件不保证重发),用户接着拖入新视频
        // 就会看到【上一个视频】的帧率 —— 而它参与节奏换算(内容帧率 = 输入帧率 ÷ 拍数),会算错去重/补帧。
        bool selGone = _selected == null || !_videos.Contains(_selected);
        if (selGone) _selected = null;
        if (selGone)
        {
            SetInputFpsText("", null);     // 空 = 无对应视频(处理时自动探测)
            VideoInfo.Text = "未选择视频";
        }
        else if (ReferenceEquals(_inputFpsOwner, item))
        {
            // 删掉的是"框里那个值的来源视频",但列表里仍有选中项 → 把框重新对齐到当前选中项
            // (不重新探测就会留着一个"已删除视频"的帧率,选中事件在这种情形下不会重发)
            _ = SyncInputFpsAsync(_selected);
        }
    }

    private void ApplyListRefresh()
    {
        UpdateDropHint();
        UpdateRunState();
        UpdateListButtons();
        UpdateOptions();   // 单/多视频 UI 切换(帧率输入↔偏移滑条)
    }

    // 已完成(灰)项目上的「重新激活」:解除灰色,下次「开始处理」会包含它
    // 右键菜单:重新处理 / 删除(悬浮"删除"按钮已移除此方式,避免 WinUI 幽灵项误显)
    private VideoItem? GetFlyoutItem(object sender)
        => (sender as FrameworkElement)?.DataContext as VideoItem;

    private void ItemRerun_Click(object sender, RoutedEventArgs e)
    {
        var item = GetFlyoutItem(sender);
        if (item == null) return;
        if (!item.IsDone) { Log($"\"{item.Name}\" 未完成,无需重新处理"); return; }
        _suppressEvents = true;
        item.IsDone = false;
        _suppressEvents = false;
        item.Progress = 0; item.StatusText = "等待处理..."; item.EtaText = ""; item.OutputInfo = "";
        UpdateOptions(); UpdateListButtons(); UpdateRunState();
        Log($"已将 \"{item.Name}\" 置为未完成,可直接再点「开始处理」");
    }

    private void ItemDelete_Click(object sender, RoutedEventArgs e)
    {
        var item = GetFlyoutItem(sender);
        if (item == null) return;
        // 删除规则与 RemoveVideo_Click 一致:已完成(灰)随时删;未完成需未在处理或已暂停
        if (item.IsDone || !_running || _paused) RemoveVideoItem(item);
        else Log("⚠ 任务处理中,需先暂停才能删除未执行的项目");
    }

    private void ReRunVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VideoItem item && item.IsDone)
        {
            item.IsDone = false;
            Log($"已重新激活已完成的项目:{item.Name}(下次「开始处理」会处理它)");
        }
    }

    // 已完成(灰)项目上的「删除」:直接移除该灰项(它不参与当前任务,任何时刻可删)
    private void DoneDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VideoItem item && item.IsDone)
        {
            RemoveVideoItem(item);
            ApplyListRefresh();
            if (VideoList.SelectedItems.Count == 0)
                VideoInfo.Text = "未选择视频";
            Log($"已删除已完成项目:{item.Name}");
        }
    }

    // 顶部「清除所有已完成项目」:一次清掉所有灰色项目
    private void ClearDoneBtn_Click(object sender, RoutedEventArgs e)
    {
        var done = _videos.Where(v => v.IsDone).ToArray();
        foreach (var item in done) RemoveVideoItem(item);
        if (done.Length > 0)
        {
            if (VideoList.SelectedItems.Count == 0)
                VideoInfo.Text = "未选择视频";
            Log($"已清除 {done.Length} 个已完成(灰)的项目");
        }
        ApplyListRefresh();
    }

    // 设置开启「完成后自动删除」时:项目完成 3 秒后自动从列表删除(留时间看完成信息)
    private void ScheduleAutoRemove(VideoItem item)
    {
        if (!AppSettings.AutoRemoveDone) return;
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(3);
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            t.Stop();
            // 3 秒后仍是"已完成"且还在列表才删(期间被重新激活/手动处理则保留)
            if (AppSettings.AutoRemoveDone && item.IsDone && _videos.Contains(item))
            {
                RemoveVideoItem(item);
                ApplyListRefresh();
                Log($"已完成项目自动删除(等 3 秒):{item.Name}");
            }
        };
        t.Start();
    }

    private async Task ShowPauseHintAsync(string msg)
    {
        var dlg = new ContentDialog
        {
            Title = "提示",
            Content = new TextBlock { Text = msg, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
            CloseButtonText = "确定",
            XamlRoot = this.XamlRoot,
        };
        // 【2026-09-23 修 A1】WinUI **同一时刻只允许一个 ContentDialog**。实测进程退出:
        // 任务跑完会弹「处理完成」,此时再点「预览效果」→ 这里想弹第二个 → ContentDialog.ShowAsync()
        // 抛 COMException 0x80000019("Only a single ContentDialog can be open at any time"),
        // 而且是**未处理异常**(写进退出诊断,用户只看到"点了没反应")。
        // 【2026-10-16 升级】先走 SafeDialog 的串行闸门:前一个对话框关掉后**接着弹**(提示不再丢);
        // 连排队都没弹出来(等超时/出异常)才降级成界面状态条 + 日志。
        var (shownHint, _) = await ALHPro.SafeDialog.TryShowAsync(dlg, "提示");
        if (!shownHint)
        {
            try { VideoStatus.Text = msg; } catch { }          // 主面板状态行
            try { PreviewDeckStatus(msg); } catch { }          // 预览页那一行
            Log(msg);                                          // 左下角日志留痕,便于回看
        }
    }

    /// <summary>检测是否 RTX 50 系列(Blackwell 架构)显卡:从 VulkanCheck 设备或系统枚举名称判断。
    /// 复用 AlhPro.Core.GpuName(有单测):先排除 Ada/Turing/Quadro,避免把 "RTX 5000 Ada"/"Quadro RTX 5000" 误判为 50 系。</summary>
    private static bool IsBlackwellGpu()
    {
        try
        {
            var names = new System.Collections.Generic.List<string>();
            names.AddRange(VulkanCheck.Devices.Select(d => d.Name));
            try { names.AddRange(GpuInfo.GetActiveAdapterNames()); } catch { }
            return AlhPro.Core.GpuName.AnyIsBlackwell(names);
        }
        catch { return false; }
    }

    /// <summary>超分引擎在这台机器上【实测】跑不通时提前说明(只告知,不提供"换引擎")。
    /// 【2026-11-15】标题和正文不再写"检测到 RTX 50 系":触发条件是实测结论,不是显卡型号 ——
    /// 写型号会让 50 系用户以为"我们有 50 系适配还硬说他不兼容"。</summary>
    /// <summary>【2026-11-16】ncnn 探测连试 3 次仍不可用时问用户:取消,还是用备用引擎(ONNX)继续。
    /// 为什么要问:备用引擎实测慢 20~60 倍(同卡 ncnn 0.1~0.3 秒/帧 vs ONNX 3~11 秒/帧),
    /// 静默切过去等于让用户白等几小时才发现。默认按钮放在「取消」上,回车不会误切慢路。</summary>
    private Task<bool> AskBackupEngineAsync(string what, string reason, CancellationToken previewToken)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                previewToken.ThrowIfCancellationRequested();
                var dialog = new ContentDialog
                {
                    Title = what,
                    Content = reason + "\n\n"
                        + "现在只剩两条路:\n"
                        + "· 取消 —— 本次不处理,先重启电脑或更新显卡驱动,再回来自动检测;\n"
                        + "· 用备用引擎继续 —— 能出片,但实测慢 20~60 倍(几秒才能出一帧),时间会明显变长。",
                    PrimaryButtonText = "用备用引擎继续(慢)",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot,
                };
                using var cancellation = previewToken.Register(() =>
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ALHPro.SafeDialog.IsOpen && dialog.IsLoaded)
                            dialog.Hide();
                    }));
                var (shown, result) = await ALHPro.SafeDialog.TryShowAsync(dialog, "备用引擎",
                    cancellationToken: previewToken);
                previewToken.ThrowIfCancellationRequested();
                // 没弹出来不算"用户点了取消"(见 DialogSafetyTests 的口径):按「用备用引擎继续」处理,
                // 不因为界面问题把整批任务静默中止;真实选择有 shown 记录进日志。
                tcs.TrySetResult(!shown || result == ContentDialogResult.Primary);
            }
            catch (OperationCanceledException) when (previewToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(previewToken);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("备用引擎询问框失败,按取消处理:" + ex.Message);
                tcs.TrySetResult(false);
            }
        }))
        {
            AppLogger.Warn("备用引擎询问框无法投递到界面线程,按取消处理");
            tcs.TrySetResult(false);
        }
        return tcs.Task;
    }

    private async Task AskBlackwellOldEngineAsync(string engineLabel)
    {
        var dlg = new ContentDialog
        {
            Title = "本机实测:超分引擎无法用 GPU",
            Content = new TextBlock
            {
                Text = $"本机实测:超分引擎「{engineLabel}」在这张显卡上无法用 GPU 计算。\n\n" +
                    "处理时会**自动改用 ONNX 稳定引擎**(DirectML GPU,兼容性更好,输出不变)—— 直接继续即可。",
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            },
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        try
        {
            await ALHPro.SafeDialog.ShowAsync(dlg, "提示");
            Log("50 系兼容提示:已告知会自动改用 ONNX 稳定引擎(视频页已无其它可换的 ncnn 引擎)");
        }
        catch { }
    }

    /// <summary>当前引擎 GPU 不可用提示(只告知;不再建议换 waifu2x —— 视频页已移除它)。
    /// 结论与上面那条同源:处理时会自动改用 ONNX 稳定引擎,输出不受影响。</summary>
    private async Task AskBlackwellCompatibleAsync(string engineLabel)
    {
        var dlg = new ContentDialog
        {
            Title = "当前引擎无法用 GPU",
            Content = new TextBlock
            {
                Text = $"检测到当前超分引擎「{engineLabel}」在你的显卡上无法用 GPU 计算" +
                    "(显卡过新/过旧或驱动不兼容)。\n\n" +
                    "处理时会**自动改用 ONNX 稳定引擎**(DirectML GPU;再不行才 CPU),输出不变 —— 直接继续即可。",
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            },
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        try
        {
            await ALHPro.SafeDialog.ShowAsync(dlg, "提示");
            Log("当前引擎 GPU 不可用提示:已告知会自动改用 ONNX 稳定引擎");
        }
        catch { }
    }

    /// <summary>「去重后帧数过少」确认:用户点「仍要进行」则继续(跳过防删光保护),否则取消。</summary>
    private async Task<bool> AskDedupTooStrongAsync(string message)
    {
        var dlg = new ContentDialog
        {
            Title = "去重后帧数过少",
            Content = new TextBlock
            {
                Text = message + "\n\n继续处理可能得到只有几帧的\"坏\"视频(播放卡/没有补帧效果)。仍要继续吗?",
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            },
            PrimaryButtonText = "仍要进行",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        return await ALHPro.SafeDialog.ShowAsync(dlg, "确认框") == ContentDialogResult.Primary;
    }

    private void ClearVideos_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;   // 处理中锁死删除
        int wasCount = _videos.Count;
        foreach (var it in _videos) it.IsDone = false;   // 先重置模板状态,防幽灵项残留
        _videos.Clear();
        _selected = null;
        _previewItem = null;
        _lastClickedItem = null;   // 【任务 P】列表清空 → 连"点过的那个视频"的记忆一起清掉,框才允许为空
        VideoInfo.Text = "未选择视频";
        SetInputFpsText("", null);   // 「输入帧率」是某个视频的派生值,列表清空就不许留在界面上(会带进下一个视频)
        if (wasCount > 0) Log($"清空了视频列表(共 {wasCount} 个)");
        // 退出单独调整模式
        _fpsIndividualMode = false;
        FpsIndividualBtn.Content = "单独调整各视频帧率";
        SaveFpsBtn.Visibility = Visibility.Collapsed;
        UpdateDropHint();
        UpdateRunState();
        UpdateListButtons();
        UpdateOptions();   // 单/多视频 UI 切换
    }

    // ---------- 单独调整各视频帧率模式 ----------
    private bool _fpsIndividualMode;
    private int _lastFpsMode = -1;   // 记录上次帧率模式:切到"单独调整"时自动进入逐条编辑
    private int _lastDedupModel = -1;   // 去重模式切换检测(自动设定推荐阈值用)
    private bool _midRunWarned;         // 处理中改参数只提示一次(本批按快照执行)
    private static bool _compatWarnLogged;   // 兼容提示日志只写一次(提示条常显,日志不刷屏)

    private void FpsIndividualBtn_Click(object sender, RoutedEventArgs e)
    {
        _fpsIndividualMode = !_fpsIndividualMode;
        FpsIndividualBtn.Content = _fpsIndividualMode ? "退出单独调整" : "单独调整各视频帧率";
        SaveFpsBtn.Visibility = _fpsIndividualMode && FpsModeRadios.SelectedIndex == 2
            ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        foreach (var item in _videos)
        {
            item.FpsEditVisibility = _fpsIndividualMode
                ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            if (!_fpsIndividualMode) item.FpsEditEnabled = true;   // 退出单独调整 = 解锁;下次进入可重新编辑
        }
        UpdateOptions();
        Log(_fpsIndividualMode ? "已开启单独帧率调整:在右侧每个视频上直接输入帧率,完成后点「保存帧率设置」" : "已退出单独帧率调整");
    }

    private void FpsReset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VideoItem item)
        {
            item.CustomFps = null;
            item.ClearDraft();
            item.FpsEditEnabled = true;   // 解锁:可再次输入并保存
            OnOptionChanged();
            Log($"已恢复默认帧率(解锁编辑)→ {item.Name}");
        }
    }

    // 保存:把右侧各视频输入的帧率正式应用,并锁定编辑(想改:点「恢复」解锁)
    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 SaveFpsBtn_ClickImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void SaveFpsBtn_Click(object sender, RoutedEventArgs e)
{
    try
    {
        await SaveFpsBtn_ClickImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(VideoView.xaml.cs::SaveFpsBtn_Click)", ex);
    }
}

private async Task SaveFpsBtn_ClickImpl(object sender, RoutedEventArgs e)
    {
        int saved = 0;
        foreach (var item in _videos)
        {
            var before = item.CustomFps;
            item.CommitFps();
            item.FpsEditEnabled = false;   // 保存后锁定:只能看,想改先点「恢复」
            if (!Equals(before, item.CustomFps)) saved++;
        }
        if (saved > 0) OnOptionChanged();
        Log(saved > 0 ? $"已保存 {saved} 个视频的帧率设置(已锁定,想改点「恢复」)" : "帧率设置无变化(已锁定,想改点「恢复」)");
        SaveFpsBtn.Content = saved > 0 ? "已保存 ✓" : "已保存(无变化)";
        await Task.Delay(2000);
        SaveFpsBtn.Content = "保存帧率设置";
    }

    // 全部输入帧率已并入「视频帧率 → 单独调整各视频帧率」面板(SaveFpsBtn 保存),旧的独立按钮已移除

    private void UpdateListButtons()
    {
        // 空列表:删除类按钮隐藏(不显示"没有项目也能点的空按钮");
        // 有项目才显示,并按状态启用/禁用。
        bool hasVideos = _videos.Count > 0;
        RemoveVideoBtn.Visibility = hasVideos ? Visibility.Visible : Visibility.Collapsed;
        ClearVideosBtn.Visibility = hasVideos ? Visibility.Visible : Visibility.Collapsed;
        ClearDoneBtn.Visibility = hasVideos ? Visibility.Visible : Visibility.Collapsed;
        // 处理中(未暂停)锁死删除;但选中里有「已完成(灰)」项时解锁(它们不参与当前任务,任何时候可删)
        var sel = VideoList.SelectedItems.OfType<VideoItem>().ToArray();
        RemoveVideoBtn.IsEnabled = VideoList.SelectedItem != null &&
            ((!_running || _paused) || sel.Any(v => v.IsDone));
        ClearVideosBtn.IsEnabled = !_running && hasVideos;
        ClearDoneBtn.IsEnabled = _videos.Any(v => v.IsDone);   // 有已完成(灰)项目时才可清除
    }

    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 VideoList_SelectionChangedImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void VideoList_SelectionChanged(object sender, SelectionChangedEventArgs e)
{
    try
    {
        await VideoList_SelectionChangedImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(VideoView.xaml.cs::VideoList_SelectionChanged)", ex);
    }
}

private async Task VideoList_SelectionChangedImpl(object sender, SelectionChangedEventArgs e)
    {
        // 多选模式:取最后点击的项作为"当前选中"
        var sel = VideoList.SelectedItems.Count > 0
            ? VideoList.SelectedItems[^1] as VideoItem : null;
        _selected = sel;
        if (sel != null) _lastClickedItem = sel;   // 【任务 P】记住用户点过的项(取消选中时还要用它)
        UpdateListButtons();
        VideoInfo.Text = sel != null ? $"{sel.Name}\n{sel.Info}" : "未选择视频";
        // 【任务 P · 用户报障修复】Multiple 模式下"点一个已选中的项"= 取消选中 → 旧代码在这里把框清空,
        // 用户看到的就是「激活/选中以后依然空的」。现在按纯策略决定显示来源:
        //   有选中项 → 用它;没选中但记得"刚点过的那一项" → **仍显示那一项的帧率**(已完成的视频也算);
        //   两者都没有(列表刚清空/删完) → 才留空(空 = 处理时按该视频自动探测,语义正确)。
        // 传【局部 sel】而不是字段 _selected:探测期间用户又改选中/删项时,
        // await 之后再读字段会把 A 的帧率写进 B 的输入框(异步竞态)。
        var src = AlhPro.Core.InputFpsSyncPolicy.Decide(VideoList.SelectedItems.Count, HasLastClickedInList());
        await SyncInputFpsAsync(src == AlhPro.Core.InputFpsSyncPolicy.Source.Selection ? sel : LastClickedInList());
        _ = RefreshVideoOutSpec();
    }

    /// <summary>_lastClickedItem 是否仍然在列表里(防"已删除的视频"的帧率留在框里)。</summary>
    private bool HasLastClickedInList() => _lastClickedItem != null && _videos.Contains(_lastClickedItem);
    private VideoItem? LastClickedInList() => HasLastClickedInList() ? _lastClickedItem : null;

    /// <summary>【任务 P】点击"激活"某个视频 → 把「输入帧率」框显示成该视频的实测帧率(含**已处理完成**的项)。
    /// 为什么必须单独有这条路径:①列表是多选模式,点一个"已选中"的项在 SelectionChanged 里表现为"取消选中",
    /// 而那里过去会清空该框 —— 这正是用户报的"激活以后依然空的";②已完成的项在旧代码里没有任何回填路径
    /// (回填只在"选中变化"和"入列时待处理恰好 1 个"时发生)。ItemClick 不依赖选中状态:点谁显示谁。
    /// 【归属不变】框的来源仍记成被点的那个视频(_inputFpsOwner):处理时的残留防线照旧要求
    /// owner 必须是本次要处理的第一个视频,否则忽略并写日志 —— 显示放开、取值口径一点没放宽。</summary>
    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 VideoList_ItemClickImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void VideoList_ItemClick(object sender, ItemClickEventArgs e)
{
    try
    {
        await VideoList_ItemClickImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(VideoView.xaml.cs::VideoList_ItemClick)", ex);
    }
}

private async Task VideoList_ItemClickImpl(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not VideoItem clicked) return;
        _lastClickedItem = clicked;
        if (string.IsNullOrEmpty(clicked.FpsProbe))
            await SyncInputFpsAsync(clicked);          // 缓存为空(入列时探测失败)→ 现探一次
        else
            SetInputFpsText(clicked.FpsProbe, clicked); // 用入列时探到的值(无 ffprobe 开销)
    }

    /// <summary>把「输入帧率」框同步为指定视频的实测帧率;<paramref name="item"/> 为 null = 清空该框。
    /// 【必须无条件写入,探测失败/为空就留空】:这个值参与节奏换算(内容帧率 = 输入帧率 ÷ 拍数),
    /// 沿用上一个视频的残留值不只是显示错,会真的算错去重/补帧 —— 空值=处理时自动探测(正确语义),
    /// 所以宁可为空也绝不留旧值。ffprobe 阻塞,放后台线程避免卡 UI。</summary>
    private async Task SyncInputFpsAsync(VideoItem? item)
    {
        string fps = "";
        if (item != null)
        {
            try { fps = await Task.Run(() => VideoService.ProbeFps(item.Path, _pageProbes.Token)) ?? ""; } catch { }
        }
        SetInputFpsText(fps, item);
    }

    /// <summary>直接写入「输入帧率」框(值已知时用,不再重跑 ffprobe)。空串 = 未知 —— 见上:宁可留空。
    /// owner = 这个值是从哪个视频探测来的(null = 无来源/用户手填)。记来源是为了在开始处理时识别
    /// "框里还留着上一个视频的帧率"这种残留(见 RunBtn 里的残留防线)。</summary>
    private void SetInputFpsText(string fps, VideoItem? owner)
    {
        // 先记来源再赋值:TextChanged 是同步回调,"用户手改"那条规则会清掉 owner,顺序反了会误判。
        _inputFpsOwner = owner;
        _suppressEvents = true;
        InputFpsBox.Text = FfprobeFps.Display(fps);
        _suppressEvents = false;
        UpdateOptions();
    }

    // ===== 【第 3 项】"超分将落到 CPU"的醒目提示(内联红字为主;预计 >30 分钟才多一次确认) =====

    /// <summary>分钟数的可读写法(≥60 分钟写成"N 小时 M 分",避免"预计 187 分钟"这种要用户自己换算的数字)。</summary>
    private static string FormatMinutes(double minutes)
    {
        if (minutes < 1) return "不到 1 分钟";
        if (minutes < 60) return $"{minutes:0.#} 分钟";
        double h = Math.Floor(minutes / 60);
        double m = minutes - h * 60;
        return m < 1 ? $"{h:0} 小时" : $"{h:0} 小时 {m:0} 分";
    }

    /// <summary>左下角「输出规格」提示:未处理时显示将输出的分辨率+帧率(随超分/补帧/目标帧率实时更新)。
    /// 处理中/音频页/无视频时隐藏。帧率 = 源帧率×补帧倍率(或用户指定目标帧率)。</summary>
    private async System.Threading.Tasks.Task RefreshVideoOutSpec()
    {
        try
        {
            var inv = CultureInfo.InvariantCulture;
            if (_running)
            {
                VideoOutSpecText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                return;   // CPU 回落提示(CpuFallbackHint)不在这里隐藏:处理中它正是要给用户看的
            }
            // 取选中项第一;无选中取列表第一
            var sel = VideoList.SelectedItems.Cast<VideoItem>().LastOrDefault();
            VideoItem? it = sel ?? (_videos.Count > 0 ? _videos[0] : null);
            if (it == null)
            {
                VideoOutSpecText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                SetCpuFallbackHint(null);   // 无视频可处理 → CPU 回落提示一并收起
                return;
            }
            // 源分辨率(失败给 0,显示时省略)
            int sw = 0, sh = 0;
            try { (sw, sh) = await VideoService.ProbeSizeAsync(it.Path, _pageProbes.Token); } catch { }
            // 输出分辨率:0=1x缩回 1=2x 2=3x 3=4x(第 5 项「自定义分辨率」已于 2026-09-25 按用户要求移除)
            bool shrink1x = VideoScaleRadios.SelectedIndex == 0;
            double mult = VideoScaleRadios.SelectedIndex switch { 1 => 2.0, 2 => 3.0, 3 => 4.0, _ => 1.0 };
            var up = UpscaleToggle.IsChecked == true;
            int ow = sw, oh = sh;
            if (up)
            {
                if (!shrink1x)
                {
                    ow = (int)Math.Round(sw * mult); oh = (int)Math.Round(sh * mult);
                }
            }
            // 帧率:优先目标帧率框;否则 源帧率×(补帧倍率)。
            double? srcFps = null;
            try { if (double.TryParse(await Task.Run(() => VideoService.ProbeFps(it.Path, _pageProbes.Token)), NumberStyles.Float, inv, out var pf) && pf > 0) srcFps = pf; } catch { }
            bool interp = InterpToggle.IsChecked == true;
            double? targetFps = interp ? SelectedTargetFps() : null;
            int interpScale = AlhPro.Core.InterpScaleMap.Multiplier(CurrentScaleIndex());
            // 【补帧输出帧率基准已删除,固定"真实时间轴"】这里的预估帧率口径 = 源帧率 × 补帧倍率
            // (内部 fpsMode=2,即原来的"真实时间轴插值"档)。原先那个"匀速档"(内容帧率×倍率)的分支
            // 随下拉控件一起删除 —— 它只会在用户手动切档时生效,而那个档只会让输出节奏与原片不一致。
            double baseFps = srcFps ?? 0;
            double outFps = targetFps ?? (baseFps * (interp ? interpScale : 1));
            // 组装文本
            var parts = new System.Collections.Generic.List<string>();
            if (ow > 0 && oh > 0)
            {
                // 统一写「输出: W×H(源 w×h ×倍数)」——让超分倍率直接体现在分辨率里,不再另外写"Nx超分"。
                string srcNote = "";
                if (sw > 0 && sh > 0)
                {
                    if (up && shrink1x) srcNote = $"(源 {sw}×{sh} ×1·缩回)";
                    else if (up) srcNote = $"(源 {sw}×{sh} ×{mult:0.##})";
                    else srcNote = $"(源 {sw}×{sh})";
                }
                parts.Add($"输出: {ow}×{oh}{srcNote}");
            }
            else if (sw > 0 && sh > 0)
                parts.Add($"输出: 保持 {sw}×{sh}");
            if (outFps > 0)
            {
                // 【匀速档已删】提示里不再有"(…x补帧·匀速)"分支:输出基准固定"真实时间轴"。
                var fpsNote = targetFps != null ? "(指定)"
                    : interp ? $"({interpScale}x补帧)" : "";
                parts.Add(!interp && DedupCheck.IsChecked == true
                    ? "去重后按内容帧率输出"
                    : $"{outFps:0.##}fps{fpsNote}");
            }
            if (parts.Count == 0)
            {
                VideoOutSpecText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                // 输出规格没有可显示的内容,但"会落到 CPU"这件事仍然成立 → 照样提示(信息不足时不显示数字)
                RefreshCpuFallbackHint(it.Duration, srcFps ?? 0, sw, sh);
                return;
            }
            // 超限提示:按【总像素】判定是否超 4K(3840×2160≈829万像素),不按单边——避免宽高比极端的视频误报。
            bool over4k = (ow > 0 && oh > 0) && (double)ow * oh > 3840.0 * 2160.0;
            // 倍率已写进「输出: W×H(源 w×h ×N)」,这里不再重复;"1x缩回/自定义"也已并入分辨率项。
            var text = string.Join(" · ", parts);
            // 占用估算:临时帧峰值(与 C3 临时盘预检同口径:放大帧 JPG + 1.6 倍余量)+ 成片大小。
            // 输出帧数 = dur × outFps;输出单帧 JPG 按像素从 1080p(≈1MB)线性缩放,放大内容更平滑所以压到 0.18。
            string sizeNote = "";
            double dur = it.Duration;
            if (dur > 0 && ow > 0 && oh > 0 && outFps > 0)
            {
                long outFrames = (long)Math.Ceiling(dur * outFps);
                double tempFrameMB = Math.Max(0.5, 1.0 * ((double)ow * oh) / (1920.0 * 1080.0) * 0.18);
                double tempGB = outFrames * tempFrameMB * 1.6 / 1024.0;
                // 成片:按输出像素×帧率×0.1 估,再按当前免费码率档微调(低/中/高)。
                // 极高/自定义码率仅限专业版(被拦截回退为免费档)，这里统一经 VideoQualityPolicy 兜底。
                double bpp = 0.10;
                double br = bpp * ((double)ow * oh) * outFps / 1e6;   // bpp × 像素 × 帧率 / 1e6 = Mbps
                int qualityUi = QualityCombo.SelectedIndex;
                if (AlhPro.Core.VideoQualityPolicy.IsProUiIndex(qualityUi))
                    qualityUi = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
                double qf = AlhPro.Core.VideoQualityPolicy.EstimateFactorStored(
                    AlhPro.Core.VideoQualityPolicy.UiIndexToStored(qualityUi));
                double bitrateMbps = br * qf;
                // Mbps × 秒 / 8 = MB(每秒多少 MB)
                double exportMB = bitrateMbps * dur / 8.0;
                string tempHint = VideoService.MemoryVideoEnabled && FastModeCheck.IsChecked != true
                    ? "优先内存处理" : $"临时帧≈{tempGB:0.#}GB";
                sizeNote = $" · {tempHint} · 成片≈{(exportMB >= 1024 ? exportMB / 1024.0 : exportMB):0.##}{(exportMB >= 1024 ? "GB" : "MB")}";
            }
            VideoOutSpecText.Text = (over4k ? "⚠ " : "") + text + sizeNote + (over4k ? "  ⚠ 超4K,可能很慢/占大量空间" : "");
            VideoOutSpecText.Foreground = over4k
                ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 229, 72, 77))   // 红
                : (Microsoft.UI.Xaml.Media.SolidColorBrush?)null;   // 恢复默认
            VideoOutSpecText.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
            // 【第 3 项】同一处顺带刷新"超分将落到 CPU"的红字(用同一份实测尺寸/帧率/时长,不多探一次)
            RefreshCpuFallbackHint(dur, srcFps ?? 0, sw, sh);
        }
        catch { VideoOutSpecText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed; }
    }

    // ---------- 预览页 / 裁剪页(2026-09-17 拆成两页:双击=裁剪(只有裁剪),「预览效果」=预览(只有预览)) ----------
    private VideoItem? _previewItem;
    private bool _trimMode;      // true=裁剪页 false=预览页

#if DEBUG
    /// <summary>
    /// 【测试缝 · 2026-09-19】`ALH_TEST_VIDEO=<视频绝对路径>` ⇒ 启动后自动把该素材加进列表并打开预览页。
    /// 为什么需要:自验"切视角不重装媒体"必须走到"列表里有素材 + 打开预览 + 跑出结果"这三步,
    ///   而在**不注入鼠标键盘**的纪律下,文件选择框(FileOpenPicker)不响应 UIA ⇒ 无法自动完成第一步。
    /// 【纪律 · 与 ALH_TEST_SPLIT 同一套】
    ///   · 只认**环境变量**(不读任何临时文件 —— 上一个读 %TEMP% 文件的缝曾把用户的分割线按回去 ✗);
    ///   · 每次运行只生效一次(静态闩锁),且路径必须真实存在;
    ///   · 用户正常启动(不设该变量)时本方法第一行就返回,**零副作用** ✔
    /// </summary>
    private static bool _seamVideoUsed;

    private async Task TestSeamOpenVideoAsync()
    {
        try
        {
            if (_seamVideoUsed) return;
            var p = Environment.GetEnvironmentVariable("ALH_TEST_VIDEO");
            if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) return;
            _seamVideoUsed = true;
            AppLogger.Info($"[测试缝] ALH_TEST_VIDEO={p} → 自动加入列表并打开预览页(仅自动化自验;不设该变量时不会执行)");
            await AddVideosAsync(new[] { p });
            var it = _videos.FirstOrDefault(v => string.Equals(v.Path, p, StringComparison.OrdinalIgnoreCase));
            if (it == null) { AppLogger.Warn("[测试缝] 素材没进列表,放弃打开预览页"); return; }
            if (!ReferenceEquals(EffectVideoCombo.ItemsSource, _videos)) EffectVideoCombo.ItemsSource = _videos;
            EffectVideoCombo.SelectedItem = it;
            await OpenPreviewPageAsync(it);
            AppLogger.Info("[测试缝] 预览页已自动打开 ✔");
        }
        catch (Exception ex) { AppLogger.Warn("测试缝 ALH_TEST_VIDEO 失败:" + ex.Message); }
    }
#endif


    /// <summary>【2026-10-15 · 反馈"预览界面会启动即退出/无响应退出"】把"用户此刻在预览页点到了哪一步"记进
    /// `App.UiAction`,退出诊断会带出这一行(文件里原来的「最近界面操作」只会是"日志行追加",看不出用户动作)。
    /// 只写一个字符串:不碰控件、不抛、不改任何行为。</summary>
    private static void Crumb(string what)
    {
        try { App.UiAction = what; } catch { }
    }

    /// <summary>视图序号 → 界面上的名字(面包屑/提示文案共用)。</summary>
    private static string ViewModeName(int mode) => mode switch
    {
        ViewBoth => "两者同时",
        ViewSplit => "左右对比",
        ViewEffect => "看处理效果",
        _ => "看原片",
    };

    /// <summary>两页共用的外壳:素材名/信息、装载原片、复位版式与视图。</summary>
	private void ShowOverlayShell(VideoItem item)
	{
		_previewItem = item;
		PreviewName.Text = item.Name;
		UpdatePreviewLoadWarn();
		if (_trimMode)
		{
			PreviewBusy(on: true, "ShowOverlayShell");
			PreviewPlayer.Source = MediaSource.CreateFromUri(new Uri(item.Path));
			ResetZoomForNewContent();
			_previewLoadedPath = item.Path;
			RecacheMediaRefs("裁剪页装原片后");
		}
		else
		{
			PreviewBusy(on: true, "ShowOverlayShell");
			CmpPlayerTop.Source = MediaSource.CreateFromUri(new Uri(item.Path));
			ResetZoomForNewContent();
			_srcLoadedPath = item.Path;
		}
		try
		{
			if (PreviewPlayerHost != null)
			{
				PreviewPlayerHost.Visibility = ((!_trimMode) ? Visibility.Collapsed : Visibility.Visible);
			}
			if (CmpPlayerHostTop != null)
			{
				CmpPlayerHostTop.Visibility = (_trimMode ? Visibility.Collapsed : Visibility.Visible);
			}
			if (CmpPlayerHostBottom != null)
			{
				CmpPlayerHostBottom.Visibility = Visibility.Collapsed;
			}
			if (EffectPlayerHost != null)
			{
				EffectPlayerHost.Visibility = Visibility.Collapsed;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#90", ex);
		}
		ResetZoom();
		_compareMode = false;
		_cmpSingle = false;
		_twoFileWant = false;
		_dividerDrag = false;
		VideoPreviewOverlay.Visibility = Visibility.Visible;
		LayoutZoomPane();
		try
		{
			base.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, LayoutZoomPane);
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#layoutZoomPaneDefer", ex2);
		}
		ApplyPlayerClip();
		if (CompareSplitter != null)
		{
			CompareSplitter.Visibility = Visibility.Collapsed;
		}
		SetCompareSync(on: false);
		_previewViewMode = 2;
		if (PreviewViewRadios != null)
		{
			_viewSyncing = true;
			try
			{
				PreviewViewRadios.SelectedIndex = 2;
			}
			finally
			{
				_viewSyncing = false;
			}
		}
		_lastViewMode = 2;
		HookSeekSliderPointer();
		try
		{
			PreviewPlayer.AreTransportControlsEnabled = false;
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#92", ex4);
		}
		try
		{
			PreviewPlayer.TransportControls.Visibility = Visibility.Collapsed;
		}
		catch (Exception ex5)
		{
			QuietWarn("VideoView.xaml.cs#93", ex5);
		}
		try
		{
			EffectPlayer.AreTransportControlsEnabled = false;
		}
		catch (Exception ex6)
		{
			QuietWarn("VideoView.xaml.cs#94", ex6);
		}
		try
		{
			EffectPlayer.TransportControls.Visibility = Visibility.Collapsed;
		}
		catch (Exception ex7)
		{
			QuietWarn("VideoView.xaml.cs#95", ex7);
		}
		_previewCtrlTimer?.Stop();
		DupSummaryText.Text = (string.IsNullOrEmpty(item.DupSummary) ? "" : item.DupSummary);
		RenderDupStrip(item);
	}

	private void OpenTrimPage(VideoItem item)
	{
		_trimMode = true;
		BeginPreviewLoad();
		ShowOverlayShell(item);
		_compareMode = false;
		_dividerDrag = false;
		SetCompareSync(on: false);
		ApplyPlayerClip();
		if (CompareSplitter != null)
		{
			CompareSplitter.Visibility = Visibility.Collapsed;
		}
		HideBuiltInTransportControls();
		_barOnOriginal = true;
		BindViewPlayers(0);
		_barSession = _srcPlayer?.MediaPlayer?.PlaybackSession;
		CacheBarPlayer(_srcPlayer?.MediaPlayer);
		_origMpCache = PreviewPlayer.MediaPlayer;
		_origSessionCache = _origMpCache?.PlaybackSession;
		EnsureBarSync();
		if (CompareBar != null)
		{
			ShowCompareBarTemporarily();
		}
		RefreshCompareBar();
		_dupOpen = false;
		ApplyDeckVisibility();
		try
		{
			EffectPlayer.MediaPlayer?.Pause();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#96", ex);
		}
		EffectPlayerHost.Visibility = Visibility.Collapsed;
		if (EffectPlayerHint != null)
		{
			EffectPlayerHint.Visibility = Visibility.Collapsed;
		}
		_trimStart = item.TrimStart;
		_trimEnd = ((item.TrimEnd > 0.0) ? item.TrimEnd : item.Duration);
		_duration = item.Duration;
		if (_duration <= 0.0)
		{
			TrimInfo.Text = "加载时长...";
			LoadDurationAsync(item);
		}
		else
		{
			BuildTrimTicks();
			UpdateTrimUI();
			SeekSourceTo(_trimStart, force: true);
		}
	}

	private async Task OpenPreviewPageAsync(VideoItem item)
	{
		_trimMode = false;
		BeginPreviewLoad();
		int generation = _previewLoadGen;
		PruneStalePreviewFiles();
		CleanupEffectResult();
		ShowOverlayShell(item);
		_dupOpen = false;
		ApplyDeckVisibility();
		EffectPlayerHost.Visibility = Visibility.Collapsed;
		if (EffectPlayerHint != null) EffectPlayerHint.Visibility = Visibility.Collapsed;
		await InitEffectForAsync(item);
		if (generation != _previewLoadGen || !IsPreviewOverlayActive) return;
		ApplyPreviewView();
		// 【2026-11-20 用户报「预览效果」页打开就崩坏,而日志无异常 ⇒ 布局/状态类问题】
		// 打开后把关键布局状态写进日志:覆盖层可见性、当前视图档、各播放器宿主可见性、
		// 画面区与播放器的实测尺寸、源是否装上。用户再点一次即可定位是"没装源""尺寸为 0"还是"宿主全被折叠"。
		try
		{
			string diagHost = "top=" + CmpPlayerHostTop?.Visibility + "/" + CmpPlayerHostBottom?.Visibility
				+ " prev=" + PreviewPlayerHost?.Visibility + " eff=" + EffectPlayerHost?.Visibility;
			string diagSize = "area=" + (PlayerArea?.ActualWidth ?? -1.0).ToString("0") + "x" + (PlayerArea?.ActualHeight ?? -1.0).ToString("0")
				+ " topEl=" + (CmpPlayerTop?.ActualWidth ?? -1.0).ToString("0") + "x" + (CmpPlayerTop?.ActualHeight ?? -1.0).ToString("0")
				+ " prevEl=" + (PreviewPlayer?.ActualWidth ?? -1.0).ToString("0") + "x" + (PreviewPlayer?.ActualHeight ?? -1.0).ToString("0");
			AppLogger.Info($"预览页状态:overlay={VideoPreviewOverlay?.Visibility} trim={_trimMode} view={PreviewViewRadios?.SelectedIndex} cmp={_compareMode} 有结果={_effHasResult} 宿主[{diagHost}] 尺寸[{diagSize}] 源top={(CmpPlayerTop?.Source != null)}");
			base.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, delegate
			{
				AppLogger.Info($"预览页状态(布局稳定后):area={(PlayerArea?.ActualWidth ?? -1.0).ToString("0")}x{(PlayerArea?.ActualHeight ?? -1.0).ToString("0")} topEl={(CmpPlayerTop?.ActualWidth ?? -1.0).ToString("0")}x{(CmpPlayerTop?.ActualHeight ?? -1.0).ToString("0")} 宿主[{diagHost}]");
			});
		}
		catch (Exception exPreviewDiag)
		{
			QuietWarn("VideoView.xaml.cs#previewDiag", exPreviewDiag);
		}
	}

	private async Task LoadDurationAsync(VideoItem item)
	{
		int generation = _previewLoadGen;
		double num;
		try { num = await VideoService.ProbeDurationSeconds(item.Path, _previewLoad?.Token ?? default); }
		catch (OperationCanceledException) { return; }
		if (generation != _previewLoadGen || !IsPreviewOverlayActive) return;
		if (!(num <= 0.0))
		{
			item.Duration = num;
			_duration = num;
			if (_trimEnd <= 0.1 || _trimEnd > num)
			{
				_trimEnd = num;
			}
			BuildTrimTicks();
			UpdateTrimUI();
		}
	}

	private void PreviewClose_Click(object sender, RoutedEventArgs e)
	{
		// 【P2-2】关闭预览时先清空全部 Seek 合并槽位，再做暂停/切源/脱离，旧播放器不再被强引用或收到延迟 seek。
		CancelPreviewLoad();
		try { _seeks.ClearAll(); } catch { }
		try { _seekTimer?.Stop(); } catch { }
		MediaPlayerElement[] array = new MediaPlayerElement[4] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom };
		foreach (MediaPlayerElement mediaPlayerElement in array)
		{
			try
			{
				mediaPlayerElement?.MediaPlayer?.Pause();
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#100", ex);
			}
			try
			{
				if (mediaPlayerElement != null)
				{
					mediaPlayerElement.Source = null;
				}
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#101", ex2);
			}
		}
		_srcLoadedPath = null;
		_resLoadedPath = null;
		_previewLoadedPath = null;
		_effLoadedPath = null;
		ApplyPlayerClip();
		VideoPreviewOverlay.Visibility = Visibility.Collapsed;
		_previewCtrlTimer?.Stop();
		DupStrip.Children.Clear();
		DupSummaryText.Text = "";
		if (_effBusy)
		{
			try
			{
				_effCts?.Cancel();
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#103", ex4);
			}
		}
		ResetZoom();
		_dupOpen = false;
		// 【2026-11-23 自检修复】上面那个循环只暂停/清空了四个"单视图"播放器。
		// 双视口(BothPlayerL/R)和左右对比(CmpPlayerTop/Bottom 的裁剪版式)是另外的播放器
		// 加另外的定时器,走这条路退出时没有任何人停它们 —— 右路的 IsLoopingEnabled 还是 true,
		// 于是画面已经关了、后台还在循环解码,GPU 一直有负载,进度对账日志也一直在写。
		ApplyBothMode(on: false);
		ApplySplitMode(on: false);
		StopBothSync();
		StopSplitSync();
		EnsureCompareWatchdog(on: false);
		_compareMode = false;
		_dividerDrag = false;
		SetCompareSync(on: false);
		ReleaseBarSync();
		try { _bothTimer?.Stop(); } catch { }
		try { _splitTimer?.Stop(); } catch { }
		try { _autoPreviewTimer?.Stop(); } catch { }
		try { _cmpTimer?.Stop(); } catch { }
		CleanupEffectResult();
		if (CompareSplitter != null)
		{
			CompareSplitter.Visibility = Visibility.Collapsed;
		}
		PreviewDeckStatus("");
	}

	private void EnableBothZoom(bool on)
	{
		try
		{
			if (!on)
			{
				if (!_zmOn)
				{
					return;
				}
				_zmOn = false;
				try
				{
					PreviewPlayerHost.RenderTransform = null;
					EffectPlayerHost.RenderTransform = null;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#104", ex);
				}
				try
				{
					if (CompareSplitter != null)
					{
						CompareSplitter.Visibility = Visibility.Collapsed;
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#105", ex2);
				}
				_zmLoadedPath = null;
				ApplyPlayerClip();
				return;
			}
			string cmpClipPath = _cmpClipPath;
			if (string.IsNullOrEmpty(cmpClipPath) || !File.Exists(cmpClipPath) || PlayerArea == null || PlayerArea.ActualWidth < 80.0 || string.IsNullOrEmpty(_effOutPath))
			{
				return;
			}
			if (!string.Equals(_zmLoadedPath, cmpClipPath, StringComparison.OrdinalIgnoreCase))
			{
				ApplyTimelineController(on: false);
				LoadEffectSource(cmpClipPath, 0.0, play: false);
				_effLoadedPath = cmpClipPath;
				PreviewPlayer.Source = MediaSource.CreateFromUri(new Uri(cmpClipPath));
				_previewLoadedPath = cmpClipPath;
				_zmLoadedPath = cmpClipPath;
				RecacheMediaRefs("对比片装进上层后");
				try
				{
					ApplyCmpRateToAll(force: false);
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#106", ex3);
				}
				Log("[两者同时] 两侧同源装载(同一条合成片,各自缩放):" + System.IO.Path.GetFileName(cmpClipPath));
			}
			try
			{
				PreviewPlayerHost.Visibility = Visibility.Visible;
				EffectPlayerHost.Visibility = Visibility.Visible;
				Grid[] array = new Grid[2] { PreviewPlayerHost, EffectPlayerHost };
				foreach (Grid obj in array)
				{
					obj.Width = double.NaN;
					obj.Height = double.NaN;
					obj.HorizontalAlignment = HorizontalAlignment.Stretch;
					obj.VerticalAlignment = VerticalAlignment.Stretch;
					obj.Margin = new Thickness(0.0);
				}
				MediaPlayerElement[] array2 = new MediaPlayerElement[2] { PreviewPlayer, EffectPlayer };
				foreach (MediaPlayerElement obj2 in array2)
				{
					obj2.Width = double.NaN;
					obj2.Height = double.NaN;
					obj2.Stretch = Stretch.Uniform;
				}
				if (CompareSplitter != null)
				{
					CompareSplitter.Visibility = Visibility.Visible;
				}
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#107", ex4);
			}
			_zmOn = true;
			_zmScale = 1.0;
			_zmCx = 0.5;
			_zmCy = 0.5;
			ApplyBothZoom("进入");
		}
		catch (Exception ex5)
		{
			Log("两者同时-同区域缩放启用失败:" + ex5.Message);
		}
	}

	private void ApplyBothZoom(string why)
	{
		if (!_zmOn)
		{
			return;
		}
		try
		{
			double num = PlayerArea?.ActualWidth ?? 0.0;
			double num2 = PlayerArea?.ActualHeight ?? 0.0;
			if (num < 40.0 || num2 < 40.0)
			{
				return;
			}
			double num3 = num / 2.0;
			double num4 = num2;
			_zmScale = Math.Clamp(_zmScale, 1.0, 16.0);
			_zmCx = Math.Clamp(_zmCx, 0.0, 1.0);
			_zmCy = Math.Clamp(_zmCy, 0.0, 1.0);
			Grid[] array = new Grid[2] { PreviewPlayerHost, EffectPlayerHost };
			for (int i = 0; i < array.Length; i++)
			{
				Grid grid = array[i];
				if (!(grid == null))
				{
					double num5 = num3 * (_zmCx + (double)i);
					double num6 = num4 * _zmCy;
					double num7 = num * (0.25 + 0.5 * (double)i);
					double num8 = num2 / 2.0;
					double num9 = num7 - num5 * _zmScale;
					double num10 = num8 - num6 * _zmScale;
					TransformGroup transformGroup = new TransformGroup();
					transformGroup.Children.Add(new CompositeTransform
					{
						ScaleX = _zmScale,
						ScaleY = _zmScale,
						TranslateX = num9,
						TranslateY = num10
					});
					grid.RenderTransform = transformGroup;
					double num11 = ((i == 0) ? 0.0 : num3);
					double num12 = num3;
					double x = (num11 - num9) / _zmScale;
					double y = (0.0 - num10) / _zmScale;
					double val = num12 / _zmScale;
					double val2 = num2 / _zmScale;
					grid.Clip = new RectangleGeometry
					{
						Rect = new Rect(x, y, Math.Max(1.0, val), Math.Max(1.0, val2))
					};
				}
			}
			if (CompareSplitter != null)
			{
				CompareSplitter.Visibility = Visibility.Visible;
				// 【2026-11-24】统一走 MoveSplitVisual:位置只由 TranslateTransform.X 决定,
				// 不再动 Margin / HorizontalAlignment —— 那套在窗口缩放时会把旧绝对值留在原地。
				MoveSplitVisual(num3);
			}
			if (why != "")
			{
				Log($"[两者同时] 同区域缩放:{_zmScale:0.##}× 中心({_zmCx:0.###},{_zmCy:0.###}) · 画面区 {num:0}x{num2:0}");
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#108", ex);
		}
	}

	private void BothZoom_Wheel(PointerRoutedEventArgs e)
	{
		try
		{
			PointerPoint currentPoint = e.GetCurrentPoint(PlayerArea);
			double num = currentPoint.Properties.MouseWheelDelta;
			if (Math.Abs(num) < 0.1)
			{
				return;
			}
			double actualWidth = PlayerArea.ActualWidth;
			double actualHeight = PlayerArea.ActualHeight;
			if (!(actualWidth < 40.0) && !(actualHeight < 40.0))
			{
				double num2 = actualWidth / 2.0;
				int num3 = ((!(currentPoint.Position.X < num2)) ? 1 : 0);
				double num4 = _zmCx + (double)num3 + (currentPoint.Position.X - actualWidth * (0.25 + 0.5 * (double)num3)) / (_zmScale * num2);
				double num5 = _zmCy + (currentPoint.Position.Y - actualHeight / 2.0) / (_zmScale * actualHeight);
				double zmScale = _zmScale;
				double num6 = Math.Clamp((num > 0.0) ? (_zmScale * 1.25) : (_zmScale / 1.25), 1.0, 16.0);
				if (Math.Abs(num6 - zmScale) < 0.001)
				{
					e.Handled = true;
					return;
				}
				double num7 = num6 / zmScale;
				_zmCx = num4 - (num4 - _zmCx) / num7 - (double)num3 * (1.0 - 1.0 / num7) * 0.0;
				_zmCy = num5 - (num5 - _zmCy) / num7;
				_zmCx = Math.Clamp(_zmCx, 0.0, 1.0);
				_zmScale = num6;
				ApplyBothZoom("");
				e.Handled = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#109", ex);
		}
	}

	private void BothZoomFit_Click(object sender, RoutedEventArgs e)
	{
		_zmScale = 1.0;
		_zmCx = 0.5;
		_zmCy = 0.5;
		ApplyBothZoom("适应");
		Log("两者同时-同区域缩放:已回到适应(两侧锁定画面中心)");
	}

	private void ZoomFit_Click(object sender, RoutedEventArgs e)
	{
		ResetZoom();
		Log("画面缩放:已回到适应(整幅)");
	}

	private void BothZoom_PointerPressed(PointerRoutedEventArgs e)
	{
		if (!_zmOn || _zmScale <= 1.001)
		{
			return;
		}
		try
		{
			PointerPoint currentPoint = e.GetCurrentPoint(PlayerArea);
			_zmDragging = true;
			_zmDragX = currentPoint.Position.X;
			_zmDragY = currentPoint.Position.Y;
			_zmOrigCx = _zmCx;
			_zmOrigCy = _zmCy;
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#110", ex);
		}
	}

	private void BothZoom_PointerMoved(PointerRoutedEventArgs e)
	{
		if (!_zmDragging)
		{
			return;
		}
		try
		{
			PointerPoint currentPoint = e.GetCurrentPoint(PlayerArea);
			double actualWidth = PlayerArea.ActualWidth;
			double actualHeight = PlayerArea.ActualHeight;
			if (!(actualWidth < 40.0) && !(actualHeight < 40.0))
			{
				_zmCx = Math.Clamp(_zmOrigCx - (currentPoint.Position.X - _zmDragX) / (_zmScale * actualWidth / 2.0), 0.0, 1.0);
				_zmCy = Math.Clamp(_zmOrigCy - (currentPoint.Position.Y - _zmDragY) / (_zmScale * actualHeight), 0.0, 1.0);
				ApplyBothZoom("");
				e.Handled = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#111", ex);
		}
	}

	private void BothZoom_PointerReleased(PointerRoutedEventArgs e)
	{
		if (_zmDragging)
		{
			_zmDragging = false;
		}
	}

	private void ViewPlayersOf(int mode, out MediaPlayerElement? src, out MediaPlayerElement? res)
	{
		if (_trimMode)
		{
			src = PreviewPlayer;
			res = EffectPlayer;
		}
		else
		{
			bool flag = mode == 2 || mode == 3;
			src = (flag ? PreviewPlayer : CmpPlayerTop);
			res = (flag ? EffectPlayer : CmpPlayerBottom);
		}
	}

	private void PauseInactivePreviewPlayers(int activeMode, bool hasResult)
	{
		try
		{
			MediaPlayerElement? keepA = null;
			MediaPlayerElement? keepB = null;
			if (_trimMode)
			{
				keepA = PreviewPlayer;
			}
			else if (activeMode == 2 && hasResult)
			{
				keepA = BothPlayerL;
				keepB = BothPlayerR;
			}
			else if (_instantPairActive && hasResult && (activeMode == 0 || activeMode == 1 || activeMode == 3))
			{
				// 常驻同步双流瞬切：原片/效果/左右共享 PreviewPlayer + EffectPlayer，绝不互相暂停
				keepA = PreviewPlayer;
				keepB = EffectPlayer;
			}
			else if (activeMode == 3 && hasResult)
			{
				keepA = CmpPlayerTop;
				keepB = CmpPlayerBottom;
			}
			else if (activeMode == 1 && hasResult)
			{
				keepA = CmpPlayerBottom;
			}
			else if (activeMode == 0)
			{
				keepA = CmpPlayerTop;
			}
			else
			{
				keepA = PreviewPlayer;
				keepB = EffectPlayer;
			}

			MediaPlayerElement?[] all = { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom, BothPlayerL, BothPlayerR };
			foreach (MediaPlayerElement? el in all)
			{
				if (el == null || ReferenceEquals(el, keepA) || ReferenceEquals(el, keepB))
				{
					continue;
				}
				try
				{
					MediaPlayer? mp = el.MediaPlayer;
					if (mp != null)
					{
						mp.IsMuted = true;
						if (mp.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing)
						{
							mp.Pause();
						}
					}
				}
				catch (Exception exPause)
				{
					QuietWarn("VideoView.xaml.cs#pauseInactive", exPause);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#pauseInactiveAll", ex);
		}
	}

	/// <summary>
	/// 【2026-12-08 修复 P1-3】离开视频页(切到其它功能页)时,把预览用到的所有播放器与预览定时器停掉。
	/// 换页只是把本页从可视树里摘掉,MediaPlayer 不在树里 —— 不断开就会继续出声、继续解码,
	/// 双视口/对比那两条 50~200ms 定时器也会继续对着已卸载的控件做同步与进度计算。
	/// 只暂停、不改位置、不销毁,用户回到本页点播放即可原地继续。
	/// </summary>
	internal void PauseAllForPageLeave()
	{
		try
		{
			App.UiBreadcrumb = "视频页离开:暂停全部预览播放器";
			_cmpUserPlaying = false;
			_bothUserPlaying = false;
			_zoomPanning = false;
			_bothPanning = false;
			_splitHandleDrag = false;
			_dividerDrag = false;
			// 左右对比的 50ms 定时器也必须停，否则离页后它会按 _splitUserPlaying
			// 再次调用两条播放器的 Play()，在后台继续解码/出声。
			_splitUserPlaying = false;
			try
			{
				_splitTimer?.Stop();
			}
			catch (Exception exSplitTimer)
			{
				QuietWarn("VideoView.xaml.cs#leaveSplitTimer", exSplitTimer);
			}
			_cmpWatchdog?.Stop();
			try
			{
				_cmpTimer?.Stop();
			}
			catch (Exception exTimer)
			{
				QuietWarn("VideoView.xaml.cs#leaveCmpTimer", exTimer);
			}
			StopBothSync();
			MediaPlayerElement?[] all = { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom, BothPlayerL, BothPlayerR };
			foreach (MediaPlayerElement? el in all)
			{
				try
				{
					MediaPlayer? mp = el?.MediaPlayer;
					if (mp != null && mp.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing)
					{
						mp.Pause();
					}
				}
				catch (Exception exPause)
				{
					QuietWarn("VideoView.xaml.cs#leavePause", exPause);
				}
			}
			// 离开页面时播放意图已全部复位；同步把播放图标切回「播放」态，避免返回后图标与实际暂停态不一致。
			SetCmpPlayGlyph(playing: false);
			AppLogger.Info("视频页离开:已暂停全部预览播放器并停止预览定时器(声音与解码不再在后台跑)");
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#pauseOnLeave", ex);
		}
	}

	/// <summary>
	/// 【2026-12-08 修复 P1-3】页面被重新加回可视树时,把预览定时器与进度条接线恢复回来。
	/// 离开时停了 _cmpTimer/_bothTimer,这里按当前视图幂等重建:两者态用 StartBothSync,
	/// 其余态用 EnsureCmpTimer(CmpTick 在不归它管的模式下会自己早退,重复启动无副作用)。
	/// </summary>
	private void ReArmPreviewTimersAfterPageReturn()
	{
		try
		{
			if (_trimMode || VideoPreviewOverlay == null || VideoPreviewOverlay.Visibility != Visibility.Visible)
			{
				return;
			}
			EnsureBarSync();
			if (_bothMode)
			{
				if (_bothTimer == null || !_bothTimer.IsEnabled)
				{
					StartBothSync();
				}
			}
			else if (_splitMode)
			{
				// 左右对比由 _splitTimer 独占同步/回绕/进度条；跨页返回必须重新拉起它，
				// 不走 EnsureCmpTimer（CmpTick 在 _splitMode 下不接管）。
				if (_splitTimer == null || !_splitTimer.IsEnabled)
				{
					StartSplitSync();
				}
			}
			else
			{
				EnsureCmpTimer();
			}
			RefreshCompareBar();
			AppLogger.Info("[视图] 回到视频页:预览定时器与进度条接线已恢复");
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#rearmPreview", ex);
		}
	}

	/// <summary>
	/// 【2026-12-08 修复 P1-4】元素自身或任一祖先不是 Visible 时返回 true。
	/// WinUI 的 Visibility 不继承:父容器 Collapsed 时子控件的 Visibility 仍是 Visible,
	/// 只能沿可视树往上找,才能判断"这块日志面板其实已经被折叠了"。
	/// </summary>
	internal static bool IsHiddenByAncestor(DependencyObject? element)
	{
		try
		{
			DependencyObject? cur = element;
			for (int depth = 0; cur != null && depth < 32; depth++)
			{
				if (cur is FrameworkElement fe && fe.Visibility != Visibility.Visible)
				{
					return true;
				}
				cur = VisualTreeHelper.GetParent(cur);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#hiddenByAncestor", ex);
		}
		return false;
	}

	/// <summary>
	/// 【2026-12-08 修复 P1-4】黑框日志面板是否处于折叠状态(自身或任一祖先 Collapsed)。
	/// 折叠时一律不写 UI 文本、不调 ScrollViewer.ChangeView —— 那正是布局循环的诱因。
	/// </summary>
	internal static bool LogPanelHidden(FrameworkElement? logHost)
	{
		return logHost == null || IsHiddenByAncestor(logHost);
	}

	private void BindViewPlayers(int mode)
	{
		ViewPlayersOf(mode, out MediaPlayerElement src, out MediaPlayerElement res);
		_srcPlayer = src;
		_resPlayer = res;
		_srcHost = (((object)src == PreviewPlayer) ? PreviewPlayerHost : CmpPlayerHostTop);
		_resHost = (((object)res == EffectPlayer) ? EffectPlayerHost : CmpPlayerHostBottom);
	}

	private void CacheBarPlayer(MediaPlayer? mp)
	{
		_barMpCache = mp;
	}

	private void RecacheMediaRefs(string why)
	{
		try
		{
			bool sharedPair = _compareMode || _instantPairActive;
			MediaPlayer? mediaPlayer = (sharedPair ? PreviewPlayer : _srcPlayer)?.MediaPlayer;
			MediaPlayer? mediaPlayer2 = EffectPlayer.MediaPlayer;
			MediaPlayer? mediaPlayer3 = _trimMode ? PreviewPlayer.MediaPlayer :
				sharedPair ? (_barOnOriginal ? PreviewPlayer : EffectPlayer)?.MediaPlayer :
				(_barOnOriginal ? _srcPlayer : _resPlayer)?.MediaPlayer;
			double num = 0.0;
			try
			{
				num = _origSessionCache?.NaturalDuration.TotalSeconds ?? 0.0;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#112", ex);
			}
			double num2 = 0.0;
			try
			{
				num2 = mediaPlayer?.PlaybackSession.NaturalDuration.TotalSeconds ?? 0.0;
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#113", ex2);
			}
			bool num3 = (object)_origMpCache != mediaPlayer || (object)_cmpPosMpCache != mediaPlayer2 || (object)_barMpCache != mediaPlayer3 || _origSessionCache == null || (num2 > 0.05 && num <= 0.05);
			_origMpCache = mediaPlayer;
			_origSessionCache = mediaPlayer?.PlaybackSession;
			_cmpPosMpCache = mediaPlayer2;
			CacheBarPlayer(mediaPlayer3);
			_barSession = mediaPlayer3?.PlaybackSession;
			if (num3)
			{
				AppLogger.Info($"[播放器引用] 重新抓取({why}):原片={MpName(mediaPlayer)}(活体时长 {num2:0.###}s,此前缓存读回 {num:0.###}s) 成片={MpName(mediaPlayer2)} 播放条={MpName(mediaPlayer3)}");
				SetCompareSync(on: false);
				if (_compareMode || _instantPairActive)
				{
					SetCompareSync(on: true);
				}
				EnsureBarSync();
			}
		}
		catch (Exception ex3)
		{
			AppLogger.Warn("重新抓取播放器引用失败:" + ex3.Message);
		}
	}

	private bool RefsLookStale(MediaPlayer? liveOrig, MediaPlaybackSession? liveOrigSession, MediaPlayer? liveEff, MediaPlaybackSession? liveEffSession, double liveBarDur)
	{
		try
		{
			if (_origSessionCache == null && liveOrig != null)
			{
				return true;
			}
			if (_cmpPosMpCache == null && liveEff != null)
			{
				return true;
			}
			if (_barMpCache == null && liveBarDur > 0.05)
			{
				return true;
			}
			double num = 0.0;
			double num2 = 0.0;
			try
			{
				num = liveOrigSession?.NaturalDuration.TotalSeconds ?? 0.0;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#114", ex);
			}
			try
			{
				num2 = _origSessionCache?.NaturalDuration.TotalSeconds ?? 0.0;
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#115", ex2);
			}
			if (num > 0.05 && num2 <= 0.05)
			{
				return true;
			}
			double num3 = 0.0;
			double num4 = 0.0;
			try
			{
				num3 = liveEffSession?.NaturalDuration.TotalSeconds ?? 0.0;
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#116", ex3);
			}
			try
			{
				num4 = _cmpPosMpCache?.PlaybackSession.NaturalDuration.TotalSeconds ?? 0.0;
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#117", ex4);
			}
			return num3 > 0.05 && num4 <= 0.05;
		}
		catch
		{
			return false;
		}
	}

	private void NormalizeHostGeometry(Grid? h)
	{
		if (h == null)
		{
			return;
		}
		try
		{
			h.ClearValue(FrameworkElement.WidthProperty);
			h.ClearValue(FrameworkElement.HeightProperty);
			h.HorizontalAlignment = HorizontalAlignment.Stretch;
			h.VerticalAlignment = VerticalAlignment.Stretch;
			h.Margin = new Thickness(0.0);
			h.Clip = null;
			h.RenderTransform = null;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#118", ex);
		}
	}

	// 【硬规矩 · 用户 2026-09-24】预览只要是有关处理后的都不要降采样,不然不好看。
	// 单视图播放器只许 ClearValue 归零宽高,尺寸一律只写在主机(PreviewPlayerHost / EffectPlayerHost)上;
	// 给播放器写死宽高 = 渲染面先被改小、再由布局放大 ⇒ 用户看到的就是「看处理效果变糊」。
	private void NormalizePlayerElement(MediaPlayerElement? el)
	{
		if (el == null)
		{
			return;
		}
		try
		{
			el.ClearValue(FrameworkElement.WidthProperty);
			el.ClearValue(FrameworkElement.HeightProperty);
			el.HorizontalAlignment = HorizontalAlignment.Stretch;
			el.VerticalAlignment = VerticalAlignment.Stretch;
			el.Stretch = Stretch.Uniform;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#119", ex);
		}
	}

	private static string ElName(MediaPlayerElement? el)
	{
		try
		{
			return el?.Name ?? "(无)";
		}
		catch
		{
			return "(无)";
		}
	}

	private void LogResultNativeResolution()
	{
		try
		{
			double num = 0.0;
			double num2 = 0.0;
			try
			{
				MediaPlaybackSession mediaPlaybackSession = CmpPlayerBottom?.MediaPlayer?.PlaybackSession;
				if (mediaPlaybackSession != null)
				{
					num = mediaPlaybackSession.NaturalVideoWidth;
					num2 = mediaPlaybackSession.NaturalVideoHeight;
				}
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#120", ex);
			}
			if (num <= 16.0 || num2 <= 16.0)
			{
				num = _resNativeW;
				num2 = _resNativeH;
			}
			if (num > 16.0 && num2 > 16.0)
			{
				_resNativeW = (int)num;
				_resNativeH = (int)num2;
			}
			double num3 = PlayerArea?.ActualWidth ?? 0.0;
			double num4 = PlayerArea?.ActualHeight ?? 0.0;
			double num5 = ((num2 > 0.0) ? (num / num2) : 0.0);
			double num6 = ((!(num5 > 0.0) || !(num3 > 0.0) || !(num4 > 0.0)) ? 0.0 : ((num3 / num4 > num5) ? (num4 * num5) : num3));
			double num7 = ((num > 0.0 && num6 > 0.0) ? (num6 / num) : 0.0);
			string text = $"{num:0}x{num2:0}|{num3:0}x{num4:0}";
			if (!(text == _resNativeLogged))
			{
				_resNativeLogged = text;
				string value = ((num7 <= 0.0) ? "画面区尺寸未知" : ((num7 >= 0.999) ? "1:1 或放大 · 全程零降采样" : $"窗口小于成片 ⇒ 只能缩 {1.0 / num7:0.##}× (窗口物理限制,不是软件二次降采样);最大化窗口或全屏即可按原生像素看"));
				Log($"[清晰度] 看处理效果:成片原生 {((num > 16.0) ? $"{num:0}×{num2:0}" : "未知")} · 画面区 {num3:0}×{num4:0} · 显示 {((num6 > 0.0) ? $"{num6:0}×{num6 / Math.Max(0.001, num5):0}" : "未知")} · 显示倍率 {((num7 > 0.0) ? $"{num7:0.###}" : "未知")} ⇒ {value}");
			}
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#121", ex2);
		}
	}

	private void ApplyDeckVisibility()
	{
		try
		{
			if (TrimDeck != null)
			{
				TrimDeck.Visibility = ((!_trimMode) ? Visibility.Collapsed : Visibility.Visible);
			}
			// 【2026-11-24】时间线跟裁剪面板一起开关。它以前没人管 Visibility,
			// 于是一直挂在预览页顶部(6px 灰线 + 34px 透明层吞点击)。
			if (TrimTimeline != null)
			{
				TrimTimeline.Visibility = ((!_trimMode) ? Visibility.Collapsed : Visibility.Visible);
			}
			// 【2026-11-24 用户反馈】「未裁剪 / 清除裁剪 / 应用裁剪」那一排是裁剪页的动作条,
			// 以前没管 Visibility ⇒ 预览页也挂着一排,纯属冗余。跟裁剪页一起开关。
			if (TrimActionsBar != null)
			{
				TrimActionsBar.Visibility = ((!_trimMode) ? Visibility.Collapsed : Visibility.Visible);
			}
			if (PreviewDeck != null)
			{
				PreviewDeck.Visibility = (_trimMode ? Visibility.Collapsed : Visibility.Visible);
			}
			if (DupToolsPanel != null)
			{
				DupToolsPanel.Visibility = ((!_trimMode || !_dupOpen) ? Visibility.Collapsed : Visibility.Visible);
			}
			if (DupToggleBtn != null)
			{
				DupToggleBtn.Visibility = ((!_trimMode) ? Visibility.Collapsed : Visibility.Visible);
				DupToggleBtn.Content = (_dupOpen ? "重复帧 ▴" : "重复帧 ▾");
			}
			if (PreviewViewRadios != null)
			{
				PreviewViewRadios.Visibility = (_trimMode ? Visibility.Collapsed : Visibility.Visible);
			}
			if (PreviewSegHost != null)
			{
				PreviewSegHost.Visibility = (_trimMode ? Visibility.Collapsed : Visibility.Visible);
			}
			if (EffectVideoCombo != null)
			{
				EffectVideoCombo.Visibility = (_trimMode ? Visibility.Collapsed : Visibility.Visible);
			}
			if (PreviewName != null)
			{
				PreviewName.Visibility = (_trimMode ? Visibility.Visible : Visibility.Collapsed);
			}
			SyncPreviewSegmentedUi(_previewViewMode);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#122", ex);
		}
	}

	private async void RunPreviewBtn_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			await RunPreviewBtn_ClickImpl(sender, e);
		}
		catch (Exception ex)
		{
			AppLogger.Error("界面操作失败(VideoView.xaml.cs::RunPreviewBtn_Click)", ex);
		}
	}

	private async Task RunPreviewBtn_ClickImpl(object sender, RoutedEventArgs e)
	{
		if (_running || _runItems != null || _effBusy)
		{
			await ShowPauseHintAsync("正在处理/预览中 —— 请等这一段跑完再试。");
			return;
		}
		if (_videos.Count == 0)
		{
			await ShowPauseHintAsync("右侧还没有视频 —— 请先把要处理的视频拖进来。");
			return;
		}
		VideoItem pick = VideoList.SelectedItems.OfType<VideoItem>().FirstOrDefault() ?? _videos.FirstOrDefault((VideoItem v) => !v.IsDone) ?? _videos[0];
		PruneStalePreviewFiles();
		if (EffectVideoCombo.ItemsSource != _videos)
		{
			EffectVideoCombo.ItemsSource = _videos;
		}
		if (EffectVideoCombo.SelectedItem != pick)
		{
			EffectVideoCombo.SelectedItem = pick;
		}
		await OpenPreviewPageAsync(pick);
		Log("已打开预览页:" + pick.Name + " —— 点「开始预览」跑开头几秒看效果");
	}

	private async void EffectVideoCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!IsPreviewOverlayActive) return;
		object selectedItem = EffectVideoCombo.SelectedItem;
		if (!(selectedItem is VideoItem it) || _trimMode)
		{
			return;
		}
		bool targetChanged = _previewItem == null || !string.Equals(_previewItem.Path, it.Path, StringComparison.OrdinalIgnoreCase);
		bool staleResult = (_effHasResult || !string.IsNullOrEmpty(_effOutPath))
			&& (string.IsNullOrEmpty(_effForPath) || !string.Equals(_effForPath, it.Path, StringComparison.OrdinalIgnoreCase));
		bool cleaned = targetChanged || staleResult;
		if (cleaned)
		{
			// 【P1-1】预览页内切换素材：先取消在飞预览、停双视口/对比播放器并清掉旧结果（旧成片/旧对齐片/归属记录），
			// 否则新素材会套用上一素材的成片与原片，保存预览会存错片。
			AppLogger.Info($"[预览] 切换素材:{_previewItem?.Name ?? "(null)"} → {it.Name}，清理旧预览结果");
			try { _autoPreviewTimer?.Stop(); } catch { }
			try { _effCts?.Cancel(); } catch { }
			try { EnsureCompareWatchdog(on: false); } catch { }
			ApplyBothMode(on: false);
			ApplySplitMode(on: false);
			StopBothSync();
			StopSplitSync();
			try { _bothTimer?.Stop(); } catch { }
			try { _splitTimer?.Stop(); } catch { }
			try { _cmpTimer?.Stop(); } catch { }
			// 先把仍可能持有旧对齐片/旧成片的源脱开，再让 CleanupEffectResult 删临时文件。
			try { PreviewPlayer?.MediaPlayer?.Pause(); } catch { }
			try { if (PreviewPlayer != null) PreviewPlayer.Source = null; } catch { }
			try { CmpPlayerTop?.MediaPlayer?.Pause(); } catch { }
			try { if (CmpPlayerTop != null) CmpPlayerTop.Source = null; } catch { }
			_effLoadedPath = null;
			_resLoadedPath = null;
			_previewLoadedPath = null;
			_srcLoadedPath = null;
		}
		if (!cleaned) return;
		try { await OpenPreviewPageAsync(it); }
		catch (Exception ex) { AppLogger.Error("切换预览素材失败", ex); PreviewDeckStatus("无法打开素材"); }
	}

	private async Task InitEffectForAsync(VideoItem item)
	{
		int generation = _previewLoadGen;
		var ct = _previewLoad!.Token;
		UpdatePreviewDeck();
		_effDuration = item.Duration;
		if (_effDuration <= 0.1)
		{
			PreviewDeckStatus("读取素材时长");
			try
			{
				double num = await VideoService.ProbeDurationSeconds(item.Path, ct);
				if (generation != _previewLoadGen || !IsPreviewOverlayActive) return;
				if (num > 0.1)
				{
					_effDuration = num;
					if (item.Duration <= 0.1)
					{
						item.Duration = num;
					}
				}
			}
			catch (OperationCanceledException) { return; }
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#124", ex);
			}
		}
		if (generation != _previewLoadGen || !IsPreviewOverlayActive) return;
		_loadingPreview = false;
		_effStart = Math.Max(0, item.TrimStart);
		_effLen = item.TrimEnd > _effStart ? Math.Min(3, item.TrimEnd - _effStart) : 3;
		bool shortTrim = _effLen < 2;
		ClampEffRange();
		BuildPrevTicks();
		EnsureTimelineThumbsAsync(item.Path);
		UpdatePreviewDeck();
		PreviewDeckStatus(_effTooShort ? "素材不足 2.5 秒 · 无法生成预览" :
		    shortTrim ? "裁剪不足 2 秒，预览将扩展到 2 秒" : "点击「开始预览」生成对比片段");
	}

	private void ClampEffRange()
	{
		double effDuration = _effDuration;
		_effTimelineSpan = ((effDuration > 0.1) ? effDuration : 30.0);
		_effTooShort = effDuration > 0.1 && effDuration < 2.5;
		if (effDuration > 0.1)
		{
			_effStart = Math.Clamp(_effStart, 0.0, Math.Max(0.0, effDuration - 2.0));
		}
		else
		{
			_effStart = Math.Max(0.0, _effStart);
		}
		double num = ((effDuration > 0.1) ? Math.Max(0.0, effDuration - _effStart) : double.MaxValue);
		_effLen = Math.Clamp(_effLen, 2.0, 15.0);
		if (num < double.MaxValue)
		{
			_effLen = Math.Min(_effLen, Math.Max(2.0, num));
		}
		_effRealLen = Math.Min(_effLen, num);
	}

	private void SetEffStart(double seconds, bool seek, bool scrubBoth = false)
	{
		double effStart = _effStart;
		_effStart = seconds;
		ClampEffRange();
		if (_effHasResult && Math.Abs(_effStart - effStart) > 0.001)
		{
			_effDirty = true;
		}
		UpdatePreviewDeck();
		if (seek && Math.Abs(_effStart - effStart) > 0.001)
		{
			SeekSourceTo(_effStart, force: false, scrubBoth);
		}
		if (_bothMode)
		{
			MediaPlayer mediaPlayer = BothPlayerL?.MediaPlayer;
			if ((object)mediaPlayer != null)
			{
				mediaPlayer.Position = TimeSpan.FromSeconds(EffectiveOrigStart);
			}
			MediaPlayer mediaPlayer2 = BothPlayerR?.MediaPlayer;
			if ((object)mediaPlayer2 != null)
			{
				mediaPlayer2.Position = TimeSpan.Zero;
			}
			// 【2026-11-23 自检修复】这里是把进度条归零,属于"程序自己写值"。进度条现在
			// 终于接上了 ValueChanged(拖动/点击才会 seek),所以这一下必须用 _cmpSeekSync 挡住,
			// 否则"程序改起点"会被当成"用户把进度条拖到 0"再 seek 一次。
			_cmpSeekSync = true;
			try
			{
				CmpSeek.Value = 0.0;
				if (CmpTime != null)
				{
					CmpTime.Text = EffTime(_effStart) + " / " + EffTime(_effStart + _effRealLen);
				}
			}
			finally
			{
				_cmpSeekSync = false;
			}
		}
		else if (UseSelectedRangeBar && CmpSeek != null)
		{
			_cmpSeekSync = true;
			try
			{
				CmpSeek.Value = 0.0;
				if (CmpTime != null)
				{
					CmpTime.Text = EffTime(_effStart) + " / " + EffTime(_effStart + _effRealLen);
				}
			}
			finally
			{
				_cmpSeekSync = false;
			}
		}
	}

	private void LayoutPrevTimeline()
	{
		try
		{
			double span;
			double pps;
			if (!(PrevTimeline == null) && !(PrevRangeBar == null) && !(PrevHeadGrip == null) && !(PrevEndGrip == null))
			{
				double num = PrevTimeline.ActualWidth - 12.0;
				if (!(num <= 4.0))
				{
					span = Math.Max(0.5, _effTimelineSpan);
					pps = num / span;
					double xStart = X(_effStart);
					double xEnd = X(_effStart + _effRealLen);
					PrevRangeBar.Margin = new Thickness(xStart, 0.0, 0.0, 0.0);
					PrevRangeBar.Width = Math.Max(4.0, xEnd - xStart);
					PrevHeadGrip.Margin = new Thickness(Math.Max(0.0, xStart - 6.0), 0.0, 0.0, 0.0);
					PrevEndGrip.Margin = new Thickness(Math.Max(0.0, xEnd - 4.0), 0.0, 0.0, 0.0);
				}
			}
			double X(double t)
			{
				return 6.0 + Math.Clamp(t, 0.0, span) * pps;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#137", ex);
		}
	}

	private async void EnsureTimelineThumbsAsync(string path)
	{
		try
		{
			if (PrevThumbs == null || string.IsNullOrEmpty(path) || !File.Exists(path))
			{
				return;
			}
			int token = ++_tlThumbToken;
			var ct = _previewLoad!.Token;
			string dir = System.IO.Path.Combine(VideoService.PickTempRoot(), "ALHPro", "tlthumb", TimelineThumbKey(path));
			string[] array = (Directory.Exists(dir) ? Directory.GetFiles(dir, "t*.jpg").OrderBy<string, string>((string f) => f, StringComparer.Ordinal).ToArray() : Array.Empty<string>());
			if (array.Length < TimelineThumbCount)
			{
				double effDuration = _effDuration;
				if (effDuration <= 0.2)
				{
					return;
				}
				Directory.CreateDirectory(dir);
				string[] array2 = array;
				foreach (string path2 in array2)
				{
					try
					{
						File.Delete(path2);
					}
					catch (Exception ex)
					{
						QuietWarn("VideoView.xaml.cs#thumbClean", ex);
					}
				}
				if (effDuration <= 20.0)
				{
					double num = Math.Max(0.01, TimelineThumbCount / effDuration);
					string value = System.IO.Path.Combine(dir, "t%02d.jpg");
					string args = $"-y -loglevel error -i \"{path}\" -vf \"fps={num.ToString("0.####", CultureInfo.InvariantCulture)},scale=-2:64\" -frames:v {TimelineThumbCount} -q:v 5 \"{value}\"";
					await RunFfmpegQuietAsync(args, 12000, ct);
				}
				else
				{
					// 长视频（>20s）采用输入前 -ss 快速关键帧定位抽帧，避免全片解码导致预览卡死或超时
					using SemaphoreSlim gate = new SemaphoreSlim(3, 3);
					Task[] tasks = new Task[TimelineThumbCount];
					double step = effDuration / TimelineThumbCount;
					for (int idx = 0; idx < TimelineThumbCount; idx++)
					{
						int captureIdx = idx;
						double tSec = Math.Clamp((captureIdx + 0.5) * step, 0.0, Math.Max(0.0, effDuration - 0.1));
						string outFile = System.IO.Path.Combine(dir, $"t{captureIdx + 1:00}.jpg");
						tasks[idx] = Task.Run(async delegate
						{
							if (token != _tlThumbToken)
							{
								return;
							}
							await gate.WaitAsync(ct);
							try
							{
								if (token != _tlThumbToken)
								{
									return;
								}
								string tStr = tSec.ToString("0.###", CultureInfo.InvariantCulture);
								string seekArgs = $"-y -loglevel error -ss {tStr} -i \"{path}\" -frames:v 1 -vf \"scale=-2:64\" -q:v 6 \"{outFile}\"";
								await RunFfmpegQuietAsync(seekArgs, 4000, ct);
							}
							finally
							{
								gate.Release();
							}
						});
					}
					await Task.WhenAll(tasks);
				}
				array = (Directory.Exists(dir) ? Directory.GetFiles(dir, "t*.jpg").OrderBy<string, string>((string f) => f, StringComparer.Ordinal).ToArray() : Array.Empty<string>());
			}
			if (token == _tlThumbToken && array.Length != 0)
			{
				RenderTimelineThumbs(array);
			}
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#thumbLoad", ex2);
		}
	}

	private static string TimelineThumbKey(string path)
	{
		try
		{
			FileInfo fileInfo = new FileInfo(path);
			string s = $"{fileInfo.FullName}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}";
			return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 16);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#thumbKey", ex);
			return "unknown";
		}
	}

	private void RenderTimelineThumbs(string[] files)
	{
		if (PrevThumbs == null)
		{
			return;
		}
		PrevThumbs.Children.Clear();
		_tlThumbImgs.Clear();
		foreach (string uriString in files)
		{
			BitmapImage bitmapImage = new BitmapImage();
			try
			{
				bitmapImage.UriSource = new Uri(uriString);
				bitmapImage.DecodePixelHeight = 68;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#thumbBmp", ex);
			}
			Image item = new Image
			{
				Source = bitmapImage,
				Stretch = Stretch.UniformToFill,
				Opacity = 0.82,
				IsHitTestVisible = false
			};
			_tlThumbImgs.Add(item);
			PrevThumbs.Children.Add(item);
		}
		LayoutThumbs();
	}

	private void LayoutThumbs()
	{
		try
		{
			if (PrevThumbs == null || PrevTimeline == null || _tlThumbImgs.Count == 0)
			{
				return;
			}
			double num = PrevTimeline.ActualWidth - 12.0;
			if (!(num <= 20.0))
			{
				double num2 = num / (double)_tlThumbImgs.Count;
				for (int i = 0; i < _tlThumbImgs.Count; i++)
				{
					Image image = _tlThumbImgs[i];
					image.Width = num2 + 0.8;
					image.Height = 34.0;
					Canvas.SetLeft(image, 6.0 + (double)i * num2);
					Canvas.SetTop(image, 0.0);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#thumbLayout", ex);
		}
	}

	private void PrevTimeline_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		BuildPrevTicks();
		LayoutThumbs();
		LayoutPrevTimeline();
	}

	private void PrevTimeline_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		if (PrevTimeline == null || _effTooShort)
		{
			return;
		}
		try
		{
			double x = e.GetCurrentPoint(PrevTimeline).Position.X;
			double num = Math.Max(0.5, _effTimelineSpan);
			double num2 = PrevTimeline.ActualWidth - 12.0;
			if (!(num2 <= 4.0))
			{
				double num3 = num2 / num;
				double xStart = 6.0 + _effStart * num3;
				double xEnd = 6.0 + (_effStart + _effRealLen) * num3;
				double clickSec = Math.Clamp((x - 6.0) / num3, 0.0, num);
				// 把手热区控制在 ±10px（窄框时优先保留中间拖拽区），点击框内采用抓点偏移平滑整体拖拽
				double gripZone = Math.Min(12.0, Math.Max(6.0, (xEnd - xStart) * 0.22));
				if (Math.Abs(x - xEnd) <= gripZone)
				{
					_ptlDrag = 2;
				}
				else if (Math.Abs(x - xStart) <= gripZone)
				{
					_ptlDrag = 1;
					_prevDragFixedEndSec = _effStart + _effRealLen;
				}
				else if (x > xStart && x < xEnd)
				{
					_ptlDrag = 3;
					_prevDragGrabOffsetSec = clickSec - _effStart;
				}
				else
				{
					double centeredStart = Math.Clamp(clickSec - _effRealLen * 0.5, 0.0, Math.Max(0.0, num - _effRealLen));
					SetEffStart(centeredStart, seek: true, scrubBoth: true);
					_lastPrevScrubSeekAt = Environment.TickCount64;
					_ptlDrag = 3;
					_prevDragGrabOffsetSec = Math.Clamp(clickSec - _effStart, 0.0, _effRealLen);
				}
				PrevTimeline.CapturePointer(e.Pointer);
				PrevTimeline.Focus(FocusState.Pointer);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#139", ex);
		}
	}

	private void PrevTimeline_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (_ptlDrag == 0)
		{
			return;
		}
		try
		{
			double x = e.GetCurrentPoint(PrevTimeline).Position.X;
			double num = Math.Max(0.5, _effTimelineSpan);
			double num2 = PrevTimeline.ActualWidth - 12.0;
			if (!(num2 <= 4.0))
			{
				double sec = Math.Clamp((x - 6.0) / (num2 / num), 0.0, num);
				long now = Environment.TickCount64;
				bool allowSeek = now - _lastPrevScrubSeekAt >= 120;
				if (_ptlDrag == 1)
				{
					// 拖左把手时锚定右边界，实时微调段长（夹紧在 2~15 秒）
					double maxStart = Math.Max(0.0, _prevDragFixedEndSec - 2.0);
					double minStart = Math.Max(0.0, _prevDragFixedEndSec - 15.0);
					double newStart = Math.Clamp(sec, minStart, maxStart);
					double newLen = Math.Round(Math.Clamp(_prevDragFixedEndSec - newStart, 2.0, 15.0) * 10.0) / 10.0;
					_effLen = newLen;
					SetEffStart(newStart, seek: allowSeek, scrubBoth: true);
					if (allowSeek)
					{
						_lastPrevScrubSeekAt = now;
					}
				}
				else if (_ptlDrag == 3)
				{
					double newStart = sec - _prevDragGrabOffsetSec;
					SetEffStart(newStart, seek: allowSeek, scrubBoth: true);
					if (allowSeek)
					{
						_lastPrevScrubSeekAt = now;
					}
				}
				else
				{
					SetEffLen(Math.Round(Math.Max(2.0, sec - _effStart) * 10.0) / 10.0);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#140", ex);
		}
	}

	private void PrevTimeline_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (_ptlDrag == 1 || _ptlDrag == 3)
		{
			SeekSourceTo(_effStart, force: true, alsoResult: true);
		}
		else if (_ptlDrag == 2 && UseSelectedRangeBar)
		{
			RefreshCompareBar();
		}
		_ptlDrag = 0;
		try
		{
			PrevTimeline?.ReleasePointerCapture(e.Pointer);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#141", ex);
		}
	}

	private void SetEffLen(double seconds)
	{
		_effLen = seconds;
		ClampEffRange();
		if (_effHasResult)
		{
			_effDirty = true;
		}
		UpdatePreviewDeck();
		if (UseSelectedRangeBar)
		{
			RefreshCompareBar();
		}
	}

	private void SeekSourceTo(double seconds, bool force, bool alsoResult = false)
	{
		try
		{
			if (_effHasResult)
			{
			    // 选区可继续编辑，已交付的对比双流仍以快照为时间原点。
			    seconds = EffectiveOrigStart;
			}
			MediaPlayer mediaPlayer = ((_compareMode || _instantPairActive) ? PreviewPlayer : (_srcPlayer ?? PreviewPlayer))?.MediaPlayer;
			if (mediaPlayer != null)
			{
				mediaPlayer.Pause();
				if (force)
				{
					ApplySeekNow(mediaPlayer, seconds, verify: true);
				}
				else
				{
					RequestSeek(mediaPlayer, seconds, verify: true);
				}
			}
			if (!alsoResult || !_effHasResult || string.IsNullOrEmpty(_effOutPath))
			{
				return;
			}
			MediaPlayer mediaPlayer2 = ((_compareMode || _instantPairActive) ? EffectPlayer : _resPlayer)?.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = mediaPlayer2?.PlaybackSession;
			if (!(mediaPlayer2 != null) || !(mediaPlaybackSession != null) || _cmpSingle)
			{
				return;
			}
			mediaPlayer2.Pause();
			double seconds2 = Math.Clamp(seconds - EffectiveOrigStart, 0.0, Math.Max(0.0, PlaybackLength));
			if (force)
			{
				ApplySeekNow(mediaPlayer2, seconds2, verify: false);
			}
			else
			{
				RequestSeek(mediaPlayer2, seconds2, verify: false);
			}
			if (!_maskSplitActive)
			{
				return;
			}
			MediaPlayer mediaPlayer3 = PreviewPlayer?.MediaPlayer;
			if (mediaPlayer3 != null && (object)mediaPlayer3 != mediaPlayer2)
			{
				mediaPlayer3.Pause();
				if (force)
				{
					ApplySeekNow(mediaPlayer3, seconds2, verify: false);
				}
				else
				{
					RequestSeek(mediaPlayer3, seconds2, verify: false);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#125", ex);
		}
	}

	private bool EnforceSegmentBounds(MediaPlayer? mp, MediaPlaybackSession? se, double pos, bool sourceAxis)
	{
		if (mp == null || se == null || _trimMode)
		{
			return false;
		}
		if (se.PlaybackState != MediaPlaybackState.Playing)
		{
			return false;
		}
		double num = ((PlaybackLength > 0.05) ? PlaybackLength : 0.0);
		if (num <= 0.0)
		{
			return false;
		}
		double segStart = sourceAxis ? EffectiveOrigStart : 0;
		double segEnd = segStart + num;
		long now = Environment.TickCount64;
		if (pos < segStart - 0.35)
		{
			if (now - _origSegLastWrapAt >= 500)
			{
				_origSegLastWrapAt = now;
				try
				{
					se.Position = TimeSpan.FromSeconds(segStart);
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#segLoopA", ex);
				}
			}
			return true;
		}
		if (pos < segEnd - 0.05)
		{
			return false;
		}
		if (_loopSeg)
		{
			if (now - _origSegLastWrapAt >= 700)
			{
				_origSegLastWrapAt = now;
				try
				{
					se.Position = TimeSpan.FromSeconds(segStart);
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#segLoopB", ex2);
				}
			}
			return true;
		}
		mp.Pause();
		OnUiThread(delegate
		{
			SetCmpPlayGlyph(playing: false);
		});
		return true;
	}

	private void LoopSeg_Click(object sender, RoutedEventArgs e)
	{
		_loopSeg = LoopSegBtn?.IsChecked == true;
		// 【2026-11-23 自检修复】双视口由同步时钟统一驱动回卷，禁止独立 IsLoopingEnabled 抢跑导致频闪
		try
		{
			// 单 owner：由同步时钟统一回绕，切开关时也不短暂启用单路原生循环。
			if (BothPlayerL?.MediaPlayer != null) BothPlayerL.MediaPlayer.IsLoopingEnabled = false;
			if (BothPlayerR?.MediaPlayer != null) BothPlayerR.MediaPlayer.IsLoopingEnabled = false;
			if (CmpPlayerBottom?.MediaPlayer != null) CmpPlayerBottom.MediaPlayer.IsLoopingEnabled = false;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#loopSegApply", ex);
		}
		Log(_loopSeg ? "预览:段尾自动循环 开" : "预览:段尾自动循环 关");
	}


	// 【2026-11-19 用户:「色调通透 体检一下都是没有用的 删掉」】
	// 原 HealthBtn_Click 在这里:调 VideoService.ProbeClipHealthAsync 数帧率/黑场/静止段/重复帧,
	// 把 ClipHealthReport.Summary + Findings 写进 HealthText。「体检一下」按钮与结果文字已从
	// VideoView.xaml 移除 ⇒ 这个只有它调用的处理器一并删除(ProbeClipHealthAsync 见另处清理)。
	private void RequestSeek(MediaPlayer? mp, double seconds, bool verify)
	{
		if (!(mp == null) && !(seconds < 0.0))
		{
			SubmitSeek(mp, seconds, verify, immediate: false);
		}
	}

	private void SubmitSeek(MediaPlayer mp, double seconds, bool verify, bool immediate)
	{
		if (!IsActivePreviewPlayer(mp))
		{
			try { _seeks.Clear(mp); } catch { }
			return;
		}
		double beforePos = -1.0;
		try
		{
			beforePos = mp.PlaybackSession.Position.TotalSeconds;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#126", ex);
		}
		if (_seeks.Request(mp, seconds, verify, Environment.TickCount64, beforePos, immediate) == SeekCoalescer.Decision.ApplyNow)
		{
			DoApplySeek(mp, seconds, verify);
		}
		else
		{
			StartSeekTimer();
		}
	}

	private void DoApplySeek(MediaPlayer mp, double seconds, bool verify)
	{
		// 【P2-2】入队前与 Low 回调真正执行时都校验目标播放器仍是当前活跃实例，避免对已摘下/释放的旧播放器 seek。
		if (!IsActivePreviewPlayer(mp))
		{
			try { _seeks.Clear(mp); } catch { }
			return;
		}
		long revision = _seeks.CurrentRevision(mp);
		int generation = _previewLoadGen;
		double 目标 = Math.Max(0.0, seconds);
		// 【2026-11-24】真正的 Position= 不在输入回调里直接做,投到 Low 优先级队列。
		// 用户拖进度条时 ValueChanged 会连发几十次,每次 Position= 都要在 UI 线程同步等
		// 解码器 flush(100~300ms)—— 于是指针按住不动都会"卡"，松手后才一个个补上。
		// 降到 Low 之后,输入、布局、渲染优先级都比它高,拖动过程永远是顺的。
		// 注意:双视口同步由播放器时钟处理，拖动时优先保留用户的最后一次选择。
		if (!base.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, delegate
		{
			if (generation != _previewLoadGen || revision == 0 || revision != _seeks.CurrentRevision(mp)) return;
			if (!IsActivePreviewPlayer(mp))
			{
				try { _seeks.Clear(mp); } catch { }
				return;
			}
			ApplySeekOnUi(mp, 目标, verify);
		}))
		{
			if (IsActivePreviewPlayer(mp))
			{
				ApplySeekOnUi(mp, 目标, verify);
			}
			else
			{
				try { _seeks.Clear(mp); } catch { }
			}
		}
	}

	private void ApplySeekOnUi(MediaPlayer mp, double seconds, bool verify)
	{
		try
		{
			if (!IsActivePreviewPlayer(mp))
			{
				try { _seeks.Clear(mp); } catch { }
				return;
			}
			_seekDoCount++;
			System.Threading.Volatile.Write(ref _seekQuietUntil, Environment.TickCount64 + 250);
			mp.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Max(0.0, seconds));
			if (verify)
			{
				_ = VerifySeekOnceAsync(mp, seconds);
			}
			OnUiThread(RefreshCompareBar);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#127", ex);
		}
	}

	private void FlushPendingSeeks()
	{
		try
		{
			List<SeekCoalescer.Want> list = new List<SeekCoalescer.Want>(8);
			do
			{
				SeekCoalescer.Want? want;
				SeekCoalescer.Want? want2 = (want = _seeks.TakeAnyWant());
				if (!want2.HasValue)
				{
					break;
				}
				list.Add(want.Value);
			}
			while (list.Count < 8);
			foreach (SeekCoalescer.Want item in list)
			{
				if (item.Key is MediaPlayer mp)
				{
					// 双视口的两路不一定都收到 PositionChanged，取当前读数确认上一跳是否已落地。
					try
					{
						if (IsActivePreviewPlayer(mp))
							_seeks.NotePosition(mp, mp.PlaybackSession.Position.TotalSeconds, Environment.TickCount64);
					}
					catch (Exception ex) { QuietWarn("等待定位回报", ex); }
					SubmitSeek(mp, item.Seconds, item.Verify, immediate: true);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#128", ex);
		}
	}

	private void StartSeekTimer()
	{
		try
		{
			if ((object)_seekTimer == null)
			{
				_seekTimer = base.DispatcherQueue.CreateTimer();
			}
			_seekTimer.Interval = TimeSpan.FromMilliseconds(110.0);
			_seekTimer.IsRepeating = false;
			_seekTimer.Tick -= SeekTimer_Tick;
			_seekTimer.Tick += SeekTimer_Tick;
			_seekTimer.Stop();
			_seekTimer.Start();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#129", ex);
		}
	}

	private void NoteSeekMaybeLanded(MediaPlayer? mp, double pos)
	{
		if (!(mp == null))
		{
			if (!_seeks.InFlight(mp, Environment.TickCount64)) return;
			if (_uiQueue?.HasThreadAccess != true)
			{
				long revision = _seeks.CurrentRevision(mp);
				OnUiThread(() =>
				{
					if (_seeks.CurrentRevision(mp) == revision) NoteSeekMaybeLanded(mp, pos);
				});
				return;
			}
			if (!IsActivePreviewPlayer(mp))
			{
				try { _seeks.Clear(mp); } catch { }
				return;
			}
			SeekCoalescer.LandResult landResult = _seeks.NotePosition(mp, pos, Environment.TickCount64);
			if (landResult.Landed && landResult.FirstReport)
			{
				LogPerf($"定位到 {landResult.Target:0.##}s", landResult.ElapsedMs);
			}
			if (landResult.HasPending)
			{
				FlushPendingSeeks();
			}
		}
	}

	private void SeekTimer_Tick(object? sender, object e)
	{
		try
		{
			_seekTimer?.Stop();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#130", ex);
		}
		FlushPendingSeeks();
	}

	private void PlayWatchBegin(string tag)
	{
		_playTag = tag;
		_playT0 = Environment.TickCount64;
		_playT1 = 0L;
		_playT2 = 0L;
		_playWatch = true;
		PlayWatchArmFirstFrame();
	}

	private void PlayWatchArmFirstFrame()
	{
		PlayWatchDisarmFirstFrame();
		_frameLogged = false;
		_frameWatchDeadline = _playT0 + 5000;
		for (int i = 0; i < 4; i++)
		{
			_framePos0[i] = -1.0;
			try
			{
				_framePos0[i] = FrameWatchSession(i)?.Position.TotalSeconds ?? (-1.0);
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#131", ex);
			}
		}
		try
		{
			_frameTick = delegate
			{
				try
				{
					long tickCount = Environment.TickCount64;
					if (tickCount > _frameWatchDeadline || _frameLogged)
					{
						PlayWatchDisarmFirstFrame();
					}
					else
					{
						for (int j = 0; j < 4; j++)
						{
							double num;
							try
							{
								num = FrameWatchSession(j)?.Position.TotalSeconds ?? (-1.0);
							}
							catch
							{
								continue;
							}
							if (!(num < 0.0) && !(_framePos0[j] < 0.0) && num > _framePos0[j] + 0.001)
							{
								_frameLogged = true;
								AppLogger.Info($"[性能] {_playTag}:④点下去→位置开始前进 {tickCount - _playT0} ms(第 {j + 1} 条播放器;" + "这个分辨率是 ~16ms —— ③ 那条受 PositionChanged 200~250ms 节拍限制,只能当地板看)");
								PlayWatchDisarmFirstFrame();
								break;
							}
						}
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#132", ex2);
				}
			};
			CompositionTarget.Rendering += _frameTick;
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#133", ex3);
		}
	}

	private MediaPlaybackSession? FrameWatchSession(int i)
	{
		return ((MediaPlayer)(i switch
		{
			0 => EffectPlayer?.MediaPlayer, 
			1 => PreviewPlayer?.MediaPlayer, 
			2 => CmpPlayerTop?.MediaPlayer, 
			_ => CmpPlayerBottom?.MediaPlayer, 
		}))?.PlaybackSession;
	}

	private void PlayWatchDisarmFirstFrame()
	{
		if (_frameTick != null)
		{
			try
			{
				CompositionTarget.Rendering -= _frameTick;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#134", ex);
			}
			_frameTick = null;
		}
	}

	private void PlayWatchAfterApiCall()
	{
		if (_playWatch)
		{
			_playT1 = Environment.TickCount64;
			long num = _playT1 - _playT0;
			if (num > 30)
			{
				AppLogger.Info($"[性能] {_playTag}:①点下去→API 返回 {num} ms(素材 {_cmpLoadedW}×{_cmpLoadedH})");
			}
		}
	}

	private void PlayWatchStep(string what)
	{
		if (_playWatch)
		{
			long num = Environment.TickCount64 - _playT0;
			if (num > 30)
			{
				AppLogger.Info($"[性能] {_playTag}:· 起播分步[{what}] 累计 {num} ms");
			}
		}
	}

	private string MpName(MediaPlayer? mp)
	{
		try
		{
			if (mp == null)
			{
				return "null";
			}
			if ((object)mp == EffectPlayer?.MediaPlayer)
			{
				return "EffectPlayer";
			}
			if ((object)mp == PreviewPlayer?.MediaPlayer)
			{
				return "PreviewPlayer";
			}
			if ((object)mp == CmpPlayerTop?.MediaPlayer)
			{
				return "CmpPlayerTop";
			}
			if ((object)mp == CmpPlayerBottom?.MediaPlayer)
			{
				return "CmpPlayerBottom";
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#135", ex);
		}
		return "?";
	}

	private void PlayWatchStateChanged()
	{
		if (_playWatch && _playT1 != 0L)
		{
			_playT2 = Environment.TickCount64;
			long num = _playT2 - _playT1;
			if (num > 30)
			{
				AppLogger.Info($"[性能] {_playTag}:②API 返回→状态变 {num} ms(共 {_playT2 - _playT0} ms,素材 {_cmpLoadedW}×{_cmpLoadedH})");
			}
		}
	}

	private void PlayWatchPositionMoved()
	{
		if (_playWatch && _playT2 != 0L)
		{
			_playWatch = false;
			long num = Environment.TickCount64 - _playT2;
			if (num > 30)
			{
				AppLogger.Info($"[性能] {_playTag}:③状态变→画面开始走 {num} ms(点下去到出画面共 {Environment.TickCount64 - _playT0} ms)");
			}
		}
	}

	private void ApplySeekNow(MediaPlayer mp, double seconds, bool verify)
	{
		if (!(mp == null) && !(seconds < 0.0))
		{
			SubmitSeek(mp, seconds, verify, immediate: true);
		}
	}

	private static void LogPerf(string what, long ms)
	{
		if (ms > 400)
		{
			AppLogger.Info($"[性能] {what} 落地耗时 {ms} ms");
		}
	}

	private async Task VerifySeekOnceAsync(MediaPlayer mp, double target)
	{
		try
		{
			long revision = _seeks.CurrentRevision(mp);
			int generation = _previewLoadGen;
			long view = _viewGen;
			var source = mp.Source;
			await Task.Delay(180);
			if (generation != _previewLoadGen || view != _viewGen || _cmpSeekDrag ||
				!IsPreviewOverlayActive || !_seeks.CanVerify(mp, revision) ||
				!IsActivePreviewPlayer(mp) || !ReferenceEquals(source, mp.Source)) return;

			// 在播时 180ms 的前进是正常播放，不能把它当成定位失败再拉回旧帧。
			var session = mp.PlaybackSession;
			if (session.PlaybackState == MediaPlaybackState.Paused &&
				Math.Abs(session.Position.TotalSeconds - target) > 0.15)
				session.Position = TimeSpan.FromSeconds(target);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#136", ex);
		}
	}

	private void UpdatePreviewDeck()
	{
		if (EffectRunBtn != null)
		{
			string text = ((_effDuration > 0.1) ? $"预览 {EffTime(_effStart)} ~ {EffTime(_effStart + _effRealLen)} · 共 {_effRealLen:0.#} 秒" : $"预览 {EffTime(_effStart)} 起 {_effRealLen:0.#} 秒");
			if (_effHasResult && _effDirty)
				text = $"当前结果 {EffTime(_effResultStart)} ~ {EffTime(_effResultStart + _effResultLen)} · 待生成 {EffTime(_effStart)} ~ {EffTime(_effStart + _effRealLen)}";
			// 【阶段5 · 2026-12-03】判定按契约保留（PreviewPageContractTests 逐字钉住），
			// 但用户已要求不再显示「素材只有…这一段就是整段」⇒ 只用于不可见的无障碍名称，不进可见文案。
			bool isWholeClip = _effDuration > 0.1 && _effDuration < 15.5 && _effRealLen >= _effDuration - 0.05;
			if (EffectRangeText != null)
			{
				EffectRangeText.Text = text;
				Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(EffectRangeText, isWholeClip ? "整段素材范围" : "选段范围");
			}
			LayoutPrevTimeline();
			EffectRunBtn.Content = (_effHasResult ? "重新生成" : "生成预览");
			EffectRunBtn.IsEnabled = CanRunPreview;
			if (PendingQuickRunBtn != null) PendingQuickRunBtn.IsEnabled = CanRunPreview;
			const string noWork = "请至少启用一项处理（超分、补帧、去重或运动模糊）";
			if (!HasVideoWork) PreviewDeckStatus(noWork);
			else if (EffectStatusText?.Text == noWork) PreviewDeckStatus(_effHasResult ? "可以重新生成预览" : "可以生成预览");
			if (SavePreviewBtn != null)
			{
				SavePreviewBtn.IsEnabled = _effHasResult && !_effBusy && !_savingPreview && !string.IsNullOrEmpty(_effOutPath);
			}
			if (EffectDirtyHint != null)
			{
				EffectDirtyHint.Visibility = ((!_effDirty || !_effHasResult || _effBusy) ? Visibility.Collapsed : Visibility.Visible);
			}
		}
	}

	private static async Task RunFfmpegQuietAsync(string args, int timeoutMs, CancellationToken ct)
	{
		_ = 1;
		try
		{
			ProcessStartInfo startInfo = new ProcessStartInfo(VideoService.FfmpegPath, args)
			{
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardError = true,
				RedirectStandardOutput = true
			};
			await VideoService.RunProbeAsync(startInfo, timeoutMs, ct);
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#thumbFfmpeg", ex2);
		}
	}

	private static void BuildTicksInto(Canvas canvas, double width, double span)
	{
		try
		{
			if (canvas == null)
			{
				return;
			}
			canvas.Children.Clear();
			double num = width - 12.0;
			if (!(num <= 40.0))
			{
				span = Math.Max(0.5, span);
				double num2 = new double[14]
				{
					0.5, 1.0, 2.0, 5.0, 10.0, 15.0, 30.0, 60.0, 120.0, 300.0,
					600.0, 900.0, 1800.0, 3600.0
				}.FirstOrDefault((double s) => span / s <= 8.0, 3600.0);
				for (double num3 = 0.0; num3 <= span + 0.001; num3 += num2)
				{
					TextBlock textBlock = new TextBlock
					{
						Text = EffTime(num3),
						FontSize = 10.0,
						Opacity = 0.5
					};
					Canvas.SetLeft(textBlock, 6.0 + num3 / span * num - 14.0);
					Canvas.SetTop(textBlock, 0.0);
					canvas.Children.Add(textBlock);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#138", ex);
		}
	}

	private void BuildPrevTicks()
	{
		if (PrevTicks != null && PrevTimeline != null)
		{
			BuildTicksInto(PrevTicks, PrevTimeline.ActualWidth, _effTimelineSpan);
		}
	}

	private static string EffTime(double s)
	{
		return TimeSpan.FromSeconds(Math.Max(0.0, s)).ToString("mm\\:ss\\.f");
	}

	private void PreviewViewRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_viewSyncing)
		{
			if (PreviewViewRadios != null && PreviewViewRadios.SelectedIndex >= 0)
			{
				_previewViewMode = Math.Clamp(PreviewViewRadios.SelectedIndex, 0, 3);
			}
			ApplyPreviewView();
			if (_keepZoomOnce)
			{
				_keepZoomOnce = false;
			}
			else
			{
				ResetZoomForNewContent();
			}
		}
	}


	private static string FormatFriendlyPendingStage(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return "处理中";
		}
		string s = raw.Trim();
		// 过滤冗长的内部技术调试文案，只给用户呈现简洁明确的阶段说明
		if (s.Contains("智能检测", StringComparison.Ordinal) || s.Contains("去重", StringComparison.Ordinal) || s.Contains("重复帧", StringComparison.Ordinal))
		{
			return "去重分析中";
		}
		if (s.Contains("转场", StringComparison.Ordinal))
		{
			return "转场检测中";
		}
		if (s.Contains("对齐原片", StringComparison.Ordinal))
		{
			return "对齐原片时间轴";
		}
		if (s.Contains("编码", StringComparison.Ordinal) || s.Contains("封装", StringComparison.Ordinal) || s.Contains("合并", StringComparison.Ordinal))
		{
			return "视频编码封装中";
		}
		if (s.Contains("拆帧", StringComparison.Ordinal) || s.Contains("解帧", StringComparison.Ordinal))
		{
			return "正在解析视频帧";
		}
		if (s.Contains("层批", StringComparison.Ordinal) || s.Contains("补帧", StringComparison.Ordinal))
		{
			return "AI 补帧处理中";
		}
		if (s.Contains("批大小", StringComparison.Ordinal) || s.Contains("批按段切", StringComparison.Ordinal) || s.Contains("批按块切", StringComparison.Ordinal) || s.Contains("临时盘", StringComparison.Ordinal))
		{
			return "正在准备渲染管线";
		}
		// 去掉括号内的冗余补充信息，并限制长度防止挤压
		string clean = Regex.Replace(s, "[（(][^）)]*[）)]", "").Trim();
		if (clean.Length > 24)
		{
			clean = clean.Substring(0, 23) + "…";
		}
		return string.IsNullOrEmpty(clean) ? "处理中" : clean;
	}

	/// <summary>
	/// 同步右侧/居中「尚未生成对比预览」卡片状态：处理中实时显示百分比进度条与阶段说明，空闲时显示一键生成入口。
	/// </summary>
	private void SetEffectProgress(int pct)
	{
		try
		{
			double v = Math.Clamp(pct, 0.0, 100.0);
			if (EffectProgress != null) EffectProgress.Value = v;
			if (PendingProgressBar != null) PendingProgressBar.Value = v;
			string text = $"{Math.Round(v):0}%";
			if (PendingProgressText != null) PendingProgressText.Text = text;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#setEffectProgress", ex);
		}
	}

	private void UpdatePendingCardState(bool busy, double? pct = null, string? stage = null)
	{
		try
		{
			if (PendingRing != null)
			{
				PendingRing.IsActive = busy;
				PendingRing.Visibility = (busy ? Visibility.Visible : Visibility.Collapsed);
			}
			if (PendingIcon != null)
			{
				PendingIcon.Visibility = (busy ? Visibility.Collapsed : Visibility.Visible);
			}
			if (PendingTitleText != null)
			{
				PendingTitleText.Text = (busy ? "正在生成对比预览" : "尚未生成对比预览");
			}
			if (PendingSubText != null)
			{
				PendingSubText.Visibility = (busy ? Visibility.Collapsed : Visibility.Visible);
			}
			if (PendingProgressPanel != null)
			{
				PendingProgressPanel.Visibility = (busy ? Visibility.Visible : Visibility.Collapsed);
			}
			if (PendingQuickRunBtn != null)
			{
				PendingQuickRunBtn.Visibility = (busy ? Visibility.Collapsed : Visibility.Visible);
				// 【P2-4】与主「生成预览」按钮共用同一时长/忙碌守卫，短素材卡片按钮不再可绕过。
				PendingQuickRunBtn.IsEnabled = !busy && CanRunPreview;
			}
			if (busy)
			{
				double clamped = Math.Clamp(pct ?? (EffectProgress?.Value ?? 0.0), 0.0, 100.0);
				if (PendingProgressBar != null)
				{
					PendingProgressBar.Value = clamped;
				}
				if (PendingProgressText != null)
				{
					PendingProgressText.Text = $"{Math.Round(clamped):0}%";
				}
				if (PendingStageText != null && !string.IsNullOrWhiteSpace(stage))
				{
					PendingStageText.Text = FormatFriendlyPendingStage(stage);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#pendingCard", ex);
		}
	}

	/// <summary>
	/// 未生成成片时的「左右」视图：让右半暗幕+引导卡与可拖动分割线/圆点握把 0 误差联动，
	/// 并同步更新原片 PreviewPlayerHost.Clip 贴合蓝线，彻底消除滑条拖动后的黑缝。
	/// </summary>
	private void SyncPendingSplitColumn()
	{
		try
		{
			bool hasResult = _effHasResult || !string.IsNullOrEmpty(_effOutPath);
			if (_trimMode || hasResult || _previewViewMode != 3 || PendingSpacerCol == null)
			{
				return;
			}
			double aw = PlayerArea?.ActualWidth ?? 0.0;
			if (aw <= 40.0)
			{
				PendingSpacerCol.Width = new GridLength(1.0, GridUnitType.Star);
				if (PendingRightCol != null) PendingRightCol.Width = new GridLength(1.0, GridUnitType.Star);
				return;
			}
			double ratio = Math.Clamp(_compareSplit, 0.05, 0.95);
			double screenX = Math.Round(aw * ratio);
			PendingSpacerCol.Width = new GridLength(screenX);
			if (PendingRightCol != null)
			{
				PendingRightCol.Width = new GridLength(1.0, GridUnitType.Star);
			}
			if (PreviewPlayerHost != null)
			{
				PreviewPlayerHost.ClearValue(FrameworkElement.WidthProperty);
				PreviewPlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
				var (paneW, paneH) = ContentSize();
				if (paneW > 8.0 && paneH > 8.0)
				{
					double z = Math.Max(1.0, ZoomScroll?.ZoomFactor ?? _zoomZ);
					double offX = ((z > 1.001) ? (ZoomScroll?.HorizontalOffset ?? _panX) : 0.0);
					double clipX = Math.Clamp((offX + screenX) / z, 1.0, paneW);
					if ((object)_playerClip == null)
					{
						_playerClip = new RectangleGeometry();
					}
					_playerClip.Rect = new Rect(0.0, 0.0, clipX, Math.Round(paneH));
					PreviewPlayerHost.Clip = _playerClip;
					_baseClipPrev = _playerClip.Rect;
				}
			}
			PlaceSplitter(screenX);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#pendingSplitCol", ex);
		}
	}

	/// <summary>
	/// 切换视图前捕获当前正在播放的相对秒数（0..PlaybackLength）与播放态，确保切到任何视角都无缝接力、不倒退回 0 秒。
	/// </summary>
	private void CaptureCurrentPreviewPosition(int prevMode, bool hasResult, out double relSec, out bool isPlaying)
	{
		relSec = 0.0;
		isPlaying = true;
		try
		{
			if (!hasResult || prevMode < 0)
			{
				return;
			}
			double span = Math.Max(0.2, PlaybackLength);
			if (prevMode == 2 && _bothMode)
			{
				isPlaying = _bothUserPlaying;
				MediaPlaybackSession? sr = BothPlayerR?.MediaPlayer?.PlaybackSession;
				MediaPlaybackSession? sl = BothPlayerL?.MediaPlayer?.PlaybackSession;
				double pos = (sr != null && sr.NaturalDuration.TotalSeconds > 0.05)
					? sr.Position.TotalSeconds
					: Math.Max(0.0, (sl?.Position.TotalSeconds ?? EffectiveOrigStart) - EffectiveOrigStart);
				relSec = Math.Clamp(pos, 0.0, Math.Max(0.0, span - 0.02));
				return;
			}
			if (_instantPairActive || prevMode == 3)
			{
				MediaPlaybackSession? se = EffectPlayer?.MediaPlayer?.PlaybackSession;
				MediaPlaybackSession? sp = PreviewPlayer?.MediaPlayer?.PlaybackSession;
				if (se != null && se.NaturalDuration.TotalSeconds > 0.05)
				{
					relSec = Math.Clamp(se.Position.TotalSeconds, 0.0, Math.Max(0.0, span - 0.02));
					isPlaying = se.PlaybackState == MediaPlaybackState.Playing || _cmpUserPlaying;
					return;
				}
				if (sp != null && sp.NaturalDuration.TotalSeconds > 0.05)
				{
					relSec = Math.Clamp(sp.Position.TotalSeconds - EffectiveOrigStart, 0.0, Math.Max(0.0, span - 0.02));
					isPlaying = sp.PlaybackState == MediaPlaybackState.Playing || _cmpUserPlaying;
					return;
				}
			}
			MediaPlaybackSession? active = ActiveBarSession();
			if (active != null && active.NaturalDuration.TotalSeconds > 0.05)
			{
				double raw = active.Position.TotalSeconds;
				relSec = Math.Clamp((prevMode == 0 && !HasAlignedOrigClip) ? (raw - PlaybackStart) : raw, 0.0, Math.Max(0.0, span - 0.02));
				isPlaying = active.PlaybackState == MediaPlaybackState.Playing;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#capturePos", ex);
		}
	}

	private void SyncInstantPairPositionAndState(double relSec, bool play)
	{
		try
		{
			double span = Math.Max(0.2, PlaybackLength);
			double clampedRel = Math.Clamp(relSec, 0.0, Math.Max(0.0, span - 0.02));
			double origTarget = EffectiveOrigStart + clampedRel;
			MediaPlayer? mpOrig = PreviewPlayer?.MediaPlayer;
			MediaPlayer? mpEff = EffectPlayer?.MediaPlayer;
			if (mpOrig != null)
			{
				mpOrig.IsLoopingEnabled = false;
				mpOrig.Position = TimeSpan.FromSeconds(origTarget);
				if (play) mpOrig.Play(); else mpOrig.Pause();
			}
			if (mpEff != null)
			{
				mpEff.IsLoopingEnabled = false;
				mpEff.Position = TimeSpan.FromSeconds(clampedRel);
				if (play) mpEff.Play(); else mpEff.Pause();
			}
			_cmpUserPlaying = play;
			SetCmpPlayGlyph(play);
			_cmpSeekSync = true;
			try
			{
				if (CmpSeek != null)
				{
					CmpSeek.Value = Math.Clamp(clampedRel / span * 100.0, 0.0, 100.0);
				}
				if (CmpTime != null)
				{
					CmpTime.Text = EffTime(clampedRel) + " / " + EffTime(span);
				}
			}
			finally
			{
				_cmpSeekSync = false;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#syncInstantPair", ex);
		}
	}

	private void ApplyPreviewView()
	{
		try
		{
			if (_trimMode)
			{
				return;
			}
			// 【P1-1 防御】任何入口下只要旧结果不属于当前素材（_effForPath 为空或不匹配），先强制清理再按无结果态渲染。
			if ((_effHasResult || !string.IsNullOrEmpty(_effOutPath))
				&& (string.IsNullOrEmpty(_effForPath) || _previewItem == null
					|| !string.Equals(_effForPath, _previewItem.Path, StringComparison.OrdinalIgnoreCase)))
			{
				AppLogger.Warn($"[预览] 结果归属不匹配，强制清理旧预览: resultFor={_effForPath ?? "(null)"} · current={_previewItem?.Path ?? "(null)"}");
				CleanupEffectResult();
			}
			// 【P1-2 防御】预览层不可见或页面未加载时，绝不启动 ApplyBothMode/ApplySplitMode 或任何播放器 Play()。
			if (!IsPreviewOverlayActive)
			{
				AppLogger.Info("[预览] 预览页不可见或页面未加载，跳过 ApplyPreviewView");
				return;
			}
			int num = Math.Clamp(_previewViewMode, 0, 3);
			int lastViewMode = _lastViewMode;
			bool flag = _effHasResult || !string.IsNullOrEmpty(_effOutPath);
			bool wasInstantPair = _instantPairActive;
			if (flag && lastViewMode >= 0 && lastViewMode != num && !_effAutoPlay)
			{
				CaptureCurrentPreviewPosition(lastViewMode, flag, out double capRel, out bool capPlay);
				_pendingResumeRelSec = capRel;
				_pendingResumePlaying = capPlay;
				_hasPendingResume = true;
			}
			else if (_effAutoPlay)
			{
				_pendingResumeRelSec = 0.0;
				_pendingResumePlaying = true;
				_hasPendingResume = false;
			}
			BindViewPlayers(num);
			_viewGen++;
			_seeks.ClearAll();
			_seekTimer?.Stop();
			_cmpSeekDrag = false;
			ResetPairPositionHistory();
			long viewGen = _viewGen;
			bool flag2 = num == 3;
			_zmWant = false;
			_zmWantPath = _cmpClipPath;
			_compareMode = num == 2 || num == 3;
			// 有成片时，原片(0)/效果(1)/左右(3)共用常驻同步双流，实现 0ms 图层瞬切、绝不卡住不倒退
			bool useInstantPair = !_trimMode && flag && (num == 0 || num == 1 || num == 3);
			_instantPairActive = useInstantPair;
			bool seamlessInstantSwitch = useInstantPair && wasInstantPair && (lastViewMode == 0 || lastViewMode == 1 || lastViewMode == 3)
				&& !string.IsNullOrEmpty(_previewLoadedPath) && string.Equals(_effLoadedPath, _effOutPath, StringComparison.OrdinalIgnoreCase);
			UpdatePreviewLoadWarn();
			string effectiveOrig = EffectiveOrigSourcePath;
			_twoFileWant = flag2 && flag && !string.IsNullOrWhiteSpace(effectiveOrig) && !string.IsNullOrEmpty(_effOutPath);
			_twoFileSrc = effectiveOrig;
			_twoFileProc = _effOutPath;
			try
			{
				AppLogger.Info($"[视图] 切到 {num}: 成片路径={_effOutPath ?? "(null)"} · 有成片={flag} · 瞬切双流={useInstantPair}(无缝={seamlessInstantSwitch}) · 对齐原片={HasAlignedOrigClip}");
			}
			catch
			{
			}
			bool flag3 = false;
			ApplyTimelineController(flag3 && _compareMode);
			string text2 = ((!flag2) ? _cmpClipPath : (flag3 ? _cmpSegPath : _cmpSplitPath));
			bool flag4 = ((!flag2) ? _cmpClipReady : (flag3 || _cmpSplitReady));
			_cmpSingle = _compareMode && !_dividerDrag && flag4 && !string.IsNullOrEmpty(text2) && File.Exists(text2) && !flag3 && !_twoFileWant;
			// 【2026-11-24 用户确认】只有「左右对比」需要拖这条线 —— 那条线就是左右两半的
			// 分界。「两者同时」是两个各自完整的视口并排摆在左右(像两个人的画并排挂),
			// 本来就各占一半、不需要调整比例,给它一条可拖的线纯属多余。
			bool flag5 = _compareMode && flag2;
			// 未生成成片时：「两者(2)」把原片缩成左半双屏并排样式；「左右(3)」保持整幅居中原片，右半由半透明暗幕+卡片覆盖
			_origHalfLeft = (num == 2) && !flag;
			ApplyOriginalHalfScale(_origHalfLeft);
			SyncPreviewSegmentedUi(num);
			if (EffectPlayerHint != null)
			{
				EffectPlayerHint.Visibility = Visibility.Collapsed;
			}
			if (EffectPendingHost != null)
			{
				bool showPending = !_trimMode && !flag && (num == 1 || _compareMode);
				EffectPendingHost.Visibility = (showPending ? Visibility.Visible : Visibility.Collapsed);
				if (PendingSpacerCol != null)
				{
					if (num == 2)
					{
						PendingSpacerCol.Width = new GridLength(1.0, GridUnitType.Star);
						if (PendingRightCol != null) PendingRightCol.Width = new GridLength(1.0, GridUnitType.Star);
					}
					else if (num == 3 && !flag)
					{
						SyncPendingSplitColumn();
					}
					else
					{
						PendingSpacerCol.Width = new GridLength(0.0);
						if (PendingRightCol != null) PendingRightCol.Width = new GridLength(1.0, GridUnitType.Star);
					}
				}
				if (PendingRightVeil != null)
				{
					PendingRightVeil.Visibility = ((showPending && num == 3) ? Visibility.Visible : Visibility.Collapsed);
				}
				if (PendingHalfDivider != null)
				{
					// 「两者」无成片用静态中线；「左右」直接使用可拖动 CompareSplitter + CmpSplitHandle，避免两条线重影
					PendingHalfDivider.Visibility = ((showPending && num == 2) ? Visibility.Visible : Visibility.Collapsed);
				}
				UpdatePendingCardState(_effBusy, EffectProgress?.Value, EffectStatusText?.Text);
			}
			bool compareMode = _compareMode;
			if (CmpPlayerHostTop != null)
			{
				CmpPlayerHostTop.Visibility = ((compareMode || useInstantPair || num != 0) ? Visibility.Collapsed : Visibility.Visible);
			}
			if (CmpPlayerHostBottom != null)
			{
				CmpPlayerHostBottom.Visibility = ((!(!compareMode && !useInstantPair && num == 1 && flag)) ? Visibility.Collapsed : Visibility.Visible);
			}
			if (PreviewPlayerHost != null)
			{
				bool showOrig = useInstantPair || (compareMode && (!flag || (num == 3 && !_cmpSingle)));
				PreviewPlayerHost.Visibility = (showOrig ? Visibility.Visible : Visibility.Collapsed);
				PreviewPlayerHost.Opacity = ((useInstantPair && num == 1) ? 0.0 : 1.0);
				if (!flag && _previewItem != null && File.Exists(_previewItem.Path))
				{
					MediaPlayerElement? origEl = compareMode ? PreviewPlayer : (num == 0 ? _srcPlayer : null);
					if (origEl != null && origEl.Source == null)
					{
						try
						{
							origEl.Source = MediaSource.CreateFromUri(new Uri(_previewItem.Path));
							if (origEl.MediaPlayer != null && PlaybackStart > 0.05)
							{
								origEl.MediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(PlaybackStart);
							}
						}
						catch (Exception exSrc)
						{
							QuietWarn("VideoView.xaml.cs#pendingOrigSrc", exSrc);
						}
					}
				}
			}
			if (EffectPlayerHost != null)
			{
				bool showEff = useInstantPair || (compareMode && flag && num != 0);
				EffectPlayerHost.Visibility = (showEff ? Visibility.Visible : Visibility.Collapsed);
				EffectPlayerHost.Opacity = ((useInstantPair && num == 0) ? 0.0 : 1.0);
			}
			if (!useInstantPair)
			{
				if (PreviewPlayerHost != null) PreviewPlayerHost.Opacity = 1.0;
				if (EffectPlayerHost != null) EffectPlayerHost.Opacity = 1.0;
				// 双视口成片态只播 BothPlayerL/R：清掉隐藏 PreviewPlayer 可能仍持有的旧对齐片源，
				// 否则旧 preview_orig_*.mp4 被锁住无法在 keepOld 重生成后删除。
				if (num == 2 && flag && PreviewPlayer != null)
				{
					try { PreviewPlayer.MediaPlayer?.Pause(); } catch { }
					try
					{
						PreviewPlayer.Source = null;
						_previewLoadedPath = null;
					}
					catch (Exception exPrevRelease)
					{
						QuietWarn("VideoView.xaml.cs#prevRelease", exPrevRelease);
					}
				}
			}
			if (compareMode || useInstantPair)
			{
				NormalizeHostGeometry(CmpPlayerHostTop);
				NormalizePlayerElement(CmpPlayerTop);
				NormalizeHostGeometry(CmpPlayerHostBottom);
				NormalizePlayerElement(CmpPlayerBottom);
				if (useInstantPair && num != 3)
				{
					if (PreviewPlayerHost != null) PreviewPlayerHost.Clip = null;
					if (EffectPlayerHost != null) EffectPlayerHost.Clip = null;
					if (PlayerArea != null) PlayerArea.Clip = null;
				}
			}
			else
			{
				NormalizeHostGeometry(PreviewPlayerHost);
				NormalizePlayerElement(PreviewPlayer);
				NormalizeHostGeometry(EffectPlayerHost);
				NormalizePlayerElement(EffectPlayer);
				try
				{
					if (PlayerArea != null)
					{
						PlayerArea.Clip = null;
					}
				}
				catch (Exception ex4)
				{
					QuietWarn("VideoView.xaml.cs#146", ex4);
				}
			}
			if (CompareSplitter != null)
			{
				// 「左右」视图无论是否已生成成片都显示可拖动滑条与圆点握把（未生成时联动右半暗幕与引导卡）
				CompareSplitter.Visibility = ((!flag2) ? Visibility.Collapsed : Visibility.Visible);
				// 【2026-11-24】线固定 3px 视觉宽。原来可拖时把它拉到 28px 当命中区用,
				// 结果拖起来像一根粗柱子;命中区交给 32px 的 CmpSplitHandle,线本身只负责好看。
				CompareSplitter.IsHitTestVisible = flag5;
				CompareSplitter.Width = 3.0;
				if (CmpSplitHandle != null)
				{
					CmpSplitHandle.Visibility = ((!flag5) ? Visibility.Collapsed : Visibility.Visible);
				}
				// 宽度变了,重新摆一次才不会被「宽度/2」的老偏移顶偏。
				if (flag2 && !flag)
				{
					SyncPendingSplitColumn();
				}
				else if (flag2)
				{
					MoveSplitVisual(_splitterContentX);
				}
			}
			if (CmpLabelLeft != null)
			{
				CmpLabelLeft.Visibility = ((!_compareMode && num != 0) ? Visibility.Collapsed : Visibility.Visible);
			}
			if (CmpLabelRight != null)
			{
				CmpLabelRight.Visibility = ((!_compareMode && num != 1) ? Visibility.Collapsed : Visibility.Visible);
			}
			UpdateCompareLabels();
			if (CmpBuildingText != null)
			{
				CmpBuildingText.Visibility = Visibility.Collapsed;
			}
			_barOnOriginal = (num == 0 && !useInstantPair) || (_compareMode && !flag);
			MediaPlayer mediaPlayer = (_trimMode ? PreviewPlayer.MediaPlayer : (useInstantPair ? EffectPlayer.MediaPlayer : (_compareMode ? (flag ? EffectPlayer.MediaPlayer : PreviewPlayer.MediaPlayer) : ((!_barOnOriginal) ? _resPlayer?.MediaPlayer : _srcPlayer?.MediaPlayer))));
			_barSession = mediaPlayer?.PlaybackSession;
			CacheBarPlayer(mediaPlayer);
			_origMpCache = ((_compareMode || useInstantPair) ? PreviewPlayer.MediaPlayer : _srcPlayer?.MediaPlayer);
			_origSessionCache = _origMpCache?.PlaybackSession;
			HideBuiltInTransportControls();
			EnsureBarSync();
			RefreshCompareBar();
			ApplyMuteState();
			if (CompareBar != null)
			{
				ShowCompareBarTemporarily();
				UpdateRateButtons();
			}
			if (EffectPlayerHint != null)
			{
				if (num == 0 || flag)
				{
					EffectPlayerHint.Visibility = Visibility.Collapsed;
				}
				else
				{
					EffectPlayerHint.Text = (_compareMode ? "这一半会显示处理后的效果\n先点下面的「生成预览」跑出结果,再回来看对比" : "点下面「生成预览」,处理结果会在这里播放");
					// 有 EffectPendingHost 精致引导卡时不再叠显示旧纯文本提示，避免文字与卡片重叠闪烁
					EffectPlayerHint.Visibility = ((EffectPendingHost != null) ? Visibility.Collapsed : Visibility.Visible);
				}
			}
			if (!flag && num != 0)
			{
				EffectPlayerHost.Visibility = Visibility.Collapsed;
			}
			try
			{
				if (!_compareMode && num == 1 && flag)
				{
					LogResultNativeResolution();
				}
			}
			catch (Exception ex5)
			{
				QuietWarn("VideoView.xaml.cs#147", ex5);
			}
			bool effAutoPlay = _effAutoPlay;
			bool needInstantPairLoad = false;
			if (useInstantPair)
			{
				// 常驻同步双流：原片与成片各加载一次后长驻内存，切换原片/效果/左右 0ms 瞬切不重新装片
				if (!string.IsNullOrEmpty(effectiveOrig) && File.Exists(effectiveOrig) && !string.Equals(_previewLoadedPath, effectiveOrig, StringComparison.OrdinalIgnoreCase))
				{
					PreviewPlayer.Source = MediaSource.CreateFromUri(new Uri(effectiveOrig));
					_previewLoadedPath = effectiveOrig;
					RecacheMediaRefs("常驻瞬切双流装原片后");
					needInstantPairLoad = true;
				}
				if (!string.IsNullOrEmpty(_effOutPath) && File.Exists(_effOutPath) && !string.Equals(_effLoadedPath, _effOutPath, StringComparison.OrdinalIgnoreCase))
				{
					double resumeT = (_hasPendingResume ? _pendingResumeRelSec : 0.0);
					bool resumePlay = (_hasPendingResume ? _pendingResumePlaying : true);
					_effLoadedPath = _effOutPath;
					LoadEffectSource(_effOutPath, resumeT, resumePlay || _effAutoPlay);
					needInstantPairLoad = true;
				}
				if (!seamlessInstantSwitch || needInstantPairLoad)
				{
					double resumeT = (_hasPendingResume ? _pendingResumeRelSec : 0.0);
					bool resumePlay = (_hasPendingResume ? _pendingResumePlaying : true);
					if (needInstantPairLoad)
						_ = ResumeLoadedPairAsync(viewGen, resumeT);
					else
						SyncInstantPairPositionAndState(resumeT, resumePlay);
				}
			}
			else if (!_compareMode)
			{
				if (num == 0 && _previewItem != null && CmpPlayerTop != null && !string.Equals(_srcLoadedPath, _previewItem.Path, StringComparison.OrdinalIgnoreCase))
				{
					Stopwatch stopwatch = Stopwatch.StartNew();
					CmpPlayerTop.Source = MediaSource.CreateFromUri(new Uri(_previewItem.Path));
					_srcLoadedPath = _previewItem.Path;
					stopwatch.Stop();
					Log($"[性能] 切视图装片耗时 {stopwatch.ElapsedMilliseconds} ms(源文件 → 看原片专用播放器)");
					StartPlaybackWhenReady(CmpPlayerTop, _previewItem.Path, 0, viewGen);
				}
				if (num == 1 && flag && !string.IsNullOrEmpty(_effOutPath) && CmpPlayerBottom != null && !string.Equals(_resLoadedPath, _effOutPath, StringComparison.OrdinalIgnoreCase))
				{
					Stopwatch stopwatch2 = Stopwatch.StartNew();
					PreviewBusy(on: true, "ApplyPreviewView");
					CmpPlayerBottom.Source = MediaSource.CreateFromUri(new Uri(_effOutPath));
					ResetZoomForNewContent();
					_resLoadedPath = _effOutPath;
					stopwatch2.Stop();
					Log($"[性能] 切视图装片耗时 {stopwatch2.ElapsedMilliseconds} ms(成片 → 看处理效果专用播放器)");
					StartPlaybackWhenReady(CmpPlayerBottom, _effOutPath, 0, viewGen);
				}
			}
			else if (!flag && _previewItem != null && !string.Equals(_previewLoadedPath, _previewItem.Path, StringComparison.OrdinalIgnoreCase))
			{
				PreviewPlayer.Source = MediaSource.CreateFromUri(new Uri(_previewItem.Path));
				_previewLoadedPath = _previewItem.Path;
				PreviewBusy(false, "没结果时的对比视图(没有要加载的成片)");
				RecacheMediaRefs("没结果时的对比视图装原片后");
			}
			if (_compareMode && flag && !useInstantPair)
			{
				bool flag6 = false;
				string text3 = (flag6 ? _cmpClipPath : (_cmpSingle ? text2 : _effOutPath));
				if (!string.IsNullOrEmpty(text3) && text3 != _effLoadedPath)
				{
					double seekTo = 0.0;
					bool flag7 = false;
					try
					{
						MediaPlaybackSession mediaPlaybackSession = EffectPlayer.MediaPlayer?.PlaybackSession;
						if (mediaPlaybackSession != null)
						{
							seekTo = mediaPlaybackSession.Position.TotalSeconds;
							flag7 = mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing;
						}
					}
					catch (Exception ex6)
					{
						QuietWarn("VideoView.xaml.cs#148", ex6);
					}
					if (flag6)
					{
						_cmpLoadedW = _cmpClipW;
						_cmpLoadedH = _cmpClipH;
					}
					else
					{
						_cmpLoadedW = (_cmpSingle ? (flag2 ? _cmpSplitW : _cmpClipW) : 0);
						_cmpLoadedH = (_cmpSingle ? (flag2 ? _cmpSplitH : _cmpClipH) : 0);
					}
					_effLoadedPath = text3;
					Stopwatch stopwatch3 = Stopwatch.StartNew();
					LoadEffectSource(text3, seekTo, flag7 || _effAutoPlay);
					stopwatch3.Stop();
					Log($"[性能] 切视图装片耗时 {stopwatch3.ElapsedMilliseconds} ms" + (flag6 ? "(并排合成片 → 遮罩那两条共用;仅换片时发生)" : "(仅换片时发生)"));
				}
				else if (_cmpSingle && text3 == _effLoadedPath)
				{
					_cmpLoadedW = (flag2 ? _cmpSplitW : _cmpClipW);
					_cmpLoadedH = (flag2 ? _cmpSplitH : _cmpClipH);
				}
			}
			_effAutoPlay = false;
			EnsureBarSync();
			ApplyPlayerClip();
			SetCompareSync(_compareMode || useInstantPair);
			if ((_compareMode || useInstantPair) && !_cmpSingle && !seamlessInstantSwitch)
			{
				_cmpUserPlaying = (_hasPendingResume ? _pendingResumePlaying : true);
			}
			EnsureCmpTimer();
			if (_cmpSingle)
			{
				EnsureCompareWatchdog(on: false);
			}
			else if (useInstantPair)
			{
				EnsureCompareWatchdog(on: true);
			}
			ApplyMuteState();
			RefreshCompareBar();
			ApplyBothMode(num == 2 && flag);
			if (num == 3)
			{
				ApplyBothMode(on: false);
			}
			ApplySplitMode(num == 3 && flag);
			TryMaskSplit(flag2);
			PauseInactivePreviewPlayers(num, flag);
			ApplyMuteState();
			if (flag && !seamlessInstantSwitch && !useInstantPair && num != 2)
			{
				TransferTimelineAcrossViewSwitchAsync(lastViewMode, num, viewGen, effAutoPlay);
			}
			_hasPendingResume = false;
			if (_compareMode)
			{
				RefreshSplitterPlacement();
			}
			LayoutZoomPane();
			_lastViewMode = num;
			UpdatePreviewDiag($"切视图 {lastViewMode}->{num}");
			if (useInstantPair)
			{
				_ = EnsureInstantPairPlayingAsync(viewGen);
			}
		}
		catch (Exception ex7)
		{
			QuietWarn("VideoView.xaml.cs#149", ex7);
		}
	}

	// 首次从双视口切出时，可能仅原片换源，成片仍在暂停，不能依赖成片再触发 MediaOpened。
	private async Task ResumeLoadedPairAsync(long viewGen, double resumeT)
	{
		try
		{
			for (int i = 0; i < 80; i++)
			{
				await Task.Delay(25);
				if (viewGen != _viewGen || !_instantPairActive || !IsPreviewOverlayActive) return;
				if (PreviewPlayer?.MediaPlayer?.PlaybackSession?.NaturalDuration.TotalSeconds is > 0
				    && EffectPlayer?.MediaPlayer?.PlaybackSession?.NaturalDuration.TotalSeconds is > 0)
				{
					SyncInstantPairPositionAndState(resumeT, _cmpUserPlaying);
					ApplyMuteState();
					return;
				}
			}
		}
		catch (Exception ex) { QuietWarn("恢复预览播放", ex); }
	}

	private async Task EnsureInstantPairPlayingAsync(long viewGen)
	{
		try
		{
			await Task.Delay(350);
			if (viewGen != _viewGen || !_instantPairActive || _trimMode || !_cmpUserPlaying || !IsPreviewOverlayActive)
			{
				return;
			}
			MediaPlayer 原片 = PreviewPlayer?.MediaPlayer;
			MediaPlayer 成片 = EffectPlayer?.MediaPlayer;
			double origBase = EffectiveOrigStart;
			if (成片 != null && 原片 != null)
			{
				MediaPlaybackSession 会话 = 原片.PlaybackSession;
				MediaPlaybackSession 会话2 = 成片.PlaybackSession;
				bool origStopped = 会话 == null || 会话.PlaybackState != MediaPlaybackState.Playing;
				bool effStopped = 会话2 == null || 会话2.PlaybackState != MediaPlaybackState.Playing;
				if (effStopped && origStopped)
				{
					double cur = Math.Clamp(会话2?.Position.TotalSeconds ?? 0.0, 0.0, Math.Max(0.0, PlaybackLength - 0.05));
					原片.Position = TimeSpan.FromSeconds(origBase + cur);
					成片.Position = TimeSpan.FromSeconds(cur);
					原片.Play();
					成片.Play();
					AppLogger.Info($"[左右对比] 补起播:双路在 {cur:0.##}s 同步起播");
				}
				else if (origStopped)
				{
					double cur = Math.Clamp(会话2?.Position.TotalSeconds ?? 0.0, 0.0, Math.Max(0.0, PlaybackLength - 0.05));
					原片.Position = TimeSpan.FromSeconds(origBase + cur);
					原片.Play();
				}
				else if (effStopped)
				{
					double cur = Math.Clamp((会话?.Position.TotalSeconds ?? origBase) - origBase, 0.0, Math.Max(0.0, PlaybackLength - 0.05));
					成片.Position = TimeSpan.FromSeconds(cur);
					成片.Play();
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitAutoPlay", ex);
		}
	}

	private async Task TransferTimelineAcrossViewSwitchAsync(int prevMode, int mode, long gen, bool autoPlayed = false)
	{
		_ = 5;
		try
		{
			if (prevMode < 0 || prevMode == mode)
			{
				return;
			}
			// 【2026-11-23 自检修复】视图 2 实际在播的是双视口两条(BothPlayerL/R),视图 3 实际在播
			// 的是左右对比两条(CmpPlayerTop/Bottom)。这一段原来把 2 和 3 都当成
			// "PreviewPlayer + EffectPlayer",于是切到左右对比时既把正在播的两条暂停、又把位置对齐
			// 打到隐藏的 EffectPlayer 上 —— 用户看到的就是"切过去不动,手动点一下播放才正常"。
			ViewPlayersOf(prevMode, out MediaPlayerElement src, out MediaPlayerElement res);
			MediaPlayerElement mediaPlayerElement = ((prevMode == 0) ? src : ((prevMode == 2) ? BothPlayerL : ((prevMode == 3) ? CmpPlayerTop : res)));
			if (mediaPlayerElement == null)
			{
				return;
			}
			MediaPlaybackSession s = mediaPlayerElement.MediaPlayer?.PlaybackSession;
			// 双视口与左右对比里,原片那条是从 PlaybackStart 起播的,它的位置本身就是绝对时间;
			// 只有单视图的成片条是相对片段的位置,要加回 PlaybackStart。
			bool 源是绝对时间 = prevMode == 0 || prevMode == 2 || prevMode == 3;
			double abs = (源是绝对时间 ? CmpPos(s) : (PlaybackStart + CmpPos(s)));
			bool playing = CmpPlaying(s);
			if (abs < 0.0)
			{
				abs = 0.0;
			}
			// 【2026-11-24 自检修复】刚切过去的那条播放器常常还没把 seek 落实(异步),
			// 这时读到 0 就会把位置丢了。用进度条百分比兜底换算一次真实时刻。
			if (abs <= 0.05)
			{
				try
				{
					double pct = CmpSeek?.Value ?? 0.0;
					double dur = _barSession?.NaturalDuration.TotalSeconds ?? 0.0;
					if (pct > 1.0 && dur > 0.2)
					{
						double fromBar = pct / 100.0 * dur;
						abs = ((prevMode == 0) ? fromBar : (PlaybackStart + fromBar));
					}
				}
				catch (Exception)
				{
				}
			}
			MediaPlayerElement mediaPlayerElement2 = ((mode == 2) ? BothPlayerL : PreviewPlayer);
			MediaPlayerElement mediaPlayerElement3 = ((mode == 2) ? BothPlayerR : EffectPlayer);
			MediaPlayerElement[] array = new MediaPlayerElement[6] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom, BothPlayerL, BothPlayerR };
			foreach (MediaPlayerElement mediaPlayerElement4 in array)
			{
				if (!(mediaPlayerElement4 == null) && (object)mediaPlayerElement4 != mediaPlayerElement2 && (object)mediaPlayerElement4 != mediaPlayerElement3)
				{
					try
					{
						mediaPlayerElement4.MediaPlayer?.Pause();
					}
					catch (Exception ex)
					{
						QuietWarn("VideoView.xaml.cs#150", ex);
					}
				}
			}
			if (autoPlayed)
			{
				// 【2026-11-24 自检修复】原来这里直接 return —— 只要新的源是自动起播(常态),
				// 切视图就完全不做位置对齐,用户看到的就是「一切视图就跳回 0 秒」。
				// 现在只记一句,位置照旧对齐;起播仍由装片那条路负责,这里不强制 Play。
				Log("[时间线统一] 新源自动起播:仍按下面对齐位置,不重复起播");
			}
			ViewPlayersOf(mode, out MediaPlayerElement nSrc, out MediaPlayerElement nRes);
			// 【2026-11-23 自检修复】视图 2 真正在播的是双视口那两条(BothPlayerL/R),
			// 而 ViewPlayersOf 还按老结构返回 PreviewPlayer/EffectPlayer ⇒ 对齐打在了没在看的元素上。
			// 视图 3(左右对比)是「两文件并排」形态,播的就是 PreviewPlayer/EffectPlayer,不需要改。
			if (mode == 2)
			{
				nSrc = BothPlayerL;
				nRes = BothPlayerR;
			}
			double clipT = Math.Max(0.0, abs - PlaybackStart);
			switch (mode)
			{
			case 0:
				await AlignViewPlayerAsync(nSrc, abs, playing, gen);
				break;
			case 1:
				await AlignViewPlayerAsync(nRes, clipT, playing, gen);
				await AlignViewPlayerAsync(nSrc, abs, playing, gen);
				break;
			default:
				await AlignViewPlayerAsync(nRes, clipT, playing, gen);
				if (_maskSplitActive)
				{
					double targetSec = clipT;
					try
					{
						MediaPlaybackSession mediaPlaybackSession = nRes?.MediaPlayer?.PlaybackSession;
						if (mediaPlaybackSession != null && mediaPlaybackSession.NaturalDuration.TotalSeconds > 0.05)
						{
							targetSec = mediaPlaybackSession.Position.TotalSeconds;
						}
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#151", ex2);
					}
					await AlignViewPlayerAsync(nSrc, targetSec, playing, gen, 0.03);
				}
				else
				{
					// 【2026-11-24 自检修复】原来这里在 _twoFileBoth 为 false 时直接 break ——
					// 于是切到 A/B 时只对齐了成片那一路(BothPlayerR),原片那一路(BothPlayerL)
					// 停在自己的旧位置(常是 0),再切走时读到的时刻就是 0,位置就丢了。
					double val = clipT;
					try
					{
						MediaPlaybackSession mediaPlaybackSession2 = nRes?.MediaPlayer?.PlaybackSession;
						if (mediaPlaybackSession2 != null && mediaPlaybackSession2.NaturalDuration.TotalSeconds > 0.05)
						{
							val = mediaPlaybackSession2.Position.TotalSeconds;
						}
					}
					catch (Exception ex3)
					{
						QuietWarn("VideoView.xaml.cs#152", ex3);
					}
					await AlignViewPlayerAsync(nSrc, PlaybackStart + Math.Max(0.0, val), playing, gen, 0.03);
				}
				break;
			}
			if (gen == _viewGen)
			{
				ApplyCmpRateToAll(force: false);
				Log($"[时间线统一] {prevMode}->{mode}: 当前时刻(原片轴)={EffTime(abs)} 播放中={playing} → 已对到同一时刻(装片耗时之外只做对齐;四条播放器各自常驻自己的源)");
			}
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#153", ex4);
		}
	}

	private async Task AlignViewPlayerAsync(MediaPlayerElement? el, double targetSec, bool play, long gen, double tolSec = 0.5)
	{
		try
		{
			MediaPlayer mp = el?.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = mp?.PlaybackSession;
			if (mp == null || mediaPlaybackSession == null)
			{
				return;
			}
			double num = -999.0;
			try
			{
				num = mediaPlaybackSession.Position.TotalSeconds;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#154", ex);
			}
			double gap = Math.Abs(num - targetSec);
			Stopwatch sw = Stopwatch.StartNew();
			bool didSeek = gap > tolSec;
			if (didSeek)
			{
				await SeekAndVerifyAsync(mp, targetSec, 2);
				if (gen != _viewGen)
				{
					return;
				}
			}
			sw.Stop();
			Log($"[性能] 切视图对齐({ElName(el)}):差 {gap * 1000.0:0} ms(容差 {tolSec * 1000.0:0} ms)→ {(didSeek ? "做了定位" : "跳过定位(容差内)")},耗时 {sw.ElapsedMilliseconds} ms,播放中={play}");
			ApplyCmpRateToAll(force: false);
			if (play)
			{
				try
				{
					mp.Play();
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#155", ex2);
				}
			}
			else
			{
				try
				{
					mp.Pause();
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#156", ex3);
				}
			}
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#157", ex4);
		}
	}

	private static bool CmpPlaying(MediaPlaybackSession? s)
	{
		try
		{
			return s != null && s.PlaybackState == MediaPlaybackState.Playing;
		}
		catch
		{
			return false;
		}
	}

	private double CmpPos(MediaPlaybackSession? s)
	{
		try
		{
			double num = s?.Position.TotalSeconds ?? 0.0;
			if (TlActive && _cmpSegOffset > 0.05 && num > _cmpSegOffset - 0.5)
			{
				num -= _cmpSegOffset;
			}
			return (num < 0.0) ? 0.0 : num;
		}
		catch
		{
			return 0.0;
		}
	}

	private void LoadEffectSource(string path, double seekTo, bool play)
	{
		try
		{
			_effStarted = null;
			_effGen++;
			_cmpPendingSeek = seekTo;
			_cmpPendingPlay = play;
			PreviewBusy(on: true, "LoadEffectSource");
			EffectPlayer.Source = MediaSource.CreateFromUri(new Uri(path));
			ResetZoomForNewContent();
			SetCompareSync(_compareMode || _instantPairActive);
			EnsureCmpTimer();
			RecacheMediaRefs("成片条装片后");
			StartEffectPlaybackWhenReady(path, 0, _effGen);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#158", ex);
		}
	}

	private async Task PositionEffectAndPlayAsync()
	{
		try
		{
			MediaPlayer mp = EffectPlayer.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = mp?.PlaybackSession;
			if (mp == null || mediaPlaybackSession == null)
			{
				return;
			}
			double num = 0.0;
			try
			{
				num = mediaPlaybackSession.NaturalDuration.TotalSeconds;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#159", ex);
			}
			double cmpPendingSeek = _cmpPendingSeek;
			bool play = _cmpPendingPlay;
			ApplyCmpRateToAll(force: false);
			if (cmpPendingSeek > 0.02)
			{
				await SeekAndVerifyAsync(mp, (num > 0.1) ? Math.Min(cmpPendingSeek, Math.Max(0.0, num - 0.05)) : cmpPendingSeek, 3);
			}
			else if (play && num > 0.1)
			{
				try
				{
					if (mediaPlaybackSession.Position > TimeSpan.FromMilliseconds(120.0))
					{
						mediaPlaybackSession.Position = TimeSpan.Zero;
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#160", ex2);
				}
			}
			if (play)
			{
				mp.Play();
				OnUiThread(delegate
				{
					SetCmpPlayGlyph(playing: true);
					RefreshCompareBar();
				});
			}
			else
			{
				OnUiThread(RefreshCompareBar);
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#161", ex3);
		}
	}

	private bool BothDrivesBar()
	{
		// 【2026-11-23 自检修复】原来只认双视口(而且还要 _bothUserPlaying 为真):
		// ① 暂停或播到段尾停住的一瞬间就把进度条交还给看门狗,而看门狗读的是 EffectPlayer
		//    (那时停在别的时刻),进度条会突然从 100 掉到 3% 这种位置;
		// ② 左右对比用的是 _splitTimer,以前完全没算进来,同样被看门狗抢。
		// 结论:只要有「一个自己会写进度条的定时器」在跑,看门狗与刷新逻辑就让开。
		try
		{
			return _bothTimer?.IsEnabled == true || _splitTimer?.IsEnabled == true;
		}
		catch
		{
			return false;
		}
	}

	private void RefreshCompareBar()
	{
		try
		{
			if (CmpSeek == null || _cmpSeekDrag)
			{
				return;
			}
			if (BothDrivesBar())
			{
				return;
			}
			MediaPlaybackSession mediaPlaybackSession = ActiveBarSession();
			double num = mediaPlaybackSession?.Position.TotalSeconds ?? 0.0;
			double num2 = mediaPlaybackSession?.NaturalDuration.TotalSeconds ?? 0.0;
			_cmpSeekSync = true;
			try
			{
				if (UseSelectedRangeBar)
				{
					double segLen = Math.Max(0.2, PlaybackLength);
					double rel = Math.Clamp(num - PlaybackStart, 0.0, segLen);
					CmpSeek.Value = Math.Clamp(rel / segLen * 100.0, 0.0, 100.0);
					if (CmpTime != null)
					{
						CmpTime.Text = EffTime(PlaybackStart + rel) + " / " + EffTime(PlaybackStart + segLen);
					}
				}
				else
				{
					CmpSeek.Value = ((num2 > 0.05) ? Math.Clamp(num / num2 * 100.0, 0.0, 100.0) : 0.0);
					if (CmpTime != null)
					{
						CmpTime.Text = EffTime(num) + " / " + EffTime(num2);
					}
				}
				SetCmpPlayGlyph(mediaPlaybackSession != null && mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing);
			}
			finally
			{
				_cmpSeekSync = false;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#162", ex);
		}
	}

	private void EnsureCompareWatchdog(bool on)
	{
		try
		{
			if (on)
			{
				if ((object)_cmpWatchdog == null)
				{
					_cmpWatchdog = base.DispatcherQueue.CreateTimer();
				}
				_cmpWatchdog.Interval = TimeSpan.FromMilliseconds(60.0);
				_cmpWatchdog.IsRepeating = true;
				_cmpWatchdog.Tick -= CmpWatchdog_Tick;
				_cmpWatchdog.Tick += CmpWatchdog_Tick;
				_cmpWatchdog.Start();
			}
			else
			{
				_cmpWatchdog?.Stop();
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#163", ex);
		}
	}

	private void MaybeLogGroundData(string from, double clipPos, double clipDur, bool clipPlaying, bool clipAtEnd, bool origPlaying)
	{
		try
		{
			long tickCount = Environment.TickCount64;
			if (tickCount - _groundLogAt > 5000)
			{
				_groundLogAt = tickCount;
				double num = 0.0;
				double value = 0.0;
				try
				{
					num = _origSessionCache?.Position.TotalSeconds ?? 0.0;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#164", ex);
				}
				try
				{
					value = _origSessionCache?.NaturalDuration.TotalSeconds ?? 0.0;
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#165", ex2);
				}
				double value2 = (num - (_maskSplitActive ? clipPos : (EffectiveOrigStart + clipPos))) * 1000.0;
				AppLogger.Info($"[地面] 预览播放({from}):位置回调 {_cmpPosEvents} 次/5s · 视图={_lastViewMode} 单播放器={_cmpSingle} 遮罩={_maskSplitActive} · 片段[{(clipPlaying ? "播" : "停")}{(clipAtEnd ? "·片尾" : "")} {clipPos:0.###}/{clipDur:0.###}s] · 原片[{(origPlaying ? "播" : "停")} {num:0.###}/{value:0.###}s] · 漂移 {value2:0}ms · 进同步分支={_cmpSyncBranchEntered} · 同步动作={_cmpSyncAction} · 倍率 目标{_cmpRate:0.###} · 倍率写入/跳过 {_rateWrites}/{_rateSkip} · 上次位置回调 {((_cmpPosLastAt == 0L) ? (-1) : (tickCount - _cmpPosLastAt))} ms 前");
				_cmpPosEvents = 0L;
				_rateWrites = 0L;
				_rateSkip = 0L;
				_cmpSyncAction = "未触发";
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#166", ex3);
		}
	}

	private void CmpWatchdog_Tick(object? sender, object e)
	{
		if ((!_compareMode && !_instantPairActive) || _cmpSingle || _bothMode)
		{
			_cmpWatchdog?.Stop();
			return;
		}
		if (UserSeeking) return;
		try
		{
			MediaPlayer mediaPlayer = EffectPlayer.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = mediaPlayer?.PlaybackSession;
			MediaPlayer mediaPlayer2 = PreviewPlayer.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession2 = mediaPlayer2?.PlaybackSession;
			if (mediaPlaybackSession == null || mediaPlayer2 == null || mediaPlaybackSession2 == null)
			{
				return;
			}
			if (RefsLookStale(mediaPlayer2, mediaPlaybackSession2, mediaPlayer, mediaPlaybackSession, mediaPlaybackSession?.NaturalDuration.TotalSeconds ?? 0.0))
			{
				long tickCount = Environment.TickCount64;
				if (tickCount - _lastRefHealAt > 2000)
				{
					_lastRefHealAt = tickCount;
					RecacheMediaRefs("看门狗对账:缓存引用与活体不一致");
				}
				mediaPlayer2 = PreviewPlayer.MediaPlayer;
				mediaPlaybackSession2 = mediaPlayer2?.PlaybackSession;
				if (mediaPlayer2 == null || mediaPlaybackSession2 == null)
				{
					return;
				}
			}
			double origBase = EffectiveOrigStart;
			double totalSeconds = mediaPlaybackSession.Position.TotalSeconds;
			double totalSeconds2 = mediaPlaybackSession.NaturalDuration.TotalSeconds;
			bool flag = mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing;
			double srcRel = mediaPlaybackSession2.Position.TotalSeconds - origBase;
			double num = ((PlaybackLength > 0.3) ? PlaybackLength : totalSeconds2);
			double wrapLead = Math.Clamp(num * 0.08, 0.08, 0.14);
			bool flag2 = totalSeconds2 > 0.05 && totalSeconds >= totalSeconds2 - wrapLead;
			bool flag3 = mediaPlaybackSession2.PlaybackState == MediaPlaybackState.Playing;
			long nowTick = Environment.TickCount64;
			// 离开段首/段尾进入段中时重新武装「每段一次」回绕，杜绝固定时间冷却漏拍或二次回绕闪黑
			if (num > 0.5 && totalSeconds > 0.22 && totalSeconds < num - 0.22 && srcRel > 0.22 && srcRel < num - 0.22)
			{
				_cmpWrapArmed = true;
			}
			bool effWrapped = _loopSeg && _cmpUserPlaying && num > 0.4 && _cmpLastEffRel > num * 0.6 && totalSeconds < 0.28;
			bool srcWrapped = _loopSeg && _cmpUserPlaying && num > 0.4 && _cmpLastSrcRel > num * 0.6 && srcRel < 0.28;
			bool nearEnd = num > 0.2 && (flag2 || totalSeconds >= num - wrapLead || srcRel >= num - wrapLead);
			bool shouldWrap = _loopSeg && _cmpUserPlaying && (effWrapped || srcWrapped || (nearEnd && _cmpWrapArmed)) && (nowTick - _cmpLastWrapAt >= 320);
			_cmpLastEffRel = totalSeconds;
			_cmpLastSrcRel = srcRel;
			if (shouldWrap)
			{
				_cmpWrapArmed = false;
				_cmpLastWrapAt = nowTick;
				_cmpWrapAt = nowTick;
				_cmpSegPlayedToEnd = false;
				_compareClock.Reset();
				SyncBothRateOnly(mediaPlayer2, mediaPlayer);
				try
				{
					// 在真正撞到 MediaEnded（卸载解码表面闪黑）前同拍双路热回绕，保持 Playing 态
					if (!effWrapped)
					{
						mediaPlayer.Position = TimeSpan.Zero;
					}
					if (!srcWrapped)
					{
						mediaPlayer2.Position = TimeSpan.FromSeconds(origBase);
					}
					if (mediaPlaybackSession.PlaybackState != MediaPlaybackState.Playing)
					{
						mediaPlayer.Play();
					}
					if (mediaPlaybackSession2.PlaybackState != MediaPlaybackState.Playing)
					{
						mediaPlayer2.Play();
					}
					flag = true;
					flag2 = false;
					flag3 = true;
					totalSeconds = 0.0;
					_cmpLastEffRel = 0.0;
					_cmpLastSrcRel = 0.0;
				}
				catch (Exception exWrap)
				{
					QuietWarn("VideoView.xaml.cs#cmpWrap", exWrap);
				}
			}
			else if (num > 0.05 && mediaPlaybackSession2.Position.TotalSeconds > origBase + num + 0.15)
			{
				mediaPlayer2.Pause();
				try
				{
					mediaPlaybackSession2.Position = TimeSpan.FromSeconds(origBase + num);
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#167", ex);
				}
				flag3 = false;
			}
			bool inCmpWrapQuiet = (nowTick - _cmpLastWrapAt) < 500;
			_cmpSyncBranchEntered = _cmpUserPlaying && flag && !flag2;
			if (_cmpSyncBranchEntered)
			{
				if (!flag3)
				{
					mediaPlayer2.Play();
					flag3 = true;
				}
				// 回绕后 500ms 静默窗内禁止改倍率与硬对齐，避免二次解码器 Flush 引发闪黑
				if (!inCmpWrapQuiet)
				{
					double baseRate = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
					ObservePairClock(mediaPlaybackSession2, mediaPlaybackSession, baseRate, isCmp: true);
					_cmpSyncAction = _compareClock.NeedsRealignment ? "校正原片位置" : "同速播放";
					if (_compareClock.NeedsRealignment && _cmpUserPlaying)
					{
						try
						{
							double targetOrig = Math.Clamp(origBase + totalSeconds, origBase, Math.Max(origBase, origBase + num - 0.03));
							mediaPlaybackSession2.Position = TimeSpan.FromSeconds(targetOrig);
						}
						catch (Exception exAlign)
						{
							QuietWarn("VideoView.xaml.cs#cmpAlign", exAlign);
						}
					}
				}
			}
			else if (flag3 && !inCmpWrapQuiet)
			{
				mediaPlayer2.Pause();
			}
			RealignMaskIfIdle(totalSeconds, mediaPlaybackSession2.Position.TotalSeconds, flag, flag3);
			// 【2026-11-24 删除周期 seek】这里原来每 2 秒判一次「暂停态右路和左路差 >150ms 就
// AlignSplitSourceAsync 回拉一次」。它发生在暂停态,用户正在看画面/想点按钮,而 seek 会
// 在 UI 线程 flush 解码器 100~300ms ⇒ 表现就是「暂停时点什么都不太跟手」。
			// 暂停态各停各的即可,用户拖进度条时 CmpSeek_ValueChanged 会把两路一起 seek 到同一时刻。
			// 播放态的对齐由双路时钟负责。
			MaybeLogGroundData("看门狗", totalSeconds, totalSeconds2, flag, flag2, flag3);
			bool 双视口接管进度条 = BothDrivesBar();
			if (CmpSeek != null && !_cmpSeekDrag && !双视口接管进度条)
			{
				if (nowTick - _cmpWatchdogUiTick >= 160)
				{
					_cmpWatchdogUiTick = nowTick;
					_cmpSeekSync = true;
					try
					{
						if (totalSeconds2 > 0.05)
						{
							CmpSeek.Value = Math.Clamp(totalSeconds / totalSeconds2 * 100.0, 0.0, 100.0);
						}
						if (CmpTime != null)
						{
							double segSpan = (totalSeconds2 > 0.0) ? totalSeconds2 : PlaybackLength;
							CmpTime.Text = EffTime(PlaybackStart + totalSeconds) + " / " + EffTime(PlaybackStart + segSpan);
						}
					}
					finally
					{
						_cmpSeekSync = false;
					}
				}
			}
			if (!双视口接管进度条)
			{
				SetCmpPlayGlyph(flag);
			}
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#168", ex2);
		}
	}

	private void OnUiThread(Action action)
	{
		try
		{
			var dispatcherQueue = _uiQueue;
			if (dispatcherQueue == null) return;
			if (dispatcherQueue.HasThreadAccess)
			{
				action();
				return;
			}
			dispatcherQueue.TryEnqueue(delegate
			{
				try
				{
					action();
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#169", ex);
				}
			});
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#170", ex2);
		}
	}

	private void FadeCompareBar(bool show)
	{
		try
		{
			if (CompareBar == null)
			{
				return;
			}
			if (!show && TestKeepBar)
			{
				CompareBar.Visibility = Visibility.Visible;
				CompareBar.Opacity = 1.0;
				CompareBar.IsHitTestVisible = true;
				return;
			}
			if (show)
			{
				bool num = CompareBar.Visibility == Visibility.Visible && CompareBar.Opacity >= 0.99 && CompareBar.IsHitTestVisible;
				CompareBar.Visibility = Visibility.Visible;
				CompareBar.IsHitTestVisible = true;
				if (num)
				{
					CompareBar.Opacity = 1.0;
					return;
				}
			}
			Storyboard storyboard = new Storyboard();
			DoubleAnimation doubleAnimation = new DoubleAnimation
			{
				To = (show ? 1 : 0),
				Duration = new Duration(TimeSpan.FromMilliseconds(show ? 180 : 300)),
				EnableDependentAnimation = false
			};
			Storyboard.SetTarget(doubleAnimation, CompareBar);
			Storyboard.SetTargetProperty(doubleAnimation, "Opacity");
			storyboard.Children.Add(doubleAnimation);
			if (!show)
			{
				storyboard.Completed += delegate
				{
					try
					{
						if (CompareBar.Opacity < 0.05)
						{
							CompareBar.Visibility = Visibility.Collapsed;
							CompareBar.IsHitTestVisible = false;
						}
					}
					catch (Exception ex)
					{
						QuietWarn("VideoView.xaml.cs#171", ex);
					}
				};
			}
			storyboard.Begin();
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#172", ex2);
		}
	}

	private void ShowCompareBarTemporarily()
	{
		FadeCompareBar(show: true);
		try
		{
			if ((object)_cmpBarTimer == null)
			{
				_cmpBarTimer = base.DispatcherQueue.CreateTimer();
			}
			_cmpBarTimer.Interval = TimeSpan.FromMilliseconds(1000.0);
			_cmpBarTimer.IsRepeating = false;
			_cmpBarTimer.Tick -= CmpBarTimer_Tick;
			_cmpBarTimer.Tick += CmpBarTimer_Tick;
			_cmpBarTimer.Start();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#173", ex);
		}
	}

	private void CmpBarTimer_Tick(object? sender, object e)
	{
		try
		{
			MediaPlaybackSession mediaPlaybackSession = ActiveBarSession();
			if (mediaPlaybackSession != null && mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing)
			{
				FadeCompareBar(show: false);
			}
			else
			{
				// 【2026-11-23 自检修复】原来这里调 ShowCompareBarTemporarily(),而它会把 1 秒
				// 定时器重新启动一次 ⇒ 暂停期间每秒空转一轮(反复对同一个已经显示的控件做淡入)。
				// 暂停时只要让它显示着就行,定时器让它自然停。
				FadeCompareBar(show: true);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#174", ex);
		}
	}

	private MediaPlaybackSession? ActiveBarSession()
	{
		try
		{
			// 双视口(两者同时)与左右对比模式直接读当前活动主路，保证进度条与自动隐藏状态准确
			if (_bothMode)
			{
				MediaPlaybackSession? both = BothPlayerL?.MediaPlayer?.PlaybackSession;
				if (both != null)
				{
					return both;
				}
			}
			if (_splitMode)
			{
				MediaPlaybackSession? split = CmpPlayerTop?.MediaPlayer?.PlaybackSession;
				if (split != null)
				{
					return split;
				}
			}
			if (_barSession != null)
			{
				return _barSession;
			}
			return _barMpCache?.PlaybackSession;
		}
		catch
		{
			return null;
		}
	}

	private void EnsureBarSync()
	{
		try
		{
			MediaPlayerElement[] array = new MediaPlayerElement[4] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom };
			_ = PreviewPlayer?.MediaPlayer;
			_ = EffectPlayer?.MediaPlayer;
			bool flag = false;
			MediaPlayerElement[] array2 = array;
			foreach (MediaPlayerElement mediaPlayerElement in array2)
			{
				try
				{
					if (mediaPlayerElement?.MediaPlayer != null)
					{
						flag = true;
					}
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#175", ex);
				}
			}
			if (!flag)
			{
				return;
			}
			if (_barPosHandler == null)
			{
				_barPosHandler = delegate
				{
					try
					{
						if (!_compareMode && !UserSeeking)
						{
							MediaPlaybackSession barSession = _barSession;
							if (!(barSession == null))
							{
								double pos = 0.0;
								double dur = 0.0;
								try
								{
									pos = barSession.Position.TotalSeconds;
									dur = barSession.NaturalDuration.TotalSeconds;
								}
								catch
								{
									return;
								}
								if (_instantPairActive || !EnforceSegmentBounds(_barMpCache, barSession, pos, _barOnOriginal))
								{
									NoteSeekMaybeLanded(_barMpCache, pos);
									PlayWatchPositionMoved();
									try
									{
										MediaPlaybackSession mediaPlaybackSession = _barMpCache?.PlaybackSession;
										if (mediaPlaybackSession != null && mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing)
										{
											double num = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
											double playbackRate = mediaPlaybackSession.PlaybackRate;
											if (!_instantPairActive && !_bothMode && !_splitMode && Math.Abs(playbackRate - num) > 0.02 && mediaPlaybackSession.IsSupportedPlaybackRateRange(num, num))
											{
												mediaPlaybackSession.PlaybackRate = num;
												if (PowerShellHintDue())
												{
													Log($"[倍率守护] 已补回 {num:0.###}(此前 {playbackRate:0.###};视图={_lastViewMode})");
												}
											}
										}
									}
									catch (Exception ex2)
									{
										QuietWarn("VideoView.xaml.cs#176", ex2);
									}
									if (!_cmpSeekDrag)
									{
										long tickCount = Environment.TickCount64;
										// 与对比位置回调同样降到 500ms 一次，
// 进度条 0.15% → 0.5% 阈值。两处必须一起改,否则谁快谁说了算。
										if (tickCount - _cmpUiTick >= 500)
										{
											_cmpUiTick = tickCount;
											OnUiThread(delegate
											{
												if (CmpSeek == null || _compareMode || UserSeeking || !ReferenceEquals(barSession, _barSession))
												{
													return;
												}
												_cmpSeekSync = true;
												try
												{
													if (UseSelectedRangeBar)
													{
														double segLen = Math.Max(0.2, PlaybackLength);
														double rel = Math.Clamp(pos - PlaybackStart, 0.0, segLen);
														double pct = Math.Clamp(rel / segLen * 100.0, 0.0, 100.0);
														if (Math.Abs(CmpSeek.Value - pct) > 0.4)
														{
															CmpSeek.Value = pct;
														}
														if (CmpTime != null)
														{
															CmpTime.Text = EffTime(PlaybackStart + rel) + " / " + EffTime(PlaybackStart + segLen);
														}
													}
													else
													{
														if (dur > 0.05)
														{
															double num2 = Math.Clamp(pos / dur * 100.0, 0.0, 100.0);
															if (Math.Abs(CmpSeek.Value - num2) > 0.5)
															{
																CmpSeek.Value = num2;
															}
														}
														if (CmpTime != null)
														{
															CmpTime.Text = EffTime(pos) + " / " + EffTime(dur);
														}
													}
												}
												finally
												{
													_cmpSeekSync = false;
												}
											});
										}
									}
								}
							}
						}
					}
					catch (Exception ex3)
					{
						QuietWarn("VideoView.xaml.cs#177", ex3);
					}
				};
				_barStateHandler = delegate
				{
					try
					{
						if (!_compareMode)
						{
							MediaPlaybackSession barSession2 = _barSession;
							if (!(barSession2 == null))
							{
								MediaPlaybackState st = barSession2.PlaybackState;
								if (_playReqAt > 0)
								{
									LogPerf($"播放/暂停 → {st}", Environment.TickCount64 - _playReqAt);
									_playReqAt = 0L;
								}
								PlayWatchStateChanged();
								OnUiThread(delegate
								{
									RefreshCompareBar();
									SetCmpPlayGlyph(st == MediaPlaybackState.Playing);
									ShowCompareBarTemporarily();
									if (st != MediaPlaybackState.Playing)
									{
										_cmpBarTimer?.Stop();
									}
								});
							}
						}
					}
					catch (Exception ex4)
					{
						QuietWarn("VideoView.xaml.cs#178", ex4);
					}
				};
				_barOpenedHandler = delegate(MediaPlayer mp, object _)
				{
					OnUiThread(delegate
					{
						if (!_compareMode)
						{
							RefreshCompareBar();
						}
						UpdateZoomPixelBase(mp);
					});
				};
			}
			ReleaseBarSync();
			try
			{
				array2 = array;
				for (int i = 0; i < array2.Length; i++)
				{
					MediaPlayer mediaPlayer = array2[i]?.MediaPlayer;
					if (!(mediaPlayer == null))
					{
						try
						{
							mediaPlayer.PlaybackSession.PositionChanged += _barPosHandler;
						}
						catch (Exception ex5)
						{
							QuietWarn("VideoView.xaml.cs#179", ex5);
						}
						try
						{
							mediaPlayer.PlaybackSession.PlaybackStateChanged += _barStateHandler;
						}
						catch (Exception ex6)
						{
							QuietWarn("VideoView.xaml.cs#180", ex6);
						}
						try
						{
							mediaPlayer.MediaOpened += _barOpenedHandler;
						}
						catch (Exception ex7)
						{
							QuietWarn("VideoView.xaml.cs#181", ex7);
						}
					}
				}
				_barSyncOn = true;
			}
			catch (Exception ex8)
			{
				QuietWarn("VideoView.xaml.cs#182", ex8);
			}
		}
		catch (Exception ex9)
		{
			QuietWarn("VideoView.xaml.cs#183", ex9);
		}
	}

	private void ReleaseBarSync()
	{
		try
		{
			MediaPlayerElement[] array = new MediaPlayerElement[4] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom };
			foreach (MediaPlayerElement mediaPlayerElement in array)
			{
				MediaPlayer mediaPlayer = null;
				try
				{
					mediaPlayer = mediaPlayerElement?.MediaPlayer;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#184", ex);
				}
				if (mediaPlayer == null)
				{
					continue;
				}
				if (_barPosHandler != null)
				{
					try
					{
						mediaPlayer.PlaybackSession.PositionChanged -= _barPosHandler;
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#185", ex2);
					}
				}
				if (_barStateHandler != null)
				{
					try
					{
						mediaPlayer.PlaybackSession.PlaybackStateChanged -= _barStateHandler;
					}
					catch (Exception ex3)
					{
						QuietWarn("VideoView.xaml.cs#186", ex3);
					}
				}
				if (_barOpenedHandler != null)
				{
					try
					{
						mediaPlayer.MediaOpened -= _barOpenedHandler;
					}
					catch (Exception ex4)
					{
						QuietWarn("VideoView.xaml.cs#187", ex4);
					}
				}
			}
			_barSyncOn = false;
		}
		catch (Exception ex5)
		{
			QuietWarn("VideoView.xaml.cs#188", ex5);
		}
	}

	private void PlayerArea_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		ShowCompareBarTemporarily();
	}

	private async Task SeekAndVerifyThenRefreshAsync(MediaPlayer? mp, double seconds)
	{
		await SeekAndVerifyAsync(mp, seconds);
		OnUiThread(RefreshCompareBar);
	}

	private void SetCmpPlayGlyph(bool playing)
	{
		try
		{
			if (CmpPlayIcon != null)
			{
				CmpPlayIcon.Glyph = (playing ? "\ue769" : "\ue768");
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#189", ex);
		}
	}

	private void UpdatePreviewDiag(string why)
	{
		try
		{
			string value = ((_tlCtrl == null) ? "未挂控制器" : $"控制器:状态={_tlCtrl.State} 位置={_tlCtrl.Position.TotalSeconds:0.###} 倍率={_tlCtrl.ClockRate:0.###}");
			string value2 = "?";
			try
			{
				MediaPlayerElement[] array = new MediaPlayerElement[4] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom };
				foreach (MediaPlayerElement mediaPlayerElement in array)
				{
					if (mediaPlayerElement?.MediaPlayer != null && (object)mediaPlayerElement.MediaPlayer == _barMpCache)
					{
						value2 = mediaPlayerElement.Name;
						break;
					}
				}
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#190", ex);
			}
			string text = $"[{DateTime.Now:HH:mm:ss}] {why}\n  视图={PreviewViewRadios?.SelectedIndex ?? (-1)}(上次{_lastViewMode}) 对比模式={_compareMode} 单播放器={_cmpSingle} 拖线中={_dividerDrag} 偏移路径={_cmpSegPath != null}\n  【倒装】角色:源={ElName(_srcPlayer)} 成片={ElName(_resPlayer)} · 播放条跟={value2} · 源记账={Name(_srcLoadedPath)} 成片记账={Name(_resLoadedPath)}\n  原片  源={Name(_previewItem?.Path)} → PreviewPlayer:{St(PreviewPlayer?.MediaPlayer)}\n  处理后 源={Name(_effLoadedPath)} → EffectPlayer:{St(EffectPlayer?.MediaPlayer)}\n  「看原片」专用 → CmpPlayerTop:{St(CmpPlayerTop?.MediaPlayer)}\n  「看处理效果」专用 → CmpPlayerBottom:{St(CmpPlayerBottom?.MediaPlayer)}\n" + "  【几何】" + HostGeo("P", PreviewPlayerHost) + " " + HostGeo("E", EffectPlayerHost) + "\n        " + HostGeo("CmpTop", CmpPlayerHostTop) + " " + HostGeo("CmpBottom", CmpPlayerHostBottom) + "\n" + $"        播放区={PlayerArea?.ActualWidth ?? 0.0:0}x{PlayerArea?.ActualHeight ?? 0.0:0}" + $" 遮罩中={_maskSplitActive} 遮罩单幅={_maskVw:0}x{_maskVh:0}@{_maskPad:0} 播放区裁切={(PlayerArea?.Clip)?.Rect.Width ?? (-1.0):0}\n" + $"  偏移副本={Name(_cmpSegPath)} 并排合成片={Name(_cmpClipPath)} {value}";
			if (!string.Equals(AppSettings.PreviewDiag, text, StringComparison.Ordinal))
			{
				// 仅在内存记录诊断快照，不在 UI 播放/切换热路径同步写磁盘，避免播放/暂停操作延迟
				AppSettings.PreviewDiag = text;
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#192", ex3);
		}
		static string HostGeo(string tag, Grid? h)
		{
			try
			{
				if (!(h == null))
				{
					RectangleGeometry clip = h.Clip;
					string value3 = (((object)clip != null) ? $"{clip.Rect.X:0},{clip.Rect.Y:0},{clip.Rect.Width:0}x{clip.Rect.Height:0}" : "无裁切");
					return $"{tag}:{h.Visibility}/{h.ActualWidth:0}x{h.ActualHeight:0} 宽={(double.IsNaN(h.Width) ? (-1.0) : h.Width):0} 边距={h.Margin.Left:0},{h.Margin.Top:0} 裁={value3}";
				}
				return tag + ":无";
			}
			catch
			{
				return tag + ":读失败";
			}
		}
		static string Name(string? p)
		{
			if (!string.IsNullOrEmpty(p))
			{
				return System.IO.Path.GetFileName(p);
			}
			return "(无)";
		}
		static string St(MediaPlayer? mp)
		{
			try
			{
				if (mp == null)
				{
					return "无播放器";
				}
				MediaPlaybackSession playbackSession = mp.PlaybackSession;
				if (!(playbackSession == null))
				{
					return $"{playbackSession.PlaybackState} 位置={playbackSession.Position.TotalSeconds:0.###} 时长={playbackSession.NaturalDuration.TotalSeconds:0.###} 速率={playbackSession.PlaybackRate:0.###} 静音={mp.IsMuted} 画面={playbackSession.NaturalVideoWidth}x{playbackSession.NaturalVideoHeight}";
				}
				return "无会话";
			}
			catch (Exception ex4)
			{
				return "读状态异常:" + ex4.GetType().Name;
			}
		}
	}

	private void TryMaskSplit(bool isSplit)
	{
		if (_maskSplitActive && _previewViewMode == 3) return;
		if (!_maskSplitActive && isSplit) return;
		if (_maskSplitActive) ApplyTimelineController(on: false);
		_maskSplitActive = false;
		_maskOnPath = null;
		try
		{
		    PreviewPlayerHost.Width = EffectPlayerHost.Width = double.NaN;
		    PreviewPlayerHost.Margin = EffectPlayerHost.Margin = new Thickness(0);
		    PreviewPlayerHost.Clip = EffectPlayerHost.Clip = null;
		    if (PlayerArea != null) PlayerArea.Clip = null;
		}
		catch (Exception ex) { QuietWarn("重置预览裁剪", ex); }
	}

	private void ApplyMaskSplitClipOnly()
	{
		try
		{
			if (_maskSplitActive && !(_maskVw <= 20.0) && !(PreviewPlayerHost == null))
			{
				double num = Math.Clamp(_compareSplit, 0.0, 1.0);
				double width = Math.Max(1.0, Math.Round(_maskVw * num));
				double height = Math.Max(1.0, Math.Round((_maskVh > 20.0) ? _maskVh : PreviewPlayerHost.ActualHeight));
				PreviewPlayerHost.Clip = new RectangleGeometry
				{
					Rect = new Rect(0.0, 0.0, width, height)
				};
				_baseClipPrev = new Rect(0.0, 0.0, width, height);
				if (CompareSplitter != null)
				{
					PlaceSplitter(_maskPad + _maskVw * num);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#206", ex);
		}
	}

	private void ToggleActivePlayback()
	{
		try
		{
			PlayWatchBegin("预览·播放/暂停");
			if (_bothMode)
			{
				ToggleBothPlayback();
				return;
			}
			if (_splitMode)
			{
				ToggleSplitPlayback();
				return;
			}
			if (_compareMode || _instantPairActive)
			{
				if (!_effHasResult && string.IsNullOrEmpty(_effOutPath))
				{
					MediaPlayer? origMp = PreviewPlayer?.MediaPlayer;
					MediaPlaybackSession? origSess = origMp?.PlaybackSession;
					if (origMp != null && origSess != null)
					{
						if (origSess.PlaybackState == MediaPlaybackState.Playing)
						{
							SetCmpPlayGlyph(playing: false);
							origMp.Pause();
						}
						else
						{
							SetCmpPlayGlyph(playing: true);
							if (UseSelectedRangeBar)
							{
								double curSec = origSess.Position.TotalSeconds;
								double segEnd = PlaybackStart + Math.Max(0.2, PlaybackLength);
								if (curSec < PlaybackStart - 0.1 || curSec >= segEnd - 0.06)
								{
									origSess.Position = TimeSpan.FromSeconds(PlaybackStart);
								}
							}
							double targetRate = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
							if (Math.Abs(origSess.PlaybackRate - targetRate) > 0.01 && origSess.IsSupportedPlaybackRateRange(targetRate, targetRate))
							{
								origSess.PlaybackRate = targetRate;
							}
							origMp.Play();
							EnsureCmpTimer();
						}
						ShowCompareBarTemporarily();
					}
					return;
				}
				ToggleComparePlayback();
				return;
			}
			MediaPlayer mediaPlayer = (_barOnOriginal ? _srcPlayer : _resPlayer)?.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = mediaPlayer?.PlaybackSession;
			if (mediaPlayer == null || mediaPlaybackSession == null)
			{
				return;
			}
			_playReqAt = Environment.TickCount64;
			MediaPlayer mediaPlayer2 = (_barOnOriginal ? _resPlayer : _srcPlayer)?.MediaPlayer;
			if (mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing)
			{
				SetCmpPlayGlyph(playing: false);
				mediaPlayer.Pause();
				try
				{
					mediaPlayer2?.Pause();
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#207", ex);
				}
			}
			else
			{
				SetCmpPlayGlyph(playing: true);
				if (UseSelectedRangeBar && _barOnOriginal)
				{
					double curSec = mediaPlaybackSession.Position.TotalSeconds;
					double segEnd = PlaybackStart + Math.Max(0.2, PlaybackLength);
					if (curSec < PlaybackStart - 0.1 || curSec >= segEnd - 0.06)
					{
						try
						{
							mediaPlaybackSession.Position = TimeSpan.FromSeconds(PlaybackStart);
						}
						catch (Exception ex2)
						{
							QuietWarn("VideoView.xaml.cs#208", ex2);
						}
					}
					EnsureCmpTimer();
				}
				else if (mediaPlaybackSession.NaturalDuration.TotalSeconds > 0.05 && mediaPlaybackSession.Position >= mediaPlaybackSession.NaturalDuration - TimeSpan.FromMilliseconds(80.0))
				{
					try
					{
						mediaPlaybackSession.Position = TimeSpan.Zero;
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#208", ex2);
					}
				}
				double targetRate = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
				if (Math.Abs(mediaPlaybackSession.PlaybackRate - targetRate) > 0.01 && mediaPlaybackSession.IsSupportedPlaybackRateRange(targetRate, targetRate))
				{
					mediaPlaybackSession.PlaybackRate = targetRate;
				}
				mediaPlayer.Play();
				try
				{
					mediaPlayer2?.Play();
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#209", ex3);
				}
				try
				{
					if (mediaPlayer2 != null && !_compareMode)
					{
						double totalSeconds = mediaPlaybackSession.Position.TotalSeconds;
						double num = mediaPlayer2.PlaybackSession?.Position.TotalSeconds ?? totalSeconds;
						double num2 = (_barOnOriginal ? (num + PlaybackStart) : (totalSeconds + PlaybackStart));
						if (Math.Abs((_barOnOriginal ? totalSeconds : num) - num2) > 0.5)
						{
							mediaPlayer2.PlaybackSession.Position = TimeSpan.FromSeconds(_barOnOriginal ? Math.Max(0.0, totalSeconds - PlaybackStart) : Math.Max(0.0, num2));
						}
					}
				}
				catch (Exception ex4)
				{
					QuietWarn("VideoView.xaml.cs#210", ex4);
				}
			}
			ShowCompareBarTemporarily();
			UpdatePreviewDiag($"播放/暂停(视图={PreviewViewRadios?.SelectedIndex ?? (-1)})");
		}
		catch (Exception ex5)
		{
			QuietWarn("VideoView.xaml.cs#211", ex5);
		}
	}

	private void CmpPlayBtn_Click(object sender, RoutedEventArgs e)
	{
		ToggleActivePlayback();
	}

	private void ApplyTimelineController(bool on)
	{
		try
		{
			if (on)
			{
				if ((object)_tlCtrl == null)
				{
					_tlCtrl = new MediaTimelineController();
				}
				MediaPlayer mediaPlayer = PreviewPlayer?.MediaPlayer;
				MediaPlayer mediaPlayer2 = EffectPlayer?.MediaPlayer;
				if (mediaPlayer != null)
				{
					mediaPlayer.TimelineController = _tlCtrl;
				}
				if (mediaPlayer2 != null)
				{
					mediaPlayer2.TimelineController = _tlCtrl;
				}
			}
			else
			{
				if (!(_tlCtrl != null))
				{
					return;
				}
				try
				{
					_tlCtrl.Pause();
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#212", ex);
				}
				try
				{
					if (PreviewPlayer?.MediaPlayer != null)
					{
						PreviewPlayer.MediaPlayer.TimelineController = null;
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#213", ex2);
				}
				try
				{
					if (EffectPlayer?.MediaPlayer != null)
					{
						EffectPlayer.MediaPlayer.TimelineController = null;
					}
					return;
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#214", ex3);
					return;
				}
			}
		}
		catch (Exception ex4)
		{
			AppLogger.Warn("时间轴控制器挂载异常:" + ex4.Message);
		}
	}

	private async Task AlignMaskPairAsync(bool toMin, bool thenPlay, string why)
	{
		if (_maskAlignBusy)
		{
			return;
		}
		_maskAlignBusy = true;
		_maskAlignAt = Environment.TickCount64;
		try
		{
			if (!_maskSplitActive)
			{
				return;
			}
			MediaPlayer e = EffectPlayer?.MediaPlayer;
			MediaPlayer o = PreviewPlayer?.MediaPlayer;
			if (e == null || o == null)
			{
				return;
			}
			MediaPlaybackSession playbackSession = e.PlaybackSession;
			MediaPlaybackSession playbackSession2 = o.PlaybackSession;
			bool wasPlaying = false;
			try
			{
				wasPlaying = playbackSession.PlaybackState == MediaPlaybackState.Playing;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#215", ex);
			}
			try
			{
				e.Pause();
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#216", ex2);
			}
			try
			{
				o.Pause();
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#217", ex3);
			}
			double pe = 0.0;
			double po = 0.0;
			try
			{
				pe = playbackSession.Position.TotalSeconds;
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#218", ex4);
			}
			try
			{
				po = playbackSession2.Position.TotalSeconds;
			}
			catch (Exception ex5)
			{
				QuietWarn("VideoView.xaml.cs#219", ex5);
			}
			double anchor = (toMin ? Math.Min(pe, po) : pe);
			double num = 0.0;
			try
			{
				num = playbackSession.NaturalDuration.TotalSeconds;
			}
			catch (Exception ex6)
			{
				QuietWarn("VideoView.xaml.cs#220", ex6);
			}
			if (num > 0.05)
			{
				anchor = Math.Clamp(anchor, 0.0, Math.Max(0.0, num - 0.02));
			}
			Task task = ((Math.Abs(pe - anchor) > 0.03) ? SeekAndVerifyAsync(e, anchor, 3) : Task.CompletedTask);
			Task task2 = ((Math.Abs(po - anchor) > 0.03) ? SeekAndVerifyAsync(o, anchor, 3) : Task.CompletedTask);
			await Task.WhenAll(task, task2).ConfigureAwait(continueOnCapturedContext: true);
			if (Math.Abs(pe - po) > 0.03)
			{
				Log($"[对比] 遮罩对齐({why}):两条已拉到 {anchor:0.###}s(此前 片段 {pe:0.###} / 原片 {po:0.###},相差 {(pe - po) * 1000.0:0} ms)");
			}
			ApplyCmpRateToAll(force: false);
			if (thenPlay)
			{
				PlayWatchStep("左右对比·补倍率(可能触发管线重定时)");
			}
			if (thenPlay || wasPlaying)
			{
				try
				{
					o.Play();
				}
				catch (Exception ex7)
				{
					QuietWarn("VideoView.xaml.cs#221", ex7);
				}
				try
				{
					e.Play();
				}
				catch (Exception ex8)
				{
					QuietWarn("VideoView.xaml.cs#222", ex8);
				}
				if (thenPlay)
				{
					PlayWatchStep("左右对比·两条 Play() 返回");
				}
				PlayWatchAfterApiCall();
			}
			OnUiThread(delegate
			{
				SetCmpPlayGlyph(thenPlay || wasPlaying);
				ShowCompareBarTemporarily();
			});
		}
		catch (Exception ex9)
		{
			AppLogger.Warn("遮罩对齐异常:" + ex9.Message);
		}
		finally
		{
			_maskAlignBusy = false;
			_maskAlignAt = Environment.TickCount64;
		}
	}

	private void RealignMaskIfIdle(double pe, double po, bool clipPlaying, bool origPlaying)
	{
		try
		{
			if (!_maskSplitActive || clipPlaying || origPlaying || _cmpSeekDrag || _dividerDrag)
			{
				return;
			}
			long num = Environment.TickCount64 - _maskAlignAt;
			if (Math.Abs(pe - po) < 0.12)
			{
				_maskAlignTries = 0;
			}
			else if (num >= 700 && (_maskAlignTries < 4 || num >= 10000))
			{
				if (num >= 10000)
				{
					_maskAlignTries = 0;
				}
				_maskAlignTries++;
				Log($"[对比] 停住态两条不同步(相差 {(pe - po) * 1000.0:0} ms;第 {_maskAlignTries} 次)→ 主动对齐一次");
				AlignMaskPairAsync(toMin: true, thenPlay: false, "停住态兜底");
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#223", ex);
		}
	}

	private void ToggleComparePlayback()
	{
		try
		{
			// 2026-11-24: only a real user click flips this. Loading a source also
			// calls SetCmpPlayGlyph(false), which must not be read as 'user paused'.
			_cmpUserPlaying = !((_origSessionCache?.PlaybackState == MediaPlaybackState.Playing)
				|| (EffectPlayer?.MediaPlayer?.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing));
			PlayWatchBegin(_cmpSingle ? "对比·起播(单播放器)" : "对比·起播(左右两条)");
			if (_cmpSingle)
			{
				MediaPlayer mediaPlayer = EffectPlayer.MediaPlayer;
				MediaPlaybackSession mediaPlaybackSession = mediaPlayer?.PlaybackSession;
				if (mediaPlayer == null || mediaPlaybackSession == null)
				{
					return;
				}
				if (mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing)
				{
					SetCmpPlayGlyph(playing: false);
					mediaPlayer.Pause();
					PlayWatchAfterApiCall();
					return;
				}
				SetCmpPlayGlyph(playing: true);
				PlayWatchStep("单播放器·已给按钮反馈");
				if (mediaPlaybackSession.NaturalDuration.TotalSeconds > 0.05 && mediaPlaybackSession.Position >= mediaPlaybackSession.NaturalDuration - TimeSpan.FromMilliseconds(80.0))
				{
					try
					{
						mediaPlaybackSession.Position = TimeSpan.Zero;
					}
					catch (Exception ex)
					{
						QuietWarn("VideoView.xaml.cs#224", ex);
					}
				}
				PlayWatchStep("单播放器·片尾归零(seek)");
				ApplyCmpRateToAll(force: false);
				PlayWatchStep("单播放器·补倍率(可能触发管线重定时)");
				mediaPlayer.Play();
				PlayWatchAfterApiCall();
				PlayWatchStep("单播放器·Play() 返回");
				ShowCompareBarTemporarily();
				return;
			}
			if (_maskSplitActive)
			{
				bool flag = false;
				try
				{
					MediaPlayerElement effectPlayer = EffectPlayer;
					flag = (object)effectPlayer != null && effectPlayer.MediaPlayer?.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing;
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#225", ex2);
				}
				if (flag)
				{
					SetCmpPlayGlyph(playing: false);
					try
					{
						PreviewPlayer.MediaPlayer?.Pause();
					}
					catch (Exception ex3)
					{
						QuietWarn("VideoView.xaml.cs#226", ex3);
					}
					try
					{
						EffectPlayer.MediaPlayer?.Pause();
					}
					catch (Exception ex4)
					{
						QuietWarn("VideoView.xaml.cs#227", ex4);
					}
					PlayWatchAfterApiCall();
					AlignMaskPairAsync(toMin: true, thenPlay: false, "暂停后");
					return;
				}
				SetCmpPlayGlyph(playing: true);
				try
				{
					MediaPlaybackSession mediaPlaybackSession2 = EffectPlayer?.MediaPlayer?.PlaybackSession;
					if (mediaPlaybackSession2 != null && mediaPlaybackSession2.NaturalDuration.TotalSeconds > 0.05 && mediaPlaybackSession2.Position >= mediaPlaybackSession2.NaturalDuration - TimeSpan.FromMilliseconds(120.0))
					{
						ReplayFromStartAsync();
						return;
					}
				}
				catch (Exception ex5)
				{
					QuietWarn("VideoView.xaml.cs#228", ex5);
				}
				AlignMaskPairAsync(toMin: false, thenPlay: true, "起播前");
				return;
			}
			if (_maskSplitActive)
			{
				_maskSplitPlaying = true;
			}
			if (_maskSplitActive && _tlCtrl == null)
			{
				ApplyTimelineController(on: true);
			}
			if (TlActive && _tlCtrl != null)
			{
				if (_tlCtrl.State == MediaTimelineControllerState.Running)
				{
					SetCmpPlayGlyph(playing: false);
					_tlCtrl.Pause();
					_maskSplitPlaying = false;
					ApplyTimelineController(on: false);
					try
					{
						ApplyCmpRateToAll(force: false);
					}
					catch (Exception ex6)
					{
						QuietWarn("VideoView.xaml.cs#229", ex6);
					}
					PlayWatchAfterApiCall();
				}
				else
				{
					SetCmpPlayGlyph(playing: true);
					ApplyCmpRateToAll(force: false);
					_tlCtrl.Start();
					PlayWatchAfterApiCall();
					ShowCompareBarTemporarily();
				}
				return;
			}
			MediaPlayer mediaPlayer2 = EffectPlayer.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession3 = mediaPlayer2?.PlaybackSession;
			if (mediaPlayer2 == null || mediaPlaybackSession3 == null)
			{
				return;
			}
			MediaPlayer mediaPlayer3 = PreviewPlayer.MediaPlayer;
			MediaPlaybackSession? origSession = mediaPlayer3?.PlaybackSession;
			if (mediaPlaybackSession3.PlaybackState == MediaPlaybackState.Playing || origSession?.PlaybackState == MediaPlaybackState.Playing)
			{
				// 零延迟暂停：直接同步停两条流，不做暂停后 AlignSplitSourceAsync 的 flush seek
				SetCmpPlayGlyph(playing: false);
				mediaPlayer2.Pause();
				mediaPlayer3?.Pause();
				PlayWatchAfterApiCall();
			}
			else
			{
				double origBase = EffectiveOrigStart;
				bool atEnd = mediaPlaybackSession3.NaturalDuration.TotalSeconds > 0.05
					&& mediaPlaybackSession3.Position >= mediaPlaybackSession3.NaturalDuration - TimeSpan.FromMilliseconds(80.0);
				if (atEnd)
				{
					mediaPlaybackSession3.Position = TimeSpan.Zero;
					if (origSession != null)
					{
						origSession.Position = TimeSpan.FromSeconds(origBase);
					}
				}
				else if (origSession != null)
				{
					double expectedOrig = origBase + mediaPlaybackSession3.Position.TotalSeconds;
					if (Math.Abs(origSession.Position.TotalSeconds - expectedOrig) > 0.25)
					{
						origSession.Position = TimeSpan.FromSeconds(Math.Max(0.0, expectedOrig));
					}
				}
				SetCmpPlayGlyph(playing: true);
				double targetRate = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
				if (Math.Abs(mediaPlaybackSession3.PlaybackRate - targetRate) > 0.01 && mediaPlaybackSession3.IsSupportedPlaybackRateRange(targetRate, targetRate))
				{
					mediaPlaybackSession3.PlaybackRate = targetRate;
				}
				if (origSession != null && Math.Abs(origSession.PlaybackRate - targetRate) > 0.01 && origSession.IsSupportedPlaybackRateRange(targetRate, targetRate))
				{
					origSession.PlaybackRate = targetRate;
				}
				// 两路直接起播，持续的位置偏差由预览时钟检查。
				mediaPlayer2.Play();
				mediaPlayer3?.Play();
				PlayWatchAfterApiCall();
				ShowCompareBarTemporarily();
			}
		}
		catch (Exception ex8)
		{
			QuietWarn("VideoView.xaml.cs#231", ex8);
		}
	}

	private void PlayerArea_Tapped(object sender, TappedRoutedEventArgs e)
	{
		if (Environment.TickCount64 - _splitterTouchTick < 450)
		{
			return;
		}
		try
		{
			if (CompareBar != null && CompareBar.Visibility == Visibility.Visible)
			{
				Point position = e.GetPosition(CompareBar);
				if (position.X >= 0.0 && position.X <= CompareBar.ActualWidth && position.Y >= 0.0)
				{
					_ = position.Y;
					_ = CompareBar.ActualHeight;
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#232", ex);
		}
	}

	// 换视图或用户拖动后，上一位置不再代表连续播放。否则从片尾拖到开头会被当作自然回绕。
	private void ResetPairPositionHistory()
	{
		_cmpLastEffRel = _cmpLastSrcRel = _bothLastLRel = _bothLastRRel = -1;
		_cmpWrapArmed = _bothWrapArmed = true;
		_cmpSegPlayedToEnd = false;
		_cmpStoppedTicks = 0;
		_compareClock.Reset();
		_bothClock.Reset();
	}

	private void CmpSeek_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
	{
		if (_cmpSeekSync)
		{
			return;
		}
		ResetPairPositionHistory();
		System.Threading.Volatile.Write(ref _seekQuietUntil, Environment.TickCount64 + 250);
		if (TlActive && _tlCtrl != null)
		{
			try
			{
				double num = ((PlaybackLength > 0.1) ? PlaybackLength : 5.0);
				double num2 = Math.Clamp(CmpSeek.Value, 0.0, 100.0) / 100.0;
				double val = (_maskSplitActive ? (num2 * num) : (PlaybackStart + num2 * num));
				_tlCtrl.Position = TimeSpan.FromSeconds(Math.Max(0.0, val));
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#233", ex);
			}
			ShowCompareBarTemporarily();
			return;
		}
		try
		{
			double 比例 = Math.Clamp(CmpSeek.Value, 0.0, 100.0) / 100.0;
			// 【2026-11-23 自检修复】A/B 与左右对比各有两条真正在播的播放器(原片条 + 成片条),
			// 而下面那段只认 EffectPlayer / 源文件条 / 成片条 ⇒ 在这两种视图里拖进度条
			// 只让一个看不见、而且已经暂停的播放器跳了位置,画面纹丝不动(用户实测:拖了没反应)。
				if (_bothMode || _splitMode)
				{
					double 段长a = Math.Max(0.2, PlaybackLength);
					double 段内a = 比例 * 段长a;
				if (CmpTime != null) CmpTime.Text = EffTime(段内a) + " / " + EffTime(段长a);
					double origBaseA = EffectiveOrigStart;
					MediaPlayer 原片条 = (_bothMode ? BothPlayerL : CmpPlayerTop)?.MediaPlayer;
					MediaPlayer 成片条 = (_bothMode ? BothPlayerR : CmpPlayerBottom)?.MediaPlayer;
					bool 需校验 = false;
					try
					{
						需校验 = 原片条?.PlaybackSession?.PlaybackState != MediaPlaybackState.Playing;
					}
					catch (Exception exA)
					{
						QuietWarn("VideoView.xaml.cs#seekBothState", exA);
					}
					if (原片条 != null)
					{
						if (_cmpSeekDrag)
						{
							RequestSeek(原片条, origBaseA + 段内a, 需校验);
						}
						else
						{
							ApplySeekNow(原片条, origBaseA + 段内a, 需校验);
						}
					}
					if (成片条 != null)
					{
						if (_cmpSeekDrag)
						{
							RequestSeek(成片条, 段内a, 需校验);
						}
						else
						{
							ApplySeekNow(成片条, 段内a, 需校验);
						}
					}
					ShowCompareBarTemporarily();
					return;
				}
				MediaPlayer mediaPlayer = ((_compareMode || _instantPairActive) ? (_barOnOriginal ? PreviewPlayer : EffectPlayer) : (_barOnOriginal ? _srcPlayer : _resPlayer))?.MediaPlayer;
				MediaPlaybackSession mediaPlaybackSession = mediaPlayer?.PlaybackSession;
				if (mediaPlayer == null || mediaPlaybackSession == null)
				{
					return;
				}
				double num3 = 0.0;
				try
				{
					num3 = mediaPlaybackSession.NaturalDuration.TotalSeconds;
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#234", ex2);
				}
				if (num3 <= 0.05)
				{
					return;
				}
				double num4;
				if (UseSelectedRangeBar)
				{
					double segLen = Math.Max(0.2, PlaybackLength);
					double rel = 比例 * segLen;
					num4 = Math.Clamp(PlaybackStart + rel, 0.0, Math.Max(0.0, num3 - 0.02));
					if (CmpTime != null)
					{
						CmpTime.Text = EffTime(PlaybackStart + rel) + " / " + EffTime(PlaybackStart + segLen);
					}
				}
				else
				{
					num4 = 比例 * num3;
				}
				bool verify = false;
				try
				{
					verify = mediaPlaybackSession.PlaybackState != MediaPlaybackState.Playing;
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#235", ex3);
				}
				_seekEvtCount++;
				double origBaseB = EffectiveOrigStart;
				if (_cmpSeekDrag)
				{
					RequestSeek(mediaPlayer, num4, verify);
					if ((_compareMode || _instantPairActive) && !_cmpSingle && !_barOnOriginal)
					{
						RequestSeek(PreviewPlayer.MediaPlayer, _maskSplitActive ? num4 : (origBaseB + num4), verify);
					}
					return;
				}
				ApplySeekNow(mediaPlayer, num4, verify);
				if ((_compareMode || _instantPairActive) && !_cmpSingle && !_barOnOriginal)
				{
					ApplySeekNow(PreviewPlayer.MediaPlayer, _maskSplitActive ? num4 : (origBaseB + num4), verify);
				}
			ShowCompareBarTemporarily();
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#236", ex4);
		}
	}

	private void HookSeekSliderPointer()
	{
		try
		{
			if (!(CmpSeek == null) && !_cmpSeekHooked)
			{
				CmpSeek.AddHandler(UIElement.PointerPressedEvent, (PointerEventHandler)delegate
				{
					_cmpSeekDrag = true;
					_seekEvtCount = 0;
					_seekDoCount = 0;
				}, handledEventsToo: true);
				CmpSeek.AddHandler(UIElement.PointerReleasedEvent, (PointerEventHandler)delegate
				{
					_cmpSeekDrag = false;
					ApplyWantedSeek();
					ShowCompareBarTemporarily();
				}, handledEventsToo: true);
				CmpSeek.AddHandler(UIElement.PointerCaptureLostEvent, (PointerEventHandler)delegate
				{
					_cmpSeekDrag = false;
					ApplyWantedSeek();
				}, handledEventsToo: true);
				_cmpSeekHooked = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#237", ex);
		}
	}

	private void PlayerArea_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		LayoutZoomPane();
		if (_bothMode)
		{
			LayoutBothPanes();
			SyncBothFrom(BothScrollL);
		}
		ApplyZoomClip();
		ApplyPlayerClip();
		ApplyOriginalHalfScale(_origHalfLeft);
		if (_maskSplitActive)
		{
			try
			{
				TryMaskSplit(isSplit: true);
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#238", ex);
			}
		}
		RefreshSplitterPlacement();
		// 面板换尺寸时交换链也要换 —— 不换的话画面会按旧尺寸拉伸,越拖越糊。

	}

	private void ApplyZoomClip()
	{
		try
		{
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#239", ex);
		}
	}

	private void LogZoomGeometry(string why)
	{
		try
		{
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#241", ex);
		}
	}

	private void PlaceSplitter(double localX)
	{
		try
		{
			_splitterContentX = localX;
			// 分割线画在屏幕坐标系（PlayerArea）上：对比/左右模式缩放和平移时，线必须稳稳锚定在屏幕坐标（默认居中），
			// 不再减去 ZoomScroll.HorizontalOffset 把线拖飞出屏幕；由两层播放器的 Clip 映射到 ZoomPane 局部坐标对齐中缝。
			double offset = ((ZoomScroll != null && ZoomScroll.Visibility == Visibility.Visible && !_compareMode && !_twoFileBoth) ? ZoomScroll.HorizontalOffset : 0.0);
			double a = localX - offset;
			if (!(CompareSplitter == null))
			{
				// 【2026-11-24】定位收拢到 MoveSplitVisual —— 见该方法注释。
				MoveSplitVisual(a);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#242", ex);
		}
	}

	private void SyncSplitterScroll()
	{
		if (!double.IsNaN(_splitterContentX))
		{
			PlaceSplitter(_splitterContentX);
		}
	}

	/// <summary>
	/// 把「分割线 + 抓握把手」平移到内容坐标 centerX 处。
	/// 【2026-11-24】这两个元素在 XAML 里都是 HorizontalAlignment="Left" 且排在容器 0 位,
	/// 位置完全由 TranslateTransform.X 决定 —— 窗口尺寸变化时不需要重算任何绝对值,
	/// 也就不会出现"线留在上一次的位置"这种跳变(Margin 方案的老毛病)。
	/// </summary>
	private void MoveSplitVisual(double centerX)
	{
		double x = Math.Round(centerX);
		if (CompareSplitter != null)
		{
			double a = x - CompareSplitter.Width / 2.0;
			if (CompareSplitter.RenderTransform is TranslateTransform t1)
			{
				t1.X = a;
			}
			else
			{
				CompareSplitter.RenderTransform = new TranslateTransform
				{
					X = a
				};
			}
		}
		if (CmpSplitHandle != null && CmpSplitHandle.Visibility == Visibility.Visible)
		{
			double b = x - CmpSplitHandle.Width / 2.0;
			if (CmpSplitHandle.RenderTransform is TranslateTransform t2)
			{
				t2.X = b;
			}
			else
			{
				CmpSplitHandle.RenderTransform = new TranslateTransform
				{
					X = b
				};
			}
		}
	}

	private void CmpSplitHandle_PointerEntered(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			if (CmpSplitHandle != null)
			{
				// hover 提亮:把手本身与三道抓握纹一起亮,给"这里能拖"的反馈。
				CmpSplitHandle.Opacity = 1.0;
				CmpSplitHandle.Background = AppBrush("AppAccentBrush", this);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitHandleHover", ex);
		}
	}

	private void CmpSplitHandle_PointerExited(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			if (CmpSplitHandle != null)
			{
				CmpSplitHandle.Opacity = 0.92;
				CmpSplitHandle.Background = AppBrush("AppPanelBrush", this);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitHandleHoverOut", ex);
		}
	}

	private void CmpSplitHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			CmpSplitHandle?.CapturePointer(e.Pointer);
			_splitHandleDrag = true;
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitHandleDown", ex);
		}
	}

	private void CmpSplitHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (!_splitHandleDrag)
		{
			return;
		}
		try
		{
			Point pos = e.GetCurrentPoint(PlayerArea).Position;
			double aw = PlayerArea?.ActualWidth ?? 0.0;
			if (aw > 40.0)
			{
				// 拖把手 = 改比例,与拖 CompareSplitter 完全同一套语义,避免两套手感。
				if (ZoomNow() > 1.001 || !_twoFileBoth || _splitFrameVw <= 20.0)
				{
					_compareSplit = Math.Clamp(pos.X / aw, 0.02, 0.98);
				}
				else
				{
					_compareSplit = Math.Clamp((pos.X - _splitFramePadX) / _splitFrameVw, 0.02, 0.98);
				}
				if (!_twoFileBoth)
				{
					if (_previewViewMode == 3 && !_effHasResult && string.IsNullOrEmpty(_effOutPath))
					{
						SyncPendingSplitColumn();
					}
					else
					{
						RefreshSplitterPlacement();
					}
				}
				// 【2026-11-24 架构改造】拖动过程中画面尺寸没变,变的只有分割位置,
				// 所以只更新裁剪矩形就够了(改一个 Rect,不动布局)。
				// 例外:刚进视图还没算过画面尺寸时,先走一次完整布局把 _splitFrameVw 填上。
				if (_splitFrameVw <= 1.0)
				{
					ApplyTwoFileLayout();
				}
				else
				{
					ApplySplitClipOnly();
				}
				// 【2026-11-24 修复】同步更新 _splitRatio 与裁剪。
				if (_splitMode)
				{
					_splitRatio = Math.Clamp(_compareSplit, 0.02, 0.98);
					UpdateSplitClips();
				}
				// 交换链的两个视口按同一个比例切,否则拖完一条线画面没跟着动。

			}
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitHandleMove", ex);
		}
	}

	private void CmpSplitHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			_splitHandleDrag = false;
			CmpSplitHandle?.ReleasePointerCapture(e.Pointer);
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitHandleUp", ex);
		}
	}

	private void RefreshSplitterPlacement()
	{
		try
		{
			if (_maskSplitActive && !(_maskVw <= 20.0))
			{
				PlaceSplitter(_maskPad + _maskVw * Math.Clamp(_compareSplit, 0.0, 1.0));
				return;
			}
			// 【2026-11-23 修复】非遮罩模式下这里原来是空的 ⇒ 窗口 resize / 全屏时
			// 没有任何人重算分割线位置,线就一直留在旧像素上。现在按当前布局重新量。
			var (w, h) = ContentSize();
			// 【2026-11-23 修复】A/B 与遮罩模式下 LayoutZoomPane 直接早退(交给 LayoutBothPanes /
			// UpdateSplitClips),ZoomPane 的宽高就停在进模式前的旧值 ⇒ 按它算中线会偏到一侧。
			// 分割线画在 PlayerArea 里,量它自己的尺寸才是线真正要对齐的宽度。
			if (_bothMode || _splitMode)
			{
				double areaW = PlayerArea?.ActualWidth ?? 0.0;
				double areaH = PlayerArea?.ActualHeight ?? 0.0;
				if (areaW > 40.0)
				{
					w = areaW;
				}
				if (areaH > 40.0)
				{
					h = areaH;
				}
			}
			if (w <= 40.0 || h <= 40.0)
			{
				return;
			}
			if (_twoFileBoth)
			{
				if (ZoomNow() <= 1.001 && Math.Abs(_compareSplit - 0.5) < 0.001)
				{
					PlaceSplitter(Math.Floor(w / 2.0));
				}
				else
				{
					ApplyTwoFileSplitClipsForCurrentZoom();
				}
				return;
			}
			if (!_effHasResult && string.IsNullOrEmpty(_effOutPath) && _previewViewMode == 3)
			{
				SyncPendingSplitColumn();
				return;
			}
			if (_compareMode || _cmpSingle || _origHalfLeft)
			{
				PlaceSplitter(_origHalfLeft ? (w / 2.0) : LineScreenX(_compareSplit, w, h));
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#243", ex);
		}
	}

	private void ApplyCompareSplit()
	{
		ApplyPlayerClip();
	}

	private (double W, double H) ContentSize()
	{
		double num = ZoomPane?.Width ?? double.NaN;
		double num2 = ZoomPane?.Height ?? double.NaN;
		if (double.IsNaN(num) || double.IsInfinity(num) || num <= 8.0)
		{
			num = PlayerArea?.ActualWidth ?? 0.0;
		}
		if (double.IsNaN(num2) || double.IsInfinity(num2) || num2 <= 8.0)
		{
			num2 = PlayerArea?.ActualHeight ?? 0.0;
		}
		if (double.IsNaN(num) || num <= 8.0)
		{
			num = ZoomScroll?.ViewportWidth ?? 0.0;
		}
		if (double.IsNaN(num2) || num2 <= 8.0)
		{
			num2 = ZoomScroll?.ViewportHeight ?? 0.0;
		}
		return (W: num, H: num2);
	}

	private void ApplyPlayerClip()
	{
		try
		{
			bool flag = _zmWant && !string.IsNullOrEmpty(_zmWantPath) && File.Exists(_zmWantPath);
			if (flag != _zmOn)
			{
				EnableBothZoom(flag);
			}
			bool flag2 = _previewViewMode == 3;
			bool flag3 = flag2 && _twoFileWant && !string.IsNullOrEmpty(_twoFileSrc) && !string.IsNullOrEmpty(_twoFileProc);
if (flag3 != _twoFileBoth)
			{
				SetTwoFileBoth(flag3);
			}
			if (_twoFileBoth)
			{
				ApplyTwoFileLayout();
				return;
			}
			if (_zmOn)
			{
				ApplyBothZoom("");
				return;
			}
			Grid grid = _srcHost ?? PreviewPlayerHost;
			if (grid == null)
			{
				return;
			}
			var (num, num2) = ContentSize();
			if (num <= 8.0 || num2 <= 8.0)
			{
				return;
			}
			if ((object)_playerClip == null)
			{
				_playerClip = new RectangleGeometry();
			}
			if (_cmpSingle)
			{
				double num3 = (flag2 ? _cmpSplitBaked : 0.5);
				_playerClip.Rect = new Rect(0.0, 0.0, Math.Round(num), Math.Round(num2));
				PreviewPlayerHost.Clip = _playerClip;
				if (CompareSplitter != null)
				{
					double localX = ((_maskSplitActive && _maskVw > 20.0) ? (_maskPad + _maskVw * Math.Clamp(num3, 0.0, 1.0)) : LineScreenX(num3, num, num2));
					PlaceSplitter(localX);
				}
			}
			if (_origHalfLeft)
			{
				ApplyOrigHalfClipForCurrentZoom();
				return;
			}
			if (!_effHasResult && string.IsNullOrEmpty(_effOutPath) && _previewViewMode == 3)
			{
				SyncPendingSplitColumn();
				return;
			}
			double num4 = Math.Round(_origHalfLeft ? (num / 2.0) : ((_maskSplitActive && _maskVw > 20.0) ? (_maskPad + _maskVw * Math.Clamp(_compareSplit, 0.0, 1.0)) : (_compareMode ? LineScreenX(_compareSplit, num, num2) : num)));
			double height = Math.Round(num2);
			if (!_maskSplitActive || !(_maskVw > 20.0))
			{
				_playerClip.Rect = new Rect(0.0, 0.0, num4, height);
				grid.Clip = _playerClip;
				_baseClipPrev = _playerClip.Rect;
				if (CompareSplitter != null)
				{
					PlaceSplitter(num4);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#244", ex);
		}
	}

	private double LineScreenX(double ratio, double w, double h)
	{
		return AlhPro.Core.SplitterGeometry.ScreenX(ratio, w, h, _cmpLoadedW, _cmpLoadedH);
	}

	private void ApplyOriginalHalfScale(bool on)
	{
		try
		{
			if (PreviewPlayerHost == null)
			{
				return;
			}
			if (!on)
			{
				PreviewPlayerHost.ClearValue(FrameworkElement.WidthProperty);
				PreviewPlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
				return;
			}
			double item = ContentSize().W;
			if (item <= 40.0)
			{
				AppLogger.Info($"[布局] 半幅版式:播放区宽度还不可用({item:0})→ 等布局完成后再摆(尺寸变化时会补)");
				return;
			}
			PreviewPlayerHost.Width = Math.Round(item / 2.0);
			PreviewPlayerHost.HorizontalAlignment = HorizontalAlignment.Left;
			AppLogger.Info($"[布局] 半幅版式:播放区宽 {item:0} → 原片容器收成左半格 {Math.Round(item / 2.0):0}px");
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#245", ex);
		}
	}

	private void UpdateCompareLabels()
	{
		try
		{
			bool flag = _effHasResult || !string.IsNullOrEmpty(_effOutPath);
			if (CmpLabelLeftText != null)
			{
				CmpLabelLeftText.Text = (string.IsNullOrEmpty(_cmpSrcSpec) ? "原片" : ("原片 · " + _cmpSrcSpec));
			}
			if (CmpLabelRightText != null)
			{
				CmpLabelRightText.Text = ((!flag) ? "待生成" : (string.IsNullOrEmpty(_cmpOutSpec) ? "处理后" : ("处理后 · " + _cmpOutSpec)));
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#246", ex);
		}
	}

	private void CompareSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		if (!_zmOn && _compareMode)
		{
			_dividerDrag = true;
			_splitterTouchTick = Environment.TickCount64;
			try
			{
				CompareSplitter.CapturePointer(e.Pointer);
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#247", ex);
			}
			UpdateCompareFromPointer(e);
			e.Handled = true;
		}
	}

	private void CompareSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (_dividerDrag)
		{
			_splitterTouchTick = Environment.TickCount64;
			UpdateCompareFromPointer(e);
			e.Handled = true;
		}
	}

	private void ApplyOrigHalfClipForCurrentZoom()
	{
		try
		{
			if (!_origHalfLeft || PreviewPlayerHost == null)
			{
				return;
			}
			double viewW = ZoomScroll?.ViewportWidth ?? 0.0;
			if (viewW <= 8.0)
			{
				viewW = PlayerArea?.ActualWidth ?? 0.0;
			}
			var (paneW, paneH) = ContentSize();
			if (viewW <= 8.0 || paneW <= 8.0 || paneH <= 8.0)
			{
				return;
			}
			double z = Math.Max(1.0, ZoomScroll?.ZoomFactor ?? _zoomZ);
			double offX = ((z > 1.001) ? (ZoomScroll?.HorizontalOffset ?? _panX) : 0.0);
			double screenMidX = Math.Round(viewW * 0.5);
			// 把未生成预览时的左半原片严格裁切到屏幕中线（ZoomPane 局部坐标 (offX + screenMidX) / z），
			// 无论放大到多少倍或如何平移，左边画面绝不越过中间分隔线 1 像素。
			double clipX = Math.Clamp((offX + screenMidX) / z, 1.0, paneW);
			if ((object)_playerClip == null)
			{
				_playerClip = new RectangleGeometry();
			}
			_playerClip.Rect = new Rect(0.0, 0.0, clipX, Math.Round(paneH));
			PreviewPlayerHost.Clip = _playerClip;
			_baseClipPrev = _playerClip.Rect;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#origHalfZoomClip", ex);
		}
	}

	private void CompareSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		_dividerDrag = false;
		_splitterTouchTick = Environment.TickCount64;
		try
		{
			CompareSplitter?.ReleasePointerCapture(e.Pointer);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#248", ex);
		}
		if (_twoFileBoth)
		{
			ApplySplitClipOnly();
		}
		else if (_maskSplitActive)
		{
			ApplyMaskSplitClipOnly();
		}
		else
		{
			ApplyPreviewView();
		}
		e.Handled = true;
	}

	private void UpdateCompareFromPointer(PointerRoutedEventArgs e)
	{
		try
		{
			double aw = PlayerArea?.ActualWidth ?? 0.0;
			if (aw <= 40.0)
			{
				return;
			}
			double screenX = e.GetCurrentPoint(PlayerArea).Position.X;
			if (ZoomNow() > 1.001 || !_twoFileBoth || _splitFrameVw <= 20.0)
			{
				_compareSplit = Math.Clamp(screenX / aw, 0.02, 0.98);
			}
			else
			{
				_compareSplit = Math.Clamp((screenX - _splitFramePadX) / _splitFrameVw, 0.02, 0.98);
			}
			_splitDragTick = Environment.TickCount64;
			if (_twoFileBoth)
			{
				ApplySplitClipOnly();
			}
			else if (_previewViewMode == 3 && !_effHasResult && string.IsNullOrEmpty(_effOutPath))
			{
				SyncPendingSplitColumn();
			}
			else
			{
				ApplyCompareSplit();
			}
			if (_maskSplitActive)
			{
				ApplyMaskSplitClipOnly();
			}

		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#249", ex);
		}
	}

	private double RatioFromScreenX(double x, double w, double h)
	{
		if (_twoFileBoth && _splitFrameVw > 20.0)
		{
			return Math.Clamp((x - _splitFramePadX) / _splitFrameVw, 0.02, 0.98);
		}
		if (_maskSplitActive && _maskVw > 20.0)
		{
			return Math.Clamp((x - _maskPad) / _maskVw, 0.02, 0.98);
		}
		if (_cmpLoadedW <= 0 || _cmpLoadedH <= 0 || h <= 8.0)
		{
			return Math.Clamp(x / w, 0.03, 0.97);
		}
		double num = (double)_cmpLoadedW / (double)_cmpLoadedH;
		double num2 = ((w / h > num) ? (h * num) : w);
		double num3 = (w - num2) / 2.0;
		return Math.Clamp((x - num3) / num2, 0.03, 0.97);
	}

	/// <summary>
	/// Left/Right compare fallback ticker.
	/// 2026-11-24: PositionChanged goes silent in practice, so control logic
	/// must not depend on it. Drive wrap/restart from a 200ms ticker.
	/// </summary>
	private void EnsureCmpTimer()
	{
		try
		{
			if (_cmpTimer == null)
			{
				_cmpTimer = new DispatcherTimer
				{
					Interval = TimeSpan.FromMilliseconds(200)
				};
				_cmpTimer.Tick += CmpTick;
			}
			if (!_cmpTimer.IsEnabled)
			{
				_cmpTimer.Start();
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#cmpTimerStart", ex);
		}
	}

	private void CmpTick(object? sender, object e)
	{
		if (UserSeeking) return;
		try
		{
			if (UseSelectedRangeBar && !_bothMode && !_splitMode)
			{
				MediaPlayer? origMp = (_compareMode ? PreviewPlayer : (_srcPlayer ?? PreviewPlayer))?.MediaPlayer;
				MediaPlaybackSession? origSe = origMp?.PlaybackSession;
				if (origMp != null && origSe != null)
				{
					double pos = origSe.Position.TotalSeconds;
					bool playing = origSe.PlaybackState == MediaPlaybackState.Playing;
					if (playing)
					{
						EnforceSegmentBounds(origMp, origSe, pos, sourceAxis: true);
						pos = origSe.Position.TotalSeconds;
					}
					if (!_cmpSeekDrag && CmpSeek != null)
					{
						double segLen = Math.Max(0.2, PlaybackLength);
						double rel = Math.Clamp(pos - PlaybackStart, 0.0, segLen);
						double pct = Math.Clamp(rel / segLen * 100.0, 0.0, 100.0);
						_cmpSeekSync = true;
						try
						{
							if (Math.Abs(CmpSeek.Value - pct) > 0.35)
							{
								CmpSeek.Value = pct;
							}
							if (CmpTime != null)
							{
								CmpTime.Text = EffTime(PlaybackStart + rel) + " / " + EffTime(PlaybackStart + segLen);
							}
						}
						finally
						{
							_cmpSeekSync = false;
						}
					}
				}
				return;
			}
			if ((!_compareMode && !_instantPairActive) || _bothMode || _cmpSingle || !_effHasResult || !IsPreviewOverlayActive)
			{
				return;
			}
			MediaPlaybackSession? src = _origSessionCache ?? PreviewPlayer?.MediaPlayer?.PlaybackSession;
			MediaPlaybackSession? eff = EffectPlayer?.MediaPlayer?.PlaybackSession;
			if (src == null || eff == null)
			{
				return;
			}
			double origBase = EffectiveOrigStart;
			double len = Math.Max(0.2, PlaybackLength);
			double effPos = eff.Position.TotalSeconds;
			double srcPos = src.Position.TotalSeconds - origBase;
			long now = Environment.TickCount64;
			if (!_cmpUserPlaying)
			{
				if (src.PlaybackState == MediaPlaybackState.Playing)
				{
					src.MediaPlayer?.Pause();
				}
				if (eff.PlaybackState == MediaPlaybackState.Playing)
				{
					eff.MediaPlayer?.Pause();
				}
				return;
			}
			bool atEnd = effPos >= len - 0.06 || srcPos >= len - 0.06;
			if (atEnd)
			{
				if (!_loopSeg)
				{
					// 非循环到尾后必须同时撤销播放意图。否则用户回拖后，防卡死逻辑会重新起播。
					_cmpUserPlaying = false;
					_cmpStoppedTicks = 0;
					SetCmpPlayGlyph(playing: false);
					try
					{
						src.MediaPlayer?.Pause();
						eff.MediaPlayer?.Pause();
						double last = Math.Max(0.0, len - 0.02);
						src.Position = TimeSpan.FromSeconds(origBase + last);
						eff.Position = TimeSpan.FromSeconds(last);
					}
					catch (Exception exStop)
					{
						QuietWarn("VideoView.xaml.cs#cmpStopAtEnd", exStop);
					}
					AppLogger.Info("[cmp] stop at segment end");
					return;
				}
				// 两个 UI 定时器均在同一线程，按 _cmpWrapArmed 和冷却时间保证每段只回绕一次。
				if (_cmpWrapArmed && now - _cmpLastWrapAt >= 320)
				{
					_cmpWrapArmed = false;
					_cmpLastWrapAt = now;
					_cmpWrapAt = now;
					_cmpSegPlayedToEnd = false;
					_compareClock.Reset();
					SyncBothRateOnly(src.MediaPlayer, eff.MediaPlayer);
					_cmpLastEffRel = 0.0;
					_cmpLastSrcRel = 0.0;
					AppLogger.Info($"[cmp] wrap eff={effPos:0.###} src={srcPos:0.###} len={len:0.###} base={origBase:0.###}");
					try
					{
						eff.Position = TimeSpan.Zero;
						if (eff.PlaybackState != MediaPlaybackState.Playing) eff.MediaPlayer?.Play();
					}
					catch (Exception exWrapA)
					{
						QuietWarn("VideoView.xaml.cs#cmpTickWrapA", exWrapA);
					}
					try
					{
						src.Position = TimeSpan.FromSeconds(origBase);
						if (src.PlaybackState != MediaPlaybackState.Playing) src.MediaPlayer?.Play();
					}
					catch (Exception exWrapB)
					{
						QuietWarn("VideoView.xaml.cs#cmpTickWrapB", exWrapB);
					}
				}
				return;
			}
			// 回绕那一刻两路都在 seek,状态会短暂变成非 Playing;连续两拍都停才算真停,免得误拉。
			bool bothStopped = src.PlaybackState != MediaPlaybackState.Playing && eff.PlaybackState != MediaPlaybackState.Playing;
			_cmpStoppedTicks = bothStopped ? (_cmpStoppedTicks + 1) : 0;
			if (_cmpStoppedTicks >= 2 && now - _cmpRestartAt >= 1000)
			{
				_cmpRestartAt = now;
				AppLogger.Info("[cmp] both stopped, restart");
				try
				{
					eff.MediaPlayer?.Play();
					src.MediaPlayer?.Play();
				}
				catch (Exception exRestart)
				{
					QuietWarn("VideoView.xaml.cs#cmpTickRestart", exRestart);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#cmpTick", ex);
		}
	}
	private void SetCompareSync(bool on)
	{
		// 解绑时必须使用原先订阅过的会话。切换素材之后控件可能已经换成另一播放器。
		MediaPlaybackSession? session = null;
		if (on)
		{
			try
			{
				_origMpCache = PreviewPlayer.MediaPlayer;
				_origSessionCache = _origMpCache?.PlaybackSession;
				_cmpPosMpCache = EffectPlayer.MediaPlayer;
				session = _cmpPosMpCache?.PlaybackSession;
			}
			catch (Exception ex) { QuietWarn("获取对比播放器", ex); }
		}
		if (!ReferenceEquals(_observedCompareSession, session))
		{
			if (_observedCompareSession is { } old)
			{
				_observedCompareSession = null;
				try { old.PositionChanged -= ComparePositionChanged; }
				catch (Exception ex) { QuietWarn("解绑对比位置回调", ex); }
				try { old.PlaybackStateChanged -= CompareStateChanged; }
				catch (Exception ex) { QuietWarn("解绑对比状态回调", ex); }
			}
			if (session != null)
			{
				_observedCompareSession = session;
				try { session.PositionChanged += ComparePositionChanged; }
				catch (Exception ex) { QuietWarn("订阅对比位置回调", ex); }
				try { session.PlaybackStateChanged += CompareStateChanged; }
				catch (Exception ex) { QuietWarn("订阅对比状态回调", ex); }
			}
		}
		EnsureCompareWatchdog(on && !_cmpSingle && !_bothMode);
	}

	private void ComparePositionChanged(MediaPlaybackSession s, object args)
	{
		OnUiThread(() =>
		{
			if (!_compareMode || _bothMode || UserSeeking) return;
			if (!ReferenceEquals(s, _observedCompareSession) || !IsPreviewOverlayActive) return;
			// 在 UI 队列执行时重新读当前位置，拖动、关闭或切换后不能再套用旧样本。
			double clipPos = s.Position.TotalSeconds;
			double clipDur = s.NaturalDuration.TotalSeconds;
			bool clipPlaying = s.PlaybackState == MediaPlaybackState.Playing;
			bool atEnd = clipDur > 0.05 && clipPos >= clipDur - 0.03;
			_cmpPosEvents++;
			_cmpPosLastAt = Environment.TickCount64;
			MaybeLogGroundData("位置回调", clipPos, clipDur, clipPlaying, atEnd,
				_origSessionCache?.PlaybackState == MediaPlaybackState.Playing);
			NoteSeekMaybeLanded(_cmpPosMpCache, clipPos);
			PlayWatchPositionMoved();

			// 双流的播放、段尾与定位统一由 UI 时钟处理。此处只处理合成单片的循环。
			if (!_cmpSingle) return;
			if (clipPos > 0.22 && clipPos < clipDur - 0.22) _cmpWrapArmed = true;
			bool loop = _loopSeg && atEnd && (clipPlaying || _cmpSegPlayedToEnd)
				&& _cmpWrapArmed && Environment.TickCount64 - _cmpLastWrapAt >= 320;
			_cmpSegPlayedToEnd = clipPlaying && !atEnd;
			if (loop)
			{
				_cmpWrapArmed = false;
				_cmpLastWrapAt = _cmpWrapAt = Environment.TickCount64;
				_cmpSegPlayedToEnd = false;
				s.Position = TimeSpan.Zero;
				s.MediaPlayer?.Play();
				return;
			}
			if (CmpSeek == null || BothDrivesBar() || _cmpPosLastAt - _cmpUiTick < 500) return;
			_cmpUiTick = _cmpPosLastAt;
			_cmpSeekSync = true;
			try
			{
				if (clipDur > 0.05)
				{
					double percent = Math.Clamp(clipPos / clipDur * 100.0, 0.0, 100.0);
					if (Math.Abs(CmpSeek.Value - percent) > 0.5) CmpSeek.Value = percent;
				}
				if (CmpTime != null)
				{
					double span = clipDur > 0.0 ? clipDur : PlaybackLength;
					CmpTime.Text = EffTime(PlaybackStart + clipPos) + " / " + EffTime(PlaybackStart + span);
				}
			}
			finally { _cmpSeekSync = false; }
		});
	}

	private void CompareStateChanged(MediaPlaybackSession s, object args)
	{
		OnUiThread(() =>
		{
			if (!_compareMode || _bothMode || UserSeeking ||
				!ReferenceEquals(s, _observedCompareSession) || !IsPreviewOverlayActive) return;
			PlayWatchStateChanged();
			bool playing = s.PlaybackState == MediaPlaybackState.Playing;
			SetCmpPlayGlyph(playing && (_cmpSingle || _cmpUserPlaying));
			ShowCompareBarTemporarily();
			if (!playing) _cmpBarTimer?.Stop();
		});
	}

	private bool PowerShellHintDue()
	{
		long tickCount = Environment.TickCount64;
		if (tickCount - _psHintTick < 10000)
		{
			return false;
		}
		_psHintTick = tickCount;
		return true;
	}

	private double ZoomNow()
	{
		return _zoomZ;
	}

	private void PreviewBusy(bool on, [CallerMemberName] string from = "")
	{
		try
		{
			ProgressRing previewBusyRing = PreviewBusyRing;
			if (previewBusyRing == null)
			{
				return;
			}
			previewBusyRing.IsActive = on;
			previewBusyRing.Visibility = ((!on) ? Visibility.Collapsed : Visibility.Visible);
			Log("[转圈] " + (on ? "开" : "关") + " 来自 " + from);
			if (!on)
			{
				_previewBusyTimer?.Stop();
				return;
			}
			if (_previewBusyTimer == null)
			{
				Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue = _uiQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
				if (dispatcherQueue == null)
				{
					return;
				}
				_previewBusyTimer = dispatcherQueue.CreateTimer();
				_previewBusyTimer.Interval = TimeSpan.FromSeconds(4.0);
				_previewBusyTimer.IsRepeating = false;
				_previewBusyTimer.Tick += delegate
				{
					PreviewBusy(on: false, "超时兜底");
				};
			}
			_previewBusyTimer?.Stop();
			_previewBusyTimer?.Start();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#busy", ex);
		}
	}

	private void UpdateZoomPixelBase(MediaPlayer mp)
	{
		try
		{
			if (mp == null)
			{
				return;
			}
			MediaPlaybackSession playbackSession = mp.PlaybackSession;
			if (playbackSession == null)
			{
				return;
			}
			int naturalVideoWidth = (int)playbackSession.NaturalVideoWidth;
			int naturalVideoHeight = (int)playbackSession.NaturalVideoHeight;
			if (naturalVideoWidth > 0 && naturalVideoHeight > 0)
			{
				PreviewBusy(on: false, "UpdateZoomPixelBase");
				if (naturalVideoWidth != _zoomPixW || naturalVideoHeight != _zoomPixH)
				{
					_zoomPixW = naturalVideoWidth;
					_zoomPixH = naturalVideoHeight;
					UpdateZoomUi();
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomPix", ex);
		}
	}

	private void UpdateZoomUi()
	{
		if (_zoomUiSync)
		{
			return;
		}
		try
		{
			_zoomUiSync = true;
			double num = ZoomNow();
			if (ZoomSlider != null)
			{
				int num2 = (int)Math.Round(num * 100.0);
				if (Math.Abs(ZoomSlider.Value - (double)num2) >= 1.0)
				{
					ZoomSlider.Value = Math.Clamp(num2, 100, 800);
				}
			}
			if (ZoomLabel != null)
			{
				ZoomLabel.Text = ((num <= 1.001) ? "适应" : $"{num * 100.0:0}%");
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomUi", ex);
		}
		finally
		{
			_zoomUiSync = false;
		}
	}

	private void ZoomTo(double target, Point? anchorInPane = null)
	{
		try
		{
			if (!(ZoomScroll == null))
			{
				target = Math.Clamp(target, 1.0, 8.0);
				if (Math.Abs(target - _zoomZ) < 0.0005)
				{
					UpdateZoomUi();
					return;
				}
				ScrollViewer scrollViewer = (_bothMode ? (BothScrollL ?? ZoomScroll) : ZoomScroll);
				// 【2026-11-23 自检修复】缩放锚点原来固定读 ZoomScroll 的视口尺寸,可是双视口模式下
				// ZoomScroll 是 Collapsed —— 视口宽高是 0(或上一次留下的旧值),于是点缩放、"适应窗口"
				// 之后画面往左上角跑,而不是以画面中心缩放。改成读上面已经选好的那个滚动容器,
				// 视口还没量出来(<8)就退一步用它的实际尺寸。
				double 视口宽 = scrollViewer?.ViewportWidth ?? 0.0;
				double 视口高 = scrollViewer?.ViewportHeight ?? 0.0;
				if (视口宽 < 8.0)
				{
					视口宽 = scrollViewer?.ActualWidth ?? 0.0;
				}
				if (视口高 < 8.0)
				{
					视口高 = scrollViewer?.ActualHeight ?? 0.0;
				}
				Point point = anchorInPane ?? new Point(视口宽 / 2.0, 视口高 / 2.0);
				double num = scrollViewer?.HorizontalOffset ?? 0.0;
				double num2 = scrollViewer?.VerticalOffset ?? 0.0;
				double num3 = target / Math.Max(0.0001, _zoomZ);
				_zoomZ = target;
				_panX = (num + point.X) * num3 - point.X;
				_panY = (num2 + point.Y) * num3 - point.Y;
				if (_compareMode && !_bothMode && !_splitHandleDrag)
				{
					_compareSplit = 0.5;
					_splitRatio = 0.5;
				}
				ClampZoomPan();
				ApplyZoomTransform();
				UpdateZoomUi();
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomTo", ex);
		}
	}

	private void PanZoomBy(double dx, double dy)
	{
		if (!(Math.Abs(dx) < 0.01) || !(Math.Abs(dy) < 0.01))
		{
			_panX -= dx;
			_panY -= dy;
			ClampZoomPan();
			ApplyZoomTransform();
		}
	}

	private void ClampZoomPan()
	{
		ScrollViewer scrollViewer = (_bothMode ? (BothScrollL ?? BothScrollR) : ZoomScroll);
		double num = scrollViewer?.ViewportWidth ?? 0.0;
		double num2 = scrollViewer?.ViewportHeight ?? 0.0;
		if (num < 8.0)
		{
			num = scrollViewer?.ActualWidth ?? 0.0;
		}
		if (num2 < 8.0)
		{
			num2 = scrollViewer?.ActualHeight ?? 0.0;
		}
		if (!(num < 8.0) && !(num2 < 8.0))
		{
			_panX = Math.Clamp(_panX, 0.0, Math.Max(0.0, num * (_zoomZ - 1.0)));
			_panY = Math.Clamp(_panY, 0.0, Math.Max(0.0, num2 * (_zoomZ - 1.0)));
		}
	}

	private void ApplyZoomTransform()
	{
		try
		{
			if (_bothMode)
			{
				_bothSyncScroll = true;
				_bothSyncSuppressUntil = Environment.TickCount64 + 180;
				try
				{
					float z = (float)Math.Clamp(_zoomZ, 1.0, 8.0);
					double vwL = (BothScrollL?.ViewportWidth > 8.0) ? BothScrollL.ViewportWidth : (BothScrollL?.ActualWidth ?? 0.0);
					double vhL = (BothScrollL?.ViewportHeight > 8.0) ? BothScrollL.ViewportHeight : (BothScrollL?.ActualHeight ?? 0.0);
					double maxHL = Math.Max(0.0, vwL * (z - 1.0));
					double maxVL = Math.Max(0.0, vhL * (z - 1.0));
					double rx = (maxHL > 1.0) ? Math.Clamp(_panX / maxHL, 0.0, 1.0) : 0.0;
					double ry = (maxVL > 1.0) ? Math.Clamp(_panY / maxVL, 0.0, 1.0) : 0.0;
					double targetXL = rx * maxHL;
					double targetYL = ry * maxVL;
					bool needDeferPanL = BothScrollL != null && z > 1.001f && BothScrollL.ScrollableWidth < targetXL - 1.0;
					BothScrollL?.ChangeView(targetXL, targetYL, z, disableAnimation: true);

					double vwR = (BothScrollR?.ViewportWidth > 8.0) ? BothScrollR.ViewportWidth : (BothScrollR?.ActualWidth ?? vwL);
					double vhR = (BothScrollR?.ViewportHeight > 8.0) ? BothScrollR.ViewportHeight : (BothScrollR?.ActualHeight ?? vhL);
					double maxHR = Math.Max(0.0, vwR * (z - 1.0));
					double maxVR = Math.Max(0.0, vhR * (z - 1.0));
					double targetXR = rx * maxHR;
					double targetYR = ry * maxVR;
					bool needDeferPanR = BothScrollR != null && z > 1.001f && BothScrollR.ScrollableWidth < targetXR - 1.0;
					BothScrollR?.ChangeView(targetXR, targetYR, z, disableAnimation: true);

					// WinUI 3 ScrollViewer 首次从 1.0x 放大时当帧 ScrollableWidth=0 会把偏移截断为 (0,0)，下一帧补写居中锚点
					if (needDeferPanL || needDeferPanR)
					{
						double capZ = _zoomZ;
						DispatcherQueue?.TryEnqueue(() =>
						{
							if (!_bothMode || Math.Abs(_zoomZ - capZ) > 0.01) return;
							_bothSyncScroll = true;
							_bothSyncSuppressUntil = Environment.TickCount64 + 180;
							try
							{
								BothScrollL?.ChangeView(targetXL, targetYL, null, disableAnimation: true);
								BothScrollR?.ChangeView(targetXR, targetYR, null, disableAnimation: true);
							}
							finally
							{
								_bothSyncScroll = false;
							}
						});
					}
				}
				finally
				{
					_bothSyncScroll = false;
				}
				return;
			}
			bool needDeferZoomScroll = ZoomScroll != null && _zoomZ > 1.001 && (ZoomScroll.ScrollableWidth < _panX - 1.0 || ZoomScroll.ScrollableHeight < _panY - 1.0);
			double targetPanX = _panX;
			double targetPanY = _panY;
			ZoomScroll?.ChangeView(targetPanX, targetPanY, (float)_zoomZ, disableAnimation: true);
			if (needDeferZoomScroll)
			{
				double capZ = _zoomZ;
				DispatcherQueue?.TryEnqueue(() =>
				{
					if (_bothMode || ZoomScroll == null || Math.Abs(_zoomZ - capZ) > 0.01) return;
					ZoomScroll.ChangeView(targetPanX, targetPanY, null, disableAnimation: true);
				});
			}
			if (_twoFileBoth)
			{
				ApplyTwoFileSplitClipsForCurrentZoom();
			}
			else if (_origHalfLeft)
			{
				ApplyOrigHalfClipForCurrentZoom();
			}
			else if (!_effHasResult && string.IsNullOrEmpty(_effOutPath) && _previewViewMode == 3)
			{
				SyncPendingSplitColumn();
			}
			else if (_splitMode)
			{
				UpdateSplitClips();
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomApply", ex);
		}
	}

	private void QueueZoomApply()
	{
		if (_zoomApplyQueued)
		{
			return;
		}
		Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue = _uiQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
		if (dispatcherQueue == null)
		{
			ApplyZoomNow();
			return;
		}
		_zoomApplyQueued = true;
		dispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, delegate
		{
			_zoomApplyQueued = false;
			ApplyZoomNow();
		});
	}

	private void ApplyZoomNow()
	{
		ApplyZoomTransform();
	}

	private List<ScrollViewer> BothScrolls()
	{
		return new List<ScrollViewer> { BothScrollL, BothScrollR };
	}

	private bool ApplySplitMode(bool on)
	{
		try
		{
			if (SplitOverlay == null)
			{
				return false;
			}
			if (on && !IsPreviewOverlayActive)
			{
				AppLogger.Info("[预览] 预览页不可见或页面未加载，跳过左右对比启动");
				return false;
			}
			bool wasSplit = _splitMode;
			_splitMode = on;
			SplitOverlay.Visibility = ((!on) ? Visibility.Collapsed : Visibility.Visible);
			if (!on)
			{
				StopSplitSync();
				try
				{
					CmpPlayerHostTop.Clip = null;
					CmpPlayerHostBottom.Clip = null;
					// 【P2-2】只有确实进入过左右对比（自建播放器）才摘下并释放，
					// 绝不误伤单视图「看原片/看处理效果」复用 CmpPlayerTop/Bottom.Source 的默认播放器。
					if (wasSplit || !string.IsNullOrEmpty(_splitSrcL) || !string.IsNullOrEmpty(_splitSrcR))
					{
						DetachAndReleaseMediaPlayer(CmpPlayerTop);
						DetachAndReleaseMediaPlayer(CmpPlayerBottom);
					}
					else
					{
						CmpPlayerTop?.MediaPlayer?.Pause();
						CmpPlayerBottom?.MediaPlayer?.Pause();
					}
					_splitSrcL = "";
					_splitSrcR = "";
					_splitUserPlaying = false;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#splitTeardown", ex);
				}
				return false;
			}
			MediaPlayer[] array = new MediaPlayer[4]
			{
				EffectPlayer?.MediaPlayer,
				PreviewPlayer?.MediaPlayer,
				BothPlayerL?.MediaPlayer,
				BothPlayerR?.MediaPlayer
			};
			foreach (MediaPlayer mediaPlayer in array)
			{
				try
				{
					mediaPlayer?.Pause();
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#splitStopOld", ex2);
				}
			}
			string text = EffectiveOrigSourcePath;
			string text2 = _effOutPath ?? "";
			try
			{
				if (CmpPlayerTop != null && _splitSrcL != text)
				{
					try
					{
						CmpPlayerTop.MediaPlayer?.Pause();
					}
					catch (Exception ex3)
					{
						QuietWarn("VideoView.xaml.cs#splitRelL", ex3);
					}
					// 【P2-2】重建前清掉 SeekCoalescer 槽位并释放旧 MediaPlayer。
					DetachAndReleaseMediaPlayer(CmpPlayerTop);
					_splitSrcL = text;
				}
				if (CmpPlayerBottom != null && _splitSrcR != text2)
				{
					try
					{
						CmpPlayerBottom.MediaPlayer?.Pause();
					}
					catch (Exception ex4)
					{
						QuietWarn("VideoView.xaml.cs#splitRelR", ex4);
					}
					DetachAndReleaseMediaPlayer(CmpPlayerBottom);
					_splitSrcR = text2;
				}
				if (CmpPlayerTop != null && CmpPlayerTop.MediaPlayer == null && !string.IsNullOrEmpty(text) && File.Exists(text))
				{
					CmpPlayerTop.SetMediaPlayer(new MediaPlayer
					{
						Source = MediaSource.CreateFromUri(new Uri(text)),
						IsLoopingEnabled = false,
						IsMuted = _previewMuted
					});
				}
				if (CmpPlayerBottom != null && CmpPlayerBottom.MediaPlayer == null && !string.IsNullOrEmpty(_effOutPath) && File.Exists(_effOutPath))
				{
					CmpPlayerBottom.SetMediaPlayer(new MediaPlayer
					{
						Source = MediaSource.CreateFromUri(new Uri(_effOutPath)),
						// 【2026-11-23 自检修复】跟着「循环播放这一段」开关走(原来硬写 true)。
						IsLoopingEnabled = _loopSeg,
						IsMuted = true
					});
				}
			}
			catch (Exception ex5)
			{
				QuietWarn("VideoView.xaml.cs#splitSources", ex5);
			}
			if (CmpPlayerHostTop != null)
			{
				CmpPlayerHostTop.Visibility = Visibility.Visible;
			}
			if (CmpPlayerHostBottom != null)
			{
				CmpPlayerHostBottom.Visibility = Visibility.Visible;
			}
			_zoomZ = 1.0;
			_panX = 0.0;
			_panY = 0.0;
			ApplyZoomTransform();
			LayoutZoomPane();
			UpdateSplitClips();
			UpdateZoomUi();
			try
			{
				_splitUserPlaying = true;
				SetCmpPlayGlyph(playing: true);
				MediaPlayer mediaPlayer2 = CmpPlayerTop?.MediaPlayer;
				if ((object)mediaPlayer2 != null)
				{
					mediaPlayer2.IsLoopingEnabled = false;
					mediaPlayer2.Position = TimeSpan.FromSeconds(EffectiveOrigStart);
					mediaPlayer2.Play();
				}
				MediaPlayer mediaPlayer3 = CmpPlayerBottom?.MediaPlayer;
				if ((object)mediaPlayer3 != null)
				{
					// 【2026-12-04 · 阶段6】原生循环关闭：底栏回绕由 _splitTimer 统一预判，
					// 否则 bottomNativeWrapped 抢先触发，顶栏被提前归零。
					mediaPlayer3.IsLoopingEnabled = false;
					mediaPlayer3.Position = TimeSpan.Zero;
					mediaPlayer3.Play();
				}
				_splitWrapArmed = true;
				_splitLastBRel = -1.0;
				_splitLastWrapAt = Environment.TickCount64;
				// 【2026-11-23 自检修复】同 SetEffStart / ApplyBothMode:程序自己归零必须挡住
				// ValueChanged,否则「切到左右对比」这一下会被当成用户把进度条拖到 0,
				// 对两条正在播的播放器各 seek 一次(画面抖一下)。
				_cmpSeekSync = true;
				try
				{
					CmpSeek.Value = 0.0;
					if (CmpTime != null)
					{
						CmpTime.Text = EffTime(0.0) + " / " + EffTime(PlaybackLength);
					}
				}
				finally
				{
					_cmpSeekSync = false;
				}
			}
			catch (Exception ex6)
			{
				QuietWarn("VideoView.xaml.cs#splitPlay", ex6);
			}
			Log($"[左右对比] 进入:原片={_previewItem?.Path ?? "(null)"} 成片={_effOutPath ?? "(null)"} 比例={_splitRatio:0.###}");
			StartSplitSync();
			return true;
		}
		catch (Exception ex7)
		{
			QuietWarn("VideoView.xaml.cs#splitMode", ex7);
			return false;
		}
	}

	private void UpdateSplitClips()
	{
		try
		{
			if (!_splitMode)
			{
				return;
			}
			double num = PlayerArea?.ActualWidth ?? 0.0;
			double num2 = PlayerArea?.ActualHeight ?? 0.0;
			if (num < 8.0 || num2 < 8.0)
			{
				num = ZoomPane?.ActualWidth ?? 0.0;
				num2 = ZoomPane?.ActualHeight ?? 0.0;
			}
			if (!(num < 8.0) && !(num2 < 8.0))
			{
				double num3 = Math.Round(Math.Clamp(num * _splitRatio, 0.0, num));
				if (CmpPlayerHostTop != null)
				{
					CmpPlayerHostTop.Clip = new RectangleGeometry
					{
						Rect = new Rect(0.0, 0.0, num3, num2)
					};
				}
				if (CmpPlayerHostBottom != null)
				{
					CmpPlayerHostBottom.Clip = new RectangleGeometry
					{
						Rect = new Rect(num3, 0.0, Math.Max(0.0, num - num3), num2)
					};
				}
				if (SplitLine != null)
				{
					SplitLine.Height = num2;
					SplitLine.Margin = new Thickness(num3 - 1.0, 0.0, 0.0, 0.0);
				}
				if (SplitGrip != null)
				{
					SplitGrip.Margin = new Thickness(num3 - 15.0, 0.0, 0.0, 0.0);
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitClips", ex);
		}
	}

	private void SplitOverlay_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		if (_splitMode)
		{
			_splitDragging = true;
			try
			{
				(sender as UIElement)?.CapturePointer(e.Pointer);
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#splitCap", ex);
			}
			ApplySplitFromPointer(e);
			e.Handled = true;
		}
	}

	private void SplitOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (_splitMode && _splitDragging)
		{
			ApplySplitFromPointer(e);
			e.Handled = true;
		}
	}

	private void SplitOverlay_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (_splitDragging)
		{
			_splitDragging = false;
			try
			{
				(sender as UIElement)?.ReleasePointerCapture(e.Pointer);
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#splitRel", ex);
			}
			e.Handled = true;
		}
	}

	private void SplitOverlay_PointerExited(object sender, PointerRoutedEventArgs e)
	{
	}

	private void ApplySplitFromPointer(PointerRoutedEventArgs e)
	{
		try
		{
			double num = PlayerArea?.ActualWidth ?? 0.0;
			if (!(num < 8.0))
			{
				PointerPoint currentPoint = e.GetCurrentPoint(PlayerArea);
				_splitRatio = Math.Clamp(currentPoint.Position.X / num, 0.02, 0.98);
				UpdateSplitClips();
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitApply", ex);
		}
	}

	private void StartSplitSync()
	{
		try
		{
			StopSplitSync();
			_splitWrapArmed = true;
			_splitLastBRel = -1.0;
			_splitLastWrapAt = Environment.TickCount64;
			// 【2026-12-04 · 阶段6】底栏等顶栏的起等时刻（每段一次，最长 650ms）
			long bottomWaitStartAt = 0;
			_splitTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(50.0)
			};
			_splitTimer.Tick += delegate
			{
				try
				{
					if (!IsPreviewOverlayActive)
					{
						StopSplitSync();
						return;
					}
					if (_splitMode)
					{
						MediaPlayer mediaPlayer = CmpPlayerBottom?.MediaPlayer;
						MediaPlayer mediaPlayer2 = CmpPlayerTop?.MediaPlayer;
						if (!(mediaPlayer == null) && !(mediaPlayer2 == null))
						{
							if (!_splitUserPlaying)
							{
								bottomWaitStartAt = 0;
								MediaPlaybackSession playbackSession = mediaPlayer2.PlaybackSession;
								if ((object)playbackSession != null && playbackSession.PlaybackState == MediaPlaybackState.Playing)
								{
									mediaPlayer2.Pause();
								}
								MediaPlaybackSession playbackSession2 = mediaPlayer.PlaybackSession;
								if ((object)playbackSession2 != null && playbackSession2.PlaybackState == MediaPlaybackState.Playing)
								{
									mediaPlayer.Pause();
								}
							}
							else
							{
								long nowSplit = Environment.TickCount64;
								double origBase = EffectiveOrigStart;
								double num = Math.Max(0.2, PlaybackLength);
								double num2 = mediaPlayer.Position.TotalSeconds;
								double srcRel = mediaPlayer2.Position.TotalSeconds - origBase;
								double lead = Math.Clamp(num * 0.08, 0.08, 0.14);
								// 唯一主时钟 = 底栏效果片(mediaPlayer)：只要底栏进入中段即重新武装回绕
								if (num > 0.5 && num2 > 0.22 && num2 < num - 0.22)
								{
									_splitWrapArmed = true;
								}
								// 起跑线对齐：回绕后顶栏原片先在段首暂停，等底栏 75fps 效果片时钟走出 >=0.02s（或超时 350ms）再同步开跑
								bool topHoldingAtStart = false;
								if (bottomWaitStartAt > 0)
								{
									if (num2 >= 0.02 || (nowSplit - bottomWaitStartAt) >= 350)
									{
										bottomWaitStartAt = 0;
										try { mediaPlayer2.Play(); } catch { }
									}
									else
									{
										topHoldingAtStart = true;
										if (mediaPlayer2.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing)
										{
											try { mediaPlayer2.Pause(); } catch { }
										}
									}
								}
								// 检测底栏原生回绕 / 底栏到达段尾 / 防死锁兜底（底栏意外停在片尾）
								bool bottomNativeWrapped = _loopSeg && num > 0.4 && _splitLastBRel > num * 0.6 && num2 < 0.28;
								bool bottomAtEnd = num2 >= num - lead;
								bool bottomStuckAtEnd = _loopSeg && num2 >= num - 0.18
									&& mediaPlayer.PlaybackSession?.PlaybackState != MediaPlaybackState.Playing
									&& (nowSplit - _splitLastWrapAt) >= 250;
								// 若顶栏原片早于底栏到尾，仅暂停顶栏在尾帧静候底栏播满整段，绝不抢跑截断底栏
								bool topHoldingAtEnd = _loopSeg && !topHoldingAtStart && !bottomAtEnd && !bottomNativeWrapped && srcRel >= num - 0.04;
								if (topHoldingAtEnd && mediaPlayer2.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing)
								{
									try { mediaPlayer2.Pause(); } catch { }
								}
								_splitLastBRel = num2;
								if (bottomNativeWrapped || bottomStuckAtEnd || (bottomAtEnd && _splitWrapArmed))
								{
									if (!_loopSeg)
									{
										_splitWrapArmed = false;
										_splitUserPlaying = false;
										bottomWaitStartAt = 0;
										try
										{
											mediaPlayer.Pause();
											mediaPlayer2.Pause();
											mediaPlayer.Position = TimeSpan.FromSeconds(Math.Max(0.0, num - 0.02));
											mediaPlayer2.Position = TimeSpan.FromSeconds(Math.Max(origBase, origBase + num - 0.02));
										}
										catch (Exception exLoop)
										{
											QuietWarn("VideoView.xaml.cs#splitStopAtEnd", exLoop);
										}
										_cmpSeekSync = true;
										try
										{
											CmpSeek.Value = 100.0;
											if (CmpTime != null)
											{
												CmpTime.Text = EffTime(PlaybackStart + num) + " / " + EffTime(PlaybackStart + num);
											}
										}
										finally
										{
											_cmpSeekSync = false;
										}
										SetCmpPlayGlyph(playing: false);
										return;
									}
									// 效果片主时钟同拍热回绕：底栏立即重播，顶栏归零并进入起跑线对齐等待底栏出帧
									_splitWrapArmed = false;
									_splitLastWrapAt = nowSplit;
									bottomWaitStartAt = nowSplit;
									topHoldingAtStart = true;
									topHoldingAtEnd = false;
									if (!bottomNativeWrapped)
									{
										mediaPlayer.Position = TimeSpan.Zero;
									}
									if (mediaPlayer.PlaybackSession?.PlaybackState != MediaPlaybackState.Playing)
									{
										mediaPlayer.Play();
									}
									try
									{
										mediaPlayer2.Pause();
										mediaPlayer2.Position = TimeSpan.FromSeconds(origBase);
									}
									catch
									{
									}
									num2 = 0.0;
									_splitLastBRel = 0.0;
								}
								// 回绕后 500ms 静默窗及起跑/尾帧等待期禁止二次硬 Seek 纠偏，杜绝刚回绕完再 flush 闪黑
								if (!topHoldingAtStart && !topHoldingAtEnd && nowSplit - _splitLastWrapAt >= 500)
								{
									double num3 = origBase + Math.Clamp(num2, 0.0, num);
									if (Math.Abs(mediaPlayer2.Position.TotalSeconds - num3) > 0.25)
									{
										mediaPlayer2.Position = TimeSpan.FromSeconds(num3);
									}
								}
								if (!topHoldingAtStart && !topHoldingAtEnd)
								{
									MediaPlaybackSession playbackSession3 = mediaPlayer2.PlaybackSession;
									if ((object)playbackSession3 == null || playbackSession3.PlaybackState != MediaPlaybackState.Playing)
									{
										mediaPlayer2.Play();
									}
								}
								MediaPlaybackSession playbackSession4 = mediaPlayer.PlaybackSession;
								if ((object)playbackSession4 == null || playbackSession4.PlaybackState != MediaPlaybackState.Playing)
								{
									mediaPlayer.Play();
								}
								if (nowSplit - _splitUiTick >= 160)
								{
									_splitUiTick = nowSplit;
									double num4 = Math.Clamp(num2, 0.0, num);
									_cmpSeekSync = true;
									try
									{
										CmpSeek.Value = num4 / num * 100.0;
										if (CmpTime != null)
										{
											CmpTime.Text = EffTime(PlaybackStart + num4) + " / " + EffTime(PlaybackStart + PlaybackLength);
										}
									}
									finally
									{
										_cmpSeekSync = false;
									}
								}
							}
						}
					}
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#splitTick", ex);
				}
			};
			_splitTimer.Start();
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#splitSyncOn", ex2);
		}
	}

	private void StopSplitSync()
	{
		try
		{
			_splitTimer?.Stop();
			_splitTimer = null;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitSyncOff", ex);
		}
	}

	private void ToggleSplitPlayback()
	{
		try
		{
			_splitUserPlaying = !_splitUserPlaying;
			SetCmpPlayGlyph(_splitUserPlaying);
			MediaPlayer mediaPlayer = CmpPlayerTop?.MediaPlayer;
			MediaPlayer mediaPlayer2 = CmpPlayerBottom?.MediaPlayer;
			if (_splitUserPlaying)
			{
				MediaPlaybackSession mediaPlaybackSession = mediaPlayer2?.PlaybackSession;
				if ((object)mediaPlaybackSession != null && mediaPlaybackSession.NaturalDuration.TotalSeconds > 0.2 && mediaPlayer2.Position > mediaPlaybackSession.NaturalDuration - TimeSpan.FromMilliseconds(200.0))
				{
					mediaPlayer2.Position = TimeSpan.Zero;
				}
				mediaPlayer2?.Play();
				mediaPlayer?.Play();
			}
			else
			{
				mediaPlayer?.Pause();
				mediaPlayer2?.Pause();
			}
			Log("[左右对比] 播放条 → " + (_splitUserPlaying ? "播" : "停"));
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitToggle", ex);
		}
	}

	private bool ApplyBothMode(bool on)
	{
		try
		{
			if (BothViewports == null)
			{
				return false;
			}
			if (on && !IsPreviewOverlayActive)
			{
				AppLogger.Info("[预览] 预览页不可见或页面未加载，跳过双视口启动");
				return false;
			}
			bool wasBoth = _bothMode;
			_bothMode = on;
			if (on)
			{
				EnsureCompareWatchdog(on: false);
			}
			BothViewports.Visibility = ((!on) ? Visibility.Collapsed : Visibility.Visible);
			if (ZoomScroll != null)
			{
				ZoomScroll.Visibility = (on ? Visibility.Collapsed : Visibility.Visible);
			}
			// 【2026-11-24 删除】这里原来单独开关 BothSplitLine(第二条不可拖的 1px 线)。
			// 现在三种视图共用 CompareSplitter,由 RefreshSplitterPlacement 统一管理显隐与位置。
			if (!on)
			{
				// 【2026-11-23 自检修复】这一路以前只有调用方主动调,退出预览时没人调 ⇒ 后台继续播。
				// 现在 PreviewClose_Click 会调它,记一行,便于从日志确认"真的停了"。
				try
				{
					AppLogger.Info("[双视口] 退出:停同步、清空左右两个播放器");
				}
				catch
				{
				}
				StopBothSync();
				try
				{
					// 【P2-2】退出双视口即摘下并释放自建播放器，避免旧 MediaPlayer 与文件句柄泄漏（BothPlayerL/R 专用于本模式）。
					if (wasBoth || !string.IsNullOrEmpty(_bothSrcL) || !string.IsNullOrEmpty(_bothSrcR)
						|| BothPlayerL?.MediaPlayer != null || BothPlayerR?.MediaPlayer != null)
					{
						MediaPlayer? oldL = BothPlayerL?.MediaPlayer;
						MediaPlayer? oldR = BothPlayerR?.MediaPlayer;
						BothPlayerL?.SetMediaPlayer(null);
						BothPlayerR?.SetMediaPlayer(null);
						ReleaseDetachedMediaPlayer(oldL);
						ReleaseDetachedMediaPlayer(oldR);
					}
					else
					{
						BothPlayerL?.MediaPlayer?.Pause();
						BothPlayerR?.MediaPlayer?.Pause();
					}
					_bothSrcL = "";
					_bothSrcR = "";
					_bothUserPlaying = false;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#bothTeardown", ex);
				}
				return false;
			}
			MediaPlayer[] array = new MediaPlayer[4]
			{
				EffectPlayer?.MediaPlayer,
				PreviewPlayer?.MediaPlayer,
				CmpPlayerTop?.MediaPlayer,
				CmpPlayerBottom?.MediaPlayer
			};
			foreach (MediaPlayer mediaPlayer in array)
			{
				try
				{
					mediaPlayer?.Pause();
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#bothStopOld", ex2);
				}
			}
			try
			{
				MediaPlayer mediaPlayer2 = BothPlayerL?.MediaPlayer;
				if ((object)mediaPlayer2 != null)
				{
					mediaPlayer2.IsMuted = _previewMuted;
				}
				MediaPlayer mediaPlayer3 = BothPlayerR?.MediaPlayer;
				if ((object)mediaPlayer3 != null)
				{
					mediaPlayer3.IsMuted = true;
				}
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#bothAudio", ex3);
			}
			try
			{
				string text = EffectiveOrigSourcePath;
				string text2 = _effOutPath ?? "";
				if (BothPlayerL != null && _bothSrcL != text)
				{
					try
					{
						BothPlayerL.MediaPlayer?.Pause();
					}
					catch (Exception ex4)
					{
						QuietWarn("VideoView.xaml.cs#bothRelL", ex4);
					}
					// 【P2-2】重建前清掉 SeekCoalescer 槽位并释放旧 MediaPlayer。
					DetachAndReleaseMediaPlayer(BothPlayerL);
					_bothSrcL = text;
				}
				if (BothPlayerR != null && _bothSrcR != text2)
				{
					try
					{
						BothPlayerR.MediaPlayer?.Pause();
					}
					catch (Exception ex5)
					{
						QuietWarn("VideoView.xaml.cs#bothRelR", ex5);
					}
					DetachAndReleaseMediaPlayer(BothPlayerR);
					_bothSrcR = text2;
				}
				if (BothPlayerL != null && BothPlayerL.MediaPlayer == null && !string.IsNullOrEmpty(text) && File.Exists(text))
				{
					BothPlayerL.SetMediaPlayer(new MediaPlayer
					{
						Source = MediaSource.CreateFromUri(new Uri(text)),
						// 【2026-11-23 自检修复】这里原来硬写 true,于是「循环播放这一段」在 A/B 里关不掉。
						IsLoopingEnabled = _loopSeg,
						IsMuted = _previewMuted
					});
				}
				if (BothPlayerR != null && BothPlayerR.MediaPlayer == null && !string.IsNullOrEmpty(_effOutPath) && File.Exists(_effOutPath))
				{
					BothPlayerR.SetMediaPlayer(new MediaPlayer
					{
						Source = MediaSource.CreateFromUri(new Uri(_effOutPath)),
						// 同上:成片条跟着开关走,不然它自己一直循环,用户关掉也看不出区别。
						IsLoopingEnabled = _loopSeg,
						IsMuted = true
					});
				}
			}
			catch (Exception ex6)
			{
				QuietWarn("VideoView.xaml.cs#bothSources", ex6);
			}
			Log($"[双视口] 进入:原片={EffectiveOrigSourcePath} · 成片={_effOutPath ?? "(null)"} · 对齐原片={HasAlignedOrigClip}");
			_zoomZ = 1.0;
			_panX = 0.0;
			_panY = 0.0;
			ApplyZoomTransform();
			LayoutBothPanes();
			CenterBothScrolls();
			UpdateZoomUi();
			try
			{
				double origBase = EffectiveOrigStart;
				double span = Math.Max(0.2, PlaybackLength);
				bool hasResume = _hasPendingResume && _pendingResumeRelSec > 0.05;
				double startRel = (hasResume ? Math.Clamp(_pendingResumeRelSec, 0.0, Math.Max(0.0, span - 0.02)) : 0.0);
				bool wantPlay = (_hasPendingResume ? _pendingResumePlaying : true);
				_bothUserPlaying = wantPlay;
				SetCmpPlayGlyph(playing: wantPlay);
				MediaPlayer mediaPlayer4 = BothPlayerL?.MediaPlayer;
				if ((object)mediaPlayer4 != null)
				{
					mediaPlayer4.IsLoopingEnabled = false;
					mediaPlayer4.Position = TimeSpan.FromSeconds(origBase + startRel);
					if (wantPlay) mediaPlayer4.Play(); else mediaPlayer4.Pause();
				}
				MediaPlayer mediaPlayer5 = BothPlayerR?.MediaPlayer;
				if ((object)mediaPlayer5 != null)
				{
					// 由 StartBothSync 统一同步双路回绕，禁止单边原生自动循环导致二次 Seek 频闪
					mediaPlayer5.IsLoopingEnabled = false;
					mediaPlayer5.Position = TimeSpan.FromSeconds(startRel);
					if (wantPlay) mediaPlayer5.Play(); else mediaPlayer5.Pause();
				}
				// 【2026-11-23 自检修复】程序更新进度条要挡 ValueChanged，避免触发二次 seek。
				_cmpSeekSync = true;
				try
				{
					if (!hasResume)
					{
						CmpSeek.Value = 0.0;
					}
					else
					{
						CmpSeek.Value = Math.Clamp(startRel / span * 100.0, 0.0, 100.0);
					}
					if (CmpTime != null)
					{
						CmpTime.Text = EffTime(startRel) + " / " + EffTime(PlaybackLength);
					}
				}
				finally
				{
					_cmpSeekSync = false;
				}
			}
			catch (Exception ex7)
			{
				QuietWarn("VideoView.xaml.cs#bothPlay", ex7);
			}
			if (!_bothWheelHooked)
			{
				_bothWheelHooked = true;
				foreach (ScrollViewer item in BothScrolls())
				{
					item.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(BothScroll_WheelZoom), handledEventsToo: true);
				}
			}
			if (!_bothSizeHooked)
			{
				_bothSizeHooked = true;
				foreach (ScrollViewer item2 in BothScrolls())
				{
					if (item2 != null)
					{
						item2.SizeChanged += delegate
						{
							LayoutBothPanes();
						};
					}
				}
			}
			StartBothSync();
			// 【2026-11-23 修复】双视口的两个 MediaPlayer 是刚建的,没带倍率。
			// 进 A/B 之前用户选过慢放的话,这里要补一次下发,否则一进对比就回原速。
			ApplyCmpRateToAll(force: true);
			return true;
		}
		catch (Exception ex8)
		{
			QuietWarn("VideoView.xaml.cs#bothMode", ex8);
			return false;
		}
	}

	private void LayoutBothPanes()
	{
		try
		{
			if (BothPaneL == null || BothPaneR == null || BothScrollL == null)
			{
				return;
			}
			double wL = BothScrollL.ViewportWidth > 8.0 ? BothScrollL.ViewportWidth : BothScrollL.ActualWidth;
			double hL = BothScrollL.ViewportHeight > 8.0 ? BothScrollL.ViewportHeight : BothScrollL.ActualHeight;
			double wR = (BothScrollR != null && BothScrollR.ViewportWidth > 8.0) ? BothScrollR.ViewportWidth : (BothScrollR?.ActualWidth ?? wL);
			double hR = (BothScrollR != null && BothScrollR.ViewportHeight > 8.0) ? BothScrollR.ViewportHeight : (BothScrollR?.ActualHeight ?? hL);
			if (!(wL < 8.0) && !(hL < 8.0))
			{
				// 左右面板严格各自 Floor 贴合各自视口，杜绝 745px 塞进 744px 视口引发 1px 溢出和 LayoutCycleException
				int iWL = (int)Math.Floor(wL);
				int iHL = (int)Math.Floor(hL);
				int iWR = (int)Math.Floor(wR > 8.0 ? wR : wL);
				int iHR = (int)Math.Floor(hR > 8.0 ? hR : hL);
				if (double.IsNaN(BothPaneL.Width) || Math.Abs(BothPaneL.Width - iWL) > 0.5 || Math.Abs(BothPaneL.Height - iHL) > 0.5)
				{
					BothPaneL.Width = iWL;
					BothPaneL.Height = iHL;
				}
				if (double.IsNaN(BothPaneR.Width) || Math.Abs(BothPaneR.Width - iWR) > 0.5 || Math.Abs(BothPaneR.Height - iHR) > 0.5)
				{
					BothPaneR.Width = iWR;
					BothPaneR.Height = iHR;
				}
				if (_bothLogOnce != $"L{iWL}x{iHL}|R{iWR}x{iHR}")
				{
					_bothLogOnce = $"L{iWL}x{iHL}|R{iWR}x{iHR}";
					Log($"[双视口] 内容 L {iWL}×{iHL} / R {iWR}×{iHR} · 倍率 {_zoomZ:0.##}");
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothLayout", ex);
		}
	}

	private void CenterBothScrolls()
	{
		Do();
		try
		{
			base.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Do);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothCenter2", ex);
		}
		void Do()
		{
			foreach (ScrollViewer item in BothScrolls())
			{
				if (!(item == null))
				{
					double value = Math.Max(0.0, (item.ExtentWidth - item.ViewportWidth) / 2.0);
					double value2 = Math.Max(0.0, (item.ExtentHeight - item.ViewportHeight) / 2.0);
					try
					{
						item.ChangeView(value, value2, null, disableAnimation: true);
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#bothCenter", ex2);
					}
				}
			}
		}
	}

	private void SyncBothFrom(ScrollViewer? src)
	{
		if (!_bothMode || _bothSyncScroll || src == null || Environment.TickCount64 < _bothSyncSuppressUntil)
		{
			return;
		}
		float srcZoom = Math.Clamp(src.ZoomFactor, 1.0f, 8.0f);
		double num = Math.Max(0.0, src.ExtentWidth - src.ViewportWidth);
		double num2 = Math.Max(0.0, src.ExtentHeight - src.ViewportHeight);
		double num3 = ((num > 1.0) ? Math.Clamp(src.HorizontalOffset / num, 0.0, 1.0) : 0.0);
		double num4 = ((num2 > 1.0) ? Math.Clamp(src.VerticalOffset / num2, 0.0, 1.0) : 0.0);
		_zoomZ = srcZoom;
		_panX = src.HorizontalOffset;
		_panY = src.VerticalOffset;
		_bothSyncScroll = true;
		try
		{
			foreach (ScrollViewer item in BothScrolls())
			{
				if (!(item == null) && (object)item != src)
				{
					double vw = (item.ViewportWidth > 8.0) ? item.ViewportWidth : item.ActualWidth;
					double vh = (item.ViewportHeight > 8.0) ? item.ViewportHeight : item.ActualHeight;
					double maxH = Math.Max(0.0, vw * (srcZoom - 1.0));
					double maxV = Math.Max(0.0, vh * (srcZoom - 1.0));
					double value = num3 * maxH;
					double value2 = num4 * maxV;
					bool needZoom = Math.Abs(item.ZoomFactor - srcZoom) > 0.005f;
					bool needPan = Math.Abs(item.HorizontalOffset - value) > 1.5 || Math.Abs(item.VerticalOffset - value2) > 1.5;
					if (needZoom || needPan)
					{
						_bothSyncSuppressUntil = Environment.TickCount64 + 180;
						item.ChangeView(value, value2, srcZoom, disableAnimation: true);
					}
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothSync", ex);
		}
		finally
		{
			_bothSyncScroll = false;
		}
	}

	private void BothScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
	{
		if (!_bothMode)
		{
			return;
		}
		// 严禁在 ViewChanged 中调用 LayoutBothPanes() 修改宽高（会导致 WinUI 3 LayoutCycleException 卡死）
		if (Environment.TickCount64 >= _bothSyncSuppressUntil)
		{
			SyncBothFrom(sender as ScrollViewer);
		}
		if (!e.IsIntermediate)
		{
			UpdateZoomUi();
		}
	}

	private void BothScroll_WheelZoom(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			if (sender is ScrollViewer scrollViewer)
			{
				PointerPoint currentPoint = e.GetCurrentPoint(scrollViewer);
				if (currentPoint.Timestamp == _lastWheelTs)
				{
					e.Handled = true;
					return;
				}
				double num = currentPoint.Properties.MouseWheelDelta;
				if (!(Math.Abs(num) < 0.1))
				{
					_lastWheelTs = currentPoint.Timestamp;
					BothZoomAround(scrollViewer, currentPoint.Position, ZoomNow() * ((num > 0.0) ? 1.15 : 0.8695652173913044));
					e.Handled = true;
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothWheel2", ex);
		}
	}

	private void BothPane_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			ScrollViewer scrollViewer = ((sender == BothPaneL) ? BothScrollL : BothScrollR);
			PointerPoint currentPoint = e.GetCurrentPoint(scrollViewer);
			if (currentPoint.Timestamp == _lastWheelTs)
			{
				e.Handled = true;
				return;
			}
			double num = currentPoint.Properties.MouseWheelDelta;
			if (!(Math.Abs(num) < 0.1))
			{
				_lastWheelTs = currentPoint.Timestamp;
				BothZoomAround(scrollViewer, currentPoint.Position, ZoomNow() * ((num > 0.0) ? 1.15 : 0.8695652173913044));
				e.Handled = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothWheel", ex);
		}
	}

	private void BothZoomAround(ScrollViewer sv, Point anchor, double target)
	{
		ZoomTo(target, anchor);
	}

	private void BothPane_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
	{
		try
		{
			if (_bothMode && !(((sender == BothPaneL) ? BothScrollL : BothScrollR) == null))
			{
				ManipulationDelta delta = e.Delta;
				if (Math.Abs((double)delta.Scale - 1.0) > 0.002)
				{
					ZoomTo(_zoomZ * (double)delta.Scale, new Point(e.Position.X, e.Position.Y));
				}
				else if (delta.Translation.X != 0.0 || delta.Translation.Y != 0.0)
				{
					PanZoomBy(delta.Translation.X, delta.Translation.Y);
				}
				e.Handled = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothManip", ex);
		}
	}

	private void BothPane_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
	{
		try
		{
			ScrollViewer scrollViewer = ((sender == BothPaneL) ? BothScrollL : BothScrollR);
			Point position = e.GetPosition(scrollViewer);
			BothZoomAround(scrollViewer, position, (ZoomNow() > 1.001) ? 1.0 : 2.0);
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothDbl", ex);
		}
	}

	private void BothPane_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			if (!(ZoomNow() <= 1.001))
			{
				ScrollViewer scrollViewer = ((sender == BothPaneL) ? BothScrollL : BothScrollR);
				PointerPoint currentPoint = e.GetCurrentPoint(scrollViewer);
				if (currentPoint.Properties.IsLeftButtonPressed)
				{
					_bothPanning = true;
					_bothPanPointerId = e.Pointer.PointerId;
					_bothPanDragX = currentPoint.Position.X;
					_bothPanDragY = currentPoint.Position.Y;
					_bothPanStartH = scrollViewer.HorizontalOffset;
					_bothPanStartV = scrollViewer.VerticalOffset;
					(sender as UIElement)?.CapturePointer(e.Pointer);
					e.Handled = true;
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothPanDown", ex);
		}
	}

	private void BothPane_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (!_bothPanning || e.Pointer.PointerId != _bothPanPointerId)
		{
			return;
		}
		try
		{
			ScrollViewer relativeTo = ((sender == BothPaneL) ? BothScrollL : BothScrollR);
			PointerPoint currentPoint = e.GetCurrentPoint(relativeTo);
			PanZoomBy(currentPoint.Position.X - _bothPanDragX, currentPoint.Position.Y - _bothPanDragY);
			_bothPanDragX = currentPoint.Position.X;
			_bothPanDragY = currentPoint.Position.Y;
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothPanMove", ex);
		}
	}

	private void BothPane_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (!_bothPanning)
		{
			return;
		}
		_bothPanning = false;
		try
		{
			(sender as UIElement)?.ReleasePointerCapture(e.Pointer);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothPanUp", ex);
		}
	}

	private void StartBothSync()
	{
		StopBothSync();
		_bothWrapArmed = true;
		_bothLastLRel = -1.0;
		_bothLastRRel = -1.0;
		_bothLastWrapAt = Environment.TickCount64;
		long leftWaitStartAt = 0;
		_bothTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(50.0)
		};
		_bothTimer.Tick += delegate
		{
			try
			{
				if (!IsPreviewOverlayActive)
				{
					StopBothSync();
					return;
				}
				if (UserSeeking) { leftWaitStartAt = 0; return; }
				MediaPlayer mediaPlayer = BothPlayerL?.MediaPlayer;
				MediaPlayer mediaPlayer2 = BothPlayerR?.MediaPlayer;
				if (!(mediaPlayer == null) && !(mediaPlayer2 == null))
				{
					MediaPlaybackSession playbackSession = mediaPlayer.PlaybackSession;
					MediaPlaybackSession playbackSession2 = mediaPlayer2.PlaybackSession;
					if (!(playbackSession == null) && !(playbackSession2 == null))
					{
						if (!_bothUserPlaying)
						{
							leftWaitStartAt = 0;
							if (playbackSession.PlaybackState == MediaPlaybackState.Playing)
							{
								mediaPlayer.Pause();
							}
							if (playbackSession2.PlaybackState == MediaPlaybackState.Playing)
							{
								mediaPlayer2.Pause();
							}
						}
						else
						{
							long nowBoth = Environment.TickCount64;
							double origBase = EffectiveOrigStart;
							double num2 = playbackSession.Position.TotalSeconds;
							double lRel = num2 - origBase;
							double rRel = playbackSession2.Position.TotalSeconds;
							double num3 = Math.Max(0.2, PlaybackLength);
							double wrapLead = Math.Clamp(num3 * 0.08, 0.08, 0.14);
							// 唯一主时钟 = 右栏效果片(BothPlayerR)：右栏进入中段即重新武装回绕
							if (num3 > 0.5 && rRel > 0.22 && rRel < num3 - 0.22)
							{
								_bothWrapArmed = true;
							}
							// 后备原片可能跨关键帧定位，等效果片时钟真正回到开头再恢复它。
							bool leftHoldingAtStart = false;
							if (leftWaitStartAt > 0)
							{
								if (AlhPro.Core.PreviewPairClock.CanResumeOriginal(rRel, num3, nowBoth - leftWaitStartAt))
								{
									leftWaitStartAt = 0;
									try { mediaPlayer.Play(); } catch { }
								}
								else
								{
									leftHoldingAtStart = true;
									if (playbackSession.PlaybackState == MediaPlaybackState.Playing)
									{
										try { mediaPlayer.Pause(); } catch { }
									}
								}
							}
							// 检测右栏效果片原生回绕 / 到达段尾 / 防死锁兜底（右栏意外停在片尾）
							bool rNativeWrapped = _loopSeg && num3 > 0.4 && _bothLastRRel > num3 * 0.6 && rRel < 0.28;
							bool rAtEnd = rRel >= num3 - wrapLead;
							bool rStuckAtEnd = _loopSeg && rRel >= num3 - 0.18
								&& playbackSession2.PlaybackState != MediaPlaybackState.Playing
								&& (nowBoth - _bothLastWrapAt) >= 250;
							// 若左栏原片早于右栏到尾或自行回绕，绝不抢跑截断右栏，只暂停左栏静候右栏播满整段
							bool lNativeWrapped = _loopSeg && num3 > 0.4 && _bothLastLRel > num3 * 0.6 && lRel < 0.28;
							bool leftHoldingAtEnd = _loopSeg && !leftHoldingAtStart && !rAtEnd && !rNativeWrapped && (lRel >= num3 - 0.04 || lNativeWrapped);
							if (leftHoldingAtEnd && playbackSession.PlaybackState == MediaPlaybackState.Playing)
							{
								try { mediaPlayer.Pause(); } catch { }
							}
							_bothLastLRel = lRel;
							_bothLastRRel = rRel;
							if ((rNativeWrapped || rStuckAtEnd || (rAtEnd && _bothWrapArmed)) && (nowBoth - _bothLastWrapAt >= 320))
							{
								_bothWrapArmed = false;
								_bothLastWrapAt = nowBoth;
								_bothClock.Reset();
								SyncBothRateOnly(mediaPlayer, mediaPlayer2);
								AppLogger.Info($"[双视口] 段尾同拍回绕 L={lRel:0.###}s R={rRel:0.###}s → {origBase:0.###}s · 段长 {num3:0.###}s · 循环={_loopSeg}");
								if (_loopSeg)
								{
									// 对齐片段有相同的零点。先定位再一起播放，避免原片晚一个定时器周期。
									bool pairedStart = HasAlignedOrigClip && !rNativeWrapped;
									leftHoldingAtEnd = false;
									try
									{
										mediaPlayer.Pause();
										if (pairedStart) mediaPlayer2.Pause();
										if (!rNativeWrapped) mediaPlayer2.Position = TimeSpan.Zero;
										mediaPlayer.Position = TimeSpan.FromSeconds(origBase);
										if (pairedStart)
										{
											leftWaitStartAt = 0;
											mediaPlayer.Play();
										}
										else
										{
											leftWaitStartAt = nowBoth;
											leftHoldingAtStart = true;
										}
										if (pairedStart || playbackSession2.PlaybackState != MediaPlaybackState.Playing)
											mediaPlayer2.Play();
									}
									catch (Exception ex)
									{
										leftWaitStartAt = 0;
										QuietWarn("VideoView.xaml.cs#bothWrap", ex);
										// 定位失败时分别恢复，避免一侧的异常让另一侧永久停在暂停态。
										try { mediaPlayer.Play(); } catch { }
										try { mediaPlayer2.Play(); } catch { }
									}
									num2 = origBase;
									lRel = 0.0;
									rRel = 0.0;
									_bothLastLRel = 0.0;
									_bothLastRRel = 0.0;
								}
								else
								{
									_bothUserPlaying = false;
									leftWaitStartAt = 0;
									try
									{
										mediaPlayer.Pause();
										mediaPlayer2?.Pause();
										mediaPlayer.Position = TimeSpan.FromSeconds(origBase + num3 - 0.02);
										if (mediaPlayer2 != null)
										{
											mediaPlayer2.Position = TimeSpan.FromSeconds(Math.Max(0.0, num3 - 0.02));
										}
									}
									catch (Exception ex3)
									{
										QuietWarn("VideoView.xaml.cs#bothStopAtEnd", ex3);
									}
									_cmpSeekSync = true;
									try
									{
										if (CmpSeek != null)
										{
											CmpSeek.Value = 100.0;
										}
										if (CmpTime != null)
										{
											CmpTime.Text = EffTime(PlaybackStart + num3) + " / " + EffTime(PlaybackStart + num3);
										}
									}
									finally
									{
										_cmpSeekSync = false;
									}
									SetCmpPlayGlyph(playing: false);
								}
							}
							double num4 = Math.Clamp(rRel, 0.0, num3);
							double drift = Math.Abs(rRel - lRel);
							// 倍率只跟随用户设置，避免每次调速时重新初始化解码时钟。
							bool rateBad = Math.Abs(playbackSession.PlaybackRate - _cmpRate) > 0.01 || Math.Abs(playbackSession2.PlaybackRate - _cmpRate) > 0.01;
							bool inBothWrapQuiet = (nowBoth - _bothLastWrapAt) < 500;
							// 回绕后 500ms 静默窗与起跑/尾帧等待期内禁止改倍率与硬对齐，防止刚热回绕完再被二次 Flush 闪黑
							if (!inBothWrapQuiet && !leftHoldingAtStart && !leftHoldingAtEnd)
							{
								ObservePairClock(playbackSession, playbackSession2, (_cmpRate > 0.0) ? _cmpRate : 1.0);
								if (_bothUserPlaying && _bothClock.NeedsRealignment)
								{
									try
									{
										// 以右栏(75fps 主时钟)为基准对齐左栏(25fps 快路)，避免高帧率右栏二次 Flush 掉队
										double wantL = origBase + Math.Clamp(rRel, 0.0, Math.Max(0.0, num3 - 0.03));
										mediaPlayer.Position = TimeSpan.FromSeconds(wantL);
										if (playbackSession.PlaybackState != MediaPlaybackState.Playing)
										{
											mediaPlayer.Play();
										}
										_cmpSyncAction = "大漂移一次性硬对齐";
									}
									catch (Exception exAlign)
									{
										QuietWarn("VideoView.xaml.cs#bothAlign", exAlign);
									}
								}
								bool leftStopped = playbackSession.PlaybackState != MediaPlaybackState.Playing;
								bool rightStopped = playbackSession2.PlaybackState != MediaPlaybackState.Playing;
								if (_bothUserPlaying && (leftStopped || rightStopped) && nowBoth - _bothRestartAt >= 1000)
								{
									_bothRestartAt = nowBoth;
									AppLogger.Info($"[双视口] 掉队拉起 L停={leftStopped} R停={rightStopped}");
									try
									{
										_cmpSyncAction = "重启起播(掉队拉起)";
										if (leftStopped)
										{
											mediaPlayer.Play();
										}
										if (rightStopped)
										{
											double durR = playbackSession2.NaturalDuration.TotalSeconds;
											double wantR = Math.Clamp(num2 - origBase, 0.0, (durR > 0.05) ? (durR - 0.03) : num3);
											if (Math.Abs(playbackSession2.Position.TotalSeconds - wantR) > 0.15)
											{
												mediaPlayer2.Position = TimeSpan.FromSeconds(wantR);
											}
											mediaPlayer2.Play();
										}
									}
									catch (Exception exRestart)
									{
										QuietWarn("VideoView.xaml.cs#bothRestart", exRestart);
									}
								}
								if ((drift > 0.3 || rateBad) && nowBoth - _bothSyncLogAt >= 5000)
								{
									_bothSyncLogAt = nowBoth;
									AppLogger.Info($"[双视口同步] 位置对不上:L {playbackSession.Position.TotalSeconds:0.###}/{playbackSession.NaturalDuration.TotalSeconds:0.###}s {playbackSession.PlaybackState} 倍率{playbackSession.PlaybackRate:0.###} · R {playbackSession2.Position.TotalSeconds:0.###}/{playbackSession2.NaturalDuration.TotalSeconds:0.###}s {playbackSession2.PlaybackState} 倍率{playbackSession2.PlaybackRate:0.###} · 漂移{drift:0.###}s · 目标倍率{_cmpRate:0.###} · 段长{PlaybackLength:0.###}s");
								}
							}
							// 【2026-11-24】这条定时器 200ms 一拍,但进度条与时间文字不需要这个频率:
// 每拍都写一遍 = 每秒 5 次 Slider 模板布局 + TextBlock 重排,和输入抢 UI 线程。
							// 500ms 闸一次 + 0.5% 阈值;播放状态与倍率仍然每拍对账(那部分不碰布局)。
							if (Environment.TickCount64 - _bothUiTick >= 500)
							{
								_bothUiTick = Environment.TickCount64;
								_cmpSeekSync = true;
								try
								{
									if (CmpSeek != null)
									{
										double pct = num4 / num3 * 100.0;
										if (Math.Abs(CmpSeek.Value - pct) > 0.5)
										{
											CmpSeek.Value = pct;
										}
									}
								}
								finally
								{
									_cmpSeekSync = false;
								}
								if (CmpTime != null)
								{
									CmpTime.Text = EffTime(num4) + " / " + EffTime(PlaybackLength);
								}
							}
						}
					}
				}
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#bothTick", ex3);
			}
		};
		_bothTimer.Start();
	}

	/// <summary>
	/// 两路保持用户指定的速度。位置校正只由对应视图的定时器执行。
	/// </summary>
	private void ObservePairClock(MediaPlaybackSession? left, MediaPlaybackSession? right, double baseRate, bool isCmp = false)
	{
		try
		{
			if (left == null || right == null)
			{
				return;
			}
			double want = left.Position.TotalSeconds - EffectiveOrigStart;
			double actual = right.Position.TotalSeconds;
			double signed = actual - want;
			var clock = isCmp ? _compareClock : _bothClock;
			if (left.PlaybackState == MediaPlaybackState.Playing && right.PlaybackState == MediaPlaybackState.Playing)
				clock.Observe(signed, Environment.TickCount64);
			else
				clock.Reset();
			SetPlayerRate(left, baseRate);
			SetPlayerRate(right, baseRate);
		}
		catch (Exception ex)
		{
			(isCmp ? _compareClock : _bothClock).Reset();
			QuietWarn("VideoView.xaml.cs#driftRate", ex);
		}
	}

	/// <summary>
	/// 回绕时同步播放速度，定位由回绕逻辑完成。
	/// </summary>
	private void SyncBothRateOnly(MediaPlayer? left, MediaPlayer? right)
	{
		double rate = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
		SetPlayerRate(left?.PlaybackSession, rate);
		SetPlayerRate(right?.PlaybackSession, rate);
	}

	private void SetPlayerRate(MediaPlaybackSession? session, double rate)
	{
		try
		{
			if (session == null || Math.Abs(session.PlaybackRate - rate) < 0.001)
			{
				return;
			}
			// 慢放到 8× 时有些倍率媒体管线不认,直接写会抛异常把整段 tick 打断,先问一句。
			if (Math.Abs(rate - 1.0) > 0.001 && !session.IsSupportedPlaybackRateRange(rate, rate))
			{
				return;
			}
			session.PlaybackRate = rate;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#syncRate", ex);
		}
	}

	private void ToggleBothPlayback()
	{
		try
		{
			MediaPlayer mediaPlayer = BothPlayerL?.MediaPlayer;
			MediaPlayer mediaPlayer2 = BothPlayerR?.MediaPlayer;
			_bothUserPlaying = !_bothUserPlaying;
			SetCmpPlayGlyph(_bothUserPlaying);
			Log($"[双视口] 播放条 → {(_bothUserPlaying ? "播" : "停")} · L={((mediaPlayer == null) ? "无实例" : (mediaPlayer.PlaybackSession?.PlaybackState.ToString() ?? "无会话"))} · R={((mediaPlayer2 == null) ? "无实例" : (mediaPlayer2.PlaybackSession?.PlaybackState.ToString() ?? "无会话"))}");
			if (_bothUserPlaying)
			{
				// 【2026-11-23 自检修复】关掉「循环播放这一段」后,播到段尾会停住并把播放标志置假。
				// 这时用户再点播放,位置还停在段尾 —— 同步定时器下一拍又判「到段尾」,再按住,
				// 表现就是「点播放没反应」。所以从段尾(或段前)起播时先回到段首。
				try
				{
					double origBaseT = EffectiveOrigStart;
					double 段长a = Math.Max(0.2, PlaybackLength);
					double 位置a = mediaPlayer?.Position.TotalSeconds ?? 0.0;
					if (位置a >= origBaseT + 段长a - 0.08 || 位置a < origBaseT - 0.2)
					{
						if (mediaPlayer != null)
						{
							mediaPlayer.Position = TimeSpan.FromSeconds(origBaseT);
						}
						if (mediaPlayer2 != null)
						{
							mediaPlayer2.Position = TimeSpan.Zero;
						}
						_cmpSeekSync = true;
						try
						{
							if (CmpSeek != null)
							{
								CmpSeek.Value = 0.0;
							}
							if (CmpTime != null)
							{
								CmpTime.Text = EffTime(0.0) + " / " + EffTime(PlaybackLength);
							}
						}
						finally
						{
							_cmpSeekSync = false;
						}
					}
				}
				catch (Exception exRewind)
				{
					QuietWarn("VideoView.xaml.cs#bothRewind", exRewind);
				}
				try
				{
					mediaPlayer?.Play();
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#bothPlayL", ex);
				}
				try
				{
					mediaPlayer2?.Play();
					return;
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#bothPlayR", ex2);
					return;
				}
			}
			try
			{
				mediaPlayer?.Pause();
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#bothPauseL", ex3);
			}
			try
			{
				mediaPlayer2?.Pause();
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#bothPauseR", ex4);
			}
			// 零延迟暂停：两路直接定格，不再在暂停瞬间强行写 Position 触发解码器 flush 卡顿
		}
		catch (Exception ex6)
		{
			QuietWarn("VideoView.xaml.cs#bothToggle", ex6);
		}
	}

	private void StopBothSync()
	{
		try
		{
			_bothTimer?.Stop();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#bothStop", ex);
		}
		_bothTimer = null;
	}

	private void ZoomScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
	{
		ZoomPane_PointerWheelChanged(sender, e);
	}

	private void ZoomPane_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			PointerPoint currentPoint = e.GetCurrentPoint(ZoomScroll);
			if (currentPoint.Timestamp == _lastWheelTs)
			{
				e.Handled = true;
				return;
			}
			double num = currentPoint.Properties.MouseWheelDelta;
			if (!(Math.Abs(num) < 0.1))
			{
				_lastWheelTs = currentPoint.Timestamp;
				double target = ZoomNow() * ((num > 0.0) ? 1.15 : 0.8695652173913044);
				ZoomTo(target, currentPoint.Position);
				e.Handled = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomWheel", ex);
		}
	}

	private void ZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
	{
		if (!_zoomUiSync && !(ZoomScroll == null))
		{
			ZoomTo(e.NewValue / 100.0, null);
		}
	}

	private void ZoomScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
	{
		_panX = ZoomScroll.HorizontalOffset;
		_panY = ZoomScroll.VerticalOffset;
		_zoomZ = Math.Clamp(ZoomScroll.ZoomFactor, 1.0, 8.0);
		if (_twoFileBoth)
		{
			ApplyTwoFileSplitClipsForCurrentZoom();
		}
		else if (_origHalfLeft)
		{
			ApplyOrigHalfClipForCurrentZoom();
		}
		else if (!_effHasResult && string.IsNullOrEmpty(_effOutPath) && _previewViewMode == 3)
		{
			// 延迟到布局空闲再同步分栏宽度，避免 ViewChanged 内同步写 GridLength 触发 LayoutCycleException
			DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncPendingSplitColumn);
		}
		else
		{
			SyncSplitterScroll();
		}
		if (!e.IsIntermediate)
		{
			UpdateZoomUi();
		}
	}

	private void ZoomPane_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		try
		{
			if (_splitHandleDrag || _dividerDrag)
			{
				return;
			}
			if (ZoomNow() <= 1.001)
			{
				if (e.GetCurrentPoint(ZoomScroll).Properties.IsRightButtonPressed)
				{
					ToggleOriginalPeek();
					e.Handled = true;
				}
			}
			else if (e.GetCurrentPoint(ZoomScroll).Properties.IsRightButtonPressed)
			{
				ToggleOriginalPeek();
				e.Handled = true;
			}
			else if (!_maskSplitActive && !_zmOn)
			{
				PointerPoint currentPoint = e.GetCurrentPoint(ZoomScroll);
				if (currentPoint.Properties.IsLeftButtonPressed)
				{
					_zoomPanning = true;
					_zoomPanPointerId = e.Pointer.PointerId;
					_zoomPanDragX = currentPoint.Position.X;
					_zoomPanDragY = currentPoint.Position.Y;
					_panX = ZoomScroll.HorizontalOffset;
					_panY = ZoomScroll.VerticalOffset;
					_zoomPanStartH = _panX;
					_zoomPanStartV = _panY;
					ZoomPane.CapturePointer(e.Pointer);
					e.Handled = true;
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomPanDown", ex);
		}
	}

	private void ZoomPane_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (!_zoomPanning || e.Pointer.PointerId != _zoomPanPointerId)
		{
			return;
		}
		try
		{
			PointerPoint currentPoint = e.GetCurrentPoint(ZoomScroll);
			double panX = _zoomPanStartH - (currentPoint.Position.X - _zoomPanDragX);
			double panY = _zoomPanStartV - (currentPoint.Position.Y - _zoomPanDragY);
			_panX = panX;
			_panY = panY;
			ClampZoomPan();
			ApplyZoomTransform();
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomPanMove", ex);
		}
	}

	private void ZoomPane_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (!_zoomPanning)
		{
			return;
		}
		_zoomPanning = false;
		try
		{
			ZoomPane.ReleasePointerCapture(e.Pointer);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomPanUp", ex);
		}
	}

	private void LayoutZoomPane()
	{
		try
		{
			if (_bothMode)
			{
				LayoutBothPanes();
				return;
			}
			if (_splitMode)
			{
				UpdateSplitClips();
			}
			if (ZoomPane == null || ZoomScroll == null)
			{
				return;
			}
			double w = ZoomScroll.ViewportWidth;
			double h = ZoomScroll.ViewportHeight;
			if (w < 8.0 || h < 8.0)
			{
				w = ZoomScroll.ActualWidth;
				h = ZoomScroll.ActualHeight;
			}
			if (!(w < 8.0) && !(h < 8.0))
			{
				w = Math.Round(w);
				h = Math.Round(h);
				if (double.IsNaN(ZoomPane.Width) || double.IsNaN(ZoomPane.Height) || ZoomPane.Width != w || ZoomPane.Height != h)
				{
					ZoomPane.Width = w;
					ZoomPane.Height = h;
					Log($"[缩放] 钉视口 {w:0}×{h:0} · 倍率 {_zoomZ:0.##}(ZoomFactor,不拉伸画面)");
					ApplyPlayerClip();
				}
				if (_twoFileBoth)
				{
					ApplyTwoFileSplitClipsForCurrentZoom();
				}
				else if (_origHalfLeft)
				{
					ApplyOrigHalfClipForCurrentZoom();
				}
				else if (!_effHasResult && string.IsNullOrEmpty(_effOutPath) && _previewViewMode == 3)
				{
					SyncPendingSplitColumn();
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#layoutZoomPane", ex);
		}
	}

	private void ZoomScroll_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		LayoutZoomPane();
	}


	private void ZoomPane_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
	{
		try
		{
			if (!_compareMode)
			{
				Point position = e.GetPosition(ZoomScroll);
				if (ZoomNow() > 1.001)
				{
					ResetZoomForNewContent();
				}
				else
				{
					ZoomTo(2.0, new Point(position.X, position.Y));
				}
				e.Handled = true;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomDbl", ex);
		}
	}

	private void ToggleOriginalPeek()
	{
		try
		{
			if (_compareMode || _maskSplitActive || _trimMode || (!_effHasResult && string.IsNullOrEmpty(_effOutPath)))
			{
				return;
			}
			int num = _previewViewMode;
			if (num == 0 || num == 1)
			{
				int num2 = ((num != 1) ? 1 : 0);
				_keepZoomOnce = true;
				_previewViewMode = num2;
				if (PreviewViewRadios != null)
				{
					_viewSyncing = true;
					try
					{
						PreviewViewRadios.SelectedIndex = num2;
					}
					finally
					{
						_viewSyncing = false;
					}
				}
				ApplyPreviewView();
				Log((num2 == 0) ? "预览:右键 = 原片" : "预览:右键 = 效果");
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#peekOriginal", ex);
		}
	}

	private void ZoomReset_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			ResetZoomForNewContent();
			Log("缩放:已重置(适应窗口)");
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomReset", ex);
		}
	}

	private void ResetZoomForNewContent()
	{
		try
		{
			_zoomZ = 1.0;
			_panX = 0.0;
			_panY = 0.0;
			if (_compareMode && !_bothMode)
			{
				_compareSplit = 0.5;
				_splitRatio = 0.5;
			}
			LayoutZoomPane();
			ApplyZoomTransform();
			UpdateZoomUi();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#zoomAutoReset", ex);
		}
	}

	// 【2026-11-23 自检清理】这里原来是一个空的滚轮处理器, XAML 的 PlayerArea 上还挂着
	// PointerWheelChanged 指向它。滚轮缩放早就是由 ZoomSlider / 手势那条路做的,
	// 这个空实现只会让滚轮事件白跑一趟(还会吞掉冒泡)。已连同 XAML 挂载一起删除。
	private void ZoomPreset_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			if (sender is FrameworkElement { Tag: var tag } && int.TryParse(tag?.ToString() ?? "0", out var result))
			{
				_zoomPct = result;
				if (_zoomPct <= 0)
				{
					_zoomPanX = (_zoomPanY = 0.0);
				}
				ApplyZoom();
				Log("缩放:" + ((_zoomPct <= 0) ? "适应窗口" : (_zoomPct + "%" + ((_zoomPct == 100) ? "(1:1 原生像素)" : ""))));
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#265", ex);
		}
	}

	private void ZoomClip_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
	}

	private void ZoomClip_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (_zmOn)
		{
			BothZoom_PointerMoved(e);
		}
		else if (_panDragging)
		{
			try
			{
				Point position = e.GetCurrentPoint(PlayerArea).Position;
				_zoomPanX = _panOrigX + (position.X - _panStartX);
				_zoomPanY = _panOrigY + (position.Y - _panStartY);
				ApplyZoom();
				e.Handled = true;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#267", ex);
			}
		}
	}

	private void ZoomClip_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (_zmOn)
		{
			BothZoom_PointerReleased(e);
		}
		else if (_panDragging)
		{
			_panDragging = false;
		}
	}

	private void ResetZoom()
	{
		_zoomPct = 0;
		_zoomScale = 1.0;
		_zoomPanX = 0.0;
		_zoomPanY = 0.0;
		ApplyZoom();
	}

	// 瞬切单画面仍由 PreviewPlayer、EffectPlayer 出图，轨道控件可能没有媒体源。
	private MediaPlayer? ActivePreviewPlayer() =>
		(_bothMode ? BothPlayerR : _splitMode ? CmpPlayerTop :
		 _instantPairActive ? (_previewViewMode == 0 ? PreviewPlayer : EffectPlayer) :
		 _compareMode ? EffectPlayer : _barOnOriginal ? _srcPlayer : _resPlayer)?.MediaPlayer;

	private double ComputeFitScale()
	{
		try
		{
			double num = PlayerArea?.ActualWidth ?? 0.0;
			double num2 = PlayerArea?.ActualHeight ?? 0.0;
			if (num < 8.0 || num2 < 8.0)
			{
				return 0.0;
			}
			MediaPlayer? mediaPlayer = ActivePreviewPlayer();
			double num3 = 0.0;
			double num4 = 0.0;
			try
			{
				num3 = (mediaPlayer?.PlaybackSession?.NaturalVideoWidth).GetValueOrDefault();
				num4 = (mediaPlayer?.PlaybackSession?.NaturalVideoHeight).GetValueOrDefault();
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#268", ex);
			}
			if (num3 <= 0.0 || num4 <= 0.0)
			{
				num3 = ((_cmpLoadedW > 0) ? _cmpLoadedW : 1920);
				num4 = ((_cmpLoadedH > 0) ? _cmpLoadedH : 1080);
			}
			if (_maskSplitActive && _maskVw > 20.0)
			{
				double num5 = num3 / 2.0;
				return (num5 > 0.0) ? (_maskVw / num5) : 0.0;
			}
			double num6 = num3 / Math.Max(1.0, num4);
			return ((num / num2 > num6) ? (num2 * num6) : num) / num3;
		}
		catch
		{
			return 0.0;
		}
	}

	private void ApplyZoom()
	{
		if (_compareMode && !_zmOn)
		{
			_zoomScale = 1.0;
			_zoomPanX = 0.0;
			_zoomPanY = 0.0;
			try
			{
				RefreshSplitterPlacement();
				return;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#269", ex);
				return;
			}
		}
		try
		{
			double num = ComputeFitScale();
			if (_zoomPct <= 0 || num <= 0.0)
			{
				_zoomScale = 1.0;
				_zoomPanX = 0.0;
				_zoomPanY = 0.0;
			}
			else
			{
				_zoomScale = Math.Clamp((double)_zoomPct / 100.0 / num, 0.02, 64.0);
				double num2 = PlayerArea?.ActualWidth ?? 0.0;
				double num3 = PlayerArea?.ActualHeight ?? 0.0;
				if (num2 > 1.0 && num3 > 1.0)
				{
					_zoomPanX = Math.Clamp(_zoomPanX, num2 - num2 * _zoomScale, 0.0);
					_zoomPanY = Math.Clamp(_zoomPanY, num3 - num3 * _zoomScale, 0.0);
				}
			}
			RefreshSplitterPlacement();
			LogZoomGeometry("缩放");
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#270", ex2);
		}
	}

	private void ApplyHostClips()
	{
		if (_compareMode)
		{
			return;
		}
		try
		{
			double num = ((_zoomScale <= 0.0001) ? 1.0 : _zoomScale);
			double num2 = PlayerArea?.ActualWidth ?? 0.0;
			double num3 = PlayerArea?.ActualHeight ?? 0.0;
			if (!(num2 < 2.0) && !(num3 < 2.0))
			{
				Rect rect = new Rect((0.0 - _zoomPanX) / num, (0.0 - _zoomPanY) / num, num2 / num, num3 / num);
				if (EffectPlayerHost != null)
				{
					EffectPlayerHost.Clip = new RectangleGeometry
					{
						Rect = rect
					};
				}
				if (PreviewPlayerHost != null)
				{
					Rect rect2 = _baseClipPrev ?? new Rect(0.0, 0.0, double.MaxValue, double.MaxValue);
					double num4 = Math.Max(rect2.X, rect.X);
					double num5 = Math.Max(rect2.Y, rect.Y);
					double num6 = Math.Min(rect2.X + rect2.Width, rect.X + rect.Width);
					double num7 = Math.Min(rect2.Y + rect2.Height, rect.Y + rect.Height);
					PreviewPlayerHost.Clip = new RectangleGeometry
					{
						Rect = new Rect(num4, num5, Math.Max(0.0, num6 - num4), Math.Max(0.0, num7 - num5))
					};
				}
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#271", ex);
		}
	}

	private double ToZoomLocalX(double x)
	{
		return x + (ZoomScroll?.HorizontalOffset ?? 0.0);
	}

	private double ToZoomLocalY(double y)
	{
		return (y - _zoomPanY) / ((_zoomScale <= 0.0) ? 1.0 : _zoomScale);
	}

	private async void EffectRunBtn_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			await EffectRunBtn_ClickImpl(sender, e);
		}
		catch (Exception ex)
		{
			AppLogger.Error("界面操作失败(VideoView.xaml.cs::EffectRunBtn_Click)", ex);
		}
	}

	private async Task EffectRunBtn_ClickImpl(object sender, RoutedEventArgs e)
	{
		try
		{
			if (!CanRunPreview)
			{
				if (_effTooShort)
				{
					PreviewDeckStatus($"素材不足 2.5 秒 · 无法生成预览");
				}
				return;
			}
			if (_running || _runItems != null)
			{
				PreviewDeckStatus("当前正在处理其它任务，请完成后再生成预览。");
				return;
			}
			if (InterpToggle?.IsChecked == true && IsTargetFpsMode() && SelectedTargetFps() is null)
			{
				PreviewDeckStatus("已选「指定帧率」，请先输入有效的正数目标帧率。");
				return;
			}
			if (EffectVideoCombo.SelectedItem is VideoItem item)
			{
				await StartEffectPreviewAsync(item, _effStart, _effRealLen, keepOld: true);
			}
		}
		catch (Exception ex)
		{
			AppLogger.Error("预览:按钮处理异常(已拦截,避免闪退)", ex);
			try
			{
				if (!_enginesOk)
				{
					PreviewDeckStatus("失败：预览没有生成，缺少运行组件：" + _enginesMissing + "。重装本软件，或把被杀毒软件拦下的文件恢复出来。");
					return;
				}
				Log("预览失败，" + ex.Message);
				PreviewDeckStatus("预览失败，" + ex.Message);
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#272", ex2);
			}
		}
	}

	private async Task StartEffectPreviewAsync(VideoItem item, double startSec, double lenSec, bool keepOld = true)
	{
		// 前置校验必须在 CleanupEffectResult 之前：未通过时保留既有原片与旧结果。
		if (_running || _runItems != null)
		{
			PreviewDeckStatus("当前正在处理其它任务，请完成后再生成预览。");
			return;
		}
		if (!HasVideoWork)
		{
			PreviewDeckStatus("请至少启用一项处理（超分、补帧、去重或运动模糊）");
			return;
		}
		if (InterpToggle?.IsChecked == true && IsTargetFpsMode() && SelectedTargetFps() is null)
		{
			PreviewDeckStatus("已选「指定帧率」，请先输入有效的正数目标帧率。");
			return;
		}
		if (MotionBlurRouting.RequiresGpu(SelectedBlur, AppSettings.GpuIndex))
		{
			PreviewDeckStatus(CpuBlurMessage);
			return;
		}
		int generation = _previewLoadGen;
		int revision = _paramRev;
		if (!keepOld)
		{
			CleanupEffectResult();
		}
		Log("========== 预览处理 开始 ==========");
		Log($"预览:{item.Name} · {EffTime(startSec)} 起 {lenSec:0.#} 秒(用左侧当前参数真跑)");
		// 【阶段 2 · PMX-004】计时器提到 try 之外：finally 里的收尾日志要用它。
		Stopwatch sw = Stopwatch.StartNew();
		// keepOld=true 时保留旧结果路径：新结果完整对齐并通过取消校验后才替换，取消/异常时恢复旧引用。
		string? replaceOut = _effOutPath;
		string? replaceOrig = _effOrigClipPath;
		string? producedOut = null;
		string? producedOrig = null;
		bool committed = false;
		bool needRestoreView = false;
		try
		{
			_effBusy = true;
			_effCts = new CancellationTokenSource();
			CancellationToken ct = _effCts.Token;
			EffectCancelBtn.IsEnabled = true;
			EffectCancelBtn.Visibility = Visibility.Visible;
			EffectRunBtn.IsEnabled = false;
			if (PendingQuickRunBtn != null)
			{
				PendingQuickRunBtn.IsEnabled = false;
			}
			EffectProgress.Visibility = Visibility.Visible;
			EffectProgress.Value = 0.0;
			PreviewDeckStatus($"生成预览 · {EffTime(startSec)} · {lenSec:0.#} 秒");
			UpdatePendingCardState(busy: true, pct: 0.0, stage: $"准备处理 · {EffTime(startSec)} · {lenSec:0.#} 秒");
			Progress<(int, string)> progress = new Progress<(int, string)>(delegate((int pct, string msg) t)
			{
				try
				{
					if (!_effBusy || ct.IsCancellationRequested || generation != _previewLoadGen || committed) return;
					SetEffectProgress(t.pct);
					if (!string.IsNullOrEmpty(t.msg))
					{
						PreviewDeckStatus(t.msg);
					}
					UpdatePendingCardState(busy: true, pct: t.pct, stage: t.msg);
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#273", ex);
				}
			});
			var previewResult = await RunPreviewAsync(item, startSec, lenSec, progress, ct);
			string? text2 = previewResult?.Path;
			producedOut = text2;
			ct.ThrowIfCancellationRequested();
			if (!IsPreviewOverlayActive)
			{
				throw new OperationCanceledException("预览页已关闭或离开");
			}

			if (text2 == null)
			{
				bool flag = _running || _runItems != null;
				PreviewDeckStatus(ct.IsCancellationRequested ? "已取消预览。" : (flag ? "现在正在处理别的任务(或上一次刚跑完还没收尾)—— 等它结束再点「开始预览」。" : "预览没有生成 —— 请检查左侧参数(超分/补帧/去重是否已启用、引擎是否完整),原因见左下角日志。"));
				if (!(_effHasResult && !string.IsNullOrEmpty(_effOutPath) && File.Exists(_effOutPath)))
				{
					EffectPlayerHint.Text = "点「开始预览」,处理结果会在这里播放";
					needRestoreView = true;
				}
				return;
			}
			// 用 FFmpeg 极速切出与成片严格同起点、同段长、无 B 帧的原片对齐短片（约 0.3s），
			// 彻底消除长视频 Seek 延迟与左右对比相位差
			if (item != null && !string.IsNullOrEmpty(item.Path) && File.Exists(item.Path))
			{
				PreviewDeckStatus("正在对齐原片与效果时间轴...");
				UpdatePendingCardState(busy: true, pct: 96.0, stage: "正在对齐原片与效果时间轴...");
				producedOrig = await BuildAlignedOrigPreviewClipAsync(item.Path, startSec, lenSec, ct);
			}
			// 【P1-3】对齐原片阶段取消/关预览后，绝不继续把半成品交付并起播。
			ct.ThrowIfCancellationRequested();
			if (!IsPreviewOverlayActive)
			{
				throw new OperationCanceledException("预览页已关闭或离开");
			}
			// 到这里才把新成片/新对齐片登记为当前结果（同步完成，中间无 await 可被关闭打断）。
			if (generation != _previewLoadGen) throw new OperationCanceledException();
			_effResultStart = startSec;
			_effResultLen = lenSec;
			_effOrigClipPath = producedOrig;
			_previewColor = previewResult?.SourceColorSummary;
			UpdatePreviewLoadWarn();
			_effOutPath = text2;
			_ = RefreshResultSpecAsync(text2, generation);
			_effHasResult = true;
			_effForPath = item?.Path;
			_effDirty = revision != _paramRev || Math.Abs(_effStart - startSec) > 0.001
			    || Math.Abs(_effRealLen - lenSec) > 0.001;
			committed = true;
			EffectProgress.Value = 100.0;
			UpdatePendingCardState(busy: true, pct: 100.0, stage: "预览已就绪");
			double value = 0.0;
			try
			{
				value = (double)new FileInfo(text2).Length / 1048576.0;
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#274", ex3);
			}
			PreviewDeckStatus($"预览已就绪 · {EffTime(_effResultStart)} 起 {_effResultLen:0.#} 秒 · {value:0.##} MB · 用时 {sw.Elapsed.TotalSeconds:0} 秒");
			WarmResultPlayer(text2);
			PlayEffectResult(text2);
			// 【P2-1】等新结果切换进播放器后再安全删旧文件（旧对齐片 + 旧成片），避免「先删正在播放的旧成片」失败残留。
			if (!string.IsNullOrEmpty(replaceOut) && !string.Equals(replaceOut, text2, StringComparison.OrdinalIgnoreCase))
			{
				TryDeleteTempFile(replaceOut);
			}
			if (!string.IsNullOrEmpty(replaceOrig) && !string.Equals(replaceOrig, _effOrigClipPath, StringComparison.OrdinalIgnoreCase))
			{
				TryDeleteTempFile(replaceOrig);
			}
		}
		catch (OperationCanceledException)
		{
			if (!committed)
			{
				TryDeleteTempFile(producedOut, retries: 1);
				TryDeleteTempFile(producedOrig, retries: 1);
				// keepOld=true 且旧结果仍完整有效时保留（并恢复）旧结果；其余一律回到无结果态，绝不让半成品被保存/起播。
				if (generation != _previewLoadGen) return;
				if (keepOld && _effHasResult && !string.IsNullOrEmpty(replaceOut) && File.Exists(replaceOut))
				{
					_effOutPath = replaceOut;
					_effOrigClipPath = replaceOrig;
					if (EffectPlayerHint != null) EffectPlayerHint.Visibility = Visibility.Collapsed;
				}
				else
				{
					_effHasResult = false;
					_effForPath = null;
					_effOutPath = null;
					_effOrigClipPath = null;
					_effResultFps = 0;
					_effDirty = false;
					needRestoreView = true;
				}
			}
			PreviewDeckStatus("已取消预览。");
		}
		catch (Exception ex5)
		{
			bool keptOld = false;
			if (!committed)
			{
				TryDeleteTempFile(producedOut, retries: 1);
				TryDeleteTempFile(producedOrig, retries: 1);
				if (generation != _previewLoadGen) return;
				if (keepOld && _effHasResult && !string.IsNullOrEmpty(replaceOut) && File.Exists(replaceOut))
				{
					_effOutPath = replaceOut;
					_effOrigClipPath = replaceOrig;
					keptOld = true;
					if (EffectPlayerHint != null) EffectPlayerHint.Visibility = Visibility.Collapsed;
				}
				else
				{
					_effHasResult = false;
					_effForPath = null;
					_effOutPath = null;
					_effOrigClipPath = null;
					_effResultFps = 0;
					_effDirty = false;
					needRestoreView = true;
				}
			}
			AppLogger.Error("处理效果预览失败", ex5);
			Log("预览失败，" + ex5.Message);
			PreviewDeckStatus("预览失败，" + ex5.Message);
			if (!keptOld && EffectPlayerHint != null) EffectPlayerHint.Text = "预览失败，详见左下角日志";
		}
		finally
		{
			_effBusy = false;
			EffectCancelBtn.IsEnabled = false;
			EffectCancelBtn.Visibility = Visibility.Collapsed;
			EffectProgress.Visibility = Visibility.Collapsed;
			UpdatePendingCardState(busy: false);
			if (PendingQuickRunBtn != null)
			{
				PendingQuickRunBtn.IsEnabled = CanRunPreview;
			}
			try
			{
				_effCts?.Dispose();
			}
			catch (Exception ex6)
			{
				QuietWarn("VideoView.xaml.cs#275", ex6);
			}
			_effCts = null;
			Log($"========== 预览处理 结束(用时 {sw.Elapsed.TotalSeconds:0} 秒)==========");
			if (!committed && generation == _previewLoadGen && IsPreviewOverlayActive
				&& _previewItem != null && ReferenceEquals(_previewItem, item)
				&& (needRestoreView || (!_effHasResult && PreviewPlayer?.Source == null && CmpPlayerTop?.Source == null)))
			{
				ApplyPreviewView();
			}
			UpdatePreviewDeck();
			if (committed && _effDirty && generation == _previewLoadGen && IsPreviewOverlayActive)
			{
				PreviewDeckStatus("参数或选区已变更 · 当前播放的是上次结果");
				MarkPreviewDirty();
			}
		}
	}

	/// <summary>
	/// 极速切出与预览成片严格同起点（t=0）、无 B 帧、密集关键帧的原片短片，
	/// 让原片与效果在 MediaFoundation 中同起跑线解码，彻底消除左边延迟与左右不同步。
	/// </summary>
	private static async Task<string?> BuildAlignedOrigPreviewClipAsync(string inputPath, double startSec, double lenSec, CancellationToken ct)
	{
		string? clipOut = null;
		try
		{
			string? ffmpeg = VideoService.FfmpegPath;
			if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg) || !File.Exists(inputPath))
			{
				return null;
			}
			string dir = System.IO.Path.Combine(VideoService.PickTempRoot(), "ALHPro", "preview");
			Directory.CreateDirectory(dir);
			clipOut = System.IO.Path.Combine(dir, $"preview_orig_{Guid.NewGuid():N}.mp4");
			CultureInfo inv = CultureInfo.InvariantCulture;
			double s = Math.Max(0.0, startSec);
			double dur = Math.Max(0.2, lenSec);
			// 与 VideoService 拆帧保持相同的 -ss 精确位置（放在 -i 前后结合精确解码），无 B 帧 + 15 帧关键帧间隔，解码零滞后
			string args = $"-hide_banner -loglevel error -y -ss {s.ToString("0.###", inv)} -i \"{inputPath}\" -t {dur.ToString("0.###", inv)} -c:v libx264 -preset ultrafast -crf 16 -pix_fmt yuv420p -g 15 -bf 0 -movflags +faststart -c:a aac -b:a 128k \"{clipOut}\"";
			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = ffmpeg,
				Arguments = args,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardError = true,
				RedirectStandardOutput = true
			};
			var result = await VideoService.RunProbeAsync(psi, 60000, ct);
			ct.ThrowIfCancellationRequested();
			if (result.Code == 0 && File.Exists(clipOut) && new FileInfo(clipOut).Length > 1024)
			{
				AppLogger.Info($"[预览对齐] 已生成零延迟原片短片: {System.IO.Path.GetFileName(clipOut)} ({s:0.###}s, {dur:0.###}s)");
				return clipOut;
			}
			TryDeleteTempFile(clipOut, retries: 1);
			return null;
		}
		catch (OperationCanceledException)
		{
			// 【P1-3】取消必须上抛给 StartEffectPreviewAsync；半成品对齐片先删掉再原样抛出。
			TryDeleteTempFile(clipOut, retries: 1);
			throw;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#alignedOrigClip", ex);
			TryDeleteTempFile(clipOut, retries: 1);
			return null;
		}
	}

	/// <summary>安全删除临时预览文件；被播放器短暂占用时异步重试几次，避免旧对齐片/旧成片永久残留。</summary>
	private static void TryDeleteTempFile(string? path, int retries = 8)
	{
		if (string.IsNullOrEmpty(path))
		{
			return;
		}
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
			return;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#delTemp", ex);
		}
		if (retries <= 0)
		{
			return;
		}
		_ = Task.Run(async () =>
		{
			for (int i = 0; i < retries; i++)
			{
				await Task.Delay(200).ConfigureAwait(false);
				try
				{
					if (!File.Exists(path))
					{
						return;
					}
					File.Delete(path);
					return;
				}
				catch
				{
				}
			}
		});
	}

	private void PlayEffectResult(string path)
	{
		try
		{
			// 【P1-2】预览层已关闭/页面已离页：绝不切视图、起双视口或调用任何播放器 Play()。
			if (!IsPreviewOverlayActive)
			{
				AppLogger.Info("[预览] 预览页不可见或页面未加载，跳过预览结果自动播放");
				return;
			}
			_previewViewMode = Math.Clamp(_previewViewMode, 0, 3);
			_viewSyncing = true;
			try
			{
				if (PreviewViewRadios != null)
				{
					PreviewViewRadios.SelectedIndex = _previewViewMode;
				}
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#288", ex);
			}
			_viewSyncing = false;
			EffectPlayerHint.Visibility = Visibility.Collapsed;
			_effAutoPlay = true;
			ApplyPreviewView();
		}
		catch (Exception ex2)
		{
			PreviewDeckStatus("预览已生成,但播放失败:" + ex2.Message);
		}
	}

	private void PreviewSpaceAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
	{
		args.Handled = true;
		DoPreviewSpaceToggle();
	}

	private void VideoPreviewOverlay_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
	{
		try
		{
			if (FocusManager.GetFocusedElement() is TextBox)
			{
				return;
			}
			if (e.Key == VirtualKey.Space)
			{
				e.Handled = true;
				DoPreviewSpaceToggle();
				return;
			}
			if (e.Key == VirtualKey.Escape)
			{
				e.Handled = true;
				PreviewClose_Click(this, new RoutedEventArgs());
				return;
			}
			if (!_trimMode && (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right))
			{
				e.Handled = true;
				StepPreviewFrame(e.Key == VirtualKey.Right ? 1 : -1);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#289", ex);
		}
	}

	private void SegViewBtn_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button btn && btn.Tag is string s && int.TryParse(s, out int idx))
		{
			idx = Math.Clamp(idx, 0, 3);
			int prevMode = _previewViewMode;
			bool changed = prevMode != idx;
			bool hasResult = _effHasResult || !string.IsNullOrEmpty(_effOutPath);
			bool instantSameCanvas = hasResult && (prevMode == 0 || prevMode == 1 || prevMode == 3) && (idx == 0 || idx == 1 || idx == 3);
			_previewViewMode = idx;
			if (idx == 3 && !instantSameCanvas)
			{
				_compareSplit = 0.5;
				_splitRatio = 0.5;
			}
			if (PreviewViewRadios != null)
			{
				_viewSyncing = true;
				try
				{
					PreviewViewRadios.SelectedIndex = idx;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#segRadioSync", ex);
				}
				finally
				{
					_viewSyncing = false;
				}
			}
			SyncPreviewSegmentedUi(idx);
			_previewViewMode = idx;
			ApplyPreviewView();
			if (changed && !instantSameCanvas)
			{
				if (_keepZoomOnce)
				{
					_keepZoomOnce = false;
				}
				else
				{
					ResetZoomForNewContent();
				}
			}
		}
	}

	private void SyncPreviewSegmentedUi(int selectedIdx)
	{
		try
		{
			Button?[] btns = new Button?[] { SegViewOriginalBtn, SegViewEffectBtn, SegViewBothBtn, SegViewSplitBtn };
			Brush accent = (Application.Current.Resources.TryGetValue("AppAccentBrush", out object? aObj) && aObj is Brush ab)
				? ab
				: new SolidColorBrush(Color.FromArgb(255, 59, 130, 246));
			Brush textMuted = (Application.Current.Resources.TryGetValue("AppTextBrush", out object? tObj) && tObj is Brush tb)
				? tb
				: new SolidColorBrush(Color.FromArgb(255, 226, 232, 240));
			Brush transparent = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
			Brush white = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));

			for (int i = 0; i < btns.Length; i++)
			{
				Button? b = btns[i];
				if (b == null) continue;
				bool active = i == selectedIdx;
				b.Background = active ? accent : transparent;
				b.Foreground = active ? white : textMuted;
				b.Opacity = active ? 1.0 : 0.78;
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#segUi", ex);
		}
	}

	private void CmpStepBackBtn_Click(object sender, RoutedEventArgs e)
	{
		StepPreviewFrame(-1);
	}

	private void CmpStepFwdBtn_Click(object sender, RoutedEventArgs e)
	{
		StepPreviewFrame(1);
	}

	private void StepPreviewFrame(int delta)
	{
		try
		{
			double fps = 24.0;
			if (_previewItem != null)
			{
				if (_previewItem.CustomFps.HasValue && _previewItem.CustomFps.Value > 1.0)
				{
					fps = _previewItem.CustomFps.Value;
				}
				else if (!string.IsNullOrWhiteSpace(_previewItem.FpsProbe)
					&& AlhPro.Core.FfprobeFps.TryParsePositiveFinite(_previewItem.FpsProbe.Trim().Split(' ')[0], out double parsedFps)
					&& parsedFps > 1.0)
				{
					fps = parsedFps;
				}
			}
			bool hasRes = _effHasResult || !string.IsNullOrEmpty(_effOutPath);
			if (hasRes && _previewViewMode == 1 && _effResultFps > 1.0)
			{
				fps = _effResultFps;
			}
			double step = Math.Clamp(1.0 / fps, 0.001, 0.2) * delta;

			// 先暂停全部活跃路再精准步进，确保双路帧号严格对齐
			double origBase = EffectiveOrigStart;
			if (_bothMode)
			{
				_bothUserPlaying = false;
				BothPlayerL?.MediaPlayer?.Pause();
				BothPlayerR?.MediaPlayer?.Pause();
				MediaPlaybackSession? sL = BothPlayerL?.MediaPlayer?.PlaybackSession;
				MediaPlaybackSession? sR = BothPlayerR?.MediaPlayer?.PlaybackSession;
				double durL = sL?.NaturalDuration.TotalSeconds ?? Math.Max(0.2, PlaybackLength);
				double cur = sL?.Position.TotalSeconds ?? origBase;
				double segEnd = Math.Min(durL, origBase + Math.Max(0.2, PlaybackLength));
				double nextOrig = Math.Clamp(cur + step, origBase, Math.Max(origBase, segEnd - 0.005));
				double nextRel = Math.Max(0.0, nextOrig - origBase);
				if (sL != null) sL.Position = TimeSpan.FromSeconds(nextOrig);
				if (sR != null)
				{
					double durR = sR.NaturalDuration.TotalSeconds;
					sR.Position = TimeSpan.FromSeconds(durR > 0.05 ? Math.Clamp(nextRel, 0.0, durR - 0.005) : nextRel);
				}
				SetCmpPlayGlyph(playing: false);
				if (CmpSeek != null && CmpTime != null)
				{
					double span = Math.Max(0.2, PlaybackLength);
					_cmpSeekSync = true;
					try
					{
						CmpSeek.Value = Math.Clamp(nextRel / span * 100.0, 0.0, 100.0);
						CmpTime.Text = EffTime(nextRel) + " / " + EffTime(span);
					}
					finally { _cmpSeekSync = false; }
				}
				ShowCompareBarTemporarily();
				return;
			}

			if (_instantPairActive && hasRes)
			{
				_cmpUserPlaying = false;
				PreviewPlayer?.MediaPlayer?.Pause();
				EffectPlayer?.MediaPlayer?.Pause();
				MediaPlaybackSession? sOrig = PreviewPlayer?.MediaPlayer?.PlaybackSession;
				MediaPlaybackSession? sEff = EffectPlayer?.MediaPlayer?.PlaybackSession;
				double span = Math.Max(0.2, PlaybackLength);
				double durE = sEff?.NaturalDuration.TotalSeconds ?? span;
				double curRel = sEff?.Position.TotalSeconds ?? 0.0;
				double nextRel = Math.Clamp(curRel + step, 0.0, Math.Max(0.0, Math.Min(durE, span) - 0.005));
				if (sEff != null) sEff.Position = TimeSpan.FromSeconds(nextRel);
				if (sOrig != null) sOrig.Position = TimeSpan.FromSeconds(origBase + nextRel);
				SetCmpPlayGlyph(playing: false);
				if (CmpSeek != null && CmpTime != null)
				{
					_cmpSeekSync = true;
					try
					{
						CmpSeek.Value = Math.Clamp(nextRel / span * 100.0, 0.0, 100.0);
						CmpTime.Text = EffTime(nextRel) + " / " + EffTime(span);
					}
					finally { _cmpSeekSync = false; }
				}
				ShowCompareBarTemporarily();
				return;
			}

			if (_splitMode && hasRes)
			{
				CmpPlayerTop?.MediaPlayer?.Pause();
				CmpPlayerBottom?.MediaPlayer?.Pause();
				MediaPlaybackSession? sTop = CmpPlayerTop?.MediaPlayer?.PlaybackSession;
				MediaPlaybackSession? sBot = CmpPlayerBottom?.MediaPlayer?.PlaybackSession;
				double cur = sTop?.Position.TotalSeconds ?? PlaybackStart;
				double durTop = sTop?.NaturalDuration.TotalSeconds ?? Math.Max(0.2, PlaybackStart + PlaybackLength);
				double segEnd = Math.Min(durTop, PlaybackStart + Math.Max(0.2, PlaybackLength));
				double nextOrig = Math.Clamp(cur + step, PlaybackStart, Math.Max(PlaybackStart, segEnd - 0.005));
				double nextRel = Math.Max(0.0, nextOrig - PlaybackStart);
				if (sTop != null) sTop.Position = TimeSpan.FromSeconds(nextOrig);
				if (sBot != null)
				{
					double durB = sBot.NaturalDuration.TotalSeconds;
					sBot.Position = TimeSpan.FromSeconds(durB > 0.05 ? Math.Clamp(nextRel, 0.0, durB - 0.005) : nextRel);
				}
				SetCmpPlayGlyph(playing: false);
				RefreshCompareBar();
				ShowCompareBarTemporarily();
				return;
			}

			MediaPlaybackSession? active = ActiveBarSession();
			if (active == null)
			{
				return;
			}
			active.MediaPlayer?.Pause();
			double dur = active.NaturalDuration.TotalSeconds;
			double target = Math.Clamp(active.Position.TotalSeconds + step, 0.0, Math.Max(0.0, dur - 0.005));
			active.Position = TimeSpan.FromSeconds(target);
			SetCmpPlayGlyph(playing: false);
			RefreshCompareBar();
			ShowCompareBarTemporarily();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#stepFrame", ex);
		}
	}

	private void DoPreviewSpaceToggle()
	{
		try
		{
			long tickCount = Environment.TickCount64;
			if (tickCount - _spaceToggleAt < 150)
			{
				return;
			}
			_spaceToggleAt = tickCount;
			Grid videoPreviewOverlay = VideoPreviewOverlay;
			if ((object)videoPreviewOverlay == null || videoPreviewOverlay.Visibility != 0 || FocusManager.GetFocusedElement() is TextBox)
			{
				return;
			}
			if (!_trimMode && (_compareMode || _instantPairActive))
			{
				CmpPlayBtn_Click(this, new RoutedEventArgs());
				return;
			}
			MediaPlayer mediaPlayer = ((_trimMode || _previewViewMode == 0) ? _srcPlayer : _resPlayer)?.MediaPlayer;
			if (mediaPlayer == null)
			{
				return;
			}
			MediaPlaybackSession playbackSession = mediaPlayer.PlaybackSession;
			if (playbackSession == null)
			{
				return;
			}
			if (playbackSession.PlaybackState == MediaPlaybackState.Playing)
			{
				mediaPlayer.Pause();
				return;
			}
			if (playbackSession.NaturalDuration.TotalSeconds > 0.05 && playbackSession.Position >= playbackSession.NaturalDuration - TimeSpan.FromMilliseconds(80.0))
			{
				try
				{
					playbackSession.Position = TimeSpan.Zero;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#290", ex);
				}
			}
			ApplyCmpRateToAll(force: false);
			mediaPlayer.Play();
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#291", ex2);
		}
	}

	private void CmpRate_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			if (!(sender is ToggleButton toggleButton))
			{
				return;
			}
			double result = 1.0;
			if (toggleButton.Tag is string s)
			{
				double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
			}
			if (result <= 0.0)
			{
				result = 1.0;
			}
			_cmpRate = result;
			UpdateRateButtons();
			ApplyCmpRateToAll(force: true);
			MediaPlayer? obj = ActivePreviewPlayer();
			MediaPlaybackSession? mediaPlaybackSession = obj?.PlaybackSession;
			if (obj == null || mediaPlaybackSession == null)
			{
				Log("对比:倍率记下 " + CmpRateLabel(result) + "(当前还没装载媒资,装好后自动生效)");
				return;
			}
			bool flag = true;
			try
			{
				flag = mediaPlaybackSession.IsSupportedPlaybackRateRange(result, result);
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#292", ex);
			}
			if (!flag && Math.Abs(result - 1.0) > 0.001)
			{
				_cmpRate = 1.0;
				ApplyCmpRateToAll(force: false);
				PreviewDeckStatus($"当前片段不支持 {CmpRateLabel(result)} · 已保持原速");
				Log("对比:" + CmpRateLabel(result) + " 不被当前片段支持(IsSupportedPlaybackRateRange=false),已保持原速");
				UpdateRateButtons();
				return;
			}
			ApplyMuteState();
			ShowCompareBarTemporarily();
			Log($"对比:慢放切到 {CmpRateLabel(result)}(PlaybackRate={result},左右两条都设)");
			if (_maskSplitActive)
			{
				AlignMaskPairAsync(toMin: true, thenPlay: false, "换倍率后");
			}
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#293", ex2);
		}
	}

	private static string CmpRateLabel(double rate)
	{
		if (!(rate >= 0.999))
		{
			return $"慢动作{1.0 / rate:0}×";
		}
		return "原速1×";
	}

	private void ApplyCmpRateToAll(bool force)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		if (TlActive && _tlCtrl != null)
		{
			try
			{
				double num = ((_cmpRate > 0.0) ? _cmpRate : 1.0);
				if (Math.Abs(_tlCtrl.ClockRate - num) > 0.0005)
				{
					_tlCtrl.ClockRate = num;
				}
			}
			catch (Exception ex)
			{
				AppLogger.Warn("控制器倍率设置异常:" + ex.Message);
			}
			ApplyMuteState();
			return;
		}
		if (_bothMode)
		{
			ApplyCmpRate(BothPlayerL?.MediaPlayer);
			ApplyCmpRate(BothPlayerR?.MediaPlayer);
		}
		else if (_splitMode)
		{
			ApplyCmpRate(CmpPlayerTop?.MediaPlayer);
			ApplyCmpRate(CmpPlayerBottom?.MediaPlayer);
		}
		else if (_compareMode || _instantPairActive)
		{
			if (_cmpSingle)
			{
				ApplyCmpRate(EffectPlayer?.MediaPlayer);
			}
			else
			{
				ApplyCmpRate(PreviewPlayer?.MediaPlayer);
				ApplyCmpRate(EffectPlayer?.MediaPlayer);
			}
		}
		else
		{
			ApplyCmpRate((_barOnOriginal ? _srcPlayer : _resPlayer)?.MediaPlayer);
		}
		ApplyMuteState();
		if (force)
		{
			double value = -1.0;
			double value2 = -1.0;
			try
			{
				value = _srcPlayer?.MediaPlayer?.PlaybackSession?.PlaybackRate ?? (-1.0);
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#294", ex2);
			}
			try
			{
				value2 = _resPlayer?.MediaPlayer?.PlaybackSession?.PlaybackRate ?? (-1.0);
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#295", ex3);
			}
			double value3 = -1.0;
			try
			{
				value3 = EffectPlayer?.MediaPlayer?.PlaybackSession?.PlaybackRate ?? (-1.0);
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#296", ex4);
			}
			AppLogger.Info($"[性能] 倍率落地:源文件条({ElName(_srcPlayer)})={value:0.###} 成片条({ElName(_resPlayer)})={value2:0.###} 合成片条={value3:0.###}(目标 {_cmpRate:0.###};视图={_lastViewMode};静音={_previewMuted})");
		}
		stopwatch.Stop();
		if (stopwatch.ElapsedMilliseconds > 30)
		{
			AppLogger.Info($"[性能] 应用倍率+静音耗时 {stopwatch.ElapsedMilliseconds} ms(切视图路上调用;写 PlaybackRate 会让管线重配置)");
		}
	}

	private void ApplyMuteState()
	{
		bool previewMuted = _previewMuted;
		// 【2026-11-23 自检修复】原来只认「PreviewPlayer / EffectPlayer / 上下两条」四个元素,
		// 而 A/B 双视口真正在播的是 BothPlayerL/R、左右对比真正在播的是 CmpPlayerTop ⇒
		// 这两种视图下点静音开关完全没有反应:声音开关被写在一个隐藏、而且已经暂停的播放器上。
		// 现在按当前视图挑出「这个视图里该出声的那一个」,并把双视口的两个播放器也纳入遍历
		// (右路恒静音,避免左右两条各放一遍同样的声音)。
		bool hasResult = _effHasResult || !string.IsNullOrEmpty(_effOutPath);
		MediaPlayerElement 出声 = _trimMode ? PreviewPlayer :
		    !hasResult ? PreviewPlayer :
		    _bothMode ? BothPlayerL : _splitMode ? CmpPlayerTop :
		    _instantPairActive ? (_previewViewMode == 0 ? PreviewPlayer : EffectPlayer) :
		    _compareMode ? EffectPlayer : _barOnOriginal ? _srcPlayer : _resPlayer;
		MediaPlayerElement[] array = new MediaPlayerElement[6] { PreviewPlayer, EffectPlayer, CmpPlayerTop, CmpPlayerBottom, BothPlayerL, BothPlayerR };
		int 写入数 = 0, unmuted = 0;
		foreach (MediaPlayerElement mediaPlayerElement2 in array)
		{
			if (mediaPlayerElement2 == null)
			{
				continue;
			}
			try
			{
				MediaPlayer mediaPlayer = mediaPlayerElement2.MediaPlayer;
				if (!(mediaPlayer == null))
				{
					bool flag = (object)mediaPlayerElement2 == 出声;
					mediaPlayer.IsMuted = !flag || previewMuted;
					if (!mediaPlayer.IsMuted) unmuted++;
					写入数++;
					mediaPlayer.MediaFailed -= EffMediaFailed;
					mediaPlayer.MediaFailed += EffMediaFailed;
				}
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#297", ex);
			}
		}
		try
		{
			if (CmpMuteIcon != null)
			{
				CmpMuteIcon.Glyph = (previewMuted ? "\ue74f" : "\ue767");
			}
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#298", ex2);
		}
		// 【2026-11-23 自检】只在状态变化时记一行,便于从日志确认「哪个视图、静音开了没、真正写了几路」。
		// A/B 与左右对比以前是"点了没反应",这行让那种情况一眼看得出(写出声=0 路或视图与预期不符)。
		try
		{
			string text3 = (_trimMode ? "裁剪" : (_bothMode ? "A/B 双视口" : (_splitMode ? "左右对比" : (_compareMode ? "单播放器对比" : "单画面"))));
			string text4 = $"{text3}|{previewMuted}|{写入数}|{unmuted}|{_previewViewMode}";
			if (!string.Equals(text4, _muteStateKey, StringComparison.Ordinal))
			{
				_muteStateKey = text4;
				AppLogger.Info($"[静音] 视图={text3}({_previewViewMode}) · 静音={(previewMuted ? "开" : "关")} · 写入 {写入数} 路 · 未静音 {unmuted} 路");
			}
		}
		catch
		{
		}
	}

	private void CmpMute_Click(object sender, RoutedEventArgs e)
	{
		_previewMuted = !_previewMuted;
		ApplyMuteState();
		ShowCompareBarTemporarily();
		Log(_previewMuted ? "预览:静音" : ("预览:打开声音" + ((_cmpRate < 0.999) ? "(当前是慢动作,声音会变调 —— 播放器把音频重采样,官方没有保音高开关)" : "")));
	}

	private void ApplyCmpRate(MediaPlayer? mp)
	{
		long tickCount = Environment.TickCount64;
		try
		{
			MediaPlaybackSession? mediaPlaybackSession = mp?.PlaybackSession;
			if (mediaPlaybackSession == null)
			{
				return;
			}
			double num = 1.0;
			try
			{
				num = mediaPlaybackSession.PlaybackRate;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#299", ex);
			}
			if (Math.Abs(num - _cmpRate) < 0.001)
			{
				_rateSkip++;
				return;
			}
			double value = num;
			if (Math.Abs(_cmpRate - 1.0) < 0.001)
			{
				mediaPlaybackSession.PlaybackRate = 1.0;
			}
			else
			{
				if (!mediaPlaybackSession.IsSupportedPlaybackRateRange(_cmpRate, _cmpRate))
				{
					return;
				}
				mediaPlaybackSession.PlaybackRate = _cmpRate;
			}
			_rateWrites++;
			AppLogger.Info($"[性能] 倍率写入 {MpName(mp)} {value:0.###}→{_cmpRate:0.###} · 写耗时 {Environment.TickCount64 - tickCount} ms · 起播累计 {(_playWatch ? (Environment.TickCount64 - _playT0) : (-1))} ms ← 这一下会让媒体管线重定时(实测换倍率冻结 ~455ms);若它落在起播路上,就是「要等一下」的来源");
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#300", ex2);
		}
	}

	private void UpdateRateButtons()
	{
		try
		{
			Set(CmpRate1Btn, 1.0);
			Set(CmpRate2Btn, 0.5);
			Set(CmpRate4Btn, 0.25);
			Set(CmpRate8Btn, 0.125);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#301", ex);
		}
		void Set(ToggleButton? b, double r)
		{
			if (b != null)
			{
				b.IsChecked = Math.Abs(_cmpRate - r) < 0.001;
			}
		}
	}

	private void StartPlaybackWhenReady(MediaPlayerElement el, string path, int tries, long gen)
	{
		try
		{
			if (gen != _viewGen)
			{
				return;
			}
			MediaPlayer mp = el.MediaPlayer;
			if (mp == null)
			{
				if (tries < 14)
				{
					Microsoft.UI.Dispatching.DispatcherQueueTimer dispatcherQueueTimer = base.DispatcherQueue.CreateTimer();
					dispatcherQueueTimer.Interval = TimeSpan.FromMilliseconds(150.0);
					dispatcherQueueTimer.IsRepeating = false;
					dispatcherQueueTimer.Tick += delegate
					{
						StartPlaybackWhenReady(el, path, tries + 1, gen);
					};
					dispatcherQueueTimer.Start();
				}
				return;
			}
			TypedEventHandler<MediaPlayer, object> h = null;
			h = (_, _) => OnUiThread(() =>
			{
				try
				{
					if (h != null)
					{
						mp.MediaOpened -= h;
					}
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#302", ex);
				}
				try
				{
					if (gen == _viewGen)
					{
						ApplyCmpRateToAll(force: false);
						EnsureBarSync();
						Log("[倒装] " + ElName(el) + " 已打开媒体:" + System.IO.Path.GetFileName(path));
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#303", ex2);
				}
			});
			mp.MediaOpened += h;
			try
			{
				mp.MediaFailed -= EffMediaFailed;
				mp.MediaFailed += EffMediaFailed;
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#304", ex3);
			}
			EnsureBarSync();
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#305", ex4);
		}
	}

	private void WarmResultPlayer(string? path)
	{
		try
		{
			if (!string.IsNullOrEmpty(path) && File.Exists(path) && !string.Equals(_resLoadedPath, path, StringComparison.OrdinalIgnoreCase))
			{
				Stopwatch stopwatch = Stopwatch.StartNew();
				PreviewBusy(on: true, "WarmResultPlayer");
				CmpPlayerBottom.Source = MediaSource.CreateFromUri(new Uri(path));
				ResetZoomForNewContent();
				_resLoadedPath = path;
				StartPlaybackWhenReady(CmpPlayerBottom, path, 0, _viewGen);
				stopwatch.Stop();
				Log($"[性能] 预装结果播放器(看处理效果专用)耗时 {stopwatch.ElapsedMilliseconds} ms —— 目的:切「看处理效果」零装载");
			}
		}
		catch (Exception ex)
		{
			AppLogger.Warn("预装结果播放器失败(切过去会按需再装):" + ex.Message);
		}
	}

	private void StartEffectPlaybackWhenReady(string path, int tries, long gen = -1L)
	{
		try
		{
			if (gen >= 0 && gen != _effGen)
			{
				return;
			}
			MediaPlayer mediaPlayer = EffectPlayer.MediaPlayer;
			if (mediaPlayer == null)
			{
				if (tries < 14)
				{
					Microsoft.UI.Dispatching.DispatcherQueueTimer dispatcherQueueTimer = base.DispatcherQueue.CreateTimer();
					dispatcherQueueTimer.Interval = TimeSpan.FromMilliseconds(150.0);
					dispatcherQueueTimer.IsRepeating = false;
					dispatcherQueueTimer.Tick += delegate
					{
						StartEffectPlaybackWhenReady(path, tries + 1, gen);
					};
					dispatcherQueueTimer.Start();
				}
				return;
			}
			if (_effOpenedHandler != null)
			{
				try
				{
					mediaPlayer.MediaOpened -= _effOpenedHandler;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#306", ex);
				}
			}
			_effOpenedHandler = (s, _) => OnUiThread(() =>
			{
				if ((gen < 0 || gen == _effGen) && IsPreviewOverlayActive && s == EffectPlayer?.MediaPlayer)
				{
					try
					{
						ApplyCmpRateToAll(force: false);
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#307", ex2);
					}
					try
					{
						UpdateZoomPixelBase(s);
					}
					catch (Exception ex3)
					{
						QuietWarn("VideoView.xaml.cs#307b", ex3);
					}
					StartBothPlayers(path);
				}
			});
			mediaPlayer.MediaOpened += _effOpenedHandler;
			try
			{
				mediaPlayer.MediaFailed -= EffMediaFailed;
				mediaPlayer.MediaFailed += EffMediaFailed;
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#308", ex4);
			}
			SetCompareSync(_compareMode || _instantPairActive);
			EnsureCmpTimer();
			StartBothPlayers(path);
		}
		catch (Exception ex5)
		{
			QuietWarn("VideoView.xaml.cs#309", ex5);
		}
	}

	private async Task RefreshResultSpecAsync(string path, int generation)
	{
		try
		{
			var token = _previewLoad?.Token ?? default;
			var (w, h) = await VideoService.ProbeSizeAsync(path, token);
			string? fpsRaw = await Task.Run(() => VideoService.ProbeFps(path, token));
			if (generation != _previewLoadGen || path != _effOutPath || !IsPreviewOverlayActive) return;
			_cmpOutSpec = $"{w}×{h}";
			_effResultFps = AlhPro.Core.FfprobeFps.TryParsePositiveFinite(fpsRaw, out var resFps) ? resFps : 0;
			UpdateCompareLabels();
			UpdatePreviewLoadWarn();
		}
		catch (OperationCanceledException) { }
		catch (Exception ex) { QuietWarn("读取预览尺寸", ex); }
	}

	private void EffMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
	{
		DispatcherQueue.TryEnqueue(() =>
		{
		    if (!IsPreviewOverlayActive || !IsActivePreviewPlayer(sender)) return;
		    PreviewBusy(on: false, "EffMediaFailed");
		    PreviewDeckStatus("播放失败，系统可能缺少解码器。请尝试 H.264 / MP4。");
		});
		AppLogger.Info($"[cmp] MediaFailed: {args.Error} {args.ErrorMessage} ext={args.ExtendedErrorCode?.Message}");
	}

	private async Task ReplayFromStartAsync()
	{
		try
		{
			MediaPlayer e = EffectPlayer?.MediaPlayer;
			MediaPlayer o = PreviewPlayer?.MediaPlayer;
			try
			{
				e?.Pause();
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#310", ex);
			}
			try
			{
				o?.Pause();
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#311", ex2);
			}
			Task task = SeekAndVerifyAsync(e, 0.0, 6);
			Task task2 = SeekAndVerifyAsync(o, 0.0, 6);
			await Task.WhenAll(task, task2).ConfigureAwait(continueOnCapturedContext: true);
			ApplyCmpRateToAll(force: false);
			SetCmpPlayGlyph(playing: true);
			try
			{
				o?.Play();
			}
			catch (Exception ex3)
			{
				QuietWarn("VideoView.xaml.cs#312", ex3);
			}
			try
			{
				e?.Play();
			}
			catch (Exception ex4)
			{
				QuietWarn("VideoView.xaml.cs#313", ex4);
			}
			Log("[对比] 片尾点播放:两条已归零并校验落地,一起重播");
			PlayWatchAfterApiCall();
			ShowCompareBarTemporarily();
		}
		catch (Exception ex5)
		{
			Log("重播失败:" + ex5.Message);
		}
	}

	private void UpdatePreviewLoadWarn()
	{
		try
		{
			if (PreviewLoadWarn == null)
			{
				return;
			}
			int result = 0;
			int result2 = 0;
			Match match = Regex.Match(_previewItem?.BaseInfo ?? "", "(\\d{3,5})\\s*[×x]\\s*(\\d{3,5})");
			if (match.Success)
			{
				int.TryParse(match.Groups[1].Value, out result);
				int.TryParse(match.Groups[2].Value, out result2);
			}
			string text = null;
			if (Math.Max(result, result2) >= 3840)
			{
				text = $"注意：素材 {result}×{result2}，属 4K 以上：预览要解码这么大的画面，容易掉帧或卡顿，慢放、4x 超分时更明显。建议用 2x 预览";
			}
			else if (Math.Max(result, result2) >= 2560)
			{
				text = $"注意：素材 {result}×{result2} 分辨率偏高:预览解码负载较高,慢放时可能卡顿。建议用 2x 预览";
			}
			if ((_cmpOutSpec ?? "").Contains("7680"))
			{
				text = "注意：处理后是 8K(长边 7680):解码负载很高,可能卡顿。建议预览用 2x";
			}
			try
			{
				string? lastSourceColorSummary = _previewColor;
				if (!string.IsNullOrEmpty(lastSourceColorSummary))
				{
					string text2 = (lastSourceColorSummary.Contains("HDR", StringComparison.OrdinalIgnoreCase) ? ("注意：本素材是 " + lastSourceColorSummary + " —— 成片与预览会转成 SDR 8bit(自动色调映射,这一步是有损的):颜色/亮度看起来会与源不同,属预期行为") : ("注意：本素材是 " + lastSourceColorSummary + " —— 中间帧与成片固定输出 SDR 8bit(不做色调映射):10bit 位深/广色域会被截成 BT.709 8bit(有损,但画面亮度不会整体变),颜色看起来可能与源略有不同"));
					text = (string.IsNullOrEmpty(text) ? text2 : (text2 + "；" + text));
				}
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#314", ex);
			}
			PreviewLoadWarn.Text = text ?? "";
			PreviewLoadWarn.Visibility = (string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible);
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#315", ex2);
		}
	}


	private void SetTwoFileBoth(bool on)
	{
		try
		{
			if (!on)
			{
				if (!_twoFileBoth)
				{
					return;
				}
				_twoFileBoth = false;

				_splitFramePadX = (_splitFrameVw = 0.0);
				try
				{
					NormalizeHostGeometry(PreviewPlayerHost);
					NormalizePlayerElement(PreviewPlayer);
					NormalizeHostGeometry(EffectPlayerHost);
					NormalizePlayerElement(EffectPlayer);
					if (PlayerArea != null)
					{
						PlayerArea.Clip = null;
					}
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#316", ex);
				}
				ApplyPlayerClip();
			}
			else
			{
				if (string.IsNullOrEmpty(_twoFileSrc) || string.IsNullOrEmpty(_twoFileProc) || !File.Exists(_twoFileSrc) || !File.Exists(_twoFileProc))
				{
					try
					{
						AppLogger.Info($"[视图] 两文件开不起来: 左={(_twoFileSrc ?? "(null)")}(存在={File.Exists(_twoFileSrc ?? "")}) · 右={(_twoFileProc ?? "(null)")}(存在={File.Exists(_twoFileProc ?? "")})");
					}
					catch
					{
					}
					return;
				}
				double seekTo = 0.0;
				bool play = false;
				try
				{
					MediaPlaybackSession mediaPlaybackSession = EffectPlayer.MediaPlayer?.PlaybackSession;
					if (mediaPlaybackSession != null)
					{
						seekTo = mediaPlaybackSession.Position.TotalSeconds;
						play = mediaPlaybackSession.PlaybackState == MediaPlaybackState.Playing;
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#317", ex2);
				}
				bool flag = _previewViewMode == 3;
				bool value = false;
				if (!string.Equals(_previewLoadedPath, _twoFileSrc, StringComparison.OrdinalIgnoreCase))
				{
					PreviewPlayer.Source = MediaSource.CreateFromUri(new Uri(_twoFileSrc));
					_previewLoadedPath = _twoFileSrc;
					RecacheMediaRefs("两文件并排装上原片后");
					value = true;
				}
				if (!string.Equals(_effLoadedPath, _twoFileProc, StringComparison.OrdinalIgnoreCase))
				{
					LoadEffectSource(_twoFileProc, seekTo, play);
					_effLoadedPath = _twoFileProc;
					value = true;
				}
				try
				{
					PreviewPlayerHost.Visibility = Visibility.Visible;
					EffectPlayerHost.Visibility = Visibility.Visible;
					MediaPlayerElement[] array = new MediaPlayerElement[2] { PreviewPlayer, EffectPlayer };
					foreach (MediaPlayerElement obj in array)
					{
						obj.ClearValue(FrameworkElement.WidthProperty);
						obj.ClearValue(FrameworkElement.HeightProperty);
						obj.Stretch = Stretch.Uniform;
					}
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#318", ex3);
				}
				_twoFileBoth = true;
				ApplyTwoFileLayout();
				// 【2026-11-23 自检修复】换成两文件形态时要换原片源,换源会把播放器停住;
				// 而上面那个 play 标志取的是 EffectPlayer 的状态,在 A/B 视图里它本来就被暂停着,
				// 结果切到左右对比两条都停在开头,用户得手动点一下播放才动 —— 这就是
				// 「切过去不动」的真根因。这里统一起播,并把进度条复位到段首。
				if (flag)
				{
					try
					{
						MediaPlayer 原片播放器 = PreviewPlayer?.MediaPlayer;
						MediaPlayer 成片播放器 = EffectPlayer?.MediaPlayer;
						bool alreadyPlaying = 成片播放器?.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing
							&& 原片播放器?.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing;
						// 若两路已经在常驻双流中无缝播放且未换源，绝不倒退回 0 秒
						if (value || !alreadyPlaying)
						{
							double origBase = EffectiveOrigStart;
							double span = Math.Max(0.2, PlaybackLength);
							double startRel = (_hasPendingResume ? Math.Clamp(_pendingResumeRelSec, 0.0, Math.Max(0.0, span - 0.02)) : Math.Clamp(seekTo, 0.0, Math.Max(0.0, span - 0.02)));
							bool wantPlay = (_hasPendingResume ? _pendingResumePlaying : true);
							if (原片播放器 != null)
							{
								原片播放器.Position = TimeSpan.FromSeconds(origBase + startRel);
								if (wantPlay) 原片播放器.Play(); else 原片播放器.Pause();
							}
							if (成片播放器 != null)
							{
								成片播放器.Position = TimeSpan.FromSeconds(startRel);
								if (wantPlay) 成片播放器.Play(); else 成片播放器.Pause();
							}
							_cmpSeekSync = true;
							try
							{
								CmpSeek.Value = Math.Clamp(startRel / span * 100.0, 0.0, 100.0);
								if (CmpTime != null)
								{
									CmpTime.Text = EffTime(startRel) + " / " + EffTime(PlaybackLength);
								}
							}
							finally
							{
								_cmpSeekSync = false;
							}
						}
					}
					catch (Exception exPlay)
					{
						QuietWarn("VideoView.xaml.cs#twoFilePlay", exPlay);
					}
				}
				Log($"[{(flag ? "左右对比" : "两者同时")}·两文件] 左=原片({System.IO.Path.GetFileName(_twoFileSrc)}) 右=处理后({System.IO.Path.GetFileName(_twoFileProc)}) —— 各自原生像素、各自解码(本次换源={value})");

			}
		}
		catch (Exception ex4)
		{
			Log("两文件形态启用失败,退回合成片:" + ex4.Message);
			_twoFileBoth = false;
		}
	}

	private async Task AlignSplitSourceAsync(double absSec, bool play)
	{
		try
		{
			MediaPlayer mp = PreviewPlayer?.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = mp?.PlaybackSession;
			if (mp == null || mediaPlaybackSession == null || !_twoFileBoth)
			{
				return;
			}
			double num = -999.0;
			try
			{
				num = mediaPlaybackSession.Position.TotalSeconds;
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#319", ex);
			}
			if (Math.Abs(num - Math.Max(0.0, absSec)) > 0.12)
			{
				await SeekAndVerifyAsync(mp, Math.Max(0.0, absSec), 2);
			}
			if (!_twoFileBoth || !IsPreviewOverlayActive)
			{
				return;
			}
			ApplyCmpRateToAll(force: false);
			if (play)
			{
				try
				{
					mp.Play();
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#320", ex2);
				}
			}
			else
			{
				try
				{
					mp.Pause();
				}
				catch (Exception ex3)
				{
					QuietWarn("VideoView.xaml.cs#321", ex3);
				}
			}
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#322", ex4);
		}
	}

	/// <summary>
	/// 只按当前分割比例重设左右两个宿主容器的裁剪矩形,不碰任何布局属性。
	/// 【2026-11-24】拖动分割线时每一帧都调它,开销只有两次 Rect 赋值,
	/// 不会触发测量/排列,画面跟着手走。
	/// </summary>
	private void ApplyTwoFileSplitClipsForCurrentZoom()
	{
		try
		{
			if (!_twoFileBoth)
			{
				return;
			}
			double viewW = ZoomScroll?.ViewportWidth ?? 0.0;
			double viewH = ZoomScroll?.ViewportHeight ?? 0.0;
			if (viewW <= 8.0)
			{
				viewW = PlayerArea?.ActualWidth ?? 0.0;
			}
			if (viewH <= 8.0)
			{
				viewH = PlayerArea?.ActualHeight ?? 0.0;
			}
			var (paneW, paneH) = ContentSize();
			if (viewW <= 8.0 || viewH <= 8.0 || paneW <= 8.0 || paneH <= 8.0)
			{
				return;
			}
			double z = Math.Max(1.0, ZoomScroll?.ZoomFactor ?? _zoomZ);
			double ratio = Math.Clamp(_compareSplit, 0.02, 0.98);
			double screenSplitX = ((z > 1.001 || _splitFrameVw <= 1.0)
				? Math.Round(viewW * ratio)
				: Math.Round(_splitFramePadX + _splitFrameVw * ratio));
			double offX = ((z > 1.001) ? (ZoomScroll?.HorizontalOffset ?? _panX) : 0.0);
			double clipX = Math.Clamp((offX + screenSplitX) / z, 1.0, Math.Max(2.0, paneW - 1.0));
			double h = Math.Round(paneH);
			if (PreviewPlayerHost != null)
			{
				if (_splitClipTop == null)
				{
					_splitClipTop = new RectangleGeometry();
				}
				_splitClipTop.Rect = new Rect(0.0, 0.0, clipX, h);
				PreviewPlayerHost.Clip = _splitClipTop;
			}
			if (EffectPlayerHost != null)
			{
				if (_splitClipBottom == null)
				{
					_splitClipBottom = new RectangleGeometry();
				}
				_splitClipBottom.Rect = new Rect(clipX, 0.0, Math.Max(1.0, paneW - clipX), h);
				EffectPlayerHost.Clip = _splitClipBottom;
			}
			if (CompareSplitter != null)
			{
				CompareSplitter.Visibility = Visibility.Visible;
				PlaceSplitter(screenSplitX);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitZoomClip", ex);
		}
	}

	private void ApplySplitClipOnly()
	{
		try
		{
			if (!_twoFileBoth)
			{
				return;
			}
			if (ZoomNow() > 1.001)
			{
				ApplyTwoFileSplitClipsForCurrentZoom();
				return;
			}
			if (_splitFrameVw <= 1.0)
			{
				return;
			}
			double ah = PlayerArea?.ActualHeight ?? 0.0;
			if (ah <= 8.0)
			{
				return;
			}
			// 【2026-11-24】切分算法抽到 AlhPro.Core.SplitClipGeometry,单测钉住「线在哪、画面就切在哪」。
			var (clipL, clipR) = SplitClipGeometry.Clip(_splitFramePadX, _splitFrameVw, _compareSplit, ah);
			double x = clipL.X + clipL.W;
			double h = clipL.H;
			if (PreviewPlayerHost != null)
			{
				if (_splitClipTop == null)
				{
					_splitClipTop = new RectangleGeometry();
				}
				_splitClipTop.Rect = new Rect(clipL.X, clipL.Y, clipL.W, clipL.H);
				PreviewPlayerHost.Clip = _splitClipTop;
			}
			if (EffectPlayerHost != null)
			{
				if (_splitClipBottom == null)
				{
					_splitClipBottom = new RectangleGeometry();
				}
				_splitClipBottom.Rect = new Rect(clipR.X, clipR.Y, clipR.W, clipR.H);
				EffectPlayerHost.Clip = _splitClipBottom;
			}
			if (CompareSplitter != null)
			{
				CompareSplitter.Visibility = Visibility.Visible;
				PlaceSplitter(x);
			}
			if (Environment.TickCount64 - _splitClipLogAt >= 500)
			{
				_splitClipLogAt = Environment.TickCount64;
				Log($"[分割线] 裁剪位 {x:0.#} · 画面宽 {_splitFrameVw:0.#} · 左边距 {_splitFramePadX:0.#} · 比例 {_compareSplit:0.###}");
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#splitClipOnly", ex);
		}
	}

	private void ApplyTwoFileLayout()
	{
		if (!_twoFileBoth)
		{
			return;
		}
		try
		{
			var (num, num2) = ContentSize();
			if (num < 80.0 || num2 < 40.0)
			{
				return;
			}
			if (_previewViewMode == 3)
			{
				ApplyTwoFileSplitLayout(num, num2);
				return;
			}
			double num3 = Math.Floor(num / 2.0);
			if (PreviewPlayerHost != null)
			{
				PreviewPlayerHost.Width = num3;
				PreviewPlayerHost.Height = num2;
				PreviewPlayerHost.HorizontalAlignment = HorizontalAlignment.Left;
				PreviewPlayerHost.VerticalAlignment = VerticalAlignment.Top;
				PreviewPlayerHost.Margin = new Thickness(0.0);
				PreviewPlayerHost.Clip = null;
			}
			if (EffectPlayerHost != null)
			{
				EffectPlayerHost.Width = num3;
				EffectPlayerHost.Height = num2;
				EffectPlayerHost.HorizontalAlignment = HorizontalAlignment.Left;
				EffectPlayerHost.VerticalAlignment = VerticalAlignment.Top;
				EffectPlayerHost.Margin = new Thickness(num3, 0.0, 0.0, 0.0);
				EffectPlayerHost.Clip = null;
			}
			if (CompareSplitter != null)
			{
				CompareSplitter.Visibility = Visibility.Visible;
				PlaceSplitter(num3);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#323", ex);
		}
	}

	private void ApplyTwoFileSplitLayout(double aw, double ah)
	{
		try
		{
			double num = 0.0;
			double num2 = 0.0;
			try
			{
				MediaPlaybackSession mediaPlaybackSession = PreviewPlayer?.MediaPlayer?.PlaybackSession;
				if (mediaPlaybackSession != null && mediaPlaybackSession.NaturalVideoWidth > 16 && mediaPlaybackSession.NaturalVideoHeight > 16)
				{
					num = mediaPlaybackSession.NaturalVideoWidth;
					num2 = mediaPlaybackSession.NaturalVideoHeight;
				}
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#324", ex);
			}
			if (num <= 16.0 || num2 <= 16.0)
			{
				try
				{
					MediaPlaybackSession mediaPlaybackSession2 = EffectPlayer?.MediaPlayer?.PlaybackSession;
					if (mediaPlaybackSession2 != null && mediaPlaybackSession2.NaturalVideoWidth > 16 && mediaPlaybackSession2.NaturalVideoHeight > 16)
					{
						num = mediaPlaybackSession2.NaturalVideoWidth;
						num2 = mediaPlaybackSession2.NaturalVideoHeight;
					}
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#325", ex2);
				}
			}
			double num3 = ((num > 16.0 && num2 > 16.0) ? (num / num2) : ((ah > 8.0) ? (aw / ah) : 1.7777777777777777));
			if (num3 <= 0.05)
			{
				num3 = 1.7777777777777777;
			}
			double num4 = ah * num3;
			double num5 = ah;
			if (num4 > aw)
			{
				num4 = aw;
				num5 = num4 / num3;
			}
			if (num4 < 40.0 || num5 < 30.0)
			{
				return;
			}
			_splitFramePadX = (aw - num4) / 2.0;
			_splitFrameVw = num4;
			double num6 = Math.Round(_splitFramePadX + _splitFrameVw * Math.Clamp(_compareSplit, 0.02, 0.98));
			double num7 = Math.Round(aw);
			double height = Math.Round(ah);
			if (PreviewPlayerHost != null)
			{
				PreviewPlayerHost.ClearValue(FrameworkElement.WidthProperty);
				PreviewPlayerHost.ClearValue(FrameworkElement.HeightProperty);
				PreviewPlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
				PreviewPlayerHost.VerticalAlignment = VerticalAlignment.Stretch;
				PreviewPlayerHost.Margin = new Thickness(0.0);
				if ((object)_splitClipTop == null)
				{
					_splitClipTop = new RectangleGeometry();
				}
				_splitClipTop.Rect = new Rect(0.0, 0.0, Math.Max(1.0, num6), height);
				PreviewPlayerHost.Clip = _splitClipTop;
			}
			if (EffectPlayerHost != null)
			{
				EffectPlayerHost.ClearValue(FrameworkElement.WidthProperty);
				EffectPlayerHost.ClearValue(FrameworkElement.HeightProperty);
				EffectPlayerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
				EffectPlayerHost.VerticalAlignment = VerticalAlignment.Stretch;
				EffectPlayerHost.Margin = new Thickness(0.0);
				if ((object)_splitClipBottom == null)
				{
					_splitClipBottom = new RectangleGeometry();
				}
				_splitClipBottom.Rect = new Rect(Math.Max(0.0, num6), 0.0, Math.Max(1.0, num7 - num6), height);
				EffectPlayerHost.Clip = _splitClipBottom;
			}
			if (PlayerArea != null)
			{
				PlayerArea.Clip = null;
			}
			if (ZoomNow() > 1.001)
			{
				ApplyTwoFileSplitClipsForCurrentZoom();
			}
			else if (CompareSplitter != null)
			{
				CompareSplitter.Visibility = Visibility.Visible;
				PlaceSplitter(num6);
			}
			if (num <= 16.0 || num2 <= 16.0)
			{
				EnsureSplitFrameReadyAsync();
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#326", ex3);
		}
	}

	private async Task EnsureSplitFrameReadyAsync()
	{
		if (_splitFrameWaitBusy)
		{
			return;
		}
		_splitFrameWaitBusy = true;
		try
		{
			for (int i = 0; i < 12; i++)
			{
				await Task.Delay(150);
				if (!_twoFileBoth)
				{
					break;
				}
				double num = 0.0;
				double num2 = 0.0;
				try
				{
					MediaPlaybackSession mediaPlaybackSession = PreviewPlayer?.MediaPlayer?.PlaybackSession;
					if (mediaPlaybackSession != null)
					{
						num = mediaPlaybackSession.NaturalVideoWidth;
						num2 = mediaPlaybackSession.NaturalVideoHeight;
					}
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#327", ex);
				}
				if (num <= 16.0 || num2 <= 16.0)
				{
					try
					{
						MediaPlaybackSession mediaPlaybackSession2 = EffectPlayer?.MediaPlayer?.PlaybackSession;
						if (mediaPlaybackSession2 != null)
						{
							num = mediaPlaybackSession2.NaturalVideoWidth;
							num2 = mediaPlaybackSession2.NaturalVideoHeight;
						}
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#328", ex2);
					}
				}
				if (num > 16.0 && num2 > 16.0)
				{
					ApplyTwoFileLayout();
					break;
				}
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#329", ex3);
		}
		finally
		{
			_splitFrameWaitBusy = false;
		}
	}

	private void ApplyWantedSeek()
	{
		FlushPendingSeeks();
	}

	private static async Task SeekAndVerifyAsync(MediaPlayer? mp, double seconds, int maxTries = 8)
	{
		if (mp == null)
		{
			return;
		}
		try
		{
			MediaPlaybackSession se = mp.PlaybackSession;
			for (int i = 0; i < maxTries; i++)
			{
				try
				{
					se.Position = TimeSpan.FromSeconds(Math.Max(0.0, seconds));
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#330", ex);
				}
				for (int p = 0; p < 8; p++)
				{
					await Task.Delay(15);
					try
					{
						if (Math.Abs(se.Position.TotalSeconds - seconds) < 0.06)
						{
							return;
						}
					}
					catch (Exception ex2)
					{
						QuietWarn("VideoView.xaml.cs#331", ex2);
					}
				}
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#332", ex3);
		}
	}

	private async Task AlignAndPlayAsync()
	{
		try
		{
			MediaPlayer eff = EffectPlayer.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession = eff?.PlaybackSession;
			MediaPlayer om = PreviewPlayer.MediaPlayer;
			MediaPlaybackSession mediaPlaybackSession2 = om?.PlaybackSession;
			if (!(eff == null) && !(mediaPlaybackSession == null) && !(om == null) && !(mediaPlaybackSession2 == null))
			{
				eff.Pause();
				om.Pause();
				double num = 0.0;
				try
				{
					num = mediaPlaybackSession.Position.TotalSeconds;
				}
				catch (Exception ex)
				{
					QuietWarn("VideoView.xaml.cs#333", ex);
				}
				double num2 = EffectiveOrigStart + num;
				double num3 = -999.0;
				try
				{
					num3 = mediaPlaybackSession2.Position.TotalSeconds;
				}
				catch (Exception ex2)
				{
					QuietWarn("VideoView.xaml.cs#334", ex2);
				}
				if (Math.Abs(num3 - num2) > 0.12)
				{
					await SeekAndVerifyAsync(om, num2, 2);
				}
				ApplyCmpRateToAll(force: false);
				eff.Play();
				if (_compareMode)
				{
					om.Play();
				}
				PlayWatchAfterApiCall();
				OnUiThread(delegate
				{
					SetCmpPlayGlyph(playing: true);
				});
			}
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#335", ex3);
		}
	}

	private void StartBothPlayers(string path)
	{
		// 【P1-2】MediaOpened / 重试定时器可能在关闭预览后才回调到点：隐藏态绝不补起播。
		if (!IsPreviewOverlayActive)
		{
			return;
		}
		if (_effStarted == path)
		{
			return;
		}
		_effStarted = path;
		try
		{
			ApplyCmpRateToAll(force: false);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#336", ex);
		}
		if (_cmpSingle)
		{
			PositionEffectAndPlayAsync();
		}
		else if (_compareMode)
		{
			if (!_twoFileWant || _cmpPendingPlay)
			{
				AlignAndPlayAsync();
			}
		}
		else
		{
			if (!_compareMode)
			{
				return;
			}
			try
			{
				MediaPlayer mediaPlayer = EffectPlayer.MediaPlayer;
				if (mediaPlayer != null)
				{
					mediaPlayer.PlaybackSession.Position = TimeSpan.Zero;
					mediaPlayer.Play();
				}
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#337", ex2);
			}
		}
	}

	private void EffectCancelBtn_Click(object sender, RoutedEventArgs e)
	{
		PreviewDeckStatus("已强制停止预览。");
		UpdatePendingCardState(busy: false);
		try
		{
			_effCts?.Cancel();
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#340", ex);
		}
	}

	private async void SavePreview_Click(object sender, RoutedEventArgs e)
	{
		if (_savingPreview || _effBusy || !IsPreviewOverlayActive) return;
		AppLogger.Info($"[save] 点击进入: hasResult={_effHasResult} outPath={_effOutPath ?? "(null)"}");
		if (string.IsNullOrEmpty(_effOutPath) || !File.Exists(_effOutPath))
		{
			PreviewDeckStatus("还没有可保存的预览 —— 先点「开始预览」跑一段。");
			return;
		}
		int generation = _previewLoadGen;
		string sourcePath = _effOutPath;
		string? originalPath = !string.IsNullOrWhiteSpace(_effForPath) ? _effForPath : _previewItem?.Path;
		if (string.IsNullOrWhiteSpace(originalPath))
		{
			PreviewDeckStatus("无法确认预览对应的原片，已停止保存");
			return;
		}
		bool StillCurrent() => generation == _previewLoadGen && sourcePath == _effOutPath && IsPreviewOverlayActive
			&& (string.IsNullOrWhiteSpace(_effForPath) || string.Equals(originalPath, _effForPath, StringComparison.OrdinalIgnoreCase));
		_savingPreview = true;
		try
		{
			UpdatePreviewDeck();
			string fileNameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(originalPath);
			string value = EffTime(_effResultStart).Replace(":", "-").Replace(".", "_");
			string suggested = $"{fileNameWithoutExtension}_预览_{value}_{_effResultLen:0.#}秒";
			string ext = System.IO.Path.GetExtension(_effOutPath);
			if (string.IsNullOrEmpty(ext))
			{
				ext = ".mp4";
			}
			string key = ((ext.ToLowerInvariant() == ".mkv") ? "MKV 视频" : "MP4 视频");
			string? destPath = null;
			bool overwrite = false;
			try
			{
				var pickFileResult = await new Microsoft.Windows.Storage.Pickers.FileSavePicker(App.MainWindow.AppWindow.Id)
				{
					SuggestedFileName = suggested,
					FileTypeChoices = { 
					{
						key,
						new System.Collections.Generic.List<string> { ext }
					} }
				}.PickSaveFileAsync();
				AppLogger.Info("[save] 新版保存框返回: " + (pickFileResult?.Path ?? "(null)"));
				if (pickFileResult == null) return;
				if (pickFileResult != null && !string.IsNullOrEmpty(pickFileResult.Path))
				{
					destPath = pickFileResult.Path;
					overwrite = true;
				}
			}
			catch (Exception ex)
			{
				AppLogger.Info("[save] 新版保存框异常: " + ex.GetType().Name + " " + ex.Message);
			}
			if (destPath == null)
			{
				Windows.Storage.Pickers.FolderPicker obj = new Windows.Storage.Pickers.FolderPicker
				{
					FileTypeFilter = { "*" }
				};
				nint windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
				WinRT.Interop.InitializeWithWindow.Initialize(obj, windowHandle);
				Windows.Storage.StorageFolder storageFolder = await obj.PickSingleFolderAsync();
				AppLogger.Info("[save] 选文件夹返回: " + (storageFolder?.Path ?? "(null)"));
				if (storageFolder == null)
				{
					return;
				}
				destPath = System.IO.Path.Combine(storageFolder.Path, suggested + ext);
				int num = 2;
				while (File.Exists(destPath) && num < 100)
				{
					destPath = System.IO.Path.Combine(storageFolder.Path, $"{suggested} ({num}){ext}");
					num++;
				}
			}
			if (!StillCurrent()) return;
			var players = (_bothMode ? new[] { BothPlayerL, BothPlayerR } : new[] { PreviewPlayer, EffectPlayer })
			    .Select(e => e?.MediaPlayer).Where(p => p?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing).ToArray();
			int mode = _previewViewMode;
			try
			{
			    foreach (var p in players) p?.Pause();
			    await Task.Run(() => AlhPro.Core.OutputCommitRules.SavePreviewCopy(sourcePath, destPath, originalPath, overwrite));
			}
			finally
			{
			    if (StillCurrent() && mode == _previewViewMode)
			        foreach (var p in players) if (IsActivePreviewPlayer(p)) p?.Play();
			}
			if (StillCurrent()) PreviewDeckStatus("已保存:" + destPath);
			Log("预览已保存到:" + destPath);
		}
		catch (Exception ex4)
		{
			AppLogger.Error("保存预览失败", ex4);
			if (StillCurrent()) PreviewDeckStatus("保存失败:" + ex4.Message);
		}
		finally
		{
			_savingPreview = false;
			if (IsPreviewOverlayActive) UpdatePreviewDeck();
			if (StillCurrent() && _effDirty) MarkPreviewDirty();
		}
	}

	/// <summary>脱离并释放一个自建 MediaPlayer：先清 SeekCoalescer 槽位，再 Pause/Source=null/Dispose（全程容错）。</summary>
	private void ReleaseDetachedMediaPlayer(MediaPlayer? mp)
	{
		if (mp == null)
		{
			return;
		}
		try { _seeks.Clear(mp); } catch { }
		try { if (ReferenceEquals(mp, _origMpCache)) { _origMpCache = null; _origSessionCache = null; } } catch { }
		try { if (ReferenceEquals(mp, _barMpCache)) { _barMpCache = null; _barSession = null; } } catch { }
		try { if (ReferenceEquals(mp, _cmpPosMpCache)) { _cmpPosMpCache = null; } } catch { }
		try { mp.Pause(); } catch { }
		try { mp.Source = null; } catch { }
		try
		{
			// WinRT 投影可能暴露 Dispose() 或 Close()；反射兼容两种投影，确保旧播放器资源真正归还。
			var dispose = typeof(MediaPlayer).GetMethod("Dispose", Type.EmptyTypes);
			if (dispose != null)
			{
				dispose.Invoke(mp, null);
			}
			else
			{
				typeof(MediaPlayer).GetMethod("Close", Type.EmptyTypes)?.Invoke(mp, null);
			}
		}
		catch
		{
		}
	}

	/// <summary>把 MediaPlayerElement 上自建的旧 MediaPlayer 摘下并释放，避免对象/文件句柄被强引用泄漏。</summary>
	private void DetachAndReleaseMediaPlayer(MediaPlayerElement? element)
	{
		if (element == null)
		{
			return;
		}
		MediaPlayer? oldMp = null;
		try { oldMp = element.MediaPlayer; } catch { }
		// 【P2-2】脱离前先清掉该播放器的 SeekCoalescer 槽位，避免悬挂的延迟 seek 回访旧对象。
		if (oldMp != null)
		{
			try { _seeks.Clear(oldMp); } catch { }
		}
		try { element.SetMediaPlayer(null); } catch { }
		ReleaseDetachedMediaPlayer(oldMp);
	}

	/// <summary>目标播放器是否仍是当前预览活跃的播放器实例（旧播放器被摘下/释放后不再接受 seek）。</summary>
	private bool IsActivePreviewPlayer(MediaPlayer? mp)
	{
		if (mp == null)
		{
			return false;
		}
		try
		{
			return (object)mp == PreviewPlayer?.MediaPlayer
				|| (object)mp == EffectPlayer?.MediaPlayer
				|| (object)mp == CmpPlayerTop?.MediaPlayer
				|| (object)mp == CmpPlayerBottom?.MediaPlayer
				|| (object)mp == BothPlayerL?.MediaPlayer
				|| (object)mp == BothPlayerR?.MediaPlayer;
		}
		catch
		{
			return false;
		}
	}

	private void CleanupEffectResult()
	{
		SetCompareSync(on: false);
		// 【P2-2】清掉所有播放器的 Seek 合并槽位，旧播放器的待处理 seek 不再存活。
		try { _seeks.ClearAll(); } catch { }
		try { _seekTimer?.Stop(); } catch { }
		try
		{
			_effCts?.Cancel();
		}
		catch { }
		// 【P2-1】生成新预览/清结果前先停掉双视口与左右对比，避免旧播放器在耗时生成期间后台循环并锁住旧文件。
		try { ApplyBothMode(on: false); } catch { }
		try { ApplySplitMode(on: false); } catch { }
		try { StopBothSync(); } catch { }
		try { StopSplitSync(); } catch { }
		MediaPlayerElement[] array = new MediaPlayerElement[4] { EffectPlayer, CmpPlayerBottom, PreviewPlayer, CmpPlayerTop };
		foreach (MediaPlayerElement element in array)
		{
			try
			{
				element?.MediaPlayer?.Pause();
			}
			catch (Exception ex)
			{
				QuietWarn("VideoView.xaml.cs#343", ex);
			}
			try
			{
				if (element != null)
				{
					element.Source = null;
				}
			}
			catch (Exception ex2)
			{
				QuietWarn("VideoView.xaml.cs#344", ex2);
			}
		}
		_resLoadedPath = null;
		_previewLoadedPath = null;
		_srcLoadedPath = null;
		EffectPlayerHint.Visibility = Visibility.Collapsed;
		EffectProgress.Value = 0.0;
		_effHasResult = false;
		_effDirty = false;
		_effForPath = null;
		_effResultFps = 0;
		_effLoadedPath = null;
		_effAutoPlay = false;
		_instantPairActive = false;
		_hasPendingResume = false;
		string? effOrigClipPath = _effOrigClipPath;
		_effOrigClipPath = null;
		if (!string.IsNullOrEmpty(effOrigClipPath))
		{
			// 播放器已先切源/停下，再安全删（被短暂占用时异步重试）。
			TryDeleteTempFile(effOrigClipPath);
		}
		string effOutPath = _effOutPath;
		_effOutPath = null;
		if (!string.IsNullOrEmpty(effOutPath))
		{
			TryDeleteTempFile(effOutPath);
		}
		try
		{
			_cmpCts?.Cancel();
		}
		catch (Exception ex6)
		{
			QuietWarn("VideoView.xaml.cs#348", ex6);
		}
		try
		{
			_cmpCts?.Dispose();
		}
		catch (Exception ex7)
		{
			QuietWarn("VideoView.xaml.cs#349", ex7);
		}
		_cmpCts = null;
		try
		{
			_cmpSplitDebounce?.Stop();
		}
		catch (Exception ex8)
		{
			QuietWarn("VideoView.xaml.cs#350", ex8);
		}
		_cmpClipGen++;
		lock (_cmpBakeLock)
		{
			_cmpBakePendingPct = -1;
		}
		_cmpClipRendering = false;
		_cmpClipReady = false;
		_cmpSplitReady = false;
		_cmpSingle = false;
		_cmpClipPct = 0;
		_cmpClipW = (_cmpClipH = 0);
		_resNativeW = (_resNativeH = 0);
		_resNativeLogged = "";
		_cmpSplitW = (_cmpSplitH = 0);
		_cmpLoadedW = (_cmpLoadedH = 0);
		_cmpPendingSeek = 0.0;
		_cmpPendingPlay = false;
		UpdateRateButtons();
		_cmpSrcSpec = "";
		_cmpOutSpec = "";
		UpdateCompareLabels();
		string cmpClipPath = _cmpClipPath;
		_cmpClipPath = null;
		if (!string.IsNullOrEmpty(cmpClipPath))
		{
			try
			{
				if (File.Exists(cmpClipPath))
				{
					File.Delete(cmpClipPath);
				}
			}
			catch (Exception ex9)
			{
				QuietWarn("VideoView.xaml.cs#351", ex9);
			}
		}
		string cmpSplitPath = _cmpSplitPath;
		_cmpSplitPath = null;
		if (!string.IsNullOrEmpty(cmpSplitPath))
		{
			try
			{
				if (File.Exists(cmpSplitPath))
				{
					File.Delete(cmpSplitPath);
				}
			}
			catch (Exception ex10)
			{
				QuietWarn("VideoView.xaml.cs#352", ex10);
			}
		}
		try
		{
			lock (_cmpBakeLock)
			{
				foreach (string value in _cmpSplitCache.Values)
				{
					try
					{
						if (File.Exists(value))
						{
							File.Delete(value);
						}
					}
					catch (Exception ex11)
					{
						QuietWarn("VideoView.xaml.cs#353", ex11);
					}
				}
				_cmpSplitCache.Clear();
			}
		}
		catch (Exception ex12)
		{
			QuietWarn("VideoView.xaml.cs#354", ex12);
		}
		if (CmpBuildingText != null)
		{
			CmpBuildingText.Visibility = Visibility.Collapsed;
		}
		_compareMode = false;
		if (CompareSplitter != null)
		{
			CompareSplitter.Visibility = Visibility.Collapsed;
		}
		ApplyPlayerClip();
	}

	private void CleanupEffectOutput()
	{
		CleanupEffectResult();
	}

	private void MarkPreviewDirty()
	{
		if (!_effHasResult)
		{
			return;
		}
		_effDirty = true;
		UpdatePreviewDeck();
		// 【P1-2】预览页已关闭/已离页时只记脏标记，绝不启动自动预览定时器（不在后台跑编码/起播/出声）。
		if (_effBusy) return;
		if (!IsPreviewOverlayActive)
		{
			try { _autoPreviewTimer?.Stop(); } catch { }
			return;
		}
		try
		{
			if (_autoPreviewTimer == null)
			{
				_autoPreviewTimer = new DispatcherTimer
				{
					Interval = TimeSpan.FromMilliseconds(1300.0)
				};
				_autoPreviewTimer.Tick += delegate(object? _, object __)
				{
					try
					{
						_autoPreviewTimer.Stop();
						if (!IsPreviewOverlayActive)
						{
							AppLogger.Info("[预览] 自动重生成已到点但预览页不可见，跳过");
							return;
						}
						if (CanRunPreview && _effDirty && _effHasResult && EffectVideoCombo?.SelectedItem is VideoItem item)
						{
							PreviewDeckStatus("参数已更新 · 重新生成预览");
							_ = StartEffectPreviewAsync(item, _effStart, _effRealLen, keepOld: true);
						}
					}
					catch (Exception ex)
					{
						QuietWarn("VideoView.xaml.cs#autoPreview", ex);
					}
				};
			}
			_autoPreviewTimer.Stop();
			_autoPreviewTimer.Start();
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#autoPreviewSetup", ex2);
		}
	}

	private static string CleanStatusLabel(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return "";
		}
		string s = text.Trim();
		// 报错中也可能提及批大小或临时盘余量，不能改写成进行中的进度提示。
		if (s.StartsWith("预览失败", StringComparison.Ordinal) || s.StartsWith("失败", StringComparison.Ordinal)) return s;
		s = s.Replace("零落盘内存管线：", "", StringComparison.Ordinal)
			 .Replace("零落盘内存管线", "", StringComparison.Ordinal)
			 .Replace("零落盘", "", StringComparison.Ordinal)
			 .Replace("ffmpeg 拆帧", "正在解析视频帧", StringComparison.Ordinal)
			 .Replace("拆帧[窗口化]", "正在解析视频帧", StringComparison.Ordinal)
			 .Replace("拆帧[并行]", "正在解析视频帧", StringComparison.Ordinal)
			 .Replace("...", "", StringComparison.Ordinal)
			 .Replace("…", "", StringComparison.Ordinal);
		if (s.Contains("批大小", StringComparison.Ordinal) || s.Contains("批按段切", StringComparison.Ordinal) || s.Contains("批按块切", StringComparison.Ordinal) || s.Contains("临时盘余量", StringComparison.Ordinal))
		{
			return "正在准备渲染管线";
		}
		if (s.Contains("层批", StringComparison.Ordinal))
		{
			return "AI 补帧处理中";
		}
		s = s.Trim();
		while (s.StartsWith("·", StringComparison.Ordinal))
		{
			s = s.Substring(1).TrimStart();
		}
		while (s.EndsWith("·", StringComparison.Ordinal))
		{
			s = s.Substring(0, s.Length - 1).TrimEnd();
		}
		return s;
	}

	private void PreviewDeckStatus(string text)
	{
		try
		{
			if (EffectStatusText != null)
			{
				EffectStatusText.Text = CleanStatusLabel(text);
			}
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#355", ex);
		}
	}

	private static void PruneStalePreviewFiles()
	{
		try
		{
			string path = System.IO.Path.Combine(VideoService.PickTempRoot(), "ALHPro", "preview");
			if (!Directory.Exists(path))
			{
				return;
			}
			string[] array = new string[2] { "preview_*", "cmp_*" };
			foreach (string searchPattern in array)
			{
				foreach (string item in Directory.EnumerateFiles(path, searchPattern))
				{
					try
					{
						if (DateTime.Now - File.GetLastWriteTime(item) > TimeSpan.FromHours(2.0))
						{
							File.Delete(item);
						}
					}
					catch (Exception ex)
					{
						QuietWarn("VideoView.xaml.cs#356", ex);
					}
				}
			}
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#357", ex2);
		}
	}

	private void HideBuiltInTransportControls()
	{
		try
		{
			PreviewPlayer.AreTransportControlsEnabled = false;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#358", ex);
		}
		try
		{
			EffectPlayer.AreTransportControlsEnabled = false;
		}
		catch (Exception ex2)
		{
			QuietWarn("VideoView.xaml.cs#359", ex2);
		}
		try
		{
			CmpPlayerTop.AreTransportControlsEnabled = false;
		}
		catch (Exception ex3)
		{
			QuietWarn("VideoView.xaml.cs#360", ex3);
		}
		try
		{
			CmpPlayerBottom.AreTransportControlsEnabled = false;
		}
		catch (Exception ex4)
		{
			QuietWarn("VideoView.xaml.cs#361", ex4);
		}
		try
		{
			PreviewPlayer.TransportControls.Visibility = Visibility.Collapsed;
		}
		catch (Exception ex5)
		{
			QuietWarn("VideoView.xaml.cs#362", ex5);
		}
		try
		{
			EffectPlayer.TransportControls.Visibility = Visibility.Collapsed;
		}
		catch (Exception ex6)
		{
			QuietWarn("VideoView.xaml.cs#363", ex6);
		}
		try
		{
			CmpPlayerTop.TransportControls.Visibility = Visibility.Collapsed;
		}
		catch (Exception ex7)
		{
			QuietWarn("VideoView.xaml.cs#364", ex7);
		}
		try
		{
			CmpPlayerBottom.TransportControls.Visibility = Visibility.Collapsed;
		}
		catch (Exception ex8)
		{
			QuietWarn("VideoView.xaml.cs#365", ex8);
		}
		try
		{
			_previewCtrlTimer?.Stop();
		}
		catch (Exception ex9)
		{
			QuietWarn("VideoView.xaml.cs#366", ex9);
		}
	}

	private void PreviewPlayerHost_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		HideBuiltInTransportControls();
		ShowCompareBarTemporarily();
	}

	private void PreviewPlayerHost_PointerExited(object sender, PointerRoutedEventArgs e)
	{
		HideBuiltInTransportControls();
	}

	private void TrimTimeline_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		BuildTrimTicks();
		UpdateTrimUI();
	}

	private double TrimX(double t)
	{
		double num = TrimTimeline.ActualWidth - 12.0;
		if (num <= 4.0 || _duration <= 0.1)
		{
			return 6.0;
		}
		return 6.0 + Math.Clamp(t, 0.0, _duration) / _duration * num;
	}

	private double TrimTimeAt(double x)
	{
		double num = TrimTimeline.ActualWidth - 12.0;
		if (num <= 4.0 || _duration <= 0.1)
		{
			return 0.0;
		}
		return Math.Clamp((x - 6.0) / num * _duration, 0.0, _duration);
	}

	private void TrimTimeline_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		if (TrimTimeline == null || _duration <= 0.1)
		{
			return;
		}
		try
		{
			double x = e.GetCurrentPoint(TrimTimeline).Position.X;
			_trimDrag = ((Math.Abs(x - TrimX(_trimStart)) <= Math.Abs(x - TrimX(_trimEnd))) ? 1 : 2);
			TrimTimeline.CapturePointer(e.Pointer);
			TrimTimeline.Focus(FocusState.Pointer);
			UpdateTrimFromPointer(e);
			e.Handled = true;
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#367", ex);
		}
	}

	private void TrimTimeline_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (_trimDrag != 0)
		{
			UpdateTrimFromPointer(e);
			e.Handled = true;
		}
	}

	private void TrimTimeline_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (_trimDrag == 1)
		{
			SeekSourceTo(_trimStart, force: true);
		}
		else if (_trimDrag == 2)
		{
			SeekSourceTo(Math.Max(0.0, _trimEnd - 0.05), force: true);
		}
		_trimDrag = 0;
		try
		{
			TrimTimeline?.ReleasePointerCapture(e.Pointer);
		}
		catch (Exception ex)
		{
			QuietWarn("VideoView.xaml.cs#368", ex);
		}
	}

	private void UpdateTrimFromPointer(PointerRoutedEventArgs e)
	{
		if (!(_duration <= 0.1))
		{
			double val = TrimTimeAt(e.GetCurrentPoint(TrimTimeline).Position.X);
			if (_trimDrag == 1)
			{
				_trimStart = Math.Min(val, Math.Max(0.0, _trimEnd - 0.1));
				SeekSourceTo(_trimStart, force: false);
			}
			else if (_trimDrag == 2)
			{
				_trimEnd = Math.Max(val, Math.Min(_duration, _trimStart + 0.1));
				SeekSourceTo(Math.Max(_trimStart, _trimEnd - 0.05), force: false);
			}
			UpdateTrimUI();
		}
	}

	private void UpdateTrimUI()
	{
		if (TrimTimeline == null)
		{
			return;
		}
		if (_duration <= 0.1 || TrimTimeline.ActualWidth <= 4.0)
		{
			if (TrimInfo != null && _duration <= 0.1)
			{
				TrimInfo.Text = "加载时长...";
			}
			return;
		}
		double num = TrimX(_trimStart);
		double num2 = TrimX(_trimEnd);
		TrimStartThumb.Margin = new Thickness(num - 8.0, 15.0, 0.0, 0.0);
		TrimEndThumb.Margin = new Thickness(num2 - 8.0, 15.0, 0.0, 0.0);
		TrimRange.Margin = new Thickness(num, 20.0, 0.0, 0.0);
		TrimRange.Width = Math.Max(0.0, num2 - num);
		bool flag = _trimStart > 0.1 || _trimEnd < _duration - 0.1;
		TrimInfo.Text = (flag ? $"保留 {FormatTime(_trimStart)} ~ {FormatTime(_trimEnd)}，共 {_trimEnd - _trimStart:0.#} 秒 · 总长 {FormatTime(_duration)}" : ("未裁剪 · 总长 " + FormatTime(_duration) + " · 整段保留"));
	}

	private void BuildTrimTicks()
	{
		if (!(TrimTimeline == null) && !(TrimTicks == null))
		{
			BuildTicksInto(TrimTicks, TrimTimeline.ActualWidth, (_duration > 0.1) ? _duration : 30.0);
		}
	}

	private void ClearTrim_Click(object sender, RoutedEventArgs e)
	{
		_trimStart = 0.0;
		_trimEnd = _duration;
		UpdateTrimUI();
		SeekSourceTo(0.0, force: true);
	}

	private void ToggleDup_Click(object sender, RoutedEventArgs e)
	{
		_dupOpen = !_dupOpen;
		ApplyDeckVisibility();
	}

	private void ApplyTrim_Click(object sender, RoutedEventArgs e)
	{
		if (_previewItem != null && !(_duration <= 0.0))
		{
			if (_trimStart <= 0.1 && _trimEnd >= _duration - 0.1)
			{
				_previewItem.TrimStart = 0.0;
				_previewItem.TrimEnd = 0.0;
				Log("已清除裁剪:" + _previewItem.Name);
				return;
			}
			_previewItem.TrimStart = _trimStart;
			_previewItem.TrimEnd = _trimEnd;
			Log($"已应用裁剪 {FormatTime(_trimStart)} ~ {FormatTime(_trimEnd)} → {_previewItem.Name}");
			SeekSourceTo(_trimStart, force: true);
		}
	}
    private async Task ShowMsgAsync(string title, string msg)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = msg, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
            CloseButtonText = "关闭",
            XamlRoot = this.XamlRoot,
        };
        await ALHPro.SafeDialog.ShowAsync(dlg, "提示");
    }

    public static string FormatTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    // ---------- 选择 ----------
    private async void PickVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        // 【2026-12-01 全面自检】选择器/入列都可能抛,async void 里没人接就是退进程。
        try
        {
            var picker = new FileOpenPicker();
            foreach (var ext in VideoDropExts) picker.FileTypeFilter.Add(ext);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var files = await picker.PickMultipleFilesAsync();
            if (files != null && files.Count > 0)
                await AddVideosAsync(files.Select(f => f.Path).ToArray());
        }
        catch (Exception ex)
        {
            Log($"添加视频失败:{ex.GetType().Name} {ex.Message}");
            ShowDropHint("这次添加没成功:" + ex.Message.Split('\n')[0]);
        }
    }

    private async void BrowseOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                OutFileBox.Text = folder.Path;
                _customOutDir = folder.Path;
                SaveSettings();
            }
        }
        catch (Exception ex)
        {
            Log($"选择输出文件夹失败:{ex.GetType().Name} {ex.Message}");
        }
    }

    // 手动编辑输出目录也生效(留空=源视频目录)
    private void OutFileBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        var t = OutFileBox.Text.Trim();
        _customOutDir = t.Length > 0 ? t : null;
        ScheduleSave();
    }

    // 【2026-11-12】拖入诊断:用户反馈"拖不进去、只有一个叉叉"。叉叉是 Windows 自己画的"不接受"
    // 光标,可能来自三种完全不同的原因:①本程序被提权(UIPI 直接把拖放掐掉,连事件都进不来);
    // ②拖来的不是文件(浏览器/聊天软件给的是 URL 或文本);③文件后缀不在支持表里。
    // 三种要么只能改环境、要么该换个入口,所以每次拖入都把格式与权限记进日志,并且当场把原因写到界面上。
    private static readonly string[] VideoDropExts =
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi",
        ".m4v", ".ts", ".m2ts", ".flv", ".wmv", ".mpg", ".mpeg",
    };

    private bool _dragEnterLogged;

    private void DropBorder_DragEnter(object sender, DragEventArgs e)
    {
        _dragEnterLogged = false;
    }

    private void DropBorder_DragOver(object sender, DragEventArgs e)
    {
        bool hasItems = e.DataView.Contains(StandardDataFormats.StorageItems);
        e.AcceptedOperation = hasItems ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (!_dragEnterLogged)
        {
            _dragEnterLogged = true;
            string fmts;
            try { fmts = string.Join(",", e.DataView.AvailableFormats); } catch { fmts = "(读不出格式)"; }
            Log($"拖入:数据格式=[{fmts}] · 有无文件列表={hasItems} · 本程序完整性=" +
                (App.IsRunningElevated ? "高(提权)" : "中(普通)"));
        }
    }

    private void DropBorder_DragLeave(object sender, DragEventArgs e)
    {
        _dragEnterLogged = false;
    }

    private async void DropBorder_Drop(object sender, DragEventArgs e)
    {
        // 关键:标记事件已处理,阻止冒泡到外层容器重复触发(否则拖入一次会添加两次)
        e.Handled = true;
        // 【2026-12-01 全面自检】整个方法包一层:async void 里没有 catch,任何一条
        // 读不出来的文件(压缩包内、网盘在线、被占用)都会把异常抛到进程级别 → 直接退出。
        // 拖放是最高频操作,一条坏文件就够,所以必须有兜底。
        try
        {
        string formats;
        try { formats = string.Join(",", e.DataView.AvailableFormats); } catch { formats = "(读不出格式)"; }
        bool hasItems = e.DataView.Contains(StandardDataFormats.StorageItems);
        Log($"放下:数据格式=[{formats}] · 有无文件列表={hasItems}");
        if (hasItems)
        {
            // 注意:必须 await(不能 .Result)——UI 线程同步等待会死锁,表现为"拖不进去"
            var items = await e.DataView.GetStorageItemsAsync();
            // 【2026-11-12 用户要求:只要拖放就能进】不再按后缀拦截 —— 文件一律收下,
            // 能不能处理交给后续探测去判断并给出具体原因;别让用户卡在"格式不支持"这一步。
            // 【2026-11-15 用户:SVFI 拖什么都能进,我们不行】文件夹也要收 —— 递归摊开取里面的视频,
            // 以前这一支直接回「请拖文件」,而人拖素材最常见的就是拖整个文件夹。
            var raw = items.Select(i => i.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            var files = AlhPro.DroppedPaths.Expand(raw, images: false);
            Log($"拖入:{items.Count} 项 → 摊出 {files.Length} 个视频");
            if (files.Length > 0)
            {
                await AddVideosAsync(files);
            }
            else
            {
                var names = items.Select(i => i.Name).Take(3).ToArray();
                string what = names.Length > 0 ? string.Join("、", names) : "未命名";
                string why = items.Count == 0
                    ? "拖进来的东西里没有文件"
                    : $"拖进来的文件夹里没找到视频({what});支持 mp4 / mkv / mov / webm / avi / m4v / ts / flv / wmv / mpg,子文件夹会一起找";
                Log($"拖入被拒:{why}");
                ShowDropHint(why);
            }
        }
        else
        {
            // 典型:从浏览器/聊天软件直接拖图片或链接,拿到的是文本/URL 而不是文件
            Log("拖入被拒:这次拖拽里没有文件列表(浏览器、聊天软件常这样给数据)");
            ShowDropHint("拖进来的不是文件(可能来自浏览器或聊天软件)。请先存到本地,或点上面的「添加视频」。");
        }
        }
        catch (Exception ex)
        {
            Log($"拖入失败(已忽略,不影响列表里已有视频):{ex.GetType().Name} {ex.Message}");
            ShowDropHint("读取拖进来的文件失败。若文件还在压缩包里、或在网盘上没下载完,先存到本地再拖;也可以点上面的「添加视频」。");
        }
    }

    /// <summary>【2026-11-12】窗口级拖放入口:拖到页面任意位置(侧栏、空白)都由 MainPage 转进来。</summary>
    public Task AcceptDroppedFilesAsync(string[] paths) => AddVideosAsync(paths);

    /// <summary>把"拖不进来"的原因写到用户看得见的地方(状态行),别只写日志——日志框默认是收起的。</summary>
    private void ShowDropHint(string text)
    {
        try { VideoStatus.Text = text; } catch { }
    }

    // ---------- 任务摘要(顶部一行:已处理几个 / 剩余几个) ----------
    private int _taskDoneCount = 0, _taskTotalCount = 0;
    private string _taskCurrentMsg = "";

    // 初始化任务摘要(总视频数)
    private void InitTaskStages(bool up, bool interp, bool dedupOn, bool sceneOn)
    {
        _taskDoneCount = 0;
        _taskCurrentMsg = "";
    }

    // 更新顶部摘要:已处理 N 个 / 剩余 M 个 + 当前视频内部进度消息
    private void UpdateTaskPanel(string msg, bool finished = false)
    {
        _taskCurrentMsg = msg;
        if (finished)
        {
            _taskDoneCount++;
            TaskSummary.Text = $"✓ 已完成 {_taskDoneCount} 个视频" +
                (_taskTotalCount > _taskDoneCount ? $" · 剩余 {_taskTotalCount - _taskDoneCount} 个" : "") +
                " · " + msg;
        }
        else if (_taskTotalCount > 0)
        {
            TaskSummary.Text = $"已处理 {_taskDoneCount} 个视频 · 剩余 {_taskTotalCount - _taskDoneCount} 个 · {msg}";
        }
        else
        {
            TaskSummary.Text = msg;
        }
    }

    // ---------- 处理 ----------
    /// <summary>一次视频处理任务的不可变参数快照：点击开始后同步一次性采集，后续校验、预检、命名、日志与处理全程消费同一份。</summary>
    private sealed record VideoRunSnapshot
    {
        public bool OnlySelected { get; init; }
        public bool Up { get; init; }
        public bool Interp { get; init; }
        public bool DedupOn { get; init; }
        public int EngineIdx { get; init; }
        public string Engine { get; init; } = "realesrgan";
        public string Model { get; init; } = "realesr-animevideov3";
        public bool IsRealEsrgan => Engine == "realesrgan";
        public bool IsRealCugan => Engine == AlhPro.Core.RealCugan.EngineName;
        public int ScaleIdx { get; init; }
        public int Scale { get; init; }
        public bool UseOneX { get; init; }
        public bool UpscaleShrink1x { get; init; }
        public double Shrink1xScale { get; init; }
        public bool UseListFps { get; init; }
        public int FpsMode { get; init; }
        public double FpsOffset { get; init; }
        public double? SingleInputFps { get; init; }
        public VideoItem? SingleInputOwner { get; init; }
        public string InterpModel { get; init; } = "";
        public bool IsV4Model { get; init; }
        public int InterpScaleIdx { get; init; }
        public int InterpScale { get; init; }
        public bool IsTargetFpsMode { get; init; }
        public double? TargetFps { get; init; }
        public int DedupModel { get; init; }
        public int DedupAnimeIdx { get; init; }
        public int DedupAlgo { get; init; }
        public double AnimeHoldN { get; init; }
        public double ContentFps { get; init; }
        public int DedupHi { get; init; }
        public int DedupLo { get; init; }
        public double DedupFrac { get; init; }
        public double DedupSadThr { get; init; }
        public double DedupSsimThr { get; init; }
        public double DedupThreshold { get; init; }
        public int DedupSmartMode { get; init; }
        public bool ManualProtectSmallMotion { get; init; }
        public bool PhaseAlign { get; init; }
        public bool SceneOn { get; init; }
        public double SceneThreshold { get; init; }
        public AlhPro.Core.SceneCutOptions? SceneCut { get; init; }
        public bool VideoDenoiseOn { get; init; }
        public int VideoDenoise { get; init; }
        public int DenoiseKind { get; init; }
        public int QualityUiIdx { get; init; }
        public int QualityStored { get; init; }
        public int FormatIdx { get; init; }
        public string OutExt { get; init; } = ".mp4";
        public int CodecIdx { get; init; }
        public int CodecPref { get; init; }
        public bool Mute { get; init; }
        public bool FastMode { get; init; }
        public MotionBlurSettings Blur { get; init; }
        public bool PostAdjustEnabled { get; init; }
        public int PostSharpen { get; init; }
        public int PostClarity { get; init; }
        public int PostUsm { get; init; }
        public int PostDetail { get; init; }
        public int PostEdge { get; init; }
        public string? CustomOutDir { get; init; }
        public int RequestedGpu { get; init; }
        public bool WantGpuEnum => RequestedGpu >= 0;
        public bool Anime4k1x { get; init; }
        public bool PostFx => PostSharpen + PostClarity + PostUsm + PostDetail + PostEdge > 0;
        public double EngineScale => UpscaleShrink1x ? Shrink1xScale : Scale;
        public double? BlurOutputScale => Up && UpscaleShrink1x ? 1.0 : null;

        public string PerfConfig => PerfMemory.Fingerprint(Engine, EngineScale, 1920, 1080, InterpScale,
            DedupOn, VideoDenoise, PostFx, Up, Interp, TargetFps, blur: Blur, blurOutputScale: BlurOutputScale);

        public bool ExpectStream(int w, int h, int gpuId, bool fastMode, bool backupApproved)
        {
            bool upscaleRuns = MotionBlurRouting.RunsUpscaler(Up, Scale, UpscaleShrink1x);
            var (outW, outH) = VideoEncodeGuard.PlanOutputSize(w, h, Scale, upscaleRuns);
            return VideoService.PlanMemoryRoute(w, h, outW, outH, upscaleRuns, UpscaleShrink1x, EngineScale,
                Anime4k1x, Interp, Blur, gpuId, fastMode, backupApproved, Engine, Model,
                DedupOn ? DedupModel : 0, DedupAlgo, ContentFps).Eligible;
        }
    }

    private VideoRunSnapshot CaptureRunSnapshot(bool onlySelected, bool isPreview)
    {
        static string SelModelTag(ComboBox? cb, string fallback)
        {
            var tag = (cb?.SelectedItem as ComboBoxItem)?.Tag as string;
            return !string.IsNullOrEmpty(tag) ? tag : fallback;
        }

        bool up = UpscaleToggle.IsChecked == true;
        bool interp = InterpToggle.IsChecked == true;
        bool dedupOn = DedupCheck.IsChecked == true;
        int engineIdx = VideoEngineRadios.SelectedIndex;
        var (engine, rawModel) = engineIdx switch
        {
            AlhPro.Core.EngineChoice.UiRealCugan => (AlhPro.Core.RealCugan.EngineName,
                SelModelTag(VideoRealcuganModelCombo, AlhPro.Core.RealCugan.DefaultTag)),
            _ => ("realesrgan", SelModelTag(VideoEsrganModelCombo, "realesr-animevideov3")),
        };
        string model = rawModel == AlhPro.Core.Upscale1x.RealTag ? AlhPro.Core.Upscale1x.RealEngineModel : rawModel;
        int scaleIdx = VideoScaleRadios.SelectedIndex;
        bool useOneX = scaleIdx == 0;
        int scale = scaleIdx switch { 1 => 2, 2 => 3, 3 => 4, _ => 1 };
        bool upscaleShrink1x = up && useOneX;
        double shrink1xScale = upscaleShrink1x ? AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale(engine, model) : scale;

        bool useListFps = _videos.Count > 1;
        int fpsMode = interp ? FpsModeRadios.SelectedIndex : 0;
        double fpsOffset = useListFps && fpsMode == 1 ? FpsOffsetSlider.Value : 0.0;
        double? singleInputFps = null;
        if (interp && !useListFps)
        {
            string rawInFps = _inputFpsOwner?.FpsProbe ?? InputFpsBox.Text;
            if (AlhPro.Core.FfprobeFps.TryParsePositiveFinite(rawInFps, out var parsedInFps))
                singleInputFps = parsedInFps;
        }

        bool isV4Model = IsV4ModelSelected();
        int interpScaleIdx = CurrentScaleIndex();
        int interpScale = AlhPro.Core.InterpScaleMap.Multiplier(interpScaleIdx);
        bool targetMode = IsTargetFpsMode();
        double? targetFps = interp && targetMode ? SelectedTargetFps() : null;

        int dedupModel = DedupModelCombo.SelectedIndex + 1;
        int dedupAnimeIdx = DedupAnimeCombo.SelectedIndex;
        int dedupAlgo = _algoUiToCore[Math.Clamp(DedupAlgoCombo.SelectedIndex, 0, 3)];
        double animeHoldN = dedupModel == 2
            ? dedupAnimeIdx switch { 0 => 2, 1 => 3, 2 => 2.5, 3 => 1.6, _ => 4 }
            : 0;
        double contentFps = dedupModel == 3 && dedupAlgo == 3 ? ReadContentFps() : 0;
        bool phaseAlign = dedupModel == 2
            ? DedupPhaseAlignAnimeCheck.IsChecked == true
            : DedupPhaseAlignManualCheck.IsChecked == true;

        bool sceneOn = SceneCheck.IsChecked == true;
        double sceneThr = AlhPro.Core.SceneThresholdMap.Snap(SceneSlider.Value);
        AlhPro.Core.SceneCutOptions? sceneCut = sceneOn && interp
            ? new AlhPro.Core.SceneCutOptions(sceneThr)
            : null;

        bool videoDenoiseOn = DenoiseToggle.IsChecked == true;
        int videoDenoise = videoDenoiseOn ? AlhPro.Core.DenoiseStrengthOrder.ToPipeline(DenoiseStrengthIndex()) : 0;
        int denoiseKind = DenoiseKindCombo?.SelectedIndex ?? 0;

        int qualityUiIdx = QualityCombo.SelectedIndex;
        if (AlhPro.Core.VideoQualityPolicy.IsProUiIndex(qualityUiIdx))
        {
            qualityUiIdx = AlhPro.Core.VideoQualityPolicy.DefaultUiIndex;
            _suppressEvents = true;
            try { QualityCombo.SelectedIndex = qualityUiIdx; }
            finally { _suppressEvents = false; }
            if (BitrateRow != null) BitrateRow.Visibility = Visibility.Collapsed;
            if (BitrateBox != null) BitrateBox.Text = "";
        }
        int qualityStored = AlhPro.Core.VideoQualityPolicy.NormalizeStored(
            AlhPro.Core.VideoQualityPolicy.UiIndexToStored(qualityUiIdx));

        int formatIdx = FormatCombo.SelectedIndex;
        int codecIdx = CodecCombo.SelectedIndex;
        bool postAdjustEnabled = PostAdjustToggle?.IsChecked == true;

        return new VideoRunSnapshot
        {
            OnlySelected = !isPreview && onlySelected,
            Up = up,
            Interp = interp,
            DedupOn = dedupOn,
            EngineIdx = engineIdx,
            Engine = engine,
            Model = model,
            ScaleIdx = scaleIdx,
            Scale = scale,
            UseOneX = useOneX,
            UpscaleShrink1x = upscaleShrink1x,
            Shrink1xScale = shrink1xScale,
            UseListFps = useListFps,
            FpsMode = fpsMode,
            FpsOffset = fpsOffset,
            SingleInputFps = singleInputFps,
            SingleInputOwner = _inputFpsOwner,
            InterpModel = SelectedInterpModel,
            IsV4Model = isV4Model,
            InterpScaleIdx = interpScaleIdx,
            InterpScale = interpScale,
            IsTargetFpsMode = targetMode,
            TargetFps = targetFps,
            DedupModel = dedupModel,
            DedupAnimeIdx = dedupAnimeIdx,
            DedupAlgo = dedupAlgo,
            AnimeHoldN = animeHoldN,
            ContentFps = contentFps,
            DedupHi = (int)DedupHiSlider.Value,
            DedupLo = (int)DedupLoSlider.Value,
            DedupFrac = DedupFracSlider.Value,
            DedupSadThr = DedupSadSlider.Value,
            DedupSsimThr = DedupSsimSlider.Value,
            DedupThreshold = DedupSceneSlider.Value,
            DedupSmartMode = DedupSmartCombo.SelectedIndex,
            ManualProtectSmallMotion = ManualProtectSmallMotionCheck.IsChecked == true,
            PhaseAlign = phaseAlign,
            SceneOn = sceneOn,
            SceneThreshold = sceneThr,
            SceneCut = sceneCut,
            VideoDenoiseOn = videoDenoiseOn,
            VideoDenoise = videoDenoise,
            DenoiseKind = denoiseKind,
            QualityUiIdx = qualityUiIdx,
            QualityStored = qualityStored,
            FormatIdx = formatIdx,
            OutExt = formatIdx == 1 ? ".mkv" : ".mp4",
            CodecIdx = codecIdx,
            CodecPref = codecIdx == 1 ? 2 : 0,
            Mute = MuteCheck.IsChecked == true,
            FastMode = FastModeCheck.IsChecked == true,
            Blur = SelectedBlur,
            PostAdjustEnabled = postAdjustEnabled,
            PostSharpen = postAdjustEnabled ? (int)SharpenSlider.Value : 0,
            PostClarity = postAdjustEnabled ? (int)ClaritySlider.Value : 0,
            PostUsm = postAdjustEnabled ? (int)UsmSlider.Value : 0,
            PostDetail = postAdjustEnabled ? (int)DetailSlider.Value : 0,
            PostEdge = postAdjustEnabled ? (int)PostEdgeSlider.Value : 0,
            CustomOutDir = _customOutDir,
            RequestedGpu = AppSettings.GpuIndex,
        };
    }

    private static double EstimateTrimmedDuration(VideoItem item, double duration)
    {
        double start = item.TrimStart > 0.02 ? item.TrimStart : 0;
        double end = item.TrimEnd > 0.02 && item.TrimEnd < duration - 0.02 ? item.TrimEnd : duration;
        return Math.Max(0, end - start);
    }

    /// <summary>「开始处理」前的诊断卡片:扫描输入视频,估算【预计占用临时盘】与【预计耗时】,
    /// 命中硬风险(会爆盘 / 高倍率补帧+资源紧 / 弱设备走CPU)才弹卡片给出建议。用户点「取消/改参数」则不启动(返回 false)。
    /// 复用 VideoService.Probe* 与 EstimateProcessSeconds,占盘公式与 C3 临时盘预检一致。</summary>
    private async Task<bool> ShowPreflightDiagAsync(VideoItem[] items, CancellationToken ct, VideoRunSnapshot snap, Action? onEnableCompat = null)
    {
        try
        {
            bool interpOn = snap.Interp, upOn = snap.Up, dedupOn = snap.DedupOn;
            int interpScale = snap.InterpScale;
            bool highRate = interpScale >= 4;   // 4x 及以上
            bool fastModeNow = snap.FastMode;
            double? targetFpsNow = snap.TargetFps;
            int gpuId = EngineService.ResolveEngineGpu(snap.RequestedGpu);
            string perfConfig = snap.PerfConfig;
            bool preferMemory = true;
            double totalSec = 0, peakNeedGB = 0;
            // 【2026-11-25 用户反馈「多个视频就提示过 100G」】占盘口径 = **峰值**,不是总和:
            // 多个视频是**一个一个跑**,每片跑完 `VideoService` 的 finally 立刻删掉临时帧,
            // 同一时刻盘上只有一片。原来是把每片的占用累加进一个总量,于是把 2 个视频报成 2 倍、
            // 5 个报成 5 倍 —— 数字吓人,而且会把「开始前诊断」的爆盘警告误触发。
            var perVideoNeedGB = new System.Collections.Generic.List<double>();
            int peakW = 0, peakH = 0;      // 最占地方那一片的尺寸/帧数(给「放不下时怎么办」算路线用)
            double maxOneNeedGB = 0;       // 下面循环里的"目前最大那一片"(只用来记元数据)
            long peakBaseFrames = 0;
            double peakUpMult = 1.0;
            // ===== 超 4K 判定所需的 UI 值,必须在 UI 线程先读成局部量 =====
            // XAML 对象有线程亲和:后台线程读控件会抛 RPC_E_WRONG_THREAD(0x8001010E)。
            // 历史上这里正是在下面 Task.Run 的 lambda 内读 VideoScaleRadios.SelectedIndex /
            // 自定义分辨率移除后,这里不再有宽高输入框要读(异常被 lambda 里的 catch{} 逐个吞掉的历史教训保留):
            // 于是超分开启时整段扫描静默失效:超 4K 名单恒空(弹窗从未真正生效过)、
            // totalSec/totalNeedGB 恒 0(爆盘预检永不触发,诊断框还显示"约 0 分钟/约 0 GB"的假数字)。
            // 所以这里先取快照,lambda 内只许用这些局部量,不许再碰任何控件。
            // 【2026-09-25】自定义分辨率移除后,输出尺寸只剩"源×倍率 / 1x 缩回"两种,不再需要宽高快照。
            // 超 4K 名单(形如 "名字(3840×4320)"):只装确实超 4K 的项,供下方确认弹窗列出
            var over4k = new System.Collections.Generic.List<string>();
            // 后台扫描每个视频(不卡 UI)
            await Task.Run(async () =>
            {
                foreach (var it in items)
                {
                    try
                    {
                        double dur = await VideoService.ProbeDurationSeconds(it.Path, ct).ConfigureAwait(false);
                        var (w, h) = await VideoService.ProbeSizeAsync(it.Path, ct).ConfigureAwait(false);
                        // 输出尺寸口径与内联红字(RefreshVideoOutSpec)完全一致:超分开启且非 1x 缩回 → 源×倍率;
                        // 1x 缩回 → 源尺寸(补帧只改帧率,不影响尺寸)。
                        int outW = w, outH = h;
                        if (upOn && !snap.UpscaleShrink1x)
                        {
                            outW = w * snap.Scale;
                            outH = h * snap.Scale;
                        }
                        bool expectStream = snap.ExpectStream(w, h, gpuId, fastModeNow, backupApproved: false);
                        preferMemory &= expectStream;
                        // 按【总像素】判定(3840×2160≈829 万),不按单边 —— 否则 10×33333 这类极端宽高比会误报。
                        // 尺寸探测与时长无关,所以这条判定放在"时长未知就跳过"之前:内联红字同样只看尺寸,
                        // 时长探不出来的视频也超 4K,漏掉它两处提示就不一致了。
                        if (outW > 0 && outH > 0 && (double)outW * outH > 3840.0 * 2160.0)
                            over4k.Add($"{it.Name}({outW}×{outH})");
                        if (dur <= 0) continue;   // 时长未知:下面两项估算(耗时/占盘)都依赖时长
                        dur = EstimateTrimmedDuration(it, dur);
                        double fps = 30;
                        try { if (double.TryParse(VideoService.ProbeFps(it.Path, ct), NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pf) && pf > 0) fps = pf; } catch { }
                        // 【H · 2026-09-13 / 2026-09-16 清理】阶段顺序不再由界面自己算,ETA 也不接受顺序形参:
                        // 真正生效的顺序由 AlhPro.Core.PipelineOrderPlan.Decide(...) 在处理途中判定,
                        // ETA 按旧顺序(回退值)估 —— 界面既无从传错、也无法另写一份判据。
                        string perfKey = VideoBatchTiming.HistoryKey(perfConfig, expectStream);
                        totalSec += VideoService.EstimateProcessSeconds(dur, fps, w, h,
                            upOn, snap.EngineScale, snap.Engine, interpOn, interpScale, dedupOn,
                            snap.VideoDenoise, snap.PostFx, SafeRender.FreeRamGB, historyKey: perfKey,
                            blur: snap.Blur, blurOutputScale: snap.BlurOutputScale, blurTargetFps: targetFpsNow);
                        // 占盘:直接调处理端守门用的**同一个**函数(唯一口径)。
                        // 以前这里手写第二份公式(漏了补帧直出 JPG 的 3.1 倍、也漏了每批并存帧),
                        // 两个数字必然对不上 —— 界面说「装得下」、处理端却拒绝,或反过来。
                        double outMult = upOn ? snap.EngineScale : 1.0;
                        long baseFrames = (long)Math.Ceiling(Math.Max(1.0, dur * fps));
                        // 【2026-11-27 审查发现】这里以前把 batchFrames 传 0,漏了「一批里同时占盘的两侧」;
                        // 而处理端守门用的是真实批大小(VideoService.cs 的 perfBatchFrames,上限 700 帧)。
                        // 于是界面少算 1~2GB:显示「✓放得下」,点开始立刻被守门拒绝(「临时磁盘空间不足」)。
                        // 现在用处理端同一个批计划函数算批大小,口径对齐。
                        int batchFrames = 0;
                        try
                        {
                            long postFrames = interpOn ? baseFrames * Math.Max(1, interpScale) : baseFrames;
                            int srcFramesClamp = (int)Math.Clamp(baseFrames, 1, 5_000_000);
                            int postFramesClamp = (int)Math.Clamp(postFrames, 1, 5_000_000);
                            batchFrames = SafeRender.GetVideoBatchPlan(
                                srcFramesClamp, postFramesClamp, fastModeNow, diskTight: false,
                                w, h, outW, outH).BatchSize;
                        }
                        catch { batchFrames = 0; }
                        double oneNeedGB = AlhPro.Core.TempSpaceEstimate.NeedGigabytesFor(
                            w, h, baseFrames, interpOn, interpScale, outMult, batchFrames);
                        perVideoNeedGB.Add(oneNeedGB);
                        if (oneNeedGB >= maxOneNeedGB)
                        {
                            maxOneNeedGB = oneNeedGB;
                            peakW = w; peakH = h; peakBaseFrames = baseFrames; peakUpMult = outMult;
                        }
                    }
                    catch { }
                }
            }).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            // 峰值只认 Core 的这一个函数(逐片占用、跑完即清 ⇒ 取最大,不相加)。
            peakNeedGB = AlhPro.Core.TempSpaceEstimate.TaskPeakGigabytes(perVideoNeedGB);

            // ===== 超 4K 确认弹窗(用户要求加回:超 4K 必须让用户主动确认才继续) =====
            // 只对确实超 4K 的项弹;一个都没有就完全不弹(不为了"保险"每次都打断用户)。
            // 该弹窗此前从未真正生效过:判定依赖的 outW/outH 算在跨线程的 Task.Run 里读 XAML 控件,
            // 抛 0x8001010E 被 catch{} 吞掉 → 名单恒空。现在判定已挪到 UI 线程取快照(见本方法开头),
            // 才真正有防线。它与内联红字(RefreshVideoOutSpec)同口径,一个在开始前拦、一个常驻提示。
            if (over4k.Count > 0)
            {
                var dlg4k = new ContentDialog
                {
                    Title = "⚠ 输出规格超过 4K",
                    Content = new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "以下视频的输出分辨率超过 4K(按总像素 >3840×2160 判定):\n\n　"
                                    + string.Join("\n　", over4k)
                                    + "\n\n超 4K 会占用极大量显存/临时磁盘、处理非常慢,甚至中途失败。是否仍要继续?",
                                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                            },
                            new TextBlock { Text = "也可先降低超分倍率,或改用 1x 修复再试。", FontSize = 11, Opacity = 0.6, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
                        },
                    },
                    PrimaryButtonText = "仍要继续",
                    CloseButtonText = "取消",
                    DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,   // 必填:缺它 ShowAsync 直接抛异常(弹窗根本出不来)
                    // 按钮配色(用户指定):「仍要继续」红底白字 /「取消」蓝底白字
                    PrimaryButtonStyle = ButtonStyle(Windows.UI.Color.FromArgb(255, 217, 48, 48), Windows.UI.Color.FromArgb(255, 255, 255, 255)),
                    CloseButtonStyle = ButtonStyle(Windows.UI.Color.FromArgb(255, 0, 103, 192), Windows.UI.Color.FromArgb(255, 255, 255, 255)),
                };
                // 【2026-10-16】必须用 TryShowAsync:旧写法把"没弹出来"返回的 None 当成"用户点了取消",
                // 于是偶尔一次对话框冲突会**静默中止整批任务**并写一行"用户选择取消"的假日志。
                // 弹不出来只是提示没送达,不是用户的决定 ⇒ 按"仍要继续"处理,并如实写日志。
                var (shown4k, r4k) = await ALHPro.SafeDialog.TryShowAsync(dlg4k, "4K 提醒");
                if (!shown4k)
                {
                    Log("⚠ 输出超 4K,但确认框没能弹出来(多半有别的对话框开着) ⇒ 按「仍要继续」继续处理;"
                        + "想先降分辨率请点「停止处理」:" + string.Join(" / ", over4k));
                }
                else if (r4k != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
                {
                    Log("⚠ 检测到输出超 4K,用户选择「取消」,已停止处理。");
                    return false;
                }
                else
                {
                    Log($"⚠ 输出超 4K,用户选择「仍要继续」:{string.Join(" / ", over4k)}");
                }
            }

            // ===== 【第 3 项】DirectML 不可用 → 超分将落到 CPU:开始前就给出【量级】并醒目提示 =====
            // 用户要求:①内联醒目提示为主(不弹窗);②给具体预估;③只在预计超阈值(30 分钟)时才多一次确认;
            // ④必须在开始处理【前】算出来 —— 这里正是既有的"处理前诊断"处,与 4K 确认同一个时机。
            // 现状问题:原代码只有一行日志 +"速度会变得特别慢",没有任何量级,用户跑起来才发现 8 秒/帧。
            // 【先确保探测有结论】幂等;MainPage 已探过立即返回。不做这一步的话,在"启动自检跳过了探测"的
            // 机器上 DmlProbeCompleted 会是 false,判定退化为"不提示",第 3 项在这类机器上等于没做。
            try { await ALHPro.EsrganOnnxService.EnsureDmlProbeAsync().ConfigureAwait(true); } catch { }
            if (UpscaleWillFallbackToCpu())
            {
                string cpuEngine = SelectedEngineName;   // 【2026-09-24】三选一(唯一来源)
                var (perFrameBase, perFrameSrc, _) = CpuPerFrameBase();
                long cpuFrames = 0;
                double cpuMinutes = 0, cpuPerFrameMax = 0;
                int cpuW = 0, cpuH = 0;
                foreach (var it in items)
                {
                    try
                    {
                        double d = await VideoService.ProbeDurationSeconds(it.Path, ct);
                        var (w, h) = await VideoService.ProbeSizeAsync(it.Path, ct);
                        double fps = 30;
                        try
                        {
                            if (double.TryParse(await Task.Run(() => VideoService.ProbeFps(it.Path, ct)), NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out var pf) && pf > 0)
                                fps = pf;
                        }
                        catch { }
                        if (d <= 0 || w <= 0 || h <= 0) continue;
                        long fr = (long)Math.Ceiling(d * fps);
                        if (fr <= 0) continue;
                        // 秒/帧 = max(经验库同配置实测, 保守常数) × 面积;帧数 = 时长 × 源帧率(补帧在超分【之后】,不放大超分帧数)
                        double sec = ALHPro.EsrganOnnxService.EstimateCpuUpscaleSeconds(fr, w, h, perFrameBase, out var per);
                        cpuFrames += fr;
                        cpuMinutes += sec / 60.0;
                        cpuPerFrameMax = Math.Max(cpuPerFrameMax, per);
                        if (w * h > cpuW * cpuH) { cpuW = w; cpuH = h; }
                    }
                    catch { }
                }
                string detail = cpuFrames > 0
                    ? $"约 {cpuPerFrameMax:0.#} 秒/帧(最大尺寸 {cpuW}×{cpuH};{perFrameSrc})、共 {cpuFrames} 帧 → 超分阶段预计约 {FormatMinutes(cpuMinutes)}"
                    : "秒/帧与总时长无法估算(视频时长/尺寸/帧率未探明)——按经验,CPU 逐帧超分每帧需数秒到数十秒";
                string summary = "⚠ 本机 DirectML 不可用,超分将使用 CPU:" + detail;
                Log(summary);
                AppLogger.Warn(summary + $"(设备={ALHPro.EsrganOnnxService.DmlUnavailableReason};共 {items.Length} 个视频)");
                SetCpuFallbackHint(summary);   // 内联红字:开始前就能看到,处理中也常显
                // ③ 仅当预计超过 30 分钟,才允许【一次】确认(沿用既有「仍要继续/取消」模式:主按钮红、取消蓝)
                const double cpuConfirmThresholdMin = 30.0;
                if (cpuMinutes > cpuConfirmThresholdMin)
                {
                    var dlgCpu = new ContentDialog
                    {
                        Title = "⚠ 超分将使用 CPU,预计很慢",
                        // 【2026-10-02】处置文案可能有好几行(点名某张缺失的卡 + 5 条处置),套一层 ScrollViewer:
                        // 小窗口 / 缩放 200% 时不会把按钮挤出屏幕。
                        Content = new Microsoft.UI.Xaml.Controls.ScrollViewer
                        {
                            MaxHeight = 420,
                            VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                            Content = new StackPanel
                            {
                                Spacing = 8,
                                Children =
                                {
                                    new TextBlock
                                    {
                                        Text = "本机 DirectML(GPU 加速)不可用,超分只能使用 CPU 计算。\n\n" + detail
                                            + "\n\n(秒/帧来源:" + perFrameSrc + ";该数值为保守估计,实际可能更快或更慢。)\n"
                                            + "DirectML 不可用的原因:" + ALHPro.EsrganOnnxService.DmlUnavailableReasonForUi,
                                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                                    },
                                    // 【2026-10-02 更新】原来这里只写"建议更新显卡驱动后重启软件再试"——
                                    // 而真机成因可能是"独显被系统/GPU 模式关掉"(笔记本切成了仅核显),
                                    // 驱动其实是最新的。现在直接给可执行处置(界面不点具体型号,只给状态 + 逐条处置)。
                                    new TextBlock
                                    {
                                        Text = ALHPro.EsrganOnnxService.DmlUnavailableAdvice(),
                                        FontSize = 12,
                                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                                    },
                                    new TextBlock
                                    {
                                        Text = "是否仍要继续?也可以先取消:按上面的处置修好 GPU 再来;"
                                            + "或减少视频数量(只处理需要的片段)、降低输出分辨率/超分倍率,把总时间压下来。",
                                        FontSize = 11, Opacity = 0.6, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                                    },
                                },
                            },
                        },
                        PrimaryButtonText = "仍要继续",
                        CloseButtonText = "取消",
                        DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                        XamlRoot = this.XamlRoot,
                        PrimaryButtonStyle = ButtonStyle(Windows.UI.Color.FromArgb(255, 217, 48, 48), Windows.UI.Color.FromArgb(255, 255, 255, 255)),
                        CloseButtonStyle = ButtonStyle(Windows.UI.Color.FromArgb(255, 0, 103, 192), Windows.UI.Color.FromArgb(255, 255, 255, 255)),
                    };
                    // 【2026-10-16】同 4K 提醒:只有"真弹出来了且用户点了取消"才停止;弹不出来按继续处理。
                    var (shownCpu, rCpu) = await ALHPro.SafeDialog.TryShowAsync(dlgCpu, "CPU 提醒");
                    if (!shownCpu)
                    {
                        Log("⚠ 超分将用 CPU 且预计超过 30 分钟,但确认框没能弹出来(多半有别的对话框开着)"
                            + " ⇒ 按「仍要继续」继续处理;想停下来请点「停止处理」。");
                    }
                    else if (rCpu != ContentDialogResult.Primary)
                    {
                        Log("⚠ 超分将用 CPU 且预计超过 30 分钟,用户选择「取消」,已停止处理。");
                        return false;
                    }
                    else
                    {
                        Log("⚠ 超分将用 CPU 且预计超过 30 分钟,用户选择「仍要继续」。");
                    }
                }
            }

            // 硬风险1:会爆盘(预计占 > 当前临时盘剩余)
            bool diskRisk = false;
            string needTxt = $"{peakNeedGB:0.#} GB";
            try
            {
                var tempRoot = ALHPro.EngineService.TempRoot;
                var di = new System.IO.DriveInfo(tempRoot);
                double freeGB = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                if (peakNeedGB > 0 && peakNeedGB > freeGB * 0.9) diskRisk = true;
            }
            catch { }

            bool weakGpu = SafeRender.Profile == SafeRender.DeviceProfile.UltraLow
                || CurrentIsIntegratedGpu() || SafeRender.TotalVramGB < 6.5;
            bool resourceRisk = interpOn && (highRate || (targetFpsNow is { } tfRes && tfRes >= 90))
                && weakGpu;
            // 【2026-10-17 用户裁决】4GB 显存一档("能跑但慢")只留黄字;卡片只给
            // 显存<4GB / 只有核显 / 确认没有 GPU 的机器(判据见 SafeRender.NeedsStartCardForWeakDevice)。
            bool weakDevice = SafeRender.NeedsStartCardForWeakDevice && !fastModeNow;

            // 无硬风险 → 不弹,直接开始
            if (preferMemory) diskRisk = false; // 文件路线会在真正拆帧前按实际空间再核查
            if (!diskRisk && !resourceRisk && !weakDevice) return true;

            var lines = new System.Collections.Generic.List<string>();
            lines.Add($"预计处理耗时:约 {totalSec / 60:0.#} 分钟");
            lines.Add(preferMemory
                ? $"内存处理不保存中间帧。如需常规处理，预计临时盘占用约 {needTxt}"
                : $"预计占用临时盘:约 {needTxt}");
            if (diskRisk)
            {
                lines.Add("常规处理所需的临时空间不足，可清理磁盘或在设置中更换临时目录。");
                // 【2026-11-25】放不下这句话必须带上「改哪一项、改完要多少、放不放得下」——
                // 同一个公式换参数重算(不新增第二套口径),用户照着改就行,不用反复试。
                try
                {
                    double freeGB = new System.IO.DriveInfo(ALHPro.EngineService.TempRoot)
                        .AvailableFreeSpace / (1024.0 * 1024 * 1024);
                    string Mark(double gb) => gb <= freeGB * 0.9 ? "空间足够" : "空间仍紧张";
                    // 每条路线都要连"每批并存帧"一起算(与主数字、处理端守门同一口径),
                    // 否则这里会给出偏乐观的 ✓,用户照着改完照样被拒绝。
                    double NeedGbFor(bool withInterp, double upMult)
                    {
                        long bf = peakBaseFrames;
                        int batch = 0;
                        try
                        {
                            long post = withInterp ? bf * Math.Max(1, interpScale) : bf;
                            int outW2 = (int)Math.Max(1, Math.Round(peakW * upMult));
                            int outH2 = (int)Math.Max(1, Math.Round(peakH * upMult));
                            batch = SafeRender.GetVideoBatchPlan(
                                (int)Math.Clamp(bf, 1, 5_000_000), (int)Math.Clamp(post, 1, 5_000_000),
                                fastModeNow, diskTight: false, peakW, peakH, outW2, outH2).BatchSize;
                        }
                        catch { batch = 0; }
                        return AlhPro.Core.TempSpaceEstimate.NeedGigabytesFor(
                            peakW, peakH, bf, withInterp, withInterp ? Math.Max(1, interpScale) : 1, upMult, batch);
                    }
                    // 调整后至少要留下一项工作。提示里的占用量只计算当前峰值视频。
                    if (peakUpMult > 1.0001 && (interpOn || dedupOn))
                    {
                        double gbNoUp = NeedGbFor(interpOn, 1.0);
                        lines.Add(interpOn
                            ? $"  关掉「超分」(补帧保留)→ 约 {gbNoUp:0.#} GB，{Mark(gbNoUp)}"
                            : $"  关掉「超分」(保留去重)→ 约 {gbNoUp:0.#} GB，{Mark(gbNoUp)}");
                    }
                    if (interpOn && (upOn || dedupOn))
                    {
                        double gbNoInterp = NeedGbFor(false, peakUpMult);
                        lines.Add($"  关掉「补帧」→ 约 {gbNoInterp:0.#} GB，{Mark(gbNoInterp)}");
                    }
                    if (upOn && interpOn && dedupOn)
                    {
                        double gbNeither = NeedGbFor(false, 1.0);
                        lines.Add($"  只保留去重 → 约 {gbNeither:0.#} GB，{Mark(gbNeither)}");
                    }
                    if (items.Length > 1)
                        lines.Add("按当前占用最大的视频估算。视频逐个处理，跑完立刻清临时帧,不会叠加。");
                }
                catch { }
            }
            bool offerCompatibility = !fastModeNow && (resourceRisk || weakDevice);
            if (resourceRisk)
                lines.Add(offerCompatibility
                    ? "高倍率补帧可能耗尽显存。建议开启兼容模式，或降低补帧倍率或目标帧率。"
                    : "已开启兼容模式。高倍率补帧仍可能耗尽显存，建议降低补帧倍率或目标帧率。");
            else if (weakDevice)
            {
                // 【2026-10-17】原句是硬编码的「设备配置较低(核显/小显存/内存小)」—— 三个猜测一起报,
                // 用户真机是 8GB 显存的 RTX 4060 + 31.8GB 内存 + 10 核,看到这句直接反问「我设备低???」。
                // 现在只报**真正成立**的理由(由 Core 的判据同源给出),没有理由就不报括号内容。
                string weakWhy = SafeRender.WeakDeviceReason;
                lines.Add(weakWhy.Length > 0
                    ? $"⚠ 设备偏弱({weakWhy}),处理会明显偏慢。建议:开启「兼容模式」或先跑几秒小片段确认。"
                    : "⚠ 设备偏弱,处理会明显偏慢。建议:开启「兼容模式」或先跑几秒小片段确认。");
            }

            var dlg = new ContentDialog
            {
                Title = "开始前诊断 · ALH Pro",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = string.Join("\n", lines), TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
                        new TextBlock { Text = "处理期间可以暂停或取消，源视频会保留。", FontSize = 11, Opacity = 0.6, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
                    },
                },
                PrimaryButtonText = "知道了,开始",
                SecondaryButtonText = offerCompatibility ? "一键开启兼容模式" : null,
                CloseButtonText = "先改参数",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
            };
            // 【2026-10-16】弹不出来时不许当成"先改参数":那会让点了「开始处理」的用户看到"没反应"。
            var (shownDiag, r) = await ALHPro.SafeDialog.TryShowAsync(dlg, "开始前诊断");
            if (shownDiag && r == Microsoft.UI.Xaml.Controls.ContentDialogResult.Secondary)
            {
                FastModeCheck.IsChecked = true;   // 一键开启兼容模式(源头降资源)
                onEnableCompat?.Invoke();
                Log("⚠ 已开启「兼容模式」(降低分块/批大小,处理更稳)。");
                if (CompatHint != null) CompatHint.Text = "⚠ 已开启「兼容模式」:降低分块/批大小,处理更稳更省资源。";
                if (CompatHintPanel != null) CompatHintPanel.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                return true;
            }
            if (!shownDiag)
                Log("⚠ 开始前诊断没能弹出来(多半有别的对话框开着) ⇒ 按「知道了,开始」继续处理。");
            return !shownDiag || r == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary;
        }
        catch { return true; }   // 诊断出错不拦截,照常处理
    }

    /// <summary>构造一个纯色按钮 Style:ContentDialog 的默认按钮配色由主题接管,
    /// 而超 4K 弹窗要求「仍要继续」红底 /「取消」蓝底(风险动作要一眼可辨),只能自己设 Background/Foreground。
    /// BorderBrush 也一并设成同色 —— ContentDialog 按钮默认带描边,不设会露出主题色描边形成"双色边"。</summary>
    private static Microsoft.UI.Xaml.Style ButtonStyle(Windows.UI.Color bg, Windows.UI.Color fg)
    {
        var st = new Microsoft.UI.Xaml.Style(typeof(Microsoft.UI.Xaml.Controls.Button));
        st.Setters.Add(new Microsoft.UI.Xaml.Setter(Microsoft.UI.Xaml.Controls.Control.BackgroundProperty, new Microsoft.UI.Xaml.Media.SolidColorBrush(bg)));
        st.Setters.Add(new Microsoft.UI.Xaml.Setter(Microsoft.UI.Xaml.Controls.Control.ForegroundProperty, new Microsoft.UI.Xaml.Media.SolidColorBrush(fg)));
        st.Setters.Add(new Microsoft.UI.Xaml.Setter(Microsoft.UI.Xaml.Controls.Control.BorderBrushProperty, new Microsoft.UI.Xaml.Media.SolidColorBrush(bg)));
        return st;
    }

    /// <summary>ETA 用的粗阶段键:只用来识别"是否换了处理阶段"(换阶段时剩余时间本来就该跳变,
    /// 允许重置单调基准)。认不出返回空串 —— 空串不触发重置,避免个别阶段内消息把基准反复清零。
    /// 先判"编码":编码阶段的消息(编码 N/M、压缩编码器:…、混合编码…)都归到此键,
    /// 而拆帧/超分阶段的消息不会含"编码"二字。</summary>
    private static string EtaStageKey(string msg)
    {
        if (msg.Contains("编码", StringComparison.Ordinal)) return "enc";
        if (msg.Contains("拆帧", StringComparison.Ordinal)) return "split";
        if (msg.Contains("插帧", StringComparison.Ordinal) || msg.Contains("补帧", StringComparison.Ordinal)) return "interp";
        if (msg.Contains("超分", StringComparison.Ordinal)) return "up";
        if (msg.Contains("后处理", StringComparison.Ordinal)) return "post";
        return "";
    }

    /// <summary>阶段在"整体进度百分比"里的区间(闭区间概念:lo = 起点、hi = 终点)。
    /// 【2026-09-16 用户反馈"补帧才完条就快到底"】不再在本文件写死 —— 与
    /// `VideoService.StageProgressPct`、`EngineService` 的逐帧兜底同源,一律读 Core.ProgressBands
    /// (按真机实测耗时分配,唯一一份判据)。用于"当前阶段剩余"下限推算:阶段内比例 = (pctFine − lo) ÷ (hi − lo)。
    /// 认不出返回 (0,0) = 不参与下限(拿不准就不给)。</summary>
    private static (double lo, double hi) StageSpanOf(string stageKey)
        => AlhPro.Core.ProgressBands.OfKey(stageKey);

    // 【2026-12-01 全面自检】事件处理器是 async void,await 之后抛出的异常没人接得住 ⇒ 直接退进程。
// 真正的实现挪到 RunBtn_ClickImpl,这里只负责兜住异常(拖放/选择器/开始处理都踩过这个坑)。
private async void RunBtn_Click(object sender, RoutedEventArgs e)
{
    try
    {
        await RunBtn_ClickImpl(sender, e);
    }
    catch (Exception ex)
    {
        AppLogger.Error("界面操作失败(VideoView.xaml.cs::RunBtn_Click)", ex);
    }
}

private async Task RunBtn_ClickImpl(object sender, RoutedEventArgs e) => await RunBatchAsync(null);

    /// <summary>
    /// 「预览效果」一次预览的上下文。预览与正式处理走【同一条流水线、同一份参数快照】
    /// (见 RunBatchAsync),差别只有三处:
    ///   ① 只跑用户点中的那一个视频的 [Start, Start+Length] 区间(该项在列表里的全片裁剪不参与);
    ///   ② 成片输出到临时目录,跑完交回界面直接播放、由界面负责删除;不写列表状态、不写 ETA 经验库;
    ///   ③ 不弹「处理完成」结果窗。
    /// 这样"预览看到的"就是"全片将会得到的"——预览不降质、不走简化参数。
    /// </summary>
    private sealed class PreviewRun
    {
        public VideoItem Item = null!;
        public double Start;
        public double Length;
        public IProgress<(int pct, string msg)> Progress = null!;
        public CancellationToken Token;
        /// <summary>预览结束交回临时成片路径;跑失败时为异常;参数校验没通过/被取消 → 永不完成。</summary>
        public TaskCompletionSource<PreviewResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // 预览不该改动右侧列表里这一项的显示状态(完成标记/进度),收尾时按这三个值原样还原
        public string SavedStatus = "";
        public string SavedEta = "";
        public double SavedProgress;
    }

    private sealed record PreviewResult(string Path, string? SourceColorSummary);

    /// <summary>当前正在跑的预览(null = 不是预览):让「暂停/恢复」在预览期间失效(预览不接受暂停)。</summary>
    private PreviewRun? _previewRun;

    /// <summary>
    /// 用当前界面参数真跑一小段,返回临时成片路径。失败抛异常;参数校验没通过/被取消 → 返回 null。
    /// 复用 RunBatchAsync ⇒ 预览与「开始处理」逐字同参数、同流程。
    /// </summary>
    private async Task<PreviewResult?> RunPreviewAsync(VideoItem item, double startSec, double lengthSec,
        IProgress<(int pct, string msg)> progress, CancellationToken token)
    {
        // 【2026-09-23 修 B2】这两条早退原来**一声不吭**(连日志都没有),而调用方却提示用户
        // "请检查左侧参数…原因见左下角日志" ⇒ 用户去翻日志什么也找不到(真机踩到:其实是"正在处理中")。
        if (_running || _runItems != null)
        {
            Log("⚠ 现在正在处理/收尾其它任务(比如上一次处理刚跑完、还停在「处理完成」提示上)⇒ 这次预览没有开始。等它结束再点「开始预览」。");
            return null;
        }
        if (_previewRun != null)
        {
            Log("⚠ 上一次预览还在跑 ⇒ 这次点击已忽略(等它跑完)。");
            return null;
        }
        var ctx = new PreviewRun
        {
            Item = item,
            Start = Math.Max(0, startSec),
            Length = Math.Max(0.2, lengthSec),
            Progress = progress,
            Token = token,
            SavedStatus = item.StatusText,
            SavedEta = item.EtaText,
            SavedProgress = item.Progress,
        };
        _previewRun = ctx;
        try { await RunBatchAsync(ctx); }
        finally { _previewRun = null; }
        // 参数校验提前返回时不会写 Done，不能无限等。处理已失败时必须接收异常，
        // 让预览面板展示真实原因，并避免把故障任务留作未观察异常。
        return ctx.Done.Task.IsCompleted ? await ctx.Done.Task : null;
    }

    private bool _batchEntryActive;

    private async Task RunBatchAsync(PreviewRun? pv)
    {
        if (_batchEntryActive || _running || _runItems != null) return;
        _batchEntryActive = true;
        try
        {
            await RunBatchCoreAsync(pv);
        }
        finally
        {
            _batchEntryActive = false;
            // 兼容提示、探测取消等可能发生在处理循环的 finally 之前。
            if (_running || _runItems != null)
                ReleaseVideoRun();
        }
    }

    /// <summary>
    /// 【唯一处理路径】「开始处理」(pv = null)与「预览效果」(pv != null)共用:
    /// 参数快照、引擎校验、流水线调用都只在这里读一次,避免两条路径参数漂移(预览与成片不一致)。
    /// </summary>
    private async Task RunBatchCoreAsync(PreviewRun? pv)
    {
        if (_running) return;
        // 只处理选中的项(勾选后):否则处理全部未完成的(已完成/灰色的默认跳过,不重复跑;点「重新激活」可调起)
        // (预览只跑用户点中的那一个视频,「只处理选中的项目」这个开关对它没有意义)
        bool onlySelected = pv == null && SelectedOnlyCheck.IsChecked == true;
        var items = pv != null
            ? new[] { pv.Item }
            : (onlySelected ? VideoList.SelectedItems.Cast<VideoItem>() : _videos)
                .Where(v => !v.IsDone).ToArray();
        // 在任何第一个 await（弹窗、设备枚举、预检）之前一次性采集不可变快照并取得互斥锁与令牌，
        // 避免校验与实际处理读取不同时刻的参数，并确保所有早退路径由统一 finally 释放状态。
        var snap = CaptureRunSnapshot(onlySelected, pv != null);
        _running = true;
        _runItems = items;
        var runPause = _runPause = new VideoService.VideoRunPause();
        RunBtn.IsEnabled = false;
        var cts = pv != null
            ? CancellationTokenSource.CreateLinkedTokenSource(pv.Token)
            : new CancellationTokenSource();
        _cts = cts;
        CancelBtn.IsEnabled = true;

        int okCount = 0, failCount = 0;
        try
        {
        if (onlySelected && items.Length == 0)
        {
            string hint = VideoList.SelectedItems.Count == 0
                ? "请先在右侧选中要处理的视频，可框选或多选。"
                : "选中的视频都已完成。再次处理前，请先点「重新激活」。";
            Log(hint);
            await ShowPauseHintAsync(hint);
            return;
        }
        if (items.Length == 0)
        {
            string hint = _videos.Count == 0 ? "请先添加视频。" : "视频都已完成。再次处理前，请先点「重新激活」。";
            Log(hint);
            await ShowPauseHintAsync(hint);
            return;
        }
        var inv = CultureInfo.InvariantCulture;
        var up = snap.Up;
        var interp = snap.Interp;
        var dedupOn = snap.DedupOn;
        if (snap.Blur.Active) Log($"运动模糊 {snap.Blur.BasicDescription}");
        if (MotionBlurRouting.RequiresGpu(snap.Blur, snap.RequestedGpu))
        {
            if (pv != null) throw new InvalidOperationException(CpuBlurMessage);
            Log("⚠ " + CpuBlurMessage);
            VideoStatus.Text = CpuBlurMessage;
            await ShowPauseHintAsync(CpuBlurMessage);
            return;
        }
        if (!up && !interp && !dedupOn && !snap.Blur.Active)
        {
            Log("请至少启用一项处理（超分、补帧、去重或运动模糊）");
            return;
        }
        // 【用户裁决:帧率框不许留空】选了「指定帧率」却没填(或填了非正数)→ 拦下并说清,不静默当"按倍率"跑。
        if (interp && snap.IsTargetFpsMode && snap.TargetFps is null)
        {
            Log("⚠ 输出帧率选了「指定帧率」但没填数值 —— 请填一个目标帧率(如 60 / 120),或改回「按倍率」。");
            await ShowPauseHintAsync("输出帧率选了「指定帧率」,但输入框是空的。\n请填一个目标帧率(如 60 / 120),或改回「按倍率」。");
            return;
        }
        // 超分前置校验:使用快照中的引擎、模型和倍率精确核对 ncnn 程序/配套权重。
        if (up)
        {
            string selEngine = snap.Engine;
            string selModel = snap.Model;
            double targetScale = snap.Scale;
            var selCheck = DeviceUpscaleAvailability.CheckVideoUpscaleSelection(selEngine, selModel, targetScale);
            string? selIssue = AlhPro.Core.UpscaleComponentAvailability.FormatVideoSelectionMessage(selEngine, selCheck);
            if (selIssue != null)
            {
                await ShowPauseHintAsync(selIssue);
                return;
            }
        }
        // 引擎前置校验:补帧/封装所需程序(超分模型权重已在上方按当前选择核对)
        {
            var missing = new System.Collections.Generic.List<string>();
            if (interp && VideoService.RifePath is null) missing.Add("RIFE 补帧引擎");
            if (VideoService.FfmpegPath is null) missing.Add("ffmpeg");
            if (missing.Count > 0)
            {
                await ShowPauseHintAsync($"缺少 {string.Join("、", missing)}，请重装或恢复引擎包");
                return;
            }
        }
        // 设备提示:仅当尚未完成枚举且选中 GPU 时等待，返回后立刻检查取消。
        if (snap.WantGpuEnum && ALHPro.VulkanCheck.Devices.Count == 0 && (!ALHPro.VulkanCheck.Done || !ALHPro.VulkanCheck.ProbeConcluded))
            await Task.Run(() => ALHPro.VulkanCheck.EnsureEnumerated(3000)).WaitAsync(cts.Token);
        cts.Token.ThrowIfCancellationRequested();
        bool noGpu = ALHPro.VulkanCheck.NoComputeDeviceDetected;
        string devHint = SafeRender.DeviceHintText(noGpu, SafeRender.Profile, SafeRender.WeakDeviceReason);
        if (devHint.Length > 0) Log(devHint);
        // ===== Real-ESRGAN 在本机 GPU 上【实测】跑不通时提前提示 =====
        int curGpuBeforeRun = EngineService.ResolveEngineGpu(snap.RequestedGpu);
        if (up && snap.IsRealEsrgan
            && curGpuBeforeRun >= 0
            && EngineService.TryGetNcnnVerdict("realesrgan", curGpuBeforeRun) == false)
        {
            await AskBlackwellOldEngineAsync("Real-ESRGAN");
        }
        cts.Token.ThrowIfCancellationRequested();

        var multi = pv == null && items.Length > 1;   // 预览永远是单视频:不建独立批次输出文件夹

        // 手动-内容帧率采样:输入留空 → 拦截(均来自同一份快照)
        if (dedupOn && snap.DedupModel == 3 && snap.DedupAlgo == 3 && snap.ContentFps <= 0)
        {
            Log("手动-内容帧率采样:请先填写素材真实内容帧率(如 12);也可用快捷按钮按源帧率算,或改用「动漫模式」选一拍N");
            return;
        }
        var fpsOffset = snap.FpsOffset;

        // 多视频:自动创建独立输出文件夹(避免文件混杂)
        // 预览:输出到 %TEMP%\ALHPro\preview(跑完交回界面播放、随后删除),绝不往素材目录里扔文件
        var baseDir = pv != null
            ? Path.Combine(VideoService.PickTempRoot(), "ALHPro", "preview")
            : (snap.CustomOutDir ?? Path.GetDirectoryName(items[0].Path)!);
        if (multi)
        {
            baseDir = Path.Combine(baseDir, $"视频输出_{DateTime.Now:yyyyMMdd_HHmmss}");
            Log($"多视频模式:输出到文件夹 {Path.GetFileName(baseDir)}" +
                (fpsOffset == 0 ? "(各视频用原帧率)" : $"(各视频帧率 {fpsOffset:0})"));
        }
        try { Directory.CreateDirectory(baseDir); }
        catch (Exception ex)
        {
            Log($"输出目录不可用:{baseDir}({ex.Message})");
            // 不再静默 return：和图片/抠图/音频页一致给出可见错误提示（左栏日志面板恒折叠，只写日志用户看不到）。
            try
            {
                await ShowMsgAsync("输出目录不可用",
                    $"无法创建或写入输出目录：\n{baseDir}\n\n{ex.Message}\n\n请重新选择可写的输出文件夹，或清空路径以保存到源视频同目录。");
            }
            catch
            {
                try { VideoStatus.Text = "输出目录不可用，请重新选择输出文件夹"; } catch { }
            }
            return;
        }
        var engine = snap.Engine;
        var model = snap.Model;
        bool upscaleShrink1x = snap.UpscaleShrink1x;
        bool anime4k1x = false;   // 1x 修复档:走 Anime4K 着色器(探测通过才置 true)
        var scale = snap.Scale;
        int? outWidth = null, outHeight = null;
        double shrink1xScale = snap.Shrink1xScale;
        var scaleLabel = upscaleShrink1x ? $"1x({shrink1xScale:0.##}x超分后缩回)" : $"{scale:0.##}x";
        // ===== Item 33:1x 档全模型放开 =====
        //   · 选「动漫 · Anime4K 修复」且着色器探测通过 ⇒ libplacebo 着色器原分辨率修复+锐化(不放大、不缩回);
        //   · 选 Anime4K 但探测失败 ⇒ 回退官方 realesr-animevideov3 按 2x 超分后缩回(并写日志);
        //   · 选其他免费模型(Real-ESRGAN 5 支 / Real-CUGAN 3 支) ⇒ 严格保留所选 engine/model,
        //     按各自原生倍率(4x-only→4x、animevideov3/Real-CUGAN→2x)超分后高质量缩回原尺寸。
        if (snap.UseOneX && up)
        {
            bool wantAnime4k = AlhPro.Core.Upscale1x.UsesAnime4kShader(model);
            if (wantAnime4k && await EngineService.EnsureAnime4kProbeAsync(cts.Token))
            {
                anime4k1x = true;
                upscaleShrink1x = false;
                try { Log($"1x 修复:{AlhPro.Core.Anime4k.DisplayName} 着色器可用 ⇒ 本批在原分辨率做修复+锐化(不放大、不缩回)"); } catch { }
            }
            else
            {
                anime4k1x = false;
                upscaleShrink1x = true;
                if (wantAnime4k)
                {
                    // Anime4K 着色器失败 ⇒ 回退官方 realesr-animevideov3 按 2x 超分缩回。
                    // 回退前用同一套选择判定核对 Real-ESRGAN exe 与 x2 成对权重;缺任一项就停下(避免 exit=0 无效画面)。
                    var fallbackCheck = DeviceUpscaleAvailability.CheckVideoUpscaleSelection(
                        "realesrgan", AlhPro.Core.Upscale1x.RealEngineModel, 2.0);
                    string? fallbackIssue = AlhPro.Core.UpscaleComponentAvailability.FormatVideoSelectionMessage(
                        "realesrgan", fallbackCheck);
                    if (fallbackIssue != null)
                    {
                        await ShowPauseHintAsync(fallbackIssue);
                        return;
                    }
                    // Anime4K 着色器不可用:Tag `anime4k` 不是真权重,必须换成官方 realesr-animevideov3 回退。
                    model = AlhPro.Core.Upscale1x.RealEngineModel;
                }
                shrink1xScale = AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale(engine, model);
                if (wantAnime4k)
                {
                    try { Log($"⚠ 本机 Anime4K 着色器不可用(需要可用的 Vulkan 显卡/libplacebo)⇒ 本批自动改为「按 {shrink1xScale:0.##}x 超分后缩回原尺寸」(用的是官方模型 {AlhPro.Core.Upscale1x.RealEngineModel})"); } catch { }
                }
                else
                {
                    try { Log($"1x 修复:按 {shrink1xScale:0.##}x 超分后缩回原尺寸(模型 {model})"); } catch { }
                }
            }
            // 诊断、预览、正式估时和处理全部消费同一次探测结果。
            snap = snap with { Model = model, Anime4k1x = anime4k1x, UpscaleShrink1x = upscaleShrink1x, Shrink1xScale = shrink1xScale };
            scaleLabel = anime4k1x ? "1x(Anime4K 修复)" : $"1x({shrink1xScale:0.##}x超分后缩回)";
        }
        bool fastNow = snap.FastMode;
        bool startUp = true;
        // 前置诊断卡片(爆盘/资源紧/弱设备)只对正式批处理有意义:预览就一小段,先问一堆风险只会碍事
        if (pv == null)
        {
            try { startUp = await ShowPreflightDiagAsync(items, cts.Token, snap, () => fastNow = true).ConfigureAwait(true); }
            catch { startUp = true; }
        }
        if (!startUp || cts.IsCancellationRequested) return;
        // 预览:不动列表里该项的进度/状态(那是正式处理的显示位,预览改它会让用户以为已经处理完了)
        if (pv == null)
            foreach (var it in items) { it.Progress = 0; it.StatusText = ""; it.EtaText = ""; }   // 重跑时清掉上次状态
        RunBtn.IsEnabled = false;
        // 预览期间不给「暂停/恢复」(预览不接受暂停,让它们亮着只会误导)。「强制结束」保持可用。
        if (pv == null)
        {
            PauseBtn.IsEnabled = true;
            ResumeBtn.IsEnabled = false;
            UpdatePauseButtonVisual();   // 运行中未暂停:暂停按钮高亮蓝
            VideoProgress.Value = 0;
        }
        UpdateListButtons();   // 处理中锁死右侧列表的删除/清空按钮(暂停时解锁删除)
        foreach (var it in items)
        {
            if (cts.IsCancellationRequested) return;
            try { await EnsureVfrAsync(it, cts.Token); }
            catch (OperationCanceledException) { return; }
        }
        // 无法识别的时间戳按可变帧率保护，下一次运行仍会重试探测。
        var vfrSnapshot = items.ToDictionary(it => it, it => !it.VfrKnown || it.IsVfr);
        var customFpsSnapshot = items.ToDictionary(it => it, it => it.CustomFps);

        // 全部处理参数严格消费开跑前采集的同一份快照，不再二次回读 UI 控件。
        double? inFps = snap.SingleInputFps;
        int fpsMode = snap.FpsMode;
        bool useListFps = snap.UseListFps;
        if (!useListFps && inFps != null && snap.SingleInputOwner != null && !ReferenceEquals(snap.SingleInputOwner, items[0]))
        {
            Log($"⚠ 「输入帧率」框里的 {inFps:0.##}fps 是视频「{snap.SingleInputOwner.Name}」的探测值,与本次要处理的「{items[0].Name}」不是同一个 —— 已忽略,改按本视频自身帧率自动探测。");
            inFps = null;
        }
        var interpScale = snap.InterpScale;
        double? targetFps = interp ? snap.TargetFps : null;
        var interpModel = snap.InterpModel;
        var dedupModel = snap.DedupModel;
        var dedupAlgo = snap.DedupAlgo;
        double animeHoldN = snap.AnimeHoldN;
        double contentFpsNow = snap.ContentFps;
        var dedupHi = snap.DedupHi;
        var dedupLo = snap.DedupLo;
        var dedupFrac = snap.DedupFrac;
        var dedupSadThr = snap.DedupSadThr;
        var dedupSsimThr = snap.DedupSsimThr;
        var dedupPanThr = 8;
        var dedupPanOn = false;
        var dedupAnimeThr = 0.0;
        var dedupThreshold = snap.DedupThreshold;
        var sceneThresholdNow = snap.SceneThreshold;
        AlhPro.Core.SceneCutOptions? sceneCut = snap.SceneCut;
        double? timeStep = null;
        var tta = false;
        var dedupSmartModeNow = snap.DedupSmartMode;
        var manualProtectNow = snap.ManualProtectSmallMotion;
        var phaseAlignNow = snap.PhaseAlign;
        var fpsBaseNow = 2;
        var outExtNow = snap.OutExt;
        var muteNow = snap.Mute;
        var vdenoiseNow = snap.VideoDenoise;
        var denoiseKindNow = snap.DenoiseKind;
        // 【2026-12-21】存盘/编码用历史码率环(1=低 2=中 3=高)，经策略归一化；免费版不传自定义码率。
        var qualityNow = AlhPro.Core.VideoQualityPolicy.NormalizeStored(snap.QualityStored);
        var smoothTimelineNow = true;
        var codecNow = snap.CodecPref;
        var bitrateNow = 0.0;   // 自定义码率仅限专业版：免费版永不传自定义码率(入口另有防线)
        int postSP = snap.PostSharpen, postCL = snap.PostClarity, postUM = snap.PostUsm,
            postDT = snap.PostDetail, postDB = 0,
            postAA = 0,
            postEdge = snap.PostEdge;
        _midRunWarned = false;
        var gpuId = EngineService.ResolveEngineGpu(snap.RequestedGpu);
        _backupEngineApproved = false;
        if (up && (snap.IsRealEsrgan || snap.IsRealCugan))
        {
            // 【口径统一到与处理流水线同一个入口(2026-09-12 自检发现)】这里原来调的是
            // EngineService.IsEngineGpuUsableAsync(engine, gpuId, ct) 这个 3 参重载 = fullFrame:false =
            // **320×240 小图**探测(15 秒)。而本项目自己实测过的失败形态恰恰是:
            //   "320×240 能跑、真帧尺寸(1080×1920)才静默出空帧/全黑画面,退出码还是 0"(见 EngineService 里
            //   fullFrame 的注释与 VideoService 的调用点)—— 也就是说:小图探测通过 ≠ 能用,
            //   这个"兼容性检测"会给用户一个不可靠的 OK,而真正的问题要等到流水线里才暴露。
            // 改为调用与流水线【完全相同】的入口 EnsureNcnnProbeAsync,于是三件事一起对上:
            //   ①纯 NVIDIA 非 50 系走快速通道(秒回,不白等);②50 系/AMD/Intel 按生产帧尺寸 + 真实模型实测;
            //   ③结论按"引擎|GPU|模型"缓存 —— 流水线随后再查一次会直接命中缓存,不会重复探测两遍。
            // 【用户反馈 2026-09-18:"正在检测 Real-ESRGAN 显卡兼容性(首次约 15~60 秒…)"这个东西删掉】
            // 事实核对:这句提示原来是**无条件**打的,而实际绝大多数卡(纯 NVIDIA 非 50 系,例如本机 4060)
            // 走的是"免探测快速通道" —— 探测**秒回、不做任何实测**,这句"首次约 15~60 秒"是虚的。
            // 现在:只有**真的会做实测**的卡(50 系 / AMD / Intel / 已经实测出不可用)才显示提示;
            // 免探测的卡只在日志里记一行(留痕,便于将来对号)。
            // 探测调用本身**保留** —— 它走快速通道直接给结论,零成本,而且它是"小图能跑、真帧尺寸出全黑画面"
            // 这个真实坑的唯一防线(见 EngineService 里 fullFrame 的注释),删掉会把静默全黑画面放回来。
            bool willProbe = true;
            // 【2026-09-24】用**探测计划**决定"探不探、拿哪个模型探"—— 这里必须用上面已经映射过的 `model`
            // (10871 那条:1x 现实的 Tag 已换成真权重),**不能再直接读下拉 Tag**:
            //   · 「动漫 · Anime4K 修复」的 Tag 是 anime4k,它走着色器、根本不用 ncnn —— 原样喂给探测会让 ncnn
            //     去加载一个不存在的模型 ⇒ 探 60 秒无响应被强杀 ⇒ 落一条**假的 realesrgan 失败结论** ⇒
            //     之后所有 2x/3x/4x 视频超分都被判走 ONNX(实测 2x 超分 3880 ms/帧 vs 标称 0.27 秒/帧);
            //   · 「现实 · 1x 修复」的 Tag 不是真模型 ⇒ 用 Upscale1x.RealEngineModel(现为官方 animevideov3)去探。
            var probePlan = AlhPro.Core.NcnnProbePlan.For(model);
            // 【2026-09-24】探测目标引擎 = **本次真正要跑的那支**(原来写死 "realesrgan"):
            // Real-CUGAN 是独立引擎、有自己的权重名域(models-se),拿 realesrgan 的键去探会写脏结论。
            string probeEngine = snap.Engine;
            string probeLabel = EngineService.EngineLabel(probeEngine);
            willProbe = probePlan.ShouldProbe;
            try { if (willProbe) willProbe = EngineService.NcnnProbeWillRun(probeEngine, gpuId, probePlan.Model); } catch { }
            if (willProbe)
            {
                if (pv == null) TaskSummary.Text = $"正在检测 {probeLabel} 显卡兼容性(首次约 15~60 秒,结论会记住)…";
                try { Log($"正在检测 {probeLabel} 显卡兼容性(按生产帧尺寸实测,首次较慢,结论会记住)…"); } catch { }
            }
            else
            {
                try { Log($"超分引擎:本次不做显卡兼容性实测({probePlan.Why})"); } catch { }
            }
            // 【2026-11-14】上次 Vulkan 判"没有设备"时,开跑前再枚举一次:驱动刚升级、还没重启电脑的那种,
            // 用户重启完 Vulkan 其实已经好了 —— 不清这个否定结论,整个会话就会一直钉在 ONNX 慢路线上
            // (实测比 Vulkan 慢 20~60 倍),用户只会觉得"越用越慢"。
            bool vulkanRecoveredNow = false;
            try
            {
                if (ALHPro.VulkanCheck.NoGpuDetected)
                {
                    vulkanRecoveredNow = ALHPro.VulkanCheck.TryRecoverVulkan();
                    if (vulkanRecoveredNow)
                    {
                        // 自检早先把 GpuIndex 降成了 -1(那是"没有显卡"时的自动降级),恢复后必须放回去,
                        // 否则后面按 GpuIndex 判断路线的分支仍会当成 CPU 场景。
                        // 【回归修复】恢复时必须把编号与真实设备名成对写回:按保存的真实设备名唯一匹配优先
                        // (跨启动换序也能找回原卡),否则优先真实枚举到的 0 号/首个带名设备;未探测不伪造。
                        if (AppSettings.GpuIndex < 0)
                        {
                            var gpuEntries = new System.Collections.Generic.List<AlhPro.Core.GpuDeviceEntry>();
                            foreach (var d in ALHPro.VulkanCheck.Devices)
                                gpuEntries.Add(new AlhPro.Core.GpuDeviceEntry(d.Id, d.Name));
                            if (AlhPro.Core.GpuSelectionRules.TryPickRecoverySelection(
                                    AppSettings.GpuName, gpuEntries, 0, out var recoveredGpu))
                            {
                                if (recoveredGpu.Id == 0)
                                    AppSettings.GpuIndex = 0;
                                else
                                    AppSettings.GpuIndex = recoveredGpu.Id;
                                AppSettings.GpuName = recoveredGpu.Name;
                                gpuId = recoveredGpu.Id;   // 本次任务后续探测/处理也用恢复后的真实编号,别继续按 -1 当 CPU
                                try { AppSettings.Save(); } catch { }
                            }
                        }
                        Log("Vulkan 已恢复(此前枚举不到设备)→ 本次按 官方 GPU 引擎 路线处理,并重新实测一次显卡兼容性");
                    }
                }
            }
            catch { }

            // 【2026-11-12】三态:只有实测判不可用才在这里拦或改道;没测通继续走 ncnn(原因见 NcnnProbeRouting)。
            AlhPro.Core.NcnnProbeReport probeDecision = AlhPro.Core.NcnnProbeReport.Available;
            if (probePlan.ShouldProbe)
                probeDecision = await EngineService.EnsureNcnnProbeDecisionAsync(probeEngine, gpuId, probePlan.Model, cts.Token, force: vulkanRecoveredNow);
            pv?.Token.ThrowIfCancellationRequested();
            bool usable = AlhPro.Core.NcnnProbeRouting.KeepsNcnn(probeDecision);

            if (probeDecision == AlhPro.Core.NcnnProbeReport.NotConcluded)
            {
                try { Log($"本次未能实测该显卡({EngineService.LastNotConcludedReason(probeEngine, gpuId) ?? "未出结论"}),"
                          + "先按 ncnn 处理;真跑不起来会走引擎自身的降级链(换卡或 CPU)。"); } catch { }
            }
            if (!usable)
            {
                // 【Real-CUGAN 没有 ONNX 版本】探测失败时不能像 Real-ESRGAN 那样"自动换稳定引擎":
                // 它只剩 官方 GPU 引擎 一条路(重编版的 CPU 档实测会退出)⇒ 处理时会被**明确拒绝**。
                // 所以在开跑前就把话说清楚,并给出替代方案 —— 不让用户等一轮之后才被告知失败。
                if (snap.IsRealCugan)
                {
                    await ShowPauseHintAsync($"{probeLabel} 在本机 GPU 上实测跑不通,而它只有 官方 GPU 引擎 权重"
                        + "(没有 ONNX 版本可换、CPU 档也不可用)。这一批会被拒绝处理。"
                        + "请把「超分引擎」改成 Real-ESRGAN(有 ONNX 稳定路线)后重试。");
                }
                else
                {
                    // 【2026-11-16】不再"只告知、直接继续":备用引擎(ONNX)慢 20~60 倍,要不要付这个代价
                    // 必须由用户当场选。选取消就一批都不跑;选了才放行,而且本次不再重复问。
                    string whyBackup = $"本机连测 3 次都没能让「{probeLabel}」在这张显卡上用 GPU 跑起来。"
                        + Environment.NewLine + EngineService.LastProbeUserMessage;
                    if (await AskBackupEngineAsync($"{probeLabel} 在这张显卡上跑不起来", whyBackup, pv?.Token ?? default))
                    {
                        _backupEngineApproved = true;
                        try { Log("用户选择:用备用引擎(ONNX)继续 —— 本次不再重复询问"); } catch { }
                    }
                    else
                    {
                        try { Log("用户选择:取消本次(超分只剩备用引擎,慢 20~60 倍)"); } catch { }
                        if (pv != null) throw new OperationCanceledException();
                        VideoStatus.Text = "已取消:超分只剩备用引擎(慢 20~60 倍)。先重启电脑或更新显卡驱动,再点开始。";
                        return;
                    }
                }
            }
        }
        InitTaskStages(up, interp, dedupOn, sceneCut != null);
        _taskTotalCount = items.Length;
        _taskDoneCount = 0;
        // 预览不动主界面底部状态行(它是正式处理的显示位;预览期间去改会让用户以为全片正在跑)
        if (pv == null) TaskSummary.Text = $"等待处理:共 {items.Length} 个视频";
        int progressIndex = 0;
        // 任务前刷新空闲资源实测(开了其他软件后空闲骤降,批次档位要跟上);并记录日志便于排查
        SafeRender.RefreshFreeResources();
        SafeRender.RefreshIdleCpu();   // 处理前采样系统占用(引擎未启动,读数=其他软件真实占用)→ CPU 上限自适应
        {
            double fr = SafeRender.FreeRamGB;
            // 【口径 2026-09-13 变更】每批帧数不再"只看空闲内存"的一个固定值:还看【源帧数】与【补帧后总帧数】
            // (短素材不分批 / 设备好+长片 200~400 / 设备差 50)。这里只报"内存档基准"与设备档位;
            // 真正生效的每批帧数与批数,在每个任务处理前写进日志(「超分批决策:…命中规则:…」),不再在这里冒充。
            var tier = AlhPro.Core.RenderPolicy.TierFor(fr);
            string tierTxt = tier switch
            {
                AlhPro.Core.RenderPolicy.DeviceTier.Strong => "设备好",
                AlhPro.Core.RenderPolicy.DeviceTier.Normal => "设备正常",
                _ => "设备差",
            };
            int bs = SafeRender.GetVideoBatchSize();
            Log($"资源自检:空闲内存 {fr:0.#} GB / 空闲显存 {SafeRender.FreeVramText} → {tierTxt};内存档基准 {bs} 帧/批(实际每批 80~1400,按素材长度/显存/临时盘定)");
            AppLogger.Info($"资源自检:空闲内存 {fr:0.#} GB / 空闲显存 {SafeRender.FreeVramText} → {tierTxt}(内存档基准 {bs} 帧/批;实际每批帧数/批数见各任务的「超分批决策」日志)");
        }
        // 预计时间:全局平均速度(已用时间 ÷ 已完成进度 → 总时长估计,再减已用 = 剩余)
        // 预计总时长初始估算:根据启用的处理项 + 每个视频的时长/帧率/分辨率,
        // 一开始就显示合理数值(偏保守,随时间慢慢对齐),不是从小变大校准
        double etaInitTotal = 0;
        // 运动模糊在缩回原尺寸后执行。超分本身仍按模型的实际放大倍率估时。
        var perfConfig = snap.PerfConfig;
        string EstimateKey(int w, int h) => VideoBatchTiming.HistoryKey(perfConfig,
            snap.ExpectStream(w, h, gpuId, fastNow, _backupEngineApproved));
        foreach (var it in items)
        {
            try
            {
                var dur = await VideoService.ProbeDurationSeconds(it.Path, cts.Token);
                var fpsS = await Task.Run(() => VideoService.ProbeFps(it.Path, cts.Token));
                double fps = double.TryParse(fpsS, NumberStyles.Float, inv, out var pf) && pf > 0 ? pf : 30;
                var (w, h) = await VideoService.ProbeSizeAsync(it.Path, cts.Token);
                dur = pv != null ? pv.Length : EstimateTrimmedDuration(it, dur);
                // 【H · 2026-09-13 / 2026-09-16 清理】顺序交给单一判据(见 VideoService.EstimateProcessSeconds 的注释):
                // 界面不再自己算"是否走新顺序"(那份判据会与管线各写一份,回退时必然漏改一处)。
                etaInitTotal += VideoService.EstimateProcessSeconds(dur, fps, w, h,
                    up, upscaleShrink1x ? shrink1xScale : scale, engine, interp, interpScale, dedupOn,
                    vdenoiseNow, snap.PostFx, SafeRender.FreeRamGB, historyKey: EstimateKey(w, h), blur: snap.Blur,
                    blurOutputScale: snap.BlurOutputScale, blurTargetFps: targetFps);
            }
            catch { etaInitTotal += 60; }
        }

        // ===== 【2026-09-21 用户要求】预览开跑前先给「预计用时」 =====
        // 用户的反馈是"预览要等很久才开始"(实测 3 秒素材跑了 532 秒)—— 等本身避免不了(预览故意按左侧
        // **完整参数真跑**,不许降档),但**"要等多久"必须提前告诉他**:否则他面对的就是一个没有任何数字的
        // 转圈。这里复用与「开始处理」完全相同的估算入口(VideoService.EstimateProcessSeconds,也就是
        // "开始前诊断卡片"用的那个),并按**本次真正跑的区间长度**折算(不是整片时长)。
        // 【为什么放在这里而不是 StartEffectPreviewAsync】这里是**参数快照读完之后**的唯一位置:
        // 估时间用的 up/interp/scale/engine/… 与马上要跑的那一次是**同一批局部变量** ⇒ 预览的"预计"
        // 与真正执行的参数不可能漂移(在别处再读一遍控件就会多出一份口径,那正是本仓库反复踩过的坑)。
        if (pv != null)
        {
            try
            {
                var it0 = pv.Item;
                double dur0 = pv.Length;                       // 只看这一段(真正的裁剪区间由处理端再夹一次)
                double fps0 = 30;
                if (double.TryParse(it0.FpsProbe, NumberStyles.Float, inv, out var pf0) && pf0 > 0) fps0 = pf0;
                var (w0, h0) = await VideoService.ProbeSizeAsync(it0.Path, cts.Token);
                double est0 = VideoService.EstimateProcessSeconds(dur0, fps0, w0, h0,
                    up, upscaleShrink1x ? shrink1xScale : scale, engine, interp, interpScale, dedupOn,
                    vdenoiseNow, snap.PostFx, SafeRender.FreeRamGB, historyKey: EstimateKey(w0, h0), blur: snap.Blur,
                    blurOutputScale: snap.BlurOutputScale, blurTargetFps: targetFps);
                if (est0 > 0.5)
                {
                    // 文案与"本阶段预计还剩"同族:说清是**这一段**的预计,别让人误当成整片
                    string note = $"预计约 {AlhPro.Core.EtaText.Duration(est0)}";
                    // 三处都要写,缺一处用户就看不到:
                    //   ① 预览页状态行 —— 立刻可见(但下一条进度消息会把它顶掉,所以还需要 ②);
                    //   ② 播放器中央的大字提示 —— 整个跑的过程中一直在(不会被进度消息覆盖);
                    //   ③ 左下角日志 —— 跑完还能回头对账("当时说预计多久、实际多久")。
                    PreviewDeckStatus($"正在生成预览({EffTime(pv.Start)} 起 {pv.Length:0.#} 秒):{note}"
                        + "(按当前参数真跑这一段,不降档;第一次还要加载引擎,可能略久)…");
                    try
                    {
                        EffectPlayerHint.Text = $"正在生成预览…\n{note}"
                            + $"\n({pv.Length:0.#} 秒素材,按左侧当前参数真跑,不降档)";
                        EffectPlayerHint.Visibility = Visibility.Visible;
                    }
                    catch { }
                    Log($"预览{note}:{pv.Length:0.#} 秒素材 · {w0}×{h0} · {fps0:0.##}fps"
                        + $" · 超分{(up ? "开" : "关")}/补帧{(interp ? interpScale + "x" : "关")}/去重{(dedupOn ? "开" : "关")};"
                        + "按与「开始处理」同一个估算函数算出,实测会随素材与设备浮动");
                }
            }
            catch { /* 估不出来就不显示:宁可只有原来那句"正在生成预览",也不给一个假数字 */ }
        }

        // 预计剩余(ETA):整体进度占比法——已用时间 ÷ 进度% → 总时长,减已用 = 剩余。
        // 优点:跨阶段(超分/补帧/编码)连续平滑,进度条到 99% 时 ETA 必然趋近 0,
        // 不会出现"补帧剩 1 分钟→超分变 8 分钟""编码 55 帧还剩 34 秒"的跳变/滞后。
        // 阶段消息解析「第 N 帧 / 共 M 帧」:用于日志步骤行(▶ 超分 中(已处理 N/M))与阶段内精细进度
        var etaRegex = new System.Text.RegularExpressions.Regex(
            @"^(?<stage>[\u4e00-\u9fffA-Za-z0-9 ]+?)\s*(?:已处理|第)\s*(?<now>\d+)\s*(?:帧|块|层)\s*/\s*共\s*(?<total>\d+)\s*(?:帧|块|层)",
            System.Text.RegularExpressions.RegexOptions.Compiled);
        string? lastLoggedStep = null;
        DateTime lastStepLogAt = DateTime.MinValue;   // 步骤行节流:500ms 内原地更新
        DateTime lastStepFileLogAt = DateTime.MinValue;   // 文件日志节流:阶段内每 30 秒补一行进度(诊断用)
        string? stepLogFull = null;                   // 当前已显示的步骤完整行([hh:mm:ss] ▶ ...)
        var taskStart = DateTime.Now;
        var taskTimer = System.Diagnostics.Stopwatch.StartNew();
        // 【F2 · 标定墙钟的归零点 —— 唯一一处(2026-09-25 修订 R1)】紧接任务起点、在 items 循环**之前**清零:
        //   · 清零 = **每任务一次**(这里),扣减 = **每任务一次**(下面的记账行),累计 = 本任务内**所有视频**的标定之和;
        //   · 上一轮任务若在"记账"前就结束(取消/异常),残留值在这里被丢弃 ⇒ 不会被扣到本次头上(扣多同样是污染);
        //   · 原来这个清零在 `VideoService.ProcessVideoAsync` 入口 = **每个视频都跑一次** ⇒ 多视频任务里
        //     视频 2 会把视频 1 刚标定的累计值消费掉丢弃,记账时 calibSeconds=0(标定墙钟照样进样本)。
        //     `VideoService.cs` 里不许再出现 `ConsumeCalibratedSeconds()`(有源断言钉住)。
        UpscaleCalibrator.ConsumeCalibratedSeconds();
        DateTime lastEtaAt = DateTime.MinValue;
        DateTime lastPanelAt = DateTime.MinValue;   // 详情面板刷新节流(防高频报告刷 UI 卡顿)
        DateTime lastSpeedAt = DateTime.MinValue;   // 近期速度样本节流
        double lastEtaShown = -1;   // 上次显示的剩余(秒):轻 EMA 平滑,只压抖动
        // 当前处理阶段键(拆帧/补帧/超分/编码):阶段切换时才允许重置上面的单调基准 ——
        // 各阶段快慢本来差一个量级(4K 任务实测编码占 9376s/总共 9806s),不重置会让 ETA 停在旧阶段的乐观值上。
        string etaStageKey = "";
        // 【K2 · 2026-09-13】当前阶段的计时起点(阶段切换时重置):用于算"当前阶段剩余",
        // 作为"本片剩余/整批剩余"的下限 —— 否则按"已用÷进度"外推会在慢阶段末尾崩到 0
        // (真机:编码阶段自己还要 3.7 分钟,本片剩余却显示 0:30)。
        DateTime etaStageStartAt = DateTime.Now;
        double etaStageStartIdle = 0;
        var timings = new VideoBatchTiming();
        string batchEtaTxt = "";
        int itemStartIdleFor = -1;      // 当前单项 ETA 归属的 progressIndex,切视频时复位平滑历史
        double itemStartIdle = 0;       // 该片开始时的累计休息秒数(算纯处理耗时要减掉)
        double lastItemEtaShown = -1;
        bool inRest = false;
        DateTime restStartAt = DateTime.MinValue;
        double idleSeconds = 0;
        // 预览:进度/日志改由预览面板显示(不刷主界面进度条 —— 那会让用户以为全片正在处理)
        IProgress<(int pct, string msg)> progress = pv != null ? pv.Progress : new Progress<(int pct, string msg)>(t =>
        {
            // ===== 兜底:整段进度刷新不许把任务带崩 =====
            // Progress<T> 的回调跑在 UI 线程,里面全是原生控件操作(改文本/进度条/滚动/面板)。
            // 实测(50 系笔记本,只开去重时必现):这里抛出的 COMException(0x80070490 找不到元素)
            // 会走全局未处理异常 → 弹"程序遇到问题"→ 界面停止更新、任务被用户关掉后报一堆假错。
            // 去重开着时日志行更多、刷新更频繁,撞上布局的窗口就更多 —— 这才是"只有开去重才出现"的原因。
            // 单点都加了保护之后仍在此处兜一层:任何一项刷新失败都只是"这次少刷一点",任务继续跑。
            try
            {
            // 【R1 · 用户要求:清盘/清理这类信息要显示在左下角日志区、并且"无感"】
            // 带 `· ` 前缀的消息在【节流 return 之前】处理:
            //   · 不会被下面那条 100ms 节流吞掉(真机确认过"本批已释放 N 帧"这类提示会被吞,用户压根没见过);
            //   · 只往日志区追加一行(与 ▶ 阶段 / ✓ 完成 同一块),不动步骤行、不动进度条、不改 pct → 不抢注意力;
            //   · 前缀是低调的 `· `,不是警告级别(不进 ⚠ 黄字那套)。
            if (t.msg.StartsWith("· ", StringComparison.Ordinal))
            {
                Log(t.msg);
                return;
            }
            // ===== 节流(修复长视频"未响应"):补帧/超分每帧都 Report,Progress<T> 不合并、
            // 每个回调都跑重活(正则+字符串+O(N²) 计数+日志重建),100k+ 帧会把 UI 线程塞死。
            // 100ms 内只刷一次界面(约 10 次/秒,足够平滑),但最后 99% 总处理(收尾不漏)。
            if (t.pct < 99.0 && Environment.TickCount64 - _lastUiTick < 100) return;
            _lastUiTick = Environment.TickCount64;
            // ===== 平滑进度:阶段内用"帧/块计数比"连续换算(修复整数取整的一顿一顿) =====
            // 消息如"超分 已处理 29/64 块"(视频超分按块报)、"补帧 第 N 帧 / 共 M 帧";
            // 换算区间与 VideoService.StageProgressPct 一致(拆帧2-5/补帧10-45/超分45-90/编码96-100),
            // 但用浮点 → 进度条每帧/每块都平滑推进,阶段切换处正好衔接(终点=下一阶段起点)。
            var em = etaRegex.Match(t.msg);
            double pctFine = t.pct;
            int emNow = 0, emTotal = 0;
            string emStage = "";
            if (em.Success)
            {
                emNow = int.Parse(em.Groups["now"].Value, inv);
                emTotal = int.Parse(em.Groups["total"].Value, inv);
                emStage = em.Groups["stage"].Value.Trim();
                // 帧号防越界分两档:
                //  · 小幅超出(≤5%,引擎段内消息偶发"已处理 76/75"的收尾误差)→ 按 M 封顶,不出现"超总数"观感;
                //  · 大幅超出 → 预估本身偏低,必须如实显示真实帧号并标注"仍在出帧"。原先一律封顶,
                //    步骤行就永远停在"917/917"一动不动 —— 这正是"看着像死机"的来源(实测有用户连续
                //    8 天在拆帧 917/917 处点强制结束,而 ffmpeg 一直在写帧、看门狗也一直在被正常喂)。
                bool overEst = false;
                if (emNow < 0) emNow = 0;
                if (emTotal < emNow)
                {
                    if (emNow <= emTotal * 1.05) emTotal = emNow;
                    else overEst = true;
                }
                string cntTxt = overEst ? $"已处理 {emNow}/{emTotal},已超预估·仍在出帧" : $"已处理 {emNow}/{emTotal}";
                // 日志显示当前步骤:实时更新最后一行(500ms 节流);文件日志=阶段首行 + 每 30 秒一行(防刷爆又可诊断)
                if (lastLoggedStep != emStage)
                {
                    lastLoggedStep = emStage;
                    stepLogFull = null;   // 新阶段:下一步走"追加"分支
                    lastStepLogAt = DateTime.MinValue;
                    lastStepFileLogAt = DateTime.MinValue;
                }
                string stepNewFull = $"[{DateTime.Now:HH:mm:ss}] ▶ {emStage} 中({cntTxt})";
                var fpsM = System.Text.RegularExpressions.Regex.Match(t.msg, @"\(目标\s*(\d+(?:\.\d+)?)\s*fps\)");
                if (fpsM.Success)
                    stepNewFull = stepNewFull[..^1] + $"·{fpsM.Groups[1].Value}fps)";
                if (stepLogFull == null || DateTime.Now - lastStepLogAt >= TimeSpan.FromMilliseconds(500))
                {
                    bool first = stepLogFull == null;
                    lastStepLogAt = DateTime.Now;
                    // 文件日志:阶段首行 + 每 30 秒补一行。原先只记首行,任务停住时整个阶段在诊断包里
                    // 只剩一条采样,无法区分"真僵死"与"慢但仍在跑"(实测有用户同一文件连卡 7 次都定位不了)。
                    // AppLogger 每行自带时间戳,故最后一条进度行的时间+帧号即冻结点。
                    if (first || DateTime.Now - lastStepFileLogAt >= TimeSpan.FromSeconds(30))
                    {
                        lastStepFileLogAt = DateTime.Now;
                        AppLogger.Info(first
                            ? $"▶ {emStage} 中({cntTxt})"
                            : $"… {emStage} 仍在进行({cntTxt})");
                    }
                    // 【包 try/catch】这几句是 UI 线程上的原生控件操作(改文本 + ScrollViewer.ChangeView),
                    // 实测会在布局繁忙时抛 COMException 0x80070490 / LayoutCycleException。崩在这里的后果不是
                    // "少刷一行日志",而是任务再也收不到界面更新、用户只看到"停住",收尾时还会报一堆找不到路径的假错。
                    try
                    {
                        // 【P2-3】日志面板折叠时只记本地步骤状态，不碰隐藏 TextBlock / 不调 ScrollViewer.ChangeView。
                        if (SuppressUiLogUpdates || LogPanelHidden(VideoLogPanel)) stepLogFull = stepNewFull;
                        else if (!first && stepLogFull != null
                            && VideoLogText.Text.EndsWith(stepLogFull, StringComparison.Ordinal))
                        {
                            // 原地替换最后一行(实时进度,不刷屏)
                            VideoLogText.Text = VideoLogText.Text.Substring(0, VideoLogText.Text.Length - stepLogFull.Length) + stepNewFull;
                        }
                        else
                        {
                            // 同样"一次赋值":先拼好、裁好,只改一次 Text(理由见 Log() 里的说明)
                            var snext = (VideoLogText.Text == "日志:等待任务..." ? "" : VideoLogText.Text + "\n") + stepNewFull;
                            var stepLines = snext.Split('\n');
                            if (stepLines.Length > 200) snext = string.Join("\n", stepLines.Skip(80)) + "\n";
                            VideoLogText.Text = snext;
                            ScrollLogToBottomDeferred();
                        }
                    }
                    catch (Exception ex) { NoteUiRefreshFailure("步骤行刷新/自动滚动", ex); }
                    stepLogFull = stepNewFull;
                }
                if (emTotal > 0)
                {
                    // 比例封顶 1.0:emNow 现在允许如实超出 emTotal(见上方 overEst),不封顶会让
                    // 超分段的 pctFine 冲到 100 以上(45+45×1.3=103.5)污染进度条。文字如实、比例封顶。
                    double ratio = Math.Min(1.0, (double)emNow / emTotal);
                    // 【区间来自 Core.ProgressBands】原先这里按阶段名硬编码(补帧 10+35、超分 45+45…),
                    // 与 VideoService / EngineService 各写一份 —— 用户反馈"补帧才完成、条就快到后面去了"
                    // 正是这几份不一致 + 权重与真实耗时脱节造成的。现在只有一份判据。
                    double fine = AlhPro.Core.ProgressBands.OfStageName(emStage) is var (fLo, fHi) && fHi > fLo
                        ? fLo + (fHi - fLo) * ratio
                        : -1;
                    // 动态调整超分和补帧的先后顺序时，以实际阶段上报值为准，只补小数精度。
                    if (fine >= 0 && Math.Abs(fine - t.pct) <= 1) pctFine = fine;
                }
            }
            // 阶段结束消息(不含"第N/共M"):把当前步骤行就地转成 "✓ 完成语",不再停留在旧数字
            if (!em.Success && lastLoggedStep != null && stepLogFull != null
                && (t.msg.Contains("完成", StringComparison.Ordinal)
                    || t.msg.StartsWith("去重", StringComparison.Ordinal)
                    || t.msg.StartsWith("已拆出", StringComparison.Ordinal)
                    || t.msg.StartsWith("压缩编码器:", StringComparison.Ordinal)))
            {
                string doneFull = $"[{DateTime.Now:HH:mm:ss}] ✓ {t.msg}";
                // 同"步骤行刷新":UI 原生操作必须包起来(见上面那段注释与 NoteUiRefreshFailure)
                try
                {
                    if (!LogPanelHidden(VideoLogPanel))
                    {
                        if (VideoLogText.Text.EndsWith(stepLogFull, StringComparison.Ordinal))
                            VideoLogText.Text = VideoLogText.Text.Substring(0, VideoLogText.Text.Length - stepLogFull.Length) + doneFull;
                        else
                        {
                            VideoLogText.Text = (VideoLogText.Text == "日志:等待任务..." ? "" : VideoLogText.Text + "\n") + doneFull;
                            ScrollLogToBottomDeferred();
                        }
                    }
                }
                catch (Exception ex) { NoteUiRefreshFailure("阶段完成行刷新/自动滚动", ex); }
                stepLogFull = doneFull;
                lastLoggedStep = null;   // 下一阶段重新出现步骤行
            }
            // 整体进度 = (已完成数 + 当前视频内部进度) / 当前剩余总数;
            // 暂停删除未处理项后,已完成数不变、剩余变少 → 进度条直接跳变更新
            // items 就是本批要处理的视频(items ⊆ _videos),故去掉 && _videos.Contains(否则每帧 O(N²),长时间无响应)。
            int done = items.Count(IsItemDone);
            int active = items.Count(it => !IsItemDone(it));
            var overall = done + active > 0
                ? Math.Min(100.0, (done + pctFine / 100.0) / (done + active) * 100.0)
                : pctFine;
            VideoProgress.Value = Math.Max(VideoProgress.Value, overall);   // 浮点:无取整平台
            VideoStatus.Text = (done + active > 0 ? $"({done + 1}/{done + active}) {t.msg}" : t.msg) + batchEtaTxt;
            // 去重关键信息由"阶段结束消息转写"(上方"完成"匹配)统一写入日志区,避免重复显示两行
            // 当前视频的列表项进度条 + 状态小字 + 预计剩余时间
            if (progressIndex < items.Length)
            {
                var it = items[progressIndex];
                it.Progress = Math.Max(it.Progress, pctFine);
                it.StatusText = t.msg;
                var now = DateTime.Now;
                // 休息计时:进入休息记起点,恢复时把休息时长计入 idle(ETA 只算纯处理时间)
                if (t.msg.Contains("休息", StringComparison.Ordinal))
                {
                    if (!inRest) { inRest = true; restStartAt = now; }
                }
                else if (inRest)
                {
                    idleSeconds += (now - restStartAt).TotalSeconds;
                    inRest = false;
                }
                var workElapsed = (now - taskStart).TotalSeconds - idleSeconds;
                // ETA 专用单调进度:分母固定=总视频数(完成/切换不回退,杜绝 100→50 的回退闪动),封顶 99.9
                int doneAll = items.Count(IsItemDone);
                double etaProgress = Math.Min(99.9,
                    (doneAll + t.pct / 100.0) / Math.Max(1, items.Length) * 100.0);
                double initRemain = etaInitTotal - workElapsed;   // 初始估算的剩余(偏保守,线性递减)
                // ===== 【K2】当前阶段剩余(整片剩余的下限)=====
                // 阶段切换(如 超分→编码)是【合法跳变】:进度占比法在慢阶段会把剩余"追认"上去,
                // 此时重置单调基准(只认得出阶段才重置,空串不动,避免个别消息反复清零)。
                // 注意这段【不放在下面的 1 秒节流里】:"本片剩余"也要用它当下限,必须在外层作用域可见;
                // 顺带让阶段切换的检测不受 1 秒节流影响(更及时)。
                {
                    var stageKeyNow = EtaStageKey(t.msg);
                    if (stageKeyNow.Length > 0 && stageKeyNow != etaStageKey)
                    {
                        etaStageKey = stageKeyNow;
                        lastEtaShown = -1;
                        lastItemEtaShown = -1;
                        // 【K2】新阶段:重置"本阶段剩余"的计时起点(阶段切换是合法的基准重置点)
                        etaStageStartAt = now;
                        etaStageStartIdle = idleSeconds;
                    }
                }
                double stageRemain = 0;
                {
                    var (lo, hi) = StageSpanOf(etaStageKey);
                    if (hi > lo && pctFine >= lo)
                    {
                        double ratio = Math.Clamp((pctFine - lo) / (hi - lo), 0, 1);
                        double stageNet = (now - etaStageStartAt).TotalSeconds - Math.Max(0, idleSeconds - etaStageStartIdle);
                        stageRemain = AlhPro.Core.EtaText.StageRemainingSeconds(ratio, stageNet);
                    }
                }
                // ===== ETA:整体进度占比(main 方案,跨阶段平滑,无跳变) =====
                // 已用时间 ÷ 进度% → 总时长,再减已用 = 剩余。补帧→超分→编码换阶段时,
                // 进度占比连续(pct 不回退),ETA 单调下降,不会出现"补帧 1 分钟→超分 8 分钟"的跳变;
                // 即阶段快慢差异已经折算进进度里(慢阶段进度走得慢 → ETA 自然变大,符合真实)。
                // 休息时间已从 workElapsed 剔除。
                if (now - lastEtaAt >= TimeSpan.FromSeconds(1))
                {
                    lastEtaAt = now;
                    double remain;
                    if (etaProgress >= 1.0 && workElapsed > 3)
                    {
                        remain = workElapsed * (100.0 / etaProgress - 1.0);
                    }
                    else
                    {
                        remain = initRemain;
                    }
                    // 轻平滑:70% 真实 + 30% 历史(偏重真实,避免"编码快结束还显示 34 秒"的滞后)
                    if (lastEtaShown > 0 && remain > 0)
                        remain = 0.7 * remain + 0.3 * lastEtaShown;
                    // 单调(同阶段内只许变小)+ 【K2 硬下限】(整片剩余 ≥ 当前阶段剩余)——
                    // 规则抽到 Core.EtaText.ClampWholeRemaining(有单测)。下限优先于单调:
                    // 阶段还要几分钟是实测的确定信息,不能被"只许变小"这个观感优化压死。
                    remain = AlhPro.Core.EtaText.ClampWholeRemaining(remain, stageRemain, lastEtaShown);
                    lastEtaShown = remain;
                    batchEtaTxt = done + active > 1 && remain > 5
                        ? $" · 整批剩余 {FormatTime(remain)}"
                        : "";
                }
                else if (etaProgress < 2 && initRemain > 8 && workElapsed > 3)
                {
                    // 早期(进度<2%)没有帧数消息:用初始估算线性递减展示;同样只许减小
                    double remain = initRemain;
                    remain = AlhPro.Core.EtaText.ClampWholeRemaining(remain, 0, lastEtaShown);
                    lastEtaShown = remain;
                    batchEtaTxt = done + active > 1 && remain > 5 ? $" · 整批剩余 {FormatTime(remain)}" : "";
                }
                // ===== 本片剩余:只算当前这一个视频 =====
                // 用片内进度 pctFine 与该片自己的 StartTime,并减掉该片开始之后累计的降温休息时间。
                if (progressIndex != itemStartIdleFor)
                {
                    itemStartIdleFor = progressIndex;
                    itemStartIdle = idleSeconds;
                    lastItemEtaShown = -1;
                }
                if (it.IsProcessing && pctFine >= 1.0)
                {
                    double itemElapsed = (now - it.StartTime).TotalSeconds
                        - Math.Max(0, idleSeconds - itemStartIdle);
                    if (itemElapsed > 3)
                    {
                        double itemRemain = itemElapsed * (100.0 / Math.Min(99.9, pctFine) - 1.0);
                        if (lastItemEtaShown > 0 && itemRemain > 0)
                            itemRemain = 0.7 * itemRemain + 0.3 * lastItemEtaShown;
                        // 【K2】单调 + 硬下限:本片剩余同样不得低于"当前阶段剩余"(与整批同一规则、同一函数)——
                        // 真机 问题:编码阶段还有 3.7 分钟,本片剩余却显示 0:30。
                        itemRemain = AlhPro.Core.EtaText.ClampWholeRemaining(itemRemain, stageRemain, lastItemEtaShown);
                        lastItemEtaShown = itemRemain;
                        it.EtaText = itemRemain > 5 ? "本片剩余 " + FormatTime(itemRemain) : "";
                    }
                }
            }
            // 任务详情面板(节流:每帧报告只取 500ms 一次,防高频刷新拖慢界面)
            if (DateTime.Now - lastPanelAt >= TimeSpan.FromMilliseconds(500))
            {
                lastPanelAt = DateTime.Now;
                UpdateTaskPanel(t.msg);
            }
            SafeRender.ApplyRestUi(VideoStatus, CancelBtn, t.msg);   // 休息时:黄字加粗;「跳过休息」是窗口底部那个专用按钮 —— 本面板的取消按钮不变文案(2026-09-23 按实现校正:ApplyRestUi 根本不用 cancelBtn)
            }
            catch (Exception ex) { NoteUiRefreshFailure("任务进度刷新(整体)", ex); }
        });

        _failReasons.Clear();   // 本次任务的失败原因,清空重来
        var outputFiles = new System.Collections.Generic.List<string>();   // 本次成功生成的输出文件(弹窗高亮用)
        // 【P2-3】隐藏日志面板不再做任何 TextBlock 写入（日志只落文件）。
        if (!LogPanelHidden(VideoLogPanel)) VideoLogText.Text = "";
        // GPU 型号(按引擎真实 -g 编号取;不能用注册表标签按引擎 id 索引——双卡机上顺序相反)
        string gpuName = "";
        try { gpuName = GpuInfo.GetEngineDeviceName(gpuId); } catch { }
        string devStr = gpuId >= 0 ? (gpuName.Length > 0 ? gpuName : $"GPU {gpuId}") : "CPU (软件计算)";
        Log($"开始处理:共 {items.Length} 个视频,计算设备:{devStr},版本:v{UpdateChecker.CurrentVersion}");
        Log($"输出设置:编码格式={(snap.CodecIdx == 1 ? "H.265" : "H.264")},封装={(snap.FormatIdx == 1 ? "MKV" : "MP4")}," +
            $"码率={AlhPro.Core.VideoQualityPolicy.LabelStored(qualityNow)}," +
            $"静音={(muteNow ? "是" : "否")}");
        // 去重人类可读描述(严格消费快照，避免与实际处理不一致)
        string dedupDesc = dedupOn
            ? dedupModel == 3
                ? "手动-" + (dedupAlgo switch
                {
                    3 => $"内容帧率采样 {contentFpsNow:0.##}fps" + (phaseAlignNow ? "+相位对齐" : ""),
                    2 => $"帧差+SSIM(快筛{dedupSadThr:0.0}/相似{dedupSsimThr:0.000})" + (manualProtectNow ? "+微动防线" : ""),
                    1 => $"变化阈值 {dedupThreshold:0.000}",
                    _ => $"重复帧检测(判线{dedupHi}/{dedupLo} 比例{dedupFrac:0.00})",
                })
                : dedupModel switch
                {
                    1 => $"智能(策略{new[] { "均衡", "激进", "保守" }[Math.Clamp(dedupSmartModeNow, 0, 2)]})",
                    2 => $"动漫-一拍{animeHoldN:0.##}" + (phaseAlignNow ? "+相位对齐" : ""),
                    _ => "关",
                }
            : "关";
        Log($"▶ 参数:设备={devStr} | " +
            $"超分={(up ? $"开({EngineService.EngineLabel(engine)}·{AlhPro.Core.RealCugan.DisplayOrSelf(model)}·{scaleLabel})" : "关")}" + " | " +
            $"补帧={(interp ? $"{interpModel}·{interpScale}x{(tta ? "·TTA" : "")}·时间步{(timeStep ?? 0):0.00}" : "关")} | " +
            $"去重={dedupDesc} | " +
            $"转场识别={(sceneCut != null ? $"{sceneCut.Threshold:0.00}" : "关")} | " +
            $"目标帧率={(targetFps is > 0 ? $"{targetFps:0.##}fps" : "随倍率")} | " +
            $"输出基准=真实时间轴(原帧率×倍率)(内置) | " +
            $"兼容模式={(fastNow ? "开" : "关")} | " +
            $"平滑时间轴=开(内置) | " +
            $"VFR=自动({(items.Any(i => i.IsVfr) ? "检测到可变帧率" : "未检测到")};内置)");
        var trimmedCount = items.Count(i => i.IsTrimmed);
        if (trimmedCount > 0)
            Log($"裁剪:{trimmedCount} 个视频已应用裁剪范围(导出为裁剪后内容)");
        var postList = new System.Collections.Generic.List<string>();
        if (postSP > 0) postList.Add($"锐化{postSP}");
        if (postCL > 0) postList.Add($"清晰{postCL}");
        if (postUM > 0) postList.Add($"钝化蒙版{postUM}");
        if (postDT > 0) postList.Add($"保留细节{postDT}");
        if (postEdge > 0) postList.Add($"边缘增强{postEdge}");
        if (postList.Count > 0) Log("后处理:" + string.Join(",", postList));

        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                progressIndex = i;

                // 暂停门控:暂停时停在这里,点「恢复」立即续上;取消会从这里抛出
                await runPause.WaitAsync(cts.Token);
                // 暂停期间被删除的项目:直接跳过,不再处理
                if (!_videos.Contains(item))
                {
                    Log($"  已跳过:{item.Name}(暂停时已从列表删除)");
                    continue;
                }

                // 降温休息(每小时/温度墙):处理下一个视频前检查
                await SafeRender.RestIfDueAsync(i * 100 / Math.Max(1, items.Length), progress, cts.Token);
                item.SetProcessing(true);
                item.Progress = 0;
                item.StatusText = "等待处理...";
                cts.Token.ThrowIfCancellationRequested();
                // 【2026-09-16 用户实测:文件名与实际不符】原来只写**所选**倍率,而开了「指定帧率」时
                // 处理端会把它自动抬高以凑够帧数(实测:选 2x、目标 60fps ⇒ 实际按 3x 跑),
                // 于是文件名写着"补帧2x",成片其实是 3x —— 对账时看不出真相。
                // 这里用**与处理端同一个判据**(VideoPipeline.InterpScaleForTargetFps)算出生效倍率:
                // 两者不同时都写出来(`补帧2x(自动3x)`),不静默改写用户的选择,也不再留假信息。
                int effScaleForName = interpScale;
                if (interp && targetFps is > 0)
                {
                    try
                    {
                        double srcFpsForName = 0;
                        if (double.TryParse(item.FpsProbe, NumberStyles.Float, CultureInfo.InvariantCulture, out var fp0) && fp0 > 0)
                            srcFpsForName = fp0;
                        effScaleForName = AlhPro.Core.VideoPipeline.InterpScaleForTargetFps(
                            targetFps.Value, srcFpsForName, srcFpsForName,
                            snap.IsV4Model);   // 与处理端同一判据(来自快照，不二次回读控件)
                    }
                    catch { effScaleForName = interpScale; }
                }
                // 【2026-09-16 用户反馈】指定了「输出帧率」时,名字里**只写帧率、不写倍率**:
                // 那个倍率只是为了凑到目标帧率而算出来的**内部中间量**(60fps 用 3x),写进文件名既误导又啰嗦。
                // 旧写法还会叠成三段重复 —— 真机实测(09-16 19:18 那次,指定 60fps)生成的名字是
                // 「…_补帧2x(自动3x)_rife413_60fps.mp4」。现在 = 「…_补帧60fps_rife413.mp4」。
                // 没指定帧率时才写实际倍率(与旧行为逐字一致)。
                string interpLabelForName = targetFps is > 0
                    ? $"{targetFps.Value:0.##}fps"
                    : (effScaleForName != interpScale ? $"{interpScale}x(自动{effScaleForName}x)" : $"{interpScale}x");
                var suffix = (up ? $"_超分{scaleLabel}_{UpscaleView.ModelShort(engine)}" : "")
                    + (interp ? $"_补帧{interpLabelForName}_{UpscaleView.ModelShort(interpModel)}" : "")
                    + (dedupOn ? DedupSuffix(dedupModel, dedupAnimeThr, contentFpsNow, animeHoldN) : "")
                    + (snap.Blur.Active ? $"_运动模糊_{(snap.Blur.HighQuality ? "RIFE" : "ALHFrame")}" : "")
                    + (sceneCut != null ? "_转场" : "");
                var outExt = outExtNow;
                var outName = Path.GetFileNameWithoutExtension(item.Path) + suffix + outExt;
                // 输出路径过长自动缩短(Windows 260 字符限制:中文文件名+长后缀+深目录会静默失败)
                try
                {
                    var full = Path.Combine(baseDir, outName);
                    if (full.Length > 220)
                    {
                        // 截断文件名部分(保留后缀与关键信息),如原素材名超过 120 字符则截断
                        var baseName = Path.GetFileNameWithoutExtension(item.Path);
                        if (baseName.Length > 80)
                        {
                            var shortBase = baseName[..80];
                            outName = shortBase + suffix + outExt;
                            Log($"⚠ 输出文件名过长,已缩短素材名({baseName.Length} 字符→80),避免路径超限失败");
                        }
                        // 仍超:再截断 suffix(去掉非关键部分)
                        if (Path.Combine(baseDir, outName).Length > 220 && suffix.Length > 40)
                        {
                            // 保留补帧标记(指定帧率时写帧率、否则写倍率)与超分,去掉其他
                            outName = Path.GetFileNameWithoutExtension(item.Path)[..Math.Min(50, Path.GetFileNameWithoutExtension(item.Path).Length)]
                                + (interp ? (targetFps is > 0 ? $"_补帧{targetFps.Value:0.##}fps" : $"_补帧{interpScale}x") : "")
                                + (up ? $"_超分" : "") + outExt;
                            Log("⚠ 输出文件名仍过长,已最短化(带补帧/超分标记)");
                        }
                    }
                }
                catch { }
                // 预览:输出到临时目录(baseDir 已切到 %TEMP%\ALHPro\preview),文件名带时间戳,跑完由界面删除
                var outPath = pv != null
                    ? Path.Combine(baseDir, $"preview_{Guid.NewGuid():N}{outExtNow}")
                    : Path.Combine(baseDir, outName);
                string? committedPath = null;
                VideoRunReport? report = null;
                Log($"→ ({i + 1}/{items.Length}) {item.Name}");
                Log($"   计划输出 → {outPath}");
                // 暂停等待:暂停时停在「当前批次/段」之间(几秒~十几秒),恢复立即续上;取消可从中退出
                Task PauseWaitAsync() => runPause.WaitAsync(cts.Token);
                // 单个视频完整处理(局部函数:「去重帧过少,仍要进行」时用 allowFew 跳过保护重跑)
                async Task ProcessOneAsync(bool allowFew, double? tStart, double? tEnd, double? itemFps)
                {
                    // 【必须在后台线程上跑整条流水线 —— 修"阶段中间短暂未响应"】
                    // 原先这里是 `await VideoService.ProcessVideoAsync(...)` 直接调用:RunBtn_Click 是 async void,
                    // 所以它带着 UI 线程上下文;而 ProcessVideoAsync 内部 131 处 await 里只有 28 处写了
                    // ConfigureAwait(false) —— 于是剩下 ~100 处续体【全部回到 UI 线程】执行。
                    // 而阶段切换处恰好都是重活:清源帧/中间帧目录(逐文件 File.Delete)、
                    // Directory.EnumerateFiles(...).Count() 数万帧、Directory.Delete(workDir, true)…
                    // 表现就是"补帧完换超分等中间操作短暂未响应"(真机日志的 [临时清理] 正落在这个位置;
                    // 5080 帧那种任务里这一段会明显停住)。
                    // 放到线程池后:进度仍靠 IProgress 回报(Progress<T> 自带回 UI 线程),界面刷新不受影响;
                    // await 之后的 item.StatusText 等 UI 赋值仍在 UI 线程执行(ProcessOneAsync 自身带 UI 上下文)。
                    outPath = await Task.Run(() => VideoService.ProcessVideoAsync(item.Path, outPath,
                        engine, model, scale, up, interp, itemFps, interpScale, targetFps,
                        dedupOn ? dedupModel : 0, dedupThreshold, interpModel, sceneCut, timeStep, tta,
                        // 预览:只处理 [起点, 起点+长度] 这一段(按素材原始时间轴,与列表里的全片裁剪无关)
                        pv != null ? pv.Start : tStart,
                        pv != null ? pv.Start + pv.Length : tEnd,
                        gpuId,
                        outWidth, outHeight,
                        progress, cts.Token,
                        dedupAlgo: dedupAlgo, dedupHi: dedupHi, dedupLo: dedupLo, dedupFrac: dedupFrac,
                        dedupSadThr: dedupSadThr, dedupSsimThr: dedupSsimThr, dedupPanThr: dedupPanThr,
                        dedupPanOn: dedupPanOn, dedupAnimeThr: dedupAnimeThr,
                        dedupSmartMode: dedupSmartModeNow,
                        motionCompDedup: false,
                        dedupOnlyTrueHold: false,
                        manualProtectSmallMotion: manualProtectNow,
                        phaseAlign: phaseAlignNow,
                        // 输出帧率基准:下拉已于 2026-09-15 删除,固定"真实时间轴插值" ⇒ fpsMode 恒为 2
                        // (原 FpsBaseCombo 的另一个档"匀速帧速率插值"= fpsMode 1,会破坏原片定格节奏,已取消)
                        fpsMode: fpsBaseNow,
                        contentFps: contentFpsNow,
                        animeHoldN: animeHoldN,
                        tempoResample: false,   // 节奏重采样(实验)已下线:用标准补帧(同一引擎、更快、同样平滑)
                        postSharpen: postSP, postClarity: postCL,
                        postUsm: postUM, postDetail: postDT,
                        postDeblur: postDB,
                        postAa: postAA,
            postEdge: postEdge,
                        mute: muteNow,
                        // 【2026-09-21 果冻修复已删】原先这里还传 `postMotionBlur: mblurNow, postDeshake: deshakeNow`。
                        videoDenoise: vdenoiseNow,
                        denoiseKind: denoiseKindNow,
                        quality: qualityNow,
                        fastMode: fastNow,
                        smoothTimeline: smoothTimelineNow,   // 【S3】平滑时间轴:统一输出帧率 + 场景切换对齐
                        upscaleShrink1x: upscaleShrink1x,                        codecPref: codecNow,
                        anime4k1x: anime4k1x,
                        customBitrateMbps: bitrateNow,
                        // 可变帧率(VFR)拆帧:固定"自动"(面板已删)= 加入列表时已探测(IsVfr),是 VFR 素材就
                        // 按原节奏逐帧提取(时间轴保真);普通素材无影响。**没有"不启用"这个入口了**。
                        vfrPassthrough: vfrSnapshot[item],
                        // 预览:允许帧数偏少(3 秒本来就少,不该被"去重后帧太少"的防删光保护拦下)
                        allowFewFrames: allowFew || pv != null,
                        // 预览不接受暂停:传 null 直接跳过暂停等待点
                        // 备用引擎(ONNX)慢 20~60 倍 ⇒ 必须本人点过「用备用引擎继续」才许降级(m11897)
                        backupUpscaleApproved: _backupEngineApproved,
                        askBackupEngine: _backupEngineApproved ? null :
                            (title, reason) => AskBackupEngineAsync(title, reason, pv?.Token ?? default),
                        onOutputCommitted: path => committedPath = path,
                        onReport: value => report = value,
                        motionBlur: snap.Blur,
                        requestedBlurGpu: snap.RequestedGpu,
                        onTiming: timings.Add,
                        pauseWait: pv != null ? null : PauseWaitAsync));
                    // 预览:成片直接交回预览面板播放 —— 不标完成、不自动移除、不写列表状态
                    // (全片处理的那套收尾全在 else 分支里,逐字未改)
                    // ⚠ 这里【不要】再 Report 进度:Progress 回调是投递到 UI 队列异步执行的,
                    //   它会在预览面板写好"✓ 预览已就绪(…MB · 用时 …秒)"之后才跑,把好信息覆盖掉(已真机复现)。
                    if (pv != null)
                    {
                        pv.Done.TrySetResult(new PreviewResult(outPath, report?.SourceColorSummary));
                    }
                    else
                    {
                    item.Progress = 100;
                    item.StatusText = "✓ 完成";
                    item.EtaText = "";   // 完成时清空预计时间
                    item.IsDone = true;   // 完成后项目变灰,默认不再重复处理
                    ScheduleAutoRemove(item);   // 设置开启时:3 秒后自动删除该项目
                    RefreshVideoProgress(items, $"完成 {item.Name}");
                    // 输出信息:帧率 / 分辨率 / 大小(去重结果用简短版,蓝色小字不截断;细节见日志)
                    try
                    {
                        // 注:ProbeVideoInfoAsync 内部已经是 return await Task.Run(...),本身不堵 UI 线程,无需再包一层
                        var outInfo = await VideoService.ProbeVideoInfoAsync(outPath, cts.Token);
                        var mb = new FileInfo(outPath).Length / 1048576.0;
                        var dedupShort = report?.DedupShort;
                        var dedupNote = report?.DedupReport;
                        item.OutputInfo = $"输出:{outInfo} · {mb:0.0} MB" +
                            (dedupShort != null ? $" · {dedupShort}" : "");
                        if (dedupNote != null) Log($"  {dedupNote}");   // 完整细节写入日志区,不再一闪而过
                        // 【2026-09-16 用户裁决:不再显示「含全黑片段 / 黑场自检」】
                        // 素材本来就会有黑幕、夜景、淡入淡出 —— 在列表项上挂 ⚠ 会把正常素材说成出错
                        // (用户原话:「有些人视频里面就是会有黑幕」)。事实仍由 VideoService 记一条**信息行**,
                        // 但界面不再把它当异常提示、也不再要求用户导出诊断包。
                    }
                    catch { }
                    UpdateTaskPanel("完成", finished: true);
                    outputFiles.Add(outPath);   // 记录成功输出(弹窗高亮/列名用)
                    Log($"  ✓ {Path.GetFileName(outPath)}");
                    Log($"    计算设备:{devStr} · 压缩编码器:{report?.EncoderInfo}");
                    okCount++;
                    }   // ← if (pv != null) / else 的收尾(预览分支不走到这里)
                }
                double? tStart = null, tEnd = null, itemFpsNow = inFps;
                try
                {
                    // 每个视频独立应用自己的裁剪范围
                    // 0.1s 阈值改 0.02:用户短裁剪(如去片尾 50ms)不再静默失效;Duration 未加载完时,
                    // 只要有 TrimEnd 值就用(否则 tEnd 被静默置 null → 结束裁剪失效——用户实测)。
                    tStart = item.TrimStart > 0.02 ? item.TrimStart : null;
                    tEnd = (item.TrimEnd > 0.02 && item.TrimEnd < (item.Duration > 0 ? item.Duration - 0.02 : double.MaxValue))
                        ? item.TrimEnd : null;
                    // 多视频:按所选「视频帧率」模式取值——模式2(单独调整)才用右侧保存的 CustomFps;
                    // 模式0(默认)用各视频原帧率;模式1(偏移)用原帧率+偏移。
                    // (之前 CustomFps 始终优先:切回「默认帧率」后仍被旧值覆盖,模式语义不干净)
                    if (interp && useListFps)
                    {
                        double sourceRate = 0;
                        if (fpsMode == 1)
                        {
                            var probe = await Task.Run(() => VideoService.ProbeFps(item.Path, cts.Token));
                            AlhPro.Core.FfprobeFps.TryParsePositiveFinite(probe, out sourceRate);
                        }
                        itemFpsNow = MotionBlurRouting.ListInputFps(fpsMode, sourceRate, fpsOffset, customFpsSnapshot[item]);
                    }
                    try
                    {
                        await ProcessOneAsync(false, tStart, tEnd, itemFpsNow);
                    }
                    catch (DedupTooStrongException ex) when (pv == null)
                    {
                        if (!await AskDedupTooStrongAsync(ex.Message)) throw;
                        Log("⚠ 用户确认「仍要进行」:跳过防删光保护继续处理");
                        await ProcessOneAsync(true, tStart, tEnd, itemFpsNow);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // 计划路径可能已由其他程序占用，界面从不删除它。只有本次提交的文件才算成功。
                    if (committedPath != null && File.Exists(committedPath))
                    {
                        outPath = committedPath;
                        AppLogger.Error($"视频收尾出错,但成片已产出并保留: {item.Name}(成片未被删除)", ex);
                        if (pv != null)
                        {
                            Log($"  ⚠ 收尾出错,但预览成片已产出:{ex.Message}");
                            pv.Done.TrySetResult(new PreviewResult(outPath, report?.SourceColorSummary));
                            return;
                        }
                        long doneBytes = 0;
                        try { doneBytes = new FileInfo(outPath).Length; } catch { }
                        item.Progress = 100;
                        item.StatusText = "✓ 完成(收尾告警)";
                        item.EtaText = "";
                        item.IsDone = true;
                        ScheduleAutoRemove(item);
                        item.OutputInfo = $"输出:{Path.GetFileName(outPath)}"
                            + (doneBytes > 0 ? $" · {doneBytes / 1048576.0:0.0} MB" : "")
                            + " · 收尾有告警(成片已保留)";
                        RefreshVideoProgress(items, $"完成 {item.Name}");
                        UpdateTaskPanel("完成", finished: false);
                        outputFiles.Add(outPath);
                        Log($"  ✓ {Path.GetFileName(outPath)}(收尾告警,成片已保留)");
                        Log($"    ⚠ {ex.Message}");
                        okCount++;
                        continue;
                    }
                    AppLogger.Error($"视频处理失败: {item.Name}", ex);
                    string uiMsg = DescribeFailureForUi(ex);
                    if (pv != null)
                    {
                        // 预览:错误交回预览面板显示(无硬编短提示会带上完整 CPU 软编指引)
                        pv.Done.TrySetException(UiFailureException(ex));
                        return;
                    }
                    item.StatusText = "✗ 失败";
                    Log($"  ✗ 失败:{uiMsg}");
                    _failReasons.Add($"{item.Name}: {uiMsg}");
                    // 【2026-11-25】临时盘放不下时,用户最需要的是「往哪降」而不是一段长日志:
                    // 把结论顶到状态栏(细节仍在日志区),别再让「开始」变成一个立刻失败的动作。
                    if (uiMsg.Contains("NVIDIA 显卡驱动太旧", StringComparison.Ordinal))
                        VideoStatus.Text = "失败:显卡驱动太旧 —— 更新 NVIDIA 驱动后重试(日志里有原话)";
                    else if (uiMsg.StartsWith("临时磁盘空间不足", StringComparison.Ordinal))
                        VideoStatus.Text = "失败:临时盘放不下这个视频 —— 日志区给了几条更省空间的路线(关超分 / 关补帧),改完再试";
                    else if (uiMsg.Contains(AlhPro.Core.CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(
                                 AlhPro.Core.HwEncoderRecoveryOutcome.NoEncoderAvailable), StringComparison.Ordinal))
                        VideoStatus.Text = "失败:未找到可用的硬件编码器 —— 可在设置中开启 CPU 软编后重试(完整指引见结果窗)";
                    failCount++;
                }
            }
            // 预览:到此为止 —— 不刷主界面进度条、不写"最近一次任务摘要"、不记 ETA 经验库、不弹「处理完成」结果窗。
            // (finally 照样会跑:复位 _running/释放 cts/还原该项在列表里的显示状态)
            if (pv != null) return;
            VideoProgress.Value = 100;
            VideoStatus.Text = $"完成 {okCount} 个";
            var taskSpan = taskTimer.Elapsed;
            Log($"任务结束:成功 {okCount},失败 {failCount},耗时 {(int)taskSpan.TotalMinutes}分{taskSpan.Seconds}秒,输出 {outputFiles.Count} 个文件");
            // 写入"最近一次任务摘要"(诊断包带上,快速定位全黑画面/补帧/编码等问题,不用在超长日志里翻)
            try
            {
                var summary = new System.Text.StringBuilder();
                summary.AppendLine($"ALH Pro 视频任务 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                summary.AppendLine($"结果:成功 {okCount},失败 {failCount},耗时 {taskSpan.TotalSeconds:0.#}s,输出 {outputFiles.Count} 个");
                foreach (var it in items)
                {
                    try
                    {
                        summary.AppendLine($"  文件: {System.IO.Path.GetFileName(it.Path)}");
                        summary.AppendLine($"    状态: {it.StatusText}");
                        if (it.OutputInfo != null && it.OutputInfo.Length > 0) summary.AppendLine($"    输出: {it.OutputInfo}");
                    }
                    catch { }
                }
                if (_failReasons.Count > 0)
                {
                    summary.AppendLine("失败原因:");
                    foreach (var r in _failReasons) summary.AppendLine("  · " + r);
                }
                AppLogger.WriteTaskSummary(summary.ToString());
            }
            catch { }
            // 耗时经验库:全部成功才算有效样本(失败会扭曲每帧成本),记录"秒/帧"(按面积归一)。
            // 流式编码与推理重叠。文件流程的编码由服务层单独计时，标定与休息均不进入估算。
            double encSeconds = timings.FileEncoderSeconds;
            double calibSeconds = UpscaleCalibrator.ConsumeCalibratedSeconds();
            double processSeconds = Math.Max(0, taskSpan.TotalSeconds - encSeconds - calibSeconds - idleSeconds);
            AppLogger.Info(timings.Describe(taskSpan.TotalSeconds, calibSeconds));
            if (timings.StreamCount > 0) processSeconds = Math.Max(0, timings.StreamSeconds - idleSeconds);
            if (okCount == items.Length && failCount == 0 && processSeconds > 10
                && MotionBlurRouting.RecordedHistoryKey(perfConfig, timings, okCount) is { } perfKey)
            {
                // 只统计实际处理区间。导出后不再整片探测，避免把裁剪样本当成整片训练。
                int totalFramesEst = (int)timings.SourceFrames;
                double avgAreaN = timings.AverageArea;
                PerfMemory.Record(perfKey, processSeconds, totalFramesEst, avgAreaN);
                AppLogger.Info($"ETA 经验库:记录配置[{perfKey}] 处理阶段实测 {processSeconds:0} 秒/{totalFramesEst} 帧({(timings.StreamCount > 0 ? "含并行编码" : $"已排除独立编码 {encSeconds:0} 秒")},加权面积 {avgAreaN:0.##}) → {processSeconds / totalFramesEst / Math.Max(0.25, avgAreaN):0.###} 秒/帧");
            }
            TaskSummary.Text = failCount > 0
                ? $"完成:成功 {okCount} 个,失败 {failCount} 个"
                : $"✓ 全部完成({okCount} 个视频)";
            await ShowResultAsync(okCount, failCount, baseDir, outputFiles);
        }
        catch (OperationCanceledException) when (pv == null)
        {
            VideoStatus.Text = "已取消";
            Log($"⚠ 已取消:成功 {okCount},失败 {failCount},未处理 {Math.Max(0, _taskTotalCount - okCount - failCount)} 个");
            TaskSummary.Text = $"已取消:成功 {okCount} 个,失败 {failCount} 个,未处理 {Math.Max(0, _taskTotalCount - okCount - failCount)} 个";
        }
        }
        catch (OperationCanceledException) when (pv == null)
        {
            VideoStatus.Text = "已取消";
            Log($"⚠ 已取消:成功 {okCount},失败 {failCount},未处理 {Math.Max(0, _taskTotalCount - okCount - failCount)} 个");
            TaskSummary.Text = $"已取消:成功 {okCount} 个,失败 {failCount} 个,未处理 {Math.Max(0, _taskTotalCount - okCount - failCount)} 个";
        }
        finally
        {
            // 清理各视频项的处理状态
            if (pv != null)
            {
                // 预览:还原这一项原有的显示(预览过程写进去的"等待处理.../进度"不该留在列表上)
                pv.Item.SetProcessing(false);
                pv.Item.StatusText = pv.SavedStatus;
                pv.Item.EtaText = pv.SavedEta;
                pv.Item.Progress = pv.SavedProgress;
            }
            else foreach (var it in _videos)
            {
                it.SetProcessing(false);
                if (it.StatusText == "等待处理..." || it.StatusText.StartsWith("✗") || it.StatusText.StartsWith("✓"))
                    it.StatusText = "";
            }
            ReleaseVideoRun();
        }
    }

    private void ReleaseVideoRun()
    {
        _runPause?.Resume();
        _runPause = null;
        _cts?.Dispose();
        _cts = null;
        _running = false;
        _runItems = null;
        CancelBtn.IsEnabled = false;
        UpdateListButtons();
        UpdateRunState();
        UpdateOptions();
    }

    /// <summary>按当前列表重新计算进度(暂停删除未处理项后,总数变小,进度条直接跳变更新)。</summary>
    private void RefreshVideoProgress(VideoItem[] items, string statusText)
    {
        int done = items.Count(it => IsItemDone(it) && _videos.Contains(it));
        int active = items.Count(it => _videos.Contains(it) && !IsItemDone(it));
        if (done + active > 0)
        {
            VideoProgress.Value = Math.Max(VideoProgress.Value,
                (int)Math.Round(done * 100.0 / (done + active)));
            VideoStatus.Text = $"({done}/{done + active}) {statusText}";
        }
        else
        {
            VideoProgress.Value = 100;
            VideoStatus.Text = statusText;
        }
    }

    private async Task ShowResultAsync(int ok, int fail, string dir, System.Collections.Generic.List<string>? outputFiles = null)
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
                Text = $"成功 {ok} 个{(fail > 0 ? $",失败 {fail} 个" : "")}\n输出目录:\n{dir}{listText}" +
                    (fail > 0 && _failReasons.Count > 0
                        ? "\n\n失败原因:\n· " + string.Join("\n· ", _failReasons)
                        : ""),
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            },
            PrimaryButtonText = "打开输出文件夹",
            CloseButtonText = "关闭",
            XamlRoot = this.XamlRoot,
        };
        // 保护:任务完成时窗口可能已关闭(XamlRoot 为 null)→ 不再弹窗,避免未处理异常
        if (dlg.XamlRoot == null) return;
        var rDone = await ALHPro.SafeDialog.ShowAsync(dlg, "处理完成");
        // 【2026-09-23 修 A1(第二次实测进程退出点)】弹不出来(例如启动时的「更新公告」还开着)时,
        // 把结论写到主状态栏 + 日志 —— 用户至少知道"跑完了、输出在哪",而不是什么都没有,
        // 也不会再因为 WinUI 只允许一个对话框而抛未处理异常。
        if (rDone == ContentDialogResult.None)
        {
            string brief = $"✓ 处理完成:成功 {ok} 个{(fail > 0 ? $",失败 {fail} 个" : "")};输出目录 {dir}";
            try { VideoStatus.Text = brief; } catch { }
            Log(brief + (outputFiles.Count > 0
                ? ";" + string.Join(";", outputFiles.Select(System.IO.Path.GetFileName))
                : ""));
        }
        if (rDone == ContentDialogResult.Primary)
            ProcessStartHelper.OpenSelect(outputFiles.Count > 0 ? outputFiles : new System.Collections.Generic.List<string> { dir });
        if (fail <= 0) MainPage.MaybeShowSponsorPrompt();   // 仅全部导出成功才弹赞助提示(有失败不打扰)
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        // 「强制结束」始终停止当前任务(包括休息中);跳过休息请用底部右侧专属「跳过休息」按钮
        VideoStatus.Text = "正在停止...";
        Log("用户点击「强制结束」,正在停止任务");
        var pause = _runPause;
        try { _cts?.Cancel(); }
        finally { pause?.Resume(); }
    }

}
#pragma warning restore CS0162
