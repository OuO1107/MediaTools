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

pub struct UpdatesVersionCompare;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesVersionCompareRequest {
    pub left: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub right: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesVersionCompareResponse {
    pub result: i32,
}

impl Operation for UpdatesVersionCompare {
    const NAME: &'static str = names::UPDATES_VERSION_COMPARE;
    type Request = UpdatesVersionCompareRequest;
    type Response = UpdatesVersionCompareResponse;
}
