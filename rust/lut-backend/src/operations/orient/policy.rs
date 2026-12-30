//! GPU/硬解策略、解码线程策略与准确模式判定（首帧门槛、三帧加权投票）。

use super::{check_cancel, parse};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

// ---------------------------------------------------------------- GPU policy

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct GpuPolicyRequest {
    enabled: bool,
    is_windows: bool,
    adapter_name: String,
    framework_found: bool,
    selected_adapter: String,
    #[serde(default)]
    unexpected_error: String,
    d3d_loaded: bool,
    win2d_loaded: bool,
    onnx_model_path: String,
}

pub(crate) fn gpu_policy(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: GpuPolicyRequest = parse(payload, "orient.gpu.policy")?;
    let mut logs = Vec::new();
    let mut direct_ml = false;
    if request.enabled {
        if !request.unexpected_error.is_empty() {
            logs.push(format!("DirectML 不可用，继续使用 CPU：{}", request.unexpected_error));
        } else if !request.is_windows || !request.framework_found {
            logs.push("DirectML 不可用，继续使用 CPU：未找到 ONNX 推理运行库。".to_owned());
        } else if request.selected_adapter.is_empty()
            || request.selected_adapter.eq_ignore_ascii_case("CPU")
        {
            logs.push("DirectML 不可用，继续使用 CPU：未检测到支持 DirectML 的硬件适配器。".to_owned());
        } else {
            direct_ml = true;
        }
    }
    let d3d11 = request.is_windows && request.d3d_loaded;
    let win2d = request.is_windows && request.win2d_loaded;
    let adapter_name = if request.adapter_name.is_empty() {
        "未检测到独立显卡".to_owned()
    } else {
        request.adapter_name
    };
    let message = if direct_ml { "DirectML 可用" } else { "CPU 回退可用" };
    Ok(json!({
        "adapterName": adapter_name,
        "directMlAvailable": direct_ml,
        "d3d11Available": d3d11,
        "win2dAvailable": win2d,
        "enabled": request.enabled,
        "onnxModelPath": request.onnx_model_path,
        "message": message,
        "logs": logs,
    }))
}

// ---------------------------------------------------------- hardware decode

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct HardwareDecodeRequest {
    path: String,
    #[serde(default = "default_true")]
    is_windows: bool,
}

fn default_true() -> bool {
    true
}

pub(crate) fn hardware_decode_supported(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: HardwareDecodeRequest = parse(payload, "orient.hardware_decode.supported")?;
    let supported = if !request.is_windows || request.path.is_empty() {
        false
    } else {
        let extension = Path::new(&request.path)
            .extension()
            .and_then(|value| value.to_str())
            .map(|value| format!(".{}", value.to_ascii_lowercase()))
            .unwrap_or_default();
        if !matches!(extension.as_str(), ".mp4" | ".mov" | ".m4v" | ".3gp") {
            false
        } else {
            match File::open(&request.path).and_then(|mut file| check_hardware_decode(&mut file)) {
                Ok(value) => value,
                Err(_) => false,
            }
        }
    };
    Ok(json!({ "supported": supported }))
}

fn check_hardware_decode(file: &mut File) -> std::io::Result<bool> {
    let length = file.metadata()?.len();
    let Some((moov_start, moov_end)) = find_box(file, 0, length, b"moov")? else {
        return Ok(false);
    };
    let mut cursor = moov_start;
    while let Some((trak_start, trak_end)) = find_box(file, cursor, moov_end, b"trak")? {
        cursor = trak_end;
        let Some(hdlr) = find_nested(file, trak_start, trak_end, &[b"mdia", b"hdlr"])? else {
            return Ok(false);
        };
        let (hdlr_start, hdlr_end) = hdlr;
        if hdlr_end < hdlr_start + 12 {
            return Ok(false);
        }
        let mut handler = [0u8; 12];
        if !read_at(file, hdlr_start, &mut handler)? {
            return Ok(false);
        }
        if &handler[8..12] != b"vide" {
            continue;
        }
        // 只检查当前视频轨自己的 mdia 子树，不借用其他轨道样本描述。
        let Some(mdia) = find_box(file, trak_start, trak_end, b"mdia")? else {
            return Ok(false);
        };
        let Some(stsd) = find_nested(file, mdia.0, mdia.1, &[b"minf", b"stbl", b"stsd"])? else {
            return Ok(false);
        };
        return read_and_check_stsd(file, stsd.0, stsd.1);
    }
    Ok(false)
}

fn find_nested(
    file: &mut File,
    start: u64,
    end: u64,
    path: &[&[u8; 4]],
) -> std::io::Result<Option<(u64, u64)>> {
    let Some(first) = path.first() else { return Ok(Some((start, end))); };
    let Some(found) = find_box(file, start, end, first)? else { return Ok(None); };
    if path.len() == 1 {
        return Ok(Some(found));
    }
    find_nested(file, found.0, found.1, &path[1..])
}

fn read_and_check_stsd(file: &mut File, start: u64, end: u64) -> std::io::Result<bool> {
    let count = (end - start).min(64 * 1024) as usize;
    let mut buffer = vec![0u8; count];
    if !read_at(file, start, &mut buffer)? {
        return Ok(false);
    }
    Ok(supports_stsd(&buffer))
}

fn read_at(file: &mut File, position: u64, buffer: &mut [u8]) -> std::io::Result<bool> {
    file.seek(SeekFrom::Start(position))?;
    match file.read_exact(buffer) {
        Ok(()) => Ok(true),
        Err(error) if error.kind() == std::io::ErrorKind::UnexpectedEof => Ok(false),
        Err(error) => Err(error),
    }
}

fn find_box(
    file: &mut File,
    start: u64,
    end: u64,
    wanted: &[u8; 4],
) -> std::io::Result<Option<(u64, u64)>> {
    let mut position = start;
    let mut header = [0u8; 16];
    for _ in 0..4096 {
        if position + 8 > end {
            break;
        }
        if !read_at(file, position, &mut header[..8])? {
            return Ok(None);
        }
        let size32 = u32::from_be_bytes(header[..4].try_into().unwrap());
        let mut header_size = 8u64;
        let box_size: i64;
        if size32 == 1 {
            if position + 16 > end {
                return Ok(None);
            }
            if !read_at(file, position + 8, &mut header[8..16])? {
                return Ok(None);
            }
            box_size = i64::from_be_bytes(header[8..16].try_into().unwrap());
            header_size = 16;
        } else if size32 == 0 {
            box_size = (end - position) as i64;
        } else {
            box_size = i64::from(size32);
        }
        if box_size < header_size as i64 || box_size > (end - position) as i64 {
            return Ok(None);
        }
        if &header[4..8] == wanted {
            return Ok(Some((position + header_size, position + box_size as u64)));
        }
        position += box_size as u64;
    }
    Ok(None)
}

fn supports_stsd(stsd: &[u8]) -> bool {
    if stsd.len() < 8 + 86 {
        return false;
    }
    let entry_count = u32::from_be_bytes(stsd[4..8].try_into().unwrap());
    if entry_count != 1 {
        return false;
    }
    let entry = &stsd[8..];
    let entry_size = (u32::from_be_bytes(entry[0..4].try_into().unwrap()) as usize).min(entry.len());
    if entry_size < 86 {
        return false;
    }
    let codec = &entry[4..8];
    let config = &entry[86..entry_size];
    match codec {
        b"avc1" | b"avc3" => child_box(config, b"avcC").is_some_and(supports_avc),
        b"hvc1" | b"hev1" => child_box(config, b"hvcC").is_some_and(supports_hevc),
        b"av01" => child_box(config, b"av1C").is_some_and(supports_av1),
        b"vp09" => child_box(config, b"vpcC").is_some_and(supports_vp9),
        _ => false,
    }
}

fn child_box<'a>(data: &'a [u8], wanted: &[u8; 4]) -> Option<&'a [u8]> {
    let mut position = 0usize;
    let mut count = 0usize;
    while position + 8 <= data.len() && count < 4096 {
        count += 1;
        let mut size = i64::from(u32::from_be_bytes(data[position..position + 4].try_into().unwrap()));
        let mut header = 8usize;
        if size == 1 {
            if position + 16 > data.len() {
                break;
            }
            size = i64::from_be_bytes(data[position + 8..position + 16].try_into().unwrap());
            header = 16;
        } else if size == 0 {
            size = (data.len() - position) as i64;
        }
        if size < header as i64 || size > (data.len() - position) as i64 {
            break;
        }
        if &data[position + 4..position + 8] == wanted {
            return Some(&data[position + header..position + size as usize]);
        }
        position += size as usize;
    }
    None
}

fn supports_avc(avcc: &[u8]) -> bool {
    avcc.len() >= 4 && avcc[0] == 1 && matches!(avcc[1], 66 | 77 | 88 | 100)
}

fn supports_hevc(hvcc: &[u8]) -> bool {
    if hvcc.len() < 23 {
        return false;
    }
    let profile = hvcc[1] & 0x1f;
    let chroma = hvcc[16] & 0x03;
    let luma_depth = i32::from(hvcc[17] & 0x07) + 8;
    let chroma_depth = i32::from(hvcc[18] & 0x07) + 8;
    matches!(profile, 1 | 2) && chroma == 1 && luma_depth <= 10 && chroma_depth <= 10
}

fn supports_av1(av1c: &[u8]) -> bool {
    if av1c.len() < 4 {
        return false;
    }
    let profile = av1c[1] >> 5;
    let twelve_bit = (av1c[2] & 0x20) != 0;
    let monochrome = (av1c[2] & 0x10) != 0;
    profile == 0 && !twelve_bit && !monochrome
}

fn supports_vp9(vpcc: &[u8]) -> bool {
    if vpcc.len() < 7 {
        return false;
    }
    let profile = vpcc[4];
    let depth = vpcc[6] >> 4;
    matches!(profile, 0 | 2) && depth <= 10
}

// ---------------------------------------------------------- decision policy

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Prediction {
    decision: String,
    horizontal_score: f32,
    vertical_score: f32,
    probabilities: Vec<f32>,
    used_direct_ml: bool,
    confidence: f64,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct ContentResult {
    sideways: Option<bool>,
    rotation: i32,
    score: f64,
    error: String,
    frames_used: i32,
    three_frames_agree: bool,
}

fn result_from_prediction(prediction: &Prediction, frames_used: i32, three_frames_agree: bool) -> ContentResult {
    let rotation_index = prediction
        .probabilities
        .iter()
        .enumerate()
        .fold(None::<(usize, f32)>, |best, (index, value)| match best {
            Some((_, current)) if *value <= current => best,
            _ => Some((index, *value)),
        })
        .map(|(index, _)| index as i32)
        .unwrap_or(0);
    let sideways = match prediction.decision.as_str() {
        "Review" => None,
        "Vertical" => Some(true),
        _ => Some(false),
    };
    ContentResult {
        sideways,
        rotation: rotation_index * 90,
        score: prediction.confidence,
        error: if sideways.is_some() {
            String::new()
        } else {
            "ONNX 方向识别置信度不足，需人工确认。".to_owned()
        },
        frames_used,
        three_frames_agree,
    }
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FirstRequest {
    prediction: Prediction,
    #[serde(default)]
    expected_raw_sideways: Option<bool>,
    #[serde(default = "default_one")]
    frames_used: i32,
}

fn default_one() -> i32 {
    1
}

pub(crate) fn decide_first(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: FirstRequest = parse(payload, "orient.decide.first")?;
    let first = &request.prediction;
    let first_sideways = first.decision == "Vertical";
    let conflicts_metadata = request.expected_raw_sideways.is_some()
        && matches!(first.decision.as_str(), "Horizontal" | "Vertical")
        && Some(first_sideways) != request.expected_raw_sideways;
    let deep = first.confidence < 0.92 || conflicts_metadata;
    let result = if deep {
        None
    } else {
        Some(result_from_prediction(first, request.frames_used, false))
    };
    Ok(json!({ "deep": deep, "conflict": conflicts_metadata, "result": result }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct VoteRequest {
    first: Prediction,
    #[serde(default)]
    second: Option<Prediction>,
    #[serde(default)]
    third: Option<Prediction>,
    #[serde(default)]
    force_vote: bool,
    #[serde(default = "default_one")]
    frames_used: i32,
}

fn use_first(first: &Prediction, force_vote: bool) -> bool {
    !force_vote && first.confidence >= 0.92
}

fn vote(first: &Prediction, second: Option<&Prediction>, third: Option<&Prediction>, force_vote: bool) -> Prediction {
    if use_first(first, force_vote) {
        return first.clone();
    }
    let (Some(second), Some(third)) = (second, third) else {
        let mut review = first.clone();
        review.decision = "Review".to_owned();
        return review;
    };
    let horizontal = f64::from(first.horizontal_score) * 0.5
        + f64::from(second.horizontal_score) * 0.25
        + f64::from(third.horizontal_score) * 0.25;
    let vertical = f64::from(first.vertical_score) * 0.5
        + f64::from(second.vertical_score) * 0.25
        + f64::from(third.vertical_score) * 0.25;
    let confidence = horizontal.max(vertical);
    let decision = if confidence < 0.70 {
        "Review"
    } else if horizontal > vertical {
        "Horizontal"
    } else {
        "Vertical"
    };
    let probability_count = first.probabilities.len().max(second.probabilities.len()).max(third.probabilities.len());
    let mut probabilities = Vec::with_capacity(probability_count);
    for index in 0..probability_count {
        let a = first.probabilities.get(index).copied().unwrap_or(0.0);
        let b = second.probabilities.get(index).copied().unwrap_or(0.0);
        let c = third.probabilities.get(index).copied().unwrap_or(0.0);
        probabilities.push(a * 0.5 + b * 0.25 + c * 0.25);
    }
    Prediction {
        decision: decision.to_owned(),
        horizontal_score: horizontal as f32,
        vertical_score: vertical as f32,
        probabilities,
        used_direct_ml: first.used_direct_ml && second.used_direct_ml && third.used_direct_ml,
        confidence,
    }
}

pub(crate) fn decide_vote(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: VoteRequest = parse(payload, "orient.decide.vote")?;
    let second = request.second.as_ref();
    let third = request.third.as_ref();
    let prediction = vote(&request.first, second, third, request.force_vote);
    let three_frames_agree = matches!(prediction.decision.as_str(), "Horizontal" | "Vertical")
        && request.first.decision == prediction.decision
        && second.is_some_and(|value| value.decision == prediction.decision)
        && third.is_some_and(|value| value.decision == prediction.decision)
        && request.frames_used >= 3;
    let result = result_from_prediction(&prediction, request.frames_used, three_frames_agree);
    Ok(json!({
        "result": result,
        "threeFramesAgree": three_frames_agree,
        "useFirst": use_first(&request.first, request.force_vote),
        "prediction": prediction,
    }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct UnavailableRequest {
    message: String,
    #[serde(default)]
    frames_used: i32,
}

pub(crate) fn unavailable_result(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: UnavailableRequest = parse(payload, "orient.result.unavailable")?;
    let result = ContentResult {
        sideways: None,
        rotation: 0,
        score: 0.0,
        error: format!("accurate mode unavailable: {}", request.message),
        frames_used: request.frames_used,
        three_frames_agree: false,
    };
    Ok(json!({ "result": result }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct DecoderThreadsRequest {
    #[serde(default)]
    width_hint: Option<i32>,
    #[serde(default)]
    height_hint: Option<i32>,
    processor_count: i32,
}

pub(crate) fn decoder_threads(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: DecoderThreadsRequest = parse(payload, "orient.policy.decoder_threads")?;
    let width = request.width_hint.unwrap_or(0);
    let height = request.height_hint.unwrap_or(0);
    let large = width >= 2560 || height >= 2560;
    let threads = if large { 4 } else { 2 }.clamp(1, request.processor_count.max(1));
    Ok(json!({ "threads": threads }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn prediction(decision: &str, horizontal: f32, vertical: f32, confidence: f64) -> Prediction {
        Prediction {
            decision: decision.to_owned(),
            horizontal_score: horizontal,
            vertical_score: vertical,
            probabilities: vec![horizontal, vertical, 0.0, 0.0],
            used_direct_ml: true,
            confidence,
        }
    }

    #[test]
    fn vote_matches_weighted_three_frame_contract() {
        let first = prediction("Horizontal", 0.94, 0.06, 0.94);
        let second = prediction("Vertical", 0.02, 0.98, 0.98);
        let third = prediction("Vertical", 0.02, 0.98, 0.98);
        assert_eq!(vote(&first, Some(&second), Some(&third), false).decision, "Horizontal");
        let forced = vote(&first, Some(&second), Some(&third), true);
        assert_eq!(forced.decision, "Review");
        assert!(forced.confidence < 0.70);
    }

    #[test]
    fn first_frame_conflict_forces_deep_check() {
        let first = prediction("Horizontal", 0.94, 0.06, 0.94);
        let request = FirstRequest { prediction: first, expected_raw_sideways: Some(true), frames_used: 1 };
        let first_sideways = request.prediction.decision == "Vertical";
        assert!(request.expected_raw_sideways.is_some() && first_sideways != request.expected_raw_sideways.unwrap());
    }
}
