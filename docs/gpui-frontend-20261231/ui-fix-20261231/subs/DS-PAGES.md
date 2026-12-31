# 子单 DS-PAGES：其余六页数值与结构对齐（不改收卡台/素材整理/时间线/外壳）

工作区：`F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend`，分支 `OuO1107/gpui-frontend-20261231`。
只允许修改：`desktop/crates/mt-app/src/pages/split_lut/view.rs`、`desktop/crates/mt-app/src/pages/format_convert/view.rs`、`desktop/crates/mt-app/src/pages/asset_parser/view.rs`、`desktop/crates/mt-app/src/pages/boss_key/view.rs`、`desktop/crates/mt-app/src/pages/settings/view.rs`、`desktop/crates/mt-ui/src/layout.rs`、`desktop/crates/mt-app/src/pages/watermark/view.rs`、`desktop/crates/mt-app/src/pages/photo_layout/view.rs`。
禁止：改 ingest/sorter/timeline/shell、改控件 automation_id / accessibility_id、改后端契约、push、提交。
验收：`cargo check -p mt-app --tests`；`cargo test -p mt-app --test phase3a_pages --test template_pages --test watermark_page` 不回归。

## 施工图原文（其余页）

### 分离 LUT `pages/split_lut/`
- 原版（`LutSplitPage.xaml:250-275`）：两列 `*` + `ControlsColumn 344`，`Padding="28,0,28,20" ColumnSpacing="14" RowSpacing="12"`；左 PreviewStage 沉浸无框（`StudioMediaStageBrush`、无边框、圆角 0）：上部工具条、中间舞台撑满、下部 FooterBar `MinHeight=42 Padding="12,6"`；右 Card 参数；模式是 2×2 网格的 `LutModeStyle` 卡片（保留色彩 / 保留明暗 / 色彩明暗混合 / 原始效果，各自有标题与说明，2 列）。
- 现版（`split_lut/view.rs:550-620, 940-980`）：右列 `w(px(360.0))`；模式是 `Segmented` 4 项一行「仅色彩/仅光影/重构/原始」；左 `stage_box h(px(460.0))` 固定高，外层 `MediaStage` 卡（有边框）。
- 施工：
  1. 右列宽 360 → 344（`view.rs:962`）。
  2. 模式 Segmented 换回 2×2 卡片：4 个可点卡片 `rounded(px(radius::CONTROL)).p(px(10.0)).border_1`，标题 13 SEMIBOLD + 说明 11 次要色；文案照原版：`保留色彩` / `保留明暗` / `色彩明暗混合` / `原始效果`（`LutSplitPage.xaml:480-500`）；选中态 `border tokens.accent.base bg tokens.accent.subtle`，未选 `border tokens.border.normal bg tokens.surface.inset`。选中后仍调用现有 `set_mode`。卡片 id 沿用 `LutModeSegmented` 的语义：每个卡片 `id("LutMode-{mode}")` 并 `accessibility_id("LutModeSegmented-{idx}")`（别丢测试能找的 id，若测试用 `LutModeSegmented` 就保留该容器 id）。
  3. 左舞台：把 `h(px(460.0))` 改为撑满剩余高度（`flex_1().min_h(px(320.0))` 或 `h(px(row_h))`），外层去掉 `Card` 边框改用 `bg(tokens.surface.inset)` 无边框（原版沉浸无框 `CornerRadius=0`）。保持 id `LutPreviewStage`。

### 格式转换 `pages/format_convert/`
- 原版（`FormatConvertPage.xaml:294-450`）：`RootGrid Padding="{StudioPagePaddingWide}"`（24,68,24,32）；`ContentGrid MaxWidth="1360" RowSpacing="12"`；副标题「音视频 · 图片 · 加密音乐 · 原文件不动，同名自动加后缀」；顶部 DropZone `Padding="16,12"` 圆角 12 内嵌底 强描边：40×40 圆角 10 图标块 + 主文案 13.5 SemiBold「拖入文件或整个文件夹到这里，点击可直接选择」+ 说明 11.5 + 右侧两个 compact 按钮「选择文件/选择文件夹」。
- 现版（`format_convert/view.rs:100-430, 428-462`）：`FORMAT_CONVERT_INSETS` 宽 24/68/24/32 对齐；无 `content_width` 上限。
- 施工：①`PageScaffold.content_width(1360.0)`；②副标题文案改为原版「音视频 · 图片 · 加密音乐 · 原文件不动，同名自动加后缀」；③核对 drop_zone 文案与 40×40 图标块，按原版改（只改文案与尺寸，id 不动）。

### 媒体解析 `pages/asset_parser/`
- 原版（`AssetParserPage.xaml:280-600`）：`MainContentGrid MaxWidth="1280"`；解析源/下载模式用凹槽分段（parse-video / flyparse；先预览 / 自动最高画质）；结果区与历史区并排：`ContentBodyGrid ColumnSpacing="12"` 列 `*` + `344`。
- 现版（`asset_parser/view.rs:150-300, 870-930`）：`PageScaffold` 无 max width；解析源/下载模式是 `Button` 切换；历史区布局见 `view.rs:550-760`。
- 施工：①`PageScaffold.content_width(1280.0)`；②解析源与下载模式不要改控件类型（id `ParserSourceParseVideo` 等不能变），只把这一组按钮外观统一成凹槽分段：容器 `p(px(2.0)).rounded(px(radius::CONTROL)).bg(tokens.surface.recessed).border_1`，按钮都 `compact()`，选中给 `bg(tokens.control.segment_active) border_1`（若不确认选中色字段名，用 `tokens.accent.subtle` + `tokens.accent.border`）；③右侧历史区 344 宽与结果区并排（`*` + 344，gap 12），对齐现版 `workspace_body`；现版若已是并排则核对宽度为 344。

### 老板键 `pages/boss_key/`
- 原版（`BossKeyPage.xaml:46-75`）：`BossWorkspaceContent Padding="28,70,28,32" Spacing="12"`；`BossLayout ColumnSpacing="12" RowSpacing="12"` 列 `1.2*` + `1*`，行 `1.15*` + `1*`。
- 现版（`boss_key/view.rs:693-733`）：wide 时 `flex_1` 左（hotkey_card + bindings_card）+ 右 `w(px(390.0))`；`BOSSKEY_INSETS` 对齐。
- 施工：右列 390 → 按比例：左容器 `flex_basis(px(0.0)).flex_grow(1.2)`、右容器 `flex_basis(px(0.0)).flex_grow(1.0)`（去掉固定 390；排下现版 `.w(px(390.0)).flex_shrink_0()`）。

### 设置 `pages/settings/`
- 原版（`SettingsPage.xaml:82-110`）：`SettingsRootGrid` 两列：左 `SettingsNavRail Width="172" Padding="14,72,10,20" BorderThickness="0,0,1,0"`（「快捷跳转」+ 7 个跳转按钮 PillHeight 34）；右 `ScrollViewer` 内 `PageContent Padding="24,68,24,24" MaxWidth="900" HorizontalAlignment="Center" Spacing="4"`。
- 现版（`settings/view.rs:1024-1160`）：`jump_rail w(px(172.0)) gap(px(4.0))`；`content_col max_w(px(SETTINGS_CONTENT_WIDTH))` = 800（`layout.rs:2`）；`SETTINGS_INSETS` 宽 28/70/28/32。
- 施工：①`mt-ui/src/layout.rs:2` `SETTINGS_CONTENT_WIDTH` 800 → 900；②`SETTINGS_INSETS` 宽档改 `24.0, 68.0, 24.0, 24.0`；③jump_rail 加 `border_r_1` + `border_color(tokens.border.subtle)`，并 `pr(px(10.0))`（宽 172 含 padding）。

### 批量水印 `pages/watermark/` 与照片拼版 `pages/photo_layout/`（只核对，不改布局数值）
- 水印原版 `Workspace Margin="16,68,16,16" ColumnDefinitions="*,324"`，空态图标块 48×48 圆角 12、标题 15 Medium「拖入图片或文件夹」、说明 12「自动匹配横版和竖版水印」；列表容器高 96；路径区 MaxHeight 112。现版 `view.rs:1260-1295` inspector 324 宽已对齐；若空态/列表高/路径区与上面不一致，按上述数值改。
- 拼版原版 `InspectorColumn Width="286"`、`Root Padding="18,68,18,14"`。现版已对齐；只核对，不改。

不要新增原版没有的按钮或说明文字。完成后一句话回报改了哪些文件与 `cargo check` 结果。
