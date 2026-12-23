using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace ALHPro.Views;

/// <summary>仅在勾选状态实际改变时淡入淡出，布局始终使用面板的自然高度。</summary>
internal static class FoldAnimator
{
    private const int OpenFadeMs = 240;
    private const int CloseFadeMs = 165;

    private sealed class State
    {
        public bool Open;
        public Storyboard? Story;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, State> States = new();

    private static bool SystemAnimationsEnabled()
    {
        try { return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled; }
        catch { return false; }
    }

    private static State GetState(FrameworkElement panel) =>
        States.GetValue(panel, static p => new State { Open = p.Visibility == Visibility.Visible });

    public static void Attach(FrameworkElement? panel)
    {
        if (panel != null) GetState(panel);
    }

    public static bool IsOpen(FrameworkElement? panel) => panel != null && GetState(panel).Open;

    private static void Stop(State state)
    {
        var previous = state.Story;
        state.Story = null;
        try { previous?.Stop(); } catch { }
    }

    private static void Finish(FrameworkElement panel, State state)
    {
        // 先隐藏再停止动画，避免释放 HoldEnd 时闪出末帧。
        panel.Visibility = state.Open ? Visibility.Visible : Visibility.Collapsed;
        Stop(state);
        panel.Opacity = 1;
    }

    public static void SetOpen(FrameworkElement? panel, bool show, bool instant = false)
    {
        if (panel == null) return;
        var state = GetState(panel);
        if (!instant && state.Open == show &&
            (state.Story != null || (panel.Visibility == Visibility.Visible) == show)) return;

        state.Open = show;
        if (instant || panel.XamlRoot == null || !SystemAnimationsEnabled())
        {
            Finish(panel, state);
            return;
        }

        // 快速反向点击时，从当前亮度继续，旧 Completed 不能再折叠已重新打开的面板。
        double from = panel.Visibility == Visibility.Visible ? Math.Clamp(panel.Opacity, 0, 1) : 0;
        Stop(state);
        if (show ? from >= 0.999 : from <= 0.001)
        {
            Finish(panel, state);
            return;
        }
        try
        {
            panel.Opacity = from;
            panel.Visibility = Visibility.Visible;
            var fade = new DoubleAnimation
            {
                From = from,
                To = show ? 1 : 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(show ? OpenFadeMs : CloseFadeMs)),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(fade, panel);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var story = new Storyboard();
            story.Children.Add(fade);
            story.Completed += (_, _) =>
            {
                if (ReferenceEquals(state.Story, story)) Finish(panel, state);
            };
            state.Story = story;
            story.Begin();
        }
        catch (Exception ex)
        {
            Finish(panel, state);
            AppLogger.Warn($"面板动效不可用: {ex.Message}");
        }
    }
}
