use crate::app_state::AppState;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{AppContext as _, Context, Entity, SharedString, Subscription, Task, Window};
use mt_backend::CancelToken;
use mt_contract::batch::ItemOutcome;
use mt_contract::format::{
    FormatConvertHistoryEntry, FormatMediaCategory, FormatTargetSpec, StreamInfo,
};
use mt_platform::FileFilter;
use mt_services::{
    ClassifiedMedia, FormatPresetKind, QueueRunEvent, QueueRunItemInput, QueueRunSummary,
};
use mt_ui::{
    ConfirmSpec, IndexPath, SearchableVec, SelectEvent, SelectState, UniformListScrollHandle,
    confirm,
};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::rc::Rc;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FormatFilter {
    All,
    Audio,
    Video,
    Image,
    Encrypted,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FormatItemStatus {
    Pending,
    Converting,
    Done,
    Failed,
    Cancelled,
}

pub struct QueueItem {
    pub id: String,
    pub source_path: String,
    pub file_name: String,
    pub category: FormatMediaCategory,
    pub source_badge: String,
    pub file_bytes: u64,
    pub available_targets: Vec<FormatTargetSpec>,
    pub selected_target_id: String,
    pub target_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub _target_sub: Subscription,
    pub needs_transcode: bool,
    pub stream_info: Option<StreamInfo>,
    pub status: FormatItemStatus,
    pub progress: f64,
    pub stage_text: String,
    pub used_transcode: bool,
    pub output_path: String,
    pub error_message: String,
    pub cancel: CancelToken,
}

impl QueueItem {
    pub fn current_target(&self) -> Option<&FormatTargetSpec> {
        self.available_targets
            .iter()
            .find(|t| t.id == self.selected_target_id)
            .or_else(|| self.available_targets.first())
    }
}

struct ActiveRun {
    batch_cancel: CancelToken,
    _task: Task<()>,
}

pub struct FormatConvertPage {
    pub items: Vec<QueueItem>,
    pub history: Vec<FormatConvertHistoryEntry>,
    pub filter: FormatFilter,
    pub output_dir: String,
    pub open_after: bool,
    pub ffmpeg_path: String,
    pub ffprobe_path: String,
    pub ffmpeg_missing: bool,
    pub is_scanning: bool,
    pub is_converting: bool,
    pub is_cancelling: bool,
    pub status_banner: Option<(mt_ui::NoticeSeverity, String, String)>,
    pub scroll_handle: UniformListScrollHandle,
    active_run: Option<ActiveRun>,
    scan_task: Option<Task<()>>,
    probe_task: Option<Task<()>>,
    stream_probe_task: Option<Task<()>>,
    dialog_task: Option<Task<()>>,
}

impl FormatConvertPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let (output_dir, open_after) = {
            let doc = cx.global::<AppState>().settings.snapshot();
            (doc.format_output_dir(), doc.format_open_after())
        };

        let mut page = Self {
            items: Vec::new(),
            history: Vec::new(),
            filter: FormatFilter::All,
            output_dir,
            open_after,
            ffmpeg_path: String::new(),
            ffprobe_path: String::new(),
            ffmpeg_missing: false,
            is_scanning: false,
            is_converting: false,
            is_cancelling: false,
            status_banner: None,
            scroll_handle: UniformListScrollHandle::new(),
            active_run: None,
            scan_task: None,
            probe_task: None,
            stream_probe_task: None,
            dialog_task: None,
        };
        page.refresh_runtime_state(window, cx);
        page
    }

    pub fn refresh_runtime_state(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let tools = cx.global::<AppState>().tools.clone();
        let settings = cx.global::<AppState>().settings.clone();
        let fmt_svc = cx.global::<AppState>().format_convert.clone();
        let paths = cx.global::<AppState>().platform.paths.clone();

        let doc = settings.snapshot();
        self.output_dir = doc.format_output_dir();
        self.open_after = doc.format_open_after();

        let hist_candidates = paths.format_history_candidates();

        let task = cx.spawn_in(window, async move |this, cx| {
            let (ff_path, fp_path, history) = cx
                .background_executor()
                .spawn(async move {
                    let ff = tools.probe_one("ffmpeg", &doc.tool_path("ffmpeg"));
                    let fp = tools.probe_one("ffprobe", &doc.tool_path("ffprobe"));
                    let hist = fmt_svc.load_history(&hist_candidates);
                    (
                        ff.path.unwrap_or_default(),
                        fp.path.unwrap_or_default(),
                        hist,
                    )
                })
                .await;

            let _ = this.update_in(cx, |page, window, cx| {
                page.ffmpeg_path = ff_path;
                page.ffprobe_path = fp_path;
                page.ffmpeg_missing = page.ffmpeg_path.is_empty();
                page.history = history;
                page.schedule_stream_probing(window, cx);
                cx.notify();
            });
        });
        self.probe_task = Some(task);
    }

    pub fn category_counts(&self) -> (usize, usize, usize, usize, usize) {
        let mut audio = 0;
        let mut video = 0;
        let mut image = 0;
        let mut encrypted = 0;
        for item in &self.items {
            match item.category {
                FormatMediaCategory::Audio => audio += 1,
                FormatMediaCategory::Video => video += 1,
                FormatMediaCategory::Image => image += 1,
                FormatMediaCategory::EncryptedMusic => encrypted += 1,
            }
        }
        (self.items.len(), audio, video, image, encrypted)
    }

    pub fn filtered_indices(&self) -> Vec<usize> {
        self.items
            .iter()
            .enumerate()
            .filter(|(_, item)| match self.filter {
                FormatFilter::All => true,
                FormatFilter::Audio => item.category == FormatMediaCategory::Audio,
                FormatFilter::Video => item.category == FormatMediaCategory::Video,
                FormatFilter::Image => item.category == FormatMediaCategory::Image,
                FormatFilter::Encrypted => item.category == FormatMediaCategory::EncryptedMusic,
            })
            .map(|(i, _)| i)
            .collect()
    }

    pub fn failed_count(&self) -> usize {
        self.items
            .iter()
            .filter(|i| i.status == FormatItemStatus::Failed)
            .count()
    }

    pub fn actionable_count(&self) -> usize {
        self.items
            .iter()
            .filter(|i| {
                matches!(
                    i.status,
                    FormatItemStatus::Pending
                        | FormatItemStatus::Failed
                        | FormatItemStatus::Cancelled
                )
            })
            .count()
    }

    pub fn set_filter(&mut self, filter: FormatFilter, cx: &mut Context<Self>) {
        if self.filter != filter {
            self.filter = filter;
            cx.notify();
        }
    }

    pub fn pick_files(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let filters = vec![FileFilter::new("媒体与加密音乐文件", "*.*")];
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_files("选择要转换的文件", &filters, true) })
                .await;
            if !picked.is_empty() {
                let _ = this.update_in(cx, |page, window, cx| {
                    page.enqueue_paths(picked, window, cx);
                });
            }
        });
        self.dialog_task = Some(task);
    }

    pub fn pick_folder(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择要加入队列的文件夹") })
                .await;
            if let Some(dir) = picked {
                let _ = this.update_in(cx, |page, window, cx| {
                    page.enqueue_paths(vec![dir], window, cx);
                });
            }
        });
        self.dialog_task = Some(task);
    }

    pub fn enqueue_paths(
        &mut self,
        paths: Vec<PathBuf>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if paths.is_empty() {
            return;
        }
        let raw_paths: Vec<String> = paths
            .into_iter()
            .map(|p| p.to_string_lossy().into_owned())
            .collect();
        let svc = cx.global::<AppState>().format_convert.clone();
        let doc = cx.global::<AppState>().settings.snapshot();
        let prefs = doc.format_preferences();
        let pref_enc = doc.format_preferred_encrypted();

        self.is_scanning = true;
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            let expanded = cx
                .background_executor()
                .spawn(async move { svc.expand_and_classify(&raw_paths, &prefs, &pref_enc) })
                .await;

            let _ = this.update_in(cx, |page, window, cx| {
                page.is_scanning = false;
                match expanded {
                    Ok(classified) => page.append_classified(classified, window, cx),
                    Err(e) => {
                        let msg = format!("扫描文件失败：{e}");
                        page.status_banner =
                            Some((mt_ui::NoticeSeverity::Error, "导入失败".into(), msg.clone()));
                        AppState::toast(ToastSpec::new(msg, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.scan_task = Some(task);
    }

    fn append_classified(
        &mut self,
        classified: Vec<ClassifiedMedia>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let existing: HashSet<String> = self
            .items
            .iter()
            .map(|i| i.source_path.to_ascii_lowercase())
            .collect();
        let mut added = 0usize;

        for media in classified {
            if existing.contains(&media.source_path.to_ascii_lowercase()) {
                continue;
            }
            let item_id = uuid::Uuid::new_v4().simple().to_string();
            let labels: Vec<SharedString> = media
                .available_targets
                .iter()
                .map(|t| SharedString::from(t.display_label.clone()))
                .collect();
            let selected_ix = media
                .available_targets
                .iter()
                .position(|t| t.id == media.default_target_id)
                .unwrap_or(0);
            let select_state = cx.new(|cx| {
                SelectState::new(
                    SearchableVec::new(labels),
                    Some(IndexPath::new(selected_ix)),
                    window,
                    cx,
                )
            });

            let id_for_sub = item_id.clone();
            let sub = cx.subscribe_in(&select_state, window, move |page, state, ev, _, cx| {
                if let SelectEvent::Confirm(_) = ev
                    && let Some(idx) = state.read(cx).selected_index(cx)
                {
                    page.on_item_target_selected(&id_for_sub, idx.row, cx);
                }
            });

            self.items.push(QueueItem {
                id: item_id,
                source_path: media.source_path,
                file_name: media.file_name,
                category: media.category,
                source_badge: media.badge,
                file_bytes: media.file_bytes,
                available_targets: media.available_targets,
                selected_target_id: media.default_target_id,
                target_select: select_state,
                _target_sub: sub,
                needs_transcode: media.needs_transcode,
                stream_info: None,
                status: FormatItemStatus::Pending,
                progress: 0.0,
                stage_text: "等待转换".into(),
                used_transcode: false,
                output_path: String::new(),
                error_message: String::new(),
                cancel: CancelToken::new(),
            });
            added += 1;
        }

        if added == 0 {
            AppState::toast(
                ToastSpec::new("未发现可新增的支持格式文件", ToastSeverity::Info),
                cx,
            );
        } else {
            self.status_banner = None;
            self.schedule_stream_probing(window, cx);
            AppState::toast(
                ToastSpec::new(
                    format!("已加入 {added} 个文件到转换队列"),
                    ToastSeverity::Info,
                ),
                cx,
            );
        }
    }

    pub fn schedule_stream_probing(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.ffprobe_path.trim().is_empty() {
            return;
        }
        let pending: Vec<(String, String)> = self
            .items
            .iter()
            .filter(|item| {
                item.stream_info.is_none()
                    && matches!(
                        item.category,
                        FormatMediaCategory::Audio | FormatMediaCategory::Video
                    )
            })
            .map(|item| (item.id.clone(), item.source_path.clone()))
            .collect();
        if pending.is_empty() {
            return;
        }
        let svc = cx.global::<AppState>().format_convert.clone();
        let ffprobe = self.ffprobe_path.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            for (item_id, src) in pending {
                let svc_bg = svc.clone();
                let fp_bg = ffprobe.clone();
                let src_bg = src.clone();
                let probed = cx
                    .background_executor()
                    .spawn(async move { svc_bg.probe_stream(&src_bg, &fp_bg, CancelToken::new()) })
                    .await;
                let Some(info) = probed else {
                    continue;
                };
                if !info.probed {
                    continue;
                }
                let svc_ui = svc.clone();
                let keep = this.update(cx, |page, cx| {
                    if let Some(item) = page.items.iter_mut().find(|i| i.id == item_id) {
                        item.needs_transcode = svc_ui.needs_transcode(
                            item.category,
                            &item.source_path,
                            &item.selected_target_id,
                            Some(&info),
                        );
                        item.stream_info = Some(info);
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });
        self.stream_probe_task = Some(task);
    }

    fn on_item_target_selected(&mut self, item_id: &str, row: usize, cx: &mut Context<Self>) {
        let Some(item) = self.items.iter_mut().find(|i| i.id == item_id) else {
            return;
        };
        let Some(target) = item.available_targets.get(row).cloned() else {
            return;
        };
        item.selected_target_id = target.id.clone();
        if item.status != FormatItemStatus::Converting {
            item.status = FormatItemStatus::Pending;
            item.progress = 0.0;
            item.error_message.clear();
            item.stage_text = "等待转换".into();
        }
        let cat = item.category;
        let src = item.source_path.clone();
        let stream_info = item.stream_info.clone();
        let svc = cx.global::<AppState>().format_convert.clone();
        item.needs_transcode = svc.needs_transcode(cat, &src, &target.id, stream_info.as_ref());

        // 记住用户首选目标格式（后台静默持久化）
        let pref_key = match cat {
            FormatMediaCategory::Audio => "PreferredAudioTarget",
            FormatMediaCategory::Video => "PreferredVideoTarget",
            FormatMediaCategory::Image => "PreferredImageTarget",
            FormatMediaCategory::EncryptedMusic => "PreferredEncryptedTarget",
        };
        let settings = cx.global::<AppState>().settings.clone();
        let tid = target.id;
        cx.background_spawn(async move {
            let mut doc = settings.snapshot();
            doc.set_format_preferred_target(pref_key, &tid);
            let _ = settings.commit(doc);
        })
        .detach();
        cx.notify();
    }

    pub fn apply_preset(
        &mut self,
        preset: FormatPresetKind,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_converting || self.items.is_empty() {
            return;
        }
        let svc = cx.global::<AppState>().format_convert.clone();
        let mut changed = 0usize;
        for item in &mut self.items {
            if let Some(target_id) = svc.resolve_preset_target(
                preset,
                item.category,
                &item.source_path,
                &item.available_targets,
            ) && let Some(pos) = item
                .available_targets
                .iter()
                .position(|t| t.id == target_id)
            {
                item.selected_target_id = target_id.clone();
                item.needs_transcode = svc.needs_transcode(
                    item.category,
                    &item.source_path,
                    &target_id,
                    item.stream_info.as_ref(),
                );
                if item.status != FormatItemStatus::Converting {
                    item.status = FormatItemStatus::Pending;
                    item.progress = 0.0;
                    item.error_message.clear();
                    item.stage_text = "等待转换".into();
                }
                item.target_select.update(cx, |sel, cx| {
                    sel.set_selected_index(Some(IndexPath::new(pos)), window, cx);
                });
                changed += 1;
            }
        }
        let label = match preset {
            FormatPresetKind::AllLossless => "全部无损",
            FormatPresetKind::ExtractAudioMp3 => "视频提取 MP3",
            FormatPresetKind::ExtractAudioFlac => "视频提取 FLAC",
            FormatPresetKind::VideoToMp4 => "视频转 MP4",
            FormatPresetKind::ImageToPng => "图片转 PNG",
        };
        AppState::toast(
            ToastSpec::new(
                if changed > 0 {
                    format!("已对 {changed} 项应用预设：{label}")
                } else {
                    format!("队列中没有匹配「{label}」的文件")
                },
                ToastSeverity::Info,
            ),
            cx,
        );
        cx.notify();
    }

    pub fn choose_output_dir(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting {
            return;
        }
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder("选择格式转换输出目录") })
                .await;
            if let Some(dir) = picked {
                let dir_str = dir.to_string_lossy().into_owned();
                let _ = this.update(cx, |page, cx| {
                    page.set_output_dir(dir_str, cx);
                });
            }
        });
        self.dialog_task = Some(task);
    }

    pub fn set_output_dir(&mut self, dir: String, cx: &mut Context<Self>) {
        self.output_dir = dir.clone();
        let settings = cx.global::<AppState>().settings.clone();
        cx.background_spawn(async move {
            let mut doc = settings.snapshot();
            doc.set_format_output_dir(&dir);
            let _ = settings.commit(doc);
        })
        .detach();
        cx.notify();
    }

    pub fn set_open_after(&mut self, open: bool, cx: &mut Context<Self>) {
        self.open_after = open;
        let settings = cx.global::<AppState>().settings.clone();
        cx.background_spawn(async move {
            let mut doc = settings.snapshot();
            doc.set_format_open_after(open);
            let _ = settings.commit(doc);
        })
        .detach();
        cx.notify();
    }

    pub fn open_output_dir(&self, cx: &mut Context<Self>) {
        let target = if !self.output_dir.trim().is_empty() {
            PathBuf::from(self.output_dir.trim())
        } else if let Some(first) = self.items.first()
            && let Some(parent) = Path::new(&first.source_path).parent()
        {
            parent.to_path_buf()
        } else {
            return;
        };
        let shell = cx.global::<AppState>().platform.shell.clone();
        let _ = shell.open_folder(&target);
    }

    pub fn open_item_output(&self, output_path: &str, cx: &mut Context<Self>) {
        if output_path.is_empty() {
            return;
        }
        let shell = cx.global::<AppState>().platform.shell.clone();
        let _ = shell.reveal_file(Path::new(output_path));
    }

    pub fn remove_item(&mut self, item_id: &str, cx: &mut Context<Self>) {
        if self.is_converting {
            return;
        }
        self.items.retain(|i| i.id != item_id);
        cx.notify();
    }

    pub fn cancel_item(&mut self, item_id: &str, cx: &mut Context<Self>) {
        if let Some(item) = self.items.iter_mut().find(|i| i.id == item_id) {
            item.cancel.cancel();
            if item.status == FormatItemStatus::Pending {
                item.status = FormatItemStatus::Cancelled;
                item.stage_text = "已取消".into();
            } else if item.status == FormatItemStatus::Converting {
                item.stage_text = "正在取消…".into();
            }
            cx.notify();
        }
    }

    pub fn clear_queue(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting || self.items.is_empty() {
            return;
        }
        let entity = cx.entity().clone();
        let count = self.items.len();
        confirm(
            ConfirmSpec {
                title: "清空转换队列".into(),
                consequence: format!(
                    "将从队列移除全部 {count} 项待处理条目，不会删除磁盘上的原始文件。"
                )
                .into(),
                confirm: "清空队列".into(),
                cancel: "取消".into(),
                danger: true,
                on_confirm: Rc::new(move |_, cx| {
                    entity.update(cx, |page, cx| {
                        page.items.clear();
                        page.status_banner = None;
                        cx.notify();
                    });
                }),
            },
            window,
            cx,
        );
    }

    pub fn cancel_all(&mut self, cx: &mut Context<Self>) {
        if !self.is_converting {
            return;
        }
        self.is_cancelling = true;
        if let Some(run) = &self.active_run {
            run.batch_cancel.cancel();
        }
        for item in &mut self.items {
            item.cancel.cancel();
            if item.status == FormatItemStatus::Converting {
                item.stage_text = "正在取消…".into();
            }
        }
        cx.notify();
    }

    pub fn request_start(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_converting {
            self.cancel_all(cx);
            return;
        }
        if self.items.is_empty() {
            AppState::toast(
                ToastSpec::new("请先拖入或添加需要转换的文件", ToastSeverity::Warning),
                cx,
            );
            return;
        }

        let candidates: Vec<&QueueItem> = self.select_run_candidates();
        if candidates.is_empty() {
            AppState::toast(
                ToastSpec::new("队列中的所有文件都已完成转换", ToastSeverity::Info),
                cx,
            );
            return;
        }

        // 检查是否需要 FFmpeg（纯原样还原加密音乐不依赖 FFmpeg）
        let needs_ffmpeg = candidates.iter().any(|item| {
            !(item.category == FormatMediaCategory::EncryptedMusic
                && item.current_target().is_some_and(|t| t.is_original_restore))
        });
        if needs_ffmpeg && self.ffmpeg_path.is_empty() {
            self.ffmpeg_missing = true;
            self.status_banner = Some((
                mt_ui::NoticeSeverity::Warning,
                "未检测到 FFmpeg".into(),
                "音视频、图片及二次转码需要 FFmpeg，请前往设置页外部工具下载或指定路径。".into(),
            ));
            AppState::toast(
                ToastSpec::new("缺少 FFmpeg，请前往设置下载", ToastSeverity::Warning),
                cx,
            );
            cx.notify();
            return;
        }

        // 未指定输出目录且源文件分散在 >4 个目录时弹窗提醒（对齐 WinUI 行为）
        if self.output_dir.trim().is_empty() {
            let distinct_dirs: HashSet<String> = candidates
                .iter()
                .filter_map(|i| Path::new(&i.source_path).parent())
                .map(|p| p.to_string_lossy().to_ascii_lowercase())
                .collect();
            if distinct_dirs.len() > 4 {
                let dir_count = distinct_dirs.len();
                let entity = cx.entity().clone();
                confirm(
                    ConfirmSpec {
                        title: "文件分布在多个目录".into(),
                        consequence: format!(
                            "当前队列文件分布在 {dir_count} 个不同目录中，未设置统一输出目录时会分别输出到各自源目录，是否继续？"
                        )
                        .into(),
                        confirm: "仍按原目录输出".into(),
                        cancel: "先取消".into(),
                        danger: false,
                        on_confirm: Rc::new(move |_, cx| {
                            entity.update(cx, |page, cx| page.start_conversion(cx));
                        }),
                    },
                    window,
                    cx,
                );
                return;
            }
        }

        self.start_conversion(cx);
    }

    fn select_run_candidates(&self) -> Vec<&QueueItem> {
        let has_pending_or_cancelled = self.items.iter().any(|i| {
            matches!(
                i.status,
                FormatItemStatus::Pending | FormatItemStatus::Cancelled
            )
        });
        if has_pending_or_cancelled {
            self.items
                .iter()
                .filter(|i| {
                    matches!(
                        i.status,
                        FormatItemStatus::Pending
                            | FormatItemStatus::Failed
                            | FormatItemStatus::Cancelled
                    )
                })
                .collect()
        } else {
            self.items
                .iter()
                .filter(|i| i.status == FormatItemStatus::Failed)
                .collect()
        }
    }

    pub fn start_conversion(&mut self, cx: &mut Context<Self>) {
        let target_ids: HashSet<String> = self
            .select_run_candidates()
            .into_iter()
            .map(|i| i.id.clone())
            .collect();
        if target_ids.is_empty() {
            return;
        }

        let hub = cx.global::<AppState>().task_hub.clone();
        let total = target_ids.len();
        let task_handle = match hub.begin(
            PageId::FormatConvert,
            format!("格式转换（0/{total}）"),
            true,
        ) {
            Ok(h) => h,
            Err(err) => {
                AppState::toast(
                    ToastSpec::new(format!("无法启动转换：{err}"), ToastSeverity::Warning),
                    cx,
                );
                return;
            }
        };

        let shutdown_cancel = task_handle.shutdown();
        let batch_cancel = CancelToken::new();

        let mut run_inputs = Vec::with_capacity(total);
        for item in &mut self.items {
            if !target_ids.contains(&item.id) {
                continue;
            }
            let Some(target) = item.current_target().cloned() else {
                continue;
            };
            item.status = FormatItemStatus::Pending;
            item.progress = 0.0;
            item.error_message.clear();
            item.stage_text = "等待转换".into();
            item.cancel = CancelToken::new();
            run_inputs.push(QueueRunItemInput {
                item_id: item.id.clone(),
                source_path: item.source_path.clone(),
                file_name: item.file_name.clone(),
                category: item.category,
                source_badge: item.source_badge.clone(),
                target,
                stream_info: item.stream_info.clone(),
                cancel: item.cancel.clone(),
            });
        }

        self.is_converting = true;
        self.is_cancelling = false;
        self.status_banner = None;

        let fmt_svc = cx.global::<AppState>().format_convert.clone();
        let configured_dir = if self.output_dir.trim().is_empty() {
            None
        } else {
            Some(self.output_dir.trim().to_string())
        };
        let ffmpeg_path = self.ffmpeg_path.clone();
        let ffprobe_path = self.ffprobe_path.clone();
        let helper_exe = cx.global::<AppState>().find_encrypted_music_helper();
        let hist_candidates = cx
            .global::<AppState>()
            .platform
            .paths
            .format_history_candidates();
        let batch_cancel_bg = batch_cancel.clone();
        let item_cancels: Vec<CancelToken> = run_inputs.iter().map(|i| i.cancel.clone()).collect();

        // 若外壳退出取消，则同步取消批次与每条任务
        let shutdown_bridge_cancel = batch_cancel.clone();
        let shutdown_bridge_items = item_cancels;
        let shutdown_watch = shutdown_cancel.clone();

        let (tx, rx) = smol::channel::unbounded::<QueueRunEvent>();
        let bg_svc = fmt_svc.clone();
        let work = cx.background_spawn(async move {
            let watcher_done = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
            let wd_clone = watcher_done.clone();
            let _watcher = std::thread::spawn(move || {
                while !wd_clone.load(std::sync::atomic::Ordering::Relaxed) {
                    if shutdown_watch.is_cancelled() {
                        shutdown_bridge_cancel.cancel();
                        for c in &shutdown_bridge_items {
                            c.cancel();
                        }
                        break;
                    }
                    std::thread::sleep(std::time::Duration::from_millis(60));
                }
            });

            let summary = bg_svc.run_batch(
                run_inputs,
                configured_dir.as_deref(),
                &ffmpeg_path,
                &ffprobe_path,
                helper_exe.as_deref(),
                batch_cancel_bg,
                &move |ev| {
                    let _ = tx.try_send(ev);
                },
            );
            watcher_done.store(true, std::sync::atomic::Ordering::Relaxed);
            summary
        });

        let task = cx.spawn(async move |this, cx| {
            let mut completed = 0usize;
            let mut new_history = Vec::new();
            while let Ok(ev) = rx.recv().await {
                let mut batch_events = vec![ev];
                while let Ok(more) = rx.try_recv() {
                    batch_events.push(more);
                }
                let keep = this.update(cx, |page, cx| {
                    let mut progress_by_id: HashMap<String, (f64, String, bool)> = HashMap::new();
                    for ev in batch_events {
                        match ev {
                            QueueRunEvent::ItemStarted { item_id } => {
                                if let Some(it) = page.items.iter_mut().find(|i| i.id == item_id) {
                                    it.status = FormatItemStatus::Converting;
                                    it.stage_text = "转换中".into();
                                }
                            }
                            QueueRunEvent::ItemProgress {
                                item_id,
                                percent,
                                stage_text,
                                used_transcode,
                            } => {
                                progress_by_id
                                    .insert(item_id, (percent, stage_text, used_transcode));
                            }
                            QueueRunEvent::ItemFinished {
                                item_id,
                                outcome,
                                history_entry,
                            } => {
                                completed += 1;
                                if let Some(entry) = history_entry {
                                    new_history.push(*entry);
                                }
                                if let Some(it) = page.items.iter_mut().find(|i| i.id == item_id) {
                                    match outcome {
                                        ItemOutcome::Done(res) => {
                                            it.status = FormatItemStatus::Done;
                                            it.progress = 100.0;
                                            it.output_path = res.output_path;
                                            it.used_transcode = res.used_transcode;
                                            it.stage_text = if res.summary_text.is_empty() {
                                                "已完成".into()
                                            } else {
                                                res.summary_text
                                            };
                                        }
                                        ItemOutcome::Failed(msg) => {
                                            it.status = FormatItemStatus::Failed;
                                            it.error_message = msg.clone();
                                            it.stage_text = msg;
                                        }
                                        ItemOutcome::Cancelled => {
                                            it.status = FormatItemStatus::Cancelled;
                                            it.stage_text = "已取消".into();
                                        }
                                        ItemOutcome::TimedOut => {
                                            it.status = FormatItemStatus::Failed;
                                            it.error_message = "转换超时".into();
                                            it.stage_text = "转换超时".into();
                                        }
                                    }
                                }
                            }
                        }
                    }
                    for (item_id, (percent, stage_text, used_transcode)) in progress_by_id {
                        if let Some(it) = page.items.iter_mut().find(|i| i.id == item_id)
                            && it.status == FormatItemStatus::Converting
                        {
                            it.progress = percent;
                            if !stage_text.is_empty() {
                                it.stage_text = stage_text;
                            }
                            it.used_transcode = used_transcode;
                        }
                    }
                    let overall = if total == 0 {
                        100.0
                    } else {
                        (completed as f64 / total as f64) * 100.0
                    };
                    task_handle.report(Some(overall), format!("格式转换（{completed}/{total}）"));
                    cx.notify();
                });
                if keep.is_err() {
                    break;
                }
            }

            let summary = work.await;
            drop(task_handle);

            let _ = this.update(cx, |page, cx| {
                page.finish_batch(summary, new_history, hist_candidates, cx);
            });
        });

        self.active_run = Some(ActiveRun {
            batch_cancel,
            _task: task,
        });
        cx.notify();
    }

    fn finish_batch(
        &mut self,
        summary: QueueRunSummary,
        mut new_entries: Vec<FormatConvertHistoryEntry>,
        hist_candidates: Vec<String>,
        cx: &mut Context<Self>,
    ) {
        self.is_converting = false;
        self.is_cancelling = false;
        self.active_run = None;

        if !new_entries.is_empty() {
            new_entries.reverse();
            for e in new_entries {
                self.history.insert(0, e);
            }
            self.history.truncate(200);
            let svc = cx.global::<AppState>().format_convert.clone();
            let snapshot = self.history.clone();
            cx.background_spawn(async move {
                let _ = svc.save_history(&hist_candidates, &snapshot);
            })
            .detach();
        }

        let (severity, toast_sev, title, msg) = if summary.failed == 0 && summary.cancelled == 0 {
            (
                mt_ui::NoticeSeverity::Success,
                ToastSeverity::Success,
                "转换完成",
                format!("全部 {} 个文件已成功完成转换。", summary.succeeded),
            )
        } else if summary.succeeded > 0 {
            (
                mt_ui::NoticeSeverity::Warning,
                ToastSeverity::Warning,
                "部分文件未完成",
                format!(
                    "成功 {} 项，失败 {} 项，取消 {} 项；可直接点击「重试失败项」续跑。",
                    summary.succeeded, summary.failed, summary.cancelled
                ),
            )
        } else if summary.failed > 0 {
            (
                mt_ui::NoticeSeverity::Error,
                ToastSeverity::Error,
                "转换失败",
                format!(
                    "{} 项转换失败，请检查文件状态或输出目录权限。",
                    summary.failed
                ),
            )
        } else {
            (
                mt_ui::NoticeSeverity::Info,
                ToastSeverity::Info,
                "已取消转换",
                format!(
                    "已取消 {} 项任务，未完成的临时文件已清理。",
                    summary.cancelled
                ),
            )
        };

        self.status_banner = Some((severity, title.into(), msg.clone()));
        AppState::toast(ToastSpec::new(msg, toast_sev), cx);

        if self.open_after && summary.succeeded > 0 && !summary.output_paths.is_empty() {
            let shell = cx.global::<AppState>().platform.shell.clone();
            if let Some(first_out) = summary.output_paths.first() {
                let _ = shell.reveal_file(Path::new(first_out));
            }
        }
        cx.notify();
    }

    pub fn requeue_history_entry(
        &mut self,
        source_path: String,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_converting {
            return;
        }
        self.enqueue_paths(vec![PathBuf::from(source_path)], window, cx);
    }

    pub fn delete_history_entry(&mut self, entry_id: &str, cx: &mut Context<Self>) {
        self.history.retain(|h| h.id != entry_id);
        let svc = cx.global::<AppState>().format_convert.clone();
        let hist_candidates = cx
            .global::<AppState>()
            .platform
            .paths
            .format_history_candidates();
        let snapshot = self.history.clone();
        cx.background_spawn(async move {
            let _ = svc.save_history(&hist_candidates, &snapshot);
        })
        .detach();
        cx.notify();
    }

    pub fn clear_history(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.history.is_empty() {
            return;
        }
        let entity = cx.entity().clone();
        confirm(
            ConfirmSpec {
                title: "清空转换历史".into(),
                consequence: "仅清空本软件内的转换历史记录，不会删除磁盘上的已输出文件。".into(),
                confirm: "清空历史".into(),
                cancel: "取消".into(),
                danger: true,
                on_confirm: Rc::new(move |_, cx| {
                    entity.update(cx, |page, cx| {
                        page.history.clear();
                        let svc = cx.global::<AppState>().format_convert.clone();
                        let hist_candidates = cx
                            .global::<AppState>()
                            .platform
                            .paths
                            .format_history_candidates();
                        cx.background_spawn(async move {
                            let _ = svc.save_history(&hist_candidates, &[]);
                        })
                        .detach();
                        cx.notify();
                    });
                }),
            },
            window,
            cx,
        );
    }
}

impl StudioPage for FormatConvertPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        self.refresh_runtime_state(window, cx);
        if let Some(p) = param {
            match p {
                NavParam::Paths(paths) if !paths.is_empty() => {
                    self.enqueue_paths(paths, window, cx);
                }
                NavParam::Path(path) => {
                    self.enqueue_paths(vec![PathBuf::from(path.as_ref())], window, cx);
                }
                _ => {}
            }
        }
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {}
}
