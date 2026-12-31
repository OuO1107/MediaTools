use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    App, AppContext as _, Context, Entity, FocusHandle, Focusable, SharedString, Subscription,
    Task, Window,
};
use mt_backend::CancelToken;
use mt_services::{
    CategorySlot, SorterGroupMode, SorterMode, SorterRunResult, SorterScanConfig, SorterScanResult,
};
use mt_ui::{
    ConfirmSpec, IndexPath, NoticeSeverity, SearchableVec, SelectEvent, SelectState, confirm,
};
use std::path::{Path, PathBuf};

pub const SORTER_MODE_LABELS: [&str; 3] = ["按后缀", "按方向 · 快速", "按方向 · 准确（ONNX）"];
pub const SORTER_GROUP_LABELS: [&str; 3] = ["自动识别日期文件夹", "整个选中目录一组", "按日期分组"];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SorterViewMode {
    Grouped,
    Flat,
}

pub struct SorterPage {
    pub focus_handle: FocusHandle,

    pub root_path: String,
    pub mode: SorterMode,
    pub group_mode: SorterGroupMode,
    pub view_mode: SorterViewMode,
    pub active_slot_filter: Option<CategorySlot>,

    pub delete_originals_after_verify: bool,
    pub open_output_after_sort: bool,
    pub enable_direct_ml: bool,
    pub workers: f64,
    pub advanced_open: bool,

    pub is_scanning: bool,
    pub is_sorting: bool,
    pub is_undoing: bool,
    pub progress: Option<f32>,
    pub status_text: String,

    pub scan_result: Option<SorterScanResult>,
    pub last_run: Option<SorterRunResult>,
    pub last_markdown_report_path: Option<String>,
    pub last_json_report_path: Option<String>,
    pub undo_manifest_path: Option<String>,
    pub undo_available: bool,
    pub undo_hint: String,
    pub status_notice: Option<(NoticeSeverity, String, String)>,

    pub mode_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub group_select: Entity<SelectState<SearchableVec<SharedString>>>,

    _subs: Vec<Subscription>,
    cancel_token: Option<CancelToken>,
    bg_task: Option<Task<()>>,
}

impl SorterPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let mode: SorterMode = SorterMode::OrientationFast;
        let group_mode: SorterGroupMode = SorterGroupMode::AutoDate;
        let mode_idx = match mode {
            SorterMode::Extension => 0,
            SorterMode::OrientationFast => 1,
            SorterMode::OrientationAccurate => 2,
        };
        let group_idx = match group_mode {
            SorterGroupMode::AutoDate => 0,
            SorterGroupMode::SingleGroup => 1,
            SorterGroupMode::ByDate => 2,
        };
        let mode_labels: Vec<SharedString> =
            SORTER_MODE_LABELS.iter().map(|s| (*s).into()).collect();
        let group_labels: Vec<SharedString> =
            SORTER_GROUP_LABELS.iter().map(|s| (*s).into()).collect();
        let mode_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(mode_labels),
                Some(IndexPath::new(mode_idx)),
                window,
                cx,
            )
        });
        let group_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(group_labels),
                Some(IndexPath::new(group_idx)),
                window,
                cx,
            )
        });

        let mut subs = Vec::new();
        subs.push(cx.subscribe_in(
            &mode_select,
            window,
            |this, state, ev: &SelectEvent<SearchableVec<SharedString>>, _, cx| {
                if matches!(ev, SelectEvent::Confirm(_))
                    && let Some(idx) = state.read(cx).selected_index(cx)
                {
                    this.mode = match idx.row {
                        0 => SorterMode::Extension,
                        2 => SorterMode::OrientationAccurate,
                        _ => SorterMode::OrientationFast,
                    };
                    this.scan_result = None;
                    cx.notify();
                }
            },
        ));
        subs.push(cx.subscribe_in(
            &group_select,
            window,
            |this, state, ev: &SelectEvent<SearchableVec<SharedString>>, _, cx| {
                if matches!(ev, SelectEvent::Confirm(_))
                    && let Some(idx) = state.read(cx).selected_index(cx)
                {
                    this.group_mode = match idx.row {
                        1 => SorterGroupMode::SingleGroup,
                        2 => SorterGroupMode::ByDate,
                        _ => SorterGroupMode::AutoDate,
                    };
                    cx.notify();
                }
            },
        ));

        Self {
            focus_handle: cx.focus_handle(),
            root_path: String::new(),
            mode,
            group_mode,
            view_mode: SorterViewMode::Grouped,
            active_slot_filter: None,
            delete_originals_after_verify: false,
            open_output_after_sort: true,
            enable_direct_ml: true,
            workers: 4.0,
            advanced_open: false,
            is_scanning: false,
            is_sorting: false,
            is_undoing: false,
            progress: None,
            status_text: "选择素材目录后点击「扫描预览」".to_string(),
            scan_result: None,
            last_run: None,
            last_markdown_report_path: None,
            last_json_report_path: None,
            undo_manifest_path: None,
            undo_available: false,
            undo_hint: String::new(),
            status_notice: None,
            mode_select,
            group_select,
            _subs: subs,
            cancel_token: None,
            bg_task: None,
        }
    }

    pub fn is_busy(&self) -> bool {
        self.is_scanning || self.is_sorting || self.is_undoing
    }

    pub fn pick_root_folder(&mut self, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        if let Some(dir) = dialogs.pick_folder("选择要整理的素材目录") {
            self.set_root_path(dir.to_string_lossy().into_owned(), cx);
        }
    }

    pub fn set_root_path(&mut self, path: String, cx: &mut Context<Self>) {
        if self.is_busy() {
            return;
        }
        self.root_path = path;
        self.scan_result = None;
        self.active_slot_filter = None;
        self.refresh_undo_state(cx);
        cx.notify();
    }

    pub fn handle_dropped_paths(&mut self, paths: &[PathBuf], cx: &mut Context<Self>) {
        if let Some(first) = paths.first() {
            let dir = if first.is_dir() {
                first.to_path_buf()
            } else {
                first
                    .parent()
                    .map(Path::to_path_buf)
                    .unwrap_or_else(|| first.clone())
            };
            self.set_root_path(dir.to_string_lossy().into_owned(), cx);
        }
    }

    pub fn refresh_undo_state(&mut self, cx: &mut Context<Self>) {
        if self.root_path.trim().is_empty() {
            self.undo_manifest_path = None;
            self.undo_available = false;
            self.undo_hint.clear();
            return;
        }
        let sorter = cx.global::<AppState>().sorter.clone();
        if let Some(manifest) = sorter.find_latest_manifest(&self.root_path) {
            let (ok, hint) = sorter.can_undo(&manifest);
            self.undo_manifest_path = Some(manifest);
            self.undo_available = ok;
            self.undo_hint = hint;
        } else {
            self.undo_manifest_path = None;
            self.undo_available = false;
            self.undo_hint.clear();
        }
    }

    fn build_scan_config(&self, cx: &Context<Self>) -> SorterScanConfig {
        let (doc, tools, isolated) = {
            let s = cx.global::<AppState>();
            (
                s.settings.snapshot(),
                s.tools.clone(),
                s.platform.paths.is_isolated(),
            )
        };
        let resolve_tool = |id: &str| {
            let cfg = doc.tool_path(id);
            if isolated {
                cfg
            } else {
                tools.probe_one(id, &cfg).path.unwrap_or(cfg)
            }
        };
        SorterScanConfig {
            mode: self.mode,
            group_mode: self.group_mode,
            horizontal_folder: doc.horizontal_folder_name(),
            vertical_folder: doc.vertical_folder_name(),
            ffprobe_path: resolve_tool("ffprobe"),
            ffmpeg_path: resolve_tool("ffmpeg"),
            onnx_model_path: resolve_tool("orientation-model"),
            onnx_runtime_path: resolve_tool("onnx-runtime"),
            enable_direct_ml: self.enable_direct_ml,
            delete_originals_after_verify: self.delete_originals_after_verify,
        }
    }

    pub fn scan_directory(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_busy() {
            return;
        }
        if self.root_path.trim().is_empty() {
            AppState::toast(
                ToastSpec::new("请先选择或拖入需要整理的素材目录", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        let cfg = self.build_scan_config(cx);
        let (sorter, task_hub) = {
            let s = cx.global::<AppState>();
            (s.sorter.clone(), s.task_hub.clone())
        };
        let Ok(task_handle) = task_hub.begin(PageId::Sorter, "扫描素材目录", true) else {
            return;
        };
        let cancel = task_handle.shutdown();
        self.cancel_token = Some(cancel.clone());
        self.scan_result = None;
        self.is_scanning = true;
        self.progress = None;
        self.status_text = "正在扫描素材并识别分辨率/朝向…".to_string();
        self.status_notice = None;
        cx.notify();

        let root = self.root_path.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move {
                    let r = sorter.scan(&root, None, &cfg, cancel);
                    drop(task_handle);
                    r
                })
                .await;

            let _ = this.update(cx, |page, cx| {
                page.is_scanning = false;
                page.cancel_token = None;
                page.progress = None;
                match res {
                    Ok(scan) => {
                        page.status_text = scan.message.clone();
                        page.scan_result = Some(scan);
                        page.active_slot_filter = None;
                        page.refresh_undo_state(cx);
                    }
                    Err(err) => {
                        page.status_text = "扫描失败".to_string();
                        page.status_notice = Some((
                            NoticeSeverity::Error,
                            "扫描素材目录失败".into(),
                            err.clone(),
                        ));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.bg_task = Some(task);
    }

    pub fn execute_sort(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_busy() {
            return;
        }
        let Some(scan) = self.scan_result.clone() else {
            AppState::toast(
                ToastSpec::new("请先点击「扫描预览」确认待整理清单", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        if scan.items.is_empty() {
            AppState::toast(
                ToastSpec::new("当前目录没有可整理的素材", ToastSeverity::Info),
                cx,
            );
            return;
        }

        let cfg = self.build_scan_config(cx);
        let open_after = self.open_output_after_sort;
        let (sorter, task_hub) = {
            let s = cx.global::<AppState>();
            (s.sorter.clone(), s.task_hub.clone())
        };
        let Ok(task_handle) = task_hub.begin(PageId::Sorter, "整理素材目录", true) else {
            return;
        };
        let cancel = task_handle.shutdown();
        self.cancel_token = Some(cancel.clone());
        self.is_sorting = true;
        self.progress = Some(0.0);
        self.status_text = "正在执行素材归类并生成报告…".to_string();
        self.status_notice = None;
        cx.notify();

        let root = self.root_path.clone();
        let mut items = scan.items;

        let task = cx.spawn_in(window, async move |this, cx| {
            let (res, updated_items) = cx
                .background_executor()
                .spawn(async move {
                    let r = sorter.execute_sort(&root, &mut items, &cfg, cancel);
                    drop(task_handle);
                    (r, items)
                })
                .await;

            let _ = this.update(cx, |page, cx| {
                page.is_sorting = false;
                page.cancel_token = None;
                page.progress = Some(1.0);
                if let Some(sr) = page.scan_result.as_mut() {
                    sr.items = updated_items;
                }
                match res {
                    Ok(run) => {
                        let msg = format!(
                            "整理完成：成功 {} · 跳过 {} · 需复核 {}",
                            run.organized_count, run.skipped_count, run.review_count
                        );
                        let is_clean = !run.cancelled && run.review_count == 0;
                        page.status_text = msg.clone();
                        page.status_notice = Some((
                            if is_clean {
                                NoticeSeverity::Success
                            } else {
                                NoticeSeverity::Warning
                            },
                            "素材整理完成".into(),
                            msg.clone(),
                        ));
                        let md_path = if run.markdown_report.is_empty() {
                            None
                        } else {
                            page.write_report_side(false, &run.markdown_report, cx)
                        };
                        let json_path = if run.json_report.is_empty() {
                            None
                        } else {
                            page.write_report_side(true, &run.json_report, cx)
                        };
                        page.last_markdown_report_path = md_path;
                        page.last_json_report_path = json_path;
                        page.last_run = Some(run);
                        page.refresh_undo_state(cx);
                        AppState::toast(
                            ToastSpec::new(
                                msg,
                                if is_clean {
                                    ToastSeverity::Success
                                } else {
                                    ToastSeverity::Warning
                                },
                            ),
                            cx,
                        );
                        if open_after && !page.root_path.is_empty() {
                            let _ = cx
                                .global::<AppState>()
                                .platform
                                .shell
                                .open_folder(Path::new(&page.root_path));
                        }
                    }
                    Err(err) => {
                        page.refresh_undo_state(cx);
                        page.status_text = "整理失败".to_string();
                        page.status_notice =
                            Some((NoticeSeverity::Error, "执行整理失败".into(), err.clone()));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.bg_task = Some(task);
    }

    pub fn request_undo(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if !self.undo_available || self.is_busy() {
            return;
        }
        let Some(manifest) = self.undo_manifest_path.clone() else {
            return;
        };
        let weak = cx.entity().downgrade();
        confirm(
            ConfirmSpec {
                title: "撤销最近一次素材整理？".into(),
                consequence: format!(
                    "将按照清单把最近一次归类的文件恢复回原位置并清理本次空目录。\n{}",
                    self.undo_hint
                )
                .into(),
                confirm: "确认撤销".into(),
                cancel: "取消".into(),
                danger: true,
                on_confirm: std::rc::Rc::new(move |window, cx| {
                    if let Some(ent) = weak.upgrade() {
                        ent.update(cx, |page, cx| {
                            page.run_undo(manifest.clone(), window, cx);
                        });
                    }
                }),
            },
            window,
            cx,
        );
    }

    fn run_undo(&mut self, manifest: String, window: &mut Window, cx: &mut Context<Self>) {
        let sorter = cx.global::<AppState>().sorter.clone();
        self.is_undoing = true;
        self.status_text = "正在撤销最近一次整理…".to_string();
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move { sorter.undo(&manifest) })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.is_undoing = false;
                match res {
                    Ok(u) => {
                        let msg = format!(
                            "已恢复 {} 项，跳过 {} 项{}",
                            u.restored_count,
                            u.skipped_count,
                            if u.message.is_empty() {
                                String::new()
                            } else {
                                format!(" · {}", u.message)
                            }
                        );
                        page.status_text = msg.clone();
                        page.status_notice = Some((
                            if u.success {
                                NoticeSeverity::Success
                            } else {
                                NoticeSeverity::Warning
                            },
                            "一键撤销完成".into(),
                            msg.clone(),
                        ));
                        page.refresh_undo_state(cx);
                        page.scan_result = None;
                        AppState::toast(
                            ToastSpec::new(
                                msg,
                                if u.success {
                                    ToastSeverity::Success
                                } else {
                                    ToastSeverity::Warning
                                },
                            ),
                            cx,
                        );
                    }
                    Err(err) => {
                        page.status_notice =
                            Some((NoticeSeverity::Error, "撤销失败".into(), err.clone()));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.bg_task = Some(task);
    }

    pub fn cancel_active(&mut self, cx: &mut Context<Self>) {
        if let Some(c) = &self.cancel_token {
            c.cancel();
        }
        cx.notify();
    }

    /// 将单份报告内容写入 app_folder/reports/YYYYMMDD 并返回文件路径。
    fn write_report_side(
        &self,
        is_json: bool,
        content: &str,
        cx: &mut Context<Self>,
    ) -> Option<String> {
        if content.is_empty() {
            return None;
        }
        let app_folder = cx.global::<AppState>().platform.paths.app_folder.clone();
        let now = mt_services::format_convert::now_iso8601_utc8();
        let day: String = now
            .chars()
            .take(10)
            .filter(|c| c.is_ascii_digit())
            .collect();
        let day = if day.len() == 8 {
            day
        } else {
            "today".to_string()
        };
        let dir = app_folder.join("reports").join(day);
        std::fs::create_dir_all(&dir).ok()?;
        let compact: String = now.chars().filter(|c| c.is_ascii_alphanumeric()).collect();
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let prefix = if self.mode == SorterMode::Extension {
            "sorter"
        } else {
            "orientation"
        };
        let ext = if is_json { "json" } else { "md" };
        let path = dir.join(format!("{prefix}-{compact}-{nanos}.{ext}"));
        std::fs::write(&path, content.as_bytes()).ok()?;
        Some(path.to_string_lossy().into_owned())
    }

    fn resolve_report_path(&mut self, is_json: bool, cx: &mut Context<Self>) -> Option<String> {
        let run = self.last_run.clone()?;
        let cached = if is_json {
            self.last_json_report_path.clone()
        } else {
            self.last_markdown_report_path.clone()
        };
        if let Some(path) = cached.filter(|p| !p.trim().is_empty()) {
            return Some(path);
        }
        let content = if is_json {
            &run.json_report
        } else {
            &run.markdown_report
        };
        if content.is_empty() {
            return None;
        }
        let path = if looks_like_report_path(content) {
            content.trim().to_string()
        } else {
            self.write_report_side(is_json, content, cx)?
        };
        if is_json {
            self.last_json_report_path = Some(path.clone());
        } else {
            self.last_markdown_report_path = Some(path.clone());
        }
        Some(path)
    }

    pub fn open_report(&mut self, is_json: bool, cx: &mut Context<Self>) {
        let Some(path) = self.resolve_report_path(is_json, cx) else {
            return;
        };
        let _ = cx
            .global::<AppState>()
            .platform
            .shell
            .reveal_file(Path::new(&path));
    }

    pub fn copy_report_paths(&mut self, cx: &mut Context<Self>) {
        if self.last_run.is_none() {
            return;
        }
        let mut paths = Vec::new();
        if let Some(path) = self.resolve_report_path(false, cx) {
            paths.push(path);
        }
        if let Some(path) = self.resolve_report_path(true, cx) {
            paths.push(path);
        }
        if paths.is_empty() {
            return;
        }
        cx.write_to_clipboard(gpui_kit::ClipboardItem::new_string(paths.join("\n")));
        AppState::toast(
            ToastSpec::new("已复制整理报告路径", ToastSeverity::Success),
            cx,
        );
    }
}

fn looks_like_report_path(raw: &str) -> bool {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.contains('\n') || trimmed.contains('\r') {
        return false;
    }
    if trimmed.starts_with('#') || trimmed.starts_with('{') || trimmed.starts_with('[') {
        return false;
    }
    let path = Path::new(trimmed);
    path.is_absolute() || path.is_file()
}

impl Focusable for SorterPage {
    fn focus_handle(&self, _cx: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for SorterPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        if let Some(p) = param {
            match p {
                NavParam::Path(path) => self.set_root_path(path.to_string(), cx),
                NavParam::Paths(paths) => self.handle_dropped_paths(&paths, cx),
                NavParam::Section(_) => {}
            }
        } else {
            self.refresh_undo_state(cx);
        }
        cx.notify();
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {}

    fn blocks_shell_shortcuts(&self, _cx: &App) -> bool {
        self.is_busy()
    }
}
