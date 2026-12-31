use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius, space};
use gpui_kit::{
    AnyElement, App, ClickEvent, CursorStyle, ElementId, ExternalPaths, FontWeight,
    InteractiveElement, IntoElement, ParentElement, RenderOnce, Role, SharedString,
    StatefulInteractiveElement, Styled, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use std::path::PathBuf;
use std::rc::Rc;

type DropPathsHandler = Rc<dyn Fn(&Vec<PathBuf>, &mut Window, &mut App) + 'static>;
type ClickHandler = Rc<dyn Fn(&ClickEvent, &mut Window, &mut App) + 'static>;

/// 外部文件/文件夹拖放区（支持 `ExternalPaths` 拖入高亮、点击浏览与紧凑收起形态）。
#[derive(IntoElement)]
pub struct DropZone {
    id: SharedString,
    icon: Icon,
    title: SharedString,
    hint: SharedString,
    compact: bool,
    disabled: bool,
    actions: Vec<AnyElement>,
    on_drop_paths: Option<DropPathsHandler>,
    on_click: Option<ClickHandler>,
}

impl DropZone {
    pub fn new(
        id: impl Into<SharedString>,
        icon: Icon,
        title: impl Into<SharedString>,
        hint: impl Into<SharedString>,
    ) -> Self {
        Self {
            id: id.into(),
            icon,
            title: title.into(),
            hint: hint.into(),
            compact: false,
            disabled: false,
            actions: Vec::new(),
            on_drop_paths: None,
            on_click: None,
        }
    }

    pub fn compact(mut self, compact: bool) -> Self {
        self.compact = compact;
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn action(mut self, element: impl IntoElement) -> Self {
        self.actions.push(element.into_any_element());
        self
    }

    pub fn actions(mut self, elements: impl IntoIterator<Item = AnyElement>) -> Self {
        self.actions.extend(elements);
        self
    }

    pub fn on_drop_paths(
        mut self,
        handler: impl Fn(&Vec<PathBuf>, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_drop_paths = Some(Rc::new(handler));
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

impl RenderOnce for DropZone {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let interactive = !self.disabled;
        let elem_id = ElementId::Name(self.id.clone());

        let mut container = div()
            .id(elem_id)
            .test_support()
            .role(Role::Region)
            .accessibility_id(self.id)
            .aria_label(self.title.clone())
            .w_full()
            .rounded(px(radius::CARD))
            .bg(tokens.surface.inset)
            .border_1()
            .border_color(tokens.border.media_empty)
            .when(self.compact, |d| {
                d.flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .justify_between()
                    .gap(px(space::SM))
                    .px(px(space::MD))
                    .py(px(12.0))
            })
            .when(!self.compact, |d| {
                d.flex()
                    .flex_col()
                    .items_center()
                    .justify_center()
                    .gap(px(10.0))
                    .px(px(space::LG))
                    .py(px(28.0))
            })
            .when(interactive, |d| {
                d.hover(move |s| s.border_color(tokens.border.strong).bg(tokens.surface.card))
                    .drag_over::<ExternalPaths>(move |s, _, _, _| {
                        s.border_2()
                            .border_color(tokens.accent.base)
                            .bg(tokens.accent.subtle)
                    })
            })
            .when(interactive && self.on_click.is_some(), |d| {
                d.cursor(CursorStyle::PointingHand)
            })
            .when(self.disabled, |d| d.opacity(0.45));

        if interactive {
            if let Some(on_drop) = self.on_drop_paths {
                container = container.on_drop(move |paths: &ExternalPaths, window, cx| {
                    let list = paths.paths().to_vec();
                    on_drop(&list, window, cx);
                });
            }
            if let Some(on_click) = self.on_click {
                container = container.on_click(move |ev, window, cx| on_click(ev, window, cx));
            }
        }

        let icon_box_size = if self.compact { 32.0 } else { 44.0 };
        let icon_px = if self.compact { 16.0 } else { 20.0 };
        let icon_box = div()
            .flex()
            .items_center()
            .justify_center()
            .flex_shrink_0()
            .w(px(icon_box_size))
            .h(px(icon_box_size))
            .rounded(px(if self.compact {
                radius::CONTROL
            } else {
                radius::CARD
            }))
            .bg(tokens.surface.card)
            .border_1()
            .border_color(tokens.border.normal)
            .child(self.icon.element(icon_px).text_color(tokens.text.secondary));

        let text_col = div()
            .flex()
            .flex_col()
            .gap(px(2.0))
            .when(!self.compact, |d| d.items_center())
            .child(
                div()
                    .text_size(px(if self.compact {
                        font_size::BODY
                    } else {
                        font_size::CARD_TITLE
                    }))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(tokens.text.primary)
                    .child(self.title),
            )
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.tertiary)
                    .child(self.hint),
            );

        if self.compact {
            container = container.child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(10.0))
                    .min_w_0()
                    .child(icon_box)
                    .child(text_col),
            );
            if !self.actions.is_empty() {
                container = container.child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(space::SM))
                        .children(self.actions),
                );
            }
        } else {
            container = container.child(icon_box).child(text_col);
            if !self.actions.is_empty() {
                container = container.child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .justify_center()
                        .gap(px(space::SM))
                        .pt(px(4.0))
                        .children(self.actions),
                );
            }
        }

        container
    }
}
