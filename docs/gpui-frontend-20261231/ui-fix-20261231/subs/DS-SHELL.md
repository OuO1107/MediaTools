# 子单 DS-SHELL：外壳动效（顶栏坞/侧栏/切页/Toast/命令面板）

工作区：`F:\muse\orca-workspaces\MediaTools-debug\gpui-frontend`，分支 `OuO1107/gpui-frontend-20261231`。
只允许修改：`desktop/crates/mt-app/src/shell/titlebar.rs`、`sidebar.rs`、`toast.rs`、`mod.rs`、`palette.rs`、`dock.rs`（只读参考）、`desktop/crates/mt-ui/src/motion.rs`。
禁止：改页面文件、改控件 automation_id / accessibility_id（`Dock-*`、`Sidebar-*` 等）、改后端契约、push、提交。
验收：`cargo check -p mt-app --tests`；`cargo test -p mt-app --test shell`、`cargo test -p mt-ui` 通过。

## 施工图原文（外壳）

### 1.1 顶栏图标坞
- 原版：`TopNavDockMotion.cs` 纯目标态（`TopNavDockLayout.ComputeTarget`）；弹簧 `Selection(.80, 68ms)`；展开项标签透明度在 0.765→0.979 区间显现（`MainWindow.Visuals.cs:987-995`），收起项标签 x=-5；悬停预览胶囊与选中胶囊独立。
- 现版：`titlebar.rs:100-200` 用 `when(is_expanded, ...)` 瞬时显隐文字，宽度随内容跳变，无弹簧、无位移、无透明度过渡。`dock.rs` 的 `TopNavDockLayout::compute_target` 已写好但未用。
- 施工（`titlebar.rs`，复用 `dock.rs`）：
  1. 每个坞项用 `gpui_kit::base::spring((ElementId::Name(id.clone()), "dock-w"), target_width_f32, selection_spring(), window, cx)` 取动画宽度（`selection_spring()` 来自 `mt_ui::motion`）。target 取 `dock::TopNavDockLayout::compute_target(active, hovered)` 的 `item_widths[ix]`（项宽 40、BossKey 50；展开 delta 已在 dock.rs 按 `LabelSlotWidth` 算好）。
  2. 标签容器 `w(px(label_slot))` 固定，标签 `opacity(spring 0→1)` 和 `left(px(-5→0))` 由同一弹簧驱动（第二个通道 `"dock-lbl"` 目标 0/1，按 0.765→0.979 映射到 opacity）。
  3. 胶囊背景宽度 = `capsule_width`，位置 = `capsule_left`，用弹簧 `"dock-capsule"` 驱动。
  4. `cx.reduce_motion()` 为真时弹簧 `with_travel(false)` 直接落目标（照 `segmented.rs:62-68`）。
  5. 悬停胶囊：`show_hover_pill` 时在 `(hover_pill_x, hover_pill_width)` 画 `tokens.topbar.item_hover` 圆角 16 的底层块，放在项目前 `absolute()`。

### 1.2 侧栏选中指示条
- 原版：`MainWindow.Visuals.cs:224-243` `MoveNavIndicator` 用 Selection 弹簧移动 3×18 指示条与 36 高选中底块。
- 现版：`sidebar.rs:56-66` 静态 `border_1` + 静态 3×18 竖条。
- 施工：`sidebar.rs` 给每行挂 `spring((id,"sb-y"), row_top_f32, selection_spring(), window, cx)`；侧栏容器 `relative()` 下画绝对定位指示条 `top(px(y)) left(px(0)) w(px(3)) h(px(18)) rounded(px(1.5)) bg(tokens.accent.base)`；活动行底块同样用弹簧 `top` 的绝对块（`w_full h(px(36)) rounded(px(radius::CONTROL)) bg(tokens.surface.card) border_1`）。行高 36 已在 `sidebar.rs:46`。

### 1.3 切页入场
- 原版：`MainWindow.Visuals.cs:141-142` 标题 `Reveal(title, 0, 175, 4, fadeIn:false)`、工作区 `Reveal(area, 28, 185, 5, fadeIn:false)`：175ms 内从 +4px 移到 0；28ms 后 185ms 从 +5px 移到 0；不淡入。
- 现版：`shell/mod.rs:212-255` `navigate()` 直接换页。
- 施工：`AppShell` 增加 `nav_epoch: u64`（每次 `active_page` 变更 +1）。页面容器外包 `with_animation((ElementId::Name("PageEnter".into()), nav_epoch), Animation::new(Duration::from_millis(185)).with_easing(cubic-bezier(0.16,1,0.3,1) 近似), |el, t| el.top(px((1.0 - t) * 5.0)))`（`gpui_kit::Animation` + `AnimationExt`；`reduce_motion` 由 `with_animation` 自动静态）。页头可共用同层；若标题/内容分离实现成本高，先做一层 185ms/5px。

### 1.4 Toast 入场
- 原版：`MainWindow.Visuals.cs:104-115` 进入：y 从 16 弹簧到 0，`damping .78, period 42ms`。
- 现版：`toast.rs:79-125` 静态。
- 施工：`toast.rs` 用 `spring((id,"toast-y"), 0.0, toast_in_spring(), window, cx)` 并 `bottom(px(24.0 + y))`；`toast_in_spring()` 已在 `motion.rs:36-40`。首次出现时给一个从 16 到 0 的目标弹簧（用 `use_keyed_state` 记当前 toast 序号触发重播）。

### 1.5 命令面板 Reveal
- 原版 `MainWindow.Visuals.cs:1117` `Reveal(CommandOverlay, 0, 160)`。
- 施工：`palette.rs` 命令面板/快捷键浮层套 `with_animation(160ms)` `top(px((1-t)*6))`。

### 1.6 标题栏任务胶囊 Reveal
- 原版 `MainWindow.Visuals.cs:1137` 220ms/8px。
- 施工：`titlebar.rs:340-380` task capsule 出现时套 `with_animation(220ms)` y 8px（keyed 于显示状态首次出现）。

补充：所有动效必须走 `cx.reduce_motion()`（`Animation` 自动；`spring` 手动 `with_travel(false)`）；不改按钮/输入框行为；不动 `Dock-*` 的 id 与 `aria_label`。完成后一句话回报改了哪些文件与 `cargo check`/测试结果。
