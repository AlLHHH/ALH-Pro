# ALH Pro

[![Release](https://img.shields.io/github/v/release/AlLHHH/ALH-Pro?label=最新版本&color=2563eb)](https://github.com/AlLHHH/ALH-Pro/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/AlLHHH/ALH-Pro/total?label=总下载量&color=16a34a)](https://github.com/AlLHHH/ALH-Pro/releases)
[![License](https://img.shields.io/github/license/AlLHHH/ALH-Pro?label=开源许可&color=0f766e)](LICENSE)
[![Platform](https://img.shields.io/badge/平台-Windows%2010%2F11%20x64-0284c7)](#系统要求)

图片、视频、音频的本地 AI 增强工具。所有处理均在本机完成，不上传文件、不收集数据，断网可用。

当前版本 **v1.5.3** ｜ [官网](https://alhpro.cn) · [下载页](https://alhpro.cn/download.html) · [更新日志](https://alhpro.cn/changelog.html) · [常见问题](https://alhpro.cn/faq.html) · [开源许可清单](https://alhpro.cn/licenses.html) · [隐私政策](https://alhpro.cn/privacy.html)

主要功能覆盖 **图片超分**、**AI 抠图**、**视频超分**、**视频补帧**、**视频去除重复帧**、**音频升采样 / 增强 / 分离**。

---

## 核心功能

### 图片放大

- **超分模型**：Real-ESRGAN（`animevideov3` / `x4plus-anime` / `x4plus` / `general-x4v3` / `general-wdn-x4v3`）与 Real-CUGAN（保守 / 不降噪 / 强降噪三档），支持 1x 到 4x；waifu2x 用于预处理降噪与 ONNX 稳定备选。
- **降噪与画质增强**：降噪三档（照片模式带预处理降噪），支持去雾、减少杂色、锐化、钝化蒙版、保留细节、去模糊、边缘增强、边缘抗锯齿。
- **批量处理**：支持 JPG / PNG 输出、拖拽导入与多图自动分文件夹。

### AI 抠图

- **五款内置免费模型**：BiRefNet（完整版 / 高精度）、ISNet（精细边缘）、U²-Net（通用 / 轻量），全部内置于完整版安装包，无需额外下载模型包。
- **精细控制**：前景阈值、背景阈值、边缘羽化、边缘增强、边缘清理。
- **交互预览**：棋盘格预览透明区域，按住即可对比原图。

### 视频处理

- **运动模糊**可单独开启，也可与去重、补帧和超分叠加。快速 ALH Frame 使用 CPU，高质量 RIFE 需要支持 DirectML 的显卡。默认关闭，首次开启的模糊率为 55%，融合效果为 80%。 [使用说明](ImgUpscalerUI/MotionBlur/README.md)
- **内存零落盘三段并行管线（v1.5.0+）**：支持的去重、RIFE 补帧、Real-ESRGAN 与 Real-CUGAN 超分可直接在内存中完成「解码 → 推理 → 编码」三段并行处理、帧缓冲池复用与全显卡分块并发自适应，避免海量中间帧落盘并按需回收 Vulkan 显存池；需要兼容处理时自动切换文件流程。
- **视频超分**：9 个免费模型项 —— Real-ESRGAN（`animevideov3` / `x4plus-anime` / `general-x4v3` / `wdn-x4v3` / `x4plus`）、Real-CUGAN 三档、Anime4K 1x 修复，支持 1x 修复到 4x。
- **视频补帧**：支持 Real-RIFE v4.13（默认）、v4.6、v4.26，支持 **2x、3x、4x、8x、12x、16x 或指定帧率**；含低占用滚动微窗、光流调整、转场识别与转场阈值。
- **去除重复帧**：支持单独去重或去重后补帧，详解见下文[「关于去除重复帧」](#关于去除重复帧)。
- **对比预览与导出**：原片 / 效果 / 上下 / 左右分屏对比预览；支持 MP4、MKV 与 H.264、H.265 编码，可选低、中、高三档画质或静音导出。
- **批量管理**：完成置灰、重新激活、拖拽排序、只处理选中项、完成后删除源文件。

### 音频处理

- **AI 升采样（LavaSR）**：将 8k / 16k / 22k / 32k 低采样率素材补齐至 48kHz。
- **音质增强**：人声与伴奏分别优化后重混。
- **多轨分离（Demucs）**：基于 `htdemucs_ft_vocals`，支持提取人声、去人声、分离导出两轨，或按自定义组合多轨输出并单独调整音量。
- **后处理与编辑**：降噪三档、响度归一、低切、清晰增强，支持 WAV / FLAC / MP3 导出，带波形预览与首尾裁剪。

### 运行保障

- 按本机显存、内存与 CPU 自动定档，分块与批大小自适应；处理时自动降低进程优先级，支持设置降温休息间隔。
- 启动时自动检测显卡与引擎；主引擎不兼容时，支持备用引擎的任务会提示是否改用 DirectML。
- 显卡驱动过旧导致新版硬件编码不可用时，会自动换用旧版编码器；仍不可用则在开始前说明原因并停止，默认不静默回退 CPU 软编。确需继续时可在「设置」显式开启「无硬件编码器时允许 CPU 软编导出（较慢）」（默认关闭，CPU 导出明显更慢）。

---

## 关于「去除重复帧」

这一项是帧级去重，针对动画素材的作画节奏。

动画常用「一拍二」「一拍三」的方式作画：同一个画面连续占 2 帧或 3 帧。这些重复的帧对观看没有作用，但会让补帧引擎把它们当成连续动作，插出多余的中间帧，画面反而变糊、出现抖动。ALH Pro 的做法是先把重复的保持帧删掉，还原出素材真实的内容帧率，再按内容帧率做补帧，最后按原时长输出。

因此这里的「去重」仅指删掉动画里重复的画面帧，与平台上判定搬运、规避重复检测的那类处理没有关系。软件不做这类判断，也没有相关功能。

提供三种模式：**智能检测**（自动估拍数）、**动漫模式**（指定去一拍二 / 一拍三 / 混合）、**手动模式**（内容帧率采样、帧差加 SSIM、重复帧检测、画面变化阈值）。只删确认为重复的作画帧，口型、眨眼、微动不删；没有重复帧的素材原样通过。

---

## 下载与安装

| 文件 | 大小 | 说明 |
| --- | --- | --- |
| [ALHPro_v1.5.3_Setup.exe](https://github.com/AlLHHH/ALH-Pro/releases/download/v1.5.3/ALHPro_v1.5.3_Setup.exe) | 约 1.80 GiB | 免费完整版，已内置全部免费引擎与模型 |

文件精确字节数与 SHA-256 校验值见 [v1.5.3 发布页](https://github.com/AlLHHH/ALH-Pro/releases/tag/v1.5.3)。

> 从 v1.5.0 起不再拆分「标准版 + `models_v1.1.zip` 模型包 + 网盘完整版」：单个完整版安装包即含全部免费模型，可直接在 GitHub Releases 下载。

### 官方下载渠道

- **官网**：<https://alhpro.cn/download.html>
- **GitHub Releases**：<https://github.com/AlLHHH/ALH-Pro/releases>
- **国内镜像（百度网盘）**：[点击下载](https://pan.baidu.com/s/1XfUXwR685bV2XgmU-dycCQ?pwd=6eym)（提取码：`6eym`）

GitHub 直连较慢时，可在下载链接前加镜像前缀：

- `https://gh-proxy.com/`（例：`https://gh-proxy.com/https://github.com/...`）
- `https://ghproxy.net/`

### 安装与升级说明

- **升级覆盖安装**：直接运行新版本安装包覆盖安装即可，引擎、模型、设置与预设均会保留。**安装前请先完全退出正在运行的 ALH Pro（含系统托盘图标）**，否则覆盖安装会跳过被占用的文件。
- **签名与安全软件提示**：当前安装包与主程序未做商业代码签名，首次运行时 Windows SmartScreen 会提示「更多信息 → 仍要运行」。完整版体积较大，首次启动时安全软件完整扫描可能导致短暂无响应，等待扫描结束即可恢复正常。
- **抠图模型缺失修复**：若抠图模型缺失或被安全软件误删，从隔离区恢复或信任程序目录后，重新运行 `ALHPro_v1.5.3_Setup.exe` 覆盖安装即可修复。

---

## 系统要求

- **操作系统**：Windows 10（2004 及以上）/ Windows 11，64 位（x64）
- **显卡与内存**：视频处理建议配备独立显卡及 16 GB 以上内存，临时目录预留足够空间（4K 素材建议 50 GB 以上）
- **无独立显卡场景**：图片放大 / 抠图 / 音频处理会自动使用 CPU（速度明显较慢）；视频补帧优先走可用的 ncnn-Vulkan 显卡主路（能跑 Vulkan 的核显也可参与），跑不通时尝试 ONNX DirectML 回退，两条路都不可用时明确失败并提示，不会静默改用 CPU 补帧。

### 显卡支持情况

| 显卡 | 图片超分 | 视频超分 | 视频补帧 | 音频分离 | 抠图 / 去重 / 转场 / 降噪 |
| --- | --- | --- | --- | --- | --- |
| RTX 40 / 30 系 | 显卡 | 显卡 | 显卡 | 显卡 | CPU |
| RTX 50 系 | 显卡（部分组合自动换稳定引擎） | 同上 | 同上 | 显卡 | CPU |
| RTX 20 系 | 可用，视驱动可能降级 | 可用 | 显卡 | 显卡 | CPU |
| GTX 16 系 | 显卡 | 显卡 | 显卡 | 显卡 | CPU |
| GTX 10 系 | 可用，视驱动可能降级 | 可用 | 显卡 | 显卡 | CPU |
| AMD 较新独显 | 可用，视驱动可能降级 | 可用 | 可用 | 可用 | CPU |
| Intel Arc | 同上 | 同上 | 同上 | 同上 | CPU |
| 核显 / 无独显 | CPU | CPU | 视显卡/驱动支持（失败明确提示） | CPU | CPU |

> 抠图固定使用 CPU，避免占满显卡拖慢整机；音频升采样目前同样运行在 CPU。
>
> 视频补帧优先走 ncnn-Vulkan 显卡主路（能跑 Vulkan 的核显也可参与），该卡上跑不通时自动尝试 ONNX DirectML 回退；两条路线都不可用时会明确失败并提示，不会静默改用 CPU 补帧（CPU 补帧过慢，默认不提供）。

---

## 仓库结构与从源码构建

```text
ALH-Pro/
├── ALHPro.sln             # 总解决方案文件
├── ImgUpscalerUI/         # WinUI 3 桌面端主程序
├── AlhPro.Core/           # 纯逻辑核心库（无 WinUI 依赖）
├── AlhPro.Tests/          # xUnit 单元测试与契约测试
├── assets/                # 应用图标、作者头像与 VC++ 运行时依赖
├── licenses/              # 随包第三方开源许可原文与权重校验记录
├── tools/engine-build/    # Real-ESRGAN ncnn-vulkan 重编脚本（含 50 系修复）
├── 启动诊断/               # 用户侧只读启动问题一键收集脚本
└── ad/ · hint/            # 应用内提示与推广卡片公开数据源
```

### 环境要求

- Windows 10 / 11 x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### 构建与测试

```powershell
# 构建 WinUI 3 主程序（Release x64）
dotnet build ImgUpscalerUI/ImgUpscalerUI.csproj -c Release -p:Platform=x64

# 运行核心库与契约单元测试
dotnet test AlhPro.Tests/AlhPro.Tests.csproj -c Release
```

构建产物运行时依赖程序目录下的 `engines\`（waifu2x、Real-ESRGAN、Real-CUGAN、RIFE、FFmpeg、rembg、Demucs、LavaSR 等）。第三方引擎二进制与模型权重体积较大，不随源码仓库提供，请按 [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt) 中的上游项目与版本自行获取，或直接安装官方完整版后替换主程序文件。

---

## 开源许可

本项目本体采用 **GNU 通用公共许可证第 3 版（GPL-3.0）**：可以自由使用、修改、再分发，也可以商用。分发时须保留 [COPYRIGHT.txt](COPYRIGHT.txt) 中的版权声明与 [LICENSE](LICENSE) 许可原文；分发目标码（无论是否修改）均须按 GPL-3.0 第 6 条提供对应源码，分发修改版另遵第 5 条以同样许可提供修改后的完整源码。

- 版权声明：[COPYRIGHT.txt](COPYRIGHT.txt)
- 许可全文：[LICENSE](LICENSE) · [GNU 官方文本](https://www.gnu.org/licenses/gpl-3.0.html)
- 详细声明（免责 / 赞助 / 广告 / 版权）：[声明.md](声明.md)
- 第三方组件与模型许可：[THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt) · [licenses/](licenses/README.md)

FFmpeg 以独立进程方式调用，随附构建为 GPL v3。所有第三方引擎与模型的版权归各自作者所有，遵循其各自开源许可。

---

## 问题反馈

- **官方 QQ 群**：`767832870`
- **GitHub Issues**：[提交问题或建议](https://github.com/AlLHHH/ALH-Pro/issues/new/choose)

提交问题时，请附上**软件版本号**与主界面左下角「导出诊断包」生成的压缩包；如果软件无法启动，可运行仓库内 [启动诊断/启动问题诊断.bat](启动诊断/启动问题诊断.bat) 收集只读诊断包后一并附上，定位会快很多。

## 官方渠道声明

[官网](https://alhpro.cn)、[GitHub Releases](https://github.com/AlLHHH/ALH-Pro/releases) 与作者百度网盘镜像（提取码 `6eym`）是本项目仅有的官方下载渠道，其它站点提供的 ALH Pro 安装包与本项目无关。

作者：**AlL.H**
