use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{App, Context, FocusHandle, Focusable, Task, Window};
use mt_backend::CancelToken;
use mt_services::{
    CategorySlot, SorterGroupMode, SorterMode, SorterRunResult, SorterScanConfig, SorterScanResult,
};
use mt_ui::{ConfirmSpec, NoticeSeverity, confirm};
use std::path::{Path, PathBuf};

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
    pub undo_manifest_path: Option<String>,
    pub undo_available: bool,
    pub undo_hint: String,
    pub status_notice: Option<(NoticeSeverity, String, String)>,

    cancel_token: Option<CancelToken>,
    bg_task: Option<Task<()>>,
}

impl SorterPage {
    pub fn new(_window: &mut Window, cx: &mut Context<Self>) -> Self {
        Self {
            focus_handle: cx.focus_handle(),
            root_path: String::new(),
            mode: SorterMode::OrientationFast,
            group_mode: SorterGroupMode::AutoDate,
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
            undo_manifest_path: None,
            undo_available: false,
            undo_hint: String::new(),
            status_notice: None,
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
        let raw = doc.raw();
        let sorter_sec = raw.get("Sorter");
        let get_folder = |key: &str, default: &str| {
            sorter_sec
                .and_then(|s| s.get(key))
                .and_then(|v| v.as_str())
                .filter(|s| !s.trim().is_empty())
                .unwrap_or(default)
                .to_string()
        };

        SorterScanConfig {
            mode: self.mode,
            group_mode: self.group_mode,
            horizontal_folder: get_folder("HorizontalFolder", "横屏视频"),
            vertical_folder: get_folder("VerticalFolder", "竖屏视频"),
            ffprobe_path: resolve_tool("ffprobe"),
            ffmpeg_path: resolve_tool("ffmpeg"),
            onnx_model_path: raw
                .get("OnnxModelPath")
                .and_then(|v| v.as_str())
                .unwrap_or_default()
                .to_string(),
            onnx_runtime_path: raw
                .get("OnnxRuntimePath")
                .and_then(|v| v.as_str())
                .unwrap_or_default()
                .to_string(),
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
                        let is_clean = run.review_count == 0;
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
                        AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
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

    pub fn open_report(&self, is_json: bool, cx: &mut Context<Self>) {
        let Some(run) = &self.last_run else {
            return;
        };
        let path = if is_json {
            &run.json_report
        } else {
            &run.markdown_report
        };
        if !path.is_empty() {
            let _ = cx
                .global::<AppState>()
                .platform
                .shell
                .reveal_file(Path::new(path));
        }
    }

    pub fn copy_report_paths(&self, cx: &mut Context<Self>) {
        let Some(run) = &self.last_run else {
            return;
        };
        let text = format!("{}\n{}", run.markdown_report, run.json_report);
        cx.write_to_clipboard(gpui_kit::ClipboardItem::new_string(text));
        AppState::toast(
            ToastSpec::new("已复制整理报告路径", ToastSeverity::Success),
            cx,
        );
    }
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
