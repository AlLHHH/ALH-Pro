using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>任务 V(视频核心处理)审计修复回归测试：A1、A2、A3、A4、A11、C4。
/// 测试项目只引用 AlhPro.Core(不引用 WinUI)，所以 UI 侧接线用源码契约钉住；
/// 倍率策略等纯逻辑直接调用 Core.EngineScalePolicy 验证。</summary>
public class AuditFixVideoTests
{
    // ───────────── A1：RIFE ONNX GPU 路线遇到 CPU 会话不得静默整批落 CPU ─────────────

    [Fact]
    public void Rife_onnx_exposes_real_session_device_and_rejects_cpu_fallback_on_gpu_route()
    {
        string rife = ReadRepoFile("ImgUpscalerUI", "RifeOnnxService.cs");
        Assert.Contains("public static int ActualDmlDeviceOfSession(InferenceSession session)", rife);
        Assert.Contains("public static bool IsSessionOnDml(InferenceSession session)", rife);
        Assert.Contains("static int DmlOfSession(InferenceSession session)", rife);
        // 不再用调用方请求的 gpuId 兜底把未知/CPU 会话说成 DirectML。
        Assert.DoesNotContain("(gpuId >= 0 ? gpuId : -1)", rife);
        // CreateSessions 中途失败要释放已建会话，不能泄漏。
        Assert.Contains("arr[j].Dispose()", rife);
        // RunCore：请求 GPU 但实际会话是 CPU 时明确抛出。
        Assert.Contains("if (gpuId >= 0 && dmDevice < 0)", rife);
        Assert.Contains("实际是 CPU 会话", rife);

        string video = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains("RifeOnnxService.ActualDmlDeviceOfSession(sessions[i])", video);
        Assert.Contains("if (Array.Exists(actualDml, d => d < 0))", video);
        Assert.Contains("实际不是 DirectML 会话", video);
        // 日志不能再把"请求设备"写成已经坐实的实际 DirectML 设备。
        Assert.DoesNotContain("目标设备:DirectML #", video);
        Assert.Contains("请求设备:DirectML #", video);
        Assert.Contains("实际设备:", video);
    }

    // ───────────── A2：无 DirectML/0 帧不得当成功；产出与交付帧数必须校验 ─────────────

    [Fact]
    public void Rife_onnx_no_dml_throws_instead_of_silent_return_and_validates_frames()
    {
        string video = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        string rifeDir = Slice(video,
            "private static async Task RifeOnnxInterpDirAsync(",
            "/// <summary>复制文件(失败静默忽略)。</summary>");

        // 无 DirectML 设备：抛明确异常（不是只写日志 return）。
        int dmlGuard = rifeDir.IndexOf("if (dmlGpu < 0)", StringComparison.Ordinal);
        Assert.True(dmlGuard >= 0, "找不到 dmlGpu<0 分支");
        int dmlNext = rifeDir.IndexOf("// 并发度受显存墙约束", dmlGuard, StringComparison.Ordinal);
        Assert.True(dmlNext > dmlGuard, "找不到 dmlGpu 分支结束位置");
        string dmlBlock = rifeDir.Substring(dmlGuard, dmlNext - dmlGuard);
        Assert.Contains("throw new InvalidOperationException(msg);", dmlBlock);
        Assert.DoesNotContain("return;", dmlBlock);

        // 输入不足/无帧对也不再静默 return。
        Assert.DoesNotContain("if (files.Count < 2) return;", rifeDir);
        Assert.DoesNotContain("if (pairs <= 0) return;", rifeDir);
        Assert.Contains("输入帧不足", rifeDir);
        // 输出前必须校验实际产出恰好是目标帧数序列。
        Assert.Contains("ValidateFrameSequenceOrThrow(oDir, target, \"补帧 ONNX\")", rifeDir);

        // TryOnnxAsync 不再无条件 return true：先校验实际产出与目标一致，失败走降级/报错。
        string tryOnnx = Slice(video,
            "async Task<bool> TryOnnxAsync()",
            "// 【任务 O2】已知 ncnn 在本段输入尺寸下会");
        Assert.Contains("ValidateFrameSequenceOrThrow(onnxOut!, onnxTarget", tryOnnx);
        Assert.True(tryOnnx.IndexOf("ValidateFrameSequenceOrThrow", StringComparison.Ordinal)
            < tryOnnx.IndexOf("return true;", StringComparison.Ordinal),
            "TryOnnxAsync 必须在校验产出后再返回 true");
        Assert.Contains("catch (Exception ex)", tryOnnx);
        Assert.Contains("ResetFrameOutputDir(onnxOut!)", tryOnnx);

        // InterpSegmentAsync：交付前校验实际产出，交付数不足/不符直接失败，不静默截短成片。
        string seg = Slice(video,
            "private static async Task<int> InterpSegmentAsync(",
            "/// <summary>把引擎产出的一帧交付到最终目录");
        Assert.Contains("int expectedOutFrames;", seg);
        Assert.Contains("expectedOutFrames = targetFrames;", seg);
        Assert.Contains("expectedOutFrames = inLen;", seg);
        Assert.Contains("expectedOutFrames = 1;", seg);
        Assert.Contains("ValidateFrameSequenceOrThrow(finalOut, expectedOutFrames", seg);
        Assert.Contains("if (dropped > 0)", seg);
        Assert.Contains("if (delivered != expectedOutFrames)", seg);
        Assert.Contains("交付帧数不足", seg);
        // ncnn 产出帧数任何不符（不止 <50%）都要走降级，而不是当成功。
        Assert.Contains("outCount != watchTotal", seg);
    }

    // ───────────── A3：ONNX 超分会话池回退优先保留真实 DML 会话 ─────────────

    [Fact]
    public void Upscale_session_pool_keeps_real_dml_session_and_never_falls_back_to_batch_cpu()
    {
        string esrganRaw = ReadRepoFile("ImgUpscalerUI", "EsrganOnnxService.cs");
        string esrgan = CodeOnly(esrganRaw);
        string pool = CodeOnly(Slice(esrganRaw,
            "if (poolFailed > 0 || (wantGpu && Array.Exists(sessionDml, x => x < 0)))",
            "// 【让\"批间停顿\"可见】"));

        Assert.Contains("keep = Array.FindIndex(sessionDml, d => d >= 0);", pool);
        Assert.DoesNotContain("Array.FindIndex(sessions", pool);
        Assert.Contains("if (s == keep) continue;", pool);
        Assert.Contains("sessions[s]?.Dispose()", pool);
        Assert.Contains("sessionDml = new[] { keptDml };", pool);
        // 没有任何真实 DML 会话时必须明确失败，不能保留 CPU 会话冒充 GPU。
        Assert.Contains("if (keep < 0)", pool);
        Assert.Contains("没有建出任何真实 DirectML 会话", pool);
        Assert.Contains("throw new InvalidOperationException(msg);", pool);
        Assert.DoesNotContain("并整批在 CPU 上运行", pool);
        // GPU 路线 DML append 失败时不创建 CPU 会话冒充 GPU。
        Assert.Contains("gpuSessionFailed", esrgan);
        Assert.Contains("本路不创建 CPU 会话兜底", esrgan);
    }

    // ───────────── A4：切 ONNX 前清目录/统一扩展名/不重复交付 ─────────────

    [Fact]
    public void Onnx_switch_resets_output_dir_and_rejects_mixed_or_duplicate_frames()
    {
        string video = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        string rifeDir = Slice(video,
            "private static async Task RifeOnnxInterpDirAsync(",
            "/// <summary>复制文件(失败静默忽略)。</summary>");
        int resetAt = rifeDir.IndexOf("ResetFrameOutputDir(oDir);", StringComparison.Ordinal);
        int firstWriteAt = rifeDir.IndexOf("string left = Path.Combine(oDir", StringComparison.Ordinal);
        Assert.True(resetAt >= 0 && firstWriteAt > resetAt, "切 ONNX 前必须先清理/重建输出目录");
        Assert.Contains("拒绝清空输入帧", rifeDir);

        Assert.Contains("private static void ResetFrameOutputDir(string dir)", video);
        string validator = Slice(video,
            "private static List<string> ValidateFrameSequenceOrThrow(string dir, int expected, string stage)",
            "private static async Task<int> InterpSegmentAsync(");
        Assert.Contains("files.Count != expected", validator);
        Assert.Contains("idx != i + 1", validator);
        Assert.Contains("ext != e", validator);
        Assert.Contains("混有", validator);
        Assert.Contains("拒绝交付截短/错位的成片", validator);
        // 交付前校验接入两个关键点：ONNX 产出校验 + 分段交付前校验。
        Assert.Contains("ValidateFrameSequenceOrThrow(oDir, target, \"补帧 ONNX\")", rifeDir);
        string seg = Slice(video,
            "private static async Task<int> InterpSegmentAsync(",
            "/// <summary>把引擎产出的一帧交付到最终目录");
        Assert.Contains("ValidateFrameSequenceOrThrow(finalOut, expectedOutFrames", seg);
    }

    // ───────────── A11：最后一档探测被取消时复位 _hwProbed 并把状态退回 Unknown ─────────────

    [Fact]
    public void Cancelled_last_hw_encoder_probe_releases_latch_and_resets_state_to_unknown()
    {
        string code = ReadRepoFile("ImgUpscalerUI", "VideoService.Encode.cs");
        string probe = Slice(code,
            "private static async Task EnsureHwProbeAsync(",
            "private static async Task<bool> TryProbeEncoderAsync(");
        string compact = System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(probe, @"//.*?$", "", System.Text.RegularExpressions.RegexOptions.Multiline),
            @"\s+", " ").Trim();

        Assert.Contains("if (ct.IsCancellationRequested) encoderPassCompleted = false;", compact);
        Assert.Contains("bool incompleteCancelledPass = !encoderPassCompleted && WorkingHwEncoders.Count == 0;", compact);
        Assert.Contains("if (incompleteCancelledPass) { _hwProbed = false; SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Unknown); }", compact);
        // 已有可用编码器仍保持 Available；完整探测无编码器才 Unavailable；超时仍 Failed。
        Assert.Contains("if (WorkingHwEncoders.Count > 0) SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Available);", compact);
        Assert.Contains("else SetHwProbeStateLocked(AlhPro.Core.DeviceEncoderState.Unavailable);", compact);
        // 收尾日志不能把被取消/未完成误报成"全部不可用"。
        Assert.Contains("探测被取消/未完成", compact);
    }

    // ───────────── C4：1x 倍率按模型原生权重；Route 与文案不再写死 2x ─────────────

    [Theory]
    [InlineData("realesrgan", "realesrgan-x4plus", 4.0)]
    [InlineData("realesrgan", "realesrgan-x4plus-anime", 4.0)]
    [InlineData("realesrgan", "realesrgan-general-x4v3", 4.0)]
    [InlineData("realesrgan", "realesrgan-general-wdn-x4v3", 4.0)]
    [InlineData("realesrgan", "realesr-animevideov3", 2.0)]
    [InlineData("realcugan", "models-se:-1", 2.0)]
    public void Shrink1x_engine_scale_follows_model_native_weight(string engine, string model, double expected)
    {
        Assert.Equal(expected, AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale(engine, model));
    }

    [Fact]
    public void X4_only_model_1x_path_runs_native_4x_then_shrinks()
    {
        var decision = AlhPro.Core.EngineScalePolicy.Decide("realesrgan", "realesrgan-x4plus", 1.0);
        Assert.Equal(4, decision.EngineScale);
        Assert.Equal(0.25, decision.ShrinkRatio, 6);
        Assert.True(decision.NeedsShrinkBack);

        string video = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains("double oneXEngineScale = AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale(engine, model);", video);
        Assert.Contains("double shrink1xScale = upscaleShrink1x ? oneXEngineScale : scale;", video);
        // 两处文案不再写死 2x，而是按真实倍率展示。
        Assert.DoesNotContain("照样按 2x 跑再缩回", video);
        Assert.DoesNotContain("帧从 2x 缩回原始尺寸", video);
        Assert.Contains("照样按 {oneXEngineScale:0.##}x 放大再缩回", video);
        Assert.Contains("帧从 {shrink1xScale:0.##}x 缩回原始尺寸", video);
    }

    [Fact]
    public void Video_view_route_fingerprint_uses_shrink1x_scale_for_selected_model()
    {
        string route = ReadRepoFile("ImgUpscalerUI", "Views", "VideoView.Route.cs");
        Assert.Contains("CurrentEngineModelForDisplay()", route);
        Assert.Contains("AlhPro.Core.EngineScalePolicy.Shrink1xEngineScale(selEngine, selModel)", route);
        Assert.DoesNotContain("VideoScaleRadios.SelectedIndex == 0) scale = 2;", route);
        Assert.DoesNotContain("内部按 2x 超分再缩回", route);
    }

    // ───────────── 回归：RIFE v2 目录模式实测产出 2N（含重复末帧） ─────────────
    // 2026-12-20 独立临时目录实测：本地已有 rife-v2.3 权重 + rife-ncnn-vulkan.exe / rife-ncnn-vulkan-2026.exe，
    // 无 -n 目录模式输入 2/3/4/6 帧 → 4/6/8/12 帧，首尾 frame_000001..frame_00000{2N}，末两帧字节相同；
    // 输入 1 帧两个引擎均 0xC0000005 崩溃且 0 产出；v4.6 显式 -n 11 仍出 11 帧（末两帧不同），-n 12 出 12 帧。

    [Theory]
    [InlineData(-4, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 0)]   // 实测目录模式单帧输入进程 0xC0000005 崩溃、0 产出；单帧段由 VideoService 直接复制不走引擎
    [InlineData(2, 4)]
    [InlineData(3, 6)]
    [InlineData(4, 8)]
    [InlineData(6, 12)]
    public void Rife_v2_default_directory_pass_produces_two_n_frames(int inLen, int expected)
        => Assert.Equal(expected, AlhPro.Core.VideoPipeline.RifeV2PassOutputFrames(inLen));

    [Fact]
    public void Rife_v2_cascade_uses_actual_two_n_output_as_next_input()
    {
        int pass1 = AlhPro.Core.VideoPipeline.RifeV2PassOutputFrames(6);
        int pass2 = AlhPro.Core.VideoPipeline.RifeV2PassOutputFrames(pass1);
        int pass3 = AlhPro.Core.VideoPipeline.RifeV2PassOutputFrames(pass2);
        Assert.Equal(12, pass1);
        Assert.Equal(24, pass2);
        Assert.Equal(48, pass3);
    }

    [Fact]
    public void Video_service_v2_branch_expects_measured_two_n_and_keeps_strict_frame_validation()
    {
        string video = ReadRepoFile("ImgUpscalerUI", "VideoService.cs");
        string seg = Slice(video,
            "private static async Task<int> InterpSegmentAsync(",
            "/// <summary>把引擎产出的一帧交付到最终目录");
        string v2 = Slice(seg,
            "// v2 架构模型(anime/HD/UHD/v2.3)不支持 -n(默认 2x)",
            "// 单帧段:直接复制,不插值");
        Assert.Contains("RifeV2PassOutputFrames(inLen)", v2);
        Assert.DoesNotContain("inLen * 2", v2);
        Assert.Contains("expectedOutFrames = inLen;", v2);
        // 严格校验不能因真实输出 2N 而放宽：少尾帧/多帧/重复交付都要失败。
        Assert.Contains("outCount != watchTotal", seg);
        Assert.Contains("files.Count != expected", video);
        Assert.Contains("idx != i + 1", video);
        Assert.Contains("ext != e", video);
        Assert.Contains("ValidateFrameSequenceOrThrow(finalOut, expectedOutFrames", seg);
        // v4 现有路径不回退：仍传显式 -n targetFrames，按 targetFrames 校验，不走 v2 默认 2N 公式。
        string v4 = Slice(seg,
            "if (IsV4Model(interpModel))",
            "// v2 架构模型(anime/HD/UHD/v2.3)不支持 -n(默认 2x)");
        Assert.Contains("-n {targetFrames}", v4);
        Assert.Contains("expectedOutFrames = targetFrames;", v4);
        Assert.Contains("ValidateFrameSequenceOrThrow(oDir, target", video);
    }

    // ───────────── 辅助 ─────────────

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到起始标记 {startMarker}");
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"找不到结束标记 {endMarker}");
        return source.Substring(start, end - start);
    }

    private static string CodeOnly(string source)
        => string.Join("\n", source.Split('\n').Select(l =>
        {
            int i = l.IndexOf("//", StringComparison.Ordinal);
            return i >= 0 ? l.Substring(0, i) : l;
        }));

    private static string ReadRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }
}
