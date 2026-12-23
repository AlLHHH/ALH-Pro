using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AlhPro.Core;

/// <summary>生产四镜像 URL 目录(顺序即真实回退顺序:jsDelivr → gh-proxy → ghproxy.net → raw)。
/// 提示/广告与行为测试共用,避免测试自写两镜像/不同顺序掩盖真实四源故障。</summary>
public static class FeedMirrorCatalog
{
    public static string[] ForAdFile(string file)
    {
        string rel = "ad/" + file;
        return Build(rel);
    }

    public static string[] ForHintFile(string file)
    {
        string rel = "hint/" + file;
        return Build(rel);
    }

    public static string[] ForAd(int index) => ForAdFile($"ad{index}.json");
    public static string[] ForHint(int index) => ForHintFile($"hint{index}.json");

    private static string[] Build(string rel) => new[]
    {
        $"https://cdn.jsdelivr.net/gh/{AdMirror.Repo}@{AdMirror.Branch}/{rel}",
        $"https://gh-proxy.com/https://raw.githubusercontent.com/{AdMirror.Repo}/{AdMirror.Branch}/{rel}",
        $"https://ghproxy.net/https://raw.githubusercontent.com/{AdMirror.Repo}/{AdMirror.Branch}/{rel}",
        $"https://raw.githubusercontent.com/{AdMirror.Repo}/{AdMirror.Branch}/{rel}",
    };
}

/// <summary>真实 HTTP 文本适配器(与生产 HttpClient 组合使用;单请求有界超时 + 明确结果分类)。
/// 超时用 linked CTS 实现;外部取消保留为 Cancelled,便于调用方区分整轮取消与单源超时。</summary>
public sealed class FeedHttpTextFetcher
{
    private readonly Func<string, CancellationToken, Task<string>> _getStringAsync;

    public FeedHttpTextFetcher(Func<string, CancellationToken, Task<string>> getStringAsync)
    {
        _getStringAsync = getStringAsync ?? throw new ArgumentNullException(nameof(getStringAsync));
    }

    public async Task<FeedHttpReply> FetchAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var outer = cancellationToken;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) timeoutCts.CancelAfter(timeout);
        var requestToken = timeoutCts.Token;
        try
        {
            var json = await _getStringAsync(url, requestToken).ConfigureAwait(false);
            return FeedHttpReply.Ok(json);
        }
        catch (HttpRequestException hre) when (hre.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return FeedHttpReply.NotFound;
        }
        catch (HttpRequestException)
        {
            return FeedHttpReply.HttpError;
        }
        catch (OperationCanceledException) when (outer.IsCancellationRequested)
        {
            return FeedHttpReply.Cancelled;
        }
        catch (OperationCanceledException)
        {
            return FeedHttpReply.Timeout;
        }
        catch
        {
            return FeedHttpReply.NetworkError;
        }
    }
}

/// <summary>一次镜像/raw HTTP 拉取的结果分类(超时/5xx/网络失败都属于未知失败,不当成文件不存在)。</summary>
public enum FeedHttpReplyKind
{
    Success,
    NotFound,
    Timeout,
    HttpError,
    NetworkError,
    Cancelled,
}

/// <summary>镜像源 HTTP 结果:只有 Success 带正文,NotFound 才是端点明确 404。</summary>
public readonly record struct FeedHttpReply(FeedHttpReplyKind Kind, string? Body)
{
    public static FeedHttpReply Ok(string? body) => new(FeedHttpReplyKind.Success, body);
    public static FeedHttpReply NotFound { get; } = new(FeedHttpReplyKind.NotFound, null);
    public static FeedHttpReply Timeout { get; } = new(FeedHttpReplyKind.Timeout, null);
    public static FeedHttpReply HttpError { get; } = new(FeedHttpReplyKind.HttpError, null);
    public static FeedHttpReply NetworkError { get; } = new(FeedHttpReplyKind.NetworkError, null);
    public static FeedHttpReply Cancelled { get; } = new(FeedHttpReplyKind.Cancelled, null);
}

/// <summary>GitHub API Contents 通道的结果分类(由现有 AdFetcher 条件请求实现返回)。</summary>
public enum FeedApiOutcomeKind
{
    Content,
    NotModified,
    NotFound,
    Skipped,
    Failed,
}

public readonly record struct FeedApiOutcome(FeedApiOutcomeKind Kind, string? Body)
{
    public bool HasContent => (Kind is FeedApiOutcomeKind.Content or FeedApiOutcomeKind.NotModified)
                              && !string.IsNullOrEmpty(Body);

    public static FeedApiOutcome Content(string? body) => new(FeedApiOutcomeKind.Content, body);
    public static FeedApiOutcome NotModified(string? body) => new(FeedApiOutcomeKind.NotModified, body);
    public static FeedApiOutcome NotFound { get; } = new(FeedApiOutcomeKind.NotFound, null);
    public static FeedApiOutcome Skipped { get; } = new(FeedApiOutcomeKind.Skipped, null);
    public static FeedApiOutcome Failed { get; } = new(FeedApiOutcomeKind.Failed, null);
}

/// <summary>缺失边界的证据强度:只有权威 API 404、或无失败冲突的独立多源一致才允许破坏性缩减;
/// 仅一个健康源 404(其余源冷却/不可用)只能用于无损补全(不缩短真实已发布基线)。</summary>
public enum FeedMissingEvidence
{
    None,
    AuthoritativeApi,
    MultiSourceConsensus,
    SingleSourceUnconfirmed,
    /// <summary>有 404 边界候选但同时存在失败冲突(镜像超时/5xx/网络失败,或本轮前序 API 真实失败):
    /// 不能删减旧列表/缓存/指纹,只允许在不缩减真实发布基线时用于无损补全。</summary>
    ConflictUnconfirmed,
}

public enum FeedFileOutcomeKind
{
    Content,
    ConfirmedMissing,
    /// <summary>存在 404 边界候选但不具备确证缩减资格(只可能做无损补全,由轮次策略结合真实基线决定)。</summary>
    UnconfirmedMissing,
    UnknownFailure,
    Cancelled,
    TimedOut,
}

/// <summary>单个编号文件的拉取结论。ConfirmedMissing 携带证据强度,未知失败绝不冒充缺失。</summary>
public sealed record FeedFileOutcome(
    FeedFileOutcomeKind Kind,
    string? Body,
    string? SucceededUrl,
    bool UsedApi,
    FeedMissingEvidence MissingEvidence = FeedMissingEvidence.None)
{
    public static FeedFileOutcome Content(string body, string? url, bool usedApi)
        => new(FeedFileOutcomeKind.Content, body, url, usedApi);
    public static FeedFileOutcome ConfirmedMissingFrom(FeedMissingEvidence evidence)
        => new(FeedFileOutcomeKind.ConfirmedMissing, null, null, false, evidence);
    public static FeedFileOutcome UnconfirmedMissingFrom(FeedMissingEvidence evidence)
        => new(FeedFileOutcomeKind.UnconfirmedMissing, null, null, false, evidence);
    public static FeedFileOutcome UnknownFailure { get; }
        = new(FeedFileOutcomeKind.UnknownFailure, null, null, false);
    public static FeedFileOutcome Cancelled { get; }
        = new(FeedFileOutcomeKind.Cancelled, null, null, false);
    public static FeedFileOutcome TimedOut { get; }
        = new(FeedFileOutcomeKind.TimedOut, null, null, false);
}

/// <summary>单轮拉取共享状态:首个 API 不可用后,同轮后续文件不再重复打 API(直接走镜像);
/// 同时保留"前序文件 API 实际失败(Failed)"与"预算跳过/冷却(Skipped)"的区别:
/// 前者是失败冲突,后续镜像 404 不能升级为确证缩减,只允许无损补全;后者不构成失败冲突。</summary>
public sealed class FeedRoundState
{
    private int _apiBlocked;
    private int _apiFailed;

    public bool ApiBlocked => Volatile.Read(ref _apiBlocked) != 0;

    /// <summary>本轮前序文件是否真的发生过 API Failed(超时/5xx/异常),区别于 Skipped(预算/冷却)。</summary>
    public bool ApiFailedInRound => Volatile.Read(ref _apiFailed) != 0;

    public void MarkApiBlocked() => Volatile.Write(ref _apiBlocked, 1);
    public void MarkApiSkipped() => Volatile.Write(ref _apiBlocked, 1);

    public void MarkApiFailed()
    {
        Volatile.Write(ref _apiFailed, 1);
        Volatile.Write(ref _apiBlocked, 1);
    }

    public void ResetApiBlocked()
    {
        Volatile.Write(ref _apiBlocked, 0);
        Volatile.Write(ref _apiFailed, 0);
    }
}

/// <summary>
/// 镜像源健康度与偏好(线程安全;时钟由调用方传入 ⇒ 可用可控时钟单测)。
/// · 超时/5xx/网络失败 → 该 host 进入冷却(默认 10 分钟),同轮/冷却期内不再反复等它;
/// · 成功 → 记为最近健康源并排到候选首位;404 是可达响应,只清失败标记不记偏好;
/// · 冷却到期自动恢复(完整恢复路径)。
/// 只做"健康排序/跳过",不承诺任何网络结果一定是缺失。
/// </summary>
public sealed class FeedHostHealth
{
    private readonly object _gate = new();
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _failureCooldown;
    private readonly Dictionary<string, DateTime> _failedUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private string _preferredHost = "";

    public FeedHostHealth(Func<DateTime>? utcNow = null, TimeSpan? failureCooldown = null, string? preferredHost = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _failureCooldown = failureCooldown is { } c && c > TimeSpan.Zero ? c : TimeSpan.FromMinutes(10);
        // 从持久化恢复的偏好 host 只作为"候选 URL 内的排序倾向":OrderUrls 只会在本轮实际传入的
        // 允许镜像 URL 列表里命中它,不会凭该字符串发起任何列表外请求(无需信任磁盘内容)。
        string initial = (preferredHost ?? "").Trim().ToLowerInvariant();
        _preferredHost = initial.Length is > 0 and < 64 ? initial : "";
    }

    public TimeSpan FailureCooldown => _failureCooldown;

    public string PreferredHost
    {
        get { lock (_gate) return _preferredHost; }
    }

    public bool IsHealthy(string? url, DateTime utcNow)
    {
        string host = AdMirror.HostOf(url);
        if (host.Length == 0) return false;
        lock (_gate)
        {
            return !_failedUntilUtc.TryGetValue(host, out var until) || utcNow >= until;
        }
    }

    /// <summary>过滤掉冷却中的 host,其余按"最近成功健康源优先、原顺序次之"排序(每 host 只保留首个 URL)。</summary>
    public IReadOnlyList<string> OrderUrls(IEnumerable<string>? urls, DateTime utcNow)
    {
        var valid = new List<string>();
        if (urls is null) return valid;
        lock (_gate)
        {
            var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in urls)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string url = raw.Trim();
                string host = AdMirror.HostOf(url);
                if (host.Length == 0 || !seenHosts.Add(host)) continue;
                if (_failedUntilUtc.TryGetValue(host, out var until) && utcNow < until) continue;
                valid.Add(url);
            }
            if (valid.Count <= 1 || string.IsNullOrEmpty(_preferredHost)) return valid;
            int idx = -1;
            for (int i = 0; i < valid.Count; i++)
            {
                if (string.Equals(AdMirror.HostOf(valid[i]), _preferredHost, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            if (idx > 0)
            {
                string winner = valid[idx];
                valid.RemoveAt(idx);
                valid.Insert(0, winner);
            }
            return valid;
        }
    }

    public void ReportSuccess(string? url, DateTime utcNow)
    {
        string host = AdMirror.HostOf(url);
        if (host.Length == 0) return;
        lock (_gate)
        {
            _failedUntilUtc.Remove(host);
            _preferredHost = host;
        }
    }

    /// <summary>404 说明该源可达,清掉旧的网络失败冷却,但不改变"最近成功源"偏好。</summary>
    public void ReportReachable(string? url, DateTime utcNow)
    {
        string host = AdMirror.HostOf(url);
        if (host.Length == 0) return;
        lock (_gate) _failedUntilUtc.Remove(host);
    }

    public void ReportFailure(string? url, DateTime utcNow)
    {
        string host = AdMirror.HostOf(url);
        if (host.Length == 0) return;
        lock (_gate) _failedUntilUtc[host] = utcNow + _failureCooldown;
    }

    public DateTime Now() => _utcNow();
}

/// <summary>
/// 单个编号文件的拉取引擎:
///   ① API(若未在本轮被判定不可用) → 404 直接确证缺失;内容/304 直接成功;失败/预算跳过/冷却则本轮后续跳过 API;
///   ② 镜像源按 <see cref="FeedHostHealth"/> 排序并跳过已知冷却源,所有单请求都受
///      <see cref="PerRequestTimeout"/> 约束(由传输层执行/分类);
///   ③ 任一镜像 404 但其他镜像超时/5xx/网络失败 → 未知失败,绝不当作文件不存在;
///      只有 API 404(权威)、独立多源一致 404 且无失败冲突(可确证缩减)、或单健康源 404(仅无损补全,
///      供上层按真实发布基线判是否允许收尾)才返回缺失证据,未知失败一律 UnknownFailure。
/// </summary>
public sealed class FeedFileFetcher
{
    public static readonly TimeSpan DefaultPerRequestTimeout = TimeSpan.FromSeconds(7);

    private readonly FeedHostHealth _health;
    private readonly Func<DateTime> _utcNow;

    public FeedFileFetcher(FeedHostHealth? health = null, Func<DateTime>? utcNow = null, TimeSpan? perRequestTimeout = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _health = health ?? new FeedHostHealth(_utcNow, TimeSpan.FromMinutes(10));
        PerRequestTimeout = perRequestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultPerRequestTimeout;
    }

    public TimeSpan PerRequestTimeout { get; }
    public FeedHostHealth Health => _health;
    public Func<DateTime> UtcNow => _utcNow;

    public async Task<FeedFileOutcome> FetchAsync(
        IReadOnlyList<string>? mirrorUrls,
        bool allowMirrors,
        FeedRoundState roundState,
        Func<CancellationToken, Task<FeedApiOutcome>> apiFetch,
        Func<string, TimeSpan, CancellationToken, Task<FeedHttpReply>> mirrorFetch,
        Func<bool>? deadlineExpired,
        CancellationToken cancellationToken)
    {
        if (roundState is null) throw new ArgumentNullException(nameof(roundState));
        if (apiFetch is null) throw new ArgumentNullException(nameof(apiFetch));
        if (mirrorFetch is null) throw new ArgumentNullException(nameof(mirrorFetch));

        if (cancellationToken.IsCancellationRequested) return FeedFileOutcome.Cancelled;
        if (deadlineExpired?.Invoke() == true) return FeedFileOutcome.TimedOut;

        bool apiAttemptedUnavailable = false;
        FeedApiOutcomeKind? apiAttemptedKind = null;
        if (!roundState.ApiBlocked)
        {
            FeedApiOutcome api;
            try
            {
                api = await apiFetch(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return FeedFileOutcome.Cancelled;
            }
            catch
            {
                api = FeedApiOutcome.Failed;
            }

            if (api.HasContent)
                return FeedFileOutcome.Content(api.Body!, null, usedApi: true);
            if (api.Kind == FeedApiOutcomeKind.NotFound)
                return FeedFileOutcome.ConfirmedMissingFrom(FeedMissingEvidence.AuthoritativeApi);

            // 预算不足/共享冷却(Skipped)或真实失败(Failed,实现方已记冷却):同轮后续文件跳过 API。
            // 真实 Failed 记为本轮失败冲突,后续即使多镜像一致 404 也不能升级为确证缩减。
            apiAttemptedKind = api.Kind;
            if (api.Kind == FeedApiOutcomeKind.Failed) roundState.MarkApiFailed();
            else roundState.MarkApiSkipped();
            apiAttemptedUnavailable = true;
        }

        if (cancellationToken.IsCancellationRequested) return FeedFileOutcome.Cancelled;
        if (deadlineExpired?.Invoke() == true) return FeedFileOutcome.TimedOut;
        if (!allowMirrors) return FeedFileOutcome.UnknownFailure;

        var ordered = _health.OrderUrls(mirrorUrls, _utcNow());
        bool sawNotFound = false;
        bool sawMirrorFailure = false;
        int notFoundHosts = 0;
        int attempted = 0;

        foreach (var url in ordered)
        {
            if (cancellationToken.IsCancellationRequested) return FeedFileOutcome.Cancelled;
            if (deadlineExpired?.Invoke() == true) return FeedFileOutcome.TimedOut;
            attempted++;

            FeedHttpReply reply;
            try
            {
                reply = await mirrorFetch(url, PerRequestTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return FeedFileOutcome.Cancelled;
            }
            catch (OperationCanceledException)
            {
                reply = FeedHttpReply.Timeout;
            }
            catch
            {
                reply = FeedHttpReply.NetworkError;
            }

            if (reply.Kind == FeedHttpReplyKind.Cancelled)
            {
                if (cancellationToken.IsCancellationRequested) return FeedFileOutcome.Cancelled;
                if (deadlineExpired?.Invoke() == true) return FeedFileOutcome.TimedOut;
                reply = FeedHttpReply.NetworkError;
            }

            var now = _utcNow();
            switch (reply.Kind)
            {
                case FeedHttpReplyKind.Success:
                    if (!string.IsNullOrWhiteSpace(reply.Body))
                    {
                        _health.ReportSuccess(url, now);
                        return FeedFileOutcome.Content(reply.Body!, url, usedApi: false);
                    }
                    _health.ReportFailure(url, now);
                    sawMirrorFailure = true;
                    break;
                case FeedHttpReplyKind.NotFound:
                    _health.ReportReachable(url, now);
                    sawNotFound = true;
                    notFoundHosts++;
                    break;
                default:
                    _health.ReportFailure(url, now);
                    sawMirrorFailure = true;
                    break;
            }
        }

        if (cancellationToken.IsCancellationRequested) return FeedFileOutcome.Cancelled;
        if (deadlineExpired?.Invoke() == true) return FeedFileOutcome.TimedOut;

        // 【口径确定】缺失证据分级:
        //   · API 本轮真实失败 / 本轮前序文件 API 真实失败(失败冲突) / 任一镜像活跃超时/5xx/网络失败:
        //     404 只保留为 UnconfirmedMissing(ConflictUnconfirmed)→ 只能无损补全,绝不确证缩减;
        //   · 无上述失败冲突时:≥2 个独立镜像 host 一致 404 → 多源一致确证(可缩减);
        //     仅 1 个健康镜像 404 → 单源待确认(只能无损补全)。
        //   · API 本轮 Skipped(预算/冷却,非实际失败)不构成失败冲突,独立多源一致仍可确证;
        //     但 API 自己 404 才是权威确证(AuthoritativeApi)。
        if (sawNotFound && attempted > 0)
        {
            bool apiFailureConflict = (apiAttemptedUnavailable && apiAttemptedKind == FeedApiOutcomeKind.Failed)
                                      || roundState.ApiFailedInRound;
            if (sawMirrorFailure || apiFailureConflict)
                return FeedFileOutcome.UnconfirmedMissingFrom(FeedMissingEvidence.ConflictUnconfirmed);
            if (notFoundHosts >= 2)
                return FeedFileOutcome.ConfirmedMissingFrom(FeedMissingEvidence.MultiSourceConsensus);
            if (notFoundHosts == 1)
                return FeedFileOutcome.ConfirmedMissingFrom(FeedMissingEvidence.SingleSourceUnconfirmed);
        }

        return FeedFileOutcome.UnknownFailure;
    }
}

public sealed record FeedFetchedEntry(int Index, FeedFileOutcome Outcome);

public sealed class FeedNumberedRoundResult
{
    public FeedNumberedRoundResult(
        IReadOnlyList<FeedFetchedEntry> items,
        bool complete,
        bool timedOutOrCancelled,
        bool sawUnknownFailure,
        bool confirmedMissing,
        FeedMissingEvidence missingEvidence = FeedMissingEvidence.None)
    {
        Items = items;
        Complete = complete;
        TimedOutOrCancelled = timedOutOrCancelled;
        SawUnknownFailure = sawUnknownFailure;
        ConfirmedMissing = confirmedMissing;
        MissingEvidence = missingEvidence;
    }

    public IReadOnlyList<FeedFetchedEntry> Items { get; }
    public bool Complete { get; }
    public bool TimedOutOrCancelled { get; }
    public bool SawUnknownFailure { get; }
    public bool ConfirmedMissing { get; }
    public FeedMissingEvidence MissingEvidence { get; }
}

public sealed class FeedAdRoundResult
{
    public FeedAdRoundResult(
        IReadOnlyDictionary<int, string> contents,
        bool complete,
        bool timedOutOrCancelled,
        bool sawUnknownFailure,
        int firstMissingIndex,
        int roundsRun,
        FeedMissingEvidence missingEvidence = FeedMissingEvidence.None)
    {
        Contents = contents;
        Complete = complete;
        TimedOutOrCancelled = timedOutOrCancelled;
        SawUnknownFailure = sawUnknownFailure;
        FirstMissingIndex = firstMissingIndex;
        RoundsRun = roundsRun;
        MissingEvidence = missingEvidence;
    }

    public IReadOnlyDictionary<int, string> Contents { get; }
    public bool Complete { get; }
    public bool TimedOutOrCancelled { get; }
    public bool SawUnknownFailure { get; }
    public int FirstMissingIndex { get; }
    public int RoundsRun { get; }
    public FeedMissingEvidence MissingEvidence { get; }
}

/// <summary>
/// 编号自适应 Feed(提示/广告)的轮次编排(纯 Core,可注入时钟/延迟/假 HTTP 传输做行为测试):
/// · 提示:单轮按 1..maxFiles 顺序拉取,超时/取消/非确证失败立即收尾为不完整;
///   只有正常拿到全部或确证缺失边界才 Complete。
/// · 广告:最多 maxRounds 轮,首轮 API+镜像、后续只走 API;完整轮/确证删除可按规则收尾,
///   残缺/未知失败返回不完整供上层拒绝覆盖缓存/指纹;下一轮若无可用 API 通道(冷却/预算耗尽)
///   直接收尾,不再空等 20/40/60 秒。单轮共享预算/健康状态跨文件保留。
/// </summary>
public sealed class FeedNumberedFetcher
{
    private readonly FeedFileFetcher _fileFetcher;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public FeedNumberedFetcher(
        FeedFileFetcher? fileFetcher = null,
        Func<DateTime>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _fileFetcher = fileFetcher ?? new FeedFileFetcher(utcNow: _utcNow);
        _delay = delay ?? ((span, ct) => Task.Delay(span, ct));
    }

    public FeedFileFetcher FileFetcher => _fileFetcher;

    public async Task<FeedNumberedRoundResult> FetchTipsAsync(
        int maxFiles,
        TimeSpan roundTimeout,
        Func<int, IReadOnlyList<string>> mirrorUrlsFor,
        Func<int, CancellationToken, Task<FeedApiOutcome>> apiFetchFor,
        Func<string, TimeSpan, CancellationToken, Task<FeedHttpReply>> mirrorFetch,
        CancellationToken cancellationToken,
        int realPublishedBaseline = 0,
        Func<string, bool>? isPublishable = null)
    {
        if (maxFiles <= 0) throw new ArgumentOutOfRangeException(nameof(maxFiles));
        if (mirrorUrlsFor is null) throw new ArgumentNullException(nameof(mirrorUrlsFor));
        if (apiFetchFor is null) throw new ArgumentNullException(nameof(apiFetchFor));
        if (mirrorFetch is null) throw new ArgumentNullException(nameof(mirrorFetch));

        var items = new List<FeedFetchedEntry>();
        bool timedOutOrCancelled = false;
        bool sawUnknownFailure = false;
        bool confirmedMissing = false;
        FeedMissingEvidence missingEvidence = FeedMissingEvidence.None;
        int publishedAccepted = 0;
        var state = new FeedRoundState();
        var startedAt = _utcNow();
        bool DeadlineExpired()
        {
            if (roundTimeout <= TimeSpan.Zero) return false;
            return _utcNow() - startedAt >= roundTimeout;
        }

        for (int i = 1; i <= maxFiles; i++)
        {
            if (cancellationToken.IsCancellationRequested) { timedOutOrCancelled = true; break; }
            if (DeadlineExpired()) { timedOutOrCancelled = true; break; }

            FeedFileOutcome outcome;
            try
            {
                outcome = await _fileFetcher.FetchAsync(
                    mirrorUrlsFor(i),
                    allowMirrors: true,
                    state,
                    ct => apiFetchFor(i, ct),
                    mirrorFetch,
                    DeadlineExpired,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                timedOutOrCancelled = true;
                break;
            }

            if (outcome.Kind is FeedFileOutcomeKind.Cancelled or FeedFileOutcomeKind.TimedOut)
            {
                timedOutOrCancelled = true;
                items.Add(new FeedFetchedEntry(i, outcome));
                break;
            }
            if (outcome.Kind == FeedFileOutcomeKind.Content)
            {
                items.Add(new FeedFetchedEntry(i, outcome));
                bool publishable = true;
                if (isPublishable is not null)
                {
                    try { publishable = isPublishable(outcome.Body ?? string.Empty); }
                    catch { publishable = false; }
                }
                if (publishable) publishedAccepted++;
                continue;
            }
            if (outcome.Kind is FeedFileOutcomeKind.ConfirmedMissing or FeedFileOutcomeKind.UnconfirmedMissing)
            {
                missingEvidence = outcome.MissingEvidence;
                // 【口径确定】单健康源/存在失败冲突的 404 不能破坏性缩减已有真实列表;只有权威/多源确证
                // 或本次可发布条数>0且不少于真实发布基线(无损补全/增长)才接受该边界。
                if (FeedRoundRules.CanAcceptMissingBoundary(outcome.MissingEvidence, publishedAccepted, realPublishedBaseline))
                {
                    if (outcome.Kind == FeedFileOutcomeKind.ConfirmedMissing) confirmedMissing = true;
                    items.Add(new FeedFetchedEntry(i, outcome));
                    break;
                }
                sawUnknownFailure = true;
                break;
            }

            sawUnknownFailure = true;
            items.Add(new FeedFetchedEntry(i, outcome));
            break;
        }

        bool complete = !timedOutOrCancelled && !sawUnknownFailure;
        return new FeedNumberedRoundResult(
            items, complete, timedOutOrCancelled, sawUnknownFailure, confirmedMissing, missingEvidence);
    }

    public async Task<FeedAdRoundResult> FetchAdsAsync(
        int maxFiles,
        int maxRounds,
        Func<int, IReadOnlyList<string>> mirrorUrlsFor,
        Func<int, CancellationToken, Task<FeedApiOutcome>> apiFetchFor,
        Func<string, TimeSpan, CancellationToken, Task<FeedHttpReply>> mirrorFetch,
        Func<bool> canRetryApi,
        Func<int, string, bool> tryAccept,
        int realPublishedBaseline = 0,
        CancellationToken cancellationToken = default)
    {
        if (maxFiles <= 0) throw new ArgumentOutOfRangeException(nameof(maxFiles));
        if (maxRounds <= 0) throw new ArgumentOutOfRangeException(nameof(maxRounds));
        if (mirrorUrlsFor is null) throw new ArgumentNullException(nameof(mirrorUrlsFor));
        if (apiFetchFor is null) throw new ArgumentNullException(nameof(apiFetchFor));
        if (mirrorFetch is null) throw new ArgumentNullException(nameof(mirrorFetch));
        if (canRetryApi is null) throw new ArgumentNullException(nameof(canRetryApi));
        if (tryAccept is null) throw new ArgumentNullException(nameof(tryAccept));

        var accepted = new Dictionary<int, string>();
        int firstMissing = maxFiles + 1;
        bool timedOutOrCancelled = false;
        bool sawUnknownFailure = false;
        FeedMissingEvidence missingEvidence = FeedMissingEvidence.None;
        int roundsRun = 0;

        bool AllPrefixAccepted()
        {
            for (int i = 1; i < firstMissing; i++)
                if (!accepted.ContainsKey(i)) return false;
            return firstMissing <= maxFiles || accepted.Count == maxFiles;
        }

        for (int round = 1; round <= maxRounds; round++)
        {
            if (cancellationToken.IsCancellationRequested) { timedOutOrCancelled = true; break; }
            if (round > 1 && !canRetryApi()) break;   // 后续轮只有 API 通道;不可用就不空等 20/40/60 秒

            roundsRun = round;
            bool allowMirrors = round == 1;
            bool roundClean = true;
            var state = new FeedRoundState();

            for (int i = 1; i <= maxFiles; i++)
            {
                if (cancellationToken.IsCancellationRequested) { timedOutOrCancelled = true; break; }
                if (i >= firstMissing) break;
                if (accepted.ContainsKey(i)) continue;
                if (round > 1 && !canRetryApi()) { roundClean = false; break; }
                if (!allowMirrors && state.ApiBlocked) { roundClean = false; break; }

                FeedFileOutcome outcome;
                try
                {
                    outcome = await _fileFetcher.FetchAsync(
                        mirrorUrlsFor(i),
                        allowMirrors,
                        state,
                        ct => apiFetchFor(i, ct),
                        mirrorFetch,
                        null,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    timedOutOrCancelled = true;
                    break;
                }

                if (outcome.Kind is FeedFileOutcomeKind.Cancelled or FeedFileOutcomeKind.TimedOut)
                {
                    timedOutOrCancelled = true;
                    break;
                }
                if (outcome.Kind == FeedFileOutcomeKind.Content)
                {
                    string body = outcome.Body ?? "";
                    if (string.IsNullOrWhiteSpace(body) || !tryAccept(i, body))
                    {
                        roundClean = false;
                        sawUnknownFailure = true;
                        continue;
                    }
                    accepted[i] = body;
                    continue;
                }
                if (outcome.Kind is FeedFileOutcomeKind.ConfirmedMissing or FeedFileOutcomeKind.UnconfirmedMissing)
                {
                    missingEvidence = outcome.MissingEvidence;
                    if (!FeedRoundRules.CanAcceptMissingBoundary(outcome.MissingEvidence, accepted.Count, realPublishedBaseline))
                    {
                        // 单健康源 404 或失败冲突下的 404 不足以把已有更多真实列表(旧 5 张只到第 3 条等)破坏性缩短:
                        // 视为本轮未知失败,不设 firstMissing、不完整收尾,旧列表/缓存/指纹原样保留。
                        roundClean = false;
                        sawUnknownFailure = true;
                        break;
                    }
                    firstMissing = i;
                    break;
                }

                roundClean = false;
                sawUnknownFailure = true;
                // 后续轮只剩 API:本轮已判定 API 不可用后不再无意义扫剩余编号。
                if (!allowMirrors && state.ApiBlocked) break;
            }

            if (timedOutOrCancelled) break;
            if (AllPrefixAccepted()) break;
            if (round >= maxRounds) break;
            if (!canRetryApi()) break;   // 【回归】API 冷却/预算耗尽 → 下一轮无通道,直接收尾不等 20s
            if (roundClean) break;

            var wait = TimeSpan.FromSeconds(20 * round);
            try
            {
                await _delay(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                timedOutOrCancelled = true;
                break;
            }
        }

        bool complete = !timedOutOrCancelled && AllPrefixAccepted();
        return new FeedAdRoundResult(
            new Dictionary<int, string>(accepted),
            complete,
            timedOutOrCancelled,
            sawUnknownFailure,
            firstMissing,
            roundsRun,
            missingEvidence);
    }
}

/// <summary>轮询互斥闸门:前一次刷新还在途时,重叠的轮询直接跳过,避免并发重复打网络/重复改 UI 列表。</summary>
public sealed class FeedRefreshGate
{
    private int _busy;
    public bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;
    public void Exit() => Interlocked.Exchange(ref _busy, 0);
}
