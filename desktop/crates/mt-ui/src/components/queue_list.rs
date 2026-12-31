use crate::theme::ActiveTokens;
use crate::tokens::{radius, space};
use gpui_kit::{
    AnyElement, App, ElementId, InteractiveElement, IntoElement, ParentElement, RenderOnce,
    SharedString, StatefulInteractiveElement, Styled, TestSupportExt as _, UniformListScrollHandle,
    Window, div, prelude::FluentBuilder as _, px, uniform_list,
};
use std::ops::Range;
use std::rc::Rc;

type RowRenderer = Rc<dyn Fn(usize, &mut Window, &mut App) -> AnyElement + 'static>;

/// 虚拟化等高队列列表（封装 `uniform_list`，适合大批量任务队列和历史记录）。
#[derive(IntoElement)]
pub struct QueueList {
    id: SharedString,
    item_count: usize,
    row_height: f32,
    height_px: f32,
    scroll_handle: Option<UniformListScrollHandle>,
    empty_state: Option<AnyElement>,
    render_row: RowRenderer,
}

impl QueueList {
    pub fn new(
        id: impl Into<SharedString>,
        item_count: usize,
        row_height: f32,
        render_row: impl Fn(usize, &mut Window, &mut App) -> AnyElement + 'static,
    ) -> Self {
        Self {
            id: id.into(),
            item_count,
            row_height: row_height.max(24.0),
            height_px: 360.0,
            scroll_handle: None,
            empty_state: None,
            render_row: Rc::new(render_row),
        }
    }

    pub fn height(mut self, height_px: f32) -> Self {
        self.height_px = height_px.max(self.row_height);
        self
    }

    pub fn scroll_handle(mut self, handle: UniformListScrollHandle) -> Self {
        self.scroll_handle = Some(handle);
        self
    }

    pub fn empty(mut self, element: impl IntoElement) -> Self {
        self.empty_state = Some(element.into_any_element());
        self
    }
}

impl RenderOnce for QueueList {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let container_id = ElementId::Name(self.id.clone());

        if self.item_count == 0 {
            return div()
                .id(container_id)
                .test_support()
                .accessibility_id(self.id)
                .w_full()
                .rounded(px(radius::CARD))
                .bg(tokens.surface.card)
                .border_1()
                .border_color(tokens.border.normal)
                .p(px(space::MD))
                .when_some(self.empty_state, |d, empty| d.child(empty));
        }

        let row_h = self.row_height;
        let renderer = self.render_row.clone();
        let list_id: SharedString = format!("{}-list", self.id).into();
        let mut list = uniform_list(
            ElementId::Name(list_id),
            self.item_count,
            move |range: Range<usize>, window, cx| {
                range
                    .map(|idx| {
                        div()
                            .w_full()
                            .h(px(row_h))
                            .flex()
                            .items_center()
                            .child(renderer(idx, window, cx))
                    })
                    .collect::<Vec<_>>()
            },
        )
        .w_full()
        .h(px(self.height_px));

        if let Some(handle) = self.scroll_handle {
            list = list.track_scroll(&handle);
        }

        div()
            .id(container_id)
            .test_support()
            .accessibility_id(self.id)
            .w_full()
            .overflow_hidden()
            .rounded(px(radius::CARD))
            .bg(tokens.surface.card)
            .border_1()
            .border_color(tokens.border.normal)
            .child(list)
    }
}
