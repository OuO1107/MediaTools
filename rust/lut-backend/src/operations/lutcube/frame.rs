use super::*;
use crate::media::run_tool;
use serde_json::{Value, json};
use std::fs;
use std::path::Path;
use std::time::Duration;

const TAIL_MARGIN_MILLISECONDS: i64 = 500;
const PNG_SIGNATURE: [u8; 8] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

pub(crate) fn clamp_to_safe(position: i64, duration: i64) -> i64 {
    if duration <= 0 {
        position.max(0)
    } else {
        position.min((duration - TAIL_MARGIN_MILLISECONDS).max(0)).max(0)
    }
}

fn format_milliseconds(milliseconds: i64) -> String {
    let neg = milliseconds < 0;
    let abs = milliseconds.abs();
    let hh = (abs / 3_600_000) % 24;
    let mm = (abs / 60_000) % 60;
    let ss = (abs / 1000) % 60;
    let ms = abs % 1000;
    if neg {
        format!("-{hh:02}:{mm:02}:{ss:02}.{ms:03}")
    } else {
        format!("{hh:02}:{mm:02}:{ss:02}.{ms:03}")
    }
}

fn describe(mode: &str, seek_milliseconds: i64) -> String {
    match mode {
        "preroll" => format!("输入定位前滚 {}", format_milliseconds(seek_milliseconds)),
        "input" => format!("输入定位 {}", format_milliseconds(seek_milliseconds)),
        "output" => format!("输出精确定位 {}", format_milliseconds(seek_milliseconds)),
        _ => "片尾 -sseof 兜底".to_string(),
    }
}

struct Attempt {
    mode: String,
    seek: i64,
}

impl Attempt {
    fn description(&self) -> String {
        describe(&self.mode, self.seek)
    }
}

struct Plan {
    requested: i64,
    safe: i64,
    duration: i64,
    attempts: Vec<Attempt>,
}

fn build_plan(position: i64, duration: i64) -> Plan {
    let safe = clamp_to_safe(position, duration);
    let mut attempts: Vec<Attempt> = Vec::new();
    let mut add = |mode: &str, ms: i64| {
        let clamped = clamp_to_safe(ms, duration);
        if attempts.iter().any(|a| a.mode == mode && a.seek == clamped) {
            return;
        }
        attempts.push(Attempt { mode: mode.to_string(), seek: clamped });
    };
    add("preroll", safe);
    add("input", safe);
    add("output", safe);
    add("input", safe - 500);
    add("input", safe - 1000);
    attempts.push(Attempt { mode: "tail".to_string(), seek: 1500 });
    Plan { requested: position, safe, duration: duration.max(0), attempts }
}

fn quote(value: &str) -> String {
    format!("\"{}\"", value.replace('"', "\\\""))
}

fn seconds(milliseconds: i64) -> String {
    format!("{:.3}", milliseconds as f64 / 1000.0)
}

pub(crate) fn build_arguments(
    mode: &str,
    seek_milliseconds: i64,
    video_path: &str,
    output_path: &str,
    max_width: i64,
    filter: Option<&str>,
) -> String {
    let lead = (seek_milliseconds - 2000).max(0);
    let timeline = match mode {
        "preroll" => format!(
            "-ss {} -i {} -ss {}",
            seconds(lead),
            quote(video_path),
            seconds(seek_milliseconds - lead)
        ),
        "output" => format!("-i {} -ss {}", quote(video_path), seconds(seek_milliseconds)),
        "tail" => format!("-sseof -{} -i {}", seconds(seek_milliseconds), quote(video_path)),
        _ => format!("-ss {} -i {}", seconds(seek_milliseconds), quote(video_path)),
    };
    let resolved_filter = match filter {
        Some(f) => f.to_string(),
        None => super::quick::build_contain_filter(max_width, max_width),
    };
    format!(
        "-hide_banner -loglevel warning -nostdin -y -an -sn -dn -err_detect ignore_err -fflags +discardcorrupt+genpts {timeline} -map 0:v:0 -frames:v 1 -vf {} -threads 2 {}",
        quote(&resolved_filter),
        quote(output_path)
    )
}

fn build_argv(mode: &str, seek_milliseconds: i64, video_path: &str, output_path: &str, filter: &str) -> Vec<String> {
    let lead = (seek_milliseconds - 2000).max(0);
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
    .map(|s| s.to_string())
    .collect();
    match mode {
        "preroll" => {
            args.extend([
                "-ss".to_string(),
                seconds(lead),
                "-i".to_string(),
                video_path.to_string(),
                "-ss".to_string(),
                seconds(seek_milliseconds - lead),
            ]);
        }
        "output" => {
            args.extend([
                "-i".to_string(),
                video_path.to_string(),
                "-ss".to_string(),
                seconds(seek_milliseconds),
            ]);
        }
        "tail" => {
            args.extend([
                "-sseof".to_string(),
                format!("-{}", seconds(seek_milliseconds)),
                "-i".to_string(),
                video_path.to_string(),
            ]);
        }
        _ => {
            args.extend([
                "-ss".to_string(),
                seconds(seek_milliseconds),
                "-i".to_string(),
                video_path.to_string(),
            ]);
        }
    }
    args.extend([
        "-map".to_string(),
        "0:v:0".to_string(),
        "-frames:v".to_string(),
        "1".to_string(),
        "-vf".to_string(),
        filter.to_string(),
        "-threads".to_string(),
        "2".to_string(),
        output_path.to_string(),
    ]);
    args
}

fn is_valid_png(path: &str) -> bool {
    let Ok(meta) = fs::metadata(path) else {
        return false;
    };
    if !meta.is_file() || meta.len() < 128 {
        return false;
    }
    let Ok(bytes) = fs::read(path) else {
        return false;
    };
    bytes.len() >= 8 && bytes[..8] == PNG_SIGNATURE
}

fn tail_lines(text: &str, count: usize) -> String {
    let normalized = text.replace("\r\n", "\n");
    let lines: Vec<&str> = normalized.split('\n').map(str::trim).filter(|l| !l.is_empty()).collect();
    let start = lines.len().saturating_sub(count);
    lines[start..].join("\n")
}

fn combined_output_tail(stdout: &[u8], stderr: &[u8], count: usize) -> String {
    let combined = format!("{}{}", String::from_utf8_lossy(stderr), String::from_utf8_lossy(stdout));
    tail_lines(&combined, count)
}

fn delete_quietly(path: &str) {
    let _ = fs::remove_file(path);
}

pub(crate) fn op_clamp(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let position = req_i64(p, "position")?;
        let duration = req_i64(p, "duration")?;
        Ok(json!({"value": clamp_to_safe(position, duration)}))
    })())
}

pub(crate) fn op_describe(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let mode = req_str(p, "mode")?;
        let seek = req_i64(p, "seekMilliseconds")?;
        Ok(json!({"description": describe(mode, seek)}))
    })())
}

pub(crate) fn op_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let position = req_i64(p, "position")?;
        let duration = req_i64(p, "duration")?;
        let plan = build_plan(position, duration);
        let attempts: Vec<Value> = plan
            .attempts
            .iter()
            .map(|a| {
                json!({
                    "mode": a.mode,
                    "seekMilliseconds": a.seek,
                    "description": a.description(),
                })
            })
            .collect();
        Ok(json!({
            "requestedMilliseconds": plan.requested,
            "safeMilliseconds": plan.safe,
            "durationMilliseconds": plan.duration,
            "attempts": attempts,
        }))
    })())
}

pub(crate) fn op_arguments(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let mode = req_str(p, "mode")?;
        let seek = req_i64(p, "seekMilliseconds")?;
        let video = req_str(p, "videoPath")?;
        let output = req_str(p, "outputPath")?;
        let max_width = req_i64(p, "maxWidth")?;
        let filter = opt_str(p, "filter");
        Ok(json!({"arguments": build_arguments(mode, seek, video, output, max_width, filter)}))
    })())
}

pub(crate) fn op_is_valid_png(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let path = opt_str(p, "path").unwrap_or("");
        Ok(json!({"valid": is_valid_png(path)}))
    })())
}

struct ExtractResult {
    success: bool,
    error: String,
    logs: Vec<String>,
    attempts: Vec<Value>,
}

fn try_extract_staged(
    ffmpeg_path: &str,
    video_path: &str,
    position: i64,
    duration: i64,
    output_path: &str,
    max_width: i64,
    filter: Option<&str>,
    timeout_ms: i64,
    timeout_seconds: f64,
    cancel: &Cancellation,
    logs: &mut Vec<String>,
    attempts_out: &mut Vec<Value>,
) -> Result<(bool, String), ProcessingError> {
    let plan = build_plan(position, duration);
    logs.push(format!(
        "抽帧容错策略：路径={video_path} 目标={position}ms 安全值={}ms 时长={duration}ms；片尾安全余量={TAIL_MARGIN_MILLISECONDS}ms，前滚定位，忽略损坏包解码，失败后逐级回退。",
        plan.safe
    ));
    let mut failures: Vec<String> = Vec::new();
    let mut tail = String::new();
    let mut attempt_index = 0usize;
    let resolved_filter = match filter {
        Some(f) => f.to_string(),
        None => super::quick::build_contain_filter(max_width, max_width),
    };
    let timeout = Duration::from_millis(timeout_ms.max(1) as u64);
    for attempt in &plan.attempts {
        if cancel.check().is_err() {
            return Ok((false, String::new()));
        }
        attempt_index += 1;
        let desc = attempt.description();
        logs.push(format!("抽帧尝试 {attempt_index}/{}：{desc}", plan.attempts.len()));
        attempts_out.push(json!({
            "mode": attempt.mode,
            "seekMilliseconds": attempt.seek,
            "description": desc,
        }));
        delete_quietly(output_path);
        let mut run_ok = false;
        let args = build_argv(&attempt.mode, attempt.seek, video_path, output_path, &resolved_filter);
        let tail_text: String = match run_tool(ffmpeg_path, &args, timeout, cancel) {
            Ok(output) => {
                let t = combined_output_tail(&output.stdout, &output.stderr, 6);
                if is_valid_png(output_path) {
                    logs.push(format!("ffmpeg: {}", t.replace(['\r', '\n'], " ")));
                    run_ok = true;
                    t
                } else {
                    // 与 media.frame.batch 的失败语义一致：有提示用提示，否则“无有效输出”在调用侧被清空。
                    if t.is_empty() { String::new() } else { t }
                }
            }
            Err(ProcessingError::Cancelled) => "已取消。".to_string(),
            Err(ProcessingError::TimedOut) => format!("超过 {timeout_seconds:.0} 秒未完成，已终止。"),
            Err(ProcessingError::Failure(msg)) => {
                if msg == "无有效输出" { String::new() } else { msg }
            }
        };
        tail = tail_text.clone();
        if run_ok {
            logs.push(format!("抽帧成功：{desc}（目标 {position}ms，安全值 {}ms）", plan.safe));
            if attempt_index > 1 {
                logs.push(format!("抽帧回退成功：第{attempt_index}级，{desc}"));
            }
            return Ok((true, String::new()));
        }
        failures.push(format!("{desc} → {}", if tail_text.is_empty() { "无有效输出" } else { &tail_text }));
        logs.push(format!("抽帧重试：{desc} 未取到有效帧。{tail_text}"));
        if cancel.check().is_err() {
            return Ok((false, String::new()));
        }
    }
    let mut error = format!(
        "视频当前帧提取失败：已按 {} 种安全定位全部重试，仍未取到有效画面。\r\n建议：把进度条往前拖一点（离片尾留 0.5 秒以上），或确认该视频尾部没有写坏。",
        plan.attempts.len()
    );
    if !tail.is_empty() {
        error.push_str("\r\nFFmpeg 最后提示：");
        error.push_str(&tail);
    }
    error.push_str("\r\n尝试记录：\r\n");
    error.push_str(&failures.join("\r\n"));
    Ok((false, error))
}

fn parent_dir(path: &str) -> String {
    let idx = path.rfind(['/', '\\']);
    match idx {
        Some(0) => path[..1].to_string(),
        Some(i) => {
            // 保留盘符根 C:\
            if i == 2 && path.as_bytes()[1] == b':' {
                path[..3].to_string()
            } else {
                path[..i].to_string()
            }
        }
        None => String::new(),
    }
}

fn combine_path(dir: &str, name: &str) -> String {
    if dir.is_empty() {
        name.to_string()
    } else if dir.ends_with('/') || dir.ends_with('\\') {
        format!("{dir}{name}")
    } else {
        format!("{dir}\\{name}")
    }
}

fn extract_frames(
    ffmpeg_path: &str,
    video_path: &str,
    output_path: &str,
    position: i64,
    duration: i64,
    max_width: i64,
    filter: Option<&str>,
    timeout_ms: Option<f64>,
    cancel: &Cancellation,
) -> Result<ExtractResult, ProcessingError> {
    if ffmpeg_path.trim().is_empty() || !Path::new(ffmpeg_path).is_file() {
        return Ok(ExtractResult {
            success: false,
            error: "未找到 FFmpeg，请在「工具设置」里填写 ffmpeg.exe 路径（应用不会自动安装）。".to_string(),
            logs: Vec::new(),
            attempts: Vec::new(),
        });
    }
    if video_path.trim().is_empty() || !Path::new(video_path).is_file() {
        return Ok(ExtractResult {
            success: false,
            error: format!("参考视频不存在或已被移动：{video_path}"),
            logs: Vec::new(),
            attempts: Vec::new(),
        });
    }
    let final_path = full_path(output_path);
    let video_full = full_path(video_path);
    if eq_ignore_case(&final_path, &video_full) {
        return Ok(ExtractResult {
            success: false,
            error: "抽帧输出不能覆盖参考视频。".to_string(),
            logs: Vec::new(),
            attempts: Vec::new(),
        });
    }
    let stage = combine_path(&parent_dir(&final_path), &format!(".frame-{}", new_guid_n()));
    if let Err(e) = fs::create_dir_all(&stage) {
        return Err(ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e)));
    }
    let staged = combine_path(&stage, "frame.png");
    let default_timeout_seconds = if duration > 0 && duration < 60_000 { 30.0 } else { 45.0 };
    let timeout_seconds = match timeout_ms {
        Some(v) if v.is_finite() => v / 1000.0,
        _ => default_timeout_seconds,
    };
    let timeout_ms_clamped = match timeout_ms {
        Some(v) if v.is_finite() => (v.clamp(100.0, i32::MAX as f64)) as i64,
        _ => (default_timeout_seconds * 1000.0) as i64,
    };
    let mut logs = Vec::new();
    let mut attempts = Vec::new();
    let staged_result = try_extract_staged(
        ffmpeg_path,
        video_path,
        position,
        duration,
        &staged,
        max_width,
        filter,
        timeout_ms_clamped,
        timeout_seconds,
        cancel,
        &mut logs,
        &mut attempts,
    );
    let outcome = match staged_result {
        Ok((ok, err)) => {
            if !ok || cancel.check().is_err() {
                Ok(ExtractResult { success: false, error: err, logs, attempts })
            } else {
                match fs::rename(&staged, &final_path) {
                    Ok(()) => Ok(ExtractResult { success: true, error: String::new(), logs, attempts }),
                    Err(e) => {
                        let _ = fs::remove_dir_all(&stage);
                        return Err(ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e)));
                    }
                }
            }
        }
        Err(e) => Err(e),
    };
    let _ = fs::remove_dir_all(&stage);
    outcome
}

pub(crate) fn op_extract(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = match payload_obj(payload) {
        Ok(p) => p,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let ffmpeg = match req_str(p, "ffmpegPath") {
        Ok(v) => v,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let video = match req_str(p, "videoPath") {
        Ok(v) => v,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let output = match req_str(p, "outputPath") {
        Ok(v) => v,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let position = match req_i64(p, "position") {
        Ok(v) => v,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let duration = match req_i64(p, "duration") {
        Ok(v) => v,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let max_width = match req_i64(p, "maxWidth") {
        Ok(v) => v,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let filter = opt_str(p, "filter");
    let timeout_ms = opt_f64(p, "perAttemptTimeoutMs");
    let result = extract_frames(ffmpeg, video, output, position, duration, max_width, filter, timeout_ms, cancel)?;
    Ok(json!({
        "success": result.success,
        "error": result.error,
        "logs": result.logs,
        "attempts": result.attempts,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plan_matches_expected_ladder() {
        let plan = build_plan(1000, 4000);
        assert_eq!(plan.safe, 1000);
        assert_eq!(plan.attempts.len(), 6);
        assert_eq!(plan.attempts[0].mode, "preroll");
        assert_eq!(plan.attempts[5].mode, "tail");
        let tail_plan = build_plan(3500, 4000);
        assert_eq!(tail_plan.safe, 3500);
        assert_eq!(tail_plan.attempts.iter().filter(|a| a.mode == "input").count(), 3);
    }

    #[test]
    fn arguments_include_error_tolerance_and_quotes() {
        let args = build_arguments("preroll", 5000, r#"C:\a b"q".mp4"#, r"C:\out\帧.png", 900, None);
        assert!(args.contains("-err_detect ignore_err"));
        assert!(args.contains("+discardcorrupt+genpts"));
        assert!(args.contains(r#"-ss 3.000 -i "C:\a b\"q\".mp4" -ss 2.000"#));
    }

    #[test]
    fn png_signature_validation() {
        let dir = std::env::temp_dir().join(format!("lutcube-png-{}", new_guid_n()));
        fs::create_dir_all(&dir).unwrap();
        let good = dir.join("good.png");
        let mut bytes = vec![0u8; 200];
        bytes[..8].copy_from_slice(&PNG_SIGNATURE);
        fs::write(&good, bytes).unwrap();
        assert!(is_valid_png(good.to_str().unwrap()));
        let _ = fs::remove_dir_all(&dir);
    }
}
