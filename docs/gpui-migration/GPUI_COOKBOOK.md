# GPUI_COOKBOOK（阶段 2 实证定稿版）

给搬页面的人看。先读第 0 节，动手前再读对应的配方。总体方案见 [PLAN.md](PLAN.md)。

> 阶段 2 样板页（格式转换、设置、照片拼版）已全部落地并通过 `cargo xtask ci` 与真机隔离桌面验证。除“播放器（分离 LUT）”归属阶段 3a 补齐外，批量侧页面（批量水印、时间线转换、媒体解析、概览）所需的全部配方均已由真实代码核验定稿。

## 0. 十条硬规则

`xtask` 会检查其中能机器判断的部分，违反就不收。

1. **界面线程不做慢事。** 读写文件、网络、调后端 DLL、解码图片，一律放后台。
2. **`render` 只画图。** 不读盘、不调后端、不创建 `Entity`、不启动任务。
3. **页面不直接碰 FFI 和 Win32。** 只调 `mt-services`；系统能力走 `AppState.platform` 注入的 trait。
4. **页面不直接用 `gpui_kit::component` 控件**，只用 `mt-ui`。缺组件就提需求，不临时拼。
5. **页面里没有颜色、字号、圆角、间距的字面量**，全部取 `mt_ui` 令牌（包括十六进制示例占位符也从 `ACCENT_PRESETS` / `CANVAS_BG_PRESETS` 取）。
6. **改了状态就 `cx.notify()`**，不改就别调。
7. **`Task` 必须有归宿**：存进页面字段，或显式 `.detach()`。随手丢掉等于取消。
8. **每个任务都要处理四种结局**：成功、部分失败、取消、出错。
9. **每个可操作控件都有稳定 ID 和 `accessibility_id`**，沿用旧版 AutomationId。
10. **不抄 Arke 的代码**，也不把它的源码贴给模型。

另外：生产代码不用 `unwrap`；只从 `gpui_kit` 引入 GPUI，不直接依赖 `gpui`，否则换引擎时会混进两套。

## 1. 环境与自检

```bash
rustup target add x86_64-pc-windows-msvc
cd desktop
cargo xtask ci
```

真实后端 DLL 往返验证（需本机 `rust_lut_backend.dll` 与测试素材库，绝不使用主人 RAW 原片）：

```powershell
$env:MT_BACKEND_DLL="D:\muse\MediaTools-gpui-skeleton\backend\rust_lut_backend.dll"
cargo test -p mt-backend --test real_dll -- --ignored --nocapture
cargo test -p mt-services --test real_services -- --ignored --nocapture
```

后端 `rust/lut-backend` 只能带 Windows 目标检查，用 Linux 目标会在依赖里报错。

## 2. WinUI → GPUI 对照

| WinUI | 新写法 |
|---|---|
| `Page` + code-behind | `struct XxxPage` + `impl StudioPage` + `impl Render` |
| `x:Name` 取控件改属性 | 改页面字段，`render` 按字段画 |
| `ObservableCollection` | `Vec` + `cx.notify()` |
| `DispatcherQueue.TryEnqueue` | `this.update(cx, ...)` / `this.update_in(cx, ...)` |
| `CancellationTokenSource` | `CancelToken` + `Task` 存进 `ActiveRun`，丢弃或 `.cancel()` 即取消 |
| `ListView` + `DataTemplate` | `mt_ui::QueueList`（封装 `uniform_list`）+ `rows.rs` |
| `ContentDialog` | `mt_ui::confirm(ConfirmSpec { ..., on_confirm }, window, cx)` |
| `VisualStateManager`、尺寸事件 | `PageScaffold` 的 `WidthClass` + `window.viewport_size()` |
| `ThemeResource` | `cx.tokens()`（`mt-ui` 令牌） |
| `CanvasControl` | `mt_ui::CanvasSurface` + `CanvasViewport` |
| `WriteableBitmap` | `RenderImage`（预乘 BGRA）+ `window.drop_image(old)` |
| 代码里 `new XxxService()` | 从 `cx.global::<AppState>()` 取，测试时可整体替换为 `FakeBackend` / `PlatformBundle::fake` |
| 跨页跳转 / 发 Toast | `AppState::navigate(page, param, window, cx)` / `AppState::toast(spec, cx)` |

## 3. 配方

### 3.1 后台任务、进度、取消（含 `TaskHub` 联动）

样板代码：`desktop/crates/mt-app/src/pages/format_convert/page.rs`。

```rust
let hub = cx.global::<AppState>().task_hub.clone();
let task_handle = hub.begin(PageId::FormatConvert, format!("格式转换（0/{total}）"), true)?;
let shutdown_cancel = task_handle.shutdown(); // 关窗退出时由外壳自动触发取消
let batch_cancel = CancelToken::new();

let (tx, rx) = smol::channel::unbounded::<QueueRunEvent>();
let work = cx.background_spawn(async move {
    svc.run_batch(inputs, ..., batch_cancel_bg, &move |ev| {
        let _ = tx.try_send(ev);
    })
});

let task = cx.spawn(async move |this, cx| {
    while let Ok(ev) = rx.recv().await {
        // 合并积压进度事件，避免每条回调都全页重绘
        let mut batch = vec![ev];
        while let Ok(more) = rx.try_recv() { batch.push(more); }
        if this.update(cx, |page, cx| { /* 更新条目状态与进度 */ cx.notify(); }).is_err() {
            return;
        }
    }
    let summary = work.await;
    drop(task_handle); // 必须显式或随作用域释放，释放后顶栏任务胶囊消失
    let _ = this.update(cx, |page, cx| { page.finish_batch(summary, cx); });
});
self.active_run = Some(ActiveRun { batch_cancel, _task: task });
```

要点：

- 后端回调里只发通道，不碰界面。
- 若后台完成后需要拿 `&mut Window`（例如创建 `SelectState`、弹确认框或 `window.drop_image`），用 `cx.spawn_in(window, async move |this, cx| ...)`；后台任务在 `&mut AsyncWindowContext` 里调 `cx.background_executor().spawn(...)`，回到主线程用 `this.update_in(cx, |page, window, cx| ...)`。
- 取消中先置 `is_cancelling = true` 禁用重复点击，等后端返回最终结果（`published == true` 优先于 `cancelled`）后再结算队列和历史。

### 3.2 拖入文件

使用 `mt_ui::DropZone` 或 `CanvasSurface::on_drop_paths`，回调统一接收 `&Vec<PathBuf>`，可直接接 `cx.listener(...)`：

```rust
DropZone::new("FormatConvertDropZone", Icon::Upload, "拖入文件", "支持文件与文件夹")
    .compact(has_items)
    .on_drop_paths(cx.listener(|this, paths: &Vec<PathBuf>, window, cx| {
        this.enqueue_paths(paths.clone(), window, cx);
    }))
```

拿到路径后不要在回调里遍历目录或探测文件头，交给后台 `cx.background_executor().spawn(...)` 展开与分类。

### 3.3 图片与视频换帧

样板代码：`desktop/crates/mt-app/src/pages/photo_layout/page.rs` 与 `canvas.rs`。

```rust
// 后台解码为预乘 BGRA（超过 50 张自动从 1600px 降级到 512px）
let decoded = PhotoLayoutService::decode_preview_bgra(&path, active_count)?;
let buf = image::RgbaImage::from_raw(decoded.width, decoded.height, decoded.bgra)?;
let next = Arc::new(RenderImage::new(vec![image::Frame::new(buf)]));

// 主线程（update_in）替换缓存时必须显式归还旧显存纹理
if let Some(old) = page.previews.insert(path, next) {
    let _ = window.drop_image(old);
}
```

- 像素必须是 **预乘 BGRA**，虽然容器类型叫 `RgbaImage`。顺序错了会红蓝互换。
- 渲染时记得引入 `use gpui_kit::{ImageSource, ObjectFit, StyledImage as _, img};`。
- 清空画布或切走不再显示的分组时，逐个调用 `let _ = window.drop_image(old);` 释放显存。

### 3.4 其余配方（样板 1~3 与外壳实证定稿）

#### 配方 A：页面骨架与文件拆分（样板 1 `pages/format_convert/`）

每个业务页统一拆目录，职责清晰、方便批量搬页与审查：

- `mod.rs`：只做子模块声明与类型重导出。
- `page.rs`：页面结构体、业务状态、异步动作与 `impl StudioPage`（`on_enter`、`on_leave`、`blocks_shell_shortcuts`）。
- `view.rs`：纯 `impl Render` 组装布局，不写 IO/FFI，不建实体。
- `rows.rs` / `canvas.rs`（按需）：列表单行模板或画布渲染逻辑，避免单文件过长。
- 注册到 `pages/mod.rs` 的 `PageSlot` 枚举后，外壳首次进入时懒创建并常驻内存，切页不重建实体。

#### 配方 B：队列列表与部分失败处理（样板 1 `format_convert/rows.rs` + `view.rs`）

- 列表用 `mt_ui::QueueList::new(id, count, fixed_row_height, renderer).scroll_handle(handle)`，行高固定（例如 `72.0`），确保千条素材零卡顿。
- 每条记录必须有稳定 UUID（`item.id`），行内控件 ID 拼装为 `format!("FormatItemCancel-{}", item.id)`，绝不用列表下标作 ID。
- 行内 `SelectState` 在 `enqueue_paths` 异步回调的 `this.update_in(cx, ...)` 里一次性创建并订阅 `SelectEvent::Confirm`，严禁在 `render` 里建。
- 状态徽章对齐 T5：等待 `Neutral`、重编码提醒 `Warning`、转换中 `Info`（`notice.info_icon`）、已完成 `Success`、失败 `Error`。
- 批次收尾分四种结局：全成（`Success`）、部分失败（`Warning`，主 CTA 文案自动变为「重试失败项」且仅重跑失败/未完成项）、全失败（`Error`）、取消（`Info`，取消项不写入历史记录）。

#### 配方 C：空态、忙碌态、错误态（样板 1）

- **空态**：队列/画布为空时用 `DropZone`（大态）或 `EmptyState`，给出图标、一句话说明、直接动作按钮（添加文件/目录）。
- **忙碌态**：扫描/检查/导出期间，主按钮设 `.busy(true)`，并禁用清空、改目录、移除项等破坏性操作；若在取消中则显示「正在取消…」并禁用重复取消。
- **错误态**：前置依赖缺失（如缺少 FFmpeg）用页顶 `InlineNotice::new(NoticeSeverity::Warning, ...)` 配跳转动作按钮直达 `PageId::Settings` + `NavParam::Section("tools")`; 运行错误用 `InlineNotice(Error)` + `AppState::toast(..., ToastSeverity::Error)` 双呈现。

#### 配方 D：输入框与下拉框回填防回路（样板 2 `pages/settings/page.rs`）

- 所有 `Entity<InputState>` 与 `Entity<SelectState<...>>` 在页面 `new(window, cx)` 中创建并 `cx.subscribe_in(...)`，订阅句柄存入 `_subs: Vec<Subscription>`。
- 页面结构体持有一个 `syncing_inputs: bool` 哨兵：从磁盘或预设色块回填 `set_value` / `set_selected_index` 前置 `true`，回填结束立刻置 `false`；订阅回调第一行判断 `if this.syncing_inputs { return; }`，彻底杜绝「回填 → 触发 Change → 提交保存 → 刷新回填」的死循环。

#### 配方 E：设置即时保存、校验、回滚与未知字段保留（样板 2 `settings/page.rs` + `mt-services/settings_service.rs`）

- 修改先快照 `previous = self.doc.clone()`，乐观更新界面并调用 `AppState::sync_from_settings`（外观类）；后台 `settings.commit(candidate)` 通过后端 `settings.store.commit` 做三方合并落盘，自动保留不认识的字段。
- 后台返回 `Err(msg)` 时立刻回滚 `self.doc = previous`、同步恢复外观并弹错误 Toast。
- 启动读坏 JSON 时 `settings.read_only_error()` 为 `Some(...)`：页面顶部展示错误提示条，一切修改操作直接拦截，绝不覆盖损坏的 `settings.json`。
- 需要实时后端校验的输入（收卡模板 `ingest.template.resolve`、分类目录名 `sortstate.naming.normalize_folder_name`）在后台校验通过后再落盘，失败时仅在对应 `TextField::error(...)` 显示中文报错，不写坏值。

#### 配方 F：对话框与确认框（样板 2 & 样板 3）

- 危险或不可逆操作一律走 `mt_ui::confirm(ConfirmSpec { title, consequence, confirm, cancel, danger, on_confirm }, window, cx)`，`consequence` 必须写清具体后果（如「不会删除磁盘原文件」「导入前自动留存回滚快照」）。
- 多分支选择弹窗（如照片拼版横竖混合导入的 4 选 1）用页面状态字段 `pending_mixed_import: Option<...>` 驱动顶层 `.absolute().inset_0().occlude()` 遮罩层，按钮点击即刻消费该字段并清空。不要在弹窗构建闭包里新建 `Entity`。

#### 配方 G：画布交互、坐标换算、拖拽重排与撤销重做（样板 3 `pages/photo_layout/canvas.rs`）

- **键盘焦点必接 `FocusHandle` + `.track_focus(&self.focus_handle)`**：凡在页根绑了 `on_key_down` / `on_key_up`（如空格平移、方向键微调、`Ctrl+Z`/`Ctrl+Y`）的页面，必须持有 `focus_handle: FocusHandle`、实现 `Focusable`、在根 `div` 挂 `.track_focus(&self.focus_handle)`，并在页面 `new`、`on_enter` 以及点击画布空白/条目时调 `window.focus(&self.focus_handle, cx)`，否则焦点留在外壳时按键不会下发到页面。
- 视口变换全部交给 `mt_ui::CanvasViewport`（`world_to_screen` / `screen_to_world` / `zoom_at` / `fit_bounds`）与 `CanvasSurface`（自动处理滚轮光标锚点缩放、中键/空格+左键平移、悬浮缩放条、外部拖入和 `Bounds` 采集）。
- 拖拽槽位重排：鼠标按下记录 `start_x/y`，移动超过 5px 才激活 `drag.active = true`（避免误触点击）；实时把窗口坐标减去 `last_stage_bounds.origin` 转局部坐标，再 `screen_to_world` 算最近槽位并绘制 4px `accent.base` 插入指示线；松手调 `PhotoLayoutService::move_index` 并压栈撤销快照。
- 撤销/重做（上限 80 步）：任何改动前调用 `push_undo_snapshot`，再改状态与持久化；撤销/重做直接走 `photo.layout.workspace.apply-history`。

#### 配方 H：高频拖动时的几何计算（样板 3）

- 拖拽过程**不**每帧调后端 `photo.layout.compute` 或写磁盘：拖动中只在内存里用当前 tile 矩形做最近槽位命中测试与画 4px 插入线（微秒级）；仅在 `mouse_up` 确认重排或改参数时调用一次 `compute_layout` + 后台 `persist_canvas`。
- 宫格内图平移（`crop_pan_drag`）同样只在内存改 `image_offset_x/y` 触发重画，松手后持久化一次。

#### 配方 I：外壳快捷键与输入焦点防冲突（外壳 `shell/mod.rs` + `shell/shortcuts.rs`）

- 全局动作通过 `actions!(mt_app, [...])` 定义并在 `bind_shell_keys(cx)` 绑定到 `SHELL_KEY_CONTEXT`。
- `AppShell::shortcuts_blocked` 统一检查命令面板输入框焦点以及当前页的 `StudioPage::blocks_shell_shortcuts(cx)`（例如照片拼版按住空格平移、拖拽中、弹出混合导入遮罩时返回 `true`），为真时所有全局 `Alt` / `Ctrl+K` 让路，仅保留 `Esc` 关闭浮层。

#### 配方 J：播放器、D3D11 GPU 3D LUT 与单槽邮箱（阶段 3a `pages/split_lut/player.rs` + `mt-platform/src/d3d11_lut.rs`）

- **单槽覆写邮箱（`PlaybackMailbox`）**：后台独立 `std::thread` 持有 `libmpv` 会话（`player.mpv.*`），每帧 `mpv_wait` → `mpv_render` → `copy_mpv_frame` → `LutSplitService::render_frame(..., gpu_enabled: true)`（D3D11 Compute Shader 3D LUT，`Dispatch/CopyResource/Flush` 与 CPU 端原图预乘 BGRA 转换重叠执行），生成 `Arc<RenderImage>` 后直接覆写单槽 `Mutex<Option<VideoFramePacket>>`，绝不用无界队列堆积旧帧。
- **UI 帧同步消费与显存归还**：界面侧不启定时器，只在有活播放器时走 `cx.on_next_frame(window, Self::poll_video_frame)` 取出最新槽位；每次替换 `original_image` / `preview_image` 前**必须**调用 `window.drop_image(old)` 释放 GPUI 纹理图集槽，避免 1080p60/4K30 连续播放时显存单调增长。
- **严格遵循 D4 边界**：缺失 `libmpv-2.dll` 时，仅走 `lutcube.frame.extract` 抽首帧静图展示并挂「前往设置下载 libmpv」按钮，绝不回退 FFmpeg 视频播放。
- **离页与关窗停机顺序**：`on_leave` 先发 `SetPaused(true)` 并停掉 `poll_loop_active`、释放 GPU 媒体纹理；切视频或销毁控制器时置 `stopped=true` + `cancel.cancel()` + `PlayerCmd::Stop` → `worker.join()` 保证 `player.close` 先于进程退出完成。

## 4. 坑

### 已在探针与阶段 1/2 实战中踩到

- **测试文件里不要 `use gpui_kit::*`。** 它会把 `test` 宏一起带进来，和 `#[gpui_kit::test]` 冲突，报递归上限错误。按名字引入。
- **测试里用 `cx.update_window(...)`，不要用 `window_handle.update(...)`。** 后者会占住 `Root`，点击时报 “cannot update Root while it is already being updated”。
- **点击前先 `window.render_frame(cx)`**，再用 `cx.run_until_parked()` 等后台任务。
- **窗口内容要包一层 `Root::new(view, window, cx)`**，对话框和通知依赖它。
- **程序化滚动（`ScrollHandle::set_offset`）要配 `.overflow_y_scroll()`，不要配 `.overflow_y_scrollbar()`。** `ScrollableElement::overflow_y_scrollbar()` 内部会创建独立 `ScrollHandle`，覆盖外层 `.track_scroll(...)` 导致跳栏定位失效。
- **`AsyncWindowContext` 上起后台任务用 `cx.background_executor().spawn(...)`**，且 `cx.update(|window, cx| ...)` 是双参闭包；`Context<T>` 上可以直接 `cx.background_spawn(...)`（需 `use gpui_kit::AppContext as _;`）。
- **`mt-ui` 组件回调参数统一传 `&T`**（如 `Fn(&f64, &mut Window, &mut App)`），这样页面可以直接把 `cx.listener(|this, val: &f64, window, cx| ...)` 传进去，不用手写 `entity.clone()` 样板代码。
- **页内键盘事件必须配合 `.track_focus(&self.focus_handle)`。** 仅在根 `div` 绑 `on_key_down`/`on_key_up` 而不挂 `track_focus` 并于 `new`/`on_enter`/点击画布时 `window.focus`，焦点停在外壳上会导致按键完全不触发。外壳在 `AppShell::navigate` 切页前已统一先把焦点收回外壳，再由新页接管，避免旧页卸载残留孤立焦点。
- **不要在按钮 `on_key_down` 里手动调 `on_click`。** GPUI 的 `.on_click` 已经处理 Space/Enter 键盘触发，手动再调会导致一次按键触发两次点击。
- **不要在 `mt-ui` 以外的任何文件写 `#RRGGBB` 字符串**（包括 placeholder 或错误示例文案），`xtask rules` 会拦截；统一引用 `mt_ui::ACCENT_PRESETS` / `CANVAS_BG_PRESETS`。

### 从源码和上游读到

- `surface` 和 `NativeView` 在 Windows 上不可用，别往这个方向试。
- 组件库默认文案不是中文，启动时调 `set_locale("zh-CN")`。
- 不带 `with_assets` 时图标是空白。
- 关窗到托盘：退出模式设为 `QuitMode::Explicit`，在 `on_window_should_close` 里拦截。`cx.hide()` 在 Windows 上什么也不做。
- 系统文件选择器不能按扩展名过滤，用 `mt-platform` 的 `FileDialogProvider`（独立 STA 线程）。
- 界面线程里不要弹会自己跑消息循环的系统对话框，容易触发重复借用而崩溃。

### 契约相关

- 批次失败要看 `payload.items` / `payload.results`，别只看外层 `envelope.success`。
- `settings.*` 的错误是 `代码|消息`，用 `mt_contract::error::split_settings_error` 拆开再显示。
- 操作名用生成的常量或 `Operation::NAME`，不手写字符串。
- 后端返回成功之前，不要在界面上写“已完成”。

## 5. 交付检查表

**代码**

- [ ] `cargo fmt`、`clippy -D warnings`、Windows 目标 `cargo check`、无头测试、`xtask` 规则与契约检查全过
- [ ] 旧页面每个交互端点都有去向：已搬、合并到哪、明确不搬及原因
- [ ] 测试至少覆盖：正常完成、取消、部分失败、后端报错、空输入

**真机（本地侧执行）**

- [ ] 深色、浅色；宽窗、窄窗；100%、150%、200% 缩放
- [ ] 中文输入法、只用键盘走完主流程
- [ ] 任务运行中切页、关窗、再次启动
- [ ] 与 WinUI 版用同一批素材对比产物

没做的项写“未验”，不要写“应该没问题”。

## 6. 任务单模板

```text
页面：            参照样板：
旧文件：          交互端点数：
可用服务接口：
允许改动的目录：  禁止改动：mt-ui、mt-backend、mt-platform、rust/
首版不做：
待真机验证项：
```
