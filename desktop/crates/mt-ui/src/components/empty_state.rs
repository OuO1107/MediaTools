use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius, space};
use gpui_kit::{
    AnyElement, App, FontWeight, IntoElement, ParentElement, RenderOnce, SharedString, Styled,
    Window, div, prelude::FluentBuilder as _, px,
};

/// 空态（图标盒 44×44 圆角 12，说明缺什么、下一步做什么）。
#[derive(IntoElement)]
pub struct EmptyState {
    icon: Icon,
    title: SharedString,
    hint: SharedString,
    action: Option<AnyElement>,
}

impl EmptyState {
    pub fn new(icon: Icon, title: impl Into<SharedString>, hint: impl Into<SharedString>) -> Self {
        Self {
            icon,
            title: title.into(),
            hint: hint.into(),
            action: None,
        }
    }

    pub fn action(mut self, action: impl IntoElement) -> Self {
        self.action = Some(action.into_any_element());
        self
    }
}

impl RenderOnce for EmptyState {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        div()
            .flex()
            .flex_col()
            .items_center()
            .justify_center()
            .w_full()
            .py(px(space::LG))
            .px(px(space::MD))
            .gap(px(10.0))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_center()
                    .size(px(44.0))
                    .rounded(px(radius::CARD))
                    .bg(tokens.surface.inset)
                    .border_1()
                    .border_color(tokens.border.normal)
                    .child(self.icon.element(20.0).text_color(tokens.text.secondary)),
            )
            .child(
                div()
                    .text_size(px(font_size::CARD_TITLE))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(tokens.text.primary)
                    .child(self.title),
            )
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.tertiary)
                    .child(self.hint),
            )
            .when_some(self.action, |d, act| d.child(div().pt(px(4.0)).child(act)))
    }
}
