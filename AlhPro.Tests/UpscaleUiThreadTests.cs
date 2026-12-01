using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests
{
    /// <summary>
    /// 界面线程纪律(2026-12-01 用户诊断包 20261201_1752 的未处理异常)。
    ///
    /// 事故形态:图片页「开始处理」是 async void,链里一旦有 ConfigureAwait(false),
    /// 之后的续体就落在后台线程;收尾那句 `RunBtn.IsEnabled = …`/`ToolGrid.IsProcessing`
    /// 会抛 RPC_E_WRONG_THREAD(0x8001010E)。async void 里抛出的这个异常没人接得住 ⇒ 程序直接退出。
    /// 这里用源码契约把"别再往这个处理器里塞 ConfigureAwait(false)"钉住。
    /// 注意:代码里留着"禁止 ConfigureAwait(false)"的注释,所以比较前必须先把注释剥掉。
    /// </summary>
    public class UpscaleUiThreadTests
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

        /// <summary>去掉 // 行注释与 /* */ 块注释,只留真正的代码。</summary>
        private static string StripComments(string src)
                => Regex.Replace(Regex.Replace(src, @"/\*.*?\*/", "", RegexOptions.Singleline), @"//[^\n]*", "");

        private static string Source()
            => StripComments(File.ReadAllText(Path.Combine(RepoRoot(), "ImgUpscalerUI", "Views", "UpscaleView.xaml.cs")));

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

        [Fact]
        public void The_image_run_handler_never_leaves_the_ui_thread()
        {
            var body = MethodBody(Source(), "private async void RunBtn_Click(object sender, RoutedEventArgs e)");
            Assert.DoesNotContain("ConfigureAwait(false)", body);
        }

        [Fact]
        public void Every_await_in_the_view_stays_on_the_ui_thread()
        {
            // 只钉住这一个处理器不够:同文件里别的 await 也可能把上下文切走再回到控件上。
            Assert.DoesNotContain("ConfigureAwait(false)", Source());
        }

        [Fact]
        public void Run_state_updates_are_thread_safe()
        {
            var body = MethodBody(Source(), "private async void RunBtn_Click(object sender, RoutedEventArgs e)");
            // 收尾必须包在 OnUiThread 里,不能直接写控件
            Assert.Matches(new Regex(@"OnUiThread\(\(\)\s*=>\s*\{[^}]*ToolGrid\.IsProcessing = false;"), body);
            Assert.Contains("CancelBtn.IsEnabled = false;", body);
            Assert.Contains("UpdateRunState();", body);
        }

        [Fact]
        public void UpdateRunState_guards_itself()
        {
            var body = MethodBody(Source(), "private void UpdateRunState()");
            Assert.Contains("HasThreadAccess", body);
            Assert.Contains("TryEnqueue", body);
        }

        [Fact]
        public void OnUiThread_falls_back_to_the_dispatcher()
        {
            var body = MethodBody(Source(), "private void OnUiThread(Action action)");
            Assert.Contains("HasThreadAccess", body);
            Assert.Contains("TryEnqueue", body);
        }
    }
}