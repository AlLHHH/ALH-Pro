using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>2026-12-08 免费版 / Max 对齐验收（Lane 4）。
/// 只读源码文本 + 调用 AlhPro.Core 纯函数，不启动 WinUI、不跑引擎：
///  - 预览区间文案不能再把“6 秒里选 3 秒”误报成整段；
///  - 视频 20 项（9 个免费项 + 11 个专业版项）/ 图片 14 项专业版占位必须齐全，且专业版项只走 pro: 占位、不污染免费引擎表；
///  - 专业版徽章、绿色权重 / 金色尾注提示、收起态悬停镜像都必须还在；
///  - XAML 里会显示给用户的文字不得混入 Markdown 杂讯、竞品名或引擎内部代号。</summary>
public class FreeMaxParityTests
{
    // ---------- 1) 预览区间文案纯函数 ----------

    [Fact]
    public void Partial_preview_range_does_not_claim_to_be_the_whole_clip()
    {
        // 6 秒素材只选前 3 秒：绝不能再说“这一段就是整段”（旧实现按 <15 秒误判）。
        var text = PreviewRangeText.Build(0, 3, 6, 3);
        Assert.DoesNotContain("这一段就是整段", text);
        Assert.Contains("预览", text);
        Assert.Contains("共 3 秒", text);
    }

    [Fact]
    public void Full_preview_range_says_it_is_the_whole_clip()
    {
        var text = PreviewRangeText.Build(0, 6, 6, 6);
        Assert.Contains("这一段就是整段", text);
    }

    [Fact]
    public void Short_full_clip_is_still_described_as_the_whole_clip()
    {
        // 素材本身只有 2 秒、预览也是 2 秒：这就是整段。
        var text = PreviewRangeText.Build(0, 2, 2, 2);
        Assert.Contains("这一段就是整段", text);
    }

    [Fact]
    public void Truncated_preview_range_reports_the_remaining_seconds()
    {
        // 从第 4 秒起要 2 秒，素材总共 6 秒：能跑满 2 秒，属于正常区间，不是整段。
        var normal = PreviewRangeText.Build(4, 2, 6, 2);
        Assert.DoesNotContain("整段", normal);

        // 同一起点要 3 秒、实际只剩 2 秒：必须如实提示“素材只剩 2 秒”，不能冒充整段。
        var truncatedToTwo = PreviewRangeText.Build(4, 2, 6, 3);
        Assert.DoesNotContain("整段", truncatedToTwo);
        Assert.Contains("素材只剩 2 秒", truncatedToTwo);

        // 从第 5 秒起仍要 2 秒，实际只剩 1 秒：必须如实提示还剩多少。
        var truncated = PreviewRangeText.Build(5, 1, 6, 2);
        Assert.DoesNotContain("整段", truncated);
        Assert.Contains("素材只剩 1 秒", truncated);
    }

    // ---------- 2) 视频统一模型清单 ----------

    private static readonly string[] VideoProKeys =
    {
        "4xNomos8kSC", "4xLSDIRCompactC3", "4xLSDIRCompactR3",
        "4xLSDIRCompactCR3", "4xLSDIRCompactN", "4xLSDIRCompactv2",
        "4xLSDIRCompact", "4xBSRGAN", "4xNomosWebPhotoRealPLKSR",
        "4xNomosUni_span_multijpg", "4xHFA2k",
    };

    [Fact]
    public void Video_unified_model_list_has_20_entries_and_new_pro_items_are_placeholders()
    {
        var code = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var body = ExtractMethod(code, "private void EnsureUnifiedVideoModelComboBuilt()");

        int freeItems = Regex.Matches(body, @"MakeFreeUnifiedVideoItem\(").Count;
        int proItems = Regex.Matches(body, @"CreateProComboItem\(").Count;
        // 20 项口径 = 9 个免费视频项（free:0:0..5 共 6 项 + free:1:0..2 共 3 项）+ 11 个专业版项。
        Assert.Equal(9, freeItems);
        Assert.Equal(11, proItems);
        Assert.Equal(20, freeItems + proItems);
        // 两条分组标题不算模型项：20 项模型 + 2 条分组 = 22 次 Items.Add。
        Assert.Equal(22, Regex.Matches(body, @"UnifiedVideoModelCombo\.Items\.Add\(").Count);
        Assert.Equal(2, Regex.Matches(body, @"CreateGroupHeader\(").Count);

        // 免费项序号口径必须保持：free:0:0..5 + free:1:0..2。
        foreach (var tag in new[]
                 {
                     "free:0:0", "free:0:1", "free:0:2", "free:0:3", "free:0:4", "free:0:5",
                     "free:1:0", "free:1:1", "free:1:2",
                 })
        {
            Assert.Contains($"\"{tag}\"", body);
        }

        // 五个新 key 必须在，且都由 CreateProComboItem 构建（Tag 自动是 pro:）。
        foreach (var key in new[]
                 {
                     "4xLSDIRCompactCR3", "4xLSDIRCompactN", "4xLSDIRCompactv2",
                     "4xLSDIRCompact", "4xHFA2k",
                 })
        {
            Assert.True(Regex.IsMatch(body, "CreateProComboItem\\([^;]*?\"" + Regex.Escape(key) + "\""),
                $"新专业版模型 {key} 必须通过 CreateProComboItem 构建");
        }

        // 全部专业版项都走 CreateProComboItem；任何专业版 key 都不许挂在免费构造器上。
        foreach (var key in VideoProKeys)
        {
            Assert.True(Regex.IsMatch(body, "CreateProComboItem\\([^;]*?\"" + Regex.Escape(key) + "\""),
                $"专业版模型 {key} 必须通过 CreateProComboItem 构建");
            Assert.Equal(0, Regex.Matches(body,
                "MakeFreeUnifiedVideoItem\\([^;]*?\"" + Regex.Escape(key) + "\"").Count);
        }
    }

    [Fact]
    public void Video_interp_pro_items_have_pro_badge_effect_and_pro_tail()
    {
        var xaml = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        foreach (var tag in new[]
                 {
                     "pro:rife-v4.9", "pro:rife-v4.13-lite", "pro:rife-v4.26-large",
                     "pro:IFRNet_S_GoPro", "pro:ema-vfi",
                 })
        {
            int start = xaml.IndexOf($"Tag=\"{tag}\"", StringComparison.Ordinal);
            Assert.True(start >= 0, $"缺少补帧专业版项 {tag}");
            int end = xaml.IndexOf("</ComboBoxItem>", start, StringComparison.Ordinal);
            Assert.True(end > start, $"补帧专业版项 {tag} 未闭合");
            var block = xaml.Substring(start, end - start);
            Assert.Contains("（专业版）", block);
            Assert.Contains("效果", block);
            Assert.Contains("Foreground=\"#7BD88F\" Text=\"&#x0a;权重：", block);
            Assert.Contains("Foreground=\"#FFF5C84C\" Text=\"&#x0a;ALH Pro Max 专业版专属模型", block);
        }
    }

    // ---------- 2b) 图片统一模型清单与免费引擎表隔离 ----------

    private static readonly string[] ImageProKeys =
    {
        "4xNomos8kSC", "4xLSDIRCompactC3", "4xLSDIRCompactR3",
        "4xLSDIRCompactCR3", "4xLSDIRCompactN", "4xLSDIRCompactv2",
        "4xLSDIRCompact", "4xNomosWebPhotoRealPLKSR",
        "4xNomosUni_span_multijpg", "4xHFA2k", "4xBSRGAN",
        "4xNomos8kDAT", "4xRealWebPhoto_v4_dat2", "4xNomos8kHAT-L_otf",
    };

    [Fact]
    public void Image_unified_model_list_has_14_pro_keys_and_dropped_waifu2x_keys_stay_deleted()
    {
        var code = RepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");
        var body = ExtractMethod(code, "private void BuildUnifiedImageModelCombo()");

        // 14 个专业版入口一项都不能少，而且都走本地 AddPro -> ProFeatureGate.CreateProComboItem。
        Assert.Equal(14, Regex.Matches(body, "AddPro\\(\"").Count);
        Assert.Contains("ProFeatureGate.CreateProComboItem(label, key, tip)", body);
        foreach (var key in ImageProKeys)
        {
            Assert.True(Regex.IsMatch(body, "AddPro\\([^;]*?\"" + Regex.Escape(key) + "\""),
                $"图片专业版模型 {key} 必须通过 AddPro/CreateProComboItem 构建");
        }

        // 旧 waifu2x 三支专业版占位已被新清单取代，不能再回来。
        foreach (var removed in new[] { "waifu2x-models-cunet", "waifu2x-anime", "waifu2x-photo" })
        {
            Assert.DoesNotContain($"\"{removed}\"", code);
            Assert.DoesNotContain($"\"{removed}\"", body);
        }
    }

    [Fact]
    public void Free_engine_photo_models_stay_free_and_never_include_pro_keys()
    {
        var engine = RepoFile("ImgUpscalerUI", "EngineService.cs");
        var block = Slice(engine,
            "public static readonly (string Label, string Name)[] PhotoModels =", "};");

        // 免费版真实引擎表仍只有 5 支免费权重（标签 -> Name）。
        foreach (var name in new[]
                 {
                     "realesr-animevideov3", "realesrgan-x4plus-anime", "realesrgan-x4plus",
                     "realesr-general-x4v3", "realesr-general-wdn-x4v3",
                 })
        {
            Assert.Contains($"\"{name}\"", block);
        }

        // Max 独占 key 只允许出现在 UI 占位列表，绝不能接进 PhotoModels 推理表。
        foreach (var key in ImageProKeys)
        {
            Assert.DoesNotContain(key, block);
        }
        Assert.DoesNotContain("\"pro:", block);
        Assert.DoesNotContain("free:", block);
    }

    // ---------- 3) 预览 UI 契约（单行顶栏 / 单行倍速 / 收起态镜像） ----------

    [Fact]
    public void Preview_top_bar_keeps_material_segments_and_exit_in_one_single_row()
    {
        var xaml = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        int overlay = xaml.IndexOf("x:Name=\"VideoPreviewOverlay\"", StringComparison.Ordinal);
        Assert.True(overlay >= 0, "找不到 VideoPreviewOverlay");

        int start = xaml.IndexOf("x:Name=\"PreviewTopBarScroll\"", overlay, StringComparison.Ordinal);
        Assert.True(start > overlay, "顶栏缺少 PreviewTopBarScroll 横向兜底");
        int end = xaml.IndexOf("</ScrollViewer>", start, StringComparison.Ordinal);
        Assert.True(end > start, "PreviewTopBarScroll 未闭合");
        var top = xaml.Substring(start, end - start);

        // 单行：顶栏内部不再写 Grid.Row；旧的“退出第一行、四段第二行”结构已被废弃。
        Assert.DoesNotContain("Grid.Row=", top);
        Assert.DoesNotContain("Grid.ColumnSpan", top);

        // 三段式列：* | Auto | *。
        int defStart = top.IndexOf("<Grid.ColumnDefinitions>", StringComparison.Ordinal);
        int defEnd = top.IndexOf("</Grid.ColumnDefinitions>", defStart, StringComparison.Ordinal);
        Assert.True(defStart >= 0 && defEnd > defStart, "顶栏缺少三段式列定义");
        var widths = Regex.Matches(top.Substring(defStart, defEnd - defStart),
                "<ColumnDefinition\\s+Width=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToArray();
        Assert.Equal(new[] { "*", "Auto", "*" }, widths);

        // 左素材/规格 | 中四段胶囊 | 右退出，三段都在同一个顶栏容器里。
        int left = top.IndexOf("<Grid Grid.Column=\"0\"", StringComparison.Ordinal);
        int middle = top.IndexOf("x:Name=\"PreviewSegHost\"", StringComparison.Ordinal);
        int right = top.IndexOf("<Grid Grid.Column=\"2\"", StringComparison.Ordinal);
        Assert.True(left >= 0 && middle > left && right > middle,
            "顶栏三段顺序应为 素材 | 四段胶囊 | 退出");

        var leftBlock = top.Substring(left, middle - left);
        Assert.Contains("EffectVideoCombo", leftBlock);
        Assert.Contains("PreviewName", leftBlock);
        Assert.Contains("PreviewMeta", leftBlock);

        var middleBlock = top.Substring(middle, right - middle);
        foreach (var name in new[]
                 {
                     "SegViewOriginalBtn", "SegViewEffectBtn", "SegViewBothBtn", "SegViewSplitBtn",
                 })
        {
            Assert.Contains($"x:Name=\"{name}\"", middleBlock);
        }
        Assert.Equal(4, Regex.Matches(middleBlock, "Click=\"SegViewBtn_Click\"").Count);
        // 旧 RadioButtons 只保留说明，不单独占一行、也不参与视图切换。
        Assert.Contains("x:Name=\"PreviewViewRadios\"", middleBlock);
        Assert.Contains("Visibility=\"Collapsed\"", middleBlock);
        Assert.DoesNotContain("PreviewViewRadios_SelectionChanged", middleBlock);

        var rightBlock = top.Substring(right);
        Assert.Contains("PreviewLoadWarn", rightBlock);
        Assert.Contains("Content=\"退出\"", rightBlock);
        Assert.Contains("PreviewClose_Click", rightBlock);
        Assert.DoesNotContain("Grid.Row=", rightBlock);
    }

    [Fact]
    public void Preview_speed_buttons_share_one_row_and_time_code_does_not_crowd_them()
    {
        var xaml = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        Assert.DoesNotContain("CmpBarScroll", xaml);

        // 悬浮播控胶囊：只留逐帧播控 + 进度条 + 时间码（第 2 列，位于进度条右侧）。
        int capStart = xaml.IndexOf("x:Name=\"CompareBar\"", StringComparison.Ordinal);
        Assert.True(capStart >= 0, "找不到 CompareBar 悬浮播控胶囊");
        int capEnd = xaml.IndexOf("x:Name=\"TrimTimeline\"", capStart, StringComparison.Ordinal);
        Assert.True(capEnd > capStart, "CompareBar 未闭合");
        var capsule = xaml.Substring(capStart, capEnd - capStart);
        var timeLine = capsule.Split('\n').FirstOrDefault(l => l.Contains("x:Name=\"CmpTime\""));
        Assert.NotNull(timeLine);
        Assert.Contains("Grid.Column=\"2\"", timeLine);
        Assert.Contains("CmpSeek", capsule);
        int seek = capsule.IndexOf("x:Name=\"CmpSeek\"", StringComparison.Ordinal);
        int time = capsule.IndexOf("x:Name=\"CmpTime\"", StringComparison.Ordinal);
        Assert.True(seek > 0 && seek < time, "时间码应在进度条右侧");

        // 2 层控制舱的第 2 层：倍速按钮组 + 缩放检视 + 循环同栏。
        int deckStart = xaml.IndexOf("x:Name=\"PreviewDeck\"", StringComparison.Ordinal);
        Assert.True(deckStart >= 0, "找不到 PreviewDeck 控制舱");
        int deckEnd = xaml.IndexOf("<!-- ④", deckStart, StringComparison.Ordinal);
        Assert.True(deckEnd > deckStart, "PreviewDeck 未闭合");
        var deck = xaml.Substring(deckStart, deckEnd - deckStart);

        int r1 = deck.IndexOf("x:Name=\"CmpRate1Btn\"", StringComparison.Ordinal);
        int r2 = deck.IndexOf("x:Name=\"CmpRate2Btn\"", StringComparison.Ordinal);
        int r4 = deck.IndexOf("x:Name=\"CmpRate4Btn\"", StringComparison.Ordinal);
        int r8 = deck.IndexOf("x:Name=\"CmpRate8Btn\"", StringComparison.Ordinal);
        Assert.True(r1 > 0 && r2 > r1 && r4 > r2 && r8 > r4, "四档倍速缺失或顺序变了");

        // 2×2 的判据消失：2× 与 4× 之间不再隔着“闭合 StackPanel + 新开 StackPanel”。
        var between = deck.Substring(r2, r4 - r2);
        Assert.DoesNotContain("</StackPanel>", between);
        Assert.DoesNotContain("<StackPanel", between);

        // 四档倍速确实共用一个横向 StackPanel，时间码不在这个组里（在悬浮胶囊中）。
        int groupOpen = deck.LastIndexOf("<StackPanel", r1, StringComparison.Ordinal);
        int groupClose = deck.IndexOf("</StackPanel>", r8, StringComparison.Ordinal);
        Assert.True(groupOpen >= 0 && groupClose > r8, "找不到四档倍速的同一行容器");
        var group = deck.Substring(groupOpen, groupClose - groupOpen);
        Assert.Equal(4, Regex.Matches(group, "Click=\"CmpRate_Click\"").Count);
        Assert.DoesNotContain("CmpTime", group);
        foreach (var name in new[] { "CmpRate1Btn", "CmpRate2Btn", "CmpRate4Btn", "CmpRate8Btn" })
            Assert.DoesNotContain(name, capsule);

        // 所有传输按钮事件原样保留。
        foreach (var handler in new[]
                 {
                     "CmpStepBackBtn_Click", "CmpPlayBtn_Click", "CmpStepFwdBtn_Click",
                     "CmpSeek_ValueChanged", "CmpMute_Click",
                 })
        {
            Assert.Contains(handler, capsule);
        }
        Assert.Contains("Click=\"CmpRate_Click\"", group);
    }

    // ---------- 4) 专业版徽章 / 提示 / 收起态镜像 ----------

    [Fact]
    public void Pro_combo_items_keep_pro_suffix_and_green_gold_tooltip_branches()
    {
        var gate = RepoFile("ImgUpscalerUI", "ProFeatureGate.cs");
        Assert.Contains("label + \"（专业版）\"", gate);
        Assert.Contains("ProTagPrefix + proKey", gate);

        var tooltip = ExtractMethod(gate, "private static ToolTip BuildTooltip(string text)");
        Assert.Contains("专业版专属模型", tooltip);          // 金色尾注判定
        Assert.Contains("StartsWith(\"权重\"", tooltip);       // 绿色权重行
        Assert.Contains("0x7B, 0xD8, 0x8F", tooltip);         // 绿色权重色
        Assert.Contains("GoldTextColor", tooltip);            // 金色专业版尾注
        Assert.Contains("isPro ? gold : isWeight ? green : null", tooltip);
    }

    [Fact]
    public void Collapsed_model_combos_mirror_tooltips_for_video_superres_interp_and_image()
    {
        var videoCode = RepoFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        var imageCode = RepoFile("ImgUpscalerUI", "Views", "UpscaleView.xaml.cs");

        // 视频页两处：统一超分下拉 + 补帧下拉。
        Assert.Contains("ModelTooltipMirror.Apply(UnifiedVideoModelCombo)", videoCode);
        Assert.Contains("ModelTooltipMirror.Apply(InterpModelCombo)", videoCode);
        // 图片页一处：统一超分下拉。
        Assert.Contains("ModelTooltipMirror.Apply(UnifiedImageModelCombo)", imageCode);

        var mirror = RepoFile("ImgUpscalerUI", "Views", "ModelTooltipMirror.cs");
        Assert.Contains("ToolTipService.SetToolTip(combo", mirror);
    }

    // ---------- 5) XAML 文案卫生（只查会显示给用户的属性值） ----------

    private static readonly string[] VisibleXamlFiles =
    {
        "VideoView.xaml", "UpscaleView.xaml", "AudioView.xaml", "CutoutView.xaml", "MainPage.xaml",
    };

    private static readonly Regex VisibleTextAttribute = new(
        "(?:^|\\s)(?:Text|Content|ToolTipService\\.ToolTip)\\s*=\\s*(?<quote>\"|')(?<value>.*?)\\k<quote>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static IEnumerable<(string File, string Value)> VisibleXamlTexts()
    {
        foreach (var file in VisibleXamlFiles)
        {
            var xaml = RepoFile("ImgUpscalerUI", "Views", file);
            foreach (Match m in VisibleTextAttribute.Matches(xaml))
                yield return (file, m.Groups["value"].Value);
        }
    }

    [Fact]
    public void Visible_xaml_text_has_no_double_asterisks()
    {
        var offenders = VisibleXamlTexts()
            .Where(t => t.Value.Contains("**", StringComparison.Ordinal))
            .Select(t => $"{t.File}: {t.Value}")
            .ToArray();
        Assert.True(offenders.Length == 0,
            "以下 XAML 可见文案残留 Markdown 星号：\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Visible_xaml_text_has_no_competitor_names_or_engine_codenames()
    {
        // 只允许出现在 C# 注释/日志里；XAML 的 Text/Content/ToolTip 会直接展示给用户。
        string[] forbidden =
        {
            "Topaz", "Gigapixel", "Video AI",
            "waifu2x", "realesrgan", "realcugan", "ncnn", "DirectML", "ONNX",
        };

        var offenders = new List<string>();
        foreach (var (file, value) in VisibleXamlTexts())
        {
            foreach (var token in forbidden)
            {
                if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{file}: {token} -> {value}");
            }
        }
        Assert.True(offenders.Count == 0,
            "以下 XAML 可见文案出现竞品名或引擎内部代号：\n" + string.Join("\n", offenders));
    }

    // ---------- 小工具 ----------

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
