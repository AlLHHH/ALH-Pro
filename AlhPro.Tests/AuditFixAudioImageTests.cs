using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 任务 M：音频 / 图片 / 抠图关键中风险修复(A5~A10)的源码接线契约。
/// UI 层(ImgUpscalerUI)不参与测试工程编译,因此这些断言读源码钉住行为:
///   A5 音频临时 WAV/分轨目录 try-finally + 统一注册清理 + 成品先写临时文件再原子改名;
///   A6 WAV 转换接收 CancellationToken、注册进程并复用 WaitOrKillAsync、重试前检查取消;
///   A7 自定义组合未勾选轨道用操作异常让该文件失败计数,不再抛 OperationCanceledException 中止整批;
///   A8 图片最终改名失败重试/清理并标该张失败,确认最终文件位于 outDir 才计成功;
///   A9 画质增强失败清理临时输出并判失败,不再静默交付未增强结果标完成;
///   A10 抠图预处理固定 CPU(CutoutGpuId=-1),开启预处理前预检 waifu2x 引擎与 models-cunet 模型。
/// </summary>
public class AuditFixAudioImageTests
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

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    private static string AudioView() => Read("ImgUpscalerUI", "Views", "AudioView.xaml.cs");
    private static string AudioService() => Read("ImgUpscalerUI", "AudioService.cs");
    private static string UpscaleView() => Read("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
    private static string CutoutView() => Read("ImgUpscalerUI", "Views", "CutoutView.xaml.cs");

    private static string StripComments(string src)
        => Regex.Replace(Regex.Replace(src, @"//[^\r\n]*", string.Empty), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

    /// <summary>从方法签名起按花括号配对取整个方法体(跳过字符串/字符字面量里的花括号)。</summary>
    private static string ExtractMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到方法: " + signature);
        int open = source.IndexOf('{', start);
        Assert.True(open > start, "方法缺少方法体: " + signature);
        int depth = 0;
        bool inStr = false, inChar = false, escaped = false;
        for (int i = open; i < source.Length; i++)
        {
            char c = source[i];
            if (inStr)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (inChar)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '\'') inChar = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c == '\'') { inChar = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(start, i - start + 1);
            }
        }
        throw new InvalidOperationException("花括号不配对: " + signature);
    }

    // ---------- A5: 音频临时文件与成品原子输出 ----------

    [Fact]
    public void A5_Audio_item_cleans_temp_wavs_and_stem_dir_in_finally_and_registers_cleanup()
    {
        var view = StripComments(AudioView());
        var run = ExtractMethod(view, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");

        // 每个 item 的临时路径在 try 外声明,finally 里统一清
        Assert.Contains("string? rawWav = null, srsWav = null, tmpWav = null, aiDir = null;", run);
        Assert.Contains("if (rawWav != null && System.IO.File.Exists(rawWav)) System.IO.File.Delete(rawWav);", run);
        Assert.Contains("if (srsWav != null && System.IO.File.Exists(srsWav)) System.IO.File.Delete(srsWav);", run);
        Assert.Contains("if (tmpWav != null && System.IO.File.Exists(tmpWav)) System.IO.File.Delete(tmpWav);", run);
        Assert.Contains("if (aiDir != null && System.IO.Directory.Exists(aiDir)) System.IO.Directory.Delete(aiDir, true);", run);
        // finally 必须包住成功/失败/取消三种出口(index 在 catch(Exception) 之后、AudioProgress 之前)
        int catchEx = run.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        int fin = run.IndexOf("finally", catchEx, StringComparison.Ordinal);
        int progress = run.IndexOf("AudioProgress.Value = (done + fail)", catchEx, StringComparison.Ordinal);
        Assert.True(catchEx > 0 && fin > catchEx && progress > fin, "临时文件清理必须位于单文件 try 的 finally 中");

        // 所有临时产物创建后即注册统一退出清理
        Assert.Contains("EngineService.RegisterTempFile(rawWav);", run);
        Assert.Contains("EngineService.RegisterTempFile(srsWav);", run);
        Assert.Contains("EngineService.RegisterTempFile(tmpWav);", run);
        Assert.Contains("EngineService.RegisterTempFile(vWav);", run);
        Assert.Contains("EngineService.RegisterTempFile(aWav);", run);
        Assert.Contains("EngineService.RegisterTempFile(o1Wav);", run);
        Assert.Contains("EngineService.RegisterTempFile(o2Wav);", run);
        Assert.Contains("EngineService.RegisterTempFile(mixWav);", run);
    }

    [Fact]
    public void A5_Audio_export_writes_temp_then_atomically_moves_and_never_writes_final_directly()
    {
        var view = StripComments(AudioView());
        var run = ExtractMethod(view, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");

        Assert.Contains("var tmpOut = System.IO.Path.Combine(outDir,", run);
        Assert.Contains("EngineService.RegisterTempFile(tmpOut);", run);
        Assert.Contains("await AudioService.EnhanceAsync(input, tmpOut,", run);
        Assert.DoesNotContain("await AudioService.EnhanceAsync(input, output,", run);
        Assert.Contains("if (File.Exists(tmpOut)) File.Delete(tmpOut);", run);

        int enhance = run.IndexOf("await AudioService.EnhanceAsync(input, tmpOut,", StringComparison.Ordinal);
        int move = run.IndexOf("File.Move(tmpOut, output);", StringComparison.Ordinal);
        int add = run.IndexOf("outputs.Add(output);", StringComparison.Ordinal);
        Assert.True(enhance > 0 && move > enhance && add > move,
            "成品必须先写临时文件,成功后再原子改名并记录输出");

        // 取消/失败在 AudioService 内部也兜底删除半成品(仅当原本不存在输出路径时才删)
        var svc = StripComments(AudioService());
        Assert.Contains("if (!outputExisted && File.Exists(output)) File.Delete(output);", svc);
    }

    // ---------- A6: 音频 WAV 转换支持取消并杀进程 ----------

    [Fact]
    public void A6_All_wav_conversions_accept_token_and_use_the_cancelling_process_helper()
    {
        var svc = StripComments(AudioService());

        Assert.Contains("public static async Task ConvertToWav44kAsync(string input, string outputWav, CancellationToken ct = default)", svc);
        Assert.Contains("public static async Task ConvertToWavSameRateAsync(string input, string outputWav, CancellationToken ct = default)", svc);
        Assert.Contains("public static async Task ConvertWavToAsync(string inputWav, string output, int outFmt, CancellationToken ct = default)", svc);

        int a44 = svc.IndexOf("public static async Task ConvertToWav44kAsync(", StringComparison.Ordinal);
        int same = svc.IndexOf("public static async Task ConvertToWavSameRateAsync(", StringComparison.Ordinal);
        int format = svc.IndexOf("public static async Task ConvertWavToAsync(", StringComparison.Ordinal);
        Assert.True(a44 > 0 && same > a44 && format > same, "转换方法顺序异常");

        string Block44(string s) => svc.Substring(a44, same - a44);
        string blockSame = svc.Substring(same, format - same);
        string blockFormat = svc.Substring(format);

        foreach (var (name, block) in new[] { ("ConvertToWav44kAsync", Block44(svc)), ("ConvertToWavSameRateAsync", blockSame), ("ConvertWavToAsync", blockFormat) })
        {
            Assert.True(block.Contains("App.ActiveProcesses.Register(p)", StringComparison.Ordinal), name + " 未注册子进程");
            Assert.True(block.Contains("App.ActiveProcesses.Unregister(p.Id)", StringComparison.Ordinal), name + " 未注销子进程");
            Assert.True(block.Contains("WaitOrKillAsync(p, ct)", StringComparison.Ordinal), name + " 未用 WaitOrKillAsync 接收取消并杀进程树");
            Assert.False(block.Contains("WaitForExitAsync()", StringComparison.Ordinal), name + " 仍有无 token 的 WaitForExitAsync()");
        }

        // 重试前检查取消(循环开始处);取消/失败清理半成品
        Assert.Contains("ct.ThrowIfCancellationRequested();", blockSame);
        Assert.True(blockSame.IndexOf("for (int i = 0; i < attempts.Length; i++)", StringComparison.Ordinal) > 0);
        int loop = blockSame.IndexOf("for (int i = 0; i < attempts.Length; i++)", StringComparison.Ordinal);
        Assert.True(blockSame.IndexOf("ct.ThrowIfCancellationRequested();", loop, StringComparison.Ordinal) > loop,
            "每轮重试开始前必须先检查取消");
        Assert.Contains("if (!ok)", blockSame);
        Assert.Contains("File.Delete(outputWav)", blockSame);
    }

    [Fact]
    public void A6_AudioView_passes_the_batch_token_to_conversion_calls()
    {
        var view = AudioView();
        Assert.Contains("AudioService.ConvertToWavSameRateAsync(item.Path, rawWav, _cts.Token);", view);
        Assert.Contains("AudioService.ConvertToWav44kAsync(srsApplied ? srsWav! : item.Path, tmpWav, _cts.Token);", view);
        // 导入期转换没有批次取消按钮,保留原调用形态(由可选 token 默认值兼容)
        Assert.Contains("AudioService.ConvertToWavSameRateAsync(videoPath, wav)", view);
    }

    // ---------- A7: 自定义组合未选轨道按失败处理 ----------

    [Fact]
    public void A7_Custom_mix_empty_selection_throws_operation_error_before_heavy_work()
    {
        var view = StripComments(AudioView());
        var run = ExtractMethod(view, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");

        Assert.Contains("if (demucsSel == 4)", run);
        Assert.Contains("if (customMask == 0)", run);
        Assert.Contains("自定义组合未勾选任何轨道", run);
        Assert.DoesNotContain("throw new OperationCanceledException();", view);
        Assert.DoesNotContain("if (mask == 0)", run);
        Assert.Contains("int mask = customMask;", run);

        int check = run.IndexOf("if (customMask == 0)", StringComparison.Ordinal);
        int loop = run.IndexOf("foreach (var item in batch)", StringComparison.Ordinal);
        int convert = run.IndexOf("AudioService.ConvertToWavSameRateAsync(item.Path, rawWav, _cts.Token);", StringComparison.Ordinal);
        int separate = run.IndexOf("AudioEnhanceService.SeparateAsync(", StringComparison.Ordinal);
        Assert.True(check > 0 && loop > check && convert > loop && separate > loop,
            "未勾选任何轨道的校验必须在进入批循环与转码/推理前完成并拦截");
    }

    [Fact]
    public void A7_Cancellation_exception_still_means_real_user_cancel_only()
    {
        var view = StripComments(AudioView());
        var run = ExtractMethod(view, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");
        var cancelCatch = ExtractMethodFrom(run, "catch (OperationCanceledException)");
        Assert.Contains("cancelled = true;", cancelCatch);
        Assert.Contains("break;", cancelCatch);
        Assert.Contains("item.Status = \"❌ 失败:\" + ex.Message.Split('\\n')[0];", run);
        Assert.Contains("fail++;", run);
    }

    // ---------- A8: 图片最终提交失败判失败并清理(只认证本次提交,不碰第三方目标) ----------

    [Fact]
    public void A8_Upscale_final_commit_requires_this_attempt_proof_and_preserves_existing_target()
    {
        var up = StripComments(UpscaleView());
        var run = ExtractMethod(up, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");

        Assert.DoesNotContain("保留临时路径,继续按当前 outPath 处理", up);
        Assert.DoesNotContain("bool finalConfirmed = false;", run);
        Assert.DoesNotContain("OutputCommitRules.IsInDirectory(finalOut, outDir)", run);
        Assert.DoesNotContain("OutputCommitRules.PlanFinalMove(", run);
        Assert.DoesNotContain("finalPlan.DeleteFinal", run);
        Assert.DoesNotContain("File.Exists(finalOut)) File.Delete(finalOut)", run);
        Assert.DoesNotContain("File.Move(outPath, finalOut", run);

        // 跨卷大文件复制/锁退避重试必须离开 UI 线程;日志缓冲后回 UI 线程写,取消含调度前取消都清自有临时文件
        Assert.Contains("await Task.Run(() => AlhPro.Core.OutputCommitRules.CommitOwnedTempFile(", run);
        Assert.Contains("outPath, finalOut, ct, msg => { lock (commitLogs) commitLogs.Add(msg); }));", run);
        Assert.Contains("foreach (var commitMsg in commitMessages) Log(\"  \" + commitMsg);", run);
        Assert.Contains("if (ct.IsCancellationRequested)", run);
        int preCancel = run.IndexOf("if (ct.IsCancellationRequested)", StringComparison.Ordinal);
        int commitCall = run.IndexOf("await Task.Run(() => AlhPro.Core.OutputCommitRules.CommitOwnedTempFile(", StringComparison.Ordinal);
        Assert.True(preCancel > 0 && commitCall > preCancel, "调度前取消检查必须早于提交任务");
        string preCancelBlock = run.Substring(preCancel, commitCall - preCancel);
        Assert.Contains("try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }", preCancelBlock);
        Assert.Contains("throw new OperationCanceledException(ct);", preCancelBlock);
        Assert.DoesNotContain("Task.Run(() => AlhPro.Core.OutputCommitRules.CommitOwnedTempFile(", preCancelBlock);
        Assert.DoesNotContain("ConfigureAwait(false)", run.Substring(commitCall - 300, Math.Min(1500, run.Length - (commitCall - 300))));
        var commitCalls = System.Text.RegularExpressions.Regex.Matches(run, @"CommitOwnedTempFile\(");
        Assert.True(commitCalls.Count == 1, "只能调用一次提交,不能有第二次移动");
        var core = StripComments(Read("AlhPro.Core", "OutputCommitRules.cs"));
        Assert.DoesNotContain("PlanFinalMove", core);
        Assert.DoesNotContain("FinalMovePlan", core);

        int move = run.IndexOf("AlhPro.Core.OutputCommitRules.CommitOwnedTempFile(", StringComparison.Ordinal);
        int failBlock = run.IndexOf("if (!commit.Success)", move, StringComparison.Ordinal);
        int progress100 = run.IndexOf("item.Progress = 100;", move, StringComparison.Ordinal);
        int ok = run.IndexOf("okCount++;", move, StringComparison.Ordinal);
        Assert.True(move > 0 && failBlock > move && progress100 > failBlock && ok > progress100,
            "提交失败/取消必须在标记完成/计成功之前拦下");

        string fail = run.Substring(failBlock, progress100 - failBlock);
        Assert.Contains("OutputCommitOutcome.Canceled", fail);
        Assert.Contains("throw new OperationCanceledException(ct);", fail);
        Assert.Contains("item.StatusText = \"✗ 失败\";", fail);
        Assert.Contains("failCount++;", fail);
        Assert.Contains("continue;", fail);
        Assert.DoesNotContain("File.Delete(finalOut)", fail);
    }

    // ---------- A9: 图片画质增强失败不再静默交付 ----------

    [Fact]
    public void A9_Upscale_enhance_failure_marks_item_failed_and_cleans_temp_output()
    {
        var up = StripComments(UpscaleView());
        Assert.DoesNotContain("增强失败(已跳过)", up);
        Assert.DoesNotContain("单张增强失败不中断整批", up);

        var run = ExtractMethod(up, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");
        int enhance = run.IndexOf("EngineService.EnhanceImage(", StringComparison.Ordinal);
        int catchAt = run.IndexOf("catch (Exception ex)", enhance, StringComparison.Ordinal);
        int move = run.IndexOf("AlhPro.Core.OutputCommitRules.CommitOwnedTempFile(", enhance, StringComparison.Ordinal);
        Assert.True(enhance > 0 && catchAt > enhance && move > catchAt, "增强失败分支必须位于最终提交之前");

        string catchBlock = run.Substring(catchAt, move - catchAt);
        Assert.Contains("File.Delete(outPath)", catchBlock);
        Assert.Contains("item.StatusText = \"✗ 失败\";", catchBlock);
        Assert.Contains("failCount++;", catchBlock);
        Assert.Contains("continue;", catchBlock);

        // 增强取消也清理临时输出再传播取消
        int cancelCatch = run.IndexOf("catch (OperationCanceledException)", enhance, StringComparison.Ordinal);
        Assert.True(cancelCatch > enhance && cancelCatch < catchAt);
        string cancelBlock = run.Substring(cancelCatch, catchAt - cancelCatch);
        Assert.Contains("File.Delete(outPath)", cancelBlock);
        Assert.Contains("throw;", cancelBlock);
    }

    // ---------- A10: 抠图预处理固定 CPU 并预检 waifu2x ----------

    [Fact]
    public void A10_Cutout_preprocess_uses_fixed_cpu_and_prechecks_optional_waifu2x_before_running()
    {
        var code = StripComments(CutoutView());
        Assert.Contains("private const int CutoutGpuId = -1;", code);

        int pre = code.IndexOf("// 预处理(可选):先降噪/超分", StringComparison.Ordinal);
        if (pre < 0) pre = code.IndexOf("if (preDenoise)", StringComparison.Ordinal);
        int cutout = code.IndexOf("await CutoutService.CutoutAsync(", pre, StringComparison.Ordinal);
        Assert.True(pre >= 0 && cutout > pre, "找不到抠图预处理段");
        string preBlock = code.Substring(pre, cutout - pre);
        Assert.Contains("\"models-cunet\", 1, preDenoiseLevel, CutoutGpuId, false, progress, ct", preBlock);
        Assert.Contains("\"models-cunet\", 2, 0, CutoutGpuId, false, progress, ct", preBlock);
        Assert.DoesNotContain("CurrentGpuId", preBlock);

        // RunBtn 在 _running=true 之前预检 waifu2x 程序与 models-cunet 模型
        var run = ExtractMethod(code, "private async void RunBtn_Click(object sender, RoutedEventArgs e)");
        int running = run.IndexOf("_running = true;", StringComparison.Ordinal);
        Assert.True(running > 0);
        string precheck = run.Substring(0, running);
        Assert.Contains("PreDenoiseCheck.IsChecked == true || PreUpscaleCheck.IsChecked == true", precheck);
        Assert.Contains("EngineService.FindWaifu2x()", precheck);
        Assert.Contains("\"models-cunet\"", precheck);
        Assert.Contains("ShowErrorAsync(", precheck);
    }

    private static string ExtractMethodFrom(string source, string marker)
    {
        int start = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到标记: " + marker);
        int open = source.IndexOf('{', start);
        Assert.True(open > start);
        int depth = 0;
        for (int i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(start, i - start + 1);
            }
        }
        throw new InvalidOperationException("花括号不配对: " + marker);
    }
}
