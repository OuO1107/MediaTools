use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::batch::ItemOutcome;
use mt_contract::ops::names;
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
use mt_contract::sorter::{
    OrientContentResult, OrientDecideVote, OrientDecideVoteRequest, SortPlanReportOrientation,
    SortStateUndoAdvance, SorterOnnxPrediction, SorterProbeResult,
};
use mt_platform::PlatformBundle;
use serde_json::{Value, json};
use std::collections::BTreeMap;
use std::path::Path;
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
    stamp: (u64, std::time::SystemTime),
    mode: SorterMode,
    group_mode: SorterGroupMode,
    plan: Value,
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
        let directory = Path::new(root);
        if !directory.is_absolute()
            || directory.parent().is_none()
            || self
                .platform
                .paths
                .test_root
                .as_ref()
                .is_some_and(|base| !directory.starts_with(base))
        {
            return Err("请选择有效的素材子目录".into());
        }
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
                        legacy_folders: vec![
                            "_orientation_sort_batches".into(),
                            "_orientation_sort_reports".into(),
                            "_extension_sort_results".into(),
                        ],
                        skip_suffixes: [
                            "已加水印",
                            "水印",
                            "横版素材",
                            "竖版素材",
                            "方版素材",
                            "无法识别",
                            "需人工确认",
                            "原素材",
                            "其他",
                        ]
                        .into_iter()
                        .map(String::from)
                        .collect(),
                        horizontal_folder_name: cfg.horizontal_folder.clone(),
                        vertical_folder_name: cfg.vertical_folder.clone(),
                    },
                    &ctl,
                )
                .map_err(|e| format!("枚举目录失败：{e}"))?;
            enum_resp.files
        };

        let mut items = Vec::new();
        let mut counts = SorterSlotCounts::default();
        let mut groups = BTreeMap::new();
        let mut metadata = Vec::new();
        let mut probes = Vec::new();
        let mut videos = Vec::new();
        for path in files {
            if cancel.status() != 0 {
                return Err("已取消扫描".into());
            }
            let source = Path::new(&path);
            if !source.starts_with(root)
                || source
                    .components()
                    .any(|c| c == std::path::Component::ParentDir)
            {
                return Err(format!("素材超出扫描目录：{path}"));
            }
            let desc = self
                .backend
                .call::<SortPlanExtensionDescribe>(
                    &SortPlanExtensionDescribeRequest {
                        root: root.into(),
                        path: path.clone(),
                        group_mode: cfg.group_mode as i32,
                        date_folder_regex: None,
                    },
                    &ctl,
                )
                .map_err(|e| format!("生成分类计划失败：{e}"))?;
            if !desc.eligible {
                continue;
            }
            let stamp = source_stamp(source)?;
            let mut meta = SorterProbeResult::default();
            if cfg.mode != SorterMode::Extension && desc.is_video {
                let index = items.len();
                videos.push(index);
                match self
                    .backend
                    .call::<OrientContainerProbe>(&OrientPathRequest { path: path.clone() }, &ctl)
                {
                    Ok(cp)
                        if cp.ok
                            && !cp.review
                            && cp.error.is_empty()
                            && cp.width.max(cp.display_width) > 0
                            && cp.height.max(cp.display_height) > 0 =>
                    {
                        meta.width = Some(cp.width);
                        meta.height = Some(cp.height);
                        meta.display_width = Some(if cp.display_width > 0 {
                            cp.display_width
                        } else {
                            cp.width
                        });
                        meta.display_height = Some(if cp.display_height > 0 {
                            cp.display_height
                        } else {
                            cp.height
                        });
                        meta.rotation = cp.rotation;
                        meta.duration_seconds = cp.duration_seconds;
                        meta.in_process = true;
                    }
                    _ => {
                        meta.error = "无法读取视频方向，原位保留".into();
                        probes.push(SorterProbeItem {
                            index: probes.len(),
                            path: path.clone(),
                        });
                    }
                }
            }
            metadata.push(meta);
            let (width, height) = if desc.is_video {
                (0, 0)
            } else {
                image::image_dimensions(source).unwrap_or_default()
            };
            items.push(SorterFileItem {
                file_name: source
                    .file_name()
                    .ok_or("无效素材路径")?
                    .to_string_lossy()
                    .into_owned(),
                group_name: desc.group_name,
                target_path: desc.target_path,
                is_video: desc.is_video,
                size_bytes: stamp.0,
                width: width as i32,
                height: height as i32,
                slot: if desc.is_video {
                    CategorySlot::Horizontal
                } else {
                    CategorySlot::Image
                },
                probe_source: desc.probe_source,
                reason: String::new(),
                organized: false,
                stamp,
                mode: cfg.mode,
                group_mode: cfg.group_mode,
                plan: Value::Null,
                source_path: path,
            });
        }
        if !probes.is_empty() && !cfg.ffprobe_path.trim().is_empty() {
            let indices: Vec<_> = videos
                .iter()
                .copied()
                .filter(|&i| !metadata[i].in_process)
                .collect();
            let batch = self
                .backend
                .call::<SorterProbeBatch>(
                    &SorterProbeBatchRequest {
                        ffprobe_path: cfg.ffprobe_path.clone(),
                        items: probes,
                    },
                    &ctl,
                )
                .map_err(|e| e.to_string())?;
            for entry in batch.items {
                let index = *indices.get(entry.index).ok_or("视频探测返回无效索引")?;
                if let ItemOutcome::Done(mut data) = entry.into_outcome() {
                    data.display_width = data.display_width.filter(|v| *v > 0).or(data.width);
                    data.display_height = data.display_height.filter(|v| *v > 0).or(data.height);
                    metadata[index] = data;
                }
            }
        }
        let mut content = vec![None; items.len()];
        if cfg.mode == SorterMode::OrientationAccurate && !videos.is_empty() {
            self.refine_with_onnx(&items, &videos, &metadata, &mut content, cfg, &ctl)?;
        }
        for (index, item) in items.iter_mut().enumerate() {
            if cfg.mode != SorterMode::Extension {
                let meta = &metadata[index];
                let mut rotation_edit = Value::Null;
                if let Some(c) = &content[index]
                    && c.frames_used >= 3
                    && c.three_frames_agree
                    && c.score >= 0.90
                    && c.sideways
                        .is_some_and(|v| v != matches!(meta.rotation, 90 | 270))
                {
                    let response = self.state_call(
                        names::ORIENT_ROTATION_PREPARE,
                        json!({"path":item.source_path,"targetRotation":c.rotation}),
                    )?;
                    rotation_edit = response["edit"].clone();
                }
                let result = self.backend.call_raw(
                    names::SORTPLAN_ORIENTATION_PLAN,
                    json!({
                        "root": root, "source": item.source_path, "options": options(cfg),
                        "metadata": meta, "currentLength": item.size_bytes,
                        "content": content[index], "formatSupportsRotationFix": rotation_edit.is_object()
                    }), &[], &ctl,
                ).map_err(|e| format!("方向计划失败：{e}"))?;
                let plan = &result["plan"];
                item.slot = match plan["category"].as_str() {
                    Some("image") => CategorySlot::Image,
                    Some("horizontal") => CategorySlot::Horizontal,
                    Some("vertical") => CategorySlot::Vertical,
                    Some("square") => CategorySlot::Square,
                    _ => CategorySlot::Review,
                };
                item.reason = plan["error"].as_str().unwrap_or_default().into();
                item.target_path = field(plan, "destination")?.into();
                item.probe_source = field(plan, "orientationSource")?.into();
                if item.is_video {
                    item.width = plan["displayWidth"].as_i64().unwrap_or_default() as i32;
                    item.height = plan["displayHeight"].as_i64().unwrap_or_default() as i32;
                }
                item.plan = plan.clone();
                if plan["requiresRotationFix"] == true {
                    item.plan["rotationEdit"] = rotation_edit;
                }
            }
            if item.slot != CategorySlot::Review
                && Path::new(&item.target_path)
                    .try_exists()
                    .map_err(|e| e.to_string())?
            {
                item.slot = CategorySlot::Review;
                item.reason = "分类目标已存在，原位保留".into();
            }
            counts.add(item.slot);
            *groups.entry(item.group_name.clone()).or_insert(0) += 1;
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
        items: &[SorterFileItem],
        videos: &[usize],
        metadata: &[SorterProbeResult],
        content: &mut [Option<OrientContentResult>],
        cfg: &SorterScanConfig,
        ctl: &CallControl<'_>,
    ) -> Result<(), String> {
        if [
            &cfg.ffmpeg_path,
            &cfg.onnx_model_path,
            &cfg.onnx_runtime_path,
        ]
        .iter()
        .any(|p| p.trim().is_empty())
        {
            return Err("准确模式需要 FFmpeg、方向模型和 ONNX 运行库，请检查工具设置".into());
        }
        let session = self
            .backend
            .call::<SorterOnnxOpen>(
                &SorterOnnxOpenRequest {
                    model_path: cfg.onnx_model_path.clone(),
                    runtime_path: cfg.onnx_runtime_path.clone(),
                    enable_direct_ml: cfg.enable_direct_ml,
                    direct_ml_device_id: 0,
                },
                ctl,
            )
            .map_err(|e| format!("准确模式初始化失败：{e}"))?;
        let session_id = session.session_id;
        let result: Result<(), String> = (|| {
            let infer = |indices: &[usize], fractions: &[f64]| {
                let targets: Vec<_> = indices
                    .iter()
                    .map(|&i| (&items[i].source_path, metadata[i].duration_seconds))
                    .collect();
                self.predict_frames(&targets, fractions, session_id, cfg, ctl)
            };
            for chunk in videos.chunks(8) {
                let predictions = infer(chunk, &[0.5])?;
                let mut deep = Vec::new();
                let mut first_frames = Vec::new();
                for (&index, first) in chunk.iter().zip(predictions) {
                    let Some(first) = first else { continue };
                    let rotation = metadata[index].rotation;
                    let decision = self
                        .backend
                        .call::<OrientDecideFirst>(
                            &OrientDecideFirstRequest {
                                prediction: first.clone(),
                                expected_raw_sideways: Some(matches!(rotation, 90 | 270)),
                                frames_used: Some(1),
                            },
                            ctl,
                        )
                        .map_err(|e| e.to_string())?;
                    if decision.deep || decision.conflict {
                        deep.push(index);
                        first_frames.push((first, decision.conflict));
                    } else {
                        content[index] = decision.result;
                    }
                }
                if deep.is_empty() {
                    continue;
                }
                let extra = infer(&deep, &[0.2, 0.8])?;
                for ((index, (first, force_vote)), pair) in deep
                    .into_iter()
                    .zip(first_frames)
                    .zip(extra.as_chunks::<2>().0)
                {
                    let [Some(second), Some(third)] = pair else {
                        continue;
                    };
                    let vote = self
                        .backend
                        .call::<OrientDecideVote>(
                            &OrientDecideVoteRequest {
                                first,
                                second: Some(second.clone()),
                                third: Some(third.clone()),
                                force_vote,
                                frames_used: Some(3),
                            },
                            ctl,
                        )
                        .map_err(|e| e.to_string())?;
                    content[index] = Some(vote.result);
                }
            }
            Ok(())
        })();
        let close = self
            .backend
            .call::<SorterOnnxClose>(&SorterOnnxCloseRequest { session_id }, &CallControl::new());
        result?;
        close.map(|_| ()).map_err(|e| e.to_string())
    }

    fn predict_frames(
        &self,
        targets: &[(&String, f64)],
        fractions: &[f64],
        session_id: u64,
        cfg: &SorterScanConfig,
        ctl: &CallControl<'_>,
    ) -> Result<Vec<Option<SorterOnnxPrediction>>, String> {
        const TENSOR_BYTES: usize = 3 * 384 * 384 * 4;
        let stage = self
            .platform
            .paths
            .test_root
            .clone()
            .unwrap_or_else(std::env::temp_dir)
            .join(format!("mt-sorter-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir(&stage).map_err(|e| e.to_string())?;
        let result = (|| {
            let count = fractions.len();
            let paths: Vec<_> = (0..targets.len() * count)
                .map(|n| {
                    stage
                        .join(format!("{n}.bin"))
                        .to_string_lossy()
                        .into_owned()
                })
                .collect();
            let items = targets
                .iter()
                .enumerate()
                .map(|(i, (path, duration))| SorterFramesBatchItem {
                    index: i,
                    path: (*path).clone(),
                    duration_seconds: *duration,
                    fractions: fractions.to_vec(),
                    output_paths: paths[i * count..(i + 1) * count].to_vec(),
                    use_hardware: Some(cfg.enable_direct_ml),
                    decoder_threads: Some(2),
                })
                .collect();
            let frames = self
                .backend
                .call::<SorterFramesBatch>(
                    &SorterFramesBatchRequest {
                        ffmpeg_path: cfg.ffmpeg_path.clone(),
                        hardware_device: if cfg.enable_direct_ml { 0 } else { -1 },
                        decode_workers: Some(4),
                        items,
                    },
                    ctl,
                )
                .map_err(|e| format!("准确模式抽帧失败：{e}"))?;
            let mut buffer = Vec::new();
            let mut batch = Vec::new();
            let mut indices = Vec::new();
            let mut predictions = vec![None; paths.len()];
            for entry in frames.items {
                let i = entry.index;
                let ItemOutcome::Done(data) = entry.into_outcome() else {
                    continue;
                };
                if i >= targets.len()
                    || data.frames_ok.len() != count
                    || !data.frames_ok.iter().all(|ok| *ok)
                {
                    continue;
                }
                for (n, path) in paths.iter().enumerate().skip(i * count).take(count) {
                    let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
                    if bytes.len() != TENSOR_BYTES {
                        return Err("准确模式抽帧数据长度异常".into());
                    }
                    batch.push(SorterOnnxBatchItem {
                        index: batch.len(),
                        offset_bytes: buffer.len(),
                        length_bytes: TENSOR_BYTES,
                    });
                    buffer.extend_from_slice(&bytes);
                    indices.push(n);
                }
            }
            if !batch.is_empty() {
                let response = self
                    .backend
                    .call_binary::<SorterOnnxBatch>(
                        &SorterOnnxBatchRequest {
                            session_id,
                            items: batch,
                        },
                        &buffer,
                        ctl,
                    )
                    .map_err(|e| format!("准确模式识别失败：{e}"))?;
                for entry in response.items {
                    let index = *indices.get(entry.index).ok_or("ONNX 返回无效索引")?;
                    if let ItemOutcome::Done(prediction) = entry.into_outcome() {
                        predictions[index] = Some(prediction);
                    }
                }
            }
            Ok(predictions)
        })();
        let _ = std::fs::remove_dir_all(stage);
        result
    }

    fn state_call(&self, op: &str, request: Value) -> Result<Value, String> {
        self.backend
            .call_raw(op, request, &[], &CallControl::new())
            .map_err(|e| format!("{op}：{e}"))
    }

    /// DLL 先记 Pending，再执行无覆盖移动或复制并复核 SHA-256，最后记 Applied。
    pub fn execute_sort(
        &self,
        root: &str,
        items: &mut [SorterFileItem],
        cfg: &SorterScanConfig,
        cancel: CancelToken,
    ) -> Result<SorterRunResult, String> {
        let mut organized = 0;
        let mut skipped = 0;
        let mut review = 0;
        let mut cancelled = false;
        let mut manifest_path = None;
        let mut session_id = None;
        let run: Result<(), String> = (|| {
            for item in items.iter_mut() {
                if cancel.status() != 0 {
                    cancelled = true;
                    break;
                }
                if item.slot == CategorySlot::Review {
                    review += 1;
                    continue;
                }
                if item.organized {
                    skipped += 1;
                    continue;
                }
                if item.mode != cfg.mode
                    || item.group_mode != cfg.group_mode
                    || source_stamp(Path::new(&item.source_path))? != item.stamp
                {
                    return Err(format!(
                        "扫描后模式或素材已变化，请重新扫描：{}",
                        item.source_path
                    ));
                }
                if cfg.mode == SorterMode::OrientationAccurate
                    && item.is_video
                    && (item.plan["framesUsed"].as_u64().unwrap_or_default() < 1
                        || !matches!(
                            item.probe_source.as_str(),
                            "onnx_agrees_metadata_v1" | "onnx_corrects_metadata_v1"
                        ))
                {
                    return Err("准确模式缺少有效内容核验，请重新扫描".into());
                }
                let rotate = item.plan["requiresRotationFix"] == true;
                let archive = cfg.mode == SorterMode::OrientationAccurate
                    && (rotate || !(cfg.delete_originals_after_verify && item.is_video));
                let mut targets = vec![item.target_path.as_str()];
                if archive {
                    targets.push(field(&item.plan, "archiveDestination")?);
                }
                let mut conflict = false;
                for target in &targets {
                    self.state_call(
                        names::SORTSTATE_PATHS_CHECK_PATH,
                        json!({"root":root,"path":target}),
                    )?;
                    if Path::new(target).try_exists().map_err(|e| e.to_string())? {
                        conflict = true;
                    }
                }
                if conflict {
                    item.slot = CategorySlot::Review;
                    item.reason = "目标已存在，原位保留".into();
                    review += 1;
                    continue;
                }
                let id = if let Some(id) = session_id {
                    id
                } else {
                    let response = self.state_call(
                        names::SORTSTATE_MANIFEST_CREATE,
                        json!(SortStateRootCtxRequest {
                            ctx: self.state_ctx(),
                            root: root.into()
                        }),
                    )?;
                    let id = response["sessionId"].as_u64().ok_or("整理会话无效")?;
                    session_id = Some(id);
                    manifest_path = Some(field(&response, "path")?.to_owned());
                    id
                };
                let apply = |kind: &str, target: &str| {
                    self.state_call(
                        names::SORTSTATE_MANIFEST_APPLY,
                        json!({
                            "sessionId": id, "kind": kind,
                            "source": item.source_path, "target": target
                        }),
                    )
                };
                if archive {
                    if rotate {
                        // 只在清单的临时副本改旋转矩阵，原始字节由归档与撤销保留。
                        let staged = self.state_call(
                            names::SORTSTATE_MANIFEST_TRANSFORMED_PREPARE,
                            json!({"sessionId":id,"source":item.source_path,"target":targets[0]}),
                        )?;
                        let source = field(&staged, "stagedSource")?;
                        let target = field(&staged, "stagedTarget")?;
                        let transformed = (|| {
                            std::fs::rename(source, target).map_err(|e| e.to_string())?;
                            self.state_call(
                                names::ORIENT_ROTATION_APPLY,
                                json!({"path":target,"edit":item.plan["rotationEdit"]}),
                            )?;
                            self.state_call(
                                names::SORTSTATE_MANIFEST_TRANSFORMED_COMMIT,
                                json!({"sessionId":id}),
                            )
                        })();
                        let cleanup =
                            self.state_call(names::SORTSTATE_MANIFEST_TRANSFORMED_CLEANUP, staged);
                        transformed?;
                        cleanup?;
                    } else {
                        apply("Copy", targets[0])?;
                    }
                    apply("Archive", targets[1])?;
                    item.plan["rotationFixed"] = json!(rotate);
                    item.plan["status"] = json!("original_archived");
                } else {
                    apply("Archive", targets[0])?;
                    if cfg.mode != SorterMode::Extension {
                        item.plan["status"] = json!("renamed");
                    }
                }
                item.organized = true;
                organized += 1;
            }
            Ok(())
        })();
        let success = run.is_ok() && !cancelled && review == 0;
        if let Some(id) = session_id {
            let finish = self.state_call(
                names::SORTSTATE_MANIFEST_FINISH,
                json!({"sessionId":id,"success":success}),
            );
            let dispose =
                self.state_call(names::SORTSTATE_MANIFEST_DISPOSE, json!({"sessionId":id}));
            finish?;
            dispose?;
        }
        run?;
        let msg = if cancelled {
            format!("已停止整理：已处理 {organized} 项")
        } else {
            format!("整理完成：成功 {organized} 项 · 跳过 {skipped} 项 · 需处理 {review} 项")
        };
        let now = crate::format_convert::now_iso8601_utc8();
        let mut request = json!({
            "root": root, "success": success, "dryRun": false, "cancelled": cancelled,
            "generatedAt": now, "markdownTime": now
        });
        let report = if cfg.mode == SorterMode::Extension {
            request["message"] = json!(msg);
            request["copied"] = json!(organized);
            request["skipped"] = json!(skipped);
            request["review"] = json!(review);
            request["locationRecordPath"] = json!(manifest_path.as_deref().unwrap_or_default());
            request["outcomes"] = Value::Array(
                items
                    .iter()
                    .map(|item| {
                        let archive = if item.organized {
                            item.target_path.as_str()
                        } else {
                            ""
                        };
                        json!({
                            "source": item.source_path, "target": item.target_path,
                            "copied": item.organized, "archive": archive, "error": item.reason
                        })
                    })
                    .collect(),
            );
            self.backend
                .call::<SortPlanReportExtension>(&request, &CallControl::new())
        } else {
            request["options"] = options(cfg);
            request["manifestPath"] = json!(manifest_path.as_deref().unwrap_or_default());
            request["resultMessage"] = json!(msg);
            request["resultVerified"] = json!(organized);
            request["plans"] = Value::Array(
                items
                    .iter()
                    .map(|item| {
                        let mut plan = item.plan.clone();
                        plan["wasCopied"] = json!(item.organized);
                        if item.slot == CategorySlot::Review {
                            plan["category"] = json!("review");
                            plan["review"] = json!(true);
                            plan["error"] = json!(item.reason);
                        }
                        plan
                    })
                    .collect(),
            );
            self.backend
                .call::<SortPlanReportOrientation>(&request, &CallControl::new())
        }
        .map_err(|e| format!("生成整理报告失败：{e}"))?;
        Ok(SorterRunResult {
            organized_count: organized,
            skipped_count: skipped,
            review_count: review,
            cancelled,
            manifest_path,
            markdown_report: report.markdown,
            json_report: report.json,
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
        if begin["done"] == true {
            return undo_result(&begin);
        }
        let session_id = begin["sessionId"].as_u64().ok_or("未取得撤销会话")?;
        let mut request = json!({"sessionId":session_id});
        loop {
            let step = match self
                .backend
                .call::<SortStateUndoAdvance>(&request, &CallControl::new())
            {
                Ok(step) => step,
                Err(err) => {
                    let failed = self.state_call(
                        names::SORTSTATE_UNDO_FAIL,
                        json!({"sessionId":session_id,"message":err.to_string()}),
                    )?;
                    return undo_result(&failed);
                }
            };
            if step["done"] == true {
                return undo_result(&step);
            }
            let entry = &step["waiting"]["entry"];
            let (stage, result) = match step["action"].as_str() {
                Some("archive") => ("apply", self.restore_archive(&step, entry)),
                Some("rotate") => match self.prepare_rotation_undo(entry) {
                    Ok(edit) => (
                        "apply",
                        self.state_call(
                            names::ORIENT_ROTATION_APPLY,
                            json!({"path": entry["source"], "edit": edit}),
                        )
                        .map(|_| ()),
                    ),
                    Err(err) => ("check", Err(err)),
                },
                _ => ("check", Err("无法安全执行此撤销动作，已停止".into())),
            };
            request = json!({
                "sessionId": session_id, "callbackOk": result.is_ok(),
                "callbackError": result.err(), "callbackStage": stage
            });
        }
    }

    #[cfg(windows)]
    fn restore_archive(&self, step: &Value, entry: &Value) -> Result<(), String> {
        let source = field(entry, "source")?;
        let target = field(entry, "target")?;
        let root = field(step, "root")?;
        mt_platform::shell_ops::restore_file(Path::new(target), Path::new(source), |file| {
            for path in [target, source] {
                self.state_call(
                    names::SORTSTATE_PATHS_CHECK_PATH,
                    json!({"root": root, "path": path}),
                )?;
            }
            if let Some(rename_id) = entry["renameId"].as_str() {
                self.state_call(
                    names::SORTSTATE_PATHS_REQUIRE_IDENTITY,
                    json!({
                        "path": target, "length": entry["length"], "renameId": rename_id
                    }),
                )?;
            } else {
                if entry["length"] != file.metadata().map_err(|e| e.to_string())?.len() {
                    return Err(format!("分类件已变化，拒绝恢复：{target}"));
                }
                crate::tools_service::verify_file_sha256(file, field(entry, "sha256")?)?;
            }
            Ok(())
        })
    }

    #[cfg(not(windows))]
    fn restore_archive(&self, _: &Value, _: &Value) -> Result<(), String> {
        Err("归档恢复需要 Windows 文件句柄".into())
    }

    // 旧版 Rotate 清单必须按原始矩阵精确还原，不能只根据角度猜矩阵。
    fn prepare_rotation_undo(&self, entry: &Value) -> Result<Value, String> {
        let path = field(entry, "source")?;
        let original_rotation = entry["originalRotation"]
            .as_i64()
            .filter(|v| matches!(v, 0 | 90 | 180 | 270))
            .ok_or("旋转修正记录不完整")?;
        let target_rotation = entry["targetRotation"]
            .as_i64()
            .filter(|v| matches!(v, 0 | 90 | 180 | 270))
            .ok_or("旋转修正记录不完整")?;
        let length = entry["length"]
            .as_i64()
            .filter(|v| *v >= 0)
            .ok_or("旋转修正记录不完整")?;
        let source_length = entry["sourceLength"]
            .as_i64()
            .filter(|v| *v >= 0)
            .ok_or("旋转修正记录不完整")?;
        let sha256 = field(entry, "sha256")?;
        let source_sha256 = field(entry, "sourceSha256")?;
        let hex = field(entry, "originalMatrixHex")?;
        if hex.len() != 72 || !hex.is_ascii() {
            return Err("旋转矩阵记录不完整".into());
        }
        let matrix = (0..72)
            .step_by(2)
            .map(|offset| u8::from_str_radix(&hex[offset..offset + 2], 16))
            .collect::<Result<Vec<_>, _>>()
            .map_err(|_| "旋转矩阵记录损坏")?;
        let mut prepared = self.state_call(
            names::ORIENT_ROTATION_PREPARE_EXACT,
            json!({"path": path, "targetMatrix": matrix}),
        )?;
        let edit = prepared["edit"].take();
        if !edit.is_object()
            || edit["originalRotation"].as_i64() != Some(target_rotation)
            || edit["targetRotation"].as_i64() != Some(original_rotation)
            || edit["matrixOffset"].as_i64().is_none()
        {
            return Err("旋转标记已变化，拒绝恢复".into());
        }
        let identities = self.state_call(
            names::ORIENT_ROTATION_IDENTITIES,
            json!({
                "path": path, "matrixOffset": edit["matrixOffset"], "targetMatrix": matrix
            }),
        )?;
        for (side, expected_length, expected_hash) in [
            ("before", length, sha256),
            ("after", source_length, source_sha256),
        ] {
            let identity = &identities[side];
            if identity["length"].as_i64() != Some(expected_length)
                || !field(identity, "sha256")?.eq_ignore_ascii_case(expected_hash)
            {
                return Err("旋转还原前后文件指纹与记录不一致".into());
            }
        }
        Ok(edit)
    }
}

fn field<'a>(value: &'a Value, key: &str) -> Result<&'a str, String> {
    value[key]
        .as_str()
        .filter(|s| !s.is_empty())
        .ok_or_else(|| format!("整理响应缺少 {key}"))
}

fn undo_result(response: &Value) -> Result<SortUndoResult, String> {
    serde_json::from_value(response["result"].clone()).map_err(|e| format!("撤销结果无效：{e}"))
}

fn source_stamp(path: &Path) -> Result<(u64, std::time::SystemTime), String> {
    let metadata = std::fs::symlink_metadata(path).map_err(|e| format!("读取素材失败：{e}"))?;
    if !metadata.is_file() {
        return Err(format!("无效素材文件：{}", path.display()));
    }
    Ok((
        metadata.len(),
        metadata.modified().map_err(|e| e.to_string())?,
    ))
}

fn options(cfg: &SorterScanConfig) -> Value {
    json!({
        "groupMode": cfg.group_mode as i32,
        "orientationMode": i32::from(cfg.mode == SorterMode::OrientationAccurate),
        "horizontalFolderName": cfg.horizontal_folder, "verticalFolderName": cfg.vertical_folder,
        "enableDirectMl": cfg.enable_direct_ml,
        "deleteOriginalsAfterVerify": cfg.delete_originals_after_verify
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use mt_backend::FakeBackend;

    const BEFORE_SHA: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const AFTER_SHA: &str = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    fn valid_entry() -> Value {
        json!({
            "source": "C:/media/clip.mp4",
            "length": 10,
            "sha256": BEFORE_SHA,
            "sourceLength": 10,
            "sourceSha256": AFTER_SHA,
            "originalRotation": 90,
            "targetRotation": 0,
            "originalMatrixHex": "11".repeat(36)
        })
    }

    fn valid_edit() -> Value {
        json!({
            "matrixOffset": 128,
            "originalRotation": 0,
            "targetRotation": 90,
            "originalMatrix": "AAAA",
            "targetMatrix": "BBBB"
        })
    }

    fn valid_identities() -> Value {
        json!({
            "before": {"length": 10, "sha256": BEFORE_SHA},
            "after": {"length": 10, "sha256": AFTER_SHA}
        })
    }

    fn run_undo(
        entry: Value,
        prepare_edit: Value,
        identities: Value,
    ) -> (Result<Value, String>, Vec<(String, Value)>) {
        let backend = Arc::new(FakeBackend::new());
        backend.on(names::ORIENT_ROTATION_PREPARE_EXACT, move |_| {
            Ok(json!({"edit": prepare_edit}))
        });
        backend.on(names::ORIENT_ROTATION_IDENTITIES, move |_| {
            Ok(identities.clone())
        });
        let tmp = std::env::temp_dir().join(format!("mt-sorter-undo-{}", uuid::Uuid::new_v4()));
        let service = SorterService::new(backend.clone(), PlatformBundle::fake(tmp));
        let result = service.prepare_rotation_undo(&entry);
        (result, backend.calls())
    }

    fn assert_rejected_without_apply(result: Result<Value, String>, calls: &[(String, Value)]) {
        assert!(result.is_err(), "无效旋转记录应拒绝：{result:?}");
        assert!(
            calls
                .iter()
                .all(|(op, _)| op != names::ORIENT_ROTATION_APPLY),
            "检查失败不得执行恢复写入"
        );
    }

    #[test]
    fn prepare_rotation_undo_accepts_valid_record() {
        let (result, calls) = run_undo(valid_entry(), valid_edit(), valid_identities());
        assert!(result.is_ok(), "{result:?}");
        assert!(
            calls
                .iter()
                .any(|(op, _)| op == names::ORIENT_ROTATION_PREPARE_EXACT)
        );
    }

    #[test]
    fn prepare_rotation_undo_rejects_invalid_matrix_and_rotations() {
        let mut bad_hex = valid_entry();
        bad_hex["originalMatrixHex"] = json!("zz".repeat(36));
        let (result, calls) = run_undo(bad_hex, valid_edit(), valid_identities());
        assert_rejected_without_apply(result, &calls);
        assert!(calls.is_empty(), "矩阵损坏时不应调用后端");

        for key in ["originalRotation", "targetRotation"] {
            let mut bad_rotation = valid_entry();
            bad_rotation[key] = json!(45);
            let (result, calls) = run_undo(bad_rotation, valid_edit(), valid_identities());
            assert_rejected_without_apply(result, &calls);

            let mut null_rotation = valid_entry();
            null_rotation[key] = Value::Null;
            let (result, calls) = run_undo(null_rotation, valid_edit(), valid_identities());
            assert_rejected_without_apply(result, &calls);
        }
    }

    #[test]
    fn prepare_rotation_undo_rejects_missing_fingerprint_fields() {
        for key in ["length", "sourceLength", "sha256", "sourceSha256"] {
            let mut entry = valid_entry();
            entry.as_object_mut().expect("对象").remove(key);
            let (result, calls) = run_undo(entry, valid_edit(), valid_identities());
            assert_rejected_without_apply(result, &calls);
        }
        let mut null_length = valid_entry();
        null_length["sourceLength"] = Value::Null;
        let (result, calls) = run_undo(null_length, valid_edit(), valid_identities());
        assert_rejected_without_apply(result, &calls);
    }

    #[test]
    fn prepare_rotation_undo_rejects_changed_rotation_marker() {
        let (result, calls) = run_undo(valid_entry(), Value::Null, valid_identities());
        assert_rejected_without_apply(result, &calls);

        let mut wrong_edit = valid_edit();
        wrong_edit["originalRotation"] = json!(180);
        let (result, calls) = run_undo(valid_entry(), wrong_edit, valid_identities());
        assert_rejected_without_apply(result, &calls);
    }

    #[test]
    fn prepare_rotation_undo_rejects_fingerprint_mismatch() {
        let mut before_len = valid_identities();
        before_len["before"]["length"] = json!(9);
        let (result, calls) = run_undo(valid_entry(), valid_edit(), before_len);
        assert_rejected_without_apply(result, &calls);

        let mut before_sha = valid_identities();
        before_sha["before"]["sha256"] = json!("cc".repeat(32));
        let (result, calls) = run_undo(valid_entry(), valid_edit(), before_sha);
        assert_rejected_without_apply(result, &calls);

        let mut after_len = valid_identities();
        after_len["after"]["length"] = json!(11);
        let (result, calls) = run_undo(valid_entry(), valid_edit(), after_len);
        assert_rejected_without_apply(result, &calls);

        let mut after_sha = valid_identities();
        after_sha["after"]["sha256"] = json!("dd".repeat(32));
        let (result, calls) = run_undo(valid_entry(), valid_edit(), after_sha);
        assert_rejected_without_apply(result, &calls);

        let mut null_identity = valid_identities();
        null_identity["after"]["sha256"] = Value::Null;
        let (result, calls) = run_undo(valid_entry(), valid_edit(), null_identity);
        assert_rejected_without_apply(result, &calls);
    }
}
