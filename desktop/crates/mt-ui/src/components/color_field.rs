use crate::components::text_field::TextField;
use crate::theme::ActiveTokens;
use crate::tokens::{ACCENT_PRESETS, ColorPreset, parse_hex_rgb, radius, rgb_hex, space};
use gpui_kit::component::input::InputState;
use gpui_kit::{
    App, CursorStyle, ElementId, Entity, InteractiveElement, IntoElement, ParentElement,
    RenderOnce, Role, SharedString, StatefulInteractiveElement, Styled, TestSupportExt as _,
    Window, div, prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

type ColorSelectHandler = Rc<dyn Fn(&SharedString, &mut Window, &mut App) + 'static>;

/// 预设色块 + `#RRGGBB` 文本输入组合控件（预设色表统一来源于 `mt_ui::tokens`）。
#[derive(IntoElement)]
pub struct ColorField {
    id: SharedString,
    input: Entity<InputState>,
    current_hex: SharedString,
    presets: &'static [ColorPreset],
    error: Option<SharedString>,
    disabled: bool,
    on_pick_preset: Option<ColorSelectHandler>,
}

impl ColorField {
    pub fn new(
        id: impl Into<SharedString>,
        input: &Entity<InputState>,
        current_hex: impl Into<SharedString>,
    ) -> Self {
        Self {
            id: id.into(),
            input: input.clone(),
            current_hex: current_hex.into(),
            presets: &ACCENT_PRESETS,
            error: None,
            disabled: false,
            on_pick_preset: None,
        }
    }

    pub fn presets(mut self, presets: &'static [ColorPreset]) -> Self {
        self.presets = presets;
        self
    }

    pub fn error(mut self, err: impl Into<Option<SharedString>>) -> Self {
        self.error = err.into();
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn on_pick_preset(
        mut self,
        handler: impl Fn(&SharedString, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_pick_preset = Some(Rc::new(handler));
        self
    }
}

impl RenderOnce for ColorField {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let active_rgb = parse_hex_rgb(self.current_hex.as_ref());
        let swatch_color = active_rgb.map(rgb_hex).unwrap_or(tokens.accent.base);
        let interactive = !self.disabled;

        let mut presets_row = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(space::SM));

        for (idx, preset) in self.presets.iter().enumerate() {
            let selected = active_rgb == Some(preset.rgb);
            let swatch_id: SharedString = format!("{}-swatch-{idx}", self.id).into();
            let hex: SharedString = preset.hex.into();
            let mut btn = div()
                .id(ElementId::Name(swatch_id.clone()))
                .test_support()
                .role(Role::Button)
                .accessibility_id(swatch_id)
                .aria_label(preset.name)
                .flex()
                .items_center()
                .justify_center()
                .w(px(26.0))
                .h(px(26.0))
                .rounded(px(radius::FULL))
                .bg(rgb_hex(preset.rgb))
                .border_2()
                .border_color(if selected {
                    tokens.text.primary
                } else {
                    tokens.border.normal
                })
                .when(interactive, |d| {
                    d.cursor(CursorStyle::PointingHand)
                        .hover(move |s| s.border_color(tokens.text.primary))
                })
                .when(!interactive, |d| d.opacity(0.45));

            if interactive && let Some(cb) = self.on_pick_preset.clone() {
                btn = btn.on_click(move |_, window, cx| cb(&hex, window, cx));
            }
            presets_row = presets_row.child(btn);
        }

        let input_id: SharedString = format!("{}-input", self.id).into();
        let input_row = div()
            .flex()
            .flex_row()
            .items_start()
            .gap(px(space::SM))
            .child(
                div()
                    .mt(px(3.0))
                    .flex_shrink_0()
                    .w(px(26.0))
                    .h(px(26.0))
                    .rounded(px(radius::TAG))
                    .bg(swatch_color)
                    .border_1()
                    .border_color(tokens.border.strong),
            )
            .child(
                div().w(px(150.0)).child(
                    TextField::new(input_id, &self.input)
                        .error(self.error)
                        .disabled(self.disabled),
                ),
            );

        div()
            .id(ElementId::Name(self.id.clone()))
            .test_support()
            .accessibility_id(self.id)
            .flex()
            .flex_col()
            .gap(px(space::SM))
            .child(presets_row)
            .child(input_row)
    }
}
