use crate::Operation;
use crate::batch::ItemOutcome;
use crate::ops::names;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use serde_json::Value;

/// 格式转换媒体大类（与旧版 C# `FormatMediaCategory` 整数枚举 0..=3 完全一致）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum FormatMediaCategory {
    Audio = 0,
    Video = 1,
    Image = 2,
    EncryptedMusic = 3,
}

impl FormatMediaCategory {
    pub fn as_backend_str(self) -> &'static str {
        match self {
            Self::Audio => "audio",
            Self::Video => "video",
            Self::Image => "image",
            Self::EncryptedMusic => "encrypted",
        }
    }

    pub fn from_backend_str(s: &str) -> Option<Self> {
        match s.to_ascii_lowercase().as_str() {
            "audio" => Some(Self::Audio),
            "video" => Some(Self::Video),
            "image" => Some(Self::Image),
            "encrypted" | "encryptedmusic" => Some(Self::EncryptedMusic),
            _ => None,
        }
    }

    pub fn display_name(self) -> &'static str {
        match self {
            Self::Audio => "音频",
            Self::Video => "视频",
            Self::Image => "图片",
            Self::EncryptedMusic => "加密音乐",
        }
    }
}

impl Serialize for FormatMediaCategory {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_u8(*self as u8)
    }
}

impl<'de> Deserialize<'de> for FormatMediaCategory {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let v = Value::deserialize(deserializer)?;
        if let Some(n) = v.as_i64() {
            return Ok(match n {
                0 => Self::Audio,
                1 => Self::Video,
                2 => Self::Image,
                3 => Self::EncryptedMusic,
                _ => Self::Audio,
            });
        }
        if let Some(s) = v.as_str() {
            return Ok(Self::from_backend_str(s).unwrap_or(Self::Audio));
        }
        Ok(Self::Audio)
    }
}

pub struct FormatCatalogClassify;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogClassifyRequest {
    pub path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogClassifyResponse {
    #[serde(default)]
    pub category: Option<String>,
    #[serde(default)]
    pub badge: String,
}

impl Operation for FormatCatalogClassify {
    const NAME: &'static str = names::FORMAT_CATALOG_CLASSIFY;
    type Request = FormatCatalogClassifyRequest;
    type Response = FormatCatalogClassifyResponse;
}

pub struct FormatCatalogTargets;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogTargetsRequest {
    pub category: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FormatTargetSpec {
    pub id: String,
    pub extension: String,
    pub short_name: String,
    #[serde(default)]
    pub display_label: String,
    pub is_lossless: bool,
    #[serde(default)]
    pub is_audio_extraction: bool,
    #[serde(default)]
    pub is_original_restore: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogTargetsResponse {
    pub targets: Vec<FormatTargetSpec>,
}

impl Operation for FormatCatalogTargets {
    const NAME: &'static str = names::FORMAT_CATALOG_TARGETS;
    type Request = FormatCatalogTargetsRequest;
    type Response = FormatCatalogTargetsResponse;
}

pub struct FormatCatalogDefault;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatPreferences {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub audio_target_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub video_target_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub image_target_id: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogDefaultRequest {
    pub category: String,
    pub source_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub preferences: Option<FormatPreferences>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogDefaultResponse {
    pub target_id: String,
}

impl Operation for FormatCatalogDefault {
    const NAME: &'static str = names::FORMAT_CATALOG_DEFAULT;
    type Request = FormatCatalogDefaultRequest;
    type Response = FormatCatalogDefaultResponse;
}

pub struct FormatCatalogTranscode;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogTranscodeRequest {
    pub category: String,
    pub source_path: String,
    pub target_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stream_info: Option<StreamInfo>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatBoolResponse {
    pub value: bool,
}

impl Operation for FormatCatalogTranscode {
    const NAME: &'static str = names::FORMAT_CATALOG_TRANSCODE;
    type Request = FormatCatalogTranscodeRequest;
    type Response = FormatBoolResponse;
}

pub struct FormatCatalogExpand;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogExpandRequest {
    pub paths: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatCatalogExpandResponse {
    pub files: Vec<String>,
}

impl Operation for FormatCatalogExpand {
    const NAME: &'static str = names::FORMAT_CATALOG_EXPAND;
    type Request = FormatCatalogExpandRequest;
    type Response = FormatCatalogExpandResponse;
}

pub struct FormatPathOutputDir;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatPathOutputDirRequest {
    pub source_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub configured_output_directory: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatPathResponse {
    pub path: String,
}

impl Operation for FormatPathOutputDir {
    const NAME: &'static str = names::FORMAT_PATH_OUTPUTDIR;
    type Request = FormatPathOutputDirRequest;
    type Response = FormatPathResponse;
}

pub struct FormatPathResolve;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatPathResolveRequest {
    pub source_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub configured_output_directory: Option<String>,
    pub target_extension: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub reserved: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stem_override: Option<String>,
}

impl Operation for FormatPathResolve {
    const NAME: &'static str = names::FORMAT_PATH_RESOLVE;
    type Request = FormatPathResolveRequest;
    type Response = FormatPathResponse;
}

pub struct FormatHistoryLoad;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatHistoryLoadRequest {
    pub candidates: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatHistoryLoadResponse {
    #[serde(default)]
    pub path: Option<String>,
    #[serde(default)]
    pub entries: Vec<Value>,
}

impl Operation for FormatHistoryLoad {
    const NAME: &'static str = names::FORMAT_HISTORY_LOAD;
    type Request = FormatHistoryLoadRequest;
    type Response = FormatHistoryLoadResponse;
}

pub struct FormatHistorySave;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatHistorySaveRequest {
    pub paths: Vec<String>,
    pub entries_json: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatHistorySaveFailure {
    pub path: String,
    pub kind: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatHistorySaveResponse {
    #[serde(default)]
    pub succeeded_path: Option<String>,
    #[serde(default)]
    pub failures: Vec<FormatHistorySaveFailure>,
}

impl Operation for FormatHistorySave {
    const NAME: &'static str = names::FORMAT_HISTORY_SAVE;
    type Request = FormatHistorySaveRequest;
    type Response = FormatHistorySaveResponse;
}

/// 格式转换历史条目（与旧版 WinUI PascalCase JSON 完全兼容，`Category` 为 0..3 整数）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
pub struct FormatConvertHistoryEntry {
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub created_at: String,
    #[serde(default)]
    pub source_path: String,
    #[serde(default)]
    pub output_path: String,
    #[serde(default)]
    pub file_name: String,
    #[serde(default = "default_audio_cat")]
    pub category: FormatMediaCategory,
    #[serde(default)]
    pub source_format_badge: String,
    #[serde(default)]
    pub target_id: String,
    #[serde(default)]
    pub target_label: String,
    #[serde(default)]
    pub succeeded: bool,
    #[serde(default)]
    pub used_transcode: bool,
    #[serde(default)]
    pub summary: String,
    #[serde(default)]
    pub output_bytes: i64,
}

fn default_audio_cat() -> FormatMediaCategory {
    FormatMediaCategory::Audio
}

pub struct FormatProbe;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatProbeRequest {
    pub source_path: String,
    pub ffprobe_path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct StreamInfo {
    #[serde(default)]
    pub probed: bool,
    #[serde(default)]
    pub duration_seconds: f64,
    #[serde(default)]
    pub video_codec: String,
    #[serde(default)]
    pub audio_codec: String,
    #[serde(default)]
    pub has_video: bool,
    #[serde(default)]
    pub has_audio: bool,
    #[serde(default)]
    pub audio_bits_per_sample: i32,
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
}

impl Operation for FormatProbe {
    const NAME: &'static str = names::FORMAT_PROBE;
    type Request = FormatProbeRequest;
    type Response = StreamInfo;
}

pub struct FormatConvert;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatConvertTarget {
    pub id: String,
    pub extension: String,
    pub short_name: String,
    pub is_lossless: bool,
    #[serde(default)]
    pub is_audio_extraction: bool,
}

impl From<&FormatTargetSpec> for FormatConvertTarget {
    fn from(spec: &FormatTargetSpec) -> Self {
        Self {
            id: spec.id.clone(),
            extension: spec.extension.clone(),
            short_name: spec.short_name.clone(),
            is_lossless: spec.is_lossless,
            is_audio_extraction: spec.is_audio_extraction,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatConvertRequest {
    pub source_path: String,
    pub category: String,
    pub target: FormatConvertTarget,
    pub final_path: String,
    pub ffmpeg_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stream_info: Option<StreamInfo>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct FormatConvertProgress {
    pub percent: f64,
    pub stage_text: String,
    pub used_transcode: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FormatConvertResult {
    pub success: bool,
    pub cancelled: bool,
    #[serde(default)]
    pub output_path: String,
    #[serde(default)]
    pub output_extension: String,
    #[serde(default)]
    pub used_transcode: bool,
    #[serde(default)]
    pub summary_text: String,
    #[serde(default)]
    pub error_message: String,
    #[serde(default)]
    pub published: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatConvertResponse {
    pub result: FormatConvertResult,
}

impl FormatConvertResponse {
    /// 转换信封成功不等于业务成功；且发布落盘后收到的取消仍算成功（FOUNDATION §2.5）。
    pub fn into_outcome(self) -> ItemOutcome<FormatConvertResult> {
        let r = self.result;
        if r.published || r.success {
            ItemOutcome::Done(r)
        } else if r.cancelled {
            ItemOutcome::Cancelled
        } else {
            let msg = if r.error_message.is_empty() {
                "转换失败。".to_string()
            } else {
                r.error_message
            };
            ItemOutcome::Failed(msg)
        }
    }
}

impl Operation for FormatConvert {
    const NAME: &'static str = names::FORMAT_CONVERT;
    type Request = FormatConvertRequest;
    type Response = FormatConvertResponse;
}

pub struct FormatImagesConvert;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatImageConvertItem {
    pub index: i64,
    pub source_path: String,
    pub target_id: String,
    pub target_extension: String,
    pub short_name: String,
    pub is_lossless: bool,
    pub final_path: String,
    pub ffmpeg_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatImagesConvertRequest {
    pub items: Vec<FormatImageConvertItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct FormatImageBatchProgress {
    pub index: i64,
    pub percent: f64,
    pub stage_text: String,
    pub used_transcode: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FormatImageBatchResult {
    pub index: i64,
    pub success: bool,
    pub cancelled: bool,
    #[serde(default)]
    pub output_path: String,
    #[serde(default)]
    pub output_extension: String,
    #[serde(default)]
    pub used_transcode: bool,
    #[serde(default)]
    pub summary_text: String,
    #[serde(default)]
    pub error_message: String,
    #[serde(default)]
    pub published: bool,
}

impl FormatImageBatchResult {
    pub fn into_outcome(self) -> ItemOutcome<FormatConvertResult> {
        FormatConvertResponse {
            result: FormatConvertResult {
                success: self.success,
                cancelled: self.cancelled,
                output_path: self.output_path,
                output_extension: self.output_extension,
                used_transcode: self.used_transcode,
                summary_text: self.summary_text,
                error_message: self.error_message,
                published: self.published,
            },
        }
        .into_outcome()
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormatImagesConvertResponse {
    pub results: Vec<FormatImageBatchResult>,
}

impl Operation for FormatImagesConvert {
    const NAME: &'static str = names::FORMAT_IMAGES_CONVERT;
    type Request = FormatImagesConvertRequest;
    type Response = FormatImagesConvertResponse;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn published_convert_result_beats_cancel() {
        let resp = FormatConvertResponse {
            result: FormatConvertResult {
                success: false,
                cancelled: true,
                output_path: "D:\\out.flac".into(),
                output_extension: ".flac".into(),
                used_transcode: false,
                summary_text: "完成".into(),
                error_message: String::new(),
                published: true,
            },
        };
        assert!(matches!(resp.into_outcome(), ItemOutcome::Done(_)));
    }

    #[test]
    fn history_entry_roundtrips_integer_category() {
        let raw = r#"{"Id":"abc","CreatedAt":"2026-12-31T08:00:00+08:00","SourcePath":"a.ncm","OutputPath":"a.flac","FileName":"a.ncm","Category":3,"SourceFormatBadge":"NCM","TargetId":"restore","TargetLabel":"原样还原","Succeeded":true,"UsedTranscode":false,"Summary":"无损还原 · FLAC","OutputBytes":1234}"#;
        let entry: FormatConvertHistoryEntry = serde_json::from_str(raw).expect("parse history");
        assert_eq!(entry.category, FormatMediaCategory::EncryptedMusic);
        let back = serde_json::to_string(&entry).expect("ser history");
        assert!(back.contains(r#""Category":3"#));
    }
}
