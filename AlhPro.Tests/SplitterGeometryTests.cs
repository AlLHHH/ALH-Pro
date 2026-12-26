using System;
using System.IO;
using System.Text.RegularExpressions;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests
{
	/// <summary>
	/// 预览的 A/B 分割线几何与接线。用户报过「调整窗口大小、全屏之后分割线留在原地」。
	/// 这里钉两件事:位置只由 (比例, 可用区域, 素材宽高) 决定;控件从左边量,不靠居中基准。
	/// </summary>
	public class SplitterGeometryTests
	{
		private static string Flatten(string source) => Regex.Replace(source, @"\s+", "");

		private static string Read(params string[] parts)
		{
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI", "ImgUpscalerUI.csproj")))
				dir = dir.Parent;
			Assert.NotNull(dir);
			return File.ReadAllText(Path.Combine(dir!.FullName, Path.Combine(parts)));
		}

		private static string MethodBody(string source, string signature)
		{
			int start = source.IndexOf(signature, StringComparison.Ordinal);
			Assert.True(start >= 0, "找不到方法 " + signature);
			int end = source.IndexOf("\n\tprivate ", start + signature.Length, StringComparison.Ordinal);
			Assert.True(end > start, "找不到方法结尾 " + signature);
			return source.Substring(start, end - start);
		}

		[Fact]
		public void 宽度变了分割线跟着按比例走_不会留在旧像素()
		{
			// 三档宽度取自实测日志:可视宽 824 / 1124 / 2000,素材 1280x720,比例 0.5。
			Assert.Equal(412.0, SplitterGeometry.ScreenX(0.5, 824.0, 776.0, 1280, 720), 3);
			Assert.Equal(562.0, SplitterGeometry.ScreenX(0.5, 1124.0, 776.0, 1280, 720), 3);
			Assert.Equal(1000.0, SplitterGeometry.ScreenX(0.5, 2000.0, 1096.0, 1280, 720), 3);
		}

		[Fact]
		public void 比例为零和一时贴住画面两端()
		{
			Assert.Equal(0.0, SplitterGeometry.ScreenX(0.0, 1000.0, 562.5, 1920, 1080), 3);
			Assert.Equal(1000.0, SplitterGeometry.ScreenX(1.0, 1000.0, 562.5, 1920, 1080), 3);
		}

		[Fact]
		public void 比例越界会被夹住()
		{
			Assert.Equal(0.0, SplitterGeometry.ScreenX(-0.4, 1000.0, 562.5, 1920, 1080), 3);
			Assert.Equal(1000.0, SplitterGeometry.ScreenX(3.5, 1000.0, 562.5, 1920, 1080), 3);
		}

		[Fact]
		public void 宽画面按letterbox内侧算_分割线不跑到黑边()
		{
			// 区域 1000x1000(高),素材 1920x1080(16:9):画面实际只占 1000x562.5,上下各留黑边。
			Assert.Equal(250.0, SplitterGeometry.ScreenX(0.25, 1000.0, 1000.0, 1920, 1080), 3);
		}

		[Fact]
		public void 素材尺寸未知时退化成按可用宽度取比例()
		{
			Assert.Equal(500.0, SplitterGeometry.ScreenX(0.5, 1000.0, 400.0, 0, 0), 3);
			Assert.Equal(500.0, SplitterGeometry.ScreenX(0.5, 1000.0, 4.0, 1920, 1080), 3);
		}

		[Fact]
		public void 分割线从左边量_窗口改大小不会沿用上一次的偏移()
		{
			var source = Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
			var body = Flatten(MethodBody(source, "private void PlaceSplitter(double localX)"));
			// 2026-11-24:定位改成 TranslateTransform.X(不再用 Margin),视觉位置由 MoveSplitVisual 统一写。
			Assert.Contains("MoveSplitVisual(", body);
			// 偏移只在缩放视图真的可见时才减, A/B 双视口下 ZoomScroll 是隐藏的,
			// 它里面留着上一次的 HorizontalOffset,照减会把线拽到偏左。
			Assert.Contains("ZoomScroll.Visibility==Visibility.Visible", body);
			Assert.DoesNotContain("CompareSplitter.HorizontalAlignment=HorizontalAlignment.Center;", body);

			var mover = Flatten(MethodBody(source, "private void MoveSplitVisual("));
			Assert.Contains("TranslateTransform", mover);
			Assert.Contains(".X=", mover);
			Assert.Contains("CompareSplitter", mover);
			Assert.Contains("CmpSplitHandle", mover);
		}

		[Fact]
		public void 窗口尺寸变化时会重算分割线位置()
		{
			var body = Flatten(MethodBody(Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs"), "private void RefreshSplitterPlacement()"));
			// 遮罩 / 双文件 / 单文件对比三条路径都必须重算,不能只留遮罩那一条。
			Assert.Contains("PlaceSplitter(_maskPad+_maskVw*Math.Clamp(_compareSplit,0.0,1.0));", body);
			Assert.Contains("PlaceSplitter(Math.Floor(w/2.0));", body);
			Assert.Contains("PlaceSplitter(_origHalfLeft?(w/2.0):LineScreenX(_compareSplit,w,h));", body);
		}

		[Fact]
		public void 定位代码里不留调试日志()
		{
			Assert.DoesNotContain("[分割线诊断]", Read("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
		}
	}
}
