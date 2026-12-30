use crate::theme::ActiveTokens;
use crate::tokens::height;
use gpui_kit::component::progress::Progress;
use gpui_kit::component::{Sizable as _, Size};
use gpui_kit::{App, ElementId, IntoElement, RenderOnce, SharedString, Window, px};

/// 细线进度条（高 2px；`None` 走不定进度动画，`Some(0..=100)` 走确定进度）。
#[derive(IntoElement)]
pub struct ProgressLine {
    id: SharedString,
    percent: Option<f32>,
}

impl ProgressLine {
    pub fn new(id: impl Into<SharedString>, percent: Option<f32>) -> Self {
        Self {
            id: id.into(),
            percent,
        }
    }
}

impl RenderOnce for ProgressLine {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let mut bar = Progress::new(ElementId::Name(self.id.clone()))
            .accessibility_id(self.id)
            .with_size(Size::Size(px(height::PROGRESS)))
            .color(tokens.accent.base);
        match self.percent {
            Some(v) if v.is_finite() => {
                bar = bar.value(v.clamp(0.0, 100.0)).loading(false);
            }
            _ => {
                bar = bar.loading(true);
            }
        }
        bar
    }
}
