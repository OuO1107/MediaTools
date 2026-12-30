use crate::Operation;
use crate::batch::ItemOutcome;
use crate::ops::names;
use serde::{Deserialize, Serialize};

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
}
