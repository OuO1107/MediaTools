# 阶段 0 · 引擎选型复测与定版记录

- 工单：`MT-GPUI-FRONTEND-20261231`
- 日期时间：2026-12-31 06:40 (Asia/Shanghai)
- 基线分支：`OuO1107/gpui-frontend-20261231`（源自 `origin/OuO1107/onnx-rust-20261230@7637171`）
- 硬件与系统：Windows 10 Pro 22H2 (19045.6466)，i9-10900K，RTX 3060 (12 GiB)，单屏 3840×2160 @ 144 DPI (150%)，Win32 独立虚拟桌面 `CreateDesktopW`

## 1. 定版结论

**全程唯一引擎选定为 `gpui-fast 0.1.25`（经 `gpui-kit = "=1.2.0"` 的 `gpui-fast` feature 启用）+ 上游 `longbridge/gpui-fast#321` 的 10 行窗口移动循环定时器补丁（路径统一为 `desktop/patches/gpui-fast-windows`，经 `desktop/Cargo.toml` 的 `[patch.crates-io]` 接入并在 `desktop/Cargo.lock` 中锁定生效）。**

- 阶段 0 探针阶段该补丁已在独立探针工程验证；阶段 1 建 `desktop/` workspace 时随根 `desktop/Cargo.toml` 与 `desktop/Cargo.lock` 正式落盘并用 `cargo tree` 复核生效。
- 所有业务与组件 crate（`mt-ui`、`mt-app`、`mt-gallery` 等）**只依赖 `gpui-kit = "=1.2.0"`**，绝不直接依赖 `gpui` / `gpui-fast` / `gpui-fast-windows`，也绝不调用任何引擎内部接口。
- 当上游 `gpui-fast >= 0.1.26` 合并 PR #321 发布后，删除 `desktop/patches/gpui-fast-windows` 与 `desktop/Cargo.toml` 的 `[patch.crates-io]` 段即可无感回归纯 crates.io 依赖。

## 2. 三个历史重入问题的根因与清零验证

对照 `docs/gpui-migration/GATE0-RECORD.md` 遗留的三个未清零问题：

1. **GPUI Fast 0.1.25 `timer` 嵌套派发活锁**
   - 根因：`gpui-fast-windows 0.1.25` 的 `src/events.rs` `handle_timer_msg` 在 `SIZE_MOVE_LOOP_TIMER_ID` 触发时直接 `self.main_receiver.clone().try_iter()` 执行前台 runnable，未检查 `gpui::app_is_borrowed()`（而 `WM_GPUI_*` 消息已由 PR #145 的 `fast::app_borrow` 保护）。当 `App` 已借用时，`draw_window` 触发 `defer_frame_request` → 向 `main_receiver` 投递 `refresh_when_free` → 同一次 `try_iter` 立刻弹出并重新投递，形成死循环活锁。
   - 修复：按上游 [longbridge/gpui-fast#321](https://github.com/longbridge/gpui-fast/pull/321)（commit `16e6280b98d602e7fdcec1340726aee08a9d9194`），将 `handle_timer_msg` 改为调用 `fast::app_borrow::run_tasks_in_move_loop(&self.main_receiver)`，当 `gpui::app_is_borrowed()` 为真时保留任务在队列中，等外层借用释放后再执行。
2. **组件库 `InputState` 默认 500ms 光标闪烁（`blink_cursor.rs:185`）重入崩溃**
   - 根因：同上。`BlinkCursor` 的 500ms 前台定时器回调在移动循环 `WM_TIMER` 期间被直接弹出执行 `this.update(cx)`，撞上外层 `App` 可变借用触发 `RefCell already borrowed` panic。
   - 修复：同一处 PR #321 补丁将其挡在 `App` 借用之外。本轮复测**故意保留默认 `CursorBlink { interval: 500ms }`（`is_steady=false`，未设 `steady()`）**，并叠加 50ms 高频前台定时器 + 持续 `on_next_frame` 重绘链，嵌套泵时长拉到 **650ms**（超过闪烁周期），3 轮 `all` + 3 轮 `timer` + 2 轮 `task` 全部 0 崩溃。
3. **官方 `gpui 0.3.0` 重绘 tick 停滞与前台任务崩溃**
   - 根因：官方 `gpui 0.3.0` 既无 `fast::app_borrow`，也无 `fast::misc::reentrant_window`。在 `App` 借用期间进入嵌套消息泵时，不仅 `on_request_frame` 丢弃 `next_frame_callbacks` 导致重绘链停滞，只要存在任何前台定时器（包括组件库默认闪烁光标 `blink_cursor.rs:185`），即直接触发 `RefCell already borrowed` 非展开中止（退出码 `0xc0000409`）。因此淘汰官方 `0.3.0`。

## 3. 本轮真机实测对照数据

测试探针保留默认 500ms 闪烁光标（`is_steady=false`）、50ms 前台异步心跳（`beats`）和逐帧 `on_next_frame` 回调链（`ticks`），在隔离虚拟桌面 `CreateDesktopW` 下运行：

| 用例 | 条件 | `gpui-fast 0.1.25 + PR #321` | 官方 `gpui 0.3.0` 对照 |
|---|---|---|---|
| `basic` | 显隐、`WM_CHAR` 中文、最大化/还原×4、60 步移动循环缩放、合成 `WM_DPICHANGED` (96→144) 与 `WM_DISPLAYCHANGE` | 退出 `0x0`，中文与 DPI/显示变更全部正常（`dpi_96=1, dpi_144=1, display_change=1`） | 退出 `0x0` |
| `all`（×3 轮） | 鼠标按下回调中 650ms 嵌套 `PeekMessageW(0, 0)` 泵 | **3/3 退出 `0x0`**，均打印 `nested-pump end all`，泵后 `ticks` 35–38→101–104、`beats` 8–9→26–27 持续推进，自退出无需 `WM_CLOSE` 兜底 | **崩溃 `0xc0000409`**（外层借用起点在 `gpui-0.3.0/src/window.rs:2586:22`，真正触发 panic 的是探针 50ms 前台心跳 `window_verify.rs:67:31` 的 `unwrap` 遭遇 `RefCell already borrowed`） |
| `timer`（×3 轮） | `WM_ENTERSIZEMOVE` + 鼠标按下回调中 650ms 嵌套 `WM_TIMER` 泵 | **3/3 退出 `0x0`**，均打印 `nested-pump end timer`，`exit_size_move ok=1`（无活锁），泵后 `ticks` 35–38→129–133、`beats` 8–9→26–27 持续推进，默认闪烁光标无崩溃 | **崩溃 `0xc0000409`**（外层借用起点在 `gpui-0.3.0/src/window.rs:2586:22`，真正触发 panic 的是探针 50ms 前台心跳 `window_verify.rs:67:31` 的 `unwrap` 遭遇 `RefCell already borrowed`） |
| `task`（×2 轮） | `WM_ENTERSIZEMOVE` + 50ms 前台任务更新回调内 650ms 嵌套消息泵（对应 PR #321 核心复现场景） | **2/2 退出 `0x0`**，均打印 `nested-pump end task`，`exit_size_move ok=1`，泵后 `ticks` 24–25→170–171、`beats` 6→29 持续推进 | **崩溃 `0xc0000409`**（外层借用起点在探针心跳 `window_verify.rs:67:31`，真正撞车 panic 在组件库光标闪烁 `gpui-base-1.2.0/src/input/base/blink_cursor.rs:185:22`） |

### GPU LUT 播放回归复测（`gpui-fast 0.1.25 + PR #321` + `libmpv` + D3D11 compute shader）

> **口径说明**：下表附带引用的 WinUI v1.0.139 基线 `79 / 120` 与本轮 GPUI 实测在 UI 框架（WinUI vs GPUI）、解码与声卡时钟栈（FFmpeg vs libmpv）以及丢帧统计口径（`DroppedByChannel` vs 窗口 `paint_image` 交付计数）均不相同，仅作端到端吞吐横向参考，不作为单变量引擎性能对比。

| 用例 | 条件 | 交付 / 应交 | 缺帧率 | 首帧 GPU vs CPU 对照 | 退出码 |
|---|---|---:|---:|---|---:|
| `play-baseline-gpu` | 4 秒 4K30 / 3840×2160 分屏 | `116 / 120`（横向参考：v1.0.139 WinUI 端到端基线 `79 / 120`） | `3.33%` | `pixels=230400 diff_bytes=0 max_diff=0` | `0x0` |
| `play-fhd-split-gpu` | 60 秒 1080p60 / 1600×900 分屏 | `3595 / 3600`（`produced=3600`, `decoder-frame-drop-count=0`） | `0.139%` | `pixels=230400 diff_bytes=0 max_diff=0` | `0x0` |

## 4. 留档证据

- 窗口输入法字符与 150% DPI 截图：[phase0/fast-patched-basic-chars.png](phase0/fast-patched-basic-chars.png)
- 缩放与合成 DPI 变更后截图：[phase0/fast-patched-basic-after-dpi.png](phase0/fast-patched-basic-after-dpi.png)
- 1080p60 GPU LUT 分屏播放截图：[phase0/play-fhd-split-gpu.png](phase0/play-fhd-split-gpu.png)
- 日志摘要：[phase0/logs-summary.txt](phase0/logs-summary.txt)
- 本地最小补丁（Apache-2.0）：[../../desktop/patches/gpui-fast-windows/PATCH_NOTES.md](../../desktop/patches/gpui-fast-windows/PATCH_NOTES.md)

## 5. 仍受硬件环境限制的未验项（明确标出，不隐瞒）

- 真实双物理显示器跨屏拖动（本办公室真机 `SM_CMONITORS = 1`，仅可覆盖合成 `WM_DPICHANGED` 96↔144 与 `WM_DISPLAYCHANGE`）。
- 真实 Windows 微软拼音候选窗交互选词提交与真实系统贴边吸附手势（虚拟桌面内仅覆盖 `WM_CHAR` 直接中文字符输入与窗口几何变更）。
- 物理显示器人眼观感与音画主观同步（需阶段 1/3 真机主屏验收）。
