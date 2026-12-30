use crate::layout::{FORMAT_CONVERT_INSETS, PageInsetSpec, WidthClass};
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, space};
use gpui_kit::{
    AnyElement, App, FontWeight, IntoElement, ParentElement, RenderOnce, SharedString, Styled,
    Window, div, prelude::FluentBuilder as _, px,
};

type BodyFn = Box<dyn FnOnce(WidthClass) -> AnyElement>;

/// 页面统一脚手架：管理逐页边距档位（T2）、页头（标题/徽标/副标题/操作区折行）与响应式宽度档位。
#[derive(IntoElement)]
pub struct PageScaffold {
    title: SharedString,
    subtitle: Option<SharedString>,
    badge: Option<AnyElement>,
    actions: Vec<AnyElement>,
    insets: PageInsetSpec,
    content_width_override: Option<f32>,
    body: Option<BodyFn>,
}

impl PageScaffold {
    pub fn new(title: impl Into<SharedString>) -> Self {
        Self {
            title: title.into(),
            subtitle: None,
            badge: None,
            actions: Vec::new(),
            insets: FORMAT_CONVERT_INSETS,
            content_width_override: None,
            body: None,
        }
    }

    pub fn subtitle(mut self, subtitle: impl Into<SharedString>) -> Self {
        self.subtitle = Some(subtitle.into());
        self
    }

    pub fn badge(mut self, badge: impl IntoElement) -> Self {
        self.badge = Some(badge.into_any_element());
        self
    }

    pub fn actions(mut self, actions: impl IntoIterator<Item = AnyElement>) -> Self {
        self.actions.extend(actions);
        self
    }

    pub fn insets(mut self, insets: PageInsetSpec) -> Self {
        self.insets = insets;
        self
    }

    pub fn content_width(mut self, width_px: f32) -> Self {
        self.content_width_override = Some(width_px);
        self
    }

    pub fn body<E: IntoElement>(mut self, build: impl FnOnce(WidthClass) -> E + 'static) -> Self {
        self.body = Some(Box::new(move |wc| build(wc).into_any_element()));
        self
    }
}

impl RenderOnce for PageScaffold {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let content_width = self
            .content_width_override
            .unwrap_or_else(|| f32::from(window.viewport_size().width));
        let width_class = WidthClass::from_width(content_width);
        let pad = self.insets.resolve(content_width);
        let narrow = width_class == WidthClass::Narrow;

        let title_row = div()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(space::SM))
            .child(
                div()
                    .text_size(px(font_size::TITLE))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(tokens.text.primary)
                    .child(self.title),
            )
            .when_some(self.badge, |d, b| d.child(b));

        let left = div()
            .flex()
            .flex_col()
            .gap(px(2.0))
            .min_w_0()
            .child(title_row)
            .when_some(self.subtitle, |d, sub| {
                d.child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child(sub),
                )
            });

        let has_actions = !self.actions.is_empty();
        let header = div()
            .w_full()
            .flex()
            .when(narrow && has_actions, |d| d.flex_col().gap(px(space::SM)))
            .when(!narrow || !has_actions, |d| {
                d.flex_row().items_center().justify_between().gap(px(12.0))
            })
            .child(left)
            .when(has_actions, |d| {
                d.child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(space::SM))
                        .children(self.actions),
                )
            });

        div()
            .flex()
            .flex_col()
            .w_full()
            .min_w_0()
            .pl(px(pad.left))
            .pt(px(pad.top))
            .pr(px(pad.right))
            .pb(px(pad.bottom))
            .gap(px(space::MD))
            .child(header)
            .when_some(self.body, |d, build| d.child(build(width_class)))
    }
}
