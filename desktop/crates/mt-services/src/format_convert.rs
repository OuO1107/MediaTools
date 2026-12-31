use mt_backend::{Backend, BackendError, BackendExt as _, CallControl, CancelToken};
use mt_contract::batch::ItemOutcome;
use mt_contract::format::{
    FormatCatalogClassify, FormatCatalogClassifyRequest, FormatCatalogDefault,
    FormatCatalogDefaultRequest, FormatCatalogExpand, FormatCatalogExpandRequest,
    FormatCatalogTargets, FormatCatalogTargetsRequest, FormatCatalogTranscode,
    FormatCatalogTranscodeRequest, FormatConvert, FormatConvertHistoryEntry, FormatConvertProgress,
    FormatConvertRequest, FormatConvertResult, FormatConvertTarget, FormatHistoryLoad,
    FormatHistoryLoadRequest, FormatHistorySave, FormatHistorySaveRequest,
    FormatImageBatchProgress, FormatImageConvertItem, FormatImagesConvert,
    FormatImagesConvertRequest, FormatMediaCategory, FormatPathOutputDir,
    FormatPathOutputDirRequest, FormatPathResolve, FormatPathResolveRequest, FormatPreferences,
    FormatProbe, FormatProbeRequest, FormatTargetSpec, StreamInfo,
};
use serde::Deserialize;
use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::io::{BufRead, BufReader};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Arc;

const SINGLE_ENCRYPTED_EXTS: &[&str] = &[
    ".ncm",
    ".kwm",
    ".tm0",
    ".tm2",
    ".tm3",
    ".tm6",
    ".kgm",
    ".kgma",
    ".vpr",
    ".kgg",
    ".kge",
    ".qmc0",
    ".qmc2",
    ".qmc3",
    ".qmc4",
    ".qmc6",
    ".qmc8",
    ".qmcflac",
    ".qmcogg",
    ".qmcra",
    ".tkm",
    ".bkcmp3",
    ".bkcm4a",
    ".bkcflac",
    ".bkcwav",
    ".bkcape",
    ".bkcogg",
    ".bkcwma",
    ".666c6163",
    ".6d7033",
    ".6f6767",
    ".6d3461",
    ".776176",
    ".mmp4",
    ".mflac",
    ".mflac0",
    ".mflac1",
    ".mflac2",
    ".mflaca",
    ".mflach",
    ".mflacl",
    ".mflacm",
    ".mgg",
    ".mgg0",
    ".mgg1",
    ".mgg2",
    ".mgga",
    ".mggh",
    ".mggl",
    ".mggm",
];

const KGM_EXTS: &[&str] = &[".kgm", ".kgma", ".vpr", ".kgg", ".kge"];
const DOUBLE_AUDIO_SUFFIXES: &[&str] = &[".flac", ".mp3", ".ogg", ".wav", ".m4a"];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FormatPresetKind {
    AllLossless,
    ExtractAudioMp3,
    ExtractAudioFlac,
    VideoToMp4,
    ImageToPng,
}

pub fn is_encrypted_music_path(path: &str) -> bool {
    let ext = encrypted_container_extension(path);
    SINGLE_ENCRYPTED_EXTS
        .iter()
        .any(|&e| e.eq_ignore_ascii_case(&ext))
}

pub fn encrypted_container_extension(path: &str) -> String {
    let file_name = Path::new(path)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(path);
    if file_name.trim().is_empty() {
        return String::new();
    }
    let ext = Path::new(file_name)
        .extension()
        .and_then(|s| s.to_str())
        .map(|s| format!(".{}", s.to_ascii_lowercase()))
        .unwrap_or_default();
    if SINGLE_ENCRYPTED_EXTS
        .iter()
        .any(|&e| e.eq_ignore_ascii_case(&ext))
    {
        return ext;
    }
    let lower = file_name.to_ascii_lowercase();
    for trailing in DOUBLE_AUDIO_SUFFIXES {
        if let Some(prefix) = lower.strip_suffix(trailing)
            && let Some(inner_ext) = Path::new(prefix).extension().and_then(|s| s.to_str())
        {
            let dotted = format!(".{inner_ext}");
            if KGM_EXTS.iter().any(|&e| e.eq_ignore_ascii_case(&dotted)) {
                return dotted;
            }
        }
    }
    ext
}

pub fn clean_encrypted_stem(path: &str) -> String {
    let file_name = Path::new(path)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("output");
    let lower = file_name.to_ascii_lowercase();
    let single_ext = Path::new(file_name)
        .extension()
        .and_then(|s| s.to_str())
        .map(|s| format!(".{}", s.to_ascii_lowercase()))
        .unwrap_or_default();
    if !SINGLE_ENCRYPTED_EXTS
        .iter()
        .any(|&e| e.eq_ignore_ascii_case(&single_ext))
    {
        for trailing in DOUBLE_AUDIO_SUFFIXES {
            if lower.ends_with(trailing) {
                let without_trailing = &file_name[..file_name.len() - trailing.len()];
                if let Some(inner_ext) = Path::new(without_trailing)
                    .extension()
                    .and_then(|s| s.to_str())
                {
                    let dotted = format!(".{}", inner_ext.to_ascii_lowercase());
                    if KGM_EXTS.iter().any(|&e| e.eq_ignore_ascii_case(&dotted)) {
                        let stem = &without_trailing[..without_trailing.len() - dotted.len()];
                        if !stem.trim().is_empty() {
                            return stem.to_string();
                        }
                    }
                }
            }
        }
    }
    Path::new(file_name)
        .file_stem()
        .and_then(|s| s.to_str())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or("output")
        .to_string()
}

pub fn encrypted_music_targets() -> Vec<FormatTargetSpec> {
    vec![
        FormatTargetSpec {
            id: "restore".to_string(),
            extension: String::new(),
            short_name: "原样还原".to_string(),
            display_label: "原样还原 · 无损".to_string(),
            is_lossless: true,
            is_audio_extraction: false,
            is_original_restore: true,
        },
        FormatTargetSpec {
            id: "flac".to_string(),
            extension: ".flac".to_string(),
            short_name: "FLAC".to_string(),
            display_label: "FLAC · 无损".to_string(),
            is_lossless: true,
            is_audio_extraction: false,
            is_original_restore: false,
        },
        FormatTargetSpec {
            id: "wav".to_string(),
            extension: ".wav".to_string(),
            short_name: "WAV".to_string(),
            display_label: "WAV · 无损".to_string(),
            is_lossless: true,
            is_audio_extraction: false,
            is_original_restore: false,
        },
        FormatTargetSpec {
            id: "mp3".to_string(),
            extension: ".mp3".to_string(),
            short_name: "MP3".to_string(),
            display_label: "MP3 · 有损".to_string(),
            is_lossless: false,
            is_audio_extraction: false,
            is_original_restore: false,
        },
        FormatTargetSpec {
            id: "aac".to_string(),
            extension: ".aac".to_string(),
            short_name: "AAC".to_string(),
            display_label: "AAC · 有损".to_string(),
            is_lossless: false,
            is_audio_extraction: false,
            is_original_restore: false,
        },
        FormatTargetSpec {
            id: "ogg".to_string(),
            extension: ".ogg".to_string(),
            short_name: "OGG".to_string(),
            display_label: "OGG · 有损".to_string(),
            is_lossless: false,
            is_audio_extraction: false,
            is_original_restore: false,
        },
    ]
}

#[derive(Debug, Clone)]
pub struct ClassifiedMedia {
    pub source_path: String,
    pub file_name: String,
    pub category: FormatMediaCategory,
    pub badge: String,
    pub file_bytes: u64,
    pub available_targets: Vec<FormatTargetSpec>,
    pub default_target_id: String,
    pub needs_transcode: bool,
}

#[derive(Debug, Clone)]
pub struct QueueRunItemInput {
    pub item_id: String,
    pub source_path: String,
    pub file_name: String,
    pub category: FormatMediaCategory,
    pub source_badge: String,
    pub target: FormatTargetSpec,
    pub stream_info: Option<StreamInfo>,
    pub cancel: CancelToken,
}

#[derive(Debug, Clone)]
pub enum QueueRunEvent {
    ItemStarted {
        item_id: String,
    },
    ItemProgress {
        item_id: String,
        percent: f64,
        stage_text: String,
        used_transcode: bool,
    },
    ItemFinished {
        item_id: String,
        outcome: ItemOutcome<FormatConvertResult>,
        history_entry: Option<Box<FormatConvertHistoryEntry>>,
    },
}

#[derive(Debug, Clone, Default)]
pub struct QueueRunSummary {
    pub succeeded: usize,
    pub failed: usize,
    pub cancelled: usize,
    pub output_paths: Vec<String>,
}

pub struct FormatConvertService {
    backend: Arc<dyn Backend>,
}

impl FormatConvertService {
    pub fn new(backend: Arc<dyn Backend>) -> Self {
        Self { backend }
    }

    pub fn targets_for_category(&self, category: FormatMediaCategory) -> Vec<FormatTargetSpec> {
        if category == FormatMediaCategory::EncryptedMusic {
            return encrypted_music_targets();
        }
        self.backend
            .call::<FormatCatalogTargets>(
                &FormatCatalogTargetsRequest {
                    category: category.as_backend_str().to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| r.targets)
            .unwrap_or_else(|_| fallback_targets(category))
    }

    pub fn expand_and_classify(
        &self,
        paths: &[String],
        prefs: &FormatPreferences,
        preferred_encrypted: &str,
    ) -> Result<Vec<ClassifiedMedia>, BackendError> {
        let expanded = self
            .backend
            .call::<FormatCatalogExpand>(
                &FormatCatalogExpandRequest {
                    paths: paths.to_vec(),
                },
                &CallControl::new(),
            )
            .map(|r| r.files)
            .unwrap_or_else(|_| expand_local_fallback(paths));

        let mut seen = HashSet::new();
        let mut target_cache: HashMap<FormatMediaCategory, Vec<FormatTargetSpec>> = HashMap::new();
        let mut out = Vec::new();

        for file in expanded {
            let key = file.to_ascii_lowercase();
            if !seen.insert(key) {
                continue;
            }
            let Some((category, badge)) = self.classify_one(&file) else {
                continue;
            };
            let available = target_cache
                .entry(category)
                .or_insert_with(|| self.targets_for_category(category))
                .clone();
            if available.is_empty() {
                continue;
            }

            let default_target_id = self.select_default_target(
                category,
                &file,
                Some(prefs),
                preferred_encrypted,
                &available,
            );
            let needs_transcode = self.needs_transcode(category, &file, &default_target_id, None);
            let file_name = Path::new(&file)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(&file)
                .to_string();
            let file_bytes = std::fs::metadata(&file).map(|m| m.len()).unwrap_or(0);

            out.push(ClassifiedMedia {
                source_path: file,
                file_name,
                category,
                badge,
                file_bytes,
                available_targets: available,
                default_target_id,
                needs_transcode,
            });
        }
        Ok(out)
    }

    pub fn classify_one(&self, path: &str) -> Option<(FormatMediaCategory, String)> {
        if is_encrypted_music_path(path) {
            let ext = encrypted_container_extension(path);
            let badge = ext.trim_start_matches('.').to_ascii_uppercase();
            return Some((FormatMediaCategory::EncryptedMusic, badge));
        }
        let resp = self
            .backend
            .call::<FormatCatalogClassify>(
                &FormatCatalogClassifyRequest {
                    path: path.to_string(),
                },
                &CallControl::new(),
            )
            .ok()?;
        let cat = resp
            .category
            .as_deref()
            .and_then(FormatMediaCategory::from_backend_str)?;
        Some((cat, resp.badge))
    }

    pub fn select_default_target(
        &self,
        category: FormatMediaCategory,
        source_path: &str,
        prefs: Option<&FormatPreferences>,
        preferred_encrypted: &str,
        available: &[FormatTargetSpec],
    ) -> String {
        if category == FormatMediaCategory::EncryptedMusic {
            let pref = preferred_encrypted.trim().to_ascii_lowercase();
            if available.iter().any(|t| t.id == pref) {
                return pref;
            }
            return available
                .first()
                .map(|t| t.id.clone())
                .unwrap_or_else(|| "restore".to_string());
        }

        if let Ok(resp) = self.backend.call::<FormatCatalogDefault>(
            &FormatCatalogDefaultRequest {
                category: category.as_backend_str().to_string(),
                source_path: source_path.to_string(),
                preferences: prefs.cloned(),
            },
            &CallControl::new(),
        ) && available.iter().any(|t| t.id == resp.target_id)
        {
            return resp.target_id;
        }
        available.first().map(|t| t.id.clone()).unwrap_or_default()
    }

    pub fn needs_transcode(
        &self,
        category: FormatMediaCategory,
        source_path: &str,
        target_id: &str,
        stream_info: Option<&StreamInfo>,
    ) -> bool {
        if category != FormatMediaCategory::Video {
            return false;
        }
        self.backend
            .call::<FormatCatalogTranscode>(
                &FormatCatalogTranscodeRequest {
                    category: "video".to_string(),
                    source_path: source_path.to_string(),
                    target_id: target_id.to_string(),
                    stream_info: stream_info.cloned(),
                },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or(false)
    }

    pub fn resolve_preset_target(
        &self,
        preset: FormatPresetKind,
        category: FormatMediaCategory,
        source_path: &str,
        available: &[FormatTargetSpec],
    ) -> Option<String> {
        let wanted = match preset {
            FormatPresetKind::AllLossless => {
                if category == FormatMediaCategory::EncryptedMusic {
                    "restore".to_string()
                } else {
                    self.select_default_target(category, source_path, None, "restore", available)
                }
            }
            FormatPresetKind::ExtractAudioMp3 => {
                if category != FormatMediaCategory::Video {
                    return None;
                }
                "extract:mp3".to_string()
            }
            FormatPresetKind::ExtractAudioFlac => {
                if category != FormatMediaCategory::Video {
                    return None;
                }
                "extract:flac".to_string()
            }
            FormatPresetKind::VideoToMp4 => {
                if category != FormatMediaCategory::Video {
                    return None;
                }
                "mp4".to_string()
            }
            FormatPresetKind::ImageToPng => {
                if category != FormatMediaCategory::Image {
                    return None;
                }
                "png".to_string()
            }
        };
        available
            .iter()
            .find(|t| t.id == wanted)
            .map(|t| t.id.clone())
    }

    pub fn probe_stream(
        &self,
        source_path: &str,
        ffprobe_path: &str,
        cancel: CancelToken,
    ) -> Option<StreamInfo> {
        if ffprobe_path.trim().is_empty() {
            return None;
        }
        self.backend
            .call::<FormatProbe>(
                &FormatProbeRequest {
                    source_path: source_path.to_string(),
                    ffprobe_path: ffprobe_path.to_string(),
                },
                &CallControl::with_cancel(cancel),
            )
            .ok()
            .filter(|info| info.probed)
    }

    pub fn resolve_output_dir(
        &self,
        source_path: &str,
        configured_output_dir: Option<&str>,
    ) -> String {
        self.backend
            .call::<FormatPathOutputDir>(
                &FormatPathOutputDirRequest {
                    source_path: source_path.to_string(),
                    configured_output_directory: configured_output_dir
                        .filter(|s| !s.trim().is_empty())
                        .map(ToString::to_string),
                },
                &CallControl::new(),
            )
            .map(|r| r.path)
            .unwrap_or_else(|_| {
                configured_output_dir
                    .filter(|s| !s.trim().is_empty())
                    .map(ToString::to_string)
                    .unwrap_or_else(|| {
                        Path::new(source_path)
                            .parent()
                            .map(|p| p.to_string_lossy().into_owned())
                            .unwrap_or_else(|| ".".to_string())
                    })
            })
    }

    pub fn resolve_unique_output_path(
        &self,
        source_path: &str,
        configured_output_dir: Option<&str>,
        target_extension: &str,
        reserved: &mut Vec<String>,
        stem_override: Option<&str>,
    ) -> Result<String, BackendError> {
        let resp = self.backend.call::<FormatPathResolve>(
            &FormatPathResolveRequest {
                source_path: source_path.to_string(),
                configured_output_directory: configured_output_dir
                    .filter(|s| !s.trim().is_empty())
                    .map(ToString::to_string),
                target_extension: target_extension.to_string(),
                reserved: Some(reserved.clone()),
                stem_override: stem_override.map(ToString::to_string),
            },
            &CallControl::new(),
        )?;
        reserved.push(resp.path.clone());
        Ok(resp.path)
    }

    pub fn load_history(&self, candidates: &[String]) -> Vec<FormatConvertHistoryEntry> {
        let Ok(resp) = self.backend.call::<FormatHistoryLoad>(
            &FormatHistoryLoadRequest {
                candidates: candidates.to_vec(),
            },
            &CallControl::new(),
        ) else {
            return Vec::new();
        };
        resp.entries
            .into_iter()
            .filter_map(|v| serde_json::from_value::<FormatConvertHistoryEntry>(v).ok())
            .collect()
    }

    pub fn save_history(
        &self,
        candidates: &[String],
        entries: &[FormatConvertHistoryEntry],
    ) -> Result<Option<String>, BackendError> {
        let trimmed: Vec<&FormatConvertHistoryEntry> = entries.iter().take(200).collect();
        let entries_json = serde_json::to_string(&trimmed).unwrap_or_else(|_| "[]".to_string());
        let resp = self.backend.call::<FormatHistorySave>(
            &FormatHistorySaveRequest {
                paths: candidates.to_vec(),
                entries_json,
            },
            &CallControl::new(),
        )?;
        Ok(resp.succeeded_path)
    }

    /// 执行整批格式转换（图片打包一次 `format.images.convert`，音视频逐条 `format.convert`，加密音乐走 D2 .NET 辅助进程）。
    #[allow(clippy::too_many_arguments)]
    pub fn run_batch(
        &self,
        items: Vec<QueueRunItemInput>,
        configured_output_dir: Option<&str>,
        ffmpeg_path: &str,
        ffprobe_path: &str,
        encrypted_helper_exe: Option<&Path>,
        batch_cancel: CancelToken,
        on_event: &(dyn Fn(QueueRunEvent) + Send + Sync),
    ) -> QueueRunSummary {
        let mut summary = QueueRunSummary::default();
        let mut reserved_paths = Vec::new();
        let mut images_done = false;

        for (idx, item) in items.iter().enumerate() {
            if batch_cancel.is_cancelled() || item.cancel.is_cancelled() {
                summary.cancelled += 1;
                on_event(QueueRunEvent::ItemFinished {
                    item_id: item.item_id.clone(),
                    outcome: ItemOutcome::Cancelled,
                    history_entry: None,
                });
                continue;
            }

            if item.category == FormatMediaCategory::Image {
                if images_done {
                    continue;
                }
                images_done = true;
                let image_items: Vec<&QueueRunItemInput> = items[idx..]
                    .iter()
                    .filter(|it| it.category == FormatMediaCategory::Image)
                    .collect();
                self.run_image_group(
                    &image_items,
                    configured_output_dir,
                    ffmpeg_path,
                    &mut reserved_paths,
                    &batch_cancel,
                    &mut summary,
                    on_event,
                );
                continue;
            }

            on_event(QueueRunEvent::ItemStarted {
                item_id: item.item_id.clone(),
            });

            let outcome = if item.category == FormatMediaCategory::EncryptedMusic {
                self.run_encrypted_item(
                    item,
                    configured_output_dir,
                    ffmpeg_path,
                    ffprobe_path,
                    encrypted_helper_exe,
                    &mut reserved_paths,
                    &batch_cancel,
                    on_event,
                )
            } else {
                self.run_av_item(
                    item,
                    configured_output_dir,
                    ffmpeg_path,
                    &mut reserved_paths,
                    &batch_cancel,
                    on_event,
                )
            };

            record_item_outcome(item, outcome, &mut summary, on_event);
        }

        summary
    }

    #[allow(clippy::too_many_arguments)]
    fn run_av_item(
        &self,
        item: &QueueRunItemInput,
        configured_output_dir: Option<&str>,
        ffmpeg_path: &str,
        reserved: &mut Vec<String>,
        batch_cancel: &CancelToken,
        on_event: &(dyn Fn(QueueRunEvent) + Send + Sync),
    ) -> ItemOutcome<FormatConvertResult> {
        if ffmpeg_path.trim().is_empty() {
            return ItemOutcome::Failed("未找到 FFmpeg，请先前往「设置 → 外部工具」下载。".into());
        }
        let final_path = match self.resolve_unique_output_path(
            &item.source_path,
            configured_output_dir,
            &item.target.extension,
            reserved,
            None,
        ) {
            Ok(p) => p,
            Err(e) => return ItemOutcome::Failed(e.to_string()),
        };

        let combined_cancel = combine_cancel(batch_cancel, &item.cancel);
        let item_id = item.item_id.clone();
        let cb = move |v: Value| {
            if let Ok(p) = serde_json::from_value::<FormatConvertProgress>(v) {
                on_event(QueueRunEvent::ItemProgress {
                    item_id: item_id.clone(),
                    percent: p.percent.clamp(0.0, 100.0),
                    stage_text: p.stage_text,
                    used_transcode: p.used_transcode,
                });
            }
        };

        let req = FormatConvertRequest {
            source_path: item.source_path.clone(),
            category: item.category.as_backend_str().to_string(),
            target: FormatConvertTarget::from(&item.target),
            final_path,
            ffmpeg_path: ffmpeg_path.to_string(),
            stream_info: item.stream_info.clone(),
        };
        match self
            .backend
            .call::<FormatConvert>(&req, &CallControl::with_progress(combined_cancel, &cb))
        {
            Ok(resp) => resp.into_outcome(),
            Err(BackendError::Cancelled { .. }) => ItemOutcome::Cancelled,
            Err(BackendError::TimedOut { .. }) => ItemOutcome::TimedOut,
            Err(e) => ItemOutcome::Failed(e.to_string()),
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn run_image_group(
        &self,
        image_items: &[&QueueRunItemInput],
        configured_output_dir: Option<&str>,
        ffmpeg_path: &str,
        reserved: &mut Vec<String>,
        batch_cancel: &CancelToken,
        summary: &mut QueueRunSummary,
        on_event: &(dyn Fn(QueueRunEvent) + Send + Sync),
    ) {
        let mut req_items = Vec::new();
        let mut idx_to_item: HashMap<i64, &QueueRunItemInput> = HashMap::new();

        for (i, item) in image_items.iter().enumerate() {
            if batch_cancel.is_cancelled() || item.cancel.is_cancelled() {
                summary.cancelled += 1;
                on_event(QueueRunEvent::ItemFinished {
                    item_id: item.item_id.clone(),
                    outcome: ItemOutcome::Cancelled,
                    history_entry: None,
                });
                continue;
            }
            on_event(QueueRunEvent::ItemStarted {
                item_id: item.item_id.clone(),
            });
            let final_path = match self.resolve_unique_output_path(
                &item.source_path,
                configured_output_dir,
                &item.target.extension,
                reserved,
                None,
            ) {
                Ok(p) => p,
                Err(e) => {
                    record_item_outcome(
                        item,
                        ItemOutcome::Failed(e.to_string()),
                        summary,
                        on_event,
                    );
                    continue;
                }
            };
            let idx = i as i64;
            idx_to_item.insert(idx, item);
            req_items.push(FormatImageConvertItem {
                index: idx,
                source_path: item.source_path.clone(),
                target_id: item.target.id.clone(),
                target_extension: item.target.extension.clone(),
                short_name: item.target.short_name.clone(),
                is_lossless: item.target.is_lossless,
                final_path,
                ffmpeg_path: ffmpeg_path.to_string(),
            });
        }

        if req_items.is_empty() {
            return;
        }

        let id_map: HashMap<i64, String> = idx_to_item
            .iter()
            .map(|(&k, v)| (k, v.item_id.clone()))
            .collect();
        let cb = move |v: Value| {
            if let Ok(p) = serde_json::from_value::<FormatImageBatchProgress>(v)
                && let Some(item_id) = id_map.get(&p.index)
            {
                on_event(QueueRunEvent::ItemProgress {
                    item_id: item_id.clone(),
                    percent: p.percent.clamp(0.0, 100.0),
                    stage_text: p.stage_text,
                    used_transcode: p.used_transcode,
                });
            }
        };

        match self.backend.call::<FormatImagesConvert>(
            &FormatImagesConvertRequest { items: req_items },
            &CallControl::with_progress(batch_cancel.clone(), &cb),
        ) {
            Ok(resp) => {
                let mut seen = HashSet::new();
                for r in resp.results {
                    seen.insert(r.index);
                    if let Some(&item) = idx_to_item.get(&r.index) {
                        record_item_outcome(item, r.into_outcome(), summary, on_event);
                    }
                }
                for (idx, item) in idx_to_item {
                    if !seen.contains(&idx) {
                        record_item_outcome(
                            item,
                            ItemOutcome::Failed("未返回该图片转换结果".to_string()),
                            summary,
                            on_event,
                        );
                    }
                }
            }
            Err(BackendError::Cancelled { .. }) => {
                for (_, item) in idx_to_item {
                    record_item_outcome(item, ItemOutcome::Cancelled, summary, on_event);
                }
            }
            Err(BackendError::TimedOut { .. }) => {
                for (_, item) in idx_to_item {
                    record_item_outcome(item, ItemOutcome::TimedOut, summary, on_event);
                }
            }
            Err(e) => {
                let msg = e.to_string();
                for (_, item) in idx_to_item {
                    record_item_outcome(item, ItemOutcome::Failed(msg.clone()), summary, on_event);
                }
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn run_encrypted_item(
        &self,
        item: &QueueRunItemInput,
        configured_output_dir: Option<&str>,
        ffmpeg_path: &str,
        ffprobe_path: &str,
        helper_exe: Option<&Path>,
        reserved: &mut Vec<String>,
        batch_cancel: &CancelToken,
        on_event: &(dyn Fn(QueueRunEvent) + Send + Sync),
    ) -> ItemOutcome<FormatConvertResult> {
        let Some(helper) = helper_exe.filter(|p| p.is_file()) else {
            return ItemOutcome::Failed(
                "未找到加密音乐辅助进程（MediaTools.EncryptedMusicHelper.exe）。".into(),
            );
        };

        let out_dir = self.resolve_output_dir(&item.source_path, configured_output_dir);
        let _ = std::fs::create_dir_all(&out_dir);
        let tmp_dec = PathBuf::from(&out_dir).join(format!(".mtdec_{}.tmp", uuid::Uuid::new_v4()));
        let needs_secondary = !item.target.is_original_restore;

        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct HelperMsg {
            #[serde(rename = "type")]
            kind: String,
            #[serde(default)]
            percent: f64,
            #[serde(default)]
            success: bool,
            #[serde(default)]
            detected_extension: String,
            #[serde(default)]
            scheme_label: String,
            #[serde(default)]
            error_message: String,
        }

        let mut cmd = Command::new(helper);
        cmd.args(["decrypt", "--input", &item.source_path, "--output"])
            .arg(&tmp_dec)
            .stdout(Stdio::piped())
            .stderr(Stdio::null());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
        }

        let mut child = match cmd.spawn() {
            Ok(c) => c,
            Err(e) => return ItemOutcome::Failed(format!("启动加密音乐辅助进程失败：{e}")),
        };

        let mut final_msg: Option<HelperMsg> = None;
        if let Some(stdout) = child.stdout.take() {
            for line in BufReader::new(stdout).lines().map_while(Result::ok) {
                if batch_cancel.is_cancelled() || item.cancel.is_cancelled() {
                    let _ = child.kill();
                    let _ = std::fs::remove_file(&tmp_dec);
                    return ItemOutcome::Cancelled;
                }
                if let Ok(msg) = serde_json::from_str::<HelperMsg>(&line) {
                    if msg.kind == "progress" {
                        let pct = if needs_secondary {
                            msg.percent * 0.5
                        } else {
                            msg.percent
                        };
                        on_event(QueueRunEvent::ItemProgress {
                            item_id: item.item_id.clone(),
                            percent: pct.clamp(0.0, 100.0),
                            stage_text: "正在还原加密音乐".to_string(),
                            used_transcode: false,
                        });
                    } else if msg.kind == "result" {
                        final_msg = Some(msg);
                    }
                }
            }
        }
        let _ = child.wait();

        let Some(res) = final_msg else {
            let _ = std::fs::remove_file(&tmp_dec);
            return ItemOutcome::Failed("加密音乐辅助进程未返回有效结果。".into());
        };
        if !res.success {
            let _ = std::fs::remove_file(&tmp_dec);
            return ItemOutcome::Failed(if res.error_message.is_empty() {
                "加密音乐还原失败。".into()
            } else {
                res.error_message
            });
        }

        let detected_ext = if res.detected_extension.starts_with('.') {
            res.detected_extension.to_ascii_lowercase()
        } else if !res.detected_extension.is_empty() {
            format!(".{}", res.detected_extension.to_ascii_lowercase())
        } else {
            ".flac".to_string()
        };
        let clean_stem = clean_encrypted_stem(&item.source_path);

        // 原样还原或目标扩展名与还原格式一致：直接原子发布，不依赖 FFmpeg
        if item.target.is_original_restore
            || item.target.extension.eq_ignore_ascii_case(&detected_ext)
        {
            let final_path = match self.resolve_unique_output_path(
                &item.source_path,
                configured_output_dir,
                &detected_ext,
                reserved,
                Some(&clean_stem),
            ) {
                Ok(p) => p,
                Err(e) => {
                    let _ = std::fs::remove_file(&tmp_dec);
                    return ItemOutcome::Failed(e.to_string());
                }
            };
            if let Err(e) = std::fs::rename(&tmp_dec, &final_path) {
                let _ = std::fs::remove_file(&tmp_dec);
                return ItemOutcome::Failed(format!("落盘还原文件失败：{e}"));
            }
            let upper = detected_ext.trim_start_matches('.').to_ascii_uppercase();
            return ItemOutcome::Done(FormatConvertResult {
                success: true,
                cancelled: false,
                output_path: final_path,
                output_extension: detected_ext,
                used_transcode: false,
                summary_text: format!(
                    "无损还原 · {}（{}）",
                    upper,
                    if res.scheme_label.is_empty() {
                        "已解密"
                    } else {
                        &res.scheme_label
                    }
                ),
                error_message: String::new(),
                published: true,
            });
        }

        // 二次转换到指定音频格式
        if ffmpeg_path.trim().is_empty() {
            let _ = std::fs::remove_file(&tmp_dec);
            return ItemOutcome::Failed("转为指定音频格式需要 FFmpeg，请先前往设置下载。".into());
        }
        let staged_audio = PathBuf::from(&out_dir).join(format!(
            ".mtdec_{}{}",
            uuid::Uuid::new_v4(),
            detected_ext
        ));
        if let Err(e) = std::fs::rename(&tmp_dec, &staged_audio) {
            let _ = std::fs::remove_file(&tmp_dec);
            return ItemOutcome::Failed(format!("重命名解密暂存文件失败：{e}"));
        }
        let staged_str = staged_audio.to_string_lossy().into_owned();
        let stream_info = self.probe_stream(&staged_str, ffprobe_path, item.cancel.clone());
        let final_path = match self.resolve_unique_output_path(
            &item.source_path,
            configured_output_dir,
            &item.target.extension,
            reserved,
            Some(&clean_stem),
        ) {
            Ok(p) => p,
            Err(e) => {
                let _ = std::fs::remove_file(&staged_audio);
                return ItemOutcome::Failed(e.to_string());
            }
        };

        let combined_cancel = combine_cancel(batch_cancel, &item.cancel);
        let item_id = item.item_id.clone();
        let target_short = item.target.short_name.clone();
        let cb = move |v: Value| {
            if let Ok(p) = serde_json::from_value::<FormatConvertProgress>(v) {
                on_event(QueueRunEvent::ItemProgress {
                    item_id: item_id.clone(),
                    percent: (50.0 + p.percent * 0.5).clamp(0.0, 100.0),
                    stage_text: format!("正在转为 {target_short}"),
                    used_transcode: p.used_transcode,
                });
            }
        };

        let req = FormatConvertRequest {
            source_path: staged_str,
            category: "audio".to_string(),
            target: FormatConvertTarget::from(&item.target),
            final_path,
            ffmpeg_path: ffmpeg_path.to_string(),
            stream_info,
        };
        let out = match self
            .backend
            .call::<FormatConvert>(&req, &CallControl::with_progress(combined_cancel, &cb))
        {
            Ok(resp) => resp.into_outcome(),
            Err(BackendError::Cancelled { .. }) => ItemOutcome::Cancelled,
            Err(BackendError::TimedOut { .. }) => ItemOutcome::TimedOut,
            Err(e) => ItemOutcome::Failed(e.to_string()),
        };
        let _ = std::fs::remove_file(&staged_audio);
        out
    }
}

fn combine_cancel(a: &CancelToken, b: &CancelToken) -> CancelToken {
    if a.is_cancelled() {
        a.clone()
    } else {
        b.clone()
    }
}

fn record_item_outcome(
    item: &QueueRunItemInput,
    outcome: ItemOutcome<FormatConvertResult>,
    summary: &mut QueueRunSummary,
    on_event: &(dyn Fn(QueueRunEvent) + Send + Sync),
) {
    let history_entry = match &outcome {
        ItemOutcome::Done(res) => {
            summary.succeeded += 1;
            if !res.output_path.is_empty() {
                summary.output_paths.push(res.output_path.clone());
            }
            let out_bytes = std::fs::metadata(&res.output_path)
                .map(|m| m.len() as i64)
                .unwrap_or(0);
            Some(FormatConvertHistoryEntry {
                id: uuid::Uuid::new_v4().simple().to_string(),
                created_at: now_iso8601_utc8(),
                source_path: item.source_path.clone(),
                output_path: res.output_path.clone(),
                file_name: item.file_name.clone(),
                category: item.category,
                source_format_badge: item.source_badge.clone(),
                target_id: item.target.id.clone(),
                target_label: item.target.short_name.clone(),
                succeeded: true,
                used_transcode: res.used_transcode,
                summary: if res.summary_text.is_empty() {
                    "已完成".to_string()
                } else {
                    res.summary_text.clone()
                },
                output_bytes: out_bytes,
            })
        }
        ItemOutcome::Failed(msg) => {
            summary.failed += 1;
            Some(FormatConvertHistoryEntry {
                id: uuid::Uuid::new_v4().simple().to_string(),
                created_at: now_iso8601_utc8(),
                source_path: item.source_path.clone(),
                output_path: String::new(),
                file_name: item.file_name.clone(),
                category: item.category,
                source_format_badge: item.source_badge.clone(),
                target_id: item.target.id.clone(),
                target_label: item.target.short_name.clone(),
                succeeded: false,
                used_transcode: false,
                summary: msg.clone(),
                output_bytes: 0,
            })
        }
        ItemOutcome::Cancelled => {
            summary.cancelled += 1;
            None
        }
        ItemOutcome::TimedOut => {
            summary.failed += 1;
            Some(FormatConvertHistoryEntry {
                id: uuid::Uuid::new_v4().simple().to_string(),
                created_at: now_iso8601_utc8(),
                source_path: item.source_path.clone(),
                output_path: String::new(),
                file_name: item.file_name.clone(),
                category: item.category,
                source_format_badge: item.source_badge.clone(),
                target_id: item.target.id.clone(),
                target_label: item.target.short_name.clone(),
                succeeded: false,
                used_transcode: false,
                summary: "转换超时".to_string(),
                output_bytes: 0,
            })
        }
    };

    on_event(QueueRunEvent::ItemFinished {
        item_id: item.item_id.clone(),
        outcome,
        history_entry: history_entry.map(Box::new),
    });
}

pub fn now_iso8601_utc8() -> String {
    use std::time::{SystemTime, UNIX_EPOCH};
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
        + 8 * 3600;
    let days = secs.div_euclid(86_400);
    let rem = secs.rem_euclid(86_400);
    let (y, m, d) = civil_from_days(days);
    let hh = rem / 3600;
    let mm = (rem % 3600) / 60;
    let ss = rem % 60;
    format!("{y:04}-{m:02}-{d:02}T{hh:02}:{mm:02}:{ss:02}+08:00")
}

fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
    let y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = if m <= 2 { y + 1 } else { y };
    (y, m as u32, d as u32)
}

fn expand_local_fallback(paths: &[String]) -> Vec<String> {
    let mut out = Vec::new();
    for raw in paths {
        let p = Path::new(raw);
        if p.is_file() {
            out.push(raw.clone());
        } else if p.is_dir() {
            collect_dir_files(p, &mut out);
        }
    }
    out
}

fn collect_dir_files(dir: &Path, out: &mut Vec<String>) {
    let Ok(rd) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in rd.flatten() {
        let path = entry.path();
        if path.is_file() {
            out.push(path.to_string_lossy().into_owned());
        } else if path.is_dir() {
            collect_dir_files(&path, out);
        }
    }
}

fn fallback_targets(cat: FormatMediaCategory) -> Vec<FormatTargetSpec> {
    match cat {
        FormatMediaCategory::Audio => vec![
            FormatTargetSpec {
                id: "flac".into(),
                extension: ".flac".into(),
                short_name: "FLAC".into(),
                display_label: "FLAC · 无损".into(),
                is_lossless: true,
                is_audio_extraction: false,
                is_original_restore: false,
            },
            FormatTargetSpec {
                id: "wav".into(),
                extension: ".wav".into(),
                short_name: "WAV".into(),
                display_label: "WAV · 无损".into(),
                is_lossless: true,
                is_audio_extraction: false,
                is_original_restore: false,
            },
            FormatTargetSpec {
                id: "mp3".into(),
                extension: ".mp3".into(),
                short_name: "MP3".into(),
                display_label: "MP3 · 有损".into(),
                is_lossless: false,
                is_audio_extraction: false,
                is_original_restore: false,
            },
        ],
        FormatMediaCategory::Video => vec![
            FormatTargetSpec {
                id: "mp4".into(),
                extension: ".mp4".into(),
                short_name: "MP4".into(),
                display_label: "MP4 · 封装优先".into(),
                is_lossless: true,
                is_audio_extraction: false,
                is_original_restore: false,
            },
            FormatTargetSpec {
                id: "mkv".into(),
                extension: ".mkv".into(),
                short_name: "MKV".into(),
                display_label: "MKV · 封装优先".into(),
                is_lossless: true,
                is_audio_extraction: false,
                is_original_restore: false,
            },
            FormatTargetSpec {
                id: "extract:mp3".into(),
                extension: ".mp3".into(),
                short_name: "提取 MP3".into(),
                display_label: "提取音频 · MP3".into(),
                is_lossless: false,
                is_audio_extraction: true,
                is_original_restore: false,
            },
            FormatTargetSpec {
                id: "extract:flac".into(),
                extension: ".flac".into(),
                short_name: "提取 FLAC".into(),
                display_label: "提取音频 · FLAC 无损".into(),
                is_lossless: true,
                is_audio_extraction: true,
                is_original_restore: false,
            },
        ],
        FormatMediaCategory::Image => vec![
            FormatTargetSpec {
                id: "png".into(),
                extension: ".png".into(),
                short_name: "PNG".into(),
                display_label: "PNG · 无损".into(),
                is_lossless: true,
                is_audio_extraction: false,
                is_original_restore: false,
            },
            FormatTargetSpec {
                id: "jpg".into(),
                extension: ".jpg".into(),
                short_name: "JPG".into(),
                display_label: "JPG · 有损".into(),
                is_lossless: false,
                is_audio_extraction: false,
                is_original_restore: false,
            },
        ],
        FormatMediaCategory::EncryptedMusic => encrypted_music_targets(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encrypted_music_recognizes_single_and_double_extensions() {
        assert!(is_encrypted_music_path("D:\\music\\song.ncm"));
        assert!(is_encrypted_music_path("D:\\music\\track.kgm.flac"));
        assert!(is_encrypted_music_path("D:\\music\\demo.mflac0"));
        assert!(!is_encrypted_music_path("D:\\music\\normal.flac"));
        assert_eq!(encrypted_container_extension("track.kgm.flac"), ".kgm");
        assert_eq!(clean_encrypted_stem("track.kgm.flac"), "track");
        assert_eq!(clean_encrypted_stem("song.ncm"), "song");
    }
}
