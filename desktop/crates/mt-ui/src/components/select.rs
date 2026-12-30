use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, radius};
use gpui_kit::component::select::{Select as KitSelect, SelectDelegate, SelectItem, SelectState};
use gpui_kit::{
    App, ElementId, Entity, InteractiveElement, IntoElement, ParentElement, RenderOnce,
    SharedString, Styled, Window, div, px,
};

pub use gpui_kit::component::IndexPath;
pub use gpui_kit::component::select::{SearchableVec, SelectEvent};

/// 下拉选择（高 32，圆角 8；对外隐藏 `gpui_kit::component::select` 细节）。
#[derive(IntoElement)]
pub struct Select<D: SelectDelegate + 'static>
where
    <D::Item as SelectItem>::Value: PartialEq + Clone,
{
    id: SharedString,
    state: Entity<SelectState<D>>,
    placeholder: Option<SharedString>,
    empty_text: SharedString,
    disabled: bool,
}

impl<D: SelectDelegate + 'static> Select<D>
where
    <D::Item as SelectItem>::Value: PartialEq + Clone,
{
    pub fn new(id: impl Into<SharedString>, state: &Entity<SelectState<D>>) -> Self {
        Self {
            id: id.into(),
            state: state.clone(),
            placeholder: None,
            empty_text: "暂无可选项".into(),
            disabled: false,
        }
    }

    pub fn placeholder(mut self, text: impl Into<SharedString>) -> Self {
        self.placeholder = Some(text.into());
        self
    }

    pub fn empty_text(mut self, text: impl Into<SharedString>) -> Self {
        self.empty_text = text.into();
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }
}

impl<D: SelectDelegate + 'static> RenderOnce for Select<D>
where
    <D::Item as SelectItem>::Value: PartialEq + Clone,
{
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let empty_text = self.empty_text;
        let mut select = KitSelect::new(&self.state)
            .accessibility_id(self.id.clone())
            .disabled(self.disabled)
            .h(px(height::INPUT))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.card)
            .border_1()
            .border_color(tokens.border.normal)
            .text_size(px(font_size::BODY))
            .text_color(tokens.text.primary)
            .empty(move |_, _| {
                div()
                    .py(px(12.0))
                    .px(px(10.0))
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.tertiary)
                    .child(empty_text.clone())
            });

        if let Some(ph) = self.placeholder {
            select = select.placeholder(ph);
        }

        div().id(ElementId::Name(self.id)).w_full().child(select)
    }
}
