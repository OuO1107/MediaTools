use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};
use serde_json::Value;

// --- lutcube.cube.* / builtin.* / mapper.* / sizing.* / drop.* / dircache.* / frame.* / resampler.* / split.* ---

pub struct LutCubeLoad;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeLoadRequest {
    pub path: String,
    #[serde(default)]
    pub require_float_finite: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeLoadResponse {
    pub size: usize,
    #[serde(default)]
    pub title: String,
    pub domain_min: [f64; 3],
    pub domain_max: [f64; 3],
    pub values_base64: String,
}

impl Operation for LutCubeLoad {
    const NAME: &'static str = names::LUTCUBE_CUBE_LOAD;
    type Request = LutCubeLoadRequest;
    type Response = LutCubeLoadResponse;
}

pub struct LutCubeTryReadGridSize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubePathRequest {
    #[serde(default)]
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeGridSizeResponse {
    pub ok: bool,
    pub size: usize,
}

impl Operation for LutCubeTryReadGridSize {
    const NAME: &'static str = names::LUTCUBE_CUBE_TRYREADGRIDSIZE;
    type Request = LutCubePathRequest;
    type Response = LutCubeGridSizeResponse;
}

pub struct LutCubeBuiltInBuild;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeBuiltInBuildRequest {
    pub id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeBuiltInBuildResponse {
    pub size: usize,
    #[serde(default)]
    pub title: String,
    pub values_base64: String,
}

impl Operation for LutCubeBuiltInBuild {
    const NAME: &'static str = names::LUTCUBE_BUILTIN_BUILD;
    type Request = LutCubeBuiltInBuildRequest;
    type Response = LutCubeBuiltInBuildResponse;
}

pub struct LutCubeBuiltInEnsure;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeBuiltInEnsureRequest {
    pub id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cache_directory: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubePathResponse {
    pub path: String,
}

impl Operation for LutCubeBuiltInEnsure {
    const NAME: &'static str = names::LUTCUBE_BUILTIN_ENSURE;
    type Request = LutCubeBuiltInEnsureRequest;
    type Response = LutCubePathResponse;
}

pub struct LutCubeBuiltInMatch;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeBuiltInMatchRequest {
    pub path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cache_directory: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeBuiltInMatchResponse {
    pub matched: bool,
    #[serde(default)]
    pub id: Option<String>,
}

impl Operation for LutCubeBuiltInMatch {
    const NAME: &'static str = names::LUTCUBE_BUILTIN_MATCH;
    type Request = LutCubeBuiltInMatchRequest;
    type Response = LutCubeBuiltInMatchResponse;
}

pub struct LutCubeMapperMap;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeMapperMapRequest {
    pub size: i64,
    pub mode: String,
    pub color_strength: i64,
    pub light_strength: i64,
    pub protect: i64,
    pub slog_conservative: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeMapperMapResponse {
    pub values_base64: String,
}

impl Operation for LutCubeMapperMap {
    const NAME: &'static str = names::LUTCUBE_MAPPER_MAP;
    type Request = LutCubeMapperMapRequest;
    type Response = LutCubeMapperMapResponse;
}

pub struct LutCubeSizingResolve;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSizingResolveRequest {
    pub source_width: i64,
    pub source_height: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub viewport_width_px: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub viewport_height_px: Option<f64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSizingResolveResponse {
    pub width: i64,
    pub height: i64,
}

impl Operation for LutCubeSizingResolve {
    const NAME: &'static str = names::LUTCUBE_SIZING_RESOLVE;
    type Request = LutCubeSizingResolveRequest;
    type Response = LutCubeSizingResolveResponse;
}

pub struct LutCubeDropPlan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeDropPlanRequest {
    pub paths: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeDropPlanResponse {
    #[serde(default)]
    pub lut_path: Option<String>,
    #[serde(default)]
    pub media_path: Option<String>,
    #[serde(default)]
    pub media_is_video: bool,
    #[serde(default)]
    pub ignored: i64,
    #[serde(default)]
    pub rejected: i64,
}

impl Operation for LutCubeDropPlan {
    const NAME: &'static str = names::LUTCUBE_DROP_PLAN;
    type Request = LutCubeDropPlanRequest;
    type Response = LutCubeDropPlanResponse;
}

pub struct LutCubeDirCacheLoad;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutDirCacheEntry {
    pub path: String,
    pub file_length: i64,
    pub last_write_time_utc_ticks: i64,
    pub grid_size: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeDirCacheLoadRequest {
    pub cache_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub root_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeDirCacheLoadResponse {
    #[serde(default)]
    pub entries: Vec<LutDirCacheEntry>,
}

impl Operation for LutCubeDirCacheLoad {
    const NAME: &'static str = names::LUTCUBE_DIRCACHE_LOAD;
    type Request = LutCubeDirCacheLoadRequest;
    type Response = LutCubeDirCacheLoadResponse;
}

pub struct LutCubeDirCacheSave;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeDirCacheSaveRequest {
    pub cache_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub root_path: Option<String>,
    pub saved_at: String,
    pub entries: Vec<LutDirCacheEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSavedResponse {
    pub saved: bool,
}

impl Operation for LutCubeDirCacheSave {
    const NAME: &'static str = names::LUTCUBE_DIRCACHE_SAVE;
    type Request = LutCubeDirCacheSaveRequest;
    type Response = LutCubeSavedResponse;
}

pub struct LutCubeFrameExtract;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeFrameExtractRequest {
    pub ffmpeg_path: String,
    pub video_path: String,
    pub output_path: String,
    pub position: i64,
    pub duration: i64,
    pub max_width: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub filter: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub per_attempt_timeout_ms: Option<f64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeFrameExtractResponse {
    pub success: bool,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub logs: Vec<String>,
}

impl Operation for LutCubeFrameExtract {
    const NAME: &'static str = names::LUTCUBE_FRAME_EXTRACT;
    type Request = LutCubeFrameExtractRequest;
    type Response = LutCubeFrameExtractResponse;
}

pub struct LutCubeResamplerResample;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeResampleRequest {
    pub size: i64,
    pub domain_min: [f64; 3],
    pub domain_max: [f64; 3],
    #[serde(skip_serializing_if = "Option::is_none")]
    pub target_size: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub interpolation: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub decimal_places: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeResampleResponse {
    pub size: usize,
    pub values_base64: String,
}

impl Operation for LutCubeResamplerResample {
    const NAME: &'static str = names::LUTCUBE_RESAMPLER_RESAMPLE;
    type Request = LutCubeResampleRequest;
    type Response = LutCubeResampleResponse;
}

pub struct LutCubeResamplerWriteCube;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeWriteCubeRequest {
    pub size: i64,
    pub domain_min: [f64; 3],
    pub domain_max: [f64; 3],
    pub decimal_places: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title_override: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeWriteCubeResponse {
    pub text: String,
}

impl Operation for LutCubeResamplerWriteCube {
    const NAME: &'static str = names::LUTCUBE_RESAMPLER_WRITECUBE;
    type Request = LutCubeWriteCubeRequest;
    type Response = LutCubeWriteCubeResponse;
}

pub struct LutCubeResamplerVerify;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeVerifyRequest {
    pub ref_size: i64,
    pub ref_domain_min: [f64; 3],
    pub ref_domain_max: [f64; 3],
    pub candidate_size: i64,
    pub candidate_domain_min: [f64; 3],
    pub candidate_domain_max: [f64; 3],
    pub expected_size: i64,
    pub interpolation: i64,
    pub decimal_places: i64,
    pub probe_grid_size: i64,
    pub ref_value_count: i64,
    pub candidate_value_count: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeVerifyResponse {
    pub source_size: i64,
    pub target_size: i64,
    pub grid_count_valid: bool,
    pub all_finite: bool,
    pub domain_preserved: bool,
    pub max_channel_bits: i64,
    pub rmse_channel_bits: i64,
}

impl Operation for LutCubeResamplerVerify {
    const NAME: &'static str = names::LUTCUBE_RESAMPLER_VERIFY;
    type Request = LutCubeVerifyRequest;
    type Response = LutCubeVerifyResponse;
}

pub struct LutCubeSplitSuggestedFilename;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSuggestedFilenameRequest {
    pub input: String,
    pub mode: String,
    pub color: i64,
    pub light: i64,
    pub protect: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub target_size: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_size: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSuggestedFilenameResponse {
    pub name: String,
}

impl Operation for LutCubeSplitSuggestedFilename {
    const NAME: &'static str = names::LUTCUBE_SPLIT_SUGGESTEDFILENAME;
    type Request = LutCubeSuggestedFilenameRequest;
    type Response = LutCubeSuggestedFilenameResponse;
}

pub struct LutCubeSplitTitle;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSplitTitleRequest {
    pub mode: String,
    pub color: i64,
    pub light: i64,
    pub protect: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_title: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LutCubeSplitTitleResponse {
    pub title: String,
}

impl Operation for LutCubeSplitTitle {
    const NAME: &'static str = names::LUTCUBE_SPLIT_TITLE;
    type Request = LutCubeSplitTitleRequest;
    type Response = LutCubeSplitTitleResponse;
}

// --- player.* (仅接入 D4 允许的 10 个 libmpv + 探测 + 关闭操作，严禁 FFmpeg 播放回退) ---

pub struct PlayerMpvProbe;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvProbeRequest {
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvProbeResponse {
    pub ok: bool,
    #[serde(default)]
    pub reason: String,
}

impl Operation for PlayerMpvProbe {
    const NAME: &'static str = names::PLAYER_MPV_PROBE;
    type Request = PlayerMpvProbeRequest;
    type Response = PlayerMpvProbeResponse;
}

pub struct PlayerMpvOpen;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvOpenRequest {
    pub dll_path: String,
    pub path: String,
    pub width: i32,
    pub height: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub position_ms: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerSessionResponse {
    pub session_id: u64,
}

impl Operation for PlayerMpvOpen {
    const NAME: &'static str = names::PLAYER_MPV_OPEN;
    type Request = PlayerMpvOpenRequest;
    type Response = PlayerSessionResponse;
}

pub struct PlayerMpvRender;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvRenderRequest {
    pub session_id: u64,
    pub require_update: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvRenderResponse {
    pub ok: bool,
    pub frame_ready: bool,
}

impl Operation for PlayerMpvRender {
    const NAME: &'static str = names::PLAYER_MPV_RENDER;
    type Request = PlayerMpvRenderRequest;
    type Response = PlayerMpvRenderResponse;
}

pub struct PlayerMpvPause;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvPauseRequest {
    pub session_id: u64,
    pub paused: bool,
}

impl Operation for PlayerMpvPause {
    const NAME: &'static str = names::PLAYER_MPV_PAUSE;
    type Request = PlayerMpvPauseRequest;
    type Response = Value;
}

pub struct PlayerMpvSeek;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvSeekRequest {
    pub session_id: u64,
    pub position_ms: i64,
    #[serde(default = "default_true")]
    pub exact: bool,
}

fn default_true() -> bool {
    true
}

impl Operation for PlayerMpvSeek {
    const NAME: &'static str = names::PLAYER_MPV_SEEK;
    type Request = PlayerMpvSeekRequest;
    type Response = Value;
}

pub struct PlayerMpvWait;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvWaitRequest {
    pub session_id: u64,
    pub timeout_ms: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvWaitResponse {
    pub signaled: bool,
}

impl Operation for PlayerMpvWait {
    const NAME: &'static str = names::PLAYER_MPV_WAIT;
    type Request = PlayerMpvWaitRequest;
    type Response = PlayerMpvWaitResponse;
}

pub struct PlayerMpvProperty;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvPropertyRequest {
    pub session_id: u64,
    pub name: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvPropertyResponse {
    #[serde(default)]
    pub value: Option<String>,
}

impl Operation for PlayerMpvProperty {
    const NAME: &'static str = names::PLAYER_MPV_PROPERTY;
    type Request = PlayerMpvPropertyRequest;
    type Response = PlayerMpvPropertyResponse;
}

pub struct PlayerMpvPosition;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerSessionRequest {
    pub session_id: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerMpvPositionResponse {
    pub position_ms: i64,
}

impl Operation for PlayerMpvPosition {
    const NAME: &'static str = names::PLAYER_MPV_POSITION;
    type Request = PlayerSessionRequest;
    type Response = PlayerMpvPositionResponse;
}

pub struct PlayerVideoProbe;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerVideoProbeRequest {
    pub ffmpeg: String,
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerVideoProbeResponse {
    #[serde(default)]
    pub duration_ms: i64,
    #[serde(default)]
    pub fps: f64,
    #[serde(default)]
    pub has_audio: bool,
    #[serde(default)]
    pub width: i64,
    #[serde(default)]
    pub height: i64,
}

impl Operation for PlayerVideoProbe {
    const NAME: &'static str = names::PLAYER_VIDEO_PROBE;
    type Request = PlayerVideoProbeRequest;
    type Response = PlayerVideoProbeResponse;
}

pub struct PlayerClose;

impl Operation for PlayerClose {
    const NAME: &'static str = names::PLAYER_CLOSE;
    type Request = PlayerSessionRequest;
    type Response = Value;
}
