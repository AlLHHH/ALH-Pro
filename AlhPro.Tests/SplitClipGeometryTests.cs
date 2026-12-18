using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 「左右对比」拖分割线时，画面切分必须跟着线走。
/// 2026-11-24 用户的反馈是「线能拖，画面不跟着变」——根因是两个变量各写各的。
/// 这里把切分算法钉死：线在哪，左右两块裁剪就在哪，且两块加起来正好铺满画面。
/// </summary>
public sealed class SplitClipGeometryTests
{
	[Theory]
	[InlineData(0.5)]
	[InlineData(0.2)]
	[InlineData(0.8)]
	[InlineData(0.02)]
	[InlineData(0.98)]
	public void LeftClipEndsWhereSplitLineIs(double ratio)
	{
		var (left, right) = SplitClipGeometry.Clip(0.0, 1000.0, ratio, 600.0);
		double x = SplitClipGeometry.SplitX(0.0, 1000.0, ratio);

		Assert.Equal(x, left.X + left.W, 1);
		Assert.Equal(x, right.X, 1);
	}

	[Fact]
	public void TwoClipsCoverTheWholeFrameWithoutGap()
	{
		var (left, right) = SplitClipGeometry.Clip(40.0, 800.0, 0.35, 600.0);

		Assert.Equal(0.0, left.X, 1);
		Assert.Equal(880.0, right.X + right.W, 1);
		Assert.Equal(left.X + left.W, right.X, 1);
	}

	[Fact]
	public void RatioIsClampedSoNeitherSideDisappears()
	{
		var (l0, r0) = SplitClipGeometry.Clip(0.0, 1000.0, -5.0, 500.0);
		var (l1, r1) = SplitClipGeometry.Clip(0.0, 1000.0, 5.0, 500.0);

		Assert.True(l0.W >= 1.0 && r0.W >= 1.0);
		Assert.True(l1.W >= 1.0 && r1.W >= 1.0);
		Assert.Equal(20.0, l0.W, 1);
		Assert.Equal(980.0, l1.W, 1);
	}

	[Fact]
	public void DraggingChangesClipEveryStep()
	{
		double prev = -1.0;
		for (int i = 20; i <= 80; i++)
		{
			double x = SplitClipGeometry.SplitX(0.0, 900.0, i / 100.0);
			Assert.True(x > prev);
			prev = x;
		}
	}

	[Fact]
	public void ZeroHeightAreaStillProducesUsableRect()
	{
		var (left, right) = SplitClipGeometry.Clip(0.0, 600.0, 0.5, 0.0);

		Assert.True(left.H >= 1.0);
		Assert.True(right.H >= 1.0);
	}

	[Fact]
	public void WideAreaFollowsWidthAndKeepsAspect()
	{
		var (w, h) = SplitClipGeometry.Fit(1000.0, 400.0, 16.0 / 9.0);

		Assert.Equal(400.0, h, 1);
		Assert.Equal(711.11, w, 1);
	}

	[Fact]
	public void NarrowAreaFollowsWidth()
	{
		var (w, h) = SplitClipGeometry.Fit(300.0, 600.0, 2.0);

		Assert.Equal(300.0, w, 1);
		Assert.Equal(150.0, h, 1);
	}
}
