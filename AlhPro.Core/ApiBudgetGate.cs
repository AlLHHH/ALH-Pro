using System;
using System.Collections.Generic;

namespace AlhPro.Core;

/// <summary>
/// 共享 GitHub API 预算闸门(纯逻辑、时钟由调用方传入 ⇒ 可单测)。
///
/// 【为什么要有它】匿名 GitHub API 限额 60 次/小时/出口 IP,更新检查也要用同一份额度。
/// 广告 / 提示 / 广告图共用这一道闸门:
///   · 每小时最多 <see cref="HourlyBudget"/> 次"会消耗配额"的请求(默认 45,预留 15 给更新检查);
///   · GitHub 对带 If-None-Match 的条件请求返回 304 时**不计数** ⇒ 调用方拿到 304 后调用
///     <see cref="Refund"/> 退回预约;整轮超时取消/主动取消的请求也退回,不白占额度;
///   · 真正尝试失败(403/限流/超时/返回不可解析)才 <see cref="MarkCooldown"/> 进入短冷却;
///   · **预算用完只是干净地返回 false(跳过 API 走镜像/raw),绝不设置失败冷却**;
///     一小时的滑动窗口里有旧预约滑出后立刻自动恢复,不会多罚 10 分钟。
/// </summary>
public sealed class ApiBudgetGate
{
    private readonly object _gate = new();
    private readonly int _hourlyBudget;
    private readonly TimeSpan _window;
    private readonly TimeSpan _cooldownDuration;
    private readonly Queue<DateTime> _reservedAtUtc = new();
    private DateTime _cooldownUntilUtc = DateTime.MinValue;

    public ApiBudgetGate(int hourlyBudget, TimeSpan window, TimeSpan cooldownDuration)
    {
        _hourlyBudget = Math.Max(1, hourlyBudget);
        _window = window > TimeSpan.Zero ? window : TimeSpan.FromHours(1);
        _cooldownDuration = cooldownDuration > TimeSpan.Zero ? cooldownDuration : TimeSpan.FromMinutes(10);
    }

    public int HourlyBudget => _hourlyBudget;
    public TimeSpan Window => _window;
    public TimeSpan CooldownDuration => _cooldownDuration;

    /// <summary>是否处于"API 尝试失败"后的冷却期(与预算用完无关)。</summary>
    public bool IsInCooldown(DateTime utcNow)
    {
        lock (_gate) return utcNow < _cooldownUntilUtc;
    }

    /// <summary>滑动窗口内已预约(预计会消耗配额)的请求数。</summary>
    public int CountInWindow(DateTime utcNow)
    {
        lock (_gate)
        {
            PruneLocked(utcNow);
            return _reservedAtUtc.Count;
        }
    }

    /// <summary>预算是否已满。仅用于调用方决定要不要继续尝试其他通道(不等于失败冷却)。</summary>
    public bool IsBudgetExhausted(DateTime utcNow)
    {
        lock (_gate)
        {
            PruneLocked(utcNow);
            return _reservedAtUtc.Count >= _hourlyBudget;
        }
    }

    /// <summary>
    /// 请求发起前预约一次额度。冷却中或预算已满返回 false(不设置冷却、不抛异常);
    /// 成功返回 true 并给出预约时间戳(供 304/取消时 <see cref="Refund"/> 使用)。
    /// </summary>
    public bool TryReserve(DateTime utcNow, out DateTime reservedAtUtc)
    {
        lock (_gate)
        {
            reservedAtUtc = default;
            if (utcNow < _cooldownUntilUtc) return false;
            PruneLocked(utcNow);
            if (_reservedAtUtc.Count >= _hourlyBudget) return false;   // 干净跳过:不是失败,不冷却
            reservedAtUtc = utcNow;
            _reservedAtUtc.Enqueue(utcNow);
            return true;
        }
    }

    /// <summary>退回一次预约(条件请求 304 不计配额 / 请求被整轮超时取消)。</summary>
    public void Refund(DateTime reservedAtUtc)
    {
        lock (_gate)
        {
            if (_reservedAtUtc.Count == 0) return;
            var arr = _reservedAtUtc.ToArray();
            int idx = Array.LastIndexOf(arr, reservedAtUtc);
            if (idx < 0) return;
            _reservedAtUtc.Clear();
            for (int i = 0; i < arr.Length; i++)
                if (i != idx) _reservedAtUtc.Enqueue(arr[i]);
        }
    }

    /// <summary>记一次真实 API 尝试失败(403/限流/超时/返回不可解析),后续请求跳过 API。</summary>
    public void MarkCooldown(DateTime utcNow)
    {
        lock (_gate) _cooldownUntilUtc = utcNow + _cooldownDuration;
    }

    private void PruneLocked(DateTime utcNow)
    {
        while (_reservedAtUtc.Count > 0 && utcNow - _reservedAtUtc.Peek() >= _window)
            _reservedAtUtc.Dequeue();
    }
}
