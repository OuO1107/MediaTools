# GPUI 阶段 0 · 办公室真机记录

2026-12-31，上海时间。工单 MT-GPUI-GATE0-20261231，基准 OuO1107/gpui-gate0-20261231 @ 22dfae6210d9cdf35de4a8d17d252f6352ff6425。本轮按主指示重测 GPU LUT 播放链路，修正探针自身的重入借用并重跑窗口压力测试，重写本记录。

**结论先行：**

- **播放链路：GPU LUT 消除了 CPU LUT 通道的瓶颈。** 探针 DLL 只有 CPU 导出，因此按 v1.0.139 的 `D3D11LutRenderer.cs` 在探针里等价实现了 D3D11 compute shader LUT（RTX 3060，feature level 11.0，cs_5_0）；首帧 230400 个像素与 CPU DLL 逐字节一致（diff_bytes=0，max_diff=0）。按 PLAN §5.4 的 1600×900 位图连播 60 秒：1080p60 单图交付 3596/3600（缺 4，0.111%），分屏 3597/3600（缺 3，0.083%），4K30 单图和分屏均为 1800/1800（0%）。上次同条件 CPU LUT 组为 18.89%、30.22%、0.17%、0.00%。同片 4 秒双 4K 基线（3840×2160 分屏、120 帧）GPU 版交付 114/120（缺 6，5.00%），比 v1.0.139 WinUI 的 79/120（缺 41，34.17%）多交付 35 帧，比上次 CPU LUT 的 35/120（70.83%）多交付 79 帧。**上一版记录把 CPU LUT 路径下的缺帧写成引擎问题；本轮实测证明主因是 CPU LUT 通道，不是 GPUI 绘制引擎丢帧。**
- **窗口压力测试：修正探针后，本次 6 个进程均未出现引擎 panic/异常退出，但两版引擎在真实 `WM_TIMER` 嵌套泵下仍有重入缺陷，不能算通过。** 官方 0.3.0 在 all 与 timer 下不再崩溃，但重入的帧请求会丢弃挂起的 `next_frame_callbacks`，重绘回调链停在 34/36 tick，之后窗口虽能响应 `WM_CLOSE` 正常退出，但不再重绘。GPUI Fast 0.1.25 的 all 正常（tick 35→60 并自行退出 0）；timer 则卡死在嵌套 `WM_TIMER` 派发中（源码对照指向 `refresh_when_free` 重试任务在 `main_receiver` 的 `try_iter` 里递归重排队），`WM_EXITSIZEMOVE` 超时、`WM_CLOSE` 无响应，由控制器超时终止（退出码 0x7c）。
- **引擎选择：** 就播放吞吐而言，GPUI Fast + libmpv + D3D11 GPU LUT + RenderImage 已通过本轮 GPU 复测（4K30 零缺帧，1080p60 ≤0.111% 且缺帧全部来自探针单槽覆盖，不是绘制失败）。就窗口/移动循环重入而言，Fast 的 timer 活锁是引擎级问题，阶段 0 仍不能按 PLAN §7.1 放行阶段 2；需修复或规避后再重跑 timer，以及完成跨屏实拖、系统吸附、真实输入法和屏幕输出验证。未测项目在文末单列。

## 一、试验环境与证据

- Windows 10 Pro 22H2，19045.6466，i9-10900K（20 逻辑处理器），RTX 3060，驱动 32.0.16.1088。Win32 独立桌面 `CreateDesktopW`，真实 HWND、D3D 渲染和 WASAPI。所有记录在隔离桌面采集，实际主屏输入、屏幕扫描输出和人工观感未测。
- Win32 `EnumDisplayMonitors` 和 `SM_CMONITORS` 均为 1，3840×2160，144 DPI。系统另列 GameViewer 虚拟适配器，测试桌面只能寻址一块屏。整个测试使用本机现有显示设置。
- 探针及原始证据根目录 `D:\muse\gpui-gate-probe\`，以下相对路径均相对此处。Rust 1.101.0 x86_64-pc-windows-msvc，Release opt-level 2。gpui-kit 1.2.0 源码 `D:\muse\gpui-component-src` @ 78400abe61c5f116812c42730c133fc54e721a98，Cargo.lock 固定依赖；两个引擎都只从 gpui_kit 导入，运行时读取 `GPUI_FAST`。
- 构建窗口：`cargo build --release --locked --bin window`（默认 official → gpui-kit/gpui-pre）；Fast 用 `--no-default-features --features fast`。构建播放：Fast 开关加 `--bin play`。保留 `official.exe`、`fast.exe`、`target/release/play.exe`。
- 本轮探针改动：新增 `src/lut_gpu.rs`（D3D11 compute LUT，见第三节）；`src/backend.rs` 暴露 LUT 数组给 GPU 上传（不改进程外 DLL 或后端契约）；`src/bin/play.rs` 增加第 5 个参数 `cpu|gpu`、GPU 两阶段调用（Dispatch/Copy/Flush → 生成原图 → Map 读回，同 v139 的 beforeMap 时机）和首帧 CPU 对照；`src/bin/window.rs` 删除 50 ms 前台异步轮询任务，改用 `cx.on_next_frame` 回调链 `tick` 持续重绘并记录 tick 计数，同时把 gpui-component 光标设为 `CursorBlink::steady()`（见第二节说明）；`desktop.py` 改用 `SendMessageTimeoutW` 发送移动循环消息，探针未自行退出时补发 `WM_CLOSE` 作为退出兜底；`playback.py`、`verify.py` 增加 `-gpu` 组和日志断言。
- 原始证据目录：GPU 播放为 `results/{baseline-gpu,fhd-single-gpu,fhd-split-gpu,4k-single-gpu,4k-split-gpu}`；旧 CPU LUT 结果为 `results/{baseline,fhd-single,fhd-split,4k-single,4k-split,...}`；窗口压力为 `results/{official,fast}-{basic,all,timer}`（本轮最终结果）。先前轮次保留：`results/pre-*`（原始探针异步任务）、`results/try2-*`、`results/try3-*`（探针修正中间轮次）。哈希与素材未变（同上一版）：`rust_lut_backend.dll` 9E948F343CAC3BD236F57CBC88EECAD19CCD8212031E5CDF030693576530B964；`libmpv-2.dll` 71569A78353098046AA1C4682AB0D538621A7438D0A931C017CBFF5D05DD8052；`warm-grade.cube` FE21EC095624A26683E3FC0A540FD052564012F8E01A44CDF971315DC42842B3；`large_1080p60_60s.mp4` 72578DD7CD883EE76DE7786F4DF40ECFF754CC9E1A565A6680D3EB5D73F823D4；`silent-audio.mkv` 9549F470A0CECDB97D0D7D7C7253C740450981E0D5A493FC7B6D90F483109B04。

## 二、窗口与 #5334

同一份 `src/bin/window.rs`，输入框持有焦点，150% 缩放。窗口视图用 `cx.on_next_frame` 的 `tick` 每帧 `cx.notify()` 持续重绘，并在 all/timer 压力中由鼠标按下回调执行 350 ms 嵌套 `PeekMessageW`/`DispatchMessageW`。本轮移除旧探针的 50 ms 前台异步任务后，旧 `window.rs:47:25` 的 RefCell 重入 panic 不再出现；该崩溃是探针自身写法，不再作为引擎崩溃证据（原文保留在 `results/pre-*`）。为避免 gpui-component `InputState` 自带的 500 ms 光标闪烁前台定时器在合成嵌套泵中注入第二种重入（初步轮次在 fast-timer 观测到 `blink_cursor.rs:185` 的 RefCell panic，见 `results/try2-fast-timer`），压力窗口将 `CursorBlink::steady()` 设为常亮；默认闪烁光标与嵌套泵的组合另行处理，未计入本轮引擎结论。原始证据在本轮 `results/{official,fast}-{basic,all,timer}/`，`app.log` 记录 tick 计数、嵌套泵起止和堆栈，`controller.jsonl` 记录 PID、DPI、几何、可见性和退出码。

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
| all：鼠标按下回调中嵌套派发窗口消息 350 ms | **无 panic/异常；tick 34→34 停滞，stop.flag 未消费，补发 WM_CLOSE 后退出 0** | **无 panic/异常；tick 35→60 继续重绘，stop.flag 自行退出 0** |
| timer：先送 WM_ENTERSIZEMOVE 启动引擎计时器，按下回调中只派发 WM_TIMER | **无 panic/异常；tick 36→36 停滞，补发 WM_CLOSE 后退出 0** | **卡死（活锁）在嵌套 WM_TIMER 派发内，约 8 秒后控制器超时终止，退出 0x7c** |

两版 basic 均退出 0。投递 Win+方向键前后窗口矩形均为 (1162,542)–(2746,1310)。手动摆放半屏只覆盖位置和尺寸消息。拼音投递缺少候选窗与提交过程。隐藏覆盖窗口本身，托盘图标和菜单未测，Windows 隐藏应走 Win32。

### 本轮重入缺陷归因

- **官方 0.3.0（all/timer）：** 不再崩溃，但重绘链在嵌套泵后死亡。`gpui-0.3.0/src/window.rs` 的请求帧回调先 `let pending_next_frame_callbacks = next_frame_callbacks.take();`，再 `handle.update(...)` 执行回调；嵌套泵中 App 被鼠标回调的可变借用占用时 `handle.update` 返回借用错误并被 `.log_err()` 吞掉，取出的回调已被丢弃。于是 `tick` 无法再登记下一帧，重绘停在进入嵌套泵前的 tick 计数；窗口消息循环仍存活，`WM_CLOSE` 可正常关闭。这不是进程崩溃，但属于引擎在重入帧请求下丢失重绘调度的缺陷。
- **GPUI Fast 0.1.25（all）：** 帧请求走 `defer_frame_request` / `refresh_when_free`，all 模式下回调未被丢弃，嵌套泵结束后重绘继续并正常退出。
- **GPUI Fast 0.1.25（timer）：** 进入 `WM_ENTERSIZEMOVE` 后引擎自建 `SIZE_MOVE_LOOP_TIMER_ID` 计时器；鼠标回调内只泵 `WM_TIMER` 时，`handle_timer_msg` 逐条执行 `main_receiver` 中的 runnable 并调用 `draw_window`。帧请求遇到 App 借用被占时安排 `refresh_when_free` 前台重试；该重试任务再次发现 App 被占并再次 `spawn` 到同一 `main_receiver`，被 `while let Some(Ok(runnable)) = runnables.next()` 在同一次嵌套派发中立刻取出，形成活锁，永远出不了这一次 `DispatchMessageW`。`app.log` 有 `nested-pump begin timer ticks=38` 但没有 `nested-pump end`；控制器 `SendMessageTimeoutW(WM_EXITSIZEMOVE)` 返回 0，之后 `WM_CLOSE` 也未被处理，直到 `finish` 超时终止。该问题只在嵌套泵位于输入回调（App 持有借用）时触发；真实拖动走系统移动循环时 App 是否持有借用、能否复现，未测，需单独验证。
- **组件光标闪烁：** 初步轮次（未设常亮）fast-timer 在 `blink_cursor.rs:185` 因 `InputState` 的 500 ms 闪烁定时器在嵌套泵中调用 `this.update(cx)` 触发 RefCell panic（existing borrow 起于 `reentrant_window.rs:298:25`）。这是 gpui-component 自己的前台定时器与嵌套泵的重入，不是本轮探针异步任务；本轮已用常亮光标排除以单独评估引擎，产品若使用默认闪烁光标需另行修复和复测。

## 三、libmpv + GPU LUT + RenderImage

### 输入和步骤

1. 素材与上一版相同：从现行 perf-test-lib 取带运动图案与帧号的 H.264 验收片，FFmpeg 复制码流生成 `fhd60s.mkv`（1920×1080 60 fps，3600 视频包，双声道静音）和 `4k60s.mkv`（3840×2160 30 fps，1800 视频包，15 遍复用，双声道静音）；4 秒双 4K 短测直接用 `_perf/rust-tail-20261230/av/silent-audio.mkv`。均为既有测试库合成片，未覆盖实拍相机视频。
2. 探针 `src/backend.rs` 仍加载发布包 `v139/rust_lut_backend.dll`（ABI=2）、锁定版 `libmpv-2.dll` 和同一张 `warm-grade.cube`（33³，域 0–1）。该 DLL 经 PE 导出表核对只有 6 个导出：`mt_backend_abi_version`、`mt_backend_copy_frame`、`mt_backend_execute_json`、`mt_backend_execute_progress`、`mt_backend_free_buffer`、`mt_backend_render_lut_rgba`，**无 GPU 入口**。因此 GPU 路径是在探针 `src/lut_gpu.rs` 中按 v1.0.139 产品 `winui/src/MediaTools.Services/Lut/D3D11LutRenderer.cs` 等价移植：DXGI 枚举硬件适配器（跳过软件，选 DedicatedVideoMemory 最大者，日志 adapter=NVIDIA GeForce RTX 3060、vendor=0x10de、device=0x2504、dedicated_mib=12115），`D3D11CreateDevice` 请求 feature level 11.0（实际 0xb000），`D3DCompile` 编译 cs_5_0 compute shader（flags 0x8800），33³ R32G32B32A32_FLOAT Texture3D + R8G8B8A8_UNORM 输入 SRV + R32_UINT UAV + staging，常数 12 个 f32（domain min、strength=1、1/span、gridSize=33、premultiplied=1），`Dispatch(ceil(w/16), ceil(h/16), 1)` → `CopyResource` → `Flush`，随后 CPU 生成原图 BGRA，再 `Map` 回读按行拷贝，输出预乘 BGRA 并解绑资源；每个 HRESULT 检查，设备移除原因检查，Unmap/释放。GPU 使用与 CPU 相同的 LUT 数组、强度 1 和预乘输出选项。
3. 首帧对照：每次运行在 seq=1 取图像前 230400 个像素（前 230400 像素，含左上首像素），调用 CPU DLL `mt_backend_render_lut_rgba` 与 GPU 输出逐字节比较，写 `gpu_vs_cpu pixels=230400 diff_bytes=0 max_diff=0 ...`。5 个 GPU 运行（含 baseline）均为 `diff_bytes=0 max_diff=0`，首像素示例 `rgba=[130,24,255,255]` → CPU/GPU 均 `[248,26,139,255]`。这是首帧 230400 像素样本的等价性证据，不是全片全像素哈希。
4. 测量口径与上一版一致：`src/bin/play.rs` 单画面只画成片，分屏用同一次取帧生成原图 BGRA 和成片两张完整 RenderImage 左右各半；画布 1066.67×600 逻辑像素（实测 1.5 倍），位图按 PLAN §5.4 用 1600×900，baseline 用 3840×2160 双路；单槽保留最新帧，替换时 `window.drop_image`。交付以不同 seq 的 `paint_image` 成功计，缺帧 = 片源帧数 − 交付，槽丢 = 被新帧覆盖数，mpv 列取 `frame-drop-count` 原始值（独立列出，首尾同采样重绘仍使每组 `produced + mpv - total = +1`，原因未单独确认）。`video-pts` 仍为 unknown；签名采样约 8192 像素，4K 分屏 1800 条签名为 120 个互异值按序重复 15 遍。每个条件冷开独立进程，播放中 PrintWindow 截一次（含截屏成本）。交付数只衡量窗口绘制提交，物理屏幕刷新、逐帧完整像素哈希和音画同步未测。
5. GPU 计时列定义：`lut_ms` 为 GPU 两次调用总时间（begin：UpdateSubresource/Dispatch/CopyResource/Flush；finish：Map/按行拷贝/Unmap），分屏时与 CPU 生成原图重叠；`original_ms` 为生成原图 BGRA/RenderImage 的耗时。CPU 旧表的 `lut_ms` 只是 CPU DLL 调用耗时，`original_ms` 含签名与首帧属性读取，两种口径不能逐项等同，但 `lut_ms` 与总交付结果可直接对照。

### GPU 实测结果

| results 子目录 | 条件 | 交付 / 应交 | 缺帧 | 缺帧率 | mpv | 槽丢 | 首末交付间隔 ms | LUT 中位 ms¹ |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| baseline-gpu（4 秒） | 4K30 / 3840 分 | 114 / 120 | 6 | 5.00% | 7 | 0 | 4007 | 22.0 |
| fhd-single-gpu | 1080p60 / 1600 单 | 3596 / 3600 | 4 | 0.111% | 1 | 4 | 60000 | 3.5 |
| fhd-split-gpu | 1080p60 / 1600 分 | 3597 / 3600 | 3 | 0.083% | 1 | 3 | 59968 | 3.42 |
| 4k-single-gpu | 4K30 / 1600 单 | 1800 / 1800 | 0 | 0.00% | 1 | 0 | 59969 | 4.12 |
| 4k-split-gpu | 4K30 / 1600 分 | 1800 / 1800 | 0 | 0.00% | 1 | 0 | 59964 | 4.86 |

¹ 去掉首帧，取 `lut_ms` 中位数；除首帧外，fhd-single 其余中位等待渲染 11.85 ms、取帧 0.98 ms，fhd-split 12.23/0.82/原图 2.22 ms，4k-single 27.7/0.96 ms，4k-split 26.82/0.97/原图 2.22 ms，baseline 3.37/9.6/原图 15.6 ms。全部 5 个进程退出 0、读到 EOF、解码丢帧计数均为 0；`verify.py` 对日志（`lut_mode=gpu`、`gpu_ready=true`、feature level 0xb000、帧签名、资源采样和退出码）全部通过。1080p60 的 3–4 帧缺失全部是探针单槽覆盖（槽丢=缺帧），不是绘制失败。

### 与上一版 CPU LUT 通道的实测差距

| 条件 | 上次 CPU LUT 交付/缺帧率/LUT 中位 | 本次 GPU LUT 交付/缺帧率/LUT 中位 | 变化 |
|---|---:|---:|---|
| 1080p60 1600 单 | 2920/3600，18.89%，17.12 ms | 3596/3600，0.111%，3.5 ms | +676 交付，缺帧率 −18.78 个百分点 |
| 1080p60 1600 分 | 2512/3600，30.22%，18.01 ms | 3597/3600，0.083%，3.42 ms | +1085 交付，缺帧率 −30.14 个百分点 |
| 4K30 1600 单 | 1797/1800，0.17%，17.95 ms | 1800/1800，0.00%，4.12 ms | +3 交付，归零 |
| 4K30 1600 分 | 1800/1800，0.00%，17.23 ms | 1800/1800，0.00%，4.86 ms | 均为 0 缺帧，LUT 由 17.23→4.86 ms |
| 4 秒基线 4K 3840 分 | 35/120，70.83%，96.28 ms | 114/120，5.00%，22.0 ms | +79 交付，缺帧率 −65.83 个百分点 |

这是同一探针、同一 libmpv、同一 RenderImage 通道、同一单槽策略下只改 LUT 实现（CPU DLL → 等价 D3D11 compute）得到的对照：CPU 组 LUT 单帧 17–96 ms 已超过 60 fps 的 16.67 ms 预算；GPU 组 LUT 降到 3.4–4.9 ms（4K 3840 双路 22 ms），1080p60 的两组缺帧只剩 3–4 帧槽覆盖，4K30 两组零缺帧。上一版把 1080p60/4K 原尺寸的缺帧归因于引擎不对；本轮数据表明主因是 CPU LUT 通道，只有 1080p60 的个位数槽覆盖属于探针单槽窗口，不是引擎崩溃。

### 与 WinUI v1.0.139 对照

[原报告第 2 节](../rust-tail-20261230/FINAL.md) 和 verification.zip 的 `window-v139/result.json`：同一 4 秒片、两张 3840×2160 位图、静音声卡时钟，FFmpeg + D3D11 LUT + WinUI 提交 79/120，丢 41（34.17%，DroppedByChannel=41，Backend=D3D11-GPU）。本次同条件 GPU 版 GPUI Fast + libmpv + D3D11 LUT 交付 114/120，缺 6（5.00%），**多交付 35 帧，缺帧率低 29.17 个百分点**；上次 CPU 版 35/120，比 v139 少 44 帧、缺帧率高 36.67 个百分点。两者窗口框架（WinUI vs GPUI）、解码/时钟实现（FFmpeg vs libmpv）、窗口布局与测量 harness 仍有差异，差值只能评价整条实现；mpv 的 `frame-drop-count=7` 与 v139 的 `DroppedByChannel` 也不是同一个计数器。1600×900 的 60 秒连播结果不能替代双 4K 位图对照；4 秒基线只覆盖 120 帧，不能外推长时间双 4K 表现。

### 进程内存和显存曲线

首张有效帧开始每秒用 GetProcessMemoryInfo、IDXGIAdapter3::QueryVideoMemoryInfo 采样。下表每格为工作集 / 进程本地显存，单位 MiB，取一位小数；峰值按两项各自的 1 秒样本取最大。完整曲线含私有提交和非本地显存，在各目录 `resources.csv`（60 秒组 61 点，短片 5 点）。

| results 子目录 | 0 s | 10 s | 20 s | 30 s | 40 s | 50 s | 60 s | 峰值 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| fhd-single-gpu | 161.6/127.1 | 224.3/157.3 | 224.5/157.3 | 225.2/157.3 | 225.8/157.3 | 226.1/157.3 | 210.1/157.3 | 226.7/157.3 |
| fhd-split-gpu | 161.4/127.1 | 224.6/169.1 | 225.1/169.1 | 225.3/169.1 | 226.1/169.1 | 226.6/169.1 | 210.1/169.1 | 230.7/169.1 |
| 4k-single-gpu | 312.7/386.7 | 386.9/416.9 | 386.2/416.9 | 388.5/416.9 | 386.8/416.9 | 387.7/416.9 | 339.5/416.9 | 390.5/416.9 |
| 4k-split-gpu | 312.0/386.8 | 391.9/428.7 | 402.7/428.7 | 404.8/428.7 | 403.3/428.7 | 400.5/428.7 | 355.0/428.7 | 407.4/428.7 |

GPU 组相较上次 CPU 组增加约 30–40 MiB 本地显存（D3D11 输入/输出/staging 与 LUT 资源）。4 秒 baseline-gpu 在 0–4 秒工作集/显存为 365.1/386.7、642.7/584.3、619.9/584.3、624.3/584.3、593.4/584.3 MiB，峰值 642.7/584.3。内存只采样 1 分钟级，长时间运行未测。

## 四、明确未测项目

- 物理屏幕刷新/实际显示输出、逐帧完整像素哈希、音画同步（只测到窗口 `paint_image` 提交）；4K3840 双路只测 4 秒 120 帧，未做 60 秒 GPU 长测。
- 跨显示器拖动（只有一块可寻址屏幕）、真实系统贴边吸附（Win+方向键未改变矩形）、输入法真实候选窗/选词提交（只投递到字母和空格，仅补测 WM_CHAR）。
- `cx.hide()` 实际隐藏（IsWindowVisible 仍为 1）；托盘图标、系统菜单、多窗口行为。
- GPU 等价性只做首帧 230400 像素前缀对照（diff=0），未做全片每帧全像素逐字节比对；未测 device loss/recovery、驱动更新、其他 GPU/feature level、其他 LUT 尺寸/域/强度/非预乘输出。
- 窗口 timer 活锁与官方 0.3.0 重绘停滞只在本机合成嵌套泵场景复现，真实用户拖动/系统移动循环是否触发未测；gpui-component 默认光标闪烁 + 嵌套泵的组件重入 panic 仅初步观测，未修复、未纳入本轮引擎结论。
- 本轮未改 PLAN、DESIGN、后端公开契约或 DLL 二进制；未做 release、未合并 main。

## 五、2026-12-31 06:40 引擎复测与定版补充（MT-GPUI-FRONTEND-20261231）

- 经复测确认，上述 Fast `timer` 活锁与组件库默认光标闪烁（`blink_cursor.rs:185`）崩溃均为 `gpui-fast-windows 0.1.25` 中 `SIZE_MOVE_LOOP_TIMER_ID` 未检查 `gpui::app_is_borrowed()` 所致，上游 [longbridge/gpui-fast#321](https://github.com/longbridge/gpui-fast/pull/321) 已给出 10 行修复（`run_tasks_in_move_loop`）。
- 接入该上游补丁（`desktop/patches/gpui-fast-windows`，经 `[patch.crates-io]` 生效，产品代码仍只依赖 `gpui-kit = "=1.2.0"` + `gpui-fast` feature）后，在保留默认 500ms 闪烁光标与 50ms 前台定时器下重跑：`basic` + `all×3` + `timer×3` + `task×2` **9/9 全部零崩溃、零活锁、零重绘停滞并自退出 `0x0`**；同条件下官方 `gpui 0.3.0` 在 `all/timer/task` 全部触发 `RefCell already borrowed` 崩溃（`0xc0000409`）。GPU LUT 播放复测 `baseline-gpu` 交付 `116/120`、`fhd-split-gpu` 交付 `3595/3600`（无回退）。
- **定版结论：全程唯一引擎锁定为 `gpui-fast 0.1.25` + PR #321 补丁（`gpui-kit = "=1.2.0"`，`gpui-fast` feature）。** 完整复测数据与截图见 [../gpui-frontend-20261231/PHASE0-ENGINE-DECISION.md](../gpui-frontend-20261231/PHASE0-ENGINE-DECISION.md)。
