using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests
{
    /// <summary>
    /// 入口处的兜底(2026-12-01 全面自检,用户反馈"拖一下程序就没了"的同一类死法)。
    ///
    /// 形态:`private async void` 是事件处理器,里面 `await` 之后抛出的异常没有人接得住,
    /// 会一路走到进程退出。实际触发条件低到"拖一个压缩包里的文件"——
    /// `Contains(StorageItems)` 为真而 `GetStorageItemsAsync()` 抛 COMException 就够
    /// (MainPage 那份早就为此加了 try,控件自己的拖放入口与选择器漏了)。
    ///
    /// 这里钉两件事:①这些入口方法体里必须有 catch;②收尾/提示写控件要走 OnUiThread。
    /// 注解:注释里会写"catch"这个词,比较前必须先剥注释。
    /// </summary>
    public class UiEntryCrashGuardTests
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

        /// <summary>去掉注释,只留真正的代码。
        /// 顺序必须是"先 // 后 /* */":VideoView 的 /// 注释里曾出现一个没配对的 `/*`,
        /// 若先剥块注释,它会一路吞到几万行之外的下一个 `*/`,把要检查的方法整段吃掉
        /// (2026-12-01:这个 bug 让三条契约测试报"找不到方法",而源码本身是对的)。</summary>
        private static string StripComments(string src)
            => Regex.Replace(
                   Regex.Replace(src, @"//[^\n]*", string.Empty),
                   @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

        private static string View(string file)
            => StripComments(File.ReadAllText(Path.Combine(RepoRoot(), "ImgUpscalerUI", "Views", file)));

        /// <summary>取出签名之后那段方法体(靠花括号配对)。</summary>
        private static string MethodBody(string source, string signature)
        {
            var i = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(i >= 0, "找不到方法:" + signature);
            var start = source.IndexOf('{', i + signature.Length);
            Assert.True(start > 0, "方法没有方法体:" + signature);
            int depth = 0;
            for (int k = start; k < source.Length; k++)
            {
                if (source[k] == '{') depth++;
                else if (source[k] == '}')
                {
                    depth--;
                    if (depth == 0) return source.Substring(start, k - start + 1);
                }
            }
            throw new InvalidOperationException("花括号没配对:" + signature);
        }

        // ---------- 拖放入口:一条读不出来的文件就能退进程 ----------

        [Theory]
        [InlineData("ImageToolGrid.xaml.cs", "private async void DropBorder_Drop(object sender, DragEventArgs e)")]
        [InlineData("AudioView.xaml.cs", "private async void DropAudio_Drop(object sender, DragEventArgs e)")]
        [InlineData("VideoView.xaml.cs", "private async void DropBorder_Drop(object sender, DragEventArgs e)")]
        public void Drop_handlers_never_let_an_exception_escape(string file, string signature)
        {
            var body = MethodBody(View(file), signature);
            Assert.Contains("catch", body);
            Assert.DoesNotContain("ConfigureAwait(false)", body);
        }

        // ---------- 选择器入口:初始化被挡、解码超大图、输出盘被拔 ----------

        [Theory]
        [InlineData("UpscaleView.xaml.cs", "private async void PickBtn_Click(object sender, RoutedEventArgs e)")]
        [InlineData("UpscaleView.xaml.cs", "private async void BrowseOut_Click(object sender, RoutedEventArgs e)")]
        [InlineData("CutoutView.xaml.cs", "private async void PickBtn_Click(object sender, RoutedEventArgs e)")]
        [InlineData("CutoutView.xaml.cs", "private async void BrowseOut_Click(object sender, RoutedEventArgs e)")]
        [InlineData("VideoView.xaml.cs", "private async void PickVideoBtn_Click(object sender, RoutedEventArgs e)")]
        [InlineData("VideoView.xaml.cs", "private async void BrowseOut_Click(object sender, RoutedEventArgs e)")]
        public void Picker_handlers_never_let_an_exception_escape(string file, string signature)
        {
            var body = MethodBody(View(file), signature);
            Assert.Contains("catch", body);
            Assert.DoesNotContain("ConfigureAwait(false)", body);
        }

        // ---------- 音频主循环:原来只有 try + finally ----------

        [Fact]
        public void The_audio_run_handler_has_a_catch()
        {
            var body = MethodBody(View("AudioView.xaml.cs"), "private async void RunBtn_Click(object sender, RoutedEventArgs e)");
            Assert.Contains("catch (Exception ex)", body);
            // 处理中断要把状态行改掉,不能只写日志
            Assert.Contains("处理中断", body);
        }

        // ---------- 收尾/提示写控件必须自我保险 ----------

        [Fact]
        public void Engine_capability_hint_writes_through_the_ui_thread()
        {
            var body = MethodBody(View("UpscaleView.xaml.cs"), "private void ShowEngineCapHint(string msg)");
            Assert.Contains("OnUiThread", body);
            Assert.Contains("EngineCapHint.Text", body);
        }

        [Fact]
        public void Region_upscale_cleanup_runs_on_the_ui_thread()
        {
            var body = MethodBody(View("UpscaleView.xaml.cs"),
                "private async void RegionUpscaleAsync(ImageItem item, int x, int y, int w, int h)");
            Assert.Matches(new Regex(@"finally\s*\{[\s\S]*?OnUiThread\(\(\)\s*=>\s*\{[\s\S]*?ToolGrid\.IsProcessing = false;"), body);
        }
    }
}