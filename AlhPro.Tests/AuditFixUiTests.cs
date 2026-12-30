using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 审查任务 U 界面/设置/网络/诊断/头像等关键中风险问题的回归契约：
/// B1 安全渲染原子持久化与滑杆防抖、B2 残缺广告轮不覆盖、B3 诊断导出失败反馈、
/// B4 赞助卡片缺图干净隐藏、B5 不再提示更新立即隐藏、B6 共享 API 冷却与整轮超时、
/// B7 手动重检按设备名重解析、B8 广告图缓存并发与原子写盘、B9 临时清理离 UI 线程与关窗限时、
/// C6 头像异步 SetSource、C7 远程链接协议白名单。
/// </summary>
public class AuditFixUiTests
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
        Assert.True(a >= 0, "找不到起始标记：" + start);
        int b = text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        Assert.True(b > a, "找不到结束标记：" + end);
        return text.Substring(a, b - a);
    }

    [Fact]
    public void B1_safe_render_persists_atomically_with_backup_lock_and_logging()
    {
        string sr = Read("ImgUpscalerUI", "SafeRender.cs");
        Assert.Contains("private static readonly object _saveLock = new();", sr);
        Assert.Contains("lock (_saveLock)", sr);
        Assert.Contains("AppSettings.WriteAtomic(ConfigPath, json)", sr);
        Assert.Contains("TryParseSettings(mainPath + \".bak\"", sr);
        Assert.Contains("已回退到 .bak", sr);
        Assert.Contains("保存安全渲染设置失败", sr);
        Assert.Contains("读取安全渲染设置失败", sr);
        Assert.DoesNotContain("File.WriteAllText(ConfigPath,", sr);

        string sv = Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        Assert.Contains("private void ScheduleSafeRenderSave()", sv);
        Assert.Contains("private void FlushSafeRenderSave()", sv);
        Assert.Contains("_safeRenderSaveTimer = DispatcherQueue.CreateTimer();", sv);
        Assert.Contains("Interval = TimeSpan.FromMilliseconds(450);", sv);
        Assert.Contains("ApplySafeRender(debounceSave: true)", sv);
        Assert.Contains("FlushSafeRenderSave();", sv);

        int cap = sv.IndexOf("private void CpuCapSlider_ValueChanged(", StringComparison.Ordinal);
        Assert.True(cap >= 0);
        string capHandler = sv.Substring(cap, Math.Min(420, sv.Length - cap));
        Assert.Contains("ScheduleSafeRenderSave();", capHandler);
        Assert.DoesNotContain("SafeRender.Save();", capHandler);
    }

    [Fact]
    public void B2_incomplete_ad_round_never_overwrites_shorter_list_or_fingerprint()
    {
        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        string refresh = Slice(ad,
            "public static async Task RefreshAsync(Action? onUpdated = null, CancellationToken ct = default)",
            "private static readonly System.Collections.Generic.HashSet<string> _prefetched");
        Assert.Contains("FeedRoundRules.CanPublishAdProgressive(ads.Length, _adBaselineCount)", refresh);
        Assert.Contains("FeedRoundRules.ShouldCommitAdRound(complete, ads.Length, _adBaselineCount)", refresh);
        int shorter = refresh.IndexOf("ShouldCommitAdRound(complete, ads.Length, _adBaselineCount)", StringComparison.Ordinal);
        int complete = refresh.IndexOf("if (complete)", StringComparison.Ordinal);
        int fingerprint = refresh.IndexOf("_lastAdsFingerprint = fp;", StringComparison.Ordinal);
        int changedAt = refresh.IndexOf("_adsChangedAtUtc = DateTime.UtcNow;", StringComparison.Ordinal);
        Assert.True(shorter >= 0 && complete > shorter && fingerprint > complete && changedAt > complete,
            "残缺轮必须先返回；指纹/变更时间只能在完整轮里更新");
        Assert.Contains("if (complete) SaveCachedAds(ads);", refresh);
    }

    [Fact]
    public void B3_diagnostic_export_failure_logs_deletes_partial_and_informs_user()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string fn = Slice(mp,
            "async Task ExportDiagnosticPackageAsync(",
            "private void Settings_Click");
        Assert.Contains("string? targetPath = null;", fn);
        Assert.Contains("bool targetWriteStarted = false;", fn);
        Assert.Contains("bool targetWriteCompleted = false;", fn);
        Assert.Contains("targetWriteStarted = true;", fn);
        Assert.Contains("targetWriteCompleted = true;", fn);
        Assert.Contains("if (targetWriteStarted && !targetWriteCompleted", fn);
        Assert.Contains("System.IO.File.Delete(targetPath);", fn);
        Assert.Contains("AppLogger.Error(\"导出诊断包失败\", ex);", fn);
        Assert.Contains("Title = \"导出诊断包失败\"", fn);
        Assert.Contains("ALHPro.SafeDialog.ShowAsync(failDlg, \"导出诊断包失败\")", fn);
        Assert.DoesNotContain("catch (Exception ex) { AppLogger.Info(\"导出诊断包失败", fn);
        Assert.Contains("_diagExporting = false;", fn);
        Assert.Contains("SidebarDiagnosticButton.IsEnabled = true;", fn);
    }

    [Theory]
    [InlineData("coffee_qr.jpg", "FFD8FF")]
    [InlineData("ifdian_logo.png", "89504E470D0A1A0A")]
    public void Sponsor_assets_ship_in_both_build_and_publish(string name, string signature)
    {
        string relative = @"Assets\" + name;
        byte[] source = File.ReadAllBytes(Path.Combine(RepoRoot, "ImgUpscalerUI", "Assets", name));
        Assert.True(source.AsSpan().StartsWith(Convert.FromHexString(signature)));
        var project = System.Xml.Linq.XDocument.Parse(Read("ImgUpscalerUI", "ImgUpscalerUI.csproj"));
        var item = Assert.Single(project.Descendants("Content").Where(e => (string?)e.Attribute("Include") == relative));
        Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToOutputDirectory"));
        Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToPublishDirectory"));
        foreach (var script in new[] { "deploy.ps1", "打包.ps1" })
            if (File.Exists(Path.Combine(RepoRoot, script))) Assert.Contains(relative, Read(script));
        string coffee = Slice(Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs"),
            "private void ShowCoffeeCard()", "private void ShowCardPopup(");
        Assert.Contains(name, coffee);
    }

    [Fact]
    public void B4_sponsor_card_hides_missing_qr_and_never_shows_developer_placeholder()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string coffee = Slice(mp, "private void ShowCoffeeCard()", "private void ShowCardPopup(");
        Assert.DoesNotContain("赞助码图片:放到发布版目录", coffee);
        Assert.DoesNotContain("(赞助码图片", coffee);
        Assert.Contains("if (File.Exists(qrPath))", coffee);
        Assert.Contains("qrBmp.ImageFailed +=", coffee);
        Assert.Contains("qr.Visibility = Visibility.Collapsed; scanHint.Visibility = Visibility.Collapsed;", coffee);
        Assert.Contains("用手机扫描上图即可", coffee);
        Assert.Contains("https://www.ifdian.net/a/AlL666", coffee);
        Assert.True(coffee.IndexOf("用手机扫描上图即可", StringComparison.Ordinal)
                    > coffee.IndexOf("if (File.Exists(qrPath))", StringComparison.Ordinal),
            "扫码说明必须在存在二维码的分支内，缺图时不能出现");
    }

    [Fact]
    public void B5_hide_update_preference_clears_pending_and_blocks_inflight_banner()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string upd = Slice(mp,
            "private async Task CheckUpdateSilentAsync()",
            "private DateTime _adHiddenUntil");
        Assert.Contains("if (AppSettings.HideUpdatePopup)", upd);
        Assert.Contains("CollapseUpdateBarIfHidden", upd);
        Assert.Contains("if (!AppSettings.HideUpdatePopup && IsTagNewerThanCurrent(pendingTag))", upd);
        Assert.Contains("但用户已勾选「不再提示更新」→ 不显示提示条", upd);
        Assert.Contains("private void ShowUpdateBar(string latestTag)", upd);
        string show = Slice(upd, "private void ShowUpdateBar(string latestTag)", "// ============ 广告动态区");
        Assert.Contains("if (AppSettings.HideUpdatePopup)", show);
        Assert.Contains("AppSettings.PendingUpdateTag = \"\";", show);
        Assert.Contains("CollapseUpdateBarIfHidden();", show);

        string sv = Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        int h = sv.IndexOf("private void HideUpdateToggle_Toggled(", StringComparison.Ordinal);
        Assert.True(h >= 0);
        string hideBlock = sv.Substring(h, Math.Min(560, sv.Length - h));
        Assert.Contains("AppSettings.HideUpdatePopup = on;", hideBlock);
        Assert.Contains("AppSettings.PendingUpdateTag = \"\";", hideBlock);
        Assert.Contains("_host.CollapseUpdateBarIfHidden();", hideBlock);
    }

    [Fact]
    public void B6_tip_and_ad_fetch_share_api_cooldown_budget_and_round_timeout()
    {
        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        Assert.Contains("internal static bool IsApiInCooldown()", ad);
        Assert.Contains("internal static bool TryReserveApiCall()", ad);
        Assert.Contains("internal static void MarkApiCooldown()", ad);
        Assert.Contains("lock (_apiGateLock)", ad);
        Assert.Contains("ApiHourlyRequestBudget", ad);
        string api = Slice(ad,
            "public static async Task<string?> FetchViaApiAsync(string dir, string file, CancellationToken cancellationToken = default)",
            "/// <summary>镜像通道");
        Assert.Contains("if (!TryReserveApiCall()) return \"\";", api);
        Assert.Contains("MarkApiCooldown();", api);
        Assert.Contains("GetStringAsync(url, cancellationToken)", api);
        string fetchAll = Slice(ad,
            "public static async Task<(AdInfo[] Ads, bool Complete)> FetchAllDetailedAsync",
            "public static async Task<AdInfo[]> FetchAllAsync");
        Assert.Contains("IsApiInCooldown()", fetchAll);

        string tip = Read("ImgUpscalerUI", "TipFetcher.cs");
        Assert.Contains("internal static readonly TimeSpan RoundFetchTimeout", tip);
        Assert.Contains("new CancellationTokenSource(RoundFetchTimeout)", tip);
        Assert.Contains("AdFetcher.FetchViaApiConditionalAsync(\"hint\", file, cancellationToken)", tip);
        Assert.Contains("GetStringAsync(url, cancellationToken)", tip);
        Assert.Contains("OnlyForOlderThan", tip);
        Assert.Contains("UpdateTag.AppliesTo(tip.OnlyForOlderThan, UpdateChecker.CurrentVersion)", tip);
        // 【回归 X】条件请求/304 退预约与预算耗尽干净跳过(不触发失败冷却)已迁到 Core ApiBudgetGate
        Assert.Contains("AlhPro.Core.ApiBudgetGate", ad);
        Assert.Contains("HttpStatusCode.NotModified", ad);
        Assert.Contains("RefundApiCall(reservedAt)", ad);
        Assert.Contains("If-None-Match", ad);
    }

    [Fact]
    public void B7_device_recheck_reconciles_gpu_by_name_and_never_fakes_name_from_registry_index()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string helper = Slice(mp,
            "private static async Task<bool> ReconcileSelectedGpuAfterProbeAsync(string trigger)",
            "// ───────────────────────── 手动重新检测稳定宿主");
        Assert.Contains("GpuNameMatches(d.Name, savedName)", helper);
        Assert.Contains("EngineService.FindBestWorkingGpuAsync()", helper);
        Assert.Contains("AppSettings.GpuIndex = resolved;", helper);
        Assert.Contains("AppSettings.GpuName = nowName;", helper);
        Assert.Contains("AppSettings.Save();", helper);

        Assert.Contains("ReconcileSelectedGpuAfterProbeAsync(\"启动自检\")", mp);
        string run = Slice(mp,
            "private async Task RunDeviceRecheckHostAsync(long generation)",
            "private enum CheckFeatureKind");
        Assert.Contains("ReconcileSelectedGpuAfterProbeAsync(\"手动重新检测\")", run);

        string resolve = Slice(mp,
            "internal static string? ResolveSelectedGpuName()",
            "private static async Task<bool> ReconcileSelectedGpuAfterProbeAsync");
        Assert.Contains("if (devs.Count > 0)", resolve);
        Assert.Contains("var d = devs.FirstOrDefault(x => x.Id == id);", resolve);
        Assert.Contains("return string.IsNullOrWhiteSpace(d.Name) ? null : d.Name.Trim();", resolve);
        Assert.DoesNotContain("if (!string.IsNullOrWhiteSpace(d.Name)) return d.Name.Trim();", resolve);
        int devsBranch = resolve.IndexOf("if (devs.Count > 0)", StringComparison.Ordinal);
        int registry = resolve.IndexOf("GpuInfo.GetAdapterNames()", StringComparison.Ordinal);
        Assert.True(registry > devsBranch, "注册表同索引兜底只能留在设备表为空且尚未探测的旧路径里");

        string sv = Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        Assert.Contains("未匹配当前设备表", sv);
        Assert.Contains("AppSettings.GpuIndex = chosen.Id;", sv);
        Assert.Contains("GpuNoticeText.Visibility = Visibility.Visible;", sv);
    }

    [Fact]
    public void B8_ad_image_cache_state_is_concurrent_and_writes_atomically()
    {
        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        Assert.Contains("ConcurrentDictionary<string, DateTime> _imgRetryAfterUtc", ad);
        string img = Slice(ad,
            "public static async Task<string?> FetchImageToTempAsync",
            "private static void ScheduleImageRefresh");
        Assert.Contains("_imgRetryAfterUtc.TryRemove(cache, out _)", img);
        Assert.Contains("fs.Flush(flushToDisk: true)", img);
        Assert.Contains("System.IO.File.Move(tmp, cache, overwrite: true)", img);
        Assert.DoesNotContain("System.IO.File.WriteAllBytes(cache, bytes)", img);
        Assert.DoesNotContain("_imgRetryAfterUtc.Remove(cache)", img);
    }

    [Fact]
    public void B9_residual_cleanup_runs_off_ui_thread_and_close_path_is_bounded()
    {
        string sv = Read("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");
        Assert.Contains("private static (int dirs, int files, long bytes, bool skipped) RunCleanupOffUi()", sv);
        Assert.Contains("var (dirs, files, bytes, skipped) = App.CleanupTempDirs();", sv);
        Assert.Contains("await Task.Run(RunCleanupOffUi);", sv);
        int h = sv.IndexOf("private async void TempCleanBtn_Click(", StringComparison.Ordinal);
        Assert.True(h >= 0);
        string handler = sv.Substring(h, Math.Min(3200, sv.Length - h));
        Assert.Contains("if (!TempCleanBtn.IsEnabled) return;", handler);
        Assert.Contains("TempCleanBtn.IsEnabled = false;", handler);
        Assert.Contains("TempCleanBtn.IsEnabled = true;", handler);
        Assert.Contains("正在清理…", handler);
        Assert.Contains("await ALHPro.SafeDialog.ShowAsync(dlg, \"清理结果\");", handler);

        string app = Read("ImgUpscalerUI", "App.xaml.cs");
        Assert.Contains("internal static System.Threading.Tasks.Task CleanupTempDirsBoundedAsync(TimeSpan budget)", app);
        Assert.Contains("bool ShouldStop()", app);
        Assert.Contains("ct.IsCancellationRequested", app);
        string closed = Slice(app, "window.Closed += (_, _) =>", "var rootFrame = new Frame");
        Assert.Contains("closed = true;", closed);
        Assert.Contains("CleanupTempDirsBoundedAsync(TimeSpan.FromSeconds(2))", closed);
        Assert.Contains("cleanupTask.Wait(TimeSpan.FromMilliseconds(500))", closed);
        Assert.DoesNotContain("CleanupTempDirs();", closed);
    }

    [Fact]
    public void C6_avatar_loads_with_async_set_source_keeping_stream_alive_until_decoded()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string about = Slice(mp,
            "// 作者 + 头像(参照专业版",
            "// 「赞助作者」:与左下角入口同一张赞助卡片");
        Assert.Contains("async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> TryReadAvatarBitmapAsync", about);
        Assert.Contains("using var stream = System.IO.File.OpenRead(path);", about);
        Assert.Contains("await bmp.SetSourceAsync(stream.AsRandomAccessStream());", about);
        Assert.DoesNotContain("bmp.SetSource(stream.AsRandomAccessStream());", about);
        Assert.Contains("DecodePixelWidth = 128", about);
        Assert.Contains("bmp.ImageFailed +=", about);
        Assert.Contains("private async void About_Click(object sender, RoutedEventArgs e)", mp);
    }

    [Fact]
    public void C7_remote_links_validate_http_https_and_visible_entries_use_shared_helper()
    {
        string mp = Read("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        string helpers = Slice(mp,
            "private static bool TryNormalizeExternalUrl",
            "/// <summary>打开官方网站");
        Assert.Contains("Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)", helpers);
        Assert.Contains("parsed.Scheme != Uri.UriSchemeHttp", helpers);
        Assert.Contains("parsed.Scheme != Uri.UriSchemeHttps", helpers);
        Assert.Contains("已拒绝打开非 http/https 链接", helpers);
        Assert.Contains("private static bool TryOpenExternalUrl(string? rawUrl, string source)", helpers);

        Assert.Contains("TryOpenExternalUrl(link, \"广告\")", mp);
        Assert.Contains("TryOpenExternalUrl(link, \"提示\")", mp);
        Assert.Contains("TryOpenExternalUrl(NetDiskUrl, \"网盘下载\")", mp);
        Assert.Contains("TryOpenExternalUrl(UpdateChecker.ReleasePageUrl, \"更新下载\")", mp);
        Assert.Contains("TryOpenExternalUrl(SurveyUrl, \"问卷\")", mp);
        Assert.Contains("TryOpenExternalUrl(WebsiteUrl, \"官网\")", mp);
        Assert.DoesNotContain("ProcessStartInfo(link)", mp);
        Assert.DoesNotContain("ProcessStartInfo(SurveyUrl)", mp);
        Assert.DoesNotContain("ProcessStartInfo(NetDiskUrl)", mp);
        Assert.DoesNotContain("ProcessStartInfo(UpdateChecker.ReleasePageUrl)", mp);
    }

    [Fact]
    public void Network_real_publish_baseline_and_missing_evidence_policy_are_wired()
    {
        string ad = Read("ImgUpscalerUI", "AdFetcher.cs");
        Assert.Contains("private static int _adRealPublishedCount;", ad);
        Assert.Contains("realPublishedBaseline: _adRealPublishedCount", ad);
        Assert.Contains("_adRealPublishedCount = ads.Length;", ad);
        Assert.Contains("AlhPro.Core.FeedMirrorCatalog.ForAd(i)", ad);
        Assert.Contains("AlhPro.Core.FeedMirrorCatalog.ForAdFile(file)", ad);
        Assert.Contains("FetchViaApiConditionalAsync(\"ad\", file, cancellationToken)", ad);
        Assert.Contains("new(() => DateTime.UtcNow, TimeSpan.FromMinutes(10), _preferredHost)", ad);
        Assert.Contains("AlhPro.Core.AdFeedCache.TryLoad(", ad);
        Assert.Contains("AlhPro.Core.AdFeedCache.TrySave(", ad);
        Assert.Contains("AlhPro.Core.AdFeedCache.Fingerprint(ads)", ad);

        string tip = Read("ImgUpscalerUI", "TipFetcher.cs");
        Assert.Contains("private static int _realPublishedTipCount;", tip);
        Assert.Contains("realPublishedBaseline: _realPublishedTipCount", tip);
        Assert.Contains("isPublishable: IsPublishableTipBody", tip);
        Assert.Contains("_realPublishedTipCount = tips.Length;", tip);
        Assert.Contains("AlhPro.Core.FeedMirrorCatalog.ForHintFile(file)", tip);
        Assert.Contains("_tipMirrorHttp.FetchAsync(url, timeout, cancellationToken)", tip);
        Assert.Contains("AdFetcher.FetchViaApiConditionalAsync(\"hint\", file, cancellationToken)", tip);

        string rules = Read("AlhPro.Core", "FeedRoundRules.cs");
        Assert.Contains("CanAcceptMissingBoundary", rules);
        Assert.Contains("FeedMissingEvidence.AuthoritativeApi", rules);
        Assert.Contains("FeedMissingEvidence.MultiSourceConsensus", rules);
        Assert.Contains("FeedMissingEvidence.SingleSourceUnconfirmed", rules);
        Assert.Contains("FeedMissingEvidence.ConflictUnconfirmed", rules);
        Assert.Contains("incomingPublishedCount > 0", rules);

        string net = Read("AlhPro.Core", "FeedNetwork.cs");
        Assert.Contains("enum FeedMissingEvidence", net);
        Assert.Contains("SingleSourceUnconfirmed", net);
        Assert.Contains("MultiSourceConsensus", net);
        Assert.Contains("ConflictUnconfirmed", net);
        Assert.Contains("UnconfirmedMissing", net);
        Assert.Contains("MarkApiFailed()", net);
        Assert.Contains("ApiFailedInRound", net);
        Assert.Contains("class FeedHttpTextFetcher", net);
        Assert.Contains("class FeedMirrorCatalog", net);

        string cache = Read("AlhPro.Core", "AdFeedCache.cs");
        Assert.Contains("TryLoad", cache);
        Assert.Contains("TrySave", cache);
        Assert.Contains("Fingerprint", cache);
    }
}
