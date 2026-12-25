using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>免费版视觉、可用控件与专业版入口契约。
/// 只读仓库源文件做源码/XAML 契约断言，不启动 WinUI、不跑引擎：
///  - 全局深黑扁平视觉令牌与主框架（导航、Logo、底栏入口、6 列更新条）；
///  - 四页 322 宽左栏与右侧 1px 扁平分割线；
///  - 全收紧后已移除的非模型独立专业版占位与事件不得恢复（设置页外观/TensorRT、图片分块/透明底、
///    抠图独立卡片/涂抹修正、视频高级 6 行），只保留模型列表内的专业版金标与免费导出路径；
///  - 保留的专业版模型引导统一走 ProFeatureGate.ShowProDialogAsync，
///    不写设置、不裸弹 ContentDialog、不编造 URL；
///  - 修改后的 XAML 可见属性文本不含 Markdown 双星号。</summary>
public class FreeUiAlignContractTests
{
    // ---------- 1) 全局深黑扁平视觉令牌与主框架 ----------

    [Fact]
    public void App_xaml_has_max_deep_black_flat_tokens_and_keeps_dark_theme_hint_text()
    {
        var app = RepoFile("ImgUpscalerUI", "App.xaml");

        Assert.Contains("RequestedTheme=\"Dark\"", app);
        foreach (var token in new[] { "#07080A", "#0D0F14", "#14171F", "#16FFFFFF", "#4E83EB" })
            Assert.Contains(token, app);

        // 令牌确实挂在全局资源键上，而不是散落在某页的局部色值。
        Assert.Contains("<Color x:Key=\"AppBg\">#07080A</Color>", app);
        Assert.Contains("<Color x:Key=\"AppPanel\">#0D0F14</Color>", app);
        Assert.Contains("<Color x:Key=\"AppPanel2\">#14171F</Color>", app);
        Assert.Contains("<Color x:Key=\"AppBorder\">#16FFFFFF</Color>", app);
        Assert.Contains("<Color x:Key=\"AppAccent\">#4E83EB</Color>", app);

        // UiBoundaryContractTests 的 WCAG AA 对比度下限不能被视觉改版改回去。
        int hintAt = app.IndexOf("x:Key=\"HintText\"", StringComparison.Ordinal);
        Assert.True(hintAt >= 0, "找不到 HintText 样式");
        var hint = app.Substring(hintAt, Math.Min(400, app.Length - hintAt));
        Assert.Contains("Value=\"#9AA3B2\"", hint);

        // 品牌蓝系统键覆写：CheckBox/Slider/RadioButton/ProgressBar/主按钮统一 #4E83EB，不回到默认浅天蓝。
        foreach (var key in new[]
                 {
                     "AccentFillColorDefaultBrush", "AccentButtonBackground", "SliderTrackValueFill",
                     "CheckBoxCheckBackgroundFillChecked", "RadioButtonOuterEllipseCheckedStroke",
                     "ProgressBarForeground",
                 })
        {
            Assert.Contains($"x:Key=\"{key}\"", app);
        }
        Assert.Contains("x:Key=\"AccentFillColorDefaultBrush\" Color=\"#4E83EB\"", app);
        Assert.Contains("x:Key=\"AccentButtonBackground\" Color=\"#4E83EB\"", app);
        Assert.Contains("x:Key=\"SliderTrackValueFill\" Color=\"#4E83EB\"", app);
        Assert.Contains("x:Key=\"ProgressBarForeground\" Color=\"#4E83EB\"", app);

        // 13 个深黑弹窗/下拉/浮层键（不透明细边，避免浅色默认皮肤）。
        var darkPopupKeys = new[]
        {
            "ContentDialogBackground", "ContentDialogTopOverlay", "ContentDialogBorderBrush",
            "ContentDialogSeparatorBorderBrush", "ContentDialogSmokeFill",
            "ComboBoxDropDownBackground", "ComboBoxDropDownBorderBrush",
            "FlyoutPresenterBackground", "FlyoutPresenterBorderBrush",
            "MenuFlyoutPresenterBackground", "MenuFlyoutPresenterBorderBrush",
            "ToolTipBackground", "ToolTipBorderBrush",
        };
        Assert.Equal(13, darkPopupKeys.Length);
        foreach (var key in darkPopupKeys)
            Assert.Contains($"x:Key=\"{key}\"", app);

        // 全工程小重置按钮紧凑样式（12px，不再落回 10px）。
        Assert.Contains("x:Key=\"CompactResetButtonStyle\"", app);
        int compactAt = app.IndexOf("x:Key=\"CompactResetButtonStyle\"", StringComparison.Ordinal);
        var compact = app.Substring(compactAt, Math.Min(500, app.Length - compactAt));
        Assert.Contains("<Setter Property=\"FontSize\" Value=\"12\"/>", compact);

        // 标题栏背景色与 AppBg 零色差（#07080A -> RGB 7,8,10）。
        var appCs = RepoFile("ImgUpscalerUI", "App.xaml.cs");
        Assert.Contains("#07080A", appCs);
        Assert.Contains("Windows.UI.Color.FromArgb(255, 7, 8, 10)", appCs);
        Assert.Contains("tb.BackgroundColor = bg;", appCs);
    }

    [Fact]
    public void MainPage_xaml_keeps_nav_logo_bottom_entries_and_six_column_update_bar()
    {
        var xaml = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml");

        // 4 个导航项（图片放大 / 图片抠图 / 视频处理 / 音频处理）。
        var nav = Slice(xaml, "<ListView x:Name=\"NavList\"", "<!-- 底部署名");
        Assert.Equal(4, Regex.Matches(nav, "<ListViewItem ").Count);
        foreach (var name in new[] { "NavUpscale", "NavCutout", "NavVideo", "NavAudio" })
            Assert.Contains($"x:Name=\"{name}\"", nav);

        // 品牌图标保留。
        Assert.Contains("x:Name=\"NavLogoIcon\"", xaml);

        // 6 个纯文字底栏入口（Settings 按钮补了 x:Name 供选中态高亮）。
        var bottom = Slice(xaml, "<StackPanel Grid.Row=\"2\"", "<!-- ============ 左栏底部");
        Assert.Equal(6, Regex.Matches(bottom, "<Button [^>]*Content=\"").Count);
        foreach (var label in new[] { "赞助作者", "官方Q群", "官方网站", "设置", "导出诊断包", "关于" })
            Assert.Contains($"Content=\"{label}\"", bottom);

        // 更新提示条保持 6 列（1 个 * 内容列 + 5 个 Auto 操作列）。
        var updateBar = Slice(xaml, "<Border x:Name=\"UpdateBar\"", "</Border>");
        Assert.Equal(6, Regex.Matches(updateBar, "<ColumnDefinition ").Count);
    }

    [Fact]
    public void MainPage_settings_removes_non_model_pro_placeholders_and_keeps_cpu_fallback_switch()
    {
        var code = RepoFile("ImgUpscalerUI", "Views", "MainPage.xaml.cs");
        var settingsUi = RepoFile("ImgUpscalerUI", "Views", "SettingsView.xaml")
            + RepoFile("ImgUpscalerUI", "Views", "SettingsView.xaml.cs");

        // 主人裁决「全收紧」：设置页只保留免费设置与模型相关金标，非模型独立专业版占位必须彻底移除。
        Assert.DoesNotContain("appearanceProBtn", code + settingsUi);
        Assert.DoesNotContain("外观与语言", code + settingsUi);
        Assert.DoesNotContain("启用 NVIDIA TensorRT-RTX 加速", code + settingsUi);
        Assert.DoesNotContain("TensorRT", code + settingsUi);

        // 视频页默认关闭的 CPU 软编开关仍保留，并继续同步到 CpuFallbackPolicy。
        Assert.Contains("Text=\"无硬件编码器时允许 CPU 软编导出（较慢）\"", settingsUi);
        Assert.Contains("AppSettings.AllowCpuVideoEncode", settingsUi);
        Assert.Contains("CpuFallbackPolicy.SetCpuFallbackAllowed(on)", settingsUi);
    }

    // ---------- 2) 四页视觉通顶与 322 宽左栏（与 Max 对齐）----------

    [Fact]
    public void Four_main_views_keep_322_left_column_and_flat_one_pixel_right_divider()
    {
        foreach (var file in new[] { "UpscaleView.xaml", "CutoutView.xaml", "AudioView.xaml", "VideoView.xaml" })
        {
            var xaml = ViewXaml(file);
            Assert.Contains("<ColumnDefinition Width=\"322\"/>", xaml);
            Assert.DoesNotContain("<ColumnDefinition Width=\"300\"/>", xaml);
            Assert.Contains("BorderThickness=\"0,0,1,0\"", xaml);
            Assert.Contains("CornerRadius=\"0\"", xaml);
        }
    }

    [Fact]
    public void Video_compact_reset_buttons_use_shared_style_without_ten_px_font()
    {
        var xaml = ViewXaml("VideoView.xaml");
        var buttons = Regex.Matches(xaml, "<Button[^>]*CompactResetButtonStyle[^>]*>");
        Assert.Equal(9, buttons.Count);
        foreach (Match b in buttons)
            Assert.DoesNotContain("FontSize=\"10\"", b.Value);
    }

    [Fact]
    public void Cutout_numeric_columns_have_no_width_28_conflict()
    {
        var xaml = ViewXaml("CutoutView.xaml");
        Assert.DoesNotContain("Width=\"28\"", xaml);
        Assert.Contains("CompactResetButtonStyle", xaml);
    }

    // ---------- 3) 免费控件与专业版入口 ----------

    [Fact]
    public void Image_page_removes_non_model_pro_placeholders_and_keeps_14_pro_models_in_unified_combo()
    {
        var view = XElement.Parse(ViewXaml("UpscaleView.xaml"));
        var code = ViewCode("UpscaleView.xaml.cs");

        // 模型预览卡片/分块大小仍按「全收紧」移除；「保留透明底」专业版置灰占位按 Item 33 加回。
        AssertRemovedProEntries(view, code,
            [
                "ModelPreviewProCard", "ModelPreviewProOverlay",
                "TileSizeProRow", "TileSizeProOverlay",
            ],
            [
                "ModelPreviewProOverlay_Click",
                "TileSizeProOverlay_Click",
            ]);

        // 保留透明底：置灰占位 + 透明拦截层，点击统一走 ProFeatureGate 引导（不写设置）。
        var upscaleXaml = ViewXaml("UpscaleView.xaml");
        Assert.Contains("x:Name=\"PreserveAlphaProCheck\"", upscaleXaml);
        Assert.Contains("x:Name=\"PreserveAlphaProOverlay\"", upscaleXaml);
        Assert.Contains("PointerPressed=\"PreserveAlphaProOverlay_PointerPressed\"", upscaleXaml);
        Assert.Contains("PreserveAlphaProOverlay_PointerPressed", code);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", code);

        // 专业版只保留在统一模型下拉里的 14 个金标模型项。
        Assert.Contains("x:Name=\"UnifiedImageModelCombo\"", upscaleXaml);
        Assert.Equal(14, Regex.Matches(code, "AddPro\\(\"").Count);
        Assert.Contains("ProFeatureGate.CreateProComboItem(label, key, tip)", code);
        Assert.DoesNotContain("TileSizeProOverlay_Click", code);
        Assert.DoesNotContain("PreserveAlphaProOverlay_Click", code);
    }

    [Fact]
    public void Cutout_page_moves_u2net_portrait_into_model_combo_and_removes_independent_pro_entries()
    {
        var view = XElement.Parse(ViewXaml("CutoutView.xaml"));
        var xaml = ViewXaml("CutoutView.xaml");
        var code = ViewCode("CutoutView.xaml.cs");

        // 「全收紧」：旧的独立 C1「更多模型」卡片与 C2「涂抹修正」按钮及其处理器均已彻底移除。
        AssertRemovedProEntries(view, code,
            ["ProMoreModelBtn", "ProBrushFixBtn"],
            ["ProMoreModelBtn_Click", "ProBrushFixBtn_Click"]);

        // XAML 里 ModelCombo 仍只写 5 个免费项；U²-Net 人像专业版项由构造函数动态加入同一个下拉。
        var combo = Slice(xaml, "<ComboBox x:Name=\"ModelCombo\"", "</ComboBox>");
        Assert.Equal(5, Regex.Matches(combo, "<ComboBoxItem ").Count);
        Assert.Contains("ProFeatureGate.CreateProComboItem(", code);
        Assert.Matches(
            @"ModelCombo\.Items\.Add\(ProFeatureGate\.CreateProComboItem\(\s*""U²-Net 人像"",\s*""cutout-u2net-portrait""",
            code);

        // 选中专业版金标项立即回滚到上一个免费索引（0..4），走统一门禁 + try/catch + Warn，不写 CutoutSettings。
        var handler = ExtractMethod(code, "private async void ModelCombo_SelectionChanged(");
        Assert.Contains("ProFeatureGate.IsProItem(selected)", handler);
        Assert.Contains("_lastFreeModelIdx", handler);
        Assert.Contains("Math.Clamp(_lastFreeModelIdx, 0, CutoutService.Models.Length - 1)", handler);
        Assert.Contains("ModelCombo.SelectedIndex = fallback;", handler);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", handler);
        Assert.Contains("try", handler);
        Assert.Contains("catch (Exception ex)", handler);
        Assert.Contains("AppLogger.Warn", handler);
        AssertNoSettingsWritesOrFakeStore(handler, "CutoutView.xaml.cs:ModelCombo_SelectionChanged");

        // CutoutSettings 未增加任何专业版字段。
        var settings = Slice(code, "private sealed class CutoutSettings", "private static string SettingsFile");
        Assert.False(settings.Contains("pro", StringComparison.OrdinalIgnoreCase),
            "CutoutSettings 不应增加专业版字段");
        Assert.DoesNotContain("专业版", settings);
    }

    [Fact]
    public void Audio_page_removes_pro_entries_and_preserves_free_options_in_saved_order()
    {
        var view = XElement.Parse(ViewXaml("AudioView.xaml"));
        AssertRemovedProEntries(view, ViewCode("AudioView.xaml.cs"),
            ["MusicSrProCheck", "MusicSrProOverlay", "AudioSepProCard", "AudioOutDirProRow", "PreviewProListenRow"],
            ["MusicSrProOverlay_PointerPressed", "AudioSepProCard_Click", "AudioOutDirProRow_Click", "PreviewProListenRow_Click"]);

        var srs = Control(view, "CheckBox", "SrsCheck");
        Assert.Equal("Options_Changed", (string?)srs.Attribute("Checked"));
        Assert.Equal("Options_Changed", (string?)srs.Attribute("Unchecked"));
        AssertAudioOptions("SrRadios", "关", "柔和", "标准", "强力");
        AssertAudioOptions("DemucsRadios", "关", "提取人声", "提取伴奏", "分别导出", "自定义组合");
        AssertAudioOptions("FmtRadios", "MP3", "WAV", "FLAC");
        Assert.Equal("PlayBtn_Click", (string?)Control(view, "Button", "PlayBtn").Attribute("Click"));

        // 设置和处理逻辑都按 SelectedIndex 区分档位。
        void AssertAudioOptions(string name, params string[] choices)
        {
            var group = Control(view, "RadioButtons", name);
            Assert.Equal("Options_Changed", (string?)group.Attribute("SelectionChanged"));
            var radios = group.Elements(view.Name.Namespace + "RadioButton");
            Assert.Equal(choices, radios.Select(r => (string?)r.Attribute("Content")));
        }
    }

    [Fact]
    public void Four_pages_keep_editable_output_directory_without_pro_gate()
    {
        var pages = new[]
        {
            ("UpscaleView.xaml", "UpscaleView.xaml.cs", "OutDirBox"),
            ("CutoutView.xaml", "CutoutView.xaml.cs", "OutDirBox"),
            ("VideoView.xaml", "VideoView.xaml.cs", "OutFileBox"),
        };
        foreach (var (xamlFile, codeFile, boxName) in pages)
        {
            var xaml = ViewXaml(xamlFile);
            var code = ViewCode(codeFile);
            Assert.Contains($"x:Name=\"{boxName}\"", xaml);
            Assert.Contains("Click=\"BrowseOut_Click\"", xaml);
            Assert.Contains("_customOutDir = folder.Path;", code);
            Assert.Contains("TextChanged=\"" + boxName + "_TextChanged\"", xaml);
            Assert.DoesNotContain("OutDirPro", xaml);
        }
    }

    [Fact]
    public void Audio_output_directory_is_editable_and_browsable_without_a_pro_gate()
    {
        var view = XElement.Parse(ViewXaml("AudioView.xaml"));
        var box = Control(view, "TextBox", "AudioOutDirBox");
        Assert.False((bool?)box.Attribute("IsReadOnly") ?? false);
        var picker = Assert.Single(view.Descendants(view.Name.Namespace + "Button"),
            b => (string?)b.Attribute("Click") == "PickAudioOutDir_Click");
        foreach (var element in new[] { box, picker }.AncestorsAndSelf())
        {
            Assert.True((bool?)element.Attribute("IsEnabled") ?? true);
            Assert.True((bool?)element.Attribute("IsHitTestVisible") ?? true);
            Assert.NotEqual("Collapsed", (string?)element.Attribute("Visibility"));
        }

        var body = ExtractMethod(ViewCode("AudioView.xaml.cs"), "void PickAudioOutDir_Click(");
        Assert.Contains("FolderPicker", body);
        Assert.Contains("PickSingleFolderAsync(", body);
        Assert.Matches(@"\bAudioOutDirBox\.Text\s*=\s*\w+\.Path\b", body);
        Assert.DoesNotContain("ProFeatureGate", body);
    }

    [Fact]
    public void Video_page_removes_pro_placeholders_and_preserves_free_controls()
    {
        var view = XElement.Parse(ViewXaml("VideoView.xaml"));
        AssertRemovedProEntries(view, ViewCode("VideoView.xaml.cs"),
            [
                "ProScale2K4KPanel", "ProScale2KBtn", "ProScale4KBtn",
                "ProDedupWayCard", "ProDedupSmoothBtn", "ProDedupFunFlowBtn",
                "ProPostProcessPanel", "ProDeblockRow", "ProDebandRow", "ProGrainRow",
                "ProDynamicSceneRow", "ProResumeRow", "ProModelPreviewCard",
            ],
            [
                "ProScale2K4K_Click", "ProDedupSmooth_Click", "ProDedupFunFlow_Click",
                "ProDeblock_Click", "ProDeband_Click", "ProGrain_Click",
                "ProDynamicScene_Click", "ProResume_Click", "ProModelPreview_Click",
            ]);

        var scale = Control(view, "RadioButtons", "VideoScaleRadios");
        Assert.Equal("Combo_Changed", (string?)scale.Attribute("SelectionChanged"));
        foreach (var name in new[] { "VScale1xRadio", "VScale2xRadio", "VScale3xRadio", "VScale4xRadio" })
            Control(scale, "RadioButton", name);
        foreach (var name in new[] { "DedupCheck", "PostAdjustToggle", "SceneCheck" })
            Assert.Equal("Options_Changed", (string?)Control(view, "CheckBox", name).Attribute("Checked"));
        Assert.Equal("ResumeBtn_Click", (string?)Control(view, "Button", "ResumeBtn").Attribute("Click"));
        Assert.Equal("RunPreviewBtn_Click", (string?)Control(view, "Button", "PreviewBtn").Attribute("Click"));
    }

    [Fact]
    public void Video_advanced_pro_panel_and_six_rows_are_completely_removed()
    {
        var view = XElement.Parse(ViewXaml("VideoView.xaml"));
        var code = ViewCode("VideoView.xaml.cs");

        // 「全收紧」：视频页非模型的「高级（专业版）」折叠按钮、面板与 6 行占位及其处理器全部移除。
        AssertRemovedProEntries(view, code,
            [
                "ProAdvToggleBtn", "ProAdvancedPanel",
                "ProRenderQualityRow", "ProColorSpaceRow", "ProKeepAudioRow",
                "ProKeepSubtitleRow", "ProTileSizeRow", "ProOrderModeRow",
            ],
            [
                "ProAdvToggle_Click", "ProRenderQuality_Click", "ProColorSpace_Click",
                "ProKeepAudio_Click", "ProKeepSubtitle_Click", "ProTileSize_Click", "ProOrderMode_Click",
            ]);
    }

    [Fact]
    public void Video_page_keeps_pro_badge_tag_and_green_count_and_removes_old_tta_controls()
    {
        var xaml = ViewXaml("VideoView.xaml");
        var code = ViewCode("VideoView.xaml.cs");

        // 补帧模型 5 个、导出码率 2 个、去重“更多” 1 个。
        Assert.Equal(8, Regex.Matches(xaml, "Tag=\"pro:").Count);
        Assert.Equal(14, Regex.Matches(xaml, "#7BD88F").Count);
        Assert.Equal(11, Regex.Matches(code, "CreateProComboItem\\(").Count);
        foreach (var tag in new[] { "pro:quality-extreme", "pro:quality-custom" })
            Assert.Contains($"Tag=\"{tag}\"", xaml);

        // 统一超分模型下拉保留（11 个金标模型）；补帧下拉保留 5 个 pro: 金标项 + 3 个免费项。
        Assert.Contains("x:Name=\"UnifiedVideoModelCombo\"", xaml);
        Assert.Contains("x:Name=\"InterpModelCombo\"", xaml);
        var interp = Slice(xaml, "x:Name=\"InterpModelCombo\"", "</ComboBox>");
        Assert.Equal(5, Regex.Matches(interp, "Tag=\"pro:").Count);
        Assert.Equal(8, Regex.Matches(interp, "<ComboBoxItem ").Count);
        foreach (var label in new[] { "通用 · RIFE v4.13", "通用 · RIFE v4.6", "通用 · RIFE v4.26" })
            Assert.Contains(label, interp);
        Assert.Contains("ShowInterpProDialogSafeAsync", code);

        // 旧 TTA / 旧高级参数面板彻底不回来。
        Assert.DoesNotContain("TtaCheck", xaml);
        Assert.DoesNotContain("AdvancedToggleBtn", xaml);
        Assert.DoesNotContain("高质量 TTA", xaml);
        Assert.DoesNotContain("开启高质量", xaml);
    }

    // ---------- 4) 点击引导安全与零持久化污染契约 ----------

    [Theory]
    [InlineData("UpscaleView.xaml", "UnifiedImageModelCombo", "PhotoDenoisePanel")]
    [InlineData("VideoView.xaml", "UnifiedVideoModelCombo", "SecDenoise")]
    public void Blur_repair_is_a_pro_entry_below_the_model_and_before_denoise(
        string view, string model, string denoise)
    {
        var page = ViewXaml(view);
        var section = Slice(page, $"x:Name=\"{model}\"", $"x:Name=\"{denoise}\"");
        Assert.Contains("<local:BlurRepairProEntry", section);
        Assert.Single(Regex.Matches(page, "<local:BlurRepairProEntry"));

        var entry = ViewXaml("BlurRepairProEntry.xaml");
        Assert.Contains("Text=\"模糊图智能修复\"", entry);
        Assert.Contains("Text=\"专业版\"", entry);
        Assert.Contains("Foreground=\"#FFF5C84C\"", entry);
        Assert.Contains("Text=\"自动\"", entry);
        Assert.Contains("Click=\"ShowPro_Click\"", entry);
        var handler = ExtractMethod(ViewCode("BlurRepairProEntry.xaml.cs"), "private async void ShowPro_Click");
        Assert.Contains("ProFeatureGate.ShowProDialogAsync(root, \"模糊图智能修复\"", handler);
        Assert.DoesNotContain("SaveSettings", handler);
        Assert.DoesNotContain("SelectedIndex", handler);
    }

    [Fact]
    public void Dedup_more_is_a_gold_pro_shortcut_after_the_three_free_modes()
    {
        var menu = Slice(ViewXaml("VideoView.xaml"), "x:Name=\"DedupModelCombo\"", "</ComboBox>");
        var items = menu.Split("<ComboBoxItem ");
        Assert.Equal(5, items.Length); // 表头 + 四项
        Assert.Contains("Content=\"智能检测\"", items[1]);
        Assert.Contains("Content=\"动漫模式\"", items[2]);
        Assert.Contains("Content=\"手动模式\"", items[3]);
        Assert.Contains("Tag=\"pro:dedup-more\"", items[4]);
        Assert.Contains("Text=\"更多\"", items[4]);
        Assert.Contains("Text=\"专业版\"", items[4]);
        Assert.Contains("Foreground=\"#FFF5C84C\"", items[4]);

        var code = ViewCode("VideoView.xaml.cs");
        var gate = Slice(code, "ProFeatureGate.IsProItem(DedupModelCombo.SelectedItem)", "return;");
        Assert.Contains("DedupModelCombo.Items.IndexOf(e.RemovedItems[0])", gate);
        Assert.Contains("DedupModelCombo.SelectedIndex = previous is >= 0 and <= 2 ? previous : 0", gate);
        Assert.Contains("ShowProDialogAsync", gate);
        Assert.DoesNotContain("OnOptionChanged()", gate);
        Assert.Contains("d.DedupModel is >= 0 and <= 2", code);
    }

    [Fact]
    public void Retained_pro_model_dialog_handlers_use_pro_gate_with_try_catch_and_warn()
    {
        foreach (var (file, signature) in GuardedProDialogHandlers)
        {
            var source = ViewCode(file);
            var body = ExtractMethod(source, signature);
            AssertGuardedProDialogHandler(body, $"{file}:{signature}");
        }
    }

    [Fact]
    public void Pro_model_handlers_do_not_write_settings_or_embed_fake_urls_or_bare_content_dialog()
    {
        foreach (var (file, signature) in GuardedProDialogHandlers)
        {
            var body = ExtractMethod(ViewCode(file), signature);
            AssertNoSettingsWritesOrFakeStore(body, $"{file}:{signature}");
        }
    }

    [Fact]
    public void Image_unified_model_guidance_routes_through_pro_gate()
    {
        var imageCode = ViewCode("UpscaleView.xaml.cs");
        var imageHandler = ExtractMethod(imageCode, "private void UnifiedImageModelCombo_SelectionChanged(");
        Assert.Contains("ProFeatureGate.IsProTag(tag)", imageHandler);
        Assert.Contains("SyncUnifiedImageModelSelection();", imageHandler);
        Assert.Contains("ProFeatureGate.ShowProDialogAsync", imageHandler);
        Assert.DoesNotContain("new ContentDialog", imageHandler);
    }

    // ---------- 5) 可见文本清洁度契约 ----------

    [Fact]
    public void Modified_xaml_visible_text_has_no_markdown_double_asterisks()
    {
        string[] files =
        {
            "App.xaml", "MainPage.xaml", "ImageToolGrid.xaml",
            "UpscaleView.xaml", "CutoutView.xaml", "AudioView.xaml", "VideoView.xaml",
        };
        var attr = new Regex(
            "(?:^|\\s)(?:Text|Content|Header|ToolTipService\\.ToolTip|AutomationProperties\\.Name|AutomationProperties\\.HelpText|PlaceholderText)\\s*=\\s*(?<quote>\"|')(?<value>.*?)\\k<quote>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var xaml = file == "App.xaml"
                ? RepoFile("ImgUpscalerUI", "App.xaml")
                : RepoFile("ImgUpscalerUI", "Views", file);
            // 注释里允许出现历史说明的 **，只查会展示给用户的属性值。
            var visible = Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);
            foreach (Match m in attr.Matches(visible))
            {
                var value = m.Groups["value"].Value;
                if (value.Contains("**", StringComparison.Ordinal))
                    offenders.Add($"{file}: {value}");
            }
        }

        Assert.True(offenders.Count == 0,
            "以下修改后的 XAML 可见文案残留 Markdown 双星号：\n" + string.Join("\n", offenders));
    }

    // ---------- 版本契约 ----------

    [Fact]
    public void Project_version_stays_1_5_1()
    {
        var csproj = RepoFile("ImgUpscalerUI", "ImgUpscalerUI.csproj");
        Assert.Contains("<Version>1.5.1</Version>", csproj);
    }

    // ---------- 数据与断言辅助 ----------

    private static readonly XName XamlName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");

    private static XElement Control(XElement root, string type, string name) =>
        Assert.Single(root.Descendants(root.Name.Namespace + type), e => (string?)e.Attribute(XamlName) == name);

    private static void AssertRemovedProEntries(XElement view, string code, string[] controls, string[] handlers)
    {
        // 只检查元素属性，注释里的历史名称不属于控件或事件绑定。
        var attributes = view.Descendants().Attributes().Select(a => a.Value).ToHashSet();
        foreach (var value in controls.Concat(handlers))
            Assert.DoesNotContain(value, attributes);

        // 同时排除已断开 XAML 绑定、仍残留在后台的事件方法。
        var methods = Regex.Matches(code, @"(?m)^[ \t]*(?:\w+[ \t]+)*void\s+(\w+)\s*\(")
            .Select(m => m.Groups[1].Value).ToHashSet();
        foreach (var handler in handlers)
            Assert.DoesNotContain(handler, methods);
    }

    // 模型下拉/独立占位中的专业版引导处理器：统一走 ProFeatureGate + try/catch + AppLogger.Warn，零写设置。
    private static readonly (string File, string Signature)[] GuardedProDialogHandlers =
    {
        ("CutoutView.xaml.cs", "private async void ModelCombo_SelectionChanged("),
        ("VideoView.xaml.cs", "private async Task ShowInterpProDialogSafeAsync("),
        ("VideoView.xaml.cs", "private async Task ShowQualityProDialogSafeAsync("),
        ("AudioView.xaml.cs", "private async void AudioSepModelCombo_Changed("),
        ("UpscaleView.xaml.cs", "private async void PreserveAlphaProOverlay_PointerPressed("),
    };

    private static void AssertGuardedProDialogHandler(string body, string label)
    {
        Assert.True(body.Contains("ProFeatureGate.ShowProDialogAsync", StringComparison.Ordinal),
            $"{label} 必须统一调用 ProFeatureGate.ShowProDialogAsync");
        Assert.Contains("try", body);
        Assert.Contains("catch", body);
        Assert.Contains("AppLogger.Warn", body);
        AssertSafeProDialogBody(body, label);
    }

    private static void AssertSafeProDialogBody(string body, string label)
    {
        Assert.False(body.Contains("new ContentDialog", StringComparison.Ordinal),
            $"{label} 不得裸 new ContentDialog().ShowAsync()");
        AssertNoSettingsWritesOrFakeStore(body, label);
    }

    private static void AssertNoSettingsWritesOrFakeStore(string body, string label)
    {
        // 不写任何 *Settings 属性/字段或落盘入口（不污染老用户配置）。
        Assert.False(Regex.IsMatch(body, @"\b\w*Settings\b"),
            $"{label} 不得写入任何 *Settings 属性/字段或保存设置");
        Assert.False(body.Contains("File.WriteAllText", StringComparison.Ordinal),
            $"{label} 不得直接写盘");
        Assert.False(body.Contains("SavePresets", StringComparison.Ordinal),
            $"{label} 不得写入预设");

        // 不硬编码虚构购买/商店 URL。
        foreach (var bad in new[] { "http://", "https://", "www.", "alhpro.cn", "ms-windows-store", "Process.Start" })
        {
            Assert.False(body.Contains(bad, StringComparison.OrdinalIgnoreCase),
                $"{label} 不得硬编码 URL/外壳跳转：{bad}");
        }
    }

    private static string ViewXaml(string file) => RepoFile("ImgUpscalerUI", "Views", file);
    private static string ViewCode(string file) => RepoFile("ImgUpscalerUI", "Views", file);

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(cand)) return File.ReadAllText(cand);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("找不到仓库文件: " + string.Join('/', parts));
    }

    /// <summary>按起止标记切一段源码（不依赖行号）。</summary>
    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到起始标记 {startMarker}");
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"找不到结束标记 {endMarker}");
        return source.Substring(start, end - start);
    }

    /// <summary>从方法签名起按大括号配对取整个方法体；字符串字面量里的花括号不参与配对。</summary>
    private static string ExtractMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到方法 {signature}");
        int open = source.IndexOf('{', start);
        Assert.True(open > start, $"方法 {signature} 缺少方法体");

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = open; i < source.Length; i++)
        {
            char c = source[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(start, i - start + 1);
            }
        }
        throw new InvalidOperationException($"方法 {signature} 的大括号不配对");
    }
}
