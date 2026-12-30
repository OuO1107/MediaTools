use crate::icons::Icon;
use crate::motion::apply_button_press;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, opacity, radius};
use gpui_kit::component::spinner::Spinner;
use gpui_kit::component::{Sizable as _, Size};
use gpui_kit::{
    App, ClickEvent, CursorStyle, ElementId, FontWeight, InteractiveElement, IntoElement,
    KeyDownEvent, ParentElement, RenderOnce, Role, SharedString, StatefulInteractiveElement,
    Styled, TestSupportExt as _, Window, div, prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ButtonVariant {
    Primary,
    #[default]
    Secondary,
    Compact,
    Ghost,
    Danger,
    Cta,
}

type ClickHandler = Rc<dyn Fn(&ClickEvent, &mut Window, &mut App) + 'static>;

#[derive(IntoElement)]
pub struct Button {
    id: SharedString,
    label: SharedString,
    variant: ButtonVariant,
    icon: Option<Icon>,
    disabled: bool,
    busy: bool,
    full_width: bool,
    on_click: Option<ClickHandler>,
}

impl Button {
    pub fn new(id: impl Into<SharedString>, label: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            label: label.into(),
            variant: ButtonVariant::Secondary,
            icon: None,
            disabled: false,
            busy: false,
            full_width: false,
            on_click: None,
        }
    }

    pub fn variant(mut self, variant: ButtonVariant) -> Self {
        self.variant = variant;
        self
    }

    pub fn primary(self) -> Self {
        self.variant(ButtonVariant::Primary)
    }

    pub fn secondary(self) -> Self {
        self.variant(ButtonVariant::Secondary)
    }

    pub fn compact(self) -> Self {
        self.variant(ButtonVariant::Compact)
    }

    pub fn ghost(self) -> Self {
        self.variant(ButtonVariant::Ghost)
    }

    pub fn danger(self) -> Self {
        self.variant(ButtonVariant::Danger)
    }

    pub fn cta(self) -> Self {
        self.variant(ButtonVariant::Cta)
    }

    pub fn icon(mut self, icon: Icon) -> Self {
        self.icon = Some(icon);
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn busy(mut self, busy: bool) -> Self {
        self.busy = busy;
        self
    }

    pub fn full_width(mut self) -> Self {
        self.full_width = true;
        self
    }

    pub fn on_click(
        mut self,
        handler: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_click = Some(Rc::new(handler));
        self
    }
}

impl RenderOnce for Button {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let reduce_motion = cx.reduce_motion();
        let interactive = !self.disabled && !self.busy;

        let elem_id = ElementId::Name(self.id.clone());
        let focus_handle = window
            .use_keyed_state(
                ElementId::NamedChild(elem_id.clone().into(), "focus".into()),
                cx,
                |_, cx| cx.focus_handle().tab_stop(true),
            )
            .read(cx)
            .clone();
        let kb_pressed_state = window.use_keyed_state(
            ElementId::NamedChild(elem_id.clone().into(), "kb-pressed".into()),
            cx,
            |_, _| false,
        );
        let kb_pressed = *kb_pressed_state.read(cx);

        let (h, r, pad_x, fs, fw) = match self.variant {
            ButtonVariant::Primary => (
                height::BUTTON,
                radius::CONTROL,
                14.0,
                font_size::BODY,
                FontWeight::SEMIBOLD,
            ),
            ButtonVariant::Cta => (
                height::CTA,
                radius::CONTROL,
                16.0,
                font_size::BODY,
                FontWeight::SEMIBOLD,
            ),
            ButtonVariant::Secondary => (
                height::BUTTON,
                radius::CONTROL,
                12.0,
                font_size::BUTTON,
                FontWeight::MEDIUM,
            ),
            ButtonVariant::Compact => (
                height::COMPACT,
                radius::COMPACT,
                10.0,
                font_size::COMPACT,
                FontWeight::MEDIUM,
            ),
            ButtonVariant::Ghost => (
                height::COMPACT,
                radius::CONTROL,
                8.0,
                font_size::BUTTON,
                FontWeight::MEDIUM,
            ),
            ButtonVariant::Danger => (
                height::COMPACT,
                radius::COMPACT,
                10.0,
                font_size::COMPACT,
                FontWeight::MEDIUM,
            ),
        };

        let (bg, hover_bg, pressed_bg, fg, border_color, disabled_alpha) = match self.variant {
            ButtonVariant::Primary | ButtonVariant::Cta => (
                tokens.control.primary.to_background(),
                tokens.control.primary_hover.to_background(),
                tokens.control.primary_pressed.to_background(),
                tokens.action.on_primary,
                None,
                opacity::DISABLED_PRIMARY,
            ),
            ButtonVariant::Secondary | ButtonVariant::Compact => (
                tokens.control.button.to_background(),
                tokens.control.button_hover.to_background(),
                tokens.control.button_pressed.to_background(),
                tokens.text.primary,
                Some(tokens.border.strong),
                opacity::DISABLED_SECONDARY,
            ),
            ButtonVariant::Ghost => (
                tokens.surface.hover.opacity(0.0).into(),
                tokens.surface.hover.into(),
                tokens.surface.pressed.into(),
                tokens.text.secondary,
                None,
                opacity::DISABLED_GHOST,
            ),
            ButtonVariant::Danger => (
                tokens.control.button.to_background(),
                tokens.status.error_subtle.into(),
                tokens.status.error_subtle.into(),
                tokens.status.error,
                Some(tokens.status.error_border),
                opacity::DISABLED_SECONDARY,
            ),
        };

        let mut el = div()
            .id(elem_id)
            .test_support()
            .role(Role::Button)
            .accessibility_id(self.id.clone())
            .aria_label(self.label.clone())
            .flex()
            .flex_row()
            .items_center()
            .justify_center()
            .gap(px(6.0))
            .h(px(h))
            .px(px(pad_x))
            .rounded(px(r))
            .bg(bg)
            .text_color(fg)
            .text_size(px(fs))
            .line_height(px(h))
            .font_weight(fw)
            .when(self.full_width, |d| d.w_full())
            .when_some(border_color, |d, bc| d.border_1().border_color(bc))
            .when(interactive, |d| {
                d.track_focus(&focus_handle)
                    .cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.bg(hover_bg))
                    .focus_visible(move |s| s.border_2().border_color(tokens.accent.base))
            })
            .when(!interactive, |d| {
                d.opacity(disabled_alpha).cursor(CursorStyle::Arrow)
            });

        el = apply_button_press(el, pressed_bg, interactive, kb_pressed, reduce_motion);

        if interactive {
            if let Some(handler) = self.on_click.clone() {
                el = el.on_click(move |event, window, cx| handler(event, window, cx));
            }
            let kb_down = kb_pressed_state.clone();
            let kb_up = kb_pressed_state.clone();
            el = el
                .on_key_down(move |event: &KeyDownEvent, window, cx| {
                    if matches!(event.keystroke.key.as_str(), "enter" | "space")
                        && !event.keystroke.modifiers.modified()
                    {
                        kb_down.update(cx, |v, cx| {
                            *v = true;
                            cx.notify();
                        });
                        if event.keystroke.key == "enter" {
                            window.prevent_default();
                        }
                    }
                })
                .on_key_up(move |event, _, cx| {
                    if matches!(event.keystroke.key.as_str(), "enter" | "space") {
                        kb_up.update(cx, |v, cx| {
                            *v = false;
                            cx.notify();
                        });
                    }
                });
        }

        if self.busy {
            el = el.child(Spinner::new().with_size(Size::XSmall).color(fg));
        } else if let Some(icon) = self.icon {
            el = el.child(icon.element(14.0).text_color(fg));
        }

        el.child(self.label)
    }
}
