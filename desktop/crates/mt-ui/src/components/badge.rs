use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, radius};
use gpui_kit::{
    App, FontWeight, IntoElement, ParentElement, RenderOnce, SharedString, Styled, Window, div, px,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum BadgeTone {
    #[default]
    Neutral,
    Accent,
    Info,
    Success,
    Warning,
    Error,
}

/// 徽标（高 22，圆角 6，内边距 `8,2`，1px 描边；T5：「转换中」直接走 `BadgeTone::Info` 引用 `notice.info_icon`）。
#[derive(IntoElement)]
pub struct Badge {
    text: SharedString,
    tone: BadgeTone,
}

impl Badge {
    pub fn new(text: impl Into<SharedString>, tone: BadgeTone) -> Self {
        Self {
            text: text.into(),
            tone,
        }
    }
}

impl RenderOnce for Badge {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let (bg, border, fg) = match self.tone {
            BadgeTone::Neutral => (
                tokens.surface.inset,
                tokens.border.normal,
                tokens.text.secondary,
            ),
            BadgeTone::Accent => (
                tokens.accent.subtle,
                tokens.accent.border,
                tokens.accent.text,
            ),
            BadgeTone::Info => (
                tokens.notice.info,
                tokens.notice.info_icon.opacity(0.32),
                tokens.notice.info_icon,
            ),
            BadgeTone::Success => (
                tokens.status.success_subtle,
                tokens.status.success_border,
                tokens.status.success,
            ),
            BadgeTone::Warning => (
                tokens.status.warning_subtle,
                tokens.status.warning_border,
                tokens.status.warning,
            ),
            BadgeTone::Error => (
                tokens.status.error_subtle,
                tokens.status.error_border,
                tokens.status.error,
            ),
        };

        div()
            .flex()
            .items_center()
            .justify_center()
            .h(px(height::TAG))
            .px(px(8.0))
            .py(px(2.0))
            .rounded(px(radius::TAG))
            .bg(bg)
            .border_1()
            .border_color(border)
            .text_size(px(font_size::BADGE))
            .line_height(px(height::TAG - 4.0))
            .font_weight(FontWeight::SEMIBOLD)
            .text_color(fg)
            .child(self.text)
    }
}
