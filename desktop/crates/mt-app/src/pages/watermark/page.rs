use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    AppContext as _, Context, Entity, FocusHandle, Focusable, RenderImage, Subscription, Task,
    Window,
};
use mt_backend::CancelToken;
use mt_contract::watermark::{
    LocalPlacementState, WatermarkOptionsState, WatermarkPresetState, WatermarkQueueItemState,
    WatermarkSlotState,
};
use mt_platform::FileFilter;
use mt_services::{ProbedWatermarkImage, SettingsDocument, SettingsService, WatermarkService};
use mt_ui::{CanvasViewport, InputEvent, InputState};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::Arc;

/// 预设命名弹窗的用途。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NameModalMode {
    New,
    Rename,
}

/// 页面内模态弹窗状态（不依赖系统对话框，云端与测试环境行为一致）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum WatermarkModal {
    None,
    PresetName {
        mode: NameModalMode,
        error: Option<String>,
    },
    DeletePreset,
    PartialExport {
        ready: usize,
        missing: usize,
    },
}

/// 预览区局部水印拖拽状态。
#[derive(Debug, Clone)]
pub struct WatermarkDragState {
    pub start_x: f64,
    pub start_y: f64,
    pub base: LocalPlacementState,
    pub portrait: bool,
    pub view_w: f64,
    pub view_h: f64,
}

pub struct WatermarkPage {
    pub options: WatermarkOptionsState,
    pub queue: Vec<WatermarkQueueItemState>,
    pub selected_index: Option<usize>,
    pub preset_open: bool,
    pub output_settings_open: bool,
    pub active_direction_portrait: bool,
    pub original_toggle: bool,
    pub viewport: CanvasViewport,
    pub stage_size: (f32, f32),
    pub preview_image: Option<Arc<RenderImage>>,
    pub preview_dims: (u32, u32),
    pub preview_key: Option<String>,
    /// 队列每张图片的真实缩略图（按 source_path 缓存），避免仅首张可见。
    pub thumbnails: HashMap<String, Arc<RenderImage>>,
    /// 导出结果/反馈卡 Reveal 动效代次（每次导出结束后递增重放）。
    pub result_reveal_gen: u64,
    pub watermark_image: Option<Arc<RenderImage>>,
    pub watermark_key: Option<String>,
    pub drag: Option<WatermarkDragState>,
    pub feedback: String,
    pub progress: Option<f32>,
    pub is_exporting: bool,
    pub output_dir: String,
    pub modal: WatermarkModal,
    pub focus_handle: FocusHandle,
    pub name_input: Entity<InputState>,
    export_cancel: Option<CancelToken>,
    pub service: Arc<WatermarkService>,
    pub settings: Arc<SettingsService>,
    next_draft_id: usize,
    _subs: Vec<Subscription>,
    bg_tasks: Vec<Task<()>>,
    decode_task: Option<Task<()>>,
    export_task: Option<Task<()>>,
}

impl WatermarkPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let state = cx.global::<AppState>();
        let service = state.watermark.clone();
        let settings = state.settings.clone();
        let doc = settings.snapshot();
        let mut options = service.load_options(&doc);
        if options.presets.is_empty() {
            options.presets.push(WatermarkPresetState {
                id: "default".to_string(),
                ..Default::default()
            });
            options.active_preset_id = "default".to_string();
        }
        if options.active_preset_id.is_empty()
            || !options
                .presets
                .iter()
                .any(|p| p.id == options.active_preset_id)
        {
            options.active_preset_id = options.presets[0].id.clone();
        }

        let focus_handle = cx.focus_handle();
        let name_input = cx.new(|cx| InputState::new(window, cx).placeholder("输入预设名称"));
        let subs = vec![
            cx.subscribe_in(&name_input, window, |_, _, ev: &InputEvent, _, cx| {
                if matches!(ev, InputEvent::PressEnter { .. } | InputEvent::Change) {
                    cx.notify();
                }
            }),
        ];
        window.focus(&focus_handle, cx);

        Self {
            options,
            queue: Vec::new(),
            selected_index: None,
            preset_open: false,
            output_settings_open: false,
            active_direction_portrait: false,
            original_toggle: false,
            viewport: CanvasViewport::default(),
            stage_size: (640.0, 420.0),
            preview_image: None,
            preview_dims: (0, 0),
            preview_key: None,
            thumbnails: HashMap::new(),
            result_reveal_gen: 0,
            watermark_image: None,
            watermark_key: None,
            drag: None,
            feedback: String::new(),
            progress: None,
            is_exporting: false,
            output_dir: String::new(),
            modal: WatermarkModal::None,
            focus_handle,
            name_input,
            export_cancel: None,
            service,
            settings,
            next_draft_id: 1,
            _subs: subs,
            bg_tasks: Vec::new(),
            decode_task: None,
            export_task: None,
        }
    }

    pub fn active_preset_index(&self) -> Option<usize> {
        if self.options.presets.is_empty() {
            return None;
        }
        if self.options.active_preset_id.is_empty() {
            return Some(0);
        }
        self.options
            .presets
            .iter()
            .position(|p| p.id == self.options.active_preset_id)
            .or(Some(0))
    }

    pub fn active_preset(&self) -> Option<&WatermarkPresetState> {
        self.active_preset_index()
            .and_then(|i| self.options.presets.get(i))
    }

    pub fn active_preset_mut(&mut self) -> Option<&mut WatermarkPresetState> {
        let idx = self.active_preset_index()?;
        self.options.presets.get_mut(idx)
    }

    pub fn active_placement(&self, portrait: bool) -> LocalPlacementState {
        self.active_preset()
            .map(|p| {
                if portrait {
                    p.portrait_slot.local_placement.clone()
                } else {
                    p.landscape_slot.local_placement.clone()
                }
            })
            .unwrap_or_default()
    }

    pub fn orientation_portrait(item: &WatermarkQueueItemState) -> bool {
        match item.override_mode {
            1 => false,
            2 => true,
            3 => false,
            _ => item.display_height > item.display_width,
        }
    }

    pub fn orientation_label(item: &WatermarkQueueItemState) -> &'static str {
        if Self::orientation_portrait(item) {
            "竖版"
        } else {
            "横版"
        }
    }

    pub fn slot_ready(&self, preset: &WatermarkPresetState, portrait: bool) -> bool {
        self.service.is_slot_ready(preset, portrait)
    }

    pub fn row_status(
        &self,
        item: &WatermarkQueueItemState,
        preset: Option<&WatermarkPresetState>,
    ) -> String {
        if item.override_mode == 3 {
            return "跳过".to_string();
        }
        if !item.status.is_empty() && item.status != "待处理" {
            return item.status.clone();
        }
        let portrait = Self::orientation_portrait(item);
        match preset {
            Some(p) if self.slot_ready(p, portrait) => "待处理".to_string(),
            _ if portrait => "缺竖版水印".to_string(),
            _ => "缺横版水印".to_string(),
        }
    }

    pub fn stats_counts(&self) -> (usize, usize, usize) {
        let preset = self.active_preset();
        let mut landscape = 0usize;
        let mut portrait = 0usize;
        let mut missing = 0usize;
        for item in &self.queue {
            if item.override_mode == 3 {
                continue;
            }
            let is_portrait = Self::orientation_portrait(item);
            if is_portrait {
                portrait += 1;
            } else {
                landscape += 1;
            }
            if let Some(p) = preset
                && !self.slot_ready(p, is_portrait)
            {
                missing += 1;
            }
        }
        (landscape, portrait, missing)
    }

    pub fn stats_text(&self) -> String {
        let (land, port, missing) = self.stats_counts();
        format!(
            "横版 {} 张 · 竖版 {} 张 · 缺水印 {} 张",
            land, port, missing
        )
    }

    pub fn persist_options(&mut self, cx: &mut Context<Self>) {
        if let Err(err) = self.service.save_options(&self.settings, &self.options) {
            AppState::toast(
                ToastSpec::new(format!("保存水印设置失败：{err}"), ToastSeverity::Warning),
                cx,
            );
        }
    }

    pub fn slot_display_path(&self, preset: &WatermarkPresetState, portrait: bool) -> String {
        self.service.slot_file_path(preset, portrait)
    }

    pub fn slot_label(&self, preset: &WatermarkPresetState, portrait: bool) -> String {
        if self.slot_ready(preset, portrait) {
            let slot = if portrait {
                &preset.portrait_slot
            } else {
                &preset.landscape_slot
            };
            let name = if !slot.original_file_name.is_empty() {
                slot.original_file_name.clone()
            } else {
                let path = self.slot_display_path(preset, portrait);
                Path::new(&path)
                    .file_name()
                    .and_then(|n| n.to_str())
                    .unwrap_or("watermark.png")
                    .to_string()
            };
            return format!("{}×{} · {}", slot.width, slot.height, name);
        }
        let slot = if portrait {
            &preset.portrait_slot
        } else {
            &preset.landscape_slot
        };
        if !slot.cached_file_name.is_empty() || !slot.original_file_name.is_empty() {
            "缓存丢失，请重新导入".to_string()
        } else {
            "选择或拖入透明 PNG".to_string()
        }
    }

    pub fn preview_slot_portrait(&self) -> bool {
        self.selected_index
            .and_then(|i| self.queue.get(i))
            .map(Self::orientation_portrait)
            .unwrap_or(self.active_direction_portrait)
    }

    pub fn select_row(&mut self, index: usize, window: &mut Window, cx: &mut Context<Self>) {
        let Some(item) = self.queue.get(index) else {
            return;
        };
        self.selected_index = Some(index);
        self.active_direction_portrait = Self::orientation_portrait(item);
        self.original_toggle = false;
        self.viewport.zoom = 1.0;
        self.viewport.pan_x = 0.0;
        self.viewport.pan_y = 0.0;
        self.schedule_preview_decode(window, cx);
        cx.notify();
    }

    pub fn schedule_preview_decode(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(item) = self.selected_index.and_then(|i| self.queue.get(i)).cloned() else {
            self.preview_image = None;
            self.preview_dims = (0, 0);
            self.preview_key = None;
            self.watermark_image = None;
            self.watermark_key = None;
            cx.notify();
            return;
        };
        let photo_path = item.source_path.clone();
        let preset = self.active_preset().cloned();
        let portrait = self.preview_slot_portrait();
        let wm_path = preset
            .as_ref()
            .map(|p| self.slot_display_path(p, portrait))
            .unwrap_or_default();
        let wm_ready = preset
            .as_ref()
            .map(|p| self.slot_ready(p, portrait))
            .unwrap_or(false);
        let photo_key = photo_path.clone();
        let wm_key = if wm_ready {
            wm_path.clone()
        } else {
            String::new()
        };

        let task = cx.spawn_in(window, async move |this, cx| {
            let (photo, wm) = cx
                .background_executor()
                .spawn(async move {
                    let photo = WatermarkService::decode_preview_bgra(&photo_path, 2048);
                    let wm = if wm_ready && !wm_path.is_empty() {
                        WatermarkService::decode_preview_bgra(&wm_path, 512)
                    } else {
                        None
                    };
                    (photo, wm)
                })
                .await;
            let _ = this.update_in(cx, |page, window, cx| {
                if photo_key != page.current_photo_path().unwrap_or_default() {
                    return;
                }
                if let Some(decoded) = photo {
                    page.preview_dims = (decoded.width, decoded.height);
                    page.preview_key = Some(photo_key);
                    if let Some(img) =
                        render_image_from_bgra(decoded.width, decoded.height, decoded.bgra)
                        && let Some(old) = page.preview_image.replace(img)
                    {
                        let _ = window.drop_image(old);
                    }
                }
                if wm_key.is_empty() {
                    page.watermark_key = None;
                    if let Some(old) = page.watermark_image.take() {
                        let _ = window.drop_image(old);
                    }
                } else if let Some(decoded) = wm {
                    page.watermark_key = Some(wm_key);
                    if let Some(img) =
                        render_image_from_bgra(decoded.width, decoded.height, decoded.bgra)
                        && let Some(old) = page.watermark_image.replace(img)
                    {
                        let _ = window.drop_image(old);
                    }
                }
                cx.notify();
            });
        });
        self.decode_task = Some(task);
    }

    fn current_photo_path(&self) -> Option<String> {
        self.selected_index
            .and_then(|i| self.queue.get(i))
            .map(|i| i.source_path.clone())
    }

    pub fn enqueue_paths(
        &mut self,
        paths: Vec<std::path::PathBuf>,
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
        let svc = self.service.clone();
        let existing: HashSet<String> = self
            .queue
            .iter()
            .map(|i| i.source_path.to_ascii_lowercase())
            .collect();
        let task = cx.spawn_in(window, async move |this, cx| {
            let probed = cx
                .background_executor()
                .spawn(async move { svc.expand_and_probe_images(&inputs) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| match probed {
                Ok(items) => page.commit_probed_items(items, existing, window, cx),
                Err(err) => {
                    page.feedback = format!("导入失败 · {err}");
                    AppState::toast(
                        ToastSpec::new(format!("导入水印图片失败：{err}"), ToastSeverity::Warning),
                        cx,
                    );
                    cx.notify();
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn import_paths(
        &mut self,
        paths: Vec<std::path::PathBuf>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.enqueue_paths(paths, window, cx);
    }

    fn commit_probed_items(
        &mut self,
        probed: Vec<ProbedWatermarkImage>,
        mut existing: HashSet<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let mut added = 0usize;
        for p in probed {
            let key = p.source_path.to_ascii_lowercase();
            if !existing.insert(key) {
                continue;
            }
            self.queue.push(WatermarkQueueItemState {
                source_path: p.source_path,
                source_root: p.source_root,
                display_width: p.width,
                display_height: p.height,
                override_mode: 0,
                status: "待处理".to_string(),
            });
            added += 1;
        }
        if added == 0 {
            AppState::toast(
                ToastSpec::new("没有可添加的新图片。", ToastSeverity::Info),
                cx,
            );
        } else {
            self.feedback = format!("已添加 {} 张图片", added);
            AppState::toast(
                ToastSpec::new(format!("已添加 {added} 张图片"), ToastSeverity::Success),
                cx,
            );
            if self.selected_index.is_none() {
                self.select_row(0, window, cx);
            }
            self.schedule_thumbnail_decodes(window, cx);
        }
        cx.notify();
    }

    /// 为队列中尚无缩略图的图片后台解码真实缩略图（最长边 160px），逐张刷新 UI。
    fn schedule_thumbnail_decodes(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let missing: Vec<String> = self
            .queue
            .iter()
            .map(|i| i.source_path.clone())
            .filter(|p| !self.thumbnails.contains_key(p))
            .collect();
        if missing.is_empty() {
            return;
        }
        let task = cx.spawn_in(window, async move |this, cx| {
            for path in missing {
                let decode_path = path.clone();
                let decoded = cx
                    .background_executor()
                    .spawn(async move { WatermarkService::decode_preview_bgra(&decode_path, 160) })
                    .await;
                let Some(decoded) = decoded else {
                    continue;
                };
                let keep = this.update_in(cx, |page, _window, cx| {
                    if !page.queue.iter().any(|i| i.source_path == path)
                        || page.thumbnails.contains_key(&path)
                    {
                        return;
                    }
                    if let Some(img) =
                        render_image_from_bgra(decoded.width, decoded.height, decoded.bgra)
                    {
                        page.thumbnails.insert(path.clone(), img);
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn pick_images(&mut self, window: &mut Window, cx: &mut Context<Self>) {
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
                .spawn(async move { dialogs.pick_files("选择要加水印的图片", &filters, true) })
                .await;
            if !picked.is_empty() {
                let _ = this.update_in(cx, |page, window, cx| {
                    page.enqueue_paths(picked, window, cx);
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
                .spawn(async move { dialogs.pick_folder("选择水印图片文件夹") })
                .await;
            if let Some(dir) = picked {
                let _ = this.update_in(cx, |page, window, cx| {
                    page.enqueue_paths(vec![dir], window, cx);
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn pick_watermark_png(
        &mut self,
        portrait: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_exporting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new("透明 PNG 图片", "*.png")];
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_files("选择透明 PNG 水印", &filters, false) })
                .await;
            if let Some(first) = picked.into_iter().next() {
                let path = first.to_string_lossy().into_owned();
                let _ = this.update_in(cx, |page, window, cx| {
                    page.select_slot_png(&path, portrait, window, cx);
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn handle_slot_drop(
        &mut self,
        paths: Vec<std::path::PathBuf>,
        portrait: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if paths.len() != 1 {
            AppState::toast(
                ToastSpec::new("请拖入一张透明 PNG。", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        let path = paths[0].to_string_lossy().into_owned();
        self.select_slot_png(&path, portrait, window, cx);
    }

    pub fn select_slot_png(
        &mut self,
        png_path: &str,
        portrait: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(preset) = self.active_preset().cloned() else {
            AppState::toast(
                ToastSpec::new("请先新建水印预设。", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        let current = if portrait {
            preset.portrait_slot.clone()
        } else {
            preset.landscape_slot.clone()
        };
        match self.service.select_watermark_png(&current, png_path) {
            Ok(next) => {
                if let Some(active) = self.active_preset_mut() {
                    if portrait {
                        active.portrait_slot = next;
                    } else {
                        active.landscape_slot = next;
                    }
                }
                self.feedback = "已选择水印 PNG，保存预设后写入缓存".to_string();
                self.schedule_preview_decode(window, cx);
                cx.notify();
            }
            Err(err) => {
                self.feedback = format!("选择水印失败 · {err}");
                AppState::toast(ToastSpec::new(err, ToastSeverity::Warning), cx);
                cx.notify();
            }
        }
    }

    pub fn clear_slot(&mut self, portrait: bool, window: &mut Window, cx: &mut Context<Self>) {
        let Some(active) = self.active_preset_mut() else {
            return;
        };
        let slot = if portrait {
            &mut active.portrait_slot
        } else {
            &mut active.landscape_slot
        };
        let placement = slot.local_placement.clone();
        *slot = WatermarkSlotState {
            local_placement: placement,
            ..Default::default()
        };
        self.persist_options(cx);
        self.schedule_preview_decode(window, cx);
        cx.notify();
    }

    pub fn clear_queue(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        self.queue.clear();
        self.selected_index = None;
        self.feedback.clear();
        self.output_dir.clear();
        if let Some(old) = self.preview_image.take() {
            let _ = window.drop_image(old);
        }
        if let Some(old) = self.watermark_image.take() {
            let _ = window.drop_image(old);
        }
        for (_, old) in self.thumbnails.drain() {
            let _ = window.drop_image(old);
        }
        self.preview_dims = (0, 0);
        self.preview_key = None;
        self.watermark_key = None;
        cx.notify();
    }

    pub fn remove_row(&mut self, index: usize, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting || index >= self.queue.len() {
            return;
        }
        let removed = self.queue.remove(index);
        if let Some(old) = self.thumbnails.remove(&removed.source_path) {
            let _ = window.drop_image(old);
        }
        match self.selected_index {
            Some(sel) if sel == index => {
                if self.queue.is_empty() {
                    self.selected_index = None;
                    if let Some(old) = self.preview_image.take() {
                        let _ = window.drop_image(old);
                    }
                    self.preview_dims = (0, 0);
                } else {
                    let next = sel.min(self.queue.len() - 1);
                    self.select_row(next, window, cx);
                }
            }
            Some(sel) if sel > index => {
                self.selected_index = Some(sel - 1);
            }
            _ => {}
        }
        cx.notify();
    }

    pub fn set_override_mode(
        &mut self,
        index: usize,
        mode: i32,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_exporting {
            return;
        }
        let Some(item) = self.queue.get_mut(index) else {
            return;
        };
        item.override_mode = mode.clamp(0, 3);
        item.status = if item.override_mode == 3 {
            "跳过".to_string()
        } else {
            "待处理".to_string()
        };
        if self.selected_index == Some(index) {
            self.active_direction_portrait = Self::orientation_portrait(item);
            self.schedule_preview_decode(window, cx);
        }
        cx.notify();
    }

    pub fn select_preset(&mut self, index: usize, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let Some(p) = self.options.presets.get(index).cloned() else {
            return;
        };
        self.options.active_preset_id = p.id.clone();
        self.preset_open = false;
        self.persist_options(cx);
        self.schedule_preview_decode(window, cx);
        cx.notify();
    }

    pub fn toggle_preset_dropdown(&mut self, cx: &mut Context<Self>) {
        self.preset_open = !self.preset_open;
        cx.notify();
    }

    fn open_name_modal(
        &mut self,
        mode: NameModalMode,
        initial: String,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.name_input
            .update(cx, |input, cx| input.set_value(initial, window, cx));
        self.modal = WatermarkModal::PresetName { mode, error: None };
        cx.notify();
    }

    pub fn open_new_preset_modal(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let base = "新水印预设";
        let mut name = base.to_string();
        let mut n = 2;
        while self
            .options
            .presets
            .iter()
            .any(|p| p.name.eq_ignore_ascii_case(&name))
        {
            name = format!("{base} {n}");
            n += 1;
        }
        self.open_name_modal(NameModalMode::New, name, window, cx);
    }

    pub fn open_rename_preset_modal(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let Some(name) = self.active_preset().map(|p| p.name.clone()) else {
            return;
        };
        self.open_name_modal(NameModalMode::Rename, name, window, cx);
    }

    pub fn open_delete_preset_modal(&mut self, cx: &mut Context<Self>) {
        if self.is_exporting || self.active_preset().is_none() {
            return;
        }
        self.modal = WatermarkModal::DeletePreset;
        cx.notify();
    }

    pub fn close_modal(&mut self, cx: &mut Context<Self>) {
        self.modal = WatermarkModal::None;
        cx.notify();
    }

    pub fn confirm_name_modal(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let WatermarkModal::PresetName { mode, .. } = self.modal.clone() else {
            return;
        };
        let name = self.name_input.read(cx).value().trim().to_string();
        let active_idx = self.active_preset_index();
        let duplicate = self.options.presets.iter().enumerate().any(|(i, p)| {
            if mode == NameModalMode::Rename && Some(i) == active_idx {
                return false;
            }
            p.name.eq_ignore_ascii_case(&name)
        });
        if name.is_empty() || duplicate {
            const MSG: &str = "请输入不重复的预设名称。";
            self.modal = WatermarkModal::PresetName {
                mode,
                error: Some(MSG.to_string()),
            };
            AppState::toast(ToastSpec::new(MSG, ToastSeverity::Warning), cx);
            cx.notify();
            return;
        }
        match mode {
            NameModalMode::New => {
                let draft = WatermarkPresetState {
                    id: format!("local-{}", self.next_draft_id),
                    name,
                    ..Default::default()
                };
                self.next_draft_id += 1;
                self.options.active_preset_id = draft.id.clone();
                self.options.presets.push(draft);
                self.modal = WatermarkModal::None;
                self.persist_options(cx);
                self.schedule_preview_decode(window, cx);
                cx.notify();
            }
            NameModalMode::Rename => self.apply_save_preset(name, true, window, cx),
        }
    }

    pub fn save_active_preset(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let Some(preset) = self.active_preset().cloned() else {
            AppState::toast(
                ToastSpec::new("请先新建水印预设。", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        let name = preset.name.trim().to_string();
        let active_idx = self.active_preset_index();
        let duplicate = self
            .options
            .presets
            .iter()
            .enumerate()
            .any(|(i, p)| Some(i) != active_idx && p.name.eq_ignore_ascii_case(&name));
        if name.is_empty() || duplicate {
            AppState::toast(
                ToastSpec::new("请输入不重复的预设名称。", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        if !self.slot_ready(&preset, false) || !self.slot_ready(&preset, true) {
            AppState::toast(
                ToastSpec::new("请先为横版和竖版水印选择透明 PNG。", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        self.apply_save_preset(name, false, window, cx);
    }

    fn apply_save_preset(
        &mut self,
        name: String,
        from_rename: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(preset) = self.active_preset().cloned() else {
            return;
        };
        if !self.slot_ready(&preset, false) || !self.slot_ready(&preset, true) {
            let err = "请先为横版和竖版水印选择透明 PNG。".to_string();
            if from_rename {
                let mode = NameModalMode::Rename;
                self.modal = WatermarkModal::PresetName {
                    mode,
                    error: Some(err.clone()),
                };
            }
            AppState::toast(ToastSpec::new(err, ToastSeverity::Warning), cx);
            cx.notify();
            return;
        }
        match self.service.save_preset(&preset, &name) {
            Ok(mut saved) => {
                if saved.name.trim().is_empty() {
                    saved.name = name.clone();
                }
                let active_idx = self.active_preset_index().unwrap_or(0);
                let same_name = preset.name.eq_ignore_ascii_case(&saved.name)
                    || preset.name.eq_ignore_ascii_case(&name);
                if same_name {
                    if let Some(slot) = self.options.presets.get_mut(active_idx) {
                        *slot = saved.clone();
                    } else {
                        self.options.presets.push(saved.clone());
                    }
                } else {
                    self.options.presets.push(saved.clone());
                }
                self.options.active_preset_id = saved.id.clone();
                self.modal = WatermarkModal::None;
                self.persist_options(cx);
                self.schedule_preview_decode(window, cx);
                AppState::toast(ToastSpec::new("水印预设已保存", ToastSeverity::Success), cx);
                cx.notify();
            }
            Err(err) => {
                if from_rename {
                    let mode = NameModalMode::Rename;
                    self.modal = WatermarkModal::PresetName {
                        mode,
                        error: Some(err.clone()),
                    };
                }
                AppState::toast(
                    ToastSpec::new(format!("保存水印预设失败：{err}"), ToastSeverity::Warning),
                    cx,
                );
                cx.notify();
            }
        }
    }

    pub fn confirm_delete_preset(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(idx) = self.active_preset_index() else {
            self.modal = WatermarkModal::None;
            return;
        };
        let Some(removed) = self.options.presets.get(idx).cloned() else {
            self.modal = WatermarkModal::None;
            return;
        };
        self.options.presets.remove(idx);
        self.service.remove_preset_cache(&removed);
        self.options.active_preset_id = self
            .options
            .presets
            .first()
            .map(|p| p.id.clone())
            .unwrap_or_default();
        self.modal = WatermarkModal::None;
        self.persist_options(cx);
        self.schedule_preview_decode(window, cx);
        AppState::toast(
            ToastSpec::new(
                format!("已删除预设「{}」", removed.name),
                ToastSeverity::Info,
            ),
            cx,
        );
        cx.notify();
    }

    pub fn set_overlay_mode(&mut self, mode: i32, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        if let Some(p) = self.active_preset_mut() {
            p.overlay_mode = mode.clamp(0, 1);
        }
        self.persist_options(cx);
        self.schedule_preview_decode(window, cx);
        cx.notify();
    }

    pub fn set_full_frame_fit(&mut self, fit: i32, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        if let Some(p) = self.active_preset_mut() {
            p.full_frame_fit = fit.clamp(0, 1);
        }
        self.persist_options(cx);
        cx.notify();
    }

    pub fn set_active_direction(
        &mut self,
        portrait: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_exporting {
            return;
        }
        self.active_direction_portrait = portrait;
        if let Some(idx) = self
            .queue
            .iter()
            .position(|i| i.override_mode != 3 && Self::orientation_portrait(i) == portrait)
        {
            self.select_row(idx, window, cx);
        } else {
            self.schedule_preview_decode(window, cx);
            cx.notify();
        }
    }

    pub fn set_opacity_percent(&mut self, value: f64, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        if let Some(p) = self.active_preset_mut() {
            p.opacity = (value / 100.0).clamp(0.0, 1.0);
        }
        self.persist_options(cx);
        cx.notify();
    }

    pub fn set_placement(
        &mut self,
        placement: LocalPlacementState,
        portrait: bool,
        cx: &mut Context<Self>,
    ) {
        if self.is_exporting {
            return;
        }
        if let Some(p) = self.active_preset_mut() {
            let slot = if portrait {
                &mut p.portrait_slot
            } else {
                &mut p.landscape_slot
            };
            slot.local_placement = placement;
        }
        cx.notify();
    }

    pub fn set_anchor(&mut self, anchor: i32, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let portrait = self.active_direction_portrait;
        let mut placement = self.active_placement(portrait);
        placement.anchor = anchor.clamp(0, 8);
        placement.offset_x_percent = 0.0;
        placement.offset_y_percent = 0.0;
        self.set_placement(placement, portrait, cx);
        self.persist_options(cx);
    }

    pub fn set_scale_percent(&mut self, value: f64, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let portrait = self.active_direction_portrait;
        let mut placement = self.active_placement(portrait);
        placement.scale_percent = value.clamp(1.0, 100.0);
        self.set_placement(placement, portrait, cx);
        self.persist_options(cx);
    }

    pub fn set_margin_percent(&mut self, value: f64, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let portrait = self.active_direction_portrait;
        let mut placement = self.active_placement(portrait);
        placement.margin_percent = value.clamp(0.0, 50.0);
        self.set_placement(placement, portrait, cx);
        self.persist_options(cx);
    }

    pub fn set_offset_percent(&mut self, x: bool, value: f64, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let portrait = self.active_direction_portrait;
        let mut placement = self.active_placement(portrait);
        if x {
            placement.offset_x_percent = value.clamp(-100.0, 100.0);
        } else {
            placement.offset_y_percent = value.clamp(-100.0, 100.0);
        }
        self.set_placement(placement, portrait, cx);
        self.persist_options(cx);
    }

    pub fn reset_offsets(&mut self, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let portrait = self.active_direction_portrait;
        let mut placement = self.active_placement(portrait);
        placement.offset_x_percent = 0.0;
        placement.offset_y_percent = 0.0;
        self.set_placement(placement, portrait, cx);
        self.persist_options(cx);
    }

    #[allow(clippy::too_many_arguments)]
    pub fn begin_drag(
        &mut self,
        x: f64,
        y: f64,
        click_count: usize,
        portrait: bool,
        view_w: f64,
        view_h: f64,
        cx: &mut Context<Self>,
    ) {
        if self.is_exporting || self.original_toggle {
            return;
        }
        if click_count >= 2 {
            self.reset_offsets(cx);
            return;
        }
        let base = self.active_placement(portrait);
        self.drag = Some(WatermarkDragState {
            start_x: x,
            start_y: y,
            base,
            portrait,
            view_w: view_w.max(1.0),
            view_h: view_h.max(1.0),
        });
        cx.notify();
    }

    pub fn update_drag(&mut self, x: f64, y: f64, cx: &mut Context<Self>) {
        let Some(drag) = self.drag.clone() else {
            return;
        };
        let next = self.service.drag_placement(
            &drag.base,
            x - drag.start_x,
            y - drag.start_y,
            drag.view_w,
            drag.view_h,
        );
        if let Some(p) = self.active_preset_mut() {
            let slot = if drag.portrait {
                &mut p.portrait_slot
            } else {
                &mut p.landscape_slot
            };
            slot.local_placement = next;
        }
        cx.notify();
    }

    pub fn finish_drag(&mut self, cx: &mut Context<Self>) {
        if self.drag.take().is_some() {
            self.persist_options(cx);
            cx.notify();
        }
    }

    pub fn reset_zoom(&mut self, cx: &mut Context<Self>) {
        self.viewport.zoom = 1.0;
        self.viewport.pan_x = 0.0;
        self.viewport.pan_y = 0.0;
        cx.notify();
    }

    pub fn toggle_original(&mut self, cx: &mut Context<Self>) {
        self.original_toggle = !self.original_toggle;
        cx.notify();
    }

    pub fn set_output_custom(&mut self, custom: bool, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        self.options.use_custom_output_directory = custom;
        self.persist_options(cx);
        cx.notify();
    }

    pub fn pick_output_folder(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择水印导出文件夹") })
                .await;
            if let Some(dir) = picked {
                let _ = this.update_in(cx, |page, _window, cx| {
                    page.options.use_custom_output_directory = true;
                    page.options.custom_output_directory = dir.to_string_lossy().into_owned();
                    page.persist_options(cx);
                    cx.notify();
                });
            }
        });
        self.bg_tasks.push(task);
    }

    pub fn set_output_format(&mut self, format: i32, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        self.options.output_format = format.clamp(0, 2);
        self.persist_options(cx);
        cx.notify();
    }

    pub fn set_quality(&mut self, value: f64, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        self.options.jpeg_quality = value.round().clamp(1.0, 100.0) as i32;
        self.persist_options(cx);
        cx.notify();
    }

    pub fn set_keep_metadata(&mut self, keep: bool, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        self.options.keep_metadata = keep;
        self.persist_options(cx);
        cx.notify();
    }

    pub fn set_open_after_export(&mut self, open: bool, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        self.options.open_output_after_export = open;
        self.persist_options(cx);
        cx.notify();
    }

    pub fn start_export(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_exporting {
            return;
        }
        let Some(preset) = self.active_preset().cloned() else {
            AppState::toast(
                ToastSpec::new("请先新建水印预设。", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        if preset.opacity <= 0.0 {
            self.feedback = "请提高水印不透明度。".to_string();
            AppState::toast(
                ToastSpec::new("请提高水印不透明度。", ToastSeverity::Warning),
                cx,
            );
            cx.notify();
            return;
        }
        let candidates: Vec<WatermarkQueueItemState> = self
            .queue
            .iter()
            .filter(|i| i.override_mode != 3)
            .cloned()
            .collect();
        if candidates.is_empty() {
            self.feedback = "请先添加要加水印的图片。".to_string();
            AppState::toast(
                ToastSpec::new("请先添加要加水印的图片。", ToastSeverity::Warning),
                cx,
            );
            cx.notify();
            return;
        }
        let ready: Vec<WatermarkQueueItemState> = candidates
            .iter()
            .filter(|i| self.slot_ready(&preset, Self::orientation_portrait(i)))
            .cloned()
            .collect();
        if ready.is_empty() {
            self.feedback = "请先导入对应方向的透明 PNG 水印。".to_string();
            AppState::toast(
                ToastSpec::new("请先导入对应方向的透明 PNG 水印。", ToastSeverity::Warning),
                cx,
            );
            cx.notify();
            return;
        }
        if self.options.use_custom_output_directory {
            let dir = self.options.custom_output_directory.trim();
            if dir.is_empty() || !Path::new(dir).is_absolute() {
                self.feedback = "请先选择输出文件夹。".to_string();
                AppState::toast(
                    ToastSpec::new("请先选择输出文件夹。", ToastSeverity::Warning),
                    cx,
                );
                cx.notify();
                return;
            }
        }
        let missing = candidates.len().saturating_sub(ready.len());
        if missing > 0 {
            self.modal = WatermarkModal::PartialExport {
                ready: ready.len(),
                missing,
            };
            cx.notify();
            return;
        }
        self.launch_export(ready, preset, window, cx);
    }

    pub fn confirm_partial_export(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let WatermarkModal::PartialExport { .. } = self.modal else {
            return;
        };
        let Some(preset) = self.active_preset().cloned() else {
            return;
        };
        let ready: Vec<WatermarkQueueItemState> = self
            .queue
            .iter()
            .filter(|i| {
                i.override_mode != 3 && self.slot_ready(&preset, Self::orientation_portrait(i))
            })
            .cloned()
            .collect();
        if ready.is_empty() {
            self.modal = WatermarkModal::None;
            cx.notify();
            return;
        }
        self.modal = WatermarkModal::None;
        self.launch_export(ready, preset, window, cx);
    }

    fn launch_export(
        &mut self,
        ready_items: Vec<WatermarkQueueItemState>,
        preset: WatermarkPresetState,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let hub = cx.global::<AppState>().task_hub.clone();
        let task_handle = match hub.begin(PageId::Watermark, "批量导出水印", true) {
            Ok(h) => h,
            Err(err) => {
                AppState::toast(
                    ToastSpec::new(format!("无法启动导出：{err}"), ToastSeverity::Warning),
                    cx,
                );
                return;
            }
        };
        let cancel = task_handle.shutdown();
        self.export_cancel = Some(cancel.clone());
        self.is_exporting = true;
        self.progress = Some(0.0);
        self.feedback = "正在导出…".to_string();
        cx.notify();

        let svc = self.service.clone();
        let mut export_options = self.options.clone();
        export_options.presets = vec![preset.clone()];
        export_options.active_preset_id = preset.id.clone();
        let items = ready_items;
        let task = cx.spawn_in(window, async move |this, cx| {
            let result = cx
                .background_executor()
                .spawn(async move { svc.run_export_batch(&items, &export_options, cancel) })
                .await;
            drop(task_handle);
            let _ = this.update_in(cx, |page, _window, cx| {
                page.finish_export(result, cx);
            });
        });
        self.export_task = Some(task);
    }

    fn finish_export(
        &mut self,
        result: Result<mt_services::WatermarkBatchExportSummary, String>,
        cx: &mut Context<Self>,
    ) {
        self.is_exporting = false;
        self.progress = None;
        self.export_cancel = None;
        self.result_reveal_gen = self.result_reveal_gen.wrapping_add(1);
        match result {
            Ok(summary) if summary.cancelled => {
                self.feedback = "已取消，未导出图片".to_string();
                AppState::toast(
                    ToastSpec::new("已取消，未导出图片", ToastSeverity::Info),
                    cx,
                );
            }
            Ok(summary) => {
                for (src, path) in &summary.outputs {
                    if let Some(item) = self.queue.iter_mut().find(|i| &i.source_path == src) {
                        item.status = "已完成".to_string();
                    }
                    if self.output_dir.is_empty() {
                        self.output_dir = Path::new(path)
                            .parent()
                            .map(|p| p.to_string_lossy().into_owned())
                            .unwrap_or_default();
                    }
                }
                for (src, err) in &summary.failures {
                    if let Some(item) = self.queue.iter_mut().find(|i| &i.source_path == src) {
                        item.status = "失败".to_string();
                    }
                    self.feedback = format!("{src}：{err}");
                }
                let mut msg = format!(
                    "已导出 {} 张，跳过 {} 张",
                    summary.succeeded, summary.skipped
                );
                if summary.failed > 0 {
                    msg.push_str(&format!("，失败 {} 张", summary.failed));
                }
                self.feedback = msg.clone();
                if self.output_dir.is_empty() {
                    if self.options.use_custom_output_directory {
                        self.output_dir = self.options.custom_output_directory.clone();
                    } else if let Some(item) = self.queue.first() {
                        self.output_dir = Path::new(&item.source_path)
                            .parent()
                            .map(|p| p.to_string_lossy().into_owned())
                            .unwrap_or_default();
                    }
                }
                AppState::toast(
                    ToastSpec::new(
                        msg,
                        if summary.failed > 0 {
                            ToastSeverity::Warning
                        } else {
                            ToastSeverity::Success
                        },
                    ),
                    cx,
                );
                if self.options.open_output_after_export && !self.output_dir.is_empty() {
                    let _ = std::fs::create_dir_all(&self.output_dir);
                    let _ = cx
                        .global::<AppState>()
                        .platform
                        .shell
                        .open_folder(Path::new(&self.output_dir));
                }
            }
            Err(err) => {
                self.feedback = format!("导出失败 · {err}");
                AppState::toast(
                    ToastSpec::new(format!("导出失败：{err}"), ToastSeverity::Error),
                    cx,
                );
            }
        }
        cx.notify();
    }

    pub fn cancel_export(&mut self, cx: &mut Context<Self>) {
        if !self.is_exporting {
            return;
        }
        if let Some(cancel) = &self.export_cancel {
            cancel.cancel();
        }
        self.feedback = "正在取消…".to_string();
        cx.notify();
    }

    pub fn open_output_dir(&self, cx: &mut Context<Self>) {
        let dir = if !self.output_dir.is_empty() {
            self.output_dir.clone()
        } else if self.options.use_custom_output_directory {
            self.options.custom_output_directory.clone()
        } else {
            self.selected_index
                .and_then(|i| self.queue.get(i))
                .or_else(|| self.queue.first())
                .and_then(|i| Path::new(&i.source_path).parent())
                .map(|p| p.to_string_lossy().into_owned())
                .unwrap_or_default()
        };
        if dir.is_empty() {
            AppState::toast(
                ToastSpec::new("暂无可打开的输出目录。", ToastSeverity::Info),
                cx,
            );
            return;
        }
        let _ = std::fs::create_dir_all(&dir);
        let _ = cx
            .global::<AppState>()
            .platform
            .shell
            .open_folder(Path::new(&dir));
    }

    pub fn selected_destination(&self) -> String {
        let Some(item) = self.selected_index.and_then(|i| self.queue.get(i)) else {
            return String::new();
        };
        self.service.resolve_destination(item, &self.options)
    }
}

fn render_image_from_bgra(width: u32, height: u32, bgra: Vec<u8>) -> Option<Arc<RenderImage>> {
    let buf = image::RgbaImage::from_raw(width, height, bgra)?;
    let frame = image::Frame::new(buf);
    Some(Arc::new(RenderImage::new(vec![frame])))
}

impl Focusable for WatermarkPage {
    fn focus_handle(&self, _cx: &gpui_kit::App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for WatermarkPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        match param {
            Some(NavParam::Paths(paths)) if !paths.is_empty() => {
                self.enqueue_paths(paths, window, cx);
            }
            Some(NavParam::Path(path)) if !path.is_empty() => {
                self.enqueue_paths(vec![std::path::PathBuf::from(path.as_ref())], window, cx);
            }
            _ => {
                if self.selected_index.is_some() {
                    self.schedule_preview_decode(window, cx);
                }
            }
        }
        cx.notify();
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {
        self.drag = None;
        self.preset_open = false;
        self.modal = WatermarkModal::None;
    }

    fn blocks_shell_shortcuts(&self, _cx: &gpui_kit::App) -> bool {
        self.is_exporting || self.drag.is_some() || self.modal != WatermarkModal::None
    }
}

/// 供测试与页面内部复用的设置文档读取入口。
pub fn current_settings_document(settings: &SettingsService) -> SettingsDocument {
    settings.snapshot()
}
