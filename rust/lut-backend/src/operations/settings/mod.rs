use crate::{Cancellation, Handler, ProcessingError};
use serde_json::{Map, Value, json};
use std::collections::HashSet;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("settings.normalize", op_normalize),
    ("settings.store.read", op_store_read),
    ("settings.store.commit", op_store_commit),
    ("settings.merge", op_merge),
    ("settings.tool.resolvempvpath", op_resolve_mpv),
    ("settings.tool.normalizempvpath", op_normalize_mpv),
    ("settings.tool.savempv", op_save_mpv),
    ("settings.accent.trynormalize", op_accent_try),
    ("settings.accent.normalize", op_accent_normalize),
    ("settings.accent.rgb", op_accent_rgb),
    ("settings.shell.isautostart", op_shell_autostart),
    ("settings.shell.starthidden", op_shell_hidden),
    ("settings.shell.closetotray", op_shell_close),
    ("settings.font.normalize", op_font_normalize),
    ("settings.legacy.plan", op_legacy_plan),
    ("settings.legacy.import", op_legacy_import),
    ("settings.home.consolidate", op_home_consolidate),
    ("settings.backup.export", op_backup_export),
    ("settings.backup.prepareimport", op_backup_prepare_import),
    ("settings.backup.applyimport", op_backup_apply_import),
    ("settings.backup.restore", op_backup_restore),
    ("settings.backup.finalizeimport", op_backup_finalize),
    ("settings.backup.canrollback", op_backup_can_rollback),
    ("settings.backup.rollback", op_backup_rollback),
    ("settings.backup.findinvalidpaths", op_find_invalid),
    ("settings.startup.buildtaskname", op_task_name),
    ("settings.startup.createtaskxml", op_task_xml),
    ("settings.startup.matchestask", op_task_matches),
    ("settings.startup.islegacycommand", op_is_legacy_command),
    ("settings.startup.validatelegacytask", op_validate_legacy_task),
];

struct OpError {
    code: &'static str,
    message: String,
}

impl OpError {
    fn new(code: &'static str, message: impl Into<String>) -> Self {
        Self { code, message: message.into() }
    }
    fn io(err: std::io::Error) -> Self {
        let code = if err.kind() == std::io::ErrorKind::PermissionDenied { "U" } else { "IO" };
        Self::new(code, err.to_string())
    }
}

type OpResult<T> = Result<T, OpError>;

fn failure(error: OpError) -> ProcessingError {
    ProcessingError::Failure(format!("{}|{}", error.code, error.message))
}

fn wrap(result: OpResult<Value>) -> Result<Value, ProcessingError> {
    result.map_err(failure)
}

fn payload_obj(payload: &Value) -> OpResult<&Map<String, Value>> {
    payload.as_object().ok_or_else(|| OpError::new("A", "payload 必须是对象。"))
}

fn req_str<'a>(p: &'a Map<String, Value>, key: &str) -> OpResult<&'a str> {
    p.get(key).and_then(Value::as_str).ok_or_else(|| OpError::new("A", format!("缺少参数字符串 {key}。")))
}

fn opt_str<'a>(p: &'a Map<String, Value>, key: &str) -> Option<&'a str> {
    p.get(key).and_then(Value::as_str)
}

fn now_ms() -> u128 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_millis()).unwrap_or(0)
}

static GUID_COUNTER: AtomicU64 = AtomicU64::new(1);

fn new_guid() -> String {
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
    let c = GUID_COUNTER.fetch_add(1, Ordering::Relaxed) as u128;
    let mut x = nanos ^ ((c as u128) << 64) ^ 0x9e3779b97f4a7c15u128;
    x ^= x >> 33;
    x = x.wrapping_mul(0xff51afd7ed558ccdu128);
    x ^= x >> 33;
    let mut b = x.to_be_bytes();
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]
    )
}

fn parse_guid(text: &str) -> Option<[u8; 16]> {
    let hex: String = text.chars().filter(|c| *c != '-').collect();
    if text.len() != 36 && text.len() != 32 { return None; }
    if text.len() == 36 {
        let bytes = text.as_bytes();
        if bytes[8] != b'-' || bytes[13] != b'-' || bytes[18] != b'-' || bytes[23] != b'-' { return None; }
    }
    if hex.len() != 32 || !hex.chars().all(|c| c.is_ascii_hexdigit()) { return None; }
    let mut out = [0u8; 16];
    for i in 0..16 {
        out[i] = u8::from_str_radix(&hex[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some(out)
}

fn guid_display(bytes: [u8; 16]) -> String {
    format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], bytes[7],
        bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15]
    )
}

fn set_str(map: &mut Map<String, Value>, key: &str, value: impl Into<String>) {
    map.insert(key.to_string(), Value::String(value.into()));
}

fn trim_or_empty(value: Option<&Value>) -> Option<String> {
    value.and_then(Value::as_str).map(|s| s.trim().to_string())
}

// ---------- normalization ----------

fn accent_try(input: Option<&str>) -> Option<String> {
    let text = input.unwrap_or("").trim();
    let bytes = text.as_bytes();
    if bytes.len() == 7 && bytes[0] == b'#'
        && bytes[1..].iter().all(|b| b.is_ascii_hexdigit())
    {
        Some(text.to_ascii_uppercase())
    } else {
        None
    }
}

fn accent_normalize(input: Option<&str>, fallback: Option<&str>) -> String {
    if let Some(v) = accent_try(input) { return v; }
    if let Some(v) = accent_try(fallback) { return v; }
    "#0067C0".to_string()
}

fn font_normalize(value: Option<&str>) -> String {
    let raw = value.unwrap_or("");
    if raw.trim().is_empty() { return String::new(); }
    let trimmed = raw.trim();
    let cut: String = trimmed.chars().take(256).collect();
    if cut.chars().any(|c| c.is_control()) { return String::new(); }
    cut
}

fn full_path_windows(input: &str) -> Option<String> {
    let text = input.trim();
    if text.is_empty() { return None; }
    let mut s = text.replace('/', "\\");
    let bytes = s.as_bytes();
    let drive_abs = bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && bytes[2] == b'\\';
    let unc = s.starts_with("\\\\");
    if !drive_abs && !unc {
        let cwd = std::env::current_dir().ok()?;
        let cwd = cwd.to_string_lossy().replace('/', "\\");
        s = format!("{}\\{}", cwd.trim_end_matches('\\'), s);
    }
    // Collapse . and .. segments and duplicate separators.
    let prefix_len = if drive_abs { 3 } else if unc { 2 } else { 0 };
    let (prefix, rest) = s.split_at(prefix_len);
    let mut parts: Vec<&str> = Vec::new();
    for part in rest.split('\\') {
        if part.is_empty() || part == "." { continue; }
        if part == ".." { parts.pop(); continue; }
        parts.push(part);
    }
    Some(format!("{}{}", prefix, parts.join("\\")))
}

fn path_exists_file(path: &str) -> bool {
    Path::new(path).is_file()
}

fn resolve_mpv_from(settings: &Map<String, Value>) -> Option<String> {
    let recorded = settings.get("ToolInstallations").and_then(Value::as_object)
        .and_then(|m| m.get("mpv")).and_then(Value::as_object)
        .and_then(|m| m.get("Path")).and_then(Value::as_str).map(|s| s.trim().to_string()).unwrap_or_default();
    let configured = settings.get("Tools").and_then(Value::as_object)
        .and_then(|m| m.get("MpvPath")).and_then(Value::as_str).map(|s| s.trim().to_string()).unwrap_or_default();
    if !recorded.is_empty() && path_exists_file(&recorded) {
        return full_path_windows(&recorded);
    }
    if !configured.is_empty() && path_exists_file(&configured) {
        return full_path_windows(&configured);
    }
    if !recorded.is_empty() { return Some(recorded); }
    if !configured.is_empty() { return Some(configured); }
    None
}

fn normalize_mpv_path(settings: &mut Map<String, Value>) {
    let Some(path) = resolve_mpv_from(settings) else { return; };
    if path.trim().is_empty() { return; }
    if let Some(tools) = settings.get_mut("Tools").and_then(Value::as_object_mut) {
        set_str(tools, "MpvPath", path.clone());
    }
    if let Some(dict) = settings.get_mut("ToolInstallations").and_then(Value::as_object_mut) {
        if let Some(record) = dict.get_mut("mpv").and_then(Value::as_object_mut) {
            set_str(record, "Path", path);
        }
    }
}

fn coerce_folder_name(value: Option<&str>, fallback: &str) -> String {
    let name = value.unwrap_or("").trim();
    if name.is_empty() || name.chars().count() > 255 || name == "." || name == ".."
        || name.ends_with(' ') || name.ends_with('.')
        || name.chars().any(|c| c.is_control() || "<>:\"/\\|?*".contains(c))
    {
        fallback.to_string()
    } else {
        name.to_string()
    }
}

fn normalize_lut_list(value: Option<&Value>, max_count: usize) -> Vec<String> {
    let mut result: Vec<String> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    let Some(Value::Array(items)) = value else { return result; };
    for item in items {
        let Some(raw) = item.as_str() else { continue; };
        let trimmed = raw.trim();
        if trimmed.is_empty() { continue; }
        let normalized = if trimmed.to_ascii_lowercase().starts_with("builtin:") {
            let low = trimmed.to_ascii_lowercase();
            let id = if low == "builtin:sony-slog3-rec709" {
                Some("sony-slog3-rec709")
            } else if low == "builtin:sony-slog3-lc709" {
                Some("sony-slog3-lc709")
            } else { None };
            let Some(id) = id else { continue; };
            format!("builtin:{id}")
        } else {
            let low = trimmed.to_ascii_lowercase();
            if !low.ends_with(".cube") { continue; }
            let bytes = trimmed.as_bytes();
            let qualified = bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && (bytes[2] == b'\\' || bytes[2] == b'/')
                || trimmed.starts_with("\\\\");
            if !qualified { continue; }
            if trimmed.chars().any(|c| (c as u32) < 32 || "<>\"|*?".contains(c)) { continue; }
            let Some(full) = full_path_windows(trimmed) else { continue; };
            full
        };
        let key = normalized.to_lowercase();
        if seen.insert(key) {
            result.push(normalized);
            if result.len() >= max_count { break; }
        }
    }
    result
}

fn normalize_string_list(value: Option<&Value>, max_count: usize) -> Value {
    Value::Array(normalize_lut_list(value, max_count).into_iter().map(Value::String).collect())
}

fn normalize_watermark_slot(slot: &mut Value, default_slot: &Value) {
    if slot.is_null() || !slot.is_object() {
        if slot.is_null() { *slot = default_slot.clone(); }
        return;
    }
    let Some(map) = slot.as_object_mut() else { return; };
    if map.get("LocalPlacement").map(|v| v.is_null()).unwrap_or(true) {
        map.insert("LocalPlacement".into(), json!({"Anchor": 8, "ScalePercent": 20.0, "MarginPercent": 3.0, "OffsetXPercent": 0.0, "OffsetYPercent": 0.0}));
    }
    if let Some(lp) = map.get_mut("LocalPlacement").and_then(Value::as_object_mut) {
        if let Some(v) = lp.get("Anchor").and_then(Value::as_i64) { lp.insert("Anchor".into(), json!(v.clamp(0, 8))); }
        else if lp.get("Anchor").map(|v| v.is_i64() || v.is_u64()).unwrap_or(false) { lp.insert("Anchor".into(), json!(0)); }
        let scale = lp.get("ScalePercent").and_then(Value::as_f64).filter(|v| v.is_finite()).unwrap_or(20.0);
        lp.insert("ScalePercent".into(), json!(scale.clamp(1.0, 100.0)));
        let margin = lp.get("MarginPercent").and_then(Value::as_f64).filter(|v| v.is_finite()).unwrap_or(3.0);
        lp.insert("MarginPercent".into(), json!(margin.clamp(0.0, 50.0)));
        let ox = lp.get("OffsetXPercent").and_then(Value::as_f64).filter(|v| v.is_finite()).unwrap_or(0.0);
        lp.insert("OffsetXPercent".into(), json!(ox.clamp(-100.0, 100.0)));
        let oy = lp.get("OffsetYPercent").and_then(Value::as_f64).filter(|v| v.is_finite()).unwrap_or(0.0);
        lp.insert("OffsetYPercent".into(), json!(oy.clamp(-100.0, 100.0)));
    }
    let original = map.get("OriginalFileName").and_then(Value::as_str).unwrap_or("").to_string();
    let base = windows_file_name(&original);
    set_str(map, "OriginalFileName", base);
    let cached = map.get("CachedFileName").and_then(Value::as_str).unwrap_or("").to_string();
    let valid_cached = cached.len() == 36 && cached.ends_with(".png")
        && cached[..32].chars().all(|c| c.is_ascii_hexdigit());
    let width = map.get("Width").and_then(Value::as_i64).unwrap_or(0);
    let height = map.get("Height").and_then(Value::as_i64).unwrap_or(0);
    if !valid_cached || width <= 0 || height <= 0 {
        set_str(map, "CachedFileName", "");
    }
}

fn windows_file_name(path: &str) -> String {
    let cut = path.rsplit(|c| c == '\\' || c == '/').next().unwrap_or("");
    cut.to_string()
}

fn normalize_watermark(map: &mut Map<String, Value>) {
    let default_slot = json!({
        "CachedFileName": "", "OriginalFileName": "", "Width": 0, "Height": 0,
        "LocalPlacement": {"Anchor": 8, "ScalePercent": 20.0, "MarginPercent": 3.0, "OffsetXPercent": 0.0, "OffsetYPercent": 0.0}
    });
    let mut removed_legacy = false;
    let mut presets: Vec<Value> = Vec::new();
    if let Some(arr) = map.get("Presets").and_then(Value::as_array) {
        for item in arr {
            if item.is_null() { continue; }
            presets.push(item.clone());
        }
    } else if map.contains_key("Presets") {
        // leave invalid types for the managed deserializer to report
    }
    let legacy_id = [0xcb,0x09,0xac,0x3f,0xaa,0x54,0x4b,0xeb,0x86,0x7b,0xcd,0xe3,0xbf,0x12,0x3e,0xd0];
    let legacy_id_text = guid_display(legacy_id);
    presets.retain(|p| {
        let Some(o) = p.as_object() else { return true; };
        let id_matches = o.get("Id").and_then(Value::as_str).and_then(parse_guid).map(|b| b == legacy_id).unwrap_or(false);
        if !id_matches { return true; }
        let name_ok = o.get("Name").and_then(Value::as_str).unwrap_or("默认水印").trim() == "默认水印";
        let overlay = o.get("OverlayMode").and_then(Value::as_i64).unwrap_or(0);
        let fit = o.get("FullFrameFit").and_then(Value::as_i64).unwrap_or(0);
        let opacity = o.get("Opacity").and_then(Value::as_f64).unwrap_or(1.0);
        let slot_is_default = |v: Option<&Value>| -> bool {
            let Some(s) = v.and_then(Value::as_object) else { return true; };
            let cached = s.get("CachedFileName").and_then(Value::as_str).unwrap_or("").is_empty();
            let orig = s.get("OriginalFileName").and_then(Value::as_str).unwrap_or("").is_empty();
            let width = s.get("Width").and_then(Value::as_i64).unwrap_or(0) == 0;
            let height = s.get("Height").and_then(Value::as_i64).unwrap_or(0) == 0;
            let lp_default = s.get("LocalPlacement").and_then(Value::as_object).map(|lp| {
                lp.get("Anchor").and_then(Value::as_i64) == Some(8)
                    && lp.get("ScalePercent").and_then(Value::as_f64) == Some(20.0)
                    && lp.get("MarginPercent").and_then(Value::as_f64) == Some(3.0)
                    && lp.get("OffsetXPercent").and_then(Value::as_f64) == Some(0.0)
                    && lp.get("OffsetYPercent").and_then(Value::as_f64) == Some(0.0)
            }).unwrap_or(true);
            cached && orig && width && height && lp_default
        };
        if name_ok && overlay == 0 && fit == 0 && opacity == 1.0
            && slot_is_default(o.get("LandscapeSlot")) && slot_is_default(o.get("PortraitSlot"))
            && o.get("ExtraKeys").is_none()
        {
            removed_legacy = true;
            false
        } else {
            true
        }
    });
    let _ = (removed_legacy, legacy_id_text);
    let mut seen: HashSet<[u8; 16]> = HashSet::new();
    let mut new_presets: Vec<Value> = Vec::new();
    for mut preset in presets {
        if !preset.is_object() { new_presets.push(preset); continue; }
        let map_p = preset.as_object_mut().unwrap();
        let mut id_bytes = map_p.get("Id").and_then(Value::as_str).and_then(parse_guid).unwrap_or([0u8; 16]);
        if id_bytes == [0u8; 16] || !seen.insert(id_bytes) {
            let fresh = new_guid();
            set_str(map_p, "Id", fresh.clone());
            id_bytes = parse_guid(&fresh).unwrap();
            seen.insert(id_bytes);
        } else {
            set_str(map_p, "Id", guid_display(id_bytes));
        }
        let name_trim = map_p.get("Name").and_then(Value::as_str).map(|s| s.trim().to_string());
        if name_trim.as_deref().map(|s| s.is_empty()).unwrap_or(true) {
            set_str(map_p, "Name", "默认水印");
        } else {
            set_str(map_p, "Name", name_trim.unwrap());
        }
        if let Some(v) = map_p.get("OverlayMode").and_then(Value::as_i64) { if v != 0 && v != 1 { map_p.insert("OverlayMode".into(), json!(0)); } }
        if let Some(v) = map_p.get("FullFrameFit").and_then(Value::as_i64) { if v != 0 && v != 1 { map_p.insert("FullFrameFit".into(), json!(0)); } }
        let opacity = map_p.get("Opacity").and_then(Value::as_f64).filter(|v| v.is_finite()).unwrap_or(1.0);
        map_p.insert("Opacity".into(), json!(opacity.clamp(0.0, 1.0)));
        if map_p.get("LandscapeSlot").map(|v| v.is_null()).unwrap_or(true) {
            map_p.insert("LandscapeSlot".into(), default_slot.clone());
        }
        if map_p.get("PortraitSlot").map(|v| v.is_null()).unwrap_or(true) {
            map_p.insert("PortraitSlot".into(), default_slot.clone());
        }
        if let Some(slot) = map_p.get_mut("LandscapeSlot") { normalize_watermark_slot(slot, &default_slot); }
        if let Some(slot) = map_p.get_mut("PortraitSlot") { normalize_watermark_slot(slot, &default_slot); }
        new_presets.push(preset);
    }
    let active_existing = map.get("ActivePresetId").and_then(Value::as_str).and_then(parse_guid);
    let mut active: Option<String> = None;
    if let Some(id) = active_existing {
        if new_presets.iter().any(|p| p.get("Id").and_then(Value::as_str).and_then(parse_guid) == Some(id)) {
            active = Some(guid_display(id));
        }
    }
    if active.is_none() {
        active = new_presets.first().and_then(|p| p.get("Id")).and_then(Value::as_str).map(|s| s.to_string());
    }
    set_str(map, "ActivePresetId", active.unwrap_or_else(|| "00000000-0000-0000-0000-000000000000".into()));
    map.insert("Presets".into(), Value::Array(new_presets));
    if let Some(q) = map.get("JpegQuality").and_then(Value::as_i64) {
        map.insert("JpegQuality".into(), json!(q.clamp(60, 100)));
    }
    let custom = map.get("CustomOutputDirectory").and_then(Value::as_str).map(|s| s.trim().to_string());
    if let Some(c) = custom { set_str(map, "CustomOutputDirectory", c); }
    if let Some(v) = map.get("OutputFormat").and_then(Value::as_i64) {
        if !(0..=2).contains(&v) { map.insert("OutputFormat".into(), json!(0)); }
    }
}

fn normalize_settings(root: &mut Value) -> OpResult<()> {
    let Some(top) = root.as_object_mut() else {
        return Err(OpError::new("J", "设置根节点必须是 JSON 对象。"));
    };
    if let Some(legacy) = top.get("LegacyMigration").and_then(Value::as_object) {
        if let Some(pending) = legacy.get("PendingBindings") {
            if pending.is_null() { return Err(OpError::new("I", "旧设置待迁移绑定包含空列表或空项，已切换为只读，原文件未改动。")); }
            if let Some(arr) = pending.as_array() {
                if arr.iter().any(Value::is_null) {
                    return Err(OpError::new("I", "旧设置待迁移绑定包含空列表或空项，已切换为只读，原文件未改动。"));
                }
            }
        }
    }
    if let Some(m) = top.get("LegacyMigration").and_then(Value::as_object) {
        if m.get("PendingBindings").is_none() {
            // C# initializer supplies Array.Empty when absent.
        }
    }
    let theme = top.get("ThemeMode").and_then(Value::as_str).unwrap_or("System");
    if !matches!(theme, "System" | "Light" | "Dark") {
        set_str(top, "ThemeMode", "System");
    }
    let accent = top.get("CustomAccentColor").and_then(Value::as_str);
    let normalized_accent = accent_normalize(accent, Some("#0067C0"));
    set_str(top, "CustomAccentColor", normalized_accent);
    let font_val = top.get("UiFontFamily").and_then(Value::as_str);
    let normalized_font = font_normalize(font_val);
    set_str(top, "UiFontFamily", normalized_font);
    if let Some(v) = top.get("OnnxModelPath") { set_str(top, "OnnxModelPath", trim_or_empty(Some(v)).unwrap_or_default()); }
    if let Some(v) = top.get("OnnxRuntimePath") { set_str(top, "OnnxRuntimePath", trim_or_empty(Some(v)).unwrap_or_default()); }
    if top.get("ToolInstallations").map(|v| v.is_null()).unwrap_or(false) {
        top.insert("ToolInstallations".into(), json!({}));
    }
    if let Some(dict) = top.get_mut("ToolInstallations").and_then(Value::as_object_mut) {
        let keys: Vec<String> = dict.keys().cloned().collect();
        for key in keys {
            if dict.get(&key).map(|v| v.is_null()).unwrap_or(false) {
                dict.remove(&key);
                continue;
            }
            if let Some(rec) = dict.get_mut(&key).and_then(Value::as_object_mut) {
                if let Some(p) = rec.get("Path") { set_str(rec, "Path", trim_or_empty(Some(p)).unwrap_or_default()); }
                if let Some(v) = rec.get("Version") { set_str(rec, "Version", trim_or_empty(Some(v)).unwrap_or_default()); }
            }
        }
    }
    if top.get("Startup").map(|v| v.is_null()).unwrap_or(false) { top.insert("Startup".into(), json!({})); }
    if top.get("Tools").map(|v| v.is_null()).unwrap_or(false) { top.insert("Tools".into(), json!({})); }
    if let Some(tools) = top.get_mut("Tools").and_then(Value::as_object_mut) {
        for key in ["PythonPath", "FfprobePath", "FfmpegPath", "MpvPath", "ParseVideoPath"] {
            if let Some(v) = tools.get(key) {
                set_str(tools, key, trim_or_empty(Some(v)).unwrap_or_default());
            }
        }
    }
    normalize_mpv_path(top);
    for key in ["Sorter", "Resolve", "Shell", "Workspace", "Updates", "Watermark", "FormatConvert", "AiAccess"] {
        if top.get(key).map(|v| v.is_null()).unwrap_or(false) { top.insert(key.into(), json!({})); }
    }
    if let Some(sorter) = top.get_mut("Sorter").and_then(Value::as_object_mut) {
        if let Some(v) = sorter.get("OrientationMode").and_then(Value::as_i64) {
            sorter.insert("OrientationMode".into(), json!(if v == 1 { 1 } else { 0 }));
        }
        if let Some(v) = sorter.get("GroupMode").and_then(Value::as_i64) {
            if !(0..=2).contains(&v) { sorter.insert("GroupMode".into(), json!(0)); }
        }
        if let Some(v) = sorter.get("Workers").and_then(Value::as_i64) {
            sorter.insert("Workers".into(), json!(v.clamp(1, 32)));
        }
        if let Some(v) = sorter.get("AccurateSamples").and_then(Value::as_i64) {
            if !matches!(v, 3 | 5 | 8 | 10) { sorter.insert("AccurateSamples".into(), json!(5)); }
        }
        let h = sorter.get("HorizontalFolderName").and_then(Value::as_str);
        let coerced = coerce_folder_name(h, "横版素材");
        set_str(sorter, "HorizontalFolderName", coerced);
        let v = sorter.get("VerticalFolderName").and_then(Value::as_str);
        let coerced = coerce_folder_name(v, "竖版素材");
        set_str(sorter, "VerticalFolderName", coerced);
        if sorter.get("LastRoot").map(|v| v.is_null()).unwrap_or(false) { set_str(sorter, "LastRoot", ""); }
        if sorter.get("LastManifestPath").map(|v| v.is_null()).unwrap_or(false) { set_str(sorter, "LastManifestPath", ""); }
    }
    if let Some(shell) = top.get_mut("Shell").and_then(Value::as_object_mut) {
        let page = shell.get("LastPage").and_then(Value::as_str).unwrap_or("home");
        if !matches!(page, "home" | "ingest" | "sorter" | "timeline" | "lut" | "watermark" | "photolayout" | "convert" | "bosskey" | "assetparser" | "settings") {
            set_str(shell, "LastPage", "home");
        }
        let width = shell.get("Width").and_then(Value::as_f64).filter(|v| v.is_finite()).map(|v| v.clamp(480.0, 3840.0)).unwrap_or(1180.0);
        shell.insert("Width".into(), json!(width));
        let height = shell.get("Height").and_then(Value::as_f64).filter(|v| v.is_finite()).map(|v| v.clamp(360.0, 2160.0)).unwrap_or(800.0);
        shell.insert("Height".into(), json!(height));
    }
    if let Some(ws) = top.get_mut("Workspace").and_then(Value::as_object_mut) {
        for key in ["DraftRoot", "LastSelectedDraft", "LutPath", "LutFolder", "ReferencePath", "IngestDestinationRoot"] {
            if let Some(v) = ws.get(key) { set_str(ws, key, trim_or_empty(Some(v)).unwrap_or_default()); }
        }
        let template = ws.get("IngestPathTemplate").and_then(Value::as_str).map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty()).unwrap_or_else(|| "{年份}{月份}\\{年份}{月份}{日期}".to_string());
        set_str(ws, "IngestPathTemplate", template);
        let fav = normalize_string_list(ws.get("FavoriteLuts"), 200);
        ws.insert("FavoriteLuts".into(), fav);
        let recent = normalize_string_list(ws.get("RecentLuts"), 10);
        ws.insert("RecentLuts".into(), recent);
    }
    if let Some(watermark) = top.get_mut("Watermark").and_then(Value::as_object_mut) {
        normalize_watermark(watermark);
    }
    if let Some(fc) = top.get_mut("FormatConvert").and_then(Value::as_object_mut) {
        if let Some(v) = fc.get("OutputDirectory") { set_str(fc, "OutputDirectory", trim_or_empty(Some(v)).unwrap_or_default()); }
        for key in ["PreferredAudioTarget", "PreferredVideoTarget", "PreferredImageTarget"] {
            if let Some(v) = fc.get(key) { set_str(fc, key, trim_or_empty(Some(v)).unwrap_or_default().to_lowercase()); }
        }
        let enc = trim_or_empty(fc.get("PreferredEncryptedTarget")).unwrap_or_default().to_lowercase();
        set_str(fc, "PreferredEncryptedTarget", if enc.is_empty() { "restore".to_string() } else { enc });
    }
    if let Some(updates) = top.get_mut("Updates").and_then(Value::as_object_mut) {
        let channel = updates.get("Channel").and_then(Value::as_str).unwrap_or("Stable");
        if !matches!(channel, "Stable" | "Prerelease") { set_str(updates, "Channel", "Stable"); }
        if updates.get("SkippedVersion").map(|v| v.is_null()).unwrap_or(false) { set_str(updates, "SkippedVersion", ""); }
        if let Some(v) = updates.get("CheckIntervalHours").and_then(Value::as_i64) {
            if !(1..=168).contains(&v) { updates.insert("CheckIntervalHours".into(), json!(6)); }
        }
    }
    Ok(())
}

fn op_normalize(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let text = req_str(p, "json")?;
        let mut value: Value = serde_json::from_str(text).map_err(|e| OpError::new("J", e.to_string()))?;
        normalize_settings(&mut value)?;
        Ok(json!({"json": serde_json::to_string(&value).map_err(|e| OpError::new("J", e.to_string()))?}))
    })())
}

// ---------- store ----------

const MAX_SETTINGS: usize = 4 * 1024 * 1024;

fn read_settings_file(path: &Path, default_json: Option<&str>) -> OpResult<Option<String>> {
    let meta = match fs::metadata(path) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied => return Err(OpError::io(e)),
        Err(e) => {
            if e.raw_os_error() == Some(3) { return Ok(None); }
            return Err(OpError::io(e));
        }
    };
    if meta.len() > MAX_SETTINGS as u64 {
        return Err(OpError::new("I", "设置文件过大，已停止读取，原文件未改动。"));
    }
    let bytes = fs::read(path).map_err(OpError::io)?;
    if bytes.len() > MAX_SETTINGS {
        return Err(OpError::new("I", "设置文件过大，已停止读取，原文件未改动。"));
    }
    let text = String::from_utf8(bytes).map_err(|e| OpError::new("J", e.to_string()))?;
    let mut value: Value = serde_json::from_str(&text).map_err(|e| OpError::new("J", e.to_string()))?;
    if value.is_null() {
        return Err(OpError::new("J", "设置文件不能是 null。"));
    }
    normalize_settings(&mut value)?;
    let _ = default_json;
    Ok(Some(serde_json::to_string(&value).map_err(|e| OpError::new("J", e.to_string()))?))
}

fn op_store_read(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let path = PathBuf::from(req_str(p, "path")?);
        match read_settings_file(&path, None)? {
            Some(json) => Ok(json!({"exists": true, "json": json})),
            None => Ok(json!({"exists": false})),
        }
    })())
}

fn deep_equal(a: &Value, b: &Value) -> bool {
    match (a, b) {
        (Value::Number(x), Value::Number(y)) => {
            if x == y { return true; }
            match (x.as_f64(), y.as_f64()) {
                (Some(fx), Some(fy)) => fx == fy,
                _ => false,
            }
        }
        (Value::Array(x), Value::Array(y)) => x.len() == y.len() && x.iter().zip(y).all(|(a, b)| deep_equal(a, b)),
        (Value::Object(x), Value::Object(y)) => {
            x.len() == y.len() && x.iter().all(|(k, v)| y.get(k).map(|w| deep_equal(v, w)).unwrap_or(false))
        }
        _ => a == b,
    }
}

fn apply_changes(before: &Map<String, Value>, after: &Map<String, Value>, current: &mut Map<String, Value>, prefix: &str) -> OpResult<()> {
    let mut keys: Vec<String> = before.keys().cloned().collect();
    for k in after.keys() {
        if !before.contains_key(k) { keys.push(k.clone()); }
    }
    for key in keys {
        let had = before.get(&key);
        let has = after.get(&key);
        let exists = current.get(&key).cloned();
        let unchanged_edit = match (had, has) {
            (Some(a), Some(b)) => deep_equal(a, b),
            (None, None) => true,
            _ => false,
        };
        let unchanged_saved = match (&exists, has) {
            (Some(a), Some(b)) => deep_equal(a, b),
            (None, None) => true,
            _ => false,
        };
        if unchanged_edit || unchanged_saved { continue; }
        if let (Some(Value::Object(a)), Some(Value::Object(b)), Some(Value::Object(c))) = (had, has, exists.as_ref()) {
            let mut child = c.clone();
            apply_changes(a, b, &mut child, &format!("{prefix}{key}."))?;
            current.insert(key, Value::Object(child));
        } else {
            let old_saved_ok = match (had, &exists) {
                (Some(a), Some(b)) => deep_equal(a, b),
                (None, None) => true,
                _ => false,
            };
            if had.is_some() != exists.is_some() || !old_saved_ok {
                return Err(OpError::new("IO", format!("设置已被另一处更改，请重新读取后再保存：{prefix}{key}")));
            }
            if has.is_none() {
                current.remove(&key);
            } else {
                current.insert(key, has.cloned().unwrap_or(Value::Null));
            }
        }
    }
    Ok(())
}


fn fill_defaults(default: &Value, target: &mut Value) {
    match (default, target) {
        (Value::Object(def_map), Value::Object(tgt_map)) => {
            for (key, def_value) in def_map {
                if let Some(tgt_value) = tgt_map.get_mut(key) {
                    fill_defaults(def_value, tgt_value);
                } else {
                    tgt_map.insert(key.clone(), def_value.clone());
                }
            }
        }
        _ => {}
    }
}

fn merge_settings(baseline: &str, edited: &str, latest: &str) -> OpResult<String> {
    let before: Value = serde_json::from_str(baseline).map_err(|e| OpError::new("J", e.to_string()))?;
    let after: Value = serde_json::from_str(edited).map_err(|e| OpError::new("J", e.to_string()))?;
    let mut merged: Value = serde_json::from_str(latest).map_err(|e| OpError::new("J", e.to_string()))?;
    let (Some(b), Some(a), Some(c)) = (before.as_object(), after.as_object(), merged.as_object_mut()) else {
        return Err(OpError::new("J", "设置合并输入必须是对象。"));
    };
    apply_changes(b, a, c, "")?;
    normalize_settings(&mut merged)?;
    serde_json::to_string(&merged).map_err(|e| OpError::new("J", e.to_string()))
}

fn op_merge(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let result = merge_settings(req_str(p, "baselineJson")?, req_str(p, "editedJson")?, req_str(p, "latestJson")?)?;
        Ok(json!({"json": result}))
    })())
}

fn strike_now() -> String {
    let millis = now_ms();
    let secs = (millis / 1000) as i64;
    let ms = (millis % 1000) as u32;
    let days = secs.div_euclid(86400);
    let rem = secs.rem_euclid(86400);
    let h = rem / 3600;
    let m = (rem % 3600) / 60;
    let s = rem % 60;
    // civil_from_days (Howard Hinnant)
    let z = days + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = z - era * 146097;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let mo = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if mo <= 2 { y + 1 } else { y };
    format!("{year:04}{mo:02}{d:02}-{h:02}{m:02}{s:02}-{ms:03}")
}

fn acquire_lock(dir: &Path) -> OpResult<PathBuf> {
    let lock_path = dir.join(".settings.lock");
    let start = Instant::now();
    loop {
        match OpenOptions::new().write(true).create_new(true).open(&lock_path) {
            Ok(_) => return Ok(lock_path),
            Err(e) => {
                let code = e.raw_os_error().unwrap_or(0);
                let retryable = matches!(code, 32 | 80 | 183) || e.kind() == std::io::ErrorKind::AlreadyExists;
                if retryable && start.elapsed() < Duration::from_millis(5000) {
                    std::thread::sleep(Duration::from_millis(10));
                    continue;
                }
                return Err(OpError::new("IO", format!("无法取得设置写入锁：{e}")));
            }
        }
    }
}

fn write_settings_atomic(path: &Path, json: &str) -> OpResult<()> {
    if json.len() > MAX_SETTINGS {
        return Err(OpError::new("I", "设置结果过大，原文件未改动。"));
    }
    let dir = path.parent().unwrap_or(Path::new("."));
    let temp = dir.join(format!(".settings-{}.tmp", new_guid().replace('-', "")));
    let result = (|| -> OpResult<()> {
        let mut file = OpenOptions::new().write(true).create_new(true).open(&temp).map_err(OpError::io)?;
        file.write_all(json.as_bytes()).map_err(OpError::io)?;
        if json.len() > MAX_SETTINGS {
            return Err(OpError::new("I", "设置结果过大，原文件未改动。"));
        }
        file.flush().map_err(OpError::io)?;
        file.sync_all().map_err(OpError::io)?;
        drop(file);
        fs::rename(&temp, path).map_err(|e| OpError::new(if e.kind() == std::io::ErrorKind::PermissionDenied { "U" } else { "IO" }, e.to_string()))?;
        Ok(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temp);
    }
    result
}

fn pretty_json(value: &Value) -> String {
    serde_json::to_string_pretty(value).unwrap_or_else(|_| "{}".into())
}

fn op_store_commit(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let path = PathBuf::from(req_str(p, "path")?);
        let mut candidate_text = req_str(p, "candidateJson")?.to_string();
        let baseline = opt_str(p, "baselineJson");
        let default_json = opt_str(p, "defaultJson").unwrap_or("{}");
        let candidate_value: Value = serde_json::from_str(&candidate_text).map_err(|e| OpError::new("J", e.to_string()))?;
        let version = candidate_value.get("Version").and_then(Value::as_i64).unwrap_or(1);
        if version != 1 {
            return Err(OpError::new("I", "不能保存不支持的设置版本。"));
        }
        let dir = path.parent().map(Path::to_path_buf).unwrap_or_else(|| PathBuf::from("."));
        fs::create_dir_all(&dir).map_err(OpError::io)?;
        let lock_path = acquire_lock(&dir)?;
        let outcome = (|| -> OpResult<String> {
            if path.is_dir() {
                return Err(OpError::new("IO", "设置文件路径已被目录占用。"));
            }
            if let Some(base_text) = baseline {
                let latest = match read_settings_file(&path, Some(default_json))? {
                    Some(text) => {
                        let mut latest_value: Value = serde_json::from_str(&text).map_err(|e| OpError::new("J", e.to_string()))?;
                        let default_value: Value = serde_json::from_str(default_json).map_err(|e| OpError::new("J", e.to_string()))?;
                        fill_defaults(&default_value, &mut latest_value);
                        normalize_settings(&mut latest_value)?;
                        serde_json::to_string(&latest_value).map_err(|e| OpError::new("J", e.to_string()))?
                    }
                    None => default_json.to_string(),
                };
                candidate_text = merge_settings(base_text, &candidate_text, &latest)?;
            } else {
                let mut value: Value = serde_json::from_str(&candidate_text).map_err(|e| OpError::new("J", e.to_string()))?;
                normalize_settings(&mut value)?;
                candidate_text = serde_json::to_string(&value).map_err(|e| OpError::new("J", e.to_string()))?;
            }
            let mut value_for_write: Value = serde_json::from_str(&candidate_text).map_err(|e| OpError::new("J", e.to_string()))?;
            normalize_settings(&mut value_for_write)?;
            let pretty = pretty_json(&value_for_write);
            write_settings_atomic(&path, &pretty)?;
            Ok(serde_json::to_string(&value_for_write).map_err(|e| OpError::new("J", e.to_string()))?)
        })();
        let _ = fs::remove_file(&lock_path);
        let json = outcome?;
        Ok(json!({"json": json}))
    })())
}

fn tracked_paths() -> [&'static str; 8] {
    [
        "settings.json", "bosskey.json",
        "photo-layout-orientation.json", "photo-layout-watermark.json", "photo-layout-export-settings.json",
        "asset-parser/history.json", "asset-parser/auth.dpapi", "manifest.json",
    ]
}

// ---------- tool / accent / shell / font ----------

fn op_resolve_mpv(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let text = req_str(p, "settingsJson")?;
        let value: Value = serde_json::from_str(text).map_err(|e| OpError::new("J", e.to_string()))?;
        let Some(map) = value.as_object() else { return Ok(json!({"path": Value::Null})) };
        Ok(json!({"path": resolve_mpv_from(map)}))
    })())
}

fn op_normalize_mpv(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let text = req_str(p, "settingsJson")?;
        let mut value: Value = serde_json::from_str(text).map_err(|e| OpError::new("J", e.to_string()))?;
        let Some(map) = value.as_object_mut() else { return Err(OpError::new("J", "设置根节点必须是对象。")) };
        normalize_mpv_path(map);
        Ok(json!({"json": serde_json::to_string(&value).map_err(|e| OpError::new("J", e.to_string()))?}))
    })())
}

fn op_save_mpv(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let path = req_str(p, "path")?;
        let full = full_path_windows(path).ok_or_else(|| OpError::new("A", "路径不能为空。"))?;
        Ok(json!({"path": full}))
    })())
}

fn op_accent_try(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let input = opt_str(p, "input");
        match accent_try(input) {
            Some(value) => Ok(json!({"ok": true, "normalized": value})),
            None => Ok(json!({"ok": false, "normalized": ""})),
        }
    })())
}

fn op_accent_normalize(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        Ok(json!({"value": accent_normalize(opt_str(p, "input"), opt_str(p, "fallback"))}))
    })())
}

fn op_accent_rgb(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let normalized = accent_normalize(opt_str(p, "value"), Some("#0067C0"));
        let rgb = u32::from_str_radix(&normalized[1..], 16).map_err(|e| OpError::new("A", e.to_string()))?;
        Ok(json!({"rgb": rgb}))
    })())
}

fn op_shell_autostart(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let args = p.get("arguments").and_then(Value::as_array).cloned().unwrap_or_default();
        let matched = args.iter().any(|v| v.as_str().map(|s| s.eq_ignore_ascii_case("--startup")).unwrap_or(false));
        Ok(json!({"value": matched}))
    })())
}

fn op_shell_hidden(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let start_minimized = p.get("startMinimized").and_then(Value::as_bool).unwrap_or(false);
        let tray = p.get("trayAvailable").and_then(Value::as_bool).unwrap_or(false);
        let args = p.get("arguments").and_then(Value::as_array).cloned().unwrap_or_default();
        let auto = args.iter().any(|v| v.as_str().map(|s| s.eq_ignore_ascii_case("--startup")).unwrap_or(false));
        Ok(json!({"value": tray && start_minimized && auto}))
    })())
}

fn op_shell_close(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let minimize = p.get("minimizeToTrayOnClose").and_then(Value::as_bool).unwrap_or(false);
        let tray = p.get("trayAvailable").and_then(Value::as_bool).unwrap_or(false);
        let exit = p.get("exitRequested").and_then(Value::as_bool).unwrap_or(false);
        Ok(json!({"value": minimize && tray && !exit}))
    })())
}

fn op_font_normalize(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        Ok(json!({"value": font_normalize(opt_str(p, "value"))}))
    })())
}

// ---------- legacy migration ----------

fn chord_valid(modifiers: u32, key: u32) -> bool {
    (modifiers & !15) == 0
        && (8..=0xFE).contains(&key)
        && !matches!(key, 0x10 | 0x11 | 0x12 | 0x1B | 0x5B | 0x5C | 0x7B | 0xA0 | 0xA1 | 0xA2 | 0xA3 | 0xA4 | 0xA5)
        && (modifiers != 0 || (0x70..=0x87).contains(&key))
}

fn jstr<'a>(obj: &'a Map<String, Value>, key: &str, default: &'a str) -> &'a str {
    obj.get(key).and_then(Value::as_str).unwrap_or(default)
}
fn jbool(obj: &Map<String, Value>, key: &str, default: bool) -> bool {
    obj.get(key).and_then(Value::as_bool).unwrap_or(default)
}
fn ji64(obj: &Map<String, Value>, key: &str, default: i64) -> i64 {
    obj.get(key).and_then(Value::as_i64).unwrap_or(default)
}

fn has_recovery_state(value: &Value) -> bool {
    match value {
        Value::Array(items) => items.iter().any(has_recovery_state),
        Value::Object(map) => {
            for (k, v) in map {
                if k == "HiddenSession" && v.as_bool() == Some(true) { return true; }
                if matches!(k.as_str(), "LastHiddenWindows" | "HiddenTrayIcons" | "HiddenAudioSessions")
                    && v.as_array().map(|a| !a.is_empty()).unwrap_or(false) { return true; }
                if has_recovery_state(v) { return true; }
            }
            false
        }
        _ => false,
    }
}

fn legacy_plan(original: &str, source_path: &str) -> OpResult<Value> {
    let root: Value = serde_json::from_str(original).map_err(|e| OpError::new("J", e.to_string()))?;
    let Some(root_obj) = root.as_object() else { return Err(OpError::new("I", "旧设置版本未知，保留原文件；请先用原版本检查设置。")); };
    let settings_version = match root_obj.get("SettingsVersion") {
        Some(Value::Number(n)) => n.as_i64(),
        Some(_) => return Err(OpError::new("J", "旧设置 SettingsVersion 格式无效。")),
        None => return Err(OpError::new("I", "旧设置版本未知，保留原文件；请先用原版本检查设置。")),
    };
    if settings_version != Some(1) {
        return Err(OpError::new("I", "旧设置版本未知，保留原文件；请先用原版本检查设置。"));
    }
    // Legacy AppSettings deserialization requires nested sections when present to be objects; absent uses defaults.
    for key in ["Appearance", "Startup", "Tools", "Sorter", "Resolve", "BossKeyGuard", "WindowState"] {
        if let Some(v) = root_obj.get(key) { if !v.is_object() { return Err(OpError::new("J", format!("旧设置 {key} 格式无效。"))); } }
    }
    let empty = Map::new();
    let appearance = root_obj.get("Appearance").and_then(Value::as_object).unwrap_or(&empty);
    let startup = root_obj.get("Startup").and_then(Value::as_object).unwrap_or(&empty);
    let tools = root_obj.get("Tools").and_then(Value::as_object).unwrap_or(&empty);
    let sorter = root_obj.get("Sorter").and_then(Value::as_object).unwrap_or(&empty);
    let resolve = root_obj.get("Resolve").and_then(Value::as_object).unwrap_or(&empty);
    let boss_guard = root_obj.get("BossKeyGuard").and_then(Value::as_object).unwrap_or(&empty);
    let window_state = root_obj.get("WindowState").and_then(Value::as_object).unwrap_or(&empty);


    let mut record = Map::new();
    set_str(&mut record, "SourcePath", source_path);
    set_str(&mut record, "OriginalJson", original);
    let mut hotkey_needs_rebind = false;
    let mut modifiers: u32 = 3;
    let mut key: u32 = 0x48;
    let mut bindings: Vec<Value> = Vec::new();
    let mut pending: Vec<Value> = Vec::new();
    let boss_raw = root_obj.get("BossKeyRaw").and_then(Value::as_str).unwrap_or("");
    if !boss_raw.trim().is_empty() {
        let boss: Value = serde_json::from_str(boss_raw).map_err(|e| OpError::new("J", e.to_string()))?;
        let Some(boss_obj) = boss.as_object() else {
            return Err(OpError::new("I", "旧老板键版本未知，保留完整原配置；请先用原版本升级。"));
        };
        let bv = match boss_obj.get("SettingsVersion") {
            Some(Value::Number(n)) => n.as_i64(),
            Some(_) => return Err(OpError::new("J", "旧老板键 SettingsVersion 格式无效。")),
            None => None,
        };
        if bv != Some(5) {
            return Err(OpError::new("I", "旧老板键版本未知，保留完整原配置；请先用原版本升级。"));
        }
        if has_recovery_state(&boss) {
            return Err(OpError::new("I", "旧老板键仍有未释放隐藏／托盘／音频记录，拒绝完成迁移。请先用原来安装的旧版本恢复并正常退出；若旧版已不可用，请保留旧目录并取得旧版恢复包，不要删除或清空账本。"));
        }
        if let Some(hotkey) = boss_obj.get("Hotkey") {
            if !hotkey.is_null() {
                let hk = hotkey.as_object().ok_or_else(|| OpError::new("J", "旧老板键 Hotkey 格式无效。"))?;
                let m = hk.get("Modifiers").and_then(Value::as_u64).ok_or_else(|| OpError::new("J", "旧老板键 Modifiers 无效。"))? as u32;
                let k = hk.get("Key").and_then(Value::as_u64).ok_or_else(|| OpError::new("J", "旧老板键 Key 无效。"))? as u32;
                modifiers = m;
                key = k;
                hotkey_needs_rebind = !chord_valid(modifiers, key);
            }
        }
        if let Some(windows) = boss_obj.get("BoundWindows") {
            if !windows.is_null() {
                let arr = windows.as_array().ok_or_else(|| OpError::new("J", "旧老板键 BoundWindows 格式无效。"))?;
                let max_exceeded = arr.len() > 64;
                for (index, window) in arr.iter().enumerate() {
                    let w_obj = window.as_object();
                    let text = |name: &str| -> String {
                        w_obj.and_then(|o| o.get(name)).and_then(Value::as_str).unwrap_or("").to_string()
                    };
                    let num_i32 = |name: &str| -> i32 {
                        w_obj.and_then(|o| o.get(name)).and_then(Value::as_i64).and_then(|v| i32::try_from(v).ok()).unwrap_or(0)
                    };
                    let num_i64 = |name: &str| -> i64 {
                        w_obj.and_then(|o| o.get(name)).and_then(Value::as_i64).unwrap_or(0)
                    };
                    let process_path = text("ProcessPath");
                    let title = text("Title");
                    let class_name = text("ClassName");
                    let process_id = num_i32("ProcessId");
                    let start_ticks = num_i64("ProcessStartTimeUtcTicks");
                    let handle = num_i64("Hwnd");
                    let id_hex = new_guid().replace('-', "");
                    let valid_binding = id_hex.len() == 32
                        && process_id > 0 && start_ticks > 0 && start_ticks <= 3_155_378_975_999_999_999
                        && handle >= 0 && !process_path.trim().is_empty() && process_path.len() <= 1024
                        && !process_path.contains('\0') && title.len() <= 512
                        && !class_name.is_empty() && class_name.len() <= 256;
                    let fully_qualified = {
                        let b = process_path.as_bytes();
                        (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/'))
                            || process_path.starts_with("\\\\")
                    };
                    let reason = if max_exceeded {
                        "旧清单超过64项，请显式选择当前需要的窗口重新绑定。".to_string()
                    } else if !valid_binding || !fully_qualified {
                        "身份不完整（需完整路径、PID、启动时间及类名），不猜配当前窗口。".to_string()
                    } else { String::new() };
                    if reason.is_empty() {
                        bindings.push(json!({
                            "Id": id_hex,
                            "ProcessPath": process_path,
                            "Title": title,
                            "ClassName": class_name,
                            "ProcessId": process_id,
                            "ProcessStartTicks": start_ticks,
                            "Handle": handle
                        }));
                    } else {
                        pending.push(json!({
                            "Index": index,
                            "Reason": reason,
                            "Title": title,
                            "ProcessPath": process_path,
                            "Original": window.clone(),
                            "ResolvedBindingId": ""
                        }));
                    }
                }
            }
        }
    }
    record.insert("HotkeyNeedsRebind".into(), json!(hotkey_needs_rebind));
    record.insert("StartupHandoffPending".into(), json!(jbool(startup, "StartWithWindows", false)));
    record.insert("PendingBindings".into(), Value::Array(pending));
    let candidate = json!({
        "Version": 2,
        "Modifiers": modifiers,
        "Key": key,
        "Bindings": bindings,
        "Options": {
            "RestoreOnExit": true,
            "HideSelf": false,
            "HideTray": jbool(boss_guard, "HideTray", false),
            "MatchByProcessName": false,
            "PauseMedia": true
        }
    });
    record.insert("BossKeyCandidate".into(), candidate);

    let resolve_draft = jstr(resolve, "DraftRoot", "").to_string();
    let resolve_out = json!({
        "DraftRoot": resolve_draft,
        "TimecodeMode": ji64(resolve, "TimecodeMode", 0),
        "OutputDirectory": jstr(resolve, "OutputDirectory", ""),
        "OpenOutputAfterConvert": jbool(resolve, "OpenOutputAfterConvert", true)
    });
    let tools_out = json!({
        "PythonPath": jstr(tools, "PythonPath", ""),
        "FfprobePath": jstr(tools, "FfprobePath", ""),
        "FfmpegPath": jstr(tools, "FfmpegPath", ""),
        "MpvPath": jstr(tools, "MpvPath", ""),
        "ParseVideoPath": jstr(tools, "ParseVideoPath", "")
    });
    let sorter_out = json!({
        "LastRoot": jstr(sorter, "LastRoot", ""),
        "LastManifestPath": jstr(sorter, "LastManifestPath", ""),
        "OrientationMode": ji64(sorter, "OrientationMode", 0),
        "SortByOrientation": jbool(sorter, "SortByOrientation", false),
        "DryRun": jbool(sorter, "DryRun", false),
        "FfprobePath": jstr(sorter, "FfprobePath", ""),
        "GroupMode": ji64(sorter, "GroupMode", 0),
        "Workers": ji64(sorter, "Workers", 32),
        "AccurateSamples": ji64(sorter, "AccurateSamples", 5),
        "OnnxModelPath": jstr(sorter, "OnnxModelPath", ""),
        "FfmpegPath": jstr(sorter, "FfmpegPath", ""),
        "EnableDirectMl": jbool(sorter, "EnableDirectMl", true),
        "DeleteOriginalsAfterVerify": jbool(sorter, "DeleteOriginalsAfterVerify", false),
        "FixWrongRotation": jbool(sorter, "FixWrongRotation", false),
        "HorizontalFolderName": jstr(sorter, "HorizontalFolderName", "横版素材"),
        "VerticalFolderName": jstr(sorter, "VerticalFolderName", "竖版素材")
    });
    let w_width = window_state.get("Width").and_then(Value::as_f64).unwrap_or(0.0);
    let w_height = window_state.get("Height").and_then(Value::as_f64).unwrap_or(0.0);
    let shell = if w_width > 0.0 && w_height > 0.0 {
        json!({
            "LastPage": "home",
            "Width": w_width,
            "Height": w_height,
            "Maximized": jbool(window_state, "Maximized", false),
            "NarrowPaneOpen": false
        })
    } else {
        json!({
            "LastPage": "home",
            "Width": 1180.0,
            "Height": 800.0,
            "Maximized": false,
            "NarrowPaneOpen": false
        })
    };
    let mut result = json!({
        "Version": 1,
        "ThemeMode": jstr(appearance, "ThemeMode", "System"),
        "FollowAccentColor": jbool(appearance, "FollowAccentColor", true),
        "CustomAccentColor": jstr(appearance, "CustomAccentColor", "#0067C0"),
        "UiFontFamily": "",
        "GpuAccelerationEnabled": true,
        "OnnxModelPath": "",
        "OnnxRuntimePath": "",
        "ToolInstallations": {},
        "Startup": {
            "StartWithWindows": false,
            "StartMinimized": jbool(startup, "StartMinimized", false),
            "MinimizeToTrayOnClose": jbool(startup, "MinimizeToTrayOnClose", true)
        },
        "Tools": tools_out,
        "SorterOpenOutputFolder": true,
        "IngestOpenOutputFolder": true,
        "IngestCopyXml": false,
        "IngestCopyAndSort": true,
        "Sorter": sorter_out,
        "Shell": shell,
        "Resolve": resolve_out,
        "Workspace": {
            "DraftRoot": resolve_draft,
            "IngestDestinationRoot": "",
            "IngestPathTemplate": "{年份}{月份}\\{年份}{月份}{日期}",
            "LastSelectedDraft": "",
            "LutPath": "",
            "LutFolder": "",
            "ReferencePath": "",
            "FavoriteLuts": [],
            "RecentLuts": []
        },
        "Updates": {
            "AutoCheckUpdates": true,
            "AutoInstallUpdates": false,
            "CheckIntervalHours": 6,
            "Channel": "Stable",
            "SkippedVersion": ""
        },
        "Watermark": {
            "ActivePresetId": "00000000-0000-0000-0000-000000000000",
            "Presets": [],
            "UseCustomOutputDirectory": false,
            "CustomOutputDirectory": "",
            "OutputFormat": 0,
            "JpegQuality": 95,
            "KeepMetadata": false,
            "OpenOutputAfterExport": false
        },
        "FormatConvert": {
            "OutputDirectory": "",
            "OpenOutputFolderAfterConvert": true,
            "PreferredAudioTarget": "",
            "PreferredVideoTarget": "",
            "PreferredImageTarget": "",
            "PreferredEncryptedTarget": "restore"
        },
        "AiAccess": {"Enabled": false},
        "LegacyMigration": Value::Object(record)
    });
    normalize_settings(&mut result)?;
    Ok(result)
}

fn op_legacy_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let plan = legacy_plan(req_str(p, "original")?, req_str(p, "sourcePath")?)?;
        Ok(json!({"json": pretty_json(&plan)}))
    })())
}

fn op_legacy_import(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let source = PathBuf::from(req_str(p, "sourcePath")?);
        let dest_dir = PathBuf::from(req_str(p, "destinationDirectory")?);
        let destination = dest_dir.join("settings.json");
        if destination.exists() || dest_dir.join("bosskey.json").exists() {
            return Ok(json!({"imported": false}));
        }
        let original = match fs::read(&source) {
            Ok(bytes) => {
                if bytes.len() > 1024 * 1024 {
                    return Err(OpError::new("I", "旧配置超过迁移上限，原件保留，未完成迁移。"));
                }
                match String::from_utf8(bytes) {
                    Ok(s) => s,
                    Err(e) => return Err(OpError::new("J", e.to_string())),
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(json!({"imported": false})),
            Err(e) => return Err(OpError::io(e)),
        };
        let candidate = legacy_plan(&original, &req_str(p, "sourcePath")?)?;
        fs::create_dir_all(&dest_dir).map_err(OpError::io)?;
        let temp = dest_dir.join(format!(".migration-{}.tmp", new_guid().replace('-', "")));
        let result = (|| -> OpResult<()> {
            let pretty = pretty_json(&candidate);
            if pretty.len() > MAX_SETTINGS {
                return Err(OpError::new("I", "迁移结果超过设置上限，旧原件保留，未完成迁移。"));
            }
            let mut file = OpenOptions::new().write(true).create_new(true).open(&temp).map_err(OpError::io)?;
            file.write_all(pretty.as_bytes()).map_err(OpError::io)?;
            file.sync_all().map_err(OpError::io)?;
            drop(file);
            fs::rename(&temp, &destination).map_err(|e| OpError::new("IO", e.to_string()))?;
            Ok(())
        })();
        if result.is_err() { let _ = fs::remove_file(&temp); }
        result?;
        Ok(json!({"imported": true}))
    })())
}

// ---------- config home ----------

fn read_json_object_file(path: &Path, max: u64) -> Option<Value> {
    let meta = fs::metadata(path).ok()?;
    if meta.len() == 0 || meta.len() > max { return None; }
    let text = fs::read_to_string(path).ok()?;
    let value: Value = serde_json::from_str(&text).ok()?;
    if value.is_object() { Some(value) } else { None }
}

fn is_legacy_wpf_settings(path: &Path) -> bool {
    let Some(obj) = read_json_object_file(path, MAX_SETTINGS as u64) else { return false; };
    let map = obj.as_object().unwrap();
    map.contains_key("SettingsVersion") && !map.contains_key("Version")
}

fn is_valid_winui_settings(path: &Path) -> bool {
    let Some(obj) = read_json_object_file(path, MAX_SETTINGS as u64) else { return false; };
    obj.get("Version").and_then(Value::as_i64) == Some(1)
}

fn copy_atomically(source: &Path, destination: &Path) -> OpResult<()> {
    if let Some(parent) = destination.parent() { fs::create_dir_all(parent).map_err(OpError::io)?; }
    let temp = destination.with_file_name(format!(
        "{}.{}.tmp",
        destination.file_name().and_then(|s| s.to_str()).unwrap_or("file"),
        new_guid().replace('-', "")
    ));
    let result = (|| -> OpResult<()> {
        fs::copy(source, &temp).map_err(OpError::io)?;
        fs::rename(&temp, destination).map_err(|e| OpError::new(if e.kind() == std::io::ErrorKind::PermissionDenied { "U" } else { "IO" }, e.to_string()))?;
        Ok(())
    })();
    if result.is_err() { let _ = fs::remove_file(&temp); }
    result
}

fn backup_legacy_file(target_dir: &Path, source: &Path) -> OpResult<PathBuf> {
    let backup_dir = target_dir.join("backups");
    fs::create_dir_all(&backup_dir).map_err(OpError::io)?;
    let backup_path = backup_dir.join(format!("settings.legacy-v1-{}.json", strike_now()));
    copy_atomically(source, &backup_path)?;
    Ok(backup_path)
}

fn op_home_consolidate(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let target_raw = req_str(p, "targetDir")?;
        if target_raw.trim().is_empty() { return Ok(json!({"notice": Value::Null})); }
        let target_full = full_path_windows(target_raw).ok_or_else(|| OpError::new("A", "目标路径无效。"))?;
        let target = PathBuf::from(&target_full);
        let legacy_opt = opt_str(p, "legacyWinUiDir").and_then(|s| if s.trim().is_empty() { None } else { Some(s) });
        let legacy = legacy_opt.and_then(full_path_windows).map(PathBuf::from)
            .filter(|l| l.to_string_lossy().to_lowercase() != target_full.to_lowercase());
        fs::create_dir_all(&target).map_err(OpError::io)?;
        let target_settings = target.join("settings.json");
        let target_bosskey = target.join("bosskey.json");
        let legacy_settings = legacy.as_ref().map(|l| l.join("settings.json"));
        let legacy_bosskey = legacy.as_ref().map(|l| l.join("bosskey.json"));
        if !target_settings.exists() {
            if let Some(ls) = legacy_settings.as_ref().filter(|p| p.exists()) {
                copy_atomically(ls, &target_settings)?;
                if let Some(lb) = legacy_bosskey.as_ref().filter(|p| p.exists()) {
                    if !target_bosskey.exists() { copy_atomically(lb, &target_bosskey)?; }
                }
                return Ok(json!({"notice": format!("已将旧目录配置迁入 {target_full}（原文件保留未删）。")}));
            }
            return Ok(json!({"notice": Value::Null}));
        }
        if is_legacy_wpf_settings(&target_settings) {
            if let Some(ls) = legacy_settings.as_ref().filter(|p| p.exists() && is_valid_winui_settings(p)) {
                backup_legacy_file(&target, &target_settings)?;
                copy_atomically(ls, &target_settings)?;
                if let Some(lb) = legacy_bosskey.as_ref().filter(|p| p.exists()) {
                    if !target_bosskey.exists() { copy_atomically(lb, &target_bosskey)?; }
                }
                return Ok(json!({"notice": format!("检测到旧版配置与较新 WinUI 配置，已迁入 {target_full} 并备份旧版文件。")}));
            }
            // In-place legacy WPF migration.
            let meta = fs::metadata(&target_settings).map_err(OpError::io)?;
            if meta.len() > 1024 * 1024 {
                return Err(OpError::new("I", "旧配置超过迁移上限，原件保留，未完成迁移。"));
            }
            let original = fs::read_to_string(&target_settings).map_err(|e| OpError::new("J", e.to_string()))?;
            let migrated = legacy_plan(&original, &target_settings.to_string_lossy())?;
            let backup_path = backup_legacy_file(&target, &target_settings)?;
            let temp = target.join(format!(".migration-{}.tmp", new_guid().replace('-', "")));
            let result = (|| -> OpResult<()> {
                let pretty = pretty_json(&migrated);
                let mut file = OpenOptions::new().write(true).create_new(true).open(&temp).map_err(OpError::io)?;
                file.write_all(pretty.as_bytes()).map_err(OpError::io)?;
                file.sync_all().map_err(OpError::io)?;
                drop(file);
                fs::rename(&temp, &target_settings).map_err(|e| OpError::new("IO", e.to_string()))?;
                Ok(())
            })();
            if result.is_err() { let _ = fs::remove_file(&temp); }
            result?;
            return Ok(json!({"notice": format!("已迁移旧版配置到当前格式，原文件已备份至 {}。请在老板键页核对窗口及热键。", backup_path.display())}));
        }
        if !target_bosskey.exists() {
            if let Some(lb) = legacy_bosskey.as_ref().filter(|p| p.exists()) {
                copy_atomically(lb, &target_bosskey)?;
                return Ok(json!({"notice": format!("已补迁老板键配置到 {target_full}（原文件保留未删）。")}));
            }
        }
        Ok(json!({"notice": Value::Null}))
    })())
}

include!("extra.rs");
