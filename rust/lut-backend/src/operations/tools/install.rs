//! Dependency install decisions: cache reuse, target preparation, package
//! verification, archive member plans, range validation, and transactional
//! commit/rollback with temporary-file cleanup.

use super::model::{
    deserialize, find_existing_in_cache, full_path, hash_file_cancellable, serialize, HashError,
    OperationOutcome, ToolFileDefinition, MAXIMUM_ARCHIVE_DICTIONARY_BYTES,
    MAXIMUM_DOWNLOAD_BYTES,
};
use super::model::ToolDefinition;
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

static TOKEN_COUNTER: AtomicU64 = AtomicU64::new(0);

fn unique_token() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    let count = TOKEN_COUNTER.fetch_add(1, Ordering::Relaxed);
    let high = (nanos >> 64) as u64 ^ (u64::from(std::process::id()) << 32);
    let low = nanos as u64 ^ count.wrapping_mul(0x9e37_79b9_7f4a_7c15);
    format!("{high:016x}{low:016x}")
}

fn missing_tool() -> OperationOutcome {
    OperationOutcome::error("keyNotFound", "工具清单中没有该工具。")
}

fn matches_swallow(path: &Path, expected: &str, cancel: &Cancellation) -> Result<bool, ProcessingError> {
    match hash_file_cancellable(path, cancel) {
        Ok(actual) => Ok(actual.eq_ignore_ascii_case(expected)),
        Err(HashError::Io(_)) => Ok(false),
        Err(HashError::Cancelled(processing)) => Err(processing),
    }
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct BeginRequest {
    tool: Option<ToolDefinition>,
    cache_directory: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct BeginResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    action: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    target: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    target_directory: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    temporary: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    staged_package: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    offset: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    length: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    compression_method: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    expected_sha256: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    expected_package_sha256: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    maximum_bytes: Option<u64>,
}

impl BeginResponse {
    fn from_outcome(outcome: OperationOutcome) -> Self {
        Self {
            outcome,
            action: None,
            path: None,
            target: None,
            target_directory: None,
            temporary: None,
            staged_package: None,
            offset: None,
            length: None,
            compression_method: None,
            expected_sha256: None,
            expected_package_sha256: None,
            maximum_bytes: None,
        }
    }
}

pub(super) fn execute_begin(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: BeginRequest = deserialize(payload, "tools.install.begin")?;
    let Some(tool) = request.tool else {
        return serialize(BeginResponse::from_outcome(missing_tool()));
    };
    let cache_directory = request.cache_directory.unwrap_or_default();
    let cache_root = match full_path(&cache_directory) {
        Ok(path) => path,
        Err(error) => return serialize(BeginResponse::from_outcome(OperationOutcome::error("path", error))),
    };
    let cache_text = cache_root.to_string_lossy().into_owned();
    if let Ok(Some(existing)) = find_existing_in_cache(&tool, &cache_text) {
        if matches_swallow(Path::new(&existing), &tool.file_sha256, cancel)? {
            let mut response = BeginResponse::from_outcome(OperationOutcome::ok());
            response.action = Some("reuse".to_owned());
            response.path = Some(existing);
            return serialize(response);
        }
    }
    let target_directory_path = cache_root.join(&tool.id).join(&tool.version);
    let target_directory = target_directory_path.to_string_lossy().into_owned();
    if let Err(error) = fs::create_dir_all(&target_directory_path) {
        return serialize(BeginResponse::from_outcome(OperationOutcome::error_with_detail(
            "prepareDirectory",
            "准备工具目录失败。",
            error.to_string(),
        ).with_path(target_directory)));
    }
    let target_path = target_directory_path.join(&tool.file_name);
    let target = target_path.to_string_lossy().into_owned();
    let target_exists = target_path.is_file();
    if target_exists
        && matches_swallow(Path::new(&target), &tool.file_sha256, cancel)?
    {
        let mut response = BeginResponse::from_outcome(OperationOutcome::ok());
        response.action = Some("reuse".to_owned());
        response.path = Some(target);
        return serialize(response);
    }
    if tool.kind.eq_ignore_ascii_case("range-entry") {
        if tool.byte_range_offset < 0
            || tool.byte_range_length <= 0
            || (tool.byte_range_length as u64) > MAXIMUM_DOWNLOAD_BYTES
            || !matches!(tool.compression_method, 0 | 8)
        {
            return serialize(BeginResponse::from_outcome(OperationOutcome::error(
                "invalidData",
                format!("{} 单文件下载范围无效。", tool.display_name),
            )));
        }
        let token = unique_token();
        let mut response = BeginResponse::from_outcome(OperationOutcome::ok());
        response.action = Some("downloadRange".to_owned());
        response.target = Some(target.clone());
        response.temporary = Some(format!("{target}.{token}.part"));
        response.offset = Some(tool.byte_range_offset);
        response.length = Some(tool.byte_range_length);
        response.compression_method = Some(tool.compression_method);
        response.expected_sha256 = Some(tool.file_sha256.clone());
        response.maximum_bytes = Some(MAXIMUM_DOWNLOAD_BYTES);
        return serialize(response);
    }
    let staged = cache_root.join(format!("{}.part", unique_token()));
    let expected_package = if tool.package_sha256.trim().is_empty() {
        tool.file_sha256.clone()
    } else {
        tool.package_sha256.clone()
    };
    let mut response = BeginResponse::from_outcome(OperationOutcome::ok());
    response.action = Some("downloadPackage".to_owned());
    response.target = Some(target);
    response.target_directory = Some(target_directory);
    response.staged_package = Some(staged.to_string_lossy().into_owned());
    response.expected_package_sha256 = Some(expected_package);
    response.maximum_bytes = Some(MAXIMUM_DOWNLOAD_BYTES);
    serialize(response)
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct PackageRequest {
    tool: Option<ToolDefinition>,
    staged_package: Option<String>,
    target_directory: Option<String>,
    target: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PackageEntryResponse {
    file_name: String,
    entry_path: String,
    sha256: String,
    temporary: String,
    destination: String,
    hash_message_name: String,
    missing_message: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PackageResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    action: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    archive_format: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    target: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    target_directory: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    maximum_bytes: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    maximum_archive_dictionary_bytes: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    entry_size_error: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    entries: Option<Vec<PackageEntryResponse>>,
}

impl PackageResponse {
    fn from_outcome(outcome: OperationOutcome) -> Self {
        Self {
            outcome,
            action: None,
            path: None,
            archive_format: None,
            target: None,
            target_directory: None,
            maximum_bytes: None,
            maximum_archive_dictionary_bytes: None,
            entry_size_error: None,
            entries: None,
        }
    }
}

fn verify_package_hash(
    tool: &ToolDefinition,
    path: &Path,
    cancel: &Cancellation,
) -> Result<Result<(), ProcessingError>, ProcessingError> {
    let expected = if tool.package_sha256.trim().is_empty() {
        &tool.file_sha256
    } else {
        &tool.package_sha256
    };
    match hash_file_cancellable(path, cancel) {
        Ok(actual) => {
            if actual.eq_ignore_ascii_case(expected) {
                Ok(Ok(()))
            } else {
                Ok(Err(ProcessingError::Failure(format!(
                    "{} SHA-256 校验失败，未登记该文件。",
                    tool.display_name
                ))))
            }
        }
        Err(HashError::Cancelled(processing)) => Err(processing),
        Err(HashError::Io(io)) => Ok(Err(ProcessingError::Failure(format!(
            "saveIo:{}",
            io
        )))),
    }
}

pub(super) fn execute_package(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: PackageRequest = deserialize(payload, "tools.install.package")?;
    let Some(tool) = request.tool else {
        return serialize(PackageResponse::from_outcome(missing_tool()));
    };
    let Some(staged) = request.staged_package else {
        return serialize(PackageResponse::from_outcome(OperationOutcome::error("path", "缺少下载包路径。")));
    };
    let Some(target_directory) = request.target_directory else {
        return serialize(PackageResponse::from_outcome(OperationOutcome::error("path", "缺少目标目录。")));
    };
    let Some(target) = request.target else {
        return serialize(PackageResponse::from_outcome(OperationOutcome::error("path", "缺少目标路径。")));
    };
    let staged_path = PathBuf::from(&staged);
    match verify_package_hash(&tool, &staged_path, cancel)? {
        Ok(()) => {}
        Err(ProcessingError::Failure(message)) => {
            if let Some(detail) = message.strip_prefix("saveIo:") {
                return serialize(PackageResponse::from_outcome(OperationOutcome::error_with_detail(
                    "saveIo",
                    "读取下载包失败。",
                    detail,
                )));
            }
            return serialize(PackageResponse::from_outcome(OperationOutcome::error("invalidData", message)));
        }
        Err(other) => return Err(other),
    }
    let direct_executable = tool.kind.eq_ignore_ascii_case("executable")
        && tool.entry_path.trim().is_empty();
    if tool.kind.eq_ignore_ascii_case("file")
        || tool.kind.eq_ignore_ascii_case("model")
        || direct_executable
    {
        match hash_file_cancellable(&staged_path, cancel) {
            Ok(actual) => {
                if !actual.eq_ignore_ascii_case(&tool.file_sha256) {
                    return serialize(PackageResponse::from_outcome(OperationOutcome::error(
                        "invalidData",
                        format!("{} SHA-256 校验失败，未登记该文件。", tool.display_name),
                    )));
                }
            }
            Err(HashError::Cancelled(processing)) => return Err(processing),
            Err(HashError::Io(io)) => {
                return serialize(PackageResponse::from_outcome(OperationOutcome::error_with_detail(
                    "saveIo",
                    "读取下载包失败。",
                    io.to_string(),
                )));
            }
        }
        if let Err(error) = fs::rename(&staged_path, Path::new(&target)) {
            return serialize(PackageResponse::from_outcome(OperationOutcome::error_with_detail(
                "saveIo",
                "保存下载文件失败。",
                error.to_string(),
            )));
        }
        let mut response = PackageResponse::from_outcome(OperationOutcome::ok());
        response.action = Some("complete".to_owned());
        response.path = Some(target);
        return serialize(response);
    }
    let archived_executable = tool.kind.eq_ignore_ascii_case("executable")
        && !tool.entry_path.trim().is_empty();
    if !tool.kind.eq_ignore_ascii_case("archive-files")
        && !tool.kind.eq_ignore_ascii_case("onnx-runtime")
        && !archived_executable
    {
        return serialize(PackageResponse::from_outcome(OperationOutcome::error(
            "invalidData",
            format!("工具清单中的下载类型无效：{}", tool.kind),
        )));
    }
    let mut files: Vec<ToolFileDefinition> = Vec::new();
    files.push(ToolFileDefinition {
        file_name: tool.file_name.clone(),
        entry_path: tool.entry_path.clone(),
        file_sha256: tool.file_sha256.clone(),
    });
    files.extend(tool.companion_files.clone());
    let seven_zip = staged.to_lowercase().ends_with(".7z")
        || tool.download_url.to_lowercase().ends_with(".7z");
    let target_directory_path = PathBuf::from(&target_directory);
    let mut entries = Vec::with_capacity(files.len());
    for file in files {
        let destination_path = target_directory_path.join(&file.file_name);
        let destination = destination_path.to_string_lossy().into_owned();
        let (temporary, hash_message_name) = if seven_zip {
            (format!("{destination}.part"), tool.display_name.clone())
        } else {
            (
                format!("{destination}.{}.part", unique_token()),
                file.file_name.clone(),
            )
        };
        entries.push(PackageEntryResponse {
            file_name: file.file_name,
            missing_message: format!("{} 包内缺少 {}。", tool.display_name, file.entry_path),
            entry_path: file.entry_path,
            sha256: file.file_sha256,
            temporary,
            destination,
            hash_message_name,
        });
    }
    let mut response = PackageResponse::from_outcome(OperationOutcome::ok());
    response.action = Some("extract".to_owned());
    response.archive_format = Some(if seven_zip { "sevenZip".to_owned() } else { "zip".to_owned() });
    response.target = Some(target);
    response.target_directory = Some(target_directory);
    response.maximum_bytes = Some(MAXIMUM_DOWNLOAD_BYTES);
    response.maximum_archive_dictionary_bytes = Some(MAXIMUM_ARCHIVE_DICTIONARY_BYTES);
    response.entry_size_error = Some("推理库文件大小异常。".to_owned());
    response.entries = Some(entries);
    serialize(response)
}

#[derive(Default, Deserialize, Clone)]
#[serde(rename_all = "camelCase", default)]
struct CommitEntryRequest {
    temporary: Option<String>,
    destination: Option<String>,
    sha256: Option<String>,
    hash_message_name: Option<String>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct CommitRequest {
    entries: Vec<CommitEntryRequest>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SimpleResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
}

fn remove_quiet(path: &Path) {
    let _ = fs::remove_file(path);
}

fn cleanup_paths(paths: &[String]) {
    for path in paths {
        if !path.is_empty() {
            remove_quiet(Path::new(path));
        }
    }
}

fn rollback_committed(committed: &[(PathBuf, Option<PathBuf>)]) {
    for (destination, backup) in committed.iter().rev() {
        let _ = fs::remove_file(destination);
        if let Some(backup) = backup {
            let _ = fs::rename(backup, destination);
        }
    }
}

pub(super) fn execute_commit(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CommitRequest = deserialize(payload, "tools.install.commit")?;
    let entries: Vec<(String, String, String, String)> = request
        .entries
        .into_iter()
        .map(|entry| {
            (
                entry.temporary.unwrap_or_default(),
                entry.destination.unwrap_or_default(),
                entry.sha256.unwrap_or_default(),
                entry.hash_message_name.unwrap_or_default(),
            )
        })
        .collect();
    let all_temps: Vec<String> = entries.iter().map(|entry| entry.0.clone()).collect();
    for (temporary, _destination, expected, name) in &entries {
        match hash_file_cancellable(Path::new(temporary), cancel) {
            Ok(actual) => {
                if !actual.eq_ignore_ascii_case(expected) {
                    cleanup_paths(&all_temps);
                    return serialize(SimpleResponse {
                        outcome: OperationOutcome::error(
                            "invalidData",
                            format!("{name} SHA-256 校验失败，未登记该文件。"),
                        ),
                    });
                }
            }
            Err(HashError::Cancelled(processing)) => {
                cleanup_paths(&all_temps);
                return Err(processing);
            }
            Err(HashError::Io(io)) => {
                cleanup_paths(&all_temps);
                return serialize(SimpleResponse {
                    outcome: OperationOutcome::error_with_detail("saveIo", "校验临时文件失败。", io.to_string()),
                });
            }
        }
    }
    let backup_token = unique_token();
    let mut committed: Vec<(PathBuf, Option<PathBuf>)> = Vec::new();
    for (temporary, destination, _expected, _name) in &entries {
        let destination_path = PathBuf::from(destination);
        if let Some(parent) = destination_path.parent() {
            if !parent.as_os_str().is_empty() {
                if let Err(error) = fs::create_dir_all(parent) {
                    rollback_committed(&committed);
                    cleanup_paths(&all_temps);
                    return serialize(SimpleResponse {
                        outcome: OperationOutcome::error_with_detail("saveIo", "创建目标目录失败。", error.to_string()),
                    });
                }
            }
        }
        let backup = if destination_path.exists() {
            let backup_path = PathBuf::from(format!("{destination}.{backup_token}.bak"));
            match fs::rename(&destination_path, &backup_path) {
                Ok(()) => Some(backup_path),
                Err(error) => {
                    rollback_committed(&committed);
                    cleanup_paths(&all_temps);
                    return serialize(SimpleResponse {
                        outcome: OperationOutcome::error_with_detail("saveIo", "备份旧文件失败。", error.to_string()),
                    });
                }
            }
        } else {
            None
        };
        match fs::rename(Path::new(temporary), &destination_path) {
            Ok(()) => committed.push((destination_path, backup)),
            Err(error) => {
                if let Some(backup_path) = backup {
                    let _ = fs::rename(&backup_path, &destination_path);
                }
                rollback_committed(&committed);
                cleanup_paths(&all_temps);
                return serialize(SimpleResponse {
                    outcome: OperationOutcome::error_with_detail("saveIo", "保存工具文件失败。", error.to_string()),
                });
            }
        }
    }
    for (_destination, backup) in committed {
        if let Some(backup_path) = backup {
            remove_quiet(&backup_path);
        }
    }
    serialize(SimpleResponse { outcome: OperationOutcome::ok() })
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct CleanupRequest {
    files: Vec<String>,
}

pub(super) fn execute_cleanup(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CleanupRequest = deserialize(payload, "tools.install.cleanup")?;
    cleanup_paths(&request.files);
    serialize(SimpleResponse { outcome: OperationOutcome::ok() })
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct RangeHeadRequest {
    tool: Option<ToolDefinition>,
    effective_url: Option<String>,
    content_length: Option<i64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct RangeHeadResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    total: Option<i64>,
}

pub(super) fn execute_range_head(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: RangeHeadRequest = deserialize(payload, "tools.install.range-head")?;
    let Some(tool) = request.tool else {
        return serialize(RangeHeadResponse {
            outcome: missing_tool(),
            total: None,
        });
    };
    let url = request.effective_url.unwrap_or_default();
    let https = url
        .split(':')
        .next()
        .is_some_and(|scheme| scheme.eq_ignore_ascii_case("https"));
    let Some(total) = request.content_length else {
        return serialize(RangeHeadResponse {
            outcome: OperationOutcome::error(
                "invalidData",
                format!("{} 官方下载源不支持此版本的单文件范围。", tool.display_name),
            ),
            total: None,
        });
    };
    let end_exclusive = tool
        .byte_range_offset
        .checked_add(tool.byte_range_length);
    let supported = https
        && end_exclusive.is_some_and(|end| end <= total);
    if !supported {
        return serialize(RangeHeadResponse {
            outcome: OperationOutcome::error(
                "invalidData",
                format!("{} 官方下载源不支持此版本的单文件范围。", tool.display_name),
            ),
            total: None,
        });
    }
    serialize(RangeHeadResponse { outcome: OperationOutcome::ok(), total: Some(total) })
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct RangeAcceptRequest {
    tool: Option<ToolDefinition>,
    offset: Option<i64>,
    length: Option<i64>,
    total: Option<i64>,
    status_code: Option<i32>,
    content_range_from: Option<i64>,
    content_range_to: Option<i64>,
    content_range_length: Option<i64>,
}

pub(super) fn execute_range_accept(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: RangeAcceptRequest = deserialize(payload, "tools.install.range-accept")?;
    let Some(tool) = request.tool else {
        return serialize(SimpleResponse { outcome: missing_tool() });
    };
    let offset = request.offset.unwrap_or(0);
    let length = request.length.unwrap_or(0);
    let total = request.total.unwrap_or(0);
    let end = offset.checked_add(length).and_then(|value| value.checked_sub(1));
    let accepted = request.status_code == Some(206)
        && request.content_range_from == Some(offset)
        && request.content_range_to == end
        && request.content_range_length == Some(total);
    if !accepted {
        return serialize(SimpleResponse {
            outcome: OperationOutcome::error(
                "invalidData",
                format!("{} 下载源没有返回清单中的单文件范围。", tool.display_name),
            ),
        });
    }
    serialize(SimpleResponse { outcome: OperationOutcome::ok() })
}
