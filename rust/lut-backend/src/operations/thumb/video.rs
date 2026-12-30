//! 本地视频抽帧：关键帧、LUT 单次尝试与视频缩略图，全部经共享 `media::run_tool` 启动 ffmpeg。

use super::probe;
use crate::media::run_tool;
use crate::{Cancellation, ProcessingError};
use std::fs;
use std::path::Path;
use std::time::{Duration, Instant};

pub(crate) const KEYFRAME_WIDTH: u32 = 384;
pub(crate) const KEYFRAME_HEIGHT: u32 = 384;
const KEYFRAME_SCALED_EDGE: u32 = 416;
const PNG_SIGNATURE: &[u8; 8] = b"\x89PNG\r\n\x1a\n";

pub(crate) struct KeyframeOutput {
    pub timestamp_seconds: f64,
    pub bytes: u64,
}

pub(crate) struct FrameAttemptOutput {
    pub tail: String,
    pub exit_code: i32,
    pub elapsed_ms: f64,
}

pub(crate) struct VideoThumbnailOutput {
    pub width: u32,
    pub height: u32,
    pub bytes: u64,
    pub seek_seconds: f64,
}

fn tail_lines(text: &str, count: usize) -> String {
    let normalized = text.replace("\r\n", "\n");
    let lines: Vec<&str> = normalized
        .split('\n')
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .collect();
    let start = lines.len().saturating_sub(count);
    lines[start..].join("\n")
}

fn combined_output_tail(stdout: &[u8], stderr: &[u8], count: usize) -> String {
    let stderr_text = String::from_utf8_lossy(stderr);
    let stdout_text = String::from_utf8_lossy(stdout);
    let combined = format!("{stderr_text}{stdout_text}");
    tail_lines(&combined, count)
}

fn format_seconds(milliseconds: i64) -> String {
    format!("{:.3}", milliseconds as f64 / 1000.0)
}

fn format_seconds_f64(seconds: f64) -> String {
    format!("{:.3}", seconds)
}

fn remaining_timeout(deadline: Option<Instant>, default: Duration) -> Result<Duration, ProcessingError> {
    match deadline {
        Some(end) => end
            .checked_duration_since(Instant::now())
            .filter(|duration| !duration.is_zero())
            .ok_or(ProcessingError::TimedOut),
        None => Ok(default),
    }
}

fn probe_duration_seconds(
    video_path: &str,
    ffprobe_path: &str,
    deadline: Option<Instant>,
    cancel: &Cancellation,
) -> Result<f64, ProcessingError> {
    if let Some(header) = probe::try_probe(video_path) {
        if header.duration_seconds > 0.0 {
            return Ok(header.duration_seconds);
        }
    }
    if ffprobe_path.trim().is_empty() || !Path::new(ffprobe_path).is_file() {
        return Ok(0.0);
    }
    let args = vec![
        "-v".to_owned(),
        "error".to_owned(),
        "-select_streams".to_owned(),
        "v:0".to_owned(),
        "-show_entries".to_owned(),
        "stream=width,height,duration,sample_aspect_ratio,display_aspect_ratio:stream_tags=rotate:stream_side_data=rotation,displaymatrix:format=duration".to_owned(),
        "-of".to_owned(),
        "json".to_owned(),
        video_path.to_owned(),
    ];
    let timeout = remaining_timeout(deadline, Duration::from_secs(15))?;
    let output = match run_tool(ffprobe_path, &args, timeout, cancel) {
        Ok(output) if output.status.success() => output,
        Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
        Err(ProcessingError::TimedOut) if deadline.is_some() => return Err(ProcessingError::TimedOut),
        _ => return Ok(0.0),
    };
    let text = String::from_utf8_lossy(&output.stdout);
    let metadata = probe::parse_ffprobe_json(&text);
    if metadata.duration_seconds > 0.0 {
        Ok(metadata.duration_seconds)
    } else {
        Ok(probe::parse_duration_json(&text).unwrap_or(0.0))
    }
}

fn remove_quietly(path: &str) {
    let _ = fs::remove_file(path);
}

pub(crate) fn extract_keyframe(
    ffmpeg_path: &str,
    ffprobe_path: &str,
    video_path: &str,
    fraction: f64,
    rgb_path: &str,
    decoder_threads: i32,
    timeout: Option<Duration>,
    cancel: &Cancellation,
) -> Result<KeyframeOutput, ProcessingError> {
    if !(0.0..=1.0).contains(&fraction) || !fraction.is_finite() {
        return Err(ProcessingError::Failure("抽帧位置必须位于 0 到 1 之间。".to_owned()));
    }
    cancel.check()?;
    // 调用方提供的单项预算覆盖探测与解码，未指定时沿用原有分阶段时限。
    let deadline = match timeout {
        Some(limit) => Some(Instant::now().checked_add(limit).ok_or_else(|| {
            ProcessingError::Failure("关键帧超时时间超出范围。".to_owned())
        })?),
        None => None,
    };
    let duration = probe_duration_seconds(video_path, ffprobe_path, deadline, cancel)?;
    let target = duration * fraction;
    // 对齐旧实现：best_effort_timestamp + 1 >= target 的首帧（1 个时间基刻度可忽略）。
    let threshold = target.max(0.0);
    let filter = format!(
        "scale={KEYFRAME_SCALED_EDGE}:{KEYFRAME_SCALED_EDGE}:flags=bilinear,crop={KEYFRAME_WIDTH}:{KEYFRAME_HEIGHT}:(iw-{KEYFRAME_WIDTH})/2:(ih-{KEYFRAME_HEIGHT})/2"
    );
    let threads = if decoder_threads > 0 { decoder_threads } else { 1 };
    let args = vec![
        "-hide_banner".to_owned(),
        "-loglevel".to_owned(),
        "error".to_owned(),
        "-nostdin".to_owned(),
        "-y".to_owned(),
        "-noautorotate".to_owned(),
        "-ss".to_owned(),
        format_seconds_f64(threshold),
        "-i".to_owned(),
        video_path.to_owned(),
        "-map".to_owned(),
        "0:v:0".to_owned(),
        "-frames:v".to_owned(),
        "1".to_owned(),
        "-vf".to_owned(),
        filter,
        "-pix_fmt".to_owned(),
        "rgb24".to_owned(),
        "-f".to_owned(),
        "rawvideo".to_owned(),
        "-threads".to_owned(),
        threads.to_string(),
        rgb_path.to_owned(),
    ];
    let remaining = remaining_timeout(deadline, Duration::from_secs(45))?;
    remove_quietly(rgb_path);
    let output = run_tool(ffmpeg_path, &args, remaining, cancel).inspect_err(|_| {
        remove_quietly(rgb_path);
    })?;
    if deadline.is_some_and(|end| Instant::now() >= end) {
        remove_quietly(rgb_path);
        return Err(ProcessingError::TimedOut);
    }
    if !output.status.success() {
        remove_quietly(rgb_path);
        let tail = combined_output_tail(&output.stdout, &output.stderr, 6);
        return Err(ProcessingError::Failure(if tail.is_empty() {
            format!(
                "无法解出视频帧（ffmpeg 退出码 {:?}）。",
                output.status.code()
            )
        } else {
            tail
        }));
    }
    let expected = (KEYFRAME_WIDTH as u64) * (KEYFRAME_HEIGHT as u64) * 3;
    let actual = fs::metadata(rgb_path).map(|meta| meta.len()).unwrap_or(0);
    if actual != expected {
        remove_quietly(rgb_path);
        return Err(ProcessingError::Failure("目标位置未解出视频帧。".to_owned()));
    }
    Ok(KeyframeOutput {
        timestamp_seconds: threshold,
        bytes: actual,
    })
}

pub(crate) fn build_frame_arguments(
    video_path: &str,
    output_path: &str,
    mode: &str,
    seek_milliseconds: i64,
    filter: &str,
) -> Result<Vec<String>, ProcessingError> {
    let seek = seek_milliseconds.max(0);
    let timeline: Vec<String> = match mode {
        "preroll" => {
            let lead = (seek - 2000).max(0);
            vec![
                "-ss".to_owned(),
                format_seconds(lead),
                "-i".to_owned(),
                video_path.to_owned(),
                "-ss".to_owned(),
                format_seconds(seek - lead),
            ]
        }
        "output" => vec![
            "-i".to_owned(),
            video_path.to_owned(),
            "-ss".to_owned(),
            format_seconds(seek),
        ],
        "tail" => vec![
            "-sseof".to_owned(),
            format!("-{}", format_seconds(seek)),
            "-i".to_owned(),
            video_path.to_owned(),
        ],
        "input" => vec![
            "-ss".to_owned(),
            format_seconds(seek),
            "-i".to_owned(),
            video_path.to_owned(),
        ],
        other => {
            return Err(ProcessingError::Failure(format!(
                "未知抽帧定位模式：{other}"
            )));
        }
    };
    let mut args: Vec<String> = [
        "-hide_banner",
        "-loglevel",
        "warning",
        "-nostdin",
        "-y",
        "-an",
        "-sn",
        "-dn",
        "-err_detect",
        "ignore_err",
        "-fflags",
        "+discardcorrupt+genpts",
    ]
    .iter()
    .map(|value| (*value).to_owned())
    .collect();
    args.extend(timeline);
    args.extend(
        [
            "-map",
            "0:v:0",
            "-frames:v",
            "1",
            "-vf",
            filter,
            "-threads",
            "2",
            output_path,
        ]
        .iter()
        .map(|value| (*value).to_owned()),
    );
    Ok(args)
}

pub(crate) fn is_valid_png(path: &str) -> bool {
    let Ok(metadata) = fs::metadata(path) else {
        return false;
    };
    if metadata.len() < 128 {
        return false;
    }
    let Ok(bytes) = fs::read(path) else {
        return false;
    };
    bytes.len() >= 8 && &bytes[..8] == PNG_SIGNATURE
}

pub(crate) fn execute_frame_attempt(
    ffmpeg_path: &str,
    video_path: &str,
    output_path: &str,
    mode: &str,
    seek_milliseconds: i64,
    filter: &str,
    timeout_ms: u64,
    cancel: &Cancellation,
) -> Result<FrameAttemptOutput, ProcessingError> {
    cancel.check()?;
    let args = build_frame_arguments(video_path, output_path, mode, seek_milliseconds, filter)?;
    let started = Instant::now();
    let output = match run_tool(
        ffmpeg_path,
        &args,
        Duration::from_millis(timeout_ms.max(1)),
        cancel,
    ) {
        Ok(output) => output,
        Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
        Err(ProcessingError::TimedOut) => return Err(ProcessingError::TimedOut),
        Err(ProcessingError::Failure(message)) => {
            return Err(ProcessingError::Failure(message));
        }
    };
    let elapsed_ms = started.elapsed().as_secs_f64() * 1000.0;
    let tail = combined_output_tail(&output.stdout, &output.stderr, 6);
    let exit_code = output.status.code().unwrap_or(-1);
    if !output.status.success() {
        return Err(ProcessingError::Failure(if tail.is_empty() {
            format!("ffmpeg 退出码 {exit_code}。")
        } else {
            tail
        }));
    }
    if !is_valid_png(output_path) {
        return Err(ProcessingError::Failure(if tail.is_empty() {
            "无有效输出".to_owned()
        } else {
            tail
        }));
    }
    Ok(FrameAttemptOutput {
        tail,
        exit_code,
        elapsed_ms,
    })
}

fn parse_png_dimensions(bytes: &[u8]) -> Option<(u32, u32)> {
    if bytes.len() < 24 || &bytes[..8] != PNG_SIGNATURE || &bytes[12..16] != b"IHDR" {
        return None;
    }
    let width = u32::from_be_bytes([bytes[16], bytes[17], bytes[18], bytes[19]]);
    let height = u32::from_be_bytes([bytes[20], bytes[21], bytes[22], bytes[23]]);
    if width == 0 || height == 0 {
        return None;
    }
    Some((width, height))
}

pub(crate) fn extract_video_thumbnail(
    ffmpeg_path: &str,
    ffprobe_path: &str,
    video_path: &str,
    output_path: &str,
    max_edge: u32,
    seek_fraction: f64,
    timeout_ms: u64,
    cancel: &Cancellation,
) -> Result<VideoThumbnailOutput, ProcessingError> {
    if max_edge == 0 {
        return Err(ProcessingError::Failure("缩略图长边限制必须大于 0。".to_owned()));
    }
    if !seek_fraction.is_finite() || !(0.0..=1.0).contains(&seek_fraction) {
        return Err(ProcessingError::Failure("缩略图取帧位置必须位于 0 到 1 之间。".to_owned()));
    }
    cancel.check()?;
    let duration = probe_duration_seconds(video_path, ffprobe_path, None, cancel)?;
    let first_seek = duration * seek_fraction;
    let filter = format!(
        "scale='min({max_edge},iw)':'min({max_edge},ih)':force_original_aspect_ratio=decrease:flags=lanczos"
    );
    let mut attempts = vec![first_seek];
    if first_seek > 0.0 {
        attempts.push(0.0);
    }
    let mut last_error = String::new();
    for seek in attempts {
        cancel.check()?;
        let args = vec![
            "-hide_banner".to_owned(),
            "-loglevel".to_owned(),
            "error".to_owned(),
            "-nostdin".to_owned(),
            "-y".to_owned(),
            "-ss".to_owned(),
            format_seconds_f64(seek),
            "-i".to_owned(),
            video_path.to_owned(),
            "-map".to_owned(),
            "0:v:0".to_owned(),
            "-frames:v".to_owned(),
            "1".to_owned(),
            "-vf".to_owned(),
            filter.clone(),
            "-f".to_owned(),
            "image2pipe".to_owned(),
            "-vcodec".to_owned(),
            "png".to_owned(),
            "pipe:1".to_owned(),
        ];
        let output = match run_tool(
            ffmpeg_path,
            &args,
            Duration::from_millis(timeout_ms.max(1)),
            cancel,
        ) {
            Ok(output) => output,
            Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
            Err(ProcessingError::TimedOut) => return Err(ProcessingError::TimedOut),
            Err(ProcessingError::Failure(message)) => {
                return Err(ProcessingError::Failure(message));
            }
        };
        let tail = combined_output_tail(&output.stdout, &output.stderr, 6);
        if output.status.success() {
            if let Some((width, height)) = parse_png_dimensions(&output.stdout) {
                if output.stdout.len() >= 128 {
                    fs::write(output_path, &output.stdout).map_err(|error| {
                        ProcessingError::Failure(format!(
                            "写入视频缩略图暂存文件失败 {output_path}：{error}"
                        ))
                    })?;
                    return Ok(VideoThumbnailOutput {
                        width,
                        height,
                        bytes: output.stdout.len() as u64,
                        seek_seconds: seek,
                    });
                }
            }
            last_error = if tail.is_empty() {
                "视频抽帧未输出有效 PNG。".to_owned()
            } else {
                tail
            };
        } else {
            last_error = if tail.is_empty() {
                format!("ffmpeg 退出码 {:?}。", output.status.code())
            } else {
                tail
            };
        }
        // 只把 stderr 的尾部提示留在错误信息中，stdout 是二进制 PNG，不可当文本。
        if !output.stderr.is_empty() {
            let stderr_tail = tail_lines(&String::from_utf8_lossy(&output.stderr), 6);
            if !stderr_tail.is_empty() {
                last_error = stderr_tail;
            }
        }
    }
    Err(ProcessingError::Failure(if last_error.is_empty() {
        "视频缩略图抽取失败。".to_owned()
    } else {
        last_error
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frame_arguments_match_csharp_builder() {
        let preroll = build_frame_arguments("D:/v.mp4", "D:/o.png", "preroll", 2500, "scale=1:1").unwrap();
        assert_eq!(
            preroll.join(" "),
            "-hide_banner -loglevel warning -nostdin -y -an -sn -dn -err_detect ignore_err -fflags +discardcorrupt+genpts -ss 0.500 -i D:/v.mp4 -ss 2.000 -map 0:v:0 -frames:v 1 -vf scale=1:1 -threads 2 D:/o.png"
        );
        let tail = build_frame_arguments("D:/v.mp4", "D:/o.png", "tail", 1500, "f").unwrap();
        assert!(tail.join(" ").contains("-sseof -1.500 -i D:/v.mp4"));
        let output = build_frame_arguments("D:/v.mp4", "D:/o.png", "output", 1200, "f").unwrap();
        assert!(output.join(" ").contains("-i D:/v.mp4 -ss 1.200 -map"));
    }

    #[test]
    fn tail_keeps_last_six_non_empty_lines() {
        let text = "a\r\nb\n\nc\nd\ne\nf\ng\n";
        assert_eq!(tail_lines(text, 6), "b\nc\nd\ne\nf\ng");
    }

    #[test]
    fn png_dimensions_read_from_ihdr() {
        let mut bytes = Vec::new();
        bytes.extend_from_slice(PNG_SIGNATURE);
        bytes.extend_from_slice(&[0, 0, 0, 13]);
        bytes.extend_from_slice(b"IHDR");
        bytes.extend_from_slice(&360u32.to_be_bytes());
        bytes.extend_from_slice(&240u32.to_be_bytes());
        assert_eq!(parse_png_dimensions(&bytes), Some((360, 240)));
    }
}
