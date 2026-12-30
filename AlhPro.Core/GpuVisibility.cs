namespace AlhPro.Core;

/// <summary>
/// 「注册表里看得见、系统枚举里却不见了」的显卡诊断(纯逻辑,便于单测)。
///
/// <para>真机背景(2026-10-02):注册表枚举里仍有 NVIDIA GeForce RTX 5060 Laptop GPU,
/// 但同一时刻 Vulkan 引擎枚举与 DXGI(DirectML)枚举里都只剩 AMD 核显(+ 软件适配器),
/// 程序因此把独显判为不可用。这里负责把这种状态翻译成人能看懂的告警与处置建议。</para>
/// </summary>
public static class GpuVisibility
{
    /// <summary>
    /// 注册表(系统设备表)里看得见、但引擎枚举与 DXGI 枚举里都没有的显卡名。
    /// 去重并保持注册表原序。
    /// </summary>
    public static List<string> MissingFromEnumerations(
        IReadOnlyList<string>? registryNames,
        IReadOnlyList<string>? engineNames,
        IReadOnlyList<string>? dxgiNames)
    {
        var result = new List<string>();
        if (registryNames == null) return result;
        // 只要设备表里还有一张「真显卡」,系统虚拟适配器就不值得报(它们永远不会进硬件枚举)。
        // 反过来,一台机器只剩 Microsoft Basic Display Adapter 这类名字 —— 那正是驱动掉光的故障现场,
        // 这时必须照实报出来,不能被过滤静默掉。
        bool hasRealAdapter = false;
        foreach (var r in registryNames)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            if (!IsSystemVirtualAdapter(r)) { hasRealAdapter = true; break; }
        }
        foreach (var r in registryNames)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            // 【2026-11-27】系统自带的虚拟显示适配器(RDP 的「Microsoft Remote Display Adapter」、
            // 「Microsoft Basic Display/ Render Adapter」、串流/投屏的 Indirect Display 等)本来就不会出现在
            // Vulkan/DXGI 的硬件枚举里,但它们会进系统设备表 —— 不排掉就会天天对用户喊「有一张显卡不见了」。
            if (hasRealAdapter && IsSystemVirtualAdapter(r)) continue;
            if (ContainsName(engineNames, r) || ContainsName(dxgiNames, r)) continue;
            if (ContainsName(result, r)) continue;
            result.Add(r.Trim());
        }
        return result;
    }

    /// <summary>
    /// 过滤 Windows 注册表 Display 类键中残留的「已拔除历史旧显卡」幽灵条目（例如曾换过卡的台式机里
    /// 仍残留在注册表的 GTX 650 / RX 580 / GT 210，实际机箱内仅插有一张 RTX 2060 SUPER）。
    /// 保留规则：
    /// 1) 若 <paramref name="presentDeviceNames"/>（SetupAPI <c>DIGCF_PRESENT</c> 当前在机设备树）为空，保守全部保留；
    /// 2) 出现在 <paramref name="engineNames"/>、<paramref name="dxgiNames"/> 或 <paramref name="presentDeviceNames"/>
    ///    任一列表中的显卡一律保留（包含设备管理器代码 22 禁用 / 代码 43 异常的在机显卡）；
    /// 3) 若当前枚举（Vulkan + DXGI）里完全没有独立显卡（如双卡笔记本 MUX/Eco 彻底断电隐藏了独显），
    ///    则注册表中的独立显卡也必须保留，绝不吞掉「独显不见了」告警；
    /// 4) 仅当当前系统已存在活跃独立显卡，且某注册表项既不在当前设备树也不在 Vulkan/DXGI 枚举时，
    ///    才判定为历史换卡幽灵残余并剔除。
    /// </summary>
    public static List<string> FilterActiveRegistryNames(
        IReadOnlyList<string>? registryNames,
        IReadOnlyList<string>? presentDeviceNames,
        IReadOnlyList<string>? engineNames,
        IReadOnlyList<string>? dxgiNames)
    {
        var result = new List<string>();
        if (registryNames == null || registryNames.Count == 0) return result;

        bool hasPresentSnapshot = presentDeviceNames != null && presentDeviceNames.Count > 0;
        if (!hasPresentSnapshot)
        {
            foreach (var r in registryNames)
                if (!string.IsNullOrWhiteSpace(r)) result.Add(r.Trim());
            return result;
        }

        bool hasActiveDiscreteGpu = false;
        if (engineNames != null)
        {
            foreach (var e in engineNames)
            {
                if (!string.IsNullOrWhiteSpace(e) && !IsSystemVirtualAdapter(e) && !GpuName.IsIntegrated(e))
                {
                    hasActiveDiscreteGpu = true;
                    break;
                }
            }
        }
        if (!hasActiveDiscreteGpu && dxgiNames != null)
        {
            foreach (var d in dxgiNames)
            {
                if (!string.IsNullOrWhiteSpace(d) && !IsSystemVirtualAdapter(d) && !GpuName.IsIntegrated(d))
                {
                    hasActiveDiscreteGpu = true;
                    break;
                }
            }
        }

        foreach (var r in registryNames)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            string trimmed = r.Trim();
            if (MatchesAnyDistinct(engineNames, trimmed)
                || MatchesAnyDistinct(dxgiNames, trimmed)
                || MatchesAnyDistinct(presentDeviceNames, trimmed))
            {
                result.Add(trimmed);
                continue;
            }
            // 当前系统看不到任何活跃独显时（如笔记本切纯核显隐藏了独显），保留注册表里的独显以触发缺失告警
            if (!hasActiveDiscreteGpu && !IsSystemVirtualAdapter(trimmed) && !GpuName.IsIntegrated(trimmed))
                result.Add(trimmed);
        }
        return result;
    }

    /// <summary>
    /// 严格判断候选显卡名是否与活跃列表中的某张卡为同一型号：
    /// 底层调用 <see cref="GpuSelectionRules.NameMatches"/> 做严格型号后缀隔离（如 RTX 2060 不误配 RTX 2060 SUPER、
    /// RTX 4060 不误配 RTX 4060 Ti），防止同家族换卡后把旧卡旧驱动当成现役卡保留或错配驱动/显存。
    /// </summary>
    public static bool MatchesAnyDistinct(IReadOnlyList<string>? activeNames, string? candidate)
    {
        if (activeNames == null || string.IsNullOrWhiteSpace(candidate)) return false;
        foreach (var a in activeNames)
        {
            if (string.IsNullOrWhiteSpace(a)) continue;
            if (GpuSelectionRules.NameMatches(a, candidate)) return true;
        }
        return false;
    }

    /// <summary>
    /// 对注册表读取到的原始适配器记录按名称合并去重（大小写无关，保持首次出现顺序），
    /// 同名多条记录时优先保留非空驱动版本与非空显存，保证名称/驱动/显存始终来自同一行、长度恒相等。
    /// </summary>
    public static List<(string Name, string DriverVersion, double? VramGb)> MergeRegistryRows(
        IEnumerable<(string Name, string DriverVersion, double? VramGb)>? rawRows)
    {
        var merged = new List<(string Name, string DriverVersion, double? VramGb)>();
        if (rawRows == null) return merged;
        foreach (var row in rawRows)
        {
            if (string.IsNullOrWhiteSpace(row.Name)) continue;
            string name = row.Name.Trim();
            string ver = string.IsNullOrWhiteSpace(row.DriverVersion) ? "" : row.DriverVersion.Trim();
            double? vram = row.VramGb is > 0 && double.IsFinite(row.VramGb.Value) ? row.VramGb : null;

            int idx = -1;
            for (int i = 0; i < merged.Count; i++)
            {
                if (string.Equals(merged[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            if (idx >= 0)
            {
                var prev = merged[idx];
                string bestVer = !string.IsNullOrWhiteSpace(prev.DriverVersion) ? prev.DriverVersion : ver;
                double? bestVram = prev.VramGb.HasValue ? prev.VramGb : vram;
                merged[idx] = (prev.Name, bestVer, bestVram);
            }
            else
            {
                merged.Add((name, ver, vram));
            }
        }
        return merged;
    }

    /// <summary>
    /// 使用 <see cref="FilterActiveRegistryNames"/> 与 <see cref="MatchesAnyDistinct"/> 过滤结构化注册表行，
    /// 保证驱动与显存始终绑定到活跃显卡对应行，不因并行数组位置或子串误配而污染。
    /// </summary>
    public static List<(string Name, string DriverVersion, double? VramGb)> FilterActiveRegistryRows(
        IReadOnlyList<(string Name, string DriverVersion, double? VramGb)>? rawRows,
        IReadOnlyList<string>? presentDeviceNames,
        IReadOnlyList<string>? engineNames,
        IReadOnlyList<string>? dxgiNames)
    {
        var result = new List<(string Name, string DriverVersion, double? VramGb)>();
        if (rawRows == null || rawRows.Count == 0) return result;
        var names = new List<string>(rawRows.Count);
        foreach (var r in rawRows) names.Add(r.Name);
        var activeNames = FilterActiveRegistryNames(names, presentDeviceNames, engineNames, dxgiNames);
        if (activeNames.Count == 0) return result;
        foreach (var r in rawRows)
        {
            if (MatchesAnyDistinct(activeNames, r.Name))
                result.Add(r);
        }
        return result;
    }

    /// <summary>
    /// 系统/远程/虚拟显示适配器 —— 它们只存在于系统设备表,永远不会出现在 Vulkan/DXGI 的硬件枚举里,
    /// 拿去比对就会天天误报「显卡不见了」。
    ///
    /// <para>实测来源(2026-11-27 本机):Windows 长期存在的「Microsoft Remote Display Adapter」
    /// 让每台机器一开软件就弹「⚠ 显卡可用性异常」。真实显卡名里不含这些关键词。</para>
    /// </summary>
    public static bool IsSystemVirtualAdapter(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.Trim().ToUpperInvariant();
        if (n.Contains("MICROSOFT", StringComparison.Ordinal)) return true;          // Basic Display / Basic Render / Remote Display / Hyper-V
        if (n.Contains("REMOTE DISPLAY", StringComparison.Ordinal)) return true;
        if (n.Contains("BASIC RENDER", StringComparison.Ordinal)) return true;
        if (n.Contains("BASIC DISPLAY", StringComparison.Ordinal)) return true;
        if (n.Contains("INDIRECT DISPLAY", StringComparison.Ordinal)) return true;
        if (n.Contains("VIRTUAL DISPLAY", StringComparison.Ordinal)) return true;
        if (n.Contains("MIRROR DRIVER", StringComparison.Ordinal)) return true;
        if (n.Contains("PARSEC", StringComparison.Ordinal)) return true;
        if (n.Contains("SPACEDESK", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>列表里是否有与 <paramref name="probe"/> 指同一张卡的名字。</summary>
    public static bool ContainsName(IReadOnlyList<string>? names, string? probe)
    {
        if (names == null) return false;
        foreach (var n in names)
            if (Same(n, probe)) return true;
        return false;
    }

    /// <summary>
    /// 两个卡名是否指同一张卡:大小写无关 + 双向包含;太短的串(如 "NVIDIA"/"Radeon" 这类厂商名)
    /// 一律不算,否则"注册表里有 NVIDIA 卡、枚举里只有另一张 NVIDIA 卡"会被误判成"没消失"。
    /// </summary>
    public static bool Same(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        string x = a.Trim(), y = b.Trim();
        if (x.Length < MinComparableNameLength || y.Length < MinComparableNameLength) return false;
        return x.Equals(y, StringComparison.OrdinalIgnoreCase)
            || x.Contains(y, StringComparison.OrdinalIgnoreCase)
            || y.Contains(x, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>可比较的最短卡名长度:短于此长度的串只可能是厂商名(AMD/Intel/NVIDIA/Radeon),
    /// 拿来当"同一张卡"的证据会误判。真实型号名(含 "AMD Radeon(TM) 610M" 19 字符)都远长于此。</summary>
    public const int MinComparableNameLength = 8;

    /// <summary>设备/驱动问题码 → 中文解释。0 = 没有报告问题;null = 连状态都没读出来。</summary>
    public static string ExplainProblemCode(int? problemCode) => problemCode switch
    {
        null => "未能读到该设备的问题代码(它可能已从系统里移除/未呈现,或状态查询失败)—— 请先在设备管理器里确认它是否列出",
        0 => "设备状态正常(没有被禁用、驱动也没有提示错误)",
        22 => "该设备【已被禁用】(问题代码 22)——在设备管理器里右键「启用设备」即可恢复",
        43 => "驱动报告异常(问题代码 43:设备未能正常启动)——重装/更新显卡驱动后重启电脑",
        18 => "需要重新安装驱动(问题代码 18)",
        28 => "驱动未安装完成(问题代码 28)",
        10 => "设备无法启动(问题代码 10)",
        1 => "设备未正确配置(问题代码 1)",
        45 => "设备当前未连接(问题代码 45)",
        _ => $"设备报告了问题代码 {problemCode}",
    };

    /// <summary>
    /// 独显「注册表可见、枚举不见」时的完整告警文案(含用户现在就能做的处置步骤)。
    /// 常见成因是笔记本被切成「仅核显 / 关闭独显」、厂商节能(Eco)模式或驱动异常后未能重新加载。
    /// 【includeName】给界面用的文案一律【不点具体型号】(用户要求:提示要覆盖所有显卡,不能只像在说某一款),
    /// 精确卡名只进日志/诊断包(排查时要靠它定位是哪一张卡)。
    /// </summary>
    public static string DescribeMissingGpu(string name, int? problemCode, bool includeName = true)
    {
        bool noProblemReported = problemCode.GetValueOrDefault(0) == 0;
        string subject = includeName && !string.IsNullOrWhiteSpace(name)
            ? "显卡「" + name + "」"
            : "有一张显卡(通常是独立显卡)";
        return "⚠ " + subject + "在注册表(系统设备表)里还在,但【Vulkan 引擎枚举】和【DXGI(DirectML)枚举】里都没有它"
            + " —— 程序据此判它当前不可用。"
            + (includeName ? "" : "   (具体是哪一张卡、什么问题代码,已写进日志;把日志发给作者即可定位)")
            + Environment.NewLine + "   设备状态:" + ExplainProblemCode(problemCode)
            + (noProblemReported
                ? Environment.NewLine + "   设备本身没有提示却看不见 ⇒ 更可能是【GPU 模式 / 显卡模式】把它关掉了:厂商软件的节能(Eco)模式、MUX 切到仅核显、或驱动崩过一次后没能重新加载。"
                : "")
            + Environment.NewLine + "   现在就能试的处置:"
            + "①点软件里的「重新检测」,并把 GPU 模式切回「混合输出 / 独显优先」,再看设备列表;"
            + "②设备管理器 → 显示适配器,看它有没有被禁用或带黄色感叹号(被禁用→右键「启用设备」;问题代码 43→重装/更新显卡驱动后重启);"
            + "③笔记本的 GPU 模式(厂商控制中心 / 显卡驱动里的「管理显示模式」)是否被切到「仅核显 / Eco / 省电」,切回「混合输出 / 独显优先」;"
            + "④把软件里的「计算设备」改成另一张能看到的硬件卡(比如核显/另一张独显),先把活干起来;"
            + "⑤重启电脑后再试。";
    }
}
