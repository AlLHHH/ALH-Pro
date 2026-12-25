using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 回归修复任务 X 的行为级/纯函数级回归测试:
/// 1 提示半截轮不覆盖 Latest 且超时回滚 API 预约;
/// 2 RIFE v2 目录模式每趟实际产出 2*inLen 帧(N<2 不调用引擎/单帧直通,4x/8x 级联 2N→4N→8N);
/// 3 共享 API 预算用完干净跳过不触发 10 分钟冷却、304/取消退预约、条件请求降启动消耗;
/// 4 广告基线初始化为默认/最新张数,首轮残缺不缩短默认列表;
/// 5 无硬编短提示在界面侧补全 DescribeNoHwEncoder 完整指引;
/// 6 设备名归一化先替换再比较 + 同型号多卡/空名旧名不覆盖有效选卡 + 自动切换同步真实设备名;
/// 7 最终导出统一走 OutputCommitRules.CommitOwnedTempFile(已存在目标绝不覆盖/误删,自有临时源清理,成功才计入结果);
/// 8 README 核显/无独显补帧说明与代码一致(ncnn-Vulkan 主路、ONNX DirectML 回退,均不可用才明确失败)。
/// UI 工程只做接线契约(测试工程只引用 Core),纯判据直接执行 Core 行为。
/// </summary>
public class RegressionFixXTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            if (Directory.Exists(Path.Combine(d.FullName, "AlhPro.Core")) &&
                Directory.Exists(Path.Combine(d.FullName, "ImgUpscalerUI")) &&
                Directory.Exists(Path.Combine(d.FullName, "AlhPro.Tests")))
                return d.FullName;
            d = d.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    private static string Slice(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, "找不到起始标记:" + start);
        int b = text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        Assert.True(b > a, "找不到结束标记:" + end);
        return text.Substring(a, b - a);
    }

    // ───────────── 1. 提示半截轮不覆盖 Latest + 超时取消退预约 ─────────────

    [Fact]
    public void Tip_partial_round_never_commits_and_timeout_does_not_overwrite_existing_list()
    {
        // 超时/取消截断:不完整 → 不覆盖已有 Latest(首轮保留默认提示,后续保留已有缓存)
        Assert.False(FeedRoundRules.IsTipRoundComplete(timedOutOrCancelled: true, sawNon404Failure: false));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(complete: false, fetchedCount: 3));
        // 非 404 拉取失败(空串)造成缺口:同样不完整
        Assert.False(FeedRoundRules.IsTipRoundComplete(timedOutOrCancelled: false, sawNon404Failure: true));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(complete: false, fetchedCount: 5));
        // 正常枚举到缺失编号/上限:完整才允许替换;空结果仍保留旧列表
        Assert.True(FeedRoundRules.IsTipRoundComplete(timedOutOrCancelled: false, sawNon404Failure: false));
        Assert.True(FeedRoundRules.ShouldCommitTipRound(complete: true, fetchedCount: 2));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(complete: true, fetchedCount: 0));

        string tip = Read("ImgUpscalerUI", "TipFetcher.cs");
        string refresh = Slice(tip, "public static async Task RefreshAsync()", "/// <summary>拉取并解析全部提示文件");
        Assert.Contains("FetchAllDetailedAsync()", refresh);
        Assert.Contains("AlhPro.Core.FeedRoundRules.ShouldCommitTipRound(complete, tips.Length)", refresh);
        Assert.Contains("Latest = tips;", refresh);
        int guard = refresh.IndexOf("ShouldCommitTipRound", StringComparison.Ordinal);
        int assign = refresh.IndexOf("Latest = tips;", StringComparison.Ordinal);
        Assert.True(guard >= 0 && assign > guard, "半截轮检查必须挡在覆盖 Latest 之前");

        string detailed = Slice(tip, "public static async Task<(TipInfo[] Tips, bool Complete)> FetchAllDetailedAsync()",
            "/// <summary>拉取单个提示文件原文");
        Assert.Contains("timedOutOrCancelled = true;", detailed);
        Assert.Contains("sawNon404Failure = true;", detailed);
        Assert.Contains("FeedRoundRules.IsTipRoundComplete(timedOutOrCancelled, sawNon404Failure)", detailed);
        Assert.Contains("if (json is null) break;", detailed);   // 404 正常枚举结束
        // 版本门槛保留
        Assert.Contains("UpdateTag.AppliesTo(tip.OnlyForOlderThan, UpdateChecker.CurrentVersion)", detailed);
    }

    [Fact]
    public void Timed_out_api_reservation_is_refunded_and_conditional_304_is_free()
    {
        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        string conditional = Slice(ad,
            "public static async Task<ApiFetchResult> FetchViaApiConditionalAsync(",
            "/// <summary>镜像通道");
        Assert.Contains("If-None-Match", conditional);
        Assert.Contains("HttpStatusCode.NotModified", conditional);
        Assert.Contains("RefundApiCall(reservedAt);", conditional);
        Assert.Contains("catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)", conditional);
        Assert.Contains("if (!refunded) RefundApiCall(reservedAt);", conditional);
        // 旧入口的取消分支同样退预约(不会留下超时取消的预算)
        string legacy = Slice(ad,
            "public static async Task<string?> FetchViaApiAsync(string dir, string file",
            "/// <summary>API Contents 拉取结果");
        Assert.Contains("RefundApiCall();", legacy);
        Assert.Contains("throw;", legacy);
    }

    // ───────────── 2. RIFE v2 帧数 2*inLen(N<2 不调用引擎/直通单帧) ─────────────

    [Theory]
    [InlineData(2, 4)]    // 随包两款真实 exe + v2.3 权重、无 -n 目录模式实测:2/3/4/6 帧输入 → 4/6/8/12 帧(含重复尾帧)
    [InlineData(3, 6)]
    [InlineData(4, 8)]
    [InlineData(6, 12)]
    [InlineData(100, 200)]
    [InlineData(1, 0)]    // 目录模式至少 2 帧;N=1 两款 exe 实测异常(0xC0000005) ⇒ 返回 0(调用方单帧直通复制不调引擎)
    [InlineData(0, 0)]
    [InlineData(-4, 0)]
    public void Rife_v2_pass_output_is_two_n_and_rejects_sub_two_frame_inputs(int inLen, int expected)
        => Assert.Equal(expected, VideoPipeline.RifeV2PassOutputFrames(inLen));

    [Fact]
    public void Rife_v2_cascade_matches_two_n_cascading()
    {
        // 4x = 两趟 2x;8x = 三趟 2x:每趟都把上一趟实际写出的全部 2N 帧作为下一趟输入 ⇒ 2^pass × N
        int inLen = 6;
        int pass1 = VideoPipeline.RifeV2PassOutputFrames(inLen);   // 12
        int pass2 = VideoPipeline.RifeV2PassOutputFrames(pass1);   // 24
        int pass3 = VideoPipeline.RifeV2PassOutputFrames(pass2);   // 48
        Assert.Equal(12, pass1);
        Assert.Equal(24, pass2);
        Assert.Equal(48, pass3);
        Assert.Equal(inLen * 2, pass1);
        Assert.Equal(inLen * 4, pass2);
        Assert.Equal(inLen * 8, pass3);
        // N<2 每趟都不调用引擎(返回 0,单帧段由调用方直通复制),绝不伪造引擎产出
        Assert.Equal(0, VideoPipeline.RifeV2PassOutputFrames(1));
        Assert.Equal(0, VideoPipeline.RifeV2PassOutputFrames(0));
    }

    [Fact]
    public void Video_service_v2_branch_uses_actual_2n_output_for_watch_and_strict_validation()
    {
        string video = Read("ImgUpscalerUI", "VideoService.cs");
        string seg = Slice(video,
            "private static async Task<int> InterpSegmentAsync(",
            "/// <summary>把引擎产出的一帧交付到最终目录");
        string v2 = Slice(seg,
            "// v2 架构模型(anime/HD/UHD/v2.3)不支持 -n(默认 2x)",
            "else\n        {\n            // 单帧段");
        Assert.Contains("int outLen = AlhPro.Core.VideoPipeline.RifeV2PassOutputFrames(inLen);", v2);
        Assert.Contains("gpuId, outLen, curOut", v2);           // watchTotal 用实际 2N 产出
        Assert.Contains("inLen = outLen;", v2);
        Assert.Contains("expectedOutFrames = inLen;", v2);      // 交付/校验用实际最终 2N 产出
        // 严格帧数/连续序列校验保留(v4 与 v2 都不许静默截短/重复)
        Assert.Contains("ValidateFrameSequenceOrThrow(finalOut, expectedOutFrames", seg);
        Assert.Contains("expectedOutFrames = 1;", seg);         // N=1 单帧段直接复制,不调用引擎
        Assert.Contains("-n {targetFrames}", seg);             // v4 的 -n 目标帧数路径保持
    }

    // ───────────── 3. 共享 API 预算/冷却/节奏 ─────────────

    [Fact]
    public void Api_budget_exhaustion_skips_cleanly_without_failure_cooldown_and_recovers_by_window()
    {
        var t0 = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var gate = new ApiBudgetGate(45, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        for (int i = 0; i < 45; i++)
            Assert.True(gate.TryReserve(t0.AddSeconds(i), out _));
        Assert.True(gate.IsBudgetExhausted(t0.AddMinutes(5)));
        Assert.False(gate.TryReserve(t0.AddMinutes(5), out _));
        // 关键:预算用完只是干净返回 false,绝不能进入 10 分钟失败冷却
        Assert.False(gate.IsInCooldown(t0.AddMinutes(5)));
        Assert.Equal(45, gate.CountInWindow(t0.AddMinutes(5)));
        // 窗口滑出后立刻恢复(不需要额外等 10 分钟冷却)
        Assert.False(gate.TryReserve(t0.AddMinutes(59), out _));
        Assert.True(gate.TryReserve(t0.AddMinutes(60).AddSeconds(45), out _));
        Assert.Equal(1, gate.CountInWindow(t0.AddMinutes(60).AddSeconds(45)));
    }

    [Fact]
    public void Api_refund_returns_slot_for_304_and_cancelled_requests()
    {
        var t0 = new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc);
        var gate = new ApiBudgetGate(2, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        Assert.True(gate.TryReserve(t0, out var a));
        Assert.True(gate.TryReserve(t0.AddSeconds(1), out var b));
        Assert.False(gate.TryReserve(t0.AddSeconds(2), out _));
        Assert.False(gate.IsInCooldown(t0.AddSeconds(2)));

        gate.Refund(a);   // 304 / 取消退回
        Assert.Equal(1, gate.CountInWindow(t0.AddSeconds(2)));
        Assert.True(gate.TryReserve(t0.AddSeconds(3), out _));

        gate.Refund(b);
        Assert.True(gate.TryReserve(t0.AddSeconds(4), out _));
    }

    [Fact]
    public void Api_real_failure_cooldown_is_independent_from_budget_skip()
    {
        var t0 = new DateTime(2026, 12, 20, 2, 0, 0, DateTimeKind.Utc);
        var gate = new ApiBudgetGate(45, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        gate.MarkCooldown(t0);
        Assert.True(gate.IsInCooldown(t0.AddMinutes(9)));
        Assert.False(gate.TryReserve(t0.AddMinutes(9), out _));
        Assert.True(gate.TryReserve(t0.AddMinutes(10).AddSeconds(1), out _));
        Assert.False(gate.IsInCooldown(t0.AddMinutes(10).AddSeconds(1)));
    }

    [Fact]
    public void Conditional_etag_round_keeps_hourly_counted_calls_under_budget()
    {
        // 生产口径:首次启动 28 次(11 广告 + 1 个 404 边界 + 15 提示 + 1 个 404 边界)= 28;
        // 之后每 10 分钟一轮只有 2 个 404 边界计数,其余 26 个条件请求 304 退预约(0 配额)。
        // 45 次/小时预算下:28 + 5×2 = 38 ≤ 45(还留 15 给更新检查,总 ≤ 53 < 60)。
        var t0 = new DateTime(2026, 12, 20, 3, 0, 0, DateTimeKind.Utc);
        var gate = new ApiBudgetGate(45, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        int counted = 0;
        for (int i = 0; i < 28; i++)
        {
            Assert.True(gate.TryReserve(t0.AddMilliseconds(i), out _));
            counted++;
        }
        for (int round = 1; round <= 5; round++)
        {
            var at = t0.AddMinutes(10 * round);
            // 26 个 304 条件请求:先预约后全部退回
            for (int i = 0; i < 26; i++)
            {
                Assert.True(gate.TryReserve(at.AddSeconds(i), out var reserved));
                gate.Refund(reserved);
            }
            // 两个不存在的下一编号探测(404 计数)
            for (int i = 0; i < 2; i++)
            {
                Assert.True(gate.TryReserve(at.AddSeconds(30 + i), out _));
                counted++;
            }
        }
        Assert.Equal(38, counted);
        Assert.False(gate.IsInCooldown(t0.AddMinutes(55)));
        Assert.True(counted <= 45);
        Assert.Equal(38, gate.CountInWindow(t0.AddMinutes(55)));
    }

    [Fact]
    public void Ad_and_tip_callers_use_conditional_api_and_never_mark_cooldown_on_budget_skip()
    {
        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        Assert.Contains("AlhPro.Core.ApiBudgetGate", ad);
        Assert.Contains("new(ApiHourlyRequestBudget, TimeSpan.FromHours(1), ApiRetryCooldown)", ad);
        Assert.Contains("ApiHourlyRequestBudget = 45", ad);
        string gateTry = Slice(ad, "internal static bool TryReserveApiCall(out DateTime reservedAtUtc)",
            "/// <summary>退回一次预约");
        Assert.Contains("_apiBudget.TryReserve(DateTime.UtcNow, out var at)", gateTry);
        Assert.DoesNotContain("MarkCooldown", gateTry);
        Assert.DoesNotContain("_apiBudget.MarkCooldown", gateTry);

        string fetchFile = Slice(ad, "private static async Task<string?> FetchFileRawAsync(string file, bool allowMirrors)",
            "/// <summary>解析单个广告文件");
        Assert.Contains("FetchViaApiConditionalAsync(\"ad\", file)", fetchFile);
        Assert.DoesNotContain("FetchViaApiAsync(\"ad\"", fetchFile);
        Assert.DoesNotContain("MarkApiCooldown()", fetchFile);
        Assert.Contains("ApiFetchStatus.NotFound", fetchFile);
        Assert.Contains("IsApiBudgetExhausted()", fetchFile);

        string tip = Read("ImgUpscalerUI", "TipFetcher.cs");
        Assert.Contains("AdFetcher.FetchViaApiConditionalAsync(\"hint\", file, cancellationToken)", tip);
        string tipFetch = Slice(tip, "private static async Task<string?> FetchFileRawAsync(",
            "/// <summary>解析单个提示文件");
        Assert.DoesNotContain("MarkApiCooldown()", tipFetch);
        Assert.Contains("ApiFetchStatus.NotFound", tipFetch);
        Assert.Contains("GetStringAsync(url, cancellationToken)", tipFetch);   // 镜像/raw 回退仍在
    }

    // ───────────── 4. 广告基线初始化 ─────────────

    [Fact]
    public void Ad_baseline_defaults_to_default_or_cached_count_and_blocks_short_partial_round()
    {
        // 行为:基线 2 时,残缺轮只有 1 张既不能渐进发布也不能收尾覆盖默认 2 张
        Assert.False(FeedRoundRules.CanPublishAdProgressive(incomingCount: 1, baselineCount: 2));
        Assert.False(FeedRoundRules.ShouldCommitAdRound(complete: false, incomingCount: 1, baselineCount: 2));
        Assert.False(FeedRoundRules.ShouldCommitAdRound(complete: false, incomingCount: 0, baselineCount: 2));
        // 完整轮张数不少于基线正常发布;完整轮张数变少(作者删卡)也允许收尾
        Assert.True(FeedRoundRules.CanPublishAdProgressive(incomingCount: 2, baselineCount: 2));
        Assert.True(FeedRoundRules.ShouldCommitAdRound(complete: true, incomingCount: 3, baselineCount: 2));
        Assert.True(FeedRoundRules.ShouldCommitAdRound(complete: true, incomingCount: 1, baselineCount: 2));
        // 残缺轮拿到不少于基线张数时保持既有 B2 渐进发布口径
        Assert.True(FeedRoundRules.CanPublishAdProgressive(incomingCount: 3, baselineCount: 2));
        Assert.True(FeedRoundRules.ShouldCommitAdRound(complete: false, incomingCount: 3, baselineCount: 3));

        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        Assert.Contains("private static int _adBaselineCount = Latest.Length;", ad);
        Assert.Contains("public static volatile AdInfo[] Latest = DefaultAds();", ad);
        string refresh = Slice(ad, "public static async Task RefreshAsync(Action? onUpdated = null, CancellationToken ct = default)",
            "private static readonly System.Collections.Generic.HashSet<string> _prefetched");
        Assert.Contains("FeedRoundRules.CanPublishAdProgressive(ads.Length, _adBaselineCount)", refresh);
        Assert.Contains("FeedRoundRules.ShouldCommitAdRound(complete, ads.Length, _adBaselineCount)", refresh);
        Assert.Contains("if (complete) SaveCachedAds(ads);", refresh);
        // 指纹/变更时间仍只在完整轮更新
        int completeIdx = refresh.IndexOf("if (complete)", StringComparison.Ordinal);
        int fpIdx = refresh.IndexOf("_lastAdsFingerprint = fp;", StringComparison.Ordinal);
        int changedIdx = refresh.IndexOf("_adsChangedAtUtc = DateTime.UtcNow;", StringComparison.Ordinal);
        Assert.True(completeIdx >= 0 && fpIdx > completeIdx && changedIdx > completeIdx);
    }

    // ───────────── 5. 无硬编完整指引进入界面可见信息 ─────────────

    [Fact]
    public void No_hw_encoder_short_hint_expands_to_full_guidance_for_ui_without_duplication()
    {
        string shortHint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.NoEncoderAvailable);
        Assert.True(shortHint.Length <= 40, $"短提示仍应 ≤40 字,实际 {shortHint.Length}");
        string full = CpuFallbackPolicy.DescribeNoHwEncoder();

        string shown = CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(shortHint);
        Assert.StartsWith(shortHint, shown);
        Assert.Contains(full, shown);
        Assert.Contains("无硬件编码器时允许 CPU 软编导出", shown);   // 含如何开启 CPU 软编
        Assert.Contains("【设置】", shown);
        Assert.Contains("GT 710", shown);
        // 已有完整指引不重复拼接
        Assert.Equal(shown, CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(shown));
        Assert.Equal(full, CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(full));
        // 其他错误/超时短提示不误拼 CPU 指引
        string timeoutHint = CpuFallbackPolicy.DescribeHwEncoderRecoveryHint(HwEncoderRecoveryOutcome.Inconclusive);
        Assert.Equal(timeoutHint, CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(timeoutHint));
        Assert.Equal("普通错误", CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay("普通错误"));
        Assert.Equal("", CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(null));
    }

    [Fact]
    public void Video_view_catch_paths_show_expanded_no_hw_encoder_guidance_in_log_reasons_and_status()
    {
        string vv = Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Contains("DescribeFailureForUi(Exception ex)", vv);
        Assert.Contains("AlhPro.Core.CpuFallbackPolicy.ExpandHwEncoderErrorForDisplay(ex.Message ?? \"\")", vv);
        string outer = Slice(vv, "AppLogger.Error($\"视频处理失败: {item.Name}\", ex);",
            "failCount++;");
        Assert.Contains("string uiMsg = DescribeFailureForUi(ex);", outer);
        Assert.Contains("pv.Done.TrySetException(UiFailureException(ex));", outer);
        Assert.Contains("return ctx.Done.Task.IsCompleted ? await ctx.Done.Task : null;", vv);
        Assert.Contains("PreviewDeckStatus(\"预览失败，\" + ex5.Message);", vv);
        Assert.Contains("Log(\"预览失败，\" + ex5.Message);", vv);
        Assert.Contains("s.StartsWith(\"预览失败\", StringComparison.Ordinal)", vv);
        Assert.Contains("Log($\"  ✗ 失败:{uiMsg}\");", outer);
        Assert.Contains("_failReasons.Add($\"{item.Name}: {uiMsg}\");", outer);
        Assert.Contains("VideoStatus.Text = \"失败:未找到可用的硬件编码器", outer);
        Assert.Contains("ExpandHwEncoderErrorForDisplay", vv);
        // VideoService 仍把完整说明写文件日志(旧契约保留)
        string vs = Read("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains("CpuFallbackPolicy.DescribeNoHwEncoder()", vs);
        Assert.Contains("throw new InvalidOperationException(recoveryHint);", vs);
    }

    // ───────────── 6. 设备名匹配/同型号多卡/空名旧名保护 ─────────────

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4060", "GeForce RTX 4060", true)]
    [InlineData("NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 4060", true)]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "NVIDIA GeForce RTX 4060", true)]   // 通用后缀噪声
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "RTX 4060", true)]
    [InlineData("AMD Radeon RX 7900 XTX", "Radeon RX 7900 XTX", true)]
    [InlineData("AMD Radeon(TM) Graphics", "Radeon Graphics", true)]
    [InlineData("Intel(R) UHD Graphics 630", "Intel UHD Graphics 630", true)]
    [InlineData("Intel(R) UHD Graphics 630", "UHD Graphics 630", true)]
    [InlineData("NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 4070", false)]
    [InlineData("NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 4060 Ti", false)]          // 不同 SKU 不许子串掩盖
    [InlineData("NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 40600", false)]
    [InlineData("Intel UHD Graphics 630", "Intel UHD Graphics 620", false)]
    [InlineData("NVIDIA GeForce RTX 4060", "", false)]
    [InlineData("", "NVIDIA GeForce RTX 4060", false)]
    [InlineData(null, null, false)]
    public void Gpu_name_matching_normalizes_before_comparing_without_loose_substring_false_positives(
        string? a, string? b, bool expected)
        => Assert.Equal(expected, GpuSelectionRules.NameMatches(a, b));

    [Fact]
    public void Gpu_name_matching_fixes_geforce_to_nvidia_and_strips_tm_r_markers()
    {
        // 旧实现先删 r → geforce 变 gefoce → geforce→nvidia 替换失效;现在 NVIDIA↔GeForce 写法必须等价
        Assert.True(GpuSelectionRules.NameMatches("GeForce RTX 4060", "NVIDIA RTX 4060"));
        Assert.True(GpuSelectionRules.NameMatches("NVIDIA GeForce RTX 4060", "NVIDIA RTX 4060"));
        Assert.True(GpuSelectionRules.NameMatches("GeForce RTX 4060", "NVIDIA GeForce RTX 4060"));
        // 删 r 还会把 Radeon/RTX/Pro 改坏,不能再靠子串兜底
        Assert.True(GpuSelectionRules.NameMatches("AMD Radeon RX 580", "Radeon RX 580"));
        Assert.False(GpuSelectionRules.NameMatches("AMD Radeon RX 580", "AMD Radeon RX 590"));
        Assert.False(GpuSelectionRules.NameMatches("NVIDIA RTX 3060", "NVIDIA TX 3060"));
    }

    [Fact]
    public void Gpu_reconcile_protects_custom_choice_on_dual_identical_cards_empty_or_stale_name()
    {
        var dual = new List<GpuDeviceEntry>
        {
            new(0, "NVIDIA GeForce RTX 4060"),
            new(1, "NVIDIA GeForce RTX 4060"),
        };
        // 双同型号卡:当前 id=1 仍有效 → 保持当前 id=1,绝不取首个命中 id=0
        var matchesDual = dual.Where(d => GpuSelectionRules.NameMatches(d.Name, "NVIDIA GeForce RTX 4060")).ToList();
        Assert.Equal(2, matchesDual.Count);
        var keep = GpuSelectionRules.ResolveTarget(1, dual, matchesDual, bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.KeepCurrent, keep.Action);
        Assert.Equal(1, keep.TargetId);

        // GpuName 为空且当前 id 有效 → 保留用户自定义选卡(不能回退最佳卡 0)
        var keepEmpty = GpuSelectionRules.ResolveTarget(1, dual, Array.Empty<GpuDeviceEntry>(), bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.KeepCurrent, keepEmpty.Action);
        Assert.Equal(1, keepEmpty.TargetId);

        // GpuName 是旧名/改名(无命中)且当前 id 有效 → 仍保留当前选卡
        var mixed = new List<GpuDeviceEntry>
        {
            new(0, "NVIDIA GeForce RTX 4060"),
            new(1, "Intel(R) UHD Graphics 630"),
        };
        var keepStale = GpuSelectionRules.ResolveTarget(1, mixed, Array.Empty<GpuDeviceEntry>(), bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.KeepCurrent, keepStale.Action);
        Assert.Equal(1, keepStale.TargetId);

        // 明确唯一匹配(编号变了)→ 按名字重定位到匹配设备
        var renumbered = new List<GpuDeviceEntry>
        {
            new(0, "Intel(R) UHD Graphics 630"),
            new(1, "NVIDIA GeForce RTX 4060"),
        };
        var matchesUnique = renumbered.Where(d => GpuSelectionRules.NameMatches(d.Name, "GeForce RTX 4060")).ToList();
        Assert.Single(matchesUnique);
        var moved = GpuSelectionRules.ResolveTarget(0, renumbered, matchesUnique, bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.UseDevice, moved.Action);
        Assert.Equal(1, moved.TargetId);

        // 当前编号确实消失(不在设备表)→ 需回退实测最佳卡;给出 best 后使用 best
        var plan = GpuSelectionRules.ResolveTarget(7, renumbered, Array.Empty<GpuDeviceEntry>(), bestWorkingId: -1);
        Assert.Equal(GpuResolveAction.NeedFallback, plan.Action);
        var fallback = GpuSelectionRules.ResolveTarget(7, renumbered, Array.Empty<GpuDeviceEntry>(), bestWorkingId: 1);
        Assert.Equal(GpuResolveAction.UseDevice, fallback.Action);
        Assert.Equal(1, fallback.TargetId);
    }

    [Fact]
    public void Gpu_auto_switch_syncs_real_name_then_manual_recheck_and_restart_keep_dgpu()
    {
        var devices = new List<GpuDeviceEntry>
        {
            new(0, "NVIDIA GeForce RTX 4060 Laptop GPU"),
            new(1, "Intel(R) UHD Graphics"),
        };
        // 初始为用户/默认选的核显编号+名称
        int settingsId = 1;
        string settingsName = "Intel(R) UHD Graphics";

        // 步骤1: 启动自检自动从核显切到实测可用独显 → 必须成对写入编号+真实设备名(不能只改编号留旧核显名)
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(0, devices, out var autoSel));
        Assert.Equal(0, autoSel.Id);
        Assert.Equal("NVIDIA GeForce RTX 4060 Laptop GPU", autoSel.Name);
        settingsId = autoSel.Id;
        settingsName = autoSel.Name;

        // 步骤2: 手动重新检测按名字重解析 → 匹配的是刚写入的独显名,绝不能被旧核显名拉回 iGPU
        var matches = devices.Where(d => GpuSelectionRules.NameMatches(d.Name, settingsName)).ToList();
        var recheck = GpuSelectionRules.ResolveTarget(settingsId, devices, matches, bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.UseDevice, recheck.Action);
        Assert.Equal(0, recheck.TargetId);
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(recheck.TargetId, devices, out var recheckSel));
        Assert.Equal("NVIDIA GeForce RTX 4060 Laptop GPU", recheckSel.Name);
        Assert.NotEqual("Intel(R) UHD Graphics", recheckSel.Name);

        // 步骤3: 模拟保存后重启,引擎编号换序(独显变 id=1、核显变 id=0) → 按保存名仍解析到独显
        var reordered = new List<GpuDeviceEntry>
        {
            new(0, "Intel(R) UHD Graphics"),
            new(1, "NVIDIA GeForce RTX 4060 Laptop GPU"),
        };
        var restartMatches = reordered.Where(d => GpuSelectionRules.NameMatches(d.Name, settingsName)).ToList();
        var restart = GpuSelectionRules.ResolveTarget(settingsId, reordered, restartMatches, bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.UseDevice, restart.Action);
        Assert.Equal(1, restart.TargetId);
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(restart.TargetId, reordered, out var restartSel));
        Assert.Equal("NVIDIA GeForce RTX 4060 Laptop GPU", restartSel.Name);

        // 步骤4: 卡移除(dGPU 不在表里,仅剩核显) → 回退实测最佳可用卡并同步其真实名
        var removed = new List<GpuDeviceEntry> { new(0, "Intel(R) UHD Graphics") };
        var removedMatches = removed.Where(d => GpuSelectionRules.NameMatches(d.Name, settingsName)).ToList();
        var gonePlan = GpuSelectionRules.ResolveTarget(restart.TargetId, removed, removedMatches, bestWorkingId: -1);
        Assert.Equal(GpuResolveAction.NeedFallback, gonePlan.Action);
        var fallbackPlan = GpuSelectionRules.ResolveTarget(restart.TargetId, removed, removedMatches, bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.UseDevice, fallbackPlan.Action);
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(fallbackPlan.TargetId, removed, out var fallbackSel));
        Assert.Equal(0, fallbackSel.Id);
        Assert.Equal("Intel(R) UHD Graphics", fallbackSel.Name);
    }

    [Fact]
    public void Gpu_selection_never_fabricates_name_when_unprobed_and_recovery_prefers_real_named_device()
    {
        // 未探测/空表: 无法解析真实设备名,不写编号也不编造名称
        Assert.False(GpuSelectionRules.TrySelectKnownDevice(0, Array.Empty<GpuDeviceEntry>(), out _));
        Assert.False(GpuSelectionRules.TryPickRecoverySelection("NVIDIA GeForce RTX 4060", Array.Empty<GpuDeviceEntry>(), 0, out _));
        Assert.Null(GpuSelectionRules.DeviceNameOf(0, null));
        // 编号不在表中/名称空白: 不按同索引猜名
        var withBlank = new List<GpuDeviceEntry> { new(0, "   "), new(1, "NVIDIA GeForce RTX 4060") };
        Assert.Null(GpuSelectionRules.DeviceNameOf(0, withBlank));
        Assert.False(GpuSelectionRules.TrySelectKnownDevice(0, withBlank, out _));
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(1, withBlank, out var real));
        Assert.Equal(1, real.Id);
        Assert.Equal("NVIDIA GeForce RTX 4060", real.Name);

        // Vulkan 临时降级后恢复: 保存名唯一匹配优先(找回用户原卡),否则优先 0 号/首个真实带名设备
        var devices = new List<GpuDeviceEntry>
        {
            new(0, "AMD Radeon(TM) Graphics"),
            new(1, "NVIDIA GeForce RTX 4060 Laptop GPU"),
        };
        Assert.True(GpuSelectionRules.TryPickRecoverySelection("GeForce RTX 4060", devices, 0, out var byName));
        Assert.Equal(1, byName.Id);
        Assert.Equal("NVIDIA GeForce RTX 4060 Laptop GPU", byName.Name);
        Assert.True(GpuSelectionRules.TryPickRecoverySelection("Unknown Old Card", devices, 0, out var byPreferred));
        Assert.Equal(0, byPreferred.Id);
        Assert.Equal("AMD Radeon(TM) Graphics", byPreferred.Name);
        // 双同型号卡同名无法唯一匹配时不按首个命中乱选编号:优先已指定编号/首个带名设备,并带出真实名称
        var dual = new List<GpuDeviceEntry> { new(2, "NVIDIA GeForce RTX 4060"), new(5, "NVIDIA GeForce RTX 4060") };
        Assert.True(GpuSelectionRules.TryPickRecoverySelection("NVIDIA GeForce RTX 4060", dual, 5, out var dualRecovered));
        Assert.Equal(5, dualRecovered.Id);
        Assert.Equal("NVIDIA GeForce RTX 4060", dualRecovered.Name);
    }

    [Fact]
    public void Gpu_reconcile_keeps_dual_same_model_and_stale_name_index_syncing_only_real_name()
    {
        // 同型号双卡 + 当前编号有效: ResolveTarget 不改用户选中的 id=1; 名称同步也使用 id=1 的真实名
        var dual = new List<GpuDeviceEntry> { new(0, "NVIDIA GeForce RTX 4060"), new(1, "NVIDIA GeForce RTX 4060") };
        var matches = dual.Where(d => GpuSelectionRules.NameMatches(d.Name, "NVIDIA GeForce RTX 4060")).ToList();
        var decision = GpuSelectionRules.ResolveTarget(1, dual, matches, bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.KeepCurrent, decision.Action);
        Assert.Equal(1, decision.TargetId);
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(1, dual, out var synced));
        Assert.Equal(1, synced.Id);
        Assert.Equal("NVIDIA GeForce RTX 4060", synced.Name);

        // 空名/旧名但当前编号有效: 保留编号、只把名称同步为当前编号真实设备名(不伪造)
        var mixed = new List<GpuDeviceEntry> { new(0, "NVIDIA GeForce RTX 4060"), new(1, "Intel(R) UHD Graphics 630") };
        var stale = GpuSelectionRules.ResolveTarget(1, mixed, Array.Empty<GpuDeviceEntry>(), bestWorkingId: 0);
        Assert.Equal(GpuResolveAction.KeepCurrent, stale.Action);
        Assert.Equal(1, stale.TargetId);
        Assert.True(GpuSelectionRules.TrySelectKnownDevice(stale.TargetId, mixed, out var fixedName));
        Assert.Equal(1, fixedName.Id);
        Assert.Equal("Intel(R) UHD Graphics 630", fixedName.Name);
    }

    [Fact]
    public void Main_page_gpu_reconcile_delegates_to_core_rules_and_keeps_wiring_contract()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        Assert.Contains("GpuSelectionRules.NameMatches(a, b)", mp);
        string helper = Slice(mp,
            "private static async Task<bool> ReconcileSelectedGpuAfterProbeAsync(string trigger)",
            "// ───────────────────────── 手动重新检测稳定宿主");
        Assert.Contains("GpuNameMatches(d.Name, savedName)", helper);
        Assert.Contains("GpuSelectionRules.ResolveTarget(AppSettings.GpuIndex, devices, matches, -1)", helper);
        Assert.Contains("EngineService.FindBestWorkingGpuAsync()", helper);
        Assert.Contains("AppSettings.GpuIndex = resolved;", helper);
        Assert.Contains("AppSettings.GpuName = nowName;", helper);
        Assert.Contains("AppSettings.Save();", helper);
        // 【回归修复】保留当前选择时也要把名称同步成真实枚举名(仅改名称不改编号),未探测不伪造
        Assert.Contains("GpuSelectionRules.TrySelectKnownDevice(AppSettings.GpuIndex, devices, out var kept)", helper);
        Assert.Contains("GpuSelectionRules.DeviceNameOf(resolved, devices) ?? \"\"", helper);
        // 不能用 FirstOrDefault 按名取第一个命中
        Assert.DoesNotContain("allDevs.Where(d => GpuNameMatches(d.Name, savedName))", helper);
        Assert.DoesNotContain(".FirstOrDefault()", helper);

        // 所有自动切换/纠正路径必须成对同步编号+真实设备名(不能只改 GpuIndex),未探测不伪造
        string knownHelper = Slice(mp,
            "private static bool TryResolveKnownGpu(int id, out AlhPro.Core.GpuSelection selection)",
            "private void AddReportLine");
        Assert.Contains("GpuSelectionRules.TrySelectKnownDevice(id, entries, out selection)", knownHelper);
        Assert.DoesNotContain("GpuInfo.GetEngineDeviceName", knownHelper);
        string selfSwitch = Slice(mp,
            "if (selfBest >= 0 && (!curValid || curIgpu) && AppSettings.GpuIndex != selfBest)",
            "CompleteSelfCheckStep(\"gpu\"");
        Assert.Contains("TryResolveKnownGpu(selfBest, out var autoSel)", selfSwitch);
        Assert.Contains("AppSettings.GpuIndex = autoSel.Id;", selfSwitch);
        Assert.Contains("AppSettings.GpuName = autoSel.Name;", selfSwitch);
        Assert.DoesNotContain("AppSettings.GpuIndex = selfBest;", selfSwitch);
        string mpNorm = mp.Replace("\r\n", "\n");
        string renumberSwitch = Slice(mpNorm,
            "else if (VulkanCheck.Devices.Count > 0 && AppSettings.GpuIndex >= 0\n                             && !VulkanCheck.Devices.Any(d => d.Id == AppSettings.GpuIndex))",
            "else if (VulkanCheck.Devices.Count > 0 && AppSettings.GpuIndex >= 0\n                             && VulkanCheck.Devices.Any(d => d.Id == AppSettings.GpuIndex)");
        Assert.Contains("TryResolveKnownGpu(best, out var autoSel)", renumberSwitch);
        Assert.Contains("AppSettings.GpuIndex = autoSel.Id;", renumberSwitch);
        Assert.Contains("AppSettings.GpuName = autoSel.Name;", renumberSwitch);
        string igpuSwitch = Slice(mp,
            "// 当前选中了核显(Intel/AMD 集成显卡,性能差且可能不适用部分引擎)",
            "if (autoMsg != null) AppLogger.Info");
        Assert.Contains("TryResolveKnownGpu(best, out var autoSel)", igpuSwitch);
        Assert.Contains("AppSettings.GpuIndex = autoSel.Id;", igpuSwitch);
        Assert.Contains("AppSettings.GpuName = autoSel.Name;", igpuSwitch);

        // VideoView Vulkan 恢复路径也必须编号+名称成对写入(保留 OnnxBackup 契约字面量)
        string vv = Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        string recovery = Slice(vv, "bool vulkanRecoveredNow = false;",
            "EnsureNcnnProbeDecisionAsync(probeEngine, gpuId, probePlan.Model, cts.Token, force: vulkanRecoveredNow)");
        Assert.Contains("GpuSelectionRules.TryPickRecoverySelection(", recovery);
        Assert.Contains("AppSettings.GpuIndex = 0;", recovery);
        Assert.Contains("AppSettings.GpuName = recoveredGpu.Name;", recovery);
        Assert.Contains("gpuId = recoveredGpu.Id;", recovery);
        Assert.DoesNotContain("AppSettings.GpuName = \"GPU 0\"", recovery);
    }

    // ───────────── 7. 最终导出走 CommitOwnedTempFile(目标绝不覆盖/误删,自有临时清理) ─────────────
    // 旧断言 Output_commit_plan_keeps_success_and_deletes_generated_final_on_failure(旧 PlanFinalMove 口径)
    // 与旧 Output_in_directory_check_handles_trailing_sep_case_and_sibling_prefix(旧 IsInDirectory 作为成功/归属证据)
    // 已按第二轮 OutputCommitRules.CommitOwnedTempFile / OutputCommitBehaviorTests 的新口径替换。

    [Fact]
    public void Output_commit_preserves_preexisting_target_and_cleans_owned_temp()
    {
        string root = Path.Combine(Path.GetTempPath(), "alhpro_commit_behavior_" + Guid.NewGuid().ToString("N"));
        string srcDir = Path.Combine(root, "src");
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);
        try
        {
            // ① 目标已存在(用户旧文件):绝不覆盖、绝不删除目标;只清本次独占临时源
            string src1 = Path.Combine(srcDir, "owned1.jpg");
            string dst1 = Path.Combine(outDir, "existing.jpg");
            File.WriteAllText(src1, "NEW-TEMP-OUTPUT");
            File.WriteAllText(dst1, "USER-OLD-FILE");
            var blocked = OutputCommitRules.CommitOwnedTempFile(src1, dst1);
            Assert.False(blocked.Success);
            Assert.Equal(OutputCommitOutcome.DestinationAlreadyExists, blocked.Outcome);
            Assert.True(blocked.DestinationExists);
            Assert.False(blocked.SourceExists);
            Assert.False(File.Exists(src1));                         // 本次临时源已清理
            Assert.True(File.Exists(dst1));
            Assert.Equal("USER-OLD-FILE", File.ReadAllText(dst1)); // 既有目标原样保留,不覆盖不误删
            Assert.Empty(Directory.EnumerateFiles(outDir, "*.alhstage*"));

            // ② 目标不存在:本次自有临时源提交为最终成品,源清理、无暂存残留
            string src2 = Path.Combine(srcDir, "owned2.jpg");
            string dst2 = Path.Combine(outDir, "fresh.jpg");
            File.WriteAllText(src2, "NEW-GOOD-OUTPUT");
            var committed = OutputCommitRules.CommitOwnedTempFile(src2, dst2);
            Assert.True(committed.Success);
            Assert.Equal(OutputCommitOutcome.Committed, committed.Outcome);
            Assert.True(committed.DestinationExists);
            Assert.False(committed.SourceExists);
            Assert.False(File.Exists(src2));
            Assert.Equal("NEW-GOOD-OUTPUT", File.ReadAllText(dst2));
            Assert.Empty(Directory.EnumerateFiles(outDir, "*.alhstage*"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Output_commit_cross_volume_stage_preserves_preexisting_target_and_leaves_no_stage()
    {
        string root = Path.Combine(Path.GetTempPath(), "alhpro_commit_cross_" + Guid.NewGuid().ToString("N"));
        string srcDir = Path.Combine(root, "src");
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);
        try
        {
            // 强制走跨卷暂存+校验+无覆盖发布分支(注入 SameVolume=false;真实跨卷判定见 OutputCommitBehaviorTests)
            var ops = new OutputCommitOps { SameVolume = (_, _) => false };

            string src1 = Path.Combine(srcDir, "owned1.jpg");
            string dst1 = Path.Combine(outDir, "existing.jpg");
            File.WriteAllText(src1, "NEW-CROSS-TEMP");
            File.WriteAllText(dst1, "USER-OLD-CROSS");
            var blocked = OutputCommitRules.CommitOwnedTempFile(src1, dst1, ct: default, log: null, ops: ops);
            Assert.False(blocked.Success);
            Assert.Equal(OutputCommitOutcome.DestinationAlreadyExists, blocked.Outcome);
            Assert.True(blocked.DestinationExists);
            Assert.False(blocked.SourceExists);
            Assert.False(blocked.StageExists);
            Assert.False(File.Exists(src1));
            Assert.True(File.Exists(dst1));
            Assert.Equal("USER-OLD-CROSS", File.ReadAllText(dst1));
            Assert.Empty(Directory.EnumerateFiles(outDir, "*.alhstage*"));

            string src2 = Path.Combine(srcDir, "owned2.jpg");
            string dst2 = Path.Combine(outDir, "fresh.jpg");
            File.WriteAllText(src2, "NEW-CROSS-GOOD");
            var committed = OutputCommitRules.CommitOwnedTempFile(src2, dst2, ct: default, log: null, ops: ops);
            Assert.True(committed.Success);
            Assert.Equal(OutputCommitOutcome.Committed, committed.Outcome);
            Assert.True(committed.DestinationExists);
            Assert.False(committed.SourceExists);
            Assert.False(committed.StageExists);
            Assert.False(File.Exists(src2));
            Assert.Equal("NEW-CROSS-GOOD", File.ReadAllText(dst2));
            Assert.Empty(Directory.EnumerateFiles(outDir, "*.alhstage*"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Upscale_view_uses_CommitOwnedTempFile_and_never_deletes_existing_target()
    {
        string uv = Read("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        // 旧 PlanFinalMove 已从 Core 移除;生产改走新统一提交入口
        string rules = Read("AlhPro.Core", "OutputCommitRules.cs");
        Assert.DoesNotContain("PlanFinalMove", rules);
        Assert.Contains("CommitOwnedTempFile", rules);
        // 不再依赖旧 PlanFinalMove / IsInDirectory / File.Delete(finalOut) / 覆盖式 File.Move
        Assert.DoesNotContain("OutputCommitRules.PlanFinalMove", uv);
        Assert.DoesNotContain("OutputCommitRules.IsInDirectory", uv);
        Assert.DoesNotContain("finalPlan", uv);
        Assert.DoesNotContain("File.Delete(finalOut)", uv);
        Assert.DoesNotContain("File.Move(outPath, finalOut", uv);

        string block = Slice(uv,
            "var commitLogs = new System.Collections.Generic.List<string>();",
            "item.Info = await Task.Run");
        Assert.Contains("AlhPro.Core.OutputCommitRules.CommitOwnedTempFile(", block);
        Assert.Contains("outPath, finalOut, ct", block);              // 调用新统一提交入口
        Assert.Contains("await Task.Run(", block);                  // 文件提交不阻塞 UI 线程
        Assert.Contains("commitLogs", block);                       // 提交日志回传界面日志区
        Assert.Contains("if (!commit.Success)", block);
        Assert.Contains("commit.Outcome == AlhPro.Core.OutputCommitOutcome.Canceled", block);
        Assert.Contains("throw new OperationCanceledException(ct);", block);
        Assert.Contains("commit.DescribeState()", block);
        Assert.Contains("item.StatusText =", block);
        Assert.Contains("failCount++;", block);
        Assert.Contains("continue;", block);
        Assert.DoesNotContain("File.Delete(finalOut)", block);

        // 只有 commit.Success 才推进 outPath=finalOut 并按成功计入 outputFiles 与 okCount
        int failCheck = block.IndexOf("if (!commit.Success)", StringComparison.Ordinal);
        int advance = block.IndexOf("outPath = finalOut;", StringComparison.Ordinal);
        Assert.True(failCheck >= 0 && advance > failCheck, "失败分支必须在推进最终成品前拦截");
        string tail = Slice(uv, "outPath = finalOut;", "OnUiThread(() => { TaskProgress.Value = 100;");
        Assert.Contains("outputFiles.Add(outPath);", tail);
        Assert.Contains("okCount++;", tail);
        Assert.Contains("outputFiles.Add(outPath);   // 记录成功输出", tail);
    }

    // ───────────── 8. README 核显/无独显补帧说明 ─────────────

    [Fact]
    public void Readme_matches_actual_ncnn_vulkan_main_and_onnx_directml_fallback_capabilities()
    {
        string readme = Read("README.md");
        Assert.DoesNotContain("| 核显 / 无独显 | CPU | CPU | CPU | CPU | CPU |", readme);
        Assert.DoesNotContain("| 核显 / 无独显 | CPU | CPU | 不支持（明确失败） | CPU | CPU |", readme);
        string igpuRow = readme.Split('\n').Select(l => l.TrimEnd('\r')).First(l => l.StartsWith("| 核显 / 无独显 |", StringComparison.Ordinal));
        Assert.DoesNotContain("不支持", igpuRow);
        Assert.Contains("视显卡/驱动支持", igpuRow);
        Assert.Contains("ncnn-Vulkan", readme);
        Assert.Contains("ONNX DirectML 回退", readme);
        Assert.Contains("不会静默改用 CPU 补帧", readme);
        // 不得把"无独显/无 DirectML"写成必失败;实际是 ncnn-Vulkan 主路 + ONNX DirectML 回退,两者都不可用才明确失败
        string uiReadme = Read("ImgUpscalerUI", "README.md");
        Assert.Contains("ncnn-Vulkan", uiReadme);
        Assert.Contains("ONNX DirectML 回退", uiReadme);
        Assert.Contains("不会静默改用 CPU 补帧", uiReadme);
        Assert.DoesNotContain("视频补帧需要可用的 DirectML 显卡", uiReadme);
        // 与代码一致:补帧两条路都不可用时明确抛异常,不静默落 CPU
        string vs = Read("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains("按「补帧不落 CPU」策略中止本段", vs);
        Assert.Contains("补帧失败:没有可用的显卡加速", vs);
        Assert.Contains("RifeOnnxService.Available()", vs);
    }
}
