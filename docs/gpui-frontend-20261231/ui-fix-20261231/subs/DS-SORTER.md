# 子单 DS-SORTER：素材整理两栏与分段控件重叠修复（只改素材整理）

工作区：`F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend`，分支 `OuO1107/gpui-frontend-20261231`。
只允许修改：`desktop/crates/mt-app/src/pages/sorter/view.rs`、`desktop/crates/mt-app/src/pages/sorter/page.rs`、`desktop/crates/mt-ui/src/components/segmented.rs`（仅当需修文字溢出时）。
禁止：改其它页、改控件 automation_id / accessibility_id（`Sorter*` 及测试引用）、改后端契约、push、提交。
验收：`cargo check -p mt-app --tests`；`cargo test -p mt-app --test template_pages`（如含 sorter）不回归。

## 施工图原文（素材整理）

原版（`SorterPage.xaml:54-160`）：页头 `Margin="28,70,28,16"`；`SorterWorkspace Padding="28,0,28,24" ColumnSpacing="12"` 两列 `308` + `*`。
- 左列一张卡（padding 16，`RowSpacing="12"`）：①「目标目录」区段标签 + 路径内嵌框（30×30 图标块 + 路径文本 13 Medium + 更换紧凑按钮）②「分类方式」+ 下拉（按后缀 / 按方向 · 快速 / 按方向 · 准确（ONNX））+ 说明文案 12px ③「分组方式」+ 下拉（自动识别日期文件夹 / 整个选中目录一组 / 按日期分组）④「校验通过后删除视频原件」+ 开关 ⑤「高级设置」Expander（并发数 NumberBox 84 宽、说明、完成后打开输出目录、MoveHint）⑥ 底部两个通栏按钮：`扫描预览`（Secondary 34，带 Space 徽记）、`开始整理`（CTA 38，带 ↵ 徽记）。左列下方可再挂 `ScanResultsPanel`（扫描结果卡）。
- 右列 `*`：`VisualizationPanel` 顶部一张大卡：筛选头（横向滚动分类计数 ToggleButton 8,4 圆角 8）+ 下方比例条 + 筛选芯片 + 分组/列表视图内容。

现版（`sorter/view.rs:60-250, 550-630`）：`PageScaffold` 单列：`config_card`（全宽）→ undo_card → results_card。`config_card` 内第一行 PathField，第二行 flex_row（wrap, justify_between）左边两个 3 项 `Segmented` 挤在一起 + 右边三个操作按钮，然后 Disclosure，再 ProgressLine + 状态文字。`Segmented` 项 `flex_1` 且 `px(11)`（`segmented.rs:121-141`）被压缩后文字溢出重叠。

施工：
1. `WidthClass::Wide` 时 body 改为 `flex_row items_start gap(px(12.0))`：左 `div().w(px(308.0)).flex_shrink_0().flex().flex_col().gap(px(12.0))` 放配置卡 + 扫描结果卡；右 `flex_1().min_w_0()` 放 undo 卡 + 结果卡。非 Wide 纵向。
2. 配置卡内：PathField、分类方式、分组方式、删除原件开关、高级设置、底部两按钮（`SorterScanButton`、`SorterStartButton`）按纵向排列；分类方式与分组方式用 `Select`（`mt_ui::Select`，在 `sorter/page.rs` 建两个 `Entity<SelectState<...>>`，写法照 `timeline/view.rs:410` 的 `TimelineDraftSortBox` 或 `settings/view.rs:313`）替代 `Segmented`；文字照原版：
   - 分类方式：`按后缀` / `按方向 · 快速` / `按方向 · 准确（ONNX）`
   - 分组方式：`自动识别日期文件夹` / `整个选中目录一组` / `按日期分组`
   注意：原 `Segmented` 的 id `SorterModeSelector`/`SorterGroupSelector` 挂到 `Select::new(...)` 上，保持 automation_id 不变；on_change 改写 `self.mode` / `self.group_mode` 同现有逻辑（`scan_result = None` 等）。
   下限方案（若 Select 改造受阻）：给两个 `Segmented` 各自独占一行、宽度撑满左列 276px，并把 `Segmented` 项加 `flex_shrink_0()` 与 `whitespace_nowrap()`，确保不换行不溢出。
3. 按钮：`SorterScanButton` 改 `.secondary().full_width()`，`SorterStartButton` 改 `.cta().full_width()`，两者上下 8 间距，位于配置卡底部。
4. 右列 `results_card` 顶部筛选行保留。
5. 页头副标题原版无（`Title="素材整理"` 无 Subtitle），现版 `.subtitle(...)` 删掉。

不要新增原版没有的按钮或说明文字。完成后一句话回报改了哪些文件与 `cargo check` 结果。
