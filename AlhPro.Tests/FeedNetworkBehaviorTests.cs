using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 网络拉取回归(行为级):用可控时钟 + 假 HTTP 传输驱动实际 Core 生产编排
/// (<see cref="FeedFileFetcher"/>/<see cref="FeedNumberedFetcher"/>/<see cref="FeedHostHealth"/>/
/// <see cref="ApiBudgetGate"/>)，覆盖:
///   · API+首个镜像各超时 7s、备用源 1s/条时,15 条提示在 60s 内完整拉完(旧 20s 上限会截断);
///   · 单 CDN 404 + 其他源超时/5xx/预算跳过/冷却 → 未知失败,不冒充缺失;
///   · API 明确 404 的正常下架路径仍确证缺失并可完整收尾;
///   · 健康源优先/失败 host 冷却/时钟推进后完整恢复;
///   · 广告多轮:无用的 20s 首轮空等不再发生;API 可用时仍会等待重试恢复;
///   · 展示基线 2→5 后下一轮残缺 2 张不退回;完整轮正常下架可缩容;
///   · 共享 API 预算耗尽干净跳过不触发失败冷却;304/取消退预约;轮询互斥闸门。
/// </summary>
public class FeedNetworkBehaviorTests
{
    private sealed class FakeClock
    {
        public DateTime UtcNow { get; private set; } = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        public Func<DateTime> Func => () => UtcNow;
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    /// <summary>假 HTTP 传输:每次请求可按脚本推进假时钟并返回状态/延迟/取消,不产生真实网络等待。</summary>
    private sealed class FakeHttp
    {
        private readonly FakeClock _clock;

        public FakeHttp(FakeClock clock) => _clock = clock;

        public Func<string, (TimeSpan Delay, FeedApiOutcome Outcome)> ApiHandler { get; set; }
            = _ => (TimeSpan.Zero, FeedApiOutcome.NotFound);

        public Func<string, TimeSpan, (TimeSpan Delay, FeedHttpReply Reply)> MirrorHandler { get; set; }
            = (_, _) => (TimeSpan.Zero, FeedHttpReply.NetworkError);

        public int ApiCalls { get; private set; }
        public List<string> MirrorCalls { get; } = new();

        public async Task<FeedApiOutcome> FetchApiAsync(string file, CancellationToken cancellationToken)
        {
            ApiCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            var step = ApiHandler(file);
            if (step.Delay > TimeSpan.Zero) _clock.Advance(step.Delay);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return step.Outcome;
        }

        public async Task<FeedHttpReply> FetchMirrorAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
        {
            MirrorCalls.Add(AdMirror.HostOf(url));
            cancellationToken.ThrowIfCancellationRequested();
            var step = MirrorHandler(url, timeout);
            if (step.Delay > TimeSpan.Zero) _clock.Advance(step.Delay);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return step.Reply;
        }
    }

    private sealed class Harness
    {
        public readonly FakeClock Clock = new();
        public readonly FakeHttp Http;
        public readonly FeedHostHealth Health;
        public readonly FeedFileFetcher FileFetcher;
        public readonly FeedNumberedFetcher Numbered;
        public readonly List<TimeSpan> Delays = new();

        public Harness(TimeSpan? healthCooldown = null, TimeSpan? perRequestTimeout = null, string? preferredHost = null)
        {
            Http = new FakeHttp(Clock);
            Health = new FeedHostHealth(Clock.Func, healthCooldown ?? TimeSpan.FromMinutes(10), preferredHost);
            FileFetcher = new FeedFileFetcher(Health, Clock.Func, perRequestTimeout ?? TimeSpan.FromSeconds(7));
            Numbered = new FeedNumberedFetcher(FileFetcher, Clock.Func, (span, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Delays.Add(span);
                Clock.Advance(span);
                return Task.CompletedTask;
            });
        }
    }

    private static string TipJson(int index) => $"{{\"text\":\"tip-{index}\"}}";
    private static string AdJson(int index) => $"{{\"title\":\"ad-{index}\",\"text\":\"body-{index}\"}}";

    private static string JsdelivrHintUrl(int index)
        => $"https://cdn.jsdelivr.net/gh/AlLHHH/ALH-Pro@main/hint/hint{index}.json";
    private static string GhProxyHintUrl(int index)
        => $"https://gh-proxy.com/https://raw.githubusercontent.com/AlLHHH/ALH-Pro/main/hint/hint{index}.json";
    private static string JsdelivrAdUrl(int index)
        => $"https://cdn.jsdelivr.net/gh/AlLHHH/ALH-Pro@main/ad/ad{index}.json";
    private static string GhProxyAdUrl(int index)
        => $"https://gh-proxy.com/https://raw.githubusercontent.com/AlLHHH/ALH-Pro/main/ad/ad{index}.json";

    private static int IndexOf(string url)
    {
        int slash = url.LastIndexOf('/');
        int dot = url.LastIndexOf(".json", StringComparison.OrdinalIgnoreCase);
        string digits = new string(url.Substring(slash + 1, dot - slash - 1).Where(char.IsDigit).ToArray());
        return int.Parse(digits, CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<string> HintMirrors(int index)
        => new[] { JsdelivrHintUrl(index), GhProxyHintUrl(index) };

    private static IReadOnlyList<string> AdMirrors(int index)
        => new[] { JsdelivrAdUrl(index), GhProxyAdUrl(index) };

    private static Task<FeedApiOutcome> HintApi(FakeHttp http, int index, CancellationToken ct)
        => http.FetchApiAsync($"hint{index}.json", ct);

    private static string NewCacheRoot()
        => Path.Combine(Path.GetTempPath(), "alhpro-feed-tests", Guid.NewGuid().ToString("N"));

    private static void DeleteCacheRoot(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
    }

    private static AdInfo[] OldAds(int count)
        => Enumerable.Range(1, count)
            .Select(i => new AdInfo { Title = $"ad-{i}", Text = $"body-{i}" })
            .ToArray();

    private static AdInfo[] ParseAcceptedAds(IReadOnlyDictionary<int, string> contents)
        => contents.OrderBy(kv => kv.Key)
            .Select(kv => AdCache.ParseAd(kv.Value) ?? throw new InvalidOperationException($"ad{kv.Key} 解析失败"))
            .ToArray();

    private sealed class ScriptedHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public ScriptedHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request, cancellationToken);
    }

    [Fact]
    public async Task Slow_network_api_and_first_mirror_timeout_still_loads_all_15_tips_within_60s()
    {
        var h = new Harness();
        var started = h.Clock.UtcNow;
        h.Http.ApiHandler = _ => (TimeSpan.FromSeconds(7), FeedApiOutcome.Failed);
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            string host = AdMirror.HostOf(url);
            if (host == "cdn.jsdelivr.net")
                return index == 1
                    ? (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout)
                    : throw new InvalidOperationException("不健康镜像应被同轮跳过,不能每条都再等 7 秒");
            if (host == "gh-proxy.com")
                return index <= 15
                    ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)))
                    : (TimeSpan.FromSeconds(1), FeedHttpReply.NotFound);
            return (TimeSpan.Zero, FeedHttpReply.NetworkError);
        };

        var result = await h.Numbered.FetchTipsAsync(
            maxFiles: 20,
            roundTimeout: TimeSpan.FromSeconds(60),
            mirrorUrlsFor: HintMirrors,
            apiFetchFor: (i, ct) => HintApi(h.Http, i, ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            cancellationToken: CancellationToken.None,
            realPublishedBaseline: 15);

        Assert.True(result.Complete);
        Assert.False(result.TimedOutOrCancelled);
        Assert.False(result.SawUnknownFailure);
        Assert.False(result.ConfirmedMissing);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, result.MissingEvidence);
        Assert.Equal(15, result.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.Equal(1, h.Http.ApiCalls);
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "cdn.jsdelivr.net"));
        Assert.Equal(16, h.Http.MirrorCalls.Count(host => host == "gh-proxy.com"));
        // 首条 7+7+1=15s,后 14 条各 1s,最后 404 边界 1s → 30s;旧 20s 总上限会在第 5 条附近被截断。
        Assert.Equal(TimeSpan.FromSeconds(30), h.Clock.UtcNow - started);
        Assert.True(h.Clock.UtcNow - started <= TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Old_20s_round_cap_would_cut_the_same_15_tip_slow_path_short()
    {
        var h = new Harness();
        h.Http.ApiHandler = _ => (TimeSpan.FromSeconds(7), FeedApiOutcome.Failed);
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            if (AdMirror.HostOf(url) == "cdn.jsdelivr.net")
                return index == 1 ? (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout) : throw new InvalidOperationException();
            return index <= 15
                ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)))
                : (TimeSpan.FromSeconds(1), FeedHttpReply.NotFound);
        };

        var result = await h.Numbered.FetchTipsAsync(
            20, TimeSpan.FromSeconds(20), HintMirrors,
            (i, ct) => HintApi(h.Http, i, ct), h.Http.FetchMirrorAsync, CancellationToken.None);

        Assert.False(result.Complete);
        Assert.True(result.TimedOutOrCancelled);
        Assert.True(result.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content) < 15);
    }

    [Fact]
    public async Task Single_cdn_404_with_timeout_5xx_budget_or_cooldown_is_unconfirmed_conflict_never_confirmed_missing()
    {
        // ① 单 CDN 404 + 其他镜像超时/5xx + API 预算跳过/冷却 → 只保留未确认冲突边界候选(无损补全用),绝不确证缺失。
        var h = new Harness();
        var state = new FeedRoundState();
        h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h.Http.MirrorHandler = (url, _) =>
        {
            string host = AdMirror.HostOf(url);
            if (host == "cdn.jsdelivr.net") return (TimeSpan.Zero, FeedHttpReply.NotFound);
            if (host == "gh-proxy.com") return (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout);
            return (TimeSpan.Zero, FeedHttpReply.HttpError);
        };

        var mixed = await h.FileFetcher.FetchAsync(
            HintMirrors(1).Concat(new[] { "https://ghproxy.net/ad1.json" }).ToArray(),
            allowMirrors: true,
            state,
            ct => Task.FromResult(FeedApiOutcome.Skipped),
            h.Http.FetchMirrorAsync,
            deadlineExpired: null,
            CancellationToken.None);
        Assert.Equal(FeedFileOutcomeKind.UnconfirmedMissing, mixed.Kind);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, mixed.MissingEvidence);
        Assert.NotEqual(FeedFileOutcomeKind.ConfirmedMissing, mixed.Kind);
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(mixed.MissingEvidence, 2, 5));
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(mixed.MissingEvidence, 5, 5));

        // ② API 预算不足/冷却(本轮尝试返回 Skipped)且两个独立镜像一致 404、无镜像失败冲突:
        //    属于"独立多源一致"可确证缩减;但若 API 本轮真实失败(Failed/超时)则仍有失败冲突,不能升级为确证。
        var h2 = new Harness();
        h2.Http.MirrorHandler = (_, _) => (TimeSpan.Zero, FeedHttpReply.NotFound);
        var multiWithApiSkipped = await h2.FileFetcher.FetchAsync(
            HintMirrors(1),
            allowMirrors: true,
            new FeedRoundState(),
            ct => Task.FromResult(FeedApiOutcome.Skipped),
            h2.Http.FetchMirrorAsync,
            deadlineExpired: null,
            CancellationToken.None);
        Assert.Equal(FeedFileOutcomeKind.ConfirmedMissing, multiWithApiSkipped.Kind);
        Assert.Equal(FeedMissingEvidence.MultiSourceConsensus, multiWithApiSkipped.MissingEvidence);
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(multiWithApiSkipped.MissingEvidence, 2, 5));

        var h2b = new Harness();
        h2b.Http.MirrorHandler = (_, _) => (TimeSpan.Zero, FeedHttpReply.NotFound);
        var apiFailedConflict = await h2b.FileFetcher.FetchAsync(
            HintMirrors(1),
            allowMirrors: true,
            new FeedRoundState(),
            ct => Task.FromResult(FeedApiOutcome.Failed),
            h2b.Http.FetchMirrorAsync,
            deadlineExpired: null,
            CancellationToken.None);
        Assert.Equal(FeedFileOutcomeKind.UnconfirmedMissing, apiFailedConflict.Kind);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, apiFailedConflict.MissingEvidence);
        Assert.NotEqual(FeedMissingEvidence.MultiSourceConsensus, apiFailedConflict.MissingEvidence);
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(apiFailedConflict.MissingEvidence, 2, 5));

        // ③ API 真实失败(超时/5xx) + 一个 CDN 404 + 另一个 5xx:同样只留冲突边界候选,
        //    本轮没有可发布内容,不完整提交。
        var h3 = new Harness();
        h3.Http.ApiHandler = _ => (TimeSpan.FromSeconds(7), FeedApiOutcome.Failed);
        h3.Http.MirrorHandler = (url, _) => AdMirror.HostOf(url) == "cdn.jsdelivr.net"
            ? (TimeSpan.Zero, FeedHttpReply.NotFound)
            : (TimeSpan.Zero, FeedHttpReply.HttpError);
        var round = await h3.Numbered.FetchTipsAsync(
            2, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => HintApi(h3.Http, i, ct), h3.Http.FetchMirrorAsync, CancellationToken.None);
        Assert.False(round.Complete);
        Assert.True(round.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, round.MissingEvidence);
        Assert.Equal(0, round.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(round.Complete, 1));
    }

    [Fact]
    public async Task Api_confirmed_404_normal_removal_still_completes_tips_and_ads()
    {
        var h = new Harness();
        h.Http.ApiHandler = file =>
        {
            int index = IndexOf(file);
            return index <= 2
                ? (TimeSpan.Zero, FeedApiOutcome.Content(TipJson(index)))
                : (TimeSpan.Zero, FeedApiOutcome.NotFound);
        };

        var tips = await h.Numbered.FetchTipsAsync(
            20, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => HintApi(h.Http, i, ct), h.Http.FetchMirrorAsync, CancellationToken.None);
        Assert.True(tips.Complete);
        Assert.True(tips.ConfirmedMissing);
        Assert.Equal(2, tips.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.Empty(h.Http.MirrorCalls);

        var hAd = new Harness();
        hAd.Http.ApiHandler = file =>
        {
            int index = IndexOf(file);
            return index <= 5
                ? (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(index)))
                : (TimeSpan.Zero, FeedApiOutcome.NotFound);
        };
        var ads = await hAd.Numbered.FetchAdsAsync(
            maxFiles: 20, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => hAd.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: hAd.Http.FetchMirrorAsync,
            canRetryApi: () => true,
            tryAccept: (_, _) => true);
        Assert.True(ads.Complete);
        Assert.Equal(5, ads.Contents.Count);
        Assert.Equal(6, ads.FirstMissingIndex);
        Assert.Equal(1, ads.RoundsRun);
        Assert.Empty(hAd.Delays);
    }

    [Fact]
    public async Task Health_and_api_cooldown_recover_after_clock_advance_and_complete_next_round()
    {
        var h = new Harness();
        DateTime apiCooldownUntil = DateTime.MinValue;
        bool recovered = false;

        h.Http.ApiHandler = _ =>
        {
            if (h.Clock.UtcNow < apiCooldownUntil) return (TimeSpan.Zero, FeedApiOutcome.Skipped);
            if (recovered) return (TimeSpan.Zero, FeedApiOutcome.Skipped);
            apiCooldownUntil = h.Clock.UtcNow.AddSeconds(7).AddMinutes(10);
            return (TimeSpan.FromSeconds(7), FeedApiOutcome.Failed);
        };
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            if (!recovered) return (TimeSpan.FromSeconds(2), FeedHttpReply.Timeout);
            return index <= 2
                ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)))
                : (TimeSpan.FromSeconds(1), FeedHttpReply.NotFound);
        };

        var failed = await h.Numbered.FetchTipsAsync(
            20, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => HintApi(h.Http, i, ct), h.Http.FetchMirrorAsync, CancellationToken.None);
        Assert.False(failed.Complete);
        Assert.Equal(2, h.Http.MirrorCalls.Count);   // API 7s + 两个镜像各 2s
        Assert.True(h.Health.PreferredHost.Length == 0);

        int callsAfterFirst = h.Http.MirrorCalls.Count;
        var stillDown = await h.Numbered.FetchTipsAsync(
            20, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => HintApi(h.Http, i, ct), h.Http.FetchMirrorAsync, CancellationToken.None);
        Assert.False(stillDown.Complete);
        Assert.Equal(callsAfterFirst, h.Http.MirrorCalls.Count);   // 冷却期镜像源被跳过,零请求

        // 时钟推进到 API 冷却与镜像 host 冷却(10 分钟)之后 → 恢复,镜像优先健康源并完整收尾。
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        recovered = true;
        var ok = await h.Numbered.FetchTipsAsync(
            20, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => HintApi(h.Http, i, ct), h.Http.FetchMirrorAsync, CancellationToken.None);
        Assert.True(ok.Complete);
        Assert.Equal(2, ok.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.True(h.Http.MirrorCalls.Count > callsAfterFirst);
        Assert.Equal("cdn.jsdelivr.net", h.Health.PreferredHost);
    }

    [Fact]
    public async Task Ads_confirmed_deletion_allows_shrink_but_partial_2_cannot_shrink_baseline_5()
    {
        var h = new Harness();
        int baseline = 2;
        int displayed = 2;
        var shownHistory = new List<int>();
        var acceptedOrder = new List<int>();

        h.Http.ApiHandler = file =>
        {
            int index = IndexOf(file);
            return index <= 5
                ? (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(index)))
                : (TimeSpan.Zero, FeedApiOutcome.NotFound);
        };
        var full = await h.Numbered.FetchAdsAsync(
            maxFiles: 6, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => true,
            tryAccept: (i, _) =>
            {
                acceptedOrder.Add(i);
                int count = acceptedOrder.Count;
                if (FeedRoundRules.CanPublishAdProgressive(count, baseline))
                {
                    baseline = count;
                    displayed = count;
                    shownHistory.Add(count);
                }
                return true;
            });
        Assert.True(full.Complete);
        Assert.Equal(5, full.Contents.Count);
        Assert.True(FeedRoundRules.ShouldCommitAdRound(full.Complete, full.Contents.Count, baseline));
        baseline = full.Contents.Count;
        displayed = full.Contents.Count;
        Assert.Equal(5, baseline);
        Assert.Equal(new[] { 2, 3, 4, 5 }, shownHistory);

        // 下一轮残缺:只拿到 2 张 + 第 3 张混合失败(CDN 404 + 其余超时/5xx/预算跳过)→ 不完整,
        // 基线仍是 5,2 张既不渐进发布也不收尾覆盖,绝不退回 2。
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        h.Http.ApiHandler = file =>
        {
            int index = IndexOf(file);
            if (index <= 2) return (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(index)));
            if (index == 3) return (TimeSpan.Zero, FeedApiOutcome.Failed);
            return (TimeSpan.Zero, FeedApiOutcome.Skipped);
        };
        h.Http.MirrorHandler = (url, _) => AdMirror.HostOf(url) == "cdn.jsdelivr.net"
            ? (TimeSpan.Zero, FeedHttpReply.NotFound)
            : (TimeSpan.FromSeconds(1), FeedHttpReply.Timeout);

        int partialAccepted = 0;
        var partial = await h.Numbered.FetchAdsAsync(
            maxFiles: 6, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, _) =>
            {
                int count = ++partialAccepted;
                if (FeedRoundRules.CanPublishAdProgressive(count, baseline))
                {
                    baseline = count;
                    displayed = count;
                    shownHistory.Add(count);
                }
                return true;
            },
            realPublishedBaseline: 5);
        Assert.False(partial.Complete);
        Assert.True(partial.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, partial.MissingEvidence);
        Assert.Equal(7, partial.FirstMissingIndex);   // 冲突未确认边界不足以缩减,不设 firstMissing

        Assert.False(FeedRoundRules.ShouldCommitAdRound(partial.Complete, 2, baseline));
        Assert.False(FeedRoundRules.CanPublishAdProgressive(2, baseline));
        Assert.Equal(5, baseline);
        Assert.Equal(5, displayed);
        Assert.Equal(new[] { 2, 3, 4, 5 }, shownHistory);
        // 真正的完整下架(API 404):完整轮仍允许缩短并重置基线。
        Assert.True(FeedRoundRules.ShouldCommitAdRound(complete: true, incomingCount: 2, baselineCount: 5));
    }

    [Fact]
    public async Task Ads_no_useless_20s_wait_when_api_cooldown_or_budget_unavailable()
    {
        var h = new Harness();
        var gate = new ApiBudgetGate(45, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        var started = h.Clock.UtcNow;
        h.Http.ApiHandler = file =>
        {
            if (!gate.TryReserve(h.Clock.UtcNow, out _)) return (TimeSpan.Zero, FeedApiOutcome.Skipped);
            if (file == "ad1.json")
            {
                h.Clock.Advance(TimeSpan.FromSeconds(7));
                gate.MarkCooldown(h.Clock.UtcNow);
                return (TimeSpan.Zero, FeedApiOutcome.Failed);
            }
            return (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(1)));
        };
        h.Http.MirrorHandler = (_, _) => (TimeSpan.FromSeconds(2), FeedHttpReply.Timeout);

        var result = await h.Numbered.FetchAdsAsync(
            maxFiles: 2, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => !gate.IsInCooldown(h.Clock.UtcNow) && !gate.IsBudgetExhausted(h.Clock.UtcNow),
            tryAccept: (_, _) => true,
            cancellationToken: CancellationToken.None);

        Assert.False(result.Complete);
        Assert.Equal(1, result.RoundsRun);
        Assert.Empty(h.Delays);   // 关键:API 冷却后第二轮无通道,不再空等 20 秒
        Assert.Equal(TimeSpan.FromSeconds(11), h.Clock.UtcNow - started);   // 7s API + 2×2s 镜像,无 +20s
        Assert.True(gate.IsInCooldown(h.Clock.UtcNow));
    }

    [Fact]
    public async Task Ads_still_waits_and_recovers_with_next_round_when_api_channel_is_available()
    {
        var h = new Harness();
        int ad1ValidAttempts = 0;
        h.Http.ApiHandler = file =>
        {
            if (file == "ad1.json")
            {
                ad1ValidAttempts++;
                return (TimeSpan.Zero, FeedApiOutcome.Content(ad1ValidAttempts == 1 ? "not-json" : AdJson(1)));
            }
            return (TimeSpan.Zero, FeedApiOutcome.NotFound);
        };

        var result = await h.Numbered.FetchAdsAsync(
            maxFiles: 2, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => true,
            tryAccept: (i, body) => body == AdJson(i));

        Assert.True(result.Complete);
        Assert.Equal(2, result.RoundsRun);
        Assert.Equal(new[] { TimeSpan.FromSeconds(20) }, h.Delays);
        Assert.Equal(TimeSpan.FromSeconds(20), h.Clock.UtcNow - new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Api_304_and_cancellation_refund_budget_and_budget_skip_is_not_failure_cooldown()
    {
        var h = new Harness();
        var gate = new ApiBudgetGate(2, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        var apiCalls = new List<string>();
        var bodies = new Dictionary<string, FeedApiOutcome>
        {
            ["hint1.json"] = FeedApiOutcome.NotModified(TipJson(1)),
            ["hint2.json"] = FeedApiOutcome.Content(TipJson(2)),
            ["hint3.json"] = FeedApiOutcome.NotFound,
        };

        async Task<FeedApiOutcome> ScriptedApi(string file, CancellationToken ct)
        {
            apiCalls.Add(file);
            if (!gate.TryReserve(h.Clock.UtcNow, out var reserved)) return FeedApiOutcome.Skipped;
            if (file == "hint1.json")
            {
                gate.Refund(reserved);   // 304 NotModified 不计 GitHub 配额
                return bodies[file];
            }
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return bodies[file];
        }

        var round = await h.Numbered.FetchTipsAsync(
            3, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => ScriptedApi($"hint{i}.json", ct),
            h.Http.FetchMirrorAsync,
            CancellationToken.None);
        Assert.True(round.Complete);
        Assert.Equal(2, round.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.Equal(3, apiCalls.Count);
        Assert.Equal(2, gate.CountInWindow(h.Clock.UtcNow));   // hint2 Content + hint3 NotFound 计数;304 已退
        Assert.False(gate.IsInCooldown(h.Clock.UtcNow));

        // 预算已满:API 干净 Skipped(无网络/无失败冷却),镜像健康备用源仍可完整拉完。
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            return index <= 2
                ? (TimeSpan.Zero, FeedHttpReply.Ok(TipJson(index)))
                : (TimeSpan.Zero, FeedHttpReply.NotFound);
        };
        int apiCallsBefore = apiCalls.Count;
        var skipped = await h.Numbered.FetchTipsAsync(
            2, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => ScriptedApi($"hint{i}.json", ct),
            h.Http.FetchMirrorAsync,
            CancellationToken.None);
        Assert.True(skipped.Complete);
        Assert.Equal(2, skipped.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.Contains("hint1.json", apiCalls);   // API 入口被调用但预算满立即 Skipped
        Assert.True(apiCalls.Count > apiCallsBefore);
        Assert.Equal(2, gate.CountInWindow(h.Clock.UtcNow));   // 没有多占额度
        Assert.False(gate.IsInCooldown(h.Clock.UtcNow));       // 关键:预算跳过绝不写失败冷却

        // 取消:在途预约退回预算,整轮标记不完整。
        var h2 = new Harness();
        var gate2 = new ApiBudgetGate(45, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));
        using var cts = new CancellationTokenSource();
        async Task<FeedApiOutcome> CancellingApi(int i, CancellationToken ct)
        {
            if (!gate2.TryReserve(h2.Clock.UtcNow, out var reserved)) return FeedApiOutcome.Skipped;
            try
            {
                cts.Cancel();
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                return FeedApiOutcome.Content(TipJson(i));
            }
            catch (OperationCanceledException)
            {
                gate2.Refund(reserved);
                throw;
            }
        }
        var cancelled = await h2.Numbered.FetchTipsAsync(
            3, TimeSpan.FromSeconds(60), HintMirrors,
            CancellingApi, h2.Http.FetchMirrorAsync, cts.Token);
        Assert.True(cancelled.TimedOutOrCancelled);
        Assert.False(cancelled.Complete);
        Assert.Equal(0, gate2.CountInWindow(h2.Clock.UtcNow));   // 取消退预约
    }

    [Fact]
    public async Task Deadline_expiry_and_cancellation_stop_round_promptly_as_incomplete()
    {
        // 虚拟时钟推进:API 每次 7s;20s 总时限在第 4 条前到点,不产生真实等待。
        var h = new Harness();
        h.Http.ApiHandler = _ => (TimeSpan.FromSeconds(7), FeedApiOutcome.Content("x"));
        var timedOut = await h.Numbered.FetchTipsAsync(
            10, TimeSpan.FromSeconds(20), HintMirrors,
            (i, ct) => HintApi(h.Http, i, ct), h.Http.FetchMirrorAsync, CancellationToken.None);
        Assert.False(timedOut.Complete);
        Assert.True(timedOut.TimedOutOrCancelled);
        Assert.Equal(TimeSpan.FromSeconds(21), h.Clock.UtcNow - new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));

        // 外部取消:器内抛出取消 → 不完整且不再等下一轮。
        var h2 = new Harness();
        using var cts = new CancellationTokenSource();
        h2.Http.ApiHandler = file =>
        {
            cts.Cancel();
            return (TimeSpan.FromSeconds(1), FeedApiOutcome.Content(TipJson(1)));
        };
        var cancelled = await h2.Numbered.FetchTipsAsync(
            5, TimeSpan.FromSeconds(60), HintMirrors,
            (i, ct) => HintApi(h2.Http, i, ct), h2.Http.FetchMirrorAsync, cts.Token);
        Assert.False(cancelled.Complete);
        Assert.True(cancelled.TimedOutOrCancelled);
        // 取消类提示轮不提交:保留旧列表。
        Assert.False(FeedRoundRules.ShouldCommitTipRound(cancelled.Complete, 1));
    }

    [Fact]
    public async Task Ads_cancellation_marks_incomplete_and_does_not_wait()
    {
        var h = new Harness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await h.Numbered.FetchAdsAsync(
            maxFiles: 3, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => true,
            tryAccept: (_, _) => true,
            cancellationToken: cts.Token);
        Assert.True(result.TimedOutOrCancelled);
        Assert.False(result.Complete);
        Assert.Empty(h.Delays);
        Assert.Equal(0, h.Http.ApiCalls);
    }

    [Fact]
    public async Task Tips_midway_single_source_404_with_api_skipped_and_cooling_mirror_cannot_shrink_old_15()
    {
        var h = new Harness();
        h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            string host = AdMirror.HostOf(url);
            if (host == "cdn.jsdelivr.net")
                return index == 1
                    ? (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout)
                    : throw new InvalidOperationException("冷却镜像应被跳过");
            if (host == "gh-proxy.com")
                return index <= 2
                    ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)))
                    : (TimeSpan.FromSeconds(1), FeedHttpReply.NotFound);
            return (TimeSpan.Zero, FeedHttpReply.NetworkError);
        };

        var result = await h.Numbered.FetchTipsAsync(
            maxFiles: 20,
            roundTimeout: TimeSpan.FromSeconds(60),
            mirrorUrlsFor: HintMirrors,
            apiFetchFor: (i, ct) => HintApi(h.Http, i, ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            cancellationToken: CancellationToken.None,
            realPublishedBaseline: 15,
            isPublishable: _ => true);

        Assert.False(result.Complete);
        Assert.False(result.TimedOutOrCancelled);
        Assert.True(result.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, result.MissingEvidence);
        Assert.Equal(2, result.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "cdn.jsdelivr.net"));
        Assert.Equal(3, h.Http.MirrorCalls.Count(host => host == "gh-proxy.com"));
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(result.MissingEvidence, 2, 15));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(result.Complete, 2));
        // 模拟 RefreshAsync 提交守卫:旧 15 条必须原样保留,不能缩成 2 条。
        int oldLatest = 15;
        if (FeedRoundRules.ShouldCommitTipRound(result.Complete, result.Items.Count))
            oldLatest = result.Items.Count;
        Assert.Equal(15, oldLatest);
    }

    [Fact]
    public async Task Ads_midway_single_source_404_with_api_skipped_and_cooling_mirror_cannot_shrink_old_5_cache_or_fingerprint()
    {
        var h = new Harness();
        h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            string host = AdMirror.HostOf(url);
            if (host == "cdn.jsdelivr.net")
                return index == 1
                    ? (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout)
                    : throw new InvalidOperationException("冷却镜像应被跳过");
            if (host == "gh-proxy.com")
                return index <= 2
                    ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(AdJson(index)))
                    : (TimeSpan.FromSeconds(1), FeedHttpReply.NotFound);
            return (TimeSpan.Zero, FeedHttpReply.NetworkError);
        };

        int displayed = 5;
        int baseline = 5;
        int cachedFiles = 5;
        string fingerprint = "old-fingerprint";

        var result = await h.Numbered.FetchAdsAsync(
            maxFiles: 20,
            maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, body) => body == AdJson(i),
            realPublishedBaseline: 5);

        Assert.False(result.Complete);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, result.MissingEvidence);
        Assert.Equal(2, result.Contents.Count);
        Assert.Equal(21, result.FirstMissingIndex);   // 未接受边界,不设 firstMissing
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(result.MissingEvidence, 2, 5));
        Assert.False(FeedRoundRules.ShouldCommitAdRound(result.Complete, 2, baseline));
        if (FeedRoundRules.ShouldCommitAdRound(result.Complete, result.Contents.Count, baseline))
        {
            displayed = result.Contents.Count;
            baseline = result.Contents.Count;
            cachedFiles = result.Contents.Count;
            fingerprint = "new-fingerprint";
        }
        Assert.Equal(5, displayed);
        Assert.Equal(5, baseline);
        Assert.Equal(5, cachedFiles);
        Assert.Equal("old-fingerprint", fingerprint);
    }

    [Fact]
    public async Task Default_placeholder_baseline_zero_allows_initial_smaller_real_list_while_real5_needs_proof()
    {
        // 默认占位 2 张不算真实发布基线(真实基线为 0):首次真实拉取仅 1 张 + 单源 404 可无损完成,
        // 不会被默认占位永久卡死。同一形态在已有真实 5 张时必须拒绝(破坏性缩减)。
        var h = new Harness();
        h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h.Http.MirrorHandler = (url, _) => IndexOf(url) <= 1
            ? (TimeSpan.Zero, FeedHttpReply.Ok(AdJson(1)))
            : (TimeSpan.Zero, FeedHttpReply.NotFound);
        var first = await h.Numbered.FetchAdsAsync(
            maxFiles: 10, maxRounds: 4,
            mirrorUrlsFor: i => new[] { GhProxyAdUrl(i) },
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, body) => body == AdJson(i),
            realPublishedBaseline: 0);
        Assert.True(first.Complete);
        Assert.Single(first.Contents);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, first.MissingEvidence);
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(first.MissingEvidence, 1, 0));

        var h2 = new Harness();
        h2.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h2.Http.MirrorHandler = (url, _) => IndexOf(url) <= 1
            ? (TimeSpan.Zero, FeedHttpReply.Ok(AdJson(1)))
            : (TimeSpan.Zero, FeedHttpReply.NotFound);
        var singleShrink = await h2.Numbered.FetchAdsAsync(
            maxFiles: 10, maxRounds: 4,
            mirrorUrlsFor: i => new[] { GhProxyAdUrl(i) },
            apiFetchFor: (i, ct) => h2.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h2.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, body) => body == AdJson(i),
            realPublishedBaseline: 5);
        Assert.False(singleShrink.Complete);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, singleShrink.MissingEvidence);
        Assert.False(FeedRoundRules.ShouldCommitAdRound(singleShrink.Complete, 1, 5));
    }

    [Fact]
    public async Task Confirmed_removal_via_api_404_or_multi_source_consensus_can_shrink_real_baseline_and_lower_it()
    {
        // 权威 API 明确 404:真实 5 张缩到 2 张确证允许,提交后基线应下调到 2(不会因历史最高序号永久卡死)。
        var h = new Harness();
        h.Http.ApiHandler = file =>
        {
            int index = IndexOf(file);
            return index <= 2
                ? (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(index)))
                : (TimeSpan.Zero, FeedApiOutcome.NotFound);
        };
        var apiShrink = await h.Numbered.FetchAdsAsync(
            maxFiles: 10, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => true,
            tryAccept: (i, body) => body == AdJson(i),
            realPublishedBaseline: 5);
        Assert.True(apiShrink.Complete);
        Assert.Equal(2, apiShrink.Contents.Count);
        Assert.Equal(FeedMissingEvidence.AuthoritativeApi, apiShrink.MissingEvidence);
        Assert.True(FeedRoundRules.ShouldCommitAdRound(apiShrink.Complete, 2, 5));
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(FeedMissingEvidence.SingleSourceUnconfirmed, 2, 2));

        // 独立多源一致(API 前序已跳过/不可用,但两个独立镜像均 404 且无超时/5xx 冲突):允许确证缩减到 2。
        var hm = new Harness();
        hm.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        hm.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            return index <= 2
                ? (TimeSpan.Zero, FeedHttpReply.Ok(AdJson(index)))
                : (TimeSpan.Zero, FeedHttpReply.NotFound);
        };
        var consensusShrink = await hm.Numbered.FetchAdsAsync(
            maxFiles: 10, maxRounds: 4,
            mirrorUrlsFor: AdMirrors,
            apiFetchFor: (i, ct) => hm.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: hm.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, body) => body == AdJson(i),
            realPublishedBaseline: 5);
        Assert.True(consensusShrink.Complete);
        Assert.Equal(2, consensusShrink.Contents.Count);
        Assert.Equal(FeedMissingEvidence.MultiSourceConsensus, consensusShrink.MissingEvidence);
        Assert.True(FeedRoundRules.ShouldCommitAdRound(consensusShrink.Complete, 2, 5));
    }

    [Fact]
    public async Task Version_filtered_tip_count_is_compared_after_filtering_against_real_published_baseline()
    {
        async Task<FeedNumberedRoundResult> RunAsync(int baseline)
        {
            var h = new Harness();
            h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
            h.Http.MirrorHandler = (url, _) =>
            {
                int index = IndexOf(url);
                return index <= 15
                    ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)))
                    : (TimeSpan.FromSeconds(1), FeedHttpReply.NotFound);
            };
            return await h.Numbered.FetchTipsAsync(
                maxFiles: 20,
                roundTimeout: TimeSpan.FromSeconds(60),
                mirrorUrlsFor: i => new[] { GhProxyHintUrl(i) },
                apiFetchFor: (i, ct) => HintApi(h.Http, i, ct),
                mirrorFetch: h.Http.FetchMirrorAsync,
                cancellationToken: CancellationToken.None,
                realPublishedBaseline: baseline,
                // 模拟版本门槛只让 14 条可见(hint1 被 onlyForOlderThan 过滤):原始 15 条不等于真实发布 14 条。
                isPublishable: body => body != TipJson(1));
        }

        // 旧真实发布基线 14:本轮可发布 14 条 + 单源 404 边界 = 无损补全,允许完整收尾。
        var lossless = await RunAsync(14);
        Assert.True(lossless.Complete);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, lossless.MissingEvidence);
        Assert.Equal(15, lossless.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));

        // 旧真实发布基线 15:过滤后仅 14 条可发布,单源 404 不足以把 15 缩到 14,必须不完整保留旧项。
        var shrink = await RunAsync(15);
        Assert.False(shrink.Complete);
        Assert.True(shrink.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, shrink.MissingEvidence);
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(shrink.MissingEvidence, 14, 15));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(shrink.Complete, 14));
    }

    [Fact]
    public void Refresh_gate_keeps_overlapping_polls_mutually_exclusive()
    {
        var gate = new FeedRefreshGate();
        Assert.True(gate.TryEnter());
        Assert.False(gate.TryEnter());
        gate.Exit();
        Assert.True(gate.TryEnter());
        gate.Exit();
    }

    [Fact]
    public async Task Production_four_mirror_catalog_order_and_real_fallback_load_15_tips_under_mirror_failures()
    {
        var hintUrls = FeedMirrorCatalog.ForHint(16);
        Assert.Equal(new[]
        {
            "https://cdn.jsdelivr.net/gh/AlLHHH/ALH-Pro@main/hint/hint16.json",
            "https://gh-proxy.com/https://raw.githubusercontent.com/AlLHHH/ALH-Pro/main/hint/hint16.json",
            "https://ghproxy.net/https://raw.githubusercontent.com/AlLHHH/ALH-Pro/main/hint/hint16.json",
            "https://raw.githubusercontent.com/AlLHHH/ALH-Pro/main/hint/hint16.json",
        }, hintUrls);
        Assert.Equal(new[] { "cdn.jsdelivr.net", "gh-proxy.com", "ghproxy.net", "raw.githubusercontent.com" },
            hintUrls.Select(AdMirror.HostOf).ToArray());

        var h = new Harness();
        h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        var firstFileHosts = new List<string>();
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            string host = AdMirror.HostOf(url);
            if (index == 1) firstFileHosts.Add(host);
            if (host == "cdn.jsdelivr.net")
            {
                if (index == 1) return (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout);
                throw new InvalidOperationException("超时后的 jsDelivr 应被同轮冷却跳过");
            }
            if (host == "gh-proxy.com")
            {
                if (index == 1) return (TimeSpan.Zero, FeedHttpReply.HttpError);
                throw new InvalidOperationException("5xx 后的 gh-proxy 应被同轮冷却跳过");
            }
            if (host == "ghproxy.net")
            {
                if (index == 1) return (TimeSpan.FromSeconds(1), FeedHttpReply.Timeout);
                throw new InvalidOperationException("超时后的 ghproxy 应被同轮冷却跳过");
            }
            if (host == "raw.githubusercontent.com")
                return index <= 15
                    ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)))
                    : (TimeSpan.Zero, FeedHttpReply.NotFound);
            throw new InvalidOperationException($"未预期 host: {host}");
        };

        var started = h.Clock.UtcNow;
        var result = await h.Numbered.FetchTipsAsync(
            maxFiles: 20,
            roundTimeout: TimeSpan.FromSeconds(60),
            mirrorUrlsFor: i => FeedMirrorCatalog.ForHint(i),
            apiFetchFor: (i, ct) => HintApi(h.Http, i, ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            cancellationToken: CancellationToken.None,
            realPublishedBaseline: 15);

        Assert.Equal(new[] { "cdn.jsdelivr.net", "gh-proxy.com", "ghproxy.net", "raw.githubusercontent.com" }, firstFileHosts);
        Assert.True(result.Complete);
        Assert.False(result.SawUnknownFailure);
        Assert.False(result.TimedOutOrCancelled);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, result.MissingEvidence);
        Assert.NotEqual(FeedMissingEvidence.MultiSourceConsensus, result.MissingEvidence);
        Assert.Equal(15, result.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.Equal(1, h.Http.ApiCalls);
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "cdn.jsdelivr.net"));
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "gh-proxy.com"));
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "ghproxy.net"));
        Assert.Equal(16, h.Http.MirrorCalls.Count(host => host == "raw.githubusercontent.com"));
        Assert.True(h.Clock.UtcNow - started <= TimeSpan.FromSeconds(60));
        var boundary = result.Items.Last();
        Assert.Equal(16, boundary.Index);
        Assert.Equal(FeedFileOutcomeKind.ConfirmedMissing, boundary.Outcome.Kind);
        Assert.Equal(FeedMissingEvidence.SingleSourceUnconfirmed, boundary.Outcome.MissingEvidence);
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(result.MissingEvidence, 15, 15));
        Assert.True(FeedRoundRules.ShouldCommitTipRound(result.Complete, 15));
    }

    [Fact]
    public async Task Production_four_mirrors_15_updated_tips_with_healthy_16_404_and_other_three_failing_accept_lossless_and_reject_2_of_15()
    {
        // (1) 15 条内容齐全且不低于真实基线 15；唯一健康源 raw 在 16 号 404，其余三源在边界处活跃超时/5xx。
        var h = new Harness(preferredHost: "raw.githubusercontent.com");
        h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        var boundaryHosts = new List<string>();
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            string host = AdMirror.HostOf(url);
            if (host == "raw.githubusercontent.com")
            {
                if (index <= 15) return (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)));
                if (index == 16)
                {
                    boundaryHosts.Add(host);
                    return (TimeSpan.Zero, FeedHttpReply.NotFound);
                }
                throw new InvalidOperationException("不应请求 16 号之后");
            }
            if (index == 16)
            {
                boundaryHosts.Add(host);
                if (host == "cdn.jsdelivr.net") return (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout);
                if (host == "gh-proxy.com") return (TimeSpan.Zero, FeedHttpReply.HttpError);
                if (host == "ghproxy.net") return (TimeSpan.FromSeconds(1), FeedHttpReply.Timeout);
            }
            throw new InvalidOperationException($"前 15 条应直接由健康源命中,不该请求 {host} #{index}");
        };

        var started = h.Clock.UtcNow;
        var result = await h.Numbered.FetchTipsAsync(
            maxFiles: 20,
            roundTimeout: TimeSpan.FromSeconds(60),
            mirrorUrlsFor: i => FeedMirrorCatalog.ForHint(i),
            apiFetchFor: (i, ct) => HintApi(h.Http, i, ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            cancellationToken: CancellationToken.None,
            realPublishedBaseline: 15);

        Assert.Equal(new[] { "raw.githubusercontent.com", "cdn.jsdelivr.net", "gh-proxy.com", "ghproxy.net" }, boundaryHosts);
        Assert.True(result.Complete);
        Assert.False(result.TimedOutOrCancelled);
        Assert.False(result.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, result.MissingEvidence);
        Assert.False(result.ConfirmedMissing);
        Assert.Equal(15, result.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        var boundaryEntry = result.Items.Last();
        Assert.Equal(16, boundaryEntry.Index);
        Assert.Equal(FeedFileOutcomeKind.UnconfirmedMissing, boundaryEntry.Outcome.Kind);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, boundaryEntry.Outcome.MissingEvidence);
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(result.MissingEvidence, 15, 15));
        Assert.True(FeedRoundRules.ShouldCommitTipRound(result.Complete, 15));
        Assert.True(h.Clock.UtcNow - started <= TimeSpan.FromSeconds(60));

        // (2) 同样四镜像/冲突边界形态但只更新 2 条、真实基线 15：拒绝缩减，旧 15 保留。
        var h2 = new Harness(preferredHost: "raw.githubusercontent.com");
        h2.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h2.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            string host = AdMirror.HostOf(url);
            if (host == "raw.githubusercontent.com")
            {
                if (index <= 2) return (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(TipJson(index)));
                if (index == 3) return (TimeSpan.Zero, FeedHttpReply.NotFound);
                throw new InvalidOperationException("不应请求 3 号之后");
            }
            if (index == 3)
            {
                if (host == "cdn.jsdelivr.net") return (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout);
                if (host == "gh-proxy.com") return (TimeSpan.Zero, FeedHttpReply.HttpError);
                if (host == "ghproxy.net") return (TimeSpan.FromSeconds(1), FeedHttpReply.Timeout);
            }
            throw new InvalidOperationException($"2 条内容应直接由健康源命中,不该请求 {host} #{index}");
        };

        var rejected = await h2.Numbered.FetchTipsAsync(
            maxFiles: 20,
            roundTimeout: TimeSpan.FromSeconds(60),
            mirrorUrlsFor: i => FeedMirrorCatalog.ForHint(i),
            apiFetchFor: (i, ct) => HintApi(h2.Http, i, ct),
            mirrorFetch: h2.Http.FetchMirrorAsync,
            cancellationToken: CancellationToken.None,
            realPublishedBaseline: 15);

        Assert.False(rejected.Complete);
        Assert.False(rejected.TimedOutOrCancelled);
        Assert.True(rejected.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, rejected.MissingEvidence);
        Assert.False(rejected.ConfirmedMissing);
        Assert.Equal(2, rejected.Items.Count(e => e.Outcome.Kind == FeedFileOutcomeKind.Content));
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(rejected.MissingEvidence, 2, 15));
        Assert.False(FeedRoundRules.ShouldCommitTipRound(rejected.Complete, 2));
        int oldLatest = 15;
        if (FeedRoundRules.ShouldCommitTipRound(rejected.Complete, rejected.Items.Count))
            oldLatest = rejected.Items.Count;
        Assert.Equal(15, oldLatest);
    }

    [Fact]
    public async Task Ads_unconfirmed_4_mirror_round_preserves_old_5_temp_cache_fingerprint_and_lists()
    {
        string root = NewCacheRoot();
        try
        {
            var oldAds = OldAds(5);
            Assert.True(AdFeedCache.TrySave(root, oldAds, out _));
            string oldFp = AdFeedCache.Fingerprint(oldAds);
            string cacheDir = AdCache.Dir(root);
            var beforeFiles = Directory.GetFiles(cacheDir, "ad*.json").OrderBy(f => f).ToArray();
            Assert.Equal(5, beforeFiles.Length);

            var h = new Harness(preferredHost: "raw.githubusercontent.com");
            h.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
            h.Http.MirrorHandler = (url, _) =>
            {
                int index = IndexOf(url);
                string host = AdMirror.HostOf(url);
                if (host == "raw.githubusercontent.com")
                    return index <= 2
                        ? (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(AdJson(index)))
                        : (TimeSpan.Zero, FeedHttpReply.NotFound);
                if (host == "cdn.jsdelivr.net") return (TimeSpan.FromSeconds(7), FeedHttpReply.Timeout);
                if (host == "gh-proxy.com") return (TimeSpan.Zero, FeedHttpReply.HttpError);
                if (host == "ghproxy.net") return (TimeSpan.FromSeconds(1), FeedHttpReply.Timeout);
                throw new InvalidOperationException($"未预期 host: {host}");
            };

            var result = await h.Numbered.FetchAdsAsync(
                maxFiles: AdCache.MaxFiles,
                maxRounds: 4,
                mirrorUrlsFor: i => FeedMirrorCatalog.ForAd(i),
                apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
                mirrorFetch: h.Http.FetchMirrorAsync,
                canRetryApi: () => false,
                tryAccept: (i, body) => AdCache.ParseAd(body) is not null,
                realPublishedBaseline: oldAds.Length,
                cancellationToken: CancellationToken.None);

            Assert.False(result.Complete);
            Assert.True(result.SawUnknownFailure);
            Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, result.MissingEvidence);
            Assert.Equal(2, result.Contents.Count);
            Assert.Equal(AdCache.MaxFiles + 1, result.FirstMissingIndex);
            Assert.False(FeedRoundRules.CanAcceptMissingBoundary(result.MissingEvidence, 2, 5));
            Assert.False(FeedRoundRules.CanPublishAdProgressive(2, 5));
            Assert.False(FeedRoundRules.ShouldCommitAdRound(result.Complete, result.Contents.Count, oldAds.Length));
            Assert.False(FeedRoundRules.ShouldCommitAdRound(result.Complete, 2, 5));

            // 模拟生产 RefreshAsync 守卫：不完整且 2<5 ⇒ 不发布、不写缓存、不改指纹。
            string fpAfter = oldFp;
            if (FeedRoundRules.ShouldCommitAdRound(result.Complete, result.Contents.Count, oldAds.Length))
            {
                var incoming = ParseAcceptedAds(result.Contents);
                Assert.True(AdFeedCache.TrySave(root, incoming, out _));
                fpAfter = AdFeedCache.Fingerprint(incoming);
            }
            Assert.Equal(oldFp, fpAfter);

            Assert.True(AdFeedCache.TryLoad(root, out var reloaded, out var savedUtc));
            Assert.True(savedUtc > DateTime.MinValue);
            Assert.Equal(5, reloaded.Length);
            Assert.Equal(oldAds.Select(a => a.Title).ToArray(), reloaded.Select(a => a.Title).ToArray());
            Assert.Equal(oldAds.Select(a => a.Text).ToArray(), reloaded.Select(a => a.Text).ToArray());
            Assert.Equal(new[] { "ad-1", "ad-2", "ad-3", "ad-4", "ad-5" }, reloaded.Select(a => a.Title).ToArray());
            Assert.Equal(oldFp, AdFeedCache.Fingerprint(reloaded));
            Assert.Equal(beforeFiles, Directory.GetFiles(cacheDir, "ad*.json").OrderBy(f => f).ToArray());
            for (int i = 1; i <= 5; i++)
                Assert.True(File.Exists(Path.Combine(cacheDir, AdCache.FileNameOf(i))));
        }
        finally
        {
            DeleteCacheRoot(root);
        }
    }

    [Fact]
    public async Task Ads_confirmed_5_to_2_via_api_404_or_independent_multi_source_404_updates_cache_clears_files_and_fingerprint()
    {
        static void SaveAndVerifyConfirmedShrink(string root, FeedAdRoundResult result, string oldFp)
        {
            Assert.True(result.Complete);
            Assert.Equal(2, result.Contents.Count);
            Assert.True(FeedRoundRules.ShouldCommitAdRound(result.Complete, result.Contents.Count, 5));
            var newAds = ParseAcceptedAds(result.Contents);
            Assert.True(AdFeedCache.TrySave(root, newAds, out var savedUtc));
            Assert.True(savedUtc > DateTime.MinValue);
            string newFp = AdFeedCache.Fingerprint(newAds);
            Assert.NotEqual(oldFp, newFp);
            Assert.True(AdFeedCache.TryLoad(root, out var reloaded, out _));
            Assert.Equal(2, reloaded.Length);
            Assert.Equal(new[] { "ad-1", "ad-2" }, reloaded.Select(a => a.Title).ToArray());
            Assert.Equal(new[] { "body-1", "body-2" }, reloaded.Select(a => a.Text).ToArray());
            Assert.Equal(newFp, AdFeedCache.Fingerprint(reloaded));
            string dir = AdCache.Dir(root);
            Assert.True(File.Exists(Path.Combine(dir, AdCache.FileNameOf(1))));
            Assert.True(File.Exists(Path.Combine(dir, AdCache.FileNameOf(2))));
            for (int i = 3; i <= 5; i++)
                Assert.False(File.Exists(Path.Combine(dir, AdCache.FileNameOf(i))), $"ad{i}.json 应随确证缩减清除");
            Assert.True(File.Exists(Path.Combine(dir, AdCache.StampFileName)));
        }

        // ① 权威 API 404 确证缩减 5→2。
        string apiRoot = NewCacheRoot();
        try
        {
            var oldAds = OldAds(5);
            Assert.True(AdFeedCache.TrySave(apiRoot, oldAds, out _));
            string oldFp = AdFeedCache.Fingerprint(oldAds);
            var h = new Harness();
            h.Http.ApiHandler = file =>
            {
                int index = IndexOf(file);
                return index <= 2
                    ? (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(index)))
                    : (TimeSpan.Zero, FeedApiOutcome.NotFound);
            };
            var result = await h.Numbered.FetchAdsAsync(
                maxFiles: AdCache.MaxFiles,
                maxRounds: 4,
                mirrorUrlsFor: i => FeedMirrorCatalog.ForAd(i),
                apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
                mirrorFetch: h.Http.FetchMirrorAsync,
                canRetryApi: () => true,
                tryAccept: (i, body) => AdCache.ParseAd(body) is not null,
                realPublishedBaseline: 5);
            Assert.True(result.Complete);
            Assert.Equal(FeedMissingEvidence.AuthoritativeApi, result.MissingEvidence);
            Assert.Equal(3, result.FirstMissingIndex);
            Assert.Empty(h.Http.MirrorCalls);
            SaveAndVerifyConfirmedShrink(apiRoot, result, oldFp);
        }
        finally
        {
            DeleteCacheRoot(apiRoot);
        }

        // ② 独立多源一致 404（API 仅预算/冷却跳过，无失败冲突；四个独立 host 均 404）确证缩减 5→2。
        string consensusRoot = NewCacheRoot();
        try
        {
            var oldAds = OldAds(5);
            Assert.True(AdFeedCache.TrySave(consensusRoot, oldAds, out _));
            string oldFp = AdFeedCache.Fingerprint(oldAds);
            var hm = new Harness();
            hm.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
            hm.Http.MirrorHandler = (url, _) =>
            {
                int index = IndexOf(url);
                if (index <= 2)
                {
                    if (AdMirror.HostOf(url) == "cdn.jsdelivr.net")
                        return (TimeSpan.FromSeconds(1), FeedHttpReply.Ok(AdJson(index)));
                    throw new InvalidOperationException("首个健康镜像已成功,不应再请求其他源");
                }
                return (TimeSpan.Zero, FeedHttpReply.NotFound);
            };
            var result = await hm.Numbered.FetchAdsAsync(
                maxFiles: AdCache.MaxFiles,
                maxRounds: 4,
                mirrorUrlsFor: i => FeedMirrorCatalog.ForAd(i),
                apiFetchFor: (i, ct) => hm.Http.FetchApiAsync($"ad{i}.json", ct),
                mirrorFetch: hm.Http.FetchMirrorAsync,
                canRetryApi: () => false,
                tryAccept: (i, body) => AdCache.ParseAd(body) is not null,
                realPublishedBaseline: 5);
            Assert.True(result.Complete);
            Assert.Equal(FeedMissingEvidence.MultiSourceConsensus, result.MissingEvidence);
            Assert.Equal(3, result.FirstMissingIndex);
            Assert.Equal(1, hm.Http.ApiCalls);
            Assert.Equal(3, hm.Http.MirrorCalls.Count(host => host == "cdn.jsdelivr.net"));
            Assert.Equal(1, hm.Http.MirrorCalls.Count(host => host == "gh-proxy.com"));
            Assert.Equal(1, hm.Http.MirrorCalls.Count(host => host == "ghproxy.net"));
            Assert.Equal(1, hm.Http.MirrorCalls.Count(host => host == "raw.githubusercontent.com"));
            SaveAndVerifyConfirmedShrink(consensusRoot, result, oldFp);
        }
        finally
        {
            DeleteCacheRoot(consensusRoot);
        }
    }

    [Fact]
    public async Task Cross_file_api_failed_conflict_blocks_multi_source_shrink_but_api_skip_allows_it()
    {
        // 前序文件 API 真实失败 → 本轮后续文件即使四个独立镜像一致 404 也只能是冲突未确认，不能确证缩减。
        var h = new Harness();
        h.Http.ApiHandler = file => IndexOf(file) == 1
            ? (TimeSpan.Zero, FeedApiOutcome.Failed)
            : (TimeSpan.Zero, FeedApiOutcome.Content(AdJson(IndexOf(file))));
        h.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            if (index <= 2)
            {
                if (AdMirror.HostOf(url) == "cdn.jsdelivr.net")
                    return (TimeSpan.Zero, FeedHttpReply.Ok(AdJson(index)));
                throw new InvalidOperationException("首个健康镜像已成功,不应再请求其他源");
            }
            return (TimeSpan.Zero, FeedHttpReply.NotFound);
        };
        var failed = await h.Numbered.FetchAdsAsync(
            maxFiles: AdCache.MaxFiles,
            maxRounds: 4,
            mirrorUrlsFor: i => FeedMirrorCatalog.ForAd(i),
            apiFetchFor: (i, ct) => h.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, body) => AdCache.ParseAd(body) is not null,
            realPublishedBaseline: 5);

        Assert.False(failed.Complete);
        Assert.True(failed.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.ConflictUnconfirmed, failed.MissingEvidence);
        Assert.NotEqual(FeedMissingEvidence.MultiSourceConsensus, failed.MissingEvidence);
        Assert.Equal(2, failed.Contents.Count);
        Assert.Equal(AdCache.MaxFiles + 1, failed.FirstMissingIndex);
        Assert.False(FeedRoundRules.CanAcceptMissingBoundary(failed.MissingEvidence, 2, 5));
        Assert.False(FeedRoundRules.ShouldCommitAdRound(failed.Complete, 2, 5));
        Assert.Equal(1, h.Http.ApiCalls);
        Assert.Equal(3, h.Http.MirrorCalls.Count(host => host == "cdn.jsdelivr.net"));
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "gh-proxy.com"));
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "ghproxy.net"));
        Assert.Equal(1, h.Http.MirrorCalls.Count(host => host == "raw.githubusercontent.com"));

        // 前序文件 API 只是预算/冷却跳过（Skipped，不构成失败冲突）→ 后续独立多源 404 仍可确证缩减。
        var h2 = new Harness();
        h2.Http.ApiHandler = _ => (TimeSpan.Zero, FeedApiOutcome.Skipped);
        h2.Http.MirrorHandler = (url, _) =>
        {
            int index = IndexOf(url);
            if (index <= 2)
            {
                if (AdMirror.HostOf(url) == "cdn.jsdelivr.net")
                    return (TimeSpan.Zero, FeedHttpReply.Ok(AdJson(index)));
                throw new InvalidOperationException("首个健康镜像已成功,不应再请求其他源");
            }
            return (TimeSpan.Zero, FeedHttpReply.NotFound);
        };
        var skipped = await h2.Numbered.FetchAdsAsync(
            maxFiles: AdCache.MaxFiles,
            maxRounds: 4,
            mirrorUrlsFor: i => FeedMirrorCatalog.ForAd(i),
            apiFetchFor: (i, ct) => h2.Http.FetchApiAsync($"ad{i}.json", ct),
            mirrorFetch: h2.Http.FetchMirrorAsync,
            canRetryApi: () => false,
            tryAccept: (i, body) => AdCache.ParseAd(body) is not null,
            realPublishedBaseline: 5);

        Assert.True(skipped.Complete);
        Assert.False(skipped.SawUnknownFailure);
        Assert.Equal(FeedMissingEvidence.MultiSourceConsensus, skipped.MissingEvidence);
        Assert.Equal(2, skipped.Contents.Count);
        Assert.Equal(3, skipped.FirstMissingIndex);
        Assert.True(FeedRoundRules.CanAcceptMissingBoundary(skipped.MissingEvidence, 2, 5));
        Assert.True(FeedRoundRules.ShouldCommitAdRound(skipped.Complete, 2, 5));
        Assert.Equal(1, h2.Http.ApiCalls);
        Assert.Equal(3, h2.Http.MirrorCalls.Count(host => host == "cdn.jsdelivr.net"));
        Assert.Equal(1, h2.Http.MirrorCalls.Count(host => host == "gh-proxy.com"));
        Assert.Equal(1, h2.Http.MirrorCalls.Count(host => host == "ghproxy.net"));
        Assert.Equal(1, h2.Http.MirrorCalls.Count(host => host == "raw.githubusercontent.com"));
    }

    [Fact]
    public async Task Feed_http_text_fetcher_classifies_real_http_404_5xx_timeout_and_cancellation()
    {
        using var okClient = new HttpClient(new ScriptedHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("tip-body"),
            })))
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var ok = await new FeedHttpTextFetcher((url, ct) => okClient.GetStringAsync(url, ct))
            .FetchAsync("https://cdn.jsdelivr.net/gh/AlLHHH/ALH-Pro@main/hint/hint1.json",
                TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(FeedHttpReplyKind.Success, ok.Kind);
        Assert.Equal("tip-body", ok.Body);

        using var notFoundClient = new HttpClient(new ScriptedHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))))
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var notFound = await new FeedHttpTextFetcher((url, ct) => notFoundClient.GetStringAsync(url, ct))
            .FetchAsync("https://gh-proxy.com/missing.json", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(FeedHttpReplyKind.NotFound, notFound.Kind);

        using var serverErrorClient = new HttpClient(new ScriptedHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))))
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var httpError = await new FeedHttpTextFetcher((url, ct) => serverErrorClient.GetStringAsync(url, ct))
            .FetchAsync("https://ghproxy.net/broken.json", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(FeedHttpReplyKind.HttpError, httpError.Kind);

        using var hangClient = new HttpClient(new ScriptedHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var hangFetcher = new FeedHttpTextFetcher((url, ct) => hangClient.GetStringAsync(url, ct));

        var timedOut = await hangFetcher.FetchAsync(
            "https://raw.githubusercontent.com/slow.json",
            TimeSpan.FromMilliseconds(30),
            CancellationToken.None);
        Assert.Equal(FeedHttpReplyKind.Timeout, timedOut.Kind);

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        var cancelled = await hangFetcher.FetchAsync(
            "https://raw.githubusercontent.com/cancelled.json",
            TimeSpan.FromSeconds(5),
            cancelledCts.Token);
        Assert.Equal(FeedHttpReplyKind.Cancelled, cancelled.Kind);

        var network = await new FeedHttpTextFetcher((_, _) =>
                Task.FromException<string>(new InvalidOperationException("dns failure")))
            .FetchAsync("https://raw.githubusercontent.com/offline.json",
                TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(FeedHttpReplyKind.NetworkError, network.Kind);
    }

    [Fact]
    public void Persisted_preferred_host_only_reorders_candidate_whitelist()
    {
        var now = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var catalog = FeedMirrorCatalog.ForHint(1).ToArray();
        var health = new FeedHostHealth(() => now, TimeSpan.FromMinutes(10), "ghproxy.net");
        Assert.Equal("ghproxy.net", health.PreferredHost);
        var ordered = health.OrderUrls(catalog, now);
        Assert.Equal(new[] { catalog[2], catalog[0], catalog[1], catalog[3] }, ordered.ToArray());
        Assert.All(ordered, url => Assert.Contains(url, catalog));

        // 持久化偏好是列表外/非法 host 时不能注入请求，只能保持调用方传入的候选顺序。
        var unknown = new FeedHostHealth(() => now, TimeSpan.FromMinutes(10), "evil.example");
        var whitelist = new[] { catalog[1], catalog[0] };
        var unchanged = unknown.OrderUrls(whitelist, now);
        Assert.Equal(whitelist, unchanged.ToArray());
        Assert.All(unchanged, url => Assert.Contains(url, whitelist));
        Assert.Equal(unchanged.Count, whitelist.Length);

        var corrupt = new FeedHostHealth(() => now, TimeSpan.FromMinutes(10), new string('x', 100));
        Assert.Equal("", corrupt.PreferredHost);

        health.ReportSuccess(catalog[1], now);
        Assert.Equal("gh-proxy.com", health.PreferredHost);
        Assert.Equal(new[] { catalog[1], catalog[0], catalog[2], catalog[3] }, health.OrderUrls(catalog, now).ToArray());
        Assert.Equal(new[] { catalog[2] }, health.OrderUrls(new[] { catalog[2] }, now).ToArray());
    }
}
