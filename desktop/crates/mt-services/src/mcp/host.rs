//! `--mcp` stdio JSON-RPC 宿主、会话与在线状态信标。

use super::automation;
use super::catalog;
use super::executor::McpExecutor;
use mt_backend::Backend;
use mt_contract::ops::names;
use mt_platform::PlatformBundle;
use serde_json::{Value, json};
use std::io::{BufRead, Write};
use std::path::{Path, PathBuf};
use std::sync::Arc;

pub const STATE_FILE_NAME: &str = "mcp-state.json";

fn now_utc_rfc3339() -> String {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default();
    let secs = now.as_secs() as i64;
    let millis = now.subsec_millis();
    let days = secs.div_euclid(86_400);
    let sod = secs.rem_euclid(86_400);
    let (h, m, s) = (sod / 3600, (sod % 3600) / 60, sod % 60);
    // Howard Hinnant civil_from_days
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let mo = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = if mo <= 2 { y + 1 } else { y };
    format!("{y:04}-{mo:02}-{d:02}T{h:02}:{m:02}:{s:02}.{millis:03}Z")
}

pub fn state_path(config_dir: &Path) -> PathBuf {
    config_dir.join(STATE_FILE_NAME)
}

pub fn write_heartbeat(config_dir: &Path, client_name: &str) {
    let _ = std::fs::create_dir_all(config_dir);
    let now = now_utc_rfc3339();
    let name = if client_name.trim().is_empty() {
        "AI 客户端"
    } else {
        client_name.trim()
    };
    let payload = json!({
        "pid": std::process::id(),
        "clientName": name,
        "startedAtUtc": now,
        "lastActivityUtc": now
    });
    let path = state_path(config_dir);
    let temp = config_dir.join(format!(
        "{}-{}.tmp",
        STATE_FILE_NAME,
        uuid::Uuid::new_v4().simple()
    ));
    if std::fs::write(&temp, payload.to_string()).is_ok() && std::fs::rename(&temp, &path).is_err()
    {
        let _ = std::fs::remove_file(&temp);
    }
}

pub fn clear_if_owned(config_dir: &Path) {
    let path = state_path(config_dir);
    let Ok(text) = std::fs::read_to_string(&path) else {
        return;
    };
    let Ok(value) = serde_json::from_str::<Value>(&text) else {
        return;
    };
    let pid = value.get("pid").and_then(Value::as_u64).unwrap_or(0);
    if pid == std::process::id() as u64 {
        let _ = std::fs::remove_file(&path);
    }
}

pub fn resolve_config_directory(args: &[String], platform: &PlatformBundle) -> PathBuf {
    let lower: Vec<String> = args.iter().map(|a| a.to_ascii_lowercase()).collect();
    let mut i = 0;
    while i < args.len() {
        if lower[i] == "--config-dir" && i + 1 < args.len() && !args[i + 1].trim().is_empty() {
            return absolute(Path::new(args[i + 1].trim()));
        }
        if lower[i].starts_with("--config-dir=") {
            let val = args[i]["--config-dir=".len()..].trim().trim_matches('"');
            if !val.is_empty() {
                return absolute(Path::new(val));
            }
        }
        i += 1;
    }
    if let Some(root) = &platform.paths.test_root {
        return root.join("Local").join("MediaTools.WinUI");
    }
    platform.paths.config_dir()
}

fn absolute(p: &Path) -> PathBuf {
    if p.is_absolute() {
        p.to_path_buf()
    } else {
        std::env::current_dir()
            .map(|cwd| cwd.join(p))
            .unwrap_or_else(|_| p.to_path_buf())
    }
}

pub struct McpSession {
    config_dir: PathBuf,
    app_version: String,
    client_name: String,
    backend: Arc<dyn Backend>,
    executor: McpExecutor,
}

impl McpSession {
    pub fn new(
        config_dir: PathBuf,
        backend: Arc<dyn Backend>,
        platform: PlatformBundle,
        app_version: String,
    ) -> Self {
        let config_dir = absolute(&config_dir);
        let mut platform = platform;
        if platform.paths.config_dir() != config_dir {
            platform.paths.app_folder = config_dir.clone();
            platform.paths.settings_file = config_dir.join("settings.json");
        }
        let executor = McpExecutor::new(
            config_dir.clone(),
            backend.clone(),
            platform,
            app_version.clone(),
        );
        Self {
            config_dir,
            app_version,
            client_name: "AI 客户端".to_string(),
            backend,
            executor,
        }
    }

    pub fn run<R: BufRead, W: Write>(&mut self, mut input: R, mut output: W) -> Result<(), String> {
        write_heartbeat(&self.config_dir, &self.client_name);
        let result = (|| -> Result<(), String> {
            loop {
                let mut line = String::new();
                let n = input.read_line(&mut line).map_err(|e| e.to_string())?;
                if n == 0 {
                    break;
                }
                let trimmed = line.trim_end_matches(['\r', '\n']);
                if trimmed.trim().is_empty() {
                    continue;
                }
                if let Some(response) = self.handle_line(trimmed) {
                    let text = response.to_string();
                    output
                        .write_all(text.as_bytes())
                        .map_err(|e| e.to_string())?;
                    output.write_all(b"\n").map_err(|e| e.to_string())?;
                    output.flush().map_err(|e| e.to_string())?;
                }
            }
            Ok(())
        })();
        clear_if_owned(&self.config_dir);
        result
    }

    pub fn handle_line(&mut self, raw_line: &str) -> Option<Value> {
        let mut notification = false;
        let mut id = Value::Null;
        let prepared = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_PROTOCOL_PREPARE,
            json!({
                "line": raw_line,
                "clientName": self.client_name,
                "appVersion": self.app_version,
                "tools": catalog::serialize_definitions()
            }),
        );
        let prepared = match prepared {
            Ok(v) => v,
            Err(err) => return self.complete(id, notification, false, json!({}), Some(err)),
        };
        if let Some(c) = prepared.get("clientName").and_then(Value::as_str) {
            self.client_name = c.to_string();
        }
        if prepared.get("heartbeat").and_then(Value::as_bool) == Some(true) {
            write_heartbeat(&self.config_dir, &self.client_name);
        }
        if let Some(response) = prepared.get("response").filter(|v| !v.is_null()) {
            return Some(response.clone());
        }
        let call = prepared.get("call").filter(|v| v.is_object())?;
        notification = call
            .get("notification")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        id = call.get("id").cloned().unwrap_or(Value::Null);
        let tool_name = call
            .get("toolName")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();

        let settings = self.executor.settings.load_on_startup();
        if let Some(err) = self.executor.settings.read_only_error() {
            let payload = automation::invoke(
                self.backend.as_ref(),
                names::AUTOMATION_PROTOCOL_HOST_ERROR,
                json!({
                    "kind": "settings_unreadable",
                    "toolName": tool_name,
                    "detail": err,
                    "errorCodes": catalog::error_codes()
                }),
            )
            .ok()
            .and_then(|v| v.get("payload").cloned())
            .unwrap_or_else(|| json!({"ok": false, "errorCode": "SETTINGS_UNREADABLE"}));
            return self.complete(id, notification, false, payload, None);
        }
        if !settings.ai_access_enabled() {
            let payload = automation::invoke(
                self.backend.as_ref(),
                names::AUTOMATION_PROTOCOL_HOST_ERROR,
                json!({
                    "kind": "ai_access_disabled",
                    "toolName": tool_name,
                    "detail": "",
                    "errorCodes": catalog::error_codes()
                }),
            )
            .ok()
            .and_then(|v| v.get("payload").cloned())
            .unwrap_or_else(|| json!({"ok": false, "errorCode": "AI_ACCESS_DISABLED"}));
            return self.complete(id, notification, false, payload, None);
        }

        let validation = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_PROTOCOL_VALIDATE_CALL,
            json!({
                "line": raw_line,
                "toolName": tool_name,
                "tools": catalog::serialize_definitions(),
                "errorCodes": catalog::error_codes()
            }),
        );
        let validation = match validation {
            Ok(v) => v,
            Err(err) => return self.complete(id, notification, false, json!({}), Some(err)),
        };
        if validation.get("valid").and_then(Value::as_bool) != Some(true) {
            let payload = validation
                .get("payload")
                .cloned()
                .unwrap_or_else(|| json!({}));
            return self.complete(id, notification, false, payload, None);
        }
        let args = validation
            .get("arguments")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let call_result = match self.executor.execute(&tool_name, &args, &settings) {
            Ok(r) => r,
            Err(err) => {
                return self.complete(id, notification, false, json!({}), Some(err));
            }
        };
        self.complete(id, notification, call_result.ok, call_result.payload, None)
    }

    fn complete(
        &self,
        id: Value,
        notification: bool,
        ok: bool,
        payload: Value,
        error_message: Option<String>,
    ) -> Option<Value> {
        if notification {
            return None;
        }
        let mut request = json!({
            "id": id,
            "notification": notification,
            "ok": ok,
            "payload": payload
        });
        if let Some(err) = error_message {
            request["errorMessage"] = Value::String(err);
        }
        automation::invoke(self.backend.as_ref(), names::AUTOMATION_PROTOCOL_COMPLETE, request)
            .ok()
            .and_then(|v| v.get("response").cloned())
            .filter(|v| !v.is_null())
            .or_else(|| Some(json!({"jsonrpc":"2.0", "id":id, "error":{"code":-32603, "message":"MCP 响应生成失败"}})))
    }
}

pub fn run_stdio(
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
    app_version: &str,
    args: &[String],
) -> Result<(), String> {
    let config_dir = resolve_config_directory(args, &platform);
    let _ = std::fs::create_dir_all(&config_dir);
    let mut session = McpSession::new(config_dir, backend, platform, app_version.to_string());
    let stdin = std::io::stdin();
    let stdout = std::io::stdout();
    session.run(stdin.lock(), stdout.lock())
}

pub fn is_mcp_argument_present(args: &[String]) -> bool {
    args.iter().any(|a| a.eq_ignore_ascii_case("--mcp"))
}
