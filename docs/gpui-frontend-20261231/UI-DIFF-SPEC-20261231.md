# GPUI 界面对齐施工图（对照 WinUI v1.0.134 原版）

工单 MT-GPUI-UIFIX-FM-20261231。日期 2026-12-31。
基准：办公室 `D:\muse\MediaTools-debug` main（v1.0.134）的 `winui/src/MediaTools.WinUI` XAML / C#。
现版：本工作区 `desktop/crates/mt-app`、`desktop/crates/mt-ui`。
红线：首页九卡循环动画保留；不许砍动画动效和功能；不改后端契约与数据格式。视觉终判是主人真机。

约定：
- 「原版」= WinUI 文件与行号；「现版」= GPUI 文件与行号。
- 数值写死；本图查不到的原版值标「待定」并写明缺什么，不许编。
- 动效节拍直接抄原版常量（`StudioInteractionMotion`、`StudioMotion`、`TopNavDockMotion`）。

---

## 0. 主人点名四项的结论（先看这里）

| 点名 | 根因（证据） | 施工去向 |
|---|---|---|
| 收卡台卡片松散 | 原版 `IngestPage.xaml:89-330` 是**两栏一整屏**：左栏固定 340 宽单张卡（来源卡/目的地/选项/底部通栏「开始收卡」锚底），右栏 `*` 一张监视卡（4 项 19px 大计数 + 3px 进度条 + 吞吐曲线 + 当前文件卡 + 实时清单撑满）。现版 `ingest/view.rs:615-649` 是单列堆叠 4 张卡，顶部来源/目标各占一半并排，无大计数、无锚底 CTA。 | §2.1 |
| 素材整理分段控件挤重叠 | 原版 `SorterPage.xaml:54-140` 左栏 308 宽配置卡，分类方式/分组方式是**两行纵向 ComboBox**；现版 `sorter/view.rs:80-130` 把两个 3 项 `Segmented` 和 3 个按钮塞进同一个 `flex_row + flex_wrap + justify_between`，`Segmented` 项 `flex_1` 且 `px(11)`（`segmented.rs:121-141`）被压缩后文字溢出重叠。 | §2.2 |
| 时间线转换空标尺比例失真 | 原版 `TimelinePage.Studio.cs:557-565`：无草稿时只画「选择草稿后显示真实时间线」，**不画标尺、不画轨道**。现版 `timeline/board.rs:147-215` 无论有没有草稿都画 0→1s 标尺（`effective_duration()` 无草稿返回 1.0，`page.rs:870-873`）和 5 条默认轨道；且刻度文字以刻度点为左边界（原版是居中、两端钳制）。 | §2.3 |
| 动效全部缺失 | 现版只保留了按钮 1px 下移 + 底色（`mt-ui/src/motion.rs:46-80`）、分段药丸弹簧（`segmented.rs:62-110`）、开关滑块弹簧（`switch.rs:58-68`）、首页九卡悬停关键帧（`home/page.rs:150-170`）。原版 66 处首页循环通道、顶栏坞弹簧展开、按压缩放/回弹、切页标题/内容入场、Toast 弹簧入场、折叠箭头旋转、首页卡悬停上浮+阴影+箭头滑出、列表/设置条目错峰入场、各页 Reveal 全部没有。 | §3 |

---

## 1. 外壳（`desktop/crates/mt-app/src/shell/`）

### 1.1 顶栏图标坞
- 原版：`TopNavDockMotion.cs` 纯目标态（`TopNavDockLayout.ComputeTarget`）；弹簧 `Selection(.80, 68ms)`；展开项标签透明度在 0.765→0.979 区间显现（`MainWindow.Visuals.cs:987-995`），收起项标签 x=-5；悬停预览胶囊与选中胶囊独立；`Interpolate` 线形插值。
- 现版：`titlebar.rs:100-200` 用 `when(is_expanded, ...)` 瞬时显隐文字，宽度随内容跳变，无弹簧、无位移、无透明度过渡。`dock.rs` 里的 `TopNavDockLayout::compute_target` 已写好但 `titlebar.rs` 没用（只用了 `build_default_dock_layout`/`CenterNavLayout`）。
- 施工（`titlebar.rs`，`dock.rs` 只读不改）：
  1. 每个坞项用 `gpui_kit::base::spring((ElementId::Name(id.clone()), "dock-w"), target_width_f32, selection_spring(), window, cx)` 取动画宽度（`selection_spring()` 来自 `mt_ui::motion`）。target 取 `dock::TopNavDockLayout::compute_target(active, hovered)` 的 `item_widths[ix]`（项宽 40、BossKey 50；展开 delta 已经在 dock.rs 里按 `LabelSlotWidth` 算好）。
  2. 标签容器 `w(px(label_slot))` 固定，标签 `opacity(spring 值 0→1)` 与 `left(px(-5 → 0))` 由同一弹簧驱动（用 `spring` 第二个通道 `"dock-lbl"` 目标 0/1）。
  3. 胶囊背景宽度 = `capsule_width`，按 `spring((与非活动项), "dock-capsule", ...)` 驱动；左右位置用 `capsule_left`。
  4. `cx.reduce_motion()` 为真时所有弹簧 `with_travel(false)` 直接落目标（与 `segmented.rs:62-68` 写法一致）。
  5. 悬停胶囊：`show_hover_pill` 时在 `(hover_pill_x, hover_pill_width)` 画 `tokens.topbar.item_hover` 圆角 16 的底层块，放在项目之前、`absolute()`。

### 1.2 侧栏选中指示条
- 原版：`MainWindow.Visuals.cs:224-243` `MoveNavIndicator` 用 `StudioInteractionMotion.Selection` 弹簧移动 3×18 指示条与 36 高选中底块（`SetTranslation`）。
- 现版：`sidebar.rs:56-66` 活动行静态 `border_1` + 静态 3×18 竖条，无过渡。
- 施工：`sidebar.rs` 给每行挂 `spring((id,"sb-y"), row_top_f32, selection_spring(), window, cx)`；在侧栏容器 `relative()` 下画一条绝对定位指示条 `top(px(y)) left(px(0)) w(px(3)) h(px(18)) rounded(px(1.5)) bg(tokens.accent.base)`；活动行底块同样用弹簧 `top` 定位的绝对块（`w_full h(px(36)) rounded(px(radius::CONTROL)) bg(tokens.surface.card) border_1`）。行高 36 已在 `sidebar.rs:46`。

### 1.3 切页入场
- 原版：`MainWindow.Visuals.cs:141-142` 标题 `Reveal(title, 0, 175, 4, fadeIn:false)`、工作区 `Reveal(area, 28, 185, 5, fadeIn:false)`：即 175ms 内从 +4px 上移到 0；28ms 后 185ms 从 +5px 上移到 0；不淡入。
- 现版：`shell/mod.rs:212-255` `navigate()` 直接换页，无任何过渡。
- 施工：`shell/mod.rs` 的 `AppShell` 增加 `nav_epoch: u64`（每次 `active_page` 变更 +1）。页面容器外包一层 `with_animation((ElementId::Name("PageEnter".into()), nav_epoch), Animation::new(Duration::from_millis(185)).with_easing(..., 复用 StudioMotion.Progress 的 cubic-bezier(0.16,1,0.3,1) = Curve 类似), |el, t| el.top(px((1.0 - t) * 5.0)))`；页头单独用 175ms 的 4px 版本。`reduce_motion` 下 `with_animation` 自动静态（gpui-fast `animation.rs` 文档已说明）。标题/内容的分离较难：若只做一层，用 185ms/5px。

### 1.4 Toast 入场
- 原版：`MainWindow.Visuals.cs:104-115` 进入：y 从 16 弹簧到 0，`damping .78, period 42ms`；离开反向。
- 现版：`toast.rs:79-125` 静态显示，无动画。
- 施工：`toast.rs` 外层胶囊套 `with_animation((ElementId::Name("ToastIn".into()), toast_seq), Animation::new(Duration::from_millis(260)), |el, t| ...)` 使 `pb` 或 `bottom` 从 `24+16*(1-ease)` 过渡；更贴近原版的是 `spring` 坐标：`spring((id,"toast-y"), 0.0, toast_in_spring(), window, cx)` 并 `bottom(px(24.0 + y))`。`toast_in_spring()` 已在 `motion.rs:36-40` 定义。

### 1.5 按钮按压
- 原版：主按钮按压缩放 0.96、普通按钮 0.98（`StudioInteractionMotion.PrimaryScale/ButtonScale`），按压弹簧 `damping .86, period 26ms`，松手弹簧 `.72 / 58ms`；同时有 1px 下移。
- 现版：`motion.rs:46-80` 只有 1px `top` 位移 + 底色。
- 施工：在 `apply_button_press` 不改成缩放（GPUI 无 transform scale，改布局尺寸会挤动相邻项）——用 `margin` 内缩近似：按下时 `mx(px(-1.0)) my(px(-1.0))`? 这会撑大。**方案待定**：缺 gpui 的元素级 scale 手段；先保留 1px 下移并补齐 hover 过渡（见 3.3），缩放项标待定交王姐裁。

### 1.6 折叠箭头旋转
- 原版：`StudioMotion.Rotate(element, expanded)` 180ms cubic-bezier(.25,.1,.25,1) 旋转 0→90°。
- 现版：`disclosure.rs:58-60` 直接切 `ChevronDown`/`ChevronRight` 图标，无旋转。
- 施工：`disclosure.rs` 保留图标切换即可；若要旋转用 `with_animation((id,"chev"), Animation::new(180ms), |el,t| el.rotate?)`——GPUI 无 rotate，**待定**，跳过并注明。

---

## 2. 页面逐页差异

### 2.1 收卡台 `pages/ingest/`（主人点名）
原版骨架（`IngestPage.xaml:60-330`）：
- 外层 `ContentGrid Padding="28,0,28,22" RowSpacing="12" ColumnSpacing="12"`，列：`SourceColumn Width="340"` + `MonitorColumn Width="*"`。
- 左 `SourcePanel`：一张 `StudioCardBorderStyle` 卡（padding 16），内部 `Grid RowSpacing="14"`；上方滚动区 `StackPanel Spacing="14"` 依次：①「来源存储卡」区段标签 + 卡列表（每卡 34×34 圆角 8 图标块 + 标题/路径/容量行，内边距 12 圆角 8）②「拷入目的地」+ 恢复自动按钮 + 路径内嵌框（图标 30×30 + 路径 + 更改按钮）+ 项目后缀输入框（高 34）+ 磁盘空间提示条 ③「拷贝后按后缀整理」+ 开关 ④「更多收卡选项」Expander（拷贝 XML、拷贝完成后打开输出目录）。底部锚定（`Grid.Row=1`）：通栏 `StudioCtaButtonStyle` 高 38「开始收卡」（图标 + 文字居中）、取消按钮（38，可见性切换）、源安全提示。
- 右 `MonitorPanel`：一张卡，`Grid` 4 行：顶部 `MonitorTop Margin="16,12"` 左边 4 个指标组（标签 12px 次要色 + 值 `StudioMetricCounterStyle` 19/SemiBold/等宽 Tabular）：「已拷入 000」「已通过 000」「速率 0 MB/s」「已拷体量 / 预计剩余」，右边「源卡只读 · 不覆盖原名」成功绿标签；下面一条 3px 进度条；主内容 `Margin="16,12"`：空态居中卡（44×44 图标块 + 「选择存储卡后点『开始收卡』」15 SemiBold + 3 枚 badge：大文件高速读写 · 小文件并发 / 源卡只读 · 不覆盖 / 写完再落盘，中断不损文件）或实时传输清单；最底状态条 38 高。
现版（`ingest/view.rs:615-649`）：
- `PageScaffold::new("收卡台")` body 单列 `flex_col gap 16`：`top_section`（宽档时 source_card 与 dest_card 两个 `flex_1` 左右并排）、`telemetry_card`、`details_card`。`source_card`（124 行起）标题「源存储卡（严格只读，绝不改动原卡）」；`dest_card`（177 行起）标题「收卡目标与项目后缀」；`telemetry_card`（289 行起）标题区无大计数，注入 `Badge` 行显示阶段/速度/已校验；`details_card`（约 420 行起）文件明细表。
施工（`ingest/view.rs` 只改视图，不动 `ingest/page.rs` 逻辑与控件 id）：
1. 宽度 `WidthClass::Wide` 时 body 根改为 `flex_row items_start gap(px(12.0))`：左 `div().w(px(340.0)).flex_shrink_0()` 包一张 `Card`（来源 + 目的地 + 开关 + 更多选项 + 底部通栏 CTA），右 `div().flex_1().min_w_0()` 包 `telemetry_card` 与 `details_card`（监视卡）。非 Wide 维持纵向堆叠。
2. 左卡内：`source_card`、`dest_card` 去掉各自的 `Card` 外壳，改成一个 `flex_col gap(px(14.0))` 的卡片内容；路径/后缀/开关/更多选项顺序照原版（去掉「收卡目标与项目后缀」小标题也可，保留区段标签即可）；`IngestStartButton` 移到底部、`.cta().full_width()`（高 38 通栏），与其下的取消按钮同宽。`IngestResetDestinationButton` 保留 ghost compact。
3. 右卡顶部新增 4 项大计数（19px SEMIBOLD MONO，值取自 `self`：已拷入 = rows 中已拷计数、已通过 = `verified_count`、速率 = `current_speed_mb_s`（1 位小数）、已拷体量/预计剩余 若有）。「源卡只读」标签用 `tokens.status.success` 系。
4. 卡片间距按原版：左右 12、上下 12，删掉现版 `gap(space::MD)`(16) 造成的松散。
5. `PageScaffold.insets` 宽档底改为 22（原版已 22，`INGEST_INSETS.wide.bottom=22`，确认不动）。
6. 原版无副标题（`StudioPageHeader Title="收卡台"` 无 subtitle），现版 `.subtitle("只读安全拷贝…")` 删掉；徽章改由 `actions` 位呈现「就绪」等状态文本？原版页头 actions 是：读取上次结果 / 刷新盘符 紧凑按钮 + 右上「就绪」徽章，徽章在现版是 `badge`。保留现状即可（不新增）。

### 2.2 素材整理 `pages/sorter/`（主人点名）
原版（`SorterPage.xaml:54-160`）：页头 `Margin="28,70,28,16"`；`SorterWorkspace Padding="28,0,28,24" ColumnSpacing="12"` 两列 `308` + `*`。
- 左列一张卡（padding 16，`RowSpacing="12"`）：①「目标目录」区段标签 + 路径内嵌框（30×30 图标块 + 路径文本 13 Medium + 更换紧凑按钮）②「分类方式」+ 下拉（按后缀 / 按方向 · 快速 / 按方向 · 准确（ONNX））+ 说明文案 12px ②「分组方式」+ 下拉（自动识别日期文件夹 / 整个选中目录一组 / 按日期分组）③「校验通过后删除视频原件」+ 开关 ④「高级设置」Expander（并发数 NumberBox 84 宽、说明、完成后打开输出目录、MoveHint）⑤ 底部两个通栏按钮：`扫描预览`（Secondary 34，带 Space 徽记）、`开始整理`（CTA 38，带 ↵ 徽记）。左列下方可再挂 `ScanResultsPanel`（扫描结果卡）。
- 右列 `*`：`VisualizationPanel` 顶部一张大卡：筛选头（横向滚动分类计数 ToggleButton 8,4 圆角 8 + 右侧）、比例条 `Height=2` 分隔？原文 `RowDefinition Height="2"` 是分隔线，每列；下方 5 槽比例条 + 筛选芯片 + 分组/列表视图内容。
现版（`sorter/view.rs:60-250, 550-630`）：`PageScaffold` 单列：`config_card`（全宽）→ undo_card → results_card。`config_card` 内第一行 PathField，第二行 flex_row（wrap, justify_between）左边两个 3 项 `Segmented` 挤在一起 + 右边三个操作按钮，然后 Disclosure，再 ProgressLine + 状态文字。
施工：
1. `WidthClass::Wide` 时 body 改为 `flex_row items_start gap(px(12.0))`：左 `div().w(px(308.0)).flex_shrink_0().flex().flex_col().gap(px(12.0))` 放配置卡 + 扫描结果卡；右 `flex_1().min_w_0()` 放 undo 卡 + 结果卡。非 Wide 纵向。
2. 配置卡内：PathField、分类方式、分组方式、删除原件开关、高级设置、底部两按钮（`SorterScanButton`、`SorterStartButton`）**按纵向排列**；分类方式与分组方式用 `Select`（`mt_ui::Select`，需在 `sorter/page.rs` 建两个 `Entity<SelectState<...>>`，写法照 `timeline/view.rs:410` 的 `TimelineDraftSortBox` 或 `settings/view.rs:313`）替代 `Segmented`；文字照原版：
   - 分类方式：`按后缀` / `按方向 · 快速` / `按方向 · 准确（ONNX）`
   - 分组方式：`自动识别日期文件夹` / `整个选中目录一组` / `按日期分组`
   如果不想动 `page.rs` 建 SelectState，则最低限度：给两个 `Segmented` 各自独占一行、宽度撑满左列 276px，并把 `Segmented` 项 `.px(px(8.0))` 且加 `whitespace_nowrap()`，确保不换行不溢出（`segmented.rs` 加 `.flex_shrink_0()` 到项/文本）。**选择 Select 方案为正式做法**，因为要还原原版 ComboBox 形态。
3. 按钮：`SorterScanButton` 改 `.secondary().full_width()`，`SorterStartButton` 改 `.cta().full_width()`，两者上下 8 间距，位于配置卡底部。
4. 右列 `results_card` 顶部筛选行保留。
5. 页头副标题原版无（`Title="素材整理"` 无 Subtitle），现版 `.subtitle(...)` 删掉。

### 2.3 时间线转换 `pages/timeline/`（主人点名）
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
- 页面三栏：`view.rs:1179` `control_col w 360`、`view.rs:1232` 左 `w 320`、右 `preview_col flex_1` —— 原版两栏 288 + *，看板在右栏内部。现版还把看板卡做成了第 3 列，和原版不一样。
施工：
1. `timeline/board.rs`：`render_timeline_board` 入口先判空：`let has_timeline = page.timeline.as_ref().is_some_and(|t| t.duration_microseconds > 0);`（与 `effective_duration` 同源，或直接判 `duration <= 0.001 && clips.is_empty()`）→ 为空时返回一个 `h(px(210.0))` 的 `div`，内含 `div().absolute().left(px(16.0)).top(px(78.0)).text_size(px(12.0)).text_color(tokens.text.secondary).child("选择草稿后显示真实时间线")`，不渲染标尺、轨道、标记、播放头。外框保留 `rounded(px(radius::INNER)) bg(tokens.surface.inset)`。
2. 有草稿时的标尺：tick 位置改为居中标签 + 两端钳制：
   - 每个 tick 的容器 `absolute().left(relative(frac)).top(px(5.0)).w(px(0.0))` 放一个 `div().absolute().left(px(-label_w/2)) ... text_size(px(10.0)).font_family(fonts::MONO).child(format_ruler_time(t))`，其中 `label_w = time.chars().count() as f32 * 6.4 + 6.0`；首 tick 左缘从 `left(px(2.0))` 起，末 tick 右缘不超出 `right - label_w`（即 `offset = (x - label_w/2).clamp(track_left + 2, right_edge - label_w)`；GPUI 里用 `left(px(offset))` + 外框 `relative()`）。`format_ruler_time` 已输出 ms 版 `mm:ss.mmm` / `hh:mm:ss.mmm`，与 `TimelinePageSupport.FormatRulerTime` 一致（`board.rs:133-145`）。
   - tick 竖线改为整高 `w(px(1.0)).h_full()` 且 `left(relative(frac))` 的 `bg(tokens.border.strong)`（原版 alpha150 .7px，GPUI 用 `tokens.border.normal` 或 `.opacity(0.6)`）；标尺底线 `border_b` 1px 可选。
   - 刻度数量口径：`((track_est - TRACK_LEFT - TRACK_RIGHT) / 80.0).floor().clamp(1, 6)`。
3. `timeline/view.rs`：把三栏恢复为原版两栏（`WidthClass::Wide` 时）：左 `div().w(px(288.0)).flex_shrink_0().h(px(row_h)).overflow_y_scroll()` 草稿面板（`draft_panel`，卡 padding 8）；右 `div().flex_1().min_w_0()` 纵向放 `header_card`（草稿标题 + 时间码 + 元数据 + 图例）、`board_card`（看板卡，padding 12，含看板与拆解明细）、`action_card`（输出目录/转换按钮/结果）。`control_col w(360.0)` 删除。原版没有右侧独立「控制列」，所有设置都在右卡内自上而下；`view.rs:1179-1203` 的 `control_col/preview_col` 合并进右列。窄屏保持现有纵向。
4. 页头：`PageScaffold` 的 `subtitle` 原版没有（`Title="时间线转换"` 自身无 Subtitle；只有页头 actions「发现草稿 / 选择目录」），删掉现版 subtitle；actions 里保留 `TimelineScanButton`（发现草稿，compact）与 `TimelinePickRootButton`（选择目录，compact 带图标）。

### 2.4 首页 `pages/home/`（九卡）
- 原版（`HomePage.xaml:150-200` + `HomeGridLayout.cs`）：`PageContent Padding="24,68,24,18"`（宽屏 `HomeGridLayout` 给出左右 24/32、上 68/72、下 18/22）；`GreetingGrid ColumnSpacing="16" RowSpacing="4" Margin="0,0,0,8"`，左 StackPanel Spacing 2（日期 HomeLabel 11.5 等宽 + 问候 26 SemiBold LineHeight 30，宽屏 30/34，窄屏 22/26；逗号后「从哪一步开始」与问号用 muted 色）；右 ClockPanel Spacing 2 右对齐（时间码 18 等宽 + 「25 FPS · 实时时间码」11.5 等宽）；`Workflow` wrap 紧凑按钮 + →（Margin 下 8）；`Bento` 9 卡等宽 3 列（宽屏），gap 12（宽屏 ≥1440 为 14），行高 `clamp(fit,186..224)`，每卡 padding `16,14`（宽屏 `18,15`），MinHeight 182（窄 182），圆角 12 卡面 + 顶部 1px 高光条（`TileTopHighlight` 左右 margin 10、透明度 0.55）+ 阴影遮罩；卡内三行：顶行 模块名 11.5 等宽 + 徽章 高 19 padding 6,0 圆角 5 + 箭头 14×14（默认透明度 0.62），中行舞台（圆角 8、内嵌底、1px 细边框、Padding `10,4`、Viewbox MaxHeight 82，240×80 画布居中），底行 标题 14.5 SemiBold + 描述 11.5 caption 一行 + 右侧状态标签（高 22 padding 7,0 圆角 5）。
- 现版（`home/view.rs:146-330, 340-610`）：`HOME_INSETS`（窄 14/68/14/18、中 18/68、宽 24/68、超宽 32/72/22）对齐；日期 11.5 MONO；问候字体/字号一致；时钟 `font_size::COUNTER` 19（原版 18）；工作流按钮 `compact`；Bento `gap` 14/12、行高 186/182、列 3/2/1、pad 16/13 与 18/15 一致；卡片高度用固定 row_height 186（原版宽屏可撑到 224 自适应）；舞台 `h(px(92.0))`（原版 Viewbox MaxHeight 82 + stage padding 10,4）；无顶部高光条；箭头 `arrow_element`（见 `view.rs:300-320`）。
- 施工：
  1. `home/view.rs` 时钟字号 19 → 18（`font_size::CLOCK_HOME`? 无此 token，直接 `px(18.0)`，或加 token）。
  2. 问候行：把「从哪一步开始？/，」拆 run 上 muted 色——GPUI 单 text child 无法局部着色，**待定**（需接受整行同色或改成多 span）；标待定。
  3. 卡片舞台高 92 → 82（`h(px(82.0))`）并把内边距设为 `px(px(10.0)).py(px(4.0))`（现版无内边距），`render_illustration` 画布 240×80 居中（现在大概是直接铺满 92 高）。见 `view.rs:258-270`。
  4. 行高：宽屏 `row_height = clamp((available-2*gap)/3, 186, 224)`，其中 `available = win_h - (102 + pad.top + pad.bottom)`（`HomeGridLayout.cs:48-65`），窄屏固定 182；`home/view.rs:362` 改。
  5. 卡片顶行加高光条：卡内第一层 `div().absolute().top(px(0.0)).left(px(10.0)).right(px(10.0)).h(px(1.0)).bg(tokens.home.tile_highlight? 无 token)`——原版刷名 `StudioHomeTileTopHighlightBrush`，GPUI `tokens::home` 结构待查；**待定**：缺失高光刷 token，若无对应色用 `tokens.border.subtle.opacity(0.55)`，标待定。
  6. 箭头默认透明度 0.62 → hover 时 1.0 并斜向位移 (3.5, -3.5)，弹簧 `damping .78, period 18ms`（`MainWindow.Visuals.cs:1468-1471`）。`view.rs` `arrow_element` + `hover_spring()`（`motion.rs:28-34`）。
  7. 卡 hover：原版有 `PointerOver` 底 `StudioHomeTileHoverSurfaceBrush` + 边框 + 阴影（`AttachHomeTileMotion`：阴影 blur 22 偏移 y8，浅色不透明度 .11；按下 blur 10 y3 .05）；现版只换 bg/border。阴影 GPUI 无直接 shadow，**待定**（可加 `shadow` 若 gpui 支持；gpui kit Div 有 `shadow` 方法待核）。已有一条：hover 时 `border_color(tokens.accent.border)` 已有。
  8. 九卡循环动画：现版 `home/page.rs:150-170` + `tiles.rs` 保留不动（红线）。检查 `reduce_motion` 判定：`HomePage::is_reduce_motion = cx.reduce_motion() || platform.appearance.reduce_motion()`；系统「动画效果」开时 `SPI_GETCLIENTAREAANIMATION` 返回 1 → reduce=false，正常。**真机复核项**：若仍不动，查 `on_hover` 是否被子元素遮挡（把 `.id` 移到卡根，已是）。

### 2.5 分离 LUT `pages/split_lut/`
- 原版（`LutSplitPage.xaml:250-275`）：两列 `*` + `ControlsColumn 344`，`Padding="28,0,28,20" ColumnSpacing="14" RowSpacing="12"`；左 PreviewStage 沉浸无框（`StudioMediaStageBrush`、无边框、圆角 0）：上部工具条（适应/1:1 等）、中间舞台撑满、下部 FooterBar `MinHeight=42 Padding="12,6"`；右 Card 参数；模式是 2×2 网格的 `LutModeStyle` 卡片（保留色彩 / 保留明暗 / 色彩明暗混合 / 原始效果，各自有标题与说明，2 列）。
- 现版（`split_lut/view.rs:550-620, 940-980`）：右列 `w(px(360.0))`；模式是 `Segmented` 4 项一行「仅色彩/仅光影/重构/原始」；左 `stage_box h(px(460.0))` 固定高，外层 `MediaStage` 卡（有边框）。
- 施工：
  1. 右列宽 360 → 344（`view.rs:962`）。
  2. 模式 Segmented 换回 2×2 卡片：4 个可点卡片 `rounded(px(radius::CONTROL)).p(px(10.0)).border_1`，标题 13 SEMIBOLD + 说明 11 次要色；文案照原版：`保留色彩` / `保留明暗` / `色彩明暗混合` / `原始效果`（`LutSplitPage.xaml:480-500`）；选中态 `border tokens.accent.base bg tokens.accent.subtle`，未选 `border tokens.border.normal bg tokens.surface.inset`。选中后仍调用现有 `set_mode`。
  3. 左舞台：把 `h(px(460.0))` 改为撑满剩余高度（`flex_1().min_h(px(320.0))` 或按 `row_h` 计算），外层去掉 `Card` 边框改用 `bg(tokens.surface.inset)` 无边框（原版沉浸无框 `CornerRadius=0`）。
  4. `LUT_INSETS` 宽档底 20 已对齐；页头 margin 与 `PageScaffold` 现状差 12→16，暂不动。

### 2.6 批量水印 `pages/watermark/`
- 原版（`WatermarkPage.xaml:15-135`）：`Workspace Margin="16,68,16,16" RowSpacing="12" ColumnSpacing="12" ColumnDefinitions="*,324"`：页头跨两列，左 `MediaPane` 行 `*,Auto,Auto,Auto`（大舞台卡 `StudioMediaStageBrush` 圆角 12 + 空态图标 48 圆角 12 + 列表行高 96 + 路径区 MaxHeight 112），右 324 设置列（`SettingsScroll` 内 Card 组）。
- 现版（`view.rs:1260-1295`）：非窄时 inspector `w(px(324.0))` 对齐；`max_h(px(540.0))` 给 inspector 滚动；队列行高等见 `view.rs:150,175`。
- 施工：核对项（DS 子单逐项确认）：①舞台为空态时图标块 48×48 圆角 12、标题 15 Medium「拖入图片或文件夹」、说明 12「自动匹配横版和竖版水印」；②左侧文件列表容器高 96；③路径区 MaxHeight 112。现版若一致则不改；不一致按原版数值改。

### 2.7 照片拼版 `pages/photo_layout/`
- 原版（`PhotoLayoutPage.xaml:70-146`）：`Root Padding="18,68,18,14"`；`InspectorColumn Width="286"`；工具栏段交通用 `Segmented` 风格；模式单选 `PhotoLayoutModeRadioStyle`。
- 现版（`view.rs:630-667, 801-825`）：右列 `w(px(286.0))` 对齐；`PHOTOLAYOUT_INSETS` 18/68/18/14 对齐；`mixed modal` 宽 420。
- 施工：核对项：①工具栏按钮/分段与模式单选文案；②画布区/检查器卡片间距（原版 `ColumnSpacing="8"`/`Spacing="6"` 等）；现版 `gap(px(space::SM))`=8，一致。

### 2.8 格式转换 `pages/format_convert/`
- 原版（`FormatConvertPage.xaml:294-450`）：`RootGrid Padding="{StudioPagePaddingWide}"`（24,68,24,32）；`ContentGrid MaxWidth="1360" RowSpacing="12"`；页头 Title 格式转换，副标题「音视频 · 图片 · 加密音乐 · 原文件不动，同名自动加后缀」；顶部 DropZone `Padding="16,12"` 圆角 12 内嵌底 强描边：40×40 圆角 10 图标块 + 主文案 13.5 SemiBold「拖入文件或整个文件夹到这里，点击可直接选择」+ 说明 11.5 + 右侧两个 compact 按钮「选择文件/选择文件夹」；ToolbarGrid 两列 Auto/*（FilterBar 分段 + 预设）；队列；底部；历史卡（ScrollViewer MaxHeight 区域）。
- 现版（`format_convert/view.rs:100-430, 428-462`）：`FORMAT_CONVERT_INSETS` 宽 24/68/24/32 对齐；无 `content_width` 上限（`PageScaffold` 默认不设 max width）；drop_zone/过 filter 行/queue/bottom/history 结构在。
- 施工：①`PageScaffold.content_width(1360.0)`（原版 MaxWidth 1360 居中）；②副标题文案改为原版「音视频 · 图片 · 加密音乐 · 原文件不动，同名自动加后缀」；③核 drop_zone 文案与 40×40 图标块（现版 `view.rs:100-170` 如有偏差按原版改）。

### 2.9 媒体解析 `pages/asset_parser/`
- 原版（`AssetParserPage.xaml:280-600`）：`MainContentGrid MaxWidth="1280"`；`StudioPageHeader` 副标题 + actions；输入区卡；解析源/下载模式用 `SegmentBar` 分段（parse-video / flyparse；先预览 / 自动最高画质）；结果区与历史区并排：`ContentBodyGrid ColumnSpacing="12"` 列 `*` + `344`（右侧历史卡 344 宽）。
- 现版（`asset_parser/view.rs:150-300, 870-930`）：`PageScaffold` 无 max width；解析源/下载模式是 `Button` 切换（active 时 `.primary()`，否则 `.compact()`），不是分段控件；历史区布局见 `view.rs:550-760`（未见 344 右列）。
- 施工：①`PageScaffold.content_width(1280.0)`；②解析源与下载模式改为 `Segmented`（`mt_ui::Segmented`，id 保持 `ParserSourceParseVideo`/`ParserSourceFlyparse` 不能改——Segmented 的 item id 是自动 `{id}-{ix}`，会破坏现有 id！**注意**：测试/冒烟依赖 `ParserSourceParseVideo` 等 id。所以这里**不改**控件类型，只把未选中的 compact 改成 `ghost` 或调样式成凹槽分段？**待定**：原版 SegmentBar 的 id 在 ToggleButton 上；GPUI Segmented 生成的 id 是拼接的，改会破坏自动化。标待定，先保持按钮，仅统一高度/圆角/底色成凹槽样式：容器 `p(px(2.0)).rounded(px(radius::CONTROL)).bg(tokens.surface.recessed).border_1`，两个按钮都 `compact()`，选中给 `bg(tokens.control.segment_active) border_1`。
  ③右侧历史区 344 宽与结果区并排（`ContentBodyGrid` `*` + 344，gap 12）；确认现版 `workspace_body` 结构对齐，必要时改。
  ④副标题原版文案（`AssetParserPage.xaml:322-327` 子标题文本待查，现版「粘贴分享链接，按选定解析源提取素材与文案：parse-video 本地免账号，flyparse 使用自己的账号。」——保留）。

### 2.10 老板键 `pages/boss_key/`
- 原版（`BossKeyPage.xaml:46-75`）：`BossWorkspaceContent Padding="28,70,28,32" Spacing="12"`；`BossLayout ColumnSpacing="12" RowSpacing="12"` 列 `1.2*` + `1*`，行 `1.15*` + `1*`（上左热键、下左绑定列表；右预设/选项）。
- 现版（`boss_key/view.rs:693-733`）：wide 时 `flex_1` 左（hotkey_card + bindings_card）+ 右 `w(px(390.0))`；`BOSSKEY_INSETS` 28/70/28/32 对齐。
- 施工：右列宽 390 → 按比例 `1.2* / 1*` 换算：内容宽 W，右列 = W/2.2 ≈ (W-16)/2.2；GPUI 可用 `flex_1` 左 + `flex_1` 右近似 1:1，或右 `w(px( (content_w)/2.2 ))`。**待定**：精确换算需要拿 `content_w`，PageScaffold 已算好 `pad`；用 `flex_grow(1.2)`/`flex_grow(1.0)` + `flex_basis_0` 即可等价（左 1.2、右 1.0）。改 `view.rs:704-713` 左右容器 `flex_basis(px(0.0)).flex_grow(1.2)` / `flex_grow(1.0)` 去掉固定 390。

### 2.11 设置 `pages/settings/`
- 原版（`SettingsPage.xaml:82-110`）：`SettingsRootGrid` 两列：左 `SettingsNavRail Width="172" Padding="14,72,10,20" BorderThickness="0,0,1,0"`（「快捷跳转」11.5 SemiBold Margin 12,0,0,8 + 7 个跳转按钮 PillHeight 34）；右 `ScrollViewer` 内 `PageContent Padding="24,68,24,24" MaxWidth="900" HorizontalAlignment="Center" Spacing="4"`。
- 现版（`settings/view.rs:1024-1160`）：`jump_rail w(px(172.0)) gap(px(4.0))`（无右侧分隔线、`Padding` 近似）；`content_col max_w(px(SETTINGS_CONTENT_WIDTH))` = 800（`layout.rs:2`）← 原版 MaxWidth 900；`SETTINGS_INSETS` 宽 28/70/28/32（原版实际由 PageContent 24/68/24/24 决定）。
- 施工：
  1. `mt-ui/src/layout.rs:2` `SETTINGS_CONTENT_WIDTH` 800 → 900。
  2. `SETTINGS_INSETS` 宽档改 `24.0, 68.0, 24.0, 24.0`（中/窄保持现档或按窄 16,66,16,24；现 `14/68` 与 `20/70` 为自定，原版窄窗未查，**待定**，先只改宽档）。
  3. jump_rail 加 `border_r_1` + `border_color(tokens.border.subtle)`，并铺 `pr(px(10.0))`（原版 Padding 14,72,10,20 → 宽 172 含左右 padding）。

---

## 3. 动效专章（逐项：原版有 · 现版缺）

原版节拍常量（`StudioInteractionMotion.cs` / `MainWindow.Visuals.cs:1151-1180`）：
- Selection 弹簧 `.80 / 68ms`；ButtonRelease `.72 / 58ms`；Press `.86 / 26ms`；Hover `.78 / 18ms`；Toggle `.66 / 17ms`；Toast `.78 / 42ms`；SpringTranslate 默认 `.72 / 42ms`；SpringScale 默认 `.72 / 38ms`。
- 按压缩放：主按钮 .96，其它 .98。按压时长 26ms。
- 切页：标题 0ms 延迟 / 175ms / y 4px / 无淡入；工作区 28ms 延迟 / 185ms / y 5px / 无淡入。
- `StudioMotion.Reveal(element, delay, duration=220, y=6, cssEase=false, fadeIn=true)`：默认 220ms、y 6px。

| # | 原版动效 | 原版证据 | 现版状态 | 现版落点 / 缺口 |
|---|---|---|---|---|
| M1 | 首页九卡悬停循环动画（68 条通道 / 9 卡：素材整理 6、收卡台 8、照片拼版 8、分离 LUT 7、时间线 4、水印 5、格式转换 10、解析 7、老板键 7） | `HomePage.Motion.cs:180-900` 66 次 Loop* 调用；`HomePage.xaml` 九卡各自 SVG/Canvas | 有（`tiles.rs` 68 条 `MotionTrack`，`home/page.rs:150-170` 33ms 定时器，`view.rs` 悬停时传 elapsed） | 保留。真机复核 hover 触发是否正常 |
| M2 | 首页卡 hover：底/边框 180ms 过渡 + 悬浮阴影 + 箭头斜向 3.5,-3.5 透明度 .62→1（75/85ms） | `MainWindow.Visuals.cs:1340-1475`；`HomePage.xaml:120-127`（VisualTransition 180ms） | 缺箭头位移与透明度；底色瞬切 | `view.rs:205-330` 卡根 `arrow_element` + `hover_spring()` |
| M3 | 首页卡按压：`SpringScale` .98/主 .96，阴影压低 | `HomePage.xaml:128-135` + `StudioMotion` press motion | 仅 `apply_button_press` 统一下移 1px（GPUI 卡未走） | `home/view.rs` 卡未使用 `apply_button_press`；待定（GPUI 无缩放） |
| M4 | 顶栏坞展开/收起弹簧（每项宽度、标签透明度 0.765→0.979、标签 x -5→0、胶囊 ScaleX、悬停胶囊） | `TopNavDockMotion.cs:113-260`；`MainWindow.Visuals.cs:940-1000` | 全缺（瞬时 `when(is_expanded)`） | §1.1 `titlebar.rs` |
| M5 | 侧栏选中指示条/底块弹簧位移 | `MainWindow.Visuals.cs:224-243` | 缺（静态） | §1.2 `sidebar.rs` |
| M6 | 切页入场（标题 175ms/4px，工作区 28ms 延迟 185ms/5px） | `MainWindow.Visuals.cs:141-142` | 缺 | §1.3 `shell/mod.rs` |
| M7 | Toast 入场从 y=16 弹簧（.78/42ms）与退场 | `MainWindow.Visuals.cs:104-115` | 缺（静态） | §1.4 `toast.rs` |
| M8 | 按钮按压 + 松手弹簧（26ms / 58ms）、hover 过渡 | `StudioInteractionMotion.cs:19-22`；`MainWindow.Visuals.cs:1986` | 仅 1px 下移 + 底色（无 hover 过渡、无松手弹簧） | `motion.rs:46-80`；hover 过渡可通过 `.hover` 已有 bg；松手弹簧 GPUI 无 |
| M9 | 分段药丸弹簧（Selection .80/68ms） | `StudioSelectionGroup.cs:161-189` | 有（`segmented.rs:62-110`） | 保留；确认项宽不被压缩（§2.2） |
| M10 | 开关滑块弹簧（Toggle .66/17ms） | `StudioSelectionGroup`/`StudioToggleSwitch` | 有（`switch.rs:58-68`） | 保留 |
| M11 | 折叠箭头 180ms 旋转 0→90° | `StudioMotion.Rotate`（`MainWindow.Visuals.cs:1222-1227`） | 缺（图标瞬时切换） | `disclosure.rs:58-60`；GPUI 无 rotate，待定 |
| M12 | 列表/设置页错峰 Reveal（`SettingsPage.Studio.cs:331-342`：前 2 个条目 0ms，后续 `Math.Min(index,2)*40ms`，无淡入）；设置 UpdateCard 300ms Reveal | `SettingsPage.Studio.cs:309,331-342` | 缺 | `settings/view.rs` 内容列 `with_animation` 可按 index 延迟 |
| M13 | 各页完成/结果卡 Reveal：收卡台 CompletionPanel 350ms；时间线 DoneCard 350ms；解析?；水印? | `IngestPage.xaml.cs:1286`；`TimelinePage.Studio.cs:945`；`SettingsPage.Studio.cs:309` | 缺 | 对应页面 `view.rs` 结果卡出现处套 `with_animation` 350ms / 300ms |
| M14 | 分离 LUT 模式胶囊 hover 颜色 140ms 过渡 | `LutSplitPage.Studio.cs:129-133` | 缺 | `split_lut/view.rs` 模式卡 hover 配色（无过渡） |
| M15 | 收卡台实时传输曲线（进度/速率折线）+ 当前文件进度条动画；实时清单 350ms 进度显现 | `IngestPage.xaml:200-330`；`TimelinePage.Studio.cs:62-83`（进度插值） | 缺视图（现版只有进度条 ProgressLine） | §2.1 收卡台右栏；曲线视图列为本单可选项，**待定**（先补大计数与两栏） |
| M16 | 素材整理拖入高亮闪烁（Opacity To 180ms，`SorterPage.xaml.cs:995-1001`） | 同左 | 缺 | `sorter/view.rs` drop highlight `with_animation` 或 static；低优先 |
| M17 | 老板键桌面遮罩/模糊过渡（`BossKeyPage.Desktop.cs:103-125`：Blur/Opacity/Scale/Offset 动画） | 同左 | 缺 | 属窗口层，本单不做，记待验 |
| M18 | 命令面板 Reveal 160ms | `MainWindow.Visuals.cs:1117` | 缺 | `shell/palette.rs` 套 `with_animation` 160ms |
| M19 | 标题栏后台任务胶囊 Reveal 220ms/8px | `MainWindow.Visuals.cs:1137` | 缺 | `titlebar.rs` task capsule |
| M20 | 页面内九卡之外的动效总闸：`StudioMotion.Enabled` = `SafeMode.Has("no-motion") && StudioAccessibility.AnimationsEnabled`；GPUI 用 `cx.reduce_motion()`（`SPI_GETCLIENTAREAANIMATION`） | `appearance.rs:199-214` | 已接 | 所有新动效必须受 `reduce_motion` 约束（`Animation` 自动；`spring` 手动 `with_travel(false)`） |

原版全量动画引用 464 处，其中 UI 业务直接相关（非性能计数/非画布绘制）集中在上面 M1–M19；其余为 Win2D 画布绘制与性能探针，不属 UI 动效。

---

## 4. 子单拆分（每单只喂本页原文，不许自由发挥）

- DS-SHELL：§1 外壳动效（`shell/titlebar.rs`、`sidebar.rs`、`toast.rs`、`shell/mod.rs`、`palette.rs`、`mt-ui/src/motion.rs` 新增常量；`disclosure.rs` 如可行）。
- DS-INGEST：§2.1 收卡台两栏重构（只改 `pages/ingest/view.rs`，必要时 `page.rs` 暴露只读字段）。
- DS-SORTER：§2.2 素材整理两栏 + Select 替换分段 + 底部通栏按钮（`pages/sorter/view.rs`、`sorter/page.rs` 加 SelectState）。
- DS-TIMELINE：§2.3 时间线空态/标尺/两栏（`pages/timeline/board.rs`、`view.rs`）。
- DS-PAGES：§2.5–2.11 其余各页数值与结构对齐（`split_lut/view.rs`、`format_convert/view.rs`、`asset_parser/view.rs`、`boss_key/view.rs`、`settings/view.rs`、`mt-ui/src/layout.rs`、`watermark/view.rs`、`photo_layout/view.rs` 核对项）。
- DS-MOTION-PAGES：§3 M2/M12/M13/M14/M18/M19 页面级 Reveal 与 hover 动效。
- 总控（本人）：逐份验收 diff、`cargo xtask ci`、重打瘦身包、解压版冒烟 49/49、截图对照、收尾报告与提交。

每单验收口径：`cargo check -p mt-app --tests`（或 `cargo test -p mt-app --test <相关>`）通过 + `cargo clippy -p mt-app -D warnings`（若现仓可跑）+ diff 只落在指定文件 + 不改控件 `automation_id`（见 `desktop/crates/mt-app/tests/*.rs` 与 `scripts/gpui-preview-smoke.py`）。

## 5. 真机必验（不是本单能判的）
- 所有动效在真实桌面会话里的观感（帧率、弹簧手感、是否误触）。
- 截图对照只是代码层证据，视觉终判以主人真机为准。
