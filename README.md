# ALH Pro

图片、视频、音频的本地增强工具。所有处理在本机完成,不上传文件、不收集数据,断网可用。

当前版本 **v1.5.0**。官网:https://alhpro.cn

- 下载:https://alhpro.cn/download.html
- 更新日志:https://alhpro.cn/changelog.html
- 常见问题:https://alhpro.cn/faq.html
- 开源许可清单:https://alhpro.cn/licenses.html
- 隐私政策:https://alhpro.cn/privacy.html

功能包括图片超分、AI 抠图、视频超分、视频补帧、视频去除重复帧、音频分离与增强。

## 关于「去除重复帧」

这一项是帧级去重,针对动画素材的作画节奏。

动画常用「一拍二」「一拍三」的方式作画:一个画面连续占 2 帧或 3 帧。这些重复的帧对观看没有作用,但会让补帧引擎把它们当成连续动作,插出多余的中间帧,画面反而变糊、出现抖动。ALH Pro 的做法是先把重复的保持帧删掉,还原出素材真实的内容帧率,再按内容帧率做补帧,最后按原时长输出。

所以这里的「去重」指删掉动画里重复的画面帧,与平台上判定搬运、规避重复检测的那类处理没有关系。软件不做这类判断,也没有相关功能。

三种模式:智能检测(自动估拍数)、动漫模式(指定去一拍二 / 一拍三 / 混合)、手动模式(内容帧率采样、帧差加 SSIM、重复帧检测、画面变化阈值)。只删确认为重复的作画帧,口型、眨眼、微动不删;没有重复帧的素材原样通过。

## 功能

### 图片放大

- 超分模型:Real-ESRGAN(animevideov3 / x4plus-anime / x4plus / general-x4v3 / general-wdn-x4v3)与 Real-CUGAN(保守 / 不降噪 / 强降噪三档),倍率 1x 到 4x;waifu2x 用于预处理降噪与 ONNX 稳定备选
- 降噪三档,照片模式带预处理降噪
- 后处理:去雾、减少杂色、锐化、钝化蒙版、保留细节、去模糊、边缘增强、边缘抗锯齿
- 批量处理,输出 JPG / PNG,多图自动分文件夹

### AI 抠图

- 五款免费模型:BiRefNet(完整版 / 高精度)、ISNet(精细边缘)、U²-Net(通用、轻量);全部内置于完整版安装包,无需单独下载模型包
- 前景阈值、背景阈值、边缘羽化、边缘增强、边缘清理
- 棋盘格预览透明区域,按住可对比原图

### 视频处理

- 超分:Real-ESRGAN(animevideov3 / x4plus-anime / general-x4v3 / wdn-x4v3 / x4plus)、Real-CUGAN 三档、Anime4K 1x 修复,共 9 个免费项,1x 修复到 4x
- 补帧支持 Real-RIFE v4.13、v4.6、v4.26，可以选择 2x、3x、4x、8x、12x、16x 或指定帧率。
- 去除重复帧:见上一节
- 视频降噪、后处理、光流调整、转场识别与转场阈值
- 批量管理:完成置灰、重新激活、拖拽排序、只处理选中项、完成后删除源文件
- 支持 MP4、MKV 和 H.264、H.265 编码，可选低、中、高三档画质或静音导出。

### 音频处理

- 升采样:8k / 16k / 22k / 32k 的低采样率素材补到 48kHz
- 增强:人声与伴奏分别优化后重混
- 分离:基于 Demucs,可提取人声、去人声、分离导出两轨,或按自定义组合多轨输出并单独调整音量
- 降噪三档、响度归一、低切、清晰增强,输出 WAV / FLAC / MP3,带波形预览与首尾裁剪

### 运行保障

- 按本机显存、内存、CPU 自动定档,分块与批大小自适应,处理时降低进程优先级,可设置降温休息间隔
- 启动时检测显卡。主引擎不兼容时，支持备用引擎的任务会提示是否改用 DirectML。
- 显卡驱动过旧导致硬件编码不可用时,会自动换用旧版编码器;仍不可用则在开始前说明原因并停止,默认不会静默回退 CPU 软编。确需继续可在「设置」显式开启「无硬件编码器时允许 CPU 软编导出（较慢）」(默认关闭,CPU 导出明显更慢)

## 下载

| 文件 | 大小 | 说明 |
| --- | --- | --- |
| [ALHPro_v1.5.0_Setup.exe](https://github.com/AlLHHH/ALH-Pro/releases/download/v1.5.0/ALHPro_v1.5.0_Setup.exe) | 约 1.8 GiB | 免费完整版，已内置全部免费引擎与模型 |

安装前请退出 ALH Pro，包括托盘中的程序。文件大小和 SHA-256 见 [v1.5.0 发布页](https://github.com/AlLHHH/ALH-Pro/releases/tag/v1.5.0)。

从 v1.5.0 起不再拆分“标准版 + models_v1.1.zip 模型包 + 网盘完整版”：单个完整版安装包即含全部免费模型，可直接在 GitHub Releases 下载（小于 GitHub 单附件 2 GiB 上限）。

GitHub Releases：https://github.com/AlLHHH/ALH-Pro/releases

国内镜像（百度网盘）：https://pan.baidu.com/s/1XfUXwR685bV2XgmU-dycCQ?pwd=6eym 提取码 `6eym`

GitHub 直连慢的时候，在链接前加镜像前缀：

- https://gh-proxy.com/ (即 `https://gh-proxy.com/https://github.com/...`)
- https://ghproxy.net/

安装包签名情况：当前安装包与主程序未做代码签名，首次运行时 Windows SmartScreen 会提示「更多信息 → 仍要运行」。完整版体积较大，首次打开时安全软件会完整扫描一遍，双击后短暂没有反应属于正常，扫描结束后再打开就快了。

升级只需下载新安装包覆盖安装，引擎、模型和设置都会保留。安装前请先完全退出正在运行的 ALH Pro，否则覆盖安装会跳过被占用的文件。若抠图模型文件缺失或被安全软件误删，重新运行 `ALHPro_v1.5.0_Setup.exe` 覆盖安装即可修复。

## 系统要求

- Windows 10 / 11,x64
- 无独立显卡也能用:图片放大 / 抠图 / 音频处理会自动用 CPU 处理,速度慢很多;视频补帧优先走可用的 ncnn-Vulkan 显卡主路(能跑 Vulkan 的核显也可参与),跑不通时尝试 ONNX DirectML 回退,两条路都不可用时明确失败并提示,不会静默改用 CPU 补帧
- 视频处理建议独立显卡加 16 GB 内存,临时目录预留足够空间(4K 素材建议 50 GB 以上)

显卡支持情况:

| 显卡 | 图片超分 | 视频超分 | 视频补帧 | 音频分离 | 抠图 / 去重 / 转场 / 降噪 |
| --- | --- | --- | --- | --- | --- |
| RTX 40 / 30 系 | 显卡 | 显卡 | 显卡 | 显卡 | CPU |
| RTX 50 系 | 显卡(部分组合自动换稳定引擎) | 同上 | 同上 | 显卡 | CPU |
| RTX 20 系 | 可用,视驱动可能降级 | 可用 | 显卡 | 显卡 | CPU |
| GTX 16 系 | 显卡 | 显卡 | 显卡 | 显卡 | CPU |
| GTX 10 系 | 可用,视驱动可能降级 | 可用 | 显卡 | 显卡 | CPU |
| AMD 较新独显 | 可用,视驱动可能降级 | 可用 | 可用 | 可用 | CPU |
| Intel Arc | 同上 | 同上 | 同上 | 同上 | CPU |
| 核显 / 无独显 | CPU | CPU | 视显卡/驱动支持（失败明确提示） | CPU | CPU |

抠图固定用 CPU,避免占满显卡拖慢整机。音频升采样目前也走 CPU。

视频补帧优先走 ncnn-Vulkan 显卡主路(能跑 Vulkan 的核显也可参与),该卡上跑不通时自动尝试 ONNX DirectML 回退;两条路线都不可用时会明确失败并提示,不会静默改用 CPU 补帧(CPU 补帧过慢,默认不提供)。

## 从源码构建

```
dotnet build ImgUpscalerUI/ImgUpscalerUI.csproj -c Release -p:Platform=x64
```

需要 .NET 8 SDK 与 Windows 10/11 x64。构建产物依赖程序目录下的 `engines\`(waifu2x、realesrgan、realcugan、rife、ffmpeg、rembg 等),引擎与模型不随源码提供,需自行按 `THIRD_PARTY_NOTICES.txt` 里的项目与版本获取。

## 许可

本项目本体采用 GNU 通用公共许可证第 3 版(GPL-3.0):可以自由使用、修改、再分发,也可以商用。分发时需要保留 `COPYRIGHT.txt` 的版权声明与 `LICENSE` 的许可原文;分发修改过的版本时,需要用同样的许可提供修改后的完整源码。

版权声明见 `COPYRIGHT.txt`,许可全文见 `LICENSE`,GNU 官方文本:https://www.gnu.org/licenses/gpl-3.0.html

第三方引擎与模型的许可、版本与来源见 `THIRD_PARTY_NOTICES.txt`。FFmpeg 以独立进程调用,随附构建为 GPL v3。这些组件的版权归各自作者,遵循各自许可。

## 反馈

- 官方 QQ 群:767832870
- 问题反馈:https://github.com/AlLHHH/ALH-Pro/issues

提交问题时请附上软件版本号和「导出诊断」生成的文件,定位会快很多。

## 声明

官网、GitHub Releases 与作者百度网盘镜像（提取码 `6eym`）是官方下载渠道，其它站点提供的 ALH Pro 安装包与本项目无关。

作者:AlL.H