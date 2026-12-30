using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AlhPro.Core;

/// <summary>估算同一时刻在主存内的图像和模型输入输出。显存、驱动暂存和解码器另留余量。</summary>
public static class MemoryVideoLimits
{
    public static long EstimateBytes(int width, int height, bool interpolate, int scale, int nativeScale, int tile)
    {
        if (width < 2 || height < 2 || scale is < 1 or > 4 || nativeScale is < 1 or > 4 || tile < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "画面、模型倍率或分块尺寸无效");
        checked
        {
            // 左右帧、可选的补帧结果及放大后的整帧。时间表只存索引和时间戳。
            long bytes = (long)width * height * 3 * ((interpolate ? 3 : 2) + (scale > 1 ? scale * scale : 0));
            if (interpolate)
            {
                // RIFE 按 64 对齐。托管张量 RGB + 时间平面 + RGB 结果共 7 通道，
                // 原生输入的两帧 RGB、时间平面及输出共 10 通道。
                long padded = ((width + 63L) / 64 * 64) * ((height + 63L) / 64 * 64);
                bytes += padded * (7 + 10) * sizeof(float);
            }
            if (scale > 1)
            {
                // 模型的实际输出可能比目标大。为边缘填充保留空间，计入原生和托管两份张量。
                long area = (Math.Min(width, tile) + 64L) * (Math.Min(height, tile) + 64L);
                bytes += area * (2 * 3 * sizeof(float) * (1 + nativeScale * nativeScale) + 3 * nativeScale * nativeScale);
            }
            return bytes;
        }
    }

    public static long BudgetBytes(long runtimeLimit, double availableGiB)
    {
        long cap = Math.Min(1L << 30, Math.Max(0, runtimeLimit) / 6);
        return double.IsFinite(availableGiB) && availableGiB >= 0
            ? (long)Math.Min(cap, availableGiB * (1L << 29))
            : cap;
    }

    public static bool IsStorageFailure(string error)
        => error.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Disk full", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Disk quota exceeded", StringComparison.OrdinalIgnoreCase)
        || error.Contains("File too large", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按显存与模型权重特征计算内存超分的 L2-Cache 友好分块边长、重叠像素与同网络并行分块线程数。
    /// 兼容旧签名（无具体显卡名时，preferHighConcurrency=true 等价于现代大 L2 NVIDIA 策略）。
    /// 实际调用请优先使用带 <c>gpuDeviceName</c> 与 <c>freeVramGbMeasured</c> 的重载。
    /// </summary>
    public static (int TileSize, int TileOverlap, int ParallelTiles) ResolveTilePlan(
        int width, int height, string engine, string model, int nativeScale, int baseVideoTile, double effectiveVramGb,
        bool preferHighConcurrency = true)
    {
        bool isLightVideoModel =
            string.Equals((model ?? "").Trim(), "realesr-animevideov3", StringComparison.OrdinalIgnoreCase)
            && nativeScale is >= 1 and <= 3;

        if (isLightVideoModel)
        {
            if (effectiveVramGb >= 5.5) return (256, 10, preferHighConcurrency ? 4 : 2);
            if (effectiveVramGb >= 3.5) return (256, 10, 2);
            return (Math.Clamp(baseVideoTile, 192, 256), 10, 1);
        }

        if (effectiveVramGb >= 5.5) return (256, 12, 2);
        return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
    }

    /// <summary>
    /// 按目标显卡架构、模型物理权重分级与实测空闲显存综合决策内存超分的分块边长、重叠像素与并行分块线程数：
    /// · 模型按真实权重与显存胃口细分为三档：
    ///   1) 轻模型（realesr-animevideov3 1x..3x，~1.2MB）；
    ///   2) 中量级模型（x4plus-anime 8.5MB / general-x4v3 4.6MB / Real-CUGAN 2.5MB / animevideov3 4x）；
    ///   3) 超重巨无霸模型（仅 31.9MB 满血 realesrgan-x4plus，实测 2T 净占 4.34GB 极易把 8GB 卡打到换页）；
    /// · RTX 40/50 系（大 L2）：轻模型 4T，中量级模型 5GB+ 保持 2T（实测 4060 8GB 快 12.4%），超重 x4plus 仅 7.5GB+ 开 2T；
    /// · RTX 30 系（Ampere）：大显存（7.5GB+，如 3060 12G/3080/3090）轻模型放开 4T、超重开 2T，中量级 5.5GB+ 开 2T；
    /// · RTX 20/16/10 系（如 RTX 2060 SUPER，4MB L2）：统一 1T 单流，轻模型大块 384/320、中重模型 256×1T；
    /// · AMD/Intel 独显或未识别卡：轻模型 2T，中量级 6GB+ 开 2T，超重 x4plus 仅 8.5GB+ 开 2T；
    /// · 当拿得到实测空闲显存时取 min(有效显存墙, 实测空闲显存)，后台占显存时自动收紧并发与分块。
    /// </summary>
    public static (int TileSize, int TileOverlap, int ParallelTiles) ResolveTilePlan(
        int width, int height, string engine, string model, int nativeScale, int baseVideoTile, double effectiveVramGb,
        string? gpuDeviceName, double? freeVramGbMeasured = null)
    {
        double budgetVramGb = effectiveVramGb;
        if (freeVramGbMeasured.HasValue && double.IsFinite(freeVramGbMeasured.Value) && freeVramGbMeasured.Value >= 0)
            budgetVramGb = Math.Min(budgetVramGb, freeVramGbMeasured.Value);

        string trimmedModel = (model ?? "").Trim();
        bool isLightVideoModel =
            string.Equals(trimmedModel, "realesr-animevideov3", StringComparison.OrdinalIgnoreCase)
            && nativeScale is >= 1 and <= 3;
        // 31.9MB 满血 23-RRDB realesrgan-x4plus 独一档（注意不含 8.5MB 的 realesrgan-x4plus-anime）
        bool isUltraHeavyModel =
            string.Equals(trimmedModel, "realesrgan-x4plus", StringComparison.OrdinalIgnoreCase);

        if (GpuName.IsLargeL2Nvidia(gpuDeviceName))
        {
            if (isLightVideoModel)
                return ResolveTilePlan(width, height, engine, trimmedModel, nativeScale, baseVideoTile, budgetVramGb, preferHighConcurrency: true);
            if (isUltraHeavyModel)
            {
                // 实测 RTX 4060 8GB：x4plus 256×2T 净占 4.34GB（+NVENC/系统≈6.5GB）易换页暴跌 16 倍；
                // 仅当可用预算 >= 7.5GB（12GB/16GB/24GB 卡）才开 2T，8GB 级稳走 256×1T。
                if (budgetVramGb >= 7.5) return (256, 12, 2);
                if (budgetVramGb >= 3.0) return (256, 12, 1);
                return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
            }
            // 中量级模型（x4plus-anime / general-x4v3 / Real-CUGAN 等）：4060 8GB 实测 256×2T 快 12.4% 且不 OOM
            if (budgetVramGb >= 5.0) return (256, 12, 2);
            if (budgetVramGb >= 3.0) return (256, 12, 1);
            return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
        }

        if (GpuName.IsLegacyNvidia(gpuDeviceName))
        {
            if (isLightVideoModel)
            {
                if (budgetVramGb >= 4.5) return (384, 10, 1);
                if (budgetVramGb >= 3.0) return (320, 10, 1);
                return (Math.Clamp(baseVideoTile, 192, 256), 10, 1);
            }

            // 中/重模型实测 256×1T 比 320×1T 更快且少占 ~1.4GB 显存，最适合 6~8GB 老架构卡（如 RTX 2060 SUPER）
            if (budgetVramGb >= 3.0) return (256, 12, 1);
            return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
        }

        if (GpuName.IsAmpereNvidia(gpuDeviceName))
        {
            if (isLightVideoModel)
            {
                if (budgetVramGb >= 7.5) return (256, 10, 4);
                if (budgetVramGb >= 5.5) return (320, 10, 2);
                if (budgetVramGb >= 3.5) return (256, 10, 2);
                return (Math.Clamp(baseVideoTile, 192, 256), 10, 1);
            }
            if (isUltraHeavyModel)
            {
                if (budgetVramGb >= 7.5) return (256, 12, 2);
                if (budgetVramGb >= 3.0) return (256, 12, 1);
                return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
            }
            if (budgetVramGb >= 5.5) return (256, 12, 2);
            if (budgetVramGb >= 3.0) return (256, 12, 1);
            return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
        }

        // 明确识别为核显（Intel UHD/Iris / AMD 680M/780M/Vega 核显）：共享内存带宽有限且易触发 TDR，统一保守 1T 小块
        if (!string.IsNullOrWhiteSpace(gpuDeviceName) && GpuName.IsIntegrated(gpuDeviceName))
        {
            int igpuTile = Math.Clamp(baseVideoTile, 192, 256);
            return isLightVideoModel ? (igpuTile, 10, 1) : (igpuTile, 12, 1);
        }

        // AMD / Intel 独显或未识别名称：轻模型最多 2T，中/重模型在大显存下才开 2T，8GB 级稳走 1T
        if (isLightVideoModel)
        {
            if (budgetVramGb >= 5.5) return (320, 10, 2);
            if (budgetVramGb >= 3.5) return (256, 10, 2);
            return (Math.Clamp(baseVideoTile, 192, 256), 10, 1);
        }
        if (isUltraHeavyModel)
        {
            if (budgetVramGb >= 8.5) return (256, 12, 2);
            if (budgetVramGb >= 3.0) return (256, 12, 1);
            return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
        }
        if (budgetVramGb >= 6.0) return (256, 12, 2);
        if (budgetVramGb >= 3.0) return (256, 12, 1);
        return (Math.Clamp(baseVideoTile, 192, 256), 12, 1);
    }

    /// <summary>
    /// 决定单次内存视频任务结束后是否应销毁 ncnn 全局 Vulkan 实例归还显存池（按需回收，兼顾显存安全与批处理热复用）：
    /// · 任务失败/取消/回退：立即回收，防止紧随其后的常规 2026 引擎或 ONNX 被滞留显存池顶爆；
    /// · 跑过超重模型（realesrgan-x4plus）或 4x 非轻模型：这类模型实测滞留 2.5~3.8GB 显存池，任务完立即归还；
    /// · 任务结束后剩余空闲显存已不足 3.5GB：立即回收防止下一次任务换页；
    /// · 其余情况（如轻模型正常完成且空闲显存充裕）：保留热实例，避免批量短片反复销毁/重建 Vulkan 设备的耗时与老驱动风险。
    /// </summary>
    public static bool ShouldRecycleVulkanPool(
        string? engine, string? model, int nativeScale, bool taskSucceeded, double? freeVramGbAfterTask)
    {
        if (!taskSucceeded) return true;
        string trimmed = (model ?? "").Trim();
        bool isLight = string.Equals(trimmed, "realesr-animevideov3", StringComparison.OrdinalIgnoreCase)
            && nativeScale is >= 1 and <= 3;
        if (string.Equals(trimmed, "realesrgan-x4plus", StringComparison.OrdinalIgnoreCase)) return true;
        if (!isLight && nativeScale >= 4) return true;
        if (freeVramGbAfterTask.HasValue && double.IsFinite(freeVramGbAfterTask.Value) && freeVramGbAfterTask.Value < 3.5)
            return true;
        return false;
    }

    public readonly record struct NcnnDeviceResolution(
        int DeviceIndex, string DeviceName, bool Remapped, bool Rejected, string Reason);

    /// <summary>
    /// 核对并映射 ncnn.dll 内部真实 Vulkan 设备索引，防止双卡机（如核显 + 2060S）或含 D3D12 转译层时，
    /// 外部引擎（waifu2x 2025）枚举出的序号在 ncnn.dll（20240820）里错位落到核显或转译层。
    /// </summary>
    public static NcnnDeviceResolution ResolveNcnnDeviceIndex(
        int requestedGpuId, string? expectedGpuName, IReadOnlyList<GpuDeviceEntry>? ncnnDevices)
    {
        int req = requestedGpuId >= 0 ? requestedGpuId : 0;
        if (ncnnDevices == null || ncnnDevices.Count == 0)
            return new NcnnDeviceResolution(req, "", false, false, "");

        var native = new List<GpuDeviceEntry>(ncnnDevices.Count);
        foreach (var d in ncnnDevices)
        {
            if (GpuName.IsD3D12Translation(d.Name)) continue;
            native.Add(d);
        }
        if (native.Count == 0)
            return new NcnnDeviceResolution(-1, "", false, true,
                "ncnn.dll 仅枚举到 D3D12 转译层设备，无原生 Vulkan 显卡可用");

        string cleanedExpected = GpuSelectionRules.CleanDeviceName(expectedGpuName) ?? "";
        if (cleanedExpected.Length > 0 && !GpuName.IsD3D12Translation(cleanedExpected))
        {
            var matches = new List<GpuDeviceEntry>();
            foreach (var d in native)
            {
                if (GpuSelectionRules.NameMatches(d.Name, cleanedExpected))
                    matches.Add(d);
            }
            if (matches.Count == 1)
            {
                var m = matches[0];
                string n = GpuSelectionRules.CleanDeviceName(m.Name) ?? "";
                bool remapped = m.Id != req;
                return new NcnnDeviceResolution(m.Id, n, remapped, false,
                    remapped ? $"按显卡名「{cleanedExpected}」从 #{req} 重定位到 ncnn.dll #{m.Id} ({n})" : "");
            }
            if (matches.Count > 1)
            {
                foreach (var m in matches)
                {
                    if (m.Id == req)
                        return new NcnnDeviceResolution(m.Id, GpuSelectionRules.CleanDeviceName(m.Name) ?? "", false, false, "");
                }
                var first = matches[0];
                string n = GpuSelectionRules.CleanDeviceName(first.Name) ?? "";
                return new NcnnDeviceResolution(first.Id, n, first.Id != req, false,
                    $"按同名显卡「{cleanedExpected}」重定位到 ncnn.dll #{first.Id} ({n})");
            }
            // 期望的是明确独显，但 ncnn.dll 表里压根没有这张卡：
            // 绝不静默拿核显跑视频超分；若表里另有原生独显则也拒绝静默换卡，交回常规 2026 引擎处理。
            if (!GpuName.IsIntegrated(cleanedExpected))
            {
                return new NcnnDeviceResolution(-1, "", false, true,
                    $"ncnn.dll 未枚举到所选独显「{cleanedExpected}」（仅见 {string.Join(" / ", native.ConvertAll(x => $"#{x.Id} {x.Name}"))}），拒绝静默改用其他设备");
            }
        }

        // 未指定期望名（或期望本身是核显）：先看 req 是否命中原生设备且非转译层
        foreach (var d in native)
        {
            if (d.Id != req) continue;
            string n = GpuSelectionRules.CleanDeviceName(d.Name) ?? "";
            // 若未指定期望名却正好撞号到核显，而同表另有原生独显，则切到最佳独显
            if (cleanedExpected.Length == 0 && GpuName.IsIntegrated(n))
            {
                var best = BestNativeDiscrete(native);
                if (best.HasValue)
                {
                    string bn = GpuSelectionRules.CleanDeviceName(best.Value.Name) ?? "";
                    return new NcnnDeviceResolution(best.Value.Id, bn, true, false,
                        $"#{req} ({n}) 为核显，自动改用独显 #{best.Value.Id} ({bn})");
                }
            }
            return new NcnnDeviceResolution(d.Id, n, false, false, "");
        }

        // req 越界或正好落在被剔除的 D3D12 转译层上：选最佳原生独显，其次首个原生设备
        var fallback = BestNativeDiscrete(native) ?? native[0];
        string fn = GpuSelectionRules.CleanDeviceName(fallback.Name) ?? "";
        return new NcnnDeviceResolution(fallback.Id, fn, true, false,
            $"请求的 #{req} 不在 ncnn.dll 原生设备表中（越界或为 D3D12 转译层），改用 #{fallback.Id} ({fn})");
    }

    private static GpuDeviceEntry? BestNativeDiscrete(List<GpuDeviceEntry> native)
    {
        GpuDeviceEntry? best = null;
        int bestScore = 0;
        foreach (var d in native)
        {
            if (GpuName.IsIntegrated(d.Name)) continue;
            int s = GpuName.Score(d.Name);
            if (s > bestScore) { bestScore = s; best = d; }
        }
        return best;
    }

    /// <summary>
    /// 内存超分单次推理失败后的分块降档步进（纯逻辑，严格单调收敛，杜绝小图/探针帧整帧失败死循环）。
    /// 返回下一轮应尝试的分块边长；若已无法切得比当前执行边长更小，则返回 0（调用方必须停止重试并抛出）。
    /// </summary>
    public static int NextFallbackTile(int currentTile, int width, int height, int minTile = 128)
    {
        int floor = Math.Max(32, minTile);
        int span = Math.Max(width, height);
        if (currentTile <= 0)
        {
            // 上一轮跑的是整帧：只有目标分块严格小于当前整帧长边，下一轮 ResolveTile 才不会再次退回整帧(0)。
            if (span <= floor) return 0;
            int next = Math.Min(512, span / 2);
            if (next < floor) next = floor;
            return next < span ? next : 0;
        }
        if (currentTile <= floor) return 0;
        int halved = Math.Max(floor, currentTile / 2);
        return halved < currentTile ? halved : 0;
    }

    /// <summary>
    /// 从并发流水线的多个异常中挑选真实根因，防止某阶段报错触发取消后被前面任务的 OperationCanceledException 吞掉。
    /// </summary>
    public static Exception? PickPipelineException(IEnumerable<Exception> errors, bool outerCanceled)
    {
        var flat = new List<Exception>();
        void Collect(Exception? ex)
        {
            if (ex == null) return;
            if (ex is AggregateException agg)
            {
                foreach (var inner in agg.Flatten().InnerExceptions)
                    Collect(inner);
                return;
            }
            flat.Add(ex);
        }
        foreach (var e in errors) Collect(e);
        if (flat.Count == 0) return null;

        if (outerCanceled)
        {
            foreach (var e in flat)
                if (e is OperationCanceledException) return e;
            return flat[0];
        }

        foreach (var e in flat)
            if (e.GetType().Name == "MemoryVideoOutputException") return e;
        foreach (var e in flat)
            if (e is UnauthorizedAccessException or OutOfMemoryException || e.GetType().Name == "DedupTooStrongException")
                return e;
        foreach (var e in flat)
            if (e is not OperationCanceledException) return e;
        return flat[0];
    }

    /// <summary>
    /// 兼容旧签名的分块边长与重叠像素查询，委托给 <see cref="ResolveTilePlan"/>。
    /// </summary>
    public static (int TileSize, int TileOverlap) ResolveTileAndOverlap(
        int width, int height, string engine, string model, int nativeScale, int baseVideoTile, double effectiveVramGb)
    {
        var plan = ResolveTilePlan(width, height, engine, model, nativeScale, baseVideoTile, effectiveVramGb);
        return (plan.TileSize, plan.TileOverlap);
    }

    /// <summary>随包 RIFE 2026 在目录模式按 i*N/n 取样。请求 N*m 才能保持所有原帧的相位。
    /// 末段时间轴仍只接收 (N-1)*m+1 帧，指定帧率的独立目标不改写。</summary>
    public static int RifeEngineCount(string executable, int sources, int multiplier, int requested)
    {
        if (sources < 2 || multiplier < 2 || requested != VideoPipeline.InterpOutputFrameCount(sources, multiplier)
            || !string.Equals(Path.GetFileNameWithoutExtension(executable), "rife-ncnn-vulkan-2026", StringComparison.OrdinalIgnoreCase))
            return requested;
        return checked(sources * multiplier);
    }

    /// <summary>按实际落盘的 N*m 帧收敛滚动微窗，每个窗口至少容纳两个源帧。</summary>
    public static int PlanMicroWindowSourceFrames(int multiplier, int maxOutputFrames = 96)
    {
        int m = Math.Max(1, multiplier);
        int cap = Math.Max(2, maxOutputFrames);
        return Math.Max(2, cap / m);
    }

    /// <summary>微窗无压缩 PNG 并行写盘最大并发度（封顶 4，控制 ArrayPool 暂存峰值）。</summary>
    public static int MicroWindowWriteConcurrency(int processorCount) => Math.Clamp(processorCount, 1, 4);

    private static long NextPowerOfTwo(long value)
    {
        if (value <= 16) return 16;
        ulong v = (ulong)value;
        if (v > (1UL << 62)) throw new OverflowException("缓冲区大小超过可估算上限");
        return checked((long)System.Numerics.BitOperations.RoundUpToPowerOf2(v));
    }

    /// <summary>
    /// 估算 RIFE 滚动微窗的主存峰值（字节）：
    /// 1) 真实并发存活源帧（winFrames + decodedCh(3) + encodeCh(3) + discard(1) + middleBuf(1) = sourceFrames + 8）；
    /// 2) 写盘并发与读回经 ArrayPool&lt;byte&gt;.Shared.Rent 按 2 的幂实际分配的 raw/zlib/readBuf 桶；
    /// 3) 当 outputScale &gt; 1 时额外计入放大输出帧缓冲池（outPool(6) + encodeCh(3) = 9 份输出帧）。
    /// </summary>
    public static long EstimateMicroWindowBytes(
        int width, int height, int multiplier, int sourceFrames, int writeConcurrency, int outputScale = 1)
    {
        if (width < 2 || height < 2 || sourceFrames < 1 || writeConcurrency < 1 || outputScale is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(width), "画面尺寸、源帧数、写盘并发度或输出倍率无效");
        _ = Math.Max(1, multiplier);
        checked
        {
            long frameBytes = (long)width * height * 3;
            long rawLen = ((long)width * 3 + 1) * height;
            const int maxBlock = 65535;
            long blockCount = (rawLen + maxBlock - 1) / maxBlock;
            long zlibLen = 2 + rawLen + blockCount * 5 + 4;

            long sourceBytes = frameBytes * (sourceFrames + 8);
            long writeScratchPerWorker = NextPowerOfTwo(rawLen) + NextPowerOfTwo(zlibLen);
            long writeScratchBytes = writeScratchPerWorker * writeConcurrency;
            long readBufBytes = NextPowerOfTwo(frameBytes);
            long outPoolAndChBytes = outputScale > 1 ? 9L * frameBytes * outputScale * outputScale : 0L;
            return sourceBytes + writeScratchBytes + readBufBytes + outPoolAndChBytes;
        }
    }

    /// <summary>
    /// 结合分辨率、输出倍率与主存预算计算微窗每批源帧数：优先满足 <see cref="EstimateMicroWindowBytes"/> &lt;= budgetBytes，
    /// 最低保留 2 个源帧（若连 2 源帧都超预算，调用方应拒走微窗并回退常规路线）。
    /// </summary>
    public static int PlanMicroWindowSourceFrames(
        int multiplier, int width, int height, long budgetBytes, int maxOutputFrames = 96, int outputScale = 1)
    {
        if (width < 2 || height < 2 || outputScale is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(width), "画面尺寸或输出倍率无效");
        int baseCap = PlanMicroWindowSourceFrames(multiplier, maxOutputFrames);
        const int writeConcurrency = 4;
        checked
        {
            long frameBytes = (long)width * height * 3;
            long fixedBytes = EstimateMicroWindowBytes(width, height, multiplier, sourceFrames: 1, writeConcurrency, outputScale) - frameBytes;
            if (budgetBytes <= fixedBytes) return 2;
            long byBudget = (budgetBytes - fixedBytes) / frameBytes;
            int cap = (int)Math.Clamp(byBudget, 2L, baseCap);
            while (cap > 2 && EstimateMicroWindowBytes(width, height, multiplier, cap, writeConcurrency, outputScale) > budgetBytes)
                cap--;
            return cap;
        }
    }

    /// <summary>估算微窗单批无压缩 PNG 输入与输出（in + out）临时盘占用与保守余量（字节）。</summary>
    public static long EstimateMicroWindowDiskBytes(int width, int height, int multiplier, int sourceFrames)
    {
        if (width < 2 || height < 2 || sourceFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "画面尺寸或源帧数无效");
        int m = Math.Max(1, multiplier);
        checked
        {
            long rawLen = ((long)width * 3 + 1) * height;
            const int maxBlock = 65535;
            long blockCount = (rawLen + maxBlock - 1) / maxBlock;
            // PNG 固定开销：签名(8) + IHDR块(25) + IDAT头尾(12) + IEND块(12) = 57 字节
            long pngBytesPerFrame = 57L + 2L + rawLen + blockCount * 5L + 4L;
            long outFrames = sourceFrames == 1 ? 1L : (long)sourceFrames * m;
            long dataBytes = pngBytesPerFrame * (sourceFrames + outFrames);
            long margin = Math.Max(128L << 20, dataBytes / 5);
            return dataBytes + margin;
        }
    }

    /// <summary>按临时盘剩余空间收缩微窗源帧数；若连 2 源帧都放不下则返回 0（调用方应回退常规路线）。</summary>
    public static int ClampMicroWindowByDiskFree(
        int currentWinMax, int width, int height, int multiplier, long freeDiskBytes)
    {
        if (freeDiskBytes <= 0 || currentWinMax < 2) return 0;
        int win = currentWinMax;
        while (win >= 2 && EstimateMicroWindowDiskBytes(width, height, multiplier, win) > freeDiskBytes)
            win--;
        return win >= 2 ? win : 0;
    }

    /// <summary>
    /// 创建微窗临时输入/输出子目录；任一步失败立刻递归清理 rootDir 并重抛，绝不残留半截目录。
    /// </summary>
    public static void CreateMicroWindowDirs(string rootDir, string inDir, string outDir, Action<string>? createDir = null)
    {
        var mkdir = createDir ?? (path => Directory.CreateDirectory(path));
        try
        {
            mkdir(inDir);
            mkdir(outDir);
        }
        catch
        {
            try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, recursive: true); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 规范化外部可执行文件路径键，用于跨调用一致命中微窗探测缓存。
    /// </summary>
    public static string NormalizeExeCacheKey(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return "";
        string trimmed = exePath.Trim();
        try { return Path.GetFullPath(trimmed).ToLowerInvariant(); }
        catch { return trimmed.ToLowerInvariant(); }
    }

    /// <summary>
    /// 外部 RIFE 微窗首次合成画面探测与缓存（按 可执行文件、模型、原始 GPU 编号、尺寸档 隔离）。
    /// 使用 <see cref="MemoryRifeProbe.Paint"/> 合成一对同尺寸检测帧，经 <see cref="MemoryRifeProbe.IsSane"/> 校验中间帧；
    /// 输出全黑/失真/尺寸异常则缓存 false 并抛 <see cref="NotSupportedException"/>，绝不放行坏插帧。
    /// 外部取消不写入失败缓存。
    /// </summary>
    public static async Task EnsureMicroWindowProbedAsync(
        ConcurrentDictionary<(string exe, string model, int gpuId, string sizeBucket), bool> cache,
        string rifeExe, string model, int gpuId, int width, int height,
        Func<byte[], byte[], int, int, CancellationToken, Task<byte[]>> runPairAsync,
        CancellationToken ct)
    {
        string exeKey = NormalizeExeCacheKey(rifeExe);
        string modelKey = (model ?? "").Trim().ToLowerInvariant();
        string bucket = NcnnVerdictKey.SizeBucket((long)width * height);
        var key = (exeKey, modelKey, gpuId, bucket);
        if (cache.TryGetValue(key, out bool cachedOk))
        {
            if (cachedOk) return;
            throw new NotSupportedException($"外部 RIFE 微窗 ({model}, GPU #{gpuId}, {bucket}) 先前画面探测未通过，改用常规或备用路线");
        }

        ct.ThrowIfCancellationRequested();
        int bytes = checked(width * height * 3);
        byte[] a = new byte[bytes];
        byte[] b = new byte[bytes];
        MemoryRifeProbe.Paint(a, width, height, 0);
        MemoryRifeProbe.Paint(b, width, height, 2);
        byte[]? mid = await runPairAsync(a, b, width, height, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        bool ok = mid != null && MemoryRifeProbe.IsSane(mid, width, height);
        cache[key] = ok;
        if (!ok)
            throw new NotSupportedException($"外部 RIFE 微窗 ({model}, GPU #{gpuId}, {bucket}) 首次合成画面探测未通过（输出全黑或失真），改用常规或备用路线");
    }
}
