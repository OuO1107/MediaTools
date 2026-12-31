use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};
use serde_json::Value;

pub struct CommonToolLocate;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommonToolLocateRequest {
    pub exe: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub configured: Option<String>,
    pub tools_folder: String,
    pub search_path: bool,
    pub probe_version: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommonToolLocateResponse {
    pub found: bool,
    #[serde(default)]
    pub path: Option<String>,
    #[serde(default)]
    pub version: Option<String>,
    #[serde(default)]
    pub impact: Option<String>,
}

impl Operation for CommonToolLocate {
    const NAME: &'static str = names::COMMON_TOOL_LOCATE;
    type Request = CommonToolLocateRequest;
    type Response = CommonToolLocateResponse;
}

pub struct ToolsCatalogLoad;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsCatalogLoadRequest {
    pub json: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsCatalogLoadResponse {
    pub status: String,
    #[serde(default)]
    pub tools: Vec<Value>,
    #[serde(default)]
    pub message: Option<String>,
}

impl Operation for ToolsCatalogLoad {
    const NAME: &'static str = names::TOOLS_CATALOG_LOAD;
    type Request = ToolsCatalogLoadRequest;
    type Response = ToolsCatalogLoadResponse;
}

pub struct ToolsLocateFind;

/// 与后端 `tools.locate.find` 的 `systemFolders` 对象逐字段对齐。
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", default)]
pub struct ToolsLocateSystemFolders {
    pub program_files: String,
    pub program_files_x86: String,
    pub local_application_data: String,
    pub user_profile: String,
    pub common_application_data: String,
    pub application_data: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsLocateFindRequest {
    pub tool: Value,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub configured_path: Option<String>,
    pub base_directory: String,
    #[serde(default)]
    pub dependency_cache_candidates: Vec<String>,
    #[serde(default)]
    pub system_folders: ToolsLocateSystemFolders,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path_env: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub loaded_runtime_module: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub xaml_module_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsLocateFindResponse {
    pub status: String,
    #[serde(default)]
    pub path: Option<String>,
    #[serde(default)]
    pub message: Option<String>,
}

impl Operation for ToolsLocateFind {
    const NAME: &'static str = names::TOOLS_LOCATE_FIND;
    type Request = ToolsLocateFindRequest;
    type Response = ToolsLocateFindResponse;
}

pub struct ToolsLocateFolder;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsLocateFolderRequest {
    pub tool: Value,
    pub folder: String,
}

impl Operation for ToolsLocateFolder {
    const NAME: &'static str = names::TOOLS_LOCATE_FOLDER;
    type Request = ToolsLocateFolderRequest;
    type Response = ToolsLocateFindResponse;
}

pub struct ToolsInstallBegin;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsInstallBeginRequest {
    pub tool: Value,
    pub cache_root: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsInstallBeginResponse {
    pub status: String,
    #[serde(default)]
    pub action: Option<String>,
    #[serde(default)]
    pub target_path: Option<String>,
    #[serde(default)]
    pub path: Option<String>,
    #[serde(default)]
    pub part_path: Option<String>,
    #[serde(default)]
    pub package_path: Option<String>,
    #[serde(default)]
    pub message: Option<String>,
}

impl Operation for ToolsInstallBegin {
    const NAME: &'static str = names::TOOLS_INSTALL_BEGIN;
    type Request = ToolsInstallBeginRequest;
    type Response = ToolsInstallBeginResponse;
}

pub struct ToolsInstallCommit;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsInstallCommitRequest {
    pub tool: Value,
    pub part_path: String,
    pub target_path: String,
    #[serde(default)]
    pub companions: Vec<Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolsOutcomeResponse {
    pub status: String,
    #[serde(default)]
    pub path: Option<String>,
    #[serde(default)]
    pub message: Option<String>,
}

impl Operation for ToolsInstallCommit {
    const NAME: &'static str = names::TOOLS_INSTALL_COMMIT;
    type Request = ToolsInstallCommitRequest;
    type Response = ToolsOutcomeResponse;
}
