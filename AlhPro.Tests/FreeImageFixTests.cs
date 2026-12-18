using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 免费版图片管线 4 个 P1 回归钉子：
/// ① 截断 JPEG/PNG 必须在解码/超分前被结构标记校验拦下；
/// ② 分块超分必须按目标扩展名转码，不能把 PNG 字节直接复制进 .jpg；
/// ③ 抠图不得把空白图的 0.01~0.05 峰值 min-max 拉成"主体"；
/// ④ ONNX 落盘必须接收取消令牌并原子提交，取消后不能回写已删除的 outPath。
///
/// 字节校验与阈值判定都放在 AlhPro.Core，测试直接跑真实实现；WinUI 侧无法在
/// 测试工程引用的部分用源码契约钉住接线，防止后续重构把修复悄悄删掉。
/// </summary>
public sealed class FreeImageFixTests : IDisposable
{
    private readonly string _dir;

    public FreeImageFixTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "alhpro_free_imgfix_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 清理失败忽略 */ }
    }

    // ── ① 截断图片结构校验（真实字节） ─────────────────────────────────

    [Fact]
    public void 合法JPEG带FFD9结束标记不抛异常()
    {
        var path = Write("valid.jpg", JpegFile(withEoi: true));
        ImageInputValidation.Validate(path);
    }

    [Fact]
    public void 截断JPEG缺少FFD9必须抛中文不完整异常()
    {
        var path = Write("truncated.jpg", JpegFile(withEoi: false));
        var ex = Assert.Throws<InvalidOperationException>(() => ImageInputValidation.Validate(path));
        Assert.Contains("图片文件不完整", ex.Message);
        Assert.Contains("中断", ex.Message);
    }

    [Fact]
    public void 合法PNG带IEND结束块不抛异常()
    {
        var path = Write("valid.png", PngFile(withIend: true));
        ImageInputValidation.Validate(path);
    }

    [Fact]
    public void 截断PNG缺少IEND必须抛中文不完整异常()
    {
        var path = Write("truncated.png", PngFile(withIend: false));
        var ex = Assert.Throws<InvalidOperationException>(() => ImageInputValidation.Validate(path));
        Assert.Contains("图片文件不完整", ex.Message);
        Assert.Contains("中断", ex.Message);
    }

    [Fact]
    public void 极小截断JPEG也不能因为文件太短而绕过校验()
    {
        var path = Write("tiny.jpg", new byte[] { 0xFF, 0xD8, 0x00, 0x01 });
        Assert.Throws<InvalidOperationException>(() => ImageInputValidation.Validate(path));
    }

    [Fact]
    public void 非JPEG和PNG格式直接放行()
    {
        // GIF/BMP/WebP/HEIC 没有统一的尾部结束标记，不能按 JPEG/PNG 的规则误拦。
        var gif = new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }
            .Concat(Enumerable.Repeat((byte)0x41, 80)).ToArray();
        ImageInputValidation.Validate(Write("clip.gif", gif));

        var bmp = new byte[] { (byte)'B', (byte)'M' }
            .Concat(Enumerable.Repeat((byte)0x42, 80)).ToArray();
        ImageInputValidation.Validate(Write("clip.bmp", bmp));
    }

    [Fact]
    public void 按文件头魔数识别而不是按扩展名()
    {
        // 扩展名是 .dat/.txt 也要按真实内容拦下截断图。
        Assert.Throws<InvalidOperationException>(() =>
            ImageInputValidation.Validate(Write("actually-truncated-jpeg.dat", JpegFile(withEoi: false))));
        Assert.Throws<InvalidOperationException>(() =>
            ImageInputValidation.Validate(Write("actually-truncated-png.txt", PngFile(withIend: false))));

        // 反过来：扩展名写成 .jpg 的 GIF 不能被 JPEG 规则误拦。
        var gif = new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }
            .Concat(Enumerable.Repeat((byte)0x41, 80)).ToArray();
        ImageInputValidation.Validate(Write("not-really.jpg", gif));
    }

    [Fact]
    public void 结束标记不在尾部64KB时仍能全流扫描到()
    {
        // 合法的"EOI 后还带大段附加数据"文件：尾块没有 FFD9，只有从头全扫才能找到。
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange(Enumerable.Repeat((byte)0x42, 200 * 1024));
        bytes.Add(0xFF);
        bytes.Add(0xD9);
        bytes.AddRange(Enumerable.Repeat((byte)0x43, 100 * 1024));
        var path = Write("marker-before-trailer.jpg", bytes.ToArray());

        ImageInputValidation.Validate(path);
    }

    [Fact]
    public void 大文件截断JPEG也必须被全流扫描拦下()
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange(Enumerable.Repeat((byte)0x42, 300 * 1024));
        var path = Write("large-truncated.jpg", bytes.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => ImageInputValidation.Validate(path));
        Assert.Contains("图片文件不完整", ex.Message);
    }

    [Fact]
    public void 不存在的文件交给后续解码流程报错而不是校验器抛IO()
    {
        ImageInputValidation.Validate(Path.Combine(_dir, "missing.jpg"));
    }

    // ── ③ 抠图主体判定阈值（真实数值） ─────────────────────────────────

    [Theory]
    [InlineData(0.0f, false)]
    [InlineData(0.02f, false)]
    [InlineData(0.05f, false)]
    [InlineData(0.149f, false)]
    [InlineData(0.15f, true)]
    [InlineData(0.5f, true)]
    [InlineData(0.9f, true)]
    public void 只有原始峰值达到判定线才算有主体(float peak, bool expected)
    {
        Assert.Equal(expected, CutoutThresholds.HasSubject(peak));
    }

    [Fact]
    public void 空白图峰值口径与专业版一致()
    {
        Assert.Equal(0.15f, CutoutThresholds.MinSubjectPeak);
        Assert.False(CutoutThresholds.HasSubject(float.NaN));
    }

    // ── EngineService 源码契约 ────────────────────────────────────────

    [Fact]
    public void 超分入口在缩放校验后删除旧输出前校验输入结构()
    {
        string src = Read("ImgUpscalerUI", "EngineService.cs");

        int scaleCheck = src.IndexOf("放大倍数必须在 0~32 之间", StringComparison.Ordinal);
        int validate = src.IndexOf("ValidateInputImageStream(input);", scaleCheck, StringComparison.Ordinal);
        int safePath = src.IndexOf("input = AudioService.FfmpegSafePath(input);", StringComparison.Ordinal);
        int deleteOld = src.IndexOf("if (File.Exists(output)) File.Delete(output);", StringComparison.Ordinal);
        int recursion = src.IndexOf("await UpscaleAsync(input, tmpUp", StringComparison.Ordinal);

        Assert.True(scaleCheck >= 0, "找不到 UpscaleAsync 的 scale 校验");
        Assert.True(validate > scaleCheck, "scale 校验之后必须调用 ValidateInputImageStream");
        Assert.True(safePath > validate, "输入校验必须在路径改写之前");
        Assert.True(deleteOld > validate, "输入校验必须在删除旧输出之前");
        Assert.True(recursion > validate, "输入校验必须在 1x 递归之前");

        Assert.Contains("AlhPro.Core.ImageInputValidation.Validate(input)", src);
        Assert.Contains("图片文件不完整", Read("AlhPro.Core", "ImageInputValidation.cs"));
    }

    [Fact]
    public void 分块成品必须按目标格式转码后再原子提交()
    {
        string src = Read("ImgUpscalerUI", "EngineService.cs");
        string flat = Flat(src);

        // 分块返回暂存 PNG，由调用方经 EnsureFinalOutput 真正转码成 JPG/PNG。
        Assert.Contains("EnsureFinalOutput(output,jpgQuality,pngCompress,staged)", flat);
        Assert.Contains("EnsureFinalOutput(stringoutput,floatjpgQuality=0.92f,intpngCompress=6,string?stagedSource=null)", flat);
        Assert.Contains("imgup_staged_", flat);
        Assert.Contains("File.Copy(stagedPng,staged,overwrite:true)", flat);
        Assert.Contains("File.Move(stagedOutput,output,overwrite:true)", flat);
        Assert.Contains("GuardSilentBlackOutput(input,output,engine,model,4)", flat);

        // 旧缺陷：canvas 存成 final.png 后直接 File.Copy 到用户 .jpg 路径。
        Assert.DoesNotContain("File.Copy(tmpOut,output,overwrite:true)", flat);
        Assert.DoesNotContain("File.Copy(stagedPng,output,overwrite:true)", flat);
    }

    // ── CutoutService 源码契约 ────────────────────────────────────────

    [Fact]
    public void 抠图必须在minmax拉伸前用原始峰值拦截空白图()
    {
        string src = Read("ImgUpscalerUI", "CutoutService.cs");
        string flat = Flat(src);

        int peakAssign = flat.IndexOf("peakConfidence=mx;", StringComparison.Ordinal);
        int hasSubject = flat.IndexOf("CutoutThresholds.HasSubject(mx)", StringComparison.Ordinal);
        int normalize = flat.IndexOf("(mask[y,x]-mn)/(mx-mn)", StringComparison.Ordinal);

        Assert.True(peakAssign > 0, "必须在拉伸前记录原始峰值 peakConfidence");
        Assert.True(hasSubject > peakAssign, "必须先做主体判定");
        Assert.True(normalize > hasSubject, "只有确有主体时才允许 min-max 拉伸");
        Assert.Contains("Array.Clear(mask,0,mask.Length)", flat);
        Assert.Contains("outfloatpeakConfidence", flat);
        Assert.Contains("CutoutThresholds.HasSubject(peakConfidence)", flat);

        // 4D/3D/2D/1D 输出都要能取到峰值，不能只支持 4D。
        Assert.Contains("dims.Length==4", flat);
        Assert.Contains("dims.Length==3", flat);
        Assert.Contains("dims.Length==2", flat);
        Assert.Contains("dims.Length==1", flat);

        Assert.Contains("没有检测到可抠出的主体", src);
        Assert.Contains("仅 ", src);   // 提示里带具体峰值百分比

        // 门槛判定必须在落盘之前：无主体时不得先写出全透明 PNG 再报错。
        int subjectGate = flat.IndexOf("CutoutThresholds.HasSubject(peakConfidence)", StringComparison.Ordinal);
        int saveOut = flat.IndexOf("SaveWithAlpha(src,alpha,output)", StringComparison.Ordinal);
        Assert.True(subjectGate > 0 && saveOut > subjectGate,
            "无主体提示必须在 SaveWithAlpha 之前，避免静默留下全透明成品");
    }

    // ── EsrganOnnxService 源码契约 ────────────────────────────────────

    [Fact]
    public void ONNX超分落盘必须带取消令牌并原子提交()
    {
        string src = Read("ImgUpscalerUI", "EsrganOnnxService.cs");
        string flat = Flat(src);

        Assert.Contains("private static void SaveFrameAtomic(System.Drawing.Bitmap bmp, string path, CancellationToken ct)", src);
        Assert.Contains(".part_", src);
        Assert.Contains("ct.ThrowIfCancellationRequested();File.Move(temp,path,overwrite:true)", flat);
        Assert.Contains("SaveScaled(System.Drawing.Bitmap src, string output, int ow, int oh, CancellationToken ct = default)", src);

        // 3 个 SaveScaled 调用点都必须把当前 ct 传进去，不能漏成默认值。
        Assert.Equal(3, Regex.Matches(flat, @"SaveScaled\([^)]*,ct\)").Count);

        // 精确尺寸分支也不能绕过原子落盘。
        Assert.Contains("SaveFrameAtomic(tileBmp,output,ct)", flat);
        Assert.Contains("SaveFrameAtomic(outBmp,output,ct)", flat);
        Assert.DoesNotContain("tileBmp.Save(output", flat);
        Assert.DoesNotContain("outBmp.Save(output", flat);
    }

    // ── helpers ──────────────────────────────────────────────────────

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] JpegFile(bool withEoi)
    {
        var bytes = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
        for (int i = 0; i < 96; i++)
            bytes.Add((byte)(0x20 + i % 0x5F));   // 避开 FF D9，确保截断样本里没有结束标记
        if (withEoi)
        {
            bytes.Add(0xFF);
            bytes.Add(0xD9);
        }
        return bytes.ToArray();
    }

    private static byte[] PngFile(bool withIend)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (int i = 0; i < 96; i++)
            bytes.Add((byte)(0x20 + i % 0x5F));
        if (withIend)
            bytes.AddRange(new byte[] { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 });
        return bytes.ToArray();
    }

    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }

    private static string Flat(string text)
        => text.Replace(" ", "").Replace("\t", "").Replace("\r", "").Replace("\n", "");
}
