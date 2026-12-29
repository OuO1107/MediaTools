//! `image.convert.batch`: still-image format conversion with shared WIC decode
//! and encoding. WebP targets use the configured FFmpeg binary through a raw
//! BGRA pipe so alpha, dimensions and pixel order stay native-endian and lossless.

use super::codec::{self, EncodeOptions, Image, OutputFormat};
use crate::{Cancellation, ProcessingError, batch_response};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::io::Write;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Command, Stdio};
use std::sync::{Condvar, Mutex, OnceLock};
use std::thread;
use std::time::{Duration, Instant};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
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
            )))
        }
    };
    if Path::new(&item.output_path).exists() {
        return Err(ProcessingError::Failure(format!(
            "输出文件已存在：{}",
            item.output_path
        )));
    }
    let image = codec::decode(&item.source_path, false, 128_000_000, cancel)?;
    let outcome = match target.as_str() {
        "png" => codec::encode(
            &item.output_path,
            &image,
            &EncodeOptions {
                format: OutputFormat::Png,
                quality: None,
                dpi_x: image.dpi_x,
                dpi_y: image.dpi_y,
                metadata_source: None,
            },
            cancel,
        ),
        "jpg" | "webp-lossless" | "webp" => {
            let ffmpeg = item
                .ffmpeg_path
                .as_deref()
                .filter(|path| !path.trim().is_empty())
                .unwrap_or("ffmpeg");
            convert_with_ffmpeg(ffmpeg, &item.output_path, &image, target.as_str(), cancel)
        }
        _ => unreachable!(),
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
    Ok(ItemResult {
        index: item.index,
        width: image.width,
        height: image.height,
        bytes,
        target_extension: extension.to_owned(),
    })
}

fn convert_with_ffmpeg(
    ffmpeg: &str,
    output_path: &str,
    image: &Image,
    target: &str,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    cancel.check()?;
    // WIC hands us straight BGRA pixels. Rawvideo consumes them without an
    // intermediate PNG/JPEG, keeping alpha and libwebp/mjpeg quality aligned
    // with the previous FFmpeg pipeline.
    let pixel_format = if image.premultiplied {
        return Err(ProcessingError::Failure(
            "图片编码需要直通 Alpha 像素。".to_owned(),
        ));
    } else {
        "bgra"
    };
    let _slot = acquire_ffmpeg_slot(cancel)?;
    let mut args: Vec<String> = vec![
        "-hide_banner".into(),
        "-nostdin".into(),
        "-y".into(),
        "-loglevel".into(),
        "error".into(),
        "-f".into(),
        "rawvideo".into(),
        "-pixel_format".into(),
        pixel_format.into(),
        "-video_size".into(),
        format!("{}x{}", image.width, image.height),
        "-i".into(),
        "pipe:0".into(),
        "-frames:v".into(),
        "1".into(),
        "-update".into(),
        "1".into(),
    ];
    if target == "jpg" {
        args.extend(["-q:v".into(), "2".into()]);
    } else {
        args.extend(["-c:v".into(), "libwebp".into()]);
        if target == "webp-lossless" {
            args.extend(["-lossless".into(), "1".into(), "-compression_level".into(), "4".into()]);
        } else {
            args.extend(["-quality".into(), "90".into()]);
        }
    }
    args.push(output_path.to_owned());

    let mut command = Command::new(ffmpeg);
    command
        .args(&args)
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::piped())
        .stdout(Stdio::null())
        .stderr(Stdio::piped());
    if let Some(root) = std::env::var_os("MEDIATOOLS_TEST_ROOT").filter(|s| !s.is_empty()) {
        command
            .env_remove("FFREPORT")
            .env("TEMP", &root)
            .env("TMP", root);
    }
    let mut child = command
        .spawn()
        .map_err(|error| ProcessingError::Failure(format!("无法启动 {ffmpeg}：{error}")))?;
    let mut stdin = child
        .stdin
        .take()
        .ok_or_else(|| ProcessingError::Failure("无法打开 FFmpeg 输入管道。".to_owned()))?;
    let mut stderr_pipe = child
        .stderr
        .take()
        .ok_or_else(|| ProcessingError::Failure("无法打开 FFmpeg 错误管道。".to_owned()))?;
    let pixels = image.pixels.clone();
    let writer = thread::spawn(move || -> Result<(), std::io::Error> {
        let result = stdin.write_all(&pixels);
        drop(stdin);
        result
    });
    let reader = thread::spawn(move || {
        let mut text = Vec::new();
        use std::io::Read;
        let _ = stderr_pipe.read_to_end(&mut text);
        text
    });
    let start = Instant::now();
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break Ok(status),
            Ok(None) => {}
            Err(error) => break Err(ProcessingError::Failure(error.to_string())),
        }
        if let Err(error) = cancel.check() {
            break Err(error);
        }
        if start.elapsed() >= TOOL_TIMEOUT {
            break Err(ProcessingError::TimedOut);
        }
        thread::sleep(Duration::from_millis(5));
    };
    if status.is_err() {
        let _ = child.kill();
        let _ = child.wait();
        let _ = writer.join();
        let _ = reader.join();
        return Err(status.unwrap_err());
    }
    let status = status.unwrap();
    let _ = writer.join();
    let stderr = reader.join().unwrap_or_default();
    if !status.success() {
        let message = String::from_utf8_lossy(&stderr);
        let concise = message
            .lines()
            .map(str::trim)
            .filter(|line| !line.is_empty())
            .last()
            .unwrap_or("图片转换失败。");
        return Err(ProcessingError::Failure(format!(
            "图片转换失败：{concise}"
        )));
    }
    cancel.check()?;
    Ok(())
}
