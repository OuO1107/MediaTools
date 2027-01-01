# GPUI 预览版缺陷修复三轮销账表（M15 收卡台状态与展示收尾）

- **FLEET-TASK-ID**：`MT-GPUI-FIX29-R3-20270101`
- **工作分支**：`OuO1107/gpui-frontend-20261231`（本地提交，未 push、未发版、未覆盖装机）
- **基线**：`0c84069`（二轮修复）
- **署名**：OuO1107 <37757672+OuO1107@users.noreply.github.com>
- **验收口径**：本表为本轮施工自测记录；无头集成测试、全量 CI、释放构建与打包冒烟均已通过，真机视觉/交互细审留待交卷后复核。

## 汇总

- **必修 4 条全部已修**：状态清理统一、单行重试先清状态并填入当前行、校验阶段不展示传输面板、明细行入场动画守 `reduce_motion`。
- **可选项 2 项已做**：`FileProgress` 采样/重绘 60ms 节流；`ProgressLine` 拷贝/校验进度由 0..1 换算为 0..100。
- **改动范围**：仅 `mt-app/src/pages/ingest/{page,view}.rs` 与 `mt-app/tests/phase3a_pages.rs`；未改其他页面、服务层或装机目录。
- **验证**：定向 M15 集成测试通过；`cargo xtask ci` 全部通过；release 构建、打包与冒烟通过（49/49，`errors=[]`，`exit_code=0`）。
- **本轮末尾说明**：提交后未 push；办公室装机目录旧残留按要求原样保留。

## 必修逐条销账

| 编号 | 状态 | 改动文件 | 做法 | 自测结论 |
|---|---|---|---|---|
| 1. 状态清理统一 | 已修 | `desktop/crates/mt-app/src/pages/ingest/page.rs` | 新增 `IngestPage::clear_active_transfer_state(&mut self)`，一次性清空 `speed_samples`、`current_file_index/name/path/copied/total/progress`、`current_speed_mb_s`、`peak_speed_mb_s` 与节流时间戳 `last_speed_sample_at`；在开始整批拷贝（`start_ingest` 重置）、整批拷贝完成回调（`is_copying=false; cancel_token=None` 之后）、进入校验（`verify_current_rows`）、单行重试开始与完成处统一调用。删除拷贝完成后 `peak_speed_mb_s = summary.peak_mb_s` 的回填，峰值仅随 summary 用于提示/汇总，不再残留到页面运行态。 | M15 集成测试设置残留采样/当前文件/速度/峰值后调用 `clear_active_transfer_state`，断言全部归零/清空；验证阶段即使存在残留样本/峰值，传输面板也不渲染。全量 CI 通过。 |
| 2. 单行重试不清状态 | 已修 | `desktop/crates/mt-app/src/pages/ingest/page.rs`、`desktop/crates/mt-app/tests/phase3a_pages.rs` | 采用改动更小的方案 A（不通传重试进度事件）：`retry_row` 在建立任务/取消令牌后先调用 `clear_active_transfer_state()`，再填入本次重试行的 `current_file_index`、`current_file_name`（`file_name_of`）、`current_file_path`、`current_file_total`，`current_file_progress=None` 走不定态，然后置 `is_copying=true`；重试完成回调同样清理活动状态。 | 集成测试预置旧采样/旧速度/旧峰值/旧文件名后调用 `retry_row(0, …)`，断言 `is_copying=true`、`current_file_index=Some(0)`、`current_file_name="CLIP002.MP4"`、`current_file_path="DCIM/CLIP002.MP4"`、`current_file_total=2048`、`current_file_progress=None`、`speed_samples.is_empty()`、`current_speed_mb_s=0.0`、`peak_speed_mb_s=0.0`。 |
| 3. 校验期误展示传输卡 | 已修 | `desktop/crates/mt-app/src/pages/ingest/view.rs` | `active_transfer_panel` 条件由 `is_copying || is_verifying` 收紧为仅 `is_copying`，速率卡与当前文件卡只在拷贝阶段渲染；同时移除 `active_phase`/`active_name` 的 `is_verifying` 分支（不再出现「校验中」「正在校验本批文件…」），空文件名回退为「正在准备本批文件…」。校验阶段只显示独立的 `IngestVerificationProgress`。 | M15 集成测试设 `is_copying=false; is_verifying=true; verify_progress=Some(0.25)` 并故意保留 `speed_samples=[50.0]` 与 `peak_speed_mb_s=50.0`，渲染后断言 `IngestActiveTransferPanel`、`IngestSpeedChart`、`IngestCurrentFileCard` 均不存在，`IngestVerificationProgress` 存在。 |
| 4. 明细行动画守 reduce_motion | 已修 | `desktop/crates/mt-app/src/pages/ingest/view.rs`、`desktop/crates/mt-app/tests/phase3a_pages.rs` | 明细行循环按 `cx.reduce_motion()` 分支：开启时直接 `child(row_el)`，不挂 `with_animation`（350ms `reveal` 位移/淡入）；未开启时保持原有动画。 | 集成测试通过 `FakeSystemAppearance` 注入平台外观，开启 `reduce_motion` 后执行 `AppState::apply_appearance` 并在新帧渲染 `CLIP003.MP4` 明细行，断言外观标志与行渲染正常；全量 CI 通过。 |

## 可选项处理

| 可选项 | 状态 | 做法 | 自测结论 |
|---|---|---|---|
| `FileProgress` 节流 | 做 | 新增 `SPEED_SAMPLE_INTERVAL = 60ms` 与 `last_speed_sample_at`；`apply_ingest_event` 返回 `bool` 表示是否立即重绘。`FileProgress` 每次都更新行已拷字节、当前速度、峰值与当前文件进度，但仅当距上次采样 ≥60ms（或首次）才把有效非负速度压入 `speed_samples`（上限 60 点）并返回 `true`；其他事件恒返回 `true`。整批拷贝事件循环改为仅返回 `true` 时 `cx.notify()`；校验循环仍每次通知（校验事件仅 Phase/VerifyDone）。清理函数同时重置节流时间戳。 | M15 测试：首条 `FileProgress` 返回 `true` 且采样 `[80.0]`；立即第二条返回 `false`、采样仍 `[80.0]`，但当前速度/峰值/文件进度已更新为 `120.0/120.0/0.6`；`sleep(65ms)` 后下一条返回 `true` 且采样 `[80.0, 90.0]`。 |
| `ProgressLine` 进度比例 | 做 | `IngestOperationProgress` 传 `copy_progress.map(\|p\| (p * 100.0).clamp(0.0, 100.0))`；`IngestVerificationProgress` 对 `verify_progress` 同样乘 100 并夹取到 0..=100（`ProgressLine` 需要百分比）；当前文件进度 `file_pct` 原已乘 100。 | 定向测试与全量 CI 通过；校验阶段 `verify_progress=Some(0.25)` 时独立进度条正常渲染。 |

## 构建 / 测试 / 打包 / 冒烟记录

1. 定向测试：`cargo fmt --all` 后执行 `cargo test -p mt-app --test phase3a_pages ingest_m15_active_transfer_curve_and_current_file_progress -- --nocapture`，结果 **1 passed / 0 failed**。
2. 全量 CI：`cd desktop && cargo xtask ci`，结果 **全部通过**（fmt check、clippy `-D warnings`、check、workspace tests、doc-tests、contract 20 模块 / 481 操作 / 172 个类型化操作、rules 全部通过）。
3. 释放构建：`cargo build --release -p mt-app` 通过；`mt-app.exe` 44,834,816 B，SHA-256 `1a54f19e981c73ef872dfe5b740de7728605b4d42c689776954a0367e7c3b1cc`。
4. 打包：`python scripts/gpui-pack.py gpui-preview-20261231-fix29-r3` 通过；新包 `desktop/target/gpui-preview-20261231-fix29-r3/MediaTools-1.0.140-gpui-preview-win-x64.zip`，**69,164,293 B**，SHA-256 `f16e6132fed64173e9d5f05c5a2fac2c90f9827c39d33093b5c73048c68bb3ba`；解压校验 **201 文件 0 失配**。包内 `package.jsonl` 的 `code_commit` 为打包时 HEAD `0c84069`（改动尚未提交，二进制为当前工作区代码）。
5. 冒烟：同版检查项 **49/49 通过，`errors=[]`，`exit_code=0`**，日志见 `desktop/target/gpui-preview-20261231-fix29-r3/logs/smoke.jsonl`（2027-01-01 18:12:28 完成）。说明：本机 `D:\muse\perf-test-lib\_perf` 仍为空（沿用二轮口径，未改共享测试库），使用二轮留下的本地等价夹具副本 `C:/Users/Administrator/AppData/Local/Temp/opencode/smoke-fixture`（同目录现有 `SorterInput` 图片 + wav / 33³ cube / 明文草稿与音视频 / 透明 PNG）和临时脚本副本，脚本与仓库 `scripts/gpui-preview-smoke.py` 仅差异一行夹具根路径；运行环境设 `PYTHONUTF8=1`/`PYTHONIOENCODING=utf-8` 以避开 Windows GBK 控制台打印 `³` 的编码异常。

## 遗留 / 说明

- 真机 Cua 视觉/交互细审（M15 校验期不显示速率卡、重试时当前文件卡与不定态进度观感、明细行 reduce_motion 下无位移）未在本轮执行，留待交卷后复核。
- 未 push、未替换发布包、未覆盖办公室装机目录；办公室现装目录旧残留原样保留。
- 方案 A 的取舍：单行重试不接入逐文件进度事件，当前文件卡以 `current_file_progress=None` 的不定态展示，重试完成即由统一清理函数清空活动状态。
