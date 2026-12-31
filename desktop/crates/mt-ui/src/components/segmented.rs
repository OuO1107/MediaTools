use crate::motion::selection_spring;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, opacity, radius};
use gpui_kit::base::spring;
use gpui_kit::{
    App, CursorStyle, ElementId, FontWeight, InteractiveElement, IntoElement, ParentElement,
    RenderOnce, Role, SharedString, StatefulInteractiveElement, Styled, TestSupportExt as _,
    Window, div, prelude::FluentBuilder as _, px, relative,
};
use std::rc::Rc;

type ChangeHandler = Rc<dyn Fn(&usize, &mut Window, &mut App) + 'static>;

/// 分段选择器（槽圆角 8、内边距 2；项高 26、圆角 6；药丸用 `selection` 弹簧滑动）。
#[derive(IntoElement)]
pub struct Segmented {
    id: SharedString,
    items: Vec<SharedString>,
    item_ids: Option<Vec<SharedString>>,
    selected: usize,
    disabled: bool,
    on_change: Option<ChangeHandler>,
}

impl Segmented {
    pub fn new(
        id: impl Into<SharedString>,
        items: impl IntoIterator<Item = impl Into<SharedString>>,
        selected: usize,
    ) -> Self {
        Self {
            id: id.into(),
            items: items.into_iter().map(Into::into).collect(),
            item_ids: None,
            selected,
            disabled: false,
            on_change: None,
        }
    }

    /// 为每一项指定显式自动化 ID（顺序与 items 一致，数量不符时忽略并回落 `{id}-{ix}`）。
    pub fn item_ids(mut self, ids: impl IntoIterator<Item = impl Into<SharedString>>) -> Self {
        self.item_ids = Some(ids.into_iter().map(Into::into).collect());
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }

    pub fn on_change(mut self, handler: impl Fn(&usize, &mut Window, &mut App) + 'static) -> Self {
        self.on_change = Some(Rc::new(handler));
        self
    }
}

impl RenderOnce for Segmented {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let count = self.items.len();
        let selected = if count == 0 {
            0
        } else {
            self.selected.min(count - 1)
        };
        let reduce_motion = cx.reduce_motion();

        let elem_id = ElementId::Name(self.id.clone());
        let animated_pos = if count > 0 {
            let target = selected as f32;
            let s = if reduce_motion {
                selection_spring().with_travel(false)
            } else {
                selection_spring().with_epsilon(0.005)
            };
            spring((elem_id.clone(), "pill"), target, s, window, cx)
        } else {
            0.0
        };

        let disabled = self.disabled;
        let on_change = self.on_change.clone();

        let mut track = div()
            .id(elem_id)
            .test_support()
            .role(Role::TabList)
            .accessibility_id(self.id.clone())
            .relative()
            .flex()
            .flex_row()
            .items_center()
            .p(px(2.0))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.recessed)
            .border_1()
            .border_color(tokens.border.normal)
            .when(disabled, |d| d.opacity(opacity::DISABLED_SECONDARY));

        if count > 0 {
            let fraction = 1.0 / count as f32;
            // 滑动药丸衬在各分段项下方，不截断鼠标事件。
            let pill = div()
                .absolute()
                .top(px(2.0))
                .bottom(px(2.0))
                .left(relative(
                    (animated_pos * fraction).clamp(0.0, 1.0 - fraction),
                ))
                .w(relative(fraction))
                .px(px(2.0))
                .child(
                    div()
                        .size_full()
                        .rounded(px(radius::TAG))
                        .bg(tokens.control.segment_active.to_background())
                        .border_1()
                        .border_color(tokens.border.strong),
                );
            track = track.child(pill);
        }

        let explicit_ids = self.item_ids.filter(|ids| ids.len() == count && count > 0);
        for (ix, label) in self.items.into_iter().enumerate() {
            let is_selected = ix == selected;
            let item_id: SharedString = explicit_ids
                .as_ref()
                .and_then(|ids| ids.get(ix).cloned())
                .unwrap_or_else(|| format!("{}-{}", self.id, ix).into());
            let handler = on_change.clone();
            let mut item = div()
                .id(ElementId::Name(item_id.clone()))
                .test_support()
                .role(Role::Tab)
                .accessibility_id(item_id)
                .aria_label(label.clone())
                .relative()
                .flex_1()
                .flex()
                .items_center()
                .justify_center()
                .h(px(height::SEGMENT))
                .px(px(11.0))
                .rounded(px(radius::TAG))
                .whitespace_nowrap()
                .text_size(px(font_size::COMPACT))
                .line_height(px(height::SEGMENT))
                .font_weight(FontWeight::MEDIUM)
                .text_color(if is_selected {
                    tokens.text.primary
                } else {
                    tokens.text.secondary
                })
                .when(!disabled && !is_selected, |d| {
                    d.cursor(CursorStyle::PointingHand)
                        .hover(move |s| s.bg(tokens.surface.hover).text_color(tokens.text.primary))
                })
                .when(!disabled && is_selected, |d| {
                    d.cursor(CursorStyle::PointingHand)
                })
                .child(label);

            if !disabled && let Some(h) = handler {
                item = item.on_click(move |_, window, cx| {
                    if !is_selected {
                        h(&ix, window, cx);
                    }
                });
            }

            track = track.child(item);
        }

        track
    }
}
