use crate::motion::toggle_spring;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, opacity, radius};
use gpui_kit::base::{Switch as BaseSwitch, SwitchThumb, SwitchTrack, spring};
use gpui_kit::{
    App, CursorStyle, ElementId, IntoElement, ParentElement, RenderOnce, SharedString,
    StatefulInteractiveElement, Styled, Window, div, prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

type ChangeHandler = Rc<dyn Fn(&bool, &mut Window, &mut App) + 'static>;

/// 开关（36×20 轨道，14px 旋钮；基于 `gpui_kit::base::Switch` 自绘，符合 FOUNDATION §3.6）。
#[derive(IntoElement)]
pub struct Switch {
    id: SharedString,
    checked: bool,
    label: SharedString,
    disabled: bool,
    on_change: Option<ChangeHandler>,
}

impl Switch {
    pub fn new(id: impl Into<SharedString>, checked: bool, label: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            checked,
            label: label.into(),
            disabled: false,
            on_change: None,
        }
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn on_change(mut self, handler: impl Fn(&bool, &mut Window, &mut App) + 'static) -> Self {
        self.on_change = Some(Rc::new(handler));
        self
    }
}

impl RenderOnce for Switch {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let checked = self.checked;
        let disabled = self.disabled;
        let reduce_motion = cx.reduce_motion();
        let elem_id = ElementId::Name(self.id.clone());

        let target_x = if checked { 19.0f32 } else { 3.0f32 };
        let thumb_x = spring(
            (elem_id.clone(), "thumb-x"),
            target_x,
            if reduce_motion {
                toggle_spring().with_travel(false)
            } else {
                toggle_spring()
            },
            window,
            cx,
        );

        let track_bg = if checked {
            tokens.accent.base
        } else {
            tokens.surface.control
        };
        let track_border = if checked {
            tokens.accent.base
        } else {
            tokens.border.strong
        };
        let thumb_bg = if checked {
            tokens.text.on_accent
        } else {
            tokens.text.secondary
        };

        let track = SwitchTrack::new((elem_id.clone(), "track"))
            .checked(checked)
            .disabled(disabled)
            .relative()
            .w(px(36.0))
            .h(px(20.0))
            .rounded(px(radius::INNER))
            .bg(track_bg)
            .border_1()
            .border_color(track_border)
            .child(
                SwitchThumb::new(checked)
                    .disabled(disabled)
                    .absolute()
                    .top(px(2.0))
                    .left(px(thumb_x - 1.0))
                    .size(px(14.0))
                    .rounded(px(radius::FULL))
                    .bg(thumb_bg),
            );

        let mut root = BaseSwitch::new(elem_id)
            .checked(checked)
            .disabled(disabled)
            .accessibility_label(self.label.clone())
            .accessibility_id(self.id.clone())
            .flex()
            .flex_row()
            .items_center()
            .gap(px(8.0))
            .when(!disabled, |d| d.cursor(CursorStyle::PointingHand))
            .when(disabled, |d| {
                d.opacity(opacity::DISABLED_GHOST)
                    .cursor(CursorStyle::Arrow)
            })
            .child(track)
            .when(!self.label.is_empty(), |d| {
                d.child(
                    div()
                        .text_size(px(font_size::BODY))
                        .text_color(tokens.text.primary)
                        .child(self.label),
                )
            });

        if !disabled && let Some(handler) = self.on_change {
            root = root.on_change(move |next, _, window, cx| handler(&next, window, cx));
        }

        root
    }
}
