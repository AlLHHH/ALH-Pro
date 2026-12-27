using System.Text.RegularExpressions;

namespace AlhPro.Core;

/// <summary>
/// 显卡名 → 家族判定(纯字符串逻辑,可单测)。硬件枚举留在 EngineService/VulkanCheck,这里只认名字。
/// 判错方向的代价不对称:漏判 50 系会让 ncnn-Vulkan 崩(有真机探测兜底);
/// 误判则会把好卡悄悄降到更慢的 ONNX 路线,用户只看到"变慢"、日志里也没有任何异常。
/// </summary>
public static class GpuName
{
    /// <summary>消费级 Blackwell 一律叫 "RTX 50xx";专业卡另有 "RTX PRO 6000 Blackwell" 这种写法。</summary>
    private static readonly Regex BlackwellConsumer =
        new(@"RTX\s*50\d{2}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BlackwellWord =
        new(@"\bBlackwell\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>名字里同样含 "RTX 50xx" 但【不是】Blackwell、且完全支持 ncnn-Vulkan 的卡:
    /// "NVIDIA RTX 5000 Ada Generation"、"NVIDIA RTX 5880 Ada Generation"、"Quadro RTX 5000"(Turing)。
    /// 只写 RTX\s*50\d{2} 会把这些卡一并推到 ONNX —— 白白损失速度,用户侧没有任何提示错误可查。</summary>
    private static readonly Regex OlderArchWord =
        new(@"\b(Ada|Turing|Ampere|Hopper|Pascal|Volta|Quadro)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>该显卡名是否属于 RTX 50 系(Blackwell)——2022 版 ncnn-Vulkan 引擎在其上会退出。</summary>
    public static bool IsBlackwell(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (OlderArchWord.IsMatch(name)) return false;
        return BlackwellConsumer.IsMatch(name) || BlackwellWord.IsMatch(name);
    }

    private static readonly Regex AdaConsumer =
        new(@"RTX\s*40\d{2}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AdaWord =
        new(@"\bAda\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PreAdaArchWord =
        new(@"\b(Turing|Ampere|Pascal|Volta|Maxwell|Kepler|Quadro)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AmpereConsumer =
        new(@"(?:RTX\s*30\d{2}|RTX\s*A\d{3,4}|\bAmpere\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LegacyNvidiaRegex =
        new(@"(?:RTX\s*20\d{2}|GTX\s*(?:16|10|[6-9])\d{2}|Quadro\s+RTX\s*[3-8]000|TITAN\s+(?:RTX|V|X)|\b(?:Turing|Pascal|Maxwell|Kepler)\b)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 是否属于具备大 L2 缓存的现代 NVIDIA 架构（Ada Lovelace RTX 40 系 / Blackwell RTX 50 系，含对应专业卡）。
    /// 排除 Microsoft Direct3D12 转译层与 Quadro RTX 4000/5000 等 Turing 架构旧专业卡。
    /// 用于内存超分决定是否启用高并发小分块（256 × 4T）。
    /// </summary>
    public static bool IsLargeL2Nvidia(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || IsD3D12Translation(name) || !IsNvidia(name)) return false;
        if (PreAdaArchWord.IsMatch(name)) return false;
        return IsBlackwell(name) || AdaConsumer.IsMatch(name) || AdaWord.IsMatch(name);
    }

    /// <summary>
    /// 是否属于较早期 NVIDIA 架构（Turing RTX 20/16 系、Pascal GTX 10 系及更早架构，如 RTX 2060 SUPER）。
    /// 这类显卡 L2 缓存较小（如 4MB）且在旧驱动/多并发 Vulkan 队列下更易出现显存抖动或队列争抢，
    /// 内存超分优先采用单流大块策略以减少 PCIe 同步往返并避免爆显存。
    /// </summary>
    public static bool IsLegacyNvidia(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || IsD3D12Translation(name) || !IsNvidia(name)) return false;
        if (IsLargeL2Nvidia(name)) return false;
        return LegacyNvidiaRegex.IsMatch(name);
    }

    /// <summary>
    /// 是否属于 Ampere 现代 NVIDIA 架构（RTX 30 系消费卡及 RTX A 系列专业卡，排除 D3D12 转译层与旧架构）。
    /// 供内存超分在大显存 30 系（如 3060 12G / 3080 / 3090）上恢复 4T/2T 吞吐，而不被连带压低。
    /// </summary>
    public static bool IsAmpereNvidia(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || IsD3D12Translation(name) || !IsNvidia(name)) return false;
        if (IsLargeL2Nvidia(name) || IsLegacyNvidia(name)) return false;
        return AmpereConsumer.IsMatch(name);
    }

    /// <summary>
    /// 将 Windows 注册表 NVIDIA 驱动版本（如 "32.0.15.7283" / "27.21.14.5671"）换算为对外分支号
    /// （如 572.83 / 456.71）。规则：WDDM 驱动倒数第二段为 10+百位（13→3xx, 14→4xx, 15→5xx, 16→6xx），
    /// 末段 4 位数字 ABCD 对应十位/个位与小数（AB.CD）。格式不符时返回 null。
    /// </summary>
    public static double? ParseNvidiaDriverBranch(string? registryVersion)
    {
        if (string.IsNullOrWhiteSpace(registryVersion)) return null;
        var m = Regex.Match(registryVersion.Trim(), @"(?:^|\.)(\d+)\.(\d{4})$");
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out int third) || third < 10) return null;
        if (!int.TryParse(m.Groups[2].Value, out int abcd)) return null;
        int hundreds = (third - 10) * 100;
        int ab = abcd / 100;
        int cd = abcd % 100;
        return hundreds + ab + cd / 100.0;
    }

    /// <summary>设备名集合里是否存在 Blackwell(多卡机:只要有一张 50 系就按 50 系走)。</summary>
    public static bool AnyIsBlackwell(IEnumerable<string?> names) => names.Any(IsBlackwell);

    /// <summary>该显卡名是否是 NVIDIA 卡(消费级 GeForce / 专业 Quadro、RTX/GTX 各代,含移动版)。
    /// 【为什么需要它 · F2,2026-09-13 自检】原来的"免探测快速通道"判据是 <c>!HasNonNvidiaGpu()</c>,
    /// 它看的是【整机】有没有 AMD/Intel 显卡,而不是"要用的那张卡":混显笔记本(Intel 核显 + N 卡)
    /// 因此永远走不了快速通道 —— 每个首次任务都要白等一次生产帧尺寸探测(最坏 60 秒),
    /// 而它们要用的恰恰就是那张纯 NVIDIA 独显。改为按目标 gpuId 的那张卡判定后,这个函数就是第一步。
    /// 实测口径:本机与用户机器上真实枚举到的设备名(见 AlhPro.Tests/GpuNameNvidiaTests)。
    /// 注意:它【不排除】D3D12 转译层那种伪装名(名字里确实有 NVIDIA),调用方必须再排除
    /// <see cref="IsD3D12Translation"/> —— 否则会把"跑起来出无效画面"的设备当成可用。</summary>
    public static bool IsNvidia(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return Regex.IsMatch(name, @"\b(NVIDIA|GeForce|Quadro|RTX|GTX|Tesla)\b",
                             RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    /// <summary>D3D12 转译层(Mesa Dozen 等)伪装成的"Vulkan"设备,名字形如
    /// "Microsoft Direct3D12 (NVIDIA GeForce RTX 4060 Laptop GPU)"。ncnn 会把它当普通 Vulkan 设备枚举、
    /// 编号还夹在原生设备中间,但经其计算的补帧/超分输出是【无效画面】(真机:插值帧整帧红噪点+底部黑带,
    /// 源帧正常);名字含 NVIDIA/RTX 又会被打分算法当成独显推荐。判错代价不对称:漏判 = 用户拿到损坏视频
    /// 且日志无异常;误判 = 剔除一个本可用的设备(而同一块物理卡的原生 Vulkan 设备总在表里,不会无路可走)。</summary>
    public static bool IsD3D12Translation(string? name)
        => !string.IsNullOrWhiteSpace(name)
           && name.StartsWith("Microsoft Direct3D12", StringComparison.OrdinalIgnoreCase);

    /// <summary>该显卡名是否属于【核显/集成显卡】(纯字符串判定,可单测)。
    /// 独立显卡全部返回 false: NVIDIA GeForce/RTX、AMD RX/Radeon Pro、Intel Arc/独显等。
    /// 与 UI 工程 GpuInfo.IsIntegratedGPU 同口径 —— 统一搬进 Core,供设备路由「选独显不落核显」判定。</summary>
    public static bool IsIntegrated(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase)) return true;
            // APU 核显:如 Radeon(TM) 680M / 780M / 480M ...(RX 独显不含 "M" 后缀型号)
            if (System.Text.RegularExpressions.Regex.IsMatch(name,
                @"Radeon(\(TM\))?\s*(?:[3-9]\d{2}M|1\d{2}M)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
            // Vega 核显:Vega 3/5/6/7/8/9/10/11(RX Vega 56/64 是独显,必须排除)
            // 【为什么不能写成 (?:3|4|...|11)(?!\s*(?:56|64))】那样交替组只吃掉【一位】数字,
            // 前瞻随即在剩下的 "6"/"4" 上求值 → "\s*56" 永远匹配不上 → 前瞻恒成功 →
            // "RX Vega 56/64" 被判成核显(实测确认)。改用"后面不能再跟数字":(?!\d)。
            // 实测 10 个真实卡名全部正确:RX Vega 56 / 64 / 56 8GB / 64 Liquid → 独显;
            // Vega 3 / 8 / 11 / Radeon(TM) Vega 8 Graphics → 核显;RX 580 与 Radeon(TM) Graphics 不受影响。
            if (System.Text.RegularExpressions.Regex.IsMatch(name,
                @"Vega\s*(?:10|11|[3-9])(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
        }
        if (!name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return false;
        return name.Contains("UHD", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Iris", StringComparison.OrdinalIgnoreCase)
            || name.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Intel(R) Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Intel(R) Iris", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>设备优先级分数(越大越该用):核显=0(不选),NVIDIA=4,AMD 独显=3,Intel Arc=2,其他独显=1。
    /// 与 UI 工程 GpuInfo.ScoreDeviceName 同口径 —— 统一搬进 Core,供设备路由取「最佳独显」。</summary>
    public static int Score(string? name)
    {
        if (string.IsNullOrEmpty(name) || IsIntegrated(name)) return 0;
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RTX", StringComparison.OrdinalIgnoreCase))
            return 4;
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 1;
    }
}
