use super::jsonutil as ju;
use crate::ProcessingError;
use serde_json::{json, Value};
use std::collections::HashSet;
use std::fs;
use std::path::Path;

pub(crate) fn normalize_root(root: &str) -> String {
    if root.trim().is_empty() {
        return String::new();
    }
    let trimmed = root.trim();
    if trimmed.contains('|') {
        let parts: Vec<&str> = trimmed.split('|').filter(|p| !p.is_empty()).collect();
        return normalize_roots_key(&parts);
    }
    ju::trim_end_sep(&ju::full_path(trimmed))
}

pub(crate) fn normalize_roots_key(roots: &[&str]) -> String {
    let mut seen: HashSet<String> = HashSet::new();
    let mut parts: Vec<String> = Vec::new();
    for raw in roots {
        let normalized = normalize_root(raw);
        if !normalized.is_empty() {
            let key = normalized.to_ascii_lowercase();
            if seen.insert(key) {
                parts.push(normalized);
            }
        }
    }
    parts.join("|")
}

fn last_write_ticks(path: &Path) -> Option<i64> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        fs::metadata(path).ok().map(|m| m.last_write_time() as i64)
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        None
    }
}

fn is_reparse(path: &Path) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        fs::metadata(path)
            .map(|m| (m.file_attributes() & 0x400) != 0)
            .unwrap_or(false)
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        false
    }
}

pub(crate) fn try_stat(path: &str) -> (bool, i64, i64) {
    let p = Path::new(path);
    if let Ok(meta) = fs::metadata(p) {
        if meta.is_file() {
            if let Some(ticks) = last_write_ticks(p) {
                return (true, meta.len() as i64, ticks);
            }
        }
    }
    (false, -1, 0)
}

pub(crate) fn capture_stamps(roots: &[String]) -> Vec<Value> {
    let mut result: Vec<(String, i64)> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    for raw in roots {
        let root = normalize_root(raw);
        if root.is_empty() {
            continue;
        }
        let p = Path::new(&root);
        if p.is_file() {
            let key = root.to_ascii_lowercase();
            if seen.insert(key) {
                if let Some(ticks) = last_write_ticks(p) {
                    result.push((root.clone(), ticks));
                }
            }
            continue;
        }
        if !p.is_dir() {
            continue;
        }
        let mut pending: Vec<String> = vec![root.clone()];
        while let Some(directory) = pending.pop() {
            let key = directory.to_ascii_lowercase();
            if !seen.insert(key) {
                continue;
            }
            let dp = Path::new(&directory);
            if is_reparse(dp) {
                continue;
            }
            let Ok(meta) = fs::metadata(dp) else { continue };
            if !meta.is_dir() {
                continue;
            }
            #[cfg(windows)]
            let ticks = {
                use std::os::windows::fs::MetadataExt;
                meta.last_write_time() as i64
            };
            #[cfg(not(windows))]
            let ticks = 0i64;
            result.push((directory.clone(), ticks));
            if let Ok(entries) = fs::read_dir(dp) {
                for entry in entries.flatten() {
                    let child = entry.path();
                    if child.is_dir() {
                        pending.push(normalize_root(&child.to_string_lossy()));
                    }
                }
            }
        }
    }
    result.sort_by(|a, b| a.0.to_ascii_lowercase().cmp(&b.0.to_ascii_lowercase()));
    result
        .into_iter()
        .map(|(p, ticks)| json!({ "path": p, "lastWriteTimeUtcTicks": ticks }))
        .collect()
}

fn normalized_distinct_roots(roots: &[String]) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for raw in roots {
        let n = normalize_root(raw);
        if !n.is_empty() {
            let key = n.to_ascii_lowercase();
            if seen.insert(key) {
                out.push(n);
            }
        }
    }
    out
}

pub(crate) fn dirs_unchanged(roots: &[String], scanned_at_ticks: i64, cached: Option<&Vec<Value>>) -> bool {
    let normalized_roots = normalized_distinct_roots(roots);
    if normalized_roots.is_empty() {
        return false;
    }
    match cached {
        None => {
            for root in &normalized_roots {
                let p = Path::new(root);
                let is_dir = p.is_dir();
                let is_file = p.is_file();
                if !is_dir && !is_file {
                    return false;
                }
                let Some(ticks) = last_write_ticks(p) else { return false };
                if ticks > scanned_at_ticks {
                    return false;
                }
            }
            true
        }
        Some(stamps) => {
            let current = capture_stamps(&normalized_roots);
            if current.len() != stamps.len() {
                return false;
            }
            for (left, right) in current.iter().zip(stamps.iter()) {
                let lp = left.get("path").and_then(|v| v.as_str()).unwrap_or("");
                let rp = right.get("path").and_then(|v| v.as_str()).unwrap_or("");
                let lt = left.get("lastWriteTimeUtcTicks").and_then(|v| v.as_i64()).unwrap_or(0);
                let rt = right.get("lastWriteTimeUtcTicks").and_then(|v| v.as_i64()).unwrap_or(0);
                if !lp.eq_ignore_ascii_case(rp) || lt != rt {
                    return false;
                }
            }
            true
        }
    }
}

pub(crate) fn build_segments(timeline: &Value) -> Vec<Value> {
    let mut result = Vec::new();
    let is_summary = timeline.get("isSummaryOnly").and_then(|v| v.as_bool()).unwrap_or(false);
    if is_summary {
        return result;
    }
    let Some(clips) = timeline.get("clips").and_then(|v| v.as_array()) else {
        return result;
    };
    let lane_of = |c: &Value| -> String {
        c.get("lane").and_then(|v| v.as_str()).unwrap_or("").to_string()
    };
    let mut lanes: Vec<String> = Vec::new();
    for c in clips {
        let l = lane_of(c);
        if !lanes.contains(&l) {
            lanes.push(l);
        }
    }
    let rank = |lane: &str| -> i32 {
        if lane.starts_with('T') {
            0
        } else if lane.starts_with('V') {
            1
        } else {
            2
        }
    };
    let tie = |lane: &str| -> i64 {
        if lane.len() > 1 {
            if let Ok(n) = lane[1..].parse::<i64>() {
                return if lane.starts_with('V') { -n } else { n };
            }
        }
        0
    };
    lanes.sort_by(|a, b| {
        let ra = rank(a);
        let rb = rank(b);
        if ra != rb {
            ra.cmp(&rb)
        } else {
            tie(a).cmp(&tie(b))
        }
    });
    lanes.truncate(3);
    for (row, lane) in lanes.iter().enumerate() {
        let mut count = 0usize;
        for clip in clips {
            if &lane_of(clip) != lane {
                continue;
            }
            let skip_count = count >= 64;
            count += 1;
            if skip_count {
                continue;
            }
            let start = clip.get("start").and_then(|v| v.as_f64()).unwrap_or(f64::NAN);
            let dur = clip.get("duration").and_then(|v| v.as_f64()).unwrap_or(f64::NAN);
            if !start.is_finite() || !dur.is_finite() || start < 0.0 || dur <= 0.0 {
                continue;
            }
            result.push(json!({
                "row": row,
                "startMicroseconds": (start * 1_000_000.0).round() as i64,
                "durationMicroseconds": (dur * 1_000_000.0).round() as i64
            }));
        }
    }
    result
}

pub(crate) fn build_entry(payload: &Value) -> Result<Value, ProcessingError> {
    let timeline = payload.get("timeline").cloned().unwrap_or(Value::Null);
    let error_message = payload
        .get("errorMessage")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let timeline_error = timeline
        .get("error")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let error = if !error_message.is_empty() {
        error_message.to_string()
    } else {
        timeline_error.to_string()
    };
    let explicit_error = payload.get("hasError").and_then(|v| v.as_bool());
    let has_error = explicit_error.unwrap_or(!error.is_empty());
    let is_summary = timeline.get("isSummaryOnly").and_then(|v| v.as_bool()).unwrap_or(false);
    let segments = match payload.get("segments") {
        Some(Value::Array(arr)) => arr.clone(),
        _ => build_segments(&timeline),
    };
    let display_clip = timeline.get("displayClipCount").and_then(|v| v.as_i64()).unwrap_or(0);
    let display_flag = timeline.get("displayFlagCount").and_then(|v| v.as_i64()).unwrap_or(0);
    let count = |cached: &str, list: &str| -> i64 {
        if is_summary {
            timeline.get(cached).and_then(|v| v.as_i64()).unwrap_or(0)
        } else {
            timeline.get(list).and_then(|v| v.as_array()).map(|a| a.len() as i64).unwrap_or(0)
        }
    };
    let note = timeline.get("note").and_then(|v| v.as_str()).unwrap_or("");
    let decrypt_component = timeline
        .get("decryptComponent")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let resolved_status = payload
        .get("hasError")
        .and_then(|v| v.as_bool())
        .map(|v| v)
        .unwrap_or(has_error);
    Ok(json!({
        "error": error,
        "hasError": resolved_status,
        "decrypted": !note.is_empty(),
        "decryptComponent": decrypt_component,
        "note": note,
        "durationMicroseconds": timeline.get("durationMicroseconds").and_then(|v| v.as_i64()).unwrap_or(0),
        "fps": timeline.get("fps").and_then(|v| v.as_f64()).unwrap_or(30.0),
        "resolution": timeline.get("resolution").and_then(|v| v.as_str()).unwrap_or("未知"),
        "clipCount": display_clip,
        "flagCount": display_flag,
        "speedCount": count("cachedSpeedCount", "speeds"),
        "transitionCount": count("cachedTransitionCount", "transitions"),
        "effectCount": count("cachedEffectCount", "effects"),
        "keyframeCount": count("cachedKeyframeCount", "keyframes"),
        "hasExportableSegment": timeline.get("hasExportableSegment").and_then(|v| v.as_bool()).unwrap_or(false),
        "contentComplete": payload.get("contentComplete").and_then(|v| v.as_bool()).unwrap_or(true),
        "segments": segments
    }))
}
