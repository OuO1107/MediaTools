use crate::app_state::AppState;
use crate::pages::split_lut::player::{
    MpvPlaybackController, VideoFramePacket, bgra_to_render_image,
};
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    App, AppContext as _, Context, Entity, FocusHandle, Focusable, KeyDownEvent, KeyUpEvent,
    RenderImage, SharedString, Subscription, Task, Window,
};
use mt_backend::CancelToken;
use mt_platform::FileFilter;
use mt_services::{
    BUILTIN_SLOG3_LC709, BUILTIN_SLOG3_REC709, CubeLutData, DeltaScopeStats, LutDirectoryEntry,
    LutPreviewParams,
};
use mt_ui::{
    IndexPath, InputEvent, InputState, MediaCompareMode, MediaFitMode, NoticeSeverity,
    SearchableVec, SelectEvent, SelectState,
};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::Arc;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LutListFilter {
    All,
    Favorites,
    BuiltIn,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ReferenceMediaKind {
    None,
    Image,
    VideoLiveMpv,
    VideoStaticNoMpv,
}

pub struct SplitLutPage {
    pub focus_handle: FocusHandle,

    // LUT 目录与当前选中 LUT
    pub lut_folder: String,
    pub lut_entries: Vec<LutDirectoryEntry>,
    pub favorite_luts: HashSet<String>,
    pub recent_luts: Vec<String>,
    pub list_filter: LutListFilter,
    pub switcher_open: bool,
    pub lut_search_text: String,
    pub lut_search_input: Entity<InputState>,

    pub active_lut: Option<Arc<CubeLutData>>,
    pub mapped_lut: Option<Arc<CubeLutData>>,
    pub builtin_slog3_base: Option<Arc<CubeLutData>>,

    // 分离参数
    pub params: LutPreviewParams,

    // 参考画面（静图 / libmpv 视频 / 无 libmpv 静帧）
    pub reference_path: String,
    pub media_kind: ReferenceMediaKind,
    pub static_rgba: Option<Arc<Vec<u8>>>,
    pub frame_size: Option<(u32, u32)>,
    pub original_image: Option<Arc<RenderImage>>,
    pub preview_image: Option<Arc<RenderImage>>,

    // 视频播放状态与单槽邮箱控制器
    pub mpv_available: bool,
    pub mpv_dll_path: String,
    pub ffmpeg_path: String,
    pub ffprobe_path: String,
    pub is_playing: bool,
    pub video_position_ms: i64,
    pub video_duration_ms: i64,
    pub video_fps: f64,
    pub last_render_ms: f64,
    pub backend_label: String,
    pub fallback_reason: Option<String>,
    pub delta_scope: Option<DeltaScopeStats>,
    pub player: Option<MpvPlaybackController>,
    page_active: bool,
    frame_poll_pending: bool,

    // 舞台与对比控制
    pub compare_mode: MediaCompareMode,
    pub fit_mode: MediaFitMode,
    pub split_ratio: f32,
    pub holding_original: bool,
    pub zoom: f32,
    pub pan_x: f32,
    pub pan_y: f32,
    pub hovered_mode: Option<String>,
    pub hovered_capsule: Option<u8>,
    pub details_open: bool,

    // 导出参数与任务状态
    pub export_size_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub export_size_index: usize, // 0=保持原尺寸, 1=17, 2=33, 3=65, 4=自定义
    pub export_custom_size: f64,
    pub export_interp_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub export_interp_index: usize, // 0=四面体, 1=三线性, 2=不重采样
    pub export_precision: i64,      // 6 | 9 | 15
    pub is_exporting: bool,
    pub export_progress: Option<f32>,
    pub last_output_dir: Option<String>,
    pub status_notice: Option<(NoticeSeverity, String, String)>,

    export_cancel: Option<CancelToken>,
    map_seq: u64,
    initialized: bool,
    _subs: Vec<Subscription>,
    map_task: Option<Task<()>>,
    directory_task: Option<Task<()>>,
    lut_task: Option<Task<()>>,
    media_task: Option<Task<()>>,
    render_task: Option<Task<()>>,
    export_task: Option<Task<()>>,
}

impl SplitLutPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let focus_handle = cx.focus_handle();
        let lut_search_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("搜索 LUT 名称…"));
        let export_size_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(vec![
                    "保持原尺寸".into(),
                    "17 × 17 × 17".into(),
                    "33 × 33 × 33".into(),
                    "65 × 65 × 65".into(),
                    "自定义尺寸".into(),
                ]),
                Some(IndexPath::default()),
                window,
                cx,
            )
        });
        let export_interp_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(vec![
                    "四面体插值（推荐）".into(),
                    "三线性插值".into(),
                    "不重采样（原网格）".into(),
                ]),
                Some(IndexPath::default()),
                window,
                cx,
            )
        });

        let mut subs = Vec::new();
        subs.push(
            cx.subscribe_in(&lut_search_input, window, |this, state, ev, _, cx| {
                if matches!(ev, InputEvent::Change) {
                    this.lut_search_text = state.read(cx).value().to_string();
                    cx.notify();
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&export_size_select, window, |this, state, ev, _, cx| {
                if matches!(ev, SelectEvent::Confirm(_)) {
                    this.export_size_index = state
                        .read(cx)
                        .selected_index(cx)
                        .map(|p| p.row)
                        .unwrap_or(0);
                    cx.notify();
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&export_interp_select, window, |this, state, ev, _, cx| {
                if matches!(ev, SelectEvent::Confirm(_)) {
                    this.export_interp_index = state
                        .read(cx)
                        .selected_index(cx)
                        .map(|p| p.row)
                        .unwrap_or(0);
                    cx.notify();
                }
            }),
        );

        Self {
            focus_handle,
            lut_folder: String::new(),
            lut_entries: Vec::new(),
            favorite_luts: HashSet::new(),
            recent_luts: Vec::new(),
            list_filter: LutListFilter::All,
            switcher_open: false,
            lut_search_text: String::new(),
            lut_search_input,
            active_lut: None,
            mapped_lut: None,
            builtin_slog3_base: None,
            params: LutPreviewParams::default(),
            reference_path: String::new(),
            media_kind: ReferenceMediaKind::None,
            static_rgba: None,
            frame_size: None,
            original_image: None,
            preview_image: None,
            mpv_available: false,
            mpv_dll_path: String::new(),
            ffmpeg_path: String::new(),
            ffprobe_path: String::new(),
            is_playing: false,
            video_position_ms: 0,
            video_duration_ms: 0,
            video_fps: 30.0,
            last_render_ms: 0.0,
            backend_label: "等待媒体".to_string(),
            fallback_reason: None,
            delta_scope: None,
            player: None,
            page_active: true,
            frame_poll_pending: false,
            compare_mode: MediaCompareMode::Wipe,
            fit_mode: MediaFitMode::Fit,
            split_ratio: 0.5,
            holding_original: false,
            zoom: 1.0,
            pan_x: 0.0,
            pan_y: 0.0,
            hovered_mode: None,
            hovered_capsule: None,
            details_open: false,
            export_size_select,
            export_size_index: 0,
            export_custom_size: 33.0,
            export_interp_select,
            export_interp_index: 0,
            export_precision: 6,
            is_exporting: false,
            export_progress: None,
            last_output_dir: None,
            status_notice: None,
            export_cancel: None,
            map_seq: 0,
            initialized: false,
            _subs: subs,
            map_task: None,
            directory_task: None,
            lut_task: None,
            media_task: None,
            render_task: None,
            export_task: None,
        }
    }

    pub fn format_timecode(ms: i64) -> String {
        let total_sec = (ms.max(0) / 1000) as u64;
        let mins = total_sec / 60;
        let secs = total_sec % 60;
        let tenths = ((ms.max(0) % 1000) / 100) as u64;
        format!("{mins:02}:{secs:02}.{tenths}")
    }

    pub fn is_active_builtin_slog3(&self) -> bool {
        self.active_lut
            .as_ref()
            .is_some_and(|l| l.is_builtin && l.id.starts_with("sony-slog3"))
    }

    pub fn filtered_lut_entries(&self) -> Vec<LutDirectoryEntry> {
        let mut all = vec![
            LutDirectoryEntry {
                path: format!("builtin:{BUILTIN_SLOG3_REC709}"),
                name: "内置 · Sony S-Log3 → Rec.709".to_string(),
                grid_size: 33,
                is_builtin: true,
            },
            LutDirectoryEntry {
                path: format!("builtin:{BUILTIN_SLOG3_LC709}"),
                name: "内置 · Sony S-Log3 → LC-709".to_string(),
                grid_size: 33,
                is_builtin: true,
            },
        ];
        all.extend(self.lut_entries.iter().cloned());

        let needle = self.lut_search_text.trim().to_ascii_lowercase();
        all.into_iter()
            .filter(|e| match self.list_filter {
                LutListFilter::All => true,
                LutListFilter::Favorites => self.favorite_luts.contains(&e.path),
                LutListFilter::BuiltIn => e.is_builtin,
            })
            .filter(|e| needle.is_empty() || e.name.to_ascii_lowercase().contains(&needle))
            .collect()
    }

    pub fn export_target_size(&self) -> Option<i64> {
        match self.export_size_index {
            1 => Some(17),
            2 => Some(33),
            3 => Some(65),
            4 => Some((self.export_custom_size.round() as i64).clamp(2, 129)),
            _ => None,
        }
    }

    pub fn export_spec_summary(&self) -> String {
        let size_text = match self.export_target_size() {
            Some(s) => format!("{s}³"),
            None => self
                .active_lut
                .as_ref()
                .map(|l| format!("原尺寸 {}³", l.size))
                .unwrap_or_else(|| "保持原尺寸".to_string()),
        };
        let interp = match self.export_interp_index {
            1 => "三线性",
            2 => "不重采样",
            _ => "四面体",
        };
        format!("{size_text} · {interp} · {} 位小数", self.export_precision)
    }

    fn refresh_tool_paths(&mut self, cx: &mut Context<Self>) {
        let (settings_doc, tools, lut_svc, isolated) = {
            let s = cx.global::<AppState>();
            (
                s.settings.snapshot(),
                s.tools.clone(),
                s.lut.clone(),
                s.platform.paths.is_isolated(),
            )
        };

        let mpv_cfg = settings_doc.tool_path("mpv");
        let ffmpeg_cfg = settings_doc.tool_path("ffmpeg");
        let ffprobe_cfg = settings_doc.tool_path("ffprobe");

        if isolated {
            self.mpv_dll_path = mpv_cfg;
            self.ffmpeg_path = ffmpeg_cfg;
            self.ffprobe_path = ffprobe_cfg;
            self.mpv_available =
                !self.mpv_dll_path.is_empty() && Path::new(&self.mpv_dll_path).is_file();
        } else {
            let mpv_st = tools.probe_one("mpv", &mpv_cfg);
            let ff_st = tools.probe_one("ffmpeg", &ffmpeg_cfg);
            let fp_st = tools.probe_one("ffprobe", &ffprobe_cfg);
            self.mpv_dll_path = mpv_st.path.unwrap_or_default();
            self.ffmpeg_path = ff_st.path.unwrap_or_default();
            self.ffprobe_path = fp_st.path.unwrap_or_default();
            self.mpv_available = mpv_st.ready
                && !self.mpv_dll_path.is_empty()
                && lut_svc.probe_mpv(&self.mpv_dll_path).unwrap_or(false);
        }
    }

    fn persist_workspace_lut_state(&self, cx: &mut Context<Self>) {
        let settings = cx.global::<AppState>().settings.clone();
        let mut doc = settings.snapshot();
        if let Some(ws) = doc
            .raw_mut()
            .get_mut("Workspace")
            .and_then(|v| v.as_object_mut())
        {
            if let Some(lut) = &self.active_lut {
                ws.insert("LutPath".to_string(), serde_json::json!(lut.path));
            }
            ws.insert("LutFolder".to_string(), serde_json::json!(self.lut_folder));
            ws.insert(
                "ReferencePath".to_string(),
                serde_json::json!(self.reference_path),
            );
            let mut favs: Vec<String> = self.favorite_luts.iter().cloned().collect();
            favs.sort();
            ws.insert("FavoriteLuts".to_string(), serde_json::json!(favs));
            ws.insert(
                "RecentLuts".to_string(),
                serde_json::json!(self.recent_luts),
            );
        }
        let _ = settings.commit(doc);
    }

    fn load_saved_workspace(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let doc = cx.global::<AppState>().settings.snapshot();
        let ws = doc.raw().get("Workspace");
        let saved_lut = ws
            .and_then(|w| w.get("LutPath"))
            .and_then(|v| v.as_str())
            .unwrap_or_default()
            .to_string();
        let saved_folder = ws
            .and_then(|w| w.get("LutFolder"))
            .and_then(|v| v.as_str())
            .unwrap_or_default()
            .to_string();
        let saved_ref = ws
            .and_then(|w| w.get("ReferencePath"))
            .and_then(|v| v.as_str())
            .unwrap_or_default()
            .to_string();
        if let Some(arr) = ws
            .and_then(|w| w.get("FavoriteLuts"))
            .and_then(|v| v.as_array())
        {
            self.favorite_luts = arr
                .iter()
                .filter_map(|v| v.as_str().map(ToString::to_string))
                .collect();
        }
        if let Some(arr) = ws
            .and_then(|w| w.get("RecentLuts"))
            .and_then(|v| v.as_array())
        {
            self.recent_luts = arr
                .iter()
                .filter_map(|v| v.as_str().map(ToString::to_string))
                .collect();
        }

        if !saved_folder.is_empty() && Path::new(&saved_folder).is_dir() {
            self.scan_lut_folder(saved_folder, cx);
        }
        if let Some(id) = saved_lut.strip_prefix("builtin:") {
            self.load_builtin_lut(id.to_string(), window, cx);
        } else if !saved_lut.is_empty() && Path::new(&saved_lut).is_file() {
            self.load_lut_path(saved_lut, window, cx);
        }
        if !saved_ref.is_empty() && Path::new(&saved_ref).is_file() {
            self.load_reference_media(saved_ref, window, cx);
        }
    }

    pub fn scan_lut_folder(&mut self, folder: String, cx: &mut Context<Self>) {
        self.lut_folder = folder.clone();
        let (lut_svc, cache_path) = {
            let s = cx.global::<AppState>();
            (s.lut.clone(), s.platform.paths.lut_dir_cache_file())
        };
        let task = cx.spawn(async move |this, cx| {
            let entries = cx
                .background_executor()
                .spawn(async move { lut_svc.scan_lut_directory(Path::new(&folder), &cache_path) })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.lut_entries = entries;
                page.persist_workspace_lut_state(cx);
                cx.notify();
            });
        });
        self.directory_task = Some(task);
    }

    pub fn pick_lut_file(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new("3D LUT 文件 (*.cube)", "*.cube")];
        if let Some(path) = dialogs
            .pick_files("选择 .cube LUT 文件", &filters, false)
            .into_iter()
            .next()
        {
            let p = path.to_string_lossy().into_owned();
            if let Some(parent) = path.parent() {
                self.scan_lut_folder(parent.to_string_lossy().into_owned(), cx);
            }
            self.load_lut_path(p, window, cx);
        }
    }

    pub fn pick_lut_folder(&mut self, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        if let Some(dir) = dialogs.pick_folder("选择 LUT 目录") {
            self.scan_lut_folder(dir.to_string_lossy().into_owned(), cx);
            self.switcher_open = true;
            cx.notify();
        }
    }

    pub fn pick_reference_media(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new(
            "图片与视频",
            "*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tif;*.tiff;*.mp4;*.mov;*.mkv;*.avi;*.mxf;*.webm;*.m4v",
        )];
        if let Some(path) = dialogs
            .pick_files("选择参考图片或视频", &filters, false)
            .into_iter()
            .next()
        {
            self.load_reference_media(path.to_string_lossy().into_owned(), window, cx);
        }
    }

    pub fn handle_dropped_paths(
        &mut self,
        paths: &[PathBuf],
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if paths.is_empty() {
            return;
        }
        if let Some(dir) = paths.iter().find(|p| p.is_dir()) {
            self.scan_lut_folder(dir.to_string_lossy().into_owned(), cx);
        }
        let strs: Vec<String> = paths
            .iter()
            .map(|p| p.to_string_lossy().into_owned())
            .collect();
        let plan = cx.global::<AppState>().lut.plan_drop(&strs);
        if let Some(lut_path) = plan.lut_path {
            self.load_lut_path(lut_path, window, cx);
        }
        if let Some(media) = plan.media_path {
            self.load_reference_media(media, window, cx);
        }
    }

    pub fn load_lut_path(&mut self, path: String, window: &mut Window, cx: &mut Context<Self>) {
        if let Some(builtin_id) = path.strip_prefix("builtin:") {
            self.load_builtin_lut(builtin_id.to_string(), window, cx);
            return;
        }
        let lut_svc = cx.global::<AppState>().lut.clone();
        let path_bg = path.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let loaded = cx
                .background_executor()
                .spawn(async move { lut_svc.load_cube(&path_bg) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| match loaded {
                Ok(data) => {
                    let arc = Arc::new(data);
                    page.record_recent(&arc.path);
                    page.active_lut = Some(arc);
                    page.status_notice = None;
                    page.persist_workspace_lut_state(cx);
                    page.schedule_remap_and_render(window, cx);
                    cx.notify();
                }
                Err(err) => {
                    page.status_notice = Some((NoticeSeverity::Error, "加载 LUT 失败".into(), err));
                    cx.notify();
                }
            });
        });
        self.lut_task = Some(task);
    }

    pub fn load_builtin_lut(&mut self, id: String, window: &mut Window, cx: &mut Context<Self>) {
        let lut_svc = cx.global::<AppState>().lut.clone();
        let id_bg = id.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let loaded = cx
                .background_executor()
                .spawn(async move { lut_svc.load_builtin(&id_bg) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| match loaded {
                Ok(data) => {
                    let arc = Arc::new(data);
                    page.record_recent(&arc.path);
                    page.active_lut = Some(arc);
                    page.status_notice = None;
                    page.persist_workspace_lut_state(cx);
                    page.schedule_remap_and_render(window, cx);
                    cx.notify();
                }
                Err(err) => {
                    page.status_notice =
                        Some((NoticeSeverity::Error, "加载内置 LUT 失败".into(), err));
                    cx.notify();
                }
            });
        });
        self.lut_task = Some(task);
    }

    pub fn step_lut(&mut self, delta: isize, window: &mut Window, cx: &mut Context<Self>) {
        let entries = self.filtered_lut_entries();
        if entries.is_empty() {
            return;
        }
        let cur_idx = self
            .active_lut
            .as_ref()
            .and_then(|l| entries.iter().position(|e| e.path == l.path))
            .unwrap_or(0);
        let len = entries.len() as isize;
        let next = ((cur_idx as isize + delta).rem_euclid(len)) as usize;
        let target = entries[next].path.clone();
        self.load_lut_path(target, window, cx);
    }

    pub fn toggle_favorite_active(&mut self, cx: &mut Context<Self>) {
        let Some(path) = self.active_lut.as_ref().map(|l| l.path.clone()) else {
            return;
        };
        if !self.favorite_luts.remove(&path) {
            self.favorite_luts.insert(path);
        }
        self.persist_workspace_lut_state(cx);
        cx.notify();
    }

    pub const MIN_PREVIEW_ZOOM: f32 = 0.25;
    pub const MAX_PREVIEW_ZOOM: f32 = 16.0;

    fn preview_base_scale(&self, stage_w: f32, stage_h: f32) -> Option<(f32, f32, f32)> {
        let (iw, ih) = self.frame_size?;
        if iw == 0 || ih == 0 || stage_w <= 2.0 || stage_h <= 2.0 {
            return None;
        }
        let iw_f = iw as f32;
        let ih_f = ih as f32;
        let base = match self.fit_mode {
            MediaFitMode::Fit => (stage_w / iw_f).min(stage_h / ih_f),
            MediaFitMode::ActualSize => 1.0,
        };
        Some((iw_f, ih_f, base))
    }

    pub fn reset_preview_zoom(&mut self) {
        self.zoom = 1.0;
        self.pan_x = 0.0;
        self.pan_y = 0.0;
    }

    pub fn toggle_fit_mode(&mut self) {
        self.fit_mode = match self.fit_mode {
            MediaFitMode::Fit => MediaFitMode::ActualSize,
            MediaFitMode::ActualSize => MediaFitMode::Fit,
        };
        self.reset_preview_zoom();
    }

    /// 以舞台局部坐标 `(local_x, local_y)` 为锚点缩放预览，锚点保持不动。
    pub fn zoom_preview_at(
        &mut self,
        local_x: f32,
        local_y: f32,
        factor: f32,
        stage_w: f32,
        stage_h: f32,
    ) {
        if !factor.is_finite() || factor <= 0.0 {
            return;
        }
        let Some((iw_f, ih_f, base)) = self.preview_base_scale(stage_w, stage_h) else {
            self.zoom = (self.zoom * factor).clamp(Self::MIN_PREVIEW_ZOOM, Self::MAX_PREVIEW_ZOOM);
            return;
        };
        let old_zoom = self
            .zoom
            .clamp(Self::MIN_PREVIEW_ZOOM, Self::MAX_PREVIEW_ZOOM)
            .max(0.05);
        let old_scale = (base * old_zoom).max(0.0001);
        let old_origin_x = (stage_w - iw_f * old_scale) * 0.5 + self.pan_x;
        let old_origin_y = (stage_h - ih_f * old_scale) * 0.5 + self.pan_y;
        let world_x = (local_x - old_origin_x) / old_scale;
        let world_y = (local_y - old_origin_y) / old_scale;
        let next_zoom = (old_zoom * factor).clamp(Self::MIN_PREVIEW_ZOOM, Self::MAX_PREVIEW_ZOOM);
        let next_scale = base * next_zoom;
        self.zoom = next_zoom;
        self.pan_x = local_x - world_x * next_scale - (stage_w - iw_f * next_scale) * 0.5;
        self.pan_y = local_y - world_y * next_scale - (stage_h - ih_f * next_scale) * 0.5;
    }

    pub fn set_hovered_mode(&mut self, mode: Option<&str>, cx: &mut Context<Self>) {
        let next = mode.map(|m| m.to_string());
        if self.hovered_mode != next {
            self.hovered_mode = next;
            cx.notify();
        }
    }

    pub fn set_hovered_capsule(&mut self, idx: Option<u8>, cx: &mut Context<Self>) {
        if self.hovered_capsule != idx {
            self.hovered_capsule = idx;
            cx.notify();
        }
    }

    fn record_recent(&mut self, path: &str) {
        self.recent_luts.retain(|p| p != path);
        self.recent_luts.insert(0, path.to_string());
        self.recent_luts.truncate(16);
    }

    pub fn set_mode(&mut self, mode: &str, window: &mut Window, cx: &mut Context<Self>) {
        if self.params.mode == mode {
            return;
        }
        self.params.mode = mode.to_string();
        self.schedule_remap_and_render(window, cx);
        cx.notify();
    }

    pub fn set_color_strength(&mut self, value: i32, window: &mut Window, cx: &mut Context<Self>) {
        let clamped = value.clamp(0, 200);
        if self.params.color_strength == clamped {
            return;
        }
        self.params.color_strength = clamped;
        self.schedule_remap_and_render(window, cx);
        cx.notify();
    }

    pub fn set_light_strength(&mut self, value: i32, window: &mut Window, cx: &mut Context<Self>) {
        let clamped = value.clamp(0, 200);
        if self.params.light_strength == clamped {
            return;
        }
        self.params.light_strength = clamped;
        self.schedule_remap_and_render(window, cx);
        cx.notify();
    }

    pub fn set_protect(&mut self, value: i32, window: &mut Window, cx: &mut Context<Self>) {
        let clamped = value.clamp(0, 100);
        if self.params.protect == clamped {
            return;
        }
        self.params.protect = clamped;
        self.schedule_remap_and_render(window, cx);
        cx.notify();
    }

    pub fn set_slog_conservative(
        &mut self,
        enabled: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.params.slog_conservative = enabled;
        self.schedule_remap_and_render(window, cx);
        cx.notify();
    }

    pub fn set_slog3_base(&mut self, enabled: bool, window: &mut Window, cx: &mut Context<Self>) {
        self.params.slog3_base = enabled;
        if enabled && self.builtin_slog3_base.is_none() {
            let lut_svc = cx.global::<AppState>().lut.clone();
            let task = cx.spawn_in(window, async move |this, cx| {
                let loaded = cx
                    .background_executor()
                    .spawn(async move { lut_svc.load_builtin(BUILTIN_SLOG3_REC709) })
                    .await;
                let _ = this.update_in(cx, |page, window, cx| {
                    if let Ok(base) = loaded {
                        page.builtin_slog3_base = Some(Arc::new(base));
                    }
                    page.schedule_remap_and_render(window, cx);
                    cx.notify();
                });
            });
            self.map_task = Some(task);
        } else {
            self.schedule_remap_and_render(window, cx);
        }
        cx.notify();
    }

    pub fn reset_params(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.params = LutPreviewParams::default();
        self.schedule_remap_and_render(window, cx);
        cx.notify();
    }

    pub fn load_reference_media(
        &mut self,
        path: String,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.stop_video_player(window);
        self.render_task = None;
        self.static_rgba = None;
        self.frame_size = None;
        self.reference_path = path.clone();
        self.persist_workspace_lut_state(cx);

        let ext = Path::new(&path)
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or_default()
            .to_ascii_lowercase();
        let is_video = matches!(
            ext.as_str(),
            "mp4" | "mov" | "mkv" | "avi" | "mxf" | "webm" | "m4v" | "ts" | "mts"
        );

        let lut_svc = cx.global::<AppState>().lut.clone();
        if !is_video {
            self.media_kind = ReferenceMediaKind::Image;
            let p_bg = path.clone();
            let task = cx.spawn_in(window, async move |this, cx| {
                let decoded = cx
                    .background_executor()
                    .spawn(async move { lut_svc.decode_static_image_rgba(&p_bg, 1600.0, 900.0) })
                    .await;
                let _ = this.update_in(cx, |page, window, cx| match decoded {
                    Ok((rgba, w, h)) => {
                        page.static_rgba = Some(Arc::new(rgba));
                        page.frame_size = Some((w, h));
                        page.status_notice = None;
                        page.render_static_frame(window, cx);
                    }
                    Err(err) => {
                        page.status_notice =
                            Some((NoticeSeverity::Error, "加载参考图失败".into(), err));
                        cx.notify();
                    }
                });
            });
            self.media_task = Some(task);
            return;
        }

        // 视频：先探针尺寸与时长，按 D4 严格分流（有 libmpv 走实时 GPU 播放，无 libmpv 仅抽静帧）
        self.refresh_tool_paths(cx);
        let mpv_ok = self.mpv_available;
        let mpv_dll = self.mpv_dll_path.clone();
        let ffmpeg = self.ffmpeg_path.clone();
        let p_bg = path.clone();

        let task = cx.spawn_in(window, async move |this, cx| {
            let probed = cx
                .background_executor()
                .spawn(async move {
                    let probe = lut_svc.probe_video(&ffmpeg, &p_bg).ok();
                    let (src_w, src_h, dur_ms, fps) = probe
                        .map(|r| {
                            (
                                r.width.max(1),
                                r.height.max(1),
                                r.duration_ms.max(0),
                                if r.fps > 1.0 { r.fps } else { 30.0 },
                            )
                        })
                        .unwrap_or((1920, 1080, 0, 30.0));
                    let (rw, rh) = lut_svc.resolve_preview_size(src_w, src_h, 1600.0, 900.0);
                    let static_frame = if !mpv_ok {
                        if ffmpeg.is_empty() {
                            Err("未检测到 libmpv 与 FFmpeg，请前往设置页下载 libmpv 后启用视频播放。"
                                .to_string())
                        } else {
                            let tmp_png = std::env::temp_dir().join(format!(
                                "mt-lut-frame-{}.png",
                                uuid::Uuid::new_v4().simple()
                            ));
                            lut_svc.extract_static_frame(
                                &ffmpeg,
                                &p_bg,
                                &tmp_png,
                                0,
                                dur_ms,
                                rw as i64,
                                CancelToken::new(),
                            )
                        }
                    } else {
                        Ok((Vec::new(), rw, rh))
                    };
                    (lut_svc, p_bg, rw, rh, dur_ms, fps, static_frame)
                })
                .await;

            let (lut_svc, p_bg, rw, rh, dur_ms, fps, static_frame) = probed;
            let _ = this.update_in(cx, |page, window, cx| {
                page.video_duration_ms = dur_ms;
                page.video_position_ms = 0;
                page.video_fps = fps;
                if mpv_ok {
                    page.media_kind = ReferenceMediaKind::VideoLiveMpv;
                    page.static_rgba = None;
                    page.frame_size = Some((rw, rh));
                    page.status_notice = None;
                    // 视频探测期间 LUT 可能已加载或被替换，启动时取最新映射。
                    let ctrl = MpvPlaybackController::start(
                        lut_svc, mpv_dll, p_bg, rw, rh, dur_ms, fps,
                        page.mapped_lut.clone(), page.effective_base_slog3(),
                    );
                    page.player = Some(ctrl);
                    page.is_playing = false;
                    page.ensure_video_frame_poller(window, cx);
                } else {
                    // D4：无 libmpv 时只给静帧 + 前往设置下载提示，严禁 FFmpeg 播放兜底
                    page.media_kind = ReferenceMediaKind::VideoStaticNoMpv;
                    match static_frame {
                        Ok((rgba, w, h)) if !rgba.is_empty() => {
                            page.static_rgba = Some(Arc::new(rgba));
                            page.frame_size = Some((w, h));
                            page.status_notice = None;
                            page.render_static_frame(window, cx);
                        }
                        Err(err) => {
                            page.status_notice = Some((
                                NoticeSeverity::Warning,
                                "未检测到 libmpv".into(),
                                err,
                            ));
                        }
                        _ => {}
                    }
                }
                cx.notify();
            });
        });
        self.media_task = Some(task);
    }

    fn effective_base_slog3(&self) -> Option<Arc<CubeLutData>> {
        if self.params.slog3_base && !self.is_active_builtin_slog3() {
            self.builtin_slog3_base.clone()
        } else {
            None
        }
    }

    fn schedule_remap_and_render(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.map_seq = self.map_seq.wrapping_add(1);
        let my_seq = self.map_seq;
        let Some(source) = self.active_lut.clone() else {
            self.mapped_lut = None;
            if let Some(player) = &self.player {
                player.update_lut(None, self.effective_base_slog3());
            } else {
                self.render_static_frame(window, cx);
            }
            return;
        };

        let params = self.params.clone();
        let lut_svc = cx.global::<AppState>().lut.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let mapped_res = cx
                .background_executor()
                .spawn(async move {
                    if params.mode == "original" {
                        Ok(source)
                    } else {
                        lut_svc.map_lut(&source, &params).map(Arc::new)
                    }
                })
                .await;

            let _ = this.update_in(cx, |page, window, cx| {
                if page.map_seq != my_seq {
                    return;
                }
                match mapped_res {
                    Ok(mapped) => {
                        page.mapped_lut = Some(mapped.clone());
                        let base = page.effective_base_slog3();
                        if let Some(player) = &page.player {
                            player.update_lut(Some(mapped), base);
                            page.ensure_video_frame_poller(window, cx);
                        } else {
                            page.render_static_frame(window, cx);
                        }
                    }
                    Err(err) => {
                        page.status_notice =
                            Some((NoticeSeverity::Error, "映射分离 LUT 失败".into(), err));
                        cx.notify();
                    }
                }
            });
        });
        self.map_task = Some(task);
    }

    fn render_static_frame(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(rgba) = self.static_rgba.clone() else {
            return;
        };
        let Some((w, h)) = self.frame_size else {
            return;
        };
        let lut_svc = cx.global::<AppState>().lut.clone();
        let mapped = self.mapped_lut.clone();
        let base = self.effective_base_slog3();

        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move {
                    lut_svc.render_frame(
                        &rgba,
                        w,
                        h,
                        mapped.as_deref(),
                        base.as_deref(),
                        true,
                        &CancelToken::new(),
                    )
                })
                .await;

            let _ = this.update_in(cx, |page, window, cx| match res {
                Ok(rendered) => {
                    let orig = bgra_to_render_image(
                        rendered.width,
                        rendered.height,
                        rendered.original_bgra,
                    );
                    let prev = rendered
                        .preview_bgra
                        .and_then(|b| bgra_to_render_image(rendered.width, rendered.height, b));
                    page.replace_stage_images(orig, prev, window);
                    page.last_render_ms = rendered.elapsed_ms;
                    page.backend_label = rendered.backend_label;
                    page.fallback_reason = rendered.fallback_reason;
                    page.delta_scope = rendered.scope;
                    cx.notify();
                }
                Err(err) => {
                    page.status_notice =
                        Some((NoticeSeverity::Error, "渲染预览帧失败".into(), err));
                    cx.notify();
                }
            });
        });
        self.render_task = Some(task);
    }

    /// 配方 J 核心：替换舞台图片前立即调用 `window.drop_image` 释放旧 GPU 纹理，防止显存膨胀。
    fn replace_stage_images(
        &mut self,
        next_original: Option<Arc<RenderImage>>,
        next_preview: Option<Arc<RenderImage>>,
        window: &mut Window,
    ) {
        if let Some(old_orig) = self.original_image.take() {
            let _ = window.drop_image(old_orig);
        }
        if let Some(old_prev) = self.preview_image.take() {
            let _ = window.drop_image(old_prev);
        }
        self.original_image = next_original;
        self.preview_image = next_preview;
    }

    fn ensure_video_frame_poller(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if !self.page_active || self.frame_poll_pending || self.player.is_none() {
            return;
        }
        self.frame_poll_pending = true;
        cx.on_next_frame(window, Self::poll_video_frame);
    }

    fn poll_video_frame(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.frame_poll_pending = false;
        if !self.page_active {
            return;
        }
        let Some((pkt, stopped)) = self
            .player
            .as_ref()
            .map(|p| (p.mailbox.take_latest(), p.mailbox.is_stopped()))
        else {
            return;
        };
        if let Some(pkt) = pkt {
            self.apply_video_packet(pkt, window, cx);
        }
        if stopped {
            self.is_playing = false;
            cx.notify();
            return;
        }
        self.ensure_video_frame_poller(window, cx);
    }

    fn apply_video_packet(
        &mut self,
        pkt: VideoFramePacket,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if let Some(err) = pkt.error {
            self.status_notice = Some((NoticeSeverity::Error, "libmpv 播放失败".into(), err));
            self.is_playing = false;
            cx.notify();
            return;
        }
        self.replace_stage_images(Some(pkt.original), pkt.preview, window);
        self.frame_size = Some((pkt.width, pkt.height));
        self.video_position_ms = pkt.position_ms;
        if pkt.duration_ms > 0 {
            self.video_duration_ms = pkt.duration_ms;
        }
        self.last_render_ms = pkt.render_ms;
        self.backend_label = pkt.backend_label;
        self.fallback_reason = pkt.fallback_reason;
        self.delta_scope = pkt.scope;
        if pkt.eof {
            self.is_playing = false;
        }
        cx.notify();
    }

    pub fn toggle_play_pause(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if let Some(player) = &self.player {
            let next_playing = !self.is_playing;
            self.is_playing = next_playing;
            player.set_paused(!next_playing);
            self.ensure_video_frame_poller(window, cx);
            cx.notify();
        }
    }

    pub fn step_video_frame(&mut self, delta: i32, window: &mut Window, cx: &mut Context<Self>) {
        if let Some(player) = &self.player {
            self.is_playing = false;
            player.step_frame(delta);
            self.ensure_video_frame_poller(window, cx);
            cx.notify();
        }
    }

    pub fn seek_video_ms(&mut self, ms: i64, window: &mut Window, cx: &mut Context<Self>) {
        if let Some(player) = &self.player {
            self.video_position_ms = if self.video_duration_ms > 0 {
                ms.clamp(0, self.video_duration_ms)
            } else {
                ms.max(0)
            };
            player.seek_ms(self.video_position_ms);
            self.ensure_video_frame_poller(window, cx);
            cx.notify();
        }
    }

    pub fn refresh_video_frame(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if let Some(player) = &self.player {
            player.refresh_current();
            self.ensure_video_frame_poller(window, cx);
        } else {
            self.render_static_frame(window, cx);
        }
    }

    fn stop_video_player(&mut self, window: &mut Window) {
        if let Some(mut p) = self.player.take() {
            p.stop();
        }
        self.is_playing = false;
        self.replace_stage_images(None, None, window);
    }

    pub fn export_current_cube(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(source) = self.active_lut.clone() else {
            AppState::toast(
                ToastSpec::new("请先加载一份 .cube 或内置 LUT", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        if self.is_exporting {
            return;
        }
        let target_size = self.export_target_size();
        let suggested =
            cx.global::<AppState>()
                .lut
                .suggested_filename(&source, &self.params, target_size);
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new("3D LUT 文件 (*.cube)", "*.cube")];
        let Some(dest) = dialogs.save_file("导出分离 LUT (.cube)", &suggested, &filters) else {
            return;
        };
        self.run_export_jobs(vec![(self.params.clone(), dest)], window, cx);
    }

    pub fn export_all_four_cubes(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(source) = self.active_lut.clone() else {
            AppState::toast(
                ToastSpec::new("请先加载一份 .cube 或内置 LUT", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        if self.is_exporting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let Some(folder) = dialogs.pick_folder("选择全套 4 份 LUT 的输出目录") else {
            return;
        };
        let target_size = self.export_target_size();
        let lut_svc = cx.global::<AppState>().lut.clone();
        let modes = ["color", "light", "rebuild", "original"];
        let jobs = modes
            .into_iter()
            .map(|m| {
                let mut p = self.params.clone();
                p.mode = m.to_string();
                let name = lut_svc.suggested_filename(&source, &p, target_size);
                (p, folder.join(name))
            })
            .collect();
        self.run_export_jobs(jobs, window, cx);
    }

    fn run_export_jobs(
        &mut self,
        jobs: Vec<(LutPreviewParams, PathBuf)>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(source) = self.active_lut.clone() else {
            return;
        };
        let (lut_svc, task_hub) = {
            let s = cx.global::<AppState>();
            (s.lut.clone(), s.task_hub.clone())
        };
        let Ok(task_handle) = task_hub.begin(PageId::Lut, "导出分离 LUT", true) else {
            AppState::toast(
                ToastSpec::new("当前正在准备更新或退出，暂不能导出", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        let cancel = task_handle.shutdown();
        self.export_cancel = Some(cancel.clone());
        self.is_exporting = true;
        self.export_progress = Some(0.0);
        self.status_notice = None;
        cx.notify();

        let target_size = self.export_target_size();
        let interp = self.export_interp_index as i64;
        let precision = self.export_precision;
        let total = jobs.len().max(1);

        let task = cx.spawn_in(window, async move |this, cx| {
            let result = cx
                .background_executor()
                .spawn(async move {
                    let mut outputs = Vec::new();
                    for (idx, (params, dest)) in jobs.into_iter().enumerate() {
                        if cancel.status() != 0 {
                            return Err("已取消导出".to_string());
                        }
                        task_handle.report(
                            Some(((idx as f64) / (total as f64)) * 100.0),
                            format!("正在导出并校验 ({}/{total})", idx + 1),
                        );
                        let out = lut_svc.export_cube(
                            &source,
                            &params,
                            target_size,
                            interp,
                            precision,
                            &dest,
                            cancel.clone(),
                        )?;
                        outputs.push(out);
                    }
                    task_handle.report(Some(100.0), "导出完成");
                    Ok::<Vec<String>, String>(outputs)
                })
                .await;

            let _ = this.update(cx, |page, cx| {
                page.is_exporting = false;
                page.export_progress = None;
                page.export_cancel = None;
                match result {
                    Ok(outputs) => {
                        if let Some(first) = outputs.first()
                            && let Some(parent) = Path::new(first).parent()
                        {
                            page.last_output_dir = Some(parent.to_string_lossy().into_owned());
                        }
                        let msg = format!("已导出并校验通过 {} 份 .cube 文件", outputs.len());
                        page.status_notice =
                            Some((NoticeSeverity::Success, "LUT 导出完成".into(), msg.clone()));
                        AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                    }
                    Err(err) => {
                        let sev = if err.contains("取消") {
                            NoticeSeverity::Info
                        } else {
                            NoticeSeverity::Error
                        };
                        page.status_notice = Some((sev, "导出未完成".into(), err.clone()));
                        AppState::toast(
                            ToastSpec::new(
                                err,
                                if sev == NoticeSeverity::Error {
                                    ToastSeverity::Error
                                } else {
                                    ToastSeverity::Info
                                },
                            ),
                            cx,
                        );
                    }
                }
                cx.notify();
            });
        });
        self.export_task = Some(task);
    }

    pub fn cancel_export(&mut self, cx: &mut Context<Self>) {
        if let Some(c) = &self.export_cancel {
            c.cancel();
        }
        cx.notify();
    }

    pub fn open_last_output_dir(&self, cx: &mut Context<Self>) {
        if let Some(dir) = &self.last_output_dir {
            let _ = cx
                .global::<AppState>()
                .platform
                .shell
                .open_folder(Path::new(dir));
        }
    }

    pub fn handle_key_down(
        &mut self,
        ev: &KeyDownEvent,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.lut_search_input.focus_handle(cx).is_focused(window) {
            return;
        }
        match ev.keystroke.key.as_str() {
            "space" if self.player.is_some() => {
                self.toggle_play_pause(window, cx);
                cx.stop_propagation();
            }
            "left" if self.player.is_some() => {
                self.step_video_frame(-1, window, cx);
                cx.stop_propagation();
            }
            "right" if self.player.is_some() => {
                self.step_video_frame(1, window, cx);
                cx.stop_propagation();
            }
            "h" => {
                if !self.holding_original {
                    self.holding_original = true;
                    cx.notify();
                }
                cx.stop_propagation();
            }
            _ => {}
        }
    }

    pub fn handle_key_up(&mut self, ev: &KeyUpEvent, _window: &mut Window, cx: &mut Context<Self>) {
        if ev.keystroke.key == "h" && self.holding_original {
            self.holding_original = false;
            cx.notify();
        }
    }
}

impl Focusable for SplitLutPage {
    fn focus_handle(&self, _cx: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for SplitLutPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        self.page_active = true;
        self.ensure_video_frame_poller(window, cx);
        window.focus(&self.focus_handle, cx);
        self.refresh_tool_paths(cx);
        if !self.initialized {
            self.initialized = true;
            self.load_saved_workspace(window, cx);
        }
        if let Some(p) = param {
            match p {
                NavParam::Path(path) => {
                    self.handle_dropped_paths(&[PathBuf::from(path.as_ref())], window, cx);
                }
                NavParam::Paths(paths) => {
                    self.handle_dropped_paths(&paths, window, cx);
                }
                NavParam::Section(_) => {}
            }
        }
        cx.notify();
    }

    fn on_leave(&mut self, cx: &mut Context<Self>) {
        if let Some(player) = &self.player {
            player.set_paused(true);
        }
        self.is_playing = false;
        self.page_active = false;
        cx.global::<AppState>().lut.release_gpu_media();
        cx.notify();
    }

    fn blocks_shell_shortcuts(&self, cx: &App) -> bool {
        self.is_exporting || self.lut_search_input.read(cx).value().len() > 200
    }
}
