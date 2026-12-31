# 阶段 3 停点记录（MT-GPUI-FRONTEND-20261231）

- **记录时间**：2026-12-31 14:02（Asia/Shanghai，UTC+8）
- **分支与工作树**：`OuO1107/gpui-frontend-20261231` @ `F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend`
- **停点原因**：额度见底，按主人指令原地停手、WIP 提交留档待命，待主人或王姐明确通知后继续。

## 1. 当前进度总览（11 / 11 页已全部合入主工作树）

所有 11 个页面均已写完、逐份复核并注册进 `desktop/crates/mt-app/src/pages/mod.rs`，主程序已完全移除 `PlaceholderPage`：

- **阶段 2 样板页（3 页，已验收 + 2fe3419 收口）**：
  - `FormatConvertPage`（格式转换，含流信息探测与 `NavParam::Paths` 拖入接入）
  - `SettingsPage`（设置页，本次已将「管理账号」按钮正式接入 `ParserAccountModal`）
  - `PhotoLayoutPage`（照片拼版，含焦点/按键与 `NavParam::Paths` 接入）
- **阶段 3 基础层（commit `d3d23b9`，已自验通过）**：
  - `mt-contract` 全量 20 模块 / 481 ops / 172 typed ops（`xtask contract` 0 缺口）
  - `mt-platform` 新增 D3D11 GPU 3D LUT、驱动器枚举、Named Pipe 客户端、系统托盘、`find_current_process_main_hwnd`
  - `mt-services` 新增全部 8 个阶段 3 服务；RTX 3060 GPU-vs-CPU 3D LUT 实测 `max_diff=0` 通过
  - `mt-ui` + `mt-gallery` 补齐 `MediaStage`、`MediaGrid` 及 31 个图标（25 组件全展）
- **阶段 3a 硬页与系统集成（AGY Neon 亲写，已合入本次 WIP）**：
  - `SplitLutPage`（分离 LUT + 配方 J `MpvPlaybackController` + 严格 D4 缺 `libmpv` 静帧无回退）
  - `IngestPage`（收卡台）
  - `SorterPage`（素材整理）
  - `BossKeyPage`（老板键）
  - 系统集成：`SingleInstanceGuard`、`TrayController`、`--startup` 隐藏启动、关闭到托盘、优雅退出排空、`AppShell::new` 首页 `on_enter` 修复、`GPUI_COOKBOOK.md` 配方 J 补全
- **阶段 3b 批量页（4 位 DeepSeek V4.1 Flash high 副手全部 `worker_done` 结算，均经逐行复核后合入本次 WIP）**：
  - `HomePage`（概览首页，含 D7 九卡独立循环动画，来源 `p3b-home` @ `f4d203e`）
  - `WatermarkPage`（批量水印，仅透明 PNG 双槽，来源 `p3b-watermark` @ `b0f2196`，合入时顺手修了缩略图占位重复渲染与冗余布局链）
  - `TimelinePage`（时间线转换，来源 `p3b-timeline` @ `e9a6387`）
  - `AssetParserPage` + `ParserAccountModal`（媒体解析与 DPAPI 账号弹窗，来源 `p3b-parser` @ `7efa421`，合入时补了根容器 `.min_h_full()` 并接入设置页）

## 2. 最后一次自验实测结果（2026-12-31 14:01）

执行命令：`cd desktop; cargo fmt --all; cargo xtask ci`（耗时 4m24s，退出码 1）：

- `fmt`（`cargo fmt --all -- --check`）：**通过**
- `clippy`（`cargo clippy --workspace --all-targets -- -D warnings`）：**通过**（0 error，0 warning）
- `windows check`（`cargo check --workspace --target x86_64-pc-windows-msvc`）：**通过**
- `cargo test --workspace`：
  - `mt-app` lib 单元测试：**5 passed, 0 failed**
  - `asset_parser_page`：**3 passed, 0 failed**
  - `home_page`：**3 passed, 0 failed**
  - `phase3a_pages`：**1 passed, 3 failed**（测试停在此处，其后的 `shell`、`template_pages`、`timeline_page`、`watermark_page` 及 `xtask contract` / `xtask rules` 本轮尚未执行到；注：4 个 3b 独立测试包在各自副手 `cargo xtask ci` 中均已全绿）

### 已定位的 3 项 `phase3a_pages` 失败根因（续工可直接修）

1. **`ingest_page_lists_drives_resolves_destination_and_navigates_to_sorter`（真 bug，实测抓出）**：
   - 报错：`cannot update mt_app::pages::ingest::page::IngestPage while it is already being updated`
   - 根因：`AppState::navigate` 在 `IngestPage::go_sorter`（仍持有当前页实体可变借用）内同步调 `AppShell::navigate` -> 同步调旧页 `on_leave(cx)`，引发重入 panic。凡是页面 `cx.listener` 内调 `AppState::navigate` 都会踩中此坑，续工应在 `AppState::navigate` 或 `AppShell::navigate` 中改用 `window.defer` 延迟切页/退出。
2. **`sorter_page_scans_directory_and_filters_t9_five_slots`（测试桩缺项）**：
   - 报错：`扫描应返回结果`（`scan_result` 为 `None`）
   - 根因：`SorterService::scan` 先调后端 `sorter.enumerate`（`SorterEnumerate`）枚举目录，但该测试的 `FakeBackend` 只注册了 `orient.container.probe`，未注册 `sorter.enumerate` 导致扫描返回错误。
3. **`boss_key_page_records_hotkey_blocks_shell_shortcuts_and_manages_presets`（断言空格格式）**：
   - 报错：`left: "Ctrl + Alt + B", right: "Ctrl+Alt+B"`（实现带空格，测试未带空格）。

## 3. 尚未完成事项（续工清单）

1. 修复上述 3 项问题（含 `AppState::navigate` 重入真 bug），补全设置页打开 `ParserAccountModal` 集成测试，重跑完整 `cargo xtask ci` 全绿（含全量测试、`xtask contract`、`xtask rules`）。
2. 利用宿主已定位的真实 `libmpv-2.dll`（`C:\Users\Administrator\AppData\Local\MediaTools\Dependencies\mpv\2026-12-21-af4a2cd749\libmpv-2.dll`）+ `D:\muse\gpui-gate-probe\fhd60s.mkv` + `D:\muse\perf-test-lib\_perf\warm-grade.cube`，补跑 RTX 3060 + `MpvPlaybackController` 真机视频 LUT 播放实测。
3. 复用隔离桌面脚本抓取阶段 3 全部新增 8 页浅/深色截图落盘 `docs/gpui-frontend-20261231/phase3/` 并逐张目视复核。
4. 编写 `PHASE3-ALL-PAGES-ACCEPTANCE.md`，整理提交、推送分支 `OuO1107/gpui-frontend-20261231`、记 `project-memory` log、提请王姐验收阶段 3。
5. 阶段 3 过关后进入阶段 4：`--mcp` stdio 宿主迁移、预览版打包（`MediaTools.WinUI.exe` + 3 个占位 + D2/D3 伴生进程）与干净目录解包实测、提交最终 `worker_done`。
