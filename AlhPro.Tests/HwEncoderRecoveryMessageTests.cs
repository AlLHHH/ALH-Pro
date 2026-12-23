using AlhPro.Core;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>硬件编码恢复预检三态（成功 / 确实不可用 / 超时或失败原因未定）及其导出报错短提示的回归测试。
/// 钉住的边界：超时或检测失败绝不能再说成“已实测 nvenc/amf/qsv 都无法编码”，也不能误导用户认定硬件损坏。</summary>
public class HwEncoderRecoveryMessageTests
{
    [Fact]
    public void Timeout_or_failure_is_inconclusive_and_hint_says_retry_later_or_restart()
    {
        HwEncoderRecoveryOutcome outcome = HardwareEncoderStateRules.ResolveRecoveryOutcome(
            foundEncoder: false, sawWatchdogTimeout: true, completedAllCandidates: true);
        Assert.Equal(HwEncoderRecoveryOutcome.Inconclusive, outcome);

        string hint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(outcome);
        Assert.Contains("稍后重试", hint);
        Assert.Contains("重启", hint);
        Assert.DoesNotContain("已实测", hint);
        Assert.DoesNotContain("nvenc", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("amf", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("qsv", hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("不支持", hint);
        Assert.True(hint.Length <= 40, $"超时/失败提示应约 40 字以内，实际 {hint.Length} 字：{hint}");
    }

    [Fact]
    public void Aborted_recovery_is_inconclusive_and_not_reported_as_confirmed_unavailable()
    {
        // 取消/未跑完候选（completedAllCandidates=false）同样不能冒充“确实未找到可用编码器”。
        Assert.Equal(HwEncoderRecoveryOutcome.Inconclusive,
            HardwareEncoderStateRules.ResolveRecoveryOutcome(false, sawWatchdogTimeout: false, completedAllCandidates: false));
        Assert.Equal(HwEncoderRecoveryOutcome.Inconclusive,
            HardwareEncoderStateRules.ResolveRecoveryOutcome(false, sawWatchdogTimeout: true, completedAllCandidates: false));

        string timeoutHint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.Inconclusive);
        string unavailableHint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.NoEncoderAvailable);
        Assert.NotEqual(unavailableHint, timeoutHint);
    }

    [Fact]
    public void Confirmed_no_encoder_is_distinct_plain_hint_about_encoder_not_timeout()
    {
        HwEncoderRecoveryOutcome outcome = HardwareEncoderStateRules.ResolveRecoveryOutcome(
            foundEncoder: false, sawWatchdogTimeout: false, completedAllCandidates: true);
        Assert.Equal(HwEncoderRecoveryOutcome.NoEncoderAvailable, outcome);

        string hint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryResult.NoEncoderAvailable);
        Assert.Contains("未找到", hint);
        Assert.Contains("硬件编码器", hint);
        Assert.DoesNotContain("超时", hint);
        Assert.DoesNotContain("重启", hint);
        Assert.DoesNotContain("已实测", hint);
        Assert.True(hint.Length <= 40, $"确实不可用提示应约 40 字以内，实际 {hint.Length} 字：{hint}");
        Assert.NotEqual(
            CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.Inconclusive),
            hint);
    }

    [Fact]
    public void Found_encoder_is_success_with_no_failure_hint()
    {
        HwEncoderRecoveryOutcome outcome = HardwareEncoderStateRules.ResolveRecoveryOutcome(
            foundEncoder: true, sawWatchdogTimeout: true, completedAllCandidates: false);
        Assert.Equal(HwEncoderRecoveryOutcome.Found, outcome);

        HwEncoderRecoveryResult result = HwEncoderRecoveryResult.Found("h264_nvenc");
        Assert.Equal(HwEncoderRecoveryOutcome.Found, result.Outcome);
        Assert.Equal("h264_nvenc", result.Encoder);

        string hint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(result);
        Assert.Contains("通过", hint);
        Assert.DoesNotContain("重试", hint);
        Assert.DoesNotContain("重启", hint);
        Assert.DoesNotContain("失败", hint);
        Assert.True(hint.Length <= 40, $"成功提示应约 40 字以内，实际 {hint.Length} 字：{hint}");
        Assert.Equal(hint, CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.Found));
    }

    [Fact]
    public void All_three_outcomes_have_distinct_short_hints()
    {
        string succeeded = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.Found);
        string unavailable = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.NoEncoderAvailable);
        string inconclusive = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.Inconclusive);

        Assert.NotEqual(succeeded, unavailable);
        Assert.NotEqual(succeeded, inconclusive);
        Assert.NotEqual(unavailable, inconclusive);
        Assert.All(new[] { succeeded, unavailable, inconclusive }, msg =>
        {
            Assert.False(string.IsNullOrWhiteSpace(msg));
            Assert.True(msg.Length <= 40, $"提示应约 40 字以内，实际 {msg.Length} 字：{msg}");
        });
    }

    [Fact]
    public void Concurrent_success_overrides_stale_recovery_and_keeps_the_working_encoder()
    {
        foreach (var staleOutcome in new[]
                 {
                     HwEncoderRecoveryOutcome.NoEncoderAvailable,
                     HwEncoderRecoveryOutcome.Inconclusive,
                 })
        {
            var stale = new HwEncoderRecoveryResult(null, staleOutcome);
            HwEncoderRecoveryResult reconciled = HardwareEncoderStateRules.ReconcileWithWorkingEncoder(stale, "h264_nvenc");
            Assert.Equal(HwEncoderRecoveryOutcome.Found, reconciled.Outcome);
            Assert.Equal("h264_nvenc", reconciled.Encoder);
            // 没有并发成功时保持本任务原结论，不影响后续报错或回退。
            Assert.Equal(stale, HardwareEncoderStateRules.ReconcileWithWorkingEncoder(stale, null));
            Assert.Equal(stale, HardwareEncoderStateRules.ReconcileWithWorkingEncoder(stale, "   "));
        }

        // 自己已经成功时保留自己的编码器，不被其他列表项替换。
        HwEncoderRecoveryResult own = HwEncoderRecoveryResult.Found("hevc_nvenc");
        HwEncoderRecoveryResult kept = HardwareEncoderStateRules.ReconcileWithWorkingEncoder(own, "h264_nvenc");
        Assert.Equal(HwEncoderRecoveryOutcome.Found, kept.Outcome);
        Assert.Equal("hevc_nvenc", kept.Encoder);
    }

    [Fact]
    public void Non_timeout_inconclusive_failure_marks_state_failed_without_overwriting_new_success()
    {
        // 普通异常/提前中止导致 Inconclusive 且本轮无成功：旧的 Unavailable/Unknown/Failed 都修正为 Failed。
        foreach (var prior in new[]
                 {
                     DeviceEncoderState.Unknown,
                     DeviceEncoderState.Checking,
                     DeviceEncoderState.Unavailable,
                     DeviceEncoderState.Failed,
                 })
        {
            Assert.Equal(DeviceEncoderState.Failed,
                HardwareEncoderStateRules.AfterRecoveryAttempt(prior,
                    hasWorkingEncoder: false, sawWatchdogTimeout: false, detectionFailed: true));
        }

        // 即使本轮检测失败，只要已有可用硬编（并发成功）就仍为 Available，旧失败不能覆盖新成功。
        foreach (var prior in new[]
                 {
                     DeviceEncoderState.Unknown,
                     DeviceEncoderState.Unavailable,
                     DeviceEncoderState.Failed,
                 })
        {
            Assert.Equal(DeviceEncoderState.Available,
                HardwareEncoderStateRules.AfterRecoveryAttempt(prior,
                    hasWorkingEncoder: true, sawWatchdogTimeout: false, detectionFailed: true));
        }
    }

    [Fact]
    public void Cancellation_without_timeout_leaves_state_unchanged_but_prior_timeout_still_failed()
    {
        foreach (var prior in new[]
                 {
                     DeviceEncoderState.Unknown,
                     DeviceEncoderState.Checking,
                     DeviceEncoderState.Unavailable,
                     DeviceEncoderState.Failed,
                     DeviceEncoderState.Available,
                 })
        {
            Assert.Equal(prior,
                HardwareEncoderStateRules.AfterRecoveryAttempt(prior,
                    hasWorkingEncoder: false, sawWatchdogTimeout: false, detectionFailed: false));
            Assert.Equal(prior,
                HardwareEncoderStateRules.AfterRecoveryAttempt(prior,
                    hasWorkingEncoder: false, sawWatchdogTimeout: false));
        }

        // 取消前已出现看门狗超时且无成功：沿用既有行为仍记 Failed；取消不改已有成功。
        Assert.Equal(DeviceEncoderState.Failed,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Unavailable,
                hasWorkingEncoder: false, sawWatchdogTimeout: true, detectionFailed: false));
        Assert.Equal(DeviceEncoderState.Available,
            HardwareEncoderStateRules.AfterRecoveryAttempt(DeviceEncoderState.Available,
                hasWorkingEncoder: true, sawWatchdogTimeout: false, detectionFailed: false));
    }

    [Fact]
    public void Export_gate_uses_recovery_outcome_for_thrown_hint_and_keeps_cpu_fallback_logic()
    {
        string vs = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        string code = CodeOnly(vs);

        // 开跑前闸门使用结构化结果，按三态给出提示，不再把超时/失败一律抛成“已实测都不支持”的长文案。
        Assert.Contains("RecoverHwEncoderByPreflightResultAsync(", code);
        Assert.Contains("HwEncoderRecoveryOutcome.Found", code);
        Assert.Contains("HwEncoderRecoveryOutcome.NoEncoderAvailable", code);
        Assert.Contains("CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(recovery)", code);
        Assert.Contains("throw new InvalidOperationException(recoveryHint);", code);
        Assert.DoesNotContain("throw new InvalidOperationException(AlhPro.Core.CpuFallbackPolicy.DescribeNoHwEncoder());", code);

        // 并发复查必须在 _hwLock 内读取最新 WorkingHwEncoders，且位于报错 / CPU 回退分支之前。
        int gateStart = code.IndexOf("RecoverHwEncoderByPreflightResultAsync(", StringComparison.Ordinal);
        int preflight = code.IndexOf("await PreflightEncodeOrThrowAsync(", gateStart, StringComparison.Ordinal);
        Assert.True(gateStart >= 0 && preflight > gateStart);
        string gate = code.Substring(gateStart, preflight - gateStart);
        int recheck = gate.IndexOf("lock (_hwLock)", StringComparison.Ordinal);
        int throwAt = gate.IndexOf("throw new InvalidOperationException(recoveryHint);", StringComparison.Ordinal);
        int fallbackAt = gate.IndexOf("CpuFallbackPolicy.SelectCpuEncoder(", StringComparison.Ordinal);
        Assert.True(recheck > 0, "闸门缺少并发复查 _hwLock");
        Assert.Contains("WorkingHwEncoders.Count > 0", gate);
        Assert.Contains("ReconcileWithWorkingEncoder(recovery, currentWorkingEncoder)", gate);
        Assert.True(throwAt > recheck, "并发复查必须在报错之前");
        Assert.True(fallbackAt > recheck, "并发复查必须在 CPU 回退之前");

        // 用户显式开启允许 CPU 软编时沿用现有回退逻辑（仍选 CPU 编码器并继续，不抛拦停错误）。
        Assert.Contains("CpuFallbackPolicy.AllowsCpuFallback()", code);
        Assert.Contains("CpuFallbackPolicy.SelectCpuEncoder(", code);
        Assert.Contains("用户已开启「允许 CPU 软编」", code);

        // 保留“确实未找到”时把完整说明写进文件日志（旧测试/诊断包仍能看到 nvenc/amf/qsv 细因）；
        // 该调用仍位于参数级预检之前（既有顺序契约不变）。
        int detailLog = code.IndexOf("CpuFallbackPolicy.DescribeNoHwEncoder()", StringComparison.Ordinal);
        Assert.True(detailLog > 0 && preflight > detailLog);

        // 恢复预检结构化方法自身保留三态返回与状态迁移/成功覆盖保护；
        // 非超时 Inconclusive 异常通过 detectionFailed 落 Failed，取消仍由 OCE 分支原样抛出。
        string en = CodeOnly(ReadRepoFile("ImgUpscalerUI", "VideoService.Encode.cs"));
        Assert.Contains("RecoverHwEncoderByPreflightResultAsync(", en);
        Assert.Contains("HwEncoderRecoveryResult.Found(enc)", en);
        Assert.Contains("HardwareEncoderStateRules.ResolveRecoveryOutcome(", en);
        Assert.Contains("HwEncoderRecoveryResult.Inconclusive", en);
        Assert.Contains("bool detectionFailed = false;", en);
        Assert.Contains("detectionFailed = true;", en);
        Assert.Contains("catch (OperationCanceledException)", en);
        Assert.Contains("AfterRecoveryAttempt(current, WorkingHwEncoders.Count > 0, recoveryStalled, detectionFailed)", en);
        // 三态日志：先算 outcome 再按 Inconclusive/NoEncoderAvailable 写不同口径，超时/未完成不再说“逐个实测也都编不出来”。
        int outcomeAt = en.IndexOf("ResolveRecoveryOutcome(", StringComparison.Ordinal);
        int overclaimLog = en.IndexOf("逐个实测也都编不出来", outcomeAt, StringComparison.Ordinal);
        Assert.True(outcomeAt > 0 && overclaimLog > outcomeAt);
        Assert.Contains("硬件编码恢复预检超时或未完成,原因未定", en);
    }

    private static string CodeOnly(string src)
    {
        var sb = new System.Text.StringBuilder(src.Length);
        foreach (var line in src.Split('\n'))
        {
            bool inStr = false, inChar = false;
            int cut = line.Length;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inStr)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (inChar)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '\'') inChar = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == '\'') { inChar = true; continue; }
                if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') { cut = i; break; }
            }
            sb.Append(line[..cut]).Append('\n');
        }
        return sb.ToString();
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }
}
