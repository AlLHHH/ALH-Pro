// AppSettings.cs — 应用级通用设置(左下角设置弹窗里的开关),存 %LOCALAPPDATA%\ALHPro\app-settings.json
using System;
using System.IO;

namespace ALHPro;

/// <summary>应用级通用设置(所有页面共用,设置弹窗修改)。</summary>
public static class AppSettings
{
    /// <summary>处理完成后自动删除项目(等 3 秒再删,留时间看完成信息)。</summary>
    public static bool AutoRemoveDone { get; set; }
    public static bool HideProFeatures { get; set; }

    /// <summary>全局计算设备(gpuId 语义):-1=CPU(软件计算),≥0=GPU 编号。三个功能页共用,设置弹窗统一修改。
    /// ⚠ 编号**不是稳定身份**:实测同一台笔记本两次启动之间引擎枚举顺序会变(诊断包:同一张 NVIDIA
    /// 先被判为 id 0、后又被判为 id 1)→ 只存编号会把任务悄悄挪到**核显**上(实测后果:ncnn 全黑画面、
    /// DirectML 也黑,只能回退源帧)。所以必须连 <see cref="GpuName"/> 一起存,启动时按名字解析编号。</summary>
    public static int GpuIndex { get; set; } = 0;

    /// <summary>【预览页诊断快照 · 2026-09-18 用户要求"把预览界面的内容也加入设置里面的日志"】
    /// 预览页的关键状态(四个视图 / 左右两条播放器的源·状态·位置·速率·静音 / 控制器状态 / 偏移副本有无),
    /// 每次状态变化时更新一行;设置页的「设备自检报告」末尾会原样带上它 ✔
    /// —— 这样用户导出诊断包时,预览页"为什么左侧不播 / 为什么不同步"这类问题**不用再靠猜** ✔
    /// (用户明确要求:别写在预览页左下角,要写进设置里的日志 ✔)。</summary>
    public static string PreviewDiag { get; set; } = "";
    /// <summary>与 <see cref="GpuIndex"/> 配套保存的**设备名**(稳定身份)。启动自检按它在当前枚举里重新定位编号;
    /// 名字找不到(换卡/驱动改名)→ 退回"最优秀且实测可用"的独显(核显只在没有独显时才用)。</summary>
    public static string GpuName { get; set; } = "";

    /// <summary>是否已完成首次 Vulkan 自检(只跑一次,结果缓存)。</summary>
    public static bool VulkanCheckDone { get; set; }

    /// <summary>缓存的自检结论:是否真的枚举到 Vulkan 设备。null=旧版本写的缓存(没有这个字段),按未知处理→重测。
    /// 之前是靠搜索报告文本里的"未检测到可用的 GPU"来反推,但 BuildReport 只在【注册表也没有显卡】时
    /// 才写那句;引擎缺失/检测异常这两种失败写的是别的句子 → 反推成"有 GPU"(假阳性),
    /// 下次启动就敢直接跑 ncnn-Vulkan。结论必须自己存。</summary>
    public static bool? VulkanGpuOk { get; set; }

    /// <summary>首次 Vulkan 自检的友好报告文本(设置界面「计算设备」区常驻显示)。</summary>
    public static string VulkanReport { get; set; } = "";

    /// <summary>这台机器**至少一次**真的枚举到了可用 Vulkan 设备(跨会话记住;只有用户手动点「重新检测」会清掉)。
    /// 用途:自检偶发失败(驱动刚重启/引擎启动慢/杀软占了 exe)时,绝不许把一台真能跑 GPU 的机器
    /// 说成"没有显卡",更不许弹低配卡片 —— 2026-10-17 用户要求:他这台 RTX 4060 Laptop / 8GB / 32GB / 10 核,
    /// 永远不许再看到那张"设备配置较低"的弹窗。手动「重新检测」必须真的重新测(用户原话),所以那里会清。</summary>
    public static bool GpuEverConfirmed { get; set; }

    /// <summary>启动自检完成后的正式报告文本(设置界面「计算设备」区常驻显示)。</summary>
    public static string SelfCheckReport { get; set; } = "";

    /// <summary>上次关闭"赞助作者"赞助提示的时间(冷却:2 小时内不再触发)。</summary>
    public static DateTime SponsorPromptTime { get; set; } = DateTime.MinValue;

    /// <summary>是否已完成过启动自检(点了「确定」才置真;用于消除 RunOnce 竞态,保证首次/更新必弹自检)。</summary>
    public static bool SelfCheckDone { get; set; }

    /// <summary>用户已确认过的自检展示版本（默认空=尚未确认；只记录用户确认动作，不代表设备探测通过）。</summary>
    public static string SelfCheckDisplayVersion { get; set; } = "";

    /// <summary>已"前往填写"过问卷的版本(该版本永不再弹)。</summary>
    public static string SurveyShownVersion { get; set; } = "";

    /// <summary>已"关闭"过问卷的版本(下次启动 50% 概率再弹)。</summary>
    public static string SurveyClosedVersion { get; set; } = "";

    /// <summary>累计启动次数(每开一次软件加一;问卷等到第 3 次启动才弹,避免新用户刚装上就被打扰)。</summary>
    public static int LaunchCount { get; set; }

    /// <summary>自检报告对应的软件版本(升级后自动作废旧缓存重测,报告修复才能生效)。</summary>
    public static string VulkanReportVersion { get; set; } = "";

    /// <summary>临时文件保存位置(设置里可改;空=自动选剩余空间最大的盘)。
    /// 处理中的临时帧/中间文件放这里,任务完成自动清理,启动也会清理残留(imgup_*/alh_* 前缀)。</summary>
    public static string TempDir { get; set; } = "";

    /// <summary>已展示过更新弹窗的版本("每次更新后首次启动弹一次";空=首次安装也弹)。</summary>
    public static string LastShownVersion { get; set; } = "";

    /// <summary>是否「不再显示更新弹窗」(设置里用户勾选;true=永久不再弹,false=每次启动有新版就弹)。</summary>
    public static bool HideUpdatePopup { get; set; }

    /// <summary>【2026-12-15 新增】无硬件编码器时是否允许 CPU 软编导出(默认 false)。
    /// 默认关闭 = 保持旧版「视频不落 CPU」策略(无硬编开跑前提示错误,不悄悄变慢);
    /// 仅当用户在设置→视频编码里显式勾选后才允许回退到 libx264/libx265。</summary>
    public static bool AllowCpuVideoEncode { get; set; }

    /// <summary>已检测到但尚未提示用户的新版本 tag(如 "v1.3.1")。记录后:本次延迟10分钟弹,若没弹到,下次启动直接弹此 tag;为空=未发现新版本。</summary>
    public static string PendingUpdateTag { get; set; } = "";

    private static string FilePath => ParaPaths.SettingsFile("app-settings.json");

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                // 首次启动:自动采用推荐 GPU(跳过 Intel/AMD 核显选独立显卡),不再默认 0(核显)。
                // 此前默认 0 会让"软件推荐 NVIDIA 但实际用核显"——补帧/超分极慢,用户以为长时间无响应。
                // 用引擎推荐编号(VulkanCheck.Devices,按 -g 编号),不用注册表索引(双卡机上两者编号可能相反)。
                try { GpuIndex = GpuInfo.GetRecommendedEngineId(); } catch { }
                try { GpuName = GpuInfo.GetEngineDeviceName(GpuIndex) ?? ""; } catch { }
                AllowCpuVideoEncode = false;
                SelfCheckDisplayVersion = "";
                AlhPro.Core.CpuFallbackPolicy.SetCpuFallbackAllowed(false);
                return;
            }
            // 主文件读不出来(截断/损坏)时回退到 Save 时留下的 .bak —— 否则一次断电就把显卡编号、
            // 临时目录、自检结论、问卷状态全丢成默认值。
            // 【2026-12-01 自检】原来只有"读文件抛异常"才回退 .bak;文件没坏但内容是半截 JSON
            // (断电/强杀留下的典型形态)时反序列化抛异常,直接落到最外层空 catch ⇒ 照样全丢。
            // 现在读写都过 TryParse,解析失败也回退 .bak,并把"回退了"写进日志。
            var d = TryParse(FilePath, out var mainBad) ?? TryParse(FilePath + ".bak", out _);
            if (d is null)
            {
                SelfCheckDisplayVersion = "";
                if (mainBad) AppLogger.Warn("设置文件读不出来(主文件与 .bak 都不行),本次用默认值:" + FilePath);
                return;
            }
            if (mainBad) AppLogger.Warn("设置主文件解析失败,已回退到 .bak:" + FilePath);
            AutoRemoveDone = d.AutoRemoveDone;
            HideProFeatures = d.HideProFeatures;
            GpuIndex = d.GpuIndex;
            GpuName = d.GpuName ?? "";
            PreviewDiag = d.PreviewDiag ?? "";
            // 【尊重用户选择】加载时原样读回用户保存的计算设备编号(选独显就独显、选核显就核显)。
            // 不做"归一化纠正"——设备表在此刻(启动早期)可能尚未枚举,强行远程解析会悄悄改掉用户选择;
            // 默认"选独显"由设备下拉默认选中推荐项(最佳独显)实现。
            VulkanCheckDone = d.VulkanCheckDone;
            VulkanGpuOk = d.VulkanGpuOk;
            GpuEverConfirmed = d.GpuEverConfirmed;
            SelfCheckDone = d.SelfCheckDone;
            SelfCheckDisplayVersion = d.SelfCheckDisplayVersion ?? "";
            VulkanReport = d.VulkanReport ?? "";
            SelfCheckReport = d.SelfCheckReport ?? "";
            SponsorPromptTime = d.SponsorPromptTime == default ? DateTime.MinValue : d.SponsorPromptTime;
            SurveyShownVersion = d.SurveyShownVersion ?? "";
            SurveyClosedVersion = d.SurveyClosedVersion ?? "";
            LaunchCount = d.LaunchCount;
            VulkanReportVersion = d.VulkanReportVersion ?? "";
            TempDir = d.TempDir ?? "";
            LastShownVersion = d.LastShownVersion ?? "";
            HideUpdatePopup = d.HideUpdatePopup;
            AllowCpuVideoEncode = d.AllowCpuVideoEncode;
            PendingUpdateTag = d.PendingUpdateTag ?? "";
            // 同步到 Core 策略:默认 false 保持旧行为;只有用户显式开启过才允许落 CPU 软编。
            AlhPro.Core.CpuFallbackPolicy.SetCpuFallbackAllowed(AllowCpuVideoEncode);
        }
        catch (Exception ex)
        {
            // 【2026-12-01 自检】原来是空 catch:字段赋值里任何一处抛异常都会静默用默认值。
            AllowCpuVideoEncode = false;
            SelfCheckDisplayVersion = "";
            AlhPro.Core.CpuFallbackPolicy.SetCpuFallbackAllowed(false);
            AppLogger.Warn("读取设置失败(本次用默认值):" + ex.Message);
        }
    }

    /// <summary>读一个设置文件并解析;读不到或解析不出来返回 null,<paramref name="bad"/> 标出"文件在但内容不对"。</summary>
    private static Data? TryParse(string path, out bool bad)
    {
        bad = false;
        try
        {
            if (!File.Exists(path)) return null;
            var raw = File.ReadAllText(path);
            var d = System.Text.Json.JsonSerializer.Deserialize<Data>(raw);
            if (d is null) bad = true;
            return d;
        }
        catch
        {
            bad = true;
            return null;
        }
    }

    /// <summary>写入锁(多线程并发 Save 时防止文件写入交错损坏)。</summary>
    private static readonly object _saveLock = new();

    public static void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string json = System.Text.Json.JsonSerializer.Serialize(new Data
                {
                        AutoRemoveDone = AutoRemoveDone,
                        HideProFeatures = HideProFeatures,
                        GpuIndex = GpuIndex,
                        GpuName = GpuName,
                        PreviewDiag = PreviewDiag,
                        VulkanCheckDone = VulkanCheckDone,
                        VulkanGpuOk = VulkanGpuOk,
                        GpuEverConfirmed = GpuEverConfirmed,
                        SelfCheckDone = SelfCheckDone,
                        SelfCheckDisplayVersion = SelfCheckDisplayVersion ?? "",
                        VulkanReport = VulkanReport,
                        SelfCheckReport = SelfCheckReport,
                        SponsorPromptTime = SponsorPromptTime,
                        SurveyShownVersion = SurveyShownVersion,
                        SurveyClosedVersion = SurveyClosedVersion,
                        LaunchCount = LaunchCount,
                        VulkanReportVersion = VulkanReportVersion,
                        TempDir = TempDir,
                        LastShownVersion = LastShownVersion,
                        HideUpdatePopup = HideUpdatePopup,
                        AllowCpuVideoEncode = AllowCpuVideoEncode,
                        PendingUpdateTag = PendingUpdateTag,
                    });
                WriteAtomic(FilePath, json);
            }
            catch (Exception ex)
            {
                // 【2026-12-01 自检】原来是空 catch:写盘失败(磁盘满/被杀软锁)完全没有痕迹。
                AppLogger.Warn("保存设置失败:" + ex.Message);
            }
        }
    }

    /// <summary>【2026-11-27 审查发现】原来直接 <c>File.WriteAllText</c> 覆盖设置文件:
    /// 启动计数每次开机都写一次,写的那几毫秒被强杀/断电就会留下截断的 JSON ⇒ 下次 Load 走默认值,
    /// 显卡编号、临时目录、自检结论、问卷状态全丢。现在先写临时文件再原子替换,并留一份 .bak 兜底。</summary>
    internal static void WriteAtomic(string path, string text, bool flushToDisk = true)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string bak = path + ".bak";
        try
        {
            // 滑杆连续变动时允许使用系统写缓存，仍只用完整文件替换旧设置。
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(System.Text.Encoding.UTF8.GetBytes(text));
                if (flushToDisk) fs.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, bak, ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private sealed class Data
    {
        public bool AutoRemoveDone { get; set; }
        public bool HideProFeatures { get; set; }
        public int GpuIndex { get; set; } = 0;
        public string GpuName { get; set; } = "";
        public string PreviewDiag { get; set; } = "";
        public bool VulkanCheckDone { get; set; }
        public bool? VulkanGpuOk { get; set; }
        public bool GpuEverConfirmed { get; set; }
        public bool SelfCheckDone { get; set; }
        public string SelfCheckDisplayVersion { get; set; } = "";
        public string VulkanReport { get; set; } = "";
        public string SelfCheckReport { get; set; } = "";
        public DateTime SponsorPromptTime { get; set; } = DateTime.MinValue;
        public string SurveyShownVersion { get; set; } = "";
        public string SurveyClosedVersion { get; set; } = "";
        public int LaunchCount { get; set; }
        public string VulkanReportVersion { get; set; } = "";
        public string TempDir { get; set; } = "";
        public string LastShownVersion { get; set; } = "";
        public bool HideUpdatePopup { get; set; }
        public bool AllowCpuVideoEncode { get; set; }
        public string PendingUpdateTag { get; set; } = "";
    }
}
