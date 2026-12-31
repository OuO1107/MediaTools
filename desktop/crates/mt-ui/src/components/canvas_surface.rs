use crate::components::icon_button::IconButton;
use crate::icons::Icon;
use crate::theme::ActiveTokens;
use crate::tokens::{font_size, radius, space};
use gpui_kit::{
    AnyElement, App, Bounds, CursorStyle, ElementId, ExternalPaths, InteractiveElement,
    IntoElement, MouseButton, MouseDownEvent, MouseMoveEvent, ParentElement, Pixels, RenderOnce,
    Role, ScrollDelta, ScrollEvent, SharedString, StatefulInteractiveElement, Styled,
    TestSupportExt as _, Window, canvas, div, prelude::FluentBuilder as _, px,
};
use std::cell::Cell;
use std::path::PathBuf;
use std::rc::Rc;

/// 画布视口变换参数（纯数值模型，供照片拼图/水印等可缩放画布共用）。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CanvasViewport {
    pub zoom: f32,
    pub pan_x: f32,
    pub pan_y: f32,
    pub min_zoom: f32,
    pub max_zoom: f32,
}

impl Default for CanvasViewport {
    fn default() -> Self {
        Self {
            zoom: 1.0,
            pan_x: 0.0,
            pan_y: 0.0,
            min_zoom: 0.1,
            max_zoom: 8.0,
        }
    }
}

impl CanvasViewport {
    pub fn world_to_screen(&self, wx: f32, wy: f32) -> (f32, f32) {
        (wx * self.zoom + self.pan_x, wy * self.zoom + self.pan_y)
    }

    pub fn screen_to_world(&self, sx: f32, sy: f32) -> (f32, f32) {
        let z = self.zoom.max(0.001);
        ((sx - self.pan_x) / z, (sy - self.pan_y) / z)
    }

    /// 以画布局部坐标 `(anchor_x, anchor_y)` 为不动点进行缩放。
    pub fn zoom_at(&self, anchor_x: f32, anchor_y: f32, factor: f32) -> Self {
        let next_zoom = (self.zoom * factor).clamp(self.min_zoom, self.max_zoom);
        let (wx, wy) = self.screen_to_world(anchor_x, anchor_y);
        Self {
            zoom: next_zoom,
            pan_x: anchor_x - wx * next_zoom,
            pan_y: anchor_y - wy * next_zoom,
            ..*self
        }
    }

    /// 计算将内容尺寸 `(content_w, content_h)` 完整适应到视口内并居中的变换。
    pub fn fit_bounds(
        &self,
        viewport_w: f32,
        viewport_h: f32,
        content_w: f32,
        content_h: f32,
        padding: f32,
    ) -> Self {
        if content_w <= 1.0 || content_h <= 1.0 || viewport_w <= 1.0 || viewport_h <= 1.0 {
            return Self::default();
        }
        let avail_w = (viewport_w - padding * 2.0).max(32.0);
        let avail_h = (viewport_h - padding * 2.0).max(32.0);
        let zoom = (avail_w / content_w)
            .min(avail_h / content_h)
            .clamp(self.min_zoom, self.max_zoom);
        let pan_x = (viewport_w - content_w * zoom) * 0.5;
        let pan_y = (viewport_h - content_h * zoom) * 0.5;
        Self {
            zoom,
            pan_x,
            pan_y,
            ..*self
        }
    }
}

type ViewportChangeHandler = Rc<dyn Fn(&CanvasViewport, &mut Window, &mut App) + 'static>;
type FitHandler = Rc<dyn Fn(&(f32, f32), &mut Window, &mut App) + 'static>;
type DropPathsHandler = Rc<dyn Fn(&Vec<PathBuf>, &mut Window, &mut App) + 'static>;
type BoundsHandler = Rc<dyn Fn(&Bounds<Pixels>, &mut Window, &mut App) + 'static>;

/// 可缩放、可平移、支持外部文件拖入的媒体画布舞台容器（含悬浮缩放条）。
#[derive(IntoElement)]
pub struct CanvasSurface {
    id: SharedString,
    viewport: CanvasViewport,
    space_panning: bool,
    show_zoom_bar: bool,
    zoom_in_id: SharedString,
    zoom_out_id: SharedString,
    zoom_fit_id: SharedString,
    content: Option<AnyElement>,
    overlay: Option<AnyElement>,
    on_viewport_change: Option<ViewportChangeHandler>,
    on_fit: Option<FitHandler>,
    on_drop_paths: Option<DropPathsHandler>,
    on_bounds: Option<BoundsHandler>,
}

impl CanvasSurface {
    pub fn new(id: impl Into<SharedString>, viewport: CanvasViewport) -> Self {
        let id = id.into();
        Self {
            zoom_in_id: format!("{id}-zoom-in").into(),
            zoom_out_id: format!("{id}-zoom-out").into(),
            zoom_fit_id: format!("{id}-zoom-fit").into(),
            id,
            viewport,
            space_panning: false,
            show_zoom_bar: true,
            content: None,
            overlay: None,
            on_viewport_change: None,
            on_fit: None,
            on_drop_paths: None,
            on_bounds: None,
        }
    }

    pub fn space_panning(mut self, panning: bool) -> Self {
        self.space_panning = panning;
        self
    }

    pub fn show_zoom_bar(mut self, show: bool) -> Self {
        self.show_zoom_bar = show;
        self
    }

    pub fn zoom_button_ids(
        mut self,
        zoom_out: impl Into<SharedString>,
        zoom_in: impl Into<SharedString>,
        zoom_fit: impl Into<SharedString>,
    ) -> Self {
        self.zoom_out_id = zoom_out.into();
        self.zoom_in_id = zoom_in.into();
        self.zoom_fit_id = zoom_fit.into();
        self
    }

    pub fn content(mut self, element: impl IntoElement) -> Self {
        self.content = Some(element.into_any_element());
        self
    }

    pub fn overlay(mut self, element: impl IntoElement) -> Self {
        self.overlay = Some(element.into_any_element());
        self
    }

    pub fn on_viewport_change(
        mut self,
        handler: impl Fn(&CanvasViewport, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_viewport_change = Some(Rc::new(handler));
        self
    }

    pub fn on_fit(
        mut self,
        handler: impl Fn(&(f32, f32), &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_fit = Some(Rc::new(handler));
        self
    }

    pub fn on_drop_paths(
        mut self,
        handler: impl Fn(&Vec<PathBuf>, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_drop_paths = Some(Rc::new(handler));
        self
    }

    pub fn on_bounds(
        mut self,
        handler: impl Fn(&Bounds<Pixels>, &mut Window, &mut App) + 'static,
    ) -> Self {
        self.on_bounds = Some(Rc::new(handler));
        self
    }
}

impl RenderOnce for CanvasSurface {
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
        let pan_drag_state = window.use_keyed_state(
            ElementId::NamedChild(elem_id.clone().into(), "pan-drag".into()),
            cx,
            |_, _| Option::<(f32, f32, f32, f32)>::None,
        );

        let bounds_writer = bounds_cell.clone();
        let on_bounds = self.on_bounds;
        let probe = canvas(
            move |bounds, window, cx| {
                bounds_writer.set(bounds);
                if let Some(cb) = on_bounds {
                    cb(&bounds, window, cx);
                }
            },
            |_, _, _, _| {},
        )
        .absolute()
        .inset_0();

        let viewport = self.viewport;
        let mut stage = div()
            .id(elem_id)
            .test_support()
            .role(Role::Region)
            .accessibility_id(self.id)
            .aria_label("画布区域")
            .relative()
            .size_full()
            .overflow_hidden()
            .rounded(px(radius::CARD))
            .bg(tokens.surface.media_stage)
            .border_1()
            .border_color(tokens.border.media_rim)
            .when(self.space_panning, |d| d.cursor(CursorStyle::OpenHand))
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

        if let Some(on_vp) = self.on_viewport_change.clone() {
            let bounds_wheel = bounds_cell.clone();
            let on_vp_wheel = on_vp.clone();
            stage = stage.on_scroll(move |ev: &ScrollEvent, window, cx| {
                let dy = match ev.delta {
                    ScrollDelta::Lines(pt) | ScrollDelta::Pages(pt) => pt.y,
                    ScrollDelta::Pixels(pt) => f32::from(pt.y),
                };
                if dy.abs() <= 0.01 {
                    return;
                }
                let b = bounds_wheel.get();
                let lx = f32::from(ev.position.x - b.left());
                let ly = f32::from(ev.position.y - b.top());
                let factor = if dy > 0.0 { 1.1 } else { 1.0 / 1.1 };
                let next = viewport.zoom_at(lx, ly, factor);
                on_vp_wheel(&next, window, cx);
            });

            // 中键或按住 Space+左键拖动画布平移
            let pan_down_mid = pan_drag_state.clone();
            stage = stage.on_mouse_down(MouseButton::Middle, move |ev: &MouseDownEvent, _, cx| {
                pan_down_mid.update(cx, |s, _| {
                    *s = Some((
                        f32::from(ev.position.x),
                        f32::from(ev.position.y),
                        viewport.pan_x,
                        viewport.pan_y,
                    ));
                });
            });

            if self.space_panning {
                let pan_down_left = pan_drag_state.clone();
                stage =
                    stage.on_mouse_down(MouseButton::Left, move |ev: &MouseDownEvent, _, cx| {
                        pan_down_left.update(cx, |s, _| {
                            *s = Some((
                                f32::from(ev.position.x),
                                f32::from(ev.position.y),
                                viewport.pan_x,
                                viewport.pan_y,
                            ));
                        });
                    });
            }

            let pan_move = pan_drag_state.clone();
            let on_vp_move = on_vp;
            stage = stage.on_mouse_move(move |ev: &MouseMoveEvent, window, cx| {
                if let Some((sx, sy, base_x, base_y)) = *pan_move.read(cx) {
                    if ev.pressed_button.is_none() {
                        pan_move.update(cx, |s, _| *s = None);
                        return;
                    }
                    let next = CanvasViewport {
                        pan_x: base_x + (f32::from(ev.position.x) - sx),
                        pan_y: base_y + (f32::from(ev.position.y) - sy),
                        ..viewport
                    };
                    on_vp_move(&next, window, cx);
                }
            });

            let pan_up_l = pan_drag_state.clone();
            let pan_up_m = pan_drag_state;
            stage = stage
                .on_mouse_up(MouseButton::Left, move |_, _, cx| {
                    pan_up_l.update(cx, |s, _| *s = None);
                })
                .on_mouse_up(MouseButton::Middle, move |_, _, cx| {
                    pan_up_m.update(cx, |s, _| *s = None);
                });
        }

        if let Some(content) = self.content {
            stage = stage.child(content);
        }

        if let Some(overlay) = self.overlay {
            stage = stage.child(overlay);
        }

        if self.show_zoom_bar {
            let pct_text = format!("{}%", (viewport.zoom * 100.0).round() as i32);
            let mut bar = div()
                .absolute()
                .right(px(space::MD))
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
                .occlude();

            let mut out_btn = IconButton::new(self.zoom_out_id, Icon::ZoomOut, "缩小画布").ghost();
            let mut in_btn = IconButton::new(self.zoom_in_id, Icon::ZoomIn, "放大画布").ghost();
            let mut fit_btn = IconButton::new(self.zoom_fit_id, Icon::Maximize, "适应窗口").ghost();

            if let Some(on_vp) = self.on_viewport_change.clone() {
                let b_out = bounds_cell.clone();
                let vp_out = on_vp.clone();
                out_btn = out_btn.on_click(move |_, window, cx| {
                    let b = b_out.get();
                    let next = viewport.zoom_at(
                        f32::from(b.size.width) * 0.5,
                        f32::from(b.size.height) * 0.5,
                        1.0 / 1.15,
                    );
                    vp_out(&next, window, cx);
                });
                let b_in = bounds_cell.clone();
                in_btn = in_btn.on_click(move |_, window, cx| {
                    let b = b_in.get();
                    let next = viewport.zoom_at(
                        f32::from(b.size.width) * 0.5,
                        f32::from(b.size.height) * 0.5,
                        1.15,
                    );
                    on_vp(&next, window, cx);
                });
            }

            if let Some(on_fit) = self.on_fit {
                let b_fit = bounds_cell;
                fit_btn = fit_btn.on_click(move |_, window, cx| {
                    let b = b_fit.get();
                    let sz = (f32::from(b.size.width), f32::from(b.size.height));
                    on_fit(&sz, window, cx);
                });
            }

            bar = bar
                .child(out_btn)
                .child(
                    div()
                        .min_w(px(46.0))
                        .text_center()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(pct_text),
                )
                .child(in_btn)
                .child(fit_btn);

            stage = stage.child(bar);
        }

        stage
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn canvas_viewport_zoom_keeps_anchor_fixed_and_fits_bounds() {
        let vp = CanvasViewport::default();
        let (wx, wy) = vp.screen_to_world(200.0, 150.0);
        assert_eq!((wx, wy), (200.0, 150.0));

        let zoomed = vp.zoom_at(200.0, 150.0, 2.0);
        let (sx, sy) = zoomed.world_to_screen(wx, wy);
        assert!((sx - 200.0).abs() < 1e-3);
        assert!((sy - 150.0).abs() < 1e-3);

        let fitted = vp.fit_bounds(800.0, 600.0, 1600.0, 800.0, 40.0);
        assert!((fitted.zoom - (720.0 / 1600.0)).abs() < 1e-4);
        assert!(fitted.pan_x >= 39.0);
        assert!(fitted.pan_y > 40.0);
    }
}
