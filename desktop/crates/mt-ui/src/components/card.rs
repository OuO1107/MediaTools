use crate::theme::ActiveTokens;
use crate::tokens::{radius, space};
use gpui_kit::{AnyElement, App, IntoElement, ParentElement, RenderOnce, Styled, Window, div, px};

/// 卡片容器（圆角 12，默认内边距 16，1px `border.normal` 描边；卡片不套卡片）。
#[derive(IntoElement)]
pub struct Card {
    padding_px: f32,
    inset: bool,
    children: Vec<AnyElement>,
}

impl Default for Card {
    fn default() -> Self {
        Self::new()
    }
}

impl Card {
    pub fn new() -> Self {
        Self {
            padding_px: space::MD,
            inset: false,
            children: Vec::new(),
        }
    }

    pub fn padding(mut self, padding_px: f32) -> Self {
        self.padding_px = padding_px;
        self
    }

    pub fn inset(mut self) -> Self {
        self.inset = true;
        self
    }
}

impl ParentElement for Card {
    fn extend(&mut self, elements: impl IntoIterator<Item = AnyElement>) {
        self.children.extend(elements);
    }
}

impl RenderOnce for Card {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let bg = if self.inset {
            tokens.surface.inset
        } else {
            tokens.surface.card
        };
        div()
            .flex()
            .flex_col()
            .w_full()
            .p(px(self.padding_px))
            .rounded(px(radius::CARD))
            .bg(bg)
            .border_1()
            .border_color(tokens.border.normal)
            .children(self.children)
    }
}
