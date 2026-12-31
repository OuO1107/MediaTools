use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};

pub struct IngestSuffixSanitize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestSuffixRequest {
    #[serde(default)]
    pub suffix: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestSuffixResponse {
    #[serde(default)]
    pub suffix: String,
}

impl Operation for IngestSuffixSanitize {
    const NAME: &'static str = names::INGEST_SUFFIX_SANITIZE;
    type Request = IngestSuffixRequest;
    type Response = IngestSuffixResponse;
}

pub struct IngestSuffixResolve;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestSuffixResolveRequest {
    pub automatic: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub custom: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub suffix: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestSuffixResolveResponse {
    pub final_path: String,
    #[serde(default)]
    pub explicit_destination: Option<String>,
}

impl Operation for IngestSuffixResolve {
    const NAME: &'static str = names::INGEST_SUFFIX_RESOLVE;
    type Request = IngestSuffixResolveRequest;
    type Response = IngestSuffixResolveResponse;
}

pub struct IngestSuffixExtractRoot;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestExtractRootRequest {
    pub picked: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestExtractRootResponse {
    pub root: String,
    #[serde(default)]
    pub one_off: Option<String>,
}

impl Operation for IngestSuffixExtractRoot {
    const NAME: &'static str = names::INGEST_SUFFIX_EXTRACTROOT;
    type Request = IngestExtractRootRequest;
    type Response = IngestExtractRootResponse;
}

pub struct IngestScan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestScanRequest {
    pub root: String,
    pub copy_xml: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestScanEntry {
    pub source: String,
    pub relative_path: String,
    pub is_directory: bool,
    pub state: String,
    pub source_size: i64,
    pub source_last_write_ticks: i64,
    #[serde(default)]
    pub error: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestScanResponse {
    pub complete: bool,
    #[serde(default)]
    pub skipped_xml: i64,
    #[serde(default)]
    pub skipped_thumbnails: i64,
    #[serde(default)]
    pub skipped_system: i64,
    #[serde(default)]
    pub skipped_system_uncounted_directories: i64,
    #[serde(default)]
    pub entries: Vec<IngestScanEntry>,
}

impl Operation for IngestScan {
    const NAME: &'static str = names::INGEST_SCAN;
    type Request = IngestScanRequest;
    type Response = IngestScanResponse;
}

pub struct IngestCopyParallelism;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyParallelismRequest {
    pub configured: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub incurs_seek_penalty: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyParallelismResponse {
    pub large: i32,
}

impl Operation for IngestCopyParallelism {
    const NAME: &'static str = names::INGEST_COPY_PARALLELISM;
    type Request = IngestCopyParallelismRequest;
    type Response = IngestCopyParallelismResponse;
}

pub struct IngestCopyPlan;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyPlanItem {
    pub destination: String,
    pub source_size: i64,
    pub is_directory: bool,
    pub state: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyPlanRequest {
    pub items: Vec<IngestCopyPlanItem>,
    pub small_threshold: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyPlanResponse {
    #[serde(default)]
    pub small: Vec<usize>,
    #[serde(default)]
    pub large: Vec<usize>,
    #[serde(default)]
    pub sequential: Vec<usize>,
}

impl Operation for IngestCopyPlan {
    const NAME: &'static str = names::INGEST_COPY_PLAN;
    type Request = IngestCopyPlanRequest;
    type Response = IngestCopyPlanResponse;
}

pub struct IngestCopyFile;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyFileRequest {
    pub source: String,
    pub destination: String,
    pub temporary: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub backup: Option<String>,
    pub replacing: bool,
    pub expected_size: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expected_last_write_ticks: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_identity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub published_identity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub original_digest: Option<String>,
    pub chunk_bytes: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestCopyFileResponse {
    pub outcome: String,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub source_identity: String,
    #[serde(default)]
    pub published_identity: String,
    #[serde(default)]
    pub destination_size: u64,
    #[serde(default)]
    pub destination_creation_ticks: i64,
    #[serde(default)]
    pub destination_last_write_ticks: i64,
    #[serde(default)]
    pub destination_attributes: u32,
    #[serde(default)]
    pub copied_bytes: u64,
    #[serde(default)]
    pub backup_path: String,
    #[serde(default)]
    pub elapsed_ms: f64,
}

impl Operation for IngestCopyFile {
    const NAME: &'static str = names::INGEST_COPY_FILE;
    type Request = IngestCopyFileRequest;
    type Response = IngestCopyFileResponse;
}

pub struct IngestVerifyFile;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestVerifyFileRequest {
    pub source_path: String,
    pub destination_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_identity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub destination_identity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub check_source_identity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub check_destination_identity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expected_source_last_write: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestVerifyFileResponse {
    pub passed: bool,
    #[serde(default)]
    pub missing: bool,
    #[serde(default)]
    pub source_hash: String,
    #[serde(default)]
    pub destination_hash: String,
    #[serde(default)]
    pub source_length: u64,
    #[serde(default)]
    pub destination_length: u64,
    #[serde(default)]
    pub source_identity: String,
    #[serde(default)]
    pub destination_identity: String,
    #[serde(default)]
    pub destination_creation_ticks: i64,
    #[serde(default)]
    pub destination_last_write_ticks: i64,
    #[serde(default)]
    pub destination_attributes: u32,
    #[serde(default)]
    pub error: String,
}

impl Operation for IngestVerifyFile {
    const NAME: &'static str = names::INGEST_VERIFY_FILE;
    type Request = IngestVerifyFileRequest;
    type Response = IngestVerifyFileResponse;
}

pub struct IngestManifestWrite;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestManifestWriteRequest {
    pub path: String,
    pub temporary: String,
    pub content: String,
    pub replace: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestManifestWriteResponse {
    #[serde(default)]
    pub identity: String,
}

impl Operation for IngestManifestWrite {
    const NAME: &'static str = names::INGEST_MANIFEST_WRITE;
    type Request = IngestManifestWriteRequest;
    type Response = IngestManifestWriteResponse;
}

pub struct IngestManifestLoad;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestManifestLoadRequest {
    pub path: String,
    pub data_directory: String,
    pub sorter_state_root: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestManifestFile {
    #[serde(default)]
    pub file_id: String,
    #[serde(default)]
    pub published_path: String,
    #[serde(default)]
    pub published_identity: String,
    #[serde(default)]
    pub source_identity: String,
    #[serde(default)]
    pub source_last_write_time_utc_ticks: i64,
    #[serde(default)]
    pub destination_creation_time_utc_ticks: i64,
    #[serde(default)]
    pub destination_last_write_time_utc_ticks: i64,
    #[serde(default)]
    pub destination_attributes: u32,
    #[serde(default)]
    pub final_paths: Vec<String>,
    #[serde(default)]
    pub repairable_paths: Vec<String>,
    #[serde(default)]
    pub corrupt_backup: String,
    #[serde(default)]
    pub relative_path: String,
    #[serde(default)]
    pub source: String,
    #[serde(default)]
    pub destination: String,
    #[serde(default)]
    pub copy_destination: String,
    #[serde(default)]
    pub is_directory: bool,
    #[serde(default)]
    pub state: String,
    #[serde(default)]
    pub source_size: i64,
    #[serde(default)]
    pub destination_size: i64,
    #[serde(default)]
    pub source_sha256: String,
    #[serde(default)]
    pub destination_sha256: String,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub sort_error: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestManifestLoadResponse {
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub source_root: String,
    #[serde(default)]
    pub explicit_destination: Option<String>,
    #[serde(default)]
    pub source_volume_identity: String,
    #[serde(default)]
    pub source_changed: bool,
    #[serde(default)]
    pub started_at: String,
    #[serde(default)]
    pub copy_and_sort: bool,
    #[serde(default)]
    pub copy_xml: bool,
    #[serde(default)]
    pub skipped_xml: i64,
    #[serde(default)]
    pub skipped_thumbnails: i64,
    #[serde(default)]
    pub skipped_system: i64,
    #[serde(default)]
    pub sort_status: String,
    #[serde(default)]
    pub directories: Vec<String>,
    #[serde(default)]
    pub manifest_path: String,
    #[serde(default)]
    pub owned: bool,
    #[serde(default)]
    pub enumeration_complete: bool,
    #[serde(default)]
    pub copy_finished: bool,
    #[serde(default)]
    pub cancelled: bool,
    #[serde(default)]
    pub location_error: String,
    #[serde(default)]
    pub sort_projection_error: String,
    #[serde(default)]
    pub verification_error: String,
    #[serde(default)]
    pub read_only: bool,
    #[serde(default)]
    pub copied_count: i64,
    #[serde(default)]
    pub all_copied: bool,
    #[serde(default)]
    pub all_verified: bool,
    #[serde(default)]
    pub verification_state: String,
    #[serde(default)]
    pub error: String,
    #[serde(default)]
    pub files: Vec<IngestManifestFile>,
}

impl Operation for IngestManifestLoad {
    const NAME: &'static str = names::INGEST_MANIFEST_LOAD;
    type Request = IngestManifestLoadRequest;
    type Response = IngestManifestLoadResponse;
}
