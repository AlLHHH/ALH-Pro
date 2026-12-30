namespace AlhPro.Core;

/// <summary>【显存监控的跨厂商口径 · 2026-09-24】把 Windows 性能计数器「GPU Adapter Memory」的原始读数
/// 换算成"当前空闲显存"。纯逻辑(不碰 PDH/DXGI),便于单测。
///
/// 【为什么需要它】在此之前"当前空闲显存"只有 NVIDIA 能真读(nvidia-smi);AMD/Intel 上
/// <c>FreeVramMeasured=false</c> ⇒ <c>FreeVramGB</c> 退回"总量×0.8"的估值,而调用方被要求
/// **不许**把估值当判据 ⇒ 显存墙与并发档位在 A 卡/核显上整层失效(只能是"未实测")。
/// Windows 从 1709 起提供性能计数器 <c>\GPU Adapter Memory(*)\Dedicated Usage</c>(按适配器实例),
/// 这是**跨厂商**的:用它 + DXGI 报的 DedicatedVideoMemory 就能算出空闲量,不再只认 N 卡。
///
/// 【口径与边界(必须如实)】
///  ① 计数器给的是"已用"(Dedicated Usage),不是"空闲";空闲 = 总量 − 已用。
///  ② 实例名里带 LUID(形如 <c>luid_0x00000000_0x0000A1B2_phys_0</c>)。本类提供
///     <see cref="ParseInstanceLuid"/> 解析它,调用方**可以**只取目标适配器那一条;
///     拿不到目标 LUID 时 <see cref="SumDedicatedBytes"/> 会把全部实例求和 ——
///     多卡机上这会**高估已用** ⇒ 低估空闲 ⇒ 偏保守(宁可少放批次,也不放行到爆显存)。
///  ③ 数值一律按"字节"进出,返回 GB 时做钳位:负值/超过总量都夹到 [0, total] —— 计数器与
///     DXGI 的口径并不完全一致(共享显存、跨适配器重复计数),算出"空闲比总量还大"必须夹住,
///     否则上层会拿一个不可能的数去放大批次。</summary>
public static class GpuMemCounters
{
    /// <summary>解析 PDH 实例名里的 LUID(<c>luid_0xHIGH_0xLOW_phys_N</c>)。
    /// 解析不出来返回 null(调用方按"这个实例认不出属于谁"处理)。</summary>
    public static (uint High, uint Low)? ParseInstanceLuid(string? instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName)) return null;
        string s = instanceName!.Trim();
        int i = s.IndexOf("luid_0x", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        int j = s.IndexOf("_0x", i + 7, StringComparison.OrdinalIgnoreCase);
        if (j < 0) return null;
        string hi = s.Substring(i + 7, j - (i + 7));
        int k = s.IndexOf('_', j + 3);
        string lo = k > 0 ? s.Substring(j + 3, k - (j + 3)) : s.Substring(j + 3);
        if (!uint.TryParse(hi, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint h)) return null;
        if (!uint.TryParse(lo, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint l)) return null;
        return (h, l);
    }

    /// <summary>把若干实例的"已用字节"求和。<paramref name="luidFilter"/> 非空时只统计匹配该 LUID 的实例
    /// (多卡机只算目标卡);负值/NaN 一律忽略(计数器偶发给脏值时不参与求和)。</summary>
    public static double SumDedicatedBytes(IEnumerable<(string Name, double Bytes)>? instances,
        (uint High, uint Low)? luidFilter = null)
    {
        if (instances == null) return 0;
        double sum = 0;
        foreach (var (name, bytes) in instances)
        {
            if (double.IsNaN(bytes) || bytes <= 0) continue;
            if (luidFilter.HasValue)
            {
                var luid = ParseInstanceLuid(name);
                if (luid is null) continue;                       // 认不出归属:过滤时直接跳过(不猜)
                if (luid.Value.High != luidFilter.Value.High || luid.Value.Low != luidFilter.Value.Low) continue;
            }
            sum += bytes;
        }
        return sum;
    }

    /// <summary>空闲显存(GB)= 总量 − 已用,并钳到 [0, total]。总量 ≤ 0 时返回 null(调用方保持"未实测")。</summary>
    public static double? FreeVramGB(double totalVramGB, double dedicatedUsedBytes)
    {
        if (!(totalVramGB > 0) || double.IsNaN(totalVramGB)) return null;
        double usedGB = dedicatedUsedBytes > 0 ? dedicatedUsedBytes / 1073741824.0 : 0;
        double free = totalVramGB - usedGB;
        if (free < 0) free = 0;
        if (free > totalVramGB) free = totalVramGB;
        return free;
    }

    /// <summary>nvidia-smi 多卡 CSV 查询的一行显存读数（单位：GB）。</summary>
    public readonly record struct NvidiaSmiGpuMem(int Index, string Name, double TotalGb, double FreeGb);

    /// <summary>
    /// 解析 <c>nvidia-smi --query-gpu=index,name,memory.total,memory.free --format=csv,noheader,nounits</c> 的多行输出。
    /// 显式保留实测 <c>0.0 GB</c> 空闲显存（仅要求总量 &gt; 0、空闲 &gt;= 0 且为有限数）。
    /// </summary>
    public static List<NvidiaSmiGpuMem> ParseNvidiaSmiCsv(string? output)
    {
        var result = new List<NvidiaSmiGpuMem>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        foreach (var rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split(',');
            if (parts.Length < 4) continue;

            if (!int.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int idx) || idx < 0)
                continue;

            if (!double.TryParse(parts[^2].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double totalMb)
                || !double.IsFinite(totalMb) || totalMb <= 0)
                continue;

            if (!double.TryParse(parts[^1].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double freeMb)
                || !double.IsFinite(freeMb) || freeMb < 0)
                continue;

            string name = string.Join(",", parts, 1, parts.Length - 3).Trim();
            if (name.Length == 0) continue;

            double clampedFreeMb = Math.Clamp(freeMb, 0.0, totalMb);
            result.Add(new NvidiaSmiGpuMem(idx, name, totalMb / 1024.0, clampedFreeMb / 1024.0));
        }

        return result;
    }

    /// <summary>
    /// 按目标显卡名在多卡 nvidia-smi 读数中精确归属显存总量与空闲量（使用 <see cref="GpuSelectionRules.NameMatches"/>）。
    /// 找不到目标卡或无卡名时返回 <c>Found=false</c>（绝不拿另一张卡的显存背书）；
    /// 命中多张同型号卡时无法仅凭 Vulkan 序号保证与 NVML 序号一一对应，保守取各卡最低总量与最低空闲显存。
    /// 实测空闲为 <c>0.0 GB</c> 时仍返回 <c>Found=true, FreeGb=0.0</c>。
    /// </summary>
    public static (bool Found, double TotalGb, double FreeGb) MatchNvidiaSmiGpu(
        IReadOnlyList<NvidiaSmiGpuMem>? rows, string? targetGpuName, int gpuId = -1)
    {
        _ = gpuId;
        if (rows == null || rows.Count == 0) return (false, 0, 0);

        string cleaned = GpuSelectionRules.CleanDeviceName(targetGpuName) ?? "";
        if (cleaned.Length > 0 && !GpuName.IsD3D12Translation(cleaned))
        {
            List<NvidiaSmiGpuMem>? matches = null;
            foreach (var row in rows)
            {
                if (!GpuSelectionRules.NameMatches(row.Name, cleaned)) continue;
                matches ??= new List<NvidiaSmiGpuMem>();
                matches.Add(row);
            }
            if (matches == null || matches.Count == 0) return (false, 0, 0);
            if (matches.Count == 1) return (true, matches[0].TotalGb, matches[0].FreeGb);

            double minTotal = matches[0].TotalGb;
            double minFree = matches[0].FreeGb;
            for (int i = 1; i < matches.Count; i++)
            {
                if (matches[i].TotalGb < minTotal) minTotal = matches[i].TotalGb;
                if (matches[i].FreeGb < minFree) minFree = matches[i].FreeGb;
            }
            return (true, minTotal, minFree);
        }

        // nvidia-smi 看不到其他厂商的卡。没有目标名时一律交给上层核对整机枚举。
        return (false, 0, 0);
    }

    /// <summary>直接解析多行 nvidia-smi CSV 并按目标卡名匹配显存读数。</summary>
    public static (bool Found, double TotalGb, double FreeGb) MatchNvidiaSmiCsv(
        string? output, string? targetGpuName, int gpuId = -1)
        => MatchNvidiaSmiGpu(ParseNvidiaSmiCsv(output), targetGpuName, gpuId);

    /// <summary>只有整机枚举确认单卡且没有相反证据时才允许全局回退。SMI 只枚举 NVIDIA。</summary>
    public static bool CanUseSingleGpuFallback(int vkCount, int? dxgiCount, int? smiCount)
        => (vkCount == 1 || dxgiCount == 1) && vkCount <= 1 && !(dxgiCount > 1) && !(smiCount > 1);
}
