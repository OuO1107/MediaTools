use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius, space};
use gpui_kit::{
    AnyElement, App, FontWeight, IntoElement, ParentElement, RenderOnce, SharedString, Styled,
    Window, div, prelude::FluentBuilder as _, px,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NoticeSeverity {
    Info,
    Success,
    Warning,
    Error,
}

/// 页内提示条（底色取 `notice.*`，图标色取 `notice.*_icon`，高对比自动遵从 T8）。
#[derive(IntoElement)]
pub struct InlineNotice {
    severity: NoticeSeverity,
    title: SharedString,
    message: SharedString,
    action: Option<AnyElement>,
}

impl InlineNotice {
    pub fn new(
        severity: NoticeSeverity,
        title: impl Into<SharedString>,
        message: impl Into<SharedString>,
    ) -> Self {
        Self {
            severity,
            title: title.into(),
            message: message.into(),
            action: None,
        }
    }

    pub fn action(mut self, action: impl IntoElement) -> Self {
        self.action = Some(action.into_any_element());
        self
    }
}

impl RenderOnce for InlineNotice {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let (bg, icon_color, icon) = match self.severity {
            NoticeSeverity::Info => (tokens.notice.info, tokens.notice.info_icon, Icon::Info),
            NoticeSeverity::Success => (
                tokens.notice.success,
                tokens.notice.success_icon,
                Icon::Success,
            ),
            NoticeSeverity::Warning => (
                tokens.notice.warning,
                tokens.notice.warning_icon,
                Icon::Warning,
            ),
            NoticeSeverity::Error => (tokens.notice.error, tokens.notice.error_icon, Icon::Error),
        };

        div()
            .flex()
            .flex_row()
            .items_start()
            .justify_between()
            .w_full()
            .gap(px(12.0))
            .px(px(12.0))
            .py(px(10.0))
            .rounded(px(radius::CONTROL))
            .bg(bg)
            .border_1()
            .border_color(tokens.notice.border)
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_start()
                    .flex_1()
                    .min_w_0()
                    .gap(px(10.0))
                    .child(
                        div()
                            .pt(px(2.0))
                            .child(icon.element(16.0).text_color(icon_color)),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(2.0))
                            .min_w_0()
                            .when(!self.title.is_empty(), |d| {
                                d.child(
                                    div()
                                        .text_size(px(font_size::BUTTON))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(tokens.text.primary)
                                        .child(self.title),
                                )
                            })
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.notice.message)
                                    .child(self.message),
                            ),
                    ),
            )
            .when_some(self.action, |d, act| {
                d.child(div().flex_shrink_0().pl(px(space::XS)).child(act))
            })
    }
}
