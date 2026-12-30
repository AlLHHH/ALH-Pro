# ALH Pro

本地运行的图片、视频、音频增强工具。图片超分、AI 抠图、视频超分与补帧、视频去除重复帧、音频升采样与分离。

所有处理在本机完成，不上传文件、不收集数据。界面为中文。

当前版本 **v1.5.3**。官网 https://alhpro.cn ｜ 常见问题 https://alhpro.cn/faq.html ｜ 更新日志 https://alhpro.cn/changelog.html

版权声明见 `COPYRIGHT.txt`，许可全文见 `LICENSE`（GNU GPL v3），第三方组件许可见 `THIRD_PARTY_NOTICES.txt`。

## 功能

### 图片

- 超分：Real-ESRGAN（animevideov3 / x4plus-anime / x4plus / general-x4v3 / general-wdn-x4v3）与 Real-CUGAN（保守 / 不降噪 / 强降噪三档），倍率 1x 到 4x；waifu2x 用于预处理降噪与 ONNX 稳定备选
- 画质增强：去雾、减少杂色、锐化、钝化蒙版、保留细节、去模糊、边缘增强、边缘抗锯齿
- 抠图：五款免费模型 —— BiRefNet（完整版 / 高精度）、ISNet（精细边缘）、U²-Net（通用 / 轻量），支持批量、多图自动分文件夹

### 视频

**运动模糊**可单独开启，也可与去重、补帧和超分叠加。快速 ALH Frame 使用 CPU，高质量 RIFE 需要支持 DirectML 的显卡。默认关闭，首次开启的模糊率为 55%，融合效果为 80%。 频繁切换窗口的录屏建议开启转场识别。

预览和正式导出默认优先使用内存处理。支持的去重、RIFE 补帧、Real-ESRGAN 和 Real-CUGAN 超分直接向编码器传递画面，无需保存逐帧图片。最终视频会在输出目录暂存，校验后再改名。预览片、缩略图、日志和设备检测文件仍会写入磁盘。

兼容模式、缺少运行库、模型版本不匹配或内存预算不足时可能使用原来的文件流程，具体原因见诊断日志。选择 WDN 等只有 4 倍权重的模型时，2 倍输出仍需先放大 4 倍再缩回。希望缩短处理时间时可优先试用支持原生 2 倍的 animevideov3。

- 超分：9 个免费项 —— Real-ESRGAN（animevideov3 / x4plus-anime / general-x4v3 / wdn-x4v3 / x4plus）、Real-CUGAN（保守 / 不降噪 / 强降噪）、Anime4K 1x 修复；支持 1x 修复到 4x
- 补帧：Real-RIFE，模型 v4.13（默认）、v4.6（备用）、v4.26，支持 2x / 3x / 4x / 8x / 12x / 16x 与指定帧率
- 去除重复帧：见下一节
- 后处理、光流调整、转场识别与转场阈值、静音导出
- 批量管理：完成置灰、重新激活、删除、拖拽排序、只处理选中、完成后删除源文件

### 音频

- 升采样：8k / 16k / 22k / 32k 的素材补到 48kHz（LavaSR）
- 增强：人声与伴奏分别优化后重混，分柔和、标准、强力三档
- 分离：基于 Demucs `htdemucs_ft_vocals`，可提取人声、去人声、分离导出两轨，或按自定义组合多轨输出并单独调整音量
- 降噪三档、响度归一、低切、清晰增强、输出 WAV / FLAC / MP3，带波形预览与首尾裁剪

### 运行保障

按本机显存、内存、CPU 自动定档，分块与批大小自适应，处理时降低进程优先级，可设置休息间隔。引擎在这张显卡上跑不起来时会换稳定路线或旧版编码器，并在开始前说明原因；无可用硬件编码器时默认停止、不静默回退 CPU 软编（可在「设置」显式开启「无硬件编码器时允许 CPU 软编导出（较慢）」，默认关闭，CPU 导出明显更慢）。

## 去除重复帧

这一项针对动画的作画节奏，做的是帧级去重。

动画常用一拍二、一拍三的方式作画：一个画面连续占 2 帧或 3 帧。这些重复的保持帧对观看没有作用，却会让补帧引擎当成连续动作，插出多余的中间帧，画面发糊、抖动。软件先把重复的保持帧删掉，算出素材真实的内容帧率，再按内容帧率补帧，最后按原时长输出。

所以这里的去重是删掉动画里重复的画面帧，与平台上判定搬运、规避重复检测那类处理无关，软件也没有这类功能。

三种模式：智能检测（自动估拍数，均衡、激进、保守三档）、动漫模式（去一拍二、一拍三、混合）、手动模式（内容帧率采样、帧差加 SSIM、重复帧检测、画面变化阈值）。只删确认为重复的作画帧，口型、眨眼、微动不删；没有重复帧的素材原样通过。

只勾去重、不勾补帧时，输出帧率等于素材的内容帧率，时长不变。

## 快速开始

1. 安装后打开程序，左侧选择功能页，添加素材，调整参数，点开始处理。
2. 动漫素材的常用组合是：启用去除重复帧（智能检测或动漫模式），再补帧（Real-RIFE v4.13）。

v1.5.3 只需下载一个完整版安装包 `ALHPro_v1.5.3_Setup.exe`，内置全部免费引擎与模型。可从 [GitHub Releases](https://github.com/AlLHHH/ALH-Pro/releases) 下载，并按发布页提供的文件大小和 SHA-256 校验。

安装包未做代码签名，首次运行时 Windows SmartScreen 会提示，点「更多信息」再点「仍要运行」。完整版体积较大，首次打开时安全软件会完整扫描一遍，双击后短暂没有反应属于正常。

升级直接覆盖安装，引擎、模型和设置都会保留。安装前请先完全退出 ALH Pro（含托盘图标），否则覆盖安装会跳过被占用的文件。

## 引擎与模型

**安装包已内置全部免费引擎与模型，无需单独下载模型包。** 发布版自带以下目录：

```
程序目录\engines\waifu2x\        (models-cunet；降噪/Vulkan 探测)
程序目录\engines\realesrgan\     (2026 重编引擎 + 5 组 ncnn 权重 + ONNX 稳定路线)
程序目录\engines\realcugan\      (2026 重编引擎 + models-se 三档 2x/3x/4x)
程序目录\engines\rife\           (2026 重编引擎 + v4.13/v4.6/v4.26 + rife49.onnx)
程序目录\engines\rembg\          (birefnet / birefnet-lite / isnet-general-use / u2net / u2netp)
程序目录\engines\demucs\         (htdemucs_ft_vocals.onnx)
程序目录\engines\lavasr\         (backbone.onnx + spec_head.onnx)
程序目录\engines\ffmpeg\ / ffmpeg8\ / ffmpeg61\  (三支 FFmpeg，覆盖新老显卡驱动硬编)
```

### 抠图模型缺失怎么办

抠图模型（`birefnet-lite.onnx`、`birefnet.onnx`、`isnet-general-use.onnx`、`u2net.onnx`、`u2netp.onnx`）已内置在安装包中，正常情况下不需要手动放置。若文件缺失或被安全软件隔离/误删，请重新运行 `ALHPro_v1.5.3_Setup.exe` 覆盖安装修复（不会丢失设置与输出文件）；若确认被安全软件隔离，请先从隔离区恢复或将程序目录加入信任后再覆盖安装。装好后打开 AI 抠图页，顶部不再出现「未找到抠图模型」的提示即为正常。

### 显卡说明

软件启动时检测显卡。有可用独立显卡时走显卡加速；主引擎不兼容时，支持备用引擎的任务会提示是否改用 DirectML。备用引擎的速度可能较慢。驱动过旧导致硬件编码不可用时，会换用旧版编码器；仍无可用硬件编码器时默认停止并说明原因，不静默回退 CPU 软编。确需继续可在「设置」显式开启「无硬件编码器时允许 CPU 软编导出（较慢）」（默认关闭，CPU 导出明显更慢）。

图片页有 Real-ESRGAN 与 Real-CUGAN 两种算法；视频页超分有 Real-ESRGAN、Real-CUGAN 与 Anime4K；补帧下拉含 v4.13、v4.6、v4.26 三支模型。

无独立显卡时，图片放大 / 抠图 / 音频处理可用 CPU(速度慢很多)；视频补帧优先走可用的 ncnn-Vulkan 显卡主路(核显按驱动支持参与)，跑不通时尝试 ONNX DirectML 回退，均不可用时明确失败并提示，不会静默改用 CPU 补帧。抠图固定用 CPU，音频升采样也走 CPU。

## 构建

```
dotnet build ImgUpscalerUI.csproj -c Release -p:Platform=x64
```

需要 .NET 8 SDK 与 Windows 10/11 x64，产物自包含（含 Windows App SDK）。

## 许可与第三方组件

本软件本体采用 GNU GPL v3。可以使用、修改、再分发，也可以商用；再分发时保留版权声明与 GPL-3.0 原文，分发修改过的版本时用同样的许可提供修改后的完整源码。

FFmpeg 以独立子进程方式调用，未链接。随附构建与源码见 https://ffmpeg.org/download.html

Real-CUGAN 的权重与 ncnn 移植层均为 MIT 许可（权重 © 2022 bilibili，ncnn 移植 © 2019 nihui），许可原文见 `licenses\`。

其余组件（waifu2x-ncnn-vulkan、Real-ESRGAN-ncnn-vulkan、RIFE-ncnn-vulkan、U²-Net、ISNet、BiRefNet、rembg、HT-Demucs、LavaSR、ONNX Runtime、Windows App SDK、.NET）的许可与来源见 `THIRD_PARTY_NOTICES.txt`。

## 反馈

官方 QQ 群：767832870

问题反馈：https://github.com/AlLHHH/ALH-Pro/issues

提交问题时附上软件版本号与「导出诊断」生成的文件，定位会快很多。

作者：AlL.H
