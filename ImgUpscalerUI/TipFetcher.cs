using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ALHPro;

/// <summary>
/// 「状态栏常驻提示」数据源:拉取仓库 hint/ 目录下的独立提示文件 hint1.json~hint5.json(作者编辑后 push,用户端轮询到即更新)。
/// 与 AdFetcher 思路一致,但是独立文件夹(hint/)、独立上传、独立轮播,互不影响。
/// 每个文件定义一条纯文本提示 {text, color, link};text 为文案,color 为文字颜色(hex,#RRGGBB 或 #AARRGGBB),link 可选(点击跳转)。
/// 客户端本地每 30 秒轮播下一条(不联网),网络只在启动/每 10 分钟拉一次缓存。
/// 提示为【常驻】:显示在底部状态栏最右侧,不可删除;失败(无网/超时/JSON 异常)一律静默,单文件 404/损坏跳过,
/// 全坏才隐藏(通常用内置默认兜底,保证启动即有内容)。
/// </summary>
public static class TipFetcher
{
    /// <summary>提示文件前缀:hint1.json、hint2.json、hint3.json……(自适应:从 hint1 开始,直到某个文件不存在才停,最多 20 个)。
    /// 作者以后想加提示,只要在 hint/ 目录新建 hintN.json 并上传即可,无需改代码或发版。</summary>
    private const string TipFilePrefix = "hint";

    /// <summary>轮询间隔:10 分钟(作者改完 push,用户侧最长 10 分钟看到新内容)。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(10);

    /// <summary>轮播间隔:每 30 秒换下一条提示(本地轮播,不联网)。</summary>
    public static readonly TimeSpan RotateInterval = TimeSpan.FromSeconds(30);

    /// <summary>最近一次缓存到的提示数组(线程安全);启动即有默认本地兜底,网络拉取成功后再替换。</summary>
    public static volatile TipInfo[] Latest = DefaultTips();

    /// <summary>真实发布过的完整提示条数(内置 1 条默认占位不算):单健康源 404 只能无损补全,
    /// 少于该基线的中途截断必须拒绝,避免旧 15 条被残轮 2 条覆盖;确证缩减提交后随之下调。</summary>
    private static int _realPublishedTipCount;

    /// <summary>默认本地兜底提示(启动立即显示,避免首次进软件无提示;网络拉取成功后覆盖)。</summary>
    private static TipInfo[] DefaultTips() => new[]
    {
        new TipInfo
        {
            Text = "素材处理全程在本地完成,不上传你的文件",
            Color = "#7BD88F",
        },
    };

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>【回归修复】整轮提示拉取的总时限:足够覆盖"API+首个死镜像各超时 7 秒后,
    /// 健康备用源 1 秒/条拉完 15 条(≈29 秒)"的慢网完整更新,同时仍是有界的一轮;
    /// 到点即收尾,本轮不完整不提交,下次轮询再试。</summary>
    internal static readonly TimeSpan RoundFetchTimeout = TimeSpan.FromSeconds(60);

    /// <summary>轮询互斥:上一轮 RefreshAsync 在途时,重叠轮询直接跳过(不并发重复拉取/重排提示)。</summary>
    private static readonly AlhPro.Core.FeedRefreshGate _refreshGate = new();

    /// <summary>启动时一次性拉取(失败/半截轮静默,保留旧缓存或默认提示)。</summary>
    public static async Task RefreshAsync()
    {
        if (!_refreshGate.TryEnter()) return;
        try
        {
            var (tips, complete) = await FetchAllDetailedAsync().ConfigureAwait(false);
            // 【回归修复】只有完整一轮(正常枚举到缺失编号/上限、没有超时取消或非 404 失败)才替换 Latest;
            // 半截的超时/断网轮次绝不能把已显示/已缓存的提示列表缩水成前面几条。
            if (AlhPro.Core.FeedRoundRules.ShouldCommitTipRound(complete, tips.Length))
            {
                Latest = tips;
                _realPublishedTipCount = tips.Length;
            }
        }
        finally
        {
            _refreshGate.Exit();
        }
    }

    /// <summary>拉取并解析全部提示文件(自适应:从 hint1 开始,遇到不存在的文件即停,最多 20 个);
    /// 返回有效的提示数组(跳过损坏/空),全失败返回 empty(非 null),由调用方隐藏。</summary>
    public static async Task<TipInfo[]> FetchAllAsync()
        => (await FetchAllDetailedAsync().ConfigureAwait(false)).Tips;

    /// <summary>拉取全部提示并返回这一轮是否完整(正常遇到确证缺失编号或到 20 个上限,且没有超时/取消/未知失败)。
    /// 完整性判据见 <see cref="AlhPro.Core.FeedRoundRules"/>:半截轮不更新 Latest。
    /// 实际网络编排/健康源优先/单请求超时/轮次预算由 Core <see cref="AlhPro.Core.FeedNumberedFetcher"/> 执行。</summary>
    public static async Task<(TipInfo[] Tips, bool Complete)> FetchAllDetailedAsync()
    {
        var result = new System.Collections.Generic.List<TipInfo>();
        bool timedOutOrCancelled = false;
        bool sawNon404Failure = false;
        using var roundCts = new CancellationTokenSource(RoundFetchTimeout);
        var roundToken = roundCts.Token;
        var round = await AdFetcher.SharedNumberedFetcher.FetchTipsAsync(
            maxFiles: 20,
            roundTimeout: RoundFetchTimeout,
            mirrorUrlsFor: i => TipMirrorUrls($"{TipFilePrefix}{i}.json"),
            apiFetchFor: (i, ct) => FetchHintApiOutcomeAsync($"{TipFilePrefix}{i}.json", ct),
            mirrorFetch: FetchTipMirrorTextAsync,
            cancellationToken: roundToken,
            realPublishedBaseline: _realPublishedTipCount,
            isPublishable: IsPublishableTipBody).ConfigureAwait(false);

        if (round.TimedOutOrCancelled) timedOutOrCancelled = true;
        if (round.SawUnknownFailure) sawNon404Failure = true;
        foreach (var entry in round.Items)
        {
            var json = entry.Outcome.Body;
            if (json is null) break;   // 确证缺失边界:该编号文件不存在 → 正常停止
            if (string.IsNullOrWhiteSpace(json)) continue;
            var tip = ParseTip(json);
            // 【2026-11-14】只给旧版本看的提示:装到该版本(或更新)之后就不再出现。
            // 起因:用户装到最新的 1.4.9,状态栏还在转「旧版本遇到的问题已在最新版修正,建议更新」
            // —— 明明是给老用户的劝升级文案,新用户不该看到。作者在提示文件里写 "onlyForOlderThan": "1.4.9" 即可。
            if (tip is not null && !AlhPro.Core.UpdateTag.AppliesTo(tip.OnlyForOlderThan, UpdateChecker.CurrentVersion))
            {
                AppLogger.Info($"[提示] 跳过「{tip.Text}」:只给 {tip.OnlyForOlderThan} 之前的版本看,当前已是 {UpdateChecker.CurrentVersion}");
                continue;
            }
            if (tip is not null) result.Add(tip);
        }
        bool complete = AlhPro.Core.FeedRoundRules.IsTipRoundComplete(timedOutOrCancelled, sawNon404Failure);
        if (timedOutOrCancelled || roundToken.IsCancellationRequested)
            AppLogger.Info($"[提示] 本轮拉取达到 {RoundFetchTimeout.TotalSeconds:0} 秒总时限/被取消,本轮不完整,保留原提示列表,下次轮询再试");
        if (result.Count == 0) AppLogger.Info("[提示] 全部提示文件拉取失败/为空(静默隐藏)");
        return (result.ToArray(), complete);
    }

    /// <summary>拉取单个提示文件原文。【2026-09-17】与广告同一套取数策略:
    /// ① 先走 GitHub API Contents(本机唯一被网关放行的通道)→ ② jsDelivr → ③ gh-proxy → ④ ghproxy → ⑤ raw。
    /// 文件确实不存在→ 仅 API 确证 404 或镜像一致确证才返回 null(供调用方停止自适应拉取);
    /// 未知失败返回空串(不完整轮不可当真)。
    /// 【审查 B6】每轮都受整轮取消令牌约束(到总时限即停);API 通道与广告共用冷却/小时预算
    /// (AdFetcher.FetchViaApiConditionalAsync 内部检查),首个 API 失败后同轮其余文件自动跳过 API。</summary>
    private static async Task<string?> FetchFileRawAsync(string file, CancellationToken cancellationToken)
    {
        var outcome = await FetchTipFileAsync(file, new AlhPro.Core.FeedRoundState(), cancellationToken).ConfigureAwait(false);
        if (outcome.Kind == AlhPro.Core.FeedFileOutcomeKind.ConfirmedMissing) return null;
        if (outcome.Kind == AlhPro.Core.FeedFileOutcomeKind.Content) return outcome.Body ?? string.Empty;
        return string.Empty;
    }

    /// <summary>生产 HTTP 文本适配器(放在约定契约切片内:真实调用仍然经过 AdFetcher.Http.GetStringAsync,
    /// 单请求超时/分类/取消由 Core FeedHttpTextFetcher 统一实现,行为测试可用同一适配器注入可控 HTTP)。</summary>
    private static readonly AlhPro.Core.FeedHttpTextFetcher _tipMirrorHttp =
        new((url, cancellationToken) => AdFetcher.Http.GetStringAsync(url, cancellationToken));

    private static async Task<AlhPro.Core.FeedFileOutcome> FetchTipFileAsync(
        string file, AlhPro.Core.FeedRoundState state, CancellationToken cancellationToken)
    {
        return await AdFetcher.SharedFeedFileFetcher.FetchAsync(
            TipMirrorUrls(file),
            allowMirrors: true,
            state,
            ct => FetchHintApiOutcomeAsync(file, ct),
            FetchTipMirrorTextAsync,
            deadlineExpired: null,
            cancellationToken).ConfigureAwait(false);
    }

    private static string[] TipMirrorUrls(string file)
        => AlhPro.Core.FeedMirrorCatalog.ForHintFile(file);

    /// <summary>这条提示最终是否真的可发布(可解析且当前版本未被 onlyForOlderThan 门槛过滤);
    /// 发布基线按过滤后的真实展示条数算,避免把版本门槛过滤误判成缩减/增长。</summary>
    private static bool IsPublishableTipBody(string json)
    {
        var tip = ParseTip(json);
        return tip is not null
            && AlhPro.Core.UpdateTag.AppliesTo(tip.OnlyForOlderThan, UpdateChecker.CurrentVersion);
    }

    private static async Task<AlhPro.Core.FeedApiOutcome> FetchHintApiOutcomeAsync(string file, CancellationToken cancellationToken)
    {
        var viaApi = await AdFetcher.FetchViaApiConditionalAsync("hint", file, cancellationToken).ConfigureAwait(false);
        if (viaApi.Status == AdFetcher.ApiFetchStatus.NotFound) return AlhPro.Core.FeedApiOutcome.NotFound;
        if (viaApi.HasContent)
            return viaApi.Status == AdFetcher.ApiFetchStatus.NotModified
                ? AlhPro.Core.FeedApiOutcome.NotModified(viaApi.Body)
                : AlhPro.Core.FeedApiOutcome.Content(viaApi.Body);
        return viaApi.Status == AdFetcher.ApiFetchStatus.Skipped
            ? AlhPro.Core.FeedApiOutcome.Skipped
            : AlhPro.Core.FeedApiOutcome.Failed;
    }

    /// <summary>提示镜像 raw 文本拉取:复用 Core 生产 HTTP 适配器(单请求有界超时 + 明确分类
    /// 404/超时/5xx/网络失败/取消);成功时记住健康 host 供下一轮优先。任何"不确定"都不会被上层当成缺失。</summary>
    private static async Task<AlhPro.Core.FeedHttpReply> FetchTipMirrorTextAsync(
        string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var reply = await _tipMirrorHttp.FetchAsync(url, timeout, cancellationToken).ConfigureAwait(false);
        if (reply.Kind == AlhPro.Core.FeedHttpReplyKind.Success && !string.IsNullOrWhiteSpace(reply.Body))
            AdFetcher.RememberChannelUrl(url);
        return reply;
    }
    /// <summary>解析单个提示文件;字段缺失/异常返回 null。</summary>
    public static TipInfo? ParseTip(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 顶层直接就是一条提示(hint1.json 形如 {text,color,link});兼容旧式把提示放在 "hint" 键下。
            var el = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("hint", out var hintEl)
                ? hintEl : root;
            var tip = new TipInfo
            {
                Text = GetString(el, "text"),
                Color = GetString(el, "color"),
                Link = GetString(el, "link"),
                OnlyForOlderThan = GetString(el, "onlyForOlderThan"),
            };
            if (string.IsNullOrWhiteSpace(tip.Text)) return null;   // 无文案视为无效
            return tip;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>一条状态栏常驻提示(color 可空=用默认醒目色;link 可空=不可点击)。</summary>
public sealed class TipInfo
{
    public string? Text { get; set; }
    public string? Color { get; set; }
    public string? Link { get; set; }
    /// <summary>只给这个版本之前的用户看(如 "1.4.9"):装到 1.4.9 或更新就不再出现。空=所有版本都显示。</summary>
    public string? OnlyForOlderThan { get; set; }
}
