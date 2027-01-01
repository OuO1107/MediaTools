use crate::{Cancellation, Handler, ProcessingError};
use serde_json::{json, Value};
use std::fs;

pub(crate) mod cache;
pub(crate) mod convert;
pub(crate) mod discovery;
pub(crate) mod jsonutil;
pub(crate) mod timeline;
pub(crate) mod xml;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("resolve.timeline.projectfps", op_project_fps),
    ("resolve.timeline.isemptytrack", op_is_empty_track),
    ("resolve.timeline.parse", op_parse_timeline),
    ("resolve.discovery.scan", op_discovery_scan),
    ("resolve.cache.normalizeroot", op_normalize_root),
    ("resolve.cache.normalizekey", op_normalize_key),
    ("resolve.cache.trystat", op_try_stat),
    ("resolve.cache.matchesfile", op_matches_file),
    ("resolve.cache.capturestamps", op_capture_stamps),
    ("resolve.cache.dirsunchanged", op_dirs_unchanged),
    ("resolve.cache.buildsegments", op_build_segments),
    ("resolve.cache.buildentry", op_build_entry),
    ("resolve.converter.export", convert::op_export),
    ("resolve.patcher.patch", xml::op_patch),
    ("resolve.conversion.run", convert::op_run_conversion),
];

pub(crate) fn timeline_markers(path: &str) -> (usize, usize) {
    discovery::timeline_markers(path)
}

pub(crate) fn isolated_root() -> Option<String> {
    std::env::var("MEDIATOOLS_TEST_ROOT")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .map(|s| {
            let full = jsonutil::full_path(&s);
            jsonutil::trim_end_sep(&full)
        })
}

pub(crate) fn is_within_test_root(full: &str) -> bool {
    let Some(root) = isolated_root() else { return false };
    let lower_root = root.to_ascii_lowercase();
    let lower_full = full.to_ascii_lowercase();
    let prefix = format!("{}\\", lower_root);
    if !lower_full.starts_with(&prefix) {
        return false;
    }
    // Check every existing path prefix from root down for reparse points.
    let comps: Vec<&str> = full.split('\\').collect();
    let root_comps: Vec<&str> = root.split('\\').collect();
    let mut cur = String::new();
    for (idx, comp) in comps.iter().enumerate() {
        if idx == 0 {
            cur.push_str(comp);
        } else {
            cur.push('\\');
            cur.push_str(comp);
        }
        if idx + 1 < root_comps.len() {
            continue;
        }
        let p = std::path::Path::new(&cur);
        if p.exists() {
            #[cfg(windows)]
            {
                use std::os::windows::fs::MetadataExt;
                if let Ok(meta) = fs::metadata(p) {
                    if (meta.file_attributes() & 0x400) != 0 {
                        return false;
                    }
                }
            }
        }
    }
    true
}

pub(crate) fn test_path(path: &str, kind: &str) -> Result<String, String> {
    let full_qualified = jsonutil::is_full_path(path);
    if !full_qualified
        || matches!(path.as_bytes().first(), Some(b'\\' | b'/'))
        || path[2.min(path.len())..].contains(':')
    {
        return Err(format!("隔离{}必须使用本地文件路径。", kind));
    }
    let full = jsonutil::full_path(path);
    if !is_within_test_root(&full) {
        return Err(format!("隔离{}路径越出 TestRoot 或包含链接，已停止转换。", kind));
    }
    Ok(full)
}

pub(crate) fn check_output(path: &str, suffix: Option<&str>) -> Result<(), String> {
    let Some(root) = isolated_root() else { return Ok(()) };
    let root = jsonutil::path_combine(&root, "TimelineOutput");
    let full = jsonutil::trim_end_sep(&test_path(path, "输出")?);
    let root_ok = suffix.is_none() && full.eq_ignore_ascii_case(&root);
    let prefix = format!("{}\\", root);
    let under = full.to_ascii_lowercase().starts_with(&prefix.to_ascii_lowercase());
    let suffix_ok = suffix
        .map(|s| full.to_ascii_lowercase().ends_with(&s.to_ascii_lowercase()))
        .unwrap_or(true);
    if root_ok || (under && suffix_ok) {
        Ok(())
    } else {
        Err("隔离转换只能在 TestRoot 的 TimelineOutput 目录写入指定类型的产物。".into())
    }
}

pub(crate) fn check_media(path: &str) -> Result<String, String> {
    if !jsonutil::has_media_extension(path) {
        return Err("隔离转换只接受支持的音视频文件引用。".into());
    }
    let full = test_path(path, "媒体")?;
    if !std::path::Path::new(&full).is_file() {
        return Err("草稿引用的隔离媒体不存在，请检查测试样本。".into());
    }
    Ok(full)
}

pub(crate) fn percent_decode(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out: Vec<u8> = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let (Some(h), Some(l)) = (hexval(bytes[i + 1]), hexval(bytes[i + 2])) {
                out.push((h << 4) | l);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8(out).unwrap_or_else(|_| s.to_string())
}

fn hexval(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

pub(crate) fn percent_encode_uri_part(part: &str) -> String {
    let mut out = String::new();
    for &b in part.as_bytes() {
        let ch = b as char;
        if b.is_ascii_alphanumeric() || matches!(ch, '-' | '_' | '.' | '~' | '!' | '\'' | '(' | ')' | '*') {
            out.push(ch);
        } else {
            out.push('%');
            out.push_str(&format!("{:02X}", b));
        }
    }
    out
}

pub(crate) fn is_rooted_path(path: &str) -> bool {
    let b = path.as_bytes();
    (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/'))
        || b.first() == Some(&b'\\')
        || b.first() == Some(&b'/')
}

pub(crate) fn normalize_path(path: &str, draft_dir: &str) -> Result<Option<String>, String> {
    if path.trim().is_empty() {
        return Ok(None);
    }
    let mut p = path.trim().to_string();
    if isolated_root().is_some() {
        if p.to_ascii_lowercase().starts_with("file:") {
            let rest = &p[5..];
            let rest = rest.strip_prefix("//").unwrap_or(rest);
            let (host, path_part) = if let Some(idx) = rest.find('/') {
                (&rest[..idx], &rest[idx..])
            } else {
                (rest, "")
            };
            if !host.is_empty() && !host.eq_ignore_ascii_case("localhost") {
                return Err("隔离媒体引用不是本地文件。".into());
            }
            if p.contains('?') || p.contains('#') {
                return Err("隔离媒体引用不是本地文件。".into());
            }
            let decoded = percent_decode(path_part);
            let decoded = strip_drive_slash(&decoded);
            p = decoded;
        } else if !is_rooted_path(&p) {
            p = jsonutil::path_combine(draft_dir, &p);
        }
        let full = check_media(&p)?;
        return Ok(Some(full));
    }
    if p.starts_with("file://") {
        let rest = &p[7..];
        let rest = rest.strip_prefix("localhost").unwrap_or(rest);
        let rest = if rest.starts_with('/') { rest } else { &p[7..] };
        let decoded = percent_decode(rest);
        let decoded = strip_drive_slash(&decoded).replace('/', "\\");
        return Ok(Some(decoded));
    }
    if p.starts_with("http://") || p.starts_with("https://") {
        return Ok(Some(p));
    }
    if p == "~" || p.starts_with("~/") || p.starts_with("~\\") {
        if let Ok(profile) = std::env::var("USERPROFILE") {
            p = format!("{}{}", profile, &p[1..]);
        }
    }
    p = expand_env_vars(&p);
    if is_rooted_path(&p) {
        Ok(Some(p))
    } else {
        Ok(Some(jsonutil::path_combine(draft_dir, &p)))
    }
}

fn strip_drive_slash(decoded: &str) -> String {
    let b = decoded.as_bytes();
    if b.len() >= 3 && b[0] == b'/' && b[1].is_ascii_alphabetic() && b[2] == b':' {
        decoded[1..].to_string()
    } else {
        decoded.to_string()
    }
}

fn expand_env_vars(input: &str) -> String {
    let mut out = String::new();
    let chars: Vec<char> = input.chars().collect();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '$' {
            if i + 1 < chars.len() {
                if chars[i + 1] == '{' {
                    if let Some(end) = chars[i + 2..].iter().position(|c| *c == '}') {
                        let name: String = chars[i + 2..i + 2 + end].iter().collect();
                        if let Ok(v) = std::env::var(&name) {
                            out.push_str(&v);
                        } else {
                            out.extend(&chars[i..i + 3 + end]);
                        }
                        i += 3 + end;
                        continue;
                    }
                } else if chars[i + 1].is_alphanumeric() || chars[i + 1] == '_' {
                    let mut j = i + 1;
                    while j < chars.len() && (chars[j].is_alphanumeric() || chars[j] == '_') {
                        j += 1;
                    }
                    let name: String = chars[i + 1..j].iter().collect();
                    if let Ok(v) = std::env::var(&name) {
                        out.push_str(&v);
                    } else {
                        out.extend(&chars[i..j]);
                    }
                    i = j;
                    continue;
                }
            }
        }
        out.push(chars[i]);
        i += 1;
    }
    // Windows %VAR% style expansion omitted; Sysnative env vars are common.
    expand_percent_env(&out)
}

fn expand_percent_env(input: &str) -> String {
    let mut out = String::new();
    let mut rest = input;
    while let Some(start) = rest.find('%') {
        out.push_str(&rest[..start]);
        if let Some(end_rel) = rest[start + 1..].find('%') {
            let name = &rest[start + 1..start + 1 + end_rel];
            if let Ok(v) = std::env::var(name) {
                out.push_str(&v);
            } else {
                out.push('%');
                out.push_str(name);
                out.push('%');
            }
            rest = &rest[start + 1 + end_rel + 1..];
        } else {
            out.push_str(&rest[start..]);
            rest = "";
        }
    }
    out.push_str(rest);
    out
}

fn payload_str(payload: &Value, key: &str) -> Result<String, ProcessingError> {
    payload
        .get(key)
        .and_then(|v| v.as_str())
        .map(str::to_string)
        .ok_or_else(|| ProcessingError::Failure(format!("缺少字符串参数 {key}。")))
}

fn op_project_fps(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let root: Value = serde_json::from_str(&payload_str(&payload, "rootJson")?)
        .map_err(|e| ProcessingError::Failure(format!("JSON 解析失败：{e}")))?;
    Ok(json!({ "fps": jsonutil::project_fps(&root) }))
}

fn op_is_empty_track(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let track: Value = serde_json::from_str(&payload_str(&payload, "trackJson")?)
        .map_err(|e| ProcessingError::Failure(format!("JSON 解析失败：{e}")))?;
    Ok(json!({ "result": timeline::is_empty_track(&track) }))
}

fn op_parse_timeline(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let root: Value = serde_json::from_str(&payload_str(&payload, "rootJson")?)
        .map_err(|e| ProcessingError::Failure(format!("JSON 解析失败：{e}")))?;
    let path = payload.get("path").and_then(|v| v.as_str());
    let timeline = timeline::parse_timeline(&root, path, cancel)?;
    Ok(json!({ "timeline": timeline }))
}

fn op_discovery_scan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let root = payload_str(&payload, "root")?;
    let refresh = payload.get("refresh").and_then(|v| v.as_bool()).unwrap_or(false);
    discovery::scan(&root, refresh)
}

fn op_normalize_root(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let root = payload_str(&payload, "root")?;
    Ok(json!({ "value": cache::normalize_root(&root) }))
}

fn op_normalize_key(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let roots: Vec<String> = payload
        .get("roots")
        .and_then(|v| v.as_array())
        .map(|arr| arr.iter().filter_map(|v| v.as_str().map(str::to_string)).collect())
        .unwrap_or_default();
    let refs: Vec<&str> = roots.iter().map(|s| s.as_str()).collect();
    Ok(json!({ "value": cache::normalize_roots_key(&refs) }))
}

fn op_try_stat(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let path = payload_str(&payload, "path")?;
    let (ok, len, ticks) = cache::try_stat(&path);
    Ok(json!({ "ok": ok, "fileLength": len, "lastWriteTimeUtcTicks": ticks }))
}

fn op_matches_file(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let entry_len = payload.get("entryFileLength").and_then(|v| v.as_i64()).unwrap_or(-1);
    let entry_ticks = payload.get("entryTicks").and_then(|v| v.as_i64()).unwrap_or(0);
    let file_len = payload.get("fileLength").and_then(|v| v.as_i64()).unwrap_or(-1);
    let ticks = payload.get("ticks").and_then(|v| v.as_i64()).unwrap_or(0);
    Ok(json!({ "result": entry_len >= 0 && entry_len == file_len && entry_ticks == ticks }))
}

fn op_capture_stamps(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let roots: Vec<String> = payload
        .get("roots")
        .and_then(|v| v.as_array())
        .map(|arr| arr.iter().filter_map(|v| v.as_str().map(str::to_string)).collect())
        .unwrap_or_default();
    Ok(json!({ "stamps": cache::capture_stamps(&roots) }))
}

fn op_dirs_unchanged(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let roots: Vec<String> = payload
        .get("roots")
        .and_then(|v| v.as_array())
        .map(|arr| arr.iter().filter_map(|v| v.as_str().map(str::to_string)).collect())
        .unwrap_or_default();
    let scanned = payload.get("scannedAtTicks").and_then(|v| v.as_i64()).unwrap_or(0);
    let stamps = payload.get("stamps").and_then(|v| v.as_array()).cloned();
    Ok(json!({ "result": cache::dirs_unchanged(&roots, scanned, stamps.as_ref()) }))
}

fn op_build_segments(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let timeline = payload.get("timeline").cloned().unwrap_or(Value::Null);
    Ok(json!({ "segments": cache::build_segments(&timeline) }))
}

fn op_build_entry(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    cache::build_entry(&payload).map(|entry| json!({ "entry": entry }))
}


#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frame_rate_rounding_matches_xmeml_boundary_cases() {
        let rate = convert::FrameRate::from_fps(59.94);
        assert_eq!((rate.timebase, rate.ntsc), (60, true));
        assert_eq!(rate.frames(2_002_000).unwrap(), 120);
        assert_eq!(rate.frames_floor(2_002_000).unwrap(), 120);
    }

    #[test]
    fn drop_frame_timecode_parses_and_formats() {
        let rate = convert::FrameRate::from_fps(29.97);
        let frame = rate.try_read_timecode("00:01:00;02").unwrap();
        assert_eq!(xml::fmt_timecode((rate.timebase, rate.ntsc), frame, true), "00:01:00;02");
        assert!(rate.try_read_timecode("00:01:00;00").is_none());
    }

    #[test]
    fn uri_helpers_round_trip_chinese_and_spaces() {
        let path = "C:/素材 目录/片段 #1.mp4";
        let encoded = xml::encode_url(path);
        assert!(encoded.starts_with("file://localhost/"));
        assert!(!encoded.contains("%20"));
        assert_eq!(xml::decode_url(&encoded), path.replace('/', "\\"));
    }

    #[test]
    fn normalize_roots_deduplicates_case_insensitively() {
        let key = cache::normalize_roots_key(&[r" C:\A\ ", r"c:\a", r"C:\B"]);
        assert_eq!(key.to_ascii_lowercase(), r"c:\a|c:\b");
    }
}
