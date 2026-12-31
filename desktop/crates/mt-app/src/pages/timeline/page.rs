use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    App, AppContext as _, ClipboardItem, Context, Entity, FocusHandle, Focusable, SharedString,
    Subscription, Task, Window,
};
use mt_backend::CancelToken;
use mt_contract::timeline::{
    DiscoveredDraft, DiscoveredProject, ParsedTimeline, ResolveConversionRunResponse,
};
use mt_ui::{
    IndexPath, InputEvent, InputState, NoticeSeverity, SearchableVec, SelectEvent, SelectState,
    UniformListScrollHandle,
};
use std::cell::Cell;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::rc::Rc;

pub const DEFAULT_TIMECODE: &str = "01:00:00:00";
pub const SORT_LABELS: [&str; 4] = ["最近修改优先", "名称 A-Z", "时长最长优先", "片段数最多优先"];
pub const OUTPUT_LABELS: [&str; 2] = ["带音频 XML", "纯视频 XML"];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DraftFilter {
    All,
    Ready,
    Flags,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DetailFilter {
    All,
    Speed,
    Transition,
    Effect,
    Keyframe,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DetailKind {
    Speed,
    Transition,
    Effect,
    Keyframe,
}

#[derive(Debug, Clone)]
pub struct DetailItem {
    pub kind: DetailKind,
    pub lane: String,
    pub jump: f64,
    pub title: String,
    pub detail: String,
    pub time_text: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Success,
    Cancelled,
    Failed,
}

#[derive(Debug, Clone, Default)]
pub struct DraftCache {
    pub parsed: bool,
    pub ready: bool,
    pub duration_secs: f64,
    pub clip_count: usize,
    pub speed_count: usize,
    pub transition_count: usize,
    pub effect_count: usize,
    pub keyframe_count: usize,
    pub flag_count: usize,
}

impl DraftCache {
    pub fn has_flags(&self) -> bool {
        self.flag_count > 0
            || self.speed_count > 0
            || self.transition_count > 0
            || self.effect_count > 0
            || self.keyframe_count > 0
    }
}

struct ActiveRun {
    cancel: CancelToken,
    _task: Task<()>,
}

pub struct TimelinePage {
    pub focus_handle: FocusHandle,
    pub projects: Vec<DiscoveredProject>,
    pub drafts: Vec<DiscoveredDraft>,
    pub cache: HashMap<String, DraftCache>,
    pub selected_path: Option<String>,
    pub selected_draft: Option<DiscoveredDraft>,
    pub timeline: Option<ParsedTimeline>,
    pub decrypted: bool,
    pub is_parsing: bool,
    pub parse_error: Option<String>,
    pub is_scanning: bool,
    pub scan_text: String,
    pub query: String,
    pub filter: DraftFilter,
    pub sort_mode: usize,
    pub timecode: String,
    pub timecode_mode: usize,
    pub advanced_open: bool,
    pub detail_open: bool,
    pub detail_filter: DetailFilter,
    pub expanded_tracks: bool,
    pub zoom: f32,
    pub playhead_ratio: f64,
    pub scrubbing: bool,
    pub root_dir: String,
    pub output_dir: String,
    pub output_type: usize,
    pub open_after: bool,
    pub convert_details: bool,
    pub is_converting: bool,
    pub is_cancelling: bool,
    pub cancel_requested: bool,
    pub progress: Option<f32>,
    pub status_text: String,
    pub done_output_path: Option<String>,
    pub result_notice: Option<(NoticeSeverity, String, String)>,
    pub last_outcome: Option<Outcome>,
    pub done_reveal_gen: u64,

    pub search_input: Entity<InputState>,
    pub timecode_input: Entity<InputState>,
    pub root_input: Entity<InputState>,
    pub output_input: Entity<InputState>,
    pub sort_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub output_type_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub draft_scroll: UniformListScrollHandle,
    pub board_left: Rc<Cell<f32>>,
    pub board_width: Rc<Cell<f32>>,

    syncing_inputs: bool,
    _subs: Vec<Subscription>,
    has_entered: bool,
    parse_gen: u64,
    parse_cancel: Option<CancelToken>,
    parse_task: Option<Task<()>>,
    waveform_task: Option<Task<()>>,
    scan_task: Option<Task<()>>,
    dialog_task: Option<Task<()>>,
    active_run: Option<ActiveRun>,
}

impl TimelinePage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let (draft_root, isolated, test_root) = {
            let state = cx.global::<AppState>();
            let doc = state.settings.snapshot();
            let isolated = state.platform.paths.is_isolated();
            let test_root = state.platform.paths.test_root.clone();
            (doc.draft_root(), isolated, test_root)
        };
        let output_dir = if isolated {
            test_root
                .unwrap_or_else(|| PathBuf::from("."))
                .join("TimelineOutput")
                .to_string_lossy()
                .into_owned()
        } else {
            String::new()
        };

        let search_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("搜索草稿名称或所属项目…"));
        let timecode_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder(DEFAULT_TIMECODE);
            s.set_value(DEFAULT_TIMECODE, window, cx);
            s
        });
        let root_input = cx.new(|cx| {
            let mut s =
                InputState::new(window, cx).placeholder("选择剪映草稿根目录（多个用 | 分隔）");
            s.set_value(draft_root.clone(), window, cx);
            s
        });
        let output_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder("默认输出至草稿目录");
            s.set_value(output_dir.clone(), window, cx);
            s
        });
        let sort_labels: Vec<SharedString> = SORT_LABELS.iter().map(|s| (*s).into()).collect();
        let sort_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(sort_labels),
                Some(IndexPath::new(0)),
                window,
                cx,
            )
        });
        let output_labels: Vec<SharedString> = OUTPUT_LABELS.iter().map(|s| (*s).into()).collect();
        let output_type_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(output_labels),
                Some(IndexPath::new(0)),
                window,
                cx,
            )
        });

        let mut subs = Vec::new();
        subs.push(cx.subscribe_in(
            &search_input,
            window,
            |this, state, ev: &InputEvent, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(ev, InputEvent::Change) {
                    this.query = state.read(cx).value().to_string();
                    cx.notify();
                }
            },
        ));
        subs.push(cx.subscribe_in(
            &timecode_input,
            window,
            |this, state, ev: &InputEvent, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(ev, InputEvent::Change) {
                    this.timecode = state.read(cx).value().to_string();
                    cx.notify();
                }
            },
        ));
        subs.push(cx.subscribe_in(
            &root_input,
            window,
            |this, state, ev: &InputEvent, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(ev, InputEvent::Change) {
                    this.root_dir = state.read(cx).value().to_string();
                    cx.notify();
                }
            },
        ));
        subs.push(cx.subscribe_in(
            &output_input,
            window,
            |this, state, ev: &InputEvent, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(ev, InputEvent::Change) {
                    this.output_dir = state.read(cx).value().to_string();
                    cx.notify();
                }
            },
        ));
        subs.push(cx.subscribe_in(
            &sort_select,
            window,
            |this, state, ev: &SelectEvent<SearchableVec<SharedString>>, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(ev, SelectEvent::Confirm(_))
                    && let Some(idx) = state.read(cx).selected_index(cx)
                {
                    this.sort_mode = idx.row.min(SORT_LABELS.len() - 1);
                    this.rebuild_drafts();
                    cx.notify();
                }
            },
        ));
        subs.push(cx.subscribe_in(
            &output_type_select,
            window,
            |this, state, ev: &SelectEvent<SearchableVec<SharedString>>, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(ev, SelectEvent::Confirm(_))
                    && let Some(idx) = state.read(cx).selected_index(cx)
                {
                    this.output_type = idx.row.min(OUTPUT_LABELS.len() - 1);
                    cx.notify();
                }
            },
        ));

        Self {
            focus_handle: cx.focus_handle(),
            projects: Vec::new(),
            drafts: Vec::new(),
            cache: HashMap::new(),
            selected_path: None,
            selected_draft: None,
            timeline: None,
            decrypted: false,
            is_parsing: false,
            parse_error: None,
            is_scanning: false,
            scan_text: "尚未扫描草稿目录".into(),
            query: String::new(),
            filter: DraftFilter::All,
            sort_mode: 0,
            timecode: DEFAULT_TIMECODE.into(),
            timecode_mode: 0,
            advanced_open: false,
            detail_open: true,
            detail_filter: DetailFilter::All,
            expanded_tracks: false,
            zoom: 1.0,
            playhead_ratio: 0.0,
            scrubbing: false,
            root_dir: draft_root,
            output_dir,
            output_type: 0,
            open_after: !isolated,
            convert_details: false,
            is_converting: false,
            is_cancelling: false,
            cancel_requested: false,
            progress: None,
            status_text: "请选择左侧草稿开始解析".into(),
            done_output_path: None,
            result_notice: None,
            last_outcome: None,
            done_reveal_gen: 0,
            search_input,
            timecode_input,
            root_input,
            output_input,
            sort_select,
            output_type_select,
            draft_scroll: UniformListScrollHandle::new(),
            board_left: Rc::new(Cell::new(56.0)),
            board_width: Rc::new(Cell::new(600.0)),
            syncing_inputs: false,
            _subs: subs,
            has_entered: false,
            parse_gen: 0,
            parse_cancel: None,
            parse_task: None,
            waveform_task: None,
            scan_task: None,
            dialog_task: None,
            active_run: None,
        }
    }

    fn isolated(&self, cx: &App) -> bool {
        cx.global::<AppState>().platform.paths.is_isolated()
    }

    fn set_input_value(
        &mut self,
        which: InputField,
        value: &str,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.syncing_inputs = true;
        let entity = match which {
            InputField::Search => self.search_input.clone(),
            InputField::Timecode => self.timecode_input.clone(),
            InputField::Root => self.root_input.clone(),
            InputField::Output => self.output_input.clone(),
        };
        entity.update(cx, |state, cx| state.set_value(value, window, cx));
        self.syncing_inputs = false;
    }

    pub fn set_query(&mut self, value: &str, window: &mut Window, cx: &mut Context<Self>) {
        self.query = value.to_string();
        self.set_input_value(InputField::Search, value, window, cx);
        cx.notify();
    }

    pub fn set_timecode(&mut self, value: &str, window: &mut Window, cx: &mut Context<Self>) {
        self.timecode = value.to_string();
        self.set_input_value(InputField::Timecode, value, window, cx);
        cx.notify();
    }

    pub fn set_filter(&mut self, filter: DraftFilter, cx: &mut Context<Self>) {
        if self.filter != filter {
            self.filter = filter;
            cx.notify();
        }
    }

    pub fn set_sort(&mut self, mode: usize, cx: &mut Context<Self>) {
        self.sort_mode = mode.min(SORT_LABELS.len() - 1);
        self.rebuild_drafts();
        cx.notify();
    }

    pub fn set_timecode_mode(&mut self, mode: usize, cx: &mut Context<Self>) {
        let mode = if mode == 0 { 0 } else { 1 };
        if mode == 0 && !self.df_allowed() {
            self.status_text = "当前帧率不是 29.97 / 59.94，DF 丢帧时间码不可用，请使用 NDF".into();
            cx.notify();
            return;
        }
        self.timecode_mode = mode;
        cx.notify();
    }

    pub fn df_allowed(&self) -> bool {
        match &self.timeline {
            None => true,
            Some(tl) => fps_supports_df(tl.fps),
        }
    }

    pub fn counts(&self) -> (usize, usize, usize) {
        let all = self.drafts.len();
        let mut ready = 0usize;
        let mut flags = 0usize;
        for d in &self.drafts {
            if let Some(c) = self.cache.get(&d.json_path) {
                if c.ready {
                    ready += 1;
                }
                if c.has_flags() {
                    flags += 1;
                }
            } else {
                ready += 1;
            }
        }
        (all, ready, flags)
    }

    pub fn filtered_drafts(&self) -> Vec<DiscoveredDraft> {
        let q = self.query.trim().to_ascii_lowercase();
        self.drafts
            .iter()
            .filter(|d| {
                if !q.is_empty() {
                    let title = d.title.to_ascii_lowercase();
                    let parent = Path::new(&d.project_path)
                        .file_name()
                        .and_then(|s| s.to_str())
                        .unwrap_or_default()
                        .to_ascii_lowercase();
                    if !title.contains(&q) && !parent.contains(&q) {
                        return false;
                    }
                }
                let cache = self.cache.get(&d.json_path);
                match self.filter {
                    DraftFilter::All => true,
                    DraftFilter::Ready => cache.map(|c| c.ready).unwrap_or(true),
                    DraftFilter::Flags => cache.map(|c| c.has_flags()).unwrap_or(false),
                }
            })
            .cloned()
            .collect()
    }

    fn rebuild_drafts(&mut self) {
        let mut projects = self.projects.clone();
        projects.sort_by_key(|a| std::cmp::Reverse(a.modified_ticks));
        let mut flat = Vec::new();
        for project in &projects {
            let mut drafts = project.drafts.clone();
            let cache = &self.cache;
            drafts.sort_by(|a, b| {
                let sub_cmp = a.is_sub_timeline.cmp(&b.is_sub_timeline);
                if sub_cmp != std::cmp::Ordering::Equal {
                    return sub_cmp;
                }
                match self.sort_mode {
                    1 => a
                        .title
                        .to_ascii_lowercase()
                        .cmp(&b.title.to_ascii_lowercase()),
                    2 => {
                        let ad = cache
                            .get(&a.json_path)
                            .map(|c| c.duration_secs)
                            .unwrap_or(0.0);
                        let bd = cache
                            .get(&b.json_path)
                            .map(|c| c.duration_secs)
                            .unwrap_or(0.0);
                        bd.total_cmp(&ad)
                            .then_with(|| b.modified_ticks.cmp(&a.modified_ticks))
                    }
                    3 => {
                        let ac = cache.get(&a.json_path).map(|c| c.clip_count).unwrap_or(0);
                        let bc = cache.get(&b.json_path).map(|c| c.clip_count).unwrap_or(0);
                        bc.cmp(&ac)
                            .then_with(|| b.modified_ticks.cmp(&a.modified_ticks))
                    }
                    _ => b.modified_ticks.cmp(&a.modified_ticks),
                }
            });
            flat.extend(drafts);
        }
        self.drafts = flat;
    }

    pub fn refresh_scan(&mut self, refresh: bool, window: &mut Window, cx: &mut Context<Self>) {
        let svc = cx.global::<AppState>().timeline.clone();
        let configured = cx.global::<AppState>().settings.snapshot().draft_root();
        let explicit: Vec<String> = self
            .root_dir
            .split('|')
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect();
        let roots = if explicit.is_empty() {
            svc.default_roots(&configured)
        } else {
            explicit
        };
        if roots.is_empty() {
            self.is_scanning = false;
            self.scan_text = "未找到默认草稿目录，请点击「选择根目录」指定剪映草稿位置".into();
            self.status_text = "未找到默认草稿目录，请选择草稿根目录".into();
            cx.notify();
            return;
        }
        self.is_scanning = true;
        self.scan_text = "正在扫描草稿目录…".into();
        if !self.is_parsing && !self.is_converting {
            self.status_text = "正在扫描草稿目录…".into();
        }
        cx.notify();
        let task = cx.spawn_in(window, async move |this, cx| {
            let projects = cx
                .background_executor()
                .spawn(async move { svc.discover_projects(&roots, refresh) })
                .await;
            let _ = this.update_in(cx, |page, _, cx| {
                page.is_scanning = false;
                page.projects = projects;
                // 重新扫描后，清理已不存在草稿的缓存，以及上次解析失败留下的陈旧 FAILED 状态。
                let valid_paths: std::collections::HashSet<String> = page
                    .projects
                    .iter()
                    .flat_map(|p| p.drafts.iter().map(|d| d.json_path.clone()))
                    .collect();
                page.cache
                    .retain(|path, cache| cache.ready && valid_paths.contains(path));
                if !page.is_parsing {
                    page.parse_error = None;
                }
                if !page.is_converting && !page.is_parsing {
                    page.last_outcome = None;
                    page.result_notice = None;
                    page.is_cancelling = false;
                    page.cancel_requested = false;
                    page.progress = None;
                }
                if let Some(selected) = page.selected_path.clone()
                    && !valid_paths
                        .iter()
                        .any(|p| p.eq_ignore_ascii_case(&selected))
                {
                    page.parse_gen = page.parse_gen.wrapping_add(1);
                    if let Some(cancel) = page.parse_cancel.take() {
                        cancel.cancel();
                    }
                    page.parse_task = None;
                    page.waveform_task = None;
                    page.is_parsing = false;
                    page.selected_path = None;
                    page.selected_draft = None;
                    page.timeline = None;
                    page.parse_error = None;
                    page.decrypted = false;
                    page.done_output_path = None;
                    page.playhead_ratio = 0.0;
                }
                page.rebuild_drafts();
                page.scan_text = format!(
                    "共 {} 个项目 · {} 个草稿",
                    page.projects.len(),
                    page.drafts.len()
                );
                if page.drafts.is_empty() {
                    page.scan_text.push_str("（未发现可转换草稿）");
                }
                if !page.is_parsing && !page.is_converting {
                    page.status_text = format!(
                        "已刷新草稿列表：共 {} 个项目 · {} 个草稿",
                        page.projects.len(),
                        page.drafts.len()
                    );
                }
                if refresh && !page.is_parsing && !page.is_converting {
                    AppState::toast(
                        ToastSpec::new(
                            format!("发现草稿完成：共 {} 个草稿", page.drafts.len()),
                            ToastSeverity::Info,
                        ),
                        cx,
                    );
                }
                cx.notify();
            });
        });
        self.scan_task = Some(task);
    }

    pub fn set_root_dir(&mut self, value: &str, window: &mut Window, cx: &mut Context<Self>) {
        self.root_dir = value.to_string();
        self.set_input_value(InputField::Root, value, window, cx);
        let settings = cx.global::<AppState>().settings.clone();
        let saved = value.to_string();
        cx.background_spawn(async move {
            let mut doc = settings.snapshot();
            doc.set_draft_root(&saved);
            let _ = settings.commit(doc);
        })
        .detach();
        cx.notify();
    }

    pub fn set_root_and_scan(&mut self, value: &str, window: &mut Window, cx: &mut Context<Self>) {
        self.set_root_dir(value, window, cx);
        self.refresh_scan(true, window, cx);
    }

    pub fn pick_root_folder(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择剪映草稿根目录") })
                .await;
            if let Some(dir) = picked {
                let s = dir.to_string_lossy().into_owned();
                let _ = this.update_in(cx, |page, window, cx| {
                    page.set_root_and_scan(&s, window, cx);
                });
            }
        });
        self.dialog_task = Some(task);
    }

    pub fn pick_output_folder(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择时间线输出目录") })
                .await;
            if let Some(dir) = picked {
                let s = dir.to_string_lossy().into_owned();
                let _ = this.update_in(cx, |page, window, cx| {
                    page.output_dir = s.clone();
                    page.set_input_value(InputField::Output, &s, window, cx);
                    cx.notify();
                });
            }
        });
        self.dialog_task = Some(task);
    }

    pub fn select_path(&mut self, path: &str, window: &mut Window, cx: &mut Context<Self>) {
        let path = path.trim().to_string();
        if path.is_empty() {
            return;
        }
        let existing = self
            .drafts
            .iter()
            .find(|d| d.json_path.eq_ignore_ascii_case(&path))
            .cloned();
        let draft = existing.unwrap_or_else(|| {
            let p = Path::new(&path);
            let title = p
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("时间线草稿")
                .trim_end_matches(".json")
                .to_string();
            DiscoveredDraft {
                title,
                json_path: path.clone(),
                project_path: p
                    .parent()
                    .and_then(|x| x.parent())
                    .map(|x| x.to_string_lossy().into_owned())
                    .unwrap_or_default(),
                parent_timeline_path: String::new(),
                output_directory: p
                    .parent()
                    .map(|x| x.to_string_lossy().into_owned())
                    .unwrap_or_default(),
                subtitle: String::new(),
                is_sub_timeline: false,
                modified_ticks: 0,
            }
        });
        self.select_draft(draft, window, cx);
    }

    pub fn select_draft(
        &mut self,
        draft: DiscoveredDraft,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.selected_path = Some(draft.json_path.clone());
        self.selected_draft = Some(draft.clone());
        self.timeline = None;
        self.parse_error = None;
        self.is_parsing = true;
        self.decrypted = false;
        self.playhead_ratio = 0.0;
        self.detail_filter = DetailFilter::All;
        self.detail_open = true;
        self.done_output_path = None;
        self.result_notice = None;
        self.last_outcome = None;
        self.is_cancelling = false;
        self.cancel_requested = false;
        self.progress = None;
        self.status_text = "正在解析草稿…".into();
        self.parse_gen = self.parse_gen.wrapping_add(1);
        let generation = self.parse_gen;
        if let Some(old) = self.parse_cancel.take() {
            old.cancel();
        }
        let cancel = CancelToken::new();
        self.parse_cancel = Some(cancel.clone());
        let svc = cx.global::<AppState>().timeline.clone();
        let path = draft.json_path.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move { svc.load_and_parse_draft(&path, &cancel) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| {
                if page.parse_gen != generation {
                    return;
                }
                page.apply_parse_result(generation, res, window, cx);
            });
        });
        self.parse_task = Some(task);
        cx.notify();
    }

    fn apply_parse_result(
        &mut self,
        generation: u64,
        res: Result<(ParsedTimeline, bool), String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.is_parsing = false;
        self.parse_cancel = None;
        self.parse_task = None;
        let Some(draft) = self.selected_draft.clone() else {
            return;
        };
        match res {
            Ok((timeline, decrypted)) => {
                let ready = timeline.error.trim().is_empty()
                    && (timeline.duration_microseconds > 0
                        || timeline.has_exportable_segment
                        || !timeline.clips.is_empty());
                self.cache.insert(
                    draft.json_path.clone(),
                    DraftCache {
                        parsed: true,
                        ready,
                        duration_secs: timeline.duration_microseconds.max(0) as f64 / 1_000_000.0,
                        clip_count: timeline.clips.len(),
                        speed_count: timeline.speeds.len(),
                        transition_count: timeline.transitions.len(),
                        effect_count: timeline.effects.len(),
                        keyframe_count: timeline.keyframes.len(),
                        flag_count: timeline.flags.len(),
                    },
                );
                self.decrypted = decrypted;
                self.parse_error = if timeline.error.trim().is_empty() {
                    None
                } else {
                    Some(timeline.error.clone())
                };
                if !fps_supports_df(timeline.fps) && self.timecode_mode == 0 {
                    self.timecode_mode = 1;
                }
                self.timeline = Some(timeline);
                self.playhead_ratio = 0.0;
                self.status_text = if decrypted {
                    "草稿已自动解密并完成解析".into()
                } else {
                    "草稿解析完成".into()
                };
                if let Some(err) = &self.parse_error {
                    self.result_notice =
                        Some((NoticeSeverity::Warning, "解析提示".into(), err.clone()));
                }
                self.rebuild_drafts();
                self.spawn_waveform_loading(generation, window, cx);
            }
            Err(msg) => {
                self.cache.insert(
                    draft.json_path.clone(),
                    DraftCache {
                        parsed: true,
                        ready: false,
                        ..Default::default()
                    },
                );
                self.timeline = None;
                self.parse_error = Some(msg.clone());
                self.status_text = msg.clone();
                self.result_notice = Some((NoticeSeverity::Error, "解析失败".into(), msg.clone()));
                AppState::toast(ToastSpec::new(msg, ToastSeverity::Error), cx);
            }
        }
        cx.notify();
    }

    fn spawn_waveform_loading(
        &mut self,
        generation: u64,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.isolated(cx) {
            return;
        }
        let svc = cx.global::<AppState>().timeline.clone();
        let tools = cx.global::<AppState>().tools.clone();
        let doc = cx.global::<AppState>().settings.snapshot();
        let Some(timeline) = &self.timeline else {
            return;
        };
        let mut pending: Vec<(usize, String, f64, f64)> = Vec::new();
        for (idx, clip) in timeline.clips.iter().enumerate() {
            if clip.lane.starts_with('A')
                && clip.waveform.is_empty()
                && !clip.source_path.trim().is_empty()
            {
                pending.push((
                    idx,
                    clip.source_path.clone(),
                    clip.source_start,
                    clip.duration,
                ));
            }
        }
        if pending.is_empty() {
            return;
        }
        let cancel = self.parse_cancel.clone().unwrap_or_default();
        let task = cx.spawn_in(window, async move |this, cx| {
            let ffmpeg = cx
                .background_executor()
                .spawn(async move {
                    tools
                        .probe_one("ffmpeg", &doc.tool_path("ffmpeg"))
                        .path
                        .unwrap_or_default()
                })
                .await;
            if ffmpeg.trim().is_empty() {
                return;
            }
            for (idx, source, start, duration) in pending {
                let svc_bg = svc.clone();
                let ff_bg = ffmpeg.clone();
                let cancel_bg = cancel.clone();
                let peaks = cx
                    .background_executor()
                    .spawn(async move {
                        svc_bg.read_waveform(&ff_bg, &source, start, duration, cancel_bg)
                    })
                    .await;
                if peaks.is_empty() {
                    continue;
                }
                let keep = this.update_in(cx, |page, _, cx| {
                    if page.parse_gen == generation
                        && let Some(tl) = &mut page.timeline
                        && let Some(clip) = tl.clips.get_mut(idx)
                    {
                        clip.waveform = peaks.clone();
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });
        self.waveform_task = Some(task);
    }

    pub fn toggle_detail_open(&mut self, cx: &mut Context<Self>) {
        self.detail_open = !self.detail_open;
        cx.notify();
    }

    pub fn set_detail_filter(&mut self, filter: DetailFilter, cx: &mut Context<Self>) {
        if self.detail_filter != filter {
            self.detail_filter = filter;
            cx.notify();
        }
    }

    pub fn toggle_expanded_tracks(&mut self, cx: &mut Context<Self>) {
        self.expanded_tracks = !self.expanded_tracks;
        cx.notify();
    }

    pub fn set_zoom(&mut self, zoom: f32, cx: &mut Context<Self>) {
        self.zoom = zoom.clamp(1.0, 4.0);
        cx.notify();
    }

    pub fn effective_duration(&self) -> f64 {
        let Some(tl) = &self.timeline else {
            return 0.0;
        };
        let mut max = (tl.duration_microseconds.max(0) as f64) / 1_000_000.0;
        for c in &tl.clips {
            max = max.max(c.start + c.duration);
        }
        for f in &tl.flags {
            max = max.max(f.start);
        }
        for s in &tl.speeds {
            max = max.max(s.start + s.duration);
        }
        for t in &tl.transitions {
            max = max.max(t.start + t.duration);
        }
        for e in &tl.effects {
            max = max.max(e.start + e.duration);
        }
        for k in &tl.keyframes {
            max = max.max(k.start + k.duration);
        }
        if max > 0.001 { max } else { 0.0 }
    }

    pub fn current_timecode(&self) -> String {
        let fps = self
            .timeline
            .as_ref()
            .map(|t| t.fps)
            .filter(|f| *f > 0.0)
            .unwrap_or(30.0);
        let start = timecode_to_seconds(&self.timecode, fps);
        let total = start + self.playhead_ratio.clamp(0.0, 1.0) * self.effective_duration();
        format_timecode(total, fps, self.timecode_mode == 0 && fps_supports_df(fps))
    }

    pub fn scrub_to_x(&mut self, window_x: f32, cx: &mut Context<Self>) {
        let left = self.board_left.get();
        let width = self.board_width.get();
        if width <= 1.0 {
            return;
        }
        let ratio = ((window_x - left) / width).clamp(0.0, 1.0) as f64;
        if (ratio - self.playhead_ratio).abs() > 1e-6 {
            self.playhead_ratio = ratio;
            cx.notify();
        }
    }

    pub fn jump_to_seconds(&mut self, seconds: f64, cx: &mut Context<Self>) {
        let dur = self.effective_duration();
        if dur <= 0.0 {
            return;
        }
        self.playhead_ratio = (seconds / dur).clamp(0.0, 1.0);
        cx.notify();
    }

    pub fn detail_summary(&self) -> String {
        let (s, t, e, k) = self.detail_counts();
        format!("变速 {s} · 转场 {t} · 特效 {e} · 关键帧 {k}")
    }

    pub fn detail_counts(&self) -> (usize, usize, usize, usize) {
        match &self.timeline {
            Some(tl) => (
                tl.speeds.len(),
                tl.transitions.len(),
                tl.effects.len(),
                tl.keyframes.len(),
            ),
            None => (0, 0, 0, 0),
        }
    }

    pub fn detail_items(&self) -> Vec<DetailItem> {
        let Some(tl) = &self.timeline else {
            return Vec::new();
        };
        build_detail_items(tl)
    }

    pub fn filtered_detail_items(&self) -> Vec<DetailItem> {
        let items = self.detail_items();
        match self.detail_filter {
            DetailFilter::All => items,
            DetailFilter::Speed => items
                .into_iter()
                .filter(|i| i.kind == DetailKind::Speed)
                .collect(),
            DetailFilter::Transition => items
                .into_iter()
                .filter(|i| i.kind == DetailKind::Transition)
                .collect(),
            DetailFilter::Effect => items
                .into_iter()
                .filter(|i| i.kind == DetailKind::Effect)
                .collect(),
            DetailFilter::Keyframe => items
                .into_iter()
                .filter(|i| i.kind == DetailKind::Keyframe)
                .collect(),
        }
    }

    pub fn output_preview(&self) -> String {
        let custom = self.output_dir.trim();
        if !custom.is_empty() {
            return custom.to_string();
        }
        if let Some(d) = &self.selected_draft {
            let o = d.output_directory.trim();
            if !o.is_empty() {
                return o.to_string();
            }
        }
        "（请先选择草稿或设置输出目录）".into()
    }

    pub fn draft_tag(&self) -> &'static str {
        if self.is_converting {
            return "CONVERTING";
        }
        match self.last_outcome {
            Some(Outcome::Success) => "RESOLVE READY",
            Some(Outcome::Cancelled) => "CANCELLED",
            Some(Outcome::Failed) => "FAILED",
            None => {
                if self.is_parsing {
                    "PARSING"
                } else if self.parse_error.is_some() {
                    "FAILED"
                } else if self.timeline.is_some() {
                    "RESOLVE READY"
                } else {
                    "WAITING"
                }
            }
        }
    }

    fn fail_conversion(&mut self, title: &str, msg: String, cx: &mut Context<Self>) {
        self.status_text = msg.clone();
        self.result_notice = Some((NoticeSeverity::Error, title.to_string(), msg.clone()));
        self.last_outcome = Some(Outcome::Failed);
        AppState::toast(ToastSpec::new(msg, ToastSeverity::Error), cx);
        cx.notify();
    }

    pub fn start_conversion(&mut self, _window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting {
            return;
        }
        let Some(draft) = self.selected_draft.clone() else {
            self.fail_conversion("无法开始转换", "请先选择左侧草稿".into(), cx);
            return;
        };
        if self.is_parsing {
            self.fail_conversion("请稍候", "草稿仍在解析中，请等待解析完成".into(), cx);
            return;
        }
        let Some(tl) = &self.timeline else {
            self.fail_conversion("无法开始转换", "草稿尚未解析完成".into(), cx);
            return;
        };
        if !tl.error.trim().is_empty() {
            let err = tl.error.clone();
            self.fail_conversion("草稿不可转换", err, cx);
            return;
        }
        let out_dir = if self.output_dir.trim().is_empty() {
            draft.output_directory.trim().to_string()
        } else {
            self.output_dir.trim().to_string()
        };
        if out_dir.is_empty()
            || !Path::new(&out_dir).is_absolute()
            || out_dir.contains('"')
            || out_dir.contains('\n')
            || out_dir.contains('\r')
        {
            self.fail_conversion(
                "输出目录无效",
                format!("请设置有效的绝对输出目录：{out_dir}"),
                cx,
            );
            return;
        }
        let output_types = if self.output_type == 1 {
            "video_df"
        } else if self.timecode_mode == 1 {
            "audio_comp"
        } else {
            "audio_df"
        };
        let hub = cx.global::<AppState>().task_hub.clone();
        let task_handle = match hub.begin(PageId::Timeline, "转换时间线 XML", true) {
            Ok(h) => h,
            Err(err) => {
                self.fail_conversion("无法启动转换", format!("任务中心注册失败：{err}"), cx);
                return;
            }
        };
        let cancel = CancelToken::new();
        let svc = cx.global::<AppState>().timeline.clone();
        let tools = cx.global::<AppState>().tools.clone();
        let doc = cx.global::<AppState>().settings.snapshot();
        let (tx, rx) = smol::channel::unbounded::<(i32, String)>();
        let path_bg = draft.json_path.clone();
        let out_bg = out_dir.clone();
        let out_ui = out_dir.clone();
        let cancel_bg = cancel.clone();
        let work = cx.background_executor().spawn(async move {
            let ffprobe = tools
                .probe_one("ffprobe", &doc.tool_path("ffprobe"))
                .path
                .unwrap_or_default();
            let tx_progress = tx.clone();
            let res = svc.run_conversion(
                &path_bg,
                &out_bg,
                output_types,
                &ffprobe,
                None,
                cancel_bg,
                &move |pct, msg| {
                    let _ = tx_progress.try_send((pct, msg));
                },
            );
            drop(tx);
            res
        });

        self.is_converting = true;
        self.is_cancelling = false;
        self.cancel_requested = false;
        self.progress = Some(0.0);
        self.status_text = "正在转换时间线 XML…".into();
        self.result_notice = None;
        self.last_outcome = None;
        self.done_output_path = None;
        cx.notify();

        let task = cx.spawn(async move |this, cx| {
            while let Ok((pct, msg)) = rx.recv().await {
                let keep = this.update(cx, |page, cx| {
                    if pct >= 0 {
                        let clamped = pct.clamp(0, 100) as f32;
                        page.progress = Some(clamped);
                        let detail = if msg.trim().is_empty() {
                            "转换中".to_string()
                        } else {
                            msg.clone()
                        };
                        task_handle.report(Some(clamped as f64), detail);
                    }
                    if !msg.trim().is_empty() {
                        page.status_text = msg;
                    }
                    cx.notify();
                });
                if keep.is_err() {
                    break;
                }
            }
            let result = work.await;
            drop(task_handle);
            let _ = this.update(cx, |page, cx| {
                page.finish_conversion(result, out_ui, cx);
            });
        });
        self.active_run = Some(ActiveRun {
            cancel,
            _task: task,
        });
    }

    pub fn cancel_conversion(&mut self, cx: &mut Context<Self>) {
        // 解析阶段取消：立即作废本次解析代际、通知工作线程取消，并恢复可操作状态。
        if self.is_parsing {
            self.parse_gen = self.parse_gen.wrapping_add(1);
            if let Some(cancel) = self.parse_cancel.take() {
                cancel.cancel();
            }
            self.parse_task = None;
            self.waveform_task = None;
            self.is_parsing = false;
            self.decrypted = false;
            self.timeline = None;
            self.parse_error = None;
            self.is_cancelling = false;
            self.cancel_requested = false;
            self.progress = None;
            self.status_text = "已取消解析".into();
            if let Some(path) = self.selected_path.as_ref() {
                self.cache.remove(path);
            }
            self.result_notice = Some((
                NoticeSeverity::Info,
                "已取消解析".into(),
                "已停止当前草稿解析，可重新选择草稿继续。".into(),
            ));
            AppState::toast(ToastSpec::new("已取消草稿解析", ToastSeverity::Info), cx);
            cx.notify();
            return;
        }
        if !self.is_converting || self.is_cancelling {
            return;
        }
        self.is_cancelling = true;
        self.cancel_requested = true;
        self.status_text = "正在取消转换…".into();
        if let Some(run) = &self.active_run {
            run.cancel.cancel();
        }
        cx.notify();
    }

    fn finish_conversion(
        &mut self,
        result: Result<ResolveConversionRunResponse, String>,
        fallback_out_dir: String,
        cx: &mut Context<Self>,
    ) {
        let was_cancelled = self.cancel_requested;
        self.is_converting = false;
        self.is_cancelling = false;
        self.cancel_requested = false;
        self.active_run = None;
        match result {
            Ok(resp) => {
                let out = if resp.output_directory.trim().is_empty() {
                    fallback_out_dir
                } else {
                    resp.output_directory.clone()
                };
                self.progress = Some(100.0);
                self.status_text = if resp.message.trim().is_empty() {
                    "已生成达芬奇 XML".into()
                } else {
                    resp.message.clone()
                };
                self.done_output_path = Some(out.clone());
                self.done_reveal_gen = self.done_reveal_gen.wrapping_add(1);
                self.last_outcome = Some(Outcome::Success);
                let msg = format!("已生成达芬奇 XML：{out}");
                self.result_notice =
                    Some((NoticeSeverity::Success, "转换完成".into(), msg.clone()));
                AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                if self.open_after && !self.isolated(cx) {
                    let shell = cx.global::<AppState>().platform.shell.clone();
                    let _ = shell.open_folder(Path::new(&out));
                }
            }
            Err(msg) => {
                let cancelled = was_cancelled || msg.contains("取消") || msg.contains("cancel");
                if cancelled {
                    self.progress = Some(0.0);
                    self.status_text = "已取消转换".into();
                    self.last_outcome = Some(Outcome::Cancelled);
                    self.result_notice = Some((
                        NoticeSeverity::Info,
                        "已取消转换".into(),
                        "未生成输出文件，可调整设置后重新转换。".into(),
                    ));
                    AppState::toast(ToastSpec::new("已取消时间线转换", ToastSeverity::Info), cx);
                } else {
                    self.progress = Some(0.0);
                    self.status_text = msg.clone();
                    self.last_outcome = Some(Outcome::Failed);
                    self.result_notice =
                        Some((NoticeSeverity::Error, "转换失败".into(), msg.clone()));
                    AppState::toast(ToastSpec::new(msg, ToastSeverity::Error), cx);
                }
            }
        }
        cx.notify();
    }

    pub fn copy_done_output(&self, cx: &mut Context<Self>) {
        let Some(path) = &self.done_output_path else {
            return;
        };
        cx.write_to_clipboard(ClipboardItem::new_string(path.clone()));
        AppState::toast(ToastSpec::new("已复制输出路径", ToastSeverity::Info), cx);
        cx.notify();
    }

    pub fn open_done_output(&self, cx: &mut Context<Self>) {
        let Some(path) = &self.done_output_path else {
            return;
        };
        let shell = cx.global::<AppState>().platform.shell.clone();
        let _ = shell.open_folder(Path::new(path));
    }

    pub fn status_line(&self) -> String {
        self.status_text.clone()
    }
}

enum InputField {
    Search,
    Timecode,
    Root,
    Output,
}

impl Focusable for TimelinePage {
    fn focus_handle(&self, _cx: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for TimelinePage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        if let Some(NavParam::Path(path)) = param {
            self.has_entered = true;
            self.select_path(path.as_ref(), window, cx);
            return;
        }
        if !self.has_entered {
            self.has_entered = true;
            self.refresh_scan(false, window, cx);
        }
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {}
}

pub fn fps_supports_df(fps: f64) -> bool {
    // 与 DLL 的 FrameRate::from_fps 一致，排除整数 30 / 60 fps。
    [30.0, 60.0]
        .iter()
        .any(|rate| (fps - rate * 1000.0 / 1001.0).abs() < 0.02)
}

pub fn timecode_to_seconds(tc: &str, fps: f64) -> f64 {
    let parts: Vec<&str> = tc.trim().split(':').collect();
    if parts.len() < 3 || parts.len() > 4 {
        return 3600.0;
    }
    let nums: Option<Vec<i64>> = parts.iter().map(|p| p.trim().parse::<i64>().ok()).collect();
    let Some(nums) = nums else {
        return 3600.0;
    };
    let h = nums[0].max(0);
    let m = nums[1].max(0);
    let s = nums[2].max(0);
    let f = nums.get(3).copied().unwrap_or(0).max(0) as f64;
    let nominal = fps.round().max(1.0);
    h as f64 * 3600.0 + m as f64 * 60.0 + s as f64 + f / nominal
}

pub fn format_timecode(seconds: f64, fps: f64, drop_frame: bool) -> String {
    let nominal = fps.round().max(1.0) as i64;
    let mut frames = (seconds.max(0.0) * fps).floor().max(0.0) as i64;
    if drop_frame && (nominal == 30 || nominal == 60) {
        let drop = if nominal == 60 { 4 } else { 2 };
        let per_min = nominal * 60 - drop;
        let per_10min = nominal * 600 - drop * 9;
        let d = frames / per_10min;
        let m = frames % per_10min;
        frames += drop * 9 * d
            + if m > drop {
                drop * ((m - drop) / per_min)
            } else {
                0
            };
    }
    let ff = frames % nominal;
    let total_secs = frames / nominal;
    let ss = total_secs % 60;
    let mm = (total_secs / 60) % 60;
    let hh = (total_secs / 3600) % 24;
    format!("{hh:02}:{mm:02}:{ss:02}:{ff:02}")
}

pub fn format_duration_meta(microseconds: i64) -> String {
    let total_ms = microseconds.max(0) / 1000;
    let ms = total_ms % 1000;
    let total_s = total_ms / 1000;
    let s = total_s % 60;
    let m = (total_s / 60) % 60;
    let h = total_s / 3600;
    format!("{h:02}:{m:02}:{s:02}.{ms:03}")
}

fn format_detail_time(seconds: f64, fps: f64) -> String {
    let nominal = fps.round().max(1.0) as i64;
    let total_frames = (seconds.max(0.0) * fps).round().max(0.0) as i64;
    let ff = total_frames % nominal;
    let total_s = total_frames / nominal;
    let s = total_s % 60;
    let m = (total_s / 60) % 60;
    let h = total_s / 3600;
    if h > 0 {
        format!("{h:02}:{m:02}:{s:02}.{ff:02}")
    } else {
        format!("{m:02}:{s:02}.{ff:02}")
    }
}

fn join_detail(clip_name: &str, summary: &str) -> String {
    let a = clip_name.trim();
    let b = summary.trim();
    match (a.is_empty(), b.is_empty()) {
        (false, false) => format!("{a} · {b}"),
        (false, true) => a.to_string(),
        (true, false) => b.to_string(),
        (true, true) => String::new(),
    }
}

pub fn build_detail_items(tl: &ParsedTimeline) -> Vec<DetailItem> {
    let fps = if tl.fps > 0.0 { tl.fps } else { 30.0 };
    let mut items = Vec::new();
    for s in &tl.speeds {
        let title = if s.is_curve {
            if s.summary.trim().is_empty() {
                "曲线变速".to_string()
            } else {
                format!("曲线变速 · {}", s.summary.trim())
            }
        } else if s.is_reverse && (s.speed - 1.0).abs() < 0.01 {
            "倒放".to_string()
        } else {
            format!("变速 x{:.2}", s.speed)
        };
        items.push(DetailItem {
            kind: DetailKind::Speed,
            lane: s.lane.clone(),
            jump: s.start,
            title,
            detail: join_detail(&s.clip_name, &s.summary),
            time_text: format_detail_time(s.start, fps),
        });
    }
    for t in &tl.transitions {
        let title = if t.name.trim().is_empty() {
            "转场".to_string()
        } else {
            t.name.clone()
        };
        items.push(DetailItem {
            kind: DetailKind::Transition,
            lane: t.lane.clone(),
            jump: t.start,
            title,
            detail: join_detail(&t.clip_name, &t.summary),
            time_text: format_detail_time(t.start, fps),
        });
    }
    for e in &tl.effects {
        let title = if e.name.trim().is_empty() {
            if e.category.trim().is_empty() {
                "特效".to_string()
            } else {
                e.category.clone()
            }
        } else {
            e.name.clone()
        };
        items.push(DetailItem {
            kind: DetailKind::Effect,
            lane: e.lane.clone(),
            jump: e.start,
            title,
            detail: join_detail(&e.clip_name, &e.summary),
            time_text: format_detail_time(e.start, fps),
        });
    }
    for k in &tl.keyframes {
        let title = if k.property_label.trim().is_empty() {
            "关键帧".to_string()
        } else {
            k.property_label.clone()
        };
        items.push(DetailItem {
            kind: DetailKind::Keyframe,
            lane: k.lane.clone(),
            jump: k.start,
            title,
            detail: join_detail(&k.clip_name, &k.summary),
            time_text: format_detail_time(k.start, fps),
        });
    }
    items.sort_by(|a, b| a.jump.total_cmp(&b.jump).then_with(|| a.lane.cmp(&b.lane)));
    items
}
