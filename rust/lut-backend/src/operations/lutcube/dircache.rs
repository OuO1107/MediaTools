use super::*;
use serde_json::{Map, Value, json};
use std::fs;
use std::io::{Read, Write};
use std::time::{SystemTime, UNIX_EPOCH};

const SCHEMA_VERSION: i64 = 1;
const MAX_BYTES: u64 = 64 * 1024 * 1024;
const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;

fn normalize_root(root: &str) -> String {
    if root.trim().is_empty() {
        return String::new();
    }
    let trimmed = root.trim();
    let full = full_path(trimmed);
    // 模拟 Path.TrimEndingDirectorySeparator：保留盘符根/UNC 根，其余去掉尾部一个分隔符。
    let bytes = full.as_bytes();
    if bytes.len() > 3 {
        let last = *bytes.last().unwrap();
        if last == b'\\' || last == b'/' {
            // 盘符根 C:\ 保留；UNC 根 \\server\share\ 保留。
            let is_drive_root = bytes.len() == 3 && bytes[1] == b':';
            if !is_drive_root {
                return full[..full.len() - 1].to_string();
            }
        }
    }
    full
}

fn ticks_from_system_time(t: SystemTime) -> i64 {
    match t.duration_since(UNIX_EPOCH) {
        Ok(d) => UNIX_EPOCH_TICKS + (d.as_nanos() / 100) as i64,
        Err(e) => UNIX_EPOCH_TICKS - (e.duration().as_nanos() / 100) as i64,
    }
}

fn get_ci<'a>(o: &'a Map<String, Value>, key: &str) -> Option<&'a Value> {
    if let Some(v) = o.get(key) {
        return Some(v);
    }
    for (k, v) in o {
        if k.eq_ignore_ascii_case(key) {
            return Some(v);
        }
    }
    None
}

pub(crate) fn op_normalize_root(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let root = opt_str(p, "rootPath").unwrap_or("");
        Ok(json!({"normalized": normalize_root(root)}))
    })())
}

pub(crate) fn op_try_stat(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let path = req_str(p, "filePath")?;
        let mut ok = false;
        let mut len = -1i64;
        let mut ticks = 0i64;
        if let Ok(meta) = fs::metadata(path) {
            if meta.is_file() {
                if let Ok(modified) = meta.modified() {
                    ok = true;
                    len = meta.len() as i64;
                    ticks = ticks_from_system_time(modified);
                }
            }
        }
        Ok(json!({"ok": ok, "fileLength": len, "lastWriteTimeUtcTicks": ticks}))
    })())
}

pub(crate) fn op_matches_file(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let entry_len = req_i64(p, "entryFileLength")?;
        let entry_ticks = req_i64(p, "entryLastWriteTimeUtcTicks")?;
        let file_len = req_i64(p, "fileLength")?;
        let ticks = req_i64(p, "lastWriteTimeUtcTicks")?;
        let matches = entry_len >= 0 && entry_len == file_len && entry_ticks == ticks;
        Ok(json!({"matches": matches}))
    })())
}

struct Envelope {
    root_path: String,
    entries: Vec<Value>,
}

fn parse_entries(v: Option<&Value>) -> Option<Vec<Value>> {
    match v {
        None | Some(Value::Null) => Some(Vec::new()),
        Some(Value::Array(arr)) => {
            let mut out = Vec::with_capacity(arr.len());
            for item in arr {
                let o = item.as_object()?;
                let path = match get_ci(o, "Path") {
                    Some(Value::String(s)) => s.clone(),
                    Some(Value::Null) | None => String::new(),
                    _ => return None,
                };
                let file_len = get_ci(o, "FileLength").and_then(Value::as_i64).unwrap_or(0);
                let ticks = get_ci(o, "LastWriteTimeUtcTicks").and_then(Value::as_i64).unwrap_or(0);
                let grid = get_ci(o, "GridSize").and_then(Value::as_i64).unwrap_or(0);
                out.push(json!({
                    "path": path,
                    "fileLength": file_len,
                    "lastWriteTimeUtcTicks": ticks,
                    "gridSize": grid,
                }));
            }
            Some(out)
        }
        _ => None,
    }
}

fn read_envelope(cache_path: &str) -> Option<Envelope> {
    let meta = fs::metadata(cache_path).ok()?;
    if !meta.is_file() {
        return None;
    }
    let len = meta.len();
    if len == 0 || len > MAX_BYTES {
        return None;
    }
    let mut file = fs::File::open(cache_path).ok()?;
    let mut bytes = Vec::with_capacity(len as usize);
    file.read_to_end(&mut bytes).ok()?;
    let value: Value = serde_json::from_slice(&bytes).ok()?;
    let root = value.as_object()?;
    let schema = get_ci(root, "SchemaVersion")?.as_i64()?;
    if schema != SCHEMA_VERSION {
        return None;
    }
    // SavedAt 必须可反序列化为 DateTimeOffset（字符串）。
    let saved = get_ci(root, "SavedAt")?;
    if !saved.is_string() {
        return None;
    }
    let payload = get_ci(root, "Payload")?;
    let payload_obj = payload.as_object()?;
    let payload_root = match get_ci(payload_obj, "RootPath") {
        Some(Value::String(s)) => s.clone(),
        Some(Value::Null) | None => String::new(),
        _ => return None,
    };
    let entries = parse_entries(get_ci(payload_obj, "Entries"))?;
    Some(Envelope { root_path: payload_root, entries })
}

pub(crate) fn op_load(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let cache_path = req_str(p, "cachePath")?;
        let root_path = opt_str(p, "rootPath").unwrap_or("");
        let normalized = normalize_root(root_path);
        if normalized.is_empty() {
            return Ok(json!({"entries": []}));
        }
        let Some(env) = read_envelope(cache_path) else {
            return Ok(json!({"entries": []}));
        };
        if !eq_ignore_case(&normalize_root(&env.root_path), &normalized) {
            return Ok(json!({"entries": []}));
        }
        Ok(json!({"entries": env.entries}))
    })())
}

pub(crate) fn op_save(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let cache_path = req_str(p, "cachePath")?;
        let root_path = opt_str(p, "rootPath").unwrap_or("");
        let saved_at = req_str(p, "savedAt")?;
        let normalized = normalize_root(root_path);
        if normalized.is_empty() {
            return Ok(json!({"saved": false}));
        }
        let mut entries = Vec::new();
        if let Some(arr) = p.get("entries").and_then(Value::as_array) {
            for item in arr {
                let o = match item.as_object() {
                    Some(o) => o,
                    None => return Ok(json!({"saved": false})),
                };
                let path = o.get("path").and_then(Value::as_str).unwrap_or("");
                let len = o.get("fileLength").and_then(Value::as_i64).unwrap_or(0);
                let ticks = o.get("lastWriteTimeUtcTicks").and_then(Value::as_i64).unwrap_or(0);
                let grid = o.get("gridSize").and_then(Value::as_i64).unwrap_or(0);
                entries.push(json!({
                    "Path": path,
                    "FileLength": len,
                    "LastWriteTimeUtcTicks": ticks,
                    "GridSize": grid,
                }));
            }
        }
        let envelope = json!({
            "SchemaVersion": SCHEMA_VERSION,
            "SavedAt": saved_at,
            "Payload": {
                "RootPath": normalized,
                "ScannedAt": saved_at,
                "Entries": entries,
            }
        });
        let bytes = match serde_json::to_vec(&envelope) {
            Ok(b) => b,
            Err(_) => return Ok(json!({"saved": false})),
        };
        let temp = format!("{cache_path}.{}.tmp", new_guid_n());
        let write_result = (|| -> std::io::Result<()> {
            if let Some(parent) = std::path::Path::new(cache_path).parent() {
                if !parent.as_os_str().is_empty() {
                    fs::create_dir_all(parent)?;
                }
            }
            let mut f = fs::OpenOptions::new().write(true).create_new(true).open(&temp)?;
            f.write_all(&bytes)?;
            f.sync_all()?;
            drop(f);
            fs::rename(&temp, cache_path)?;
            Ok(())
        })();
        if write_result.is_err() {
            let _ = fs::remove_file(&temp);
            return Ok(json!({"saved": false}));
        }
        Ok(json!({"saved": true}))
    })())
}

pub(crate) fn op_clear(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let cache_path = req_str(p, "cachePath")?;
        let _ = fs::remove_file(cache_path);
        Ok(json!({"cleared": true}))
    })())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalize_root_strips_trailing_separator() {
        assert_eq!(normalize_root(""), "");
        assert_eq!(normalize_root("   "), "");
        let normalized = normalize_root(r"D:\muse\demo\");
        assert_eq!(normalized, r"D:\muse\demo");
    }
}
