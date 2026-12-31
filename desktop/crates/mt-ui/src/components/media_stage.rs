use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius, space};
use gpui_kit::{
    AnyElement, App, Bounds, CursorStyle, ElementId, ExternalPaths, InteractiveElement,
    IntoElement, MouseButton, MouseDownEvent, MouseMoveEvent, ObjectFit, ParentElement, Pixels,
    RenderImage, RenderOnce, Role, SharedString, StatefulInteractiveElement, Styled,
    StyledImage as _, TestSupportExt as _, Window, canvas, div, img, prelude::FluentBuilder as _,
    px,
};
use std::cell::Cell;
use std::path::PathBuf;
use std::rc::Rc;
use std::sync::Arc;

/// 媒体舞台对比模式（分离 LUT 页与对照预览共用）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum MediaCompareMode {
    #[default]
    Wipe,
    SideBySide,
    ResultOnly,
    OriginalOnly,
}

/// 媒体舞台缩放适配模式。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum MediaFitMode {
    #[default]
    Fit,
    ActualSize,
}

type SplitChangeHandler = Rc<dyn Fn(&f32, &mut Window, &mut App) + 'static>;
type DropPathsHandler = Rc<dyn Fn(&Vec<PathBuf>, &mut Window, &mut App) + 'static>;

/// 专业视频/图片前后对比舞台组件：支持滑动分屏、并排、仅结果、仅原图、按住看原图与外部文件拖入。
#[derive(IntoElement)]
pub struct MediaStage {
    id: SharedString,
    original: Option<Arc<RenderImage>>,
    preview: Option<Arc<RenderImage>>,
    image_size: Option<(u32, u32)>,
    compare_mode: MediaCompareMode,
    fit_mode: MediaFitMode,
    split_ratio: f32,
    holding_original: bool,
    original_label: SharedString,
    preview_label: SharedString,
    empty_placeholder: Option<AnyElement>,
    overlay: Option<AnyElement>,
    on_split_change: Option<SplitChangeHandler>,
    on_drop_paths: Option<DropPathsHandler>,
}

impl MediaStage {
    pub fn new(id: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            original: None,
            preview: None,
            image_size: None,
            compare_mode: MediaCompareMode::Wipe,
            fit_mode: MediaFitMode::Fit,
            split_ratio: 0.5,
            holding_original: false,
            original_label: "原图".into(),
            preview_label: "效果".into(),
            empty_placeholder: None,
            overlay: None,
            on_split_change: None,
            on_drop_paths: None,
        }
    }

    pub fn original(mut self, image: Option<Arc<RenderImage>>) -> Self {
        self.original = image;
        self
    }

    pub fn preview(mut self, image: Option<Arc<RenderImage>>) -> Self {
        self.preview = image;
        self
    }

    pub fn image_size(mut self, size: Option<(u32, u32)>) -> Self {
        self.image_size = size;
        self
    }

    pub fn compare_mode(mut self, mode: MediaCompareMode) -> Self {
        self.compare_mode = mode;
        self
    }

    pub fn fit_mode(mut self, mode: MediaFitMode) -> Self {
        self.fit_mode = mode;
        self
    }

    pub fn split_ratio(mut self, ratio: f32) -> Self {
        self.split_ratio = ratio.clamp(0.05, 0.95);
        self
    }

    pub fn holding_original(mut self, holding: bool) -> Self {
        self.holding_original = holding;
        self
    }

    pub fn labels(
        mut self,
        original: impl Into<SharedString>,
        preview: impl Into<SharedString>,
    ) -> Self {
        self.original_label = original.into();
        self.preview_label = preview.into();
        self
    }

    pub fn empty_placeholder(mut self, element: impl IntoElement) -> Self {
        self.empty_placeholder = Some(element.into_any_element());
        self
    }

    pub fn overlay(mut self, element: impl IntoElement) -> Self {
        self.overlay = Some(element.into_any_element());
        self
    }

    pub fn on_split_change(
        mut self,
        handler: impl Fn(&f32, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_split_change = Some(Rc::new(handler));
        self
    }

    pub fn on_drop_paths(
        mut self,
        handler: impl Fn(&Vec<PathBuf>, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_drop_paths = Some(Rc::new(handler));
        self
    }
}

/// 计算图片在舞台矩形内的居中适配框 `(x, y, width, height)`。
pub fn compute_fitted_image_rect(
    stage_w: f32,
    stage_h: f32,
    image_size: Option<(u32, u32)>,
    fit_mode: MediaFitMode,
) -> (f32, f32, f32, f32) {
    let sw = stage_w.max(1.0);
    let sh = stage_h.max(1.0);
    let Some((iw, ih)) = image_size.filter(|(w, h)| *w > 0 && *h > 0) else {
        return (0.0, 0.0, sw, sh);
    };
    let (iw_f, ih_f) = (iw as f32, ih as f32);
    let (rw, rh) = match fit_mode {
        MediaFitMode::Fit => {
            let scale = (sw / iw_f).min(sh / ih_f);
            (iw_f * scale, ih_f * scale)
        }
        MediaFitMode::ActualSize => (iw_f, ih_f),
    };
    let x = (sw - rw) * 0.5;
    let y = (sh - rh) * 0.5;
    (x, y, rw.max(1.0), rh.max(1.0))
}

fn corner_badge(label: SharedString, tokens: &crate::tokens::Tokens) -> impl IntoElement {
    div()
        .px(px(8.0))
        .py(px(3.0))
        .rounded(px(radius::TAG))
        .bg(tokens.darkroom.overlay)
        .border_1()
        .border_color(tokens.darkroom.border)
        .text_size(px(font_size::CAPTION))
        .text_color(tokens.darkroom.text_primary)
        .child(label)
}

impl RenderOnce for MediaStage {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let tokens = *cx.tokens();
        let elem_id = ElementId::Name(self.id.clone());

        let bounds_cell = window
            .use_keyed_state(
                ElementId::NamedChild(elem_id.clone().into(), "bounds".into()),
                cx,
                |_, _| Rc::new(Cell::new(Bounds::<Pixels>::default())),
            )
            .read(cx)
            .clone();
        let dragging_split = window.use_keyed_state(
            ElementId::NamedChild(elem_id.clone().into(), "split-drag".into()),
            cx,
            |_, _| false,
        );

        let bounds_writer = bounds_cell.clone();
        let probe = canvas(
            move |bounds, _, _| {
                bounds_writer.set(bounds);
            },
            |_, _, _, _| {},
        )
        .absolute()
        .inset_0();

        let effective_mode = if self.holding_original {
            MediaCompareMode::OriginalOnly
        } else {
            self.compare_mode
        };
        let has_media = self.original.is_some() || self.preview.is_some();

        let mut stage = div()
            .id(elem_id)
            .test_support()
            .role(Role::Region)
            .accessibility_id(self.id)
            .aria_label("媒体对比舞台")
            .relative()
            .size_full()
            .overflow_hidden()
            .rounded(px(radius::CARD))
            .bg(tokens.surface.media_stage)
            .border_1()
            .border_color(tokens.border.media_rim)
            .drag_over::<ExternalPaths>(move |s, _, _, _| {
                s.border_2()
                    .border_color(tokens.accent.base)
                    .bg(tokens.accent.subtle)
            })
            .child(probe);

        if let Some(on_drop) = self.on_drop_paths {
            stage = stage.on_drop(move |paths: &ExternalPaths, window, cx| {
                let list = paths.paths().to_vec();
                on_drop(&list, window, cx);
            });
        }

        if !has_media {
            if let Some(placeholder) = self.empty_placeholder {
                stage = stage.child(
                    div()
                        .size_full()
                        .flex()
                        .items_center()
                        .justify_center()
                        .child(placeholder),
                );
            }
            if let Some(overlay) = self.overlay {
                stage = stage.child(overlay);
            }
            return stage;
        }

        let b = bounds_cell.get();
        let stage_w = f32::from(b.size.width);
        let stage_h = f32::from(b.size.height);
        let (img_x, img_y, img_w, img_h) = if stage_w > 2.0 && stage_h > 2.0 {
            compute_fitted_image_rect(stage_w, stage_h, self.image_size, self.fit_mode)
        } else {
            (0.0, 0.0, 0.0, 0.0)
        };

        match effective_mode {
            MediaCompareMode::Wipe => {
                let ratio = self.split_ratio.clamp(0.05, 0.95);
                if img_w > 1.0 && img_h > 1.0 {
                    let clip_w = img_w * ratio;
                    let divider_x = img_x + clip_w;

                    if let Some(prev) = self.preview.clone().or_else(|| self.original.clone()) {
                        stage = stage.child(
                            div()
                                .absolute()
                                .left(px(img_x))
                                .top(px(img_y))
                                .w(px(img_w))
                                .h(px(img_h))
                                .child(
                                    img(prev)
                                        .w(px(img_w))
                                        .h(px(img_h))
                                        .object_fit(ObjectFit::Fill),
                                ),
                        );
                    }
                    if let Some(orig) = self.original.clone() {
                        stage = stage.child(
                            div()
                                .absolute()
                                .left(px(img_x))
                                .top(px(img_y))
                                .w(px(clip_w))
                                .h(px(img_h))
                                .overflow_hidden()
                                .child(
                                    img(orig)
                                        .w(px(img_w))
                                        .h(px(img_h))
                                        .object_fit(ObjectFit::Fill),
                                ),
                        );
                    }

                    // 分割线 + 28px 圆形拖拽手柄
                    stage = stage
                        .child(
                            div()
                                .absolute()
                                .left(px(divider_x - 1.0))
                                .top(px(img_y))
                                .w(px(2.0))
                                .h(px(img_h))
                                .bg(tokens.darkroom.wipe_line)
                                .border_r_1()
                                .border_color(tokens.darkroom.wipe_shadow),
                        )
                        .child(
                            div()
                                .absolute()
                                .left(px(divider_x - 14.0))
                                .top(px(img_y + img_h * 0.5 - 14.0))
                                .w(px(28.0))
                                .h(px(28.0))
                                .rounded_full()
                                .bg(tokens.surface.card)
                                .border_1()
                                .border_color(tokens.border.strong)
                                .flex()
                                .items_center()
                                .justify_center()
                                .cursor(CursorStyle::ResizeLeftRight)
                                .text_color(tokens.text.primary)
                                .child(Icon::Columns.element(13.0)),
                        );
                } else if let Some(prev) = self.preview.clone().or_else(|| self.original.clone()) {
                    // 首帧布局尚未测量完毕时先撑满居中显示，避免空白闪动
                    stage = stage.child(
                        div()
                            .size_full()
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(img(prev).size_full().object_fit(ObjectFit::Contain)),
                    );
                }

                // 角落标签
                stage = stage
                    .child(
                        div()
                            .absolute()
                            .left(px(space::MD))
                            .top(px(space::MD))
                            .child(corner_badge(self.original_label.clone(), &tokens)),
                    )
                    .child(
                        div()
                            .absolute()
                            .right(px(space::MD))
                            .top(px(space::MD))
                            .child(corner_badge(self.preview_label.clone(), &tokens)),
                    );

                // Wipe 拖动交互：按住并拖动更新分割比例
                if let Some(on_split) = self.on_split_change {
                    let image_size = self.image_size;
                    let fit_mode = self.fit_mode;
                    let calc_ratio = move |mouse_x: f32, bounds: Bounds<Pixels>| -> f32 {
                        let sw = f32::from(bounds.size.width);
                        let sh = f32::from(bounds.size.height);
                        let (ix, _, iw, _) =
                            compute_fitted_image_rect(sw, sh, image_size, fit_mode);
                        let local_x = mouse_x - f32::from(bounds.left());
                        ((local_x - ix) / iw.max(1.0)).clamp(0.05, 0.95)
                    };

                    let drag_down = dragging_split.clone();
                    let bounds_down = bounds_cell.clone();
                    let cb_down = on_split.clone();
                    stage = stage.cursor(CursorStyle::ResizeLeftRight).on_mouse_down(
                        MouseButton::Left,
                        move |ev: &MouseDownEvent, window, cx| {
                            drag_down.update(cx, |d, _| *d = true);
                            let next = calc_ratio(f32::from(ev.position.x), bounds_down.get());
                            cb_down(&next, window, cx);
                        },
                    );

                    let drag_move = dragging_split.clone();
                    let bounds_move = bounds_cell;
                    stage = stage.on_mouse_move(move |ev: &MouseMoveEvent, window, cx| {
                        if !*drag_move.read(cx) {
                            return;
                        }
                        if ev.pressed_button.is_none() {
                            drag_move.update(cx, |d, _| *d = false);
                            return;
                        }
                        let next = calc_ratio(f32::from(ev.position.x), bounds_move.get());
                        on_split(&next, window, cx);
                    });

                    let drag_up = dragging_split;
                    stage = stage.on_mouse_up(MouseButton::Left, move |_, _, cx| {
                        drag_up.update(cx, |d, _| *d = false);
                    });
                }
            }
            MediaCompareMode::SideBySide => {
                let left_img = self.original.clone();
                let right_img = self.preview.clone().or_else(|| self.original.clone());
                let pane = |pic: Option<Arc<RenderImage>>, label: SharedString| {
                    div()
                        .relative()
                        .flex_1()
                        .h_full()
                        .overflow_hidden()
                        .rounded(px(radius::CONTROL))
                        .bg(tokens.surface.recessed)
                        .border_1()
                        .border_color(tokens.border.subtle)
                        .flex()
                        .items_center()
                        .justify_center()
                        .when_some(pic, |d, p| {
                            d.child(img(p).size_full().object_fit(ObjectFit::Contain))
                        })
                        .child(
                            div()
                                .absolute()
                                .left(px(space::SM))
                                .top(px(space::SM))
                                .child(corner_badge(label, &tokens)),
                        )
                };
                stage = stage.child(
                    div()
                        .size_full()
                        .p(px(space::SM))
                        .flex()
                        .flex_row()
                        .gap(px(space::SM))
                        .child(pane(left_img, self.original_label))
                        .child(pane(right_img, self.preview_label)),
                );
            }
            MediaCompareMode::ResultOnly | MediaCompareMode::OriginalOnly => {
                let is_orig = effective_mode == MediaCompareMode::OriginalOnly;
                let chosen = if is_orig {
                    self.original.clone().or_else(|| self.preview.clone())
                } else {
                    self.preview.clone().or_else(|| self.original.clone())
                };
                let badge_label = if self.holding_original {
                    SharedString::from("按住对比 · 原图")
                } else if is_orig {
                    self.original_label
                } else {
                    self.preview_label
                };
                if let Some(pic) = chosen {
                    let body = if self.fit_mode == MediaFitMode::ActualSize
                        && let Some((iw, ih)) = self.image_size
                    {
                        div()
                            .size_full()
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(
                                img(pic)
                                    .w(px(iw as f32))
                                    .h(px(ih as f32))
                                    .object_fit(ObjectFit::Fill),
                            )
                    } else {
                        div()
                            .size_full()
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(img(pic).size_full().object_fit(ObjectFit::Contain))
                    };
                    stage = stage.child(body);
                }
                stage = stage.child(
                    div()
                        .absolute()
                        .left(px(space::MD))
                        .top(px(space::MD))
                        .child(corner_badge(badge_label, &tokens)),
                );
            }
        }

        if let Some(overlay) = self.overlay {
            stage = stage.child(overlay);
        }

        stage
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fitted_image_rect_preserves_aspect_and_centers() {
        let (x, y, w, h) =
            compute_fitted_image_rect(1000.0, 500.0, Some((1920, 1080)), MediaFitMode::Fit);
        assert!((h - 500.0).abs() < 0.01);
        assert!((w - 500.0 * (1920.0 / 1080.0)).abs() < 0.1);
        assert!(x > 0.0);
        assert!(y.abs() < 0.01);

        let (ax, ay, aw, ah) =
            compute_fitted_image_rect(1000.0, 500.0, Some((1920, 1080)), MediaFitMode::ActualSize);
        assert_eq!((aw, ah), (1920.0, 1080.0));
        assert!((ax - (-460.0)).abs() < 0.01);
        assert!((ay - (-290.0)).abs() < 0.01);
    }
}
