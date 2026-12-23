using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;

namespace ALHPro;

/// <summary>
/// 「广告」动态区数据源:拉取仓库 ad/ 目录下的 5 个独立广告文件 ad1.json~ad5.json(作者编辑后 push,用户端轮询到即更新)。
/// 复用 UpdateChecker 的多端点(官方 raw + 国内镜像)与 5 秒超时/静默策略。
/// 每个文件定义一张卡 {title,text,image,link,linkText};image 可空(无图则纯文字卡)。
/// 客户端本地每 30 秒轮播下一张(不联网),网络只在启动/每 10 分钟拉一次。
/// 【2026-10-17 用户要求】拉到的那一份**落本地缓存**(%LOCALAPPDATA%\ALHPro\ads\,见 <see cref="AdCache"/>)。
/// 启动先读缓存立刻显示上次的广告,再联网检测有没有更新 —— 不再"先摆内置兜底卡、等网络"。
/// 失败(无网/超时/JSON 异常)一律静默:单文件 404/损坏跳过,全坏则隐藏整个区域,不打扰用户。
/// </summary>
public static class AdFetcher
{
    /// <summary>广告文件前缀:ad1.json、ad2.json、ad3.json……(自适应:从 ad1 开始,直到某个文件不存在才停,最多 20 个)。
    /// 作者以后想加广告,只要在 ad/ 目录新建 adN.json 并上传即可,无需改代码或发版。</summary>
    private const string AdFilePrefix = "ad";

    /// <summary>轮询间隔:10 分钟(作者改完 push,用户侧最长 10 分钟看到新内容)。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(10);

    /// <summary>轮播间隔:每 30 秒换下一张广告卡(本地轮播,不联网)。</summary>
    public static readonly TimeSpan RotateInterval = TimeSpan.FromSeconds(30);

    /// <summary>把直连 GitHub 的 URL 转成国内可达镜像;非 GitHub raw 域名原样返回。
    /// 解决国内 raw.githubusercontent.com 常被墙/超时。镜像列表见以下 :GitHub 加速镜像。</summary>
    public static string ToMirrorUrl(string url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            if (!url.Contains("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)) return url;
            return "https://gh-proxy.com/" + url;
        }
        catch { return url; }
    }

    /// <summary>把 GitHub raw URL 转成多个国内可达镜像 URL(供图片加载做多镜像回退)。
    /// 实现在 <see cref="AdMirror.MirrorsFor"/> —— 纯逻辑、可单测。
    /// 【2026-10-04 修】原实现在这里手写,jsDelivr 那条拼成了 <c>@main/ad/ad/img4.jpg</c>(多一层 ad/)→ 永远 404。
    /// raw.githubusercontent.com 国内直连常被墙/超时,不放在首选;jsDelivr 实测最稳,排最前。</summary>
    public static System.Collections.Generic.IEnumerable<string> ToMirrorUrls(string url) => AdMirror.MirrorsFor(url);

    /// <summary>最近一次拿到的广告卡数组(线程安全);启动先由 <see cref="LoadCachedAds"/> 换成"上次成功拉到的那份"
    /// (本地读不到才留下面两张内置兜底卡),网络拉取成功后再替换。</summary>
    public static volatile AdInfo[] Latest = DefaultAds();

    /// <summary>界面当前这条列表的"张数下限"(本地缓存的张数 / 上一轮完整结果的张数)。
    /// 渐进发布时不许发比它更短的列表:半截的一轮(某几个文件这轮没拉到)不该把一整排广告顶少。
    /// 【回归修复】无本地缓存时 Latest 是内置 2 张默认卡,基线必须同步初始化为 2:
    /// 旧实现留 0 会让首轮残缺的 1 张广告覆盖默认 2 张(既缩水又不完整)。</summary>
    private static int _adBaselineCount = Latest.Length;

    /// <summary>真实发布过的完整广告张数(默认 2 张内置占位不算;真实缓存/真实发布才更新)。
    /// 单健康源 404 只能用于无损补全(本次条数不少于该基线);真正的下架缩减需 API/多源确证。</summary>
    private static int _adRealPublishedCount;

    /// <summary>默认本地兜底广告(启动立即显示,避免首次进软件无广告;网络拉取成功后覆盖)。</summary>
    private static AdInfo[] DefaultAds() => new[]
    {
        new AdInfo
        {
            Title = "素材处理全程本地,不上传你的文件",
            Text = "图片放大 / 视频补帧 / AI 抠图 / 音频增强,效果全在你电脑上完成,不用上传、不怕泄露。",
            Link = "https://github.com/AlLHHH/ALH-Pro",
            LinkText = "去了解",
        },
        new AdInfo
        {
            Title = "音频增强 & AI 分离",
            Text = "人声伴奏分离、升采样率、去噪,一键出成品。",
            Link = "https://github.com/AlLHHH/ALH-Pro/releases",
            LinkText = "去下载",
        },
    };

    private static readonly HttpClient _http = CreateHttp();

    /// <summary>共享这个已配好 TLS 1.2 / IPv4 的 HttpClient(TipFetcher 复用,避免各写一份、也避免重复追加 User-Agent)。</summary>
    public static HttpClient Http => _http;

    /// <summary>
    /// 【2026-09-17 修】原来每个请求前都调 DefaultRequestHeaders.UserAgent.ParseAdd(),
    /// 拉 20 个广告文件 × 4 个镜像 = 请求头里堆几十个 UserAgent → 请求被服务端拒/超时,
    /// 表现就是"在线广告总是拉取不到、图片永远出不来"。User-Agent 只在建客户端时设一次。
    /// 超时也从 5 秒放宽到 12 秒(国内直连 GitHub raw 经常要 6~10 秒)。
    /// </summary>
    private static HttpClient CreateHttp()
    {
        // 【2026-09-17 真机定位到根因】日志里是
        //   "The SSL connection could not be established / 远程主机强迫关闭了一个现有的连接"
        // = TLS 握手被中间设备重置。原因:本 App 跑在 .NET 8,默认会先尝试 **TLS 1.3**;
        // 而这台机器的网络(以及相当多国内线路)会对 TLS 1.3 握手直接 RST ——
        // 同一个 URL 用 PowerShell(.NET Framework,TLS 1.2)能秒开就是最好的对照。
        // 所以固定用 TLS 1.2 握手;失败则退回默认客户端(不因这一项把广告功能整个弄死)。
        HttpClient c;
        try
        {
            var h = new System.Net.Http.SocketsHttpHandler
            {
                // 【2026-09-17 真机定位】日志:同一秒里 api.github.com 成功、cdn.jsdelivr.net 却是
                // "SSL connection could not be established / 远程主机强迫关闭了一个现有的连接"(TLS 1.2 也无效)。
                // 原因:jsDelivr 的 DNS 先返回 IPv6(2606:4700::…),这条线路 IPv6 通不了 →
                // 握手直接失败;而用 PowerShell 测同一个 URL 秒开 —— 因为它默认走了 IPv4。
                // 所以这里显式只连 IPv4 地址(解析 A 记录 → 自己建 socket)。
                ConnectCallback = async (ctx, ct) =>
                {
                    var addrs = await System.Net.Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
                    System.Net.IPAddress? v4 = null;
                    foreach (var a in addrs)
                        if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) { v4 = a; break; }
                    if (v4 == null) throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
                    var sock = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                        System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                    try { await sock.ConnectAsync(new System.Net.IPEndPoint(v4, ctx.DnsEndPoint.Port), ct).ConfigureAwait(false); }
                    catch { sock.Dispose(); throw; }
                    return new System.Net.Sockets.NetworkStream(sock, ownsSocket: true);
                },
            };
            h.SslOptions.EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12;
            c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(7) };
        }
        catch
        {
            c = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        }
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd($"ALHPro/{UpdateChecker.CurrentVersion}"); } catch { }
        return c;
    }

    /// <summary>图片缓存有效期:同一个文件名超过这段时间就重新下载一次。
    /// 【2026-10-04 修】原来只判断"缓存文件存在且非空"就永远复用 ⇒ 作者替换同名图片后界面一直显示旧图,
    /// 只能等启动时清掉 3 天前的文件。现在:超过有效期重下;广告内容一改立即重下(见 RefreshAsync)。</summary>
    public static readonly TimeSpan ImageCacheTtl = TimeSpan.FromHours(2);

    /// <summary>图片下载失败后的静默期(保留下方原字段注释的语义)。</summary>
    private static readonly TimeSpan ImageRetryCooldown = TimeSpan.FromMinutes(10);

    /// <summary>下载失败后的静默期:这段时间内不再重试同一张图(有旧图就先用旧图),避免离线时每 30 秒各端点轮一遍。
    /// 【审查 B8】UI 渲染、后台预取、Task.Run 可能并发读写同一字典 → 改用 ConcurrentDictionary,别再用裸 Dictionary。</summary>
    private static readonly ConcurrentDictionary<string, DateTime> _imgRetryAfterUtc = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 把广告图取到本地临时文件并返回路径(供 BitmapImage 直接读本地文件,避免网络图加载失败/裂图)。
    /// 【2026-09-17 用户要求:图片也要显示、一条不行换下一条、直到拿到为止】
    /// 顺序:① api.github.com contents(base64 解出字节;这条通道在本机是通的)
    ///       → ② jsDelivr → ③ gh-proxy → ④ ghproxy → ⑤ raw 原地址。
    /// 缓存策略见 <see cref="ImageCacheTtl"/>:过期或广告内容变化就重下,重下失败则退回旧图(不裂图)。
    /// <para>【2026-10-17 <paramref name="preferLocal"/>】只求"先把图显示出来"的调用方(渲染广告卡、后台预取)传 true:
    /// 本地已有旧图就**立刻**返回,刷新丢到后台做(见 <see cref="ScheduleImageRefresh"/>)。
    /// 原来必须先在网上等一轮(最坏 7 秒/端点 × 5 个端点)图才补上来 —— 那正是"打开软件广告图还要等"的观感来源。</para>
    /// </summary>
    public static async Task<string?> FetchImageToTempAsync(string url, bool preferLocal = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var name = AdMirror.CacheFileName(url);
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ALHPro", "ad");
            System.IO.Directory.CreateDirectory(dir);
            var cache = System.IO.Path.Combine(dir, name);

            // 缓存能不能直接用?存在 + 非空 + 写入时间不早于 max(现在 - 有效期, 广告内容上次变化时间)。
            // 后者保证"作者换了同名图片"最多等一个有效期就自动刷新,而不是永远不刷新。
            var minWrite = DateTime.UtcNow - ImageCacheTtl;
            if (_adsChangedAtUtc > minWrite) minWrite = _adsChangedAtUtc;
            bool exists = false; long len = 0; DateTime write = DateTime.MinValue;
            try
            {
                var fi = new System.IO.FileInfo(cache);
                exists = fi.Exists;
                if (exists) { len = fi.Length; write = fi.LastWriteTimeUtc; }
            }
            catch { }
            if (AdMirror.IsCacheReusable(exists, len, write, minWrite)) return cache;

            // 【2026-10-17】本地有旧图、调用方又只求"先显示出来":立刻给旧图,刷新放后台(下一次轮播/重绘就是新图)。
            // 这样"启动先把上次的广告连图一起显示出来"才真的成立(否则图文卡还要等一轮网络才补上图)。
            if (preferLocal && exists && len > 0)
            {
                ScheduleImageRefresh(url, cache);
                return cache;
            }

            // 刚下载失败过 → 静默期内不再重试(有旧图就用旧图,不裂图也不空转)。
            if (_imgRetryAfterUtc.TryGetValue(cache, out var until) && DateTime.UtcNow < until)
                return exists && len > 0 ? cache : null;

            byte[]? bytes = null;
            // ① GitHub API Contents(有额度时最稳的一条路)。【2026-10-04】API 已在冷却期(403 限流/被墙)就跳过它,
            // 直接走镜像 —— 别为了几张图再把"60 次/小时"的额度花掉,那是"检查更新"也要用的。
            if (TryReserveApiCall())
            {
                try
                {
                    var api = $"https://api.github.com/repos/AlLHHH/ALH-Pro/contents/ad/{name}";
                    var body = await _http.GetStringAsync(api).ConfigureAwait(false);
                    var b64 = ExtractBase64Content(body);
                    if (b64 is not null) { bytes = Convert.FromBase64String(b64); RememberChannel(api); }
                    else MarkApiCooldown();
                }
                catch
                {
                    MarkApiCooldown();   // 403/超时/被墙 → 与 JSON 通道共用冷却
                }
            }
            // ②~⑤ 镜像(上一轮用通的通道排最前,免得每张图都先等死通道超时)
            if (bytes is not { Length: > 0 })
            {
                foreach (var u in AdMirror.PreferHost(ToMirrorUrls(url), _preferredHost))
                {
                    try
                    {
                        var b = await _http.GetByteArrayAsync(u).ConfigureAwait(false);
                        if (b is { Length: > 0 }) { bytes = b; RememberChannel(u); break; }
                    }
                    catch { }
                }
            }
            if (bytes is not { Length: > 0 })
            {
                _imgRetryAfterUtc[cache] = DateTime.UtcNow + ImageRetryCooldown;
                return exists && len > 0 ? cache : null;   // 下载失败:有旧图先用旧图
            }
            _imgRetryAfterUtc.TryRemove(cache, out _);
            // 【审查 B8】缓存写盘改为临时文件 + Flush + 原子替换:UI 读图时不会读到写了一半的 jpg。
            try
            {
                var tmp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var fs = new System.IO.FileStream(tmp, System.IO.FileMode.CreateNew,
                               System.IO.FileAccess.Write, System.IO.FileShare.None))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }
                    System.IO.File.Move(tmp, cache, overwrite: true);
                }
                finally
                {
                    try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
                }
            }
            catch
            {
                // 写盘失败(占用/磁盘满):旧图若还在就继续用旧图,不把半截文件暴露给界面。
                return exists && len > 0 ? cache : null;
            }
            return cache;
        }
        catch { return null; }
    }

    /// <summary>后台补刷一张"已在本地但已过期"的广告图:同一张最多每 10 分钟排一次,失败静默(旧图照用)。
    /// 【2026-10-17】给 <see cref="FetchImageToTempAsync"/> 的 preferLocal 用 —— 先显示旧图不等于不管更新:
    /// 刷到了会直接覆盖缓存文件,之后的轮播/重绘就是新图(作者替换同名图片的场景仍有兜底)。</summary>
    private static void ScheduleImageRefresh(string url, string cache)
    {
        try
        {
            lock (_imgRefreshAtUtc)
            {
                if (_imgRefreshAtUtc.TryGetValue(cache, out var until) && DateTime.UtcNow < until) return;
                _imgRefreshAtUtc[cache] = DateTime.UtcNow + ImageRetryCooldown;
            }
            // 不带 preferLocal:走完整下载路径(下载/写缓存/失败静默都在那条路上)
            _ = Task.Run(async () => { try { await FetchImageToTempAsync(url).ConfigureAwait(false); } catch { } });
        }
        catch { }
    }

    private static readonly System.Collections.Generic.Dictionary<string, DateTime> _imgRefreshAtUtc = new();

    /// <summary>收掉上次异常退出留下的广告图缓存(启动时清一次,避免 %TEMP% 堆积)。
    /// 【2026-10-04】从"清 3 天前"收紧到"清 1 天前":文件名相同的图片本来就可能被替换,缓存留太久只会让人以为改图没生效。
    /// 【2026-10-17】多一个 <paramref name="keepFileNames"/>:广告列表现在跨启动留着(见 <see cref="LoadCachedAds"/>),
    /// 它引用的图**无论多旧都留着** —— 否则下次打开又得联网下图,等于白缓存一场。</summary>
    public static void PruneImageCache(System.Collections.Generic.ISet<string>? keepFileNames = null)
    {
        try
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ALHPro", "ad");
            if (!System.IO.Directory.Exists(dir)) return;
            var cutoff = DateTime.Now - TimeSpan.FromDays(1);
            foreach (var f in System.IO.Directory.EnumerateFiles(dir))
            {
                try
                {
                    if (AdCache.IsImagePrunable(System.IO.Path.GetFileName(f),
                            System.IO.File.GetLastWriteTime(f), cutoff, keepFileNames))
                        System.IO.File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>安全上限:最多探测 ad1..ad20(自适应停止,这里只是兜底)。与本地缓存同一口径(<see cref="AdCache.MaxFiles"/>)。</summary>
    private const int MaxFiles = AdCache.MaxFiles;

    /// <summary>GitHub API Contents 通道(URL 模板,`{0}` = 广告文件名)。它返回的是 base64 包着 JSON,所以单独走
    /// <see cref="FetchViaApiAsync"/> 解析;这里用真实 URL 模板是为了"哪家通道"能统一按 host 认(见 AdMirror.HostOf)。</summary>
    private const string ApiChannel = "https://api.github.com/repos/AlLHHH/ALH-Pro/contents/ad/{0}";

    /// <summary>上次用通的那家通道 host(广告文件与广告图共用),**跨启动记住**。
    /// 【2026-10-04 修「广告等好久都不出现」】冷启动时不必再从"本机必超时的 jsDelivr(7 秒)"开始等:
    /// 真机实测,记住通道后第一条广告文件 0.3 秒就回来(冷启动 8.7 秒)。</summary>
    private static volatile string? _preferredHost = LoadPreferredHost();

    /// <summary>GitHub API Contents 通道暂停使用的截止时刻(UTC)。
    /// 【2026-10-04 定位到的根因之一】一次刷新最多要问 20 个文件,而**未认证** api.github.com 限额只有
    /// 60 次/小时/出口 IP,还和"检查更新"共用 —— 广告把额度吃干后更新检查也一起 403
    /// (诊断日志 2026-10-04 15:44:18 就是 `403 (rate limit exceeded)`;实测 403 后每个文件还得再等
    /// jsDelivr 超时 7 秒 + raw 超时 9 秒,9 个文件就是两分钟)。
    /// 现在 API 一旦失败就冷却:冷却期内一个文件都不问它,优先走镜像,把额度留给更新检查。
    /// 【审查 B6】AdFetcher(广告/广告图)与 TipFetcher(提示)共用这一份冷却与小时预算(锁保护),
    /// 避免 TipFetcher 绕过冷却每 10 分钟再打约 16 次 API(≈96 次/小时,直接超 60 次/小时配额)。</summary>
    private static readonly object _apiGateLock = new();

    /// <summary>API 通道失败后的冷却时长(取轮询间隔:下次轮询时再试一次,通了就继续用它 —— 它是最快的一条)。</summary>
    private static readonly TimeSpan ApiRetryCooldown = TimeSpan.FromMinutes(10);

    /// <summary>共享 GitHub API 的每小时请求预算(匿名限额 60 次/小时,还要给更新检查留余量)。</summary>
    private const int ApiHourlyRequestBudget = 45;

    /// <summary>预算/冷却判据在 Core(纯逻辑可单测):预算用完只是干净跳过,不设置失败冷却;
    /// 条件请求 304(不计 GitHub 配额)与整轮超时取消会退回预约。</summary>
    private static readonly AlhPro.Core.ApiBudgetGate _apiBudget =
        new(ApiHourlyRequestBudget, TimeSpan.FromHours(1), ApiRetryCooldown);

    /// <summary>每个异步调用链最近一次预约的时间戳(供无参 RefundApiCall 兼容旧路径)。</summary>
    private static readonly System.Threading.AsyncLocal<DateTime?> _lastApiReservation = new();

    /// <summary>Core 网络编排(健康源优先/单请求超时/确证缺失/轮次不空等);提示与广告共用同一健康状态。
    /// 初始偏好 host 复用 AdFetcher 持久化的 _preferredHost;Core 只会在本轮实际候选 URL 白名单中命中它。</summary>
    private static readonly AlhPro.Core.FeedHostHealth _feedHostHealth =
        new(() => DateTime.UtcNow, TimeSpan.FromMinutes(10), _preferredHost);

    /// <summary>生产 HTTP 文本适配器(可控测试可走同一 FeedHttpTextFetcher;取消令牌原样传入)。</summary>
    private static readonly AlhPro.Core.FeedHttpTextFetcher _adMirrorHttp =
        new((url, cancellationToken) => _http.GetStringAsync(url, cancellationToken));
    private static readonly AlhPro.Core.FeedFileFetcher _feedFileFetcher =
        new(_feedHostHealth, () => DateTime.UtcNow, AlhPro.Core.FeedFileFetcher.DefaultPerRequestTimeout);
    private static readonly AlhPro.Core.FeedNumberedFetcher _feedNumberedFetcher =
        new(_feedFileFetcher, () => DateTime.UtcNow);
    private static readonly AlhPro.Core.FeedRefreshGate _refreshGate = new();

    internal static AlhPro.Core.FeedFileFetcher SharedFeedFileFetcher => _feedFileFetcher;
    internal static AlhPro.Core.FeedNumberedFetcher SharedNumberedFetcher => _feedNumberedFetcher;

    /// <summary>当前是否处于共享 API 冷却期(冷却期内所有 GitHub API 调用都应跳过,直接走镜像)。</summary>
    internal static bool IsApiInCooldown()
    {
        lock (_apiGateLock) return _apiBudget.IsInCooldown(DateTime.UtcNow);
    }

    /// <summary>预算是否已满(不是失败冷却;仅用于跳过 API 改写走镜像/raw,不惩罚 10 分钟)。</summary>
    internal static bool IsApiBudgetExhausted()
    {
        lock (_apiGateLock) return _apiBudget.IsBudgetExhausted(DateTime.UtcNow);
    }

    /// <summary>在真正发起 GitHub API 请求前调用:冷却中/小时预算用完返回 false;成功则预约一次并返回 true。
    /// 【回归修复】预算耗尽只返回 false 干净跳过(不再写 10 分钟失败冷却);窗口滑出后自动恢复。</summary>
    internal static bool TryReserveApiCall()
    {
        return TryReserveApiCall(out _);
    }

    internal static bool TryReserveApiCall(out DateTime reservedAtUtc)
    {
        lock (_apiGateLock)
        {
            bool ok = _apiBudget.TryReserve(DateTime.UtcNow, out var at);
            reservedAtUtc = at;
            if (ok) _lastApiReservation.Value = at;
            return ok;
        }
    }

    /// <summary>退回一次预约(条件请求 304 不计配额 / 整轮取消超时)。</summary>
    internal static void RefundApiCall(DateTime reservedAtUtc)
    {
        lock (_apiGateLock) _apiBudget.Refund(reservedAtUtc);
        if (_lastApiReservation.Value == reservedAtUtc) _lastApiReservation.Value = null;
    }

    /// <summary>退回当前异步链路最近一次预约(没有则无操作)。</summary>
    internal static void RefundApiCall()
    {
        var at = _lastApiReservation.Value;
        if (at is { } t)
        {
            RefundApiCall(t);
            _lastApiReservation.Value = null;
        }
    }

    /// <summary>记一次共享 API 失败冷却(403/限流/超时/返回不可解析都算),后续所有调用方立即跳过 API。</summary>
    internal static void MarkApiCooldown()
    {
        lock (_apiGateLock) _apiBudget.MarkCooldown(DateTime.UtcNow);
    }

    /// <summary>把"上次用通的通道 host"存在本地(纯文本一行),下次启动直接先试它。</summary>
    private static string AdChannelStateFile => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ALHPro", "ad-channel.txt");

    /// <summary>读上次记住的通道(读不到就 null = 按默认顺序试)。全程 try/catch:这只是提速缓存,不影响任何功能。</summary>
    private static string? LoadPreferredHost()
    {
        try
        {
            var f = AdChannelStateFile;
            if (System.IO.File.Exists(f))
            {
                var s = System.IO.File.ReadAllText(f).Trim();
                if (s.Length is > 0 and < 64) return s;
            }
        }
        catch { }
        return null;
    }

    /// <summary>记住这次用通的通道(只记 host;写文件失败不影响任何功能)。</summary>
    private static void RememberChannel(string? url)
    {
        var host = AdMirror.HostOf(url);
        if (host.Length == 0 || string.Equals(host, _preferredHost, StringComparison.OrdinalIgnoreCase)) return;
        _preferredHost = host;
        try
        {
            var f = AdChannelStateFile;
            var dir = System.IO.Path.GetDirectoryName(f);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(f, host);
        }
        catch { }
    }

    /// <summary>提示/广告镜像拉取成功时也记一下偏好 host(共享健康源偏好,下次启动先试它)。</summary>
    internal static void RememberChannelUrl(string? url) => RememberChannel(url);

    /// <summary>广告列表的本地缓存目录(<c>%LOCALAPPDATA%\ALHPro\ads\</c>)。格式与判据在纯逻辑类 <see cref="AdCache"/>。</summary>
    private static string AdsCacheDir =>
        AdCache.Dir(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>上次成功保存本地缓存的时刻(UTC;读不到就是 MinValue),只用于日志。</summary>
    public static DateTime CacheSavedUtc { get; private set; } = DateTime.MinValue;

    /// <summary>启动时先把**上次成功拉到的那份广告**从本地读回来(同步、极快、全程 try/catch)。
    /// 【2026-10-17 用户要求】「上次刷新成功后缓存在本地,直到下次打开时使用时检测到更新然后再更新广告」:
    /// 原实现每次启动都是两张内置兜底卡先顶着、等一轮网络(本机实测冷启动 8.7 秒,被墙时几分钟),
    /// 现在打开就能看到上次的广告,网络那边只是"检测有没有更新"。
    /// <para>读回来时同步记住内容指纹:这一轮再拉到同样内容就不算"变了",不会被误判成更新而白刷图片缓存。</para>
    /// <returns>true = 读到了(界面可以直接显示真广告)。</returns></summary>
    public static bool LoadCachedAds()
    {
        try
        {
            if (!AlhPro.Core.AdFeedCache.TryLoad(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    out var ads, out var savedUtc)
                || ads.Length == 0) return false;
            Latest = ads;
            _adBaselineCount = ads.Length;
            _adRealPublishedCount = ads.Length;
            _lastAdsFingerprint = AlhPro.Core.AdFeedCache.Fingerprint(ads);
            if (savedUtc != DateTime.MinValue) CacheSavedUtc = savedUtc;
            return true;
        }
        catch { return false; }
    }

    /// <summary>把这一轮**完整**拉到的广告写进本地缓存(残缺的一轮不写,免得把好缓存覆盖成半截)。
    /// 先写 <c>.tmp</c> 再改名:中途断电/被杀也只会留下一个不被读的文件,不会得到半截 JSON。</summary>
    private static void SaveCachedAds(AdInfo[] ads)
    {
        try
        {
            if (!AlhPro.Core.AdFeedCache.TrySave(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    ads, out var savedUtc)) return;
            CacheSavedUtc = savedUtc;
            _adBaselineCount = ads.Length;
            _adRealPublishedCount = ads.Length;
        }
        catch { }
    }

    /// <summary>上一次拿到的广告内容指纹,以及内容发生变化的时刻(UTC)。
    /// 【2026-10-04】作者一改 ad/adN.json(文案或图片地址),指纹就变 → 图片缓存立即失效、下次显示时重新下载,
    /// 不用等缓存有效期,也避免"改了图没反应"。</summary>
    private static string _lastAdsFingerprint = "";
    private static DateTime _adsChangedAtUtc = DateTime.MinValue;

    /// <summary>启动时一次性拉取(失败静默,保留旧缓存)。
    /// <paramref name="onUpdated"/>:每拿到一张新卡就回调一次(界面借此立刻重绘),可空。</summary>
    public static async Task RefreshAsync(Action? onUpdated = null, CancellationToken ct = default)
    {
        if (!_refreshGate.TryEnter()) return;
        try
        {
            // 【2026-10-04 修「广告等好久都不出现」】原实现是"整轮全拉完才 Latest = ads",
            // 于是首屏那两张内置兜底卡要顶到整轮(最坏几分钟)结束才被在线广告换掉。
            // 现在每拿到一张就先发布一次:在线广告一张一张出现,不再等整轮。
            void Publish(AdInfo[] ads)
            {
                if (ads is not { Length: > 0 }) return;
                Latest = ads;
                // 【回归修复】展示基线跟随实际已发布列表:残缺轮把展示从 2 抬到 5 后,基线同步为 5,
                // 下一轮残缺的 2 张会被渐进/收尾两道规则同时挡住,不会退回 2;完整轮可正常缩容。
                _adBaselineCount = ads.Length;
                _adRealPublishedCount = ads.Length;
                try { onUpdated?.Invoke(); } catch { }
            }

            // 【2026-10-17】渐进发布加一道下限:本地缓存/上一轮完整结果有 N 张时,半截的一轮(某个文件这轮没拉到、
            // 只拿到 2 张)不许把界面上那排广告顶少 —— 上一轮的内容先留着,等这一轮完整了再换。
            void PublishProgressive(AdInfo[] ads)
            {
                if (ads is not { Length: > 0 }
                    || !AlhPro.Core.FeedRoundRules.CanPublishAdProgressive(ads.Length, _adBaselineCount)) return;
                Publish(ads);
            }

            var (ads, complete) = await FetchAllDetailedAsync(PublishProgressive, ct).ConfigureAwait(false);
            if (ads is not { Length: > 0 }) return;
            // 【审查 B2】残缺轮不许用更短的列表覆盖界面,也不许更新内容指纹/变更时间:
            // 否则少卡、图片缓存被误判过期,下一轮还会把旧图当过期重下。只有整轮完整(或张数不少于当前基线)才收尾。
            if (!AlhPro.Core.FeedRoundRules.ShouldCommitAdRound(complete, ads.Length, _adBaselineCount)) return;
            if (complete)
            {
                var fp = AlhPro.Core.AdFeedCache.Fingerprint(ads);
                if (!string.Equals(fp, _lastAdsFingerprint, StringComparison.Ordinal))
                {
                    _lastAdsFingerprint = fp;
                    _adsChangedAtUtc = DateTime.UtcNow;   // 内容变了 → 之前缓存的广告图一律按过期处理
                }
            }
            Publish(ads);
            // 【2026-10-17 用户要求】整份拉到才落本地缓存:残缺的一轮不写,免得把上次的好缓存换成半截。
            if (complete) SaveCachedAds(ads);

            // 【2026-10-04 用户报「广告图也要等很久才加载出来」】列表一拿到就**后台预取图片**:
            // 图片原来只在"轮播到那张卡"的一瞬间才开始下载(文字先出现、图几秒后才补上)。预取后,
            // 等 30 秒轮播转到带图的卡时,图早就在本地缓存里了(缓存 2 小时有效,有效期内一个请求都不发)。
            _ = PrefetchImagesAsync(ads, ct);
        }
        finally
        {
            _refreshGate.Exit();
        }
    }

    /// <summary>已经预取成功的图片地址(同一张不用重复排队)。</summary>
    private static readonly System.Collections.Generic.HashSet<string> _prefetched
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>后台把广告图先下到本地缓存,轮到显示时就是本地文件(不再"文字先来、图等几秒")。
    /// 顺序执行、失败静默:不并发打网络,顺带把"哪家通道能通"喂给后面的图片(见 <see cref="RememberChannel"/>)。
    /// 缓存仍在有效期内时 <see cref="FetchImageToTempAsync"/> 直接返回本地文件,所以重复调用也很便宜。</summary>
    public static async Task PrefetchImagesAsync(AdInfo[]? ads = null, CancellationToken ct = default)
    {
        try
        {
            var list = ads is { Length: > 0 } ? ads : Latest;
            if (list is not { Length: > 0 }) return;
            foreach (var a in list)
            {
                if (ct.IsCancellationRequested) return;
                var url = a?.Image;
                if (string.IsNullOrWhiteSpace(url)) continue;
                lock (_prefetched) { if (_prefetched.Contains(url)) continue; }
                var local = await FetchImageToTempAsync(url, preferLocal: true).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(local))
                {
                    lock (_prefetched) { _prefetched.Add(url); }
                }
            }
        }
        catch { }
    }

    /// <summary>按编号顺序把已拿到的卡摊成数组(增量发布与最终结果共用)。</summary>
    private static AdInfo[] Snapshot(System.Collections.Generic.Dictionary<int, AdInfo> got)
    {
        var result = new System.Collections.Generic.List<AdInfo>(got.Count);
        for (int i = 1; i <= MaxFiles; i++) if (got.TryGetValue(i, out var a)) result.Add(a);
        return result.ToArray();
    }

    /// <summary>拉取并解析全部广告文件,并说明这一轮**完整不完整**(供 <see cref="RefreshAsync"/> 决定能不能落本地缓存)。
    /// 【2026-09-17 用户要求:直到所有广告都出来】原来是"一次通不过就放弃",现在改成**多轮重试**:
    /// 没拿到结论的编号留到下一轮(间隔 20/40/60… 秒,最多 6 轮),任一编号 404 才是"真的没有"(停止)。
    /// 目的是在"网关只放行部分域名"的机器上也能最终把 9 张卡全部拿到。
    /// <para><paramref name="onProgress"/>:每多拿到一张就回调一次(已拿到的按编号顺序),界面可以边拉边显示。</para>
    /// <para>【2026-10-17】Complete = 从 ad1 到"第一个不存在的编号"之间每个编号都拿到了 —— 只有这种完整的一轮
    /// 才允许覆盖本地缓存,否则一次网络抖动就会把用户攒下的整份广告换成残缺的几张。</para></summary>
    public static async Task<(AdInfo[] Ads, bool Complete)> FetchAllDetailedAsync(Action<AdInfo[]>? onProgress = null, CancellationToken ct = default)
    {
        var got = new System.Collections.Generic.Dictionary<int, AdInfo>();
        int published = 0;
        var result = await _feedNumberedFetcher.FetchAdsAsync(
            maxFiles: MaxFiles,
            maxRounds: 4,
            mirrorUrlsFor: i => AlhPro.Core.FeedMirrorCatalog.ForAd(i),
            apiFetchFor: (i, ct) => FetchAdApiOutcomeAsync($"{AdFilePrefix}{i}.json", ct),
            mirrorFetch: FetchAdMirrorTextAsync,
            canRetryApi: () => !IsApiInCooldown() && !IsApiBudgetExhausted(),
            tryAccept: (i, body) =>
            {
                var ad = ParseAd(body);
                if (ad is null) return false;
                got[i] = ad;
                // 逐张发布:在线广告一张一张顶掉内置兜底,不用等整轮跑完(见 RefreshAsync 的注释)。
                if (onProgress is not null && got.Count != published)
                {
                    published = got.Count;
                    try { onProgress(Snapshot(got)); } catch { }
                }
                return true;
            },
            realPublishedBaseline: _adRealPublishedCount, cancellationToken: ct).ConfigureAwait(false);
        return (Snapshot(got), result.Complete);
    }

    /// <summary>拉取全部广告文件(只要结果;完整性判据见 <see cref="FetchAllDetailedAsync"/>)。</summary>
    public static async Task<AdInfo[]> FetchAllAsync(Action<AdInfo[]>? onProgress = null)
        => (await FetchAllDetailedAsync(onProgress).ConfigureAwait(false)).Ads;

    /// <summary>把 https://api.github.com/.../contents/... 返回的 {"content":"&lt;base64&gt;","encoding":"base64"} 里的 base64 取出来。
    /// 不引 JSON 库:手取字段即可(接口返回稳定),并把 base64 里的 "\n" 转义还原。</summary>
    private static string? ExtractBase64Content(string body)
    {
        try
        {
            int k = body.IndexOf("\"content\"", StringComparison.Ordinal);
            if (k < 0) return null;
            int q1 = body.IndexOf('"', body.IndexOf(':', k) + 1);
            if (q1 < 0) return null;
            int q2 = body.IndexOf('"', q1 + 1);
            if (q2 < 0) return null;
            var b64 = body.Substring(q1 + 1, q2 - q1 - 1).Replace("\\n", "").Replace("\n", "").Replace("\r", "");
            return b64.Length > 0 ? b64 : null;
        }
        catch { return null; }
    }

    /// <summary>走 GitHub API Contents 通道取文件原文(dir="ad"/"hint")。
    /// =null 表示文件确实不存在;="" 表示本轮失败/冷却中,可换镜像。TipFetcher 也复用这个方法(别再各写一份)。
    /// 【审查 B6】入口统一走 <see cref="TryReserveApiCall"/>:共享冷却与小时预算;首个 API 失败后立即
    /// <see cref="MarkApiCooldown"/>,同一轮里后续文件直接返回 "" 不再打 API(只走镜像)。</summary>
    public static async Task<string?> FetchViaApiAsync(string dir, string file, CancellationToken cancellationToken = default)
    {
        if (!TryReserveApiCall()) return "";
        try
        {
            var url = $"https://api.github.com/repos/AlLHHH/ALH-Pro/contents/{dir}/{file}";
            var body = await _http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            var b64 = ExtractBase64Content(body);
            if (b64 is null) { MarkApiCooldown(); return ""; }
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RefundApiCall();   // 整轮超时/取消不是"API 坏了":退回预约,不占预算也不记冷却
            throw;
        }
        catch (HttpRequestException hre) when (hre.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;   // 404 → 该编号不存在(不消耗冷却)
        }
        catch
        {
            MarkApiCooldown();
            return "";
        }
    }

    /// <summary>API Contents 拉取结果:显式区分"拿到内容 / 304 未变(带上次正文)/ 404 / 预算跳过 / 失败"。
    /// 预算不足或冷却中返回 <see cref="ApiFetchStatus.Skipped"/>:调用方干净地换镜像/raw,
    /// 不应把它当成 403 失败再触发 10 分钟冷却。</summary>
    public enum ApiFetchStatus { Content, NotModified, NotFound, Skipped, Failed }

    public readonly record struct ApiFetchResult(ApiFetchStatus Status, string? Body)
    {
        public bool HasContent => (Status is ApiFetchStatus.Content or ApiFetchStatus.NotModified)
            && !string.IsNullOrEmpty(Body);
    }

    private sealed record ApiCacheEntry(string ETag, string Body);

    /// <summary>条件请求缓存(ETag + 上次正文),内存 + %LOCALAPPDATA%\ALHPro\api-cache 落盘。
    /// 再次启动也能带 If-None-Match:GitHub 对 304 不计数,显著降低启动瞬时配额消耗。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ApiCacheEntry> _apiConditionalCache
        = new(StringComparer.OrdinalIgnoreCase);

    private static string ApiConditionalCacheDir =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ALHPro", "api-cache");

    private static string ApiCacheKey(string dir, string file) => dir + "_" + file;

    private static string ApiCachePath(string key) =>
        System.IO.Path.Combine(ApiConditionalCacheDir, key + ".txt");

    private static bool TryGetCachedApiEntry(string key, out ApiCacheEntry? entry)
    {
        if (_apiConditionalCache.TryGetValue(key, out entry)) return true;
        try
        {
            var f = ApiCachePath(key);
            if (System.IO.File.Exists(f))
            {
                var raw = System.IO.File.ReadAllText(f);
                int nl = raw.IndexOf('\n');
                if (nl > 0)
                {
                    string etag = raw.Substring(0, nl).Trim();
                    string body = raw.Substring(nl + 1);
                    if (etag.Length > 0 && body.Length > 0)
                    {
                        entry = new ApiCacheEntry(etag, body);
                        _apiConditionalCache[key] = entry;
                        return true;
                    }
                }
            }
        }
        catch { }
        entry = null;
        return false;
    }

    private static void SaveApiCacheEntry(string key, string etag, string body)
    {
        var entry = new ApiCacheEntry(etag, body);
        _apiConditionalCache[key] = entry;
        try
        {
            var dir = ApiConditionalCacheDir;
            System.IO.Directory.CreateDirectory(dir);
            var f = ApiCachePath(key);
            var tmp = f + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                System.IO.File.WriteAllText(tmp, etag + "\n" + body, new System.Text.UTF8Encoding(false));
                System.IO.File.Move(tmp, f, overwrite: true);
            }
            finally
            {
                try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
            }
        }
        catch { }
    }

    private static void RemoveApiCacheEntry(string key)
    {
        _apiConditionalCache.TryRemove(key, out _);
        try
        {
            var f = ApiCachePath(key);
            if (System.IO.File.Exists(f)) System.IO.File.Delete(f);
        }
        catch { }
    }

    /// <summary>生产路径统一使用的条件请求版 Contents API:
    /// 带缓存 ETag 发 If-None-Match → 304 时退回本次预算预约(304 不计 GitHub 配额)并返回缓存正文;
    /// 整轮超时/取消也退回预约;预算不足/冷却中直接 Skipped 不冷却;真正失败才 MarkApiCooldown。</summary>
    public static async Task<ApiFetchResult> FetchViaApiConditionalAsync(
        string dir, string file, CancellationToken cancellationToken = default)
    {
        string key = ApiCacheKey(dir, file);
        if (!TryReserveApiCall(out var reservedAt)) return new ApiFetchResult(ApiFetchStatus.Skipped, null);
        bool refunded = false;
        try
        {
            TryGetCachedApiEntry(key, out var cached);
            var url = $"https://api.github.com/repos/AlLHHH/ALH-Pro/contents/{dir}/{file}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cached?.ETag))
                req.Headers.TryAddWithoutValidation("If-None-Match", cached!.ETag);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                RefundApiCall(reservedAt);
                refunded = true;
                if (cached is { Body.Length: > 0 })
                    return new ApiFetchResult(ApiFetchStatus.NotModified, cached.Body);
                return new ApiFetchResult(ApiFetchStatus.Failed, null);
            }
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new ApiFetchResult(ApiFetchStatus.NotFound, null);
            if (!resp.IsSuccessStatusCode)
            {
                MarkApiCooldown();
                return new ApiFetchResult(ApiFetchStatus.Failed, null);
            }
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? b64 = ExtractBase64Content(body);
            if (b64 is null) { MarkApiCooldown(); return new ApiFetchResult(ApiFetchStatus.Failed, null); }
            string text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            string? etag = resp.Headers.ETag?.ToString();
            if (!string.IsNullOrEmpty(etag)) SaveApiCacheEntry(key, etag!, text);
            else RemoveApiCacheEntry(key);
            return new ApiFetchResult(ApiFetchStatus.Content, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!refunded) RefundApiCall(reservedAt);   // 整轮超时取消不浪费预算
            throw;
        }
        catch
        {
            MarkApiCooldown();
            return new ApiFetchResult(ApiFetchStatus.Failed, null);
        }
        finally
        {
            if (!refunded) _lastApiReservation.Value = null;
        }
    }

    /// <summary>镜像通道(URL 模板,`{0}` = 广告文件名)。顺序按真机实测可用性排 ——
    /// 说明见 <see cref="FetchFileRawAsync"/> 里的历史注释(jsDelivr 排第一)。</summary>
    private static string[] MirrorChannels() => new[]
    {
        $"https://cdn.jsdelivr.net/gh/{AdMirror.Repo}@{AdMirror.Branch}/ad/{{0}}",
        $"https://gh-proxy.com/https://raw.githubusercontent.com/{AdMirror.Repo}/{AdMirror.Branch}/ad/{{0}}",
        $"https://ghproxy.net/https://raw.githubusercontent.com/{AdMirror.Repo}/{AdMirror.Branch}/ad/{{0}}",
        $"https://raw.githubusercontent.com/{AdMirror.Repo}/{AdMirror.Branch}/ad/{{0}}",
    };

    /// <summary>拉取单个广告文件原文。顺序:① GitHub API(有额度时最稳最快)
    /// → ② cdn.jsdelivr.net → ③ gh-proxy.com → ④ ghproxy.net → ⑤ raw 原地址。
    /// 文件确实不存在(404)→ 返回 null(供调用方停止自适应拉取);其它失败返回空串(继续尝试下一端点)。
    /// <para>【2026-10-04】两处提速:API 失败即冷却(免得 20 个文件白问 20 次、把 60 次/小时的额度吃干);
    /// 记住上次成功的通道并优先它(见 <see cref="AdMirror.PreferHost"/>)—— 否则每个文件都要重头等一遍死通道超时。</para></summary>
    private static async Task<string?> FetchFileRawAsync(string file, bool allowMirrors)
    {
        var outcome = await FetchAdFileAsync(file, allowMirrors, new AlhPro.Core.FeedRoundState(), CancellationToken.None)
            .ConfigureAwait(false);
        if (outcome.Kind == AlhPro.Core.FeedFileOutcomeKind.ConfirmedMissing) return null;
        if (outcome.Kind == AlhPro.Core.FeedFileOutcomeKind.Content) return outcome.Body ?? string.Empty;
        return string.Empty;
    }

    private static async Task<AlhPro.Core.FeedFileOutcome> FetchAdFileAsync(
        string file, bool allowMirrors, AlhPro.Core.FeedRoundState state, CancellationToken cancellationToken)
    {
        string[] urls = allowMirrors
            ? AlhPro.Core.FeedMirrorCatalog.ForAdFile(file)
            : Array.Empty<string>();
        return await _feedFileFetcher.FetchAsync(
            urls,
            allowMirrors,
            state,
            ct => FetchAdApiOutcomeAsync(file, ct),
            FetchAdMirrorTextAsync,
            deadlineExpired: null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>广告单文件 API 适配:冷却/预算耗尽干净跳过(不记失败冷却),404 才是 API 确证缺失;
    /// 取消令牌真实传入条件请求(可取消时走 3 参重载,无取消令牌时保持原 2 参兼容契约)。</summary>
    private static async Task<AlhPro.Core.FeedApiOutcome> FetchAdApiOutcomeAsync(string file, CancellationToken cancellationToken)
    {
        if (IsApiInCooldown() || IsApiBudgetExhausted()) return AlhPro.Core.FeedApiOutcome.Skipped;
        var viaApi = await FetchAdApiConditionalAsync(file, cancellationToken).ConfigureAwait(false);
        if (viaApi.Status == ApiFetchStatus.NotFound) return AlhPro.Core.FeedApiOutcome.NotFound;
        if (viaApi.HasContent)
            return viaApi.Status == ApiFetchStatus.NotModified
                ? AlhPro.Core.FeedApiOutcome.NotModified(viaApi.Body)
                : AlhPro.Core.FeedApiOutcome.Content(viaApi.Body);
        return viaApi.Status == ApiFetchStatus.Skipped
            ? AlhPro.Core.FeedApiOutcome.Skipped
            : AlhPro.Core.FeedApiOutcome.Failed;
    }

    private static Task<ApiFetchResult> FetchAdApiConditionalAsync(string file, CancellationToken cancellationToken)
        => cancellationToken.CanBeCanceled
            ? FetchViaApiConditionalAsync("ad", file, cancellationToken)
            : FetchViaApiConditionalAsync("ad", file);

    /// <summary>广告镜像 raw 文本拉取:复用 Core 生产适配器(单请求有界超时 + 明确分类 404/超时/5xx/网络失败/取消)。</summary>
    private static async Task<AlhPro.Core.FeedHttpReply> FetchAdMirrorTextAsync(
        string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var reply = await _adMirrorHttp.FetchAsync(url, timeout, cancellationToken).ConfigureAwait(false);
        if (reply.Kind == AlhPro.Core.FeedHttpReplyKind.Success && !string.IsNullOrWhiteSpace(reply.Body))
            RememberChannel(url);
        return reply;
    }

    /// <summary>解析单个广告文件;字段缺失/异常返回 null。
    /// 【2026-10-17】实现挪到 <see cref="AdCache.ParseAd"/> —— 本地缓存要"写进去还能读回来",解析规则必须可单测。</summary>
    public static AdInfo? ParseAd(string json) => AdCache.ParseAd(json);
}
