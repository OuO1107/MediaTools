//! Runtime probes for libmpv loading and FFmpeg media metadata.

use crate::media::probe;
use crate::{Cancellation, ProcessingError};
use regex::Regex;
use serde::Deserialize;
use serde_json::Value;
use std::ffi::{CString, c_void, OsStr};
use std::os::windows::ffi::OsStrExt;
use std::path::Path;
use std::ptr;
use std::time::Duration;

const LOAD_WITH_ALTERED_SEARCH_PATH: u32 = 0x0000_0008;
const TIMESPAN_MAX_TOTAL_SECONDS: f64 = 922_337_203_685.4775;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(file_name: *const u16, file: *mut c_void, flags: u32) -> *mut c_void;
    fn GetProcAddress(module: *mut c_void, name: *const u8) -> *mut c_void;
    fn FreeLibrary(module: *mut c_void) -> i32;
}

pub(crate) fn mpv_probe(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(default)]
        path: String,
    }
    let request: Request = serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("播放器请求无效：{error}")))?;
    let path = request.path;
    if path.trim().is_empty() || !Path::new(&path).exists() {
        return Ok(serde_json::json!({
            "ok": false,
            "reason": "未安装 MPV（libmpv）",
        }));
    }
    let wide: Vec<u16> = OsStr::new(&path)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let module = unsafe {
        LoadLibraryExW(wide.as_ptr(), ptr::null_mut(), LOAD_WITH_ALTERED_SEARCH_PATH)
    };
    if module.is_null() {
        return Ok(serde_json::json!({
            "ok": false,
            "reason": format!("MPV 加载失败：无法加载 {path}"),
        }));
    }
    let mut missing = false;
    for name in ["mpv_create", "mpv_initialize", "mpv_command"] {
        let c_name = CString::new(name).unwrap();
        let address = unsafe { GetProcAddress(module, c_name.as_ptr() as *const u8) };
        if address.is_null() {
            missing = true;
        }
    }
    unsafe {
        FreeLibrary(module);
    }
    if missing {
        return Ok(serde_json::json!({
            "ok": false,
            "reason": "MPV 文件缺少 libmpv 核心接口",
        }));
    }
    Ok(serde_json::json!({
        "ok": true,
        "reason": "MPV libmpv 已加载（同进程）",
    }))
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct VideoInfo {
    duration_ms: i64,
    fps: f64,
    has_audio: bool,
    width: i64,
    height: i64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VideoProbeRequest {
    ffmpeg: String,
    path: String,
}

fn normalize_fps(fps: f64) -> f64 {
    if fps.is_finite() && fps > 0.0 {
        fps.clamp(1.0, 240.0)
    } else {
        24.0
    }
}

fn tail_chars(text: &str, max: usize) -> String {
    let count = text.chars().count();
    if count <= max {
        text.to_owned()
    } else {
        text.chars().skip(count - max).collect()
    }
}

pub(crate) fn video_probe(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: VideoProbeRequest = serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("播放器请求无效：{error}")))?;
    let args: Vec<String> = vec![
        "-nostdin".into(),
        "-hide_banner".into(),
        "-i".into(),
        request.path.clone(),
        "-map".into(),
        "0:V:0".into(),
        "-t".into(),
        "0".into(),
        "-c".into(),
        "copy".into(),
        "-f".into(),
        "null".into(),
        "-".into(),
    ];
    let output = match crate::media::run_tool(
        &request.ffmpeg,
        &args,
        Duration::from_secs(12),
        cancel,
    ) {
        Ok(output) => output,
        Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
        Err(ProcessingError::TimedOut) => {
            return Err(ProcessingError::Failure("FFmpeg 探测视频超时。".into()));
        }
        Err(ProcessingError::Failure(message)) => {
            return Err(ProcessingError::Failure(message));
        }
    };
    let text = String::from_utf8_lossy(&output.stderr).into_owned();
    let duration_re =
        Regex::new(r"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)").expect("duration regex");
    let rate_re = Regex::new(r"Video:[^\r\n]*?([\d.]+) fps\b").expect("rate regex");
    let audio_re =
        Regex::new(r"Stream\s+#\d+:\d+.*?:\s*Audio:").expect("audio regex");
    let duration = duration_re.captures(&text);
    let rate = rate_re.captures(&text);
    let has_audio = audio_re.is_match(&text);
    let header = probe::try_probe(&request.path);
    let has_header = header.is_some();
    let mut seconds = 0.0f64;
    if let Some(ref header) = header {
        if header.duration_seconds > 0.0 {
            seconds = header.duration_seconds;
        }
    }
    if seconds <= 0.0 {
        if let Some(captures) = duration {
            let hours: f64 = captures[1].parse().unwrap_or(0.0);
            let minutes: f64 = captures[2].parse().unwrap_or(0.0);
            let secs: f64 = captures[3].parse().unwrap_or(0.0);
            seconds = hours * 3600.0 + minutes * 60.0 + secs;
        }
    }
    if seconds <= 0.0 || !seconds.is_finite() || seconds >= TIMESPAN_MAX_TOTAL_SECONDS {
        return Err(ProcessingError::Failure(format!(
            "未读取到有效视频时长。{}",
            tail_chars(&text, 300)
        )));
    }
    let fps = if let Some(captures) = rate {
        match captures[1].parse::<f64>() {
            Ok(value) if value.is_finite() && value > 0.0 && value <= 1000.0 => {
                normalize_fps(value)
            }
            _ => 25.0,
        }
    } else {
        25.0
    };
    let mut width: i64 = 0;
    let mut height: i64 = 0;
    if let Some(ref header) = header {
        if header.width > 0 && header.height > 0 {
            width = if header.display_width > 0 {
                header.display_width
            } else {
                header.width
            };
            height = if header.display_height > 0 {
                header.display_height
            } else {
                header.height
            };
            if header.rotation.abs() % 180 == 90 {
                std::mem::swap(&mut width, &mut height);
            }
        }
    }
    if width <= 0 || height <= 0 {
        let video_line_re = Regex::new(r"Video:[^\r\n]*").expect("video line regex");
        if let Some(line) = video_line_re.find(&text) {
            let size_re = Regex::new(r"\b(\d{2,5})x(\d{2,5})\b").expect("size regex");
            if let Some(size) = size_re.captures(line.as_str()) {
                width = size[1].parse().unwrap_or(0);
                height = size[2].parse().unwrap_or(0);
            }
        }
        let rotation_re = Regex::new(
            r"displaymatrix: rotation of\s+(-?[\d.]+)\s+degrees",
        )
        .expect("rotation regex");
        if let Some(rotation) = rotation_re.captures(&text) {
            if let Ok(degrees) = rotation[1].parse::<f64>() {
                let rem = degrees.abs() % 180.0;
                if rem > 45.0 && rem < 135.0 {
                    std::mem::swap(&mut width, &mut height);
                }
            }
        }
    }
    let _ = has_header;
    let info = VideoInfo {
        duration_ms: (seconds * 1000.0).round() as i64,
        fps,
        has_audio,
        width,
        height,
    };
    serde_json::to_value(info).map_err(|error| ProcessingError::Failure(error.to_string()))
}
