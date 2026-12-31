use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    AppContext as _, Bounds, Context, Entity, FocusHandle, Focusable, Pixels, RenderImage,
    SharedString, Subscription, Task, Window,
};
use mt_backend::CancelToken;
use mt_contract::photo_layout::{
    LayoutBounds, LayoutExportSettings, LayoutMode, LayoutModeState, LayoutPhoto,
    PhotoWatermarkState,
};
use mt_platform::FileFilter;
use mt_services::{
    ExportOutcome, MixedImportChoice, PhotoLayoutService, PhotoLayoutStateFiles,
    split_by_orientation,
};
use mt_ui::{
    CANVAS_BG_PRESETS, CanvasViewport, ConfirmSpec, InputEvent, InputState, confirm, parse_hex_rgb,
};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::Arc;

#[derive(Debug, Clone)]
pub struct DragReorderState {
    pub from_index: usize,
    pub hover_slot: usize,
    pub start_x: f32,
    pub start_y: f32,
    pub active: bool,
}

#[derive(Debug, Clone)]
pub struct PendingMixedImport {
    pub landscape: Vec<LayoutPhoto>,
    pub portrait: Vec<LayoutPhoto>,
}

pub struct PhotoLayoutPage {
    pub layout: LayoutModeState,
    pub landscape: Vec<LayoutPhoto>,
    pub portrait: Vec<LayoutPhoto>,
    pub showing_portrait: bool,
    pub canvas_bounds: LayoutBounds,
    pub watermark: PhotoWatermarkState,
    pub export_settings: LayoutExportSettings,
    pub state_files: Option<PhotoLayoutStateFiles>,

    pub viewport: CanvasViewport,
    pub last_stage_bounds: Bounds<Pixels>,
    pub needs_initial_fit: bool,
    pub space_held: bool,
    pub drag_reorder: Option<DragReorderState>,
    pub editing_crop_index: Option<usize>,
    pub crop_pan_drag: Option<(usize, f32, f32, f64, f64)>,

    pub previews: HashMap<String, Arc<RenderImage>>,
    pub pending_mixed_import: Option<PendingMixedImport>,
    pub import_summary_text: String,
    pub import_summary_tooltip: String,
    pub resolved_grid: (i32, i32),
    pub print_hint_text: String,
    pub watermark_open: bool,
    /// 预览面板/导出结果 Reveal 动效代次（导入或导出结束后递增重放）。
    pub reveal_gen: u64,

    pub undo_stack: Vec<String>,
    pub redo_stack: Vec<String>,

    pub is_importing: bool,
    pub is_exporting: bool,
    pub status_banner: Option<(mt_ui::NoticeSeverity, String, String)>,
    export_cancel: Option<CancelToken>,

    // 受控输入（构造时创建，回填时以 syncing_inputs 阻断回路）
    pub focus_handle: FocusHandle,
    pub bg_color_input: Entity<InputState>,
    pub bg_color_error: Option<SharedString>,
    syncing_inputs: bool,
    _subs: Vec<Subscription>,
    bg_tasks: Vec<Task<()>>,
    decode_task: Option<Task<()>>,
    export_task: Option<Task<()>>,
}

impl PhotoLayoutPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let default_bg = CANVAS_BG_PRESETS[0].hex.to_string();
        let bg_color_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder(CANVAS_BG_PRESETS[0].hex);
            s.set_value(default_bg, window, cx);
            s
        });

        let mut subs = Vec::new();
        subs.push(
            cx.subscribe_in(&bg_color_input, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(
                    ev,
                    InputEvent::Change | InputEvent::Blur | InputEvent::PressEnter { .. }
                ) {
                    let raw = state.read(cx).value().to_string();
                    this.on_bg_color_edited(raw, cx);
                }
            }),
        );

        let focus_handle = cx.focus_handle();
        let mut page = Self {
            layout: LayoutModeState::default(),
            landscape: Vec::new(),
            portrait: Vec::new(),
            showing_portrait: false,
            canvas_bounds: LayoutBounds::default(),
            watermark: PhotoWatermarkState::default(),
            export_settings: LayoutExportSettings::default(),
            state_files: None,
            viewport: CanvasViewport::default(),
            last_stage_bounds: Bounds::default(),
            needs_initial_fit: false,
            space_held: false,
            drag_reorder: None,
            editing_crop_index: None,
            crop_pan_drag: None,
            previews: HashMap::new(),
            pending_mixed_import: None,
            import_summary_text: "尚未导入".into(),
            import_summary_tooltip: String::new(),
            resolved_grid: (0, 0),
            print_hint_text: String::new(),
            watermark_open: false,
            reveal_gen: 0,
            undo_stack: Vec::new(),
            redo_stack: Vec::new(),
            is_importing: false,
            is_exporting: false,
            status_banner: None,
            export_cancel: None,
            focus_handle: focus_handle.clone(),
            bg_color_input,
            bg_color_error: None,
            syncing_inputs: false,
            _subs: subs,
            bg_tasks: Vec::new(),
            decode_task: None,
            export_task: None,
        };
        window.focus(&focus_handle, cx);
        page.load_initial_state(window, cx);
        page
    }

    pub fn active_photos(&self) -> &[LayoutPhoto] {
        if self.showing_portrait {
            &self.portrait
        } else {
            &self.landscape
        }
    }

    pub fn active_photos_mut(&mut self) -> &mut Vec<LayoutPhoto> {
        if self.showing_portrait {
            &mut self.portrait
        } else {
            &mut self.landscape
        }
    }

    pub fn total_photo_count(&self) -> usize {
        self.landscape.len() + self.portrait.len()
    }

    pub fn active_mode(&self) -> LayoutMode {
        LayoutMode::from_i32(self.layout.mode)
    }

    pub fn load_initial_state(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let svc = cx.global::<AppState>().photo_layout.clone();
        let config_dir = cx.global::<AppState>().platform.paths.config_dir();
        let task = cx.spawn_in(window, async move |this, cx| {
            let snap = cx
                .background_executor()
                .spawn(async move { svc.load_state(&config_dir) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| {
                page.layout = snap.layout;
                page.landscape = snap.landscape;
                page.portrait = snap.portrait;
                page.showing_portrait = page.layout.portrait && !page.portrait.is_empty()
                    || page.landscape.is_empty() && !page.portrait.is_empty();
                page.watermark = snap.watermark;
                page.export_settings = snap.export_settings;
                page.state_files = Some(snap.paths);
                page.sync_inputs(window, cx);
                let has_active = !page.active_photos().is_empty();
                page.needs_initial_fit = has_active;
                page.recompute_layout_and_hints(has_active, window, cx);
                page.schedule_preview_decoding(window, cx);
                cx.notify();
            });
        });
        self.bg_tasks.push(task);
    }

    fn sync_inputs(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.syncing_inputs = true;
        let bg = if self.export_settings.background_color_hex.trim().is_empty() {
            CANVAS_BG_PRESETS[0].hex.to_string()
        } else {
            self.export_settings.background_color_hex.clone()
        };
        self.bg_color_input
            .update(cx, |s, cx| s.set_value(bg, window, cx));
        self.syncing_inputs = false;
    }

    pub fn pick_watermark_image(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new(
            "水印图片 (*.png;*.svg;*.webp)",
            "*.png;*.svg;*.webp",
        )];
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_files("选择水印图片", &filters, false) })
                .await;
            if let Some(first) = picked.into_iter().next() {
                let s = first.to_string_lossy().into_owned();
                let _ = this.update(cx, |page, cx| {
                    page.watermark.source_path = s;
                    page.persist_watermark(cx);
                    cx.notify();
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn pick_photos(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new(
            "图片文件",
            "*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tif;*.tiff;*.heic",
        )];
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_files("选择要拼版的照片", &filters, true) })
                .await;
            if !picked.is_empty() {
                let _ = this.update_in(cx, |page, window, cx| {
                    page.import_paths(picked, window, cx);
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn pick_folder(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择照片目录（单层导入）") })
                .await;
            if let Some(dir) = picked {
                let _ = this.update_in(cx, |page, window, cx| {
                    page.import_paths(vec![dir], window, cx);
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn import_paths(
        &mut self,
        paths: Vec<PathBuf>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if paths.is_empty() || self.is_exporting {
            return;
        }
        let inputs: Vec<String> = paths
            .into_iter()
            .map(|p| p.to_string_lossy().into_owned())
            .collect();
        let known: Vec<String> = self
            .landscape
            .iter()
            .chain(self.portrait.iter())
            .map(|p| p.source_path.clone())
            .collect();
        let svc = cx.global::<AppState>().photo_layout.clone();

        self.is_importing = true;
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            let probed = cx
                .background_executor()
                .spawn(async move { svc.import_and_probe(&inputs, &known) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| {
                page.is_importing = false;
                match probed {
                    Ok(photos) if photos.is_empty() => {
                        AppState::toast(
                            ToastSpec::new("未发现可新增的支持图片", ToastSeverity::Info),
                            cx,
                        );
                    }
                    Ok(photos) => {
                        let (land, port) = split_by_orientation(photos);
                        if !land.is_empty() && !port.is_empty() {
                            page.pending_mixed_import = Some(PendingMixedImport {
                                landscape: land,
                                portrait: port,
                            });
                        } else {
                            page.commit_imported_photos(land, port, window, cx);
                        }
                    }
                    Err(err) => {
                        page.status_banner =
                            Some((mt_ui::NoticeSeverity::Error, "导入失败".into(), err.clone()));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn resolve_mixed_import(
        &mut self,
        choice: MixedImportChoice,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(pending) = self.pending_mixed_import.take() else {
            return;
        };
        match choice {
            MixedImportChoice::Landscape => {
                self.commit_imported_photos(pending.landscape, Vec::new(), window, cx);
            }
            MixedImportChoice::Portrait => {
                self.commit_imported_photos(Vec::new(), pending.portrait, window, cx);
            }
            MixedImportChoice::Both => {
                self.commit_imported_photos(pending.landscape, pending.portrait, window, cx);
            }
            MixedImportChoice::Cancel => {}
        }
        cx.notify();
    }

    fn commit_imported_photos(
        &mut self,
        land: Vec<LayoutPhoto>,
        port: Vec<LayoutPhoto>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let added = land.len() + port.len();
        if added == 0 {
            return;
        }
        self.push_undo_snapshot(cx);
        let had_landscape = !self.landscape.is_empty();
        self.landscape.extend(land);
        self.portrait.extend(port);
        if !had_landscape && self.landscape.is_empty() && !self.portrait.is_empty() {
            self.showing_portrait = true;
            self.layout.portrait = true;
        } else if !self.landscape.is_empty() && !self.showing_portrait {
            self.layout.portrait = false;
        }
        self.status_banner = None;
        self.reveal_gen = self.reveal_gen.wrapping_add(1);
        self.recompute_layout_and_hints(true, window, cx);
        self.schedule_preview_decoding(window, cx);
        self.persist_canvas(cx);
        AppState::toast(
            ToastSpec::new(format!("已导入 {added} 张照片"), ToastSeverity::Info),
            cx,
        );
        cx.notify();
    }

    pub fn set_mode(&mut self, mode: LayoutMode, window: &mut Window, cx: &mut Context<Self>) {
        if self.layout.mode == mode.as_i32() {
            return;
        }
        self.push_undo_snapshot(cx);
        self.layout.mode = mode.as_i32();
        self.editing_crop_index = None;
        self.recompute_layout_and_hints(true, window, cx);
        self.persist_canvas(cx);
    }

    pub fn set_showing_portrait(
        &mut self,
        portrait: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.showing_portrait == portrait {
            return;
        }
        self.showing_portrait = portrait;
        self.layout.portrait = portrait;
        self.editing_crop_index = None;
        self.recompute_layout_and_hints(true, window, cx);
        self.schedule_preview_decoding(window, cx);
        self.persist_canvas(cx);
    }

    pub fn set_gap(&mut self, gap: i32, window: &mut Window, cx: &mut Context<Self>) {
        let clamped = gap.clamp(0, 200);
        if self.layout.gap == clamped {
            return;
        }
        self.push_undo_snapshot(cx);
        self.layout.gap = clamped;
        self.recompute_layout_and_hints(false, window, cx);
        self.persist_canvas(cx);
    }

    pub fn set_grid_rows_or_cols(
        &mut self,
        change_rows: bool,
        value: i32,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let svc = cx.global::<AppState>().photo_layout.clone();
        let active_count = self.active_photos().len() as i32;
        let (rows, cols) = svc.update_grid_dimension(
            self.layout.rows,
            self.layout.columns,
            change_rows,
            value,
            active_count,
        );
        if rows == self.layout.rows && cols == self.layout.columns {
            return;
        }
        self.push_undo_snapshot(cx);
        self.layout.rows = rows;
        self.layout.columns = cols;
        self.recompute_layout_and_hints(false, window, cx);
        self.persist_canvas(cx);
    }

    pub fn reorder_photo(
        &mut self,
        from: usize,
        slot: usize,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let count = self.active_photos().len();
        let svc = cx.global::<AppState>().photo_layout.clone();
        let Some(to) = svc.move_index(from as i32, slot as i32, count as i32) else {
            return;
        };
        if to == from || from >= count || to >= count {
            return;
        }
        self.push_undo_snapshot(cx);
        let photos = self.active_photos_mut();
        let item = photos.remove(from);
        photos.insert(to, item);
        self.recompute_layout_and_hints(false, window, cx);
        self.persist_canvas(cx);
    }

    pub fn zoom_crop_cell(&mut self, index: usize, factor: f64, cx: &mut Context<Self>) {
        if self.active_mode() != LayoutMode::Grid {
            return;
        }
        if let Some(photo) = self.active_photos_mut().get_mut(index) {
            photo.image_scale = (photo.image_scale * factor).clamp(1.0, 6.0);
            if photo.image_scale <= 1.001 {
                photo.image_scale = 1.0;
                photo.image_offset_x = 0.0;
                photo.image_offset_y = 0.0;
            }
            self.persist_canvas(cx);
            cx.notify();
        }
    }

    pub fn pan_crop_cell(&mut self, index: usize, ox: f64, oy: f64, cx: &mut Context<Self>) {
        if let Some(photo) = self.active_photos_mut().get_mut(index) {
            photo.image_offset_x = ox.clamp(-1.0, 1.0);
            photo.image_offset_y = oy.clamp(-1.0, 1.0);
            cx.notify();
        }
    }

    pub fn reset_crop_cell(&mut self, index: usize, cx: &mut Context<Self>) {
        self.push_undo_snapshot(cx);
        if let Some(photo) = self.active_photos_mut().get_mut(index) {
            photo.image_scale = 1.0;
            photo.image_offset_x = 0.0;
            photo.image_offset_y = 0.0;
            self.persist_canvas(cx);
            cx.notify();
        }
    }

    pub fn fit_canvas(&mut self, stage_size: (f32, f32), cx: &mut Context<Self>) {
        let (w, h) = if stage_size.0 > 10.0 && stage_size.1 > 10.0 {
            stage_size
        } else {
            (
                f32::from(self.last_stage_bounds.size.width),
                f32::from(self.last_stage_bounds.size.height),
            )
        };
        if w <= 10.0 || h <= 10.0 {
            self.needs_initial_fit = !self.active_photos().is_empty();
            cx.notify();
            return;
        }
        self.needs_initial_fit = false;
        if self.canvas_bounds.width > 1.0 && self.canvas_bounds.height > 1.0 {
            self.viewport = self.viewport.fit_bounds(
                w,
                h,
                self.canvas_bounds.width as f32,
                self.canvas_bounds.height as f32,
                32.0,
            );
        } else {
            self.viewport = CanvasViewport::default();
        }
        cx.notify();
    }

    /// 缩放条按钮：围绕画布中心缩放并保持居中。
    pub fn zoom_canvas_by(&mut self, factor: f32, cx: &mut Context<Self>) {
        let w = f32::from(self.last_stage_bounds.size.width);
        let h = f32::from(self.last_stage_bounds.size.height);
        let (w, h) = if w > 10.0 && h > 10.0 {
            (w, h)
        } else {
            (
                self.canvas_bounds.width as f32,
                self.canvas_bounds.height as f32,
            )
        };
        if w <= 10.0 || h <= 10.0 {
            return;
        }
        self.viewport = self.viewport.zoom_at(w * 0.5, h * 0.5, factor);
        cx.notify();
    }

    pub fn undo(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.undo_stack.is_empty() {
            return;
        }
        let svc = cx.global::<AppState>().photo_layout.clone();
        let cur = svc.capture_undo(&self.layout, self.active_photos());
        if let Some((restored_layout, restored_photos)) =
            svc.apply_history(&mut self.undo_stack, &mut self.redo_stack, true, cur)
        {
            self.layout = restored_layout;
            *self.active_photos_mut() = restored_photos;
            self.recompute_layout_and_hints(false, window, cx);
            self.persist_canvas(cx);
        }
    }

    pub fn redo(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.redo_stack.is_empty() {
            return;
        }
        let svc = cx.global::<AppState>().photo_layout.clone();
        let cur = svc.capture_undo(&self.layout, self.active_photos());
        if let Some((restored_layout, restored_photos)) =
            svc.apply_history(&mut self.undo_stack, &mut self.redo_stack, false, cur)
        {
            self.layout = restored_layout;
            *self.active_photos_mut() = restored_photos;
            self.recompute_layout_and_hints(false, window, cx);
            self.persist_canvas(cx);
        }
    }

    fn push_undo_snapshot(&mut self, cx: &mut Context<Self>) {
        let svc = cx.global::<AppState>().photo_layout.clone();
        let snap = svc.capture_undo(&self.layout, self.active_photos());
        svc.record_undo(&mut self.undo_stack, &mut self.redo_stack, snap);
    }

    pub fn clear_all(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.total_photo_count() == 0 || self.is_exporting {
            return;
        }
        let ent = cx.entity().clone();
        let count = self.total_photo_count();
        confirm(
            ConfirmSpec {
                title: "清空拼版画布".into(),
                consequence: format!(
                    "将清空全部 {count} 张已导入照片与排版状态，不会删除原图文件。"
                )
                .into(),
                confirm: "清空画布".into(),
                cancel: "取消".into(),
                danger: true,
                on_confirm: Rc::new(move |window, cx| {
                    ent.update(cx, |page, cx| {
                        page.push_undo_snapshot(cx);
                        page.landscape.clear();
                        page.portrait.clear();
                        page.editing_crop_index = None;
                        page.drag_reorder = None;
                        page.drop_all_preview_images(window);
                        page.recompute_layout_and_hints(true, window, cx);
                        page.persist_canvas(cx);
                        cx.notify();
                    });
                }),
            },
            window,
            cx,
        );
    }

    pub fn set_output_width(&mut self, w: i32, window: &mut Window, cx: &mut Context<Self>) {
        let clamped = w.clamp(600, 16000);
        if self.export_settings.output_width == clamped {
            return;
        }
        self.export_settings.output_width = clamped;
        self.recompute_layout_and_hints(false, window, cx);
        self.persist_export_settings(cx);
    }

    pub fn set_export_format(&mut self, fmt: i32, cx: &mut Context<Self>) {
        self.export_settings.format = fmt;
        self.persist_export_settings(cx);
        cx.notify();
    }

    pub fn set_max_mb(&mut self, mb: f64, cx: &mut Context<Self>) {
        self.export_settings.maximum_file_size_megabytes = mb.clamp(0.0, 200.0);
        self.persist_export_settings(cx);
        cx.notify();
    }

    pub fn set_ppi(&mut self, ppi: i32, window: &mut Window, cx: &mut Context<Self>) {
        self.export_settings.ppi = ppi.clamp(72, 600);
        self.recompute_layout_and_hints(false, window, cx);
        self.persist_export_settings(cx);
    }

    pub fn set_transparent_bg(&mut self, v: bool, cx: &mut Context<Self>) {
        self.export_settings.transparent_background = v;
        self.persist_export_settings(cx);
        cx.notify();
    }

    pub fn pick_bg_color_preset(
        &mut self,
        hex: SharedString,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.bg_color_error = None;
        self.syncing_inputs = true;
        self.bg_color_input
            .update(cx, |s, cx| s.set_value(hex.clone(), window, cx));
        self.syncing_inputs = false;
        self.export_settings.background_color_hex = hex.to_string();
        self.persist_export_settings(cx);
        cx.notify();
    }

    fn on_bg_color_edited(&mut self, raw: String, cx: &mut Context<Self>) {
        if parse_hex_rgb(&raw).is_none() {
            self.bg_color_error = Some("请输入 6 位十六进制颜色".into());
            cx.notify();
            return;
        }
        self.bg_color_error = None;
        let normalized = if raw.trim().starts_with('#') {
            raw.trim().to_ascii_uppercase()
        } else {
            format!("#{}", raw.trim().to_ascii_uppercase())
        };
        self.export_settings.background_color_hex = normalized;
        self.persist_export_settings(cx);
        cx.notify();
    }

    pub fn choose_output_dir(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择拼版导出目录") })
                .await;
            if let Some(dir) = picked {
                let s = dir.to_string_lossy().into_owned();
                let _ = this.update(cx, |page, cx| {
                    page.export_settings.output_directory = s;
                    page.persist_export_settings(cx);
                    cx.notify();
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn open_output_dir(&self, cx: &mut Context<Self>) {
        let all_sources: Vec<String> = self
            .landscape
            .iter()
            .chain(self.portrait.iter())
            .map(|p| p.source_path.clone())
            .collect();
        let svc = cx.global::<AppState>().photo_layout.clone();
        if let Some(dir) =
            svc.resolve_output_directory(&self.export_settings.output_directory, &all_sources)
        {
            let _ = std::fs::create_dir_all(&dir);
            let _ = cx
                .global::<AppState>()
                .platform
                .shell
                .open_folder(Path::new(&dir));
        }
    }

    pub fn reset_output_dir(&mut self, cx: &mut Context<Self>) {
        self.export_settings.output_directory.clear();
        self.persist_export_settings(cx);
        cx.notify();
    }

    pub fn start_export(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            if let Some(cancel) = &self.export_cancel {
                cancel.cancel();
            }
            return;
        }
        if self.total_photo_count() == 0 {
            AppState::toast(
                ToastSpec::new("请先导入照片再导出拼版", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        let hub = cx.global::<AppState>().task_hub.clone();
        let task_handle = match hub.begin(PageId::PhotoLayout, "导出拼版长图", true) {
            Ok(h) => h,
            Err(e) => {
                AppState::toast(
                    ToastSpec::new(format!("无法启动导出：{e}"), ToastSeverity::Warning),
                    cx,
                );
                return;
            }
        };

        let cancel = task_handle.shutdown();
        self.export_cancel = Some(cancel.clone());
        self.is_exporting = true;
        self.status_banner = None;
        cx.notify();

        let svc = cx.global::<AppState>().photo_layout.clone();
        let land = self.landscape.clone();
        let port = self.portrait.clone();
        let layout = self.layout.clone();
        let settings = self.export_settings.clone();
        let wm = if (self.watermark.top_enabled || self.watermark.bottom_enabled)
            && !self.watermark.source_path.trim().is_empty()
        {
            Some(self.watermark.clone())
        } else {
            None
        };

        let task = cx.spawn_in(window, async move |this, cx| {
            let outcome = cx
                .background_executor()
                .spawn(async move {
                    svc.export_all(&land, &port, &layout, &settings, wm.as_ref(), cancel)
                })
                .await;
            drop(task_handle);
            let _ = this.update_in(cx, |page, window, cx| {
                page.is_exporting = false;
                page.export_cancel = None;
                match outcome {
                    ExportOutcome::Done {
                        generated,
                        total_bytes,
                    } => {
                        let mb = total_bytes as f64 / (1024.0 * 1024.0);
                        let msg = format!(
                            "已导出 {} 张拼版图（共 {:.2} MB）",
                            generated.len(),
                            mb
                        );
                        page.status_banner = Some((
                            mt_ui::NoticeSeverity::Success,
                            "导出完成".into(),
                            msg.clone(),
                        ));
                        AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                        if let Some(first) = generated.first() {
                            let _ = cx
                                .global::<AppState>()
                                .platform
                                .shell
                                .reveal_file(Path::new(first));
                        }
                    }
                    ExportOutcome::PngExceedsLimit { max_mb, actual_mb } => {
                        let ent = cx.entity().clone();
                        confirm(
                            ConfirmSpec {
                                title: "PNG 文件超出体积上限".into(),
                                consequence: format!(
                                    "当前 PNG 导出结果约 {actual_mb:.1} MB，超过设定的 {max_mb:.1} MB 上限。是否切换为 JPG 格式并立即重新导出？"
                                )
                                .into(),
                                confirm: "改用 JPG 重导".into(),
                                cancel: "先取消（手动调小宽度）".into(),
                                danger: false,
                                on_confirm: Rc::new(move |window, cx| {
                                    ent.update(cx, |p, cx| {
                                        p.export_settings.format = 0;
                                        p.persist_export_settings(cx);
                                        p.start_export(window, cx);
                                    });
                                }),
                            },
                            window,
                            cx,
                        );
                    }
                    ExportOutcome::Cancelled => {
                        page.status_banner = Some((
                            mt_ui::NoticeSeverity::Info,
                            "已取消导出".into(),
                            "已中断本次拼版导出并清理暂存文件。".into(),
                        ));
                        AppState::toast(ToastSpec::new("已取消拼版导出", ToastSeverity::Info), cx);
                    }
                    ExportOutcome::Failed(err) => {
                        page.status_banner = Some((
                            mt_ui::NoticeSeverity::Error,
                            "导出失败".into(),
                            err.clone(),
                        ));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                page.reveal_gen = page.reveal_gen.wrapping_add(1);
                cx.notify();
            });
        });
        self.export_task = Some(task);
    }

    pub fn recompute_layout_and_hints(
        &mut self,
        fit_after: bool,
        _window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let svc = cx.global::<AppState>().photo_layout.clone();
        let out_w = self.export_settings.output_width.max(600);
        let layout_copy = self.layout.clone();

        let bounds = {
            let active = self.active_photos_mut();
            svc.compute_layout(active, &layout_copy, out_w)
        };
        self.canvas_bounds = bounds;

        let active_count = self.active_photos().len() as i32;
        self.resolved_grid = svc.resolve_grid(active_count, self.layout.rows, self.layout.columns);
        self.print_hint_text = svc.print_hint(active_count, bounds, self.export_settings.ppi);

        let all_sources: Vec<String> = self
            .landscape
            .iter()
            .chain(self.portrait.iter())
            .map(|p| p.source_path.clone())
            .collect();
        let (summary, tip) = svc.import_summary(&all_sources);
        self.import_summary_text = summary;
        self.import_summary_tooltip = tip;

        if fit_after {
            self.fit_canvas((0.0, 0.0), cx);
        } else {
            cx.notify();
        }
    }

    fn schedule_preview_decoding(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let active_paths: Vec<String> = self
            .active_photos()
            .iter()
            .map(|p| p.source_path.clone())
            .collect();
        let active_set: HashSet<String> = active_paths.iter().cloned().collect();

        // 回收已不在当前分组中的 GPU 纹理缓存（GPUI_COOKBOOK §3.3）
        let stale_keys: Vec<String> = self
            .previews
            .keys()
            .filter(|k| !active_set.contains(*k))
            .cloned()
            .collect();
        for key in stale_keys {
            if let Some(old) = self.previews.remove(&key) {
                let _ = window.drop_image(old);
            }
        }

        let missing: Vec<String> = active_paths
            .iter()
            .filter(|p| !self.previews.contains_key(*p))
            .cloned()
            .collect();
        if missing.is_empty() {
            return;
        }
        let active_count = active_paths.len();
        let task = cx.spawn_in(window, async move |this, cx| {
            for path in missing {
                let decode_path = path.clone();
                let decoded = cx
                    .background_executor()
                    .spawn(async move {
                        let img =
                            PhotoLayoutService::decode_preview_bgra(&decode_path, active_count)?;
                        let buf = image::RgbaImage::from_raw(img.width, img.height, img.bgra)?;
                        Some(Arc::new(RenderImage::new(vec![image::Frame::new(buf)])))
                    })
                    .await;
                if let Some(render_img) = decoded {
                    let keep = this.update_in(cx, |page, window, cx| {
                        if let Some(old) = page.previews.insert(path, render_img) {
                            let _ = window.drop_image(old);
                        }
                        cx.notify();
                    });
                    if keep.is_err() {
                        break;
                    }
                }
            }
        });
        self.decode_task = Some(task);
    }

    pub fn drop_all_preview_images(&mut self, window: &mut Window) {
        for (_, img) in self.previews.drain() {
            let _ = window.drop_image(img);
        }
    }

    pub fn persist_canvas(&self, cx: &mut Context<Self>) {
        let Some(paths) = self.state_files.clone() else {
            return;
        };
        let svc = cx.global::<AppState>().photo_layout.clone();
        let land = self.landscape.clone();
        let port = self.portrait.clone();
        let layout = self.layout.clone();
        cx.background_spawn(async move {
            let _ = svc.save_canvas(&paths, &land, &port, &layout, None);
        })
        .detach();
    }

    pub fn persist_export_settings(&self, cx: &mut Context<Self>) {
        let Some(paths) = self.state_files.clone() else {
            return;
        };
        let svc = cx.global::<AppState>().photo_layout.clone();
        let settings = self.export_settings.clone();
        cx.background_spawn(async move {
            let _ = svc.save_export_settings(&paths, &settings, None);
        })
        .detach();
    }

    pub fn persist_watermark(&self, cx: &mut Context<Self>) {
        let Some(paths) = self.state_files.clone() else {
            return;
        };
        let svc = cx.global::<AppState>().photo_layout.clone();
        let wm = self.watermark.clone();
        cx.background_spawn(async move {
            let _ = svc.save_watermark(&paths, &wm, None);
        })
        .detach();
    }
}

impl Focusable for PhotoLayoutPage {
    fn focus_handle(&self, _cx: &gpui_kit::App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for PhotoLayoutPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        self.schedule_preview_decoding(window, cx);
        if let Some(p) = param {
            match p {
                NavParam::Paths(paths) if !paths.is_empty() => {
                    self.import_paths(paths, window, cx);
                }
                NavParam::Path(path) => {
                    self.import_paths(vec![PathBuf::from(path.as_ref())], window, cx);
                }
                _ => {}
            }
        }
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {
        self.drag_reorder = None;
        self.crop_pan_drag = None;
        self.space_held = false;
    }

    fn blocks_shell_shortcuts(&self, _cx: &gpui_kit::App) -> bool {
        self.space_held || self.drag_reorder.is_some() || self.pending_mixed_import.is_some()
    }
}
