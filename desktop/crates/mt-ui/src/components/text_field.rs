use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, opacity, radius};
use gpui_kit::component::input::{Input, InputState};
use gpui_kit::{
    App, ElementId, Entity, Focusable, InteractiveElement, IntoElement, ParentElement, RenderOnce,
    SharedString, StatefulInteractiveElement, Styled, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};

/// 单行文本输入（高 32，圆角 8，显式使用 `surface.recessed` 凹槽底；错误提示在下方）。
#[derive(IntoElement)]
pub struct TextField {
    id: SharedString,
    state: Entity<InputState>,
    prefix: Option<Icon>,
    error: Option<SharedString>,
    disabled: bool,
    readonly: bool,
}

impl TextField {
    pub fn new(id: impl Into<SharedString>, state: &Entity<InputState>) -> Self {
        Self {
            id: id.into(),
            state: state.clone(),
            prefix: None,
            error: None,
            disabled: false,
            readonly: false,
        }
    }

    pub fn prefix(mut self, icon: Icon) -> Self {
        self.prefix = Some(icon);
        self
    }

    pub fn error(mut self, message: impl Into<Option<SharedString>>) -> Self {
        self.error = message.into();
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn readonly(mut self, readonly: bool) -> Self {
        self.readonly = readonly;
        self
    }
}

impl RenderOnce for TextField {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let focused = self.state.read(cx).focus_handle(cx).is_focused(window);
        let has_error = self.error.is_some();

        let border_color = if has_error {
            tokens.status.error
        } else if focused {
            tokens.accent.base
        } else {
            tokens.border.normal
        };
        let surface_bg = if focused && !self.disabled && !self.readonly {
            tokens.surface.card
        } else {
            tokens.surface.recessed
        };

        let mut inner = Input::new(&self.state)
            .id(ElementId::Name(self.id.clone()))
            .appearance(false)
            .bordered(false)
            .disabled(self.disabled)
            .readonly(self.readonly)
            .h(px(height::INPUT - 2.0))
            .text_size(px(font_size::BODY))
            .text_color(tokens.text.primary);

        if let Some(icon) = self.prefix {
            inner = inner.prefix(icon.element(14.0).text_color(tokens.text.tertiary));
        }

        let frame_id: SharedString = format!("{}-frame", self.id).into();
        let box_el = div()
            .id(ElementId::Name(frame_id))
            .test_support()
            .accessibility_id(self.id)
            .flex()
            .items_center()
            .w_full()
            .h(px(height::INPUT))
            .px(px(9.0))
            .rounded(px(radius::CONTROL))
            .bg(surface_bg)
            .border_1()
            .border_color(border_color)
            .when(!self.disabled && !focused && !has_error, |d| {
                d.hover(move |s| s.border_color(tokens.border.strong))
            })
            .when(self.disabled, |d| d.opacity(opacity::DISABLED_INPUT))
            .child(inner);

        div()
            .flex()
            .flex_col()
            .w_full()
            .gap(px(4.0))
            .child(box_el)
            .when_some(self.error, |d, err| {
                d.child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.status.error)
                        .child(err),
                )
            })
    }
}
