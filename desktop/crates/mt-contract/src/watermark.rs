use crate::Operation;
use crate::batch::Batch;
use crate::ops::names;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::Value;

fn de_f64<'de, D: Deserializer<'de>>(d: D) -> Result<f64, D::Error> {
    let v = Value::deserialize(d)?;
    match v {
        Value::Number(n) => Ok(n.as_f64().unwrap_or(0.0)),
        Value::String(s) => {
            let t = s.trim();
            if t.eq_ignore_ascii_case("nan") {
                Ok(0.0)
            } else {
                Ok(t.parse::<f64>().unwrap_or(0.0))
            }
        }
        _ => Ok(0.0),
    }
}

fn default_anchor() -> i32 {
    8
}
fn default_scale_percent() -> f64 {
    20.0
}
fn default_margin_percent() -> f64 {
    3.0
}
fn default_opacity() -> f64 {
    1.0
}
fn default_jpeg_quality() -> i32 {
    95
}
fn default_preset_name() -> String {
    "默认水印".to_string()
}

/// 局部水印定位参数（行优先 3x3 锚点 `0..=8`，默认 `8` = 右下）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct LocalPlacementState {
    #[serde(default = "default_anchor")]
    pub anchor: i32,
    #[serde(default = "default_scale_percent", deserialize_with = "de_f64")]
    pub scale_percent: f64,
    #[serde(default = "default_margin_percent", deserialize_with = "de_f64")]
    pub margin_percent: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub offset_x_percent: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub offset_y_percent: f64,
}

impl Default for LocalPlacementState {
    fn default() -> Self {
        Self {
            anchor: 8,
            scale_percent: 20.0,
            margin_percent: 3.0,
            offset_x_percent: 0.0,
            offset_y_percent: 0.0,
        }
    }
}

/// 单个方向水印槽（横版或竖版透明 PNG）。
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkSlotState {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_path: Option<String>,
    #[serde(default)]
    pub cached_file_name: String,
    #[serde(default)]
    pub original_file_name: String,
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default)]
    pub local_placement: LocalPlacementState,
}

/// 单套水印预设（`overlay_mode`: 0=全画幅贴合, 1=局部小 Logo；`full_frame_fit`: 0=等比居中, 1=铺满裁切）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkPresetState {
    #[serde(default)]
    pub id: String,
    #[serde(default = "default_preset_name")]
    pub name: String,
    #[serde(default)]
    pub overlay_mode: i32,
    #[serde(default)]
    pub full_frame_fit: i32,
    #[serde(default = "default_opacity", deserialize_with = "de_f64")]
    pub opacity: f64,
    #[serde(default)]
    pub landscape_slot: WatermarkSlotState,
    #[serde(default)]
    pub portrait_slot: WatermarkSlotState,
}

impl Default for WatermarkPresetState {
    fn default() -> Self {
        Self {
            id: String::new(),
            name: default_preset_name(),
            overlay_mode: 0,
            full_frame_fit: 0,
            opacity: 1.0,
            landscape_slot: WatermarkSlotState::default(),
            portrait_slot: WatermarkSlotState::default(),
        }
    }
}

/// 批量水印配置（`output_format`: 0=跟随原图, 1=JPG, 2=PNG）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkOptionsState {
    #[serde(default)]
    pub active_preset_id: String,
    #[serde(default)]
    pub presets: Vec<WatermarkPresetState>,
    #[serde(default)]
    pub use_custom_output_directory: bool,
    #[serde(default)]
    pub custom_output_directory: String,
    #[serde(default)]
    pub output_format: i32,
    #[serde(default = "default_jpeg_quality")]
    pub jpeg_quality: i32,
    #[serde(default)]
    pub keep_metadata: bool,
    #[serde(default)]
    pub open_output_after_export: bool,
}

impl Default for WatermarkOptionsState {
    fn default() -> Self {
        Self {
            active_preset_id: String::new(),
            presets: Vec::new(),
            use_custom_output_directory: false,
            custom_output_directory: String::new(),
            output_format: 0,
            jpeg_quality: 95,
            keep_metadata: true,
            open_output_after_export: true,
        }
    }
}

/// 水印队列项（`override_mode`: 0=自动, 1=横版, 2=竖版, 3=跳过）。
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkQueueItemState {
    pub source_path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source_root: Option<String>,
    pub display_width: i32,
    pub display_height: i32,
    pub override_mode: i32,
    #[serde(default)]
    pub status: String,
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkRect {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

pub struct PhotoWatermarkLayoutCalculate;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkLayoutCalculateRequest {
    pub item: WatermarkQueueItemState,
    pub preset: WatermarkPresetState,
}

impl Operation for PhotoWatermarkLayoutCalculate {
    const NAME: &'static str = names::PHOTO_WATERMARK_LAYOUT_CALCULATE;
    type Request = PhotoWatermarkLayoutCalculateRequest;
    type Response = WatermarkRect;
}

pub struct PhotoWatermarkLayoutDrag;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkLayoutDragRequest {
    pub placement: LocalPlacementState,
    pub delta_x: f64,
    pub delta_y: f64,
    pub view_width: f64,
    pub view_height: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPlacementResponse {
    pub placement: LocalPlacementState,
}

impl Operation for PhotoWatermarkLayoutDrag {
    const NAME: &'static str = names::PHOTO_WATERMARK_LAYOUT_DRAG;
    type Request = PhotoWatermarkLayoutDragRequest;
    type Response = PhotoWatermarkPlacementResponse;
}

pub struct PhotoWatermarkOptionsNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkOptionsRequest {
    pub options: WatermarkOptionsState,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkOptionsResponse {
    pub options: WatermarkOptionsState,
}

impl Operation for PhotoWatermarkOptionsNormalize {
    const NAME: &'static str = names::PHOTO_WATERMARK_OPTIONS_NORMALIZE;
    type Request = PhotoWatermarkOptionsRequest;
    type Response = PhotoWatermarkOptionsResponse;
}

pub struct PhotoWatermarkPresetFilePath;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPresetFilePathRequest {
    pub preset: WatermarkPresetState,
    pub portrait: bool,
    pub base_root: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPathResponse {
    #[serde(default)]
    pub path: String,
}

impl Operation for PhotoWatermarkPresetFilePath {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_FILE_PATH;
    type Request = PhotoWatermarkPresetFilePathRequest;
    type Response = PhotoWatermarkPathResponse;
}

pub struct PhotoWatermarkPresetReady;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkBoolResponse {
    pub value: bool,
}

impl Operation for PhotoWatermarkPresetReady {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_READY;
    type Request = PhotoWatermarkPresetFilePathRequest;
    type Response = PhotoWatermarkBoolResponse;
}

pub struct PhotoWatermarkPresetSlotSelected;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkSlotSelectedRequest {
    pub slot: WatermarkSlotState,
    pub path: String,
    pub width: i32,
    pub height: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkSlotResponse {
    pub slot: WatermarkSlotState,
}

impl Operation for PhotoWatermarkPresetSlotSelected {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_SLOT_SELECTED;
    type Request = PhotoWatermarkSlotSelectedRequest;
    type Response = PhotoWatermarkSlotResponse;
}

pub struct PhotoWatermarkPresetCachePlan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPresetCachePlanRequest {
    pub draft: WatermarkPresetState,
    pub name: String,
    pub base_root: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPresetCachePlanResponse {
    pub saved: WatermarkPresetState,
    pub landscape_path: String,
    pub portrait_path: String,
}

impl Operation for PhotoWatermarkPresetCachePlan {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_CACHE_PLAN;
    type Request = PhotoWatermarkPresetCachePlanRequest;
    type Response = PhotoWatermarkPresetCachePlanResponse;
}

pub struct PhotoWatermarkPresetImportBegin;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkImportBeginRequest {
    pub preset_id: String,
    pub base_root: String,
    pub source_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkImportBeginResponse {
    pub name: String,
    pub destination: String,
    pub temporary: String,
}

impl Operation for PhotoWatermarkPresetImportBegin {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_IMPORT_BEGIN;
    type Request = PhotoWatermarkImportBeginRequest;
    type Response = PhotoWatermarkImportBeginResponse;
}

pub struct PhotoWatermarkPresetImportCommit;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkImportCommitRequest {
    pub temporary: String,
    pub destination: String,
}

impl Operation for PhotoWatermarkPresetImportCommit {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_IMPORT_COMMIT;
    type Request = PhotoWatermarkImportCommitRequest;
    type Response = Value;
}

pub struct PhotoWatermarkPresetImportCleanup;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkImportCleanupRequest {
    pub temporary: String,
}

impl Operation for PhotoWatermarkPresetImportCleanup {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_IMPORT_CLEANUP;
    type Request = PhotoWatermarkImportCleanupRequest;
    type Response = Value;
}

pub struct PhotoWatermarkPresetRemoveCache;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkRemoveCacheRequest {
    pub preset: WatermarkPresetState,
    pub base_root: String,
}

impl Operation for PhotoWatermarkPresetRemoveCache {
    const NAME: &'static str = names::PHOTO_WATERMARK_PRESET_REMOVE_CACHE;
    type Request = PhotoWatermarkRemoveCacheRequest;
    type Response = Value;
}

pub struct PhotoWatermarkOutputExpand;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkOutputExpandRequest {
    pub inputs: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkExpandedEntry {
    pub path: String,
    #[serde(default)]
    pub root: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkOutputExpandResponse {
    #[serde(default)]
    pub entries: Vec<WatermarkExpandedEntry>,
}

impl Operation for PhotoWatermarkOutputExpand {
    const NAME: &'static str = names::PHOTO_WATERMARK_OUTPUT_EXPAND;
    type Request = PhotoWatermarkOutputExpandRequest;
    type Response = PhotoWatermarkOutputExpandResponse;
}

pub struct PhotoWatermarkOutputDestination;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkDestinationRequest {
    pub item: WatermarkQueueItemState,
    pub options: WatermarkOptionsState,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub test_root: Option<String>,
}

impl Operation for PhotoWatermarkOutputDestination {
    const NAME: &'static str = names::PHOTO_WATERMARK_OUTPUT_DESTINATION;
    type Request = PhotoWatermarkDestinationRequest;
    type Response = PhotoWatermarkPathResponse;
}

pub struct PhotoWatermarkOutputExportPlan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkExportPlanRequest {
    pub items: Vec<WatermarkQueueItemState>,
    pub options: WatermarkOptionsState,
    pub base_root: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub test_root: Option<String>,
    pub batch: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_degree_of_parallelism: Option<i32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkPendingItem {
    pub item_index: usize,
    pub source_path: String,
    pub temporary: String,
    pub target: String,
    pub extension: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkRenderItem {
    pub index: usize,
    pub source_path: String,
    pub watermark_path: String,
    pub output_path: String,
    pub extension: String,
    pub quality: i32,
    pub keep_metadata: bool,
    pub opacity: f64,
    pub x: i64,
    pub y: i64,
    pub width: i64,
    pub height: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkExportPlanResponse {
    #[serde(default)]
    pub pending: Vec<WatermarkPendingItem>,
    #[serde(default)]
    pub request: Vec<WatermarkRenderItem>,
    #[serde(default)]
    pub staging_directories: Vec<String>,
    #[serde(default)]
    pub parallelism: i32,
}

impl Operation for PhotoWatermarkOutputExportPlan {
    const NAME: &'static str = names::PHOTO_WATERMARK_OUTPUT_EXPORT_PLAN;
    type Request = PhotoWatermarkExportPlanRequest;
    type Response = PhotoWatermarkExportPlanResponse;
}

pub struct WatermarkRenderBatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkRenderBatchRequest {
    pub items: Vec<WatermarkRenderItem>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkRenderBatchData {
    pub index: usize,
    pub width: u32,
    pub height: u32,
    pub bytes: u64,
}

impl Operation for WatermarkRenderBatch {
    const NAME: &'static str = names::WATERMARK_RENDER_BATCH;
    type Request = WatermarkRenderBatchRequest;
    type Response = Batch<WatermarkRenderBatchData>;
}

pub struct PhotoWatermarkOutputPublishPlanned;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPublishPlannedRequest {
    pub pending: Vec<WatermarkPendingItem>,
    pub successful_indices: Vec<usize>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkPublishedOutput {
    pub source_path: String,
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatermarkPathFailure {
    #[serde(default)]
    pub source_path: String,
    #[serde(default)]
    pub error: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkPublishPlannedResponse {
    #[serde(default)]
    pub outputs: Vec<WatermarkPublishedOutput>,
    #[serde(default)]
    pub failures: Vec<WatermarkPathFailure>,
}

impl Operation for PhotoWatermarkOutputPublishPlanned {
    const NAME: &'static str = names::PHOTO_WATERMARK_OUTPUT_PUBLISH_PLANNED;
    type Request = PhotoWatermarkPublishPlannedRequest;
    type Response = PhotoWatermarkPublishPlannedResponse;
}

pub struct PhotoWatermarkOutputCleanup;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkCleanupRequest {
    pub files: Vec<String>,
    pub directories: Vec<String>,
}

impl Operation for PhotoWatermarkOutputCleanup {
    const NAME: &'static str = names::PHOTO_WATERMARK_OUTPUT_CLEANUP;
    type Request = PhotoWatermarkCleanupRequest;
    type Response = Value;
}
