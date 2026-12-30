use crate::layout::SETTING_ROW_WRAP_BREAKPOINT;
use crate::theme::ActiveTokens;
use crate::tokens::font_size;
use gpui_kit::{
    AnyElement, App, ElementId, FontWeight, InteractiveElement, IntoElement, ParentElement,
    RenderOnce, SharedString, StatefulInteractiveElement, Styled, Window, div,
    prelude::FluentBuilder as _, px,
};

/// 设置行（内边距 `0,12`；宽 < 560 时控件折行到下方，开关调用 `.keep_inline(true)` 不折行）。
#[derive(IntoElement)]
pub struct SettingRow {
    id: SharedString,
    title: SharedString,
    note: Option<SharedString>,
    control: AnyElement,
    keep_inline: bool,
    available_width: Option<f32>,
    divider: bool,
}

impl SettingRow {
    pub fn new(
        id: impl Into<SharedString>,
        title: impl Into<SharedString>,
        control: impl IntoElement,
    ) -> Self {
        Self {
            id: id.into(),
            title: title.into(),
            note: None,
            control: control.into_any_element(),
            keep_inline: false,
            available_width: None,
            divider: true,
        }
    }

    pub fn note(mut self, note: impl Into<SharedString>) -> Self {
        self.note = Some(note.into());
        self
    }

    /// 开关等紧凑控件设为 true，窄宽时也不折到下一行（DESIGN.md 设置规范）。
    pub fn keep_inline(mut self, keep: bool) -> Self {
        self.keep_inline = keep;
        self
    }

    pub fn available_width(mut self, width_px: f32) -> Self {
        self.available_width = Some(width_px);
        self
    }

    pub fn divider(mut self, show: bool) -> Self {
        self.divider = show;
        self
    }
}

impl RenderOnce for SettingRow {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let width_px = self
            .available_width
            .unwrap_or_else(|| f32::from(window.viewport_size().width));
        let stacked = !self.keep_inline && width_px < SETTING_ROW_WRAP_BREAKPOINT;

        let text_col = div()
            .flex()
            .flex_col()
            .flex_1()
            .min_w_0()
            .gap(px(3.0))
            .child(
                div()
                    .text_size(px(font_size::BODY))
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(tokens.text.primary)
                    .child(self.title),
            )
            .when_some(self.note, |d, note| {
                d.child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child(note),
                )
            });

        div()
            .id(ElementId::Name(self.id.clone()))
            .accessibility_id(self.id)
            .w_full()
            .py(px(12.0))
            .flex()
            .when(stacked, |d| d.flex_col().gap(px(10.0)))
            .when(!stacked, |d| {
                d.flex_row().items_center().justify_between().gap(px(16.0))
            })
            .when(self.divider, |d| {
                d.border_b_1().border_color(tokens.border.subtle)
            })
            .child(text_col)
            .child(div().flex_shrink_0().child(self.control))
    }
}
