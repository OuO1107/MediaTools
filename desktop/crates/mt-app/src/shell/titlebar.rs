use crate::pages::{DOCK_ORDER, PageId};
use crate::shell::dock::{
    CenterNavLayout, TopNavDockItemSpec, TopNavDockLayout, compute_center_nav_layout,
};
use crate::task_hub::{TaskSnapshot, format_capsule};
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::base::spring;
use gpui_kit::{
    Animation, AnimationExt, App, CursorStyle, ElementId, FontWeight, InteractiveElement,
    IntoElement, ParentElement as _, Role, SharedString, StatefulInteractiveElement, Styled as _,
    TestSupportExt as _, Window, WindowControlArea, div, prelude::FluentBuilder as _, px,
};
use mt_ui::motion::selection_spring;
use mt_ui::{ActiveTokens as _, Icon, Scheme, font_size, height, radius};
use std::rc::Rc;
use std::time::Duration;

pub type VoidWindowHandler = Rc<dyn Fn(&mut Window, &mut App) + 'static>;
pub type PageSelectHandler = Rc<dyn Fn(PageId, &mut Window, &mut App) + 'static>;
pub type DockHoverHandler = Rc<dyn Fn(Option<usize>, &mut Window, &mut App) + 'static>;

pub struct TitleBarProps {
    pub active_page: PageId,
    pub hovered_dock: Option<usize>,
    pub sidebar_open: bool,
    pub scheme: Scheme,
    pub tasks: Vec<TaskSnapshot>,
    pub on_toggle_sidebar: VoidWindowHandler,
    pub on_select_page: PageSelectHandler,
    pub on_hover_dock: DockHoverHandler,
    pub on_open_palette: VoidWindowHandler,
    pub on_toggle_theme: VoidWindowHandler,
}

pub fn build_default_dock_layout() -> TopNavDockLayout {
    let specs: Vec<TopNavDockItemSpec> = DOCK_ORDER
        .iter()
        .map(|page| {
            let collapsed = if *page == PageId::BossKey { 50.0 } else { 40.0 };
            let chars = page.title().chars().count() as f64;
            TopNavDockItemSpec::new(collapsed, chars * 13.0)
        })
        .collect();
    TopNavDockLayout::new(specs)
}

/// 渲染顶栏（高 56，左右 16；拖拽区垫在下方，交互胶囊全部 `.occlude()` 防止误拖窗口）。
fn dock_label_slot_width(page: PageId) -> f32 {
    let chars = page.title().chars().count() as f32;
    chars * 13.0 + 14.0
}

pub fn render_titlebar(
    props: TitleBarProps,
    window: &mut Window,
    cx: &mut App,
) -> impl IntoElement + use<> {
    let tokens = *cx.tokens();
    let bar_width = (f32::from(window.viewport_size().width) - 32.0).max(0.0) as f64;
    let dock_layout = build_default_dock_layout();
    let task_capsule = format_capsule(&props.tasks, props.active_page);
    let right_width = if task_capsule.is_some() { 380.0 } else { 264.0 };
    let nav_layout: CenterNavLayout = compute_center_nav_layout(
        bar_width,
        148.0,
        dock_layout.max_capsule_width,
        right_width,
        props.sidebar_open,
    );

    let on_toggle_sidebar = props.on_toggle_sidebar.clone();
    let brand_capsule = div()
        .id("BrandCapsule")
        .occlude()
        .h(px(height::TOPBAR_CAPSULE))
        .pl(px(6.0))
        .pr(px(16.0))
        .rounded(px(radius::CAPSULE))
        .bg(tokens.topbar.capsule)
        .border_1()
        .border_color(tokens.border.normal)
        .flex()
        .flex_row()
        .items_center()
        .gap(px(8.0))
        .child(
            div()
                .id("SidebarToggleButton")
                .test_support()
                .role(Role::Button)
                .accessibility_id("SidebarToggleButton")
                .aria_label("切换侧边栏")
                .size(px(30.0))
                .rounded(px(radius::FULL))
                .flex()
                .items_center()
                .justify_center()
                .cursor(CursorStyle::PointingHand)
                .hover(move |s| s.bg(tokens.topbar.item_hover))
                .active(move |s| s.bg(tokens.topbar.item_pressed))
                .on_click(move |_, window, cx| on_toggle_sidebar(window, cx))
                .child(
                    Icon::SidebarToggle
                        .element(16.0)
                        .text_color(tokens.text.secondary),
                ),
        )
        .child(
            div()
                .text_size(px(font_size::BRAND))
                .font_weight(FontWeight::SEMIBOLD)
                .text_color(tokens.text.primary)
                .child("MediaTools"),
        );

    let dock_el = if nav_layout.show_top_nav {
        let active_dock_ix = DOCK_ORDER.iter().position(|&p| p == props.active_page);
        let target = dock_layout.compute_target(active_dock_ix, props.hovered_dock);
        let expanded_ix = target.expanded_index;
        let on_hover_leave = props.on_hover_dock.clone();
        let reduce_motion = cx.reduce_motion();
        let policy = if reduce_motion {
            selection_spring().with_travel(false)
        } else {
            selection_spring()
        };

        let capsule_id = ElementId::Name("CenterNavCapsuleBg".into());
        let capsule_left = spring(
            (capsule_id.clone(), "dock-capsule-left"),
            target.capsule_left as f32,
            policy,
            window,
            cx,
        );
        let capsule_width = spring(
            (capsule_id, "dock-capsule"),
            target.capsule_width as f32,
            policy,
            window,
            cx,
        );
        let active_pill_id = ElementId::Name("DockActivePill".into());
        let active_pill_x = spring(
            (active_pill_id.clone(), "x"),
            4.0 + target.active_pill_x as f32,
            policy,
            window,
            cx,
        );
        let active_pill_width = spring(
            (active_pill_id, "w"),
            target.active_pill_width as f32,
            policy,
            window,
            cx,
        );

        // 先推进每项宽度与标签弹簧，再据“当前动画宽度”算出悬停胶囊位置，
        // 保证快速点按/扫过间隙时悬停胶囊与项始终同帧对齐（G1）。
        let item_widths: Vec<f32> = DOCK_ORDER
            .iter()
            .enumerate()
            .map(|(ix, &page)| {
                let id: SharedString = format!("Dock-{}", page.automation_id()).into();
                let target_width = target.item_widths.get(ix).copied().unwrap_or(0.0) as f32;
                spring(
                    (ElementId::Name(id), "dock-w"),
                    target_width,
                    policy,
                    window,
                    cx,
                )
            })
            .collect();
        let item_label_ts: Vec<f32> = DOCK_ORDER
            .iter()
            .enumerate()
            .map(|(ix, &page)| {
                let id: SharedString = format!("Dock-{}", page.automation_id()).into();
                spring(
                    (ElementId::Name(id), "dock-lbl"),
                    if expanded_ix == Some(ix) { 1.0 } else { 0.0 },
                    policy,
                    window,
                    cx,
                )
            })
            .collect();
        let max_inner = dock_layout.max_inner_width as f32;
        let item_gap = 2.0f32;
        let animated_total: f32 = item_widths.iter().sum::<f32>()
            + item_gap * (item_widths.len().saturating_sub(1) as f32);
        let animated_start = 4.0 + ((max_inner - animated_total) / 2.0).max(0.0);
        let hover_geom = target.show_hover_pill.then(|| {
            let hover_ix = target.hovered_index.unwrap_or(0).min(item_widths.len() - 1);
            let before: f32 =
                item_widths.iter().take(hover_ix).sum::<f32>() + item_gap * hover_ix as f32;
            (
                animated_start + before,
                item_widths.get(hover_ix).copied().unwrap_or(0.0),
            )
        });

        let mut row = div()
            .id("CenterNavCapsule")
            .occlude()
            .relative()
            .w(px(dock_layout.max_capsule_width as f32))
            .h(px(height::TOPBAR_CAPSULE))
            .px(px(4.0))
            .flex()
            .flex_row()
            .items_center()
            .justify_center()
            .gap(px(2.0))
            .on_hover(move |&hovered, window, cx| {
                if !hovered {
                    on_hover_leave(None, window, cx);
                }
            })
            .child(
                div()
                    .absolute()
                    .top(px(0.0))
                    .left(px(capsule_left))
                    .w(px(capsule_width))
                    .h(px(height::TOPBAR_CAPSULE))
                    .rounded(px(radius::CAPSULE))
                    .bg(tokens.topbar.capsule)
                    .border_1()
                    .border_color(tokens.border.normal),
            )
            .child(
                div()
                    .absolute()
                    .top(px(4.0))
                    .left(px(active_pill_x))
                    .w(px(active_pill_width))
                    .h(px(32.0))
                    .rounded(px(radius::DOCK_ITEM))
                    .bg(tokens.topbar.active_pill)
                    .border_1()
                    .border_color(tokens.topbar.active_pill_border),
            );

        if let Some((hover_left, hover_width)) = hover_geom {
            row = row.child(
                div()
                    .absolute()
                    .top(px(4.0))
                    .left(px(hover_left))
                    .w(px(hover_width))
                    .h(px(32.0))
                    .rounded(px(radius::DOCK_ITEM))
                    .bg(tokens.topbar.item_hover),
            );
        }

        for (ix, &page) in DOCK_ORDER.iter().enumerate() {
            let is_active = active_dock_ix == Some(ix);
            let on_select = props.on_select_page.clone();
            let on_hover = props.on_hover_dock.clone();
            let id: SharedString = format!("Dock-{}", page.automation_id()).into();
            let width = item_widths.get(ix).copied().unwrap_or(0.0);
            let label_t = item_label_ts.get(ix).copied().unwrap_or(0.0);
            let label_opacity = ((label_t - 0.765) / (0.979 - 0.765)).clamp(0.0, 1.0);
            let label_left = -5.0 * (1.0 - label_t);
            let label_slot = dock_label_slot_width(page);

            let fg = if is_active {
                tokens.accent.text
            } else {
                tokens.text.tertiary
            };

            let item = div()
                .id(ElementId::Name(id.clone()))
                .test_support()
                .role(Role::Button)
                .accessibility_id(id)
                .aria_label(page.title())
                .w(px(width))
                .h(px(32.0))
                .flex_shrink_0()
                .overflow_hidden()
                // 与原版 MainWindow.xaml 模板一致：左侧 12（老板键 11.5），右侧留 4px 余量，
                // 展开宽 = collapsed + 6 + label_width（ExpandedExtraPadding=0），两边对称。
                .pl(px(if page == PageId::BossKey { 11.5 } else { 12.0 }))
                .rounded(px(radius::DOCK_ITEM))
                .flex()
                .flex_row()
                .items_center()
                .justify_start()
                .cursor(CursorStyle::PointingHand)
                .when(!is_active, |d| {
                    d.hover(move |s| s.text_color(tokens.text.primary))
                })
                .on_hover(move |&hovered, window, cx| {
                    if hovered {
                        on_hover(Some(ix), window, cx);
                    }
                })
                .on_click(move |_, window, cx| on_select(page, window, cx))
                .child(
                    div()
                        .flex_shrink_0()
                        .child(page.icon().element(16.0).text_color(fg)),
                )
                .when(page == PageId::BossKey, |d| {
                    d.child(
                        div()
                            .ml(px(5.0))
                            .flex_shrink_0()
                            .size(px(6.0))
                            .rounded(px(radius::FULL))
                            .bg(tokens.text.tertiary),
                    )
                })
                .child(
                    div().w(px(label_slot)).flex_shrink_0().pl(px(6.0)).child(
                        div()
                            .relative()
                            .left(px(label_left))
                            .opacity(label_opacity)
                            .text_size(px(font_size::COMPACT))
                            .line_height(px(32.0))
                            .font_weight(FontWeight::MEDIUM)
                            .text_color(if is_active {
                                tokens.accent.text
                            } else {
                                tokens.text.primary
                            })
                            .child(page.title()),
                    ),
                );
            row = row.child(item);
        }
        Some(row)
    } else {
        None
    };

    let make_circle_btn = |id: &'static str,
                           icon: Icon,
                           label: &'static str,
                           active: bool,
                           handler: VoidWindowHandler| {
        div()
            .id(id)
            .test_support()
            .occlude()
            .role(Role::Button)
            .accessibility_id(id)
            .aria_label(label)
            .size(px(height::TOPBAR_CAPSULE))
            .rounded(px(radius::CAPSULE))
            .bg(if active {
                tokens.topbar.active_pill
            } else {
                tokens.topbar.capsule
            })
            .border_1()
            .border_color(if active {
                tokens.accent.border
            } else {
                tokens.border.normal
            })
            .flex()
            .items_center()
            .justify_center()
            .cursor(CursorStyle::PointingHand)
            .hover(move |s| s.bg(tokens.topbar.capsule_hover))
            .active(move |s| s.bg(tokens.topbar.capsule_pressed))
            .on_click(move |_, window, cx| handler(window, cx))
            .child(icon.element(16.0).text_color(if active {
                tokens.accent.text
            } else {
                tokens.text.secondary
            }))
    };

    let on_settings = {
        let sel = props.on_select_page.clone();
        Rc::new(move |window: &mut Window, cx: &mut App| sel(PageId::Settings, window, cx))
    };

    let theme_icon = match props.scheme {
        Scheme::Dark => Icon::Sun,
        Scheme::Light | Scheme::HighContrast => Icon::Moon,
    };

    // 窗口三键一体化胶囊（走 WindowControlArea，由 Windows 系统处理最小化/最大化布局菜单/关闭）
    let is_maximized = window.is_maximized();
    let window_controls = div()
        .id("WindowControlsCapsule")
        .occlude()
        .h(px(height::TOPBAR_CAPSULE))
        .px(px(4.0))
        .rounded(px(radius::CAPSULE))
        .bg(tokens.topbar.capsule)
        .border_1()
        .border_color(tokens.border.normal)
        .flex()
        .flex_row()
        .items_center()
        .gap(px(2.0))
        .child(
            div()
                .id("WindowMinButton")
                .window_control_area(WindowControlArea::Min)
                .role(Role::Button)
                .accessibility_id("WindowMinButton")
                .aria_label("最小化")
                .size(px(32.0))
                .rounded(px(radius::FULL))
                .flex()
                .items_center()
                .justify_center()
                .cursor(CursorStyle::PointingHand)
                .hover(move |s| s.bg(tokens.topbar.item_hover))
                .active(move |s| s.bg(tokens.topbar.item_pressed))
                .child(
                    Icon::WindowMinimize
                        .element(12.0)
                        .text_color(tokens.text.secondary),
                ),
        )
        .child(
            div()
                .id("WindowMaxButton")
                .window_control_area(WindowControlArea::Max)
                .role(Role::Button)
                .accessibility_id("WindowMaxButton")
                .aria_label(if is_maximized { "还原" } else { "最大化" })
                .size(px(32.0))
                .rounded(px(radius::FULL))
                .flex()
                .items_center()
                .justify_center()
                .cursor(CursorStyle::PointingHand)
                .hover(move |s| s.bg(tokens.topbar.item_hover))
                .active(move |s| s.bg(tokens.topbar.item_pressed))
                .child(
                    if is_maximized {
                        Icon::WindowRestore
                    } else {
                        Icon::WindowMaximize
                    }
                    .element(12.0)
                    .text_color(tokens.text.secondary),
                ),
        )
        .child(
            div()
                .id("WindowCloseButton")
                .window_control_area(WindowControlArea::Close)
                .role(Role::Button)
                .accessibility_id("WindowCloseButton")
                .aria_label("关闭")
                .size(px(32.0))
                .rounded(px(radius::FULL))
                .flex()
                .items_center()
                .justify_center()
                .cursor(CursorStyle::PointingHand)
                .text_color(tokens.text.secondary)
                .hover(move |s| {
                    s.bg(tokens.action.caption_close)
                        .text_color(tokens.action.on_caption_close)
                })
                .active(move |s| {
                    s.bg(tokens.action.caption_close_pressed)
                        .text_color(tokens.action.on_caption_close)
                })
                .child(Icon::WindowClose.element(12.0)),
        );

    let mut right_group = div().flex().flex_row().items_center().gap(px(8.0));
    if let Some((target_page, label)) = task_capsule {
        let on_jump = props.on_select_page.clone();
        let capsule = div()
            .id("BackgroundTaskCapsule")
            .test_support()
            .occlude()
            .role(Role::Button)
            .accessibility_id("BackgroundTaskCapsule")
            .aria_label(label.clone())
            .relative()
            .h(px(34.0))
            .px(px(12.0))
            .rounded(px(17.0))
            .bg(tokens.topbar.capsule)
            .border_1()
            .border_color(tokens.accent.border)
            .flex()
            .flex_row()
            .items_center()
            .gap(px(6.0))
            .cursor(CursorStyle::PointingHand)
            .hover(move |s| s.bg(tokens.topbar.capsule_hover))
            .on_click(move |_, window, cx| on_jump(target_page, window, cx))
            .child(
                div()
                    .size(px(6.0))
                    .rounded(px(radius::FULL))
                    .bg(tokens.accent.base),
            )
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.primary)
                    .child(label),
            );
        right_group = right_group.child(
            capsule.with_animation(
                ElementId::Name("BackgroundTaskCapsuleReveal".into()),
                Animation::new(Duration::from_millis(220))
                    .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                |el, t| el.top(px((1.0 - t) * 8.0)),
            ),
        );
    }

    right_group = right_group
        .child(make_circle_btn(
            "TopBarSearchButton",
            Icon::Search,
            "搜索与命令面板",
            false,
            props.on_open_palette,
        ))
        .child(make_circle_btn(
            "TopBarThemeButton",
            theme_icon,
            "切换深浅色",
            false,
            props.on_toggle_theme,
        ))
        .child(make_circle_btn(
            "TopBarSettingsButton",
            Icon::Settings,
            "设置",
            props.active_page == PageId::Settings,
            on_settings,
        ))
        .child(window_controls);

    // 底层拖拽区覆盖整条顶栏，上层居中坞次之，左右交互胶囊在最上层且全部 `.occlude()` 屏蔽拖拽穿透。
    let center_full = nav_layout.center_full_window;
    let (center_overlay_dock, inline_dock) = match dock_el {
        Some(dock) if center_full => (Some(dock), None),
        Some(dock) => (None, Some(dock)),
        None => (None, None),
    };

    div()
        .id("TitleBarSurface")
        .absolute()
        .top_0()
        .left_0()
        .right_0()
        .h(px(height::TOPBAR))
        .px(px(16.0))
        .flex()
        .flex_row()
        .items_center()
        .justify_between()
        .child(
            div()
                .id("TitleBarDragBackdrop")
                .window_control_area(WindowControlArea::Drag)
                .absolute()
                .inset_0(),
        )
        .when_some(center_overlay_dock, |d, dock| {
            d.child(
                div()
                    .absolute()
                    .inset_0()
                    .flex()
                    .items_center()
                    .justify_center()
                    .child(dock),
            )
        })
        .child(brand_capsule)
        .when_some(inline_dock, |d, dock| d.child(dock))
        .child(right_group)
}
