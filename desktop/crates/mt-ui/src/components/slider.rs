use crate::theme::ActiveTokens;
use crate::tokens::{font_size, opacity, radius};
use gpui_kit::{
    App, Bounds, CursorStyle, ElementId, InteractiveElement, IntoElement, KeyDownEvent,
    MouseButton, MouseDownEvent, MouseMoveEvent, ParentElement, Pixels, RenderOnce, Role,
    ScrollDelta, ScrollEvent, SharedString, StatefulInteractiveElement, Styled,
    TestSupportExt as _, Window, canvas, div, prelude::FluentBuilder as _, px, relative,
};
use std::cell::Cell;
use std::rc::Rc;

type SliderChangeHandler = Rc<dyn Fn(&f64, &mut Window, &mut App) + 'static>;

/// T8 高对比合规滑杆（支持拖拽、点击定位、滚轮微调、双击复位与方向键调节）。
#[derive(IntoElement)]
pub struct Slider {
    id: SharedString,
    value: f64,
    min: f64,
    max: f64,
    step: f64,
    default_value: Option<f64>,
    readout: Option<SharedString>,
    disabled: bool,
    on_change: Option<SliderChangeHandler>,
}

impl Slider {
    pub fn new(id: impl Into<SharedString>, value: f64, min: f64, max: f64) -> Self {
        Self {
            id: id.into(),
            value,
            min,
            max: max.max(min + f64::EPSILON),
            step: 1.0,
            default_value: None,
            readout: None,
            disabled: false,
            on_change: None,
        }
    }

    pub fn step(mut self, step: f64) -> Self {
        self.step = step.abs().max(f64::EPSILON);
        self
    }

    pub fn default_value(mut self, value: f64) -> Self {
        self.default_value = Some(value);
        self
    }

    pub fn readout(mut self, text: impl Into<SharedString>) -> Self {
        self.readout = Some(text.into());
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn on_change(mut self, handler: impl Fn(&f64, &mut Window, &mut App) + 'static) -> Self {
        self.on_change = Some(Rc::new(handler));
        self
    }

    fn quantize(raw: f64, min: f64, max: f64, step: f64) -> f64 {
        let clamped = raw.clamp(min, max);
        let steps = ((clamped - min) / step).round();
        (min + steps * step).clamp(min, max)
    }

    fn value_from_x(x: Pixels, bounds: Bounds<Pixels>, min: f64, max: f64, step: f64) -> f64 {
        let w = f32::from(bounds.size.width).max(1.0);
        let ratio = ((f32::from(x) - f32::from(bounds.left())) / w).clamp(0.0, 1.0) as f64;
        Self::quantize(min + ratio * (max - min), min, max, step)
    }
}

impl RenderOnce for Slider {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let interactive = !self.disabled;
        let elem_id = ElementId::Name(self.id.clone());

        let focus_handle = window
            .use_keyed_state(
                ElementId::NamedChild(elem_id.clone().into(), "focus".into()),
                cx,
                |_, cx| cx.focus_handle().tab_stop(true),
            )
            .read(cx)
            .clone();
        let track_bounds_cell = window
            .use_keyed_state(
                ElementId::NamedChild(elem_id.clone().into(), "bounds".into()),
                cx,
                |_, _| Rc::new(Cell::new(Bounds::<Pixels>::default())),
            )
            .read(cx)
            .clone();
        let dragging_state = window.use_keyed_state(
            ElementId::NamedChild(elem_id.clone().into(), "dragging".into()),
            cx,
            |_, _| false,
        );
        let dragging = *dragging_state.read(cx);

        let value = Self::quantize(self.value, self.min, self.max, self.step);
        let ratio = ((value - self.min) / (self.max - self.min)).clamp(0.0, 1.0) as f32;
        let min = self.min;
        let max = self.max;
        let step = self.step;
        let default_val = self.default_value;

        let bounds_writer = track_bounds_cell.clone();
        let bounds_probe = canvas(
            move |bounds, _, _| {
                bounds_writer.set(bounds);
            },
            |_, _, _, _| {},
        )
        .absolute()
        .inset_0();

        let thumb_color = if dragging {
            tokens.slider.thumb_hover
        } else {
            tokens.slider.thumb
        };
        let fill_color = if dragging {
            tokens.slider.fill_hover
        } else {
            tokens.slider.fill
        };

        let mut track_area = div()
            .id(elem_id)
            .test_support()
            .role(Role::Slider)
            .accessibility_id(self.id)
            .aria_value(format!("{value}"))
            .relative()
            .flex_1()
            .h(px(24.0))
            .flex()
            .items_center()
            .when(interactive, |d| {
                d.track_focus(&focus_handle)
                    .cursor(CursorStyle::PointingHand)
                    .focus_visible(move |s| {
                        s.rounded(px(radius::TAG))
                            .border_1()
                            .border_color(tokens.accent.base)
                    })
            })
            .when(!interactive, |d| d.opacity(opacity::DISABLED_INPUT))
            .child(bounds_probe)
            // 轨道底槽（T8 高对比使用 WindowText）
            .child(
                div()
                    .relative()
                    .w_full()
                    .h(px(4.0))
                    .rounded(px(radius::FULL))
                    .bg(tokens.slider.track)
                    .child(
                        div()
                            .h_full()
                            .w(relative(ratio))
                            .rounded(px(radius::FULL))
                            .bg(fill_color),
                    ),
            )
            // 旋钮圆点（T8 高对比使用 Highlight）
            .child(
                div()
                    .absolute()
                    .left(relative(ratio))
                    .ml(px(-7.0))
                    .w(px(14.0))
                    .h(px(14.0))
                    .rounded(px(radius::FULL))
                    .bg(thumb_color)
                    .border_2()
                    .border_color(tokens.surface.card),
            );

        if interactive && let Some(cb) = self.on_change.clone() {
            let bounds_down = track_bounds_cell.clone();
            let drag_down = dragging_state.clone();
            let cb_down = cb.clone();

            let bounds_move = track_bounds_cell.clone();
            let drag_move = dragging_state.clone();
            let cb_move = cb.clone();

            let drag_up = dragging_state.clone();
            let cb_key = cb.clone();
            let cb_wheel = cb;

            track_area = track_area
                .on_mouse_down(MouseButton::Left, move |ev: &MouseDownEvent, window, cx| {
                    if ev.click_count >= 2
                        && let Some(def) = default_val
                    {
                        let next = Self::quantize(def, min, max, step);
                        cb_down(&next, window, cx);
                        return;
                    }
                    drag_down.update(cx, |d, _| *d = true);
                    let next = Self::value_from_x(ev.position.x, bounds_down.get(), min, max, step);
                    cb_down(&next, window, cx);
                })
                .on_mouse_move(move |ev: &MouseMoveEvent, window, cx| {
                    if *drag_move.read(cx) && ev.pressed_button == Some(MouseButton::Left) {
                        let next =
                            Self::value_from_x(ev.position.x, bounds_move.get(), min, max, step);
                        if (next - value).abs() > 1e-9 {
                            cb_move(&next, window, cx);
                        }
                    } else if *drag_move.read(cx) && ev.pressed_button.is_none() {
                        drag_move.update(cx, |d, _| *d = false);
                    }
                })
                .on_mouse_up(MouseButton::Left, move |_, _, cx| {
                    drag_up.update(cx, |d, _| *d = false);
                })
                .on_key_down(move |ev: &KeyDownEvent, window, cx| {
                    let delta = match ev.keystroke.key.as_str() {
                        "right" | "up" => Some(step),
                        "left" | "down" => Some(-step),
                        "home" => Some(min - value),
                        "end" => Some(max - value),
                        _ => None,
                    };
                    if let Some(d) = delta {
                        let next = Self::quantize(value + d, min, max, step);
                        if (next - value).abs() > 1e-9 {
                            cb_key(&next, window, cx);
                        }
                    }
                })
                .on_scroll(move |ev: &ScrollEvent, window, cx| {
                    let dy = match ev.delta {
                        ScrollDelta::Lines(pt) | ScrollDelta::Pages(pt) => pt.y,
                        ScrollDelta::Pixels(pt) => f32::from(pt.y),
                    };
                    if dy.abs() > 0.01 {
                        let dir = if dy > 0.0 { 1.0 } else { -1.0 };
                        let next = Self::quantize(value + dir * step, min, max, step);
                        if (next - value).abs() > 1e-9 {
                            cb_wheel(&next, window, cx);
                        }
                    }
                });
        }

        div()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(10.0))
            .w_full()
            .child(track_area)
            .when_some(self.readout, |d, text| {
                d.child(
                    div()
                        .min_w(px(44.0))
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(text),
                )
            })
    }
}
