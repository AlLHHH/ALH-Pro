using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;

namespace ALHPro
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window? window;

        /// <summary>主窗口引用(供 FileOpenPicker 初始化等使用)。</summary>
        public static Window? MainWindow { get; private set; }

        /// <summary>当前进程是否以管理员权限运行。
        /// 【为什么要判它】Windows 的 UIPI 会**静默禁止**不同完整性级别进程之间的拖放:软件一旦以管理员身份运行,
        /// 从资源管理器(普通权限)把文件拖进来就**毫无反应,也不会有任何提示错误** —— 用户实测反馈
        /// "一部分人的电脑拖放素材不行",绝大多数就是这一条。本程序自身**不需要**管理员权限
        /// (app.manifest 是 asInvoker,设置全写在 %LOCALAPPDATA%\ALHPro),所以这不影响任何功能,只影响拖放。
        /// 判出来是为了**明确告知用户**(见 MainPage 的启动提示),不是去绕过系统限制 —— 那个限制绕不过去。</summary>
        public static bool IsRunningElevated { get; } = ComputeIsRunningElevated();

        /// <summary>【2026-11-09】改判「完整性级别」而不是「是否 Administrators 组」:
        /// 降过完整性级别的进程令牌里仍然有 Administrators 组,用组成员判据会永远以为自己是提权的。</summary>
        private static bool ComputeIsRunningElevated()
        {
            try { return DeElevate.IsElevated(); }
            catch { return false; }   // 读不到就当普通权限:宁可不提示,也不误报
        }
        private static bool _fatalDialogShown;   // 全局异常提示只弹一次(防刷屏)
        private static System.Threading.Mutex? _singleInstance;   // 单实例锁(Mutex,进程存活期间持有;退出自动释放)

        /// <summary>本产品的「单实例锁」名字。
        /// 【2026-11-02 修复】原来写死 "ALHPro_SingleInstance_Mutex",而 ALH Pro Max 与免费版
        /// 的可执行文件名都叫 ALHPro.exe、锁名一样 ⇒ Max 开着时双击免费版,免费版会以为"已有实例"
        /// 而直接退出,用户看到的就是「点了没反应 / 闪一下就没了」。
        /// 现在按 exe 的产品名取后缀(免费版 Product=ALH Pro、Max Product=ALH Pro Max),
        /// 两个产品各持各的锁,可以同时运行;同一产品的第二个实例仍会被挡下并置前已有窗口。</summary>
        private static string SingleInstanceMutexName()
        {
            string tag = "ALHPro";
            try
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    var product = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).ProductName;
                    if (!string.IsNullOrWhiteSpace(product)) tag = product.Trim();
                }
            }
            catch { }
            // Mutex 名字里不能有反斜杠(会被当成命名空间分隔),其它字符一并收紧为字母数字
            var sb = new System.Text.StringBuilder("ALHPro_SingleInstance_");
            foreach (var ch in tag)
                sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
            return sb.ToString();
        }

        // ===== 启动痕迹(2026-10-04 新增:排查「双击没反应」)=====
        // 【为什么需要】全程序第一行日志在 OnLaunched 里的 AppLogger.Info("========== 应用启动 =========="),
        // 它【之前】的整段入口(WinAppSDK/XAML 加载、apphost、COM 初始化)一行日志都没有。
        // 于是"用户双击后什么都没发生"永远分不清两种情况:
        //   ①连托管代码都没跑起来(WinAppSDK/DLL/杀软拦截)—— 代码层无线索,只能靠事件日志;
        //   ②已经跑进来了、死在建窗口那一步。
        // 这个文件每次启动【整份重写】,记录本次启动走到了哪一步:
        //   - 文件不存在 ⇒ 连 App 构造函数都没进(候选:WinAppSDK 组件缺失/被杀软拦/apphost 失败);
        //   - 最后一行是"App 构造函数进入" ⇒ 死在 App.xaml 或 OnLaunched 之前;
        //   - 最后一行是"准备创建主界面" ⇒ 死在 MainPage 构造/Navigate;
        //   - 最后一行是"窗口已 Activate" ⇒ 窗口其实起来了(再看是不是被别的实例/弹窗挡住)。
        private static readonly System.Collections.Generic.List<string> _startupTrace = new();

        /// <summary>记录一条启动痕迹(整份重写文件,只保留本次启动的轨迹)。失败静默——诊断功能本身绝不能影响启动。</summary>
        private static void StartupTrace(string stage)
        {
            try
            {
                _startupTrace.Add($"{DateTime.Now:HH:mm:ss.fff}  {stage}");
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ALHPro");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllLines(
                    System.IO.Path.Combine(dir, "启动痕迹.txt"), _startupTrace, new System.Text.UTF8Encoding(true));
            }
            catch { }
        }

        // 兜底提示:窗口还【没有】的时候(XamlRoot 为空)只能用 Win32 原生消息框——
        // App.xaml.cs 里那个 ContentDialog 兜底要求 XamlRoot != null,而 Activate 之前它恒为空,
        // 于是"建主界面时抛异常"会表现为【进程活着、没有窗口、也没有任何提示】= 用户说的"双击没反应"。
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

        private const uint MB_OK = 0x0;
        private const uint MB_ICONERROR = 0x10;
        private const uint MB_ICONWARNING = 0x30;

        /// <summary>弹一个系统原生消息框(显示失败时兜底:窗口还没建起来也必须让用户看到东西)。</summary>
        private static void ShowNativeMessage(string text, string caption, uint icon)
        {
            try { MessageBox(IntPtr.Zero, text, caption, MB_OK | icon); } catch { }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

        /// <summary>启动时记录系统诊断信息(OS/CPU/内存/GPU/磁盘/App 版本),排障时一眼看到机器环境。</summary>
        private static void LogSystemDiagnostics()
        {
            try
            {
                var sb = new System.Text.StringBuilder("系统诊断: ");
                sb.Append($"App v{typeof(App).Assembly.GetName().Version} · ");
                sb.Append($"系统 {Environment.OSVersion.VersionString} ({(Environment.Is64BitOperatingSystem ? "x64" : "x86")}) · ");
                sb.Append($"CPU {Environment.ProcessorCount} 核 · ");
                try
                {
                    var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                    if (GlobalMemoryStatusEx(ref mem))
                        sb.Append($"内存 {mem.ullAvailPhys / 1073741824.0:0.0}G 空闲 / {mem.ullTotalPhys / 1073741824.0:0.0}G 总 · ");
                    else
                        sb.Append("内存 ? · ");
                }
                catch { sb.Append("内存 ? · "); }
                sb.Append($"启动目录 {Environment.CurrentDirectory}");
                AppLogger.Info(sb.ToString());

                // GPU 列表(注册表枚举,与下拉框一致)
                try
                {
                    var gpus = ALHPro.GpuInfo.GetAdapterNames();
                    for (int i = 0; i < gpus.Count; i++)
                        AppLogger.Info($"  GPU[{i}] {gpus[i]}");
                }
                catch { AppLogger.Info("  GPU 列表读取失败"); }

                // 输出目录磁盘剩余空间
                try
                {
                    var drive = Path.GetPathRoot(Environment.CurrentDirectory);
                    if (!string.IsNullOrEmpty(drive))
                    {
                        var di = new DriveInfo(drive);
                        AppLogger.Info($"  {drive} 剩余 {di.AvailableFreeSpace / 1073741824.0:0.0}G / {di.TotalSize / 1073741824.0:0.0}G");
                    }
                }
                catch { }

                // 启动兼容性守护:程序根目录若有 d3dcompiler_47.dll(旧版/第三方塞入),
                // 会覆盖系统 DLL → 启动报"无法定位程序输入点 _std_parallel_algorithms_hw_threads"
                // (本软件有意不随包分发此 DLL,系统自带新版;残留旧文件需删除)
                try
                {
                    var oldDx = Path.Combine(AppContext.BaseDirectory, "d3dcompiler_47.dll");
                    if (File.Exists(oldDx))
                        AppLogger.Warn("⚠ 检测到程序目录存在 d3dcompiler_47.dll(该 DLL 由系统自带最新版,程序目录的旧文件会冲突,导致部分机器启动报'无法定位程序输入点')——建议删除此文件后重启程序(本软件无需此文件)");
                }
                catch { }

                // 管理员权限:拖放会被 Windows 静默禁掉(UIPI)—— 写进每一份诊断日志,便于用户反馈时一眼看出。
                // 每份日志都带这条,是因为"拖不动"的用户往往不会主动说自己是用管理员开的。
                try
                {
                    if (IsRunningElevated)
                        AppLogger.Warn("⚠ 本程序正以【管理员权限】运行:Windows 会禁止从资源管理器拖入文件(UIPI),"
                            + "表现为「拖进去没反应、也没有任何提示错误」。想用拖放请关闭后以普通权限重新打开"
                            + "(快捷方式 → 属性 → 兼容性 → 取消勾选「以管理员身份运行」);不想重启也可以点各页面的「添加」按钮选文件。"
                            + "本程序不需要管理员权限,处理功能完全不受影响。");
                }
                catch { }
            }
            catch (Exception ex) { AppLogger.Error("系统诊断记录失败", ex); }
        }

        /// <summary>活跃子进程注册表:应用退出时统一杀掉,防止处理中的引擎变成孤儿进程。</summary>
        public static class ActiveProcesses
        {
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Diagnostics.Process> Procs = new();
            private static readonly object LaunchLock = new();
            private static bool _closing;
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PendingOutputs = new();

            public static System.Diagnostics.Process? Start(System.Diagnostics.ProcessStartInfo psi)
            {
                lock (LaunchLock)
                {
                    if (_closing) throw new System.OperationCanceledException();
                    return AlhPro.Core.TrackedProcess.Launch(psi, Register, Unregister);
                }
            }

            public static void TrackOutput(string path) => PendingOutputs.TryAdd(path, 0);
            public static void ReleaseOutput(string path) => PendingOutputs.TryRemove(path, out _);
            public static void DiscardOutput(string path)
            {
                for (int i = 0; i < 5; i++)
                {
                    try { File.Delete(path); ReleaseOutput(path); return; }
                    catch { System.Threading.Thread.Sleep(50); }
                }
                AppLogger.Warn("临时编码文件仍被占用，退出时重试 " + path);
            }

            public static void Register(System.Diagnostics.Process p)
            {
                try { Procs[p.Id] = p; } catch { }
                // 开关1(资源上限保护):把子进程分配进 CPU 限制 Job(失败静默——进程可能在其它 Job)
                try { SafeRender.AssignToCpuJob(p.Handle); } catch { }
            }
            public static void Unregister(int id)
            {
                Procs.TryRemove(id, out _);
            }
            private static void Unregister(int id, System.Diagnostics.Process process)
                => Procs.TryRemove(new System.Collections.Generic.KeyValuePair<int, System.Diagnostics.Process>(id, process));
            /// <summary>当前所有存活子进程快照(供"暂停=冻结/恢复=解冻"遍历全部,支持多路并发)。</summary>
            public static System.Collections.Generic.IReadOnlyList<System.Diagnostics.Process> Snapshot()
            {
                var running = new System.Collections.Generic.List<System.Diagnostics.Process>();
                foreach (var process in Procs.Values)
                    try { if (!process.HasExited) running.Add(process); } catch { }
                return running;
            }
            public static void KillAll()
            {
                lock (LaunchLock) _closing = true;
                foreach (var kv in Procs)
                {
                    try { if (!kv.Value.HasExited) kv.Value.Kill(entireProcessTree: true); } catch { }
                }
                foreach (var p in Procs.Values)
                    try { p.WaitForExit(500); } catch { }
                Procs.Clear();
                foreach (string path in PendingOutputs.Keys) DiscardOutput(path);
            }
        }

        /// <summary>上一次清理因"最近还在写"而保留的临时目录数(设置页「立即清理」拿它给用户一句实话:
        /// 清完盘没变小,得让他知道是为什么)。</summary>
        internal static int LastKeptLiveDirs;

        /// <summary>上一次清理因"最近还在写"而保留的临时**文件**数(与 <see cref="LastKeptLiveDirs"/> 同一道判据:
        /// 两个产品共用一个临时根,对面正在写的 imgup_*.raw / 预览帧同样不能删)。</summary>
        internal static int LastKeptLiveFiles;

        /// <summary>清理临时文件残留(系统 %TEMP%、用户自定义临时目录、本软件历史用过的临时根目录;imgup_*/alh_* 前缀,绝不碰用户文件)。
        /// 返回 (删除目录数, 删除文件数, 释放字节数, 是否因"任务处理中"整轮跳过),供"立即清理"反馈。</summary>
        internal static (int dirs, int files, long bytes, bool skipped) CleanupTempDirs()
            => CleanupTempDirsCore(System.Threading.CancellationToken.None, TimeSpan.MaxValue, out _);

        /// <summary>【审查 B9】关窗收尾用的限时清理:放线程池执行并带总时预算,到点即停,绝不阻塞 UI 线程无界扫描/删除。</summary>
        internal static System.Threading.Tasks.Task CleanupTempDirsBoundedAsync(TimeSpan budget)
            => System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    using var cts = new System.Threading.CancellationTokenSource(budget);
                    CleanupTempDirsCore(cts.Token, budget, out _);
                }
                catch { }
            });

        private static (int dirs, int files, long bytes, bool skipped) CleanupTempDirsCore(
            System.Threading.CancellationToken ct, TimeSpan budget, out bool timedOut)
        {
            int dirs = 0, files = 0;
            long bytes = 0;
            var cleanupSw = System.Diagnostics.Stopwatch.StartNew();
            timedOut = false;
            bool timedOutNow = false;
            bool ShouldStop()
            {
                if (!ct.IsCancellationRequested
                    && (budget == System.Threading.Timeout.InfiniteTimeSpan || cleanupSw.Elapsed < budget))
                    return false;
                timedOutNow = true;
                return true;
            }
            LastKeptLiveDirs = 0;   // 因"最近还在写"而保留的临时目录数(每次清理重算)
            // 【修复 关窗误删正在用的临时目录 · 2026-09-16 用户实测】处理长视频时关窗,这里会把后台线程
            // 正在写的 imgup_video_* 工作目录整个删掉 → 线程下一次碰帧就 DirectoryNotFoundException(frames_final),
            // 日志里看着像"任务莫名失败"(用户截图里的"停住"就是这一串的下游)。
            // 有任务在跑就整轮跳过(含文件),残留留给下一次启动清理 —— 启动期有单实例 Mutex,是最安全的清理时机
            // (见 OnLaunched 的后台启动任务里那次 CleanupTempDirs)。
            if (EngineService.AnyProcessing)
            {
                AppLogger.Info("清理临时文件残留:当前有处理任务在跑 → 整轮跳过(绝不删正在使用的临时帧/临时目录;残留留给下次启动清理)");
                return (0, 0, 0, true);
            }
            // 【2026-09-19 新增 · 审计 R1】回收**上一次任务残留的引擎/ffmpeg 进程**。
            // 为什么必须做(真机实测):任务结束后 `realesrgan-ncnn-vulkan-2026.exe` 仍存活、持续占 GPU ✗
            //   ⇒ 同机申请 NVENC 会话失败 → App 把编码器记成坏的 → **整段任务退回 CPU 软编**(实测 1fps vs 5.5fps)✗✗
            // 位置:放在"有任务在跑就整轮跳过"的闸门**之后** ⇒ 正在跑的任务绝不会被误杀 ✔
            // 边界:只杀**可执行文件位于我们自己 engines/ 目录**的进程,别家软件的同名程序一律不碰 ✔
            try
            {
                int n = EngineService.KillStaleEngines();
                if (n > 0) AppLogger.Info($"回收残留引擎进程 {n} 个(它们会占着 GPU 不放,是'编码变慢/硬编不可用'的常见诱因)");
            }
            catch { }
            // 【2026-11-27 审查发现】音频页「视频导入即转 WAV」把产物缓存在 %LOCALAPPDATA%\ALHPro\audio-src,
            // 以前永不清理:跑了几十个视频后能悄悄占掉几个 GB,用户既看不到也删不掉。
            // 这里只删「超过 30 天没碰过」的缓存(每个源视频一个子目录,目录本身按最后写入时间算),正在用的不会被碰。
            try
            {
                if (!ShouldStop())
                {
                    int pruned = PruneAudioWavCache(TimeSpan.FromDays(30), out long freed, ShouldStop);
                    if (pruned > 0) AppLogger.Info($"清理音频临时缓存:删掉 {pruned} 个 30 天没动过的目录,释放 {freed / 1024.0 / 1024.0:0.0} MB");
                }
            }
            catch { }
            // 【修复 一打开软件就启动即退出 · 2026-09-16 用户实测】旧版这里把"所有固定盘根目录"也塞进了扫描列表
            // (DriveInfo.GetDrives() → C:\ / D:\ / E:\),接着对每个 root 做 EnumerateDirectories。
            // 而本机【枚举 D:\ 盘根】会让任意 .NET 8 进程直接 AccessViolation(退出码 0xC0000005)硬崩:
            // CLR 打的是 "Fatal error." —— 走的是 fail-fast 直接杀进程,外层 try/catch【根本拦不住】
            // (独立控制台程序复刻该写法,3/3 全崩;事件日志里的栈正是
            //  FileSystemEnumerator.MoveNext → App.CleanupTempDirs → OnLaunched 的后台启动任务)。
            // 所以这里【绝不再枚举盘根】:下面每个候选目录都要过 NormalizeCleanupRoot 把关,
            // 盘根(X:\)/空串/不存在/解析失败一律不放行 —— 宁可漏清几个残留,也绝不启动即退出。
            // 残留并不需要扫盘根:本软件写临时文件只会落在 %TEMP%、<盘>\ALHProTemp(见 EngineService
            // "盘根不可写"那处修复)或用户自定义目录,全都由 UsedTempRoots/TempRoot/TempDir 覆盖。
            var roots = new System.Collections.Generic.List<string>();
            void AddCleanupRoot(string? p)
            {
                try
                {
                    var n = NormalizeCleanupRoot(p);
                    if (n != null && !roots.Contains(n, StringComparer.OrdinalIgnoreCase)) roots.Add(n);
                }
                catch { }
            }
            AddCleanupRoot(Path.GetTempPath());
            // 【修复 换盘/换路径后残留】自动指定路径可能落在任意"剩余最大固定盘"的 <盘>\ALHProTemp;
            // 换盘/换自定义路径后,旧盘旧目录的 imgup_*/alh_* 残留不会被扫到 → 历史用过的根目录一并扫。
            try { foreach (var r in ALHPro.EngineService.UsedTempRoots) AddCleanupRoot(r); } catch { }
            try { AddCleanupRoot(AppSettings.TempDir); } catch { }
            // 【修复 进程退出/强杀后残留 200 多 G】TempRoot 会自动选"剩余最大盘",可能与 %TEMP% 不同盘——
            // 处理中途被防火墙杀/未响应强杀后,workDir(imgup_video_*) 残留在本盘不会被上面清到,累积成 200 多 G。
            try { AddCleanupRoot(EngineService.TempRoot); } catch { }
            // 【2026-10-15 真机事故 · 跨版本删活目录】上面那道"有任务在跑就整轮跳过"的闸门
            // (EngineService.AnyProcessing)是**进程内**的:它只看得见自己这个 App 在跑什么。
            // 本软件与 ALH Pro Max 会落在**同一个临时根**(两边都按"剩余空间最大的固定盘 + \ALHProTemp"
            // 自动选路径,本机都是 D:\ALHProTemp),各自的启动清理都只认自己的状态 ⇒ 谁后启动,谁就把对方
            // **正在跑的**工作目录当残留删掉。现场(2026-10-15 20:17):Max 跑着一趟 300 帧验证任务
            // (超分刚跑完 118.8 秒,刚进补帧第一段),本软件此时被打开 → 启动清理删掉
            // D:\ALHProTemp\imgup_video_371e… ⇒ Max 下一秒 DirectoryNotFoundException:
            // `Could not find a part of the path '…\imgup_video_371e…\seg_0_300_out'`,整趟白跑。
            // 这类"任务莫名失败"以前一直查不到外部删除者,根因就在这里。
            // 判据:树里**最新一次写入**距今 < 4 小时 ⇒ 不清(真在跑的任务每秒都在写帧,4 小时远长于任何
            // "写帧→编码"之间的空档;静置 ≥4 小时的残照旧当残留清)。用户手动「立即清理」也走这条:
            // 他点清理的动机常常正是"任务看着慢/盘不够",那一刻对面八成正跑着 —— 手一抖就是几小时白跑。
            int keptLive = 0;
            bool IsLiveWorkDir(string dir)
            {
                try
                {
                    var (sz, newestUtc) = AlhPro.Core.TempCleanup.TryDirSizeAndNewest(dir);
                    if (!AlhPro.Core.TempCleanup.ShouldKeepLiveWorkDir(
                            newestUtc, DateTime.UtcNow, AlhPro.Core.TempCleanup.DefaultLiveWorkWindow))
                        return false;
                    keptLive++;
                    string idle = newestUtc == default
                        ? "写入时间量不出来"
                        : $"{Math.Max(0, (DateTime.UtcNow - newestUtc).TotalMinutes):F0} 分钟前还在写";
                    AppLogger.Info($"临时目录 {dir} 本次不清理({idle},占 {sz / 1073741824.0:F1} GB)：" +
                        "它可能是另一个窗口/ALH Pro Max 正在跑的任务 —— 两个产品共用同一个临时根,而这道清理只看得见自己这个进程的处理状态;" +
                        $"静置 ≥{AlhPro.Core.TempCleanup.DefaultLiveWorkWindow.TotalHours:F0} 小时的照旧当残留清");
                    return true;
                }
                catch { return false; }
            }
            // 【2026-10-17 补 · 文件级同类风险】目录有上面这道关了,但同一棵树里的**文件**以前是照删的:
            // `imgup_*.raw`(节奏重采样,单个几 MB)、`alh_*.wav`、`.alh_pro_w.tmp`,以及
            // `<root>\ALHPro\<子目录>` 里的 `preview_*` / `cmp_*` / `seg_*`。对面(ALH Pro Max)正在写
            // 这几个名字的文件时,免费版的启动清理同样会把它删掉 —— 与目录那次是**同一个根因**
            // (两个产品共用一个临时根,而这道清理只看得见自己进程的状态),所以用同一道判据:
            // 时间量不出来也保留(宁可留着占盘,也不误删对面正在跑的任务)。
            int keptFiles = 0;
            bool IsLiveFile(string file)
            {
                DateTime t;
                try { t = File.GetLastWriteTimeUtc(file); } catch { t = default; }
                if (!AlhPro.Core.TempCleanup.ShouldKeepLiveWorkDir(
                        t, DateTime.UtcNow, AlhPro.Core.TempCleanup.DefaultLiveWorkWindow))
                    return false;
                keptFiles++;
                return true;
            }
            foreach (var root in roots)
            {
                if (ShouldStop()) break;
                try
                {
                    foreach (var d in Directory.EnumerateDirectories(root, "imgup*"))
                    {
                        if (ShouldStop()) break;
                        if (IsLiveWorkDir(d)) continue;   // 【2026-10-15】最近还在写的:可能是另一个版本在跑,别删
                        try
                        {
                            long sz = DirSize(d, ShouldStop);
                            if (ShouldStop()) break;
                            Directory.Delete(d, true);
                            dirs++; bytes += sz;
                        }
                        catch { /* 占用中忽略,下次再清 */ }
                    }
                    foreach (var d in Directory.EnumerateDirectories(root, "alh_*"))
                    {
                        if (ShouldStop()) break;
                        if (IsLiveWorkDir(d)) continue;   // 【2026-10-15】同上
                        try
                        {
                            long sz = DirSize(d, ShouldStop);
                            if (ShouldStop()) break;
                            Directory.Delete(d, true);
                            dirs++; bytes += sz;
                        }
                        catch { /* 占用中忽略,下次再清 */ }
                    }
                    foreach (var f in Directory.EnumerateFiles(root, "alh_*.wav"))
                    {
                        if (ShouldStop()) break;
                        if (IsLiveFile(f)) continue;   // 【2026-10-17】文件级同判据:对面正在写的别删
                        try { var fi = new FileInfo(f); bytes += fi.Length; File.Delete(f); files++; } catch { }
                    }
                    // 【修复 imgup_* 文件永远清不掉】上面只删目录,而 imgup_ 开头还有一批【文件】
                    // (imgup_rhythm_*.raw 节奏重采样、imgup_exif_*.png 方向转正、imgup_vk_/vkout_ 自检、
                    //  imgup_thumb_/encprobe_/decprobe_ 等)→ 旧版只 EnumerateDirectories ⇒ 这些文件一直堆在临时盘
                    // (实测某机器 _pipe_verify\temp 里躺了 19 个 imgup_rhythm_*.raw、5MB,从 09-13 攒到 09-16)。
                    foreach (var f in Directory.EnumerateFiles(root, "imgup_*"))
                    {
                        if (ShouldStop()) break;
                        if (IsLiveFile(f)) continue;   // 【2026-10-17】对面正在写的 imgup_*.raw 别删
                        try { var fi = new FileInfo(f); bytes += fi.Length; File.Delete(f); files++; } catch { }
                    }
                    foreach (var f in Directory.EnumerateFiles(root, ".alh_pro_w.tmp"))
                    {
                        if (ShouldStop()) break;
                        if (IsLiveFile(f)) continue;   // 【2026-10-17】同上
                        try { var fi = new FileInfo(f); bytes += fi.Length; File.Delete(f); files++; } catch { }
                    }
                    // 【2026-09-18 用户:"设置里面的清理很多东西感觉都清理不到"】实测根因:
                    // 上面所有规则都只匹配**根目录下**的 alh_*/imgup_* ✗,而预览页那一大批文件其实在
                    // **%TEMP%\ALHPro\preview**(preview_* 预览成片 / cmp_* 并排对比片 / seg_* 偏移副本),
                    // 这个 "ALHPro" 子目录**从来不在扫描范围** ⇒ 用户点"立即清理"也清不掉 ✗。
                    // 这里按**本软件自己的目录名**精确补一条:只在这个 ALHPro 目录里动手,绝不碰别处 ✔
                    try
                    {
                        var appTmp = Path.Combine(root, "ALHPro");
                        if (Directory.Exists(appTmp))
                        {
                            foreach (var sub in Directory.EnumerateDirectories(appTmp))
                            {
                                if (ShouldStop()) break;
                                var nm = Path.GetFileName(sub);
                                if (nm.StartsWith("preview", StringComparison.OrdinalIgnoreCase)
                            || nm.Equals("tlthumb", StringComparison.OrdinalIgnoreCase)
                                 || nm.StartsWith("frames", StringComparison.OrdinalIgnoreCase)
                                 || nm.StartsWith("cache", StringComparison.OrdinalIgnoreCase)
                                 || nm.StartsWith("tmp", StringComparison.OrdinalIgnoreCase))
                                {
                                    // 本软件自己的临时子目录:整目录删 —— 但【2026-10-17】先过"最近还在写吗":
                                    // 对面(ALH Pro Max)的预览/分帧目录也叫这些名字,且共用同一个临时根。
                                    if (IsLiveWorkDir(sub)) continue;
                                    try
                                    {
                                        long sz = DirSize(sub, ShouldStop);
                                        if (ShouldStop()) break;
                                        Directory.Delete(sub, true);
                                        dirs++; bytes += sz;
                                    }
                                    catch { }
                                }
                                else
                                {
                                    // 其它子目录:只删里面的本软件临时文件,不整目录删(防误删)
                                    foreach (var pat in new[] { "preview_*", "cmp_*", "seg_*", "alh_*", "imgup_*" })
                                        foreach (var f in Directory.EnumerateFiles(sub, pat))
                                        {
                                            if (ShouldStop()) break;
                                            if (IsLiveFile(f)) continue;   // 【2026-10-17】文件级同判据
                                            try { var fi = new FileInfo(f); bytes += fi.Length; File.Delete(f); files++; } catch { }
                                        }
                                }
                            }
                        }
                    }
                    catch { }
                }
                catch { }
            }
            LastKeptLiveDirs = keptLive;
            LastKeptLiveFiles = keptFiles;
            timedOut = timedOutNow;
            if (timedOut)
                AppLogger.Info("清理临时文件残留:达到本次时间上限,已提前收尾(剩余残留留待下次清理)");
            if (keptLive > 0 || keptFiles > 0)
                AppLogger.Info($"清理临时文件残留:保留 {keptLive} 个最近还在写的临时目录 / {keptFiles} 个最近还在写的文件" +
                    "(可能是另一个窗口/ALH Pro Max 正在跑的任务;" +
                    $"删除 {dirs} 个目录 / {files} 个文件 / {bytes / 1024.0 / 1024.0:0.#} MB)");
            return (dirs, files, bytes, false);
        }

        /// <summary>清掉 audio-src 里长期没动过的 WAV 缓存(音频页「视频导入即转 WAV」的产物)。
        /// 只按子目录最后写入时间判断,删的是整目录;正在提取的目录刚写过,不会被选中。
        /// 返回删除的目录数,out 参数回传释放的字节数。</summary>
        private static int PruneAudioWavCache(TimeSpan olderThan, out long freedBytes, Func<bool>? stop = null)
        {
            freedBytes = 0;
            int removed = 0;
            string root = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ALHPro", "audio-src");
            if (!System.IO.Directory.Exists(root)) return 0;
            DateTime cut = DateTime.UtcNow - olderThan;
            foreach (var dir in System.IO.Directory.EnumerateDirectories(root))
            {
                if (stop?.Invoke() == true) break;
                try
                {
                    if (System.IO.Directory.GetLastWriteTimeUtc(dir) > cut) continue;
                    long size = 0;
                    foreach (var f in System.IO.Directory.EnumerateFiles(dir, "*", System.IO.SearchOption.AllDirectories))
                    {
                        if (stop?.Invoke() == true) break;
                        try { size += new System.IO.FileInfo(f).Length; } catch { }
                    }
                    if (stop?.Invoke() == true) break;
                    System.IO.Directory.Delete(dir, recursive: true);
                    freedBytes += size;
                    removed++;
                }
                catch { }
            }
            return removed;
        }

        /// <summary>把关"这个目录能不能拿去扫残留",返回规范化后的目录(供去重),不放行时返回 null。
        /// 【盘根(X:\)一律不放行】—— 见 CleanupTempDirs 里的注释:本机枚举 D:\ 盘根会让进程
        /// AccessViolation 硬崩,而且 CLR 是 fail-fast,外层 try/catch 拦不住,只能在源头掐掉。
        /// 空串/解析失败同样不放行(宁可漏清,绝不启动即退出)。</summary>
        private static string? NormalizeCleanupRoot(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            if (full.Length == 0) return null;
            var driveRoot = Path.GetPathRoot(full)?.TrimEnd('\\', '/');
            if (!string.IsNullOrEmpty(driveRoot) && full.Equals(driveRoot, StringComparison.OrdinalIgnoreCase)) return null;
            if (!Directory.Exists(full)) return null;
            return full;
        }

        private static long DirSize(string dir, Func<bool>? stop = null)
        {
            long sum = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    if (stop?.Invoke() == true) break;
                    try { sum += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return sum;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        // ===== 窗口状态记忆(WinUIEx 同款方案):WINDOWPLACEMENT 原样保存/恢复 =====
        // 布局:记录每个显示器矩形做"指纹",恢复时显示器布局变了就拒绝恢复(防止窗口跑到已拔掉的屏上);
        // 保存:AppWindow.Changed 防抖后 GetWindowPlacement;关闭时用内存缓存兜底(绝不读销毁中的 AppWindow)。
        private struct WP_POINT { public int X, Y; }
        private struct WP_RECT { public int L, T, R, B; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPLACEMENT
        {
            public int length;
            public int flags;
            public int showCmd;
            public WP_POINT ptMinPosition;
            public WP_POINT ptMaxPosition;
            public WP_RECT rcNormalPosition;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);   // 单实例:把已运行窗口调回前台

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);   // 单实例:最小化还原

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);   // 当前窗口 DPI(PerMonitorV2)

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public WP_RECT rcMonitor;
            public WP_RECT rcWork;
            public uint dwFlags;
        }

        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private static void Win32_SafeShowWindow(IntPtr hWnd)
        {
            try { ShowWindow(hWnd, 9 /*SW_RESTORE*/); } catch { }
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref WP_RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        // 【修复 最小化/恢复时顶部变白、标题栏三键偏移】PreferredTheme 不能可靠地让系统标题栏始终深色
        // (最小化动画/恢复瞬间系统仍可能用浅色标题栏 → 顶部闪白)。DWM 沉浸式深色属性(attribute 20,
        // Win10 2004+/Win11 通用,WinUI3 底层就走这条)直接强制标题栏与三键用深色,跨版本可靠。
        // (DwmSetWindowAttribute 已在下方声明,复用即可)
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        /// <summary>强制窗口标题栏深色(背景 + 最小化/最大化/关闭三键)。失败无碍,忽略。</summary>
        private static void ForceDarkTitleBar(IntPtr hwnd)
        {
            try
            {
                int dark = 1;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                if (hr != 0) AppLogger.Info($"标题栏深色: DwmSetWindowAttribute 返回 0x{hr:X8}");
            }
            catch { }
        }

        // WM_SHOWWINDOW 钩子(与 WinUIEx 同款):窗口显示流程开始的瞬间应用保存的窗口状态。
        // 实测:Activate 前 SetWindowPlacement 会被系统显示流程重排(窗口被居中),而 WM_SHOWWINDOW
        // 时机正好在窗口可见之前,应用后窗口一呈现就是正确位置/大小/最大化状态。
        private delegate IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
            IntPtr uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(IntPtr hWnd, WindowSubclassProc pfnSubclass, IntPtr uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        private const uint WM_SHOWWINDOW = 0x0018;

        private static WindowSubclassProc? _stateSubclass;   // 持有委托引用,防 GC 回收
        private static bool _windowStateApplied = false;

        /// <summary>subclass:窗口首次显示瞬间恢复保存的状态(仅一次)。</summary>
        private static IntPtr WindowStateSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
            IntPtr uIdSubclass, IntPtr dwRefData)
        {
            try
            {
                if (uMsg == WM_SHOWWINDOW && wParam == 1 && !_windowStateApplied)
                {
                    _windowStateApplied = true;
                    RestoreWindowStateAt(hWnd);
                }
            }
            catch { }
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        /// <summary>当前显示器布局指纹(每个显示器的物理矩形)。</summary>
        private static List<(int L, int T, int R, int B)> GetMonitorFingerprint()
        {
            var list = new List<(int, int, int, int)>();
            try
            {
                MonitorEnumProc cb = (IntPtr _, IntPtr _, ref WP_RECT r, IntPtr _) => { list.Add((r.L, r.T, r.R, r.B)); return true; };
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
            }
            catch { }
            return list;
        }

        /// <summary>窗口圆角(仅 Windows 11 支持,Windows 10 静默无效)。</summary>
        private static void ApplyRoundedCorners(IntPtr hwnd)
        {
            try
            {
                // DWMWA_WINDOW_CORNER_PREFERENCE = 33;DWMWCP_ROUND = 2
                int pref = 2;
                DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
            }
            catch { /* Win10 或旧系统不支持,忽略 */ }
        }

        public App()
        {
            // 【启动痕迹 2026-10-04】第一处落地点:能执行到这里,说明托管代码已经跑起来、App 构造函数已进入。
            // 放在 InitializeComponent 之前 —— 万一 App.xaml 加载就失败,这一行反而是唯一线索。
            StartupTrace("App 构造函数进入(即将加载 App.xaml)");
            this.InitializeComponent();
            StartupTrace("App.xaml 加载完成");
            // 全局未处理异常:记录到诊断日志并阻止进程退出(便于定位问题)。
            // 关键:窗口已就绪时给用户一个可见提示(否则"空白窗继续跑"用户不知发生什么)。
            UnhandledException += (_, e) =>
            {
                try
                {
                    var ex = e.Exception;
                    StartupTrace("未处理异常: " + ex.GetType().Name + " — " + ex.Message);
                    var extra = "";
                    try { extra = $" HRESULT=0x{ex.HResult:X8}"; } catch { }
                    AppLogger.Error($"未处理异常{extra}", ex);
                    WriteCrashDiagnostic(ex);   // 进程退出时也把版本/系统/驱动/GPU/引擎/堆栈写到磁盘,进程退出后仍可拿到
                    // 【自愈:检出"布局循环"就停掉界面日志刷新】
                    // 实测(2026-09-12 22:31,50 系笔记本):LayoutCycleException 抛出后**界面永久长时间无响应**,
                    // 而后台任务其实一直在正常跑(日志显示补帧推进到 171/285)—— 用户只能重启软件,把任务一起打断。
                    // 这类异常是在框架布局代码里抛的,外面 try/catch 拦不到;唯一能自愈的办法是**不再喂它**:
                    // 停掉"既自增长、又要改滚动位置"的界面日志刷新(改成只写文件)。
                    // 代价=界面少刷几行日志;收益=界面不再被反复拖死、任务能跑完、结果拿得到。
                    try
                    {
                        bool layoutCycle = ex is Microsoft.UI.Xaml.LayoutCycleException
                            || ex.GetType().Name.Contains("LayoutCycle", StringComparison.OrdinalIgnoreCase);
                        if (layoutCycle && !Views.VideoView.SuppressUiLogUpdates)
                        {
                            Views.VideoView.SuppressUiLogUpdates = true;
                            AppLogger.Warn("⚠ 检出界面「布局循环」异常:已自动停用界面日志刷新(日志继续写文件);" +
                                "正在跑的任务不受影响、会继续跑完,重启软件即恢复界面日志。");
                        }
                    }
                    catch { }
                    if (!_fatalDialogShown)
                    {
                        _fatalDialogShown = true;
                        if (MainWindow?.Content is Microsoft.UI.Xaml.FrameworkElement fe && fe.XamlRoot != null)
                        {
                            _ = fe.DispatcherQueue.TryEnqueue(async () =>
                            {
                                try
                                {
                                    var dlgFatal = new Microsoft.UI.Xaml.Controls.ContentDialog
                                    {
                                        Title = "程序遇到问题",
                                        Content = $"运行中发生异常:\n{ex.Message}\n\n已记录到诊断日志(设置 → 诊断日志),可导出诊断包反馈。",
                                        CloseButtonText = "知道了",
                                        XamlRoot = fe.XamlRoot,
                                    };
                                    // 【2026-10-16】走串行闸门:进程退出提示若正好撞上别的对话框,
                                    // 旧写法会直接抛 COMException 被 catch 吞掉 ⇒ 用户什么都看不到。
                                    await ALHPro.SafeDialog.ShowAsync(dlgFatal, "程序遇到问题");
                                }
                                catch { }
                            });
                        }
                        else
                        {
                            // 【关键兜底 2026-10-04】窗口还没建好(或已销毁)时 XamlRoot 恒为 null,
                            // 上面那个 ContentDialog 分支永远进不去 —— 原来的实现于是【什么都不提示】,
                            // 用户看到的就是"双击后毫无反应"。这里改用系统原生消息框,保证一定看得见。
                            // 放后台线程弹:不阻塞 UI 线程(即便界面还能继续跑,也不影响用户看到这条提示)。
                            _ = System.Threading.Tasks.Task.Run(() => ShowNativeMessage(
                                "程序启动时发生异常,已记录到诊断日志。\n\n" +
                                "日志位置:%LOCALAPPDATA%\\ALHPro\\diagnostic.log\n" +
                                "启动痕迹:%LOCALAPPDATA%\\ALHPro\\启动痕迹.txt\n\n" +
                                "异常信息:" + ex.Message,
                                "ALH Pro 启动问题", MB_ICONERROR));
                        }
                    }
                }
                catch { }
                e.Handled = true;
            };
            // 后台线程(Task.Run)异常也记录(不进程退出)
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try
                {
                    AppLogger.Error("后台线程未处理异常", e.ExceptionObject as Exception);
                }
                catch { }
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                try
                {
                    AppLogger.Error("任务未观察异常", e.Exception);
                }
                catch { }
                e.SetObserved();
            };
        }

        /// <summary>最近一次"界面刷新"动作(哪个控件操作在跑 / 抛了什么)。
        /// 退出诊断会把它一并写出:COMException 有时不带托管堆栈,靠这条才能定位到具体调用点。</summary>
        internal static string UiBreadcrumb = "";

        /// <summary>【2026-10-15】最近一次**用户操作**(录像页/预览页/裁剪页…用户点了哪一步)。
        /// 为什么不并进 UiBreadcrumb:那条会被"日志滚动到底/日志行追加"这类**高频内部动作**反复覆盖,
        /// 真出问题时读出来只会是"日志行追加(界面文本框)",看不出用户当时在干什么。
        /// 有反馈"预览界面会启动即退出/无响应退出"但拿不到现场 ⇒ 退出诊断里多这一行,下次就能直接指到那一步。</summary>
        internal static string UiAction = "";

        /// <summary>进程退出时把 版本/系统/驱动/GPU/引擎/异常堆栈 写到磁盘(即使软件崩了也能拿到这份诊断)。</summary>
        private static void WriteCrashDiagnostic(Exception? ex)
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(AppLogger.LogFile) ?? System.AppContext.BaseDirectory;
                var path = System.IO.Path.Combine(dir, $"退出诊断_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"ALH Pro 退出诊断 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"版本: v{UpdateChecker.CurrentVersion}");
                sb.AppendLine($"系统: {Environment.OSVersion} · {(Environment.Is64BitOperatingSystem ? "64 位" : "32 位")}");
                try { sb.AppendLine($"硬件: {SafeRender.CpuName} · 显存 {SafeRender.TotalVramGB:0.#}GB / 内存 {SafeRender.TotalRamGB:0.#}GB"); } catch { }
                try { foreach (var n in GpuInfo.GetAdapterNames()) sb.AppendLine("GPU: " + n); } catch { }
                try { foreach (var v in GpuInfo.GetDriverVersions()) sb.AppendLine("驱动: " + v); } catch { }
                sb.AppendLine("计算设备: GPU " + AppSettings.GpuIndex);
                try
                {
                    sb.AppendLine("引擎: waifu2x=" + (EngineService.FindWaifu2x() != null) +
                        ", realesrgan=" + (EngineService.FindRealESRGAN() != null) +
                        ", ffmpeg=" + (VideoService.FfmpegPath != null) +
                        ", rife=" + (VideoService.RifePath != null));
                }
                catch { }
                try
                {
                    sb.AppendLine("模型: 超分ONNX=" + (EsrganOnnxService.FindModel() != null) +
                        ", 动漫ONNX=" + (EsrganOnnxService.FindWaifu2xModel() != null) +
                        ", 补帧ONNX=" + (RifeOnnxService.Available()));
                }
                catch { }
                if (ex != null)
                {
                    sb.AppendLine("异常: " + ex.GetType().FullName + " (" + ex.Message + ")");
                    sb.AppendLine(ex.ToString());
                }
                // 【面包屑】最近一次界面刷新动作(哪个控件操作抛了异常/正在做哪一步)。
                // 为什么需要:COMException 有时**不带托管堆栈**(ex.ToString() 只有类型+消息),光看日志
                // 只能靠时间线猜是哪一处 WinRT 调用 —— 2026-09-12 那次就是这样,查了半天才靠"崩前最后一行"
                // 推断到日志刷新/自动滚动。有了这条,下次直接指到具体调用。
                if (!string.IsNullOrEmpty(UiBreadcrumb)) sb.AppendLine("最近界面操作: " + UiBreadcrumb);
                // 【用户操作面包屑·2026-10-15】与上一条互补:上一条是"界面在刷什么",这条是"用户点到了哪一步"。
                if (!string.IsNullOrEmpty(UiAction)) sb.AppendLine("最近用户操作: " + UiAction);
                System.IO.File.WriteAllText(path, sb.ToString());
                AppLogger.Info("退出诊断已写入: " + path);
            }
            catch { }
        }

        protected override async void OnLaunched(LaunchActivatedEventArgs e)
        {
            StartupTrace("OnLaunched 进入");

            // ===== 【2026-11-19 拖放排查】先清掉「以管理员身份运行此程序」这个兼容性勾选 =====
            // 用户只要在 exe 属性里勾过它,Windows 就把 RUNASADMIN 写进 HKCU\...\AppCompatFlags\Layers,
            // 之后每次启动都是管理员权限 → 资源管理器拖文件进来被 UIPI 掐断(只剩一个红叉)。
            // 删掉它不会影响任何功能:本软件本来就不需要管理员权限。
            try { ImgUpscalerUI.ElevationRepair.TryClearRunAsAdminFlag(); } catch { }
            try
            {
                int rid = DeElevate.GetIntegrityRid();
                AppLogger.Info($"完整性级别检查:0x{rid:X4}"
                    + (rid >= 0x3000 ? "(High/提权:拖放会被 UIPI 拦截)" : rid == 0x2000 ? "(Medium:普通权限,拖放可用)" : "(未知)"));
            }
            catch { }
            // ===== 【拖放最优解】提权自愈:以管理员运行时,用普通权限重新拉起自己并立刻退出 =====
            // WindowsAppSDK 官方结论:提权的 WinUI3 程序**不支持拖放**(UIPI 设计,无 API 可绕)
            // → 本软件不需要管理员,所以"保证跑在普通权限"就是唯一正解。
            // 这里必须在**单实例锁之前**做:否则新实例会看到旧实例还占着锁而立刻退出,变成"没人运行" ✗。
            if (DeElevate.IsElevated() && !DeElevate.HasFlag())
            {
                // 【2026-11-09 记下的"无效"只针对旧方法】旧方法(复制资源管理器令牌)在内建 Administrator
                // 账户下必然失败;2026-11-09 之后有了新方法(直接把自己的令牌降到中完整性,不依赖 explorer)。
                // 所以"记过无效"只跳过旧方法,新方法每次仍要试 —— 不然那些机器永远拿不回拖放。
                if (DeElevate.RelaunchKnownIneffective())
                {
                    try
                    {
                        AppLogger.Warn("本机记录过「复制外壳令牌降权」无效(账户本身是管理员,资源管理器也是高完整性):"
                            + "跳过旧方法,改试「把自己的令牌降到中完整性」…");
                    }
                    catch { }
                }
                else
                {
                    try { AppLogger.Warn("检测到以管理员权限运行 → 拖放会被 Windows(UIPI)拦截,正在以普通权限重新启动…"); } catch { }
                    if (DeElevate.TryRelaunchNormal())
                    {
                        try { AppLogger.Info("已启动普通权限实例,本(管理员)实例退出"); } catch { }
                        Exit();
                        return;
                    }
                    try { AppLogger.Warn("复制外壳令牌重启未成功 → 改试「把自己的令牌降到中完整性」"); } catch { }
                }
                // 新方法:降令牌完整性级别。降级不需要任何特权,内建 Administrator 账户同样适用。
                if (DeElevate.TryRelaunchAsMediumIntegrity())
                {
                    try { AppLogger.Info("已用中完整性令牌启动新实例(拖放可用),本(管理员)实例退出"); } catch { }
                    Exit();
                    return;
                }
                try { AppLogger.Warn("降权重启都未成功 → 继续以管理员运行;此时请用页面里的「添加文件」按钮,或复制文件后按 Ctrl+V"); } catch { }
            }
            else if (DeElevate.IsElevated() && DeElevate.HasFlag())
            {
                // 降权重启之后仍然是管理员 ⇒ 这台机器降权无效,记下来,下次别再白重启
                DeElevate.MarkRelaunchIneffective("降权重启后仍以管理员权限运行(账户与资源管理器同为高完整性)");
                try
                {
                    AppLogger.Warn("降权重启无效:重启之后仍然是管理员权限(账户本身是管理员账户)。"
                        + "已记住本机,下次启动不再白重启;拖放请改用页面上的「添加视频 / 添加图片」按钮。");
                }
                catch { }
            }
            else if (!DeElevate.IsElevated())
            {
                DeElevate.ClearIneffectiveMark();
                try { AppLogger.Info("权限自检:以普通用户权限运行 ✓(拖放可用)"); } catch { }
            }

            // ===== 单实例锁定(Mutex):只允许一个 ALH Pro 运行 =====
            // 第二次启动:尝试已有窗口(置前),本进程退出——杜绝多实例并存互相覆盖设置文件
            // (那正是"图片格式/码率记不住"的元凶;多个旧实例持续用默认值写盘)。
            bool createdNew;
            string mutexName = SingleInstanceMutexName();
            _singleInstance = new System.Threading.Mutex(true, mutexName, out createdNew);
            // 【降权的子实例】旧(管理员)实例可能还没来得及退出 → 多等一会儿再判定"已有实例",
            // 否则会出现"旧实例退出、新实例也自杀" = 程序不见了 ✗。
            if (!createdNew && DeElevate.HasFlag())
            {
                for (int i = 0; i < 40 && !createdNew; i++)
                {
                    System.Threading.Thread.Sleep(100);
                    try { _singleInstance.Dispose(); } catch { }
                    _singleInstance = new System.Threading.Mutex(true, mutexName, out createdNew);
                }
            }
            if (!createdNew)
            {
                StartupTrace("检测到已有实例在运行(Mutex 未创建成功)");
                bool shown = false;
                try
                {
                    // 找到已运行窗口:置前(设置前台 + 最小化还原)
                    // 【2026-11-02】只认「同一产品」的窗口 —— 免费版与 ALH Pro Max 的进程名都叫 ALHPro,
                    // 之前会把 Max 的窗口当成自己的置前(点免费版却弹出 Max)。
                    string selfProduct = "";
                    try { selfProduct = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath ?? "").ProductName ?? ""; } catch { }
                    string selfProcName = "ALHPro";
                    try { selfProcName = System.Diagnostics.Process.GetCurrentProcess().ProcessName; } catch { }
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName(selfProcName))
                    {
                        if (p.MainWindowHandle == IntPtr.Zero) continue;
                        try
                        {
                            var exePath = p.MainModule?.FileName;
                            if (string.IsNullOrEmpty(exePath)) continue;
                            var product = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).ProductName ?? "";
                            if (!string.Equals(product, selfProduct, StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        catch { continue; }   // 读不到别的进程的模块信息(权限/位数不同)就跳过,不冒险置前
                        Win32_SafeShowWindow(p.MainWindowHandle);
                        SetForegroundWindow(p.MainWindowHandle);
                        shown = true;
                        break;
                    }
                }
                catch { }
                if (shown)
                {
                    StartupTrace("已把已有窗口置前,本实例退出");
                }
                else
                {
                    // 【2026-10-04 加固】已有 ALHPro 进程但【一个窗口都没有】(上次启动卡在建窗口那一步,
                    // 或者窗口已销毁而进程没退干净)。旧逻辑此时直接 Environment.Exit(0) ——
                    // 用户看到的就是"双击了很多次、每次都没反应",而且每双击一次还多留一个无窗口进程。
                    // 这里明确告诉他发生了什么、怎么恢复。
                    StartupTrace("已有实例但没有窗口 → 提示用户结束进程后重试");
                    ShowNativeMessage(
                        "ALH Pro 已经在运行,但它没有可显示的窗口(上次启动可能没走完)。\n\n" +
                        "请打开「任务管理器」(Ctrl+Shift+Esc),切到「详细信息」页,结束所有 ALHPro.exe,然后重新双击本程序。\n\n" +
                        "也可以在「运行」(Win+R)里执行:taskkill /IM ALHPro.exe /F",
                        "ALH Pro 已经在运行", MB_ICONWARNING);
                }
                Environment.Exit(0);
                return;
            }
            // ===== 快速显示窗口:仅做窗口创建必需的同步工作,其余挪到后台/Activate 后 =====
            // (启动黑屏 1 秒的根源:窗口 Activate 前做了大量同步任务——日志/自检/清理/图标等,
            //  全部完成后才首帧渲染。下面只保留"显示窗口所必需"的,其余延迟执行。)
            AppLogger.LoadConfig();
            AppLogger.EnsureUtf8Bom();   // 旧日志转 UTF-8 BOM,修复中文乱码
            AppLogger.Info("========== 应用启动 ==========");

            window ??= new Window();
            // 系统标题栏(不扩展内容区):窗口由系统立刻绘制 → 无黑屏(流畅)。
            // 标题栏颜色:Win11 支持对系统标题栏着色(背景/按钮同深色),尽力设置,失败无碍。
            window.ExtendsContentIntoTitleBar = false;
            window.Title = "ALH Pro v" + UpdateChecker.CurrentVersion;
            MainWindow = window;
            bool closed = false;

            // 关闭窗口时:杀掉所有处理子进程(防止引擎孤儿)+ 清理裁剪/转码/临时文件
            // 【2026-09-16】CleanupTempDirs 内部自带「处理中整轮跳过」闸门(见该方法开头),关窗时不会
            // 再删掉后台线程正在用的 imgup_video_* —— 那种删法会让任务以一句 DirectoryNotFoundException 收场。
            window.Closed += (_, _) =>
            {
                closed = true;
                AppLogger.Info("========== 应用退出 ==========");
                EngineService.CleanupTempFiles();   // 清理本次运行注册的临时文件
                ActiveProcesses.KillAll();
                CroppedStorage.Clean();
                // 【审查 B9】不在 UI 线程做无界扫描/删除:限时(2 秒预算)后台清理,最多短等 0.5 秒,
                // 到点自动收尾;关窗卡死/误删正在使用文件的风险都由总时限与放行判据兜住。
                try
                {
                    var cleanupTask = CleanupTempDirsBoundedAsync(TimeSpan.FromSeconds(2));
                    cleanupTask.Wait(TimeSpan.FromMilliseconds(500));
                }
                catch { }
            };

            var rootFrame = new Frame { RequestedTheme = ElementTheme.Dark };
            rootFrame.NavigationFailed += OnNavigationFailed;
            LaunchSplash? splash = null;
            try
            {
                splash = new LaunchSplash();
                window.Content = splash;
            }
            catch (Exception ex)
            {
                // 启动画面资源不可用时仍走原来的主页构造和错误提示。
                splash = null;
                window.Content = rootFrame;
                AppLogger.Warn("跳过启动画面: " + ex.Message);
            }
            // ===== 窗口一次到位 → 显示(不先显示再跳位,避免"两个窗口/闪跳/乱置顶") =====
            // 恢复上次窗口大小/位置/最大化:挂在 WM_SHOWWINDOW 钩子上(与 WinUIEx 同款)——窗口显示流程
            // 开始的瞬间用 Win32 SetWindowPlacement 应用,WINDOWPLACEMENT 原生含最大化标志 + 还原矩形。
            // (实测:Activate 前应用会被系统显示流程重排,钩子时机才可靠。)
            try
            {
                _stateSubclass ??= WindowStateSubclassProc;
                SetWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(window), _stateSubclass, new IntPtr(1), IntPtr.Zero);
            }
            catch { }
            // 窗口外观(圆角/图标/标题栏深色):很快,在显示启动画面前设置，避免标题栏闪白
            try { ApplyRoundedCorners(WinRT.Interop.WindowNative.GetWindowHandle(window)); } catch { }
            try
            {
                var iconPath = Path.Combine(AppContext.BaseDirectory, "ALHPro.ico");
                if (File.Exists(iconPath)) window.AppWindow.SetIcon(iconPath);
            }
            catch { }
            try
            {
                var tb = window.AppWindow.TitleBar;
                var bg = Windows.UI.Color.FromArgb(255, 7, 8, 10);        // #07080A(与 AppBg 零色差)
                var btnBg = Windows.UI.Color.FromArgb(255, 7, 8, 10);
                var fg = Windows.UI.Color.FromArgb(255, 237, 241, 247);   // #EDF1F7
                var inactiveFg = Windows.UI.Color.FromArgb(255, 157, 168, 185);   // #9DA8B9(协调深黑)
                tb.BackgroundColor = bg;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = bg;
                tb.InactiveForegroundColor = inactiveFg;
                tb.ButtonBackgroundColor = btnBg;
                tb.ButtonForegroundColor = fg;
                tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 22, 26, 35);      // #161A23
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 31, 36, 48);    // #1F2430
                tb.ButtonPressedForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = btnBg;
                tb.ButtonInactiveForegroundColor = inactiveFg;
                // 关键:强制深色主题(系统默认主题可能是浅色 → 最小化/快照动画期间系统用浅色标题栏→ 顶部变白)
                // PreferredTheme=Dark 告诉系统"这是深色应用",最小化动画也用深色标题栏。
                try { window.AppWindow.TitleBar.PreferredTheme = Microsoft.UI.Windowing.TitleBarTheme.Dark; } catch { }
                // 应用级主题也强制深色(与背景/正文一致)
                try { ((FrameworkElement)window.Content).RequestedTheme = ElementTheme.Dark; } catch { }
                // 强制系统标题栏+F3键深色:PreferredTheme 之外再走 DWM 属性,修最小化/恢复时顶部闪白、三键偏移
                ForceDarkTitleBar(WinRT.Interop.WindowNative.GetWindowHandle(window));
            }
            catch { }

            string launchArguments = e.Arguments;
            window.Activate();
            StartupTrace("窗口已 Activate");
            if (splash != null)
            {
                try { await splash.WaitForFirstFrameAsync(); }
                catch (Exception ex) { AppLogger.Warn("启动画面渲染异常: " + ex.Message); }
                if (closed) return;
                window.Content = rootFrame;
            }

            StartupTrace("准备创建主界面(Navigate MainPage)");
            try
            {
                if (!rootFrame.Navigate(typeof(MainPage), launchArguments))
                    throw new InvalidOperationException("主界面导航未完成。");
                StartupTrace("主界面构造完成");
            }
            catch (Exception exNav)
            {
                try { AppLogger.Error("主界面(MainPage)构造失败", exNav); } catch { }
                try { WriteCrashDiagnostic(exNav); } catch { }
                StartupTrace("主界面构造失败: " + exNav.GetType().Name + " — " + exNav.Message);
                // 【2026-12-01】这类失败绝大多数不是"我们写错了界面",而是**安装目录里的文件不是同一批**:
                // 旧版本还在运行时装新版(占用中的文件被跳过)、下载/解压被截断、杀软把文件隔离成 0 字节。
                // 用户看到的只有一句"XAML parsing failed",退出诊断里连行号都没有 —— 完全无从下手。
                // 这里顺手做一次完整性自检,把"到底哪个文件不对"直接写进窗口和诊断日志。
                string integrityMsg = "";
                try
                {
                    var dir = AppContext.BaseDirectory;
                    var snapshot = AlhPro.Core.InstallIntegrity.Snapshot(dir,
                        AlhPro.Core.InstallIntegrity.ResourcesPri,
                        AlhPro.Core.InstallIntegrity.AppAssembly,
                        AlhPro.Core.InstallIntegrity.XamlRuntime);
                    var problems = AlhPro.Core.InstallIntegrity.Check(UpdateChecker.CurrentVersion, snapshot);
                    integrityMsg = AlhPro.Core.InstallIntegrity.Describe(problems);
                    // 无论自检有没有发现问题,都把探测到的事实写进日志(下次直接看这里就够)
                    var facts = string.Join(" / ", snapshot.Select(f => $"{f.Name}={f.Length:N0}B v{f.Version}"));
                    AppLogger.Info("安装完整性自检:" + (integrityMsg.Length > 0 ? integrityMsg : "未发现确定问题") + " | 事实:" + facts);
                }
                catch (Exception exChk)
                {
                    try { AppLogger.Warn("安装完整性自检本身失败:" + exChk.Message); } catch { }
                }
                try
                {
                    // 这一段是用户唯一能看到的线索,排版必须自己搭:
                    // 早先试过"一个大 TextBlock + \n",实测(2026-12-01 把 ALHPro.pri 打成 0 字节复现)
                    // 长句不换行、直接顶出窗口右边,用户还是看不清。所以拆成几个 TextBlock,套滚动条。
                    var hint = integrityMsg.Length > 0 ? integrityMsg : "安装目录里没发现缺文件,可能是界面文件与主程序版本不一致。";
                    var panel = new Microsoft.UI.Xaml.Controls.StackPanel
                    {
                        Margin = new Microsoft.UI.Xaml.Thickness(28, 24, 28, 24),
                        Spacing = 12,
                    };
                    void Add(string text, double size, double opacity = 1)
                    {
                        panel.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
                        {
                            Text = text,
                            FontSize = size,
                            Opacity = opacity,
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                            IsTextSelectionEnabled = true,   // 允许复制,方便用户贴给我们
                        });
                    }
                    Add("主界面加载失败(界面文件没能读出来)", 22);
                    Add("自检结果:" + hint, 14);
                    Add("怎么办:先把 ALH Pro 完全退出(任务栏右下角也要退掉),再用安装包覆盖安装一次。\n"
                        + "如果还不行,多半是安装包在下载 / 解压时被拦截或截断了,请重新下载安装包。", 14);
                    Add("诊断日志:%LOCALAPPDATA%\\ALHPro\\diagnostic.log", 12, 0.75);
                    Add("原始错误:" + exNav.Message, 12, 0.6);
                    rootFrame.Content = new Microsoft.UI.Xaml.Controls.ScrollViewer
                    {
                        Content = panel,
                        HorizontalScrollMode = Microsoft.UI.Xaml.Controls.ScrollMode.Disabled,
                        HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Disabled,
                        VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                    };
                }
                catch { }
            }
            // ===== 【2026-11-15】老式拖放兜底 ====
            // WinUI 的 OLE 拖放在提权窗口上会被 UIPI 整条掐断,部分壳还会用老式拖放源。
            // 这里再挂一条 WM_DROPFILES:能接住的那些,一样走页面导入,用户看不出差别。
            try
            {
                var hwndMain = WinRT.Interop.WindowNative.GetWindowHandle(window);
                var page = (window.Content as Frame)?.Content as MainPage;

                ShellDrop.FilesDropped += paths =>
                {
                    try
                    {
                        if (page is not null) _ = page.ImportFromShellAsync(paths);
                        else AppLogger.Warn("老式拖放收到文件,但主界面还没准备好:" + string.Join("|", paths));
                    }
                    catch (Exception ex) { AppLogger.Error("老式拖放转交页面失败", ex); }
                };
                ShellDrop.Attach(hwndMain);

                // 拖到 exe / 开始菜单 / 任务栏图标上打开时,路径走命令行 —— 第三种入口,任何权限下都可用。
                var startup = StartupFiles();
                if (startup.Length > 0 && page is not null)
                {
                    AppLogger.Info($"命令行带了 {startup.Length} 个文件 → 直接导入");
                    _ = page.ImportFromShellAsync(startup);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("装老式拖放失败", ex);
            }
            // ===== Activate 后的非关键启动任务:纯 IO 后台并行(日志清理/自检/临时文件清理) =====
            _ = System.Threading.Tasks.Task.Run((System.Action)(() =>
            {
                try { AppLogger.Cleanup(); } catch { }
                try { LogSystemDiagnostics(); } catch { }
                try { EngineService.CleanupTempFiles(); } catch { }   // 清理上次遗留临时文件
                // 【把临时残留清理挪到启动期 · 2026-09-16】以前只在关窗时清;关窗那次若撞上"正在处理"
                // 会被闸门整轮跳过(见 CleanupTempDirs),清理就再没有第二个时机了 → 残留会一路攒下去。
                // 启动期是最安全的清理时机:单实例 Mutex 已确保没有另一个实例在用同一批临时文件;
                // 被强杀/进程退出留下的 imgup_video_* 也只有在这里才清得掉(旧实现"关窗清理"永远碰不到它们)。
                try { CleanupTempDirs(); } catch { }
                try { VulkanCheck.LoadOrRun(); } catch { }             // Vulkan 自检(首次)
                try { CroppedStorage.Clean(); } catch { }              // 清理历史裁剪临时文件
            }));

            // ===== 窗口状态保存(WinUIEx 同款):Changed → 防抖 → GetWindowPlacement 缓存 + 落盘 =====
            // 注意:绝不在 Closed 里读 AppWindow.Size/Position——窗口销毁期间它返回异常值
            // (实测把正确位置覆盖成垃圾坐标,这正是"记不住位置"的根因)。
            _persistTimer = window.DispatcherQueue.CreateTimer();
            _persistTimer.Interval = TimeSpan.FromMilliseconds(500);
            _persistTimer.IsRepeating = false;
            _persistTimer.Tick += (_, _) => { try { SnapshotAndSaveWindowState(); } catch { } };

            window.AppWindow.Changed += (_, args) =>
            {
                if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
                {
                    _persistTimer.Stop();
                    _persistTimer.Start();   // 防抖:连续拖动只写一次
                }
            };
            window.Closed += (_, _) =>
            {
                // 只落盘防抖缓存的最近状态,绝不能在关闭时实时读窗口——窗口销毁流程(还原→挪位→最小化)
                // 会把 showCmd 和还原矩形污染成"退场值",这正是最大化恢复失效的原因。
                try { SaveWindowStateOnClose(); }
                catch { }
                // 【2026-11-09】正常关闭 ⇒ 这次启动没有在还原界面时崩掉,撤掉「还原中」标记
                try { ALHPro.Views.MainPage.ClearRestoreGuard(); }
                catch { }
            };
        }

        // ==================== 窗口状态记忆(WinUIEx 同款方案) ====================

        /// <summary>防抖定时器:窗口位置/尺寸/最大化变化后 500ms 才落盘,拖动不产生连续 IO。</summary>
        private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _persistTimer;
        /// <summary>最近一次取到的窗口放置(关闭时兜底落盘用,不读销毁中的 AppWindow)。</summary>
        private static WINDOWPLACEMENT _lastPlacement;
        private static bool _hasPlacement = false;

        /// <summary>窗口状态文件(JSON):{ "monitors":[[l,t,r,b],...], "placement":"base64(WINDOWPLACEMENT)" }。</summary>
        private static string StateFile => ParaPaths.SettingsFile("window-state.json");
        /// <summary>窗口显示瞬间恢复(WM_SHOWWINDOW 钩子回调):显示器布局与保存时一致才恢复;
        /// 不一致(拔了屏/分辨率变了)则跳过,窗口用系统默认——避免跑到已拔掉的屏上。</summary>
        private static void RestoreWindowStateAt(IntPtr hwnd)
        {
            try
            {
                if (!File.Exists(StateFile)) return;
                var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(StateFile));
                if (!json.RootElement.TryGetProperty("monitors", out var mEl) ||
                    !json.RootElement.TryGetProperty("placement", out var pEl)) return;

                List<(int L, int T, int R, int B)> saved = new();
                foreach (var mon in mEl.EnumerateArray())
                    saved.Add((mon[0].GetInt32(), mon[1].GetInt32(), mon[2].GetInt32(), mon[3].GetInt32()));

                // 显示器指纹:数量或任一矩形变化 → 不恢复(窗口可能跑到已拔掉的屏上)
                var now = GetMonitorFingerprint();
                if (now.Count != saved.Count) { AppLogger.Info($"窗口状态: 显示器布局变化({now.Count} vs {saved.Count}),不恢复"); return; }
                for (int i = 0; i < saved.Count; i++)
                {
                    if (now[i] != saved[i]) { AppLogger.Info("窗口状态: 显示器布局变化,不恢复"); return; }
                }

                var placementBytes = Convert.FromBase64String(pEl.GetString()!);
                IntPtr buf = Marshal.AllocHGlobal(placementBytes.Length);
                try
                {
                    Marshal.Copy(placementBytes, 0, buf, placementBytes.Length);
                    var wp = (WINDOWPLACEMENT)Marshal.PtrToStructure(buf, typeof(WINDOWPLACEMENT))!;

                    // 只接受 最大化/普通 两种(照 WinUIEx:最小化的"还原到最大化"统一还原为最大化)
                    const int SW_SHOWNORMAL = 1, SW_SHOWMAXIMIZED = 3;
                    const uint WPF_RESTORETOMAXIMIZED = 0x2;
                    if (wp.showCmd == 2 /*SW_SHOWMINIMIZED*/ && (wp.flags & (int)WPF_RESTORETOMAXIMIZED) != 0)
                        wp.showCmd = SW_SHOWMAXIMIZED;
                    else if (wp.showCmd != SW_SHOWMAXIMIZED)
                        wp.showCmd = SW_SHOWNORMAL;

                    wp.length = Marshal.SizeOf<WINDOWPLACEMENT>();
                    // 【修复 信息被压/缩放不对】恢复的物理尺寸可能来自不同 DPI(100%→125%)或不同分辨率屏:
                    // ① 按当前窗口 DPI 换算,保证【逻辑尺寸】与上次一致(不会在高 DPI 屏上被压小);
                    // ② 钳制到当前显示器工作区内(不会超出屏幕/跑到屏外)。最大化状态不调整(系统自动铺满)。
                    if (wp.showCmd != SW_SHOWMAXIMIZED)
                        ClampWindowPlacementToWorkArea(hwnd, ref wp);
                    bool ok = SetWindowPlacement(hwnd, ref wp);
                    _lastPlacement = wp; _hasPlacement = true;
                    AppLogger.Info($"窗口状态: 恢复 {wp.rcNormalPosition.L},{wp.rcNormalPosition.T} {wp.rcNormalPosition.R - wp.rcNormalPosition.L}x{wp.rcNormalPosition.B - wp.rcNormalPosition.T} showCmd={wp.showCmd} => {ok}");
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { AppLogger.Info("窗口状态: 恢复失败: " + ex.Message); }
        }

        /// <summary>把窗口放置钳制到当前显示器工作区,并按 DPI 保证最小逻辑尺寸。
        /// rcNormalPosition 是物理像素。若用户上次在 100% DPI 存了窗口大小,这次在 125% DPI 恢复:
        /// 物理尺寸不变 → 逻辑尺寸变小 → 内容被压。这里把【逻辑尺寸】保持在一个合理下限(1150×720),
        /// 避免界面信息被压缩/显示不全,同时确保窗口不超出屏幕工作区。</summary>
        private static void ClampWindowPlacementToWorkArea(IntPtr hwnd, ref WINDOWPLACEMENT wp)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd); if (dpi == 0) dpi = 96;
                double scale = dpi / 96.0;
                // 建议最小逻辑尺寸(防止界面被压小)
                double minLogicW = 1150, minLogicH = 720;
                // 当前物理尺寸 → 逻辑尺寸
                double logicW = (wp.rcNormalPosition.R - wp.rcNormalPosition.L) / scale;
                double logicH = (wp.rcNormalPosition.B - wp.rcNormalPosition.T) / scale;
                if (logicW < minLogicW) logicW = minLogicW;
                if (logicH < minLogicH) logicH = minLogicH;
                int wantW = (int)Math.Round(logicW * scale);
                int wantH = (int)Math.Round(logicH * scale);

                // 最近显示器工作区(物理像素)
                var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                GetMonitorInfo(mon, ref mi);
                int waW = mi.rcWork.R - mi.rcWork.L;
                int waH = mi.rcWork.B - mi.rcWork.T;
                if (waW <= 0 || waH <= 0) return;   // 无有效工作区,跳过
                // 尺寸钳制:下限=逻辑最小(换算成物理)但不超过工作区;上限=工作区
                int physMinW = (int)Math.Round(minLogicW * scale);
                int physMinH = (int)Math.Round(minLogicH * scale);
                int finalW = Math.Min(waW, Math.Max(wantW, Math.Min(physMinW, waW)));
                int finalH = Math.Min(waH, Math.Max(wantH, Math.Min(physMinH, waH)));

                // 保持左上角在屏幕内(平移到工作区内),避免恢复到屏外
                int x = wp.rcNormalPosition.L, y = wp.rcNormalPosition.T;
                if (x < mi.rcWork.L) x = mi.rcWork.L;
                if (y < mi.rcWork.T) y = mi.rcWork.T;
                if (x + finalW > mi.rcWork.R) x = Math.Max(mi.rcWork.L, mi.rcWork.R - finalW);
                if (y + finalH > mi.rcWork.B) y = Math.Max(mi.rcWork.T, mi.rcWork.B - finalH);

                wp.rcNormalPosition = new WP_RECT { L = x, T = y, R = x + finalW, B = y + finalH };
            }
            catch { /* 钳制失败保持原值 */ }
        }

        /// <summary>防抖定时器落盘:实时取当前窗口放置(更新缓存)+ 显示器指纹,写入文件。</summary>
        private static void SnapshotAndSaveWindowState()
        {
            if (MainWindow is null) return;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(MainWindow);
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref wp))
            {
                _lastPlacement = wp; _hasPlacement = true;
            }
            WriteWindowStateFile();
        }

        /// <summary>关闭兜底:只用防抖缓存的最近状态落盘,不实时读窗口(关闭流程会污染 showCmd/位置)。</summary>
        private static void SaveWindowStateOnClose()
        {
            if (_hasPlacement) WriteWindowStateFile();
        }

        /// <summary>把缓存的窗口放置 + 显示器布局指纹写入状态文件。</summary>
        private static void WriteWindowStateFile()
        {
            if (!_hasPlacement) return;
            var json = new System.Text.StringBuilder("{\"monitors\":[");
            var fingers = GetMonitorFingerprint();
            for (int i = 0; i < fingers.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append($"[{fingers[i].L},{fingers[i].T},{fingers[i].R},{fingers[i].B}]");
            }
            int size = Marshal.SizeOf<WINDOWPLACEMENT>();
            byte[] bytes = new byte[size];
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(_lastPlacement, buf, false);
                Marshal.Copy(buf, bytes, 0, size);
            }
            finally { Marshal.FreeHGlobal(buf); }
            json.Append("],\"placement\":\"" + Convert.ToBase64String(bytes) + "\"}");

            var dir = Path.GetDirectoryName(StateFile)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(StateFile, json.ToString());
        }

        /// <summary>【2026-11-15】启动参数里带的文件(把视频拖到 exe / 开始菜单 / 任务栏图标上打开时就有)。
        /// 只认真实存在的文件,目录与开关参数一律忽略。</summary>
        private static string[] StartupFiles()
        {
            try
            {
                var all = Environment.GetCommandLineArgs();
                if (all.Length <= 1) return Array.Empty<string>();
                var list = new System.Collections.Generic.List<string>();
                for (int i = 1; i < all.Length; i++)
                {
                    var a = all[i];
                    if (string.IsNullOrWhiteSpace(a) || a.StartsWith("-") || a.StartsWith("/")) continue;
                    try { if (System.IO.File.Exists(a)) list.Add(a); } catch { }
                }
                return list.ToArray();
            }
            catch { return Array.Empty<string>(); }
        }

        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            // 页面加载失败(XAML 解析/构造异常,如之前视频页 ContextFlyout 进程退出):
            // 记录完整堆栈,不裸抛(裸抛=直接启动即退出,用户毫无头绪)
            try { AppLogger.Error($"页面加载失败:{e.SourcePageType?.FullName ?? "?"} HRESULT=0x{e.Exception?.HResult:X8}", e.Exception); } catch { }
            var root = MainWindow?.Content?.XamlRoot;   // Navigate 可能在 Activate 前执行,XamlRoot 可能为 null
            if (root == null)
            {
                try
                {
                    AppLogger.Warn($"页面加载失败(窗口未就绪,未弹窗提示,仅日志):{e.SourcePageType?.FullName}");
                }
                catch { }
                return;
            }
            try
            {
                var dlg = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "页面加载失败",
                    Content = $"无法加载页面 {e.SourcePageType?.FullName}\n已记录到诊断日志,请重启应用重试。\n\n{e.Exception?.Message}",
                    CloseButtonText = "确定",
                    XamlRoot = root,
                };
                // 【2026-10-16】走串行闸门:页面加载失败往往正撞在启动公告/须知上,
                // 旧写法 fire-and-forget 抛出的 COMException 没人接 ⇒ 用户看不到任何提示。
                _ = ALHPro.SafeDialog.ShowAsync(dlg, "页面加载失败");
            }
            catch { }
        }
    }
}
