using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ALHPro;

/// <summary>
/// 免费版中的「专业版」金色徽章工厂与统一引导弹窗。
/// 绝不引入任何专业版模型权重或底层推理代码，仅在界面展示专业版能力入口并在点击时引导前往官网专业版页。
/// </summary>
internal static class ProFeatureGate
{
	public const string ProWebsiteUrl = "https://alhpro.cn/pro.html";

	public const string ProTagPrefix = "pro:";

	private static readonly Color GoldBgColor = Color.FromArgb(46, 212, 160, 23);

	private static readonly Color GoldBorderColor = Color.FromArgb(190, 224, 178, 56);

	private static readonly Color GoldTextColor = Color.FromArgb(255, 245, 200, 76);

	public static bool IsProTag(object? tag)
		=> tag is string s && s.StartsWith(ProTagPrefix, StringComparison.OrdinalIgnoreCase);

	public static bool IsProItem(object? item)
		=> item is FrameworkElement fe && IsProTag(fe.Tag);

	internal static Visibility EntryVisibility => AppSettings.HideProFeatures ? Visibility.Collapsed : Visibility.Visible;

	internal static void ApplyProItemVisibility(ComboBoxItem item)
	{
		item.Visibility = EntryVisibility;
		item.IsEnabled = !AppSettings.HideProFeatures;
	}

	// 保留索引和当前选择，禁用隐藏项以阻止键盘选中。倒序检查分组，收起只含专业版的标题。
	internal static void RefreshCombo(ComboBox combo)
	{
		bool hasFreeItem = false;
		for (int i = combo.Items.Count - 1; i >= 0; i--)
		{
			if (combo.Items[i] is not ComboBoxItem item) continue;
			if (IsProItem(item))
				ApplyProItemVisibility(item);
			else if (item.Tag is string tag && tag.StartsWith("hdr:", StringComparison.Ordinal))
			{
				item.Visibility = hasFreeItem ? Visibility.Visible : EntryVisibility;
				hasFreeItem = false;
			}
			else
				hasFreeItem = true;
		}
	}

	public static string ExtractProDisplayName(object? item, string fallback = "专业版专属模型")
	{
		if (item is FrameworkElement fe)
		{
			string autoName = AutomationProperties.GetName(fe);
			if (!string.IsNullOrWhiteSpace(autoName))
			{
				return autoName;
			}
		}
		if (item is ComboBoxItem cbi && cbi.Content is string s && !string.IsNullOrWhiteSpace(s))
		{
			return s;
		}
		return fallback;
	}

	/// <summary>生成统一的金色「专业版」胶囊徽章。</summary>
	public static Border CreateGoldBadge(string text = "专业版")
	{
		return new Border
		{
			Background = new SolidColorBrush(GoldBgColor),
			BorderBrush = new SolidColorBrush(GoldBorderColor),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(3),
			Padding = new Thickness(4, 0, 4, 0),
			VerticalAlignment = VerticalAlignment.Center,
			Child = new TextBlock
			{
				Text = text,
				FontSize = 9,
				Foreground = new SolidColorBrush(GoldTextColor)
			}
		};
	}

	/// <summary>生成下拉框内不可选的分组小标题（与专业版模型展开框同款）。</summary>
	public static ComboBoxItem CreateGroupHeader(string title)
	{
		return new ComboBoxItem
		{
			Tag = "hdr:" + title,
			IsEnabled = false,
			Opacity = 0.62,
			Padding = new Thickness(8, 4, 8, 2),
			Content = new TextBlock
			{
				Text = title,
				FontSize = 11,
				FontWeight = FontWeights.SemiBold
			}
		};
	}

	/// <summary>构造动态下拉框里的专业版占位项（用于代码填充的下拉列表，如图片超分模型框）。</summary>
	public static ComboBoxItem CreateProComboItem(string label, string proKey, string? tooltip = null)
	{
		StackPanel panel = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			VerticalAlignment = VerticalAlignment.Center
		};
		panel.Children.Add(new TextBlock
		{
			Text = label,
			VerticalAlignment = VerticalAlignment.Center,
			Opacity = 0.58
		});
		panel.Children.Add(CreateGoldBadge());

		ComboBoxItem item = new ComboBoxItem
		{
			Tag = ProTagPrefix + proKey,
			Content = panel
		};
		// 2026-12-08：视觉上已有金色「专业版」徽章；无障碍名称也显式带后缀，读屏/自动化不会漏掉。
		AutomationProperties.SetName(item, label.EndsWith("（专业版）", StringComparison.Ordinal) ? label : label + "（专业版）");
		if (!string.IsNullOrWhiteSpace(tooltip))
		{
			ToolTipService.SetToolTip(item, BuildTooltip(tooltip));
		}
		else
		{
			ToolTipService.SetToolTip(item, $"{label}：ALH Pro Max 专业版专属模型，点击前往官网了解专业版");
		}
		return item;
	}

	/// <summary>专业版占位项的提示：正文正常，权重/原生倍率行用绿色（与视频/图片页同一口径）。</summary>
	private static ToolTip BuildTooltip(string text)
	{
		var tb = new TextBlock
		{
			TextWrapping = TextWrapping.Wrap,
			MaxWidth = 440,
		};
		var green = new SolidColorBrush(Color.FromArgb(255, 0x7B, 0xD8, 0x8F));
		var gold = new SolidColorBrush(GoldTextColor);
		foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
		{
			bool isPro = line.Contains("专业版专属模型", StringComparison.Ordinal);
			bool isWeight = !isPro && (line.StartsWith("权重", StringComparison.Ordinal)
				|| line.StartsWith("原生 ", StringComparison.Ordinal)
				|| line.StartsWith("仅 ", StringComparison.Ordinal));
			tb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
			{
				Text = line + "\n",
				Foreground = isPro ? gold : isWeight ? green : null,
			});
		}
		return new ToolTip { Content = tb };
	}

	/// <summary>点击任意金色专业版模型/置灰专业版开关后弹出的统一引导弹窗。</summary>
	public static async Task ShowProDialogAsync(XamlRoot? xamlRoot, string featureName, string? detail = null)
	{
		if (xamlRoot == null)
		{
			OpenProWebsite();
			return;
		}
		string body = $"「{featureName}」为 ALH Pro 专业版专属功能。";
		if (!string.IsNullOrWhiteSpace(detail))
		{
			body += "\n\n" + detail.Trim();
		}
		body += "\n\n免费版将继续保持开源免费与稳定更新；如需了解更多专业版模型与深度调优特性，可前往官网专业版页面查看。";

		ContentDialog dlg = new ContentDialog
		{
			Title = "ALH Pro 专业版专属功能",
			Content = new TextBlock
			{
				Text = body,
				TextWrapping = TextWrapping.Wrap
			},
			PrimaryButtonText = "前往专业版",
			CloseButtonText = "暂不需要",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = xamlRoot
		};
		try
		{
			ContentDialogResult res = await SafeDialog.ShowAsync(dlg, "专业版提示");
			if (res == ContentDialogResult.Primary)
			{
				OpenProWebsite();
			}
		}
		catch (Exception ex)
		{
			AppLogger.Warn("打开专业版引导弹窗失败: " + ex.Message);
		}
	}

	public static void OpenProWebsite()
	{
		try
		{
			Process.Start(new ProcessStartInfo(ProWebsiteUrl) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			AppLogger.Warn("打开专业版官网失败: " + ex.Message);
		}
	}
}
