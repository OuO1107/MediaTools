use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, radius};
use gpui_kit::{
    AnyElement, App, CursorStyle, ElementId, FontWeight, InteractiveElement, IntoElement,
    ParentElement, RenderOnce, Role, SharedString, StatefulInteractiveElement, Styled,
    TestSupportExt as _, Window, div, prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

type ToggleHandler = Rc<dyn Fn(&bool, &mut Window, &mut App) + 'static>;

/// 折叠区块（对应 StudioExpanderStyle：头高 36，圆角 8，卡片底 + 1px 描边）。
#[derive(IntoElement)]
pub struct Disclosure {
    id: SharedString,
    title: SharedString,
    open: bool,
    disabled: bool,
    on_toggle: Option<ToggleHandler>,
    children: Vec<AnyElement>,
}

impl Disclosure {
    pub fn new(id: impl Into<SharedString>, title: impl Into<SharedString>, open: bool) -> Self {
        Self {
            id: id.into(),
            title: title.into(),
            open,
            disabled: false,
            on_toggle: None,
            children: Vec::new(),
        }
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn on_toggle(mut self, handler: impl Fn(&bool, &mut Window, &mut App) + 'static) -> Self {
        self.on_toggle = Some(Rc::new(handler));
        self
    }
}

impl ParentElement for Disclosure {
    fn extend(&mut self, elements: impl IntoIterator<Item = AnyElement>) {
        self.children.extend(elements);
    }
}

impl RenderOnce for Disclosure {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let next_open = !self.open;
        let chevron = if self.open {
            Icon::ChevronDown
        } else {
            Icon::ChevronRight
        };

        let mut header = div()
            .id(ElementId::Name(self.id.clone()))
            .test_support()
            .role(Role::Button)
            .accessibility_id(self.id.clone())
            .aria_label(self.title.clone())
            .flex()
            .flex_row()
            .items_center()
            .justify_between()
            .w_full()
            .h(px(height::DISCLOSURE))
            .pl(px(12.0))
            .pr(px(8.0))
            .rounded(px(radius::CONTROL))
            .when(!self.disabled, |d| {
                d.cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.bg(tokens.surface.hover))
            })
            .child(
                div()
                    .text_size(px(font_size::BUTTON))
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(tokens.text.primary)
                    .child(self.title),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_center()
                    .size(px(28.0))
                    .child(chevron.element(14.0).text_color(tokens.text.secondary)),
            );

        if !self.disabled
            && let Some(handler) = self.on_toggle
        {
            header = header.on_click(move |_, window, cx| handler(&next_open, window, cx));
        }

        div()
            .flex()
            .flex_col()
            .w_full()
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.card)
            .border_1()
            .border_color(tokens.border.normal)
            .child(header)
            .when(self.open && !self.children.is_empty(), |d| {
                d.child(
                    div()
                        .border_t_1()
                        .border_color(tokens.border.subtle)
                        .p(px(12.0))
                        .flex()
                        .flex_col()
                        .gap(px(8.0))
                        .children(self.children),
                )
            })
    }
}
