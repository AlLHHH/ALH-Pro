using System;

namespace AlhPro.Core;

/// <summary>
/// 「左右对比」画面切分的几何计算。
/// 【2026-11-24】从 VideoView.xaml.cs 抽出来,目的是让「拖分割线画面跟着变」这件事
/// 能被单元测试钉住 —— 之前这条线的位置和画面的切分点是两套变量,线动了画面不动,
/// 靠人眼看截图才发现。这里只做纯数学:给定画面区尺寸、画面实际宽度与分割比例,
/// 算出左右两个宿主容器该显示的矩形。
/// </summary>
public static class SplitClipGeometry
{
	public readonly record struct Rect(double X, double Y, double W, double H);

	/// <summary>分割线的横向像素位置(已含黑边)。</summary>
	public static double SplitX(double padX, double frameW, double ratio)
	{
		double r = Math.Clamp(ratio, 0.02, 0.98);
		return Math.Round(padX + Math.Max(0.0, frameW) * r);
	}

	/// <summary>
	/// 左右两块裁剪区域。左侧显示 [0, x),右侧显示 [x, 画面右端)。
	/// 宽度至少 1 像素,避免比例为 0 时 RectangleGeometry 抛异常或整块消失。
	/// </summary>
	public static (Rect Left, Rect Right) Clip(double padX, double frameW, double ratio, double areaH)
	{
		double w = Math.Max(0.0, frameW);
		double h = Math.Max(1.0, Math.Round(areaH));
		double x = SplitX(padX, w, ratio);
		double total = Math.Round(w + 2.0 * Math.Max(0.0, padX));
		double leftW = Math.Max(1.0, x);
		double rightW = Math.Max(1.0, Math.Max(0.0, total - x));
		return (new Rect(0.0, 0.0, leftW, h), new Rect(Math.Max(0.0, x), 0.0, rightW, h));
	}

	/// <summary>画面在容器里按比例适配后的宽度(含上下黑边时为高度优先)。</summary>
	public static (double FrameW, double FrameH) Fit(double areaW, double areaH, double aspect)
	{
		double a = (aspect > 0.05) ? aspect : 16.0 / 9.0;
		double w = Math.Max(0.0, areaW);
		double h = Math.Max(0.0, areaH);
		double fw = h * a;
		double fh = h;
		if (fw > w)
		{
			fw = w;
			fh = (a > 0.0) ? (fw / a) : h;
		}
		return (fw, fh);
	}
}
