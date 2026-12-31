use crate::photo_layout::DecodedPreview;
use crate::settings_service::{SettingsDocument, SettingsService};
use mt_backend::{Backend, BackendError, BackendExt as _, CallControl, CancelToken};
use mt_contract::batch::{Batch, ItemOutcome};
use mt_contract::photo_layout::{
    ThumbnailImageBatch, ThumbnailImageBatchItem, ThumbnailImageBatchRequest,
};
use mt_contract::watermark::{
    LocalPlacementState, PhotoWatermarkCleanupRequest, PhotoWatermarkDestinationRequest,
    PhotoWatermarkExportPlanRequest, PhotoWatermarkImportBeginRequest,
    PhotoWatermarkImportCleanupRequest, PhotoWatermarkImportCommitRequest,
    PhotoWatermarkLayoutCalculate, PhotoWatermarkLayoutCalculateRequest, PhotoWatermarkLayoutDrag,
    PhotoWatermarkLayoutDragRequest, PhotoWatermarkOptionsNormalize, PhotoWatermarkOptionsRequest,
    PhotoWatermarkOutputCleanup, PhotoWatermarkOutputDestination, PhotoWatermarkOutputExpand,
    PhotoWatermarkOutputExpandRequest, PhotoWatermarkOutputExportPlan,
    PhotoWatermarkOutputPublishPlanned, PhotoWatermarkPresetCachePlan,
    PhotoWatermarkPresetCachePlanRequest, PhotoWatermarkPresetFilePath,
    PhotoWatermarkPresetFilePathRequest, PhotoWatermarkPresetImportBegin,
    PhotoWatermarkPresetImportCleanup, PhotoWatermarkPresetImportCommit, PhotoWatermarkPresetReady,
    PhotoWatermarkPresetRemoveCache, PhotoWatermarkPresetSlotSelected,
    PhotoWatermarkPublishPlannedRequest, PhotoWatermarkRemoveCacheRequest,
    PhotoWatermarkSlotSelectedRequest, WatermarkOptionsState, WatermarkPresetState,
    WatermarkQueueItemState, WatermarkRect, WatermarkRenderBatch, WatermarkRenderBatchRequest,
    WatermarkSlotState,
};
use mt_platform::PlatformBundle;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::path::Path;
use std::sync::Arc;

// ABI 2 中单项失败会令整个信封失败，逐项结果仍在 partial 里。取消和超时仍按整批处理。
fn recover_batch<T: serde::de::DeserializeOwned>(
    err: BackendError,
) -> Result<Batch<T>, BackendError> {
    match err {
        BackendError::Failed {
            partial: Some(payload),
            ..
        } => serde_json::from_value(payload)
            .map_err(|e| BackendError::Protocol(format!("水印批次结果无效：{e}"))),
        other => Err(other),
    }
}

#[derive(Debug, Clone)]
pub struct ProbedWatermarkImage {
    pub source_path: String,
    pub source_root: Option<String>,
    pub width: i32,
    pub height: i32,
}

#[derive(Debug, Clone)]
pub struct WatermarkBatchExportSummary {
    pub succeeded: usize,
    pub skipped: usize,
    pub failed: usize,
    pub cancelled: bool,
    pub outputs: Vec<(String, String)>,
    pub failures: Vec<(String, String)>,
}

pub struct WatermarkService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
}

impl WatermarkService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        Self { backend, platform }
    }

    pub fn base_root(&self) -> String {
        self.platform
            .paths
            .watermarks_dir()
            .to_string_lossy()
            .into_owned()
    }

    /// 从 `SettingsDocument` 的 PascalCase `"Watermark"` 节点解码为后端 camelCase 结构并规范化。
    pub fn load_options(&self, doc: &SettingsDocument) -> WatermarkOptionsState {
        let parsed = doc
            .raw()
            .get("Watermark")
            .map(pascal_to_options)
            .unwrap_or_default();
        self.backend
            .call::<PhotoWatermarkOptionsNormalize>(
                &PhotoWatermarkOptionsRequest {
                    options: parsed.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| r.options)
            .unwrap_or(parsed)
    }

    /// 将水印配置转为 PascalCase 写入 `settings.json`（不落盘 `PendingPath`）。
    pub fn save_options(
        &self,
        settings: &SettingsService,
        options: &WatermarkOptionsState,
    ) -> Result<(), String> {
        let mut doc = settings.snapshot();
        if let Some(obj) = doc.raw_mut().as_object_mut() {
            update_options(obj.entry("Watermark").or_insert(Value::Null), options);
        }
        settings.commit(doc).map(|_| ())
    }

    pub fn slot_file_path(&self, preset: &WatermarkPresetState, portrait: bool) -> String {
        self.backend
            .call::<PhotoWatermarkPresetFilePath>(
                &PhotoWatermarkPresetFilePathRequest {
                    preset: preset.clone(),
                    portrait,
                    base_root: self.base_root(),
                },
                &CallControl::new(),
            )
            .map(|r| r.path)
            .unwrap_or_else(|_| {
                let slot = if portrait {
                    &preset.portrait_slot
                } else {
                    &preset.landscape_slot
                };
                if let Some(p) = &slot.pending_path
                    && !p.is_empty()
                {
                    return p.clone();
                }
                if slot.cached_file_name.is_empty() || preset.id.is_empty() {
                    return String::new();
                }
                let guid32 = preset.id.replace('-', "");
                self.platform
                    .paths
                    .watermarks_dir()
                    .join(guid32)
                    .join(&slot.cached_file_name)
                    .to_string_lossy()
                    .into_owned()
            })
    }

    pub fn is_slot_ready(&self, preset: &WatermarkPresetState, portrait: bool) -> bool {
        self.backend
            .call::<PhotoWatermarkPresetReady>(
                &PhotoWatermarkPresetFilePathRequest {
                    preset: preset.clone(),
                    portrait,
                    base_root: self.base_root(),
                },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or_else(|_| {
                let p = self.slot_file_path(preset, portrait);
                !p.is_empty() && Path::new(&p).is_file()
            })
    }

    /// 校验透明 PNG 并生成选中的水印槽位状态（强校验透明通道有效）。
    pub fn select_watermark_png(
        &self,
        current_slot: &WatermarkSlotState,
        png_path: &str,
    ) -> Result<WatermarkSlotState, String> {
        if !png_path.to_ascii_lowercase().ends_with(".png") {
            return Err("仅支持透明 PNG 格式水印图片".to_string());
        }
        let (w, h) = match self.backend.call::<ThumbnailImageBatch>(
            &ThumbnailImageBatchRequest {
                max_edge: None,
                items: vec![ThumbnailImageBatchItem {
                    index: 0,
                    input_path: png_path.to_string(),
                    mode: "validatePng".to_string(),
                    output_path: None,
                    max_edge: None,
                }],
            },
            &CallControl::new(),
        ) {
            Ok(batch) => match batch.items.into_iter().next().map(|i| i.into_outcome()) {
                Some(ItemOutcome::Done(d)) => (d.oriented_width as i32, d.oriented_height as i32),
                Some(ItemOutcome::Failed(err)) => return Err(err),
                _ => return Err("水印 PNG 校验失败".to_string()),
            },
            Err(BackendError::Failed { partial: None, .. }) => {
                // 未提供缩略图操作的后端也必须检查透明度和可见性。
                let image = image::open(png_path)
                    .map_err(|e| format!("读取 PNG 失败：{e}"))?
                    .into_rgba8();
                if image.pixels().all(|p| p[3] == 255) {
                    return Err("水印必须是带透明区域的 PNG。".into());
                }
                if image.pixels().all(|p| p[3] == 0) {
                    return Err("水印完全透明，请选择可见的 PNG。".into());
                }
                (image.width() as i32, image.height() as i32)
            }
            Err(err) => return Err(err.to_string()),
        };

        let next = self
            .backend
            .call::<PhotoWatermarkPresetSlotSelected>(
                &PhotoWatermarkSlotSelectedRequest {
                    slot: current_slot.clone(),
                    path: png_path.to_string(),
                    width: w,
                    height: h,
                },
                &CallControl::new(),
            )
            .map(|r| r.slot)
            .unwrap_or_else(|_| {
                let mut s = current_slot.clone();
                s.pending_path = Some(png_path.to_string());
                s.cached_file_name.clear();
                s.original_file_name = Path::new(png_path)
                    .file_name()
                    .and_then(|n| n.to_str())
                    .unwrap_or("watermark.png")
                    .to_string();
                s.width = w;
                s.height = h;
                s
            });
        Ok(next)
    }

    /// 缓存并提交水印预设（要求横竖双槽均已就绪）。
    pub fn save_preset(
        &self,
        draft: &WatermarkPresetState,
        name: &str,
    ) -> Result<WatermarkPresetState, String> {
        let base_root = self.base_root();
        let plan = self
            .backend
            .call::<PhotoWatermarkPresetCachePlan>(
                &PhotoWatermarkPresetCachePlanRequest {
                    draft: draft.clone(),
                    name: name.trim().to_string(),
                    base_root: base_root.clone(),
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("校验并规划水印预设失败：{e}"))?;

        let mut saved = plan.saved;
        let import_one = |src: &str, pid: &str| -> Result<String, String> {
            let begin = self
                .backend
                .call::<PhotoWatermarkPresetImportBegin>(
                    &PhotoWatermarkImportBeginRequest {
                        preset_id: pid.to_string(),
                        base_root: base_root.clone(),
                        source_path: src.to_string(),
                    },
                    &CallControl::new(),
                )
                .map_err(|e| format!("拷贝水印缓存失败：{e}"))?;
            if let Err(e) = self.backend.call::<PhotoWatermarkPresetImportCommit>(
                &PhotoWatermarkImportCommitRequest {
                    temporary: begin.temporary.clone(),
                    destination: begin.destination,
                },
                &CallControl::new(),
            ) {
                let _ = self.backend.call::<PhotoWatermarkPresetImportCleanup>(
                    &PhotoWatermarkImportCleanupRequest {
                        temporary: begin.temporary,
                    },
                    &CallControl::new(),
                );
                return Err(format!("提交水印缓存失败：{e}"));
            }
            Ok(begin.name)
        };

        if !plan.landscape_path.is_empty() {
            let cached = import_one(&plan.landscape_path, &saved.id)?;
            saved.landscape_slot.cached_file_name = cached;
            saved.landscape_slot.pending_path = None;
        }
        if !plan.portrait_path.is_empty() {
            let cached = import_one(&plan.portrait_path, &saved.id)?;
            saved.portrait_slot.cached_file_name = cached;
            saved.portrait_slot.pending_path = None;
        }
        Ok(saved)
    }

    pub fn remove_preset_cache(&self, preset: &WatermarkPresetState) {
        let _ = self.backend.call::<PhotoWatermarkPresetRemoveCache>(
            &PhotoWatermarkRemoveCacheRequest {
                preset: preset.clone(),
                base_root: self.base_root(),
            },
            &CallControl::new(),
        );
    }

    pub fn expand_and_probe_images(
        &self,
        inputs: &[String],
    ) -> Result<Vec<ProbedWatermarkImage>, String> {
        let expanded = self
            .backend
            .call::<PhotoWatermarkOutputExpand>(
                &PhotoWatermarkOutputExpandRequest {
                    inputs: inputs.to_vec(),
                },
                &CallControl::new(),
            )
            .map(|r| r.entries)
            .unwrap_or_else(|_| {
                inputs
                    .iter()
                    .filter(|p| Path::new(p).is_file())
                    .map(|p| mt_contract::watermark::WatermarkExpandedEntry {
                        path: p.clone(),
                        root: None,
                    })
                    .collect()
            });
        if expanded.is_empty() {
            return Ok(Vec::new());
        }

        let probe_items: Vec<ThumbnailImageBatchItem> = expanded
            .iter()
            .enumerate()
            .map(|(i, e)| ThumbnailImageBatchItem {
                index: i,
                input_path: e.path.clone(),
                mode: "probe".to_string(),
                output_path: None,
                max_edge: None,
            })
            .collect();

        let mut out = Vec::new();
        if let Ok(batch) = self
            .backend
            .call::<ThumbnailImageBatch>(
                &ThumbnailImageBatchRequest {
                    max_edge: None,
                    items: probe_items,
                },
                &CallControl::new(),
            )
            .or_else(recover_batch)
        {
            for item in batch.items {
                if let Some(entry) = expanded.get(item.index)
                    && let ItemOutcome::Done(d) = item.into_outcome()
                    && d.oriented_width > 0
                    && d.oriented_height > 0
                {
                    out.push(ProbedWatermarkImage {
                        source_path: entry.path.clone(),
                        source_root: entry.root.clone(),
                        width: d.oriented_width as i32,
                        height: d.oriented_height as i32,
                    });
                }
            }
        } else {
            for entry in expanded {
                if let Ok((w, h)) = image::image_dimensions(&entry.path)
                    && w > 0
                    && h > 0
                {
                    out.push(ProbedWatermarkImage {
                        source_path: entry.path,
                        source_root: entry.root,
                        width: w as i32,
                        height: h as i32,
                    });
                }
            }
        }
        Ok(out)
    }

    pub fn calculate_rect(
        &self,
        item: &WatermarkQueueItemState,
        preset: &WatermarkPresetState,
    ) -> WatermarkRect {
        self.backend
            .call::<PhotoWatermarkLayoutCalculate>(
                &PhotoWatermarkLayoutCalculateRequest {
                    item: item.clone(),
                    preset: preset.clone(),
                },
                &CallControl::new(),
            )
            .unwrap_or(WatermarkRect {
                x: 0,
                y: 0,
                width: item.display_width,
                height: item.display_height,
            })
    }

    pub fn drag_placement(
        &self,
        placement: &LocalPlacementState,
        dx: f64,
        dy: f64,
        view_w: f64,
        view_h: f64,
    ) -> LocalPlacementState {
        self.backend
            .call::<PhotoWatermarkLayoutDrag>(
                &PhotoWatermarkLayoutDragRequest {
                    placement: placement.clone(),
                    delta_x: dx,
                    delta_y: dy,
                    view_width: view_w,
                    view_height: view_h,
                },
                &CallControl::new(),
            )
            .map(|r| r.placement)
            .unwrap_or_else(|_| {
                let mut next = placement.clone();
                if view_w > 1.0 {
                    next.offset_x_percent =
                        (next.offset_x_percent + (dx / view_w) * 100.0).clamp(-100.0, 100.0);
                }
                if view_h > 1.0 {
                    next.offset_y_percent =
                        (next.offset_y_percent + (dy / view_h) * 100.0).clamp(-100.0, 100.0);
                }
                next
            })
    }

    pub fn resolve_destination(
        &self,
        item: &WatermarkQueueItemState,
        options: &WatermarkOptionsState,
    ) -> String {
        if item.override_mode == 3 {
            return "跳过".to_string();
        }
        self.backend
            .call::<PhotoWatermarkOutputDestination>(
                &PhotoWatermarkDestinationRequest {
                    item: item.clone(),
                    options: options.clone(),
                    test_root: self
                        .platform
                        .paths
                        .test_root
                        .as_ref()
                        .map(|p| p.to_string_lossy().into_owned()),
                },
                &CallControl::new(),
            )
            .map(|r| r.path)
            .unwrap_or_default()
    }

    /// 解码预览图或透明水印 PNG 到预乘 BGRA8（供 GPUI `RenderImage`）。
    pub fn decode_preview_bgra(path: &str, max_edge: u32) -> Option<DecodedPreview> {
        let img = image::open(path).ok()?;
        let resized = if img.width().max(img.height()) > max_edge {
            img.thumbnail(max_edge, max_edge)
        } else {
            img
        };
        let mut rgba = resized.to_rgba8();
        let (w, h) = rgba.dimensions();
        for px in rgba.as_mut().as_chunks_mut::<4>().0 {
            let r = px[0];
            let g = px[1];
            let b = px[2];
            let a = px[3];
            if a == 255 {
                px[0] = b;
                px[1] = g;
                px[2] = r;
            } else {
                let af = a as u16;
                px[0] = ((b as u16 * af + 127) / 255) as u8;
                px[1] = ((g as u16 * af + 127) / 255) as u8;
                px[2] = ((r as u16 * af + 127) / 255) as u8;
            }
        }
        Some(DecodedPreview {
            width: w,
            height: h,
            bgra: rgba.into_raw(),
        })
    }

    /// 完整原子批量加水印导出工作流：export-plan -> watermark.render.batch -> publish-planned -> cleanup。
    pub fn run_export_batch(
        &self,
        items: &[WatermarkQueueItemState],
        options: &WatermarkOptionsState,
        cancel: CancelToken,
    ) -> Result<WatermarkBatchExportSummary, String> {
        let skipped = items.iter().filter(|i| i.override_mode == 3).count();
        let plan = self
            .backend
            .call::<PhotoWatermarkOutputExportPlan>(
                &PhotoWatermarkExportPlanRequest {
                    items: items.to_vec(),
                    options: options.clone(),
                    base_root: self.base_root(),
                    test_root: self
                        .platform
                        .paths
                        .test_root
                        .as_ref()
                        .map(|p| p.to_string_lossy().into_owned()),
                    batch: true,
                    max_degree_of_parallelism: None,
                },
                &CallControl::with_cancel(cancel.clone()),
            )
            .map_err(|e| format!("规划批量水印导出失败：{e}"))?;

        let temp_files: Vec<String> = plan.pending.iter().map(|p| p.temporary.clone()).collect();
        let staging_dirs = plan.staging_directories.clone();
        let cleanup = || {
            let _ = self.backend.call::<PhotoWatermarkOutputCleanup>(
                &PhotoWatermarkCleanupRequest {
                    files: temp_files.clone(),
                    directories: staging_dirs.clone(),
                },
                &CallControl::new(),
            );
        };

        if plan.request.is_empty() {
            cleanup();
            return Ok(WatermarkBatchExportSummary {
                succeeded: 0,
                skipped,
                failed: 0,
                cancelled: false,
                outputs: Vec::new(),
                failures: Vec::new(),
            });
        }

        let batch = match self
            .backend
            .call::<WatermarkRenderBatch>(
                &WatermarkRenderBatchRequest {
                    items: plan.request,
                },
                &CallControl::with_cancel(cancel),
            )
            .or_else(recover_batch)
        {
            Ok(b) => b,
            Err(mt_backend::BackendError::Cancelled { .. }) => {
                cleanup();
                return Ok(WatermarkBatchExportSummary {
                    succeeded: 0,
                    skipped,
                    failed: 0,
                    cancelled: true,
                    outputs: Vec::new(),
                    failures: Vec::new(),
                });
            }
            Err(e) => {
                cleanup();
                return Err(format!("渲染水印失败：{e}"));
            }
        };

        let mut ok_indices = Vec::new();
        let mut failures = Vec::new();
        let mut cancelled = false;
        for b_item in batch.items {
            let b_idx = b_item.index;
            let src = plan
                .pending
                .get(b_idx)
                .map(|p| p.source_path.clone())
                .unwrap_or_default();
            match b_item.into_outcome() {
                ItemOutcome::Done(_) => ok_indices.push(b_idx),
                ItemOutcome::Cancelled => cancelled = true,
                ItemOutcome::TimedOut => failures.push((src, "水印渲染超时".to_string())),
                ItemOutcome::Failed(err) => failures.push((src, err)),
            }
        }
        if cancelled {
            cleanup();
            return Ok(WatermarkBatchExportSummary {
                succeeded: 0,
                skipped,
                failed: failures.len(),
                cancelled: true,
                outputs: Vec::new(),
                failures,
            });
        }

        let mut outputs = Vec::new();
        if !ok_indices.is_empty() {
            let pub_resp = self
                .backend
                .call::<PhotoWatermarkOutputPublishPlanned>(
                    &PhotoWatermarkPublishPlannedRequest {
                        pending: plan.pending,
                        successful_indices: ok_indices,
                    },
                    &CallControl::new(),
                )
                .inspect_err(|_| cleanup())
                .map_err(|e| format!("发布水印成品失败：{e}"))?;
            for o in pub_resp.outputs {
                outputs.push((o.source_path, o.path));
            }
            for f in pub_resp.failures {
                failures.push((f.source_path, f.error));
            }
        }
        cleanup();
        Ok(WatermarkBatchExportSummary {
            succeeded: outputs.len(),
            skipped,
            failed: failures.len(),
            cancelled: false,
            outputs,
            failures,
        })
    }
}

fn pascal_to_placement(v: &Value) -> LocalPlacementState {
    LocalPlacementState {
        anchor: v.get("Anchor").and_then(|x| x.as_i64()).unwrap_or(8) as i32,
        scale_percent: v
            .get("ScalePercent")
            .and_then(|x| x.as_f64())
            .unwrap_or(20.0),
        margin_percent: v
            .get("MarginPercent")
            .and_then(|x| x.as_f64())
            .unwrap_or(3.0),
        offset_x_percent: v
            .get("OffsetXPercent")
            .and_then(|x| x.as_f64())
            .unwrap_or(0.0),
        offset_y_percent: v
            .get("OffsetYPercent")
            .and_then(|x| x.as_f64())
            .unwrap_or(0.0),
    }
}

fn pascal_to_slot(v: &Value) -> WatermarkSlotState {
    WatermarkSlotState {
        pending_path: None,
        cached_file_name: v
            .get("CachedFileName")
            .and_then(|x| x.as_str())
            .unwrap_or_default()
            .to_string(),
        original_file_name: v
            .get("OriginalFileName")
            .and_then(|x| x.as_str())
            .unwrap_or_default()
            .to_string(),
        width: v.get("Width").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
        height: v.get("Height").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
        local_placement: v
            .get("LocalPlacement")
            .map(pascal_to_placement)
            .unwrap_or_default(),
    }
}

fn pascal_to_options(v: &Value) -> WatermarkOptionsState {
    let presets = v
        .get("Presets")
        .and_then(|x| x.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|p| {
                    if p.is_null() {
                        return None;
                    }
                    Some(WatermarkPresetState {
                        id: p
                            .get("Id")
                            .and_then(|x| x.as_str())
                            .unwrap_or_default()
                            .to_string(),
                        name: p
                            .get("Name")
                            .and_then(|x| x.as_str())
                            .unwrap_or("默认水印")
                            .to_string(),
                        overlay_mode: p.get("OverlayMode").and_then(|x| x.as_i64()).unwrap_or(0)
                            as i32,
                        full_frame_fit: p.get("FullFrameFit").and_then(|x| x.as_i64()).unwrap_or(0)
                            as i32,
                        opacity: p.get("Opacity").and_then(|x| x.as_f64()).unwrap_or(1.0),
                        landscape_slot: p
                            .get("LandscapeSlot")
                            .map(pascal_to_slot)
                            .unwrap_or_default(),
                        portrait_slot: p
                            .get("PortraitSlot")
                            .map(pascal_to_slot)
                            .unwrap_or_default(),
                    })
                })
                .collect()
        })
        .unwrap_or_default();

    WatermarkOptionsState {
        active_preset_id: v
            .get("ActivePresetId")
            .and_then(|x| x.as_str())
            .unwrap_or_default()
            .to_string(),
        presets,
        use_custom_output_directory: v
            .get("UseCustomOutputDirectory")
            .and_then(|x| x.as_bool())
            .unwrap_or(false),
        custom_output_directory: v
            .get("CustomOutputDirectory")
            .and_then(|x| x.as_str())
            .unwrap_or_default()
            .to_string(),
        output_format: v.get("OutputFormat").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
        jpeg_quality: v.get("JpegQuality").and_then(|x| x.as_i64()).unwrap_or(95) as i32,
        keep_metadata: v
            .get("KeepMetadata")
            .and_then(|x| x.as_bool())
            .unwrap_or(true),
        open_output_after_export: v
            .get("OpenOutputAfterExport")
            .and_then(|x| x.as_bool())
            .unwrap_or(true),
    }
}

fn slot_to_pascal(s: &WatermarkSlotState) -> Value {
    json!({
        "CachedFileName": s.cached_file_name,
        "OriginalFileName": s.original_file_name,
        "Width": s.width,
        "Height": s.height,
        "LocalPlacement": {
            "Anchor": s.local_placement.anchor,
            "ScalePercent": s.local_placement.scale_percent,
            "MarginPercent": s.local_placement.margin_percent,
            "OffsetXPercent": s.local_placement.offset_x_percent,
            "OffsetYPercent": s.local_placement.offset_y_percent,
        }
    })
}

fn update_fields(current: &mut Value, fields: Value) {
    match (current, fields) {
        (Value::Object(object), Value::Object(updates)) => {
            for (key, value) in updates {
                update_fields(object.entry(key).or_insert(Value::Null), value);
            }
        }
        (target, value) => *target = value,
    }
}

fn update_options(current: &mut Value, opt: &WatermarkOptionsState) {
    // 只继承同一 Id 的扩展字段。列表顺序和成员完全由当前编辑结果决定。
    let mut previous = HashMap::new();
    if let Some(Value::Array(presets)) = current.get_mut("Presets") {
        for preset in presets.drain(..) {
            if let Some(id) = preset["Id"].as_str().filter(|id| !id.is_empty()) {
                previous.insert(id.to_ascii_lowercase(), preset);
            }
        }
    }
    let presets: Vec<Value> = opt
        .presets
        .iter()
        .map(|p| {
            let mut preset = previous
                .remove(&p.id.to_ascii_lowercase())
                .unwrap_or_default();
            for key in ["LandscapeSlot", "PortraitSlot"] {
                if let Some(Value::Object(slot)) = preset.get_mut(key) {
                    slot.remove("PendingPath");
                }
            }
            update_fields(
                &mut preset,
                json!({
                    "Id": p.id,
                    "Name": p.name,
                    "OverlayMode": p.overlay_mode,
                    "FullFrameFit": p.full_frame_fit,
                    "Opacity": p.opacity,
                    "LandscapeSlot": slot_to_pascal(&p.landscape_slot),
                    "PortraitSlot": slot_to_pascal(&p.portrait_slot),
                }),
            );
            preset
        })
        .collect();
    update_fields(
        current,
        json!({
            "ActivePresetId": opt.active_preset_id,
            "Presets": presets,
            "UseCustomOutputDirectory": opt.use_custom_output_directory,
            "CustomOutputDirectory": opt.custom_output_directory,
            "OutputFormat": opt.output_format,
            "JpegQuality": opt.jpeg_quality,
            "KeepMetadata": opt.keep_metadata,
            "OpenOutputAfterExport": opt.open_output_after_export,
        }),
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use mt_backend::FakeBackend;
    use mt_contract::ops::names;

    #[test]
    fn watermark_save_preserves_extensions_by_id_and_drops_deleted_presets() {
        let backend = Arc::new(FakeBackend::new());
        backend.on(names::SETTINGS_STORE_COMMIT, |request| {
            Ok(json!({"json": request["candidateJson"]}))
        });
        let platform =
            PlatformBundle::fake(std::env::temp_dir().join(uuid::Uuid::new_v4().to_string()));
        let settings = SettingsService::new(backend.clone(), platform.clone());
        let service = WatermarkService::new(backend, platform);
        let mut doc = settings.snapshot();
        doc.raw_mut()["Watermark"] = json!({
            "Future": {"values": [1,2]},
            "Presets": [
                {"Id": "a", "Extra": "first"},
                {"Id": "b", "Extra": "deleted"},
                {"Id": "C", "Extra": "third",
                 "LandscapeSlot": {"PendingPath": "stale", "FutureSlot": true},
                 "PortraitSlot": {"LocalPlacement": {"FutureAnchor": 42}}}
            ]
        });
        let loaded = settings.commit(doc).expect("写入旧版配置");
        let mut options = service.load_options(&loaded);
        options.presets.remove(1);
        options.presets.reverse();
        options.presets[0].id = "c".into();
        options.presets[0].portrait_slot.local_placement.anchor = 2;
        options.presets.push(WatermarkPresetState {
            id: "d".into(),
            ..Default::default()
        });
        service.save_options(&settings, &options).expect("保存预设");
        let saved = settings.snapshot();
        let watermark = &saved.raw()["Watermark"];
        assert_eq!(watermark["Future"]["values"], json!([1, 2]));
        let presets = watermark["Presets"].as_array().expect("预设列表");
        assert_eq!(presets.len(), 3);
        assert_eq!(presets[0]["Extra"], "third");
        assert_eq!(presets[0]["LandscapeSlot"]["FutureSlot"], true);
        assert!(presets[0]["LandscapeSlot"].get("PendingPath").is_none());
        let placement = &presets[0]["PortraitSlot"]["LocalPlacement"];
        assert_eq!(placement["FutureAnchor"], 42);
        assert_eq!(placement["Anchor"], 2);
        assert_eq!(presets[1]["Extra"], "first");
        assert_eq!(presets[2]["Id"], "d");
        assert!(presets[2].get("Extra").is_none());
        assert!(presets.iter().all(|p| p["Id"] != "b"));
    }
}
