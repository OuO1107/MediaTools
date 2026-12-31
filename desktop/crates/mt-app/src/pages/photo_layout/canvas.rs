use crate::pages::photo_layout::page::{DragReorderState, PhotoLayoutPage};
use gpui_kit::{
    AnyElement, Context, CursorStyle, ElementId, FontWeight, ImageSource, InteractiveElement,
    IntoElement, MouseButton, MouseDownEvent, MouseMoveEvent, ObjectFit, ParentElement as _,
    ScrollDelta, ScrollEvent, SharedString, StatefulInteractiveElement, Styled as _,
    StyledImage as _, TestSupportExt as _, div, img, prelude::FluentBuilder as _, px,
};
use mt_contract::photo_layout::{LayoutMode, LayoutPhoto};
use mt_ui::{
    ActiveTokens as _, Button, CanvasSurface, CanvasViewport, Icon, IconButton, font_size,
    parse_hex_rgb, radius, rgb_hex, space,
};

/// 根据世界坐标计算拖拽插入槽位 `0..=photos.len()` 以及 4px 插入线屏幕几何。
pub fn compute_insertion_slot(
    photos: &[LayoutPhoto],
    mode: LayoutMode,
    world_x: f64,
    world_y: f64,
) -> usize {
    if photos.is_empty() {
        return 0;
    }
    let mut best_slot = photos.len();
    let mut best_dist = f64::INFINITY;

    for (i, p) in photos.iter().enumerate() {
        let cx = p.x + p.width * 0.5;
        let cy = p.y + p.height * 0.5;
        let dist = match mode {
            LayoutMode::Vertical => (world_y - cy).abs(),
            LayoutMode::Horizontal => (world_x - cx).abs(),
            LayoutMode::Grid | LayoutMode::Justified => {
                let dx = world_x - cx;
                let dy = world_y - cy;
                (dx * dx + dy * dy).sqrt()
            }
        };
        if dist < best_dist {
            best_dist = dist;
            let after = match mode {
                LayoutMode::Vertical => world_y > cy,
                _ => world_x > cx,
            };
            best_slot = if after { i + 1 } else { i };
        }
    }
    best_slot.min(photos.len())
}

/// 画布缩放条：按原版放在黑色画布左下角（原版 `ZoomLabel` 容器 HorizontalAlignment=Left）。
fn render_zoom_bar(zoom_pct: i32, cx: &mut Context<PhotoLayoutPage>) -> AnyElement {
    let tokens = *cx.tokens();
    div()
        .absolute()
        .left(px(space::MD))
        .bottom(px(space::MD))
        .flex()
        .flex_row()
        .items_center()
        .gap(px(4.0))
        .px(px(6.0))
        .py(px(4.0))
        .rounded(px(radius::CAPSULE))
        .bg(tokens.topbar.capsule)
        .border_1()
        .border_color(tokens.border.normal)
        .occlude()
        .child(
            IconButton::new("PhotoLayoutZoomOut", Icon::ZoomOut, "缩小画布")
                .ghost()
                .on_click(cx.listener(|this, _, _, cx| {
                    this.zoom_canvas_by(1.0 / 1.15, cx);
                })),
        )
        .child(
            div()
                .min_w(px(46.0))
                .text_center()
                .text_size(px(font_size::CAPTION))
                .text_color(tokens.text.secondary)
                .child(format!("{zoom_pct}%")),
        )
        .child(
            IconButton::new("PhotoLayoutZoomIn", Icon::ZoomIn, "放大画布")
                .ghost()
                .on_click(cx.listener(|this, _, _, cx| {
                    this.zoom_canvas_by(1.15, cx);
                })),
        )
        .child(
            IconButton::new("PhotoLayoutZoomFit", Icon::Maximize, "适应窗口")
                .ghost()
                .on_click(cx.listener(|this, _, _, cx| {
                    let w = f32::from(this.last_stage_bounds.size.width);
                    let h = f32::from(this.last_stage_bounds.size.height);
                    this.fit_canvas((w, h), cx);
                })),
        )
        .into_any_element()
}

pub fn render_photo_canvas(
    page: &PhotoLayoutPage,
    cx: &mut Context<PhotoLayoutPage>,
) -> AnyElement {
    let tokens = *cx.tokens();
    // 整块画布统一使用深色底（原版整页基准：黑色画布 + 右侧预览面板）。
    let canvas_bg = mt_ui::tokens::dark_canvas();
    let active = page.active_photos();

    if active.is_empty() {
        let empty = div()
            .id("PhotoLayoutEmptyDrop")
            .test_support()
            .accessibility_id("PhotoLayoutEmptyDrop")
            .size_full()
            .flex()
            .flex_col()
            .items_center()
            .justify_center()
            .gap(px(10.0))
            .rounded(px(radius::CARD))
            .bg(canvas_bg)
            .child(
                div()
                    .size(px(48.0))
                    .flex()
                    .items_center()
                    .justify_center()
                    .rounded(px(radius::CARD))
                    .bg(tokens.darkroom.overlay_soft)
                    .border_1()
                    .border_color(tokens.darkroom.border)
                    .child(
                        Icon::PhotoLayout
                            .element(22.0)
                            .text_color(tokens.darkroom.text_primary),
                    ),
            )
            .child(
                div()
                    .text_size(px(15.0))
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(tokens.darkroom.text_primary)
                    .child("把照片或文件夹拖到这里"),
            )
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.darkroom.text_secondary)
                    .child("自动按横图 / 竖图分组 · 支持横排、竖排、宫格与等高自适应排版"),
            );
        let zoom_pct = (page.viewport.zoom * 100.0).round() as i32;
        let overlay = render_zoom_bar(zoom_pct, cx);
        return CanvasSurface::new("PhotoLayoutCanvasSurface", page.viewport)
            .show_zoom_bar(false)
            .space_panning(page.space_held)
            .zoom_button_ids(
                "PhotoLayoutZoomOut",
                "PhotoLayoutZoomIn",
                "PhotoLayoutZoomFit",
            )
            .content(empty)
            .overlay(overlay)
            .on_bounds(
                cx.listener(|this, bounds: &gpui_kit::Bounds<gpui_kit::Pixels>, _, _| {
                    this.last_stage_bounds = *bounds;
                }),
            )
            .on_viewport_change(cx.listener(|this, next: &CanvasViewport, _, cx| {
                this.viewport = *next;
                cx.notify();
            }))
            .on_fit(cx.listener(|this, sz: &(f32, f32), _, cx| {
                this.fit_canvas(*sz, cx);
            }))
            .on_drop_paths(
                cx.listener(|this, paths: &Vec<std::path::PathBuf>, window, cx| {
                    this.import_paths(paths.clone(), window, cx);
                }),
            )
            .into_any_element();
    }

    let vp = page.viewport;
    let mode = page.active_mode();
    let is_transparent =
        page.export_settings.format == 1 && page.export_settings.transparent_background;
    let board_bg = if is_transparent {
        tokens.darkroom.checker
    } else {
        parse_hex_rgb(&page.export_settings.background_color_hex)
            .map(rgb_hex)
            .unwrap_or(tokens.surface.card)
    };

    let (board_x, board_y) = vp.world_to_screen(0.0, 0.0);
    let board_w = (page.canvas_bounds.width as f32 * vp.zoom).max(20.0);
    let board_h = (page.canvas_bounds.height as f32 * vp.zoom).max(20.0);

    let editing_crop = page.editing_crop_index;
    let drag_state = page.drag_reorder.clone();
    let space_held = page.space_held;

    let mut board = div()
        .absolute()
        .left(px(board_x))
        .top(px(board_y))
        .w(px(board_w))
        .h(px(board_h))
        .bg(board_bg)
        .border_1()
        .border_color(tokens.border.media_rim)
        .overflow_hidden();

    for (idx, photo) in active.iter().enumerate() {
        let tx = photo.x as f32 * vp.zoom;
        let ty = photo.y as f32 * vp.zoom;
        let tw = (photo.width as f32 * vp.zoom).max(4.0);
        let th = (photo.height as f32 * vp.zoom).max(4.0);
        let is_editing_crop = editing_crop == Some(idx);
        let is_dragging_src = drag_state
            .as_ref()
            .is_some_and(|d| d.active && d.from_index == idx);
        let tile_id: SharedString = format!("PhotoTile-{idx}").into();

        let preview_opt = page.previews.get(&photo.source_path).cloned();
        let scale = photo.image_scale.clamp(1.0, 6.0) as f32;
        let off_x = photo.image_offset_x.clamp(-1.0, 1.0) as f32;
        let off_y = photo.image_offset_y.clamp(-1.0, 1.0) as f32;

        let mut tile = div()
            .id(ElementId::Name(tile_id))
            .absolute()
            .left(px(tx))
            .top(px(ty))
            .w(px(tw))
            .h(px(th))
            .overflow_hidden()
            .bg(tokens.surface.inset)
            .when(is_dragging_src, |d| d.opacity(0.45))
            .when(is_editing_crop, |d| {
                d.border_2().border_color(tokens.accent.base)
            })
            .when(!space_held, |d| {
                d.cursor(if is_editing_crop {
                    CursorStyle::OpenHand
                } else {
                    CursorStyle::PointingHand
                })
            });

        if let Some(render_img) = preview_opt {
            let iw = tw * scale;
            let ih = th * scale;
            let extra_x = (iw - tw) * 0.5;
            let extra_y = (ih - th) * 0.5;
            let img_left = -extra_x + off_x * extra_x;
            let img_top = -extra_y + off_y * extra_y;
            tile = tile.child(
                div()
                    .absolute()
                    .left(px(img_left))
                    .top(px(img_top))
                    .w(px(iw))
                    .h(px(ih))
                    .child(
                        img(ImageSource::Render(render_img))
                            .w_full()
                            .h_full()
                            .object_fit(ObjectFit::Cover),
                    ),
            );
        } else {
            let fname = std::path::Path::new(&photo.source_path)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("加载中");
            tile = tile.flex().items_center().justify_center().child(
                div()
                    .px(px(6.0))
                    .text_size(px(font_size::META_SMALL))
                    .text_color(tokens.text.tertiary)
                    .child(fname.to_string()),
            );
        }

        // 角落序号角标
        tile = tile.child(
            div()
                .absolute()
                .left(px(4.0))
                .top(px(4.0))
                .px(px(5.0))
                .py(px(1.0))
                .rounded(px(radius::TAG))
                .bg(tokens.darkroom.overlay)
                .text_size(px(font_size::CANVAS_FLAG))
                .text_color(tokens.darkroom.text_primary)
                .child(format!("{}", idx + 1)),
        );

        if !space_held {
            tile = tile.on_mouse_down(
                MouseButton::Left,
                cx.listener(move |this, ev: &MouseDownEvent, window, cx| {
                    window.focus(&this.focus_handle, cx);
                    if this.active_mode() == LayoutMode::Grid && ev.click_count >= 2 {
                        this.editing_crop_index = if this.editing_crop_index == Some(idx) {
                            None
                        } else {
                            Some(idx)
                        };
                        this.drag_reorder = None;
                        cx.notify();
                        return;
                    }
                    if this.editing_crop_index == Some(idx) {
                        if let Some(p) = this.active_photos().get(idx) {
                            this.crop_pan_drag = Some((
                                idx,
                                f32::from(ev.position.x),
                                f32::from(ev.position.y),
                                p.image_offset_x,
                                p.image_offset_y,
                            ));
                        }
                        return;
                    }
                    this.drag_reorder = Some(DragReorderState {
                        from_index: idx,
                        hover_slot: idx,
                        start_x: f32::from(ev.position.x),
                        start_y: f32::from(ev.position.y),
                        active: false,
                    });
                }),
            );

            if is_editing_crop {
                tile = tile.on_scroll(cx.listener(move |this, ev: &ScrollEvent, _, cx| {
                    let dy = match ev.delta {
                        ScrollDelta::Lines(pt) | ScrollDelta::Pages(pt) => pt.y,
                        ScrollDelta::Pixels(pt) => f32::from(pt.y),
                    };
                    if dy.abs() > 0.01 {
                        let factor = if dy > 0.0 { 1.12 } else { 1.0 / 1.12 };
                        this.zoom_crop_cell(idx, factor, cx);
                    }
                }));
            }
        }

        board = board.child(tile);
    }

    // 拖拽重排 4px 插入指示线（竖排模式横线，其余模式竖线）
    if let Some(drag) = &drag_state
        && drag.active
    {
        let slot = drag.hover_slot;
        let line_el = if mode == LayoutMode::Vertical {
            let ly = if slot < active.len() {
                active[slot].y as f32 * vp.zoom
            } else {
                active
                    .last()
                    .map(|p| (p.y + p.height) as f32 * vp.zoom)
                    .unwrap_or(0.0)
            };
            div()
                .absolute()
                .left(px(0.0))
                .top(px((ly - 2.0).max(0.0)))
                .w_full()
                .h(px(4.0))
                .bg(tokens.accent.base)
        } else {
            let (lx, ly, lh) = if slot < active.len() {
                let p = &active[slot];
                (
                    p.x as f32 * vp.zoom,
                    p.y as f32 * vp.zoom,
                    p.height as f32 * vp.zoom,
                )
            } else if let Some(p) = active.last() {
                (
                    (p.x + p.width) as f32 * vp.zoom,
                    p.y as f32 * vp.zoom,
                    p.height as f32 * vp.zoom,
                )
            } else {
                (0.0, 0.0, board_h)
            };
            div()
                .absolute()
                .left(px((lx - 2.0).max(0.0)))
                .top(px(ly))
                .w(px(4.0))
                .h(px(lh.max(20.0)))
                .bg(tokens.accent.base)
        };
        board = board.child(line_el);
    }

    let crop_overlay = editing_crop.map(|idx| {
        div()
            .absolute()
            .left(px(12.0))
            .top(px(12.0))
            .px(px(12.0))
            .py(px(6.0))
            .rounded(px(radius::CAPSULE))
            .bg(tokens.darkroom.overlay)
            .border_1()
            .border_color(tokens.darkroom.border)
            .flex()
            .flex_row()
            .items_center()
            .gap(px(8.0))
            .occlude()
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.darkroom.text_primary)
                    .child(format!(
                        "正在微调第 {} 格裁切（滚轮缩放 · 拖拽平移）",
                        idx + 1
                    )),
            )
            .child(
                Button::new("PhotoLayoutResetCrop", "复位")
                    .compact()
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.reset_crop_cell(idx, cx);
                    })),
            )
            .child(
                Button::new("PhotoLayoutExitCrop", "完成")
                    .compact()
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.editing_crop_index = None;
                        cx.notify();
                    })),
            )
    });

    let stage_content = div()
        .id("PhotoLayoutStageBoardWrap")
        .relative()
        .size_full()
        .rounded(px(radius::CARD))
        .bg(canvas_bg)
        .on_mouse_down(
            MouseButton::Left,
            cx.listener(|this, _, window, cx| {
                window.focus(&this.focus_handle, cx);
            }),
        )
        .on_mouse_move(cx.listener(|this, ev: &MouseMoveEvent, _, cx| {
            if let Some((idx, sx, sy, base_ox, base_oy)) = this.crop_pan_drag {
                if ev.pressed_button != Some(MouseButton::Left) {
                    this.crop_pan_drag = None;
                    this.persist_canvas(cx);
                    return;
                }
                let dx = (f32::from(ev.position.x) - sx) / 160.0;
                let dy = (f32::from(ev.position.y) - sy) / 160.0;
                this.pan_crop_cell(idx, base_ox + dx as f64, base_oy + dy as f64, cx);
                return;
            }
            if let Some(mut drag) = this.drag_reorder.clone() {
                if ev.pressed_button != Some(MouseButton::Left) {
                    this.drag_reorder = None;
                    cx.notify();
                    return;
                }
                let dx = f32::from(ev.position.x) - drag.start_x;
                let dy = f32::from(ev.position.y) - drag.start_y;
                if !drag.active && (dx * dx + dy * dy).sqrt() > 5.0 {
                    drag.active = true;
                }
                if drag.active {
                    let b = this.last_stage_bounds;
                    let lx = f32::from(ev.position.x - b.left());
                    let ly = f32::from(ev.position.y - b.top());
                    let (wx, wy) = this.viewport.screen_to_world(lx, ly);
                    drag.hover_slot = compute_insertion_slot(
                        this.active_photos(),
                        this.active_mode(),
                        wx as f64,
                        wy as f64,
                    );
                }
                this.drag_reorder = Some(drag);
                cx.notify();
            }
        }))
        .on_mouse_up(
            MouseButton::Left,
            cx.listener(|this, _, window, cx| {
                if this.crop_pan_drag.take().is_some() {
                    this.persist_canvas(cx);
                }
                if let Some(drag) = this.drag_reorder.take() {
                    if drag.active {
                        this.reorder_photo(drag.from_index, drag.hover_slot, window, cx);
                    } else {
                        cx.notify();
                    }
                }
            }),
        )
        .child(board);

    let zoom_pct = (vp.zoom * 100.0).round() as i32;
    let zoom_bar = render_zoom_bar(zoom_pct, cx);
    let mut overlay = div().absolute().inset_0().child(zoom_bar);
    if let Some(crop_ov) = crop_overlay {
        overlay = overlay.child(crop_ov);
    }
    let surface = CanvasSurface::new("PhotoLayoutCanvasSurface", vp)
        .show_zoom_bar(false)
        .space_panning(space_held)
        .zoom_button_ids(
            "PhotoLayoutZoomOut",
            "PhotoLayoutZoomIn",
            "PhotoLayoutZoomFit",
        )
        .content(stage_content)
        .overlay(overlay)
        .on_bounds(cx.listener(
            |this, bounds: &gpui_kit::Bounds<gpui_kit::Pixels>, window, cx| {
                this.last_stage_bounds = *bounds;
                let w = f32::from(bounds.size.width);
                let h = f32::from(bounds.size.height);
                if this.needs_initial_fit && w > 10.0 && h > 10.0 && this.canvas_bounds.width > 1.0
                {
                    this.needs_initial_fit = false;
                    let ent = cx.entity().clone();
                    window.defer(cx, move |_, cx| {
                        ent.update(cx, |page, cx| {
                            page.fit_canvas((w, h), cx);
                        });
                    });
                }
            },
        ))
        .on_viewport_change(cx.listener(|this, next: &CanvasViewport, _, cx| {
            this.viewport = *next;
            cx.notify();
        }))
        .on_fit(cx.listener(|this, sz: &(f32, f32), _, cx| {
            this.fit_canvas(*sz, cx);
        }))
        .on_drop_paths(
            cx.listener(|this, paths: &Vec<std::path::PathBuf>, window, cx| {
                this.import_paths(paths.clone(), window, cx);
            }),
        );

    surface.into_any_element()
}
