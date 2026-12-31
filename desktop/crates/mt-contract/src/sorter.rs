use crate::Operation;
use crate::batch::Batch;
use crate::ops::names;
use serde::{Deserialize, Serialize};
use serde_json::Value;

// --- sorter.* ---

pub struct SorterEnumerate;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterEnumerateRequest {
    pub root: String,
    pub image_extensions: Vec<String>,
    pub video_extensions: Vec<String>,
    pub legacy_folders: Vec<String>,
    pub skip_suffixes: Vec<String>,
    pub horizontal_folder_name: String,
    pub vertical_folder_name: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterEnumerateResponse {
    #[serde(default)]
    pub files: Vec<String>,
    #[serde(default)]
    pub checked_files: usize,
}

impl Operation for SorterEnumerate {
    const NAME: &'static str = names::SORTER_ENUMERATE;
    type Request = SorterEnumerateRequest;
    type Response = SorterEnumerateResponse;
}

pub struct SorterProbeBatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterProbeItem {
    pub index: usize,
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterProbeBatchRequest {
    pub ffprobe_path: String,
    pub items: Vec<SorterProbeItem>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterProbeResult {
    pub width: Option<i32>,
    pub height: Option<i32>,
    #[serde(default)]
    pub rotation: i32,
    pub display_width: Option<i32>,
    pub display_height: Option<i32>,
    #[serde(default)]
    pub duration_seconds: f64,
    #[serde(default)]
    pub in_process: bool,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub container: String,
}

impl Operation for SorterProbeBatch {
    const NAME: &'static str = names::SORTER_PROBE_BATCH;
    type Request = SorterProbeBatchRequest;
    type Response = Batch<SorterProbeResult>;
}

pub struct SorterFramesBatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterFramesBatchItem {
    pub index: usize,
    pub path: String,
    pub duration_seconds: f64,
    pub fractions: Vec<f64>,
    pub output_paths: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub use_hardware: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub decoder_threads: Option<usize>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterFramesBatchRequest {
    pub ffmpeg_path: String,
    pub hardware_device: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub decode_workers: Option<usize>,
    pub items: Vec<SorterFramesBatchItem>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterFramesBatchResult {
    #[serde(default)]
    pub frames_requested: usize,
    #[serde(default)]
    pub frames_ok: Vec<bool>,
    #[serde(default)]
    pub output_paths: Vec<String>,
}

impl Operation for SorterFramesBatch {
    const NAME: &'static str = names::SORTER_FRAMES_BATCH;
    type Request = SorterFramesBatchRequest;
    type Response = Batch<SorterFramesBatchResult>;
}

pub struct SorterOnnxOpen;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterOnnxOpenRequest {
    pub model_path: String,
    pub runtime_path: String,
    pub enable_direct_ml: bool,
    pub direct_ml_device_id: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterOnnxSessionResponse {
    pub session_id: u64,
}

impl Operation for SorterOnnxOpen {
    const NAME: &'static str = names::SORTER_ONNX_OPEN;
    type Request = SorterOnnxOpenRequest;
    type Response = SorterOnnxSessionResponse;
}

pub struct SorterOnnxBatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterOnnxBatchItem {
    pub index: usize,
    pub offset_bytes: usize,
    pub length_bytes: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterOnnxBatchRequest {
    pub session_id: u64,
    pub items: Vec<SorterOnnxBatchItem>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterOnnxPrediction {
    #[serde(default)]
    pub logits: Vec<f32>,
    #[serde(default)]
    pub probabilities: Vec<f32>,
    #[serde(default)]
    pub horizontal_score: f32,
    #[serde(default)]
    pub vertical_score: f32,
    #[serde(default)]
    pub decision: String,
    #[serde(default)]
    pub confidence: f64,
    #[serde(default)]
    pub used_direct_ml: bool,
    #[serde(default)]
    pub adapter: String,
    #[serde(default)]
    pub device_id: i32,
    #[serde(default)]
    pub execution_provider: String,
}

impl Operation for SorterOnnxBatch {
    const NAME: &'static str = names::SORTER_ONNX_BATCH;
    type Request = SorterOnnxBatchRequest;
    type Response = Batch<SorterOnnxPrediction>;
}

pub struct SorterOnnxClose;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SorterOnnxCloseRequest {
    pub session_id: u64,
}

impl Operation for SorterOnnxClose {
    const NAME: &'static str = names::SORTER_ONNX_CLOSE;
    type Request = SorterOnnxCloseRequest;
    type Response = Value;
}

// --- orient.* ---

pub struct OrientContainerProbe;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientPathRequest {
    pub path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientContainerProbeResponse {
    pub ok: bool,
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default)]
    pub rotation: i32,
    #[serde(default)]
    pub container: String,
    #[serde(default)]
    pub display_width: i32,
    #[serde(default)]
    pub display_height: i32,
    #[serde(default)]
    pub duration_seconds: f64,
    #[serde(default)]
    pub source: String,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub review: bool,
}

impl Operation for OrientContainerProbe {
    const NAME: &'static str = names::ORIENT_CONTAINER_PROBE;
    type Request = OrientPathRequest;
    type Response = OrientContainerProbeResponse;
}

pub struct OrientDecideFirst;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientDecideFirstRequest {
    pub prediction: SorterOnnxPrediction,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expected_raw_sideways: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub frames_used: Option<i32>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientContentResult {
    pub sideways: Option<bool>,
    #[serde(default)]
    pub rotation: i32,
    #[serde(default)]
    pub score: f64,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub frames_used: i32,
    #[serde(default)]
    pub three_frames_agree: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientDecideFirstResponse {
    pub deep: bool,
    pub conflict: bool,
    pub result: Option<OrientContentResult>,
}

impl Operation for OrientDecideFirst {
    const NAME: &'static str = names::ORIENT_DECIDE_FIRST;
    type Request = OrientDecideFirstRequest;
    type Response = OrientDecideFirstResponse;
}

pub struct OrientDecideVote;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientDecideVoteRequest {
    pub first: SorterOnnxPrediction,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub second: Option<SorterOnnxPrediction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub third: Option<SorterOnnxPrediction>,
    #[serde(default)]
    pub force_vote: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub frames_used: Option<i32>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OrientDecideVoteResponse {
    pub result: OrientContentResult,
    #[serde(default)]
    pub three_frames_agree: bool,
    #[serde(default)]
    pub use_first: bool,
}

impl Operation for OrientDecideVote {
    const NAME: &'static str = names::ORIENT_DECIDE_VOTE;
    type Request = OrientDecideVoteRequest;
    type Response = OrientDecideVoteResponse;
}

// --- sortplan.* & sortstate.* ---

pub struct SortPlanExtensionDescribe;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortPlanExtensionDescribeRequest {
    pub root: String,
    pub path: String,
    pub group_mode: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub date_folder_regex: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortPlanExtensionDescribeResponse {
    pub eligible: bool,
    #[serde(default)]
    pub is_video: bool,
    #[serde(default)]
    pub category: String,
    #[serde(default)]
    pub group_name: String,
    #[serde(default)]
    pub group_folder: String,
    #[serde(default)]
    pub relative_path: String,
    #[serde(default)]
    pub target_path: String,
    #[serde(default)]
    pub probe_source: String,
}

impl Operation for SortPlanExtensionDescribe {
    const NAME: &'static str = names::SORTPLAN_EXTENSION_DESCRIBE;
    type Request = SortPlanExtensionDescribeRequest;
    type Response = SortPlanExtensionDescribeResponse;
}

pub struct SortPlanReportExtension;

impl Operation for SortPlanReportExtension {
    const NAME: &'static str = names::SORTPLAN_REPORT_EXTENSION;
    type Request = Value;
    type Response = SortPlanReportResponse;
}

pub struct SortPlanReportOrientation;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortPlanReportResponse {
    #[serde(default)]
    pub json: String,
    #[serde(default)]
    pub markdown: String,
}

impl Operation for SortPlanReportOrientation {
    const NAME: &'static str = names::SORTPLAN_REPORT_ORIENTATION;
    type Request = Value;
    type Response = SortPlanReportResponse;
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateContext {
    #[serde(default)]
    pub isolated: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub test_root: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub app_data: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub local_app_data: Option<String>,
}

pub struct SortStatePathsStateRoot;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateValueResponse {
    #[serde(default)]
    pub value: String,
    #[serde(default)]
    pub warning: Option<String>,
}

impl Operation for SortStatePathsStateRoot {
    const NAME: &'static str = names::SORTSTATE_PATHS_STATE_ROOT;
    type Request = SortStateContext;
    type Response = SortStateValueResponse;
}

pub struct SortStateUndoCan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStatePathCtxRequest {
    #[serde(flatten)]
    pub ctx: SortStateContext,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateUndoCanResponse {
    pub can: bool,
    #[serde(default)]
    pub reason: String,
}

impl Operation for SortStateUndoCan {
    const NAME: &'static str = names::SORTSTATE_UNDO_CAN;
    type Request = SortStatePathCtxRequest;
    type Response = SortStateUndoCanResponse;
}

pub struct SortStateUndoBegin;

impl Operation for SortStateUndoBegin {
    const NAME: &'static str = names::SORTSTATE_UNDO_BEGIN;
    type Request = SortStatePathCtxRequest;
    type Response = Value;
}

pub struct SortStateUndoAdvance;

impl Operation for SortStateUndoAdvance {
    const NAME: &'static str = names::SORTSTATE_UNDO_ADVANCE;
    type Request = Value;
    type Response = Value;
}

pub struct SortStateExtensionUndo;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortUndoResult {
    pub success: bool,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub restored_count: i32,
    #[serde(default)]
    pub skipped_count: i32,
    #[serde(default)]
    pub rotation_restored_count: i32,
    #[serde(default)]
    pub skipped_items: Vec<String>,
    #[serde(default)]
    pub manifest_path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateExtensionUndoResponse {
    pub result: SortUndoResult,
    #[serde(default)]
    pub logs: Vec<String>,
}

impl Operation for SortStateExtensionUndo {
    const NAME: &'static str = names::SORTSTATE_EXTENSION_UNDO;
    type Request = SortStatePathCtxRequest;
    type Response = SortStateExtensionUndoResponse;
}

pub struct SortStateExtensionSaveBuild;

impl Operation for SortStateExtensionSaveBuild {
    const NAME: &'static str = names::SORTSTATE_EXTENSION_SAVE_BUILD;
    type Request = Value;
    type Response = Value;
}

pub struct SortStateUndoFindLatestManifest;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateRootCtxRequest {
    #[serde(flatten)]
    pub ctx: SortStateContext,
    pub root: String,
}

impl Operation for SortStateUndoFindLatestManifest {
    const NAME: &'static str = names::SORTSTATE_UNDO_FIND_LATEST_MANIFEST;
    type Request = SortStateRootCtxRequest;
    type Response = SortStateValueResponse;
}
