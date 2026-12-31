# GPUI 预览版缺陷修复销账表（MT-GPUI-FIX29-DS-20270101）

- 工作分支：`OuO1107/gpui-frontend-20261231`（本地提交，未 push、未换 release、未覆盖装机）
- 基线：`a01ac9b`（含 2027-01-01 点验报告与 108 张截图）
- 修复依据：`docs/gpui-frontend-20261231/ui-audit-20270101/REPORT.md`、`docs/gpui-frontend-20261231/UI-DIFF-SPEC-20261231.md`、`DESIGN.md`、原版 WinUI XAML/C#、`compare-*.png`
- 署名：OuO1107 <37757672+OuO1107@users.noreply.github.com>
- 验收口径：本表是施工自测记录，**不冒充正式 Cua 细审结论**；正式逐条按钮细审留待交卷后另派 DeepSeek Cua。

## 汇总

- 29 条全部有落点：28 条已修 + G2 主项已修（M15/M16/M17 按 UI-DIFF-SPEC 口径为可选项/低优先/本单不做，已在 G2 行如实标注）；无隐瞒未修功能项。
- 另核 2 个观察项：MCP `sort_media` dryRun 路径回退已修并实调验证；拼版 P1 已按 compare 原版黑色画布 + 右侧预览面板基准修正。
- 共用通病一处修本体：S1 确认弹窗改用 AlertDialog 默认页脚按钮；A3/C1 分段控件统一走 `Segmented`（新增显式 `item_ids` 保持原自动化 ID）；G1 顶栏胶囊修改共用标题栏模板。
- 构建与测试：`cargo xtask ci` 全部通过（fmt / clippy -D warnings / check x86_64-pc-windows-msvc / workspace tests / contract 20 模块 481 操作 / rules）。
- 新预览包：`desktop/target/gpui-preview-20261231-fix29/MediaTools-1.0.140-gpui-preview-win-x64.zip`，**69,146,430 B（≈65.94 MiB，69.1 MB）≤ 75 MB**，SHA-256 见同目录 `SHA256SUMS.txt`；解压校验 201 文件 0 失配；打包脚本新增根目录同名 exe/旧 .NET apphost 文件禁入闸门。
- 解压版冒烟 `scripts/gpui-preview-smoke.py desktop/target/gpui-preview-20261231-fix29`：**49/49 通过，errors=[]**（含加密/离屏启动、MCP 9 工具、格式转换、拼版导出、LUT、水印、时间线转换、sort/undo）。

## 29 条逐条销账

| 编号 | 分类 | 状态 | 改动文件 | 自测结论 / 说明 |
|---|---|---|---|---|
| G1 | 观感差异 | 已修 | `mt-app/src/shell/dock.rs`、`mt-app/src/shell/titlebar.rs` | 对齐原版 `ExpandedExtraPadding=0`、左内边距 12（老板键 11.5）、标签槽只留左侧 6px，选中胶囊左右留白对称（12/12、老板键 11.5/11.5）；悬停胶囊改为按各项弹簧动画宽度实时计算位置/宽度，消除快速点按/扫过间隙时的单帧错位。`dock` 几何单测更新通过；外观像素级最终确认留 Cua。 |
| G2 | 观感差异 | 已修（主项；见备注） | `mt-ui/src/components/disclosure.rs`、`mt-app/src/pages/home/{view,tiles}.rs`、`mt-app/src/pages/settings/view.rs`、`mt-app/src/pages/ingest/view.rs`、`mt-app/src/pages/timeline/{view,page}.rs`、`mt-app/src/pages/watermark/{view,page}.rs`、`mt-app/src/pages/photo_layout/{view,page}.rs`、`mt-app/src/pages/split_lut/{view,page}.rs`；既有外壳弹簧保留 | 补齐 M2 首页卡 hover 上浮 -4px/阴影/箭头 (3.5,-3.5)+.62→1/底色 180ms；M3 卡片按压底色反馈（缩放按主人 2026-12-31 口径：GPUI 无整体缩放，按钮统一下移 1px+底色，不砍动效）；M11 折叠箭头 180ms 0→90° 旋转；M12 设置分区 300ms 错峰 Reveal；M13 收卡完成卡/时间线 DoneCard 350ms、水印结果 300ms、拼版面板 350ms Reveal；M14 LUT 模式卡 hover 140ms 过渡；M18/M19 基线已有 160/220ms Reveal。全部受 `reduce_motion` 约束。备注：M15（实时曲线）为 UI-DIFF 明确的可选待定项，M16（素材整理拖入闪烁）低优先，M17（老板键桌面层动效）spec 明确“属窗口层，本单不做，记待验”，均如实未做。 |
| S1 | 功能不可用 | 已修 | `mt-ui/src/components/confirm_dialog.rs`、`mt-ui/tests/components.rs` | 根因：`gpui-component 1.2.0` 普通 `Dialog` 不渲染 `button_props` 页脚；改用 `window.open_alert_dialog(...).confirm()+button_props(...)`。新增组件测试验证弹窗渲染“确认删除/保留预设”按钮、取消不回调、确认回调一次。撤销页走同一组件本体。 |
| S2 | 行为错误 | 已修 | `mt-app/src/pages/sorter/page.rs`、`mt-app/tests/phase3a_pages.rs` | 成功整理后把 Markdown/JSON 报告写入 `app_folder/reports/YYYYMMDD/`，复制按钮只写两份报告文件路径；`open_report` 同步走真实路径。新增测试验证剪贴板为两条路径且不含报告正文、文件内容一致。 |
| S3 | 排版错位 | 已修 | `mt-app/src/pages/sorter/view.rs` | ONNX DirectML GPU 开关改为与相邻行一致的 `justify_between`（标签左、Switch 右），保留 `SorterDirectMlSwitch` ID 与绑定。相关页面测试通过。 |
| T1 | 功能不可用 | 已修 | `mt-services/src/process_locate.rs`（新增）、`mt-services/src/timeline_service.rs`、`scripts/gpui-pack.py` | 根因：`locate_decrypt_worker` 优先命中根目录旧 163KB .NET apphost。现改为自包含子目录优先 + 候选校验（PE 且不含 `hostfxr_main*` .NET apphost 标记）；新增 3 个单测覆盖“子目录优先/拒绝根目录旧 apphost/仅有效原生根 exe”。打包断言根目录不得出现同名 exe/dll/deps/runtimeconfig，子进程只落子目录。办公室现装旧残留未清。真实加密草稿解密留真机 Cua 复核。 |
| T2 | 行为错误 | 已修 | `mt-app/src/pages/timeline/{page,view}.rs`、`mt-app/tests/timeline_page.rs` | 解析中取消立即作废解析代际、取消 `CancelToken`、复位 `is_parsing`/进度/状态并忽略迟到结果；取消按钮在解析中可用并显示“取消解析”。新增回归测试通过。 |
| T3 | 排版错位 | 已修 | `mt-app/src/pages/timeline/view.rs` | 输出/操作卡从绝对定位浮层移入右侧文档流，位于看板卡之后，不再遮挡看板底行。代码结构复核 + 相关测试通过；可视区观感留 Cua。 |
| T4 | 观感差异 | 已修 | `mt-app/src/pages/timeline/view.rs` | 主转换按钮文案改为“转换所选时间线”（CTA 高 38，保留原 ID）；转换中显示“转换中…”。相关测试通过。 |
| T5 | 行为错误 | 已修 | `mt-app/src/pages/timeline/{page,view}.rs`、`mt-app/tests/timeline_page.rs` | 发现草稿重扫显示进行中/完成文案并 toast 反馈；清理陈旧失败缓存、`parse_error`、旧 FAILED 标题与列表红色 FAILED 徽章；选中草稿消失时清空选中。新增回归测试通过。 |
| T6 | 排版错位 | 已修 | `mt-app/src/pages/timeline/board.rs`、`mt-app/src/pages/timeline/page.rs` | 空态只画高 210 圆角底板与 (x16,y78) 文案，不画标尺/轨道/标记；`effective_duration()` 空态返回 0；有草稿时按实际泳道宽算刻度间隔/居中标签并两端夹紧。新增测试断言空态时长为 0；像素比例留 Cua。 |
| L1 | 功能不可用 | 已修 | `mt-app/src/pages/split_lut/{mod,stage,view,page}.rs` | 根因：共享 `MediaStage` Wipe 分支测量后绝对定位子项在非定高父容器中塌缩露出白色底。改为页内自绘舞台（definite flex 高度 + 量测前 contain 兜底），滑动分屏/并排/仅原图/仅结果均走明确的图片矩形绘制，交互后保持稳定渲染。编译与静态走查通过；交互白屏复现步骤留 Cua 真机复核。 |
| L2 | 行为错误 | 已修 | `mt-app/src/pages/split_lut/{stage,view,page}.rs` | 画布滚轮改为以光标为锚点缩放（25%–1600%，`prevent_default`+`stop_propagation`）；右列改为独立 `overflow_y_scrollbar` 仅本列滚动；舞台中键/拖动平移，缩放百分比显示与适应/1:1 切换复位。缩放数学复用/对齐 `CanvasViewport::zoom_at` 既有单测；真机手势留 Cua。 |
| L3 | 排版错位 | 已修 | `mt-app/src/pages/split_lut/view.rs` | 页面根改为 `size_full + overflow_hidden + flex_col`，页头固定在文档流顶部、内容区内部滚动，不再滑入顶栏 dock 下方。 |
| L4 | 排版错位 | 已修 | `mt-app/src/pages/split_lut/view.rs` | 页头改为独立页头块：标题+徽章一行、副标题完整单行（`whitespace_nowrap`）、工具区独立一行右对齐并位于舞台上方，不再与副标题互挤/折行。 |
| L5 | 观感差异 | 已修 | `mt-app/src/pages/split_lut/view.rs`、`mt-ui/src/icons.rs` | 收藏星标改为描边/实心橙色双态按钮（`LutFavToggleButton`，保留 aria/tooltip 语义文字），点击可切换收藏/取消收藏；填充 SVG 经 mt-ui 新增 `svg_data_element` 绘制。 |
| W1 | 排版错位 | 已修 | `mt-app/src/pages/watermark/canvas.rs` | 预览缩放改为仅取倍率、清除 pan，始终按舞台中心渲染并留 5%（≥12px）内边距，100%→110% 不再左上偏移/越界裁切。 |
| W2 | 行为错误 | 已修 | `mt-app/src/pages/watermark/{page,view}.rs` | 新增队列缩略图缓存：入队后后台用 `WatermarkService::decode_preview_bgra(path,160)` 逐张解码真实缩略图并刷新；全部队列行显示各自真实缩略图，未就绪时仅选中行用大图兜底；移除/清空时释放纹理。`watermark_page` 测试通过；缩略图 UI 留 Cua 复核。 |
| W3 | 排版错位 | 已修 | `mt-app/src/pages/watermark/{view,page}.rs` | 水印页根容器由固定 `size_full` 改为 `w_full().min_h_full()` 交给外壳滚动，队列保持 96px 内滚并去行距，队列所有行与底部操作均可滚到。 |
| P1 | 排版错位 | 已修 | `mt-app/src/pages/photo_layout/{canvas,view,page}.rs`、`mt-ui/src/tokens.rs` | 按 compare 原版基准：画布区统一黑色舞台（新增 `tokens::dark_canvas()`，空态/有图均黑底），右侧 286 逻辑宽预览/设置面板常驻并增加拼接预览摘要；保留原有排版/导出/水印功能。相关页面测试通过；整页观感留 Cua。 |
| P2 | 排版错位 | 已修 | `mt-app/src/pages/photo_layout/canvas.rs` | 关闭 `CanvasSurface` 默认右下缩放条，自绘缩放条浮层固定在黑色画布左下角（原版 ZoomLabel Left），保留 `PhotoLayoutZoomOut/In/Fit` ID 与居中缩放/适应行为。 |
| P3 | 排版错位 | 已修 | `mt-app/src/pages/photo_layout/view.rs` | 输出目录/水印路径改用可换行全宽显示框 + 独立紧凑按钮行（目录/打开/重置、选图/清除），保留原 ID 与行为，不再省略号截断“默认源目录/拼版输出”。 |
| C1 | 观感差异 | 已修 | `mt-app/src/pages/format_convert/view.rs`、`mt-ui/src/components/segmented.rs` | 类型筛选栏改为统一 `Segmented`（完整灰轨道 + 滑动选中块），显式 `item_ids` 保留 `FormatFilterAll/Audio/Video/Image/Encrypted`。`template_pages` 点击筛选测试通过；Segmented 项新增不换行。 |
| A1 | 功能不可用 | 已修 | `mt-app/src/pages/asset_parser/{page,view}.rs`、`mt-app/tests/asset_parser_page.rs` | 历史「重新解析」补齐历史链接（兼容 WinUI `OriginalLink`/`MediaItems` 字段）→ 写入输入框 → 立即 `start_parse`，不再弹“请先粘贴链接”。新增测试验证输入框带原链接且无该警告。 |
| A2 | 行为错误 | 已修 | `mt-app/src/pages/asset_parser/{page,view}.rs`、`mt-app/tests/asset_parser_page.rs` | 历史卡左侧固定 84 宽居中列、84×96 保比例 `Contain` 封面；优先读取 `ThumbnailCacheFile` 本机缓存，缺失回退封面 URL，失败记录避免重复请求。新增测试用自建封面缓存验证载入；在线封面回退未在本机联网自测。 |
| A3 | 排版错位 | 已修 | `mt-app/src/pages/asset_parser/view.rs`、`mt-ui/src/components/segmented.rs` | 解析源/下载模式统一用 `Segmented`（统一灰凹槽 + 唯一居中白色选中块），显式 `item_ids` 保留 `ParserSourceParseVideo/ParserSourceFlyparse/ParserModeManual/ParserModeAuto`。现有与新增测试点击这些 ID 均通过。 |
| B1 | 功能不可用 | 已修 | `mt-services/src/process_locate.rs`、`mt-services/src/boss_key_service.rs`、`scripts/gpui-pack.py` | 根因同 T1：`locate_agent_exe` 优先命中根目录旧 .NET apphost。改为 `bosskey/` 自包含子目录优先 + 候选校验；`boss_key_service` 启动任何失败步骤都回写一致的未启动状态并保存错误详情。单元测试与打包文件布局冒烟（`agent files` 检查 + Rust 进程 usage 退出码 2）通过；提权/UAC 实拉需真机交互，留 Cua 复核。 |
| B2 | 行为错误 | 已修 | `mt-services/src/boss_key_service.rs`、`mt-app/src/pages/boss_key/{page,view}.rs` | 修复启动失败后残留 lifecycle=`启动中` 导致 `is_agent_running` 为真（左卡“守护待命”+顶部临时按钮+徽章“未启动”自相矛盾）；服务与页面失败回退统一为“未启动”且 connected/registered/hidden 清零，徽章补充“启动中”映射，轮询同步比较 connected。 |
| B3 | 观感差异 | 已修 | `mt-app/src/pages/boss_key/page.rs` | 停止/复位守护时同步清除 `status_notice`，不再残留粉色启动失败横幅。 |

## 观察项

| 观察项 | 状态 | 落点与自测 |
|---|---|---|
| MCP `sort_media` dryRun `manifestPath/undoRecordPath` 疑似回退旧批次 | 已修 | `mt-services/src/mcp/executor.rs`：dryRun 无新批次时不再调用 `automation.sort_media.record`，路径直接返回空串。实调验证：预置旧 `Sorter.LastManifestPath=.../20261228-192312-old/manifest.json` 后调用 `sort_media`（默认 dryRun），返回 `dryRun=true, manifestPath="", undoRecordPath=""`，旧路径未出现。 |
| 拼版 P1 以 compare 原版图为基准 | 已在 P1 处理 | 见 P1 行：黑色画布 + 右侧预览面板基准。 |

## 构建 / 测试 / 打包记录

1. `cd desktop && cargo fmt --all && cargo xtask ci`：fmt `--check` 通过、clippy `--workspace --all-targets -D warnings` 通过、check `x86_64-pc-windows-msvc` 通过、workspace tests 全部通过、contract 检查通过（20 模块 / 481 操作 / 172 类型化操作）、rules 全部通过。
2. 新增/更新回归测试：`mt-ui/tests/components.rs`（S1 弹窗按钮/回调）、`mt-app/tests/phase3a_pages.rs`（S2 复制报告路径写文件不写正文）、`mt-app/tests/timeline_page.rs`（T2 解析取消、T5 重扫清 FAILED）、`mt-app/tests/asset_parser_page.rs`（A1 历史重新解析带链接、A2 缓存封面）、`mt-services` process_locate 单测（T1/B1 定位候选）。
3. `python scripts/gpui-pack.py gpui-preview-20261231-fix29`：打包校验通过（含根目录旧 apphost 禁入、子进程目录仅 Rust exe、排除 ffmpeg/libmpv/模型/ONNX），新包 69,146,430 B ≤ 75 MB，解压 201 文件 SHA-256 全部一致。
4. `python scripts/gpui-preview-smoke.py desktop/target/gpui-preview-20261231-fix29`：49/49 通过，errors=[]。
5. MCP dryRun 旧批次回退专项实调：通过（见上表）。

## 遗留 / 说明

- 真机视觉与交互逐按钮细审（G1 像素居中、G2 动效观感、L1/L2/L4/L5 舞台交互、W1-W3 缩略图/滚动、P1-P3 整页对照、T6 看板比例、B1 提权实拉等）按任务要求留待交卷后另派 DeepSeek 用 Cua 逐条细审，本表不冒充细审结论。
- 未 push、未替换 release 包、未覆盖办公室装机目录；办公室现装目录旧残留按主人要求原样保留。
- G2 备注：M15/M16/M17 按 UI-DIFF-SPEC 分别属“可选待定/低优先/本单不做”，未强行加做；按钮按压缩放按主人 2026-12-31 裁决以 1px 下移+底色实现（GPUI 无通用 transform scale）。
