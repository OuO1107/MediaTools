# 子单 DS-TIMELINE：时间线空标尺比例与两栏布局（只改时间线）

工作区：`F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend`，分支 `OuO1107/gpui-frontend-20261231`。
只允许修改：`desktop/crates/mt-app/src/pages/timeline/board.rs`、`desktop/crates/mt-app/src/pages/timeline/view.rs`。
禁止：改其它页、改控件 automation_id / accessibility_id（`Timeline*` 及测试引用）、改后端契约、push、提交。
验收：`cargo check -p mt-app --tests`；`cargo test -p mt-app --test timeline_page` 通过。

## 施工图原文（时间线转换）

原版（`TimelinePage.xaml:4-152` + `TimelinePage.Studio.cs:557-565,580-600,325-328`）：
- 页头 actions：`发现草稿`、`选择目录` 紧凑按钮。
- `WorkspaceGrid Padding="28,0,28,24" ColumnSpacing="12" RowSpacing="12"` 两列：`DraftColumn 288` + `SettingsColumn *`。
- 左 `DraftPanel`（卡 padding 8）：搜索框（高 34 圆角 7 内嵌，图标 15 + 输入框 13）+ 分段过滤（全部/可转换/含标记，SegmentBar，项 `Padding="8,2" FontSize="11.5"`）+ 计数（等宽 11.5）+ 排序下拉（高 28，12px）+ 草稿列表（行 padding 8,7 圆角 8，缩略图 48×32，标题 12.5 SemiBold，徽章 10px，元数据 11 等宽）。
- 右 `SettingsCard`（卡）：顶部 `Padding="16,14"`：草稿标题 18 SemiBold + 「剪映草稿」标签 + 时间码分段（DF 丢帧优先 / NDF 补偿，水平分段）；`MetadataBar Margin="16,0,16,12" Spacing="18"`：时长/帧率/分辨率/片段/标记提示 5 项（标签区段 12 + 值等宽 13 Medium）；图例行 `Margin="16,0,16,6"`（文字/调整 T、视频轨 V、音频轨 A、顶部标记带 + 「展开全部轨道」紧凑按钮 高24）；`TimelineBoardScroll MaxHeight=380` 内 `CanvasControl Height=210`（空态画「选择草稿后显示真实时间线」x=16 y=78，12px 次要色）；`TimelineNotice Margin="16,6,16,8"`；`TimelineDetailSection` 拆解明细 Expander；`FooterGrid Margin="16,0,16,0" Padding="0,10,0,0"` 上分隔线：左 输出预览文本 + 状态文本，右 取消转换（Secondary）+ 转换所选时间线（Accent 高 38 带播放图标）；进度条 4px；`DoneCard`；底部 `StackPanel Padding="16,10"`：InfoBar、高级 Expander（输出目录与日志设置）、结果。
- 标尺绘制（`Studio.cs:580-599`）：`TimelinePadLeft=16`, `TimelinePadRight=16`, `TimelineTrackLeft=56`；`intervals = clamp((int)(laneWidth/80),1,6)`；每个 tick：`x = leftMargin + laneWidth*fraction`；`RulerTime(durationMicroseconds, tick, intervals)`（末刻度精确等于总时长）；`time = FormatRulerTime(elapsed, duration)`（≥3600s 用 hh:mm:ss.fff 否则 mm:ss.fff）；`labelWidth = time.Length*6.4 + 6`；`labelX = clamp(x - labelWidth/2, leftMargin+2, rightEdge - labelWidth)`；文字 `Rect(labelX, 5, labelWidth, 16)` 10px Cascadia Mono 第三级色；竖线 `x, rulerHeight-2 → x, height-4` 描边色 0.7px 透明度 150；横线 `TimelinePadLeft, rulerHeight → rightEdge, rulerHeight`。
- 空态判定：`_timeline.Duration <= 0`（Studio.cs:557-565）→ 只写字、直接 return，不画标尺/轨道/标记。

现版（`timeline/board.rs:147-560` + `timeline/view.rs:1140-1250`）：
- `render_timeline_board` 永远画 ruler（`h(px(24.0))`，左 `TRACK_LEFT=56`，右区 `flex_1`）和轨道；无草稿时 `effective_duration()=1.0` → 标尺显示 00:00.000…00:01.000，显得比例失真。
- 刻度文字 `absolute().left(relative(frac.min(0.985))).top(4)`，文字以刻度为左边缘，不居中、不按右边界钳制；刻度数 `clamp(track_est/80, 1, 6)` 与原版一致。
- 页面三栏：`view.rs:1179` `control_col w 360`、`view.rs:1232` 左 `w 320`、右 `preview_col flex_1`；原版两栏 288 + *，看板在右栏内部。

施工：
1. `timeline/board.rs`：`render_timeline_board` 入口先判空：无草稿（`page.timeline.is_none()` 或 `duration_microseconds <= 0` 且 `clips.is_empty()`）时返回一个 `h(px(210.0))` 的 `div`，内含 `div().absolute().left(px(16.0)).top(px(78.0)).text_size(px(12.0)).text_color(tokens.text.secondary).child("选择草稿后显示真实时间线")`，不渲染标尺、轨道、标记、播放头。外框保留 `rounded(px(radius::INNER)) bg(tokens.surface.inset)`。
2. 有草稿时的标尺：tick 位置改为居中标签 + 两端钳制：
   - 每个 tick 的容器 `absolute().left(relative(frac)).top(px(5.0)).w(px(0.0))` 放一个 `div().absolute().left(px(-label_w/2.0))` 的文字，`label_w = time.chars().count() as f32 * 6.4 + 6.0`；首 tick 左缘从 `left(px(2.0))` 起，末 tick 右缘不超出 `right - label_w`（即 `offset = (x - label_w/2).clamp(track_left + 2, right_edge - label_w)`；GPUI 里外框 `relative()`，文字 `left(px(offset))` 且 `whitespace_nowrap`）。`format_ruler_time` 已输出 ms 版 `mm:ss.mmm` / `hh:mm:ss.mmm`（`board.rs:133-145`），复用。
   - tick 竖线改为整高 `w(px(1.0)).h_full()` 且 `left(relative(frac))` 的 `bg(tokens.border.strong)`（或 `tokens.border.normal.opacity(0.6)`）；标尺底线可选 `border_b` 1px。
   - 刻度数量口径：`((track_est - TRACK_LEFT - TRACK_RIGHT) / 80.0).floor().clamp(1, 6)`。
3. `timeline/view.rs`：把三栏恢复为原版两栏（`WidthClass::Wide` 时）：左 `div().w(px(288.0)).flex_shrink_0().h(px(row_h)).overflow_y_scroll()` 草稿面板（`draft_panel`，卡 padding 8）；右 `div().flex_1().min_w_0()` 纵向放 `header_card`（草稿标题 + 时间码 + 元数据 + 图例）、`board_card`（看板卡，padding 12，含看板与拆解明细）、`action_card`（输出目录/转换按钮/结果）。`control_col w(360.0)` 删除。原版没有右侧独立「控制列」。窄屏保持现有纵向。
4. 页头：`PageScaffold` 的 `subtitle` 原版没有，删掉现版 subtitle；actions 里保留 `TimelineScanButton`（发现草稿，compact）与 `TimelinePickRootButton`（选择目录，compact 带图标）。

不要新增原版没有的按钮或说明文字；不改任何 `Timeline*` 控件 id。完成后一句话回报改了哪些文件与 `cargo check`/`cargo test -p mt-app --test timeline_page` 结果。
