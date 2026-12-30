//! 普通音频/视频转换与图片批处理：隐藏子进程并发排空输出、实时进度与取消、
//! 同卷私有暂存、非覆盖原子发布与失败清理。

use super::{
    StreamInfo, can_remux_streams, failure, full_path_windows, new_guid_n, normalize_extension,
    parent_dir,
};
use crate::{Cancellation, ProcessingError};
use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::HashMap;
use std::ffi::{OsStr, c_void};
use std::fs;
use std::io::{BufRead, BufReader};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::ptr;
use std::sync::{Arc, Mutex, OnceLock};
use std::thread;
use std::time::Duration;

const CREATE_NO_WINDOW: u32 = 0x08000000;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn MoveFileExW(existing: *const u16, new_name: *const u16, flags: u32) -> i32;
}

fn wide_null(text: &str) -> Vec<u16> {
    OsStr::new(text).encode_wide().chain(std::iter::once(0)).collect()
}

fn move_non_overwrite(from: &str, to: &str) -> Result<(), std::io::Error> {
    const MOVEFILE_WRITE_THROUGH: u32 = 0x8;
    let from_w = wide_null(from);
    let to_w = wide_null(to);
    let ok = unsafe {
        MoveFileExW(
            from_w.as_ptr(),
            to_w.as_ptr(),
            MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok == 0 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(())
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ConvertProgress {
    percent: f64,
    stage_text: String,
    used_transcode: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ImageProgress {
    index: i64,
    percent: f64,
    stage_text: String,
    used_transcode: bool,
}

fn report_convert(
    cancel: &Cancellation,
    percent: f64,
    stage_text: &str,
    used_transcode: bool,
) -> Result<(), ProcessingError> {
    cancel.report(&ConvertProgress {
        percent,
        stage_text: stage_text.to_string(),
        used_transcode,
    })
}

fn report_image(
    cancel: &Cancellation,
    index: i64,
    percent: f64,
    stage_text: &str,
    used_transcode: bool,
) -> Result<(), ProcessingError> {
    cancel.report(&ImageProgress {
        index,
        percent,
        stage_text: stage_text.to_string(),
        used_transcode,
    })
}

fn try_delete_file(path: &str) {
    let _ = fs::remove_file(path);
}

struct StagingGuard {
    path: String,
}

impl Drop for StagingGuard {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.path);
    }
}

fn create_staging_dir(final_path: &str) -> Result<StagingGuard, String> {
    let parent = parent_dir(final_path).ok_or_else(|| "输出路径缺少父目录。".to_string())?;
    fs::create_dir_all(&parent).map_err(|e| e.to_string())?;
    let path = format!(
        "{}\\.mtconv-stage-{}",
        parent.trim_end_matches('\\'),
        new_guid_n()
    );
    fs::create_dir(&path).map_err(|e| e.to_string())?;
    Ok(StagingGuard { path })
}

struct FfmpegOutcome {
    success: bool,
    cancelled: bool,
    error_message: String,
    raw_stderr: String,
}

fn kill_and_reap(child: &mut Child) {
    let _ = child.kill();
    let _ = child.wait();
}

fn duration_regex() -> &'static Regex {
    static REGEX: OnceLock<Regex> = OnceLock::new();
    REGEX.get_or_init(|| {
        Regex::new(r"Duration:\s*(\d{2}):(\d{2}):(\d{2})(?:\.(\d+))?").expect("duration regex")
    })
}

fn parse_duration_line(line: &str) -> Option<f64> {
    let caps = duration_regex().captures(line)?;
    let h = caps.get(1)?.as_str().parse::<f64>().ok()?;
    let m = caps.get(2)?.as_str().parse::<f64>().ok()?;
    let s = caps.get(3)?.as_str().parse::<f64>().ok()?;
    let frac = caps
        .get(4)
        .map(|v| format!("0.{}", v.as_str()).parse::<f64>().ok())
        .unwrap_or(Some(0.0))?;
    let parsed = h * 3600.0 + m * 60.0 + s + frac;
    if parsed > 0.0 && parsed.is_finite() { Some(parsed) } else { None }
}

fn extract_concise_ffmpeg_error(lines: &[String]) -> String {
    for line in lines.iter().rev() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        if trimmed.to_ascii_lowercase().starts_with("frame=") {
            continue;
        }
        let lower = trimmed.to_ascii_lowercase();
        if lower.contains("invalid data found") {
            return "源文件数据损坏或不是有效的媒体格式。".to_string();
        }
        if lower.contains("no such file") {
            return "无法访问源文件或输出路径。".to_string();
        }
        if lower.contains("permission denied") {
            return "输出目录权限不足，无法写入文件。".to_string();
        }
        if lower.contains("no space left") {
            return "磁盘空间不足，无法写入输出文件。".to_string();
        }
        let text = if trimmed.chars().count() > 110 {
            format!("{}…", trimmed.chars().take(110).collect::<String>())
        } else {
            trimmed.to_string()
        };
        return format!("FFmpeg 转换失败：{text}");
    }
    "FFmpeg 转换失败（返回非零退出码）。".to_string()
}

fn run_ffmpeg(
    ffmpeg_path: &str,
    args: &[String],
    known_duration: f64,
    stage_text: &str,
    used_transcode: bool,
    cancel: &Cancellation,
) -> FfmpegOutcome {
    let mut command = Command::new(ffmpeg_path);
    command
        .args(args)
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    if let Some(root) = std::env::var_os("MEDIATOOLS_TEST_ROOT").filter(|s| !s.is_empty()) {
        command.env_remove("FFREPORT").env("TEMP", &root).env("TMP", root);
        if let Some(dir) = Path::new(ffmpeg_path).parent() {
            command.current_dir(dir);
        }
    }
    let mut child = match command.spawn() {
        Ok(child) => child,
        Err(_) => {
            return FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: "无法启动 FFmpeg 进程。".to_string(),
                raw_stderr: String::new(),
            };
        }
    };
    let stdout = match child.stdout.take() {
        Some(pipe) => pipe,
        None => {
            kill_and_reap(&mut child);
            return FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: "无法读取 FFmpeg 输出。".to_string(),
                raw_stderr: String::new(),
            };
        }
    };
    let stderr = match child.stderr.take() {
        Some(pipe) => pipe,
        None => {
            kill_and_reap(&mut child);
            return FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: "无法读取 FFmpeg 错误输出。".to_string(),
                raw_stderr: String::new(),
            };
        }
    };
    let duration = Arc::new(Mutex::new(known_duration));
    let stderr_lines: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
    let progress_error: Arc<Mutex<Option<ProcessingError>>> = Arc::new(Mutex::new(None));
    let stage_owned = stage_text.to_string();
    let err_duration = Arc::clone(&duration);
    let err_lines = Arc::clone(&stderr_lines);
    let stderr_thread = thread::spawn(move || {
        let reader = BufReader::new(stderr);
        for line in reader.lines().map_while(Result::ok) {
            {
                let mut dur = err_duration.lock().unwrap_or_else(|e| e.into_inner());
                if *dur <= 0.0 {
                    if let Some(parsed) = parse_duration_line(&line) {
                        *dur = parsed;
                    }
                }
            }
            let mut lines = err_lines.lock().unwrap_or_else(|e| e.into_inner());
            if lines.len() >= 40 {
                lines.remove(0);
            }
            lines.push(line);
        }
    });
    let out_duration = Arc::clone(&duration);
    let out_error = Arc::clone(&progress_error);
    let out_cancel = Cancellation {
        callback: cancel.callback,
        progress: cancel.progress,
        context: cancel.context,
    };
    let out_stage = stage_owned;
    let stdout_thread = thread::spawn(move || {
        let reader = BufReader::new(stdout);
        for line in reader.lines().map_while(Result::ok) {
            let line = line.trim_end_matches('\r').to_string();
            let report_result: Option<Result<(), ProcessingError>> = if let Some(value) = line.strip_prefix("out_time_us=") {
                if let Ok(us) = value.trim().parse::<i64>() {
                    if us >= 0 {
                        let dur = *out_duration.lock().unwrap_or_else(|e| e.into_inner());
                        if dur > 0.0 {
                            let pct = ((us as f64 / 1_000_000.0) / dur * 100.0).clamp(0.0, 99.0);
                            Some(report_convert(&out_cancel, pct, &out_stage, used_transcode))
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                } else {
                    None
                }
            } else if line == "progress=end" {
                Some(report_convert(&out_cancel, 100.0, &out_stage, used_transcode))
            } else {
                None
            };
            if let Some(Err(err)) = report_result {
                let mut slot = out_error.lock().unwrap_or_else(|e| e.into_inner());
                if slot.is_none() {
                    *slot = Some(err);
                }
                break;
            }
        }
    });

    let mut cancelled_by_cancel = false;
    let mut fatal_error: Option<String> = None;
    let mut exited_normally = false;
    loop {
        if let Err(err) = cancel.check() {
            match err {
                ProcessingError::Cancelled => cancelled_by_cancel = true,
                ProcessingError::TimedOut => {
                    cancelled_by_cancel = true;
                }
                ProcessingError::Failure(message) => fatal_error = Some(message),
            }
            kill_and_reap(&mut child);
            break;
        }
        if let Some(err) = progress_error.lock().unwrap_or_else(|e| e.into_inner()).take() {
            match err {
                ProcessingError::Cancelled => cancelled_by_cancel = true,
                ProcessingError::TimedOut => cancelled_by_cancel = true,
                ProcessingError::Failure(message) => fatal_error = Some(message),
            }
            kill_and_reap(&mut child);
            break;
        }
        match child.try_wait() {
            Ok(Some(_)) => {
                exited_normally = true;
                break;
            }
            Ok(None) => thread::sleep(Duration::from_millis(5)),
            Err(err) => {
                fatal_error = Some(format!("等待 FFmpeg 失败：{err}"));
                kill_and_reap(&mut child);
                break;
            }
        }
    }
    let _ = stdout_thread.join();
    let _ = stderr_thread.join();
    if let Some(message) = fatal_error {
        return FfmpegOutcome {
            success: false,
            cancelled: false,
            error_message: message,
            raw_stderr: String::new(),
        };
    }
    if cancelled_by_cancel {
        return FfmpegOutcome {
            success: false,
            cancelled: true,
            error_message: "已取消".to_string(),
            raw_stderr: String::new(),
        };
    }
    if !exited_normally {
        return FfmpegOutcome {
            success: false,
            cancelled: false,
            error_message: "FFmpeg 进程未正常结束。".to_string(),
            raw_stderr: String::new(),
        };
    }
    if let Some(err) = progress_error.lock().unwrap_or_else(|e| e.into_inner()).take() {
        return match err {
            ProcessingError::Cancelled => FfmpegOutcome {
                success: false,
                cancelled: true,
                error_message: "已取消".to_string(),
                raw_stderr: String::new(),
            },
            ProcessingError::TimedOut => FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: "操作超时。".to_string(),
                raw_stderr: String::new(),
            },
            ProcessingError::Failure(message) => FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: message,
                raw_stderr: String::new(),
            },
        };
    }
    if let Err(err) = cancel.check() {
        return match err {
            ProcessingError::Cancelled => FfmpegOutcome {
                success: false,
                cancelled: true,
                error_message: "已取消".to_string(),
                raw_stderr: String::new(),
            },
            ProcessingError::TimedOut => FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: "操作超时。".to_string(),
                raw_stderr: String::new(),
            },
            ProcessingError::Failure(message) => FfmpegOutcome {
                success: false,
                cancelled: false,
                error_message: message,
                raw_stderr: String::new(),
            },
        };
    }
    let exit_code = match child.try_wait() {
        Ok(Some(status)) => status.code().unwrap_or(-1),
        _ => -1,
    };
    let lines = stderr_lines.lock().unwrap_or_else(|e| e.into_inner()).clone();
    let raw_stderr = lines.join("\n");
    if exit_code == 0 {
        FfmpegOutcome {
            success: true,
            cancelled: false,
            error_message: String::new(),
            raw_stderr,
        }
    } else {
        let concise = extract_concise_ffmpeg_error(&lines);
        FfmpegOutcome {
            success: false,
            cancelled: false,
            error_message: concise,
            raw_stderr,
        }
    }
}

fn build_audio_args(
    input: &str,
    output: &str,
    audio_target_id: &str,
    stream_info: &StreamInfo,
    explicit_audio_map: bool,
) -> Vec<String> {
    let mut args: Vec<String> = vec![
        "-hide_banner", "-nostdin", "-y", "-loglevel", "info", "-progress", "pipe:1",
        "-nostats", "-i", input, "-vn", "-map_metadata", "0",
    ]
    .into_iter()
    .map(str::to_string)
    .collect();
    if explicit_audio_map {
        args.push("-map".to_string());
        args.push("0:a:0".to_string());
    }
    match audio_target_id.to_ascii_lowercase().as_str() {
        "flac" => args.extend(["-c:a", "flac", "-compression_level", "5"].map(str::to_string)),
        "wav" => {
            let codec = if stream_info.audio_bits_per_sample >= 24 {
                "pcm_s24le"
            } else {
                "pcm_s16le"
            };
            args.extend(["-c:a".to_string(), codec.to_string()]);
        }
        "mp3" => args.extend(["-c:a", "libmp3lame", "-b:a", "320k"].map(str::to_string)),
        "aac" => args.extend(["-c:a", "aac", "-b:a", "256k"].map(str::to_string)),
        "ogg" => args.extend(["-c:a", "libvorbis", "-q:a", "6"].map(str::to_string)),
        _ => args.extend(["-c:a", "flac"].map(str::to_string)),
    }
    args.push(output.to_string());
    args
}

fn build_video_remux_args(input: &str, output: &str, container: &str) -> Vec<String> {
    let mut args: Vec<String> = vec![
        "-hide_banner", "-nostdin", "-y", "-loglevel", "info", "-progress", "pipe:1",
        "-nostats", "-i", input, "-map", "0:v:0?", "-map", "0:a?", "-map_metadata", "0",
        "-c", "copy",
    ]
    .into_iter()
    .map(str::to_string)
    .collect();
    if container == "mp4" || container == "mov" {
        args.push("-movflags".to_string());
        args.push("+faststart".to_string());
    }
    args.push(output.to_string());
    args
}

fn build_video_transcode_args(
    input: &str,
    output: &str,
    container: &str,
    stream_info: &StreamInfo,
) -> Vec<String> {
    let mut args: Vec<String> = vec![
        "-hide_banner", "-nostdin", "-y", "-loglevel", "info", "-progress", "pipe:1",
        "-nostats", "-i", input, "-map", "0:v:0?", "-map", "0:a?", "-map_metadata", "0",
    ]
    .into_iter()
    .map(str::to_string)
    .collect();
    let can_copy_video = stream_info.probed
        && stream_info.has_video
        && !stream_info.video_codec.is_empty()
        && super::is_video_codec_compatible(&stream_info.video_codec, container);
    match container {
        "webm" => {
            if can_copy_video {
                args.extend(["-c:v", "copy"].map(str::to_string));
            } else {
                args.extend(
                    [
                        "-c:v", "libvpx-vp9", "-crf", "28", "-b:v", "0", "-deadline", "good",
                        "-cpu-used", "2", "-row-mt", "1",
                    ]
                    .map(str::to_string),
                );
            }
            args.extend(["-c:a", "libopus", "-b:a", "192k"].map(str::to_string));
        }
        "mkv" => {
            if can_copy_video {
                args.extend(["-c:v", "copy"].map(str::to_string));
            } else {
                args.extend(
                    ["-c:v", "libx264", "-crf", "18", "-preset", "medium", "-pix_fmt", "yuv420p"]
                        .map(str::to_string),
                );
            }
            args.extend(["-c:a", "flac"].map(str::to_string));
        }
        _ => {
            if can_copy_video {
                args.extend(["-c:v", "copy"].map(str::to_string));
            } else {
                args.extend(
                    ["-c:v", "libx264", "-crf", "18", "-preset", "medium", "-pix_fmt", "yuv420p"]
                        .map(str::to_string),
                );
            }
            args.extend(
                ["-c:a", "aac", "-b:a", "256k", "-movflags", "+faststart"].map(str::to_string),
            );
        }
    }
    args.push(output.to_string());
    args
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ConvertTarget {
    id: String,
    extension: String,
    short_name: String,
    is_lossless: bool,
    #[serde(default)]
    is_audio_extraction: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ConvertRequest {
    source_path: String,
    category: String,
    target: ConvertTarget,
    final_path: String,
    ffmpeg_path: String,
    #[serde(default)]
    stream_info: Option<StreamInfo>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ConvertResult {
    success: bool,
    cancelled: bool,
    output_path: String,
    output_extension: String,
    used_transcode: bool,
    summary_text: String,
    error_message: String,
    published: bool,
}

impl ConvertResult {
    fn ok(path: &str, ext: &str, used: bool, summary: String) -> Self {
        Self {
            success: true,
            cancelled: false,
            output_path: path.to_string(),
            output_extension: ext.to_string(),
            used_transcode: used,
            summary_text: summary,
            error_message: String::new(),
            published: true,
        }
    }
    fn fail(message: impl Into<String>) -> Self {
        Self {
            success: false,
            cancelled: false,
            output_path: String::new(),
            output_extension: String::new(),
            used_transcode: false,
            summary_text: String::new(),
            error_message: message.into(),
            published: false,
        }
    }
    fn canceled() -> Self {
        Self {
            success: false,
            cancelled: true,
            output_path: String::new(),
            output_extension: String::new(),
            used_transcode: false,
            summary_text: "已取消".to_string(),
            error_message: String::new(),
            published: false,
        }
    }
}

fn publish_and_finish(
    result: ConvertResult,
    cancel: &Cancellation,
    percent: f64,
    stage_text: &str,
    used_transcode: bool,
    final_path: &str,
    temp_path: &str,
    prefix: &str,
) -> ConvertResult {
    match move_non_overwrite(temp_path, final_path) {
        Ok(()) => {
            // 发布已原子提交：即使随后收到取消，也返回已落盘结果。
            let _ = report_convert(cancel, percent, stage_text, used_transcode);
            result
        }
        Err(err) => ConvertResult::fail(format!("{prefix}{err}")),
    }
}

pub(crate) fn op_convert(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ConvertRequest = serde_json::from_value(payload)
        .map_err(|e| failure(format!("格式转换请求无效：{e}")))?;
    let stream_info = request.stream_info.clone().unwrap_or_else(StreamInfo::empty);
    let target = &request.target;
    let extension = normalize_extension(&target.extension);
    let result = match request.category.as_str() {
        "audio" => convert_audio(&request, &stream_info, cancel, &extension),
        "video" if target.is_audio_extraction => {
            convert_extract(&request, &stream_info, cancel, &extension)
        }
        "video" => convert_video(&request, &stream_info, cancel, &extension),
        _ => ConvertResult::fail("暂不支持的媒体分类。"),
    };
    Ok(json!({ "result": result }))
}

fn convert_audio(
    request: &ConvertRequest,
    stream_info: &StreamInfo,
    cancel: &Cancellation,
    extension: &str,
) -> ConvertResult {
    let staging = match create_staging_dir(&request.final_path) {
        Ok(staging) => staging,
        Err(err) => return ConvertResult::fail(format!("音频转换失败：{err}")),
    };
    let temp_path = format!("{}\\output{}", staging.path, extension);
    let short_name = &request.target.short_name;
    let stage_text = format!("正在转为 {short_name}");
    if let Err(err) = report_convert(cancel, 0.0, &stage_text, false) {
        return match err {
            ProcessingError::Cancelled => ConvertResult::canceled(),
            ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
            ProcessingError::Failure(message) => ConvertResult::fail(format!("音频转换失败：{message}")),
        };
    }
    let args = build_audio_args(&request.source_path, &temp_path, &request.target.id, stream_info, false);
    let run = run_ffmpeg(
        &request.ffmpeg_path,
        &args,
        stream_info.duration_seconds,
        &stage_text,
        false,
        cancel,
    );
    if run.cancelled {
        return ConvertResult::canceled();
    }
    if !run.success {
        return ConvertResult::fail(run.error_message);
    }
    if let Err(err) = cancel.check() {
        return match err {
            ProcessingError::Cancelled => ConvertResult::canceled(),
            ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
            ProcessingError::Failure(message) => ConvertResult::fail(format!("音频转换失败：{message}")),
        };
    }
    let summary = if request.target.is_lossless {
        format!("无损 · {short_name}")
    } else {
        format!("已完成 · {short_name}")
    };
    let result = ConvertResult::ok(&request.final_path, &request.target.extension, false, summary);
    publish_and_finish(result, cancel, 100.0, "已完成", false, &request.final_path, &temp_path, "音频转换失败：")
}

fn convert_extract(
    request: &ConvertRequest,
    stream_info: &StreamInfo,
    cancel: &Cancellation,
    extension: &str,
) -> ConvertResult {
    if stream_info.probed && !stream_info.has_audio {
        return ConvertResult::fail("该视频不包含音轨，无法提取音频。");
    }
    let audio_target_id = if request.target.id.to_ascii_lowercase().starts_with("extract:") {
        request.target.id[8..].to_string()
    } else {
        request.target.id.clone()
    };
    let staging = match create_staging_dir(&request.final_path) {
        Ok(staging) => staging,
        Err(err) => return ConvertResult::fail(format!("音频提取失败：{err}")),
    };
    let temp_path = format!("{}\\output{}", staging.path, extension);
    let short_name = &request.target.short_name;
    let stage_text = format!("正在提取 {short_name}");
    if let Err(err) = report_convert(cancel, 0.0, &stage_text, false) {
        return match err {
            ProcessingError::Cancelled => ConvertResult::canceled(),
            ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
            ProcessingError::Failure(message) => ConvertResult::fail(format!("音频提取失败：{message}")),
        };
    }
    let args = build_audio_args(
        &request.source_path,
        &temp_path,
        &audio_target_id,
        stream_info,
        true,
    );
    let run = run_ffmpeg(
        &request.ffmpeg_path,
        &args,
        stream_info.duration_seconds,
        &stage_text,
        false,
        cancel,
    );
    if run.cancelled {
        return ConvertResult::canceled();
    }
    if !run.success {
        let lower = run.raw_stderr.to_ascii_lowercase();
        if lower.contains("matches no streams") || lower.contains("does not contain any stream") {
            return ConvertResult::fail("该视频不包含音轨，无法提取音频。");
        }
        return ConvertResult::fail(run.error_message);
    }
    if let Err(err) = cancel.check() {
        return match err {
            ProcessingError::Cancelled => ConvertResult::canceled(),
            ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
            ProcessingError::Failure(message) => ConvertResult::fail(format!("音频提取失败：{message}")),
        };
    }
    let summary = if request.target.is_lossless {
        format!("已提取无损 · {short_name}")
    } else {
        format!("已提取 · {short_name}")
    };
    let result = ConvertResult::ok(&request.final_path, &request.target.extension, false, summary);
    publish_and_finish(result, cancel, 100.0, "已完成", false, &request.final_path, &temp_path, "音频提取失败：")
}

fn convert_video(
    request: &ConvertRequest,
    stream_info: &StreamInfo,
    cancel: &Cancellation,
    extension: &str,
) -> ConvertResult {
    let container = request.target.id.to_ascii_lowercase();
    let staging = match create_staging_dir(&request.final_path) {
        Ok(staging) => staging,
        Err(err) => return ConvertResult::fail(format!("视频转换失败：{err}")),
    };
    let temp_path = format!("{}\\output{}", staging.path, extension);
    let short_name = &request.target.short_name;
    let try_stream_copy_first = if !stream_info.probed {
        container != "webm"
            || super::extension_lower(&request.source_path) == ".webm"
    } else {
        can_remux_streams(
            Some(&stream_info.video_codec),
            Some(&stream_info.audio_codec),
            stream_info.has_video,
            stream_info.has_audio,
            &container,
        )
    };
    if try_stream_copy_first {
        let stage_text = format!("正在无损换封装 ({short_name})");
        if let Err(err) = report_convert(cancel, 0.0, &stage_text, false) {
            return match err {
                ProcessingError::Cancelled => ConvertResult::canceled(),
                ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
                ProcessingError::Failure(message) => ConvertResult::fail(format!("视频转换失败：{message}")),
            };
        }
        let args = build_video_remux_args(&request.source_path, &temp_path, &container);
        let remux_run = run_ffmpeg(
            &request.ffmpeg_path,
            &args,
            stream_info.duration_seconds,
            &stage_text,
            false,
            cancel,
        );
        if remux_run.cancelled {
            return ConvertResult::canceled();
        }
        if remux_run.success {
            let valid = fs::metadata(&temp_path).map(|m| m.len() > 0).unwrap_or(false);
            if valid {
                if let Err(err) = cancel.check() {
                    return match err {
                        ProcessingError::Cancelled => ConvertResult::canceled(),
                        ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
                        ProcessingError::Failure(message) => ConvertResult::fail(format!("视频转换失败：{message}")),
                    };
                }
                let result = ConvertResult::ok(
                    &request.final_path,
                    &request.target.extension,
                    false,
                    format!("无损换封装 · {short_name}"),
                );
                return publish_and_finish(
                    result,
                    cancel,
                    100.0,
                    "已完成",
                    false,
                    &request.final_path,
                    &temp_path,
                    "视频转换失败：",
                );
            }
        }
        try_delete_file(&temp_path);
    }
    let stage_text = format!("正在转码 ({short_name})");
    if let Err(err) = report_convert(cancel, 0.0, &stage_text, true) {
        return match err {
            ProcessingError::Cancelled => ConvertResult::canceled(),
            ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
            ProcessingError::Failure(message) => ConvertResult::fail(format!("视频转换失败：{message}")),
        };
    }
    let args = build_video_transcode_args(&request.source_path, &temp_path, &container, stream_info);
    let run = run_ffmpeg(
        &request.ffmpeg_path,
        &args,
        stream_info.duration_seconds,
        &stage_text,
        true,
        cancel,
    );
    if run.cancelled {
        return ConvertResult::canceled();
    }
    if !run.success {
        return ConvertResult::fail(run.error_message);
    }
    if let Err(err) = cancel.check() {
        return match err {
            ProcessingError::Cancelled => ConvertResult::canceled(),
            ProcessingError::TimedOut => ConvertResult::fail("操作超时。"),
            ProcessingError::Failure(message) => ConvertResult::fail(format!("视频转换失败：{message}")),
        };
    }
    let result = ConvertResult::ok(
        &request.final_path,
        &request.target.extension,
        true,
        format!("转码完成 · {short_name}"),
    );
    publish_and_finish(result, cancel, 100.0, "已完成", true, &request.final_path, &temp_path, "视频转换失败：")
}

// ---------- image batch ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImageBatchItem {
    index: i64,
    source_path: String,
    target_id: String,
    target_extension: String,
    short_name: String,
    is_lossless: bool,
    final_path: String,
    ffmpeg_path: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImageBatchRequest {
    items: Vec<ImageBatchItem>,
}

struct PreparedImage {
    input_pos: usize,
    original_index: i64,
    source_path: String,
    target_id: String,
    final_path: String,
    target_extension: String,
    temp_path: String,
    ffmpeg_path: String,
    short_name: String,
    is_lossless: bool,
    published: bool,
}

fn invoke_image_batch(payload: &Value, cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request = json!({
        "apiVersion": 2,
        "operation": "image.convert.batch",
        "payload": payload
    });
    let bytes = serde_json::to_vec(&request).map_err(|e| failure(e.to_string()))?;
    let mut response_ptr: *mut u8 = ptr::null_mut();
    let mut response_len: usize = 0;
    let status = unsafe {
        crate::mt_backend_execute_progress(
            bytes.as_ptr(),
            bytes.len(),
            ptr::null(),
            0,
            cancel.callback,
            cancel.context as *mut c_void,
            None,
            &mut response_ptr,
            &mut response_len,
        )
    };
    if status != 0 {
        return Err(failure(format!("图片转换后端调用失败，状态码 {status}。")));
    }
    if response_ptr.is_null() || response_len == 0 {
        return Err(failure("图片转换后端返回了无效缓冲区。"));
    }
    let slice = unsafe { std::slice::from_raw_parts(response_ptr, response_len) };
    let parsed = serde_json::from_slice::<Value>(slice)
        .map_err(|e| failure(format!("图片转换后端响应无效：{e}")));
    unsafe {
        crate::mt_backend_free_buffer(response_ptr, response_len);
    }
    parsed
}

pub(crate) fn op_images_batch(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: ImageBatchRequest = serde_json::from_value(payload)
        .map_err(|e| failure(format!("图片批量转换请求无效：{e}")))?;
    let item_count = request.items.len();
    let mut results: Vec<Option<Value>> = vec![None; item_count];
    let mut staging_by_parent: HashMap<String, usize> = HashMap::new();
    let mut staging_guards: Vec<StagingGuard> = Vec::new();
    let mut prepared: Vec<PreparedImage> = Vec::new();
    let mut original_to_result: HashMap<usize, usize> = HashMap::new();

    fn fail_item(index: i64, message: impl Into<String>) -> Value {
        json!({
            "index": index,
            "success": false,
            "cancelled": false,
            "outputPath": "",
            "outputExtension": "",
            "usedTranscode": false,
            "summaryText": "",
            "errorMessage": message.into(),
            "published": false
        })
    }
    fn cancel_item(index: i64) -> Value {
        json!({
            "index": index,
            "success": false,
            "cancelled": true,
            "outputPath": "",
            "outputExtension": "",
            "usedTranscode": false,
            "summaryText": "已取消",
            "errorMessage": "",
            "published": false
        })
    }

    for (pos, item) in request.items.iter().enumerate() {
        original_to_result.insert(item.index as usize, pos);
        if let Err(err) = cancel.check() {
            results[pos] = Some(match err {
                ProcessingError::Cancelled => cancel_item(item.index),
                ProcessingError::TimedOut => fail_item(item.index, "图片转换失败：图片转换超时。"),
                ProcessingError::Failure(message) => fail_item(item.index, format!("图片转换失败：{message}")),
            });
            continue;
        }
        let parent = parent_dir(&item.final_path).unwrap_or_default();
        let key = parent.to_lowercase();
        let staging_index = if let Some(existing) = staging_by_parent.get(&key) {
            *existing
        } else {
            match create_staging_dir(&item.final_path) {
                Ok(guard) => {
                    let idx = staging_guards.len();
                    staging_guards.push(guard);
                    staging_by_parent.insert(key, idx);
                    idx
                }
                Err(err) => {
                    results[pos] = Some(fail_item(item.index, format!("图片转换失败：{err}")));
                    continue;
                }
            }
        };
        let extension = normalize_extension(&item.target_extension);
        let temp_path = format!(
            "{}\\{:05}-{}{}",
            staging_guards[staging_index].path,
            prepared.len(),
            new_guid_n(),
            extension
        );
        let stage_text = format!("正在转为 {}", item.short_name);
        if let Err(err) = report_image(cancel, item.index, 15.0, &stage_text, false) {
            results[pos] = Some(match err {
                ProcessingError::Cancelled => cancel_item(item.index),
                ProcessingError::TimedOut => fail_item(item.index, "图片转换失败：图片转换超时。"),
                ProcessingError::Failure(message) => fail_item(item.index, format!("图片转换失败：{message}")),
            });
            continue;
        }
        prepared.push(PreparedImage {
            input_pos: pos,
            original_index: item.index,
            source_path: item.source_path.clone(),
            target_id: item.target_id.clone(),
            final_path: item.final_path.clone(),
            target_extension: normalize_extension(&item.target_extension),
            temp_path,
            ffmpeg_path: item.ffmpeg_path.clone(),
            short_name: item.short_name.clone(),
            is_lossless: item.is_lossless,
            published: false,
        });
    }

    let mut pending: Vec<usize> = (0..prepared.len()).collect();
    let maximum_passes = prepared.len() + 1;
    let mut pass = 0;
    while !pending.is_empty() && pass < maximum_passes {
        pass += 1;
        match cancel.check() {
            Ok(()) => {}
            Err(err) => {
                for &entry_idx in &pending {
                    let entry = &mut prepared[entry_idx];
                    results[entry.input_pos] = Some(match &err {
                        ProcessingError::Cancelled => cancel_item(entry.original_index),
                        ProcessingError::TimedOut => fail_item(entry.original_index, "图片转换失败：图片转换超时。"),
                        ProcessingError::Failure(message) => fail_item(entry.original_index, format!("图片转换失败：{message}")),
                    });
                    try_delete_file(&entry.temp_path);
                }
                pending.clear();
                break;
            }
        }
        let mut backend_items: Vec<Value> = Vec::with_capacity(pending.len());
        for (nested_index, &entry_idx) in pending.iter().enumerate() {
            try_delete_file(&prepared[entry_idx].temp_path);
            backend_items.push(json!({
                "index": nested_index,
                "sourcePath": prepared[entry_idx].source_path,
                "targetId": prepared[entry_idx].target_id,
                "outputPath": prepared[entry_idx].temp_path,
                "ffmpegPath": prepared[entry_idx].ffmpeg_path
            }));
        }
        let nested_payload = json!({ "items": backend_items });
        let nested = match invoke_image_batch(&nested_payload, cancel) {
            Ok(value) => value,
            Err(err) => {
                let message = match err {
                    ProcessingError::Cancelled => "已取消".to_string(),
                    ProcessingError::TimedOut => "图片转换超时。".to_string(),
                    ProcessingError::Failure(m) => m,
                };
                for &entry_idx in &pending {
                    let entry = &mut prepared[entry_idx];
                    results[entry.input_pos] = Some(fail_item(entry.original_index, format!("图片转换失败：{message}")));
                    try_delete_file(&entry.temp_path);
                }
                pending.clear();
                break;
            }
        };
        match cancel.check() {
            Ok(()) => {}
            Err(err) => {
                for &entry_idx in &pending {
                    let entry = &mut prepared[entry_idx];
                    results[entry.input_pos] = Some(match &err {
                        ProcessingError::Cancelled => cancel_item(entry.original_index),
                        ProcessingError::TimedOut => fail_item(entry.original_index, "图片转换失败：图片转换超时。"),
                        ProcessingError::Failure(message) => fail_item(entry.original_index, format!("图片转换失败：{message}")),
                    });
                    try_delete_file(&entry.temp_path);
                }
                pending.clear();
                break;
            }
        }
        let nested_payload_value = nested.get("payload");
        if nested_payload_value.is_none() || nested_payload_value == Some(&Value::Null) {
            if nested.get("cancelled").and_then(Value::as_bool) == Some(true) {
                let mut retry: Vec<usize> = Vec::new();
                for &entry_idx in &pending {
                    try_delete_file(&prepared[entry_idx].temp_path);
                    retry.push(entry_idx);
                }
                pending = retry;
                continue;
            }
            let timed_out = nested.get("timedOut").and_then(Value::as_bool) == Some(true);
            let root_error = nested.get("error").and_then(Value::as_str).unwrap_or("图片转换后端没有返回结果。");
            let message = format!(
                "图片转换失败：{}",
                if timed_out { "图片转换超时。" } else { root_error }
            );
            for &entry_idx in &pending {
                let entry = &mut prepared[entry_idx];
                results[entry.input_pos] = Some(fail_item(entry.original_index, &message));
                try_delete_file(&entry.temp_path);
            }
            pending.clear();
            break;
        }
        let nested_items = nested_payload_value
            .and_then(|p| p.get("items"))
            .and_then(Value::as_array);
        let Some(nested_items) = nested_items else {
            for &entry_idx in &pending {
                let entry = &mut prepared[entry_idx];
                results[entry.input_pos] = Some(fail_item(entry.original_index, "图片转换失败：图片转换后端返回的结果数量无效。"));
                try_delete_file(&entry.temp_path);
            }
            pending.clear();
            break;
        };
        if nested_items.len() != pending.len() {
            for &entry_idx in &pending {
                let entry = &mut prepared[entry_idx];
                results[entry.input_pos] = Some(fail_item(entry.original_index, "图片转换失败：图片转换后端返回的结果数量无效。"));
                try_delete_file(&entry.temp_path);
            }
            pending.clear();
            break;
        }
        // Indexed lookup with uniqueness validation.
        let mut by_index: Vec<Option<&Value>> = vec![None; pending.len()];
        let mut invalid = false;
        for item in nested_items {
            let Some(obj) = item.as_object() else { invalid = true; break; };
            let idx = obj.get("index").and_then(Value::as_i64).unwrap_or(-1);
            if idx < 0 || idx as usize >= pending.len() || by_index[idx as usize].is_some() {
                invalid = true;
                break;
            }
            by_index[idx as usize] = Some(item);
        }
        if invalid {
            for &entry_idx in &pending {
                let entry = &mut prepared[entry_idx];
                results[entry.input_pos] = Some(fail_item(entry.original_index, "图片转换失败：图片转换后端返回的结果无效。"));
                try_delete_file(&entry.temp_path);
            }
            pending.clear();
            break;
        }
        let root_error = nested.get("error").and_then(Value::as_str).unwrap_or("图片转换失败。");
        let mut retry: Vec<usize> = Vec::new();
        for (nested_index, &entry_idx) in pending.iter().enumerate() {
            let entry = &mut prepared[entry_idx];
            let native = by_index[nested_index].expect("indexed");
            let native_cancelled = native.get("cancelled").and_then(Value::as_bool) == Some(true);
            let native_timed_out = native.get("timedOut").and_then(Value::as_bool) == Some(true);
            let native_ok = native.get("ok").and_then(Value::as_bool) == Some(true);
            let data_is_null = native.get("data").map(Value::is_null).unwrap_or(true);
            if native_cancelled {
                try_delete_file(&entry.temp_path);
                retry.push(entry_idx);
                continue;
            }
            if native_timed_out {
                results[entry.input_pos] = Some(fail_item(entry.original_index, "图片转换失败：图片转换超时。"));
                try_delete_file(&entry.temp_path);
                continue;
            }
            if !native_ok || data_is_null {
                let native_error = native
                    .get("error")
                    .and_then(Value::as_str)
                    .unwrap_or(root_error);
                results[entry.input_pos] = Some(fail_item(entry.original_index, format!("图片转换失败：{native_error}")));
                try_delete_file(&entry.temp_path);
                continue;
            }
            if !Path::new(&entry.temp_path).is_file() {
                results[entry.input_pos] = Some(fail_item(entry.original_index, "图片转换失败：图片转换后端未生成临时文件。"));
                continue;
            }
            match cancel.check() {
                Ok(()) => {}
                Err(err) => {
                    results[entry.input_pos] = Some(match err {
                        ProcessingError::Cancelled => cancel_item(entry.original_index),
                        ProcessingError::TimedOut => fail_item(entry.original_index, "图片转换失败：图片转换超时。"),
                        ProcessingError::Failure(message) => fail_item(entry.original_index, format!("图片转换失败：{message}")),
                    });
                    try_delete_file(&entry.temp_path);
                    continue;
                }
            }
            match move_non_overwrite(&entry.temp_path, &entry.final_path) {
                Ok(()) => {
                    entry.published = true;
                    let output_extension = entry.target_extension.clone();
                    let summary = if entry.is_lossless {
                        format!("无损 · {}", entry.short_name)
                    } else {
                        format!("已完成 · {}", entry.short_name)
                    };
                    results[entry.input_pos] = Some(json!({
                        "index": entry.original_index,
                        "success": true,
                        "cancelled": false,
                        "outputPath": entry.final_path,
                        "outputExtension": output_extension,
                        "usedTranscode": false,
                        "summaryText": summary,
                        "errorMessage": "",
                        "published": true
                    }));
                    let _ = report_image(cancel, entry.original_index, 100.0, "已完成", false);
                }
                Err(err) => {
                    results[entry.input_pos] = Some(fail_item(entry.original_index, format!("图片转换失败：{err}")));
                    try_delete_file(&entry.temp_path);
                }
            }
        }
        pending = retry;
    }
    if !pending.is_empty() {
        for &entry_idx in &pending {
            let entry = &mut prepared[entry_idx];
            if results[entry.input_pos].is_none() {
                results[entry.input_pos] = Some(fail_item(entry.original_index, "图片转换失败：图片转换后端返回的结果无效。"));
            }
            try_delete_file(&entry.temp_path);
        }
    }
    // Preserve order independent of staging cleanup.
    drop(staging_guards);
    let out: Vec<Value> = results.into_iter().enumerate().map(|(pos, value)| {
        value.unwrap_or_else(|| {
            let index = request.items.get(pos).map(|i| i.index).unwrap_or(pos as i64);
            fail_item(index, "图片转换失败：未返回结果。")
        })
    }).collect();
    Ok(json!({ "results": out }))
}

// Avoid unused helper warning for full_path_windows in this module.
#[allow(dead_code)]
fn _keep_full_path_used(path: &str) -> Option<String> {
    full_path_windows(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> String {
        let path = std::env::temp_dir().join(format!("mt-format-convert-{name}-{}", new_guid_n()));
        fs::create_dir_all(&path).expect("temp dir");
        path.to_string_lossy().replace('/', "\\")
    }

    #[test]
    fn ffmpeg_argument_planning_is_stable() {
        let stream = StreamInfo {
            probed: true,
            duration_seconds: 1.0,
            video_codec: "h264".into(),
            audio_codec: "aac".into(),
            has_video: true,
            has_audio: true,
            audio_bits_per_sample: 24,
            width: 320,
            height: 240,
        };
        let audio = build_audio_args("in.wav", "out.wav", "wav", &stream, false);
        assert!(audio.windows(2).any(|w| w == ["-c:a", "pcm_s24le"]));
        assert!(!audio.contains(&"-map".to_string()));
        let extract = build_audio_args("in.mp4", "out.flac", "flac", &stream, true);
        assert!(extract.windows(2).any(|w| w == ["-map", "0:a:0"]));
        assert!(extract.windows(2).any(|w| w == ["-c:a", "flac"]));
        let remux = build_video_remux_args("in.mov", "out.mp4", "mp4");
        assert!(remux.windows(2).any(|w| w == ["-c", "copy"]));
        assert!(remux.windows(2).any(|w| w == ["-movflags", "+faststart"]));
        let transcode = build_video_transcode_args("in.mov", "out.webm", "webm", &stream);
        assert!(transcode.windows(2).any(|w| w == ["-c:v", "libvpx-vp9"]));
        assert!(transcode.windows(2).any(|w| w == ["-c:a", "libopus"]));
    }

    #[test]
    fn publish_refuses_to_overwrite_existing_target() {
        let dir = temp_dir("publish");
        let from = format!("{dir}\\staged.flac");
        let to = format!("{dir}\\final.flac");
        fs::write(&from, b"new-data").unwrap();
        fs::write(&to, b"old-data").unwrap();
        assert!(move_non_overwrite(&from, &to).is_err());
        assert_eq!(fs::read(&to).unwrap(), b"old-data");
        assert_eq!(fs::read(&from).unwrap(), b"new-data");
        fs::remove_file(&to).unwrap();
        move_non_overwrite(&from, &to).unwrap();
        assert_eq!(fs::read(&to).unwrap(), b"new-data");
        assert!(!Path::new(&from).exists());
        let _ = fs::remove_dir_all(dir);
    }

    unsafe extern "C" fn cancel_returns_one(_: *mut c_void) -> i32 {
        1
    }

    unsafe extern "C" fn progress_returns_one(_: *mut c_void, _: *const u8, _: usize) -> i32 {
        1
    }

    #[test]
    fn late_cancel_after_atomic_publish_keeps_committed_result() {
        let dir = temp_dir("late-cancel");
        let staged = format!("{dir}\\staged.flac");
        let final_path = format!("{dir}\\committed.flac");
        fs::write(&staged, b"committed-output").unwrap();
        let cancel = Cancellation {
            callback: Some(cancel_returns_one),
            progress: Some(progress_returns_one),
            context: 0,
        };
        let result = ConvertResult::ok(&final_path, ".flac", false, "无损 · FLAC".into());
        let outcome = publish_and_finish(
            result, &cancel, 100.0, "已完成", false, &final_path, &staged, "音频转换失败：",
        );
        assert!(outcome.success && outcome.published);
        assert_eq!(fs::read(&final_path).unwrap(), b"committed-output");
        assert!(!Path::new(&staged).exists());
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn failed_conversion_cleans_staging_and_never_publishes() {
        let dir = temp_dir("failure");
        let final_path = format!("{dir}\\out.flac");
        let payload = json!({
            "sourcePath": format!("{dir}\\missing.wav"),
            "category": "audio",
            "target": {
                "id": "flac", "extension": ".flac", "shortName": "FLAC",
                "isLossless": true, "isAudioExtraction": false
            },
            "finalPath": final_path,
            "ffmpegPath": format!("{dir}\\no-ffmpeg.exe"),
            "streamInfo": {
                "probed": true, "durationSeconds": 0.0, "videoCodec": "", "audioCodec": "pcm_s16le",
                "hasVideo": false, "hasAudio": true, "audioBitsPerSample": 16, "width": 0, "height": 0
            }
        });
        let value = op_convert(payload, &[], &Cancellation::default()).unwrap();
        assert_eq!(value["result"]["success"], false);
        assert_eq!(value["result"]["published"], false);
        assert!(value["result"]["errorMessage"].as_str().unwrap().contains("无法启动"));
        assert!(!Path::new(&final_path).exists());
        let remaining: Vec<_> = fs::read_dir(&dir).unwrap().flatten().collect();
        assert!(remaining.is_empty(), "failure must clean private staging directories");
        let _ = fs::remove_dir_all(dir);
    }
}
