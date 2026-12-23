using System;
using System.Collections.Generic;

namespace AlhPro.Core;

/// <summary>超分功能各路线可用性(纯逻辑结果)。
/// Photo = 图片页照片模式(Real-ESRGAN);Anime = 图片页动漫模式(Real-CUGAN);
/// Video = 视频页超分(Real-ESRGAN 或 Real-CUGAN,按分工约定不含 ffmpeg)。</summary>
public readonly record struct UpscaleAvailability(bool Photo, bool Anime, bool Video);

/// <summary>Real-CUGAN 当前选中档位在目标倍率下的组件检查结果。</summary>
public enum RealCuganSelectionStatus
{
    /// <summary>程序与该档位当前倍率所需权重均存在。</summary>
    Ready,
    /// <summary>引擎 exe 缺失。</summary>
    EngineMissing,
    /// <summary>当前选中档位/倍率所需的 param 或 bin 权重缺失(或标签不受支持)。</summary>
    WeightsMissing,
}

/// <summary>选中 Real-CUGAN 档位的精确检查结果(供入口提示缺的是程序还是哪一档倍率的权重)。</summary>
public readonly record struct RealCuganSelectionResult(
    RealCuganSelectionStatus Status,
    int EngineScale,
    string WeightStem);

/// <summary>视频超分开始前按当前选中的引擎/模型/目标倍率精确检查的结果。</summary>
public enum UpscaleSelectionStatus
{
    /// <summary>当前选择实际会用到的引擎程序与 ncnn 权重齐全。</summary>
    Ready,
    /// <summary>当前选择所需引擎 exe 缺失。</summary>
    EngineMissing,
    /// <summary>当前选择按倍率实际会加载的 param 或 bin 权重缺失/不成对。</summary>
    WeightsMissing,
}

/// <summary>视频页选中超分方案的精确检查结果(EngineScale=真实下发倍率,WeightStem=对应权重文件基名)。</summary>
public readonly record struct UpscaleSelectionResult(
    UpscaleSelectionStatus Status,
    int EngineScale,
    string WeightStem);

/// <summary>超分组件可用性判定所需的文件系统事实(由 UI 层采集;纯逻辑只消费这些事实,便于单测)。
/// 路径一律是相对于对应引擎 exe 所在目录的相对路径(用 '/' 分隔)。
/// 说明:<see cref="Waifu2xExePresent"/> / <see cref="Waifu2xOnnxPresent"/> 只记录在快照里用于说明
/// "旧判据把 waifu2x 当成超分路线"这一历史误报;图片照片/动漫与视频超分的实际分发都不使用 waifu2x
/// (waifu2x 只剩图片照片模式的**可选**预处理降噪,缺失不影响任何路线),所以 <see cref="UpscaleComponentAvailability.Evaluate"/>
/// **故意不读取**这两个字段。</summary>
public sealed class UpscaleComponentInputs
{
    /// <summary>Real-ESRGAN 引擎 exe 是否存在(与 EngineService.FindRealESRGAN() 同源)。</summary>
    public bool RealEsrganExePresent { get; init; }

    /// <summary>判断 Real-ESRGAN 引擎目录下某相对文件是否存在(目录分隔符用 '/')。</summary>
    public Func<string, bool> RealEsrganFileExists { get; init; } = static _ => false;

    /// <summary>图片/视频页实际可选的 Real-ESRGAN 模型名(来自 EngineService.PhotoModels)。</summary>
    public IReadOnlyList<string> RealEsrganModels { get; init; } = Array.Empty<string>();

    /// <summary>Real-CUGAN 引擎 exe 是否存在(与 EngineService.FindRealCugan() 同源)。</summary>
    public bool RealCuganExePresent { get; init; }

    /// <summary>判断 Real-CUGAN 引擎目录下某相对文件是否存在(目录分隔符用 '/')。</summary>
    public Func<string, bool> RealCuganFileExists { get; init; } = static _ => false;

    /// <summary>界面可选的 Real-CUGAN 标签(来自 RealCugan.Tags)。</summary>
    public IReadOnlyList<string> RealCuganTags { get; init; } = Array.Empty<string>();

    /// <summary>通用 Real-ESRGAN ONNX 模型(RealESRGAN_x4plus.onnx / realesrgan-x4plus.onnx)。</summary>
    public bool RealEsrganOnnxX4PlusPresent { get; init; }

    /// <summary>动漫 Real-ESRGAN ONNX 模型(realesr-animevideov3.onnx / RealESR-AnimeVideo-v3_x4.onnx)。</summary>
    public bool RealEsrganOnnxAnimeVideoPresent { get; init; }

    /// <summary>通用带降噪 Real-ESRGAN ONNX 模型(realesr-general-wdn-x4v3.onnx 等)。</summary>
    public bool RealEsrganOnnxWdnPresent { get; init; }

    /// <summary>waifu2x exe 是否存在;仅记录,不参与任何路线判定(见类型注释)。</summary>
    public bool Waifu2xExePresent { get; init; }

    /// <summary>waifu2x ONNX 模型是否存在;仅记录,不参与任何路线判定(见类型注释)。</summary>
    public bool Waifu2xOnnxPresent { get; init; }
}

/// <summary>真实免费版图片/视频超分路线的组件判据(纯逻辑、可单测;不启动进程、不读大文件)。
///
/// 对照实际页面/分发/回退:
///   · 图片照片模式(UpscaleView 非 CUGAN):引擎分发到 realesrgan;页面前置校验要求 Real-ESRGAN 引擎存在。
///     ncnn 路径单图/分块固定按 -s 4 跑,故某模型要求自己的 x4 权重(param+bin 配对):
///       - realesr-animevideov3 的权重按倍率分文件 ⇒ realesr-animevideov3-x4.{param,bin};
///       - x4plus 系 / general-x4v3 / wdn-x4v3 权重就是裸模型名 ⇒ <模型名>.{param,bin}。
///     ONNX 只是 ncnn 探测失败时的备用路线:页面仍要求 Real-ESRGAN exe 存在,且回退分支以
///     EsrganOnnxService.FindModel()(通用 x4plus ONNX)存在为条件。没有 exe 的纯 ONNX 会被页面拦截。
///   · 图片动漫模式(Real-CUGAN):引擎分发到 realcugan,**没有 ONNX 版本**;要求 Real-CUGAN exe 存在,
///     且某个受支持标签(models-se:-1/0/3)的 up2x/up3x/up4x 三套权重都有同名 param+bin 配对
///     (RealCugan.Tags 的每个档位都按 2x/3x/4x 支持;denoise1x/2x 不在下拉里也不计)。
///   · 视频超分:页面可选 Real-ESRGAN 或 Real-CUGAN(waifu2x 已移除),任一走通即可。
///     Real-ESRGAN 仍要求 exe;ncnn 权重按模型在视频页支持的原生倍率要求完整:
///       - realesr-animevideov3 支持 2x/3x/4x ⇒ 需要 -x2/-x3/-x4 三套 param+bin;
///       - 其余模型始终按原生 4x 跑再缩回 ⇒ 需要裸模型名的一套 param+bin。
///     备用 ONNX:引擎在且存在任一 Real-ESRGAN 对应 ONNX 模型即可(x4plus / animevideov3 / wdn 在
///     EsrganOnnxService.ResolveEsrganOnnxPath 里各有通道;图片页通用 x4plus 兜底见上)。
///   · 不同模型的 param/bin 不能拼凑(必须同目录同模型名配对);不相关引擎/模型(waifu2x、Anime4K 着色器、
///     未登记模型名)不满足任何路线。ONNX 与 waifu2x 都是可选件:缺少它们不影响完整 ncnn 路线的可用性。
/// </summary>
public static class UpscaleComponentAvailability
{
    private static readonly int[] RealCuganScales = { 2, 3, 4 };

    /// <summary>按实际页面/分发/回退判据计算(Photo, Anime, Video)。</summary>
    public static UpscaleAvailability Evaluate(UpscaleComponentInputs input)
    {
        if (input is null) return default;
        bool esrganPhoto = input.RealEsrganExePresent
            && (HasRealEsrganPhotoWeights(input) || input.RealEsrganOnnxX4PlusPresent);
        bool esrganVideo = input.RealEsrganExePresent
            && (HasRealEsrganVideoWeights(input)
                || input.RealEsrganOnnxX4PlusPresent
                || input.RealEsrganOnnxAnimeVideoPresent
                || input.RealEsrganOnnxWdnPresent);
        bool cugan = input.RealCuganExePresent && HasRealCuganWeights(input);
        return new UpscaleAvailability(esrganPhoto, cugan, esrganVideo || cugan);
    }

    /// <summary>Real-ESRGAN 是否具备图片照片模式所需的 x4 ncnn 权重(任一受支持模型完整配对即可)。</summary>
    public static bool HasRealEsrganPhotoWeights(UpscaleComponentInputs input)
    {
        if (input is null) return false;
        return HasRealEsrganWeights(input, photoOnly: true);
    }

    /// <summary>Real-ESRGAN 是否具备视频页任一受支持模型所需的完整 ncnn 权重。</summary>
    public static bool HasRealEsrganVideoWeights(UpscaleComponentInputs input)
    {
        if (input is null) return false;
        return HasRealEsrganWeights(input, photoOnly: false);
    }

    /// <summary>按当前选中的 Real-CUGAN 标签与目标倍率检查必需组件(**只看当前选中项**,不拿别的档位/模型的可用性代替)。
    /// 复用 <see cref="EngineScalePolicy.Decide"/> 得到真实下发的 -s(1x/2x 都走 2x 权重),再用
    /// RealCugan.ModelDir/Noise 定位该档位该倍率唯一会加载的 up{scale}x-{weight}.param+bin。
    /// 只做纯逻辑;不改变倍率策略,也不把其它倍率/档位的权重当成本次必需项。</summary>
    public static RealCuganSelectionResult CheckRealCuganSelection(
        UpscaleComponentInputs input, string? selectedTag, double requestedScale)
    {
        string tag = (selectedTag ?? "").Trim();
        int engineScale = EngineScalePolicy.Decide(RealCugan.EngineName, tag, requestedScale).EngineScale;
        if (input is null || !input.RealCuganExePresent)
            return new RealCuganSelectionResult(RealCuganSelectionStatus.EngineMissing, engineScale, "");
        if (!RealCugan.IsSupportedTag(tag))
            return new RealCuganSelectionResult(RealCuganSelectionStatus.WeightsMissing, engineScale, "");
        string? weight = CuganWeightName(tag);
        if (weight is null)
            return new RealCuganSelectionResult(RealCuganSelectionStatus.WeightsMissing, engineScale, "");
        string stem = $"up{engineScale}x-{weight}";
        var exists = input.RealCuganFileExists ?? (static _ => false);
        bool ok = HasWeightPair(exists, RealCugan.ModelDir(tag), stem);
        return new RealCuganSelectionResult(
            ok ? RealCuganSelectionStatus.Ready : RealCuganSelectionStatus.WeightsMissing,
            engineScale, stem);
    }

    /// <summary>视频超分开始前按当前选中的引擎、模型和目标倍率精确核对(只查当前选择真正会用到的组件):
    ///   · Real-ESRGAN:animevideov3 按 EngineScalePolicy 落到 x2/x3/x4 对应某一套;其余模型固定原生 4x 的裸模型名权重。
    ///     1x 档同样走该映射(animevideov3→2x、4x-only→4x);Anime4K 着色器项成功路径只用 ffmpeg,
    ///     不要求 Real-ESRGAN exe 或 ncnn 权重(失败回退 animevideov3 2x 时由回退点按同一判定再查)。
    ///   · Real-CUGAN:复用 <see cref="CheckRealCuganSelection"/>(档位 + EngineScalePolicy.Decide + models-se 权重)。
    ///   · 与当前选择无关的引擎/模型/其它倍率权重缺失不会拦;ONNX 备份不参与也不用于放行(不新增纯 ONNX 通道)。</summary>
    public static UpscaleSelectionResult CheckVideoUpscaleSelection(
        UpscaleComponentInputs input, string? engine, string? model, double requestedScale)
    {
        bool isCugan = string.Equals(engine, RealCugan.EngineName, StringComparison.OrdinalIgnoreCase);
        if (isCugan)
        {
            var c = CheckRealCuganSelection(input, model, requestedScale);
            UpscaleSelectionStatus status = c.Status switch
            {
                RealCuganSelectionStatus.Ready => UpscaleSelectionStatus.Ready,
                RealCuganSelectionStatus.EngineMissing => UpscaleSelectionStatus.EngineMissing,
                _ => UpscaleSelectionStatus.WeightsMissing,
            };
            return new UpscaleSelectionResult(status, c.EngineScale, c.WeightStem);
        }

        string m = (model ?? "").Trim();
        if (string.Equals(m, Upscale1x.RealTag, StringComparison.OrdinalIgnoreCase))
            m = Upscale1x.RealEngineModel;
        if (m.Length == 0) m = "realesr-animevideov3";
        int engineScale = EngineScalePolicy.Decide("realesrgan", m, requestedScale).EngineScale;
        // Anime4K 着色器项成功路径只用 ffmpeg libplacebo,不依赖 Real-ESRGAN exe 或 ncnn 权重;
        // 着色器失败后回退到 animevideov3 2x 时再由回退点按同一套判定核对 exe/权重。
        if (Upscale1x.UsesAnime4kShader(m))
            return new UpscaleSelectionResult(UpscaleSelectionStatus.Ready, engineScale, "");
        if (input is null || !input.RealEsrganExePresent)
            return new UpscaleSelectionResult(UpscaleSelectionStatus.EngineMissing, engineScale, "");

        string stem = m.Contains("animevideov3", StringComparison.OrdinalIgnoreCase)
            ? $"{m}-x{engineScale}"
            : m;
        var exists = input.RealEsrganFileExists ?? (static _ => false);
        bool ok = HasWeightPair(exists, EsrganModelDir.For(m), stem);
        return new UpscaleSelectionResult(
            ok ? UpscaleSelectionStatus.Ready : UpscaleSelectionStatus.WeightsMissing,
            engineScale, stem);
    }

    /// <summary>把视频超分入口的缺件结果转成一条通俗短提示(≤40 字);齐全返回 null。
    /// 缺程序与缺权重分别给不同话术,不拼无关组件。</summary>
    public static string? FormatVideoSelectionMessage(string? engine, UpscaleSelectionResult result)
    {
        if (result.Status == UpscaleSelectionStatus.Ready) return null;
        string label = string.Equals(engine, RealCugan.EngineName, StringComparison.OrdinalIgnoreCase)
            ? "Real-CUGAN" : "Real-ESRGAN";
        if (result.Status == UpscaleSelectionStatus.EngineMissing)
            return $"缺少 {label} 引擎，请重装或恢复引擎包";
        int scale = result.EngineScale > 0 ? result.EngineScale : 2;
        return $"所选 {label} 模型缺少 {scale}x 配套权重，请重装或恢复引擎包";
    }

    /// <summary>Real-CUGAN 是否具备任一受支持标签的 models-se 2x/3x/4x 完整权重配对。</summary>
    public static bool HasRealCuganWeights(UpscaleComponentInputs input)
    {
        if (input is null) return false;
        var exists = input.RealCuganFileExists ?? (static _ => false);
        var tags = input.RealCuganTags;
        if (tags is null) return false;

        foreach (var raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string tag = raw.Trim();
            if (!RealCugan.IsSupportedTag(tag)) continue;
            string? weight = CuganWeightName(tag);
            if (weight is null) continue;
            string dir = RealCugan.ModelDir(tag);
            bool complete = true;
            foreach (int scale in RealCuganScales)
            {
                if (!HasWeightPair(exists, dir, $"up{scale}x-{weight}"))
                {
                    complete = false;
                    break;
                }
            }
            if (complete) return true;
        }
        return false;
    }

    private static bool HasRealEsrganWeights(UpscaleComponentInputs input, bool photoOnly)
    {
        var exists = input.RealEsrganFileExists ?? (static _ => false);
        var models = input.RealEsrganModels;
        if (models is null) return false;

        foreach (var raw in models)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string model = raw.Trim();
            string dir = EsrganModelDir.For(model);
            if (model.Contains("animevideov3", StringComparison.OrdinalIgnoreCase))
            {
                if (photoOnly)
                {
                    // 图片页单图/分块固定 -s 4 ⇒ 只要求 x4 这一套。
                    if (HasWeightPair(exists, dir, model + "-x4")) return true;
                }
                else
                {
                    // 视频页 1x(按 2x 缩回)/2x/3x/4x 对应 x2/x3/x4 三套,缺一就会在对应档静默出无效画面。
                    if (HasWeightPair(exists, dir, model + "-x2")
                        && HasWeightPair(exists, dir, model + "-x3")
                        && HasWeightPair(exists, dir, model + "-x4")) return true;
                }
            }
            else if (HasWeightPair(exists, dir, model))
            {
                // x4plus 系 / general-x4v3 / wdn-x4v3:权重文件就是裸模型名(param+bin),引擎按原生 4x 跑。
                return true;
            }
        }
        return false;
    }

    private static string? CuganWeightName(string tag) => RealCugan.Noise(tag) switch
    {
        -1 => "conservative",
        0 => "no-denoise",
        1 => "denoise1x",
        2 => "denoise2x",
        3 => "denoise3x",
        _ => null,
    };

    private static bool HasWeightPair(Func<string, bool> exists, string dir, string stem)
    {
        string prefix = NormalizeRelativeDir(dir);
        return FileExists(exists, prefix + stem + ".param")
            && FileExists(exists, prefix + stem + ".bin");
    }

    private static string NormalizeRelativeDir(string? dir)
    {
        string d = (dir ?? "").Replace('\\', '/').Trim();
        while (d.StartsWith("./", StringComparison.Ordinal)) d = d[2..];
        return d.Length == 0 ? "" : d.TrimEnd('/') + "/";
    }

    private static bool FileExists(Func<string, bool> exists, string relativePath)
    {
        try { return exists(relativePath); }
        catch { return false; }
    }
}
