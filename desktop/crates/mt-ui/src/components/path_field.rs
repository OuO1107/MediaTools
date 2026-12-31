use crate::components::button::Button;
use crate::components::icon_button::IconButton;
use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, height, opacity, radius, space};
use gpui_kit::component::tooltip::Tooltip;
use gpui_kit::{
    App, ClickEvent, ElementId, InteractiveElement, IntoElement, ParentElement, RenderOnce,
    SharedString, StatefulInteractiveElement, Styled, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use std::rc::Rc;

type ClickHandler = Rc<dyn Fn(&ClickEvent, &mut Window, &mut App) + 'static>;

/// 路径显示与选择/打开/重置复合控件（支持中间省略与完整路径悬停提示）。
#[derive(IntoElement)]
pub struct PathField {
    id: SharedString,
    path: SharedString,
    placeholder: SharedString,
    tooltip: Option<SharedString>,
    choose_id: Option<SharedString>,
    choose_label: SharedString,
    on_choose: Option<ClickHandler>,
    open_id: Option<SharedString>,
    on_open: Option<ClickHandler>,
    reset_id: Option<SharedString>,
    on_reset: Option<ClickHandler>,
    disabled: bool,
}

impl PathField {
    pub fn new(id: impl Into<SharedString>, path: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            path: path.into(),
            placeholder: "默认输出至源文件所在目录".into(),
            tooltip: None,
            choose_id: None,
            choose_label: "选择".into(),
            on_choose: None,
            open_id: None,
            on_open: None,
            reset_id: None,
            on_reset: None,
            disabled: false,
        }
    }

    pub fn placeholder(mut self, text: impl Into<SharedString>) -> Self {
        self.placeholder = text.into();
        self
    }

    pub fn tooltip(mut self, text: impl Into<SharedString>) -> Self {
        self.tooltip = Some(text.into());
        self
    }

    pub fn on_choose(
        mut self,
        button_id: impl Into<SharedString>,
        label: impl Into<SharedString>,
        handler: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.choose_id = Some(button_id.into());
        self.choose_label = label.into();
        self.on_choose = Some(Rc::new(handler));
        self
    }

    pub fn on_open(
        mut self,
        button_id: impl Into<SharedString>,
        handler: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.open_id = Some(button_id.into());
        self.on_open = Some(Rc::new(handler));
        self
    }

    pub fn on_reset(
        mut self,
        button_id: impl Into<SharedString>,
        handler: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.reset_id = Some(button_id.into());
        self.on_reset = Some(Rc::new(handler));
        self
    }

    pub fn disabled(mut self, disabled: bool) -> Self {
        self.disabled = disabled;
        self
    }
}

/// 将过长路径按中间省略截断，保留盘符前缀与末尾文件夹/文件名。
pub fn middle_ellipsis_path(path: &str, max_chars: usize) -> String {
    let chars: Vec<char> = path.chars().collect();
    if chars.len() <= max_chars || max_chars < 10 {
        return path.to_string();
    }
    let tail_len = (max_chars * 3) / 5;
    let head_len = max_chars.saturating_sub(tail_len + 1);
    let head: String = chars[..head_len].iter().collect();
    let tail: String = chars[chars.len() - tail_len..].iter().collect();
    format!("{head}…{tail}")
}

impl RenderOnce for PathField {
    fn render(self, _: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let is_empty = self.path.trim().is_empty();
        let display = if is_empty {
            self.placeholder.to_string()
        } else {
            middle_ellipsis_path(self.path.as_ref(), 46)
        };
        let tip = self
            .tooltip
            .filter(|t| !t.is_empty())
            .or_else(|| (!is_empty).then(|| self.path.clone()));

        let path_box = div()
            .id(ElementId::Name(self.id.clone()))
            .test_support()
            .accessibility_id(self.id)
            .aria_value(self.path.clone())
            .flex_1()
            .min_w(px(120.0))
            .h(px(height::INPUT))
            .px(px(10.0))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.recessed)
            .border_1()
            .border_color(tokens.border.normal)
            .flex()
            .items_center()
            .overflow_hidden()
            .when(self.disabled, |d| d.opacity(opacity::DISABLED_INPUT))
            .when_some(tip, |d, t| {
                d.tooltip(move |window, cx| Tooltip::new(t.clone()).build(window, cx))
            })
            .child(
                div()
                    .w_full()
                    .overflow_hidden()
                    .text_ellipsis()
                    .whitespace_nowrap()
                    .text_size(px(font_size::COMPACT))
                    .line_height(px(height::INPUT))
                    .text_color(if is_empty {
                        tokens.text.tertiary
                    } else {
                        tokens.text.primary
                    })
                    .child(display),
            );

        let mut row = div()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(space::XS))
            .w_full()
            .child(path_box);

        if let (Some(btn_id), Some(cb)) = (self.choose_id, self.on_choose) {
            row = row.child(
                Button::new(btn_id, self.choose_label)
                    .compact()
                    .icon(Icon::Folder)
                    .disabled(self.disabled)
                    .on_click(move |ev, window, cx| cb(ev, window, cx)),
            );
        }

        if let (Some(btn_id), Some(cb)) = (self.open_id, self.on_open) {
            row = row.child(
                IconButton::new(btn_id, Icon::ExternalLink, "在资源管理器中打开")
                    .disabled(self.disabled || is_empty)
                    .on_click(move |ev, window, cx| cb(ev, window, cx)),
            );
        }

        if let (Some(btn_id), Some(cb)) = (self.reset_id, self.on_reset) {
            row = row.child(
                IconButton::new(btn_id, Icon::RotateCcw, "恢复默认路径")
                    .disabled(self.disabled || is_empty)
                    .on_click(move |ev, window, cx| cb(ev, window, cx)),
            );
        }

        row
    }
}
