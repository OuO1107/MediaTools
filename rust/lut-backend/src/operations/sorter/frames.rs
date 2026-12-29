//! 关键帧抽取 + 384x384 RGB -> NCHW f32 预处理。
//! 复用 crate::media::run_tool 启动 ffmpeg（隐藏窗口、并发排空管道、超时/取消回收进程），
//! 支持 D3D11VA 硬解合批与软件快路/安全路回退；输出暂存文件由调用方生命周期清理。

use crate::media::run_tool;
use crate::{Cancellation, ProcessingError};
use serde::Deserialize;
use serde_json::{json, Value};
use std::collections::VecDeque;
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::Mutex;
use std::time::Duration;

pub(crate) const FRAME_WIDTH: usize = 384;
pub(crate) const FRAME_HEIGHT: usize = 384;
const PIXELS: usize = FRAME_WIDTH * FRAME_HEIGHT;
const FRAME_BYTES: usize = PIXELS * 3;
const NORMALIZED_BYTES: usize = PIXELS * 3 * 4;
const HARDWARE_BATCH_FRAMES: usize = 4;
const HARDWARE_FAILURE_LIMIT: usize = 2;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct FramesRequest {
    #[serde(default)]
    pub ffmpeg_path: String,
    #[serde(default)]
    pub hardware_device: i32,
    #[serde(default = "default_decode_workers")]
    pub decode_workers: usize,
    pub items: Vec<FramesItemRequest>,
}

fn default_decode_workers() -> usize {
    8
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct FramesItemRequest {
    pub index: usize,
    pub path: String,
    pub duration_seconds: f64,
    pub fractions: Vec<f64>,
    pub output_paths: Vec<String>,
    #[serde(default)]
    pub use_hardware: bool,
    #[serde(default)]
    pub decoder_threads: usize,
}

#[derive(Debug)]
enum ToolOutcome {
    Done { stdout: Vec<u8>, stderr: String, success: bool },
    TimedOut,
    Cancelled,
    TimedOutGlobal,
    Failed(String),
}

fn check_cancel(cancel: &Cancellation) -> Result<(), ProcessingError> {
    cancel.check()
}

fn run_ffmpeg(
    ffmpeg: &str,
    args: &[String],
    timeout_seconds: u64,
    cancel: &Cancellation,
) -> ToolOutcome {
    match check_cancel(cancel) {
        Ok(()) => {}
        Err(ProcessingError::TimedOut) => return ToolOutcome::TimedOutGlobal,
        Err(ProcessingError::Failure(message)) => return ToolOutcome::Failed(message),
        Err(ProcessingError::Cancelled) => return ToolOutcome::Cancelled,
    }
    match run_tool(ffmpeg, args, Duration::from_secs(timeout_seconds), cancel) {
        Ok(output) => ToolOutcome::Done {
            stdout: output.stdout,
            stderr: String::from_utf8_lossy(&output.stderr).trim().to_owned(),
            success: output.status.success(),
        },
        Err(ProcessingError::Cancelled) => ToolOutcome::Cancelled,
        Err(ProcessingError::TimedOut) => ToolOutcome::TimedOut,
        Err(ProcessingError::Failure(message)) => ToolOutcome::Failed(message),
    }
}

fn format_seconds(seconds: f64) -> String {
    if !seconds.is_finite() || seconds <= 0.0 {
        return "0".to_owned();
    }
    let mut text = format!("{:.6}", seconds);
    while text.ends_with('0') {
        text.pop();
    }
    if text.ends_with('.') {
        text.pop();
    }
    if text.is_empty() || text == "-0" {
        "0".to_owned()
    } else {
        text
    }
}

fn append_fast_input_args(args: &mut Vec<String>, decoder_threads: usize) {
    let threads = decoder_threads.max(1);
    args.extend([
        "-probesize".to_owned(), "32768".to_owned(),
        "-analyzeduration".to_owned(), "0".to_owned(),
        "-noaccurate_seek".to_owned(),
        "-threads".to_owned(), threads.to_string(),
        "-thread_type".to_owned(), "slice".to_owned(),
        "-flags2".to_owned(), "fast".to_owned(),
        "-skip_loop_filter".to_owned(), "all".to_owned(),
        "-skip_frame".to_owned(), "nokey".to_owned(),
    ]);
}

fn single_args(path: &str, seconds: f64, fast: bool, decoder_threads: usize) -> Vec<String> {
    let mut args = vec![
        "-hide_banner".to_owned(), "-v".to_owned(), "error".to_owned(), "-nostdin".to_owned(),
    ];
    if fast {
        append_fast_input_args(&mut args, decoder_threads);
    }
    args.extend([
        "-ss".to_owned(), format_seconds(seconds), "-noautorotate".to_owned(),
        "-i".to_owned(), path.to_owned(),
        "-map".to_owned(), "0:v:0".to_owned(),
        "-an".to_owned(), "-sn".to_owned(), "-dn".to_owned(),
    ]);
    if fast {
        args.extend(["-fps_mode".to_owned(), "passthrough".to_owned()]);
    }
    let scale = if fast {
        "scale=416:416:flags=fast_bilinear,crop=384:384"
    } else {
        "scale=416:416:flags=bilinear,crop=384:384"
    };
    args.extend([
        "-frames:v".to_owned(), "1".to_owned(),
        "-vf".to_owned(), scale.to_owned(),
        "-threads".to_owned(), if fast { "1".to_owned() } else { "2".to_owned() },
        "-pix_fmt".to_owned(), "rgb24".to_owned(),
        "-f".to_owned(), "rawvideo".to_owned(),
        "pipe:1".to_owned(),
    ]);
    args
}

fn pair_args(path: &str, first: f64, second: f64, decoder_threads: usize) -> Vec<String> {
    let mut args = vec![
        "-hide_banner".to_owned(), "-v".to_owned(), "error".to_owned(), "-nostdin".to_owned(),
    ];
    for seconds in [first, second] {
        append_fast_input_args(&mut args, decoder_threads);
        args.extend([
            "-ss".to_owned(), format_seconds(seconds), "-noautorotate".to_owned(),
            "-i".to_owned(), path.to_owned(),
        ]);
    }
    args.extend([
        "-filter_complex".to_owned(),
        "[0:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,scale=416:416:flags=fast_bilinear,crop=384:384[a];\
         [1:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,scale=416:416:flags=fast_bilinear,crop=384:384[b];\
         [a][b]concat=n=2:v=1:a=0".to_owned(),
        "-an".to_owned(), "-sn".to_owned(), "-dn".to_owned(),
        "-fps_mode".to_owned(), "passthrough".to_owned(),
        "-frames:v".to_owned(), "2".to_owned(),
        "-pix_fmt".to_owned(), "rgb24".to_owned(),
        "-f".to_owned(), "rawvideo".to_owned(),
        "pipe:1".to_owned(),
    ]);
    args
}

fn hardware_args(device: i32, frames: &[(String, f64)]) -> Vec<String> {
    let mut args = vec![
        "-hide_banner".to_owned(), "-v".to_owned(), "error".to_owned(), "-nostdin".to_owned(),
        "-init_hw_device".to_owned(), format!("d3d11va=hw:{device}"),
    ];
    for (path, seconds) in frames {
        args.extend([
            "-probesize".to_owned(), "32768".to_owned(),
            "-analyzeduration".to_owned(), "0".to_owned(),
            "-noaccurate_seek".to_owned(),
            "-hwaccel".to_owned(), "d3d11va".to_owned(),
            "-hwaccel_device".to_owned(), "hw".to_owned(),
            "-skip_frame".to_owned(), "nokey".to_owned(),
            "-threads".to_owned(), "1".to_owned(),
            "-extra_hw_frames".to_owned(), "0".to_owned(),
            "-ss".to_owned(), format_seconds(*seconds),
            "-noautorotate".to_owned(),
            "-i".to_owned(), path.clone(),
        ]);
    }
    let count = frames.len();
    let scale = "scale=416:416:flags=fast_bilinear,crop=384:384";
    if count == 1 {
        args.extend(["-map".to_owned(), "0:v:0".to_owned(), "-vf".to_owned(), scale.to_owned()]);
    } else {
        let mut graph = String::new();
        for index in 0..count {
            graph.push_str(&format!(
                "[{index}:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,{scale},format=rgb24[v{index}];"
            ));
        }
        for index in 0..count {
            graph.push_str(&format!("[v{index}]"));
        }
        graph.push_str(&format!("concat=n={count}:v=1:a=0"));
        args.extend(["-filter_complex".to_owned(), graph]);
    }
    args.extend([
        "-an".to_owned(), "-sn".to_owned(), "-dn".to_owned(),
        "-fps_mode".to_owned(), "passthrough".to_owned(),
        "-frames:v".to_owned(), count.to_string(),
        "-threads".to_owned(), "1".to_owned(),
        "-pix_fmt".to_owned(), "rgb24".to_owned(),
        "-f".to_owned(), "rawvideo".to_owned(),
        "pipe:1".to_owned(),
    ]);
    args
}

fn normalize_into(rgb: &[u8], output: &mut [u8]) {
    debug_assert!(rgb.len() >= FRAME_BYTES);
    debug_assert!(output.len() >= NORMALIZED_BYTES);
    const MEANS: [f32; 3] = [0.485, 0.456, 0.406];
    const DEVIATIONS: [f32; 3] = [0.229, 0.224, 0.225];
    let mut table = [0f32; 3 * 256];
    let mut channel = 0usize;
    while channel < 3 {
        let mut value = 0usize;
        while value < 256 {
            table[channel * 256 + value] =
                ((value as u8 as f32) / 255.0f32 - MEANS[channel]) / DEVIATIONS[channel];
            value += 1;
        }
        channel += 1;
    }
    for pixel in 0..PIXELS {
        let source = pixel * 3;
        for c in 0..3 {
            let normalized = table[c * 256 + rgb[source + c] as usize];
            let bytes = normalized.to_le_bytes();
            let target = c * PIXELS * 4 + pixel * 4;
            output[target] = bytes[0];
            output[target + 1] = bytes[1];
            output[target + 2] = bytes[2];
            output[target + 3] = bytes[3];
        }
    }
}

fn write_frames(output_paths: &[String], rgb_frames: &[&[u8]]) -> Result<(), String> {
    for (path, rgb) in output_paths.iter().zip(rgb_frames.iter()) {
        let mut normalized = vec![0u8; NORMALIZED_BYTES];
        normalize_into(rgb, &mut normalized);
        if let Some(parent) = Path::new(path).parent() {
            if !parent.as_os_str().is_empty() {
                std::fs::create_dir_all(parent)
                    .map_err(|error| format!("暂存帧目录创建失败：{error}"))?;
            }
        }
        std::fs::write(path, &normalized)
            .map_err(|error| format!("暂存归一化帧写入失败：{error}"))?;
    }
    Ok(())
}

fn cleanup_outputs(item: &FramesItemRequest) {
    for path in &item.output_paths {
        let _ = std::fs::remove_file(path);
    }
}

fn single_extract(
    ffmpeg: &str,
    path: &str,
    seconds: f64,
    decoder_threads: usize,
    cancel: &Cancellation,
) -> Result<Vec<u8>, ProcessingError> {
    let mut last_error = "未解出完整帧".to_owned();
    for fast in [true, false] {
        let args = single_args(path, seconds, fast, decoder_threads);
        match run_ffmpeg(ffmpeg, &args, 15, cancel) {
            ToolOutcome::Done { stdout, stderr, success } => {
                if success {
                    if stdout.len() >= FRAME_BYTES {
                        let mut rgb = vec![0u8; FRAME_BYTES];
                        rgb.copy_from_slice(&stdout[..FRAME_BYTES]);
                        return Ok(rgb);
                    }
                    last_error = if stderr.is_empty() { "未解出完整帧".to_owned() } else { stderr };
                } else {
                    last_error = stderr;
                }
            }
            ToolOutcome::TimedOut => {
                last_error = "FFmpeg 抽帧超过 15 秒。".to_owned();
            }
            ToolOutcome::Cancelled => return Err(ProcessingError::Cancelled),
            ToolOutcome::TimedOutGlobal => return Err(ProcessingError::TimedOut),
            ToolOutcome::Failed(message) => return Err(ProcessingError::Failure(message)),
        }
    }
    // 快路与安全路均失败：沿用旧实现错误前缀。
    Err(ProcessingError::Failure(format!("FFmpeg 抽帧失败：{last_error}")))
}

fn pair_extract(
    ffmpeg: &str,
    path: &str,
    first: f64,
    second: f64,
    decoder_threads: usize,
    cancel: &Cancellation,
) -> Result<Option<(Vec<u8>, Vec<u8>)>, ProcessingError> {
    let args = pair_args(path, first, second, decoder_threads);
    match run_ffmpeg(ffmpeg, &args, 20, cancel) {
        ToolOutcome::Done { stdout, success, .. } => {
            if success && stdout.len() >= FRAME_BYTES * 2 {
                let mut a = vec![0u8; FRAME_BYTES];
                let mut b = vec![0u8; FRAME_BYTES];
                a.copy_from_slice(&stdout[..FRAME_BYTES]);
                b.copy_from_slice(&stdout[FRAME_BYTES..FRAME_BYTES * 2]);
                Ok(Some((a, b)))
            } else {
                Ok(None)
            }
        }
        ToolOutcome::TimedOut => Ok(None),
        ToolOutcome::Cancelled => Err(ProcessingError::Cancelled),
        ToolOutcome::TimedOutGlobal => Err(ProcessingError::TimedOut),
        ToolOutcome::Failed(message) => Err(ProcessingError::Failure(message)),
    }
}

fn extract_item(
    request: &FramesRequest,
    item: &FramesItemRequest,
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let requested = item.fractions.len();
    let frames: Vec<Vec<u8>> = if requested == 1 {
        let seconds = item.duration_seconds * item.fractions[0];
        vec![single_extract(
            &request.ffmpeg_path,
            &item.path,
            seconds,
            item.decoder_threads.max(1),
            cancel,
        )?]
    } else {
        let first_seconds = item.duration_seconds * item.fractions[0];
        let second_seconds = item.duration_seconds * item.fractions[1];
        match pair_extract(
            &request.ffmpeg_path,
            &item.path,
            first_seconds,
            second_seconds,
            item.decoder_threads.max(1),
            cancel,
        )? {
            Some((a, b)) => vec![a, b],
            None => {
                check_cancel(cancel)?;
                let second = single_extract(
                    &request.ffmpeg_path,
                    &item.path,
                    first_seconds,
                    item.decoder_threads.max(1),
                    cancel,
                )?;
                check_cancel(cancel)?;
                let third = single_extract(
                    &request.ffmpeg_path,
                    &item.path,
                    second_seconds,
                    item.decoder_threads.max(1),
                    cancel,
                )?;
                vec![second, third]
            }
        }
    };
    let slices: Vec<&[u8]> = frames.iter().map(|frame| frame.as_slice()).collect();
    if let Err(message) = write_frames(&item.output_paths, &slices) {
        cleanup_outputs(item);
        return Err(ProcessingError::Failure(message));
    }
    if let Err(error) = check_cancel(cancel) {
        cleanup_outputs(item);
        return Err(error);
    }
    Ok(json!({
        "framesRequested": requested,
        "framesOk": vec![true; requested],
        "outputPaths": item.output_paths,
    }))
}

fn validate_request(request: &FramesRequest) -> Result<(), ProcessingError> {
    if request.ffmpeg_path.trim().is_empty() {
        return Err(ProcessingError::Failure("ffmpegPath 不能为空。".to_owned()));
    }
    for (position, item) in request.items.iter().enumerate() {
        if item.index != position {
            return Err(ProcessingError::Failure(format!("批次 index 必须从 0 连续递增：位置 {position}，实际 {}", item.index)));
        }
        if item.path.is_empty() || !Path::new(&item.path).is_absolute() {
            return Err(ProcessingError::Failure(format!("素材路径必须是绝对路径：{}", item.path)));
        }
        if !item.duration_seconds.is_finite() || item.duration_seconds <= 0.0 {
            return Err(ProcessingError::Failure(format!("视频时长无效：{}", item.path)));
        }
        if item.fractions.is_empty() || item.fractions.len() > 2 || item.fractions.len() != item.output_paths.len() {
            return Err(ProcessingError::Failure(format!("抽帧比例与暂存输出数量不匹配：{}", item.path)));
        }
        for fraction in &item.fractions {
            if !fraction.is_finite() || *fraction < 0.0 || *fraction > 1.0 {
                return Err(ProcessingError::Failure(format!("抽帧比例越界：{}", item.path)));
            }
        }
        for output in &item.output_paths {
            if output.is_empty() || !Path::new(output).is_absolute() {
                return Err(ProcessingError::Failure(format!("暂存输出必须是绝对路径：{output}")));
            }
        }
    }
    Ok(())
}

pub(crate) fn run(
    request: FramesRequest,
    cancel: &Cancellation,
) -> Result<Vec<Result<Value, ProcessingError>>, ProcessingError> {
    validate_request(&request)?;
    if request.items.is_empty() {
        return Ok(Vec::new());
    }
    let decode_workers = request.decode_workers.clamp(1, 32);
    let mut results: Vec<Option<Result<Value, ProcessingError>>> =
        (0..request.items.len()).map(|_| None).collect();

    // ---------------- 硬件合批阶段 ----------------
    let hardware_eligible: Vec<usize> = request
        .items
        .iter()
        .enumerate()
        .filter(|(_, item)| request.hardware_device >= 0 && item.use_hardware)
        .map(|(index, _)| index)
        .collect();
    if !hardware_eligible.is_empty() {
        let mut groups: Vec<Vec<usize>> = Vec::new();
        let mut current: Vec<usize> = Vec::new();
        let mut current_frames = 0usize;
        for index in hardware_eligible {
            let frames = request.items[index].fractions.len();
            if !current.is_empty() && current_frames + frames > HARDWARE_BATCH_FRAMES {
                groups.push(std::mem::take(&mut current));
                current_frames = 0;
            }
            current.push(index);
            current_frames += frames;
        }
        if !current.is_empty() {
            groups.push(current);
        }
        let failures = AtomicUsize::new(0);
        let cancelled = AtomicBool::new(false);
        let global_timeout = AtomicBool::new(false);
        let groups_queue: Mutex<VecDeque<Vec<usize>>> = Mutex::new(groups.into_iter().collect());
        let completed: Mutex<Vec<(usize, Result<Value, ProcessingError>)>> = Mutex::new(Vec::new());
        let hw_capacity = ((decode_workers + 1) / 2).clamp(1, 8);
        let hw_threads = hw_capacity.min(groups_queue.lock().map(|q| q.len()).unwrap_or(1).max(1));

        std::thread::scope(|scope| {
            for _ in 0..hw_threads {
                scope.spawn(|| loop {
                    if let Err(error) = cancel.check() {
                        match error {
                            ProcessingError::TimedOut => global_timeout.store(true, Ordering::SeqCst),
                            _ => cancelled.store(true, Ordering::SeqCst),
                        }
                        break;
                    }
                    if cancelled.load(Ordering::SeqCst) || global_timeout.load(Ordering::SeqCst) {
                        break;
                    }
                    let group = {
                        let mut queue = groups_queue.lock().unwrap();
                        queue.pop_front()
                    };
                    let Some(group) = group else { break };
                    if failures.load(Ordering::SeqCst) >= HARDWARE_FAILURE_LIMIT {
                        // 硬解失败达到上限：留给软件阶段回退。
                        continue;
                    }
                    let mut frames_spec: Vec<(String, f64)> = Vec::new();
                    let mut frame_owners: Vec<(usize, usize)> = Vec::new();
                    for &item_index in &group {
                        let item = &request.items[item_index];
                        for (frame_idx, fraction) in item.fractions.iter().enumerate() {
                            frames_spec.push((item.path.clone(), item.duration_seconds * fraction));
                            frame_owners.push((item_index, frame_idx));
                        }
                    }
                    let args = hardware_args(request.hardware_device, &frames_spec);
                    match run_ffmpeg(&request.ffmpeg_path, &args, 15, cancel) {
                        ToolOutcome::Cancelled => {
                            cancelled.store(true, Ordering::SeqCst);
                            break;
                        }
                        ToolOutcome::TimedOutGlobal => {
                            global_timeout.store(true, Ordering::SeqCst);
                            break;
                        }
                        ToolOutcome::TimedOut => {
                            failures.fetch_add(1, Ordering::SeqCst);
                        }
                        ToolOutcome::Failed(_) => {
                            failures.fetch_add(1, Ordering::SeqCst);
                        }
                        ToolOutcome::Done { stdout, success, .. } => {
                            let needed = frames_spec.len() * FRAME_BYTES;
                            if !success || stdout.len() < needed {
                                failures.fetch_add(1, Ordering::SeqCst);
                            } else {
                                // 分组内每个素材写自己的暂存输出。
                                let mut cursor = 0usize;
                                let mut offsets: Vec<(usize, usize, usize)> = Vec::new();
                                for &item_index in &group {
                                    let item = &request.items[item_index];
                                    for frame_idx in 0..item.fractions.len() {
                                        offsets.push((item_index, frame_idx, cursor * FRAME_BYTES));
                                        cursor += 1;
                                    }
                                }
                                // 硬件输出长度完整；逐帧归一化写盘。写盘失败按单项失败处理。
                                let mut per_item: Vec<(usize, Result<(), String>)> = Vec::new();
                                for &(item_index, _, _) in &offsets {
                                    if per_item.iter().all(|(idx, _)| *idx != item_index) {
                                        per_item.push((item_index, Ok(())));
                                    }
                                }
                                for (item_index, frame_idx, offset) in &offsets {
                                    let already_failed = per_item
                                        .iter()
                                        .any(|(idx, result)| idx == item_index && result.is_err());
                                    if already_failed {
                                        continue;
                                    }
                                    let item = &request.items[*item_index];
                                    let rgb = &stdout[*offset..*offset + FRAME_BYTES];
                                    let mut normalized = vec![0u8; NORMALIZED_BYTES];
                                    normalize_into(rgb, &mut normalized);
                                    let output = &item.output_paths[*frame_idx];
                                    if let Some(parent) = Path::new(output).parent() {
                                        if !parent.as_os_str().is_empty() {
                                            let _ = std::fs::create_dir_all(parent);
                                        }
                                    }
                                    if let Err(error) = std::fs::write(output, &normalized) {
                                        if let Some(slot) = per_item.iter_mut().find(|(idx, _)| idx == item_index) {
                                            slot.1 = Err(error.to_string());
                                        }
                                    }
                                }
                                let mut done = completed.lock().unwrap();
                                for (item_index, write_result) in per_item {
                                    let item = &request.items[item_index];
                                    match write_result {
                                        Ok(()) => done.push((item_index, Ok(json!({
                                            "framesRequested": item.fractions.len(),
                                            "framesOk": vec![true; item.fractions.len()],
                                            "outputPaths": item.output_paths,
                                        })))),
                                        Err(message) => {
                                            cleanup_outputs(item);
                                            done.push((item_index, Err(ProcessingError::Failure(format!("暂存归一化帧写入失败：{message}")))));
                                        }
                                    }
                                }
                            }
                        }
                    }
                });
            }
        });
        let completed_list = completed.into_inner().unwrap();
        for (index, result) in completed_list {
            results[index] = Some(result);
        }
        if cancelled.load(Ordering::SeqCst) || global_timeout.load(Ordering::SeqCst) {
            let is_timeout = global_timeout.load(Ordering::SeqCst);
            let items = &request.items;
            for (index, slot) in results.iter_mut().enumerate() {
                if slot.is_none() {
                    cleanup_outputs(&items[index]);
                    slot.replace(Err(if is_timeout { ProcessingError::TimedOut } else { ProcessingError::Cancelled }));
                }
            }
        }
        let software_slots: Vec<usize> = (0..request.items.len())
            .filter(|index| results[*index].is_none())
            .collect();
        run_software(&request, &software_slots, decode_workers, cancel, &mut results)?;
    } else {
        let slots: Vec<usize> = (0..request.items.len()).collect();
        run_software(&request, &slots, decode_workers, cancel, &mut results)?;
    }

    let mut final_results = Vec::with_capacity(results.len());
    for (index, slot) in results.into_iter().enumerate() {
        if let Some(result) = slot {
            final_results.push(result);
        } else {
            cleanup_outputs(&request.items[index]);
            final_results.push(Err(ProcessingError::Failure("抽帧批次未返回结果。".to_owned())));
        }
    }
    Ok(final_results)
}

fn run_software(
    request: &FramesRequest,
    slots: &[usize],
    decode_workers: usize,
    cancel: &Cancellation,
    results: &mut [Option<Result<Value, ProcessingError>>],
) -> Result<(), ProcessingError> {
    if slots.is_empty() {
        return Ok(());
    }
    let queue: Mutex<VecDeque<usize>> = Mutex::new(slots.iter().copied().collect());
    let cancelled = AtomicBool::new(false);
    let global_timeout = AtomicBool::new(false);
    let completed: Mutex<Vec<(usize, Result<Value, ProcessingError>)>> = Mutex::new(Vec::new());
    let threads = decode_workers.clamp(1, 32).min(slots.len().max(1));
    std::thread::scope(|scope| {
        for _ in 0..threads {
            scope.spawn(|| loop {
                if let Err(error) = cancel.check() {
                    match error {
                        ProcessingError::TimedOut => global_timeout.store(true, Ordering::SeqCst),
                        _ => cancelled.store(true, Ordering::SeqCst),
                    }
                    break;
                }
                if cancelled.load(Ordering::SeqCst) || global_timeout.load(Ordering::SeqCst) {
                    break;
                }
                let index = {
                    let mut queue = queue.lock().unwrap();
                    queue.pop_front()
                };
                let Some(index) = index else { break };
                let outcome = extract_item(request, &request.items[index], cancel);
                match &outcome {
                    Err(ProcessingError::Cancelled) => {
                        cancelled.store(true, Ordering::SeqCst);
                    }
                    Err(ProcessingError::TimedOut) => {
                        global_timeout.store(true, Ordering::SeqCst);
                    }
                    _ => {}
                }
                completed.lock().unwrap().push((index, outcome));
            });
        }
    });
    for (index, outcome) in completed.into_inner().unwrap() {
        if outcome.is_err() {
            cleanup_outputs(&request.items[index]);
        }
        results[index] = Some(outcome);
    }
    // 未处理的项（取消/全局超时）补显式状态并清理。
    for &index in slots {
        if results[index].is_none() {
            cleanup_outputs(&request.items[index]);
            let error = if global_timeout.load(Ordering::SeqCst) {
                ProcessingError::TimedOut
            } else if cancelled.load(Ordering::SeqCst) {
                ProcessingError::Cancelled
            } else {
                ProcessingError::Failure("抽帧任务未执行。".to_owned())
            };
            results[index] = Some(Err(error));
        }
    }
    Ok(())
}
