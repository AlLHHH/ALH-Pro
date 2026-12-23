using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AlhPro.Core;

/// <summary>一个 Vulkan 枚举到的计算设备(编号 + 真实名字),供纯逻辑重解析。</summary>
public readonly record struct GpuDeviceEntry(int Id, string? Name);

public enum GpuResolveAction
{
    /// <summary>保持当前设置(用户选中的编号仍在设备表里,或无法唯一匹配)。</summary>
    KeepCurrent,
    /// <summary>使用 <see cref="GpuResolveDecision.TargetId"/> 指向的设备。</summary>
    UseDevice,
    /// <summary>当前编号已不在设备表里,需要调用方实测最佳可用卡后再调一次。</summary>
    NeedFallback,
}

public readonly record struct GpuResolveDecision(GpuResolveAction Action, int TargetId);

/// <summary>成对的计算设备设置(引擎编号 + 真实设备名)。名称始终是真实枚举名(或空串=未探测/无名称),不编造。</summary>
public readonly record struct GpuSelection(int Id, string Name);

/// <summary>
/// 计算设备按名字重解析的纯逻辑(可单测)。
/// 【背景】引擎 -g 编号不是稳定身份,同一张卡两次启动之间编号可能互换;所以设置里同时存
/// GpuIndex + GpuName,启动自检/手动重检后按名字在当前设备表里重新定位编号。
/// 【口径】
///   · 唯一匹配 → 明确按匹配设备重定位(即使编号换了);
///   · 同型号多卡(多个同名命中)且当前编号仍是有效设备 → 保留当前选择,绝不取"首个命中";
///   · GpuName 为空或旧名(无命中)且当前编号仍在设备表里 → 保留用户当前选择,不回退"最佳卡";
///   · 只有当前编号确实不在设备表里(设备消失/编号整体变化)才回退实测最佳可用卡。
/// </summary>
public static class GpuSelectionRules
{
    private static readonly HashSet<string> NoiseTokens = new(StringComparer.Ordinal)
    {
        // 厂商/系列前后缀与通用形态词:驱动与注册表写法差异只在这些词上,型号数字/后缀(Ti/Super/XT…)不在此列。
        "nvidia", "amd", "intel", "geforce", "radeon", "arc",
        "laptop", "gpu", "graphics", "series", "tm", "r",
    };

    /// <summary>把显卡名拆成归一化 token:统一小写、去掉 (TM)/(R)/™/® 标点,GeForce 归并为 NVIDIA。</summary>
    public static IReadOnlyList<string> NameTokens(string? name)
    {
        var raw = new List<string>();
        if (string.IsNullOrWhiteSpace(name)) return raw;
        string s = name!.ToLowerInvariant()
            .Replace("(tm)", " ").Replace("(r)", " ")
            .Replace("™", " ").Replace("®", " ");
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0) { raw.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) raw.Add(sb.ToString());

        var tokens = new List<string>(raw.Count);
        foreach (var tok in raw)
        {
            string mapped = tok == "geforce" ? "nvidia" : tok;
            // "NVIDIA GeForce RTX 4060" → [nvidia, nvidia, rtx, 4060] → 合并相邻重复的 nvidia
            if (mapped == "nvidia" && tokens.Count > 0 && tokens[^1] == "nvidia") continue;
            tokens.Add(mapped);
        }
        return tokens;
    }

    /// <summary>两个设备名是否指同一张卡。只允许在 token 边界上省略厂商/通用后缀,
    /// 不再用任意子串包含(旧实现还先 Replace("r","") 把 GeForce/Radeon/RTX 全改坏)。</summary>
    public static bool NameMatches(string? a, string? b)
    {
        var x = NameTokens(a);
        var y = NameTokens(b);
        if (x.Count == 0 || y.Count == 0) return false;
        if (x.SequenceEqual(y, StringComparer.Ordinal)) return true;

        var longer = x.Count > y.Count ? x : y;
        var shorter = x.Count > y.Count ? y : x;
        if (longer.Count == shorter.Count) return false;

        // 在较长 token 序列里找较短的连续子序列(如 "RTX 4060" 落在 "NVIDIA GeForce RTX 4060 Laptop GPU"),
        // 并要求两侧多出来的词全部只是厂商/通用噪声词;型号后缀(Ti/Super/XT/数字差异等)不在此列 ⇒ 不误配。
        for (int start = 0; start + shorter.Count <= longer.Count; start++)
        {
            bool seq = true;
            for (int i = 0; i < shorter.Count; i++)
                if (!string.Equals(longer[start + i], shorter[i], StringComparison.Ordinal)) { seq = false; break; }
            if (!seq) continue;
            bool extraOk = true;
            for (int i = 0; i < start; i++)
                if (!NoiseTokens.Contains(longer[i])) { extraOk = false; break; }
            if (extraOk)
                for (int i = start + shorter.Count; i < longer.Count; i++)
                    if (!NoiseTokens.Contains(longer[i])) { extraOk = false; break; }
            if (extraOk) return true;
        }
        return false;
    }

    /// <summary>
    /// 决定重解析目标。参数 <paramref name="matches"/> 是调用方按 <see cref="NameMatches"/> 算出的命中设备,
    /// <paramref name="bestWorkingId"/> 是调用方实测得到的最佳可用卡(-1 = 尚未实测/无)。
    /// </summary>
    public static GpuResolveDecision ResolveTarget(
        int currentId,
        IReadOnlyList<GpuDeviceEntry> devices,
        IReadOnlyList<GpuDeviceEntry>? matches,
        int bestWorkingId)
    {
        if (devices is null || devices.Count == 0)
            return new GpuResolveDecision(GpuResolveAction.KeepCurrent, currentId);

        if (matches is { Count: 1 } && devices.Any(d => d.Id == matches[0].Id))
            return new GpuResolveDecision(GpuResolveAction.UseDevice, matches[0].Id);

        bool currentValid = currentId >= 0 && devices.Any(d => d.Id == currentId);
        if (currentValid)
            return new GpuResolveDecision(GpuResolveAction.KeepCurrent, currentId);

        if (bestWorkingId >= 0 && devices.Any(d => d.Id == bestWorkingId))
            return new GpuResolveDecision(GpuResolveAction.UseDevice, bestWorkingId);

        return new GpuResolveDecision(GpuResolveAction.NeedFallback, -1);
    }

    /// <summary>去首尾空白;空/纯空白返回 null(表示没有真实设备名,不得用索引/标签臆造)。</summary>
    public static string? CleanDeviceName(string? name)
        => string.IsNullOrWhiteSpace(name) ? null : name!.Trim();

    /// <summary>从真实设备表取指定编号的设备名;设备表为空、编号不存在或名字为空都返回 null。
    /// 【未探测不伪造】绝不按同一数字索引去注册表猜名字,只认真实枚举结果。</summary>
    public static string? DeviceNameOf(int id, IReadOnlyList<GpuDeviceEntry>? devices)
    {
        if (devices is null || id < 0) return null;
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Id != id) continue;
            return CleanDeviceName(devices[i].Name);
        }
        return null;
    }

    /// <summary>
    /// 把"切换到某编号设备"解析为成对的 (编号, 真实设备名)。
    /// 编号必须真实存在于设备表且带非空名称;否则返回 false(未探测/找不到 → 调用方保持原设置,不改编号也不写假名)。
    /// 自动切换、恢复路线与手动选择共用这一口径,确保编号与名称同步。
    /// </summary>
    public static bool TrySelectKnownDevice(int id, IReadOnlyList<GpuDeviceEntry>? devices, out GpuSelection selection)
    {
        selection = default;
        string? name = DeviceNameOf(id, devices);
        if (name is null) return false;
        selection = new GpuSelection(id, name);
        return true;
    }

    /// <summary>
    /// Vulkan 临时不可用后恢复时恢复计算设备选择:
    /// 1) 保存的真实设备名若唯一匹配当前设备表 → 用它(跨启动换序也能找回用户原卡);
    /// 2) 否则优先用 <paramref name="preferredId"/>(通常 0,原恢复逻辑)对应的真实设备;
    /// 3) 再否则用设备表里第一个有真实名称的设备。
    /// 设备表为空/全无名称返回 false —— 不探测就不伪造编号或名字。
    /// </summary>
    public static bool TryPickRecoverySelection(
        string? savedName,
        IReadOnlyList<GpuDeviceEntry>? devices,
        int preferredId,
        out GpuSelection selection)
    {
        selection = default;
        if (devices is null || devices.Count == 0) return false;

        string cleaned = CleanDeviceName(savedName) ?? "";
        if (cleaned.Length > 0)
        {
            int hit = -1, hits = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (CleanDeviceName(devices[i].Name) is null) continue;
                if (!NameMatches(devices[i].Name, cleaned)) continue;
                hits++;
                hit = i;
            }
            if (hits == 1)
            {
                string name = CleanDeviceName(devices[hit].Name)!;
                selection = new GpuSelection(devices[hit].Id, name);
                return true;
            }
        }

        if (TrySelectKnownDevice(preferredId, devices, out selection)) return true;
        for (int i = 0; i < devices.Count; i++)
        {
            string? name = CleanDeviceName(devices[i].Name);
            if (name is null) continue;
            selection = new GpuSelection(devices[i].Id, name);
            return true;
        }
        return false;
    }
}
