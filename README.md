# MediaTools

[![Release](https://img.shields.io/github/v/release/OuO1107/MediaTools?include_prereleases&label=Release)](https://github.com/OuO1107/MediaTools/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6)](#系统要求)

面向 Windows 摄影与视频后期工作流的本地素材工作台（WinUI 3 / .NET 10）。把插卡收卡、横竖分类整理、剪映转达芬奇时间线、分离 LUT 调色预览、格式转换、媒体解析下载、照片拼版、批量水印与老板键集成在同一个原生桌面应用里。

## 界面预览

| 首页工作台（浅色） | 首页工作台（深色） |
| --- | --- |
| ![首页工作台浅色](docs/screenshots/home-light.png) | ![首页工作台深色](docs/screenshots/home-dark.png) |

| 媒体解析（双解析源选择） | 聚合格式转换（无损优先） |
| --- | --- |
| ![媒体解析](docs/screenshots/assetparser-light.png) | ![格式转换](docs/screenshots/convert-light.png) |

![分离 LUT 暗房预览](docs/screenshots/lut-dark.png)

## 核心功能

- **收卡台**：识别可移动存储卡后只读高速拷入，支持自定义目录模板（默认 `YYMM\YYMMDD`）与项目后缀、卷 GUID 防换卡校验，可选拷贝完成后按后缀自动归类。
- **素材整理**：支持按后缀、按方向 · 快速（读取容器元数据）与按方向 · 准确（FFmpeg 抽帧 + ONNX 方向模型，支持 DirectML 加速）。图片与 RAW 保持按后缀整理，拿不准的文件留在原地；三种模式均支持结果区一键撤销，撤销时遇冲突项逐项跳过并报告，不覆盖、不删除。
- **时间线转换**：扫描并缓存本机剪映专业版草稿，转换为达芬奇 DaVinci Resolve 可导入的 XML 与转换报告；支持读取本机兼容剪映组件处理的草稿格式，不改写原始草稿文件。
- **聚合格式转换**：支持音频（MP3 / WAV / FLAC / AAC / OGG）、视频（MKV / MP4 / MOV / WebM 换封装及音频提取）、图片（PNG / WebP / JPG）以及常见受保护音乐格式的本地原样还原；默认无损优先、原文件不动、同名自动避让。
- **媒体解析**：提供 `parse-video` 与 `flyparse` 两个解析源供手动选择，选哪个用哪个、不做自动切换。内置开源 `parse-video` 本地引擎（免账号，支持抖音、小红书、B 站、快手等 20+ 平台）并支持在外部工具页独立更新；保留 `flyparse` 通道（设置页或账号管理填写自有账号，支持微信视频号等平台）；支持多清晰度预览、多线程分片下载与历史记录。
- **分离 LUT**：将 `.cube` 3D LUT 拆解为独立的颜色与光影通道，支持 33³ → 65³ 等高精度四面体/三线性重采样，内置 Sony S-Log3 → Rec.709 / LC-709 还原曲线，配合 libmpv 与 Direct3D 11 提供暗房实时分屏/并排视频预览。
- **照片拼版**：多张照片按横向、纵向、网格或等高行自动排版，支持自定义间距、上下水印与单张体积上限，导出 JPG / PNG。
- **批量水印**：配置横图与竖图透明 PNG 水印预设，批量无损加印并自动区分横竖版，不覆盖原图。
- **老板键**：独立守护进程实现全局热键，支持键帽录制、多窗口场景绑定与退出自动恢复。
- **AI 访问与配置管理**：可选开启本地 MCP stdio 服务开放 9 项业务工具供 AI 客户端调用；支持单 JSON 配置文件导出、校验导入与一键回滚。

## 安装与更新

### 下载安装

前往 [GitHub Releases](https://github.com/OuO1107/MediaTools/releases) 下载最新版本：

- **安装版（推荐）**：下载 `MediaTools-Setup-<版本>-win-x64.exe`，双击向导安装，自动创建快捷方式与卸载入口。
- **便携版**：下载 `MediaTools-<版本>-win-x64.zip`，解压到普通 Windows 目录后双击 `素材工作台.exe` 启动。

首次运行会自动检查 `.NET 10` 与 `Windows App Runtime 2.7 (x64)`；如本机缺少，经确认后会从微软官方下载、校验 SHA-256 并自动安装。

### 应用内更新

在「设置 → 应用更新」可切换 **正式版** 或 **尝鲜版** 通道，支持启动时自动检查、下载校验与静默替换更新。外部工具缓存独立存放在 `%LOCALAPPDATA%\MediaTools\Dependencies`，升级主程序后自动复用，无需重复下载。

## 系统要求

- **操作系统**：Windows 10（1809 / Build 17763 及以上）或 Windows 11，64 位（x64）
- **运行库**：.NET 10 Runtime、Windows App Runtime 2.7（首次启动自动引导补齐）
- **外部工具（按需）**：收卡、按后缀整理、照片拼版、批量水印、内置 `parse-video` 本地解析均开箱可用；音视频转码与抽帧（FFmpeg / ffprobe）、准确模式方向识别（方向模型 + ONNX Runtime DirectML）、LUT 实时视频预览（libmpv）可在「设置 → 外部工具」按需单项下载或指定已有目录。

## 使用要点

- **文件安全**：收卡全程源卡只读，格式转换与批量水印均输出新文件不改原件，整理撤销遇到原位冲突只跳过不覆盖。
- **媒体解析选源**：在「媒体解析」页直接切换 `parse-video` / `flyparse`。`parse-video` 走本地二进制，无需账号，不支持微信视频号（解析微信视频号链接时会提示切换 `flyparse`）；`flyparse` 需在「账号管理」或「设置」中填入自己的账号，凭据通过 Windows DPAPI 仅在本机加密保存。
- **独立更新解析器**：`parse-video` 与 FFmpeg、MPV 等工具共用同一套管理机制，可在「设置 → 外部工具」单独检查更新、下载或指定新版本目录。
- **普通目录与托盘**：便携版请解压到普通用户目录（避开低完整性沙箱目录），以免系统拒绝注册托盘图标。开启「关闭窗口时退到托盘」后，双击托盘图标可恢复窗口，老板键可持续在后台生效。

## 常见问题

**1. 选 `parse-video` 解析微信视频号失败怎么办？**
`parse-video` 上游不支持微信视频号，页面会直接提示。请在媒体解析页把解析源手动切到 `flyparse`，并在设置或账号管理里填写自己的 `flyparse` 账号。

**2. 某些功能提示缺少 FFmpeg、方向模型或 MPV 怎么办？**
程序默认不在后台偷偷下载大体积依赖。打开「设置 → 外部工具」，按提示单项点击「下载」，或点「选文件夹」复用本机已有的工具目录；校验通过后即可生效。

**3. 剪映草稿能识别但无法读取新版本加密格式怎么办？**
时间线转换会通过隔离子进程调用本机已安装剪映的兼容组件读取草稿。请确认本机剪映目录完整，或在时间线页手动指定草稿目录。

**4. 软件更新后会丢失设置、预设或已下载的工具吗？**
不会。配置、水印预设和外部工具缓存在用户本地数据目录，与安装目录分离；也可在「设置 → 配置备份与恢复」随时导出单个 JSON 备份。

**5. 关闭主窗口后程序还在后台运行？**
这是为了配合老板键和托盘快速唤起。如需点击关闭直接退出，在「设置 → 通用与托盘」关闭「关闭窗口时退到托盘」即可。

## 从源码构建

需要 Windows x64、.NET 10 SDK、PowerShell 7、Windows App SDK 构建工具、Rust stable `x86_64-pc-windows-msvc` 工具链、Visual Studio Build Tools 2022 x64 C++ 链接器与 Windows SDK：

```powershell
# 构建解决方案
dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 --nologo -v minimal

# 运行完整自测
./scripts/selftest.ps1 -Tier full

# 可选：从上游源码编译内置 parse-video.exe（需要 Go）
./tools/build_parse_video.ps1

# 打包安装程序与更新载荷 ZIP（输出到 dist/）
./tools/package_studio_installer.ps1
```

## 开源协议

本项目基于 [MIT License](LICENSE) 开源（Copyright © 2026 OuO1107）。

随需下载或运行时调用的第三方工具与库（如 FFmpeg、libmpv、方向识别模型、ONNX Runtime 等）各自遵循其原始开源协议，不包含在仓库源码 MIT 授权的替代范围内。

## 致谢

MediaTools 的实现离不开以下优秀的开源项目与工具，在此向所有作者与维护者致谢：

| 项目 | 作者 / 组织 | 协议 | 用途说明 |
| --- | --- | --- | --- |
| [Rust](https://www.rust-lang.org/) | Rust Project | MIT / Apache-2.0 | LUT 图像后端引擎的稳定版 MSVC x64 工具链 |
| [Rayon](https://github.com/rayon-rs/rayon) | rayon-rs | MIT / Apache-2.0 | LUT 图像解码、像素处理与 PNG 编码的多核并行 |
| [serde / serde_json](https://github.com/serde-rs/serde) | serde-rs | MIT / Apache-2.0 | C# 与 Rust 统一后端接口的版本化 JSON 调度 |
| [quick-xml](https://github.com/tafia/quick-xml) | tafia / quick-xml | MIT | 更新订阅源的 XML 解析 |
| [regex](https://github.com/rust-lang/regex) | Rust Project | MIT / Apache-2.0 | 版本和发布页文本匹配 |
| [sha2](https://github.com/RustCrypto/hashes) | RustCrypto | MIT / Apache-2.0 | 入库文件和更新包的 SHA-256 完整性校验 |
| [windows-rs](https://github.com/microsoft/windows-rs) | Microsoft | MIT / Apache-2.0 | Rust 后端调用 Windows Imaging Component 编解码接口 |
| [parse-video](https://github.com/wujunwei928/parse-video) | wujunwei928 | MIT | 内置本地多平台媒体解析引擎（媒体解析页 `parse-video` 源） |
| [mpv](https://github.com/mpv-player/mpv) & [mpv-winbuild](https://github.com/zhongfly/mpv-winbuild) | mpv-player / zhongfly | LGPL-2.1+ / MIT | 分离 LUT 实时视频预览使用的 libmpv（zhongfly LGPL 构建包） |
| [FFmpeg](https://ffmpeg.org/) & [codexffmpeg](https://github.com/GyanD/codexffmpeg) | FFmpeg / GyanD | GPL / LGPL | 音视频格式转换、抽帧与元数据/时间码探测（FFmpeg / ffprobe） |
| [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) | Ruslan-B | MIT | 完整包进程内 FFmpeg 原生互操作绑定 |
| [deep-image-orientation-detection](https://github.com/duartebarbosadev/deep-image-orientation-detection) | duartebarbosadev | MIT | 素材整理准确模式图像方向识别 ONNX 模型（v2） |
| [ONNX Runtime / DirectML](https://github.com/microsoft/onnxruntime) | Microsoft | MIT | 本地方向识别模型推理与 DirectML GPU 加速 |
| [jianying-tool](https://pypi.org/project/jianying-tool/) | lhwget | Apache-2.0 | 剪映专业版草稿结构解析与原生组件兼容读取参考 |
| [pyJianYingDraft](https://github.com/GuanYixuan/pyJianYingDraft) / [aoguai/pyJianYingDraft](https://github.com/aoguai/pyJianYingDraft) | GuanYixuan / aoguai | Apache-2.0 | 剪映草稿时间线字段与双入口兼容调用参考 |
| [Unlock Music](https://git.unlock-music.dev/um/cli) | Unlock Music | MIT | 本地常见受保护音频格式原样还原原理参考 |
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | Microsoft | MIT | 原生 Windows 10/11 桌面界面框架 |
| [Win2D](https://github.com/microsoft/Win2D) | Microsoft | MIT | 硬件加速 2D 矢量与动效绘制 |
| [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) | Amer Koleci | MIT | Direct3D 11 实时 3D LUT GPU 渲染绑定（`Vortice.Direct3D11` / `Vortice.D3DCompiler`） |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress) | Adam Hathcock | MIT | 外部工具 `.7z` 等归档解压与校验 |
| [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon) | HavenDV | MIT | WinUI 3 系统托盘图标与菜单支持 |
| xiaxia-motion-library | 夏夏的AI灵感 | [MIT](THIRD_PARTY_LICENSES/xiaxia-motion-library-LICENSE.txt) | 伸缩标签式导航与重力回弹按压动效设计参考 |
| [.NET Runtime & Libraries](https://github.com/dotnet/runtime) | Microsoft / .NET Foundation | MIT | 运行时与 `ProtectedData` / `System.Management` 等基础库 |
| [Model Context Protocol](https://modelcontextprotocol.io/) | Anthropic / MCP Community | MIT | 本地 AI 客户端 stdio 工具接入协议规范 |
| [flyparse](https://parse.flyinglife.cn/) | FlyingLife | 第三方服务 | 媒体解析页可选云端解析通道（由用户自备账号使用） |
