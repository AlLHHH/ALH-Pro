using AlhPro.Core;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AlhPro.Tests;

/// <summary>**接线契约**:1x 修复档(Anime4K)必须真的接进流水线与流水线调用点。
/// 【为什么要这么测】这条能力横跨三处,任何一处漏了都**不提示、只是悄悄没生效**(或者悄悄走了旧行为):
///   ① 合帧滤镜链里没加滤镜 ⇒ 1x 档什么都不做(画面=原片,用户以为"修复开了没用");
///   ② VideoService 没收到 anime4k1x ⇒ 同上;
///   ③ 探测结果没用来翻 upscaleShrink1x ⇒ 变成"既跑 2x 超分又不加滤镜"(白花几倍时间)。
/// 端到端真跑一次很难自动化(要在界面上选文件、点开始),所以这里按本仓库既有做法,把源码里的接线钉住。
/// 真机实测(用我们自己的 ffmpeg 跑同一条滤镜串)见 `_qa\anime4k_check.py` 与 `_qa\降噪整改` 同级的记录。</summary>
public class Anime4kWiringTests
{
    [Fact]
    public void VideoService_inserts_the_shader_into_the_filter_chain()
    {
        var src = ReadFile("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains("if (anime4k1x)", src);
        Assert.Contains("preParts.Add(AlhPro.Core.Anime4k.FilterArgument());", src);
        // 必须加在**滤镜链最前**(先修复,再用户的后处理)
        int anime = src.IndexOf("preParts.Add(AlhPro.Core.Anime4k.FilterArgument());", StringComparison.Ordinal);
        int post = src.IndexOf("var postFilter = AlhPro.Core.VideoPostFilters.Build(", StringComparison.Ordinal);
        Assert.True(anime > 0 && post > anime, "Anime4K 必须插在后处理之前(先修复再锐化)");
    }

    /// <summary>**后处理的"作用面"必须按本任务真实输出高度缩放**(2026-10-16,用户反馈"后处理怎么调都没效果")。
    /// 这一条也是"漏了不提示、只是悄悄没生效"的接线:
    ///   · 不传 plannedOutH ⇒ 退回旧行为:4K 上作用面只有 1080p 的一半(实测弱约 4 dB);
    ///   · 传了别的尺寸(源尺寸/写死的 1080)⇒ 缩放系数错 = 强度照样不对。
    /// 所以 plannedOutH 必须来自 VideoEncodeGuard.PlanOutputSize(与编码预检/帧数台账同一个真实输出尺寸),
    /// 并且缩放后要留一行可追溯的日志(本仓库既有要求:不静默改画面)。</summary>
    [Fact]
    public void Post_filter_strength_scales_with_the_real_output_height()
    {
        var src = ReadFile("ImgUpscalerUI", "VideoService.cs");
        Assert.Contains(
            "AlhPro.Core.VideoPostFilters.Build(postSharpen, postClarity, postUsm, postDetail, postAa, postEdge, plannedOutH)",
            src);
        int plan = src.IndexOf("var (plannedOutW, plannedOutH) = AlhPro.Core.VideoEncodeGuard.PlanOutputSize(", StringComparison.Ordinal);
        int call = src.IndexOf("AlhPro.Core.VideoPostFilters.Build(postSharpen", StringComparison.Ordinal);
        Assert.True(plan > 0 && call > plan, "plannedOutH 必须来自 PlanOutputSize(且后处理构造在它之后)");
        Assert.Contains("作用面同比放大", src);
    }

    [Fact]
    public void Job_start_probes_and_flips_the_flags()
    {
        var src = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        // ① 选了 1x 才探;② 探过就翻成 anime4k1x + 关掉旧的 shrink1x;③ 探不过就回退
        Assert.Contains("await EngineService.EnsureAnime4kProbeAsync(", src);
        Assert.Contains("anime4k1x = true;", src);
        Assert.Contains("upscaleShrink1x = false;", src);
        Assert.Contains("anime4k1x = false;", src);
        Assert.Contains("upscaleShrink1x = true;", src);   // 回退那支
        // ④ 必须把开关传给流水线,否则前面全白做
        Assert.Contains("anime4k1x: anime4k1x,", src);
    }

    /// <summary>1x 档的界面文案必须点明 Anime4K(用户定案:整档换掉,不再是"2x 放大后缩回")。</summary>
    [Fact]
    public void One_x_radio_says_Anime4K()
    {
        var xaml = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        int at = xaml.IndexOf("x:Name=\"VScale1xRadio\"", StringComparison.Ordinal);
        Assert.True(at > 0, "XAML 里找不到 VScale1xRadio");
        var block = xaml.Substring(at, Math.Min(700, xaml.Length - at));
        Assert.Contains("Anime4K", block);
        Assert.DoesNotContain("1x 超分（2x 放大后缩回）", block);   // 旧文案不许回来
        // 【2026-09-21 用户:"提示太长了 导致界面被下移"】实测数字不再堆在这条悬停提示里
        //   (改放桌面对比图与报告)⇒ 这里改钉**对用户有用的那一条**:必须写明硬件要求与回退行为。
        Assert.Contains("Vulkan", block);
        // 【Rev11 · 2026-09-27】「现实 · 1x 修复」已下线 ⇒ 回退不再是"退回另一条菜单项",
        //   而是**内部改走"按下限倍率(2x)超分后缩回原尺寸"**,提示里必须这么写(否则用户找不到那个不存在的条目)。
        Assert.Contains("自动改为", block);
        Assert.DoesNotContain("两个条目二选一", block);   // 1x 只剩 Anime4K 一条
    }

    /// <summary>**1x 档的模型可选性**(Item 33 口径:1x 与专业版一致放开全部真实模型):
    ///   · 1x   ⇒ 判据走 Core 的 <see cref="Upscale1x.IsSelectableAt1x"/>:Anime4K 修复条目 + 所有真实模型
    ///            (Real-ESRGAN / Real-CUGAN,按各自原生倍率超分后缩回原尺寸)均可选;
    ///   · 2x+  ⇒ 放大模型全可选,1x 条目(Anime4K)置灰/隐藏;
    ///   · 切换倍率时当前选中项若不可用 ⇒ 自动切到该档"上次用的那支",并写日志(不静默)。
    /// 【为什么必须钉】判据来自 Core 唯一源(不写死 Tag 字面量),且仍不碰 Items 集合(碰集合会触发 WinRT 进程退出)。</summary>
    [Fact]
    public void One_x_only_allows_the_1x_entries_and_vice_versa()
    {
        var cs = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Contains("private void UpdateModelScaleAvailability()", cs);
        // 判据来自 Core 的唯一源(不写死 Tag 字面量):1x 走 IsSelectableAt1x,2x+ 仍隐藏 1x 条目
        Assert.Contains("AlhPro.Core.Upscale1x.Is1xEntry(", cs);
        Assert.Contains("bool usable = is1x ? AlhPro.Core.Upscale1x.IsSelectableAt1x(tag) : !is1xEntry;", cs);
        // 只置灰**已存在**的项,绝不碰集合(碰 Items 会触发 WinRT E_INVALIDARG 进程退出,踩过)
        Assert.DoesNotContain("VideoEsrganModelCombo.Items.Add(", cs);
        Assert.DoesNotContain("VideoEsrganModelCombo.Items.Remove", cs);
        Assert.DoesNotContain("VideoEsrganModelCombo.Items.IndexOf(", cs);
        // 自动切换 + 日志(不许静默改用户的选择)
        Assert.Contains("_lastUpscaleModelIndex", cs);
        Assert.Contains("_last1xModelIndex", cs);
        Assert.Contains("模型已自动从", cs);
    }

    /// <summary>1x 的「现实」条目**不是真模型**:必须把 Tag 映射成真正的权重名再下发引擎,
    /// 否则引擎会去找一个不存在的模型 —— 找不到权重时 exit=0、只出无效画面(本仓库踩过)。
    /// 【2026-10-14】那条路原来借的是自训的 `alhpro-real2x`,它已按用户要求删除 ⇒
    /// RealEngineModel 现在指官方 `realesr-animevideov3`(官方唯一带原生 2x 权重的 realesrgan 模型)。</summary>
    [Fact]
    public void Real_1x_maps_to_a_real_engine_model()
    {
        Assert.Equal("realesr-animevideov3", AlhPro.Core.Upscale1x.RealEngineModel);
        Assert.Contains("AlhPro.Core.Upscale1x.RealEngineModel", ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs"));
        // 1x 条目要能被 Core 认出来;Rev11 起「现实 · 1x 修复」已下线 ⇒ 它的 Tag 不再算 1x 可选条目
        //   (常量与回退路径仍在:Anime4K 不可用时内部就按官方 2x 权重 2x→缩回 跑)
        Assert.True(AlhPro.Core.Upscale1x.Is1xEntry("anime4k"));
        Assert.False(AlhPro.Core.Upscale1x.Is1xEntry("alhpro-real1x"));
        Assert.False(AlhPro.Core.Upscale1x.Is1xEntry("realesrgan-x4plus"));
        // 只有 Anime4K 那条走着色器(现实那条走 2x 超分再缩回)
        Assert.True(AlhPro.Core.Upscale1x.UsesAnime4kShader("anime4k"));
        Assert.False(AlhPro.Core.Upscale1x.UsesAnime4kShader("alhpro-real1x"));
    }

    /// <summary>**倍率段必须排在模型段之前**(用户 2026-09-21:"倍率放在模型上面")——
    /// 先选倍率、再看哪些模型可用,这是这次的交互用意;排反了用户会先选到不支持的模型再被改掉。</summary>
    [Fact]
    public void Scale_section_comes_before_the_model_section()
    {
        var xaml = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        int scale = xaml.IndexOf("Text=\"放大倍数\"", StringComparison.Ordinal);
        int model = xaml.IndexOf("x:Name=\"VideoModelLabel\"", StringComparison.Ordinal);
        int engine = xaml.IndexOf("Text=\"超分引擎\"", StringComparison.Ordinal);
        Assert.True(scale > 0 && model > 0 && engine > 0);
        Assert.True(scale < engine, "放大倍数应排在超分引擎之前");
        Assert.True(scale < model, "放大倍数应排在超分模型之前");
    }

    /// <summary>**下拉文案/提示必须与 Core 逐字一致**(本仓库对下拉项的既有做法:改了 Core 忘了 XAML 会立刻红)。
    /// 【自审补回 · 2026-09-21】上一轮替换契约测试时**漏了**它 —— 结果两个 1x 条目的文案只活在 XAML 里,
    ///   Core 常量(日志/摘要会引用)可能悄悄分叉 ✗。</summary>
    [Fact]
    public void One_x_item_texts_match_core_constants()
    {
        var xaml = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml");
        int combo = xaml.IndexOf("x:Name=\"VideoEsrganModelCombo\"", StringComparison.Ordinal);
        int end = xaml.IndexOf("</ComboBox>", combo, StringComparison.Ordinal);
        var dropdown = xaml.Substring(combo, end - combo);
        Assert.Contains(Anime4k.MenuText, dropdown);
        Assert.Contains(Anime4k.Tooltip, dropdown);
        // 【Rev11 · 2026-09-27 下线 / 2026-10-14 常量删除】「现实 · 1x 修复」的 Tag 不许再出现在这个下拉里。
        // 它原来的两条文案常量(RealMenuText / RealTooltip)已随这次删除一起拿掉,所以这里只钉 Tag。
        // ⚠ 不能改用"现实 · 1x 修复"字面量来做 DoesNotContain:anime4k 那条的悬停提示里**故意**保留了
        //   "原「现实 · 1x 修复」条目已于 2026-09-27 下线"这句历史说明(它在同一个下拉区间内)。
        Assert.DoesNotContain($"Tag=\"{Upscale1x.RealTag}\"", dropdown);
        // 【2026-10-14 整体删除四支自训 2x】下拉里不许再出现它们的名字(用户:"还有那几个测试的模型可以删掉了")
        // ⚠ 这一段的注释里**有意**留着"这里原本是 `alhpro-real2x` …"的删除说明(与仓库既有做法一致)⇒
        //   判禁令前必须先把注释剥掉,否则会被自己的历史说明绊倒(2026-10-14 第一次跑就是这么红的)。
        var visible = System.Text.RegularExpressions.Regex.Replace(dropdown, "<!--.*?-->", "",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.DoesNotContain("alhreal2x", visible);
        Assert.DoesNotContain("alhgame2x", visible);
        Assert.DoesNotContain("alhpro-", visible);
        // 1x 条目必须挂在这个下拉里(上一版按第一个 </ComboBox> 找锚点,插进了 waifu2x 那个下拉 ✗)
        Assert.Contains($"Tag=\"{Anime4k.ModelTag}\"", dropdown);
        // 而且不许出现在 waifu2x 的下拉里 —— 【2026-09-25】那个下拉已从视频页删除,所以直接钉"它不存在":
        // 一个不存在的容器当然也不可能夹带 1x 条目(比原来"在它的区间里搜"更强)。
        Assert.DoesNotContain("VideoWaifu2xModelCombo", xaml);
        Assert.DoesNotContain("models-cunet", xaml);
    }

    /// <summary>**1x 不再把引擎锁到 Real-ESRGAN**(Item 33 口径):
    /// 1x 档放开全部真实模型(Real-ESRGAN / Real-CUGAN 都走各自的 1x 缩回路线),
    /// 引擎由当前选中的模型/统一模型下拉决定;不再有 `_lastEngineIndexBefore1x` 强制切换/恢复逻辑。</summary>
    [Fact]
    public void One_x_no_longer_locks_the_engine_to_real_esrgan()
    {
        var cs = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Contains("AlhPro.Core.Upscale1x.IsSelectableAt1x(tag)", cs);
        Assert.DoesNotContain("_lastEngineIndexBefore1x", cs);
        Assert.DoesNotContain("VideoEngineRadios.IsEnabled = false;", cs);
        Assert.DoesNotContain("VideoEngineRadios.IsEnabled = true;", cs);
    }

    /// <summary>不支持的项直接**隐藏**(不只置灰):用户抱怨"要滚过 8 个用不了的才看到能用的"。
    /// 隐藏只改项自身的 Visibility —— 依然不碰集合(碰集合会触发 WinRT E_INVALIDARG 进程退出)。</summary>
    [Fact]
    public void Unsupported_items_are_hidden_not_just_greyed()
    {
        var cs = ReadFile("ImgUpscalerUI", "Views", "VideoView.xaml.cs");
        Assert.Contains("it.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;", cs);
        Assert.Contains("it.IsEnabled = usable;", cs);   // 双保险:即使某版本对项 Visibility 不生效,也是灰而不可选
    }

    private static string ReadFile(params string[] parts)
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
}
