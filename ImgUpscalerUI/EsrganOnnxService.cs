// EsrganOnnxService.cs — Real-ESRGAN ONNX 超分(纯 C#,ONNX Runtime,无 Python)
// 目的:ncnn-Vulkan 实测不可用时(50 系 / AMD / 无独显 / 驱动异常)的稳定超分实现 —— 走 ONNX
// (优先 DirectML,失败落 CPU),与 ncnn 是两套完全独立的运行时。
// 【措辞已更正】原文写"引擎文件 realesrgan-ncnn-vulkan.exe(2022)在 50 系不可用",那是"按型号猜"时代的
// 结论:现在是否走 ncnn 由真机探测决定(EngineService.EnsureNcnnProbeAsync,生产帧尺寸 + 带状黑判据),
// 实测通过就走更快的 ncnn —— 本服务只是探测失败后的兜底,不再是"50 系的主路径"。
// CPU/GPU(DirectML)双模式,GPU 失败自动降 CPU(与 CutoutService 同策略)。
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ALHPro;

public static class EsrganOnnxService
{
    /// <summary>ONNX 超分模型路径:搜索 engines/rembg + engines/realesrgan + 程序根目录。
    /// (RealESRGAN_x4plus.onnx 已放 realesrgan 引擎目录——安装器排除 engines\rembg\*.onnx 是为 1.4GB 抠图模型,
    /// 超分 ONNX 模型不能只放 rembg 目录,否则安装版机器永远缺失,黑块降级 ONNX 会直接失败:真机 v1.1.1 已复现)</summary>
    public static string? FindModel()
    {
        var roots = new[]
        {
            Path.Combine(EngineService.EnginesDir, "rembg"),
            Path.Combine(EngineService.EnginesDir, "realesrgan"),
        };
        foreach (var f in new[] { "RealESRGAN_x4plus.onnx", "realesrgan-x4plus.onnx" })
        {
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var found in Directory.EnumerateFiles(root, f, SearchOption.AllDirectories))
                    return found;
            }
            var direct = Path.Combine(EngineService.EnginesDir, f);
            if (File.Exists(direct)) return direct;
        }
        return null;
    }

    /// <summary>waifu2x ONNX 模型路径(engines/waifu2x/ waifu2x-cunet2x.onnx;nagadomi/nunif 官方导出)。
    /// 注意:该模型输入名为 x(不是 input)——用于核显/无独显设备(waifu2x ncnn CPU 模式有问题会退出)。
    /// <paramref name="preferredModel"/>:调用方【用户在下拉里选的 ncnn 模型名】。ONNX 侧目前只有 cunet 一份,
    /// 但若日后补上同名 ONNX(如 waifu2x-upconv_7_photo-2x.onnx),这里会优先用它 —— 否则用户在 50 系
    /// (走 ONNX)上选的模型会被【静默忽略】,画面与预期不符却查不出原因(实测:选「现实 · upconv_7_photo」
    /// 实际跑的仍是 cunet)。找不到匹配就回退 cunet,并把"用了哪个"如实返回给调用方去提示。</summary>
    public static string? FindWaifu2xModel(string? preferredModel = null)
    {
        var root = Path.Combine(EngineService.EnginesDir, "waifu2x");
        // 【2026-11-14】先判目录存在:缺目录时 EnumerateFiles 会抛,而调用方(HasAnyOnnxModel)的 catch 会
        // 把整条判定吞成 false —— RIFE 那一路明明有模型也会被判成"一条 ONNX 都没有"。
        if (!Directory.Exists(root)) return null;
        var names = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(preferredModel) &&
            !preferredModel.Contains("cunet", StringComparison.OrdinalIgnoreCase))
        {
            // 兼容几种常见命名:waifu2x-<模型>-2x.onnx / waifu2x_<模型>_2x.onnx / <模型>.onnx
            names.Add($"waifu2x-{preferredModel}-2x.onnx");
            names.Add($"waifu2x_{preferredModel}_2x.onnx");
            names.Add($"{preferredModel}.onnx");
        }
        names.Add("waifu2x-cunet2x.onnx");
        names.Add("waifu2x_cunet2x.onnx");
        foreach (var f in names)
        {
            foreach (var found in Directory.EnumerateFiles(root, f, SearchOption.AllDirectories))
                return found;
            var direct = Path.Combine(root, f);
            if (File.Exists(direct)) return direct;
        }
        return null;
    }

    /// <summary>本机有没有任何一条能走 ONNX 的模型 —— 与探测用的模型集**同一个来源**(见 FindProbeModel)。
    /// 【2026-11-14】为什么单独抽出来:"要不要探测 DirectML"与"DirectML 算不算可用"必须是同一套判据。
    /// 原来探测那处只问 `FindModel()`(通用 x4plus),于是只有 waifu2x/动漫/RIFE 模型的机器从不探测 DML
    /// ⇒ `DmlFallbackOk` 永远是 -1 ⇒ 被 Vulkan 判定连累成"只能 CPU"(诊断包 ALHPro_Diag_20261113_2340 的
    /// RTX 5060 就是这么被说成 CPU、估出 44 小时的)。也正因为两者同源,才不会出现"探测用了 A 模型、
    /// 判定却按 B 模型算"的错位。</summary>
    public static bool HasAnyOnnxModel()
    {
        try { return FindProbeModel() != null; }
        catch { return false; }
    }

    /// <summary>动漫动画模型 ONNX(engines/realesrgan/ reales-animevideov3.onnx;2.4MB)。
    /// 50系无独显走 ONNX 时也保持"动漫动画"画质(而非退到 x4plus 通用画质)。</summary>
    public static string? FindAnimeVideoModel()
    {
        var root = Path.Combine(EngineService.EnginesDir, "realesrgan");
        if (!Directory.Exists(root)) return null;   // 2026-11-14:缺目录时别让 EnumerateFiles 抛
        foreach (var f in new[] { "realesr-animevideov3.onnx", "RealESR-AnimeVideo-v3_x4.onnx" })
        {
            foreach (var found in Directory.EnumerateFiles(root, f, SearchOption.AllDirectories))
                return found;
            var direct = Path.Combine(root, f);
            if (File.Exists(direct)) return direct;
        }
        return null;
    }

    /// <summary>自转的带降噪通用模型 ONNX(engines/realesrgan/ realesr-general-wdn-x4v3.onnx;4.9MB)。
    /// 【2026-09-14】为什么必须单独找它:ONNX 侧原来只有「动漫 animevideov3」与「通用 x4plus」两份,
    /// 用户在 50 系/无独显设备上选了 wdn,若按通用分支回退到 x4plus,就会【静默换成另一支模型】
    /// (x4plus 慢 30 倍且更平)——与 ncnn 侧选择的画质不符。所以补这份 ONNX(4x 原生,与 ncnn 侧同一权重)。</summary>
    public static string? FindWdnModel()
    {
        var root = Path.Combine(EngineService.EnginesDir, "realesrgan");
        if (!Directory.Exists(root)) return null;   // 2026-11-14:缺目录时别让 EnumerateFiles 抛
        foreach (var f in new[] { "realesr-general-wdn-x4v3.onnx", "realesr_general_wdn_x4v3.onnx" })
        {
            foreach (var found in Directory.EnumerateFiles(root, f, SearchOption.AllDirectories))
                return found;
            var direct = Path.Combine(root, f);
            if (File.Exists(direct)) return direct;
        }
        return null;
    }

    /// <summary>按所选 Real-ESRGAN 模型名解析对应的 ONNX 模型路径:动漫模型(名字含 anime,如 animevideov3/x4plus-anime)
    /// → 优先动漫 ONNX(保持动漫画质),无则通用;自转的 wdn-x4v3 → 优先它自己的 ONNX;通用模型(x4plus)→
    /// 通用 ONNX,若无通用 ONNX 则回退动漫 ONNX(风险设备上"能用"优先于"画质精确",避免硬走会退出的 ncnn-GPU)。</summary>
    public static string? ResolveEsrganOnnxPath(string model)
    {
        if (model.Contains("wdn-x4v3", StringComparison.OrdinalIgnoreCase))
            return FindWdnModel() ?? FindModel() ?? FindAnimeVideoModel();
        if (model.Contains("anime", StringComparison.OrdinalIgnoreCase))
            return FindAnimeVideoModel() ?? FindModel();
        return FindModel() ?? FindAnimeVideoModel();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), InferenceSession> _sessions = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), SemaphoreSlim> _locks = new();
    private static bool _dmlWarned;

    /// <summary>DirectML 设备已被 Windows 摘除/挂死(进程级,不可恢复)。置位后本进程内所有 GPU ONNX 请求快速失败,
    /// 由调用方按【批次】回退源帧——不再逐帧重试(重试必然再失败),也不再落 CPU(慢到不可接受)。</summary>
    private static int _dmlDead;
    private static int _dmlDeadWarned;

    /// <summary>本进程的 DirectML 是否已永久失效(需重启软件才能恢复)。</summary>
    public static bool DmlDeviceDead => Volatile.Read(ref _dmlDead) != 0;

    /// <summary>同一设备【连续】瞬时失败次数(GPU 成功一次即清零)。上限见 DmlTransientStrikeLimit。
    /// 【键的编号空间:DirectML 设备号】—— 全表只认 DML 号,绝不混入引擎 -g 编号(见 DmlForEngineDevice 说明)。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _dmlStrikes = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _audioDmlStrikes = new();

    /// <summary>【引擎 -g 编号 → DirectML 设备号】的进程内缓存。
    /// 【为什么必须有缓存】EngineService.ToDmlDevice 内部会【真枚举 DXGI】(CreateDXGIFactory1 + 遍历适配器,
    /// 本身没有缓存),而超分是按【块】调用的(1080p 一张图 12 块、4K 更多块,视频还要逐帧)——连击表的
    /// 记录/查询/清零若每次现算一次,就把设备号解析变成了新的性能问题。所以编号空间只解析一次并复用。
    /// 【为什么失败不缓存】ToDmlDevice 匹配不到同名卡时返回 -1(宁可慢不跑错卡);那是"当前匹配不上",
    /// 不是硬件事实——启动探测(DmlFallbackOk)稍后就绪时还可能兜底,缓存 -1 会把临时结果钉成永久结论。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _engineToDmlCache = new();

    /// <summary>(模型, DML 设备号) → 已确认"建不出 DirectML 会话"(非持续性失败)。
    /// 【为什么需要记】超分是按【块】调用的:一张 1080p 图 12 块、视频还要逐帧。不记的话每一块都会重试一次
    /// 注定失败的 AppendExecutionProvider_DML,还会把同一条告警刷满日志(I-19 那种刷屏)。
    /// 记下之后该组合直接走独立的 CPU 键,且只告警一次(进程级;驱动修好后重启软件即可恢复)。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), bool> _dmlBrokenSessions = new();

    /// <summary>瞬时失败连击上限。达限即认定该设备在本进程内不可用,按持续性错误同样口径处理(抛可操作错误 /
    /// 回退源帧),而不是转 CPU。为什么是 3:一次重试的代价是"一块/一对帧的 CPU 推理"(秒级),连吃 3 次
    /// 说明不是偶发抖动;再试下去就是"N 帧 × CPU 推理"的几小时形状——那正是要消灭的东西。</summary>
    /// <remarks>internal 而非 private:抠图(CutoutService)的 DML 账本要用同一份数字,
    /// 不能再写死第二个 3 —— 两处不同步就会出现"超分已熔断、抠图还在试"或反之。</remarks>
    internal const int DmlTransientStrikeLimit = 3;

    /// <summary>业务域,决定用哪张连击表。音频(HT-Demucs)的显存压力与并发模型与图片/视频超分完全不同,
    /// 失败成因(模型 OOM、输入形状)也不同,必须与视频分表,否则音频连吃 3 次失败会把图片超分/补帧
    /// 判成设备不可用,或音频成功一次就 Clear 掉视频攒的连击 —— 双向污染。</summary>
    internal enum DmlDomain { Video, Audio }

    private static System.Collections.Concurrent.ConcurrentDictionary<int, int> Strikes(DmlDomain domain)
        => domain == DmlDomain.Audio ? _audioDmlStrikes : _dmlStrikes;

    /// <summary>记一次瞬时(非设备级)DML 失败。返回 true = 已达连击上限,该设备视为不可用,调用方不得再转 CPU。</summary>
    internal static bool NoteDmlTransientFailure(int device, DmlDomain domain = DmlDomain.Video)
    {
        if (device < 0) return false;
        return Strikes(domain).AddOrUpdate(device, 1, (_, old) => old + 1) >= DmlTransientStrikeLimit;
    }

    /// <summary>GPU 推理成功 → 清零该设备的连击计数(偶发抖动不该累积成"设备不可用")。</summary>
    internal static void ClearDmlStrikes(int device, DmlDomain domain = DmlDomain.Video)
    {
        if (device >= 0) Strikes(domain).TryRemove(device, out _);
    }

    /// <summary>该设备当前的连续瞬时失败计数(0 = 没有记录)。只给日志节流用(F4):
    /// "已连续 N 次失败"这句只在【刚达上限】那一次报,之后每帧再失败不再重复 —— 逐帧刷同一句会把
    /// 诊断日志刷满(真机诊断包 694 条 WARN 里 676 条是它),真正的线索反而被埋掉。</summary>
    internal static int TransientStrikeCount(int device, DmlDomain domain = DmlDomain.Video)
        => device >= 0 && Strikes(domain).TryGetValue(device, out var n) ? n : 0;

    /// <summary>把单帧 ONNX 失败归成一句可汇总的短标签(F4)。汇总按"原因 × 帧数"出,
    /// 明细(整条异常正文)不再逐帧写 —— 日志里留一行"本批 352 帧因显存/内存不足回退源帧缩放"
    /// 比 352 行同文重复有用得多。
    /// 【不在这里断言设备】标签只描述【异常性质】,不说"跑在 DirectML 上":本类会话可能是
    /// "想要 GPU 但 DML 没挂上,实际是 CPU 会话"(复核报告点名:文案里"稳定引擎/ONNX"不等于 DirectML)。
    /// 设备由调用方的汇总行单独报真话(见本类 UpscaleDirAsync 的 `本批会话实际设备:`)。</summary>
    private static string ClassifyOnnxFailure(Exception ex)
    {
        if (AlhPro.Core.GpuFault.IsPersistentDeviceError(ex)) return "GPU 设备被摘除/挂死";
        if (AlhPro.Core.GpuFault.IsVramShortage(ex)) return "显存/内存不足(E_OUTOFMEMORY 类)";
        string m = ex.Message.Split('\n')[0];
        // 只认精确记号:写成 Contains("Inf") 会把 "inference failed" 这类正常文案误标成"数值异常"。
        if (m.Contains("NaN", StringComparison.Ordinal) || m.Contains("Infinity", StringComparison.Ordinal)
            || m.Contains("±Inf", StringComparison.Ordinal))
            return "输出数值异常(NaN/Inf)";
        if (m.Contains("形状", StringComparison.Ordinal) || m.Contains("尺寸", StringComparison.Ordinal))
            return "输入/输出尺寸异常";
        if (m.Contains("会话", StringComparison.Ordinal)
            || m.Contains("session", StringComparison.OrdinalIgnoreCase))
            return "推理会话不可用";
        return "其它推理异常";
    }

    /// <summary>该设备是否已因连续瞬时失败被判定不可用(本进程内)。用于在建会话/推理之前快速失败——
    /// 这是原 _dmlBad 闩锁里唯一有用的那半(不重复注定失败的调用),去掉的是它"转 CPU"的落点。</summary>
    internal static bool DmlDeviceUnusable(int device, DmlDomain domain = DmlDomain.Video)
        => device >= 0 && Strikes(domain).TryGetValue(device, out var n) && n >= DmlTransientStrikeLimit;

    /// <summary>【B4 · 2026-09-23】DirectML **建会话**就失败(AppendExecutionProvider_DML 抛异常)时,
    /// 直接把该设备在该业务域判死(连击一次打满),而不是等"推理失败 3 次"。
    /// 【为什么】(实测)音频分离每次任务都重启一遍 DML 尝试:provider 挂不上去是**结构性**问题
    /// (驱动/显存状态),同一进程里再试必然再失败一次 —— 而连击表要靠**三次任务**才到上限,
    /// 于是每个任务都白等 2~11 秒。建会话失败 ⇒ 本次就是这个结论,不必再攒两次。
    /// 【复位】进程内闩锁,重启软件即清空(与 DmlDeviceDead 同口径:驱动修好不必重装软件)。
    /// ⚠ 只给"建会话失败"用:推理期的一次失败仍走 NoteDmlTransientFailure(可能是瞬时抖动,不能重罚)。</summary>
    internal static void NoteDmlSessionCreationFailure(int device, DmlDomain domain = DmlDomain.Video)
    {
        if (device < 0) return;
        Strikes(domain)[device] = DmlTransientStrikeLimit;
    }

    /// <summary>是否【任一】设备已达连击上限。供只持有"自动"(-2)这类未解析设备号的调用方使用:
    /// 逐对/逐帧循环里认出一次就该停止白试,否则几千帧就是几千次注定失败的调用 + 几千条同样的日志。</summary>
    internal static bool AnyDmlDeviceUnusable(DmlDomain domain = DmlDomain.Video)
    {
        foreach (var kv in Strikes(domain))
            if (kv.Value >= DmlTransientStrikeLimit) return true;
        return false;
    }

    // ═════════════ 【音频分离 · 结论落盘】"这台卡跑不了 Demucs" 不能随进程重启就忘 ═════════════
    // 【真机依据】diagnostic.log 2026-09-23 的 21:41:58 / 21:42:48 / 23:07:52 / 23:28:25 四次
    // `音频分离 GPU 推理失败 — DmlFusedNode_0_0`(HT-Demucs 图融合失败,失败点在 session.Run,不是建会话),
    // 每次白等 5~9 秒;退回 CPU 的行为本身正确(保留),但上面那张连击表是**进程内**的:
    // 连吃 3 次才熔断、进程一重启就忘 ⇒ 每个应用会话都要重新白试一遍。所以结论必须落盘。
    // 【为什么键是 (域 · 模型 · 设备)】同一台机器上不同模型/不同卡的可用性不一样 —— 按设备一刀切会把
    // 好路径一起关掉(见 DmlAttemptLedger 与 NcnnVerdictKey 的教训)。域固定 audio:视频/图片路径的行为一字未动。
    // 【TTL 为什么不对称】成功 7 天(能跑就是能跑,重测要几秒到几十秒);失败只留 1 天 —— 短是刻意的,
    // 让机器在换驱动/腾出显存之后能自愈(平台不会通知我们环境变了)。理由同 EngineService 的 ncnn 探测缓存。
    // 【删掉本文件即强制重试】(下次启动生效:账本是首次使用时读一次,之后纯内存查表、零 I/O)。
    private const string AudioDmlVerdictDomain = "audio";

    /// <summary>落盘结论文件(与其他设置同在 %LOCALAPPDATA%\ALHPro\settings)。删掉它 = 下次启动重新试一次 DML。</summary>
    private static string AudioDmlVerdictFile => ParaPaths.SettingsFile("dml-verdicts.txt");

    /// <summary>落盘结论文件的路径(= <c>settings\dml-verdicts.txt</c>),供导出诊断包原样带上。
    /// 【为什么必须暴露 · 2026-09-24 复审 F2】诊断包原先只枚举 <c>settings\*.json</c> 再显式补一个
    /// <c>ncnn-probe.txt</c>,于是这份 .txt 结论被静默漏掉 —— 用户报"音频一直走 CPU"时,
    /// 包里没有"到底测了什么模型/哪张卡/什么时候判的/失败几次"的第一手材料,作者只能靠猜
    /// (ncnn 那次已踩过同一个坑,见 <see cref="EngineService.NcnnProbeCacheFilePath"/>)。</summary>
    public static string AudioDmlVerdictFilePath => AudioDmlVerdictFile;

    private static readonly object _audioVerdictLock = new();
    private static AlhPro.Core.DmlVerdictLedger? _audioVerdictLedger;

    /// <summary>音频域结论账本。**首次使用时**把落盘文本读进来一次,之后纯内存查表。
    /// 【失败一律退回空账本】文件读不到/解析炸了都只当"没测过" ⇒ 照现状试一次 DML;
    /// 结论缓存坏了绝不能把 DML 这条路一起堵死(那会让能跑的机器永远跑 CPU)。
    /// 【环境签名 · 2026-09-24】读回时带上本机当前签名:签名不一致(换驱动/换卡)⇒ 整份结论作废,
    /// 于是"失败结论留 7 天"不会变成"换了驱动还死认旧结论"(自愈不再依赖 1 天的短 TTL)。</summary>
    private static AlhPro.Core.DmlVerdictLedger AudioVerdictLedger()
    {
        lock (_audioVerdictLock)
        {
            if (_audioVerdictLedger != null) return _audioVerdictLedger;
            string sig = AudioDmlDeviceSignature();
            var ledger = new AlhPro.Core.DmlVerdictLedger(DmlTransientStrikeLimit);   // 与进程内连击表同源,不写死第二个 3
            try
            {
                var path = AudioDmlVerdictFile;
                if (File.Exists(path))
                {
                    string text = File.ReadAllText(path);
                    string? stored = AlhPro.Core.DmlVerdictLedger.ParseSignature(text);
                    bool envChanged = !string.IsNullOrWhiteSpace(sig) && !string.IsNullOrWhiteSpace(stored)
                        && !string.Equals(stored, sig, StringComparison.OrdinalIgnoreCase);
                    ledger = AlhPro.Core.DmlVerdictLedger.FromText(text, DmlTransientStrikeLimit,
                        currentSignature: sig);
                    if (envChanged)
                        AppLogger.Info($"[结论] 音频分离 DML 落盘结论已作废:本机显卡/驱动签名变了"
                            + $"(旧 {stored} → 新 {sig})⇒ 本次照现状重新试一次 DML");
                    else
                        AppLogger.Info($"[结论] 音频分离 DML 落盘结论已载入:{path}"
                            + $"({ledger.Snapshot(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Count} 条未过期结论)");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[结论] 音频分离 DML 落盘结论读取失败(按未测处理,本次仍会试一次 DML):{ex.Message}");
            }
            _audioVerdictLedger = ledger;
            return ledger;
        }
    }

    /// <summary>本机"显卡 + 驱动"签名(用于结论账本的环境校验:变过就整份作废)。
    /// 【为什么用这两样】换驱动是"上次跑不了"最常见的解药,换卡/插拔 eGPU 同理;两者都能从注册表稳定读到
    /// (<see cref="GpuInfo.GetAdapterNames"/> / <see cref="GpuInfo.GetDriverVersions"/>,NVIDIA/AMD/Intel 通用)。
    /// 读不到时返回空串 ⇒ 调用方不做环境判断(宁可按"没变"处理,也不误废掉好结论)。</summary>
    private static string AudioDmlDeviceSignature()
    {
        try
        {
            var names = GpuInfo.GetAdapterNames();
            var vers = GpuInfo.GetDriverVersions();
            if (names.Count == 0) return "";
            var parts = new List<string>();
            for (int i = 0; i < names.Count; i++)
            {
                string v = i < vers.Count ? vers[i] : "";
                parts.Add(string.IsNullOrWhiteSpace(v) ? names[i] : names[i] + "@" + v);
            }
            parts.Sort(StringComparer.OrdinalIgnoreCase);   // 枚举顺序可能变,排序后比较才稳定
            return string.Join("; ", parts);
        }
        catch { return ""; }
    }

    /// <summary>键里的"模型"段只取**文件名**(不是全路径):把模型目录搬到别处、或用户机器路径不同,
    /// 结论照样有效;大小写/分隔符差异由账本的归一化吃掉。</summary>
    private static string AudioVerdictModelKey(string modelPath)
    {
        try { return Path.GetFileName(modelPath) is { Length: > 0 } name ? name : modelPath; }
        catch { return modelPath; }
    }

    /// <summary>音频域:本机是否已有生效的"这个模型 + 这张卡跑不了 DML"结论(true = 别再试)。
    /// 【契约】返回 false(不拦)= 没结论 / 文件损坏 / 结论过期 / 读取出错 ⇒ **照现状试一次**;
    /// 绝不把没测过的机器一刀切成 CPU。
    /// 【日志只报一次/键/进程】批量处理几十个音频时,每件都报一遍同一句会把日志刷满
    /// (仓库里 F4 那条教训:694 条 WARN 里 676 条是同文重复)。</summary>
    internal static bool AudioDmlVerdictDenied(int device, string modelPath)
    {
        if (device < 0) return false;
        try
        {
            string key = AudioVerdictModelKey(modelPath);
            bool attempt = AudioVerdictLedger()
                .ShouldAttempt(AudioDmlVerdictDomain, key, device, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (!attempt && _audioVerdictSkipLogged.TryAdd(key + "|" + device, 0))
                AppLogger.Info($"[结论] 音频分离按本机落盘结论直接走 CPU(不再白试 DML):模型 {key} · DML 设备 {device}"
                    + " 已实测跑不动且结论未过期(想强制重试:删掉 %LOCALAPPDATA%\\ALHPro\\settings\\dml-verdicts.txt 后重启软件)");
            return !attempt;
        }
        catch { return false; }
    }

    /// <summary>已经用"落盘结论"跳过过的 (模型, 设备),用于把上面那句日志压成一次/键/进程。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _audioVerdictSkipLogged = new();

    /// <summary>把账本写回落盘文件。失败只记日志:这只是"下次少等 5~9 秒"的优化,绝不能影响本次处理。</summary>
    private static void SaveAudioVerdicts(AlhPro.Core.DmlVerdictLedger ledger)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // 【2026-09-24】写回时带上本机"显卡+驱动"签名:换驱动/换卡后,下次读回会整份作废重测。
            File.WriteAllText(AudioDmlVerdictFile,
                AlhPro.Core.DmlVerdictLedger.Format(ledger.Snapshot(now), AudioDmlDeviceSignature()));
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[结论] 音频分离 DML 结论落盘失败(不影响本次处理,只是下次启动还会再试一次):{ex.Message}");
        }
    }

    /// <summary>记一次音频域 DML 失败并落盘(所以结论**跨进程**累计)。
    /// <param name="inProcessDenied">进程内连击表是否已判定该设备不可用。true ⇒ 落盘结论至少也要一样严:
    /// 进程内都已经不再试了,没有理由让重启后的新进程反而更宽松(那正是"每个会话重新白试"的来源)。
    /// 返回 true = 落盘否定结论已生效(调用方据此只提示一次)。</summary>
    internal static bool NoteAudioDmlFailure(int device, string modelPath, string detail, bool inProcessDenied)
    {
        if (device < 0) return false;
        try
        {
            var ledger = AudioVerdictLedger();
            string key = AudioVerdictModelKey(modelPath);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool denied = ledger.NoteFailure(AudioDmlVerdictDomain, key, device, now, detail);
            if (inProcessDenied && !denied)
            {
                ledger.NoteDenial(AudioDmlVerdictDomain, key, device, now, detail);
                denied = true;
            }
            SaveAudioVerdicts(ledger);
            return denied;
        }
        catch { return false; }
    }

    /// <summary>结构性失败:DirectML **建会话**就抛异常(provider 都挂不上,同一进程里再试必然再失败一次)。
    /// 直接把落盘结论判死,不等跨进程攒到 3 次 —— 与进程内 <see cref="NoteDmlSessionCreationFailure"/> 同口径。</summary>
    internal static void NoteAudioDmlDenial(int device, string modelPath, string detail)
    {
        if (device < 0) return;
        try
        {
            var ledger = AudioVerdictLedger();
            ledger.NoteDenial(AudioDmlVerdictDomain, AudioVerdictModelKey(modelPath), device,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), detail);
            SaveAudioVerdicts(ledger);
        }
        catch { }
    }

    /// <summary>音频域 GPU 推理成功 → 清除该键的失败结论(下次启动不会又被判"跑不了")。
    /// 【为什么不必每次都写文件】成功是按【分块】回调的(一首歌 40 个分块):账本里已经是有效成功结论时
    /// 直接返回,只有"第一次成功"或"上一次失败过"才落一次盘。</summary>
    internal static void NoteAudioDmlSuccess(int device, string modelPath)
    {
        if (device < 0) return;
        try
        {
            var ledger = AudioVerdictLedger();
            string key = AudioVerdictModelKey(modelPath);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (ledger.Verdict(AudioDmlVerdictDomain, key, device, now) == true) return;   // 已是成功结论,无需再写
            bool cleared = ledger.NoteSuccess(AudioDmlVerdictDomain, key, device, now, "推理成功(session.Run)");
            SaveAudioVerdicts(ledger);
            if (cleared)
                AppLogger.Info($"[结论] 音频分离 DML 已实测成功(设备 {device} · 模型 {key}):已清除本机落盘结论里的否定记录");
        }
        catch { }
    }

    /// <summary>熔断 DirectML:记录设备号、置进程级失效标志,并只提示一次(后续批次静默快速失败,不刷屏)。</summary>
    internal static void TripDmlDead(int dmDevice, Exception ex)
    {
        Volatile.Write(ref _dmlDead, 1);
        if (Interlocked.CompareExchange(ref _dmlDeadWarned, 1, 0) == 0)
        {
            AppLogger.Warn($"⚠ GPU 已被系统摘除/挂死(DirectML 设备 {dmDevice}:{ex.Message.Split('\n')[0]})。"
                + "该错误在本进程内不可恢复,已停止所有 GPU 超分尝试;超分批次将回退为源帧缩放(不跑慢速 CPU)。"
                + "请重启软件后重试;若重启后仍出现,多为显存不足或显卡驱动问题——建议关闭其他占用显存的程序并更新显卡驱动。");
        }
    }

    // ---- DirectML 建会话失败的完整诊断(第 1 项)----

    /// <summary>把 DirectML 建会话 / provider 注册的失败整理成**一行可定性的完整诊断**。
    /// 【为什么必须有】原日志只留 "DirectML 不可用/探测没成功",拿不到根因 —— 诊断包里只能看到
    /// "显示 GPU、实际跑 CPU",分不清是显存不足(0x8007000E)、设备被摘除(0x887A0005/6),
    /// 还是 provider 注册失败。三者处置完全不同(关软件腾显存 / 更新驱动重启 / 驱动重装),
    /// 没有 HRESULT 就只能靠猜。
    /// 一行里同时给出:尝试的设备号、异常类型、**HRESULT(十六进制)**、Message 首行、
    /// 以及【InnerException 链】每一层的类型与 HRESULT —— ONNX Runtime/DirectML 常把真正的
    /// DXGI 错误埋在两三层 InnerException 里(且内层 Message 常常为空,只有 HRESULT 有信息)。
    /// 末尾附上 GpuFault 的判定结论,便于一眼看出"会不会落 CPU"。</summary>
    internal static string DescribeDmlFailure(string stage, int dmlDevice, Exception? ex)
    {
        if (ex == null) return $"DirectML 失败诊断[阶段={stage}, 设备号={(dmlDevice < 0 ? "(未解析/-1)" : dmlDevice.ToString())}, 无异常对象]";
        var sb = new System.Text.StringBuilder();
        sb.Append("DirectML 失败诊断[阶段=").Append(stage)
          .Append(" | 设备号=").Append(dmlDevice < 0 ? "(未解析/-1)" : dmlDevice.ToString())
          .Append(" | 异常=").Append(ex.GetType().Name)
          .Append(" | HRESULT=0x").Append(((uint)ex.HResult).ToString("X8"))
          .Append('(').Append(ClassifyDmlHresult((uint)ex.HResult)).Append(')')
          .Append(" | Message=").Append(FirstLine(ex.Message));
        var inner = ex.InnerException;
        for (int depth = 1; inner != null && depth <= 4; depth++, inner = inner.InnerException)
        {
            sb.Append(" | Inner").Append(depth).Append("[类型=").Append(inner.GetType().Name)
              .Append(", HRESULT=0x").Append(((uint)inner.HResult).ToString("X8"))
              .Append('(').Append(ClassifyDmlHresult((uint)inner.HResult)).Append(')')
              .Append(", Message=").Append(FirstLine(inner.Message)).Append(']');
        }
        sb.Append(AlhPro.Core.GpuFault.IsPersistentDeviceError(ex)
            ? " | 判定=持久性设备错误(设备已被系统摘除,不落 CPU,直接重抛)"
            : " | 判定=非持久性(可回退 CPU / 可换设备重试)");
        return sb.ToString();
    }

    /// <summary>把一个 HRESULT 翻成中文定性(便于一眼分辨"显存不足 / 设备摘除 / provider 注册失败")。
    /// 只做已知码的映射;未知码返回 "未知错误码",绝不猜测成因。
    /// 0x8007000E = E_OUTOFMEMORY(HRESULT_FROM_WIN32(ERROR_OUTOFMEMORY)):
    ///   DirectML 建会话时常见于【显存/共享内存不足】(真机诊断包里的音频分离 DML 就是这个码)。
    /// 0x887A0005/06/07/20 = DXGI DEVICE_REMOVED/HUNG/RESET/DRIVER_INTERNAL_ERROR:设备级失效。
    /// 0x80004005 = E_FAIL:provider 注册/设备创建被拒绝(驱动不完整、DML 运行时不匹配等)。
    /// 0x80070057 = E_INVALIDARG:设备号越界/参数非法(代码侧问题,不是硬件问题)。</summary>
    internal static string ClassifyDmlHresult(uint hr) => hr switch
    {
        0x8007000Eu => "内存/显存资源不足 E_OUTOFMEMORY",
        0x887A0005u => "GPU 设备已被摘除 DXGI_ERROR_DEVICE_REMOVED",
        0x887A0006u => "GPU 设备挂死 DXGI_ERROR_DEVICE_HUNG",
        0x887A0007u => "GPU 设备已重置 DXGI_ERROR_DEVICE_RESET",
        0x887A0020u => "显卡驱动内部错误 DXGI_ERROR_DRIVER_INTERNAL_ERROR",
        0x80004005u => "E_FAIL(provider 注册/设备创建被拒绝,多为驱动或 DirectML 运行时不匹配)",
        0x80070057u => "E_INVALIDARG(设备号/参数非法,属代码或编号空间问题)",
        0x80070005u => "E_ACCESSDENIED(权限不足)",
        0x00000000u => "S_OK(无错误码)",
        _ => "未知错误码",
    };

    /// <summary>Message 首行(去掉换行与超长尾部):ONNX/DirectML 的 Message 常常是几十行堆栈,
    /// 首行才是人话;截断是为了不让一行日志变成几百行。</summary>
    private static string FirstLine(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "(无消息)";
        int nl = s.IndexOfAny(new[] { '\r', '\n' });
        var line = nl > 0 ? s.Substring(0, nl) : s;
        line = line.Trim();
        if (line.Length == 0) return "(消息首行为空)";
        return line.Length > 300 ? line.Substring(0, 300) + "…" : line;
    }

    /// <summary>按"是否持久性设备错误"选级别记录 DirectML 失败:持久性用 Error(带堆栈,同步落盘),
    /// 其余用 Warn。【不要刷屏】调用方必须先过 once 闩锁(_dmlWarned / _dmlBrokenSessions),
    /// 本方法只负责"把一次失败写完整"。</summary>
    internal static void LogDmlFailure(string stage, int dmlDevice, Exception ex)
    {
        string detail = DescribeDmlFailure(stage, dmlDevice, ex);
        if (AlhPro.Core.GpuFault.IsPersistentDeviceError(ex)) AppLogger.Error("⚠ " + detail, ex);
        else AppLogger.Warn("⚠ " + detail);
    }

    /// <summary>运行期实测到"目标 DML 设备建不出会话"时,把完整原因写进 DmlUnavailableReason(第 1 项:
    /// 让诊断包与界面提示拿得到根因)。**不改 DmlFallbackOk**:它的语义是"启动探测的结论",
    /// 运行期失效另有 _dmlBrokenSessions / 连击表 / DmlDeviceDead 各自负责,不在这里越权改写。</summary>
    private static void SetDmlUnavailableByRuntime(int dmlDevice, Exception ex)
    {
        try
        {
            if (_dmlFirstOk >= 0) return;   // 启动探测已确认可用:运行期个例不覆盖"可用"这个结论
            _dmlUnavailableReason = DescribeDmlFailure("运行期建 DirectML 会话", dmlDevice, ex);
        }
        catch { }
    }

    // ---- 本进程 CPU 会话(第 4 项①:显式限制 ONNX 线程数)----

    /// <summary>**所有 CPU(非 DirectML)会话的 SessionOptions 都必须走这里**。
    /// 【为什么】ONNX Runtime 默认(intra_op_num_threads=0)按【物理核】自建线程池,那个线程池在
    /// 本进程内、不受 Job 对象的 CPU 硬上限约束、也没有"低于正常"优先级 —— 结果就是
    /// "安全渲染写着 85%,任务管理器却是 100%,界面卡"。这里显式按 SafeRender 的 CPU 档位
    /// 给保守值(依据见 SafeRender.OnnxCpuIntraOpThreads),inter-op 恒 1(避免线程数相乘)。
    /// DirectML 会话不调用本方法:intra-op 对 GPU 路径无意义(算子跑在设备上,不是本进程线程池)。</summary>
    internal static SessionOptions NewCpuSessionOptions()
    {
        var o = new SessionOptions();
        ApplyConservativeCpuThreads(o);
        return o;
    }

    /// <summary>把"保守的 ONNX CPU 线程数"写进【已建好但尚未用于建会话】的 SessionOptions(第 4 项①)。
    /// **只在确实没有 DirectML 的会话上调用**(GPU 会话不设:算子跑在设备上,不占本进程线程池)。
    /// 两处 try 分开写:inter-op 若因 ORT 版本策略被拒,不能连带把更关键的 intra-op 一起丢掉。
    /// 设置失败只告警不抛 —— 退回 ONNX 默认(吃满物理核)虽然慢/卡,但比任务直接失败强;
    /// 而"设置失败"必须在日志里看得见(否则又会变成"以为限了线程、其实没限")。</summary>
    internal static void ApplyConservativeCpuThreads(SessionOptions opts)
    {
        int intra = SafeRender.OnnxCpuIntraOpThreads;
        try
        {
            opts.IntraOpNumThreads = intra;
            AppLogger.Info($"ONNX CPU 会话线程数:intra-op={intra}(inter-op={SafeRender.OnnxCpuInterOpThreads},"
                + $"逻辑核={Environment.ProcessorCount},CPU档位={SafeRender.EffectiveCpuLevel})—— 显式限制,避免默认按物理核吃满导致界面卡");
        }
        catch (Exception ex) { AppLogger.Warn("⚠ ONNX CPU intra-op 线程数设置失败(将退回 ONNX 默认=按物理核吃满,CPU 占用会很高):" + FirstLine(ex.Message)); }
        try { opts.InterOpNumThreads = SafeRender.OnnxCpuInterOpThreads; }
        catch (Exception ex) { AppLogger.Warn("⚠ ONNX CPU inter-op 线程数设置失败(保持默认):" + FirstLine(ex.Message)); }
    }

    // ---- DirectML 设备实测(只探【映射出的目标设备】;启动时后台探测一次)----
    private static int _dmlProbeState;   // 0=未做 1=进行中 2=完成
    private static int _dmlFirstOk = -1; // 能创建 DirectML 会话的设备号;-1 = 无可用设备
    private static volatile string _dmlUnavailableReason = "";

    /// <summary>DirectML 探测是否已完成。【必须与 DmlFallbackOk 一起看】:`DmlFallbackOk==-1` 有两种
    /// 完全不同的含义 —— "还没探测(未知)" 和 "探测完成、确认不可用(结论)"。下游(视频页处理前诊断/
    /// 内联红字提示)必须先看本标志,否则"未探测"会被当成"不可用"而误报慢速提示。</summary>
    public static bool DmlProbeCompleted => Volatile.Read(ref _dmlProbeState) == 2;

    /// <summary>DirectML 不可用的原因(完整诊断串,含卡名/错误码;可用或未探测时为空)。供【日志/诊断包】显示。</summary>
    public static string DmlUnavailableReason => _dmlUnavailableReason;

    /// <summary>给【界面】看的 DirectML 不可用原因:只说明"在哪一步失败、下一步做什么",
    /// 【绝不出现具体显卡型号】—— 用户要求提示要能覆盖所有显卡,不能像在说某一款;
    /// 完整诊断串(卡名 + HRESULT)只进日志与诊断包(DmlUnavailableReason)。</summary>
    public static string DmlUnavailableReasonForUi
    {
        get
        {
            try
            {
                return string.IsNullOrEmpty(_dmlUnavailableReason)
                    ? "在目标显卡上创建 DirectML 会话失败(错误码与卡名已写入日志)"
                    : "在目标显卡上创建 DirectML 会话失败 —— 常见原因是显存不足、显卡驱动异常、"
                      + "独显被禁用/被 GPU 模式或节能策略关掉;详细的错误码与卡名已写入日志(把日志发给作者即可定位)";
            }
            catch { return "在目标显卡上创建 DirectML 会话失败(详见日志)"; }
        }
    }

    /// <summary>解析"本次探测应该建 DirectML 会话的唯一设备号"。-1 = 解析不出。
    /// 顺序:①设置里指定的卡(尊重用户选择,经 ResolveDmlDevice 名称匹配到真卡);
    ///       ②引擎映射表里第一个【独显】对应的 DML 号(设置里的卡无效/未选时的兜底)。
    /// 【绝不遍历设备 0..3】原实现 for i in 0..3 逐个建会话:会把核显、以及 DXGI 里重复出现的同名
    /// 适配器条目(诊断包里 NVIDIA RTX 5060 在 #0/#2/#3 各有一条)一并拉起来建 DirectML 会话,
    /// 每个都要吃一份显存/共享内存 —— 这正是 8007000E(内存资源不足)的常见来源,
    /// 而且"探测到的第一个可用设备"未必是用户要用的那张卡。</summary>
    private static int ResolveProbeDmlDevice(out string why)
    {
        var tried = new System.Collections.Generic.List<string>();
        // ⓪ 【2026-10-02 事故修复】表为空必须先现场补一次引擎枚举再解析:
        //    引擎设备表为空时,设置里存的【旧编号】没有任何身份信息可以校验(见 EngineService.ToDmlDevice),
        //    旧实现就是在这个窗口把陈旧编号 1 当成 DirectML #1 = Microsoft Basic Render Driver(软件适配器),
        //    建会话报 C0262002「指定的显示适配器无效」→ 直接判「DirectML 不可用」→ 整机落 CPU,
        //    而真正能用的硬件卡(DXGI#0)一次都没被试过。这里先等一次枚举,把"空表"这个窗口关掉。
        if (VulkanCheck.Devices.Count == 0)
        {
            bool got = VulkanCheck.EnsureEnumerated(1500);
            AppLogger.Info(got
                ? "DirectML 探测:引擎设备表为空,已现场补一次枚举(成功)再解析映射目标"
                : "DirectML 探测:引擎设备表为空,现场补枚举后仍无设备(引擎没枚举到任何 Vulkan 设备)");
        }
        // ① 设置里的计算设备(用户选择优先;无效编号由 ResolveDmlDevice 内部兜底到推荐独显)
        try
        {
            int want = AppSettings.GpuIndex;
            if (want >= 0)
            {
                int dm = EngineService.ResolveDmlDevice(want);
                if (dm >= 0)
                {
                    why = $"设置的计算设备 #{want} 经名称匹配 → DirectML #{dm}";
                    return dm;
                }
                tried.Add($"设置设备#{want}({GpuInfo.GetEngineDeviceName(want)})未匹配到 DirectML 设备");
            }
            else tried.Add("设置的计算设备=-1(用户选了 CPU)");
        }
        catch (Exception ex) { tried.Add("设置设备解析异常:" + ex.GetType().Name); }
        // ② 引擎映射表里第一个独显
        try
        {
            var devs = VulkanCheck.Devices;
            if (devs.Count == 0) tried.Add("引擎设备表为空(未枚举)");
            foreach (var d in devs)
            {
                if (GpuInfo.IsIntegratedGPU(d.Name)) continue;   // 核显不探(慢且不是用户要的卡)
                int dm = EngineService.ToDmlDevice(d.Id);
                if (dm >= 0)
                {
                    why = $"引擎映射表第一个独显 引擎#{d.Id}({d.Name}) → DirectML #{dm}";
                    return dm;
                }
                tried.Add($"引擎#{d.Id}({d.Name})未匹配到 DirectML 设备");
            }
        }
        catch (Exception ex) { tried.Add("引擎映射解析异常:" + ex.GetType().Name); }
        // ③ 【新增·2026-10-02】引擎设备表里没有可用独显(独显被禁用/驱动异常/笔记本切到仅核显模式,
        //    或本进程还没枚举出设备)→ 退到 DXGI 硬件适配器里挑一张能用的(绝不含软件适配器)。
        //    这是"全修"要求里的降级路径:目标卡不可用时宁可降级到另一张【硬件】GPU 并明确留痕,
        //    也不要静默让整机落 CPU;若只能降级到核显,会显式 Warn(用户可在设置里改回 CPU)。
        try
        {
            int fb = EngineService.PickFallbackDmlDevice(out var fbWhy);
            if (fb >= 0)
            {
                why = $"指定的独显不可用,已降级使用其它硬件 GPU → DirectML #{fb}({fbWhy})";
                AppLogger.Warn("⚠ DirectML 探测:" + why
                    + ";常见原因:独显被禁用(设备管理器代码 22)/驱动异常(代码 43)/笔记本被切到「仅核显/Eco 省电」模式。"
                    + "如不想用核显,可在设置里把「计算设备」改成 CPU。");
                return fb;
            }
            tried.Add("DXGI 硬件适配器兜底:" + fbWhy);
        }
        catch (Exception ex) { tried.Add("DXGI 兜底异常:" + ex.GetType().Name); }
        why = string.Join(";", tried);
        return -1;
    }

    /// <summary>探测用模型:**任一可用的超分 ONNX**(ESRGAN x4plus → waifu2x → 动漫)。
    /// 【为什么不能用 FindModel() 一个】机器上不一定装了 x4plus 那个通用模型(仓库/安装包里
    /// realesrgan 目录常常只有 realesr-animevideov3.onnx,waifu2x 目录只有 waifu2x-cunet2x.onnx),
    /// 而视频超分在 50 系/无独显机器上走的正是 **waifu2x ONNX** 这条路 ——
    /// 若探测只认 x4plus,这种机器上探测会因"模型缺失"而永远拿不到 DirectML 结论,
    /// 于是又回到"静默落 CPU、日志里没有根因"的老问题。任一模型都能建 DirectML 会话,
    /// 探测只需要"能不能在该设备上把会话建起来"这一个事实。
    /// 【2026-11-14】补上 wdn 与 RIFE 两份:原来只有 x4plus/waifu2x/动漫,机器上只装了 wdn 或只装了
    /// rife49.onnx 时探测仍拿不到模型 ⇒ 明明有 ONNX 可跑却被判"DirectML 不可用"。模型集还必须是
    /// `HasAnyOnnxModel()` 的唯一来源,否则"要不要探测"与"探出来算不算可用"会各说一套。</summary>
    internal static string? FindProbeModel()
        => FindWdnModel() ?? FindModel() ?? FindWaifu2xModel() ?? FindAnimeVideoModel()
           ?? ALHPro.RifeOnnxService.FindModel();

    /// <summary>实测 DirectML 设备是否可用 —— **只探映射出的那一个目标设备**(见 ResolveProbeDmlDevice)。
    /// 目标设备建会话失败时,再退到"引擎映射表里第一个独显"重试一次(最多 2 次,不是 0..3 的遍历)。
    /// 结果供 EngineService.ToDmlDevice 在"名字匹配失败"时兜底,也供 PickDevice / 界面提示判定。
    /// 幂等;失败时留下**完整原因**(DescribeDmlFailure 的 HRESULT/类型/Message/InnerException),
    /// 并置 DmlFallbackOk=-1(=-1 仍表示不可用,公开签名与语义不变)。
    /// 注意区分持久性设备错误:那类错误照样只记日志(本函数只做探测,不做熔断),不改变既有重抛行为。</summary>
    public static async Task<int> EnsureDmlProbeAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _dmlProbeState, 1, 0) != 0)
            return _dmlFirstOk;   // 已在做或被别人做过
        int nextState = 2;
        try
        {
            // 探测模型:任一可用的超分 ONNX(见 FindProbeModel —— 只认 x4plus 会在只装了 waifu2x
            // / 动漫模型(视频超分实际用的那两个)的机器上永远探不出结论)。
            var model = FindProbeModel();
            if (model == null)
            {
                _dmlUnavailableReason = "未找到任何超分 ONNX 模型(" + Path.Combine(EngineService.EnginesDir, "realesrgan")
                    + " 与 " + Path.Combine(EngineService.EnginesDir, "waifu2x") + " 下都没有),无法用建会话的方式实测 DirectML";
                AppLogger.Warn("⚠ DirectML 不可用 — " + _dmlUnavailableReason + ";DmlFallbackOk 保持 -1(下游按不可用处理)。");
                return _dmlFirstOk;
            }
            int target = ResolveProbeDmlDevice(out var why);
            if (target < 0)
            {
                _dmlUnavailableReason = $"无法解析出要探测的 DirectML 设备号({why})";
                AppLogger.Warn("⚠ DirectML 不可用 — " + _dmlUnavailableReason
                    + "。已【不再】遍历设备 0..3(会把核显与 DXGI 里重复的同名适配器条目一并拉起建会话,是 8007000E 内存资源不足的常见来源)。"
                    + "DmlFallbackOk=-1(明确按不可用处理),下游将改用 CPU 或回退源帧。");
                return _dmlFirstOk;
            }
            ct.ThrowIfCancellationRequested();
            int ok = TryProbeDmlDevice(model, target, out var fail);
            if (ok < 0)
            {
                // 目标设备建不出会话:退到"引擎映射表里第一个独显"再试一次(若与目标不同)。
                // 【2026-10-02 修复】引擎表里没有独显时(独显被禁用/未被枚举),再退到 DXGI 硬件适配器兜底 ——
                // 否则这台机器会从"目标卡不可用"直接跳到"DirectML 完全不可用 → 整机 CPU"。
                int second = FirstDiscreteDmlDevice();
                string secondWhy = "引擎映射表里第一个独显";
                if (second < 0 || second == target)
                {
                    int fb = EngineService.PickFallbackDmlDevice(out var fbWhy);
                    if (fb >= 0 && fb != target) { second = fb; secondWhy = "DXGI 硬件适配器兜底(" + fbWhy + ")"; }
                }
                if (second >= 0 && second != target)
                {
                    AppLogger.Warn($"⚠ DirectML 探测:目标设备 #{target} 建会话失败,再试{secondWhy} → DirectML #{second}");
                    ok = TryProbeDmlDevice(model, second, out var fail2);
                    if (ok < 0) _dmlUnavailableReason = $"{fail} ; 兜底设备 #{second}:{fail2}";
                    else { _dmlFirstOk = ok; _dmlUnavailableReason = ""; }
                }
                else _dmlUnavailableReason = fail;
            }
            else
            {
                _dmlFirstOk = ok;
                _dmlUnavailableReason = "";
            }
            if (_dmlFirstOk < 0)
                AppLogger.Warn($"⚠ DirectML 不可用(实测建会话失败,{why}) — {_dmlUnavailableReason}"
                    + "。DmlFallbackOk=-1 = 明确的「DirectML 不可用」结论(不是「还没探」);"
                    + "ONNX 超分/补帧在对应路径上会改用 CPU 或回退源帧,并非静默跳过。");
        }
        catch (OperationCanceledException)
        {
            nextState = 0;   // 取消:状态复位,下次调用可重新探测(不把"被取消"钉成"不可用"的结论)
            AppLogger.Info("DirectML 探测:已取消,状态复位(下次调用会重新探测)");
        }
        catch (Exception ex)
        {
            _dmlUnavailableReason = DescribeDmlFailure("EnsureDmlProbeAsync(探测外层意外异常)", -1, ex);
            AppLogger.Error("⚠ DirectML 探测意外失败(按不可用处理):" + _dmlUnavailableReason, ex);
        }
        finally { Volatile.Write(ref _dmlProbeState, nextState); }
        await Task.CompletedTask;   // 保持 async 签名(调用方统一 await;探测本身同步,已在后台任务中跑)
        return _dmlFirstOk;
    }

    /// <summary>引擎映射表里第一个独显 → DirectML 设备号(-1 = 没有/不匹配)。</summary>
    private static int FirstDiscreteDmlDevice()
    {
        try
        {
            foreach (var d in VulkanCheck.Devices)
            {
                if (GpuInfo.IsIntegratedGPU(d.Name)) continue;
                int dm = EngineService.ToDmlDevice(d.Id);
                if (dm >= 0) return dm;
            }
        }
        catch { }
        return -1;
    }

    /// <summary>对【一个】设备号做一次真实探测(建 DirectML 会话)。成功返回该设备号,失败返回 -1 并把
    /// 完整诊断写入 fail(含 HRESULT/类型/Message/InnerException)。只建会话、不推理(探测极轻)。</summary>
    private static int TryProbeDmlDevice(string model, int dmlDevice, out string fail)
    {
        fail = "";
        try
        {
            var opts = new SessionOptions();
            opts.AppendExecutionProvider_DML(dmlDevice);
            using var s = new InferenceSession(model, opts);   // DML 设备创建失败 → 抛 → 该号不可用
            AppLogger.Info($"DirectML 探测:设备 #{dmlDevice} 建会话成功(只探这一个映射目标,不再遍历 0..3)");
            return dmlDevice;
        }
        catch (Exception ex)
        {
            fail = DescribeDmlFailure("EnsureDmlProbeAsync → AppendExecutionProvider_DML + new InferenceSession", dmlDevice, ex);
            LogDmlFailure("DirectML 探测(设备 #" + dmlDevice + " 建会话)", dmlDevice, ex);
            return -1;
        }
    }

    /// <summary>实测可用的 DirectML 设备号(-1=未探测/不可用;与 DmlProbeCompleted 一起看才能区分)。</summary>
    public static int DmlFallbackOk => _dmlFirstOk;

    /// <summary>CPU(ONNX)逐帧超分的【保守】秒/帧常数(1080p 源面积基准)。第 3 项:预估"落到 CPU 后要多久"。
    /// 【取值来源 —— 不是编的,是两处真实实测中【较小】的那个】
    /// ① 本项目既有的 GPU 逐帧常数在 AlhPro.Core.VideoPipeline:1080p 单帧 waifu2x≈0.18 秒、realesrgan≈0.45 秒
    ///    (ncnn-Vulkan GPU 实测);
    /// ② 真实诊断包实测:RTX 5060 Laptop(Blackwell)+ Ryzen 9 8940HX(32 线程)的机器上,DirectML 建会话失败后
    ///    ONNX 超分静默落 CPU,日志实测 35 秒 3 帧、64 秒 8 帧 → **≈8 秒/帧**(同一素材同一参数);
    /// ③ 本机复测(2026 验证工程 _dmlfix_verify,真实 EsrganOnnxService 代码,i7-12650H 16 线程、
    ///    本次新增的 intra-op=6 限制下):waifu2x-cunet2x 1080p 源帧 = **12.6 秒/帧**
    ///    (768² 小图 3.0 秒/帧 @ 并行度 5.5 核,1080p 12.6 秒/帧 @ 5.2 核);
    /// ④ 8 / 0.18 ≈ 44 倍 —— 与"CPU 逐帧神经网络推理比 GPU 慢一到两个数量级"的常识量级一致
    ///    (项目内另有"极小输入下 CPU 反而快 13/19 倍"的实测,那只在 96px 级小图上成立,不能用来做保守预估)。
    /// 【取 8.0,即两处实测中较小的那个】含义要说清楚:该常数在【更慢的 CPU 上会低估】(本机实测 12.6,已是 8 的 1.6 倍)。
    /// 之所以仍取 8.0:它对应本报告的真实故障场景(同一台机器、同一引擎、DirectML 不可用 → CPU),
    /// 且面积项已按源像素线性放大;界面/日志里因此【明确写出"秒/帧来源"并注明实际可能更慢】,
    /// 而不是把预估值当成承诺。若将来拿到更多机器数据,应上调本常数(只允许上调:宁可高估,不可低估)。
    /// 按【源】面积线性缩放(ONNX 模型是固定 4x 或 2x 的,推理成本只取决于模型输入=源帧尺寸,
    /// 与用户选的输出倍率无关,因此这里【不】再乘倍率 —— 乘了会和面积项重复放大)。
    /// 命中 PerfMemory 实测时取 max(实测, 本常数):只增不减,避免"上次是 GPU 跑的 0.18 秒/帧"把 CPU 预估压低。</summary>
    public const double CpuSecondsPerFrame1080p = 8.0;

    /// <summary>预估"若超分落到 CPU,该阶段约需多少秒"。frames = 待超分帧数(= 源帧数,补帧在超分之后放大帧数)。
    /// measuredPerFrame1080p:调用方从 PerfMemory 查到的同配置实测秒/帧(1080p 基准;没有传 null 或 0)。
    /// perFrame 为出参:实际采用的"秒/帧"(1080p 基准×面积),供界面显示"约 X 秒/帧"。</summary>
    public static double EstimateCpuUpscaleSeconds(long frames, int srcW, int srcH, double measuredPerFrame1080p, out double perFrame)
    {
        double areaN = Math.Max(0.25, (double)Math.Max(1, srcW) * Math.Max(1, srcH) / 2073600.0);   // 与 PerfMemory/VideoPipeline 同口径
        double basePer = Math.Max(CpuSecondsPerFrame1080p, measuredPerFrame1080p > 0 ? measuredPerFrame1080p : 0);
        perFrame = basePer * areaN;
        return Math.Max(0, frames) * perFrame;
    }

    /// <summary>DirectML 不可用时的一次性明确提示(避免"静默掉 CPU → 慢几倍 → 以为不能用")。
    /// 【2026-10-02 事故修复】原文案一口咬定"建议更新显卡驱动(50 系需较新驱动)";而真机诊断包里
    /// 驱动本来就是最新的、显卡驱动状态也正常,只是【没被引擎/DXGI 枚举到】—— 这句话把用户引向了
    /// 错误的处置方向。现在:①只陈述事实(在哪个设备上建会话失败了);②若注册表里看得见某张卡
    /// 而引擎/DXGI 枚举都没有它,附上 GpuVisibility.DescribeMissingGpu 的逐条处置
    /// (设备管理器代码 22/43、笔记本 GPU 模式、重启)。</summary>
    private static void WarnDmlUnavailable(string detail)
    {
        if (_dmlWarned) return;
        _dmlWarned = true;
        AppLogger.Warn($"⚠ GPU 加速(DirectML)不可用 — {detail}。已自动改用 CPU(稳定但慢数倍)。"
            + "本结论来自「在目标设备上真实建 DirectML 会话失败」的实测,不是驱动版本推断 —— "
            + "请按下面的处置逐条排查,不要盲目更新驱动。\n" + DmlUnavailableAdvice(includeCardName: true));
    }

    /// <summary>DirectML 不可用时给用户的【可执行处置】文案(日志 / 弹窗 / 内联提示共用)。
    /// 若发现"注册表里看得见、但两套枚举里都没有"的显卡,直接给出该卡的状态 + 逐条处置;
    /// 否则给通用排查顺序。不再写"建议更新显卡驱动(50 系需较新驱动)"这种把用户带偏的结论。
    /// 【includeCardName】默认 false:给界面看的文案【不点具体型号】,提示要能覆盖所有显卡;
    /// 只有写日志/诊断包时才传 true,那里需要精确卡名来定位。</summary>
    public static string DmlUnavailableAdvice(bool includeCardName = false)
    {
        try
        {
            var regNames = GpuInfo.GetAdapterNames();                        // 注册表枚举:硬件始终看得见
            var engineNames = new System.Collections.Generic.List<string>();
            foreach (var d in VulkanCheck.Devices) engineNames.Add(d.Name);
            var dxgiNames = new System.Collections.Generic.List<string>();
            foreach (var a in EngineService.HardwareDxgiAdapters()) dxgiNames.Add(a.Name);
            var missing = AlhPro.Core.GpuVisibility.MissingFromEnumerations(regNames, engineNames, dxgiNames);
            if (missing.Count > 0)
                return AlhPro.Core.GpuVisibility.DescribeMissingGpu(missing[0], GpuStatusProbe.ProblemCodeOf(missing[0]), includeCardName);
        }
        catch { }
        return "没检测到「注册表可见却枚举不到」的显卡,按下面顺序排查:"
            + "①把 GPU 模式切回「混合输出 / 独显优先」,然后点软件里的「重新检测」;"
            + "②设备管理器 → 显示适配器,确认显卡没被禁用、没有黄色感叹号(问题代码 43 就重装/更新驱动后重启);"
            + "③设置里把「计算设备」换成另一张能看到的卡;"
            + "④重启电脑后再试。";
    }

    /// <summary>按输入尺寸选择 ONNX 推理设备:大图(>256px)→ DirectML GPU(快,实测 512→2048 快 7.7 倍);
    /// 小图 → CPU(小任务 GPU 启动开销 > 算力收益,实测 96px GPU 反而慢 13 倍)。
    /// wantsGpu=false(调用方要求纯 CPU,如抠图)时返回 -1。</summary>
    public static int PickDevice(int width, int height, bool wantsGpu = true)
    {
        if (!wantsGpu) return -1;
        int maxSide = Math.Max(width, height);
        if (maxSide <= 256) return -1;   // 小图:CPU 更快(不折腾 GPU)
        // 【2026-11-14】GpuIndex<0 不再直接判 CPU:设置页早已没有「CPU 计算」选项,
        // 剩下的 -1 只可能是自检自动降级(Vulkan 挂了)或老版本存下的值 —— 那种机器上 DirectML 往往还好用,
        // 直接返回 -1 会把还能 GPU 加速的 ONNX 拖回 CPU(真机:RTX 5060 被估成 44 小时)。
        if (AppSettings.GpuIndex < 0 && !VulkanCheck.DmlAvailable()) return -1;
        // 【修复】判定 DirectML 是否可用:用"直接调用 DirectML 建会话"的实测结果(EnsureDmlProbeAsync → _dmlFirstOk),
        // 而不是用 VulkanCheck.GpuAvailable——Vulkan 与 DirectML 是两套完全不同的运行时,
        // 之前用 Vulkan 判定会在"DirectML 可用但 Vulkan 检测失败(无 Vulkan runtime/驱动缺/某 GPU Vulkan 支持不全)"
        // 的机器上误判为不可用,把 ONNX 超分/视频超分静默拖回 CPU(表现为:用户选了 GPU,实际 CPU 在跑)。
        // 探测结果有效(已完成)且确认无任何 DirectML 设备时才降 CPU;探测进行中/成功时走 GPU。
        if (_dmlProbeState == 2)
        {
            if (_dmlFirstOk < 0)
            {
                WarnDmlUnavailable("DirectML 无可用设备(启动自检/探测失败)");
                return -1;
            }
            // 有可用 DirectML 设备:优先用户选的 GpuIndex,否则用实测可用的第一个(避免越界/误判)
            int gpu = AppSettings.GpuIndex >= 0 ? AppSettings.GpuIndex : _dmlFirstOk;
            return gpu;
        }
        try
        {
            // 探测尚未完成(启动后极短暂窗口):保守判断,避免因 Vulkan 误判而否定 GPU
            // 【2026-10-17】改成"自检给出结论且结论是不可用"才降 CPU:旧写法 `!GpuAvailable` 在探测进行中
            // 同样是 false,等于用一次"还不知道"把用户的 GPU 静默降级成 CPU(注释说的是保守,代码做的是相反)。
            // 【2026-11-15】原来还带 `&& !EngineService.IsBlackwellGpu()` —— 那是按显卡型号给 50 系开的后门:
            // 名字不是 50 系的机器,只要 Vulkan 挂了(驱动升级未重启)就把 ONNX 判成 CPU,哪怕 DirectML 实测可用。
            // 唯一正确的判据是"两个运行时都不可用"(:VulkanCheck.NoComputeDeviceDetected),与型号无关。
            if (VulkanCheck.NoComputeDeviceDetected) return -1;
        }
        catch { }
        int fallback = AppSettings.GpuIndex >= 0 ? AppSettings.GpuIndex : 0;
        return fallback;
    }

    /// <summary>ONNX 超分一张图(4x)。scale=目标倍数(4x 原生;2x 也走 4x 再缩回)。
    /// modelPath: 指定模型;null = Real-ESRGAN 自动查找。
    /// gpuId 传入 -2 表示"自动"(按输入大小选设备);其余按传入值。
    /// <paramref name="dmlDeviceHint"/>:调用方【已经解析好】的 DirectML 设备号(与 sessionOverride 配套:
    /// 那批会话就是按它建的)。null = 未告知,由 RunTile 自行按 gpuId 解析。见 RunTile 的 C-2 说明。</summary>
    public static async Task UpscaleAsync(string input, string output, double scale,
        int gpuId = -1, IProgress<(int pct, string msg)>? progress = null, CancellationToken ct = default,
        string? modelPath = null, InferenceSession? sessionOverride = null, int? dmlDeviceHint = null, int? tileHint = null)
    {
        ct.ThrowIfCancellationRequested();
        modelPath ??= FindModel()
            ?? throw new FileNotFoundException("缺少超分模型:RealESRGAN_x4plus.onnx。");
        // -2 = 自动选设备(按输入尺寸)
        try
        {
            if (gpuId == -2 && sessionOverride == null)
            {
                using var probe = new System.Drawing.Bitmap(input);
                gpuId = PickDevice(probe.Width, probe.Height);
            }
        }
        catch { }
        ct.ThrowIfCancellationRequested();
        progress?.Report((5, "加载 ONNX 模型..."));
        await Task.Run(() => RunCore(input, output, scale, modelPath, gpuId, progress, ct, sessionOverride, dmlDeviceHint, tileHint), ct);
        progress?.Report((100, "完成"));
    }

    /// <summary>ONNX 目录批处理(视频逐帧超分用):遍历 inputDir 的 PNG,逐帧 UpscaleAsync 输出到 outputDir。
    /// 供视频超分在 50 系/无独显设备走 ONNX(不走会退出的 ncnn-vulkan)。modelPath=null 用 Real-ESRGAN。
    /// 【并行优化】视频超分逐帧并行:早期串行(被共享缓存锁串行化,GPU 只用了单路)。
    /// 现用 2 路独立 DirectML 会话并行(实测 2 路 ≈1.25x,tile 分块下 GPU 算力爬升;3/4 路不再增益,仅显存吃紧)。
    /// 仍保留逐帧进度 + 取消,失败帧回退原帧(不中断)。</summary>
    public static async Task UpscaleDirAsync(string inputDir, string outputDir, double scale,
        int gpuId = -1, IProgress<(int pct, string msg)>? progress = null, CancellationToken ct = default,
        string? modelPath = null, int globalBaseFrames = 0, int globalTotalFrames = 0, Func<Task>? pauseWait = null,
        int pctLo = 0, int pctHi = 0)
    {
        var files = Directory.EnumerateFiles(inputDir, "*.*")
            .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Directory.CreateDirectory(outputDir);
        if (files.Length == 0) return;
        modelPath ??= FindModel()
            ?? throw new FileNotFoundException("缺少超分模型:RealESRGAN_x4plus.onnx。");
        // -2 = 每帧自动选设备(视频帧通常大,落 GPU;小帧自动 CPU)
        bool auto = gpuId == -2;
        // 决定会话数:GPU 走 2 路并行(DirectML 多会话);CPU 保持 1(CPU 多会话每帧建会增加开销)
        bool wantGpu = auto ? true : gpuId >= 0;
        // 【熔断快速失败】DirectML 已被系统摘除/挂死(887A0005/887A0006):本进程内不可能恢复,再建会话、再逐帧试
        // 都必然失败。立刻抛出让调用方按【批次】回退源帧(几十秒),而不是每批重来一遍(几小时)。
        // wantGpu=false 表示调用方明确要 CPU(本机无 GPU 可用)——那是唯一允许用 CPU 的场景,不在此列。
        if (wantGpu && DmlDeviceDead)
            throw new InvalidOperationException(
                "GPU(DirectML)已被系统摘除/挂死,本进程内无法恢复——已停止超分尝试(不降级到慢速 CPU)。请重启软件后重试。");
        // 逐帧进度用【全局帧】(跨批次累计),显示"超分 第 N 帧 / 共 M 帧",百分比按全局帧算
        bool global = globalTotalFrames > 0;
        // 【修复 用户落到核显】auto(-2)此前硬编码设备 0:混合显卡(AMD/Intel 核显+独显)机上
        // Vulkan 设备 0 往往是核显,视频超分会静默跑核显(慢).改成用启动自检已纠偏的
        // AppSettings.GpuIndex(=实测可用的独显 ncnn 编号),经 ToDmlDevice 名匹配映射到正确 DirectML 卡.
        // 提到循环外:每路 worker 解析出的都是同一个设备号,且熔断日志要报得出真实设备号(报 -1 会误导排查)。
        int dmDevice = !wantGpu ? -1
            : auto ? (AppSettings.GpuIndex >= 0 ? EngineService.ResolveDmlDevice(AppSettings.GpuIndex) : EsrganOnnxService.DmlFallbackOk)
            : EngineService.ResolveDmlDevice(gpuId);
        // 【C-3】想要 GPU 却解析不出合法的 DirectML 设备号(名字匹配失败返回 -1 / 启动探测未完成 / DmlFallbackOk=-1)时:直接抛。
        // 原代码会把这个非法号交给 AppendExecutionProvider_DML → 必然失败 → 被 catch 吞掉 → 静默建出【纯 CPU 会话】,
        // 于是"设置里写 GPU、实际整批 3 路 × 240 帧全跑 CPU(一整夜)"且日志里只有一条容易被忽略的 warning。
        // 这里宁可抛出:VideoService 会按【批次】回退源帧/改走 ncnn 重跑,不会静默锁 CPU。
        if (wantGpu && dmDevice < 0)
            throw new InvalidOperationException(
                $"ONNX 超分:无法把 GPU 编号 {gpuId} 映射到可用的 DirectML 设备(不降级到慢速 CPU)——"
                + "请在设置里重新选择显卡(或改选 CPU)后重试;独显被系统/GPU 模式关掉(Eco 模式、仅核显模式、被禁用)时也会出现这条。");
        // 在 DirectML 设备确定后一次性计算整批会话与分块，防止把 Vulkan 编号用作 DXGI 编号。
        var dmlVram = SafeRender.GetVramSnapshotForDml(dmDevice);
        int concurrency = AlhPro.Core.RenderPolicy.OnnxSessionConcurrency(wantGpu, dmlVram.EffectiveGb, dmlVram.FreeGb);
        int batchTile = SafeRender.GetOnnxTileSize(dmlVram);
        AppLogger.Info($"ONNX 超分路线:{(wantGpu ? $"DirectML #{dmDevice}" : "CPU")},并行 {concurrency} 路会话"
            + $"(依据:{AlhPro.Core.RenderPolicy.OnnxConcurrencyRule(wantGpu, dmlVram.EffectiveGb, dmlVram.FreeGb)};分块 {batchTile})");
        // 预创建独立会话池(每个并行 worker 一个;绕开共享缓存锁,支持并发 Run)
        // 计时起点:用于"会话已就绪(启动 X.Xs)"这一行进度(每批都会重建会话 = 每批一笔固定开销)。
        var poolStartAt = DateTime.UtcNow;
        var sessions = new Microsoft.ML.OnnxRuntime.InferenceSession?[concurrency];
        // 每个会话【真实】所在的 DirectML 设备号(-1 = 该会话其实是 CPU 会话)。绝不靠"想要 GPU"推断:
        // CPU 会话推理成功后若去清零 GPU 连击,设备级熔断就永远无法触发(见 RunTile 的 C-4 说明)。
        var sessionDml = new int[concurrency];
        for (int s = 0; s < concurrency; s++) sessionDml[s] = -1;
        int poolFailed = 0;   // 【C-3】建会话失败的 worker 数:必须留痕,不许静默少一路并行
        for (int s = 0; s < concurrency; s++)
        {
            try
            {
                // 【第 4 项①】CPU 会话必须显式限制线程数(见 ApplyConservativeCpuThreads)。
                // 显式 CPU 路线(wantGpu=false)的线程数必须在 append 结果确定之后、new InferenceSession 之前
                // 补上 —— 否则会退回"ONNX 默认吃满全部物理核"(正是 CPU 100% / 界面卡的成因)。
                var opts = new SessionOptions();
                bool onDml = false;
                bool gpuSessionFailed = false;
                if (wantGpu)
                {
                    try { opts.AppendExecutionProvider_DML(dmDevice); onDml = true; }
                    catch (Exception dmlEx)
                    {
                        // 设备被摘除/挂死时建会话本身就会抛 887A:此时绝不能静默建出 CPU 会话把整批帧跑在 CPU 上
                        // (2~3 路 × 240 帧 × 每帧几十秒 = 几小时)。原样重抛,由外层 catch 统一熔断(避免异常套两层)。
                        if (AlhPro.Core.GpuFault.IsPersistentDeviceError(dmlEx)) throw;
                        // 【不要轻易掉 CPU】DirectML 建会话失败:明确记录"卡在 GPU 哪一步",而不是静默落 CPU。
                        // 这样"4060 显示 GPU 却跑几小时"的诊断包能一眼看到是 DirectML 挂在这(驱动过旧 / DML 设备不可用)。
                        // 【第 1 项】原因升级为完整诊断(设备号/HRESULT 十六进制/异常类型/Message 首行/InnerException
                        // 类型与 HRESULT + 定性结论):只留 "原因:xxx" 时,诊断包里分不清是显存不足 0x8007000E、
                        // 设备摘除 0x887A0005/6,还是 provider 注册失败 —— 三者处置完全不同。
                        AppLogger.Warn($"⚠ ONNX DirectML 会话创建失败(本路不创建 CPU 会话兜底) — {DescribeDmlFailure("UpscaleDirAsync 预建会话池.AppendExecutionProvider_DML", dmDevice, dmlEx)}"
                            + " —— GPU 路线下绝不静默整批落 CPU:本路计为失败,下面只保留真实 DirectML 会话;若没有则本批回退源帧缩放(若持续出现请更新显卡驱动后重试)");
                        gpuSessionFailed = true;
                    }
                }
                if (gpuSessionFailed)
                {
                    // 【A3】GPU 路线建不出 DirectML 会话时不建 CPU 会话冒充 GPU;记失败,由下面回退块决定保留哪路/失败。
                    try { opts.Dispose(); } catch { }
                    sessions[s] = null;
                    poolFailed++;
                    continue;
                }
                // 【第 4 项①】到此还没有 DML(就是调用方明确要 CPU)→ 显式限制 ONNX CPU 线程数。
                // GPU 会话(onDml=true)不设:算子跑在设备上,不该被本进程线程数约束(不动正常路径)。
                if (!onDml) ApplyConservativeCpuThreads(opts);
                sessions[s] = new Microsoft.ML.OnnxRuntime.InferenceSession(modelPath, opts);
                // 【C-4 ④】只有 DML append 真的成功,这个会话才算"跑在 DML 上";否则它其实是 CPU 会话,
                // 之后绝不能拿它去清零/查询 GPU 连击表。这个号会随会话一起传给 RunTile 复用(编号空间只解析一次)。
                sessionDml[s] = onDml ? dmDevice : -1;
            }
            // 设备级失效必须往上抛:被这里吞掉就等于"熔断器又失效一次",整批照样在 CPU 上跑到天荒地老。
            // (new InferenceSession 本身也会在设备被摘除时抛 887A,同样走这条重抛。)
            catch (Exception ex) when (AlhPro.Core.GpuFault.IsPersistentDeviceError(ex))
            {
                TripDmlDead(dmDevice, ex);
                foreach (var ss in sessions) try { ss?.Dispose(); } catch { }   // 【不泄漏】已建的会话先 Dispose 再抛
                throw new InvalidOperationException(
                    $"GPU(DirectML)已被系统摘除/挂死,无法创建推理会话(不降级到慢速 CPU): {ex.Message.Split('\n')[0]}\n请重启软件后重试。", ex);
            }
            // 【C-3】原先是 `catch { sessions[s] = null; }`:零日志吞掉任何非持续性异常(OOM、非法设备号、
            // provider 注册失败)。那个 null 会让该 worker 回落到共享缓存路径(可能建出 CPU 会话)→ 整批帧里
            // 有一路静默跑 CPU,而日志一行线索都没有。现在:记日志 + 计数,下面统一降并发并明确告警。
            catch (Exception ex)
            {
                sessions[s] = null;
                poolFailed++;
                AppLogger.Warn($"⚠ ONNX 超分会话创建失败(第 {s + 1}/{concurrency} 路,原因:{ex.Message.Split('\n')[0]})");
            }
        }
        if (poolFailed > 0 || (wantGpu && Array.Exists(sessionDml, x => x < 0)))
        {
            // 【C-3/A3】会话池降级,必须显式且留痕:只保留一个可用会话(其余 Dispose,绝不泄漏)。
            // 【A3】想要 GPU 时必须优先保留【真实 DirectML 会话】(sessionDml>=0)并释放 CPU/失败会话;
            // 绝不能 Array.FindIndex(sessions) 抓到第 0 路 CPU 而把后面可用的 GPU 会话释放掉。
            int oldConcurrency = concurrency;
            bool hadAnySession = false;
            for (int s = 0; s < sessions.Length; s++) hadAnySession |= sessions[s] != null;
            int keep = -1;
            if (wantGpu)
                keep = Array.FindIndex(sessionDml, d => d >= 0);   // 只保留真实 DirectML 会话(sessionDml>=0)
            else
            {
                for (int s = 0; s < sessions.Length; s++)
                    if (sessions[s] != null) { keep = s; break; }
            }
            int released = 0;
            for (int s = 0; s < sessions.Length; s++)
            {
                if (s == keep) continue;
                released++;
                try { sessions[s]?.Dispose(); } catch { }
            }
            if (keep < 0)
            {
                // 【A3】没有任何真实 DML 会话时绝不保留 CPU 会话冒充 GPU 整批跑 CPU:
                // 明确失败(本批回退源帧缩放/上层报错),与「不落 CPU」策略一致。
                if (wantGpu)
                {
                    string msg = hadAnySession
                        ? $"ONNX 超分:想要 GPU(DirectML 设备 {dmDevice})但会话池没有建出任何真实 DirectML 会话(只有 CPU 会话)——"
                          + "按「不落 CPU」策略不整批跑 CPU,该批帧将回退源帧缩放。请更新显卡驱动/重启软件后重试。"
                        : $"ONNX 超分:想要 GPU(DirectML 设备 {dmDevice})但本批 {oldConcurrency} 路推理会话全部创建失败(不降级到慢速 CPU)——"
                          + "该批帧将回退源帧缩放。请重启软件后重试;若反复出现,建议关闭其他占用显存的程序并更新显卡驱动。";
                    AppLogger.Warn("⚠ " + msg);
                    throw new InvalidOperationException(msg);
                }
                throw new InvalidOperationException(
                    $"ONNX 超分:本批 {oldConcurrency} 路推理会话全部创建失败(不降级到慢速 CPU)——该批帧将回退源帧缩放。"
                    + "请重启软件后重试;若反复出现,建议关闭其他占用显存的程序并更新显卡驱动。");
            }
            int keptDml = sessionDml[keep];
            var keptSession = sessions[keep];
            sessions = new[] { keptSession };
            sessionDml = new[] { keptDml };
            concurrency = 1;
            AppLogger.Warn(wantGpu
                ? $"⚠ ONNX 超分:会话池不完整(目标 DirectML 设备 #{dmDevice},原 {oldConcurrency} 路)——已保留真实 DirectML 会话(设备 #{keptDml})并释放其余 {released} 路失败/CPU 会话;本批并行度降为 1,速度会变慢(原因见上一条日志)"
                : $"⚠ ONNX 超分会话池创建不完整({oldConcurrency - poolFailed}/{oldConcurrency} 成功)——本批并行度由 {oldConcurrency} 降为 1,速度会变慢(原因见上一条日志)");
        }
        // 【让"批间停顿"可见】本批的推理会话已建好 = 稳定引擎"已就绪"(会话创建 + 首帧前的准备是秒级固定开销)。
        // 视频链路每批都要走一遍这里,不说明的话用户只看到进度条在批与批之间不动,像长时间无响应。
        // 只加一行进度上报(附实际耗时),推理参数/并行度/顺序一律不变。
        try
        {
            // 百分比口径与【本批第一帧】完全相同(下面逐帧进度 d=1 时的公式):既不回退也不虚跳,
            // 免得这条"已就绪"把 ETA 的单调基准拽回去(界面 ETA 是"进度占比外推",百分比回退=剩余时间回退)。
            int readyPct = pctLo > 0 && pctHi > pctLo
                ? (int)Math.Clamp(pctLo + (globalBaseFrames + 1) * (double)(pctHi - pctLo) / Math.Max(1, globalTotalFrames), pctLo, pctHi)
                : globalTotalFrames > 0 ? (int)Math.Clamp((globalBaseFrames + 1) * 100.0 / globalTotalFrames, 0, 100) : 0;
            progress?.Report((readyPct,
                $"超分(稳定引擎)已就绪(会话启动 {(DateTime.UtcNow - poolStartAt).TotalSeconds:0.0}s,{concurrency} 路),开始处理本批 {files.Length} 帧…"));
        }
        catch { }
        try
        {
            int done = 0;
            // 【中止协调】设备被摘除后要让所有 worker 尽快停手。不在 worker 内直接抛:那样 Task.WhenAll 可能挑中
            // 兄弟 worker 的 OperationCanceledException,被上层当成"用户取消"而中止整段视频。改为记录致命异常、
            // 置中止标志,等 WhenAll 收齐后再统一抛出。
            int abortFlag = 0;
            Exception? fatal = null;
            // 【F4 日志卫生】逐帧失败不再逐帧打 WARN:真机诊断包里 694 条 WARN 有 676 条是同一句
            // "ONNX 超分失败(DirectML 设备 N 连续 3 次推理失败…)——该帧回退为源帧缩放",把真正有用的线索
            // (全黑画面/补帧降级那 8 条)埋掉了。改成【每批一次汇总】+ 一行明细(样本帧名 + 原因分类)。
            // 既有统计口径(帧号/进度/去重/失败计数)一字不变:这里只是把"写日志"从每帧一次改成每批一次。
            int fallbackFrames = 0;                                   // 本批因推理失败回退源帧缩放的帧数
            var fallbackReasons = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            var fallbackSamples = new System.Collections.Concurrent.ConcurrentQueue<string>();
            // 【正确并行】每个 worker 独占一个 session, worker 之间分片处理帧 —— 保证同一个 session
            // 同一时刻只被一个 worker 用(同一 InferenceSession 不能并发 Run,否则 AccessViolation/OnnxRuntimeException)。
            var workers = new System.Threading.Tasks.Task[concurrency];
            for (int w = 0; w < concurrency; w++)
            {
                int wi = w;
                workers[w] = System.Threading.Tasks.Task.Run(async () =>
                {
                    for (int i = wi; i < files.Length; i += concurrency)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref abortFlag) != 0) break;   // 兄弟帧已确认设备永久失效,别再白试
                        if (pauseWait != null) await pauseWait();   // 暂停:当前帧跑完即停(ONNX/CPU 也能暂停)
                        var outPath = Path.Combine(outputDir, Path.ChangeExtension(Path.GetFileName(files[i]), ".png"));
                        try
                        {
                            var sess = sessions[wi];
                            int sessDml = sessionDml[wi];   // 该会话【真实】所在的 DML 号(-1 = 其实是 CPU 会话)
                            UpscaleAsync(files[i], outPath, scale, auto ? -2 : gpuId, null, ct, modelPath, sess, sessDml, batchTile)
                                .GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            // 【持续性设备错误 = 熔断,不重试也不落 CPU】887A0005/887A0006 之后本进程的 D3D 设备已被
                            // Windows 摘除,后续每一次 DirectML 调用必然失败;CPU 推理虽然能跑但要几小时(项目铁律
                            // 「绝不跑慢速 CPU」)。→ 记下致命异常并中止,交调用方按【批次】回退源帧。
                            if (wantGpu && AlhPro.Core.GpuFault.IsPersistentDeviceError(ex))
                            {
                                TripDmlDead(dmDevice, ex);
                                Interlocked.CompareExchange(ref fatal, ex, null);
                                Volatile.Write(ref abortFlag, 1);
                                break;
                            }
                            // 【单帧偶发失败 = 缩放源帧,不跑 CPU 推理】尺寸必须与正常输出一致:直接 File.Copy 会往
                            // 输出目录混进低分辨率帧,ffmpeg 按第一帧声明流头 → 成片花屏、退出码 0、日志无迹可查。
                            // 缩放只要几十毫秒;CPU 神经网络推理要几十秒/帧,一批 240 帧就是几小时。
                            // 【F4】这里只计数,不再逐帧打日志(汇总在 WhenAll 之后一次发出,见下)。
                            Interlocked.Increment(ref fallbackFrames);
                            fallbackReasons.AddOrUpdate(ClassifyOnnxFailure(ex), 1, (_, v) => v + 1);
                            if (fallbackSamples.Count < 20) fallbackSamples.Enqueue(System.IO.Path.GetFileName(files[i]));
                            try { WriteResizedFallback(files[i], outPath, scale); }
                            catch { try { File.Copy(files[i], outPath, true); } catch { } }
                        }
                        finally
                        {
                            int d = System.Threading.Interlocked.Increment(ref done);
                            if (Volatile.Read(ref abortFlag) == 0)
                            {
                                if (global)
                                {
                                    // 全局逐帧进度:当前帧全局号 = globalBase(本批起始) + d(本批已完成)
                                    int globalDone = globalBaseFrames + d;
                                    // 区间由调用方给(视频链路 1x/2x 新顺序 = 10~45);不给(0/0)则沿用原口径 0~100。
                                    int pct = pctLo > 0 && pctHi > pctLo
                                        ? (int)Math.Clamp(pctLo + globalDone * (double)(pctHi - pctLo) / Math.Max(1, globalTotalFrames), pctLo, pctHi)
                                        : (int)Math.Clamp(globalDone * 100.0 / globalTotalFrames, 0, 100);
                                    progress?.Report((pct, $"超分 第 {globalDone} 帧 / 共 {globalTotalFrames} 帧"));
                                }
                                else
                                {
                                    int pct = (int)(d * 100.0 / files.Length);
                                    progress?.Report((pct, $"超分 {d}/{files.Length} 帧({Path.GetFileName(files[i])})"));
                                }
                            }
                        }
                    }
                }, ct);
            }
            await System.Threading.Tasks.Task.WhenAll(workers).ConfigureAwait(false);
            // 【F4】本批汇总:一行 WARN(用户/诊断包最先看到的那条)+ 一行明细(只进诊断日志,含样本帧名与原因分类)。
            // 「本批 N/M 帧因 <主因> 回退源帧缩放」比 N 条同文重复有用得多:一眼能判断是"显存不足"还是"设备被摘除",
            // 也一眼能看出这一批到底坏了多少帧(旧日志要把 N 条重复行数一遍才知道)。
            if (fallbackFrames > 0)
            {
                var reasons = fallbackReasons.OrderByDescending(kv => kv.Value).ToList();
                string main = reasons.Count > 0 ? $"{reasons[0].Key}({reasons[0].Value} 帧)" : "未知原因";
                string rest = reasons.Count > 1
                    ? ";其余原因:" + string.Join("、", reasons.Skip(1).Select(kv => $"{kv.Key}({kv.Value} 帧)"))
                    : "";
                // 【设备要说真话】不能只写"ONNX/稳定引擎"就算交代了:那是【尝试】挂 DirectML 的路径,
                // 挂不上会静默建出 CPU 会话照样打同样的文案(复核报告点名)。这里直接报本批会话【实际】落在哪:
                // 真 DML 设备号(几个会话)还是 CPU —— 排查时不必再去上文翻会话创建日志对号。
                int dmlSessions = sessionDml.Count(x => x >= 0);
                string deviceText = !wantGpu ? "CPU(调用方明确指定)"
                    : dmlSessions > 0 ? $"DirectML 设备 #{dmDevice} × {dmlSessions} 路(会话实际所在设备)"
                    : $"CPU(想要 GPU 但 DirectML 设备 #{dmDevice} 未挂上,见上文会话创建告警)";
                AppLogger.Warn($"⚠ ONNX 超分:本批 {fallbackFrames}/{files.Length} 帧因 {main} 回退源帧缩放(不跑慢速 CPU)"
                    + rest + $";本批会话实际设备:{deviceText}"
                    + "——明细只记一条(见下一条诊断日志),不再逐帧刷屏");
                AppLogger.Info($"ONNX 超分本批回退明细:样本帧 {string.Join(",", fallbackSamples)}"
                    + (fallbackFrames > fallbackSamples.Count ? $" 等共 {fallbackFrames} 帧" : "")
                    + ";本批会话实际设备:" + deviceText
                    + ";" + string.Join("、", reasons.Select(kv => $"{kv.Key}={kv.Value}")));
            }
            // 设备永久失效:把真正的病因抛给调用方(而不是被吞掉后让上层以为这批"跑完了")
            if (fatal != null)
                throw new InvalidOperationException($"ONNX 超分中止:GPU 设备已失效({fatal.Message.Split('\n')[0]})", fatal);
        }
        finally
        {
            foreach (var s in sessions) try { s?.Dispose(); } catch { }
        }
    }

    /// <summary>单帧超分失败时的降级写出:把源帧按目标尺寸高质量缩放(几十毫秒),不跑 CPU 神经网络推理。
    /// 尺寸必须等于 源×倍数 —— 混进不同分辨率的帧会让 ffmpeg 按第一帧声明流头,成片花屏且日志查不到原因。</summary>
    private static void WriteResizedFallback(string srcFile, string outPath, double scale)
    {
        int w = 0, h = 0;
        try
        {
            using var s = new System.Drawing.Bitmap(srcFile);
            w = Math.Max(1, (int)Math.Round(s.Width * scale));
            h = Math.Max(1, (int)Math.Round(s.Height * scale));
        }
        catch { }
        if (w > 0 && h > 0) { EngineService.ResizeImageTo(srcFile, outPath, w, h); return; }
        File.Copy(srcFile, outPath, true);   // 连尺寸都读不出:尽力保帧号连续
    }

    private static void RunCore(string input, string output, double scale, string modelPath, int gpuId,
        IProgress<(int pct, string msg)>? progress, CancellationToken ct, InferenceSession? sessionOverride = null,
        int? dmlDeviceHint = null, int? tileHint = null)
    {
        ct.ThrowIfCancellationRequested();
        using var src = new System.Drawing.Bitmap(input);
        int sw = src.Width, sh = src.Height;
        int ow = (int)Math.Round(sw * scale), oh = (int)Math.Round(sh * scale);
        bool hasAlpha = src.PixelFormat.HasFlag(System.Drawing.Imaging.PixelFormat.Alpha)
            || src.PixelFormat == System.Drawing.Imaging.PixelFormat.Format32bppArgb;

        // ===== 分块保护(实测:GPU 整帧喂 1080p → DirectML OOM 进程退出;CPU 慢到 210s/帧)=====
        // 【分块改为按显存自适应】此前这里写死 const int Tile = 512,而自适应函数 TileFor() 只被透明底路径用到 ——
        // 于是绝大多数图片/视频帧(不透明)一律按 512 分块。实测 8GB 卡上 1024 才是最优点且未溢出、还更快
        // (见 AlhPro.Core.RenderPolicy.OnnxTileSize 的实测锚点与"为什么上限就钉 1024")。
        const int Overlap = 64;   // 32→64:分块共享上下文更多,接缝过渡带更宽、高纹理更难看出"分块"(代价:边缘计算略增)
        // ===== 【F3】分块真降档阶梯(auto → 512 → 256 → 128)=====
        // 透明图片(hasAlpha)与普通 RGB 共用同一条降档阶梯，不再提前返回绕过显存不足缩块重试。
        // 将透明图 alphaBmp 提取与直通 RGB 扩色提升到降档循环外只计算一次，避免 OOM 重试重复扩色与额外内存峰值。
        // 设备摘除(887A0005/6)不降档:那是不可恢复故障,必须原样上抛走熔断。
        System.Drawing.Bitmap? alphaBmp = null;
        System.Drawing.Bitmap? rgbSrc = null;
        try
        {
            if (hasAlpha)
                (alphaBmp, rgbSrc) = PrepareAlphaSafeBitmaps(src, ct);

            int autoTile = tileHint ?? TileFor(sw, sh, gpuId);
            var tileLadder = AlhPro.Core.RenderPolicy.OnnxTileLadder(autoTile);
            for (int li = 0; li < tileLadder.Length; li++)
            {
                ct.ThrowIfCancellationRequested();
                int tile = tileLadder[li];
                try
                {
                    if (hasAlpha)
                    {
                        // ===== 透明底保护:ONNX 只处理 RGB(alpha 会丢/脏),复用已扩色直通 RGB 分离处理 =====
                        RunCoreAlphaSafe(alphaBmp!, rgbSrc!, output, scale, modelPath, gpuId, progress, ct, tile, Overlap, sessionOverride, dmlDeviceHint);
                    }
                    else if (sw > tile || sh > tile)
                    {
                        RunCoreTiled(src, output, scale, modelPath, gpuId, progress, ct, tile, Overlap, sessionOverride, dmlDeviceHint);
                    }
                    else
                    {
                        // 单块(整图 ≤ Tile):直接推理
                        using var tileBmp = RunTile(src, modelPath, gpuId, ct, sessionOverride, dmlDeviceHint);
                        ct.ThrowIfCancellationRequested();
                        int tW = tileBmp.Width, tH = tileBmp.Height;
                        if (Math.Abs(tW - ow) > 1 || Math.Abs(tH - oh) > 1)
                            SaveScaled(tileBmp, output, ow, oh, ct);
                        else
                            SaveFrameAtomic(tileBmp, output, ct);
                    }
                    progress?.Report((100, "完成"));
                    return;
                }
                catch (Exception ex) when (li + 1 < tileLadder.Length
                    && AlhPro.Core.GpuFault.IsVramShortage(ex))   // 只对"显存不足"降档;设备摘除原样上抛
                {
                    AppLogger.Warn($"⚠ ONNX 超分:显存不足,分块 {tile}→{tileLadder[li + 1]} 真降档重试"
                        + $"(图像 {sw}×{sh},自动档 {autoTile}{(hasAlpha ? ",含透明通道" : "")};原因:{ex.Message.Split('\n')[0]}。不是停住,是自动降分块保出图)");
                }
            }
        }
        finally
        {
            rgbSrc?.Dispose();
            alphaBmp?.Dispose();
        }
    }

    private static int TileFor(int w, int h, int gpuId = -1)
    {
        int max = Math.Max(w, h);
        // 小图直接用原尺寸(无需分块);否则按【显存 + 当前目标显卡是否核显】定 —— 实测锚点与取值理由见
        // AlhPro.Core.RenderPolicy.OnnxTileSize(8GB→1024 最优且安全;核显共享显存一律 512)。
        if (max <= 512) return Math.Max(64, max);
        return Math.Max(512, SafeRender.GetOnnxTileSize(gpuId >= 0 ? gpuId : -1));
    }

    /// <summary>预处理透明图：一次性克隆直通 32bpp Argb 并生成边缘扩色后的 24bpp RGB 位图。
    /// 中间字节数组（bgraBytes / bledBgr）在本方法内释放，进入推理或降档循环前即可回收，避免重复扩色与额外峰值。</summary>
    private static (System.Drawing.Bitmap alphaBmp, System.Drawing.Bitmap rgbSrc) PrepareAlphaSafeBitmaps(
        System.Drawing.Bitmap src, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int sw = src.Width, sh = src.Height;
        System.Drawing.Bitmap? alphaBmp = null;
        System.Drawing.Bitmap? rgbSrc = null;
        try
        {
            // 克隆为直通 32bpp Argb（不经过 Graphics.DrawImage，避免半透明混色）
            alphaBmp = src.Clone(new System.Drawing.Rectangle(0, 0, sw, sh), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            // 提取 BGRA 字节并做直通 RGB 边缘颜色扩展（A>0 原样保留，A==0 向外扩散邻域均值，彻底去掉白底污染）
            int tightBgraStride = checked(sw * 4);
            byte[]? bgraBytes = new byte[checked(tightBgraStride * sh)];
            var srcRect = new System.Drawing.Rectangle(0, 0, sw, sh);
            var aSrcData = alphaBmp.LockBits(srcRect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < sh; y++)
                {
                    if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                    IntPtr rowPtr = IntPtr.Add(aSrcData.Scan0, y * aSrcData.Stride);
                    System.Runtime.InteropServices.Marshal.Copy(rowPtr, bgraBytes, y * tightBgraStride, tightBgraStride);
                }
            }
            finally
            {
                alphaBmp.UnlockBits(aSrcData);
            }
            byte[]? bledBgr = AlhPro.Core.AlphaColorBleed.BleedTransparentEdgesToBgr24(bgraBytes, sw, sh, tightBgraStride, ct: ct);
            bgraBytes = null; // 扩色完成后立即释放源 BGRA 缓冲，避免与 rgbSrc 同时占位
            ct.ThrowIfCancellationRequested();
            rgbSrc = new System.Drawing.Bitmap(sw, sh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            int tightBgrStride = checked(sw * 3);
            var rgbSrcData = rgbSrc.LockBits(srcRect, System.Drawing.Imaging.ImageLockMode.WriteOnly,
                System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                for (int y = 0; y < sh; y++)
                {
                    if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                    IntPtr rowPtr = IntPtr.Add(rgbSrcData.Scan0, y * rgbSrcData.Stride);
                    System.Runtime.InteropServices.Marshal.Copy(bledBgr, y * tightBgrStride, rowPtr, tightBgrStride);
                }
            }
            finally
            {
                rgbSrc.UnlockBits(rgbSrcData);
            }
            bledBgr = null; // 已写入 rgbSrc，释放中间扩色数组
            return (alphaBmp, rgbSrc);
        }
        catch
        {
            rgbSrc?.Dispose();
            alphaBmp?.Dispose();
            throw;
        }
    }

    /// <summary>透明底保护:复用预先提取的直通 alphaBmp 与扩色后的 rgbSrc 超分，再拼回缩放后的原始直通 alpha(输出 32bpp Argb)。</summary>
    private static void RunCoreAlphaSafe(System.Drawing.Bitmap alphaBmp, System.Drawing.Bitmap rgbSrc, string output, double scale, string modelPath,
        int gpuId, IProgress<(int pct, string msg)>? progress, CancellationToken ct, int tile, int overlap,
        InferenceSession? sessionOverride = null, int? dmlDeviceHint = null)
    {
        ct.ThrowIfCancellationRequested();
        int sw = rgbSrc.Width, sh = rgbSrc.Height;
        int ow = (int)Math.Round(sw * scale), oh = (int)Math.Round(sh * scale);
        // 超分 RGB(临时文件)
        var tmpRgb = Path.Combine(EngineService.TempRoot, $"alh_alpha_{Guid.NewGuid():N}.png");
        try
        {
            ct.ThrowIfCancellationRequested();
            if (sw > tile || sh > tile)
                RunCoreTiled(rgbSrc, tmpRgb, scale, modelPath, gpuId, null, ct, tile, overlap, sessionOverride, dmlDeviceHint);
            else
            {
                using var tileBmp = RunTile(rgbSrc, modelPath, gpuId, ct, sessionOverride, dmlDeviceHint);
                ct.ThrowIfCancellationRequested();
                // 严格对齐 (ow, oh)：即使仅差 1px 也必须缩放，避免下方 rgbFull.LockBits(0,0,ow,oh) 越界抛错
                if (tileBmp.Width != ow || tileBmp.Height != oh)
                    SaveScaled(tileBmp, tmpRgb, ow, oh, ct);
                else
                    SaveFrameAtomic(tileBmp, tmpRgb, ct);
            }
            ct.ThrowIfCancellationRequested();
            // 输出 32bpp:超分 RGB + 缩放后的原始直通 alpha(高效:LockBits 指针写 BGRA,不用逐像素 SetPixel)
            using var outBmp = new System.Drawing.Bitmap(ow, oh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var rgbFull = new System.Drawing.Bitmap(tmpRgb);
            using var scaledAlpha = new System.Drawing.Bitmap(alphaBmp, ow, oh);   // 缩放 alpha(带插值)
            unsafe
            {
                var rect = new System.Drawing.Rectangle(0, 0, ow, oh);
                var dstData = outBmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var rgbData = rgbFull.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var aData = scaledAlpha.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    byte* dst = (byte*)dstData.Scan0;
                    byte* rgb = (byte*)rgbData.Scan0;
                    byte* alpha = (byte*)aData.Scan0;
                    for (int y = 0; y < oh; y++)
                    {
                        if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                        byte* dRow = dst + y * dstData.Stride;
                        byte* rRow = rgb + y * rgbData.Stride;
                        byte* aRow = alpha + y * aData.Stride;
                        for (int x = 0; x < ow; x++)
                        {
                            dRow[x * 4] = rRow[x * 3];         // B
                            dRow[x * 4 + 1] = rRow[x * 3 + 1]; // G
                            dRow[x * 4 + 2] = rRow[x * 3 + 2]; // R
                            dRow[x * 4 + 3] = aRow[x * 4 + 3]; // A(从缩放 alpha 取)
                        }
                    }
                }
                finally
                {
                    outBmp.UnlockBits(dstData);
                    rgbFull.UnlockBits(rgbData);
                    scaledAlpha.UnlockBits(aData);
                }
            }
            SaveFrameAtomic(outBmp, output, ct);
        }
        finally
        {
            try { if (File.Exists(tmpRgb)) File.Delete(tmpRgb); } catch { }
        }
    }

    /// <summary>分块超分:大图切 Tile 网格(步长=Tile-Overlap),逐块推理后按"邻块左/上边缘 smoothstep 羽化"贴回。
    /// 关键两点(消除"一块一块"拼贴接缝):
    /// ①【倍率对齐】模型固有倍率 modelScale(waifu2x=2,其余=4)与用户 scale 不一致时(如 esrgan 4x 模型做 2x/3x、
    ///    waifu2x 2x 模型做 4x),先把每块缩放到目标倍率 scale——否则按 x0*scale 定位会错位成"马赛克拼贴";
    /// ②【羽化融合】相邻块的左/上边缘用 smoothstep 权重交叉混合(而非硬复制贴回),消除块边界的"硬切换"接缝。
    /// 这是 ncnn 路径(UpscaleTiledAsync)早已采用的正确做法;此前 ONNX 路径只有硬复制且倍率错位,故 50 系/无独显
    ///    (走 ONNX)大图/视频帧会出现明显拼贴接缝。</summary>
    private static void RunCoreTiled(System.Drawing.Bitmap src, string output, double scale, string modelPath,
        int gpuId, IProgress<(int pct, string msg)>? progress, CancellationToken ct, int tile, int overlap,
        InferenceSession? sessionOverride = null, int? dmlDeviceHint = null)
    {
        ct.ThrowIfCancellationRequested();
        int sw = src.Width, sh = src.Height;
        int ow = (int)Math.Round(sw * scale), oh = (int)Math.Round(sh * scale);
        using var outBmp = new System.Drawing.Bitmap(ow, oh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(outBmp))
            g.Clear(System.Drawing.Color.FromArgb(255, 18, 18, 18));   // 中性底色,防右/下细缝显黑

        int stride = tile - overlap;
        int cols = (sw + stride - 1) / stride;
        int rows = (sh + stride - 1) / stride;
        int total = cols * rows;
        progress?.Report((5, $"大图分块: {cols}×{rows}={total} 块 · 每块 {tile}px(超分 {scale:0.##}x,按显存自适应防爆显存)..."));

        int modelScale = modelPath.Contains("waifu2x", StringComparison.OrdinalIgnoreCase) ? 2 : 4;
        // 重叠区羽化宽度(输出像素),留 2px 余量保证淡入区落在真实重叠内
        int ovFade = Math.Max(1, (int)Math.Round(overlap * scale) - 2);

        var rect = new System.Drawing.Rectangle(0, 0, ow, oh);
        var cData = outBmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            unsafe
            {
                byte* cP0 = (byte*)cData.Scan0.ToPointer();
                int cStride = cData.Stride;
                int done = 0;
                for (int ty = 0; ty < rows; ty++)
                {
                    for (int tx = 0; tx < cols; tx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int x0 = tx * stride, y0 = ty * stride;
                        int tw = Math.Min(tile, sw - x0), th = Math.Min(tile, sh - y0);
                        using (var cropped = new System.Drawing.Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                        {
                            using (var g = System.Drawing.Graphics.FromImage(cropped))
                                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, tw, th),
                                    new System.Drawing.Rectangle(x0, y0, tw, th), System.Drawing.GraphicsUnit.Pixel);
                            using var tileOut = RunTile(cropped, modelPath, gpuId, ct, sessionOverride, dmlDeviceHint);
                            ct.ThrowIfCancellationRequested();
                            // ①缩放到目标倍率:模型固有倍率 != 用户 scale 时先 resize(显式 24bpp,保证 LockBits 格式)
                            var tileFinal = tileOut;
                            if (Math.Abs(modelScale - scale) > 0.001)
                            {
                                int dw = Math.Max(1, (int)Math.Round(tw * scale));
                                int dh = Math.Max(1, (int)Math.Round(th * scale));
                                if (Math.Abs(dw - tileOut.Width) > 1 || Math.Abs(dh - tileOut.Height) > 1)
                                {
                                    var rs = new System.Drawing.Bitmap(dw, dh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                                    using (var gg = System.Drawing.Graphics.FromImage(rs))
                                        gg.DrawImage(tileOut, 0, 0, dw, dh);
                                    tileFinal = rs;
                                }
                            }
                            int dx = (int)Math.Round(x0 * scale), dy = (int)Math.Round(y0 * scale);
                            int twd = tileFinal.Width, thd = tileFinal.Height;
                            var tRect = new System.Drawing.Rectangle(0, 0, twd, thd);
                            var tData = tileFinal.LockBits(tRect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                                System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            try
                            {
                                byte* tP0 = (byte*)tData.Scan0.ToPointer();
                                int tStride = tData.Stride;
                                for (int py = 0; py < thd; py++)
                                {
                                    if ((py & 63) == 0) ct.ThrowIfCancellationRequested();
                                    int cy = dy + py;
                                    if (cy >= oh) break;
                                    byte* tRow = tP0 + py * tStride;
                                    byte* cRow = cP0 + cy * cStride;
                                    // ②smoothstep 淡入:左/上边缘 0→1,避免硬切换接缝
                                    double wy = (ty > 0 && py < ovFade) ? SmoothStep((double)(py + 1) / ovFade) : 1.0;
                                    for (int px = 0; px < twd; px++)
                                    {
                                        int cx = dx + px;
                                        if (cx >= ow) break;
                                        double wx = (tx > 0 && px < ovFade) ? SmoothStep((double)(px + 1) / ovFade) : 1.0;
                                        double w = wx * wy;
                                        int ti = px * 3, ci = cx * 3;
                                        if (w >= 1.0)
                                        {
                                            cRow[ci] = tRow[ti];
                                            cRow[ci + 1] = tRow[ti + 1];
                                            cRow[ci + 2] = tRow[ti + 2];
                                        }
                                        else
                                        {
                                            double iw = 1.0 - w;
                                            cRow[ci] = (byte)(cRow[ci] * iw + tRow[ti] * w);
                                            cRow[ci + 1] = (byte)(cRow[ci + 1] * iw + tRow[ti + 1] * w);
                                            cRow[ci + 2] = (byte)(cRow[ci + 2] * iw + tRow[ti + 2] * w);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                tileFinal.UnlockBits(tData);
                                if (!ReferenceEquals(tileFinal, tileOut)) tileFinal.Dispose();
                            }
                        }
                        done++;
                        progress?.Report((5 + (int)(85.0 * done / total), $"AI 超分 已处理 {done}/{total} 块..."));
                    }
                }
            }
        }
        finally { outBmp.UnlockBits(cData); }

        // 兜底:确保输出尺寸严格等于 (ow, oh)，避免下游 LockBits 矩形越界
        if (ow != outBmp.Width || oh != outBmp.Height)
            SaveScaled(outBmp, output, ow, oh, ct);
        else
            SaveFrameAtomic(outBmp, output, ct);
        progress?.Report((100, "完成"));
    }

    /// <summary>smoothstep(0→1):平滑缓入,避免线性交叉的"硬线",让跨块淡入更无痕(与 ncnn 路径一致)。</summary>
    private static double SmoothStep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>把【引擎 -g 编号】解析成【DirectML 设备号】,结果进程内缓存(见 _engineToDmlCache 说明)。
    /// 这是整个 ONNX 超分里【唯一】允许调用 EngineService.ToDmlDevice 的地方 —— 连击表(_dmlStrikes)、
    /// 熔断(TripDmlDead)、会话创建(AppendExecutionProvider_DML)三处必须共用同一个号,且只解析一次。
    /// 【为什么必须统一】两套编号在双卡机上并不相同(引擎序 [0 独显][1 核显] vs DirectML/DXGI 序可能相反),
    /// 混用会出现"图片页在核显连吃 3 次失败 → 把 DML 设备 0(=独显)标成不可用 → 补帧直接抛 →
    /// 剩余整段视频静默变成复制原帧",而独显完全健康。单卡机两套编号恰好同值,所以只看单卡机永远发现不了。
    /// 解析失败返回 -1:调用方【必须抛出】(绝不拿非法号去建会话、更不落 CPU)。</summary>
    private static int DmlForEngineDevice(int engineGpu)
    {
        if (engineGpu < 0) return -1;
        // 引擎设备表 ≤1 项(单卡机 / 表尚未就绪)时不缓存:此时 ToDmlDevice 给出的结果带有"设备表未就绪"的
        // 不确定性(2026-10-02 起:表为空一律返回 -1,不再把设置里的旧编号原样透传),缓存会把临时状态
        // 钉成永久结论。表为空时先现场补一次枚举 —— 命中自检缓存时本进程可能从未枚举过(见 VulkanCheck.LoadOrRun)。
        if (VulkanCheck.Devices.Count <= 1)
        {
            if (VulkanCheck.Devices.Count == 0) VulkanCheck.EnsureEnumerated(1500);
            return EngineService.ToDmlDevice(engineGpu);
        }
        if (_engineToDmlCache.TryGetValue(engineGpu, out var cached)) return cached;
        int dm = EngineService.ToDmlDevice(engineGpu);
        if (dm < 0) return -1;   // 匹配失败不缓存(见字段说明)
        _engineToDmlCache[engineGpu] = dm;
        AppLogger.Info($"设备映射(缓存):ONNX 超分引擎 -g {engineGpu} → DirectML 设备 {dm}(本进程内不再重复枚举 DXGI)");
        return dm;
    }

    /// <summary>单块推理(返回 4x 结果位图)。会话按 (modelPath,gpuId) 缓存;GPU 失败自动 CPU 重试。
    /// waifu2x 模型(文件名含 waifu2x)输入名为 x(非 input),其余模型为 input。
    /// <paramref name="dmlDeviceHint"/>:调用方【已经解析好】的 DirectML 设备号(null = 未告知,本方法自行解析)。
    /// 若调用方传 sessionOverride(会话池),必须同时传这个号 —— 那批会话就是按它建的,连击表/熔断/清零要复用它。</summary>
    private static System.Drawing.Bitmap RunTile(System.Drawing.Bitmap src, string modelPath, int gpuId, CancellationToken ct,
        InferenceSession? sessionOverride = null, int? dmlDeviceHint = null)
    {
        ct.ThrowIfCancellationRequested();
        int inW = src.Width, inH = src.Height;
        // 【C-3】-2 = "自动选设备",那是【调用方的请求】,不等于"要 CPU":UpscaleAsync 的自动探测一旦抛异常被吞,
        // gpuId 就会以 -2 落到这里,而下面所有 `gpuId >= 0` 判定在 -2 上全为假 → 静默建出 CPU 会话,
        // 该 worker 剩下的每一帧都跑 CPU。这里就地解析一次(PickDevice 是纯函数,代价可忽略):
        // 它返回 -1 时是【有明确理由并已记日志】的 CPU 决定(小图 CPU 更快 / DirectML 无可用设备),那是唯一允许 CPU 的场景。
        if (gpuId == -2 && sessionOverride == null)
            gpuId = PickDevice(src.Width, src.Height);
        // 【修复 448x449 BroadcastIterator + 分块网格缝】waifu2x-cunet2x ONNX 模型要求输入宽高必须为偶数且 ≥38,
        // 否则内部 Add 节点广播轴错配直接进程退出(真机 CPU 无 Vulkan/50系走 ONNX 已复现)。
        // 同时该模型输出有固定内裁(实测 out = 2*in - 72,等价于每边裁 18px),导致分块贴回时按 2*in 假设错位,
        // 产生"一块一块"的网格缝(ncnn 引擎内部自会补齐,仅 ONNX 路径踩坑)。
        // 这里给输入【四周各垫 18px(边缘复制)】:模型输出恰好 = 2*内容、无偏移 → 与 RunCoreTiled 的
        // x0*scale 定位吻合,网格缝消除。尺寸仍需偶数 ≥38(垫后若为奇数,右下再补 1px)。
        System.Drawing.Bitmap? padSrc = null;
        if (modelPath.Contains("waifu2x", StringComparison.OrdinalIgnoreCase))
        {
            const int PF = 18;   // waifu2x 模型固定内裁:每边 18px(P 实测吻合,见 _verify_pad.py)
            int pw = inW + PF * 2;
            int ph = inH + PF * 2;
            if ((pw & 1) == 1) pw++;
            if ((ph & 1) == 1) ph++;
            if (pw < 38) pw = 38;
            if (ph < 38) ph = 38;
            if (pw != inW || ph != inH)
            {
                padSrc = PadEdgeReplicateSym(src, pw, ph, PF);
                inW = pw; inH = ph;
            }
        }
        var pixels = new float[1 * 3 * inH * inW];
        FillPixelArray(padSrc ?? src, pixels, inW, inH);
        var inputTensor = new DenseTensor<float>(pixels, new[] { 1, 3, inH, inW });

        // waifu2x 模型输入名是 x(实测 ONNX 元数据);其余(esrgan/cugan/animevideo)是 input
        string inputName = modelPath.Contains("waifu2x", StringComparison.OrdinalIgnoreCase) ? "x" : "input";

        // 【C-2 编号空间统一】dmDevice = 本帧【实际使用】的 DirectML 设备号 = 引擎 -g 编号 gpuId 经 ToDmlDevice 的映射。
        // 下面的建会话 / 连击表 / 熔断 / 清零【全部只认这个号】,绝不再用引擎 -g 编号做键:两套编号在双卡机上不同,
        // 混用会让"核显上连吃 3 次失败"把"DirectML 设备 0(=独显)"标成不可用 → 补帧直接抛 → 剩余整段视频静默复制原帧。
        // 【只解析一次】:结果存成局部变量复用;解析走 DmlForEngineDevice(进程内缓存),不会每块/每帧真枚举 DXGI。
        // 会话池路径已解析过并显式传进来(dmlDeviceHint),这里直接用,不重复解析。
        int dmDevice;
        if (dmlDeviceHint.HasValue)
            dmDevice = dmlDeviceHint.Value;   // 调用方明示:那批会话就是建在这个号上(-1 = 那些会话其实是 CPU 会话)
        else if (gpuId >= 0)
        {
            dmDevice = DmlForEngineDevice(gpuId);
            // 【C-4 ③】解析不出 DirectML 设备号时直接抛:原代码把 -1/非法号交给 AppendExecutionProvider_DML,
            // 必然失败 → 再被 catch 吞掉 → 静默建出【CPU 会话】并缓存到 GPU 键下,之后同键全命中 CPU。
            if (dmDevice < 0)
                throw new InvalidOperationException(
                    $"ONNX 超分:无法把 GPU 编号 {gpuId} 映射到可用的 DirectML 设备(不降级到慢速 CPU)——"
                    + "请在设置里重新选择显卡(或改选 CPU)后重试;独显被系统/GPU 模式关掉(Eco 模式、仅核显模式、被禁用)时也会出现这条。");
        }
        else dmDevice = -1;

        // 【C-4 ④】会话是否【确实跑在 DirectML 上】—— 唯一权威标志。绝不用 gpuId>=0 推断:
        // gpuId 只表示"调用方想要 GPU",而 DML 建不起来时会话其实是 CPU;拿这种会话在推理成功后
        // ClearDmlStrikes(设备号),等于每次 CPU 成功都把 GPU 的死活洗白 → 设备级熔断永远无法触发
        // (DmlDeviceUnusable/AnyDmlDeviceUnusable 一直报健康,视频/补帧持续重试那块死掉的卡)。
        // 共享缓存路径一旦退到 CPU 会话,下面会把它改回 false。
        bool dmlSession = dmDevice >= 0;

        // 【设备已死 = 快速失败,绝不悄悄转 CPU】887A0005/887A0006 之后本进程的 D3D 设备已被 Windows 摘除,
        // 后续每一次 DirectML 调用都必然失败;这种时候转 CPU,分块路径一张大图十几个块、每块一次 CPU 推理
        // = 几十分钟起步,正是诊断包里"设置显示 GPU、实际跑了几小时"的成因。立刻抛出,由调用方整图/整批降级。
        if (gpuId >= 0 && DmlDeviceDead)
            throw new InvalidOperationException(
                "GPU(DirectML)已被系统摘除/挂死,本进程内无法恢复——已停止超分尝试(不降级到慢速 CPU)。请重启软件后重试。");

        // 连续瞬时失败已达上限的设备:同样快速失败,不再重复"建会话 + 注定失败的推理"。
        // 只对共享会话缓存路径(单图/分块)生效——视频并行路径(sessionOverride 非空)自带独立会话池与逐帧
        // 源帧回退,不该被图片页的失败牵连(它的失败会记在【同一个真实 DML 号】上,由调用方按批次处理)。
        if (sessionOverride == null && DmlDeviceUnusable(dmDevice))
            throw new InvalidOperationException(
                $"GPU(DirectML 设备 {dmDevice})已连续 {DmlTransientStrikeLimit} 次推理失败,本进程内视为不可用——"
                + "已停止超分尝试(不降级到慢速 CPU)。请重启软件后重试;若反复出现,建议关闭其他占用显存的程序并更新显卡驱动。");

        // 【并行优化】sessionOverride 非空:直接用调用方传入的独立会话(绕开共享缓存锁,支持多 session 并行),
        // 供 UpscaleDirAsync 并行超分用;否则按原按 (modelPath,gpuId) 缓存单会话 + 锁串行化(单图/单块路径不变)。
        InferenceSession session;
        var key = (modelPath, gpuId);
        SemaphoreSlim? gate = null;
        if (sessionOverride != null)
        {
            session = sessionOverride;
        }
        else
        {
            var keyGate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            keyGate.Wait();
            try
            {
                gate = keyGate;
                if (_sessions.TryGetValue(key, out var cached) && cached != null)
                {
                    session = cached;
                }
                else
                {
                    var opts = new SessionOptions();
                    bool onDml = false;
                    var dmlKey = (modelPath, dmDevice);
                    // 【C-4 ②】这个组合已经确认建不出 DML 会话 → 不再逐块/逐帧重试 append(白等一次失败 + 刷屏日志)。
                    bool dmlKnownBroken = dmDevice >= 0 && _dmlBrokenSessions.ContainsKey(dmlKey);
                    if (dmDevice >= 0 && !dmlKnownBroken)
                    {
                        try { opts.AppendExecutionProvider_DML(dmDevice); onDml = true; }
                        catch (Exception dmlEx)
                        {
                            // 【C-4 ①】设备被摘除/挂死(887A)是【持续性】错误:重抛(绝不落 CPU),并就地熔断 ——
                            // 否则分块路径一张图十几个块会逐块重演"建会话必然失败",违反"设备摘除→熔断,不逐帧重试"。
                            if (AlhPro.Core.GpuFault.IsPersistentDeviceError(dmlEx))
                            {
                                TripDmlDead(dmDevice, dmlEx);
                                throw;
                            }
                            // 【C-4 ②】非持续性失败(驱动/provider 注册等):明确日志,再由下面落到独立的
                            // (modelPath,-1) 键 —— 绝不把 CPU 会话缓存进 GPU 键。
                            // 【第 1 项】完整诊断(HRESULT 十六进制/异常类型/Message 首行/InnerException 链 + 定性),
                            // 并直接落进 DmlUnavailableReason,让诊断包/界面提示拿得到根因。
                            SetDmlUnavailableByRuntime(dmDevice, dmlEx);
                            LogDmlFailure("RunTile 共享会话.AppendExecutionProvider_DML", dmDevice, dmlEx);
                        }
                    }
                    // 【第 4 项①】没有 DML → 这是 CPU 会话,必须显式限制线程数(见 ApplyConservativeCpuThreads)。
                    if (!onDml) ApplyConservativeCpuThreads(opts);
                    if (dmDevice < 0 || onDml)
                    {
                        // 明确要 CPU(dmDevice<0,键就是 (modelPath,-1))或 DML 建成功(键与"会话真实设备"一致):直接缓存
                        session = new InferenceSession(modelPath, opts);
                        _sessions[key] = session;
                        dmlSession = onDml;
                    }
                    else
                    {
                        // 【C-4 ②】DML 建不起来 → 落到【独立的 (modelPath,-1) CPU 键】,绝不让 GPU 键指向 CPU 会话:
                        // 否则之后同键全部命中它,而且它推理成功还会 ClearDmlStrikes(GPU 设备号) → 设备级熔断永不触发。
                        // 该会话的 Run 必须用它自己那把锁(同一 InferenceSession 不能并发 Run)。
                        var cpuKey = (modelPath, -1);
                        var cpuGate = _locks.GetOrAdd(cpuKey, _ => new SemaphoreSlim(1, 1));
                        cpuGate.Wait();
                        try
                        {
                            if (!_sessions.TryGetValue(cpuKey, out session!) || session == null)
                            {
                                session = new InferenceSession(modelPath, NewCpuSessionOptions());
                                _sessions[cpuKey] = session;
                            }
                        }
                        finally { cpuGate.Release(); }
                        gate = cpuGate;
                        dmlSession = false;
                        // 只报一次(每 模型×设备 一条):不记的话分块路径每块都刷一遍同样的告警
                        if (_dmlBrokenSessions.TryAdd(dmlKey, true))
                            AppLogger.Warn($"⚠ ONNX 超分:DirectML 设备 {dmDevice} 无法创建推理会话,本进程内改用 CPU 会话(缓存键 (模型,-1),不占 GPU 键)——"
                                + "GPU 键不会指向 CPU 会话,设备级熔断不受影响;更新显卡驱动后重启软件即可恢复(本提示只报一次)。"
                                + $"第 4 项:CPU 会话线程数已显式限制为 intra-op={SafeRender.OnnxCpuIntraOpThreads}(默认会按物理核吃满 → CPU 100%/界面卡)");
                    }
                }
            }
            finally { keyGate.Release(); }
        }

        var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, inputTensor) };
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue>? results = null;
        try
        {
            try
            {
                // 【第 4 项②】CPU 会话的推理必须在"本进程内 CPU 计算"作用域里跑:它决定 SafeRender 的
                // CPU 硬上限是否压到 CpuComputeCapPct(65%)。GPU 会话(dmlSession=true)不进作用域,
                // GPU 路径的上限仍是原来的 85%(不拖慢正常情况)。
                ct.ThrowIfCancellationRequested();
                using var cpuScope = dmlSession ? null : SafeRender.EnterOwnCpuCompute();
                if (sessionOverride != null)
                {
                    // 并行路径:session 来自调用方(独立会话),无需共享锁,直接推理
                    results = session.Run(inputs);
                }
                else
                {
                    gate!.Wait();
                    try { results = session.Run(inputs); }
                    finally { gate!.Release(); }
                }
                // 【C-4 ④】只有会话确实跑在 DirectML 上,才算"GPU 真跑成功":CPU 会话成功不能清零 GPU 设备的连击
                if (dmlSession) ClearDmlStrikes(dmDevice);
            }
            catch (Exception ex) when (dmlSession)
            {
                // 【熔断必须写在早退之前】设备级失效要在任何分支之前记上:视频超分走的正是下面的 sessionOverride
                // 早退分支,熔断写在它后面就一次都记不上 → 每帧都重演"注定失败的 DML 尝试 + 新建 CPU 会话 + CPU 推理"
                // (诊断包里 240 帧跑几小时、4 个线程反复报 887A 的直接原因)。
                bool persistent = AlhPro.Core.GpuFault.IsPersistentDeviceError(ex);
                if (persistent) TripDmlDead(dmDevice, ex);

                // 并行路径(sessionOverride):独立会话,失败直接抛出(上层按帧/批次降级),不进入缓存 key 回退
                if (sessionOverride != null)
                {
                    // 【C-2 附带修复】原先这条分支直接抛,连击表一次都不写 → 一块真坏掉的 DML 设备会被【逐帧】
                    // 白试(每帧一次注定失败的推理 + 每帧一条同样的日志)。现在把失败记在【真实 DML 号】上:
                    // 连吃 3 次后调用方(VideoService 的 AnyDmlDeviceUnusable)会让整批立即停手、按批次回退源帧。
                    // 【F4 日志卫生】上面那条"已连续 N 次失败"只在"刚刚达上限"这一次报(计数 == 上限),
                    // 之后每帧再失败不再重复同一句 —— 真机诊断包 694 条 WARN 里 676 条是这一句,
                    // 把全黑画面/补帧降级那 8 条真正有用的线索埋掉了。抛异常的行为一字不变。
                    if (NoteDmlTransientFailure(dmDevice) && TransientStrikeCount(dmDevice) == DmlTransientStrikeLimit)
                        AppLogger.Warn($"⚠ ONNX 超分:DirectML 设备 {dmDevice} 连续 {DmlTransientStrikeLimit} 次推理失败,本进程内视为不可用——"
                            + "剩余帧按批次回退源帧(不降级到慢速 CPU);请重启软件后重试");
                    throw new InvalidOperationException($"ONNX 超分失败(并行会话): {ex.Message}", ex);
                }
                // 设备级失效:单图/分块路径也不落 CPU。设备已被摘除,后续每块必然再失败,而"每块一次 CPU 推理"
                // 一张大图就是十几分钟起步——这不是可接受的降级目标(与视频路径口径一致)。
                if (persistent)
                {
                    throw new InvalidOperationException(
                        $"ONNX 超分失败(GPU 设备已失效,不降级到慢速 CPU): {ex.Message}\n请重启软件后重试;若反复出现请更新显卡驱动或关闭其他占用显存的程序。", ex);
                }
                // DirectML 偶发失败(非设备级:瞬时显存不足/单块异常)→ 【本块】换 CPU 会话重试一次,代价有界。
                WarnDmlUnavailable("推理失败: " + ex.Message.Split('\n')[0]);
                // 【修复】Remove+Dispose 持 key 锁(否则另一线程可能 Run 已 Dispose 的会话 → ObjectDisposed)
                gate!.Wait();
                try { if (_sessions.TryRemove(key, out var gone)) gone.Dispose(); }
                finally { gate!.Release(); }
                // 连击达限 = 该设备本进程内不可用 → 抛出,不转 CPU。原先这里写 _dmlBad[gpuId] 永久闩锁,
                // 于是【一次】瞬时失败就让此后整个进程的每张图都跑 CPU(大图分块 × 每块一次 CPU 推理 = 单张十几分钟、
                // 批量几小时,只有重启能解)。保留闩锁里"不重复注定失败调用"的那半(见 RunTile 开头的快速失败),
                // 去掉的是"转 CPU"这个落点。
                if (NoteDmlTransientFailure(dmDevice))
                {
                    throw new InvalidOperationException(
                        $"ONNX 超分失败:GPU(DirectML 设备 {dmDevice})已连续 {DmlTransientStrikeLimit} 次推理失败,"
                        + "已停止尝试(不降级到慢速 CPU)。请重启软件后重试;若反复出现,多为显存不足或驱动问题——"
                        + "建议关闭其他占用显存的程序并更新显卡驱动。\n--\n" + ex.Message, ex);
                }
                var cpuKey = (modelPath, -1);
                var cpuGate = _locks.GetOrAdd(cpuKey, _ => new SemaphoreSlim(1, 1));
                cpuGate.Wait();
                try
                {
                    // 【第 4 项①】CPU 回退会话同样必须显式限制线程数(NewCpuSessionOptions)
                    var cpuSession = _sessions.GetOrAdd(cpuKey, _ => new InferenceSession(modelPath, NewCpuSessionOptions()));
                    // 【第 4 项②】这段是纯 CPU 推理:进"本进程内 CPU 计算"作用域,让 Job 上限压到 CpuComputeCapPct
                    using (SafeRender.EnterOwnCpuCompute())
                        results = cpuSession.Run(inputs);
                }
                catch (Exception cpuEx) { throw new InvalidOperationException($"ONNX 超分失败(GPU+CPU 均失败): {cpuEx.Message}\n--\n{ex.Message}"); }
                finally { cpuGate.Release(); }
            }

            var outTensor = results!.First().AsTensor<float>();
            var dims = outTensor.Dimensions;
            if (dims.Length != 4 || dims[1] != 3)
                throw new InvalidOperationException($"ONNX 输出形状异常: {string.Join("x", dims.ToArray())}");
            int oH = dims[2], oW = dims[3];
            // 【C-1】输出尺寸正负/上界校验(与 RIFE 侧 RifeOnnxService.RunSingle 同款守卫):
            // 非正值会让 new Bitmap 抛出语义不明的异常,超大值直接 OOM —— 这里给一条能定位"模型/输入尺寸"的明确错误。
            if (oW <= 0 || oH <= 0 || oW > 16384 || oH > 16384)
                throw new InvalidOperationException($"ONNX 输出尺寸异常({oW}×{oH},输入 {inW}×{inH}),模型输出异常,无法落图");

            var dst = new System.Drawing.Bitmap(oW, oH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                var rect = new System.Drawing.Rectangle(0, 0, oW, oH);
                var data = dst.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly,
                    System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try
                {
                    unsafe
                    {
                        var ptr = (byte*)data.Scan0.ToPointer();
                        int stride = data.Stride;
                        for (int y = 0; y < oH; y++)
                        {
                            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                            for (int x = 0; x < oW; x++)
                            {
                                float r = outTensor[0, 0, y, x];
                                float g = outTensor[0, 1, y, x];
                                float b = outTensor[0, 2, y, x];
                                // 【C-1 数值防线】NaN/±Inf 经 (int)Math.Round(b*255f) 在 .NET 8/x64 得 int.MinValue,
                                // Clamp(...,0,255) 之后 = 0 = 纯黑:而"部分块变黑"既够不上既有判黑口径
                                // (整帧或任一 1/3 主条带 ≥95% 近黑,2026-09-27 起只服务事前探测),
                                // 也不该指望事后判黑兜住 → 黑块会静默进成图/成片且日志无痕。
                                // 这里按"该帧作废"抛出,交给既有降级链(整图/该帧回退源帧缩放,尺寸与正常输出一致)。
                                if (float.IsNaN(r) || float.IsInfinity(r) || float.IsNaN(g) || float.IsInfinity(g)
                                    || float.IsNaN(b) || float.IsInfinity(b))
                                    throw new InvalidOperationException(
                                        $"ONNX 超分输出含 NaN/Inf(数值异常,输出 {oW}×{oH}),该帧结果无效");
                                byte* px = ptr + y * stride + x * 3;
                                px[0] = (byte)Math.Clamp((int)Math.Round(b * 255f), 0, 255);
                                px[1] = (byte)Math.Clamp((int)Math.Round(g * 255f), 0, 255);
                                px[2] = (byte)Math.Clamp((int)Math.Round(r * 255f), 0, 255);
                            }
                        }
                    }
                }
                finally { dst.UnlockBits(data); }
            }
            catch
            {
                dst.Dispose();   // 【不泄漏】异常路径的 GDI+ 位图:视频路径一帧一次失败会一路累积到 GC 回收
                throw;
            }
            return dst;
        }
        finally
        {
            padSrc?.Dispose();
            if (results != null)
                foreach (var r in results) r.Dispose();
        }
    }

    /// <summary>把位图垫到指定尺寸并做边缘复制(不是拉伸):多余行/列用最边缘像素补,确保模型输入对齐。</summary>
    private static System.Drawing.Bitmap PadEdgeReplicate(System.Drawing.Bitmap src, int pw, int ph)
    {
        int sw = src.Width, sh = src.Height;
        if (sw == pw && sh == ph) return (System.Drawing.Bitmap)src.Clone();
        var dst = new System.Drawing.Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(dst))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            // 先画原图(左上角)
            g.DrawImage(src, new System.Drawing.Rectangle(0, 0, sw, sh),
                new System.Drawing.Rectangle(0, 0, sw, sh), System.Drawing.GraphicsUnit.Pixel);
            // 右侧多余列:复制最右列
            if (pw > sw)
                g.DrawImage(src, new System.Drawing.Rectangle(sw, 0, pw - sw, sh),
                    new System.Drawing.Rectangle(sw - 1, 0, 1, sh), System.Drawing.GraphicsUnit.Pixel);
            // 底部多余行:复制最下行
            if (ph > sh)
                g.DrawImage(src, new System.Drawing.Rectangle(0, sh, sw, ph - sh),
                    new System.Drawing.Rectangle(0, sh - 1, sw, 1), System.Drawing.GraphicsUnit.Pixel);
            // 右下角:复制最右下像素
            if (pw > sw && ph > sh)
                g.DrawImage(src, new System.Drawing.Rectangle(sw, sh, pw - sw, ph - sh),
                    new System.Drawing.Rectangle(sw - 1, sh - 1, 1, 1), System.Drawing.GraphicsUnit.Pixel);
        }
        return dst;
    }

    /// <summary>把位图【四周各垫 pad 像素】并做边缘复制(不是拉伸):上下左右多余的用最边缘行列补,
    /// 使模型输出恰好为内容尺寸的整数倍、无偏移(waifu2x cunet 内裁 18px/边,故需对称垫)。
    /// 内容锚定在 (pad,pad);若某边还需补足偶数/最小,调用方已把多出部分计入 pw/ph,由右侧/下侧带吸收。</summary>
    private static System.Drawing.Bitmap PadEdgeReplicateSym(System.Drawing.Bitmap src, int pw, int ph, int pad)
    {
        int sw = src.Width, sh = src.Height;
        if (sw == pw && sh == ph) return (System.Drawing.Bitmap)src.Clone();
        var dst = new System.Drawing.Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(dst))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            // 内容放 (pad,pad) 处(左上锚定)
            g.DrawImage(src, new System.Drawing.Rectangle(pad, pad, sw, sh),
                new System.Drawing.Rectangle(0, 0, sw, sh), System.Drawing.GraphicsUnit.Pixel);
            // 四周用最边缘行列复制填充
            int leftW = Math.Min(pad, pw - sw), rightW = pw - pad - sw;
            int topH = Math.Min(pad, ph - sh), botH = ph - pad - sh;
            if (leftW > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(0, pad, leftW, sh),
                    new System.Drawing.Rectangle(0, 0, 1, sh), System.Drawing.GraphicsUnit.Pixel);
            if (rightW > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(pad + sw, pad, rightW, sh),
                    new System.Drawing.Rectangle(sw - 1, 0, 1, sh), System.Drawing.GraphicsUnit.Pixel);
            if (topH > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(pad, 0, sw, topH),
                    new System.Drawing.Rectangle(0, 0, sw, 1), System.Drawing.GraphicsUnit.Pixel);
            if (botH > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(pad, pad + sh, sw, botH),
                    new System.Drawing.Rectangle(0, sh - 1, sw, 1), System.Drawing.GraphicsUnit.Pixel);
            if (leftW > 0 && topH > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, leftW, topH),
                    new System.Drawing.Rectangle(0, 0, 1, 1), System.Drawing.GraphicsUnit.Pixel);
            if (rightW > 0 && topH > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(pad + sw, 0, rightW, topH),
                    new System.Drawing.Rectangle(sw - 1, 0, 1, 1), System.Drawing.GraphicsUnit.Pixel);
            if (leftW > 0 && botH > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(0, pad + sh, leftW, botH),
                    new System.Drawing.Rectangle(0, sh - 1, 1, 1), System.Drawing.GraphicsUnit.Pixel);
            if (rightW > 0 && botH > 0)
                g.DrawImage(src, new System.Drawing.Rectangle(pad + sw, pad + sh, rightW, botH),
                    new System.Drawing.Rectangle(sw - 1, sh - 1, 1, 1), System.Drawing.GraphicsUnit.Pixel);
        }
        return dst;
    }

    private static void FillPixelArray(System.Drawing.Bitmap src, float[] tensor, int w, int h)
    {
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = src.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            unsafe
            {
                var ptr = (byte*)data.Scan0.ToPointer();
                int stride = data.Stride;
                int plane = w * h;
                for (int y = 0; y < h; y++)
                {
                    byte* row = ptr + y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = y * w + x;
                        tensor[idx] = row[x * 3 + 2] / 255f;               // R
                        tensor[plane + idx] = row[x * 3 + 1] / 255f;      // G
                        tensor[plane * 2 + idx] = row[x * 3 + 0] / 255f;  // B
                    }
                }
            }
        }
        finally { src.UnlockBits(data); }
    }

    private static void SaveScaled(System.Drawing.Bitmap src, string output, int ow, int oh, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var dst = new System.Drawing.Bitmap(Math.Max(1, ow), Math.Max(1, oh));
        using var g = System.Drawing.Graphics.FromImage(dst);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
        g.DrawImage(src, 0, 0, dst.Width, dst.Height);
        SaveFrameAtomic(dst, output, ct);
    }

    /// <summary>
    /// 带取消校验的原子落盘：先写同目录临时文件，未取消时才原子移动提交到目标路径。
    /// 这样取消后后台推理即使多跑了半块，也不会把调用方已删除的 outPath 重新写回来。
    /// </summary>
    private static void SaveFrameAtomic(System.Drawing.Bitmap bmp, string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) dir = ".";
        var temp = Path.Combine(dir,
            Path.GetFileNameWithoutExtension(path) + ".part_" + Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try
        {
            bmp.Save(temp, System.Drawing.Imaging.ImageFormat.Png);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            if (ct.IsCancellationRequested)
            {
                // 极小竞态：检查通过后、移动完成前用户点了取消。移动后再兜底删除，
                // 保证取消分支删除的 outPath 不会被后台任务留下。
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("取消后清理 ONNX 输出失败(忽略):" + ex.Message.Split('\n')[0]);
                }
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理失败忽略 */ }
        }
    }
}
