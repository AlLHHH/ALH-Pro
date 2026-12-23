using System.Globalization;
using System.Text;

namespace AlhPro.Core;

public enum DeviceGpuState
{
    Unknown,
    Checking,
    Available,
    Backup,
    CpuOnly,
    Failed,
}

public enum DeviceEncoderState
{
    Unknown,
    Checking,
    Available,
    Unavailable,
    Failed,
}

public enum DeviceCheckTone
{
    Neutral,
    Good,
    Warning,
    Error,
}

public sealed record DeviceCheckLine(string Title, string Text, DeviceCheckTone Tone);

/// <summary>设备检查四行白话摘要（纯逻辑，不做探测、不读写设置，供设置页与启动自检共用）。</summary>
public static class DeviceCheckPlainSummary
{
    private const int MaxShownFeatures = 3;
    private const int MaxFeatureNameLength = 12;
    private const int MaxPlainLineLength = 40;
    private const int MaxPlausibleCpuCores = 1024;
    private const string RepairSuffix = "，重装完整版修复";

    private const string EncoderUnknownText = "尚未检测（首次导出视频时自动检测）";
    private const string EncoderCheckingText = "检测中";
    private const string EncoderAvailableText = "可用";
    private const string EncoderUnavailableCpuBlockedText = "本次未检测到，可开启 CPU 软编（较慢）";
    private const string EncoderUnavailableCpuAllowedText = "本次未检测到，已允许 CPU 软编（较慢）";
    private const string EncoderFailedText = "检测失败，请重启软件后再试";

    public static IReadOnlyList<DeviceCheckLine> Build(
        DeviceGpuState gpu,
        string? gpuName,
        DeviceEncoderState encoder,
        bool allowCpuEncode,
        IReadOnlyList<string>? unavailableFeatures,
        double ramGB,
        double vramGB,
        int cpuCores,
        bool weakDevice)
    {
        return new[]
        {
            BuildGpuLine(gpu, gpuName),
            BuildEncoderLine(encoder, allowCpuEncode),
            BuildFeatureLine(unavailableFeatures),
            BuildSystemLine(ramGB, vramGB, cpuCores, weakDevice),
        };
    }

    private static DeviceCheckLine BuildGpuLine(DeviceGpuState gpu, string? gpuName)
    {
        switch (gpu)
        {
            case DeviceGpuState.Checking:
                return new("显卡加速", "检测中", DeviceCheckTone.Neutral);
            case DeviceGpuState.Available:
            {
                string name = CleanInline(gpuName, int.MaxValue);
                string text = name.Length > 0 ? $"可用，当前使用 {name}" : "可用";
                return new("显卡加速", text, DeviceCheckTone.Good);
            }
            case DeviceGpuState.Backup:
                return new("显卡加速", "备用加速可用，重启电脑后可重新检测", DeviceCheckTone.Warning);
            case DeviceGpuState.CpuOnly:
                return new("显卡加速", "仅用 CPU，视频超分和补帧会很慢，重启电脑后可重新检测", DeviceCheckTone.Error);
            case DeviceGpuState.Failed:
                return new("显卡加速", "检测失败，请重启电脑后重新检测", DeviceCheckTone.Error);
            default:
                return new("显卡加速", "尚未检测，可在设置里重新检测", DeviceCheckTone.Neutral);
        }
    }

    private static DeviceCheckLine BuildEncoderLine(DeviceEncoderState encoder, bool allowCpuEncode)
    {
        switch (encoder)
        {
            case DeviceEncoderState.Checking:
                return new("视频导出加速", EncoderCheckingText, DeviceCheckTone.Neutral);
            case DeviceEncoderState.Available:
                return new("视频导出加速", EncoderAvailableText, DeviceCheckTone.Good);
            case DeviceEncoderState.Unavailable:
                return new("视频导出加速",
                    allowCpuEncode ? EncoderUnavailableCpuAllowedText : EncoderUnavailableCpuBlockedText,
                    DeviceCheckTone.Warning);
            case DeviceEncoderState.Failed:
                return new("视频导出加速", EncoderFailedText, DeviceCheckTone.Error);
            default:
                return new("视频导出加速", EncoderUnknownText, DeviceCheckTone.Neutral);
        }
    }

    private static DeviceCheckLine BuildFeatureLine(IReadOnlyList<string>? unavailableFeatures)
    {
        if (unavailableFeatures is null)
            return new("模型与组件", "尚未检查，可在设置里重新检测", DeviceCheckTone.Neutral);

        if (unavailableFeatures.Count == 0)
            return new("模型与组件", "必要组件齐全，未逐项实测", DeviceCheckTone.Good);

        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in unavailableFeatures)
        {
            string name = CleanInline(raw, MaxFeatureNameLength);
            if (name.Length == 0) continue;
            if (seen.Add(name)) unique.Add(name);
        }

        if (unique.Count == 0)
            return new("模型与组件", "部分组件缺失" + RepairSuffix, DeviceCheckTone.Warning);

        return new("模型与组件", BuildMissingFeaturesText(unique), DeviceCheckTone.Warning);
    }

    /// <summary>缺组件摘要控制在约 40 字以内：优先列最多 3 项，超长时减少展示项并标注总数。</summary>
    private static string BuildMissingFeaturesText(List<string> unique)
    {
        int maxTake = Math.Min(unique.Count, MaxShownFeatures);
        for (int take = maxTake; take >= 1; take--)
        {
            var shown = new List<string>(take);
            for (int i = 0; i < take; i++) shown.Add(unique[i]);
            string countPart = unique.Count > take ? $" 等 {unique.Count} 项" : "";
            string text = $"缺少：{string.Join("、", shown)}{countPart}{RepairSuffix}";
            if (text.Length <= MaxPlainLineLength || take == 1) return text;
        }
        return "部分组件缺失" + RepairSuffix;
    }

    /// <summary>系统与内存摘要。ramGB / vramGB 传实测口径（未知传 0，不要传内部保守兜底值）；
    /// weakDevice 传 <c>SafeRender.IsWeakDeviceForDisplay</c>。未知值只报“暂未识别”且用中性色，
    /// 绝不冒充“配置正常”；真实低配（实测显存/内存/核数或可靠弱设备结论）才报“配置偏弱”。</summary>
    private static DeviceCheckLine BuildSystemLine(double ramGB, double vramGB, int cpuCores, bool weakDevice)
    {
        bool ramKnown = TryNormalizeCapacity(ramGB, out double ram);
        bool vramKnown = TryNormalizeCapacity(vramGB, out double vram);
        bool coresKnown = cpuCores > 0 && cpuCores <= MaxPlausibleCpuCores;

        bool lowSpec = (ramKnown && WeakDeviceRules.NominalGb(ram) < WeakDeviceRules.MinNominalRamGb)
                    || (vramKnown && vram < WeakDeviceRules.MinVramGb);
        bool weak = weakDevice || lowSpec;

        string summary;
        if (!ramKnown && !vramKnown)
        {
            summary = "内存和显存暂未识别";
        }
        else
        {
            string ramPart = ramKnown ? $"{FormatGb(ram)} 内存" : "内存暂未识别";
            string vramPart = vramKnown ? $"{FormatGb(vram)} 显存" : "显存暂未识别";
            summary = ramPart + " / " + vramPart;
        }
        if (coresKnown)
            summary += $" / {cpuCores} 核";

        if (weak)
            return new("系统与内存", $"配置偏弱：{string.Join("、", BuildWeakReasons(ramKnown, ram, vramKnown, vram, coresKnown, cpuCores))}，较慢，可降倍率", DeviceCheckTone.Warning);
        if (!ramKnown || !vramKnown)
            return new("系统与内存", $"{summary}，可点「重新检测」", DeviceCheckTone.Neutral);
        return new("系统与内存", $"配置正常：{summary}", DeviceCheckTone.Good);
    }

    /// <summary>弱设备行只列真正成立的低配项（显存/内存/核数），避免大数值组合超过 40 字；
    /// 若低配来自无 GPU/仅核显等非容量证据，则用精简兜底文案，未知容量据实写暂未识别。</summary>
    private static List<string> BuildWeakReasons(bool ramKnown, double ram, bool vramKnown, double vram,
        bool coresKnown, int cpuCores)
    {
        var reasons = new List<string>();
        if (ramKnown && WeakDeviceRules.NominalGb(ram) < WeakDeviceRules.MinNominalRamGb)
            reasons.Add($"{FormatGb(ram)} 内存");
        if (vramKnown && vram < WeakDeviceRules.MinVramGb)
            reasons.Add($"{FormatGb(vram)} 显存");
        if (coresKnown && cpuCores <= WeakDeviceRules.MaxFewCores)
            reasons.Add($"{cpuCores} 核");
        if (reasons.Count == 0)
        {
            if (!ramKnown && !vramKnown) reasons.Add("内存和显存暂未识别");
            else if (!vramKnown) reasons.Add("显存暂未识别");
            else if (!ramKnown) reasons.Add("内存暂未识别");
            else reasons.Add("设备性能有限");
        }
        return reasons;
    }

    private static bool TryNormalizeCapacity(double value, out double normalized)
    {
        if (double.IsFinite(value) && value > 0)
        {
            normalized = value;
            return true;
        }
        normalized = 0;
        return false;
    }

    private static string FormatGb(double gb)
    {
        double rounded = Math.Round(gb, 1, MidpointRounding.AwayFromZero);
        if (rounded < 0.1)
            return "<0.1 GB";
        return rounded.ToString("0.#", CultureInfo.InvariantCulture) + " GB";
    }

    private static string CleanInline(string? value, int maxLength)
    {
        if (maxLength <= 0 || string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder(value.Length);
        bool pendingSpace = false;
        foreach (char ch in value.Trim())
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }
        string text = sb.ToString();
        if (text.Length <= maxLength) return text;
        if (maxLength == 1) return text.Substring(0, 1);
        return text.Substring(0, maxLength - 1) + "…";
    }
}
