//! 普通音视频/图片格式转换服务层：目录/兼容性判定、路径规划、历史持久化、
//! 探测、转换与图片批处理。加密音乐分支保留在 C# 侧原接缝中。

mod convert;

use crate::media::run_tool;
use crate::{Cancellation, Handler, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::collections::{HashMap, HashSet};
use std::ffi::OsStr;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("format.catalog.classify", op_classify),
    ("format.catalog.targets", op_targets),
    ("format.catalog.default", op_default),
    ("format.catalog.transcode", op_transcode),
    ("format.catalog.remux", op_remux),
    ("format.catalog.videocodec", op_video_codec),
    ("format.catalog.audiocodec", op_audio_codec),
    ("format.catalog.display", op_display),
    ("format.catalog.expand", op_expand),
    ("format.path.outputdir", op_output_dir),
    ("format.path.normalize", op_normalize),
    ("format.path.resolve", op_resolve),
    ("format.path.temp", op_temp),
    ("format.history.load", op_history_load),
    ("format.history.save", op_history_save),
    ("format.probe", op_probe),
    ("format.probe.parse", op_probe_parse),
    ("format.convert", convert::op_convert),
    ("format.images.convert", convert::op_images_batch),
];

fn failure(message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(message.into())
}

static GUID_COUNTER: AtomicU64 = AtomicU64::new(1);

pub(crate) fn new_guid_n() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    let c = GUID_COUNTER.fetch_add(1, Ordering::Relaxed) as u128;
    let mut x = nanos ^ ((c as u128) << 64) ^ 0x9e3779b97f4a7c15u128;
    x ^= x >> 33;
    x = x.wrapping_mul(0xff51afd7ed558ccdu128);
    x ^= x >> 33;
    let mut b = x.to_be_bytes();
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    b.iter().map(|v| format!("{v:02x}")).collect()
}

pub(crate) fn full_path_windows(input: &str) -> Option<String> {
    if input.is_empty() {
        return None;
    }
    let mut s = input.replace('/', "\\");
    let bytes = s.as_bytes();
    let drive_abs = bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && bytes[2] == b'\\';
    let unc = s.starts_with("\\\\");
    if !drive_abs && !unc {
        let cwd = std::env::current_dir().ok()?.to_string_lossy().replace('/', "\\");
        let cwd = cwd.trim_end_matches('\\');
        s = format!("{cwd}\\{s}");
    }
    let s_bytes = s.as_bytes();
    let drive_now = s_bytes.len() >= 3
        && s_bytes[0].is_ascii_alphabetic()
        && s_bytes[1] == b':'
        && s_bytes[2] == b'\\';
    let unc_now = s.starts_with("\\\\");
    let prefix_len = if drive_now {
        3
    } else if unc_now {
        2
    } else {
        0
    };
    let (prefix, rest) = s.split_at(prefix_len);
    let mut parts: Vec<&str> = Vec::new();
    for part in rest.split('\\') {
        if part.is_empty() || part == "." {
            continue;
        }
        if part == ".." {
            parts.pop();
            continue;
        }
        parts.push(part);
    }
    if drive_now {
        Some(format!("{}{}", prefix, parts.join("\\")))
    } else if unc_now {
        Some(format!("\\\\{}", parts.join("\\")))
    } else {
        Some(format!("{}{}", prefix, parts.join("\\")))
    }
}

pub(crate) fn parent_dir(path: &str) -> Option<String> {
    let trimmed = path.trim_end_matches('\\');
    let Some(idx) = trimmed.rfind('\\') else {
        return None;
    };
    if idx == 2 && trimmed.as_bytes().get(1) == Some(&b':') {
        return Some(trimmed[..3].to_string());
    }
    if idx == 0 {
        return Some(trimmed[..1].to_string());
    }
    Some(trimmed[..idx].to_string())
}

fn current_dir_string() -> String {
    std::env::current_dir()
        .map(|p| p.to_string_lossy().replace('/', "\\"))
        .unwrap_or_else(|_| ".".to_string())
}

fn file_name_component(path: &str) -> &str {
    path.rsplit(['\\', '/']).next().unwrap_or(path)
}

fn file_stem_component(path: &str) -> String {
    let name = file_name_component(path);
    match name.rfind('.') {
        Some(0) | None => name.to_string(),
        Some(pos) => name[..pos].to_string(),
    }
}

pub(crate) fn extension_lower(path: &str) -> String {
    let name = file_name_component(path);
    match name.rfind('.') {
        Some(0) | None => String::new(),
        Some(pos) => name[pos..].to_ascii_lowercase(),
    }
}

fn normalize_extension(ext: &str) -> String {
    if ext.trim().is_empty() {
        return String::new();
    }
    if ext.starts_with('.') {
        ext.to_ascii_lowercase()
    } else {
        format!(".{}", ext.to_ascii_lowercase())
    }
}

#[derive(Clone)]
pub(crate) struct TargetDef {
    pub(crate) id: &'static str,
    pub(crate) extension: &'static str,
    pub(crate) short_name: &'static str,
    pub(crate) display_label: &'static str,
    pub(crate) is_lossless: bool,
    pub(crate) is_audio_extraction: bool,
    pub(crate) is_original_restore: bool,
}

impl TargetDef {
    fn to_json(&self) -> Value {
        json!({
            "id": self.id,
            "extension": self.extension,
            "shortName": self.short_name,
            "displayLabel": self.display_label,
            "isLossless": self.is_lossless,
            "isAudioExtraction": self.is_audio_extraction,
            "isOriginalRestore": self.is_original_restore
        })
    }
}

fn target_defs(category: &str) -> Vec<TargetDef> {
    match category {
        "audio" => vec![
            TargetDef { id: "flac", extension: ".flac", short_name: "FLAC", display_label: "FLAC · 无损", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "wav", extension: ".wav", short_name: "WAV", display_label: "WAV · 无损", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "mp3", extension: ".mp3", short_name: "MP3", display_label: "MP3 · 有损", is_lossless: false, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "aac", extension: ".aac", short_name: "AAC", display_label: "AAC · 有损", is_lossless: false, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "ogg", extension: ".ogg", short_name: "OGG", display_label: "OGG · 有损", is_lossless: false, is_audio_extraction: false, is_original_restore: false },
        ],
        "video" => vec![
            TargetDef { id: "mkv", extension: ".mkv", short_name: "MKV", display_label: "MKV · 无损换封装", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "mp4", extension: ".mp4", short_name: "MP4", display_label: "MP4 · 无损优先", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "mov", extension: ".mov", short_name: "MOV", display_label: "MOV · 无损优先", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "webm", extension: ".webm", short_name: "WebM", display_label: "WebM · 兼容封装", is_lossless: false, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "extract:flac", extension: ".flac", short_name: "FLAC", display_label: "提取 FLAC · 无损", is_lossless: true, is_audio_extraction: true, is_original_restore: false },
            TargetDef { id: "extract:wav", extension: ".wav", short_name: "WAV", display_label: "提取 WAV · 无损", is_lossless: true, is_audio_extraction: true, is_original_restore: false },
            TargetDef { id: "extract:mp3", extension: ".mp3", short_name: "MP3", display_label: "提取 MP3 · 有损", is_lossless: false, is_audio_extraction: true, is_original_restore: false },
            TargetDef { id: "extract:aac", extension: ".aac", short_name: "AAC", display_label: "提取 AAC · 有损", is_lossless: false, is_audio_extraction: true, is_original_restore: false },
            TargetDef { id: "extract:ogg", extension: ".ogg", short_name: "OGG", display_label: "提取 OGG · 有损", is_lossless: false, is_audio_extraction: true, is_original_restore: false },
        ],
        "image" => vec![
            TargetDef { id: "png", extension: ".png", short_name: "PNG", display_label: "PNG · 无损", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "webp-lossless", extension: ".webp", short_name: "WebP", display_label: "WebP · 无损", is_lossless: true, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "webp", extension: ".webp", short_name: "WebP", display_label: "WebP · 有损", is_lossless: false, is_audio_extraction: false, is_original_restore: false },
            TargetDef { id: "jpg", extension: ".jpg", short_name: "JPG", display_label: "JPG · 有损", is_lossless: false, is_audio_extraction: false, is_original_restore: false },
        ],
        _ => Vec::new(),
    }
}

fn find_target(category: &str, target_id: &str) -> Option<TargetDef> {
    let trimmed = target_id.trim();
    if trimmed.is_empty() {
        return None;
    }
    target_defs(category)
        .into_iter()
        .find(|t| t.id.eq_ignore_ascii_case(trimmed))
}

fn is_same_format(source_ext: &str, target_ext: &str) -> bool {
    if target_ext.is_empty() {
        return false;
    }
    if source_ext.eq_ignore_ascii_case(target_ext) {
        return true;
    }
    matches!(source_ext, ".jpg" | ".jpeg") && matches!(target_ext, ".jpg" | ".jpeg")
}

fn is_video_codec_compatible(video_codec: &str, container: &str) -> bool {
    let vc = video_codec.trim().to_ascii_lowercase();
    match container {
        "mkv" => true,
        "mp4" => matches!(vc.as_str(), "h264" | "hevc" | "h265" | "mpeg4" | "av1" | "vp9" | "mjpeg" | "mpeg2video"),
        "mov" => matches!(vc.as_str(), "h264" | "hevc" | "h265" | "prores" | "dnxhd" | "mjpeg" | "mpeg4" | "mpeg2video"),
        "webm" => matches!(vc.as_str(), "vp8" | "vp9" | "av1"),
        _ => false,
    }
}

fn is_audio_codec_compatible(audio_codec: &str, container: &str) -> bool {
    let ac = audio_codec.trim().to_ascii_lowercase();
    match container {
        "mkv" => true,
        "mp4" => matches!(ac.as_str(), "aac" | "mp3" | "ac3" | "eac3" | "alac" | "opus" | "flac"),
        "mov" => matches!(ac.as_str(), "aac" | "mp3" | "alac" | "ac3") || ac.starts_with("pcm_"),
        "webm" => matches!(ac.as_str(), "opus" | "vorbis"),
        _ => false,
    }
}

pub(crate) fn can_remux_streams(
    video_codec: Option<&str>,
    audio_codec: Option<&str>,
    has_video: bool,
    has_audio: bool,
    container: &str,
) -> bool {
    let vc = video_codec.unwrap_or("").trim();
    let ac = audio_codec.unwrap_or("").trim();
    let container = container.trim().to_ascii_lowercase();
    let video_ok = !has_video || vc.is_empty() || is_video_codec_compatible(vc, &container);
    let audio_ok = !has_audio || ac.is_empty() || is_audio_codec_compatible(ac, &container);
    video_ok && audio_ok
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct StreamInfo {
    pub(crate) probed: bool,
    pub(crate) duration_seconds: f64,
    pub(crate) video_codec: String,
    pub(crate) audio_codec: String,
    pub(crate) has_video: bool,
    pub(crate) has_audio: bool,
    pub(crate) audio_bits_per_sample: i32,
    pub(crate) width: i32,
    pub(crate) height: i32,
}

impl StreamInfo {
    pub(crate) fn empty() -> Self {
        Self::default()
    }
}

fn req_str<'a>(payload: &'a Value, key: &str) -> Option<&'a str> {
    payload.get(key).and_then(Value::as_str)
}

fn bool_response(value: bool) -> Value {
    json!({ "value": value })
}

fn op_classify(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let path = req_str(&payload, "path").unwrap_or("");
    if path.trim().is_empty() {
        return Ok(json!({ "category": Value::Null, "badge": "" }));
    }
    let ext = extension_lower(path);
    if ext.is_empty() {
        return Ok(json!({ "category": Value::Null, "badge": "" }));
    }
    let category = match ext.as_str() {
        ".mp3" | ".wav" | ".flac" | ".aac" | ".ogg" | ".m4a" | ".opus" | ".wma" | ".aif" | ".aiff" | ".ape" | ".alac" | ".amr" => Some("audio"),
        ".mp4" | ".mov" | ".mkv" | ".webm" | ".avi" | ".flv" | ".wmv" | ".m4v" | ".ts" | ".m2ts" | ".mts" | ".mpg" | ".mpeg" | ".3gp" => Some("video"),
        ".jpg" | ".jpeg" | ".png" | ".webp" | ".bmp" | ".tif" | ".tiff" | ".gif" | ".jfif" | ".heic" | ".heif" | ".avif" => Some("image"),
        _ => None,
    };
    let Some(category) = category else {
        return Ok(json!({ "category": Value::Null, "badge": "" }));
    };
    let badge = ext.trim_start_matches('.').to_ascii_uppercase();
    Ok(json!({ "category": category, "badge": badge }))
}

fn op_targets(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let category = req_str(&payload, "category").unwrap_or("");
    let targets: Vec<Value> = target_defs(category).iter().map(TargetDef::to_json).collect();
    Ok(json!({ "targets": targets }))
}

fn op_default(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let category = req_str(&payload, "category").unwrap_or("");
    let source_path = req_str(&payload, "sourcePath").unwrap_or("");
    let source_ext = extension_lower(source_path);
    let prefs = payload.get("preferences");
    let pref = |key: &str| prefs.and_then(|p| p.get(key)).and_then(Value::as_str).unwrap_or("");
    let selected = match category {
        "audio" => {
            if let Some(pref_audio) = find_target(category, pref("audioTargetId")) {
                if !is_same_format(&source_ext, pref_audio.extension) {
                    pref_audio.id.to_string()
                } else if source_ext == ".flac" { "wav".to_string() } else { "flac".to_string() }
            } else if source_ext == ".flac" { "wav".to_string() } else { "flac".to_string() }
        }
        "image" => {
            if let Some(pref_image) = find_target(category, pref("imageTargetId")) {
                if !is_same_format(&source_ext, pref_image.extension) {
                    pref_image.id.to_string()
                } else if source_ext == ".png" { "webp-lossless".to_string() } else { "png".to_string() }
            } else if source_ext == ".png" { "webp-lossless".to_string() } else { "png".to_string() }
        }
        "video" => {
            if let Some(pref_video) = find_target(category, pref("videoTargetId")) {
                if pref_video.is_audio_extraction || !is_same_format(&source_ext, pref_video.extension) {
                    pref_video.id.to_string()
                } else {
                    video_default_for_ext(&source_ext)
                }
            } else {
                video_default_for_ext(&source_ext)
            }
        }
        _ => String::new(),
    };
    Ok(json!({ "targetId": selected }))
}

fn video_default_for_ext(source_ext: &str) -> String {
    match source_ext {
        ".mp4" | ".webm" => "mkv".to_string(),
        _ => "mp4".to_string(),
    }
}

fn op_transcode(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let category = req_str(&payload, "category").unwrap_or("");
    if category != "video" {
        return Ok(bool_response(false));
    }
    let target_id = req_str(&payload, "targetId").unwrap_or("");
    let Some(target) = find_target("video", target_id) else {
        return Ok(bool_response(false));
    };
    if target.is_audio_extraction {
        return Ok(bool_response(false));
    }
    let container = target.id.to_ascii_lowercase();
    let stream_info = payload
        .get("streamInfo")
        .filter(|v| v.is_object())
        .and_then(|v| serde_json::from_value::<StreamInfo>(v.clone()).ok());
    if let Some(info) = stream_info.filter(|s| s.probed) {
        let value = !can_remux_streams(
            Some(&info.video_codec),
            Some(&info.audio_codec),
            info.has_video,
            info.has_audio,
            &container,
        );
        return Ok(bool_response(value));
    }
    let source_ext = extension_lower(req_str(&payload, "sourcePath").unwrap_or(""));
    let value = if container == "mkv" {
        false
    } else if container == "webm" {
        source_ext != ".webm"
    } else if container == "mp4" || container == "mov" {
        matches!(source_ext.as_str(), ".webm" | ".wmv" | ".avi" | ".flv")
    } else {
        false
    };
    Ok(bool_response(value))
}

fn op_remux(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let value = can_remux_streams(
        req_str(&payload, "videoCodec"),
        req_str(&payload, "audioCodec"),
        payload.get("hasVideo").and_then(Value::as_bool).unwrap_or(false),
        payload.get("hasAudio").and_then(Value::as_bool).unwrap_or(false),
        req_str(&payload, "targetContainer").unwrap_or(""),
    );
    Ok(bool_response(value))
}

fn op_video_codec(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let value = is_video_codec_compatible(
        req_str(&payload, "videoCodec").unwrap_or(""),
        req_str(&payload, "targetContainer").unwrap_or(""),
    );
    Ok(bool_response(value))
}

fn op_audio_codec(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let value = is_audio_codec_compatible(
        req_str(&payload, "audioCodec").unwrap_or(""),
        req_str(&payload, "targetContainer").unwrap_or(""),
    );
    Ok(bool_response(value))
}

fn op_display(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let category = req_str(&payload, "category").unwrap_or("");
    let value = match category {
        "audio" => "音频",
        "video" => "视频",
        "image" => "图片",
        _ => "其他",
    };
    Ok(json!({ "value": value }))
}

fn op_expand(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let inputs: Vec<String> = payload
        .get("paths")
        .and_then(Value::as_array)
        .map(|items| items.iter().filter_map(Value::as_str).map(str::to_string).collect())
        .unwrap_or_default();
    let mut results: Vec<String> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    let mut add_file = |file: &str| {
        let Some(full) = full_path_windows(file) else { return; };
        if seen.insert(full.to_lowercase()) {
            results.push(full);
        }
    };
    for raw in inputs {
        if raw.trim().is_empty() {
            continue;
        }
        let path = Path::new(&raw);
        if path.is_file() {
            add_file(&raw);
        } else if path.is_dir() {
            let Some(root) = full_path_windows(&raw) else { continue; };
            let mut stack: Vec<String> = vec![root];
            while let Some(current) = stack.pop() {
                let read = match fs::read_dir(&current) {
                    Ok(entries) => entries,
                    Err(_) => continue,
                };
                let mut files: Vec<String> = Vec::new();
                let mut dirs: Vec<String> = Vec::new();
                for entry in read.flatten() {
                    let Ok(file_type) = entry.file_type() else { continue; };
                    let name = entry.file_name().to_string_lossy().to_string();
                    let child = if current.ends_with('\\') {
                        format!("{current}{name}")
                    } else {
                        format!("{current}\\{name}")
                    };
                    if file_type.is_file() {
                        files.push(child);
                    } else if file_type.is_dir() {
                        let meta = match entry.metadata() {
                            Ok(meta) => meta,
                            Err(_) => continue,
                        };
                        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
                        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                            continue;
                        }
                        dirs.push(child);
                    }
                }
                for file in files {
                    add_file(&file);
                }
                for dir in dirs {
                    stack.push(dir);
                }
            }
        }
    }
    Ok(json!({ "files": results }))
}

fn op_output_dir(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let source = req_str(&payload, "sourcePath").unwrap_or("");
    let configured = req_str(&payload, "configuredOutputDirectory").unwrap_or("");
    let output_dir = if !configured.trim().is_empty() {
        full_path_windows(configured.trim()).ok_or_else(|| failure("输出目录无效。"))?
    } else {
        let normalized = full_path_windows(source).ok_or_else(|| failure("源路径无效。"))?;
        parent_dir(&normalized).unwrap_or_else(current_dir_string)
    };
    Ok(json!({ "path": output_dir }))
}

fn op_normalize(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let path = req_str(&payload, "path").unwrap_or("");
    let normalized = full_path_windows(path).ok_or_else(|| failure("路径无效。"))?;
    Ok(json!({ "path": normalized }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ResolveRequest {
    #[serde(default)]
    source_path: String,
    #[serde(default)]
    configured_output_directory: Option<String>,
    #[serde(default)]
    target_extension: Option<String>,
    #[serde(default)]
    reserved: Option<Vec<String>>,
    #[serde(default)]
    stem_override: Option<String>,
}

fn op_resolve(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ResolveRequest = serde_json::from_value(payload)
        .map_err(|e| failure(format!("路径规划请求无效：{e}")))?;
    let normalized_source = full_path_windows(&request.source_path)
        .ok_or_else(|| failure("源路径无效。"))?;
    let configured = request.configured_output_directory.unwrap_or_default();
    let output_dir = if !configured.trim().is_empty() {
        full_path_windows(configured.trim()).ok_or_else(|| failure("输出目录无效。"))?
    } else {
        parent_dir(&normalized_source).unwrap_or_else(current_dir_string)
    };
    let override_stem = request.stem_override.unwrap_or_default();
    let mut stem = if !override_stem.trim().is_empty() {
        override_stem
    } else {
        file_stem_component(&normalized_source)
    };
    if stem.trim().is_empty() {
        stem = "converted".to_string();
    }
    let ext = normalize_extension(request.target_extension.as_deref().unwrap_or(""));
    let reserved: HashSet<String> = request
        .reserved
        .unwrap_or_default()
        .into_iter()
        .filter_map(|p| full_path_windows(&p).map(|v| v.to_lowercase()))
        .collect();
    let conflict = |candidate: &str| -> bool {
        if candidate.eq_ignore_ascii_case(&normalized_source) {
            return true;
        }
        if reserved.contains(&candidate.to_lowercase()) {
            return true;
        }
        Path::new(candidate).is_file()
    };
    let mut candidate = format!("{}\\{}{}", output_dir.trim_end_matches('\\'), stem, ext);
    if !conflict(&candidate) {
        return Ok(json!({ "path": candidate }));
    }
    for index in 1..100_000 {
        candidate = format!("{}\\{}_{}{}", output_dir.trim_end_matches('\\'), stem, index, ext);
        if !conflict(&candidate) {
            return Ok(json!({ "path": candidate }));
        }
    }
    candidate = format!(
        "{}\\{}_{}{}",
        output_dir.trim_end_matches('\\'),
        stem,
        new_guid_n(),
        ext
    );
    Ok(json!({ "path": candidate }))
}

fn op_temp(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let final_path = req_str(&payload, "finalOutputPath").unwrap_or("");
    let dir = parent_dir(final_path).unwrap_or_else(current_dir_string);
    let ext = normalize_extension(req_str(&payload, "extensionForMuxer").unwrap_or(""));
    let ext = if ext.is_empty() { ".tmp".to_string() } else { ext };
    let path = format!(
        "{}\\.mtconv_{}{}",
        dir.trim_end_matches('\\'),
        new_guid_n(),
        ext
    );
    Ok(json!({ "path": path }))
}

// ---------- history ----------

fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let y = if month <= 2 { year - 1 } else { year };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let mp = month + if month > 2 { -3 } else { 9 };
    let doy = (153 * mp + 2) / 5 + day - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146097 + doe - 719468
}

fn parse_created_at_nanos(text: &str) -> Option<i128> {
    let bytes = text.as_bytes();
    if bytes.len() < 19 {
        return None;
    }
    if bytes[4] != b'-' || bytes[7] != b'-' || (bytes[10] != b'T' && bytes[10] != b' ') || bytes[13] != b':' || bytes[16] != b':' {
        return None;
    }
    let num = |start: usize, len: usize| -> Option<i64> {
        text.get(start..start + len)?.parse::<i64>().ok()
    };
    let year = num(0, 4)?;
    let month = num(5, 2)?;
    let day = num(8, 2)?;
    let hour = num(11, 2)?;
    let minute = num(14, 2)?;
    let second = num(17, 2)?;
    let mut pos = 19;
    let mut frac_nanos: i128 = 0;
    if bytes.get(pos) == Some(&b'.') {
        pos += 1;
        let frac_start = pos;
        while pos < bytes.len() && bytes[pos].is_ascii_digit() {
            pos += 1;
        }
        let digits = text.get(frac_start..pos)?;
        let mut scaled = String::new();
        for i in 0..9 {
            scaled.push(digits.as_bytes().get(i).copied().unwrap_or(b'0') as char);
        }
        frac_nanos = scaled.parse::<i128>().ok()?;
    }
    let mut offset_seconds: i64 = 0;
    if pos < bytes.len() {
        match bytes[pos] {
            b'Z' | b'z' => { pos += 1; }
            b'+' | b'-' => {
                let sign = if bytes[pos] == b'-' { -1 } else { 1 };
                let tz = text.get(pos + 1..)?;
                let (hh, mm) = if tz.len() >= 5 && tz.as_bytes().get(2) == Some(&b':') {
                    (tz[0..2].parse::<i64>().ok()?, tz[3..5].parse::<i64>().ok()?)
                } else if tz.len() >= 4 {
                    (tz[0..2].parse::<i64>().ok()?, tz[2..4].parse::<i64>().ok()?)
                } else {
                    return None;
                };
                offset_seconds = sign * (hh * 3600 + mm * 60);
                pos = bytes.len();
            }
            _ => return None,
        }
    }
    let _ = pos;
    let days = days_from_civil(year, month, day);
    let secs = days * 86_400 + hour * 3600 + minute * 60 + second - offset_seconds;
    Some((secs as i128) * 1_000_000_000 + frac_nanos)
}

fn sort_and_trim_history(entries: &mut Vec<Value>, fill_ids: bool) {
    entries.retain(|entry| !entry.is_null());
    entries.retain(|entry| entry.is_object());
    entries.sort_by(|a, b| {
        let ta = a.get("CreatedAt").or_else(|| a.get("createdAt")).and_then(Value::as_str).and_then(parse_created_at_nanos).unwrap_or(i128::MIN);
        let tb = b.get("CreatedAt").or_else(|| b.get("createdAt")).and_then(Value::as_str).and_then(parse_created_at_nanos).unwrap_or(i128::MIN);
        tb.cmp(&ta)
    });
    entries.truncate(200);
    if fill_ids {
        for entry in entries {
            let Some(obj) = entry.as_object_mut() else { continue; };
            let id_key = obj
                .keys()
                .find(|k| k.eq_ignore_ascii_case("Id"))
                .cloned();
            let blank = match id_key.as_ref().and_then(|k| obj.get(k)) {
                Some(Value::String(s)) => s.trim().is_empty(),
                Some(Value::Null) | None => true,
                _ => false,
            };
            if blank {
                if let Some(key) = id_key {
                    obj.insert(key, Value::String(new_guid_n()));
                } else {
                    obj.insert("Id".to_string(), Value::String(new_guid_n()));
                }
            }
        }
    }
}

fn op_history_load(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let candidates: Vec<String> = payload
        .get("candidates")
        .and_then(Value::as_array)
        .map(|items| items.iter().filter_map(Value::as_str).map(str::to_string).collect())
        .unwrap_or_default();
    for candidate in candidates {
        let meta = match fs::metadata(&candidate) {
            Ok(meta) => meta,
            Err(_) => continue,
        };
        if !meta.is_file() {
            continue;
        }
        if meta.len() == 0 {
            return Ok(json!({ "path": candidate, "entries": [] }));
        }
        let bytes = match fs::read(&candidate) {
            Ok(bytes) => bytes,
            Err(_) => continue,
        };
        let text = match String::from_utf8(bytes) {
            Ok(text) => text,
            Err(_) => return Ok(json!({ "path": candidate, "entries": [] })),
        };
        let parsed: Result<Value, _> = serde_json::from_str(&text);
        let Ok(root) = parsed else {
            return Ok(json!({ "path": candidate, "entries": [] }));
        };
        let entries_value = root.get("Entries").or_else(|| root.get("entries"));
        let Some(Value::Array(raw_entries)) = entries_value else {
            if entries_value.is_none() || entries_value == Some(&Value::Null) {
                return Ok(json!({ "path": candidate, "entries": [] }));
            }
            return Ok(json!({ "path": candidate, "entries": [] }));
        };
        if raw_entries.iter().any(|e| !e.is_null() && !e.is_object()) {
            return Ok(json!({ "path": candidate, "entries": [] }));
        }
        let mut entries = raw_entries.clone();
        sort_and_trim_history(&mut entries, true);
        return Ok(json!({ "path": candidate, "entries": entries }));
    }
    Ok(json!({ "path": Value::Null, "entries": [] }))
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn MoveFileExW(existing: *const u16, new_name: *const u16, flags: u32) -> i32;
}

fn wide_null(text: &str) -> Vec<u16> {
    OsStr::new(text).encode_wide().chain(std::iter::once(0)).collect()
}

fn move_replace(from: &str, to: &str) -> std::io::Result<()> {
    const MOVEFILE_REPLACE_EXISTING: u32 = 0x1;
    const MOVEFILE_WRITE_THROUGH: u32 = 0x8;
    let from_w = wide_null(from);
    let to_w = wide_null(to);
    let ok = unsafe {
        MoveFileExW(
            from_w.as_ptr(),
            to_w.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok == 0 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(())
    }
}

struct HistoryWriteError {
    kind: &'static str,
    message: String,
}

fn classify_io(err: &std::io::Error) -> &'static str {
    if err.kind() == std::io::ErrorKind::PermissionDenied {
        "unauthorized"
    } else {
        "io"
    }
}

fn write_history_atomic(path: &str, document: &Value) -> Result<(), HistoryWriteError> {
    let parent = parent_dir(path).unwrap_or_else(current_dir_string);
    fs::create_dir_all(&parent).map_err(|e| HistoryWriteError { kind: classify_io(&e), message: e.to_string() })?;
    if let Ok(meta) = fs::metadata(path) {
        if meta.permissions().readonly() {
            let mut perms = meta.permissions();
            perms.set_readonly(false);
            let _ = fs::set_permissions(path, perms);
        }
    }
    let temp_path = format!("{}.{}.tmp", path, new_guid_n());
    let body = serde_json::to_vec_pretty(document)
        .map_err(|e| HistoryWriteError { kind: "io", message: e.to_string() })?;
    let write_result = (|| -> std::io::Result<()> {
        let mut file = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&temp_path)?;
        file.write_all(&body)?;
        file.flush()?;
        file.sync_all()?;
        Ok(())
    })();
    if let Err(err) = write_result {
        let _ = fs::remove_file(&temp_path);
        return Err(HistoryWriteError { kind: classify_io(&err), message: err.to_string() });
    }
    let mut last_error: Option<std::io::Error> = None;
    for attempt in 0..4 {
        match move_replace(&temp_path, path) {
            Ok(()) => {
                return Ok(());
            }
            Err(err) => {
                let kind = classify_io(&err);
                let can_retry = kind == "io" && attempt < 3;
                last_error = Some(err);
                if !can_retry {
                    break;
                }
                std::thread::sleep(Duration::from_millis(60 * (attempt as u64 + 1)));
            }
        }
    }
    let _ = fs::remove_file(&temp_path);
    let err = last_error.unwrap_or_else(|| std::io::Error::other("写入失败"));
    Err(HistoryWriteError { kind: classify_io(&err), message: err.to_string() })
}

fn op_history_save(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let paths: Vec<String> = payload
        .get("paths")
        .and_then(Value::as_array)
        .map(|items| items.iter().filter_map(Value::as_str).map(str::to_string).collect())
        .unwrap_or_default();
    let entries_json = req_str(&payload, "entriesJson").unwrap_or("[]");
    let parsed: Value = serde_json::from_str(entries_json)
        .map_err(|e| failure(format!("历史记录序列化无效：{e}")))?;
    let mut entries = match parsed {
        Value::Array(items) => items,
        _ => return Err(failure("历史记录必须是数组。")),
    };
    sort_and_trim_history(&mut entries, false);
    let document = json!({ "Version": 1, "Entries": entries });
    let mut failures: Vec<Value> = Vec::new();
    for target in paths {
        match write_history_atomic(&target, &document) {
            Ok(()) => {
                return Ok(json!({ "succeededPath": target, "failures": failures }));
            }
            Err(err) => {
                failures.push(json!({ "path": target, "kind": err.kind, "message": err.message }));
            }
        }
    }
    Ok(json!({ "succeededPath": Value::Null, "failures": failures }))
}

// ---------- probe ----------

fn parse_f64_string(value: Option<&Value>) -> Option<f64> {
    let text = value?.as_str()?.trim();
    let parsed = text.parse::<f64>().ok()?;
    if parsed.is_finite() { Some(parsed) } else { None }
}

fn parse_ffprobe_json(json_text: &str) -> Option<StreamInfo> {
    let root: Value = serde_json::from_str(json_text).ok()?;
    let mut info = StreamInfo { probed: true, ..StreamInfo::empty() };
    let mut duration = 0.0_f64;
    if let Some(value) = parse_f64_string(root.get("format").and_then(|f| f.get("duration"))) {
        if value > 0.0 {
            duration = value;
        }
    }
    if let Some(streams) = root.get("streams").and_then(Value::as_array) {
        for stream in streams {
            let codec_type = stream.get("codec_type").and_then(Value::as_str).unwrap_or("");
            let codec_name = stream.get("codec_name").and_then(Value::as_str).unwrap_or("");
            if codec_type == "video" && !info.has_video {
                let attached_pic = stream
                    .get("disposition")
                    .and_then(|d| d.get("attached_pic"))
                    .and_then(Value::as_i64)
                    == Some(1);
                if attached_pic {
                    continue;
                }
                info.has_video = true;
                info.video_codec = codec_name.to_string();
                if let Some(width) = stream.get("width").filter(|v| v.is_number()) {
                    info.width = width.as_i64().and_then(|v| i32::try_from(v).ok())?;
                }
                if let Some(height) = stream.get("height").filter(|v| v.is_number()) {
                    info.height = height.as_i64().and_then(|v| i32::try_from(v).ok())?;
                }
            } else if codec_type == "audio" && !info.has_audio {
                info.has_audio = true;
                info.audio_codec = codec_name.to_string();
                let mut bits_set = false;
                if let Some(bits_text) = stream.get("bits_per_raw_sample").and_then(Value::as_str) {
                    if let Ok(bits) = bits_text.parse::<i32>() {
                        if bits > 0 {
                            info.audio_bits_per_sample = bits;
                            bits_set = true;
                        }
                    }
                }
                if !bits_set {
                    if let Some(sample_fmt) = stream.get("sample_fmt").and_then(Value::as_str) {
                        if sample_fmt.contains("32") || sample_fmt.contains("24") {
                            info.audio_bits_per_sample = 24;
                        }
                    }
                }
            }
            if duration <= 0.0 {
                if let Some(stream_duration) = parse_f64_string(stream.get("duration")) {
                    if stream_duration > 0.0 {
                        duration = stream_duration;
                    }
                }
            }
        }
    }
    info.duration_seconds = duration;
    Some(info)
}

fn op_probe(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let source = req_str(&payload, "sourcePath").unwrap_or("");
    let ffprobe = req_str(&payload, "ffprobePath").unwrap_or("");
    if source.trim().is_empty() || ffprobe.trim().is_empty() || !Path::new(source).is_file() || !Path::new(ffprobe).is_file() {
        return Ok(serde_json::to_value(StreamInfo::empty()).map_err(|e| failure(e.to_string()))?);
    }
    let args: Vec<String> = vec![
        "-v".into(), "error".into(),
        "-print_format".into(), "json".into(),
        "-show_format".into(), "-show_streams".into(),
        source.to_string(),
    ];
    let output = match run_tool(ffprobe, &args, Duration::from_secs(10), cancel) {
        Ok(output) => output,
        Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
        Err(_) => return Ok(serde_json::to_value(StreamInfo::empty()).map_err(|e| failure(e.to_string()))?),
    };
    if !output.status.success() {
        return Ok(serde_json::to_value(StreamInfo::empty()).map_err(|e| failure(e.to_string()))?);
    }
    let stdout = String::from_utf8_lossy(&output.stdout);
    if stdout.trim().is_empty() {
        return Ok(serde_json::to_value(StreamInfo::empty()).map_err(|e| failure(e.to_string()))?);
    }
    let info = parse_ffprobe_json(&stdout).unwrap_or_else(StreamInfo::empty);
    Ok(serde_json::to_value(info).map_err(|e| failure(e.to_string()))?)
}

fn op_probe_parse(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let json_text = req_str(&payload, "json").unwrap_or("");
    let info = parse_ffprobe_json(json_text).unwrap_or_else(StreamInfo::empty);
    Ok(serde_json::to_value(info).map_err(|e| failure(e.to_string()))?)
}

// Silence unused import warning in builds where only some helpers are referenced.
#[allow(dead_code)]
fn _unused(_: &HashMap<String, String>, _: &Map<String, Value>, _: PathBuf) {}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> String {
        let path = std::env::temp_dir().join(format!("mt-format-{name}-{}", new_guid_n()));
        fs::create_dir_all(&path).expect("temp dir");
        path.to_string_lossy().replace('/', "\\")
    }

    #[test]
    fn catalog_targets_defaults_and_transcode_rules() {
        let payload = op_targets(json!({"category": "audio"}), &[], &Cancellation::default()).unwrap();
        assert_eq!(payload["targets"][0]["id"], "flac");
        assert_eq!(payload["targets"][0]["isLossless"], true);
        assert_eq!(payload["targets"][2]["isLossless"], false);

        let default = op_default(
            json!({"category": "audio", "sourcePath": "a.flac", "preferences": {}}),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(default["targetId"], "wav");
        let default_video = op_default(
            json!({"category": "video", "sourcePath": "v.mp4", "preferences": {}}),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(default_video["targetId"], "mkv");

        let transcode = op_transcode(
            json!({
                "category": "video",
                "sourcePath": "v.mov",
                "targetId": "webm",
                "streamInfo": {
                    "probed": true, "durationSeconds": 1.0, "videoCodec": "h264",
                    "audioCodec": "aac", "hasVideo": true, "hasAudio": true,
                    "audioBitsPerSample": 16, "width": 16, "height": 16
                }
            }),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(transcode["value"], true);
        assert!(can_remux_streams(Some("h264"), Some("aac"), true, true, "mp4"));
        assert!(!can_remux_streams(Some("h264"), Some("aac"), true, true, "webm"));
    }

    #[test]
    fn path_resolution_never_overwrites_source_or_reserved() {
        let dir = temp_dir("path");
        let source = format!("{dir}\\same.flac");
        fs::write(&source, b"x").unwrap();
        let first = op_resolve(
            json!({
                "sourcePath": source,
                "configuredOutputDirectory": dir,
                "targetExtension": ".flac",
                "reserved": []
            }),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(first["path"], format!("{dir}\\same_1.flac"));
        let second = op_resolve(
            json!({
                "sourcePath": source,
                "configuredOutputDirectory": dir,
                "targetExtension": ".flac",
                "reserved": [format!("{dir}\\same_1.flac")]
            }),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(second["path"], format!("{dir}\\same_2.flac"));
        let temp = op_temp(
            json!({"finalOutputPath": format!("{dir}\\out.flac"), "extensionForMuxer": "flac"}),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        let temp_path = temp["path"].as_str().unwrap();
        assert!(temp_path.starts_with(&format!("{dir}\\.mtconv_")) && temp_path.ends_with(".flac"));
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn history_roundtrip_sorts_trims_and_preserves_legacy_payload() {
        let dir = temp_dir("history");
        let history_path = format!("{dir}\\history.json");
        let entries = json!([
            {"Id": "old", "CreatedAt": "2026-01-01T00:00:00+08:00", "FileName": "old.wav", "Unknown": 7},
            {"Id": "", "CreatedAt": "2026-01-02T00:00:00+08:00", "FileName": "new.wav"}
        ]);
        let saved = op_history_save(
            json!({"paths": [history_path], "entriesJson": entries.to_string()}),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(saved["succeededPath"], history_path);
        let loaded = op_history_load(
            json!({"candidates": [history_path]}),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(loaded["path"], history_path);
        assert_eq!(loaded["entries"][0]["FileName"], "new.wav");
        assert_eq!(loaded["entries"][1]["Unknown"], 7);
        assert!(loaded["entries"][0]["Id"].as_str().unwrap().len() >= 16);

        // Legacy malformed history degrades to empty without failing the whole load.
        fs::write(&history_path, b"{not-json").unwrap();
        let invalid = op_history_load(
            json!({"candidates": [history_path]}),
            &[],
            &Cancellation::default(),
        )
        .unwrap();
        assert_eq!(invalid["path"], history_path);
        assert_eq!(invalid["entries"].as_array().unwrap().len(), 0);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn probe_parse_ignores_attached_pic_and_maps_audio_bits() {
        let info = parse_ffprobe_json(
            r#"{
                "format": {"duration": "12.5"},
                "streams": [
                    {"codec_type": "video", "codec_name": "mjpeg", "disposition": {"attached_pic": 1}},
                    {"codec_type": "audio", "codec_name": "flac", "sample_fmt": "s32", "duration": "12.5"},
                    {"codec_type": "video", "codec_name": "h264", "width": 320, "height": 240}
                ]
            }"#,
        )
        .unwrap();
        assert!(info.probed && info.has_audio && info.has_video);
        assert_eq!(info.video_codec, "h264");
        assert_eq!(info.audio_codec, "flac");
        assert_eq!(info.audio_bits_per_sample, 24);
        assert_eq!((info.width, info.height), (320, 240));
        assert!((info.duration_seconds - 12.5).abs() < 1e-9);
    }
}
