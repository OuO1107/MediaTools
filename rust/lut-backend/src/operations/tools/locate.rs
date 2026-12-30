//! Tool location decisions: configured paths, cache lookup, fixed/system
//! directories, PATH lookup, and bounded directory scanning.

use super::model::{
    deserialize, find_existing_in_cache, full_path, select_tool, serialize, OperationOutcome,
    ToolDefinition,
};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::{HashSet, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};

#[cfg(windows)]
use std::os::windows::fs::MetadataExt;

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct LocalRequest {
    folder: Option<String>,
    tools: Vec<ToolDefinition>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct FolderRequest {
    id: Option<String>,
    folder: Option<String>,
    max_depth: i32,
    tools: Vec<ToolDefinition>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct CacheFindRequest {
    tool: Option<ToolDefinition>,
    cache_directory: Option<String>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct FindRequest {
    tool: Option<ToolDefinition>,
    configured_path: Option<String>,
    base_directory: Option<String>,
    dependency_cache_candidates: Vec<String>,
    system_folders: SystemFolders,
    path_env: Option<String>,
    loaded_runtime_module: Option<String>,
    xaml_module_path: Option<String>,
}

#[derive(Deserialize, Default, Clone)]
#[serde(rename_all = "camelCase", default)]
struct SystemFolders {
    program_files: String,
    program_files_x86: String,
    local_application_data: String,
    user_profile: String,
    common_application_data: String,
    application_data: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct MediaPaths {
    ffmpeg: Option<String>,
    ffprobe: Option<String>,
    model: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LocalResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    paths: Option<MediaPaths>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PathResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    path: Option<String>,
}

fn directory_not_found() -> OperationOutcome {
    OperationOutcome::error("directoryNotFound", "所选工具目录不存在。")
}

pub(super) fn execute_local(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: LocalRequest = deserialize(payload, "tools.locate.local")?;
    let Some(folder) = request.folder.as_deref() else {
        return serialize(LocalResponse {
            outcome: OperationOutcome::error("path", "路径为空。"),
            paths: None,
        });
    };
    let root = match full_path(folder) {
        Ok(path) => path,
        Err(error) => {
            return serialize(LocalResponse { outcome: OperationOutcome::error("path", error), paths: None });
        }
    };
    if !root.is_dir() {
        return serialize(LocalResponse { outcome: directory_not_found(), paths: None });
    }
    let mut selected = Vec::with_capacity(3);
    for id in ["ffmpeg", "ffprobe", "orientation-model"] {
        match select_tool(&request.tools, id).cloned() {
            Some(tool) => selected.push(tool),
            None => {
                return serialize(LocalResponse {
                    outcome: OperationOutcome::error("keyNotFound", format!("工具清单中没有 {id}。")),
                    paths: None,
                });
            }
        }
    }
    let (ffmpeg_tool, ffprobe_tool, model_tool) = (&selected[0], &selected[1], &selected[2]);
    let paths = MediaPaths {
        ffmpeg: find_in_directory(&ffmpeg_tool, &root, 2),
        ffprobe: find_in_directory(&ffprobe_tool, &root, 2),
        model: find_in_directory(&model_tool, &root, 2),
    };
    serialize(LocalResponse { outcome: OperationOutcome::ok(), paths: Some(paths) })
}

pub(super) fn execute_folder(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: FolderRequest = deserialize(payload, "tools.locate.folder")?;
    if !(0..=2).contains(&request.max_depth) {
        return serialize(PathResponse {
            outcome: OperationOutcome::error("argumentOutOfRange", "手动扫描最多向下两层。")
                .with_path("maxDepth"),
            path: None,
        });
    }
    let Some(folder) = request.folder.as_deref() else {
        return serialize(PathResponse {
            outcome: OperationOutcome::error("path", "路径为空。"),
            path: None,
        });
    };
    let root = match full_path(folder) {
        Ok(path) => path,
        Err(error) => {
            return serialize(PathResponse { outcome: OperationOutcome::error("path", error), path: None });
        }
    };
    if !root.is_dir() {
        return serialize(PathResponse { outcome: directory_not_found(), path: None });
    }
    let id = request.id.as_deref().unwrap_or("");
    let Some(tool) = select_tool(&request.tools, id).cloned() else {
        return serialize(PathResponse {
            outcome: OperationOutcome::error("keyNotFound", format!("工具清单中没有 {id}。")),
            path: None,
        });
    };
    let found = find_in_directory(&tool, &root, request.max_depth as usize);
    serialize(PathResponse { outcome: OperationOutcome::ok(), path: found })
}

pub(super) fn execute_cache_find(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CacheFindRequest = deserialize(payload, "tools.cache.find")?;
    let Some(tool) = request.tool else {
        return serialize(PathResponse {
            outcome: OperationOutcome::error("keyNotFound", "工具清单中没有该工具。"),
            path: None,
        });
    };
    let cache_directory = request.cache_directory.unwrap_or_default();
    match find_existing_in_cache(&tool, &cache_directory) {
        Ok(path) => serialize(PathResponse { outcome: OperationOutcome::ok(), path }),
        Err(error) => serialize(PathResponse {
            outcome: OperationOutcome::error("path", error),
            path: None,
        }),
    }
}

pub(super) fn execute_find(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: FindRequest = deserialize(payload, "tools.locate.find")?;
    let Some(tool) = request.tool.clone() else {
        return serialize(PathResponse {
            outcome: OperationOutcome::error("keyNotFound", "工具清单中没有该工具。"),
            path: None,
        });
    };
    let found = find_tool(&request, &tool);
    serialize(PathResponse { outcome: OperationOutcome::ok(), path: found })
}

fn find_tool(request: &FindRequest, tool: &ToolDefinition) -> Option<String> {
    if let Some(configured) = request.configured_path.as_deref() {
        if !configured.trim().is_empty() {
            if let Some(found) = find_configured(tool, configured) {
                return Some(found);
            }
        }
    }
    for directory in fixed_directories(request) {
        if let Some(found) = find_in_directory(tool, &directory, 2) {
            return Some(found);
        }
    }
    if tool.id.eq_ignore_ascii_case("onnx-runtime") {
        if let Some(loaded) = request.loaded_runtime_module.as_deref() {
            if !loaded.trim().is_empty() {
                return Some(loaded.to_owned());
            }
        }
        if let Some(xaml) = request.xaml_module_path.as_deref() {
            if !xaml.trim().is_empty() {
                if let Some(parent) = Path::new(xaml).parent() {
                    let sibling = parent.join("onnxruntime.dll");
                    if sibling.is_file() {
                        return Some(sibling.to_string_lossy().into_owned());
                    }
                }
            }
        }
    }
    if tool.id.eq_ignore_ascii_case("mpv") {
        // MPV is deliberately never resolved from PATH.
        return None;
    }
    if let Some(path) = request.path_env.as_deref() {
        if !path.trim().is_empty() {
            for directory in path.split(';') {
                let trimmed = directory.trim().trim_matches('"');
                if trimmed.is_empty() {
                    continue;
                }
                if let Some(found) = find_in_directory(tool, Path::new(trimmed), 0) {
                    return Some(found);
                }
            }
        }
    }
    for directory in common_directories(tool, &request.system_folders) {
        if let Some(found) = find_in_directory(tool, &directory, 2) {
            return Some(found);
        }
    }
    None
}

fn fixed_directories(request: &FindRequest) -> Vec<PathBuf> {
    let mut candidates: Vec<String> = Vec::new();
    if let Some(base) = request.base_directory.as_deref() {
        let base_path = Path::new(base);
        candidates.push(base.to_owned());
        candidates.push(base_path.join("tools").to_string_lossy().into_owned());
        candidates.push(base_path.join("Dependencies").to_string_lossy().into_owned());
    }
    candidates.extend(request.dependency_cache_candidates.iter().cloned());
    candidates.push(
        Path::new(&request.system_folders.application_data)
            .join("MediaTools")
            .join("Tools")
            .to_string_lossy()
            .into_owned(),
    );
    let mut result = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    for candidate in candidates {
        if candidate.trim().is_empty() {
            continue;
        }
        let Ok(full) = full_path(&candidate) else {
            continue;
        };
        let key = full.to_string_lossy().to_lowercase();
        if seen.insert(key) {
            result.push(full);
        }
    }
    result
}

fn common_directories(tool: &ToolDefinition, folders: &SystemFolders) -> Vec<PathBuf> {
    let mut result = Vec::new();
    if matches!(tool.id.as_str(), "ffmpeg" | "ffprobe") {
        let mut push = |base: &str, children: &[&str]| {
            let mut path = PathBuf::from(base);
            for child in children {
                path.push(child);
            }
            result.push(path);
        };
        push(&folders.program_files, &["FFmpeg", "bin"]);
        push(&folders.program_files, &["Gyan", "ffmpeg", "bin"]);
        push(&folders.program_files_x86, &["FFmpeg", "bin"]);
        push(&folders.local_application_data, &["Programs", "ffmpeg", "bin"]);
        push(&folders.user_profile, &["scoop", "apps", "ffmpeg", "current", "bin"]);
        push(&folders.common_application_data, &["chocolatey", "bin"]);
    } else if tool.id.eq_ignore_ascii_case("orientation-model") {
        result.push(
            Path::new(&folders.program_files)
                .join("MediaTools")
                .join("Assets")
                .join("Models"),
        );
    }
    result
}

fn matches_tool_name(tool: &ToolDefinition, name: &str) -> bool {
    name.eq_ignore_ascii_case(&tool.file_name)
        || tool
            .alternate_file_names
            .iter()
            .any(|alternate| !alternate.trim().is_empty() && name.eq_ignore_ascii_case(alternate))
}

fn find_configured(tool: &ToolDefinition, configured: &str) -> Option<String> {
    let full = full_path(configured).ok()?;
    if full.is_file() {
        let name = full.file_name()?.to_string_lossy();
        return if matches_tool_name(tool, &name) {
            Some(full.to_string_lossy().into_owned())
        } else {
            None
        };
    }
    if full.is_dir() {
        return find_in_directory(tool, &full, 2);
    }
    None
}

fn is_reparse_point(path: &Path) -> bool {
    let Ok(metadata) = fs::symlink_metadata(path) else {
        return true;
    };
    if metadata.file_type().is_symlink() {
        return true;
    }
    #[cfg(windows)]
    {
        return metadata.file_attributes() & 0x400 != 0;
    }
    #[allow(unreachable_code)]
    false
}

pub(super) fn find_in_directory(
    tool: &ToolDefinition,
    directory: &Path,
    max_depth: usize,
) -> Option<String> {
    let directory_text = directory.to_string_lossy();
    if directory_text.trim().is_empty() {
        return None;
    }
    let root = full_path(&directory_text).ok()?;
    if let Ok(Some(cached)) = find_existing_in_cache(tool, &root.to_string_lossy()) {
        return Some(cached);
    }
    if !root.is_dir() {
        return None;
    }
    let mut queue: VecDeque<(PathBuf, usize)> = VecDeque::new();
    queue.push_back((root, 0));
    while let Some((current, depth)) = queue.pop_front() {
        for name in std::iter::once(&tool.file_name).chain(
            tool.alternate_file_names
                .iter()
                .filter(|alternate| !alternate.trim().is_empty()),
        ) {
            let candidate = current.join(name);
            if candidate.is_file() {
                return Some(candidate.to_string_lossy().into_owned());
            }
        }
        if depth >= max_depth {
            continue;
        }
        let Ok(entries) = fs::read_dir(&current) else {
            continue;
        };
        for entry in entries {
            let Ok(entry) = entry else {
                continue;
            };
            let path = entry.path();
            if path.is_dir() && !is_reparse_point(&path) {
                queue.push_back((path, depth + 1));
            }
        }
    }
    None
}
