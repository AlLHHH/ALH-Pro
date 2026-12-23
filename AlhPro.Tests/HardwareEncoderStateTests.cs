using System;
using System.IO;
using System.Text.RegularExpressions;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>硬件编码探测只读状态(HardwareEncoderState)的契约测试。
///
/// 测试项目只引用 AlhPro.Core(不引用 WinUI),所以这里分两层验证:
///  1) 共享枚举 DeviceEncoderState 的 5 个状态与契约一致;
///  2) 源码契约:VideoService.GetHardwareEncoderState() 是只读快照(不触发探测、不写状态、不动闩锁),
///     且探测主流程在 未探测/探测中/可用/完整探测无可用/异常·取消·超时 下的状态映射正确。
///
/// 钉死的诚实性边界:
///  · `_hwProbed` 是"探测已启动"闩锁(开始就置 true,取消/异常时还可能保持 true),绝不能被当成"检测完成";
///  · `WorkingHwEncoders` 未探测时本来就是空的,不能凭空列表直接判"确认无可用硬件编码";
///  · 探测异常/取消/看门狗判定的探测超时都必须落 Failed 或 Unknown,不能落 Unavailable。</summary>
public class HardwareEncoderStateTests
{
    private static string ReadEncodeSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(dir.FullName, "ImgUpscalerUI", "VideoService.Encode.cs");
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到 ImgUpscalerUI/VideoService.Encode.cs");
    }

    /// <summary>去行注释并压平空白,方便做结构断言而不绑定缩进/换行。目标代码段内没有字符串含 `//`。</summary>
    private static string Compact(string source)
    {
        string noLineComments = Regex.Replace(source, @"//.*?$", "", RegexOptions.Multiline);
        return Regex.Replace(noLineComments, @"\s+", " ").Trim();
    }

    [Fact]
    public void Encoder_state_enum_matches_the_shared_contract()
    {
        var values = Enum.GetValues<DeviceEncoderState>();
        Assert.Equal(5, values.Length);
        Assert.Equal(DeviceEncoderState.Unknown, values[0]);
        Assert.Equal(DeviceEncoderState.Checking, values[1]);
        Assert.Equal(DeviceEncoderState.Available, values[2]);
        Assert.Equal(DeviceEncoderState.Unavailable, values[3]);
        Assert.Equal(DeviceEncoderState.Failed, values[4]);
    }

    [Fact]
    public void Readonly_interface_never_starts_a_probe_or_mutates_state()
    {
        string src = ReadEncodeSource();
        string compact = Compact(src);

        // 接口签名必须与协作约定完全一致,读取只能走原子只读(不拿锁等待探测线程、不触发任何探测)。
        Assert.Contains(
            "internal static AlhPro.Core.DeviceEncoderState GetHardwareEncoderState() => (AlhPro.Core.DeviceEncoderState)Volatile.Read(ref _hwProbeStateCode);",
            compact);

        int start = src.IndexOf("internal static AlhPro.Core.DeviceEncoderState GetHardwareEncoderState()", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 GetHardwareEncoderState 定义");
        int end = src.IndexOf("\n    /// <summary>NVDEC", start, StringComparison.Ordinal);
        Assert.True(end > start, "找不到 GetHardwareEncoderState 结束边界");
        string body = Compact(src.Substring(start, end - start));

        // 不得触发新探测/恢复/编码命令,也不得写入任何探测状态或闩锁。
        Assert.DoesNotContain("EnsureHwProbe", body);
        Assert.DoesNotContain("EnsureHwProbeReady", body);
        Assert.DoesNotContain("TryProbeEncoder", body);
        Assert.DoesNotContain("RecoverHwEncoderByPreflight", body);
        Assert.DoesNotContain("RunAsync", body);
        Assert.DoesNotContain("TryPreflight", body);
        Assert.DoesNotContain("Volatile.Write", body);
        Assert.DoesNotContain("Interlocked", body);
        Assert.DoesNotContain("_hwProbed", body);
        Assert.DoesNotContain("WorkingHwEncoders", body);
        Assert.DoesNotContain("HwRecipes", body);
    }

    [Fact]
    public void Probe_state_transitions_cover_unknown_checking_available_unavailable_and_failed()
    {
        string src = ReadEncodeSource();
        string compact = Compact(src);

        // 初始 = 未探测。
        Assert.Contains(
            "private static int _hwProbeStateCode = (int)AlhPro.Core.DeviceEncoderState.Unknown;",
            compact);

        int start = src.IndexOf("private static async Task EnsureHwProbeAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 EnsureHwProbeAsync");
        int next = src.IndexOf("private static async Task<bool> TryProbeEncoderAsync(", start, StringComparison.Ordinal);
        Assert.True(next > start, "找不到 TryProbeEncoderAsync");
        string probe = Compact(src.Substring(start, next - start));

        // 拿闩锁后才标"正在探测";已有实测可用编码器时保持 Available。
        Assert.Contains("if (_hwProbed) return; _hwProbed = true;", probe);
        Assert.Contains("if (WorkingHwEncoders.Count == 0) SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Checking);", probe);

        // 取消时既有闩锁放开路径:无可用编码器 → Unknown(未探完,可重探),已有可用编码器 → Available。
        Assert.Contains("_hwProbed = false;", probe);
        Assert.Contains(
            "SetHwProbeStateLocked(WorkingHwEncoders.Count > 0 ? AlhPro.Core.DeviceEncoderState.Available : AlhPro.Core.DeviceEncoderState.Unknown);",
            probe);

        // 探测异常逃出:不吞异常、不改闩锁,状态落 Failed(或已有可用编码器时 Available)。
        Assert.Contains(
            "SetHwProbeStateLocked(WorkingHwEncoders.Count > 0 ? AlhPro.Core.DeviceEncoderState.Available : AlhPro.Core.DeviceEncoderState.Failed);",
            probe);

        // 最后一档探测期间被取消(既有循环未放开闩锁)或出现看门狗判定超时 → Failed;只有完整走完且没超时才 Unavailable。
        Assert.Contains("if (ct.IsCancellationRequested) encoderPassCompleted = false;", probe);
        Assert.Contains("if (WorkingHwEncoders.Count > 0) SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Available);", probe);
        Assert.Contains(
            "else if (!encoderPassCompleted || Volatile.Read(ref _hwProbeStalled) != 0) SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Failed);",
            probe);
        Assert.Contains("else SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Unavailable);", probe);

        // 任一编码器实测通过(探测与"探测误判补救"共用 TryProbeEncoderAsync)→ Available。
        string rest = Compact(src.Substring(next));
        Assert.Contains(
            "if (!WorkingHwEncoders.Contains(enc)) WorkingHwEncoders.Add(enc); HwRecipes[enc] = new HwEncoderRecipe(ff, noPreset); SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Available);",
            rest);
        // 看门狗判定的探测超时(EngineStallException)单独留痕,不能被当作普通"该档不支持"而误报 Unavailable。
        Assert.Contains("if (ex is EngineStallException) Volatile.Write(ref _hwProbeStalled, 1);", rest);
    }

    // ---------- 恢复预检（真实尺寸重试）行为与状态迁移 ----------

    [Fact]
    public void Recovery_watchdog_timeout_with_no_working_encoder_records_failed()
    {
        // 首次完整检测无结果（Unavailable）后，真实尺寸重试看门狗超时且本轮无成功编码器 → Failed，不再报 Unavailable。
        Assert.Equal(DeviceEncoderState.Failed,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Unavailable,
                hasWorkingEncoder: false, sawWatchdogTimeout: true));
        Assert.Equal(DeviceEncoderState.Failed,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Unknown,
                hasWorkingEncoder: false, sawWatchdogTimeout: true));
    }

    [Fact]
    public void Recovery_success_after_failure_or_timeout_records_available()
    {
        var afterTimeout = HardwareEncoderStateRules.AfterRecoveryAttempt(
            DeviceEncoderState.Unavailable, hasWorkingEncoder: false, sawWatchdogTimeout: true);
        Assert.Equal(DeviceEncoderState.Failed, afterTimeout);

        Assert.Equal(DeviceEncoderState.Available,
            HardwareEncoderStateRules.AfterRecoveryAttempt(afterTimeout,
                hasWorkingEncoder: true, sawWatchdogTimeout: true));
        Assert.Equal(DeviceEncoderState.Available,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Failed,
                hasWorkingEncoder: true, sawWatchdogTimeout: false));
        Assert.Equal(DeviceEncoderState.Available,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Checking,
                hasWorkingEncoder: true, sawWatchdogTimeout: true));
    }

    [Fact]
    public void Old_timeout_or_cancel_cannot_overwrite_new_success()
    {
        // 新成功已置 Available 且 WorkingHwEncoders 非空；旧一轮超时/取消/普通失败后来收尾也必须是 Available。
        foreach (bool sawTimeout in new[] { false, true })
        {
            Assert.Equal(DeviceEncoderState.Available,
                HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Available,
                    hasWorkingEncoder: true, sawWatchdogTimeout: sawTimeout));
        }
    }

    [Fact]
    public void Recovery_without_timeout_preserves_existing_state_and_cancel_does_not_fake_conclusion()
    {
        foreach (var state in new[]
                 {
                     DeviceEncoderState.Unknown,
                     DeviceEncoderState.Checking,
                     DeviceEncoderState.Unavailable,
                     DeviceEncoderState.Failed,
                     DeviceEncoderState.Available,
                 })
        {
            Assert.Equal(state,
                HardwareEncoderStateRules.AfterRecoveryAttempt(state,
                    hasWorkingEncoder: false, sawWatchdogTimeout: false));
        }

        // 取消前已出现看门狗超时且仍无可用编码器：结论不可靠，仍记为 Failed。
        Assert.Equal(DeviceEncoderState.Failed,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Unavailable,
                hasWorkingEncoder: false, sawWatchdogTimeout: true));
    }

    [Fact]
    public void Recovery_preflight_watchdog_timeout_updates_state_under_lock_without_touching_decode_or_selection()
    {
        string src = ReadEncodeSource();
        int start = src.IndexOf("internal static async Task<string?> RecoverHwEncoderByPreflightAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 RecoverHwEncoderByPreflightAsync");
        int end = src.IndexOf("private static System.Collections.Generic.List<string> HwEncoderSnapshot()", start, StringComparison.Ordinal);
        Assert.True(end > start, "找不到 RecoverHwEncoderByPreflightAsync 结束边界");
        string recovery = Compact(src.Substring(start, end - start));

        // 每次调用复位本轮局部标记；TryProbe 捕获看门狗超时时回调给本轮。
        Assert.Contains("bool recoveryStalled = false;", recovery);
        Assert.Contains("onWatchdogTimeout: () => recoveryStalled = true", recovery);

        // 无成功收尾时才在 _hwLock 内做一次短状态提交（锁内无 await）：有可用编码器一律 Available，
        // 无编码器且本轮超时 → Failed；普通失败/取消保持原状态。
        Assert.Contains("if (!recovered)", recovery);
        Assert.Contains("lock (_hwLock)", recovery);
        Assert.Contains(
            "var next = AlhPro.Core.HardwareEncoderStateRules.AfterRecoveryAttempt(current, WorkingHwEncoders.Count > 0, recoveryStalled, detectionFailed);",
            recovery);
        Assert.Contains("bool detectionFailed = false;", recovery);
        Assert.Contains("if (next != current) SetHwProbeStateLocked(next);", recovery);

        // 不牵连解码探测，不改变编码选择/CPU 回退，真实尺寸预检命令保持原样。
        Assert.DoesNotContain("_hwJpegDecode", recovery);
        Assert.DoesNotContain("PickVideoEncoder", recovery);
        Assert.DoesNotContain("CpuFallback", recovery);
        Assert.Contains(
            "AlhPro.Core.VideoEncodeGuard.BuildPreflightCommand(w, h, fps, args, tmp)",
            recovery);

        // TryProbe 保留看门狗全局留痕，并通知本轮恢复回调；成功路径仍立即置 Available。
        int probeStart = src.IndexOf("private static async Task<bool> TryProbeEncoderAsync(", StringComparison.Ordinal);
        int probeEnd = src.IndexOf("internal static async Task<string?> RecoverHwEncoderByPreflightAsync(", probeStart, StringComparison.Ordinal);
        Assert.True(probeStart >= 0 && probeEnd > probeStart);
        string probe = Compact(src.Substring(probeStart, probeEnd - probeStart));
        Assert.Contains("Action? onWatchdogTimeout = null", probe);
        Assert.Contains("if (ex is EngineStallException) Volatile.Write(ref _hwProbeStalled, 1);", probe);
        Assert.Contains("if (ex is EngineStallException) onWatchdogTimeout?.Invoke();", probe);
        Assert.Contains(
            "if (!WorkingHwEncoders.Contains(enc)) WorkingHwEncoders.Add(enc); HwRecipes[enc] = new HwEncoderRecipe(ff, noPreset); SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Available);",
            probe);
    }
}
