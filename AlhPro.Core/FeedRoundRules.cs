namespace AlhPro.Core;

/// <summary>
/// 广告/提示轮询的完轮与发布判据(纯逻辑、可单测;网络与缓存 IO 留在 UI 侧)。
/// 核心约束:超时/取消/非 404 拉取失败造成的"半截一轮"不能覆盖已有的完整列表、
/// 缓存与指纹;只有正常枚举到缺失编号(404)或上限的一轮才算完整。
/// </summary>
public static class FeedRoundRules
{
    /// <summary>提示拉取这一轮是否完整:没有超时/取消,也没有非 404 的拉取失败(空串)。</summary>
    public static bool IsTipRoundComplete(bool timedOutOrCancelled, bool sawNon404Failure)
        => !timedOutOrCancelled && !sawNon404Failure;

    /// <summary>是否允许用这一轮结果替换 <c>TipFetcher.Latest</c>(半截轮永不覆盖;空结果也保留旧列表)。</summary>
    public static bool ShouldCommitTipRound(bool complete, int fetchedCount)
        => complete && fetchedCount > 0;

    /// <summary>广告渐进发布下限:半截轮拿到的张数少于当前基线(本地缓存/上轮完整张数/默认 2 张)时不发布。</summary>
    public static bool CanPublishAdProgressive(int incomingCount, int baselineCount)
        => incomingCount > 0 && incomingCount >= baselineCount;

    /// <summary>广告收尾是否允许覆盖界面/写缓存:fresh 完整轮总可以(作者可能删卡);残缺轮只有张数不少于基线才允许。</summary>
    public static bool ShouldCommitAdRound(bool complete, int incomingCount, int baselineCount)
        => incomingCount > 0 && (complete || incomingCount >= baselineCount);

    /// <summary>
    /// 【口径确定】缺失边界是否可接受:
    ///   · 权威 API 明确 404 或独立多源一致(无失败冲突)→ 可确证,允许正常缩减;
    ///   · 单健康源 404(其余冷却/不可用),或存在失败冲突的单/多源 404(ConflictUnconfirmed)
    ///     → 只能用于"无损补全":本次真实可发布条数>0 且不少于已有真实发布基线时允许收尾;
    ///     少于基线(中途断在旧列表前,如旧 15 条只拿到 2 条、旧 5 张只拿到 2 张)必须拒绝,
    ///     避免误删旧项/缓存/指纹;无有效内容或没有 404 边界一律不接受。
    ///   · 默认占位不算真实发布基线(真实发布基线为 0):首次真实拉取即使比默认占位少也不被永久卡死;
    ///     确证缩减提交后基线随新列表下调,不会因历史最高序号永久无法正常下架。
    /// </summary>
    public static bool CanAcceptMissingBoundary(FeedMissingEvidence evidence, int incomingPublishedCount, int realPublishedBaseline)
    {
        if (evidence is FeedMissingEvidence.AuthoritativeApi or FeedMissingEvidence.MultiSourceConsensus)
            return true;
        if (evidence is FeedMissingEvidence.SingleSourceUnconfirmed or FeedMissingEvidence.ConflictUnconfirmed)
            return incomingPublishedCount > 0 && incomingPublishedCount >= Math.Max(0, realPublishedBaseline);
        return false;
    }
}
