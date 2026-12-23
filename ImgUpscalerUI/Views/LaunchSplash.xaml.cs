using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace ALHPro.Views;

public sealed partial class LaunchSplash : UserControl
{
    public LaunchSplash()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        // XAML 中品牌元素先透明占位，避免动效开始前闪出完整内容。
        // 先恢复最终可见态：减少动画开启、系统设置读取失败或合成器异常时都直接显示。
        BrandIcon.Opacity = 1;
        BrandWordmark.Opacity = 1;

        if (!SystemAnimationsEnabled()) return;

        try
        {
            PlayBrandEntrance();
        }
        catch
        {
            ResetBrandVisuals();
        }
    }

    // 与 FoldAnimator 一致，尊重 Windows“减少动画”开关；读取失败按关闭动效处理。
    private static bool SystemAnimationsEnabled()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        }
        catch
        {
            return false;
        }
    }

    // 只用合成器动画改 Opacity / Translation / Scale：不触发布局、不阻塞 UI 线程，
    // 也不参与 WaitForFirstFrameAsync 的首帧等待，不会人为延迟启动或导航。
    private void PlayBrandEntrance()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(BrandIcon, true);
        ElementCompositionPreview.SetIsTranslationEnabled(BrandWordmark, true);

        var iconVisual = ElementCompositionPreview.GetElementVisual(BrandIcon);
        var wordmarkVisual = ElementCompositionPreview.GetElementVisual(BrandWordmark);
        var compositor = iconVisual.Compositor;
        var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

        // 图标：淡入 + 上移 12px + 从 90% 回到原尺寸。
        iconVisual.CenterPoint = new Vector3(
            (float)BrandIcon.ActualWidth / 2f, (float)BrandIcon.ActualHeight / 2f, 0f);
        iconVisual.StartAnimation("Opacity",
            CreateScalarAnimation(compositor, 0f, 1f, 0f, 240, easeOut));
        iconVisual.StartAnimation("Translation",
            CreateVector3Animation(compositor, new Vector3(0f, 12f, 0f), Vector3.Zero, 0f, 360, easeOut));
        iconVisual.StartAnimation("Scale",
            CreateVector3Animation(compositor, new Vector3(0.90f, 0.90f, 1f), Vector3.One, 0f, 360, easeOut));

        // 字标：稍作错峰后淡入并上移 8px。
        wordmarkVisual.StartAnimation("Opacity",
            CreateScalarAnimation(compositor, 0f, 1f, 0.15f, 320, easeOut));
        wordmarkVisual.StartAnimation("Translation",
            CreateVector3Animation(compositor, new Vector3(0f, 8f, 0f), Vector3.Zero, 0.15f, 360, easeOut));
    }

    private static ScalarKeyFrameAnimation CreateScalarAnimation(
        Compositor compositor, float from, float to, float holdUntil, int durationMs,
        CompositionEasingFunction easing)
    {
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, from);
        if (holdUntil > 0f) animation.InsertKeyFrame(holdUntil, from);
        animation.InsertKeyFrame(1f, to, easing);
        animation.Duration = TimeSpan.FromMilliseconds(durationMs);
        return animation;
    }

    private static Vector3KeyFrameAnimation CreateVector3Animation(
        Compositor compositor, Vector3 from, Vector3 to, float holdUntil, int durationMs,
        CompositionEasingFunction easing)
    {
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0f, from);
        if (holdUntil > 0f) animation.InsertKeyFrame(holdUntil, from);
        animation.InsertKeyFrame(1f, to, easing);
        animation.Duration = TimeSpan.FromMilliseconds(durationMs);
        return animation;
    }

    private void ResetBrandVisuals()
    {
        BrandIcon.Opacity = 1;
        BrandWordmark.Opacity = 1;
        ResetVisual(BrandIcon);
        ResetVisual(BrandWordmark);
    }

    private static void ResetVisual(FrameworkElement element)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
        }
        catch { }
    }

    // 让合成器先提交启动画面，再让 UI 线程同步构造主页。最小化时可能没有渲染回调。
    internal async Task WaitForFirstFrameAsync()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRendering(object? sender, object args) => ready.TrySetResult();

        CompositionTarget.Rendering += OnRendering;
        try { await Task.WhenAny(ready.Task, Task.Delay(350)); }
        finally { CompositionTarget.Rendering -= OnRendering; }
    }
}
