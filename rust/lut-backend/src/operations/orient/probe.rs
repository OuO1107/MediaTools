//! 进程内容器头探测：ISO BMFF、Matroska、RIFF/AVI。
//! 任何畸形结构都只返回「不支持/待复核」，不把异常泄漏到扫描主流程。

use super::parse;
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

const MAX_EBML_DEPTH: usize = 8;
const MAX_ELEMENT_COUNT: usize = 100_000;

#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
struct ProbeResult {
    ok: bool,
    width: i32,
    height: i32,
    rotation: i32,
    container: String,
    display_width: i32,
    display_height: i32,
    duration_seconds: f64,
    source: String,
    error: String,
    review: bool,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProbeRequest {
    path: String,
}

#[derive(Clone, Copy)]
struct BoxInfo {
    typ: [u8; 4],
    payload: u64,
    end: u64,
}

fn is_type(bytes: &[u8], name: &[u8; 4]) -> bool {
    bytes.len() == 4 && bytes == name
}

fn read_at(file: &mut File, position: u64, buffer: &mut [u8]) -> std::io::Result<bool> {
    file.seek(SeekFrom::Start(position))?;
    match file.read_exact(buffer) {
        Ok(()) => Ok(true),
        Err(error) if error.kind() == std::io::ErrorKind::UnexpectedEof => Ok(false),
        Err(error) => Err(error),
    }
}

fn read_exact_at(file: &mut File, position: u64, len: usize) -> std::io::Result<Option<Vec<u8>>> {
    let mut buffer = vec![0u8; len];
    if read_at(file, position, &mut buffer)? {
        Ok(Some(buffer))
    } else {
        Ok(None)
    }
}

fn read_u32be(bytes: &[u8], offset: usize) -> u32 {
    u32::from_be_bytes([bytes[offset], bytes[offset + 1], bytes[offset + 2], bytes[offset + 3]])
}

fn read_i32be(bytes: &[u8], offset: usize) -> i32 {
    i32::from_be_bytes([bytes[offset], bytes[offset + 1], bytes[offset + 2], bytes[offset + 3]])
}

fn read_u64be(bytes: &[u8], offset: usize) -> u64 {
    let mut value = 0u64;
    for i in 0..8 {
        value = (value << 8) | u64::from(bytes[offset + i]);
    }
    value
}

fn read_i64be(bytes: &[u8], offset: usize) -> i64 {
    read_u64be(bytes, offset) as i64
}

fn read_u32le(bytes: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes([bytes[offset], bytes[offset + 1], bytes[offset + 2], bytes[offset + 3]])
}

fn read_probe_box(file: &mut File, position: u64, limit: u64) -> std::io::Result<Option<BoxInfo>> {
    if position.checked_add(8).is_none_or(|end| end > limit) {
        return Ok(None);
    }
    let mut header = [0u8; 8];
    if !read_at(file, position, &mut header)? {
        return Ok(None);
    }
    let mut size = u64::from(read_u32be(&header, 0));
    let typ = [header[4], header[5], header[6], header[7]];
    let mut header_len = 8u64;
    if size == 1 {
        if position.checked_add(16).is_none_or(|end| end > limit) {
            return Ok(None);
        }
        let mut large = [0u8; 8];
        if !read_at(file, position + 8, &mut large)? {
            return Ok(None);
        }
        size = read_u64be(&large, 0);
        header_len = 16;
        if size > i64::MAX as u64 {
            return Ok(None);
        }
    } else if size == 0 {
        size = limit - position;
    }
    if size < header_len {
        return Ok(None);
    }
    let payload = position + header_len;
    let end = (position + size).min(limit);
    if end < payload {
        return Ok(None);
    }
    Ok(Some(BoxInfo { typ, payload, end }))
}

fn extension_kind(path: &str) -> Option<u8> {
    if path.is_empty() {
        return None;
    }
    let ext = Path::new(path)
        .extension()
        .and_then(|value| value.to_str())
        .map(|value| format!(".{}", value.to_ascii_lowercase()))?;
    match ext.as_str() {
        ".mp4" | ".mov" | ".m4v" | ".3gp" => Some(0),
        ".mkv" | ".webm" => Some(1),
        ".avi" => Some(2),
        _ => None,
    }
}

pub(crate) fn can_probe(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: ProbeRequest = parse(payload, "orient.container.can_probe")?;
    Ok(json!({ "canProbe": extension_kind(&request.path).is_some() }))
}

pub(crate) fn container_probe(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: ProbeRequest = parse(payload, "orient.container.probe")?;
    if request.path.is_empty() {
        return Ok(json!(ProbeResult::default()));
    }
    let path = Path::new(&request.path);
    let Some(kind) = extension_kind(&request.path) else {
        return Ok(json!(ProbeResult::default()));
    };
    let mut file = File::open(path).map_err(|error| {
        ProcessingError::Failure(format!("{}: {}", error.kind(), error))
    })?;
    let file_length = file.metadata().map_err(|error| ProcessingError::Failure(error.to_string()))?.len();
    if file_length < 16 {
        return Ok(json!(ProbeResult::default()));
    }
    let result = match kind {
        0 => probe_iso(&mut file, file_length),
        1 => probe_matroska(&mut file, file_length),
        _ => probe_avi(&mut file, file_length),
    }
    .map_err(|error| ProcessingError::Failure(format!("IOException: {error}")))?;
    cancel.check()?;
    Ok(serde_json::to_value(result).map_err(|error| ProcessingError::Failure(error.to_string()))?)
}

// ---------------------------------------------------------------- ISO BMFF

fn probe_iso(file: &mut File, file_length: u64) -> std::io::Result<ProbeResult> {
    let mut result = ProbeResult::default();
    let mut position = 0u64;
    let mut moov: Option<BoxInfo> = None;
    while position + 8 <= file_length {
        let Some(box_info) = read_probe_box(file, position, file_length)? else { break; };
        if is_type(&box_info.typ, b"moov") {
            moov = Some(box_info);
            break;
        }
        position = box_info.end;
    }
    let Some(moov) = moov else { return Ok(result); };
    if moov.end <= moov.payload {
        return Ok(result);
    }

    let mut first_width = 0;
    let mut first_height = 0;
    let mut first_rotation = 0;
    let mut video_tracks = 0i32;
    let mut first_valid = false;
    let mut position = moov.payload;
    let mut guard = 0usize;
    while position + 8 <= moov.end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(trak) = read_probe_box(file, position, moov.end)? else { break; };
        if is_type(&trak.typ, b"mvhd") && trak.end - trak.payload >= 20 {
            let size = ((trak.end - trak.payload) as usize).min(32);
            if let Some(header) = read_exact_at(file, trak.payload, size)? {
                if header[0] == 0 || (header[0] == 1 && size >= 32) {
                    let scale = if header[0] == 1 { u64::from(read_u32be(&header, 20)) } else { u64::from(read_u32be(&header, 12)) };
                    let duration = if header[0] == 1 { read_i64be(&header, 24) as i128 } else { i128::from(read_u32be(&header, 16)) };
                    if scale > 0 && duration > 0 && duration != i128::from(u32::MAX) {
                        result.duration_seconds = duration as f64 / scale as f64;
                    }
                }
            }
        }
        if is_type(&trak.typ, b"trak") {
            let (width, height, rotation, handler, valid) =
                read_trak(file, trak.payload, trak.end)?;
            let Some(handler) = handler else {
                result.review = true;
                result.error = "无法确认轨道顺序或类型，须核对第一主视频轨".to_owned();
                return Ok(result);
            };
            if handler == *b"vide" {
                if video_tracks == 0 {
                    first_width = width;
                    first_height = height;
                    first_rotation = rotation;
                    first_valid = valid && width > 0 && height > 0;
                }
                video_tracks += 1;
            }
        }
        if trak.end <= trak.payload {
            break;
        }
        position = trak.end;
    }
    if !first_valid {
        result.review = video_tracks > 0;
        result.error = if video_tracks > 1 {
            "多视频轨的第一主视频轨尺寸或显示矩阵异常，未改选后续轨".to_owned()
        } else {
            "第一主视频轨缺失或显示信息无效".to_owned()
        };
        return Ok(result);
    }
    result.ok = true;
    result.width = first_width;
    result.height = first_height;
    result.rotation = first_rotation;
    result.container = "isobmff".to_owned();
    Ok(result)
}

fn read_trak(
    file: &mut File,
    start: u64,
    end: u64,
) -> std::io::Result<(i32, i32, i32, Option<[u8; 4]>, bool)> {
    let mut width = 0;
    let mut height = 0;
    let mut rotation = 0;
    let mut handler = None;
    let mut got_tkhd = false;
    let mut position = start;
    let mut guard = 0usize;
    while position + 8 <= end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(box_info) = read_probe_box(file, position, end)? else { break; };
        if is_type(&box_info.typ, b"tkhd") {
            let (w, h, r, ok) = parse_tkhd(file, box_info)?;
            got_tkhd = ok;
            if ok {
                width = w;
                height = h;
                rotation = r;
            } else {
                width = 0;
                height = 0;
                rotation = 0;
            }
        } else if is_type(&box_info.typ, b"mdia") {
            handler = read_handler_type(file, box_info.payload, box_info.end)?;
        }
        if box_info.end <= position {
            break;
        }
        position = box_info.end;
    }
    Ok((width, height, rotation, handler, got_tkhd))
}

fn parse_tkhd(file: &mut File, box_info: BoxInfo) -> std::io::Result<(i32, i32, i32, bool)> {
    let size = box_info.end - box_info.payload;
    if size < 84 {
        return Ok((0, 0, 0, false));
    }
    let read_len = size.min(128) as usize;
    let Some(buffer) = read_exact_at(file, box_info.payload, read_len)? else {
        return Ok((0, 0, 0, false));
    };
    let version = buffer[0];
    if version != 0 && version != 1 {
        return Ok((0, 0, 0, false));
    }
    let matrix_offset = if version == 1 { 52usize } else { 40usize };
    let width_offset = if version == 1 { 88usize } else { 76usize };
    let height_offset = if version == 1 { 92usize } else { 80usize };
    if height_offset + 4 > buffer.len() {
        return Ok((0, 0, 0, false));
    }
    let a = read_i32be(&buffer, matrix_offset);
    let b = read_i32be(&buffer, matrix_offset + 4);
    let u = read_i32be(&buffer, matrix_offset + 8);
    let c = read_i32be(&buffer, matrix_offset + 12);
    let d = read_i32be(&buffer, matrix_offset + 16);
    let v = read_i32be(&buffer, matrix_offset + 20);
    let x = read_i32be(&buffer, matrix_offset + 24);
    let y = read_i32be(&buffer, matrix_offset + 28);
    let w = read_i32be(&buffer, matrix_offset + 32);
    let raw_width = u64::from(read_u32be(&buffer, width_offset));
    let raw_height = u64::from(read_u32be(&buffer, height_offset));
    if (raw_width & 0xffff) != 0 || (raw_height & 0xffff) != 0 {
        return Ok((0, 0, 0, false));
    }
    let width = (raw_width >> 16) as i32;
    let height = (raw_height >> 16) as i32;
    if width <= 0 || height <= 0 {
        return Ok((0, 0, 0, false));
    }
    if !orthogonal(a, b, u, c, d, v, x, y, w) {
        return Ok((0, 0, 0, false));
    }
    let Some(rotation) = rotation_from_ab(a, b) else {
        return Ok((0, 0, 0, false));
    };
    Ok((width, height, rotation, true))
}

fn read_handler_type(file: &mut File, start: u64, end: u64) -> std::io::Result<Option<[u8; 4]>> {
    let mut position = start;
    let mut guard = 0usize;
    while position + 8 <= end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(box_info) = read_probe_box(file, position, end)? else { break; };
        if is_type(&box_info.typ, b"hdlr") {
            if box_info.end - box_info.payload >= 12 {
                if let Some(buffer) = read_exact_at(file, box_info.payload, 12)? {
                    return Ok(Some([buffer[8], buffer[9], buffer[10], buffer[11]]));
                }
            }
            break;
        }
        if box_info.end <= position {
            break;
        }
        position = box_info.end;
    }
    Ok(None)
}

pub(crate) fn orthogonal(a: i32, b: i32, u: i32, c: i32, d: i32, v: i32, x: i32, y: i32, w: i32) -> bool {
    let _ = (x, y);
    const SCALE: f64 = 65536.0;
    let da = f64::from(a) / SCALE;
    let db = f64::from(b) / SCALE;
    let dc = f64::from(c) / SCALE;
    let dd = f64::from(d) / SCALE;
    let tolerance = 0.0001;
    let determinant = da * dd - db * dc;
    let dot = da * dc + db * dd;
    u == 0
        && v == 0
        && w == 1_073_741_824
        && (determinant - 1.0).abs() <= tolerance
        && dot.abs() <= tolerance
        && ((da.abs() + db.abs()) - 1.0).abs() <= tolerance
        && ((dc.abs() + dd.abs()) - 1.0).abs() <= tolerance
}

pub(crate) fn rotation_from_ab(a: i32, b: i32) -> Option<i32> {
    if a == 0 && b == 0 {
        return None;
    }
    let mut degrees = -(f64::from(b)).atan2(f64::from(a)) * 180.0 / std::f64::consts::PI;
    if degrees < 0.0 {
        degrees += 360.0;
    }
    let snapped = (degrees / 90.0).round() as i32 * 90;
    if (degrees - f64::from(snapped)).abs() > 0.5 {
        return None;
    }
    Some(((snapped % 360) + 360) % 360)
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct OrthogonalRequest {
    a: i32,
    b: i32,
    u: i32,
    c: i32,
    d: i32,
    v: i32,
    x: i32,
    y: i32,
    w: i32,
}

pub(crate) fn matrix_orthogonal(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: OrthogonalRequest = parse(payload, "orient.matrix.orthogonal")?;
    Ok(json!({ "orthogonal": orthogonal(request.a, request.b, request.u, request.c,
        request.d, request.v, request.x, request.y, request.w) }))
}

// ---------------------------------------------------------------- Matroska

#[derive(Default)]
struct MatroskaState {
    width: i32,
    height: i32,
    display_width: i32,
    display_height: i32,
    valid: bool,
    error: Option<String>,
    found: bool,
}

fn ebml_length(first: u8) -> usize {
    for i in 0..8 {
        if (first & (0x80 >> i)) != 0 {
            return i + 1;
        }
    }
    0
}

fn read_byte(file: &mut File) -> std::io::Result<Option<u8>> {
    let mut byte = [0u8; 1];
    match file.read(&mut byte)? {
        0 => Ok(None),
        _ => Ok(Some(byte[0])),
    }
}

fn read_ebml_id(file: &mut File) -> std::io::Result<Option<u64>> {
    let Some(first) = read_byte(file)? else { return Ok(None); };
    let length = ebml_length(first);
    if !(1..=4).contains(&length) {
        return Ok(None);
    }
    let mut id = u64::from(first);
    for _ in 1..length {
        let Some(next) = read_byte(file)? else { return Ok(None); };
        id = (id << 8) | u64::from(next);
    }
    Ok(Some(id))
}

fn read_ebml_size(file: &mut File) -> std::io::Result<Option<(i64, bool)>> {
    let Some(first) = read_byte(file)? else { return Ok(None); };
    let length = ebml_length(first);
    if !(1..=8).contains(&length) {
        return Ok(None);
    }
    let mask = 0xFFu64 >> length;
    let mut value = u64::from(first) & mask;
    let mut all_ones = value == mask;
    for _ in 1..length {
        let Some(next) = read_byte(file)? else { return Ok(None); };
        value = value.wrapping_shl(8) | u64::from(next);
        if next != 0xFF {
            all_ones = false;
        }
    }
    if all_ones {
        return Ok(Some((i64::MAX, true)));
    }
    if value > i64::MAX as u64 {
        return Ok(None);
    }
    Ok(Some((value as i64, false)))
}

fn read_ebml_uint(file: &mut File, start: u64, end: u64, file_length: u64) -> std::io::Result<Option<u64>> {
    if end < start {
        return Ok(None);
    }
    let length = end - start;
    if length == 0 || length > 8 || start + length > file_length {
        return Ok(None);
    }
    let Some(buffer) = read_exact_at(file, start, length as usize)? else { return Ok(None); };
    let mut value = 0u64;
    for byte in buffer {
        value = (value << 8) | u64::from(byte);
    }
    Ok(Some(value))
}

fn probe_matroska(file: &mut File, file_length: u64) -> std::io::Result<ProbeResult> {
    let mut result = ProbeResult::default();
    let mut segment: Option<(u64, u64)> = None;
    file.seek(SeekFrom::Start(0))?;
    while file.stream_position()? + 2 <= file_length {
        let Some(id) = read_ebml_id(file)? else { break; };
        let Some((size, unknown)) = read_ebml_size(file)? else { break; };
        let payload_start = file.stream_position()?;
        let end = if unknown { file_length } else { (payload_start as i128 + size as i128).clamp(0, file_length as i128) as u64 };
        if id == 0x18538067 {
            segment = Some((payload_start, end));
            break;
        }
        if unknown || end < payload_start {
            break;
        }
        file.seek(SeekFrom::Start(end))?;
    }
    let Some((segment_start, segment_end)) = segment else { return Ok(result); };
    let mut state = MatroskaState::default();
    find_tracks(file, segment_start, segment_end, &mut state, 0)?;
    if !state.found || !state.valid || state.width <= 0 || state.height <= 0 {
        result.review = state.found;
        result.error = state.error.unwrap_or_else(|| "第一主视频轨显示信息无效".to_owned());
        return Ok(result);
    }
    result.ok = true;
    result.width = state.width;
    result.height = state.height;
    result.rotation = 0;
    result.display_width = if state.display_width > 0 { state.display_width } else { state.width };
    result.display_height = if state.display_height > 0 { state.display_height } else { state.height };
    result.container = "matroska".to_owned();
    Ok(result)
}

fn find_tracks(
    file: &mut File,
    start: u64,
    end: u64,
    state: &mut MatroskaState,
    depth: usize,
) -> std::io::Result<()> {
    if depth > MAX_EBML_DEPTH || state.found {
        return Ok(());
    }
    let saved = file.stream_position()?;
    file.seek(SeekFrom::Start(start))?;
    let mut guard = 0usize;
    while file.stream_position()? < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(file)? else { break; };
        let Some((size, unknown)) = read_ebml_size(file)? else { break; };
        let payload_start = file.stream_position()?;
        let payload_end = if unknown {
            end
        } else {
            (payload_start as i128 + size as i128).clamp(0, end as i128) as u64
        };
        if id == 0x1654AE6B {
            read_track_entries(file, payload_start, payload_end, state, depth + 1)?;
        }
        if state.found || unknown || payload_end < payload_start {
            break;
        }
        file.seek(SeekFrom::Start(payload_end))?;
    }
    file.seek(SeekFrom::Start(saved))?;
    Ok(())
}

fn read_track_entries(
    file: &mut File,
    start: u64,
    end: u64,
    state: &mut MatroskaState,
    depth: usize,
) -> std::io::Result<()> {
    if depth > MAX_EBML_DEPTH || state.found {
        return Ok(());
    }
    let saved = file.stream_position()?;
    file.seek(SeekFrom::Start(start))?;
    let mut guard = 0usize;
    while file.stream_position()? < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(file)? else { break; };
        let Some((size, unknown)) = read_ebml_size(file)? else { break; };
        let payload_start = file.stream_position()?;
        let payload_end = if unknown {
            end
        } else {
            (payload_start as i128 + size as i128).clamp(0, end as i128) as u64
        };
        if id == 0xAE {
            read_one_track_entry(file, payload_start, payload_end, state, depth + 1)?;
        }
        if state.found || unknown || payload_end < payload_start {
            break;
        }
        file.seek(SeekFrom::Start(payload_end))?;
    }
    file.seek(SeekFrom::Start(saved))?;
    Ok(())
}

fn read_one_track_entry(
    file: &mut File,
    start: u64,
    end: u64,
    state: &mut MatroskaState,
    depth: usize,
) -> std::io::Result<()> {
    if depth > MAX_EBML_DEPTH || state.found {
        return Ok(());
    }
    let saved = file.stream_position()?;
    let file_length = file.metadata()?.len();
    let mut track_type: i64 = -1;
    let mut width = 0;
    let mut height = 0;
    let mut display_width = 0;
    let mut display_height = 0;
    let mut supported = true;
    file.seek(SeekFrom::Start(start))?;
    let mut guard = 0usize;
    while file.stream_position()? < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(file)? else { break; };
        let Some((size, unknown)) = read_ebml_size(file)? else { break; };
        let payload_start = file.stream_position()?;
        let payload_end = if unknown {
            end
        } else {
            (payload_start as i128 + size as i128).clamp(0, end as i128) as u64
        };
        if id == 0x83 {
            if let Some(value) = read_ebml_uint(file, payload_start, payload_end, file_length)? {
                if value <= i64::MAX as u64 {
                    track_type = value as i64;
                }
            }
        } else if id == 0xE0 {
            supported = read_video_element(
                file,
                payload_start,
                payload_end,
                &mut width,
                &mut height,
                &mut display_width,
                &mut display_height,
                depth + 1,
                file_length,
            )?;
        }
        if unknown || payload_end < payload_start {
            break;
        }
        file.seek(SeekFrom::Start(payload_end))?;
    }
    file.seek(SeekFrom::Start(saved))?;
    if track_type == 1 || track_type < 0 {
        state.found = true;
        state.valid = track_type == 1 && supported && width > 0 && height > 0;
        state.width = width;
        state.height = height;
        state.display_width = display_width;
        state.display_height = display_height;
        state.error = if state.valid {
            None
        } else {
            Some("Matroska 第一主视频轨尺寸、显示单位或变换不受快路支持".to_owned())
        };
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
fn read_video_element(
    file: &mut File,
    start: u64,
    end: u64,
    width: &mut i32,
    height: &mut i32,
    display_width: &mut i32,
    display_height: &mut i32,
    depth: usize,
    file_length: u64,
) -> std::io::Result<bool> {
    if depth > MAX_EBML_DEPTH {
        return Ok(false);
    }
    let saved = file.stream_position()?;
    let mut supported = true;
    file.seek(SeekFrom::Start(start))?;
    let mut guard = 0usize;
    while file.stream_position()? < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(file)? else { break; };
        let Some((size, unknown)) = read_ebml_size(file)? else { break; };
        let payload_start = file.stream_position()?;
        let payload_end = if unknown {
            end
        } else {
            (payload_start as i128 + size as i128).clamp(0, end as i128) as u64
        };
        if matches!(id, 0xB0 | 0xBA | 0x54B0 | 0x54BA) {
            match read_ebml_uint(file, payload_start, payload_end, file_length)? {
                Some(value) if value > 0 && value <= i32::MAX as u64 => {
                    if id == 0xB0 {
                        *width = value as i32;
                    } else if id == 0xBA {
                        *height = value as i32;
                    } else if id == 0x54B0 {
                        *display_width = value as i32;
                    } else {
                        *display_height = value as i32;
                    }
                }
                _ => supported = false,
            }
        } else if matches!(id, 0x54B2 | 0x54AA | 0x54BB | 0x54CC | 0x54DD) {
            match read_ebml_uint(file, payload_start, payload_end, file_length)? {
                Some(0) => {}
                _ => supported = false,
            }
        } else if id == 0x7670 {
            supported = false;
        }
        if unknown || payload_end < payload_start {
            break;
        }
        file.seek(SeekFrom::Start(payload_end))?;
    }
    file.seek(SeekFrom::Start(saved))?;
    Ok(supported)
}

// ---------------------------------------------------------------- RIFF AVI

fn probe_avi(file: &mut File, file_length: u64) -> std::io::Result<ProbeResult> {
    let mut result = ProbeResult::default();
    if file_length < 12 {
        return Ok(result);
    }
    let Some(header) = read_exact_at(file, 0, 12)? else { return Ok(result); };
    if &header[0..4] != b"RIFF" || &header[8..12] != b"AVI " {
        return Ok(result);
    }
    let riff_end = file_length.min(8u64.saturating_add(u64::from(read_u32le(&header, 4))));
    let mut width = 0i32;
    let mut height = 0i32;
    let mut position = 12u64;
    let mut guard = 0usize;
    while position + 8 <= riff_end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(chunk) = read_exact_at(file, position, 8)? else { break; };
        let id = &chunk[0..4];
        let size = u64::from(read_u32le(&chunk, 4));
        let payload_start = position + 8;
        let payload_end = riff_end.min(payload_start.saturating_add(size));
        if id == b"LIST" && payload_end >= payload_start + 4 {
            if let Some(list_type) = read_exact_at(file, payload_start, 4)? {
                if &list_type[..] == b"hdrl" {
                    read_avi_hdrl(file, payload_start + 4, payload_end, &mut width, &mut height)?;
                    if width > 0 && height > 0 {
                        break;
                    }
                }
            }
        }
        position = payload_end + (payload_end & 1);
    }
    if width <= 0 || height <= 0 {
        return Ok(result);
    }
    result.ok = true;
    result.width = width;
    result.height = height;
    result.rotation = 0;
    result.container = "riff-avi".to_owned();
    Ok(result)
}

fn read_avi_hdrl(
    file: &mut File,
    start: u64,
    end: u64,
    width: &mut i32,
    height: &mut i32,
) -> std::io::Result<()> {
    let mut position = start;
    let mut guard = 0usize;
    while position + 8 <= end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(chunk) = read_exact_at(file, position, 8)? else { return Ok(()); };
        let id = &chunk[0..4];
        let size = u64::from(read_u32le(&chunk, 4));
        let payload_start = position + 8;
        let payload_end = end.min(payload_start.saturating_add(size));
        if id == b"avih" && size >= 40 {
            let Some(buffer) = read_exact_at(file, payload_start, 40)? else { return Ok(()); };
            *width = read_u32le(&buffer, 32) as i32;
            *height = read_u32le(&buffer, 36) as i32;
            return Ok(());
        }
        position = payload_end + (payload_end & 1);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rotation_matrix_round_trips() {
        assert_eq!(rotation_from_ab(65536, 0), Some(0));
        assert_eq!(rotation_from_ab(0, -65536), Some(90));
        assert_eq!(rotation_from_ab(-65536, 0), Some(180));
        assert_eq!(rotation_from_ab(0, 65536), Some(270));
        assert!(orthogonal(65536, 0, 0, 0, 65536, 0, 0, 0, 1_073_741_824));
        assert!(!orthogonal(65536, 100, 0, 0, 65536, 0, 0, 0, 1_073_741_824));
    }
}
