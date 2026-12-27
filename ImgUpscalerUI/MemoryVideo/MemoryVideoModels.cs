using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AlhPro.Core;

namespace ALHPro;

/// <summary>只匹配免费版可选的原厂权重。无需将帧写到文件系统。</summary>
internal static class MemoryVideoModels
{
    // 与界面/既有模型表逐字一致的 ncnn 权重目录。新增模型必须同时在这里与界面表出现，
    // 不允许“按前缀猜一个目录”的兜底，否则就是静默换权。
    private static readonly Dictionary<string, string> RifeDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rife-v4.6"] = "rife-v4.6",
        ["rife-v4.13"] = "rife-v4.13",
        ["rife-v4.26"] = "rife-v4.26",
    };
    private static readonly HashSet<string> NcnnEsrganModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "realesr-animevideov3",
        "realesr-general-x4v3",
        "realesr-general-wdn-x4v3",
        "realesrgan-x4plus-anime",
        "realesrgan-x4plus",
    };

    /// <summary>补帧模型能力探测。model 必须是界面真实档位名，不做前缀猜测。</summary>
    public static MemoryModelProbe DescribeInterp(string model, MemoryVideoModelOptions? options = null)
    {
        var opt = options ?? MemoryVideoModelOptions.Default;
        string tag = (model ?? "").Trim();
        MemoryNcnnRuntimeInfo runtime = MemoryNcnnRuntime.Probe(opt);
        string? enginesRoot = FindEnginesRoot(opt);

        if (RifeDirectories.TryGetValue(tag, out string? subdir))
        {
            string? dir = enginesRoot == null ? null : Path.Combine(enginesRoot, "rife", subdir);
            MemoryModelProbe rife = BuildWeightProbe(MemoryVideoModelKind.FrameInterp, "rife", tag, runtime, dir,
                "flownet.param", "flownet.bin", 1, 1.0, new[] { "rife.Warp" }, MemoryTimestepMode.Scalar,
                "RIFE ncnn 权重，时间步 in2 为与图像同尺寸的 1 通道平面 t；warp 层按“图像在前、光流在后”的双输入采样");
            return rife;
        }

        return BuildProbe(MemoryVideoModelKind.FrameInterp, "", tag, false, false, runtime, null, null,
            1, 1.0, Array.Empty<string>(), 0, MemoryTimestepMode.None,
            $"未知补帧模型 {tag}：拒绝按前缀猜测权重，避免静默换权");
    }

    public static MemoryModelProbe DescribeUpscale(string engine, string model, int targetScale, MemoryVideoModelOptions? options = null)
    {
        var opt = options ?? MemoryVideoModelOptions.Default;
        string engineId = (engine ?? "").Trim();
        string tag = (model ?? "").Trim();
        int requested = targetScale > 0 ? targetScale : 1;
        MemoryNcnnRuntimeInfo runtime = MemoryNcnnRuntime.Probe(opt);
        string? enginesRoot = FindEnginesRoot(opt);

        if (RealCugan.IsRealCuganId(engineId))
        {
            return DescribeRealCugan(tag, requested, runtime, enginesRoot);
        }
        if (string.Equals(engineId, "realesrgan", StringComparison.OrdinalIgnoreCase))
        {
            return DescribeRealEsrgan(tag, requested, runtime, enginesRoot);
        }
        return BuildProbe(MemoryVideoModelKind.Upscale, engineId, tag, false, false, runtime, null, null,
            1, 1.0, Array.Empty<string>(), 0, MemoryTimestepMode.None,
            $"未知超分引擎 {engineId}/{tag}：拒绝按前缀猜测权重");
    }

    public static bool TryCreateInterpolator(
        string model,
        MemoryVideoModelOptions? options,
        out IMemoryFrameInterpolator? interpolator,
        out string error)
    {
        var opt = options ?? MemoryVideoModelOptions.Default;
        MemoryModelProbe probe = DescribeInterp(model, opt);
        if (!probe.Available)
        {
            interpolator = null;
            error = probe.Detail;
            return false;
        }

        if (!TryResolveVulkanMode(probe, opt, out MemoryVideoModelOptions effective, out error))
        {
            interpolator = null;
            return false;
        }

        try
        {
            interpolator = new RifeMemoryInterpolator(probe, effective);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            interpolator = null;
            error = $"{probe.Engine}/{probe.Model} 内存补帧适配初始化失败: {ex.GetType().Name}: {FirstLine(ex.Message)}";
            return false;
        }
    }

    /// <summary>
    /// 按模型实测能力折算真正的 Vulkan 用法：
    /// · 模型本身不支持 Vulkan（实机 VK_ERROR_DEVICE_LOST 等）且 RequireVulkan=true → 直接失败并给原因；
    /// · 不支持但没强制 → 降级 CPU 并记录原因；其余情况沿用调用方选项。
    /// </summary>
    private static bool TryResolveVulkanMode(
        MemoryModelProbe probe,
        MemoryVideoModelOptions opt,
        out MemoryVideoModelOptions effective,
        out string error)
    {
        effective = opt;
        error = "";
        if (!opt.UseVulkan || probe.VulkanCapable)
        {
            return true;
        }

        string reason = $"{probe.Engine}/{probe.Model} 已实测不支持 Vulkan（{FirstLine(probe.Detail)}）";
        if (opt.RequireVulkan)
        {
            error = reason + "；RequireVulkan=true 时拒绝静默降级到 CPU";
            return false;
        }

        opt.Log?.Invoke("[内存模型] " + reason + "；已按 CPU 建网");
        effective = new MemoryVideoModelOptions
        {
            EnginesRoot = opt.EnginesRoot,
            Threads = opt.Threads,
            UseVulkan = false,
            GpuId = -1,
            RequireVulkan = false,
            TileSize = opt.TileSize,
            TileOverlap = opt.TileOverlap,
            Log = opt.Log,
            CancellationToken = opt.CancellationToken
        };
        return true;
    }

    public static bool TryCreateUpscaler(
        string engine,
        string model,
        int targetScale,
        MemoryVideoModelOptions? options,
        out IMemoryUpscaler? upscaler,
        out string error)
    {
        var opt = options ?? MemoryVideoModelOptions.Default;
        MemoryModelProbe probe = DescribeUpscale(engine, model, targetScale, opt);
        if (!probe.Available)
        {
            upscaler = null;
            error = probe.Detail;
            return false;
        }

        if (!TryResolveVulkanMode(probe, opt, out MemoryVideoModelOptions effective, out error))
        {
            upscaler = null;
            return false;
        }

        try
        {
            if (string.Equals(probe.Engine, "realcugan", StringComparison.OrdinalIgnoreCase))
            {
                upscaler = new RealCuganMemoryUpscaler(probe, effective);
            }
            else
            {
                upscaler = new RealEsrganMemoryUpscaler(probe, effective);
            }
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            upscaler = null;
            error = $"{probe.Engine}/{probe.Model} 内存超分适配初始化失败: {ex.GetType().Name}: {FirstLine(ex.Message)}";
            return false;
        }
    }

    internal static string? FindEnginesRoot(MemoryVideoModelOptions options) => options.EnginesRoot;

    private static MemoryModelProbe DescribeRealCugan(string tag, int requestedScale, MemoryNcnnRuntimeInfo runtime, string? enginesRoot)
    {
        if (!RealCugan.IsSupportedTag(tag))
        {
            return BuildProbe(MemoryVideoModelKind.Upscale, RealCugan.EngineName, tag, false, false, runtime, null, null,
                2, 1.0, Array.Empty<string>(), 0, MemoryTimestepMode.None,
                $"Real-CUGAN 只支持界面登记的 {string.Join(" / ", RealCugan.Tags.Select(static t => t.Tag))}，{tag} 拒绝按前缀猜权重");
        }

        EngineScalePolicy.Decision decision = EngineScalePolicy.Decide(RealCugan.EngineName, tag, requestedScale);
        int native = decision.EngineScale;
        int noise = RealCugan.Noise(tag);
        string stem = noise switch
        {
            -1 => $"up{native}x-conservative",
            0 => $"up{native}x-no-denoise",
            1 => $"up{native}x-denoise1x",
            2 => $"up{native}x-denoise2x",
            3 => $"up{native}x-denoise3x",
            _ => $"up{native}x-denoise{noise}x"
        };

        string? dir = enginesRoot == null ? null : Path.Combine(enginesRoot, "realcugan", RealCugan.ModelDir(tag));
        return BuildWeightProbe(MemoryVideoModelKind.Upscale, RealCugan.EngineName, tag, runtime, dir,
            stem + ".param", stem + ".bin", native, decision.ShrinkRatio, Array.Empty<string>(), MemoryTimestepMode.None,
            $"Real-CUGAN 原生 {native}x（目标 {requestedScale}x，缩回比例 {decision.ShrinkRatio:0.###}）；降噪档 {noise}");
    }

    private static MemoryModelProbe DescribeRealEsrgan(string tag, int requestedScale, MemoryNcnnRuntimeInfo runtime, string? enginesRoot)
    {
        if (!NcnnEsrganModels.Contains(tag))
        {
            return BuildProbe(MemoryVideoModelKind.Upscale, "realesrgan", tag, false, false, runtime, null, null,
                4, 1.0, Array.Empty<string>(), 0, MemoryTimestepMode.None,
                $"Real-ESRGAN 未知 Tag {tag}：拒绝按前缀猜权重");
        }

        EngineScalePolicy.Decision decision = EngineScalePolicy.Decide("realesrgan", tag, requestedScale);
        int native = decision.EngineScale;
        string stem;
        if (string.Equals(tag, "realesr-animevideov3", StringComparison.OrdinalIgnoreCase))
        {
            int fileScale = native is >= 2 and <= 4 ? native : 2;
            native = fileScale;
            stem = $"realesr-animevideov3-x{fileScale}";
        }
        else
        {
            native = 4;
            stem = tag;
        }

        string? dir = enginesRoot == null ? null : Path.Combine(enginesRoot, "realesrgan", "models");
        return BuildWeightProbe(MemoryVideoModelKind.Upscale, "realesrgan", tag, runtime, dir,
            stem + ".param", stem + ".bin", native, requestedScale > 0 ? (double)requestedScale / native : 1.0,
            Array.Empty<string>(), MemoryTimestepMode.None,
            $"Real-ESRGAN 原生 {native}x，目标 {requestedScale}x；权重 {stem}");
    }

    private static MemoryModelProbe BuildWeightProbe(
        MemoryVideoModelKind kind,
        string engine,
        string model,
        MemoryNcnnRuntimeInfo runtime,
        string? directory,
        string paramName,
        string binName,
        int nativeScale,
        double shrinkRatio,
        string[] requiredLayers,
        MemoryTimestepMode timestep,
        string detail)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return BuildProbe(kind, engine, model, false, false, runtime, null, null, nativeScale, shrinkRatio,
                requiredLayers, 0, timestep, "未找到随包 engines 目录；请设置 ALH_ENGINES_ROOT 或从仓库根目录启动");
        }

        string paramPath = Path.Combine(directory!, paramName);
        string binPath = Path.Combine(directory!, binName);
        bool paramOk = File.Exists(paramPath);
        bool binOk = File.Exists(binPath);
        long bytes = 0;
        if (binOk)
        {
            try { bytes = new FileInfo(binPath).Length; } catch { bytes = 0; }
        }

        bool weights = paramOk && binOk && bytes > 0;
        string fullDetail = detail;
        if (!paramOk || !binOk)
        {
            fullDetail = $"{detail}；权重缺失: {(paramOk ? "" : paramPath + " ")}{(binOk ? "" : binPath)}";
        }

        return BuildProbe(kind, engine, model, weights, true, runtime,
            paramOk ? paramPath : null, binOk ? binPath : null, nativeScale, shrinkRatio,
            requiredLayers, bytes, timestep, fullDetail);
    }

    private static MemoryModelProbe BuildProbe(
        MemoryVideoModelKind kind,
        string engine,
        string model,
        bool weightsPresent,
        bool supported,
        MemoryNcnnRuntimeInfo runtime,
        string? paramPath,
        string? binPath,
        int nativeScale,
        double shrinkRatio,
        string[] requiredLayers,
        long weightBytes,
        MemoryTimestepMode timestep,
        string detail)
    {
        string finalDetail = detail;
        if (supported && !runtime.Available)
        {
            finalDetail = $"{detail}；ncnn 运行库不可用: {runtime.Detail}";
        }
        return new MemoryModelProbe(
            kind,
            engine,
            model,
            weightsPresent,
            supported,
            runtime.Available,
            paramPath,
            binPath,
            nativeScale,
            shrinkRatio,
            requiredLayers.ToArray(),
            weightBytes,
            timestep,
            finalDetail);
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        int idx = text.IndexOfAny(new[] { '\r', '\n' });
        return idx >= 0 ? text.Substring(0, idx) : text;
    }
}

internal enum MemoryVideoModelKind
{
    FrameInterp,
    Upscale
}

internal enum MemoryTimestepMode
{
    None,
    Scalar,
}

/// <summary>单个模型的逐项能力。Available = 权重在 + 架构已实现 + ncnn 运行库可用。</summary>
internal sealed record MemoryModelProbe(
    MemoryVideoModelKind Kind,
    string Engine,
    string Model,
    bool WeightsPresent,
    bool Supported,
    bool RuntimeAvailable,
    string? ParamPath,
    string? BinPath,
    int NativeScale,
    double ShrinkRatio,
    IReadOnlyList<string> RequiredCustomLayers,
    long WeightBytes,
    MemoryTimestepMode TimestepMode,
    string Detail,
    bool VulkanCapable = true)
{
    public bool Available => WeightsPresent && Supported && RuntimeAvailable;

    public string StatusText => Available
        ? $"可用（{Engine}/{Model}，原生 {NativeScale}x，{WeightBytes / 1024 / 1024.0:0.0} MB）"
        : $"不可用（{Engine}/{Model}）：{Detail}";
}

internal sealed record MemoryNcnnRuntimeInfo(
    bool Available,
    string? Path,
    string Version,
    string Detail,
    IReadOnlyList<string> SearchedPaths,
    bool VulkanSupported = false)
{
    /// <summary>运行库可用且本机真能建立 Vulkan 计算链（导出齐全 + 探测到可用 GPU）。</summary>
    public bool CanUseVulkan => Available && VulkanSupported;

    public static MemoryNcnnRuntimeInfo Unavailable(string detail, IReadOnlyList<string> searched)
        => new(false, null, "", detail, searched);
}

/// <summary>内存适配层选项。所有路径都可显式注入，便于离线实测与发布布局调整。</summary>
internal sealed class MemoryVideoModelOptions
{

    public string? EnginesRoot { get; init; }

    public int Threads { get; init; }

    public bool UseVulkan { get; init; }

    /// <summary>
    /// Vulkan 设备索引。<c>UseVulkan == true</c> 且 <c>GpuId &gt;= 0</c> 时绑定到该 Vulkan 设备；
    /// <c>UseVulkan == true</c> 且 <c>GpuId &lt; 0</c> 时用默认设备 0；<c>UseVulkan == false</c> 时跑 CPU。
    /// </summary>
    public int GpuId { get; init; } = -1;

    /// <summary>
    /// 期望绑定的目标显卡名（来自外部设备列表），供 ncnn.dll 绑定前逐一核对，
    /// 防止双卡或 D3D12 转译层导致编号错位落到核显或错误设备。
    /// </summary>
    public string? ExpectedGpuName { get; init; }

    /// <summary>
    /// 默认 false。为 true 且 <c>UseVulkan == true</c> 时，本机 Vulkan 不可用（缺导出 / 无可用 GPU /
    /// 设备绑定或建模失败）必须抛明确异常，使 <c>TryCreate*</c> 返回 false 并给出原因，绝不静默降级到 CPU；
    /// 为 false 时优先 Vulkan，失败可安全降级 CPU 并通过 <see cref="Log"/> 记录原因。
    /// </summary>
    public bool RequireVulkan { get; init; }

    /// <summary>分块输入边长（像素）。0=按分辨率自动；超分走分块，补帧不分块。</summary>
    public int TileSize { get; init; }

    /// <summary>分块重叠（输入像素）。0=按块大小自动。</summary>
    public int TileOverlap { get; init; }

    /// <summary>Vulkan 超分时的同网络并行分块线程数（1..4，默认 1；CPU 模式固定为 1）。</summary>
    public int ParallelTiles { get; init; } = 1;

    public Action<string>? Log { get; init; }

    public CancellationToken CancellationToken { get; init; }

    public static MemoryVideoModelOptions Default { get; } = new();
}

/// <summary>全内存补帧接口：输入两帧 RGB24，输出一帧 RGB24。</summary>
internal interface IMemoryFrameInterpolator : IDisposable
{
    string Engine { get; }

    string Model { get; }

    MemoryTimestepMode TimestepMode { get; }

    /// <summary>本次推理是否真正跑在 Vulkan GPU 上（DirectML 也返回 false）。</summary>
    bool UsesVulkan { get; }

    /// <summary>启用 Vulkan 时为实际使用的 GPU 索引（&gt;= 0），CPU 时为 -1。</summary>
    int VulkanDeviceIndex { get; }

    /// <summary>后端可读名，例如 <c>Vulkan GPU #0</c> 或 <c>CPU</c>。</summary>
    string BackendName { get; }

    void Interpolate(byte[] rgb0, byte[] rgb1, int width, int height, float time, byte[] rgbOut);
}

/// <summary>全内存超分接口：输入 RGB24，输出目标倍率 RGB24。</summary>
internal interface IMemoryUpscaler : IDisposable
{
    string Engine { get; }

    string Model { get; }

    int NativeScale { get; }

    int TargetScale { get; }

    /// <summary>本次推理是否真正跑在 Vulkan GPU 上（DirectML 也返回 false）。</summary>
    bool UsesVulkan { get; }

    /// <summary>启用 Vulkan 时为实际使用的 GPU 索引（&gt;= 0），CPU 时为 -1。</summary>
    int VulkanDeviceIndex { get; }

    /// <summary>后端可读名，例如 <c>Vulkan GPU #0</c> 或 <c>CPU</c>。</summary>
    string BackendName { get; }

    void Upscale(byte[] rgbIn, int width, int height, byte[] rgbOut);
}
