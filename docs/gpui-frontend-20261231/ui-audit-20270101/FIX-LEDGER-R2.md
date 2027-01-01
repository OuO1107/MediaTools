# GPUI 预览版缺陷修复二轮销账表（Neon 必改 + Cua 不过项 + M15）

- **FLEET-TASK-ID**：`MT-GPUI-FIX29-R2-20270101`
- **工作分支**：`OuO1107/gpui-frontend-20261231`（本地提交，未 push、未换 release、未覆盖装机）
- **基线**：`33ecffa`（含一轮修复 `19e9a4b` 与 Cua 细审报告）
- **署名**：OuO1107 <37757672+OuO1107@users.noreply.github.com>
- **验收口径**：本表为施工自测记录，不冒充正式 Cua 细审结论；本轮新增自动化测试与冒烟已跑通，真机视觉/交互细审留待交卷后复核。

## 汇总

- 本轮必修 **8 条全部已修**：原 7 条（A1/A2 下沉、G2-M11、G2-M12、L2 独立滚轮、L2 SideBySide 锚点、L3 页头固定、L5 收藏星标）+ 主人中途拍板补入本轮的 **M15 收卡台实时传输曲线**。
- 可选项 **4 项全部完成**：L1 首帧主动补重绘、M16 拖入高亮（静态强调态，UI-DIFF 允许 `with_animation` 或 static）、`stage.rs` 缩放/平移数学单测、老板键 B2/B3 失败路径单测（缺文件、握手超时；仅提取测试入口，不改变既有启动失败处理逻辑）。
- 范围外未动：T2 解析取消、B1 UAC 真机、S1 删除确认弹窗统一、M17（老板键桌面层动效）均未改；办公室装机目录旧残留未清理。
- 构建测试：`cargo xtask ci` 全部通过（fmt `--check` / clippy `-D warnings` / check / workspace tests / contract 20 模块 481 操作 / rules）。
- 新预览包：`desktop/target/gpui-preview-20261231-fix29-r2/MediaTools-1.0.140-gpui-preview-win-x64.zip`，**69,163,701 B（≈65.96 MiB，69.16 MB）≤ 75 MB**，SHA-256 `5172224dc41b6c10a3992fb5b55592c26fdc27c4def5a653408852c1d109626b`；解压校验 201 文件 0 失配。
- 冒烟：同版 `scripts/gpui-preview-smoke.py` 逻辑 **49/49 通过，errors=[]**。说明：本机 `D:\muse\perf-test-lib\_perf` 夹具目录在本轮开工前已被外部清空，未改动共享测试库；用同目录现有 `SorterInput` 图片 + 本地临时合成等价夹具（wav / 33³ cube / 明文草稿与音视频 / 透明 PNG），在临时副本中仅替换夹具根路径后运行，检查项与脚本完全一致。

## 必修逐条销账

| 编号 | 状态 | 改动文件 | 实现 / 自测结论 |
|---|---|---|---|
| A1/A2 历史兼容下沉 | 已修 | `mt-services/src/parser_service.rs`、`mt-contract/src/parser.rs`、`mt-app/src/pages/asset_parser/{page,view}.rs`、`mt-app/tests/asset_parser_page.rs` | 兼容逻辑从页面层删除（移除 `RawHistoryEntry`/`read_history_compat`/`merge_history_compat` 等），下沉到 `ParserHistoryEntry`：新增 `original_link`（JSON `OriginalLink`，别名 `originalLink`/`link`/`Link`）、`media_items`（`MediaItems`，别名 `mediaItems`/`items`/`Items`）、`thumbnail_url`（`ThumbnailUrl`）、`local_path`（`LocalPath`）、`download_status`（`DownloadStatus`）、`thumbnail_pixel_width/height`，全部字段带 camelCase 别名；`extra: Map` 保留未知 WinUI 字段；`ParserMediaItem` 增加 PascalCase 输入别名。`save_local_store` 回写保持 PascalCase 键名（`OriginalLink`/`MediaItems`/`ThumbnailUrl`/`LocalPath`/`DownloadStatus` 均不被清空或改写）。单测 `history_entry_reads_winui_keys_and_camel_case_aliases`、`save_local_store_preserves_winui_fields_and_key_names` 通过；无链接历史点「重新解析」与「重新下载」明确提示「该记录无原始链接」，不再进入「请先粘贴链接」流程，集成测试 `asset_parser_history_without_link_prompts_clearly` 通过。 |
| G2-M11 折叠箭头 reduce_motion | 已修 | `mt-ui/src/components/disclosure.rs` | 180ms 旋转 spring 增加 `.with_travel(!cx.reduce_motion())`，与 UI-DIFF-SPEC M20 一致；CI 编译与组件测试通过。 |
| G2-M12 设置错峰公式 | 已修 | `mt-app/src/pages/settings/view.rs` | 公式改为 `(idx.saturating_sub(1).min(2) as u64) * 40`：第 1、2 项 0ms，第 3 项起 40/80ms 递增、上限 80ms；与 Neon 必改口径一致。 |
| L2 独立滚轮（画布/右列） | 已修 | `mt-app/src/pages/split_lut/{view,stage}.rs`、`mt-app/tests/phase3a_pages.rs` | 页面根高度锁定视口高度（`h(px(viewport_h))` + `overflow_hidden`），外层内容区不再产生整页滚动；画布滚轮仅缩放并 `prevent_default` + `stop_propagation`；右列 `LutControlsScroll` 成为唯一可滚容器。集成测试 `split_lut_r2_...` 用真实滚轮事件验证：画布滚轮改缩放且标题 y 不变；右列滚轮移动参数面板且标题 y 不变、画布缩放不变。 |
| L2 SideBySide 缩放锚点 | 已修 | `mt-app/src/pages/split_lut/stage.rs` | 新增 `side_by_side_pane_geometry` / `zoom_anchor_for_mode`：左右并排时按光标所在栏换算栏内局部坐标与栏宽高作为锚点，其余模式仍用整舞台。单测 `zoom_anchor_uses_current_pane_in_side_by_side` 与集成测试（右栏中心滚轮后 `zoom>1` 且 `pan≈(0,0)`）通过。 |
| L3 页头固定不被顶栏遮挡 | 已修 | `mt-app/src/pages/split_lut/view.rs`、`mt-app/tests/phase3a_pages.rs` | 页头保留在固定文档流顶部、其余区域内部滚动；页面高度不再被右列内容撑高导致外壳滚动；集成测试断言页面高度=视口高度、画布/右列滚轮前后 `LutHeader` top 不变。 |
| L5 收藏星标绘制 | 已修 | `mt-app/src/pages/split_lut/view.rs` | 根因：`br##"..."##` 原始字节里的 `\"` 是字面反斜杠，导致 SVG XML 非法、`usvg` 解析失败整块空白。已改为合法引号与显式填充/描边色，描边/实心两种星形仍可区分；单测 `favorite_star_svg_payloads_are_valid_xml_and_distinct` 守住 XML 合法性与双态差异；集成测试验证 `LutFavToggleButton` aria label 与 `favorite_luts` 状态切换。 |
| M15 收卡台实时传输曲线（主人新增） | 已修 | `mt-app/src/pages/ingest/{page,view}.rs`、`mt-app/tests/phase3a_pages.rs` | 新增 `speed_samples`（最多 60 点）、当前文件名/路径/已拷字节/总字节/进度；`FileStarted/FileProgress/FileDone` 事件维护状态。视图新增活动传输面板：实时速率折线 + 面积图（Canvas 绘制，含峰值/平均读数），当前文件卡（阶段胶囊/文件名/字节数/路径 + 复用带动画的 `ProgressLine`），实时清单逐项 350ms `with_animation` 显现；空闲时面板隐藏。集成测试 `ingest_m15_active_transfer_curve_and_current_file_progress` 验证事件累计与三个视图节点渲染。 |

## 可选项处理

| 可选项 | 状态 | 落点与自测 |
|---|---|---|
| L1 首帧 measured=false 主动补重绘 | 做 | `split_lut/stage.rs` 用 keyed state `measured-redraw` 在首帧未测得 bounds 且已有媒体时 `cx.notify()` 一次；集成测试首帧渲染稳定通过。 |
| M16 素材整理拖入高亮 | 做（静态） | `sorter/view.rs` 页面根 `.drag_over::<ExternalPaths>` 显示强调色 2px 边框 + accent 底色；`on_drop` 保持原行为。 |
| `stage.rs` 缩放/平移数学单测 | 做 | 新增 3 个单测：`compute_image_rect_fit_zoom_and_pan_math`、`zoom_anchor_uses_current_pane_in_side_by_side`、`ratio_at_is_stage_relative_and_clamped`，`cargo test -p mt-app --lib` 通过。 |
| 老板键 B2/B3 失败路径测试 | 做 | `boss_key_service.rs` 提取 `handshake` / `reset_after_start_failure`（既有失败回退行为不变）；单测 `start_agent_missing_exe_resets_to_not_started`、`handshake_timeout_resets_to_not_started`（短超时命名管道，验证报错并复位为「未启动」且字段清零）。 |

## 构建 / 测试 / 打包记录

1. `cd desktop && cargo fmt --all && cargo xtask ci`：通过（fmt、clippy `-D warnings`、check、workspace tests、contract 20 模块 481 操作 / 172 类型化操作、rules）。
2. 新增/更新测试：
   - `mt-services`：`parser_service` 2 个（WinUI 字段/别名解析、回写保真与键名校验）、`boss_key_service` 2 个（缺文件/握手超时）。
   - `mt-app` 单测：`stage.rs` 3 个、`split_lut/view.rs` 1 个（星标 SVG）。
   - `mt-app` 集成：`asset_parser_page.rs` 1 个（无链接历史提示）、`phase3a_pages.rs` 2 个（LUT 二轮滚动/锚点/星标/页头；M15 曲线/当前文件进度）。
3. 释放构建：`cargo build --release -p mt-app` 通过（主程序 44,832,768 B）。
4. 打包：`python scripts/gpui-pack.py gpui-preview-20261231-fix29-r2` 通过，新包 **69,163,701 B**，SHA-256 `5172224dc41b6c10a3992fb5b55592c26fdc27c4def5a653408852c1d109626b`；解压校验 201 文件 0 失配。
5. 冒烟：同版检查项 **49/49 通过，errors=[]**（见汇总里的夹具说明）。

## 遗留 / 说明

- 真机 Cua 细审（L2 滚轮隔离视觉、L3 与顶栏层级、L5 两种星标像素差异、M15 曲线观感、M16 拖入高亮等）未在本轮执行，留待交卷后另派复核；本轮结论基于无头 GPUI 集成测试、单元测试与打包冒烟。
- 未 push、未替换 release 包、未覆盖办公室装机目录；办公室现装目录旧残留按主人要求原样保留。
- M15 为本轮中途主人邮件拍板补入必做，已按必修标准落码、自测并销账。
