use mt_backend::{Backend, BackendError, BackendExt as _, CallControl, CancelToken};
use mt_contract::batch::ItemOutcome;
use mt_contract::photo_layout::{
    LayoutBounds, LayoutExportBatch, LayoutExportBatchItem, LayoutExportBatchRequest,
    LayoutExportPhotoItem, LayoutExportSettings, LayoutMode, LayoutModeState, LayoutOptions,
    LayoutPhoto, PhotoLayoutApplyHistory, PhotoLayoutApplyHistoryRequest, PhotoLayoutCaptureUndo,
    PhotoLayoutCaptureUndoRequest, PhotoLayoutCompute, PhotoLayoutComputeRequest,
    PhotoLayoutDirectoryRequest, PhotoLayoutGridDimension, PhotoLayoutGridDimensionRequest,
    PhotoLayoutImportPlan, PhotoLayoutImportPlanRequest, PhotoLayoutImportSummary,
    PhotoLayoutMoveIndex, PhotoLayoutMoveIndexRequest, PhotoLayoutOutputDirectory,
    PhotoLayoutOutputDirectoryRequest, PhotoLayoutPathRequest, PhotoLayoutPrepareExport,
    PhotoLayoutPrepareExportRequest, PhotoLayoutPrintHint, PhotoLayoutPrintHintRequest,
    PhotoLayoutRecordUndo, PhotoLayoutRecordUndoRequest, PhotoLayoutResolveGrid,
    PhotoLayoutResolveGridRequest, PhotoLayoutSettingsNormalize, PhotoLayoutSourcesRequest,
    PhotoLayoutStateLoadExportSettings, PhotoLayoutStateLoadLayout, PhotoLayoutStateLoadPhotos,
    PhotoLayoutStateLoadWatermark, PhotoLayoutStatePaths, PhotoLayoutStateSaveCanvas,
    PhotoLayoutStateSaveCanvasRequest, PhotoLayoutStateSaveExportSettings,
    PhotoLayoutStateSaveExportSettingsRequest, PhotoLayoutStateSaveWatermark,
    PhotoLayoutStateSaveWatermarkRequest, PhotoLayoutWorkflowBegin,
    PhotoLayoutWorkflowBeginRequest, PhotoLayoutWorkflowCleanup, PhotoLayoutWorkflowCleanupRequest,
    PhotoLayoutWorkflowPlanPaths, PhotoLayoutWorkflowPlanPathsRequest, PhotoLayoutWorkflowPublish,
    PhotoLayoutWorkflowPublishRequest, PhotoWatermarkState, StagedFilePair, ThumbnailImageBatch,
    ThumbnailImageBatchItem, ThumbnailImageBatchRequest,
};
use std::path::Path;
use std::sync::Arc;

pub const SUPPORTED_PHOTO_EXTENSIONS: &[&str] = &[
    ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MixedImportChoice {
    Landscape,
    Portrait,
    Both,
    Cancel,
}

#[derive(Debug, Clone)]
pub struct DecodedPreview {
    pub width: u32,
    pub height: u32,
    /// 预乘 BGRA8 像素（GPUI `RenderImage` 要求）。
    pub bgra: Vec<u8>,
}

#[derive(Debug, Clone)]
pub struct PhotoLayoutStateFiles {
    pub state_path: String,
    pub watermark_state_path: String,
    pub export_settings_path: String,
    pub orientation_state_path: String,
}

#[derive(Debug, Clone)]
pub struct PhotoLayoutSnapshot {
    pub layout: LayoutModeState,
    pub landscape: Vec<LayoutPhoto>,
    pub portrait: Vec<LayoutPhoto>,
    pub watermark: PhotoWatermarkState,
    pub export_settings: LayoutExportSettings,
    pub paths: PhotoLayoutStateFiles,
}

#[derive(Debug, Clone)]
pub enum ExportOutcome {
    Done {
        generated: Vec<String>,
        total_bytes: u64,
    },
    PngExceedsLimit {
        max_mb: f64,
        actual_mb: f64,
    },
    Cancelled,
    Failed(String),
}

pub struct PhotoLayoutService {
    backend: Arc<dyn Backend>,
}

impl PhotoLayoutService {
    pub fn new(backend: Arc<dyn Backend>) -> Self {
        Self { backend }
    }

    pub fn load_state(&self, config_dir: &Path) -> PhotoLayoutSnapshot {
        let dir_str = config_dir.to_string_lossy().into_owned();
        let paths = self
            .backend
            .call::<PhotoLayoutStatePaths>(
                &PhotoLayoutDirectoryRequest {
                    directory: dir_str.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| PhotoLayoutStateFiles {
                state_path: r.state_path,
                watermark_state_path: r.watermark_state_path,
                export_settings_path: r.export_settings_path,
                orientation_state_path: r.orientation_state_path,
            })
            .unwrap_or_else(|_| PhotoLayoutStateFiles {
                state_path: config_dir
                    .join("photo-layout.json")
                    .to_string_lossy()
                    .into_owned(),
                watermark_state_path: config_dir
                    .join("photo-layout-watermark.json")
                    .to_string_lossy()
                    .into_owned(),
                export_settings_path: config_dir
                    .join("photo-layout-export-settings.json")
                    .to_string_lossy()
                    .into_owned(),
                orientation_state_path: config_dir
                    .join("photo-layout-orientation.json")
                    .to_string_lossy()
                    .into_owned(),
            });

        let layout = self
            .backend
            .call::<PhotoLayoutStateLoadLayout>(
                &PhotoLayoutPathRequest {
                    path: paths.orientation_state_path.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| r.state)
            .unwrap_or_default();

        let all_photos = self
            .backend
            .call::<PhotoLayoutStateLoadPhotos>(
                &PhotoLayoutPathRequest {
                    path: paths.state_path.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| r.photos)
            .unwrap_or_default();

        let (landscape, portrait) = split_by_orientation(all_photos);

        let watermark = self
            .backend
            .call::<PhotoLayoutStateLoadWatermark>(
                &PhotoLayoutPathRequest {
                    path: paths.watermark_state_path.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| r.watermark)
            .unwrap_or_default();

        let export_settings = self
            .backend
            .call::<PhotoLayoutStateLoadExportSettings>(
                &PhotoLayoutPathRequest {
                    path: paths.export_settings_path.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| r.settings)
            .unwrap_or_default();

        PhotoLayoutSnapshot {
            layout,
            landscape,
            portrait,
            watermark,
            export_settings,
            paths,
        }
    }

    pub fn save_canvas(
        &self,
        paths: &PhotoLayoutStateFiles,
        landscape: &[LayoutPhoto],
        portrait: &[LayoutPhoto],
        layout: &LayoutModeState,
        test_root: Option<&Path>,
    ) -> Result<(), BackendError> {
        let mut combined = Vec::with_capacity(landscape.len() + portrait.len());
        combined.extend_from_slice(landscape);
        combined.extend_from_slice(portrait);
        let _ = self.backend.call::<PhotoLayoutStateSaveCanvas>(
            &PhotoLayoutStateSaveCanvasRequest {
                state_path: paths.state_path.clone(),
                orientation_path: paths.orientation_state_path.clone(),
                photos: combined,
                layout: layout.clone(),
                test_root: test_root.map(|p| p.to_string_lossy().into_owned()),
            },
            &CallControl::new(),
        )?;
        Ok(())
    }

    pub fn save_export_settings(
        &self,
        paths: &PhotoLayoutStateFiles,
        settings: &LayoutExportSettings,
        test_root: Option<&Path>,
    ) -> Result<LayoutExportSettings, BackendError> {
        let resp = self.backend.call::<PhotoLayoutStateSaveExportSettings>(
            &PhotoLayoutStateSaveExportSettingsRequest {
                path: paths.export_settings_path.clone(),
                settings: settings.clone(),
                test_root: test_root.map(|p| p.to_string_lossy().into_owned()),
            },
            &CallControl::new(),
        )?;
        Ok(resp.settings)
    }

    pub fn save_watermark(
        &self,
        paths: &PhotoLayoutStateFiles,
        watermark: &PhotoWatermarkState,
        test_root: Option<&Path>,
    ) -> Result<PhotoWatermarkState, BackendError> {
        let resp = self.backend.call::<PhotoLayoutStateSaveWatermark>(
            &PhotoLayoutStateSaveWatermarkRequest {
                path: paths.watermark_state_path.clone(),
                watermark: watermark.clone(),
                test_root: test_root.map(|p| p.to_string_lossy().into_owned()),
            },
            &CallControl::new(),
        )?;
        Ok(resp.watermark)
    }

    /// 展开文件/单层目录并批量探测每张图的带朝向真实像素尺寸。
    pub fn import_and_probe(
        &self,
        inputs: &[String],
        known_sources: &[String],
    ) -> Result<Vec<LayoutPhoto>, String> {
        let exts: Vec<String> = SUPPORTED_PHOTO_EXTENSIONS
            .iter()
            .map(|s| (*s).to_string())
            .collect();
        let files = self
            .backend
            .call::<PhotoLayoutImportPlan>(
                &PhotoLayoutImportPlanRequest {
                    inputs: inputs.to_vec(),
                    known_sources: known_sources.to_vec(),
                    extensions: exts,
                },
                &CallControl::new(),
            )
            .map(|r| r.candidates)
            .unwrap_or_else(|_| import_plan_fallback(inputs, known_sources));

        if files.is_empty() {
            return Ok(Vec::new());
        }

        let probe_items: Vec<ThumbnailImageBatchItem> = files
            .iter()
            .enumerate()
            .map(|(index, p)| ThumbnailImageBatchItem {
                index,
                input_path: p.clone(),
                mode: "probe".to_string(),
                output_path: None,
                max_edge: None,
            })
            .collect();

        let mut probed: Vec<LayoutPhoto> = Vec::new();
        if let Ok(batch) = self.backend.call::<ThumbnailImageBatch>(
            &ThumbnailImageBatchRequest {
                max_edge: None,
                items: probe_items,
            },
            &CallControl::new(),
        ) {
            for item in batch.items {
                if let Some(path) = files.get(item.index)
                    && let ItemOutcome::Done(data) = item.into_outcome()
                    && data.oriented_width > 0
                    && data.oriented_height > 0
                {
                    probed.push(LayoutPhoto {
                        id: uuid::Uuid::new_v4().to_string(),
                        source_path: path.clone(),
                        pixel_width: data.oriented_width as i32,
                        pixel_height: data.oriented_height as i32,
                        width: data.oriented_width as f64,
                        height: data.oriented_height as f64,
                        image_scale: 1.0,
                        ..Default::default()
                    });
                }
            }
        } else {
            // 假后端测试回落：用 `image::image_dimensions` 读尺寸
            for path in files {
                if let Ok((w, h)) = image::image_dimensions(&path)
                    && w > 0
                    && h > 0
                {
                    probed.push(LayoutPhoto {
                        id: uuid::Uuid::new_v4().to_string(),
                        source_path: path,
                        pixel_width: w as i32,
                        pixel_height: h as i32,
                        width: w as f64,
                        height: h as f64,
                        image_scale: 1.0,
                        ..Default::default()
                    });
                }
            }
        }
        Ok(probed)
    }

    pub fn compute_layout(
        &self,
        photos: &mut [LayoutPhoto],
        layout: &LayoutModeState,
        output_width: i32,
    ) -> LayoutBounds {
        if photos.is_empty() {
            return LayoutBounds::default();
        }
        if let Ok(resp) = self.backend.call::<PhotoLayoutCompute>(
            &PhotoLayoutComputeRequest {
                photos: photos.to_vec(),
                options: LayoutOptions {
                    mode: layout.mode,
                    output_width,
                    gap: layout.gap,
                    rows: layout.rows,
                    columns: layout.columns,
                },
            },
            &CallControl::new(),
        ) {
            for (photo, tile) in photos.iter_mut().zip(resp.tiles.iter()) {
                photo.x = tile.left;
                photo.y = tile.top;
                photo.width = tile.width;
                photo.height = tile.height;
            }
            return resp.canvas;
        }
        compute_layout_fallback(photos, layout)
    }

    pub fn resolve_grid(&self, count: i32, rows: i32, columns: i32) -> (i32, i32) {
        self.backend
            .call::<PhotoLayoutResolveGrid>(
                &PhotoLayoutResolveGridRequest {
                    count,
                    rows,
                    columns,
                },
                &CallControl::new(),
            )
            .map(|r| (r.rows, r.columns))
            .unwrap_or_else(|_| {
                let c = (count.max(1) as f64).sqrt().ceil() as i32;
                let r = (count.max(1) + c - 1) / c;
                (
                    if rows > 0 { rows } else { r },
                    if columns > 0 { columns } else { c },
                )
            })
    }

    pub fn update_grid_dimension(
        &self,
        rows: i32,
        columns: i32,
        change_rows: bool,
        value: i32,
        active_count: i32,
    ) -> (i32, i32) {
        self.backend
            .call::<PhotoLayoutGridDimension>(
                &PhotoLayoutGridDimensionRequest {
                    rows,
                    columns,
                    change_rows,
                    value,
                    active_count,
                },
                &CallControl::new(),
            )
            .map(|r| (r.rows, r.columns))
            .unwrap_or_else(|_| {
                let v = value.clamp(0, 2000);
                if change_rows {
                    let next_cols = if v > 0 && columns > 0 && v * columns < active_count {
                        0
                    } else {
                        columns
                    };
                    (v, next_cols)
                } else {
                    let next_rows = if v > 0 && rows > 0 && rows * v < active_count {
                        0
                    } else {
                        rows
                    };
                    (next_rows, v)
                }
            })
    }

    pub fn move_index(&self, from: i32, slot: i32, count: i32) -> Option<usize> {
        if let Ok(resp) = self.backend.call::<PhotoLayoutMoveIndex>(
            &PhotoLayoutMoveIndexRequest { from, slot, count },
            &CallControl::new(),
        ) {
            return if resp.valid && resp.to >= 0 {
                Some(resp.to as usize)
            } else {
                None
            };
        }
        if from < 0 || from >= count || slot < 0 || slot > count {
            return None;
        }
        let to = if slot > from { slot - 1 } else { slot };
        if to == from || to < 0 || to >= count {
            None
        } else {
            Some(to as usize)
        }
    }

    pub fn import_summary(&self, sources: &[String]) -> (String, String) {
        if sources.is_empty() {
            return ("尚未导入".to_string(), String::new());
        }
        if let Ok(resp) = self.backend.call::<PhotoLayoutImportSummary>(
            &PhotoLayoutSourcesRequest {
                sources: sources.to_vec(),
            },
            &CallControl::new(),
        ) {
            return (
                resp.summary.unwrap_or_else(|| "尚未导入".to_string()),
                resp.full_tooltip,
            );
        }
        let first_dir = Path::new(&sources[0])
            .parent()
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_else(|| sources[0].clone());
        (first_dir.clone(), first_dir)
    }

    pub fn resolve_output_directory(&self, configured: &str, sources: &[String]) -> Option<String> {
        if let Ok(resp) = self.backend.call::<PhotoLayoutOutputDirectory>(
            &PhotoLayoutOutputDirectoryRequest {
                output_directory: configured.to_string(),
                sources: sources.to_vec(),
            },
            &CallControl::new(),
        ) {
            return resp.directory;
        }
        if !configured.trim().is_empty() {
            return Some(configured.trim().to_string());
        }
        sources
            .first()
            .and_then(|s| Path::new(s).parent())
            .map(|p| p.join("拼版输出").to_string_lossy().into_owned())
    }

    pub fn print_hint(&self, active_count: i32, bounds: LayoutBounds, ppi: i32) -> String {
        if active_count <= 0 || bounds.width <= 0.0 || bounds.height <= 0.0 {
            return String::new();
        }
        if let Ok(resp) = self.backend.call::<PhotoLayoutPrintHint>(
            &PhotoLayoutPrintHintRequest {
                active_count,
                bounds,
                ppi,
            },
            &CallControl::new(),
        ) {
            return resp.text;
        }
        let w = bounds.width.round() as i32;
        let h = bounds.height.round() as i32;
        let in_w = bounds.width / ppi.max(1) as f64;
        let in_h = bounds.height / ppi.max(1) as f64;
        format!("预计约 {w} × {h} px（{in_w:.1} × {in_h:.1} 英寸 @ {ppi} PPI）")
    }

    pub fn capture_undo(&self, layout: &LayoutModeState, photos: &[LayoutPhoto]) -> String {
        self.backend
            .call::<PhotoLayoutCaptureUndo>(
                &PhotoLayoutCaptureUndoRequest {
                    layout: layout.clone(),
                    photos: photos.to_vec(),
                },
                &CallControl::new(),
            )
            .map(|r| r.snapshot)
            .unwrap_or_else(|_| {
                serde_json::to_string(&serde_json::json!({
                    "layout": layout,
                    "photos": photos
                }))
                .unwrap_or_default()
            })
    }

    pub fn record_undo(&self, undo: &mut Vec<String>, redo: &mut Vec<String>, snapshot: String) {
        if let Ok(resp) = self.backend.call::<PhotoLayoutRecordUndo>(
            &PhotoLayoutRecordUndoRequest {
                undo: undo.clone(),
                redo: redo.clone(),
                snapshot: snapshot.clone(),
            },
            &CallControl::new(),
        ) {
            *undo = resp.undo;
            *redo = resp.redo;
            return;
        }
        undo.push(snapshot);
        if undo.len() > 80 {
            undo.remove(0);
        }
        redo.clear();
    }

    pub fn apply_history(
        &self,
        undo: &mut Vec<String>,
        redo: &mut Vec<String>,
        is_undo: bool,
        current_snapshot: String,
    ) -> Option<(LayoutModeState, Vec<LayoutPhoto>)> {
        if let Ok(resp) = self.backend.call::<PhotoLayoutApplyHistory>(
            &PhotoLayoutApplyHistoryRequest {
                undo: undo.clone(),
                redo: redo.clone(),
                is_undo,
                current_snapshot: current_snapshot.clone(),
            },
            &CallControl::new(),
        ) {
            *undo = resp.undo;
            *redo = resp.redo;
            if resp.applied
                && let (Some(l), Some(p)) = (resp.restored_layout, resp.restored_photos)
            {
                return Some((l, p));
            }
            return None;
        }
        let target_json = if is_undo { undo.pop()? } else { redo.pop()? };
        if is_undo {
            redo.push(current_snapshot);
        } else {
            undo.push(current_snapshot);
        }
        let v: serde_json::Value = serde_json::from_str(&target_json).ok()?;
        let layout: LayoutModeState = serde_json::from_value(v.get("layout")?.clone()).ok()?;
        let photos: Vec<LayoutPhoto> = serde_json::from_value(v.get("photos")?.clone()).ok()?;
        Some((layout, photos))
    }

    /// 解码预览位图（超过 50 张降级到 512 宽，否则 1600 宽；输出预乘 BGRA 供 `RenderImage`）。
    pub fn decode_preview_bgra(path: &str, active_count: usize) -> Option<DecodedPreview> {
        let max_edge: u32 = if active_count > 50 { 512 } else { 1600 };
        let img = image::open(path).ok()?;
        let resized = if img.width().max(img.height()) > max_edge {
            img.thumbnail(max_edge, max_edge)
        } else {
            img
        };
        let mut rgba = resized.to_rgba8();
        let (w, h) = rgba.dimensions();
        for pixel in rgba.as_mut().as_chunks_mut::<4>().0 {
            let r = pixel[0];
            let g = pixel[1];
            let b = pixel[2];
            let a = pixel[3];
            // GPUI RenderImage 要求预乘 BGRA8；不透明像素免除乘除法
            if a == 255 {
                pixel[0] = b;
                pixel[1] = g;
                pixel[2] = r;
            } else {
                let af = a as u16;
                pixel[0] = ((b as u16 * af + 127) / 255) as u8;
                pixel[1] = ((g as u16 * af + 127) / 255) as u8;
                pixel[2] = ((r as u16 * af + 127) / 255) as u8;
            }
        }
        Some(DecodedPreview {
            width: w,
            height: h,
            bgra: rgba.into_raw(),
        })
    }

    /// 完整原子导出工作流：prepare -> begin -> plan-paths -> layout.export.batch -> PNG 上限核查 -> publish -> cleanup。
    pub fn export_all(
        &self,
        landscape: &[LayoutPhoto],
        portrait: &[LayoutPhoto],
        layout: &LayoutModeState,
        settings: &LayoutExportSettings,
        watermark: Option<&PhotoWatermarkState>,
        cancel: CancelToken,
    ) -> ExportOutcome {
        let all_sources: Vec<String> = landscape
            .iter()
            .chain(portrait.iter())
            .map(|p| p.source_path.clone())
            .collect();
        if all_sources.is_empty() {
            return ExportOutcome::Failed("当前没有可导出的照片。".into());
        }

        let norm = match self
            .backend
            .call::<PhotoLayoutSettingsNormalize>(settings, &CallControl::new())
        {
            Ok(n) => n,
            Err(e) => return ExportOutcome::Failed(e.to_string()),
        };

        let Some(output_dir) =
            self.resolve_output_directory(&norm.settings.output_directory, &all_sources)
        else {
            return ExportOutcome::Failed("无法确定输出目录。".into());
        };

        let prepared = match self.backend.call::<PhotoLayoutPrepareExport>(
            &PhotoLayoutPrepareExportRequest {
                landscape: landscape.to_vec(),
                portrait: portrait.to_vec(),
                layout: layout.clone(),
                output_width: norm.settings.output_width,
                watermark: watermark.cloned(),
            },
            &CallControl::new(),
        ) {
            Ok(p) if !p.jobs.is_empty() => p,
            Ok(_) => return ExportOutcome::Failed("没有可导出的拼接分组。".into()),
            Err(e) => return ExportOutcome::Failed(e.to_string()),
        };

        let is_png = norm.settings.format == 1;
        let ext = if is_png { ".png" } else { ".jpg" };
        let fmt_str = if is_png { "png" } else { "jpeg" };

        let staging_dir = match self.backend.call::<PhotoLayoutWorkflowBegin>(
            &PhotoLayoutWorkflowBeginRequest {
                output_directory: output_dir.clone(),
            },
            &CallControl::new(),
        ) {
            Ok(r) => r.staging_directory,
            Err(e) => return ExportOutcome::Failed(e.to_string()),
        };

        let planned_paths = match self.backend.call::<PhotoLayoutWorkflowPlanPaths>(
            &PhotoLayoutWorkflowPlanPathsRequest {
                directory: output_dir,
                count: prepared.jobs.len() as i32,
                extension: ext.to_string(),
            },
            &CallControl::new(),
        ) {
            Ok(r) if r.paths.len() == prepared.jobs.len() => r.paths,
            Ok(_) => {
                self.cleanup_workflow(&[], &[], Some(&staging_dir));
                return ExportOutcome::Failed("规划输出路径数量不匹配。".into());
            }
            Err(e) => {
                self.cleanup_workflow(&[], &[], Some(&staging_dir));
                return ExportOutcome::Failed(e.to_string());
            }
        };

        let mut batch_items = Vec::with_capacity(prepared.jobs.len());
        let mut staged_pairs = Vec::with_capacity(prepared.jobs.len());
        let mut staged_list = Vec::with_capacity(prepared.jobs.len());

        for (index, (job, final_dest)) in prepared.jobs.into_iter().zip(planned_paths).enumerate() {
            let tmp_path = Path::new(&staging_dir)
                .join(format!("job-{index}{ext}"))
                .to_string_lossy()
                .into_owned();
            staged_list.push(tmp_path.clone());
            staged_pairs.push(StagedFilePair {
                temporary: tmp_path.clone(),
                destination: final_dest,
            });
            batch_items.push(LayoutExportBatchItem {
                index,
                output_path: tmp_path,
                format: fmt_str.to_string(),
                maximum_file_bytes: norm.max_bytes,
                ppi: norm.settings.ppi,
                output_width: norm.settings.output_width,
                background_b: norm.background_b,
                background_g: norm.background_g,
                background_r: norm.background_r,
                transparent_background: is_png && norm.settings.transparent_background,
                bounds: job.bounds,
                pixels_per_unit: job.pixels_per_unit,
                photos: job
                    .photos
                    .into_iter()
                    .map(|p| LayoutExportPhotoItem {
                        source_path: p.source_path,
                        x: p.x,
                        y: p.y,
                        width: p.width,
                        height: p.height,
                        image_scale: p.image_scale,
                        image_offset_x: p.image_offset_x,
                        image_offset_y: p.image_offset_y,
                        rotation_degrees: p.rotation_degrees,
                    })
                    .collect(),
                watermark: prepared.watermark.clone(),
            });
        }

        let batch = match self.backend.call::<LayoutExportBatch>(
            &LayoutExportBatchRequest { items: batch_items },
            &CallControl::with_cancel(cancel.clone()),
        ) {
            Ok(b) => b,
            Err(BackendError::Cancelled { .. }) => {
                self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                return ExportOutcome::Cancelled;
            }
            Err(e) => {
                self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                return ExportOutcome::Failed(e.to_string());
            }
        };

        let mut total_bytes = 0u64;
        for item in batch.items {
            match item.into_outcome() {
                ItemOutcome::Done(data) => {
                    if is_png && norm.max_bytes > 0 && data.bytes as i64 > norm.max_bytes {
                        self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                        return ExportOutcome::PngExceedsLimit {
                            max_mb: norm.settings.maximum_file_size_megabytes,
                            actual_mb: data.bytes as f64 / (1024.0 * 1024.0),
                        };
                    }
                    total_bytes = total_bytes.saturating_add(data.bytes);
                }
                ItemOutcome::Cancelled => {
                    self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                    return ExportOutcome::Cancelled;
                }
                ItemOutcome::TimedOut => {
                    self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                    return ExportOutcome::Failed("拼图导出超时".into());
                }
                ItemOutcome::Failed(msg) => {
                    self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                    return ExportOutcome::Failed(msg);
                }
            }
        }

        let publish = self.backend.call::<PhotoLayoutWorkflowPublish>(
            &PhotoLayoutWorkflowPublishRequest {
                staged: staged_pairs,
            },
            &CallControl::with_cancel(cancel),
        );
        match publish {
            Ok(resp) => {
                self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                ExportOutcome::Done {
                    generated: resp.generated,
                    total_bytes,
                }
            }
            Err(BackendError::Cancelled { .. }) => {
                self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                ExportOutcome::Cancelled
            }
            Err(e) => {
                self.cleanup_workflow(&[], &staged_list, Some(&staging_dir));
                ExportOutcome::Failed(e.to_string())
            }
        }
    }

    fn cleanup_workflow(&self, generated: &[String], staged: &[String], staging_dir: Option<&str>) {
        let _ = self.backend.call::<PhotoLayoutWorkflowCleanup>(
            &PhotoLayoutWorkflowCleanupRequest {
                generated: generated.to_vec(),
                staged: staged.to_vec(),
                staging_directory: staging_dir.map(ToString::to_string),
            },
            &CallControl::new(),
        );
    }
}

pub fn split_by_orientation(photos: Vec<LayoutPhoto>) -> (Vec<LayoutPhoto>, Vec<LayoutPhoto>) {
    let mut landscape = Vec::new();
    let mut portrait = Vec::new();
    for photo in photos {
        if photo.pixel_height > photo.pixel_width {
            portrait.push(photo);
        } else {
            landscape.push(photo);
        }
    }
    (landscape, portrait)
}

fn import_plan_fallback(inputs: &[String], known: &[String]) -> Vec<String> {
    let mut out = Vec::new();
    let known_lc: Vec<String> = known.iter().map(|s| s.to_ascii_lowercase()).collect();
    let mut push_if_valid = |p: &Path| {
        let Some(ext) = p.extension().and_then(|e| e.to_str()) else {
            return;
        };
        let dotted = format!(".{}", ext.to_ascii_lowercase());
        if !SUPPORTED_PHOTO_EXTENSIONS.contains(&dotted.as_str()) {
            return;
        }
        let s = p.to_string_lossy().into_owned();
        let lc = s.to_ascii_lowercase();
        if !known_lc.contains(&lc) && !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&s)) {
            out.push(s);
        }
    };
    for raw in inputs {
        let p = Path::new(raw);
        if p.is_file() {
            push_if_valid(p);
        } else if p.is_dir()
            && let Ok(rd) = std::fs::read_dir(p)
        {
            for entry in rd.flatten() {
                if entry.path().is_file() {
                    push_if_valid(&entry.path());
                }
            }
        }
    }
    out.sort();
    out
}

fn compute_layout_fallback(photos: &mut [LayoutPhoto], layout: &LayoutModeState) -> LayoutBounds {
    let gap = layout.gap.max(0) as f64;
    match LayoutMode::from_i32(layout.mode) {
        LayoutMode::Horizontal => {
            let target_h = photos
                .iter()
                .map(|p| p.pixel_height.max(1) as f64)
                .fold(0.0f64, f64::max)
                .max(1000.0);
            let mut x = 0.0;
            for p in photos.iter_mut() {
                let ratio = p.pixel_width.max(1) as f64 / p.pixel_height.max(1) as f64;
                let w = target_h * ratio;
                p.x = x;
                p.y = 0.0;
                p.width = w;
                p.height = target_h;
                x += w + gap;
            }
            LayoutBounds {
                left: 0.0,
                top: 0.0,
                width: (x - gap).max(0.0),
                height: target_h,
            }
        }
        LayoutMode::Vertical => {
            let target_w = photos
                .iter()
                .map(|p| p.pixel_width.max(1) as f64)
                .fold(0.0f64, f64::max)
                .max(1000.0);
            let mut y = 0.0;
            for p in photos.iter_mut() {
                let ratio = p.pixel_height.max(1) as f64 / p.pixel_width.max(1) as f64;
                let h = target_w * ratio;
                p.x = 0.0;
                p.y = y;
                p.width = target_w;
                p.height = h;
                y += h + gap;
            }
            LayoutBounds {
                left: 0.0,
                top: 0.0,
                width: target_w,
                height: (y - gap).max(0.0),
            }
        }
        LayoutMode::Grid | LayoutMode::Justified => {
            let count = photos.len().max(1);
            let cols = if layout.columns > 0 {
                layout.columns as usize
            } else {
                (count as f64).sqrt().ceil() as usize
            }
            .max(1);
            let cell = 1000.0;
            let mut max_x = 0.0f64;
            let mut max_y = 0.0f64;
            for (i, p) in photos.iter_mut().enumerate() {
                let r = i / cols;
                let c = i % cols;
                p.x = c as f64 * (cell + gap);
                p.y = r as f64 * (cell + gap);
                p.width = cell;
                p.height = cell;
                max_x = max_x.max(p.x + p.width);
                max_y = max_y.max(p.y + p.height);
            }
            LayoutBounds {
                left: 0.0,
                top: 0.0,
                width: max_x,
                height: max_y,
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn split_orientation_puts_square_into_landscape() {
        let items = vec![
            LayoutPhoto {
                id: "1".into(),
                pixel_width: 1920,
                pixel_height: 1080,
                ..Default::default()
            },
            LayoutPhoto {
                id: "2".into(),
                pixel_width: 1080,
                pixel_height: 1080,
                ..Default::default()
            },
            LayoutPhoto {
                id: "3".into(),
                pixel_width: 1080,
                pixel_height: 1920,
                ..Default::default()
            },
        ];
        let (land, port) = split_by_orientation(items);
        assert_eq!(land.len(), 2);
        assert_eq!(port.len(), 1);
        assert_eq!(port[0].id, "3");
    }
}
