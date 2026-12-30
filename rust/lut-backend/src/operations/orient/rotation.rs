//! ISO BMFF 首个视频轨 tkhd 显示矩阵定位、原位改写与前后摘要计算。

use super::parse;
use super::probe::{orthogonal, rotation_from_ab};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::fs::{File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::Path;

const MATRIX_LENGTH: usize = 36;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub(crate) struct RotationEdit {
    matrix_offset: i64,
    original_rotation: i32,
    target_rotation: i32,
    #[serde(with = "super::base64_bytes")]
    original_matrix: Vec<u8>,
    #[serde(with = "super::base64_bytes")]
    target_matrix: Vec<u8>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrepareRequest {
    path: String,
    target_rotation: i32,
}
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrepareExactRequest {
    path: String,
    #[serde(with = "super::base64_bytes")]
    target_matrix: Vec<u8>,
}
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PathRequest {
    path: String,
}
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct IdentitiesRequest {
    path: String,
    matrix_offset: i64,
    #[serde(with = "super::base64_bytes")]
    target_matrix: Vec<u8>,
}
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ApplyRequest {
    path: String,
    edit: RotationEdit,
}

#[derive(Debug, Clone, Copy)]
struct BoxInfo {
    end: u64,
    payload: u64,
    typ: [u8; 4],
}

fn read_box(file: &mut File, position: u64, limit: u64) -> std::io::Result<Option<BoxInfo>> {
    if position.checked_add(8).is_none_or(|end| end > limit) {
        return Ok(None);
    }
    let mut header = [0u8; 16];
    file.seek(SeekFrom::Start(position))?;
    if let Err(error) = file.read_exact(&mut header[..8]) {
        if error.kind() == std::io::ErrorKind::UnexpectedEof {
            return Ok(None);
        }
        return Err(error);
    }
    let size32 = u32::from_be_bytes([header[0], header[1], header[2], header[3]]);
    let typ = [header[4], header[5], header[6], header[7]];
    let mut header_size = 8u64;
    let size: u64;
    if size32 == 1 {
        if position.checked_add(16).is_none_or(|end| end > limit) {
            return Ok(None);
        }
        file.seek(SeekFrom::Start(position + 8))?;
        if let Err(error) = file.read_exact(&mut header[8..16]) {
            if error.kind() == std::io::ErrorKind::UnexpectedEof {
                return Ok(None);
            }
            return Err(error);
        }
        let large = u64::from_be_bytes(header[8..16].try_into().unwrap());
        if large > i64::MAX as u64 {
            return Ok(None);
        }
        size = large;
        header_size = 16;
    } else {
        size = if size32 == 0 { limit - position } else { u64::from(size32) };
    }
    if size < header_size || position.checked_add(size).is_none_or(|end| end > limit) {
        return Ok(None);
    }
    Ok(Some(BoxInfo { end: position + size, payload: position + header_size, typ }))
}

fn read_rotation_from_matrix(matrix: &[u8]) -> Option<i32> {
    if matrix.len() < 36 {
        return None;
    }
    let read_i32 = |offset: usize| i32::from_be_bytes(matrix[offset..offset + 4].try_into().unwrap());
    let a = read_i32(0);
    let b = read_i32(4);
    let u = read_i32(8);
    let c = read_i32(12);
    let d = read_i32(16);
    let v = read_i32(20);
    let w = read_i32(32);
    if a == 0 && b == 0 {
        return None;
    }
    if !orthogonal(a, b, u, c, d, v, 0, 0, w) {
        return None;
    }
    rotation_from_ab(a, b)
}

fn build_matrix(original: &[u8], rotation: i32) -> Option<Vec<u8>> {
    let (a, b, c, d): (i32, i32, i32, i32) = match rotation {
        0 => (65536, 0, 0, 65536),
        90 => (0, -65536, 65536, 0),
        180 => (-65536, 0, 0, -65536),
        270 => (0, 65536, -65536, 0),
        _ => return None,
    };
    let mut result = original.to_vec();
    if result.len() < 36 {
        return None;
    }
    result[0..4].copy_from_slice(&a.to_be_bytes());
    result[4..8].copy_from_slice(&b.to_be_bytes());
    result[12..16].copy_from_slice(&c.to_be_bytes());
    result[16..20].copy_from_slice(&d.to_be_bytes());
    Some(result)
}

fn find_video_matrix(file: &mut File) -> std::io::Result<Option<(u64, i32, [u8; 36])>> {
    let length = file.metadata()?.len();
    let mut position = 0u64;
    while position < length {
        let Some(box_info) = read_box(file, position, length)? else { return Ok(None); };
        if &box_info.typ == b"moov" {
            let mut child = box_info.payload;
            while child < box_info.end {
                let Some(trak) = read_box(file, child, box_info.end)? else { return Ok(None); };
                if &trak.typ == b"trak" {
                    if let Some(found) = read_video_track(file, trak)? {
                        return Ok(Some(found));
                    }
                }
                child = trak.end;
            }
            return Ok(None);
        }
        position = box_info.end;
    }
    Ok(None)
}

fn read_video_track(file: &mut File, trak: BoxInfo) -> std::io::Result<Option<(u64, i32, [u8; 36])>> {
    let mut tkhd = None;
    let mut handler = [0u8; 4];
    let mut has_handler = false;
    let mut position = trak.payload;
    while position < trak.end {
        let Some(child) = read_box(file, position, trak.end)? else { return Ok(None); };
        if &child.typ == b"tkhd" {
            tkhd = Some(child);
        } else if &child.typ == b"mdia" {
            let mut nested = child.payload;
            while nested < child.end {
                let Some(mdia_child) = read_box(file, nested, child.end)? else { return Ok(None); };
                if &mdia_child.typ == b"hdlr" {
                    if mdia_child.payload + 12 > mdia_child.end {
                        return Ok(None);
                    }
                    let mut buffer = [0u8; 4];
                    file.seek(SeekFrom::Start(mdia_child.payload + 8))?;
                    file.read_exact(&mut buffer)?;
                    handler = buffer;
                    has_handler = true;
                }
                nested = mdia_child.end;
            }
        }
        position = child.end;
    }
    let Some(box_info) = tkhd else { return Ok(None); };
    if !has_handler || &handler != b"vide" {
        return Ok(None);
    }
    let payload_len = (box_info.end - box_info.payload) as usize;
    let mut payload = vec![0u8; payload_len];
    file.seek(SeekFrom::Start(box_info.payload))?;
    if let Err(error) = file.read_exact(&mut payload) {
        if error.kind() == std::io::ErrorKind::UnexpectedEof {
            return Ok(None);
        }
        return Err(error);
    }
    if payload.len() < 84 {
        return Ok(None);
    }
    let version = payload[0];
    if version != 0 && version != 1 {
        return Ok(None);
    }
    let relative = if version == 1 { 52usize } else { 40usize };
    if relative + MATRIX_LENGTH > payload.len() {
        return Ok(None);
    }
    let mut matrix = [0u8; 36];
    matrix.copy_from_slice(&payload[relative..relative + MATRIX_LENGTH]);
    let Some(rotation) = read_rotation_from_matrix(&matrix) else {
        return Ok(None);
    };
    Ok(Some((box_info.payload + relative as u64, rotation, matrix)))
}

pub(crate) fn prepare(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: PrepareRequest = parse(payload, "orient.rotation.prepare")?;
    if !matches!(request.target_rotation, 0 | 90 | 180 | 270) || !Path::new(&request.path).exists() {
        return Ok(json!({ "edit": Value::Null }));
    }
    let edit = prepare_impl(&request.path, request.target_rotation).unwrap_or(None);
    Ok(json!({ "edit": edit }))
}

fn prepare_impl(path: &str, target_rotation: i32) -> std::io::Result<Option<RotationEdit>> {
    let mut file = File::open(path)?;
    let Some((matrix_offset, original_rotation, original_matrix)) = find_video_matrix(&mut file)? else {
        return Ok(None);
    };
    let Some(target_matrix) = build_matrix(&original_matrix, target_rotation) else {
        return Ok(None);
    };
    let Some(actual_target_rotation) = read_rotation_from_matrix(&target_matrix) else {
        return Ok(None);
    };
    Ok(Some(RotationEdit {
        matrix_offset: matrix_offset as i64,
        original_rotation,
        target_rotation: actual_target_rotation,
        original_matrix: original_matrix.to_vec(),
        target_matrix,
    }))
}

pub(crate) fn prepare_exact(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: PrepareExactRequest = parse(payload, "orient.rotation.prepare_exact")?;
    if request.target_matrix.len() != MATRIX_LENGTH || !Path::new(&request.path).exists() {
        return Ok(json!({ "edit": Value::Null }));
    }
    let edit = prepare_exact_impl(&request.path, &request.target_matrix).unwrap_or(None);
    Ok(json!({ "edit": edit }))
}

fn prepare_exact_impl(path: &str, target_matrix: &[u8]) -> std::io::Result<Option<RotationEdit>> {
    let mut file = File::open(path)?;
    let Some((matrix_offset, original_rotation, original_matrix)) = find_video_matrix(&mut file)? else {
        return Ok(None);
    };
    let Some(target_rotation) = read_rotation_from_matrix(target_matrix) else {
        return Ok(None);
    };
    Ok(Some(RotationEdit {
        matrix_offset: matrix_offset as i64,
        original_rotation,
        target_rotation,
        original_matrix: original_matrix.to_vec(),
        target_matrix: target_matrix.to_vec(),
    }))
}

pub(crate) fn read(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: PathRequest = parse(payload, "orient.rotation.read")?;
    let rotation = match File::open(&request.path) {
        Ok(mut file) => find_video_matrix(&mut file).ok().flatten().map(|(_, rotation, _)| rotation),
        Err(_) => None,
    };
    match rotation {
        Some(rotation) => Ok(json!({ "ok": true, "rotation": rotation })),
        None => Ok(json!({ "ok": false, "rotation": 0 })),
    }
}

fn hex_lower(bytes: &[u8; 32]) -> String {
    let mut output = String::with_capacity(64);
    for byte in bytes {
        output.push_str(&format!("{byte:02x}"));
    }
    output
}

pub(crate) fn identities(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: IdentitiesRequest = parse(payload, "orient.rotation.identities")?;
    if request.target_matrix.len() != MATRIX_LENGTH {
        return Err(ProcessingError::Failure("旋转目标矩阵长度无效。".to_owned()));
    }
    let mut file = File::open(&request.path).map_err(|error| ProcessingError::Failure(error.to_string()))?;
    let mut before = Sha256::new();
    let mut after = Sha256::new();
    let mut buffer = vec![0u8; 1024 * 1024];
    let mut position: i64 = 0;
    let mut patched = Vec::new();
    loop {
        let read = file.read(&mut buffer).map_err(|error| ProcessingError::Failure(error.to_string()))?;
        if read == 0 {
            break;
        }
        before.update(&buffer[..read]);
        let chunk_end = position + read as i64;
        let overlap_start = position.max(request.matrix_offset);
        let overlap_end = chunk_end.min(request.matrix_offset.saturating_add(MATRIX_LENGTH as i64));
        if request.matrix_offset >= 0 && overlap_start < overlap_end {
            patched.clear();
            patched.extend_from_slice(&buffer[..read]);
            let mut absolute = overlap_start;
            while absolute < overlap_end {
                let target_index = (absolute - request.matrix_offset) as usize;
                let chunk_index = (absolute - position) as usize;
                if target_index < request.target_matrix.len() && chunk_index < patched.len() {
                    patched[chunk_index] = request.target_matrix[target_index];
                }
                absolute += 1;
            }
            after.update(&patched);
        } else {
            after.update(&buffer[..read]);
        }
        position = chunk_end;
    }
    let before_digest: [u8; 32] = before.finalize().into();
    let after_digest: [u8; 32] = after.finalize().into();
    Ok(json!({
        "before": { "length": position, "sha256": hex_lower(&before_digest) },
        "after": { "length": position, "sha256": hex_lower(&after_digest) },
    }))
}

fn restore_matrix(file: &mut File, edit: &RotationEdit) -> std::io::Result<()> {
    file.seek(SeekFrom::Start(edit.matrix_offset as u64))?;
    file.write_all(&edit.original_matrix)?;
    file.sync_all()
}

pub(crate) fn apply(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: ApplyRequest = parse(payload, "orient.rotation.apply")?;
    let edit = request.edit;
    if edit.original_matrix.len() != MATRIX_LENGTH || edit.target_matrix.len() != MATRIX_LENGTH {
        return Err(ProcessingError::Failure("旋转矩阵长度无效。".to_owned()));
    }
    let mut file = OpenOptions::new()
        .read(true)
        .write(true)
        .open(&request.path)
        .map_err(|error| ProcessingError::Failure(error.to_string()))?;
    let mut current = [0u8; MATRIX_LENGTH];
    let offset = u64::try_from(edit.matrix_offset)
        .map_err(|_| ProcessingError::Failure("旋转矩阵偏移无效。".to_owned()))?;
    file.seek(SeekFrom::Start(offset))
        .and_then(|_| file.read_exact(&mut current))
        .map_err(|error| ProcessingError::Failure(error.to_string()))?;
    if current.as_slice() != edit.original_matrix.as_slice() {
        return Err(ProcessingError::Failure("旋转矩阵在写入前已变化，拒绝覆盖。".to_owned()));
    }
    if let Err(write_error) = file
        .seek(SeekFrom::Start(offset))
        .and_then(|_| file.write_all(&edit.target_matrix))
        .and_then(|_| file.sync_all())
    {
        return match restore_matrix(&mut file, &edit) {
            Ok(()) => Err(ProcessingError::Failure(write_error.to_string())),
            Err(_) => Err(ProcessingError::Failure("旋转矩阵写入失败且恢复原标记失败。".to_owned())),
        };
    }
    file.seek(SeekFrom::Start(0))
        .map_err(|error| ProcessingError::Failure(error.to_string()))?;
    let verified = match find_video_matrix(&mut file) {
        Ok(Some((_, rotation, _))) => Some(rotation),
        Ok(None) => None,
        Err(_) => None,
    };
    if verified != Some(edit.target_rotation) {
        file.seek(SeekFrom::Start(offset))
            .and_then(|_| file.write_all(&edit.original_matrix))
            .and_then(|_| file.sync_all())
            .map_err(|error| ProcessingError::Failure(error.to_string()))?;
        return Err(ProcessingError::Failure(
            "旋转标记写入后复核角度不一致，已恢复原标记。".to_owned(),
        ));
    }
    Ok(json!({ "ok": true }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn builds_and_reads_all_right_angle_matrices() {
        let mut original = [0u8; 36];
        original[32..36].copy_from_slice(&1_073_741_824i32.to_be_bytes());
        for rotation in [0, 90, 180, 270] {
            let target = build_matrix(&original, rotation).unwrap();
            assert_eq!(read_rotation_from_matrix(&target), Some(rotation));
        }
        assert!(build_matrix(&original, 45).is_none());
    }
}
