use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};
use serde_json::Value;

pub struct ResolveDiscoveryScan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveDiscoveryScanRequest {
    pub root: String,
    #[serde(default)]
    pub refresh: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredDraft {
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub json_path: String,
    #[serde(default)]
    pub project_path: String,
    #[serde(default)]
    pub parent_timeline_path: String,
    #[serde(default)]
    pub output_directory: String,
    #[serde(default)]
    pub subtitle: String,
    #[serde(default)]
    pub is_sub_timeline: bool,
    #[serde(default)]
    pub modified_ticks: i64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredProject {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub path: String,
    #[serde(default)]
    pub modified_ticks: i64,
    #[serde(default)]
    pub drafts: Vec<DiscoveredDraft>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveDiscoveryScanResponse {
    #[serde(default)]
    pub reused: bool,
    #[serde(default)]
    pub projects: Vec<DiscoveredProject>,
    #[serde(default)]
    pub log: String,
}

impl Operation for ResolveDiscoveryScan {
    const NAME: &'static str = names::RESOLVE_DISCOVERY_SCAN;
    type Request = ResolveDiscoveryScanRequest;
    type Response = ResolveDiscoveryScanResponse;
}

pub struct ResolveTimelineParse;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveTimelineParseRequest {
    pub root_json: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineClip {
    #[serde(default)]
    pub lane: String,
    #[serde(default)]
    pub start: f64,
    #[serde(default)]
    pub duration: f64,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub waveform: Vec<f64>,
    #[serde(default)]
    pub source_path: String,
    #[serde(default)]
    pub source_start: f64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineFlag {
    #[serde(default)]
    pub start: f64,
    #[serde(default)]
    pub label: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineSpeedItem {
    #[serde(default)]
    pub lane: String,
    #[serde(default)]
    pub start: f64,
    #[serde(default)]
    pub duration: f64,
    #[serde(default)]
    pub clip_name: String,
    #[serde(default)]
    pub speed: f64,
    #[serde(default)]
    pub is_curve: bool,
    #[serde(default)]
    pub is_reverse: bool,
    #[serde(default)]
    pub summary: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineTransitionItem {
    #[serde(default)]
    pub lane: String,
    #[serde(default)]
    pub start: f64,
    #[serde(default)]
    pub duration: f64,
    #[serde(default)]
    pub clip_name: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub summary: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineEffectItem {
    #[serde(default)]
    pub lane: String,
    #[serde(default)]
    pub start: f64,
    #[serde(default)]
    pub duration: f64,
    #[serde(default)]
    pub clip_name: String,
    #[serde(default)]
    pub category: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub summary: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineKeyframeItem {
    #[serde(default)]
    pub lane: String,
    #[serde(default)]
    pub start: f64,
    #[serde(default)]
    pub duration: f64,
    #[serde(default)]
    pub clip_name: String,
    #[serde(default)]
    pub property_label: String,
    #[serde(default)]
    pub summary: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParsedTimeline {
    #[serde(default)]
    pub duration_microseconds: i64,
    #[serde(default)]
    pub fps: f64,
    #[serde(default)]
    pub resolution: String,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub note: String,
    #[serde(default)]
    pub decrypt_component: String,
    #[serde(default)]
    pub is_summary_only: bool,
    #[serde(default)]
    pub cached_clip_count: i32,
    #[serde(default)]
    pub cached_flag_count: i32,
    #[serde(default)]
    pub cached_speed_count: i32,
    #[serde(default)]
    pub cached_transition_count: i32,
    #[serde(default)]
    pub cached_effect_count: i32,
    #[serde(default)]
    pub cached_keyframe_count: i32,
    #[serde(default)]
    pub has_exportable_segment: bool,
    #[serde(default)]
    pub clips: Vec<TimelineClip>,
    #[serde(default)]
    pub flags: Vec<TimelineFlag>,
    #[serde(default)]
    pub speeds: Vec<TimelineSpeedItem>,
    #[serde(default)]
    pub transitions: Vec<TimelineTransitionItem>,
    #[serde(default)]
    pub effects: Vec<TimelineEffectItem>,
    #[serde(default)]
    pub keyframes: Vec<TimelineKeyframeItem>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveTimelineParseResponse {
    pub timeline: ParsedTimeline,
}

impl Operation for ResolveTimelineParse {
    const NAME: &'static str = names::RESOLVE_TIMELINE_PARSE;
    type Request = ResolveTimelineParseRequest;
    type Response = ResolveTimelineParseResponse;
}

pub struct ResolveCacheTryStat;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolvePathRequest {
    pub path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveCacheStatResponse {
    pub ok: bool,
    #[serde(default)]
    pub file_length: i64,
    #[serde(default)]
    pub last_write_time_utc_ticks: i64,
}

impl Operation for ResolveCacheTryStat {
    const NAME: &'static str = names::RESOLVE_CACHE_TRYSTAT;
    type Request = ResolvePathRequest;
    type Response = ResolveCacheStatResponse;
}

pub struct ResolveConversionRun;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveConversionOptions {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fps: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub width: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub height: Option<i32>,
    pub include_video_audio: bool,
    pub include_audio_tracks: bool,
    pub include_markers: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveConversionRunRequest {
    pub input_path: String,
    pub output_directory: String,
    pub output_types: String,
    pub ffprobe_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub options: Option<ResolveConversionOptions>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolveConversionRunResponse {
    #[serde(default)]
    pub output_directory: String,
    #[serde(default)]
    pub summary_path: String,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub completion_delivered: bool,
    #[serde(default)]
    pub summary: Value,
}

impl Operation for ResolveConversionRun {
    const NAME: &'static str = names::RESOLVE_CONVERSION_RUN;
    type Request = ResolveConversionRunRequest;
    type Response = ResolveConversionRunResponse;
}

pub struct CommonWaveformRead;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommonWaveformReadRequest {
    pub ffmpeg: String,
    pub source: String,
    pub start: String,
    pub duration: String,
    pub samples: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommonWaveformReadResponse {
    #[serde(default)]
    pub peaks: Vec<f64>,
}

impl Operation for CommonWaveformRead {
    const NAME: &'static str = names::COMMON_WAVEFORM_READ;
    type Request = CommonWaveformReadRequest;
    type Response = CommonWaveformReadResponse;
}

pub struct CommonCacheRead;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommonCacheReadResponse {
    #[serde(default)]
    pub text: Option<String>,
}

impl Operation for CommonCacheRead {
    const NAME: &'static str = names::COMMON_CACHE_READ;
    type Request = ResolvePathRequest;
    type Response = CommonCacheReadResponse;
}

pub struct CommonCacheWrite;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommonCacheWriteResponse {
    pub saved: bool,
}

impl Operation for CommonCacheWrite {
    const NAME: &'static str = names::COMMON_CACHE_WRITE;
    type Request = ResolvePathRequest;
    type Response = CommonCacheWriteResponse;
}
