using System;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media;

namespace ALHPro.Views;

public sealed partial class MainPage : Page
{
    private UpscaleView? _upView;
    private CutoutView? _cutView;
    private VideoView? _videoView;
    // 【2026-09-23】原先这里有一个视频抠图页的缓存字段;该功能整条下线,字段一并删除。
    private AudioView? _audioView;
    // 【2026-11-02】启动即恢复「音频处理」时,页面必须在窗口就绪(Loaded)之后再挂载。
    // 原因:MainPage 构造函数里就把音频页塞进 ContentRoot,会让它赶在窗口/合成器就绪前参与首次测量,
    // 真机实测偶发 XAML 层未捕获异常(0xC000027B),表现为"软件一打开就退出、没有任何提示"。
    // 同一次进程里从别的页点「音频处理」进去不会触发(那时窗口已就绪)。
    private bool _mainPageLoaded;
    private string? _deferredViewTag;
    // 【2026-11-15】使用教程板块下线(用户要求):TutorialView 与 _tutorialView 字段一起删除。
    private string _currentTag = "upscale";
    /// <summary>【2026-11-19】正在按 tag 把 NavList 的选中项同步过去(挡住 SelectionChanged 重入)。</summary>
    private bool _syncingNav;
    private int _startupPageIndex;   // 构造时解析的启动页(0/1/2),供 Loaded 弹窗逻辑引用

    private Storyboard? _contentTransition;

    // ===== 手动重新检测稳定宿主:弹窗只是视图，关闭后完成/重算/保存仍由 MainPage 继续 =====
    private readonly object _deviceRecheckLock = new();
    private Task? _deviceRecheckHostTask;
    private long _deviceRecheckGeneration;
    private bool _deviceRecheckRunning;
    private string _deviceRecheckFailure = "";
    private bool _manualRecheckAttempted;
    private bool _manualRecheckVulkanReportFresh;
    private bool _manualRecheckReportSaved;
    private readonly object _settingsRecheckListenersLock = new();
    private readonly System.Collections.Generic.List<Action> _settingsRecheckListeners = new();

    // ===== 功能组件扫描缓存:设置页打开/切 CPU 软编不重复递归找引擎；手动重新检测强制重扫 =====
    private readonly object _checkFunctionsCacheLock = new();
    private (string name, bool ok)[]? _checkFunctionsCache;
    private bool _checkFunctionsCacheComplete;
    private long _checkFunctionsCacheVersion;

    private readonly record struct DeviceRecheckHostSnapshot(
        bool Running,
        string Failure,
        bool ManualAttempted,
        bool VulkanReportFresh,
        bool ReportSaved);

    private sealed record GpuChoiceItem(int Id, string? Name, string Label);

    public MainPage()
    {
        // 自检/截图开关:强制显示更新提示条(见 ForceShowUpdateBar)
        this.InitializeComponent();

        if (ForceShowUpdateBar) UpdateBar.Visibility = Visibility.Visible;
        SetupPasteFilesShortcut();
        AppSettings.Load();      // 应用级开关(自动删除已完成项目等)
        // 启动计数:用来把问卷邀请推迟到第 3 次启动(新用户刚装上别被弹窗拦)。
        try
        {
            AppSettings.LaunchCount++;
            AppSettings.Save();
            AppLogger.Info($"启动计数:第 {AppSettings.LaunchCount} 次启动");
        }
        catch { }
        SafeRender.Load();       // 加载"安全渲染"墙配置(自动/自定义)
        // 休息提示 + 显眼的「跳过休息」按钮:显示在窗口底部状态栏右侧(任务处理中休息降温时)
        SafeRender.RestUiChanged += resting =>
        {
            RestHint.Visibility = resting ? Visibility.Visible : Visibility.Collapsed;
            SkipRestBtn.Visibility = resting ? Visibility.Visible : Visibility.Collapsed;
        };
        LoadStartupPage();   // 默认启动页(-1=上次退出 0图片 1抠图 2视频)
        // 退出时记录最后一次使用的界面(「上次退出界面」启动模式保证准确;切换时也已记录,这里兜底)
        // 【2026-09-23 修 A2】原来这里是三元表达式(video→2 / cutout→1 / 其它→0):
        // 音频处理被写成 0(图片放大),在教程/设置页退出也会把上次页冲掉 ⇒ 改用统一换算,
        // 不是功能页就**不写**(返回 -1)。(视频抠图当时也被写成 0;该页已于同日下线。)
        try
        {
            App.MainWindow.Closed += (_, _) =>
            {
                _videoView?.FlushPendingSave();
                StopAdActivity();
                StopTipActivity();
                int lp = AlhPro.Core.StartupPageMap.PageForTag(_currentTag);
                if (lp >= 0) SaveLastPage(lp);
            };
        }
        catch { }
        // 启动画面已显示。导航时只挂载一次目标视图，避免二次构造覆盖恢复的设置。
        {
            int page0 = _startupPage >= 0 ? _startupPage : LoadLastPage();
            // 音频页等窗口首帧之后再挂载，保留下方启动崩溃保护。
            // 【2026-11-02】还原页崩溃兜底:还原前埋一个标记,页面上来 3 秒后删掉;
            // 下次启动若还看到这个标记,说明上一次就是在还原这一步被打断的 ⇒ 本次一律从图片放大开始。
            bool lastStartCrashedWhileRestoring = File.Exists(RestoreGuardFile);
            if (lastStartCrashedWhileRestoring)
            {
                try { File.Delete(RestoreGuardFile); } catch { }
                AppLogger.Info("检测到上一次启动在还原界面的过程中退出:本次从「图片放大」开始,不再还原上次界面");
                page0 = 0;
            }
            try
            {
                if (page0 != 0)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(RestoreGuardFile)!);
                    File.WriteAllText(RestoreGuardFile, DateTime.Now.ToString("s"));
                }
            }
            catch { }
            _startupPageIndex = page0;
            // 【2026-09-23 修 A2 · 这一行就是那个 问题】原来是把"启动页编号"**直接**赋给导航列表的
            // SelectedIndex —— 当时两套编号并不一致(启动页 2 = 视频处理;而导航列表第 3 项才是视频处理,
            // 第 3 项是"视频抠图")⇒ 真机实测"设置里选视频处理 → 开机进视频抠图"。
            // 现在走唯一换算(纯逻辑 + 单测);视频抠图下线后两者顺序一致,换算退化成恒等值但保留。
            NavList.SelectedIndex = AlhPro.Core.StartupPageMap.NavIndexFor(page0);   // 触发 SelectionChanged → ShowView(唯一入口)
            // 注意:曾在此处再手动 ShowView 一次 → 视图被创建两次(日志"进入页面:图片放大"出现2次),
            // 第二个实例用默认值覆盖第一个恢复的设置 → "图片记不住格式/码率"的真正元凶。已删。
        }
        Loaded += async (_, _) =>
        {
            // 窗口与合成器就绪:启动时被延后的页面(目前只有音频处理)在这里补挂载
            _mainPageLoaded = true;
            if (_deferredViewTag is { } pending)
            {
                _deferredViewTag = null;
                await Task.Delay(600);
                try { if (_currentTag == pending && IsLoaded) ShowView(pending); }
                catch (Exception ex) { AppLogger.Error($"延后挂载视图失败({pending})", ex); }
            }
            // 【2026-11-02】界面上来后撤掉「还原中」标记:窗口存活够久没崩 ⇒ 这次还原是安全的(2026-11-05 拉长到 15 秒)
            try
            {
                var timer = this.DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(15);   // 【2026-11-05】3 秒太短:崩溃可能发生在前几秒之后
                timer.IsRepeating = false;
                timer.Tick += (_, _) =>
                {
                    try { if (File.Exists(RestoreGuardFile)) File.Delete(RestoreGuardFile); } catch { }
                };
                timer.Start();
            }
            catch { }
            // 正式版欢迎 + 用户协议:仅第一次启动显示;同意后记标记,以后不再弹;拒绝则退出(非内测,已正式发布)
            if (!File.Exists(BetaAcceptedFile) && !await ShowBetaNoticeAsync())
            {
                App.MainWindow.Close();
                return;
            }
            if (!File.Exists(BetaAcceptedFile))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(BetaAcceptedFile)!);
                    File.WriteAllText(BetaAcceptedFile, "accepted");
                }
                catch { }
            }
            // 新版本更新弹窗:版本变化(或首次安装)后启动弹一次;【串行等待】——先关掉它,再依次自检、问卷,避免 ContentDialog 叠窗
            try
            {
                if (AppSettings.LastShownVersion != UpdateChecker.CurrentVersion)
                    await ShowUpdateLogAsync(fromStartup: true);
            }
            catch { }
            // 【2026-09-16 用户裁决:不做任何"管理员权限 / 拖放"的界面提示】
            // 一度想过在这里弹一次"提权会让拖放失效"的说明,用户明确否掉:「这种提示没有人要」。
            // 所以这里**刻意什么都不做**:提权状态只写诊断日志(App.xaml.cs 启动时那一条),
            // 用户界面上一个字的提示都不加 —— 排查"拖不动"时去日志里看就够了。
            // (契约测试 UiConsistencyTests 会断言这个弹窗没有被加回来。)
            // 【图片预设换代提醒不单独弹窗】参数调整导致"老预设数值没变、效果变了"这件事,
            // 只写在更新公告(RELEASE_NOTES.md 的当前版本那一节)里 —— 用户本来就会看更新说明,
            // 再弹一个只讲这一个滑杆的窗是二次打扰(用户明确要求:弹窗不要有,公告里写了就行)。
            // 引擎可用性:仅缺失时提示,正常就绪不刷屏
            var ok = EngineService.CheckEngines(out var missing);
            StatusText.Text = ok ? "就绪" : "引擎缺失: " + missing;
            AppLogger.Info($"安全渲染:模式={(SafeRender.Mode == 0 ? "自动" : "自定义")}," +
                $"显存墙 {SafeRender.EffectiveVramGB:0.#} GB(显存读数 {MeasuredVramGBText(false)} / 空闲 {SafeRender.FreeVramText})," +
                $"分块 {SafeRender.GetTileSize()}(ONNX {SafeRender.GetOnnxTileSize()}),内存墙 {SafeRender.EffectiveRamGB:0.#} GB," +
                $"视频批基准 {SafeRender.GetVideoBatchSize()} 帧/批(实际每批 80~1400,按素材长度/显存/临时盘定),CPU {SafeRender.EffectiveCpuLevel switch { 1 => "低", 2 => "中", _ => "高" }}({SafeRender.CpuCoreCount} 核)," +
                $"CPU硬上限 {SafeRender.GetEffectiveCpuCapPct():0}%(处理前系统占用 {SafeRender.IdleCpuLoad * 100:0}%)," +
                $"降温休息={(SafeRender.RestEnabled ? "开(1小时/15分钟)" : "关")}");
            // Vulkan 自检:后台跑完,无 GPU 自动切 CPU。弹窗「设备检测」只对低配设备(无GPU/显存<6/内存<8/核数≤4)
            // 自动弹一次友好提示;强机不弹(结果随时可在「设置 → 计算设备」查看),弹过也不再重复弹。
            // 【新增】真引擎自检:每次启动都后台跑一次(waifu2x 引擎枚举 Vulkan 设备),结果=日志+状态栏
            // (之前 RunOnce 只在设置页手动触发,启动从未自检过)。
            // 自检弹窗:仅首次启动 / 版本更新后且用户尚未确认过本版本时阻塞显示。
            // 用 SelfCheckDisplayVersion(用户点「确定」后才记录)判断展示,而不是 Vulkan 缓存版本:
            // 无显卡机器失败不写成功缓存,若仍按 VulkanReportVersion 判断会每次启动都被遮罩拦一次。
            // 是否还需要完整实测(升级后强制重测最佳设备)另行判断,保留首次/升级自检与后台重新尝试。
            string selfCheckVersion = UpdateChecker.CurrentVersion;
            bool needSelfCheckOverlay = !AppSettings.SelfCheckDone
                || !string.Equals((AppSettings.SelfCheckDisplayVersion ?? "").Trim(), selfCheckVersion, StringComparison.Ordinal);
            bool needFullProbe = needSelfCheckOverlay
                || !string.Equals((AppSettings.VulkanReportVersion ?? "").Trim(), selfCheckVersion, StringComparison.Ordinal);
            if (needSelfCheckOverlay) ShowSelfCheckOverlay();
            var selfCheckTask = Task.Run(async () =>
            {
                try
                {
                    BeginSelfCheckStep("gpu", "检查显卡加速");
                    // 确保设备表已填充:若从缓存加载(Devices 空)会导致自检/选卡误判"无 GPU",真跑一次枚举
                    if (VulkanCheck.Devices.Count == 0) VulkanCheck.ReProbe(); else VulkanCheck.RunOnce();
                    // 【按设备名重新解析编号 · 2026-09-18 诊断包定位到的真凶】
                    // 引擎的设备编号**不是稳定身份**:同一台笔记本两次启动之间,同一张 NVIDIA 先被判为 id 0、
                    // 后又被判为 id 1(诊断包里两条日志白纸黑字)。老代码只把**编号**存进设置 → 编号一翻,
                    // 存下来的 "1" 就指向了 **AMD 780M 核显** → 核显跑 ncnn → GPU 队列异常 → 全黑画面;
                    // 连 ONNX/DirectML 回退也指向核显 → 两条路都黑,最后只能回退源帧 ✗。
                    // 现在:设置里连**设备名**一起存(名字才是稳定身份)→ 每次启动按名字在当前枚举里找编号;
                    // 名字找不到(换卡/驱动改名)→ 用"最优秀且实测可用"的独显兜底(核显只有没独显时才用)。
                    try
                    {
                        // 【审查 B7】设备名匹配/最佳可用卡兜底抽成公共方法,启动自检与手动重新检测共用。
                        await ReconcileSelectedGpuAfterProbeAsync("启动自检").ConfigureAwait(false);
                    }
                    catch { }
                    // 【拖放失效的根因自检 · 2026-09-18 用户反馈"很多设备没开管理员也不能把项目拖入"】
                    // Windows 的 UIPI(完整性级别隔离)规定:**拖放的源与目标必须在同一权限级别**,
                    // 一边管理员、一边普通,系统就**静默拒绝**(没有任何提示,只表现为"拖进去没反应")。
                    // 实测根因在安装包:三个 installer 的 [Run] 少了 runasoriginaluser ✗ ——
                    // 装完后从"完成"界面直接启动的那次,程序**继承了安装程序的管理员令牌** ✗,
                    // 于是从那以后拖放一直失效(用户以为"没开管理员",其实是程序被提权了)。
                    // 这里把有无提权记进日志,便于一眼判定;安装脚本已同步修好。
                    try
                    {
                        bool elevated;
                        using (var wid = System.Security.Principal.WindowsIdentity.GetCurrent())
                            elevated = new System.Security.Principal.WindowsPrincipal(wid)
                                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                        if (elevated)
                        {
                            bool deelevateKnownUseless = DeElevate.RelaunchKnownIneffective();
                            AppLogger.Warn("⚠ 本程序正以管理员权限运行 → Windows(UIPI)会拦截从资源管理器拖入的文件,拖放会没反应。"
                                         + (deelevateKnownUseless
                                             // 【2026-11-09 用户诊断包】内建 Administrator 账户:资源管理器本身也是高完整性,
                                             // 自动降权重启也没用(已记在 deelevate-ineffective.txt),别再让用户白折腾快捷方式。
                                             ? "本机已知自动降权无效(登录账户本身是管理员):拖放用不了,请直接用页面里的「添加文件 / 选择视频文件」按钮;"
                                             : "解决:关闭本程序,用桌面快捷方式重新打开(快捷方式不要勾选「以管理员身份运行」);"
                                               + "临时可用页面里的「添加文件/选择视频文件」按钮。")
                                         + "处理功能完全不受影响。");
                        }
                        else
                            AppLogger.Info("权限自检:以普通用户权限运行 ✓(拖放不受 UIPI 限制)");
                    }
                    catch { }
                    bool gpuOk = VulkanCheck.GpuAvailable;
                    // 【分发给所有用户】无条件实测 DirectML 设备,让 PickDevice 用真实 DML 结果而非 Vulkan 判定。
                    // 之前仅"多卡机"探测——单卡机(最常见)不探测,导致 PickDevice 退回 Vulkan 判定,
                    // 在"DirectML 可用但 Vulkan 检测失败"的机器上把 ONNX 超分/视频超分静默拖回 CPU(CPU 在跑)。
                    // 探测极轻(逐号尝试建会话,失败记录 _dmlFirstOk=-1),无 GPU/纯 CPU 机器安全:探测全失败 → 走 CPU。
                    // 【2026-11-14】触发条件从"有 esrgan 超分模型"改成"有任何一条 ONNX 模型":
                    // 只有 waifu2x/RIFE ONNX、没装 esrgan ONNX 的机器原来从不探测 DML ⇒ DmlFallbackOk 恒为 -1
                    // ⇒ Vulkan 一旦不可用就被判成"只能 CPU"(诊断包 ALHPro_Diag_20261113_2340 的 RTX 5060)。
                    if (ALHPro.EsrganOnnxService.HasAnyOnnxModel())
                    {
                        try { await ALHPro.EsrganOnnxService.EnsureDmlProbeAsync(); } catch { }
                    }
                    AppLogger.Info("Vulkan 自检:" + (gpuOk ? "GPU 引擎可用(Vulkan 设备枚举成功)" : "GPU 引擎不可用(未枚举到 Vulkan 设备),建议设置中选 CPU") + VulkanCheck.Report);
                    // 【推荐项 = 自检最好的独显】仅当 需要全检(首次/更新) 或 当前设备无效/核显 时才按 1×1 实测重探测;
                    // 否则(已有有效独显、非首次启动)→ 跳过重探测,不每次启动都白跑 GPU(~1-2秒)。
                    bool curValid = AppSettings.GpuIndex >= 0 && VulkanCheck.Devices.Any(d => d.Id == AppSettings.GpuIndex);
                    bool curIgpu = AppSettings.GpuIndex >= 0
                        && GpuInfo.IsIntegratedGPU(GpuInfo.GetEngineDeviceName(AppSettings.GpuIndex));
                    if (needFullProbe || !curValid || curIgpu)
                    {
                        int selfBest = await EngineService.FindBestWorkingGpuAsync();
                        // 【尊重手动选卡】仅当当前选择无效(不在列表)或为核显时,才按自检最佳的独显纠正;手动选的有效独显不覆盖
                        if (selfBest >= 0 && (!curValid || curIgpu) && AppSettings.GpuIndex != selfBest)
                        {
                            // 【回归修复】自动切换必须把编号和真实设备名成对写入:只改 GpuIndex 会留下旧核显名,
                            // 之后手动重检按 GpuName 重解析又会把 dGPU 选回 iGPU;未探测到真实名称则不改写(不伪造)。
                            if (TryResolveKnownGpu(selfBest, out var autoSel))
                            {
                                AppSettings.GpuIndex = autoSel.Id;
                                AppSettings.GpuName = autoSel.Name;
                                try { AppSettings.Save(); } catch { }
                                AppLogger.Info($"已按启动自检纠正设备 → GPU {autoSel.Id}({autoSel.Name})");
                            }
                            else
                            {
                                AppLogger.Info($"⚠ 启动自检纠正设备:目标 GPU {selfBest} 未取得真实设备名(未探测到),保持当前设置不改写");
                            }
                        }
                    }
                    else
                    {
                        // 已有有效独显,无需重探测
                    }
                    CompleteSelfCheckStep("gpu", VulkanCheck.GpuAvailable || (VulkanCheck.ProbeConcluded && !VulkanCheck.NoComputeDeviceDetected));

                    BeginSelfCheckStep("components", "检查功能组件和模型");
                    var checkFuncs = RefreshCheckFunctionsCache(out bool checkFuncsComplete);
                    var missingRequired = new System.Collections.Generic.List<string>();
                    var missingOptional = new System.Collections.Generic.List<string>();
                    if (checkFuncsComplete)
                    {
                        foreach (var (name, okk) in checkFuncs)
                        {
                            if (okk) continue;
                            if (CheckFeatureKindOf(name) == CheckFeatureKind.Optional)
                                missingOptional.Add(FeatureSummaryName(name));
                            else
                                missingRequired.Add(FeatureSummaryName(name));
                        }
                    }
                    if (!checkFuncsComplete)
                        SetSelfCheckStepState("components", "✗", "（组件检查失败，可重试）", AlhPro.Core.DeviceCheckTone.Error);
                    else if (missingRequired.Count > 0)
                        SetSelfCheckStepState("components", "✗", "（缺少：" + string.Join("、", missingRequired) + "）", AlhPro.Core.DeviceCheckTone.Error);
                    else if (missingOptional.Count > 0)
                        SetSelfCheckStepState("components", "✓", "（必需齐全；选装未装：" + string.Join("、", missingOptional) + "）", AlhPro.Core.DeviceCheckTone.Good);
                    else
                        CompleteSelfCheckStep("components", true);

                    BeginSelfCheckStep("system", "读取内存和处理器信息");
                    bool systemReadOk = true;
                    try { _ = SafeRender.TotalRamGB; _ = SafeRender.MeasuredVramGB; _ = SafeRender.CpuCoreCount; }
                    catch { systemReadOk = false; }
                    CompleteSelfCheckStep("system", systemReadOk);

                    BeginSelfCheckStep("encoder", "查看视频编码支持");
                    ApplyEncoderSelfCheckStep(ReadHardwareEncoderState());
                    // ===== 智能联动(自检结果 → 自动适配,日志+状态栏可见,不弹窗)=====
                    string? autoMsg = null;
                    if (!gpuOk)
                    {
                        // 【修复 探测偶发失败误切 CPU】Vulkan 自检可能一次性抽风/引擎启动慢,被误判为"无 GPU"→
                        // 直接把用户选好的 GPU 切到 CPU(速度掉一个数量级)。若用户已选了 GPU,先【重试一次探测】确认,
                        // 确认仍无 GPU 才降级;重试成功则保留用户当前设备。
                        if (AppSettings.GpuIndex >= 0)
                        {
                            try { ALHPro.VulkanCheck.ReProbe(); } catch { }
                            gpuOk = ALHPro.VulkanCheck.GpuAvailable;
                            if (gpuOk)
                            {
                                AppLogger.Info("Vulkan 自检重试:确认 GPU 可用,保留当前设备 GPU " + AppSettings.GpuIndex);
                                autoMsg = null;
                            }
                        }
                        if (!gpuOk)
                        {
                            // 【2026-11-14 用户真机 RTX 5060 Laptop · 致命误判】Vulkan 与 DirectML 是两套独立运行时:
                            // 显卡驱动升级后没重启时,Vulkan 枚举为 0(libplacebo: VK_ERROR_INCOMPATIBLE_DRIVER),
                            // 而 DirectML 建会话成功。此时把处理设备切成 CPU,等于把还能跑的 ONNX(DirectML)GPU 一起关掉,
                            // 后续界面再报「本机 DirectML 不可用,超分将使用 CPU」就是彻头彻尾的假话(那台机按 CPU 估出 44 小时)。
                            if (VulkanCheck.DmlAvailable())
                            {
                                AppLogger.Info("Vulkan 自检不可用,但 DirectML 实测可用 → 保留当前处理设备,超分/补帧走 ONNX(DirectML GPU);"
                                    + "Vulkan 多半是显卡驱动升级后未重启,建议重启电脑再点「重新检测」");
                                autoMsg = "本机 Vulkan 不可用,但 DirectML 可用 → 仍用显卡处理(ONNX 路线);重启电脑后可在设置里重新检测";
                            }
                            else if (AppSettings.GpuIndex >= 0)
                            {
                                // 仅本次会话切 CPU:【不写入设置文件】——驱动抽风/临时枚举失败时,
                                // 不会把用户选好的 GPU 覆盖掉;显卡恢复后下次启动自动回到用户选的设备。
                                // GpuName 故意保留为已保存的设备身份(不伪造 CPU 名称也不覆盖它),恢复时可按名称找回原卡。
                                AppSettings.GpuIndex = -1;
                                autoMsg = "已自动适配(仅本次):未检测到可用 GPU → 本次处理设备已切为 CPU;你的设置未改动,显卡恢复正常后重启软件自动恢复";
                            }
                            else
                            {
                                autoMsg = "未检测到可用 GPU → 处理设备=CPU(软件计算)";
                            }
                        }
                    }
                    else if (VulkanCheck.Devices.Count > 0 && AppSettings.GpuIndex >= 0
                             && !VulkanCheck.Devices.Any(d => d.Id == AppSettings.GpuIndex))
                    {
                        // 用户当前编号不在引擎实际枚举列表 → 编号错位(注册表顺序≠Vulkan 顺序),自动纠正
                        // 纠正:按优先级逐个 1×1 实测,选第一个能用的独显(不只看名字,真机验证)
                        int best = await EngineService.FindBestWorkingGpuAsync();
                        if (best >= 0)
                        {
                            if (TryResolveKnownGpu(best, out var autoSel))
                            {
                                AppLogger.Info($"编号纠正:当前设备 {AppSettings.GpuIndex} 不在引擎实际枚举列表 {string.Join(",", VulkanCheck.Devices.Select(d => d.Id + ":" + d.Name))}," +
                                    $"已按实测可用自动改为 GPU {autoSel.Id}({autoSel.Name})");
                                // 【回归修复】编号与真实设备名成对同步
                                AppSettings.GpuIndex = autoSel.Id;
                                AppSettings.GpuName = autoSel.Name;
                                try { AppSettings.Save(); } catch { }
                                autoMsg = $"已自动纠正设备编号 → GPU {autoSel.Id}(实测可用)";
                            }
                            else
                            {
                                AppLogger.Info($"⚠ 编号纠正:实测设备 GPU {best} 未取得真实设备名,保持当前设置不改写");
                            }
                        }
                        else
                        {
                            AppLogger.Info("⚠ 编号纠正:引擎枚举设备均未通过 1×1 实测,保持当前选择(处理中会自动降级)");
                        }
                    }
                    else if (VulkanCheck.Devices.Count > 0 && AppSettings.GpuIndex >= 0
                             && VulkanCheck.Devices.Any(d => d.Id == AppSettings.GpuIndex)
                             && GpuInfo.IsIntegratedGPU(VulkanCheck.Devices.First(d => d.Id == AppSettings.GpuIndex).Name))
                    {
                        // 当前选中了核显(Intel/AMD 集成显卡,性能差且可能不适用部分引擎)
                        // → 按优先级实测,自动切到第一个能用的独显(真机:RTX5060 三卡机曾误选 Intel)
                        int best = await EngineService.FindBestWorkingGpuAsync();
                        if (best >= 0 && best != AppSettings.GpuIndex)
                        {
                            if (TryResolveKnownGpu(best, out var autoSel))
                            {
                                var oldN = VulkanCheck.Devices.First(d => d.Id == AppSettings.GpuIndex).Name;
                                AppLogger.Info($"自动切换:当前设备 {oldN}(核显)→ 实测可用独显 GPU {autoSel.Id}({autoSel.Name})");
                                // 【回归修复】编号与真实设备名成对同步,避免留下旧核显名把后续重检带回去
                                AppSettings.GpuIndex = autoSel.Id;
                                AppSettings.GpuName = autoSel.Name;
                                try { AppSettings.Save(); } catch { }
                                autoMsg = $"已自动切换到独显 → GPU {autoSel.Id}(实测可用)";
                            }
                            else
                            {
                                AppLogger.Info($"⚠ 自动切换独显:实测设备 GPU {best} 未取得真实设备名,保持当前核显设置不改写");
                            }
                        }
                        else if (best < 0)
                        {
                            AppLogger.Info("⚠ 独显实测均不可用,继续使用当前核显(处理中会自动降级)");
                        }
                    }
                    if (autoMsg != null) AppLogger.Info("🚀 " + autoMsg);
                    // 兼容性自检:对"旧版/精简系统、无独显、AMD/Intel 显卡"给出黄字提示,便于用户知道为何慢/为何走 CPU
                    LogCompatibilityWarnings();
                    string finalMsg = autoMsg ?? "就绪";
                    DispatcherQueue.TryEnqueue(() => { StatusText.Text = finalMsg; });
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Vulkan 自检异常: " + ex.Message);
                    FailPendingSelfCheckSteps();
                }
            });
            await selfCheckTask;
            // 启动后台自检结束（成功/失败）后刷新可能仍打开的设置弹窗；否则它会在"检测中"停住。
            NotifySettingsRecheckListeners();
            if (needSelfCheckOverlay) await FinishSelfCheckOverlayAsync(ok);   // 弹自检报告+确定按钮(点确定后再弹问卷,见 SelfCheckOk_Click)
            else await MaybeShowUpdateSurveyAsync();   // 本次无自检 → 直接弹问卷(若到期/50%通过)
            // 更新检查:后台静默(有新版才弹提示条;失败/无网/已最新均无感)
            _ = CheckUpdateSilentAsync();
            // 左栏底部广告卡:启动立即用默认内容渲染 + 定时轮询(作者 GitHub 投放;失败静默,有默认兜底)
            _ = InitAdAsync();
            // 状态栏常驻提示位(独立 hint/ 文件夹):启动立即用默认内容渲染 + 定时轮询;常驻不可删除
            _ = InitTipAsync();
        };
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TextBlock> SelfCheckRows = new();
    private StackPanel? _activeReportHost;

    /// <summary>启动自检遮罩:先显示进度，完成后再展示白话摘要与可复制的技术详情。</summary>
    private void ShowSelfCheckOverlay()
    {
        try
        {
            SelfCheckItems.Children.Clear();
            SelfCheckRows.Clear();
            SelfCheckProgress.IsActive = true;
            SelfCheckProgress.Visibility = Visibility.Visible;
            SelfCheckItems.Visibility = Visibility.Visible;
            SelfCheckHint.Visibility = Visibility.Visible;
            SelfCheckScroll.Visibility = Visibility.Collapsed;
            SelfCheckOkBtn.Visibility = Visibility.Collapsed;
            SelfCheckTitle.Text = "本机设备自检";
            SelfCheckOverlay.Visibility = Visibility.Visible;
        }
        catch { }
    }

    /// <summary>按实际开始执行的检查项动态添加进度行（不预置、不依赖固定步数索引）。</summary>
    private void BeginSelfCheckStep(string key, string label)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            bool queued;
            try { queued = DispatcherQueue.TryEnqueue(() => BeginSelfCheckStep(key, label)); }
            catch { queued = false; }
            if (!queued) { try { AppLogger.Warn($"自检进度开始标记未能投递到界面线程({key})"); } catch { } }
            return;
        }
        try
        {
            if (SelfCheckOverlay.Visibility != Visibility.Visible) return;
            if (string.IsNullOrWhiteSpace(key) || SelfCheckRows.ContainsKey(key)) return;
            var tb = new TextBlock { Text = "◌  " + label, FontSize = 13, Opacity = 0.85, Tag = label };
            SelfCheckRows[key] = tb;
            SelfCheckItems.Children.Add(tb);
        }
        catch { }
    }

    /// <summary>更新已开始的进度项（带状态字形/颜色与精简后缀）；未开始的项不会凭空显示。</summary>
    private void SetSelfCheckStepState(string key, string glyph, string suffix, AlhPro.Core.DeviceCheckTone tone)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            bool queued;
            try { queued = DispatcherQueue.TryEnqueue(() => SetSelfCheckStepState(key, glyph, suffix, tone)); }
            catch { queued = false; }
            if (!queued) { try { AppLogger.Warn($"自检进度更新未能投递到界面线程({key})"); } catch { } }
            return;
        }
        try
        {
            if (SelfCheckRows.TryGetValue(key, out var tb))
            {
                string label = tb.Tag as string ?? "";
                tb.Text = glyph + "  " + label + suffix;
                try { tb.Foreground = ToneBrush(tone); } catch { }
            }
        }
        catch { }
    }

    /// <summary>二值结果项：✓=通过，✗=失败。</summary>
    private void CompleteSelfCheckStep(string key, bool ok)
        => SetSelfCheckStepState(key, ok ? "✓" : "✗", "", ok ? AlhPro.Core.DeviceCheckTone.Good : AlhPro.Core.DeviceCheckTone.Error);

    private static AlhPro.Core.DeviceEncoderState ReadHardwareEncoderState()
    {
        try { return VideoService.GetHardwareEncoderState(); }
        catch { return AlhPro.Core.DeviceEncoderState.Failed; }
    }

    /// <summary>启动自检「视频导出加速」：只读编码器状态，绝不主动探测；仅 Available 打勾，
    /// Unknown/Checking 中性待测/进行中，Unavailable 与 Failed 用不同措辞和颜色分清。</summary>
    private void ApplyEncoderSelfCheckStep(AlhPro.Core.DeviceEncoderState state)
    {
        switch (state)
        {
            case AlhPro.Core.DeviceEncoderState.Available:
                SetSelfCheckStepState("encoder", "✓", "（硬件编码可用）", AlhPro.Core.DeviceCheckTone.Good);
                break;
            case AlhPro.Core.DeviceEncoderState.Checking:
                SetSelfCheckStepState("encoder", "◌", "（检测中）", AlhPro.Core.DeviceCheckTone.Neutral);
                break;
            case AlhPro.Core.DeviceEncoderState.Unavailable:
                SetSelfCheckStepState("encoder", "—", "（本次未检测到，可开启 CPU 软编）", AlhPro.Core.DeviceCheckTone.Warning);
                break;
            case AlhPro.Core.DeviceEncoderState.Failed:
                SetSelfCheckStepState("encoder", "✗", "（检测失败，请重启软件后再试）", AlhPro.Core.DeviceCheckTone.Error);
                break;
            case AlhPro.Core.DeviceEncoderState.Unknown:
                SetSelfCheckStepState("encoder", "○", "（待测：首次导出视频时自动检测）", AlhPro.Core.DeviceCheckTone.Neutral);
                break;
            default:
                SetSelfCheckStepState("encoder", "○", "（待测：首次导出视频时自动检测）", AlhPro.Core.DeviceCheckTone.Neutral);
                break;
        }
    }

    /// <summary>后台自检异常退出时，把尚未完成的进度项标为失败，避免留下转圈中的半行。</summary>
    private void FailPendingSelfCheckSteps()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            bool queued;
            try { queued = DispatcherQueue.TryEnqueue(() => FailPendingSelfCheckSteps()); }
            catch { queued = false; }
            if (!queued) { try { AppLogger.Warn("自检待完成项失败标记未能投递到界面线程"); } catch { } }
            return;
        }
        try
        {
            foreach (var kv in SelfCheckRows)
            {
                var tb = kv.Value;
                if (tb.Text.StartsWith("◌", StringComparison.Ordinal))
                    tb.Text = "✗  " + (tb.Tag as string ?? "检查未完成");
            }
        }
        catch { }
    }
    /// <summary>自检完成:显示正式报告 + 「确定」按钮;用户点击后才放行(不再自动隐藏)。</summary>
    private async Task FinishSelfCheckOverlayAsync(bool enginesOk)
    {
        try
        {
            // 全部打勾后停 1 秒,让用户看清"检查完成"再切换到报告
            await Task.Delay(1000);
            SelfCheckProgress.IsActive = false;
            SelfCheckProgress.Visibility = Visibility.Collapsed;   // 报告阶段收起转圈,避免留白
            SelfCheckItems.Visibility = Visibility.Collapsed;
            SelfCheckHint.Visibility = Visibility.Collapsed;
            SelfCheckTitle.Text = "本机设备自检";
            try
            {
                string report = BuildSelfCheckReport(enginesOk);
                if (string.IsNullOrWhiteSpace(report))
                    throw new InvalidOperationException("自检报告为空");
                AppSettings.SelfCheckReport = report;   // 设置页共用同一文本
                try { AppSettings.Save(); } catch { }
                PopulateSelfCheckReport(enginesOk);
            }
            catch (Exception ex)
            {
                // 组件检查/报告生成失败不能卡死遮罩：给出明确失败说明与「确定」，允许稍后在设置里重试。
                AppLogger.Warn("启动自检报告生成失败: " + ex.Message);
                SelfCheckReport.Children.Clear();
                SelfCheckReport.Children.Add(CreateDeviceCheckRow(new AlhPro.Core.DeviceCheckLine(
                    "自检报告", "自检报告生成失败，可在设置里重新检测或导出诊断包发给作者。", AlhPro.Core.DeviceCheckTone.Error)));
            }
            SelfCheckScroll.Visibility = Visibility.Visible;
            SelfCheckOkBtn.Visibility = Visibility.Visible;
            await Task.CompletedTask;
        }
        catch { try { SelfCheckOverlay.Visibility = Visibility.Collapsed; } catch { } }
    }

    private static Microsoft.UI.Xaml.Media.Brush ToneBrush(AlhPro.Core.DeviceCheckTone tone) => tone switch
    {
        AlhPro.Core.DeviceCheckTone.Good => SafeBrush("AppSuccessBrush"),
        AlhPro.Core.DeviceCheckTone.Warning => SafeBrush("AppWarnBrush"),
        AlhPro.Core.DeviceCheckTone.Error => SafeBrush("AppDangerBrush"),
        _ => SafeBrush("AppSubTextBrush"),
    };

    /// <summary>当前选中的真实显卡名；按真实设备 id 解析，查不到时返回 null（不编造标签）。</summary>
    private static string? ResolveSelectedGpuName()
    {
        int id = AppSettings.GpuIndex;
        if (id < 0) return null;
        try
        {
            var devs = VulkanCheck.Devices;
            if (devs.Count > 0)
            {
                // 【审查 B7】引擎已枚举设备表时只按真实 id 匹配;id 不在表里就返回 null(界面显示未匹配/推荐),
                // 绝不用注册表同索引的卡名冒充当前卡 —— 两套编号顺序可能不同。
                var d = devs.FirstOrDefault(x => x.Id == id);
                return string.IsNullOrWhiteSpace(d.Name) ? null : d.Name.Trim();
            }
            // 还没有引擎枚举结果(探测未完成)时才允许退回注册表索引;已有结论(无设备)也不再猜。
            if (VulkanCheck.ProbeConcluded || VulkanCheck.Done) return null;
            var names = GpuInfo.GetAdapterNames();
            if (id >= 0 && id < names.Count && !string.IsNullOrWhiteSpace(names[id])) return names[id].Trim();
        }
        catch { }
        return null;
    }

    /// <summary>【审查 B7】按保存的设备名(稳定身份)在当前 Vulkan 枚举表里重新解析 GpuIndex/GpuName;
    /// 名字缺失/换卡/驱动改名时退回 EngineService.FindBestWorkingGpuAsync 的实测最佳可用卡。
    /// 启动自检与手动重新检测共用,并把结果持久化,避免旧编号指向另一张卡。</summary>
    private static async Task<bool> ReconcileSelectedGpuAfterProbeAsync(string trigger)
    {
        var allDevs = VulkanCheck.Devices;
        if (allDevs.Count == 0) return false;
        string savedName = (AppSettings.GpuName ?? "").Trim();
        var devices = new System.Collections.Generic.List<AlhPro.Core.GpuDeviceEntry>(allDevs.Count);
        var matches = new System.Collections.Generic.List<AlhPro.Core.GpuDeviceEntry>();
        foreach (var d in allDevs)
        {
            devices.Add(new AlhPro.Core.GpuDeviceEntry(d.Id, d.Name));
            if (savedName.Length > 0 && GpuNameMatches(d.Name, savedName))
                matches.Add(new AlhPro.Core.GpuDeviceEntry(d.Id, d.Name));
        }
        // 【回归修复】同型号多卡(多个同名命中)且当前编号仍有效时不取首个命中;
        // GpuName 为空/旧名(无命中)且当前编号仍是有效设备时保留用户自定义选卡,不回退"最佳卡"。
        // 只有唯一明确匹配或当前编号确实不在设备表里(设备消失/编号整体变化)才重解析。
        var plan = AlhPro.Core.GpuSelectionRules.ResolveTarget(AppSettings.GpuIndex, devices, matches, -1);
        if (plan.Action == AlhPro.Core.GpuResolveAction.NeedFallback)
        {
            int best = await EngineService.FindBestWorkingGpuAsync().ConfigureAwait(false);
            plan = AlhPro.Core.GpuSelectionRules.ResolveTarget(AppSettings.GpuIndex, devices, matches, best);
            if (plan.Action == AlhPro.Core.GpuResolveAction.UseDevice && savedName.Length > 0)
            {
                string fallbackName = AlhPro.Core.GpuSelectionRules.DeviceNameOf(plan.TargetId, devices) ?? "";
                AppLogger.Warn($"⚠ 设置里记的设备「{savedName}」在当前设备表里找不到(换卡/驱动改名?),已改用 {plan.TargetId}: {fallbackName}");
            }
        }
        if (plan.Action == AlhPro.Core.GpuResolveAction.KeepCurrent)
        {
            // 保留用户手选编号(含同型号双卡/空名旧名),但把 GpuName 同步为当前编号的真实设备名;
            // 不再按"首个命中"或最佳卡改编号;设备表没有真实名称时不伪造。
            if (AlhPro.Core.GpuSelectionRules.TrySelectKnownDevice(AppSettings.GpuIndex, devices, out var kept))
            {
                if (!string.Equals((AppSettings.GpuName ?? "").Trim(), kept.Name, StringComparison.Ordinal))
                {
                    AppLogger.Info($"计算设备名称同步({trigger}):保持编号 {kept.Id},名称「{savedName}」→「{kept.Name}」");
                    AppSettings.GpuIndex = kept.Id;
                    AppSettings.GpuName = kept.Name;
                    try { AppSettings.Save(); } catch { }
                    return true;
                }
            }
            return false;
        }
        if (plan.Action != AlhPro.Core.GpuResolveAction.UseDevice) return false;
        int resolved = plan.TargetId;
        if (resolved < 0 || !allDevs.Any(d => d.Id == resolved)) return false;
        string nowName = AlhPro.Core.GpuSelectionRules.DeviceNameOf(resolved, devices) ?? "";
        if (AppSettings.GpuIndex == resolved && string.Equals((AppSettings.GpuName ?? "").Trim(), nowName, StringComparison.Ordinal))
            return false;
        AppLogger.Info($"计算设备按名字重新定位({trigger}):设置里的「{savedName}」(旧编号 {AppSettings.GpuIndex}) → 现在编号 {resolved}({nowName})");
        AppSettings.GpuIndex = resolved;
        AppSettings.GpuName = nowName;
        try { AppSettings.Save(); } catch { }
        return true;
    }

    // ───────────────────────── 手动重新检测稳定宿主（与设置弹窗生命周期解耦） ─────────────────────────
    private static string BriefErrorText(Exception ex)
    {
        try
        {
            var e = ex.GetBaseException() ?? ex;
            string m = (e.Message ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');
            if (m.Length > 160) m = m[..160] + "…";
            return m.Length > 0 ? m : e.GetType().Name;
        }
        catch { return ex.GetType().Name; }
    }

    private static bool IsVulkanRecheckingNow()
    {
        try { return VulkanCheck.IsRechecking; } catch { return false; }
    }

    private static bool IsVulkanProbeInProgressNow()
    {
        try { return VulkanCheck.Done && !VulkanCheck.ProbeConcluded; } catch { return false; }
    }

    private DeviceRecheckHostSnapshot CaptureDeviceRecheckState()
    {
        lock (_deviceRecheckLock)
        {
            return new DeviceRecheckHostSnapshot(
                _deviceRecheckRunning || IsVulkanRecheckingNow() || IsVulkanProbeInProgressNow(),
                _deviceRecheckFailure,
                _manualRecheckAttempted,
                _manualRecheckVulkanReportFresh,
                _manualRecheckReportSaved);
        }
    }

    private void RegisterSettingsRecheckListener(Action listener)
    {
        lock (_settingsRecheckListenersLock) _settingsRecheckListeners.Add(listener);
    }

    private void UnregisterSettingsRecheckListener(Action listener)
    {
        lock (_settingsRecheckListenersLock) _settingsRecheckListeners.Remove(listener);
    }

    /// <summary>把状态变化通知给当前存活的设置弹窗；弹窗关闭即注销，晚到回调不会碰到已关闭视图。
    /// 界面线程调度失败时宿主状态已先复位（可重开/重试），这里只留痕不阻塞收尾线程。</summary>
    private void NotifySettingsRecheckListeners()
    {
        Action[] listeners;
        lock (_settingsRecheckListenersLock) listeners = _settingsRecheckListeners.ToArray();
        if (listeners.Length == 0) return;
        void Invoke(Action listener)
        {
            try { listener(); }
            catch (Exception ex) { try { AppLogger.Warn("重新检测完成后刷新设置界面失败: " + ex.Message); } catch { } }
        }
        var dq = DispatcherQueue;
        if (dq == null)
        {
            try { AppLogger.Warn("重新检测完成通知缺少界面调度器(状态已复位，可重开设置查看)"); } catch { }
            return;
        }
        if (dq.HasThreadAccess)
        {
            foreach (var listener in listeners) Invoke(listener);
            return;
        }
        foreach (var listener in listeners)
        {
            var target = listener;
            try
            {
                if (!dq.TryEnqueue(() => Invoke(target)))
                {
                    try { AppLogger.Warn("重新检测完成通知未能投递到界面线程(进行中状态已复位，可重试或重开设置)"); } catch { }
                }
            }
            catch (Exception ex)
            {
                try { AppLogger.Warn("重新检测完成通知投递失败(进行中状态已复位，可重试或重开设置): " + ex.Message); } catch { }
            }
        }
    }

    /// <summary>启动/接入一次手动重检（单飞）：完成、重算组件并保存 SelfCheckReport 都在宿主线程池任务里做，
    /// 不依赖设置弹窗存活；并发调用复用同一在途任务；任何失败都会在 finally 复位进行中状态允许重试。</summary>
    private Task StartDeviceRecheckHostFlow()
    {
        long generation;
        lock (_deviceRecheckLock)
        {
            if (_deviceRecheckRunning) return _deviceRecheckHostTask ?? Task.CompletedTask;
            _deviceRecheckRunning = true;
            _manualRecheckAttempted = true;
            _manualRecheckVulkanReportFresh = false;
            _manualRecheckReportSaved = false;
            _deviceRecheckFailure = "";
            generation = ++_deviceRecheckGeneration;
            _deviceRecheckHostTask = null;
            InvalidateCheckFunctionsCache();
        }
        Task flow;
        try
        {
            flow = Task.Run(() => RunDeviceRecheckHostAsync(generation));
        }
        catch (Exception ex)
        {
            lock (_deviceRecheckLock)
            {
                if (generation == _deviceRecheckGeneration)
                {
                    _deviceRecheckRunning = false;
                    _deviceRecheckFailure = "重新检测启动失败：" + BriefErrorText(ex);
                    _deviceRecheckHostTask = null;
                }
            }
            try { AppLogger.Warn("重新检测显卡与组件启动失败: " + ex.Message); } catch { }
            NotifySettingsRecheckListeners();
            return Task.CompletedTask;
        }
        lock (_deviceRecheckLock)
        {
            if (generation == _deviceRecheckGeneration && _deviceRecheckRunning)
                _deviceRecheckHostTask = flow;
        }
        return flow;
    }

    private async Task RunDeviceRecheckHostAsync(long generation)
    {
        string failure = "";
        bool deviceReportFresh = false;
        bool reportSaved = false;
        try
        {
            string preReport = "";
            try { preReport = VulkanCheck.Report ?? ""; } catch { }
            Task recheckTask;
            try { recheckTask = VulkanCheck.RecheckAsync(); }
            catch (Exception ex) { recheckTask = Task.FromException(ex); }
            bool recheckThrew = false;
            try
            {
                await recheckTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                recheckThrew = true;
                failure = "显卡检测失败：" + BriefErrorText(ex);
            }
            try
            {
                if (!recheckThrew)
                {
                    // 【审查 B7】重检完成后按设备名重新解析 GpuIndex/GpuName(必要时用实测最佳卡兜底)并落盘,
                    // 避免设备编号顺序变化后旧编号指向另一张卡。
                    try { await ReconcileSelectedGpuAfterProbeAsync("手动重新检测").ConfigureAwait(false); }
                    catch (Exception ex) { AppLogger.Warn("重新检测后按设备名校正计算设备失败: " + ex.Message); }
                    // 成功完成的手动复查一定写入本次报告（含"未检测到可用 GPU"结论）。
                    deviceReportFresh = !string.IsNullOrWhiteSpace(VulkanCheck.Report);
                }
                else
                {
                    // 过程失败时 VulkanCheck 会写本次失败报告；若连探测都没能被调度起来，
                    // 内存里仍是旧报告引用 —— 绝不能把它当成本次新结果。
                    string postReport = VulkanCheck.Report ?? "";
                    deviceReportFresh = postReport.Length > 0 && !ReferenceEquals(postReport, preReport);
                }
            }
            catch { deviceReportFresh = false; }
            // 手动重新检测必须重新扫描功能组件（不走旧缓存），成功与否都落一份本次快照给界面渲染。
            try { RefreshCheckFunctionsCache(out _); } catch { }
            if (failure.Length == 0)
            {
                try
                {
                    bool enginesOk = EngineService.CheckEngines(out var missedEngines);
                    string report = BuildSelfCheckReport(enginesOk);
                    if (string.IsNullOrWhiteSpace(report))
                        throw new InvalidOperationException("自检报告为空");
                    string previousSelfReport = AppSettings.SelfCheckReport ?? "";
                    AppSettings.SelfCheckReport = report;
                    try { AppSettings.Save(); }
                    catch
                    {
                        // 保存失败不把未落盘的新报告留在内存冒充"已保存结果"。
                        AppSettings.SelfCheckReport = previousSelfReport;
                        throw;
                    }
                    reportSaved = true;
                }
                catch (Exception ex)
                {
                    failure = "组件检查或自检报告保存失败：" + BriefErrorText(ex);
                }
            }
        }
        catch (Exception ex)
        {
            if (failure.Length == 0) failure = "重新检测失败：" + BriefErrorText(ex);
        }
        finally
        {
            lock (_deviceRecheckLock)
            {
                if (generation == _deviceRecheckGeneration)
                {
                    _deviceRecheckRunning = false;
                    _manualRecheckVulkanReportFresh = deviceReportFresh;
                    _manualRecheckReportSaved = reportSaved;
                    _deviceRecheckFailure = failure;
                    _deviceRecheckHostTask = null;
                }
            }
            try
            {
                if (failure.Length > 0) AppLogger.Warn("重新检测显卡与组件未完全成功: " + failure);
                else if (reportSaved) AppLogger.Info("重新检测显卡与组件完成，自检报告已更新");
            }
            catch { }
            NotifySettingsRecheckListeners();
        }
    }

    // ───────────────────────── 展示口径：显存/弱设备/功能分类 ─────────────────────────
    private enum CheckFeatureKind { Required, Replaceable, Optional }

    private static string FeatureKindLabel(CheckFeatureKind kind) => kind switch
    {
        CheckFeatureKind.Required => "必需",
        CheckFeatureKind.Replaceable => "可替代",
        _ => "选装",
    };

    private static CheckFeatureKind CheckFeatureKindOf(string name) => name switch
    {
        "图片放大" => CheckFeatureKind.Replaceable,   // Real-ESRGAN ncnn 权重或 ONNX 备用路线
        "动漫放大" => CheckFeatureKind.Required,      // Real-CUGAN（无 ONNX 路线）
        "视频超分" => CheckFeatureKind.Replaceable,   // Real-ESRGAN / Real-CUGAN 任一 + ffmpeg
        "视频补帧" => CheckFeatureKind.Replaceable,   // RIFE ncnn 或 ONNX
        "图片抠图" => CheckFeatureKind.Required,
        "音频增强" => CheckFeatureKind.Optional,
        "音频升采样" => CheckFeatureKind.Optional,
        _ => CheckFeatureKind.Required,
    };

    private static CheckFeatureKind EngineKindOf(string name)
    {
        if (name.StartsWith("waifu2x", StringComparison.Ordinal) || name.Contains("waifu2x", StringComparison.Ordinal))
            return CheckFeatureKind.Optional;   // 只用于可选预处理降噪，不再充当超分路线
        if (name.StartsWith("音频", StringComparison.Ordinal)) return CheckFeatureKind.Optional;
        if (name.Contains("ONNX", StringComparison.OrdinalIgnoreCase)) return CheckFeatureKind.Replaceable;
        return CheckFeatureKind.Required;
    }

    private static string FeatureSummaryName(string name)
        => $"{name}（{FeatureKindLabel(CheckFeatureKindOf(name))}）";

    private static string FormatFeatureLine(string name, bool ok, CheckFeatureKind kind)
        => $"· {name}（{FeatureKindLabel(kind)}）: {(ok ? "可用" : (kind == CheckFeatureKind.Optional ? "未安装" : "不可用"))}";

    private static string FormatEngineLine(string name, bool present, CheckFeatureKind kind)
        => $"· {name}（{FeatureKindLabel(kind)}）: {(present ? "已安装" : "缺失")}";

    /// <summary>面向用户的显存总量文本：只读实测值；未实测返回明确的未知说明，绝不把内部 4GB 兜底当成实测。</summary>
    private static string MeasuredVramGBText(bool includeFree)
    {
        try
        {
            double measured = SafeRender.MeasuredVramGB;
            if (double.IsFinite(measured) && measured > 0)
            {
                string text = measured.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
                if (includeFree)
                {
                    try { text += " / 可用 " + SafeRender.FreeVramText; } catch { }
                }
                return text;
            }
        }
        catch { }
        return "暂未识别（未实测）";
    }

    private static string DeviceComboEmptyText(DeviceRecheckHostSnapshot state)
    {
        if (state.Running) return "检测中…";
        if (!string.IsNullOrWhiteSpace(state.Failure)) return "检测失败，可重新检测";
        return "未检测到可用显卡，可点「重新检测」";
    }

    /// <summary>从真实判据组装设备检查摘要输入；只读现有状态，不触发任何耗时探测。
    /// 显存读 D 的 MeasuredVramGB（未实测=0→未知），弱设备读 IsWeakDeviceForDisplay（只按可靠证据）。</summary>
    private System.Collections.Generic.IReadOnlyList<AlhPro.Core.DeviceCheckLine> BuildDeviceCheckLines(bool gpuChecking = false)
    {
        try
        {
            var recheck = CaptureDeviceRecheckState();
            bool checking = gpuChecking || recheck.Running;
            AlhPro.Core.DeviceGpuState gpuState;
            if (checking)
                gpuState = AlhPro.Core.DeviceGpuState.Checking;
            else if (VulkanCheck.GpuAvailable)
                gpuState = AlhPro.Core.DeviceGpuState.Available;
            else if (!VulkanCheck.ProbeConcluded)
                gpuState = VulkanCheck.Done
                    ? AlhPro.Core.DeviceGpuState.Checking
                    : AlhPro.Core.DeviceGpuState.Unknown;
            else if (VulkanCheck.NoComputeDeviceDetected)
            {
                string report = VulkanCheck.Report ?? "";
                gpuState = (report.Contains("检测异常", StringComparison.Ordinal)
                            || report.Contains("检测过程出错", StringComparison.Ordinal)
                            || report.Contains("无法检测 GPU", StringComparison.Ordinal))
                    ? AlhPro.Core.DeviceGpuState.Failed
                    : AlhPro.Core.DeviceGpuState.CpuOnly;
            }
            else
            {
                gpuState = AlhPro.Core.DeviceGpuState.Backup;
            }

            // 重检期间不解析、不显示旧卡名，也不按注册表次序猜卡。
            string? gpuName = checking ? null : ResolveSelectedGpuName();
            AlhPro.Core.DeviceEncoderState encoder = ReadHardwareEncoderState();

            System.Collections.Generic.IReadOnlyList<string>? unavailableFeatures = null;
            bool funcsComplete = false;
            bool onlyOptionalMissing = false;
            if (!checking)
            {
                try
                {
                    var funcs = GetCheckFunctionsCached(out funcsComplete);
                    if (funcsComplete)
                    {
                        var missing = new System.Collections.Generic.List<string>();
                        bool anyRequired = false, anyOptional = false;
                        foreach (var (name, okk) in funcs)
                        {
                            if (okk) continue;
                            var kind = CheckFeatureKindOf(name);
                            if (kind == CheckFeatureKind.Optional) anyOptional = true;
                            else anyRequired = true;
                            missing.Add(FeatureSummaryName(name));
                        }
                        unavailableFeatures = missing;
                        onlyOptionalMissing = missing.Count > 0 && !anyRequired && anyOptional;
                    }
                }
                catch { funcsComplete = false; unavailableFeatures = null; }
            }

            double ramGB = 0, vramGB = 0;
            int cpuCores = 0;
            bool weakDevice = false;
            try { ramGB = SafeRender.TotalRamGB; } catch { }
            try { vramGB = SafeRender.MeasuredVramGB; } catch { }
            try { cpuCores = SafeRender.CpuCoreCount; } catch { }
            try { weakDevice = SafeRender.IsWeakDeviceForDisplay; } catch { }

            var lines = new System.Collections.Generic.List<AlhPro.Core.DeviceCheckLine>(
                AlhPro.Core.DeviceCheckPlainSummary.Build(
                    gpuState, gpuName, encoder, AppSettings.AllowCpuVideoEncode,
                    unavailableFeatures, ramGB, vramGB, cpuCores, weakDevice));
            if (checking)
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].Title == "显卡加速")
                        lines[i] = new AlhPro.Core.DeviceCheckLine("显卡加速", "检测中", AlhPro.Core.DeviceCheckTone.Neutral);
                    else if (lines[i].Title == "模型与组件")
                        lines[i] = new AlhPro.Core.DeviceCheckLine("模型与组件", "检测中", AlhPro.Core.DeviceCheckTone.Neutral);
                }
            }
            else if (!funcsComplete)
            {
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i].Title == "模型与组件")
                        lines[i] = new AlhPro.Core.DeviceCheckLine("模型与组件", "组件检查失败，可在设置里重新检测", AlhPro.Core.DeviceCheckTone.Error);
            }
            else if (onlyOptionalMissing)
            {
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i].Title == "模型与组件")
                        lines[i] = lines[i] with
                        {
                            Text = lines[i].Text.Replace("缺少：", "选装未装："),
                            Tone = AlhPro.Core.DeviceCheckTone.Neutral,
                        };
            }
            return lines;
        }
        catch
        {
            return new[]
            {
                new AlhPro.Core.DeviceCheckLine(
                    "设备检查", "暂时无法读取检测结果，请点「重新检测」或导出诊断包发给作者。", AlhPro.Core.DeviceCheckTone.Neutral),
            };
        }
    }

    /// <summary>渲染一行设备摘要：带主题颜色和文字状态，支持换行，并给读屏提供完整文本。</summary>
    private static UIElement CreateDeviceCheckRow(AlhPro.Core.DeviceCheckLine line)
    {
        var brush = ToneBrush(line.Tone);
        var row = new Grid { ColumnSpacing = 8, Margin = new Microsoft.UI.Xaml.Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var dot = new TextBlock
        {
            // Neutral(待测/尚未检测)用空心圆 ○，与可用/警告/失败的实心圆区分，避免被误读成“禁用/没结果”。
            Text = line.Tone == AlhPro.Core.DeviceCheckTone.Neutral ? "○" : "●",
            FontSize = 10,
            Foreground = brush,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Top,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 2, 0, 0),
        };
        var textStack = new StackPanel { Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = line.Title,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = brush,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        textStack.Children.Add(new TextBlock
        {
            Text = line.Text,
            FontSize = 11,
            Opacity = 0.9,
            Foreground = SafeBrush("AppTextBrush"),
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        Grid.SetColumn(dot, 0);
        Grid.SetColumn(textStack, 1);
        row.Children.Add(dot);
        row.Children.Add(textStack);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, $"{line.Title}：{line.Text}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(row, line.Text);
        return row;
    }

    /// <summary>设置页技术详情：保留完整自检报告、Vulkan 报告与预览页快照，并注明各自来源/范围。
    /// 手动重检后写本次真实 VulkanCheck.Report（或明确失败原因），与已保存快照分开标注。</summary>
    private string ComposeDeviceCheckTechnicalText()
    {
        var state = CaptureDeviceRecheckState();
        if (state.Running)
            return "重新检测进行中（显卡与组件）…完成后再查看报告；期间不显示旧卡名或旧结果。";
        var parts = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(state.Failure))
            parts.Add("本次手动重检失败：" + state.Failure);
        string self = (AppSettings.SelfCheckReport ?? "").Trim();
        if (self.Length > 0)
        {
            string selfHeader = state.ReportSaved
                ? "自检报告（本次手动重检已保存）:"
                : state.ManualAttempted
                    ? "自检报告（已保存快照，非本次手动重检结果）:"
                    : "自检报告（已保存）:";
            parts.Add(selfHeader + "\n" + self);
        }
        string latestVk = "";
        try { latestVk = (VulkanCheck.Report ?? "").Trim(); } catch { }
        string savedVk = (AppSettings.VulkanReport ?? "").Trim();
        bool latestIsCurrent = !state.ManualAttempted || state.VulkanReportFresh;
        bool savedSame = savedVk.Length > 0 && string.Equals(savedVk, latestVk, StringComparison.Ordinal);
        if (latestVk.Length > 0)
        {
            if (latestIsCurrent)
            {
                string header = state.ManualAttempted
                    ? "Vulkan 自检报告（本次手动重检的设备层结果）:"
                    : "Vulkan 自检报告（当前最新设备层结果）:";
                if (savedSame)
                    header = state.ManualAttempted
                        ? "Vulkan 自检报告（本次手动重检的设备层结果，已保存快照）:"
                        : "Vulkan 自检报告（当前最新设备层结果，已保存快照）:";
                parts.Add(header + "\n" + latestVk);
            }
            else
            {
                string lastHeader = savedSame
                    ? "Vulkan 自检报告（上次结果，同时为已保存快照，非本次手动重检结果）:"
                    : "Vulkan 自检报告（上次结果，非本次手动重检结果）:";
                parts.Add(lastHeader + "\n" + latestVk);
            }
        }
        if (savedVk.Length > 0 && !savedSame)
            parts.Add("Vulkan 自检报告（已保存的设备层快照）:\n" + savedVk);
        string preview = (AppSettings.PreviewDiag ?? "").Trim();
        if (preview.Length > 0)
            parts.Add("预览页状态快照（最近一次操作时记录）:\n" + preview);
        return parts.Count > 0 ? string.Join("\n\n", parts) : "尚无检测报告。点「重新检测」后查看，或导出诊断包发给作者。";
    }

    /// <summary>诊断包「设备信息.txt」里的 Vulkan 报告段：手动重检后写本次真实 VulkanCheck.Report
    /// 或明确失败原因，并与已保存快照分清来源；未手动重检时保留原启动快照口径与落盘台账。</summary>
    private void AppendDiagnosticVulkanReport(System.Text.StringBuilder info)
    {
        var state = CaptureDeviceRecheckState();
        string live = "";
        try { live = (VulkanCheck.Report ?? "").Trim(); } catch { }
        string saved = (AppSettings.VulkanReport ?? "").Trim();
        if (state.Running)
        {
            info.AppendLine("(口径:上面逐条=这一次探测的结果;本行=落盘结论的汇总;手动重检正在重新检测,本次 Vulkan 设备层结果尚未产生)");
            info.AppendLine("Vulkan 自检报告:手动重检进行中,完成后在设置页「技术详情」查看最新结果");
            if (saved.Length > 0)
            {
                info.AppendLine("Vulkan 自检报告(已保存的设备层快照,非本次手动重检结果):");
                info.AppendLine(saved);
            }
            return;
        }
        if (state.ManualAttempted)
        {
            bool fresh = state.VulkanReportFresh && live.Length > 0;
            if (fresh)
            {
                info.AppendLine("(口径:上面逐条=这一次探测的结果;本行=落盘结论的汇总;下面的 Vulkan 自检报告=本次手动重检的设备层结果)");
                info.AppendLine("Vulkan 自检报告(以下为本次手动重检的设备层结果,可能早于上面的实时结论):");
                if (!string.IsNullOrWhiteSpace(state.Failure))
                    info.AppendLine("本次手动重检失败: " + state.Failure);
                info.AppendLine(live);
                if (saved.Length > 0 && !string.Equals(saved, live, StringComparison.Ordinal))
                {
                    info.AppendLine("Vulkan 自检报告(已保存的设备层快照,非本次手动重检结果):");
                    info.AppendLine(saved);
                }
                else if (saved.Length > 0)
                {
                    info.AppendLine("(以上 Vulkan 自检报告同时为已保存的设备层快照)");
                }
                return;
            }
            info.AppendLine("(口径:上面逐条=这一次探测的结果;本行=落盘结论的汇总;本次手动重检未取得新的 Vulkan 设备层报告)");
            info.AppendLine("Vulkan 自检报告:本次手动重检未取得新的设备层报告" + (string.IsNullOrWhiteSpace(state.Failure) ? "" : "(原因见下)"));
            if (!string.IsNullOrWhiteSpace(state.Failure))
                info.AppendLine("本次手动重检失败: " + state.Failure);
            if (live.Length > 0)
            {
                info.AppendLine("Vulkan 自检报告(上次结果,非本次手动重检结果):");
                info.AppendLine(live);
            }
            if (saved.Length > 0 && !string.Equals(saved, live, StringComparison.Ordinal))
            {
                info.AppendLine("Vulkan 自检报告(已保存的设备层快照,非本次手动重检结果):");
                info.AppendLine(saved);
            }
            else if (saved.Length > 0)
            {
                info.AppendLine("(以上 Vulkan 自检报告同时为已保存的设备层快照,非本次手动重检结果)");
            }
            return;
        }
        info.AppendLine("(口径:上面逐条=这一次探测的结果;本行=落盘结论的汇总;下面的 Vulkan 自检报告=启动时设备层快照)");
        info.AppendLine("Vulkan 自检报告(以下为本次启动时的快照,可能早于上面的实时结论):");
        info.AppendLine(saved);
        if (live.Length > 0 && !string.Equals(live, saved, StringComparison.Ordinal))
        {
            info.AppendLine("Vulkan 自检报告(当前进程最新设备层结果,非已保存快照):");
            info.AppendLine(live);
        }
    }

    private static void AppendSelectableReportBlock(StackPanel host, string title, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        host.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 8, 0, 0),
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        host.Children.Add(new TextBlock
        {
            Text = text.Trim(),
            FontSize = 11,
            Opacity = 0.85,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
    }

    /// <summary>把报告渲染为 4 行白话摘要 + 默认收起的技术详情（保留原明细/失败信息）。</summary>
    private void PopulateSelfCheckReport(bool enginesOk)
    {
        SelfCheckReport.Children.Clear();
        foreach (var line in BuildDeviceCheckLines())
            SelfCheckReport.Children.Add(CreateDeviceCheckRow(line));
        SelfCheckReport.Children.Add(new TextBlock
        {
            Text = "看不懂参数没关系：点「确定」后可在设置里导出诊断包发给作者。",
            FontSize = 10,
            Opacity = 0.6,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 0, 0),
        });

        var detailsPanel = new StackPanel { Spacing = 3, Visibility = Visibility.Collapsed };
        var detailsToggle = new Button
        {
            Content = "▸ 查看技术详情（供排查问题）",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 5, 10, 5),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 6, 0, 0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(detailsToggle, "展开或收起技术详情");
        detailsToggle.Click += (_, _) =>
        {
            bool open = detailsPanel.Visibility != Visibility.Visible;
            detailsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            detailsToggle.Content = open ? "▾ 收起技术详情" : "▸ 查看技术详情（供排查问题）";
        };
        SelfCheckReport.Children.Add(detailsToggle);
        SelfCheckReport.Children.Add(detailsPanel);

        _activeReportHost = detailsPanel;
        try
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var recheckState = CaptureDeviceRecheckState();
            if (!string.IsNullOrWhiteSpace(recheckState.Failure))
                AddReportLine("本次手动重检失败", recheckState.Failure, false);
            var devs = VulkanCheck.Devices.Count > 0
                ? string.Join(" / ", VulkanCheck.Devices.Select(d => "GPU " + d.Id + " · " + d.Name))
                : (VulkanCheck.ProbeConcluded
                    ? "未检测到可用的 GPU"
                    : (GpuInfo.GetAdapterNames().Count > 0
                        ? string.Join(" / ", GpuInfo.GetAdapterNames().Select((n, i) => "GPU " + i + " · " + n))
                        : "未检测到可用的 GPU"));
            AddReportLine("计算设备", devs, null);
            int chosen = AppSettings.GpuIndex;
            if (chosen >= 0 && !string.IsNullOrWhiteSpace(GpuInfo.GetEngineDeviceName(chosen)))
                AddReportLine("推荐计算设备", "GPU " + chosen + " · " + GpuInfo.GetEngineDeviceName(chosen), null);
            AddReportLine("显存", MeasuredVramGBText(true), null);
            try { AddReportLine("系统内存", SafeRender.TotalRamGB.ToString("0.#", inv) + " GB", null); } catch { }
            try { AddReportLine("处理器", SafeRender.CpuName + " · " + SafeRender.CpuCoreCount + " 核", null); } catch { }
            try { var drv = GpuInfo.GetDriverVersions(); if (drv.Count > 0 && !string.IsNullOrWhiteSpace(drv[0])) AddReportLine("显卡驱动", drv[0], null); } catch { }
            bool dml = ALHPro.EsrganOnnxService.DmlFallbackOk >= 0;
            AddReportLine("DirectML / ONNX 加速", dml ? "可用" : "不可用", dml);
            // 【2026-09-26 修 · 依据用户诊断包 ALHPro_Diag_20260926_1704】这一行原本只说"齐全/缺失"、
            //   且把 rembg 抠图模型也算进"引擎"⇒ 标准版(抠图模型是另外 1.4GB 下载)会把整行印成「缺失」,
            //   而下面逐条写着 waifu2x/realesrgan/rife 已安装 —— 自相矛盾。现在:
            //     ① 这一行只看超分/补帧类引擎(CheckEngines 已不含抠图模型);
            //     ② 文本走 EngineService.ReportSummary(纯函数,两处报告共用),**把具体缺哪一项写出来**;
            //     ③ 抠图模型**单列一行**,不再冒充"引擎缺失"。
            EngineService.CheckEngines(out var enginesMissing);
            bool cutoutOk = EngineService.CheckCutoutModel(out var cutoutMissing);
            var summary = EngineService.ReportSummary(enginesOk, enginesMissing, cutoutOk, cutoutMissing);
            AddReportLine("超分 / 补帧引擎", summary.EnginesLine, summary.EnginesOk);
            AddReportLine("抠图模型 rembg", summary.CutoutLine, summary.CutoutOk);
            AddReportSection("功能自检（必需 / 可替代 / 选装）");
            var funcs = GetCheckFunctionsCached(out bool funcsComplete);
            if (!funcsComplete)
                AddReportLine(null, "· 功能组件检查失败，可在设置里重新检测", false);
            foreach (var (name, okk) in funcs)
            {
                var kind = CheckFeatureKindOf(name);
                bool? mark = okk ? (bool?)true : (kind == CheckFeatureKind.Optional ? (bool?)null : false);
                AddReportLine(null, FormatFeatureLine(name, okk, kind), mark);
            }
            AddReportSection("引擎 / 模型（必需 / 可替代 / 选装）");
            foreach (var (name, present) in EngineHealth())
            {
                var kind = EngineKindOf(name);
                bool? mark = present ? (bool?)true : (kind == CheckFeatureKind.Optional ? (bool?)null : false);
                AddReportLine(null, FormatEngineLine(name, present, kind), mark);
            }

            AppendSelectableReportBlock(detailsPanel, "完整自检报告文本（已保存）", AppSettings.SelfCheckReport);
            string latestVk = (VulkanCheck.Report ?? "").Trim();
            if (latestVk.Length > 0)
            {
                string latestLabel = recheckState.ManualAttempted
                    ? (recheckState.VulkanReportFresh ? "Vulkan 自检报告（本次手动重检）" : "Vulkan 自检报告（上次结果，非本次手动重检）")
                    : "Vulkan 自检报告（当前最新设备层结果）";
                AppendSelectableReportBlock(detailsPanel, latestLabel, latestVk);
            }
            if (!string.IsNullOrWhiteSpace(AppSettings.VulkanReport)
                && !string.Equals((AppSettings.VulkanReport ?? "").Trim(), latestVk, StringComparison.Ordinal))
                AppendSelectableReportBlock(detailsPanel, "Vulkan 自检报告（已保存快照）", AppSettings.VulkanReport);
            AppendSelectableReportBlock(detailsPanel, "预览页状态快照（最近一次操作时记录）", AppSettings.PreviewDiag);
        }
        finally
        {
            _activeReportHost = null;
        }
    }
    /// <summary>两个设备名是否指同一张卡(容忍 "(TM)"/"Intel(R)"/空白/大小写/GeForce↔NVIDIA 写法差异)。
    /// 【回归修复】旧实现先 Replace("r","") 再 Replace("geforce","nvidia"),把 GeForce/Radeon/RTX 全改坏
    /// 且用任意子串包含掩盖误配;现在统一委托 Core.GpuSelectionRules(先按 token 归一化再比较,可单测)。</summary>
    private static bool GpuNameMatches(string? a, string? b)
        => AlhPro.Core.GpuSelectionRules.NameMatches(a, b);
    /// <summary>从当前真实 Vulkan 枚举表解析已知设备的成对(编号, 真实设备名)。
    /// 设备表为空/未探测到该编号/名称为空返回 false —— 绝不按同索引注册表或显示标签编造名称。</summary>
    private static bool TryResolveKnownGpu(int id, out AlhPro.Core.GpuSelection selection)
    {
        var devs = VulkanCheck.Devices;
        var entries = new System.Collections.Generic.List<AlhPro.Core.GpuDeviceEntry>(devs.Count);
        foreach (var d in devs) entries.Add(new AlhPro.Core.GpuDeviceEntry(d.Id, d.Name));
        return AlhPro.Core.GpuSelectionRules.TrySelectKnownDevice(id, entries, out selection);
    }

    private void AddReportLine(string? label, string value, bool? ok)
    {
        var tb = new TextBlock
        {
            Text = label != null ? label + ": " + value : value,
            FontSize = 12,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        if (ok == true) tb.Foreground = ToneBrush(AlhPro.Core.DeviceCheckTone.Good);
        else if (ok == false) tb.Foreground = ToneBrush(AlhPro.Core.DeviceCheckTone.Error);
        (_activeReportHost ?? SelfCheckReport).Children.Add(tb);
    }

    private void AddReportSection(string title)
    {
        (_activeReportHost ?? SelfCheckReport).Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 8, 0, 0),
            IsTextSelectionEnabled = true,
        });
    }
    private void SelfCheckOk_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try { SelfCheckOverlay.Visibility = Visibility.Collapsed; } catch { }
        AppSettings.SelfCheckDone = true;   // 自检已完成(点确定),后续非首次/更新不再弹
        // 只记录"用户已确认看过本版本自检结果"，不充当设备探测通过/硬件可用；失败结论由 VulkanCheck 缓存自行保守处理。
        AppSettings.SelfCheckDisplayVersion = UpdateChecker.CurrentVersion;
        try { AppSettings.Save(); } catch { }
        _ = MaybeShowUpdateSurveyAsync();   // 自检「确定」后再弹问卷(串行,不叠窗)
    }

    /// <summary>更新后问卷:自检「确定」之后串行弹。前往填写→跨版本永不再弹;关闭→下次启动 50% 概率再弹。</summary>
    private async Task MaybeShowUpdateSurveyAsync()
    {
        try
        {
            string cur = UpdateChecker.CurrentVersion;
            // 【2026-11-21】前两次启动一律不弹:新装用户先安安静静用两次,第三次再说。
            if (AppSettings.LaunchCount < SurveyMinLaunch)
            {
                AppLogger.Info($"问卷:第 {AppSettings.LaunchCount} 次启动,还没到第 {SurveyMinLaunch} 次,本次不弹");
                return;
            }
            // 【跨版本】填写过 → 以后任何版本都不再弹(不是只这一版)
            if (!string.IsNullOrEmpty(AppSettings.SurveyShownVersion)) return;
            // 关闭过 → 下次启动 50% 概率再弹(50% 不弹)
            if (!string.IsNullOrEmpty(AppSettings.SurveyClosedVersion) && Random.Shared.NextDouble() >= 0.5) return;
            var dlg = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                Title = "诚邀填写问卷",
                Content = "感谢使用 ALH Pro!欢迎花约 1 分钟填写这份问卷,帮助作者把软件做得更好(新老用户都欢迎反馈)。",
                PrimaryButtonText = "前往填写",
                CloseButtonText = "关闭",
                XamlRoot = this.XamlRoot,
            };
            // 【2026-10-16】走串行闸门;弹不出来(超时/异常)当"这次不弹"处理:既不算填写过,也不算关闭过。
            var (shownSurvey, r) = await ALHPro.SafeDialog.TryShowAsync(dlg, "问卷邀请");
            if (!shownSurvey) return;
            if (r == ContentDialogResult.Primary)
            {
                TryOpenExternalUrl(SurveyUrl, "问卷");
                AppSettings.SurveyShownVersion = cur;   // 填写过 → 永久(跨版本)
            }
            else
            {
                AppSettings.SurveyClosedVersion = cur;   // 关闭过 → 下次启动 50%
            }
            try { AppSettings.Save(); } catch { }
        }
        catch { }
    }

    /// <summary>问卷最早在第几次启动之后才弹(含这一次)。</summary>
    private const int SurveyMinLaunch = 3;

    /// <summary>更新后问卷链接(问卷星)。</summary>
    private const string SurveyUrl = "https://v.wjx.cn/vm/mBmsLtb.aspx#";

    /// <summary>自检报告(正式措辞,无口水词、无括号小提示;与设置页共用同一文本)。</summary>
    private string BuildSelfCheckReport(bool enginesOk)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var funcs = GetCheckFunctionsCached(out bool funcsComplete);
        if (!funcsComplete) throw new InvalidOperationException("功能组件检查未完成");
        var sb = new System.Text.StringBuilder();
        sb.Append("本机自检报告").Append('\n').Append('\n');
        if (VulkanCheck.Devices.Count > 0)
            sb.Append("计算设备: ").Append(string.Join(" / ", VulkanCheck.Devices.Select(d => "GPU " + d.Id + " · " + d.Name))).Append('\n');
        else if (VulkanCheck.ProbeConcluded)
            sb.Append("计算设备: 未检测到可用的 GPU").Append('\n');
        else
        {
            var rec = GpuInfo.GetAdapterNames();
            if (rec.Count > 0)
                sb.Append("计算设备: ").Append(string.Join(" / ", rec.Select((n, i) => "GPU " + i + " · " + n))).Append('\n');
            else
                sb.Append("计算设备: 未检测到可用的 GPU").Append('\n');
        }
        int chosen = AppSettings.GpuIndex;
        if (chosen >= 0 && !string.IsNullOrWhiteSpace(GpuInfo.GetEngineDeviceName(chosen)))
            sb.Append("推荐计算设备: GPU ").Append(chosen).Append(" · ").Append(GpuInfo.GetEngineDeviceName(chosen)).Append('\n');
        sb.Append("显存: ").Append(MeasuredVramGBText(true)).Append('\n');
        try { sb.Append("系统内存: ").Append(SafeRender.TotalRamGB.ToString("0.#", inv)).Append(" GB").Append('\n'); } catch { }
        try { sb.Append("处理器: ").Append(SafeRender.CpuName).Append(" · ").Append(SafeRender.CpuCoreCount).Append(" 核").Append('\n'); } catch { }
        try
        {
            var drv = GpuInfo.GetDriverVersions();
            if (drv.Count > 0 && !string.IsNullOrWhiteSpace(drv[0])) sb.Append("显卡驱动: ").Append(drv[0]).Append('\n');
        }
        catch { }
        sb.Append("DirectML / ONNX 加速: ").Append(ALHPro.EsrganOnnxService.DmlFallbackOk >= 0 ? "可用" : "不可用").Append('\n');
        // 【2026-09-26 修】与浮层报告同一处纯函数(EngineService.ReportSummary):引擎行只反映超分/补帧引擎、
        // 并打印具体缺哪一项;抠图模型单列 —— 两处报告以前各拼一份字符串,很容易改一处漏一处。
        EngineService.CheckEngines(out var enginesMissing);
        bool cutoutOk = EngineService.CheckCutoutModel(out var cutoutMissing);
        var summary = EngineService.ReportSummary(enginesOk, enginesMissing, cutoutOk, cutoutMissing);
        sb.Append("超分 / 补帧引擎: ").Append(summary.EnginesLine).Append('\n');
        sb.Append("抠图模型 rembg: ").Append(summary.CutoutLine).Append('\n');
        sb.Append('\n').Append("功能自检（必需 / 可替代 / 选装）").Append('\n');
        foreach (var (name, okk) in funcs)
            sb.Append(FormatFeatureLine(name, okk, CheckFeatureKindOf(name))).Append('\n');
        sb.Append('\n').Append("引擎 / 模型（必需 / 可替代 / 选装）").Append('\n');
        foreach (var (name, present) in EngineHealth())
            sb.Append(FormatEngineLine(name, present, EngineKindOf(name))).Append('\n');
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>引擎与模型安装状态(自检可执行化:缺啥一目了然,配合「打开引擎目录」补齐)。
    /// 展示时按 必需/可替代/选装 标注；waifu2x 只用于可选预处理降噪，不再充当超分路线。</summary>
    private static (string name, bool present)[] EngineHealth()
    {
        var list = new System.Collections.Generic.List<(string, bool)>();
        try
        {
            var reExe = EngineService.FindRealESRGAN();
            var cuganExe = EngineService.FindRealCugan();
            var wfExe = EngineService.FindWaifu2x();
            bool rifeExe = VideoService.RifePath != null;
            list.Add(("waifu2x 引擎（仅预处理降噪）", wfExe != null));
            list.Add(("realesrgan 引擎", reExe != null));
            list.Add(("realcugan 引擎", cuganExe != null));
            // 真正必需的是"引擎 + 它自带的 ncnn 权重"(权重在 engines/<引擎>/models*/ 里)
            list.Add(("waifu2x 自带权重", EngineService.HasNcnnWeights(wfExe)));
            list.Add(("realesrgan 自带权重", EngineService.HasNcnnWeights(reExe)));
            list.Add(("realcugan 自带权重", EngineService.HasNcnnWeights(cuganExe)));
            list.Add(("ffmpeg 引擎", VideoService.FfmpegPath != null));
            list.Add(("rife 引擎", rifeExe));
            // 【2026-09-18 用户要求:"不要写什么超分模型缺失,根本就没有缺失"(一些设备上)
            // 根因:ONNX 只是 DirectML **备选**路径、不随包发布,而 N 卡上真正干活的是 ncnn 引擎
            // → 正常环境却被列成"超分模型 ONNX: 缺失"、功能判不可用、自检整体失败 ✗(用户看到的"样子不一样了")。
            // 现在:引擎在 → **不列 ONNX 行**(缺它完全不影响使用);引擎不在 → 才列出 ONNX 备选(那时它是关键)。
            bool reOnnx = ALHPro.EsrganOnnxService.FindModel() != null;
            bool waifuOnnx = ALHPro.EsrganOnnxService.FindWaifu2xModel() != null;
            if (reExe == null) list.Add(("超分模型 ONNX(DirectML 备选)", reOnnx));
            if (wfExe == null) list.Add(("预处理降噪模型 waifu2x ONNX(DirectML 备选)", waifuOnnx));
            if (!rifeExe) list.Add(("补帧模型 ONNX(DirectML 备选)", ALHPro.RifeOnnxService.Available()));
            // 【2026-09-26 修】这一行原先写的是 `EngineService.CheckEngines(out _)` —— 那是**整机引擎健康**
            // (waifu2x/realesrgan/ffmpeg/rife/realcugan 全齐才算 true),与"抠图模型"根本不是一回事:
            // 缺 waifu2x 但装着抠图模型的机器会被显示成"抠图模型 rembg: 缺失"(假阳性),反之亦然。
            // 现在用**只检查抠图模型**的专用判据(与上一行的"抠图模型 rembg"同一来源)。
            list.Add(("抠图模型 rembg", EngineService.CheckCutoutModel(out _)));
            list.Add(("音频模型 Demucs", ALHPro.AudioEnhanceService.FindModel() != null));
            list.Add(("音频模型 LavaSR", ALHPro.LavaSrService.Available()));
        }
        catch { }
        return list.ToArray();
    }

    /// <summary>各功能自检:图片照片/图片动漫/视频超分改接 DeviceUpscaleAvailability.Detect() 的真实路线判定
    /// (图片照片=Real-ESRGAN ncnn 权重或 ONNX 备用；图片动漫=Real-CUGAN 权重；视频超分=ffmpeg + 图像路线；
    /// 移除 waifu2x 误判)；其余功能按事实判据。只由缓存刷新入口调用，界面读取走 GetCheckFunctionsCached。</summary>
    private static (string name, bool ok)[] CheckFunctionsCore(out bool complete)
    {
        complete = false;
        var list = new System.Collections.Generic.List<(string, bool)>();
        try
        {
            var upscale = ALHPro.DeviceUpscaleAvailability.Detect();
            bool ff = VideoService.FfmpegPath != null;
            bool rife = VideoService.RifePath != null || ALHPro.RifeOnnxService.Available();
            bool audioModel = ALHPro.AudioEnhanceService.FindModel() != null;
            bool lavasr = ALHPro.LavaSrService.Available();
            list.Add(("图片放大", upscale.Photo));
            list.Add(("动漫放大", upscale.Anime));
            list.Add(("视频超分", ff && upscale.Video));
            list.Add(("视频补帧", rife));
            list.Add(("图片抠图", EngineService.CheckCutoutModel(out _)));   // 【2026-09-26 修】= rembg 抠图模型是否存在(原先错用了整机引擎健康)
            list.Add(("音频增强", audioModel));
            list.Add(("音频升采样", lavasr));
            complete = true;
        }
        catch { }
        return list.ToArray();
    }

    /// <summary>读取功能组件判定缓存；设置页打开/切换选项走这里，避免每次在 UI 线程递归扫描 engines。
    /// 首次无缓存才扫描一次（扫描在锁外进行，锁只用于读写缓存）；手动重新检测通过
    /// <see cref="RefreshCheckFunctionsCache"/> 强制重扫，旧代次扫描的结果不会覆盖新结果。</summary>
    private (string name, bool ok)[] GetCheckFunctionsCached(out bool complete)
    {
        long version;
        lock (_checkFunctionsCacheLock)
        {
            if (_checkFunctionsCache is { } cached)
            {
                complete = _checkFunctionsCacheComplete;
                return cached;
            }
            version = _checkFunctionsCacheVersion;
        }
        var funcs = CheckFunctionsCore(out complete);
        lock (_checkFunctionsCacheLock)
        {
            // 只允许同代次且尚无更新缓存时提交；手动重检已提交的新结果绝不被旧扫描覆盖。
            if (version == _checkFunctionsCacheVersion && _checkFunctionsCache is null)
            {
                _checkFunctionsCache = funcs;
                _checkFunctionsCacheComplete = complete;
            }
        }
        return funcs;
    }

    /// <summary>强制重新扫描引擎/权重并替换缓存（启动自检/手动重新检测使用，绝不能拿旧缓存当新结果）。
    /// 扫描在锁外进行，只短暂持锁取代次和提交结果；若期间缓存被作废则丢弃本次过期结果。</summary>
    private (string name, bool ok)[] RefreshCheckFunctionsCache(out bool complete)
    {
        long version;
        lock (_checkFunctionsCacheLock)
        {
            version = _checkFunctionsCacheVersion;
        }
        var funcs = CheckFunctionsCore(out complete);
        lock (_checkFunctionsCacheLock)
        {
            if (version == _checkFunctionsCacheVersion)
            {
                _checkFunctionsCache = funcs;
                _checkFunctionsCacheComplete = complete;
            }
        }
        return funcs;
    }

    private void InvalidateCheckFunctionsCache()
    {
        lock (_checkFunctionsCacheLock)
        {
            _checkFunctionsCacheVersion++;
            _checkFunctionsCache = null;
            _checkFunctionsCacheComplete = false;
        }
    }

    /// <summary>生成显卡下拉选项：每项都带真实引擎 id 与真实卡名；查不到名字时 Name 为 null，不编造合成名称。
    /// 重检/探测在途或已有结论却无设备时不列注册表猜测项（由调用方显示检测中/未检测到）。</summary>
    private static (System.Collections.Generic.List<(int Id, string? Name, string Label)> Items, int RecommendedId) BuildGpuChoices()
    {
        var items = new System.Collections.Generic.List<(int Id, string? Name, string Label)>();
        int recommendedId = 0;
        try
        {
            if (ALHPro.VulkanCheck.IsRechecking) return (items, recommendedId);
            var devs = ALHPro.VulkanCheck.Devices;
            if (devs.Count > 0)
            {
                int rec = -1;
                foreach (var d in devs)
                {
                    string? name = string.IsNullOrWhiteSpace(d.Name) ? null : d.Name.Trim();
                    string label = name != null ? $"GPU {d.Id} · {name}" : $"GPU {d.Id}";
                    items.Add((d.Id, name, label));
                    if (rec < 0 && name != null && !GpuInfo.IsIntegratedGPU(name)) rec = d.Id;
                }
                recommendedId = rec >= 0 ? rec : devs[0].Id;
                return (items, recommendedId);
            }
            // 后台探测进行中或已得出"无可用设备"结论：不按注册表顺序猜卡。
            if (ALHPro.VulkanCheck.ProbeConcluded || ALHPro.VulkanCheck.Done) return (items, recommendedId);
            var names = GpuInfo.GetAdapterNames();
            var (regLabels, regRec) = GpuInfo.BuildLabels();
            for (int i = 0; i < regLabels.Count; i++)
            {
                string? name = i < names.Count && !string.IsNullOrWhiteSpace(names[i]) ? names[i].Trim() : null;
                string label = name != null ? $"GPU {i} · {name}" : $"GPU {i}";
                if (i == regRec) label += "（推荐）";
                items.Add((i, name, label));
            }
            recommendedId = regRec >= 0 ? regRec : 0;
        }
        catch { }
        return (items, recommendedId);
    }
    /// <summary>生成设备下拉标签与推荐编号:优先【引擎实际枚举】(VulkanCheck.Devices,含引擎真实 -g 编号),
    /// 引擎未枚举时退回注册表顺序。引擎枚举才是用户真正能用的设备,避免"注册表选GPU1实际用GPU0"错位。
    /// 返回 (labels, recommended, ids):ids[i] = 第 i 个下拉项对应的【引擎真实 -g 编号】(可能≠i,必须用它传给引擎)。
    /// </summary>
    private static (System.Collections.Generic.List<string> labels, int recommended, System.Collections.Generic.List<int> ids) BuildGpuLabels()
    {
        var labels = new System.Collections.Generic.List<string>();
        var ids = new System.Collections.Generic.List<int>();
        try
        {
            // 引擎枚举(VulkanCheck 启动时用 waifu2x 引擎跑过,Devices = 引擎真实 -g 编号表)
            var devs = ALHPro.VulkanCheck.Devices;
            int recommended = -1;
            if (devs.Count > 0)
            {
                for (int i = 0; i < devs.Count; i++)
                {
                    var d = devs[i];
                    labels.Add($"GPU {d.Id} · {d.Name}");
                    ids.Add(d.Id);   // 记录下拉项 i 对应的【引擎真实 -g 编号】(可能≠i)
                    // 推荐:非 Intel/AMD 核显的第一张(通常就是独立 NVIDIA)
                    if (recommended < 0 && IsDiscreteGpu(d.Name)) recommended = d.Id;
                }
                if (recommended < 0) recommended = devs[0].Id;   // 全核显/未知:第一张
                return (labels, recommended, ids);
            }
            // 引擎未枚举(检测没跑成):退回注册表顺序(旧逻辑,id=索引)
            var (regLabels, regRec) = GpuInfo.BuildLabels();
            for (int i = 0; i < regLabels.Count; i++) ids.Add(i);
            return (regLabels, regRec, ids);
        }
        catch { return (labels, -1, ids); }
    }

    /// <summary>判断是否独立显卡(非 Intel/AMD 核显):与 GpuInfo.ScoreDeviceName 同一套特征(含新版 "Intel(R) Graphics" 核显名)。</summary>
    private static bool IsDiscreteGpu(string name) => !GpuInfo.IsIntegratedGPU(name);

    /// <summary>启动兼容性自检:对"旧版/精简系统、无独显、AMD/Intel 显卡(走 ONNX/CPU 兜底)"给出黄字提示,
    /// 让用户一眼知道"为何慢 / 为何走 CPU / 该更新驱动"。全程只提示、不阻断。</summary>
    private static void LogCompatibilityWarnings()
    {
        try
        {
            // ① Windows 10 旧版/精简版(可能缺运行库/WinRT 依赖,导致引擎/启动问题)
            try
            {
                var v = Environment.OSVersion.Version;
                if (v.Major == 10 && v.Minor == 0 && v.Build > 0 && v.Build < 19041)
                    AppLogger.Warn("⚠ 系统版本较旧(旧版/精简版 Win10):可能缺少运行库/WinRT 依赖,若启动异常请升级到 Win10 22H2 或 Win11。");
            }
            catch { }
            // ② 是否有独立显卡(纯核显 → 视频处理会很慢)
            bool hasDedicated = false;
            var devs = ALHPro.VulkanCheck.Devices;
            foreach (var d in devs) if (!ALHPro.GpuInfo.IsIntegratedGPU(d.Name)) { hasDedicated = true; break; }
            if (devs.Count > 0 && !hasDedicated)
                AppLogger.Warn("⚠ 未检测到独立显卡(纯核显/核显):视频超分/补帧会明显变慢,建议用 CPU 或勾选「兼容模式」。");
            // ③ 存在 AMD/Intel 显卡(非 NVIDIA)→ 相关引擎走 ONNX/CPU 兜底,速度较慢(黄字提醒)
            foreach (var d in devs)
            {
                var n = d.Name;
                if (n.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                    AppLogger.Warn($"⚠ 检测到 {n}:部分引擎(超分/补帧)可能走 ONNX/CPU 兜底,速度会偏慢;建议优先选 NVIDIA 独显。");
            }
        }
        catch { }
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // ShowView 同步导航时会回到这里,挡掉以免再进一次 ShowView(反复重建页面)。
        if (_syncingNav) return;
        if (NavList.SelectedItem is ListViewItem item && item.Tag is string tag)
            ShowView(tag);
    }

    // ---------- 更新检查 ----------
    /// <summary>【审查 B5】用户已勾选「不再提示更新」时立即收起已显示的更新提示条(供显示/在途回包复查)。</summary>
    private void CollapseUpdateBarIfHidden()
    {
        try
        {
            if (AppSettings.HideUpdatePopup) UpdateBar.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    /// <summary>更新检查主循环(后台,不阻塞前台)。【2026-09-17 按用户要求整改】
    /// 用户原话:"可以弹并且启动的时候要检查,并且弹除非用户关闭则此次使用不弹,
    /// 并且首次启动要一直检查直到有弹窗或者是当前就是最新版"。
    /// 逻辑:
    /// ① 设置勾选「不再提示更新」→ 全程不显示(30 分钟一轮);
    /// ② 启动先看有没有上次记录待提示的新版 → 有就直接显示;
    /// ③ 否则检查:【发现新版立即弹】—— 原来故意等 10 分钟(给作者留上传时间),
    ///    结果横幅会在用户正常使用时突然冒出来(用户真机反馈);现在查到就弹,点 ✕ 本次运行不再弹;
    /// ④ 检查失败(国内常连不上 GitHub)→ 【一直重试】直到"弹出更新提示"或"确认已是最新"为止,
    ///    前 10 次每 90 秒、之后每 5 分钟(不无限高频打扰网络);拿到结论后才回到 30 分钟例行检查。</summary>
    private async Task CheckUpdateSilentAsync()
    {
        int failStreak = 0;
        while (true)
        {
            bool decided = false;   // 本轮是否拿到"确定结论"(发现新版 / 已是最新)
            try
            {
                if (AppSettings.HideUpdatePopup)
                {
                    if (!string.IsNullOrEmpty(AppSettings.PendingUpdateTag))
                    {
                        AppSettings.PendingUpdateTag = "";
                        AppSettings.Save();
                    }
                    try { DispatcherQueue.TryEnqueue(CollapseUpdateBarIfHidden); } catch { }
                    await Task.Delay(TimeSpan.FromMinutes(30)).ConfigureAwait(false);
                    continue;
                }
                // 上次已记录待提示的新版(启动直接显示,不用再等)
                if (!string.IsNullOrWhiteSpace(AppSettings.PendingUpdateTag))
                {
                    string pendingTag = AppSettings.PendingUpdateTag;
                    AppSettings.PendingUpdateTag = ""; AppSettings.Save();   // 已取走
                    // 【2026-11-14 修复】pendingTag 是上一次运行留下的"发现新版"记录,升级到该版本后
                    // 它仍然躺在设置里,启动就无条件弹横幅 —— 用户明明已经是最新,却还看到"发现新版本"。
                    // 显示之前先按版本比一次:不比当前新的记录直接丢掉。
                    if (!AppSettings.HideUpdatePopup && IsTagNewerThanCurrent(pendingTag))
                    {
                        var tagToShow = pendingTag;
                        DispatcherQueue.TryEnqueue(() => ShowUpdateBar(tagToShow));
                    }
                    else if (AppSettings.HideUpdatePopup)
                    {
                        try { DispatcherQueue.TryEnqueue(CollapseUpdateBarIfHidden); } catch { }
                        AppLogger.Info("[更新] 已勾选「不再提示更新」,丢弃待提示记录且不显示提示条");
                    }
                    else
                    {
                        AppLogger.Info($"[更新] 丢弃过期的待提示 {pendingTag}(当前已是 v{UpdateChecker.CurrentVersion},不需要更新)");
                    }
                    decided = true;
                }
                else
                {
                    var r = await UpdateChecker.CheckAsync().ConfigureAwait(false);
                    if (r is { HasNew: true })
                    {
                        var (_, tag, _) = r.Value;
                        if (AppSettings.HideUpdatePopup)
                        {
                            // 【审查 B5】检查在途期间用户勾了「不再提示更新」→ 返回后不再弹条、也不再写待提示记录。
                            AppSettings.PendingUpdateTag = "";
                            try { DispatcherQueue.TryEnqueue(CollapseUpdateBarIfHidden); } catch { }
                            AppLogger.Info($"[更新] 检查到新版本 {tag},但用户已勾选「不再提示更新」→ 不显示提示条");
                        }
                        else
                        {
                            AppSettings.PendingUpdateTag = tag; AppSettings.Save();
                            // 【改】查到就弹,不再延迟 10 分钟(否则横幅会在用户正常使用时突然出现)
                            DispatcherQueue.TryEnqueue(() => ShowUpdateBar(tag));
                        }
                        decided = true;
                    }
                    else if (r is not null)
                    {
                        AppLogger.Info($"[更新] 已是最新(v{UpdateChecker.CurrentVersion}),本轮检查结束");
                        decided = true;
                    }
                    // r == null = 网络不通/接口失败 → decided 保持 false,下面重试
                }
            }
            catch { }
            if (decided)
            {
                failStreak = 0;
                try { await Task.Delay(TimeSpan.FromMinutes(30)).ConfigureAwait(false); } catch { return; }
                continue;
            }
            // 没拿到结论 → 一直重试(用户要求)
            failStreak++;
            int waitSec = failStreak <= 10 ? 90 : 300;
            AppLogger.Info($"[更新] 第 {failStreak} 次检查没拿到结果(网络不通?),{waitSec} 秒后重试");
            try { await Task.Delay(TimeSpan.FromSeconds(waitSec)).ConfigureAwait(false); } catch { return; }
        }
    }

    /// <summary>这个 tag 是不是比当前版本新。解析不出来一律当"不新"(宁可不弹,也不误报)。</summary>
    private static bool IsTagNewerThanCurrent(string? tag)
        => AlhPro.Core.UpdateTag.IsNewer(tag, UpdateChecker.CurrentVersion);

    /// <summary>显示顶部「发现新版本」横幅(不弹窗,温和不打断;点按钮跳转,点 ✕ 本次不再显示)。
    /// 用户点关闭 → 本次运行不再提示,下次启动仍会显示,除非设置勾选「不再提示更新」。</summary>
    private void ShowUpdateBar(string latestTag)
    {
        try
        {
            if (AppSettings.HideUpdatePopup)
            {
                // 【审查 B5】显示前复查:在途检查/队列里的旧回调一律不得再弹;顺手清掉待提示记录。
                if (!string.IsNullOrEmpty(AppSettings.PendingUpdateTag))
                {
                    AppSettings.PendingUpdateTag = "";
                    AppSettings.Save();
                }
                CollapseUpdateBarIfHidden();
                return;
            }
            if (_updatePromptShownThisRun) return;   // 本次运行已提醒过(用户本次点过关闭),不再重复显示
            if (!IsTagNewerThanCurrent(latestTag)) return;   // 【2026-11-14】不比当前新的,一律不弹
            _updatePromptShownThisRun = true;
            string cur = UpdateChecker.CurrentVersion;
            UpdateBarText.Text = $"发现新版本 {latestTag}(当前 v{cur}) — 建议更新以获得新功能与修复。更新免费,官网 / GitHub / 网盘三个渠道任选;更新不会丢失您的设置。";
            UpdateBar.Visibility = Visibility.Visible;
        }
        catch { }
    }

    // ============ 广告动态区(5 张卡本地 60s 轮播) ============
    /// <summary>点「✕」后直到该时刻不再显示广告(内存,不写设置;重启=默认MinValue,自动恢复显示)。
    /// 本次运行逻辑:点✕设为 Now+2 小时,期间 RenderAds/RotateAd 一律隐藏。</summary>
    private DateTime _adHiddenUntil = DateTime.MinValue;
    private System.Threading.CancellationTokenSource? _adCts;
    private int _adRotateIdx;           // 当前轮播到第几张卡
    private readonly System.Collections.Generic.List<int> _adRecent = new();   // 最近显示过的广告索引(用于随机轮播时避开最近4条)
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _adRotateTimer;   // 60s 本地轮播定时器
    /// <summary>广告是否因「本次点✕」而处于隐藏期(距 2 小时未到)。</summary>
    private bool AdIsHiddenNow => DateTime.Now < _adHiddenUntil;

    /// <summary>广告区本地兜底占位图路径(与收款码同款:发布版根目录 ad_placeholder.png,经 csproj CopyToOutput 拷入)。</summary>
    private static string AdPlaceholderPath => System.IO.Path.Combine(AppContext.BaseDirectory, "ad_placeholder.png");

    /// <summary>兜底占位图 BitmapImage;文件缺失也返回 null(调用方再兜底隐藏)。</summary>
    private static BitmapImage? AdPlaceholderImage()
    {
        try
        {
            if (System.IO.File.Exists(AdPlaceholderPath))
                return new BitmapImage(new Uri(AdPlaceholderPath));
        }
        catch { }
        return null;
    }

    /// <summary>启动广告后台活动:60s 轮播定时器 + 10min 网络轮询(广告默认显示;本次运行点✕或设置隐藏则不显示)。</summary>
    private void StartAdActivity()
    {
        try
        {
            if (AdIsHiddenNow) return;
            StartAdRotateTimer();
            if (_adCts is { IsCancellationRequested: false }) return;   // 已在跑
            _adCts = new System.Threading.CancellationTokenSource();
            var ct = _adCts.Token;
            _ = Task.Run(async () =>
            {
                await AdFetcher.RefreshAsync(() => DispatcherQueue.TryEnqueue(RenderAds), ct).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(RenderAds);
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(AdFetcher.PollInterval, ct).ConfigureAwait(false);
                        await AdFetcher.RefreshAsync(() => DispatcherQueue.TryEnqueue(RenderAds), ct).ConfigureAwait(false);
                        DispatcherQueue.TryEnqueue(RenderAds);
                        DispatcherQueue.TryEnqueue(RotateAd);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* 轮询异常忽略 */ }
                }
            }, ct);
        }
        catch { }
    }

    /// <summary>停止广告后台活动:停 60s 轮播定时器 + Cancel 网络轮询(用户彻底关闭广告时调用)。</summary>
    private void StopAdActivity()
    {
        try { _adRotateTimer?.Stop(); } catch { }
        try { _adCts?.Cancel(); } catch { }
    }

    /// <summary>启动:立即用默认内容渲染 + 每 10 分钟轮询(作者改 ad/adN.json push,用户侧最长 10 分钟看到新内容);本地每 30 秒轮播一张卡。
    /// 【2026-10-04】RefreshAsync 传了回调:每拉到一张在线广告就重绘一次,不用等整轮跑完 —— 这就是"广告等好久都不出现"的那一半修复。</summary>
    private async Task InitAdAsync()
    {
        // 本次运行点「✕」或设置隐藏 → 不显示也不轮询(重启恢复)
        if (AdIsHiddenNow) return;
        // 【2026-10-17 用户要求】先把**上次成功拉到的那份广告**从本地读回来(顺带清一次广告图缓存,留住它引用的图):
        // 打开软件就能看到上次的广告,不必先摆两张内置兜底卡等网络;网络那边只负责"检测有没有更新"。
        bool fromCache = AdFetcher.LoadCachedAds();
        try { AdFetcher.PruneImageCache(AlhPro.Core.AdCache.ReferencedImageNames(AdFetcher.Latest)); } catch { }
        if (fromCache)
        {
            var savedAt = AdFetcher.CacheSavedUtc == DateTime.MinValue
                ? "时间未知"
                : AdFetcher.CacheSavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            AppLogger.Info($"广告:已载入本地缓存 {AdFetcher.Latest.Length} 张(上次保存 {savedAt})");
        }
        // 缓存读到了就渲染真广告,读不到才用内置兜底;再异步拉取覆盖
        DispatcherQueue.TryEnqueue(() => { RenderAds(); StartAdRotateTimer(); });
        _adCts = new System.Threading.CancellationTokenSource();
        var ct = _adCts.Token;
        await AdFetcher.RefreshAsync(() => DispatcherQueue.TryEnqueue(RenderAds), ct).ConfigureAwait(false);   // 首次拉取(替换默认)
        DispatcherQueue.TryEnqueue(RenderAds);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(AdFetcher.PollInterval, ct).ConfigureAwait(false);
                await AdFetcher.RefreshAsync(() => DispatcherQueue.TryEnqueue(RenderAds), ct).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(RenderAds);
                DispatcherQueue.TryEnqueue(RotateAd);   // 拉新后立即刷到新内容
            }
            catch (OperationCanceledException) { break; }
            catch { /* 轮询异常忽略 */ }
        }
    }

    /// <summary>当前卡片对应的"取图批次":每次翻页 +1,用来丢弃翻页前那次下载的结果。</summary>
    private int _adImageToken;

    /// <summary>把远程广告图设为 AdImage。【2026-09-17 用户要求:图片也要显示出来】
    /// 走 AdFetcher.FetchImageToTempAsync —— 先 api.github.com contents(本机唯一稳定的通道),再 jsDelivr/镜像,
    /// 拿到字节写进本地缓存文件再交给 BitmapImage(本地文件一定能显示,不会出现"网络图加载不出");
    /// 全部失败才隐藏图框(不裂图)。卡片文字先渲染,图片后到就后显示。
    /// 【2026-10-04】加 <paramref name="token"/>:广告列表一拉完就后台预取,图多数已在本地,这里几乎是瞬间;
    /// 若翻页了(批次不同)就丢弃这次结果,避免把上一张卡的图盖到新卡上。
    /// 【2026-10-17】传 preferLocal:本地已有旧图就先显示出来、刷新放后台 —— 启动就能看到上次那条广告的图。</summary>
    private async void SetAdImage(string? url, int token)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) { if (token == _adImageToken) AdImageFrame.Visibility = Visibility.Collapsed; return; }
            var local = await AdFetcher.FetchImageToTempAsync(url, preferLocal: true);
            if (token != _adImageToken) return;                     // 已经翻到别的卡了:这次结果作废
            if (string.IsNullOrWhiteSpace(local)) { AdImageFrame.Visibility = Visibility.Collapsed; return; }
            AdImage.Source = new BitmapImage(new Uri(local));
            AdImageFrame.Visibility = Visibility.Visible;
        }
        catch { if (token == _adImageToken) { try { AdImageFrame.Visibility = Visibility.Collapsed; } catch { } } }
    }

    /// <summary>渲染当前轮播的广告卡(必须在 UI 线程)。数据为空或用户已关/本次已关 → 隐藏。</summary>
    public void RenderAds()
    {
        try
        {
            var ads = AdFetcher.Latest;
            if (AdIsHiddenNow || ads is not { Length: > 0 })
            {
                AdCard.Visibility = Visibility.Collapsed;
                return;
            }
            int idx = _adRotateIdx % ads.Length;
            ShowAdAt(ads[idx]);
            AdCard.Visibility = Visibility.Visible;
        }
        catch { AdCard.Visibility = Visibility.Collapsed; }
    }

    /// <summary>展示一张卡:有图→图文卡;无图→纯文字卡(图隐藏)。</summary>
    private void ShowAdAt(AlhPro.Core.AdInfo ad)
    {
        var ph = AdPlaceholderImage();
        if (!string.IsNullOrWhiteSpace(ad.Image))
        {
            // 先摆占位图、图框亮着,图到了再替换(图已在预取缓存里时几乎是瞬间→不会再看到"占位图挂几秒")
            AdImage.Source = ph;
            AdImageFrame.Visibility = Visibility.Visible;
            SetAdImage(ad.Image, ++_adImageToken);
        }
        else
        {
            // 无图 → 纯文字卡:图隐藏(仅隐藏外框,不占位),标题/文案顶上
            _adImageToken++;                   // 让前一张卡还在下载的图作废
            AdImage.Source = ph;
            AdImageFrame.Visibility = Visibility.Collapsed;
        }
        AdTitle.Text = ad.Title ?? "";
        AdTitle.Visibility = string.IsNullOrWhiteSpace(ad.Title) ? Visibility.Collapsed : Visibility.Visible;
        AdText.Text = ad.Text ?? "";
        AdText.Visibility = string.IsNullOrWhiteSpace(ad.Text) ? Visibility.Collapsed : Visibility.Visible;
        // 「推广」角标:有 sponsor(广告主名)才显示;自己的软广不填 sponsor 即不显示。合规:广告可识别。
        AdSponsorBadge.Visibility = string.IsNullOrWhiteSpace(ad.Sponsor) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(ad.Sponsor))
            AdSponsorText.Text = ad.Sponsor;   // 显示广告主名(默认文案"推广"可被覆盖)
    }

    /// <summary>从 count 个候选中随机选一个索引,避开最近 recentSpan 条(recentHistory 存最近显示过的索引,尾部=最新)。
    /// 若候选数 ≤ recentSpan(无法避开足够多),则退化为随机;选中的索引会追加到 recentHistory(只保留 recentSpan 条)。</summary>
    private static int PickRandomNotRecent(int count, System.Collections.Generic.List<int> recentHistory, int recentSpan)
    {
        if (count <= 0) return 0;
        // 候选 = 不在最近 recentSpan 条里的索引
        var exclude = new System.Collections.Generic.HashSet<int>();
        int n = recentHistory.Count;
        for (int i = Math.Max(0, n - recentSpan); i < n; i++) exclude.Add(recentHistory[i]);
        var pool = new System.Collections.Generic.List<int>();
        for (int i = 0; i < count; i++) if (!exclude.Contains(i)) pool.Add(i);
        int pick;
        if (pool.Count > 0) pick = pool[System.Random.Shared.Next(pool.Count)];
        else pick = System.Random.Shared.Next(count);   // 全部都在冷却 → 退化随机
        recentHistory.Add(pick);
        if (recentHistory.Count > recentSpan) recentHistory.RemoveAt(0);   // 只保留最近 recentSpan 条
        return pick;
    }

    /// <summary>本地轮播:每 30 秒随机切到下一张卡,并避开最近显示过的 4 张(不联网,用缓存)。</summary>
    public void RotateAd()
    {
        var ads = AdFetcher.Latest;
        if (ads is not { Length: > 0 }) return;
        _adRotateIdx = PickRandomNotRecent(ads.Length, _adRecent, 4);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (AdIsHiddenNow) return;
            ShowAdAt(ads[_adRotateIdx]);
            AdCard.Visibility = Visibility.Visible;
        });
    }

    /// <summary>手动切到相对当前的第 delta 张(+1=下一张,-1=上一张),并重置轮播计时(避免刚手动切又被自动跳)。</summary>
    private void GotoAd(int delta)
    {
        var ads = AdFetcher.Latest;
        if (ads is not { Length: > 0 }) return;
        int n = ads.Length;
        _adRotateIdx = ((_adRotateIdx + delta) % n + n) % n;   // 支持负向(-1),并循环
        DispatcherQueue.TryEnqueue(() =>
        {
            if (AdIsHiddenNow) return;
            ShowAdAt(ads[_adRotateIdx]);
            AdCard.Visibility = Visibility.Visible;
        });
        // 手动切换后重置 30s 定时器,避免几秒后又自动跳走
        try { _adRotateTimer?.Stop(); _adRotateTimer?.Start(); } catch { }
    }

    private void AdNext_Click(object sender, RoutedEventArgs e) => GotoAd(+1);
    private void AdPrev_Click(object sender, RoutedEventArgs e) => GotoAd(-1);

    // ---- 触屏横向滑动切换上/下一张 ----
    private double _adDragX;
    private bool _adDragging;
    private void AdCard_ManipulationDelta(object sender, Microsoft.UI.Xaml.Input.ManipulationDeltaRoutedEventArgs e)
    {
        _adDragging = true;
        _adDragX += e.Delta.Translation.X;
    }
    private void AdCard_ManipulationCompleted(object sender, Microsoft.UI.Xaml.Input.ManipulationCompletedRoutedEventArgs e)
    {
        if (!_adDragging) return;
        _adDragging = false;
        // 阈值:滑过约 40px 才触发切换(避免轻点误触)
        if (_adDragX <= -40) GotoAd(+1);          // 左滑=下一张
        else if (_adDragX >= 40) GotoAd(-1);      // 右滑=上一张
        _adDragX = 0;
    }

    /// <summary>启动本地 30 秒轮播定时器(只建一次;UI 线程定时,不联网)。</summary>
    private void StartAdRotateTimer()
    {
        if (_adRotateTimer != null) return;
        _adRotateTimer = DispatcherQueue.CreateTimer();
        _adRotateTimer.Interval = AdFetcher.RotateInterval;
        _adRotateTimer.IsRepeating = true;
        _adRotateTimer.Tick += (_, _) => RotateAd();
        _adRotateTimer.Start();
    }

    private void AdCardTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        // 若刚发生过滑动(拖拽切换),忽略这次点击,避免"想切换却打开了链接"
        if (_adDragging) return;
        var ads = AdFetcher.Latest;
        if (ads is not { Length: > 0 }) return;
        var link = ads[_adRotateIdx % ads.Length]?.Link;
        if (string.IsNullOrWhiteSpace(link)) return;
        TryOpenExternalUrl(link, "广告");
    }

    private void AdClose_Click(object sender, RoutedEventArgs e)
    {
        // 本次运行:点「✕」后 2 小时内不再显示广告(内存记录,重启自动恢复显示)。
        _adHiddenUntil = DateTime.Now.AddHours(2);
        AdCard.Visibility = Visibility.Collapsed;
        try { _adRotateTimer?.Stop(); } catch { }   // 隐藏期:停轮播定时器,不再空转
    }

    // ============ 状态栏常驻提示位(独立 hint/ 文件夹,与广告同逻辑但互不影响;常驻不可删除) ============
    private System.Threading.CancellationTokenSource? _tipCts;
    private int _tipRotateIdx;
    private readonly System.Collections.Generic.List<int> _tipRecent = new();   // 最近显示过的提示索引(随机轮播时避开最近4条)
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tipRotateTimer;   // 30s 本地轮播

    /// <summary>把 hex 颜色(#RRGGBB 或 #AARRGGBB)转成 WinUI SolidColorBrush;非法返回 null(调用方用默认色)。</summary>
    private static Microsoft.UI.Xaml.Media.SolidColorBrush? TryParseColor(string? hex)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            hex = hex.Trim().TrimStart('#');
            if (hex.Length == 6) hex = "FF" + hex;             // #RRGGBB → #AARRGGBB
            if (hex.Length != 8) return null;
            byte a = Convert.ToByte(hex.Substring(0, 2), 16);
            byte r = Convert.ToByte(hex.Substring(2, 2), 16);
            byte g = Convert.ToByte(hex.Substring(4, 2), 16);
            byte b = Convert.ToByte(hex.Substring(6, 2), 16);
            return new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(a, r, g, b));
        }
        catch { return null; }
    }

    /// <summary>启动提示后台活动:30s 轮播定时器 + 10min 网络轮询(提示常驻显示,不可删除)。</summary>
    private void StartTipActivity()
    {
        try
        {
            StartTipRotateTimer();
            if (_tipCts is { IsCancellationRequested: false }) return;   // 已在跑
            _tipCts = new System.Threading.CancellationTokenSource();
            var ct = _tipCts.Token;
            _ = Task.Run(async () =>
            {
                await TipFetcher.RefreshAsync().ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(RenderTip);
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(TipFetcher.PollInterval, ct).ConfigureAwait(false);
                        await TipFetcher.RefreshAsync().ConfigureAwait(false);
                        DispatcherQueue.TryEnqueue(RenderTip);
                        DispatcherQueue.TryEnqueue(RotateTip);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* 轮询异常忽略 */ }
                }
            }, ct);
        }
        catch { }
    }

    /// <summary>停止提示后台活动:停 30s 轮播定时器 + Cancel 网络轮询。</summary>
    private void StopTipActivity()
    {
        try { _tipRotateTimer?.Stop(); } catch { }
        try { _tipCts?.Cancel(); } catch { }
    }

    private void StartTipRotateTimer()
    {
        try
        {
            if (_tipRotateTimer != null) return;
            _tipRotateTimer = DispatcherQueue.CreateTimer();
            _tipRotateTimer.Interval = TipFetcher.RotateInterval;
            _tipRotateTimer.IsRepeating = true;
            _tipRotateTimer.Tick += (_, _) => RotateTip();
            _tipRotateTimer.Start();
        }
        catch { }
    }

    /// <summary>启动:立即用默认内容渲染 + 每 10 分钟轮询;本地每 30 秒轮播一条。</summary>
    private async Task InitTipAsync()
    {
        // 先用默认本地兜底立即渲染(避免首次进软件无提示),再异步拉取覆盖
        DispatcherQueue.TryEnqueue(() => { RenderTip(); StartTipRotateTimer(); });
        _tipCts = new System.Threading.CancellationTokenSource();
        var ct = _tipCts.Token;
        await TipFetcher.RefreshAsync().ConfigureAwait(false);   // 首次拉取(替换默认)
        DispatcherQueue.TryEnqueue(RenderTip);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(TipFetcher.PollInterval, ct).ConfigureAwait(false);
                await TipFetcher.RefreshAsync().ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(RenderTip);
                DispatcherQueue.TryEnqueue(RotateTip);
            }
            catch (OperationCanceledException) { break; }
            catch { /* 轮询异常忽略 */ }
        }
    }

    /// <summary>渲染当前提示(必须在 UI 线程)。数据为空则隐藏(常驻:有内容就一直显示)。</summary>
    public void RenderTip()
    {
        try
        {
            var tips = TipFetcher.Latest;
            if (tips is not { Length: > 0 })
            {
                TipStrip.Visibility = Visibility.Collapsed;
                return;
            }
            int idx = _tipRotateIdx % tips.Length;
            ShowTipAt(tips[idx]);
            TipStrip.Visibility = Visibility.Visible;
        }
        catch { TipStrip.Visibility = Visibility.Collapsed; }
    }

    /// <summary>展示一条提示:设文案 + 颜色(未提供用醒目默认色);有点击跳转。</summary>
    private void ShowTipAt(TipInfo tip)
    {
        TipText.Text = tip.Text ?? "";
        TipText.Foreground = TryParseColor(tip.Color)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0xFF, 0xE8, 0xA3, 0x3D));   // 默认暖橙,醒目
        TipText.Tag = tip.Link ?? "";   // 存跳转链接,点击时读
        // 有链接 → 显示小箭头图标;无链接 → 隐藏,纯提示不可点
        TipIcon.Visibility = string.IsNullOrWhiteSpace(tip.Link) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>本地轮播:每 30 秒随机切到下一条提示,并避开最近显示过的 4 条。</summary>
    public void RotateTip()
    {
        var tips = TipFetcher.Latest;
        if (tips is not { Length: > 0 }) return;
        _tipRotateIdx = PickRandomNotRecent(tips.Length, _tipRecent, 4);
        DispatcherQueue.TryEnqueue(() =>
        {
            ShowTipAt(tips[_tipRotateIdx]);
            TipStrip.Visibility = Visibility.Visible;
        });
    }

    /// <summary>点击提示条:若有链接则跳转(用 TipText.Tag 存链接)。</summary>
    private void TipStrip_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        var link = TipText.Tag as string;
        if (string.IsNullOrWhiteSpace(link)) return;
        TryOpenExternalUrl(link, "提示");
    }

    private void UpdateBarGo_Click(object sender, RoutedEventArgs e)
    {
        TryOpenExternalUrl(UpdateChecker.ReleasePageUrl, "更新下载");
        UpdateBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>【2026-11-16】只给自检/截图用的开关:环境变量 ALHPRO_SHOW_UPDATEBAR=1 时强制显示更新提示条。
    /// 提示条正常只在检测到新版本时出现;GitHub 被限流或断网时永远看不到,那样没法核对外观。</summary>
    private static bool ForceShowUpdateBar => Environment.GetEnvironmentVariable("ALHPRO_SHOW_UPDATEBAR") == "1";

    private void UpdateBarClose_Click(object sender, RoutedEventArgs e)
        => UpdateBar.Visibility = Visibility.Collapsed;

    /// <summary>在更新结果后面追加三个下载渠道(官网 / GitHub / 网盘)。已是最新版本时也显示 ——
    /// 用户反馈"检查更新后面没有官网下载",而官网是国内最稳的下载入口。</summary>
    private void AddDownloadLinks(Microsoft.UI.Xaml.Controls.TextBlock host)
    {
        void Add(string text, string url)
        {
            var link = new Microsoft.UI.Xaml.Documents.Hyperlink
            {
                NavigateUri = new Uri(url),
                UnderlineStyle = Microsoft.UI.Xaml.Documents.UnderlineStyle.Single,
            };
            link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text });
            host.Inlines.Add(link);
            host.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "   " });
        }
        Add("官网下载", WebsiteUrl);
        Add("GitHub下载", UpdateChecker.ReleasePageUrl);
        Add("网盘下载", NetDiskUrl);
    }

    /// <summary>「官网下载」:打开官方网站(alhpro.cn)。2026-09-16 用户要求更新提示条并列三个渠道:
    /// 官网 / GitHub / 网盘 —— 国内直连 GitHub 常常打不开,官网与网盘是更稳的两条路。
    /// 【2026-09-24 修被测试抓到的重复】这里原先自己抄了一份 <c>Process.Start</c>,与 <see cref="OpenWebsite"/>
    /// 重复 —— 正是那条契约测试(NavLogoWebsiteTests,断言"真正干活只允许一处")一直在报的失败,
    /// 之前被误当成"网络用例失败"基线放过了三个版本。现在改调同一个方法,只保留自己的收尾动作。</summary>
    private void UpdateBarSite_Click(object sender, RoutedEventArgs e)
    {
        OpenWebsite();
        UpdateBar.Visibility = Visibility.Collapsed;
    }

    private void UpdateBarNetDisk_Click(object sender, RoutedEventArgs e)
    {
        OpenNetDisk();
        UpdateBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>【2026-11-12】窗口级拖放:只要拖进来的是文件就收下,交给当前页面去添加。
    /// 页面自己的拖放处理器仍在自己范围内生效(它们先拿到事件并标记 Handled),这里兜住
    /// "拖到侧栏/空白/图片页"这些以前完全没反应的位置。</summary>
    // ---------- Ctrl+V:把资源管理器里复制的文件贴进来 ----------
    // 【为什么需要】以管理员身份运行时,Windows(UIPI)禁止从资源管理器拖放进来,任何程序都一样;
    // 但剪贴板是通的 —— 用户「复制文件 → 在本窗口 Ctrl+V」就能导入,不必改权限。
    // 顺带覆盖:从聊天软件复制文件、拖放被系统拦掉的机器。
    // 【2026-11-14 修复】原来用 KeyboardAccelerator 注册这个快捷键,WinUI 会把快捷键文本
    // 自动画成提示挂到页面根元素上 —— 用户四个页面都能看到一行「Ctrl+V」,像是界面残留。
    // 改成自己接 KeyDown:功能一样,界面上一个字都不多。
    private void SetupPasteFilesShortcut()
    {
        try
        {
            RootGrid.KeyDown += RootGrid_KeyDown;
        }
        catch (Exception ex)
        {
            try { AppLogger.Error("注册 Ctrl+V 粘贴快捷键失败", ex); } catch { }
        }
    }

    /// <summary>Ctrl+V:剪贴板里有文件就导入;没有文件、或焦点在输入框里,一律放行给文本框自己处理。</summary>
    private async void RootGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        try
        {
            if (e.Key != Windows.System.VirtualKey.V) return;
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            if (!ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
            // 焦点在输入框(设置里的路径框等):那是"粘贴文本",不能抢
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot)
                is Microsoft.UI.Xaml.Controls.TextBox) return;
            var dp = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!dp.Contains(StandardDataFormats.StorageItems)) return;   // 没文件就让文本框各管各的
            e.Handled = true;
            string[] paths;
            try
            {
                var items = await dp.GetStorageItemsAsync();
                paths = items.OfType<StorageFile>().Select(f => f.Path)
                    .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            }
            catch (Exception ex)
            {
                AppLogger.Error("粘贴文件:读剪贴板失败", ex);
                return;
            }
            await ImportPathsAsync(paths, "粘贴");
        }
        catch (Exception ex)
        {
            AppLogger.Error("粘贴文件处理失败", ex);
        }
    }

    /// <summary>【2026-11-15】老式拖放(WM_DROPFILES)与命令行参数共用入口。
    /// 这两条路和 OLE 拖放无关,提权窗口上也能进来 —— 用户说的「有的机器拖不进去」
    /// 在这两条路上不存在:先按文件类型切到对应页面,再走同一套导入。</summary>
    public async Task ImportFromShellAsync(string[] paths)
    {
        if (paths is null || paths.Length == 0) return;
        try
        {
            bool hasVideo = paths.Any(p =>
            {
                var ext = System.IO.Path.GetExtension(p);
                return AlhPro.DroppedPaths.VideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
            });
            // 【2026-11-27】纯音频(或拖到 exe 图标上的 mp3)以前一律被送进图片页,
            // 再撞上「这是视频:拖到视频处理页」的错提示。这里按后缀分派到音频页。
            bool hasAudio = paths.Any(p =>
                AlhPro.DroppedPaths.AudioExtensions.Contains(
                    System.IO.Path.GetExtension(p), StringComparer.OrdinalIgnoreCase));
            if (hasAudio && !hasVideo)
            {
                if (_currentTag != "audio") ShowView("audio");
                await Task.Delay(60);
                await ImportPathsAsync(paths, "系统拖放(音频)");
                return;
            }
            if (hasVideo && _currentTag != "video") ShowView("video");
            else if (!hasVideo && _currentTag != "upscale") ShowView("upscale");
            await Task.Delay(60);   // 页面切换是同步建视图,给它一帧落地时间再塞文件
            await ImportPathsAsync(paths, hasVideo ? "系统拖放(视频)" : "系统拖放(图片)");
        }
        catch (Exception ex)
        {
            AppLogger.Error("系统拖放导入失败", ex);
        }
    }

    /// <summary>把一批路径交给当前页面导入(拖放与 Ctrl+V 共用)。</summary>
    private async Task ImportPathsAsync(string[] paths, string from)
    {
        if (paths == null || paths.Length == 0) return;
        AppLogger.Info($"{from}:{paths.Length} 个文件 → 当前页面 {_currentTag}");
        try
        {
            switch (_currentTag)
            {
                case "video":
                    await _videoView.AcceptDroppedFilesAsync(paths);
                    break;
                case "upscale":
                    await _upView.AcceptDroppedFilesAsync(paths);
                    break;
                case "cutout":
                    await _cutView.AcceptDroppedFilesAsync(paths);
                    break;
                // 【2026-11-19】音频页同理:在这页按 Ctrl+V / 把文件拖到按钮外的空白处,
                // 以前落到 default 被判「当前页面不收文件」——明明页面自己有导入能力。
                case "audio":
                    if (_audioView != null) await _audioView.AcceptDroppedFilesAsync(paths);
                    break;
                default:
                    AppLogger.Info($"{from}:当前页面({_currentTag})不收文件,已忽略({paths.Length} 个)");
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"{from}:交给页面导入失败", ex);
        }
    }

    // 一次拖拽只记一行:下一轮用户反馈"拖不进去"时,日志里有没有这行能立刻区分
    // 「拖放事件根本没进窗口」和「进了但被页面逻辑拒了」。
    private bool _rootDragLogged;

    private void Root_DragOver(object sender, Microsoft.UI.Xaml.DragEventArgs e)
    {
        try
        {
            // 【2026-11-19】不能只看 StorageItems:从压缩包里、网盘"在线文件"、邮件附件里
            // 直接拖出来的东西没有本地路径,Windows 只给 FileGroupDescriptorW 这类虚拟格式。
            // 以前这种情况把 AcceptedOperation 设成 None ⇒ 光标变成红色禁止符,
            // 用户以为软件坏了("有些人的电脑就是拖不进来,有红叉")。
            // 现在一律接受(光标正常),真正落点时再逐项判断,拿不到路径就当场告诉他怎么办。
            bool hasFiles = e.DataView.Contains(StandardDataFormats.StorageItems)
                || e.DataView.Contains("FileGroupDescriptorW")
                || e.DataView.Contains("FileGroupDescriptor")
                || e.DataView.Contains("Shell IDList Array")
                || e.DataView.Contains("FileDrop");
            e.AcceptedOperation = DataPackageOperation.Copy;
            if (!_rootDragLogged)
            {
                _rootDragLogged = true;
                string formats;
                try { formats = string.Join(",", e.DataView.AvailableFormats); } catch { formats = "(读不出)"; }
                AppLogger.Info($"窗口拖入({_currentTag ?? "?"}):有文件={hasFiles} · 数据格式=[{formats}]");
            }
        }
        catch { }
    }

    private void Root_DragLeave(object sender, Microsoft.UI.Xaml.DragEventArgs e) { _rootDragLogged = false; }

    /// <summary>窗口底部那行状态:给"拖不进来"这类当场原因用(不是弹窗,不打断)。</summary>
    private void SetStatusLine(string text)
    {
        try { StatusText.Text = text; } catch { }
    }

    private const string DropNoLocalPathHint =
        "拖进来的东西没有本地路径:压缩包里的先解压、网盘的先下载到硬盘,再拖一次(或点「添加文件」)";

    private async void Root_Drop(object sender, Microsoft.UI.Xaml.DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                // 【2026-11-27】拖放光标在 DragOver 里一律显示「可复制」,但压缩包内/网盘在线文件
                // 只给 FileGroupDescriptorW 这类虚拟格式 —— 这里以前直接 return:光标正常、松手毫无反应,
                // 用户判断不了是软件坏了还是文件不支持。现在当场说清楚。
                e.Handled = true;
                string fmt;
                try { fmt = string.Join(",", e.DataView.AvailableFormats); } catch { fmt = "(读不出)"; }
                AppLogger.Warn($"拖入:没有 StorageItems(数据格式=[{fmt}]) —— 多半是压缩包内/网盘在线文件");
                SetStatusLine(DropNoLocalPathHint);
                return;
            }
            e.Handled = true;
            System.Collections.Generic.IReadOnlyList<Windows.Storage.IStorageItem> items;
            try
            {
                items = await e.DataView.GetStorageItemsAsync();
            }
            catch (Exception exItems)
            {
                // 虚拟文件(压缩包内、网盘在线文件)在这里会抛,以前只写一句"处理失败",
                // 用户端看到的就是"拖进去红叉 + 什么都没发生"。
                AppLogger.Warn($"拖入:读不出文件列表(HRESULT=0x{exItems.HResult:X8}) —— 多半是没有本地路径的虚拟文件");
                SetStatusLine(DropNoLocalPathHint);
                return;
            }
            // 【2026-11-15】文件夹也要收:按落到的页面决定摊开成视频还是图片。
            var raw = items.Select(i => i.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (raw.Length == 0)
            {
                AppLogger.Warn($"拖入:{items.Count} 项全都没有本地路径(压缩包内 / 网盘在线文件)");
                SetStatusLine(DropNoLocalPathHint);
                return;
            }

            // 【2026-11-19】整窗任意位置都算数:先按拖进来的文件类型算该去哪一页。
            // 当前页刚好合适就留在原页(在图片页拖着图片松手不会莫名跳页),
            // 不合适就自己切过去再导入 —— 以前是"页面不对就当没看见",
            // 用户在音频页、设置页松手会以为软件坏了。
            // 【2026-11-19】分类必须自己按后缀做:DroppedPaths.Expand 对「单个文件」是故意不按后缀筛的
            // (它先把文件收下,处理不了再由探测给具体原因),所以只看 Expand 的返回会把视频当图片、
            // 把图片当视频送进另外一页 —— 用户看到的就是「视频能拖进图片页」。
            var videoExts = new HashSet<string>(AlhPro.DroppedPaths.VideoExtensions, StringComparer.OrdinalIgnoreCase);
            var imageExts = new HashSet<string>(AlhPro.DroppedPaths.ImageExtensions, StringComparer.OrdinalIgnoreCase);
            // 【2026-11-27】音频单独算一类:以前窗口级拖放只认视频/图片,mp3 拖到音频页
            // (除列表那块以外的任何位置)会被判「既不是视频也不是图片」直接丢掉;
            // [mp4, mp3] 一起拖到音频页时 mp3 也无声消失。
            var audioExts = new HashSet<string>(AlhPro.DroppedPaths.AudioExtensions, StringComparer.OrdinalIgnoreCase);
            var asVideos = AlhPro.DroppedPaths.Expand(raw, images: false)
                .Where(p => videoExts.Contains(Path.GetExtension(p))).ToArray();
            var asImages = AlhPro.DroppedPaths.Expand(raw, images: true)
                .Where(p => imageExts.Contains(Path.GetExtension(p))).ToArray();
            var asAudio = AlhPro.DroppedPaths.Expand(raw, images: false)
                .Where(p => audioExts.Contains(Path.GetExtension(p))).ToArray();
            if (asVideos.Length == 0 && asImages.Length == 0 && asAudio.Length == 0)
            {
                AppLogger.Warn($"拖入:{raw.Length} 个文件既不是视频也不是图片或音频,已跳过");
                SetStatusLine("拖进来的文件既不是视频、图片,也不是音频 —— 视频认 mp4/mkv/mov,图片认 png/jpg/webp,音频认 mp3/wav/flac");
                return;
            }
            bool curVideo = _currentTag == "video";
            bool curImage = _currentTag is "upscale" or "cutout";
            bool curAudio = _currentTag == "audio";

            string target;
            // 【2026-11-19】视频拖到音频页 = 直接提取音频(用户要求),不再切去视频页。
            // 【2026-11-27】纯音频同理:拖到哪一页都能落到音频页,而不是被判非法。
            if (curAudio && (asVideos.Length > 0 || asAudio.Length > 0)) target = "audio";
            else if (asVideos.Length > 0 && (curVideo || asImages.Length == 0)) target = "video";
            else if (asImages.Length > 0) target = curImage ? _currentTag! : "upscale";
            else if (asAudio.Length > 0) target = "audio";
            else
            {
                AppLogger.Info($"拖入被拒({_currentTag ?? "?"}):{items.Count} 项里没有可识别的视频/图片/音频");
                return;
            }

            string[] paths;
            if (target == "audio")
            {
                // 音频页既能收音频,也能收视频(当场提取音轨),两类一起给过去。
                paths = asVideos.Concat(asAudio).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            else
            {
                paths = target == "video" ? asVideos : asImages;
            }
            string kind = target == "audio" ? "音频/视频(提取音轨)" : (target == "video" ? "视频" : "图片");
            AppLogger.Info($"拖入({_currentTag ?? "?"} → {target}):{items.Count} 项 → {paths.Length} 个{kind}");

            if (target != _currentTag)
            {
                ShowView(target);
                await Task.Delay(60);   // 页面切换是同步建视图,给它一帧落地时间再塞文件
            }

            if (target == "audio")
            {
                // 【2026-11-19】和「选择音频文件」走同一个 AddFiles:视频文件也会被当成音频源提取。
                if (_audioView == null) { ShowView("audio"); await Task.Delay(60); }
                if (_audioView != null) await _audioView.AcceptDroppedFilesAsync(paths);
            }
            else if (target == "video" && _videoView != null)
                await _videoView.AcceptDroppedFilesAsync(paths);
            else if (target == "upscale" && _upView != null)
                await _upView.AcceptDroppedFilesAsync(paths);
            else if (target == "cutout" && _cutView != null)
                await _cutView.AcceptDroppedFilesAsync(paths);
            else
                AppLogger.Info($"拖入:{target} 页还没建出来,{paths.Length} 个{kind}未导入");
        }
        catch (Exception ex)
        {
            AppLogger.Error("窗口级拖放处理失败", ex);
        }
    }

    /// <summary>把左侧导航的选中项切到 <paramref name="tag"/>(找不到就保持原样)。</summary>
    private void SyncNavTo(string tag)
    {
        if (_syncingNav) return;
        if (NavList.SelectedItem is ListViewItem cur && (cur.Tag as string) == tag) return;
        foreach (var o in NavList.Items)
        {
            if (o is ListViewItem li && (li.Tag as string) == tag)
            {
                _syncingNav = true;
                try { NavList.SelectedItem = li; }
                finally { _syncingNav = false; }
                return;
            }
        }
    }

    private void ShowView(string tag)
    {
        _currentTag = tag;
        // 【2026-11-19 用户反馈】拖放/命令行自动切页时右边换了、左边导航还停在上一个功能。
        // 这里按 tag 反查导航项并选中;已经是它就什么都不做(避免无谓的选中事件)。
        SyncNavTo(tag);
        StopContentTransition();
        ContentRoot.Children.Clear();
        // 记录最近使用界面(「上次退出界面」启动模式用);切换即保存,退出时也保存(见 MainWindow_Closed)
        // 索引口径:0=图片放大 1=图片抠图 2=视频处理 3=音频处理(见 StartupPageMap 注释,别再往下挤默认值;
        // 2026-09-23 视频抠图下线前它是第 5 个 4,现已删除)
        // 【2026-11-15】使用教程页已下线,这里不再需要为它跳过「上次界面」的保存。
        {
            // 【2026-09-23 修 A2】换算收进 AlhPro.Core.StartupPageMap(唯一来源);不是功能页就不写
            // (设置/关于退出时不该把"上次界面"冲成图片放大)。
            int lp = AlhPro.Core.StartupPageMap.PageForTag(tag);
            if (lp >= 0) SaveLastPage(lp);
        }
        if (tag == "upscale")
        {
            // 【2026-10-04 加固】这一支原来【没有 try/catch】(视频页那一支有,见下面 video 分支)。
            // 首装默认就落在这个页面,而它是 MainPage 构造期(NavList.SelectedIndex 赋值)同步创建的:
            // 一旦 UpscaleView 构造里(例如读显卡信息、查引擎、加载 XAML)抛异常,异常会一路掀掉
            // MainPage 构造 → rootFrame.Navigate 失败 → 窗口 Activate 不了 ⇒ "双击后毫无反应"。
            // 现在和视频页保持一致:出错就在内容区显示原因,窗口照常出来。
            try
            {
                AppLogger.Info("进入页面:图片放大");
                _upView ??= new UpscaleView();
                _upView.StatusChanged -= OnStatusChanged;
                _upView.StatusChanged += OnStatusChanged;
                _upView.RefreshProVisibility();
                ContentRoot.Children.Add(_upView);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"图片放大页加载失败 HRESULT=0x{ex.HResult:X8}", ex);
                _upView = null;
                ContentRoot.Children.Add(new TextBlock
                {
                    Text = "图片放大页加载失败(已记录到诊断日志):\n" + ex.Message,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    FontSize = 13,
                    Margin = new Microsoft.UI.Xaml.Thickness(20),
                });
            }
        }
        else if (tag == "video")
        {
            try
            {
                AppLogger.Info("进入页面:视频处理");
                _videoView ??= new VideoView();
                _videoView.RefreshProVisibility();
                ContentRoot.Children.Add(_videoView);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"视频页加载失败 HRESULT=0x{ex.HResult:X8}", ex);
                // 不启动即退出:显示错误信息,便于定位
                _videoView = null;
                ContentRoot.Children.Add(new TextBlock
                {
                    Text = "视频页加载失败(已记录到诊断日志):\n" + ex.Message,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    FontSize = 13,
                    Margin = new Microsoft.UI.Xaml.Thickness(20),
                });
            }
        }
        else if (tag == "audio")
        {
            // 启动恢复路径:窗口还没就绪时先记账,等 Loaded 再挂(见字段注释)
            if (!_mainPageLoaded)
            {
                AppLogger.Info("音频页延后到窗口就绪后再挂载(启动恢复路径)");
                _deferredViewTag = "audio";
                return;
            }
            // 【2026-11-02】原来这里没有 try/catch:音频页构造里会建 MediaPlayer(WinRT COM 对象),
            // 在"启动即恢复上次停在音频页"这条路径上它偶发抛 XAML 层的未捕获异常(0xC000027B),
            // 于是软件一打开就退出、连错误框都来不及出。这里补上与图片页/视频页同样的兜底:
            // 记日志 + 在内容区显示原因,绝不把整个进程带走。
            try
            {
                AppLogger.Info("进入页面:音频处理");
                _audioView ??= new AudioView();
                _audioView.StatusChanged -= OnStatusChanged;
                _audioView.StatusChanged += OnStatusChanged;
                _audioView.RefreshProVisibility();
                ContentRoot.Children.Add(_audioView);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"音频页加载失败 HRESULT=0x{ex.HResult:X8}", ex);
                _audioView = null;
                ContentRoot.Children.Add(new TextBlock
                {
                    Text = "音频处理页加载失败(已记录到诊断日志):\n" + ex.Message,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    FontSize = 13,
                    Margin = new Microsoft.UI.Xaml.Thickness(20),
                });
            }
        }
        // 【2026-11-15 用户要求】「使用教程」板块整条下线:页面、按钮、Tutorial_Click、教程文件一起删。
        // 旧配置里若还带着 tag=tutorial,会落到文件末尾"未识别 tag 一律回图片抠图页"的兜底,不会再进空页。
        else
        {
            try
            {
                AppLogger.Info("进入页面:图片抠图");
                _cutView ??= new CutoutView();
                _cutView.StatusChanged -= OnStatusChanged;
                _cutView.StatusChanged += OnStatusChanged;
                _cutView.RefreshProVisibility();
                ContentRoot.Children.Add(_cutView);
            }
            catch (Exception ex)
            {
                AppLogger.Error("抠图页加载失败", ex);
                _cutView = null;
                ContentRoot.Children.Add(new TextBlock { Text = "抠图页加载失败，详见诊断日志。", Margin = new Thickness(20) });
            }
        }
        if (ContentRoot.Children.Count > 0)
            BeginContentTransition();
    }

    private void OnStatusChanged(string s) => StatusText.Text = s;

    // 只动画内容区，不碰缓存页面、导航栏或弹窗。基础属性始终是最终可见状态，
    // 快速切页、取消动画或关闭系统动效时都不依赖 Completed 回调来恢复可见性。
    private void StopContentTransition()
    {
        ContentRoot.Loaded -= OnContentReady;
        _contentTransition?.Stop();
        _contentTransition = null;
    }

    private void OnContentReady(object sender, RoutedEventArgs args)
    {
        ContentRoot.Loaded -= OnContentReady;
        BeginContentTransition();
    }

    private void BeginContentTransition()
    {
        if (!ContentRoot.IsLoaded)
        {
            ContentRoot.Loaded += OnContentReady;
            return;
        }
        try
        {
            if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
            var translation = new TranslateTransform();
            ContentRoot.RenderTransform = translation;
            var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
            void Animate(DependencyObject target, string property, double from, double to)
            {
                var animation = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                storyboard.Children.Add(animation);
            }
            Animate(ContentRoot, "Opacity", 0, 1);
            Animate(translation, "Y", 8, 0);
            _contentTransition = storyboard;
            storyboard.Begin();
        }
        catch (Exception ex)
        {
            StopContentTransition();
            AppLogger.Warn("内容切换动效不可用: " + ex.Message);
        }
    }

    // 【2026-11-15】左下角「使用教程」按钮与 Tutorial_Click 已随教程板块一起删除。

    /// <summary>更新日志入口(当前由「关于 → 查看更新详情」调用;侧边栏入口已按用户要求移除)。</summary>
    private void UpdateLog_Click(object sender, RoutedEventArgs e)
    {
        try { _ = ShowUpdateLogAsync(fromStartup: false); } catch { }
    }

    /// <summary>启动声明已同意的标记文件(仅首次显示弹窗)。</summary>
    private static string BetaAcceptedFile => ParaPaths.SettingsFile("beta-accepted.txt");

    private sealed class HistEntry { public string v { get; set; } = ""; public string title { get; set; } = ""; public string notes { get; set; } = ""; }

    /// <summary>清洗 Markdown 痕迹再显示(更新说明是 .md 写的,弹窗不露 ##/**/====/--- 等符号)。</summary>
    private static string CleanNotes(string t)
    {
        if (string.IsNullOrEmpty(t)) return t;
        var sb = new System.Text.StringBuilder();
        foreach (var raw in t.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0) { sb.AppendLine(); continue; }
            // 分隔线(==== / ----)整行丢弃
            if (l.All(c => c == '=' || c == '-' || c == '#' || c == ' ')) continue;
            l = l.Replace("## ", "").Replace("### ", "").Replace("**【", "【").Replace("】**", "】")
                 .Replace("**", "").Replace("`", "").Replace("❕", "").Replace("🎉", "").Trim();
            if (l.Length == 0) continue;
            sb.AppendLine(l);
        }
        return sb.ToString().TrimEnd();
    }

    private bool _updatePopupShown;
    /// <summary>本次运行是否已弹过「发现新版本」升级弹窗(用户点关闭后本次不再弹;下次启动重置,除非设置勾了 HideUpdatePopup)。</summary>
    private bool _updatePromptShownThisRun;

    /// <summary>读取当前版本 + 往期历史(清洗 Markdown)。</summary>
    private System.Collections.Generic.List<(string v, string title, string notes)> BuildUpdateEntries()
    {
        var entries = new System.Collections.Generic.List<(string v, string title, string notes)>();
        string curNotes = "未找到更新说明(RELEASE_NOTES.md 缺失)。";
        var notesPath = Path.Combine(AppContext.BaseDirectory, "RELEASE_NOTES.md");
        try { if (File.Exists(notesPath)) curNotes = ExtractVersionSection(File.ReadAllText(notesPath), UpdateChecker.CurrentVersion); } catch { }
        curNotes = CleanNotes(curNotes);
        entries.Add(($"v{UpdateChecker.CurrentVersion}", "当前版本", curNotes));
        var histPath = Path.Combine(AppContext.BaseDirectory, "release_history.json");
        try
        {
            if (File.Exists(histPath))
            {
                var hist = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<HistEntry>>(File.ReadAllText(histPath));
                if (hist != null)
                    foreach (var h in hist)
                        if (!entries.Any(en => en.v == "v" + h.v))
                            entries.Add(("v" + h.v, h.title, CleanNotes(h.notes)));
            }
        }
        catch { }
        return entries;
    }

    /// <summary>从 RELEASE_NOTES.md 里只取【当前版本】那一节。
    /// 【为什么必须截断】原实现把整份 RELEASE_NOTES.md(含 v1.3.0 起的全部历史版本)原样塞进
    /// 「当前版本」这个条目,于是下拉框里 v1.3.0 / v1.2.x 的正文会【出现两遍】——一遍在这坨文字里,
    /// 一遍在它们各自的条目里(release_history.json)。用户看到的是重复内容,而 1.3.1~1.3.3 却
    /// 只存在于这坨文字里、没有独立条目,列表看起来像"跳版"。
    /// 取法:跳过文件开头到目标版本标题之前的一切,从该标题开始收,遇到下一个 `## v` 标题即停。
    /// 找不到该版本标题时(例如新版本还没写进 RELEASE_NOTES)退回整份,至少不显示空白。</summary>
    private static string ExtractVersionSection(string md, string version)
    {
        if (string.IsNullOrEmpty(md)) return md;
        var sb = new System.Text.StringBuilder();
        bool started = false;
        foreach (var raw in md.Split('\n'))
        {
            if (raw.StartsWith("## v", StringComparison.OrdinalIgnoreCase))
            {
                if (started) break;   // 遇到下一个版本标题 → 当前版本这一节结束
                if (raw.Replace(" ", "").Contains("v" + version, StringComparison.OrdinalIgnoreCase))
                {
                    started = true;
                    sb.AppendLine(raw);
                }
                continue;             // 还没轮到目标版本 → 跳过
            }
            if (started) sb.AppendLine(raw);
        }
        return sb.Length > 0 ? sb.ToString() : md;
    }

    /// <summary>安全取主题画笔(资源不存在时透明,不崩)。</summary>
    private static Microsoft.UI.Xaml.Media.Brush SafeBrush(string key)
    {
        try { return (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[key]; }
        catch { return new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(18, 255, 255, 255)); }
    }

    private static TextBlock AuthorWords() => new()
    {
        FontSize = 12,
        Opacity = 0.95,
        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 197, 66)), // 金黄(作者的话)
        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        Text = "来自作者的话\n若您在使用过程中受益,欢迎通过赞助给予一点支持,帮助项目走得更远。",
    };

    /// <summary>更新说明:作者的话 + 更新内容。
    /// fromStartup=true(升级后首次弹):只显示【当前版本】内容,无版本列表——简洁弹窗;
    /// 从「关于 → 查看更新详情」打开:附加版本下拉(往期历史可翻)。
    /// 注意:不修改 ContentDialog 的任何尺寸/位置属性——就是尺寸改动导致的偏位,默认即居中。</summary>
    /// <summary>百度网盘镜像下载页(国内镜像，与官网/GitHub 同内容)。更新弹窗/提示条点击跳转。</summary>
    private const string NetDiskUrl = "https://pan.baidu.com/s/1_heewIWeoPpWQKPJv9blew?pwd=yxfd";

    /// <summary>打开百度网盘下载页(用默认浏览器)。</summary>
    private void OpenNetDisk() => TryOpenExternalUrl(NetDiskUrl, "网盘下载");

    private async Task ShowUpdateLogAsync(bool fromStartup)
    {
        if (fromStartup)
        {
            if (_updatePopupShown) return;
            _updatePopupShown = true;
        }
        try
        {
            var ver = UpdateChecker.CurrentVersion;
            var entries = BuildUpdateEntries();
            if (entries.Count == 0) return;

            var full = new StackPanel { Spacing = 10 };
            // 柔和入场动画:淡入 + 轻微上移,避免"直接从协议弹窗后蹦出来"的突兀感
            full.Transitions.Add(new Microsoft.UI.Xaml.Media.Animation.EntranceThemeTransition
            {
                IsStaggeringEnabled = false,   // 一次整体淡入,不逐项错峰(更平稳)
            });
            full.Children.Add(new Border
            {
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(8),
                Padding = new Microsoft.UI.Xaml.Thickness(12, 10, 12, 10),
                Background = SafeBrush("AppPanelBrush"),
                Child = AuthorWords(),
            });
            full.Children.Add(new Border
            {
                Height = 1,
                Background = SafeBrush("AppBorderBrush"),
            });

            if (fromStartup)
            {
                // 弹窗:只显示当前版本内容(无列表)
                full.Children.Add(new ScrollViewer
                {
                    Content = new TextBlock { FontSize = 12.5, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, Text = entries[0].notes },
                    MaxHeight = 340,
                    VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                });
            }
            else
            {
                // 更新日志:作者的话 + 顶部版本下拉(全宽) + 正文全宽(无左右分栏,不再挤压/裁剪)
                var verCombo = new ComboBox
                {
                    FontSize = 13,
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                };
                foreach (var en in entries)
                    verCombo.Items.Add(new ComboBoxItem { Content = $"{en.v} · {en.title}" });
                var notesBox = new TextBlock { FontSize = 13, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, Text = entries[0].notes };
                verCombo.SelectionChanged += (_, _) =>
                {
                    int i = verCombo.SelectedIndex;
                    if (i >= 0 && i < entries.Count) notesBox.Text = entries[i].notes;
                };
                verCombo.SelectedIndex = 0;
                full.Children.Add(verCombo);
                full.Children.Add(new ScrollViewer
                {
                    Content = notesBox,
                    MaxHeight = 400,
                    VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                });
            }

            // 默认尺寸(不改大小/位置,系统自动居中)
            var dlg = new ContentDialog
            {
                Title = fromStartup ? $"更新说明 · ALH Pro v{ver}" : "更新日志 · ALH Pro",
                Content = full,
                XamlRoot = this.XamlRoot,
            };
            if (fromStartup)
            {
                dlg.PrimaryButtonText = "开始使用";
                dlg.DefaultButton = ContentDialogButton.Primary;
            }
            else
            {
                dlg.CloseButtonText = "关闭";
            }
            // 【2026-10-16】走串行闸门:启动时的公告常常与"问卷/更新提示"抢同一个时刻,排队比丢弃好。
            await ALHPro.SafeDialog.ShowAsync(dlg, "更新说明");
            if (fromStartup)
            {
                AppSettings.LastShownVersion = ver;
                AppSettings.Save();
            }
        }
        catch { /* 弹窗失败不影响使用 */ }
    }

    /// <summary>欢迎弹窗(所有设备第一次启动只弹一次,合并两件事):
    /// 1) 正式版启动说明(简短无内测措辞);2) 设备自检报告(低配/高配都显示,检测完自动更新)。
    /// 按钮 3 秒倒计时后可用;点「开始使用」进主界面,点「退出程序」关闭应用。</summary>
    private async Task<bool> ShowBetaNoticeAsync()
    {
        int remain = 3;
        bool agreed = false;

        // 设备自检报告区:检测中占位,完成后渲染完整报告
        var reportBlock = new TextBlock
        {
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.9,
        };
        // 统一用 ContentDialog 原生按钮(Primary=我已了解并继续 / Close=退出程序),并排在最底部,布局整齐不割裂。
        var dlg = new ContentDialog
        {
            Title = "欢迎使用 ALH Pro",
            XamlRoot = this.XamlRoot,
            PrimaryButtonText = "我已了解并继续",
            CloseButtonText = "退出程序",
            IsPrimaryButtonEnabled = false,   // 倒计时结束才可点
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"本程序为「ALH Pro v{UpdateChecker.CurrentVersion}」正式版:\n\n" +
                            "· 图片超分 / AI 抠图 / 视频超分补帧去重,素材处理全程本地,不上传你的文件;\n" +
                            "· 处理前建议备份重要素材(AI 处理可能有边缘瑕疵)。\n\n" +
                            UserAgreementText(),
                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                        FontSize = 12,
                    },
                    new Border
                    {
                        Height = 1,
                        Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
                        Margin = new Microsoft.UI.Xaml.Thickness(0, 2, 0, 2),
                    },
                    // 设备自检不再嵌在这里(见独立完整自检弹窗),保留分隔线下无内容
                },
            },
        };
        dlg.PrimaryButtonClick += (_, _) => agreed = true;
        _betaNoticeDlg = dlg;   // 供强制关闭(取消时)

        // 渲染自检结果(完成=完整报告;未完成=占位)
        void RenderReport()
        {
            if (VulkanCheck.Done && !string.IsNullOrEmpty(VulkanCheck.Report))
                BuildReportContent(reportBlock, VulkanCheck.Report, out _);
            else
            {
                reportBlock.Inlines.Clear();
                reportBlock.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = "正在检测本机设备(GPU / 显卡驱动 / 显存 / 内存 / CPU),请稍候…",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                });
            }
        }
        RenderReport();

        // 自检完成前轮询刷新(通常 1 秒内;最多等 20 秒,超时也显示兜底)
        var checkTimer = DispatcherQueue.CreateTimer();
        checkTimer.Interval = TimeSpan.FromMilliseconds(200);
        checkTimer.IsRepeating = true;
        int waited = 0;
        checkTimer.Tick += (_, _) =>
        {
            waited++;
            if (!VulkanCheck.Done && waited < 100) return;
            checkTimer.Stop();
            RenderReport();
        };
        checkTimer.Start();

        // 按钮倒计时(3 秒):期间「我已了解并继续」禁用并显示剩余秒数,结束才可点(布局统一用原生按钮,底部并排)
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            remain--;
            if (remain > 0)
            {
                dlg.PrimaryButtonText = $"我已了解并继续 ({remain})";
            }
            else
            {
                timer.Stop();
                dlg.PrimaryButtonText = "我已了解并继续";
                dlg.IsPrimaryButtonEnabled = true;
            }
        };
        timer.Start();
        // 【2026-10-16】必须走 SafeDialog 的串行闸门(旧写法是裸 ShowAsync:启动瞬间若还有别的框没收尾
        // 就是未处理 COMException,而这里失败等于**首次启动直接退出**,代价太大)。
        // 弹不出来时重试几次:启动早期有别的弹窗/正在收尾是常态,排队+重试比"退出程序"合理得多。
        bool shownBeta = false;
        for (int attempt = 1; attempt <= 3 && !shownBeta; attempt++)
        {
            var (shown, _) = await ALHPro.SafeDialog.TryShowAsync(dlg, "启动须知");
            shownBeta = shown;
            if (!shownBeta) await Task.Delay(1200);
        }
        if (!shownBeta)
            AppLogger.Warn("启动须知弹窗连续 3 次没能显示 ⇒ 本次按「未同意」处理(界面可能直接退出);"
                + "若看不到弹窗,请把左下角日志与诊断日志发给作者(这是对话框冲突,不是你的操作问题)");
        timer.Stop();
        checkTimer.Stop();
        _betaNoticeDlg = null;
        return agreed;
    }
    private ContentDialog? _betaNoticeDlg;

    /// <summary>把自检报告渲染进弹窗:去掉「设备自检报告」标题行(设置界面不受影响);
    /// 所有内容(计算设备/驱动/显存/内存/CPU/可用性/建议/提示)统一普通样式,不加粗不变色;
    /// 「注意:」整块内容作为「提示:」区块放最下面。</summary>
    private static void BuildReportContent(TextBlock block, string report, out TextBlock? summary)
    {
        summary = null;
        block.Inlines.Clear();
        var lines = report.Split('\n');
        var noteLines = new System.Collections.Generic.List<string>();   // 「注意:」后面的整块内容(可能多行)
        bool inNote = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r').TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("设备自检报告", StringComparison.Ordinal)) continue;   // 弹窗不显示标题行
            if (line.StartsWith("注意:", StringComparison.Ordinal))
            {
                inNote = true;
                noteLines.Add(line.Substring("注意:".Length).TrimStart());
                continue;
            }
            if (inNote)
            {
                // 「注意:」后的连续行都属于提示内容(如无 GPU 场景的多行注意)
                noteLines.Add(line);
                continue;
            }
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = line });
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.LineBreak());
        }
        // 提示区块:整块放最下面,与普通内容同样式(不加粗不变色),前面空一行分隔
        if (noteLines.Count > 0)
        {
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.LineBreak());
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = "提示:" + string.Join(";", noteLines),
            });
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.LineBreak());
        }
        // 补充一句更详细的说明(按设备状态)
        // 【2026-10-17】判据改成"自检有结论且结论是不可用"(NoGpuDetected):报告一般在自检完成后渲染,
        // 但用 Done/裸 GpuAvailable 都可能在启动早期把"还没测"写成"当前以 CPU 计算"。
        var extra = !VulkanCheck.NoGpuDetected
            ? "若处理大图/高倍率时提示显存不足,程序会自动降低分块重试;仍失败时可在「计算设备」里改用 CPU。"
            : "当前以 CPU 计算,速度会明显慢;若电脑有独立显卡却检测不到,请更新显卡驱动(需支持 Vulkan)后点「重新检测」。";
        block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = extra, FontSize = 11 });
    }

    /// <summary>生成默认头像(蓝色圆底 + AL 字母)到 avatar_default.jpg，供关于弹窗兜底显示；用户可替换程序目录下的 avatar.png / avatar.jpg。</summary>
    private static void CreateDefaultAvatar(string path)
    {
        using var bmp = new System.Drawing.Bitmap(256, 256);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(System.Drawing.Color.Transparent);
        using var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
            new System.Drawing.Point(0, 0), new System.Drawing.Point(256, 256),
            System.Drawing.Color.FromArgb(255, 79, 140, 239), System.Drawing.Color.FromArgb(255, 52, 96, 190));
        g.FillEllipse(bg, 0, 0, 256, 256);
        using var font = new System.Drawing.Font("Segoe UI", 92, System.Drawing.FontStyle.Bold,
            System.Drawing.GraphicsUnit.Pixel);
        using var sf = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center };
        using var tb = new System.Drawing.SolidBrush(System.Drawing.Color.White);
        g.DrawString("AL", font, tb, new System.Drawing.RectangleF(0, -4, 256, 256), sf);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Jpeg);
    }

    /// <summary>确保默认头像 avatar_default.jpg 存在于可写位置（程序目录优先，不可写时退到 %LOCALAPPDATA%\ALHPro）；都失败返回 null。</summary>
    private static string? EnsureDefaultAvatarFile()
    {
        var dirs = new System.Collections.Generic.List<string>(2);
        try { dirs.Add(AppContext.BaseDirectory); } catch { }
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local)) dirs.Add(System.IO.Path.Combine(local, "ALHPro"));
        }
        catch { }
        foreach (var dir in dirs)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                var path = System.IO.Path.Combine(dir, "avatar_default.jpg");
                if (!File.Exists(path)) CreateDefaultAvatar(path);
                if (File.Exists(path)) return path;
            }
            catch { }
        }
        return null;
    }

    // 底部状态栏「跳过休息」:和任务面板的「取消(休息时变跳过休息)」等效,休息时在底部显眼处一键跳过
    private void SkipRestBtn_Click(object sender, RoutedEventArgs e)
        => SafeRender.CurrentRestCts?.Cancel();

    /// <summary>显示"更新详情":读取随包 RELEASE_NOTES.md(当前版本修复/改进/新增)。</summary>
    private void ShowReleaseNotes()
    {
        string text;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "RELEASE_NOTES.md");
            text = File.Exists(path) ? CleanNotes(File.ReadAllText(path)) : "未找到 RELEASE_NOTES.md(程序目录)。";
        }
        catch (Exception ex) { text = "读取更新详情失败: " + ex.Message; }
        var dlg = new ContentDialog
        {
            Title = "更新详情 · ALH Pro v" + UpdateChecker.CurrentVersion,
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = text, FontSize = 12, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
            },
            PrimaryButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        // 【2026-10-16】走串行闸门(这几个"关于"页弹窗以前是 fire-and-forget,异步冲突时静默不显示)。
        _ = ALHPro.SafeDialog.ShowAsync(dlg, "更新详情");
    }

    /// <summary>用户协议全文(首次启动弹窗 + 「关于」页共用,保证两处一致)。</summary>
    private static string UserAgreementText() =>
        "【用户协议与使用提醒】\n" +
        "1. 本软件本体依据 GNU GPL-3.0 授权,允许个人及商业用途;请勿用于侵权、违法或有损他人权益的用途,并确保您对处理与发布的素材拥有合法权利;\n" +
        "2. AI 增强、补帧等处理可能合成或推断画面细节,结果仅供参考;重要素材请务必核对原件并自行备份,因使用本软件造成的任何损失由使用者自行承担;\n" +
        "3. 本软件以 GPL-3.0 开源,可自由使用与修改;再分发时请保留版权与许可信息,分发未修改或修改版的目标码均须按 GPL-3.0 第 6 条提供对应源码(改动版另遵第 5 条);第三方组件适用各自许可,版权归各自作者所有;\n" +
        "4. 媒体素材处理全程在本机完成,不上传你的文件或个人信息;仅在检查更新、拉取提示与广告、或你主动点击外链时发起网络请求(对端服务按网络协议可见 IP 与请求头),详见《隐私政策》。\n" +
        "5. 上述内容是对 GPL-3.0 授权与使用风险的说明,不构成对 GPL 权利的额外限制;阅读后即可继续使用本软件。";

    /// <summary>「关于」页查看用户协议(独立弹窗,可滚动看全)。</summary>
    private void ShowUserAgreement()
    {
        var dlg = new ContentDialog
        {
            Title = "用户协议 · ALH Pro",
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = "以下为《用户协议与使用提醒》全文,您在首次启动时已阅读并知悉,现向您展示以便随时回顾:\n\n" + UserAgreementText(),
                    FontSize = 12,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                },
            },
            PrimaryButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        _ = ALHPro.SafeDialog.ShowAsync(dlg, "用户协议");
    }

    /// <summary>「关于」页查看《声明》(免责 / 赞助 / 版权许可 / 第三方软件)。</summary>
    private void ShowUserDeclarations()
    {
        var dlg = new ContentDialog
        {
            Title = "声明 · ALH Pro",
            Content = new ScrollViewer
            {
                MaxHeight = 560,
                VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = DeclarationText(),
                    FontSize = 12,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    LineHeight = 20,
                },
            },
            CloseButtonText = "关闭",
            XamlRoot = this.XamlRoot,
        };
        _ = ALHPro.SafeDialog.ShowAsync(dlg, "声明");
    }

    /// <summary>《声明》全文(与仓库根 声明.md 的核心条款、版本号与组件清单保持一致,此处内嵌供关于页展示)。</summary>
    private static string DeclarationText() =>
        "一、免责声明\n" +
        "1. 本软件以\"现状\"(AS IS)提供,不附带任何明示或默示担保(含适销性、特定用途、不侵权)。\n" +
        "2. 作者不对本软件的可用性、准确性、完整性、稳定性或安全性作出承诺。\n" +
        "3. 作者不对因使用本软件产生的任何直接、间接、附带或后果性损失负责(数据丢失损坏、设备/显卡异常、意外结果、操作不当致素材损坏等)。\n" +
        "4. 请自行评估并承担使用风险;处理重要素材前务必备份原文件。\n" +
        "5. 本软件集成的第三方开源引擎、模型与组件的稳定性与许可,由其各自作者负责。\n" +
        "6. 以上条款在您所在地法律法规允许的最大范围内适用。\n\n" +
        "二、赞助声明\n" +
        "1. 本软件免费使用;赞助完全自愿,不影响任何功能。\n" +
        "2. 赞助仅用于支持作者持续更新、修复与维护软件(覆盖设备、带宽、时间成本)。\n" +
        "3. 赞助不构成购买,不提供特权或额外功能;赞助后不支持退还。\n" +
        "4. 请理性赞助、量力而行;未成年人请在监护人同意下操作。\n" +
        "5. 发生赞助即表示已阅读并同意本条。\n\n" +
        "三、广告说明(合规告知)\n" +
        "1. 本软件为免费软件,通过左侧底部「广告」区域展示合作方广告,以维持开发与维护成本。\n" +
        "2. 广告内容由广告主提供,由作者按合规要求审核后展示;右上角「推广」角标用于标识广告性质。\n" +
        "3. 您可随时点广告卡右上角「✕」隐藏本次,或在「设置 → 本次运行不显示广告」勾选(勾选只对本次运行生效,重启软件自动恢复显示;广告是本软件维持开发的唯一来源,没有永久关闭项)。关闭不影响软件任何功能。\n" +
        "4. 本软件不收集您的任何个人信息用于广告定向/推荐,不将您的使用数据上传给任何广告方。\n" +
        "5. 广告文案与图片从公开仓库及公共镜像拉取用于展示,该过程只读取公开内容,不传输您的文件或个人信息。\n\n" +
        "四、版权与许可\n" +
        "1. 本软件本体采用 GNU GPL-3.0 开源:可自由使用、修改、再分发(含商业使用);分发时须保留版权与许可原文,分发未修改或修改版的目标码均须按 GPL-3.0 第 6 条提供对应源码(改动版另遵第 5 条)。\n" +
        "2. 本免费版完全免费、无会员、无内购,并以 GPL-3.0 开源;界面中带金色「专业版」标识的部分模型/加速能力属于独立的商业版 ALH Pro 专业版,免费版不包含,不影响免费版全部既有功能。\n" +
        "3. 本软件基于若干开源软件构建,第三方组件仍按各自许可分发与约束(见 THIRD_PARTY_NOTICES.txt),不受本软件 GPL-3.0 的影响。\n\n" +
        "五、第三方组件\n" +
        "本软件集成 FFmpeg、Real-ESRGAN、Real-CUGAN、waifu2x-ncnn、RIFE、Anime4K 着色器、ONNX Runtime、U²-Net、ISNet、BiRefNet、rembg、Demucs、LavaSR、DirectML 等开源引擎/模型;其版权、许可与免责见随软件附带的 THIRD_PARTY_NOTICES.txt 及各项目主页。\n\n" +
        "六、功能范围\n" +
        "视频处理中的「去除重复帧」指删除动画里重复的作画帧(一拍二、一拍三产生的保持帧),用于还原素材的内容帧率,属于画质处理。本软件不提供内容搬运、平台查重规避一类的功能。\n\n" +
        "版本:v1.5.0。本声明随软件版本更新而可能调整,最终解释权归作者所有。";

    private void ShowPrivacyPolicy()
    {
        var dlg = new ContentDialog
        {
            Title = "隐私政策 · ALH Pro",
            Content = new ScrollViewer
            {
                MaxHeight = 560,
                VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = PrivacyPolicyText(),
                    FontSize = 12,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    LineHeight = 20,
                },
            },
            CloseButtonText = "关闭",
            XamlRoot = this.XamlRoot,
        };
        _ = ALHPro.SafeDialog.ShowAsync(dlg, "隐私政策");
    }

    /// <summary>《隐私政策》全文(媒体处理本地、文件不外发;列明自动联网与主动点击联网、本机日志与清理方式)。</summary>
    private static string PrivacyPolicyText() =>
        "隐私政策 · ALH Pro\n\n" +
        "本隐私政策旨在说明 ALH Pro(以下简称\"本软件\")如何处理您的信息。媒体素材处理全程在本机完成,不上传你的文件或个人信息;仅在检查更新、拉取提示与广告、或你主动点击外链时发起网络请求(对端服务按网络协议可见 IP 与请求头)。本软件不要求您注册账号,不收集、存储或上传您的个人信息。\n\n" +
        "一、本软件收集的信息\n" +
        "本软件不收集您的个人信息。以下说明权且作为补充:软件内所有图片/视频/音频处理均在您本机完成,处理过程中产生的临时文件在处理完成后自动清理,不会上传到任何服务器。\n\n" +
        "二、本机日志与文件\n" +
        "1. 软件会在本机保存运行日志、设置与预设;日志可能记录处理文件名/路径、错误信息及临时文件清理位置,仅用于您自行排查,不会自动上传。\n" +
        "2. 视频处理的中间帧等临时文件在处理完成或下次启动时清理;诊断包仅在你主动导出时生成,内容只保存在本机,是否分享由你决定。\n" +
        "3. 卸载后本机日志、设置或你独立导出的文件可能仍有残留,可手动删除 %LOCALAPPDATA% 下的对应文件夹。\n\n" +
        "三、联网行为(会自动发生的仅前三项,全部列在下面;第 4 项仅在您主动点击时发生)\n" +
        "前三项是本软件会自动发生的全部联网行为。它们的共同点是:只从公开仓库取回公开的文本或图片,请求走 HTTPS,请求头里只有一个固定的程序标识与软件版本号(形如 ALHPro/1.5.0);不涉及您的文件内容、文件名、路径、画面/音频,也不涉及显卡机型等设备信息。\n" +
        "1. 检查更新:启动软件时自动访问 GitHub 官方接口 api.github.com 查询是否有新版本(直连不通时改用镜像 gh-proxy.com 转发同一个接口),只读取公开的最新版本号;检测到新版本会提示您,不自动下载、不自动安装。\n" +
        "2. 广告素材拉取:启动软件时、以及运行期间定时刷新,首选 GitHub Contents 接口 api.github.com,再按顺序尝试 cdn.jsdelivr.net、gh-proxy.com、ghproxy.net、raw.githubusercontent.com(任一成功即停),只取回公开的广告文案与图片(adN.json 及对应广告图)用于界面广告位展示;取回的内容会在您本机保存一份(仅本地,不回传),下次打开软件先显示上次的内容、再联网检查有没有更新;广告不含个性化推荐,不读取您的设备标识、处理记录或使用行为,也不向广告方回传任何数据。\n" +
        "3. 界面提示文案拉取:启动软件时、以及运行期间约每 10 分钟,同样先访问 api.github.com(GitHub Contents 接口),再按与上一条相同的一组镜像地址,只取回公开的纯文本提示文件(hintN.json,其中可能包含一条可点击的官方链接)用于底部状态栏的提示条;提示条每 30 秒在本机轮换,轮换本身不联网。该过程同样是只读拉取,不回传您的任何信息。\n" +
        "4. 问卷入口:仅当您主动点击问卷链接时,才由浏览器打开问卷页面,由该问卷平台按其自身政策处理(本软件不代为提交、不读取结果)。\n" +
        "另:除上述四项外,只有当您主动点击「官网下载」「GitHub下载」「网盘下载」「查看更新详情」「专业版」等链接(由默认浏览器打开对应网页)时才会联网;其中点击金色「专业版」入口会打开官网专业版页 https://alhpro.cn/pro.html。这些完全由您的操作触发,不点击就不会发生,之后的一切由对应网站的规则决定。\n" +
        "不传输什么:以上联网行为均为只读拉取,不上传您的文件内容(图片/视频/音频,以及处理过程中产生的中间帧、临时文件)、文件名、文件路径、画面或音频数据,也不上传显卡型号、显存、驱动版本、CPU、内存、系统版本等设备信息;本软件不做使用行为统计,没有埋点、没有第三方统计 SDK。\n" +
        "补充:广告与提示文案托管在公开代码仓库及其公共镜像 / CDN 上,这些服务在技术上会看到请求来自哪台机器(IP 与请求头),这是任何网络请求都无法避免的;我们能控制的是——请求里不含您的文件信息、设备信息或使用记录。\n" +
        "失败会怎样:任一联网失败(断网、内网、GitHub 不可达)均静默忽略,改用本机已缓存的内容(上次成功取回的广告 / 提示文案),本机也没有缓存时才用软件内置的兜底内容(内置提示文案 / 内置广告卡),不影响任何功能与画质。\n\n" +
        "四、第三方服务\n" +
        "软件集成的开源引擎与模型(FFmpeg、Real-ESRGAN、waifu2x-ncnn、Real-CUGAN、RIFE、Anime4K 着色器、ONNX Runtime、U²-Net、ISNet、BiRefNet、rembg、Demucs、LavaSR、DirectML 等)均为本地调用,不会向它们的作者或任何第三方传输您的数据。\n\n" +
        "五、广告\n" +
        "本软件为免费软件,通过界面广告位展示合作方广告以维持开发维护成本。广告由作者按合规要求审核后展示,您可点广告卡右上角「✕」隐藏本次,或在「设置 → 本次运行不显示广告」勾选(仅对本次运行生效,重启软件自动恢复显示)。关闭不影响软件任何功能。\n\n" +
        "六、您的权利\n" +
        "由于本软件不收集您的个人信息,无需也无法向您提供查询、更正、删除个人信息的途径。您可以随时卸载本软件;卸载后本机日志、设置或你独立导出的文件可能仍有残留,可手动删除 %LOCALAPPDATA% 下的对应文件夹。\n\n" +
        "七、隐私政策更新\n" +
        "若本政策发生变化,将随软件版本更新一并说明。如您对本政策有疑问,可通过软件内「关于 → 联系方式」渠道与作者联系。\n\n" +
        "本政策随软件版本更新,当前适用 v1.5.0 及以后(自 2026-09-06 起生效)。";

    private async void About_Click(object sender, RoutedEventArgs e)
    {
        var content = new StackPanel { Spacing = 8 };

        // 标题 + 版本 + 署名
        content.Children.Add(new TextBlock
        {
            Text = "ALH Pro",
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        content.Children.Add(new TextBlock
        {
            Text = $"版本 v{UpdateChecker.CurrentVersion} · 构建 {File.GetLastWriteTime(typeof(MainPage).Assembly.Location):MM-dd HH:mm}",
            FontSize = 12,
            Opacity = 0.7,
        });
        // 更新详情:查看当前版本更新了什么(读取随包 RELEASE_NOTES.md)
        var notesLink = new Microsoft.UI.Xaml.Controls.HyperlinkButton
        {
            Content = "查看更新详情(v" + UpdateChecker.CurrentVersion + ")",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 0),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        notesLink.Click += (_, _) =>
        {
            // 更新日志(历史版本可翻,作者的话在最顶部)
            try { _ = ShowUpdateLogAsync(fromStartup: false); } catch { }
        };
        content.Children.Add(notesLink);
        // 用户协议:首次启动已同意,此处可随时回看(与启动弹窗共用同一份文本)
        var agreementLink = new Microsoft.UI.Xaml.Controls.HyperlinkButton
        {
            Content = "查看用户协议",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 0),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        agreementLink.Click += (_, _) => { try { ShowUserAgreement(); } catch { } };
        content.Children.Add(agreementLink);
        // 声明(免责/赞助/版权/第三方):随时可看
        var declLink = new Microsoft.UI.Xaml.Controls.HyperlinkButton
        {
            Content = "查看声明(免责 / 赞助 / 版权)",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 0),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        declLink.Click += (_, _) => { try { ShowUserDeclarations(); } catch { } };
        content.Children.Add(declLink);
        // 隐私政策:随时可看(明确"无账号、无数据收集/上传";接广告/上架需此告知义务)
        var privacyLink = new Microsoft.UI.Xaml.Controls.HyperlinkButton
        {
            Content = "查看隐私政策",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 0),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        privacyLink.Click += (_, _) => { try { ShowPrivacyPolicy(); } catch { } };
        content.Children.Add(privacyLink);
        // 问卷:常驻入口(关于页随时可填)
        var surveyLink = new Microsoft.UI.Xaml.Controls.HyperlinkButton
        {
            Content = "填写问卷(反馈建议)",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 0),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        surveyLink.Click += (_, _) =>
        {
            TryOpenExternalUrl(SurveyUrl, "问卷");
        };
        content.Children.Add(surveyLink);
        // 手动检查更新:点击后显示结果;成功展示"已最新/发现新版本",失败才提示(启动静默检查不打扰)
        var updateRow = new StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 10 };
        var updateBtn = new Button
        {
            Content = "检查更新",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(14, 4, 14, 4),
        };
        var updateResult = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.8,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        updateBtn.Click += async (_, _) =>
        {
            updateBtn.IsEnabled = false;
            updateResult.Text = "检查中...";
            var r = await UpdateChecker.CheckAsync();
            if (r is null)
            {
                updateResult.Text = "网络或 GitHub 不通(国内直连慢/被限制),建议:①使用加速器或镜像 ②稍后重试 ③直接在 GitHub 仓库页面查看最新 Release,或走官网下载";
                updateBtn.IsEnabled = true;
                return;
            }
            var (hasNew, tag, _) = r.Value;
            // 【2026-09-17 用户反馈:检查更新后面没有官网下载】
            // 三个下载渠道现在**无论如何都显示**(已是最新也显示):官网最稳、GitHub 常打不开、网盘兜底。
            updateResult.Inlines.Clear();
            updateResult.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = hasNew ? $"发现新版本 {tag} · " : "已是最新版本 ✓ · "
            });
            AddDownloadLinks(updateResult);
            updateBtn.IsEnabled = true;
        };
        // 打开关于页时就说明"启动时已自动检查",消除"软件好像不会主动检查更新"的疑虑
        updateResult.Text = $"启动时已自动检查更新(当前 v{UpdateChecker.CurrentVersion});点右边可立即再查一次";
        updateRow.Children.Add(updateBtn);
        updateRow.Children.Add(updateResult);
        content.Children.Add(updateRow);

        // 作者 + 头像(参照专业版:程序目录 avatar.png/avatar.jpg 优先;默认图改名 avatar_default.jpg 生成在可写位置;
        // 用 FileStream + SetSource 流式解码并 DecodePixelWidth=128,避免绝对路径 new Uri 静默失败;ImageFailed 回退默认图;
        // 椭圆初始填充蓝色圆底,任何失败都保留可见圆,绝不留空圆。)
        var authorRow = new StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 16 };
        var authorGroup = new StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 10 };
        var avatarFallbackFill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 79, 140, 239));
        var avatarEllipse = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 44,
            Height = 44,
            StrokeThickness = 0,
            Fill = avatarFallbackFill,
        };
        void SetAvatarImage(Microsoft.UI.Xaml.Media.Imaging.BitmapImage bmp)
        {
            try
            {
                avatarEllipse.Fill = new Microsoft.UI.Xaml.Media.ImageBrush
                {
                    ImageSource = bmp,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                };
            }
            catch { try { avatarEllipse.Fill = avatarFallbackFill; } catch { } }
        }
        async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> TryReadAvatarBitmapAsync(string path, bool withFallbackHandler = true)
        {
            try
            {
                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 128 };
                if (withFallbackHandler)
                {
                    var chosen = path;
                    bmp.ImageFailed += async (_, _) =>
                    {
                        try
                        {
                            var fallbackPath = EnsureDefaultAvatarFile();
                            if (!string.IsNullOrWhiteSpace(fallbackPath)
                                && !string.Equals(fallbackPath, chosen, StringComparison.OrdinalIgnoreCase))
                            {
                                var fallback = await TryReadAvatarBitmapAsync(fallbackPath, withFallbackHandler: true);
                                if (fallback is not null) { SetAvatarImage(fallback); return; }
                            }
                        }
                        catch { }
                        // 兜底也失败：退回可见的纯色蓝圆，不留空圆。
                        try { avatarEllipse.Fill = avatarFallbackFill; } catch { }
                    };
                }
                using var stream = System.IO.File.OpenRead(path);
                // 【审查 C6】异步等待解码完成后再随 using 释放 FileStream,避免 SetSource 后立刻 Dispose 把还在读的流关掉。
                await bmp.SetSourceAsync(stream.AsRandomAccessStream());
                return bmp;
            }
            catch (Exception ex)
            {
                try { AppLogger.Warn("读取头像失败: " + ex.Message); } catch { }
                return null;
            }
        }
        try
        {
            string? avatarPath = null;
            foreach (var name in new[] { "avatar.png", "avatar.jpg" })
            {
                var candidate = Path.Combine(AppContext.BaseDirectory, name);
                if (File.Exists(candidate)) { avatarPath = candidate; break; }
            }
            avatarPath ??= EnsureDefaultAvatarFile();
            if (!string.IsNullOrWhiteSpace(avatarPath))
            {
                var avatarBmp = await TryReadAvatarBitmapAsync(avatarPath);
                if (avatarBmp is not null) SetAvatarImage(avatarBmp);
            }
        }
        catch (Exception ex)
        {
            try { AppLogger.Warn("加载头像失败，使用默认圆底: " + ex.Message); } catch { }
            try
            {
                var fallbackPath = EnsureDefaultAvatarFile();
                if (!string.IsNullOrWhiteSpace(fallbackPath))
                {
                    var fallback = await TryReadAvatarBitmapAsync(fallbackPath, withFallbackHandler: false);
                    if (fallback is not null) SetAvatarImage(fallback);
                }
            }
            catch { try { avatarEllipse.Fill = avatarFallbackFill; } catch { } }
        }
        authorGroup.Children.Add(avatarEllipse);
        var authorTexts = new StackPanel { VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center, Spacing = 2 };
        authorTexts.Children.Add(new TextBlock { Text = "AlL.H", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        authorTexts.Children.Add(new TextBlock { Text = "作者 · 免费公益", FontSize = 10, Opacity = 0.6 });
        authorGroup.Children.Add(authorTexts);
        authorRow.Children.Add(authorGroup);
        content.Children.Add(authorRow);

        // 「赞助作者」:与左下角入口同一张赞助卡片(赞助码大图 + 爱发电主页)
        var rewardBtn = new Button
        {
            Content = "赞助作者",
            FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(14, 6, 14, 6),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 0, 0),
        };
        ToolTipService.SetToolTip(rewardBtn, "完全免费,赞助自愿(赞助码 + 爱发电主页)");
        rewardBtn.Click += (_, _) => ShowCoffeeCard();
        content.Children.Add(rewardBtn);
        content.Children.Add(new Border
        {
            Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            Margin = new Microsoft.UI.Xaml.Thickness(0, 2, 0, 2),
        });

        // 功能
        content.Children.Add(new TextBlock
        {
            Text = "功能:图片超分、AI 抠图、视频超分 + 光流补帧、\n智能去重、转场识别、批量处理、音频增强。",
            FontSize = 12,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });

        // 模型致谢(蓝色超链接,点击跳转项目官网)
        content.Children.Add(new TextBlock
        {
            Text = "模型与引擎致谢(点击名称可访问项目)",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        var modelLinks = new (string name, string desc, string url)[]
        {
            ("waifu2x(含 ONNX)", "naoaki / nihui(ncnn) / nagadomi(nunif)", "https://github.com/nagadomi/waifu2x"),
            ("Real-ESRGAN(含 ONNX)", "Xintao Wang 等 + nihui/ncnn", "https://github.com/xinntao/Real-ESRGAN"),
            ("Real-CUGAN(含 ncnn 权重)", "bilibili + nihui/ncnn", "https://github.com/bilibili/ailab"),
            ("realcugan-ncnn-vulkan(引擎包装层)", "nihui/ncnn(MIT © 2019)", "https://github.com/nihui/realcugan-ncnn-vulkan"),
            ("Anime4K(1x 修复着色器)", "bloc97(MIT © 2019-2021)", "https://github.com/bloc97/Anime4K"),
            ("HT-Demucs(音频源分离)", "adefossez / Meta AI", "https://github.com/adefossez/demucs"),
            ("LavaSR(音频超分)", "Kunal Sharma 等(Apache-2.0)", "https://github.com/ysharma3501/LavaSR"),
            ("RIFE(含 ONNX)", "Zhewei Huang 等 + nihui/ncnn", "https://github.com/hzwer/arXiv2020-RIFE"),
            ("U²-Net", "Qin 等", "https://github.com/xuebinqin/U-2-Net"),
            ("ISNet", "Xuebin Qin 等", "https://github.com/xuebinqin/DIS"),
            ("BiRefNet", "ZhengPeng7(BiRefNet)", "https://github.com/ZhengPeng7/BiRefNet"),
            ("rembg(模型封装)", "Daniel Gatis", "https://github.com/danielgatis/rembg"),
            ("ffmpeg", "FFmpeg 团队(BtbN 构建)", "https://ffmpeg.org"),
            ("ONNX Runtime", "Microsoft", "https://github.com/microsoft/onnxruntime"),
            ("DirectML(显卡推理)", "Microsoft(MIT 代码 + 微软软件许可条款)", "https://www.nuget.org/packages/Microsoft.AI.DirectML"),
            ("Windows App SDK / WinUI 3", "Microsoft", "https://github.com/microsoft/WindowsAppSDK"),
            (".NET 8", "Microsoft", "https://github.com/dotnet/runtime"),
            ("ONNX 转换模型(waifu2x/动漫动画)", "deepghs / tidus2102", "https://huggingface.co"),
            ("Apollo(音乐修复,规划中 · 免费版未随包)", "清华大学 / 腾讯 AI Lab", "https://github.com/JusperLee/Apollo"),
        };
        foreach (var (name, desc, url) in modelLinks)
        {
            var line = new TextBlock { FontSize = 11, Opacity = 0.85, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap };
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "· " });
            var link = new Microsoft.UI.Xaml.Documents.Hyperlink { NavigateUri = new Uri(url) };
            link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = name });
            line.Inlines.Add(link);
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " — " + desc });
            content.Children.Add(line);
        }
        // 【2026-09-13】个人致谢不写在这里 —— 关于页的「特别致谢(不分先后)」名单是【自动扫描程序目录 thanks\ 文件夹】
        // 生成的:文件名 = 显示的网名,`.txt` = 只写名字、`.png/.jpg` = 带头像。新增一位只需在 thanks\ 放一个文件。
        // 「记住羡鱼」就是这么加的:thanks\记住羡鱼.txt(仓库两处:ImgUpscalerUI\thanks\ 与 发布版\thanks\)。
        // 【踩过的坑】不要像本文件早先那样直接 content.Children.Add 一行文本:会和既有名单重复显示,
        // 而且以后加头像/排序都没地方挂 —— 走 thanks\ 才是这套名单的设计口径。
        // 许可声明可直接点开
        var noticesPath = Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.txt");
        if (File.Exists(noticesPath))
        {
            var docLink = new HyperlinkButton
            {
                Content = "完整许可声明(THIRD_PARTY_NOTICES.txt)",
                FontSize = 11,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 141, 255)),
            };
            docLink.Click += (_, _) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(noticesPath)
                    {
                        UseShellExecute = true,
                    });
                }
                catch { }
            };
            content.Children.Add(docLink);
        }

        // 致谢:自动扫描程序目录 thanks/ 文件夹(文件名=名字,支持后续添加)
        var thanksDir = Path.Combine(AppContext.BaseDirectory, "thanks");
        if (Directory.Exists(thanksDir))
        {
            var thankFiles = Directory.EnumerateFiles(thanksDir)
                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))   // 纯名字文件(无头像;文件名即名字)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (thankFiles.Length > 0)
            {
                content.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
                });
                content.Children.Add(new TextBlock
                {
                    Text = "特别致谢(不分先后)— 帮忙找 问题、反馈问题,让 ALH Pro 越来越好",
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                });
                // 名单:只显示头像 + 名字,横向排列自动换行
                var thanksControl = new ItemsControl();
                thanksControl.ItemsPanel = (Microsoft.UI.Xaml.Controls.ItemsPanelTemplate)
                    Microsoft.UI.Xaml.Markup.XamlReader.Load(
                        "<ItemsPanelTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
                        "<ItemsWrapGrid Orientation='Horizontal' ItemWidth='150' ItemHeight='64'/>" +
                        "</ItemsPanelTemplate>");
                foreach (var f in thankFiles)
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    bool hasAvatar = !f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
                    var row = new StackPanel
                    {
                        Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
                        Spacing = 8,
                        VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                    };
                    if (hasAvatar)
                    {
                        row.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
                        {
                            Width = 40,
                            Height = 40,
                            StrokeThickness = 0,
                            Fill = new Microsoft.UI.Xaml.Media.ImageBrush
                            {
                                ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(f)),
                                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                            },
                        });
                    }
                    // 只显示名字(无头像/无圆点占位,简洁)
                    row.Children.Add(new TextBlock
                    {
                        Text = name,
                        FontSize = 12,
                        VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                    });
                    thanksControl.Items.Add(row);
                }
                content.Children.Add(thanksControl);
            }
        }

        // ===== 版权声明 =====
        content.Children.Add(new Border
        {
            Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            Margin = new Microsoft.UI.Xaml.Thickness(0, 2, 0, 2),
        });
        var copyright = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.85,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        };
        copyright.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = "© 2026 AlL.H. · GPL-3.0 开源许可",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        copyright.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = "「ALH Pro」软件界面与代码版权归 AlL.H 所有,以 GNU GPL v3 开源:可自由使用、修改与再分发(含商业使用),但须保留本版权声明、GPL-3.0 原文,并让改动后的版本同样以 GPL-3.0 开放源码。开源模型与引擎版权归各原作者所有(见上方致谢与许可声明),仅作为本软件底层能力使用,请遵循各自的许可,请勿移除版权信息。",
        });
        content.Children.Add(copyright);

        // 关于弹窗:全屏遮罩 + 中央圆角卡片(水平垂直精确居中)
        var popup = new Microsoft.UI.Xaml.Controls.Primitives.Popup { XamlRoot = this.XamlRoot };
        var overlay = new Grid
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(150, 0, 0, 0)),
        };
        // 遮罩随窗口尺寸变化自适应(全屏/调整大小时不残留显示问题);
        // 卡片与滚动区高度跟随窗口:窗口过小时也能滚动看全(不超出屏幕被截断)
        Border? card = null;
        ScrollViewer? scroll = null;
        Action ResizeOverlay = () =>
        {
            var w = this.ActualWidth > 0 ? this.ActualWidth : this.XamlRoot.Size.Width;
            var h = this.ActualHeight > 0 ? this.ActualHeight : this.XamlRoot.Size.Height;
            overlay.Width = w;
            overlay.Height = h;
            if (card != null) card.MaxHeight = Math.Max(280, h - 32);
            if (scroll != null) scroll.MaxHeight = Math.Max(220, h - 100);
        };
        // 单例守卫:已有关于弹窗打开时直接关闭旧的(防连点叠加)
        if (_aboutPopup?.IsOpen == true) _aboutPopup.IsOpen = false;
        void OnSizeChanged(object s, SizeChangedEventArgs a) => ResizeOverlay();
        this.SizeChanged += OnSizeChanged;
        popup.Closed += (_, _) => this.SizeChanged -= OnSizeChanged;
        card = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppPanelBrush"],
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(14),
            Width = 660,
            MaxHeight = 780,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        var cardPanel = new StackPanel();
        var header = new Grid { ColumnSpacing = 8, Margin = new Microsoft.UI.Xaml.Thickness(18, 12, 10, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = "关于 ALH Pro",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        });
        var closeBtn = new Button
        {
            Content = "✕",
            FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(0),
        };
        closeBtn.Click += (_, _) => popup.IsOpen = false;
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        cardPanel.Children.Add(header);
        cardPanel.Children.Add(new Border
        {
            Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            Margin = new Microsoft.UI.Xaml.Thickness(12, 0, 12, 6),
        });
        scroll = new ScrollViewer
        {
            Content = content,
            MaxHeight = 660,
            Padding = new Microsoft.UI.Xaml.Thickness(18, 0, 22, 16),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        cardPanel.Children.Add(scroll);
        card.Child = cardPanel;
        overlay.Children.Add(card);
        ResizeOverlay();   // 首次按当前窗口尺寸设置卡片/滚动区高度
        // 点遮罩关闭;卡片内部点击不冒泡
        overlay.Tapped += (_, _) => popup.IsOpen = false;
        card.Tapped += (_, args) => args.Handled = true;
        popup.Child = overlay;
        _aboutPopup = popup;
        popup.IsOpen = true;
    }

    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _aboutPopup;   // 关于弹窗(单例守卫)
    private DateTime _coffeeCardOpenedAt;   // 打码界面打开时间(判断停留≥5秒)
    private bool _coffeeViaSponsor;         // 是否从赞助提示进入打码界面
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _logPopup;     // 日志弹窗(单例守卫)

    /// <summary>默认启动页:-1=上次退出界面(默认) 0=图片放大 1=图片抠图 2=视频处理 3=音频处理。
    /// 【2026-09-23】原第 5 项 4=视频抠图 随该功能下线删除;老设置里存的 4 会被 IsValidPage 挡掉
    /// ⇒ 保持 -1(上次退出界面),不会指向一个不存在的页面。</summary>
    private int _startupPage = -1;
    private static string StartupFile => ParaPaths.SettingsFile("startup-page.txt");
    // 最近一次使用的界面(切换即写,退出时也写):"上次退出界面"模式启动用
    private static string LastPageFile => ParaPaths.SettingsFile("last-page.txt");
    // 【2026-11-02】还原界面的进度标记:还原前写、界面稳定 3 秒后删。
    // 下次启动还看到它 ⇒ 上一次是在还原这一步被崩掉的,本次不还原(见构造函数)。
    private static string RestoreGuardFile => ParaPaths.SettingsFile("restore-guard.txt");

    /// <summary>【2026-11-09】正常关闭窗口时把「还原中」标记清掉:15 秒计时器可能还没到就退出,
    /// 残留标记会让下次启动白白退回图片放大。</summary>
    public static void ClearRestoreGuard()
    {
        try { if (File.Exists(RestoreGuardFile)) File.Delete(RestoreGuardFile); } catch { }
    }

    private void LoadStartupPage()
    {
        try
        {
            if (File.Exists(StartupFile) && int.TryParse(File.ReadAllText(StartupFile).Trim(), out var p)
                && AlhPro.Core.StartupPageMap.IsValidPage(p))   // 【A2】范围 0~3(视频抠图下线后 4 已非法 ⇒ 老设置自动回落到"上次退出界面")
                _startupPage = p;
        }
        catch { }
    }

    private void SaveStartupPage(int p)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StartupFile)!);
            File.WriteAllText(StartupFile, p.ToString());
        }
        catch { }
    }

    /// <summary>记录最近使用的界面(0图片 1抠图 2视频):切换页面与退出时都写,供「上次退出界面」启动。</summary>
    private void SaveLastPage(int page)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LastPageFile)!);
            File.WriteAllText(LastPageFile, page.ToString());
        }
        catch { }
    }

    private int LoadLastPage()
    {
        try
        {
            if (File.Exists(LastPageFile) && int.TryParse(File.ReadAllText(LastPageFile).Trim(), out var p)
                && AlhPro.Core.StartupPageMap.IsValidLastPage(p))   // 【A2】范围 0~3(音频处理曾被漏掉;视频抠图下线后 4 不再合法)
                return p;
        }
        catch { }
        return 0;   // 无历史记录:默认图片放大
    }

    private bool _diagExporting;

    private async void ExportDiagnostic_Click(object sender, RoutedEventArgs e)
        => await ExportDiagnosticPackageAsync();

    private async Task ExportDiagnosticPackageAsync(Button? topExportBtn = null, Button? exportBtn = null)
    {
        if (_diagExporting) return;
        _diagExporting = true;
        SidebarDiagnosticButton.IsEnabled = false;
        if (topExportBtn != null) topExportBtn.IsEnabled = false;
        if (exportBtn != null) exportBtn.IsEnabled = false;
        string? targetPath = null;
        bool targetWriteStarted = false;
        bool targetWriteCompleted = false;
        try
        {
            try
            {
            var picker = new Windows.Storage.Pickers.FileSavePicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeChoices.Add("ZIP 压缩包", new System.Collections.Generic.List<string> { ".zip" });
            picker.SuggestedFileName = $"ALHPro_Diag_{DateTime.Now:yyyyMMdd_HHmm}";
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            targetPath = file.Path;
            // 临时目录用【系统 %TEMP%】而非应用临时根:应用临时清理(启动/立即清理/退出)会扫 alh_*/imgup_*
            // 前缀,若诊断导出目录也带 alh_diag_ 前缀,可能被并发清理扫空 → 导出 0K。放系统 %TEMP% 隔离。
            var tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"alhdiag_{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(tmpDir);
            try
            {
                int gathered = 0;
                // ① 设备信息:必写(哪怕其它都失败,诊断包也有内容,不会 0K)
                var info = new System.Text.StringBuilder();
                info.AppendLine($"ALH Pro 诊断包 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                info.AppendLine($"版本: v{UpdateChecker.CurrentVersion} · 构建 {File.GetLastWriteTime(typeof(MainPage).Assembly.Location):MM-dd HH:mm}");
                info.AppendLine($"系统: {Environment.OSVersion} · {(Environment.Is64BitOperatingSystem ? "64 位" : "32 位")}");
                try { info.AppendLine($"硬件: {SafeRender.CpuName} · 显存 {MeasuredVramGBText(false)} / 内存 {SafeRender.TotalRamGB:0.#}GB"); } catch { }
                try { foreach (var n in GpuInfo.GetAdapterNames()) info.AppendLine("GPU: " + n); } catch { }
                try { foreach (var v in GpuInfo.GetDriverVersions()) info.AppendLine("驱动: " + v); } catch { }
                try
                {
                    info.AppendLine("引擎: waifu2x=" + (EngineService.FindWaifu2x() != null) +
                        ", realesrgan=" + (EngineService.FindRealESRGAN() != null) +
                        ", ffmpeg=" + (ALHPro.VideoService.FfmpegPath != null) +
                        ", rife=" + (ALHPro.VideoService.RifePath != null));
                    info.AppendLine("模型: 超分ONNX=" + (ALHPro.EsrganOnnxService.FindModel() != null) +
                        ", 动漫ONNX=" + (ALHPro.EsrganOnnxService.FindWaifu2xModel() != null) +
                        ", 补帧ONNX=" + (ALHPro.RifeOnnxService.Available()));
                }
                catch { }
                info.AppendLine("计算设备设置: GPU " + AppSettings.GpuIndex);
                // 【ncnn 实测结论必须现测现写】原来这里贴的是 AppSettings.VulkanReport —— 那是【按版本缓存的快照】,
                // 生成时间永远早于任何一次真机探测,而且探测出结论后没有任何代码去刷新它 → 报告永远显示"未测"
                // (用户重装后尤其明显:全新安装必然在空缓存下重建快照)。这里强制实测一次再写实时结论。
                // 顺带修好读/写编号不一致:写侧(处理任务)用 ResolveEngineGpu 解析出的编号,读侧若固定用
                // AppSettings.GpuIndex,在设备表还没枚举的窗口里会查错键 → 明明测过也显示"未测"。
                int probeGpu = AppSettings.GpuIndex;
                try { probeGpu = ALHPro.EngineService.ResolveEngineGpu(AppSettings.GpuIndex); } catch { }
                try
                {
                    // 只对"本来会显示未测"的引擎强制实测,否则直接用已有结论 —— 正常机器导出不额外等待。
                    var needProbe = new System.Collections.Generic.List<string>();
                    foreach (var eng in new[] { "realesrgan", AlhPro.Core.RealCugan.EngineName, "waifu2x" })
                        if (!ALHPro.EngineService.TryGetNcnnVerdict(eng, probeGpu).HasValue) needProbe.Add(eng);
                    if (needProbe.Count > 0 && ALHPro.EngineService.AnyProcessing)
                    {
                        info.AppendLine("导出时有任务正在运行。已保留现有设备检测记录，未启动额外的显卡测试。");
                        AppLogger.Info("[探测] 诊断包导出时正在处理素材，跳过额外显卡测试。");
                    }
                    else if (needProbe.Count > 0)
                    {
                        // 【2026-09-30 · t62 B1/F3/L2】顺序与极性都要钉住:
                        //   ① **先只读问台账**(EngineService.WouldSkipProbeThisSession,无副作用)⇒ 分流出
                        //      willProbe / skippedBySession;
                        //   ② **再写状态栏**:只有"真的会探"才允许说「正在实测…」—— 这一步只有在跳过闸
                        //      极性正确时才成立(B1 之前闸门永远是"跳过",willProbe 恒为空,F3 的修复被抵消);
                        //   ③ **最后**才真探测(下面那道 `if (willProbe.Count > 0)`)。
                        //   ⚠ 「先问台账、再对外宣称」的顺序由测试钉住(t61 的 L2:IndexOf 顺序断言)。
                        var willProbe = new System.Collections.Generic.List<string>();
                        var skippedBySession = new System.Collections.Generic.List<string>();
                        foreach (var eng in needProbe)
                            (ALHPro.EngineService.WouldSkipProbeThisSession(eng, probeGpu) ? skippedBySession : willProbe).Add(eng);
                        var prevStatus = StatusText.Text;
                        try
                        {
                            if (willProbe.Count == 0)
                                StatusText.Text = "本会话已试过这几个引擎(未测通)—— 不再重复实测,报告里照实写「未测通」";
                            else
                                StatusText.Text = "正在检测显卡兼容性，结果会写入诊断包，最长约 90 秒…";
                        }
                        catch { }
                        // 【2026-09-30 · t64 复核 low】开头这句要按**实际会走哪条路**分情形:
                        // 全部被台账拦住时不许再写「导出时强制实测一次」—— 那次一次都没探(下文 AppLogger
                        // 那句早就写对了,只有这行漏改)。文案对齐:真探 ⇒ "强制实测一次";全拦 ⇒ "全部跳过"。
                        info.AppendLine(willProbe.Count > 0
                            ? $"ncnn 探测:本机此前没有 {string.Join(" / ", needProbe)} 的实测结论,导出时强制实测一次"
                              + (skippedBySession.Count > 0
                                  ? $"(其中 {string.Join(" / ", skippedBySession)} 本会话已试过且未测通 ⇒ 本次跳过(不重复白等;重启软件即可重试),报告照实写「未测通」)"
                                  : "")
                            : $"ncnn 探测:本机此前没有 {string.Join(" / ", needProbe)} 的实测结论,"
                              + $"但 {string.Join(" / ", skippedBySession)} 本会话已试过且未测通 ⇒ 本次全部跳过(不重复实测,不重复白等;重启软件即可重试),报告照实写「未测通」");
                        AppLogger.Info($"[探测] 诊断包导出:此前无 {string.Join("/", needProbe)} 的实测结论,"
                            + (willProbe.Count > 0 ? $"强制实测({string.Join("/", willProbe)},GPU {probeGpu})" : "但本会话已试过同一键且未测通 ⇒ 本次全部跳过(不重复白等)")
                            + (skippedBySession.Count > 0 ? $";跳过:{string.Join("/", skippedBySession)}" : ""));
                        // 真探测:只对**台账放行**的引擎(被跳过的绝不再白等一次)
                        if (willProbe.Count > 0)
                        {
                            using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                            foreach (var eng in willProbe)
                            {
                                try
                                {
                                    await ALHPro.EngineService.EnsureNcnnProbeAsync(
                                        eng, probeGpu, model: null, probeCts.Token, force: true);
                                }
                                catch (Exception ex) { AppLogger.Warn($"[探测] 诊断包强制实测 {eng} 失败(不影响打包):{ex.Message}"); }
                            }
                        }
                        // 报告行:每个引擎都给一行(被跳过的也照实写"未测通 + 原因")
                        foreach (var eng in needProbe)
                        {
                            // 【2026-09-27 · E1 修】这一行**不再看 EnsureNcnnProbeAsync 的返回值** —— 那个 bool
                            // 把"探测跑完并判不可用"(结论已落盘)与"探测没跑完"(60 秒无响应被强杀 / 被取消 /
                            // 空闲显存不足跳过)压成同一个 false ⇒ 1355 那台机什么都没测到却被写成
                            // 「实测不可用 → 走 ONNX 稳定引擎」,而同一份文件的汇总行写着"未测"、启动自检写着
                            // "GPU 加速可用" —— 三句互相打脸。
                            // 现在判据只看**落盘/进程内结论**(EngineService.DescribeProbeAttempt):
                            // 有结论才说"实测可用/实测不可用",没结论一律说"本次未测通(原因:…)+ 不落盘 + 下次照旧试"。
                            // 文案(含 Real-CUGAN 那条"没有 ONNX 版本"的出路)统一取自 AlhPro.Core.NcnnProbeWording。
                            var probe = ALHPro.EngineService.DescribeProbeAttempt(eng, probeGpu);
                            info.AppendLine($"ncnn 探测({eng}, GPU {probeGpu}): {probe.Text}");
                        }
                        try { StatusText.Text = prevStatus; } catch { }
                    }
                }
                catch (Exception ex) { AppLogger.Warn("[探测] 诊断包 ncnn 实测异常(不影响打包):" + ex.Message); }
                info.AppendLine("ncnn 实测结论(导出时实时): " + ALHPro.EngineService.DescribeNcnnVerdicts(probeGpu));
                // 【2026-09-27 · 三处报告点的口径关系】这一行标题要说清范围(1355 里三句打脸的根源是没人说范围):
                //   · 上面那几行「ncnn 探测(引擎, GPU n)」= **这一次探测**的结果(可用/不可用/未测通);
                //   · 本行「ncnn 实测结论(导出时实时)」= **落盘结论**的汇总(没落盘就是"未测通");
                //   · 下面「Vulkan 自检报告」= 设备/驱动这一层的结果(未手动重检时为启动快照，不判断任何引擎走哪条路)。
                // 手动重检成功/无显卡/失败后写本次真实 VulkanCheck.Report 或明确失败原因，并与已保存快照分清来源。
                AppendDiagnosticVulkanReport(info);
                info.AppendLine("临时文件目录: " + ALHPro.EngineService.TempRoot);
                var infoPath = System.IO.Path.Combine(tmpDir, "设备信息.txt");
                System.IO.File.WriteAllText(infoPath, info.ToString());
                gathered++;
                // ② 日志(可有可无,失败不阻塞)
                try { System.IO.File.Copy(AppLogger.LogFile, System.IO.Path.Combine(tmpDir, "diagnostic.log"), true); gathered++; } catch { }
                // ②b 退出诊断文件(启动即退出时 WriteCrashDiagnostic 写在日志目录的 退出诊断_*.txt)——诊断包必须带上,
                //     否则启动即退出只有"日志停在一处",拿不到异常堆栈,定位不了。
                try
                {
                    var logDir = System.IO.Path.GetDirectoryName(AppLogger.LogFile);
                    if (logDir != null && System.IO.Directory.Exists(logDir))
                        // 通配写成 *诊断_*.txt:旧版本写下的文件名前缀不同,一并带上,老用户的诊断包不会缺。
                        foreach (var cd in System.IO.Directory.EnumerateFiles(logDir, "*诊断_*.txt"))
                        { System.IO.File.Copy(cd, System.IO.Path.Combine(tmpDir, System.IO.Path.GetFileName(cd)), true); gathered++; }
                }
                catch { }
                // ②c 最近一次视频任务摘要(若存在):引擎运行配置 + 各阶段结果,避免在长日志里翻
                try
                {
                    var lastRun = AppLogger.LastTaskSummaryFile;
                    if (!string.IsNullOrEmpty(lastRun) && System.IO.File.Exists(lastRun))
                    { System.IO.File.Copy(lastRun, System.IO.Path.Combine(tmpDir, "最近任务摘要.txt"), true); gathered++; }
                }
                catch { }
                // ③ 设置文件(均为本地参数,无隐私)
                try
                {
                    var settingsDir = System.IO.Path.GetDirectoryName(ParaPaths.SettingsFile("app-settings.json"));
                    if (settingsDir != null && System.IO.Directory.Exists(settingsDir))
                        foreach (var s in System.IO.Directory.EnumerateFiles(settingsDir, "*.json"))
                        { System.IO.File.Copy(s, System.IO.Path.Combine(tmpDir, System.IO.Path.GetFileName(s)), true); gathered++; }
                    try { System.IO.File.Copy(ALHPro.AppLogger.LogSettingsFile, System.IO.Path.Combine(tmpDir, "log-settings.json"), true); gathered++; } catch { }
                    // 【ncnn 探测结论原样带上】此前这里只枚举 *.json,而探测结算是 settings\ncnn-probe.txt(.txt)
                    // → 被静默漏掉,诊断包里根本没有"到底测了什么"的第一手材料,只能看到报告里的"未测"。
                    try
                    {
                        var probeFile = ALHPro.EngineService.NcnnProbeCacheFilePath;
                        if (System.IO.File.Exists(probeFile))
                        { System.IO.File.Copy(probeFile, System.IO.Path.Combine(tmpDir, "ncnn-probe.txt"), true); gathered++; }
                    }
                    catch { }
                    // 【DirectML 结论账本原样带上 · 2026-09-24 复审 F2】同一条教训再来一次:音频分离"这台卡
                    // 跑不了 Demucs"的结论落在 settings\dml-verdicts.txt(.txt),只枚举 *.json 就会把它漏掉 ——
                    // 用户报"音频一直走 CPU"时,包里看不到是哪个模型/哪张卡/什么时候判的、失败了几次。
                    try
                    {
                        var verdictFile = ALHPro.EsrganOnnxService.AudioDmlVerdictFilePath;
                        if (System.IO.File.Exists(verdictFile))
                        { System.IO.File.Copy(verdictFile, System.IO.Path.Combine(tmpDir, "dml-verdicts.txt"), true); gathered++; }
                    }
                    catch { }
                }
                catch { }
                // ④ 打包到内存流(不落地临时 zip,避免被清理/边写边读竞态),再写入用户选的保存文件
                var entries = System.IO.Directory.EnumerateFiles(tmpDir).ToArray();
                if (entries.Length == 0)   // 全失败兜底:至少塞设备信息,绝不 0K
                {
                    System.IO.File.WriteAllText(infoPath, info.ToString());
                    entries = new[] { infoPath };
                }
                byte[] zipBytes;
                using (var ms = new System.IO.MemoryStream())
                {
                    using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                    {
                        foreach (var f in entries)
                            System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(z, f, System.IO.Path.GetFileName(f));
                    }
                    zipBytes = ms.ToArray();
                }
                if (zipBytes.Length == 0)
                    throw new InvalidOperationException("打包内容为空");
                // 经 WinRT FileIO 写入(比 File.Copy 到 file.Path 更可靠:兼容 OneDrive/网络盘等虚拟路径,且不引入 using System.IO 冲突)
                targetWriteStarted = true;
                await Windows.Storage.FileIO.WriteBytesAsync(file, zipBytes);
                targetWriteCompleted = true;
                var okDlg = new ContentDialog
                {
                    Title = "诊断包已导出",
                    Content = new TextBlock
                    {
                        Text = $"已保存:\n{file.Path}\n\n把此文件发给作者即可快速定位问题。",
                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    },
                    CloseButtonText = "好的",
                    XamlRoot = this.XamlRoot,
                };
                // 【2026-10-16】走串行闸门:导出诊断包时设置弹窗往往还开着。
                await ALHPro.SafeDialog.ShowAsync(okDlg, "诊断包已导出");
            }
            finally
            {
                try { System.IO.Directory.Delete(tmpDir, true); } catch { }
            }
            }
            catch (Exception ex)
            {
                // 【审查 B3】失败不能只写普通日志:尝试清掉未写完的目标文件,记录 Warn/Error,并弹明确原因。
                if (targetWriteStarted && !targetWriteCompleted && !string.IsNullOrWhiteSpace(targetPath))
                {
                    try
                    {
                        if (System.IO.File.Exists(targetPath)) System.IO.File.Delete(targetPath);
                    }
                    catch (Exception delEx) { AppLogger.Warn("清理未写完的诊断包文件失败: " + delEx.Message); }
                }
                AppLogger.Error("导出诊断包失败", ex);
                try
                {
                    var failDlg = new ContentDialog
                    {
                        Title = "导出诊断包失败",
                        Content = new TextBlock
                        {
                            Text = "没能保存诊断包：" + BriefErrorText(ex)
                                + "\n\n请确认保存位置可写、磁盘空间充足；若目标文件正被占用，请关闭后重试。未写完的文件已尝试清理。",
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                        },
                        CloseButtonText = "好的",
                        XamlRoot = this.XamlRoot,
                    };
                    await ALHPro.SafeDialog.ShowAsync(failDlg, "导出诊断包失败");
                }
                catch (Exception dialogEx)
                {
                    AppLogger.Warn("导出诊断包失败提示框未能显示: " + dialogEx.Message);
                }
            }
        }
        finally
        {
            _diagExporting = false;
            SidebarDiagnosticButton.IsEnabled = true;
            try { if (topExportBtn != null) topExportBtn.IsEnabled = true; } catch { }
            try { if (exportBtn != null) exportBtn.IsEnabled = true; } catch { }
        }
    }

    /// <summary>设置弹窗：常用项直达，高级选项与排查详情默认收起。</summary>
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var content = new StackPanel { Spacing = 10 };
        bool popupClosed = false;
        var deviceSummaryPanel = new StackPanel { Spacing = 0 };
        var reportText = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.85,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

        static TextBlock SectionTitle(string text) => new()
        {
            Text = text,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 2, 0, 0),
        };
        static TextBlock SmallHint(string text) => new()
        {
            Text = text,
            FontSize = 10,
            Opacity = 0.55,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        };
        static Border Divider() => new()
        {
            Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            Margin = new Microsoft.UI.Xaml.Thickness(0, 2, 0, 2),
        };

        void RenderDeviceSummary(bool checkingOverride = false)
        {
            try
            {
                deviceSummaryPanel.Children.Clear();
                var lines = BuildDeviceCheckLines(checkingOverride);
                foreach (var line in lines)
                    deviceSummaryPanel.Children.Add(CreateDeviceCheckRow(line));
            }
            catch
            {
                deviceSummaryPanel.Children.Clear();
                deviceSummaryPanel.Children.Add(CreateDeviceCheckRow(new AlhPro.Core.DeviceCheckLine(
                    "设备检查", "暂时无法读取检测结果，请点「重新检测」或导出诊断包发给作者。", AlhPro.Core.DeviceCheckTone.Neutral)));
            }
        }

        void RefreshTechnicalDetails()
        {
            try { reportText.Text = ComposeDeviceCheckTechnicalText(); }
            catch { reportText.Text = "尚无检测报告。点「重新检测」后查看，或导出诊断包发给作者。"; }
        }

        // ================= 顶部快捷入口：导出诊断包（复用下方同一套导出逻辑） =================
        var topExportBtn = new Button
        {
            Content = "导出诊断包",
            FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        ToolTipService.SetToolTip(topExportBtn, "把设备信息、日志与设置打包成 zip，方便发给作者排查问题");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(topExportBtn, "导出包含设备信息、日志与设置的诊断包 zip");
        content.Children.Add(topExportBtn);
        content.Children.Add(SmallHint("遇到问题可导出诊断包发给作者，方便快速定位。"));
        content.Children.Add(Divider());

        // ================= 常用：默认打开应用时界面 =================
        content.Children.Add(SectionTitle("默认打开应用时界面"));
        var pageCombo = new ComboBox { HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch };
        pageCombo.Items.Add(new ComboBoxItem { Content = "上次退出界面(默认)" });
        pageCombo.Items.Add(new ComboBoxItem { Content = "图片放大" });
        pageCombo.Items.Add(new ComboBoxItem { Content = "图片抠图" });
        pageCombo.Items.Add(new ComboBoxItem { Content = "视频处理" });
        pageCombo.Items.Add(new ComboBoxItem { Content = "音频处理" });
        // 【2026-09-23】「视频抠图」下拉项随功能整条下线删除。老设置里存着 4 的话,
        // LoadStartupPage 的 IsValidPage(0~3)会挡掉它 ⇒ 回落到"上次退出界面"(见那里的注释)。
        pageCombo.SelectedIndex = _startupPage + 1;   // 下拉索引 = 模式 + 1(-1→0,0→1,…)
        pageCombo.SelectionChanged += (_, _) =>
        {
            _startupPage = pageCombo.SelectedIndex - 1;   // 还原:0→-1(上次退出),1→0(图片),…
            SaveStartupPage(_startupPage);
            AppLogger.Info($"启动页面已设为:{_startupPage switch { -1 => "上次退出界面", 0 => "图片放大", 1 => "图片抠图", 2 => "视频处理", 3 => "音频处理", _ => "图片抠图" }}");
        };
        content.Children.Add(pageCombo);
        content.Children.Add(SmallHint("下次启动生效。"));

        // ================= 常用：处理完成后从列表移除（不删除源文件） =================
        var autoRemove = new CheckBox
        {
            Content = "处理完成后从列表移除（不会删除源文件）",
            IsChecked = AppSettings.AutoRemoveDone,
        };
        ToolTipService.SetToolTip(autoRemove,
            "开启后:处理完成的项目等 3 秒自动从列表移除(不删除原文件或已输出的文件);关闭则保留在列表。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(autoRemove,
            "只从列表移除，不会删除源文件；不影响已输出的文件");
        autoRemove.Checked += (_, _) => { AppSettings.AutoRemoveDone = true; AppSettings.Save(); AppLogger.Info("已开启「完成后从列表移除」(等 3 秒)"); };
        autoRemove.Unchecked += (_, _) => { AppSettings.AutoRemoveDone = false; AppSettings.Save(); AppLogger.Info("已关闭「完成后从列表移除」"); };
        content.Children.Add(autoRemove);

        var hidePro = new CheckBox
        {
            Content = "隐藏专业版功能",
            IsChecked = AppSettings.HideProFeatures,
        };
        ToolTipService.SetToolTip(hidePro, "隐藏各页的专业版专属模型和选项，保留当前免费设置。");
        hidePro.Click += (_, _) =>
        {
            AppSettings.HideProFeatures = hidePro.IsChecked == true;
            AppSettings.Save();
            _videoView?.RefreshProVisibility();
            _upView?.RefreshProVisibility();
            _cutView?.RefreshProVisibility();
            _audioView?.RefreshProVisibility();
        };
        content.Children.Add(hidePro);

        content.Children.Add(Divider());

        // ================= 常用：计算设备（显卡选择） =================
        content.Children.Add(SectionTitle("计算设备"));
        var gpuCombo = new ComboBox { HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch };
        var gpuNotice = new TextBlock
        {
            FontSize = 10,
            Opacity = 0.7,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
        };
        bool suppressGpuEvents = false;
        void ReloadGpuChoices(bool checking)
        {
            suppressGpuEvents = true;
            try
            {
                gpuCombo.Items.Clear();
                gpuNotice.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                gpuNotice.Text = "";
                if (checking)
                {
                    gpuCombo.Items.Add(new ComboBoxItem { Content = "检测中…" });
                    gpuCombo.SelectedIndex = 0;
                    gpuCombo.IsEnabled = false;
                    return;
                }
                var state = CaptureDeviceRecheckState();
                var (choices, recommendedId) = BuildGpuChoices();
                if (choices.Count == 0)
                {
                    gpuCombo.Items.Add(new ComboBoxItem { Content = DeviceComboEmptyText(state) });
                    gpuCombo.SelectedIndex = 0;
                    gpuCombo.IsEnabled = false;
                    return;
                }
                int currentId = AppSettings.GpuIndex;
                foreach (var choice in choices)
                {
                    string label = choice.Label;
                    if (choice.Id == recommendedId) label += "（推荐）";
                    gpuCombo.Items.Add(new ComboBoxItem { Content = label, Tag = new GpuChoiceItem(choice.Id, choice.Name, choice.Label) });
                }
                int sel = choices.FindIndex(c => c.Id == currentId);
                bool unmatched = sel < 0;
                if (unmatched)
                {
                    // 【审查 B7】当前编号不在实际设备表里:明确提示未匹配并选推荐卡,同时把设置同步成同一张卡,
                    // 避免"界面显示推荐卡、实际处理还按旧编号指向另一张卡"。
                    sel = choices.FindIndex(c => c.Id == recommendedId);
                    gpuNotice.Text = $"当前设置 GPU {currentId} 未匹配当前设备表，已改为推荐设备{(sel >= 0 ? "：" + choices[sel].Label : "")}";
                    gpuNotice.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                }
                if (sel < 0 && choices.Count > 0) sel = 0;
                if (sel >= 0)
                {
                    gpuCombo.SelectedIndex = sel;
                    if (unmatched)
                    {
                        var chosen = choices[sel];
                        AppSettings.GpuIndex = chosen.Id;
                        AppSettings.GpuName = chosen.Name ?? "";
                        try { AppSettings.Save(); } catch { }
                        AppLogger.Info($"计算设备设置未匹配当前设备表(旧编号 {currentId}),已同步为界面选择 GPU {chosen.Id}({chosen.Name ?? "未知名称"})");
                    }
                }
                gpuCombo.IsEnabled = true;
            }
            finally { suppressGpuEvents = false; }
        }
        gpuCombo.SelectionChanged += (_, _) =>
        {
            if (suppressGpuEvents) return;
            if (gpuCombo.SelectedItem is ComboBoxItem { Tag: GpuChoiceItem chosen })
            {
                AppSettings.GpuIndex = chosen.Id;
                // 名称必须与真实 id 对应；查不到真实卡名时留空，不把显示用合成标签写进设置。
                AppSettings.GpuName = chosen.Name ?? "";
                AppSettings.Save();
                AppLogger.Info($"计算设备已设为:{(string.IsNullOrWhiteSpace(chosen.Name) ? $"GPU {chosen.Id}" : chosen.Name)}");
                RenderDeviceSummary();
            }
        };
        content.Children.Add(gpuCombo);
        content.Children.Add(gpuNotice);
        content.Children.Add(SmallHint("图片放大、视频处理和音频处理优先用这张显卡；抠图与音频升采样固定用 CPU。"));

        content.Children.Add(new Border
        {
            Background = SafeBrush("AppPanel2Brush"),
            BorderBrush = SafeBrush("AppBorderBrush"),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(6),
            Padding = new Microsoft.UI.Xaml.Thickness(10, 8, 10, 8),
            Child = deviceSummaryPanel,
        });
        content.Children.Add(SmallHint("排查问题可导出诊断包(zip)，重新检测只查显卡与组件，不探测视频硬编码。"));

        var recheckBtn = new Button
        {
            Content = "重新检测显卡与组件",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(12, 4, 12, 4),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        ToolTipService.SetToolTip(recheckBtn,
            "只重新检查显卡加速与功能组件；不会重新探测视频硬件编码（视频硬编状态在首次导出视频时自动检测）。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(recheckBtn,
            "只重新检查显卡与组件，不重新探测视频硬件编码");
        void ApplyRecheckUiState()
        {
            var state = CaptureDeviceRecheckState();
            bool running = state.Running;
            try
            {
                recheckBtn.IsEnabled = !running;
                recheckBtn.Content = running ? "检测中（显卡与组件）…" : "重新检测显卡与组件";
                ReloadGpuChoices(running);
                RenderDeviceSummary(running);
                RefreshTechnicalDetails();
            }
            catch (Exception ex)
            {
                try { recheckBtn.IsEnabled = !running; } catch { }
                AppLogger.Warn("重新检测界面刷新失败: " + ex.Message);
            }
        }
        void OnHostRecheckStateChanged()
        {
            if (popupClosed) return;
            try { ApplyRecheckUiState(); }
            catch (Exception ex)
            {
                try { recheckBtn.IsEnabled = true; recheckBtn.Content = "重新检测显卡与组件"; } catch { }
                AppLogger.Warn("重新检测界面回调失败: " + ex.Message);
            }
        }
        Action hostRecheckListener = OnHostRecheckStateChanged;
        recheckBtn.Click += (_, _) =>
        {
            if (popupClosed) return;
            try
            {
                // 宿主启动/复用同一次复查；视图只按宿主状态渲染，完成/重算/保存不绑在弹窗上。
                StartDeviceRecheckHostFlow();
                ApplyRecheckUiState();
            }
            catch (Exception ex)
            {
                try
                {
                    recheckBtn.IsEnabled = true;
                    recheckBtn.Content = "重新检测显卡与组件";
                }
                catch { }
                AppLogger.Warn("重新检测显卡与组件启动失败: " + ex.Message);
            }
        };

        var exportBtn = new Button { Content = "导出诊断包(zip)", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6) };
        topExportBtn.Click += async (_, _) => await ExportDiagnosticPackageAsync(topExportBtn, exportBtn);
        exportBtn.Click += async (_, _) => await ExportDiagnosticPackageAsync(topExportBtn, exportBtn);

        var deviceActionRow = new StackPanel
        {
            Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
            Spacing = 8,
        };
        deviceActionRow.Children.Add(recheckBtn);
        deviceActionRow.Children.Add(exportBtn);
        content.Children.Add(deviceActionRow);

        // ================= 常用：视频编码（CPU 软编需用户主动开启） =================
        var allowCpuEncodeCheck = new CheckBox
        {
            Content = "无硬件编码器时允许 CPU 软编导出（较慢）",
            FontSize = 12,
            IsChecked = AppSettings.AllowCpuVideoEncode,
        };
        ToolTipService.SetToolTip(allowCpuEncodeCheck,
            "默认关闭(防误落 CPU 变慢)。若显卡无硬件编码器(如 GT 710 / GT 1030)或驱动不支持硬编，"
            + "开启后将改用 CPU(libx264/libx265)导出视频，耗时明显更长。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(allowCpuEncodeCheck,
            "默认关闭;开启后没有硬件编码器的电脑可用 CPU 软编导出视频(较慢)");
        allowCpuEncodeCheck.Checked += (_, _) =>
        {
            AppSettings.AllowCpuVideoEncode = true;
            AlhPro.Core.CpuFallbackPolicy.SetCpuFallbackAllowed(true);
            AppSettings.Save();
            AppLogger.Info("已开启「无硬件编码器时允许 CPU 软编导出（较慢）」(无可用硬编时回退 libx264/libx265)");
            RenderDeviceSummary();
        };
        allowCpuEncodeCheck.Unchecked += (_, _) =>
        {
            AppSettings.AllowCpuVideoEncode = false;
            AlhPro.Core.CpuFallbackPolicy.SetCpuFallbackAllowed(false);
            AppSettings.Save();
            AppLogger.Info("已关闭「无硬件编码器时允许 CPU 软编导出（较慢）」(恢复视频不落 CPU 默认策略)");
            RenderDeviceSummary();
        };
        content.Children.Add(allowCpuEncodeCheck);
        content.Children.Add(SmallHint("默认关闭（防误落 CPU 变慢）。没有硬件编码器时，开启后会用 CPU 导出视频，耗时明显更长。"));

        content.Children.Add(Divider());

        // ================= 常用：临时文件位置（处理缓存） =================
        content.Children.Add(SectionTitle("临时文件位置（处理缓存）"));
        content.Children.Add(SmallHint("任务完成自动清理，启动也会清理残留（只清理本软件临时文件）。"));

        var tmpRadios = new RadioButtons
        {
            Items =
            {
                new RadioButton { Content = "自动（推荐，选剩余空间最大的盘）" },
                new RadioButton { Content = "指定位置" },
            },
        };
        var tmpPathText = new TextBlock { FontSize = 10, Opacity = 0.55, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap };
        var tmpPickBtn = new Button { Content = "浏览...", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6) };
        var tmpCleanBtn = new Button { Content = "立即清理残留", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6) };

        void RefreshTmpUi()
        {
            bool custom = !string.IsNullOrWhiteSpace(AppSettings.TempDir);
            tmpRadios.SelectedIndex = custom ? 1 : 0;
            tmpPathText.Text = "当前使用:" + (custom ? AppSettings.TempDir : "自动 · " + EngineService.TempRoot);
            // 【需求】「浏览...」只在选中「指定位置」时显示;自动时隐藏,避免误点
            tmpPickBtn.Visibility = tmpRadios.SelectedIndex == 1 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        }
        RefreshTmpUi();
        tmpRadios.SelectionChanged += (_, _) =>
        {
            // 选「自动」= 清掉自定义(选「指定位置」由「浏览...」填路径)
            tmpPickBtn.Visibility = tmpRadios.SelectedIndex == 1 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            if (tmpRadios.SelectedIndex == 0 && !string.IsNullOrWhiteSpace(AppSettings.TempDir))
            {
                AppSettings.TempDir = "";
                AppSettings.Save();
                RefreshTmpUi();
                AppLogger.Info("临时文件目录已恢复自动(剩余空间最大的盘)");
            }
        };
        // 【2026-10-17】自定义临时目录的准入:只允许**空目录**或**软件自己的目录**(里面有标记文件)。
        // 为什么:挑了别的目录,它就成了本软件的临时根 —— 启动清理与「立即清理残留」会去扫它,而免费版与
        // ALH Pro Max 认同一个临时根(见 AlhPro.Core.TempCleanup 里 2026-10-15 那次跨版本删活目录的事故),
        // 把用户的普通文件夹当临时根,就可能删掉他的东西。判据本体在 Core 里(纯函数,可单测)。
        static (AlhPro.Core.CustomTempRoot.Verdict Verdict, string Full, string Suggested) InspectTempDir(string dir)
        {
            string full = dir.TrimEnd('\\', '/');
            try { full = System.IO.Path.GetFullPath(full).TrimEnd('\\', '/'); } catch { }
            bool exists = System.IO.Directory.Exists(full);
            string? root = null;
            try { root = System.IO.Path.GetPathRoot(full)?.TrimEnd('\\', '/'); } catch { }
            bool isDriveRoot = !string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
            bool hasMarker = false, isEmpty = false;
            if (exists && !isDriveRoot)
            {
                try { hasMarker = System.IO.File.Exists(System.IO.Path.Combine(full, AlhPro.Core.CustomTempRoot.MarkerFileName)); } catch { }
                if (!hasMarker)
                {
                    // 数不出来(权限/占用)⇒ 当"非空"看:宁可拒绝,也别把别人的目录当临时根
                    try { isEmpty = !System.IO.Directory.EnumerateFileSystemEntries(full).Any(); } catch { isEmpty = false; }
                }
            }
            return (AlhPro.Core.CustomTempRoot.Check(exists, isDriveRoot, isEmpty, hasMarker),
                    full, System.IO.Path.Combine(full, AlhPro.Core.CustomTempRoot.SuggestedSubDirName));
        }
        // 认下这个目录当临时根:顺手写一个标记文件(下次再挑它、或另一个版本来扫,就知道这是本软件的目录)
        static void AcceptTempDir(string dir)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                var marker = System.IO.Path.Combine(dir, AlhPro.Core.CustomTempRoot.MarkerFileName);
                if (!System.IO.File.Exists(marker))
                    System.IO.File.WriteAllText(marker, AlhPro.Core.CustomTempRoot.MarkerContent, new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex) { AppLogger.Warn($"⚠ 临时目录标记文件没写成(不影响使用):{ex.Message}"); }
            AppSettings.TempDir = dir;
            AppSettings.Save();
        }
        // 不能当临时根时,把原因告诉用户 —— 不要默默保持原设置,不然他以为软件没反应
        async Task RejectTempDirAsync(AlhPro.Core.CustomTempRoot.Verdict v)
        {
            var dlg = new ContentDialog
            {
                Title = "这个位置不能当临时目录",
                Content = new TextBlock
                {
                    Text = AlhPro.Core.CustomTempRoot.Describe(v) + "\n\n临时文件位置没有改动。",
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                },
                CloseButtonText = "好的",
                XamlRoot = this.XamlRoot,
            };
            await ALHPro.SafeDialog.ShowAsync(dlg, "临时目录选择");
        }
        tmpPickBtn.Click += async (_, _) =>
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
                    RefreshTmpUi();
                    AppLogger.Info($"临时文件目录已设为: {full}");
                    return;
                }
                if (verdict == AlhPro.Core.CustomTempRoot.Verdict.NotEmpty)
                {
                    // 里头有别的文件 ⇒ 给一条出路:在它里面新建专用子目录(直接拒绝等于不让他用这块盘)
                    var dlg = new ContentDialog
                    {
                        Title = "这个文件夹不是空的",
                        Content = new TextBlock
                        {
                            Text = "临时文件会直接写在这里、清理残留时也会扫这里,所以只能选空文件夹。\n\n"
                                 + "要在这里新建一个专用子文件夹来用吗?\n" + suggested,
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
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
                    try { System.IO.Directory.CreateDirectory(suggested); } catch { }
                    var (v2, full2, _) = InspectTempDir(suggested);
                    if (v2 == AlhPro.Core.CustomTempRoot.Verdict.Ok)
                    {
                        AcceptTempDir(full2);
                        RefreshTmpUi();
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
        };
        (int dirs, int files, long bytes, bool skipped) RunCleanupOffUi()
        {
            var (dirs, files, bytes, skipped) = App.CleanupTempDirs();
            return (dirs, files, bytes, skipped);
        }
        tmpCleanBtn.Click += async (_, _) =>
        {
            if (!tmpCleanBtn.IsEnabled) return;   // 防重入:清理进行中再点无效
            tmpCleanBtn.IsEnabled = false;
            tmpCleanBtn.Content = "正在清理…";
            try
            {
                // 【审查 B9】临时目录枚举/删除可能耗时很久:放线程池执行,别在 UI 线程同步卡死;
                // 未加 ConfigureAwait(false),await 后自动回到 UI 线程再弹结果框。
                var (dirs, files, bytes, skipped) = await Task.Run(RunCleanupOffUi);
                // 【2026-10-15】有目录因为"最近还在写"被留下时必须说清:不然用户只看到"清了 0 个、盘没变小"。
                // 【2026-10-17】文件级同判据(imgup_*.raw / 预览帧)也一样,一起报出来。
                string liveNote = (App.LastKeptLiveDirs > 0 || App.LastKeptLiveFiles > 0)
                    ? $"\n另外 {App.LastKeptLiveDirs} 个临时目录、{App.LastKeptLiveFiles} 个临时文件最近还在写,这次没清 —— 它们可能是另一个窗口或 ALH Pro Max 正在跑的任务"
                      + "(两个产品共用同一个临时根;静置 4 小时后会自动当残留清掉)。"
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
                            ? "当前有任务正在处理,已跳过这次清理。\n临时帧/临时目录正在被任务使用,删掉会让这一单白跑(以前关窗时删正在用的目录,任务就会报一句「找不到路径」)。\n任务结束后再点一次「立即清理」即可。"
                            : $"已清理:目录 {dirs} 个 · 文件 {files} 个,释放 {bytes / 1048576.0:0.#} MB\n当前临时位置:{(string.IsNullOrWhiteSpace(AppSettings.TempDir) ? "自动" : AppSettings.TempDir)}" + liveNote,
                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    },
                    CloseButtonText = "好的",
                    XamlRoot = this.XamlRoot,
                };
                // 【2026-10-16】走串行闸门:这个结果框常常在「设置」弹窗还开着的时候弹出来。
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
                            Text = "清理临时文件残留时出错：" + BriefErrorText(ex) + "\n\n未删除的文件没有被强制处理，可稍后重试。",
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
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
                try { tmpCleanBtn.IsEnabled = true; tmpCleanBtn.Content = "立即清理残留"; } catch { }
            }
        };

        content.Children.Add(tmpRadios);
        content.Children.Add(tmpPathText);
        var tmpBtnRow = new StackPanel
        {
            Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
            Spacing = 8,
        };
        tmpBtnRow.Children.Add(tmpPickBtn);
        tmpBtnRow.Children.Add(tmpCleanBtn);
        content.Children.Add(tmpBtnRow);

        content.Children.Add(Divider());

        // ================= 常用：广告与更新提示（仅影响显示） =================
        var hideAdsThisRun = new CheckBox
        {
            Content = "本次运行不显示广告",
            IsChecked = AdIsHiddenNow,   // 默认 false(不在隐藏期)= 不勾选 = 广告显示
        };
        ToolTipService.SetToolTip(hideAdsThisRun,
            "只在本次运行生效，重启后自动恢复显示；不影响任何功能。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(hideAdsThisRun,
            "只在本次运行生效,重启后恢复;不影响任何功能");
        hideAdsThisRun.Checked += (_, _) =>
        {
            _adHiddenUntil = DateTime.MaxValue;   // 本次运行不再显示(只写内存,重启自动恢复)
            StopAdActivity();
            AppLogger.Info("本次运行已隐藏广告(设置里勾选「本次运行不显示广告」)");
            RenderAds();
        };
        hideAdsThisRun.Unchecked += (_, _) =>
        {
            _adHiddenUntil = DateTime.MinValue;   // 本次运行恢复显示
            AppLogger.Info("本次运行恢复显示广告(取消勾选「本次运行不显示广告」)");
            StartAdActivity();
            RenderAds();
        };
        content.Children.Add(hideAdsThisRun);

        var hideUpd = new CheckBox
        {
            Content = "不再提示更新",
            IsChecked = AppSettings.HideUpdatePopup,
        };
        ToolTipService.SetToolTip(hideUpd,
            "勾选后不再显示「发现新版本」提示条；手动检查更新仍可用，取消勾选可恢复提醒。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(hideUpd,
            "勾选后不再弹出更新横幅;随时可在设置里取消");
        hideUpd.Checked += (_, _) =>
        {
            AppSettings.HideUpdatePopup = true;
            AppSettings.PendingUpdateTag = "";
            AppSettings.Save();
            try { UpdateBar.Visibility = Visibility.Collapsed; } catch { }
            AppLogger.Info("已开启「不再提示更新」(更新提示条立即隐藏且不再显示)");
        };
        hideUpd.Unchecked += (_, _) => { AppSettings.HideUpdatePopup = false; AppSettings.Save(); AppLogger.Info("已关闭「不再提示更新」(恢复更新提示条提醒)"); };
        content.Children.Add(hideUpd);

        content.Children.Add(Divider());

        // ================= 高级选项（默认收起）：安全渲染 / 降温 / 日志保留 =================
        var advancedPanel = new StackPanel { Spacing = 10, Visibility = Microsoft.UI.Xaml.Visibility.Collapsed };
        var advancedToggle = new Button
        {
            Content = "▸ 高级选项（一般不用改）",
            FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 5, 10, 5),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(advancedToggle, "展开或收起高级选项");
        advancedToggle.Click += (_, _) =>
        {
            bool open = advancedPanel.Visibility != Microsoft.UI.Xaml.Visibility.Visible;
            advancedPanel.Visibility = open ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            advancedToggle.Content = open ? "▾ 收起高级选项" : "▸ 高级选项（一般不用改）";
        };
        content.Children.Add(advancedToggle);
        content.Children.Add(advancedPanel);

        advancedPanel.Children.Add(SectionTitle("安全渲染"));
        advancedPanel.Children.Add(SmallHint("默认「自动」会按本机配置保护显存、内存和系统流畅；需要时再手动设置上限或开启降温。"));

        // 模式:先把选项填好，再按真实已保存值选中；打开设置时不改写用户偏好。
        var modeRadios = new RadioButtons();
        modeRadios.Items.Add(new RadioButton { Content = "自动" });
        modeRadios.Items.Add(new RadioButton { Content = "手动设置上限" });
        modeRadios.SelectedIndex = SafeRender.Mode == 1 ? 1 : 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(modeRadios, "安全渲染模式");
        advancedPanel.Children.Add(modeRadios);

        // 手动面板:选中「手动设置上限」时显示
        var manualPanel = new StackPanel { Spacing = 6, Visibility = SafeRender.Mode == 1 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed };

        // 显存上限
        manualPanel.Children.Add(new TextBlock
        {
            Text = "显存上限(AI 最多用多少显存，GB)",
            FontSize = 11, Opacity = 0.8,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        var vramRow = new Grid { ColumnSpacing = 8 };
        vramRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        vramRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        vramRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var vramSlider = new Slider
        {
            Minimum = 1,
            Maximum = Math.Min(24, Math.Max(2, (int)Math.Round(SafeRender.TotalVramGB))),
            Value = SafeRender.VramCapGB > 0
                ? Math.Clamp(SafeRender.VramCapGB, 1, Math.Min(24, (int)Math.Round(SafeRender.TotalVramGB)))
                : Math.Min(8, (int)Math.Round(SafeRender.TotalVramGB)),
            StepFrequency = 1,
            TickFrequency = 1,
            IsThumbToolTipEnabled = true,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(vramSlider, "显存上限");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(vramSlider, "限制 AI 最多使用的显存;调低更稳但更慢,调高更快但大图更容易卡顿");
        var vramVal = new TextBlock
        {
            MinWidth = 42,
            HorizontalTextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
            FontSize = 11,
        };
        var vramReset = new Button
        {
            Content = "重置", FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4),
            MinWidth = 52, MinHeight = 28,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(vramReset, "恢复为设备最优值");
        Grid.SetColumn(vramSlider, 0);
        Grid.SetColumn(vramVal, 1);
        Grid.SetColumn(vramReset, 2);
        vramRow.Children.Add(vramSlider);
        vramRow.Children.Add(vramVal);
        vramRow.Children.Add(vramReset);
        manualPanel.Children.Add(vramRow);

        // 内存上限
        manualPanel.Children.Add(new TextBlock
        {
            Text = "内存上限(处理时最多用多少内存，GB)",
            FontSize = 11, Opacity = 0.8,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        var ramRow = new Grid { ColumnSpacing = 8 };
        ramRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ramRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ramRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var ramSlider = new Slider
        {
            Minimum = 2,
            Maximum = Math.Min(64, Math.Max(4, (int)Math.Round(SafeRender.TotalRamGB))),
            Value = SafeRender.RamCapGB > 0
                ? Math.Clamp(SafeRender.RamCapGB, 2, Math.Min(64, (int)Math.Round(SafeRender.TotalRamGB)))
                : Math.Min(16, (int)Math.Round(SafeRender.TotalRamGB)),
            StepFrequency = 1,
            TickFrequency = 1,
            IsThumbToolTipEnabled = true,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ramSlider, "内存上限");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ramSlider, "限制处理时最多使用的内存;调低更稳,调高更适合大图/长视频");
        var ramVal = new TextBlock
        {
            MinWidth = 42,
            HorizontalTextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
            FontSize = 11,
        };
        var ramReset = new Button
        {
            Content = "重置", FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4),
            MinWidth = 52, MinHeight = 28,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(ramReset, "恢复为设备最优值");
        Grid.SetColumn(ramSlider, 0);
        Grid.SetColumn(ramVal, 1);
        Grid.SetColumn(ramReset, 2);
        ramRow.Children.Add(ramSlider);
        ramRow.Children.Add(ramVal);
        ramRow.Children.Add(ramReset);
        manualPanel.Children.Add(ramRow);

        // 引擎线程量
        manualPanel.Children.Add(new TextBlock
        {
            Text = "引擎线程量(单个任务用多少 CPU 线程)",
            FontSize = 11, Opacity = 0.8,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        var cpuRadios = new RadioButtons();
        cpuRadios.Items.Add(new RadioButton { Content = "低" });
        cpuRadios.Items.Add(new RadioButton { Content = "中" });
        cpuRadios.Items.Add(new RadioButton { Content = "高" });
        cpuRadios.SelectedIndex = SafeRender.CpuLevel > 0 ? Math.Clamp(SafeRender.CpuLevel - 1, 0, 2) : 1;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cpuRadios, "引擎线程量");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(cpuRadios, "单个任务用多少 CPU 线程:高=更快但更占 CPU,低=更省 CPU 但更慢");
        manualPanel.Children.Add(cpuRadios);

        // 总 CPU 上限(随手动模式显示；始终保留总占用保护)
        var cpuCapRow = new Grid { ColumnSpacing = 8 };
        cpuCapRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cpuCapRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cpuCapRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cpuCapRow.Children.Add(new TextBlock
        {
            Text = "总 CPU 上限", FontSize = 11, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        });
        var cpuCapSlider = new Slider
        {
            Minimum = 50, Maximum = 95, StepFrequency = 1, Value = Math.Clamp(SafeRender.CpuCapPct, 50, 95), FontSize = 11,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(cpuCapSlider, "处理任务的总 CPU 上限(50%~95%):给系统/前台留余量。自动模式固定 85%,切到手动模式才能拖动。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cpuCapSlider, "总 CPU 上限");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(cpuCapSlider, "总占用越低电脑越流畅,处理也越慢");
        var cpuCapVal = new TextBlock
        {
            Text = $"{SafeRender.GetEffectiveCpuCapPct():0}%", MinWidth = 40, FontSize = 11,
            HorizontalTextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        Grid.SetColumn(cpuCapSlider, 1);
        Grid.SetColumn(cpuCapVal, 2);
        cpuCapRow.Children.Add(cpuCapSlider);
        cpuCapRow.Children.Add(cpuCapVal);
        manualPanel.Children.Add(cpuCapRow);
        advancedPanel.Children.Add(manualPanel);

        // 系统流畅优先
        var lowPriCheck = new CheckBox
        {
            Content = "系统流畅优先（建议开启）",
            FontSize = 12,
            IsChecked = SafeRender.LowPriorityEnabled,
        };
        ToolTipService.SetToolTip(lowPriCheck,
            "处理时降低计算进程的优先级,并预留 1~2 个 CPU 核心给系统:满载时浏览器等前台软件也不卡,代价是处理速度略慢。");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(lowPriCheck,
            "建议开启:电脑更流畅,处理稍慢");
        lowPriCheck.Checked += (_, _) => { SafeRender.LowPriorityEnabled = true; SafeRender.Save(); };
        lowPriCheck.Unchecked += (_, _) => { SafeRender.LowPriorityEnabled = false; SafeRender.Save(); };
        advancedPanel.Children.Add(lowPriCheck);

        // 降温休息开关 + 间隔/时长
        var restCheck = new CheckBox
        {
            Content = "长时间处理时自动休息降温（可选）",
            FontSize = 12,
            IsChecked = SafeRender.RestEnabled,
        };
        ToolTipService.SetToolTip(restCheck,
            "连续处理到设定时长后暂停一会儿让显卡降温,休息时窗口底部会出现「跳过休息」;不长时间连续处理可以不开");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(restCheck,
            "长时间批量处理时开,能降低过热风险;代价是总耗时变长");
        advancedPanel.Children.Add(restCheck);

        var restRow = new Grid { ColumnSpacing = 8 };
        restRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        restRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        restRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        restRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        restRow.Children.Add(new TextBlock { Text = "连续处理", FontSize = 12, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center });
        var restIntervalCombo = new ComboBox { FontSize = 12 };
        restIntervalCombo.Items.Add(new ComboBoxItem { Content = "30 分钟", Tag = 30.0 });
        restIntervalCombo.Items.Add(new ComboBoxItem { Content = "1 小时", Tag = 60.0 });
        restIntervalCombo.SelectedIndex = SafeRender.RestIntervalMin >= 45 ? 1 : 0;
        restIntervalCombo.SelectionChanged += (_, _) =>
        {
            if (restIntervalCombo.SelectedItem is ComboBoxItem ci && ci.Tag is double m)
            {
                SafeRender.RestIntervalMin = m;
                SafeRender.Save();
            }
        };
        Grid.SetColumn(restIntervalCombo, 1);
        restRow.Children.Add(restIntervalCombo);
        var restDurLabel = new TextBlock { Text = "每次休息", FontSize = 12, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        Grid.SetColumn(restDurLabel, 2);
        restRow.Children.Add(restDurLabel);
        var restDurationCombo = new ComboBox { FontSize = 12 };
        foreach (var m in new[] { 10, 15, 30 })
            restDurationCombo.Items.Add(new ComboBoxItem { Content = $"{m} 分钟", Tag = m });
        restDurationCombo.SelectedIndex = SafeRender.RestDurationMin switch { 10 => 0, 30 => 2, _ => 1 };
        restDurationCombo.SelectionChanged += (_, _) =>
        {
            if (restDurationCombo.SelectedItem is ComboBoxItem ci && ci.Tag is int m)
            {
                SafeRender.RestDurationMin = m;
                SafeRender.Save();
            }
        };
        Grid.SetColumn(restDurationCombo, 3);
        restRow.Children.Add(restDurationCombo);
        advancedPanel.Children.Add(restRow);

        // 温度墙开关
        var tempCheck = new CheckBox
        {
            Content = "显卡过热时自动暂停降温（超过 85°C 暂停 10 分钟）",
            FontSize = 12,
            IsChecked = SafeRender.TempWallEnabled,
        };
        bool hasNvidia = GpuInfo.GetAdapterNames().Any(n => n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        tempCheck.IsEnabled = hasNvidia;
        tempCheck.Opacity = hasNvidia ? 1.0 : 0.5;
        ToolTipService.SetToolTip(tempCheck, hasNvidia
            ? "N 卡温度超过 85°C 自动暂停 10 分钟,降到 70°C 提前恢复继续"
            : "未检测到 NVIDIA 显卡:本机读不到 GPU 温度,此功能不可用(AMD/Intel 显卡暂不支持温度读取)");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(tempCheck,
            "N 卡长时间满载时开,可避免过热降频;休息会让总耗时变长");
        advancedPanel.Children.Add(tempCheck);

        void RefreshCpuCap()
        {
            bool manual = modeRadios.SelectedIndex == 1;
            cpuCapSlider.IsEnabled = manual;
            cpuCapSlider.Opacity = manual ? 1.0 : 0.5;
            cpuCapVal.Text = $"{SafeRender.GetEffectiveCpuCapPct():0}%";
        }
        void SyncSafeRenderUi()
        {
            bool manual = modeRadios.SelectedIndex == 1;
            manualPanel.Visibility = manual ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            vramVal.Text = $"{vramSlider.Value:0} GB";
            ramVal.Text = $"{ramSlider.Value:0} GB";
            bool restOn = restCheck.IsChecked == true;
            restRow.Visibility = restOn ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            restIntervalCombo.IsEnabled = restOn;
            restDurationCombo.IsEnabled = restOn;
            restIntervalCombo.Opacity = restOn ? 1.0 : 0.5;
            restDurationCombo.Opacity = restOn ? 1.0 : 0.5;
            RefreshCpuCap();
        }
        // 【审查 B1】滑杆拖动期间只在内存更新界面,停手 450ms 后再写盘;弹窗关闭时强制收尾保存。
        Microsoft.UI.Dispatching.DispatcherQueueTimer? safeRenderSaveTimer = null;
        bool safeRenderSavePending = false;
        void SaveSafeRenderNow()
        {
            safeRenderSavePending = false;
            try { safeRenderSaveTimer?.Stop(); } catch { }
            SafeRender.Save();
            AppLogger.Info($"安全渲染设置已保存:模式={(SafeRender.Mode == 0 ? "自动" : "自定义")}," +
                $"显存上限 {SafeRender.EffectiveVramGB:0.#} GB,内存上限 {SafeRender.EffectiveRamGB:0.#} GB," +
                $"CPU {SafeRender.EffectiveCpuLevel},休息={(SafeRender.RestEnabled ? $"{SafeRender.RestIntervalMin:0}分钟/{SafeRender.RestDurationMin}分钟" : "关")}," +
                $"温度墙={(SafeRender.TempWallEnabled ? "开" : "关")},后台流畅优先={(SafeRender.LowPriorityEnabled ? "开" : "关")}");
        }
        void ScheduleSafeRenderSave()
        {
            safeRenderSavePending = true;
            try
            {
                if (safeRenderSaveTimer is null)
                {
                    safeRenderSaveTimer = DispatcherQueue.CreateTimer();
                    safeRenderSaveTimer.Interval = TimeSpan.FromMilliseconds(450);
                    safeRenderSaveTimer.IsRepeating = false;
                    safeRenderSaveTimer.Tick += (_, _) =>
                    {
                        if (!safeRenderSavePending) return;
                        try { SaveSafeRenderNow(); }
                        catch (Exception ex) { AppLogger.Warn("安全渲染设置延迟保存失败: " + ex.Message); }
                    };
                }
                safeRenderSaveTimer.Stop();
                safeRenderSaveTimer.Start();
            }
            catch
            {
                // 定时器创建失败(极少见)时退回立即保存,保证设置不丢。
                try { SaveSafeRenderNow(); } catch { }
            }
        }
        void FlushSafeRenderSave()
        {
            if (!safeRenderSavePending) return;
            try { SaveSafeRenderNow(); }
            catch (Exception ex) { AppLogger.Warn("安全渲染设置收尾保存失败: " + ex.Message); }
        }
        void ApplySafeRender(bool debounceSave = false)
        {
            SafeRender.Mode = modeRadios.SelectedIndex == 1 ? 1 : 0;
            SafeRender.RestEnabled = restCheck.IsChecked == true;
            SafeRender.TempWallEnabled = tempCheck.IsChecked == true;
            if (SafeRender.Mode == 1)
            {
                SafeRender.VramCapGB = (int)Math.Round(vramSlider.Value);
                SafeRender.RamCapGB = (int)Math.Round(ramSlider.Value);
                SafeRender.CpuLevel = Math.Clamp(cpuRadios.SelectedIndex + 1, 1, 3);
            }
            else
            {
                SafeRender.CpuLevel = 0;   // 自动:按本机重新推荐
            }
            SyncSafeRenderUi();
            if (debounceSave) ScheduleSafeRenderSave();
            else SaveSafeRenderNow();
        }
        modeRadios.SelectionChanged += (_, _) => ApplySafeRender();
        vramReset.Click += (_, _) => { vramSlider.Value = (int)Math.Round(SafeRender.TotalVramGB * 0.75); ApplySafeRender(); };
        ramReset.Click += (_, _) => { ramSlider.Value = (int)Math.Round(SafeRender.TotalRamGB * 0.75); ApplySafeRender(); };
        vramSlider.ValueChanged += (_, _) => { if (SafeRender.Mode == 1) ApplySafeRender(debounceSave: true); };
        ramSlider.ValueChanged += (_, _) => { if (SafeRender.Mode == 1) ApplySafeRender(debounceSave: true); };
        cpuRadios.SelectionChanged += (_, _) => { if (SafeRender.Mode == 1) ApplySafeRender(); };
        cpuCapSlider.ValueChanged += (_, _) =>
        {
            SafeRender.CpuCapPct = Math.Clamp(cpuCapSlider.Value, 50, 95);
            ScheduleSafeRenderSave();
            cpuCapVal.Text = $"{SafeRender.GetEffectiveCpuCapPct():0}%";
        };
        restCheck.Checked += (_, _) => ApplySafeRender();
        restCheck.Unchecked += (_, _) => ApplySafeRender();
        tempCheck.Checked += (_, _) => ApplySafeRender();
        tempCheck.Unchecked += (_, _) => ApplySafeRender();
        SyncSafeRenderUi();   // 只同步界面显示；不在打开设置时写盘或改写用户偏好

        advancedPanel.Children.Add(Divider());
        advancedPanel.Children.Add(SectionTitle("日志保留"));
        var timeClean = new CheckBox
        {
            Content = "按时间清理(只保留最近 N 天)",
            FontSize = 12,
            IsChecked = AppLogger.CleanByTime,
        };
        var daysCombo = new ComboBox { MinWidth = 90 };
        daysCombo.Items.Add(new ComboBoxItem { Content = "7 天" });
        daysCombo.Items.Add(new ComboBoxItem { Content = "14 天" });
        daysCombo.Items.Add(new ComboBoxItem { Content = "30 天" });
        daysCombo.SelectedIndex = AppLogger.KeepDays >= 30 ? 2 : (AppLogger.KeepDays >= 14 ? 1 : 0);
        var timeRow = new StackPanel
        {
            Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        timeRow.Children.Add(timeClean);
        timeRow.Children.Add(daysCombo);
        advancedPanel.Children.Add(timeRow);

        var sizeClean = new CheckBox
        {
            Content = "按大小清理(超过则只留最新)",
            FontSize = 12,
            IsChecked = AppLogger.CleanBySize,
        };
        var mbCombo = new ComboBox { MinWidth = 90 };
        mbCombo.Items.Add(new ComboBoxItem { Content = "5 MB" });
        mbCombo.Items.Add(new ComboBoxItem { Content = "10 MB" });
        mbCombo.Items.Add(new ComboBoxItem { Content = "20 MB" });
        mbCombo.SelectedIndex = AppLogger.MaxSizeMb >= 20 ? 2 : (AppLogger.MaxSizeMb >= 10 ? 1 : 0);
        var sizeRow = new StackPanel
        {
            Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        sizeRow.Children.Add(sizeClean);
        sizeRow.Children.Add(mbCombo);
        advancedPanel.Children.Add(sizeRow);

        void ApplyAndSaveLogRetention()
        {
            AppLogger.CleanByTime = timeClean.IsChecked == true;
            AppLogger.CleanBySize = sizeClean.IsChecked == true;
            AppLogger.KeepDays = daysCombo.SelectedIndex == 2 ? 30 : (daysCombo.SelectedIndex == 1 ? 14 : 7);
            AppLogger.MaxSizeMb = mbCombo.SelectedIndex == 2 ? 20 : (mbCombo.SelectedIndex == 1 ? 10 : 5);
            AppLogger.SaveConfig();
        }
        timeClean.Checked += (_, _) => ApplyAndSaveLogRetention();
        timeClean.Unchecked += (_, _) => ApplyAndSaveLogRetention();
        sizeClean.Checked += (_, _) => ApplyAndSaveLogRetention();
        sizeClean.Unchecked += (_, _) => ApplyAndSaveLogRetention();
        daysCombo.SelectionChanged += (_, _) => ApplyAndSaveLogRetention();
        mbCombo.SelectionChanged += (_, _) => ApplyAndSaveLogRetention();

        var cleanNow = new Button
        {
            Content = "立即清理日志",
            FontSize = 12,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right,
            Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6),
        };
        cleanNow.Click += (_, _) =>
        {
            ApplyAndSaveLogRetention();
            AppLogger.Cleanup();
            AppLogger.Info("手动清理日志");
        };
        advancedPanel.Children.Add(cleanNow);
        advancedPanel.Children.Add(SmallHint("满足任一条清理条件即会清理旧日志；下次启动时自动清理。"));

        // ================= 排查：技术详情（默认收起，可复制） =================
        var techPanel = new StackPanel { Spacing = 8, Visibility = Microsoft.UI.Xaml.Visibility.Collapsed };
        var techToggle = new Button
        {
            Content = "▸ 查看技术详情（供排查问题）",
            FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 5, 10, 5),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(techToggle, "展开或收起技术详情");
        techToggle.Click += (_, _) =>
        {
            bool open = techPanel.Visibility != Microsoft.UI.Xaml.Visibility.Visible;
            techPanel.Visibility = open ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            techToggle.Content = open ? "▾ 收起技术详情" : "▸ 查看技术详情（供排查问题）";
        };
        content.Children.Add(techToggle);
        content.Children.Add(techPanel);

        techPanel.Children.Add(new TextBlock
        {
            Text = "以下为完整技术记录（可选中复制）；导出诊断包也会一并带上。",
            FontSize = 10, Opacity = 0.55,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });
        techPanel.Children.Add(new Border
        {
            Background = SafeBrush("AppPanel2Brush"),
            BorderBrush = SafeBrush("AppBorderBrush"),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(6),
            Padding = new Microsoft.UI.Xaml.Thickness(10, 8, 10, 8),
            Child = reportText,
        });

        var diagBtnRow = new StackPanel
        {
            Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
            Spacing = 8,
        };
        var openBtn = new Button { Content = "打开日志文件", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6) };
        openBtn.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppLogger.LogFile)
                { UseShellExecute = true });
            }
            catch { }
        };
        var openDirBtn = new Button { Content = "打开所在文件夹", FontSize = 12, Padding = new Microsoft.UI.Xaml.Thickness(12, 6, 12, 6) };
        openDirBtn.Click += (_, _) => AppLogger.OpenInExplorer();
        diagBtnRow.Children.Add(openBtn);
        diagBtnRow.Children.Add(openDirBtn);

        // 「打开引擎目录」:自检报告缺失项时,一键到 engines/ 目录查看/补充引擎与模型(自检可执行化)
        var openEngBtn = new Button
        {
            Content = "打开引擎目录",
            FontSize = 11,
            Padding = new Microsoft.UI.Xaml.Thickness(12, 4, 12, 4),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 0, 0),
        };
        openEngBtn.Click += (_, _) =>
        {
            try
            {
                var dir = System.IO.Path.Combine(System.AppContext.BaseDirectory, "engines");
                if (System.IO.Directory.Exists(dir))
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
                else
                    AppLogger.Warn("未找到引擎目录: " + dir);
            }
            catch { }
        };
        diagBtnRow.Children.Add(openEngBtn);
        techPanel.Children.Add(diagBtnRow);

        // 修复拖放按钮:本进程如果确实是高完整性(被 UAC 提权了),Windows 的 UIPI 会拦掉从资源管理器
        // 拖进来的文件 —— 这一步只能把本进程的令牌降到中完整性再重开,改不了别处(安装包已是 lowest)。
        // 只在提权时出现,普通用户看不到。
        if (DeElevate.IsElevated())
        {
            var fixDropBtn = new Button
            {
                Content = "修复拖放(以普通权限重启)",
                FontSize = 11,
                Padding = new Microsoft.UI.Xaml.Thickness(12, 4, 12, 4),
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
                Margin = new Microsoft.UI.Xaml.Thickness(0, 6, 0, 0),
            };
            fixDropBtn.Click += (_, _) =>
            {
                fixDropBtn.IsEnabled = false;
                fixDropBtn.Content = "正在重启…";
                if (DeElevate.TryRelaunchAsMediumIntegrity())
                {
                    Application.Current.Exit();
                    return;
                }
                fixDropBtn.IsEnabled = true;
                fixDropBtn.Content = "修复拖放(以普通权限重启)";
                reportText.Text = "这台电脑没能自动降到普通权限。拖放请改用页面上的「添加视频 / 添加图片」按钮,"
                    + "或在资源管理器里复制文件后到软件里按 Ctrl+V —— 处理功能不受影响。\n\n"
                    + ComposeDeviceCheckTechnicalText();
            };
            techPanel.Children.Add(fixDropBtn);
        }

        var sizeMb = AppLogger.CurrentSize / 1024.0 / 1024.0;
        techPanel.Children.Add(new TextBlock
        {
            Text = $"位置:{AppLogger.LogFile}\n当前大小:{sizeMb:0.0} MB",
            FontSize = 10, Opacity = 0.5, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        });

        // 初始刷新：只读当前状态（含接上宿主的在途复查），不做耗时探测、不写盘。
        // 监听在弹窗显示前注册；中途构建异常不会留下已注册却无弹窗可注销的监听。
        RegisterSettingsRecheckListener(hostRecheckListener);
        ApplyRecheckUiState();

        ShowCardPopup(content, "设置", 560, onClosed: () =>
        {
            popupClosed = true;
            FlushSafeRenderSave();   // 【审查 B1】关闭弹窗时把滑杆防抖队列里的最新设置落盘
            UnregisterSettingsRecheckListener(hostRecheckListener);
        });
    }

    /// <summary>左下角「赞助作者」→ 赞助卡片弹窗(赞助码图片 + 赞助平台链接)。</summary>
    private void CoffeeCard_Click(object sender, RoutedEventArgs e) => ShowCoffeeCard();

    /// <summary>处理完成(且全部成功)后按概率弹出"赞助作者"赞助提示。
    /// 参数(作者定案):35% 概率;点「赞助作者」并停留 ≥5 秒 → 24 小时不再弹;点「暂时不了」→ 2 小时不弹。
    /// 【冷却语义】`AppSettings.SponsorPromptTime` 存的是【到期时刻】,判据为 `Now &lt; 到期`。
    /// 历史 问题:原先存 `Now.AddHours(10)`(未来时刻)却用 `Now - 它 &lt; 10h` 判断,
    /// 于是从现在起要过 20 小时才解除冷却(前 10 小时差值恒为负、之后才真正计时)。</summary>
    private const double SponsorShowProbability = 0.35;   // 每次合格时机弹出的概率(35%)

    public async Task ShowSponsorPromptAsync()
    {
        try
        {
            // 冷却:未到到期时刻则完全不弹
            if (DateTime.Now < AppSettings.SponsorPromptTime) return;
            // 35% 概率(作者定案:感谢但尽量不打扰)
            if (new Random().NextDouble() >= SponsorShowProbability) return;
            await Task.Delay(300);   // 让完成弹窗关闭后画面稳定再显示
            SponsorOverlay.Visibility = Visibility.Visible;
        }
        catch { }
    }

    /// <summary>设置赞助提示冷却:写入【到期时刻】并落盘。</summary>
    private static void SetSponsorCooldown(double hours, string reason)
    {
        try
        {
            AppSettings.SponsorPromptTime = DateTime.Now.AddHours(hours);
            AppSettings.Save();
            AppLogger.Info($"赞助提示:{reason} → {hours:0.#} 小时内不再弹出");
        }
        catch { }
    }

    /// <summary>供图片/视频等视图在"处理完成"弹窗点确定后调用(35% 概率;
    /// 点赞助并停留 ≥5 秒 → 24 小时冷却;点「暂时不了」→ 2 小时冷却)。
    /// 注意:window.Content 是 Frame,MainPage 是 Navigate 进去的,必须经 Frame 取,否则拿不到。</summary>
    public static void MaybeShowSponsorPrompt()
    {
        try
        {
            if (App.MainWindow?.Content is Microsoft.UI.Xaml.Controls.Frame f && f.Content is MainPage mp)
                _ = mp.ShowSponsorPromptAsync();
        }
        catch { }
    }

    private void SponsorCoffee_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try { SponsorOverlay.Visibility = Visibility.Collapsed; } catch { }
        _coffeeCardOpenedAt = DateTime.Now;   // 记录打码界面打开时间(判断是否停留≥5秒)
        _coffeeViaSponsor = true;
        ShowCoffeeCard();
    }

    /// <summary>赞助页关闭:若从赞助提示进入 —— 停留 ≥5 秒(真的看了赞助码)→ 24 小时冷却;
    /// 停留不足 5 秒(点开就退)→ 2 小时冷却。两者都设冷却,避免"点开又立刻关掉"导致反复打扰;
    /// 从导航栏/左下角进入的赞助页不参与本逻辑(见 _coffeeViaSponsor 判定)。</summary>
    private void OnCoffeeCardClosed()
    {
        try
        {
            if (!_coffeeViaSponsor) return;   // 导航栏进入的赞助页不影响赞助提示
            _coffeeViaSponsor = false;
            double sec = (DateTime.Now - _coffeeCardOpenedAt).TotalSeconds;
            if (sec >= 5) SetSponsorCooldown(24, "已停留 ≥5 秒(认真看了赞助码)");
            else SetSponsorCooldown(2, "打开了赞助页但停留不足 5 秒");
        }
        catch { }
    }

    private void SponsorClose_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        // 点「暂时不了」= 2 小时内不再弹(作者定案)。
        // 原先这里什么都不设 → 下次处理完成马上又可能弹,过于打扰。
        try { SponsorOverlay.Visibility = Visibility.Collapsed; } catch { }
        SetSponsorCooldown(2, "用户选择「暂时不了」");
    }

    /// <summary>官方 Q 群号(2026-11-15 用户要求:原先的「ALH Pro 社区」爱发电社区改成 Q 群反馈)。
    /// 只有这一个号,别再写第二个;二维码图随包在 Assets\qrcode_qq.png。</summary>
    private const string QqGroupNumber = "767832870";

    /// <summary>左下角「官方Q群」→ 弹出群二维码 + 群号(可一键复制)。
    /// 【为什么不是直接开浏览器】QQ 群没有稳定的网页入群链接,给码给号最实用;
    /// 复制群号走剪贴板,用户粘到 QQ 搜索框即可。</summary>
    private async void Community_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var panel = new StackPanel { Spacing = 10, HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center };
            // 图上已经有群名与群号,这里不再重复一行标题 —— 2026-11-15 用户:「显示的不全…下面那个也太口水话」。
            panel.Children.Add(new Microsoft.UI.Xaml.Controls.Image
            {
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/qrcode_qq.png")),
                Width = 240,
                Height = 336,          // 图是 480×673,按宽度 240 等比缩放,不裁不拉伸
                Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            });
            panel.Children.Add(new TextBlock
            {
                Text = "群号 767832870 · 手机 QQ 扫码加入",
                FontSize = 12,
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                MaxWidth = 300,
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            });
            var dlg = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                Title = "官方Q群",
                Content = panel,
                PrimaryButtonText = "复制群号",
                CloseButtonText = "关闭",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            var (shown, r) = await ALHPro.SafeDialog.TryShowAsync(dlg, "官方Q群");
            if (shown && r == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(QqGroupNumber);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                try { Windows.ApplicationModel.DataTransfer.Clipboard.Flush(); } catch { }
                AppLogger.Info("已复制官方Q群号:" + QqGroupNumber);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("打开官方Q群信息失败", ex);
        }
    }

    /// <summary>官方网站。写死在这里是因为软件源码里本来没有官网域名(只有 GitHub 链接),
    /// 官网 = alhpro.cn(与 website/ 目录同一份站)。</summary>
    private const string WebsiteUrl = "https://alhpro.cn/";

    /// <summary>【审查 C7】打开前校验:仅允许绝对 http/https URL;拒绝 file:/javascript:/shell 等协议并记日志。</summary>
    private static bool TryNormalizeExternalUrl(string? rawUrl, out Uri uri, string source)
    {
        uri = null!;
        try
        {
            string trimmed = (rawUrl ?? "").Trim();
            if (trimmed.Length == 0) return false;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrWhiteSpace(parsed.Host))
            {
                string shown = trimmed.Length > 96 ? trimmed[..96] + "…" : trimmed;
                try { AppLogger.Warn($"已拒绝打开非 http/https 链接({source}):{shown}"); } catch { }
                return false;
            }
            uri = parsed;
            return true;
        }
        catch (Exception ex)
        {
            try { AppLogger.Warn($"链接校验失败({source}):{ex.Message}"); } catch { }
            return false;
        }
    }

    /// <summary>所有用户可见远程链接(广告/提示/官网/GitHub/网盘/问卷/更新)统一入口:先校验协议再交默认浏览器。</summary>
    private static bool TryOpenExternalUrl(string? rawUrl, string source)
    {
        if (!TryNormalizeExternalUrl(rawUrl, out var uri, source)) return false;
        try
        {
            // 官网仍传原常量字面量(既有 NavLogoWebsiteTests 契约把 ProcessStartInfo(WebsiteUrl) 计数为 1)。
            if (string.Equals(uri.AbsoluteUri, WebsiteUrl, StringComparison.Ordinal))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(WebsiteUrl) { UseShellExecute = true });
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            try { AppLogger.Warn($"打开外部链接失败({source}):{ex.Message}"); } catch { }
            return false;
        }
    }

    /// <summary>打开官方网站(用默认浏览器)。左上角整块与左下角「官方网站」按钮**共用这一处** ——
    /// 两个入口各写一份 <c>Process.Start</c> 迟早会漂移(改一处漏一处),所以真正干活只留这一个方法。</summary>
    private void OpenWebsite()
    {
        TryOpenExternalUrl(WebsiteUrl, "官网");
    }

    /// <summary>左上角「图标 + 软件名」整块 → 打开官方网站(用户 2026-09-16 要求)。</summary>
    private void NavLogo_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => OpenWebsite();

    /// <summary>左下角「官方网站」按钮 → 与左上角同一个去处(用户 2026-09-16 追加)。</summary>
    private void Website_Click(object sender, RoutedEventArgs e) => OpenWebsite();

    /// <summary>鼠标移到左上角整块 → 轻微提亮,提示「这里能点」。</summary>
    private void NavLogo_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        try { NavLogo.Opacity = 0.7; } catch { }
    }

    /// <summary>鼠标移开 → 恢复原样。</summary>
    private void NavLogo_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        try { NavLogo.Opacity = 1.0; } catch { }
    }

    private void ShowCoffeeCard()
    {
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = "赞助全凭自愿,只是想表达对作者的一份心意与鼓励,与软件本身无关;这并非交易,也没有任何回报承诺。谢谢你愿为这份心意停留。\n\n" +
                   "若你尚未满 18 岁,可在取得监护人同意后再考虑,感谢理解。",
            FontSize = 12, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, LineHeight = 19,
        });
        // 赞助码:把真实图片放到「发布版\assets\coffee_qr.png」即自动显示(无需改代码)。
        // 【审查 B4】仓库/发布版/专业版均无真实咖啡二维码资源 → 缺图时整块二维码区与扫码说明都不显示,
        // 绝不出现面向开发者的"放文件"占位文案;图片加载失败同样干净收起,只保留爱发电入口。
        var qrPath = Path.Combine(AppContext.BaseDirectory, "assets", "coffee_qr.png");
        if (File.Exists(qrPath))
        {
            try
            {
                var qr = new Image
                {
                    Width = 320, Height = 320,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
                    Source = new BitmapImage(new Uri(qrPath)),
                };
                var scanHint = new TextBlock
                {
                    Text = "用手机扫描上图即可",
                    FontSize = 10, Opacity = 0.55,
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
                };
                // 文件损坏/解码失败:和缺图一样干净隐藏二维码与说明,不留破图或占位语。
                if (qr.Source is BitmapImage qrBmp)
                {
                    qrBmp.ImageFailed += (_, _) =>
                    {
                        try { qr.Visibility = Visibility.Collapsed; scanHint.Visibility = Visibility.Collapsed; } catch { }
                    };
                }
                content.Children.Add(qr);
                content.Children.Add(scanHint);
            }
            catch { /* 二维码加载失败:不显示二维码区与扫码说明 */ }
        }
        // 赞助平台:爱发电主页(官方图标+文字,点击直达;始终保留)
        var ifdLink = new HyperlinkButton
        {
            NavigateUri = new Uri("https://www.ifdian.net/a/AlL666"),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
        };
        var ifdLogoPath = Path.Combine(AppContext.BaseDirectory, "assets", "ifdian_logo.png");
        object ifdIcon;
        if (File.Exists(ifdLogoPath))
            ifdIcon = new Image { Width = 16, Height = 16, Source = new BitmapImage(new Uri(ifdLogoPath)) };
        else
            ifdIcon = new FontIcon { Glyph = "\uE8C7", FontSize = 15 };   // 回退:爱心
        ifdLink.Content = new StackPanel
        {
            Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                (Microsoft.UI.Xaml.UIElement)ifdIcon,
                new TextBlock { Text = "爱发电主页", FontSize = 13, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center },
            },
        };
        content.Children.Add(ifdLink);
        ShowCardPopup(content, "赞助作者", 640, onClosed: OnCoffeeCardClosed);
    }

    /// <summary>居中圆角卡片弹窗(遮罩 + 标题 + 关闭按钮 + 可滚动内容)。</summary>
    private void ShowCardPopup(StackPanel content, string title, double width, Action? onClosed = null)
    {
        var popup = new Microsoft.UI.Xaml.Controls.Primitives.Popup { XamlRoot = this.XamlRoot };
        var overlay = new Grid
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(176, 5, 6, 8)),
        };
        // 遮罩随窗口尺寸变化自适应;卡片/滚动区高度跟随窗口,窗口过小时也能滚动看全
        Border? card = null;
        ScrollViewer? scroll = null;
        Action ResizeOverlay = () =>
        {
            var w = this.ActualWidth > 0 ? this.ActualWidth : this.XamlRoot.Size.Width;
            var h = this.ActualHeight > 0 ? this.ActualHeight : this.XamlRoot.Size.Height;
            overlay.Width = w;
            overlay.Height = h;
            if (card != null)
            {
                card.Width = Math.Min(width, Math.Max(280, w - 24));
                card.MaxHeight = Math.Max(200, h - 24);
            }
            if (scroll != null) scroll.MaxHeight = Math.Max(120, h - 104);
        };
        if (_logPopup?.IsOpen == true) _logPopup.IsOpen = false;
        // 用页面 SizeChanged 跟踪窗口尺寸变化(最大化/还原/全屏时能拿到更新后的尺寸,避免遮罩盖不满)
        void OnSizeChanged(object s, SizeChangedEventArgs a) => ResizeOverlay();
        this.SizeChanged += OnSizeChanged;
        popup.Closed += (_, _) => { this.SizeChanged -= OnSizeChanged; try { onClosed?.Invoke(); } catch { } };

        card = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppPanelBrush"],
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(8),
            Width = width,
            MaxHeight = 700,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        };
        var cardPanel = new StackPanel();
        var header = new Grid { ColumnSpacing = 8, Margin = new Microsoft.UI.Xaml.Thickness(18, 14, 12, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
        });
        var closeBtn = new Button
        {
            Content = "✕",
            FontSize = 12,
            Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(0),
        };
        closeBtn.Click += (_, _) => popup.IsOpen = false;
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        cardPanel.Children.Add(header);
        cardPanel.Children.Add(new Border
        {
            Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBorderBrush"],
            Margin = new Microsoft.UI.Xaml.Thickness(12, 0, 12, 8),
        });
        scroll = new ScrollViewer
        {
            Content = content,
            MaxHeight = 620,
            Padding = new Microsoft.UI.Xaml.Thickness(16, 0, 20, 16),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        cardPanel.Children.Add(scroll);
        card.Child = cardPanel;
        overlay.Children.Add(card);
        ResizeOverlay();   // 首次按当前窗口尺寸设置卡片/滚动区高度
        overlay.Tapped += (_, _) => popup.IsOpen = false;
        card.Tapped += (_, args) => args.Handled = true;
        popup.Child = overlay;
        _logPopup = popup;
        popup.IsOpen = true;
    }
}
