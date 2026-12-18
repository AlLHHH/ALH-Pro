// 分割线几何:纯函数,便于单测。
// 为什么单独抽出来:预览页 A/B 分割线的横坐标必须只由「比例 + 当前可用区域 + 素材宽高」决定,
// 与窗口上一次的尺寸无关;之前把它混在 code-behind 里,窗口一改大小就只能靠人眼截图判断对错。
namespace AlhPro.Core;

public static class SplitterGeometry
{
	/// <summary>
	/// 计算分割线在可用区域内的横坐标(相对可用区域左边缘)。
	/// 素材有宽高时按 letterbox 内侧的实际画面宽度算,避免线跑到黑边上;
	/// 素材宽高未知(预览还没就绪)时退化成按可用宽度直接取比例。
	/// </summary>
	public static double ScreenX(double ratio, double areaWidth, double areaHeight, double loadedWidth, double loadedHeight)
	{
		if (loadedWidth <= 0.0 || loadedHeight <= 0.0 || areaHeight <= 8.0)
		{
			return areaWidth * ratio;
		}
		double aspect = loadedWidth / loadedHeight;
		double shownWidth = ((areaWidth / areaHeight > aspect) ? (areaHeight * aspect) : areaWidth);
		return (areaWidth - shownWidth) / 2.0 + shownWidth * Math.Clamp(ratio, 0.0, 1.0);
	}
}
