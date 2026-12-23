namespace AlhPro.Core;

/// <summary>一次真实尺寸恢复预检的结论三态（与状态迁移分开记录，供导出报错区分“确实不可用”与“原因未定”）。</summary>
public enum HwEncoderRecoveryOutcome
{
    /// <summary>本轮真实尺寸预检找到并记下可用硬编（<see cref="HwEncoderRecoveryResult.Encoder"/> 非空）。</summary>
    Found,
    /// <summary>本轮完整跑完且未超时/取消，确认确实未找到可用编码器。</summary>
    NoEncoderAvailable,
    /// <summary>看门狗超时、取消或预检异常导致原因未定，不能当作“硬件不支持”。</summary>
    Inconclusive,
}

/// <summary>恢复预检结构化结果：编码器成功时带编码器名，失败时带“确实不可用 / 原因未定”结论。</summary>
public sealed record HwEncoderRecoveryResult(string? Encoder, HwEncoderRecoveryOutcome Outcome)
{
    public static HwEncoderRecoveryResult Found(string encoder)
        => new(encoder, HwEncoderRecoveryOutcome.Found);

    public static HwEncoderRecoveryResult NoEncoderAvailable { get; }
        = new(null, HwEncoderRecoveryOutcome.NoEncoderAvailable);

    public static HwEncoderRecoveryResult Inconclusive { get; }
        = new(null, HwEncoderRecoveryOutcome.Inconclusive);
}

/// <summary>硬件编码恢复预检结束时的状态迁移纯逻辑（实际读写仍在 VideoService 的 _hwLock 内完成）。</summary>
public static class HardwareEncoderStateRules
{
    /// <summary>把恢复预检的执行事实归一为三态结论：成功优先；无成功且本轮超时或未完整跑完 →
    /// 原因未定；无成功、无超时且完整跑完所有候选 → 确实未找到可用编码器。</summary>
    public static HwEncoderRecoveryOutcome ResolveRecoveryOutcome(
        bool foundEncoder, bool sawWatchdogTimeout, bool completedAllCandidates)
    {
        if (foundEncoder) return HwEncoderRecoveryOutcome.Found;
        if (sawWatchdogTimeout || !completedAllCandidates) return HwEncoderRecoveryOutcome.Inconclusive;
        return HwEncoderRecoveryOutcome.NoEncoderAvailable;
    }

    /// <summary>并发成功复查：本任务旧结果若为“确实不可用 / 原因未定”，但复查时已有别的任务
    /// 实测可用的编码器（在 _hwLock 内读取），则以该编码器为准继续导出，不能因旧结论失败或回退 CPU。</summary>
    public static HwEncoderRecoveryResult ReconcileWithWorkingEncoder(
        HwEncoderRecoveryResult ownResult, string? currentWorkingEncoder)
    {
        if (ownResult.Outcome == HwEncoderRecoveryOutcome.Found) return ownResult;
        if (!string.IsNullOrWhiteSpace(currentWorkingEncoder))
            return HwEncoderRecoveryResult.Found(currentWorkingEncoder.Trim());
        return ownResult;
    }

    /// <summary>一次真实尺寸恢复预检结束（含取消）时决定最终状态：
    /// · 已有任一实测可用硬编（含并发成功或超时后又成功）→ 永远 Available，旧失败/超时结论不能覆盖新成功；
    /// · 没有可用硬编但本轮出现看门狗超时，或本轮为 Inconclusive 的检测失败（异常/提前中止，非取消）→ Failed；
    /// · 既无成功也无失败（普通确认不可用/取消）→ 保持原状态，不把已有 Failed 降回 Unavailable，也不打断 Checking。</summary>
    public static DeviceEncoderState AfterRecoveryAttempt(
        DeviceEncoderState current,
        bool hasWorkingEncoder,
        bool sawWatchdogTimeout,
        bool detectionFailed = false)
    {
        if (hasWorkingEncoder) return DeviceEncoderState.Available;
        if (sawWatchdogTimeout || detectionFailed) return DeviceEncoderState.Failed;
        return current;
    }
}
