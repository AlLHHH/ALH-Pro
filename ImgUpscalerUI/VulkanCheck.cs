// VulkanCheck.cs — 首次启动后台自检:实测引擎能否用 GPU(Vulkan)加速。
// 方法:拿 waifu2x 引擎跑一张 1×1 测试图(设备 -g 0),能出图 = GPU Vulkan 可用;
// 顺带解析引擎启动时打印的 Vulkan 设备列表(名称),生成给用户看的友好报告。
// 结果缓存到 AppSettings(报告文本),只在首次启动执行一次,之后直接读缓存。
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ALHPro;

public static class VulkanCheck
{
    /// <summary>是否已完成自检(进程内标记,避免重复跑)。</summary>
    public static bool Done { get; private set; }

    /// <summary>检测结果:是否有可用的 GPU(Vulkan)。</summary>
    public static bool GpuAvailable { get; private set; }

    /// <summary>自检是否**已经给出结论**(引擎枚举跑完 / 引擎缺失 / 探测异常都算)。
    /// 【为什么需要它 · 2026-10-17 用户真机 RTX 4060 Laptop】`Done` 在探测**进入时**就置位,而枚举结果要
    /// 几秒后才填 ⇒ 那段时间 `Done == true &amp;&amp; GpuAvailable == false`,旧判据 `Done &amp;&amp; !GpuAvailable`
    /// 把"还不知道"读成了"确定没有 GPU":日志里 00:32:07 报「检测到设备配置较低(未检测到可用 GPU(Vulkan))」,
    /// **同一秒**又写着「补枚举成功,枚举到 1 个 Vulkan 设备」「GPU 引擎可用(Vulkan 设备枚举成功)」——
    /// 8GB 显存、nvidia-smi 空闲 7GB 的机器被说成低配。判"没有 GPU"一律用 <see cref="NoGpuDetected"/>。</summary>
    public static bool ProbeConcluded { get; private set; }

    /// <summary>**唯一判据**:确定没有可用 GPU(Vulkan)。只有自检给出结论、且结论是"不可用"才为真;
    /// Unknown(探测进行中 / 缓存里只有旧结论)一律 false —— 没有结论就不许说用户没有显卡。</summary>
    public static bool NoGpuDetected => ProbeConcluded && !GpuAvailable;

    /// <summary>**面向用户的"这台机器没有可用的计算设备"** = Vulkan 不可用 **且** DirectML 也不可用。
    /// 【2026-11-14 用户真机 RTX 5060 Laptop】显卡驱动在使用中途升到 32.0.16.1714 后没重启,Vulkan 引擎枚举为 0、
    /// libplacebo 报 VK_ERROR_INCOMPATIBLE_DRIVER,而 DirectML 建会话成功(DML探测首可用=#0)。
    /// 用 <see cref="NoGpuDetected"/> 直接说"没有 GPU/将用 CPU"是假话 —— ONNX(DirectML) 明明还能 GPU 加速。
    /// 判 ncnn 风险(补帧引擎选择)仍用 NoGpuDetected,那才真是 Vulkan 语义。</summary>
    public static bool NoComputeDeviceDetected => NoGpuDetected && !DmlAvailable();

    /// <summary>这台机器**过去某次**真的枚举到过 Vulkan 设备(跨会话记住;只有用户手动点「重新检测」才会清掉)。
    /// 用来兜住"这次探测失败"的反例:跑过 GPU 的机器这次没枚举到,只当"暂时不知道",
    /// 不说没有显卡、也不弹低配卡片(2026-10-17 用户真机要求)。
    /// 注意:用户说"重新检测就是要重新检测" —— 手动重检必须真的从头测,所以 <see cref="Recheck"/> 里会清掉它,
    /// 测完是什么就报什么;这里只在**自动**探测(启动/后台补测)失败时当保险用。</summary>
    public static bool GpuEverConfirmed => AppSettings.GpuEverConfirmed;

    /// <summary>友好报告(给用户看:当前设备 + 会有什么问题 + 建议)。
    /// 手动复查在途时返回空串：旧报告不能冒充本次最新结果；探测收尾后（含本次失败报告）恢复可见。</summary>
    private static volatile string _report = "";
    public static string Report
    {
        get => IsRechecking ? "" : _report;
        private set => _report = value ?? "";
    }

    /// <summary>引擎实际枚举到的 Vulkan 设备(编号+名称)——与注册表顺序可能不同,是"真实序号"。
    /// MainPage 启动自检用它自动纠正计算设备编号。</summary>
    public static System.Collections.Generic.List<(int Id, string Name)> Devices { get; } = new();

    /// <summary>找 waifu2x 引擎路径(与 EngineService 同一目录布局)。</summary>
    private static string? FindWaifu2x()
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "engines", "waifu2x");
            if (!Directory.Exists(dir)) return null;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var exe = Path.Combine(sub, "waifu2x-ncnn-vulkan.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        catch { }
        return null;
    }

    /// <summary>枚举并发保护:启动自检 / DML 探测兜底 / Recheck 会从不同线程拉起 RunOnce。
    /// 以前没有锁,两个线程会互踩 <see cref="Devices"/> 的 Clear()/AddRange(),
    /// 出现"一张卡都枚举不到"的空窗口 —— 正是 2026-10-02 让 DML 探测拿空表去猜编号的土壤。</summary>
    private static readonly object _runLock = new();

    /// <summary>手动复查单飞协调器：多次并发调用共用同一在途 Task，完成通知与失败收尾都在此统一兜底。</summary>
    private static readonly AlhPro.Core.DeviceRecheckCoordinator _recheckCoordinator = new();

    /// <summary>每次手动复查收尾（含失败）后递增，供等待中的自动探测判断"已经有一份更新结果"。</summary>
    private static long _manualCompletionVersion;

    /// <summary>每次探测核心（RunOnceCore）结束（含失败）后递增，避免 ReProbe 等待期间重复再跑一轮。</summary>
    private static long _probeCompletionVersion;

    /// <summary>最近一次探测是否属于"过程失败"（缺引擎/探测异常），而不是"引擎枚举后确证无 GPU"。</summary>
    private static volatile bool _lastProbeFailed;

    /// <summary>最近一次过程失败的异常，供可等待调用者拿到真实报错原因（报告文本里也保留同一证据）。</summary>
    private static Exception? _lastProbeFailure;

    /// <summary>最近一次"补枚举"尝试的 TickCount64,10 秒内不重复拉起引擎(无 GPU 机器不至于每次都跑一遍)。</summary>
    private static long _lastEnsureTicks;

    /// <summary>本进程内是否真的跑过一次引擎设备枚举(用于区分"没跑过"与"跑过但没有设备"——
    /// 后者不该被反复重试,否则无 GPU 机器每次调用都会再拉起一个引擎进程)。</summary>
    private static volatile bool _engineRan;

    /// <summary>
    /// 确保设备表 <see cref="Devices"/> 已填充(返回 true = 有内容)。
    /// 已有内容立即返回;否则现场补一次枚举并最多等 <paramref name="timeoutMs"/> 毫秒。
    ///
    /// 【为什么需要它】缓存命中时 <see cref="LoadOrRun"/> 只回填 GpuAvailable/Report,
    /// Devices 一直是空的;而设备映射 / DirectML 探测只认 Devices ——
    /// 空表会让"设置里存的旧编号"被当作合法 DirectML 设备号(2026-10-02 事故的入口)。
    /// </summary>
    public static bool EnsureEnumerated(int timeoutMs = 1500)
    {
        if (Devices.Count > 0) return true;

        // 已经在本线程的枚举过程里(Monitor 可重入):不能再往里套一层枚举,直接如实回答。
        if (System.Threading.Monitor.IsEntered(_runLock)) return Devices.Count > 0;

        long now = Environment.TickCount64;
        if (!_engineRan && now - System.Threading.Interlocked.Read(ref _lastEnsureTicks) > 10_000)
        {
            System.Threading.Interlocked.Exchange(ref _lastEnsureTicks, now);
            try { AppLogger.Info("Vulkan 自检:设备表为空(缓存命中或尚未枚举),现场补一次引擎设备枚举"); } catch { }
            long seenProbe = System.Threading.Interlocked.Read(ref _probeCompletionVersion);
            long seenManual = System.Threading.Interlocked.Read(ref _manualCompletionVersion);
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    lock (_runLock)
                    {
                        // 手动复查进行中/将要开始，或等待期间已完成了一轮探测：不插队清结论位，直接复用更新结果。
                        if (Devices.Count > 0 || IsRechecking) return;
                        if (System.Threading.Interlocked.Read(ref _probeCompletionVersion) != seenProbe
                            || System.Threading.Interlocked.Read(ref _manualCompletionVersion) != seenManual) return;
                        try { Done = false; ProbeConcluded = false; RunOnce(); } catch { }
                    }
                }
                catch { }
            });
        }

        var sw = Stopwatch.StartNew();
        while (Devices.Count == 0 && sw.ElapsedMilliseconds < timeoutMs)
            System.Threading.Thread.Sleep(40);

        try
        {
            if (Devices.Count > 0) AppLogger.Info($"Vulkan 自检:补枚举成功,枚举到 {Devices.Count} 个 Vulkan 设备");
            else AppLogger.Warn("⚠ Vulkan 自检:补枚举后仍未枚举到任何 Vulkan 设备(显卡被禁用/驱动异常/引擎不支持)");
        }
        catch { }
        return Devices.Count > 0;
    }

    /// <summary>后台执行自检(启动时调用一次;结果写入 AppSettings 缓存)。</summary>
    public static void RunOnce()
    {
        // 手动复查在途时等它结束并复用结果，避免与它的清缓存/Devices 复位并发。
        // 已持有 _runLock 的补枚举/轻量重试内层调用不能等自己，直接按既有流程执行。
        if (!System.Threading.Monitor.IsEntered(_runLock) && IsRechecking)
        {
            _recheckCoordinator.WaitIfRunning();
            return;
        }
        lock (_runLock)
        {
            if (Done) return;
            Done = true;
            RunOnceCore();
        }
    }

    /// <summary>自检主体(调用方须已持有 _runLock 并已把 Done 置位)。
    /// 【结论标志】<see cref="ProbeConcluded"/> 进入时清零、**任何出口**(引擎缺失的提前 return / 正常结束 /
    /// 探测异常)都在 finally 里置位 ⇒ 界面读到"没结论"时不会把用户冤枉成无显卡。</summary>
    private static void RunOnceCore()
    {
        _engineRan = true;
        ProbeConcluded = false;
        _lastProbeFailed = false;
        _lastProbeFailure = null;
        try { RunOnceCoreInner(); }
        catch (Exception ex)
        {
            // 最外层兜底：即便 BuildReport/记录路径本身抛异常，也要留下本次失败报告（不能保留旧成功报告）。
            GpuAvailable = false;
            _lastProbeFailed = true;
            _lastProbeFailure = ex;
            try
            {
                Report = BuildReport(false, new System.Collections.Generic.List<(int, string)>(), "检测过程出错: " + ex.Message);
            }
            catch
            {
                _report = "设备自检报告\n结论:❌ 检测异常:无法确定本机能否正常运行,请更新显卡驱动后重新检测,或到窗口右下角导出诊断包反馈。\n"
                    + "计算设备:检测过程出现异常(" + ex.Message + ")\n"
                    + "可用性:GPU 加速暂不可用,建议使用 CPU(软件计算)稳妥处理\n"
                    + "建议:使用 CPU(软件计算)处理,最稳妥";
            }
        }
        finally { ProbeConcluded = true; }
        System.Threading.Interlocked.Increment(ref _probeCompletionVersion);
    }

    /// <summary>真正的探测过程(退出路径见 <see cref="RunOnceCore"/>)。</summary>
    private static void RunOnceCoreInner()
    {
        try
        {
            var exe = FindWaifu2x();
            if (exe == null)
            {
                GpuAvailable = false;
                _lastProbeFailed = true;
                _lastProbeFailure = new InvalidOperationException("未找到 waifu2x 引擎,无法检测 GPU 加速支持");
                Report = BuildReport(false, new System.Collections.Generic.List<(int, string)>(), "未找到 waifu2x 引擎,无法检测 GPU 加速支持");
                Cache();
                return;
            }
            // 生成 1×1 测试图(纯色 PNG):优先 GDI+;个别系统 GDI+ 抛异常(真机:0x800A01FF
            // "A generic error occurred in GDI+")会影响测试图生成——用内置 PNG 兜底,不因此误判"无 GPU"。
            var testPng = Path.Combine(EngineService.TempRoot, $"imgup_vk_{Guid.NewGuid():N}.png");
            var outPng = Path.Combine(EngineService.TempRoot, $"imgup_vkout_{Guid.NewGuid():N}.png");
            try
            {
                try
                {
                    using (var bmp = new System.Drawing.Bitmap(1, 1))
                    {
                        bmp.SetPixel(0, 0, System.Drawing.Color.Red);
                        bmp.Save(testPng, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                catch
                {
                    // GDI+ 异常兜底:内置 1×1 PNG(base64,与 GDI+ 无关,引擎照样能解码)
                    AppLogger.Warn("⚠ GPU 自检:GDI+ 生成测试图失败,已用内置测试图兜底(不影响检测)");
                    File.WriteAllBytes(testPng, Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
                }
                // 引擎启动会打印 Vulkan 设备列表(形如 "[0 NVIDIA GeForce RTX 4060 Laptop GPU]  queueC=..."),
                // 解析出引擎实际识别的 GPU(编号+名称),比注册表顺序更真实。
                // 判定关键:引擎能枚举到 Vulkan 设备 = 有 GPU 可用;不要求某个具体编号出图成功
                // (多卡/AMD 机器编号可能错位,-g 0 失败不代表没 GPU,只是没选对编号)。
                var devices = new System.Collections.Generic.List<(int Id, string Name)>();
                // 第一次 -g 0 通常就能打印全部设备列表(引擎启动即枚举,读到即返回,0.2 秒级);
                var output = RunEngine(exe, testPng, outPng, 0, out _, out bool timedOut0);
                ParseDevices(output, devices);
                if (devices.Count == 0 && timedOut0)
                {
                    // 首次启动遇杀软冷扫描/高负载超时：再给 -g 0 一次机会（热缓存后通常 <1s 完成），不再盲目扫 1..3 白等 30 秒
                    var retryOut = RunEngine(exe, testPng, outPng, 0, out _, out _);
                    ParseDevices(retryOut, devices);
                }
                else if (devices.Count == 0)
                {
                    // 非超时快速退出却没枚举到设备:再试 1~3 号(多卡/编号靠后),仍无才判无 GPU。
                    for (int i = 1; i <= 3 && devices.Count == 0; i++)
                    {
                        var o2 = RunEngine(exe, testPng, outPng, i, out _, out bool timedOutI);
                        ParseDevices(o2, devices);
                        if (timedOutI) break;
                    }
                }
                // D3D12 转译层设备(名字形如 "Microsoft Direct3D12 (NVIDIA ...)"):编号夹在原生设备中间、
                // 名字又像独显,用户和推荐算法都会选中;但经其计算的补帧/超分输出是无效画面(真机实测)。
                // 从设备表整体剔除 → 下拉/推荐/-g 全部不再可达。剔除前留痕,诊断包仍能看出"有转译层、剔了哪几个"。
                var translated = devices.Where(d => AlhPro.Core.GpuName.IsD3D12Translation(d.Name)).ToList();
                if (translated.Count > 0)
                {
                    AppLogger.Warn("⚠ 引擎枚举到 D3D12 转译层 Vulkan 设备:"
                        + string.Join(" / ", translated.Select(d => $"#{d.Id} {d.Name}"))
                        + " ——经其计算的补帧/超分输出为无效画面,已排除;同卡原生 Vulkan 设备仍可选");
                    devices.RemoveAll(d => AlhPro.Core.GpuName.IsD3D12Translation(d.Name));
                }
                // 引擎枚举到 Vulkan 设备即认为有 GPU(编号对错是另一回事,用户可在设置里换)
                GpuAvailable = devices.Count > 0;
                // 【修复】把引擎真实枚举的设备表同步到静态 Devices。之前只写入局部 devices(供报告),
                // 静态 Devices 恒为空 → MainPage 的 BuildGpuLabels 回退到注册表顺序;在 AMD 核显+NVIDIA 独显
                // 双卡机上,注册表顺序与引擎真实 -g 编号颠倒(“GPU 1 · NVIDIA”实际跑核显)。同步后下拉/报告/引擎一致。
                Devices.Clear();
                if (devices.Count > 0) Devices.AddRange(devices);
                Report = BuildReport(GpuAvailable, devices, "");
            }
            finally
            {
                try { File.Delete(testPng); } catch { }
                try { File.Delete(outPng); } catch { }
            }
        }
        catch (Exception ex)
        {
            GpuAvailable = false;
            _lastProbeFailed = true;
            _lastProbeFailure = ex;
            Report = BuildReport(false, new System.Collections.Generic.List<(int, string)>(), "检测过程出错: " + ex.Message);
        }
        Cache();
    }

    /// <summary>跑一次引擎;只要引擎打印出 Vulkan 设备列表(形如 "[0 NVIDIA ...]  queueC=")即成功,
    /// 立即结束进程返回(检测只需要设备枚举,不等它处理完——首次 Vulkan 初始化可能很慢)。
    /// 返回引擎 stdout/stderr 全文(含设备列表)。</summary>
    private static string RunEngine(string exe, string input, string output, int gpuId, out bool ok, out bool timedOut)
    {
        ok = false;
        timedOut = false;
        var sb = new StringBuilder();
        bool started = false;
        try
        {
            try { File.Delete(output); } catch { }
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"-i \"{input}\" -o \"{output}\" -s 2 -n 0 -g {gpuId} -t 64",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ".",
            };
            using var p = App.ActiveProcesses.Start(psi);
            if (p == null) throw new InvalidOperationException("引擎进程未能启动");
            started = true;
            // 逐行读输出;发现设备列表行(引擎启动即打印)立即结束,不等处理完
            var deviceSeen = false;
            object sync = new object();
            var outTask = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string? line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        lock (sync) sb.AppendLine(line);
                        if (line.Contains("queueC=", StringComparison.Ordinal))
                            lock (sync) deviceSeen = true;
                    }
                }
                catch { /* 进程被杀后流关闭,忽略 */ }
            });
            var errTask = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string? line;
                    while ((line = p.StandardError.ReadLine()) != null)
                    {
                        lock (sync) sb.AppendLine(line);
                        if (line.Contains("queueC=", StringComparison.Ordinal))
                            lock (sync) deviceSeen = true;
                    }
                }
                catch { /* 进程被杀后流关闭,忽略 */ }
            });
            // 等设备列表出现(正常机 0.2~1 秒看到 queueC= 即杀进程返回,零额外耗时);
            // 放宽超时至 10 秒以兼容刚安装/升级后杀软首次扫描或系统高负载冷启动,避免 4 秒腰斩误判无 Vulkan。
            var deadline = DateTime.UtcNow.AddSeconds(10);
            bool seen;
            lock (sync) seen = deviceSeen;
            while (!seen && DateTime.UtcNow < deadline && !p.HasExited)
            {
                System.Threading.Thread.Sleep(40);
                lock (sync) seen = deviceSeen;
            }
            if (!seen && !p.HasExited) timedOut = true;
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { outTask.Wait(1000); errTask.Wait(1000); } catch { }
            ok = deviceSeen;   // 只要枚举到设备列表 = 有 GPU(Vulkan 可用)
        }
        catch (Exception ex) when (!started)
        {
            // 引擎启动本身失败（被拦截/文件损坏/缺少依赖）属于探测过程失败，不能伪装成"确证无 GPU"。
            throw new InvalidOperationException("无法启动 waifu2x 引擎进行 GPU 检测: " + ex.Message, ex);
        }
        catch { }
        return sb.ToString();
    }

    /// <summary>从引擎输出解析 Vulkan 设备列表:"[N 名称]  queueC=..."。</summary>
    private static void ParseDevices(string output,
        System.Collections.Generic.List<(int Id, string Name)> devices)
    {
        try
        {
            var re = new Regex(@"\[(\d+)\s+([^\]]+?)\]\s+queue", RegexOptions.Compiled);
            foreach (Match m in re.Matches(output))
            {
                if (int.TryParse(m.Groups[1].Value, out var id))
                {
                    var name = m.Groups[2].Value.Trim();
                    // 加固:过滤虚拟显示适配器/远程虚拟显卡(OrayIddDriver/GameViewer/基本显示 等),
                    // 它们无 Vulkan 计算能力,某些场景引擎可能枚举到,但绝不能当作"可用的计算卡"推荐。
                    // 用与 GpuInfo 相同的虚拟设备关键字过滤,保证与注册表枚举口径一致。
                    if (name.Length > 0 && !devices.Exists(d => d.Name == name) && !GpuInfo.IsVirtual(name))
                        devices.Add((id, name));
                }
            }
        }
        catch { }
    }

    /// <summary>识别 NVIDIA 显卡架构类别(用于针对性报告,而非笼统"N卡")。
    /// 基于型号字符串判断:50系=Blackwell,40系=Ada,30系=Ampere,20/16系=Turing,
    /// GTX 6/7/8/9/10系=老GTX,Quadro/RTX A/TITAN=专业卡。未知(Tesla/其他)返回 "unknown"。</summary>
    private static string NvidiaArch(string name)
    {
        if (name.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TITAN", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RTX A", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Tesla", StringComparison.OrdinalIgnoreCase)
            // 原先这里写的是 name.Contains("A[0-9]{2,4}") —— 把正则当字面量比,永远不成立,
            // A100/A40 这类数据中心卡一路落到 "unknown"(报告里什么架构都不提)。
            || Regex.IsMatch(name, @"\bA\d{2,4}\b", RegexOptions.IgnoreCase))
            return "pro";
        // Blackwell 判定复用已单测的 AlhPro.Core.GpuName,不再各写一份正则:
        // 原先的 RTX\s*5[0-9]{2} 把 "RTX 5000 Ada"/"RTX 5880 Ada" 一起吞成 50 系,
        // 于是自检报告对这些卡谎称"已自动改用 ONNX DirectML 稳定路线"——
        // 而真正决定路由的 EngineService.IsBlackwellGpu 判它们不是 50 系、照走 ncnn。
        // 报告与实际行为互相矛盾,用户照报告排查会完全跑偏。
        if (AlhPro.Core.GpuName.IsBlackwell(name)) return "blackwell";   // 50系
        // 工作站卡不一定带 Quadro/RTX A 字样("NVIDIA RTX 5000 Ada Generation" 就是),
        // 上面修掉 Blackwell 误判后它们会一路落到 "unknown"(报告里对自己的显卡一言不发)。
        // 判据:没有 GeForce 这个消费级标记 + 名字里直接写了架构代号。
        // 必须排在 Blackwell 判定之后 —— 真是 50 系的卡,"有进程退出风险"比"是专业卡"重要得多。
        if (!name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(name, @"\b(Ada|Ampere|Turing|Hopper|Pascal|Volta)\b", RegexOptions.IgnoreCase))
            return "pro";
        if (Regex.IsMatch(name, @"RTX\s*4[0-9]{2}", RegexOptions.IgnoreCase)) return "ada";         // 40系
        if (Regex.IsMatch(name, @"RTX\s*3[0-9]{2}", RegexOptions.IgnoreCase)) return "ampere";     // 30系
        if (Regex.IsMatch(name, @"RTX\s*2[0-9]{2}", RegexOptions.IgnoreCase)) return "turing";     // 20系
        if (Regex.IsMatch(name, @"GTX\s*16[0-9]{2}", RegexOptions.IgnoreCase)) return "turing";    // 16系(图灵)
        // 【GTX 10 系必须与"真·老卡"分开(2026-09-12 自检)】原来一条正则把 (6|7|8|9|10) 都归成 oldgtx,
        // 于是自检报告对 GTX 1050/1060/1070/1080 用户说"可能不支持完整 GPU 加速,遇到提示错误请改用 CPU" —— 说反了:
        // Pascal(Vulkan 1.2/1.3、DX12 齐备,驱动至今仍在维护)用 ncnn-Vulkan 完全能跑,只是算力比新卡低、显存 3~6GB。
        // 真正 GPU 加速可能不完整的是 Kepler/Maxwell(GTX 600/700/900 系,驱动已停更、显存 2~4GB)。
        if (Regex.IsMatch(name, @"GTX\s*10[0-9]{2}", RegexOptions.IgnoreCase)) return "pascal";   // GTX 10 系(Pascal)
        if (Regex.IsMatch(name, @"GTX\s*(6|7|8|9)[0-9]{2}", RegexOptions.IgnoreCase)) return "oldgtx";  // GTX 600/700/800/900 系
        if (name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)) return "nvidia";          // 其他GeForce
        return "unknown";
    }

    /// <summary>识别设备类型(用于报告:独显/核显/无独显)。返回 "nvidia"|"amd"|"intel_igpu"|"intel_arc"|"other"。</summary>
    private static string CardKind(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "other";
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TITAN", StringComparison.OrdinalIgnoreCase))
            return "nvidia";
        if (name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            // AMD 核显:无独显型号(Graphics 结尾/无 RX 数字)或 APU 核显(680M/780M 等)
            if (name.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(name, @"Radeon(\(TM\))?\s*(?:[3-9]\d{2}M|1\d{2}M)", RegexOptions.IgnoreCase))
                return "amd_igpu";
            return "amd";
        }
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase)) return "intel_arc";
            return "intel_igpu";   // UHD/Iris/HD Graphics 一律核显
        }
        return "other";
    }

    /// <summary>收集当前活跃的注册表显卡名（剔除已拔除的历史换卡幽灵残余），并附带引擎/DXGI/SetupAPI 辅助表。</summary>
    private static System.Collections.Generic.List<string> GetActiveRegistryNames(
        System.Collections.Generic.IReadOnlyList<string>? rawRegNames = null,
        System.Collections.Generic.IReadOnlyList<string>? engineNames = null,
        System.Collections.Generic.IReadOnlyList<string>? dxgiNames = null)
    {
        var raw = rawRegNames ?? GpuInfo.GetAdapterNames();
        var eng = engineNames ?? ALHPro.VulkanCheck.Devices.Select(d => d.Name).ToList();
        System.Collections.Generic.List<string> dxgi;
        if (dxgiNames != null) dxgi = new System.Collections.Generic.List<string>(dxgiNames);
        else
        {
            dxgi = new System.Collections.Generic.List<string>();
            try { foreach (var a in EngineService.HardwareDxgiAdapters()) dxgi.Add(a.Name); } catch { }
        }
        var present = new System.Collections.Generic.List<string>();
        try { foreach (var a in GpuStatusProbe.Query()) present.Add(a.Name); } catch { }
        return AlhPro.Core.GpuVisibility.FilterActiveRegistryNames(raw, present, eng, dxgi);
    }

    /// <summary>判断本机【主独立显卡】驱动是否过旧(会有硬件加速不可用/性能退化)。基于注册表驱动版本
    /// (NVIDIA/AMD/Intel 都能读到)。返回 true 且 out 给出可读提示。阈值保守,避免误伤:
    /// NVIDIA:硬编(nvenc)需 ≥610.00;AMD:Vulkan 需较新;Intel Arc:需较新。</summary>
    private static bool DriverTooOld(out string hint)
    {
        hint = "";
        try
        {
            var names = GpuInfo.GetAdapterNames();
            var vers = GpuInfo.GetDriverVersions();
            if (names.Count == 0 || names.Count != vers.Count) return false;
            var active = GetActiveRegistryNames(names);
            for (int i = 0; i < names.Count; i++)
            {
                var n = names[i];
                var v = vers[i];
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (active.Count > 0 && !AlhPro.Core.GpuVisibility.ContainsName(active, n)) continue;
                if (n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                {
                    // 注册表驱动形如 32.0.15.6070 → 对外 560.70。阈值保守(仅提示很旧的驱动,避免误伤正常机器):
                    // 真正会给 nvenc/ONNX 带来问题的老驱动,通常对外 < 460(如 2022 年前的 46x 系)。
                    double? branch = ParseNvidiaBranch(v);
                    if (branch.HasValue && branch.Value < 460.0)
                    {
                        hint = $"{n} 驱动 {branch.Value:0.00}";
                        return true;
                    }
                }
                else if (n.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("AMD", StringComparison.OrdinalIgnoreCase))
                {
                    // AMD 独显:老驱动 Vulkan 兼容差,低于 23.x 提示(保守,避免误报)
                    double? maj = ParseFirstSegment(v);
                    if (maj.HasValue && maj.Value < 23.0)
                    {
                        hint = $"{n} 驱动 {v}";
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>NVIDIA 驱动注册表版本(如 32.0.15.6070 / 27.21.14.5671)→ 对外分支号(如 560.70 / 456.71)。
    /// 规则收口在 <see cref="AlhPro.Core.GpuName.ParseNvidiaDriverBranch"/>（覆盖 3xx/4xx/5xx/6xx 全分支，有单测）。</summary>
    private static double? ParseNvidiaBranch(string ver)
        => AlhPro.Core.GpuName.ParseNvidiaDriverBranch(ver);

    /// <summary>取版本字符串首段数字(如 "23.3.1" → 23;AMD 老驱动判断用)。</summary>
    private static double? ParseFirstSegment(string ver)
    {
        var m = Regex.Match(ver, @"(\d+(?:\.\d+)?)");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : (double?)null;
    }

    /// <summary>判断本机是否存在"偶发/有全黑画面风险"的显卡(基于多年诊断包经验):
    /// AMD 独显(补帧间歇 1帧)、RTX 50系(Blackwell ncnn 崩)、老 GTX(6/7/8/9/10 系 Vulkan 支持不全)、纯核显(共享显存高倍易不足)。
    /// 返回 true 且 out 给出可读提示;无则 false(可能是稳的 N 卡 20/30/40 系)。</summary>
    private static bool HasRiskyGpu(out string msg)
    {
        msg = "";
        string? risky = null;   // 记录第一个命中的风险描述
        try
        {
            var names = new System.Collections.Generic.List<string>();
            try { names.AddRange(regAllNames()); } catch { }
            bool amdDedicated = false, anyIgpu = false;
            string? nvArch = null;
            foreach (var n in names)
            {
                switch (CardKind(n))
                {
                    case "amd": amdDedicated = true; break;
                    case "amd_igpu": anyIgpu = true; break;      // AMD APU 核显同样是共享内存,风险与 Intel 核显一致
                    case "intel_igpu": anyIgpu = true; break;
                }
                if (CardKind(n) == "nvidia")
                {
                    var arch = NvidiaArch(n);
                    if (arch == "blackwell") nvArch = "blackwell";
                    else if (arch == "oldgtx") nvArch = "oldgtx";
                    else if (arch == "pascal") nvArch = "pascal";
                }
            }
            // 【2026-09-17 用户反馈:不许一口咬定"是 A 卡的问题"】A 卡能不能用,取决于真机实测结论
            // (EngineService 的 ncnn 探测),而不是型号。这里只保留"遇到异常会自动兜底"的说明,不再下结论。
            if (amdDedicated) risky = "AMD 独显:以真机实测结论为准(ncnn 实测通过就直接用);若高倍率补帧遇到间歇丢帧/全黑画面,软件会自动改用 ONNX DirectML 或 CPU";
            else if (nvArch == "blackwell") risky = "RTX 50 系:是否走 ncnn 由首次处理时真机实测决定(重编版 ncnn 已在 50 系笔记本上实测通过)";
            else if (nvArch == "oldgtx") risky = "GTX 600/700/800/900 系:驱动已停更,GPU 加速可能不完整(软件会先真机实测)";
            else if (anyIgpu && !amdDedicated && !names.Any(n => CardKind(n) == "nvidia" || CardKind(n) == "amd"))
                risky = "核显(共享显存)高倍率/大图易显存不足";
            if (risky != null)
            {
                msg = risky;
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>收集本机当前活跃的所有 GPU 名(引擎枚举 + 过滤掉历史幽灵旧卡后的注册表),供风险判断用。</summary>
    private static System.Collections.Generic.List<string> regAllNames()
    {
        var list = new System.Collections.Generic.List<string>();
        try { foreach (var (_, n) in ALHPro.VulkanCheck.Devices) if (!list.Contains(n)) list.Add(n); } catch { }
        try { foreach (var n in GetActiveRegistryNames()) if (!list.Contains(n)) list.Add(n); } catch { }
        return list;
    }

    /// <summary>DirectML(ONNX 加速)是否可用:有 ONNX 超分/补帧模型 + DirectML 探测确认到可用设备。
    /// Vulkan 与 DirectML 是两套独立运行时;Vulkan 不可用 ≠ DirectML 不可用,故用它修正"只能 CPU"误判。
    /// 仅当 DirectML 探测【已完成且找到设备】(DmlFallbackOk>=0)才报可用,否则保守按不可用(避免误导)。
    /// 【2026-11-14】改成 public:自检联动、设备提示语都要用它,不能各处各判一套。</summary>
    public static bool DmlAvailable()
    {
        try
        {
            // DirectML 探测确认有可用设备(DmlFallbackOk = _dmlFirstOk,>=0 表示找到可建 DirectML 会话的设备)
            bool dmlDevice = ALHPro.EsrganOnnxService.DmlFallbackOk >= 0;
            if (!dmlDevice) return false;
            // 有 ONNX 超分/补帧模型才可能走 ONNX(与"要不要探测"共用同一套判据,见 HasAnyOnnxModel)
            return ALHPro.EsrganOnnxService.HasAnyOnnxModel();
        }
        catch { return false; }
    }

    /// <summary>生成设备自检报告(正规书面格式,无图标):逐项说明本机 GPU/显存/内存/CPU,
    /// 末尾给「建议使用哪个设备」+「此设备可能遇到的问题」。</summary>
    private static string BuildReport(bool gpuOk, System.Collections.Generic.List<(int, string)> devices, string err)
    {
        var rawRegNames = GpuInfo.GetAdapterNames();
        var engineNameList = devices.Select(d => d.Item2).ToList();
        var dxgiNameList = new System.Collections.Generic.List<string>();
        try { foreach (var a in EngineService.HardwareDxgiAdapters()) dxgiNameList.Add(a.Name); } catch { }
        var regNames = GetActiveRegistryNames(rawRegNames, engineNameList, dxgiNameList);
        if (regNames.Count == 0) regNames = rawRegNames;
        bool hasIntel = false, hasAmd = false, hasNvidia = false;
        void Mark(string n)
        {
            if (n.Contains("Intel", StringComparison.OrdinalIgnoreCase)) hasIntel = true;
            if (n.Contains("AMD", StringComparison.OrdinalIgnoreCase) || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) hasAmd = true;
            if (n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) hasNvidia = true;
        }
        foreach (var (_, n) in devices) Mark(n);
        foreach (var n in regNames) Mark(n);

        var sb = new StringBuilder();
        sb.Append("设备自检报告").Append('\n');

        // ===== 明确结论(一行,用户一眼看懂能不能用)=====
        if (!string.IsNullOrEmpty(err))
            sb.Append("结论:❌ 检测异常:无法确定本机能否正常运行,请更新显卡驱动后重新检测,或到窗口右下角导出诊断包反馈。\n");
        else if (!gpuOk && DmlAvailable())
            // 【2026-11-14】Vulkan 挂了不等于没法用显卡:ONNX(DirectML) 仍能跑超分/补帧。
            // 原来这里直接说「本机只能 CPU」,与下面「可用性:ONNX/DirectML 可用」自相矛盾。
            sb.Append("结论:⚠️ Vulkan 加速不可用(常见原因:显卡驱动刚升级、还没重启电脑),但 ONNX/DirectML 可用 —— 图片放大、抠图、视频超分与补帧仍由显卡处理。只有 Real-CUGAN 动漫超分(仅 ncnn-Vulkan)与 ncnn 补帧暂时用不了。建议:重启电脑后点「重新检测」。\n");
        else if (!gpuOk)
            sb.Append("结论:❌ 未检测到可用显卡(GPU):本机只能 CPU 软件计算,图片放大/抠图可用,视频超分与补帧会非常慢。建议:更新显卡驱动(需支持 Vulkan),或确认显卡未被禁用。\n");
        else if (DriverTooOld(out string driverHint))
            sb.Append("结论:⚠️ 本机显卡可用,但显卡驱动偏旧(").Append(driverHint).Append(")。较新的显卡/引擎特性可能不可用,若处理中出现黑屏/进程退出/硬编失败,建议更新显卡驱动到最新版。\n");
        else if (HasRiskyGpu(out string riskyGpuMsg) && riskyGpuMsg.StartsWith("核显", StringComparison.Ordinal))
            sb.Append("结论:已识别核显，可使用通过检测的功能。核显与系统共享内存，补帧和超分需分别检测。建议先预览短片，备用引擎可能较慢。\n");
        else if (!string.IsNullOrEmpty(riskyGpuMsg))
            sb.Append("结论:⚠️ 当前显卡可能并不完全支持 ALH Pro 的运行(").Append(riskyGpuMsg).Append(")。部分功能(高倍率补帧/超分)可能出现全黑画面/进程退出/较慢,软件已自动优先用稳定路线;若仍异常,建议更新显卡驱动、降低倍率,或改用支持的显卡。\n");
        else
            sb.Append("结论:✅ 本电脑可以运行 ALH Pro。\n");

        // 计算设备
        if (!string.IsNullOrEmpty(err))
            sb.Append("计算设备:检测过程出现异常(").Append(err).Append(")\n");
        else if (devices.Count > 0)
            sb.Append("计算设备:").Append(string.Join(" / ", devices.Select(d => $"GPU {d.Item1} · {d.Item2}"))).Append('\n');
        else if (regNames.Count > 0)
            sb.Append("计算设备:").Append(string.Join(" / ", regNames.Select((n, i) => $"GPU {i} · {n}"))).Append('\n');
        else
            sb.Append("计算设备:未检测到可用的 GPU\n");

        // ===== 双枚举并排对照(诊断关键:注册表枚举序 vs 引擎枚举序,两者编号可能错位)=====
        // 这台双卡机(AMD核显+NVIDIA独显)上,注册表顺序常与 ncnn 引擎 -g 编号相反。
        // 把这套映射 + 各卡 Blackwell 判定一起打日志,下次诊断包一眼看清"哪套编号是 NVIDIA、50 系判定是否命中"。
        try
        {
            var logSb = new System.Text.StringBuilder();
            logSb.Append("GPU 双枚举对照:注册表枚举[");
            for (int i = 0; i < rawRegNames.Count; i++) { if (i > 0) logSb.Append(" | "); logSb.Append($"#{i} {rawRegNames[i]}"); }
            if (regNames.Count < rawRegNames.Count)
                logSb.Append($"](当前活跃 {regNames.Count}/{rawRegNames.Count} 张,已过滤已拔除历史旧卡) 引擎枚举[");
            else
                logSb.Append("] 引擎枚举[");
            for (int i = 0; i < devices.Count; i++) { if (i > 0) logSb.Append(" | "); logSb.Append($"#{devices[i].Item1} {devices[i].Item2}"); }
            logSb.Append("] Blackwell判定:");
            var _bwNames = new System.Collections.Generic.List<string>();
            try { _bwNames.AddRange(devices.Select(d => d.Item2)); } catch { }
            try { _bwNames.AddRange(regNames); } catch { }
            logSb.Append(AlhPro.Core.GpuName.AnyIsBlackwell(_bwNames) ? "是" : "否");
            // 【不再在这一行断言路线】原先写的是 50 系 → "是(将走 ONNX 稳定路线)",那是"按型号猜"时代的结论。
            // 现在路由由真机探测决定,这里只报【判定结果 + 已测到的结论】,没测过就写"未测"。
            logSb.Append(" | ncnn实测结论:").Append(EngineService.DescribeNcnnVerdicts());
            AppLogger.Info(logSb.ToString());
            // ===== 补上最关键的一环:DXGI(DirectML)枚举序 + 引擎编号→DirectML 号映射 =====
            // 注册表序/引擎序/DXGI 序是三套编号;超分/补帧走 ncnn 还是 ONNX 由真机探测决定(DirectML 路径下),
            // 实际用哪张卡由
            // ToDmlDevice(引擎编号) 名匹配 DXGI 决定。此前诊断包只有"注册表 vs 引擎",缺 DXGI 这一环,
            // 导致"选独显实际跑核显"无法定位。这里一并打进日志,下次诊断包即可一眼定案。
            try { AppLogger.Info("GPU→DirectML 映射对照:" + EngineService.DescribeDmlMapping()); } catch { }
        }
        catch { /* 对照日志失败不影响主报告 */ }

        // ===== 注册表里看得见、两套枚举里都不见了:2026-10-02 事故的核心症状,必须写进报告 + 日志 =====
        // 真机:注册表仍有 RTX 5060,NVIDIA 却从 Vulkan 引擎枚举与 DXGI(DirectML)枚举里同时消失;
        // 旧版本于是把设置里存的旧编号原样当 DirectML 设备号 → 落到软件适配器 → 整机退化 CPU。
        try
        {
            var missing = AlhPro.Core.GpuVisibility.MissingFromEnumerations(regNames, engineNameList, dxgiNameList);
            if (missing.Count > 0)
            {
                int? problemCode = null;
                try { problemCode = GpuStatusProbe.ProblemCodeOf(missing[0]); } catch { }
                AppLogger.Warn(AlhPro.Core.GpuVisibility.DescribeMissingGpu(missing[0], problemCode));
                sb.Append("⚠ 显卡可用性异常:").Append(missing[0])
                  .Append(" 在系统设备表里能看到,但 Vulkan 引擎与 DirectML(DXGI)枚举里都没有它 —— ")
                  .Append(AlhPro.Core.GpuVisibility.ExplainProblemCode(problemCode))
                  .Append("。若它就是你要用的卡,请按上面的处置步骤处理(设备管理器启用/重装驱动、切换笔记本 GPU 模式、或先改用另一张能看到的卡)\n");
            }
        }
        catch { }

        // 显卡驱动版本(NVIDIA/AMD/Intel 都从注册表读,只展示当前活跃显卡,不再列出早已拔除的历史旧卡驱动)
        try
        {
            var drv = GpuInfo.GetDriverVersions();
            var drvPairs = new System.Collections.Generic.List<string>();
            for (int i = 0; i < drv.Count && i < rawRegNames.Count; i++)
            {
                if (drv[i].Length == 0) continue;
                if (regNames.Count > 0 && !AlhPro.Core.GpuVisibility.ContainsName(regNames, rawRegNames[i])) continue;
                drvPairs.Add($"{rawRegNames[i]} 驱动 {drv[i]}");
            }
            if (drvPairs.Count > 0)
                sb.Append("显卡驱动:").Append(string.Join(" / ", drvPairs)).Append('\n');
        }
        catch { }

        // 显存 / 内存 / CPU（显存只报实测值；探测失败时明确写未实测，绝不显示内部 4GB 兜底）
        try
        {
            double measuredVram = SafeRender.MeasuredVramGB;
            if (double.IsFinite(measuredVram) && measuredVram > 0)
                sb.Append($"显存:{measuredVram:0.#} GB(空闲 {SafeRender.FreeVramText})\n");
            else
                sb.Append($"显存:未实测(空闲 {SafeRender.FreeVramText})\n");
        }
        catch { sb.Append("显存:未实测\n"); }
        try { sb.Append($"系统内存:{SafeRender.TotalRamGB:0.#} GB\n"); } catch { }
        try { sb.Append($"处理器:{SafeRender.CpuName}({SafeRender.CpuCoreCount} 核)\n"); } catch { }

        // 可用性
        if (!string.IsNullOrEmpty(err))
            sb.Append("可用性:GPU 加速暂不可用,建议使用 CPU(软件计算)稳妥处理\n");
        else if (gpuOk)
            sb.Append("可用性:GPU 加速可用,可正常进行图片放大、AI 抠图与视频处理\n");
        else if (DmlAvailable())
            // Vulkan 不可用但 DirectML 可用:超分/补帧走 ONNX(DirectML GPU),不是纯 CPU——纠正此前"只能 CPU"误判
            sb.Append("可用性:Vulkan GPU 不可用,但 ONNX/DirectML 可用,超分与补帧走 ONNX(DirectML GPU)仍能 GPU 加速\n");
        else
            sb.Append("可用性:仅 CPU(软件计算)可用\n");

        // 建议(推荐设备)
        if (gpuOk)
        {
            if (hasNvidia && (hasIntel || hasAmd))
                sb.Append("建议:使用独立 NVIDIA 显卡(GPU 编号请按「引擎识别」选择)处理速度最快\n");
            else if (hasAmd && hasIntel)
                sb.Append("建议:使用独立 AMD 显卡处理速度最快\n");
            else
                sb.Append("建议:使用 GPU 处理速度最快;显存较小或处理大图时,可改用 CPU 保证稳定\n");
        }
        else if (!string.IsNullOrEmpty(err))
            sb.Append("建议:使用 CPU(软件计算)处理,最稳妥;图片放大与抠图可用,视频处理会明显变慢\n");
        else
            sb.Append("建议:使用 CPU(软件计算)处理;图片放大与抠图可用,视频处理会明显变慢\n");

        // ===== 注意(按本机真实设备生成,不套模板)=====
        sb.Append("注意:");
        var notes = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrEmpty(err)) notes.Add("检测异常可能由显卡驱动不支持 Vulkan 引起,请更新驱动后重新检测");
        if (!gpuOk && string.IsNullOrEmpty(err) && !DmlAvailable())
        {
            notes.Add("未检测到 GPU 加速,视频超分与补帧耗时会很长,建议先用小片段测试");
            notes.Add("若安装有独立显卡却显示不可用,请更新显卡驱动(需支持 Vulkan)或检查显卡是否被禁用");
        }

        // 统计本机真实卡:独显(品牌+架构)/核显
        var allNames = new System.Collections.Generic.List<string>();
        foreach (var (_, n) in devices) if (!allNames.Contains(n)) allNames.Add(n);
        foreach (var n in regNames) if (!allNames.Contains(n)) allNames.Add(n);
        bool amdDedicated = false, intelArc = false, intelIgpu = false, amdIgpu = false;
        string? nvArch = null;   // 主 N 卡架构
        foreach (var n in allNames)
        {
            switch (CardKind(n))
            {
                case "amd": amdDedicated = true; break;
                case "amd_igpu": amdIgpu = true; break;
                case "intel_arc": intelArc = true; break;
                case "intel_igpu": intelIgpu = true; break;
            }
            if (CardKind(n) == "nvidia")
            {
                var arch = NvidiaArch(n);
                // 已知架构总是覆盖;只有还没记到任何架构时才退而记 "unknown"(多卡机以认得出的那张为准)
                if (arch != "unknown" || nvArch == null) nvArch = arch;
            }
        }

        if (nvArch == "blackwell")
            // 【不再断言"已自动改用 ONNX"】50 系现在是"首次处理时真机实测":通过就走 ncnn(最快),
            // 失败才改走 ONNX DirectML。报告写"已自动改用 ONNX"会和实际行为相反(已被用户实测抓到一次)。
            notes.Add("RTX 50 系(Blackwell):首次处理时会【实测】ncnn-Vulkan 能否在本机按生产形态跑通"
                + "(生产帧尺寸 + 带状黑判据),通过就用 ncnn(最快),失败才自动改走 ONNX DirectML,结论会记住;无需手动设置");
        else if (nvArch == "ada")
            notes.Add("RTX 40 系(Ada):主流架构,驱动成熟,ncnn-Vulkan 直接加速,稳定");
        else if (nvArch == "ampere")
            notes.Add("RTX 30 系(Ampere):性能与稳定性均衡,ncnn-Vulkan 加速顺畅");
        else if (nvArch == "turing")
            notes.Add("RTX 20/16 系(Turing):支持 GPU 加速,显存较小时处理大图会自动降低分块");
        else if (nvArch == "pascal")
            notes.Add("GTX 10 系(Pascal):Vulkan/DX12 齐备,ncnn GPU 加速可用(比新卡慢,属正常);显存多为 3~6GB,大图/高倍率会自动降低分块");
        else if (nvArch == "oldgtx")
            notes.Add("GTX 600/700/800/900 系(Kepler/Maxwell):驱动已停更、显存多为 2~4GB,GPU 加速可能不完整;"
                + "软件不按型号下结论,会先真机实测,失败自动回退 ONNX 或源帧(慢,但不会把坏结果写进成片)");
        else if (nvArch == "pro")
            notes.Add("专业卡(Quadro/RTX A/TITAN):GPU 加速可用,显存通常较大,适合高倍率大图");

        if (amdDedicated)
            notes.Add("AMD 独显:Vulkan 驱动差异较大,若处理中出现黑屏/进程退出会自动改用 ONNX DirectML 或 CPU,无需手动设置");
        if (amdIgpu || (intelIgpu && !amdDedicated))
            // 【别让用户找不到开关】「兼容模式」复选框只在【视频处理页】;这里是设置页/自检报告的全局提示,
            // 原话"建议勾选「兼容模式」"会让图片页用户满处找一个不存在的开关(2026-09-12 自检发现)。
            notes.Add("核显使用共享内存,处理大图或高倍率时可能显存不足——视频处理页可勾「兼容模式」降低占用,或改用 CPU");
        if (intelArc)
            notes.Add("Intel Arc 独显:支持 GPU 加速,驱动较新时稳定;个别旧驱动需更新后再试");

        if (gpuOk && notes.Count == 0)
            notes.Add("若处理中出现黑屏或进程退出,可尝试更新显卡驱动,或在计算设备中选择 CPU");
        if (notes.Count == 0) notes.Add("各项功能均可正常使用");
        sb.Append(string.Join(";", notes)).Append('\n');

        // ===== 各模型在本机的兼容性(按真实路由如实展示:走 ncnn 还是 ONNX、GPU 还是 CPU)=====
        // 【2026-09-27 · 三处报告点的口径关系】写清范围,免得用户把几处结论读成互相打脸
        // (1355 诊断包里「实测不可用」+「未测」+「可用性:GPU 加速可用」同框):
        //   · 本报告 = **设备/驱动这一层**的快照(能不能被 Vulkan 枚举、驱动与显存够不够、有无硬编);
        //   · 「某引擎走 ncnn 还是 ONNX」= **生产帧尺寸实测**的结论,可能产生在本报告之后;
        //   · 那次实测没跑完时,它的口径是「本次未测通(不落盘,下次照旧试)」,与"不可用"是两回事
        //     (统一措辞在 AlhPro.Core.NcnnProbeWording)。
        sb.Append("报告范围:以下只讲【设备/驱动这一层】能不能用;每个引擎走 ncnn 还是 ONNX 由"
            + "【生产帧尺寸实测】决定(见下「模型兼容性」逐条;那次实测没跑完时它会如实说"
            + "「没测通、不落盘、下次照旧试」,不代表这张卡不可用)").Append('\n');
        sb.Append("模型兼容性:").Append('\n');
        bool onnxRife = RifeOnnxService.Available();
        // 【按实测结论报;没测过就如实写"未测",不再按显卡型号断言走哪条路】
        // 此前这里用 ShouldUseOnnxEsrgan()(默认把 Blackwell 当风险),于是 50 系上报告永远写"走 ONNX DirectML",
        // 而软件实际是"先真机探测、通过就走 ncnn" —— 报告与行为相反(已被用户实测抓到一次)。
        var vEsrgan = EngineService.TryGetNcnnVerdict("realesrgan", AppSettings.GpuIndex);
        var vWaifu = EngineService.TryGetNcnnVerdict("waifu2x", AppSettings.GpuIndex);
        // 【2026-09-24】Real-CUGAN 的实测结论单独取(它有自己的引擎身份键 realcugan2026)。
        var vRealCugan = EngineService.TryGetNcnnVerdict(AlhPro.Core.RealCugan.EngineName, AppSettings.GpuIndex);
        // 【2026-09-27 · E1】没结论时要分清"压根没测过"与"这次没测通" —— 后者带原因,措辞与诊断包/日志同源
        // (否则用户在报告里看到只说"未测"、在诊断包里看到"实测不可用",读起来就是互相打脸)。
        string NotConcludedLine(string engine)
        {
            var reason = EngineService.LastNotConcludedReason(engine, AppSettings.GpuIndex);
            return reason is null
                ? "未测 —— 首次处理时自动实测(通过用 ncnn,失败才走 ONNX)"
                : AlhPro.Core.NcnnProbeWording.NotConcludedShort(reason);
        }
        string RouteOf(bool? verdict, string ncnnDesc, string cpuDesc, string engine)
            => verdict.HasValue
                ? (verdict.Value ? ncnnDesc : "走 ONNX DirectML(本机实测 ncnn 不可用;显卡加速,稳定)")
                : (gpuOk ? NotConcludedLine(engine) : cpuDesc);

        sb.Append("· 图片超分(Real-ESRGAN):")
          .Append(RouteOf(vEsrgan, "ncnn-Vulkan 直接 GPU,加速,稳定", "CPU 软算,慢但稳", "realesrgan")).Append('\n');
        sb.Append("· 视频超分(Real-ESRGAN):")
          .Append(RouteOf(vEsrgan, "ncnn-Vulkan GPU 加速,快速;异常自动降级", "CPU 软算,较慢但稳", "realesrgan")).Append('\n');
        // 【2026-11-15】这一行原写「· 动漫超分(waifu2x)」:图片页动漫档 2026-11-01 已换成 Real-CUGAN,
        // waifu2x 只剩"降噪"用途(照片模式预处理降噪、抠图前降噪),界面上没有任何地方能把它当超分模型选。
        // 报告里继续这么写 = 告诉用户一个不存在的档位。waifu2x 的探测结论仍然保留(降噪在用),但不再冒充超分。
        sb.Append("· 图片降噪(预处理/抠图前):")
          .Append(RouteOf(vWaifu, "ncnn-Vulkan GPU 加速,快速流畅", "CPU 软算,慢但稳", "waifu2x")).Append('\n');
        // 【2026-09-24 新增 Real-CUGAN 一行】它**没有 ONNX 版本** ⇒ 不能用上面的 RouteOf(那句会写成
        // "走 ONNX DirectML",而实际没有那条路)。
        // 【2026-09-27 改正三支】此前"失败/不可用时只能按 CPU 计算"是**假的**:它的 CPU 档(-g -1)在重编版上
        // 实测会退出(访问违例、0 帧产出),真实行为是**开跑前明确拒绝**(VideoService.RealCuganNeedsGpuException)。
        // 事实部分统一取自 AlhPro.Core.RealCugan.UnavailableNotice;出路那半句**按情形给** ——
        // 「本机无可用 GPU」时不能叫用户改选 Real-ESRGAN:视频页还有一道硬编守门(CpuFallbackPolicy),
        // 没有可用显卡时任何引擎都不会开跑,那句话同样是假出路(独立复核抓到,已改)。
        sb.Append("· 动漫超分(Real-CUGAN):")
          .Append(vRealCugan.HasValue
              ? (vRealCugan.Value
                  ? "ncnn-Vulkan GPU 加速(无 ONNX 版本;实测 1080p 2x 约 1.65 秒/帧,是三者里最慢的一支,"
                    + "你机器上的真实速度以本机标定为准)\n"
                  : "本机实测 ncnn 不可用 —— " + AlhPro.Core.RealCugan.UnavailableNotice
                    + ";要处理请把视频页的「超分引擎」改选 Real-ESRGAN(本机有可用 GPU,它有 ONNX 稳定路线)\n")
              : (gpuOk
                  ? "未测 —— 首次处理时自动实测(通过用 ncnn GPU)。若不通过:" + AlhPro.Core.RealCugan.UnavailableNotice
                    + ";届时可改选 Real-ESRGAN(它有 ONNX 稳定路线)\n"
                  : "本机无可用 GPU —— " + AlhPro.Core.RealCugan.UnavailableNotice
                    + ";**换成 Real-ESRGAN 对视频也没用**:视频处理另有一道「必须有可用硬件编码器」的守门,"
                    + "没有显卡时按「视频不落 CPU」直接停下(图片放大 / 抠图 / 音频不受影响,那三项用 CPU 完全可用)\n"));
        // 【2026-10-14 删掉一段】这里原本还单列一条"自训模型(现实 · alhreal2x / 游戏 · alhgame2x-v2 / -v3):
        // 只有 ncnn 权重 ⇒ 能不能用取决于走不走到 ncnn"(2026-09-22 用户追问"自训模型兼容性"时补的)。
        // 那四支自训 2x 已按用户要求整体删除(用户:"还有那几个测试的模型可以删掉了")
        // ⇒ 报告里没有"选了自训模型"这种情形了,整段删除。
        // 补帧:RIFE 的 ncnn 结论是【按模型】缓存的(key = rife:<模型名>),报告这里拿不到具体模型 →
        // 只如实说明"由首次补帧时的实测决定",不再断言"50 系一律走 ONNX"/"已自动适配稳定引擎(较慢)"。
        sb.Append("· 视频补帧(RIFE):").Append(onnxRife
            ? "ncnn(RIFE-Vulkan)与 ONNX 双路,首次补帧时实测选择:通过用 ncnn(最快),失败才走 ONNX DirectML\n"
            : (gpuOk ? "ncnn-Vulkan GPU 加速;若本机不可用会明确告知并改走其他路线\n" : "CPU 软算,较慢但稳\n"));
        // 抠图/音频:CPU 恒定(无需 GPU)
        sb.Append("· 图片抠图:").Append(gpuOk ? "CPU 计算(强制),速度快,任何显卡均稳定\n" : "CPU 计算,可用,速度一般\n");
        sb.Append("· 音频处理:CPU 计算,任何设备均稳定\n");

        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>结果写缓存(下次启动直接显示,不再重测;记录版本号,升级自动作废)。
    /// 【只缓存"检测到 GPU"】"无 GPU"这个结论可能是瞬时的(引擎首次启动慢/杀软占用 exe/驱动刚装完),
    /// 而 GpuAvailable=false 会被"按型号的风险启发式"(NcnnGpuRisky 在无实测结论时的回退口径)拿去把整机锁到 ONNX 路线,直到版本号变化才解锁 ——
    /// 一次偶发探测失败不该有跨会话的代价。真·无 GPU 机器重测只有几次秒级尝试,且跑在后台不阻塞启动。
    /// 失败/无 GPU 不落盘为成功缓存（下次启动继续探测），但本次失败报告仍保留在 VulkanCheck.Report 供 UI/诊断包使用。</summary>
    private static void Cache()
    {
        if (!GpuAvailable) return;
        try
        {
            // 【永不再误报】只要这次真的枚举到了设备,就永久记住"这台机器有可用 GPU"(跨会话)。
            // 只有用户手动点「重新检测」会清掉这条记录(那是用户要的"真的重新测"),自动探测失败绝不清。
            // 以后哪怕某次自动探测失败(驱动刚重启/引擎启动慢/杀软占了 exe),也只当"暂时不知道",
            // 不许把好机器说成没显卡、更不许弹低配卡片 —— 2026-10-17 用户明确要求。
            AppSettings.GpuEverConfirmed = true;
            // 用 _report 而非 Report 属性：手动复查在途时属性对外返回空串，但成功结果本身必须正常落盘。
            AppSettings.VulkanReport = _report;
            AppSettings.VulkanCheckDone = true;
            AppSettings.VulkanGpuOk = true;
            AppSettings.VulkanReportVersion = UpdateChecker.CurrentVersion;
            AppSettings.Save();
        }
        catch { }
    }

    /// <summary>首次启动时读取缓存(若有),进程内直接用;没有则后台跑一次。
    /// 版本升级时自动作废旧缓存重测(修复/新增报告内容要能生效,老用户也能看到)。</summary>
    public static void LoadOrRun()
    {
        lock (_runLock)
        {
            // 手动复查已经在途/等待刷新时，它本身就是最新探测；不要用旧缓存覆盖它。
            if (IsRechecking) return;
            string ver = UpdateChecker.CurrentVersion;
            // 缓存版本与当前版本一致才复用;不一致(升级了)→ 重测
            if (AppSettings.VulkanCheckDone && !string.IsNullOrEmpty(AppSettings.VulkanReport)
                && (AppSettings.VulkanReportVersion == ver || AppSettings.VulkanReportVersion == ""))
            {
                Done = true;
                // 读存下来的结论,不再从报告文本反推:BuildReport 只在【注册表也查不到显卡】时才写
                // "未检测到可用的 GPU",而"引擎缺失/检测异常"两种失败写的是别的句子 →
                // 反推会把它们当成"有 GPU",下次启动直接敢跑 ncnn-Vulkan。旧版本写的缓存没有这个字段(null)→ 未知 → 重测。
                GpuAvailable = AppSettings.VulkanGpuOk == true;
                Report = AppSettings.VulkanReport;
                // 结论不是"确定有 GPU"就后台重测一次:瞬时失败(引擎还没解出来/杀软占用 exe/驱动刚装完)
                // 会把整机锁在 ONNX 路线上,而 GpuAvailable 正是那套"无实测结论时"回退启发式的判据之一。
                // 先显示缓存报告(界面不空白),测出 GPU 会自动纠正;负结果不回写缓存,所以不会越测越糟。
                if (!GpuAvailable) System.Threading.Tasks.Task.Run(ReProbe);
                return;
            }
            // 后台跑,不阻塞启动
            System.Threading.Tasks.Task.Run(RunOnce);
        }
    }

    /// <summary>重新检测(设置界面「重新检测」按钮):清缓存、重跑所有检测并更新缓存与报告。
    /// **必须是真的重新检测**(2026-10-17 用户原话:「重新检测就是要重新检测啊」):连
    /// <see cref="GpuEverConfirmed"/> 这条"过去跑过 GPU"的记录也一起清掉,之后测出什么就报什么 ——
    /// 手动重检失败时如实说"没检测到可用 GPU",不许拿旧记录把负结论吞掉。
    /// 完成后(含过程失败)触发一次 Completed 事件(供界面刷新显示)；单个监听器异常不影响其它监听器和收尾。</summary>
    public static event Action? Completed;

    /// <summary>保留原有 void 调用方式：内部委托给可等待的 <see cref="RecheckAsync"/>，同样遵守单飞合并与完成通知。</summary>
    public static void Recheck()
    {
        _ = RecheckAsync();
    }

    /// <summary>手动复查开始时先清持久化缓存与进程内状态；必须在持有 _runLock 时调用，避免和启动探测并发清缓存。</summary>
    private static void ResetForManualRecheck()
    {
        AppSettings.VulkanCheckDone = false;
        AppSettings.VulkanReport = "";
        AppSettings.VulkanReportVersion = "";
        AppSettings.VulkanGpuOk = null;
        AppSettings.GpuEverConfirmed = false;   // 手动重检 = 真的重新测:旧记录不参与这一次的结论
        try { AppSettings.Save(); } catch { }
        Done = false;
        ProbeConcluded = false;
        Devices.Clear();
        GpuAvailable = false;
        _report = "";
    }

    /// <summary>当前是否有手动复查在途（多路并发请求共用同一次操作）。</summary>
    internal static bool IsRechecking
    {
        get { return _recheckCoordinator.IsRunning; }
    }

    /// <summary>可等待的手动复查：同一时刻多次调用返回同一个在途 Task，完成后只通知一次 Completed。
    /// 探测/复位会与启动探测在 _runLock 上串行；过程失败会留下本次失败报告并让 Task 报错，方便区分"过程失败"与"确证无 GPU"。</summary>
    internal static Task RecheckAsync()
    {
        return _recheckCoordinator.RunAsync(
            RecheckCore,
            NotifyRecheckCompleted,
            ex =>
            {
                try { AppLogger.Warn("重新检测显卡过程失败: " + ex.GetType().Name + ": " + ex.Message); } catch { }
            });
    }

    private static Task RecheckCore()
    {
        lock (_runLock)
        {
            try
            {
                ResetForManualRecheck();
                Done = true;
                RunOnceCore();
                if (_lastProbeFailed)
                    return Task.FromException(_lastProbeFailure
                        ?? new InvalidOperationException("显卡检测过程失败，详情见 VulkanCheck.Report"));
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                GpuAvailable = false;
                ProbeConcluded = true;
                Done = true;
                _lastProbeFailure = ex;
                try
                {
                    Report = BuildReport(false, new System.Collections.Generic.List<(int, string)>(), "检测过程出错: " + ex.Message);
                }
                catch
                {
                    _report = "设备自检报告\n结论:❌ 检测异常:无法确定本机能否正常运行,请更新显卡驱动后重新检测,或到窗口右下角导出诊断包反馈。\n"
                        + "计算设备:检测过程出现异常(" + ex.Message + ")\n"
                        + "可用性:GPU 加速暂不可用,建议使用 CPU(软件计算)稳妥处理\n"
                        + "建议:使用 CPU(软件计算)处理,最稳妥";
                }
                return Task.FromException(ex);
            }
        }
    }

    private static void NotifyRecheckCompleted()
    {
        System.Threading.Interlocked.Increment(ref _manualCompletionVersion);
        Action? handlers = Completed;
        AlhPro.Core.DeviceRecheckCoordinator.InvokeAllSafely(handlers, ex =>
        {
            try { AppLogger.Warn("重新检测显卡完成回调异常: " + ex.GetType().Name + ": " + ex.Message); } catch { }
        });
    }

    /// <summary>轻量重试一次探测(Vulkan 自检偶发抽风/引擎启动慢被误判为无 GPU 时,用于确认后再降级)。
    /// 不清 AppSettings 缓存(避免覆盖用户已保存的报告/选择),仅重新枚举设备一次。</summary>
    public static void ReProbe()
    {
        try
        {
            long seenManual = System.Threading.Interlocked.Read(ref _manualCompletionVersion);
            long seenProbe = System.Threading.Interlocked.Read(ref _probeCompletionVersion);
            if (IsRechecking)
            {
                // 手动复查在途时直接等它给出最新结果，不再并发清结论位或覆盖 Devices/报告。
                _recheckCoordinator.WaitIfRunning();
                return;
            }
            lock (_runLock)
            {
                if (IsRechecking || System.Threading.Interlocked.Read(ref _manualCompletionVersion) != seenManual) return;
                // 等待锁期间若已经完成过一轮探测（例如启动探测刚跑完），直接复用结果，避免重复再跑一轮。
                if (System.Threading.Interlocked.Read(ref _probeCompletionVersion) != seenProbe) return;
                try { Done = false; ProbeConcluded = false; RunOnce(); } catch { }
            }
        }
        catch { }
    }

    /// <summary>【2026-11-14】开跑前问一句"Vulkan 现在到底好没好"：上次结论是"没有设备"时,
    /// 现场再枚举一次(不清用户已保存的结论)。恢复返回 true。
    ///
    /// 为什么必须有这一步:驱动刚升级、机器还没重启时 Vulkan 会枚举不到设备,那时我们会退到
    /// ONNX 备用路线(比 Vulkan 慢 20~60 倍)。但用户重启后 Vulkan 已经恢复,若还沿用上次的否定结论,
    /// **整个会话就一直钉在慢路线上** —— 用户会以为软件越用越慢。所以每次开跑前重试一次,
    /// 恢复了就立刻回到 ncnn(见 VideoView 开跑前那段)。</summary>
    public static bool TryRecoverVulkan()
    {
        try
        {
            if (!NoGpuDetected) return GpuAvailable;   // 上次结论是"可用",不用重试
            ReProbe();
            bool ok = GpuAvailable;
            try
            {
                if (ok) AppLogger.Info("Vulkan 自检:本次开跑前重试枚举成功,Vulkan 已恢复 → 回 ncnn-Vulkan 路线");
                else AppLogger.Warn("⚠ Vulkan 自检:开跑前重试仍未枚举到设备(驱动升级后未重启/被禁用/引擎不支持)");
            }
            catch { }
            return ok;
        }
        catch { return false; }
    }
}
