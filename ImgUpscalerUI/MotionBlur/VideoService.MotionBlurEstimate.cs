using System;
using System.Collections.Generic;
using System.Linq;
using AlhPro.Core;

namespace ALHPro;

public static partial class VideoService
{
    // 估时可能由滑块的每次变动触发。只枚举一次容量，不在 UI 线程刷新 PDH 或启动 nvidia-smi。
    // 实际执行仍由 MemoryDmlRife 按目标卡的实时空闲显存重新规划。
    private static readonly Lazy<List<DxgiAdapterInfo>> BlurEstimateAdapters = new(EngineService.HardwareDxgiAdapters);

    private static int MotionBlurTileCountForEstimate(int width, int height, double scale, MotionBlurSettings blur)
    {
        if (!blur.Active || !blur.HighQuality || AppSettings.GpuIndex < 0) return 1;
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        int Even(int length) => ((int)Math.Clamp(Math.Ceiling(length * scale), 2, 16384) + 1) & ~1;
        int w = Even(width), h = Even(height);
        string name = AppSettings.GpuName;
        try
        {
            var devices = VulkanCheck.Devices;
            if (devices.Count != 0)
                name = devices.FirstOrDefault(d => d.Id == AppSettings.GpuIndex).Name ?? "";
        }
        catch (InvalidOperationException) { /* 后台刷新设备列表时沿用已保存的设备名。 */ }
        return EstimateRifeTiles(w, h, name, BlurEstimateAdapters.Value);
    }

    private static int EstimateRifeTiles(int w, int h, string name, IReadOnlyList<DxgiAdapterInfo> adapters)
    {
        if (string.IsNullOrWhiteSpace(name) && adapters.Count == 1) name = adapters[0].Name;
        bool integrated = GpuName.IsIntegrated(name);
        double gb = integrated ? 2 : adapters
            .Where(a => a.DedicatedVramBytes > DmlDeviceRouting.OneGiB && GpuSelectionRules.NameMatches(a.Name, name))
            .Select(a => a.DedicatedVramBytes / (double)DmlDeviceRouting.OneGiB)
            .DefaultIfEmpty(4).Min();
        double budget = SafeRender.EffectiveVramForTotal(gb);
        int tile = RifeOnnxService.ResolveInterpTile(w, h, 1, integrated ? Math.Min(1.5, budget) : budget, integrated);
        if (tile == 0) return 1;
        var grid = MemoryDmlRife.PlanTileGrid(w, h, tile, RifeOnnxService.TileMargin, integrated);
        return grid.Cols * grid.Rows;
    }
}
