//! 图片转换。常规 8 位 PNG 共享 WIC 像素处理，其他源保留原 FFmpeg 解码与位深。

use super::codec::{self, EncodeOptions, Image, OutputFormat};
use crate::media::run_tool_with_input;
use crate::{Cancellation, ProcessingError, batch_response};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::io::Read;
use std::path::Path;
use std::sync::{Condvar, Mutex, OnceLock};
use std::time::Duration;

const TOOL_TIMEOUT: Duration = Duration::from_secs(120);
// Keep at most two FFmpeg children alive at once. Large lossless WebP encodes
// can use several GB each; bounding them keeps a full batch well below the
// previous sequential peak while WIC-backed items still run in parallel.
const MAX_FFMPEG_PROCESSES: usize = 2;

struct FfmpegLimiter {
    available: Mutex<usize>,
    ready: Condvar,
}

static FFMPEG_LIMITER: OnceLock<FfmpegLimiter> = OnceLock::new();

struct FfmpegSlot {
    limiter: &'static FfmpegLimiter,
}

impl Drop for FfmpegSlot {
    fn drop(&mut self) {
        let mut available = self
            .limiter
            .available
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        *available += 1;
        self.limiter.ready.notify_one();
    }
}

fn acquire_ffmpeg_slot(cancel: &Cancellation) -> Result<FfmpegSlot, ProcessingError> {
    let limiter = FFMPEG_LIMITER.get_or_init(|| FfmpegLimiter {
        available: Mutex::new(MAX_FFMPEG_PROCESSES),
        ready: Condvar::new(),
    });
    let mut available = limiter
        .available
        .lock()
        .unwrap_or_else(|error| error.into_inner());
    while *available == 0 {
        cancel.check()?;
        let (guard, timeout) = limiter
            .ready
            .wait_timeout(available, Duration::from_millis(10))
            .unwrap_or_else(|error| error.into_inner());
        available = guard;
        if timeout.timed_out() {
            continue;
        }
    }
    *available -= 1;
    Ok(FfmpegSlot { limiter })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BatchRequest {
    items: Vec<Item>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Item {
    #[serde(default)]
    index: usize,
    source_path: String,
    target_id: String,
    output_path: String,
    #[serde(default)]
    ffmpeg_path: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ItemResult {
    index: usize,
    width: u32,
    height: u32,
    bytes: u64,
    target_extension: String,
}

pub(crate) fn execute(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: BatchRequest = serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("图片转换批量请求无效：{error}")))?;
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            process_item(item, cancel).and_then(|result| {
                serde_json::to_value(result)
                    .map_err(|error| ProcessingError::Failure(error.to_string()))
            })
        })
        .collect();
    batch_response(results, cancel)
}

fn process_item(item: &Item, cancel: &Cancellation) -> Result<ItemResult, ProcessingError> {
    cancel.check()?;
    let target = item.target_id.to_ascii_lowercase();
    let extension = match target.as_str() {
        "png" => ".png",
        "webp-lossless" | "webp" => ".webp",
        "jpg" => ".jpg",
        other => {
            return Err(ProcessingError::Failure(format!(
                "不支持的图片目标格式：{other}"
            )));
        }
    };
    if Path::new(&item.output_path).exists() {
        return Err(ProcessingError::Failure(format!(
            "输出文件已存在：{}",
            item.output_path
        )));
    }
    // JPEG 色度上采样在 WIC 与 FFmpeg 间有差异。按输入格式选路，避免把高位深 PNG 压为 8 位。
    let mut header = [0u8; 29];
    let mut file = std::fs::File::open(&item.source_path).map_err(|e| e.to_string())?;
    let plain_png = file.read_exact(&mut header).is_ok()
        && header.starts_with(b"\x89PNG\r\n\x1a\n")
        && header[24] == 8
        && matches!(header[25], 2 | 6);
    drop(file);
    let image = if plain_png {
        Some(codec::decode(
            &item.source_path,
            false,
            128_000_000,
            cancel,
        )?)
    } else {
        None
    };
    let outcome = match (target.as_str(), image.as_ref()) {
        ("png", Some(image)) => codec::encode(
            &item.output_path,
            image,
            &EncodeOptions {
                format: OutputFormat::Png,
                quality: None,
                dpi_x: image.dpi_x,
                dpi_y: image.dpi_y,
                metadata_source: None,
            },
            cancel,
        ),
        (_, pixels) => convert_with_ffmpeg(item, pixels, &target, cancel),
    };
    if let Err(error) = outcome {
        codec::cleanup(&item.output_path);
        return Err(error);
    }
    let bytes = codec::file_length(&item.output_path)?;
    if bytes == 0 {
        codec::cleanup(&item.output_path);
        return Err(ProcessingError::Failure("图片转换输出为空。".to_owned()));
    }
    let (width, height) = match image {
        Some(image) => (image.width, image.height),
        None => codec::encoded_dimensions(&item.output_path)?,
    };
    Ok(ItemResult {
        index: item.index,
        width,
        height,
        bytes,
        target_extension: extension.to_owned(),
    })
}

fn convert_with_ffmpeg(
    item: &Item,
    image: Option<&Image>,
    target: &str,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    cancel.check()?;
    let ffmpeg = item
        .ffmpeg_path
        .as_deref()
        .filter(|p| !p.trim().is_empty())
        .ok_or_else(|| ProcessingError::Failure("未配置 FFmpeg。".into()))?;
    let _slot = acquire_ffmpeg_slot(cancel)?;
    let mut args: Vec<String> = ["-hide_banner", "-nostdin", "-n", "-loglevel", "error"]
        .into_iter()
        .map(str::to_owned)
        .collect();
    if let Some(image) = image {
        args.extend([
            "-f".into(),
            "rawvideo".into(),
            "-pixel_format".into(),
            "bgra".into(),
            "-video_size".into(),
            format!("{}x{}", image.width, image.height),
            "-i".into(),
            "pipe:0".into(),
        ]);
    } else {
        args.extend(["-i".into(), item.source_path.clone()]);
    }
    args.extend(["-frames:v".into(), "1".into(), "-update".into(), "1".into()]);
    if target == "png" {
        args.extend([
            "-c:v".into(),
            "png".into(),
            "-compression_level".into(),
            "6".into(),
        ]);
    } else if target == "jpg" {
        args.extend(["-q:v".into(), "2".into()]);
    } else {
        args.extend(["-c:v".into(), "libwebp".into()]);
        if target == "webp-lossless" {
            args.extend([
                "-lossless".into(),
                "1".into(),
                "-compression_level".into(),
                "4".into(),
            ]);
        } else {
            args.extend(["-quality".into(), "90".into()]);
        }
    }
    args.push(item.output_path.clone());
    let output = run_tool_with_input(
        ffmpeg,
        &args,
        image.map(|value| value.pixels.as_slice()),
        TOOL_TIMEOUT,
        cancel,
    )?;
    if !output.status.success() {
        let message = String::from_utf8_lossy(&output.stderr);
        let concise = message
            .lines()
            .map(str::trim)
            .filter(|line| !line.is_empty())
            .last()
            .unwrap_or("图片转换失败。");
        return Err(ProcessingError::Failure(format!("图片转换失败：{concise}")));
    }
    cancel.check()?;
    Ok(())
}
