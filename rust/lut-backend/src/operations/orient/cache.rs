//! 方向识别结果缓存的路径归一化、命中判定、写入淘汰与脏状态。
//! 磁盘信封仍由宿主共享的 LocalJsonCache 承担，Rust 只持有内存索引。

use super::{check_cancel, parse};
use crate::{Cancellation, ProcessingError};
use serde::Deserialize;
use serde_json::{json, Map, Value};
use std::collections::HashMap;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::UNIX_EPOCH;

const DOTNET_EPOCH_TICKS: i128 = 621_355_968_000_000_000;

struct CacheState {
    entries: HashMap<String, Value>,
    dirty: bool,
}

fn cache_map() -> &'static Mutex<HashMap<u64, CacheState>> {
    static MAP: OnceLock<Mutex<HashMap<u64, CacheState>>> = OnceLock::new();
    MAP.get_or_init(|| Mutex::new(HashMap::new()))
}

fn lock_map() -> std::sync::MutexGuard<'static, HashMap<u64, CacheState>> {
    cache_map().lock().unwrap_or_else(|error| error.into_inner())
}

fn normalize_path(path: &str) -> String {
    if path.trim().is_empty() {
        return String::new();
    }
    let trimmed = path.trim();
    match std::path::absolute(Path::new(trimmed)) {
        Ok(absolute) => absolute.to_string_lossy().into_owned(),
        Err(_) => trimmed.to_owned(),
    }
}

fn key_of(normalized: &str) -> String {
    normalized.to_lowercase()
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct HandleRequest {
    id: u64,
}

pub(crate) fn open(_payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    static NEXT_ID: AtomicU64 = AtomicU64::new(1);
    let id = NEXT_ID.fetch_add(1, Ordering::Relaxed);
    lock_map().insert(id, CacheState { entries: HashMap::new(), dirty: false });
    Ok(json!({ "id": id }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct LoadRequest {
    id: u64,
    #[serde(default)]
    entries: Vec<Value>,
}

pub(crate) fn load(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: LoadRequest = parse(payload, "orient.cache.load")?;
    let mut map = lock_map();
    let state = map.get_mut(&request.id).ok_or_else(|| ProcessingError::Failure("方向缓存会话不存在。".to_owned()))?;
    state.entries.clear();
    state.dirty = false;
    for entry in request.entries {
        let Some(object) = entry.as_object() else { continue; };
        let Some(source) = object.get("sourcePath").and_then(Value::as_str) else { continue; };
        if source.trim().is_empty() {
            continue;
        }
        let normalized = normalize_path(source);
        if normalized.is_empty() {
            continue;
        }
        state.entries.insert(key_of(&normalized), entry);
    }
    Ok(json!({ "ok": true }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct TryGetRequest {
    id: u64,
    source_path: String,
    source_length: i64,
    source_mtime_ns: i64,
    model_path: String,
    model_length: i64,
    model_mtime_ticks: i64,
    policy_version: String,
}

fn value_i64(object: &Map<String, Value>, name: &str) -> Option<i64> {
    object.get(name)?.as_i64()
}

pub(crate) fn try_get(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: TryGetRequest = parse(payload, "orient.cache.try_get")?;
    if request.source_length < 0 || request.model_length < 0 {
        return Ok(json!({ "hit": false, "entry": Value::Null }));
    }
    let normalized_source = normalize_path(&request.source_path);
    let normalized_model = normalize_path(&request.model_path);
    if normalized_source.is_empty() || normalized_model.is_empty() {
        return Ok(json!({ "hit": false, "entry": Value::Null }));
    }
    let map = lock_map();
    let Some(state) = map.get(&request.id) else {
        return Err(ProcessingError::Failure("方向缓存会话不存在。".to_owned()));
    };
    let Some(candidate) = state.entries.get(&key_of(&normalized_source)) else {
        return Ok(json!({ "hit": false, "entry": Value::Null }));
    };
    let Some(object) = candidate.as_object() else {
        return Ok(json!({ "hit": false, "entry": Value::Null }));
    };
    let candidate_model = object.get("modelPath").and_then(Value::as_str).unwrap_or("");
    let model_matches = normalize_path(candidate_model).eq_ignore_ascii_case(&normalized_model);
    let policy_matches = object.get("policyVersion").and_then(Value::as_str) == Some(request.policy_version.as_str());
    let matched = value_i64(object, "sourceLength") == Some(request.source_length)
        && value_i64(object, "sourceMtimeNanoseconds") == Some(request.source_mtime_ns)
        && model_matches
        && value_i64(object, "modelLength") == Some(request.model_length)
        && value_i64(object, "modelMtimeTicks") == Some(request.model_mtime_ticks)
        && policy_matches;
    if matched {
        Ok(json!({ "hit": true, "entry": candidate }))
    } else {
        Ok(json!({ "hit": false, "entry": Value::Null }))
    }
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PutRequest {
    id: u64,
    entry: Value,
    max_entries: usize,
}

pub(crate) fn put(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: PutRequest = parse(payload, "orient.cache.put")?;
    let Some(mut object) = request.entry.as_object().cloned() else {
        return Ok(json!({ "changed": false }));
    };
    let Some(source) = object.get("sourcePath").and_then(Value::as_str).map(str::to_owned) else {
        return Ok(json!({ "changed": false }));
    };
    if source.trim().is_empty() {
        return Ok(json!({ "changed": false }));
    }
    if object.get("orientationSource").and_then(Value::as_str) == Some("accurate_unavailable_review") {
        return Ok(json!({ "changed": false }));
    }
    let normalized_source = normalize_path(&source);
    let model = object.get("modelPath").and_then(Value::as_str).unwrap_or("").to_owned();
    let normalized_model = normalize_path(&model);
    object.insert("sourcePath".to_owned(), Value::String(normalized_source.clone()));
    object.insert("modelPath".to_owned(), Value::String(normalized_model));
    let stored = Value::Object(object);
    let key = key_of(&normalized_source);
    let mut map = lock_map();
    let state = map.get_mut(&request.id).ok_or_else(|| ProcessingError::Failure("方向缓存会话不存在。".to_owned()))?;
    if state.entries.len() >= request.max_entries && !state.entries.contains_key(&key) {
        state.entries.clear();
    }
    state.entries.insert(key, stored);
    state.dirty = true;
    Ok(json!({ "changed": true }))
}

pub(crate) fn snapshot(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: HandleRequest = parse(payload, "orient.cache.snapshot")?;
    let mut map = lock_map();
    let state = map.get_mut(&request.id).ok_or_else(|| ProcessingError::Failure("方向缓存会话不存在。".to_owned()))?;
    if !state.dirty {
        return Ok(json!({ "dirty": false, "entries": [] }));
    }
    let entries: Vec<Value> = state.entries.values().cloned().collect();
    state.dirty = false;
    Ok(json!({ "dirty": true, "entries": entries }))
}

pub(crate) fn mark_dirty(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: HandleRequest = parse(payload, "orient.cache.mark_dirty")?;
    let mut map = lock_map();
    let state = map.get_mut(&request.id).ok_or_else(|| ProcessingError::Failure("方向缓存会话不存在。".to_owned()))?;
    state.dirty = true;
    Ok(json!({ "ok": true }))
}

pub(crate) fn clear(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: HandleRequest = parse(payload, "orient.cache.clear")?;
    let mut map = lock_map();
    let state = map.get_mut(&request.id).ok_or_else(|| ProcessingError::Failure("方向缓存会话不存在。".to_owned()))?;
    state.entries.clear();
    state.dirty = false;
    Ok(json!({ "ok": true }))
}

pub(crate) fn destroy(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: HandleRequest = parse(payload, "orient.cache.destroy")?;
    lock_map().remove(&request.id);
    Ok(json!({ "ok": true }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ModelStampRequest {
    model_path: String,
}

pub(crate) fn model_stamp(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: ModelStampRequest = parse(payload, "orient.cache.model_stamp")?;
    if request.model_path.trim().is_empty() {
        return Ok(json!({ "ok": false, "fullPath": "", "length": -1, "mtimeTicks": 0 }));
    }
    let Ok(absolute) = std::path::absolute(Path::new(&request.model_path)) else {
        return Ok(json!({ "ok": false, "fullPath": "", "length": -1, "mtimeTicks": 0 }));
    };
    let full_path = absolute.to_string_lossy().into_owned();
    let Ok(metadata) = std::fs::metadata(&absolute) else {
        return Ok(json!({ "ok": false, "fullPath": full_path, "length": -1, "mtimeTicks": 0 }));
    };
    if !metadata.is_file() {
        return Ok(json!({ "ok": false, "fullPath": full_path, "length": -1, "mtimeTicks": 0 }));
    }
    let length = metadata.len() as i64;
    let Ok(modified) = metadata.modified() else {
        return Ok(json!({ "ok": false, "fullPath": full_path, "length": -1, "mtimeTicks": 0 }));
    };
    let Ok(duration) = modified.duration_since(UNIX_EPOCH) else {
        return Ok(json!({ "ok": false, "fullPath": full_path, "length": -1, "mtimeTicks": 0 }));
    };
    let ticks = (DOTNET_EPOCH_TICKS + duration.as_nanos() as i128 / 100) as i64;
    Ok(json!({ "ok": true, "fullPath": full_path, "length": length, "mtimeTicks": ticks }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_parent_segments_like_full_path() {
        let normalized = normalize_path("  C:\\sub\\..\\clip.mp4  ");
        assert!(normalized.eq_ignore_ascii_case("C:\\clip.mp4"), "{normalized}");
        assert_eq!(normalize_path("   "), "");
    }
}
