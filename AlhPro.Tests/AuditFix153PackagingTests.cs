using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// ALH Pro v1.5.3（audit2 #1–#8, #10）打包、校验和与发版脚本回归测试。
/// 仅在临时目录与只读解析下运行，不执行全量打包、不联网、不启动 ALHPro.exe。
/// </summary>
public class AuditFix153PackagingTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            if (File.Exists(Path.Combine(d.FullName, "ImgUpscalerUI", "ImgUpscalerUI.csproj")))
                return d.FullName;
            d = d.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录");
    }

    private static string ReadUtf8(string fullPath)
        => File.ReadAllText(fullPath, new UTF8Encoding(false, true));

    private static bool HasUtf8Bom(string fullPath)
    {
        var bytes = File.ReadAllBytes(fullPath);
        return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPs51(string scriptPath, params string[] extraArgs)
    {
        static string QuotePs(string s) => "'" + s.Replace("'", "''") + "'";
        var sb = new StringBuilder();
        sb.Append("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; ");
        sb.Append("& ").Append(QuotePs(scriptPath));
        foreach (var a in extraArgs)
        {
            sb.Append(' ');
            // 参数名（如 -Dir）保持原样，参数值使用单引号字面量避免转义问题
            sb.Append(a.StartsWith("-", StringComparison.Ordinal) ? a : QuotePs(a));
        }

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(sb.ToString());

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 powershell.exe");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }

    private static (int ExitCode, string StdOut, string StdErr) ParsePs51Syntax(string scriptPath)
    {
        var cmd = $"$t=$null;$e=$null;[void][System.Management.Automation.Language.Parser]::ParseFile('{scriptPath.Replace("'", "''")}',[ref]$t,[ref]$e);if($e.Count -gt 0){{$e|ForEach-Object{{Write-Output \"$($_.Extent.StartLineNumber): $($_.Message)\"}};exit 1}}else{{exit 0}}";
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(cmd);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 powershell.exe");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"alh_audit153_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void MainPage_thanks_scan_filters_out_README_case_insensitively()
    {
        var code = ReadUtf8(Path.Combine(RepoRoot, "ImgUpscalerUI", "Views", "MainPage.xaml.cs"));
        var start = code.IndexOf("var thankFiles = Directory.EnumerateFiles(thanksDir)", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 thanks 目录扫描代码");
        var end = code.IndexOf(".ToArray();", start, StringComparison.Ordinal);
        Assert.True(end > start, "找不到 thankFiles 结尾");
        var block = code.Substring(start, end - start);

        Assert.Contains("Path.GetFileNameWithoutExtension(f)", block);
        Assert.Contains("\"README\"", block);
        Assert.Contains("StringComparison.OrdinalIgnoreCase", block);
    }

    [Fact]
    public void Managed_ps1_scripts_have_utf8_bom_and_zero_ps51_parse_errors()
    {
        var relPaths = new[]
        {
            "deploy.ps1",
            "打包.ps1",
            "发布到GitHub.ps1",
            "发版.ps1",
            @"打包工具\生成发布校验和.ps1",
            @"打包工具\gen_checksums.ps1",
            @"打包工具\验证发布完整性.ps1",
        };

        var existing = relPaths
            .Select(r => Path.Combine(RepoRoot, r))
            .Where(File.Exists)
            .ToArray();
        if (existing.Length == 0) return;

        foreach (var path in existing)
        {
            Assert.True(HasUtf8Bom(path), $"缺少 UTF-8 BOM (EF BB BF): {path}");
            if (OperatingSystem.IsWindows())
            {
                var (rc, stdout, stderr) = ParsePs51Syntax(path);
                Assert.True(rc == 0, $"PS 5.1 语法解析失败: {path}\n{stdout}\n{stderr}");
            }
        }
    }

    [Fact]
    public void Checksum_scripts_handle_chinese_paths_exclusions_and_all_failure_modes()
    {
        var genZh = Path.Combine(RepoRoot, "打包工具", "生成发布校验和.ps1");
        var genEn = Path.Combine(RepoRoot, "打包工具", "gen_checksums.ps1");
        var verify = Path.Combine(RepoRoot, "打包工具", "验证发布完整性.ps1");
        if (!OperatingSystem.IsWindows() || !File.Exists(genZh) || !File.Exists(genEn) || !File.Exists(verify))
            return;

        var tempDir = CreateTempDir("checksums");
        var exclFile = Path.Combine(Path.GetTempPath(), $"alh_excl_test_{Guid.NewGuid():N}.txt");
        try
        {
            var cnDir = Path.Combine(tempDir, "子目录");
            Directory.CreateDirectory(cnDir);
            var cnFile = Path.Combine(cnDir, "测试文件.md");
            var okFile = Path.Combine(tempDir, "app.dll");
            var excludedFile = Path.Combine(tempDir, "thanks", "README.txt");
            var pdbFile = Path.Combine(tempDir, "debug.pdb");
            Directory.CreateDirectory(Path.GetDirectoryName(excludedFile)!);

            File.WriteAllText(cnFile, "中文内容测试-123", new UTF8Encoding(false));
            File.WriteAllBytes(okFile, new byte[] { 1, 2, 3, 4, 5, 6 });
            File.WriteAllText(excludedFile, "旧致谢说明", new UTF8Encoding(false));
            File.WriteAllText(pdbFile, "pdb", new UTF8Encoding(false));
            // 预置旧清单，验证重生成时必须排除自身
            var manifestPath = Path.Combine(tempDir, "CHECKSUMS.sha256");
            File.WriteAllText(manifestPath, "stale", new UTF8Encoding(false));
            File.WriteAllLines(exclFile, new[] { @"thanks\README.txt", "*.pdb" }, new UTF8Encoding(false));

            // 1. 中文脚本生成（含排除列表）
            var (gRc, gOut, gErr) = RunPs51(genZh, "-Dir", tempDir, "-ExcludeListFile", exclFile);
            Assert.True(gRc == 0, $"生成失败: {gOut}\n{gErr}");
            Assert.False(HasUtf8Bom(manifestPath), "CHECKSUMS.sha256 应为 UTF-8 无 BOM");
            var content = ReadUtf8(manifestPath);
            Assert.DoesNotContain("CHECKSUMS.sha256", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"thanks\README.txt", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("debug.pdb", content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"子目录\测试文件.md", content);
            Assert.Contains("app.dll", content);

            // 2. 全匹配返回 0
            var (vOkRc, vOkOut, vOkErr) = RunPs51(verify, "-Dir", tempDir);
            Assert.True(vOkRc == 0, $"全匹配应返回 0: {vOkOut}\n{vOkErr}");

            // 3. 英文脚本同样排除自身并支持中文路径
            var (enRc, enOut, enErr) = RunPs51(genEn, "-Dir", tempDir, "-ExcludeListFile", exclFile);
            Assert.True(enRc == 0, $"gen_checksums.ps1 失败: {enOut}\n{enErr}");
            Assert.False(HasUtf8Bom(manifestPath));
            var enContent = ReadUtf8(manifestPath);
            Assert.DoesNotContain("CHECKSUMS.sha256", enContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"子目录\测试文件.md", enContent);
            var (vEnRc, _, _) = RunPs51(verify, "-Dir", tempDir);
            Assert.Equal(0, vEnRc);

            // 4. 改 1 字节返回非零
            File.WriteAllBytes(okFile, new byte[] { 1, 2, 3, 4, 5, 7 });
            var (vBadByteRc, vBadByteOut, _) = RunPs51(verify, "-Dir", tempDir);
            Assert.NotEqual(0, vBadByteRc);
            Assert.Contains("不符", vBadByteOut);

            // 5. 恢复字节，验证空清单返回非零
            File.WriteAllBytes(okFile, new byte[] { 1, 2, 3, 4, 5, 6 });
            File.WriteAllText(manifestPath, "   \r\n\r\n", new UTF8Encoding(false));
            var (vEmptyRc, vEmptyOut, _) = RunPs51(verify, "-Dir", tempDir);
            Assert.NotEqual(0, vEmptyRc);
            Assert.Contains("空", vEmptyOut);

            // 6. 格式异常非空行返回非零
            File.WriteAllText(manifestPath, "not-a-valid-line\r\n", new UTF8Encoding(false));
            var (vBadFmtRc, vBadFmtOut, _) = RunPs51(verify, "-Dir", tempDir);
            Assert.NotEqual(0, vBadFmtRc);
            Assert.Contains("格式异常", vBadFmtOut);

            // 7. 清单包含自身返回非零
            File.WriteAllText(manifestPath, $"{new string('a', 64)}  CHECKSUMS.sha256\r\n", new UTF8Encoding(false));
            var (vSelfRc, vSelfOut, _) = RunPs51(verify, "-Dir", tempDir);
            Assert.NotEqual(0, vSelfRc);
            Assert.Contains("自身", vSelfOut);

            // 8. 文件缺失返回非零
            File.WriteAllText(manifestPath, $"{new string('b', 64)}  不存在的文件.bin\r\n", new UTF8Encoding(false));
            var (vMissRc, vMissOut, _) = RunPs51(verify, "-Dir", tempDir);
            Assert.NotEqual(0, vMissRc);
            Assert.Contains("缺失", vMissOut);
        }
        finally
        {
            if (File.Exists(exclFile)) File.Delete(exclFile);
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Pack_deploy_and_installer_cover_missing_assets_checksum_refresh_and_thanks_readme()
    {
        var packPath = Path.Combine(RepoRoot, "打包.ps1");
        var deployPath = Path.Combine(RepoRoot, "deploy.ps1");
        var issPath = Path.Combine(RepoRoot, "installer.iss");
        if (!File.Exists(packPath) || !File.Exists(deployPath) || !File.Exists(issPath)) return;

        var pack = ReadUtf8(packPath);
        var deploy = ReadUtf8(deployPath);
        var iss = ReadUtf8(issPath);

        // audit2 #10: thanks\README.txt 清理、排除与升级删除
        Assert.Contains(@"thanks\README.txt", deploy);
        Assert.Contains(@"CHECKSUMS.sha256", deploy);
        Assert.Contains(@"thanks\README.txt", pack);
        Assert.Contains(@"thanks\README.txt", iss);
        Assert.Contains(@"Type: files; Name: ""{app}\thanks\README.txt""", iss);

        // audit2 #8: ffmpeg8 DLL、RIFE flownet.{param,bin}、Real-CUGAN 全 18 文件、waifu2x exe 与 cunet 权重
        var mustContainInPack = new[]
        {
            @"engines\ffmpeg8\ffprobe.exe",
            @"engines\ffmpeg8\avcodec-62.dll",
            @"engines\ffmpeg8\avdevice-62.dll",
            @"engines\ffmpeg8\avfilter-11.dll",
            @"engines\ffmpeg8\avformat-62.dll",
            @"engines\ffmpeg8\avutil-60.dll",
            @"engines\ffmpeg8\swresample-6.dll",
            @"engines\ffmpeg8\swscale-9.dll",
            @"engines\rife\rife-v4.13\flownet.param",
            @"engines\rife\rife-v4.13\flownet.bin",
            @"engines\rife\rife-v4.6\flownet.param",
            @"engines\rife\rife-v4.6\flownet.bin",
            @"engines\rife\rife-v4.26\flownet.param",
            @"engines\rife\rife-v4.26\flownet.bin",
            @"engines\realcugan\models-se\up2x-conservative.param",
            @"engines\realcugan\models-se\up2x-conservative.bin",
            @"engines\realcugan\models-se\up3x-conservative.param",
            @"engines\realcugan\models-se\up3x-conservative.bin",
            @"engines\realcugan\models-se\up4x-conservative.param",
            @"engines\realcugan\models-se\up4x-conservative.bin",
            @"engines\realcugan\models-se\up2x-no-denoise.param",
            @"engines\realcugan\models-se\up2x-no-denoise.bin",
            @"engines\realcugan\models-se\up3x-no-denoise.param",
            @"engines\realcugan\models-se\up3x-no-denoise.bin",
            @"engines\realcugan\models-se\up4x-no-denoise.param",
            @"engines\realcugan\models-se\up4x-no-denoise.bin",
            @"engines\realcugan\models-se\up2x-denoise3x.param",
            @"engines\realcugan\models-se\up2x-denoise3x.bin",
            @"engines\realcugan\models-se\up3x-denoise3x.param",
            @"engines\realcugan\models-se\up3x-denoise3x.bin",
            @"engines\realcugan\models-se\up4x-denoise3x.param",
            @"engines\realcugan\models-se\up4x-denoise3x.bin",
            @"engines\waifu2x\waifu2x-ncnn-vulkan-20250915-windows\waifu2x-ncnn-vulkan.exe",
            @"engines\waifu2x\waifu2x-ncnn-vulkan-20250915-windows\models-cunet\scale2.0x_model.bin",
            @"engines\waifu2x\waifu2x-ncnn-vulkan-20250915-windows\models-cunet\noise3_scale2.0x_model.param",
            "-PathType Leaf",
            ".Length -le 0",
        };
        foreach (var token in mustContainInPack)
            Assert.Contains(token, pack);

        // 验证 $required 清单自身完整收录 Real-CUGAN models-se 全部 18 个文件
        var reqStart = pack.IndexOf("$required = @(", StringComparison.Ordinal);
        var reqEnd = pack.IndexOf("if (Test-Path -LiteralPath $repoFf8", reqStart, StringComparison.Ordinal);
        Assert.True(reqStart >= 0 && reqEnd > reqStart);
        var reqBlock = pack.Substring(reqStart, reqEnd - reqStart);
        foreach (var scale in new[] { "up2x", "up3x", "up4x" })
        {
            foreach (var variant in new[] { "conservative", "no-denoise", "denoise3x" })
            {
                Assert.Contains($@"engines\realcugan\models-se\{scale}-{variant}.param", reqBlock);
                Assert.Contains($@"engines\realcugan\models-se\{scale}-{variant}.bin", reqBlock);
            }
        }

        // review2 #2: deploy.ps1 与 打包.ps1 必须使用零依赖 Get-Sha256Hex，不再调用 Get-FileHash
        foreach (var (name, src) in new[] { ("deploy.ps1", deploy), ("打包.ps1", pack) })
        {
            Assert.Contains("function Get-Sha256Hex(", src);
            var codeOnly = src.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith("#", StringComparison.Ordinal));
            Assert.DoesNotContain(codeOnly, l => l.Contains("Get-FileHash", StringComparison.Ordinal));
        }

        // audit2 #4: 打包前重生成并复验 CHECKSUMS.sha256，且位于 ISCC 编译之前
        var genIdx = pack.IndexOf(@"打包工具\生成发布校验和.ps1", StringComparison.Ordinal);
        var verIdx = pack.IndexOf(@"打包工具\验证发布完整性.ps1", StringComparison.Ordinal);
        var isccIdx = pack.IndexOf("& $iscc 'installer.iss'", StringComparison.Ordinal);
        Assert.True(genIdx > 0 && verIdx > genIdx && isccIdx > verIdx, "校验和生成与复验必须排在 ISCC 编译之前");

        // installer.iss Excludes 正则必须与 打包.ps1 中的解析正则匹配
        var exclMatch = Regex.Match(iss, @"(?im)^Source:\s*""发布版\\\*""[^\r\n]*Excludes:\s*""([^""]+)""");
        Assert.True(exclMatch.Success, "installer.iss 必须能解析出 Source=\"发布版\\*\" 的 Excludes 列表");
        Assert.Contains(@"thanks\README.txt", exclMatch.Groups[1].Value);
    }

    [Fact]
    public void Publish_to_github_script_creates_draft_first_and_protects_published_releases()
    {
        var path = Path.Combine(RepoRoot, "发布到GitHub.ps1");
        if (!File.Exists(path)) return;
        var s = ReadUtf8(path);

        // 公告 SHA-256 与 16 位前缀核对必须在 DryRun 退出之前执行
        var hashCheckIdx = s.IndexOf("(?i)(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", StringComparison.Ordinal);
        var dryRunIdx = s.IndexOf("if ($DryRun)", StringComparison.Ordinal);
        Assert.True(hashCheckIdx > 0 && dryRunIdx > hashCheckIdx, "公告 SHA-256 核对必须先于 -DryRun 返回");

        // 先建 draft=$true，公开前校验，公开后回查与下载探针
        Assert.Contains("draft            = $true", s);
        Assert.DoesNotContain("draft            = $false", s);
        Assert.Contains("已公开(draft=false)，进入只读校验模式", s);
        Assert.Contains("draft = $false; make_latest = 'true'", s);
        Assert.Contains("function ConvertFrom-JsonArray(", s);
        Assert.Contains("function Invoke-CurlCapture(", s);
        Assert.Contains("RedirectStandardError = $true", s);
        Assert.Contains("function Test-LatestReleaseMatches(", s);
        Assert.Contains("releases/latest", s);
        Assert.Contains("prerelease", s);
        Assert.Contains("exitCode -eq 0", s);
        Assert.Contains("-is [bool]", s);
        Assert.Contains("EscapeDataString", s);
        Assert.Contains("Test-AssetIntegrity", s);
        Assert.Contains("Test-DownloadProbe", s);
        Assert.Contains("Range 0-0", s);
        Assert.Contains("'-K', '-'", s);
        Assert.Contains("已尝试清理刚上传的残缺草稿附件", s);
        Assert.DoesNotContain("@($res.json | ConvertFrom-Json)", s);
        Assert.DoesNotContain("@($lr.json | ConvertFrom-Json)", s);
    }

    [Fact]
    public void Publish_script_ConvertFrom_JsonArray_never_nests_arrays_in_ps51()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(RepoRoot, "发布到GitHub.ps1");
        if (!File.Exists(path)) return;
        var s = ReadUtf8(path);
        var start = s.IndexOf("function ConvertFrom-JsonArray(", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 ConvertFrom-JsonArray 定义");
        var end = s.IndexOf("function Invoke-CurlCapture(", start, StringComparison.Ordinal);
        Assert.True(end > start, "找不到 ConvertFrom-JsonArray 结束边界");
        var fnDef = s.Substring(start, end - start);

        var tempScript = Path.Combine(Path.GetTempPath(), $"alh_json_arr_test_{Guid.NewGuid():N}.ps1");
        try
        {
            var body = fnDef + @"
$cases = @(
    @{ name = 'empty'; json = ''; want = 0 },
    @{ name = 'null';  json = 'null'; want = 0 },
    @{ name = 'arr0';  json = '[]'; want = 0 },
    @{ name = 'arr1';  json = '[{""id"":1,""name"":""a""}]'; want = 1 },
    @{ name = 'arr2';  json = '[{""id"":1,""name"":""a""},{""id"":2,""name"":""b""}]'; want = 2 },
    @{ name = 'arr100'; json = ('[' + ((1..100 | ForEach-Object { '{""id"":' + $_ + ',""name"":""n' + $_ + '""}' }) -join ',') + ']'); want = 100 }
)
foreach ($c in $cases) {
    $batch = ConvertFrom-JsonArray $c.json
    if ($batch.Count -ne $c.want) {
        Write-Output ""FAIL:$($c.name):count=$($batch.Count):want=$($c.want)""
        exit 1
    }
    if ($batch.Count -gt 0 -and ($batch[0] -is [array])) {
        Write-Output ""FAIL:$($c.name):nested_array""
        exit 1
    }
    if ($batch.Count -gt 0 -and $batch[0].id -ne 1) {
        Write-Output ""FAIL:$($c.name):bad_first_id=$($batch[0].id)""
        exit 1
    }
}
Write-Output 'JSON_ARRAY_PS51_OK'
";
            File.WriteAllBytes(tempScript, new UTF8Encoding(true).GetBytes(body));
            var (rc, stdout, stderr) = RunPs51(tempScript);
            Assert.True(rc == 0, $"PS 5.1 ConvertFrom-JsonArray 模拟失败:\n{stdout}\n{stderr}");
            Assert.Contains("JSON_ARRAY_PS51_OK", stdout);
        }
        finally
        {
            if (File.Exists(tempScript)) File.Delete(tempScript);
        }
    }

    [Fact]
    public void Desktop_uploader_bat_is_utf8_no_bom_crlf_and_hardened()
    {
        var batPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "上传_ALHPro_v1.5.2_到GitHub.bat");
        if (!OperatingSystem.IsWindows() || !File.Exists(batPath)) return;

        var raw = File.ReadAllBytes(batPath);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF, "BAT 必须为 UTF-8 无 BOM");

        // 严格 CRLF：去掉所有 \r\n 后不应残留孤立 \n 或 \r
        var textCheck = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("\n", textCheck.Replace("\r\n", string.Empty));
        Assert.DoesNotContain("\r", textCheck.Replace("\r\n", string.Empty));

        // 关键安全契约
        Assert.Contains("def assert_target_identity(", textCheck);
        Assert.Contains("startswith(expected_url_prefix)", textCheck);
        Assert.Contains("def verify_relay_repo_identity(", textCheck);
        Assert.Contains("def parse_github_utc(", textCheck);
        Assert.Contains("def match_dispatched_run(", textCheck);
        Assert.Contains("def verify_target_published(", textCheck);
        Assert.Contains("parse_last_http_status", textCheck);
        Assert.Contains("reconcile_or_cleanup_direct_draft", textCheck);
        Assert.Contains("per_page=100", textCheck);
        Assert.Contains("retries=1", textCheck);
        Assert.Contains("\"-K\", \"-\"", textCheck);
        Assert.DoesNotContain("curl_auth.cfg", textCheck);
        Assert.Contains("离线快速自检", textCheck);
        Assert.Contains("DELETE", textCheck);
    }
}
