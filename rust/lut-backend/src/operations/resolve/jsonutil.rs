use serde_json::Value;
use std::path::Path;

pub(crate) fn get<'a>(element: &'a Value, key: &str) -> Option<&'a Value> {
    element.as_object().and_then(|o| o.get(key))
}

pub(crate) fn truthy(value: Option<&Value>) -> bool {
    match value {
        None | Some(Value::Null) => false,
        Some(Value::Bool(b)) => *b,
        Some(Value::String(s)) => !s.is_empty(),
        Some(Value::Array(a)) => !a.is_empty(),
        Some(Value::Object(o)) => !o.is_empty(),
        Some(Value::Number(n)) => n.as_f64().map(|v| v != 0.0).unwrap_or(true),
    }
}

pub(crate) fn text(value: Option<&Value>) -> String {
    match value {
        None | Some(Value::Null) => String::new(),
        Some(Value::String(s)) => s.clone(),
        Some(Value::Bool(true)) => "True".into(),
        Some(Value::Bool(false)) => "False".into(),
        Some(v) => v_to_string(v),
    }
}

fn v_to_string(v: &Value) -> String {
    match v {
        Value::String(s) => s.clone(),
        Value::Bool(true) => "True".into(),
        Value::Bool(false) => "False".into(),
        Value::Null => "".into(),
        other => serde_json::to_string(other).unwrap_or_default(),
    }
}

pub(crate) fn first_value(element: &Value, keys: &[&str]) -> String {
    for key in keys {
        let value = get(element, key);
        if truthy(value) {
            return text(value);
        }
    }
    String::new()
}

pub(crate) fn first_string(element: &Value, keys: &[&str]) -> Option<String> {
    for key in keys {
        if let Some(Value::String(s)) = get(element, key) {
            let t = s.trim();
            if !t.is_empty() {
                return Some(t.to_string());
            }
        }
    }
    None
}

pub(crate) fn number(value: Option<&Value>) -> Option<f64> {
    match value {
        Some(Value::Bool(true)) => Some(1.0),
        Some(Value::Bool(false)) => Some(0.0),
        Some(Value::Number(n)) => n.as_f64(),
        Some(Value::String(s)) => s.trim().parse::<f64>().ok(),
        _ => None,
    }
}

pub(crate) fn number_of(element: &Value, key: &str) -> Option<f64> {
    number(get(element, key))
}

pub(crate) fn project_fps(draft: &Value) -> f64 {
    let nodes = [
        draft,
        get(draft, "config").unwrap_or(&Value::Null),
        get(draft, "project_settings").unwrap_or(&Value::Null),
        get(draft, "sequence").unwrap_or(&Value::Null),
        get(draft, "timeline").unwrap_or(&Value::Null),
    ];
    for node in nodes {
        for key in ["fps", "frame_rate", "framerate"] {
            if let Some(value) = get(node, key) {
                if matches!(value, Value::Number(_) | Value::String(_)) {
                    if let Some(fps) = number(Some(value)) {
                        if fps.is_finite() && (1.0..=240.0).contains(&fps) {
                            return fps;
                        }
                    }
                }
            }
        }
    }
    30.0
}

pub(crate) fn enabled(item: &Value) -> bool {
    for key in ["enable", "enabled", "visible", "is_visible"] {
        if matches!(get(item, key), Some(Value::Bool(false))) {
            return false;
        }
    }
    true
}

pub(crate) fn audible(item: &Value) -> bool {
    for key in ["mute", "muted", "is_mute", "is_muted"] {
        if matches!(get(item, key), Some(Value::Bool(true))) {
            return false;
        }
    }
    for key in ["volume", "audio_volume", "sound_volume"] {
        if let Some(v) = number(get(item, key)) {
            if v <= 0.0001 {
                return false;
            }
        }
    }
    true
}

pub(crate) fn effect_label(section: &str) -> &'static str {
    match section {
        "transitions" => "转场",
        "masks" | "common_mask" => "蒙版",
        "effects" | "filters" => "滤镜",
        "video_effects" | "audio_effects" => "效果",
        "stickers" => "贴纸",
        "templates" => "剪映模板",
        "drafts" | "subdrafts" | "compound_clips" => "复合片段",
        "speeds" => "变速",
        _ => "",
    }
}

pub(crate) fn is_compound(item: &Value) -> bool {
    matches!(get(item, "is_compound"), Some(Value::Bool(true)))
        || first_string(item, &["draft_id", "subdraft_id", "compound_id"]).is_some()
        || matches!(get(item, "draft"), Some(Value::Object(_)))
        || matches!(
            first_value(item, &["type"]).as_str(),
            "compound" | "compound_clip" | "subdraft"
        )
}

pub(crate) fn integer(value: Option<&Value>, fallback: i64) -> i64 {
    let Some(n) = number(value) else { return fallback };
    if !n.is_finite() {
        return fallback;
    }
    let r = n.round_ties_even();
    if r >= i64::MIN as f64 && r <= i64::MAX as f64 {
        r as i64
    } else {
        fallback
    }
}

pub(crate) fn time(value: Option<&Value>) -> i64 {
    let n = integer(value, 0);
    if (n.unsigned_abs() > 48 * 60 * 60 * 1_000_000) && n % 1000 == 0 {
        n / 1000
    } else {
        n
    }
}

pub(crate) fn range(element: &Value, key: &str) -> (i64, i64) {
    let range = get(element, key).unwrap_or(&Value::Null);
    (
        time(get(range, "start")),
        time(get(range, "duration")),
    )
}

pub(crate) fn items(value: &Value) -> Vec<&Value> {
    let mut out = Vec::new();
    collect_items(value, &mut out);
    out
}

fn collect_items<'a>(value: &'a Value, out: &mut Vec<&'a Value>) {
    match value {
        Value::Array(arr) => {
            for item in arr {
                if item.is_object() {
                    out.push(item);
                }
            }
        }
        Value::Object(obj) => {
            for (_, v) in obj {
                match v {
                    Value::Object(_) => out.push(v),
                    Value::Array(_) => collect_items(v, out),
                    _ => {}
                }
            }
        }
        _ => {}
    }
}

pub(crate) fn classify(section: &str, item: &Value) -> &'static str {
    let type_text = text(get(item, "type"));
    let joined = format!("{} {}", section, type_text).to_lowercase();
    if joined.contains("video") {
        "video"
    } else if joined.contains("audio") || joined.contains("music") || joined.contains("sound") {
        "audio"
    } else if joined.contains("text") || joined.contains("caption") || joined.contains("subtitle") {
        "text"
    } else if joined.contains("sticker") {
        "sticker"
    } else if joined.contains("effect") || joined.contains("filter") || joined.contains("transition") {
        "effect"
    } else {
        "other"
    }
}

pub(crate) fn material_reference(segment: &Value) -> Option<String> {
    first_string(
        segment,
        &[
            "material_id",
            "materialID",
            "materialId",
            "ref_id",
            "resource_id",
            "video_id",
            "audio_id",
        ],
    )
}

pub(crate) fn limit_unicode(value: &str, count: usize) -> String {
    value.chars().take(count).collect()
}

pub(crate) fn fmt_trim(value: f64, decimals: usize) -> String {
    if !value.is_finite() {
        return String::new();
    }
    let s = format!("{:.*}", decimals, value);
    if s.contains('.') {
        let s = s.trim_end_matches('0').trim_end_matches('.');
        if s == "-0" { "0".into() } else { s.to_string() }
    } else if s == "-0" {
        "0".into()
    } else {
        s
    }
}

// Windows lexical full path normalization mirroring Path.GetFullPath for ordinary absolute paths.
pub(crate) fn full_path(input: &str) -> String {
    let mut s = input.replace('/', "\\");
    if s.starts_with("\\\\?\\") {
        s = s[4..].to_string();
    }
    let bytes = s.as_bytes();
    let drive_abs = bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && bytes[2] == b'\\';
    let rooted = bytes.first() == Some(&b'\\');
    let full = if drive_abs {
        s
    } else if rooted {
        match std::env::current_dir().ok().and_then(|p| p.to_str().map(str::to_string)) {
            Some(cwd) if cwd.len() >= 2 && cwd.as_bytes()[1] == b':' => {
                format!("{}\\{}", &cwd[..2], s)
            }
            _ => s,
        }
    } else {
        let cwd = std::env::current_dir()
            .ok()
            .and_then(|p| p.to_str().map(str::to_string))
            .unwrap_or_else(|| ".".into());
        format!("{}\\{}", cwd.trim_end_matches('\\'), s)
    };
    lexical_clean(&full)
}

fn lexical_clean(input: &str) -> String {
    let bytes = input.as_bytes();
    let prefix = if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
        Some(format!("{}:\\", (bytes[0] as char).to_ascii_uppercase()))
    } else if input.starts_with("\\\\") {
        Some("\\\\".to_string())
    } else {
        Some("\\".to_string())
    };
    let prefix = prefix.unwrap_or_default();
    let mut rest = input;
    if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
        rest = &input[2..];
    }
    let mut parts: Vec<&str> = Vec::new();
    for part in rest.split('\\') {
        match part {
            "" | "." => {}
            ".." => {
                if !parts.is_empty() {
                    parts.pop();
                }
            }
            p => parts.push(p),
        }
    }
    if prefix == "\\\\" {
        return format!("\\\\{}", parts.join("\\"));
    }
    format!("{}{}", prefix, parts.join("\\"))
}

pub(crate) fn trim_end_sep(path: &str) -> String {
    let trimmed = path.trim_end_matches(['\\', '/']);
    if trimmed.is_empty() {
        path.to_string()
    } else if trimmed.len() == 2 && trimmed.as_bytes()[1] == b':' {
        format!("{}\\", trimmed)
    } else {
        trimmed.to_string()
    }
}

pub(crate) fn is_full_path(input: &str) -> bool {
    let b = input.as_bytes();
    (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/'))
        || (b.len() >= 2 && (b[0] == b'\\' || b[0] == b'/') && (b[1] == b'\\' || b[1] == b'/'))
}

pub(crate) fn parent_dir(path: &str) -> Option<String> {
    let p = Path::new(path);
    p.parent().and_then(|x| x.to_str()).filter(|s| !s.is_empty()).map(|s| s.to_string())
}

pub(crate) fn file_name(path: &str) -> String {
    Path::new(path)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_string()
}


pub(crate) fn path_combine(a: &str, b: &str) -> String {
    let left = trim_end_sep(a);
    if b.starts_with('\\') || b.starts_with('/') {
        b.to_string()
    } else if left.ends_with('\\') || left.ends_with('/') {
        format!("{}{}", left, b)
    } else {
        format!("{}\\{}", left, b)
    }
}

pub(crate) fn has_media_extension(path: &str) -> bool {
    let ext = Path::new(path)
        .extension()
        .and_then(|s| s.to_str())
        .map(|s| format!(".{}", s.to_ascii_lowercase()))
        .unwrap_or_default();
    matches!(
        ext.as_str(),
        ".3gp" | ".avi" | ".m2ts" | ".m4v" | ".mkv" | ".mov" | ".mp4" | ".mpeg" | ".mpg"
            | ".mts" | ".mxf" | ".webm" | ".wmv" | ".aac" | ".aif" | ".aiff" | ".flac"
            | ".m4a" | ".mp3" | ".ogg" | ".wav" | ".wma"
    )
}

pub(crate) fn is_reparse(path: &Path) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if let Ok(meta) = std::fs::metadata(path) {
            return (meta.file_attributes() & 0x400) != 0;
        }
    }
    false
}



