using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace ALHPro.Views;

/// <summary>
/// 页面共用的展开/收起动效工具：
/// - 展开：先在完全透明态（Opacity = 0）下一次性落定自然布局（Height = NaN），
///   杜绝首帧闪现与动画结束时的二次高度跳变，随后纯 GPU 合成淡入（130ms CubicEaseOut），无位移抖动；
/// - 收起：纯 GPU 合成柔和淡出（80ms CubicEaseIn）后折叠，零布局重排卡顿与错位；
/// - 默认启用动画，同时尊重 Windows 系统「减少动画」开关（UISettings.AnimationsEnabled）；
///   查询系统设置失败或动画启动出错时，安全退回直接切换 Visibility。
/// 【免费版适配】不依赖专业版私有设置项，自包含系统动效开关判断。
/// </summary>
internal static class FoldAnimator
{
    private const int OpenFadeMs = 130;
    private const int CloseFadeMs = 80;
    private static readonly Dictionary<FrameworkElement, Storyboard> Stories = new();
    private static readonly Dictionary<FrameworkElement, bool> TargetOpen = new();
    private static readonly Dictionary<FrameworkElement, int> Generations = new();
    private static readonly Dictionary<FrameworkElement, Thickness> BaseMargins = new();

    private static bool SystemAnimationsEnabled()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        }
        catch
        {
            // 拿不到系统动效设置时直接走 Visibility 切换，避免动画路径出异常。
            return false;
        }
    }

    public static void Attach(FrameworkElement? panel)
    {
        if (panel == null) return;
        BaseMargins[panel] = panel.Margin;
    }

    public static bool IsOpen(FrameworkElement? panel)
    {
        if (panel == null) return false;
        if (TargetOpen.TryGetValue(panel, out bool open)) return open;
        return panel.Visibility == Visibility.Visible;
    }

    public static void SetOpen(FrameworkElement? panel, bool show, bool instant = false)
    {
        if (panel == null) return;
        bool doInstant = instant || !panel.IsLoaded || !SystemAnimationsEnabled();
        if (!doInstant && Stories.ContainsKey(panel) && TargetOpen.TryGetValue(panel, out bool cur) && cur == show)
        {
            return;
        }
        double curOp = (panel.Visibility == Visibility.Visible) ? panel.Opacity : 0.0;
        StopStory(panel);
        TargetOpen[panel] = show;
        if (show)
        {
            Open(panel, doInstant, curOp);
        }
        else
        {
            Close(panel, doInstant, curOp);
        }
    }

    private static void StopStory(FrameworkElement panel)
    {
        if (Stories.TryGetValue(panel, out Storyboard? sb))
        {
            try { sb.Stop(); } catch { }
            Stories.Remove(panel);
        }
    }

    private static Thickness BaseMarginOf(FrameworkElement panel)
        => BaseMargins.TryGetValue(panel, out Thickness m) ? m : panel.Margin;

    private static void Instant(FrameworkElement panel, bool show)
    {
        TargetOpen[panel] = show;
        panel.Height = double.NaN;
        panel.Margin = BaseMarginOf(panel);
        panel.Opacity = 1.0;
        panel.Clip = null;
        panel.RenderTransform = null;
        panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private static DoubleAnimation MakeOpacityAnim(double from, double to, double ms, EasingFunctionBase ease)
    {
        return new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            EasingFunction = ease,
            EnableDependentAnimation = false
        };
    }

    private static void Open(FrameworkElement panel, bool instant, double curOp)
    {
        if (instant)
        {
            Instant(panel, true);
            return;
        }
        if (panel.Visibility == Visibility.Visible && double.IsNaN(panel.Height) && panel.Opacity >= 0.99 && panel.RenderTransform == null)
        {
            return;
        }
        Thickness baseMargin = BaseMarginOf(panel);
        double fromOp = Math.Clamp(curOp, 0.0, 1.0);
        // 关键：必须先将 Opacity 置为 fromOp（折叠态即为 0），再切换 Visibility = Visible，
        // 彻底杜绝展开首帧闪出完整内容，且全程不施加 TranslateY/Height 变化，零位移零跳动。
        panel.Opacity = fromOp;
        panel.Height = double.NaN;
        panel.Margin = baseMargin;
        panel.Clip = null;
        panel.RenderTransform = null;
        panel.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();
        var oAnim = MakeOpacityAnim(fromOp, 1.0, OpenFadeMs, ease);
        Storyboard.SetTarget(oAnim, panel);
        Storyboard.SetTargetProperty(oAnim, "Opacity");
        sb.Children.Add(oAnim);

        int gen = Generations.TryGetValue(panel, out int g) ? g + 1 : 1;
        Generations[panel] = gen;
        sb.Completed += (_, _) =>
        {
            if (!Generations.TryGetValue(panel, out int cur) || cur != gen) return;
            Stories.Remove(panel);
            panel.Opacity = 1.0;
            panel.Height = double.NaN;
            panel.Margin = baseMargin;
            panel.Clip = null;
            panel.RenderTransform = null;
        };
        Stories[panel] = sb;
        try
        {
            sb.Begin();
        }
        catch (Exception ex)
        {
            Stories.Remove(panel);
            try { ALHPro.AppLogger.Warn($"[FoldAnimator#open] {ex.GetType().Name}: {ex.Message}"); } catch { }
            Instant(panel, true);
        }
    }

    private static void Close(FrameworkElement panel, bool instant, double curOp)
    {
        if (instant || panel.Visibility != Visibility.Visible)
        {
            Instant(panel, false);
            return;
        }
        Thickness baseMargin = BaseMarginOf(panel);
        double fromOp = Math.Clamp(curOp, 0.0, 1.0);
        panel.Clip = null;
        panel.RenderTransform = null;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var sb = new Storyboard();
        var oAnim = MakeOpacityAnim(fromOp, 0.0, CloseFadeMs, ease);
        Storyboard.SetTarget(oAnim, panel);
        Storyboard.SetTargetProperty(oAnim, "Opacity");
        sb.Children.Add(oAnim);

        int gen = Generations.TryGetValue(panel, out int g) ? g + 1 : 1;
        Generations[panel] = gen;
        sb.Completed += (_, _) =>
        {
            if (!Generations.TryGetValue(panel, out int cur) || cur != gen) return;
            Stories.Remove(panel);
            panel.Visibility = Visibility.Collapsed;
            panel.Height = double.NaN;
            panel.Margin = baseMargin;
            panel.Opacity = 1.0;
            panel.Clip = null;
            panel.RenderTransform = null;
        };
        Stories[panel] = sb;
        try
        {
            sb.Begin();
        }
        catch (Exception ex)
        {
            Stories.Remove(panel);
            try { ALHPro.AppLogger.Warn($"[FoldAnimator#close] {ex.GetType().Name}: {ex.Message}"); } catch { }
            Instant(panel, false);
        }
    }
}
