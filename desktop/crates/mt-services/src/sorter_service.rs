use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::batch::ItemOutcome;
use mt_contract::sorter::{
    OrientContainerProbe, OrientDecideFirst, OrientDecideFirstRequest, OrientPathRequest,
    SortPlanExtensionDescribe, SortPlanExtensionDescribeRequest, SortPlanReportExtension,
    SortStateContext, SortStateExtensionUndo, SortStatePathCtxRequest, SortStateRootCtxRequest,
    SortStateUndoBegin, SortStateUndoCan, SortStateUndoFindLatestManifest, SortUndoResult,
    SorterEnumerate, SorterEnumerateRequest, SorterFramesBatch, SorterFramesBatchItem,
    SorterFramesBatchRequest, SorterOnnxBatch, SorterOnnxBatchItem, SorterOnnxBatchRequest,
    SorterOnnxClose, SorterOnnxCloseRequest, SorterOnnxOpen, SorterOnnxOpenRequest,
    SorterProbeBatch, SorterProbeBatchRequest, SorterProbeItem,
};
use mt_platform::PlatformBundle;
use serde_json::json;
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::sync::Arc;

pub const SORTER_IMAGE_EXTENSIONS: &[&str] = &[
    ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".dng",
    ".arw", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".raf", ".srw", ".pef",
];

pub const SORTER_VIDEO_EXTENSIONS: &[&str] = &[
    ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".webm", ".wmv", ".mpg", ".mpeg", ".mts", ".m2ts",
    ".3gp", ".flv", ".ts", ".vob", ".rm", ".rmvb",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SorterMode {
    Extension = 0,
    OrientationFast = 1,
    OrientationAccurate = 2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SorterGroupMode {
    AutoDate = 0,
    SingleGroup = 1,
    ByDate = 2,
}

/// T9 五槽分类定义（0=横版/视频, 1=竖版, 2=方版, 3=图片/RAW, 4=需处理）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum CategorySlot {
    Horizontal = 0,
    Vertical = 1,
    Square = 2,
    Image = 3,
    Review = 4,
}

impl CategorySlot {
    pub fn from_index(idx: usize) -> Self {
        match idx {
            0 => Self::Horizontal,
            1 => Self::Vertical,
            2 => Self::Square,
            3 => Self::Image,
            _ => Self::Review,
        }
    }

    pub fn label(self, orientation_mode: bool) -> &'static str {
        match self {
            Self::Horizontal => {
                if orientation_mode {
                    "横版素材"
                } else {
                    "视频"
                }
            }
            Self::Vertical => "竖版素材",
            Self::Square => "方版素材",
            Self::Image => "图片/RAW",
            Self::Review => "需处理",
        }
    }
}

#[derive(Debug, Clone)]
pub struct SorterFileItem {
    pub source_path: String,
    pub file_name: String,
    pub group_name: String,
    pub target_path: String,
    pub is_video: bool,
    pub size_bytes: u64,
    pub width: i32,
    pub height: i32,
    pub slot: CategorySlot,
    pub probe_source: String,
    pub reason: String,
    pub organized: bool,
}

#[derive(Debug, Clone, Default)]
pub struct SorterSlotCounts {
    pub horizontal: usize,
    pub vertical: usize,
    pub square: usize,
    pub image: usize,
    pub review: usize,
}

impl SorterSlotCounts {
    pub fn total(&self) -> usize {
        self.horizontal + self.vertical + self.square + self.image + self.review
    }

    pub fn for_slot(&self, slot: CategorySlot) -> usize {
        match slot {
            CategorySlot::Horizontal => self.horizontal,
            CategorySlot::Vertical => self.vertical,
            CategorySlot::Square => self.square,
            CategorySlot::Image => self.image,
            CategorySlot::Review => self.review,
        }
    }

    pub fn add(&mut self, slot: CategorySlot) {
        match slot {
            CategorySlot::Horizontal => self.horizontal += 1,
            CategorySlot::Vertical => self.vertical += 1,
            CategorySlot::Square => self.square += 1,
            CategorySlot::Image => self.image += 1,
            CategorySlot::Review => self.review += 1,
        }
    }
}

#[derive(Debug, Clone)]
pub struct SorterScanResult {
    pub root: String,
    pub items: Vec<SorterFileItem>,
    pub counts: SorterSlotCounts,
    pub groups: BTreeMap<String, usize>,
    pub message: String,
}

#[derive(Debug, Clone)]
pub struct SorterRunResult {
    pub organized_count: usize,
    pub skipped_count: usize,
    pub review_count: usize,
    pub cancelled: bool,
    pub manifest_path: Option<String>,
    pub markdown_report: String,
    pub json_report: String,
    pub message: String,
}

#[derive(Debug, Clone)]
pub struct SorterScanConfig {
    pub mode: SorterMode,
    pub group_mode: SorterGroupMode,
    pub horizontal_folder: String,
    pub vertical_folder: String,
    pub ffmpeg_path: String,
    pub ffprobe_path: String,
    pub onnx_model_path: String,
    pub onnx_runtime_path: String,
    pub enable_direct_ml: bool,
    pub delete_originals_after_verify: bool,
}

pub struct SorterService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
}

impl SorterService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        Self { backend, platform }
    }

    fn state_ctx(&self) -> SortStateContext {
        SortStateContext {
            isolated: self.platform.paths.is_isolated(),
            test_root: self
                .platform
                .paths
                .test_root
                .as_ref()
                .map(|p| p.to_string_lossy().into_owned()),
            app_data: Some(
                self.platform
                    .paths
                    .app_folder
                    .to_string_lossy()
                    .into_owned(),
            ),
            local_app_data: Some(
                self.platform
                    .paths
                    .config_dir()
                    .to_string_lossy()
                    .into_owned(),
            ),
        }
    }

    pub fn scan(
        &self,
        root: &str,
        selected_files: Option<&[String]>,
        cfg: &SorterScanConfig,
        cancel: CancelToken,
    ) -> Result<SorterScanResult, String> {
        let ctl = CallControl::with_cancel(cancel.clone());
        let files = if let Some(sel) = selected_files {
            sel.to_vec()
        } else {
            let enum_resp = self
                .backend
                .call::<SorterEnumerate>(
                    &SorterEnumerateRequest {
                        root: root.to_string(),
                        image_extensions: SORTER_IMAGE_EXTENSIONS
                            .iter()
                            .map(|s| (*s).to_string())
                            .collect(),
                        video_extensions: SORTER_VIDEO_EXTENSIONS
                            .iter()
                            .map(|s| (*s).to_string())
                            .collect(),
                        legacy_folders: vec!["视频".into(), "图片".into(), "RAW".into()],
                        skip_suffixes: vec!["已加水印".into(), "水印".into()],
                        horizontal_folder_name: cfg.horizontal_folder.clone(),
                        vertical_folder_name: cfg.vertical_folder.clone(),
                    },
                    &ctl,
                )
                .map_err(|e| format!("枚举目录失败：{e}"))?;
            enum_resp.files
        };

        let mut items = Vec::with_capacity(files.len());
        let mut counts = SorterSlotCounts::default();
        let mut groups: BTreeMap<String, usize> = BTreeMap::new();
        let mut videos_needing_ffprobe: Vec<(usize, String)> = Vec::new();
        let mut videos_for_onnx: Vec<(usize, String, f64)> = Vec::new();

        for path_str in files {
            if cancel.status() != 0 {
                return Err("已取消扫描".to_string());
            }
            let p = Path::new(&path_str);
            let ext = p
                .extension()
                .and_then(|e| e.to_str())
                .map(|e| format!(".{}", e.to_ascii_lowercase()))
                .unwrap_or_default();
            let is_video = SORTER_VIDEO_EXTENSIONS.contains(&ext.as_str());
            let file_name = p
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(&path_str)
                .to_string();
            let size_bytes = std::fs::metadata(p).map(|m| m.len()).unwrap_or(0);

            // 分组与后缀目标路径
            let desc = self
                .backend
                .call::<SortPlanExtensionDescribe>(
                    &SortPlanExtensionDescribeRequest {
                        root: root.to_string(),
                        path: path_str.clone(),
                        group_mode: cfg.group_mode as i32,
                        date_folder_regex: None,
                    },
                    &ctl,
                )
                .ok();
            let group_name = desc
                .as_ref()
                .filter(|d| !d.group_name.is_empty())
                .map(|d| d.group_name.clone())
                .unwrap_or_else(|| "默认分组".to_string());
            let mut target_path = desc
                .as_ref()
                .filter(|d| !d.target_path.is_empty())
                .map(|d| d.target_path.clone())
                .unwrap_or_else(|| {
                    Path::new(root)
                        .join(if is_video {
                            &cfg.horizontal_folder
                        } else {
                            "图片"
                        })
                        .join(&file_name)
                        .to_string_lossy()
                        .into_owned()
                });

            let mut width = 0i32;
            let mut height = 0i32;
            let mut slot = if is_video {
                CategorySlot::Horizontal
            } else {
                CategorySlot::Image
            };
            let mut probe_source = "extension-only".to_string();
            let reason = String::new();

            if cfg.mode != SorterMode::Extension && is_video {
                // 先走零进程容器头探测
                if let Ok(cp) = self.backend.call::<OrientContainerProbe>(
                    &OrientPathRequest {
                        path: path_str.clone(),
                    },
                    &ctl,
                ) && cp.ok
                    && cp.display_width > 0
                    && cp.display_height > 0
                {
                    width = cp.display_width;
                    height = cp.display_height;
                    probe_source = cp.source;
                    slot = classify_dimensions(width, height);
                    target_path = orientation_target_path(root, &group_name, slot, cfg, &file_name);
                    if cfg.mode == SorterMode::OrientationAccurate {
                        videos_for_onnx.push((items.len(), path_str.clone(), cp.duration_seconds));
                    }
                } else {
                    videos_needing_ffprobe.push((items.len(), path_str.clone()));
                }
            } else if !is_video && let Ok((w, h)) = image::image_dimensions(p) {
                width = w as i32;
                height = h as i32;
                probe_source = "image-header".to_string();
            }

            if !is_video && cfg.mode != SorterMode::Extension {
                slot = CategorySlot::Image;
            }
            if !reason.is_empty() {
                slot = CategorySlot::Review;
            }

            items.push(SorterFileItem {
                source_path: path_str,
                file_name,
                group_name,
                target_path,
                is_video,
                size_bytes,
                width,
                height,
                slot,
                probe_source,
                reason,
                organized: false,
            });
        }

        // 对容器头未能解析的视频统一走 ffprobe 批次
        if !videos_needing_ffprobe.is_empty() && !cfg.ffprobe_path.trim().is_empty() {
            let batch_items: Vec<SorterProbeItem> = videos_needing_ffprobe
                .iter()
                .enumerate()
                .map(|(i, (_, p))| SorterProbeItem {
                    index: i,
                    path: p.clone(),
                })
                .collect();
            if let Ok(batch) = self.backend.call::<SorterProbeBatch>(
                &SorterProbeBatchRequest {
                    ffprobe_path: cfg.ffprobe_path.clone(),
                    items: batch_items,
                },
                &ctl,
            ) {
                for b_item in batch.items {
                    if let Some(&(item_idx, _)) = videos_needing_ffprobe.get(b_item.index) {
                        match b_item.into_outcome() {
                            ItemOutcome::Done(pr) => {
                                let w = pr.display_width.or(pr.width).unwrap_or(0);
                                let h = pr.display_height.or(pr.height).unwrap_or(0);
                                let it = &mut items[item_idx];
                                it.width = w;
                                it.height = h;
                                if w > 0 && h > 0 {
                                    it.slot = classify_dimensions(w, h);
                                    it.probe_source = "ffprobe".to_string();
                                    it.target_path = orientation_target_path(
                                        root,
                                        &it.group_name,
                                        it.slot,
                                        cfg,
                                        &it.file_name,
                                    );
                                    if cfg.mode == SorterMode::OrientationAccurate {
                                        videos_for_onnx.push((
                                            item_idx,
                                            it.source_path.clone(),
                                            pr.duration_seconds,
                                        ));
                                    }
                                } else {
                                    it.slot = CategorySlot::Review;
                                    it.reason = if pr.error.is_empty() {
                                        "无法读取视频分辨率".to_string()
                                    } else {
                                        pr.error
                                    };
                                }
                            }
                            ItemOutcome::Failed(err) => {
                                let it = &mut items[item_idx];
                                it.slot = CategorySlot::Review;
                                it.reason = err;
                            }
                            _ => {}
                        }
                    }
                }
            }
        }

        // 准确模式（ONNX）：对视频抽帧并批量跑 ONNX 会话识别画面真实朝向
        if cfg.mode == SorterMode::OrientationAccurate
            && !videos_for_onnx.is_empty()
            && !cfg.ffmpeg_path.is_empty()
            && !cfg.onnx_model_path.is_empty()
            && !cfg.onnx_runtime_path.is_empty()
        {
            self.refine_with_onnx(&mut items, &videos_for_onnx, root, cfg, &ctl);
        }

        for it in &items {
            counts.add(it.slot);
            *groups.entry(it.group_name.clone()).or_insert(0) += 1;
        }
        let msg = format!(
            "已扫描 {} 项（横 {} · 竖 {} · 方 {} · 图 {} · 需处理 {}）",
            items.len(),
            counts.horizontal,
            counts.vertical,
            counts.square,
            counts.image,
            counts.review
        );
        Ok(SorterScanResult {
            root: root.to_string(),
            items,
            counts,
            groups,
            message: msg,
        })
    }

    fn refine_with_onnx(
        &self,
        items: &mut [SorterFileItem],
        targets: &[(usize, String, f64)],
        root: &str,
        cfg: &SorterScanConfig,
        ctl: &CallControl<'_>,
    ) {
        let Ok(session) = self.backend.call::<SorterOnnxOpen>(
            &SorterOnnxOpenRequest {
                model_path: cfg.onnx_model_path.clone(),
                runtime_path: cfg.onnx_runtime_path.clone(),
                enable_direct_ml: cfg.enable_direct_ml,
                direct_ml_device_id: 0,
            },
            ctl,
        ) else {
            return;
        };
        let stage_dir =
            std::env::temp_dir().join(format!("mt-sorter-onnx-{}", uuid::Uuid::new_v4().simple()));
        let _ = std::fs::create_dir_all(&stage_dir);

        let frame_items: Vec<SorterFramesBatchItem> = targets
            .iter()
            .enumerate()
            .map(|(i, (_, path, dur))| SorterFramesBatchItem {
                index: i,
                path: path.clone(),
                duration_seconds: (*dur).max(0.5),
                fractions: vec![0.35],
                output_paths: vec![
                    stage_dir
                        .join(format!("f-{i}.bin"))
                        .to_string_lossy()
                        .into_owned(),
                ],
                use_hardware: Some(cfg.enable_direct_ml),
                decoder_threads: Some(2),
            })
            .collect();

        if let Ok(frames) = self.backend.call::<SorterFramesBatch>(
            &SorterFramesBatchRequest {
                ffmpeg_path: cfg.ffmpeg_path.clone(),
                hardware_device: if cfg.enable_direct_ml { 0 } else { -1 },
                decode_workers: Some(4),
                items: frame_items,
            },
            ctl,
        ) {
            const TENSOR_BYTES: usize = 3 * 384 * 384 * 4;
            let mut tensor_buf = Vec::new();
            let mut onnx_items = Vec::new();
            let mut index_map = Vec::new();

            for fr in frames.items {
                let fr_idx = fr.index;
                if let ItemOutcome::Done(data) = fr.into_outcome()
                    && data.frames_ok.first().copied().unwrap_or(false)
                    && let Some(bin_path) = data.output_paths.first()
                    && let Ok(bytes) = std::fs::read(bin_path)
                    && bytes.len() == TENSOR_BYTES
                {
                    let offset = tensor_buf.len();
                    tensor_buf.extend_from_slice(&bytes);
                    onnx_items.push(SorterOnnxBatchItem {
                        index: index_map.len(),
                        offset_bytes: offset,
                        length_bytes: TENSOR_BYTES,
                    });
                    index_map.push(targets[fr_idx].0);
                }
            }

            if !onnx_items.is_empty()
                && let Ok(preds) = self.backend.call_binary::<SorterOnnxBatch>(
                    &SorterOnnxBatchRequest {
                        session_id: session.session_id,
                        items: onnx_items,
                    },
                    &tensor_buf,
                    ctl,
                )
            {
                for p_item in preds.items {
                    let p_idx = p_item.index;
                    if let ItemOutcome::Done(pred) = p_item.into_outcome()
                        && let Some(&item_idx) = index_map.get(p_idx)
                    {
                        let it = &mut items[item_idx];
                        let decided = self
                            .backend
                            .call::<OrientDecideFirst>(
                                &OrientDecideFirstRequest {
                                    prediction: pred.clone(),
                                    expected_raw_sideways: Some(it.slot == CategorySlot::Vertical),
                                    frames_used: Some(1),
                                },
                                ctl,
                            )
                            .ok();
                        if let Some(d) = decided
                            && let Some(res) = d.result
                        {
                            it.probe_source = format!("onnx:{}", pred.execution_provider);
                            if res.sideways == Some(true) {
                                it.slot = CategorySlot::Vertical;
                            } else if res.sideways == Some(false) {
                                it.slot = CategorySlot::Horizontal;
                            } else if !res.error.is_empty() {
                                it.slot = CategorySlot::Review;
                                it.reason = res.error;
                            }
                            it.target_path = orientation_target_path(
                                root,
                                &it.group_name,
                                it.slot,
                                cfg,
                                &it.file_name,
                            );
                        }
                    }
                }
            }
        }

        let _ = std::fs::remove_dir_all(&stage_dir);
        let _ = self.backend.call::<SorterOnnxClose>(
            &SorterOnnxCloseRequest {
                session_id: session.session_id,
            },
            &CallControl::new(),
        );
    }

    /// 执行整理（复制/移动入分类目录并生成报告与可撤销清单）。
    pub fn execute_sort(
        &self,
        root: &str,
        items: &mut [SorterFileItem],
        cfg: &SorterScanConfig,
        cancel: CancelToken,
    ) -> Result<SorterRunResult, String> {
        let mut organized = 0usize;
        let mut skipped = 0usize;
        let mut review = 0usize;
        let mut cancelled = false;
        let mut outcomes = Vec::new();

        for item in items.iter_mut() {
            if cancel.status() != 0 {
                cancelled = true;
                break;
            }
            if item.slot == CategorySlot::Review {
                review += 1;
                continue;
            }
            let src = Path::new(&item.source_path);
            let dst = Path::new(&item.target_path);
            if src.eq(dst) {
                skipped += 1;
                continue;
            }
            if let Some(parent) = dst.parent()
                && let Err(e) = std::fs::create_dir_all(parent)
            {
                item.slot = CategorySlot::Review;
                item.reason = format!("创建分类目录失败：{e}");
                review += 1;
                continue;
            }
            let final_dst = unique_destination(dst);
            let copy_ok = if cfg.mode == SorterMode::Extension {
                // 后缀模式优先同卷改名，跨卷回退复制
                std::fs::rename(src, &final_dst).or_else(|_| {
                    std::fs::copy(src, &final_dst)?;
                    std::fs::remove_file(src)
                })
            } else {
                // 方向模式默认保留原件，开启校验后删除才删原件
                std::fs::copy(src, &final_dst).map(|copied| {
                    if cfg.delete_originals_after_verify && copied == item.size_bytes {
                        let _ = std::fs::remove_file(src);
                    }
                })
            };

            match copy_ok {
                Ok(()) => {
                    item.organized = true;
                    item.target_path = final_dst.to_string_lossy().into_owned();
                    organized += 1;
                    outcomes.push(json!({
                        "source": item.source_path,
                        "target": item.target_path,
                        "copied": cfg.mode != SorterMode::Extension,
                        "error": ""
                    }));
                }
                Err(e) => {
                    item.slot = CategorySlot::Review;
                    item.reason = format!("整理写入失败：{e}");
                    review += 1;
                    outcomes.push(json!({
                        "source": item.source_path,
                        "target": item.target_path,
                        "copied": false,
                        "error": item.reason
                    }));
                }
            }
        }

        let report = self
            .backend
            .call::<SortPlanReportExtension>(
                &json!({
                    "root": root,
                    "dryRun": false,
                    "cancelled": cancelled,
                    "success": review == 0 && !cancelled,
                    "message": format!("已整理 {organized} 项，跳过 {skipped} 项，需处理 {review} 项"),
                    "copied": organized,
                    "skipped": skipped,
                    "review": review,
                    "outcomes": outcomes,
                    "enumerationErrors": [],
                    "generatedAt": "2026-12-31T00:00:00+08:00",
                    "markdownTime": "2026-12-31 00:00:00"
                }),
                &CallControl::new(),
            )
            .ok();

        let latest_manifest = self.find_latest_manifest(root);
        let msg = if cancelled {
            format!("已停止整理：已处理 {organized} 项")
        } else {
            format!("整理完成：成功 {organized} 项 · 跳过 {skipped} 项 · 需处理 {review} 项")
        };
        Ok(SorterRunResult {
            organized_count: organized,
            skipped_count: skipped,
            review_count: review,
            cancelled,
            manifest_path: latest_manifest,
            markdown_report: report
                .as_ref()
                .map(|r| r.markdown.clone())
                .unwrap_or_else(|| format!("# 素材整理报告\n\n- 目录：{root}\n- {msg}\n")),
            json_report: report.map(|r| r.json).unwrap_or_else(|| {
                json!({ "root": root, "organized": organized, "review": review }).to_string()
            }),
            message: msg,
        })
    }

    pub fn find_latest_manifest(&self, root: &str) -> Option<String> {
        self.backend
            .call::<SortStateUndoFindLatestManifest>(
                &SortStateRootCtxRequest {
                    ctx: self.state_ctx(),
                    root: root.to_string(),
                },
                &CallControl::new(),
            )
            .ok()
            .map(|r| r.value)
            .filter(|v| !v.is_empty())
    }

    pub fn can_undo(&self, manifest_path: &str) -> (bool, String) {
        self.backend
            .call::<SortStateUndoCan>(
                &SortStatePathCtxRequest {
                    ctx: self.state_ctx(),
                    path: Some(manifest_path.to_string()),
                },
                &CallControl::new(),
            )
            .map(|r| (r.can, r.reason))
            .unwrap_or((false, "未找到可撤销的整理记录".to_string()))
    }

    pub fn undo(&self, manifest_path: &str) -> Result<SortUndoResult, String> {
        let req = SortStatePathCtxRequest {
            ctx: self.state_ctx(),
            path: Some(manifest_path.to_string()),
        };
        let begin = self
            .backend
            .call::<SortStateUndoBegin>(&req, &CallControl::new())
            .map_err(|e| format!("启动撤销失败：{e}"))?;
        if begin.get("owner").and_then(|v| v.as_str()) == Some("extension") {
            let ext = self
                .backend
                .call::<SortStateExtensionUndo>(&req, &CallControl::new())
                .map_err(|e| format!("后缀整理撤销失败：{e}"))?;
            return Ok(ext.result);
        }
        if let Some(res_val) = begin.get("result")
            && let Ok(res) = serde_json::from_value::<SortUndoResult>(res_val.clone())
        {
            return Ok(res);
        }
        Ok(SortUndoResult {
            success: true,
            message: "已执行撤销".to_string(),
            ..Default::default()
        })
    }
}

fn classify_dimensions(w: i32, h: i32) -> CategorySlot {
    if w <= 0 || h <= 0 {
        return CategorySlot::Review;
    }
    let ratio = w as f64 / h as f64;
    if (ratio - 1.0).abs() <= 0.08 {
        CategorySlot::Square
    } else if w > h {
        CategorySlot::Horizontal
    } else {
        CategorySlot::Vertical
    }
}

fn orientation_target_path(
    root: &str,
    group_name: &str,
    slot: CategorySlot,
    cfg: &SorterScanConfig,
    file_name: &str,
) -> String {
    let bucket = match slot {
        CategorySlot::Horizontal => cfg.horizontal_folder.as_str(),
        CategorySlot::Vertical => cfg.vertical_folder.as_str(),
        CategorySlot::Square => "方版素材",
        CategorySlot::Image => "图片",
        CategorySlot::Review => "需处理",
    };
    let folder = if group_name.is_empty() || group_name == "默认分组" {
        PathBuf::from(root).join(bucket)
    } else {
        PathBuf::from(root).join(format!("{group_name}_{bucket}"))
    };
    folder.join(file_name).to_string_lossy().into_owned()
}

fn unique_destination(path: &Path) -> PathBuf {
    if !path.exists() {
        return path.to_path_buf();
    }
    let stem = path.file_stem().and_then(|s| s.to_str()).unwrap_or("file");
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|e| format!(".{e}"))
        .unwrap_or_default();
    let parent = path.parent().unwrap_or_else(|| Path::new("."));
    for idx in 1..10_000usize {
        let cand = parent.join(format!("{stem}_{idx}{ext}"));
        if !cand.exists() {
            return cand;
        }
    }
    path.to_path_buf()
}
