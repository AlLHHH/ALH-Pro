// GpuInfo.cs — 枚举显卡适配器全名(注册表 PnP 显卡类)
// 显示名与引擎 -g 编号对应:GPU 0 = 第一块(通常为主显卡),依次类推。
using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace ALHPro;

public static class GpuInfo
{
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>常见虚拟显示器/基础适配器关键字(过滤,避免把虚拟设备当 GPU)。</summary>
    private static readonly string[] VirtualKeywords =
    {
        "Microsoft 基本显示适配器",
        "Microsoft Basic Display",
        "IddDriver",
        "Oray",
        "Virtual Display",
        "Virtual Display Adapter",
        "Indirect Display",
    };

    /// <summary>单次枚举注册表得到的显卡结构化记录（名称、驱动版本、显存 GB 同源绑定，避免并行数组错位）。</summary>
    public readonly record struct RegistryGpuEntry(string Name, string DriverVersion, double? VramGb);

    /// <summary>单次枚举注册表显卡类键：按子键顺序读取名称、驱动版本与 64 位显存，
    /// 同名多条记录时合并去重（优先保留非空驱动版本与非空显存）。</summary>
    public static List<RegistryGpuEntry> GetRegistryAdapters()
    {
        var raw = new List<(string Name, string DriverVersion, double? VramGb)>();
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (baseKey == null) return new List<RegistryGpuEntry>();
            foreach (var sub in baseKey.GetSubKeyNames())
            {
                using var k = baseKey.OpenSubKey(sub);
                // 优先取完整型号,其次驱动描述
                var name = k?.GetValue("HardwareInformation.AdapterString") as string;
                if (string.IsNullOrWhiteSpace(name))
                    name = k?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(name)) continue;
                name = name.Trim();
                if (IsVirtual(name)) continue;
                var ver = k?.GetValue("DriverVersion") as string;
                string cleanVer = string.IsNullOrWhiteSpace(ver) ? "" : ver.Trim();
                // HardwareInformation.qwMemorySize = 64 位字节数(REG_QWORD),>4GB 不溢出(AdapterRAM 是 32 位会溢出)
                ulong? bytes = null;
                try
                {
                    var rawMem = k?.GetValue("HardwareInformation.qwMemorySize");
                    if (rawMem is ulong u) bytes = u;
                    else if (rawMem is int i && i > 0) bytes = (ulong)i;
                    else if (rawMem != null) bytes = Convert.ToUInt64(rawMem);
                }
                catch { }
                double? gb = bytes is > 0 ? bytes / 1073741824.0 : null;
                raw.Add((name, cleanVer, gb));
            }
        }
        catch { /* 读取失败返回空 */ }
        var merged = AlhPro.Core.GpuVisibility.MergeRegistryRows(raw);
        var entries = new List<RegistryGpuEntry>(merged.Count);
        foreach (var r in merged)
            entries.Add(new RegistryGpuEntry(r.Name, r.DriverVersion, r.VramGb));
        return entries;
    }

    /// <summary>枚举显卡型号名称;顺序即 GPU 编号(与引擎 -g 参数对应)。
    /// 与 <see cref="GetDriverVersions"/>、<see cref="GetAdapterVramGb"/> 源自同一份 <see cref="GetRegistryAdapters"/> 结果，长度恒相等。
    /// 失败或全被过滤时返回空,UI 使用默认项。</summary>
    public static List<string> GetAdapterNames()
        => GetRegistryAdapters().ConvertAll(e => e.Name);

    /// <summary>显卡驱动版本列表(与 GetAdapterNames 同源同序;取不到时为空字符串)。
    /// 来源:注册表显卡类键的 DriverVersion(Windows 通用,NVIDIA/AMD/Intel 都读得到)。</summary>
    public static List<string> GetDriverVersions()
        => GetRegistryAdapters().ConvertAll(e => e.DriverVersion);

    /// <summary>核显识别(跳过):Intel UHD/Iris/HD Graphics 与新版"Intel(R) Graphics"命名、AMD Radeon(TM) Graphics 核显。
    /// AMD 核显名覆盖:无型号 "Radeon Graphics / Radeon(TM) Graphics"、APU 核显 "680M/780M/480M..."、
    /// Vega 核显 "Vega 3~11"("RX Vega 56/64" 是独显,排除);独显均为 RX 5/6/7xxx、Radeon Pro 等,不受影响。</summary>
    public static bool IsIntegratedGPU(string n)
    {
        if (string.IsNullOrEmpty(n)) return true;
        if (n.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            if (n.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)) return true;
            if (n.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase)) return true;
            // APU 核显:如 Radeon(TM) 680M / 780M / 480M ...(RX 独显不含 "M" 后缀型号)
            if (System.Text.RegularExpressions.Regex.IsMatch(n,
                @"Radeon(\(TM\))?\s*(?:[3-9]\d{2}M|1\d{2}M)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
            // Vega 核显:Vega 3/5/6/7/8/9/10/11(RX Vega 56/64 是独显,必须排除)
            // 与 AlhPro.Core/GpuName.IsIntegrated 保持同一份正则(两处必须同步改,已实测 10/10 正确):
            // 不能写成 (?:3|4|...|11)(?!(?:56|64)) —— 交替组只吃一位数字,前瞻会在剩下的 "6"/"4" 上求值,
            // 于是前瞻恒成功,"RX Vega 56/64" 被判成核显。改用"后面不能再跟数字"。
            if (System.Text.RegularExpressions.Regex.IsMatch(n,
                @"Vega\s*(?:10|11|[3-9])(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
        }
        if (!n.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return false;
        return n.Contains("UHD", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Iris", StringComparison.OrdinalIgnoreCase)
            || n.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Intel(R) Graphics", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Intel(R) Iris", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>设备优先级分数(越大越该用):核显=0(不选),NVIDIA=4,AMD 独显=3,Intel Arc=2,其他独显=1。</summary>
    public static int ScoreDeviceName(string n)
    {
        if (string.IsNullOrEmpty(n) || IsIntegratedGPU(n)) return 0;
        if (n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || n.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || n.Contains("RTX", StringComparison.OrdinalIgnoreCase))
            return 4;
        if (n.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (n.Contains("Arc", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 1;
    }

    /// <summary>推荐索引(优先独显;独显内 NVIDIA &gt; AMD &gt; Intel Arc;全核显/未知时推荐 0)。</summary>
    public static int GetRecommendedIndex(List<string> names)
    {
        int bestIdx = -1, bestScore = -1;
        for (int i = 0; i < names.Count; i++)
        {
            var n = names[i];
            int score = ScoreDeviceName(n);
            if (score <= 0) continue;
            if (score > bestScore) { bestScore = score; bestIdx = i; }
        }
        return bestIdx >= 0 ? bestIdx : (names.Count > 0 ? 0 : -1);
    }

    /// <summary>生成下拉标签列表("GPU N · 型号",推荐项带标记)与推荐索引（基于当前活跃注册表卡，排除早年换卡幽灵残余）。</summary>
    public static (List<string> labels, int recommended) BuildLabels()
    {
        var names = GetActiveAdapterNames();
        var labels = new List<string>();
        for (int i = 0; i < names.Count; i++)
            labels.Add($"GPU {i} · {names[i]}");
        var rec = GetRecommendedIndex(names);
        if (rec >= 0 && rec < labels.Count)
            labels[rec] += " (推荐)";
        return (labels, rec);
    }

    /// <summary>返回当前活跃主显卡的驱动版本号（优先匹配当前选中的引擎卡名，其次活跃推荐独显），
    /// 基于结构化 <see cref="GetActiveRegistryAdapters"/> 读取，不再盲取注册表第 0 条或依赖并行数组位置。</summary>
    public static string GetActivePrimaryDriverVersion()
    {
        try
        {
            var raw = GetRegistryAdapters();
            if (raw.Count == 0) return "";
            var active = GetActiveRegistryAdapters(raw);
            if (active.Count == 0) return "";

            string targetName = "";
            try
            {
                if (AppSettings.GpuIndex >= 0)
                    targetName = GetEngineDeviceName(AppSettings.GpuIndex);
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(targetName))
            {
                foreach (var entry in active)
                {
                    if (!string.IsNullOrWhiteSpace(entry.DriverVersion)
                        && AlhPro.Core.GpuSelectionRules.NameMatches(entry.Name, targetName))
                        return entry.DriverVersion;
                }
            }

            var activeNames = active.ConvertAll(e => e.Name);
            int recIdx = GetRecommendedIndex(activeNames);
            int primaryIdx = recIdx >= 0 && recIdx < active.Count ? recIdx : 0;
            if (!string.IsNullOrWhiteSpace(active[primaryIdx].DriverVersion))
                return active[primaryIdx].DriverVersion;

            foreach (var entry in active)
                if (!string.IsNullOrWhiteSpace(entry.DriverVersion)) return entry.DriverVersion;
        }
        catch { }
        return "";
    }

    /// <summary>返回过滤掉「已拔除历史旧显卡」幽灵残余后的当前活跃注册表结构化行（名称/驱动/显存严格同源）。
    /// 使用 <see cref="AlhPro.Core.GpuVisibility.FilterActiveRegistryNames"/> 与严格型号匹配
    /// <see cref="AlhPro.Core.GpuVisibility.MatchesAnyDistinct"/> 过滤；结果为空时保守回退原始表。</summary>
    public static List<RegistryGpuEntry> GetActiveRegistryAdapters(
        IReadOnlyList<RegistryGpuEntry>? rawEntries = null,
        IReadOnlyList<string>? engineNames = null,
        IReadOnlyList<string>? dxgiNames = null)
    {
        var raw = rawEntries ?? GetRegistryAdapters();
        if (raw.Count == 0) return new List<RegistryGpuEntry>();
        try
        {
            var eng = engineNames ?? VulkanCheck.Devices.Select(d => d.Name).ToList();
            List<string> dxgi;
            if (dxgiNames != null) dxgi = new List<string>(dxgiNames);
            else
            {
                dxgi = new List<string>();
                try { foreach (var a in EngineService.HardwareDxgiAdapters()) dxgi.Add(a.Name); } catch { }
            }
            var present = new List<string>();
            try { foreach (var a in GpuStatusProbe.Query()) present.Add(a.Name); } catch { }

            var rawRows = new List<(string Name, string DriverVersion, double? VramGb)>(raw.Count);
            foreach (var e in raw) rawRows.Add((e.Name, e.DriverVersion, e.VramGb));
            var filtered = AlhPro.Core.GpuVisibility.FilterActiveRegistryRows(rawRows, present, eng, dxgi);
            if (filtered.Count > 0)
            {
                var result = new List<RegistryGpuEntry>(filtered.Count);
                foreach (var r in filtered) result.Add(new RegistryGpuEntry(r.Name, r.DriverVersion, r.VramGb));
                return result;
            }
        }
        catch { }
        return new List<RegistryGpuEntry>(raw);
    }

    /// <summary>返回过滤掉「已拔除历史旧显卡」幽灵残余后的当前活跃注册表显卡名。
    /// 若 SetupAPI 查询为空或过滤结果为空则保守回退原始表，绝不丢失笔记本 MUX 隐藏独显告警。</summary>
    public static List<string> GetActiveAdapterNames(
        IReadOnlyList<string>? rawNames = null,
        IReadOnlyList<string>? engineNames = null,
        IReadOnlyList<string>? dxgiNames = null)
    {
        var raw = rawNames ?? GetAdapterNames();
        if (raw.Count == 0) return new List<string>();
        try
        {
            var eng = engineNames ?? VulkanCheck.Devices.Select(d => d.Name).ToList();
            List<string> dxgi;
            if (dxgiNames != null) dxgi = new List<string>(dxgiNames);
            else
            {
                dxgi = new List<string>();
                try { foreach (var a in EngineService.HardwareDxgiAdapters()) dxgi.Add(a.Name); } catch { }
            }
            var present = new List<string>();
            try { foreach (var a in GpuStatusProbe.Query()) present.Add(a.Name); } catch { }
            var filtered = AlhPro.Core.GpuVisibility.FilterActiveRegistryNames(raw, present, eng, dxgi);
            if (filtered.Count > 0) return filtered;
        }
        catch { }
        return new List<string>(raw);
    }

    /// <summary>引擎真实枚举的显卡名(按引擎 -g 编号取)。无引擎枚举时回退当前活跃注册表按索引取。
    /// 供"引擎 id 作为索引"的边界使用——不能直接用注册表顺序索引(AMD 核显+NVIDIA 独显双卡机上两者顺序相反)。</summary>
    public static string GetEngineDeviceName(int engineId)
    {
        if (engineId < 0) return "";
        try
        {
            var d = VulkanCheck.Devices.FirstOrDefault(x => x.Id == engineId);
            if (!string.IsNullOrWhiteSpace(d.Name)) return d.Name;
        }
        catch { }
        try
        {
            var names = GetActiveAdapterNames();
            if (engineId < names.Count) return names[engineId];
        }
        catch { }
        return "";
    }

    /// <summary>引擎真实枚举的 GPU 数量(0=未枚举/无 GPU);供"引擎 id 是否越界"判定用。
    /// 与 GetEngineDeviceName 同源(VulkanCheck.Devices),不再用注册表数量去比对引擎 id。</summary>
    public static int EngineDeviceCount
    {
        get
        {
            try { if (VulkanCheck.Devices.Count > 0) return VulkanCheck.Devices.Count; } catch { }
            return GetAdapterNames().Count;
        }
    }

    /// <summary>推荐的计算设备【引擎 -g 编号】:与 BuildGpuLabels 口径一致——得分最高的非核显;否则第一张。
    /// 供首次启动默认/自动适配用(不再把"注册表推荐索引"当作引擎 id,双卡机上两者编号可能相反)。</summary>
    public static int GetRecommendedEngineId()
    {
        try
        {
            var devs = VulkanCheck.Devices;
            if (devs.Count > 0)
            {
                int best = -1, bestScore = -1;
                foreach (var d in devs)
                {
                    int s = ScoreDeviceName(d.Name);
                    if (s > bestScore) { bestScore = s; best = d.Id; }
                }
                return best >= 0 ? best : devs[0].Id;
            }
        }
        catch { }
        try
        {
            int rec = GetRecommendedIndex(GetActiveAdapterNames());
            return rec >= 0 ? rec : 0;
        }
        catch { return 0; }
    }

    internal static bool IsVirtual(string name)
    {
        foreach (var kw in VirtualKeywords)
        {
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 用注册表 64 位 qwMemorySize 读每块显卡的显存(单位 GB)。比 nvidia-smi 通用:NVIDIA/AMD/Intel 都读得到,
    /// 且是 64 位值,不受 &gt;4GB 溢出影响。虚拟适配器(无 qwMemorySize)跳过。
    /// 与 <see cref="GetAdapterNames"/>、<see cref="GetDriverVersions"/> 源自同一份 <see cref="GetRegistryAdapters"/> 结果，长度恒相等(可 null=取不到)。
    /// </summary>
    public static List<double?> GetAdapterVramGb()
        => GetRegistryAdapters().ConvertAll(e => e.VramGb);

    /// <summary>主要独立显卡(得分最高非核显)的显存 GB;取不到返回 null。
    /// 基于结构化 <see cref="GetActiveRegistryAdapters"/> 读取，杜绝幽灵旧卡子串误配与同名错位。</summary>
    public static double? GetDiscreteVramGb()
    {
        try
        {
            var active = GetActiveRegistryAdapters();
            if (active.Count == 0) return null;
            var activeNames = active.ConvertAll(e => e.Name);
            // 取得分最高的非核显(与推荐一致);若全核显则取第一块
            int bestIdx = GetRecommendedIndex(activeNames);
            if (bestIdx < 0) bestIdx = 0;
            return active[bestIdx].VramGb;
        }
        catch { return null; }
    }
}
