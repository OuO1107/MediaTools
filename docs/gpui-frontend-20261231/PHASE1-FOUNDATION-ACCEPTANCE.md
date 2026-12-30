# 阶段 1 地基验收报告（MT-GPUI-FRONTEND-20261231）

- **时间**：2026-12-31（Asia/Shanghai，UTC+8）
- **分支**：`OuO1107/gpui-frontend-20261231`（基于 `origin/OuO1107/onnx-rust-20261230 @ 7637171`）
- **引擎与工具链**：`gpui-kit = "=1.2.0"`（`gpui-fast 0.1.25` + `[patch.crates-io]` 上游 PR #321 补丁 `desktop/patches/gpui-fast-windows`），Rust `1.101.0`（`x86_64-pc-windows-msvc`）
- **真机环境**：办公室 Windows 10 Pro 19045 主机，单屏 `3840×2160`（工作区 `3840×2100`，150% 缩放 / 144 DPI）

---

## 一、阶段 0 有条件通过项收口核验（王姐 + 网页 Gemini Neon 5 条条件）

| 条件 | 要求 | 收口证据 | 状态 |
|---|---|---|---|
| **1** | `[patch.crates-io]` 落盘到 `desktop/Cargo.toml`，用 `Cargo.lock` 核验补丁生效，统一路径口径 | `desktop/Cargo.toml` 已配置 `gpui-fast-windows = { path = "patches/gpui-fast-windows" }`；`desktop/Cargo.lock:2761` 无 `source = "registry+..."` 字段指向本地补丁；`cargo tree -p mt-ui -i gpui-fast-windows` 输出 `gpui-fast-windows v0.1.25 (F:\...\desktop\patches\gpui-fast-windows)`；`PHASE0-ENGINE-DECISION.md` 与 `PATCH_NOTES.md` 路径口径已统一（提交 `ae0727b`、`0fc3345`）。 | 已收口 |
| **2** | 订正官方 0.3.0 崩溃归因措辞（`all`/`timer` 触发点为 `window_verify.rs:67:31` `unwrap`，仅 `task` 为 `blink_cursor.rs:185:22` 撞车） | 已订正落盘 `docs/gpui-frontend-20261231/PHASE0-ENGINE-DECISION.md`（提交 `ae0727b`）。 | 已收口 |
| **3** | 引用 v1.0.139 `79/120` 时补齐横向参考口径说明 | 已补齐落盘 `docs/gpui-frontend-20261231/PHASE0-ENGINE-DECISION.md`（提交 `ae0727b`）。 | 已收口 |
| **4** | 阶段 1 `mt-gallery` 真机验收必须在办公室主桌面补两项实测：真实微软拼音候选窗选词提交、真实系统贴边吸附（Win+方向键 Snap）；双屏挂阶段 2/切换前门禁，物理屏音画同步归阶段 3a | 已在办公室主桌面完成实测，见下方第四节与 `phase1/main-desktop-verify.json`、截图 `gallery-main-ime-candidate.png` / `gallery-main-ime-committed.png` / `gallery-main-snap-left.png` / `shell-main-snap-left.png`。双屏与物理屏音画同步已分别记账。 | 已收口 |
| **5** | 将分支 `OuO1107/gpui-frontend-20261231` 推上 GitHub 便于远程核查 | 已推送并持续跟踪 `origin/OuO1107/gpui-frontend-20261231`。 | 已收口 |

补丁生效原始命令输出：

```text
$ cargo tree -p mt-ui -i gpui-fast-windows
gpui-fast-windows v0.1.25 (F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend\desktop\patches\gpui-fast-windows)
└── gpui-fast-platform v0.1.25
    └── gpui-kit v1.2.0
        └── mt-ui v0.1.0

$ Select-String -Path desktop\Cargo.lock -Pattern 'name = "gpui-fast-windows"' -Context 0,3
> Cargo.lock:2761:name = "gpui-fast-windows"
  Cargo.lock:2762:version = "0.1.25"
  Cargo.lock:2763:dependencies = [
  Cargo.lock:2764: "accesskit 0.25.2",
```

---

## 二、工作区落地清单（对应 `FOUNDATION.md` 第 1~5 节）

- **`desktop/Cargo.toml` & `desktop/Cargo.lock` & `desktop/rust-toolchain.toml`**：`resolver = "3"`、`edition = "2024"`、`unsafe_code = "deny"`、`unwrap_used = "deny"`、`dbg_macro = "deny"`、`panic = "unwind"`。
- **`desktop/xtask`**：
  - `cargo xtask ops`：扫描 `rust/lut-backend/src/operations/*/mod.rs`，精确得到 **20 个模块、481 个操作、0 重复**，生成 `crates/mt-contract/src/ops.rs`（带 `#[rustfmt::skip]`）与 `crates/mt-contract/ops.lock`。
  - `cargo xtask contract`：校验 D1 只增不改、生成文件一致性与全部类型化 `Operation::NAME`。
  - `cargo xtask rules`：校验 5 条架构硬规则（禁直接引用 `gpui`/`gpui_fast`/`gpui_component`、禁 `tokens.rs` 外硬编码色值、禁 `mt-ui` 外直接使用 `gpui_kit::component`、禁 `mt-backend`/`mt-fake-dll` 外 `extern "C"`/`libloading`、全部 16 个组件必须出现在 `mt-gallery`）。
  - `cargo xtask ci`：顺序执行 `fmt`、`clippy -D warnings`、`x86_64-pc-windows-msvc` 目标检查、`test --workspace`、`contract`、`rules`。
- **`desktop/crates/mt-contract`**：信封协议（`Envelope`）、批次统一收敛结果（`BatchItemOutcome`）、错误分类（`BackendError` / 设置错误码拆分）、481 操作常量（`ops.rs`）、首批类型化操作（`settings.*` / `format.*` 共 11 个）。
- **`desktop/crates/mt-backend` & `mt-fake-dll`**：`Backend` / `BackendExt` / `CallControl` / `CancelToken`、`NativeBackend`（FFI 五条硬规则 + 零泄漏分配计数测试）、`FakeBackend`（测试替身）。
- **`desktop/crates/mt-ui`**：
  - 86 项语义色令牌（浅色/深色/高对比三套完整定义，含 T4 双色垂直渐变、T5 `notice.info_icon`、T8 高对比滑杆与通知图标规则、`primary` 强调色与 `button_primary` 黑白主按钮分离）。
  - `layout.rs`（T1 设置宽 800、T2 逐页边距档位、T11 单行控件按高居中、`WidthClass::{Narrow, Medium, Wide}`）。
  - `motion.rs`（5 组弹簧参数、B1 唯一共用按下样式函数 `apply_button_press` 下移 `1px` + 按下底色、D7 首页九卡循环关键帧采样器 `LoopKeyframes`）。
  - `icons.rs`（32 个 `Icon` 枚举，全部核验存在于 `gpui_kit::assets::AllAssets`）。
  - 全部 16 个基础组件：`Button`、`IconButton`、`Segmented`、`Switch`（基于 `gpui_kit::base::Switch` 自绘 36×20 / 旋钮 14）、`Checkbox`、`TextField`（覆盖 `surface.recessed` 凹槽底）、`Select`、`Card`、`SettingRow`、`Disclosure`、`PageScaffold`、`Badge`、`ProgressLine`、`EmptyState`、`InlineNotice`、`ConfirmDialog`（T7 `consequence` 必填、圆角 12）。
  - 签名微调回写说明：`TextField::new(id, &state)` 与 `Select::new(id, &state)` 均以 `id` 为首参以对齐 `FOUNDATION.md` §3.6「每个可操作控件必须传 `id`」约定；`ConfirmSpec` 新增 `on_confirm: ConfirmHandler` 字段承载确认回调。
- **`desktop/crates/mt-gallery`**：一屏展示全部 16 个基础组件与全部状态，顶部支持浅色/深色/高对比切换，支持 `--theme` / `--width` / `--height` / `--focus-ime` 启动参数，输入框变化实时回显并向 stderr 输出 `gallery_ime_text=...`。
- **`desktop/crates/mt-app`**：
  - 11 页 `PageId` 注册表（严格区分导航顺序、T10 快捷键顺序 `Alt+1..9/0/-` 与侧栏三分组+设置钉底）；首次进入懒创建并持久保留实体。
  - `shell/dock.rs`：按 `TitleBarLayoutCalculator.cs` 与 `TopNavDockMotion.cs` 移植的纯函数与单元测试。
  - `shell/titlebar.rs`：透明自绘标题栏（`appears_transparent: true`、`app_owns_titlebar_drag: true`、T12 不限 `window_min_size`），底层拖拽区垫底，品牌胶囊/悬浮坞/右侧圆钮/任务胶囊/窗口三键胶囊全部 `.occlude()` 屏蔽拖拽穿透。
  - `shell/sidebar.rs`、`shell/palette.rs`（`Ctrl+K` 命令面板 + `Ctrl+/`/`?` 快捷键速查，列表可滚动裁切不溢出）、`shell/toast.rs`（单条顺序展示、最多排 8 条、胶囊形圆角、错误红描边）、`task_hub.rs`（150ms 轮询、安装预留互斥锁、关窗 `on_window_should_close` 取消并等待任务排空）。

---

## 三、自动化验收结果（`FOUNDATION.md` §6 / §6.1 / §6.2）

### 3.1 `cargo xtask ci` 全绿（24 项自动测试 0 失败）

- `cargo fmt --all -- --check`：通过
- `cargo clippy --workspace --all-targets -- -D warnings`：通过（0 警告）
- `cargo check --workspace --target x86_64-pc-windows-msvc`：通过
- `cargo test --workspace`：
  - `mt-contract` 单元测试：3 passed / 0 failed
  - `mt-backend` 单元测试 + `tests/abi.rs`（FFI 五条硬规则 + 跨 FFI panic 拦截 + 0 缓冲泄漏）：4 passed / 0 failed
  - `mt-ui` 单元测试（色板亮度、T8、ARGB、动画曲线、32 图标存在性）：7 passed / 0 failed
  - `mt-ui/tests/components.rs` UI 集成测试：2 passed / 0 failed（覆盖主/副按钮配色分离；`Button` 鼠标按下与键盘空格/回车按下期间精确下移 `1px`、相邻兄弟元素坐标零变动、松手复原且**只触发 1 次回调**；禁用/忙碌按钮不动且不回调；`IconButton` / `Segmented` / `Switch` / `Checkbox` / `Disclosure` / `TextField` 中文输入与无障碍名验证）
  - 说明：按 `FOUNDATION.md` §6.4，Windows 平台无 GPUI 无头渲染器，因此不单独建离屏截图测试 `mt-ui/tests/snapshots.rs`，真实界面截图统一通过 `mt-gallery` 真机窗口抓图验收（见第四节）。
  - `mt-app` 单元测试（坞几何/宽度阈值、Toast 队列、TaskHub 生命周期与关窗排空）：5 passed / 0 failed
  - `mt-app/tests/shell.rs` 外壳 UI 集成测试：3 passed / 0 failed（顶栏坞+齿轮+侧栏遍历全部 11 页且页面实体编号不变；T10 全部 11 个 `Alt` 快捷键顺序正确且命令面板聚焦输入时屏蔽切页仅 `Esc` 关闭；TaskHub 任务胶囊跳转/安装锁与连发 10 条 Toast 顺序展示）
- `cargo xtask contract`：通过（20 模块 / 481 操作 / 11 个类型化操作，0 缺失）
- `cargo xtask rules`：全部架构规则检查通过

### 3.2 负向规则拦截实测（`FOUNDATION.md` §6 第 1~2 步）

- 临时在 `crates/mt-app/src/commands.rs` 写入 `gpui::px(1.0)` -> `cargo xtask rules` 退出码 `1`，准确报 `crates/mt-app/src/commands.rs:23: 禁止直接引用 gpui::，必须经 gpui_kit:: 引入`（已还原）。
- 临时在 `crates/mt-contract/ops.lock` 追加 `deleted.legacy.op` 模拟后端删操作 -> `cargo xtask contract` 退出码 `1`，准确报 `违反 D1 只增不改：ops.lock 中以下操作已从后端消失：deleted.legacy.op`（已还原）。

### 3.3 真实 DLL 六项往返（`FOUNDATION.md` §6.1）

测试对象：`D:\muse\MediaTools-gpui-skeleton\backend\rust_lut_backend.dll`（与 v1.0.139 同 SHA-256 `9E948F343CAC3BD236F57CBC88EECAD19CCD8212031E5CDF030693576530B964`）+ `D:\muse\ffmpeg-801-bin\ffmpeg.exe` + `D:\muse\perf-test-lib\_perf\rust-svc-20261230\input\wave-test.wav`：

```text
$ MT_BACKEND_DLL=D:\muse\MediaTools-gpui-skeleton\backend\rust_lut_backend.dll cargo test -p mt-backend --test real_dll -- --ignored --nocapture
real_dll_six_point_roundtrip: 10,000 次往返耗时 0.11s；WorkingSet 8.39 MiB -> 8.39 MiB (delta +0.0 KiB)
real_dll_six_point_roundtrip: 全部 6 项通过（含 10,000 次连续往返）
test real_dll_six_point_roundtrip ... ok (finished in 2.02s)
```

六项逐一核对：
1. ABI 版本 = 2；不存在路径返回 `BackendError::Load`，不崩溃。
2. `settings.accent.normalize` (`" #0078d4 "` -> `"#0078D4"`) 与 `format.catalog.targets` (`audio` 含无损 `flac`) 正确解析。
3. `settings.store.commit` / `read` 写入临时目录并完整保留未知嵌套字段（含中文）。
4. 未知操作 `unknown.op.check` 返回 `BackendError::Failed`（含「未知后端操作」）。
5. `format.convert` 转换测试音频正常输出 `.flac` 并收到进度；收到首条进度立即取消，输出目录零 `.mtconv*` 残留。
6. 预热 200 次后连续调用 10,000 次耗时 `0.11s`，进程工作集 `8.39 MiB -> 8.39 MiB`（`delta +0.0 KiB`）。

---

## 四、Windows 真机与截图验收记录（`FOUNDATION.md` §3.7 / §6.3 + 阶段 0 条件 4）

### 4.1 隔离虚拟桌面截图与标题栏 `WM_NCHITTEST` 分区（完整记录见 `phase1/isolated-verify.json`）

- **`mt-gallery` 三套主题与窄宽断点**（全部干净打开并 `WM_CLOSE` 退出码 `0`）：
  - 浅色宽窗（1180×860）：`phase1/gallery-light.png`、`phase1/gallery-light-bottom.png`（全部 16 个组件可见，浅色明亮无大面积灰底，主按钮黑白与开关强调色分离清晰）
  - 深色宽窗（1180×860）：`phase1/gallery-dark.png`（凹槽底输入框、对比度、通知块与图标清晰）
  - 高对比宽窗（1180×860）：`phase1/gallery-high-contrast.png`（黑底高对比边框与青/绿高亮，符合 T8）
  - 窄窗断点（720×860）：`phase1/gallery-narrow.png`（页头操作区与 `SettingRow` 自动折行，开关保持同行不折）
- **`mt-app` 外壳实拍**（全部干净退出码 `0`）：
  - 浅色悬浮坞：`phase1/shell-light-dock.png`
  - 深色侧栏展开（悬浮坞互斥隐藏）：`phase1/shell-dark-sidebar.png`
  - `Ctrl+K` 命令面板（已修自查发现的末行溢出，列表裁切可滚动）：`phase1/shell-palette.png`
  - Toast 胶囊提示：`phase1/shell-toast.png`
  - 窄窗（820×720，顶栏坞按阈值自动隐藏）：`phase1/shell-narrow.png`
- **`mt-app` 透明标题栏 7 区 `WM_NCHITTEST` 实测（144 DPI / 150% 缩放）**：
  - 顶栏空白拖拽区 `(230, 28)` -> **`2` (`HTCAPTION`)**（支持拖动与双击最大化）
  - 左上品牌/侧栏按钮 `(36, 28)` -> **`1` (`HTCLIENT`)**（`.occlude()` 拦截成功，不误拖窗口）
  - 中央悬浮坞 `(620, 28)` -> **`1` (`HTCLIENT`)**（`.occlude()` 拦截成功，不误拖窗口）
  - 右侧圆钮（搜索）`(992, 28)` -> **`1` (`HTCLIENT`)**（`.occlude()` 拦截成功，不误拖窗口）
  - 最小化键 `(1136, 28)` -> **`8` (`HTMINBUTTON`)**
  - 最大化键 `(1170, 28)` -> **`9` (`HTMAXBUTTON`)**
  - 关闭键 `(1204, 28)` -> **`20` (`HTCLOSE`)**
  - `SC_MAXIMIZE` -> `IsZoomed == true`；`SC_RESTORE` -> `IsZoomed == false`；`WM_CLOSE` -> 干净退出码 `0`。

### 4.2 办公室主桌面实测（阶段 0 验收条件第 4 条，完整记录见 `phase1/main-desktop-verify.json`）

1. **真实系统贴边吸附（Win+方向键 Snap，工作区 `3840×2100`）**：
   - `mt-gallery`：初始 `[1024, 390, 2816, 1676]` (`1792×1286`) -> `Win+Left` 精准贴左半屏 `[-10, 0, 1930, 2110]` (`1940×2110`，见 `phase1/gallery-main-snap-left.png`) -> 首次 `Win+Right` 还原至 `[1024, 390, 2816, 1676]` -> 二次 `Win+Right` 精准贴右半屏 `[1910, 0, 3850, 2110]` (`1940×2110`，见 `phase1/gallery-main-snap-right.png`) -> 干净退出 `0`。
   - `mt-app`（透明自绘标题栏）：初始 `[979, 435, 2861, 1676]` (`1882×1241`) -> `Win+Left` 精准贴左半屏 `[-10, 0, 1930, 2110]`（见 `phase1/shell-main-snap-left.png`）-> 首次 `Win+Right` 还原 -> 二次 `Win+Right` 精准贴右半屏 `[1910, 0, 3850, 2110]`（见 `phase1/shell-main-snap-right.png`）-> 干净退出 `0`。
2. **真实微软拼音输入法候选窗选词提交（`mt-gallery --focus-ime`）**：
   - 线程键盘布局 `0x8040804`（微软拼音中文模式，`open_status=1, conv_mode=1`）。
   - 硬件级 `SendInput` 键入 `ceshi` -> 实时在焦点 `TextField` 光标正下方弹出真实 Windows 微软拼音候选窗（`1 测试 2 侧视 3 侧石 ...`，输入框内带下划线预编辑串 `ce'shi`，见 `phase1/gallery-main-ime-candidate.png`）。
   - 键入 `1` 选词提交 -> 候选窗收起，输入框与下方回显同步变为 `测试`（见 `phase1/gallery-main-ime-committed.png`），stderr 捕获 `gallery_ime_text="测试"`，窗口干净退出 `0`。

---

## 五、如实登记「未验」与留档门禁项

按「没验直说、不把未验当通过」原则，以下项目当前为 **未验 / 延后至指定阶段**：

1. **双屏跨显示器拖动与显示器插拔**（`FOUNDATION.md` §6.3 / `PLAN.md` R1）：本机为单屏环境，**未验**；已按阶段 0 验收条件第 4 条挂为阶段 2 / 正式切换前硬门禁。
2. **物理屏音画同步**：归阶段 3a 分离 LUT 页验收，当前 **未验**。
3. **100% / 200% 多档 DPI 切换**：本次在 150% DPI（144 dpi）真机通过，100% 与 200% 两档 **未验**。
4. **Windows 系统主题实时跟随、系统高对比/关闭动画运行中动态响应**：`FOUNDATION.md` §4.6 明确地基只定义 `SystemAppearance` trait 与假实现，Win32 真实监听归阶段 2 `mt-platform`；阶段 1 已验浅/深/高对比切换与无动画逻辑，运行中实时跟系统变更 **未验**。
5. **按钮 B1 按下主观手感与 Win11 最大化按钮悬停 Snap Layout 浮层**：自动化测试已证按下精确下移 `1px`、兄弟 0 位移、松手复原，真机 `WM_NCHITTEST` 已证最大化按钮返回 `HTMAXBUTTON=9`；B1 按下主观手感列为阶段 2 早期主人真机确认项，Snap Layout 浮层因当前办公室主机为 Win10（19045）无此功能，待 Win11 真机补验（**未验**）。
6. **读屏软件（Narrator / NVDA）UIA 实机朗读**：全部可操作控件已配齐 `Role`、`accessibility_id`、`aria_label` 并在集成测试校验，实机读屏朗读 **未验**。
