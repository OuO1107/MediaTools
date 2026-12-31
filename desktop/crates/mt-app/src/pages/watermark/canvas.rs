use crate::pages::watermark::page::WatermarkPage;
use gpui_kit::{
    AnyElement, Context, CursorStyle, ElementId, ImageSource, InteractiveElement, IntoElement,
    MouseButton, MouseDownEvent, MouseMoveEvent, ObjectFit, ParentElement as _,
    StatefulInteractiveElement, Styled as _, StyledImage as _, TestSupportExt as _, div, img, px,
};
use mt_ui::{
    ActiveTokens as _, Button, CanvasSurface, CanvasViewport, DropZone, Icon, font_size, radius,
};

/// 水印预览只做以画布中心为锚点的缩放：忽略指针锚点平移，保证缩放后始终居中不偏移。
fn centered_zoom_viewport(next: &CanvasViewport) -> CanvasViewport {
    let mut vp = *next;
    vp.zoom = vp.zoom.clamp(0.25, 8.0);
    vp.pan_x = 0.0;
    vp.pan_y = 0.0;
    vp
}

pub fn render_preview(page: &WatermarkPage, cx: &mut Context<WatermarkPage>) -> AnyElement {
    let tokens = *cx.tokens();
    let viewport = page.viewport;

    if page.queue.is_empty() {
        let empty = div()
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .child(
                DropZone::new(
                    "WatermarkDropZone",
                    Icon::Watermark,
                    "拖入图片或文件夹",
                    "自动匹配横版和竖版水印",
                )
                .action(
                    Button::new("WatermarkEmptyAddFilesButton", "选择图片")
                        .primary()
                        .icon(Icon::FilePlus)
                        .disabled(page.is_exporting)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.pick_images(window, cx);
                        })),
                )
                .action(
                    Button::new("WatermarkEmptyAddFolderButton", "选择文件夹")
                        .secondary()
                        .icon(Icon::Folder)
                        .disabled(page.is_exporting)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.pick_folder(window, cx);
                        })),
                )
                .on_drop_paths(cx.listener(
                    |this, paths: &Vec<std::path::PathBuf>, window, cx| {
                        this.import_paths(paths.clone(), window, cx);
                    },
                )),
            )
            .into_any_element();

        return CanvasSurface::new("WatermarkPreview", viewport)
            .show_zoom_bar(false)
            .on_drop_paths(
                cx.listener(|this, paths: &Vec<std::path::PathBuf>, window, cx| {
                    this.import_paths(paths.clone(), window, cx);
                }),
            )
            .on_bounds(
                cx.listener(|this, bounds: &gpui_kit::Bounds<gpui_kit::Pixels>, _, cx| {
                    let w = f32::from(bounds.size.width);
                    let h = f32::from(bounds.size.height);
                    if (this.stage_size.0 - w).abs() > 0.5 || (this.stage_size.1 - h).abs() > 0.5 {
                        this.stage_size = (w, h);
                        cx.notify();
                    }
                }),
            )
            .on_viewport_change(cx.listener(|this, vp: &CanvasViewport, _, cx| {
                this.viewport = centered_zoom_viewport(vp);
                cx.notify();
            }))
            .content(empty)
            .into_any_element();
    }

    let Some(item) = page.selected_index.and_then(|i| page.queue.get(i)).cloned() else {
        let loading = div()
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .text_size(px(font_size::CAPTION))
            .text_color(tokens.text.tertiary)
            .child("请选择队列中的图片预览")
            .into_any_element();
        return CanvasSurface::new("WatermarkPreview", viewport)
            .show_zoom_bar(false)
            .content(loading)
            .into_any_element();
    };

    let Some(photo_img) = page.preview_image.clone() else {
        let loading = div()
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .text_size(px(font_size::CAPTION))
            .text_color(tokens.text.tertiary)
            .child("正在加载预览…")
            .into_any_element();
        return CanvasSurface::new("WatermarkPreview", viewport)
            .show_zoom_bar(false)
            .on_bounds(
                cx.listener(|this, bounds: &gpui_kit::Bounds<gpui_kit::Pixels>, _, cx| {
                    let w = f32::from(bounds.size.width);
                    let h = f32::from(bounds.size.height);
                    if (this.stage_size.0 - w).abs() > 0.5 || (this.stage_size.1 - h).abs() > 0.5 {
                        this.stage_size = (w, h);
                        cx.notify();
                    }
                }),
            )
            .content(loading)
            .into_any_element();
    };

    let stage_w = page.stage_size.0.max(1.0);
    let stage_h = page.stage_size.1.max(1.0);
    let iw = page.preview_dims.0.max(1) as f32;
    let ih = page.preview_dims.1.max(1) as f32;
    // 预留 5% 画布内边距（至少 12px），使 110% 档位仍完整落在舞台内；更高倍率以中心对称裁切。
    let pad = (stage_w.min(stage_h) * 0.05).max(12.0);
    let fit = ((stage_w - pad * 2.0) / iw)
        .min((stage_h - pad * 2.0) / ih)
        .max(0.01);
    let scale = fit * page.viewport.zoom.max(0.25);
    let disp_w = (iw * scale).max(4.0);
    let disp_h = (ih * scale).max(4.0);
    let left = (stage_w - disp_w) * 0.5;
    let top = (stage_h - disp_h) * 0.5;

    let preset = page.active_preset().cloned();
    let is_local = preset.as_ref().is_some_and(|p| p.overlay_mode == 1);
    let opacity = preset.as_ref().map(|p| p.opacity).unwrap_or(1.0) as f32;
    let fit_mode = preset.as_ref().map(|p| p.full_frame_fit).unwrap_or(0);
    let portrait = WatermarkPage::orientation_portrait(&item);

    let mut frame = div()
        .id(ElementId::Name("WatermarkPhotoFrame".into()))
        .absolute()
        .left(px(left))
        .top(px(top))
        .w(px(disp_w))
        .h(px(disp_h))
        .overflow_hidden()
        .rounded(px(radius::TAG))
        .bg(tokens.surface.inset)
        .child(
            img(ImageSource::Render(photo_img))
                .w_full()
                .h_full()
                .object_fit(ObjectFit::Contain),
        );

    if !page.original_toggle
        && let Some(preset_ref) = preset.as_ref()
        && let Some(wm_img) = page.watermark_image.clone()
    {
        let rect = page.service.calculate_rect(&item, preset_ref);
        let rx = rect.x as f32 / iw * disp_w;
        let ry = rect.y as f32 / ih * disp_h;
        let rw = (rect.width as f32 / iw * disp_w).max(4.0);
        let rh = (rect.height as f32 / ih * disp_h).max(4.0);
        let wm_fit = if is_local {
            ObjectFit::Contain
        } else if fit_mode == 1 {
            ObjectFit::Cover
        } else {
            ObjectFit::Contain
        };
        let mut wm_el = div()
            .id(ElementId::Name("WatermarkDrag".into()))
            .test_support()
            .accessibility_id("WatermarkDrag")
            .absolute()
            .left(px(rx))
            .top(px(ry))
            .w(px(rw))
            .h(px(rh))
            .opacity(opacity.clamp(0.0, 1.0))
            .overflow_hidden();

        if is_local {
            wm_el = wm_el.cursor(CursorStyle::OpenHand).on_mouse_down(
                MouseButton::Left,
                cx.listener(move |this, ev: &MouseDownEvent, _, cx| {
                    this.begin_drag(
                        f64::from(ev.position.x),
                        f64::from(ev.position.y),
                        ev.click_count,
                        portrait,
                        f64::from(disp_w),
                        f64::from(disp_h),
                        cx,
                    );
                }),
            );
        }
        wm_el = wm_el.child(
            img(ImageSource::Render(wm_img))
                .w_full()
                .h_full()
                .object_fit(wm_fit),
        );
        frame = frame.child(wm_el);
    }

    let content = div()
        .size_full()
        .relative()
        .on_mouse_move(cx.listener(|this, ev: &MouseMoveEvent, _, cx| {
            if this.drag.is_some() && ev.pressed_button == Some(MouseButton::Left) {
                this.update_drag(f64::from(ev.position.x), f64::from(ev.position.y), cx);
            }
        }))
        .on_mouse_up(
            MouseButton::Left,
            cx.listener(|this, _, _, cx| {
                this.finish_drag(cx);
            }),
        )
        .child(frame)
        .into_any_element();

    CanvasSurface::new("WatermarkPreview", page.viewport)
        .show_zoom_bar(false)
        .on_drop_paths(
            cx.listener(|this, paths: &Vec<std::path::PathBuf>, window, cx| {
                this.import_paths(paths.clone(), window, cx);
            }),
        )
        .on_bounds(
            cx.listener(|this, bounds: &gpui_kit::Bounds<gpui_kit::Pixels>, _, cx| {
                let w = f32::from(bounds.size.width);
                let h = f32::from(bounds.size.height);
                if (this.stage_size.0 - w).abs() > 0.5 || (this.stage_size.1 - h).abs() > 0.5 {
                    this.stage_size = (w, h);
                    cx.notify();
                }
            }),
        )
        .on_viewport_change(cx.listener(|this, vp: &CanvasViewport, _, cx| {
            this.viewport = centered_zoom_viewport(vp);
            cx.notify();
        }))
        .content(content)
        .into_any_element()
}
