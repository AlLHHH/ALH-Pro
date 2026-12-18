namespace AlhPro.Core;

/// <summary>
/// 抠图模型原始输出的主体判定阈值（纯逻辑，可单测）。
///
/// 背景：抠图后处理会对模型输出做 min-max 拉伸。空白/纯色图的原始前景峰值通常只有
/// 0.01~0.05，拉伸后会硬生生造出一个 10% 以上的"主体"；必须在拉伸前用原始峰值拦下来。
/// 免费版现有模型（BiRefNet / ISNet / U²-Net 系列）对真实主体的峰值均远高于该判定线。
/// </summary>
public static class CutoutThresholds
{
    /// <summary>
    /// 判定"这张图确实有主体"所需的最低前景峰值置信度（logits 已先 sigmoid 到 [0,1]）。
    /// 低于该值不再做 min-max 拉伸，也不允许输出伪造主体。口径与专业版一致。
    /// </summary>
    public const float MinSubjectPeak = 0.15f;

    /// <summary>原始概率图的最高前景置信度是否足以认为图里存在主体。</summary>
    public static bool HasSubject(float peakConfidence)
        => !float.IsNaN(peakConfidence) && peakConfidence >= MinSubjectPeak;
}
