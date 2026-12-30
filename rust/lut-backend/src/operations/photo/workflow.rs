use super::model::*;
use crate::ProcessingError;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::fs;
use std::path::Path;
use windows::core::PCWSTR;
use windows::Win32::Storage::FileSystem::{MoveFileExW, MOVE_FILE_FLAGS, MOVEFILE_REPLACE_EXISTING};

pub(crate) fn wide(value: &str) -> Vec<u16> {
    value.encode_utf16().chain(std::iter::once(0)).collect()
}

pub(crate) fn move_file(source: &str, destination: &str, replace: bool) -> Result<(), String> {
    let source_wide = wide(source);
    let destination_wide = wide(destination);
    let flags = if replace {
        MOVEFILE_REPLACE_EXISTING
    } else {
        MOVE_FILE_FLAGS(0)
    };
    unsafe {
        MoveFileExW(
            PCWSTR(source_wide.as_ptr()),
            PCWSTR(destination_wide.as_ptr()),
            flags,
        )
    }
    .map_err(|error| error.message().to_string())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BeginRequest {
    output_directory: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct BeginResponse {
    staging_directory: String,
}
pub(crate) fn layout_begin(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: BeginRequest = parse(payload)?;
    fs::create_dir_all(&request.output_directory).map_err(|error| failure(error.to_string()))?;
    let staging = combine(
        &request.output_directory,
        &format!(".photolayout-stage-{}", normalize_guid(&new_guid())),
    );
    fs::create_dir_all(&staging).map_err(|error| failure(error.to_string()))?;
    value(BeginResponse {
        staging_directory: staging,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PlanPathsRequest {
    directory: String,
    count: i32,
    extension: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PathsResponse {
    paths: Vec<String>,
}
pub(crate) fn layout_plan_paths(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PlanPathsRequest = parse(payload)?;
    if request.count < 0 {
        return Err(failure("count"));
    }
    let mut paths = Vec::new();
    let mut index = 1i32;
    while paths.len() < request.count as usize {
        let name = format!("拼版{index:02}");
        let jpg = combine(&request.directory, &format!("{name}.jpg"));
        let png = combine(&request.directory, &format!("{name}.png"));
        if Path::new(&jpg).exists() || Path::new(&png).exists() {
            index += 1;
            continue;
        }
        paths.push(combine(&request.directory, &format!("{name}{}", request.extension)));
        index += 1;
    }
    value(PathsResponse { paths })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StagedEntry {
    temporary: String,
    destination: String,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PublishRequest {
    #[serde(default)]
    staged: Vec<StagedEntry>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct GeneratedResponse {
    generated: Vec<String>,
}
pub(crate) fn layout_publish(payload: Value, _binary: &[u8], cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PublishRequest = parse(payload)?;
    let mut generated: Vec<String> = Vec::new();
    for entry in &request.staged {
        if let Err(error) = cancel.check() {
            for path in generated.iter().rev() {
                let _ = fs::remove_file(path);
            }
            return Err(error);
        }
        if let Err(error) = move_file(&entry.temporary, &entry.destination, false) {
            for path in generated.iter().rev() {
                let _ = fs::remove_file(path);
            }
            return Err(failure(error));
        }
        generated.push(entry.destination.clone());
    }
    value(GeneratedResponse { generated })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CleanupRequest {
    #[serde(default)]
    generated: Vec<String>,
    #[serde(default)]
    staged: Vec<String>,
    #[serde(default)]
    staging_directory: Option<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CleanupFailure {
    path: String,
    message: String,
    is_directory: bool,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CleanupResponse {
    failures: Vec<CleanupFailure>,
}
pub(crate) fn layout_cleanup(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: CleanupRequest = parse(payload)?;
    let mut failures = Vec::new();
    let mut remove = |path: &str, directory: bool| {
        let result = if directory {
            if Path::new(path).exists() {
                fs::remove_dir(path).map_err(|error| error.to_string())
            } else {
                Ok(())
            }
        } else {
            fs::remove_file(path).or_else(|error| {
                if error.kind() == std::io::ErrorKind::NotFound {
                    Ok(())
                } else {
                    Err(error.to_string())
                }
            })
        };
        if let Err(message) = result {
            failures.push(CleanupFailure {
                path: path.to_owned(),
                message,
                is_directory: directory,
            });
        }
    };
    for path in &request.generated {
        remove(path, false);
    }
    for path in &request.staged {
        remove(path, false);
    }
    if let Some(directory) = &request.staging_directory {
        remove(directory, true);
    }
    value(CleanupResponse { failures })
}


