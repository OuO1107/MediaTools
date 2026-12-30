//! 共享缓存、工具定位、明文时间线波形。
mod cache;
mod waveform;

use crate::{Cancellation, Handler, ProcessingError, media};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::path::Path;
use std::sync::{LazyLock, Mutex};
use std::time::Duration;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("common.cache.read", cache::read),
    ("common.cache.write", cache::write),
    ("common.cache.clear", cache::clear),
    ("common.tool.locate", locate),
    ("common.waveform.read", waveform::read),
];

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LocateRequest {
    exe: String,
    configured: Option<String>,
    tools_folder: String,
    search_path: String,
    probe_version: bool,
}

fn find_tool(request: &LocateRequest) -> Option<String> {
    if let Some(path) = request
        .configured
        .as_ref()
        .filter(|path| Path::new(path).is_file())
    {
        return Some(path.clone());
    }
    std::iter::once(request.tools_folder.as_str())
        .chain(
            request
                .search_path
                .split(';')
                .map(str::trim)
                .filter(|dir| !dir.is_empty())
                .map(|dir| dir.trim_matches('"')),
        )
        .map(|dir| Path::new(dir).join(&request.exe))
        .find(|path| path.is_file())
        .map(|path| path.to_string_lossy().into_owned())
}

fn version(path: &str, cancel: &Cancellation) -> String {
    // 查询参数固定为 -version，按实际路径缓存，包括探测失败的空串。
    static CACHE: LazyLock<Mutex<HashMap<String, String>>> = LazyLock::new(Mutex::default);
    if let Some(version) = CACHE.lock().unwrap_or_else(|e| e.into_inner()).get(path) {
        return version.clone();
    }
    let raw = media::run_tool(
        path,
        &["-version".into()],
        Duration::from_millis(500),
        cancel,
    )
    .map(|output| {
        let stdout = String::from_utf8_lossy(&output.stdout);
        let stderr = String::from_utf8_lossy(&output.stderr);
        format!(
            "{} {}",
            stdout.replace("\r\n", "\n").replace('\n', "\r\n"),
            stderr.replace("\r\n", "\n").replace('\n', "\r\n")
        )
    })
    .unwrap_or_default();
    let prefix = raw.trim().encode_utf16().take(60).collect::<Vec<_>>();
    let version = String::from_utf16_lossy(&prefix).replace("\r\n", " ");
    CACHE
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .insert(path.into(), version.clone());
    version
}

fn locate(payload: Value, _: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: LocateRequest = serde_json::from_value(payload).map_err(|e| e.to_string())?;
    let impact = match request.exe.as_str() {
        "ffprobe.exe" => {
            "素材时间码与旋转信息读取依赖 ffprobe。缺失时时间码留空，达芬奇里可能显示 00:00:00:00。"
        }
        "ffmpeg.exe" => "视频抽帧依赖 ffmpeg。缺失时准确模式无法抽帧。",
        _ => return Err("未知外部工具。".to_string().into()),
    };
    let found = find_tool(&request);
    let version = match &found {
        Some(path) if request.probe_version && request.exe == "ffprobe.exe" => {
            version(path, cancel)
        }
        _ => String::new(),
    };
    Ok(
        json!({"found":found.is_some(), "path":found.unwrap_or(request.exe), "version":version, "impact":impact}),
    )
}
