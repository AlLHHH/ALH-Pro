using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests
{
    /// <summary>
    /// 安装完整性自检(2026-12-01 用户"主页加载失败"之后加的)。
    /// 目的:把"界面资源读不出来"变成一句能照做的话,而不是一句 XAML parsing failed。
    /// </summary>
    public class InstallIntegrityTests
    {
        private static IReadOnlyList<InstallFile> Good() => new List<InstallFile>
        {
            new(InstallIntegrity.ResourcesPri, 500_000, null),
            new(InstallIntegrity.AppAssembly, 3_000_000, "1.4.11.0"),
            new(InstallIntegrity.XamlRuntime, 8_000_000, "3.1.8.0"),
        };

        [Fact]
        public void A_healthy_install_reports_nothing()
        {
            var problems = InstallIntegrity.Check("1.4.11.0", Good());
            Assert.Empty(problems);
            Assert.Equal("", InstallIntegrity.Describe(problems));
        }

        [Fact]
        public void A_missing_resource_index_is_reported_in_plain_words()
        {
            var files = Good().Where(f => f.Name != InstallIntegrity.ResourcesPri).ToList();
            var problems = InstallIntegrity.Check("1.4.11", files);
            Assert.Contains(problems, p => p.Contains(InstallIntegrity.ResourcesPri) && p.Contains("不存在"));
            // 说的必须是"该怎么做",不能只是一串英文错误
            var text = InstallIntegrity.Describe(problems);
            Assert.Contains("安装文件不完整", text);
            Assert.DoesNotContain("Exception", text);
        }

        [Fact]
        public void A_truncated_resource_index_is_reported()
        {
            var files = Good().ToList();
            files[0] = new InstallFile(InstallIntegrity.ResourcesPri, 4096, null);
            var problems = InstallIntegrity.Check("1.4.11", files);
            Assert.Contains(problems, p => p.Contains(InstallIntegrity.ResourcesPri) && p.Contains("残缺"));
        }

        [Fact]
        public void A_zero_byte_file_points_at_antivirus_or_an_interrupted_install()
        {
            var files = Good().ToList();
            files[1] = new InstallFile(InstallIntegrity.AppAssembly, 0, "1.4.11.0");
            var problems = InstallIntegrity.Check("1.4.11", files);
            Assert.Contains(problems, p => p.Contains("0 字节"));
        }

        [Fact]
        public void Mixed_version_folder_is_reported()
        {
            var files = Good().ToList();
            files[1] = new InstallFile(InstallIntegrity.AppAssembly, 3_000_000, "1.4.10.0");
            var problems = InstallIntegrity.Check("1.4.11.0", files);
            Assert.Contains(problems, p => p.Contains("1.4.10.0") && p.Contains("混着两个版本"));
        }

        [Fact]
        public void Trailing_zero_is_not_a_version_mismatch()
        {
            Assert.True(InstallIntegrity.SameVersion("1.4.11", "1.4.11.0"));
            Assert.True(InstallIntegrity.SameVersion("1.4.11.0", "1.4.11"));
            Assert.False(InstallIntegrity.SameVersion("1.4.11", "1.4.1"));
            // 1.4.1 与 1.4.10 不能被"去尾 .0"误判成同一版
            Assert.False(InstallIntegrity.SameVersion("1.4.10.0", "1.4.1.0"));
        }

        [Fact]
        public void An_empty_snapshot_is_reported_as_unreadable_folder()
        {
            var problems = InstallIntegrity.Check("1.4.11", new List<InstallFile>());
            Assert.Single(problems);
            Assert.Contains("读不到", problems[0]);
        }

        /// <summary>
        /// 这两个名字曾经写错过一次(resources.pri / ImgUpscalerUI.dll 是"惯例名",不是本项目实际的文件名),
        /// 结果会是每台机器都被告知"安装文件不完整"。这里按发布目录里的真实文件钉住,并顺手核对真实大小。
        /// </summary>
        [Fact]
        public void The_checked_names_are_the_files_that_really_ship()
        {
            Assert.Equal("ALHPro.pri", InstallIntegrity.ResourcesPri);
            Assert.Equal("ALHPro.dll", InstallIntegrity.AppAssembly);
            Assert.Equal("Microsoft.UI.Xaml.dll", InstallIntegrity.XamlRuntime);

            var dir = Path.Combine(RepoRoot(), "发布版");
            if (!Directory.Exists(dir)) return;
            var snapshot = InstallIntegrity.Snapshot(dir,
                InstallIntegrity.ResourcesPri, InstallIntegrity.AppAssembly, InstallIntegrity.XamlRuntime);
            Assert.Equal(3, snapshot.Count);
            Assert.True(snapshot[0].Length >= InstallIntegrity.MinResourcesPriBytes,
                $"{InstallIntegrity.ResourcesPri} 实际 {snapshot[0].Length:N0} 字节,低于自检门槛");
            Assert.True(snapshot[1].Length >= InstallIntegrity.MinAppAssemblyBytes,
                $"{InstallIntegrity.AppAssembly} 实际 {snapshot[1].Length:N0} 字节,低于自检门槛");
            // 真实发布目录必须是"健康"的,否则门槛本身就设错了
            Assert.Empty(InstallIntegrity.Check(snapshot[1].Version, snapshot));
        }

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
    }
}