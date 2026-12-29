//! 本地媒体探测、抽帧与缩略图批量服务（thumb 段）。
//!
//! 操作表：
//! - `media.probe.batch`：进程内容器头探测，必要时回退 ffprobe。
//! - `media.keyframe.batch`：本地视频关键帧 384×384 RGB 抽取。
//! - `media.frame.batch`：LUT 抽帧阶梯的单次尝试执行。
//! - `thumbnail.image.batch`：本地图像校验/缩略图（WIC，PNG 或预乘 BGRA 落盘）。
//! - `thumbnail.video.batch`：本地视频缩略图抽帧落盘 PNG。

mod image;
mod probe;
mod video;

use crate::{Cancellation, Handler, ProcessingError, batch_response};
use image::ImageMode;
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::Path;
use std::time::Duration;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("media.probe.batch", execute_probe),
    ("media.keyframe.batch", execute_keyframe),
    ("media.frame.batch", execute_frame),
    ("thumbnail.image.batch", execute_image_thumbnail),
    ("thumbnail.video.batch", execute_video_thumbnail),
];

fn parse_request<T: for<'de> Deserialize<'de>>(
    payload: Value,
    label: &str,
) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("{label}请求无效：{error}")))
}

fn serialize_data<T: Serialize>(data: &T) -> Result<Value, ProcessingError> {
    serde_json::to_value(data).map_err(|error| ProcessingError::Failure(error.to_string()))
}

// ---------------------------------------------------------------------------
// media.probe.batch
// ---------------------------------------------------------------------------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProbeBatchRequest {
    #[serde(default)]
    ffprobe_path: String,
    #[serde(default)]
    timeout_ms: Option<u64>,
    items: Vec<ProbeItemRequest>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProbeItemRequest {
    index: usize,
    path: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ProbeItemData {
    width: Option<i64>,
    height: Option<i64>,
    rotation: i64,
    display_width: Option<i64>,
    display_height: Option<i64>,
    duration_seconds: f64,
    container: String,
    source: String,
    review: bool,
    error: Option<String>,
}

fn execute_probe(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: ProbeBatchRequest = parse_request(payload, "媒体探测批量")?;
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            cancel.check()?;
            let data = probe_item(item, &batch, cancel)?;
            serialize_data(&data)
        })
        .collect();
    batch_response(results, cancel)
}

fn probe_item(
    item: &ProbeItemRequest,
    batch: &ProbeBatchRequest,
    cancel: &Cancellation,
) -> Result<ProbeItemData, ProcessingError> {
    if item.path.trim().is_empty() {
        return Err(ProcessingError::Failure(format!(
            "第 {} 项缺少媒体路径。",
            item.index
        )));
    }
    cancel.check()?;
    if !Path::new(&item.path).is_file() {
        return Err(ProcessingError::Failure(format!(
            "媒体文件不存在：{}",
            item.path
        )));
    }
    if let Some(header) = probe::try_probe(&item.path) {
        return Ok(ProbeItemData {
            width: Some(header.width),
            height: Some(header.height),
            rotation: header.rotation,
            display_width: Some(if header.display_width > 0 {
                header.display_width
            } else {
                header.width
            }),
            display_height: Some(if header.display_height > 0 {
                header.display_height
            } else {
                header.height
            }),
            duration_seconds: header.duration_seconds,
            container: header.container,
            source: "in-process".to_owned(),
            review: false,
            error: None,
        });
    }
    let ffprobe = batch.ffprobe_path.trim();
    if ffprobe.is_empty() || !Path::new(ffprobe).is_file() {
        return Err(ProcessingError::Failure("无法读取媒体流信息。".to_owned()));
    }
    let timeout_ms = batch.timeout_ms.unwrap_or(15_000).clamp(100, 600_000);
    let args = vec![
        "-v".to_owned(),
        "error".to_owned(),
        "-select_streams".to_owned(),
        "v:0".to_owned(),
        "-show_entries".to_owned(),
        "stream=width,height,duration,sample_aspect_ratio,display_aspect_ratio:stream_tags=rotate:stream_side_data=rotation,displaymatrix:format=duration".to_owned(),
        "-of".to_owned(),
        "json".to_owned(),
        item.path.clone(),
    ];
    let output = match crate::media::run_tool(
        ffprobe,
        &args,
        Duration::from_millis(timeout_ms),
        cancel,
    ) {
        Ok(output) => output,
        Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
        Err(ProcessingError::TimedOut) => return Err(ProcessingError::TimedOut),
        Err(ProcessingError::Failure(message)) => {
            return Err(ProcessingError::Failure(message));
        }
    };
    if !output.status.success() {
        let stderr = String::from_utf8_lossy(&output.stderr);
        let message = stderr.trim();
        return Err(ProcessingError::Failure(if message.is_empty() {
            "无法读取媒体流信息。".to_owned()
        } else {
            message.to_owned()
        }));
    }
    let text = String::from_utf8_lossy(&output.stdout);
    let metadata = probe::parse_ffprobe_json(&text);
    if !metadata.error.is_empty() {
        let review = metadata.error.contains("display matrix")
            || metadata.error.contains("rotation");
        if review {
            return Ok(ProbeItemData {
                width: metadata.width,
                height: metadata.height,
                rotation: metadata.rotation,
                display_width: None,
                display_height: None,
                duration_seconds: 0.0,
                container: String::new(),
                source: "ffprobe".to_owned(),
                review: true,
                error: Some("显示矩阵不是纯正交旋转，须人工核对".to_owned()),
            });
        }
        return Err(ProcessingError::Failure("无法读取媒体流信息。".to_owned()));
    }
    Ok(ProbeItemData {
        width: metadata.width,
        height: metadata.height,
        rotation: metadata.rotation,
        display_width: metadata.display_width,
        display_height: metadata.display_height,
        duration_seconds: metadata.duration_seconds,
        container: "avformat".to_owned(),
        source: "ffprobe".to_owned(),
        review: false,
        error: None,
    })
}

// ---------------------------------------------------------------------------
// media.keyframe.batch
// ---------------------------------------------------------------------------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct KeyframeBatchRequest {
    ffmpeg_path: String,
    #[serde(default)]
    ffprobe_path: String,
    items: Vec<KeyframeItemRequest>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct KeyframeItemRequest {
    index: usize,
    video_path: String,
    fraction: f64,
    rgb_path: String,
    #[serde(default)]
    decoder_threads: Option<i32>,
    #[serde(default)]
    timeout_ms: Option<u64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct KeyframeItemData {
    width: u32,
    height: u32,
    timestamp_seconds: f64,
    bytes: u64,
    decoder: String,
}

fn execute_keyframe(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: KeyframeBatchRequest = parse_request(payload, "视频关键帧批量")?;
    if batch.ffmpeg_path.trim().is_empty() {
        return Err(ProcessingError::Failure("ffmpegPath 不能为空。".to_owned()));
    }
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            cancel.check()?;
            if item.video_path.trim().is_empty() || item.rgb_path.trim().is_empty() {
                return Err(ProcessingError::Failure(format!(
                    "第 {} 项缺少视频或输出路径。",
                    item.index
                )));
            }
            let threads = item
                .decoder_threads
                .unwrap_or_else(|| (std::thread::available_parallelism().map(|value| value.get()).unwrap_or(4) / 4).clamp(1, 4) as i32);
            let _ = item.timeout_ms;
            let output = video::extract_keyframe(
                &batch.ffmpeg_path,
                &batch.ffprobe_path,
                &item.video_path,
                item.fraction,
                &item.rgb_path,
                threads,
                cancel,
            )?;
            serialize_data(&KeyframeItemData {
                width: video::KEYFRAME_WIDTH,
                height: video::KEYFRAME_HEIGHT,
                timestamp_seconds: output.timestamp_seconds,
                bytes: output.bytes,
                decoder: "Rust FFmpeg".to_owned(),
            })
        })
        .collect();
    batch_response(results, cancel)
}

// ---------------------------------------------------------------------------
// media.frame.batch
// ---------------------------------------------------------------------------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FrameBatchRequest {
    ffmpeg_path: String,
    items: Vec<FrameItemRequest>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FrameItemRequest {
    index: usize,
    video_path: String,
    output_path: String,
    mode: String,
    seek_milliseconds: i64,
    max_width: Option<i64>,
    filter: String,
    timeout_ms: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct FrameItemData {
    tail: String,
    exit_code: i32,
    elapsed_ms: f64,
}

fn execute_frame(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: FrameBatchRequest = parse_request(payload, "本地视频抽帧批量")?;
    if batch.ffmpeg_path.trim().is_empty() {
        return Err(ProcessingError::Failure("ffmpegPath 不能为空。".to_owned()));
    }
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            cancel.check()?;
            if item.video_path.trim().is_empty() || item.output_path.trim().is_empty() {
                return Err(ProcessingError::Failure(format!(
                    "第 {} 项缺少视频或输出路径。",
                    item.index
                )));
            }
            if item.filter.trim().is_empty() {
                return Err(ProcessingError::Failure(format!(
                    "第 {} 项缺少缩放滤镜。",
                    item.index
                )));
            }
            if item.timeout_ms == 0 {
                return Err(ProcessingError::Failure(format!(
                    "第 {} 项超时时间无效。",
                    item.index
                )));
            }
            let _ = item.max_width;
            let output = video::execute_frame_attempt(
                &batch.ffmpeg_path,
                &item.video_path,
                &item.output_path,
                &item.mode,
                item.seek_milliseconds,
                &item.filter,
                item.timeout_ms,
                cancel,
            )?;
            serialize_data(&FrameItemData {
                tail: output.tail,
                exit_code: output.exit_code,
                elapsed_ms: output.elapsed_ms,
            })
        })
        .collect();
    batch_response(results, cancel)
}

// ---------------------------------------------------------------------------
// thumbnail.image.batch
// ---------------------------------------------------------------------------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImageBatchRequest {
    #[serde(default)]
    max_edge: Option<u32>,
    items: Vec<ImageItemRequest>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImageItemRequest {
    index: usize,
    input_path: String,
    mode: String,
    #[serde(default)]
    output_path: String,
    #[serde(default)]
    max_edge: Option<u32>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ImageItemData {
    width: u32,
    height: u32,
    oriented_width: u32,
    oriented_height: u32,
    bytes: Option<u64>,
}

fn execute_image_thumbnail(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: ImageBatchRequest = parse_request(payload, "本地图片缩略图批量")?;
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            cancel.check()?;
            if item.input_path.trim().is_empty() {
                return Err(ProcessingError::Failure(format!(
                    "第 {} 项缺少输入图片路径。",
                    item.index
                )));
            }
            if !Path::new(&item.input_path).is_file() {
                return Err(ProcessingError::Failure(format!(
                    "图片不存在：{}",
                    item.input_path
                )));
            }
            let max_edge = item.max_edge.or(batch.max_edge).unwrap_or(0);
            let mode = match item.mode.as_str() {
                "probe" => ImageMode::Probe,
                "validatePng" => ImageMode::ValidatePng,
                "thumbnailPng" => {
                    if item.output_path.trim().is_empty() {
                        return Err(ProcessingError::Failure(format!(
                            "第 {} 项缺少输出路径。",
                            item.index
                        )));
                    }
                    if max_edge == 0 || max_edge > 65_535 {
                        return Err(ProcessingError::Failure(
                            "缩略图长边限制必须位于 1 至 65535 像素。".to_owned(),
                        ));
                    }
                    ImageMode::ThumbnailPng {
                        output_path: item.output_path.clone(),
                        max_edge,
                    }
                }
                "thumbnailBgra" => {
                    if item.output_path.trim().is_empty() {
                        return Err(ProcessingError::Failure(format!(
                            "第 {} 项缺少输出路径。",
                            item.index
                        )));
                    }
                    if max_edge == 0 || max_edge > 65_535 {
                        return Err(ProcessingError::Failure(
                            "缩略图长边限制必须位于 1 至 65535 像素。".to_owned(),
                        ));
                    }
                    ImageMode::ThumbnailBgra {
                        output_path: item.output_path.clone(),
                        max_edge,
                    }
                }
                other => {
                    return Err(ProcessingError::Failure(format!(
                        "未知缩略图模式：{other}"
                    )));
                }
            };
            let mode_for_bytes = matches!(
                mode,
                ImageMode::ThumbnailPng { .. } | ImageMode::ThumbnailBgra { .. }
            );
            let (processed, oriented) = image::process_image(&item.input_path, &mode, cancel)?;
            let (oriented_width, oriented_height) = oriented.unwrap_or((processed.width, processed.height));
            let bytes = if mode_for_bytes {
                Some(
                    std::fs::metadata(&item.output_path)
                        .map(|meta| meta.len())
                        .unwrap_or(0),
                )
            } else {
                None
            };
            serialize_data(&ImageItemData {
                width: processed.width,
                height: processed.height,
                oriented_width,
                oriented_height,
                bytes,
            })
        })
        .collect();
    batch_response(results, cancel)
}

// ---------------------------------------------------------------------------
// thumbnail.video.batch
// ---------------------------------------------------------------------------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VideoThumbnailBatchRequest {
    ffmpeg_path: String,
    #[serde(default)]
    ffprobe_path: String,
    items: Vec<VideoThumbnailItemRequest>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VideoThumbnailItemRequest {
    index: usize,
    input_path: String,
    output_path: String,
    max_edge: u32,
    #[serde(default)]
    seek_fraction: Option<f64>,
    #[serde(default)]
    timeout_ms: Option<u64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct VideoThumbnailItemData {
    width: u32,
    height: u32,
    bytes: u64,
    seek_seconds: f64,
}

fn execute_video_thumbnail(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: VideoThumbnailBatchRequest = parse_request(payload, "本地视频缩略图批量")?;
    if batch.ffmpeg_path.trim().is_empty() {
        return Err(ProcessingError::Failure("ffmpegPath 不能为空。".to_owned()));
    }
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            cancel.check()?;
            if item.input_path.trim().is_empty() || item.output_path.trim().is_empty() {
                return Err(ProcessingError::Failure(format!(
                    "第 {} 项缺少视频或输出路径。",
                    item.index
                )));
            }
            if !Path::new(&item.input_path).is_file() {
                return Err(ProcessingError::Failure(format!(
                    "视频不存在：{}",
                    item.input_path
                )));
            }
            let seek_fraction = item.seek_fraction.unwrap_or(0.1);
            let timeout_ms = item.timeout_ms.unwrap_or(45_000).clamp(100, 600_000);
            let output = video::extract_video_thumbnail(
                &batch.ffmpeg_path,
                &batch.ffprobe_path,
                &item.input_path,
                &item.output_path,
                item.max_edge,
                seek_fraction,
                timeout_ms,
                cancel,
            )?;
            serialize_data(&VideoThumbnailItemData {
                width: output.width,
                height: output.height,
                bytes: output.bytes,
                seek_seconds: output.seek_seconds,
            })
        })
        .collect();
    batch_response(results, cancel)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn operation_names_are_unique_and_dotted() {
        let mut names: Vec<&str> = OPERATIONS.iter().map(|(name, _)| *name).collect();
        names.sort_unstable();
        names.dedup();
        assert_eq!(names.len(), OPERATIONS.len());
        assert!(names.iter().all(|name| name.starts_with("media.") || name.starts_with("thumbnail.")));
    }
}
