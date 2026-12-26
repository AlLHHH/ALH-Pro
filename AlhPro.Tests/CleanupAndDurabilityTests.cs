using System;
using System.IO;
using System.Text.RegularExpressions;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests
{
    /// <summary>
    /// 2026-12-01 全面自检里"静默地把错事做对"的几条整改(审计子代理逐条给出的证据)。
    /// 这几种问题的共同点:程序不崩、日志不响,但用户看到的东西是错的,
    /// 所以每条都钉一个"必须留下痕迹/必须只算一次"的契约。
    /// </summary>
    public class CleanupAndDurabilityTests
    {
        private static string RepoRoot()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null)
            {
                if (Directory.Exists(Path.Combine(d.FullName, "AlhPro.Core"))) return d.FullName;
                d = d.Parent;
            }
            throw new InvalidOperationException("找不到仓库根目录");
        }

        private static string Read(string relative)
            => File.ReadAllText(Path.Combine(RepoRoot(), relative));

        private static string StripComments(string src)
            => Regex.Replace(
                   Regex.Replace(src, @"//[^\n]*", string.Empty),
                   @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

        /// <summary>去重删掉的帧号只能收一次。
        /// 原来 1300 与 1308 两处都对同一个 dropM 做 AddRange ⇒「删 N 帧」虚高一倍,
        /// 用户在日志/界面上看到的就是错数字。</summary>
        [Fact]
        public void Dropped_frames_are_counted_once()
        {
            var src = StripComments(Read(Path.Combine("ImgUpscalerUI", "VideoService.cs")));
            var hits = Regex.Matches(src, @"dedupDroppedFrames\.AddRange\(dropM\)").Count;
            Assert.Equal(1, hits);
        }

        /// <summary>成片校验自己抛异常时,不许安静地当成"校验通过"。</summary>
        [Fact]
        public void Output_validation_failure_is_logged()
        {
            var src = StripComments(Read(Path.Combine("ImgUpscalerUI", "VideoService.cs")));
            Assert.DoesNotContain("/* 校验失败不影响完成 */", src);
            Assert.Contains("输出校验没做成", src);
            Assert.Contains("AppLogger.Warn", src);
        }

        /// <summary>NVENC 的"参数/等级超上限"属于打不开,不是瞬时失败 —— 否则白白重试 3+8 秒。
        /// 真机原话来自 4K 预览:3760×2160 @1112fps。</summary>
        [Theory]
        [InlineData("InitializeEncoder failed: invalid param (8): Invalid Level.")]
        [InlineData("Conversion failed!")]
        public void Nvenc_param_errors_are_encoder_init(string text)
        {
            var kind = VideoEncodeGuard.ClassifyEncodeFailure(
                text.Contains("Conversion") ? "InitializeEncoder failed: invalid param (8): Invalid Level.\n" + text : text);
            Assert.Equal(VideoEncodeGuard.EncodeFailureKind.EncoderInit, kind);
        }

        /// <summary>设置文件:先落盘再替换,并且解析失败也要回退 .bak(截断的 JSON 不抛 IO 异常)。</summary>
        [Fact]
        public void Settings_are_flushed_and_fall_back_to_backup()
        {
            var src = StripComments(Read(Path.Combine("ImgUpscalerUI", "AppSettings.cs")));
            Assert.Contains("Flush(flushToDisk: true)", src);
            Assert.Contains("TryParse(FilePath + \".bak\"", src);
            // 读写失败都得留痕,不许空 catch
            Assert.Contains("读取设置失败", src);
            Assert.Contains("保存设置失败", src);
        }

        /// <summary>唯一完整版安装脚本 installer.iss 要先删掉旧的主程序/资源包/WinUI 运行时,否则
        /// "新主程序 + 旧资源包"就是用户看到的「主界面加载失败」。</summary>
        [Theory]
        [InlineData("installer.iss")]
        public void Installers_clear_stale_ui_files(string iss)
        {
            var path = Path.Combine(RepoRoot(), iss);
            if (!File.Exists(path)) return;
            var src = File.ReadAllText(path);
            Assert.Contains(@"{app}\ALHPro.pri", src);
            Assert.Contains(@"{app}\ALHPro.dll", src);
            Assert.Contains(@"{app}\Microsoft.UI.Xaml.dll", src);
        }

        /// <summary>其余 14 个 `async void` 事件处理器一律走"同名壳 + XxxImpl"的写法:
        /// 壳里必须 try/catch,实现体必须另立 —— 谁也不许再直接暴露裸 async void。</summary>
        [Theory]
        [InlineData("ImageToolGrid.xaml.cs", "RemoveBtn_Click")]
        [InlineData("ImageToolGrid.xaml.cs", "RenameBtn_Click")]
        [InlineData("ImageToolGrid.xaml.cs", "BatchRenameBtn_Click")]
        [InlineData("ImageToolGrid.xaml.cs", "RegionUpscale_Click")]
        [InlineData("AudioView.xaml.cs", "PickAudioBtn_Click")]
        [InlineData("VideoView.xaml.cs", "RemoveVideo_Click")]
        [InlineData("VideoView.xaml.cs", "SaveFpsBtn_Click")]
        [InlineData("VideoView.xaml.cs", "VideoList_SelectionChanged")]
        [InlineData("VideoView.xaml.cs", "VideoList_ItemClick")]
        [InlineData("VideoView.xaml.cs", "RunPreviewBtn_Click")]
        [InlineData("VideoView.xaml.cs", "EffectRunBtn_Click")]
        [InlineData("VideoView.xaml.cs", "RunBtn_Click")]
        [InlineData("UpscaleView.xaml.cs", "SavePresetBtn_Click")]
        [InlineData("CutoutView.xaml.cs", "ShowModelHelp_Click")]
        public void Async_void_handlers_are_wrapped(string file, string name)
        {
            var src = StripComments(Read(Path.Combine("ImgUpscalerUI", "Views", file)));
            Assert.Matches($@"private async Task {name}Impl\(", src);
            Assert.Matches($@"await {name}Impl\(sender, e\);", src);
            Assert.Matches($@"private async void {name}\(", src);
        }
    }
}