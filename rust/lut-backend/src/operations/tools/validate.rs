//! Dependency validation: executable version checks, runtime/model probes,
//! and model checksum decision.

use super::model::{
    deserialize, full_path, hash_file, serialize, OperationOutcome, ToolDefinition,
};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::io::Read;
use std::path::Path;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

#[cfg(windows)]
use std::os::windows::process::CommandExt;

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const VERSION_TIMEOUT: Duration = Duration::from_millis(5000);

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct StartRequest {
    tool: Option<ToolDefinition>,
    path: Option<String>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct FinishRequest {
    tool: Option<ToolDefinition>,
    probe_kind: Option<String>,
    path: Option<String>,
    ok: bool,
    error: Option<String>,
    product_version: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ValidateResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    status_kind: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    probe_kind: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    version: Option<String>,
}

fn error_response(outcome: OperationOutcome) -> ValidateResponse {
    ValidateResponse {
        outcome,
        status_kind: None,
        probe_kind: None,
        path: None,
        version: None,
    }
}

fn missing_tool() -> ValidateResponse {
    error_response(OperationOutcome::error("keyNotFound", "工具清单中没有该工具。"))
}

fn eq_ignore_case(left: &str, right: &str) -> bool {
    left.eq_ignore_ascii_case(right)
}

fn read_pipe<R: Read + Send + 'static>(mut pipe: R) -> std::thread::JoinHandle<String> {
    std::thread::spawn(move || {
        let mut bytes = Vec::new();
        let _ = pipe.read_to_end(&mut bytes);
        String::from_utf8_lossy(&bytes).into_owned()
    })
}

fn run_executable_version(tool: &ToolDefinition, path: &str) -> ValidateResponse {
    let arguments = if tool.version_arguments.trim().is_empty() {
        "-version".to_owned()
    } else {
        tool.version_arguments.clone()
    };
    let mut command = Command::new(path);
    command
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    #[cfg(windows)]
    {
        command.raw_arg(arguments);
        command.creation_flags(CREATE_NO_WINDOW);
    }
    #[cfg(not(windows))]
    {
        command.args(arguments.split_whitespace());
    }
    let mut child = match command.spawn() {
        Ok(child) => child,
        Err(error) => {
            return error_response(OperationOutcome::error_with_detail(
                "launchFailed",
                format!("无法启动 {}。", tool.display_name),
                error.to_string(),
            ));
        }
    };
    let stdout_handle = child.stdout.take().map(read_pipe);
    let stderr_handle = child.stderr.take().map(read_pipe);
    let started = Instant::now();
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) => {
                if started.elapsed() >= VERSION_TIMEOUT {
                    let _ = child.kill();
                    let _ = child.wait();
                    return error_response(OperationOutcome::error(
                        "timeout",
                        format!("{} 版本检查超时。", tool.display_name),
                    ));
                }
                std::thread::sleep(Duration::from_millis(20));
            }
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                return error_response(OperationOutcome::error("io", error.to_string()));
            }
        }
    };
    let stdout = stdout_handle
        .and_then(|handle| handle.join().ok())
        .unwrap_or_default();
    let stderr = stderr_handle
        .and_then(|handle| handle.join().ok())
        .unwrap_or_default();
    let mut line = String::new();
    for candidate in format!("{stdout}\n{stderr}").split('\n') {
        let trimmed = candidate.trim();
        if trimmed.to_lowercase().starts_with(&tool.version_prefix.to_lowercase()) {
            line = trimmed.to_owned();
            break;
        }
    }
    if !status.success() || line.is_empty() {
        return error_response(OperationOutcome::error(
            "invalidData",
            format!("所选 {} 未通过版本校验。", tool.display_name),
        ));
    }
    if line.chars().count() > 120 {
        line = line.chars().take(120).collect();
    }
    ValidateResponse {
        outcome: OperationOutcome::ok(),
        status_kind: Some("version".to_owned()),
        probe_kind: None,
        path: Some(path.to_owned()),
        version: Some(line),
    }
}

pub(super) fn execute_start(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: StartRequest = deserialize(payload, "tools.validate.start")?;
    let Some(tool) = request.tool else {
        return serialize(missing_tool());
    };
    let Some(path) = request.path.as_deref() else {
        return serialize(error_response(OperationOutcome::error("path", "校验路径为空。")));
    };
    let full = match full_path(path) {
        Ok(path) => path,
        Err(error) => return serialize(error_response(OperationOutcome::error("path", error))),
    };
    let missing_message = format!("未找到 {} 文件，路径：{}", tool.display_name, full.to_string_lossy());
    if !full.is_file() {
        return serialize(ValidateResponse {
            outcome: OperationOutcome::error("fileNotFound", missing_message),
            status_kind: None,
            probe_kind: None,
            path: Some(full.to_string_lossy().into_owned()),
            version: None,
        });
    }
    let full_text = full.to_string_lossy().into_owned();
    if tool.kind.eq_ignore_ascii_case("executable") || tool.kind.eq_ignore_ascii_case("range-entry") {
        return serialize(run_executable_version(&tool, &full_text));
    }
    let probe_kind = if tool.id.eq_ignore_ascii_case("mpv") {
        "mpv"
    } else if tool.kind.eq_ignore_ascii_case("onnx-runtime") {
        "onnxRuntime"
    } else if tool.kind.eq_ignore_ascii_case("model") {
        "model"
    } else {
        return serialize(error_response(OperationOutcome::error(
            "invalidData",
            format!("工具清单中的类型无效：{}", tool.kind),
        )));
    };
    serialize(ValidateResponse {
        outcome: OperationOutcome::ok(),
        status_kind: Some("probe".to_owned()),
        probe_kind: Some(probe_kind.to_owned()),
        path: Some(full_text),
        version: None,
    })
}

pub(super) fn execute_finish(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: FinishRequest = deserialize(payload, "tools.validate.finish")?;
    let Some(tool) = request.tool else {
        return serialize(missing_tool());
    };
    let path = request.path.unwrap_or_default();
    let probe_kind = request.probe_kind.as_deref().unwrap_or("");
    if probe_kind == "mpv" {
        if !request.ok {
            return serialize(error_response(OperationOutcome::error(
                "invalidData",
                request.error.unwrap_or_default(),
            )));
        }
        return serialize(ValidateResponse {
            outcome: OperationOutcome::ok(),
            status_kind: Some("version".to_owned()),
            probe_kind: None,
            path: Some(path),
            version: Some(tool.version),
        });
    }
    if probe_kind == "onnxRuntime" {
        if !request.ok {
            return serialize(error_response(OperationOutcome::error(
                "invalidData",
                format!("推理库缺少 OrtGetApiBase 接口，路径：{path}"),
            )));
        }
        let product = request.product_version.unwrap_or_default();
        let version = if product.trim().is_empty() { tool.version } else { product };
        return serialize(ValidateResponse {
            outcome: OperationOutcome::ok(),
            status_kind: Some("version".to_owned()),
            probe_kind: None,
            path: Some(path),
            version: Some(version),
        });
    }
    if probe_kind == "model" {
        let hash = match hash_file(Path::new(&path)) {
            Ok(hash) => hash,
            Err(error) => return serialize(error_response(OperationOutcome::error("io", error.to_string()))),
        };
        let version = if eq_ignore_case(&hash, &tool.file_sha256) {
            tool.version
        } else {
            "自选模型".to_owned()
        };
        return serialize(ValidateResponse {
            outcome: OperationOutcome::ok(),
            status_kind: Some("version".to_owned()),
            probe_kind: None,
            path: Some(path),
            version: Some(version),
        });
    }
    serialize(error_response(OperationOutcome::error(
        "invalidData",
        "工具清单中的类型无效。",
    )))
}
