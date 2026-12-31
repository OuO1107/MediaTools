use crate::pages::{NAV_ORDER, PageId, SHORTCUT_ORDER};
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, App, CursorStyle, ElementId, Entity, FontWeight, InteractiveElement,
    IntoElement, ParentElement as _, Role, SharedString, StatefulInteractiveElement, Styled as _,
    Window, div, px,
};
use mt_ui::{
    ActiveTokens as _, Icon, InputState, ScrollableElement as _, TextField, font_size, radius,
};
use std::rc::Rc;
use std::time::Duration;

pub type DismissFn = Rc<dyn Fn(&mut Window, &mut App) + 'static>;
pub type JumpFn = Rc<dyn Fn(PageId, &mut Window, &mut App) + 'static>;
pub type ToggleThemeFn = Rc<dyn Fn(&mut Window, &mut App) + 'static>;

/// `Ctrl+K` 命令面板（最宽 540，圆角 12，距顶 max(72, 窗口高×0.11 夹在 28~110)）。
pub fn render_command_palette(
    query_input: &Entity<InputState>,
    on_jump: JumpFn,
    on_toggle_theme: ToggleThemeFn,
    on_dismiss: DismissFn,
    window: &Window,
    cx: &App,
) -> impl IntoElement + use<> {
    let tokens = *cx.tokens();
    let win_h = f32::from(window.viewport_size().height);
    let top_offset = 72.0f32.max((win_h * 0.11).clamp(28.0, 110.0));
    let query = query_input.read(cx).value().trim().to_ascii_lowercase();

    let mut list = div()
        .id("MtCommandPaletteList")
        .flex()
        .flex_col()
        .p(px(6.0))
        .max_h(px(440.0))
        .overflow_y_scrollbar()
        .gap(px(2.0));

    let mut matched = 0usize;
    for page in NAV_ORDER {
        let matches = query.is_empty()
            || page.title().to_ascii_lowercase().contains(&query)
            || page.key().contains(&query)
            || page.shortcut_label().to_ascii_lowercase().contains(&query);
        if !matches {
            continue;
        }
        matched += 1;
        let jump = on_jump.clone();
        let row_id: SharedString = format!("Palette-{}", page.key()).into();
        list = list.child(
            div()
                .id(ElementId::Name(row_id.clone()))
                .role(Role::Button)
                .accessibility_id(row_id)
                .flex()
                .flex_row()
                .items_center()
                .justify_between()
                .px(px(10.0))
                .py(px(8.0))
                .rounded(px(radius::TAG))
                .cursor(CursorStyle::PointingHand)
                .hover(move |s| s.bg(tokens.surface.hover))
                .on_click(move |_, window, cx| jump(page, window, cx))
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(10.0))
                        .child(page.icon().element(15.0).text_color(tokens.text.secondary))
                        .child(
                            div()
                                .text_size(px(font_size::BUTTON))
                                .text_color(tokens.text.primary)
                                .child(page.title()),
                        ),
                )
                .child(
                    div()
                        .text_size(px(font_size::META_SMALL))
                        .text_color(tokens.text.tertiary)
                        .child(page.shortcut_label()),
                ),
        );
    }

    if query.is_empty() || "切换深浅色主题 theme".contains(&query) {
        matched += 1;
        list = list.child(
            div()
                .id("Palette-ToggleTheme")
                .role(Role::Button)
                .accessibility_id("Palette-ToggleTheme")
                .flex()
                .flex_row()
                .items_center()
                .justify_between()
                .px(px(10.0))
                .py(px(8.0))
                .rounded(px(radius::TAG))
                .cursor(CursorStyle::PointingHand)
                .hover(move |s| s.bg(tokens.surface.hover))
                .on_click(move |_, window, cx| on_toggle_theme(window, cx))
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(10.0))
                        .child(
                            Icon::ThemeToggle
                                .element(15.0)
                                .text_color(tokens.text.secondary),
                        )
                        .child(
                            div()
                                .text_size(px(font_size::BUTTON))
                                .text_color(tokens.text.primary)
                                .child("切换深浅色主题"),
                        ),
                )
                .child(
                    div()
                        .text_size(px(font_size::META_SMALL))
                        .text_color(tokens.text.tertiary)
                        .child("外观"),
                ),
        );
    }

    if matched == 0 {
        list = list.child(
            div()
                .py(px(20.0))
                .flex()
                .justify_center()
                .text_size(px(font_size::CAPTION))
                .text_color(tokens.text.tertiary)
                .child("未找到匹配的页面或命令"),
        );
    }

    div()
        .id("MtCommandPaletteBackdrop")
        .absolute()
        .inset_0()
        .bg(tokens.surface.overlay)
        .flex()
        .justify_center()
        .items_start()
        .pt(px(top_offset))
        .px(px(16.0))
        .on_click(move |_, window, cx| on_dismiss(window, cx))
        .child(
            div()
                .id("MtCommandPaletteCard")
                .occlude()
                .overflow_hidden()
                .w_full()
                .max_w(px(540.0))
                .rounded(px(radius::CARD))
                .bg(tokens.surface.card)
                .border_1()
                .border_color(tokens.border.strong)
                .flex()
                .flex_col()
                .on_click(|_, _, cx| cx.stop_propagation())
                .child(
                    div()
                        .px(px(12.0))
                        .py(px(8.0))
                        .border_b_1()
                        .border_color(tokens.border.subtle)
                        .child(
                            TextField::new("CommandPaletteInput", query_input).prefix(Icon::Search),
                        ),
                )
                .child(list)
                .relative()
                .with_animation(
                    ElementId::Name("CommandPaletteReveal".into()),
                    Animation::new(Duration::from_millis(160))
                        .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                    |el, t| el.top(px((1.0 - t) * 6.0)),
                ),
        )
}

/// `Ctrl+/` 与 `?` 快捷键速查浮层（最宽 660，双列，按 T10 实际快捷键顺序展示）。
pub fn render_shortcuts_overlay(on_dismiss: DismissFn, cx: &App) -> impl IntoElement + use<> {
    let tokens = *cx.tokens();

    let mut left_col = div().flex().flex_col().flex_1().gap(px(6.0));
    let mut right_col = div().flex().flex_col().flex_1().gap(px(6.0));

    let entries: Vec<(&str, &str)> = SHORTCUT_ORDER
        .iter()
        .map(|p| (p.title(), p.shortcut_label()))
        .chain([
            ("命令面板", "Ctrl+K"),
            ("快捷键速查", "Ctrl+/ 或 ?"),
            ("关闭浮层", "Esc"),
        ])
        .collect();

    let mid = entries.len().div_ceil(2);
    for (ix, (label, keys)) in entries.into_iter().enumerate() {
        let row = div()
            .flex()
            .flex_row()
            .items_center()
            .justify_between()
            .px(px(10.0))
            .py(px(7.0))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.inset)
            .child(
                div()
                    .text_size(px(font_size::BUTTON))
                    .text_color(tokens.text.primary)
                    .child(label),
            )
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(tokens.text.secondary)
                    .child(keys),
            );
        if ix < mid {
            left_col = left_col.child(row);
        } else {
            right_col = right_col.child(row);
        }
    }

    div()
        .id("MtShortcutsBackdrop")
        .absolute()
        .inset_0()
        .bg(tokens.surface.overlay)
        .flex()
        .items_center()
        .justify_center()
        .px(px(16.0))
        .on_click(move |_, window, cx| on_dismiss(window, cx))
        .child(
            div()
                .id("MtShortcutsCard")
                .occlude()
                .w_full()
                .max_w(px(660.0))
                .max_h(px(480.0))
                .p(px(16.0))
                .rounded(px(radius::CARD))
                .bg(tokens.surface.card)
                .border_1()
                .border_color(tokens.border.strong)
                .flex()
                .flex_col()
                .gap(px(12.0))
                .on_click(|_, _, cx| cx.stop_propagation())
                .child(
                    div()
                        .text_size(px(font_size::CARD_TITLE))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child("快捷键速查"),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .gap(px(12.0))
                        .child(left_col)
                        .child(right_col),
                )
                .relative()
                .with_animation(
                    ElementId::Name("ShortcutsReveal".into()),
                    Animation::new(Duration::from_millis(160))
                        .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                    |el, t| el.top(px((1.0 - t) * 6.0)),
                ),
        )
}
