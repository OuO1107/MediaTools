# GPUI_COOKBOOK（大纲）

给搬页面的人看。先读第 0 节，动手前再读对应的配方。总体方案见 [PLAN.md](PLAN.md)。

这是大纲：标“待补”的章节，由对应样板页合入时补成正文，**没补完的章节对应的页面不派给批量侧**。代码片段取自已在 Linux 无头测试里跑通的样例，类型名在样板页落地时可能调整。

## 0. 十条硬规则

`xtask` 会检查其中能机器判断的部分，违反就不收。

1. **界面线程不做慢事。** 读写文件、网络、调后端 DLL、解码图片，一律放后台。
2. **`render` 只画图。** 不读盘、不调后端、不创建 `Entity`、不启动任务。
3. **页面不直接碰 FFI 和 Win32。** 只调 `mt-services`；系统能力走注入的 trait。
4. **页面不直接用 `gpui-component` 控件**，只用 `mt-ui`。缺组件就提需求，不临时拼。
5. **页面里没有颜色、字号、圆角、间距的字面量**，全部取令牌。
6. **改了状态就 `cx.notify()`**，不改就别调。
7. **`Task` 必须有归宿**：存进页面字段，或显式 `detach`。随手丢掉等于取消。
8. **每个任务都要处理四种结局**：成功、部分失败、取消、出错。
9. **每个可操作控件都有稳定 ID 和 `accessibility_id`**，沿用旧版 AutomationId。
10. **不抄 Arke 的代码**，也不把它的源码贴给模型。

另外：生产代码不用 `unwrap`；只从 `gpui_kit` 引入 GPUI，不直接依赖 `gpui`，否则换引擎时会混进两套。

## 1. 环境与自检

```bash
rustup target add x86_64-pc-windows-msvc
sudo apt-get install -y llvm          # GPUI 的构建脚本要用 llvm-rc
cargo check --target x86_64-pc-windows-msvc --all-targets
```

Linux 上跑无头测试还要装 `pkg-config`、`libfontconfig-dev`、`libfreetype-dev`、`libxkbcommon-dev`、`libxkbcommon-x11-dev`、`libwayland-dev`、`libxcb1-dev`、`libx11-xcb-dev`。

后端 `rust/lut-backend` 只能带 Windows 目标检查，用 Linux 目标会在依赖里报错。

## 2. WinUI → GPUI 对照

| WinUI | 新写法 |
|---|---|
| `Page` + code-behind | `struct XxxPage` + `impl Render` |
| `x:Name` 取控件改属性 | 改页面字段，`render` 按字段画 |
| `ObservableCollection` | `Vec` + `cx.notify()` |
| `DispatcherQueue.TryEnqueue` | `this.update(cx, ...)` |
| `CancellationTokenSource` | `Run`：取消标志 + `Task`，丢弃即取消 |
| `ListView` + `DataTemplate` | `QueueList` + 行渲染函数 |
| `ContentDialog` | `ConfirmDialog` |
| `VisualStateManager`、尺寸事件 | `PageScaffold` 给出的宽度档位 |
| `ThemeResource` | `mt-ui` 令牌 |
| `CanvasControl` | `CanvasSurface` |
| `WriteableBitmap` | `MediaStage` |
| 代码里 `new XxxService()` | 从 `AppState` 取，测试时可替换 |

## 3. 配方

### 3.1 后台任务、进度、取消

```rust
struct CancelOnDrop(CancelFlag);
impl Drop for CancelOnDrop {
    fn drop(&mut self) { self.0.0.store(true, Ordering::SeqCst); }
}

fn start(&mut self, cx: &mut Context<Self>) {
    let Some(path) = self.paths.first().cloned() else { return };
    let (cancel, backend) = (CancelFlag::default(), self.backend.clone());
    let guard = CancelOnDrop(cancel.clone());
    let (tx, rx) = smol::channel::unbounded::<f32>();
    let work = cx.background_spawn(async move {
        backend.convert(path, cancel, Box::new(move |p| { let _ = tx.try_send(p); }))
    });
    let task = cx.spawn(async move |this, cx| {
        while let Ok(mut p) = rx.recv().await {
            while let Ok(newer) = rx.try_recv() { p = newer; }   // 只取最新进度
            if this.update(cx, |t, cx| { t.percent = p; cx.notify(); }).is_err() { return; }
        }
        let result = work.await;
        let _ = this.update(cx, |t, cx| { t.finish(result); t.run = None; cx.notify(); });
    });
    self.run = Some((guard, task));
}
```

要点：

- 后端回调里只发通道，不碰界面。
- 丢掉 `Run` 只是发出取消请求。后端可能还在收尾，已提交的结果以返回值为准。
- 需要“取消中”状态时，先置标志，等结果回来再清 `run`。
- 播放循环、大批量拷贝这类长任务用专门的线程，别占满后台执行器。

### 3.2 拖入文件

```rust
div()
    .drag_over::<ExternalPaths>(|style, _, _, _| style.opacity(0.8))
    .on_drop(cx.listener(|this, paths: &ExternalPaths, _, cx| {
        this.add_paths(paths.paths().to_vec(), cx);
    }))
```

拿到的是路径，不要在回调里遍历目录，交给后台展开和分类。

### 3.3 图片与视频换帧

```rust
let next = Arc::new(RenderImage::new(vec![image::Frame::new(buffer)]));
if let Some(old) = self.frame.replace(next) {
    let _ = window.drop_image(old);   // 不写这句，旧帧会留在显存缓存里
}
cx.notify();
```

- 像素必须是 **BGRA**，虽然容器类型叫 `RgbaImage`。顺序错了会红蓝互换。
- 只在 `MediaStage` 里写这段，页面不许自己换帧。

### 3.4 其余配方

| 配方 | 要讲清的内容 | 由谁补 |
|---|---|---|
| 页面骨架 | 文件拆分：`page.rs` 状态与动作、`view.rs` 渲染、`rows.rs` 行模板 | 样板 1 |
| 队列列表 | 行高固定、稳定 ID、逐项状态、批次部分失败怎么显示 | 样板 1 |
| 空态、忙碌态、错误态 | 每页必须有的状态及文案 | 样板 1 |
| 输入框与下拉框 | 状态在构造时创建，订阅变更；回填值时不要触发保存 | 样板 2 |
| 设置即时保存 | 防抖、失败回滚、保留未知字段、外部改动合并 | 样板 2 |
| 对话框 | 构建闭包会重复执行，里面不能创建 `Entity`；焦点只在首次设置 | 样板 2 |
| 画布交互 | 坐标换算、命中测试、拖动捕获、缩放中心、撤销重做 | 样板 3 |
| 吸附与几何 | 高频拖动时怎么调 `photo.layout.*`，会不会太慢 | 样板 3 |
| 快捷键 | 动作定义、上下文、输入框聚焦时不抢键 | 外壳 |
| 播放器 | 单槽信箱、缓冲归还、切页与关闭顺序 | 本地 LUT |

## 4. 坑

### 已在探针里踩到

- **测试文件里不要 `use gpui_kit::*`。** 它会把 `test` 宏一起带进来，和 `#[gpui_kit::test]` 冲突，报递归上限错误。按名字引入。
- **测试里用 `cx.update_window(...)`，不要用 `window_handle.update(...)`。** 后者会占住 `Root`，点击时报 “cannot update Root while it is already being updated”。
- **点击前先 `window.render_frame(cx)`**，再用 `cx.run_until_parked()` 等后台任务。
- **窗口内容要包一层 `Root::new(view, window, cx)`**，对话框和通知依赖它。

### 从源码和上游读到

- `surface` 和 `NativeView` 在 Windows 上不可用，别往这个方向试。
- 组件库默认文案不是中文，启动时调 `set_locale("zh-CN")`。
- 不带 `with_assets` 时图标是空白。
- 关窗到托盘：退出模式设为 `QuitMode::Explicit`，在 `on_window_should_close` 里拦截。`cx.hide()` 在 Windows 上什么也不做。
- 系统文件选择器不能按扩展名过滤，用 `mt-platform` 的版本。
- 界面线程里不要弹会自己跑消息循环的系统对话框，容易触发重复借用而崩溃。

### 契约相关

- 批次失败要看 `payload.items`，别只显示顶层 `error`。
- `settings.*` 的错误是 `代码|消息`，拆开再显示。
- 操作名用生成的常量，不手写字符串。
- 后端返回成功之前，不要在界面上写“已完成”。

## 5. 交付检查表

**代码**

- [ ] `cargo fmt`、`clippy -D warnings`、Windows 目标 `cargo check`、无头测试、`xtask` 规则检查全过
- [ ] 旧页面每个交互端点都有去向：已搬、合并到哪、明确不搬及原因
- [ ] 测试至少覆盖：正常完成、取消、部分失败、后端报错、空输入

**真机（本地侧执行）**

- [ ] 深色、浅色；宽窗、窄窗；100% 和 150% 缩放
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
