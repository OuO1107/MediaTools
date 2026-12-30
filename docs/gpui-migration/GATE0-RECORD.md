# GPUI 阶段 0 · 办公室真机记录

2026-12-31，上海时间 05:00 开始，最后一个播放进程 05:24:58 结束。工单 MT-GPUI-GATE0-20261231，基准 OuO1107/gpui-gate0-20261231 @ f3a79b4594954c2a4f62e74edf58f35a250c1c38。

**阶段 0 未通过。首版优先选修复拖动计时器重入后的 GPUI Fast，当前 0.1.25 只作开发候选。** 两版中只有 Fast 在普通嵌套消息循环里退出正常。进入移动循环后，两版都能触发 App 重复可变借用崩溃。修复版仍须重跑计时器、双屏实拖、系统吸附及中文输入法，暂缓按 PLAN §7.1 放行阶段 2。

**播放器保留按预览区物理像素出图的 RenderImage 方案。** 4K30 片在 1600×900 分屏交付 1800/1800。按两张 4K 位图交付时，同片短测比 WinUI 少 44/120 帧，60 秒只交付 449/1800。1080p60 即使缩到 1600×900，分屏仍缺 1088/3600 帧。下一步优先验证 D3D11 LUT，再按相同位图尺寸比较。

## 一、试验环境与证据

- Windows 10 Pro 22H2，19045.6466，i9-10900K（20 逻辑处理器），RTX 3060，驱动 32.0.16.1088。Win32 独立桌面 CreateDesktopW，真实 HWND、D3D 渲染和 WASAPI。所有记录在隔离桌面采集，实际主屏输入、屏幕扫描输出和人工观感未测。
- Win32 EnumDisplayMonitors 和 SM_CMONITORS 均为 1，3840×2160，144 DPI。系统另列 GameViewer 虚拟适配器，测试桌面只能寻址一块屏。整个测试使用本机现有显示设置。
- 探针及原始证据根目录 `D:\muse\gpui-gate-probe\`，以下路径均相对此处。Rust 1.101.0 x86_64-pc-windows-msvc，Release opt-level 2。gpui-kit 1.2.0 源码 D:\muse\gpui-component-src @ 78400abe61c5f116812c42730c133fc54e721a98，Cargo.lock 固定依赖。两个引擎都只从 gpui_kit 导入，运行时读取 GPUI_FAST。
- 构建窗口用 `cargo build --release --locked --bin window`，默认 official → gpui-kit/gpui-pre。另加 `--no-default-features --features fast` 切到 gpui-kit/gpui-fast。保留 official.exe 和 fast.exe。播放用同一 Fast 开关及 `--bin play`。官方首轮离线缺 libloading，次轮 InputState.value 多传参数，第三轮修正后成功。Fast、播放各首轮成功。见 build-official-1..3.log、build-fast-1.log、build-play-1.log。

## 二、窗口与 #5334

同一份 src/bin/window.rs，输入框持有焦点，50 ms 一次异步更新。desktop.py 为两个引擎各开三个独立进程，按 PID 找窗口。原始证据在 results/{official,fast}-{basic,all,timer}/ 下，controller.jsonl 记录 PID、DPI、几何、可见性和退出码，app.log 记录 GPUI 读数及崩溃堆栈。basic 下留有 ready、pinyin、chars、resized 四张 PNG。

| 动作和检查方法 | 官方 gpui 0.3.0 | gpui-fast 0.1.25 |
|---|---|---|
| 跨显示器拖动 | 未测，单屏 | 未测，同左 |
| 贴边吸附 | 未测，投递 Win+左/右后矩形未变 | 未测，同左 |
| 左右半屏几何变化，进入/退出移动循环并用 SetWindowPos 交替 8 次 | 未崩，左右边界为 0、1920 | 未崩，同左 |
| 窗口缩放，最大化/还原 4 轮，移动循环内 80 次改位置和尺寸 | 未崩，最后 1584×768 | 未崩，同左 |
| 中文输入法，布局 0x08040804，投递 zhongwen 和空格 | 未完成选词，只得到拉丁字母和空格 | 同左 |
| 补测 WM_CHAR 直接送入“中文测试” | 未崩，状态和截图均有中文 | 未崩，同左 |
| 150% 缩放 | 未崩，GetDpiForWindow=144，GPUI=1.5，截图 150% | 未崩，同左 |
| cx.hide()，等待 400 ms 后读 IsWindowVisible | 失败，仍为 1，未崩 | 失败，仍为 1，未崩 |
| Win32 ShowWindowAsync 隐藏再恢复 | 可见性 1→0→1，未崩 | 可见性 1→0→1，未崩 |
| all，鼠标按下回调中嵌套派发窗口消息 350 ms | 崩溃 0xc0000409 | 回调返回，退出 0 |
| timer，先送 WM_ENTERSIZEMOVE 启动引擎计时器，按下回调中只派发 WM_TIMER | 崩溃 0xc0000409 | 崩溃 0xc0000409 |

两版 basic 均退出 0。投递 Win+方向键前后窗口矩形均为 (1162,542)–(2746,1310)。手动摆放半屏只覆盖位置和尺寸消息。拼音投递缺少候选窗与提交过程。隐藏覆盖窗口本身，托盘图标和菜单未测，Windows 隐藏应走 Win32。

### 崩溃原文

[上游 #5334](https://github.com/longbridge/gpui-kit/issues/5334) 的 Windows 输入分派重入风险在构造试验中可复现。触发点是探针的异步更新与输入回调重叠，普通缩放时未出现。真实跨屏、吸附是否触发该路径仍待验证。以下摘自三份 app.log，完整回溯保留在原目录。

**official-all**

```text
thread 'main' (51388) panicked at src\bin\window.rs:47:25:
called `Result::unwrap()` on an `Err` value: RefCell already borrowed: attempted mutable App borrow at src\bin\window.rs:47:25; existing mutable borrow group began at C:\Users\Administrator\.cargo\registry\src\index.crates.io-1949cf8c6b5b557f\gpui-0.3.0\src\window.rs:2586:22
```

**official-timer**

```text
thread 'main' (45732) panicked at src\bin\window.rs:47:25:
called `Result::unwrap()` on an `Err` value: RefCell already borrowed: attempted mutable App borrow at src\bin\window.rs:47:25; existing mutable borrow group began at C:\Users\Administrator\.cargo\registry\src\index.crates.io-1949cf8c6b5b557f\gpui-0.3.0\src\window.rs:2586:22
```

**fast-timer**

```text
thread 'main' (67236) panicked at src\bin\window.rs:47:25:
called `Result::unwrap()` on an `Err` value: RefCell already borrowed: attempted mutable App borrow at src\bin\window.rs:47:25; existing mutable borrow group began at C:\Users\Administrator\.cargo\registry\src\index.crates.io-1949cf8c6b5b557f\gpui-fast-0.1.25\src\fast\misc\reentrant_window.rs:298:25
```

## 三、libmpv + CPU LUT + RenderImage

### 输入和步骤

1. 从现行 perf-test-lib 取带运动图案与帧号的 H.264 验收片。1080p 用 SorterInput/videos/large/large_1080p60_60s.mp4，4K 用 _perf/rust-tail-20261230/av/silent-audio.mkv（原版 4 秒，直接用于短测）。FFmpeg 复制视频码流，前者换为双声道静音，后者连续复用 15 遍，输出 fhd60s.mkv、4k60s.mkv。ffprobe 确认 60.000 秒、1920×1080 60 fps 3600 视频包和 3840×2160 30 fps 1800 视频包，两者均有 48 kHz 双声道 PCM。素材是既有测试库合成片，未覆盖实拍相机视频。
2. src/backend.rs 加载发布包 v139/rust_lut_backend.dll，校验 ABI=2。player.mpv.open 指向本机锁定的 2026-12-21-af4a2cd749 版 libmpv-2.dll。日志实读 d3d11va-copy、wasapi。播放器线程按 wait → render(requireUpdate) → mt_backend_copy_frame 读取 RGBA。使用 v139 同一张 warm-grade.cube（33³，域 0–1），mt_backend_render_lut_rgba 强度 1、flags=1 输出预乘 BGRA。短测首像素 RGBA [130,24,255,255]，成片 BGRA [248,26,139,255]。
3. src/bin/play.rs 单画面只画成片。分屏从同一次取帧生成原图 BGRA 和成片两张完整 RenderImage，左右各裁一半。单槽保留最新帧，替换时 window.drop_image。窗口画布 1066.67×600 逻辑像素，实测 1.5 倍。按 PLAN §5.4 先用 1600×900 位图，再用源尺寸位图测传输和处理代价，画布大小固定。每个条件冷开独立进程跑一遍，播放中 PrintWindow 截一次，含截屏成本。
4. playback.py 串行启动，按 EOF 结束。每个结果目录有 app.log、controller.jsonl、window.png、frames.csv、paints.csv、resources.csv。verify.py 校核帧号、签名、覆盖、采样及退出码。9 个播放进程均退出 0，均读到 EOF，解码丢帧计数均为 0。

| 实载文件或原始输入 | SHA-256 |
|---|---|
| rust_lut_backend.dll | 9E948F343CAC3BD236F57CBC88EECAD19CCD8212031E5CDF030693576530B964 |
| libmpv-2.dll，与 ExternalTools.json 的 fileSha256 相同 | 71569A78353098046AA1C4682AB0D538621A7438D0A931C017CBFF5D05DD8052 |
| warm-grade.cube | FE21EC095624A26683E3FC0A540FD052564012F8E01A44CDF971315DC42842B3 |
| large_1080p60_60s.mp4 | 72578DD7CD883EE76DE7786F4DF40ECFF754CC9E1A565A6680D3EB5D73F823D4 |
| silent-audio.mkv | 9549F470A0CECDB97D0D7D7C7253C740450981E0D5A493FC7B6D90F483109B04 |

### 交付与丢帧

交付以 GPUI 画布 paint_image 成功返回的不同序号计，分屏两张均成功才计一次。缺帧 = 片源帧数 − 交付。槽丢为其中被新帧覆盖的数量。mpv 列为 frame-drop-count 原始累计值。每组 mpv 计数加探针生成数都比片源多 1，日志各有首尾各一次同采样重绘，具体偏差原因未确认，两个口径独立列出，避免重复累加。

video-pts 属性返回 unknown。探针对取帧像素分散采样约 8192 点，连续相同签名跳过，首尾重绘也按此规则处理。4K 预览分屏的 1800 条签名核对为 120 个互异值按序重复 15 遍。交付数衡量窗口绘制提交，物理屏幕刷新、逐帧完整像素哈希和音画同步未测。

| results 子目录 | 源 / 单路位图宽 | 交付 / 应交 | 缺帧 | 缺帧率 | mpv | 槽丢 | 首末交付间隔 ms | LUT 中位 ms¹ |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| fhd-single | 1080p60 / 1600 单 | 2920 / 3600 | 680 | 18.89% | 679 | 2 | 60035 | 17.12 |
| fhd-split | 1080p60 / 1600 分 | 2512 / 3600 | 1088 | 30.22% | 1089 | 0 | 60021 | 18.01 |
| 4k-single | 4K30 / 1600 单 | 1797 / 1800 | 3 | 0.17% | 4 | 0 | 59996 | 17.95 |
| 4k-split | 4K30 / 1600 分 | 1800 / 1800 | 0 | 0.00% | 1 | 0 | 59955 | 17.23 |
| fhd-native-single | 1080p60 / 1920 单 | 1904 / 3600 | 1696 | 47.11% | 1695 | 2 | 60051 | 26.85 |
| fhd-native-split | 1080p60 / 1920 分 | 1764 / 3600 | 1836 | 51.00% | 1836 | 1 | 60014 | 25.87 |
| 4k-native-single | 4K30 / 3840 单 | 525 / 1800 | 1275 | 70.83% | 1276 | 0 | 60270 | 99.95 |
| 4k-native | 4K30 / 3840 分 | 449 / 1800 | 1351 | 75.06% | 1352 | 0 | 60364 | 104.57 |
| baseline（4 秒） | 4K30 / 3840 分 | 35 / 120 | 85 | 70.83% | 86 | 0 | 4272 | 96.28 |

¹ 去掉首帧，取每次 CPU LUT 调用耗时的中位数。60 fps 每帧只有 16.67 ms，1080p 两档预览的 LUT 单项都已超时。4K 原尺寸分屏除了 LUT 的 104.57 ms，取帧段中位 10.11 ms（含属性、分配），生成原图段 15.65 ms（含签名）。此组单槽覆盖为 0，耗时集中在交给 UI 之前。

### 与 WinUI v1.0.139 对照

[原报告第 2 节](../rust-tail-20261230/FINAL.md) 和 verification.zip 中的 window-v139/result.json 记录同一 4 秒片、两张 3840×2160 位图、静音声卡时钟下，FFmpeg + D3D11 LUT + WinUI 提交 79/120，丢 41（34.17%）。本次 baseline 的 libmpv + CPU LUT + Fast 提交 35/120，缺 85（70.83%），**少交付 44 帧，缺帧率高 36.67 个百分点**。按 mpv 原始输出丢帧读数为 86，比旧通道计数多 45。两次解码、时钟、LUT 实现和窗口布局均有差异，差值只能评价整条实现。1600×900 连播的结果另列，不能用它替代双 4K 位图对照。

### 进程内存和显存曲线

首张有效帧开始每秒用 GetProcessMemoryInfo、IDXGIAdapter3::QueryVideoMemoryInfo 采样。下表每格为工作集 / 进程本地显存，单位 MiB，取一位小数。峰值按两项各自的 1 秒样本取最大。完整曲线含私有提交和非本地显存，在各目录 resources.csv，60 秒组各 61 点，短片 5 点。

| results 子目录 | 0 s | 10 s | 20 s | 30 s | 40 s | 50 s | 60 s | 峰值 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| fhd-single | 152.2/119.3 | 203.4/137.3 | 200.0/137.3 | 204.1/137.3 | 204.3/137.3 | 204.1/137.3 | 203.6/137.3 | 204.7/137.3 |
| fhd-split | 153.0/119.3 | 217.7/149.0 | 214.1/149.0 | 214.6/149.0 | 220.3/149.0 | 209.6/149.0 | 217.9/149.0 | 220.9/149.0 |
| 4k-single | 302.3/378.9 | 373.2/396.9 | 371.7/396.9 | 373.9/396.9 | 375.7/396.9 | 372.7/396.9 | 324.8/396.9 | 378.8/396.9 |
| 4k-split | 302.4/378.9 | 385.4/408.6 | 385.0/408.6 | 386.7/408.6 | 385.6/408.6 | 385.9/408.6 | 333.5/408.6 | 398.2/408.6 |
| fhd-native-single | 150.7/119.3 | 195.1/141.5 | 195.8/141.5 | 203.8/141.5 | 200.2/141.5 | 196.1/141.5 | 196.4/141.5 | 204.4/141.5 |
| fhd-native-split | 151.7/119.3 | 211.0/157.5 | 225.3/157.5 | 229.3/157.5 | 214.0/157.5 | 225.9/157.5 | 213.3/157.5 | 230.2/157.5 |
| 4k-native-single | 344.5/378.9 | 469.1/448.9 | 441.8/448.9 | 460.0/448.9 | 444.9/448.9 | 446.6/448.9 | 435.7/448.9 | 471.6/448.9 |
| 4k-native | 346.0/378.9 | 505.3/512.6 | 507.2/512.6 | 509.3/512.6 | 504.2/512.6 | 507.9/512.6 | 500.4/512.6 | 524.8/512.6 |

短片 baseline 在 0 至 4 秒依次为 309.1/378.9、471.3/512.6、472.6/512.6、473.1/512.6、454.5/512.6，峰值 473.1/512.6。八组长测的本地显存从第 10 秒到第 60 秒各采样点读数稳定，覆盖时长仅 1 分钟。
