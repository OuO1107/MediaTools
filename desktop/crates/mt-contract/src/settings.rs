use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};

pub struct SettingsStoreRead;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStoreReadRequest {
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStoreReadResponse {
    pub exists: bool,
    #[serde(default)]
    pub json: Option<String>,
}

impl Operation for SettingsStoreRead {
    const NAME: &'static str = names::SETTINGS_STORE_READ;
    type Request = SettingsStoreReadRequest;
    type Response = SettingsStoreReadResponse;
}

pub struct SettingsStoreCommit;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStoreCommitRequest {
    pub path: String,
    pub candidate_json: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub baseline_json: Option<String>,
    pub default_json: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsJsonResponse {
    pub json: String,
}

impl Operation for SettingsStoreCommit {
    const NAME: &'static str = names::SETTINGS_STORE_COMMIT;
    type Request = SettingsStoreCommitRequest;
    type Response = SettingsJsonResponse;
}

pub struct SettingsNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsNormalizeRequest {
    pub json: String,
}

impl Operation for SettingsNormalize {
    const NAME: &'static str = names::SETTINGS_NORMALIZE;
    type Request = SettingsNormalizeRequest;
    type Response = SettingsJsonResponse;
}

pub struct SettingsMerge;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsMergeRequest {
    pub baseline_json: String,
    pub edited_json: String,
    pub latest_json: String,
}

impl Operation for SettingsMerge {
    const NAME: &'static str = names::SETTINGS_MERGE;
    type Request = SettingsMergeRequest;
    type Response = SettingsJsonResponse;
}

pub struct SettingsAccentNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsAccentNormalizeRequest {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub input: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fallback: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StringValueResponse {
    pub value: String,
}

impl Operation for SettingsAccentNormalize {
    const NAME: &'static str = names::SETTINGS_ACCENT_NORMALIZE;
    type Request = SettingsAccentNormalizeRequest;
    type Response = StringValueResponse;
}

pub struct SettingsAccentTryNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsAccentTryNormalizeRequest {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub input: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsAccentTryNormalizeResponse {
    pub ok: bool,
    #[serde(default)]
    pub normalized: String,
}

impl Operation for SettingsAccentTryNormalize {
    const NAME: &'static str = names::SETTINGS_ACCENT_TRYNORMALIZE;
    type Request = SettingsAccentTryNormalizeRequest;
    type Response = SettingsAccentTryNormalizeResponse;
}

pub struct SettingsFontNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsFontNormalizeRequest {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub value: Option<String>,
}

impl Operation for SettingsFontNormalize {
    const NAME: &'static str = names::SETTINGS_FONT_NORMALIZE;
    type Request = SettingsFontNormalizeRequest;
    type Response = StringValueResponse;
}

pub struct SettingsToolNormalizeMpvPath;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsToolNormalizeMpvPathRequest {
    pub settings_json: String,
}

impl Operation for SettingsToolNormalizeMpvPath {
    const NAME: &'static str = names::SETTINGS_TOOL_NORMALIZEMPVPATH;
    type Request = SettingsToolNormalizeMpvPathRequest;
    type Response = SettingsJsonResponse;
}

pub struct SettingsShellCloseToTray;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsShellCloseToTrayRequest {
    pub minimize_to_tray_on_close: bool,
    pub tray_available: bool,
    pub exit_requested: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BoolValueResponse {
    pub value: bool,
}

impl Operation for SettingsShellCloseToTray {
    const NAME: &'static str = names::SETTINGS_SHELL_CLOSETOTRAY;
    type Request = SettingsShellCloseToTrayRequest;
    type Response = BoolValueResponse;
}

pub struct SettingsBackupExport;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupExportRequest {
    pub config_dir: String,
    pub output_path: String,
    pub settings_json: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub app_version: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub login_state_json: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub login_warning: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupExportResponse {
    pub output_path: String,
    #[serde(default)]
    pub contains_credentials: bool,
    #[serde(default)]
    pub has_boss_key: bool,
    #[serde(default)]
    pub has_photo_layout: bool,
    #[serde(default)]
    pub has_parser_options: bool,
    #[serde(default)]
    pub warning: Option<String>,
}

impl Operation for SettingsBackupExport {
    const NAME: &'static str = names::SETTINGS_BACKUP_EXPORT;
    type Request = SettingsBackupExportRequest;
    type Response = SettingsBackupExportResponse;
}

pub struct SettingsBackupPrepareImport;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupPrepareImportRequest {
    pub input_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupPrepareImportResponse {
    pub kind: String,
    pub source_path: String,
    pub source_format: String,
    pub settings_json: String,
    #[serde(default)]
    pub boss_key_json: Option<String>,
    #[serde(default)]
    pub photo_layout_json: Option<String>,
    #[serde(default)]
    pub parser_options_json: Option<String>,
    #[serde(default)]
    pub login_state_json: Option<String>,
    #[serde(default)]
    pub warning: Option<String>,
    #[serde(default)]
    pub legacy_boss_key_candidate: bool,
}

impl Operation for SettingsBackupPrepareImport {
    const NAME: &'static str = names::SETTINGS_BACKUP_PREPAREIMPORT;
    type Request = SettingsBackupPrepareImportRequest;
    type Response = SettingsBackupPrepareImportResponse;
}

pub struct SettingsBackupApplyImport;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupApplyImportRequest {
    pub config_dir: String,
    pub settings_json: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub kind: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub boss_key_json: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub photo_layout_json: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub parser_options_json: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupApplyImportResponse {
    pub backup_directory: String,
    #[serde(default)]
    pub restored_boss_key: bool,
    #[serde(default)]
    pub restored_photo_layout: bool,
    #[serde(default)]
    pub restored_parser_options: bool,
}

impl Operation for SettingsBackupApplyImport {
    const NAME: &'static str = names::SETTINGS_BACKUP_APPLYIMPORT;
    type Request = SettingsBackupApplyImportRequest;
    type Response = SettingsBackupApplyImportResponse;
}

pub struct SettingsBackupFinalizeImport;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InvalidPathItem {
    pub label: String,
    pub key: String,
    pub path: String,
    #[serde(default)]
    pub is_directory: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupFinalizeImportRequest {
    pub config_dir: String,
    pub settings_json: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub parser_options_json: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub backup_directory: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupFinalizeImportResponse {
    #[serde(default)]
    pub invalid_paths: Vec<InvalidPathItem>,
    #[serde(default)]
    pub backup_directory: Option<String>,
}

impl Operation for SettingsBackupFinalizeImport {
    const NAME: &'static str = names::SETTINGS_BACKUP_FINALIZEIMPORT;
    type Request = SettingsBackupFinalizeImportRequest;
    type Response = SettingsBackupFinalizeImportResponse;
}

pub struct SettingsBackupCanRollback;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsConfigDirRequest {
    pub config_dir: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupCanRollbackResponse {
    pub can_rollback: bool,
}

impl Operation for SettingsBackupCanRollback {
    const NAME: &'static str = names::SETTINGS_BACKUP_CANROLLBACK;
    type Request = SettingsConfigDirRequest;
    type Response = SettingsBackupCanRollbackResponse;
}

pub struct SettingsBackupRollback;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBackupRollbackResponse {
    pub restored_from_directory: String,
    pub restored_files: i64,
    pub deleted_files: i64,
}

impl Operation for SettingsBackupRollback {
    const NAME: &'static str = names::SETTINGS_BACKUP_ROLLBACK;
    type Request = SettingsConfigDirRequest;
    type Response = SettingsBackupRollbackResponse;
}

pub struct SettingsStartupBuildTaskName;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStartupBuildTaskNameRequest {
    pub user_id: String,
}

impl Operation for SettingsStartupBuildTaskName {
    const NAME: &'static str = names::SETTINGS_STARTUP_BUILDTASKNAME;
    type Request = SettingsStartupBuildTaskNameRequest;
    type Response = StringValueResponse;
}

pub struct SettingsStartupCreateTaskXml;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStartupCreateTaskXmlRequest {
    pub executable: String,
    pub arguments: String,
    pub user_id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStartupCreateTaskXmlResponse {
    pub xml: String,
}

impl Operation for SettingsStartupCreateTaskXml {
    const NAME: &'static str = names::SETTINGS_STARTUP_CREATETASKXML;
    type Request = SettingsStartupCreateTaskXmlRequest;
    type Response = SettingsStartupCreateTaskXmlResponse;
}

pub struct SettingsStartupMatchesTask;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStartupMatchesTaskRequest {
    pub xml: String,
    pub user_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sid: Option<String>,
    pub executable: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsStartupMatchesTaskResponse {
    pub matches: bool,
}

impl Operation for SettingsStartupMatchesTask {
    const NAME: &'static str = names::SETTINGS_STARTUP_MATCHESTASK;
    type Request = SettingsStartupMatchesTaskRequest;
    type Response = SettingsStartupMatchesTaskResponse;
}

pub struct IngestTemplateResolve;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestTemplateResolveRequest {
    pub root: String,
    pub template: String,
    pub year: i32,
    pub month: i32,
    pub day: i32,
    pub project: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IngestTemplateResolveResponse {
    pub path: String,
}

impl Operation for IngestTemplateResolve {
    const NAME: &'static str = names::INGEST_TEMPLATE_RESOLVE;
    type Request = IngestTemplateResolveRequest;
    type Response = IngestTemplateResolveResponse;
}

pub struct SortStateTryNormalizeFolderName;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateTryNormalizeFolderNameRequest {
    pub batch_name_or_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortStateTryNormalizeFolderNameResponse {
    pub ok: bool,
    #[serde(default)]
    pub normalized: String,
    #[serde(default)]
    pub error: String,
}

impl Operation for SortStateTryNormalizeFolderName {
    const NAME: &'static str = names::SORTSTATE_NAMING_TRY_NORMALIZE_FOLDER_NAME;
    type Request = SortStateTryNormalizeFolderNameRequest;
    type Response = SortStateTryNormalizeFolderNameResponse;
}

pub struct SettingsShellStartHidden;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsShellStartHiddenRequest {
    pub start_minimized: bool,
    pub tray_available: bool,
    pub arguments: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsBoolResponse {
    pub value: bool,
}

impl Operation for SettingsShellStartHidden {
    const NAME: &'static str = names::SETTINGS_SHELL_STARTHIDDEN;
    type Request = SettingsShellStartHiddenRequest;
    type Response = SettingsBoolResponse;
}

pub struct SettingsToolResolveMpvPath;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsToolResolveMpvPathRequest {
    pub settings_json: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsOptPathResponse {
    #[serde(default)]
    pub path: Option<String>,
}

impl Operation for SettingsToolResolveMpvPath {
    const NAME: &'static str = names::SETTINGS_TOOL_RESOLVEMPVPATH;
    type Request = SettingsToolResolveMpvPathRequest;
    type Response = SettingsOptPathResponse;
}
