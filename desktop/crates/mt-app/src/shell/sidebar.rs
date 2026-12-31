use crate::pages::{PageId, SIDEBAR_GROUPS};
use gpui_kit::{
    App, CursorStyle, ElementId, FontWeight, InteractiveElement, IntoElement, ParentElement as _,
    Role, SharedString, StatefulInteractiveElement, Styled as _, TestSupportExt as _, div,
    prelude::FluentBuilder as _, px,
};
use mt_ui::{ActiveTokens as _, font_size, layout, radius};
use std::rc::Rc;

pub type NavigateCallback = Rc<dyn Fn(PageId, &mut gpui_kit::Window, &mut App) + 'static>;
pub type DismissCallback = Rc<dyn Fn(&mut gpui_kit::Window, &mut App) + 'static>;

/// 渲染左侧边栏（宽 212，内边距 12,64,12,14；分组 工作台/素材管线/辅助工具，设置钉底）。
pub fn render_sidebar(
    active: PageId,
    overlay_mode: bool,
    on_select: NavigateCallback,
    on_dismiss_overlay: Option<DismissCallback>,
    cx: &App,
) -> impl IntoElement {
    let tokens = *cx.tokens();

    let make_row = |page: PageId, cb: NavigateCallback| {
        let is_active = page == active;
        let id: SharedString = format!("Sidebar-{}", page.automation_id()).into();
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
            .h(px(36.0))
            .px(px(11.0))
            .rounded(px(radius::CONTROL))
            .cursor(CursorStyle::PointingHand)
            .when(is_active, |d| {
                d.bg(tokens.surface.card)
                    .border_1()
                    .border_color(tokens.border.normal)
            })
            .when(!is_active, |d| {
                d.hover(move |s| s.bg(tokens.surface.hover).text_color(tokens.text.primary))
            })
            .on_click(move |_, window, cx| cb(page, window, cx))
            .when(is_active, |d| {
                d.child(
                    div()
                        .absolute()
                        .left(px(0.0))
                        .top(px(9.0))
                        .w(px(3.0))
                        .h(px(18.0))
                        .rounded(px(1.5))
                        .bg(tokens.accent.base),
                )
            })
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

    let mut groups_col = div().flex().flex_col().flex_1().min_h_0().gap(px(2.0));
    for group in SIDEBAR_GROUPS {
        groups_col = groups_col.child(
            div()
                .pl(px(12.0))
                .pt(px(12.0))
                .pr(px(12.0))
                .pb(px(4.0))
                .text_size(px(font_size::CAPTION))
                .font_weight(FontWeight::SEMIBOLD)
                .text_color(tokens.text.tertiary)
                .child(group.title),
        );
        for &page in group.pages {
            groups_col = groups_col.child(make_row(page, on_select.clone()));
        }
    }

    let panel = div()
        .id("MtSidebarPanel")
        .occlude()
        .w(px(layout::SIDEBAR_WIDTH))
        .h_full()
        .flex()
        .flex_col()
        .justify_between()
        .pl(px(12.0))
        .pt(px(64.0))
        .pr(px(12.0))
        .pb(px(14.0))
        .bg(tokens.surface.window)
        .border_r_1()
        .border_color(tokens.border.subtle)
        .child(groups_col)
        .child(
            div()
                .pt(px(8.0))
                .border_t_1()
                .border_color(tokens.border.subtle)
                .child(make_row(PageId::Settings, on_select)),
        );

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
