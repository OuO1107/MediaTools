use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius, space};
use gpui_kit::{
    AnyElement, App, ClickEvent, CursorStyle, ElementId, InteractiveElement, IntoElement,
    ObjectFit, ParentElement, RenderImage, RenderOnce, Role, SharedString,
    StatefulInteractiveElement, Styled, StyledImage as _, TestSupportExt as _, Window, div, img,
    prelude::FluentBuilder as _, px,
};
use std::rc::Rc;
use std::sync::Arc;

type CardClickHandler = Rc<dyn Fn(&ClickEvent, &mut Window, &mut App) + 'static>;

/// 响应式换行媒体网格容器（供媒体解析结果栅格与素材整理卡片网格共用）。
#[derive(IntoElement)]
pub struct MediaGrid {
    id: SharedString,
    gap_px: f32,
    children: Vec<AnyElement>,
}

impl MediaGrid {
    pub fn new(id: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            gap_px: space::MD,
            children: Vec::new(),
        }
    }

    pub fn gap(mut self, gap_px: f32) -> Self {
        self.gap_px = gap_px.max(0.0);
        self
    }

    pub fn child(mut self, item: impl IntoElement) -> Self {
        self.children.push(item.into_any_element());
        self
    }

    pub fn children<I, E>(mut self, items: I) -> Self
    where
        I: IntoIterator<Item = E>,
        E: IntoElement,
    {
        self.children
            .extend(items.into_iter().map(IntoElement::into_any_element));
        self
    }
}

impl RenderOnce for MediaGrid {
    fn render(self, _window: &mut Window, _cx: &mut App) -> impl IntoElement {
        div()
            .id(ElementId::Name(self.id.clone()))
            .test_support()
            .role(Role::List)
            .accessibility_id(self.id)
            .w_full()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_start()
            .gap(px(self.gap_px))
            .children(self.children)
    }
}

/// 媒体网格单张卡片：支持比例自适应缩略图区、选中高亮、角标与底部元数据槽。
#[derive(IntoElement)]
pub struct MediaGridCard {
    id: SharedString,
    width_px: f32,
    media_height_px: f32,
    selected: bool,
    thumbnail: Option<Arc<RenderImage>>,
    placeholder: Option<AnyElement>,
    top_left_badge: Option<AnyElement>,
    top_right_badge: Option<AnyElement>,
    title: SharedString,
    subtitle: Option<SharedString>,
    footer: Option<AnyElement>,
    on_click: Option<CardClickHandler>,
}

impl MediaGridCard {
    pub fn new(id: impl Into<SharedString>, title: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            width_px: 196.0,
            media_height_px: 132.0,
            selected: false,
            thumbnail: None,
            placeholder: None,
            top_left_badge: None,
            top_right_badge: None,
            title: title.into(),
            subtitle: None,
            footer: None,
            on_click: None,
        }
    }

    pub fn width(mut self, width_px: f32) -> Self {
        self.width_px = width_px.max(96.0);
        self
    }

    pub fn media_height(mut self, height_px: f32) -> Self {
        self.media_height_px = height_px.max(64.0);
        self
    }

    pub fn selected(mut self, selected: bool) -> Self {
        self.selected = selected;
        self
    }

    pub fn thumbnail(mut self, image: Option<Arc<RenderImage>>) -> Self {
        self.thumbnail = image;
        self
    }

    pub fn placeholder(mut self, element: impl IntoElement) -> Self {
        self.placeholder = Some(element.into_any_element());
        self
    }

    pub fn top_left_badge(mut self, badge: impl IntoElement) -> Self {
        self.top_left_badge = Some(badge.into_any_element());
        self
    }

    pub fn top_right_badge(mut self, badge: impl IntoElement) -> Self {
        self.top_right_badge = Some(badge.into_any_element());
        self
    }

    pub fn subtitle(mut self, subtitle: impl Into<SharedString>) -> Self {
        self.subtitle = Some(subtitle.into());
        self
    }

    pub fn footer(mut self, footer: impl IntoElement) -> Self {
        self.footer = Some(footer.into_any_element());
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

impl RenderOnce for MediaGridCard {
    fn render(self, _window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let border_color = if self.selected {
            tokens.accent.base
        } else {
            tokens.border.normal
        };
        let bg_color = if self.selected {
            tokens.accent.subtle
        } else {
            tokens.surface.card
        };

        let mut media_box = div()
            .relative()
            .w_full()
            .h(px(self.media_height_px))
            .overflow_hidden()
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.recessed)
            .flex()
            .items_center()
            .justify_center();

        if let Some(thumb) = self.thumbnail {
            media_box = media_box.child(img(thumb).size_full().object_fit(ObjectFit::Cover));
        } else if let Some(placeholder) = self.placeholder {
            media_box = media_box.child(placeholder);
        }

        if let Some(tl) = self.top_left_badge {
            media_box = media_box.child(div().absolute().left(px(6.0)).top(px(6.0)).child(tl));
        }
        if let Some(tr) = self.top_right_badge {
            media_box = media_box.child(div().absolute().right(px(6.0)).top(px(6.0)).child(tr));
        }

        let mut card = div()
            .id(ElementId::Name(self.id.clone()))
            .test_support()
            .role(Role::ListItem)
            .accessibility_id(self.id)
            .w(px(self.width_px))
            .p(px(space::SM))
            .rounded(px(radius::CARD))
            .bg(bg_color)
            .border_1()
            .border_color(border_color)
            .flex()
            .flex_col()
            .gap(px(space::XS))
            .when(self.on_click.is_some(), |d| {
                d.cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.border_color(tokens.border.strong))
            })
            .child(media_box)
            .child(
                div()
                    .w_full()
                    .truncate()
                    .text_size(px(font_size::BODY))
                    .text_color(tokens.text.primary)
                    .child(self.title),
            )
            .when_some(self.subtitle, |d, sub| {
                d.child(
                    div()
                        .w_full()
                        .truncate()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child(sub),
                )
            })
            .when_some(self.footer, |d, foot| d.child(foot));

        if let Some(on_click) = self.on_click {
            card = card.on_click(move |ev, window, cx| on_click(ev, window, cx));
        }

        card
    }
}
