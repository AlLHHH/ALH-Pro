using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ALHPro.Views;

public sealed partial class BlurRepairProEntry : UserControl
{
    public BlurRepairProEntry() => InitializeComponent();

    private async void ShowPro_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is not { } root) return;
        try
        {
            await ProFeatureGate.ShowProDialogAsync(root, "模糊图智能修复",
                "专业版可在超分时自动修复模糊画面。免费版不会启用此项。");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("模糊图智能修复专业版引导失败: " + ex.Message);
        }
    }
}
