# 地基施工图纸（阶段 1）

给照图施工的人看。总体方案见 `PLAN.md`，搬页写法见 `GPUI_COOKBOOK.md`，两份都在 PR #1。设计数值以仓库根目录 `DESIGN.md` 为准。

- 基线：`OuO1107/onnx-rust-20261230@f3a79b4`（v1.0.139）
- 组件库：`gpui-kit = "=1.2.0"`，官方引擎 gpui 0.3.0
- 本单范围：只有图纸，仓库里没有 `desktop/` 代码，也没有草稿

文中标记：【已验】在 Linux 沙盒实际跑过；【源码】从源码读到，没有运行；【待真机】只有 Windows 真机能验。

## 0. 主人已定的结论

与 `PLAN.md` 冲突时，以这张表为准。

| # | 结论 | 对地基的影响 |
|---|---|---|
| D1 改口 | 真缺大块能力时，可以往后端 DLL 加新操作，只许加、不许改现有的 | `xtask contract` 增加「只增不改」检查，见 5.3 |
| D2 | 加密音乐首版包成独立的 .NET 辅助进程 | 地基不做，契约层不建它的类型 |
| D3 | 老板键守护、剪映解密两个进程首版沿用 | 同上 |
| D4 | 不要 FFmpeg 播放回退，没有 libmpv 就看静帧 | 契约层不收 `player.video.*`、`player.audio.*` |
| D5 | libmpv 按需下载，不进安装包 | 无 |
| D6 | 设计数值用 `DESIGN.md`，边做边补 | 令牌改动先改 `DESIGN.md`，再改代码 |
| D7 改口 | 首页九卡循环动画保留，概览页难度按中计 | `mt-ui` 要有循环关键帧能力，见 3.5。关键帧表在 `DESIGN.md` |

设计稿决定清单的 T1~T12 和按钮按下效果 B1 也已全部定下，T 开头的都照原来的「先用」做。每条只在一个地方落值，别处引用，以后改口只动这一处：

| # | 做法 | 唯一落点 |
|---|---|---|
| T1 | 设置页内容宽 800 | `mt-ui/src/layout.rs` 的 `SETTINGS_CONTENT_WIDTH` |
| T2 | 边距照现状逐页保留 | `mt-ui/src/layout.rs`，每页一个 `PageInsets` 常量 |
| T3 | 正文不低于 12，元信息和角标保留现值 | `mt-ui/src/tokens.rs` 的字号常量，见 3.4 |
| T4 | 保留两档渐变，描边取纯色 | `mt-ui/src/tokens.rs` 的 `control.*`，描边取色见 3.2 末尾 |
| T5 | 「转换中」用信息色 | 直接引用 `notice.info_icon`，不另设颜色 |
| T6 | 区段小标不做字间距 | 无需代码 |
| T7 | 对话框用组件库默认尺寸，圆角 12 | `mt-ui/src/components/confirm_dialog.rs` |
| T8 | 高对比：滑杆轨道 WindowText，填充和旋钮 Highlight，提示图标 WindowText | `mt-ui/src/tokens.rs` 的 `Tokens::high_contrast` |
| T9 | 素材整理画布区放分类占比条加计数，其余留空态 | 素材整理页，地基不做 |
| T10 | 快捷键顺序保持现状，与导航顺序分开 | `mt-app/src/pages.rs` 的快捷键顺序表 |
| T11 | 单行控件用控件高居中，多行正文用组件库默认行高 | `mt-ui/src/tokens.rs` 的行高常量 |
| T12 | 不限制最小窗口 | `mt-app/src/main.rs` 的窗口选项，`window_min_size` 不设 |
| B1 | 按钮按下：下移 1px 加底色变化，不缩放 | `mt-ui/src/motion.rs` 的 `PRESS_OFFSET` 和共用的按下样式函数，见 3.6 |

阶段 0 的引擎对比在本地并行。换引擎只改一处：根 `Cargo.toml` 里 `gpui-kit` 的 `gpui-pre` 换成 `gpui-fast`。用本图纸的 `mt-ui` 最小样例试过，代码不用动，Windows 目标检查和测试都通过【已验】。

## 1. 工程结构

### 1.1 目录

```text
desktop/
├── Cargo.toml              # workspace，见 1.2
├── Cargo.lock              # 必须提交
├── rust-toolchain.toml     # 见 1.2
├── crates/
│   ├── mt-contract/
│   │   └── src/{lib,envelope,batch,error,ops,settings,format}.rs
│   ├── mt-backend/
│   │   ├── src/{lib,control,error,ffi,fake}.rs
│   │   └── tests/{abi,real_dll}.rs
│   ├── mt-ui/
│   │   ├── src/{lib,theme,tokens,layout,motion,icons}.rs
│   │   ├── src/components/*.rs      # 一个组件一个文件
│   │   └── tests/{components,snapshots}.rs
│   ├── mt-app/
│   │   ├── src/{main,app_state,pages,commands}.rs
│   │   ├── src/shell/{mod,titlebar,dock,sidebar,toast,palette,shortcuts}.rs
│   │   ├── src/task_hub.rs
│   │   └── tests/shell.rs
│   ├── mt-gallery/src/{main,sections}.rs
│   └── mt-fake-dll/src/lib.rs       # 只给测试用的假 DLL，cdylib
└── xtask/src/{main,ops,contract,rules}.rs
```

`mt-services` 和 `mt-platform` 到样板页才建。地基阶段需要的系统能力先在 `mt-app` 里定义 trait（见 4.6），由假实现顶上。

### 1.2 清单文件

```toml
[workspace]
resolver = "3"
members = ["crates/*", "xtask"]

[workspace.package]
edition = "2024"
license = "MIT"
publish = false

[workspace.dependencies]
# 换引擎只改这一行：gpui-pre ↔ gpui-fast
gpui-kit = { version = "=1.2.0", default-features = false, features = ["gpui-pre", "component", "assets", "x11"] }
serde = { version = "1", features = ["derive"] }
serde_json = "1"
libloading = "0.8"

[workspace.lints.rust]
unsafe_code = "deny"

[workspace.lints.clippy]
unwrap_used = "deny"
dbg_macro = "deny"

[profile.release]
lto = "thin"
codegen-units = 1
panic = "unwind"
```

- 每个 crate 写 `lints.workspace = true`。`mt-backend` 和 `mt-fake-dll` 在 crate 根放开 `unsafe_code`；测试放开 `unwrap_used`。
- `rust-toolchain.toml` 固定 `1.101.0`，带 `clippy`、`rustfmt` 和 `x86_64-pc-windows-msvc`。仓库根的那份是 `stable`，不动它。
- `panic` 必须是 `unwind`，否则 FFI 回调里拦不住 panic。
- 测试要用的 `test-support` 只写在 `[dev-dependencies]`，不进发布包。
- 仓库 `.gitignore` 加 `desktop/target/`。

### 1.3 依赖方向

| crate | 可以依赖 | 不可以依赖 |
|---|---|---|
| `mt-contract` | serde、serde_json | 其他任何本项目 crate |
| `mt-backend` | `mt-contract`、libloading | gpui-kit |
| `mt-ui` | gpui-kit | `mt-contract`、`mt-backend` |
| `mt-app` | 以上全部 | — |
| `mt-gallery` | `mt-ui`、gpui-kit | `mt-backend` |
| `xtask` | 标准库、serde_json | 本项目任何 crate |

GPUI 只经 `gpui_kit` 引入。源码里出现 `gpui::`、`gpui_component::` 开头的路径，或清单里直接写 `gpui`，`xtask rules` 报错。

## 2. 契约层

本节的类型和 FFI 封装写成了探针，用一个只模拟 ABI 的假 DLL 在 Linux 上跑通：中文往返、批次部分失败、多线程同时回调、取消、超时、回调 panic、帧拷贝、响应缓冲逐个释放；Windows 目标类型检查也通过【已验】。真实 DLL 的往返【待真机】。

### 2.1 `mt-contract` 接口清单

| 项 | 签名 | 说明 |
|---|---|---|
| 版本 | `pub const API_VERSION: u32 = 2` | |
| 操作 | `trait Operation { const NAME: &'static str; type Request: Serialize; type Response: DeserializeOwned; }` | 每个用到的操作一个空结构体 |
| 请求信封 | `struct RequestEnvelope<'a> { api_version, operation: &'a str, payload: &'a Value }` | camelCase |
| 响应信封 | `struct ResponseEnvelope { api_version, success, cancelled, timed_out, error: Option<String>, payload: Option<Value> }` | |
| 批次 | `struct Batch<T> { worker_threads: u32, items: Vec<BatchItem<T>> }` | |
| 批次项 | `struct BatchItem<T> { index, ok, cancelled, timed_out, error: Option<String>, data: Option<T> }` | |
| 单项结局 | `enum ItemOutcome<T> { Done(T), Failed(String), Cancelled, TimedOut }`，`BatchItem::into_outcome(self)` | 界面只认这个 |
| 设置错误 | `fn split_settings_error(&str) -> Option<(SettingsErrorCode, &str)>` | 见 2.5 |
| 操作名 | `pub mod names`，481 个常量 | 由 `xtask ops` 生成，不手写 |

泛型结构体要写 `#[serde(bound(deserialize = "T: Deserialize<'de>"))]`，不然编不过。

操作名转常量名：大写，`.` 和 `-` 都换成 `_`。481 个名字按这个规则没有重名【已验】。

### 2.2 `mt-backend` 接口清单

```rust
pub trait Backend: Send + Sync {
    fn call_raw(&self, op: &str, payload: Value, binary: &[u8], ctl: &CallControl<'_>)
        -> Result<Value, BackendError>;
}

/// 类型化调用，给所有 Backend 自动实现，`dyn Backend` 也能用。
pub trait BackendExt: Backend {
    fn call<O: Operation>(&self, request: &O::Request, ctl: &CallControl<'_>)
        -> Result<O::Response, BackendError>;
}

/// 播放器专用，地基只定义并实现，不接界面。
pub trait FrameBackend: Send + Sync {
    fn copy_frame(&self, session: NonZeroU64, rgba: &mut [u8]) -> Result<(), BackendError>;
}

#[derive(Default, Clone)]
pub struct CallControl<'a> {
    pub cancel: CancelToken,
    pub progress: Option<&'a (dyn Fn(Value) + Send + Sync)>,
}

#[derive(Debug)]
pub enum BackendError {
    Load(String),                                       // DLL 缺失、缺导出、版本不是 2
    Status(i32),                                        // 导出函数返回非 0
    Protocol(String),                                   // 信封或字段对不上
    Callback,                                           // 进度回调 panic 或进度 JSON 坏了
    Cancelled { partial: Option<Value> },
    TimedOut { partial: Option<Value> },
    Failed { message: String, partial: Option<Value> }, // partial 是批次里已完成的项
}
```

- `PLAN.md` 的示意里 `Cancelled` 和 `TimedOut` 不带数据，这里补上：批次取消时，已完成的项也要给界面看。
- `CancelToken` 是 `Arc<AtomicI32>`，值 0 继续、1 取消、2 超时。先到的生效，后到的不覆盖。提供 `cancel()`、`time_out()`、`status()`。
- `NativeBackend::load(path)` 是 `unsafe fn`，先查版本再取函数指针，`Library` 和指针放在同一个结构体里。
- 每次调用都走 `mt_backend_execute_progress`。没有进度回调时传空，后端行为与 `execute_json` 相同【源码】。
- `mt_backend_render_lut_rgba` 不在地基范围，做 LUT 页时再加。

FFI 五条硬规则：

1. 响应先复制成自己的内存，再交回 DLL 释放一次。出错路径也要释放。
2. 空二进制传空指针加长度 0。
3. 回调里用 `catch_unwind` 包住，panic 时记下标志并返回 3，绝不让它穿过边界。
4. 回调可能多线程同时进来，上下文里只放原子量和 `Sync` 引用。
5. 调用是同步阻塞的，界面线程不许直接调。

DLL 查找顺序：主程序所在目录；调试构建时允许用环境变量 `MT_BACKEND_DLL` 指定。只用绝对路径加载，不走系统搜索路径。

### 2.3 假后端

`FakeBackend` 不碰文件，按脚本应答：

| 方法 | 用途 |
|---|---|
| `on(op, Fn(&Value) -> Result<Value, BackendError>)` | 固定应答 |
| `on_steps(op, steps, result)` | 逐步报进度，每步之间检查取消 |
| `calls() -> Vec<(String, Value)>` | 断言调了什么 |

没登记的操作返回 `Failed`，文案与真实后端一致：`未知后端操作：<名字>`。

### 2.4 首批类型化操作

地基只建这些，其余等用到再加。字段从后端源码读出【源码】。

| 操作 | 请求 | 响应 |
|---|---|---|
| `settings.store.read` | `path` | `exists`，存在时有 `json`（字符串） |
| `settings.store.commit` | `path`、`candidateJson`、`baselineJson?`、`defaultJson` | `json` |
| `settings.normalize` | `json` | `json` |
| `settings.accent.normalize` | `input?`、`fallback?` | `value` |
| `settings.shell.closetotray` | `minimizeToTrayOnClose`、`trayAvailable`、`exitRequested` | `value`（布尔） |
| `updates.version.compare` | `left`、`right?` | `result`（整数） |
| `format.catalog.classify` | `path` | `category?`、`badge` |
| `format.catalog.targets` | `category` | `targets[]`：`id`、`extension`、`shortName`、`displayLabel`、`isLossless`、`isAudioExtraction`、`isOriginalRestore` |
| `format.catalog.default` | `category`、`sourcePath`、`preferences?` | `targetId` |
| `format.probe` | `sourcePath`、`ffprobePath` | `probed`、`durationSeconds`、`videoCodec`、`audioCodec`、`hasVideo`、`hasAudio`、`audioBitsPerSample`、`width`、`height` |
| `format.convert` | `sourcePath`、`category`、`target`、`finalPath`、`ffmpegPath`、`streamInfo?` | `result`：`success`、`cancelled`、`outputPath`、`outputExtension`、`usedTranscode`、`summaryText`、`errorMessage`、`published` |

`format.convert` 的进度是 `percent`、`stageText`、`usedTranscode`。

### 2.5 容易接错的地方

- **信封成功不等于业务成功。** `format.convert` 失败或取消时，信封仍可能是 `success: true`，真实结果在 `payload.result`。`ingest.verify.file`、`ingest.copy.file` 也这样。这类操作的响应类型要配一个转成结局的方法，界面不许直接看信封。
- **名字带 `.batch` 的才是标准批次。** 共 13 个。`format.images.convert` 返回的是 `results`，不能套 `Batch<T>`。
- **不是每个响应都是对象。** `sortplan.orientation.inherited` 直接返回字符串。
- **设置错误是 `代码|消息`**，代码有 `A` 参数、`I` 数据无效、`J` JSON、`IO` 读写、`U` 无权限、`NF` 不存在、`NS` 状态不对。没有可识别代码时原文照显。
- **设置整份按字符串传**，内层是 PascalCase。界面只改认识的字段，其余原样带回。`baselineJson` 传上次读到的那份，后端负责三方合并。
- **发布后收到的取消不算取消。** `published: true` 就是已经落盘。

## 3. 设计系统 `mt-ui`

### 3.1 令牌接口

```rust
pub enum Scheme { Light, Dark, HighContrast }

pub struct Tokens { pub scheme: Scheme, pub surface: Surface, pub text: TextColors, /* 其余分组见 3.2 */ }

impl Tokens {
    pub fn light(accent: Hsla) -> Self;
    pub fn dark(accent: Hsla) -> Self;
    pub fn high_contrast(system: SystemColors) -> Self;
}

pub trait ActiveTokens { fn tokens(&self) -> &Tokens; }   // 给 App 实现，页面写 cx.tokens()

pub fn apply(tokens: Tokens, cx: &mut App);               // 存全局，并映射到组件库 Theme
```

- `DESIGN.md` 的颜色是 `#AARRGGBB`，GPUI 的 `rgba()` 要 `RRGGBBAA`。只准用一个 `argb(0xAARRGGBB)` 转换，别处不许手换【已验】。
- 尺寸、圆角、字号是 `mt-ui` 里的常量，不随主题变。
- `apply` 用 `Theme::update` 写入，不要用 `global_mut`，后者不会同步组件库的另一份颜色【源码】。
- 切主题：先 `Theme::change(mode)`，再 `apply`。顺序反了会被组件库自带主题盖掉。
- `Theme.font_size` 保持 16。组件库把它当 rem 基准，改成 13.5 会让所有控件一起缩小。正文字号在根节点用 `text_size(px(13.5))` 设。

### 3.2 颜色令牌表

由脚本从 `StudioTokens.xaml` 直接提取，共 86 个。`A → B` 是自上而下两档渐变，`× n` 是不透明度，`accent` 是运行时强调色，高对比列是 Windows 系统色名。

**面（`surface`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `surface.window` | `StudioWindowBrush` | #F3F4F6 | #0C0C0E | Window |
| `surface.card` | `StudioSurfaceCardBrush` | #FFFFFF | #14141A | Window |
| `surface.inset` | `StudioSurfaceInsetBrush` | #F7F7FA | #191920 | Window |
| `surface.recessed` | `StudioSurfaceRecessedBrush` | #E9EBEF | #0E0E13 | Window |
| `surface.control` | `StudioSurfaceControlBrush` | #EEEFF3 | #202029 | ButtonFace |
| `surface.toast` | `StudioToastBackgroundBrush` | #FFFFFF | #18181F | Window |
| `surface.media_stage` | `StudioMediaStageBrush` | #F3F4F6 | #0C0C0E | Window |
| `surface.hover` | `StudioHoverBrush` | #0A09090B | #10FFFFFF | Highlight |
| `surface.pressed` | `StudioPressedBrush` | #1409090B | #1AFFFFFF | Highlight |
| `surface.overlay` | `StudioOverlayBrush` | #7009090B | #8C09090B | Window |

**文字（`text`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `text.primary` | `StudioTextPrimaryBrush` | #09090B | #FAFAFA | WindowText |
| `text.secondary` | `StudioTextSecondaryBrush` | #3F3F46 | #D4D4D8 | WindowText |
| `text.tertiary` | `StudioTextTertiaryBrush` | #63636E | #9E9EA9 | GrayText |
| `text.on_accent` | `StudioTextOnAccentBrush` | 见「强调色派生」 | 见「强调色派生」 | HighlightText |

**描边（`border`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `border.subtle` | `StudioBorderSubtleBrush` | #ECECF0 | #1B1B20 | WindowText |
| `border.normal` | `StudioBorderBrush` | #E2E2E8 | #24242E | WindowText |
| `border.strong` | `StudioBorderStrongBrush` | #C8C8D2 | #363643 | WindowText |
| `border.toast` | `StudioToastBorderBrush` | #D8D8E0 | #343440 | WindowText |
| `border.media_rim` | `StudioMediaFrameRimBrush` | #1C09090B | #24FFFFFF | WindowText |
| `border.media_empty` | `StudioMediaEmptyBorderBrush` | #D4D4DC | #282833 | WindowText |

**主操作与窗口关闭钮（`action`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `action.primary` | `StudioPrimaryActionBackgroundBrush` | #09090B | #FAFAFA | Highlight |
| `action.primary_hover` | `StudioPrimaryActionHoverBrush` | #27272A | #E4E4E7 | Highlight |
| `action.primary_pressed` | `StudioPrimaryActionPressedBrush` | #3F3F46 | #D4D4D8 | Highlight |
| `action.on_primary` | `StudioPrimaryActionForegroundBrush` | #FAFAFA | #09090B | HighlightText |
| `action.caption_close` | `StudioCaptionCloseHoverBrush` | #DC2626 | #DC2626 | Highlight |
| `action.caption_close_pressed` | `StudioCaptionClosePressedBrush` | #B91C1C | #B91C1C | Highlight |
| `action.on_caption_close` | `StudioCaptionCloseForegroundBrush` | #FFFFFF | #FFFFFF | HighlightText |

**主按钮、次按钮与分段药丸（`control`，两档渐变，自上而下）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `control.primary` | `StudioPrimarySurfaceBrush` | #24242B → #111116 | #F5F5F8 → #E3E3EA | Highlight |
| `control.primary_hover` | `StudioPrimaryHoverSurfaceBrush` | #32323B → #1E1E25 | #FFFFFF → #EEEEF3 | Highlight |
| `control.primary_pressed` | `StudioPrimaryPressedSurfaceBrush` | #0B0B0F → #1A1A21 | #D4D4DD → #E2E2EA | Highlight |
| `control.button` | `StudioButtonSurfaceBrush` | #FFFFFF → #F5F5F8 | #22222B → #1A1A22 | ButtonFace |
| `control.button_hover` | `StudioButtonHoverSurfaceBrush` | #FFFFFF → #EEEEF3 | #2A2A35 → #21212A | Highlight |
| `control.button_pressed` | `StudioButtonPressedSurfaceBrush` | #EAEAF0 → #F3F3F7 | #14141A → #191920 | Highlight |
| `control.segment_active` | `StudioSegmentActiveSurfaceBrush` | #FFFFFF → #F8F8FB | #272732 → #1E1E27 | Highlight |

**语义色（`status`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `status.success` | `StudioSuccessBrush` | #16A34A | #4ADE80 | WindowText |
| `status.success_subtle` | `StudioSuccessSubtleBrush` | #16A34A × 0.09 | #4ADE80 × 0.1 | WindowText × 0.08 |
| `status.success_border` | `StudioSuccessBorderBrush` | #16A34A × 0.28 | #4ADE80 × 0.28 | WindowText × 0.25 |
| `status.warning` | `StudioWarningBrush` | #D97706 | #FBBF24 | WindowText |
| `status.warning_subtle` | `StudioWarningSubtleBrush` | #D97706 × 0.09 | #FBBF24 × 0.1 | WindowText × 0.08 |
| `status.warning_border` | `StudioWarningBorderBrush` | #D97706 × 0.28 | #FBBF24 × 0.28 | WindowText × 0.25 |
| `status.error` | `StudioErrorBrush` | #DC2626 | #F87171 | WindowText |
| `status.error_subtle` | `StudioErrorSubtleBrush` | #DC2626 × 0.09 | #F87171 × 0.1 | WindowText × 0.08 |
| `status.error_border` | `StudioErrorBorderBrush` | #DC2626 × 0.28 | #F87171 × 0.28 | WindowText × 0.25 |

**页内提示（`notice`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `notice.info` | `InfoBarInformationalSeverityBackgroundBrush` | #F4F6FA | #181A22 | Window |
| `notice.success` | `InfoBarSuccessSeverityBackgroundBrush` | #F0FDF4 | #13261B | Window |
| `notice.warning` | `InfoBarWarningSeverityBackgroundBrush` | #FFF8E6 | #292112 | Window |
| `notice.error` | `InfoBarErrorSeverityBackgroundBrush` | #FEF2F2 | #2B1618 | Window |
| `notice.info_icon` | `InfoBarInformationalSeverityIconBackground` | #2563EB | #60A5FA | WindowText |
| `notice.success_icon` | `InfoBarSuccessSeverityIconBackground` | #16A34A | #4ADE80 | WindowText |
| `notice.warning_icon` | `InfoBarWarningSeverityIconBackground` | #D97706 | #FBBF24 | WindowText |
| `notice.error_icon` | `InfoBarErrorSeverityIconBackground` | #DC2626 | #F87171 | WindowText |
| `notice.border` | `InfoBarBorderBrush` | #E2E2E8 | #2D2D38 | WindowText |
| `notice.message` | `InfoBarMessageForeground` | #27272A | #E4E4E7 | WindowText |

**顶栏（`topbar`，毛玻璃取回落色）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `topbar.capsule` | `StudioTopBarCapsuleBrush` | #D9FFFFFF | #CC141418 | ButtonFace |
| `topbar.capsule_hover` | `StudioTopBarCapsuleHoverBrush` | #EBFFFFFF | #DE22222A | Highlight |
| `topbar.capsule_pressed` | `StudioTopBarCapsulePressedBrush` | #F0EAEAF0 | #E80E0E13 | Highlight |
| `topbar.active_pill` | `StudioTopBarActivePillBrush` | #F2FFFFFF | #28FFFFFF | Highlight |
| `topbar.active_pill_border` | `StudioTopBarActivePillBorderBrush` | #2409090B | #3CFFFFFF | Highlight |
| `topbar.item_hover` | `StudioTopBarCapsuleHoverOverlayBrush` | #1209090B | #1CFFFFFF | Highlight |
| `topbar.item_pressed` | `StudioTopBarCapsulePressedOverlayBrush` | #1F09090B | #2AFFFFFF | Highlight |

**滑杆（`slider`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `slider.track` | `SliderTrackFill` | #E4E4E7 | #27272E | WindowText |
| `slider.track_hover` | `SliderTrackFillPointerOver` | #D4D4D8 | #32323B | WindowText |
| `slider.fill` | `SliderTrackValueFill` | #09090B | #FAFAFA | Highlight |
| `slider.fill_hover` | `SliderTrackValueFillPointerOver` | accent | accent | Highlight |
| `slider.thumb` | `SliderThumbBackground` | #09090B | #FAFAFA | Highlight |
| `slider.thumb_hover` | `SliderThumbBackgroundPointerOver` | accent | accent | Highlight |

**画面叠加层（`darkroom`，深浅色同值）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `darkroom.overlay` | `StudioDarkroomOverlayBrush` | #CC09090B | #CC09090B | Window |
| `darkroom.overlay_soft` | `StudioDarkroomOverlaySoftBrush` | #C809090B | #C809090B | Window |
| `darkroom.border` | `StudioDarkroomBorderBrush` | #38FFFFFF | #38FFFFFF | WindowText |
| `darkroom.wipe_line` | `StudioDarkroomWipeLineBrush` | #E6FFFFFF | #E6FFFFFF | Highlight |
| `darkroom.wipe_shadow` | `StudioMediaWipeShadowBrush` | #6609090B | #8009090B | Window |
| `darkroom.text_primary` | `StudioDarkroomTextPrimaryBrush` | #F4F4F6 | #F4F4F6 | WindowText |
| `darkroom.text_secondary` | `StudioDarkroomTextSecondaryBrush` | #D4D4D8 | #D4D4D8 | WindowText |
| `darkroom.checker` | `StudioCheckerBackdropBrush` | #50535C | #50535C | ButtonFace |

**素材分类（`category`）与示波（`scope`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `category.horizontal` | `StudioCategoryHorizontalBrush` | #5A626D | #D9DEE7 | WindowText |
| `category.vertical` | `StudioCategoryVerticalBrush` | accent | accent | Highlight |
| `category.square` | `StudioCategorySquareBrush` | #10B981 | #10B981 | WindowText |
| `category.image` | `StudioCategoryImageBrush` | #7C8CFF | #7C8CFF | WindowText |
| `category.review` | `StudioCategoryReviewBrush` | #D97706 | #FBBF24 | WindowText |
| `scope.luma` | `StudioScopeLumaBrush` | #52525E | #D4D4DC | WindowText |
| `scope.chroma` | `StudioScopeChromaBrush` | #0D9488 | #38BDF8 | Highlight |

**首页卡与键帽（`home` / `keycap`）**

| 令牌 | 对应 WinUI 键 | 浅色 | 深色 | 高对比 |
|---|---|---|---|---|
| `home.tile_hover` | `StudioHomeTileHoverSurfaceBrush` | #FFFFFF | #1A1A23 | Highlight |
| `home.tile_pressed` | `StudioHomeTilePressedSurfaceBrush` | #F7F8FA | #101015 | Highlight |
| `keycap.top` | `StudioKeycapTopBrush` | #FFFFFF | #222228 | ButtonFace |
| `keycap.bottom` | `StudioKeycapBottomBrush` | #F4F4F6 | #18181C | ButtonFace |
| `keycap.side` | `StudioKeycapSideBrush` | #D4D4D8 | #09090B | WindowText |

强调色派生：

| 令牌 | 算法 |
|---|---|
| `accent.base` | 系统强调色，或用户自定义色，回落 `#0067C0` |
| `accent.subtle` / `accent.border` | × 0.08 / × 0.45 |
| `accent.hover` | 浅色向黑、深色向白混合 6% |
| `accent.pressed` | × 0.80 |
| `text.on_accent` | 相对亮度 > 0.179 用黑，否则用白 |
| `keycap.accent_top` / `keycap.accent_side` | 向白混合 16% / 向黑混合 50% |

描边在 WinUI 里是渐变斜边。GPUI 的描边只有一种颜色【源码】，所以卡片用 `border.normal`，次按钮和分段药丸用 `border.strong`，主按钮不画描边（T4 已定）。

`mt-ui` 的主按钮底色用 `control.primary*` 渐变。`action.primary*` 是同色系纯色，只用来填组件库的 `button_primary` 字段。

### 3.3 映射到组件库

组件库的 `primary` 同时管开关、复选框、单选、选中态，`button_primary` 只管主按钮。两者必须分开设，否则开关会变成黑白，或主按钮变成强调色【已验】。

| 组件库字段 | 取自 |
|---|---|
| `background`、`foreground` | `surface.window`、`text.primary` |
| `primary`、`primary_hover`、`primary_active`、`primary_foreground` | `accent.base`、`accent.hover`、`accent.pressed`、`text.on_accent` |
| `button_primary` 及 hover、active、foreground | `action.primary`、`primary_hover`、`primary_pressed`、`on_primary` |
| `ring`、`link`、`progress_bar`、`caret` | `accent.base`，`caret` 用 `text.primary` |
| `border`、`input` | `border.normal` |
| `popover`、`popover_foreground` | `surface.card`、`text.primary` |
| `muted`、`muted_foreground` | `surface.inset`、`text.tertiary` |
| `accent`、`accent_foreground` | `surface.hover`、`text.primary`。组件库的 accent 是悬停底，不是强调色 |
| `switch`、`slider_bar`、`slider_thumb` | `surface.control`、`slider.fill`、`slider.thumb` |
| `danger`、`success`、`warning`、`info` | `status.*`，`info` 用 `notice.info_icon` |
| `selection`、`overlay` | `accent.base` × 0.30（现行用系统默认，这里取定值）、`surface.overlay` |
| `radius`、`radius_lg` | 8、12 |

`input_background()` 在深色下返回描边色混透明，不是凹槽色，`TextField` 要自己盖上 `surface.recessed`【源码】。

### 3.4 尺寸令牌

| 组 | 令牌与值 |
|---|---|
| 间距 | `xs 4`、`sm 8`、`md 16`、`lg 24`、`xl 32` |
| 圆角 | `tag 6`、`compact 7`、`control 8`、`inner 10`、`card 12`、`full` |
| 控件高 | `compact 28`、`input 32`、`button 34`、`cta 38`、`topbar 40`、`tag 22`、`segment 26`、`progress 2` |
| 字号 / 字重 | `greeting 26/600`、`title 24/600`、`counter 19/600`、`card_title 15/600`、`body 13.5/400`、`button 13/500`、`compact 12.5/500`、`caption 12/400`、`label 12/600`、`meta 11.5/400`、`badge 11/600`；另有小字 `meta_small 11`、`micro 10.5`、`badge_small 10`、`canvas_flag 9.5`、`keycap_tag 8.5`，只给元信息、角标和画布标注用 |
| 行高 | Toast 主文 19、副文 17。其余：单行控件用控件高居中，多行正文用组件库默认（T11） |
| 断点 | `narrow 760`、`medium 1080`，按内容区宽度算 |
| 字体 | 正文 `Segoe UI Variable Text`，展示 `Segoe UI Variable Display`，等宽 `Cascadia Mono`；中文回落 `Microsoft YaHei UI` |

GPUI 默认行高是字号的约 1.618 倍【源码】，单行控件里要显式设行高，否则文字撑高控件。Linux 沙盒没有这些字体，字形和换行以真机为准【待真机】。

### 3.5 动效

| 令牌 | 参数 | 用在 |
|---|---|---|
| `selection` | 弹簧，周期 68ms，阻尼 0.80 | 坞、侧栏、分段药丸 |
| `press` | 26ms，smoothstep | 按下 |
| `release` | 弹簧，58ms，0.72 | 松手 |
| `hover` | 弹簧，18ms，0.78 | 悬停 |
| `toggle` | 弹簧，17ms，0.66 | 开关形变 |
| `toast_in` | 透明度 260ms；位移弹簧 42ms，0.78 | Toast |
| `page` | 位移 92ms，透明度 78ms，曲线 `0.16,1,0.30,1` | 切页，水平 12 或垂直 6，透明度从 0.92 起 |
| `state` | 140ms | 颜色过渡 |

弹簧直接用 `gpui_kit::base::motion::Spring`：它的 `response` 就是无阻尼周期，与 WinUI 的 `Period` 同一含义，数值照抄【源码】。像素值的弹簧把 `epsilon` 设为 0.1，否则迟迟不停、一直请求新帧。

两条限制要提前知道：

- **普通元素不能整体缩放。** GPUI 只有图标（单色 SVG）支持变换矩阵【源码】。按钮按下缩到 0.96 / 0.98 做不到原样，改用下移 1px 加按下底色（B1 已定，规格见 3.6），手感等真机确认。整卡缩放 0.988 同理省去，只做位移。
- **九卡循环动画**里的位移、透明度、尺寸可以直接做；缩放改成改宽高并保持中心不动；旋转只用在图标或自绘路径上。循环放在样板页之后的概览页做，地基只提供 `LoopKeyframes` 取值函数和测试。

系统关闭动画时直接到终态。组件库启动时会读 Windows 的动画开关，只读一次【源码】，运行中变更要由外壳重新调 `apply_system_reduce_motion`。

### 3.6 首批组件规范

地基做下面 16 个。其余（`Slider`、`NumberField`、`ColorField`、`PathField`、`QueueList`、`MediaGrid`、`MediaStage`、`CanvasSurface` 等）跟着第一个用到的样板页做。

| 组件 | 构造与必填 | 规格 | 状态 |
|---|---|---|---|
| `Button` | `Button::new(id, label)`，变体 `primary/secondary/compact/ghost/danger/cta`，`.icon()`、`.busy()`、`.on_click()` | 高和圆角见 `DESIGN.md` 按钮规范 | 常态、悬停、按下、聚焦、禁用、忙碌 |
| `IconButton` | `IconButton::new(id, icon, tooltip)`，提示必填并兼作无障碍名 | 28×28，圆角 7，图标 14 | 同上 |
| `Segmented` | `Segmented::new(id, items, selected)`，`.on_change()` | 槽圆角 8、内边距 2；项高 26、圆角 6；药丸用 `selection` 滑动 | 悬停、选中、禁用 |
| `Switch` | `Switch::new(id, checked, label)` | 36×20，旋钮 14。用 base 层的开关自己画，组件库的旋钮是 16【源码】 | 四态加禁用 |
| `Checkbox` | `Checkbox::new(id, checked, label)` | 组件库默认，颜色走映射 | 同上 |
| `TextField` | `TextField::new(id, &state)`，`.error()`、`.prefix()` | 高 32，圆角 8，凹槽底；错误文字在下方 | 悬停、聚焦、错误、禁用、只读 |
| `Select` | `Select::new(id, &state)` | 高 32，圆角 8 | 展开、禁用、空列表 |
| `Card` | `Card::new()`，`.padding()` | 圆角 12，内边距 16，1px 描边。卡片不套卡片 | — |
| `SettingRow` | `SettingRow::new(id, title, control)`，`.note()` | 内边距 `0,12`；宽 < 560 时控件折行，开关不折 | — |
| `Disclosure` | `Disclosure::new(id, title, open)` | 头高 36，圆角 8 | 展开、收起 |
| `PageScaffold` | `PageScaffold::new(title)`，`.subtitle()`、`.actions()`、`.insets()`、`.body()` | `insets` 传 `layout.rs` 里该页的常量，数值在 `DESIGN.md`「页面边距档位」；`body` 的闭包收到 `WidthClass::{Narrow, Medium, Wide}` | — |
| `Badge` | `Badge::new(text, tone)`，色调 `neutral/accent/success/warning/error` | 高 22，圆角 6，内边距 `8,2` | — |
| `ProgressLine` | `ProgressLine::new(id, Option<f32>)` | 高 2；`None` 走不定进度 | 有值、不定 |
| `EmptyState` | `EmptyState::new(icon, title, hint)` | 图标盒 44，圆角 12 | — |
| `InlineNotice` | `InlineNotice::new(severity, title, message)`，`.action()` | 底色用 `notice.*` | 四种级别 |
| `ConfirmDialog` | `confirm(ConfirmSpec { title, consequence, confirm, cancel, danger, on_confirm }, window, cx)` | `consequence` 必填；圆角 12，其余尺寸用组件库默认 | — |

按钮按下（B1）：

| 变体 | 按下底色 |
|---|---|
| `primary`、`cta` | `control.primary_pressed` |
| `secondary`、`compact`、`IconButton` | `control.button_pressed` |
| `ghost` | `surface.pressed` |
| `danger` | `status.error_subtle` |

- 按下时整个按钮连文字下移 1px，按 `press` 26ms 到位；松手按 `release` 弹回。下移不能挤动旁边的元素。
- 键盘按下同样有效。禁用和忙碌时不动、不变色。
- 系统关闭动画时不下移，只变底色。
- 所有按钮共用一个按下样式函数，组件里不许各写一份。

共同约定：

- 每个可操作控件必须传 `id`，它同时作为 `accessibility_id`，沿用旧版 AutomationId。
- 组件不读业务状态，不启动任务，只回调。
- 图标统一走 `mt_ui::Icon` 枚举，不在页面写图标路径。首批对照：

| 用途 | Lucide 名 | 用途 | Lucide 名 |
|---|---|---|---|
| 概览 | `house` | 媒体解析 | `link` |
| 收卡台 | `card-sim` | 老板键 | `keyboard` |
| 素材整理 | `folder-open` | 设置 | `settings` |
| 时间线转换 | `chart-gantt` | 搜索 | `search` |
| 分离 LUT | `blend` | 切换主题 | `sun-moon` |
| 批量水印 | `stamp` | 侧栏开关 | `panel-left` |
| 照片拼版 | `layout-grid` | 删除 | `trash` |
| 格式转换 | `arrow-right-left` | 历史 | `rotate-ccw-clock` |

以上文件名在 `gpui-kit-assets 1.2.0` 里都存在【已验】。

### 3.7 gallery

`mt-gallery` 一屏滚动列出全部组件，顶部可切浅色、深色、高对比，拖窗口看三档宽度。每个组件给出 3.6 表里的全部状态。它是真机验收和截图对照的入口，不连后端。

## 4. 外壳 `mt-app`

### 4.1 页面注册

`PageId` 枚举，带四个只读属性：键（`home` 等，与旧设置的 `LastPage` 一致）、标题、图标、AutomationId。三种顺序各自写死，来源见 `DESIGN.md`「外壳」：

| 顺序 | 用途 |
|---|---|
| 导航顺序 | 坞、侧栏、切页方向 |
| 快捷键顺序 | `Alt+1~9`、`Alt+0`、`Alt+-` |
| 侧栏分组 | 工作台、素材管线、辅助工具，设置钉底 |

```rust
pub trait StudioPage: Render {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) where Self: Sized;
    fn on_leave(&mut self, cx: &mut Context<Self>) where Self: Sized;
    fn blocks_shell_shortcuts(&self, cx: &App) -> bool { false }
}
```

页面首次打开才创建，之后一直保留。地基阶段 11 个页面都用同一个占位页，只显示标题和「尚未迁移」。

### 4.2 导航

- 侧栏与坞互斥：侧栏打开时不显示坞。坞的几何和显示条件照 `TopNavDockMotion.cs`、`TitleBarLayoutCalculator.cs` 移植成纯函数，先写测试再接界面。
- 命中判断按目标布局算；弹簧没停时，指针仍在旧范围内就保持原项，否则会来回跳。
- 切页时，坞图标、侧栏指示条、页面位移同时动。再点当前页只做图标脉冲。
- 更新安装中禁止切页。

### 4.3 标题栏

- 窗口选项用 `appears_transparent: true`，`app_owns_titlebar_drag: true`。
- 拖拽区和三个窗口键用 `window_control_area`，Windows 上由系统处理点击【源码】。
- 窗口关闭要拦 `on_window_should_close`，自定义关闭键和系统关闭走同一条路。
- **拖拽区要垫在交互控件下面，交互控件必须 `.occlude()`。** 命中测试会把重叠的区域都算上，不遮挡的话点按钮会变成拖窗口【源码】。
- 毛玻璃做不了，用 `topbar.capsule` 的回落色。

### 4.4 任务中心

`TaskHub` 是可跨线程的普通结构体，语义照 `StudioTaskHub.cs`：

| 方法 | 行为 |
|---|---|
| `begin(page, title, show) -> Result<TaskHandle, HubError>` | 正在退出或正在准备安装时拒绝 |
| `TaskHandle::report(percent: Option<f64>, detail)` | 百分比夹在 0~100，非有限数当作无总量 |
| `TaskHandle` 丢弃 | 注销任务 |
| `TaskHandle::shutdown() -> CancelToken` | 退出时统一取消，直接传给后端调用 |
| `snapshot()` | 按创建顺序 |
| `try_reserve_install() -> Option<Reservation>` | 有任务就失败；与 `begin` 共用一把锁 |
| `stop()` | 置退出、触发取消，返回等全部任务结束的 future |

外壳每 150ms 取一次快照刷新标题栏胶囊，不让每次进度都触发重画。胶囊文案规则在 `DESIGN.md`。

### 4.5 Toast

- `toast(ToastSpec { message, severity, subtitle })`，任何页面都能调，内部排队。
- 同时只显示一条，2600ms 后退场 260ms，再显示下一条。最多排 8 条，超出丢弃。
- 严重级别必须显式传。旧版按关键词猜级别的做法不搬。
- 圆角用 `full`，单行多行都是胶囊形。只有错误换红描边。
- 挂在外壳最上层，不用组件库的 `Notification`。

### 4.6 系统能力

地基只定义 trait 和假实现，Windows 实现由本地侧在 `mt-platform` 补：

```rust
pub trait SystemAppearance: Send + Sync {
    fn accent(&self) -> Option<u32>;               // 0xRRGGBB
    fn high_contrast(&self) -> Option<SystemColors>;
}
```

轮询间隔照旧版 2 秒。托盘、单实例、开机自启不在地基范围。

### 4.7 快捷键

`Ctrl+K` 命令面板、`Ctrl+/` 和 `?` 快捷键速查、`Alt+数字` 直达、`Esc` 关闭浮层。输入框聚焦时，除 `Esc` 外都不响应。页面 `blocks_shell_shortcuts` 为真时全部让路。

## 5. xtask

### 5.1 命令

| 命令 | 做什么 |
|---|---|
| `cargo xtask ops` | 扫描后端源码，生成 `mt-contract/src/ops.rs` 和 `ops.lock` |
| `cargo xtask contract` | 见 5.3 |
| `cargo xtask rules` | 见 5.4 |
| `cargo xtask ci` | 依次跑 fmt、clippy、Windows 目标检查、测试、contract、rules |

### 5.2 扫描规则

读 `rust/lut-backend/src/operations/*/mod.rs` 里的 `const OPERATIONS`。当前应得 20 个模块、481 个名字、无重复【已验】。数目对不上就停下来看，不要改成「大于零就行」。

### 5.3 契约检查

- 类型化操作的名字都在注册表里。
- 生成文件与后端源码一致，忘了重新生成就报错。
- D1 的「只增不改」：`ops.lock` 里已有的名字不许消失。新增名字放行并列出来。字段改动查不出，靠评审和真实 DLL 往返测试。

### 5.4 规则检查

| 规则 | 范围 |
|---|---|
| 不许直接引用 `gpui`、`gpui_component`、`gpui_fast` | 全部 crate |
| 不许出现 `rgb(`、`rgba(`、`hsla(`、`#RRGGBB` | 除 `mt-ui/src/tokens.rs` |
| 不许用 `gpui_kit::component` | 除 `mt-ui`、`mt-app` 的初始化处 |
| 不许 `extern "C"`、`libloading` | 除 `mt-backend`、`mt-fake-dll` |
| 每个组件文件都在 gallery 里出现 | `mt-ui/src/components` |

确需例外时，在该行写 `// xtask-allow: 原因`。

## 6. 施工顺序与验收

环境准备：Rust 1.101.0、`x86_64-pc-windows-msvc` 目标。Windows 上装 VS 生成工具；Linux 上要 `llvm`（用到 `llvm-rc`）和 `GPUI_COOKBOOK.md` 第 1 节列的包。

每步单独提交，过了验收再做下一步。3 和 4 依赖 1；5 依赖 4；6 依赖 5；2 可以与 3、4 并行。

| 步 | 做什么 | 验收：自动 | 验收：【待真机】 |
|---|---|---|---|
| **1 骨架** | 目录、清单、空 crate、`xtask rules` | Windows 目标 `cargo check --workspace` 通过；故意写一句 `gpui::` 会被拦下 | 空窗口能打开和关闭 |
| **2 契约生成** | `xtask ops`、`xtask contract` | 得到 481 个名字；删掉一个会报错；加一个只提示 | — |
| **3 契约与后端** | 2.1~2.4，假 DLL，假后端 | 2.2 的五条规则各有测试；缓冲释放计数归零 | 见 6.1 |
| **4 令牌** | 3.1~3.5 | 86 个颜色三套都有值；`primary` 与 `button_primary` 分开；窗口底色亮度浅色 > 220、深色 < 40 | 真实字体、系统强调色、高对比 |
| **5 组件与 gallery** | 3.6、3.7 | 每个组件：点击回调一次、禁用不回调；按钮按下时位置下移 1px、底色按 3.6 的表变化、相邻元素不动、键盘可触发、有无障碍名；gallery 浅深两套截图 | 100%、150%、200% 缩放，中文输入法，按下和药丸手感，读屏 |
| **6 外壳** | 第 4 节 | 见 6.2 | 见 6.3 |

### 6.1 真实 DLL 往返【待真机】

`tests/real_dll.rs` 默认忽略，设了 `MT_BACKEND_DLL` 才跑：

1. 版本等于 2；换一个不存在的路径，得到 `Load` 错误，不崩溃。
2. `settings.accent.normalize` 与 `format.catalog.targets` 正常返回，能解析成 2.4 的类型。
3. `settings.store.commit` 写入临时目录，带一个不认识的字段，读回来还在。
4. 未知操作得到 `Failed`。
5. `format.convert` 转一段测试音频：收到进度；中途取消后没有残留 `.mtconv_` 临时文件。
6. 连续调用 1 万次，进程内存不持续上涨。

### 6.2 外壳自动验收

- 点坞和侧栏能到 11 个页面；切走再回来，页面实体没有重建。
- `Alt` 组合键按快捷键顺序；输入框聚焦时不触发。
- 宽度变化时坞按 4.2 的条件出现和消失；坞几何函数与旧版单元测试的数值一致。
- 任务：开始、进度、结束后胶囊消失；有任务时预留安装失败；退出时收到取消并等到任务结束。
- Toast：连发 10 条，按顺序显示前面的，不重叠；错误描边为红。
- 关闭窗口先停任务，再退出。

### 6.3 外壳真机验收【待真机】

- 拖动标题栏、双击最大化、贴边吸附、最大化按钮的布局菜单。
- 点坞和圆钮不会误拖窗口。
- 跨显示器拖动、插拔显示器、改缩放比例不崩（对应 `PLAN.md` R1）。
- 主题跟随系统切换，浅深切换不闪。
- 高对比、关闭动画两个系统开关生效。

### 6.4 截图办法

Linux 上可以离屏出图：用 `HeadlessAppContext::with_platform` 配 `platform::current_headless_renderer`，再 `capture_screenshot`。需要软件 Vulkan（`mesa-vulkan-drivers`）和中文字体，测试要写成 `harness = false`。中文、渐变、组件库按钮和输入框都能正常出图【已验】。

Windows 平台没有无头渲染器【源码】，真机截图用实际窗口。Linux 截图只用来看布局和颜色，不能证明 Windows 上的显示。

## 7. 地基完工的标准

全部满足才开样板页：

- [ ] `cargo xtask ci` 全过
- [ ] 6.1 和 6.3 有真机记录，没做的项写「未验」
- [ ] 真机上 gallery 三套主题截图入档
- [ ] 阶段 0 引擎已选定，并用选定的引擎重跑一遍上面三条
- [x] `DESIGN.md` 决定清单 T1~T12、B1 都有结论
- [ ] 按钮按下手感有真机确认

## 8. 本图纸没有验证的

- 完整的 `desktop/` 工程没有建过。验证过的只有第 2 节的契约与 FFI 样例、第 3 节的颜色转换和主题映射样例、换引擎、一张离屏截图。
- 16 个组件、外壳、`xtask` 都还没有代码，签名在实现时可以微调，改了请回写本文。
- 所有 Windows 上的实际运行行为。
