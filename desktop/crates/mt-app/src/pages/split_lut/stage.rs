use crate::pages::split_lut::page::SplitLutPage;
use gpui_kit::{
    Context, CursorStyle, ElementId, ExternalPaths, InteractiveElement, IntoElement, MouseButton,
    MouseDownEvent, MouseMoveEvent, ObjectFit, ParentElement as _, RenderImage, Role, ScrollDelta,
    ScrollEvent, SharedString, StatefulInteractiveElement, Styled, StyledImage as _,
    TestSupportExt as _, Window, canvas, div, img, px,
};
use mt_ui::{
    ActiveTokens as _, EmptyState, Icon, MediaCompareMode, MediaFitMode, Tokens, font_size, radius,
    space,
};
use std::cell::Cell;
use std::path::PathBuf;
use std::rc::Rc;
use std::sync::Arc;

#[derive(Clone, Copy)]
enum StageDrag {
    None,
    Split,
    Pan {
        start_x: f32,
        start_y: f32,
        base_pan_x: f32,
        base_pan_y: f32,
    },
}

fn compute_image_rect(
    viewport_w: f32,
    viewport_h: f32,
    image_size: Option<(u32, u32)>,
    fit_mode: MediaFitMode,
    zoom: f32,
    pan_x: f32,
    pan_y: f32,
) -> (f32, f32, f32, f32) {
    let Some((iw, ih)) = image_size.filter(|(w, h)| *w > 0 && *h > 0) else {
        return (0.0, 0.0, viewport_w.max(1.0), viewport_h.max(1.0));
    };
    let iw_f = iw as f32;
    let ih_f = ih as f32;
    let base = match fit_mode {
        MediaFitMode::Fit => (viewport_w / iw_f).min(viewport_h / ih_f),
        MediaFitMode::ActualSize => 1.0,
    };
    let scale = (base * zoom.clamp(0.05, 32.0)).max(0.0001);
    let draw_w = iw_f * scale;
    let draw_h = ih_f * scale;
    let x = (viewport_w - draw_w) * 0.5 + pan_x;
    let y = (viewport_h - draw_h) * 0.5 + pan_y;
    (x, y, draw_w, draw_h)
}

fn ratio_at(
    window_x: f32,
    bounds: gpui_kit::Bounds<gpui_kit::Pixels>,
    image_rect: (f32, f32, f32, f32),
) -> f32 {
    let (ix, _, iw, _) = image_rect;
    let local_x = window_x - f32::from(bounds.left());
    ((local_x - ix) / iw.max(1.0)).clamp(0.05, 0.95)
}

fn corner_badge(label: impl Into<SharedString>, tokens: &Tokens) -> impl IntoElement {
    div()
        .px(px(8.0))
        .py(px(3.0))
        .rounded(px(radius::TAG))
        .bg(tokens.darkroom.overlay)
        .border_1()
        .border_color(tokens.darkroom.border)
        .text_size(px(font_size::CAPTION))
        .text_color(tokens.darkroom.text_primary)
        .child(label.into())
}

fn stage_image(image: Arc<RenderImage>, x: f32, y: f32, w: f32, h: f32) -> impl IntoElement {
    img(image)
        .absolute()
        .left(px(x))
        .top(px(y))
        .w(px(w.max(1.0)))
        .h(px(h.max(1.0)))
        .object_fit(ObjectFit::Fill)
}

fn pick_image(
    first: Option<&Arc<RenderImage>>,
    second: Option<&Arc<RenderImage>>,
) -> Option<Arc<RenderImage>> {
    first.cloned().or_else(|| second.cloned())
}

#[allow(clippy::too_many_arguments)]
pub(super) fn render_lut_stage(
    original: Option<Arc<RenderImage>>,
    preview: Option<Arc<RenderImage>>,
    image_size: Option<(u32, u32)>,
    compare_mode: MediaCompareMode,
    fit_mode: MediaFitMode,
    holding_original: bool,
    split_ratio: f32,
    zoom: f32,
    pan_x: f32,
    pan_y: f32,
    window: &mut Window,
    cx: &mut Context<SplitLutPage>,
) -> impl IntoElement {
    let tokens = *cx.tokens();
    let state_id = ElementId::Name("LutPreviewStage".into());

    let bounds_cell = window
        .use_keyed_state(
            ElementId::NamedChild(state_id.clone().into(), "bounds".into()),
            cx,
            |_, _| Rc::new(Cell::new(gpui_kit::Bounds::<gpui_kit::Pixels>::default())),
        )
        .read(cx)
        .clone();
    let drag_state = window.use_keyed_state(
        ElementId::NamedChild(state_id.clone().into(), "drag".into()),
        cx,
        |_, _| StageDrag::None,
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

    let effective_mode = if holding_original {
        MediaCompareMode::OriginalOnly
    } else {
        compare_mode
    };
    let has_media = original.is_some() || preview.is_some();
    let ratio = split_ratio.clamp(0.05, 0.95);
    let bounds = bounds_cell.get();
    let stage_w = f32::from(bounds.size.width);
    let stage_h = f32::from(bounds.size.height);
    let measured = stage_w > 2.0 && stage_h > 2.0;
    let rect_now = compute_image_rect(stage_w, stage_h, image_size, fit_mode, zoom, pan_x, pan_y);

    let mut stage = div()
        .id(state_id)
        .test_support()
        .role(Role::Region)
        .accessibility_id("LutPreviewStage")
        .aria_label("媒体对比舞台")
        .relative()
        .flex()
        .flex_col()
        .flex_1()
        .w_full()
        .min_h(px(320.0))
        .overflow_hidden()
        .cursor(if effective_mode == MediaCompareMode::Wipe {
            CursorStyle::ResizeLeftRight
        } else {
            CursorStyle::OpenHand
        })
        .bg(tokens.surface.media_stage)
        .drag_over::<ExternalPaths>(move |s, _, _, _| {
            s.border_2()
                .border_color(tokens.accent.base)
                .bg(tokens.accent.subtle)
        })
        .child(probe);

    {
        let drop_cx = cx.entity().clone();
        stage = stage.on_drop(move |paths: &ExternalPaths, window, cx| {
            let list: Vec<PathBuf> = paths.paths().to_vec();
            drop_cx.update(cx, |page, cx| {
                page.handle_dropped_paths(&list, window, cx);
            });
        });
    }

    if !has_media {
        return stage.child(
            div()
                .absolute()
                .inset_0()
                .flex()
                .items_center()
                .justify_center()
                .child(EmptyState::new(
                    Icon::Lut,
                    "拖入 .cube LUT 与参考图片/视频",
                    "支持 3D LUT 色彩与光影独立分离；视频实时预览走 libmpv + D3D11 GPU 主路",
                )),
        );
    }

    // 滚轮缩放（以光标为锚点，阻止冒泡到外层滚动容器）。
    {
        let bounds_wheel = bounds_cell.clone();
        stage = stage.on_scroll(cx.listener(move |this, ev: &ScrollEvent, window, cx| {
            let delta = match ev.delta {
                ScrollDelta::Lines(pt) | ScrollDelta::Pages(pt) => pt.y,
                ScrollDelta::Pixels(pt) => f32::from(pt.y) / 40.0,
            };
            if delta.abs() <= 0.0001 || !delta.is_finite() {
                return;
            }
            let b = bounds_wheel.get();
            let sw = f32::from(b.size.width);
            let sh = f32::from(b.size.height);
            if sw <= 2.0 || sh <= 2.0 {
                return;
            }
            let local_x = f32::from(ev.position.x - b.left());
            let local_y = f32::from(ev.position.y - b.top());
            let factor = 1.15f32.powf(-(delta.clamp(-4.0, 4.0)));
            this.zoom_preview_at(local_x, local_y, factor, sw, sh);
            window.prevent_default();
            cx.stop_propagation();
            cx.notify();
        }));
    }

    if effective_mode == MediaCompareMode::Wipe {
        let bounds_down = bounds_cell.clone();
        let drag_down = drag_state.clone();
        stage = stage.on_mouse_down(
            MouseButton::Left,
            cx.listener(move |this, ev: &MouseDownEvent, _window, cx| {
                drag_down.update(cx, |state, _| *state = StageDrag::Split);
                let next = ratio_at(f32::from(ev.position.x), bounds_down.get(), rect_now);
                if (this.split_ratio - next).abs() > 0.0001 {
                    this.split_ratio = next;
                    cx.notify();
                }
            }),
        );
        let bounds_move = bounds_cell.clone();
        let drag_move = drag_state.clone();
        stage = stage.on_mouse_move(cx.listener(move |this, ev: &MouseMoveEvent, _window, cx| {
            if !matches!(*drag_move.read(cx), StageDrag::Split) {
                return;
            }
            if ev.pressed_button.is_none() {
                drag_move.update(cx, |state, _| *state = StageDrag::None);
                return;
            }
            let next = ratio_at(f32::from(ev.position.x), bounds_move.get(), rect_now);
            if (this.split_ratio - next).abs() > 0.0001 {
                this.split_ratio = next;
                cx.notify();
            }
        }));
        let drag_up = drag_state.clone();
        stage = stage.on_mouse_up(
            MouseButton::Left,
            cx.listener(move |_, _, _, cx| {
                drag_up.update(cx, |state, _| *state = StageDrag::None);
            }),
        );
    } else {
        let drag_down = drag_state.clone();
        stage = stage.on_mouse_down(
            MouseButton::Left,
            cx.listener(move |_, ev: &MouseDownEvent, _window, cx| {
                drag_down.update(cx, |state, _| {
                    *state = StageDrag::Pan {
                        start_x: f32::from(ev.position.x),
                        start_y: f32::from(ev.position.y),
                        base_pan_x: pan_x,
                        base_pan_y: pan_y,
                    }
                });
            }),
        );
        let drag_up = drag_state.clone();
        stage = stage.on_mouse_up(
            MouseButton::Left,
            cx.listener(move |_, _, _, cx| {
                drag_up.update(cx, |state, _| *state = StageDrag::None);
            }),
        );
    }

    // 中键平移（所有模式通用）。
    {
        let drag_down = drag_state.clone();
        stage = stage.on_mouse_down(
            MouseButton::Middle,
            cx.listener(move |_, ev: &MouseDownEvent, _window, cx| {
                drag_down.update(cx, |state, _| {
                    *state = StageDrag::Pan {
                        start_x: f32::from(ev.position.x),
                        start_y: f32::from(ev.position.y),
                        base_pan_x: pan_x,
                        base_pan_y: pan_y,
                    }
                });
            }),
        );
        let drag_move = drag_state.clone();
        stage = stage.on_mouse_move(cx.listener(move |this, ev: &MouseMoveEvent, _window, cx| {
            let StageDrag::Pan {
                start_x,
                start_y,
                base_pan_x,
                base_pan_y,
            } = *drag_move.read(cx)
            else {
                return;
            };
            if ev.pressed_button.is_none() {
                drag_move.update(cx, |state, _| *state = StageDrag::None);
                return;
            }
            this.pan_x = base_pan_x + (f32::from(ev.position.x) - start_x);
            this.pan_y = base_pan_y + (f32::from(ev.position.y) - start_y);
            cx.notify();
        }));
        let drag_up = drag_state.clone();
        stage = stage.on_mouse_up(
            MouseButton::Middle,
            cx.listener(move |_, _, _, cx| {
                drag_up.update(cx, |state, _| *state = StageDrag::None);
            }),
        );
    }

    let content = div().absolute().inset_0().overflow_hidden();

    match effective_mode {
        MediaCompareMode::Wipe => {
            let prev_pic = preview.clone().or_else(|| original.clone());
            if measured {
                let (img_x, img_y, img_w, img_h) = rect_now;
                let clip_w = (img_w * ratio).max(0.0);
                let boundary_x = img_x + clip_w;
                let mut inner = div().absolute().inset_0();
                if let Some(pic) = prev_pic {
                    inner = inner.child(stage_image(pic, img_x, img_y, img_w, img_h));
                }
                if let Some(orig) = original.clone() {
                    inner = inner.child(
                        div()
                            .absolute()
                            .left(px(img_x))
                            .top(px(img_y))
                            .w(px(clip_w.max(1.0)))
                            .h(px(img_h.max(1.0)))
                            .overflow_hidden()
                            .child(
                                img(orig)
                                    .absolute()
                                    .left(px(0.0))
                                    .top(px(0.0))
                                    .w(px(img_w.max(1.0)))
                                    .h(px(img_h.max(1.0)))
                                    .object_fit(ObjectFit::Fill),
                            ),
                    );
                }
                if boundary_x >= -24.0 && boundary_x <= stage_w + 24.0 {
                    inner = inner
                        .child(
                            div()
                                .absolute()
                                .left(px(boundary_x - 1.0))
                                .top(px(img_y))
                                .w(px(2.0))
                                .h(px(img_h.max(1.0)))
                                .bg(tokens.darkroom.wipe_line)
                                .border_r_1()
                                .border_color(tokens.darkroom.wipe_shadow),
                        )
                        .child(
                            div()
                                .absolute()
                                .left(px(boundary_x - 14.0))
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
                }
                stage = stage.child(content.child(inner));
            } else if let Some(pic) = prev_pic {
                stage = stage.child(
                    content.child(
                        div()
                            .absolute()
                            .inset_0()
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(img(pic).size_full().object_fit(ObjectFit::Contain)),
                    ),
                );
            }

            stage = stage
                .child(
                    div()
                        .absolute()
                        .left(px(space::MD))
                        .top(px(space::MD))
                        .child(corner_badge("原画面", &tokens)),
                )
                .child(
                    div()
                        .absolute()
                        .right(px(space::MD))
                        .top(px(space::MD))
                        .child(corner_badge("分离 LUT", &tokens)),
                );
        }
        MediaCompareMode::SideBySide => {
            let left_img = original.clone();
            let right_img = preview.clone().or_else(|| original.clone());
            let gap = 8.0f32;
            let pad = 8.0f32;
            let pane_w = ((stage_w - pad * 2.0 - gap) * 0.5).max(1.0);
            let pane_h = (stage_h - pad * 2.0).max(1.0);
            let make_pane = |pic: Option<Arc<RenderImage>>, label: &'static str| {
                let mut pane = div()
                    .relative()
                    .flex_1()
                    .h_full()
                    .overflow_hidden()
                    .rounded(px(radius::CONTROL))
                    .bg(tokens.surface.recessed)
                    .border_1()
                    .border_color(tokens.border.subtle);
                if measured {
                    if let Some(pic) = pic {
                        let (ix, iy, iw, ih) = compute_image_rect(
                            pane_w, pane_h, image_size, fit_mode, zoom, pan_x, pan_y,
                        );
                        pane = pane.child(stage_image(pic, ix, iy, iw, ih));
                    }
                } else if let Some(pic) = pic {
                    pane = pane.child(img(pic).size_full().object_fit(ObjectFit::Contain));
                }
                pane.child(
                    div()
                        .absolute()
                        .left(px(space::SM))
                        .top(px(space::SM))
                        .child(corner_badge(label, &tokens)),
                )
            };
            stage = stage.child(
                content.child(
                    div()
                        .absolute()
                        .inset_0()
                        .p(px(pad))
                        .flex()
                        .flex_row()
                        .gap(px(gap))
                        .child(make_pane(left_img, "原画面"))
                        .child(make_pane(right_img, "分离 LUT")),
                ),
            );
        }
        MediaCompareMode::ResultOnly | MediaCompareMode::OriginalOnly => {
            let is_orig = effective_mode == MediaCompareMode::OriginalOnly;
            let chosen = if is_orig {
                pick_image(original.as_ref(), preview.as_ref())
            } else {
                pick_image(preview.as_ref(), original.as_ref())
            };
            let badge_label = if holding_original {
                "按住对比 · 原图"
            } else if is_orig {
                "原画面"
            } else {
                "分离 LUT"
            };
            if let Some(pic) = chosen {
                if measured {
                    let (ix, iy, iw, ih) = rect_now;
                    stage = stage.child(content.child(stage_image(pic, ix, iy, iw, ih)));
                } else {
                    stage = stage.child(
                        content.child(
                            div()
                                .absolute()
                                .inset_0()
                                .flex()
                                .items_center()
                                .justify_center()
                                .child(img(pic).size_full().object_fit(ObjectFit::Contain)),
                        ),
                    );
                }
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

    let _ = drag_state.read(cx);
    stage
}
