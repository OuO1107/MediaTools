use crate::pages::{PageId, SIDEBAR_GROUPS};
use gpui_kit::base::spring;
use gpui_kit::{
    App, CursorStyle, ElementId, FontWeight, InteractiveElement, IntoElement, ParentElement as _,
    Role, SharedString, StatefulInteractiveElement, Styled as _, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use mt_ui::motion::selection_spring;
use mt_ui::{ActiveTokens as _, font_size, layout, radius};
use std::rc::Rc;

pub type NavigateCallback = Rc<dyn Fn(PageId, &mut gpui_kit::Window, &mut App) + 'static>;
pub type DismissCallback = Rc<dyn Fn(&mut gpui_kit::Window, &mut App) + 'static>;

const SIDEBAR_ROW_HEIGHT: f32 = 36.0;
const SIDEBAR_GAP: f32 = 2.0;
const SIDEBAR_HEADER_HEIGHT: f32 = 34.0;

/// 计算侧栏行在内容容器（排除面板 padding）内的目标顶部坐标。
fn sidebar_row_y(page: PageId, viewport_h: f32) -> f32 {
    let mut y = 0.0f32;
    for group in SIDEBAR_GROUPS {
        y += SIDEBAR_HEADER_HEIGHT + SIDEBAR_GAP;
        for &p in group.pages {
            if p == page {
                return y;
            }
            y += SIDEBAR_ROW_HEIGHT + SIDEBAR_GAP;
        }
    }
    (viewport_h - 64.0 - 14.0 - SIDEBAR_ROW_HEIGHT).max(0.0)
}

/// 渲染左侧边栏（宽 212，内边距 12,64,12,14；分组 工作台/素材管线/辅助工具，设置钉底）。
pub fn render_sidebar(
    active: PageId,
    overlay_mode: bool,
    on_select: NavigateCallback,
    on_dismiss_overlay: Option<DismissCallback>,
    window: &mut Window,
    cx: &mut App,
) -> impl IntoElement + use<> {
    let tokens = *cx.tokens();
    let viewport_h = f32::from(window.viewport_size().height);
    let reduce_motion = cx.reduce_motion();
    let policy = if reduce_motion {
        selection_spring().with_travel(false)
    } else {
        selection_spring()
    };
    let active_top = sidebar_row_y(active, viewport_h);
    let mut active_y: Option<f32> = None;

    let mut make_row = |page: PageId, cb: NavigateCallback, window: &mut Window, cx: &mut App| {
        let is_active = page == active;
        let id: SharedString = format!("Sidebar-{}", page.automation_id()).into();
        let y = spring(
            (ElementId::Name(id.clone()), "sb-y"),
            active_top,
            policy,
            window,
            cx,
        );
        if is_active {
            active_y = Some(y);
        }
        let fg = if is_active {
            tokens.text.primary
        } else {
            tokens.text.secondary
        };
        let icon_color = if is_active {
            tokens.accent.text
        } else {
            tokens.text.secondary
        };

        div()
            .id(ElementId::Name(id.clone()))
            .test_support()
            .role(Role::Button)
            .accessibility_id(id)
            .aria_label(page.title())
            .relative()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(10.0))
            .w_full()
            .h(px(SIDEBAR_ROW_HEIGHT))
            .px(px(11.0))
            .rounded(px(radius::CONTROL))
            .cursor(CursorStyle::PointingHand)
            .when(!is_active, |d| {
                d.hover(move |s| s.bg(tokens.surface.hover).text_color(tokens.text.primary))
            })
            .on_click(move |_, window, cx| cb(page, window, cx))
            .child(page.icon().element(16.0).text_color(icon_color))
            .child(
                div()
                    .text_size(px(font_size::BUTTON))
                    .font_weight(if is_active {
                        FontWeight::SEMIBOLD
                    } else {
                        FontWeight::MEDIUM
                    })
                    .text_color(fg)
                    .child(page.title()),
            )
    };

    let mut groups_col = div()
        .flex()
        .flex_col()
        .flex_1()
        .min_h_0()
        .gap(px(SIDEBAR_GAP));
    for group in SIDEBAR_GROUPS {
        groups_col = groups_col.child(
            div()
                .h(px(SIDEBAR_HEADER_HEIGHT))
                .flex()
                .items_center()
                .pl(px(12.0))
                .pr(px(12.0))
                .text_size(px(font_size::CAPTION))
                .font_weight(FontWeight::SEMIBOLD)
                .text_color(tokens.text.tertiary)
                .child(group.title),
        );
        for &page in group.pages {
            groups_col = groups_col.child(make_row(page, on_select.clone(), window, cx));
        }
    }

    let settings = div()
        .pt(px(8.0))
        .border_t_1()
        .border_color(tokens.border.subtle)
        .child(make_row(PageId::Settings, on_select, window, cx));
    drop(make_row);

    let active_y = active_y.unwrap_or(active_top);
    let content = div()
        .relative()
        .flex()
        .flex_col()
        .justify_between()
        .flex_1()
        .min_h_0()
        .w_full()
        .child(
            div()
                .absolute()
                .top(px(active_y))
                .left_0()
                .w_full()
                .h(px(SIDEBAR_ROW_HEIGHT))
                .rounded(px(radius::CONTROL))
                .bg(tokens.surface.card)
                .border_1()
                .border_color(tokens.border.normal),
        )
        .child(
            div()
                .absolute()
                .left_0()
                .top(px(active_y + 9.0))
                .w(px(3.0))
                .h(px(18.0))
                .rounded(px(1.5))
                .bg(tokens.accent.base),
        )
        .child(groups_col)
        .child(settings);

    let panel = div()
        .id("MtSidebarPanel")
        .occlude()
        .w(px(layout::SIDEBAR_WIDTH))
        .h_full()
        .flex()
        .flex_col()
        .pl(px(12.0))
        .pt(px(64.0))
        .pr(px(12.0))
        .pb(px(14.0))
        .bg(tokens.surface.window)
        .border_r_1()
        .border_color(tokens.border.subtle)
        .child(content);

    if overlay_mode {
        let mut scrim = div()
            .id("MtSidebarOverlayBackdrop")
            .absolute()
            .inset_0()
            .bg(tokens.surface.overlay)
            .flex()
            .flex_row();
        if let Some(dismiss) = on_dismiss_overlay {
            scrim = scrim.on_click(move |_, window, cx| dismiss(window, cx));
        }
        scrim.child(panel.on_click(|_, _, cx| cx.stop_propagation()))
    } else {
        panel
    }
}
