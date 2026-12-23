using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests
{
    /// <summary>
    /// 【2026-11-30 · 诊断包 ALHPro_Diag_20261130_1108】用户预览「编码失败」的真因:
    /// 预览只处理 5 秒窗口,但目标帧数按整段容器时长(46.167s)算 ⇒ 60 fps × 46.167 ≈ 2770 帧
    /// 摊到 150 帧源帧上 ⇒ 时长表 1.805ms/帧 ⇒ VFR 输入时基 1112 fps ⇒ 4K 下 NVENC 报
    /// "InitializeEncoder failed: invalid param (8): Invalid Level." ⇒ 编码 exit -22。
    /// 这里锁住"必须按处理区间算"这件事,防止以后再退回整段时长。
    /// </summary>
    public class PreviewWindowFramesTests
    {
        private static string ReadRepoFile(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var path = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
                if (File.Exists(path)) return File.ReadAllText(path);
                dir = dir.Parent;
            }
            throw new FileNotFoundException("找不到仓库文件:" + string.Join("/", parts));
        }

        private static string VideoServiceSource()
            => ReadRepoFile("ImgUpscalerUI", "VideoService.cs");

        [Fact]
        public void Target_frames_are_computed_from_the_processing_window_not_the_whole_container()
        {
            var src = VideoServiceSource().Replace("\r\n", "\n");

            // 两个口径点都必须经过 WindowedDuration 收口。
            Assert.Contains("WindowedDuration(ProbeContainerDurationSync())", src);
            Assert.Contains("WindowedDuration(await ProbeDurationSeconds(inputVideo, ct))", src);

            // 旧写法(直接拿整段容器时长)不能回来。
            Assert.DoesNotContain("double contDur = ProbeContainerDurationSync();", src);
            Assert.DoesNotContain("double durForTarget = await ProbeDurationSeconds(inputVideo);", src);

            // 日志要说清是"处理区间",否则下次看日志又会以为在算整片。
            Assert.Contains("处理区间", src);
        }

        [Fact]
        public void Windowed_duration_falls_back_to_the_full_duration_without_a_trim_range()
        {
            var src = VideoServiceSource().Replace("\r\n", "\n");

            int at = src.IndexOf("double WindowedDuration(double fullDur)", StringComparison.Ordinal);
            Assert.True(at > 0, "WindowedDuration 局部函数不见了");

            string body = src.Substring(at, Math.Min(600, src.Length - at));
            Assert.Contains("trimStart ?? 0", body);
            Assert.Contains("trimEnd ?? 0", body);
            Assert.Contains("e - s", body);
            Assert.Contains("return fullDur;", body);
        }

        [Fact]
        public void Encode_failure_log_keeps_more_than_the_useless_first_line()
        {
            var src = VideoServiceSource();

            // 首行往往只是「[编码] 命令失败 (exit -22):」,真因在后几行。
            Assert.Contains("VideoEncodeGuard.HeadOf(whyFull, 3, 240)", src);
            Assert.DoesNotContain("whyFull.Split('\\n')[0]", src);
        }

        [Fact]
        public void An_absurdly_high_input_time_base_is_called_out_in_the_log()
        {
            var src = VideoServiceSource().Replace("\r\n", "\n");

            Assert.Contains("if (need > 240)", src);
            Assert.Contains("输入时基异常偏高", src);
        }
    }
}