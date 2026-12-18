using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace ALHPro.Views;

/// <summary>2026-12-08 对齐专业版：模型下拉收起后，悬停整个下拉框直接显示当前选中项的完整说明。
/// 只复制提示内容，不改 ComboBox 的选中/读写逻辑；提示可能是 string / TextBlock / ToolTip。</summary>
internal static class ModelTooltipMirror
{
    public static void Apply(ComboBox? combo)
    {
        if (combo?.SelectedItem is not ComboBoxItem item) return;
        object? tip = ToolTipService.GetToolTip(item);
        TextBlock? copy = Copy(Extract(tip));
        if (copy == null)
        {
            if (tip != null)
                AppLogger.Info($"[悬停提示] 认不出的提示形态 {tip.GetType().FullName}(下拉 {combo.Name})，保留原提示");
            return;
        }
        ToolTipService.SetToolTip(combo, new ToolTip { Content = copy });
    }

    private static TextBlock? Extract(object? tip)
    {
        if (tip is TextBlock tb) return tb;
        if (tip is string text) return Plain(text);
        if (tip is ToolTip { Content: var content })
        {
            if (content is TextBlock inner) return inner;
            if (content is string s) return Plain(s);
        }
        return null;
    }

    private static TextBlock Plain(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 440,
    };

    private static TextBlock? Copy(TextBlock? src)
    {
        if (src == null) return null;
        var dst = new TextBlock
        {
            TextWrapping = src.TextWrapping,
            MaxWidth = src.MaxWidth,
        };
        foreach (Inline inline in src.Inlines)
        {
            if (inline is Run run)
            {
                dst.Inlines.Add(new Run
                {
                    Text = run.Text,
                    Foreground = run.Foreground,
                    FontWeight = run.FontWeight,
                });
            }
        }
        return dst;
    }
}
