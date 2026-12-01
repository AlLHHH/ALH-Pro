using System;
using System.Collections.Generic;
using System.Globalization;

namespace AlhPro.Core
{
    /// <summary>安装目录里的一个文件快照(只取判定需要的三样:名字 / 字节数 / 文件版本)。</summary>
    public sealed record InstallFile(string Name, long Length, string? Version);

    /// <summary>
    /// 安装完整性自检。
    ///
    /// 为什么需要:2026-12-01 有用户反馈「主页加载失败」,退出诊断里只有一句
    /// <c>XamlParseException (XAML parsing failed.)</c>、没有行号也没有内部异常 —— 这是
    /// 「界面资源读不出来」的典型形态(XBF / resources.pri 与主程序不是同一批文件),而不是
    /// 我们写错了 XAML(同一份包在别的机器上正常启动)。
    /// 最常见的两个来源:
    ///   1. 旧版本还在运行时装了新版 —— 正在被占用的文件被跳过,目录里新旧混杂;
    ///   2. 下载/解压/安装被杀软或网盘工具截断,文件变成 0 字节或残缺。
    /// 这两种情况用户自己看不出来,程序也只会静默退出。这里把它变成一句能照做的话。
    ///
    /// 判定刻意保守:只报"确定不对"的项,拿不准的一律不报(免得把能用的机器吓一跳)。
    /// </summary>
    public static class InstallIntegrity
    {
        /// <summary>正常的 ALHPro.pri 约 1.4 MB;低于 200 KB 基本可以断定是残缺的。</summary>
        public const long MinResourcesPriBytes = 200L * 1024;

        /// <summary>主程序集 ALHPro.dll 正常约 1.6 MB(界面代码都在里面);低于 512 KB 是残缺的。</summary>
        public const long MinAppAssemblyBytes = 512L * 1024;

        // 名字按 2026-12-01 的 发布版 实测为准(不是惯例里的 resources.pri / ImgUpscalerUI.dll):
        //   ALHPro.pri 1,454,576 B · ALHPro.dll 1,686,016 B · Microsoft.UI.Xaml.dll 15,083,832 B
        public const string ResourcesPri = "ALHPro.pri";
        public const string AppAssembly = "ALHPro.dll";
        public const string XamlRuntime = "Microsoft.UI.Xaml.dll";

        /// <summary>
        /// 检查一遍安装目录,返回人话问题列表(空 = 没发现确定的问题)。
        /// </summary>
        /// <param name="exeVersion">主程序自己的版本号(FileVersionInfo.FileVersion 或 ProductVersion)。</param>
        /// <param name="files">安装目录关键文件的快照。</param>
        public static IReadOnlyList<string> Check(string? exeVersion, IReadOnlyList<InstallFile> files)
        {
            var problems = new List<string>();
            if (files == null || files.Count == 0)
            {
                problems.Add("读不到安装目录里的文件清单(目录可能被删除或没有读权限)");
                return problems;
            }

            var map = new Dictionary<string, InstallFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                if (f is null || string.IsNullOrEmpty(f.Name)) continue;
                map[f.Name] = f;
            }

            // 1) 界面资源索引:缺了或残缺 → MainPage 的 XAML 一定解析失败
            if (!map.TryGetValue(ResourcesPri, out var pri))
                problems.Add($"{ResourcesPri} 不存在(界面资源索引缺失,主界面必然打不开)");
            else if (pri.Length <= 0)
                problems.Add($"{ResourcesPri} 是 0 字节(安装被打断或文件被杀软隔离)");
            else if (pri.Length < MinResourcesPriBytes)
                problems.Add($"{ResourcesPri} 只有 {pri.Length:N0} 字节(正常在几百 KB;文件是残缺的)");

            // 2) 主程序集:缺了 / 是空壳 / 版本与主程序不一致 → 新旧文件混杂
            if (!map.TryGetValue(AppAssembly, out var ui))
                problems.Add($"{AppAssembly} 不存在(主程序集缺失)");
            else
            {
                if (ui.Length <= 0)
                    problems.Add($"{AppAssembly} 是 0 字节(安装被打断或文件被杀软隔离)");
                else if (ui.Length < MinAppAssemblyBytes)
                    problems.Add($"{AppAssembly} 只有 {ui.Length:N0} 字节(正常在 1.6 MB 左右;文件是残缺的)");

                if (!string.IsNullOrWhiteSpace(exeVersion) && !string.IsNullOrWhiteSpace(ui.Version)
                    && !SameVersion(exeVersion!, ui.Version!))
                {
                    problems.Add($"主程序是 {exeVersion},{AppAssembly} 却是 {ui.Version} —— 目录里混着两个版本的文件" +
                                 "(常见原因:旧版本还在运行时就装了新版)");
                }
            }

            // 3) WinUI 运行时:缺了 → 连窗口都画不出来
            if (!map.TryGetValue(XamlRuntime, out var rt))
                problems.Add($"{XamlRuntime} 不存在(WinUI 运行时缺失)");
            else if (rt.Length <= 0)
                problems.Add($"{XamlRuntime} 是 0 字节(文件被杀软隔离或安装被打断)");

            return problems;
        }

        /// <summary>把问题列表合成一句可以直接给用户看的话;没问题时返回空串。</summary>
        public static string Describe(IReadOnlyList<string> problems)
        {
            if (problems == null || problems.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            sb.Append("安装文件不完整:");
            for (int i = 0; i < problems.Count; i++)
            {
                if (i > 0) sb.Append(";");
                sb.Append(' ').Append(problems[i]);
            }
            return sb.ToString();
        }

        /// <summary>版本号比对:忽略末尾的 .0(1.4.11 与 1.4.11.0 视为同一版)。</summary>
        public static bool SameVersion(string a, string b)
        {
            return string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

            static string Trim(string v)
            {
                v = (v ?? "").Trim();
                while (v.EndsWith(".0", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 2);
                return v;
            }
        }

        /// <summary>把安装目录的当前状态摘成快照(只在真正要报错时调用,平时不做 IO)。</summary>
        public static IReadOnlyList<InstallFile> Snapshot(string dir, params string[] names)
        {
            var list = new List<InstallFile>();
            foreach (var n in names)
            {
                try
                {
                    var p = System.IO.Path.Combine(dir, n);
                    var fi = new System.IO.FileInfo(p);
                    if (!fi.Exists) continue;
                    string? ver = null;
                    try
                    {
                        var fv = System.Diagnostics.FileVersionInfo.GetVersionInfo(p);
                        ver = string.IsNullOrWhiteSpace(fv.FileVersion) ? fv.ProductVersion : fv.FileVersion;
                    }
                    catch { }
                    list.Add(new InstallFile(n, fi.Length, ver));
                }
                catch { }
            }
            return list;
        }
    }
}