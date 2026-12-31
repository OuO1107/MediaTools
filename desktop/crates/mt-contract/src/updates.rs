use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};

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

pub struct UpdatesScheduleNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesScheduleNormalizeRequest {
    pub hours: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesScheduleNormalizeResponse {
    pub hours: i32,
}

impl Operation for UpdatesScheduleNormalize {
    const NAME: &'static str = names::UPDATES_SCHEDULE_NORMALIZE;
    type Request = UpdatesScheduleNormalizeRequest;
    type Response = UpdatesScheduleNormalizeResponse;
}

pub struct UpdatesAtomCandidates;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesAtomCandidatesRequest {
    pub xml: String,
    pub current_version: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReleaseCandidate {
    pub tag: String,
    pub version: String,
    #[serde(default)]
    pub updated_at_ticks: i64,
    #[serde(default)]
    pub notes: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesAtomCandidatesResponse {
    #[serde(default)]
    pub candidates: Vec<ReleaseCandidate>,
}

impl Operation for UpdatesAtomCandidates {
    const NAME: &'static str = names::UPDATES_ATOM_CANDIDATES;
    type Request = UpdatesAtomCandidatesRequest;
    type Response = UpdatesAtomCandidatesResponse;
}

pub struct UpdatesPageInspect;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesPageInspectRequest {
    pub html: String,
    pub channel: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesPageInspectResponse {
    pub prerelease: bool,
    pub eligible: bool,
}

impl Operation for UpdatesPageInspect {
    const NAME: &'static str = names::UPDATES_PAGE_INSPECT;
    type Request = UpdatesPageInspectRequest;
    type Response = UpdatesPageInspectResponse;
}

pub struct UpdatesAssetsSelect;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesAssetsSelectRequest {
    pub html: String,
    pub tag: String,
    pub version: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReleaseAssetLink {
    pub name: String,
    pub download_uri: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesAssetsSelectResponse {
    pub package: ReleaseAssetLink,
    pub checksums: ReleaseAssetLink,
}

impl Operation for UpdatesAssetsSelect {
    const NAME: &'static str = names::UPDATES_ASSETS_SELECT;
    type Request = UpdatesAssetsSelectRequest;
    type Response = UpdatesAssetsSelectResponse;
}

pub struct UpdatesChecksumParse;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesChecksumParseRequest {
    pub text: String,
    pub asset_name: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesChecksumParseResponse {
    pub hash: String,
}

impl Operation for UpdatesChecksumParse {
    const NAME: &'static str = names::UPDATES_CHECKSUM_PARSE;
    type Request = UpdatesChecksumParseRequest;
    type Response = UpdatesChecksumParseResponse;
}

pub struct UpdatesPackageVerify;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesPackageVerifyRequest {
    pub file: String,
    pub expected: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesPackageVerifyResponse {
    pub status: String,
    #[serde(default)]
    pub sha256: Option<String>,
    #[serde(default)]
    pub message: Option<String>,
}

impl Operation for UpdatesPackageVerify {
    const NAME: &'static str = names::UPDATES_PACKAGE_VERIFY;
    type Request = UpdatesPackageVerifyRequest;
    type Response = UpdatesPackageVerifyResponse;
}

pub struct UpdatesCheckDecide;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesCheckDecideRequest {
    pub current_version: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub skipped_version: Option<String>,
    pub has_release: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub release_version: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesCheckDecideResponse {
    pub state: String,
    pub message: String,
}

impl Operation for UpdatesCheckDecide {
    const NAME: &'static str = names::UPDATES_CHECK_DECIDE;
    type Request = UpdatesCheckDecideRequest;
    type Response = UpdatesCheckDecideResponse;
}

pub struct UpdatesScheduleHint;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesScheduleHintRequest {
    pub state: String,
    pub has_release: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdatesScheduleHintResponse {
    #[serde(default)]
    pub show: bool,
    #[serde(default)]
    pub keep_previous: bool,
    #[serde(default)]
    pub text: String,
}

impl Operation for UpdatesScheduleHint {
    const NAME: &'static str = names::UPDATES_SCHEDULE_HINT;
    type Request = UpdatesScheduleHintRequest;
    type Response = UpdatesScheduleHintResponse;
}
