use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius};
use gpui_kit::component::WindowExt as _;
use gpui_kit::component::button::ButtonVariant;
use gpui_kit::component::dialog::{DialogButtonProps, DialogId};
use gpui_kit::{App, ParentElement, SharedString, Styled, Window, div, px};
use std::rc::Rc;

pub type ConfirmHandler = Rc<dyn Fn(&mut Window, &mut App) + 'static>;

/// T7 唯一落点：确认对话框规格（`consequence` 必填；圆角 12，尺寸走组件库默认）。
pub struct ConfirmSpec {
    pub title: SharedString,
    pub consequence: SharedString,
    pub confirm: SharedString,
    pub cancel: SharedString,
    pub danger: bool,
    pub on_confirm: ConfirmHandler,
}

/// 打开确认对话框，返回 `DialogId`。
pub fn confirm(spec: ConfirmSpec, window: &mut Window, cx: &mut App) -> DialogId {
    let title = spec.title;
    let consequence = spec.consequence;
    let confirm_text = spec.confirm;
    let cancel_text = spec.cancel;
    let danger = spec.danger;
    let on_confirm = spec.on_confirm;

    window.open_alert_dialog(cx, move |alert, _, cx| {
        let tokens = *cx.tokens();
        let on_ok = on_confirm.clone();
        let ok_variant = if danger {
            ButtonVariant::Danger
        } else {
            ButtonVariant::Primary
        };
        alert
            .confirm()
            .title(title.clone())
            .description(
                div()
                    .text_size(px(font_size::BODY))
                    .text_color(tokens.text.secondary)
                    .child(consequence.clone()),
            )
            .button_props(
                DialogButtonProps::default()
                    .ok_text(confirm_text.clone())
                    .ok_variant(ok_variant)
                    .cancel_text(cancel_text.clone())
                    .show_cancel(true),
            )
            .on_ok(move |_, window, cx| {
                on_ok(window, cx);
                true
            })
            .rounded(px(radius::CARD))
    })
}
