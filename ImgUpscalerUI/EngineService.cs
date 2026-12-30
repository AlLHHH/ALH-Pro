// EngineService.cs — 调用放大引擎的后台服务
// 支持:模型/GPU 选择、实时进度解析(引擎 stdout 中的 "xx%")、取消(杀进程)、区域放大(先裁剪再放大)
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ALHPro;

public static partial class EngineService
{
    /// <summary>是否 RTX 50 系(Blackwell)显卡:从 VulkanCheck/GPU 枚举名字判断。
    /// 【它现在只决定"要不要真机探测",不再决定"禁不禁 ncnn"】原先据此一律改走 ONNX;现在 ncnn
    /// 能否用由 EnsureNcnnProbeAsync 实测决定(见 NcnnGpuRisky / ShouldUseOnnx*),50 系探测通过就走 ncnn。
    /// 仍需名字判定的场景:①探测的快速通道(纯 NVIDIA 非 Blackwell 且机内无非 N 卡 → 不探测直接判可用)
    /// ②少数确实只见于 50 系的引擎问题兜底(如 waifu2x 的 ncnn CPU 模式进程退出 exit -1073741819)。
    /// 测试钩子:环境变量 ALH_FORCE_BLACKWELL=1 时强制视为 50 系(开发/诊断用,正常用户不生效)。</summary>
    public static bool IsBlackwellGpu()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("ALH_FORCE_BLACKWELL") == "1") return true;
            var names = new System.Collections.Generic.List<string?>();
            try { names.AddRange(VulkanCheck.Devices.Select(d => d.Name)); } catch { }
            try { names.AddRange(GpuInfo.GetActiveAdapterNames()); } catch { }
            // 判定交给 AlhPro.Core.GpuName(纯函数,有单测):原先这里的 RTX 5[0-9]{2}
            // 连 "RTX 5000 Ada"/"Quadro RTX 5000"(Turing) 一起吞,把跑得动 ncnn 的卡推到更慢的 ONNX。
            return AlhPro.Core.GpuName.AnyIsBlackwell(names);
        }
        catch { return false; }
    }

    /// <summary>照片超分(Real-ESRGAN)是否应走 ONNX 路线:
    /// ①【本机实测】ncnn 在该 GPU 上跑不通(优先判据)②无独显/Vulkan 不可用(只能 CPU,而 ncnn CPU 也崩)
    /// —— 都走 ONNX(DML/CPU 稳)。
    /// 【不再"50 系一律禁用 ncnn"】:50 系上只要真机探测通过(EnsureNcnnProbeAsync,生产帧尺寸 +
    /// 带状黑判据)就走更快的 ncnn-Vulkan。
    /// 【未测过时也不再把 Blackwell 当风险(treatBlackwellAsRiskyWithoutProbe:false)】——与 ShouldUseOnnxWaifu2x
    /// 同一口径。原因:本函数同时被"自检报告 / 界面提示 / ETA 估算"用来【断言】"会走 ONNX",而按型号断言会让
    /// 50 系用户在实测通过(走 ncnn)的情况下仍被告知"已自动改用 ONNX" —— 报告与行为相反(已被用户实测抓到)。
    /// 路由本身不受影响:真正决定走哪条路的地方(VideoService / 图片路径)都是先跑探测、再读结论。</summary>
    public static bool ShouldUseOnnxEsrgan()
    {
        if (EsrganOnnxService.FindModel() == null && EsrganOnnxService.FindAnimeVideoModel() == null)
            return false;
        return NcnnGpuRisky("realesrgan", AppSettings.GpuIndex, treatBlackwellAsRiskyWithoutProbe: false);
    }

    /// <summary>waifu2x 是否应走 ONNX 路线:①【本机实测】ncnn 不可用(优先判据)
    /// ②无独显/Vulkan 不可用(此时只能 CPU,而 waifu2x ncnn CPU 模式有问题会退出)。
    /// 50 系 waifu2x 20250915 新版引擎兼容 Blackwell —— 但"到底行不行"不再靠型号猜,由真机探测决定
    /// (EnsureNcnnProbeAsync:生产帧尺寸 1080×1920 + 带状黑判据);探测通过就用 ncnn(快),失败才 ONNX。
    /// 未探测过时按"Blackwell 不算风险"处理 = 与本次改动前的行为逐字节一致(不引入回归)。</summary>
    public static bool ShouldUseOnnxWaifu2x()
    {
        if (EsrganOnnxService.FindWaifu2xModel() == null) return false;
        return NcnnGpuRisky("waifu2x", AppSettings.GpuIndex, treatBlackwellAsRiskyWithoutProbe: false);
    }

    // ========== ncnn 可用性"真机探测"结论缓存(50 系路由的唯一判据来源)==========
    /// <summary>探测结论(进程内):key = "引擎|GPU编号" → 该设备上 ncnn-Vulkan 实测能否用。
    /// 【为什么要有它】此前 50 系是"一律禁用 ncnn、直接改 ONNX":实测后果是 5060 上 DirectML 建不出会话
    /// (探测 #-1 + 8007000E OOM)→ 落 CPU → 8 秒/帧(40 系走 ncnn 只要 0.24 秒/帧,慢 33 倍)。
    /// 现在改为"先真机探测 → 按结果决定":通过就用 ncnn(快的那条路),失败才 ONNX(明确告知用户)。
    /// 结论缓存(进程内 + 落盘),同一设备不重复试跑;失败过的设备也不会每批重试。</summary>
    private static readonly System.Collections.Generic.Dictionary<string, NcnnVerdictEntry> _ncnnVerdicts = new();
    private static bool _ncnnVerdictsLoaded;   // 落盘文件是否已合并进上面的字典(只读一次,避免反复 I/O)
    private static readonly object _ncnnVerdictLock = new();
    /// <summary>结论有效期(过期自动重测):驱动/引擎/模型都会更新,旧结论不该永久钉死路由。
    /// 【成功 7 天,失败只记 1 天 —— 代价不对称】一次偶发失败(驱动瞬时故障 / GPU 被别的程序占满 /
    /// 探测时传错模型名)会让用户整整一周被挡在慢路上,而重测一次只要 ~15 秒。失败用短 TTL 给机器自愈机会。
    /// 这条不是理论:实测刚踩过 —— 探测调用曾被无条件执行,waifu2x 模式下拿 waifu2x 的模型名去探
    /// realesrgan,必然失败,于是"realesrgan 不可用"这个假结论会被钉 7 天。</summary>
    private static readonly TimeSpan NcnnVerdictTtlOk = TimeSpan.FromDays(7);
    private static readonly TimeSpan NcnnVerdictTtlFail = TimeSpan.FromDays(1);
    private static bool? _nonNvidiaCache;
    /// <summary>本会话内确认"ncnn CPU(-g -1)模式进程退出"(exit -1073741819 内存访问违规)后置位:
    /// 之后所有引擎的 CPU 兜底直接跳过,改为 GPU 0 重算,避免反复进程退出拖慢/停住(双卡机/部分机型实测)。</summary>
    private static bool _ncnnCpuBroken;
    /// <summary>GPU 引擎重试的【递归深度】(0=顶层失败,该重试;≥1=已在重试递归里,直接走降级链防无限递归)。
    /// 此前是静态 bool 闩锁:置位后永不复位 → 宣传的"同设备重试 3 次"整个进程只兑现一次(诊断包里第二次 GPU 失败
    /// 直接报"不再重试"),而且第一次重试就被它自己的递归消耗掉。改成计数 + finally 归还,每次任务都恢复重试能力。</summary>
    private static int _gpuRetryDepth;

    /// <summary>本会话内确认"WinRT BitmapEncoder 编码 JPG 不可用"(视频/后台线程上系统性抛 HRESULT,空消息)
    /// 后置位:后续帧直接走 System.Drawing(转 24bppRgb),不再逐帧尝试 WinRT + 逐帧刷失败日志。</summary>
    private static bool _winrtJpegBroken;

    /// <summary>最近一次探测失败的【用户可读原因】(空 = 上次探测通过/还没探过)。
    /// 供调用方(视频/图片路径)在提示里原样引用,避免各处自写一套措辞;
    /// 措辞规则集中在 AlhPro.Core.ProbeDiagnosis,并有单测守着"无效画面不许甩锅给驱动"这条约束。</summary>
    public static string LastProbeUserMessage { get; private set; } = "";

    /// <summary>【F2 · 2026-09-13 自检修】"要用的那张卡"是不是纯 NVIDIA 且非 50 系 —— 即可以走免探测快速通道的那种卡。
    /// 与旧的 <c>!HasNonNvidiaGpu()</c>(看整机有没有 A/I 卡)不同:混显笔记本(Intel 核显 + N 卡)现在也能走快速通道,
    /// 因为它要用的本来就是那张 N 卡 —— 旧判据让这类机器在每个首次任务上白等一次生产帧尺寸探测(最坏 60 秒)。
    /// 三条判据:名字是 NVIDIA、不是 D3D12 转译层(经转译层跑 ncnn 输出无效画面)、不是 Blackwell(50 系)。
    /// 【拿不准就返回 false】设备表为空/编号越界/名字为空 → 一律老实真机探测:多花最坏 15~60 秒可接受,
    /// "误判为可用 → 用户拿到无效画面"不可接受(判错方向的代价不对称)。
    /// 【2026-11-15 补第 4 条】50 系里"随包的 2026 重编引擎"已经有实测通过的记录(5070 Ti / 5060 都在跑),
    /// 于是再加一个引擎参数:引擎是 2026 重编版时,50 系也准许走快速通道,不再一上车就白等 60 秒探测。
    /// 判据仍然与型号无关地收敛到"引擎是不是重编版"这一个事实上,不按显卡名字猜能力。
    /// 注:本函数只搬动"要不要探测"的判据,探测本身仍是同一套生产帧尺寸口径(不新增第二套判据)。</summary>
    private static bool TargetGpuIsPlainNvidia(int gpuId, string? engine = null)
    {
        try
        {
            string? name = null;
            foreach (var d in VulkanCheck.Devices)
            {
                if (d.Id == gpuId) { name = d.Name; break; }
            }
            return AlhPro.Core.GpuName.IsNvidia(name)
                && !AlhPro.Core.GpuName.IsD3D12Translation(name)
                && (!AlhPro.Core.GpuName.IsBlackwell(name) || EngineIsRebuilt2026(engine ?? string.Empty));
        }
        catch { return false; }
    }
    /// <summary>【2026-11-15】单值壳 IsWaifu2xNcnnUsableAsync 已删:它把"没测成"压成 false,调用方会静默切 ONNX;
    /// 需要判断可用性的地方一律用三态 EnsureNcnnProbeDecisionAsync + NcnnProbeRouting.KeepsNcnn。</summary>

    /// <summary>探测结论落盘条目。
    /// 【为什么用纯文本而不是 JSON】决策键/值都是短标量,JSON 只会引入"私有嵌套类型的反射序列化 +
    /// 裁剪(trim)风险"这类与需求无关的失败面;纯文本还可让人直接读诊断包核查。字段用 TAB 分隔。</summary>
    private sealed class NcnnVerdictEntry
    {
        public bool Ok { get; set; }
        public long At { get; set; }          // Unix 秒(UTC)
        public string Device { get; set; } = "";
        public string Detail { get; set; } = "";
    }

    // 【引擎身份键】realesrgan 会被规整成 realesrgan / realesrgan2026(见 RealEsrganEngineId):
    // 新旧引擎共用同一个键的话,旧版在 50 系上"出无效画面"的结论会把新引擎一起判死。
    // 【F1 · 2026-09-13 自检修:键里补上"模型"维度】旧键只有 engine|gpu,于是"animevideov3 实测通过"
    // 会给 x4plus(实测最慢、最易出无效画面的那支)背书 —— 同一张卡上不同模型的可用性本来就不一样,
    // 结论缓存 7 天,等于长期拿别人的体检报告。现在键 = engine|gpu|model(null/空 = 引擎级结论,如 waifu2x)。
    // 【副作用(可接受)】旧键(没有模型段)读不到,等价于"没测过" → 首次处理时自动重测一次;
    // 这正是想要的语义:结论本来就该按模型算。RIFE 那条键里本来就带模型(见 RifeProbeKey),不受影响。
    // 键格式的【唯一实现】在 AlhPro.Core.NcnnVerdictKey(纯函数,有单测):
    // 键的拼法与前缀匹配必须成对,否则会表现成"写进去读不出来"→ 每次都重测、诊断包里永远"未测"。
    private static string NcnnVerdictKey(string engine, int gpuId, string? model)
        => AlhPro.Core.NcnnVerdictKey.For(EngineId(engine), gpuId, model);

    /// <summary>探测结论落盘文件(与其他设置同在 settings 目录)。首行是格式说明,便于人工核查。</summary>
    private static string NcnnProbeCacheFile => ParaPaths.SettingsFile("ncnn-probe.txt");

    private static string SafeDeviceName(int gpuId)
    {
        try { return GpuInfo.GetEngineDeviceName(gpuId) ?? ""; } catch { return ""; }
    }

    /// <summary>字段净化:去掉分隔符与换行,保证一行一条(诊断包里也不会串行)。</summary>
    private static string OneLine(string s)
        => (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>读落盘结论。文件不存在/不可读/单行损坏都只跳过该行 —— 缓存坏了绝不能影响处理。</summary>
    private static System.Collections.Generic.Dictionary<string, NcnnVerdictEntry>? LoadNcnnVerdicts()
    {
        var path = NcnnProbeCacheFile;
        if (!File.Exists(path)) return null;
        var map = new System.Collections.Generic.Dictionary<string, NcnnVerdictEntry>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] == '#') continue;
            var f = line.Split('\t');
            if (f.Length < 4) continue;
            if (!bool.TryParse(f[1], out var ok)) continue;
            if (!long.TryParse(f[2], out var at)) continue;
            map[f[0]] = new NcnnVerdictEntry { Ok = ok, At = at, Device = f[3], Detail = f.Length > 4 ? f[4] : "" };
        }
        return map;
    }

    /// <summary>把落盘结论一次性合并进进程内字典(已合并过则直接返回)。过期条目直接丢弃 = 过期自动重测。
    /// 调用方必须已持有 _ncnnVerdictLock。</summary>
    private static void EnsureNcnnVerdictsLoaded_NoLock()
    {
        if (_ncnnVerdictsLoaded) return;
        _ncnnVerdictsLoaded = true;
        try
        {
            var map = LoadNcnnVerdicts();
            if (map == null) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var kv in map)
                if (kv.Value != null && now - kv.Value.At >= 0
                    && now - kv.Value.At <= (long)(kv.Value.Ok ? NcnnVerdictTtlOk : NcnnVerdictTtlFail).TotalSeconds)
                    _ncnnVerdicts[kv.Key] = kv.Value;
        }
        catch { }
    }

    /// <summary>取已缓存的 ncnn 可用性结论。null = 没测过(或同编号 GPU 已换卡导致旧结论失效,调用方回到未测状态)。
    /// 首次调用把落盘结论合并进进程内,之后纯内存查表(零 I/O)。全程 try/catch:缓存坏了绝不能影响处理。</summary>
    public static bool? TryGetNcnnVerdict(string engine, int gpuId, string? model = null)
    {
        var key = NcnnVerdictKey(engine, gpuId, model);
        string currentDevice = SafeDeviceName(gpuId);
        try
        {
            lock (_ncnnVerdictLock)
            {
                EnsureNcnnVerdictsLoaded_NoLock();
                if (!_ncnnVerdicts.TryGetValue(key, out var e) || e == null) return null;
                if (!AlhPro.Core.NcnnVerdictKey.DeviceMatches(e.Device, currentDevice)) return null;
                return e.Ok;
            }
        }
        catch { return null; }
    }

    /// <summary>把已缓存的 ncnn 真机探测结论汇总成一行,供自检报告/日志展示。
    /// 【为什么需要它】自检报告此前按显卡型号断言"50 系将走 ONNX",而真实路由由实测决定 ——
    /// 报告必须报实测,否则用户看到的结论和软件实际行为相反(已被用户抓到一次)。没测过就如实写"未测"。</summary>
    public static string DescribeNcnnVerdicts() => DescribeNcnnVerdicts(AppSettings.GpuIndex);

    /// <summary>同上,但显式指定 GPU 编号。诊断包导出时用 —— 写侧(处理任务)用的是
    /// ResolveEngineGpu 解析出来的编号,读侧若固定用 AppSettings.GpuIndex,在"设备表还没枚举"的窗口里
    /// 会查错键,于是明明测过也显示"未测"。两边必须用同一个编号。</summary>
    public static string DescribeNcnnVerdicts(int gpuId)
    {
        try
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var eng in new[] { "realesrgan", AlhPro.Core.RealCugan.EngineName, "waifu2x" })
            {
                var v = TryGetEngineVerdictSummary(eng, gpuId);
                int measured = CountCachedModels(eng, gpuId);
                _ = measured;   // 新口径下"几支通过/哪支失败"由 Describe 如实写出,这里不再拼字符串
                // 【2026-09-27 · E1】把"这次没测通"的原因一并交给汇总行(同一处口径):否则这一行只写"未测",
                // 与逐引擎那行"实测不可用"看起来像两件事(1355 诊断包里就是这么被读错的)。
                parts.Add(AlhPro.Core.NcnnModelVerdicts.Describe(NcnnVerdictEntries(), EngineId(eng), gpuId,
                    LastNotConcludedReason(eng, gpuId)));
            }
            return string.Join(" ", parts);
        }
        catch { return "未测"; }
    }

    // ---------- 【2026-09-27 · E1】"本次没测通"的记账与报告口径(单一来源在 AlhPro.Core.NcnnProbeWording) ----------

    /// <summary>"最近一次**没测通**"的原因,按【引擎|GPU|default】记账(只用于报告与日志,**不参与任何判定**)。
    /// 为什么不落盘:它描述的是"这一次没跑完"这一事实,不是对这张卡的结论 —— 落盘就等于把"没测到"写成"测出不可用"
    /// (1355 那台机就是这么被误判了一整天)。进程内即可,重启后按"未测"从头再来,正是想要的语义。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _notConcluded = new();

    /// <summary>记一条"本次没测通"的原因(键与结论缓存同口径:引擎|GPU|default)。</summary>
    private static void NoteNotConcluded(string engine, int gpuId, string reason)
    {
        try { _notConcluded[NcnnVerdictKey(engine, gpuId, null)] = reason; } catch { }
    }

    /// <summary>这个引擎+这张卡**最近一次没测通**的原因(null = 没记录过 = 干脆没测过)。
    /// 供诊断包/自检报告按统一口径写"未测通";不参与任何路由判定(判定只看落盘结论)。</summary>
    public static string? LastNotConcludedReason(string engine, int gpuId)
    {
        try { return _notConcluded.TryGetValue(NcnnVerdictKey(engine, gpuId, null), out var r) ? r : null; }
        catch { return null; }
    }

    /// <summary>★ **一次 ncnn 探测该怎么写进报告**(逐引擎行的唯一判据)。
    /// 【为什么不能看 <see cref="EnsureNcnnProbeAsync"/> 的返回值】那个 bool 把两种完全不同的事压成一个 false:
    ///   ① 探测**跑完**并判不可用(结论已落盘,值得写"实测不可用");
    ///   ② 探测**没跑完**(60 秒无响应被强杀 / 被取消 / 空闲显存不足跳过了)= 什么都没测到。
    /// 1355 诊断包里 ② 被写成了 ①(用户读到的就是"显卡不可用"),而同一份文件的汇总行写着"未测" ⇒ 自相矛盾。
    /// 现在**判据只看结论缓存**(<see cref="TryGetNcnnVerdict"/>):有结论才说"可用/不可用",没结论一律说"未测通"。
    /// 返回 (Kind, Text):Kind 供调用方/测试区分三种情形,Text 是给用户看的原话。</summary>
    public static (AlhPro.Core.NcnnProbeReport Kind, string Text) DescribeProbeAttempt(string engine, int gpuId)
    {
        bool? verdict = TryGetNcnnVerdict(engine, gpuId);
        if (verdict is true) return (AlhPro.Core.NcnnProbeReport.Available, AlhPro.Core.NcnnProbeWording.AvailableText);
        if (verdict is false) return (AlhPro.Core.NcnnProbeReport.Unavailable, AlhPro.Core.NcnnProbeWording.UnavailableText(EngineId(engine)));
        return (AlhPro.Core.NcnnProbeReport.NotConcluded,
            AlhPro.Core.NcnnProbeWording.NotConcluded(LastNotConcludedReason(engine, gpuId)));
    }

    /// <summary>【2026-09-27 · E2】生产帧尺寸探测所需的**空闲显存下限**(GB)。
    /// 【口径:保守下限,**属估计、未逐档实测**】依据两条:
    ///   ① **同一台机的实测对照**(用户诊断包 ALHPro_Diag_20260927_1355,GTX 1050 Ti 4GB,同一引擎、同一探测形态 1080×1920):
    ///        · 空闲 **2.5 ~ 2.7 GB**:生产帧尺寸探测**连续通过 5 次**(同一天 03:58 / 04:05 / 04:11 / 04:14 / 04:16;
    ///          其中 04:05 那次日志 `资源自检:… 空闲显存 2.5 GB(nvidia-smi)` ⇒ 通过时的**最低点就是 2.5GB**);
    ///        · 空闲 **0.7 GB**:13:56 那次 **60 秒无响应被强杀**。
    ///      两点之间取保守下限 **1.5GB**(约为通过时最低点的一半,给驱动/桌面/别的程序留约 1.0GB 余量)。
    ///   ② **仓库已有显存门槛**:SafeRender.GetVideoConcurrency 里"空闲显存 ≥3GB 才允许 2 路并行"
    ///      (`vramOk2 = FreeVramGB >= 3`)—— 那是"再加一份引擎工作集"的口径;单次探测只需一份 ⇒ 取它的一半。
    /// 【为什么不是硬约束】它只决定"这次要不要白等一分钟",不决定"能不能用":闸门跳过时**不落盘任何结论**,
    /// 用户关掉占显存的程序后重试即可(与"记一天不可用"完全是两回事)。
    /// 【保守性】宁可选低(1.5GB)也不误拦健康机器:开发机常年 3.8~11GB 空闲,那台 1050Ti 通过时是 2.5~2.7GB。</summary>
    public const double ProductionProbeMinFreeVramGB = 1.5;

    /// <summary>生产帧尺寸探测前的空闲显存闸(依据见 <see cref="ProductionProbeMinFreeVramGB"/>)。
    /// 返回 true = 明显不足、这次不跑;out 参数同时给出读数与下限(日志/报告要如实写出数字)。
    /// **读不到空闲显存(AMD/Intel,FreeVramMeasured=false)一律返回 false(不闸)**:不许把"未知"当"不足"。</summary>
    private static bool VramTooLowForProductionProbe(int gpuId, out double freeGb, out double needGb)
    {
        freeGb = 0; needGb = ProductionProbeMinFreeVramGB;
        try
        {
            var gpu = SafeRender.GetVramSnapshotForGpu(gpuId, refreshFree: true);
            if (!gpu.FreeGb.HasValue) return false;
            freeGb = gpu.FreeGb.Value;
            return freeGb < ProductionProbeMinFreeVramGB;
        }
        catch { return false; }
    }

    /// <summary>ncnn 探测结论落盘文件的路径(诊断包要把这个文件原样带上,供作者核查"测了什么、什么时间、什么键")。
    /// 此前诊断包只收集 settings 目录下的 *.json,而这个文件是 .txt → 被静默漏掉,作者只能看到报告里的"未测"。</summary>
    public static string NcnnProbeCacheFilePath => NcnnProbeCacheFile;

    /// <summary>记录探测结论(进程内 + 落盘)。落盘失败只记日志,绝不影响处理。</summary>
    private static void SaveNcnnVerdict(string engine, int gpuId, string? model, bool ok, string detail)
    {
        var key = NcnnVerdictKey(engine, gpuId, model);
        System.Collections.Generic.List<string> lines = new();
        lock (_ncnnVerdictLock)
        {
            EnsureNcnnVerdictsLoaded_NoLock();
            _ncnnVerdicts[key] = new NcnnVerdictEntry
            {
                Ok = ok,
                At = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Device = SafeDeviceName(gpuId),
                Detail = detail,
            };
            lines.Add("# key\tok\tatUnix\tdevice\tdetail  (ALH Pro ncnn 真机探测结论缓存;删掉本文件即强制重新探测)");
            foreach (var kv in _ncnnVerdicts)
                lines.Add($"{OneLine(kv.Key)}\t{kv.Value.Ok}\t{kv.Value.At}\t{OneLine(kv.Value.Device)}\t{OneLine(kv.Value.Detail)}");
        }
        try { File.WriteAllLines(NcnnProbeCacheFile, lines); }
        catch (Exception ex) { AppLogger.Warn($"[探测] ncnn 探测结论落盘失败(不影响本次处理):{ex.Message}"); }
    }

    /// <summary>【50 系路由核心】真机探测某引擎的 ncnn-Vulkan 在本机该 GPU 上能否按【生产形态】跑通,
    /// 结论缓存(进程内 + 落盘),供 NcnnGpuRisky / ShouldUseOnnx* 决定走 ncnn 还是 ONNX。
    /// 【与旧探测口径的区别 —— 旧口径正是"50 系一律禁用"的根因】
    /// ①探测图用【生产帧尺寸 1080×1920】(旧 320×240 太小:真机证据是"小图能过、真实分辨率静默出 0KB 空帧/全黑画面,
    ///   退出码还是 0",于是探测判"可用"→ 整段黑);
    /// ②参数与生产逐字一致(-s 2 -n 0 -t 0 -j 1:1:1 + 真实模型),而不是裸 -s 2;
    /// ③判据含【带状近黑】:IsBlackProbeOutput → FrameInspect.IsDefectiveFrame = 整帧 ≥95% 近黑 或 任一 1/3 主条带 ≥95% 近黑
    ///   (整帧量词在"下 2/3 全黑、上 1/3 正常"时只黑 66%,判不出来 —— 这正是旧探测漏检的形态)。
    /// gpuId&lt;0(用户选 CPU)直接返回 false:ncnn CPU 模式在 50 系上有进程退出 问题(实测 exit -1073741819)。
    /// <param name="force">true = 忽略快速通道与缓存,无条件真机重测一次(仅"导出诊断包"用)。
    /// 【为什么需要它】诊断报告一直显示"未测"有两个独立原因:①报告文本是【按版本缓存的快照】,
    /// 生成于任何探测之前、之后永不刷新;②纯 NVIDIA 非 Blackwell 机型走快速通道**从不落盘结论**。
    /// 导出诊断包时必须拿到"这一刻的真实结论",所以 force 会绕过 ①的缓存短路 与 ②的快速通道,
    /// 仍然复用同一套生产帧探测口径(不新增第二套判据)。</param>
    // ===== 【1x 修复档 · Anime4K 着色器 · 2026-09-21】可用性探测(一次,会话内缓存) =====
    private static bool? _anime4kOk;
    private static readonly object _anime4kLock = new();

    /// <summary>本机能不能在 1x 档用 Anime4K 着色器(`libplacebo` 滤镜 + `custom_shader_path`)。
    /// 【为什么必须先探】libplacebo 依赖可用的 Vulkan:没有的话滤镜初始化失败 ⇒ ffmpeg 直接提示错误、**整批编码失败** ✗。
    /// 所以开跑前探一次,探不过就回退到旧的「2x 超分后缩回」行为(调用点见 VideoView 的 1x 分支),绝不让任务白白失败。
    /// 【为什么用 lavfi 合成图】不依赖任何素材、64×64 单帧,亚秒级;结果按会话缓存,不会每批重试。
    /// 【工作目录是关键】滤镜里只能传**文件名** —— 绝对路径里的 `D:` 会被 ffmpeg 的滤镜参数解析当成选项分隔符
    /// (实测报 "No option name near '/同类工具 Qt6/...'",看着像路径不存在,其实是解析错误),
    /// 所以必须让 ffmpeg 以**自己所在目录**为工作目录(cwd = engines\ffmpeg ⇒ 相对 `shaders\anime4k-v4-a.glsl`)。
    /// 【上一轮的误判更正】曾把一次 "Failed initializing vulkan device" 当成"这版 ffmpeg 用不了 Anime4K";
    /// 复测(连跑 3 次)全部通过,输出与开源 Anime4K 着色器的 Anime4K 逐帧 44.4 dB = 同一处理 ⇒ 那次是瞬时故障。</summary>
    public static async Task<bool> EnsureAnime4kProbeAsync(CancellationToken ct = default)
    {
        lock (_anime4kLock) { if (_anime4kOk.HasValue) return _anime4kOk.Value; }
        // 【2026-09-23】探测之前先定"用哪台 Vulkan 设备"(自动检测,一次/会话)。
        // 顺序不能反:探测与正式滤镜必须用**同一台设备**;先探后选就会出现"探测在 A 卡上通过、
        // 正式滤镜在 B 卡(核显)上挂死"这种最难查的组合。
        try { await EnsureAnime4kVulkanDeviceAsync(ct).ConfigureAwait(false); } catch { }
        // 【自审修正 · 2026-09-21】失败要**再试一次**再下结论:实测出现过"同一条命令这次失败、下次就成功"的瞬时故障
        //   (libplacebo 初始化受 GPU 当时状态影响)。原实现把瞬时失败缓存一整个会话 ⇒ 那一次之后就再也用不上 Anime4K ✗。
        bool ok = await ProbeAnime4kOnceAsync(ct).ConfigureAwait(false);
        string first = ok ? "" : "首次失败";
        if (!ok)
        {
            AppLogger.Info("[探测] 1x 修复(Anime4K)首次未通过,2 秒后重试一次(该滤镜实测出现过瞬时失败)");
            try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { }
            ok = await ProbeAnime4kOnceAsync(ct).ConfigureAwait(false);
        }
        AppLogger.Info(ok
            ? ($"[探测] 1x 修复(Anime4K {AlhPro.Core.Anime4k.ShaderFileName}):着色器可用 ✓(Vulkan + libplacebo 正常)"
               + (first.Length > 0 ? "(重试后通过)" : ""))
            : "[探测] 1x 修复(Anime4K):不可用 ✗(两次都失败)⇒ 1x 自动改为「按 2x 超分后缩回原尺寸」");
        lock (_anime4kLock) { _anime4kOk = ok; }
        return ok;
    }

    /// <summary>跑一次探测(不含缓存与日志结论)。见 <see cref="EnsureAnime4kProbeAsync"/> 的说明。</summary>
    /// <summary>Anime4K 的 Vulkan 设备参数。
    /// 【为什么要它】双显卡机(核显+独显)上 libplacebo 可能把 Vulkan 设备选到核显而停住或失败;
    /// libplacebo 滤镜自己没有选设备的选项(只有 inherit_device,已用 ffmpeg -h filter=libplacebo 查实),
    /// 必须走 ffmpeg 的设备初始化。
    /// 【2026-09-23 收口:从"测试钩子"升级为"自动选择"】
    ///   ① 环境变量 `ALH_FORCE_ANIME4K_DEVICE=&lt;n&gt;`(作者/用户手动指定)优先级最高 —— 它既是排查手段,
    ///      也是自动选错时的逃生口;设了它会把**设备枚举结果**一起写进日志,一眼看出 n 对应哪张卡。
    ///   ② 没设钩子时,用 <see cref="EnsureAnime4kVulkanDeviceAsync"/> 自动检测出来的索引(缓存见那里)。
    ///   ③ 都没有 ⇒ 空串(与改动前逐字一致)。
    /// 本机实测(单卡 4060):自动检测认为"只有一台设备"⇒ 返回空串 ⇒ 本机行为**一字未变**。</summary>
    private static string Anime4kDeviceArgs()
    {
        try
        {
            var forced = Environment.GetEnvironmentVariable("ALH_FORCE_ANIME4K_DEVICE");
            if (!string.IsNullOrWhiteSpace(forced))
            {
                var f = forced.Trim();
                AppLogger.Info("[探测] Anime4K 按**手动钩子** ALH_FORCE_ANIME4K_DEVICE=" + f + " 指定 Vulkan 设备索引"
                    + "(可用索引见紧随其后的枚举结果;索引不存在时 ffmpeg 会直接报 Unable to find device with index N)");
                return "-init_hw_device vulkan=alh:" + f + " -filter_hw_device alh ";
            }
            int? auto = Anime4kVulkanDeviceIndex;
            if (auto.HasValue) return AlhPro.Core.Anime4kVulkanDevice.DeviceArgs(auto.Value);
            return "";
        }
        catch { return ""; }
    }

    // ===== 【2026-09-23 · Anime4K 收口】自动选择 Vulkan 设备 =====
    private static int? _anime4kDevIdx;            // null = 还没检测(或检测后决定"不指定")
    private static bool _anime4kDevDone;           // 检测过就不再重复跑 ffmpeg
    private static readonly object _anime4kDevLock = new();

    /// <summary>自动检测出来的 Anime4K Vulkan 设备索引(null = 不指定,交给 ffmpeg 默认)。
    /// 【供给方是 VideoService】它要把同一个索引拼进**正式合帧命令**(见 VideoService 里 muxBase 那行)——
    /// 只把设备选对用在探测上等于没修:探测过、正式滤镜又回到"听天由命"。</summary>
    public static int? Anime4kVulkanDeviceIndex
    {
        get { lock (_anime4kDevLock) return _anime4kDevIdx; }
    }

    /// <summary>枚举本机 Vulkan 设备并挑一台给 Anime4K 用(一次/会话)。
    /// 【怎么枚举】ffmpeg 没有"只列设备"的开关,只能用 `-init_hw_device vulkan=alh` + 一条 lavfi 空源
    /// (本机实测 443ms,不碰素材、不写文件)。`-v verbose` 会把 `GPU listing:` 整段打出来 ——
    /// 于是"索引 ↔ 设备名"是**读出来的事实**而不是试出来的。
    /// 【策略】见 AlhPro.Core.Anime4kVulkanDevice(单设备不指定 / 按界面选的卡 / 优先独显 NVIDIA / 分不出来就不猜)。
    /// 【失败怎么办】任何异常都只写日志、返回 null(退回 ffmpeg 默认)—— 这一步绝不能挡住建滤镜。</summary>
    public static async Task<int?> EnsureAnime4kVulkanDeviceAsync(CancellationToken ct = default)
    {
        lock (_anime4kDevLock) { if (_anime4kDevDone) return _anime4kDevIdx; }
        int? picked = null;
        try
        {
            var ff = VideoService.FfmpegPath;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            {
                AppLogger.Warn("[探测] Anime4K 设备枚举跳过:找不到 ffmpeg");
            }
            else
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ff,
                    Arguments = AlhPro.Core.Anime4kVulkanDevice.ListDevicesArgs,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(ff) ?? ".",
                };
                using var pr = App.ActiveProcesses.Start(psi);
                if (pr != null)
                {
                    var errTask = pr.StandardError.ReadToEndAsync();   // 这条列表走 stderr
                    var stdout = pr.StandardOutput.ReadToEndAsync();
                    if (!pr.WaitForExit(20000))
                    {
                        try { pr.Kill(entireProcessTree: true); } catch { }
                        AppLogger.Warn("[探测] Anime4K 设备枚举超时(20 秒)——按默认设备继续");
                    }
                    else
                    {
                        var log = await errTask.ConfigureAwait(false) ?? "";
                        var devices = AlhPro.Core.Anime4kVulkanDevice.ParseGpuListing(log);
                        // 【谁优先】界面/设置里正在用的那张卡(AppSettings.GpuName 与 GpuIndex 是一起存的):
                        // 处理用哪张卡、滤镜就该用哪张卡,不能各选各的。
                        string? prefer = null;
                        try { prefer = AppSettings.GpuName; } catch { }
                        picked = AlhPro.Core.Anime4kVulkanDevice.Pick(devices, prefer);
                        AppLogger.Info(AlhPro.Core.Anime4kVulkanDevice.Describe(devices, picked, prefer, "自动检测"));
                        if (picked.HasValue)
                            AppLogger.Info($"[探测] Anime4K 将使用 Vulkan 设备索引 {picked.Value}"
                                + $"(参数:{AlhPro.Core.Anime4kVulkanDevice.DeviceArgs(picked.Value).Trim()};"
                                + "本条同样会拼进正式合帧命令,保证探测与正式滤镜同一张卡)");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[探测] Anime4K 设备枚举异常,按默认设备继续:" + ex.GetType().Name + ": " + ex.Message);
        }
        lock (_anime4kDevLock) { _anime4kDevIdx = picked; _anime4kDevDone = true; }
        return picked;
    }

    private static async Task<bool> ProbeAnime4kOnceAsync(CancellationToken ct)
    {
        try
        {
            var ff = VideoService.FfmpegPath ?? throw new FileNotFoundException("未找到 ffmpeg");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ff,
                // -v error 让失败原因只有一两行;输入用 lavfi 合成,不碰素材
                                Arguments = Anime4kDeviceArgs() + $"-v error -f lavfi -i \"testsrc=size=64x64:rate=1\" -frames:v 1 " +
                            $"-vf \"{AlhPro.Core.Anime4k.ProbeFilter}\" -f null -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ff) ?? ".",
            };
            using var pr = App.ActiveProcesses.Start(psi);
            if (pr == null) return false;
            var errTask = pr.StandardError.ReadToEndAsync();
            var stdout = pr.StandardOutput.ReadToEndAsync();
            // 【2026-09-22 放宽 20→60 秒】用户 5060 机器诊断包里这条结论是"无响应(超时被强杀)":
            // 该机是 5060 Laptop + Intel 核显双显卡,首次 Vulkan 设备初始化 + 着色器编译可能远超 20 秒
            // (同类先例见本文件探测小节:小图探测曾因"4060 首次加载 Vulkan >5s"从 5 秒放宽到 15 秒)。
            // 下面那 2 秒后重试一次的逻辑保留不变。失败仍然只影响 Anime4K 这一支,不再牵连整条引擎。
            if (!pr.WaitForExit(60000))
            {
                try { pr.Kill(entireProcessTree: true); } catch { }
                // 【2026-09-22 补】超时路径过去一条 stderr 都不留,只写"无响应(超时被强杀)" ⇒
                // 诊断包里永远分不清是"慢"、"挂死"还是"Vulkan 选错了设备(双显卡机选了核显)"。
                // 这里把已读到的 stderr 尾部留证(限 400 字、换行压成 | 以免刷屏);并记下完整命令,
                // 便于对着命令行复现。
                string tail = "";
                try
                {
                    var done = await Task.WhenAny(errTask, Task.Delay(1500, ct)).ConfigureAwait(false);
                    if (done == errTask) tail = (errTask.Result ?? "").Trim();
                }
                catch { }
                if (tail.Length > 400) tail = tail.Substring(tail.Length - 400);
                AppLogger.Warn("[探测] 1x 修复(Anime4K):探测超时(60 秒)"
                    + (tail.Length > 0 ? $" stderr 尾部:{tail.Replace("\n", " | ")}" : " (超时前无任何 stderr 输出 ⇒ 更像挂死/设备初始化停住,不是单纯慢)"));
                AppLogger.Info($"[探测] Anime4K 探测命令:{psi.FileName} {psi.Arguments} (cwd={psi.WorkingDirectory})");
                return false;
            }
            if (pr.ExitCode == 0) return true;
            var err = (await errTask.ConfigureAwait(false)).Trim();
            AppLogger.Warn($"[探测] 1x 修复(Anime4K)失败:{(err.Length > 0 ? err.Split('\n')[0] : "退出码非 0")}");
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[探测] 1x 修复(Anime4K)探测异常:{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>【2026-11-12】三态版本:**调用方要区分「实测不可用」与「这次没测成」时必须用它**。
    /// 老 bool 版本把四种情况(实测不可用 / 空闲显存不足跳过 / 本会话已跳过 / 被取消)压成同一个 false,
    /// 于是"显存不够没探"会被路由成"ncnn 不可用"⇒ 整段切 ONNX。真机事故与代价见
    /// <see cref="AlhPro.Core.NcnnProbeRouting"/> 的文件头(RTX 5060 Ti,6 秒/帧 vs 0.1~0.3 秒/帧)。</summary>
    /// <summary>【2026-11-16】不再"一次不可用就定生死":实测不可用时按本表间隔再补测两轮(共 3 次),
    /// 仍不行才把 Unavailable 交给调用方。理由见 <see cref="ProbeRetryPolicy"/>:健康卡也会被一次瞬时失败判死,
    /// 而那条结论的代价不是重试 20 秒,是整段任务改走慢 20~60 倍的 ONNX。</summary>
    public static readonly int[] NcnnUnavailableReprobeDelaysMs = { 3000, 8000 };

    public static async Task<AlhPro.Core.NcnnProbeReport> EnsureNcnnProbeDecisionAsync(
        string engine, int gpuId, string? model, CancellationToken ct, bool force = false)
    {
        var decision = await EnsureNcnnProbeCoreAsync(engine, gpuId, model, ct, force).ConfigureAwait(false);
        if (decision != AlhPro.Core.NcnnProbeReport.Unavailable || gpuId < 0) return decision;
        for (int i = 0; i < NcnnUnavailableReprobeDelaysMs.Length; i++)
        {
            if (ct.IsCancellationRequested) return decision;
            int delay = NcnnUnavailableReprobeDelaysMs[i];
            AppLogger.Warn($"[探测] {engine} GPU({gpuId}) 实测不可用 —— {delay / 1000.0:0.#} 秒后补测"
                + $"(第 {i + 2}/{NcnnUnavailableReprobeDelaysMs.Length + 1} 次;一次瞬时失败不该让整段走慢路)");
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return decision; }
            decision = await EnsureNcnnProbeCoreAsync(engine, gpuId, model, ct, force: true).ConfigureAwait(false);
            if (decision != AlhPro.Core.NcnnProbeReport.Unavailable)
            {
                AppLogger.Info($"[探测] {engine} GPU({gpuId}) 补测第 {i + 2} 次改判:"
                    + (decision == AlhPro.Core.NcnnProbeReport.Available ? "可用 → 走 ncnn" : "未测通 → 仍按 ncnn 处理"));
                return decision;
            }
        }
        AppLogger.Warn($"[探测] {engine} GPU({gpuId}) 连测 {NcnnUnavailableReprobeDelaysMs.Length + 1} 次都不可用 —— 才认这条结论");
        return decision;
    }

    /// <summary>兼容壳:老调用点只关心"能不能用 ncnn"时仍可用。**新写的路由判断请用三态版本**,
    /// 否则又会把"没测通"当成"测出不可用"。</summary>
    public static async Task<bool> EnsureNcnnProbeAsync(string engine, int gpuId, string? model, CancellationToken ct,
        bool force = false)
        => await EnsureNcnnProbeDecisionAsync(engine, gpuId, model, ct, force).ConfigureAwait(false)
           == AlhPro.Core.NcnnProbeReport.Available;

    private static async Task<AlhPro.Core.NcnnProbeReport> EnsureNcnnProbeCoreAsync(
        string engine, int gpuId, string? model, CancellationToken ct, bool force)
    {
        const AlhPro.Core.NcnnProbeReport Available = AlhPro.Core.NcnnProbeReport.Available;
        const AlhPro.Core.NcnnProbeReport Unavailable = AlhPro.Core.NcnnProbeReport.Unavailable;
        const AlhPro.Core.NcnnProbeReport NotConcluded = AlhPro.Core.NcnnProbeReport.NotConcluded;
        if (gpuId < 0) return Unavailable;
        // 【快速通道:纯 NVIDIA 非 Blackwell + 机内没有非 NVIDIA 显卡 → 不探测,直接判可用】
        // 理由:①这套组合从无"ncnn-Vulkan 跑不通"的实测证据(实测出问题的是 50 系、AMD、无独显);
        // ②一次探测要 ~15 秒,而图片路径上一个任务可能总共只要 2 秒 —— 不能先白等 15 秒;
        // ③真出问题还有引擎自身的"输出全黑 → 该设备判不可用 + 降级链"兜底(见 IsEngineGpuUsableAsync)。
        // 50 系 / AMD / Intel 核显一律照旧真机探测,该走的自适应一点不少。
        // 【2026-11-15】例外:50 系 + 随包 2026 重编引擎(已有多台实测通过)不再白等这次探测,
        // 判据传进 TargetGpuIsPlainNvidia(engine) 里,与显卡型号解耦、只看"引擎是不是重编版"这一事实。
        if (!force && TargetGpuIsPlainNvidia(gpuId, engine)) return Available;   // F2:按目标卡 + 引擎版本判定
        if (!force)
        {
            var cached = TryGetNcnnVerdict(engine, gpuId, model);
            if (cached.HasValue)
            {
                AppLogger.Info($"[探测] {engine} GPU({gpuId}/{SafeDeviceName(gpuId)})沿用已缓存结论:" +
                    (cached.Value ? "ncnn-Vulkan 可用 → 走 ncnn(不重复试跑)" : "ncnn-Vulkan 不可用 → 走 ONNX(不每批重试)"));
                return cached.Value ? Available : Unavailable;
            }
        }
        else
        {
            AppLogger.Info($"[探测] {engine} GPU({gpuId})强制真机重测(诊断包导出:绕过快速通道与缓存,拿到当前真实结论)");
        }
        // 【2026-09-28 · t58 M1】★本会话"同一键最多探一次"。
        // 承接 t56:被强杀/取消的探测**不落盘**(对),但代价是那类机器**每次任务**都重探 ——
        // 复核方量到最坏 `60 秒超时 + 3 秒退避 + 60 秒 = 123 秒/引擎`,而一次视频任务可能触发 2~3 个引擎。
        // 现在:同一键在本进程里"试过且没测通"就不再探(照样不落盘、照样按"本次未测通"报告)。
        // **进程内记忆**(见 AlhPro.Core.NcnnProbeSessionLedger):重启软件即清空 ⇒ "下次照旧试"不变。
        if (SessionAlreadyTriedNotConcluded(engine, gpuId, model))
        {
            int perAttempt = AlhPro.Core.ProbeRetryPolicy.PipelineFullFrameProbe.MaxAttempts;
            AppLogger.Info($"[探测] {engine} GPU({gpuId})本会话已试过同一键且未测通 —— 跳过重复探测"
                + $"(不再白等最坏 {perAttempt}×60 秒 + 退避;重启软件即可重试),本次按「未测通」报告");
            return NotConcluded;
        }
        // 【2026-09-27 · E2】★生产帧尺寸探测前的【空闲显存闸】。
        // 【为什么加】用户诊断包 ALHPro_Diag_20260927_1355:GTX 1050 Ti 4GB,**空闲显存只剩 0.7GB**,
        // 却仍然去跑 1080×1920 的 ncnn 探测 ⇒ 白等 60 秒 + 被强杀 + 报告还把那一次写成"实测不可用"(E1)。
        // 【闸门只做一件事】明显不足时**不跑这次探测**,给用户一句"为什么 + 怎么办",并且**不落盘任何结论**
        // (不是能力判定,更不是"不可用")—— 关掉占显存的程序后重试即可。
        // 【测不到就不闸】AMD/Intel 读不到空闲显存(FreeVramMeasured=false)时一律照旧跑:不许拿"未知"当"不足"。
        // 【刻意**不**记进 M1 台账】这条闸门根本没花等待时间,而且它给用户的承诺正是"关掉占显存的程序后重试" ⇒
        // 同会话内重试必须仍然有效(把"没探过"当"探过了"会当场违背那句提示)。
        // 【2026-11-12】先重读一次空闲显存:缓存是"启动时那一次"的读数,几分钟后早已无意义
        // (RTX 5060 Ti 那台机启动时 0.2GB,整个任务因此被误判走在 ONNX 上)。
        if (VramTooLowForProductionProbe(gpuId, out double freeGb, out double needGb))
        {
            string reason = AlhPro.Core.NcnnProbeWording.VramShortfallReason(freeGb, needGb);
            NoteNotConcluded(engine, gpuId, reason);
            LastProbeUserMessage = "";
            AppLogger.Warn($"[探测] {engine} GPU({gpuId}) {AlhPro.Core.NcnnProbeWording.NotConcluded(reason)}");
            AppLogger.Info(AlhPro.Core.NcnnProbeWording.VramShortfallHint(freeGb, needGb));
            return NotConcluded;
        }
        int runNo = Interlocked.Increment(ref _productionProbeRuns);
        AppLogger.Info($"[探测] {engine} GPU({gpuId})首次真机探测(生产帧尺寸 1080×1920,模型 {model ?? "(默认)"} + 带状黑判据,"
            + $"最长约 60 秒;若超时/无响应会退避 {AlhPro.Core.ProbeRetryPolicy.PipelineFullFrameProbe.BackoffMs / 1000.0:0.#} 秒再试一次;"
            + $"本会话第 {runNo} 次真机探测)...");
        // 【2026-09-24 · 超时/无响应只重试一次再判死】真机踩过(2026-09-22 22:22):一次
        // 「realesrgan GPU(0) 60 秒无响应(疑似 hang)」被强杀 → 当场落失败结论(TTL 1 天)→ 之后【一整天】
        // 该引擎/该模型全走 ONNX 慢路(实测 3880 ms/帧 vs 标称 0.26~0.30 秒/帧);而这个探测自己的注释就写着
        // "realesrgan-x4plus 在 4060 上要 24.1 秒" ⇒ 健康卡完全可能被一次瞬时超时判死。
        // 现在"要不要再试一次 / 试几次 / 退避多久"全由 AlhPro.Core.ProbeRetryPolicy 按【档位】决定(可单测):
        //   · 本函数走 pipeline 档(fullFrame:true):超时/无响应 → 退避 3 秒重试一次;
        //     确定性失败(初始化即崩 / 进程起不来 / 参数或编译错误 / 出图但无效画面 / 无产出)→ 一次都不重试(理由见 Core)。
        //   · 小图活性检查(fullFrame:false,挑卡/编号纠正/核显切换)另有自己的档(1.5 秒×最多 3 次,见 Core 的两个 profile)。
        // 只有【重试后仍失败】才落失败结论(TTL 1 天);重试成功即成功(TTL 7 天,见 SaveNcnnVerdict 的 TTL 口径)。
        // 每次重试决策与结果都经 log 回调进日志(第几次、为什么、退避多久、结果),绝不静默。
        var outcome = await ProbeEngineGpuAsync(engine, gpuId, ct, fullFrame: true, model: model).ConfigureAwait(false);
        bool ok = outcome.Ok;
        // 【2026-09-24 复审修正 · 取消 ≠ 判死】任何时刻 ct 已取消都在这里落地:不落盘**任何**结论。
        // 真实触发路径:调用方(VideoService 预检等)传的是用户 ct ⇒ 探测卡满 60 秒时用户最可能点取消,
        // 而取消正好会落在"超时失败之后、重试之前"那段退避里 —— 此时 RunAsync 返回的是"上一次失败",
        // 但探测根本没跑完:落盘就等于"用户点一次取消,该引擎/模型接下来一整天走 ONNX 慢路"。
        // 日志也要按取消说,不许写成"确定性失败"(那是归因错误,会把排查方向带偏)。
        if (ct.IsCancellationRequested || outcome.Cancelled)
        {
            // 【2026-09-27 · E1】取消那一路的措辞收进 AlhPro.Core.NcnnProbeWording(唯一来源):
            // 之前这里自己拼了两句、诊断包导出处又自己拼一句,三处口径不一致 ⇒ 用户读到"实测不可用"。
            string cancelReason = AlhPro.Core.NcnnProbeWording.NotConcludedReasonFrom(
                outcome.Kind, outcome.Detail, cancelled: true);
            NoteNotConcluded(engine, gpuId, cancelReason);
            MarkSessionNotConcluded(engine, gpuId, model);     // 【t58 M1】本会话同一键不再重探
            LastProbeUserMessage = "";
            AppLogger.Warn($"[探测] {engine} GPU({gpuId}) {AlhPro.Core.NcnnProbeWording.NotConcluded(cancelReason)}");
            return NotConcluded;
        }
        var failKind = outcome.Kind;
        string failDetail = outcome.Detail ?? "";
        // 【2026-09-27 · E1】**只有"跑完并得出形态"的结论才配落盘**。被强杀的 Hang(=没跑完)、进程起不来、
        // 探测自身异常都被判成"没测通":不写任何结论(否则就是把"没测到"记成"测出不可用",而这条结论 TTL 1 天)。
        // 判据是纯函数 AlhPro.Core.NcnnProbeWording.IsConclusiveOutcome(可单测),这里只问它、不自己写 if。
        if (!AlhPro.Core.NcnnProbeWording.IsConclusiveOutcome(outcome.Kind, cancelled: false))
        {
            string inconclusiveReason = AlhPro.Core.NcnnProbeWording.NotConcludedReasonFrom(
                outcome.Kind, outcome.Detail, cancelled: false);
            NoteNotConcluded(engine, gpuId, inconclusiveReason);
            MarkSessionNotConcluded(engine, gpuId, model);     // 【t58 M1】本会话同一键不再重探
            LastProbeUserMessage = "";
            AppLogger.Warn($"[探测] {engine} GPU({gpuId}) {AlhPro.Core.NcnnProbeWording.NotConcluded(inconclusiveReason)}");
            return NotConcluded;
        }
        // 结论按【引擎|GPU|模型】记账(决策键);明细带上失败形态与探测次数 ——
        // 诊断包里一眼能分出"初始化即崩"还是"出图但无效画面",也一眼能看出"这次是不是重试过"。
        SaveNcnnVerdict(engine, gpuId, model, ok,
            (ok ? "probe ok" : "probe failed: " + AlhPro.Core.ProbeDiagnosis.ShortName(failKind))
            + $"; model={model ?? "(default)"}; attempts={outcome.Attempts}");
        if (ok)
        {
            LastProbeUserMessage = "";
            AppLogger.Info($"[探测] {engine} GPU({gpuId})真机探测通过"
                + (outcome.Retries > 0 ? $"(第 {outcome.Attempts} 次才通过:已如实重试 {outcome.Retries} 次)" : "")
                + " → 使用 ncnn-Vulkan(50 系未禁用,走最快路径)");
        }
        else
        {
            // 【按形态说话】初始化即崩(Blackwell 上=NVIDIA 驱动问题)与"出图但无效画面"是两回事,不能混为一谈
            LastProbeUserMessage = AlhPro.Core.ProbeDiagnosis.Describe(failKind, IsBlackwellGpu(),
                EngineLabel(engine));
            // 【措辞自洽】"共探测 N 次"一律取实际尝试数(attempts);重试过就说"已重试 k 次仍失败",
            // 没重试才允许说"确定性失败,按判据未重试"(取消那条路已在上面 return,不会走到这里)。
            AppLogger.Warn($"[探测] {engine} GPU({gpuId})真机探测失败({AlhPro.Core.ProbeDiagnosis.ShortName(failKind)}"
                + (failDetail.Length > 0 ? ";" + failDetail : "")
                + $";共探测 {outcome.Attempts} 次"
                + (outcome.Retries > 0
                    ? $"(已重试 {outcome.Retries} 次仍失败)"
                    : failKind == AlhPro.Core.ProbeFailureKind.Hang
                        ? "(超时/无响应未重试)"
                        : "(确定性失败,按判据未重试)")
                + ")→ 为稳定性改用 ONNX(结论已记住,不再重复试)。"
                + LastProbeUserMessage);
        }
        return ok ? Available : Unavailable;
    }

    /// <summary>【2026-09-28 · t58 M1】本会话"已试过但没测通"的键台账(**纯内存,永不落盘** ——
    /// 机制与理由见 <see cref="AlhPro.Core.NcnnProbeSessionLedger"/>:把最坏等待从"每任务 123 秒"
    /// 压到"每会话每键一次",同时保住 t56 的"重启照旧试")。</summary>
    private static readonly AlhPro.Core.NcnnProbeSessionLedger _sessionNotConcluded = new();

    /// <summary>本进程内**实际发起过**的生产帧尺寸探测次数(自测/诊断用:验证"每会话每键最多一次")。
    /// 只在真正要起引擎探测那一刻 +1;命中缓存 / 快速通道 / 空闲显存闸 / 本会话跳过都**不算**。</summary>
    private static int _productionProbeRuns;

    /// <summary>本会话实际发起过的生产帧尺寸探测次数(读它不打日志,诊断包/自测可随时取)。</summary>
    public static int ProductionProbeRunCount => System.Threading.Volatile.Read(ref _productionProbeRuns);

    /// <summary>本会话已记下多少个"试过但没测通"的键(诊断用)。</summary>
    public static int SessionNotConcludedCount => _sessionNotConcluded.Count;

    /// <summary>这个键本会话是否**已经试过且没测通**(true = 调用点必须跳过;超分探测与 RIFE 探测共用同一本台账)。
    /// 【2026-09-30 · t62 B1 修】**极性只有一个说法:true = 已试过 ⇒ 跳过**。调用点因此写成
    /// `if (SessionAlreadyTriedNotConcluded(engine, gpuId, model)) { …跳过… }`,**没有 `!`**;
    /// 只读查询 <see cref="WouldSkipProbeThisSession"/> 用的是**同一个判断**(Core 的 `ShouldSkip`),
    /// 对同一状态给出**同一答案** —— 这正是 B1 缺的那条不变量(已由反射探针 + 契约测试钉住)。
    /// 【B1 留档】t60 把这里接成 Core 的 `TryBeginAttempt`(语义是"true = 允许发起"),而调用点仍按
    /// "true = 已试过"写 ⇒ **台账为空时第一次调用就进了跳过分支**:整个会话里超分 ncnn 探测
    /// (realesrgan / waifu2x / realcugan)永远不会真正发起、日志谎称"本会话已试过同一键",
    /// 能走 ncnn 的机器被静默降级 ONNX。根因是"同一件事有两个极性相反的说法"。
    /// 【计数】`countAttempt: true` ⇒ 允许 / 跳过各记一次(台账 `AttemptsAllowed` / `AttemptsSkipped`),
    /// 所以这两个计数是**生产路径上的真计数**;而报告路径只读地问一次、不会被算成"发起过一次探测"。</summary>
    private static bool SessionAlreadyTriedNotConcluded(string engine, int gpuId, string? model)
        => _sessionNotConcluded.ShouldSkip(NcnnVerdictKey(engine, gpuId, model), countAttempt: true);

    /// <summary>【t60 F3】**只读**查询:这个引擎 + 这个键在本会话会不会被 M1 台账跳过。
    /// 诊断包导出前用它决定状态栏文案 —— 不许出现"宣称在实测、其实跳过"(t59 复核抓到的原话)。
    /// 刻意**不产生副作用**(不计数、不改台账),所以它在报告路径上可以被安全地问一次。</summary>
    public static bool WouldSkipProbeThisSession(string engine, int gpuId, string? model = null)
    {
        try { return _sessionNotConcluded.ShouldSkip(NcnnVerdictKey(engine, gpuId, model)); }
        catch { return false; }
    }

    /// <summary>本会话 M1 台账**允许发起**过多少次探测(生产路径真计数;诊断/自测用)。</summary>
    public static int SessionProbeAttemptsAllowed => _sessionNotConcluded.AttemptsAllowed;

    /// <summary>本会话被 M1 台账**跳过**过多少次探测(生产路径真计数;诊断/自测用)。</summary>
    public static int SessionProbeAttemptsSkipped => _sessionNotConcluded.AttemptsSkipped;

    /// <summary>记下"这个键试过了、没测通"——**只活在本次运行**;调用方必须已经按统一口径报过"未测通"。</summary>
    private static void MarkSessionNotConcluded(string engine, int gpuId, string? model)
    {
        try { _sessionNotConcluded.MarkNotConcluded(NcnnVerdictKey(engine, gpuId, model)); } catch { }
    }

    /// <summary>补帧(RIFE)同款"先探后决定 + 结论缓存"。
    /// 旧逻辑在 50 系上【直接】改走 ONNX、不做任何探测(原文:"50系(Blackwell)ncnn 补帧引擎会 hang,直接改用 ONNX")。
    /// 现在改为真实插一帧实测(含"出帧但颜色损坏"判据):通过就用更快的 ncnn-Vulkan 补帧,失败才 ONNX。
    /// 模型名进缓存 key:NIHUI 老模型(anime/HD/UHD/v2.3/anime)与 v4.x 架构不同,稳定性不能互相顶替。</summary>
    public static async Task<bool> EnsureRifeNcnnProbeAsync(string rifeExe, string model, int gpuId, CancellationToken ct,
        int frameW = 0, int frameH = 0)
    {
        if (gpuId < 0 || string.IsNullOrEmpty(rifeExe)) return false;
        var key = RifeProbeKey(rifeExe, model, frameW, frameH);
        var cached = TryGetNcnnVerdict(key, gpuId);
        if (cached.HasValue)
        {
            AppLogger.Info($"[探测] 补帧 {model} GPU({gpuId})沿用已缓存结论:" + (cached.Value ? "可用 → 走 ncnn-Vulkan" : "不可用 → 走 ONNX"));
            return cached.Value;
        }
        // 【2026-10-15 · 5760×5760 毒化事故的源头】实测故障带(≥InterpSizePolicy.NcnnRefusePixels,
        // 真机 7680×4320 静默全黑)里的尺寸**根本不会交给 ncnn**(InterpSizePolicy 按尺寸拒跑),
        // 所以【不要探】:探了只会得到一条"出图但画面无效画面"的结论,还会被同尺寸档的其它任务复用。
        // 这里直接按"本次别走 ncnn"返回,并且**不写任何缓存结论** —— 故障带是已知限制,不是这张卡的判决。
        var rifeSizeVerdict = AlhPro.Core.InterpSizePolicy.JudgeInputSize(frameW, frameH);
        if (rifeSizeVerdict.RefuseNcnn)
        {
            AppLogger.Info($"[探测] 补帧 {model} GPU({gpuId})输入 {frameW}×{frameH} 属实测故障带(ncnn 会静默全黑)"
                + " ⇒ 不探测、也不写任何缓存结论(该尺寸本来就不交给 ncnn),本次直接用稳定引擎(ONNX)");
            return false;
        }
        // 【2026-09-28 · t58 M1 + L3】与超分探测同口径的两道闸:
        //   ① M1:本会话这一键试过且没测通 ⇒ 不再重探(与超分共用 <see cref="_sessionNotConcluded"/>);
        //   ② L3:取消闸门 —— RIFE 探测**此前没有**这道闸(超分探测有):ct 一取消,`IsRifeGpuUsableAsync`
        //      会把 OperationCanceledException 抛进它自己的兜底 catch,返回 StartupFailed("进程起不来")⇒
        //      这里就去落盘一条 `rife probe failed: 进程起不来;探测过程异常:The operation was canceled.`(TTL 1 天)
        //      —— 那正是 t56 从超分探测里消灭掉的那类假结论(用户点一次取消 = 补帧接下来一整天走 ONNX)。
        if (_sessionNotConcluded.ShouldSkip(key))
        {
            AppLogger.Info($"[探测] 补帧 {model} GPU({gpuId})本会话已试过同一键且未测通 —— 跳过重复探测(重启软件即可重试)");
            return false;
        }
        AlhPro.Core.ProbeFailureKind failKind = AlhPro.Core.ProbeFailureKind.None;
        string failDetail = "";
        bool ok = await IsRifeGpuUsableAsync(rifeExe, model, gpuId, ct,
            (k, d) => { failKind = k; failDetail = d; },
            frameW <= 0 ? 320 : frameW, frameH <= 0 ? 240 : frameH).ConfigureAwait(false);
        // ② 取消闸门必须在落盘之前:取消不等于"这张卡不可用",不落盘任何结论(与超分探测逐字同口径)。
        if (ct.IsCancellationRequested)
        {
            string cancelReason = AlhPro.Core.NcnnProbeWording.NotConcludedReasonFrom(failKind, failDetail, cancelled: true);
            _sessionNotConcluded.MarkNotConcluded(key);
            LastProbeUserMessage = "";
            AppLogger.Warn($"[探测] 补帧 {model} GPU({gpuId}) {AlhPro.Core.NcnnProbeWording.NotConcluded(cancelReason)}");
            return false;
        }
        // ③ 【2026-09-29 · t60 F2】**没跑完的那一半也要拦住**:被强杀的 Hang(超时,与取消无关)、
        //    进程起不来 / 探测自身异常都不构成"这张卡不可用"。此前只拦了取消那一半 ⇒ 一次 60 秒无响应
        //    就落盘 `rife probe failed: 无响应(超时被强杀)`(TTL **1 天**)⇒ 用户一整天走 ONNX 慢路,
        //    与 t56 给超分探测定下的 E1 口径(「实测不可用」只能由"跑完并得出形态"得出)自相矛盾。
        //    判据用**同一个纯函数**(AlhPro.Core.NcnnProbeWording.IsConclusiveOutcome),不自己写 if。
        //    当次任务照旧降级:返回 false ⇒ 调用方按"没结论"走(该走 ONNX 走 ONNX,不影响这一批能不能跑)。
        if (!AlhPro.Core.NcnnProbeWording.IsConclusiveOutcome(failKind, cancelled: false))
        {
            string inconclusiveReason = AlhPro.Core.NcnnProbeWording.NotConcludedReasonFrom(failKind, failDetail, cancelled: false);
            _sessionNotConcluded.MarkNotConcluded(key);
            LastProbeUserMessage = "";     // 不许留"探测未通过"那类已定论措辞(用户可见文案里不许出现"实测不可用")
            AppLogger.Warn($"[探测] 补帧 {model} GPU({gpuId}) {AlhPro.Core.NcnnProbeWording.NotConcluded(inconclusiveReason)}");
            return false;
        }
        SaveNcnnVerdict(key, gpuId, null, ok,
            (ok ? "rife probe ok" : "rife probe failed: " + AlhPro.Core.ProbeDiagnosis.ShortName(failKind)) + $"; model={model}");
        if (ok)
        {
            LastProbeUserMessage = "";
            AppLogger.Info($"[探测] 补帧 {model} GPU({gpuId})真机探测通过 → 使用 ncnn-Vulkan 补帧");
        }
        else
        {
            LastProbeUserMessage = AlhPro.Core.ProbeDiagnosis.Describe(failKind, IsBlackwellGpu(), "RIFE");
            AppLogger.Warn($"[探测] 补帧 {model} GPU({gpuId})真机探测失败({AlhPro.Core.ProbeDiagnosis.ShortName(failKind)}"
                + (failDetail.Length > 0 ? ";" + failDetail : "") + ")→ 为稳定性改用 ONNX 补帧(结论已记住)。"
                + LastProbeUserMessage);
        }
        return ok;
    }

    /// <summary>补帧(RIFE)探测结论的缓存键:把【引擎二进制指纹】与【探测帧尺寸档】都编进 key。
    /// 【为什么要带引擎指纹】换引擎(旧的 rife-ncnn-vulkan.exe ↔ 2026 重编版)等于换了实现:
    /// 二进制文件名/体积必然不同,于是 key 不同 —— 老结论不会被套到新二进制上。
    /// 否则最坏情况正是"新引擎第一次跑就沿用旧结论、真正的探测永不发生"。
    /// 【为什么要带尺寸档】探测按生产帧尺寸做(小图能跑 ≠ 真帧能跑),所以 1080p 上测出来的结论
    /// 不能拿去给 4K 任务背书。档位由 <see cref="AlhPro.Core.NcnnVerdictKey.SizeBucket"/> 统一给出
    /// (2026-10-15 起故障带单独一档:旧的三档实现会让 5760×5760 的无效画面结论给 4K 背书,详见那边的注释)。
    /// 指纹只取【文件名 + 字节数】而不含时间戳:文件没变就不该因为"重装一次"白等一遍探测。</summary>
    private static string RifeProbeKey(string rifeExe, string model, int frameW, int frameH)
    {
        string id;
        try
        {
            var fi = new FileInfo(rifeExe);
            id = fi.Exists ? $"{fi.Name}/{fi.Length}" : Path.GetFileName(rifeExe);
        }
        catch { id = Path.GetFileName(rifeExe); }
        long area = (long)(frameW <= 0 ? 320 : frameW) * (frameH <= 0 ? 240 : frameH);
        return $"rife:{id}:{AlhPro.Core.NcnnVerdictKey.SizeBucket(area)}:{model}";
    }

    /// <summary>同步校验 TryGetNcnnVerdict 内的设备名核对（SaveNcnnVerdict 始终落盘 SafeDeviceName(gpuId)）。</summary>
    internal static bool CachedRifeRejected(string exe, string model, int gpuId, int width, int height)
        => TryGetNcnnVerdict(RifeProbeKey(exe, model, width, height), gpuId) == false;

    /// <summary>【本机实测优先】某引擎的 ncnn-Vulkan 在本机该 GPU 上是否算"风险"(=该走 ONNX)。
    /// ①有实测结论(EnsureNcnnProbeAsync / EnsureRifeNcnnProbeAsync 写入)→ 一律以实测为准:
    ///    实测可用 → false(走 ncnn),实测不可用 → true(走 ONNX);
    /// ②没测过 → 回退保守启发式(treatBlackwellAsRiskyWithoutProbe 决定 50 系算不算风险)。
    /// 【2026-09-12 收紧:只对旧引擎保留"50 系未测即判风险"】Blackwell 那个坑的根因是 **2022 版 ncnn** 的
    /// Vulkan 驱动问题;本仓库现在用的 realesrgan / rife 都是 2025/2026 ncnn 重编版(指纹含 robustness2,旧版为 0),
    /// 并且在 RTX 5060 Laptop 上**实测补帧与超分探测都通过**。再按显卡型号预判,只会让"没走探测的路径"
    /// 白白退回慢得多的 ONNX(用户感受就是"50 系上超分/补帧莫名很慢",且没有任何提示)。
    /// 所以:引擎是 2026 重编版 → 不再按型号预判(交给真机探测与缓存结论);仍是旧引擎 → 保持原保守行为不变。</summary>
    /// <summary>【F1 · 2026-09-13】把"这个引擎在这张卡上"的结论按【全部已测模型】汇总。
    /// 键现在是 engine|gpu|model,所以"能不能用"必须汇总而不是查单一键:
    /// 只要有一支模型实测不可用 → false(保守);全部已测模型都通过 → true;一支都没测过 → null(交给启发式)。
    /// 旧键(无模型段)读不到 = 未测 → 首次处理自动重测,符合"结论按模型算"的语义。</summary>
    private static int? TryParseGpuIdFromVerdictKey(string key)
    {
        int p1 = key.IndexOf('|');
        if (p1 < 0) return null;
        int p2 = key.IndexOf('|', p1 + 1);
        if (p2 <= p1 + 1) return null;
        return int.TryParse(key.AsSpan(p1 + 1, p2 - p1 - 1), out int id) ? id : null;
    }

    /// <summary>按指定 gpuId 与当前设备名过滤进程内探测结论（锁外取设备名，避免换卡后旧条目误导路由）。</summary>
    private static System.Collections.Generic.List<AlhPro.Core.NcnnModelVerdicts.Entry> NcnnVerdictEntries(int gpuId, string currentDevice)
    {
        var list = new System.Collections.Generic.List<AlhPro.Core.NcnnModelVerdicts.Entry>();
        lock (_ncnnVerdictLock)
        {
            EnsureNcnnVerdictsLoaded_NoLock();
            foreach (var kv in _ncnnVerdicts)
            {
                if (kv.Value == null) continue;
                int? keyGpu = TryParseGpuIdFromVerdictKey(kv.Key);
                if (keyGpu == gpuId && !AlhPro.Core.NcnnVerdictKey.DeviceMatches(kv.Value.Device, currentDevice))
                    continue;
                list.Add(new AlhPro.Core.NcnnModelVerdicts.Entry(kv.Key, kv.Value.Ok, kv.Value.At));
            }
        }
        return list;
    }

    /// <summary>把进程内探测结论转成 Core 判定用的条目(键/是否通过/时间戳)，并过滤与当前同编号显卡不匹配的旧记录。</summary>
    private static System.Collections.Generic.List<AlhPro.Core.NcnnModelVerdicts.Entry> NcnnVerdictEntries()
    {
        System.Collections.Generic.List<(string Key, NcnnVerdictEntry Entry)> snapshot;
        lock (_ncnnVerdictLock)
        {
            EnsureNcnnVerdictsLoaded_NoLock();
            snapshot = new System.Collections.Generic.List<(string, NcnnVerdictEntry)>(_ncnnVerdicts.Count);
            foreach (var kv in _ncnnVerdicts)
                if (kv.Value != null) snapshot.Add((kv.Key, kv.Value));
        }
        var list = new System.Collections.Generic.List<AlhPro.Core.NcnnModelVerdicts.Entry>(snapshot.Count);
        var deviceCache = new System.Collections.Generic.Dictionary<int, string>();
        foreach (var (key, entry) in snapshot)
        {
            int? keyGpu = TryParseGpuIdFromVerdictKey(key);
            if (keyGpu.HasValue)
            {
                if (!deviceCache.TryGetValue(keyGpu.Value, out string? curDev))
                {
                    curDev = SafeDeviceName(keyGpu.Value);
                    deviceCache[keyGpu.Value] = curDev;
                }
                if (!AlhPro.Core.NcnnVerdictKey.DeviceMatches(entry.Device, curDev))
                    continue;
            }
            list.Add(new AlhPro.Core.NcnnModelVerdicts.Entry(key, entry.Ok, entry.At));
        }
        return list;
    }

    public static bool? TryGetEngineVerdictSummary(string engine, int gpuId)
    {
        try
        {
            var entries = NcnnVerdictEntries(gpuId, SafeDeviceName(gpuId));
            // 【2026-09-22 口径修正】引擎级只认不带模型的那条(default 探测)。
            var engineLevel = AlhPro.Core.NcnnModelVerdicts.EngineUsable(entries, EngineId(engine), gpuId);
            if (engineLevel.HasValue) return engineLevel;
            // 现在只统计【真 ncnn 模型】的结论:伪模型(anime4k,走 libplacebo 着色器)一律不参与。
            return AlhPro.Core.NcnnModelVerdicts.ModelOnlyRisk(entries, EngineId(engine), gpuId);
        }
        catch { return null; }
    }

    /// <summary>【2026-11-05】这张卡上该引擎**是否已经有 ncnn 实测通过的结论**。
    /// 只回答"测过且通过"这一件事:没测过(false)、测出不可用(false)、引擎不适用(false)都不算通过。
    /// 用途:兼容模式(快模式)原本无条件改走 ONNX,不参考探测结果 —— 详见
    /// <see cref="AlhPro.Core.UpscaleBackendPlan.UseOnnx"/> 的 2026-11-05 修订。
    public static bool NcnnProbePassed(string engine, int gpuId)
    {
        try
        {
            // 【2026-11-16 · 全面自检】免探测快速通道的机器(纯 N 卡 + 2026 重编引擎)根本不写结论,
            // 只看缓存的话,一条**更早的模型级失败**(换引擎/换驱动之前留下的)就会把路线钉到 ONNX,
            // 于是同一份日志里同时出现「超分路线复核 → 可用(继续 ncnn)」和「ONNX 超分路线」——
            // 自检实测:1690 ms/帧 vs ncnn 的几十毫秒。判据与探测核心保持一致。
            if (gpuId >= 0 && TargetGpuIsPlainNvidia(gpuId, engine)) return true;
            return TryGetEngineVerdictSummary(engine, gpuId) == true;
        }
        catch { return false; }
    }

    // 【2026-09-24】这里曾有一个便捷入口 `NcnnProbeModel(tag)`(把"伪模型"回落成 null = 探引擎默认)。
    // 现在所有调用点都改用 <see cref="AlhPro.Core.NcnnProbePlan.For"/> —— 它能表达更准的三件事:
    // ① 走着色器的条目**根本不探测**(回落成"探默认模型"仍会白等一分钟，并可能写出一条引擎级结论);
    // ② 「现实 · 1x 修复」的 Tag 换成它真正的权重;
    // ③ 何时原样透传。留着旧入口只会让下一个人挑错的那个用,故删除(唯一的调用方已全部迁走)。

    /// <summary>该引擎+GPU 上已缓存了几支模型的结论(自检报告里说明"结论覆盖面",避免只看一句"可用"却不知测了哪支)。</summary>
    private static int CountCachedModels(string engine, int gpuId)
    {
        try
        {
            string currentDevice = SafeDeviceName(gpuId);
            int n = 0;
            lock (_ncnnVerdictLock)
            {
                EnsureNcnnVerdictsLoaded_NoLock();
                foreach (var kv in _ncnnVerdicts)
                    if (kv.Value != null
                        && AlhPro.Core.NcnnVerdictKey.BelongsTo(kv.Key, EngineId(engine), gpuId)
                        && AlhPro.Core.NcnnVerdictKey.DeviceMatches(kv.Value.Device, currentDevice))
                        n++;
            }
            return n;
        }
        catch { return 0; }
    }

    /// <summary>引擎自带的 ncnn 权重是否齐全(&lt;引擎目录&gt;/models*/ 下至少有一对 .param/.bin)。
    /// 【为什么需要它 · 2026-09-18 用户反馈"不要写什么超分模型缺失,根本就没有缺失"】
    /// 过去判定"这个功能能不能用"是按 **ONNX 模型**算的,而 ONNX 只是 DirectML 备选路径、**不随包发布**
    /// (N 卡上真正干活的是 ncnn 引擎 + 它自带的权重)。于是正常环境(有 ncnn、没装 ONNX)被自检报成
    /// "超分模型 ONNX: 缺失"、功能被判"不可用",连"设备重新检测"的自检也一起显示失败 ✗。
    /// 真正必需的是:引擎 exe + 它自己 models 目录里的权重 —— 这里就是查后者。</summary>
    public static bool HasNcnnWeights(string? exePath)
    {
        try
        {
            if (string.IsNullOrEmpty(exePath)) return false;
            string? dir = System.IO.Path.GetDirectoryName(exePath);
            if (dir == null || !System.IO.Directory.Exists(dir)) return false;
            int paramCount = 0, binCount = 0;
            foreach (var sub in System.IO.Directory.EnumerateDirectories(dir, "models*"))
            {
                try
                {
                    paramCount += System.IO.Directory.EnumerateFiles(sub, "*.param", System.IO.SearchOption.AllDirectories).Take(64).Count();
                    binCount += System.IO.Directory.EnumerateFiles(sub, "*.bin", System.IO.SearchOption.AllDirectories).Take(64).Count();
                }
                catch { }
            }
            return paramCount > 0 && binCount > 0;
        }
        catch { return false; }
    }

    /// <summary>【给界面用】这次 EnsureNcnnProbeAsync 到底会不会**真的做实测**(会不会让用户干等)。
    /// 判据与探测内部**逐字一致**(见 EnsureNcnnProbeAsync 开头):①纯 NVIDIA 非 Blackwell → 快速通道,秒回;
    /// ②已有缓存结论 → 沿用,不重测;其余才真跑。
    /// 【为什么要有它】用户反馈"正在检测 Real-ESRGAN 显卡兼容性(首次约 15~60 秒)"这句提示很烦 ——
    /// 查下来这句话原来是**无条件**打的,而绝大多数卡(纯 NVIDIA 非 50 系)根本不实测、秒回,提示是虚的。
    /// 现在界面只在"真的会跑"时才提示,该提示的卡(50 系/AMD/无独显)一个不少。</summary>
    public static bool NcnnProbeWillRun(string engine, int gpuId, string? model = null)
    {
        try
        {
            if (gpuId < 0) return false;
            if (TargetGpuIsPlainNvidia(gpuId, engine)) return false;               // 快速通道:不探测,直接判可用
            if (TryGetNcnnVerdict(engine, gpuId, model).HasValue) return false;    // 已有结论:沿用缓存
            return true;
        }
        catch { return true; }   // 拿不准就当"会跑":宁可多提示一次,也不能让用户对着没提示的界面干等
    }

    /// <summary>【给界面用】补帧(RIFE)这次会不会真的做实测。
    /// 【为什么不能复用上面的判据】RIFE 探测**没有**快速通道,只认缓存(见 EnsureRifeNcnnProbeAsync)——
    /// 用"风险启发式"判会得到 false(2026 重编版不按型号预判),于是把"真会等 10 秒"的提示藏掉,更糟。
    /// 所以这里按探测自己的口径:该(模型+帧尺寸)已有结论就不用提示,没有就会真跑。</summary>
    public static bool RifeProbeWillRun(string rifeExe, string model, int gpuId, int frameW, int frameH)
    {
        try
        {
            if (gpuId < 0 || string.IsNullOrEmpty(rifeExe)) return false;
            return !TryGetNcnnVerdict(RifeProbeKey(rifeExe, model, frameW, frameH), gpuId).HasValue;
        }
        catch { return true; }
    }
    public static bool NcnnGpuRisky(string engine, int gpuId, bool treatBlackwellAsRiskyWithoutProbe = true)
    {
        try
        {
            // 【2026-11-16 · 全面自检】免探测快速通道(纯 N 卡 + 2026 重编引擎)的机器从不需要探测,
            // 缓存里那些更早的「模型级不可用」根本不是在说这一份引擎 —— 拿它当判据会出现
            // 「超分路线复核 → 可用(继续 ncnn)」和「ONNX 超分路线」同一份日志里并存(自检实证,1066 ms/帧)。
            // 运行期兜底仍在:真出无效画面/全黑时那台设备会被当场判不可用并降级。
            if (gpuId >= 0 && TargetGpuIsPlainNvidia(gpuId, engine)) return false;
            // F1:结论现在按 engine|gpu|model 存,这里问的是"这个引擎在这张卡上能不能用" ——
            // 故按该引擎+GPU 的【全部已测模型】汇总:只要有一支实测不可用就按风险算(保守),
            // 全部已测模型都通过才算可用;一支都没测过 → 走下面的启发式(与原来完全一致)。
            var v = TryGetEngineVerdictSummary(engine, gpuId);
            if (v.HasValue) return !v.Value;
        }
        catch { }
        // 2026 重编版引擎:不再按"50 系"预判(见上面注释);旧引擎保持原保守行为
        return OldNcnnGpuRiskyHeuristic(treatBlackwellAsRiskyWithoutProbe && !EngineIsRebuilt2026(engine));
    }

    /// <summary>该引擎是不是本仓库用 2025/2026 ncnn 源码重编的那一份(文件名带 2026)。
    /// 依据:`ENGINE_REALESRGAN_REBUILD.md` 与 `RIFE_ENGINE_AUDIT.md` —— 重编版静态指纹含
    /// `VK_EXT_robustness2`/`VK_KHR_cooperative_matrix`(旧版为 0),这是"50 系 Blackwall 毒点已消失"的可核对标志。
    /// 只用来决定"要不要按显卡型号预判风险",不参与任何用户可见文案。</summary>
    private static bool EngineIsRebuilt2026(string engine)
    {
        try
        {
            string? exe = engine switch
            {
                "realesrgan" => FindRealEsrgan2026(),
                AlhPro.Core.RealCugan.EngineName => FindRealCugan2026(),
                "rife" => VideoService.RifePath,
                _ => null,   // waifu2x 上游 20250915 版走它自己的参数(默认就不按 Blackwell 预判)
            };
            return exe != null && Path.GetFileName(exe).Contains("2026", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    // 【F2 · 2026-09-13】这里原来有个 HasNonNvidiaGpu()(判"整机有没有 A/I 卡"),
    // 它已经被 TargetGpuIsPlainNvidia(gpuId)(按【要用的那张卡】判定)取代,自检确认零调用者 → 删除。
    // 留着它的风险不是体积,而是以后有人又把它当判据用:混显笔记本会因此永远走不了免探测快速通道。

    /// <summary>ncnn 引擎的 -g 编号 → DirectML 设备号。
    /// 双卡机(AMD 核显 + NVIDIA 独显 / Intel 核显 + 独显等)上,Vulkan 引擎枚举顺序与 DirectML(DXGI)
    /// 枚举顺序【可能不同】——直接拿 ncnn 编号喂 DirectML 会跑错卡。
    /// 【修复】按 DXGI 真枚举(名匹配)得到正确 DirectML 设备号,且只认【硬件适配器】(剔除软件适配器);
    /// 引擎表为空 / 编号不在表里 / 匹配不到都返回 -1(明确日志),绝不静默透传编号、绝不回退注册表序。
    /// 唯一例外:DXGI 侧看不到任何硬件适配器(=该路径不可用)且引擎表恰好只有 1 张卡时,按旧行为原样透传,避免视频侧硬失败。
    /// 【2026-10-02 事故】旧实现在"Devices 为空"时把设置里存的旧编号原样喂给 DirectML → 落到软件适配器
    /// (Microsoft Basic Render Driver)上建会话失败 → 程序判"DirectML 不可用" → 整机退 CPU。</summary>
    public static int ToDmlDevice(int engineGpu)
    {
        try
        {
            if (engineGpu < 0) return engineGpu;
            var devs = VulkanCheck.Devices;
            // 【2026-10-02 事故修复①】表为空 = 无法验证身份,绝不能猜。
            // 旧代码这里写的是 `if (devs.Count <= 1) return engineGpu;`(注释"单卡:无歧义"),而 Count==0
            // (引擎尚未枚举完 / 缓存命中时 Devices 本就是空表)也走这一路 —— 于是设置里存的旧编号(真机=1)
            // 被原样当成 DirectML 设备号 #1 = Microsoft Basic Render Driver(软件适配器),建会话必然失败
            // (OnnxRuntimeException,内部 C0262002「指定的显示适配器无效」)→ 直接判「DirectML 不可用」
            // → 整机退 CPU(≈8 秒/帧),而 DXGI#0 那张真正能用的硬件卡一次都没被试过。
            if (devs.Count == 0)
            {
                AppLogger.Warn($"⚠ 设备映射:引擎设备表为空(尚未枚举出任何 Vulkan 设备),编号 {engineGpu} 无法验证身份 → 返回 -1(不猜、不透传)。"
                    + "DirectML 侧会改用【DXGI 硬件适配器】兜底;若反复出现请把本行发作者。");
                return -1;
            }
            var want = devs.FirstOrDefault(d => d.Id == engineGpu);
            // 【2026-10-02 事故修复②】设置里的陈旧编号不在引擎表里时,以前【原样透传】——同样会落到软件适配器。现在返回 -1。
            if (string.IsNullOrWhiteSpace(want.Name))
            {
                AppLogger.Warn($"⚠ 设备映射:引擎设备表里没有编号 {engineGpu} → 返回 -1(不原样透传)。"
                    + $"可用引擎设备={string.Join(",", devs.Select(d => d.Id + ":" + d.Name))}");
                return -1;
            }
            // 【① 前置】DXGI 真枚举 + 其中的【硬件】适配器(在下面 inner try 里赋值;抛异常/枚举为空都会留空表 ——
            // 正好供 ①d 兜底判断"DXGI 侧到底看不看得见硬件卡")
            var dxAdapters = new System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo>();
            var hwAdapters = new System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo>();
            // ① DXGI 真枚举:名匹配 → DirectML 设备号(顺序=DXGI,与注册表可能不同)
            // 【2026-10-02 事故修复③】只在【硬件适配器】里匹配:软件适配器(Microsoft Basic Render Driver)
            // 也会出现在 DXGI 表里,但拿它建 DirectML 会话 100% 失败,永不作为映射结果。
            try
            {
                dxAdapters = TryEnumerateDxgiAdapters();
                hwAdapters = AlhPro.Core.DmlDeviceRouting.HardwareOnly(dxAdapters);
                foreach (var a in hwAdapters)
                    if (AlhPro.Core.GpuVisibility.Same(a.Name, want.Name)) return a.Index;
                // ①b 单卡 1:1 推断:引擎只有一张卡、DXGI 也只有一张硬件卡 → 必然是同一张(软件适配器不算)
                if (devs.Count == 1 && hwAdapters.Count == 1)
                {
                    AppLogger.Info($"设备映射:引擎 {engineGpu}({want.Name}) 名字未命中 DXGI 表,但引擎与 DXGI 都只有这一张硬件卡 → DXGI#{hwAdapters[0].Index}({hwAdapters[0].Name})");
                    return hwAdapters[0].Index;
                }
                // ①c 名字没命中 → 用【显存】可靠识别独显(独显 GB 级,核显只有几十~几百 MB):完全不依赖名字,
                //     这样"选独显"时即使名字格式有差异也一定落到真独显。这是"锁定用独显"的最后一道可靠保险。
                // 【已移除】原 ①b「Windows 官方 GPU 偏好(EnumAdapterByGpuPreference)」:
                //   本项目手写的 IDXGIFactory6 声明漏了 IDXGIObject::GetPrivateData,槽位整体前移一位,
                //   实测按该签名调用会跨签名 UB —— 在委托探针里直接 AccessViolation 终止进程(不可 catch)。
                //   槽位修好后 ① 名字匹配已真正生效,该兜底收益远小于进程退出风险,故整段删除。
                if (hwAdapters.Count > 0 && !AlhPro.Core.GpuName.IsIntegrated(want.Name))
                {
                    var biggest = hwAdapters.OrderByDescending(a => a.DedicatedVramBytes).First();
                    if (biggest.DedicatedVramBytes > AlhPro.Core.DmlDeviceRouting.OneGiB)   // >1GB = 独显级(核显 DedicatedVideoMemory 通常只有几十~几百 MB)
                    {
                        AppLogger.Info($"设备映射:引擎 {engineGpu}({want.Name}) 名字未命中 DXGI 表,已按【显存最大】定位独显 → DXGI#{biggest.Index}({biggest.Name},{biggest.DedicatedVramBytes / 1073741824.0:0.#}GB)");
                        return biggest.Index;
                    }
                }
            }
            catch { }
            // 【①d 保守兜底:消除本次修复带来的一个回归】
            // DXGI 侧【看不到任何硬件适配器】(枚举整体失败,或只看到 Microsoft Basic Render Driver 这类软件适配器)、
            // 且引擎表恰好只有这一张卡时,编号本来就没有歧义,退回旧行为【原样透传】。不这样做的话:视频侧
            // (EsrganOnnxService.DmlForEngineDevice → UpscaleDirAsync)拿到 -1 会直接抛 "无法把 GPU 编号 N 映射到
            // 可用的 DirectML 设备" = 硬失败(连 CPU 都不跑),而修复前 `devs.Count <= 1` 时这里是能出图的。
            // 只在【DXGI 侧无硬件卡可用】时走,不影响"DXGI 有硬件卡但匹配不到"(那种情况仍按 ③ 返回 -1)。
            // 注:这里的 engineGpu 是引擎编号,上述等价性成立的前提是本分支只有"引擎也只看到 1 张卡"。
            if (hwAdapters.Count == 0 && devs.Count == 1)
            {
                AppLogger.Warn($"⚠ 设备映射:DXGI 侧没有可见的硬件适配器(该路径整体不可用,LastDxgiError={(string.IsNullOrEmpty(LastDxgiError) ? "无" : LastDxgiError)})"
                    + $",但引擎表恰好只有 1 张卡 {engineGpu}({want.Name}) → 无歧义,按旧行为透传为 DirectML#{engineGpu}(兼容兜底,若随后仍建会话失败请把本行发作者)。");
                return engineGpu;
            }
            // ② 【已删除:回退注册表序】旧代码在 DXGI 不可用时按【注册表序号】返回 —— 但注册表编号不是 DirectML 设备号,
            // 双卡机上正好把独显指到核显/软件适配器上(10-02 事故的另一种形态)。现在宁可返回 -1 落 CPU 并留痕。
            // ③ 匹配不到:返回 -1(按 CPU 处理)。为避免"选独显却静默跑核显",这里只能这么保守;
            // 【2026-09-23 用户要求「视频不落 CPU」后的下游差异】视频侧(ONNX 超分/补帧)拿到 -1 会直接抛出
            // "无法把 GPU 编号映射到可用的 DirectML 设备(不降级到慢速 CPU)",而抠图/图片侧允许改用 CPU。
            AppLogger.Warn($"⚠ 设备映射:引擎编号 {engineGpu} 未匹配到同名 DirectML 硬件设备 → 返回 -1(按 CPU 处理)。"
                + "若随后出现「无法映射到可用的 DirectML 设备」的提示错误,请把本行连同设备表一起发给作者。"
                + $"可用引擎设备={string.Join(",", devs.Select(d => d.Id + ":" + d.Name))}"
                + $" DXGI错误={(string.IsNullOrEmpty(LastDxgiError) ? "无" : LastDxgiError)}");
            return -1;
        }
        // 【2026-10-02 事故修复④】异常时也不再原样透传编号(旧代码 catch { return engineGpu; } 会把未知编号喂给 DirectML)
        catch (Exception ex)
        {
            try { AppLogger.Warn($"⚠ 设备映射:ToDmlDevice({engineGpu}) 异常({ex.GetType().Name}) → 返回 -1"); } catch { }
            return -1;
        }
    }

    /// <summary>DXGI 枚举出来的【硬件】适配器(已剔除软件适配器:Microsoft Basic Render Driver)。
    /// DirectML 设备号只能来自这里 —— 软件适配器建不出 DirectML 会话(真机 C0262002「指定的显示适配器无效」)。</summary>
    public static System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo> HardwareDxgiAdapters()
    {
        try { return AlhPro.Core.DmlDeviceRouting.HardwareOnly(TryEnumerateDxgiAdapters()); }
        catch { return new System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo>(); }
    }

    /// <summary>设置里选的卡 / 引擎表里都没有可用独显时,从 DXGI 硬件适配器里挑一个能用的 DirectML 设备
    /// (优先显存最大的独显级卡,其次任一硬件卡含核显,并明确留痕"这是降级")。返回 -1 = 一张硬件卡都没有。
    /// 【2026-10-02 事故修复⑤】这条路径的存在意义:独显被禁用/未枚举时,不该整机退 CPU —— 旁边还有能用的硬件卡。</summary>
    public static int PickFallbackDmlDevice(out string why)
    {
        try
        {
            var pick = AlhPro.Core.DmlDeviceRouting.PickFallback(TryEnumerateDxgiAdapters());
            why = pick.Reason;
            if (pick.Index >= 0 && pick.Degraded)
                AppLogger.Warn("⚠ DirectML 设备兜底:" + pick.Reason + "(非首选设备,速度可能慢于独显)");
            return pick.Index;
        }
        catch (Exception ex)
        {
            why = "DXGI 兜底枚举异常:" + ex.GetType().Name;
            return -1;
        }
    }

    /// <summary>把"设置里存的计算设备编号"解析成本次要传给引擎的 -g 编号(唯一权威入口,尊重用户选择)。
    /// 规则(比"强制锁定独显"更尊重用户,满足"选独显跑独显、选核显跑核显、默认独显"):
    ///   ① settingsIndex &lt; 0 → 用户主动选 CPU,原样 -1(尊重);
    ///   ② 编号在设备表 → 原样返回它的引擎 -g 编号【不管核显/独显】——用户选核显就核显;
    ///   ③ 编号不在表 / 表为空 → 返回推荐的独显编号(GetRecommendedEngineId / 表内独显 / 兜底),避免无效编号崩。
    /// 默认"选独显"由设备下拉默认选中推荐项(即最佳独显)实现,这里不做强制纠正。
    /// </summary>
    public static int ResolveEngineGpu(int settingsIndex)
    {
        // 【H1 · 2026-09-13 自检修:真正接上已单测的判定】
        // 此前这里自己写了一套解析,而 AlhPro.Core.DeviceRouting.ResolveEngineDevice(有单测)【生产代码零调用】——
        // v1.3.4 公告宣称的"设备判定统一到 DeviceRouting"实际没生效(公告与实现不符)。
        // 现在这里只做"取设备表 + 留痕",判定全部交给那份纯函数:
        //   ① settingsIndex < 0 → 用户主动选 CPU,原样尊重;
        //   ② 编号在表里 → 原样返回;但若它恰好是【核显】且表里另有独显(陈旧注册表索引撞号的典型症状)
        //      → 换成最佳独显并留痕日志 ← 这正是"选独显却跑核显"的根治点,旧代码这里不会纠正;
        //   ③ 编号不在表里 → 换表内设备(绝不落 CPU;转译层设备照传会输出无效画面,必须先换);
        //   ④ 表为空(未枚举)→ 返回 -1(2026-10-02 起不再按"注册表适配器数量"兜底:那个数量会把陈旧编号判成合法引擎编号)。
        try
        {
            var list = new System.Collections.Generic.List<(int Id, string Name)>();
            var devs = VulkanCheck.Devices;
            if (devs == null || devs.Count == 0)
            {
                // 【2026-10-02 事故修复】表空可能是"缓存命中、本进程还没枚举过"(见 VulkanCheck.LoadOrRun
                // 命中缓存时只回填 GpuAvailable/Report,Devices 保持为空)。这里当场踢一次补枚举:
                // 本方法是 UI 属性 getter 的调用路径,不能在这里长时间阻塞(超时 0 = 只踢不等),
                // 真正会等它的是 DML 探测侧(EsrganOnnxService.ResolveProbeDmlDevice 会 EnsureEnumerated(1500))。
                try { VulkanCheck.EnsureEnumerated(0); } catch { }
                devs = VulkanCheck.Devices;
            }
            if (devs != null)
                foreach (var d in devs) list.Add((d.Id, d.Name ?? ""));
            // 【2026-10-02 事故修复】第三个参数以前传 GpuInfo.EngineDeviceCount —— 而它在"引擎一张卡都没枚举到"时
            // 会回退成【注册表适配器数量】(真机=2),于是设置里存的陈旧编号 1 被判成"合法引擎编号"原样透传
            // → 最终落到 DirectML #1 = 软件适配器。注册表编号不是引擎编号,表为空就是"未知":只许传表自身的数量。
            var (id, remapped) = AlhPro.Core.DeviceRouting.ResolveEngineDevice(
                settingsIndex, list, list.Count);
            if (remapped && settingsIndex != id)
                AppLogger.Info($"[设备] 设置里的计算设备 #{settingsIndex} 不是可用设备/或撞号到核显 → 已改用 #{id}"
                    + $"({SafeDeviceName(id)});判定见 AlhPro.Core.DeviceRouting(有单测)");
            return id;
        }
        // 兜底:不再按"注册表数量"猜编号(那正是 10-02 把软件适配器当目标卡的源头)
        catch (Exception ex)
        {
            try { AppLogger.Warn($"⚠ 设备映射:ResolveEngineGpu({settingsIndex}) 异常({ex.GetType().Name}) → 返回 -1"); } catch { }
            return -1;
        }
    }

    /// <summary>把"请求的计算设备编号"解析成应实际使用的 DirectML 设备号——经 ResolveEngineGpu(尊重用户)
    /// 得到引擎 -g 编号,再 ToDmlDevice 按名字匹配映射到 DirectML 设备。</summary>
    public static int ResolveDmlDevice(int requestedGpu)
    {
        int engineGpu = ResolveEngineGpu(requestedGpu);
        return ToDmlDevice(engineGpu);
    }

    /// <summary>诊断用:一次性打印"DXGI 枚举序(=DirectML 设备号) + 每个引擎编号→DirectML号 的映射"。
    /// 排查"选独显实际跑核显"的关键数据——注册表序、引擎序、DXGI(DirectML)序是三套可能互不相同的编号,
    /// 只有并排才能一眼看出 ToDmlDevice 映射对不对(此前进诊断包的只有"注册表 vs 引擎",缺 DXGI 这一环)。</summary>
    public static string DescribeDmlMapping()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var dx = TryEnumerateDxgiAdapters();
            sb.Append("DXGI(DirectML)枚举[");
            for (int i = 0; i < dx.Count; i++)
            {
                if (i > 0) sb.Append(" | ");
                sb.Append($"#{dx[i].Index} {dx[i].Name}");
                if (dx[i].Software) sb.Append("(软件适配器,已排除)");
            }
            if (dx.Count == 0) sb.Append("(枚举失败)");
            sb.Append("] 引擎→DML 映射[");
            var devs = VulkanCheck.Devices;
            for (int i = 0; i < devs.Count; i++)
            {
                if (i > 0) sb.Append(" | ");
                int dm = ToDmlDevice(devs[i].Id);
                string dmName;
                if (dm < 0) dmName = "(未匹配→走CPU)";
                else
                {
                    dmName = "(?";
                    try { foreach (var a in dx) if (a.Index == dm) { dmName = a.Name; break; } } catch { }
                    dmName = $"({dmName})";
                }
                sb.Append($"引擎#{devs[i].Id}[{devs[i].Name}]→DML#{dm}{dmName}");
            }
            if (devs.Count == 0) sb.Append("(引擎未枚举)");
            sb.Append("] DML探测首可用=#").Append(EsrganOnnxService.DmlFallbackOk);
            // 【第 1/2 项】把"探测是否已完成 + 失败的真实原因"直接写进诊断行:
            // DmlFallbackOk=-1 有两种含义(还没探 / 探完确认不可用),下游与诊断包都必须能区分;
            // 失败原因带 HRESULT(十六进制)/异常类型/Message/InnerException,一眼定性是显存不足(0x8007000E)、
            // 设备摘除(0x887A0005/6)还是 provider 注册失败 —— 不必再去日志里翻上下文。
            if (!EsrganOnnxService.DmlProbeCompleted) sb.Append("(探测未完成/未做)");
            else if (EsrganOnnxService.DmlFallbackOk < 0)
                sb.Append("(探测已完成:DirectML 不可用;原因=").Append(EsrganOnnxService.DmlUnavailableReason).Append(')');
            else
                sb.Append("(探测已完成:可用;本次只探映射目标设备,不遍历 0..3)");
            if (!string.IsNullOrEmpty(LastDxgiError)) sb.Append(" DXGI失败原因=").Append(LastDxgiError);
        }
        catch (Exception ex) { sb.Append("(诊断失败:").Append(ex.Message).Append(')'); }
        return sb.ToString();
    }

    // ===== DXGI 真枚举:显卡名 → DXGI/DirectML 设备号(替代按注册表顺序猜,双卡机上注册表序≠DXGI 序会选错卡) =====
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValArray, SizeConst = 128, ArraySubType = System.Runtime.InteropServices.UnmanagedType.U2)]
        public char[] Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public long DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }
    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("29038f61-3839-4626-91fd-086879011a05"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // 【声明顺序 = vtable 顺序,一个都不能少、不能换位】槽位见下方 Slot* 常量。
        // IDXGIObject(3..6)
        [System.Runtime.InteropServices.PreserveSig] int SetPrivateData(System.Guid Name, uint DataSize, System.IntPtr data);
        [System.Runtime.InteropServices.PreserveSig] int SetPrivateDataInterface(System.Guid Name, System.IntPtr data);
        [System.Runtime.InteropServices.PreserveSig] int GetPrivateData(System.Guid Name, ref uint DataSize, System.IntPtr data);
        [System.Runtime.InteropServices.PreserveSig] int GetParent(ref System.Guid riid, out System.IntPtr ppParent);
        // IDXGIAdapter(7..9):EnumOutputs → GetDesc → CheckInterfaceSupport
        [System.Runtime.InteropServices.PreserveSig] int EnumOutputs(uint Output, out System.IntPtr ppOutput);
        [System.Runtime.InteropServices.PreserveSig] int GetDesc(out DXGI_ADAPTER_DESC1 pDesc);
        [System.Runtime.InteropServices.PreserveSig] int CheckInterfaceSupport(ref System.Guid riid, out long pUMDVersion);
        // IDXGIAdapter1(10)
        [System.Runtime.InteropServices.PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }
    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("770aae78-f26f-4dba-a829-253c83d1b387"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [System.Runtime.InteropServices.PreserveSig] int SetPrivateData(System.Guid Name, uint DataSize, System.IntPtr data);
        [System.Runtime.InteropServices.PreserveSig] int SetPrivateDataInterface(System.Guid Name, System.IntPtr data);
        [System.Runtime.InteropServices.PreserveSig] int GetPrivateData(System.Guid Name, ref uint DataSize, System.IntPtr data);
        [System.Runtime.InteropServices.PreserveSig] int GetParent(ref System.Guid riid, out System.IntPtr ppParent);
        // IDXGIFactory(7..11):EnumAdapters → MakeWindowAssociation → GetWindowAssociation
        //                       → CreateSwapChain → CreateSoftwareAdapter
        // 【这三个占位缺一不可】原先只声明了前两个,直接导致 EnumAdapters1 落到 CreateSwapChain 的槽位上。
        [System.Runtime.InteropServices.PreserveSig] int EnumAdapters(uint Adapter, out System.IntPtr ppAdapter);
        [System.Runtime.InteropServices.PreserveSig] int MakeWindowAssociation(System.IntPtr hwnd, uint flags);
        [System.Runtime.InteropServices.PreserveSig] int GetWindowAssociation(out System.IntPtr phwnd);
        [System.Runtime.InteropServices.PreserveSig] int CreateSwapChain(System.IntPtr pDevice, System.IntPtr pDesc, out System.IntPtr ppSwapChain);
        [System.Runtime.InteropServices.PreserveSig] int CreateSoftwareAdapter(System.IntPtr Module, out System.IntPtr ppAdapter);
        // IDXGIFactory1(12..13)
        [System.Runtime.InteropServices.PreserveSig] int EnumAdapters1(uint Adapter, out IDXGIAdapter1 ppAdapter);
        [System.Runtime.InteropServices.PreserveSig] int IsCurrent();
    }
    [System.Runtime.InteropServices.DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref System.Guid riid, out System.IntPtr ppFactory);

    // ===== DXGI 真枚举:vtable 手动调用(不依赖 built-in COM interop)=====
    // 【为什么必须这么做】原实现用 Marshal.GetObjectForIUnknown + COM 接口强转,而 .NET 5+ 的 built-in
    // COM interop 默认**关闭**(csproj 未开 BuiltInComInteropSupport)→ 该调用抛异常,又被 catch{} 静默吞掉
    // → TryEnumerateDxgiAdapters 永远返回空 → ToDmlDevice 的"DXGI 名匹配"整条失效,只能回退到【注册表序】名匹配。
    // 而双卡机上注册表序(实测 [#0 AMD][#1 NVIDIA])与 DirectML 设备号序相反 → 引擎编号 0(NVIDIA) 被映射到
    // DirectML 的核显号 → 表现为"选独显却跑核显"。改用手动读 vtable 调 COM 方法,彻底摆脱该开关依赖。
    private delegate int DxgiEnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);
    private delegate int DxgiGetDesc1Fn(IntPtr self, out DXGI_ADAPTER_DESC1 desc);
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
    private delegate uint DxgiReleaseFn(IntPtr self);

    /// <summary>从 COM 对象的 vtable 取第 slot 个方法指针。</summary>
    private static IntPtr VtblSlot(IntPtr comObj, int slot)
    {
        var vtbl = System.Runtime.InteropServices.Marshal.ReadIntPtr(comObj);
        return System.Runtime.InteropServices.Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
    }

    // vtable 槽位(继承链累计)。【这张表曾经算错两位,导致 DXGI 枚举从未成功过一次,务必按下面核对】
    //   IUnknown:    QueryInterface=0  AddRef=1  Release=2
    //   IDXGIObject: +SetPrivateData=3 SetPrivateDataInterface=4 【GetPrivateData=5】GetParent=6
    //                ↑ 老注释漏了 GetPrivateData,使 GetParent 之后全部前移一位
    //   IDXGIFactory:  +EnumAdapters=7 MakeWindowAssociation=8 GetWindowAssociation=9
    //                  CreateSwapChain=10 CreateSoftwareAdapter=11
    //   IDXGIFactory1: +EnumAdapters1=12 IsCurrent=13
    //   IDXGIAdapter:  (继承 IDXGIObject) +EnumOutputs=7 GetDesc=8 CheckInterfaceSupport=9
    //   IDXGIAdapter1: +GetDesc1=10
    // 【实测证明 2026-09-10】在本机用独立探针直接调槽位验证:
    //   factory slot 11 → hr=0x887A0001(那其实是 CreateSoftwareAdapter(module=0) 的提示错误),slot 12 → hr=0,返回真实显卡名
    //   adapter slot 9  → hr=0x887A0004(CheckInterfaceSupport),slot 10 → hr=0,返回 'NVIDIA GeForce RTX 4060 Laptop GPU'
    private const int SlotEnumAdapters1 = 12;
    private const int SlotGetDesc1 = 10;
    private const int SlotRelease = 2;

    /// <summary>DXGI_ADAPTER_FLAG_SOFTWARE:软件适配器(Microsoft Basic Render Driver / WARP),
    /// 无独立显存,建 DirectML 会话必失败 —— 必须从 DirectML 设备选型里剔除。</summary>
    private const uint DxgiAdapterFlagSoftware = 2;

    /// <summary>枚举 DXGI 适配器(顺序 = DirectML 设备号)。返回 (索引, 名字, LUID)。失败/无卡返回空;
    /// 失败原因写入 lastDxgiError 供诊断包定位(不再静默吞掉)。</summary>
    public static string LastDxgiError { get; private set; } = "";

    private static System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo> TryEnumerateDxgiAdapters()
    {
        var list = new System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo>();
        LastDxgiError = "";
        // ① 首选 COM interop(csproj 已开 BuiltInComInteropSupport=true):DXGI 真枚举,索引 = DirectML 设备号
        try
        {
            var viaCom = TryEnumerateDxgiAdaptersCom();
            if (viaCom.Count > 0) return viaCom;
        }
        catch (Exception ex) { LastDxgiError = "COM方式:" + ex.GetType().Name + "(" + ex.Message.Split('\n')[0] + ")"; }
        // ② 兜底:vtable 手动调用(不依赖 COM interop 开关)
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            var riid = new System.Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
            int hr = CreateDXGIFactory1(ref riid, out factoryPtr);
            if (hr != 0 || factoryPtr == IntPtr.Zero)
            {
                LastDxgiError = $"CreateDXGIFactory1 hr=0x{hr:X8}";
                return list;
            }
            var enumAdapters1 = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiEnumAdapters1Fn>(VtblSlot(factoryPtr, SlotEnumAdapters1));
            var releaseFactory = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiReleaseFn>(VtblSlot(factoryPtr, SlotRelease));
            for (uint i = 0; ; i++)
            {
                if (enumAdapters1(factoryPtr, i, out var adapterPtr) != 0 || adapterPtr == IntPtr.Zero) break;
                try
                {
                    var getDesc1 = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiGetDesc1Fn>(VtblSlot(adapterPtr, SlotGetDesc1));
                    if (getDesc1(adapterPtr, out var desc) == 0)
                    {
                        var name = desc.Description != null ? new string(desc.Description).TrimEnd('\0', ' ') : "";
                        // 【2026-10-02 事故修复】软件适配器(Microsoft Basic Render Driver)也进表,但打上标记 ——
                        // 下游(DirectML 设备选型)必须把它排除:拿它建 DirectML 会话 100% 失败。
                        if (name.Length > 0) list.Add(new AlhPro.Core.DxgiAdapterInfo((int)i, name, desc.DedicatedVideoMemory, (desc.Flags & DxgiAdapterFlagSoftware) != 0));
                    }
                }
                finally
                {
                    try { System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiReleaseFn>(VtblSlot(adapterPtr, SlotRelease))(adapterPtr); } catch { }
                }
            }
            releaseFactory(factoryPtr);
        }
        catch (Exception ex)
        {
            LastDxgiError = (LastDxgiError.Length > 0 ? LastDxgiError + " | " : "") + "vtable:" + ex.GetType().Name + ": " + ex.Message.Split('\n')[0];
        }
        // 【诊断加固】"调用失败"与"调用成功但返回 0 张卡"必须区分开:
        // 原实现两种情况都只是得到一张空表,于是槽位写错(2026-09-10 已证实曾错两位)时
        // 表现为"DXGI 名字匹配总是失效"而毫无提示,只能一路静默回退注册表序。
        if (list.Count == 0)
        {
            if (LastDxgiError.Length == 0) LastDxgiError = "DXGI 调用成功但返回 0 张适配器";
            if (System.Threading.Interlocked.CompareExchange(ref _dxgiEmptyWarned, 1, 0) == 0)
                AppLogger.Warn($"⚠ DXGI 枚举未拿到任何适配器({LastDxgiError})——设备映射将【不再按注册表序猜编号】,"
                    + "一律返回 -1 落 CPU/DirectML 兜底留痕;请把本行连同 'GPU→DirectML 映射对照' 一起发作者。");
        }
        return list;
    }

    /// <summary>「DXGI 枚举为空」只提示一次(该方法在每次建会话时都会被调到,不能刷屏)。</summary>
    private static int _dxgiEmptyWarned;

    /// <summary>COM interop 方式的 DXGI 枚举(需 csproj BuiltInComInteropSupport=true)。
    /// 这是官方支持的路径;vtable 方式作为不依赖该开关的兜底。</summary>
    private static System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo> TryEnumerateDxgiAdaptersCom()
    {
        var list = new System.Collections.Generic.List<AlhPro.Core.DxgiAdapterInfo>();
        var riid = new System.Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
        if (CreateDXGIFactory1(ref riid, out var factoryPtr) != 0 || factoryPtr == IntPtr.Zero) return list;
        var factory = (IDXGIFactory1)System.Runtime.InteropServices.Marshal.GetObjectForIUnknown(factoryPtr);
        try
        {
            for (uint i = 0; ; i++)
            {
                if (factory.EnumAdapters1(i, out var adapter) != 0 || adapter == null) break;
                try
                {
                    if (adapter.GetDesc1(out var desc) == 0)
                    {
                        var name = desc.Description != null ? new string(desc.Description).TrimEnd('\0', ' ') : "";
                        // 【2026-10-02 事故修复】软件适配器(Microsoft Basic Render Driver)也进表,但打上标记 ——
                        // 下游(DirectML 设备选型)必须把它排除:拿它建 DirectML 会话 100% 失败。
                        if (name.Length > 0) list.Add(new AlhPro.Core.DxgiAdapterInfo((int)i, name, desc.DedicatedVideoMemory, (desc.Flags & DxgiAdapterFlagSoftware) != 0));
                    }
                }
                finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(adapter); }
            }
        }
        finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(factory); }
        return list;
    }

    /// <summary>DXGI 实测的独显显存总量(GB):所有非软件适配器中 DedicatedVideoMemory 的最大值。
    /// 这是唯一跨厂商(NVIDIA/AMD/Intel)可靠的显存真值来源,用于 nvidia-smi 不可用时探测。
    /// 只有独显级(&gt;1GB)才返回:核显的 DedicatedVideoMemory 通常只有几十~几百 MB(其余走共享内存),
    /// 返回 null 让上层改用注册表 qwMemorySize —— 注册表对核显报告的是共享内存配额,那才是核显真正可用的预算。
    /// 失败/无独显返回 null。</summary>
    public static double? TryGetDxgiVramGb()
    {
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            var riid = new System.Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
            if (CreateDXGIFactory1(ref riid, out factoryPtr) != 0 || factoryPtr == IntPtr.Zero) return null;
            // 同 TryEnumerateDxgiAdapters:vtable 手动调用(不依赖 built-in COM interop;原 COM 方式在 .NET 5+ 下必抛并被吞)
            var enumAdapters1 = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiEnumAdapters1Fn>(VtblSlot(factoryPtr, SlotEnumAdapters1));
            var releaseFactory = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiReleaseFn>(VtblSlot(factoryPtr, SlotRelease));
            long best = 0;
            for (uint i = 0; ; i++)
            {
                if (enumAdapters1(factoryPtr, i, out var adapterPtr) != 0 || adapterPtr == IntPtr.Zero) break;
                try
                {
                    var getDesc1 = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiGetDesc1Fn>(VtblSlot(adapterPtr, SlotGetDesc1));
                    if (getDesc1(adapterPtr, out var desc) == 0)
                    {
                        const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;   // Microsoft 基本渲染驱动:无显存,必须排除
                        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0 && desc.DedicatedVideoMemory > best)
                            best = desc.DedicatedVideoMemory;
                    }
                }
                finally
                {
                    try { System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DxgiReleaseFn>(VtblSlot(adapterPtr, SlotRelease))(adapterPtr); } catch { }
                }
            }
            releaseFactory(factoryPtr);
            return best > 1073741824L ? best / 1073741824.0 : null;
        }
        catch { return null; }
    }

    /// <summary>风险启发式的公共实现。treatBlackwellAsRisky=false 给 waifu2x 用:
    /// 它自带的是 20250915 版(上游最新)引擎,未实测时不该按"风险"处理 —— 否则又退回"50 系一刀切禁用 ncnn"。</summary>
    private static bool OldNcnnGpuRiskyHeuristic(bool treatBlackwellAsRisky)
    {
        // Blackwell:历史上是 2022 版 ncnn 的 Vulkan 驱动问题(引擎够新则不一定)
        if (treatBlackwellAsRisky && IsBlackwellGpu()) return true;
        // Vulkan 不可用(无独显/驱动缺):引擎 GPU 无法跑,CPU 模式也崩 → 风险
        // 【2026-10-17】必须等自检**给出结论**才算"不可用":旧写法 `!GpuAvailable` 在自检还没跑完的那一刻
        // 也是 false ⇒ 启动早期把整机按"无 GPU"推去 ONNX/CPU(与 VideoView/SafeRender 同一处误报)。
        try { if (ALHPro.VulkanCheck.NoGpuDetected) return true; } catch { }
        // 其余(AMD/Intel 核显/NVIDIA 老卡):Vulkan 正常即可用,不预判(避免误报)
        return false;
    }

    /// <summary>【实测验证】推荐 GPU:引擎枚举的设备按优先级(NVIDIA&gt;AMD 独显&gt;Arc&gt;其他,核显排除)
    /// 逐个做真机探测,返回第一个【实际可用】的引擎编号;-1=全部不可用。
    /// 不只按名字推荐——名字对但驱动/编号/引擎支持有问题时,实测能拦住(真机:RTX5060 三卡机选中 Intel 核显)。
    /// 【口径说明(2026-09-12 自检)】这里的探测是 **320×240 小图的"活性检查"**(fullFrame:false),
    /// **不等于"可用性"**:本项目实测过的失败形态正是"小图能过、生产帧尺寸才静默出空帧/全黑画面"。
    /// 所以日志与文案一律写"320×240 活性检查",别再说"1×1 可用";真正的可用性结论来自
    /// `EnsureNcnnProbeAsync`(生产帧尺寸 1080×1920 + 带状黑判据)。
    /// 为什么不升级成生产帧口径:首次自检要给每张候选卡多等一次生产帧探测(实测 x4plus 在 4060 上 24.1 秒),
    /// 该自检只是"挑一张卡",没必要这么贵 —— 先留着,把话说准。</summary>
    public static async Task<int> FindBestWorkingGpuAsync(CancellationToken ct = default)
    {
        try
        {
            var devs = VulkanCheck.Devices;
            if (devs == null || devs.Count == 0) return -1;
            // ① 优先独显(NVIDIA>AMD独显>Arc>其他,核显得分0不首选)
            var ordered = devs
                .Select(d => new { d.Id, d.Name, Score = GpuInfo.ScoreDeviceName(d.Name) })
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score).ThenBy(x => x.Id)
                .Take(4);   // 最多探测 4 台(多卡机 3~4 张封顶,速度可控)
            foreach (var d in ordered)
            {
                bool ok = await IsEngineGpuUsableAsync("waifu2x", d.Id, ct).ConfigureAwait(false);
                AppLogger.Info(d.Id + ": " + d.Name + " → " + (ok ? "320×240 活性检查通过" : "不可用"));
                if (ok) return d.Id;
            }
            // ② 独显全不可用 → 核显作"底牌"兜底(核显也是计算设备,能用就用,总比提示错误强)
            var igpu = devs.Where(d => GpuInfo.ScoreDeviceName(d.Name) == 0).OrderBy(d => d.Id).Take(2);
            foreach (var d in igpu)
            {
                bool ok = await IsEngineGpuUsableAsync("waifu2x", d.Id, ct).ConfigureAwait(false);
                AppLogger.Info(d.Id + ": " + d.Name + "(核显) → " + (ok ? "320×240 活性检查通过(兜底)" : "不可用"));
                if (ok)
                {
                    AppLogger.Warn($"⚠ 独显均不可用,已降级使用核显: GPU {d.Id}({d.Name})——处理会明显变慢,建议更新显卡驱动(需支持 Vulkan)后重试。"
                        + "若独显是刚「消失」的,把 GPU 模式切回「混合输出/独显优先」,再点软件里的「重新检测」");
                    return d.Id;
                }
            }
            return -1;
        }
        catch { return -1; }
    }

    /// <summary>临时文件根目录(所有页面/引擎的临时帧、中间文件统一放这里)。
    /// 优先级:①设置里用户自定义(需存在且可写,否则自动回退)②剩余空间最大的本地盘 ③系统 %TEMP%。
    /// 清理:任务完成自动删;软件启动会清理残留(imgup_*/alh_* 前缀,绝不碰用户文件)。</summary>
    public static string TempRoot
    {
        get
        {
            var cfg = AppSettings.TempDir;
            if (!string.IsNullOrWhiteSpace(cfg))
            {
                try
                {
                    // 【修复 自定义临时目录指向盘根】用户可能手动把临时目录设成盘根(如 C:\)——
                    // 盘根对普通用户 Access denied,不能直接当临时目录。这里拒绝纯盘根,并回退。
                    var cfgRoot = Path.GetPathRoot(cfg)?.TrimEnd('\\', '/');
                    var cfgTrim = cfg.TrimEnd('\\', '/');
                    if (cfgTrim.Equals(cfgRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        AppLogger.Warn($"⚠ 临时目录不能设为盘根({cfg})——已自动回退(剩余空间最大的盘)");
                    }
                    else if (Directory.Exists(cfg))
                    {
                        var probe = Path.Combine(cfg, ".alh_pro_w.tmp");
                        File.WriteAllText(probe, "x");
                        File.Delete(probe);
                        RecordTempRoot(cfg);
                        return cfg;
                    }
                }
                catch { }
                AppLogger.Warn($"⚠ 设置的临时目录不可用: {cfg} —— 已自动回退(剩余空间最大的盘)");
            }
            // 自动:剩余空间最大的本地盘(8x 补帧+超分峰值可达 30GB+,避免系统盘被写爆)
            string best = null!;
            long bestFree = -1;
            try
            {
                foreach (var d in System.IO.DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType != System.IO.DriveType.Fixed || !d.IsReady) continue;
                        if (d.AvailableFreeSpace > bestFree)
                        {
                            bestFree = d.AvailableFreeSpace;
                            best = d.RootDirectory.FullName;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            // 【修复 盘根不可写】不能直接用盘根(如 C:\)做临时目录——普通用户对盘根 Access denied,
            // 会导致 GPU 自检/诊断导出/临时帧全部写失败(用户实测:临时目录 C:\ 但 Access to path 'C:\imgup_vk_*.png' is denied)。
            // 统一在盘根下建一个可写子目录(如 C:\ALHProTemp 或 D:\ALHProTemp)再用;若该盘根连子目录都建不了(罕见),退回 %TEMP%。
            if (!string.IsNullOrWhiteSpace(best))
            {
                var probeRoot = System.IO.Path.Combine(best.TrimEnd('\\', '/'), "ALHProTemp");
                try
                {
                    System.IO.Directory.CreateDirectory(probeRoot);
                    var probe = System.IO.Path.Combine(probeRoot, ".alh_pro_w.tmp");
                    System.IO.File.WriteAllText(probe, "x");
                    System.IO.File.Delete(probe);
                    best = probeRoot;
                }
                catch
                {
                    // 盘根不可写 → 退回系统 %TEMP%(一定可写)
                    best = System.IO.Path.GetTempPath().TrimEnd('\\', '/');
                }
            }
            if (string.IsNullOrWhiteSpace(best) || bestFree <= 0)
                best = System.IO.Path.GetTempPath().TrimEnd('\\', '/');
            RecordTempRoot(best);
            return best;
        }
    }

    // ===== 记录"用过的临时根目录",供启动清理扫旧路径残留 =====
    // 【修复 换盘/换路径后残留】自动指定路径可能落在任意"剩余最大固定盘"根目录;若下次自动选到别的盘/用户改了自定义路径,
    // 上次用的盘/目录里的 imgup_*/alh_* 残留不会被 CleanupTempDirs 扫到(只扫 %TEMP%+当前路径)→ 累积成几十上百 G。
    // 这里把每个实际用过的临时根目录持久化下来,启动清理时一并扫描。
    private static readonly System.Collections.Generic.HashSet<string> _usedTempRoots = new(System.StringComparer.OrdinalIgnoreCase);
    private static readonly object _rootsLock = new();
    private static bool _rootsLoaded;
    private static string TempRootsFile => ParaPaths.SettingsFile("temp-roots.json");
    private static void LoadUsedTempRoots()
    {
        if (_rootsLoaded) return;
        try
        {
            lock (_rootsLock)
            {
                if (_rootsLoaded) return;
                _rootsLoaded = true;
                if (File.Exists(TempRootsFile))
                    foreach (var line in File.ReadAllLines(TempRootsFile))
                        if (!string.IsNullOrWhiteSpace(line)) _usedTempRoots.Add(line.Trim());
            }
        }
        catch { }
    }
    /// <summary>记录本软件用过的一个临时根目录(自动选的盘 / 自定义路径),供启动清理旧路径残留。幂等,新增才落盘。</summary>
    public static void RecordTempRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        LoadUsedTempRoots();
        lock (_rootsLock)
        {
            if (_usedTempRoots.Add(root))
            {
                try { File.WriteAllLines(TempRootsFile, _usedTempRoots); } catch { }
            }
        }
    }
    /// <summary>本软件用过的全部临时根目录(含已换掉的旧路径)。返回只读快照,避免外部拿到内部可变集合。</summary>
    public static System.Collections.Generic.IReadOnlyCollection<string> UsedTempRoots
    {
        get { lock (_rootsLock) { LoadUsedTempRoots(); return _usedTempRoots.ToArray(); } }
    }

    /// <summary>回收"上一次任务残留的引擎 / ffmpeg 进程"(审计 R1,2026-09-19)。
    /// 【为什么必须做】真机实测:任务结束后 `realesrgan-ncnn-vulkan-2026.exe` 仍存活、持续占着 GPU ✗
    ///   —— 后果不是"少点显存"这么轻:它让同机的编码器申请 NVENC 会话失败,App 于是把编码器**记成坏的**,
    ///   整段任务退回 CPU 软编(实测 1 fps vs 硬编 5.5 fps)✗✗。用户只看到"变慢了",根因却在别处。
    /// 【安全边界(绝不能越界)】
    ///   · 只杀**可执行文件位于我们自己的 engines/ 目录下**的进程 ⇒ 别家软件的同名 ffmpeg/引擎一律不碰 ✔
    ///   · 读不到可执行路径的进程**不动**(保守)✔
    ///   · 调用点都在"确认没有任务在跑"之后(见 App.CleanupTempDirs 的闸门)⇒ 不会误杀正在用的引擎 ✔</summary>
    /// <summary>本进程启动时刻。回收残留引擎时用它划界:比它更晚启动的引擎进程是**本次运行自己拉起来的**
    /// (导入/探测阶段的 ffmpeg 探针、用户刚点的任务),一律不碰 —— 真机实测过误杀:启动清理把
    /// 刚为列表探测启动的 ffmpeg 一起杀了,结果列表项显示「? fps」、时长分辨率全空。</summary>
    private static readonly DateTime _appStartedAt = ResolveAppStart();

    private static DateTime ResolveAppStart()
    {
        try { return System.Diagnostics.Process.GetCurrentProcess().StartTime; }
        catch { return DateTime.Now; }
    }

    public static int KillStaleEngines()
    {
        int killed = 0;
        try
        {
            string engines;
            try { engines = Path.GetFullPath(EnginesDir); } catch { return 0; }
            if (string.IsNullOrEmpty(engines) || engines.Length < 4) return 0;
            string[] names =
            {
                "realesrgan-ncnn-vulkan-2026", "realesrgan-ncnn-vulkan",
                // 【2026-09-24】Real-CUGAN 重新随包 ⇒ 必须进回收名单。漏加的后果与 realesrgan 同级:
                // 任务结束后残留进程占着 GPU → 同机 NVENC 会话申请失败 → 整段任务退回 CPU 软编。
                "realcugan-ncnn-vulkan-2026", "realcugan-ncnn-vulkan",
                "rife-ncnn-vulkan-2026", "rife-ncnn-vulkan",
                "waifu2x-ncnn-vulkan", "ffmpeg", "ffprobe",
            };
            int me = Environment.ProcessId;
            foreach (var n in names)
            {
                System.Diagnostics.Process[] list;
                try { list = System.Diagnostics.Process.GetProcessesByName(n); } catch { continue; }
                foreach (var p in list)
                {
                    try
                    {
                        if (p.Id == me) continue;
                        string path = "";
                        try { path = p.MainModule?.FileName ?? ""; } catch { continue; }   // 读不到 → 不动它
                        if (path.Length == 0) continue;
                        if (!path.StartsWith(engines, StringComparison.OrdinalIgnoreCase)) continue;   // 不是我们的 → 不碰
                        // 比本进程更晚启动 = 这次运行自己拉起来的(导入探测的 ffmpeg、正在跑的任务)⇒ 不碰,
                        // 否则会出现"列表里 ? fps"这种自己杀自己的怪事
                        bool startedAfterUs;
                        try { startedAfterUs = p.StartTime >= _appStartedAt; } catch { startedAfterUs = true; }  // 读不到就当它在用,保守跳过
                        if (startedAfterUs) continue;
                        p.Kill(true);
                        killed++;
                        AppLogger.Info($"回收残留引擎进程:{n}(pid {p.Id}){path}");
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
        }
        catch { }
        return killed;
    }

    // 引擎根目录:优先 exe 旁 engines/ 目录;否则从当前目录向上逐级搜索(覆盖源码布局/输出目录)
    public static string EnginesDir    {
        get
        {
            var exeDir = AppContext.BaseDirectory;
            var local = Path.Combine(exeDir, "engines");
            if (Directory.Exists(local)) return local;
            var dir = new DirectoryInfo(exeDir);
            for (int i = 0; i < 8 && dir != null; i++)
            {
                var cand = Path.Combine(dir.FullName, "engines");
                if (Directory.Exists(cand)) return cand;
                dir = dir.Parent;
            }
            return exeDir;
        }
    }

    /// <summary>动漫模式可选模型(waifu2x 系,全部 MIT 许可)。显示名=类别·模型名(速度档 快/中/慢);取值用 Model=模型名。
    /// 【为什么就这几个】联网逐个核过许可:效果更强的社区模型要么前端是 AGPL(Upscayl / SPAN-ncnn / Universal-NCNN-Upscaler)、
    /// 要么权重是非商用(NMKD 等),要么官方只发 .pth(ncnn 权重官方没有,如 realesr-general-x4v3)——都不能随安装包分发。
    /// 详见 ENGINE_REALESRGAN_REBUILD.md 的"可用模型盘点"一节。</summary>
    public static readonly (string Label, string Engine, string Model)[] AnimeModels =
    {
        ("通用 · models-cunet（中）", "waifu2x", "models-cunet"),
        ("动漫 · models-upconv_7_anime_style_art_rgb（快）", "waifu2x", "models-upconv_7_anime_style_art_rgb"),
        ("实拍/照片 · models-upconv_7_photo（快）", "waifu2x", "models-upconv_7_photo"),
    };

    // 注意:预处理降噪用 cunet(models-cunet 自带 1x 降噪模型 noise_model.bin);
    // upconv_7_photo/upconv_7_anime 只有 2x 降噪模型(noiseN_scale2.0x),-s 1 降噪会失败。

    /// <summary>Real-ESRGAN 可选模型(照片模式)。显示名=类别·模型名(速度档 快/慢/极慢);取值用 Name=模型名。</summary>
    public static readonly (string Label, string Name)[] PhotoModels =
    {
        ("动漫 · animevideov3（快）", "realesr-animevideov3"),
        ("动漫 · x4plus-anime（慢）", "realesrgan-x4plus-anime"),
        ("通用 · x4plus（极慢）", "realesrgan-x4plus"),
        // 【必须追加在末尾】自转的 ncnn 版轻量通用模型。官方只发 .pth/onnx,没有 ncnn 权重;
        // 用 ncnn 老版 onnx2ncnn + ncnnoptimize 转出:实测 960x540→4K 1.7 秒、PSNR 33.13dB(与 x4plus 同档),4.85MB。
        // 转换踩的坑:① 引擎必须开 Clip 层 ② 图内 3 处引用 input、输入层定义却叫 data,全局统一后 ncnnoptimize 才能加载
        // ③ 工具要在 MSYS2 环境跑(依赖 protobuf DLL)。
        // 【位置约定】列表存的是序号(index),新模型一律追加末尾,否则老用户已保存的选择会集体错位。
        // (视频页那份下拉 2026-09-12 按用户要求单独调过顺序并带序号迁移;图片页这份不动,避免动到图片预设里的序号。)
        // 【标签(2026-09-12 用户要求)】耗时档写「中」、不再写"轻量通用"(与视频页保持一致口径)。
        ("通用 · general-x4v3（快）", "realesr-general-x4v3"),
        // 【2026-11-01 用户】视频页有的这支图片页也要有(视频模型多、图片少一支 wdn):同样只追加在末尾,
        // 老预设的序号不动。
        ("通用 · wdn-x4v3（快）", "realesr-general-wdn-x4v3"),
    };

    /// <summary>分块尺寸:大图按 tile 分块超分再拼接(防显存爆)。
    /// 默认值由「安全渲染」墙(SafeRender.GetTileSize)自动决定,不再写死。</summary>

    private static string? FindExe(string engineName, string exeName)
    {
        var root = Path.Combine(EnginesDir, engineName);
        if (Directory.Exists(root))
        {
            foreach (var f in Directory.EnumerateFiles(root, exeName, SearchOption.AllDirectories))
                return f;
        }
        var direct = Path.Combine(EnginesDir, exeName);
        return File.Exists(direct) ? direct : null;
    }

    public static string? FindWaifu2x() => FindExe("waifu2x", "waifu2x-ncnn-vulkan.exe");

    /// <summary>新版 Real-ESRGAN 引擎(2026 重编译:官方 MIT 前端 + 含 Blackwell 修复的 ncnn)。
    /// 官方 2022 版 exe 在 50 系上会出无效画面,必须靠新版才能走 ncnn 快路。</summary>
    public static string? FindRealEsrgan2026() => FindExe("realesrgan", "realesrgan-ncnn-vulkan-2026.exe");

    /// <summary>实际使用的 Real-ESRGAN 引擎:有新版就用新版,否则回退官方 2022 版。</summary>
    public static string? FindRealESRGAN() => FindRealEsrgan2026() ?? FindExe("realesrgan", "realesrgan-ncnn-vulkan.exe");

    /// <summary>【2026-09-24 重新上架】Real-CUGAN 重编引擎(2025/2026 ncnn + 官方同一份 MIT 前端源码)。
    /// 官方 20220728 那份 exe 实测 `VK_EXT_robustness2` = 0 处 ⇒ 在 NVIDIA 50 系上属「退出码 0 + 无效画面」,
    /// **不能随包**,必须用重编版(配方见 tools\engine-build\README_REALCUGAN.md)。</summary>
    public static string? FindRealCugan2026() => FindExe("realcugan", "realcugan-ncnn-vulkan-2026.exe");

    /// <summary>实际使用的 Real-CUGAN 引擎:有重编版就用重编版,否则回退官方 20220728 版(仅作本机排障)。</summary>
    public static string? FindRealCugan() => FindRealCugan2026() ?? FindExe("realcugan", "realcugan-ncnn-vulkan.exe");

    /// <summary>**Real-CUGAN 参数拼装的唯一来源**(单测锁住形态,不许在调用点各写一份)。
    ///
    /// 【为什么不能照抄 Real-ESRGAN · 实测】两个引擎的 `-n` / `-m` 语义**正好相反**:
    ///   · Real-ESRGAN:`-m &lt;模型目录&gt; -n &lt;模型名&gt;`;
    ///   · Real-CUGAN :`-m &lt;模型目录&gt; -n &lt;降噪档 -1/0/1/2/3&gt;` —— `-n` **不是模型名**。
    /// 照抄 realesrgan 的拼法会把模型名当降噪档传过去:轻则引擎报参数错,重则按错档静默跑
    /// (画面对得上、数字不对,最难以察觉的一类故障)。Real-CUGAN 另有 `-c syncgap-mode`(它独有),
    /// 本工程不下发该参数(保持上游默认 0 = 关闭),故不出现在这里。
    ///
    /// 【tile 口径】与 realesrgan 一致:`0` = 引擎自选分块(auto),不是"关闭分块";
    /// 显存不足的降级链会把真正的 t 值传进来(t&gt;0)。
    /// 【format】目录批量模式必须给输出格式(引擎按它决定写盘扩展名);单文件模式传 null。</summary>
    internal static string RealCuganArgs(string input, string output, string? modelTag, int gpuId,
        int engineScale, bool tta, int tile, string? format = null)
    {
        var dir = AlhPro.Core.RealCugan.ModelDir(modelTag);
        var noise = AlhPro.Core.RealCugan.Noise(modelTag);
        var fmt = format is null ? "" : $" -f {format}";
        var ttaArg = tta ? " -x" : "";
        return $"-i \"{input}\" -o \"{output}\" -s {engineScale} -n {noise} -m {dir} " +
               $"-t {tile} -g {gpuId}{fmt}{ttaArg}{SafeRender.GetEngineThreadArgs()}";
    }

    /// <summary>Real-ESRGAN 引擎的"身份键"。装了新版就用 "realesrgan2026",否则沿用 "realesrgan"。
    /// 【为什么必须区分】探测结论按 "引擎|GPU" 落盘缓存(成功 7 天):官方 2022 版在 50 系上"出无效画面"是真结论,
    /// 若沿用同一个键,新引擎会被这条旧结论直接判死 → 又回到又慢又糊的 ONNX。换了引擎就必须重新实测。</summary>
    public static string RealEsrganEngineId => FindRealEsrgan2026() is not null ? "realesrgan2026" : "realesrgan";

    /// <summary>Real-CUGAN 引擎的身份键(同上口径重编版 = realcugan2026)。</summary>
    public static string RealCuganEngineId => FindRealCugan2026() is not null ? "realcugan2026" : "realcugan";

    /// <summary>把对外的引擎名规整成实际身份键(探测 / 结论缓存 / 日志统一走这里)。</summary>
    public static string EngineId(string engine) => engine switch
    {
        "realesrgan" => RealEsrganEngineId,
        AlhPro.Core.RealCugan.EngineName => RealCuganEngineId,
        _ => engine,
    };

    /// <summary>引擎的中文显示名(带新旧版区分,便于用户反馈时对号)。</summary>
    public static string EngineLabel(string engine) => engine switch
    {
        "realesrgan" or "realesrgan2026" => RealEsrganEngineId == "realesrgan2026" ? "Real-ESRGAN(新版引擎)" : "Real-ESRGAN",
        AlhPro.Core.RealCugan.EngineName or "realcugan2026" =>
            RealCuganEngineId == "realcugan2026" ? "Real-CUGAN(重编引擎)" : "Real-CUGAN",
        _ => "waifu2x",
    };

    public static string? FindU2NetModel()
    {
        var root = Path.Combine(EnginesDir, "rembg");
        if (Directory.Exists(root))
        {
            foreach (var f in Directory.EnumerateFiles(root, "u2net.onnx", SearchOption.AllDirectories))
                return f;
        }
        var direct = Path.Combine(EnginesDir, "u2net.onnx");
        return File.Exists(direct) ? direct : null;
    }

    /// <summary>在 engines/rembg 目录下(含 models 子目录)查找指定抠图模型文件。</summary>
    public static string? FindCutoutModel(string fileName)
    {
        var root = Path.Combine(EnginesDir, "rembg");
        if (Directory.Exists(root))
        {
            foreach (var f in Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories))
                return f;
        }
        var direct = Path.Combine(EnginesDir, fileName);
        return File.Exists(direct) ? direct : null;
    }

    /// <summary>「超分 / 补帧」类引擎是否齐全(**不含抠图模型** —— 那是一项独立的东西,见 <see cref="CheckCutoutModel"/>)。
    /// 【2026-09-26 修 · 依据用户诊断包 ALHPro_Diag_20260926_1704】原先 rembg 抠图模型也在这张清单里 ⇒
    /// 只装标准版(抠图模型是另外 1.4GB 的下载)的机器会得到 `false`,于是自检汇总行印成
    /// 「**超分 / 补帧引擎: 缺失**」,而同一页逐条写着 waifu2x / realesrgan / rife **已安装** —— 自相矛盾,
    /// 用户读起来就是"引擎没装好"。抠图模型缺了只影响"图片抠图",与超分/补帧无关 ⇒ 从这里分出去单列。
    /// 【命名口径】missing 里的条目一律写**给用户看的中文名**(它会直接进状态栏与自检报告),
    /// 不再输出 waifu2x/realesrgan 这种内部键。
    /// 【waifu2x 可选】waifu2x 只用于可选预处理降噪，已不再承载图片/视频超分路线；缺它不算“引擎缺失”，
    /// 不点亮状态栏/自检报告的红字。</summary>
    public static bool CheckEngines(out string missing)
    {
        var list = new System.Collections.Generic.List<string>();
        if (FindRealESRGAN() is null) list.Add("Real-ESRGAN 引擎");
        if (VideoService.FfmpegPath is null) list.Add("ffmpeg");
        if (VideoService.RifePath is null) list.Add("RIFE 补帧引擎");
        // 【2026-09-24】Real-CUGAN 已随包(用户裁决)—— 缺了它必须在启动自检里就报出来,
        // 而不是等用户在下拉里选了它才炸。
        if (FindRealCugan() is null) list.Add("Real-CUGAN 引擎");
        missing = string.Join("、", list);
        return list.Count == 0;
    }

    /// <summary>抠图模型(rembg)**单独一项**:v1.5.0 起完整版安装包已内置全部 5 个免费抠图模型,
    /// 缺失只会是文件被误删/被安全软件隔离 ⇒ 提示重新运行完整版安装包覆盖安装修复。
    /// 缺了只影响"图片抠图"这一个功能,不该让「超分 / 补帧引擎」那一行显示"缺失"
    /// (见 <see cref="CheckEngines"/> 的说明)。检查的是**当前默认模型**(与 CutoutService 同源,别再写死 birefnet)。</summary>
    public static bool CheckCutoutModel(out string missing)
    {
        var list = new System.Collections.Generic.List<string>();
        if (FindCutoutModel("isnet-general-use.onnx") is null)
            list.Add("抠图模型(安装包已内置，缺失请重新运行完整版安装包覆盖安装修复；默认 ISNet 精细边缘)");
        missing = string.Join("、", list);
        return list.Count == 0;
    }

    /// <summary>自检汇总行的文本(**纯函数**,两处报告共用 —— 原先浮层与设置页各拼一份字符串)。
    /// 齐全 ⇒ "齐全";缺失 ⇒ "缺失(缺 X、Y)" —— **具体缺哪一项必须打印出来**(用户要知道缺的是哪一个)。</summary>
    public static string SummaryText(bool ok, string missing)
        => ok ? "齐全" : $"缺失(缺 {missing})";

    /// <summary>自检报告"汇总行"的两条文本(**纯函数**,把判据与措辞从文件系统探测里分离出来)。
    /// 【为什么要抽出来】这一行原本只说"齐全/缺失"、**不写缺什么**,而且把抠图模型算进了引擎那一行
    /// (自相矛盾,见 <see cref="CheckEngines"/>)。抽成纯函数后可以用**真实案例**做定点验证:
    /// 诊断包那台 GTX 1050Ti 机 = 引擎齐(waifu2x/realesrgan/rife 已装)+ 抠图模型缺
    /// ⇒ 引擎行必须仍是「齐全」,抠图行才是「缺失(缺 抠图模型…)」。
    /// 返回:(引擎行 ok,引擎行文本,抠图行 ok,抠图行文本)。</summary>
    public static (bool EnginesOk, string EnginesLine, bool CutoutOk, string CutoutLine) ReportSummary(
        bool enginesOk, string enginesMissing, bool cutoutOk, string cutoutMissing)
        => (enginesOk, SummaryText(enginesOk, enginesMissing),
            cutoutOk, cutoutOk ? "已安装" : SummaryText(cutoutOk, cutoutMissing));

    /// <summary>本进程生成的临时文件(EXIF 旋转等),进程退出时统一清理,防止 temp 目录无限增长。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentBag<string> _tempFiles = new();

    // ===== 「处理中」总闸:任务在跑时,任何"清理临时残留"的动作一律跳过 =====
    // 【为什么需要 · 2026-09-16 用户实测】处理长视频到一半关窗 → App 的 window.Closed 里
    // CleanupTempDirs() 把【后台线程正在写的】imgup_video_* 工作目录整个删掉 → 线程下一次碰帧
    // 就 DirectoryNotFoundException(frames_final),日志里看着像"任务莫名失败"。
    // 规则:处理期间(视频管线从建工作目录到收尾全程)不许删临时文件/临时目录;残留留给下一次启动清理
    // —— 启动有单实例 Mutex(见 App.OnLaunched),不存在第二个实例在用同一批临时文件,所以启动期是最安全的清理时机。
    private static int _processingCount;

    /// <summary>进入一个"正在使用临时目录"的处理任务。必须与 <see cref="ExitProcessing"/> 成对,放在 finally 里。</summary>
    public static void EnterProcessing() => System.Threading.Interlocked.Increment(ref _processingCount);

    /// <summary>退出处理任务(与 <see cref="EnterProcessing"/> 成对)。</summary>
    public static void ExitProcessing()
    {
        if (System.Threading.Interlocked.Decrement(ref _processingCount) < 0)
            System.Threading.Interlocked.Exchange(ref _processingCount, 0);   // 兜底:万一配对写漏,也不许把清理永久长时间无响应
    }

    /// <summary>当前是否有处理任务在跑(关窗清理/手动「立即清理」据此跳过,避免删掉正在用的临时帧)。</summary>
    public static bool AnyProcessing => System.Threading.Volatile.Read(ref _processingCount) > 0;

    /// <summary>注册一个待清理的临时文件。</summary>
    public static void RegisterTempFile(string path)
    {
        if (!string.IsNullOrEmpty(path)) _tempFiles.Add(path);
    }

    /// <summary>启动或退出时清理所有已注册临时文件。
    /// 【处理中跳过】见 <see cref="AnyProcessing"/>:此时删的正是任务正在读写的中间文件。</summary>
    public static void CleanupTempFiles()
    {
        if (AnyProcessing) return;   // 有任务在跑:一律不删(残留留给下次启动)
        foreach (var f in _tempFiles)
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
        _tempFiles.Clear();
    }

    /// <summary>若图片带 EXIF 方向标记(手机照片),返回【转正后】的临时 PNG 路径;否则原样返回入参路径。
    /// 用于预处理(降噪/超分)前标准化方向,保证标记坐标与处理结果同坐标系。
    /// 【已收敛到 ExifFix】此前这里只处理 6/8/3,方向 2/4/5/7(镜像/转置)会静默不处理 → 坐标错位;
    /// 而且为了读 EXIF 先 new Bitmap(input) 全解码一次、再 new 一次做变换 —— 现在只解码一次。</summary>
    public static string NormalizeExif(string input)
    {
        try
        {
            using var bmp = new System.Drawing.Bitmap(input);
            if (!AlhPro.Core.ExifOrientation.NeedsTransform(ExifFix.ReadOrientation(bmp))) return input;
            ExifFix.ApplyInPlace(bmp);   // 就地转正,并清掉 0x0112 标记(否则下游会再转一次 → 双重旋转)
            var outPath = Path.Combine(EngineService.TempRoot, $"imgup_exif_{Guid.NewGuid():N}.png");
            RegisterTempFile(outPath);   // 注册待清理
            bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
            return outPath;
        }
        catch { }
        return input;
    }

    /// <summary>解析引擎输出中的百分比。引擎用 "\r" 刷新进度行,故不能按行读,需逐块扫描。
    /// 注意:引擎输出形如 "25.00%",带两位小数。</summary>
    private static readonly Regex PctRegex = new(@"(\d+(?:\.\d+)?)\s*%", RegexOptions.Compiled);
    // 引擎启动/完成日志节流状态(同阶段 10 秒内只记首次,防"引擎启动中"刷屏)
    private static string _lastEngineStageLog = "";
    private static DateTime _lastEngineStartLog = DateTime.MinValue;
    // 引擎"无进展看门狗":时间戳已改为 RunAsync 每次调用私有(局部变量 lastOutTicks/lastFrameTicks,
    // 闭包捕获)——原全局静态已被并发任务"喂狗"导致看门狗失效,已废弃(无引用)。
    // (引擎进程退出=进程退出→RunAsync 抛异常→降级链接管,不依赖看门狗;看门狗兜底"引擎 hang 不退出的情况")
    // 分块处理已改为"一次目录批量启动引擎"(UnscaleTiledAsync),不再逐块启动,故不再需要单块平均耗时心跳字段。

    /// <summary>启动引擎子进程,实时读取输出并解析进度,支持取消(杀进程树)。返回引擎日志尾部。</summary>
    private static async Task<string> RunAsync(string exe, string args,
        IProgress<(int pct, string msg)>? progress, CancellationToken ct,
        string stage = "", int totalFrames = 0, string? watchDir = null,
        int watchBase = 0, int watchGlobalTotal = 0, int pctLo = 0, int pctHi = 0,
        Action<double>? onEngineReady = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? ".",
        };
        ct.ThrowIfCancellationRequested();
        using var p = App.ActiveProcesses.Start(psi) ?? throw new InvalidOperationException("无法启动引擎: " + exe);
        var startTime = DateTime.Now;   // 引擎耗时统计
        bool sawAnyOutput = false;   // 启动超时看门狗:是否已出现任何输出(引擎启动即产出 → 排除"启动即挂死")
        SafeRender.ApplyProcessPriority(p);   // 处理时降优先级,防整机卡
        // 诊断:记录引擎使用的设备编号(-g;日志一眼看出是在用 GPU 还是 CPU)
        var gMatch = System.Text.RegularExpressions.Regex.Match(args, @"-g\s+(-?\d+)");
        // 启动/完成日志节流:同阶段 10 秒内只记首次(补回层批等多次启停时日志不再滚动刷屏)
        bool logEngine = stage != _lastEngineStageLog || (DateTime.Now - _lastEngineStartLog).TotalSeconds > 10;
        if (logEngine)
        {
            _lastEngineStageLog = stage;
            _lastEngineStartLog = DateTime.Now;
            AppLogger.Info($"引擎启动:{Path.GetFileNameWithoutExtension(exe)}({stage}) 设备 -g {(gMatch.Success ? gMatch.Groups[1].Value : "?")}" +
                (gMatch.Success && gMatch.Groups[1].Value == "-1" ? "(CPU 软件计算)" : gMatch.Success ? "(GPU)" : ""));
        }

        // 引擎不输出百分比时(目录模式),轮询输出目录已生成帧数,像补帧那样逐帧报告
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // ===== 引擎"已就绪"回调(2026-09-13 新增)=====
        // "已就绪" = 引擎真的跑起来了(首次产出输出 / 首帧落盘,说明进程启动 + 模型加载已完成、开始出活)。
        // 调用方靠它把界面上的"正在启动引擎(约 N 秒…)"换成带【实际启动耗时】的一句:批次之间的进程启动
        // 停顿因此变成用户看得见的进度,不再像长时间无响应。处理顺序/参数/并发一律不变,只是多报一行进度。
        // 只报一次(降级链可能在同一批里再起进程):Interlocked 抢位,后到的直接丢弃。
        int readySignaled = 0;
        void SignalEngineReady()
        {
            if (onEngineReady == null) return;
            if (Interlocked.Exchange(ref readySignaled, 1) != 0) return;
            try { onEngineReady((DateTime.Now - startTime).TotalSeconds); } catch { }
        }

        var log = new StringBuilder();
        var lockObj = new object();
        int maxPct = 0;
        bool killRequested = false;
        // 看门狗时间戳(每次 RunAsync 私有,不再用全局静态共享——否则多引擎并发时 A 的心跳会"喂狗"B,
        // B 真长时间无响应看门狗也不判死,用户无限等)。闭包捕获,每个引擎进程独立哨兵。
        long lastOutTicks = DateTime.Now.Ticks;
        long lastFrameTicks = DateTime.Now.Ticks;
        var watchTask = (watchDir != null && totalFrames > 0 && stage.Length > 0)
            ? WatchDirProgressAsync(watchDir, stage, totalFrames, progress, watchCts.Token, watchBase, watchGlobalTotal,
                () => { lastOutTicks = DateTime.Now.Ticks; lastFrameTicks = DateTime.Now.Ticks; SignalEngineReady(); },   // 完成帧回调:刷新本引擎私有看门狗时间戳(首帧落盘 = 引擎已就绪)
                pctLo, pctHi)
            : Task.CompletedTask;
        // 引擎无进度输出时(部分模型/CPU 软算):每 4 秒若有变化就渐 +1(上限 98),避免进度条"空→满"跳变。
        // 【关键修复】watchDir(目录轮询)场景禁用空闲心跳:它会 10 秒内把进度虚推到 96~98%,
        // 之后真实帧/块进度(数值更小)被 Math.Max 停住 → 进度条永远定格 98% 假装满——"进度条不会动"的根因。
        int lastIdlePct = -1;
        using var idleTimer = watchDir == null
            ? new System.Threading.Timer(_ =>
            {
                try
                {
                    lock (lockObj)
                    {
                        if (!p.HasExited && maxPct == lastIdlePct && maxPct < 98)
                        {
                            maxPct = Math.Min(98, maxPct + 1);
                            lastOutTicks = DateTime.Now.Ticks;
                            progress?.Report((maxPct, $"引擎处理中 {maxPct}%..."));
                        }
                        lastIdlePct = maxPct;
                    }
                }
                catch { }
            }, null, 4000, 3000)
            : null;

        void OnChunk(string chunk)
        {
            bool firstOutput = false;
            lock (lockObj)
            {
                if (!sawAnyOutput) { sawAnyOutput = true; firstOutput = true; }
                if (chunk.Length > 0) lastOutTicks = DateTime.Now.Ticks;
                log.Append(chunk);
                if (log.Length > 4096) log.Remove(0, log.Length - 4096); // 只保留尾部,防内存膨胀
                foreach (Match m in PctRegex.Matches(chunk))
                {
                    if (double.TryParse(m.Groups[1].Value, NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var dv) &&
                        (int)Math.Round(dv) > maxPct)
                    {
                        maxPct = (int)Math.Round(dv);
                        progress?.Report((maxPct, $"引擎处理中 {maxPct}%..."));
                    }
                }
            }
            // 首次产出 = 引擎已就绪(模型加载完、开始出活):在锁外回调,不占着引擎输出的读取锁
            if (firstOutput) SignalEngineReady();
        }

        var drainOut = DrainAsync(p.StandardOutput, OnChunk, ct);
        var drainErr = DrainAsync(p.StandardError, OnChunk, ct);

        // 无进展看门狗(分设备超时 + 实质停滞监控):
        // 1) 无输出超时:GPU 8 分钟无任何输出 → 驱动/引擎挂死;CPU 20 分钟无输出(CPU 慢,宽限);
        // 2) 实质停滞:引擎有帧级心跳但 10 分钟未完成任何一帧(CPU 逐帧爬但慢到不可接受)→ 强制终止,
        //    避免"半天不动一帧"让用户无限等待(实测:CPU 软解 1280×720 单帧可达 10 分钟级)。
        // 3) 启动超时(新增):引擎启动后 30 秒无任何输出 → 大概率立即挂死(如 Blackwell + 旧 ncnn:
        //    vkQueueSubmit 失败但进程不退出,原逻辑要等 8 分钟才降级!)。30 秒即杀降级,不再让用户白等。
        using var watchdog = new System.Threading.Timer(_ =>
        {
            try
            {
                lock (lockObj)
                {
                    if (killRequested || p.HasExited) return;
                    // 用户暂停=子进程已被 NtSuspendProcess 冻结,冻结态与僵死态外部无法区分
                    // (存活、零输出、不退出)→ 喂狗,否则暂停久了会被误判挂死而杀掉任务。
                    if (VideoService.IsPaused)
                    {
                        lastOutTicks = DateTime.Now.Ticks;
                        lastFrameTicks = DateTime.Now.Ticks;
                        return;
                    }
                    bool cpu = args.Contains("-g -1", StringComparison.Ordinal);
                    // 【识别核显】核显共享显存(报告值常高达8~16G)但实际很慢,不能按"≥6G=强卡"给1分钟看门狗
                    // (否则处理大帧>1分钟零输出会被误杀)。核显也按 CPU/慢机宽容。
                    bool igpu = false;
                    try
                    {
                        var gm = System.Text.RegularExpressions.Regex.Match(args, @"-g\s+(\-?\d+)");
                        if (gm.Success && int.TryParse(gm.Groups[1].Value, out var gi) && gi >= 0)
                            igpu = GpuInfo.IsIntegratedGPU(GpuInfo.GetEngineDeviceName(gi));
                    }
                    catch { }
                    double vram = 0;
                    try { vram = SafeRender.TotalVramGB; } catch { }
                    // 【按设备档次自适应看门狗】高分辨率/高倍率的大帧单帧处理可能接近或超过 1 分钟,
                    // 原强独显 1 分钟零输出/3 分钟无帧会误杀"慢但正常"。放宽:强独显 2/6 分钟,弱独显 4/8 分钟,CPU/核显 8/10 分钟。
                    long noOutLimitTicks, stallLimitTicks;
                    if (cpu || igpu) { noOutLimitTicks = TimeSpan.FromMinutes(8).Ticks; stallLimitTicks = TimeSpan.FromMinutes(10).Ticks; }
                    else if (vram >= 6) { noOutLimitTicks = TimeSpan.FromMinutes(2).Ticks; stallLimitTicks = TimeSpan.FromMinutes(6).Ticks; }
                    else { noOutLimitTicks = TimeSpan.FromMinutes(4).Ticks; stallLimitTicks = TimeSpan.FromMinutes(8).Ticks; }
                    long sinceOut = DateTime.Now.Ticks - lastOutTicks;
                    long sinceFrame = DateTime.Now.Ticks - lastFrameTicks;
                    // ① 启动超时:强独显 30 秒零输出即杀;CPU/核显(慢)放宽到 90 秒(慢机加载/编译着色器更久)
                    long startupLimitTicks = (cpu || igpu) ? TimeSpan.FromSeconds(90).Ticks : TimeSpan.FromSeconds(30).Ticks;
                    if (!sawAnyOutput && sinceOut > startupLimitTicks)
                    {
                        killRequested = true;
                        AppLogger.Warn($"看门狗:引擎 ({stage}) 启动 30 秒无任何输出(疑似驱动/引擎挂死,常见于 50 系+旧 ncnn)——强制终止降级");
                        try { p.Kill(entireProcessTree: true); } catch { }
                    }
                    // ② 无输出(连心跳都没有,已有输出后)
                    else if (sawAnyOutput && sinceOut > noOutLimitTicks)
                    {
                        killRequested = true;
                        AppLogger.Info($"看门狗:引擎 ({stage}) {(cpu ? "CPU" : "GPU")} {noOutLimitTicks / TimeSpan.TicksPerMinute} 分钟无输出(疑似驱动/引擎挂死),强制终止");
                        try { p.Kill(entireProcessTree: true); } catch { }
                    }
                    // ③ 有输出但 X 分钟未完成一帧:仅在"逐帧进度模式"(watchDir!=null,有帧完成回调刷新 lastFrameTicks)下才可靠;
                    // stdout 模式无帧回调,lastFrameTicks 停在启动值 → sinceFrame=总耗时,会误杀"正常慢速但持续出活"的作业,故跳过
                    else if (watchDir != null && sinceFrame > stallLimitTicks)
                    {
                        killRequested = true;
                        AppLogger.Info($"看门狗:引擎 ({stage}) {stallLimitTicks / TimeSpan.TicksPerMinute} 分钟未完成一帧(计算过慢或停滞),强制终止——建议改用 GPU/调低倍率/调小分辨率");
                        try { p.Kill(entireProcessTree: true); } catch { }
                    }
                }
            }
            catch { }
        }, null, 30000, 30000);   // 每 30 秒检查一次(原 60 秒,降级更及时)

        // 等待退出;取消时杀掉进程树
        string? killReason = null;
        while (!p.HasExited)
        {
            if (ct.IsCancellationRequested)
            {
                try { VideoService.ResumeActiveProcess(); p.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
                break;
            }
            if (killRequested)
            {
                killReason = $"引擎无进展(已强制终止): {stage} — 建议改用 GPU 或降低倍率/分辨率后重试";
                break;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        // 清理永远执行(即使强制终止/kill 也释放看门狗定时器与轮询任务,不留泄漏)
        // 【管道等待必须给上限】与 VideoService.RunAsync/RunCaptureAsync 同一处修复(2026-09-12):
        // Kill 只是"请求终止";引擎进程若卡在内核态(显卡驱动挂死),它不会真退出、stdout/stderr 也不会 EOF,
        // 于是 `await Task.WhenAll(drainOut, drainErr)` 会**永远等下去** —— 看门狗明明已经打了"强制终止",
        // 界面却再也不动(用户只能强杀软件)。这里最多等 5 秒,超时就放弃输出继续走降级链。
        bool drained = true;
        var drainAll = Task.WhenAll(drainOut, drainErr);
        if (await Task.WhenAny(drainAll, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != drainAll)
        {
            drained = false;
            AppLogger.Warn($"⚠ 引擎进程未能在 5 秒内退出(已请求强制终止,pid={p.Id},阶段 {stage})"
                + "——放弃等待其输出并继续处理;若它仍占着显卡/文件,建议结束软件后重启。");
        }
        watchdog.Dispose();
        watchCts.Cancel();
        try { await watchTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        // 进程没退出时不许读 ExitCode(会抛 InvalidOperationException,把"长时间无响应"伪装成别的错),
        // 也不许走"回退重跑"(它可能还在往同一个输出目录写文件,重跑会与它交叉写出错结果)。
        if (!p.HasExited || !drained)
            throw new InvalidOperationException(killReason
                ?? $"引擎进程在收到终止请求后仍未退出({stage});它可能仍占用显卡或临时目录,已放弃本批处理。"
                   + "请结束软件后重启再试。");
        if (killReason != null) throw new InvalidOperationException(killReason);

        string tail;
        lock (lockObj) { tail = log.ToString().Trim(); }

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException("已取消");

        if (p.ExitCode != 0)
        {
            if (tail.Length > 600) tail = tail[^600..];
            throw new InvalidOperationException($"引擎处理失败 (exit {p.ExitCode}):\n{tail}");
        }
        // 诊断:记录引擎本次运行的耗时(秒),用于判断卡在哪个环节(与启动日志同节流:不刷屏)
        try
        {
            var elapsed = (DateTime.Now - startTime).TotalSeconds;
            if (logEngine)
                AppLogger.Info($"引擎完成:{Path.GetFileNameWithoutExtension(exe)}({stage}) 耗时 {elapsed:0.0}s");
        }
        catch { }
        return tail;
    }

    /// <summary>探测指定超分引擎能否用 GPU(-g 0)成功跑一张 320×240 图。
    /// 用途:视频处理开始前,若当前引擎在用户显卡上跑不通(不仅 RTX 50 系——
    /// AMD/Intel/老驱动等任何"该引擎不支持"的场景),提前提示换引擎,而不是处理中默默降级。
    /// 返回 false = GPU 不可用(建议换 waifu2x);异常/超时一律按 false 处理(不中断主流程)。
    /// 注意:仅探测(小图,毫秒级),不影响正常处理;结果不缓存(显卡/驱动随时可能变)。
    /// 【行为】这个 3 参重载 = fullFrame:false = 小图活性检查/挑卡档:确定性失败与瞬时超时都退避 1.5 秒、
    /// 最多 3 次(挑卡路径的旧保险,定值见 AlhPro.Core.ProbeRetryPolicy.DeviceLivenessCheck)。
    /// 需要"能堵住 Blackwell 静默空帧/全黑画面"的强判据时,用 fullFrame:true 的重载(见下)。</summary>
    public static async Task<bool> IsEngineGpuUsableAsync(string engine, int gpuId, CancellationToken ct)
        => await IsEngineGpuUsableAsync(engine, gpuId, ct, fullFrame: false, model: null).ConfigureAwait(false);

    /// <summary>同上,但 fullFrame=true 时按【生产形态】探测:1080×1920 真帧尺寸 + 生产参数
    /// (-s 2 -n 0 -t 0 -j 1:1:1 + 真实模型)。这是"50 系该走 ncnn 还是 ONNX"的判据来源。
    /// 【为什么小图不够】真机证据(诊断包):320×240 甚至 1×1 探测都能通过,真实分辨率却静默输出
    /// 0KB 空帧/全黑画面、【退出码还是 0】——于是旧探测判"可用",整段视频的全黑画面一路进成片。
    /// 判据仍沿用 IsBlackProbeOutput(= FrameInspect.IsDefectiveFrame:整帧 ≥95% 近黑 或 任一 1/3 主条带 ≥95% 近黑),
    /// 因此"下 2/3 全黑、上 1/3 正常"这种带状无效画面也能被这一层拦住。
    /// 【2026-09-27】别把这里的判黑和"事后判黑"混为一谈:事后那套(超分批重跑/换 ONNX/补帧换路)已按作者要求
    /// 整体删除;这一处是**事前探测**,探测图由程序自造,保留。</summary>
    public static async Task<bool> IsEngineGpuUsableAsync(string engine, int gpuId, CancellationToken ct, bool fullFrame, string? model)
        => await IsEngineGpuUsableAsync(engine, gpuId, ct, fullFrame, model, null).ConfigureAwait(false);

    /// <summary>同上,并把【失败形态】回传给 onFailure(只报最终决定性的那一次,不报每次重试)。
    /// 【为什么需要它】原返回 bool 把失败原因全丢了,调用方只能含糊说"进程退出/空帧/全黑画面/超时"。
    /// 而"初始化即崩"与"出图但无效画面"是两件完全不同的事:前者在 Blackwell 上就是 NVIDIA 的
    /// cooperative-matrix 驱动问题(必须说清楚,否则用户会一直来找我们),后者属引擎并发/渲染
    /// (绝不能甩给驱动)。文案规则见 AlhPro.Core.ProbeDiagnosis(有单测守着这两条约束)。</summary>
    public static async Task<bool> IsEngineGpuUsableAsync(string engine, int gpuId, CancellationToken ct, bool fullFrame, string? model, Action<AlhPro.Core.ProbeFailureKind, string>? onFailure)
    {
        var outcome = await ProbeEngineGpuAsync(engine, gpuId, ct, fullFrame, model).ConfigureAwait(false);
        if (!outcome.Ok) onFailure?.Invoke(outcome.Kind, outcome.Detail);
        return outcome.Ok;
    }

    /// <summary>按【重试档(profile)】编排探测:档位只由 fullFrame 决定(定值在 AlhPro.Core.ProbeRetryPolicy,有单测钉住)。
    /// 【为什么编排在这里,而不是在 EnsureNcnnProbeAsync】同一个函数还被"启动自检挑卡"那一路调用
    /// (fullFrame:false:FindBestWorkingGpuAsync 的挑卡、编号纠正、核显切换),那条路要按自己的档重试
    /// (确定性失败/瞬时超时都 1.5 秒×最多 3 次 —— 旧保险),而生产形态探测按 pipeline 档(仅超时重试一次,退避 3 秒)。
    /// 编排只留这一处 ⇒ 不会出现"内外两层各重试一次"(最坏会变成 4 次全帧探测,每次最长 60 秒)。</summary>
    private static async Task<AlhPro.Core.ProbeRetryOutcome> ProbeEngineGpuAsync(
        string engine, int gpuId, CancellationToken ct, bool fullFrame, string? model)
    {
        var profile = AlhPro.Core.ProbeRetryPolicy.ForFullFrame(fullFrame);
        return await AlhPro.Core.ProbeRetryPolicy.RunAsync(
            profile,
            attemptAsync: (attemptNo, token) => ProbeEngineGpuOnceAsync(engine, gpuId, token, fullFrame, model),
            // 退避里被取消不当成"探测过程异常":此时结论已经定了(失败),按失败返回、由调用方按 ct 收尾。
            backoffAsync: async (ms, token) =>
            {
                try { await Task.Delay(ms, token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            },
            log: AppLogger.Warn,   // 重试决策/结果一律落日志(Warn:这也是诊断包要看的那条线)
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>【做一次】探测:起引擎 → 等它出图 → 按形态分类结果(重试编排在 <see cref="ProbeEngineGpuAsync"/>)。
    /// Kind/Detail 就是失败形态与明细(<see cref="AlhPro.Core.ProbeDiagnosis"/> 据此决定对用户怎么说)。</summary>
    private static async Task<AlhPro.Core.ProbeAttempt> ProbeEngineGpuOnceAsync(
        string engine, int gpuId, CancellationToken ct, bool fullFrame, string? model)
    {
        AlhPro.Core.ProbeFailureKind failKind = AlhPro.Core.ProbeFailureKind.None;
        string failDetail = "";
        void Note(AlhPro.Core.ProbeFailureKind k, string d) { failKind = k; failDetail = d; }
        try
        {
            string? exe = engine switch
            {
                "waifu2x" => FindWaifu2x(),
                "realesrgan" => FindRealESRGAN(),
                AlhPro.Core.RealCugan.EngineName => FindRealCugan(),
                _ => null,
            };
            if (exe == null)
            {
                return new AlhPro.Core.ProbeAttempt(false, AlhPro.Core.ProbeFailureKind.EngineMissing, engine);
            }
            // 生成测试图:fullFrame=false 用 320×240(原 1×1 会假通过:部分引擎能跑 1×1,但在真实帧尺寸上因分块/显存/驱动崩);
            // fullFrame=true 用生产帧尺寸 1080×1920 —— 见下方 overload 的说明。
            var inPng = Path.Combine(EngineService.TempRoot, $"eng_probe_{Guid.NewGuid():N}.png");
            var outPng = Path.Combine(EngineService.TempRoot, $"eng_probe_out_{Guid.NewGuid():N}.png");
            // 【2026-10-15 · 生产帧尺寸探测改成"目录批处理 + 生产参数形态"】
            // 【为什么要换】本探测原来走**单文件**且**不下发 -f**(引擎默认写 PNG),而生产视频超分走的是
            //   `EngineService.UpscaleDirAsync` ⇒ **目录批处理 + `-f jpg`**。真机实测(2026-10-15,RTX 4060 Laptop):
            //   **同一帧、同一个 tile,单文件正常、目录模式却出纯全黑画面(32297B、平均亮度 0)、退出码仍是 0**
            //   (老版 2022 exe `-t 384`;单文件同参数 721632B 正常)。⇒ "单文件探测通过"根本不能推出
            //   "视频那条路能出图" —— 探测必须跑生产真正走的形态,否则"设备可用"是个假结论(设备会被继续用,成片一路黑)。
            // 目录探测与实际批处理共用首轮分块规则，旧版 Real-ESRGAN 保留 auto。
            // 【只放 1 帧】探测时长必须留在 60 秒超时内(x4plus 单帧实测 24.1s,两帧就会撞超时 ⇒ 健康卡被误判不可用);
            //   实测**1 帧的目录批处理就足以复现**上面那个形态差异,不需要更多帧。
            // 【小图档(fullFrame=false)保持单文件原样】它只回答"引擎在这张卡上能不能起来"(挑卡用),
            //   320×240 上单文件/目录/格式三种形态都不复现全黑画面(实测),不动它 = 不动挑卡行为。
            var probeInDir = Path.Combine(EngineService.TempRoot, $"eng_probe_in_{Guid.NewGuid():N}");
            var probeOutDir = Path.Combine(EngineService.TempRoot, $"eng_probe_out_{Guid.NewGuid():N}");
            var probeOutFiles = new List<string>();
            try
            {
                string probeInput = inPng;       // 引擎 -i:fullFrame 传目录(生产形态),小图档传单文件
                string probeOutput = outPng;     // 引擎 -o
                if (fullFrame)
                {
                    // 生产帧尺寸(1080×1920 = 短竖屏视频原生帧):只有够大才复现"小图能过、真实分辨率静默出空帧/全黑画面"。
                    // 三段内容刻意都不黑(上亮/中灰/下中亮):这样"某个 1/3 条带近黑"只可能来自引擎故障,而不是素材本身。
                    // 目录模式要求输入/输出目录都已存在(见 UpscaleDirAsync 的同名注释)。
                    Directory.CreateDirectory(probeInDir);
                    Directory.CreateDirectory(probeOutDir);
                    using (var bmp = new System.Drawing.Bitmap(1080, 1920))
                    {
                        using (var g = System.Drawing.Graphics.FromImage(bmp))
                        {
                            g.Clear(System.Drawing.Color.FromArgb(96, 128, 168));                       // 中 1/3:灰蓝
                            using var b1 = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(238, 236, 228));
                            g.FillRectangle(b1, 0, 0, 1080, 640);                                       // 上 1/3:亮
                            using var b2 = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(150, 158, 140));
                            g.FillRectangle(b2, 0, 1280, 1080, 640);                                    // 下 1/3:中亮
                        }
                        bmp.Save(Path.Combine(probeInDir, "probe_000001.png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                    probeInput = probeInDir;
                    probeOutput = probeOutDir;
                }
                else
                {
                    using (var bmp = new System.Drawing.Bitmap(320, 240))
                    {
                        using (var g = System.Drawing.Graphics.FromImage(bmp))
                        {
                            g.Clear(System.Drawing.Color.Red);
                            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                            g.FillRectangle(brush, 0, 0, 160, 120);   // 有明暗变化,更接近真实帧
                        }
                        bmp.Save(inPng, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                // 引擎参数:fullFrame=false 统一 -s 2(2x 模型,与原口径逐字一致,单文件);
                int probeTile = fullFrame
                    ? AlhPro.Core.RenderPolicy.VideoDirectoryTile(engine, exe, SafeRender.GetVideoTileSize(gpuId)) : 0;
                // fullFrame=true 使用实际目录模式、目标卡分块、当前线程数和 JPG 输出。
                //   与 `UpscaleDirAsync` 的分支逐项对齐(outFormat 在生产视频路径恒为 "jpg",见 VideoService 的两处调用)。
                string args;
                if (fullFrame && engine == "waifu2x")
                {
                    var modelDir = Path.Combine(Path.GetDirectoryName(exe)!, string.IsNullOrEmpty(model) ? "models-cunet" : model);
                    args = $"-i \"{probeInput}\" -o \"{probeOutput}\" -s 2 -n 0 -t {probeTile} -g {gpuId} -m \"{modelDir}\"{SafeRender.GetEngineThreadArgs()} -f jpg";
                }
                else if (fullFrame && engine == AlhPro.Core.RealCugan.EngineName)
                {
                    // 【Real-CUGAN:CLI 与 Real-ESRGAN 不兼容,不能照抄下一行】`-n` 是**降噪档**、`-m` 才是模型目录。
                    // 把它当 realesrgan 拼(`-m <模型目录> -n <模型名>`)会得到一个非法降噪档名 ⇒ 引擎提示错误或按错档跑。
                    args = RealCuganArgs(probeInput, probeOutput, model, gpuId, engineScale: 2, tta: false, tile: probeTile, format: "jpg");
                }
                else if (fullFrame)
                {
                    args = $"-i \"{probeInput}\" -o \"{probeOutput}\" -s 2 -m {AlhPro.Core.EsrganModelDir.For(model)} -n {model ?? "realesrgan-x4plus"} -t {probeTile} -g {gpuId}{SafeRender.GetEngineThreadArgs()} -f jpg";
                }
                else
                {
                    args = $"-i \"{inPng}\" -o \"{outPng}\" -s 2 -g {gpuId}";
                }
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? ".",
                };
                // 【2026-09-24 · 重试判据已下沉到 AlhPro.Core.ProbeRetryPolicy ⇒ 这里只做【一次】尝试】
                // 旧写法两处都与判据冲突,故一并收拢到 Core 的单一判据:
                //   ① 确定性失败(退出码非 0 / 无产出 / 空产出 / 无效画面)在流水线档不再重试 ——
                //      这些形态是确定性的(引擎已经退出、或已经交出结果,每次都会重现),重试只是把等待拉长;
                //      但在【小图活性检查档】仍然退避 1.5 秒、最多 3 次(挑卡路径的旧保险,见 Core 的 profile 注释);
                //   ② 超时(真 hang)不再当场判死 —— 真机踩过(2026-09-22 22:22 realesrgan GPU(0) 60 秒无响应
                //      被强杀 ⇒ 该引擎/该模型当天全程走 ONNX),而重模型本身就可能跑数十秒 ⇒ 健康卡会被一次瞬时超时判死。
                // 现在:要不要再试一次、试几次、退避多久,全由 ProbeRetryPolicy 按【档位】决定;
                // 档位由调用方传进来的 fullFrame 选(见 ProbeEngineGpuAsync),这里只管"做一次 + 报形态"。
                if (File.Exists(outPng)) { try { File.Delete(outPng); } catch { } }
                using var p = App.ActiveProcesses.Start(psi);
                if (p == null)
                {
                    AppLogger.Warn($"[探测] 引擎 {engine} GPU(-g {gpuId})启动失败(进程为空)");
                    return new AlhPro.Core.ProbeAttempt(false, AlhPro.Core.ProbeFailureKind.StartupFailed,
                        "进程为空(引擎未启动起来)");
                }
                // 【2026-10-31 · 真实故障修复】上面 RedirectStandardOutput/Error 之后**必须排空这两条流**:
                // 引擎(尤其 Real-CUGAN)即使不加 -v 也会逐层打印 [done-vk]/[fwd-vk]/[vkex] 数百行;
                // Windows 匿名管道缓冲很小(几 KB),父进程只重定向不读 ⇒ 子进程写满即阻塞在 WriteFile 上,
                // 表现为"探测器几十秒一个字节都没有 → 被当 hang 杀掉"。真机证据(RTX 5070 Ti,2026-10-31 诊断包):
                // realcugan 每次都在 60 秒上限被强杀,而同一台机器的 realesrgan/waifu2x/RIFE 探测全部通过 ——
                // 差别只在输出量。本机复现:同参数、同一 exe,控制台直跑 2.6 秒出图;改成"重定向但不读"⇒ 70 秒不退出。
                // 顺带把尾部留作证据:以前超时日志里一行引擎输出都没有,根本判不了是谁的问题。
                var drainOutTask = DrainTailAsync(p.StandardOutput);
                var drainErrTask = DrainTailAsync(p.StandardError);
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // 探测超时:小图 15 秒(旧 5 秒对"冷启动慢的 ncnn 卡"会误报 hang,如 4060 首次加载 Vulkan 要 >5s);
                // 【生产帧尺寸探测必须给足 60 秒】实测(4060,1080×1920,-s 2):waifu2x-cunet 1.6s、
                // realesrgan-animevideov3 1.7s,但【realesrgan-x4plus 要 24.1s】—— 30 秒余量对重模型太紧,
                // 慢卡上会把能用的设备误判"不可用"→ 永久推回 ONNX(假失败代价很大:5060 上 ONNX 落 CPU 是 8 秒/帧)。
                // 【超时之后怎么办】本函数不自己决定:如实报 Hang,由 ProbeRetryPolicy 判"退避后再试一次"还是"到此为止"。
                int probeTimeoutSec = fullFrame ? 60 : 15;
                waitCts.CancelAfter(TimeSpan.FromSeconds(probeTimeoutSec));
                try
                {
                    await p.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    // 【失败形态分类,决定对用户怎么说】
                    // 退出码非 0 = 初始化/运行期进程退出(0xC0000005 访问违例是驱动问题的典型特征);
                    // 退出码 0 但无产出/产出 0 字节 = 静默失败;产出非空但近黑 = 无效画面(另一类问题)。
                    // 产出文件:fullFrame 走**目录模式** ⇒ 产出在 probeOutDir 里(引擎还会改名:带 alpha 的 PNG 直出 JPG
                    // 时写成 "xxx.jpg.png",见 EnsureFinalOutput 的注释),所以这里按目录枚举、不看固定文件名。
                    if (fullFrame)
                    {
                        try
                        {
                            probeOutFiles = Directory.Exists(probeOutDir)
                                ? EnumerateImageFiles(probeOutDir).ToList()
                                : new List<string>();
                        }
                        catch { probeOutFiles = new List<string>(); }
                    }
                    else if (File.Exists(outPng))
                    {
                        probeOutFiles = new List<string> { outPng };
                    }
                    var nonEmptyOut = new List<string>();
                    foreach (var f in probeOutFiles)
                    {
                        try { if (new FileInfo(f).Length > 0) nonEmptyOut.Add(f); } catch { }
                    }
                    if (p.ExitCode != 0)
                        Note(AlhPro.Core.ProbeFailureKind.CrashExitCode, $"exit=0x{p.ExitCode:X8}");
                    else if (probeOutFiles.Count == 0)
                        Note(AlhPro.Core.ProbeFailureKind.NoOutput,
                            fullFrame ? "退出码 0 但输出目录里没有任何帧图" : "退出码 0 但无产出文件");
                    else if (nonEmptyOut.Count == 0)
                        Note(AlhPro.Core.ProbeFailureKind.EmptyOutput, "产出文件 0 字节");
                    else
                        Note(AlhPro.Core.ProbeFailureKind.DefectiveFrame, "产出非空,但判为无效帧(近黑/带状近黑)");
                    // 判定:退出码 0 且至少有一帧非空产出(引擎正常出图)
                    bool ok = p.ExitCode == 0 && nonEmptyOut.Count > 0;
                    // 【全黑画面自检】引擎输出存在但全黑/带状黑(静默全黑画面 问题,如旧 ncnn 在部分驱动上)→ 该设备视为不可用,
                    // 立即改用其它卡/ONNX;否则全黑画面设备会被误判"可用",后续补帧/超分一路黑。
                    // 判据 = FrameInspect.IsDefectiveFrame(整帧近黑【或】任一 1/3 主条带近黑)——
                    // 带状黑("下 2/3 全黑、上 1/3 正常")也拦得住,不是只查整帧全黑。
                    // 【为什么逐帧判】(2026-10-15)目录模式实测会出现"同批里好帧与全黑画面混排、退出码 0"
                    // (老版 2022 exe `-t 384`)⇒ 只判"第一张产出"会漏;这里对**每一张非空产出**判。
                    // 【2026-09-27】事后判黑已按作者要求删除(作者反馈:黑色转场内容被误判 ⇒ 转 ONNX 跑的超级慢);
                    // 这里是**事前探测**,保留(探测输入是程序自造图,见上面的生成段,不依赖用户素材)。
                    if (ok)
                    {
                        foreach (var f in nonEmptyOut)
                        {
                            try { if (IsBlackProbeOutput(f)) { ok = false; break; } } catch { }
                        }
                    }
                    if (ok)
                    {
                        AppLogger.Info($"[探测] 引擎 {engine} GPU(-g {gpuId})可用(" +
                            (fullFrame ? "生产形态:目录批处理 + -f jpg + 生产帧尺寸 1080×1920 逐帧出图,非黑/非带状黑" : "320×240 小图出图,非黑") + ")");
                        return new AlhPro.Core.ProbeAttempt(true, AlhPro.Core.ProbeFailureKind.None, "probe ok");
                    }
                    AppLogger.Warn($"[探测] 引擎 {engine} GPU(-g {gpuId})探测不可用({AlhPro.Core.ProbeDiagnosis.ShortName(failKind)}"
                        + (failDetail.Length > 0 ? ";" + failDetail : "")
                        + ")→ 要不要再试一次由 AlhPro.Core.ProbeRetryPolicy 判据决定");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 超时(疑似 hang):杀进程 + 如实报 Hang;重试与否交给 ProbeRetryPolicy(见上面的说明)
                    AppLogger.Warn($"[探测] 引擎 {engine} GPU(-g {gpuId}) {probeTimeoutSec} 秒无响应(疑似 hang)" +
                        (fullFrame ? "(探测用 1080×1920 生产帧尺寸:重模型本身也可能跑数十秒,健康卡也可能被这一次误判)" : "") +
                        "——已终止本次探测");
                    try { p.Kill(entireProcessTree: true); } catch { }
                    Note(AlhPro.Core.ProbeFailureKind.Hang, $"{probeTimeoutSec} 秒无响应");
                    // 【为什么要把尾部打出来】以前超时只写"无响应",用户和我们都无从判断到底是真挂死、
                    // 还是父进程没排空管道把子进程堵住(2026-10-31 的 Real-CUGAN 就是后者)。
                    // 现在:有输出 ⇒ 引擎在跑、只是慢;一个字节都没有 ⇒ 要么卡在初始化,要么就是管道堵死。
                    string hungTail = await DrainTailTextAsync(drainOutTask, drainErrTask).ConfigureAwait(false);
                    if (hungTail.Length > 0)
                        AppLogger.Warn("[探测] 引擎被杀前的最后输出(尾部):" + hungTail);
                    else
                        AppLogger.Warn("[探测] 引擎被杀前一个字节输出都没有(没有任何 [done-vk]/[fwd-vk] 进度行)");
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    throw;
                }
                // 只报"这一次"的形态;要不要再试一次、退避多久由 ProbeEngineGpuAsync 按档位编排
                return new AlhPro.Core.ProbeAttempt(false, failKind, failDetail);
            }
            finally
            {
                try { File.Delete(inPng); } catch { }
                try { File.Delete(outPng); } catch { }
                // 目录模式的探测目录(可能带引擎写出的帧:实测单帧 2x ≈0.9MB JPG)
                try { if (Directory.Exists(probeInDir)) Directory.Delete(probeInDir, true); } catch { }
                try { if (Directory.Exists(probeOutDir)) Directory.Delete(probeOutDir, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            // 【2026-09-27 · E1】这句原来写"探测异常(按不可用)" —— 但这条异常意味着**探测没跑完**
            // (取消时抛出的 OperationCanceledException 也会落到这里),而"没跑完"不构成任何对这张卡的结论。
            // 1355 诊断包里就是这句"按不可用"与下一行"因取消未落盘结论"自相矛盾,用户读到的只有前面那句。
            // ⚠ 措辞不要在这里自己拼:统一口径只有一处(AlhPro.Core.NcnnProbeWording),
            //   "没跑完 ⇒ 不落盘 + 未测通"那两句由 EnsureNcnnProbeAsync 的闸门统一写(它拿得到 outcome)。
            AppLogger.Warn($"[探测] 引擎 {engine} GPU 探测过程异常({ex.Message})—— 这次没跑完,交给上层按「未测通」收尾"
                + (ct.IsCancellationRequested ? "(任务已取消)" : ""));
            return new AlhPro.Core.ProbeAttempt(false, AlhPro.Core.ProbeFailureKind.StartupFailed,
                "探测过程异常:" + ex.Message);
        }
    }

    /// <summary>探测 RIFE 补帧引擎能否用 GPU(-g)插出一帧(2 帧输入→1 帧中间帧)。
    /// 用途:补帧开始前实测(50 系/AMD/Intel 等:RIFE 可能静默 hang,不出图也不提示——
    /// 不预检用户只能白等 8 分钟看门狗)。失败返回 false,调用方改用 CPU。
    /// 注意:RIFE 单对模式(-0 -1 -o)而非目录模式(目录模式需 ≥2 帧输入,探测用单对最快)。</summary>
    public static async Task<bool> IsRifeGpuUsableAsync(string rifeExe, string model, int gpuId, CancellationToken ct)
        => await IsRifeGpuUsableAsync(rifeExe, model, gpuId, ct, null).ConfigureAwait(false);

    /// <summary>同上,并回传失败形态 —— 理由同 IsEngineGpuUsableAsync:调用方要按形态说话
    /// (初始化即崩 ≠ 出图但无效画面;前者在 Blackwell 上是 NVIDIA 驱动问题,后者不许甩给驱动)。
    /// <param name="frameW"/><param name="frameH">探测用的帧尺寸。默认 320×240(给不掌握视频尺寸的调用方兜底);
    /// 【为什么必须能传生产尺寸】实测过的漏检形态正是"小图能跑、真分辨率上崩/静默出无效画面":320×240 只占
    /// 1080p 的 1/27 像素、4K 的 1/108,显存与着色器分块压力都差一个量级 —— 在小图上探测通过,不等于真帧上能跑。
    /// 视频路径知道源分辨率,就必须按源分辨率探(见 VideoService 调用处)。</summary>
    public static async Task<bool> IsRifeGpuUsableAsync(string rifeExe, string model, int gpuId, CancellationToken ct, Action<AlhPro.Core.ProbeFailureKind, string>? onFailure, int frameW = 320, int frameH = 240)
    {
        AlhPro.Core.ProbeFailureKind failKind = AlhPro.Core.ProbeFailureKind.None;
        string failDetail = "";
        void Note(AlhPro.Core.ProbeFailureKind k, string d) { failKind = k; failDetail = d; }
        try
        {
            if (gpuId < 0 || rifeExe == null)
            {
                onFailure?.Invoke(AlhPro.Core.ProbeFailureKind.EngineMissing, "未指定补帧引擎或选了 CPU");
                return false;
            }
            // 尺寸兜底:调用方可能传来 0/负数(分辨率未探到)或极端值,夹到合理范围,免得探测本身成为故障源。
            int pw = Math.Clamp(frameW <= 0 ? 320 : frameW, 64, 8192);
            int ph = Math.Clamp(frameH <= 0 ? 240 : frameH, 64, 8192);
            var tmp = Path.Combine(EngineService.TempRoot, $"rife_probe_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmp);
            var a = Path.Combine(tmp, "a.png");
            var b = Path.Combine(tmp, "b.png");
            var o = Path.Combine(tmp, "out.png");
            try
            {
                // 【探测输入:水平渐变 + 同一渐变右移 2 像素】(2026 换,原来的是"纯全黑画面 → 纯纯白画面"硬切)
                // 【为什么必须换】黑→白硬切对光流是【病态输入】:没有真实运动、只有内容突变,正确输出该是什么
                //  没有定义。实测(本机 RTX 4060 Laptop / rife-v4.6,新老两代引擎一致)那种输入下"中间帧"均值
                //  在 320×240 上只有 2.4(近黑!)、1080p 74.4、4K 90.3 —— 随分辨率乱变。于是旧探测只能查
                //  "通道是否均衡",任何"出全黑画面/出糊帧"的损坏都查不出来(本次要堵的盲区)。
                // 换成"渐变 + 右移 2 像素"(=真实的小位移)后,正确输出有确定预期:均值≈两输入均值、
                //  方差≈输入方差。实测 13 个模型 × 新老两代引擎:均值偏差 ≤0.24、方差比 1.00(见 _qa/rifeprobe)。
                // 【必须显式指定 Format24bppRgb —— 这里踩过坑】`new Bitmap(w,h)` 默认是 32bppArgb(带 alpha),
                //  而该引擎的前端对带 alpha 的 PNG 会读错通道:实测同一对渐变图,24bpp 进 → 出帧均值 126.70、
                //  方差 5410(与输入 127.00/5424 一致);换成 32bpp 进 → 出帧直接变成乱码(横剖面 32/158/186/54…
                //  不再是渐变)、均值 158.96、方差 2120。这不是引擎故障,是"喂了它不认的像素格式";
                //  生产帧全是 JPG(拆帧就是 JPG)与 24bpp PNG,所以生产不受影响 —— 但探测图必须与生产同格式,
                //  否则探测会把自己的图当成引擎故障、把可用设备误判成不可用(第一次跑就踩到,日志里是"亮度不对")。
                var px = System.Drawing.Imaging.PixelFormat.Format24bppRgb;
                using (var bmp = new System.Drawing.Bitmap(pw, ph, px))
                {
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                    using (var br = new System.Drawing.Drawing2D.LinearGradientBrush(
                               new System.Drawing.Rectangle(0, 0, pw, ph), System.Drawing.Color.Black, System.Drawing.Color.White, 0f))
                        g.FillRectangle(br, 0, 0, pw, ph);
                    bmp.Save(a, System.Drawing.Imaging.ImageFormat.Png);
                    using var shifted = new System.Drawing.Bitmap(pw, ph, px);
                    using (var g2 = System.Drawing.Graphics.FromImage(shifted))
                    {
                        g2.Clear(System.Drawing.Color.Black);   // 左边缘那 2 列:渐变左端本来就是纯黑,无缝
                        g2.DrawImage(bmp, new System.Drawing.Rectangle(2, 0, pw, ph));
                    }
                    shifted.Save(b, System.Drawing.Imaging.ImageFormat.Png);
                }
                // 【放宽+重试】原 5 秒超时对首次运行(编译着色器)太紧,正常独显被误判→整段补帧被切 ONNX/CPU。
                // 改 10 秒起步;失败再重试一次(再失败才判不可用),避免瞬时抽风误判。
                // 【超时按面积给】实测(RTX 4060 Laptop,rife-v4.6 单对插值):320×240 冷启动 8.3s、热 1.5s;
                // 1080p 1.4~3.0s;4K 2.8~4.4s;最重的 rife-anime/rife 系在 1080p 上热态也要 10s 上下。
                // ≥1080p 给 25 秒(2 倍余量);<1080p 给 15 秒(冷启动 8.3s 的 1.8 倍)。
                // 25 秒仍远小于 8 分钟看门狗 —— 宁可多等一次(结论会缓存),也不要"探测误判 → 整段补帧被切走"。
                int timeoutSec = (long)pw * ph >= 1920L * 1080 ? 25 : 15;
                var psi = new ProcessStartInfo
                {
                    FileName = rifeExe,
                    Arguments = $"-0 \"{a}\" -1 \"{b}\" -o \"{o}\" -m {model} -g {gpuId}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(rifeExe) ?? ".",
                };
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try { if (File.Exists(o)) File.Delete(o); } catch { }
                    using var p = App.ActiveProcesses.Start(psi);
                    if (p == null) { onFailure?.Invoke(AlhPro.Core.ProbeFailureKind.StartupFailed, "进程为空"); return false; }
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    // 同超分探测:重定向了就必须读走,否则引擎输出写满管道会被堵死(RIFE 输出量小,但没理由留同一个坑)
                    var rfOutTask = DrainTailAsync(p.StandardOutput);
                    var rfErrTask = DrainTailAsync(p.StandardError);
                    try
                    {
                        await p.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                        // 失败形态分类(同超分探测):非零退出 = 进程退出;退出 0 无产出/空产出 = 静默失败
                        if (p.ExitCode != 0)
                            Note(AlhPro.Core.ProbeFailureKind.CrashExitCode, $"exit=0x{p.ExitCode:X8}");
                        else if (!File.Exists(o))
                            Note(AlhPro.Core.ProbeFailureKind.NoOutput, "退出码 0 但无产出");
                        else if (new FileInfo(o).Length == 0)
                            Note(AlhPro.Core.ProbeFailureKind.EmptyOutput, "产出 0 字节");
                        bool ok = p.ExitCode == 0 && File.Exists(o) && new FileInfo(o).Length > 0;
                        // 出帧 ≠ 出对帧:某些设备(真机:D3D12 转译层)exit 0 且出图,但插值结果是整帧红噪点;
                        // 还有"根本没插、把输入帧抄回来"(全黑/全纯白画面)—— 三判据一起看,见 ProbeOutputIsSane。
                        if (ok && !ProbeOutputIsSane(o, a, b, out var why))
                        {
                            AppLogger.Warn($"[探测] RIFE {model} GPU(-g {gpuId})出帧但无效画面({why})——按不可用处理");
                            Note(AlhPro.Core.ProbeFailureKind.DefectiveFrame, "出帧但无效画面:" + why);
                            ok = false;
                        }
                        if (ok)
                        {
                            AppLogger.Info($"[探测] RIFE {model} GPU(-g {gpuId})可用({pw}×{ph} 出帧,耗时远低于 {timeoutSec} 秒上限)");
                            return true;
                        }
                        AppLogger.Warn($"[探测] RIFE {model} GPU(-g {gpuId})第 {attempt} 次不可用(exit={p.ExitCode}/无输出)" + (attempt < 2 ? ",重试一次..." : "——将自动改用 CPU/ONNX 补帧"));
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        AppLogger.Warn($"[探测] RIFE {model} GPU(-g {gpuId}) {timeoutSec} 秒无响应(疑似 hang),按不可用处理");
                        try { p.Kill(entireProcessTree: true); } catch { }
                        string rfTail = await DrainTailTextAsync(rfOutTask, rfErrTask).ConfigureAwait(false);
                        if (rfTail.Length > 0) AppLogger.Warn("[探测] RIFE 被杀前的最后输出(尾部):" + rfTail);
                        onFailure?.Invoke(AlhPro.Core.ProbeFailureKind.Hang, $"{timeoutSec} 秒无响应");
                        return false;   // 超时=真 hang,不重试(重试只会再白等一个超时);仅快速失败(非超时)才走重试
                    }
                    catch (OperationCanceledException)
                    {
                        try { p.Kill(entireProcessTree: true); } catch { }
                        throw;
                    }
                }
                onFailure?.Invoke(failKind, failDetail);
                return false;
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            // 【2026-09-28 · t58 L3】与超分探测同口径:这条异常意味着**探测没跑完**(取消时抛出的
            // OperationCanceledException 也会落到这里),不构成任何对这张卡的结论 —— 不再写"按不可用"。
            AppLogger.Warn($"[探测] RIFE GPU 探测过程异常({ex.Message})—— 这次没跑完,交给上层按「未测通」收尾"
                + (ct.IsCancellationRequested ? "(任务已取消)" : ""));
            onFailure?.Invoke(AlhPro.Core.ProbeFailureKind.StartupFailed, "探测过程异常:" + ex.Message);
            return false;
        }
    }

    /// <summary>探测帧健全性:输入是"水平渐变 + 同一渐变右移 2 像素"两帧,正确插值结果必然
    /// 【均值≈两输入均值、方差≈输入方差、三通道均衡、不是近黑/带状近黑】。
    /// 【四判据,任一不过 = "出帧但无效画面"】(2026 扩充;旧版只查通道均衡,实测有两个盲区)
    ///  ①通道均衡 <see cref="AlhPro.Core.DeviceRouting.IsAchromatic"/>:抓"D3D12 转译层整帧红噪点";
    ///  ②非无效帧 <see cref="AlhPro.Core.FrameInspect.IsDefectiveFrame"/>(整帧 ≥95% 近黑【或】任一 1/3 主条带
    ///    ≥95% 近黑):抓"整帧黑"与"下半 2/3 黑"的条带损坏(近全黑画面三通道极差是 0,①对它完全无感);
    ///  ③均值对得上 <see cref="AlhPro.Core.DeviceRouting.InterpProbeMeanTolerance"/>:抓"输出与正确结果亮度
    ///    根本不是一回事"(全黑画面、纯白画面、亮度被拉平);
    ///  ④结构没被抹平 <see cref="AlhPro.Core.DeviceRouting.InterpProbeStructureRatio"/>:抓"均值对得上、
    ///    通道也均衡,但整帧被抹成一块平的"(任何常数灰帧)。①②③都抓不到它,只有方差能。
    /// 【口径】三张图的像素都按 <see cref="AlhPro.Core.FrameInspect.ForEachSample"/> 的同一采样网格取,
    /// 与 ②的条带几何严格一致;预期值由输入帧自己算出来(不写死 127),换探测输入也不用改判据。
    /// 【读图异常时放行(返回 true)】宁可放过,不因探测代码的问题把可用设备判死 —— 与旧实现同口径。
    /// reason 只在返回 false 时有意义,用于写日志/诊断包(说清是哪一条判据不过)。</summary>
    private static bool ProbeOutputIsSane(string outPng, string inAPng, string inBPng, out string reason)
    {
        reason = "";
        if (!SamplePngStats(outPng, out double omR, out double omG, out double omB, out double oVar,
                out var oSum, out int oN, out int w, out int h)) return true;
        if (oN <= 0) return true;

        if (!AlhPro.Core.DeviceRouting.IsAchromatic(omR, omG, omB))
        {
            reason = $"颜色损坏(应出灰阶却通道失衡 R{omR:0.#}/G{omG:0.#}/B{omB:0.#})";
            return false;
        }
        if (AlhPro.Core.FrameInspect.IsDefectiveFrame(oSum, oN, w, h))
        {
            reason = "无效帧(近黑/带状近黑)";
            return false;
        }
        // 预期值 = 两个输入帧自己的均值/方差。读不到输入帧(异常)就跳过 ③④ —— 只留"不误杀"的那两条。
        if (SamplePngStats(inAPng, out double amR, out double amG, out double amB, out double aVar,
                out _, out int aN, out _, out _) && aN > 0 &&
            SamplePngStats(inBPng, out double bmR, out double bmG, out double bmB, out double bVar,
                out _, out int bN, out _, out _) && bN > 0)
        {
            double expMean = ((amR + amG + amB) + (bmR + bmG + bmB)) / 6.0;
            double expVar = (aVar + bVar) / 2.0;
            if (!AlhPro.Core.DeviceRouting.IsPlausibleInterpOf(omR, omG, omB, oVar, expMean, expVar))
            {
                double oMean = (omR + omG + omB) / 3.0;
                reason = Math.Abs(oMean - expMean) > AlhPro.Core.DeviceRouting.InterpProbeMeanTolerance
                    ? $"亮度不对(均值 {oMean:0.#},正确结果应≈{expMean:0.#})"
                    : $"画面被抹平(方差 {oVar:0.#},输入方差 {expVar:0.#} —— 插值结果不该是一块平的)";
                return false;
            }
        }
        return true;
    }

    /// <summary>把一张 PNG 按 <see cref="AlhPro.Core.FrameInspect.ForEachSample"/> 的采样网格读成统计量:
    /// 三通道均值、全部通道样本的方差、以及每采样点的 RGB 和(给 IsDefectiveFrame 的条带判定用)。
    /// 读图/解码失败返回 false(调用方按"拿不准就放过"处理)。
    /// 【为什么采样而不是逐像素全扫】判定逻辑(均值/方差/条带比例)在采样口径下等价,而 4K 从 830 万像素
    /// 降到约 1800 个采样点;三张图加起来仍是毫秒级。采样网格与 FrameInspect 共用,不会与条带几何错位。</summary>
    private static bool SamplePngStats(string png,
        out double meanR, out double meanG, out double meanB, out double variance,
        out int[] sumRgb, out int count, out int width, out int height)
    {
        meanR = meanG = meanB = variance = 0;
        sumRgb = Array.Empty<int>();
        count = 0; width = 0; height = 0;
        try
        {
            using var bmp = new System.Drawing.Bitmap(png);
            width = bmp.Width; height = bmp.Height;
            if (width <= 0 || height <= 0) return false;
            AlhPro.Core.FrameInspect.SampleGrid(width, height, out int rows, out int cols);
            if (rows <= 0 || cols <= 0) return false;
            // 【必须是局部数组】下面要在 lambda 里写它,而 out 参数不允许在匿名方法中使用(CS1628)。
            var sums = new int[rows * cols];

            var rect = new System.Drawing.Rectangle(0, 0, width, height);
            var d = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            long sr = 0, sg = 0, sb = 0, sq = 0;
            int n = 0;
            try
            {
                var scan = d.Scan0;
                int stride = d.Stride;
                // 24bpp 字节序 BGR;采样点由 ForEachSample 给出,与 SampleGrid 同几何。
                AlhPro.Core.FrameInspect.ForEachSample(width, height, (x, y) =>
                {
                    int off = y * stride + x * 3;
                    int b = System.Runtime.InteropServices.Marshal.ReadByte(scan, off);
                    int g = System.Runtime.InteropServices.Marshal.ReadByte(scan, off + 1);
                    int r = System.Runtime.InteropServices.Marshal.ReadByte(scan, off + 2);
                    sb += b; sg += g; sr += r;
                    if (n < sums.Length) sums[n] = r + g + b;
                    sq += (long)r * r + (long)g * g + (long)b * b;
                    n++;
                });
            }
            finally { bmp.UnlockBits(d); }
            if (n <= 0) return false;
            count = n;
            sumRgb = sums;
            meanR = (double)sr / n; meanG = (double)sg / n; meanB = (double)sb / n;
            double m1 = (meanR + meanG + meanB) / 3.0;
            double m2 = (double)sq / (3.0 * n);
            variance = Math.Max(0, m2 - m1 * m1);
            return true;
        }
        catch { return false; }
    }

    /// <summary>运行引擎命令;若命令使用 GPU(-g ≥0)且启动失败(如新显卡 RTX 50 系与 ncnn-vulkan
    /// 兼容问题 "invalid gpu device"),按降级链重算:当前 GPU → 其他 GPU(引擎自检过的,尊重用户
    /// 主动选的卡;绝不给"选了 GPU1 却只降 CPU"这种无视其他卡的处理)→ CPU。失败不再直接中断任务。
    /// CPU(-g -1)模式在这批引擎二进制上也有进程退出风险(实测 waifu2x 20250915 CPU 模式 exit -1073741819),
    /// 故 CPU 失败时反向再试 GPU 0,双路都死才报带指引的错误。</summary>
    private static async Task RunEngFallbackGpuAsync(string exe, string args,
        IProgress<(int pct, string msg)>? progress, CancellationToken ct,
        string stage = "", int totalFrames = 0, string? watchDir = null,
        int watchBase = 0, int watchGlobalTotal = 0, int pctLo = 0, int pctHi = 0,
        Action<double>? onEngineReady = null, int minSafeTile = 0)
    {
        bool usesGpu = System.Text.RegularExpressions.Regex.IsMatch(args, @"-g\s+[0-9]+");
        string runArgs = args;
        bool skippedBrokenCpu = false;
        int fallbackGpuId = Math.Max(0, GpuInfo.GetRecommendedEngineId());
        // CPU(-g -1)本会话已确认进程退出(exit -1073741819):直接改用推荐 GPU 重算,不再尝试 CPU,避免反复进程退出拖慢/停住
        if (!usesGpu && _ncnnCpuBroken)
        {
            skippedBrokenCpu = true;
            runArgs = System.Text.RegularExpressions.Regex.Replace(args, @"-g\s+-?\d+", $"-g {fallbackGpuId}");
            AppLogger.Info($"⚠ 本会话已确认 ncnn CPU(-g -1)模式进程退出,跳过 CPU,自动改用 GPU {fallbackGpuId}({GpuName(fallbackGpuId)}) 重算");
            progress?.Report((0, $"⚠ ncnn CPU 模式进程退出,自动改用 GPU {fallbackGpuId}({GpuName(fallbackGpuId)}) 重算..."));
        }
        try
        {
            await RunAsync(exe, runArgs, progress, ct, stage, totalFrames, watchDir, watchBase, watchGlobalTotal, pctLo, pctHi, onEngineReady).ConfigureAwait(false);
            return;
        }
        catch (InvalidOperationException ex) when (!usesGpu)
        {
            // 若上面因 _ncnnCpuBroken 已直接切到 GPU 运行仍失败，不再把本次 GPU 失败当成 CPU 失败再重复跑同一张卡
            if (skippedBrokenCpu)
            {
                throw new InvalidOperationException(
                    $"超分引擎在 GPU 和 CPU 模式都没能跑起来(exit {ExtractExit(ex.Message)}):\n" +
                    "常见原因:显卡驱动异常、显存被其它程序占满、或引擎与本机显卡不兼容。\n" +
                    "建议:①关掉占显存的程序后重试;" +
                    "②换用 **Real-ESRGAN** 引擎(视频页 / 图片页都有这个档位,它另有 ONNX 稳定路线);" +
                    "③动漫素材可改选 Real-CUGAN(线条/平涂更干净,注意它只能跑显卡);" +
                    "④还不行就点「导出诊断包」发给我们 —— 里面有引擎的真实退出码与显卡信息,比猜准。" +
                    $"\n--\n{ex.Message}");
            }
            // CPU(-g -1)初始模式:这批 ncnn 引擎的 CPU 模式有 问题(实测 waifu2x 20250915
            // -g -1 直接 exit -1073741819 内存访问违规)→ 反向试推荐 GPU,再失败抛指引异常
            // 闩锁只在"引擎二进制自身进程退出"时置位:退出码落在 NTSTATUS 0xC0000000 段(表现为 ≤ -1073741824)
            // 才是访问违规/堆损坏一类进程退出。原先任何 InvalidOperationException 都置位——磁盘满、看门狗判死、
            // 命令行写错全算,之后整个会话把用户【主动选的 CPU】悄悄改写成 -g 0;在"GPU 才是坏件"的机器上
            // 正好反了,还把真实错误(如磁盘满)掩盖成"CPU 模式进程退出"。本次调用内仍照常重试 GPU。
            // 【修正阈值方向】进程退出码 0xC0000005 = -1073741819 > -1073741824,原先 `<=` 永不匹配 → 闩锁永不生效。
            // NTSTATUS 0xC0000000~0xFFFFFFFF 区段的进程退出码作为有符号 long 落在 [-1073741824, -1],因此用 `>= -1073741824L`(且为负)。
            if (long.TryParse(ExtractExit(ex.Message), out var exitCodeNum)
                && exitCodeNum < 0 && exitCodeNum >= -1073741824L)
                _ncnnCpuBroken = true;   // 记录本会话 CPU 进程退出,后续跳过 CPU
            string head = ex.Message.Split('\n')[0];
            if (head.Length > 90) head = head[..90];
            string gpuName = GpuName(fallbackGpuId);
            AppLogger.Info($"⚠ CPU 模式不可用(引擎 CPU 路径偶发: {head})——自动改用 GPU {fallbackGpuId}({gpuName}) 重算");
            progress?.Report((0, $"⚠ CPU 模式不可用,自动改用 GPU {fallbackGpuId}({gpuName}) 重算(更快更稳)..."));
            var gpuArgs = System.Text.RegularExpressions.Regex.Replace(args, @"-g\s+-?\d+", $"-g {fallbackGpuId}");
            try
            {
                await RunAsync(exe, gpuArgs, progress, ct, stage, totalFrames, watchDir, watchBase, watchGlobalTotal, pctLo, pctHi, onEngineReady).ConfigureAwait(false);
            }
            catch (InvalidOperationException gpuEx)
            {
                // 【2026-09-25 话术校准:这是两页共用的兜底分支 ⇒ 建议必须"页面无关且真的做得到"】
                // 【2026-11-15 再校准】waifu2x 现在**任何页面都不能当超分模型选**:视频页 2026-09-25 删,
                // 图片页动漫档 2026-11-01 换成 Real-CUGAN,它只剩"降噪"用途(照片模式预处理降噪、抠图前降噪)。
                // 所以失败文案里不许再出现"改用 waifu2x"——那是让用户去找一个不存在的档位。
                // 出路只写存在的:Real-ESRGAN(两页都有) / Real-CUGAN(动漫)。
                throw new InvalidOperationException(
                    $"超分引擎在 GPU 和 CPU 模式都没能跑起来(exit {ExtractExit(gpuEx.Message)}):\n" +
                    // 【2026-11-15 话术校准】这里原来写"多半是引擎版本与显卡不兼容(如 RTX 50 系 + 旧版 ncnn-vulkan)"
                    // 且建议"换官方新版兼容 50 系" —— 我们随包发的就是 2026 重编版,50 系用户看到这句会以为自己在跑
                    // 旧引擎,把时间花在换引擎/换驱动上。原因未知时只说"没能跑起来",把方向交给诊断包。
                    "常见原因:显卡驱动异常、显存被其它程序占满、或引擎与本机显卡不兼容。\n" +
                    "建议:①关掉占显存的程序后重试;" +
                    "②换用 **Real-ESRGAN** 引擎(视频页 / 图片页都有这个档位,它另有 ONNX 稳定路线);" +
                    "③动漫素材可改选 Real-CUGAN(线条/平涂更干净,注意它只能跑显卡);" +
                    "④还不行就点「导出诊断包」发给我们 —— 里面有引擎的真实退出码与显卡信息,比猜准。" +
                    $"\n--\n{gpuEx.Message}");
            }
        }
        catch (InvalidOperationException ex)
        {
            // GPU 初始模式:按原降级链 当前GPU → 其他GPU → CPU,CPU 也崩则反向试 GPU0
            string head = ex.Message.Split('\n')[0];
            if (head.Length > 90) head = head[..90];

            // 【失败反复重试 2~3 次再降级(不轻易掉)】同一条 GPU 命令(同参数/同设备)重跑多次:
            // 瞬时驱动抽风/编译着色器/显存短暂被占,重试能救回;全部失败才走下方降级链。
            // 只在 GPU 初始模式重试(_gpuRetryDepth 防递归),CPU 模式(-g -1)不重试(已知会退出)。
            const int GpuRetryTimes = 3;
            int retriedTimes = 0;
            if (Interlocked.CompareExchange(ref _gpuRetryDepth, 0, 0) == 0)
            {
                Interlocked.Increment(ref _gpuRetryDepth);
                try
                {
                    for (int r = 1; r <= GpuRetryTimes && !ct.IsCancellationRequested; r++)
                    {
                        AppLogger.Info($"⚠ GPU 引擎失败({head}),同设备重试 {r}/{GpuRetryTimes} 次,仍失败才降级...");
                        progress?.Report((0, $"⚠ GPU 引擎失败,重试 {r}/{GpuRetryTimes} 次(仍失败才降级)..."));
                        try
                        {
                            await RunAsync(exe, args, progress, ct, stage, totalFrames, watchDir, watchBase, watchGlobalTotal, pctLo, pctHi, onEngineReady).ConfigureAwait(false);
                            return;
                        }
                        catch (InvalidOperationException retryEx)
                        {
                            string head2 = retryEx.Message.Split('\n')[0];
                            if (head2.Length > 90) head2 = head2[..90];
                            head = head2;   // 用最新错误走下方降级
                            retriedTimes = r;
                            AppLogger.Warn($"⚠ GPU 重试 {r}/{GpuRetryTimes} 仍失败({head2})" + (r < GpuRetryTimes ? ",继续重试..." : ",走降级链(不自动转CPU)"));
                            if (r < GpuRetryTimes) { try { await Task.Delay(1500, ct).ConfigureAwait(false); } catch { } }
                        }
                    }
                }
                finally { Interlocked.Decrement(ref _gpuRetryDepth); }   // 归还深度:下一次任务/下一批重新获得完整重试次数
                AppLogger.Warn($"⚠ GPU 已重试 {retriedTimes} 次全部失败({head}),按降级链处理(备用GPU→提示错误,不自动转CPU)");
            }
            else
            {
                AppLogger.Warn($"⚠ GPU 二次失败({head}),不再重试,走降级链(备用GPU→提示错误,不自动转CPU)");
            }

            // 【OOM 减半分块】GPU 显存不足且当前 -t > 64:先把分块减半在 GPU 上重试(显存降到约 1/4,能留在 GPU 上跑),
            // 而非直接落 CPU(慢得多)。多次 OOM 再走下方 其他GPU→CPU 降级链。
            if (LooksLikeOom(ex))
            {
                var tMatch = System.Text.RegularExpressions.Regex.Match(args, @"-t\s+(\d+)");
                if (tMatch.Success && int.TryParse(tMatch.Groups[1].Value, out var tCur) && tCur > 64)
                {
                    int tHalved = Math.Max(64, tCur / 2);
                    if (minSafeTile > 0 && tHalved < minSafeTile)
                    {
                        AppLogger.Warn($"⚠ 显存不足,但分块 -t {tCur} 减半至 {tHalved} 会低于 Real-CUGAN 窄边安全下限 {minSafeTile},跳过本次减半继续降级");
                    }
                    else
                    {
                        var oomArgs = System.Text.RegularExpressions.Regex.Replace(args, @"-t\s+\d+", $"-t {tHalved}");
                        AppLogger.Warn($"⚠ 显存不足,分块 {tCur}→{tHalved} 在 GPU 上重试(不是长时间无响应,是自动降分块)...");
                        progress?.Report((0, $"⚠ 显存不足,自动降低分块 {tCur}→{tHalved} 重试(更快更稳)..."));
                        try
                        {
                            await RunAsync(exe, oomArgs, progress, ct, stage, totalFrames, watchDir, watchBase, watchGlobalTotal, pctLo, pctHi, onEngineReady).ConfigureAwait(false);
                            return;
                        }
                        catch (InvalidOperationException oomEx)
                        {
                            AppLogger.Info($"⚠ 降低分块后仍显存不足({oomEx.Message.Split('\n')[0]}),继续降级...");
                        }
                    }
                }
            }

            int curGpu = 0;
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(args, @"-g\s+(\-?\d+)");
                if (m.Success) curGpu = int.Parse(m.Groups[1].Value);
            }
            catch { }

            // ① 其他 GPU(多卡机:独显故障→核显兜底)
            var altGpu = TryGetAlternateGpu(curGpu);
            if (altGpu.HasValue)
            {
                string altName = GpuName(altGpu.Value);
                AppLogger.Info($"⚠ 降级:GPU 引擎失败({head}),改用 GPU {altGpu.Value}({altName}) 重算...");
                progress?.Report((0, $"⚠ GPU 引擎失败({head}),改用 GPU {altGpu.Value}({altName}) 重算..."));
                var altArgs = System.Text.RegularExpressions.Regex.Replace(args, @"-g\s+-?\d+", $"-g {altGpu.Value}");
                try
                {
                    await RunAsync(exe, altArgs, progress, ct, stage, totalFrames, watchDir, watchBase, watchGlobalTotal, pctLo, pctHi, onEngineReady).ConfigureAwait(false);
                    return;
                }
                catch (InvalidOperationException ex2)
                {
                    string head2 = ex2.Message.Split('\n')[0];
                    if (head2.Length > 90) head2 = head2[..90];
                    AppLogger.Info($"⚠ GPU {altGpu.Value}({altName}) 也失败({head2}),继续降级 CPU 重算");
                }
            }

            // ② 【原则 A:任何情况不自动转 CPU】当前及其它 GPU 都失败 → 直接提示错误给可行建议,而非默默跑慢速 CPU。
            // 超分/补帧在 CPU 上慢到不可接受;只有用户在设置里【手动选 CPU】才走 CPU(见上方 !usesGpu 分支,那里保留)。
            // 【2026-09-25 / 2026-11-15 话术校准】两页共用的失败分支里不许让人去"换用 waifu2x":
            // 视频页 2026-09-25 删了它,图片页动漫档 2026-11-01 换成了 Real-CUGAN ⇒ 界面无处可选。
            throw new InvalidOperationException(
                $"超分引擎在当前及其它 GPU 上都没能跑起来(exit {ExtractExit(ex.Message)}):\n" +
                // 【2026-11-15 话术校准】原因未知时不写型号、不说"你的引擎是旧版"(随包就是 2026 重编版)。
                "常见原因:显卡驱动异常、显存被其它程序占满、或引擎与本机显卡不兼容。\n" +
                $"建议:①关掉占显存的程序后重试;②换用 **Real-ESRGAN** 引擎(视频页 / 图片页都有,它另有 ONNX 稳定路线);" +
                $"③动漫素材可改选 Real-CUGAN;④更新显卡驱动后重试;" +
                $"⑤还不行就点「导出诊断包」发给我们 —— 里面有真实退出码与显卡信息。" +
                $"\n(已按「不自动转 CPU」设置停止,避免慢速超分;确需 CPU 请在设置中手动选择)\n--\n{ex.Message}");
        }
    }

    private static string ExtractExit(string msg)
    {
        var m = System.Text.RegularExpressions.Regex.Match(msg, @"exit (-?\d+)");
        return m.Success ? m.Groups[1].Value : "?";
    }

    /// <summary>判断引擎失败是否为显存不足(OOM):vkAllocateMemory / out of memory / vk:: / memory 等关键字。
    /// 用于在掉 CPU 之前先"减半分块"留在 GPU 上重试。</summary>
    private static bool LooksLikeOom(Exception ex)
    {
        var s = ex.Message ?? "";
        return s.Contains("vkAllocateMemory", StringComparison.OrdinalIgnoreCase)
            || s.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || s.Contains("vk::", StringComparison.OrdinalIgnoreCase)
            || s.Contains("memory insufficient", StringComparison.OrdinalIgnoreCase)
            || s.Contains("out of device memory", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>GPU 显示名(降级日志用):从 VulkanCheck 枚举取;取不到回退 "GPU {id}"。</summary>
    private static string GpuName(int id)
    {
        try
        {
            foreach (var (devId, name) in VulkanCheck.Devices)
                if (devId == id && !string.IsNullOrWhiteSpace(name)) return name;
        }
        catch { }
        return $"GPU {id}";
    }

    /// <summary>取"当前 GPU 之外"的备用 GPU 编号(引擎实测枚举到的 Vulkan 设备;多卡机可用)。
    /// 尊重用户主动选择:当前用 GPU1 → 备用为 GPU0;当前 GPU0 → 备用为其余卡(优先编号小的非当前卡)。
    /// 无第二张卡(单卡/核显未启用)返回 null → 调用方直接降级 CPU。</summary>
    private static int? TryGetAlternateGpu(int currentGpu)
    {
        try
        {
            var devs = VulkanCheck.Devices;
            if (devs.Count < 2) return null;   // 只有一张卡,无卡可降
            foreach (var (id, _) in devs)
                if (id != currentGpu) return id;   // 返回第一张"不是当前"的(通常即另一张独显/核显)
        }
        catch { }
        return null;
    }

    /// <summary>层批"任意 t 插值"(M2):对一批帧对同时做 0.5 插值——把各对的 (a_i,b_i) 平铺成目录序列,
    /// 一次 RIFE 目录模式跑完,再提取每对的中间帧(丢弃跨界对(B_i,A_{i+1})的产物)。
    /// 返回中间帧路径列表(顺序=pairs)。调用方按二叉树逐层递归调用本方法 = 每层一次引擎调用。
    /// 注意:目录模式必须带 -f 帧名模式,否则引擎用默认 %08d 命名,frame_4i-2 提取永远落空
    /// (曾致"全部中间帧兜底为左端点 = 输出全是关键帧副本/没有补帧")。</summary>
    public static async Task<List<string>> InterpLayerBatchAsync(string rifeExe,
        IEnumerable<(string a, string b)> pairs, string workDir, int gpuId, CancellationToken ct,
        string model = null, bool tta = false, double? timestep = null,
        IProgress<(int pct, string msg)>? progress = null, string? watchStage = null,
        Action<double>? onEngineReady = null)
    {
        var pairList = new List<(string a, string b)>(pairs);
        if (pairList.Count == 0) return new List<string>();
        var inDir = Path.Combine(workDir, "layer_in");
        var outDir = Path.Combine(workDir, "layer_out");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir);
        int n = 0;
        foreach (var (a, b) in pairList)
        {
            // 【瞬时占用】这两个拷贝在视频活路径上(源帧就是引擎/ffmpeg 刚写过的那批 JPG),
            // 一次杀软扫描就能让整条任务失败 —— 走与视频侧同一层的退避重试。
            // 目标路径必须在这里算好:放进 lambda 会让 ++n 在每次重试时再自增一次,写到别的文件名上。
            string fa = Path.Combine(inDir, $"frame_{++n:D6}.png");
            string fb = Path.Combine(inDir, $"frame_{++n:D6}.png");
            AlhPro.Core.IO_RETRY.Run("暂存帧", a, () => File.Copy(a, fa, true), AppLogger.Info);
            AlhPro.Core.IO_RETRY.Run("暂存帧", b, () => File.Copy(b, fb, true), AppLogger.Info);
        }
        var ttaArgs = tta ? " -x -z" : "";
        var modelArgs = !string.IsNullOrEmpty(model) ? $" -m {model}" : "";
        var timeArgs = timestep.HasValue ? $" -s {timestep.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}" : "";
        var args = $"-i \"{inDir}\" -o \"{outDir}\" -f \"frame_%06d.png\"{modelArgs}{timeArgs} -g {gpuId}{ttaArgs}{SafeRender.GetEngineThreadArgs()}";
        // 层批进度:watchStage 非空时轮询 outDir 帧数(逐帧报告"按源时间轴插帧 第 N 帧")
        string watchStageNow = watchStage ?? "";
        try { await RunAsync(rifeExe, args, progress, ct, watchStageNow, 0, watchStage != null ? outDir : null, 0, 0, 0, 0, onEngineReady).ConfigureAwait(false); }
        catch (InvalidOperationException ex) when (gpuId >= 0)
        {
            // 「补帧绝不落 CPU」:原先这里用 -g -1 重跑 ncnn-CPU,直接违反该约定,而且 CPU 补帧慢到
            // 用户以为长时间无响应(看门狗判死抛的 EngineStallException 也派生自 InvalidOperationException,
            // 同样会被这个 catch 捞去走 CPU)。改为按既定降级链换一张卡再试;没有第二张卡就把异常抛回
            // 调用方,由上层接 ONNX(DirectML) 或明确提示错误——绝不静默降级到 CPU。
            int? altGpu = TryGetAlternateGpu(gpuId);
            if (altGpu == null) throw;
            AppLogger.Info($"降级:任意 t 层批 GPU{gpuId} 失败({ex.Message.Split('\n')[0]}),改用 GPU{altGpu}(不落 CPU)");
            await RunAsync(rifeExe, System.Text.RegularExpressions.Regex.Replace(args, @"-g\s+-?\d+", $"-g {altGpu}"),
                progress, ct, watchStageNow, 0, watchStage != null ? outDir : null, 0, 0, 0, 0, onEngineReady).ConfigureAwait(false);
        }
        // 输出序列:out[0]=a1, out[1]=mid1, out[2]=b1, out[3]=mid(b1,a2) 丢弃, out[4]=a2, out[5]=mid2 ...
        // mid_i 的 1-based 文件序号 = 4i-2(0-based 索引 4i-3)
        var mids = new List<string>();
        for (int i = 1; i <= pairList.Count; i++)
        {
            var f = Path.Combine(outDir, $"frame_{4 * i - 2:D6}.png");
            if (File.Exists(f)) mids.Add(f);
            else mids.Add(pairList[i - 1].a);   // 缺失兜底:用前帧(宁可重复不可空)
        }
        return mids;
    }

    private static async Task DrainAsync(StreamReader reader, Action<string> onChunk, CancellationToken ct)
    {
        var buf = new char[8192];
        try
        {
            while (true)
            {
                int n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                if (n <= 0) break;
                onChunk(new string(buf, 0, n));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* 读取失败不影响主流程 */ }
    }

    /// <summary>把一条重定向流读干净、只保留尾部 <paramref name="keepTail"/> 个字符。
    /// 【为什么必须有它】探测路径只需要"别把子进程堵死"和"失败时有个尾巴可看";
    /// 真把整段输出攒进内存既没必要,也会让 Real-CUGAN 那种逐层打印的引擎把内存吃光。
    /// 【为什么不传 ct】读流的生命周期跟着进程走:调用方取消/超时后先杀进程,流自然读到 EOF;
    /// 传 ct 会让"杀进程前先抛取消"多一种竞态,得不偿失。</summary>
    private static async Task<string> DrainTailAsync(StreamReader reader, int keepTail = 4096)
    {
        var sb = new StringBuilder(Math.Min(keepTail, 8192));
        var buf = new char[8192];
        try
        {
            while (true)
            {
                int n = await reader.ReadAsync(buf.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                if (n <= 0) break;
                sb.Append(buf, 0, n);
                if (sb.Length > keepTail * 2) sb.Remove(0, sb.Length - keepTail);
            }
        }
        catch (Exception) { /* 进程被杀/管道断了:尾巴有多少算多少 */ }
        if (sb.Length > keepTail) sb.Remove(0, sb.Length - keepTail);
        return sb.ToString();
    }

    /// <summary>等两条排空任务收尾(最多等 1.5 秒),拼出尾部并裁到 1200 字符 —— 供"探测被杀前看到了什么"写日志用。</summary>
    private static async Task<string> DrainTailTextAsync(Task<string> outTask, Task<string> errTask)
    {
        try
        {
            await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(1500)).ConfigureAwait(false);
        }
        catch (Exception) { }
        string o = outTask.Status == TaskStatus.RanToCompletion ? outTask.Result : "";
        string e = errTask.Status == TaskStatus.RanToCompletion ? errTask.Result : "";
        string t = (o + (e.Length > 0 ? "\n[stderr]\n" + e : "")).Trim();
        if (t.Length > 1200) t = "…" + t[^1200..];
        return t;
    }

    /// <summary>轮询输出目录已生成的帧数,逐帧报告"超分 第 N 帧 / 共 M 帧"(目录模式引擎不输出百分比)。
    /// baseFrames=本批起始的全局已处理帧数,globalTotal=全局总帧数:百分比按全局算,预计时间才准。
    /// pctLo/pctHi=该阶段的百分比区间(默认 0/0=按 stage 名取原有区间):视频链路 1x/2x 改了阶段顺序
    /// (超分在补帧之前)后,超分必须落 10~45 而不是 45~90,故区间必须由调用方显式指定,不能按名字硬编码。
    /// onFrameDone=完成一帧回调(刷新本引擎私有看门狗时间戳,不刷全局——防并发"喂狗")。</summary>
    private static async Task WatchDirProgressAsync(string dir, string stage, int totalFrames,
        IProgress<(int pct, string msg)>? progress, CancellationToken ct,
        int baseFrames = 0, int globalTotal = 0, System.Action? onFrameDone = null,
        int pctLo = 0, int pctHi = 0)
    {
        int lastCount = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int count = Directory.Exists(dir) ? EnumerateImageFiles(dir).Count() : 0;
                if (count > lastCount)
                {
                    lastCount = count;
                    onFrameDone?.Invoke();   // 实质完成帧:刷新本引擎私有看门狗时间戳(不再刷全局,防并发喂狗)
                    int done = baseFrames + count;
                    int gt = globalTotal > 0 ? globalTotal : totalFrames;
                    int pct = pctLo > 0 && pctHi > pctLo
                        ? Math.Clamp(pctLo + done * (pctHi - pctLo) / Math.Max(1, gt), pctLo, pctHi)
                        // 【兜底区间取自 Core.ProgressBands(唯一一份判据)】原先这里硬写 45~90 / 1~90,
                        // 与 VideoService、VideoView 那几处各写一份 —— 改区间时必漏一处,用户看到的就是
                        // "进度条与真实剩余量对不上"。调用方没传 pctLo/Hi 时,超分用自己那一段(真机实测
                        // 超分占总时长 54%,是全线最贵的一步)。
                        : AlhPro.Core.ProgressBands.OfStageName(stage) is var (bLo, bHi) && bHi > bLo
                            ? Math.Clamp((int)bLo + (int)(done * (bHi - bLo) / Math.Max(1, gt)), (int)bLo, (int)bHi)
                            : Math.Clamp(done * 90 / Math.Max(1, gt), 1, 90);
                    progress?.Report((pct, $"{stage} 第 {Math.Min(done, gt)} 帧 / 共 {gt} 帧"));
                }
            }
            catch { /* 目录尚未就绪等瞬时错误忽略 */ }
            // 【2026-09-16 用户反馈「超分进度要按帧刷新」:把 2026-09-16 审计第 7 条那个固定 1.5 秒改回**自适应**】
            // 起因:上一版把间隔固定成 1.5 s,于是超分进度**每 1.5 秒才跳一次** —— 本机实测超分约 4.07 帧/秒,
            // 正好等于"一次跳 6 帧",用户看到的就像"卡着不动"(补帧那条一直是 200 ms,所以补帧看着是逐帧的)。
            // 【为什么要自适应而不是直接回到 200 ms】枚举输出目录在"上万帧在落盘"时与落盘争同一块盘的元数据,
            // 多批并发(2~3 路)时更明显 —— 这是审计第 7 条要防的真实成本,不能一味回到 5 Hz。
            // 做法:按**当前已产出帧数**分档 —— 小目录(头几百帧)轮询快、进度顺滑;目录大了才退避。
            // 判据零改动:帧号/百分比/看门狗喂狗仍全在同一个分支里,一帧都不会漏报(最终值必然到达 totalFrames)。
            int pollMs = lastCount < 800 ? 300 : lastCount < 3000 ? 800 : lastCount < 8000 ? 1500 : 3000;
            await Task.Delay(pollMs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>放大单张图。</summary>
    /// <param name="engine">引擎:waifu2x | realesrgan。</param>
    /// <param name="model">模型:waifu2x 为模型目录名,realesrgan 为模型名。</param>
    /// <param name="gpuId">GPU 编号;-1 = CPU。</param>
    public static async Task<string> UpscaleAsync(
        string input, string output, string engine, string model,
        double scale, int noise, int gpuId, bool tta,
        IProgress<(int pct, string msg)>? progress = null,
        CancellationToken ct = default,
        int tileSize = 0,
        bool allowTiling = true,
        bool upscaleShrink1x = false,
        float jpgQuality = 0.92f, int pngCompress = 6)
    {
        if (scale <= 0 || scale > 32)
            throw new ArgumentOutOfRangeException(nameof(scale), "放大倍数必须在 0~32 之间");
        // 【截断图预检】必须在删旧输出/1x 递归/分块之前：截断 JPEG/PNG 仍可能被解码器读出宽高，
        // 引擎 exit=0 却把缺失的下半部补成纯灰。这里只查结构结束标记，不按画面内容判。
        ValidateInputImageStream(input);
        tileSize = SafeRender.ResolveTile(tileSize);   // 未显式指定时按"安全渲染"墙自适应
        // 中文路径 → 8.3 短路径(引擎按 ANSI/GBK 解析参数,中文路径会 Illegal byte sequence)
        input = AudioService.FfmpegSafePath(input);
        output = AudioService.FfmpegSafePath(output);
        // 调用引擎前清理旧输出(含引擎可能改名的 output.png),
        // 避免上次残留干扰输出收拢判断
        try { if (File.Exists(output)) File.Delete(output); } catch { }
        try { if (File.Exists(output + ".png")) File.Delete(output + ".png"); } catch { }

        // 1x 超分(放大后缩回):内部先按"可用上限倍率"超分,再把结果精确缩回【源图尺寸】,画质比直接 1x 更好。
        // 注意:照片模型 realesrgan-x4plus 只有 4x 权重(-s 2 会拿 4x 模型硬缩=模糊/伪影),
        // 故 realesrgan 的 1x 超分中间倍率用 4x(4x→缩 0.25=原尺寸);waifu2x 用 2x。
        // 【修"静默错尺寸"】原条件写成 `upscaleShrink1x && scale <= 1.001`,只在"调用方传 1"时成立;
        // 而图片页现在传的是 2(EngineScaleOf:1x超分也要真 2x 放大再缩回)——条件恒假,于是 ncnn 路径的
        // 1x 超分【直接输出了 2x 尺寸】,界面与预设却都写着"输出仍 1x",全程不提示。
        // 改为:只要 upscaleShrink1x 为真,就按引擎可用上限放大,再精确缩回源尺寸(不再依赖调用方传 1)。
        if (upscaleShrink1x)
        {
            int upper = engine == "realesrgan" ? 4 : 2;
            int useScale = scale > 1.001 ? Math.Max(upper, (int)Math.Round(scale)) : upper;
            int srcW = 0, srcH = 0;
            try { using var probe = new System.Drawing.Bitmap(input); srcW = probe.Width; srcH = probe.Height; } catch { }
            var tmpUp = output + ".tmp1x.png";
            try
            {
                await UpscaleAsync(input, tmpUp, engine, model, useScale, noise, gpuId, tta,
                    progress, ct, tileSize, allowTiling).ConfigureAwait(false);
                if (srcW > 0 && srcH > 0)
                    await Task.Run(() => ResizeImageTo(tmpUp, output, srcW, srcH), ct).ConfigureAwait(false);
                else
                    await Task.Run(() => ResizeImage(tmpUp, output, 1.0 / useScale), ct).ConfigureAwait(false);
                return output;
            }
            finally
            {
                try { File.Delete(tmpUp); } catch { /* 清理失败忽略 */ }
            }
        }

        // 大图分块决策:超过引擎安全块尺寸 → 手动带重叠分块,保证每块"单块整处理、无内部子块接缝"。
        // (引擎内部 -t 分块/自动 tile 会在真实照片上切出"方正拼贴"接缝;App 手动分块 + overlap 羽化 + 单块 -t 0 才无痕)
        // 【提速优化】分块阈值用"安全块×3"(而非安全块):每块单独启动引擎开销大(实测 2000×2000 分块≈36.7s ,
        // 整图直跑≈25.9s,分块反而慢 40%)。能整图直跑(显存够)的图就不分块,省去反复启动引擎。
        // 实测 4060 8GB 整图直跑到 4000×4000 仍正常;阈值 = tileSize(≈1280)×3 = 3840,留足安全余量。
        int probedW = 0, probedH = 0;
        if ((allowTiling && scale > 1.001) || engine == AlhPro.Core.RealCugan.EngineName)
        {
            try { using (var probe = new System.Drawing.Bitmap(input)) { probedW = probe.Width; probedH = probe.Height; } }
            catch { /* 探不到尺寸就走单张路径,由引擎提示错误 */ }
        }
        bool forceRealCuganTiling = engine == AlhPro.Core.RealCugan.EngineName
            && AlhPro.Core.ImageTilePlan.NeedsExternalTilingForRealCugan(probedW, probedH, tileSize);
        if ((allowTiling && scale > 1.001) || forceRealCuganTiling)
        {
            int iw = probedW, ih = probedH;
            int safeWholeTile = Math.Max(tileSize * 3, tileSize);   // 整图直跑安全上限(能整跑就不分块,省启动开销)
            if (iw > safeWholeTile || ih > safeWholeTile || forceRealCuganTiling)
            {
                // 分块拼接(SetPixel 羽化 + 合成 + 保存)很吃 CPU,放后台线程,避免卡 UI
                var staged = await Task.Run(() => UpscaleTiledAsync(input, output, engine, model,
                    scale, noise, gpuId, tta, progress, ct, tileSize)).ConfigureAwait(false);
                // 【2026-09-27 · 保留(不带行为改路,只对"成品"提示错误)】拼好的成品同样要过"exit=0 却整帧全黑"的守卫。
                // 为什么这次**恢复**它而不是连着视频那条链一起删:判据 IsSilentBlackFailure = 输出近黑 且 输入不近黑,
                // 【自带源图豁免】—— 单张静帧不存在"黑转场"这回事,不会被素材本来就黑误伤;
                // 它修的是"引擎 exit=0 却整帧全黑"(缺权重/驱动静默失败),图片页没有别的兜底,
                // 删掉它 ⇒ 真实故障会静默出黑图且零日志。【别搞混】HasBlackPng 是**单图分块路径**那条(判黑 ⇒ 抛 BLACKOUT_NEED_ONNX ⇒ 整张改走 ONNX 重试),它同样按 2026-09-27 的界线删除;视频批量的逐帧判黑走的是 UpscaleDirAsync 那条路,与它不是同一条 —— 两者都已删除。
                try
                {
                    // 分块路径的中间产物是 PNG，必须和单块路径一样经过 EnsureFinalOutput，
                    // 按目标扩展名真正转码（JPG 质量 / PNG 压缩），否则 .jpg 里装的是 PNG 字节。
                    ct.ThrowIfCancellationRequested();
                    EnsureFinalOutput(output, jpgQuality, pngCompress, staged);
                    // 转码期间用户可能已取消：此时成品尚未提交给界面，删掉刚生成的输出，
                    // 保证取消分支不会在用户目标路径留下文件（旧输出已在方法开头清理）。
                    ct.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(output)) File.Delete(output); } catch { /* 清理失败忽略 */ }
                    throw;
                }
                finally
                {
                    try { if (File.Exists(staged)) File.Delete(staged); } catch { /* 清理失败忽略 */ }
                }
                GuardSilentBlackOutput(input, output, engine, model, 4);
                // 守卫读图期间也可能被取消：最后一次确认，避免取消后仍把成品留在目标路径。
                if (ct.IsCancellationRequested)
                {
                    try { if (File.Exists(output)) File.Delete(output); } catch { /* 清理失败忽略 */ }
                    ct.ThrowIfCancellationRequested();
                }
                return output;
            }
        }

        if (engine == "waifu2x")
        {
            var exe = FindWaifu2x() ?? throw new FileNotFoundException("未找到 waifu2x 引擎");
            var exeDir = Path.GetDirectoryName(exe)!;
            var modelDir = Path.Combine(exeDir, model);
            if (!Directory.Exists(modelDir))
                throw new FileNotFoundException($"缺少 waifu2x 模型:{model}。");
            // waifu2x 只支持 2 的幂倍数(2/4/8...);非 2 的幂(如 3x/1.5x)用更高倍数放大后再缩回,画质更好(不吞画质)
            var engineScale = CeilPowerOfTwo(scale);
            // 1x:引擎 -s 1 会段错误进程退出,不再直连 -s 1。不降噪直接复制原图;降噪则用 2x 降噪模型处理后高保真缩回 1x
            if (engineScale == 1)
            {
                if (noise < 0)
                {
                    File.Copy(input, output, overwrite: true);
                    return output;
                }
                engineScale = 2;
            }
            // -m 用相对引擎目录的路径(部分引擎会把传入路径再次拼接到 exe 目录,绝对路径会出错)
            var modelArg = Path.GetRelativePath(exeDir, modelDir);
            var args = $"-i \"{input}\" -o \"{output}\" -s {engineScale} -n {noise} " +
                $"-t 0 -g {gpuId} -m \"{modelArg}\"{SafeRender.GetEngineThreadArgs()}";
            if (tta) args += " -x";
            progress?.Report((0, "启动 waifu2x 引擎..."));
            // 诊断:记录实际使用的引擎与设备编号(-g;日志一看便知是在用 GPU 还是 CPU)
            AppLogger.Info($"引擎 {engine}/{model} 启动:设备 -g {gpuId}{(gpuId < 0 ? "(CPU 软件计算)" : "(GPU)")},tile {tileSize}");
            await RunEngFallbackGpuAsync(exe, args, progress, ct).ConfigureAwait(false);
            EnsureFinalOutput(output, jpgQuality, pngCompress);
            if (Math.Abs(engineScale - scale) > 0.001)
            {
                progress?.Report((96, $"输出 {scale:0.##}x(引擎 {engineScale}x 放大后精确调整)..."));
                await Task.Run(() => ResizeImage(output, output, scale / engineScale), ct)
                    .ConfigureAwait(false);
            }
            // 【2026-09-27 · 保留】exit=0 却整帧全黑 → 抛可读错误中止。
            // 判据自带源图豁免(输出近黑【且】输入不近黑),单张静帧没有"黑转场"这回事,故不误伤素材;
            // 视频批量路径那条判黑链保持已删除,这里只守单图成品。
            GuardSilentBlackOutput(input, output, engine, model, engineScale);
            return output;
        }
        if (engine == AlhPro.Core.RealCugan.EngineName)
        {
            // 【2026-09-24 重新上架 · 单图路径】参数形态与 realesrgan **不同** ⇒ 走唯一的 RealCuganArgs。
            // 没有 1x 权重:目标 ≤1x 由 EngineScalePolicy 改成"2x 放大后缩回",这里不复制原图
            // (与 realesrgan 的 1x 复制不同 —— realesrgan 那边 1x 是"用户要 1x 修复模型"的那个特例)。
            var exe = FindRealCugan() ?? throw new FileNotFoundException("未找到 Real-CUGAN 引擎");
            var rcPolicy = AlhPro.Core.EngineScalePolicy.Decide(engine, model, scale);
            int engineScale = rcPolicy.EngineScale;
            if (rcPolicy.Reason.Length > 0)
            {
                AppLogger.Warn($"⚠ 超分倍数护栏:{engine} / {model} → 引擎按 {engineScale}x 跑(目标 {scale:0.##}x)。{rcPolicy.Reason}");
                progress?.Report((0, $"⚠ {rcPolicy.Reason}"));
            }
            int rcTile = AlhPro.Core.ImageTilePlan.SafeRealCuganTileArg(probedW, probedH, requestedTile: 0);
            int rcMinTile = AlhPro.Core.ImageTilePlan.RealCuganMinSafeTile(probedW, probedH);
            var args = RealCuganArgs(input, output, model, gpuId, engineScale, tta, tile: rcTile);
            progress?.Report((0, "启动 Real-CUGAN 引擎..."));
            // 诊断:日志里必须能一眼看出"这次用的是哪条引擎、哪个降噪档、哪个权重目录"
            // (Real-CUGAN 的 -n 是降噪档,不写清楚就没法对着日志复现)。
            AppLogger.Info($"引擎 {engine}/{model} 启动:设备 -g {gpuId}{(gpuId < 0 ? "(CPU 软件计算)" : "(GPU)")}," +
                $" -s {engineScale} -n {AlhPro.Core.RealCugan.Noise(model)} -m {AlhPro.Core.RealCugan.ModelDir(model)} -t {rcTile}");
            await RunEngFallbackGpuAsync(exe, args, progress, ct, minSafeTile: rcMinTile).ConfigureAwait(false);
            EnsureFinalOutput(output, jpgQuality, pngCompress);
            if (Math.Abs(engineScale - scale) > 0.001)
            {
                progress?.Report((96, $"输出 {scale:0.##}x(引擎 {engineScale}x 放大后精确调整)..."));
                await Task.Run(() => ResizeImage(output, output, scale / engineScale), ct)
                    .ConfigureAwait(false);
            }
            // 【2026-09-27 · 保留】缺权重时引擎同样 exit=0 只画无效画面 → 抛可读错误中止(判据与上一处同一套,
            // 自带源图豁免;视频批量路径保持已删除)。
            GuardSilentBlackOutput(input, output, engine, model, engineScale);
            return output;
        }
        else
        {
            var exe = FindRealESRGAN() ?? throw new FileNotFoundException("未找到 Real-ESRGAN 引擎");
            // realesrgan 只支持 2/3/4 倍(无 1x 权重):1x 直接复制原图
            if (scale <= 1.001)
            {
                File.Copy(input, output, overwrite: true);
                return output;
            }
            // realesrgan 模型权重基本只有 2x/4x(x4plus 仅 4x):非原生倍率(3x/1.5x)与 1x 超分
            // 统一用 4x 放大后高保真缩回(用户指令:3x=4x 处理完缩到 3x;比 -s 2/-s 3 硬缩更清晰、不依赖缺失权重)
            int engineScale = 4;
            var args = $"-i \"{input}\" -o \"{output}\" -s {engineScale} -n {model} " +
                $"-t 0 -g {gpuId}{SafeRender.GetEngineThreadArgs()}";
            if (tta) args += " -x";
            progress?.Report((0, "启动 Real-ESRGAN 引擎..."));
            await RunEngFallbackGpuAsync(exe, args, progress, ct).ConfigureAwait(false);
            EnsureFinalOutput(output, jpgQuality, pngCompress);
            if (Math.Abs(engineScale - scale) > 0.001)
            {
                progress?.Report((96, $"输出 {scale:0.##}x(引擎 {engineScale}x 放大后精确调整)..."));
                await Task.Run(() => ResizeImage(output, output, scale / engineScale), ct)
                    .ConfigureAwait(false);
            }
            // 【2026-09-27 · 保留】Real-ESRGAN 缺 x1 权重会画全黑且 exit=0 → 抛可读错误中止
            //(判据自带源图豁免,不会被素材本来就黑误伤;视频批量路径保持已删除)。
            GuardSilentBlackOutput(input, output, engine, model, engineScale);
            return output;
        }
    }

    /// <summary>逐块单文件超分:一块(≤tile)用"单文件 + -t 0"整块处理(引擎不内部切块→无接缝、无全黑画面)。
    /// 关键:引擎"目录批量 + -t tileSize"会 vkQueueSubmit 失败→全黑;引擎内部 tiling(-t 带数值)也出接缝;
    /// 实测"单文件 + -t 0"整块直算最干净(无接缝、无全黑画面),故逐块各自调用,由 App 羽化拼接。</summary>
    private static async Task UpOneTileAsync(string input, string output, string engine, string model,
        double scale, int noise, int gpuId, bool tta,
        IProgress<(int pct, string msg)>? progress, CancellationToken ct, int tileSize)
    {
        tileSize = SafeRender.ResolveTile(tileSize);
        if (engine == "waifu2x")
        {
            var exe = FindWaifu2x() ?? throw new FileNotFoundException("未找到 waifu2x 引擎");
            var exeDir = Path.GetDirectoryName(exe)!;
            var modelDir = Path.Combine(exeDir, model);
            if (!Directory.Exists(modelDir))
                throw new FileNotFoundException($"缺少 waifu2x 模型:{model}。");
            int engineScale = CeilPowerOfTwo(scale);
            var modelArg = Path.GetRelativePath(exeDir, modelDir);
            var args = $"-i \"{input}\" -o \"{output}\" -s {engineScale} -n {noise} " +
                $"-t 0 -g {gpuId} -m \"{modelArg}\"{SafeRender.GetEngineThreadArgs()}";
            if (tta) args += " -x";
            await RunEngFallbackGpuAsync(exe, args, progress, ct).ConfigureAwait(false);
            EnsureFinalOutput(output);
            if (Math.Abs(engineScale - scale) > 0.001)
                await Task.Run(() => ResizeImage(output, output, scale / engineScale), ct).ConfigureAwait(false);
        }
        else if (engine == AlhPro.Core.RealCugan.EngineName)
        {
            // 【2026-09-24】单块路径:同样走唯一的 RealCuganArgs(CLI 与 realesrgan 不兼容,别照抄下一段)。
            var exe = FindRealCugan() ?? throw new FileNotFoundException("未找到 Real-CUGAN 引擎");
            var rcPolicy = AlhPro.Core.EngineScalePolicy.Decide(engine, model, scale);
            int engineScale = rcPolicy.EngineScale;
            int tw1 = 0, th1 = 0;
            try { using var p1 = new System.Drawing.Bitmap(input); tw1 = p1.Width; th1 = p1.Height; } catch { }
            int rcTile1 = AlhPro.Core.ImageTilePlan.SafeRealCuganTileArg(tw1, th1, requestedTile: 0);
            int rcMinTile1 = AlhPro.Core.ImageTilePlan.RealCuganMinSafeTile(tw1, th1);
            var args = RealCuganArgs(input, output, model, gpuId, engineScale, tta, tile: rcTile1);
            await RunEngFallbackGpuAsync(exe, args, progress, ct, minSafeTile: rcMinTile1).ConfigureAwait(false);
            EnsureFinalOutput(output);
            if (Math.Abs(engineScale - scale) > 0.001)
                await Task.Run(() => ResizeImage(output, output, scale / engineScale), ct).ConfigureAwait(false);
        }
        else
        {
            var exe = FindRealESRGAN() ?? throw new FileNotFoundException("未找到 Real-ESRGAN 引擎");
            // 与单张路径一致:realesrgan 权重基本只有 2x/4x,非原生倍率统一 4x 后高保真缩回
            int engineScale = 4;
            // -m 显式模型目录(models),-n 模型名(=realesrgan-x4plus)——显式写全,不依赖引擎默认/工作目录
            var args = $"-i \"{input}\" -o \"{output}\" -s {engineScale} -m {AlhPro.Core.EsrganModelDir.For(model)} -n {model} " +
                $"-t 0 -g {gpuId}{SafeRender.GetEngineThreadArgs()}";
            // 实测:realesrgan(2022 版)加 -x(TTA)会长时间无响应(120秒无输出,引擎兼容问题)——禁用,仅 waifu2x 新版支持 TTA;
            // 50 系适配升级新版引擎后如支持再放开。
            await RunEngFallbackGpuAsync(exe, args, progress, ct).ConfigureAwait(false);
            EnsureFinalOutput(output);
            if (Math.Abs(engineScale - scale) > 0.001)
                await Task.Run(() => ResizeImage(output, output, scale / engineScale), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 大图重叠分块超分:把超过 tile 的大图切成带 overlap 重叠的小块,一次引擎启动批量处理全部块,
    /// 再按"左/上边缘淡入"的羽化权重交叉融合,消除引擎内部 tiling 的"一块一块"拼接接缝。
    /// 返回值为临时暂存 PNG 路径:调用方负责经 EnsureFinalOutput 按目标格式转码提交,并在 finally 删除。
    /// </summary>
    private static async Task<string> UpscaleTiledAsync(
        string input, string output, string engine, string model,
        double scale, int noise, int gpuId, bool tta,
        IProgress<(int pct, string msg)>? progress, CancellationToken ct,
        int tileSize)
    {
        // Real-CUGAN 单块长边上限 2048，夹紧确保每块经 SafeRealCuganTileArg 后仍能覆盖整块
        if (engine == AlhPro.Core.RealCugan.EngineName && tileSize > 2048)
            tileSize = 2048;
        // 按 tileSize 自适应重叠像素：512/640/768 保持 256px 无痕融合，256/320 小显存卡自动收窄至 128/160px
        // 避免旧版写死 256px 在 2GB/4GB 卡上导致分块暴涨 10~16× 且羽化超出真实重叠产生暗条纹。
        int overlap = AlhPro.Core.ImageTilePlan.ResolveOverlap(tileSize);
        var tmpDir = Path.Combine(EngineService.TempRoot, $"imgup_tiles_{Guid.NewGuid():N}");
        var inDir = Path.Combine(tmpDir, "in");
        var outDir = Path.Combine(tmpDir, "out");

        try
        {
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);
            int srcW, srcH;
            using (var src = new System.Drawing.Bitmap(input)) { srcW = src.Width; srcH = src.Height; }

            // 【尺寸/内存保护】超大图避免最终拼整图时 OOM:GDI+ 32bpp canvas = 4 字节/像素,再加上百块 PNG。
            // 超出安全上限直接报清晰错误并提示降倍率,而不是处理几十分钟后崩在拼图这一步(用户以为长时间无响应/白跑)。
            int outWg = (int)Math.Round(srcW * scale);
            int outHg = (int)Math.Round(srcH * scale);
            const int MaxDim = 32768;
            const long MaxPx = 160_000_000L;   // 约 1.6 亿像素 ≈ 640MB 32bpp canvas,给 PNG/内存留余量
            long outPx = (long)outWg * outHg;
            if (outWg > MaxDim || outHg > MaxDim || outPx > MaxPx)
                throw new InvalidOperationException(
                    $"图片过大:缩放后 {outWg}×{outHg} = {outPx:N0} 像素,超出安全上限(单边≤{MaxDim},总像素≤{MaxPx:N0})。" +
                    "请降低缩放倍率,或改用更大的源图处理。");

            // 网格:末块回退贴齐 srcW-tileSize / srcH-tileSize，每块均为完整 tileSize（或单边小于 tileSize 时整边），
            // 彻底根治旧循环在边界多切出 1..64px 极窄多余块导致 realcugan-2026 -t 0 必发 0xC0000005 的缺陷，同时减少块数提速。
            var xs = AlhPro.Core.ImageTilePlan.BuildStarts(srcW, tileSize, overlap);
            var ys = AlhPro.Core.ImageTilePlan.BuildStarts(srcH, tileSize, overlap);
            int cols = xs.Count, rows = ys.Count;
            int totalTiles = cols * rows;

            progress?.Report((2, $"大图分块超分:{cols}×{rows}={totalTiles} 块(带 {overlap}px 重叠平滑拼接,消除接缝)..."));

            // 1) 切块并按行_列顺序命名,供引擎目录模式一次处理
            int tileWActual = Math.Min(tileSize, srcW);
            int tileHActual = Math.Min(tileSize, srcH);
            using (var s = new System.Drawing.Bitmap(input))
            {
                int idx = 0;
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < cols; c++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int x0 = xs[c], y0 = ys[r];
                        int tw = Math.Min(tileSize, srcW - x0);
                        int th = Math.Min(tileSize, srcH - y0);
                        using var cropped = s.Clone(new System.Drawing.Rectangle(x0, y0, tw, th), s.PixelFormat);
                        cropped.Save(Path.Combine(inDir, $"tile_{idx++:D4}.png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
            }

            // 2) 一次目录批量启动引擎处理所有块(-t 0:引擎不内部 tiling → 无接缝/全黑画面;且省去逐块启动引擎的开销)。
            //    实测"目录批量 + -t 0"一次启动可正常处理全部块(无全黑画面/无接缝),而逐块启动每块都要一次启动开销,
            //    块多时会显著拖慢(用户反馈"一块一块重新启动引擎太慢")。这里一次喂整个块目录给引擎。
            //    【数字更正 2026-09-13】这里原来写"每块 3~6 秒启动开销"—— 那是**旧推算**,真机基准直接量到的
            //    引擎启动开销是 **1.0~1.3 秒**(1 帧目录,补帧引擎);超分引擎同量级【待实测标定】。
            //    结论不变(仍然要"一次启动处理全部块"):块多(如 4K 分 40 块)时 40×1.2s ≈ 48 秒,照样值得合并。
            progress?.Report((5, $"超分 处理 {totalTiles} 块(一次启动引擎)..."));
            int engineScale2;
            if (engine == "waifu2x")
            {
                var exe = FindWaifu2x() ?? throw new FileNotFoundException("未找到 waifu2x 引擎");
                var exeDir = Path.GetDirectoryName(exe)!;
                var modelDir = Path.Combine(exeDir, model);
                if (!Directory.Exists(modelDir))
                    throw new FileNotFoundException($"缺少 waifu2x 模型:{model}。");
                var modelArg = Path.GetRelativePath(exeDir, modelDir);
                engineScale2 = CeilPowerOfTwo(scale);
                var args = $"-i \"{inDir}\" -o \"{outDir}\" -s {engineScale2} -n {noise} " +
                    $"-t 0 -g {gpuId} -m \"{modelArg}\"{SafeRender.GetEngineThreadArgs()}" + (tta ? " -x" : "");
                await RunEngFallbackGpuAsync(exe, args, progress, ct).ConfigureAwait(false);
            }
            else if (engine == AlhPro.Core.RealCugan.EngineName)
            {
                // 【2026-09-24】逐块拼接路径的 Real-CUGAN 分支(唯一 RealCuganArgs)。
                var exe = FindRealCugan() ?? throw new FileNotFoundException("未找到 Real-CUGAN 引擎");
                engineScale2 = AlhPro.Core.EngineScalePolicy.Decide(engine, model, scale).EngineScale;
                int rcTile = AlhPro.Core.ImageTilePlan.SafeRealCuganTileArg(tileWActual, tileHActual, requestedTile: 0);
                int rcMinTile = AlhPro.Core.ImageTilePlan.RealCuganMinSafeTile(tileWActual, tileHActual);
                var args = RealCuganArgs(inDir, outDir, model, gpuId, engineScale2, tta, tile: rcTile);
                await RunEngFallbackGpuAsync(exe, args, progress, ct, minSafeTile: rcMinTile).ConfigureAwait(false);
            }
            else
            {
                var exe = FindRealESRGAN() ?? throw new FileNotFoundException("未找到 Real-ESRGAN 引擎");
                engineScale2 = 4;
                var args = $"-i \"{inDir}\" -o \"{outDir}\" -s {engineScale2} -m {AlhPro.Core.EsrganModelDir.For(model)} -n {model} " +
                    $"-t 0 -g {gpuId}{SafeRender.GetEngineThreadArgs()}";
                await RunEngFallbackGpuAsync(exe, args, progress, ct).ConfigureAwait(false);
            }
            // 目录批量完成后,非原生倍数(如 3x)统一缩回(引擎输出 engineScale2 倍,缩回用户 scale 倍)
            if (Math.Abs(engineScale2 - scale) > 0.001)
            {
                progress?.Report((88, $"输出 {scale:0.##}x(引擎 {engineScale2}x 放大后精确调整)..."));
                foreach (var f in Directory.EnumerateFiles(outDir, "*.png"))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Run(() => ResizeImage(f, f, scale / engineScale2), ct).ConfigureAwait(false);
                }
            }
            // 【2026-09-27 删除"分块黑块逐块重算/转 ONNX"】原逻辑:目录批量跑完后若有黑块(HasBlackPng)→
            // 有 ONNX 版就抛 BLACKOUT_NEED_ONNX 让上层换 ONNX,没有就提示错误停止。那是一条**事后判黑并据此改行为**
            // 的链(素材黑色转场/淡入淡出会被误判 ⇒ 整块图重跑/换引擎 ⇒ 转 ONNX 慢路),按作者要求整体删除。
            // 【怎么保证不破坏分块主流程】这条链接在"引擎批跑完成 → 羽化拼接"之间,只做判定+抛出,不碰 outDir 里的
            // 任何块、也不改 engineScale2 的缩放与下面的拼接循环 ⇒ 删掉它之后 index/坐标/尺寸/羽化参数全部原样,
            // 拼接循环(下面 3)段)与原先逐字一致。代价:引擎真出黑块时不再拦,黑块会随成品落盘(事前预检是唯一防线)。
            progress?.Report((90, $"超分 完成({totalTiles} 块)"));

            // 3) 手动羽化融合回整图(直接逐像素加权,BGRA 内存,不依赖 GDI+ alpha 混合,避免大面积崩坏)
            int outW = Math.Max(1, (int)Math.Round(srcW * scale));
            int outH = Math.Max(1, (int)Math.Round(srcH * scale));
            using var canvas = new System.Drawing.Bitmap(outW, outH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var cRect = new System.Drawing.Rectangle(0, 0, outW, outH);
            var cData = canvas.LockBits(cRect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                // 重叠区输出像素数,留 2px 余量保证淡入区完全落在真实重叠内(避免边缘透明缝)
                int ovFade = Math.Max(1, (int)(overlap * scale) - 2);
                unsafe
                {
                    byte* cP0 = (byte*)cData.Scan0.ToPointer();
                    int cStride = cData.Stride;
                    int idx = 0;
                    for (int r = 0; r < rows; r++)
                    {
                        for (int c = 0; c < cols; c++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var tileOutPath = Path.Combine(outDir, $"tile_{idx:D4}.png");
                            // 引擎输出的图不一定是 32bppArgb(可能是 24bpp 无 alpha),
                            // 必须先克隆成 32bppArgb 再 LockBits,否则按 4 字节/像素读取会错位 → 崩坏
                            using var raw = new System.Drawing.Bitmap(tileOutPath);
                            using var tb = raw.Clone(new System.Drawing.Rectangle(0, 0, raw.Width, raw.Height),
                                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                            var tRect = new System.Drawing.Rectangle(0, 0, tb.Width, tb.Height);
                            var tData = tb.LockBits(tRect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                            try
                            {
                                byte* tP0 = (byte*)tData.Scan0.ToPointer();
                                int tStride = tData.Stride;
                                int dx = (int)Math.Round(xs[c] * scale);
                                int dy = (int)Math.Round(ys[r] * scale);
                                int tw = tb.Width, th = tb.Height;
                                for (int py = 0; py < th; py++)
                                {
                                    int cy = dy + py;
                                    if (cy >= outH) break;
                                    byte* tRow = tP0 + py * tStride;
                                    byte* cRow = cP0 + cy * cStride;
                                    // smoothstep 淡入:避免线性交叉的中点"硬线",让跨块过渡更无痕(真实照片尤其明显)
                                    double wy = (r > 0 && py < ovFade) ? SmoothStep((double)(py + 1) / ovFade) : 1.0;
                                    for (int px = 0; px < tw; px++)
                                    {
                                        int cx = dx + px;
                                        if (cx >= outW) break;
                                        double wx = (c > 0 && px < ovFade) ? SmoothStep((double)(px + 1) / ovFade) : 1.0;
                                        double w = wx * wy;   // 左/上边缘淡入权重(0→1)
                                        int ti = px * 4;
                                        int ci = cx * 4;
                                        if (w >= 1.0)
                                        {
                                            cRow[ci] = tRow[ti];
                                            cRow[ci + 1] = tRow[ti + 1];
                                            cRow[ci + 2] = tRow[ti + 2];
                                            // 保留原图/引擎输出 Alpha 通道（透明抠图 PNG 大图放大不再被硬写 255 变黑底）
                                            cRow[ci + 3] = tRow[ti + 3];
                                        }
                                        else
                                        {
                                            double iw = 1.0 - w;
                                            cRow[ci] = (byte)Math.Clamp((int)Math.Round(cRow[ci] * iw + tRow[ti] * w), 0, 255);
                                            cRow[ci + 1] = (byte)Math.Clamp((int)Math.Round(cRow[ci + 1] * iw + tRow[ti + 1] * w), 0, 255);
                                            cRow[ci + 2] = (byte)Math.Clamp((int)Math.Round(cRow[ci + 2] * iw + tRow[ti + 2] * w), 0, 255);
                                            cRow[ci + 3] = (byte)Math.Clamp((int)Math.Round(cRow[ci + 3] * iw + tRow[ti + 3] * w), 0, 255);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                tb.UnlockBits(tData);
                            }
                            idx++;
                            progress?.Report((90 + (int)(10.0 * idx / totalTiles), $"拼接融合 {idx}/{totalTiles} 块..."));
                        }
                    }
                }
            }
            finally
            {
                canvas.UnlockBits(cData);
            }

            var stagedPng = Path.Combine(tmpDir, "staged.png");
            canvas.Save(stagedPng, System.Drawing.Imaging.ImageFormat.Png);
            // 不直接写用户目标路径：先落到临时暂存文件，由未取消的调用方经
            // EnsureFinalOutput 按目标格式转码并原子提交；取消时这里绝不会覆盖 outPath。
            ct.ThrowIfCancellationRequested();
            var staged = Path.Combine(TempRoot, "imgup_staged_" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                File.Copy(stagedPng, staged, overwrite: true);
                return staged;
            }
            catch
            {
                try { if (File.Exists(staged)) File.Delete(staged); } catch { /* 清理失败忽略 */ }
                throw;
            }
        }
        finally
        {
            // 全程覆盖：无论建目录失败、引擎报错、取消还是拼图失败都清理分块临时目录，不再遗留 imgup_tiles_* 垃圾目录
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* 清理失败忽略 */ }
        }
    }

    /// <summary>smoothstep(0→1):平滑缓入,避免线性交叉的"硬线",让跨块淡入更无痕。</summary>
    private static double SmoothStep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>枚举目录里的帧图(png/jpg/jpeg)。
    /// 【为什么必须扩展名无关】引擎目录模式可直出 JPG(`-f jpg`,4K 实测省 31%),此后输出目录里【没有 PNG】;
    /// 若某些环节仍写死 "*.png",会静默失效:进度看门狗数不到帧(喂不了狗→误判挂起)、
    /// 非原生倍率缩回整段跳过(3x 变成 4x 输出)。故统一走这里。</summary>
    private static System.Collections.Generic.IEnumerable<string> EnumerateImageFiles(string dir) =>
        Directory.EnumerateFiles(dir, "*.*").Where(x =>
            x.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            x.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
            x.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));

    // ===== 【2026-09-27 · 事后判黑已按作者要求收缩:只留"单图/分块成品"这一条】=====
    // 作者原话:"全黑画面判断这个功能直接删掉 —— 有用户反馈黑色转场内容转 ONNX 跑的超级慢"。
    // 删除界线:凡是"引擎产出之后判全黑画面、并据此改变行为(重跑/换路/回退源帧/置位 ncnnUnreliable/让任务失败)"
    // 的代码一律删除 —— 这条界线的**目的**是别再让素材里的正常黑色转场把整条任务拖去 ONNX 慢路。
    // 【已删除,不许接回】HasBlackPng(目录里任一张被判黑 ⇒ 抛 BLACKOUT_NEED_ONNX 换 ONNX 或提示错误停止)、
    // ProbeBatchBlackOutputHint(批量路径按 DefectSampling 抽样判黑 ⇒ 只记 Warn;DefectSampling 本体也一并删除)。
    // 【恢复保留(2026-09-27 本次收口)】GuardSilentBlackOutput —— 单图/分块【成品】的守卫:
    //   判据 = FrameInspect.IsSilentBlackFailure(输出近黑【且】输入不近黑)⇒ **自带源图豁免**,
    //   单张静帧不存在"黑转场"这回事,不会被"素材本来就黑"误伤;它修的是"引擎 exit=0 却整帧全黑"
    //   (缺权重如 Real-ESRGAN 的 -s 1、驱动静默失败),而图片页**没有别的兜底** ⇒ 删掉它就等于
    //   "真实故障静默出黑图且零日志"。【别搞混】HasBlackPng 是**单图分块路径**那条(判黑 ⇒ 抛 BLACKOUT_NEED_ONNX ⇒ 整张改走 ONNX 重试),它同样按 2026-09-27 的界线删除;视频批量的逐帧判黑走的是 UpscaleDirAsync 那条路,与它不是同一条 —— 两者都已删除。
    // 【保留】引擎**事前探测**里的判黑(下面 IsBlackProbeOutput;RIFE 探测见 ProbeOutputIsSane):
    // 探测输入是程序自造的渐变/色块图,不依赖用户素材,不会被黑色转场误伤。
    // 【代价(与 2026-09-16 补帧侧裁决同口径)】视频批量路径下引擎真出全黑画面时不再拦:成片可能带黑段,
    // 事前兼容性判定(InterpSizePolicy.JudgeEngineRisk + 开跑前的尺寸/显卡预检)是唯一防线。

    /// <summary>【只给事前探测用】探测产出这一张图是不是无效帧(整帧近全黑【或】任一 1/3 主条带近全黑)。
    /// 同步把"读不出的帧"(0 字节 / 空 / 损坏)视为无效帧返回 true —— ncnn-vulkan 在 50 系/部分驱动上会静默输出
    /// 0KB 空帧(退出码 0 不提示);探测路径宁可按"设备不可用"处理,也不许把空帧当可用设备放过去。
    /// 【判定口径】走 FrameInspect.IsDefectiveFrame = 整帧 ≥95% 近黑【或】任一条 1/3 主条带 ≥95% 近黑:
    /// 实测(ncnn-vulkan,RTX 4060)无效画面更常见的形态是"每帧下 2/3 全黑、上 1/3 正常",整帧口径会漏检。
    /// 【唯一调用方】ProbeEngineGpuOnceAsync 的生产尺寸探测(探测图由程序自造,见该函数 2207-2234 段)。
    /// 【为什么不与下面 IsBlackPng 合并】判据逐字相同(都是 failIsDefect:true),但探测这条路径按
    /// 2026-09-27 的硬约束**冻结**(它是"设备可用性"的唯一判据,不许顺手动);两者各自独立。⚠ **改阈值 / 改采样几何时必须同时改 `NearBlackProbe`与这里**(两处实现逐字相同是有意的:探测路径按 2026-09-27 硬约束**冻结**,不做"委托给另一个函数"的重构,以免动到"设备可用性"的唯一判据)。</summary>
    private static bool IsBlackProbeOutput(string file)
    {
        try
        {
            // 空/0 字节:必然不可解码(旧逻辑 new Bitmap 抛异常被 catch 吞掉返回 false,正是空帧漏检的根源)
            if (!File.Exists(file) || new FileInfo(file).Length == 0) return true;
            using var bmp = new System.Drawing.Bitmap(file);
            if (bmp.Width <= 0 || bmp.Height <= 0) return true;   // 尺寸非法
            var sums = new System.Collections.Generic.List<int>();
            int total = AlhPro.Core.FrameInspect.ForEachSample(bmp.Width, bmp.Height, (x, y) =>
            {
                var p = bmp.GetPixel(x, y);
                sums.Add((int)p.R + (int)p.G + (int)p.B);
            });
            // IsDefectiveFrame = 整帧近全黑【或】任一 1/3 主条带近全黑:
            // 实测无效画面是"下 2/3 全黑、上 1/3 正常",只黑约 66% 像素,整帧口径必然漏检(详见 FrameInspect 注释)。
            return AlhPro.Core.FrameInspect.IsDefectiveFrame(sums.ToArray(), total, bmp.Width, bmp.Height);
        }
        catch { return true; }
    }

    /// <summary>【任务 O1 ③ · 2026-09-13 新增 / 2026-09-27 恢复保留】"引擎 exit=0 却整帧全黑"的防线
    /// (只服务【单图 / 分块成品】路径)。
    /// 为什么必须保留:实测 Real-ESRGAN 在缺 x1 权重时**不提示**,只是把整张图画成全黑(mean=0/uniq=1),
    /// 而单图路径此前没有任何全黑画面防线 → 黑图被静默保存成"超分结果";图片页也没有别的兜底,删掉它就等于
    /// "真实故障静默出黑图且零日志"。
    /// 判据复用既有纯函数:FrameInspect.IsSilentBlackFailure(输出无效帧 且 源帧不是无效帧)
    /// —— **自带源图豁免**:源帧本来就是黑场(夜景/本来就黑的图)时不算引擎故障,不误杀。
    /// 【为什么这条不违反"删掉事后判黑"的裁决】作者要删的是"判黑 ⇒ 改路/重跑/回退"那条链
    /// (黑色转场被误判 ⇒ 整条任务转 ONNX 慢路);本守卫命中即抛可读错误,**不换引擎、不改路线**,
    /// 且单张静帧不存在"黑转场"这回事 ⇒ 不会被素材误伤。
    /// 【视频(批量)路径**不接回**】那条路径的全黑画面降级链按作者要求已删除(2026-09-27),
    /// 这里只守单图/分块成品。</summary>
    internal static void GuardSilentBlackOutput(string input, string output, string engine, string model, int engineScale)
    {
        try
        {
            if (!File.Exists(output)) return;
            if (new FileInfo(output).Length == 0) return;          // 空/无效画面由既有校验处理,不在这里判
            bool outBlack = IsBlackPng(output);                    // 读不出的算问题(failIsDefect: true)
            if (!outBlack) return;
            bool inBlack = IsBlackPngStrict(input);                // 源帧黑场?只判"真近黑",不把没写完当黑
            if (!AlhPro.Core.FrameInspect.IsSilentBlackFailure(inBlack, outBlack)) return;
            string msg = $"超分引擎输出全全黑画面(引擎退出码 0 却整帧全黑):引擎={engine},模型={model},引擎倍数={engineScale}x。"
                + "这通常说明该模型缺少对应倍率的权重(实测:模型只有 x2/x3/x4 时下发 -s 1 会画成纯黑且不提示),"
                + "或显卡驱动/引擎在该尺寸下静默失败。已中止本次输出,请换模型或换倍率后重试(不会把黑图当结果保存)。";
            AppLogger.Warn($"⚠ {msg}");
            throw new InvalidOperationException(msg);
        }
        catch (InvalidOperationException) { throw; }               // 上面那条要抛出去,不能被下面的 catch 吞掉
        catch (Exception ex) { AppLogger.Warn($"⚠ 全黑画面防线判定失败(忽略,不阻塞):{ex.Message.Split('\n')[0]}"); }
    }

    /// <summary>检测单个 PNG 是否近全黑(95% 以上像素 RGB 和 &lt; 24)。
    /// 同步把"读不出的帧"(0 字节 / 空 / 损坏)视为无效帧返回 true —— ncnn-vulkan 在 50 系/部分驱动上会静默输出 0KB 空帧
    /// (退出码 0 不提示),若这里返回 false,空帧会被当成正常帧放行。
    /// 【判定口径】走 FrameInspect.IsDefectiveFrame = 整帧 ≥95% 近黑【或】任一条 1/3 主条带 ≥95% 近黑:
    /// 实测(ncnn-vulkan,RTX 4060)无效画面更常见的形态是"每帧下 2/3 全黑、上 1/3 正常",整帧口径会漏检。
    /// 【2026-09-27 · 用途已收缩】唯一调用方 = 上面的 GuardSilentBlackOutput(单图/分块成品);
    /// 视频批量路径(逐帧判黑 / 目录巡检)与补帧/标定侧的判黑已删除,不许再拿它扩大用途。</summary>
    internal static bool IsBlackPng(string file) => NearBlackProbe(file, failIsDefect: true);

    /// <summary>只判"真·近全黑 / 带状近全黑"(可解码、确实 ≥95% 像素[或某个 1/3 条带]近黑)。
    /// 空/0字节/未写完/解码失败的帧 → false(不算黑)。
    /// 【为什么要与 IsBlackPng 分开】守卫要判"源帧是不是本来就黑场",此时"源帧还没写完/读不出"应当
    /// **不算黑**(否则会把"读不出"当成"素材本来就黑"而放行真实故障);而输出侧读不出应当算问题。
    /// 两者只差 failIsDefect 这一个入参,实现共用 NearBlackProbe。</summary>
    internal static bool IsBlackPngStrict(string file) => NearBlackProbe(file, failIsDefect: false);

    /// <summary>上面两个入口的唯一实现:差别只在"读不出的帧"算不算问题(failIsDefect)。
    /// 判定阈值统一走 AlhPro.Core.FrameInspect(纯函数,可单测)。</summary>
    private static bool NearBlackProbe(string file, bool failIsDefect)
    {
        try
        {
            // 空/0 字节:必然不可解码(旧逻辑 new Bitmap 抛异常被 catch 吞掉返回 false,正是空帧漏检的根源)
            if (!File.Exists(file) || new FileInfo(file).Length == 0) return failIsDefect;
            using var bmp = new System.Drawing.Bitmap(file);
            if (bmp.Width <= 0 || bmp.Height <= 0) return failIsDefect;   // 尺寸非法
            var sums = new System.Collections.Generic.List<int>();
            int total = AlhPro.Core.FrameInspect.ForEachSample(bmp.Width, bmp.Height, (x, y) =>
            {
                var p = bmp.GetPixel(x, y);
                sums.Add((int)p.R + (int)p.G + (int)p.B);
            });
            // IsDefectiveFrame = 整帧近全黑(原语义一字未改)【或】任一 1/3 主条带近全黑:
            // 实测无效画面是"下 2/3 全黑、上 1/3 正常",只黑约 66% 像素,整帧口径必然漏检(详见 FrameInspect 注释)。
            return AlhPro.Core.FrameInspect.IsDefectiveFrame(sums.ToArray(), total, bmp.Width, bmp.Height);
        }
        catch { return failIsDefect; }
    }

    /// <summary>给分块做羽化 alpha:左/上边缘在 overlapPx 内从 0 淡入到 1(右/下保持不透明)。</summary>
    private static void ApplyFeatherAlpha(System.Drawing.Bitmap tile, int overlapPx, bool fadeLeft, bool fadeTop)
    {
        if (!fadeLeft && !fadeTop) return;
        for (int y = 0; y < tile.Height; y++)
        {
            for (int x = 0; x < tile.Width; x++)
            {
                double ax = fadeLeft && x < overlapPx ? (double)(x + 1) / overlapPx : 1.0;
                double ay = fadeTop && y < overlapPx ? (double)(y + 1) / overlapPx : 1.0;
                double a = ax * ay;
                if (a >= 1.0) continue;
                var col = tile.GetPixel(x, y);
                tile.SetPixel(x, y, System.Drawing.Color.FromArgb(
                    (int)Math.Round(a * 255), col.R, col.G, col.B));
            }
        }
    }

    /// <summary>
    /// 目录批处理超分:一次引擎启动处理目录内全部图片(视频逐帧超分用,避免每帧启动引擎)。
    /// 输出文件名与输入同名;非引擎原生倍数(如 1.5x/3x)先按引擎倍数放大,再批量缩放到目标倍数。
    /// pctLo/pctHi = watchStage 逐帧进度的百分比区间(0/0 = 沿用按阶段名硬编码的原区间)。
    /// 【为什么必须由调用方传】视频链路 1x/2x 改为「超分 → 补帧」后,超分排在阶段最前,必须落在 10~45;
    /// 而按名字硬编码的 45~90 是"补帧在前"时代的口径 —— 阶段名不变、区间变了,故不能按名字推。
    /// </summary>
    public static async Task UpscaleDirAsync(string inputDir, string outputDir, string engine, string model,
        double scale, int noise, int gpuId, bool tta,
        IProgress<(int pct, string msg)>? progress = null, CancellationToken ct = default,
        int tileSize = 0, string? watchStage = null,
        int globalBaseFrames = 0, int globalTotalFrames = 0,
        bool preTiled = false, string outFormat = "png",
        int pctLo = 0, int pctHi = 0,
        Action<double>? onEngineReady = null)
    {
        // 【引擎直出 JPG:4K 下实测省 31% 的超分耗时】
        // 实测(2026-09-11,RTX 4060 Laptop,waifu2x models-cunet 2x,1920×1080→3840×2160,同参数同素材各跑 2 次):
        //   引擎写 PNG = 2.98 秒/帧(5.6MB)、写 JPG = **2.02 秒/帧(2.8MB)**、写 webp = 9.99 秒/帧(更慢,勿选)。
        // 原因是 -j 1:1:1 时保存线程只有 1 个 4K 帧的 PNG 压缩压不住 GPU 计算 → 保存成了瓶颈;JPG(q100)快得多。
        // 视频链路本来就要把超分输出统一转成 JPG(q96)再合帧,所以让引擎直出 JPG 是【零画质代价的纯提速】:
        //   省掉引擎的 PNG 压缩 + App 侧的 PNG 解码 + q96 重编码整段(而且 q100 > q96,画质反而更好)。
        // 默认仍为 png(图片路径/分块路径依赖 *.png 枚举,行为一字不变),只在视频链路显式传 "jpg"。
        if (scale <= 0 || scale > 32)
            throw new ArgumentOutOfRangeException(nameof(scale), "放大倍数必须在 0~32 之间");
        if (tileSize <= 0) tileSize = SafeRender.GetVideoTileSize(gpuId);
        // 引擎目录模式下输出目录需已存在
        Directory.CreateDirectory(outputDir);
        var inCount = Directory.EnumerateFiles(inputDir).Count();
        if (inCount == 0)
            throw new InvalidOperationException("批处理输入目录为空");
        // 逐帧汇报(watchStage 非空时):引擎目录模式不输出百分比,轮询输出目录已生成帧数,
        // 像补帧那样逐帧显示"超分 第 N 帧 / 共 M 帧"(仅视频页启用)。
        // 百分比按"全局帧数"计算(globalBase 为本批起始的全局已处理帧数),
        // 否则每批都会从 45 冲到 90,进度虚高、预计时间严重失真。
        var watchDir = watchStage != null ? outputDir : null;
        var watchTotal = watchStage != null ? inCount : 0;

        // 【诊断 · 2026-10-15】本批最终**真正生效**的引擎 exe 与 `-t`(见方法末尾的「超分批次」小结行)。
        // 【为什么必须有】旧日志里只有引擎名(realesrgan)与"路线=ncnn-Vulkan":**看不出选中的是 2026 重编版还是
        // 2022 老版 exe**(FindRealESRGAN 会静默兜底到老版),也看不出 OOM 降级后实际跑的是 512/256/128
        // (调用方「超分诊断」只显示计划值)。而排查"某批静默出全黑画面/少出帧"时,恰好只需要这两项。
        string usedExeName = "";
        int usedTile = 0;
        // 显存不足(如 vkAllocateMemory 失败)时自动降分块重试,避免爆显存进程退出
        async Task RunEngAsync(string exe, Func<int, string> buildArgs, int initialTile = 0, int minSafeTile = 0)
        {
            // 【t 的语义(实测)】0 = 让引擎自己决定分块大小(auto);>0 = 显式指定分块边长。
            // Real-CUGAN 窄边图通过 initialTile/minSafeTile 传入安全下限，禁止 OOM 减半跌破安全阈值。
            int t = initialTile > 0 ? initialTile : AlhPro.Core.RenderPolicy.VideoDirectoryTile(engine, exe, tileSize);
            int attempts = 0;
            usedExeName = Path.GetFileName(exe);
            while (true)
            {
                try
                {
                    usedTile = t;   // 本批"最终生效"的分块(重试时会被下一轮覆盖 ⇒ 成功那一次的值留在这里)
                    await RunEngFallbackGpuAsync(exe, buildArgs(t), progress, ct, watchStage ?? "", watchTotal, watchDir, globalBaseFrames, globalTotalFrames, pctLo, pctHi, onEngineReady, minSafeTile: minSafeTile).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (attempts < 3 && IsVramOom(ex))
                {
                    int nextT = t == 0 ? 512 : Math.Max(64, t / 2);
                    if (nextT == t) throw;
                    if (minSafeTile > 0 && nextT < minSafeTile)
                    {
                        if (t <= minSafeTile)
                        {
                            AppLogger.Warn($"⚠ 显存不足,且当前 Real-CUGAN 分块 -t {t} 已达窄边安全下限 {minSafeTile},停止同卡缩小重试");
                            throw;
                        }
                        nextT = minSafeTile;
                    }
                    attempts++;
                    int prevT = t;
                    t = nextT;
                    AppLogger.Info($"⚠ 降级:显存不足(第 {attempts} 次,原因:{ex.Message.Split('\n')[0]}),分块 {(prevT == 0 ? "auto" : prevT.ToString())}→{t} 重试");
                    progress?.Report((0, $"⚠ 显存不足,自动降低分块 {(prevT == 0 ? "auto" : prevT.ToString())}→{t} 重试(第 {attempts} 次)..."));
                }
            }
        }
        static bool IsVramOom(Exception ex)
        {
            var s = ex.Message ?? "";
            return s.Contains("vkAllocateMemory", StringComparison.OrdinalIgnoreCase)
                || s.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
                || s.Contains("vk::", StringComparison.OrdinalIgnoreCase)
                || s.Contains("memory", StringComparison.OrdinalIgnoreCase);
        }

        // 引擎实际执行的倍数:waifu2x 取最大 2 的幂;realesrgan 的 x4plus 系【只有 4x 权重,必须按原生 4x 跑】,
        // 其余(如 realesr-animevideov3)按目标倍数。
        // 【为什么 x4plus 系不能按目标倍数跑】实测(2026-09-11,同一 1080p 帧、目录批量 + -t 0 -j 1:1:1):
        //   非原生 -s 2 时引擎的输出相对源帧【整体位移】(1080p 源约偏 56×40 像素:与源帧相关 0.71),
        //   而原生 -s 4 时相关 0.999;realesr-animevideov3 两种倍数都是 1.000 —— 引擎是按"模型原生倍率"
        //   计算分块贴回位置的,倍率不匹配时贴回就偏了。视频里表现为"每帧都偏一点、边缘还错",不报任何错。
        // 图片路径一直是按 4x 跑再缩回的(见 UpOneTileAsync 的注释),视频路径此前漏了这一步。
        // 【任务 O1 · 2026-09-13】判定收成唯一来源 Core.EngineScalePolicy:
        //   旧实现 here 是 `Math.Clamp((int)Math.Ceiling(scale), 1, 4)`,scale ≤ 1 时正好落到 1 →
        //   给没有 x1 权重的模型下发 `-s 1` → **输出全黑且 exit=0 不提示**(真机实测)。
        //   现在 Real-ESRGAN 分支绝不返回 1:目标 ≤1x 改走"2x 放大后缩回"(与图片侧同一个手法)。
        var scalePolicy = AlhPro.Core.EngineScalePolicy.Decide(engine, model, scale);
        int engineScale = scalePolicy.EngineScale;
        if (scalePolicy.Reason.Length > 0)
        {
            AppLogger.Warn($"⚠ 超分倍数护栏:{engine} / {model} → 引擎按 {engineScale}x 跑(目标 {scale:0.##}x)。{scalePolicy.Reason}");
            progress?.Report((0, $"⚠ {scalePolicy.Reason}"));
        }

        if (engine == "waifu2x")
        {
            var exe = FindWaifu2x() ?? throw new FileNotFoundException("未找到 waifu2x 引擎");
            var modelDir = Path.Combine(Path.GetDirectoryName(exe)!, model);
            if (!Directory.Exists(modelDir))
                throw new FileNotFoundException($"缺少 waifu2x 模型:{model}。");
            if (engineScale == 1)
            {
                // 与单图路径完全一致:-s 1 在部分机型段错误进程退出,不再直连;
                // 不降噪时直接复制原图,降噪则用 2x 降噪模型处理后缩回 1x(画质更好)
                if (noise < 0)
                {
                    foreach (var f in Directory.EnumerateFiles(inputDir, "*.*")
                        .Where(x => x.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                                 || x.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                                 || x.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                    {
                        // 【一致性】视频侧读批输出按调用方要的扩展名:若输入是 .jpg 而调用方要 png,复制到 .png 名
                        // (字节供 GDI+/ffmpeg 嗅探,可解码),避免"视频读某扩展名却因输入是另一种而得到 0 帧"。
                        // 1x 无降噪分支在视频正常路径不触发,这里统一成 outFormat 只是保持一致。
                        var dest = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(f) + "." + outFormat);
                        File.Copy(f, dest, overwrite: true);
                    }
                    return;
                }
                engineScale = 2;
            }
            // 【2026-09-23 修 A5】这里原来是写死的 `-t 0` —— 而 RunEngAsync 的显存不足降级链
            // (auto→512→256→128) 是把新的 t 当**参数**传进这个 lambda 的 ⇒ 写死 0 等于让降级空转:
            // 日志与进度条都在说"分块 auto→512 重试",实际命令逐字节没变,同一参数白跑 3 次。
            // 每次按实际分块 t 构建命令，首轮采用目标卡预算。
            await RunEngAsync(exe, t => $"-i \"{inputDir}\" -o \"{outputDir}\" -s {engineScale} -n {noise} " +
                $"-t {t} -g {gpuId} -m \"{modelDir}\"{SafeRender.GetEngineThreadArgs()} -f {outFormat}" + (tta ? " -x" : "")).ConfigureAwait(false);
        }
        else if (engine == AlhPro.Core.RealCugan.EngineName)
        {
            // 【2026-09-24】视频真跑的就是这一条(EngineService.UpscaleDirAsync 只有视频流水线在调)。
            // 参数走唯一的 RealCuganArgs:`-n` 是降噪档、`-m` 是权重目录 —— 与 Real-ESRGAN 相反。
            // 先探测首张帧尺寸以应用 Real-CUGAN 窄边安全 -t 护栏，并在 OOM 重试中禁止跌破安全下限。
            var exe = FindRealCugan() ?? throw new FileNotFoundException("未找到 Real-CUGAN 引擎");
            if (engineScale == 1) engineScale = 2;   // 没有 1x 权重(EngineScalePolicy 已保证,这里再兜一道)
            int frameW = 0, frameH = 0;
            try
            {
                var firstImg = EnumerateImageFiles(inputDir).FirstOrDefault();
                if (firstImg != null)
                {
                    using var probe = new System.Drawing.Bitmap(firstImg);
                    frameW = probe.Width;
                    frameH = probe.Height;
                }
            }
            catch { }
            int rcInitialTile = AlhPro.Core.ImageTilePlan.SafeRealCuganTileArg(frameW, frameH, requestedTile: tileSize);
            int rcMinSafeTile = AlhPro.Core.ImageTilePlan.RealCuganMinSafeTile(frameW, frameH);
            AppLogger.Info($"引擎 {engine}/{model} 启动(目录批量):-s {engineScale} " +
                $"-n {AlhPro.Core.RealCugan.Noise(model)} -m {AlhPro.Core.RealCugan.ModelDir(model)} -g {gpuId} -t {rcInitialTile}" +
                (rcMinSafeTile > 0 ? $"(窄边保护下限 {rcMinSafeTile}, 帧尺寸 {frameW}×{frameH})" : ""));
            await RunEngAsync(exe, t => RealCuganArgs(inputDir, outputDir, model, gpuId, engineScale, tta, tile: t, format: outFormat),
                    initialTile: rcInitialTile, minSafeTile: rcMinSafeTile)
                .ConfigureAwait(false);
        }
        else
        {
            var exe = FindRealESRGAN() ?? throw new FileNotFoundException("未找到 Real-ESRGAN 引擎");
            // 同单张路径:显式给出 -m 模型目录 + -n 模型名(缺 -m 会找不到模型加载失败);TTA(-x)在 2022 老引擎上会长时间无响应,故不传
            // 老引擎沿用 auto，2026 版采用目标卡分块。OOM 时按当前值逐级减半。
            await RunEngAsync(exe, t => $"-i \"{inputDir}\" -o \"{outputDir}\" -s {engineScale} -m {AlhPro.Core.EsrganModelDir.For(model)} -n {model} " +
                $"-t {t} -g {gpuId}{SafeRender.GetEngineThreadArgs()} -f {outFormat}").ConfigureAwait(false);
        }

        // 非引擎原生倍数:把整批输出缩放到目标倍数
        if (Math.Abs(engineScale - scale) > 0.001)
        {
            var ratio = scale / engineScale;
            var shrinkFiles = EnumerateImageFiles(outputDir).ToArray();
            if (shrinkFiles.Length > 0)
            {
                // 【2026-10-17 用户反馈】以前这里是 `foreach + Task.Run` 逐帧**串行**缩放,整段只报一条
                // 不动的「输出 2x(引擎 4x 放大后精确调整)...」——4x-only 权重选 2x 时缩回是纯 CPU 活,
                // 用户看到的就是"为什么逐帧缩放、还没有进度"。
                // 现在:按 AlhPro.Core.ShrinkPolicy 有上限并行,每缩完一帧刷新「超分 缩放回 2x 第 N 帧 / 共 M 帧」
                // (≥200 ms 报一次,首末帧必报),进度条落在本批引擎已跑完的位置、不倒退。
                // 结果与文件语义不变:原地覆盖同名文件,无效画面照旧由 GDI+/WinRT 那层抛(调用方的整批回退接住)。
                int shrinkDone = 0;
                int shrinkPct = AlhPro.Core.ShrinkPolicy.Pct(pctLo, pctHi, globalBaseFrames + inCount, globalTotalFrames);
                long lastShrinkReport = 0;
                var shrinkReportLock = new object();
                void ReportShrink(bool force)
                {
                    if (!force && Environment.TickCount64 - Volatile.Read(ref lastShrinkReport) < 200) return;
                    lock (shrinkReportLock)
                    {
                        if (!force && Environment.TickCount64 - lastShrinkReport < 200) return;
                        lastShrinkReport = Environment.TickCount64;
                        progress?.Report((shrinkPct,
                            $"超分 缩放回 {scale:0.##}x 第 {Volatile.Read(ref shrinkDone)} 帧 / 共 {shrinkFiles.Length} 帧"));
                    }
                }
                ReportShrink(force: true);
                try
                {
                    await Parallel.ForEachAsync(
                        shrinkFiles,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = AlhPro.Core.ShrinkPolicy.Workers(Environment.ProcessorCount),
                            CancellationToken = ct,
                        },
                        (f, _) =>
                        {
                            if (globalTotalFrames > 0 && (f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                                ResizeVideoJpeg(f, ratio);
                            else ResizeImage(f, f, ratio);
                            Interlocked.Increment(ref shrinkDone);
                            ReportShrink(force: false);
                            return ValueTask.CompletedTask;
                        }).ConfigureAwait(false);
                }
                finally
                {
                    ReportShrink(force: true);
                }
            }
        }

        var outCount = Directory.EnumerateFiles(outputDir).Count();
        // 【诊断 · 2026-10-15】本批小结(只写日志文件):如实报出"哪支 exe / 最终生效的 -t / 格式 / 帧数"。
        // 【为什么要它】调用方那条「超分诊断」写的是首跑值 `-t 0(自动)`(OOM 降级后实际跑 512/256/128),
        // 而且"引擎少写了几帧"这件事在旧日志里没有任何痕迹 —— 用户报"视频超分失败/合帧失败"时,
        // 诊断包里这两项恰好是唯一能定性的信息。放在 throw 之前 ⇒ 失败那批也留痕。
        AppLogger.Info($"[超分批次] {engine}/{model} · 引擎 {usedExeName} · -s {engineScale} -t {usedTile}{(usedTile == 0 ? "(auto)" : "")} -f {outFormat}"
            + $" · 输入 {inCount} 帧 / 输出 {outCount} 帧");
        if (outCount < inCount)
            AppLogger.Warn($"⚠ 超分批产出不足:输入 {inCount} 帧 / 输出 {outCount} 帧(缺 {inCount - outCount})"
                + $"——引擎 {usedExeName} -t {usedTile}{(usedTile == 0 ? "(auto)" : "")} -f {outFormat};"
                + "调用方会按帧名对账并对缺失帧用源帧兜底(尺寸对齐),不再静默少帧");
        // 【2026-09-27】原先这里还有 ProbeBatchBlackOutputHint(批量输出抽样判黑 → 记 Warn),已按作者要求删除:
        // 那是"引擎产出之后判全黑画面"的事后判定,素材的黑色转场/夜戏会被它反复命中,日志刷屏且误导排查。
        // 代价:引擎静默出黑片时不再有这条线索 —— 输出端黑场自检(只报数字、不参与判定)仍是唯一留痕处。
        if (outCount == 0)
            throw new InvalidOperationException("引擎批处理未生成输出");
    }

    /// <summary>
    /// 输入图片结构完整性校验的薄封装：截断文件原样抛给用户；
    /// 校验自身的 IO 异常只记 Warn，不阻断正常图片（网络盘/权限瞬时抖动时不能误伤）。
    /// 判定逻辑在 AlhPro.Core.ImageInputValidation（纯逻辑，单元测试可直接跑）。
    /// </summary>
    private static void ValidateInputImageStream(string input)
    {
        try
        {
            AlhPro.Core.ImageInputValidation.Validate(input);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("注意：输入图片完整性检查失败(忽略,不阻塞):" + ex.Message.Split('\n')[0]);
        }
    }

    /// <summary>
    /// 收拢引擎实际输出到预期路径:
    /// 引擎对带 alpha 的输入输出 JPG 时会自动把文件名改为 "xxx.jpg.png"(保持 PNG 格式),
    /// 这里检测并处理:PNG 目标直接改名,JPG 目标做真实格式转换。
    /// 同时应用输出码率:JPG 按质量重新编码;PNG 按压缩级别重新保存(无损,只影响文件大小/速度)。
    /// </summary>
    private static void EnsureFinalOutput(string output, float jpgQuality = 0.92f, int pngCompress = 6, string? stagedSource = null)
    {
        var actual = stagedSource ?? (File.Exists(output) ? output :
            (File.Exists(output + ".png") ? output + ".png" : null));
        if (actual == null)
            throw new InvalidOperationException(
                "引擎未生成输出文件:输入图片可能已损坏,或格式不被支持");
        var fi = new FileInfo(actual);
        if (fi.Length == 0)
            throw new InvalidOperationException(
                "引擎输出文件为空(0 字节):输入图片可能无法解码,已视为失败");
        if (stagedSource != null)
        {
            // 分块路径的中间产物（stagedSource）先转码到目标目录的临时文件，
            // 成功后再原子替换 output：取消/转码失败时不会留下半个坏成品。
            var dir = Path.GetDirectoryName(Path.GetFullPath(output));
            if (string.IsNullOrEmpty(dir)) dir = ".";
            var stagedOutput = Path.Combine(dir,
                Path.GetFileNameWithoutExtension(output) + ".part_" + Guid.NewGuid().ToString("N") + Path.GetExtension(output));
            try
            {
                if (output.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    output.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    // 分块中间产物是 PNG：转成真正的 JPG（按用户码率质量）
                    ConvertPngToJpg(actual, stagedOutput, jpgQuality);
                }
                else if (pngCompress < 0)
                {
                    File.Copy(actual, stagedOutput, overwrite: true);
                }
                else
                {
                    using var bmp = new System.Drawing.Bitmap(actual);
                    SavePngWithCompression(bmp, stagedOutput, pngCompress);
                }
                File.Move(stagedOutput, output, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(stagedOutput)) File.Delete(stagedOutput); } catch { /* 清理失败忽略 */ }
            }
            return;
        }
        if (actual == output) return;

        if (output.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
            output.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            // 引擎给了 PNG 内容:转成真正的 JPG(按用户码率质量)
            ConvertPngToJpg(actual, output, jpgQuality);
            // 新生成文件可能被 Defender/索引服务瞬时锁定,删除需重试
            for (int i = 0; i < 5; i++)
            {
                try { File.Delete(actual); break; }
                catch { Thread.Sleep(150); }
            }
        }
        else
        {
            // PNG 目标:引擎输出已是无损 PNG。默认档(pngCompress < 0)=原样无损输出,不额外压缩;
            // 其他档位按用户压缩级别重存(仍无损,只影响文件大小/保存速度)
            if (pngCompress < 0)
            {
                File.Move(actual, output, overwrite: true);
                return;
            }
            try
            {
                using var bmp = new System.Drawing.Bitmap(actual);
                SavePngWithCompression(bmp, output, pngCompress);
            }
            catch
            {
                // 重存失败(如文件被占用)退化为直接改名,不丢结果
                File.Move(actual, output, overwrite: true);
                return;
            }
            for (int i = 0; i < 5; i++)
            {
                try { File.Delete(actual); break; }
                catch { Thread.Sleep(150); }
            }
        }
    }

    /// <summary>把 PNG 转成 JPG(按质量),写入 jpgPath。
    /// 按内容解码(SourceBitmap 按魔数识别),故也接受 .png 名但实际为 JPG 字节的文件;供视频流水线「引擎输出转 JPG」复用。</summary>
    public static void ConvertPngToJpg(string pngPath, string jpgPath, float quality = 0.96f)
        => ConvertPngToJpg(pngPath, jpgPath, quality, 0);

    /// <summary>同上,并可在写 JPG 前顺带做一次「边缘抗锯齿」(edgeSmooth &gt; 0 时;0~100,与图片页同语义)。
    /// 【为什么把视频页的抗锯齿搬到 C#】视频页原先用 ffmpeg 的 sab 滤镜做这一档。2026-09-12 实测(4K JPG 序列):
    ///   加满 6 档后处理滤镜 = 4.88 秒/帧;把「边缘抗锯齿」一档去掉 = 0.10 秒/帧(**差约 48 倍**);
    ///   单个 sab 滤镜单独跑也要 0.90 秒/帧,串进链里更贵。
    /// 同样效果的 C# 实现(与图片页共用 ApplyEdgeSmoothInMemory)4K 单帧 1.19 秒,**多核并行后约 0.1 秒/帧**。
    /// 放在这里做还顺带白赚一次:本方法本来就要把超分后的 PNG 重编码成 JPG(降临时盘),
    /// 抗锯齿在同一张位图上做完再写,**不额外增加一次 JPG 重编码**。
    /// 【2026-09-27】原来自带 `out bool nearBlack`(顺带报告该帧是否无效帧)供超分批的全黑画面降级链使用;
    /// 那条链已按作者要求删除 ⇒ 这里不再做任何判黑,只负责"解码 → (可选)抗锯齿 → 写 JPG"。
    /// 数据:_qa\encbench(编码/滤镜实测)、_qa\imgpost(滤镜逐个计时)。</summary>
    public static void ConvertPngToJpg(string pngPath, string jpgPath, float quality, int edgeSmooth)
    {
        using var img = new System.Drawing.Bitmap(pngPath);
        if (edgeSmooth > 0) ApplyEdgeSmoothInMemory(img, edgeSmooth);
        // 视频中间帧 JPG:直接走 System.Drawing(GDI,转 24bppRgb 规避色偏),不走 WinRT——
        // WinRT BitmapEncoder 在后台/非 UI 线程会系统性抛 HRESULT=0x88982F41(视频处理必失败),
        // 导致每次视频处理都刷"WinRT JPG 编码不可用"日志 + 白试一次。GDI 在后台线程可靠、不刷日志。
        SaveJpegViaGdi(img, jpgPath, quality);
    }

    /// <summary>对【已存在的 JPG】就地做一次「边缘抗锯齿」。
    /// 用途:帧目录里本来就已经是 JPG 的帧(未超分/未补帧、或引擎直接给 JPG 的路径)也要吃到这一档,
    /// 否则同一个开关在不同管线分支下效果不一致。
    /// 【提速·2026-09-13,不改画质】旧实现写 `原文件.aa.jpg` 再 File.Copy 覆盖原帧:同一份 JPG 要多付
    /// "写临时 + 读临时 + 写原文件"三轮全文件 I/O(4K 每帧 2~4MB,12 路并行时是实打实的盘带宽),
    /// 还会在帧目录里多留一批临时文件(临时盘本来就紧张)。现在先在【内存】里把 JPG 编完,
    /// 再用一次 File.WriteAllBytes 覆盖原路径:同一个编码器、同一个 quality、同一批像素 → 输出字节不变,
    /// 而"编码失败/抛异常时原帧一个字节都没被碰"这个安全性反而更强(旧实现在 Copy 阶段原帧已被截断)。
    /// 注意:仍是"就地覆盖",不引入半写风险 —— WriteAllBytes 前原文件已完整编码在内存里。</summary>
    public static void ApplyEdgeSmoothToJpeg(string jpgPath, int strength, float quality)
    {
        byte[] bytes;
        using (var bmp = new System.Drawing.Bitmap(jpgPath))
        {
            ApplyEdgeSmoothInMemory(bmp, strength);
            bytes = EncodeJpegToBytes(bmp, quality);
        }
        File.WriteAllBytes(jpgPath, bytes);
    }

    /// <summary>把位图编码成 JPG 字节(GDI+、24bppRgb、同一质量参数 —— 与 SaveJpegViaGdi 同一条编码路径),
    /// 供"就地覆盖原帧"的场景先在内存里拿到完整字节(见 ApplyEdgeSmoothToJpeg)。</summary>
    private static byte[] EncodeJpegToBytes(System.Drawing.Bitmap bmp, float quality)
    {
        using var ms = new MemoryStream();
        SaveJpegViaGdi(bmp, ms, quality);
        return ms.ToArray();
    }

    /// <summary>
    /// 用 WinRT 编码器写 JPG(颜色准确)。System.Drawing 的 JPG 编码会把颜色严重偏掉
    /// (红→黄绿、蓝→黑),故 JPG 输出统一走这里。阻塞 WinRT 异步(MTA 线程池完成,不会死锁)。
    /// 【兼容修复】部分机型/后台线程上 WinRT BitmapEncoder 会抛 HRESULT(空消息)→ 此前每帧转 JPG 失败
    /// 被替换成深灰占位帧 → 输出整片冻结。现改为 WinRT 失败时回退 System.Drawing(转 24bppRgb 规避色偏),
    /// 保证永远输出真实画面,不再出现占位/冻结帧;并记录 HRESULT 供排查。</summary>
    private static void SaveJpegViaWinRT(System.Drawing.Bitmap bmp, string jpgPath, float quality = 0.92f)
    {
        // 本会话已确认 WinRT 坏 → 直接走 GDI 兜底。原先这层兜底被包在 if(!_winrtJpegBroken) 块【内部】,
        // 闩锁一旦置位,整个方法空返回、一个字节都不写,调用方随后因输出文件缺失而失败(照片 JPG 全断)。
        if (_winrtJpegBroken) { SaveJpegViaGdi(bmp, jpgPath, quality); return; }
        int w = bmp.Width, h = bmp.Height;
        try
        {
            // 转成 32bppArgb 再取像素(System.Drawing 内存布局为 BGRA,需转成 RGBA 给 WinRT)
            using var argb = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(argb))
                g.DrawImage(bmp, 0, 0, w, h);
            var rect = new System.Drawing.Rectangle(0, 0, w, h);
            var data = argb.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            byte[] rgba;
            try
            {
                rgba = new byte[w * h * 4];
                unsafe
                {
                    byte* p0 = (byte*)data.Scan0.ToPointer();
                    for (int y = 0; y < h; y++)
                    {
                        byte* row = p0 + y * data.Stride;
                        int oy = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            int i = x * 4;
                            int o = (oy + x) * 4;
                            rgba[o] = row[i + 2];     // R (内存 BGRA)
                            rgba[o + 1] = row[i + 1]; // G
                            rgba[o + 2] = row[i];     // B
                            rgba[o + 3] = 255;        // A
                        }
                    }
                }
            }
            finally
            {
                argb.UnlockBits(data);
            }

            var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, mem).GetAwaiter().GetResult();
            var props = new Windows.Graphics.Imaging.BitmapPropertySet();
            props.Add("ImageQuality", new Windows.Graphics.Imaging.BitmapTypedValue(
                Math.Clamp(quality, 0.1f, 1.0f), Windows.Foundation.PropertyType.Single));
            encoder.BitmapProperties.SetPropertiesAsync(props).GetAwaiter().GetResult();
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Rgba8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                (uint)w, (uint)h, 96, 96, rgba);
            encoder.FlushAsync().GetAwaiter().GetResult();
            mem.Seek(0);
            using var fs = File.Create(jpgPath);
            mem.AsStreamForRead().CopyTo(fs);
            return;   // WinRT 成功即返回
        }
        catch (Exception ex)
        {
            _winrtJpegBroken = true;
            AppLogger.Warn($"⚠ WinRT JPG 编码不可用({ex.GetType().Name},HRESULT=0x{ex.HResult:X8})——本会话改成 System.Drawing(转 24bppRgb)编码,避免占位/冻结帧;{ex.Message?.Split('\n')[0]}");
        }
        // WinRT 本次失败 → System.Drawing 兜底(真实画面,不再占位/冻结)
        SaveJpegViaGdi(bmp, jpgPath, quality);
    }

    /// <summary>System.Drawing 编码 JPG 的回退路径:转成无 alpha 的 24bppRgb 再编码,规避 GDI+ 对 ARGB 的色偏。</summary>
    private static void SaveJpegViaGdi(System.Drawing.Bitmap bmp, string jpgPath, float quality = 0.92f)
    {
        using var fs = File.Create(jpgPath);
        SaveJpegViaGdi(bmp, fs, quality);
    }

    /// <summary>同 SaveJpegViaGdi,但写到任意流:就地覆盖原帧的场景要"先在内存里编完再落盘",
    /// 只能走流(见 ApplyEdgeSmoothToJpeg / EncodeJpegToBytes)。编码器与质量参数与路径版完全一致。</summary>
    private static void SaveJpegViaGdi(System.Drawing.Bitmap bmp, Stream stream, float quality)
    {
        using var rgb = new System.Drawing.Bitmap(bmp.Width, bmp.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(rgb))
            g.DrawImage(bmp, 0, 0, bmp.Width, bmp.Height);
        var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
        if (codec == null) { rgb.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg); return; }
        using var enc = new System.Drawing.Imaging.EncoderParameters(1);
        enc.Param[0] = new System.Drawing.Imaging.EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, (long)Math.Round(Math.Clamp(quality, 0.1f, 1.0f) * 100.0));
        rgb.Save(stream, codec, enc);
    }

    /// <summary>PNG 无损保存并指定压缩级别(0-9:低=快/文件大,高=慢/文件小;不影响画质)。</summary>
    private static void SavePngWithCompression(System.Drawing.Bitmap bmp, string pngPath, int level)
    {
        var ici = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
            .First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Png.Guid);
        using var ep = new System.Drawing.Imaging.EncoderParameters(1);
        ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(
            System.Drawing.Imaging.Encoder.Compression, (long)Math.Clamp(level, 0, 9));
        bmp.Save(pngPath, ici, ep);
    }

    /// <summary>
    /// 后处理增强(可叠加,顺序从温和到强烈;此处顺序 = 下面 passes.Add 的真实执行顺序):
    /// 去雾 → 减少杂色(中值·按强度混合) → 保留细节(7×7 盒均值反锐化·保护平坦区) → 细节增强(3×3 高通微细节) →
    /// 清晰(大核反锐化·局部对比度) → 钝化蒙版(4 遍盒模糊反锐化·阈值 8 保护平坦区) → 去模糊(理查森-露西反卷积) →
    /// 边缘增强(Sobel 幅值 + 拉普拉斯符号偏置) → 锐化(小核反锐化·无阈值·最强) → 边缘抗锯齿(只磨边缘阶梯)。
    /// 【2026-09 核对】原注释漏了「去雾」与「细节增强」两项、且顺序与实际不符 —— 已按代码改正(仅注释,行为未变)。
    /// </summary>
    /// <param name="path">图片路径(原地处理,按扩展名保存 PNG/JPG)。</param>
    public static void EnhanceImage(string path, int sharpen, int detail,
        int clarity = 0, int deblur = 0, int usm = 0, int edge = 0, int detailEnhance = 0,
        IProgress<(int pct, string msg)>? progress = null,
        int denoise = 0, int aa = 0, int dehaze = 0,
        float jpgQuality = 0.92f, int pngCompress = 6)
    {
        if (sharpen <= 0 && detail <= 0 && clarity <= 0 && deblur <= 0 && usm <= 0 && edge <= 0 && detailEnhance <= 0
            && denoise <= 0 && aa <= 0 && dehaze <= 0) return;
        // 逐项增强:全部在内存里对同一张图处理(只读一次、只存一次,比每项都重读重写快很多)
        var passes = new System.Collections.Generic.List<(string name, System.Action<System.Drawing.Bitmap> run)>();
        if (dehaze > 0)       passes.Add(("去雾", b => ApplyDehazeInMemory(b, dehaze)));
        if (denoise > 0)      passes.Add(("减少杂色", b => ApplyMedianInMemory(b, denoise)));
        // 保留细节:真 CLAHE(分块直方图均衡 + 限幅)→ 提局部对比但天生不过冲(实测白边 0.000%~0.10%)
        if (detail > 0)       passes.Add(("保留细节", b => ApplyClaheInMemory(b, detail)));
        // 细节增强:3×3 高通 + 软门槛(低幅高频=噪声,按比例压掉,只放大成形的微纹理)
        if (detailEnhance > 0) passes.Add(("细节增强", b => ApplyHighFreqInMemory(b, detailEnhance)));
        // 清晰:大半径局部对比,但按【中调权重】缩放 —— 暗部/高光几乎不动(Lightroom Clarity 的本意)
        if (clarity > 0)      passes.Add(("清晰", b => ApplyClarityInMemory(b, clarity)));
        // 钝化蒙版:标准 USM(逐通道、阈值保护平坦区,弱噪声不被放大)
        if (usm > 0)          passes.Add(("钝化蒙版", b => ApplyUnsharpInMemory(b, usm / 100.0 * 1.4, 8, 4)));
        // 去模糊:真·理查森-露西反卷积(核与迭代都随强度连续变化)
        if (deblur > 0)       passes.Add(("去模糊", b => ApplyDeblurInMemory(b, deblur)));
        // 边缘增强:Sobel 边缘掩膜放缩加到原图(只提边,不糊内部)
        if (edge > 0)         passes.Add(("边缘增强", b => ApplyEdgeEnhanceInMemory(b, edge)));
        // 锐化:亮度域高通 + 【边缘加权】(成形边缘多给、平坦区与细纹理少给)→ 不出彩色描边
        if (sharpen > 0)      passes.Add(("锐化", b => ApplySharpenEdgeInMemory(b, sharpen)));
        if (aa > 0)           passes.Add(("边缘抗锯齿", b => ApplyEdgeSmoothInMemory(b, aa)));
        int total = passes.Count, done = 0;
        using var bmp = new System.Drawing.Bitmap(path);
        foreach (var p in passes)
        {
            progress?.Report((done * 100 / Math.Max(1, total), $"画质增强:{p.name}({done + 1}/{total})..."));
            p.run(bmp);
            done++;
        }
        progress?.Report((100, "画质增强:完成"));

        // 只保存一次(临时文件放 temp 目录,避免输出目录出现临时文件)
        var tmpSave = Path.Combine(EngineService.TempRoot, $"imgup_enh_{Guid.NewGuid():N}.png");
        try
        {
            if (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                SaveJpegViaWinRT(bmp, tmpSave, jpgQuality);   // JPG:压缩质量可调
            else if (pngCompress >= 0)
                SavePngWithCompression(bmp, tmpSave, pngCompress);   // PNG 无损:按用户压缩级别
            else
                bmp.Save(tmpSave, System.Drawing.Imaging.ImageFormat.Png);   // 默认档:原样无损保存
            bmp.Dispose();
            File.Copy(tmpSave, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmpSave); } catch { /* 清理失败忽略 */ }
        }
    }

    /// <summary>保留细节:真 CLAHE(Contrast Limited Adaptive Histogram Equalization)。
    /// 做法:在【亮度】上分 8×8 块统计直方图 → 每块按 clip 限幅(超出的计数均摊回全直方图)→
    /// 得到 256 级映射表 → 像素取周围 4 块映射表的双线性插值 → 亮度变化按比例映射回 RGB(不动色相)。
    /// 【为什么换成它 —— 2026-09 实测】原实现自称"CLAHE 风格",实际是 7×7 盒均值反锐化,
    /// 与「锐化/清晰/钝化蒙版/细节增强」是同一个算子(改动图两两相关 0.83~0.98),叠起来只叠白边。
    /// 换成真 CLAHE 之后:①它与锐化族的改动图相关 ≈ **−0.02~−0.05(完全正交)**,是六个档里
    /// 唯一"提局部对比但天生不出白边"的(实测 over% 0.000~0.101,而同强度锐化族是 0.235~1.63);
    /// ②边缘几乎无损(压缩/Real-ESRGAN 基底 edgePSNR 23.19→23.34,干净 waifu2x 38.37→37.63)。
    /// 代价:它提的是"局部明暗层次"而不是拉普拉斯方差,所以 detail 指标基本不动(99%~101%)——
    /// 指标看不见它,得看图。强度 ×0.2 映射(实测不降压时 25 档就 −4.6dB,过猛)。
    /// 数据:_qa\imgpost\imgpost_sharpen.txt / imgpost_sharpen_overlap.txt。</summary>
    private static void ApplyClaheInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        const int tiles = 8;
        if (w < tiles * 2 || h < tiles * 2) return;
        double amount = Math.Clamp(strength / 100.0 * 0.2, 0.0, 1.0);
        const double clipFactor = 2.0;
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n];
            var g = new byte[n];
            var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        b[idx + x] = row[i];
                        g[idx + x] = row[i + 1];
                        r[idx + x] = row[i + 2];
                    }
                }
            }
            // ① 亮度
            var lum = new byte[n];
            for (int i = 0; i < n; i++)
                lum[i] = (byte)Math.Clamp((int)Math.Round(0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i]), 0, 255);
            // ② 每块直方图 → 限幅 → 映射表
            int tw = (w + tiles - 1) / tiles, th = (h + tiles - 1) / tiles;
            var lut = new byte[tiles * tiles][];
            int clip = Math.Max(1, (int)(clipFactor * (tw * th) / 256.0));
            for (int ty = 0; ty < tiles; ty++)
            {
                for (int tx = 0; tx < tiles; tx++)
                {
                    int x0 = tx * tw, x1 = Math.Min(w, x0 + tw);
                    int y0 = ty * th, y1 = Math.Min(h, y0 + th);
                    var hist = new int[256];
                    int cnt = 0;
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++) { hist[lum[y * w + x]]++; cnt++; }
                    int excess = 0;
                    for (int i = 0; i < 256; i++) if (hist[i] > clip) { excess += hist[i] - clip; hist[i] = clip; }
                    if (cnt > 0 && excess > 0)
                    {
                        int share = excess / 256, rest = excess % 256;
                        for (int i = 0; i < 256; i++) hist[i] += share;
                        for (int i = 0; i < rest; i++) hist[i]++;
                    }
                    var map = new byte[256];
                    int acc = 0;
                    for (int i = 0; i < 256; i++)
                    {
                        acc += hist[i];
                        map[i] = (byte)Math.Clamp((int)Math.Round(acc * 255.0 / Math.Max(1, cnt)), 0, 255);
                    }
                    lut[ty * tiles + tx] = map;
                }
            }
            // ③ 双线性插值取映射值 → 按比例映射回 RGB → 与原图按强度混合
            for (int y = 0; y < h; y++)
            {
                double fy = (y - th / 2.0) / th;
                int ty0 = (int)Math.Floor(fy);
                double wy = fy - ty0;
                int tyA = Math.Clamp(ty0, 0, tiles - 1), tyB = Math.Clamp(ty0 + 1, 0, tiles - 1);
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    int v = lum[i];
                    double fx = (x - tw / 2.0) / tw;
                    int tx0 = (int)Math.Floor(fx);
                    double wx = fx - tx0;
                    int txA = Math.Clamp(tx0, 0, tiles - 1), txB = Math.Clamp(tx0 + 1, 0, tiles - 1);
                    double v00 = lut[tyA * tiles + txA][v], v01 = lut[tyA * tiles + txB][v];
                    double v10 = lut[tyB * tiles + txA][v], v11 = lut[tyB * tiles + txB][v];
                    double newY = (v00 * (1 - wx) + v01 * wx) * (1 - wy) + (v10 * (1 - wx) + v11 * wx) * wy;
                    double scale = newY / Math.Max(1.0, v);
                    int nr = (int)Math.Round(r[i] * scale);
                    int ng = (int)Math.Round(g[i] * scale);
                    int nb = (int)Math.Round(b[i] * scale);
                    r[i] = (byte)Math.Clamp((int)Math.Round(r[i] + (nr - r[i]) * amount), 0, 255);
                    g[i] = (byte)Math.Clamp((int)Math.Round(g[i] + (ng - g[i]) * amount), 0, 255);
                    b[i] = (byte)Math.Clamp((int)Math.Round(b[i] + (nb - b[i]) * amount), 0, 255);
                }
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        row[i] = b[idx + x];
                        row[i + 1] = g[idx + x];
                        row[i + 2] = r[idx + x];
                    }
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>清晰:大半径局部对比(8 遍盒模糊 ≈ 半径 7),但按【中调权重】缩放 ——
    /// 权重 = 1 − (|亮度−128|/140)²,中调满给、亮部/暗部几乎不动。这是 Lightroom Clarity 的本意:
    /// 提"通透感"而不是"锐度",所以高光不会像全图锐化那样被顶出白边。
    /// 【与「锐化」的区别】锐化是亮度域 + 边缘加权的小核高通;清晰是大核 + 中调加权的局部对比,
    /// 两者改动图相关 0.85(旧实现两者是 0.98)。增益实测定标 0.5(1.6 时干净基底 25 档就 −6.6dB)。</summary>
    private static void ApplyClarityInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 3 || h < 3) return;
        double amt = Math.Clamp(strength / 100.0, 0.0, 1.0);
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n]; var g = new byte[n]; var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++)
                    { int i = x * 4; b[idx + x] = row[i]; g[idx + x] = row[i + 1]; r[idx + x] = row[i + 2]; }
                }
            }
            var br = (byte[])r.Clone(); var bg2 = (byte[])g.Clone(); var bb = (byte[])b.Clone();
            var tmp = new byte[n];
            for (int p = 0; p < 8; p++)
            {
                BoxBlur(br, tmp, w, h);
                BoxBlur(bg2, tmp, w, h);
                BoxBlur(bb, tmp, w, h);
            }
            for (int i = 0; i < n; i++)
            {
                double y0 = 0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i];
                double t = Math.Abs(y0 - 128.0) / 140.0;
                double wgt = Math.Max(0.0, 1.0 - t * t);
                double k = amt * 0.5 * wgt;
                r[i] = (byte)Math.Clamp((int)Math.Round(r[i] + k * (r[i] - br[i])), 0, 255);
                g[i] = (byte)Math.Clamp((int)Math.Round(g[i] + k * (g[i] - bg2[i])), 0, 255);
                b[i] = (byte)Math.Clamp((int)Math.Round(b[i] + k * (b[i] - bb[i])), 0, 255);
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++)
                    { int i = x * 4; row[i] = b[idx + x]; row[i + 1] = g[idx + x]; row[i + 2] = r[idx + x]; }
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>锐化:在【亮度】上做小核高通(2 遍盒模糊 ≈ 半径 2),并按【局部梯度】加权 ——
    /// 强边缘多给、平坦区与细纹理少给(权重 0.25 + 0.75×梯度归一)。
    /// 【为什么不用原来的写法】原先锐化是"逐通道、全图、无阈值"的 USM:①逐通道处理会在彩色边缘上
    /// 出彩色描边;②全图无差别增强会把噪点和纹理一起提;③它的改动图与「钝化蒙版」相关 0.98,等于同一个旋钮。
    /// 现在改成亮度域 + 边缘加权:实测同强度下白边更少(干净 waifu2x 基底强度 25 时 over% 0.002 vs 钝化蒙版 0.009)、
    /// 与钝化蒙版的相关从 0.98 降到 0.94,与「细节增强」0.92,且不会出彩色描边。</summary>
    private static void ApplySharpenEdgeInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 4 || h < 4) return;
        double amt = Math.Clamp(strength / 100.0, 0.0, 1.0);
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n]; var g = new byte[n]; var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++)
                    { int i = x * 4; b[idx + x] = row[i]; g[idx + x] = row[i + 1]; r[idx + x] = row[i + 2]; }
                }
            }
            var lum = new byte[n];
            for (int i = 0; i < n; i++)
                lum[i] = (byte)Math.Clamp((int)Math.Round(0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i]), 0, 255);
            var blur = (byte[])lum.Clone();
            var tmp = new byte[n];
            BoxBlur(blur, tmp, w, h);
            BoxBlur(blur, tmp, w, h);
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int i = row + x;
                    int gx = (blur[i - w + 1] + 2 * blur[i + 1] + blur[i + w + 1])
                           - (blur[i - w - 1] + 2 * blur[i - 1] + blur[i + w - 1]);
                    int gy = (blur[i + w - 1] + 2 * blur[i + w] + blur[i + w + 1])
                           - (blur[i - w - 1] + 2 * blur[i - w] + blur[i - w + 1]);
                    double mag = Math.Sqrt((double)gx * gx + (double)gy * gy) / 4.0;
                    double wgt = Math.Clamp(mag / 48.0, 0.0, 1.0);
                    double add = amt * 1.5 * (lum[i] - blur[i]) * (0.25 + 0.75 * wgt);
                    r[i] = (byte)Math.Clamp((int)Math.Round(r[i] + add), 0, 255);
                    g[i] = (byte)Math.Clamp((int)Math.Round(g[i] + add), 0, 255);
                    b[i] = (byte)Math.Clamp((int)Math.Round(b[i] + add), 0, 255);
                }
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++)
                    { int i = x * 4; row[i] = b[idx + x]; row[i + 1] = g[idx + x]; row[i + 2] = r[idx + x]; }
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>细节增强(高通提取 + 软门槛):把"原图 − 3×3 盒均值"按强度加回原图,
    /// 但幅值小于门槛(4 级)的部分按比例压掉 —— 低幅高频就是噪声,只有成形的微纹理才被放大。
    /// 【为什么加门槛】原实现是无门槛高通,而半径 1 的高通对噪点最敏感(UI 却写着"温和,不易放大噪点",说反了)。
    /// 加软门槛后同强度下白边过冲更低(压缩/Real-ESRGAN 基底强度 50:over% 0.235 而对等的锐化为 0.315,
    /// PSNR −1.85dB 对 −2.03dB),而且它是六个锐化档里同等清晰度下代价最小的。
    /// 【与「锐化」的区别】这个是全图高通 + 幅值门槛;锐化是亮度域 + 空间(梯度)加权。</summary>
    private static void ApplyHighFreqInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 3 || h < 3) return;
        double amount = strength / 100.0 * 0.7;
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride; int n = w * h;
            var rc = new byte[n]; var gc = new byte[n]; var bc = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++) { byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++) { int i = x * 4; bc[idx + x] = row[i]; gc[idx + x] = row[i + 1]; rc[idx + x] = row[i + 2]; } }
            }
            HighFreqChannel(rc, w, h, amount);
            HighFreqChannel(gc, w, h, amount);
            HighFreqChannel(bc, w, h, amount);
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++) { byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++) { int i = x * 4; row[i] = bc[idx + x]; row[i + 1] = gc[idx + x]; row[i + 2] = rc[idx + x]; } }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>单通道高通增强 + 软门槛:new = orig + (orig − 3×3 盒均值) × amount × gate,
    /// gate = |hp| ≤ 4 时为 0,否则 (|hp|−4)/|hp| —— 低幅高频(噪声)被压掉,成形的微纹理照常放大。</summary>
    private static void HighFreqChannel(byte[] src, int w, int h, double amount)
    {
        const double thr = 4.0;
        var orig = (byte[])src.Clone();
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int sum = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = row + dy * w;
                    for (int dx = -1; dx <= 1; dx++) sum += orig[yy + x + dx];
                }
                int c = orig[row + x];
                double hp = c - sum / 9.0;          // 高频(3×3 盒均值为低频)
                double a = Math.Abs(hp);
                double gate = a <= thr ? 0.0 : (a - thr) / a;   // 软门槛:噪声不放大
                int v = (int)Math.Round(c + amount * hp * gate);
                src[row + x] = (byte)Math.Clamp(v, 0, 255);
            }
        }
    }

    /// <summary>边缘增强:【对称】拉普拉斯锐化 + 边缘加权(2026-09-12 重做机理,档位保留)。
    /// 算法:`v = c + (强度/100) × 0.5 × 归一化拉普拉斯 × 边缘权重`。
    /// 【为什么重做】原实现的两项都"只加正值"(梯度幅值×0.25 + 拉普拉斯**符号**×固定偏置),于是只把边缘
    /// 往亮的方向推 —— 实测**只出白边不出暗边**(over 0.83%→17.78%@50,under 始终 ≈0.05%),是十档里最差的一档。
    /// 换成真正的拉普拉斯(8×中心 − 邻域和,再 /8 归一):暗侧为负、亮侧为正,**天然对称**;再按索伯梯度
    /// (在模糊后的亮度上算,避免被噪声带偏)加权 —— 只动成形的边缘,平坦区与噪点不动。
    /// 【实测(四组基底,出厂代码)】强度 100:
    ///   干净 waifu2x 基底:PSNR 损失 −10.99dB → **−3.65dB**,白边像素 0.027% → **0.002%**,detail 156% → **172%**;
    ///   干净 Real-ESRGAN 基底:−2.91dB → **−1.53dB**,强边缘白边 13.18% → **4.14%**,detail 138% → **196%**;
    /// 且 over/under 由"单边"(0.464%/0.040%)变成**平衡**(0.160%/0.222%)—— 这正是本轮要修的东西。
    /// 数据:_qa\imgpost\imgpost_edgedeblur.txt。</summary>
    private static void ApplyEdgeEnhanceInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 4 || h < 4) return;
        double amt = Math.Clamp(strength / 100.0, 0.0, 1.0);
        const double kGain = 0.5;
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n];
            var g = new byte[n];
            var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        b[idx + x] = row[i];
                        g[idx + x] = row[i + 1];
                        r[idx + x] = row[i + 2];
                    }
                }
            }
            // 边缘权重用"模糊后的亮度"算(与「锐化」同一做法:避免噪声把权重带满)
            var lum = new byte[n];
            for (int i = 0; i < n; i++)
                lum[i] = (byte)Math.Clamp((int)Math.Round(0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i]), 0, 255);
            var blur = (byte[])lum.Clone();
            var tmp = new byte[n];
            BoxBlur(blur, tmp, w, h);
            foreach (var ch in new[] { r, g, b })
            {
                var orig = (byte[])ch.Clone();
                for (int y = 1; y < h - 1; y++)
                {
                    int row = y * w;
                    for (int x = 1; x < w - 1; x++)
                    {
                        int i = row + x;
                        int c = orig[i];
                        int nb = orig[i - w - 1] + orig[i - w] + orig[i - w + 1]
                               + orig[i - 1] + orig[i + 1]
                               + orig[i + w - 1] + orig[i + w] + orig[i + w + 1];
                        double lap = (8.0 * c - nb) / 8.0;                 // 对称:暗侧负、亮侧正
                        int gx = (blur[i - w + 1] + 2 * blur[i + 1] + blur[i + w + 1])
                               - (blur[i - w - 1] + 2 * blur[i - 1] + blur[i + w - 1]);
                        int gy = (blur[i + w - 1] + 2 * blur[i + w] + blur[i + w + 1])
                               - (blur[i - w - 1] + 2 * blur[i - w] + blur[i - w + 1]);
                        double mag = Math.Sqrt((double)gx * gx + (double)gy * gy) / 4.0;
                        double wgt = Math.Clamp(mag / 48.0, 0.0, 1.0);
                        ch[i] = (byte)Math.Clamp((int)Math.Round(c + amt * kGain * lap * wgt), 0, 255);
                    }
                }
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        row[i] = b[idx + x];
                        row[i + 1] = g[idx + x];
                        row[i + 2] = r[idx + x];
                    }
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>在内存 Bitmap 上执行一轮 unsharp 增强(不读盘不存盘,多轮增强共用一张图)。passes = box blur 次数。</summary>
    private static void ApplyUnsharpInMemory(System.Drawing.Bitmap bmp, double amount, int threshold, int passes)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w <= 0 || h <= 0) return;
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            // 通道分离(避免每像素 GetPixel 的开销)
            var r = new byte[n];
            var g = new byte[n];
            var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        b[idx + x] = row[i];
                        g[idx + x] = row[i + 1];
                        r[idx + x] = row[i + 2];
                    }
                }
            }

            var tmp = new byte[n];
            UnsharpChannel(r, tmp, w, h, amount, threshold, passes);
            UnsharpChannel(g, tmp, w, h, amount, threshold, passes);
            UnsharpChannel(b, tmp, w, h, amount, threshold, passes);

            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        row[i] = b[idx + x];
                        row[i + 1] = g[idx + x];
                        row[i + 2] = r[idx + x];
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>
    /// 单通道 unsharp mask:两次 box blur 近似高斯,超出阈值的差异增强。
    /// 注意:必须保留原图副本做差分基底;tmp 最终保存模糊结果,src 写增强结果。
    /// </summary>
    private static void UnsharpChannel(byte[] src, byte[] tmp, int w, int h,
        double amount, int threshold, int passes)
    {
        // 原图副本(差分基底)
        var orig = new byte[src.Length];
        Buffer.BlockCopy(src, 0, orig, 0, src.Length);

        // 多次 box blur 近似更大核的高斯;结束后 tmp = 最终模糊结果
        for (int p = 0; p < Math.Max(1, passes); p++)
            BoxBlur(src, tmp, w, h);

        for (int i = 0; i < src.Length; i++)
        {
            int diff = orig[i] - tmp[i];          // 原图 - 模糊图 = 边缘信息
            int v = Math.Abs(diff) > threshold    // 只有差异超过阈值才增强,否则原样保留
                ? (int)(orig[i] + amount * diff)
                : orig[i];
            src[i] = (byte)Math.Clamp(v, 0, 255);
        }
    }

    /// <summary>水平+垂直 box blur(半径 1),结果写入 src;tmp 为临时缓冲。</summary>
    private static void BoxBlur(byte[] src, byte[] tmp, int w, int h)
    {
        // 水平(仅当 w > 1)
        if (w > 1)
        {
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                tmp[row] = (byte)((src[row] + src[row + 1] + 1) / 2);
                for (int x = 1; x < w - 1; x++)
                    tmp[row + x] = (byte)((src[row + x - 1] + src[row + x] + src[row + x + 1] + 1) / 3);
                tmp[row + w - 1] = (byte)((src[row + w - 2] + src[row + w - 1] + 1) / 2);
            }
        }
        else
        {
            Buffer.BlockCopy(src, 0, tmp, 0, src.Length);
        }
        // 垂直(仅当 h > 1)
        if (h > 1)
        {
            for (int x = 0; x < w; x++)
            {
                src[x] = (byte)((tmp[x] + tmp[w + x] + 1) / 2);
                for (int y = 1; y < h - 1; y++)
                {
                    int i = w * y + x;
                    src[i] = (byte)((tmp[i - w] + tmp[i] + tmp[i + w] + 1) / 3);
                }
                src[w * (h - 1) + x] = (byte)((tmp[w * (h - 2) + x] + tmp[w * (h - 1) + x] + 1) / 2);
            }
        }
        else
        {
            Buffer.BlockCopy(tmp, 0, src, 0, src.Length);
        }
        // tmp = 本次模糊结果(供 unsharp 差分使用)
        Array.Copy(src, tmp, src.Length);
    }

    /// <summary>去雾:标准【暗通道先验(何恺明 DCP)】——估计透射率 + 大气光,反演雾图。
    /// 对"灰蒙/泛白/雾霾"图确实有效(实测人工雾图 PSNR 12.97→21.68dB、edgeBad 83%→24%);
    /// 但对**本来没有雾**的图任何强度都是纯亏(强度 10 已经 PSNR −11dB,强度 30 起 37% 像素被截断)。
    /// 【有效区间只有 40~52,峰值 48】<36 几乎无效、>56 开始毁图(56 档 14% 像素截断、70 档 61%)。
    /// 强度 0-100 映射为 amount(与原图混合比例),上限 1.0 —— 见 _qa\imgpost\measure2.py --haze。
    /// 【2026-09 核对】原注释两处与实现不符(仅注释改正,行为未变):①暗通道最小值滤波实际是
    /// 半径 2 跑 6 遍 = 有效半径 12(25×25 窗口),不是 15×15;②透射率实际用固定常数 229.5 归一,
    /// **大气光 A 并没有进入 t 的计算**(A 只在后面减光幕时用到)。</summary>
    private static void ApplyDehazeInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 3 || h < 3) return;
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n]; var g = new byte[n]; var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++) { int i = x * 4; b[idx + x] = row[i]; g[idx + x] = row[i + 1]; r[idx + x] = row[i + 2]; }
                }
            }
            // ① 暗通道:每像素取 R/G/B 最小值,再做局部最小值滤波(半径 2 × 6 遍 → 有效窗口 25×25)
            var dark = new byte[n];
            for (int i = 0; i < n; i++)
                dark[i] = (byte)Math.Min(r[i], Math.Min(g[i], b[i]));
            // 局部最小值(半径 7,N 次近似更大窗口)
            var tmp = new byte[n];
            for (int p = 0; p < 3; p++) { MinFilter(dark, tmp, w, h, 2); MinFilter(tmp, dark, w, h, 2); }
            // ② 大气光 A = 暗通道最亮前 0.1% 像素的均值(按原亮度)
            var idxByLuma = new int[n];
            for (int i = 0; i < n; i++) idxByLuma[i] = i;
            // 按暗通道值降序排列(取最亮大气光)
            Array.Sort(idxByLuma, (i1, i2) => dark[i2].CompareTo(dark[i1]));
            double aR = 0, aG = 0, aB = 0; int cnt = Math.Max(1, n / 1000);
            for (int k = 0; k < cnt; k++) { int i = idxByLuma[k]; aR += r[i]; aG += g[i]; aB += b[i]; }
            aR /= cnt; aG /= cnt; aB /= cnt;
            // ③ 透射率 t = 1 − ω·dark/229.5(固定归一常数,没用上面估的大气光 A —— 与教科书 DCP 的
            //    t = 1 − ω·dark/A 不同;A 只在下一步减光幕时参与)。加下限防除零/过饱和。
            const double omega = 0.95;
            // 【2026-09 实测重定标】强度映射到 0~0.55,不再是 0~1。
            // 原映射 0~100 → amount 0~1,但实测"能用"的只有 amount 0.40~0.52(峰值 0.48):
            //   · amount < 0.36(即强度 <36)几乎无效;
            //   · amount ≥ 0.56(即强度 ≥56)开始截断:56 档 14% 像素被截断、70 档 61%、100 档 100%。
            // 也就是说原滑杆 8/9 的行程要么没用、要么在毁图。压到 0.55 之后整段行程单调有效
            // (峰值落在强度 ≈87),代价是最浓的雾不如原来"够力"——但原来那个"够力"是拿毁图换的。
            // 数据:_qa\imgpost\measure2.py --haze(人工雾图,最浓 0.75A)。
            double amount = strength / 100.0 * 0.55;
            double tMin = Math.Max(0.05, 1.0 - amount * 0.4);   // 强度越大,可去雾越深(透射率下限越低)
            for (int i = 0; i < n; i++)
            {
                // 归一化透射率(按固定常数归一)
                double t = 1.0 - omega * Math.Min(1.0, dark[i] / (255.0 * 0.9 + 1.0));
                t = Math.Max(tMin, Math.Min(1.0, t));
                int re = (int)((r[i] - amount * aR) / t);
                int ge = (int)((g[i] - amount * aG) / t);
                int be = (int)((b[i] - amount * aB) / t);
                // 与原图按强度混合(强度低时改动小,避免过度)
                r[i] = (byte)Math.Clamp((int)((r[i] * (1 - amount) + re * amount)), 0, 255);
                g[i] = (byte)Math.Clamp((int)((g[i] * (1 - amount) + ge * amount)), 0, 255);
                b[i] = (byte)Math.Clamp((int)((b[i] * (1 - amount) + be * amount)), 0, 255);
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++) { int i = x * 4; row[i] = b[idx + x]; row[i + 1] = g[idx + x]; row[i + 2] = r[idx + x]; }
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>单通道局部最小值滤波(半径 r):用于暗通道先验的 min 窗口。</summary>
    private static void MinFilter(byte[] src, byte[] dst, int w, int h, int r)
    {
        // 水平滑窗最小值
        var tmp = new byte[src.Length];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int lo = byte.MaxValue;
                for (int dx = -r; dx <= r; dx++)
                {
                    int xx = Math.Clamp(x + dx, 0, w - 1);
                    if (src[row + xx] < lo) lo = src[row + xx];
                }
                tmp[row + x] = (byte)lo;
            }
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int lo = byte.MaxValue;
                for (int dy = -r; dy <= r; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1) * w;
                    if (tmp[yy + x] < lo) lo = tmp[yy + x];
                }
                dst[y * w + x] = (byte)lo;
            }
        }
    }

    /// <summary>减少杂色:3×3 中值滤波(保边缘去噪点),**按强度线性混合** —— 0 = 原图,100 = 两遍中值的完整效果。
    /// 【为什么从"开关"改成"连续"(2026-09 逐档实测)】原实现是 `strength > 50` 时再跑一遍中值,
    /// 于是 101 个滑块位置只有 **2 个不同结果**(实测强度 10/30/50 三档输出逐像素完全相同,70/90/100 也相同),
    /// 用户想"少降一点"做不到 —— 一开就是满力。而全力的 3×3 中值对 **1 像素宽的细结构**
    /// (发丝/细描边)是 100% 抹掉(1080p 细线靶标实测保留率 0.0%,2px/3px 的线则完全不受影响)。
    /// 但中值本身不该扔:四组真实基底上它都是净收益(真实素材 PSNR +0.02~+0.42dB、带颗粒素材最高 +7.86dB),
    /// 比双边/Sigma 等候选都更会去颗粒。所以要修的是**力度不连续**,不是算子。
    /// 新映射:细结构保留率随强度线性(25→75%、50→50%、75→25%、100→0%),强度 100 与旧的 51+ 档逐像素一致。
    /// 数据与对照图:_qa\imgpost\(measure.py / measure2.py / measure4.py / measure5.py)。</summary>
    private static void ApplyMedianInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 3 || h < 3) return;
        double amount = Math.Clamp(strength / 100.0, 0.0, 1.0);
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n];
            var g = new byte[n];
            var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        b[idx + x] = row[i];
                        g[idx + x] = row[i + 1];
                        r[idx + x] = row[i + 2];
                    }
                }
            }
            // 目标 = 两遍中值(旧的"彻底"档);再与原图按强度线性混合 → 力度连续可调
            var tr = (byte[])r.Clone();
            var tg = (byte[])g.Clone();
            var tb = (byte[])b.Clone();
            MedianChannel(tr, w, h);
            MedianChannel(tr, w, h);
            MedianChannel(tg, w, h);
            MedianChannel(tg, w, h);
            MedianChannel(tb, w, h);
            MedianChannel(tb, w, h);
            for (int i = 0; i < n; i++)
            {
                r[i] = (byte)Math.Clamp((int)Math.Round(r[i] + (tr[i] - r[i]) * amount), 0, 255);
                g[i] = (byte)Math.Clamp((int)Math.Round(g[i] + (tg[i] - g[i]) * amount), 0, 255);
                b[i] = (byte)Math.Clamp((int)Math.Round(b[i] + (tb[i] - b[i]) * amount), 0, 255);
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        row[i] = b[idx + x];
                        row[i + 1] = g[idx + x];
                        row[i + 2] = r[idx + x];
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>单通道 3×3 中值滤波(边缘保留型降噪);原地写 src,输入副本取自 orig。</summary>
    private static void MedianChannel(byte[] src, int w, int h)
    {
        var orig = new byte[src.Length];
        Buffer.BlockCopy(src, 0, orig, 0, src.Length);
        // 固定 9 元素窗口,用选择排序取中值(避免每次分配数组)
        var win = new byte[9];
        for (int y = 0; y < h; y++)
        {
            int rowBase = y * w;
            for (int x = 0; x < w; x++)
            {
                int k = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1) * w;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = Math.Clamp(x + dx, 0, w - 1);
                        win[k++] = orig[yy + xx];
                    }
                }
                // 插入排序(9 元素),取第 5 小(中值)
                for (int i = 1; i < 9; i++)
                {
                    byte v = win[i];
                    int j = i - 1;
                    while (j >= 0 && win[j] > v) { win[j + 1] = win[j]; j--; }
                    win[j + 1] = v;
                }
                src[rowBase + x] = win[4];
            }
        }
    }

    /// <summary>真·去模糊:理查森-露西(Richardson-Lucy)反卷积。对运动/散焦/高斯类模糊有真实复原效果,
    /// 区别于 unsharp 反锐化(后者只是"增强边缘",对真模糊无效)。用高斯核 + 若干次迭代(强度决定迭代数)。
    /// 迭代次数随强度线性(3~10 次);核半径 1、强度 ≥60 时改 2(**60 是一条隐藏台阶**,效果不连续)。
    /// 【2026-09 核对】原注释末尾"并在最后与轻微锐化补一下边缘"在函数体里**不存在**(仅注释改正,行为未变)——
    /// 这才是交接说明里想找的那处注释与实现不符(「减少杂色」那条 51+ 中值其实是有的)。
    /// 另:>900 万像素时本函数会**静默退化成 unsharp**(见下方 px 判断),UI 未披露这一点。
    /// 实测(压缩/Real-ESRGAN 基底,强度 10):PSNR 34.99→33.41(−1.58dB)、强边缘过冲 0.83%→9.22%,
    /// 而超分后的图本身并不模糊 —— 也就是说在"先超分再做后处理"的既有流程里它基本是纯亏。</summary>
    private static void ApplyDeblurInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 3 || h < 3) return;
        // 【超大图保护】RL 反卷积迭代多次+3通道,内存/耗时随像素数线性增长。
        // >400 万像素(约2000×2000)时降低迭代,>900 万像素(约4K)时改用简单 unsharp 兜底(避免内存峰值/超长耗时)。
        long px = (long)w * h;
        // 【2026-09 改】迭代从 3~10 降到 2~6:配合下面的"过冲钳制"后,多迭代只增加振铃与耗时,
        // 实测 6 次已经拿到全部有效复原(图越不糊,多迭代越是白烧时间 —— 1080p 一帧 3.75 秒主要花在这)。
        int iter = Math.Max(2, Math.Min(6, (int)Math.Round(2 + strength / 100.0 * 4)));
        if (px > 9_000_000) { ApplyUnsharpInMemory(bmp, strength / 100.0 * 1.5, 2, 6); return; }
        if (px > 4_000_000) iter = Math.Max(2, iter - 2);   // 大图收敛快,减迭代防卡太久
        // 【2026-09 改】核半径原来是"强度 ≥60 时从 1 跳到 2"—— 效果在 60 处有台阶(实测 50→70 档
        // detail 反而掉、PSNR 也掉)。改成【连续 sigma】:支撑半径固定 3,σ = 0.6 + 强度/100×1.6,
        // 于是强度是单调的,不再有隐藏的跳变点。
        const int kernelR = 3;
        int ksz = kernelR * 2 + 1;
        var k1d = new double[ksz];
        double ksum = 0; double sigma = 0.6 + strength / 100.0 * 1.6;
        for (int dx = -kernelR; dx <= kernelR; dx++)
        {
            double v = Math.Exp(-(dx * dx) / (2 * sigma * sigma));
            k1d[dx + kernelR] = v; ksum += v;
        }
        for (int i = 0; i < k1d.Length; i++) k1d[i] /= ksum;

        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride; int n = w * h;
            var r = new byte[n]; var g = new byte[n]; var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++) { byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++) { int i = x * 4; b[idx + x] = row[i]; g[idx + x] = row[i + 1]; r[idx + x] = row[i + 2]; } }
            }
            // 归一化到 0..1 双精度数组做 RL
            double[] R = ToDouble(r), G = ToDouble(g), B = ToDouble(b);
            // 【过冲钳制(2026-09-12)】预先把"观测图的 3×3 局部范围"算出来,RL 每轮迭代后把估计值夹回这个
            // 范围(±6 级余量)。RL 是病态问题:输入本来不糊时会把噪点当细节放大,并产生振铃/白边
            // (实测原实现强度 10 档就把强边缘过冲像素从 0.83% 推到 9.22%,干净 Real-ESRGAN 基底强度 50 到 22.49%)。
            // 钳制后实测:干净基底强度 100 的白边 2.211%→0.552%、PSNR 损失 −5.10dB→−2.50dB,细节仍有 136%。
            var lo = new double[n]; var hi = new double[n];
            BuildLocalRange(R, lo, hi, w, h);
            R = RichardsonLucy(R, w, h, k1d, kernelR, iter, lo, hi);
            BuildLocalRange(G, lo, hi, w, h);
            G = RichardsonLucy(G, w, h, k1d, kernelR, iter, lo, hi);
            BuildLocalRange(B, lo, hi, w, h);
            B = RichardsonLucy(B, w, h, k1d, kernelR, iter, lo, hi);
            // 写回(RL 结果可能轻微过冲,收紧)
            for (int i = 0; i < n; i++)
            {
                r[i] = (byte)Math.Clamp((int)Math.Round(R[i] * 255.0), 0, 255);
                g[i] = (byte)Math.Clamp((int)Math.Round(G[i] * 255.0), 0, 255);
                b[i] = (byte)Math.Clamp((int)Math.Round(B[i] * 255.0), 0, 255);
            }
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++) { byte* row = p0 + y * stride; int idx = y * w;
                    for (int x = 0; x < w; x++) { int i = x * 4; row[i] = b[idx + x]; row[i + 1] = g[idx + x]; row[i + 2] = r[idx + x]; } }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>算"观测图的 3×3 局部范围"作为 RL 每轮迭代的钳制上下界(留 ±6 级余量,保留一点过冲空间)。
    /// 这是标准的"不让复原结果跑出局部动态范围"约束,专治反卷积的振铃/白边。</summary>
    private static void BuildLocalRange(double[] obs, double[] lo, double[] hi, int w, int h)
    {
        const double margin = 6.0 / 255.0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double mn = 1.0, mx = 0.0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1) * w;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        double v = obs[yy + Math.Clamp(x + dx, 0, w - 1)];
                        if (v < mn) mn = v;
                        if (v > mx) mx = v;
                    }
                }
                lo[y * w + x] = mn - margin;
                hi[y * w + x] = mx + margin;
            }
        }
    }

    /// <summary>理查森-露西反卷积:单通道,已知一维可分离(高斯)核。迭代增强高频复原。
    /// lo/hi 非空时每轮迭代后做【过冲钳制】(夹回观测图的局部范围)—— 治振铃/白边,见调用处注释。</summary>
    private static double[] RichardsonLucy(double[] obs, int w, int h, double[] k1d, int kr, int iter,
        double[]? lo = null, double[]? hi = null)
    {
        int n = w * h;
        var est = (double[])obs.Clone();   // 初始估计 = 退化图
        var blur = new double[n];
        var rel = new double[n];
        for (int it = 0; it < iter; it++)
        {
            // ① 估计图卷积核 → 模拟退化(blur = est ⊛ k)
            SepConv(est, blur, w, h, k1d, kr);
            // ② 比值 = 观测 / 退化(加微小值防除零)
            for (int i = 0; i < n; i++) rel[i] = obs[i] / Math.Max(1e-6, blur[i]);
            // ③ 比值再卷积核(相关 = 翻转核卷积),更新估计
            SepConv(rel, blur, w, h, k1d, kr);
            for (int i = 0; i < n; i++) est[i] *= Math.Max(0.0, blur[i]);
            // ④ 过冲钳制(可选):把估计值夹回观测图的局部动态范围
            if (lo != null && hi != null)
                for (int i = 0; i < n; i++)
                    est[i] = Math.Min(hi[i], Math.Max(lo[i], est[i]));
        }
        return est;
    }

    /// <summary>单通道可分离卷积(水平+垂直,对称高斯核),边框 clamped。RL 前向退化/后向更新用。</summary>
    private static void SepConv(double[] src, double[] dst, int w, int h, double[] k1d, int kr)
    {
        int n = w * h;
        var tmp = new double[n];
        // 水平
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                double acc = 0;
                for (int dx = -kr; dx <= kr; dx++)
                {
                    int xx = Math.Clamp(x + dx, 0, w - 1);
                    acc += src[row + xx] * k1d[dx + kr];
                }
                tmp[row + x] = acc;
            }
        }
        // 垂直
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                double acc = 0;
                for (int dy = -kr; dy <= kr; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1) * w;
                    acc += tmp[yy + x] * k1d[dy + kr];
                }
                dst[row + x] = acc;
            }
        }
    }

    private static double[] ToDouble(byte[] a)
    {
        var d = new double[a.Length];
        for (int i = 0; i < a.Length; i++) d[i] = a[i] / 255.0;
        return d;
    }

    /// <summary>边缘抗锯齿:只对"3×3 邻域最大差 ≥ 16"的像素向邻域均值靠拢,磨平阶梯感;强度越大混合越多(最多 55%)。
    /// 【2026-09 核对】原注释写"平坦区域完全不动,细节不糊" —— 前半对,后半过强:阈值是**局部对比度**,
    /// 任何局部对比 ≥16 的纹理都会被混掉 0.55 的均值,实测 detail 也真的在掉
    /// (压缩/Real-ESRGAN 基底 54.1→36.1@50→23.1@100)。它是十档里唯一"所有客观指标单调变好"的一档
    /// (PSNR/edgePSNR 升、白边降),代价就是拿细节换干净。</summary>
    private static void ApplyEdgeSmoothInMemory(System.Drawing.Bitmap bmp, int strength)
    {
        int w = bmp.Width, h = bmp.Height;
        if (w < 3 || h < 3) return;
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int n = w * h;
            var r = new byte[n];
            var g = new byte[n];
            var b = new byte[n];
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        b[idx + x] = row[i];
                        g[idx + x] = row[i + 1];
                        r[idx + x] = row[i + 2];
                    }
                }
            }
            // 逐通道边缘平滑:纯逻辑已抽到 AlhPro.Core.EdgeSmooth(可单测:边界列/平坦区/舍入都有断言钉住)。
            // 语义与抽走前逐字节一致,只是把"每像素 9 次 clamp + 9 次索引乘加"换成"内部像素无 clamp"的快路径。
            AlhPro.Core.EdgeSmooth.Channel(r, w, h, strength);
            AlhPro.Core.EdgeSmooth.Channel(g, w, h, strength);
            AlhPro.Core.EdgeSmooth.Channel(b, w, h, strength);
            unsafe
            {
                byte* p0 = (byte*)data.Scan0.ToPointer();
                for (int y = 0; y < h; y++)
                {
                    byte* row = p0 + y * stride;
                    int idx = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        row[i] = b[idx + x];
                        row[i + 1] = g[idx + x];
                        row[i + 2] = r[idx + x];
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    // 单通道边缘平滑的算法已【迁到】AlhPro.Core.EdgeSmooth.Channel(纯逻辑 + 单测钉住:边界列、平坦区、
    // 舍入都与朴素实现逐字节比对,见 AlhPro.Tests.EdgeSmoothTests)。
    // 【为什么不留一份在这里】两份同样的算法必然会分叉 —— 一份被改画面变了、另一份没变,而这一档的语义
    // 就是"成片画质",必须在唯一一处定义、并有测试保护。原实现(每像素 9 次 Math.Clamp)的等价性
    // 由测试里的朴素参考实现覆盖。

    /// <summary>
    /// 用 WinRT 图像解码器把任意图片转码为标准 8 位 PNG(临时目录)。
    /// 用于引擎解码失败的输入(部分 PNG/特殊编码),转码后重试处理。
    /// </summary>
    public static async Task<string> ConvertToStandardPngAsync(string input)
    {
        // 引擎解码失败后的重试转码也不能绕过截断检查：否则坏 JPEG 会被 WIC 补成灰底 PNG 后继续超分。
        ValidateInputImageStream(input);
        var outPath = Path.Combine(EngineService.TempRoot, $"imgup_conv_{Guid.NewGuid():N}.png");
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(input);
        using var stream = await file.OpenReadAsync();
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        // 显式转成标准 8 位 RGBA(不取文件原生格式,16 位等特殊编码才能被引擎读取)
        var pixels = await decoder.GetPixelDataAsync(
            Windows.Graphics.Imaging.BitmapPixelFormat.Rgba8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
            new Windows.Graphics.Imaging.BitmapTransform(),
            Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        using var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, mem);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Rgba8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
            decoder.PixelWidth, decoder.PixelHeight, decoder.DpiX, decoder.DpiY,
            pixels.DetachPixelData());
        await encoder.FlushAsync();
        mem.Seek(0);
        using var fs = File.Create(outPath);
        await mem.AsStreamForRead().CopyToAsync(fs);
        return outPath;
    }

    /// <summary>不小于 n 的最小 2 的幂(waifu2x 只接受 2 的幂倍数)。
    /// 非 2 的幂倍率(如 3x/1.5x)用「更高倍数放大再缩回」,比「低倍数放大再拉伸」更清晰(不吞画质)。</summary>
    internal static int CeilPowerOfTwo(double n) => AlhPro.Core.PathUtil.CeilPowerOfTwo(n);

    /// <summary>把图片高保真缩放到精确尺寸后写回 outputPath(保持 PNG 格式)。
    /// 源 Bitmap 持有文件句柄,须先释放再覆盖,故先写临时文件(先写临时、src 释放后再覆盖目标)。</summary>
    public static void ResizeImageTo(string path, string outputPath, int width, int height)
    {
        var guid = Guid.NewGuid().ToString("N");
        var tmp = Path.Combine(EngineService.TempRoot, $"imgup_resize_{guid}.png");
        var tmpJpg = Path.Combine(EngineService.TempRoot, $"imgup_resize_{guid}.jpg");
        // 按目标扩展名保存:JPG 目标用 WinRT 编码(否则 PNG 字节装进 .jpg 文件,格式契约被破坏,且 System.Drawing JPG 会色偏)
        bool isJpg = outputPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                     outputPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
        try
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            try
            {
                using (var src = new System.Drawing.Bitmap(path))
                {
                    using var dst = new System.Drawing.Bitmap(w, h);
                    using (var g = System.Drawing.Graphics.FromImage(dst))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                        g.DrawImage(src, 0, 0, w, h);
                    }
                    // 【修复 全全黑画面】JPG 分支此前直接写 outputPath——视频流水线里 outputPath==path,而 src Bitmap 仍持有该文件句柄,
                    // File.Create 触发共享冲突 → 走 catch → 每帧都被换成深灰占位。改成也先写临时文件,src 释放后再覆盖目标。
                    if (isJpg) SaveJpegViaWinRT(dst, tmpJpg);
                    else dst.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                }
                // 此处 src/dst 已释放,可安全覆盖目标
                if (isJpg) File.Move(tmpJpg, outputPath, overwrite: true);
                else File.Copy(tmp, outputPath, overwrite: true);
            }
            catch (Exception ex)
            {
                // 【兜底】源帧损坏/0字节/非图像(引擎偶发写出无效画面或磁盘不足截断)→ GDI+ 读源抛
                // "Parameter is not valid"。此时【不能删帧/不跳过】——合帧按编号连续读,缺帧会造成编号断档 → ffmpeg 提前停止/输出截断。
                string head = ex.Message.Split('\n')[0];
                if (head.Length > 70) head = head[..70];
                AppLogger.Warn($"⚠ 缩回:源帧损坏({Path.GetFileName(path)})——{head};已用同尺寸占位帧替代,合帧不中断");
                using var ph = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(ph))
                {
                    g.Clear(System.Drawing.Color.FromArgb(24, 24, 24));   // 深灰,avoid 全黑画面被误判为损坏
                }
                if (isJpg) SaveJpegViaWinRT(ph, tmpJpg);
                else ph.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                if (isJpg) File.Move(tmpJpg, outputPath, overwrite: true);
                else File.Copy(tmp, outputPath, overwrite: true);
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* 清理失败忽略 */ }
            try { File.Delete(tmpJpg); } catch { /* 清理失败忽略 */ }
        }
    }

    // 文件兼容路线只对工作目录内的中间帧使用。编码完整后再覆盖，不在并发工作线程上启动 WinRT。
    private static void ResizeVideoJpeg(string path, double factor)
    {
        using var data = new MemoryStream();
        using (var src = new System.Drawing.Bitmap(path))
        {
            int w = Math.Max(1, (int)Math.Round(src.Width * factor));
            int h = Math.Max(1, (int)Math.Round(src.Height * factor));
            using var dst = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(dst))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(src, 0, 0, w, h);
            }
            SaveJpegViaGdi(dst, data, 0.92f);
        }
        using var output = File.Create(path);
        data.WriteTo(output);
    }

    /// <summary>把图片按 factor 高保真缩放后写回原路径(保持 PNG 格式)。
    /// 注意:源 Bitmap 持有文件句柄,须先释放再覆盖,故先写临时文件。</summary>
    private static void ResizeImage(string path, string outputPath, double factor)
    {
        var tmp = Path.Combine(EngineService.TempRoot, $"imgup_resize_{Guid.NewGuid():N}.png");
        try
        {
            using (var src = new System.Drawing.Bitmap(path))
            {
                int w = Math.Max(1, (int)Math.Round(src.Width * factor));
                int h = Math.Max(1, (int)Math.Round(src.Height * factor));
                using var dst = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(dst))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.DrawImage(src, 0, 0, w, h);
                }
                // 按输出扩展名保存:JPG 目标写 JPG(否则 PNG 字节装进 .jpg 文件,格式契约被破坏)
                if (outputPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    outputPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    SaveJpegViaWinRT(dst, tmp);   // 用 WinRT 编码,避免 System.Drawing JPG 色偏
                }
                else
                {
                    dst.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            File.Copy(tmp, outputPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* 清理失败忽略 */ }
        }
    }

    /// <summary>
    /// 区域放大:先从原图裁剪 (x,y,w,h) 像素区域,再放大输出(只输出选区放大图)。
    /// 坐标会自动做越界保护。
    /// </summary>
    public static async Task<string> UpscaleRegionAsync(
        string input, string output, int x, int y, int w, int h,
        string engine, string model, int scale, int noise,
        int gpuId, bool tta,
        IProgress<(int pct, string msg)>? progress = null,
        CancellationToken ct = default)
    {
        var tmp = Path.Combine(EngineService.TempRoot, $"imgup_crop_{Guid.NewGuid():N}.png");
        try
        {
            progress?.Report((0, "裁剪选区..."));
            await Task.Run(() =>
            {
                using var src = new System.Drawing.Bitmap(input);
                // 越界保护
                x = Math.Clamp(x, 0, Math.Max(0, src.Width - 1));
                y = Math.Clamp(y, 0, Math.Max(0, src.Height - 1));
                w = Math.Clamp(w, 1, src.Width - x);
                h = Math.Clamp(h, 1, src.Height - y);
                using var cropped = src.Clone(
                    new System.Drawing.Rectangle(x, y, w, h), src.PixelFormat);
                cropped.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
            }, ct).ConfigureAwait(false);

            return await UpscaleAsync(tmp, output, engine, model,
                scale, noise, gpuId, tta, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* 清理失败忽略 */ }
        }
    }
}
