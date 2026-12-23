using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 专业版预览同步架构契约（2026-12 对齐）：
///   · 同速采样播放偏差，避免反复调速导致解码时钟停顿；
///   · 卷帘拖拽零重排（只更新 SplitClipGeometry 裁剪矩形）；
///   · BothViewports 原生双视口；
///   · 单 Owner 热回绕防闪黑；
///   · 退出释放全部播放器；
///   · 胶片缩略图轨（%TEMP%\ALHPro\tlthumb，ffmpeg 逐帧/整轨缓存）；
///   · 不使用 DualFramePresenter / Vortice；
///   · 临时产物隔离在 %TEMP%\ALHPro\preview。
/// </summary>
public sealed class PreviewSyncArchitectureTests
{
	private static string Src() => File.ReadAllText(Find("ImgUpscalerUI/Views/VideoView.xaml.cs"));
	private static string Xaml() => File.ReadAllText(Find("ImgUpscalerUI/Views/VideoView.xaml"));

	private static string Find(string rel)
	{
		DirectoryInfo? dir = new(AppContext.BaseDirectory);
		while (dir != null)
		{
			string p = Path.Combine(dir.FullName, rel.Replace('/', Path.DirectorySeparatorChar));
			if (File.Exists(p))
			{
				return p;
			}
			dir = dir.Parent;
		}
		throw new FileNotFoundException(rel);
	}

	private static string Flatten(string s) => Regex.Replace(s, @"\s+", "");

	private static string MethodBody(string src, string signature)
	{
		int at = src.IndexOf(signature, StringComparison.Ordinal);
		Assert.True(at >= 0, "找不到方法: " + signature);
		int brace = src.IndexOf('{', at);
		Assert.True(brace > at, "方法缺少方法体: " + signature);
		int depth = 0;
		for (int i = brace; i < src.Length; i++)
		{
			if (src[i] == '{') depth++;
			else if (src[i] == '}')
			{
				depth--;
				if (depth == 0)
					return src.Substring(at, i - at + 1);
			}
		}
		throw new InvalidOperationException("大括号不配对: " + signature);
	}

	private static int CountOccurrences(string haystack, string needle)
	{
		int n = 0, at = 0;
		while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
		{
			n++;
			at += needle.Length;
		}
		return n;
	}

	[Fact]
	public void 双流同速且采样时不写Position()
	{
		string src = Src();
		string body = MethodBody(src, "private void ObservePairClock(");
		string flat = Flatten(body);
		Assert.Contains("SetPlayerRate(left,baseRate);", flat);
		Assert.Contains("SetPlayerRate(right,baseRate);", flat);
		Assert.Contains("clock.Observe(signed,Environment.TickCount64);", flat);
		Assert.DoesNotContain("baseRate*", flat);
		Assert.Contains("doublewant=left.Position.TotalSeconds-EffectiveOrigStart;", flat);
		Assert.DoesNotContain(".Position=", flat);
		// 两处调用：双视口 50ms 时钟 / 对比看门狗
		string all = Flatten(src);
		Assert.Contains("ObservePairClock(playbackSession,playbackSession2,", all);
		Assert.Contains("ObservePairClock(mediaPlaybackSession2,mediaPlaybackSession,baseRate,isCmp:true);", all);
	}

	[Fact]
	public void 卷帘拖拽零重排只更新裁剪矩形()
	{
		string src = Src();
		string body = Flatten(MethodBody(src, "private void CmpSplitHandle_PointerMoved("));
		Assert.Contains("ApplySplitClipOnly();", body);
		// 拖动手感要求：尺寸没变时不再走 ApplyTwoFileLayout 全量重排（只留首次尚未量到尺寸的兜底一次）。
		Assert.Equal(1, CountOccurrences(body, "ApplyTwoFileLayout();"));
		Assert.Contains("if(_splitFrameVw<=1.0){ApplyTwoFileLayout();}", body);

		string clip = Src();
		int clipAt = clip.IndexOf("private void ApplySplitClipOnly(", StringComparison.Ordinal);
		Assert.True(clipAt > 0);
		string clipBody = Flatten(clip.Substring(clipAt, Math.Min(2000, clip.Length - clipAt)));
		Assert.Contains("SplitClipGeometry.Clip(_splitFramePadX,_splitFrameVw,_compareSplit,ah);", clipBody);
		Assert.Contains("PreviewPlayerHost.Clip=_splitClipTop;", clipBody);
		Assert.Contains("EffectPlayerHost.Clip=_splitClipBottom;", clipBody);
	}

	[Fact]
	public void 两者同时使用BothViewports原生双视口()
	{
		string xaml = Xaml();
		Assert.Contains("x:Name=\"BothViewports\"", xaml);
		Assert.Contains("x:Name=\"BothColL\" Width=\"*\"", xaml);
		Assert.Contains("x:Name=\"BothColR\" Width=\"*\"", xaml);
		Assert.Contains("x:Name=\"BothPlayerL\"", xaml);
		Assert.Contains("x:Name=\"BothPlayerR\"", xaml);

		string src = Src();
		string activeBody = Flatten(MethodBody(src, "private MediaPlaybackSession? ActiveBarSession()"));
		Assert.Contains("if(_bothMode){MediaPlaybackSession?both=BothPlayerL?.MediaPlayer?.PlaybackSession;", activeBody);
		string bothBody = Flatten(MethodBody(src, "private bool ApplyBothMode(bool on)"));
		Assert.Contains("BothViewports.Visibility=((!on)?Visibility.Collapsed:Visibility.Visible);", bothBody);
		Assert.Contains("BothPlayerL.SetMediaPlayer(newMediaPlayer", bothBody);
		Assert.Contains("BothPlayerR.SetMediaPlayer(newMediaPlayer", bothBody);
		Assert.Contains("StartBothSync();", bothBody);
	}

	[Fact]
	public void 看门狗不再强制重播成片播放器()
	{
		string src = Src();
		// 旧版 _bothTimer 每 200ms 硬拉一次 EffectPlayer.Play()，会破坏用户暂停与片尾。
		Assert.DoesNotContain("barMp.Play();", src);
		Assert.DoesNotContain("barMp?.PlaybackSession", src);
		// 新架构改由 SyncBothRateOnly 仅同步倍率。
		Assert.Contains("private void SyncBothRateOnly(MediaPlayer? left, MediaPlayer? right)", src);
		Assert.Contains("double rate = ((_cmpRate > 0.0) ? _cmpRate : 1.0);", src);
	}

	[Fact]
	public void 单Owner热回绕防闪黑_原生循环关闭且带起跑线等待与静默窗()
	{
		string src = Src();
		string loopBody = Flatten(MethodBody(src, "private void LoopSeg_Click("));
		Assert.Contains("_loopSeg=LoopSegBtn?.IsChecked==true;", loopBody);
		// 原生循环始终关闭（单 Owner：由同步时钟统一回卷）。
		Assert.Contains("BothPlayerL.MediaPlayer.IsLoopingEnabled=false;", loopBody);
		Assert.Contains("BothPlayerR.MediaPlayer.IsLoopingEnabled=false;", loopBody);
		Assert.Contains("CmpPlayerBottom.MediaPlayer.IsLoopingEnabled=false;", loopBody);
		Assert.Contains("单owner", loopBody);

		string flat = Flatten(src);
		Assert.Contains("_cmpWrapArmed=true;", flat);
		Assert.Contains("boolshouldWrap=_loopSeg&&_cmpUserPlaying&&(effWrapped||srcWrapped||(nearEnd&&_cmpWrapArmed))&&(nowTick-_cmpLastWrapAt>=320);", flat);
		Assert.Contains("boolinCmpWrapQuiet=(nowTick-_cmpLastWrapAt)<500;", flat);
		Assert.Contains("boolinBothWrapQuiet=(nowBoth-_bothLastWrapAt)<500;", flat);
		Assert.Contains("leftWaitStartAt=nowBoth;", flat);
		Assert.Contains("bottomWaitStartAt=nowSplit;", flat);
		Assert.Contains("PreviewPairClock.CanResumeOriginal(rRel,num3,nowBoth-leftWaitStartAt)", flat);
		Assert.Contains("num2>=0.02||(nowSplit-bottomWaitStartAt)>=350", flat);
	}

	[Fact]
	public void 退出预览释放全部播放器与定时器()
	{
		string src = Src();
		string closeBody = Flatten(MethodBody(src, "private void PreviewClose_Click("));
		Assert.Contains("MediaPlayerElement[]array=newMediaPlayerElement[4]{PreviewPlayer,EffectPlayer,CmpPlayerTop,CmpPlayerBottom};", closeBody);
		Assert.Contains("mediaPlayerElement.Source=null;", closeBody);
		Assert.Contains("ApplyBothMode(on:false);", closeBody);
		Assert.Contains("ApplySplitMode(on:false);", closeBody);
		Assert.Contains("StopBothSync();", closeBody);
		Assert.Contains("StopSplitSync();", closeBody);
		Assert.Contains("EnsureCompareWatchdog(on:false);", closeBody);
		Assert.Contains("SetCompareSync(on:false);", closeBody);
		Assert.Contains("ReleaseBarSync();", closeBody);
		Assert.Contains("_bothTimer?.Stop();", closeBody);
		Assert.Contains("_splitTimer?.Stop();", closeBody);
		// 双视口退出清 MediaPlayer。
		string bothBody = Flatten(MethodBody(src, "private bool ApplyBothMode(bool on)"));
		Assert.Contains("BothPlayerL?.SetMediaPlayer(null);", bothBody);
		Assert.Contains("BothPlayerR?.SetMediaPlayer(null);", bothBody);
		// 离页时六条播放器全部暂停。
		Assert.Contains("MediaPlayerElement?[]all={PreviewPlayer,EffectPlayer,CmpPlayerTop,CmpPlayerBottom,BothPlayerL,BothPlayerR};", Flatten(src));
	}

	[Fact]
	public void 胶片缩略图轨使用隔离临时目录与ffmpeg缓存()
	{
		string src = Src();
		Assert.Contains("private const int TimelineThumbCount = 12;", src);
		Assert.Contains("private async void EnsureTimelineThumbsAsync(string path)", src);
		Assert.Contains("EnsureTimelineThumbsAsync(item.Path);", src);
		Assert.Contains("await RunFfmpegQuietAsync(", src);
		string flat = Flatten(src);
		Assert.Contains("System.IO.Path.Combine(VideoService.PickTempRoot(),\"ALHPro\",\"tlthumb\"", flat);
		string xaml = Xaml();
		Assert.Contains("x:Name=\"PrevTimeline\"", xaml);
		Assert.Contains("x:Name=\"PrevThumbs\"", xaml);
	}

	[Fact]
	public void 预览临时文件隔离在TEMP的ALHPro_preview目录()
	{
		string flat = Flatten(Src());
		Assert.Contains("System.IO.Path.Combine(VideoService.PickTempRoot(),\"ALHPro\",\"preview\")", flat);
		Assert.Contains("Path.Combine(VideoService.PickTempRoot(),\"ALHPro\",\"preview\")", flat);
		// 清理逻辑覆盖 preview 目录；对齐原片短片也写在 preview 目录。
		Assert.Contains("BuildAlignedOrigPreviewClipAsync", Src());
	}

	[Fact]
	public void 不使用DualFramePresenter或Vortice交换链()
	{
		string root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Find("ImgUpscalerUI/Views/VideoView.xaml.cs"))))!;
		var files = Directory.GetFiles(Path.Combine(root, "ImgUpscalerUI"), "*.*", SearchOption.AllDirectories)
			.Concat(Directory.GetFiles(Path.Combine(root, "AlhPro.Core"), "*.*", SearchOption.AllDirectories))
			.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
				|| f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
				|| f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
			.Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
				&& !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
			.ToArray();
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			string text = File.ReadAllText(file);
			Assert.DoesNotContain("DualFramePresenter", text);
			Assert.DoesNotContain("DualSurface", text);
			Assert.DoesNotContain("using Vortice", text);
			Assert.DoesNotContain("Vortice.Direct3D11", text);
			Assert.DoesNotContain("PackageReference Include=\"Vortice", text);
		}
	}
}
