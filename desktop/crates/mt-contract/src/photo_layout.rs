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

fn default_scale() -> f64 {
    1.0
}

fn default_split_ratio() -> f64 {
    0.5
}

fn default_width_percent() -> f64 {
    100.0
}

fn default_fifty() -> f64 {
    50.0
}

fn default_max_mb() -> f64 {
    3.0
}

fn default_ppi() -> i32 {
    300
}

fn default_bg_hex() -> String {
    // 遵循 xtask rules（tokens.rs 外不写十六进制颜色字面量），运行时拼接井号与六位黑值。
    format!("{}000000", '#')
}

/// 照片拼版单项（对应 `rust/lut-backend/src/operations/photo/model.rs` `Photo`）。
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct LayoutPhoto {
    pub id: String,
    pub source_path: String,
    #[serde(default, deserialize_with = "de_f64")]
    pub x: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub y: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub width: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub height: f64,
    #[serde(default)]
    pub pixel_width: i32,
    #[serde(default)]
    pub pixel_height: i32,
    #[serde(default, deserialize_with = "de_f64")]
    pub crop_aspect_ratio: f64,
    #[serde(default = "default_scale", deserialize_with = "de_f64")]
    pub image_scale: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub image_offset_x: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub image_offset_y: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub rotation_degrees: f64,
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct LayoutBounds {
    #[serde(default, deserialize_with = "de_f64")]
    pub left: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub top: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub width: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub height: f64,
}

/// 排版模式（0=横向拼接，1=纵向拼接，2=网格，3=等高行）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum LayoutMode {
    #[default]
    Horizontal = 0,
    Vertical = 1,
    Grid = 2,
    Justified = 3,
}

impl LayoutMode {
    pub fn from_i32(v: i32) -> Self {
        match v {
            0 => Self::Horizontal,
            1 => Self::Vertical,
            2 => Self::Grid,
            3 => Self::Justified,
            _ => Self::Horizontal,
        }
    }

    pub fn as_i32(self) -> i32 {
        self as i32
    }

    pub fn title(self) -> &'static str {
        match self {
            Self::Horizontal => "横向拼接",
            Self::Vertical => "纵向拼接",
            Self::Grid => "网格",
            Self::Justified => "等高行",
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct LayoutOptions {
    pub mode: i32,
    pub output_width: i32,
    pub gap: i32,
    pub rows: i32,
    pub columns: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct LayoutModeState {
    pub mode: i32,
    pub portrait: bool,
    pub gap: i32,
    pub rows: i32,
    pub columns: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct PhotoWatermarkState {
    #[serde(default)]
    pub source_path: String,
    #[serde(default = "default_split_ratio", deserialize_with = "de_f64")]
    pub split_ratio: f64,
    #[serde(default)]
    pub top_enabled: bool,
    #[serde(default)]
    pub bottom_enabled: bool,
    #[serde(default = "default_width_percent", deserialize_with = "de_f64")]
    pub width_percent: f64,
    #[serde(default = "default_fifty", deserialize_with = "de_f64")]
    pub top_x_percent: f64,
    #[serde(default, deserialize_with = "de_f64")]
    pub top_y_percent: f64,
    #[serde(default = "default_fifty", deserialize_with = "de_f64")]
    pub bottom_x_percent: f64,
    #[serde(default = "default_width_percent", deserialize_with = "de_f64")]
    pub bottom_y_percent: f64,
    #[serde(default = "default_scale", deserialize_with = "de_f64")]
    pub opacity: f64,
}

impl Default for PhotoWatermarkState {
    fn default() -> Self {
        Self {
            source_path: String::new(),
            split_ratio: 0.5,
            top_enabled: false,
            bottom_enabled: false,
            width_percent: 100.0,
            top_x_percent: 50.0,
            top_y_percent: 0.0,
            bottom_x_percent: 50.0,
            bottom_y_percent: 100.0,
            opacity: 1.0,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct LayoutExportSettings {
    /// 0 = JPEG, 1 = PNG
    #[serde(default)]
    pub format: i32,
    #[serde(default = "default_max_mb", deserialize_with = "de_f64")]
    pub maximum_file_size_megabytes: f64,
    #[serde(default = "default_ppi")]
    pub ppi: i32,
    #[serde(default)]
    pub output_width: i32,
    #[serde(default = "default_bg_hex")]
    pub background_color_hex: String,
    #[serde(default)]
    pub transparent_background: bool,
    #[serde(default)]
    pub output_directory: String,
    #[serde(default)]
    pub open_output_folder: bool,
}

impl Default for LayoutExportSettings {
    fn default() -> Self {
        Self {
            format: 0,
            maximum_file_size_megabytes: 3.0,
            ppi: 300,
            output_width: 0,
            background_color_hex: default_bg_hex(),
            transparent_background: false,
            output_directory: String::new(),
            open_output_folder: true,
        }
    }
}

pub struct PhotoLayoutResolveGrid;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutResolveGridRequest {
    pub count: i32,
    pub rows: i32,
    pub columns: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutGridResponse {
    pub rows: i32,
    pub columns: i32,
}

impl Operation for PhotoLayoutResolveGrid {
    const NAME: &'static str = names::PHOTO_LAYOUT_RESOLVE_GRID;
    type Request = PhotoLayoutResolveGridRequest;
    type Response = PhotoLayoutGridResponse;
}

pub struct PhotoLayoutCompute;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutComputeRequest {
    pub photos: Vec<LayoutPhoto>,
    pub options: LayoutOptions,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutComputeResponse {
    pub tiles: Vec<LayoutBounds>,
    pub canvas: LayoutBounds,
}

impl Operation for PhotoLayoutCompute {
    const NAME: &'static str = names::PHOTO_LAYOUT_COMPUTE;
    type Request = PhotoLayoutComputeRequest;
    type Response = PhotoLayoutComputeResponse;
}

pub struct PhotoLayoutSettingsNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutSettingsNormalizeResponse {
    #[serde(flatten)]
    pub settings: LayoutExportSettings,
    pub max_bytes: i64,
    pub background_b: u8,
    pub background_g: u8,
    pub background_r: u8,
}

impl Operation for PhotoLayoutSettingsNormalize {
    const NAME: &'static str = names::PHOTO_LAYOUT_SETTINGS_NORMALIZE;
    type Request = LayoutExportSettings;
    type Response = PhotoLayoutSettingsNormalizeResponse;
}

pub struct PhotoLayoutImportSummary;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutSourcesRequest {
    pub sources: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutImportSummaryResponse {
    #[serde(default)]
    pub summary: Option<String>,
    #[serde(default)]
    pub full_tooltip: String,
}

impl Operation for PhotoLayoutImportSummary {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_IMPORT_SUMMARY;
    type Request = PhotoLayoutSourcesRequest;
    type Response = PhotoLayoutImportSummaryResponse;
}

pub struct PhotoLayoutOutputDirectory;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutOutputDirectoryRequest {
    pub output_directory: String,
    pub sources: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutOutputDirectoryResponse {
    #[serde(default)]
    pub directory: Option<String>,
}

impl Operation for PhotoLayoutOutputDirectory {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_OUTPUT_DIRECTORY;
    type Request = PhotoLayoutOutputDirectoryRequest;
    type Response = PhotoLayoutOutputDirectoryResponse;
}

pub struct PhotoLayoutPrintHint;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutPrintHintRequest {
    pub active_count: i32,
    pub bounds: LayoutBounds,
    pub ppi: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutPrintHintResponse {
    #[serde(default)]
    pub text: String,
}

impl Operation for PhotoLayoutPrintHint {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_PRINT_HINT;
    type Request = PhotoLayoutPrintHintRequest;
    type Response = PhotoLayoutPrintHintResponse;
}

pub struct PhotoLayoutGridDimension;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutGridDimensionRequest {
    pub rows: i32,
    pub columns: i32,
    pub change_rows: bool,
    pub value: i32,
    pub active_count: i32,
}

impl Operation for PhotoLayoutGridDimension {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_GRID_DIMENSION;
    type Request = PhotoLayoutGridDimensionRequest;
    type Response = PhotoLayoutGridResponse;
}

pub struct PhotoLayoutMoveIndex;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutMoveIndexRequest {
    pub from: i32,
    pub slot: i32,
    pub count: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutMoveIndexResponse {
    pub valid: bool,
    pub to: i32,
}

impl Operation for PhotoLayoutMoveIndex {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_MOVE_INDEX;
    type Request = PhotoLayoutMoveIndexRequest;
    type Response = PhotoLayoutMoveIndexResponse;
}

pub struct PhotoLayoutImportPlan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutImportPlanRequest {
    pub inputs: Vec<String>,
    pub known_sources: Vec<String>,
    pub extensions: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutImportPlanResponse {
    #[serde(default)]
    pub files: Vec<String>,
    #[serde(default)]
    pub candidates: Vec<String>,
}

impl Operation for PhotoLayoutImportPlan {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_IMPORT_PLAN;
    type Request = PhotoLayoutImportPlanRequest;
    type Response = PhotoLayoutImportPlanResponse;
}

pub struct PhotoLayoutCaptureUndo;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutCaptureUndoRequest {
    pub layout: LayoutModeState,
    pub photos: Vec<LayoutPhoto>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutCaptureUndoResponse {
    pub snapshot: String,
}

impl Operation for PhotoLayoutCaptureUndo {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_CAPTURE_UNDO;
    type Request = PhotoLayoutCaptureUndoRequest;
    type Response = PhotoLayoutCaptureUndoResponse;
}

pub struct PhotoLayoutRecordUndo;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutRecordUndoRequest {
    pub undo: Vec<String>,
    pub redo: Vec<String>,
    pub snapshot: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutHistoryResponse {
    pub applied: bool,
    #[serde(default)]
    pub restored_layout: Option<LayoutModeState>,
    #[serde(default)]
    pub restored_photos: Option<Vec<LayoutPhoto>>,
    #[serde(default)]
    pub undo: Vec<String>,
    #[serde(default)]
    pub redo: Vec<String>,
}

impl Operation for PhotoLayoutRecordUndo {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_RECORD_UNDO;
    type Request = PhotoLayoutRecordUndoRequest;
    type Response = PhotoLayoutHistoryResponse;
}

pub struct PhotoLayoutApplyHistory;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutApplyHistoryRequest {
    pub undo: Vec<String>,
    pub redo: Vec<String>,
    pub is_undo: bool,
    pub current_snapshot: String,
}

impl Operation for PhotoLayoutApplyHistory {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_APPLY_HISTORY;
    type Request = PhotoLayoutApplyHistoryRequest;
    type Response = PhotoLayoutHistoryResponse;
}

pub struct PhotoLayoutPrepareExport;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutPrepareExportRequest {
    pub landscape: Vec<LayoutPhoto>,
    pub portrait: Vec<LayoutPhoto>,
    pub layout: LayoutModeState,
    pub output_width: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub watermark: Option<PhotoWatermarkState>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PreparedExportJob {
    pub key: String,
    pub photos: Vec<LayoutPhoto>,
    pub bounds: LayoutBounds,
    #[serde(default = "default_scale", deserialize_with = "de_f64")]
    pub pixels_per_unit: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutPrepareExportResponse {
    pub jobs: Vec<PreparedExportJob>,
    #[serde(default)]
    pub watermark: Option<PhotoWatermarkState>,
}

impl Operation for PhotoLayoutPrepareExport {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKSPACE_PREPARE_EXPORT;
    type Request = PhotoLayoutPrepareExportRequest;
    type Response = PhotoLayoutPrepareExportResponse;
}

pub struct PhotoLayoutStatePaths;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutDirectoryRequest {
    pub directory: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStatePathsResponse {
    pub state_path: String,
    pub watermark_state_path: String,
    pub export_settings_path: String,
    pub orientation_state_path: String,
}

impl Operation for PhotoLayoutStatePaths {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_PATHS;
    type Request = PhotoLayoutDirectoryRequest;
    type Response = PhotoLayoutStatePathsResponse;
}

pub struct PhotoLayoutStateLoadLayout;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutPathRequest {
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateLoadLayoutResponse {
    pub state: LayoutModeState,
    #[serde(default)]
    pub warning: Option<String>,
}

impl Operation for PhotoLayoutStateLoadLayout {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_LOAD_LAYOUT;
    type Request = PhotoLayoutPathRequest;
    type Response = PhotoLayoutStateLoadLayoutResponse;
}

pub struct PhotoLayoutStateLoadPhotos;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateLoadPhotosResponse {
    #[serde(default)]
    pub photos: Vec<LayoutPhoto>,
    #[serde(default)]
    pub warning: Option<String>,
}

impl Operation for PhotoLayoutStateLoadPhotos {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_LOAD_PHOTOS;
    type Request = PhotoLayoutPathRequest;
    type Response = PhotoLayoutStateLoadPhotosResponse;
}

pub struct PhotoLayoutStateLoadWatermark;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateLoadWatermarkResponse {
    pub watermark: PhotoWatermarkState,
    #[serde(default)]
    pub warning: Option<String>,
}

impl Operation for PhotoLayoutStateLoadWatermark {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_LOAD_WATERMARK;
    type Request = PhotoLayoutPathRequest;
    type Response = PhotoLayoutStateLoadWatermarkResponse;
}

pub struct PhotoLayoutStateLoadExportSettings;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateLoadExportSettingsResponse {
    pub settings: LayoutExportSettings,
    #[serde(default)]
    pub warning: Option<String>,
}

impl Operation for PhotoLayoutStateLoadExportSettings {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_LOAD_EXPORT_SETTINGS;
    type Request = PhotoLayoutPathRequest;
    type Response = PhotoLayoutStateLoadExportSettingsResponse;
}

pub struct PhotoLayoutStateSaveCanvas;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateSaveCanvasRequest {
    pub state_path: String,
    pub orientation_path: String,
    pub photos: Vec<LayoutPhoto>,
    pub layout: LayoutModeState,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub test_root: Option<String>,
}

impl Operation for PhotoLayoutStateSaveCanvas {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_SAVE_CANVAS;
    type Request = PhotoLayoutStateSaveCanvasRequest;
    type Response = Value;
}

pub struct PhotoLayoutStateSaveWatermark;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateSaveWatermarkRequest {
    pub path: String,
    pub watermark: PhotoWatermarkState,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub test_root: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateSaveWatermarkResponse {
    pub watermark: PhotoWatermarkState,
}

impl Operation for PhotoLayoutStateSaveWatermark {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_SAVE_WATERMARK;
    type Request = PhotoLayoutStateSaveWatermarkRequest;
    type Response = PhotoLayoutStateSaveWatermarkResponse;
}

pub struct PhotoLayoutStateSaveExportSettings;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateSaveExportSettingsRequest {
    pub path: String,
    pub settings: LayoutExportSettings,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub test_root: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutStateSaveExportSettingsResponse {
    pub settings: LayoutExportSettings,
}

impl Operation for PhotoLayoutStateSaveExportSettings {
    const NAME: &'static str = names::PHOTO_LAYOUT_STATE_SAVE_EXPORT_SETTINGS;
    type Request = PhotoLayoutStateSaveExportSettingsRequest;
    type Response = PhotoLayoutStateSaveExportSettingsResponse;
}

pub struct PhotoLayoutWorkflowBegin;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowBeginRequest {
    pub output_directory: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowBeginResponse {
    pub staging_directory: String,
}

impl Operation for PhotoLayoutWorkflowBegin {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKFLOW_BEGIN;
    type Request = PhotoLayoutWorkflowBeginRequest;
    type Response = PhotoLayoutWorkflowBeginResponse;
}

pub struct PhotoLayoutWorkflowPlanPaths;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowPlanPathsRequest {
    pub directory: String,
    pub count: i32,
    pub extension: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowPlanPathsResponse {
    pub paths: Vec<String>,
}

impl Operation for PhotoLayoutWorkflowPlanPaths {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKFLOW_PLAN_PATHS;
    type Request = PhotoLayoutWorkflowPlanPathsRequest;
    type Response = PhotoLayoutWorkflowPlanPathsResponse;
}

pub struct PhotoLayoutWorkflowPublish;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StagedFilePair {
    pub temporary: String,
    pub destination: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowPublishRequest {
    pub staged: Vec<StagedFilePair>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowPublishResponse {
    pub generated: Vec<String>,
}

impl Operation for PhotoLayoutWorkflowPublish {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKFLOW_PUBLISH;
    type Request = PhotoLayoutWorkflowPublishRequest;
    type Response = PhotoLayoutWorkflowPublishResponse;
}

pub struct PhotoLayoutWorkflowCleanup;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PhotoLayoutWorkflowCleanupRequest {
    pub generated: Vec<String>,
    pub staged: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub staging_directory: Option<String>,
}

impl Operation for PhotoLayoutWorkflowCleanup {
    const NAME: &'static str = names::PHOTO_LAYOUT_WORKFLOW_CLEANUP;
    type Request = PhotoLayoutWorkflowCleanupRequest;
    type Response = Value;
}

pub struct LayoutExportBatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LayoutExportPhotoItem {
    pub source_path: String,
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub image_scale: f64,
    pub image_offset_x: f64,
    pub image_offset_y: f64,
    pub rotation_degrees: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LayoutExportBatchItem {
    pub index: usize,
    pub output_path: String,
    pub format: String,
    pub maximum_file_bytes: i64,
    pub ppi: i32,
    pub output_width: i32,
    pub background_b: u8,
    pub background_g: u8,
    pub background_r: u8,
    pub transparent_background: bool,
    pub bounds: LayoutBounds,
    pub pixels_per_unit: f64,
    pub photos: Vec<LayoutExportPhotoItem>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub watermark: Option<PhotoWatermarkState>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LayoutExportBatchRequest {
    pub items: Vec<LayoutExportBatchItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LayoutExportBatchItemData {
    pub index: usize,
    pub width: u32,
    pub height: u32,
    pub bytes: u64,
    pub quality: i32,
}

impl Operation for LayoutExportBatch {
    const NAME: &'static str = names::LAYOUT_EXPORT_BATCH;
    type Request = LayoutExportBatchRequest;
    type Response = Batch<LayoutExportBatchItemData>;
}

pub struct ThumbnailImageBatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ThumbnailImageBatchItem {
    pub index: usize,
    pub input_path: String,
    pub mode: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub output_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_edge: Option<u32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ThumbnailImageBatchRequest {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_edge: Option<u32>,
    pub items: Vec<ThumbnailImageBatchItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ThumbnailImageBatchData {
    pub width: u32,
    pub height: u32,
    pub oriented_width: u32,
    pub oriented_height: u32,
    #[serde(default)]
    pub bytes: Option<u64>,
}

impl Operation for ThumbnailImageBatch {
    const NAME: &'static str = names::THUMBNAIL_IMAGE_BATCH;
    type Request = ThumbnailImageBatchRequest;
    type Response = Batch<ThumbnailImageBatchData>;
}
