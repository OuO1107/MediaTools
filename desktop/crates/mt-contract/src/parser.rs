use crate::Operation;
use crate::ops::names;
use serde::{Deserialize, Serialize};
use serde_json::Value;

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct ParserMediaItem {
    #[serde(default, alias = "GroupKey")]
    pub group_key: String,
    #[serde(default, alias = "CoverGroupId")]
    pub cover_group_id: Option<String>,
    #[serde(default, alias = "CoverGroupScope")]
    pub cover_group_scope: Option<String>,
    #[serde(default, alias = "Name")]
    pub name: String,
    #[serde(default, alias = "Url")]
    pub url: String,
    #[serde(default, alias = "ThumbnailUrl")]
    pub thumbnail_url: String,
    #[serde(rename = "type", default, alias = "Type", alias = "mediaType")]
    pub media_type: String,
    #[serde(default, alias = "Quality")]
    pub quality: String,
    #[serde(default, alias = "Bitrate")]
    pub bitrate: String,
    #[serde(default, alias = "Format")]
    pub format: String,
    #[serde(default, alias = "Size")]
    pub size: String,
    #[serde(default, alias = "Id")]
    pub id: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserParseResponse {
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub additional_info: String,
    #[serde(default)]
    pub media_items: Vec<ParserMediaItem>,
    #[serde(default)]
    pub summary: String,
    #[serde(default)]
    pub used_image_fallback: bool,
    #[serde(default)]
    pub fallback_reason: String,
}

pub struct ParserLinksExtract;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserTextRequest {
    #[serde(default)]
    pub text: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserLinksExtractResponse {
    #[serde(default)]
    pub links: Vec<String>,
}

impl Operation for ParserLinksExtract {
    const NAME: &'static str = names::PARSER_LINKS_EXTRACT;
    type Request = ParserTextRequest;
    type Response = ParserLinksExtractResponse;
}

pub struct ParserSourceNormalize;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserSourceRequest {
    #[serde(default)]
    pub source: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserStringValueResponse {
    #[serde(default)]
    pub value: String,
}

impl Operation for ParserSourceNormalize {
    const NAME: &'static str = names::PARSER_SOURCE_NORMALIZE;
    type Request = ParserSourceRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserSourceIsWechatUrl;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserUrlRequest {
    #[serde(default)]
    pub url: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserBoolResponse {
    pub value: bool,
}

impl Operation for ParserSourceIsWechatUrl {
    const NAME: &'static str = names::PARSER_SOURCE_ISWECHATURL;
    type Request = ParserUrlRequest;
    type Response = ParserBoolResponse;
}

pub struct ParserApiEnvelope;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserApiEnvelopeRequest {
    pub status: i32,
    pub http_success: bool,
    #[serde(default)]
    pub body: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserApiEnvelopeResponse {
    pub success: bool,
    #[serde(default)]
    pub invalid_session: bool,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub data_json: Option<String>,
}

impl Operation for ParserApiEnvelope {
    const NAME: &'static str = names::PARSER_API_ENVELOPE;
    type Request = ParserApiEnvelopeRequest;
    type Response = ParserApiEnvelopeResponse;
}

pub struct ParserApiTransientEnvelope;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserApiTransientRequest {
    pub status: i32,
    #[serde(default)]
    pub message: String,
}

impl Operation for ParserApiTransientEnvelope {
    const NAME: &'static str = names::PARSER_API_TRANSIENTENVELOPE;
    type Request = ParserApiTransientRequest;
    type Response = ParserBoolResponse;
}

pub struct ParserResponseParse;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserJsonRequest {
    #[serde(default)]
    pub json: String,
}

impl Operation for ParserResponseParse {
    const NAME: &'static str = names::PARSER_RESPONSE_PARSE;
    type Request = ParserJsonRequest;
    type Response = ParserParseResponse;
}

pub struct ParserVideoJsonParse;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserVideoJsonParseResponse {
    pub ok: bool,
    #[serde(default)]
    pub error_kind: String,
    #[serde(default)]
    pub error_message: String,
    #[serde(default)]
    pub result: Option<ParserParseResponse>,
}

impl Operation for ParserVideoJsonParse {
    const NAME: &'static str = names::PARSER_VIDEOJSON_PARSE;
    type Request = ParserJsonRequest;
    type Response = ParserVideoJsonParseResponse;
}

pub struct ParserCliExtractJson;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserCliExtractJsonRequest {
    #[serde(default)]
    pub stdout: String,
}

impl Operation for ParserCliExtractJson {
    const NAME: &'static str = names::PARSER_CLI_EXTRACTJSON;
    type Request = ParserCliExtractJsonRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserCliFormatError;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserCliFormatErrorRequest {
    #[serde(default)]
    pub stderr: String,
    #[serde(default)]
    pub stdout: String,
    pub exit_code: i32,
}

impl Operation for ParserCliFormatError {
    const NAME: &'static str = names::PARSER_CLI_FORMATERROR;
    type Request = ParserCliFormatErrorRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserThumbInspect;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserThumbInspectResponse {
    pub valid: bool,
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default)]
    pub extension: String,
}

impl Operation for ParserThumbInspect {
    const NAME: &'static str = names::PARSER_THUMB_INSPECT;
    type Request = Value;
    type Response = ParserThumbInspectResponse;
}

pub struct ParserThumbCacheKey;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserThumbCacheKeyRequest {
    #[serde(default)]
    pub url: String,
    #[serde(default)]
    pub content_type: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserThumbCacheKeyResponse {
    #[serde(default)]
    pub hash: String,
    #[serde(default)]
    pub extension: String,
}

impl Operation for ParserThumbCacheKey {
    const NAME: &'static str = names::PARSER_THUMB_CACHEKEY;
    type Request = ParserThumbCacheKeyRequest;
    type Response = ParserThumbCacheKeyResponse;
}

pub struct ParserDownloadReferer;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserDownloadRefererRequest {
    #[serde(default)]
    pub url: String,
    #[serde(default)]
    pub original_link: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserOptStringResponse {
    #[serde(default)]
    pub value: Option<String>,
}

impl Operation for ParserDownloadReferer {
    const NAME: &'static str = names::PARSER_DOWNLOAD_REFERER;
    type Request = ParserDownloadRefererRequest;
    type Response = ParserOptStringResponse;
}

pub struct ParserDownloadProxyUri;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserDownloadProxyUriRequest {
    pub url: String,
    #[serde(default)]
    pub original_link: String,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub item_name: String,
    #[serde(default)]
    pub item_type: String,
}

impl Operation for ParserDownloadProxyUri {
    const NAME: &'static str = names::PARSER_DOWNLOAD_PROXYURI;
    type Request = ParserDownloadProxyUriRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserDownloadFinalExtension;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserDownloadFinalExtRequest {
    #[serde(default)]
    pub format: String,
    #[serde(default)]
    pub url: String,
    #[serde(default)]
    pub disposition_name: String,
    #[serde(default)]
    pub content_type: String,
}

impl Operation for ParserDownloadFinalExtension {
    const NAME: &'static str = names::PARSER_DOWNLOAD_FINALEXTENSION;
    type Request = ParserDownloadFinalExtRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserDownloadBaseName;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserDownloadBaseNameRequest {
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub item_name: String,
}

impl Operation for ParserDownloadBaseName {
    const NAME: &'static str = names::PARSER_DOWNLOAD_BASENAME;
    type Request = ParserDownloadBaseNameRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserDownloadSanitizeFilename;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserStringValueRequest {
    #[serde(default)]
    pub value: String,
}

impl Operation for ParserDownloadSanitizeFilename {
    const NAME: &'static str = names::PARSER_DOWNLOAD_SANITIZEFILENAME;
    type Request = ParserStringValueRequest;
    type Response = ParserStringValueResponse;
}

pub struct ParserModelsCredentialsError;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserCredentialsRequest {
    #[serde(default)]
    pub email: String,
    #[serde(default)]
    pub password: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParserOptErrorResponse {
    #[serde(default)]
    pub error: Option<String>,
}

impl Operation for ParserModelsCredentialsError {
    const NAME: &'static str = names::PARSER_MODELS_CREDENTIALSERROR;
    type Request = ParserCredentialsRequest;
    type Response = ParserOptErrorResponse;
}
