# MediaTools v1.0.139 尝鲜版交付

MT-RUST-TAIL-20261230 · 2026-12-31 00:42 UTC+8 · 办公室 RTX 3060

已从 Rust 主分支 OuO1107/onnx-rust-20261230 的 73df8c6 直接提交并推送。v1.0.138 安装版准确模式实测命中 DirectML。4K 加 LUT 起播跳帧在 FFmpeg 三轮为 0、0、0，mpv 输出为 1、1、1。三轮原始序列各 120/120 帧与 v138 一致。**带声卡时钟的 WinUI 双 4K 位图窗口仍有整段掉帧，v139 丢 41/120，v138 丢 49/120。** 主人桌面验收待办。[GitHub 尝鲜版](https://github.com/OuO1107/MediaTools/releases/tag/v1.0.139)

[原始记录 verification.zip](verification.zip) 共 95 项，2,043,903 字节，SHA-256 为 093e6f9c152b2a6ce8a5151fb1aeb7055a8d52a7374d64cff0841160f617231b。下文的记录路径均在此包内。summary.json 是汇总，analyze.py 按旧版归档及新旧实载模块核验。原始合成片、工具和安装包只记录哈希。

## 1. v138 成品准确模式

00:02 至 00:03，改播放器前先核对 v1.0.138 的发布 ZIP。GitHub 摘要和本地 ZIP 均为 272c635c0acb8d7e323394bca911140788986187ad3a4025b686e700933319a9。默认安装目录 %LOCALAPPDATA%\Programs\MediaTools 下对应的 97 个文件与 ZIP 逐字节相同。程序版本为 1.0.138+e2a19efedb623cea3398c760d28f6e23260bcd23。见 dml/github.json、dml/manifest.json、dml/run.py。

探针从安装目录加载成品程序集，按应用启动方式初始化 Windows App Runtime 和 XAML，调用公开 SorterService.Scan，OrientationMode=1。两次均用隔离目录中的 6 份合成视频副本和同一套 Tools，模型路径留空，运行库走默认发现。扫描前的模块快照中只有引导库和 XAML，扫描后自动载入 Windows App Runtime 2.7.2.0 下的 onnxruntime.dll。GPU 组另载入 DirectML.dll。显卡为 NVIDIA GeForce RTX 3060，驱动 610.88，device_id=0。见 dml/Program.cs 和两组 scan.json 的 before、after、模块哈希与路径。

| 成品和设置 | ORT model_run | DmlExecutionProvider 节点事件 | CPUExecutionProvider 节点事件 | 扫描结果 |
|---|---:|---:|---:|---|
| v138 默认安装版，DirectML 开 | 19 | 19 | 0 | 6/6 同 CPU |
| v138 默认安装版，DirectML 关 | 19 | 0 | 8132 | 6/6 同旧版归档共有字段 |
| v139 最终 ZIP 解包，DirectML 开 | 19 | 19 | 0 | 6/6 同 v138 CPU |

GPU 的 19 个 Node 事件全部为 DmlFusedNode_0_0_kernel_time，逐条检查 args.provider，未见 CPU 回退。融合节点数和 CPU 分立算子数口径不同。每片均用 3 帧，1 个横向、5 个待复核。两版 DirectML 与本次 CPU 对照逐片 16 项相同，包括方向、置信度、复核原因、旋转建议及核验帧数。旧版归档仅含其中 14 项。比较范围为 Scan 输出，未对模型原始浮点张量做位级比较。

原始 ORT profile、日志、扫描输出在 dml/dml、dml/cpu、zip139 各自的 onnx-*.json、log.txt、scan.json。v139 追加验证初次把应用放在测试根目录内，被 AppPaths 隔离保护拒绝，见 zip-directml/log.txt。改用两个同级目录后通过，见 probe139.py、zip139.log。全程使用成品的方向识别实现。

## 2. 4K 加 LUT

### 处理和代价

- FFmpeg 在首帧交付期间允许预解下一帧，保护该帧直至消费者取走，再对齐连续播放时钟。无音频时短暂抖动最多等至下一帧的绝对截止点，持续过载仍可丢旧帧。关闭和取帧会唤醒等待者。页面在首帧发布后启动音频，有音频时以音频时钟为准。见 rust/lut-backend/src/operations/player/video.rs 第 173、813、848 行和 LutSplitPage.xaml.cs 第 1281 行。
- mpv 冷开文件时暂停加载，宿主在首帧后再次请求渲染时恢复，显式暂停或恢复优先。MpvSoftwarePlayer.GetDropCounts 直接读 frame-drop-count、decoder-frame-drop-count，缺属性记未知。页面暂停或播完写 LUT.MPV 日志。见 mpv.rs 第 530 行、MpvSoftwarePlayer.cs 第 173 行、LutSplitPage.xaml.cs 第 1197 行。
- D3D11 在 Dispatch、CopyResource、Flush 后、Map 前执行 CPU 原图转换，让 GPU 工作和原图转换重叠。CPU 回退和基础色表路径也产出原图。见 D3D11LutRenderer.cs 第 231 行、LutFrameRenderer.cs 第 194 行。仍有全帧传输和同步回读。异步双缓冲需额外持有帧、处理末帧排空和取消，直接呈现需改动页面位图和对比图交付，本轮选用单帧内重叠。
- 冷启动仍对第一张真实画面初始化设备、着色器并自检。未额外用空帧预热。旧对照预热另耗 554.5–566.3 ms，仍丢 4、14、2 帧。当前做法保留了起播画面，FFmpeg 加 LUT 的首末帧间隔增加 299.83 ms，含打开和收尾的总时间中位从 4334.64 到 4600.62 ms。mpv 加 LUT 的总时间从 4771.53 到 4930.89 ms。

### 服务入口复测

沿用 [v138 播放报告](../rust-services-20261230/FINAL.md) 的工具、warm-grade.cube 和 3840×2160、30 fps、120 帧无声片。先核 measurements/files.json 的四项哈希。两版均取发布 ZIP，每轮独立进程，交错 A/B、B/A、A/B。LUT 使用默认设置和 D3D11-GPU，mpv 实载 d3d11va-copy。首末到达间隔计时，交付帧率等于帧间隔数除以时间，倍速等于媒体时间增量除以时间。每列独立取三轮中位，含首帧渲染。原记录为 measurements/v138-*-1..3.json、v139-*-1..3.json 共 24 份，另见 timing.log、harness、bench.py 和 prepare.py。

| 路径 | v138 原报告 fps | 本次 v138 → v139 fps | 倍速 | 首末间隔 ms |
|---|---:|---:|---:|---:|
| FFmpeg 原帧 | 30.173 | 30.186 → 30.179 | 1.0063 → 1.0060 | 3942.18 → 3943.19 |
| FFmpeg 加 LUT | 27.387 | 27.399 → 28.055 | 1.0064 → 0.9353 | 3941.78 → 4241.61 |
| mpv 原帧 | 30.648 | 30.622 → 30.223 | 1.0300 → 0.9989 | 3722.88 → 3970.52 |
| mpv 加 LUT | 29.599 | 29.602 → 29.424 | 1.0402 → 0.9725 | 3715.95 → 4078.35 |

| 路径 | v138 起播三轮 | v139 起播三轮 | v138 整段三轮 | v139 整段三轮 |
|---|---|---|---|---|
| FFmpeg 原帧 | 0/0/0 | 0/0/0 | 0/0/0 | 0/0/0 |
| FFmpeg 加 LUT | 10/10/11 | 0/0/0 | 10/21/11 | 0/1/0 |
| mpv 原帧，输出 | 7/7/7 | 1/1/1 | 7/7/7 | 1/1/1 |
| mpv 加 LUT，输出 | 10/10/10 | 1/1/1 | 10/10/10 | 1/1/1 |

FFmpeg 起播按第 0 帧到下一次交付的时间戳缺口计，整段看 DroppedByChannel，所有 DroppedByAudioCatchUp 为 0。旧报告 FFmpeg 加 LUT 整段为 10/11/11。本次第二轮 v138 的稳态渲染中位升到 29.49 ms，v139 为 26.30 ms，后者在 1133 到 1200 ms 之间丢 1 帧。mpv 在第二次渲染后和 EOF 分别采原生累计值，v138 探针经原 ReadProperty 读相同属性。解码计数全为 0。mpv 的 time-pos 是属性采样，v139 每轮 121 次渲染回调可能含重绘，独立掉帧数取自 mpv。

FFmpeg 加 LUT 首帧 RenderAsync 中位 366.66 → 302.81 ms，后续帧各轮中位再取中位为 22.62 → 19.16 ms。mpv 分别为 113.25 → 107.45、16.93 → 12.10 ms。从第二次交付开始算到末帧，v139 两路分别为 29.995 和 30.078 fps。上表全段速度保留冷启动代价。

### 逐帧一致性

- 旧报告归档 release/zip-player.json 为基准。沿用 Sequence 的 320×180 两帧迭代器预跑。正式播放期间仅持有 FFmpeg 交付的 RGBA，结束后计算 SHA-256。v139 三轮含打开的播放时间为 4278、4317、4360 ms，各轮 120/120，时间戳 0 至 3967 ms，帧号、时间戳、尺寸、每帧 33,177,600 字节及 SHA-256 全部相同。每轮租还 120/120、未还 0、重复归还 0、掉帧 0。
- 新旧 ZIP 另在首轮对上述每张保留帧计算 D3D11 原图 BGRA 和 LUT 后 BGRA，两列各 120/120 一致。见 measurements/v138-seq1.json、v139-seq1.json 的 OriginalSha 和 PreviewSha，后两轮只核原始序列。首轮旧版补测遇到原探针 30 秒超时，已将离线渲染和哈希阶段单设 3 分钟，实时播放仍限 30 秒。见 seq138.log、sequence139.log、harness/Program.cs。mpv 未做全序列像素哈希。

### WinUI 和声卡补测

同片封装 4 秒 48 kHz 双声道 16 位静音 PCM，使用成品 LutVideoPreview、LutFrameRenderer、LutSplitPage.PublishPixels、LutAudioPreview 和实际 waveOut 设备。新旧夹具均在首帧提交后启动声音，v138 原页面的音频启动顺序与夹具有差异。隔离桌面的 WinUI 窗口将原图和结果写入两个 4K WriteableBitmap，每版各一轮。见 av/window.py、window-v138 和 window-v139 下的 result.json 与 window.png。截图为窗口内容末帧回读。

| 版本 | 起始时间戳 ms | 提交 / 生成 | 通道丢帧 | 音频追赶丢帧 | 声卡位置样本 | 提交时视频时间减声卡时间中位 |
|---|---|---:|---:|---:|---:|---:|
| v138 | 0、300、367、433 | 71/120 | 49 | 0 | 65 | −73 ms |
| v139 | 0、33、67、100 | 79/120 | 41 | 0 | 71 | −77 ms |

两轮各提交 768,000 字节 PCM。v139 从 100 到 167 ms 已有缺帧，后续渲染中位 21.46 ms，双位图写入中位 17.25 ms，30 fps 每帧只有 33.33 ms。独立的无窗口位图测试丢帧 33 → 31，见 av/v138.json 和 av/v139.json。此项只覆盖成品方法和隔离 WinUI 宿主，完整 LUT 页面交互、主人桌面实际刷新、全屏、可听音频同步、mpv 有声播放及其他分辨率待验。声卡时间差是提交时采样，屏幕实际显示延迟未测。

## 3. 构建、自测及发布回读

Release x64 0 警告、0 错误。Rust 单测 169 通过、0 失败、0 忽略。首轮全量在旧调用文本断言处失败，改成检查共用输入、两级强度 1 和后端标签后，第二轮 scripts/selftest.ps1 -Tier full 的 21 个调用全部通过。LUT 三组 229、210、31 项，含新增 350 ms 首帧阻塞后连续交付测试和原慢消费、取消、租约检查。MEDIATOOLS_TEST_PLAINTEXT_ONLY=1 下 3 条 SKIP 记录涉及加密音乐、加密草稿、解密进程超时、真实草稿及本机组件发现。见 final-build.log、test.log、full.log、full2.log。历史数据覆盖以套件内隔离夹具为限，用户原库升级待验。

2026-12-31 00:39:43 UTC+8 发布。轻量标签 v1.0.139 直接指向 commit c9578036e27473501b200cb802d992a1bcf8e71c，与 targetCommitish、程序版本和发布时 Rust 分支一致。4 个代码和测试提交的作者与提交人均为 OuO1107。证据随后在同一分支单独提交。远端 main 仍为 9a9338df18880855ee1262945e685ff3d8e2fafb，Latest 仍为 v1.0.134。isPrerelease=true，isDraft=false，isLatest=false。发布说明回读与 notes.md 一致，无异常控制字符。

| GitHub 资产，均 uploaded | 字节 | SHA-256 |
|---|---:|---|
| MediaTools-1.0.139-win-x64.zip | 21,325,148 | d178ec80defd20f44b8474b0029128dfb89104a835a4b52091043ace07f094ed |
| MediaTools-Setup-1.0.139-win-x64.exe | 21,659,136 | ac4d498bc83c0b04ca20d8ae46f85ce561d21002cf4902ee6b9d63775d04a890 |
| SHA256SUMS.txt | 202 | cc40c92621225fd6ea71a8161e3cbe1538acf06dd89ba0dd9c17015c201db08c |

名称、字节与 GitHub digest 全部匹配。ZIP 内 97 个文件与发布目录逐个一致，6 个程序集含版本和完整提交号，Rust DLL 与 Release 输出一致。安装器内嵌 ZIP 与单独更新包逐字节相同。安装器实际升级和回滚待验。见 installer、artifacts.json、release.py、github.json、github-list.json、refs.txt、tag-check.txt。
