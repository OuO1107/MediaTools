use gpui_kit::base::spring;
use gpui_kit::{
    App, ElementId, FontWeight, IntoElement, ParentElement as _, SharedString, Styled as _, Window,
    div, prelude::FluentBuilder as _, px,
};
use mt_ui::motion::toast_in_spring;
use mt_ui::{ActiveTokens as _, font_size, line_height, radius};
use std::collections::VecDeque;

pub const MAX_TOAST_QUEUE: usize = 8;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ToastSeverity {
    Info,
    Success,
    Warning,
    Error,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ToastSpec {
    pub message: SharedString,
    pub severity: ToastSeverity,
    pub subtitle: Option<SharedString>,
}

impl ToastSpec {
    pub fn new(message: impl Into<SharedString>, severity: ToastSeverity) -> Self {
        Self {
            message: message.into(),
            severity,
            subtitle: None,
        }
    }

    pub fn with_subtitle(mut self, subtitle: impl Into<SharedString>) -> Self {
        self.subtitle = Some(subtitle.into());
        self
    }
}

/// Toast 队列：同时只显示一条，最多排 8 条（超出丢弃），严重级别显式传入。
#[derive(Debug, Default)]
pub struct ToastQueue {
    current: Option<ToastSpec>,
    pending: VecDeque<ToastSpec>,
    seq: u64,
}

impl ToastQueue {
    pub fn new() -> Self {
        Self::default()
    }

    /// 推入一条 Toast，返回 `true` 表示当前无显示项并立即上屏（需启动 2600ms 计时器）。
    pub fn push(&mut self, spec: ToastSpec) -> bool {
        if self.current.is_none() {
            self.current = Some(spec);
            self.seq = self.seq.wrapping_add(1);
            return true;
        }
        if self.pending.len() < MAX_TOAST_QUEUE {
            self.pending.push_back(spec);
        }
        false
    }

    /// 当前项退场后推进下一条，返回是否还有新项上屏。
    pub fn advance(&mut self) -> bool {
        self.current = self.pending.pop_front();
        if self.current.is_some() {
            self.seq = self.seq.wrapping_add(1);
        }
        self.current.is_some()
    }

    pub fn current(&self) -> Option<&ToastSpec> {
        self.current.as_ref()
    }

    pub fn seq(&self) -> u64 {
        self.seq
    }

    pub fn pending_len(&self) -> usize {
        self.pending.len()
    }
}

/// 渲染底部居中胶囊 Toast（无前置图标、文字居中、正常默认描边、错误红描边沿胶囊边走）。
pub fn render_toast_overlay(
    current: &ToastSpec,
    seq: u64,
    window: &mut Window,
    cx: &mut App,
) -> impl IntoElement + use<> {
    let tokens = *cx.tokens();
    let win_w = f32::from(window.viewport_size().width);
    let max_text_w = (win_w - 140.0).clamp(160.0, 460.0);
    let border_color = match current.severity {
        ToastSeverity::Error => tokens.status.error,
        _ => tokens.border.toast,
    };

    let reduce_motion = cx.reduce_motion();
    let shown_seq = window.use_keyed_state(ElementId::Name("ToastInSeq".into()), cx, |_, _| 0u64);
    let last_seq = *shown_seq.read(cx);
    let toast_key = ElementId::Name("ToastIn".into());
    let y = if reduce_motion {
        if last_seq != seq {
            shown_seq.update(cx, |shown, _| *shown = seq);
        }
        spring(
            (toast_key, "toast-y"),
            0.0,
            toast_in_spring().with_travel(false),
            window,
            cx,
        )
    } else if last_seq != seq {
        shown_seq.update(cx, |shown, _| *shown = seq);
        spring(
            (toast_key.clone(), "toast-y"),
            16.0,
            toast_in_spring().with_travel(false),
            window,
            cx,
        );
        window.request_animation_frame();
        16.0
    } else {
        spring((toast_key, "toast-y"), 0.0, toast_in_spring(), window, cx)
    };

    div()
        .absolute()
        .bottom(px(24.0 + y))
        .left_0()
        .right_0()
        .flex()
        .justify_center()
        .px(px(20.0))
        .child(
            div()
                .min_w(px(180.0))
                .max_w(px(max_text_w + 36.0))
                .px(px(18.0))
                .py(px(9.0))
                .rounded(px(radius::FULL))
                .bg(tokens.surface.toast)
                .border_1()
                .border_color(border_color)
                .flex()
                .flex_col()
                .items_center()
                .justify_center()
                .gap(px(2.0))
                .child(
                    div()
                        .text_size(px(font_size::BUTTON))
                        .line_height(px(line_height::TOAST))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(tokens.text.primary)
                        .child(current.message.clone()),
                )
                .when_some(current.subtitle.clone(), |d, sub| {
                    d.child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .line_height(px(line_height::TOAST_SUBTITLE))
                            .text_color(tokens.text.tertiary)
                            .child(sub),
                    )
                }),
        )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn queue_shows_sequentially_and_caps_pending_at_eight() {
        let mut q = ToastQueue::new();
        for i in 0..10 {
            let sev = if i == 0 {
                ToastSeverity::Error
            } else {
                ToastSeverity::Info
            };
            let immediate = q.push(ToastSpec::new(format!("toast-{i}"), sev));
            assert_eq!(immediate, i == 0);
        }
        assert_eq!(q.current().map(|t| t.message.as_ref()), Some("toast-0"));
        assert_eq!(q.current().map(|t| t.severity), Some(ToastSeverity::Error));
        // 1 条在屏 + 最多 8 条排队 = 9 条（第 10 条丢弃）
        assert_eq!(q.pending_len(), MAX_TOAST_QUEUE);

        let mut shown = vec![q.current().expect("first").message.to_string()];
        while q.advance() {
            shown.push(q.current().expect("next").message.to_string());
        }
        assert_eq!(shown.len(), 9);
        assert_eq!(shown[0], "toast-0");
        assert_eq!(shown[8], "toast-8");
        assert!(q.current().is_none());
    }
}
