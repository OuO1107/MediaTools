//! 目录枚举、容器探测、抽帧、预处理与 ONNX 推理。多帧投票和复核由整理策略处理。

mod enumerate;
mod frames;
mod onnx;
use crate::media::probe;

use crate::media::run_tool;
use crate::{batch_response, Cancellation, Handler, ProcessingError};
use serde::Deserialize;
use serde_json::{json, Value};
use std::path::Path;
use std::time::Duration;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("sorter.enumerate", execute_enumerate),
    ("sorter.probe.batch", execute_probe_batch),
    ("sorter.duration.batch", execute_duration_batch),
    ("sorter.frames.batch", execute_frames_batch),
    ("sorter.onnx.open", onnx::open),
    ("sorter.onnx.batch", execute_onnx_batch),
    ("sorter.onnx.softmax", onnx::softmax),
    ("sorter.onnx.close", onnx::close),
];

fn parse<T: for<'de> Deserialize<'de>>(payload: Value, label: &str) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("{label} 请求格式无效：{error}")))
}

fn validate_probe_items(items: &[ProbeItem]) -> Result<(), ProcessingError> {
    for (position, item) in items.iter().enumerate() {
        if item.index != position {
            return Err(ProcessingError::Failure(format!(
                "批次 index 必须从 0 连续递增：位置 {position}，实际 {}",
                item.index
            )));
        }
        if item.path.is_empty() || !Path::new(&item.path).is_absolute() {
            return Err(ProcessingError::Failure(format!("素材路径必须是绝对路径：{}", item.path)));
        }
    }
    Ok(())
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProbeItem {
    index: usize,
    path: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProbeRequest {
    #[serde(default)]
    ffprobe_path: String,
    items: Vec<ProbeItem>,
}

fn execute_enumerate(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: enumerate::EnumerateRequest = parse(payload, "sorter.enumerate")?;
    cancel.check()?;
    enumerate::run(request, cancel)
}

fn probe_meta_json(meta: &probe::Metadata) -> Value {
    json!({
        "width": meta.width,
        "height": meta.height,
        "rotation": meta.rotation,
        "displayWidth": meta.display_width,
        "displayHeight": meta.display_height,
        "durationSeconds": meta.duration_seconds,
        "inProcess": meta.in_process,
        "error": meta.error,
        "container": meta.container,
    })
}

fn execute_probe_batch(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ProbeRequest = parse(payload, "sorter.probe.batch")?;
    validate_probe_items(&request.items)?;
    if request.items.is_empty() {
        return batch_response(Vec::new(), cancel);
    }
    if request.ffprobe_path.trim().is_empty() {
        return Err(ProcessingError::Failure("ffprobePath 不能为空。".to_owned()));
    }
    use rayon::prelude::*;
    let results: Vec<Result<Value, ProcessingError>> = request
        .items
        .par_iter()
        .map(|item| {
            let metadata = probe::inspect(&item.path, &request.ffprobe_path, Duration::from_secs(15), cancel)?;
            Ok(probe_meta_json(&metadata))
        })
        .collect();
    batch_response(results, cancel)
}

fn execute_duration_batch(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ProbeRequest = parse(payload, "sorter.duration.batch")?;
    validate_probe_items(&request.items)?;
    if request.items.is_empty() {
        return batch_response(Vec::new(), cancel);
    }
    if request.ffprobe_path.trim().is_empty() {
        return Err(ProcessingError::Failure("ffprobePath 不能为空。".to_owned()));
    }
    use rayon::prelude::*;
    let results: Vec<Result<Value, ProcessingError>> = request
        .items
        .par_iter()
        .map(|item| {
            cancel.check()?;
            let args: Vec<String> = [
                "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration:format=duration",
                "-of", "json", &item.path,
            ]
            .iter()
            .map(|value| (*value).to_owned())
            .collect();
            match run_tool(&request.ffprobe_path, &args, Duration::from_secs(15), cancel) {
                Ok(output) => {
                    let stderr = String::from_utf8_lossy(&output.stderr).trim().to_owned();
                    if !output.status.success() {
                        return Err(ProcessingError::Failure(format!(
                            "ffprobe 无法读取准确模式抽帧时长：{stderr}"
                        )));
                    }
                    let text = String::from_utf8_lossy(&output.stdout);
                    match probe::parse_duration_json(&text) {
                        Some(duration) => Ok(json!({ "durationSeconds": duration })),
                        None => Err(ProcessingError::Failure(if stderr.is_empty() {
                            "ffprobe 未返回有效的视频时长。".to_owned()
                        } else {
                            format!("ffprobe 未返回有效的视频时长：{stderr}")
                        })),
                    }
                }
                Err(ProcessingError::TimedOut) => Err(ProcessingError::TimedOut),
                Err(ProcessingError::Cancelled) => Err(ProcessingError::Cancelled),
                Err(ProcessingError::Failure(message)) => Err(ProcessingError::Failure(message)),
            }
        })
        .collect();
    batch_response(results, cancel)
}

fn execute_frames_batch(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: frames::FramesRequest = parse(payload, "sorter.frames.batch")?;
    if request.items.is_empty() {
        return batch_response(Vec::new(), cancel);
    }
    let results = frames::run(request, cancel)?;
    batch_response(results, cancel)
}

fn execute_onnx_batch(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: onnx::OnnxBatchRequest = parse(payload, "sorter.onnx.batch")?;
    let results = onnx::run(request, binary, cancel)?;
    batch_response(results, cancel)
}
