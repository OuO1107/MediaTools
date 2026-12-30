use regex::Regex;
use std::sync::OnceLock;

fn leading_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^(\d{4,6})").unwrap())
}
fn duplicate_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)(\s*-\s*副本(\s*\(\d+\))?|\s*-\s*Copy(\s*\(\d+\))?|\s*\(\d+\)|\s*（\d+）)+\s*$").unwrap())
}

fn is_ws(c: char) -> bool { c.is_whitespace() }

pub(crate) fn base_name(value: Option<&str>) -> String {
    let Some(raw) = value else { return String::new(); };
    if raw.chars().all(is_ws) { return String::new(); }
    let mut name = raw.to_owned();
    if name.contains('\\') || name.contains('/') {
        let original = name.clone();
        let mut trimmed = original.trim_end_matches(['\\', '/']).to_owned();
        if trimmed.is_empty() && (original.starts_with('/') || original.starts_with('\\')) { trimmed = "/".to_owned(); }
        name = trimmed.rsplit(['\\', '/']).next().unwrap_or("").to_owned();
    }
    let name = name.trim().to_owned();
    if name.is_empty() { return String::new(); }
    if let Some(captures) = leading_re().captures(&name) {
        let digits = captures.get(1).unwrap().as_str();
        let next = name[digits.len()..].chars().next();
        if !next.map(|c| c.is_ascii_digit()).unwrap_or(false) {
            return digits.to_owned();
        }
    }
    let stripped = duplicate_re().replace(&name, "").trim().to_owned();
    if stripped.is_empty() { name } else { stripped }
}

pub(crate) fn folder_for_category(category: i32) -> &'static str {
    match category {
        0 => "无法识别",
        1 => "横版素材",
        2 => "竖版素材",
        3 => "方版素材",
        5 => "需人工确认",
        _ => "其他",
    }
}

fn forbidden(c: char) -> bool { c.is_control() || matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') }

fn reserved_name(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or("").trim_end_matches(' ').to_uppercase();
    if matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL") { return true; }
    if stem.chars().count() == 4 && (stem.starts_with("COM") || stem.starts_with("LPT")) {
        let last = stem.chars().nth(3).unwrap();
        return "123456789¹²³".contains(last);
    }
    false
}

pub(crate) fn try_normalize(value: Option<&str>) -> (bool, String, String) {
    let normalized = value.unwrap_or("").trim().to_owned();
    if normalized.is_empty() { return (false, normalized, "子文件夹名不能为空。".to_owned()); }
    if normalized.chars().count() > 255 { return (false, normalized, "子文件夹名不能超过 255 个字符。".to_owned()); }
    if normalized == "." || normalized == ".." || normalized.ends_with(' ') || normalized.ends_with('.') {
        return (false, normalized, "子文件夹名不能使用 . / ..，也不能以空格或句点结尾。".to_owned());
    }
    if normalized.chars().any(forbidden) {
        return (false, normalized, "子文件夹名不能包含 \\ / : * ? \" < > | 或控制字符。".to_owned());
    }
    if reserved_name(&normalized) {
        return (false, normalized, "子文件夹名不能使用 Windows 保留名称。".to_owned());
    }
    (true, normalized, String::new())
}

pub(crate) fn normalize_folder(value: Option<&str>, fallback: &str) -> String {
    let (ok, normalized, _) = try_normalize(value);
    if ok { normalized } else { fallback.to_owned() }
}

pub(crate) fn coerce_folder(value: Option<&str>, fallback: &str) -> String {
    let name = value.unwrap_or("").trim().to_owned();
    if name.is_empty() || name.chars().count() > 255 || name == "." || name == ".."
        || name.ends_with(' ') || name.ends_with('.') || name.chars().any(forbidden)
    {
        return fallback.to_owned();
    }
    name
}

pub(crate) fn category_suffix(category: i32, horizontal: Option<&str>, vertical: Option<&str>) -> String {
    match category {
        1 => normalize_folder(horizontal, "横版素材"),
        2 => normalize_folder(vertical, "竖版素材"),
        other => folder_for_category(other).to_owned(),
    }
}

pub(crate) fn category_folder(batch: Option<&str>, category: i32, horizontal: Option<&str>, vertical: Option<&str>) -> String {
    format!("{}{}", base_name(batch), category_suffix(category, horizontal, vertical))
}

pub(crate) fn extension_of(path: &str) -> String {
    // Path.GetExtension semantics (including trailing dot and hidden file names).
    let name = path.rsplit(['\\', '/']).next().unwrap_or(path);
    match name.rfind('.') {
        Some(idx) if idx < name.len() => name[idx..].to_owned(),
        _ => String::new(),
    }
}

pub(crate) fn extension_folder(batch: Option<&str>, file_path: &str) -> String {
    let ext = extension_of(file_path);
    let ext = ext.trim_start_matches('.').to_lowercase();
    format!("{}{}", base_name(batch), ext)
}

pub(crate) fn is_video_bucket_suffix(folder: &str, horizontal: Option<&str>, vertical: Option<&str>) -> bool {
    if folder.is_empty() { return false; }
    let lower = folder.to_lowercase();
    [1, 2, 3].iter().any(|category| lower.ends_with(&category_suffix(*category, horizontal, vertical).to_lowercase()))
}
