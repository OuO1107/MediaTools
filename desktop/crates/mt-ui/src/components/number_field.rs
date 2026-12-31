use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, opacity, radius};
use gpui_kit::{
    App, CursorStyle, ElementId, FontWeight, InteractiveElement, IntoElement, KeyDownEvent,
    ParentElement, RenderOnce, Role, ScrollDelta, ScrollEvent, SharedString,
    StatefulInteractiveElement, Styled, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

type NumberChangeHandler = Rc<dyn Fn(&f64, &mut Window, &mut App) + 'static>;

/// 数值步进输入（支持 `-`/`+` 按钮、方向键与滚轮微调、范围夹紧与单位后缀）。
#[derive(IntoElement)]
pub struct NumberField {
    id: SharedString,
    value: f64,
    min: f64,
    max: f64,
    step: f64,
    precision: usize,
    unit: Option<SharedString>,
    zero_label: Option<SharedString>,
    disabled: bool,
    on_change: Option<NumberChangeHandler>,
}

impl NumberField {
    pub fn new(id: impl Into<SharedString>, value: f64, min: f64, max: f64, step: f64) -> Self {
        Self {
            id: id.into(),
            value,
            min,
            max: max.max(min),
            step: step.abs().max(f64::EPSILON),
            precision: 0,
            unit: None,
            zero_label: None,
            disabled: false,
            on_change: None,
        }
    }

    pub fn precision(mut self, digits: usize) -> Self {
        self.precision = digits.min(4);
        self
    }

    pub fn unit(mut self, unit: impl Into<SharedString>) -> Self {
        self.unit = Some(unit.into());
        self
    }

    pub fn zero_label(mut self, label: impl Into<SharedString>) -> Self {
        self.zero_label = Some(label.into());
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

    fn clamp_round(value: f64, min: f64, max: f64, precision: usize) -> f64 {
        let clamped = value.clamp(min, max);
        let factor = 10f64.powi(precision as i32);
        (clamped * factor).round() / factor
    }
}

impl RenderOnce for NumberField {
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
        let focused = focus_handle.is_focused(window);

        let value = Self::clamp_round(self.value, self.min, self.max, self.precision);
        let display_text = if value.abs() < 1e-9
            && let Some(zero_lbl) = &self.zero_label
        {
            zero_lbl.to_string()
        } else if self.precision == 0 {
            format!("{:.0}", value)
        } else {
            format!("{:.*}", self.precision, value)
        };

        let can_dec = interactive && value > self.min + 1e-9;
        let can_inc = interactive && value < self.max - 1e-9;

        let dec_id: SharedString = format!("{}-dec", self.id).into();
        let inc_id: SharedString = format!("{}-inc", self.id).into();

        let min = self.min;
        let max = self.max;
        let step = self.step;
        let precision = self.precision;

        let mut dec_btn = div()
            .id(ElementId::Name(dec_id.clone()))
            .test_support()
            .role(Role::Button)
            .accessibility_id(dec_id)
            .aria_label("减少")
            .flex()
            .items_center()
            .justify_center()
            .w(px(28.0))
            .h_full()
            .border_r_1()
            .border_color(tokens.border.subtle)
            .when(can_dec, |d| {
                d.cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.bg(tokens.surface.hover))
            })
            .when(!can_dec, |d| d.opacity(0.35))
            .child(Icon::Minus.element(12.0).text_color(tokens.text.secondary));

        if can_dec && let Some(cb) = self.on_change.clone() {
            dec_btn = dec_btn.on_click(move |_, window, cx| {
                let next = Self::clamp_round(value - step, min, max, precision);
                cb(&next, window, cx);
            });
        }

        let mut inc_btn = div()
            .id(ElementId::Name(inc_id.clone()))
            .test_support()
            .role(Role::Button)
            .accessibility_id(inc_id)
            .aria_label("增加")
            .flex()
            .items_center()
            .justify_center()
            .w(px(28.0))
            .h_full()
            .border_l_1()
            .border_color(tokens.border.subtle)
            .when(can_inc, |d| {
                d.cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.bg(tokens.surface.hover))
            })
            .when(!can_inc, |d| d.opacity(0.35))
            .child(Icon::Plus.element(12.0).text_color(tokens.text.secondary));

        if can_inc && let Some(cb) = self.on_change.clone() {
            inc_btn = inc_btn.on_click(move |_, window, cx| {
                let next = Self::clamp_round(value + step, min, max, precision);
                cb(&next, window, cx);
            });
        }

        let mut box_el = div()
            .id(elem_id)
            .test_support()
            .role(Role::SpinButton)
            .accessibility_id(self.id)
            .aria_value(display_text.clone())
            .flex()
            .flex_row()
            .items_center()
            .h(px(height::INPUT))
            .rounded(px(radius::CONTROL))
            .overflow_hidden()
            .bg(if focused && interactive {
                tokens.surface.card
            } else {
                tokens.surface.recessed
            })
            .border_1()
            .border_color(if focused && interactive {
                tokens.accent.base
            } else {
                tokens.border.normal
            })
            .when(interactive, |d| d.track_focus(&focus_handle))
            .when(!interactive, |d| d.opacity(opacity::DISABLED_INPUT));

        if interactive && let Some(cb) = self.on_change.clone() {
            let cb_wheel = cb.clone();
            box_el = box_el
                .on_key_down(move |ev: &KeyDownEvent, window, cx| {
                    let delta = match ev.keystroke.key.as_str() {
                        "up" | "right" => Some(step),
                        "down" | "left" => Some(-step),
                        "pageup" => Some(step * 10.0),
                        "pagedown" => Some(-step * 10.0),
                        _ => None,
                    };
                    if let Some(d) = delta {
                        let next = Self::clamp_round(value + d, min, max, precision);
                        if (next - value).abs() > 1e-9 {
                            cb(&next, window, cx);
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
                        let next = Self::clamp_round(value + dir * step, min, max, precision);
                        if (next - value).abs() > 1e-9 {
                            cb_wheel(&next, window, cx);
                        }
                    }
                });
        }

        let center = div()
            .flex_1()
            .min_w(px(48.0))
            .h_full()
            .px(px(8.0))
            .flex()
            .flex_row()
            .items_center()
            .justify_center()
            .gap(px(4.0))
            .child(
                div()
                    .text_size(px(font_size::BODY))
                    .font_weight(FontWeight::MEDIUM)
                    .line_height(px(height::INPUT))
                    .text_color(tokens.text.primary)
                    .child(display_text),
            )
            .when_some(self.unit, |d, u| {
                d.child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child(u),
                )
            });

        box_el.child(dec_btn).child(center).child(inc_btn)
    }
}
