using System;
using System.Collections.Generic;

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
        if (freeVramGbMeasured.HasValue && double.IsFinite(freeVramGbMeasured.Value) && freeVramGbMeasured.Value > 0)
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

    /// <summary>
    /// 计算滚动 RIFE 微窗每批容纳的源帧数，使每窗输出恒 &lt;= maxOutputFrames（最小 2 源帧），
    /// 将峰值临时磁盘占用控制在几十 MB 内。
    /// </summary>
    public static int PlanMicroWindowSourceFrames(int multiplier, int maxOutputFrames = 96)
    {
        int m = Math.Max(1, multiplier);
        int cap = Math.Max(2, maxOutputFrames);
        // N 个源帧在均匀整数倍率 m 下产生 (N - 1) * m + 1 帧，若 m=1 则直接取 cap
        if (m == 1) return Math.Max(2, cap);
        int maxPairs = Math.Max(1, (cap - 1) / m);
        // 至少包含 2 个源帧（1 个插值对），且不超出 (N - 1) * m + 1 <= cap（除非单对本身 > cap）
        return Math.Max(2, Math.Min(cap, maxPairs + 1));
    }
}
