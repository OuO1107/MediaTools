# 阶段 2 样板页验收报告（MT-GPUI-FRONTEND-20261231）

- **时间**：2026-12-31（Asia/Shanghai，UTC+8）
- **分支**：`OuO1107/gpui-frontend-20261231`（基于阶段 1 批复点 `95c7e35` 推进）
- **关键提交**：
  - `4e4729a`：阶段 1 细审 3 条订正收口（Win10 19045 系统版本、FOUNDATION §3.6 签名回写、`app_state.rs` 注释）
  - `025ebe6`：`mt-contract`（73 个类型化操作）、`mt-platform`、`mt-services` 与 D2 加密音乐 `.NET 10` 独立小进程
  - `4baa190`：`mt-ui` 补齐 7 个样板组件（共 23 个）与 60 个 Lucide 图标，`mt-gallery` 全量展示
  - `3f8636d`：`mt-app` 运行时接线与 3 个样板页（格式转换、设置、照片拼版）及 4 组 UI 集成测试
  - 本报告随末次视觉修补（深色强调文字对比度、照片拼版首帧自动适应与渐进预览解码）、`GPUI_COOKBOOK.md` 定稿及 11 张隔离桌面实拍图同提交落盘
- **真机环境**：办公室 Windows 10 Pro 19045 主机，单屏 `3840×2160`（150% 缩放 / 144 DPI），系统 DWM 强调色 `#4C4A48`（深灰），Rust `1.101.0`（`x86_64-pc-windows-msvc`），`.NET SDK 10.0.401`

---

## 一、阶段 1 有条件通过项收口核验（王姐 + 网页 Gemini Neon 4 条）

| 条目 | 要求 | 收口证据 | 状态 |
|---|---|---|---|
| **1** | 订正 PHASE1 报告系统版本为 Windows 10 Pro 19045，删掉 4.1 节 Win11 Snap Layout 越界括注，第 5 节标明 Win10 无此功能待 Win11 补验 | 已在提交 `4e4729a` 修订 `docs/gpui-frontend-20261231/PHASE1-FOUNDATION-ACCEPTANCE.md` 抬头、4.1 节与第五节。 | 已收口 |
| **2** | 将 `TextField::new` / `Select::new` 以 `id` 为首参及 `ConfirmSpec.on_confirm` 签名微调真正回写 `FOUNDATION.md` §3.6 | 已在提交 `4e4729a` 回写 `docs/gpui-migration/FOUNDATION.md` §3.6 组件签名表。 | 已收口 |
| **3** | 修正 `mt-app/src/app_state.rs:7` 注释「阶段 3」为「阶段 2」；在报告补注 `mt-ui/tests/snapshots.rs` 缺失原因（图纸 §6.4） | 已在提交 `4e4729a` 修正 `desktop/crates/mt-app/src/app_state.rs:7` 与 `PHASE1-FOUNDATION-ACCEPTANCE.md` §3.1。 | 已收口 |
| **4** | 两项挂账：① 100%/200% DPI 顺带补验；② 按钮 B1 按下手感待主人真机确认 | ① 已在 `mt-app/tests/template_pages.rs` 新增 `template_pages_survive_100_150_200_dpi_scales_and_narrow_wide_resizes`，实测 100%/150%/200% 缩放因子切换与 580/1280 宽窄调整全绿；真机 150%（144 DPI）11 屏实拍全通过；物理显示器切 100%/200% 缩放会改动主人桌面设置，未直接改机（见第五节如实留账）。② B1 手感仍挂待主人方便时开 `mt-gallery` 亲手点按确认。 | ①自动化+150%真机已验，100%/200%物理屏留账；②挂账中 |

---

## 二、阶段 2 架构与代码交付清单

### 2.1 契约、平台、服务与 D2 辅助进程

- **`desktop/crates/mt-contract`**：类型化操作从 11 个扩展至 **73 个**（覆盖 `settings.*`、`format.*`、`photo.layout.*`、`layout.export.batch`、`thumbnail.image.batch`、`ingest.template.resolve`、`sortstate.naming.normalize-folder-name`、`tools.*` 等）；`cargo xtask contract` 校验 20 模块 / 481 操作 / 73 个类型化操作，0 缺失，严格遵守 D1 只增不改。
- **`desktop/crates/mt-platform`**：落地 `PlatformBundle`（`native()` + `fake(root)`），涵盖 Win32 外观读取（DWM 强调色、浅深色、高对比、减弱动画）、独立 STA 线程文件/文件夹对话框、DirectWrite 系统字体枚举、任务计划开机自启（`schtasks`）、DPAPI 凭据保护、WinHTTP 进度/可取消下载、系统外壳打开/定位，以及支持 `MEDIATOOLS_TEST_ROOT` 与 `--studio-test-root` 的路径隔离。
- **`winui/src/MediaTools.EncryptedMusicHelper/`（D2 决策）**：独立 `.NET 10` 控制台小进程，直接链接复用现行 7 个纯 BCL 加密音乐解密源码文件（47 种格式），零 WinUI/WinRT 依赖；`dotnet build -c Release` 0 警告 0 错误，CLI 结构化 JSON 行输出实测通过。
- **`desktop/crates/mt-services`**：落地纯 Rust 业务层 `FormatConvertService`、`SettingsService`、`ToolsService`、`PhotoLayoutService`、`mcp_guide`（含 5 个单元测试与 3 个真实 DLL 端到端集成测试）。

### 2.2 设计系统与组件库（`mt-ui` + `mt-gallery`）

- 新增 7 个样板组件：`DropZone`、`QueueList`（封装 `uniform_list` 定高虚拟列表）、`NumberField`、`Slider`（双击复位、滚轮微调）、`ColorField`（色块+十六进制）、`PathField`（路径中间省略、选择/打开/复位）、`CanvasSurface` + `CanvasViewport`（光标锚点缩放、中键/空格平移、外部拖放与边界回传）。
- 图标扩展至 **60 个**已核验存在的 Lucide 图标；统一收口 `ACCENT_PRESETS`（6 色）与 `CANVAS_BG_PRESETS`（4 色）到 `tokens.rs`。
- 新增 `AccentColors.text`（对应 WinUI `SystemAccentColorLight3` / `Dark2`）：在深色模式下对低亮度系统强调色（如本机 `#4C4A48`）自动混白提亮，在浅色模式下对高亮强调色（如 `#EAB308`）自动压暗，附单元测试保障。
- `mt-gallery` 同步补齐至 **全部 23 个组件** 一屏展示，并由 `xtask rules` 机器校验不遗漏。

### 2.3 三张样板页交互端点去向核对（`GPUI_COOKBOOK.md` §5）

#### 样板 1：格式转换页（`desktop/crates/mt-app/src/pages/format_convert/`）

| 旧版交互端点 | 新实现状态与去向 |
|---|---|
| 拖入文件/文件夹、选择文件、选择文件夹、分类展开 | 已搬：`DropZone` + `FileDialogProvider` + 后台展开探测，支持音/视/图/47 种加密音乐 |
| 顶部 5 组分类筛选（全部/音频/视频/图片/加密音乐）+ 计数 | 已搬：`FormatFilterAll/Audio/Video/Image/Encrypted` 分段筛选与动态计数 |
| 5 个批量预设（全部无损、提取 MP3、提取 FLAC、视频转 MP4、图片转 PNG） | 已搬：批量更新匹配条目目标下拉框 |
| 队列定高虚拟列表、逐项流信息/目标选择/重编码提醒/进度条/单条取消与移除/定位成品 | 已搬：`QueueList` + 稳定 UUID 行 ID + `SelectState` + T5 语义徽章 |
| 加密音乐路由至 D2 独立小进程无损还原 | 已搬：`FormatConvertService` 调 `MediaTools.EncryptedMusicHelper.exe` 读 JSON 行结果 |
| 输出目录配置、打开目录、恢复默认（源目录）与完成后自动打开 | 已搬：`PathField` + `Checkbox` |
| 开始转换 / 取消中禁重入 / 部分失败「重试失败项」/ 清空队列（确认框） | 已搬：接入 `TaskHub`（顶栏任务胶囊 + 关窗等待排空） |
| 缺少 FFmpeg 顶栏警告条与跳转设置外部工具 | 已搬：`InlineNotice` 按钮触发 `AppState::navigate(Settings, Section("tools"))` |
| 最近转换历史持久化、打开成品位置、清空历史（确认框） | 已搬：读写 `history.json`（兼容 `{"Version":1,"Entries":[...]}`） |

#### 样板 2：设置页（`desktop/crates/mt-app/src/pages/settings/`）

| 旧版交互端点 | 新实现状态与去向 |
|---|---|
| 顶部媒体解析账号状态卡 + 缩略图缓存统计与一键清理 | 缓存统计与清理已搬（`SettingsService` + `ConfirmDialog`）；DPAPI 凭据状态探测已搬；「管理账号」按钮当前为阶段 3b 占位跳转（完整账号登录页于阶段 3b 媒体解析页接入） |
| 左侧 172px 粘性 7 节跳栏（<840px 自动隐藏）与 T1 800px 正文限宽 | 已搬：`ScrollHandle` + `.overflow_y_scroll()` 实测精确滚动定位 |
| 应用更新（检查更新、稳定/预览通道、启动检查、静默下载、检查周期） | 已搬：标注 GPUI 预览版独立尝鲜通道，不自动覆盖 WinUI 正式版 |
| 外观与常规（浅/深/跟随系统卡片、跟随系统强调色、6 预设+自定义色、DirectWrite 字体、系统级减弱动画只读跟随、关闭到托盘配置、开机自启） | 外观/字体/开机自启已搬（`syncing_inputs` 防回路 + 即时生效 + 失败自动回滚）；减弱动画只读跟随 Windows 系统设置（`sync_reduce_motion`，无应用内独立开关）；「关闭到托盘」阶段 2 仅持久化配置，实际隐藏到托盘行为于阶段 3a 系统集成接入 |
| 外部工具 6 项（FFmpeg、FFprobe、libmpv 按需下载 D5、ONNX 方向模型、ExifTool、yt-dlp）定位/校验/下载/打开目录 | 已搬：按需下载含 SHA-256 与进/取消支持（libmpv 保持按需不随包） |
| 工作区与命名（收卡根目录、路径模板实时后端校验、分类文件夹名实时后端校验） | 已搬：`ingest.template.resolve` + `sortstate.naming.normalize-folder-name` 错词即显不落坏值 |
| 配置备份导出、导入（自动留存回滚快照）、一键回滚最近快照 | 已搬：走 `settings.backup.*` + 首次启动自动生成 `settings.before-gpui-*.json` |
| AI 与 MCP 接入状态显示 + 客户端 JSON 配置片段一键复制 | 已搬：`mcp_guide` + 剪贴板写入 + 反馈 Toast |
| 关于（版本号、日志目录、开源许可清单）与坏配置只读保护 | 已搬：读坏 `settings.json` 时顶部红色阻断条禁止覆盖写，未知字段三方合并完整保留 |

#### 样板 3：照片拼版页（`desktop/crates/mt-app/src/pages/photo_layout/`）

| 旧版交互端点 | 新实现状态与去向 |
|---|---|
| 4 种排版模式（横排、竖排、宫格、等高） | 已搬：走 `photo.layout.compute` 与 `resolve-grid` |
| 拖拽/选文件/选单层目录导入、带 EXIF 朝向探尺寸、横竖自动分组（方图归横图） | 已搬：横竖混合弹出 4 选 1 模态框（仅横图/仅竖图/分组全导/取消） |
| 横图/竖图分组切换与画布首帧自动适应缩放 | 已搬：`needs_initial_fit` + `window.defer` 测量真实舞台后自动 `fit_bounds` 居中 |
| 高清预览解码与显存回收 | 已搬：后台渐进解码为预乘 BGRA `RenderImage`（>50 张自动降 512px），替换/清空调用 `window.drop_image` |
| 鼠标滚轮光标锚点缩放、中键/空格拖动画布、悬浮缩放条（-/+ /适应） | 已搬：`CanvasSurface` + `CanvasViewport`（按住空格屏蔽外壳全局快捷键） |
| 拖拽槽位重排（5px 死区 + 4px `accent.base` 插入指示线） | 已搬：拖动过程纯内存计算，松手落盘并入撤销栈 |
| 宫格模式双击格内图进入裁切微调（滚轮缩放 1x~6x、拖拽平移、复位/完成浮条） | 已搬：顶部暗室胶囊控制条，松手持久化 |
| 80 步撤销/重做（工具栏按钮 + `Ctrl+Z`/`Ctrl+Y`）与清空画布（确认框） | 已搬：走 `photo.layout.workspace.{capture-undo,record-undo,apply-history}` |
| 右侧 286px 检查器（<610px 堆叠下方，底部主 CTA `导出拼版` 钉底防滚出视口） | 已搬：间距/行列/输出宽/JPG-PNG/体积上限/PPI/底色/透明底/图片水印/输出目录 |
| 原子暂存导出与 PNG 超体积上限切换 JPG 重导确认框 | 已搬：完整走 `prepare-export -> begin -> plan-paths -> layout.export.batch -> publish -> cleanup` |

### 2.4 `docs/gpui-migration/GPUI_COOKBOOK.md` 定稿

已完成 §3.4 全部 9 份实证配方（配方 A~I：文件拆分、队列列表、三态处理、防回路、设置回滚、确认弹窗、画布坐标重排、高频拖动优化、外壳快捷键防冲突）与 §4 实战避坑记录（含 `overflow_y_scrollbar` 与 `ScrollHandle` 冲突等实测坑点）；仅配方 J（播放器）按计划留至阶段 3a 补齐，批量侧 4 页（阶段 3b）可据此直接开工。

---

## 三、自动化与真实后端验收证据

### 3.1 `cargo xtask ci` 全绿（39 项自动测试 0 失败）

- `cargo fmt --all -- --check`：通过
- `cargo clippy --workspace --all-targets -- -D warnings`：通过（0 警告）
- `cargo check --workspace --target x86_64-pc-windows-msvc`：通过
- `cargo test --workspace`：**39 passed / 0 failed**
  - `mt-contract`：4 passed
  - `mt-backend`（含 `tests/abi.rs`）：4 passed
  - `mt-platform`：2 passed（真实 Win10 DirectWrite / DWM / DPAPI / 路径隔离）
  - `mt-services`：5 passed
  - `mt-ui` 单元测试：9 passed（含新增 `accent_text_lifts_dark_system_accent_and_darkens_bright_light_accent`）
  - `mt-ui/tests/components.rs` UI 集成测试：3 passed（含全部 7 个新增样板组件交互测试）
  - `mt-app` 单元测试：5 passed
  - `mt-app/tests/shell.rs`：3 passed
  - `mt-app/tests/template_pages.rs`：4 passed（覆盖格式转换空/成功/部分失败/取消/报错、设置跳栏滚动/校验/只读保护/回滚、照片拼版混合导入/四模式/重排/撤销重做/预览解码/首次适应缩放/导出成功取消报错，以及 3 页在 **100%/150%/200% DPI 缩放因子 + 580/1280 宽窄窗口**下的完整渲染回归）
- `cargo xtask contract`：通过（20 模块 / 481 操作 / 73 个类型化操作，0 缺失）
- `cargo xtask rules`：全部架构规则检查通过

### 3.2 真实后端 DLL 与真实服务集成测试

测试对象：`D:\muse\MediaTools-gpui-skeleton\backend\rust_lut_backend.dll` + `D:\muse\perf-test-lib`（未使用任何主人 RAW 原片）：

```text
$ MT_BACKEND_DLL=D:\muse\MediaTools-gpui-skeleton\backend\rust_lut_backend.dll cargo test -p mt-backend --test real_dll -- --ignored --nocapture
real_dll_six_point_roundtrip: 10,000 次往返耗时 0.11s；WorkingSet 8.35 MiB -> 8.35 MiB (delta +4.0 KiB)
real_dll_six_point_roundtrip: 全部 6 项通过（含 10,000 次连续往返）
test real_dll_six_point_roundtrip ... ok (1.73s)

$ cargo test -p mt-services --test real_services -- --ignored
test real_settings_service_preserves_unknown_fields_and_roundtrips_backup ... ok
test real_photo_layout_service_probes_computes_and_exports ... ok
test real_format_convert_service_converts_wav_and_persists_history ... ok
test result: ok. 3 passed; 0 failed; finished in 4.08s
```

### 3.3 D2 加密音乐辅助进程构建验证

```text
$ dotnet build winui/src/MediaTools.EncryptedMusicHelper/MediaTools.EncryptedMusicHelper.csproj -c Release --nologo -v minimal
MediaTools.EncryptedMusicHelper -> ...\bin\Release\net10.0\win-x64\MediaTools.EncryptedMusicHelper.dll
已成功生成。0 个警告，0 个错误
```

---

## 四、隔离桌面真机截图与视觉自查记录（`phase2/` 共 11 张）

全部截图在办公室主机 Win10 Pro 19045 独立虚拟桌面（`MTPhase2Desk_*`，不打扰主屏与鼠标）下加载真实 `rust_lut_backend.dll` 与 `D:\muse\perf-test-lib` 实拍，完整元信息见 `docs/gpui-frontend-20261231/phase2/isolated-verify.json`（全部 11 项 `print_window_ok: true`、`dpi: 144`、`clean_close: true`、`exit_code: 0`）：

| 截图文件 | 场景与核验结论 |
|---|---|
| `phase2/gallery-23-light-bottom.png` | `mt-gallery` 浅色模式，新增 7 个样板组件（DropZone/QueueList/NumberField/Slider/ColorField/PathField/CanvasSurface）排版与层次正常 |
| `phase2/gallery-23-dark-bottom.png` | `mt-gallery` 深色模式，全部新增组件暗面对比度与控件描边清晰 |
| `phase2/format-convert-light.png` | 格式转换浅色宽窗（1240×860），DropZone、5 分类筛选、批量预设、输出区与 2 条真实历史行正常呈现 |
| `phase2/format-convert-dark.png` | 格式转换深色宽窗（1240×860），深灰宿主强调色经 `AccentColors.text` 提亮后顶栏选中态与标识清晰可读 |
| `phase2/format-convert-narrow.png` | 格式转换窄窗（720×860），按钮组自动折行无溢出截断 |
| `phase2/settings-light.png` | 设置页浅色宽窗（1240×860），左侧 7 节跳栏 + T1 800px 限宽卡片层级清晰 |
| `phase2/settings-dark.png` | 设置页深色宽窗（1240×860），顶部解析账号/缓存卡、应用更新与外观卡片对比度清晰 |
| `phase2/settings-narrow.png` | 设置页窄窗（760×860），左侧跳栏按 <840px 断点自动隐藏，正文区无挤压重叠 |
| `phase2/photo-layout-empty-light.png` | 照片拼版空画布浅色态，右侧检查器自动隐藏，空态 DropZone 居中呈现 |
| `phase2/photo-layout-populated-light.png` | 照片拼版浅色 4 图 2×2 宫格实拍：自动适配缩放至 `21%` 居中，4 张真实测试 JPG 清晰渲染，`导出拼版` CTA 钉底可见 |
| `phase2/photo-layout-populated-dark.png` | 照片拼版深色 4 图 2×2 宫格实拍：暗室画布与 16px 白底画板层次清晰，右侧检查器参数与钉底 CTA 完整无裁切 |

**本轮视觉自查拦下并当场修复的 2 项真实缺陷**：
1. **深色模式低亮度系统强调色可读性缺陷**：本机 Windows 10 宿主系统强调色为 `#4C4A48`（深灰），直接作为深色胶囊上的前景文字/图标几乎不可辨；新增 `AccentColors.text`（对标 WinUI `SystemAccentColorLight3`/`Dark2` 亮度自适配）并在顶栏、侧栏、徽章与设置页统一接入，复拍确认可读。
2. **照片拼版初载未自动适配 + 调试构建解码阻塞**：初版截图中首载停在 100% 缩放且 4 张 1080p JPG 串行未优化解码超过 2.6 秒导致格子呈现占位底色；新增 `needs_initial_fit` + `window.defer` 首帧实测自动适配、在 `[profile.dev.package]` 启用 `image`/`zune-jpeg`/`png`/`fdeflate`/`image-webp` `opt-level = 2`、原地预乘 BGRA 转换与逐张渐进解码回填，复拍确认 4 张测试图在 `21%` 居中清晰呈现。

---

## 五、如实说明尚未验证项（留账不隐瞒）

以下项目本轮**未验**，明列边界供审校与后续阶段追踪：

1. **按钮 B1 按下手感**：仅通过 `mt-ui/tests/components.rs` 验证了 `1px` 位移像素值与单次回调，待主人方便时开 `mt-gallery` 真机点按确认手感。
2. **100% / 200% 物理显示器系统缩放**：已通过 `template_pages.rs` 的 `simulate_scale_factor_change(1.0 / 1.5 / 2.0)` 与 150% 真机（144 DPI）11 屏实拍验证；为避免改动主人主机物理显示缩放设置，未实际切换系统 DPI 档位。
3. **双屏跨屏不同 DPI 拖动**：办公室主机为单屏，按阶段 0 约定挂为阶段 3 / 正式切换前硬门禁。
4. **Win11 Snap Layout 悬停浮层**：本机为 Windows 10 Pro 19045，无该系统能力，待 Win11 真机补验。
5. **真实联网工具下载 / 应用更新下载安装 / 真实加密音频样例还原**：受测试库无版权加密音频样本且避免在自动验收阶段外网拉大包影响，`ToolsService` 下载/更新流与 D2 辅助进程仅验证了构建、CLI JSON 协议与逻辑路径，真实外网下载与真实 `.ncm/.qmc` 文件还原待阶段 4 预览包真机联调补验。
6. **主桌面纯键盘走通主流程 & WinUI 同素材产物逐项比对**：键盘焦点/快捷键与单引擎端到端转换/拼版导出已通过自动化与真实 DLL 集成测试，主桌面人工级键盘穿行与 WinUI 成品并排对比归阶段 4 预览包验收统一收口。
7. **飞解析账号管理（阶段 3b 占位）与关闭到托盘实际行为（阶段 3a 接入）**：设置页顶部「管理账号」按钮当前仅跳转到媒体解析占位页（待阶段 3b 实现账号登录与凭据写入）；「关闭到托盘」开关当前仅持久化 `settings.json`，实际最小化到系统托盘图标与菜单于阶段 3a 系统集成落地并验收。
