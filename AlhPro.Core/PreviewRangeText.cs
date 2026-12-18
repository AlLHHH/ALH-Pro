using System;

namespace AlhPro.Core;

/// <summary>预览底部区间文案（纯函数，便于单测）。
/// 2026-12-08 修复：旧判定用“素材时长 &lt; 15 秒”当成“整段”，6 秒素材选 3 秒也会误报。
/// 现在只有起止真的覆盖整段（起点≈0 且长度≈全片）或全片本身很短时才说“这一段就是整段”。</summary>
public static class PreviewRangeText
{
    public static string Build(double startSec, double realLenSec, double totalSec, double requestedLenSec = 0)
    {
        startSec = Math.Max(0, startSec);
        realLenSec = Math.Max(0, realLenSec);
        totalSec = Math.Max(0, totalSec);

        string head = totalSec > 0.1
            ? $"预览 {Time(startSec)} ~ {Time(startSec + realLenSec)} · 共 {realLenSec:0.#} 秒（全片 {Time(totalSec)}）"
            : $"预览 {Time(startSec)} · {realLenSec:0.#} 秒";

        bool whole = totalSec > 0.1 && startSec <= 0.05 && realLenSec >= totalSec - 0.1;
        // 素材本身不到 2 秒时，预览会被“最短 2 秒”兜底成整段；这种情况下也按整段提示。
        if (totalSec > 0.1 && totalSec <= 2.0 && startSec <= 0.05) whole = true;

        if (whole) return head + " · 这一段就是整段";

        if (requestedLenSec > 0 && realLenSec < requestedLenSec - 0.05)
            return head + $" · 素材只剩 {realLenSec:0.#} 秒";
        return head;
    }

    private static string Time(double seconds)
    {
        seconds = Math.Max(0, seconds);
        int minutes = (int)(seconds / 60);
        double rest = seconds - minutes * 60;
        return $"{minutes:00}:{rest:00.0}";
    }
}
