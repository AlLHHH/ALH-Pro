using System;
using System.Collections.Generic;
using System.IO;

namespace ALHPro;

/// <summary>免费版图片照片/图片动漫/视频超分的**实际组件可用性**(供设备检查/自检接入)。
/// 只做存在性检查(不启动进程、不推理、不联网、不读权重内容),判据全部收敛在
/// <see cref="AlhPro.Core.UpscaleComponentAvailability"/> 纯逻辑里,本类只负责把真实引擎路径、
/// 页面模型名与 ONNX 查找结果采集进去。Video 不含 ffmpeg(由调用方另行 `ff && result.Video`)。</summary>
internal static class DeviceUpscaleAvailability
{
    /// <summary>返回实际图片照片、图片动漫及视频超分路线的组件可用性。
    /// 每条路线都要求对应 ncnn 引擎存在(与图片页/视频页的前置校验一致);ONNX 只作为 Real-ESRGAN 的备用路线。
    /// 任何探测异常都按不可用处理,不抛给 UI。</summary>
    internal static (bool Photo, bool Anime, bool Video) Detect()
    {
        try
        {
            string? esrganExe = EngineService.FindRealESRGAN();
            string? cuganExe = EngineService.FindRealCugan();
            if (esrganExe is null && cuganExe is null) return (false, false, false);

            var esrganModels = new List<string>(EngineService.PhotoModels.Length);
            foreach (var m in EngineService.PhotoModels) esrganModels.Add(m.Name);
            var cuganTags = new List<string>(AlhPro.Core.RealCugan.Tags.Length);
            foreach (var t in AlhPro.Core.RealCugan.Tags) cuganTags.Add(t.Tag);

            bool onnxX4Plus = false, onnxAnimeVideo = false, onnxWdn = false;
            if (esrganExe is not null)
            {
                // 只有 Real-ESRGAN 引擎存在时备用 ONNX 才可能被页面回退到;没有 exe 时不必白扫模型目录。
                try { onnxX4Plus = EsrganOnnxService.FindModel() is not null; } catch { }
                try { onnxAnimeVideo = EsrganOnnxService.FindAnimeVideoModel() is not null; } catch { }
                try { onnxWdn = EsrganOnnxService.FindWdnModel() is not null; } catch { }
            }

            var inputs = new AlhPro.Core.UpscaleComponentInputs
            {
                RealEsrganExePresent = esrganExe is not null,
                RealEsrganModels = esrganModels,
                // 用 File.Exists 直接探测候选权重路径(不递归枚举大目录、不读文件内容)。
                RealEsrganFileExists = rel => esrganExe is not null && ExistsUnder(esrganExe, rel),
                RealCuganExePresent = cuganExe is not null,
                RealCuganTags = cuganTags,
                RealCuganFileExists = rel => cuganExe is not null && ExistsUnder(cuganExe, rel),
                RealEsrganOnnxX4PlusPresent = onnxX4Plus,
                RealEsrganOnnxAnimeVideoPresent = onnxAnimeVideo,
                RealEsrganOnnxWdnPresent = onnxWdn,
                // waifu2x 只剩图片照片模式的可选预处理降噪;它是否存在不影响任何超分路线,故这里不探测。
                Waifu2xExePresent = false,
                Waifu2xOnnxPresent = false,
            };
            var result = AlhPro.Core.UpscaleComponentAvailability.Evaluate(inputs);
            return (result.Photo, result.Anime, result.Video);
        }
        catch
        {
            return (false, false, false);
        }
    }

    /// <summary>入口精确校验:按当前选中的 Real-CUGAN 标签与目标倍率核对程序 exe 与该档位所需权重。
    /// 供图片页「开始处理」/「区域放大」入口复用;不聚合其它档位或倍率,也不探测无关 waifu2x。</summary>
    internal static AlhPro.Core.RealCuganSelectionResult CheckRealCuganSelection(string? tag, double targetScale)
    {
        try
        {
            string? cuganExe = EngineService.FindRealCugan();
            var inputs = new AlhPro.Core.UpscaleComponentInputs
            {
                RealCuganExePresent = cuganExe is not null,
                RealCuganFileExists = rel => cuganExe is not null && ExistsUnder(cuganExe, rel),
            };
            return AlhPro.Core.UpscaleComponentAvailability.CheckRealCuganSelection(inputs, tag, targetScale);
        }
        catch
        {
            return new AlhPro.Core.RealCuganSelectionResult(
                AlhPro.Core.RealCuganSelectionStatus.EngineMissing, 0, "");
        }
    }

    /// <summary>视频页开始前的精确选择校验:按当前引擎/模型/目标倍率核对 exe 与配套 ncnn 权重。
    /// 只探测当前选择所需的那一个引擎目录与权重路径;不检查无关引擎,也不把 ONNX 备份当作放行条件。</summary>
    internal static AlhPro.Core.UpscaleSelectionResult CheckVideoUpscaleSelection(
        string? engine, string? model, double requestedScale)
    {
        try
        {
            bool isCugan = string.Equals(engine, AlhPro.Core.RealCugan.EngineName, StringComparison.OrdinalIgnoreCase);
            bool isAnime4k = !isCugan && AlhPro.Core.Upscale1x.UsesAnime4kShader((model ?? "").Trim());
            string? esrganExe = (isCugan || isAnime4k) ? null : EngineService.FindRealESRGAN();
            string? cuganExe = isCugan ? EngineService.FindRealCugan() : null;
            var inputs = new AlhPro.Core.UpscaleComponentInputs
            {
                RealEsrganExePresent = esrganExe is not null,
                RealEsrganFileExists = rel => esrganExe is not null && ExistsUnder(esrganExe, rel),
                RealCuganExePresent = cuganExe is not null,
                RealCuganFileExists = rel => cuganExe is not null && ExistsUnder(cuganExe, rel),
            };
            return AlhPro.Core.UpscaleComponentAvailability.CheckVideoUpscaleSelection(
                inputs, engine, model, requestedScale);
        }
        catch
        {
            return new AlhPro.Core.UpscaleSelectionResult(
                AlhPro.Core.UpscaleSelectionStatus.EngineMissing, 0, "");
        }
    }

    private static bool ExistsUnder(string exePath, string relativePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(dir)) return false;
            string rel = relativePath.Replace('/', Path.DirectorySeparatorChar);
            return File.Exists(Path.Combine(dir, rel));
        }
        catch { return false; }
    }
}
