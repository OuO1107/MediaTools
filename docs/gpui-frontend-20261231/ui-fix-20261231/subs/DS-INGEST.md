# 子单 DS-INGEST：收卡台两栏对齐（只改收卡台）

工作区：`F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend`，分支 `OuO1107/gpui-frontend-20261231`。
只允许修改：`desktop/crates/mt-app/src/pages/ingest/view.rs`（如需只读字段可改 `ingest/page.rs` 的 getter，不动逻辑）。
禁止：改其它页、改控件 automation_id / accessibility_id（`Ingest*` 及测试引用）、改后端契约、push、提交。
验收：`cargo check -p mt-app --tests` 通过；`cargo test -p mt-app --test template_pages` 不回归（如该测试含 ingest）。

## 施工图原文（收卡台）

原版骨架（`IngestPage.xaml:60-330`）：
- 外层 `ContentGrid Padding="28,0,28,22" RowSpacing="12" ColumnSpacing="12"`，列：`SourceColumn Width="340"` + `MonitorColumn Width="*"`。
- 左 `SourcePanel`：一张 `StudioCardBorderStyle` 卡（padding 16），内部 `Grid RowSpacing="14"`；上方滚动区 `StackPanel Spacing="14"` 依次：①「来源存储卡」区段标签 + 卡列表（每卡 34×34 圆角 8 图标块 + 标题/路径/容量行，内边距 12 圆角 8）②「拷入目的地」+ 恢复自动按钮 + 路径内嵌框（图标 30×30 + 路径 + 更改按钮）+ 项目后缀输入框（高 34）+ 磁盘空间提示条 ③「拷贝后按后缀整理」+ 开关 ④「更多收卡选项」Expander（拷贝 XML、拷贝完成后打开输出目录）。底部锚定（`Grid.Row=1`）：通栏 `StudioCtaButtonStyle` 高 38「开始收卡」（图标 + 文字居中）、取消按钮（38，可见性切换）、源安全提示。
- 右 `MonitorPanel`：一张卡，`Grid` 4 行：顶部 `MonitorTop Margin="16,12"` 左边 4 个指标组（标签 12px 次要色 + 值 `StudioMetricCounterStyle` 19/SemiBold/等宽 Tabular）：「已拷入 000」「已通过 000」「速率 0 MB/s」「已拷体量 / 预计剩余」，右边「源卡只读 · 不覆盖原名」成功绿标签；下面一条 3px 进度条；主内容 `Margin="16,12"`：空态居中卡（44×44 图标块 + 「选择存储卡后点『开始收卡』」15 SemiBold + 3 枚 badge：大文件高速读写 · 小文件并发 / 源卡只读 · 不覆盖 / 写完再落盘，中断不损文件）或实时传输清单；最底状态条 38 高。

现版（`ingest/view.rs:615-649`）：
- `PageScaffold::new("收卡台")` body 单列 `flex_col gap 16`：`top_section`（宽档时 source_card 与 dest_card 两个 `flex_1` 左右并排）、`telemetry_card`、`details_card`。`source_card`（124 行起）标题「源存储卡（严格只读，绝不改动原卡）」；`dest_card`（177 行起）标题「收卡目标与项目后缀」；`telemetry_card`（289 行起）标题区无大计数，注入 `Badge` 行显示阶段/速度/已校验；`details_card`（约 420 行起）文件明细表。

施工（`ingest/view.rs` 只改视图，不动 `ingest/page.rs` 逻辑与控件 id）：
1. 宽度 `WidthClass::Wide` 时 body 根改为 `flex_row items_start gap(px(12.0))`：左 `div().w(px(340.0)).flex_shrink_0()` 包一张 `Card`（来源 + 目的地 + 开关 + 更多选项 + 底部通栏 CTA），右 `div().flex_1().min_w_0()` 包 `telemetry_card` 与 `details_card`（监视卡）。非 Wide 维持纵向堆叠。
2. 左卡内：`source_card`、`dest_card` 去掉各自的 `Card` 外壳，改成一个 `flex_col gap(px(14.0))` 的卡片内容；路径/后缀/开关/更多选项顺序照原版；`IngestStartButton` 移到底部、`.cta().full_width()`（高 38 通栏），与其下的取消按钮同宽。`IngestResetDestinationButton` 保留 ghost compact。
3. 右卡顶部新增 4 项大计数（19px SEMIBOLD MONO，值取自 `self`：已拷入 = rows 中已拷计数、已通过 = `verified_count`、速率 = `current_speed_mb_s`（1 位小数）、已拷体量/预计剩余 若有）。「源卡只读」标签用 `tokens.status.success` 系。
4. 卡片间距按原版：左右 12、上下 12，删掉现版 `gap(space::MD)`(16) 造成的松散。
5. 页头副标题原版无（`StudioPageHeader Title="收卡台"` 无 Subtitle），现版 `.subtitle("只读安全拷贝存储卡素材，实时吞吐遥测、断点恢复与全量 SHA-256 校验")` 删掉；页头 badge 保留。

补充：不要新增原版没有的按钮或说明文字；不改 `IngestStartButton`/`IngestCancelButton`/`IngestVerifyButton`/`IngestPickSourceButton`/`IngestRefreshButton`/`IngestLoadManifestButton` 等 id。完成后用一句话回报改了哪些行/文件与 `cargo check` 结果。
