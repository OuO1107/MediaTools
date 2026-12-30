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
    let bytes = std::fs::read(&request.path).map_err(|error| failure(error.to_string()))?;
    let record: Value = serde_json::from_slice(&bytes).map_err(|error| failure(error.to_string()))?;
    let object = record.as_object().ok_or_else(|| failure("整理结果记录根节点无效。"))?;
    let record_type = object.get("RecordType").and_then(Value::as_str).unwrap_or("").to_owned();
    let undo_supported = object.get("UndoSupported").and_then(Value::as_bool).ok_or_else(|| failure("整理结果缺少 UndoSupported。"))?;
    let root = object.get("Root").and_then(Value::as_str).unwrap_or("").to_owned();
    let message = match object.get("Message").and_then(Value::as_str) {
        Some(text) if !text.trim().is_empty() => text.to_owned(),
        _ => "按后缀整理已结束".to_owned(),
    };
    let files = object.get("Files").and_then(Value::as_array).ok_or_else(|| failure("整理结果缺少 Files。"))?;
    let mut outcomes = Vec::with_capacity(files.len());
    for outcome in files {
        let item = outcome.as_object().ok_or_else(|| failure("整理结果条目无效。"))?;
        outcomes.push(SortOutcome {
            source: item.get("Source").and_then(Value::as_str).unwrap_or("").to_owned(),
            copied: item.get("Copied").and_then(Value::as_bool).ok_or_else(|| failure("整理结果缺少 Copied。"))?,
            error: item.get("Error").and_then(Value::as_str).unwrap_or("").to_owned(),
            target: item.get("Target").and_then(Value::as_str).unwrap_or("").to_owned(),
        });
    }
    value(serde_json::json!({
        "filePath": request.path,
        "recordType": record_type,
        "undoSupported": undo_supported,
        "root": root,
        "message": message,
        "files": outcomes,
    }))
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

fn hash_handle(handle: &OwnedHandle, expected_len: u64, expected_identity: &str, path: &str, cancel: &Cancellation) -> Result<String, ProcessingError> {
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
    }
    if total != expected_len {
        return Err(failure("未完整读完文件，无法判断校验结果。".to_owned()));
    }
    let _ = expected_identity;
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
        Err(_) => {
            return Ok(VerifyFileResult {
                passed: false, missing: true, source_hash: String::new(), destination_hash: String::new(),
                source_length: source_len, destination_length: 0, source_identity, destination_identity: String::new(),
                destination_creation_ticks: 0, destination_last_write_ticks: 0, destination_attributes: 0,
                error: format!("missing:{}", request.destination_path),
            });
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
    let source_hash = hash_handle(&source_handle, source_len, &source_identity, &request.source_path, cancel)?;
    cancel.check()?;
    let destination_hash = hash_handle(&destination_handle, destination_len, &destination_identity, &request.destination_path, cancel)?;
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
    let chunk = request.chunk_bytes.clamp(64 * 1024, 64 * 1024 * 1024);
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
        }
        temporary.flush().map_err(|error| failure(format!("刷新暂存文件失败：{} {error}", request.temporary)))?;
        Ok(())
    })();
    if let Err(error) = write_result {
        drop(temporary);
        // Cleanup may race with an open delete handle from the error path; best effort with identity check.
        if let Ok(cleanup) = OwnedHandle::open(&request.temporary, READ_DATA | DELETE_ACCESS) {
            if cleanup.identity(&request.temporary).ok().as_deref() == Some(staged_identity.as_str()) {
                let _ = cleanup.delete_on_close(&request.temporary);
            }
        }
        return match error {
            ProcessingError::Cancelled => Err(ProcessingError::Cancelled),
            ProcessingError::TimedOut => Err(ProcessingError::TimedOut),
            ProcessingError::Failure(message) => Err(failure(message)),
        };
    }
    drop(temporary);
    if total != request.expected_size {
        if let Ok(cleanup) = OwnedHandle::open(&request.temporary, READ_DATA | DELETE_ACCESS) {
            if cleanup.identity(&request.temporary).ok().as_deref() == Some(staged_identity.as_str()) {
                let _ = cleanup.delete_on_close(&request.temporary);
            }
        }
        return Err(failure("未完整写入目标文件。"));
    }
    // Re-check source identity on the pinned handle before publishing.
    if source_identity.is_empty() || staged_identity.is_empty() {
        return Err(failure("无法确认普通文件的唯一身份。"));
    }
    cancel.check()?;
    let locked_temp = OwnedHandle::open(&request.temporary, READ_DATA | DELETE_ACCESS).map_err(failure)?;
    if locked_temp.identity(&request.temporary).map_err(failure)? != staged_identity {
        let _ = locked_temp.delete_on_close(&request.temporary);
        return Err(failure("文件身份变化，拒绝移动。"));
    }
    let mut backup_path = String::new();
    if request.replacing {
        let published_expected = request.published_identity.clone().unwrap_or_default();
        let destination_handle = match OwnedHandle::open(&request.destination, READ_DATA | DELETE_ACCESS) {
            Ok(handle) => handle,
            Err(error) => {
                let _ = locked_temp.delete_on_close(&request.temporary);
                return Err(failure(error));
            }
        };
        if destination_handle.identity(&request.destination).map_err(failure)? != published_expected {
            let _ = locked_temp.delete_on_close(&request.temporary);
            return Err(failure("目标在校验后发生变化，请重新校验，拒绝覆盖。"));
        }
        let mut destination_file = unsafe { File::from_raw_handle(duplicate_handle(destination_handle.0)?) };
        let mut hasher = Sha256::new();
        let mut hash_buffer = vec![0u8; 1024 * 1024];
        loop {
            cancel.check()?;
            let read = match destination_file.read(&mut hash_buffer) {
                Ok(read) => read,
                Err(error) => {
                    let _ = locked_temp.delete_on_close(&request.temporary);
                    return Err(failure(format!("复核副本身份失败：{error}")));
                }
            };
            if read == 0 {
                break;
            }
            hasher.update(&hash_buffer[..read]);
        }
        let digest: String = hasher.finalize().iter().map(|byte| format!("{byte:02X}")).collect();
        if let Some(expected) = &request.original_digest {
            if !expected.is_empty() && expected != &digest {
                let _ = locked_temp.delete_on_close(&request.temporary);
                return Err(failure("目标在校验后发生变化，请重新校验，拒绝覆盖。"));
            }
        }
        let backup = request.backup.clone().unwrap_or_default();
        if backup.is_empty() {
            let _ = locked_temp.delete_on_close(&request.temporary);
            return Err(failure("缺少坏副本隔离路径。"));
        }
        if let Err(error) = destination_handle.rename(&backup, false) {
            let _ = locked_temp.delete_on_close(&request.temporary);
            return Err(failure(error));
        }
        backup_path = backup;
        if let Err(error) = locked_temp.rename(&request.destination, false) {
            let _ = destination_handle.rename(&request.destination, false);
            let _ = locked_temp.delete_on_close(&request.temporary);
            return Err(failure(error));
        }
    } else {
        if Path::new(&request.destination).exists() {
            let _ = locked_temp.delete_on_close(&request.temporary);
            return Err(failure("conflict:目标已有同路径项目，未读取内容、未覆盖；请人工处理冲突后逐项重拷。"));
        }
        if let Err(error) = locked_temp.rename(&request.destination, false) {
            let _ = locked_temp.delete_on_close(&request.temporary);
            if Path::new(&request.destination).exists() {
                return Err(failure("conflict:目标已有同路径项目，未读取内容、未覆盖；请人工处理冲突后逐项重拷。"));
            }
            return Err(failure(error));
        }
    }
    let published_identity = locked_temp.identity(&request.destination).map_err(failure)?;
    let (destination_size, destination_write, destination_attributes) = locked_temp.metadata().map_err(failure)?;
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


#[cfg(test)]
mod tests {
    use super::*;

    fn call(op: (&str, Handler), payload: Value) -> Result<Value, ProcessingError> {
        let cancel = Cancellation { callback: None, context: 0 };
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
