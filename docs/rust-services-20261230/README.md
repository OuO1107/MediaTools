# 服务层盘点和生产基线

发布结果、生产播放全序列和复核脚本见 [v1.0.138 交付记录](FINAL.md)。本页是派单前测量，管道分段实验仅用于隔离读取开销。最终播放器对照直接消费 PlayAsync 交付帧。

2026-12-30 18:12 UTC+8，MT-RUST-SVC-20261230。办公室 Windows x64，Rust 主分支 OuO1107/onnx-rust-20261230，v1.0.137 对照 b994c4a。以下为派工前实测。构建目录的 6 个应用 DLL 均回读到 1.0.137+b994c4a。

## 服务清单

按 git ls-files 枚举 winui/src 的 232 个 C# 文件。Services 104、Shared 7、WinUI 107、Windows 11、BossKeyAgent 2、DecryptWorker 1。下列目录相对 winui/src/MediaTools.*。同一个目录中可能既有已迁算子、待迁业务，也有保留的 UI 类型和平台接口。

| 区域 | 生产入口和仍在 C# 的职责 | 现有原生部分或边界 |
|---|---|---|
| 入库 | WinUI/Ingest 的 CardIngestService、Batch、路径模板、后缀、最终位置、任务队列、复制重试、清单恢复。Services/Ingest 的文件身份、源与副本核验、整理记录 | Windows 设备通知及页面展示接缝。真卡写盘策略遵从项目决定 |
| 播放器 | Services/Lut 的 MpvSoftwarePlayer、MpvRuntimeProbe、LutVideoPreview、LutAudioPreview、缓冲与帧调度。Pages/LutSplitPage 的热实例、播放时钟和回退 | libmpv、FFmpeg、waveOut、UI 发布、取消与帧借用边界 |
| 设置 | WinUI/Settings 的 JsonSettingsStore、WinUiSettings、SettingsService、迁移、备份恢复、启动设置、工具路径与规范化。Shared/Settings 的配置类型 | WinUI 字体、调色板和启动项系统调用。旧版字段、扩展字段、并发保存和隔离根必须兼容 |
| 更新 | Services/Updates 的 SemVersion、通道与间隔、发布源解析、包与摘要校验、下载和安装状态。WinUI/StudioUpdateCoordinator | 保留 HTTP 注入、代理、宿主安装租约、安装脚本与退出回调 |
| 整理 | Services/Sorter 的分类及计划、文件安全、迁移、清单事务、移动、方向写回、回滚、撤销、缓存、投票、并发池和冲突裁决 | 枚举、探测、抽帧、ORT 会话已迁。Orientation 仍有随包 FFmpeg 库路径，Gpu 有设备与解码选择 |
| LUT 运算 | Services/Lut 的 CUBE 解析、内置表、拆分、重采样、导出复读、映射、目录缓存、D3D11 和 CPU 实时预览 | 原生 lut.preview.batch 负责静态像素批处理。WinUI 负责页面输入和位图发布 |
| 配图 | Services/PhotoLayout、Watermark 的布局引擎、状态、批次、路径、预设、输出计划与发布 | 原生导出、叠印和缩略图。Windows/PhotoLayout、Watermark 涉及 WIC 与资源交接 |
| 格式 | Services/FormatConvert 的格式目录、历史、目标路径、音视频探测、计划、任务生命周期 | 图片已接 image.convert.batch。音视频转码本体待决。加密音乐保护处理不参与迁移或验证 |
| 素材解析 | Services/AssetParser 的链接、双源响应、下载队列、历史、缩略图缓存、账户存储。WinUI/Pages 的队列协调 | 外部 CLI、HTTP、系统凭据保护及 UI。只测本地模拟数据 |
| 时间线 | Services/Resolve 的明文发现、缓存、读取、转换、XML 输出修补，Pages/Stage4Waveform 的波形 | 上期仅测速。DecryptWorker 与加密草稿链路另计 |
| 公共服务 | Shared 的 AppPaths、LocalJsonCache、AppLog、FaultBoundary、ExternalProcessRunner、ToolLocator，Services/MediaDependencies 的依赖查找、包校验与安装 | 注意 Shared 无 Services 引用，不能反向引入。日志与故障边界要能覆盖原生库缺失 |
| 自动化与任务 | WinUI/Mcp 的协议、工具目录、工具执行与文件任务，StudioTaskHub 等协调器 | WinUI 事件、窗口、通知、托盘、任务状态绑定、MCP 传输和页面导航为接缝。Services/Native 为唯一共享派发层 |
| 老板键 | Windows/BossKey*、BossKeyAgent 的协议、偏好、会话、控制器、守护消息循环 | 待决。Windows 句柄、提权、计划任务、跨进程通信和窗口恢复 |

## 三项待决数据

每场景三次独立 Release 进程，按列取中位。占比在单轮内相除再取中位，分母为各自场景的墙钟耗时。不同场景不相加。原始记录在 baseline.zip 的 final137 目录。

| 项目 | 实测 | 判断供派单方选择 |
|---|---|---|
| 转码 | FormatConversionService.ConvertAsync，5 秒 1080p30 FFV1 转 H.264 MP4，1166.15 ms，FFmpeg 1070.71 ms，ffprobe 65.76 ms，两个子进程合占 97.39%。60 秒 1080p60 H.264 换 MKV，396.07 ms，外部占 91.75%。两路 UsedTranscode 均与预期一致 | 建议保留 FFmpeg 编解码器，迁移计划、参数、进度、取消和发布。计时用进程句柄的 Windows 起止时间，含子进程启动和 I/O |
| BossKey | BossKeyWire 真实本机命名管道，空绑定 ping/status，预热一轮后 1000 轮 124.74 ms，协议和读写占 99.11%，BossKeySession.Status 合计 0.764 ms | 建议保留独立 Windows 守护。两端同进程，平台替身拒绝热键和窗口操作。未计提权、真实热键响应、窗口隐藏和恢复 |
| DecryptWorker | 真实子进程启动到管道连接 49.51 ms，关闭空管道后退出共 56.10 ms，连接前占空载生命周期 87.96%，三次退出码 0 | 建议保留独立进程隔离。仅测进程与 IPC，无业务请求，加载组件及实际处理的占比未知 |

其他生产基线。Sha256IngestVerifier.VerifyAsync 核对 16,496,160 字节文件及副本为 209.32 ms。JsonSettingsStore 保存、加载并回读主题 100 次为 1477.17 ms。SemVersion 解析并比较预发行号 10,000 次为 41.36 ms。仅覆盖各自入口。

## 播放实测与修复

从合成库 large_1080p60_60s.mp4 和 large_4k_30s.mp4 各取前 10 秒视频流，去音轨，原尺寸播放到媒体时间 6 秒。mpv 调用 MpvSoftwarePlayer，硬解回读 d3d11va-copy。FFmpeg 调用 LutVideoPreview.PlayAsync。加 LUT 组再走 LutFrameRenderer.RenderAsync、warm-grade.cube、默认设置、D3D11-GPU。不计 UI 位图写入和音频。速度为首末交付帧的媒体时间差除以到达时间差。首帧启动时间单独记录。mpv 的 time-pos 取样是属性查询，短窗口的比值会略高于 1。

| 场景 | 137 帧/秒 | 137 倍速 | 限制管道单次读取后帧/秒 | 修后倍速 |
|---|---:|---:|---:|---:|
| mpv 1080p60 加 LUT | 59.51 | 1.0330 | — | — |
| mpv 4K30 原帧 / 加 LUT | 30.26 / 29.73 | 1.0266 / 1.0259 | — | — |
| FFmpeg 1080p60 原帧 / 加 LUT | 60.04 / 57.70 | 1.0006 / 1.0006 | 60.04 / 57.69 | 1.0006 / 1.0005 |
| FFmpeg 4K30 原帧 / 加 LUT | 25.38 / 21.64 | 0.8460 / 0.7463 | 30.01 / 28.51 | 1.0002 / 1.0002 |

在 FFmpeg 4K 备用路径复现慢放。取同一段 120 帧，无节拍上限，解码到空设备 256.85 fps，转 RGBA 148.83 fps，PAM 输出到空设备 72.90 fps，Python 1 MiB 读取管道 47.54 fps。再固定同一个 .NET 生产 ReadFrame，整帧请求 23.92 fps，限制单次 1 MiB 达 45.28 fps，64 KiB 达 45.29 fps。每组均输出 3,981,312,000 字节 RGBA。修复在读取阶段按 1 MiB 分段，保留原尺寸和目标帧率，另跑散列验证前后 120/120 帧逐帧 SHA-256 相同。4K 加 LUT 仍有丢帧，三轮分别 10、9、8 帧。未复现默认 mpv 的持续慢放，未确认主人反馈时的后端、画幅、音频和显示环境。

Release x64 构建 0 警告 0 错误，scripts/selftest.ps1 -Tier fast -Module lut 三套 229、209、31 项通过，证据 st-1230181019-1df9。以上为局部回归。

## 复核

将 [baseline.zip](baseline.zip) 解压到单独目录，执行 `python -X utf8 summary.py <解压目录>`。压缩包 SHA-256 为 fe58712b5844901d8e5719954a2ebc17c04dcd3d4cb2917f746248c72e5afea4。原件位于 D:/muse/perf-test-lib/_perf/rust-svc-20261230。final137、player137、pipe137b、stages137.json、fix1 分别为服务、播放器、管道、分阶段和修后数据。before.json 与 after.json 是单独的逐帧校验轮。计时轮未计算逐帧哈希。

Bench.csproj 引用 Release 的程序集，设置部分沿用 WatermarkLogicSelfTest 的生产源文件链接方式。对照可用 -p:AppBin 指向 137 程序集目录。run.py 接受合成库根、输出目录名和 --bench 指定的 Bench.exe，--only 选择场景。根内 tools 放 FFmpeg 和 ffprobe 的专用副本 svc137ffmpeg.exe、svc137ffprobe.exe 及 libmpv-2.dll，baseline/decrypt-worker 放 137 的独立子程序。input 放上述两段无声样本 p60.mp4、p30.mp4，原片 large_1080p60_60s.mp4、warm-grade.cube、5 秒 testsrc2 1920×1080 30 fps FFV1 的 synthetic.mkv 与副本 ingest-copy.mkv。stages.py 接受合成库根和输出 JSON 名。
