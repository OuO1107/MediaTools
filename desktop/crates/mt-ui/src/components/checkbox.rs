use crate::theme::ActiveTokens;
use crate::tokens::font_size;
use gpui_kit::component::Disableable as _;
use gpui_kit::component::checkbox::Checkbox as KitCheckbox;
use gpui_kit::{
    App, ElementId, IntoElement, RenderOnce, SharedString, StatefulInteractiveElement as _, Styled,
    Window, px,
};
use std::rc::Rc;

type ChangeHandler = Rc<dyn Fn(&bool, &mut Window, &mut App) + 'static>;

#[derive(IntoElement)]
pub struct Checkbox {
    id: SharedString,
    checked: bool,
    label: SharedString,
    disabled: bool,
    on_change: Option<ChangeHandler>,
}

impl Checkbox {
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

impl RenderOnce for Checkbox {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let mut cb = KitCheckbox::new(ElementId::Name(self.id.clone()))
            .accessibility_id(self.id)
            .label(self.label.clone())
            .accessibility_label(self.label)
            .checked(self.checked)
            .disabled(self.disabled)
            .text_size(px(font_size::BODY))
            .text_color(tokens.text.primary);

        if !self.disabled
            && let Some(handler) = self.on_change
        {
            cb = cb.on_change(move |next, window, cx| handler(next, window, cx));
        }

        cb
    }
}
