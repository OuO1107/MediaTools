//! Catalog, tool definition, and shared outcome models for dependency tools.

use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::fs::File;
use std::io::Read;
use std::path::{Path, PathBuf};

pub(crate) const MAXIMUM_DOWNLOAD_BYTES: u64 = 256 * 1024 * 1024;
pub(crate) const MAXIMUM_ARCHIVE_DICTIONARY_BYTES: u64 = 128 * 1024 * 1024;

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", default)]
pub(crate) struct ToolDefinition {
    pub id: String,
    pub display_name: String,
    pub kind: String,
    pub version: String,
    pub file_name: String,
    pub alternate_file_names: Vec<String>,
    pub download_url: String,
    pub package_sha256: String,
    pub entry_path: String,
    pub file_sha256: String,
    pub byte_range_offset: i64,
    pub byte_range_length: i64,
    pub compression_method: i32,
    pub official_url: String,
    pub latest_version_url: String,
    pub version_arguments: String,
    pub version_prefix: String,
    pub companion_files: Vec<ToolFileDefinition>,
}

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", default)]
pub(crate) struct ToolFileDefinition {
    pub file_name: String,
    pub entry_path: String,
    pub file_sha256: String,
}

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", default)]
pub(crate) struct ToolCatalog {
    pub tools: Vec<ToolDefinition>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct OperationOutcome {
    pub status: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

impl OperationOutcome {
    pub fn ok() -> Self {
        Self { status: "ok".to_owned(), code: None, message: None, path: None, detail: None }
    }

    pub fn error(code: &str, message: impl Into<String>) -> Self {
        Self {
            status: "error".to_owned(),
            code: Some(code.to_owned()),
            message: Some(message.into()),
            path: None,
            detail: None,
        }
    }

    pub fn error_with_detail(code: &str, message: impl Into<String>, detail: impl Into<String>) -> Self {
        let mut outcome = Self::error(code, message);
        outcome.detail = Some(detail.into());
        outcome
    }

    pub fn with_path(mut self, path: impl Into<String>) -> Self {
        self.path = Some(path.into());
        self
    }
}

pub(crate) fn deserialize<T: for<'de> Deserialize<'de>>(
    payload: Value,
    operation: &str,
) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("{operation} 请求无效：{error}")))
}

pub(crate) fn serialize<T: Serialize>(value: T) -> Result<Value, ProcessingError> {
    serde_json::to_value(value).map_err(|error| ProcessingError::Failure(error.to_string()))
}

pub(crate) fn select_tool<'a>(tools: &'a [ToolDefinition], id: &str) -> Option<&'a ToolDefinition> {
    tools.iter().find(|tool| tool.id.eq_ignore_ascii_case(id))
}

pub(crate) fn full_path(path: &str) -> Result<PathBuf, String> {
    if path.is_empty() || path.contains('\0') {
        return Err(format!("路径无效：{path}"));
    }
    std::path::absolute(path).map_err(|error| error.to_string())
}

fn ci_value<'a>(map: &'a serde_json::Map<String, Value>, key: &str) -> Option<&'a Value> {
    map.iter().find(|(name, _)| name.eq_ignore_ascii_case(key)).map(|(_, value)| value)
}

fn ci_string(map: &serde_json::Map<String, Value>, key: &str) -> Result<String, String> {
    match ci_value(map, key) {
        None | Some(Value::Null) => Ok(String::new()),
        Some(Value::String(text)) => Ok(text.clone()),
        Some(_) => Err(format!("属性 {key} 不是字符串。")),
    }
}

fn ci_string_array(map: &serde_json::Map<String, Value>, key: &str) -> Result<Vec<String>, String> {
    match ci_value(map, key) {
        None | Some(Value::Null) => Ok(Vec::new()),
        Some(Value::Array(items)) => {
            let mut result = Vec::with_capacity(items.len());
            for item in items {
                match item {
                    Value::String(text) => result.push(text.clone()),
                    Value::Null => result.push(String::new()),
                    _ => return Err(format!("属性 {key} 含非字符串元素。")),
                }
            }
            Ok(result)
        }
        Some(_) => Err(format!("属性 {key} 不是数组。")),
    }
}

fn ci_i64(map: &serde_json::Map<String, Value>, key: &str) -> Result<i64, String> {
    match ci_value(map, key) {
        None | Some(Value::Null) => Ok(0),
        Some(value) => value.as_i64().ok_or_else(|| format!("属性 {key} 不是整数。")),
    }
}

fn ci_i32(map: &serde_json::Map<String, Value>, key: &str) -> Result<i32, String> {
    match ci_value(map, key) {
        None | Some(Value::Null) => Ok(0),
        Some(value) => value
            .as_i64()
            .and_then(|number| i32::try_from(number).ok())
            .ok_or_else(|| format!("属性 {key} 不是 32 位整数。")),
    }
}

fn parse_file(value: &Value) -> Result<ToolFileDefinition, String> {
    let map = value.as_object().ok_or_else(|| "文件项不是对象。".to_owned())?;
    Ok(ToolFileDefinition {
        file_name: ci_string(map, "fileName")?,
        entry_path: ci_string(map, "entryPath")?,
        file_sha256: ci_string(map, "fileSha256")?,
    })
}

fn parse_tool(value: &Value) -> Result<ToolDefinition, String> {
    let map = value.as_object().ok_or_else(|| "工具项不是对象。".to_owned())?;
    let mut companion_files = Vec::new();
    match ci_value(map, "companionFiles") {
        None | Some(Value::Null) => {}
        Some(Value::Array(items)) => {
            for item in items {
                companion_files.push(parse_file(item)?);
            }
        }
        Some(_) => return Err("属性 companionFiles 不是数组。".to_owned()),
    }
    Ok(ToolDefinition {
        id: ci_string(map, "id")?,
        display_name: ci_string(map, "displayName")?,
        kind: ci_string(map, "kind")?,
        version: ci_string(map, "version")?,
        file_name: ci_string(map, "fileName")?,
        alternate_file_names: ci_string_array(map, "alternateFileNames")?,
        download_url: ci_string(map, "downloadUrl")?,
        package_sha256: ci_string(map, "packageSha256")?,
        entry_path: ci_string(map, "entryPath")?,
        file_sha256: ci_string(map, "fileSha256")?,
        byte_range_offset: ci_i64(map, "byteRangeOffset")?,
        byte_range_length: ci_i64(map, "byteRangeLength")?,
        compression_method: ci_i32(map, "compressionMethod")?,
        official_url: ci_string(map, "officialUrl")?,
        latest_version_url: ci_string(map, "latestVersionUrl")?,
        version_arguments: ci_string(map, "versionArguments")?,
        version_prefix: ci_string(map, "versionPrefix")?,
        companion_files,
    })
}

/// Parses and validates the embedded tool manifest, matching the original
/// case-insensitive deserializer and validation messages.
pub(crate) fn load_catalog(text: &str) -> Result<ToolCatalog, (&'static str, String)> {
    let root: Value = serde_json::from_str(text).map_err(|error| ("json", error.to_string()))?;
    if root.is_null() {
        return Err(("invalidData", "外部工具清单为空。".to_owned()));
    }
    let map = root
        .as_object()
        .ok_or_else(|| ("json", "外部工具清单不是 JSON 对象。".to_owned()))?;
    let mut tools = Vec::new();
    match ci_value(map, "tools") {
        None | Some(Value::Null) => {}
        Some(Value::Array(items)) => {
            for item in items {
                let tool = parse_tool(item).map_err(|message| ("json", message))?;
                tools.push(tool);
            }
        }
        Some(_) => return Err(("json", "属性 tools 不是数组。".to_owned())),
    }
    if tools.is_empty() {
        return Err(("invalidData", "外部工具清单有字段缺失。".to_owned()));
    }
    for tool in &tools {
        let missing = [
            &tool.id,
            &tool.display_name,
            &tool.version,
            &tool.file_name,
            &tool.download_url,
            &tool.file_sha256,
            &tool.official_url,
            &tool.latest_version_url,
        ]
        .iter()
        .any(|value| value.trim().is_empty());
        if missing {
            return Err(("invalidData", "外部工具清单有字段缺失。".to_owned()));
        }
    }
    for (index, tool) in tools.iter().enumerate() {
        if tools[..index].iter().any(|other| other.id.eq_ignore_ascii_case(&tool.id)) {
            return Err(("invalidData", "外部工具清单含重复 ID。".to_owned()));
        }
    }
    Ok(ToolCatalog { tools })
}

/// Returns the first existing cached candidate under root or root/id/version.
pub(crate) fn find_existing_in_cache(
    tool: &ToolDefinition,
    cache_directory: &str,
) -> Result<Option<String>, String> {
    if cache_directory.trim().is_empty() {
        return Ok(None);
    }
    let root = full_path(cache_directory)?;
    let mut names: Vec<&str> = Vec::new();
    names.push(tool.file_name.as_str());
    for alternate in &tool.alternate_file_names {
        if !alternate.trim().is_empty() {
            names.push(alternate.as_str());
        }
    }
    let folders = [root.clone(), root.join(&tool.id).join(&tool.version)];
    for folder in &folders {
        for name in &names {
            let candidate = folder.join(name);
            if candidate.is_file() {
                return Ok(Some(candidate.to_string_lossy().into_owned()));
            }
        }
    }
    Ok(None)
}

pub(crate) fn hash_file_cancellable(
    path: &Path,
    cancel: &Cancellation,
) -> Result<String, HashError> {
    let mut file = File::open(path).map_err(HashError::Io)?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 131_072];
    loop {
        cancel.check().map_err(HashError::Cancelled)?;
        let read = file.read(&mut buffer).map_err(HashError::Io)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(format!("{:x}", hasher.finalize()))
}

pub(crate) fn hash_file(path: &Path) -> Result<String, std::io::Error> {
    hash_file_cancellable(path, &Cancellation::default())
        .map_err(|error| match error {
            HashError::Io(io) => io,
            HashError::Cancelled(_) => std::io::Error::other("unexpected cancellation"),
        })
}

pub(crate) enum HashError {
    Io(std::io::Error),
    Cancelled(ProcessingError),
}
