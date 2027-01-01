use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    App, AppContext as _, Context, Entity, FocusHandle, Focusable, Subscription, Task, Window,
};
use mt_backend::CancelToken;
use mt_platform::RemovableDriveInfo;
use mt_services::{
    DiskSpaceLevel, DiskSpaceStatus, IngestEvent, IngestFileRow, IngestService,
    IngestSessionSummary,
};
use mt_ui::{InputEvent, InputState, NoticeSeverity};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

/// FileProgress 采样与重绘合并的最小时间间隔（避免高速读卡时 200+ Hz 刷屏重绘）。
const SPEED_SAMPLE_INTERVAL: Duration = Duration::from_millis(60);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IngestRowFilter {
    All,
    Problems,
}

pub struct IngestPage {
    pub focus_handle: FocusHandle,

    pub drives: Vec<RemovableDriveInfo>,
    pub selected_source_root: String,
    pub selected_card_used_bytes: u64,

    pub base_dest_root: String,
    pub path_template: String,
    pub custom_destination: Option<String>,
    pub project_suffix: String,
    pub suffix_input: Entity<InputState>,
    pub resolved_destination: String,
    pub disk_space: Option<DiskSpaceStatus>,

    pub copy_and_sort: bool,
    pub copy_xml: bool,
    pub open_after_copy: bool,
    pub more_options_open: bool,
    pub details_open: bool,

    // 运行态与文件列表
    pub is_copying: bool,
    pub is_verifying: bool,
    pub phase_text: String,
    pub copy_progress: Option<f32>,
    pub verify_progress: Option<f32>,
    pub current_speed_mb_s: f64,
    pub peak_speed_mb_s: f64,
    /// M15：实时速率采样（MB/s，最多 60 点）与当前文件进度。
    pub speed_samples: Vec<f64>,
    pub current_file_index: Option<usize>,
    pub current_file_name: String,
    pub current_file_path: String,
    pub current_file_copied: u64,
    pub current_file_total: u64,
    pub current_file_progress: Option<f32>,
    /// 上次将 FileProgress 采样压入 speed_samples 的时间（≥60ms 节流）。
    pub last_speed_sample_at: Option<Instant>,
    pub verified_count: usize,
    pub verified_failed_count: usize,
    pub total_files: usize,
    pub total_bytes: u64,
    pub copied_bytes: u64,
    pub skipped_xml: usize,
    pub skipped_thumbs: usize,
    pub skipped_system: usize,

    pub rows: Vec<IngestFileRow>,
    pub row_filter: IngestRowFilter,
    pub last_summary: Option<IngestSessionSummary>,
    pub status_notice: Option<(NoticeSeverity, String, String)>,

    cancel_token: Option<CancelToken>,
    _subs: Vec<Subscription>,
    bg_task: Option<Task<()>>,
}

impl IngestPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let focus_handle = cx.focus_handle();
        let suffix_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("可选项目后缀，如 深圳外拍_A机"));
        let sub = cx.subscribe_in(&suffix_input, window, |this, state, ev, _, cx| {
            if matches!(ev, InputEvent::Change) {
                this.project_suffix = state.read(cx).value().to_string();
                this.recompute_destination(cx);
                cx.notify();
            }
        });

        Self {
            focus_handle,
            drives: Vec::new(),
            selected_source_root: String::new(),
            selected_card_used_bytes: 0,
            base_dest_root: String::new(),
            path_template: "{年份}{月份}\\{年份}{月份}{日期}".to_string(),
            custom_destination: None,
            project_suffix: String::new(),
            suffix_input,
            resolved_destination: String::new(),
            disk_space: None,
            copy_and_sort: false,
            copy_xml: false,
            open_after_copy: true,
            more_options_open: false,
            details_open: true,
            is_copying: false,
            is_verifying: false,
            phase_text: "待命".to_string(),
            copy_progress: None,
            verify_progress: None,
            current_speed_mb_s: 0.0,
            peak_speed_mb_s: 0.0,
            speed_samples: Vec::new(),
            current_file_index: None,
            current_file_name: String::new(),
            current_file_path: String::new(),
            current_file_copied: 0,
            current_file_total: 0,
            current_file_progress: None,
            last_speed_sample_at: None,
            verified_count: 0,
            verified_failed_count: 0,
            total_files: 0,
            total_bytes: 0,
            copied_bytes: 0,
            skipped_xml: 0,
            skipped_thumbs: 0,
            skipped_system: 0,
            rows: Vec::new(),
            row_filter: IngestRowFilter::All,
            last_summary: None,
            status_notice: None,
            cancel_token: None,
            _subs: vec![sub],
            bg_task: None,
        }
    }

    /// 统一清理活动传输状态（速率采样、当前文件与峰值），避免阶段切换后残留。
    pub fn clear_active_transfer_state(&mut self) {
        self.speed_samples.clear();
        self.current_file_index = None;
        self.current_file_name.clear();
        self.current_file_path.clear();
        self.current_file_copied = 0;
        self.current_file_total = 0;
        self.current_file_progress = None;
        self.current_speed_mb_s = 0.0;
        self.peak_speed_mb_s = 0.0;
        self.last_speed_sample_at = None;
    }

    fn shanghai_ymd() -> (i32, u32, u32) {
        let secs = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0)
            + 8 * 3600;
        let days = (secs / 86_400) as i64;
        // 格里高利历 civil_from_days
        let z = days + 719_468;
        let era = z.div_euclid(146_097);
        let doe = (z - era * 146_097) as u64;
        let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
        let y = (yoe as i64) + era * 400;
        let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        let mp = (5 * doy + 2) / 153;
        let d = doy - (153 * mp + 2) / 5 + 1;
        let m = if mp < 10 { mp + 3 } else { mp - 9 };
        let year = y + if m <= 2 { 1 } else { 0 };
        (year as i32, m as u32, d as u32)
    }

    fn file_name_of(relative_path: &str) -> String {
        Path::new(relative_path)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or(relative_path)
            .to_string()
    }

    pub fn format_bytes(bytes: u64) -> String {
        const GB: f64 = 1024.0 * 1024.0 * 1024.0;
        const MB: f64 = 1024.0 * 1024.0;
        const KB: f64 = 1024.0;
        let b = bytes as f64;
        if b >= GB {
            format!("{:.2} GB", b / GB)
        } else if b >= MB {
            format!("{:.1} MB", b / MB)
        } else if b >= KB {
            format!("{:.0} KB", b / KB)
        } else {
            format!("{bytes} B")
        }
    }

    pub fn load_workspace_defaults(&mut self, cx: &mut Context<Self>) {
        let (doc, default_root) = {
            let s = cx.global::<AppState>();
            (
                s.settings.snapshot(),
                s.platform
                    .paths
                    .ingest_default_destination_root()
                    .to_string_lossy()
                    .into_owned(),
            )
        };
        let saved_root = doc.ingest_root();
        self.base_dest_root = if saved_root.trim().is_empty() {
            default_root
        } else {
            saved_root
        };
        self.path_template = doc.ingest_template();
        self.recompute_destination(cx);
    }

    pub fn refresh_drives(&mut self, cx: &mut Context<Self>) {
        let drives = cx.global::<AppState>().ingest.list_drives();
        self.drives = drives;
        if self.selected_source_root.is_empty()
            && let Some(first) = self.drives.first()
        {
            self.selected_source_root = first.root.clone();
            self.selected_card_used_bytes = first.used_bytes();
        } else if let Some(found) = self
            .drives
            .iter()
            .find(|d| d.root.eq_ignore_ascii_case(&self.selected_source_root))
        {
            self.selected_card_used_bytes = found.used_bytes();
        }
        self.recompute_destination(cx);
        cx.notify();
    }

    pub fn select_drive(&mut self, root: String, used_bytes: u64, cx: &mut Context<Self>) {
        self.selected_source_root = root;
        self.selected_card_used_bytes = used_bytes;
        self.recompute_destination(cx);
        cx.notify();
    }

    pub fn pick_source_folder(&mut self, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        if let Some(dir) = dialogs.pick_folder("选择存储卡或源素材目录") {
            self.selected_source_root = dir.to_string_lossy().into_owned();
            self.selected_card_used_bytes = 0;
            self.recompute_destination(cx);
            cx.notify();
        }
    }

    pub fn pick_destination_folder(&mut self, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        if let Some(dir) = dialogs.pick_folder("选择收卡目标目录") {
            self.apply_destination(&[dir], cx);
        }
    }

    pub(super) fn apply_destination(&mut self, paths: &[PathBuf], cx: &mut Context<Self>) {
        if self.is_copying || self.is_verifying {
            return;
        }
        let [dir] = paths else {
            AppState::toast(
                ToastSpec::new("请拖入一个目的地文件夹", ToastSeverity::Warning),
                cx,
            );
            return;
        };
        if !dir.is_dir() {
            AppState::toast(
                ToastSpec::new("请选择目的地文件夹", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        let state = cx.global::<AppState>();
        let picked = dir.to_string_lossy();
        match state.ingest.remember_destination(&state.settings, &picked) {
            Ok((root, one_off)) => {
                self.base_dest_root = root;
                self.custom_destination = one_off;
            }
            Err(err) => {
                self.custom_destination = Some(picked.into_owned());
                AppState::toast(
                    ToastSpec::new(format!("记住收卡根目录失败：{err}"), ToastSeverity::Error),
                    cx,
                );
            }
        }
        self.recompute_destination(cx);
        cx.notify();
    }

    pub fn reset_destination(&mut self, cx: &mut Context<Self>) {
        self.custom_destination = None;
        self.recompute_destination(cx);
        cx.notify();
    }

    pub fn recompute_destination(&mut self, cx: &mut Context<Self>) {
        let ingest = cx.global::<AppState>().ingest.clone();
        let (y, m, d) = Self::shanghai_ymd();
        let clean_suffix = ingest.sanitize_suffix(&self.project_suffix);
        self.resolved_destination = ingest.resolve_destination(
            &self.base_dest_root,
            &self.path_template,
            self.custom_destination.as_deref(),
            &clean_suffix,
            y,
            m,
            d,
        );
        self.disk_space = if !self.resolved_destination.is_empty() {
            Some(ingest.disk_space_status(
                Path::new(&self.resolved_destination),
                self.selected_card_used_bytes,
            ))
        } else {
            None
        };
    }

    pub fn start_ingest(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_copying || self.is_verifying {
            return;
        }
        if self.selected_source_root.trim().is_empty() {
            AppState::toast(
                ToastSpec::new("请先插入存储卡或选择源目录", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        if self.resolved_destination.trim().is_empty() {
            AppState::toast(ToastSpec::new("目标目录为空", ToastSeverity::Warning), cx);
            return;
        }
        if self
            .disk_space
            .as_ref()
            .is_some_and(|s| s.level == DiskSpaceLevel::Insufficient)
        {
            self.status_notice = Some((
                NoticeSeverity::Error,
                "目标磁盘空间不足".into(),
                self.disk_space
                    .as_ref()
                    .map(|s| s.message.clone())
                    .unwrap_or_default(),
            ));
            cx.notify();
            return;
        }

        let (ingest, task_hub) = {
            let s = cx.global::<AppState>();
            (s.ingest.clone(), s.task_hub.clone())
        };
        let Ok(task_handle) = task_hub.begin(PageId::Ingest, "安全收卡拷贝", true) else {
            AppState::toast(
                ToastSpec::new(
                    "当前正在准备更新或退出，暂不能开始收卡",
                    ToastSeverity::Warning,
                ),
                cx,
            );
            return;
        };
        let cancel = task_handle.shutdown();
        self.cancel_token = Some(cancel.clone());
        self.is_copying = true;
        self.phase_text = "枚举中".to_string();
        self.copy_progress = None;
        self.verify_progress = None;
        self.verified_count = 0;
        self.verified_failed_count = 0;
        self.clear_active_transfer_state();
        self.copied_bytes = 0;
        self.rows.clear();
        self.last_summary = None;
        self.status_notice = None;
        cx.notify();

        let src = self.selected_source_root.clone();
        let dest = self.resolved_destination.clone();
        let copy_xml = self.copy_xml;
        let open_after = self.open_after_copy;
        let copy_and_sort = self.copy_and_sort;

        let (tx, rx) = smol::channel::unbounded::<IngestEvent>();
        let bg_task = cx.spawn_in(window, async move |this, cx| {
            let worker = cx.background_executor().spawn(async move {
                let res = ingest.run_copy_session(&src, &dest, copy_xml, cancel, &|ev| {
                    let _ = tx.try_send(ev);
                });
                drop(tx);
                (res, task_handle)
            });

            while let Ok(ev) = rx.recv().await {
                let _ = this.update(cx, |page, cx| {
                    if page.apply_ingest_event(ev) {
                        cx.notify();
                    }
                });
            }

            let (res, task_handle) = worker.await;
            drop(task_handle);

            let _ = this.update_in(cx, |page, window, cx| {
                page.is_copying = false;
                page.cancel_token = None;
                page.clear_active_transfer_state();
                match res {
                    Ok(summary) => {
                        page.phase_text = if summary.cancelled {
                            "已取消".to_string()
                        } else {
                            "拷贝完成".to_string()
                        };
                        if !summary.cancelled && summary.failed_count == 0 {
                            page.copy_progress = Some(1.0);
                        }
                        page.rows = summary.files.clone();
                        let out_dir = summary.destination_dir.clone();
                        let ok_msg = format!(
                            "成功 {} · 跳过 XML {} · 失败 {} · 峰值 {:.1} MB/s",
                            summary.copied_count,
                            summary.skipped_xml,
                            summary.failed_count,
                            summary.peak_mb_s
                        );
                        let sev = if summary.failed_count > 0 {
                            NoticeSeverity::Warning
                        } else if summary.cancelled {
                            NoticeSeverity::Info
                        } else {
                            NoticeSeverity::Success
                        };
                        page.status_notice = Some((sev, page.phase_text.clone(), ok_msg.clone()));
                        page.last_summary = Some(summary);
                        AppState::toast(
                            ToastSpec::new(
                                ok_msg,
                                if sev == NoticeSeverity::Success {
                                    ToastSeverity::Success
                                } else {
                                    ToastSeverity::Warning
                                },
                            ),
                            cx,
                        );
                        if sev == NoticeSeverity::Success {
                            if copy_and_sort {
                                AppState::navigate(
                                    PageId::Sorter,
                                    Some(NavParam::Path(out_dir.into())),
                                    window,
                                    cx,
                                );
                            } else if open_after {
                                let _ = cx
                                    .global::<AppState>()
                                    .platform
                                    .shell
                                    .open_folder(Path::new(&out_dir));
                            }
                        }
                    }
                    Err(err) => {
                        page.phase_text = "失败".to_string();
                        page.status_notice =
                            Some((NoticeSeverity::Error, "收卡失败".into(), err.clone()));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.bg_task = Some(bg_task);
    }

    /// 应用单条收卡事件；返回是否需要立即重绘。
    /// FileProgress 按 ≥60ms 节流采样到 speed_samples 并合并重绘，其余事件总是重绘。
    pub fn apply_ingest_event(&mut self, ev: IngestEvent) -> bool {
        match ev {
            IngestEvent::Phase(p) => {
                self.phase_text = p;
                true
            }
            IngestEvent::Scanned {
                total_files,
                total_bytes,
                skipped_xml,
                skipped_thumbnails,
                skipped_system,
            } => {
                self.total_files = total_files;
                self.total_bytes = total_bytes;
                self.skipped_xml = skipped_xml.max(0) as usize;
                self.skipped_thumbs = skipped_thumbnails.max(0) as usize;
                self.skipped_system = skipped_system.max(0) as usize;
                self.copy_progress = Some(0.0);
                true
            }
            IngestEvent::FileStarted {
                index,
                relative_path,
                size,
            } => {
                if self.rows.len() <= index {
                    self.rows.resize_with(index + 1, IngestFileRow::default);
                }
                let r = &mut self.rows[index];
                r.relative_path = relative_path.clone();
                r.source_size = size;
                r.state = "Copying".to_string();
                self.current_file_index = Some(index);
                self.current_file_name = Self::file_name_of(&relative_path);
                self.current_file_path = relative_path;
                self.current_file_copied = 0;
                self.current_file_total = size;
                self.current_file_progress = (size > 0).then_some(0.0);
                true
            }
            IngestEvent::FileProgress {
                index,
                copied_bytes,
                total_bytes,
                speed_mb_s,
            } => {
                let now = Instant::now();
                let sample_due = self.last_speed_sample_at.is_none_or(|last| {
                    now.saturating_duration_since(last) >= SPEED_SAMPLE_INTERVAL
                });
                if let Some(r) = self.rows.get_mut(index) {
                    r.copied_bytes = copied_bytes;
                }
                self.current_speed_mb_s = speed_mb_s;
                self.peak_speed_mb_s = self.peak_speed_mb_s.max(speed_mb_s);
                if sample_due {
                    self.last_speed_sample_at = Some(now);
                    if speed_mb_s.is_finite() && speed_mb_s >= 0.0 {
                        self.speed_samples.push(speed_mb_s);
                        if self.speed_samples.len() > 60 {
                            let overflow = self.speed_samples.len() - 60;
                            self.speed_samples.drain(0..overflow);
                        }
                    }
                }
                let done: u64 = self.rows.iter().map(|r| r.copied_bytes).sum();
                self.copied_bytes = done;
                if self.total_bytes > 0 {
                    self.copy_progress =
                        Some((done as f32 / self.total_bytes as f32).clamp(0.0, 1.0));
                }
                if let Some(row) = self.rows.get(index)
                    && self.current_file_index != Some(index)
                {
                    self.current_file_index = Some(index);
                    self.current_file_name = Self::file_name_of(&row.relative_path);
                    self.current_file_path = row.relative_path.clone();
                }
                let total = if total_bytes > 0 {
                    total_bytes
                } else {
                    self.rows.get(index).map(|r| r.source_size).unwrap_or(0)
                };
                self.current_file_copied = copied_bytes;
                self.current_file_total = total;
                self.current_file_progress =
                    (total > 0).then(|| (copied_bytes as f32 / total as f32).clamp(0.0, 1.0));
                sample_due
            }
            IngestEvent::FileDone {
                index,
                state,
                error,
                copied_bytes,
            } => {
                if let Some(r) = self.rows.get_mut(index) {
                    r.copied_bytes = copied_bytes;
                    r.state = state.clone();
                    r.error = error;
                }
                if self.current_file_index == Some(index)
                    && let Some(r) = self.rows.get(index)
                {
                    self.current_file_name = Self::file_name_of(&r.relative_path);
                    self.current_file_path = r.relative_path.clone();
                    self.current_file_copied = r.copied_bytes.max(copied_bytes);
                    self.current_file_total = r.source_size;
                    if r.source_size == 0 {
                        self.current_file_progress = None;
                    } else if state == "Copied" || state == "Verified" || state == "Skipped" {
                        self.current_file_progress = Some(1.0);
                    } else {
                        self.current_file_progress = Some(
                            (self.current_file_copied as f32 / r.source_size as f32)
                                .clamp(0.0, 1.0),
                        );
                    }
                }
                let done: u64 = self.rows.iter().map(|r| r.copied_bytes).sum();
                self.copied_bytes = done;
                if self.total_bytes > 0 {
                    self.copy_progress =
                        Some((done as f32 / self.total_bytes as f32).clamp(0.0, 1.0));
                }
                true
            }
            IngestEvent::VerifyDone {
                index,
                passed,
                source_hash,
                dest_hash,
                error,
            } => {
                if let Some(r) = self.rows.get_mut(index) {
                    r.source_sha256 = source_hash;
                    r.destination_sha256 = dest_hash;
                    r.state = if passed { "Verified" } else { "Failed" }.to_string();
                    r.error = error;
                }
                true
            }
        }
    }

    pub fn verify_current_rows(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_copying || self.is_verifying || self.rows.is_empty() {
            return;
        }
        let (ingest, task_hub) = {
            let s = cx.global::<AppState>();
            (s.ingest.clone(), s.task_hub.clone())
        };
        let Ok(task_handle) = task_hub.begin(PageId::Ingest, "SHA-256 收卡校验", true) else {
            return;
        };
        let cancel = task_handle.shutdown();
        self.cancel_token = Some(cancel.clone());
        self.is_verifying = true;
        self.verify_progress = Some(0.0);
        self.phase_text = "SHA-256 校验中".to_string();
        self.clear_active_transfer_state();
        cx.notify();

        let mut rows_bg = self.rows.clone();
        let total_rows = rows_bg.len().max(1);
        let (tx, rx) = smol::channel::unbounded::<IngestEvent>();
        let task = cx.spawn_in(window, async move |this, cx| {
            let worker = cx.background_executor().spawn(async move {
                let res = ingest.verify_session(&mut rows_bg, cancel, &|ev| {
                    let _ = tx.try_send(ev);
                });
                drop(tx);
                (res, rows_bg, task_handle)
            });

            let mut done = 0usize;
            while let Ok(ev) = rx.recv().await {
                if matches!(ev, IngestEvent::VerifyDone { .. }) {
                    done += 1;
                }
                let _ = this.update(cx, |page, cx| {
                    let _ = page.apply_ingest_event(ev);
                    page.verified_count = done;
                    page.verify_progress = Some((done as f32 / total_rows as f32).clamp(0.0, 1.0));
                    cx.notify();
                });
            }

            let (outcome, updated_rows, task_handle) = worker.await;
            drop(task_handle);
            let _ = this.update(cx, |page, cx| {
                page.is_verifying = false;
                page.cancel_token = None;
                page.rows = updated_rows;
                let (ok_n, fail_n) = match outcome {
                    Ok(counts) => counts,
                    Err(err) => {
                        page.phase_text = "校验未完成".into();
                        page.status_notice =
                            Some((NoticeSeverity::Error, page.phase_text.clone(), err));
                        cx.notify();
                        return;
                    }
                };
                page.verified_count = ok_n;
                page.verified_failed_count = fail_n;
                page.verify_progress = Some(1.0);
                page.phase_text = "校验完成".to_string();
                let msg = format!("SHA-256 校验完成：通过 {ok_n} 项，异常 {fail_n} 项");
                page.status_notice = Some((
                    if fail_n == 0 {
                        NoticeSeverity::Success
                    } else {
                        NoticeSeverity::Error
                    },
                    "校验结果".into(),
                    msg.clone(),
                ));
                AppState::toast(
                    ToastSpec::new(
                        msg,
                        if fail_n == 0 {
                            ToastSeverity::Success
                        } else {
                            ToastSeverity::Error
                        },
                    ),
                    cx,
                );
                cx.notify();
            });
        });
        self.bg_task = Some(task);
    }

    pub fn retry_row(&mut self, index: usize, window: &mut Window, cx: &mut Context<Self>) {
        let Some(row) = self.rows.get(index).cloned() else {
            return;
        };
        if self.is_copying || self.is_verifying {
            return;
        }
        let state = cx.global::<AppState>();
        let ingest = state.ingest.clone();
        let Ok(task_handle) = state.task_hub.begin(PageId::Ingest, "单项重拷", true) else {
            return;
        };
        let cancel = task_handle.shutdown();
        self.cancel_token = Some(cancel.clone());
        self.clear_active_transfer_state();
        self.phase_text = "单项重拷中".to_string();
        self.current_file_index = Some(index);
        self.current_file_name = Self::file_name_of(&row.relative_path);
        self.current_file_path = row.relative_path.clone();
        self.current_file_total = row.source_size;
        self.current_file_progress = None;
        self.is_copying = true;
        cx.notify();
        let task = cx.spawn_in(window, async move |this, cx| {
            let mut row_bg = row;
            let res = cx
                .background_executor()
                .spawn(async move {
                    let r = ingest.retry_single_file(&mut row_bg, cancel);
                    drop(task_handle);
                    (r, row_bg)
                })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.is_copying = false;
                page.cancel_token = None;
                page.clear_active_transfer_state();
                let (outcome, updated) = res;
                if let Some(slot) = page.rows.get_mut(index) {
                    *slot = updated;
                }
                page.refresh_summary_after_row_change();
                match outcome {
                    Ok(()) => {
                        AppState::toast(ToastSpec::new("单项重试成功", ToastSeverity::Success), cx)
                    }
                    Err(err) => AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx),
                }
                cx.notify();
            });
        });
        self.bg_task = Some(task);
    }

    /// 单行重试等改变行状态后，刷新汇总计数与完成横幅。
    pub fn refresh_summary_after_row_change(&mut self) {
        let copied = self
            .rows
            .iter()
            .filter(|r| matches!(r.state.as_str(), "Copied" | "Verified"))
            .count();
        let failed = self
            .rows
            .iter()
            .filter(|r| matches!(r.state.as_str(), "Failed" | "Conflict" | "Unsupported"))
            .count();
        self.verified_count = self.rows.iter().filter(|r| r.state == "Verified").count();
        self.verified_failed_count = self.rows.iter().filter(|r| r.state == "Corrupt").count();
        // 批次已取消时保留「已取消」标题，不把重试成功误报成整批完成。
        let cancelled = self.last_summary.as_ref().is_some_and(|s| s.cancelled);
        let (sev, title) = if failed > 0 {
            (NoticeSeverity::Warning, "拷贝完成")
        } else if cancelled {
            (NoticeSeverity::Info, "已取消")
        } else {
            (NoticeSeverity::Success, "拷贝完成")
        };
        if let Some(summary) = self.last_summary.as_mut() {
            summary.copied_count = copied;
            summary.failed_count = failed;
            summary.files = self.rows.clone();
            let msg = format!(
                "成功 {copied} · 跳过 XML {} · 失败 {failed} · 峰值 {:.1} MB/s",
                summary.skipped_xml, summary.peak_mb_s
            );
            self.status_notice = Some((sev, title.into(), msg));
        } else {
            self.status_notice =
                Some((sev, title.into(), format!("成功 {copied} · 失败 {failed}")));
        }
        self.phase_text = title.to_string();
    }

    pub fn load_latest_manifest(&mut self, cx: &mut Context<Self>) {
        match cx.global::<AppState>().ingest.load_latest_manifest() {
            Ok(Some(manifest)) => {
                if let Some(dest) = manifest
                    .explicit_destination
                    .clone()
                    .or_else(|| manifest.directories.first().cloned())
                {
                    self.resolved_destination = dest;
                }
                if !manifest.source_root.is_empty() {
                    self.selected_source_root = manifest.source_root.clone();
                }
                self.rows = IngestService::manifest_to_rows(&manifest);
                self.last_summary = None;
                self.total_bytes = self.rows.iter().map(|r| r.source_size).sum();
                self.copied_bytes = self.rows.iter().map(|r| r.copied_bytes).sum();
                self.skipped_xml = manifest.skipped_xml.max(0) as usize;
                self.skipped_thumbs = manifest.skipped_thumbnails.max(0) as usize;
                self.skipped_system = manifest.skipped_system.max(0) as usize;
                self.total_files = self.rows.len();
                self.verified_count = self.rows.iter().filter(|r| r.state == "Verified").count();
                self.status_notice = Some((
                    NoticeSeverity::Info,
                    "已载入最近收卡清单".into(),
                    format!(
                        "共 {} 项，已校验 {} 项。",
                        self.rows.len(),
                        self.verified_count
                    ),
                ));
                AppState::toast(
                    ToastSpec::new("已恢复最近一次收卡清单", ToastSeverity::Info),
                    cx,
                );
            }
            Ok(None) => {
                AppState::toast(
                    ToastSpec::new("未找到历史收卡清单", ToastSeverity::Info),
                    cx,
                );
            }
            Err(err) => {
                self.status_notice = Some((NoticeSeverity::Error, "读取清单失败".into(), err));
            }
        }
        cx.notify();
    }

    pub fn cancel_active(&mut self, cx: &mut Context<Self>) {
        if let Some(c) = &self.cancel_token {
            c.cancel();
        }
        cx.notify();
    }

    pub fn copy_destination_path(&self, cx: &mut Context<Self>) {
        if !self.resolved_destination.is_empty() {
            cx.write_to_clipboard(gpui_kit::ClipboardItem::new_string(
                self.resolved_destination.clone(),
            ));
            AppState::toast(
                ToastSpec::new("已复制目标目录路径", ToastSeverity::Success),
                cx,
            );
        }
    }

    pub fn open_destination_folder(&self, cx: &mut Context<Self>) {
        if !self.resolved_destination.is_empty() {
            let _ = cx
                .global::<AppState>()
                .platform
                .shell
                .open_folder(Path::new(&self.resolved_destination));
        }
    }

    pub fn go_sorter(&self, window: &mut Window, cx: &mut Context<Self>) {
        let param = (!self.resolved_destination.is_empty())
            .then(|| NavParam::Path(self.resolved_destination.clone().into()));
        AppState::navigate(PageId::Sorter, param, window, cx);
    }
}

impl Focusable for IngestPage {
    fn focus_handle(&self, _cx: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for IngestPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        if !self.is_copying && !self.is_verifying {
            self.load_workspace_defaults(cx);
        }
        self.refresh_drives(cx);
        match param {
            Some(NavParam::Path(p)) => {
                self.selected_source_root = p.to_string();
                self.recompute_destination(cx);
            }
            Some(NavParam::Paths(paths)) => self.apply_destination(&paths, cx),
            _ => {}
        }
        cx.notify();
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {}

    fn blocks_shell_shortcuts(&self, _cx: &App) -> bool {
        self.is_copying || self.is_verifying
    }
}
