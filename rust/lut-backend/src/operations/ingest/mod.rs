use crate::{Cancellation, Handler, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::ffi::{c_void, OsStr};
use std::fs::{File, OpenOptions};
use std::io::{Read, Write};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::MetadataExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle};
use std::path::{Path, PathBuf};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("ingest.template.resolve", template_resolve),
    ("ingest.suffix.sanitize", suffix_sanitize),
    ("ingest.suffix.resolve", suffix_resolve),
    ("ingest.suffix.extractroot", suffix_extract_root),
    ("ingest.sort.read", sort_read),
    ("ingest.verify.file", verify_file),
    ("ingest.copy.file", copy_file),
    ("ingest.scan", scan),
    ("ingest.locations.refresh", locations_refresh),
    ("ingest.copy.parallelism", copy_parallelism),
    ("ingest.copy.plan", copy_plan),
    ("ingest.retry.check", retry_check),
    ("ingest.retry.corrupt", retry_corrupt),
    ("ingest.manifest.write", manifest_write),
    ("ingest.manifest.load", manifest_load),
    ("ingest.session.mark_unfinished", mark_unfinished),
    ("ingest.locations.bind", locations_bind),
    ("ingest.locations.recover", locations_recover),
    ("ingest.coordinator.affected", coordinator_affected),
    ("ingest.batch.prepare", batch_prepare),
    ("ingest.batch.apply", batch_apply),
];

fn failure(message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(message.into())
}

fn value<T: Serialize>(data: T) -> Result<Value, ProcessingError> {
    serde_json::to_value(data).map_err(|error| failure(error.to_string()))
}

// ---------- destination path template ----------

const DEFAULT_TEMPLATE: &str = "{年份}{月份}\\{年份}{月份}{日期}";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TemplateRequest {
    root: String,
    template: Option<String>,
    year: i32,
    month: u32,
    day: u32,
    project: Option<String>,
}

fn normalize_template(template: Option<String>) -> String {
    let trimmed = template.unwrap_or_default().trim().to_owned();
    if trimmed.is_empty() {
        DEFAULT_TEMPLATE.to_owned()
    } else {
        trimmed
    }
}

fn is_valid_var(token: &str) -> bool {
    matches!(token, "{年份}" | "{月份}" | "{日期}" | "{项目}")
}

fn trim_project_separators(segment: &str) -> String {
    segment.trim_end_matches([' ', '-', '_']).to_owned()
}

fn sanitize_project(raw: &Option<String>) -> String {
    let source = raw.clone().unwrap_or_default();
    let mut output = String::with_capacity(source.len());
    for ch in source.chars() {
        let clean = if ch.is_control() || matches!(ch, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') {
            '_'
        } else {
            ch
        };
        if clean == '_' && output.ends_with('_') {
            continue;
        }
        output.push(clean);
    }
    output.trim().trim_matches(|c| c == '.' || c == ' ' || c == '_').trim().to_owned()
}

fn is_reserved_name(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or(name).trim().to_uppercase();
    if matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL") {
        return true;
    }
    let prefixes = ["COM", "LPT"];
    for prefix in prefixes {
        if let Some(rest) = stem.strip_prefix(prefix) {
            if matches!(rest, "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³") {
                return true;
            }
        }
    }
    false
}

fn validate_segment(segment: &str) -> Result<(), String> {
    if segment == "." || segment == ".." {
        return Err("收卡路径模板不能包含相对目录片段。".to_owned());
    }
    if segment.chars().count() > 255 {
        return Err("收卡路径模板中的目录名过长。".to_owned());
    }
    if segment.ends_with(' ') || segment.ends_with('.') {
        return Err("收卡路径模板中的目录名不能以空格或句点结尾。".to_owned());
    }
    if segment.chars().any(|c| c.is_control() || matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*')) {
        return Err("收卡路径模板包含 Windows 不支持的目录字符。".to_owned());
    }
    if is_reserved_name(segment) {
        return Err("收卡路径模板不能使用 Windows 保留设备名。".to_owned());
    }
    Ok(())
}

fn leaf_lower(path: &Path) -> String {
    path.file_name().and_then(OsStr::to_str).unwrap_or("").to_lowercase()
}

fn path_text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

fn template_resolve(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: TemplateRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    if request.root.trim().is_empty() {
        return Err(failure("收卡根目录不能为空。"));
    }
    let template = normalize_template(request.template);
    let mut tokens = Vec::new();
    let chars: Vec<char> = template.chars().collect();
    let mut index = 0;
    while index < chars.len() {
        if chars[index] == '}' {
            return Err(failure("收卡路径模板包含孤立的右花括号。"));
        }
        if chars[index] == '{' {
            let start = index;
            index += 1;
            while index < chars.len() && chars[index] != '}' && chars[index] != '{' {
                index += 1;
            }
            if index >= chars.len() || chars[index] != '}' {
                return Err(failure("收卡路径模板的变量缺少右花括号。"));
            }
            let token: String = chars[start..=index].iter().collect();
            if !is_valid_var(&token) {
                return Err(failure(format!("不支持的变量 {token}；可用变量：{{年份}}、{{月份}}、{{日期}}、{{项目}}。")));
            }
            tokens.push(token);
            index += 1;
            continue;
        }
        index += 1;
    }
    if template.starts_with('/') || template.starts_with('\\') || template.chars().nth(1) == Some(':') || Path::new(&template).is_absolute() {
        return Err(failure("收卡路径模板必须是根目录下的相对路径，不能以盘符或分隔符开头。"));
    }
    let safe_project = sanitize_project(&request.project);
    let uses_project = template.contains("{项目}");
    let year = request.year;
    let month = request.month;
    let day = request.day;
    let replace = |segment: &str| -> String {
        segment
            .replace("{年份}", &format!("{year:02}"))
            .replace("{月份}", &format!("{month:02}"))
            .replace("{日期}", &format!("{day:02}"))
            .replace("{项目}", &safe_project)
    };
    let mut segments: Vec<String> = template
        .split(['\\', '/'])
        .filter(|part| !part.is_empty())
        .map(|part| {
            let mut replaced = replace(part);
            if part.contains("{项目}") && safe_project.is_empty() {
                replaced = trim_project_separators(&replaced);
            }
            replaced
        })
        .filter(|part| !part.is_empty())
        .collect();
    if segments.is_empty() {
        return Err(failure("收卡路径模板不能为空。"));
    }
    for segment in &segments {
        validate_segment(segment).map_err(failure)?;
    }
    if !uses_project && !safe_project.is_empty() {
        let last = segments.last_mut().unwrap();
        let appended = if is_reserved_name(last) {
            format!("_{safe_project}")
        } else {
            format!("{last}_{safe_project}")
        };
        validate_segment(&appended).map_err(failure)?;
        *last = appended;
    }
    let mut resolved = PathBuf::from(request.root.trim());
    for segment in &segments {
        resolved.push(segment);
    }
    let resolved_text = path_text(&resolved);
    if resolved_text.len() > 260 && !resolved_text.starts_with(r"\\?\") {
        // Keep parity with .NET full path normalization without rejecting long paths on modern Windows.
    }
    let root_norm = request.root.trim().trim_end_matches(['\\', '/']).to_lowercase();
    let resolved_lower = resolved_text.trim_end_matches(['\\', '/']).to_lowercase();
    let inside = resolved_lower == root_norm
        || resolved_lower.starts_with(&(root_norm.clone() + "\\"))
        || resolved_lower.starts_with(&(root_norm + "/"));
    if !inside {
        return Err(failure("收卡路径模板不能越出收卡根目录。"));
    }
    value(serde_json::json!({ "path": resolved_text }))
}

// ---------- project suffix ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SuffixSanitizeRequest {
    suffix: Option<String>,
}

fn suffix_sanitize(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: SuffixSanitizeRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    value(serde_json::json!({ "suffix": sanitize_project(&request.suffix) }))
}

fn trim_dir_text(value: &str) -> String {
    let trimmed = value.trim_end_matches(['\\', '/']);
    if trimmed.len() == 2 && trimmed.ends_with(':') {
        format!("{trimmed}\\")
    } else if trimmed.is_empty() && (value.starts_with('\\') || value.starts_with('/')) {
        value.to_owned()
    } else {
        trimmed.to_owned()
    }
}

fn resolve_automatic(automatic: &str, custom: Option<&str>, suffix: &str) -> Result<(String, Option<String>), String> {
    let automatic = trim_dir_text(automatic);
    let auto_path = Path::new(&automatic);
    let month = auto_path.parent().map(|p| leaf_lower(p)).unwrap_or_default();
    let day = leaf_lower(auto_path);
    let auto_has_date = month.len() == 4 && month.chars().all(|c| c.is_ascii_digit())
        && day.len() == 6 && day.chars().all(|c| c.is_ascii_digit());
    let safe = suffix;
    let Some(custom) = custom else {
        let mut final_path = automatic.clone();
        if !safe.is_empty() {
            if day.is_empty() {
                let leaf = if is_reserved_name(safe) { format!("_{safe}") } else { safe.to_owned() };
                final_path = path_text(&auto_path.join(leaf));
            } else {
                let leaf = format!("{day}_{safe}");
                if leaf.chars().count() > 255 {
                    return Err("项目名称过长，请缩短后缀。".to_owned());
                }
                final_path = path_text(&auto_path.with_file_name(leaf));
            }
        }
        let explicit = if safe.is_empty() { None } else { Some(final_path.clone()) };
        return Ok((final_path, explicit));
    };
    let selected = trim_dir_text(custom);
    let selected_path = Path::new(&selected);
    let sel_parent = selected_path.parent().map(|p| leaf_lower(p)).unwrap_or_default();
    let sel_leaf = leaf_lower(selected_path);
    let resolved_date = sel_parent.len() == 4 && sel_parent.chars().all(|c| c.is_ascii_digit())
        && (sel_leaf.len() == 6 && sel_leaf.chars().all(|c| c.is_ascii_digit())
            || sel_leaf.len() > 7 && sel_leaf.chars().take(6).all(|c| c.is_ascii_digit()) && sel_leaf.as_bytes()[6] == b'_');
    if resolved_date {
        if !safe.is_empty() && sel_leaf.len() == 6 {
            let leaf = format!("{sel_leaf}_{safe}");
            if leaf.chars().count() > 255 {
                return Err("项目名称过长，请缩短后缀。".to_owned());
            }
            let explicit = path_text(&selected_path.with_file_name(leaf));
            return Ok((explicit.clone(), Some(explicit)));
        }
        return Ok((selected.clone(), Some(selected)));
    }
    let mut final_path = selected.clone();
    if auto_has_date {
        let day_name = if safe.is_empty() { day } else { format!("{day}_{safe}") };
        if day_name.chars().count() > 255 {
            return Err("项目名称过长，请缩短后缀。".to_owned());
        }
        final_path = path_text(&selected_path.join(month).join(day_name));
    } else if !safe.is_empty() {
        if sel_leaf.is_empty() {
            let leaf = if is_reserved_name(safe) { format!("_{safe}") } else { safe.to_owned() };
            final_path = path_text(&selected_path.join(leaf));
        } else {
            let leaf = format!("{sel_leaf}_{safe}");
            if leaf.chars().count() > 255 {
                return Err("项目名称过长，请缩短后缀。".to_owned());
            }
            final_path = path_text(&selected_path.with_file_name(leaf));
        }
    }
    Ok((final_path.clone(), Some(final_path)))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SuffixResolveRequest {
    automatic: String,
    custom: Option<String>,
    suffix: Option<String>,
}

fn suffix_resolve(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: SuffixResolveRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    if !Path::new(&request.automatic).is_absolute() {
        return Err(failure("自动目的地必须是完整路径。"));
    }
    if let Some(custom) = &request.custom {
        if !Path::new(custom).is_absolute() {
            return Err(failure("目的地必须是完整路径。"));
        }
    }
    let suffix = sanitize_project(&request.suffix);
    let (final_path, explicit) = resolve_automatic(&request.automatic, request.custom.as_deref(), &suffix).map_err(failure)?;
    value(serde_json::json!({ "finalPath": final_path, "explicitDestination": explicit }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExtractRequest {
    picked: String,
}

fn suffix_extract_root(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ExtractRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let trimmed = request.picked.trim();
    if trimmed.is_empty() || !Path::new(trimmed).is_absolute() {
        return Err(failure("目的地必须是完整路径。"));
    }
    let normalized = trim_dir_text(trimmed);
    let path = Path::new(&normalized);
    let parent = path.parent().map(|p| leaf_lower(p)).unwrap_or_default();
    let leaf = leaf_lower(path);
    let is_date = parent.len() == 4 && parent.chars().all(|c| c.is_ascii_digit())
        && (leaf.len() == 6 && leaf.chars().all(|c| c.is_ascii_digit())
            || leaf.len() > 7 && leaf.chars().take(6).all(|c| c.is_ascii_digit()) && leaf.as_bytes()[6] == b'_');
    if is_date {
        let month = path.parent();
        let base = month.and_then(|m| m.parent());
        let root = base.map(path_text).filter(|s| !s.is_empty()).unwrap_or_else(|| normalized.clone());
        value(serde_json::json!({ "root": root, "oneOff": normalized }))
    } else {
        value(serde_json::json!({ "root": normalized, "oneOff": serde_json::Value::Null }))
    }
}

// ---------- sorter result records ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SortReadRequest {
    path: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SortOutcome {
    source: String,
    copied: bool,
    error: String,
    target: String,
}

fn sort_read(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: SortReadRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    value(read_sort_record(&request.path, false)?)
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SortRecord {
    file_path: String,
    record_type: String,
    undo_supported: bool,
    root: String,
    message: String,
    files: Vec<SortOutcome>,
}

fn read_sort_record(path: &str, loading_manifest: bool) -> Result<SortRecord, String> {
    let bytes = std::fs::read(path).map_err(|error| error.to_string())?;
    let record: Value = serde_json::from_slice(&bytes).map_err(|error| error.to_string())?;
    let object = record.as_object().ok_or_else(|| "整理结果记录根节点无效。".to_owned())?;
    let record_type = object.get("RecordType").and_then(Value::as_str).unwrap_or("").to_owned();
    let undo_supported = match object.get("UndoSupported").and_then(Value::as_bool) {
        Some(value) => value,
        None if loading_manifest => false,
        None => return Err("整理结果缺少 UndoSupported。".into()),
    };
    let root = object.get("Root").and_then(Value::as_str).unwrap_or("").to_owned();
    let message = match object.get("Message").and_then(Value::as_str) {
        Some(text) if !text.trim().is_empty() => text.to_owned(),
        _ => "按后缀整理已结束".to_owned(),
    };
    let files = object.get("Files").and_then(Value::as_array).ok_or_else(|| "整理结果缺少 Files。".to_owned())?;
    let mut outcomes = Vec::with_capacity(files.len());
    for outcome in files {
        let item = outcome.as_object().ok_or_else(|| "整理结果条目无效。".to_owned())?;
        outcomes.push(SortOutcome {
            source: item.get("Source").and_then(Value::as_str).unwrap_or("").to_owned(),
            copied: match item.get("Copied").and_then(Value::as_bool) {
                Some(value) => value,
                None if loading_manifest => false,
                None => return Err("整理结果缺少 Copied。".into()),
            },
            error: item.get("Error").and_then(Value::as_str).unwrap_or("").to_owned(),
            target: item.get("Target").and_then(Value::as_str).unwrap_or("").to_owned(),
        });
    }
    Ok(SortRecord { file_path: path.to_owned(), record_type, undo_supported, root, message, files: outcomes })
}

// ---------- isolated-card enumeration ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ScanRequest {
    root: String,
    copy_xml: bool,
}

#[derive(Serialize, Default)]
#[serde(rename_all = "camelCase")]
struct ScanCounters {
    skipped_xml: i64,
    skipped_thumbnails: i64,
    skipped_system: i64,
    skipped_system_uncounted_directories: i64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ScannedEntry {
    source: String,
    relative_path: String,
    is_directory: bool,
    state: &'static str,
    source_size: i64,
    source_last_write_ticks: i64,
    error: String,
}

const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x10;
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;

fn relative_parts(relative: &str) -> Vec<&str> {
    relative.split(['\\', '/']).collect()
}

fn is_system_path(relative: &str) -> bool {
    let parts = relative_parts(relative);
    let is = |index: usize, value: &str| parts.get(index).is_some_and(|part| part.eq_ignore_ascii_case(value));
    is(0, ".nomedia") || is(0, "AVF_INFO") || is(0, "System Volume Information")
        || (is(0, "PRIVATE") && is(1, "DATABASE"))
        || (parts.len() == 3 && is(0, "PRIVATE") && is(1, "SONY") && is(2, "SONYCARD.IND"))
}

fn skip_attachment(counters: &mut ScanCounters, relative: &str, copy_xml: bool) -> bool {
    let parts = relative_parts(relative);
    let extension = Path::new(relative).extension().and_then(OsStr::to_str).unwrap_or("");
    if extension.eq_ignore_ascii_case("jpg")
        && parts.len() >= 4
        && parts[0].eq_ignore_ascii_case("PRIVATE")
        && parts[1].eq_ignore_ascii_case("M4ROOT")
        && parts[2].eq_ignore_ascii_case("THMBNL")
    {
        counters.skipped_thumbnails += 1;
        return true;
    }
    if !copy_xml && extension.eq_ignore_ascii_case("xml") {
        counters.skipped_xml += 1;
        return true;
    }
    false
}

fn check_cancel(cancel: &Cancellation) -> Result<(), ProcessingError> {
    cancel.check().map_err(|_| ProcessingError::Cancelled)
}

fn count_skipped_system(counters: &mut ScanCounters, directory: &Path, cancel: &Cancellation) -> Result<(), ProcessingError> {
    let entries = match std::fs::read_dir(directory) {
        Ok(entries) => entries,
        Err(_) => {
            counters.skipped_system_uncounted_directories += 1;
            return Ok(());
        }
    };
    for entry in entries {
        check_cancel(cancel)?;
        let entry = match entry {
            Ok(entry) => entry,
            Err(_) => {
                counters.skipped_system_uncounted_directories += 1;
                return Ok(());
            }
        };
        let metadata = match std::fs::symlink_metadata(entry.path()) {
            Ok(metadata) => metadata,
            Err(_) => {
                counters.skipped_system_uncounted_directories += 1;
                return Ok(());
            }
        };
        let attributes = metadata.file_attributes();
        if attributes & FILE_ATTRIBUTE_DIRECTORY != 0 && attributes & FILE_ATTRIBUTE_REPARSE_POINT == 0 {
            count_skipped_system(counters, &entry.path(), cancel)?;
        } else {
            counters.skipped_system += 1;
        }
    }
    Ok(())
}

fn scan_directory(root: &Path, directory: &Path, copy_xml: bool, counters: &mut ScanCounters,
    entries: &mut Vec<ScannedEntry>, cancel: &Cancellation) -> Result<bool, ProcessingError> {
    let mut complete = true;
    let iterator = match std::fs::read_dir(directory) {
        Ok(iterator) => iterator,
        Err(error) => {
            complete = false;
            let relative = directory.strip_prefix(root).unwrap_or(directory).to_string_lossy().into_owned();
            entries.push(ScannedEntry {
                source: path_text(directory), relative_path: relative, is_directory: true,
                state: "Failed", source_size: 0, source_last_write_ticks: 0,
                error: format!("目录枚举不完整：{error}"),
            });
            return Ok(complete);
        }
    };
    for entry in iterator {
        check_cancel(cancel)?;
        let entry = match entry {
            Ok(entry) => entry,
            Err(error) => {
                complete = false;
                let relative = directory.strip_prefix(root).unwrap_or(directory).to_string_lossy().into_owned();
                entries.push(ScannedEntry {
                    source: path_text(directory), relative_path: relative, is_directory: true,
                    state: "Failed", source_size: 0, source_last_write_ticks: 0,
                    error: format!("目录枚举不完整：{error}"),
                });
                break;
            }
        };
        let path = entry.path();
        let relative = path.strip_prefix(root).unwrap_or(&path).to_string_lossy().into_owned();
        let metadata = match std::fs::symlink_metadata(&path) {
            Ok(metadata) => metadata,
            Err(error) => {
                complete = false;
                entries.push(ScannedEntry {
                    source: path_text(&path), relative_path: relative, is_directory: false,
                    state: "Failed", source_size: 0, source_last_write_ticks: 0,
                    error: format!("无法读取文件属性：{error}"),
                });
                continue;
            }
        };
        let attributes = metadata.file_attributes();
        let is_directory = attributes & FILE_ATTRIBUTE_DIRECTORY != 0;
        let is_reparse = attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0;
        if is_system_path(&relative) {
            if is_directory && !is_reparse {
                count_skipped_system(counters, &path, cancel)?;
            } else {
                counters.skipped_system += 1;
            }
            continue;
        }
        if !is_directory && skip_attachment(counters, &relative, copy_xml) {
            continue;
        }
        if is_reparse {
            entries.push(ScannedEntry {
                source: path_text(&path), relative_path: relative, is_directory,
                state: "Unsupported", source_size: 0, source_last_write_ticks: 0,
                error: "不跟随重解析点；请人工核对卡内此项。".to_owned(),
            });
        } else if is_directory {
            complete &= scan_directory(root, &path, copy_xml, counters, entries, cancel)?;
        } else {
            entries.push(ScannedEntry {
                source: path_text(&path), relative_path: relative, is_directory: false,
                state: "Pending", source_size: metadata.len() as i64,
                source_last_write_ticks: (metadata.last_write_time() + DOTNET_EPOCH_OFFSET) as i64,
                error: String::new(),
            });
        }
    }
    Ok(complete)
}

fn scan(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ScanRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let root = PathBuf::from(&request.root);
    let mut counters = ScanCounters::default();
    let mut entries = Vec::new();
    let complete = scan_directory(&root, &root, request.copy_xml, &mut counters, &mut entries, cancel)?;
    value(serde_json::json!({
        "complete": complete,
        "skippedXml": counters.skipped_xml,
        "skippedThumbnails": counters.skipped_thumbnails,
        "skippedSystem": counters.skipped_system,
        "skippedSystemUncountedDirectories": counters.skipped_system_uncounted_directories,
        "entries": entries,
    }))
}

// ---------- final location projection (read-only sorter records) ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LocationsFileRequest {
    published_path: String,
    published_identity: String,
    final_paths: Vec<String>,
    candidates: Vec<LocationCandidateRequest>,
    bound_manifests: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LocationCandidateRequest {
    manifest: String,
    path: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LocationsRefreshRequest {
    manifest_paths: Vec<String>,
    directories: Vec<String>,
    files: Vec<LocationsFileRequest>,
    state_root: String,
}

fn eq_path(left: &str, right: &str) -> bool {
    left.eq_ignore_ascii_case(right)
}

fn trim_end_path(value: &str) -> String {
    let trimmed = value.trim_end_matches(['\\', '/']);
    if trimmed.len() == 2 && trimmed.as_bytes()[1] == b':' {
        format!("{trimmed}\\")
    } else {
        trimmed.to_owned()
    }
}

fn within_path(root: &str, path: &str) -> bool {
    if !Path::new(root).is_absolute() || !Path::new(path).is_absolute() { return false; }
    let root = trim_end_path(&root.replace('/', "\\")).to_lowercase();
    let path = trim_end_path(&path.replace('/', "\\")).to_lowercase();
    if root == path { return false; }
    if root.ends_with('\\') { path.starts_with(&root) } else { path.starts_with(&(root + "\\")) }
}

fn ensure_no_links(path: &str) -> Result<(), String> {
    let normalized = path.replace('/', "\\");
    let bytes = normalized.as_bytes();
    let mut start = 0usize;
    if bytes.len() >= 2 && bytes[1] == b':' { start = 3; }
    let start = start.min(normalized.len());
    let mut current = normalized[..start].to_owned();
    for part in normalized[start..].split('\\') {
        if part.is_empty() || part == "." { continue; }
        if !current.is_empty() && !current.ends_with('\\') { current.push('\\'); }
        current.push_str(part);
        match std::fs::symlink_metadata(&current) {
            Ok(meta) => {
                if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                    return Err(format!("拒绝经过符号链接／重解析点：{current}"));
                }
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(error) => return Err(error.to_string()),
        }
    }
    Ok(())
}

fn require_isolated(path: &str) -> Result<(), String> {
    if let Ok(root) = std::env::var("MEDIATOOLS_TEST_ROOT") {
        let path = full_lexical(path);
        if !root.trim().is_empty() && !within_path(&root, &path) && !eq_path(&trim_end_path(&root), &trim_end_path(&path)) {
            return Err("收卡路径超出隔离目录。".to_owned());
        }
    }
    Ok(())
}

fn root_key(root: &str) -> String {
    let normalized = trim_end_path(&root.replace('/', "\\")).to_lowercase();
    let digest = Sha256::digest(normalized.as_bytes());
    digest.iter().take(8).map(|byte| format!("{byte:02x}")).collect()
}

fn in_state_root(state_root: &str, sort_root: &str, manifest: &str) -> Result<bool, String> {
    if state_root.trim().is_empty() {
        return Err("隔离模式需要 TestRoot 内有效的 sorter-state 目录，不回退到正式状态目录。".to_owned());
    }
    let expected = PathBuf::from(trim_end_path(state_root)).join(root_key(sort_root));
    let expected_text = trim_end_path(&path_text(&expected));
    let mut current = Path::new(manifest).parent().map(|p| trim_end_path(&path_text(p)));
    for _ in 0..4 {
        let Some(directory) = current else { break; };
        if eq_path(&expected_text, &directory) { return Ok(true); }
        current = Path::new(&directory).parent().map(|p| trim_end_path(&path_text(p)));
    }
    Ok(false)
}

fn read_identity_path(path: &str) -> Result<String, String> {
    let handle = OwnedHandle::open(path, READ_DATA)?;
    handle.identity(path)
}

fn belongs_to_round(state_root: &str, sort_root: &str, manifest: &str) -> Result<bool, String> {
    if within_path(sort_root, manifest) { return Ok(true); }
    in_state_root(state_root, sort_root, manifest)
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LocationsFileResult {
    final_paths: Vec<String>,
    repairable_paths: Vec<String>,
    changed: bool,
}

fn locations_refresh(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: LocationsRefreshRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    match locations_refresh_inner(&request) {
        Ok(files) => value(serde_json::json!({ "ok": true, "error": "", "files": files })),
        Err(error) => value(serde_json::json!({ "ok": false, "error": error, "files": [] })),
    }
}

fn locations_refresh_inner(request: &LocationsRefreshRequest) -> Result<Vec<LocationsFileResult>, String> {
    let count = request.files.len();
    let mut paths: Vec<Vec<String>> = request.files.iter().map(|file| vec![file.published_path.clone()]).collect();
    let mut manifest_seen: Vec<String> = Vec::new();
    for manifest in &request.manifest_paths {
        if manifest_seen.iter().any(|seen| eq_path(seen, manifest)) { continue; }
        manifest_seen.push(manifest.clone());
        require_isolated(manifest)?;
        ensure_no_links(manifest)?;
        let bytes = std::fs::read(manifest).map_err(|error| error.to_string())?;
        let json: Value = serde_json::from_slice(&bytes).map_err(|error| error.to_string())?;
        let root = json.as_object().ok_or_else(|| "整理记录根节点无效。".to_owned())?;
        let sort_root = root.get("Root").and_then(Value::as_str).unwrap_or("").to_owned();
        let schema = root.get("SchemaVersion").and_then(Value::as_i64).ok_or_else(|| "整理记录缺少 SchemaVersion。".to_owned())?;
        let entries_json = root.get("Entries").and_then(Value::as_array).ok_or_else(|| "整理记录缺少 State 或 Entries。".to_owned())?;
        let state = root.get("State").and_then(Value::as_str).ok_or_else(|| "整理记录缺少 State 或 Entries。".to_owned())?.to_owned();
        let belongs = belongs_to_round(&request.state_root, &sort_root, manifest)?;
        let directory_matches = request.directories.iter().any(|directory| eq_path(directory, &sort_root) || within_path(&sort_root, directory));
        if !(matches!(schema, 1 | 2 | 3)) || !Path::new(&sort_root).is_absolute() || !directory_matches || !belongs {
            return Err("整理记录根目录与本轮不符。".to_owned());
        }
        if root.get("RecordType").and_then(Value::as_str) == Some("ExtensionSortResult") { continue; }
        if let Some(journal) = root.get("JournalId") {
            if !journal.is_null() {
                return Err("整理或撤销尚未完成记账，请先恢复该批次再核对位置。".to_owned());
            }
        }
        let mut owners: std::collections::HashMap<String, usize> = std::collections::HashMap::new();
        for (index, file) in request.files.iter().enumerate() {
            if !file.bound_manifests.iter().any(|bound| eq_path(bound, manifest)) { continue; }
            for path in &paths[index] {
                if owners.contains_key(&path.to_lowercase()) {
                    return Err("同一整理记录的文件归属重复。".to_owned());
                }
                owners.insert(path.to_lowercase(), index);
            }
        }
        let mut entries = Vec::with_capacity(entries_json.len());
        for entry in entries_json {
            let item = entry.as_object().ok_or_else(|| "整理动作条目无效。".to_owned())?;
            entries.push((
                item.get("Kind").and_then(Value::as_str).unwrap_or("").to_owned(),
                item.get("Source").and_then(Value::as_str).unwrap_or("").to_owned(),
                item.get("Target").and_then(Value::as_str).unwrap_or("").to_owned(),
                item.get("State").and_then(Value::as_str).unwrap_or("").to_owned(),
                item.get("UndoState").and_then(Value::as_str).unwrap_or("").to_owned(),
            ));
        }
        for (index, file) in request.files.iter().enumerate() {
            for candidate in file.candidates.iter().filter(|candidate| eq_path(&candidate.manifest, manifest)) {
                if !within_path(&sort_root, &candidate.path) { return Err("整理候选路径越界。".to_owned()); }
                if state != "Undone" && !paths[index].iter().any(|existing| eq_path(existing, &candidate.path)) {
                    paths[index].push(candidate.path.clone());
                }
            }
        }
        for (kind, source, target, entry_state, undo) in &entries {
            if !within_path(&sort_root, source) || !within_path(&sort_root, target) { return Err("整理动作路径越界。".to_owned()); }
            let Some(&owner) = owners.get(&source.to_lowercase()) else { continue; };
            if entry_state == "Pending" || undo == "Pending" {
                return Err("整理/撤销存在未确认动作，请保留清单人工核对。".to_owned());
            }
            if entry_state != "Applied" { continue; }
            if let Some(&existing) = owners.get(&target.to_lowercase()) {
                if existing != owner { return Err("整理目标已属于另一项。".to_owned()); }
            }
            owners.insert(target.to_lowercase(), owner);
            if !paths[owner].iter().any(|existing| eq_path(existing, target)) { paths[owner].push(target.clone()); }
            if kind == "Archive" || kind == "Delete" {
                paths[owner].retain(|existing| !eq_path(existing, source));
            } else if kind != "Copy" {
                return Err("未知整理动作。".to_owned());
            }
        }
        for (kind, source, target, entry_state, undo) in entries.iter().rev() {
            if entry_state != "Applied" || undo != "Applied" { continue; }
            let Some(&owner) = owners.get(&source.to_lowercase()) else { continue; };
            if kind == "Copy" {
                paths[owner].retain(|existing| !eq_path(existing, target));
            } else {
                if !paths[owner].iter().any(|existing| eq_path(existing, source)) { paths[owner].push(source.clone()); }
                if kind == "Archive" {
                    paths[owner].retain(|existing| !eq_path(existing, target));
                }
            }
        }
    }
    let mut results = Vec::with_capacity(count);
    for (index, file) in request.files.iter().enumerate() {
        let mut final_paths = paths[index].clone();
        final_paths.sort_by(|left, right| left.to_lowercase().cmp(&right.to_lowercase()));
        final_paths.dedup_by(|left, right| eq_path(left, right));
        if final_paths.is_empty() || final_paths.iter().any(|path| !request.directories.iter().any(|directory| within_path(directory, path))) {
            return Err("整理后没有可确认的保留位置，或落点越出本批目录。".to_owned());
        }
        let mut repairable = Vec::new();
        if !file.published_identity.is_empty() {
            for path in &final_paths {
                if eq_path(path, &file.published_path) {
                    repairable.push(path.clone());
                } else if Path::new(path).exists() {
                    if let Ok(identity) = read_identity_path(path) {
                        if identity == file.published_identity { repairable.push(path.clone()); }
                    }
                }
            }
        }
        let mut old_sorted = file.final_paths.clone();
        old_sorted.sort_by(|left, right| left.to_lowercase().cmp(&right.to_lowercase()));
        let changed = !file.final_paths.is_empty() && (old_sorted.len() != final_paths.len()
            || old_sorted.iter().zip(final_paths.iter()).any(|(left, right)| !eq_path(left, right)));
        results.push(LocationsFileResult { final_paths, repairable_paths: repairable, changed });
    }
    Ok(results)
}


// ---------- copy scheduling / retry gates / durable manifest write ----------

fn copy_parallelism(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        configured: i32,
        incurs_seek_penalty: Option<bool>,
    }
    let request: Request = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let large = match (request.configured, request.incurs_seek_penalty) {
        (n, _) if n > 0 => n.min(8),
        (_, Some(true)) => 1,
        (_, Some(false)) => 4,
        (_, None) => 2,
    };
    Ok(serde_json::json!({ "large": large }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CopyPlanItem {
    destination: String,
    source_size: i64,
    is_directory: bool,
    state: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CopyPlanRequest {
    items: Vec<CopyPlanItem>,
    small_threshold: i64,
}

fn copy_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: CopyPlanRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let mut counts: std::collections::HashMap<String, usize> = std::collections::HashMap::new();
    for item in &request.items {
        if item.is_directory || item.state != "Pending" { continue; }
        *counts.entry(item.destination.to_lowercase()).or_insert(0) += 1;
    }
    let mut small = Vec::new();
    let mut large = Vec::new();
    let mut sequential = Vec::new();
    for (index, item) in request.items.iter().enumerate() {
        if item.state != "Pending" { continue; }
        let slot = index + 1;
        let unique = counts.get(&item.destination.to_lowercase()).copied().unwrap_or(0) == 1;
        if !item.is_directory && unique && item.source_size < request.small_threshold {
            small.push(slot);
        } else if !item.is_directory && unique {
            large.push(slot);
        } else {
            sequential.push(slot);
        }
    }
    if small.len() <= 2 {
        sequential.splice(0..0, small.drain(..));
    }
    value(serde_json::json!({ "small": small, "large": large, "sequential": sequential }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RetryCheckRequest {
    read_only: bool,
    location_error: String,
    sort_projection_error: String,
    in_files: bool,
    can_retry: bool,
}

fn retry_check(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: RetryCheckRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    if request.read_only || !request.location_error.is_empty() || !request.sort_projection_error.is_empty() {
        return value(serde_json::json!({ "ok": false, "kind": "io", "error": "历史记录缺少可靠的归属或落点，不能自动补拷。" }));
    }
    if !request.in_files || !request.can_retry {
        return value(serde_json::json!({ "ok": false, "kind": "invalid", "error": "此项不属于本批可重拷文件。" }));
    }
    value(serde_json::json!({ "ok": true, "kind": "", "error": "" }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RetryCorruptRequest {
    state: String,
    sort_projection_error: String,
    destination: String,
    repairable_paths: Vec<String>,
    directories: Vec<String>,
}

fn retry_corrupt(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: RetryCorruptRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    if request.state != "Corrupt" {
        return value(serde_json::json!({ "ok": true, "error": "" }));
    }
    let repairable = request.repairable_paths.iter().any(|path| eq_path(path, &request.destination));
    let inside = request.directories.iter().any(|directory| within_path(directory, &request.destination));
    if !request.sort_projection_error.is_empty() || !repairable || !inside {
        return value(serde_json::json!({ "ok": false, "error": "此最终位置不是本批创建的副本，拒绝重拷覆盖。" }));
    }
    value(serde_json::json!({ "ok": true, "error": "" }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ManifestWriteRequest {
    path: String,
    temporary: String,
    content: String,
    replace: bool,
}

fn manifest_write(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ManifestWriteRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    check_cancel(cancel)?;
    let mut file = OpenOptions::new().write(true).create_new(true).open(&request.temporary)
        .map_err(|error| failure(error.to_string()))?;
    let staged_identity = match (|| -> Result<String, String> {
        let handle = OwnedHandle(file.as_raw_handle());
        let identity = raw_identity(handle.0, &request.temporary)?;
        std::mem::forget(handle);
        Ok(identity)
    })() {
        Ok(identity) => identity,
        Err(error) => {
            drop(file);
            let _ = std::fs::remove_file(&request.temporary);
            return Err(failure(error));
        }
    };
    if let Err(error) = file.write_all(request.content.as_bytes()).and_then(|_| file.flush()).and_then(|_| file.sync_all()) {
        drop(file);
        cleanup_owned_temp(&request.temporary, &staged_identity);
        return Err(failure(error.to_string()));
    }
    drop(file);
    if let Err(error) = cancel.check() {
        cleanup_owned_temp(&request.temporary, &staged_identity);
        return Err(error);
    }
    let locked = match OwnedHandle::open(&request.temporary, READ_DATA | DELETE_ACCESS) {
        Ok(handle) => handle,
        Err(error) => { cleanup_owned_temp(&request.temporary, &staged_identity); return Err(failure(error)); }
    };
    if locked.identity(&request.temporary).ok().as_deref() != Some(staged_identity.as_str()) {
        // The path now points at a foreign file; close without deleting it. Our own staged file is no longer at this path.
        return Err(failure("文件身份变化，拒绝移动：".to_owned() + &request.temporary));
    }
    if let Err(error) = locked.rename(&request.path, request.replace) {
        let _ = locked.delete_on_close(&request.temporary);
        return Err(failure(error));
    }
    let identity = locked.identity(&request.path).map_err(failure)?;
    value(serde_json::json!({ "identity": identity }))
}

fn cleanup_owned_temp(path: &str, expected_identity: &str) {
    if expected_identity.is_empty() { return; }
    if let Ok(cleanup) = OwnedHandle::open(path, READ_DATA | DELETE_ACCESS) {
        if cleanup.identity(path).ok().as_deref() == Some(expected_identity) {
            let _ = cleanup.delete_on_close(path);
        }
    }
}

// ---------- Win32 file identity / safe publish ----------

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ByHandleFileInformation {
    attributes: u32,
    creation: FileTimeZero,
    access: FileTimeZero,
    write: FileTimeZero,
    volume: u32,
    size_high: u32,
    size_low: u32,
    links: u32,
    index_high: u32,
    index_low: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct FileTimeZero {
    low: u32,
    high: u32,
}

type Handle = *mut c_void;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateFileW(name: *const u16, access: u32, share: u32, security: *mut c_void, mode: u32, flags: u32, template: Handle) -> Handle;
    fn GetFileInformationByHandle(handle: Handle, info: *mut ByHandleFileInformation) -> i32;
    fn SetFileInformationByHandle(handle: Handle, class: u32, info: *const c_void, size: u32) -> i32;
    fn CloseHandle(handle: Handle) -> i32;
}

const INVALID_HANDLE_VALUE: isize = -1;
const READ_DATA: u32 = 0x8000_0000;
const DELETE_ACCESS: u32 = 0x0001_0000;
const SHARE_READ: u32 = 1;
const OPEN_EXISTING: u32 = 3;
const OPEN_REPARSE: u32 = 0x0020_0000;
const DOTNET_EPOCH_OFFSET: u64 = 504_911_232_000_000_000;

fn native_wide(path: &str) -> Vec<u16> {
    let full = if path.starts_with(r"\\?\") {
        path.to_owned()
    } else if path.starts_with(r"\\") {
        format!(r"\\?\UNC\{}", &path[2..])
    } else {
        format!(r"\\?\{path}")
    };
    OsStr::new(&full).encode_wide().chain(std::iter::once(0)).collect()
}

fn win32_error(prefix: &str, path: &str) -> String {
    let error = std::io::Error::last_os_error();
    format!("{prefix}：{path} {}", error)
}

fn raw_identity(raw: Handle, path: &str) -> Result<String, String> {
    let mut info = ByHandleFileInformation::default();
    let ok = unsafe { GetFileInformationByHandle(raw, &mut info) };
    if ok == 0 {
        return Err(win32_error("读取文件身份失败", path));
    }
    if (info.attributes & 0x410) != 0 || (info.index_high | info.index_low) == 0 {
        return Err("无法确认普通文件的唯一身份。".to_owned());
    }
    Ok(format!(
        "{:08X}-{:08X}{:08X}-{:08X}{:08X}",
        info.volume, info.index_high, info.index_low, info.creation.high, info.creation.low
    ))
}

struct OwnedHandle(Handle);
impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 as isize != INVALID_HANDLE_VALUE {
            unsafe { CloseHandle(self.0); }
        }
    }
}
impl OwnedHandle {
    fn into_file(self) -> File {
        let raw = self.0;
        std::mem::forget(self);
        unsafe { File::from_raw_handle(raw) }
    }
    fn open(path: &str, access: u32) -> Result<Self, String> {
        let wide = native_wide(path);
        let raw = unsafe { CreateFileW(wide.as_ptr(), access, SHARE_READ, std::ptr::null_mut(), OPEN_EXISTING, OPEN_REPARSE, std::ptr::null_mut()) };
        if raw.is_null() || raw as isize == INVALID_HANDLE_VALUE {
            return Err(win32_error("无法打开文件", path));
        }
        Ok(Self(raw))
    }
    fn identity(&self, path: &str) -> Result<String, String> {
        let mut info = ByHandleFileInformation::default();
        let ok = unsafe { GetFileInformationByHandle(self.0, &mut info) };
        if ok == 0 {
            return Err(win32_error("读取文件身份失败", path));
        }
        if (info.attributes & 0x410) != 0 || (info.index_high | info.index_low) == 0 {
            return Err("无法确认普通文件的唯一身份。".to_owned());
        }
        Ok(format!(
            "{:08X}-{:08X}{:08X}-{:08X}{:08X}",
            info.volume, info.index_high, info.index_low, info.creation.high, info.creation.low
        ))
    }
    fn metadata(&self) -> Result<(u64, u64, u32), String> {
        let mut info = ByHandleFileInformation::default();
        let ok = unsafe { GetFileInformationByHandle(self.0, &mut info) };
        if ok == 0 {
            return Err(format!("读取文件元数据失败：{}", std::io::Error::last_os_error()));
        }
        let size = ((info.size_high as u64) << 32) | info.size_low as u64;
        let write = ((info.write.high as u64) << 32) | info.write.low as u64;
        Ok((size, write, info.attributes))
    }
    fn rename(&self, destination: &str, replace: bool) -> Result<(), String> {
        let wide = native_wide(destination);
        let name_bytes: Vec<u8> = wide[..wide.len() - 1].iter().flat_map(|unit| unit.to_le_bytes()).collect();
        let length_offset = 2 * std::mem::size_of::<usize>();
        let mut data = vec![0u8; length_offset + 4 + name_bytes.len() + 2];
        if replace {
            data[0] = 1;
        }
        data[length_offset..length_offset + 4].copy_from_slice(&(name_bytes.len() as u32).to_le_bytes());
        data[length_offset + 4..length_offset + 4 + name_bytes.len()].copy_from_slice(&name_bytes);
        for byte in &mut data[length_offset + 4 + name_bytes.len()..] {
            *byte = 0;
        }
        let ok = unsafe { SetFileInformationByHandle(self.0, 3, data.as_ptr().cast(), data.len() as u32) };
        if ok == 0 {
            return Err(win32_error("无法安全发布，目标已存在、被占用或不可写", destination));
        }
        Ok(())
    }
    fn delete_on_close(&self, path: &str) -> Result<(), String> {
        let flag = 1u8;
        let ok = unsafe { SetFileInformationByHandle(self.0, 4, (&flag as *const u8).cast(), 1) };
        if ok == 0 {
            return Err(win32_error("无法清理暂存文件", path));
        }
        Ok(())
    }
}

// ---------- SHA-256 verification ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VerifyFileRequest {
    source_path: String,
    destination_path: String,
    source_identity: Option<String>,
    destination_identity: Option<String>,
    check_source_identity: Option<String>,
    check_destination_identity: Option<String>,
    expected_source_last_write: Option<i64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct VerifyFileResult {
    passed: bool,
    missing: bool,
    source_hash: String,
    destination_hash: String,
    source_length: u64,
    destination_length: u64,
    source_identity: String,
    destination_identity: String,
    destination_creation_ticks: i64,
    destination_last_write_ticks: i64,
    destination_attributes: u32,
    error: String,
}

#[derive(Serialize)]
struct FileProgress {
    bytes: u64,
    total: u64,
}

fn hash_handle(handle: &OwnedHandle, expected_len: u64, path: &str,
    cancel: &Cancellation, progress: &mut FileProgress) -> Result<String, ProcessingError> {
    let mut file = unsafe {
        // Duplicate the handle through ReOpenFile is unnecessary; ReadFile through a borrowed File is avoided.
        // Use CreateFileW with the same path is not safe after identity check, so wrap a duplicated raw handle.
        let raw = handle.0;
        let dup = duplicate_handle(raw)?;
        File::from_raw_handle(dup)
    };
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 1024 * 1024];
    let mut total: u64 = 0;
    loop {
        cancel.check()?;
        let read = file.read(&mut buffer).map_err(|error| failure(format!("读取文件失败：{path} {error}")))?;
        if read == 0 {
            break;
        }
        total += read as u64;
        if total > expected_len {
            break;
        }
        hasher.update(&buffer[..read]);
        progress.bytes += read as u64;
        cancel.report(progress)?;
    }
    if total != expected_len || handle.metadata().map_err(failure)?.0 != expected_len {
        return Err(failure("未完整读完文件，无法判断校验结果。".to_owned()));
    }
    let digest = hasher.finalize();
    Ok(digest.iter().map(|byte| format!("{byte:02X}")).collect())
}

fn duplicate_handle(raw: Handle) -> Result<Handle, ProcessingError> {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn DuplicateHandle(source_process: Handle, source: Handle, target_process: Handle, target: *mut Handle, access: u32, inherit: i32, options: u32) -> i32;
        fn GetCurrentProcess() -> Handle;
    }
    let process = unsafe { GetCurrentProcess() };
    let mut duplicate: Handle = std::ptr::null_mut();
    let ok = unsafe { DuplicateHandle(process, raw, process, &mut duplicate, 0, 0, 2) };
    if ok == 0 {
        return Err(failure(format!("无法复制文件句柄：{}", std::io::Error::last_os_error())));
    }
    Ok(duplicate)
}

fn verify_file(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: VerifyFileRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let result = verify_file_inner(&request, cancel);
    match result {
        Ok(data) => value(data),
        Err(ProcessingError::Cancelled) => value(VerifyFileResult {
            passed: false, missing: false, source_hash: String::new(), destination_hash: String::new(),
            source_length: 0, destination_length: 0, source_identity: String::new(), destination_identity: String::new(),
            destination_creation_ticks: 0, destination_last_write_ticks: 0, destination_attributes: 0, error: "cancelled".to_owned(),
        }),
        Err(ProcessingError::TimedOut) => Err(ProcessingError::TimedOut),
        Err(ProcessingError::Failure(error)) => value(VerifyFileResult {
            passed: false, missing: error.starts_with("missing:"), source_hash: String::new(), destination_hash: String::new(),
            source_length: 0, destination_length: 0, source_identity: String::new(), destination_identity: String::new(),
            destination_creation_ticks: 0, destination_last_write_ticks: 0, destination_attributes: 0, error,
        }),
    }
}

fn verify_file_inner(request: &VerifyFileRequest, cancel: &Cancellation) -> Result<VerifyFileResult, ProcessingError> {
    let source_handle = OwnedHandle::open(&request.source_path, READ_DATA).map_err(failure)?;
    let source_identity = source_handle.identity(&request.source_path).map_err(failure)?;
    if let Some(expected) = &request.check_source_identity {
        if !expected.is_empty() && expected != &source_identity {
            return Err(failure(format!("文件已被替换或不属于本批，拒绝操作：{}", request.source_path)));
        }
    }
    let (source_len, source_write, _) = source_handle.metadata().map_err(failure)?;
    if let Some(expected) = request.expected_source_last_write {
        if expected >= 0 && (source_write + DOTNET_EPOCH_OFFSET) as i64 != expected {
            return Err(failure("原卡文件已变更，不能判定副本损坏。"));
        }
    }
    if let Some(expected) = &request.source_identity {
        if !expected.is_empty() && expected != &source_identity {
            return Err(failure("原卡文件自枚举后发生变化，请保留原卡并重新枚举。"));
        }
    }
    let destination_handle = match OwnedHandle::open(&request.destination_path, READ_DATA) {
        Ok(handle) => handle,
        Err(error) => {
            let absent = matches!(Path::new(&request.destination_path).try_exists(), Ok(false));
            if absent {
                return Ok(VerifyFileResult {
                    passed: false, missing: true, source_hash: String::new(), destination_hash: String::new(),
                    source_length: source_len, destination_length: 0, source_identity, destination_identity: String::new(),
                    destination_creation_ticks: 0, destination_last_write_ticks: 0, destination_attributes: 0,
                    error: format!("missing:{}", request.destination_path),
                });
            }
            return Err(failure(error));
        }
    };
    let destination_identity = destination_handle.identity(&request.destination_path).map_err(failure)?;
    if let Some(expected) = &request.check_destination_identity {
        if !expected.is_empty() && expected != &destination_identity {
            return Err(failure("当前副本身份已改变，拒绝将外来文件记作本批副本。"));
        }
    }
    if let Some(expected) = &request.destination_identity {
        if !expected.is_empty() && expected != &destination_identity {
            return Err(failure("文件已被替换或不属于本批，拒绝操作：".to_owned() + &request.destination_path));
        }
    }
    let (destination_len, destination_write, destination_attrs) = destination_handle.metadata().map_err(failure)?;
    let mut progress = FileProgress { bytes: 0, total: source_len + destination_len };
    cancel.report(&progress)?;
    let source_hash = hash_handle(&source_handle, source_len, &request.source_path, cancel, &mut progress)?;
    let destination_hash = hash_handle(&destination_handle, destination_len, &request.destination_path, cancel, &mut progress)?;
    let mut creation_ticks = 0i64;
    {
        let mut info = ByHandleFileInformation::default();
        if unsafe { GetFileInformationByHandle(destination_handle.0, &mut info) } != 0 {
            creation_ticks = ((((info.creation.high as u64) << 32) | info.creation.low as u64) + DOTNET_EPOCH_OFFSET) as i64;
        }
    }
    let passed = source_len == destination_len && source_hash == destination_hash;
    Ok(VerifyFileResult {
        passed,
        missing: false,
        source_hash,
        destination_hash,
        source_length: source_len,
        destination_length: destination_len,
        source_identity,
        destination_identity,
        destination_creation_ticks: creation_ticks,
        destination_last_write_ticks: (destination_write + DOTNET_EPOCH_OFFSET) as i64,
        destination_attributes: destination_attrs,
        error: if passed { String::new() } else { "SHA-256 或文件长度不一致".to_owned() },
    })
}

// ---------- production copy ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CopyFileRequest {
    source: String,
    destination: String,
    temporary: String,
    backup: Option<String>,
    replacing: bool,
    expected_size: u64,
    expected_last_write_ticks: Option<i64>,
    source_identity: Option<String>,
    published_identity: Option<String>,
    original_digest: Option<String>,
    chunk_bytes: usize,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CopyFileResult {
    outcome: String,
    error: String,
    source_identity: String,
    published_identity: String,
    destination_size: u64,
    destination_creation_ticks: i64,
    destination_last_write_ticks: i64,
    destination_attributes: u32,
    copied_bytes: u64,
    backup_path: String,
    elapsed_ms: f64,
}

impl CopyFileResult {
    fn empty(outcome: &str, error: String) -> Self {
        Self {
            outcome: outcome.to_owned(),
            error,
            source_identity: String::new(),
            published_identity: String::new(),
            destination_size: 0,
            destination_creation_ticks: 0,
            destination_last_write_ticks: 0,
            destination_attributes: 0,
            copied_bytes: 0,
            backup_path: String::new(),
            elapsed_ms: 0.0,
        }
    }
}

fn copy_file(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: CopyFileRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let started = std::time::Instant::now();
    let mut result = match copy_file_inner(&request, cancel) {
        Ok(result) => result,
        Err(ProcessingError::Cancelled) => CopyFileResult::empty("Cancelled", String::new()),
        Err(ProcessingError::TimedOut) => CopyFileResult::empty("TimedOut", String::new()),
        Err(ProcessingError::Failure(error)) => {
            let outcome = if error.starts_with("conflict:") { "Conflict" } else { "Failed" };
            CopyFileResult::empty(outcome, error.trim_start_matches("conflict:").to_owned())
        }
    };
    result.elapsed_ms = started.elapsed().as_secs_f64() * 1000.0;
    value(result)
}

fn copy_file_inner(request: &CopyFileRequest, cancel: &Cancellation) -> Result<CopyFileResult, ProcessingError> {
    // Source handle: read-only sharing matches the service's capture stream and pins the inode identity.
    let source_handle = OwnedHandle::open(&request.source, READ_DATA).map_err(failure)?;
    let source_identity = source_handle.identity(&request.source).map_err(failure)?;
    if let Some(expected) = &request.source_identity {
        if !expected.is_empty() && expected != &source_identity {
            return Err(failure("原卡文件自枚举后发生变化，请保留原卡并重新枚举。"));
        }
    }
    let mut source_file = source_handle.into_file();
    let metadata = source_file.metadata().map_err(|error| failure(format!("无法读取源文件信息：{} {error}", request.source)))?;
    if metadata.len() != request.expected_size {
        return Err(failure("源文件自枚举后发生变化，请保留原卡并重新枚举。"));
    }
    if let Some(expected) = request.expected_last_write_ticks {
        if expected >= 0 && (metadata.last_write_time() + DOTNET_EPOCH_OFFSET) as i64 != expected {
            return Err(failure("源文件自枚举后发生变化，请保留原卡并重新枚举。"));
        }
    }
    if !request.replacing && Path::new(&request.destination).exists() {
        return Err(failure("conflict:目标已有同路径项目，未读取内容、未覆盖；请人工处理冲突后逐项重拷。"));
    }
    if let Some(parent) = Path::new(&request.temporary).parent() {
        std::fs::create_dir_all(parent).map_err(|error| failure(format!("无法创建目标目录：{} {error}", parent.display())))?;
    }
    let mut temporary = OpenOptions::new().write(true).create_new(true).open(&request.temporary)
        .map_err(|error| failure(format!("无法创建暂存文件：{} {error}", request.temporary)))?;
    let staged_identity = match raw_identity(temporary.as_raw_handle() as Handle, &request.temporary) {
        Ok(identity) => identity,
        Err(error) => {
            drop(temporary);
            let _ = std::fs::remove_file(&request.temporary);
            return Err(failure(error));
        }
    };
    let chunk = request.chunk_bytes.clamp(64 * 1024, 64 * 1024 * 1024)
        .min(request.expected_size.max(65536) as usize);
    let mut buffer = vec![0u8; chunk];
    let mut total = 0u64;
    let write_result: Result<(), ProcessingError> = (|| {
        loop {
            cancel.check()?;
            let read = source_file.read(&mut buffer).map_err(|error| failure(format!("读取源文件失败：{} {error}", request.source)))?;
            if read == 0 {
                break;
            }
            temporary.write_all(&buffer[..read]).map_err(|error| failure(format!("写入目标盘失败：{} {error}", request.temporary)))?;
            total += read as u64;
            if total > request.expected_size {
                return Err(failure("源文件自枚举后发生变化，请保留原卡并重新枚举。"));
            }
            cancel.report(&FileProgress { bytes: total, total: request.expected_size })?;
        }
        temporary.flush().map_err(|error| failure(format!("刷新暂存文件失败：{} {error}", request.temporary)))?;
        let current = source_file.metadata().map_err(|e| failure(e.to_string()))?;
        if current.len() != total || current.last_write_time() != metadata.last_write_time()
            || temporary.metadata().map_err(|e| failure(e.to_string()))?.len() != total {
            return Err(failure("源文件或暂存文件不完整。"));
        }
        ensure_no_links(&request.destination).map_err(failure)?;
        Ok(())
    })();
    if let Err(error) = write_result {
        drop(temporary);
        cleanup_owned_temp(&request.temporary, &staged_identity);
        return match error {
            ProcessingError::Cancelled => Err(ProcessingError::Cancelled),
            ProcessingError::TimedOut => Err(ProcessingError::TimedOut),
            ProcessingError::Failure(message) => Err(failure(message)),
        };
    }
    drop(temporary);
    if total != request.expected_size {
        cleanup_owned_temp(&request.temporary, &staged_identity);
        return Err(failure("未完整写入目标文件。"));
    }
    // Re-check source identity on the pinned handle before publishing.
    if source_identity.is_empty() || staged_identity.is_empty() {
        cleanup_owned_temp(&request.temporary, &staged_identity);
        return Err(failure("无法确认普通文件的唯一身份。"));
    }
    if let Err(error) = cancel.check() {
        cleanup_owned_temp(&request.temporary, &staged_identity);
        return Err(error);
    }
    let locked_temp = match OwnedHandle::open(&request.temporary, READ_DATA | DELETE_ACCESS) {
        Ok(handle) => handle,
        Err(error) => { cleanup_owned_temp(&request.temporary, &staged_identity); return Err(failure(error)); }
    };
    if locked_temp.identity(&request.temporary).map_err(failure)? != staged_identity {
        // Never delete through a handle whose identity no longer matches our staged copy; it belongs to a foreign file.
        return Err(failure("文件身份变化，拒绝移动。"));
    }
    // 发布前全部错误都通过已核实的暂存句柄清理。发布后不再检查取消或重开目标路径。
    let mut publish = || -> Result<_, ProcessingError> {
        let metadata = locked_temp.metadata().map_err(failure)?;
        if metadata.0 != request.expected_size {
            return Err(failure("暂存文件长度变化，拒绝移动。"));
        }
        if !request.replacing {
            cancel.check()?;
            locked_temp.rename(&request.destination, false).map_err(|error| {
                if Path::new(&request.destination).exists() {
                    failure("conflict:目标已有同路径项目，未读取内容、未覆盖；请人工处理冲突后逐项重拷。")
                } else {
                    failure(error)
                }
            })?;
            return Ok((String::new(), metadata));
        }
        let backup = request.backup.as_deref().filter(|p| !p.is_empty())
            .ok_or_else(|| failure("缺少坏副本隔离路径。"))?;
        let old = OwnedHandle::open(&request.destination, READ_DATA | DELETE_ACCESS).map_err(failure)?;
        let identity = old.identity(&request.destination).map_err(failure)?;
        if Some(identity.as_str()) != request.published_identity.as_deref() {
            return Err(failure("目标在校验后发生变化，请重新校验，拒绝覆盖。"));
        }
        let mut file = unsafe { File::from_raw_handle(duplicate_handle(old.0)?) };
        let mut hasher = Sha256::new();
        loop {
            cancel.check()?;
            let read = file.read(&mut buffer).map_err(|e| failure(format!("复核副本身份失败：{e}")))?;
            if read == 0 { break; }
            hasher.update(&buffer[..read]);
        }
        let digest = format!("{:X}", hasher.finalize());
        if Some(digest.as_str()) != request.original_digest.as_deref() {
            return Err(failure("目标在校验后发生变化，请重新校验，拒绝覆盖。"));
        }
        cancel.check()?;
        old.rename(backup, false).map_err(failure)?;
        if let Err(error) = locked_temp.rename(&request.destination, false) {
            if let Err(restore) = old.rename(&request.destination, false) {
                return Err(failure(format!("{error}；恢复失败：{restore}，原件保留在 {backup}")));
            }
            return Err(failure(error));
        }
        Ok((backup.to_owned(), metadata))
    };
    let (backup_path, (destination_size, destination_write, destination_attributes)) = match publish() {
        Ok(result) => result,
        Err(error) => {
            let _ = locked_temp.delete_on_close(&request.temporary);
            return Err(error);
        }
    };
    // NTFS 同名重建可能继承旧文件的创建时间，发布身份必须取自改名后的同一把锁定句柄。
    let published_identity = locked_temp.identity(&request.destination).map_err(failure)?;
    let mut creation_ticks = 0i64;
    {
        let mut info = ByHandleFileInformation::default();
        if unsafe { GetFileInformationByHandle(locked_temp.0, &mut info) } != 0 {
            creation_ticks = ((((info.creation.high as u64) << 32) | info.creation.low as u64) + DOTNET_EPOCH_OFFSET) as i64;
        }
    }
    Ok(CopyFileResult {
        outcome: "Copied".to_owned(),
        error: String::new(),
        source_identity,
        published_identity,
        destination_size,
        destination_creation_ticks: creation_ticks,
        destination_last_write_ticks: (destination_write + DOTNET_EPOCH_OFFSET) as i64,
        destination_attributes,
        copied_bytes: total,
        backup_path,
        elapsed_ms: 0.0,
    })
}



// ---------- manifest load / legacy migration / repair projection ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ManifestLoadRequest {
    path: String,
    data_directory: String,
    sorter_state_root: String,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
struct ManifestCandidate {
    manifest: String,
    path: String,
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
struct ManifestFile {
    file_id: String,
    published_path: String,
    published_identity: String,
    source_identity: String,
    source_last_write_time_utc_ticks: i64,
    bound_manifests: Vec<String>,
    relative_path: String,
    source: String,
    destination: String,
    copy_destination: String,
    sort_handled: bool,
    final_paths: Vec<String>,
    sort_candidates: Vec<ManifestCandidate>,
    repairable_paths: Vec<String>,
    is_directory: bool,
    state: String,
    source_size: i64,
    destination_size: i64,
    destination_creation_time_utc_ticks: i64,
    destination_last_write_time_utc_ticks: i64,
    destination_attributes: u32,
    source_sha256: String,
    destination_sha256: String,
    sort_error: String,
    error: String,
    corrupt_backup: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ManifestLoadResult {
    id: String,
    source_root: String,
    explicit_destination: Option<String>,
    source_volume_identity: String,
    source_changed: bool,
    started_at: String,
    copy_and_sort: bool,
    copy_xml: bool,
    skipped_xml: i64,
    skipped_thumbnails: i64,
    skipped_system: i64,
    skipped_system_uncounted_directories: i64,
    sort_status: String,
    sort_projection_error: String,
    sort_manifest_paths: Vec<String>,
    directories: Vec<String>,
    manifest_paths: Vec<String>,
    manifest_path: String,
    owned: bool,
    enumeration_complete: bool,
    cancelled: bool,
    verified_after_cancellation: bool,
    error: String,
    read_only: bool,
    location_error: String,
    isolation_projection_skipped: bool,
    copy_finished: bool,
    copied_count: i64,
    all_copied: bool,
    can_continue_verification: bool,
    all_verified: bool,
    verification_state: String,
    verification_error: String,
    files: Vec<ManifestFile>,
}

fn text_value(object: &serde_json::Map<String, Value>, name: &str) -> String {
    object.get(name).and_then(Value::as_str).unwrap_or("").to_owned()
}

fn is_guid_n(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_hex_sha(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_fully_qualified(path: &str) -> bool {
    let bytes = path.as_bytes();
    if bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && (bytes[2] == b'\\' || bytes[2] == b'/') {
        return true;
    }
    path.starts_with(r"\\") || path.starts_with("//")
}

fn full_lexical(path: &str) -> String {
    let replaced = path.replace('/', "\\");
    let (prefix, rest) = if replaced.as_bytes().get(1..3) == Some(b":\\") {
        (replaced[..3].to_owned(), &replaced[3..])
    } else if let Some(unc) = replaced.strip_prefix(r"\\") {
        let parts: Vec<&str> = unc.split('\\').collect();
        if parts.len() >= 2 {
            let prefix = format!(r"\\{}\{}\", parts[0], parts[1]);
            let consumed = parts[0].len() + 1 + parts[1].len() + 1;
            (prefix, &unc[consumed.min(unc.len())..])
        } else {
            (r"\\".to_owned(), &replaced[2..])
        }
    } else {
        return replaced;
    };
    let mut pieces: Vec<&str> = Vec::new();
    for part in rest.split('\\') {
        if part.is_empty() || part == "." { continue; }
        if part == ".." {
            pieces.pop();
        } else {
            pieces.push(part);
        }
    }
    format!("{prefix}{}", pieces.join("\\"))
}

fn parent_text(path: &str) -> String {
    let full = full_lexical(path);
    match full.rfind('\\') {
        Some(index) if index >= 2 => {
            if index == 2 { full[..3].to_owned() } else { full[..index].to_owned() }
        }
        _ => String::new(),
    }
}

fn file_name_text(path: &str) -> String {
    path.rsplit(['\\', '/']).next().unwrap_or("").to_owned()
}

fn join_path(root: &str, relative: &str) -> String {
    let left = trim_end_path(&root.replace('/', "\\"));
    let right = relative.replace('/', "\\").trim_start_matches('\\').to_owned();
    if left.ends_with('\\') { format!("{left}{right}") } else { format!("{left}\\{right}") }
}

fn exists_any(path: &str) -> bool {
    std::fs::symlink_metadata(path).is_ok()
}

fn file_metadata_ticks(path: &str) -> Result<(u64, u64, u32), String> {
    let meta = std::fs::symlink_metadata(path).map_err(|error| error.to_string())?;
    Ok((meta.len(), meta.last_write_time() + DOTNET_EPOCH_OFFSET, meta.file_attributes()))
}

fn state_is_copied(state: &str) -> bool {
    matches!(state, "Copied" | "Verifying" | "Verified" | "Corrupt")
}

fn is_known_state(state: &str) -> bool {
    matches!(state, "Pending" | "Copying" | "Copied" | "Verifying" | "Verified" | "Corrupt"
        | "Conflict" | "Failed" | "Cancelled" | "Unsupported" | "Missing")
}

fn load_error(message: impl Into<String>) -> ProcessingError {
    failure(message.into())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MissingCopy {
    index: usize,
    published_path: String,
    published_identity: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RecoverRequest {
    directories: Vec<String>,
    sorter_state_root: String,
    files: Vec<MissingCopy>,
}

#[derive(Serialize)]
struct RecoveredMove {
    index: usize,
    record: String,
    target: String,
    message: String,
}

// 保存与重载共用同一轮结果匹配。按旧目录、应用状态目录及记录名的顺序，
// 只采纳源路径与目标文件身份均匹配的第一条记录。
fn recover_moves(
    state_root: &str,
    directories: &[String],
    files: &[MissingCopy],
    loading_manifest: bool,
) -> Result<Vec<RecoveredMove>, String> {
    let mut moves = Vec::new();
    let mut matched = std::collections::HashSet::new();
    for directory in directories {
        let pending: Vec<_> = files.iter().filter(|file| {
            !matched.contains(&file.index) && within_path(directory, &file.published_path)
        }).collect();
        if pending.is_empty() { continue; }
        if state_root.trim().is_empty() {
            return Err("隔离模式需要 TestRoot 内有效的 sorter-state 目录，不回退到正式状态目录。".into());
        }
        let folders = [
            Path::new(directory).join("_extension_sort_results"),
            Path::new(state_root).join(root_key(directory)).join("locations"),
        ];
        for folder in folders {
            let results = path_text(&folder);
            require_isolated(&results)?;
            ensure_no_links(&results)?;
            if !folder.is_dir() { continue; }
            let mut paths = Vec::new();
            for entry in std::fs::read_dir(&folder).map_err(|e| e.to_string())? {
                let entry = entry.map_err(|e| e.to_string())?;
                let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
                if name.starts_with("results-") && name.ends_with(".json")
                    && !entry.file_type().map_err(|e| e.to_string())?.is_dir()
                {
                    paths.push(path_text(&entry.path()));
                }
            }
            paths.sort_by(|a, b| a.encode_utf16().cmp(b.encode_utf16()));
            for path in paths {
                ensure_no_links(&path)?;
                let record = read_sort_record(&path, loading_manifest)?;
                if record.record_type != "ExtensionSortResult" || !eq_path(&record.root, directory) {
                    return Err(format!("后缀整理结果不属于当前目录：{path}"));
                }
                for item in record.files.iter().filter(|item| item.copied) {
                    let target = full_lexical(&item.target);
                    if !within_path(directory, &target) { continue; }
                    for file in &pending {
                        if matched.contains(&file.index) || !eq_path(&file.published_path, &item.source) { continue; }
                        require_isolated(&target)?;
                        ensure_no_links(&target)?;
                        if !Path::new(&target).exists() || read_identity_path(&target)? != file.published_identity { continue; }
                        matched.insert(file.index);
                        moves.push(RecoveredMove {
                            index: file.index,
                            record: path.clone(),
                            target: target.clone(),
                            message: record.message.clone(),
                        });
                    }
                }
            }
        }
    }
    Ok(moves)
}

fn locations_recover(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let request: RecoverRequest = serde_json::from_value(payload).map_err(|e| failure(e.to_string()))?;
    let moves = recover_moves(&request.sorter_state_root, &request.directories, &request.files, false)?;
    value(serde_json::json!({"moves": moves}))
}

fn read_sort_results_and_bind(request: &ManifestLoadRequest, directories: &[String], files: &mut [ManifestFile], sort_manifest_paths: &mut Vec<String>, sort_status: &mut String) -> Result<(), String> {
    let missing: Vec<_> = files.iter().enumerate()
        .filter(|(_, file)| !file.is_directory && state_is_copied(&file.state) && !file.sort_handled
            && !file.published_identity.is_empty() && !Path::new(&file.published_path).exists())
        .map(|(index, file)| MissingCopy {
            index,
            published_path: file.published_path.clone(),
            published_identity: file.published_identity.clone(),
        }).collect();
    for recovered in recover_moves(&request.sorter_state_root, directories, &missing, true)? {
        let file = &mut files[recovered.index];
        if !sort_manifest_paths.iter().any(|known| eq_path(known, &recovered.record)) {
            sort_manifest_paths.push(recovered.record.clone());
        }
        if !file.bound_manifests.iter().any(|known| eq_path(known, &recovered.record)) {
            file.bound_manifests.push(recovered.record);
        }
        file.sort_handled = true;
        file.sort_error.clear();
        file.published_path = recovered.target.clone();
        file.destination = recovered.target.clone();
        file.final_paths = vec![recovered.target];
        *sort_status = recovered.message;
    }
    Ok(())
}

fn manifest_load(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: ManifestLoadRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let path = full_lexical(&request.path);
    let run = || -> Result<ManifestLoadResult, String> {
        require_isolated(&path)?;
        ensure_no_links(&path)?;
        let bytes = std::fs::read(&path).map_err(|error| error.to_string())?;
        let root_value: Value = serde_json::from_slice(&bytes).map_err(|error| error.to_string())?;
        let root = root_value.as_object().ok_or_else(|| "收卡清单根节点无效。".to_owned())?;
        let version = root.get("Version").and_then(Value::as_i64).ok_or_else(|| "收卡清单缺少 Version。".to_owned())?;
        if !(1..=7).contains(&version) { return Err("不支持此收卡清单版本。".to_owned()); }
        let id = text_value(root, "Id");
        if !is_guid_n(&id) { return Err("收卡清单批次标识无效。".to_owned()); }
        let source_raw = text_value(root, "SourceRoot");
        if !is_fully_qualified(&source_raw) || source_raw.is_empty() { return Err("清单源卡路径无效。".to_owned()); }
        let source_root = full_lexical(&source_raw);
        require_isolated(&source_root)?;
        let explicit_raw = text_value(root, "ExplicitDestination");
        if !explicit_raw.is_empty() { require_isolated(&explicit_raw)?; }
        let explicit_destination = if explicit_raw.is_empty() { None } else {
            if !is_fully_qualified(&explicit_raw) { return Err("目的地必须是完整的绝对文件夹路径。".to_owned()); }
            Some(full_lexical(&explicit_raw))
        };
        let started_at = root.get("StartedAt").and_then(Value::as_str).ok_or_else(|| "清单缺少 StartedAt。".to_owned())?.to_owned();
        let bool_prop = |name: &str| root.get(name).and_then(Value::as_bool).unwrap_or(false);
        let mut sort_manifest_paths: Vec<String> = Vec::new();
        if version >= 4 {
            for item in root.get("SortManifestPaths").and_then(Value::as_array).ok_or_else(|| "清单缺少 SortManifestPaths。".to_owned())? {
                let raw = item.as_str().unwrap_or("");
                if raw.trim().is_empty() || !is_fully_qualified(raw) { return Err("目的地必须是完整的绝对文件夹路径。".to_owned()); }
                let normalized = full_lexical(raw);
                if !sort_manifest_paths.iter().any(|known| eq_path(known, &normalized)) { sort_manifest_paths.push(normalized); }
            }
        }
        let mut directories: Vec<String> = Vec::new();
        for item in root.get("DateDirectories").and_then(Value::as_array).ok_or_else(|| "清单缺少 DateDirectories。".to_owned())? {
            let raw = item.as_str().unwrap_or("");
            if raw.trim().is_empty() || !is_fully_qualified(raw) { return Err("目的地必须是完整的绝对文件夹路径。".to_owned()); }
            let directory = full_lexical(raw);
            require_isolated(&directory)?;
            ensure_no_links(&directory)?;
            if within_path(&source_root, &directory) || within_path(&directory, &source_root) {
                return Err("源卡与目的地不得相同或相互包含。".to_owned());
            }
            if !directories.iter().any(|known| eq_path(known, &directory)) { directories.push(directory); }
        }
        if version < 4 {
            let parent = parent_text(&path);
            if !directories.iter().any(|directory| eq_path(directory, &parent)) {
                return Err("请从原实际目的地读取清单，清单路径与所记目的地不符。".to_owned());
            }
        }
        let mut options = if version >= 4 {
            let opts = root.get("Options").and_then(Value::as_object).ok_or_else(|| "清单缺少 Options。".to_owned())?;
            let copy_xml = opts.get("CopyXml").or_else(|| opts.get("copyXml")).and_then(Value::as_bool).ok_or_else(|| "清单缺少 CopyXml。".to_owned())?;
            let copy_and_sort = opts.get("CopyAndSort").or_else(|| opts.get("copyAndSort")).and_then(Value::as_bool).ok_or_else(|| "清单缺少 CopyAndSort。".to_owned())?;
            (copy_xml, copy_and_sort)
        } else { (false, false) };
        options = (options.0, options.1);
        let mut files: Vec<ManifestFile> = Vec::new();
        let mut ids: Vec<String> = Vec::new();
        let mut published_ids: Vec<String> = Vec::new();
        for item in root.get("Files").and_then(Value::as_array).ok_or_else(|| "清单缺少 Files。".to_owned())? {
            let value = item.as_object().ok_or_else(|| "清单文件条目无效。".to_owned())?;
            let state_raw = text_value(value, "State");
            if !is_known_state(&state_raw) { return Err("清单文件状态无效。".to_owned()); }
            let relative = text_value(value, "RelativePath");
            let destination_raw = text_value(value, "Destination");
            if relative.starts_with('\\') || relative.starts_with('/') || (relative.len() >= 2 && relative.as_bytes()[1] == b':')
                || !is_fully_qualified(&destination_raw) {
                return Err("清单文件路径越出实际目的地或与相对路径不符。".to_owned());
            }
            let destination = full_lexical(&destination_raw);
            let relative_match = directories.iter().any(|directory| within_path(directory, &destination)
                && (version >= 4 || eq_path(&full_lexical(&join_path(directory, &relative)), &destination)));
            if !relative_match { return Err("清单文件路径越出实际目的地或与相对路径不符。".to_owned()); }
            let file_source_raw = text_value(value, "Source");
            if !is_fully_qualified(&file_source_raw) || !within_path(&source_root, &full_lexical(&file_source_raw))
                || !eq_path(&full_lexical(&join_path(&source_root, &relative)), &full_lexical(&file_source_raw)) {
                return Err("清单源文件路径无效。".to_owned());
            }
            let file_source = full_lexical(&file_source_raw);
            let copy_destination_raw = if version >= 4 { text_value(value, "CopyDestination") } else { destination.clone() };
            let copy_destination = if copy_destination_raw.is_empty() { String::new() } else { full_lexical(&copy_destination_raw) };
            let mut file = ManifestFile {
                file_id: text_value(value, "FileId"),
                published_identity: text_value(value, "PublishedIdentity"),
                published_path: text_value(value, "PublishedPath"),
                source_identity: text_value(value, "SourceIdentity"),
                source_last_write_time_utc_ticks: value.get("SourceLastWriteTimeUtcTicks").and_then(Value::as_i64).unwrap_or(0),
                bound_manifests: Vec::new(),
                relative_path: relative.clone(),
                source: file_source,
                destination: destination.clone(),
                copy_destination,
                sort_handled: version >= 4 && value.get("SortHandled").and_then(Value::as_bool).unwrap_or(false),
                final_paths: Vec::new(),
                sort_candidates: Vec::new(),
                repairable_paths: Vec::new(),
                is_directory: value.get("IsDirectory").and_then(Value::as_bool).unwrap_or(false),
                state: state_raw.clone(),
                source_size: value.get("SourceSize").and_then(Value::as_i64).unwrap_or(0),
                destination_size: value.get("DestinationSize").and_then(Value::as_i64).unwrap_or(0),
                destination_creation_time_utc_ticks: value.get("DestinationCreationTimeUtcTicks").and_then(Value::as_i64).unwrap_or(0),
                destination_last_write_time_utc_ticks: value.get("DestinationLastWriteTimeUtcTicks").and_then(Value::as_i64).unwrap_or(0),
                destination_attributes: value.get("DestinationAttributes").and_then(Value::as_i64).unwrap_or(0) as u32,
                source_sha256: text_value(value, "SourceSha256"),
                destination_sha256: text_value(value, "DestinationSha256"),
                error: text_value(value, "Error"),
                sort_error: text_value(value, "SortError"),
                corrupt_backup: text_value(value, "CorruptBackup"),
            };
            if version >= 7 {
                let copied = state_is_copied(&file.state);
                if !is_guid_n(&file.file_id) || ids.iter().any(|existing| eq_path(existing, &file.file_id)) {
                    return Err("收卡文件缺少身份、身份重复或发布位置越界。".to_owned());
                }
                ids.push(file.file_id.clone());
                if copied {
                    let published_ok = !file.published_identity.is_empty() && !published_ids.contains(&file.published_identity)
                        && file.source_size >= 0
                        && directories.iter().any(|directory| within_path(directory, &file.published_path));
                    if file.source_identity.is_empty() || !published_ok {
                        return Err("收卡文件缺少身份、身份重复或发布位置越界。".to_owned());
                    }
                    published_ids.push(file.published_identity.clone());
                }
                for bound in value.get("BoundManifests").and_then(Value::as_array).ok_or_else(|| "收卡文件缺少 BoundManifests。".to_owned())? {
                    let raw = bound.as_str().unwrap_or("");
                    if raw.trim().is_empty() || !is_fully_qualified(raw) { return Err("目的地必须是完整的绝对文件夹路径。".to_owned()); }
                    let manifest = full_lexical(raw);
                    if !sort_manifest_paths.iter().any(|known| eq_path(known, &manifest)) {
                        return Err("文件关联的整理记录不属于本批。".to_owned());
                    }
                    if !file.bound_manifests.iter().any(|known| eq_path(known, &manifest)) { file.bound_manifests.push(manifest); }
                }
            }
            if !is_fully_qualified(&file.copy_destination) || !directories.iter().any(|directory| within_path(directory, &file.copy_destination)) {
                return Err("收卡原落点无效。".to_owned());
            }
            if version >= 4 {
                if let Some(candidates) = value.get("SortCandidates").and_then(Value::as_array) {
                    for candidate in candidates {
                        let item = candidate.as_object();
                        let manifest = item.map(|o| text_value(o, "Manifest")).or_else(|| candidate.get("manifest").and_then(Value::as_str).map(str::to_owned)).unwrap_or_default();
                        let path_value = item.map(|o| text_value(o, "Path")).or_else(|| candidate.get("path").and_then(Value::as_str).map(str::to_owned)).unwrap_or_default();
                        if manifest.is_empty() && path_value.is_empty() { return Err("清单整理候选无效。".to_owned()); }
                        file.sort_candidates.push(ManifestCandidate { manifest, path: path_value });
                    }
                }
                for final_item in value.get("FinalPaths").and_then(Value::as_array).ok_or_else(|| "收卡文件缺少 FinalPaths。".to_owned())? {
                    let raw = final_item.as_str().unwrap_or("");
                    if raw.trim().is_empty() || !is_fully_qualified(raw) { return Err("目的地必须是完整的绝对文件夹路径。".to_owned()); }
                    let final_path = full_lexical(raw);
                    if !directories.iter().any(|directory| within_path(directory, &final_path)) {
                        return Err("最终校验路径越出实际目的地。".to_owned());
                    }
                    file.final_paths.push(final_path);
                }
            }
            let source_digest_valid = is_hex_sha(&file.source_sha256);
            let awaiting_source_digest = version >= 3 && matches!(file.state.as_str(), "Copied" | "Verifying") && file.source_sha256.is_empty();
            if version < 5 && state_is_copied(&file.state) && (file.source_size < 0 || !(source_digest_valid || awaiting_source_digest)) {
                return Err("清单缺少此阶段应有的完整源文件 SHA-256 指纹。".to_owned());
            }
            if file.state == "Verified" && (!source_digest_valid || file.source_sha256 != file.destination_sha256 || file.source_size != file.destination_size) {
                return Err("清单逐文件通过结论缺少一致的全量 SHA-256 或大小。".to_owned());
            }
            if file.state == "Verifying" { file.state = "Copied".to_owned(); }
            files.push(file);
        }
        let mut copy_finished = version == 1 || bool_prop("CopyFinished");
        let enumeration_complete = bool_prop("EnumerationComplete");
        let cancelled = bool_prop("Cancelled");
        let error = text_value(root, "Error");
        if !copy_finished && cancelled && enumeration_complete && error.is_empty() && files.iter().all(|file| state_is_copied(&file.state)) {
            copy_finished = true;
        }
        let mut verification_error = text_value(root, "VerificationError");
        let verification_state = if version == 1 {
            let all_copied = copy_finished && enumeration_complete && error.is_empty() && !files.is_empty() && files.iter().all(|file| state_is_copied(&file.state));
            if files.iter().all(|file| file.state == "Verified") && all_copied { "Passed".to_owned() } else { "Incomplete".to_owned() }
        } else {
            let raw = text_value(root, "VerificationState");
            if !matches!(raw.as_str(), "NotStarted" | "Running" | "Passed" | "Failed" | "Incomplete" | "Skipped") {
                return Err("清单校验状态无效。".to_owned());
            }
            raw
        };
        let mut verification_state = verification_state.to_owned();
        if verification_state == "Running" {
            verification_state = "Incomplete".to_owned();
            verification_error = "上次软件关闭时校验尚在进行，请重新校验全批文件。".to_owned();
        }
        let all_copied_now = copy_finished && enumeration_complete && (error.is_empty() || bool_prop("SourceChanged"))
            && files.len() > 0 && files.iter().all(|file| state_is_copied(&file.state));
        if verification_state == "Passed" && (!all_copied_now || files.iter().any(|file| file.state != "Verified")) {
            return Err("清单通过结论与逐文件结果矛盾，拒绝显示通过。".to_owned());
        }
        // MarkUnfinished
        let source_changed = bool_prop("SourceChanged");
        let reason = if !error.is_empty() { error.clone() } else if source_changed { "源卡不在或源卡身份已经变化，未拷入。".to_owned() } else { "本次未拷入：批次因内部故障未完成。".to_owned() };
        for file in &mut files {
            if file.destination.is_empty() && !directories.is_empty() {
                file.destination = join_path(&directories[0], &file_name_text(&file.source));
            }
            if file.copy_destination.is_empty() { file.copy_destination = file.destination.clone(); }
            if file.state == "Pending" || file.state == "Copying" {
                if cancelled {
                    file.state = "Cancelled".to_owned();
                    file.error = "本次未拷入；可逐项重拷，或重新开始完整枚举。".to_owned();
                } else {
                    file.state = "Failed".to_owned();
                    file.error = reason.clone();
                }
            }
        }
        let mut sort_status = text_value(root, "SortStatus");
        let mut sort_projection_error = String::new();
        let read_only = version < 7;
        let mut location_error = text_value(root, "LocationError");
        let manifest_paths = vec![path.clone()];
        let owned = eq_path(&parent_text(&path), &full_lexical(&request.data_directory));
        if read_only {
            location_error = "旧版清单没有逐文件身份，仅供查阅，请保留原卡并人工核对。".to_owned();
        } else {
            if let Err(error) = read_sort_results_and_bind(&request, &directories, &mut files, &mut sort_manifest_paths, &mut sort_status) {
                return Err(error);
            }
            // Refresh projection (whole failure becomes SortProjectionError + Incomplete).
            let copied: Vec<usize> = files.iter().enumerate().filter(|(_, file)| state_is_copied(&file.state)).map(|(index, _)| index).collect();
            let refresh_request = LocationsRefreshRequest {
                manifest_paths: sort_manifest_paths.clone(),
                directories: directories.clone(),
                state_root: if sort_manifest_paths.is_empty() { String::new() } else { request.sorter_state_root.clone() },
                files: copied.iter().map(|&index| {
                    let file = &files[index];
                    LocationsFileRequest {
                        published_path: file.published_path.clone(),
                        published_identity: file.published_identity.clone(),
                        final_paths: file.final_paths.clone(),
                        candidates: file.sort_candidates.iter().map(|candidate| LocationCandidateRequest { manifest: candidate.manifest.clone(), path: candidate.path.clone() }).collect(),
                        bound_manifests: file.bound_manifests.clone(),
                    }
                }).collect(),
            };
            match locations_refresh_inner(&refresh_request) {
                Ok(projections) => {
                    for (position, &index) in copied.iter().enumerate() {
                        let projection = &projections[position];
                        let file = &mut files[index];
                        file.final_paths = projection.final_paths.clone();
                        file.repairable_paths = projection.repairable_paths.clone();
                        if projection.changed {
                            file.destination = projection.final_paths[0].clone();
                            file.state = "Copied".to_owned();
                            file.source_sha256.clear();
                            file.destination_sha256.clear();
                            file.destination_creation_time_utc_ticks = 0;
                            file.destination_last_write_time_utc_ticks = 0;
                            file.destination_attributes = 0;
                            if verification_state != "Skipped" {
                                verification_state = "Incomplete".to_owned();
                                verification_error = "历史批次的最终位置已更新，请核对原记录。".to_owned();
                            }
                        }
                    }
                }
                Err(projection_error) => {
                    for &index in &copied { files[index].repairable_paths.clear(); }
                    sort_projection_error = projection_error.clone();
                    verification_state = "Incomplete".to_owned();
                    verification_error = format!("校验未完成：{projection_error}");
                }
            }
            // Revalidate copied/verified locations and metadata.
            for file in &mut files {
                if !matches!(file.state.as_str(), "Verified" | "Copied") { continue; }
                let result: Result<(), String> = (|| {
                    for target in &file.final_paths {
                        ensure_no_links(target)?;
                        let exists = exists_any(target);
                        if !exists && file.final_paths.len() == 1 && file.repairable_paths.iter().any(|path| eq_path(path, target)) && sort_projection_error.is_empty() {
                            match std::fs::symlink_metadata(target) {
                                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                                    file.state = "Missing".to_owned();
                                    file.destination = target.clone();
                                    file.error = "副本缺失，请核对后补拷。".to_owned();
                                    return Err(file.error.clone());
                                }
                                _ => {}
                            }
                        }
                        if !exists {
                            return Err("副本发生变化，请重新校验。".to_owned());
                        }
                        let (length, write_ticks, _) = file_metadata_ticks(target)?;
                        if (file.final_paths.len() == 1 && length as i64 != file.destination_size)
                            || (file.state == "Verified" && file.final_paths.len() == 1 && write_ticks as i64 != file.destination_last_write_time_utc_ticks) {
                            return Err("副本发生变化，请重新校验。".to_owned());
                        }
                        if file.repairable_paths.iter().any(|path| eq_path(path, target)) {
                            let identity = read_identity_path(target)?;
                            if identity != file.published_identity {
                                return Err(format!("文件已被替换或不属于本批，拒绝操作：{target}"));
                            }
                        }
                    }
                    Ok(())
                })();
                if let Err(error) = result {
                    if file.state != "Missing" { file.state = "Copied".to_owned(); }
                    verification_state = "Incomplete".to_owned();
                    verification_error = error;
                }
            }
            if !matches!(verification_state.as_str(), "Running" | "Incomplete" | "Passed" | "Failed" | "Skipped") {
                verification_state = "NotStarted".to_owned();
            }
        }
        let copied_count = files.iter().filter(|file| state_is_copied(&file.state)).count() as i64;
        let all_copied = copy_finished && enumeration_complete && (error.is_empty() || source_changed)
            && files.len() > 0 && files.iter().all(|file| state_is_copied(&file.state));
        let can_continue = copy_finished && matches!(verification_state.as_str(), "Incomplete" | "Failed");
        let all_verified = all_copied && !read_only && !source_changed && verification_state == "Passed"
            && location_error.is_empty() && sort_projection_error.is_empty() && !manifest_paths.is_empty()
            && files.iter().all(|file| file.state == "Verified");
        Ok(ManifestLoadResult {
            id, source_root, explicit_destination, source_volume_identity: text_value(root, "SourceVolumeIdentity"),
            source_changed, started_at, copy_xml: options.0, copy_and_sort: options.1,
            skipped_xml: if version >= 4 { root.get("SkippedXml").and_then(Value::as_i64).unwrap_or(0) } else { 0 },
            skipped_thumbnails: if version >= 4 { root.get("SkippedThumbnails").and_then(Value::as_i64).unwrap_or(0) } else { 0 },
            skipped_system: if version >= 4 { root.get("SkippedSystem").and_then(Value::as_i64).unwrap_or(0) } else { 0 },
            skipped_system_uncounted_directories: if version >= 4 { root.get("SkippedSystemUncountedDirectories").and_then(Value::as_i64).unwrap_or(0) } else { 0 },
            sort_status, sort_projection_error, sort_manifest_paths, directories, manifest_paths,
            manifest_path: path, owned, enumeration_complete, cancelled, error, read_only, location_error,
            verified_after_cancellation: cancelled && all_verified && bool_prop("VerifiedAfterCancellation"),
            isolation_projection_skipped: bool_prop("IsolationProjectionSkipped"),
            copy_finished, copied_count, all_copied, can_continue_verification: can_continue,
            all_verified, verification_state, verification_error, files,
        })
    };
    match run() {
        Ok(result) => value(result),
        Err(error) => Err(load_error(error)),
    }
}

// ---------- session finalization / bind / orchestration plans ----------

#[derive(Deserialize, Serialize, Clone)]
#[serde(rename_all = "camelCase")]
struct UnfinishedFile {
    source: String,
    destination: String,
    copy_destination: String,
    state: String,
    error: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MarkUnfinishedRequest {
    cancelled: bool,
    error: String,
    manifest_error: String,
    source_changed: bool,
    first_directory: String,
    files: Vec<UnfinishedFile>,
}

fn mark_unfinished(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: MarkUnfinishedRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let reason = if !request.error.is_empty() { request.error.clone() }
        else if !request.manifest_error.trim().is_empty() { request.manifest_error.trim().to_owned() }
        else if request.source_changed { "源卡不在或源卡身份已经变化，未拷入。".to_owned() }
        else { "本次未拷入：批次因内部故障未完成。".to_owned() };
    let mut files = request.files;
    for file in &mut files {
        if file.destination.is_empty() && !request.first_directory.is_empty() {
            file.destination = join_path(&request.first_directory, &file_name_text(&file.source));
        }
        if file.copy_destination.is_empty() { file.copy_destination = file.destination.clone(); }
        if file.state == "Pending" || file.state == "Copying" {
            if request.cancelled {
                file.state = "Cancelled".to_owned();
                file.error = "本次未拷入；可逐项重拷，或重新开始完整枚举。".to_owned();
            } else {
                file.state = "Failed".to_owned();
                file.error = reason.clone();
            }
        }
    }
    value(serde_json::json!({ "files": files }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LocationsBindRequest {
    directories: Vec<String>,
    target: String,
    published_identity: String,
}

fn locations_bind(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: LocationsBindRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    if !request.directories.iter().any(|directory| within_path(directory, &request.target)) {
        return value(serde_json::json!({ "ok": false, "error": "整理落点与收卡批次不符。" }));
    }
    if let Err(error) = ensure_no_links(&request.target) { return value(serde_json::json!({ "ok": false, "error": error })); }
    match read_identity_path(&request.target) {
        Ok(identity) if identity == request.published_identity => value(serde_json::json!({ "ok": true, "error": "" })),
        Ok(_) => value(serde_json::json!({ "ok": false, "error": format!("文件已被替换或不属于本批，拒绝操作：{}", request.target) })),
        Err(error) => value(serde_json::json!({ "ok": false, "error": error })),
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CoordinatorSessionFile {
    is_copied: bool,
    sort_handled: bool,
    published_path: String,
    sort_manifest_paths: Vec<String>,
    #[serde(default)]
    published_identity: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CoordinatorSession {
    files: Vec<CoordinatorSessionFile>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CoordinatorAffectedRequest {
    root: String,
    manifest: String,
    sessions: Vec<CoordinatorSession>,
}

fn coordinator_affected(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: CoordinatorAffectedRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let mut indices = Vec::new();
    for (index, session) in request.sessions.iter().enumerate() {
        if !session.files.iter().any(|file| file.is_copied && within_path(&request.root, &file.published_path)) { continue; }
        let affected = if !request.manifest.is_empty() {
            session.files.iter().any(|file| file.sort_manifest_paths.iter().any(|manifest| eq_path(manifest, &request.manifest)))
        } else {
            session.files.iter().any(|file| file.is_copied && !file.sort_handled && !Path::new(&file.published_path).exists())
        };
        if affected { indices.push(index); }
    }
    value(serde_json::json!({ "indices": indices }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BatchFile {
    is_copied: bool,
    sort_handled: bool,
    supported: bool,
    published_path: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BatchPrepareRequest {
    read_only: bool,
    manifest_error: String,
    location_error: String,
    sort_projection_error: String,
    has_corrupt: bool,
    verification_state: String,
    copy_finished: bool,
    all_copied: bool,
    copy_and_sort: bool,
    sort_manifest_count: i64,
    files: Vec<BatchFile>,
    directories: Vec<String>,
}

fn batch_prepare(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: BatchPrepareRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let gate_error = if request.read_only || !request.manifest_error.is_empty() || !request.location_error.is_empty() {
        Some(format!("请先核对收卡清单及文件落点。{}{}", request.manifest_error, request.location_error))
    } else if !request.sort_projection_error.is_empty() {
        Some(request.sort_projection_error.clone())
    } else if request.has_corrupt {
        Some("存在校验坏项，请先核对副本。".to_owned())
    } else { None };
    if let Some(error) = gate_error {
        return value(serde_json::json!({ "ok": false, "error": error, "stop": true, "status": "",
            "verificationState": null, "clearCancelled": false, "markSortHandled": [], "directories": [] }));
    }
    let verification_state = if request.verification_state == "NotStarted" { Some("Skipped") } else { None };
    let clear_cancelled = request.copy_finished && request.all_copied;
    if !request.copy_and_sort {
        return value(serde_json::json!({ "ok": true, "error": "", "stop": true, "status": "未启用拷贝并整理",
            "verificationState": verification_state, "clearCancelled": clear_cancelled, "markSortHandled": [], "directories": [] }));
    }
    let mut mark_sort_handled = Vec::new();
    for (index, file) in request.files.iter().enumerate() {
        if file.is_copied && !file.sort_handled && !file.supported {
            mark_sort_handled.push(index);
        }
    }
    let any_pending = request.files.iter()
        .any(|file| file.is_copied && !file.sort_handled && file.supported);
    if !any_pending {
        let status = if request.sort_manifest_count == 0 { "本轮没有待分类的媒体，已拷入附件保留原位。" } else { "" };
        return value(serde_json::json!({ "ok": true, "error": "", "stop": true, "status": status,
            "verificationState": verification_state, "clearCancelled": clear_cancelled,
            "markSortHandled": mark_sort_handled, "directories": [] }));
    }
    let mut directories = Vec::new();
    for directory in &request.directories {
        let mut paths: Vec<String> = Vec::new();
        for file in &request.files {
            if !file.is_copied || file.sort_handled || !file.supported
                || !within_path(directory, &file.published_path) { continue; }
            if !paths.iter().any(|known| eq_path(known, &file.published_path)) { paths.push(file.published_path.clone()); }
        }
        if !paths.is_empty() { directories.push(serde_json::json!({ "directory": directory, "paths": paths })); }
    }
    value(serde_json::json!({ "ok": true, "error": "", "stop": false, "status": "",
        "verificationState": verification_state, "clearCancelled": clear_cancelled,
        "markSortHandled": mark_sort_handled, "directories": directories }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BatchOutcome {
    source: String,
    copied: bool,
    error: String,
    target: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BatchApplyRequest {
    directories: Vec<String>,
    files: Vec<CoordinatorSessionFile>,
    outcomes: Vec<BatchOutcome>,
    record_path: String,
    record_failed: bool,
    result_success: bool,
    result_message: String,
    result_cancelled: bool,
    cancellation_requested: bool,
    enumeration_errors: Vec<String>,
}

fn batch_apply(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let request: BatchApplyRequest = serde_json::from_value(payload).map_err(|error| failure(error.to_string()))?;
    let mut pending: Vec<bool> = request.files.iter().map(|file| file.is_copied && !file.sort_handled).collect();
    let mut location_error = String::new();
    let mut throw_error = String::new();
    let mut updates: Vec<Value> = Vec::new();
    for outcome in &request.outcomes {
        if !throw_error.is_empty() { break; }
        let index = request.files.iter().enumerate()
            .position(|(index, file)| pending[index] && eq_path(&file.published_path, &outcome.source));
        let Some(index) = index else {
            throw_error = "整理回执包含未请求或重复的文件。".to_owned();
            break;
        };
        pending[index] = false;
        let file = &request.files[index];
        let mut sort_error = outcome.error.clone();
        let mut bound_ok = false;
        let mut location_record = String::new();
        if outcome.copied {
            let record = if request.record_failed { String::new() } else { request.record_path.clone() };
            let within_round = request.directories.iter().any(|directory| within_path(directory, &outcome.target));
            let error = if !within_round {
                Some("整理落点与收卡批次不符。".to_owned())
            } else if let Err(error) = ensure_no_links(&outcome.target) {
                Some(error)
            } else {
                match read_identity_path(&outcome.target) {
                    Ok(identity) if identity == file.published_identity => None,
                    Ok(_) => Some(format!("文件已被替换或不属于本批，拒绝操作：{}", outcome.target)),
                    Err(error) => Some(error),
                }
            };
            if let Some(error) = error {
                location_error = error.clone();
                sort_error = error;
            } else {
                bound_ok = true;
                location_record = record;
            }
        }
        updates.push(serde_json::json!({
            "source": outcome.source, "sortError": sort_error, "boundOk": bound_ok,
            "publishedPath": if bound_ok { outcome.target.clone() } else { file.published_path.clone() },
            "finalPaths": if bound_ok { vec![outcome.target.clone()] } else { Vec::<String>::new() },
            "recordPath": location_record
        }));
    }
    let remaining = pending.iter().filter(|value| **value).count();
    if throw_error.is_empty() {
        if request.result_cancelled || request.cancellation_requested {
            throw_error = "__CANCEL__".to_owned();
        } else if !location_error.is_empty() {
            throw_error = location_error.clone();
        } else if remaining != 0 {
            throw_error = format!("缺少 {remaining} 项回执。{}", request.result_message);
        } else if !request.result_success && !updates.iter().any(|item| !item["sortError"].as_str().unwrap_or("").is_empty()) {
            throw_error = request.result_message.clone();
        }
    }
    let mut status = request.result_message.clone();
    if !request.enumeration_errors.is_empty() { status = format!("{status} {}", request.enumeration_errors.join("、")); }
    value(serde_json::json!({
        "updates": updates, "locationError": location_error, "throwError": throw_error,
        "status": status, "remaining": remaining,
    }))
}


#[cfg(test)]
mod tests {
    use super::*;

    fn call(op: (&str, Handler), payload: Value) -> Result<Value, ProcessingError> {
        let cancel = Cancellation::default();
        op.1(payload, &[], &cancel)
    }

    fn handler(name: &str) -> (&'static str, Handler) {
        OPERATIONS.iter().copied().find(|(candidate, _)| *candidate == name).unwrap()
    }

    #[test]
    fn template_resolve_uses_rust_rules_and_validates_boundary() {
        let root = std::env::temp_dir().join("ingest-rust-test-root");
        let root_text = root.to_string_lossy().into_owned();
        let result = call(handler("ingest.template.resolve"), serde_json::json!({
            "root": root_text, "template": r"{年份}\{月份}\{日期}\{项目}",
            "year": 26, "month": 12, "day": 25, "project": " 商业:TVC "
        })).unwrap();
        let path = result["path"].as_str().unwrap();
        assert!(path.ends_with(r"26\12\25\商业_TVC"), "{path}");
        let bad = call(handler("ingest.template.resolve"), serde_json::json!({
            "root": root_text, "template": "{未知}", "year": 26, "month": 12, "day": 25, "project": ""
        }));
        assert!(matches!(bad, Err(ProcessingError::Failure(message)) if message.contains("不支持的变量")));
    }

    #[test]
    fn suffix_sanitize_and_resolve_are_idempotent() {
        let clean = call(handler("ingest.suffix.sanitize"), serde_json::json!({ "suffix": " 商业:TVC " })).unwrap();
        assert_eq!(clean["suffix"], "商业_TVC");
        let resolved = call(handler("ingest.suffix.resolve"), serde_json::json!({
            "automatic": r"C:\dest\2612\261220", "custom": null, "suffix": " 商业:TVC "
        })).unwrap();
        assert_eq!(resolved["finalPath"], r"C:\dest\2612\261220_商业_TVC");
        assert_eq!(resolved["explicitDestination"], resolved["finalPath"]);
    }

    #[test]
    fn cleanup_owned_temp_never_deletes_foreign_replacement() {
        let path = std::env::temp_dir().join(format!("ingest-owned-temp-{}.tmp", std::process::id()));
        std::fs::write(&path, b"foreign").unwrap();
        let text = path.to_string_lossy().into_owned();
        cleanup_owned_temp(&text, "not-the-owner-identity");
        assert!(path.exists(), "identity mismatch must preserve foreign file");
        let owned = OwnedHandle::open(&text, READ_DATA | DELETE_ACCESS).unwrap();
        let identity = owned.identity(&text).unwrap();
        drop(owned);
        cleanup_owned_temp(&text, &identity);
        assert!(!path.exists(), "matching owned temp must be removed");
    }

    #[test]
    fn recover_move_matches_identity_and_respects_record_order() {
        let root = std::env::temp_dir().join(format!("ingest-recover-{}", std::process::id()));
        let folder = root.join("_extension_sort_results");
        std::fs::create_dir_all(&folder).unwrap();
        let source = root.join("missing.jpg");
        let target = root.join("moved.jpg");
        std::fs::write(&target, b"photo").unwrap();
        let identity = read_identity_path(&path_text(&target)).unwrap();
        for name in ["results-2.json", "results-1.json"] {
            let record = serde_json::json!({
                "Root": root, "RecordType": "ExtensionSortResult", "UndoSupported": true,
                "Message": name, "Files": [{"Source": source, "Target": target, "Copied": true}]
            });
            std::fs::write(folder.join(name), record.to_string()).unwrap();
        }
        let result = call(handler("ingest.locations.recover"), serde_json::json!({
            "directories": [root], "sorterStateRoot": root.join("sorter-state"),
            "files": [
                {"index": 0, "publishedPath": source, "publishedIdentity": "another-file"},
                {"index": 1, "publishedPath": source, "publishedIdentity": identity}
            ]
        })).unwrap();
        assert_eq!(result["moves"].as_array().unwrap().len(), 1);
        assert_eq!(result["moves"][0]["index"], 1);
        assert_eq!(result["moves"][0]["message"], "results-1.json");
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn sort_record_reader_reports_message_and_outcomes() {
        let path = std::env::temp_dir().join(format!("ingest-sort-read-{}.json", std::process::id()));
        std::fs::write(&path, r#"{"RecordType":"ExtensionSortResult","UndoSupported":true,"Root":"C:/material","Files":[{"Source":"a.jpg","Copied":false,"Error":"x"}]}"#).unwrap();
        let parsed = call(handler("ingest.sort.read"), serde_json::json!({ "path": path.to_string_lossy() })).unwrap();
        assert_eq!(parsed["recordType"], "ExtensionSortResult");
        assert_eq!(parsed["message"], "按后缀整理已结束");
        assert_eq!(parsed["files"][0]["error"], "x");
        let _ = std::fs::remove_file(path);
    }
}
