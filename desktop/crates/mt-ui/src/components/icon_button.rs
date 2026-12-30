use crate::icons::Icon;
use crate::motion::apply_button_press;
use crate::theme::ActiveTokens;
use crate::tokens::{height, opacity, radius};
use gpui_kit::component::spinner::Spinner;
use gpui_kit::component::tooltip::Tooltip;
use gpui_kit::component::{Sizable as _, Size};
use gpui_kit::{
    App, ClickEvent, CursorStyle, ElementId, InteractiveElement, IntoElement, KeyDownEvent,
    ParentElement, RenderOnce, Role, SharedString, StatefulInteractiveElement, Styled,
    TestSupportExt as _, Window, div, prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

type ClickHandler = Rc<dyn Fn(&ClickEvent, &mut Window, &mut App) + 'static>;

/// 紧凑图标按钮（28×28，圆角 7，图标 14；tooltip 必填并兼作无障碍名）。
#[derive(IntoElement)]
pub struct IconButton {
    id: SharedString,
    icon: Icon,
    tooltip: SharedString,
    ghost: bool,
    disabled: bool,
    busy: bool,
    on_click: Option<ClickHandler>,
}

impl IconButton {
    pub fn new(id: impl Into<SharedString>, icon: Icon, tooltip: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            icon,
            tooltip: tooltip.into(),
            ghost: false,
            disabled: false,
            busy: false,
            on_click: None,
        }
    }

    pub fn ghost(mut self) -> Self {
        self.ghost = true;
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

    pub fn on_click(
        mut self,
        handler: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_click = Some(Rc::new(handler));
        self
    }
}

impl RenderOnce for IconButton {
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

        let (bg, hover_bg, pressed_bg, fg, border_color) = if self.ghost {
            (
                tokens.surface.hover.opacity(0.0).into(),
                tokens.surface.hover.into(),
                tokens.surface.pressed.into(),
                tokens.text.secondary,
                None,
            )
        } else {
            (
                tokens.control.button.to_background(),
                tokens.control.button_hover.to_background(),
                tokens.control.button_pressed.to_background(),
                tokens.text.primary,
                Some(tokens.border.strong),
            )
        };

        let tooltip_text = self.tooltip.clone();
        let mut el = div()
            .id(elem_id)
            .test_support()
            .role(Role::Button)
            .accessibility_id(self.id.clone())
            .aria_label(self.tooltip.clone())
            .flex()
            .items_center()
            .justify_center()
            .size(px(height::COMPACT))
            .rounded(px(radius::COMPACT))
            .bg(bg)
            .text_color(fg)
            .tooltip(move |window, cx| Tooltip::new(tooltip_text.clone()).build(window, cx))
            .when_some(border_color, |d, bc| d.border_1().border_color(bc))
            .when(interactive, |d| {
                d.track_focus(&focus_handle)
                    .cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.bg(hover_bg))
                    .focus_visible(move |s| s.border_2().border_color(tokens.accent.base))
            })
            .when(!interactive, |d| {
                d.opacity(opacity::DISABLED_SECONDARY)
                    .cursor(CursorStyle::Arrow)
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
            el.child(Spinner::new().with_size(Size::XSmall).color(fg))
        } else {
            el.child(self.icon.element(14.0).text_color(fg))
        }
    }
}
