use crate::{Cancellation, Handler, ProcessingError};
use serde_json::{json, Map, Value};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("automation.validate_arguments", op_validate_arguments),
    ("automation.protocol.prepare", op_protocol_prepare),
    ("automation.protocol.validate_call", op_protocol_validate_call),
    ("automation.protocol.host_error", op_protocol_host_error),
    ("automation.protocol.complete", op_protocol_complete),
    ("automation.executor.unknown", op_executor_unknown),
    ("automation.executor.caught", op_executor_caught),
    ("automation.get_ingest_status.plan", op_ingest_plan),
    ("automation.get_ingest_status.finish", op_ingest_finish),
    ("automation.convert_format.plan_args", op_convert_plan_args),
    ("automation.convert_format.plan_result", op_convert_plan_result),
    ("automation.convert_format.finish", op_convert_finish),
    ("automation.sort_media.plan", op_sort_plan),
    ("automation.sort_media.record", op_sort_record),
    ("automation.sort_media.finish", op_sort_finish),
    ("automation.undo_sort.plan", op_undo_plan),
    ("automation.undo_sort.unavailable", op_undo_unavailable),
    ("automation.undo_sort.result_plan", op_undo_result_plan),
    ("automation.undo_sort.finish", op_undo_finish),
    ("automation.parse_media.plan", op_parse_plan),
    ("automation.parse_media.validate_url", op_parse_validate_url),
    ("automation.parse_media.exception", op_parse_exception),
    ("automation.parse_media.after_parse", op_parse_after_parse),
    ("automation.parse_media.finish", op_parse_finish),
    ("automation.apply_watermark.plan", op_watermark_plan),
    ("automation.apply_watermark.prepare_export", op_watermark_prepare_export),
    ("automation.apply_watermark.finish", op_watermark_finish),
    ("automation.create_photo_layout.plan", op_layout_plan),
    ("automation.create_photo_layout.import_failed", op_layout_import_failed),
    ("automation.create_photo_layout.output_dir", op_layout_output_dir),
    ("automation.create_photo_layout.finish", op_layout_finish),
    ("automation.split_lut.plan", op_lut_plan),
    ("automation.split_lut.resolve", op_lut_resolve),
    ("automation.split_lut.finish", op_lut_finish),
    ("automation.convert_timeline.plan", op_timeline_plan),
    ("automation.convert_timeline.finish_list", op_timeline_finish_list),
    ("automation.convert_timeline.finish_convert", op_timeline_finish_convert),
];

const DEFAULT_PROTOCOL: &str = "2025-06-18";
const SUPPORTED_PROTOCOLS: &[&str] = &["2025-06-18", "2025-03-26", "2024-11-05"];
const INIT_INSTRUCTIONS: &str = "MediaTools MCP 提供素材整理与撤销、格式转换（无损优先）、媒体解析、批量水印、照片拼版、分离 LUT、时间线转换与收卡台状态查询 9 项工具。共用本机配置家；素材整理必须先 dryRun=true 向用户报告规划，用户确认后才能 dryRun=false，AI 调用绝不删除原件。外部工具未下载时返回 missingTools 而不崩溃。";

fn payload_failure(message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("A|{}", message.into()))
}

fn as_obj<'a>(value: &'a Value, what: &str) -> Result<&'a Map<String, Value>, ProcessingError> {
    value.as_object().ok_or_else(|| payload_failure(format!("{what} 必须是 JSON 对象。")))
}

fn get_str(v: &Value, key: &str) -> String {
    v.get(key).and_then(Value::as_str).unwrap_or("").to_string()
}

fn opt_bool(v: &Value, key: &str) -> Option<bool> {
    v.get(key).and_then(Value::as_bool)
}

fn get_bool(v: &Value, key: &str, default: bool) -> bool {
    opt_bool(v, key).unwrap_or(default)
}

fn opt_i64(v: &Value, key: &str) -> Option<i64> {
    let n = v.get(key)?;
    if n.is_null() {
        return None;
    }
    try_read_int_value(n).map(i64::from)
}

fn opt_f64(v: &Value, key: &str) -> Option<f64> {
    let n = v.get(key)?;
    if n.is_null() {
        return None;
    }
    try_read_double_value(n)
}

fn get_i64(v: &Value, key: &str, default: i64) -> i64 {
    opt_i64(v, key).unwrap_or(default)
}

fn get_str_list(v: &Value, key: &str) -> Vec<String> {
    let mut list = Vec::new();
    match v.get(key) {
        Some(Value::Array(arr)) => {
            for item in arr {
                if let Some(s) = item.as_str() {
                    let trimmed = s.trim();
                    if !trimmed.is_empty() {
                        list.push(trimmed.to_string());
                    }
                }
            }
        }
        Some(Value::String(s)) => {
            let trimmed = s.trim();
            if !trimmed.is_empty() {
                list.push(trimmed.to_string());
            }
        }
        _ => {}
    }
    list
}

fn try_read_int_value(node: &Value) -> Option<i32> {
    match node {
        Value::Number(n) => {
            if let Some(i) = n.as_i64() {
                if i >= i32::MIN as i64 && i <= i32::MAX as i64 {
                    return Some(i as i32);
                }
                return None;
            }
            if let Some(u) = n.as_u64() {
                if u <= i32::MAX as u64 {
                    return Some(u as i32);
                }
                return None;
            }
            if let Some(f) = n.as_f64() {
                if f.is_finite() && f == f.trunc() && f >= i32::MIN as f64 && f <= i32::MAX as f64 {
                    return Some(f as i32);
                }
            }
            None
        }
        _ => None,
    }
}

fn try_read_double_value(node: &Value) -> Option<f64> {
    match node {
        Value::Number(n) => n.as_f64().filter(|f| f.is_finite()),
        _ => None,
    }
}

fn fmt_num(value: f64) -> String {
    let mut s = format!("{:.8}", value);
    if s.contains('.') {
        while s.ends_with('0') {
            s.pop();
        }
        if s.ends_with('.') {
            s.pop();
        }
    }
    if s == "-0" {
        s = "0".to_string();
    }
    s
}

fn cd(p: &Value, key: &str) -> String {
    p.get(key)
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string()
}

fn error_payload(code: &str, message: impl Into<String>) -> Value {
    json!({ "ok": false, "errorCode": code, "message": message.into() })
}

fn argument_payload(code: &str, parameter: &str, message: impl Into<String>) -> Value {
    json!({ "ok": false, "errorCode": code, "parameter": parameter, "message": message.into() })
}

fn blocked(payload: Value) -> Value {
    json!({ "blocked": true, "payload": payload })
}

fn full_path(raw: &str) -> String {
    let p = Path::new(raw);
    if p.is_absolute() {
        raw.to_string()
    } else {
        match std::env::current_dir() {
            Ok(cwd) => cwd.join(p).to_string_lossy().to_string(),
            Err(_) => raw.to_string(),
        }
    }
}

fn paths_equal(left: &str, right: &str) -> bool {
    if left.trim().is_empty() || right.trim().is_empty() {
        return false;
    }
    let l = full_path(left).to_lowercase();
    let r = full_path(right).to_lowercase();
    l == r
}

fn file_exists(path: &str) -> bool {
    Path::new(path).is_file()
}

// ─────────────────────────── Schema validation ───────────────────────────

fn type_label(kind: &str) -> String {
    match kind {
        "string" => "字符串（string）".to_string(),
        "boolean" => "布尔值（boolean）".to_string(),
        "integer" => "整数（integer）".to_string(),
        "number" => "数值（number）".to_string(),
        "array" => "数组（array）".to_string(),
        other => other.to_string(),
    }
}

fn type_error(parameter: &str, kind: &str) -> String {
    format!("参数 {parameter} 类型错误：需要{}。", type_label(kind))
}

fn validate_value(parameter: &str, node: Option<&Value>, schema: &Map<String, Value>) -> Option<String> {
    let kind = schema.get("type").and_then(Value::as_str).unwrap_or("");
    let node = match node {
        Some(Value::Null) | None => return Some(format!("参数 {parameter} 不能为 null。")),
        Some(v) => v,
    };
    let mut numeric = 0.0_f64;
    let mut actual = String::new();
    match kind {
        "string" => match node.as_str() {
            Some(s) => actual = s.to_string(),
            None => return Some(type_error(parameter, kind)),
        },
        "boolean" => {
            if !node.is_boolean() {
                return Some(type_error(parameter, kind));
            }
        }
        "integer" => match try_read_int_value(node) {
            Some(i) => {
                numeric = i as f64;
                actual = i.to_string();
            }
            None => return Some(type_error(parameter, kind)),
        },
        "number" => match try_read_double_value(node) {
            Some(n) => {
                numeric = n;
                actual = fmt_num(n);
            }
            None => return Some(type_error(parameter, kind)),
        },
        "array" => match node.as_array() {
            Some(array) => {
                if let Some(min_items) = schema.get("minItems").and_then(try_read_int_value) {
                    if (array.len() as i32) < min_items {
                        return Some(format!(
                            "参数 {parameter} 至少需要 {min_items} 项，实际 {} 项。",
                            array.len()
                        ));
                    }
                }
                if let Some(max_items) = schema.get("maxItems").and_then(try_read_int_value) {
                    if (array.len() as i32) > max_items {
                        return Some(format!(
                            "参数 {parameter} 最多允许 {max_items} 项，实际 {} 项。",
                            array.len()
                        ));
                    }
                }
                if let Some(items_schema) = schema.get("items").and_then(Value::as_object) {
                    for (index, item) in array.iter().enumerate() {
                        let name = format!("{parameter}[{index}]");
                        if let Some(err) = validate_value(&name, Some(item), items_schema) {
                            return Some(err);
                        }
                    }
                }
                return None;
            }
            None => return Some(type_error(parameter, kind)),
        },
        _ => return None,
    }

    if let Some(allowed) = schema.get("enum").and_then(Value::as_array) {
        let mut matched = false;
        let mut labels: Vec<String> = Vec::new();
        for option in allowed {
            let label;
            if kind == "integer" {
                match try_read_int_value(option) {
                    Some(i) => {
                        label = i.to_string();
                        if numeric == i as f64 {
                            matched = true;
                        }
                    }
                    None => continue,
                }
            } else if kind == "number" {
                match try_read_double_value(option) {
                    Some(n) => {
                        label = fmt_num(n);
                        if numeric == n {
                            matched = true;
                        }
                    }
                    None => continue,
                }
            } else {
                match option.as_str() {
                    Some(s) => {
                        label = s.to_string();
                        if label == actual {
                            matched = true;
                        }
                    }
                    None => continue,
                }
            }
            labels.push(label);
        }
        if !matched {
            return Some(format!(
                "参数 {parameter} 值无效：{actual}（可用：{}）。",
                labels.join(" / ")
            ));
        }
    }

    let minimum = schema.get("minimum").and_then(try_read_double_value);
    let maximum = schema.get("maximum").and_then(try_read_double_value);
    if minimum.map_or(false, |m| numeric < m) || maximum.map_or(false, |m| numeric > m) {
        let range = match (minimum, maximum) {
            (Some(min), Some(max)) => format!("{} 到 {}", fmt_num(min), fmt_num(max)),
            (Some(min), None) => format!("不小于 {}", fmt_num(min)),
            (None, Some(max)) => format!("不大于 {}", fmt_num(max)),
            (None, None) => String::new(),
        };
        return Some(format!("参数 {parameter} 超出范围：{actual}（允许 {range}）。"));
    }
    None
}

fn validate_arguments(tool_name: &str, args: &Map<String, Value>, tools: &[Value], error_codes: &Value) -> Option<Value> {
    let definition = tools
        .iter()
        .find(|t| t.get("name").and_then(Value::as_str) == Some(tool_name))?;
    let input_schema = definition.get("inputSchema")?.as_object()?;
    let properties = input_schema.get("properties")?.as_object()?;
    let invalid = |parameter: &str, message: String| -> Value {
        argument_payload(&cd(error_codes, "invalidArgument"), parameter, message)
    };
    for key in args.keys() {
        if !properties.contains_key(key) {
            return Some(invalid(key, format!("未知参数：{key}（工具 {tool_name} 不接受该参数）。")));
        }
    }
    if let Some(required) = input_schema.get("required").and_then(Value::as_array) {
        for item in required {
            if let Some(name) = item.as_str() {
                if !args.contains_key(name) {
                    return Some(invalid(name, format!("缺少必填参数：{name}。")));
                }
            }
        }
    }
    for (property, schema_value) in properties {
        let Some(value) = args.get(property) else { continue };
        let Some(schema) = schema_value.as_object() else { continue };
        if let Some(error) = validate_value(property, Some(value), schema) {
            return Some(invalid(property, error));
        }
    }
    None
}

fn op_validate_arguments(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let tool_name = get_str(&payload, "toolName");
    let args_value = p.get("arguments").cloned().unwrap_or_else(|| json!({}));
    let args = args_value.as_object().cloned().unwrap_or_default();
    let tools: Vec<Value> = p.get("tools").and_then(Value::as_array).cloned().unwrap_or_default();
    let invalid = validate_arguments(&tool_name, &args, &tools, &error_codes);
    Ok(json!({ "invalid": invalid }))
}

// ─────────────────────────── MCP protocol ───────────────────────────

fn build_result(id: &Value, result: Value) -> Value {
    json!({ "jsonrpc": "2.0", "id": id, "result": result })
}

fn build_error(id: &Value, code: i64, message: impl Into<String>) -> Value {
    json!({ "jsonrpc": "2.0", "id": id, "error": { "code": code, "message": message.into() } })
}

fn notification_of(req: &Map<String, Value>) -> bool {
    match req.get("id") {
        None | Some(Value::Null) => true,
        _ => false,
    }
}

fn response_or_null(notification: bool, response: Value) -> Value {
    if notification {
        Value::Null
    } else {
        response
    }
}

fn op_protocol_prepare(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let line = get_str(&payload, "line");
    let old_client = p.get("clientName").and_then(Value::as_str).unwrap_or("AI 客户端").to_string();
    let app_version = get_str(&payload, "appVersion");
    let tools: Vec<Value> = p.get("tools").and_then(Value::as_array).cloned().unwrap_or_default();

    let mut out_client = old_client.clone();
    let mut heartbeat = false;

    let finish = |response: Value, client: String, heartbeat: bool, call: Value| -> Result<Value, ProcessingError> {
        Ok(json!({
            "response": response,
            "heartbeat": heartbeat,
            "clientName": client,
            "call": call
        }))
    };

    let request: Value = match serde_json::from_str(&line) {
        Ok(v) => v,
        Err(err) => {
            return finish(
                build_error(&Value::Null, -32700, format!("JSON 解析失败：{err}")),
                out_client,
                false,
                Value::Null,
            );
        }
    };
    let req = match request.as_object() {
        Some(obj) => obj,
        None => {
            return finish(
                build_error(&Value::Null, -32600, "无效的 JSON-RPC 请求对象。"),
                out_client,
                false,
                Value::Null,
            );
        }
    };
    let id = match req.get("id") {
        Some(Value::Null) | None => Value::Null,
        Some(v) => v.clone(),
    };
    let notification = notification_of(req);
    let method_value = req.get("method").cloned().unwrap_or(Value::Null);
    let method = match &method_value {
        Value::String(s) => Some(s.clone()),
        Value::Null => None,
        _ => {
            return finish(
                response_or_null(notification, build_error(&id, -32603, "服务器内部错误：method 必须是字符串。")),
                out_client,
                heartbeat,
                Value::Null,
            );
        }
    };
    let method = match method {
        Some(m) if !m.trim().is_empty() => m,
        _ => {
            return finish(
                response_or_null(notification, build_error(&id, -32600, "缺少 method 字段。")),
                out_client,
                heartbeat,
                Value::Null,
            );
        }
    };
    let params = req.get("params").and_then(Value::as_object);

    match method.as_str() {
        "initialize" => {
            let requested_proto = match params.and_then(|m| m.get("protocolVersion")) {
                Some(Value::String(s)) => s.clone(),
                Some(Value::Null) | None => DEFAULT_PROTOCOL.to_string(),
                _ => {
                    return finish(
                        response_or_null(notification, build_error(&id, -32603, "服务器内部错误：protocolVersion 必须是字符串。")),
                        out_client,
                        heartbeat,
                        Value::Null,
                    );
                }
            };
            let negotiated = if SUPPORTED_PROTOCOLS.contains(&requested_proto.as_str()) {
                requested_proto
            } else {
                DEFAULT_PROTOCOL.to_string()
            };
            if let Some(client) = params
                .and_then(|m| m.get("clientInfo"))
                .and_then(Value::as_object)
                .and_then(|ci| ci.get("name"))
            {
                match client {
                    Value::String(name) => {
                        if !name.trim().is_empty() {
                            out_client = name.clone();
                            heartbeat = true;
                        }
                    }
                    Value::Null => {}
                    _ => {
                        return finish(
                            response_or_null(notification, build_error(&id, -32603, "服务器内部错误：clientInfo.name 必须是字符串。")),
                            out_client,
                            heartbeat,
                            Value::Null,
                        );
                    }
                }
            }
            let result = json!({
                "protocolVersion": negotiated,
                "capabilities": { "tools": { "listChanged": false } },
                "serverInfo": { "name": "mediatools", "title": "MediaTools", "version": app_version },
                "instructions": INIT_INSTRUCTIONS
            });
            finish(
                response_or_null(notification, build_result(&id, result)),
                out_client,
                heartbeat,
                Value::Null,
            )
        }
        "notifications/initialized" | "notifications/cancelled" => {
            finish(Value::Null, out_client, false, Value::Null)
        }
        "ping" => finish(
            response_or_null(notification, build_result(&id, json!({}))),
            out_client,
            true,
            Value::Null,
        ),
        "tools/list" => {
            let tools_arr: Vec<Value> = tools
                .iter()
                .map(|def| {
                    let title = def.get("title").cloned().unwrap_or(Value::Null);
                    json!({
                        "name": def.get("name").cloned().unwrap_or(Value::Null),
                        "title": title,
                        "description": def.get("description").cloned().unwrap_or(Value::Null),
                        "inputSchema": def.get("inputSchema").cloned().unwrap_or_else(|| json!({})),
                        "outputSchema": def.get("outputSchema").cloned().unwrap_or_else(|| json!({})),
                        "annotations": {
                            "title": title,
                            "readOnlyHint": def.get("readOnlyHint").cloned().unwrap_or(Value::Bool(false)),
                            "destructiveHint": def.get("destructiveHint").cloned().unwrap_or(Value::Bool(false)),
                            "idempotentHint": def.get("idempotentHint").cloned().unwrap_or(Value::Bool(false)),
                            "openWorldHint": def.get("openWorldHint").cloned().unwrap_or(Value::Bool(false))
                        }
                    })
                })
                .collect();
            finish(
                response_or_null(notification, build_result(&id, json!({ "tools": tools_arr }))),
                out_client,
                true,
                Value::Null,
            )
        }
        "tools/call" => {
            heartbeat = true;
            let tool_name = match params.and_then(|m| m.get("name")) {
                Some(Value::String(s)) => s.clone(),
                Some(Value::Null) | None => String::new(),
                _ => {
                    return finish(
                        response_or_null(notification, build_error(&id, -32603, "服务器内部错误：name 必须是字符串。")),
                        out_client,
                        heartbeat,
                        Value::Null,
                    );
                }
            };
            if tool_name.trim().is_empty() {
                return finish(
                    response_or_null(notification, build_error(&id, -32602, "tools/call 缺少工具名称 name。")),
                    out_client,
                    heartbeat,
                    Value::Null,
                );
            }
            let exists = tools
                .iter()
                .any(|t| t.get("name").and_then(Value::as_str) == Some(tool_name.as_str()));
            if !exists {
                return finish(
                    response_or_null(notification, build_error(&id, -32602, format!("未知工具：{tool_name}"))),
                    out_client,
                    heartbeat,
                    Value::Null,
                );
            }
            finish(
                Value::Null,
                out_client,
                heartbeat,
                json!({ "toolName": tool_name, "id": id, "notification": notification }),
            )
        }
        other => finish(
            response_or_null(notification, build_error(&id, -32601, format!("不支持的 MCP 方法：{other}"))),
            out_client,
            heartbeat,
            Value::Null,
        ),
    }
}

fn op_protocol_validate_call(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let line = get_str(&payload, "line");
    let tool_name = get_str(&payload, "toolName");
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let tools: Vec<Value> = p.get("tools").and_then(Value::as_array).cloned().unwrap_or_default();
    let request: Value = serde_json::from_str(&line).map_err(|e| payload_failure(format!("请求解析失败：{e}")))?;
    let raw_args = request
        .get("params")
        .and_then(Value::as_object)
        .and_then(|m| m.get("arguments"))
        .cloned();
    if let Some(args_value) = &raw_args {
        if !args_value.is_null() && !args_value.is_object() {
            let payload = argument_payload(
                &cd(&error_codes, "invalidArgument"),
                "arguments",
                "参数 arguments 类型错误：需要 JSON 对象。",
            );
            return Ok(json!({ "valid": false, "payload": payload }));
        }
    }
    let args_map = raw_args
        .as_ref()
        .and_then(Value::as_object)
        .cloned()
        .unwrap_or_default();
    let args_value = Value::Object(args_map.clone());
    if let Some(invalid) = validate_arguments(&tool_name, &args_map, &tools, &error_codes) {
        return Ok(json!({ "valid": false, "payload": invalid }));
    }
    Ok(json!({ "valid": true, "arguments": args_value }))
}

fn op_protocol_host_error(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let kind = get_str(&payload, "kind");
    match kind.as_str() {
        "settings_unreadable" => {
            let detail = get_str(&payload, "detail");
            let payload = error_payload(
                &cd(&error_codes, "settingsUnreadable"),
                format!("读取 MediaTools 设置失败，已拒绝执行：{detail}"),
            );
            Ok(json!({ "payload": payload }))
        }
        "ai_access_disabled" => {
            let tool_name = get_str(&payload, "toolName");
            let payload = json!({
                "ok": false,
                "errorCode": cd(&error_codes, "aiAccessDisabled"),
                "tool": tool_name,
                "message": "AI 客户端访问当前已关闭。请在 MediaTools「设置 → AI 访问」中开启“允许 AI 客户端访问”后重试。"
            });
            Ok(json!({ "payload": payload }))
        }
        other => Err(payload_failure(format!("未知宿主错误类型：{other}"))),
    }
}

fn op_protocol_complete(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let notification = get_bool(&payload, "notification", false);
    let id = p.get("id").cloned().unwrap_or(Value::Null);
    if let Some(err) = p.get("errorMessage").and_then(Value::as_str) {
        let response = if notification {
            Value::Null
        } else {
            build_error(&id, -32603, format!("服务器内部错误：{err}"))
        };
        return Ok(json!({ "response": response }));
    }
    let ok = get_bool(&payload, "ok", false);
    let result_payload = p.get("payload").cloned().unwrap_or_else(|| json!({}));
    let text = serde_json::to_string_pretty(&result_payload)
        .map_err(|e| payload_failure(format!("payload 序列化失败：{e}")))?;
    let wrapped = json!({
        "content": [ { "type": "text", "text": text } ],
        "structuredContent": result_payload,
        "isError": !ok
    });
    let response = if notification {
        Value::Null
    } else {
        build_result(&id, wrapped)
    };
    Ok(json!({ "response": response }))
}

fn op_executor_unknown(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let tool_name = get_str(&payload, "toolName");
    Ok(json!({
        "payload": error_payload(&cd(&error_codes, "unknownTool"), format!("未知工具：{tool_name}"))
    }))
}

fn op_executor_caught(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let tool_name = get_str(&payload, "toolName");
    let kind = get_str(&payload, "kind");
    let payload = if kind == "cancelled" {
        error_payload(&cd(&error_codes, "cancelled"), format!("工具 {tool_name} 已取消执行。"))
    } else {
        let message = get_str(&payload, "message");
        error_payload(
            &cd(&error_codes, "toolException"),
            format!("{tool_name} 执行失败：{message}"),
        )
    };
    Ok(json!({ "payload": payload }))
}

// ─────────────────────────── 1. get_ingest_status ───────────────────────────

fn op_ingest_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let include_tools = get_bool(&args, "includeToolsStatus", true);
    let settings_root = get_str(&payload, "ingestDestinationRoot");
    let default_root = get_str(&payload, "defaultDestinationRoot");
    let destination_root = if !settings_root.trim().is_empty() {
        settings_root
    } else {
        default_root
    };
    Ok(json!({ "includeTools": include_tools, "destinationRoot": destination_root }))
}

fn op_ingest_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let include_tools = get_bool(&plan, "includeTools", true);
    let destination_root = get_str(&plan, "destinationRoot");
    let settings = payload.get("settings").cloned().unwrap_or_else(|| json!({}));
    let cards: Vec<Value> = payload
        .get("cards")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .map(|card| {
                    let cap = card.get("capacityBytes").and_then(Value::as_i64).unwrap_or(0);
                    let avail = card.get("availableBytes").and_then(Value::as_i64).unwrap_or(0);
                    let root = card.get("root").cloned().unwrap_or(Value::Null);
                    let label = card.get("label").cloned().unwrap_or(Value::Null);
                    let title = card.get("title").cloned().unwrap_or(Value::Null);
                    let space = card.get("spaceText").cloned().unwrap_or(Value::Null);
                    json!({
                        "root": root,
                        "label": label,
                        "title": title,
                        "capacityBytes": cap,
                        "availableBytes": avail,
                        "usedBytes": (cap - avail).max(0),
                        "spaceText": space
                    })
                })
                .collect()
        })
        .unwrap_or_default();
    let card_count = cards.len();
    let destination = payload.get("destination").cloned().unwrap_or_else(|| json!({}));
    let mut map = Map::new();
    map.insert("ok".into(), Value::Bool(true));
    map.insert("tool".into(), Value::String("get_ingest_status".into()));
    map.insert("appVersion".into(), Value::String(get_str(&payload, "appVersion")));
    map.insert("configDirectory".into(), Value::String(get_str(&payload, "configDirectory")));
    map.insert("cardCount".into(), json!(card_count));
    map.insert("cards".into(), Value::Array(cards));
    map.insert("destinationRoot".into(), Value::String(destination_root));
    map.insert("destination".into(), destination);
    map.insert(
        "ingestPreferences".into(),
        json!({
            "copyXml": settings.get("ingestCopyXml").cloned().unwrap_or(Value::Bool(false)),
            "copyAndSort": settings.get("ingestCopyAndSort").cloned().unwrap_or(Value::Bool(false)),
            "openOutputFolder": settings.get("ingestOpenOutputFolder").cloned().unwrap_or(Value::Bool(false))
        }),
    );
    if include_tools {
        let missing: Vec<Value> = payload
            .get("missingTools")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        map.insert("toolsReady".into(), Value::Bool(missing.is_empty()));
        map.insert("missingTools".into(), Value::Array(missing));
    }
    Ok(Value::Object(map))
}

// ─────────────────────────── 2. convert_format ───────────────────────────

fn op_convert_plan_args(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let error_codes = payload.get("errorCodes").cloned().unwrap_or(Value::Null);
    let raw_inputs = get_str_list(&args, "inputs");
    if raw_inputs.is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "inputs",
            "请提供至少一个待转换的文件或文件夹路径。",
        )));
    }
    let requested_target = get_str(&args, "target");
    let explicit_output_dir = get_str(&args, "outputDirectory");
    let fmt_settings = payload.get("formatConvert").cloned().unwrap_or_else(|| json!({}));
    Ok(json!({
        "blocked": false,
        "plan": {
            "rawInputs": raw_inputs,
            "requestedTarget": requested_target,
            "explicitOutputDir": explicit_output_dir,
            "formatConvert": fmt_settings
        }
    }))
}

fn op_convert_plan_result(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let entries: Vec<Value> = p.get("entries").and_then(Value::as_array).cloned().unwrap_or_default();
    let missing_inputs: Vec<Value> = p.get("missingInputs").and_then(Value::as_array).cloned().unwrap_or_default();
    if entries.is_empty() {
        let message = if !missing_inputs.is_empty() {
            format!("未找到可转换的支持文件（有 {} 个输入路径不存在）。", missing_inputs.len())
        } else {
            "输入中未发现受支持的音频/视频/图片/加密音乐文件。".to_string()
        };
        let mut payload = error_payload(&cd(&error_codes, "noSupportedFiles"), message);
        payload["missingInputs"] = Value::Array(missing_inputs);
        return Ok(blocked(payload));
    }
    let any_requires = entries.iter().any(|e| e.get("requiresFfmpeg").and_then(Value::as_bool).unwrap_or(false));
    let ffmpeg_available = get_bool(&payload, "ffmpegAvailable", false);
    if any_requires && !ffmpeg_available {
        let missing = p.get("missingFfmpeg").cloned().unwrap_or(Value::Null);
        let mut payload = error_payload(
            &cd(&error_codes, "missingTools"),
            "当前转换任务需要 FFmpeg，但本机尚未下载或配置有效路径。请在 MediaTools「设置 → 外部工具」下载 FFmpeg 后重试。",
        );
        payload["missingTools"] = json!([missing]);
        return Ok(blocked(payload));
    }
    Ok(json!({ "blocked": false }))
}

fn op_convert_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let results: Vec<Value> = p.get("results").and_then(Value::as_array).cloned().unwrap_or_default();
    let missing_inputs: Vec<Value> = p.get("missingInputs").and_then(Value::as_array).cloned().unwrap_or_default();
    let mut succeeded = 0i64;
    let mut failed = 0i64;
    let mut out_array: Vec<Value> = Vec::new();
    for item in &results {
        let kind = item.get("kind").and_then(Value::as_str).unwrap_or("");
        if kind == "plan_error" {
            failed += 1;
            let error = match item.get("error").and_then(Value::as_str) {
                Some(s) if !s.is_empty() => s.to_string(),
                _ => "目标格式无效".to_string(),
            };
            out_array.push(json!({
                "sourcePath": item.get("sourcePath").cloned().unwrap_or(Value::Null),
                "category": item.get("category").cloned().unwrap_or(Value::Null),
                "sourceFormat": item.get("sourceFormat").cloned().unwrap_or(Value::Null),
                "ok": false,
                "error": error
            }));
        } else {
            let ok = item.get("ok").and_then(Value::as_bool).unwrap_or(false);
            if ok { succeeded += 1; } else { failed += 1; }
            out_array.push(json!({
                "sourcePath": item.get("sourcePath").cloned().unwrap_or(Value::Null),
                "category": item.get("category").cloned().unwrap_or(Value::Null),
                "sourceFormat": item.get("sourceFormat").cloned().unwrap_or(Value::Null),
                "targetId": item.get("targetId").cloned().unwrap_or(Value::Null),
                "targetLabel": item.get("targetLabel").cloned().unwrap_or(Value::Null),
                "ok": ok,
                "outputPath": item.get("outputPath").cloned().unwrap_or(Value::Null),
                "outputExtension": item.get("outputExtension").cloned().unwrap_or(Value::Null),
                "isLossless": item.get("isLossless").cloned().unwrap_or(Value::Bool(false)),
                "usedTranscode": item.get("usedTranscode").cloned().unwrap_or(Value::Bool(false)),
                "summary": item.get("summary").cloned().unwrap_or(Value::Null),
                "error": item.get("error").cloned().unwrap_or(Value::Null)
            }));
        }
    }
    let dirs_raw: Vec<String> = p
        .get("outputDirectories")
        .and_then(Value::as_array)
        .map(|arr| arr.iter().filter_map(|x| x.as_str().map(ToOwned::to_owned)).collect())
        .unwrap_or_default();
    let mut dedup: BTreeMap<String, String> = BTreeMap::new();
    for d in dirs_raw {
        if !d.trim().is_empty() {
            dedup.entry(d.to_lowercase()).or_insert(d);
        }
    }
    let output_directories: Vec<String> = dedup.into_values().collect();
    let all_ok = succeeded > 0 && failed == 0 && missing_inputs.is_empty();
    let message = if all_ok {
        format!("已完成 {succeeded} 个文件转换。")
    } else {
        format!(
            "转换结束：成功 {succeeded} 个，失败 {failed} 个{}。",
            if missing_inputs.is_empty() { String::new() } else { format!("，缺失输入 {} 个", missing_inputs.len()) }
        )
    };
    let _ = error_codes;
    Ok(json!({
        "ok": all_ok,
        "tool": "convert_format",
        "totalCount": results.len(),
        "succeededCount": succeeded,
        "failedCount": failed,
        "outputDirectories": output_directories,
        "missingInputs": missing_inputs,
        "results": out_array,
        "message": message
    }))
}

// ─────────────────────────── 3. sort_media ───────────────────────────

fn op_sort_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let sorter_settings = payload.get("sorter").cloned().unwrap_or_else(|| json!({}));
    let mut directory = get_str(&args, "directory");
    if directory.trim().is_empty() {
        directory = get_str(&sorter_settings, "lastRoot");
    }
    if directory.trim().is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "directory",
            "未提供 directory，且界面尚未记忆上次素材整理目录。",
        )));
    }
    directory = full_path(&directory);
    if !Path::new(&directory).is_dir() {
        return Ok(blocked(error_payload(
            &cd(&error_codes, "directoryNotFound"),
            format!("目标素材目录不存在：{directory}"),
        )));
    }
    let dry_run = opt_bool(&args, "dryRun").unwrap_or(true);
    let mode_arg = get_str(&args, "mode").to_lowercase();
    let group_mode_arg = opt_i64(&args, "groupMode").map(|v| v as i32);
    let fix_rotation_arg = opt_bool(&args, "fixWrongRotation");

    let mut sort_by_orientation = get_bool(&sorter_settings, "sortByOrientation", false);
    let mut orientation_mode = get_i64(&sorter_settings, "orientationMode", 0) as i32;
    if !mode_arg.is_empty() {
        match mode_arg.as_str() {
            "extension" => sort_by_orientation = false,
            "orientation_fast" => {
                sort_by_orientation = true;
                orientation_mode = 0;
            }
            "orientation_accurate" => {
                sort_by_orientation = true;
                orientation_mode = 1;
            }
            other => {
                return Ok(blocked(argument_payload(
                    &cd(&error_codes, "invalidArgument"),
                    "mode",
                    format!("无效的 mode：{other}（可用：extension / orientation_fast / orientation_accurate）。"),
                )));
            }
        }
    }
    let mut group_mode = get_i64(&sorter_settings, "groupMode", 0) as i32;
    if let Some(v) = group_mode_arg {
        group_mode = v;
    }
    let mut fix_wrong_rotation = get_bool(&sorter_settings, "fixWrongRotation", false);
    if let Some(v) = fix_rotation_arg {
        fix_wrong_rotation = v;
    }
    let effective_mode = if !sort_by_orientation {
        "extension"
    } else if orientation_mode == 1 {
        "orientation_accurate"
    } else {
        "orientation_fast"
    };
    let missing_all: Vec<Value> = payload
        .get("missingTools")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let mut missing_relevant: Vec<Value> = Vec::new();
    if sort_by_orientation && orientation_mode == 1 {
        for item in &missing_all {
            let id = item.get("id").and_then(Value::as_str).unwrap_or("");
            if matches!(id, "orientation-model" | "onnx-runtime" | "ffmpeg" | "ffprobe") {
                missing_relevant.push(item.clone());
            }
        }
    }
    if !missing_relevant.is_empty() {
        let payload = json!({
            "ok": false,
            "errorCode": cd(&error_codes, "missingTools"),
            "tool": "sort_media",
            "directory": directory,
            "mode": effective_mode,
            "dryRun": dry_run,
            "deleteOriginalsAfterVerify": false,
            "message": "准确模式需要 FFmpeg、FFprobe、方向识别模型与 ONNX 推理库；当前有缺失项，已提前停止，未扫描、未预览、未移动任何文件。",
            "missingTools": missing_relevant
        });
        return Ok(blocked(payload));
    }
    let resolved = payload.get("resolved").cloned().unwrap_or_else(|| json!({}));
    let ffmpeg = resolved.get("ffmpeg").cloned().filter(|v| !v.is_null())
        .unwrap_or_else(|| sorter_settings.get("ffmpegPath").cloned().unwrap_or(Value::Null));
    let ffprobe = resolved.get("ffprobe").cloned().filter(|v| !v.is_null())
        .unwrap_or_else(|| sorter_settings.get("ffprobePath").cloned().unwrap_or(Value::Null));
    let model = resolved.get("orientationModel").cloned().filter(|v| !v.is_null())
        .unwrap_or_else(|| payload.get("onnxModelPath").cloned().unwrap_or(Value::Null));
    let options = json!({
        "lastRoot": sorter_settings.get("lastRoot").cloned().unwrap_or(Value::Null),
        "lastManifestPath": sorter_settings.get("lastManifestPath").cloned().unwrap_or(Value::Null),
        "dryRun": dry_run,
        "sortByOrientation": sort_by_orientation,
        "orientationMode": orientation_mode,
        "groupMode": group_mode,
        "workers": sorter_settings.get("workers").cloned().unwrap_or(Value::Null),
        "deleteOriginalsAfterVerify": false,
        "fixWrongRotation": fix_wrong_rotation,
        "enableDirectMl": get_bool(&payload, "gpuAccelerationEnabled", false),
        "ffmpegPath": ffmpeg,
        "ffprobePath": ffprobe,
        "onnxModelPath": model
    });
    Ok(json!({
        "blocked": false,
        "plan": {
            "directory": directory,
            "mode": effective_mode,
            "dryRun": dry_run,
            "options": options,
            "missingRelevant": missing_relevant
        }
    }))
}

fn op_sort_record(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let result_manifest = get_str(&payload, "resultManifestPath");
    let last_manifest = get_str(&payload, "lastManifestPath");
    let last_undo = get_str(&payload, "lastUndoRecordPath");
    let undo = if !result_manifest.trim().is_empty() {
        result_manifest
    } else if !last_manifest.trim().is_empty() {
        last_manifest
    } else {
        last_undo
    };
    Ok(json!({ "undoRecordPath": undo }))
}

fn op_sort_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let plan = p.get("plan").cloned().unwrap_or_else(|| json!({}));
    let result = p.get("result").cloned().unwrap_or_else(|| json!({}));
    let directory = get_str(&plan, "directory");
    let mode = get_str(&plan, "mode");
    let dry_run = get_bool(&plan, "dryRun", true);
    let undo_record_path = get_str(&payload, "undoRecordPath");
    let record_error = p.get("recordIndexError").and_then(Value::as_str);
    let record_warning = record_error
        .map(|err| format!("整理已完成，但“最近一批撤销记录”未能写入设置：{err}。请保留本次返回的 manifestPath，并显式传给 undo_sort。"))
        .unwrap_or_default();
    let files: Vec<Value> = result.get("files").and_then(Value::as_array).cloned().unwrap_or_default();
    let max_items = 100usize;
    let mut items: Vec<Value> = Vec::new();
    for file in files.iter().take(max_items) {
        items.push(json!({
            "sourcePath": file.get("path").cloned().unwrap_or(Value::Null),
            "targetPath": file.get("targetPath").cloned().unwrap_or(Value::Null),
            "isVideo": file.get("isVideo").cloned().unwrap_or(Value::Bool(false)),
            "category": file.get("category").cloned().unwrap_or(Value::Null),
            "group": file.get("group").cloned().unwrap_or(Value::Null),
            "review": file.get("review").cloned().unwrap_or(Value::Bool(false)),
            "error": file.get("error").cloned().unwrap_or(Value::Null)
        }));
    }
    let success = result.get("success").and_then(Value::as_bool).unwrap_or(false);
    let cancelled = result.get("cancelled").and_then(Value::as_bool).unwrap_or(false);
    let ok = success && !cancelled;
    let missing = plan.get("missingRelevant").cloned().unwrap_or_else(|| json!([]));
    let mut map = Map::new();
    map.insert("ok".into(), Value::Bool(ok));
    map.insert("tool".into(), Value::String("sort_media".into()));
    map.insert("directory".into(), Value::String(directory));
    map.insert("mode".into(), Value::String(mode));
    map.insert("dryRun".into(), Value::Bool(dry_run));
    map.insert("requiresConfirmation".into(), Value::Bool(dry_run));
    map.insert("cancelled".into(), Value::Bool(cancelled));
    map.insert("deleteOriginalsAfterVerify".into(), Value::Bool(false));
    map.insert("message".into(), result.get("message").cloned().unwrap_or(Value::Null));
    map.insert("totalFiles".into(), json!(files.len()));
    map.insert("copied".into(), result.get("copied").cloned().unwrap_or(json!(0)));
    map.insert("skipped".into(), result.get("skipped").cloned().unwrap_or(json!(0)));
    map.insert("reviewCount".into(), result.get("review").cloned().unwrap_or(json!(0)));
    map.insert("rotationFixedCount".into(), result.get("rotationFixedCount").cloned().unwrap_or(json!(0)));
    map.insert("counts".into(), json!({
        "horizontal": result.get("horizontalCount").cloned().unwrap_or(json!(0)),
        "vertical": result.get("verticalCount").cloned().unwrap_or(json!(0)),
        "square": result.get("squareCount").cloned().unwrap_or(json!(0)),
        "image": result.get("imageRawCount").cloned().unwrap_or(json!(0)),
        "review": result.get("reviewCount").cloned().unwrap_or(json!(0))
    }));
    map.insert("reportPath".into(), result.get("reportPath").cloned().unwrap_or(Value::Null));
    map.insert("markdownReportPath".into(), result.get("markdownReportPath").cloned().unwrap_or(Value::Null));
    map.insert("manifestPath".into(), Value::String(undo_record_path.clone()));
    map.insert("undoRecordPath".into(), Value::String(undo_record_path));
    map.insert("itemsTruncated".into(), Value::Bool(files.len() > max_items));
    map.insert("items".into(), Value::Array(items));
    map.insert("missingTools".into(), missing);
    map.insert("nextStep".into(), Value::String(if dry_run {
        "请把规划、计数与 items 报告给用户；只有用户明确确认后，才可用相同参数并传 dryRun=false 重新调用。".into()
    } else {
        "请报告实际移动数量、报告路径与 manifestPath；如需恢复可调用 undo_sort。".into()
    }));
    if !record_warning.is_empty() {
        map.insert("recordIndexWarning".into(), Value::String(record_warning));
    }
    Ok(Value::Object(map))
}

// ─────────────────────────── 4. undo_sort ───────────────────────────

fn op_undo_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let mut manifest_path = get_str(&args, "manifestPath");
    if manifest_path.trim().is_empty() {
        manifest_path = get_str(&payload, "settingsLastManifestPath");
    }
    if manifest_path.trim().is_empty() || !file_exists(&manifest_path) {
        let payload = json!({
            "ok": false,
            "errorCode": cd(&error_codes, "noSortRecord"),
            "tool": "undo_sort",
            "manifestPath": manifest_path,
            "message": "未找到可撤销的上一批整理记录。请先执行 sort_media（dryRun=false），或显式传入 sort_media 返回的 manifestPath。"
        });
        return Ok(blocked(payload));
    }
    Ok(json!({ "blocked": false, "plan": { "manifestPath": manifest_path } }))
}

fn op_undo_unavailable(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let manifest_path = get_str(&payload, "manifestPath");
    let reason = get_str(&payload, "reason");
    let payload = json!({
        "ok": false,
        "errorCode": cd(&error_codes, "undoNotAvailable"),
        "tool": "undo_sort",
        "manifestPath": manifest_path,
        "message": format!("该整理记录当前不可撤销：{reason}")
    });
    Ok(blocked(payload))
}

fn undo_complete(result: &Value) -> bool {
    result.get("success").and_then(Value::as_bool).unwrap_or(false)
        && result.get("skippedCount").and_then(Value::as_i64).unwrap_or(0) == 0
}

fn op_undo_result_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let result = payload.get("result").cloned().unwrap_or_else(|| json!({}));
    let manifest_path = get_str(payload.get("plan").unwrap_or(&Value::Null), "manifestPath");
    let complete = undo_complete(&result);
    let clear_index = complete && paths_equal(&get_str(&payload, "settingsLastManifestPath"), &manifest_path);
    Ok(json!({ "complete": complete, "clearIndex": clear_index }))
}

fn op_undo_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let result = payload.get("result").cloned().unwrap_or_else(|| json!({}));
    let complete = undo_complete(&result);
    let manifest_path_result = get_str(&result, "manifestPath");
    let manifest_path = if manifest_path_result.trim().is_empty() {
        get_str(&plan, "manifestPath")
    } else {
        manifest_path_result
    };
    let mut map = Map::new();
    map.insert("ok".into(), Value::Bool(complete));
    map.insert("tool".into(), Value::String("undo_sort".into()));
    map.insert("manifestPath".into(), Value::String(manifest_path.clone()));
    map.insert("operationSucceeded".into(), result.get("success").cloned().unwrap_or(Value::Bool(false)));
    map.insert("restoredCount".into(), result.get("restoredCount").cloned().unwrap_or(json!(0)));
    map.insert("skippedCount".into(), result.get("skippedCount").cloned().unwrap_or(json!(0)));
    map.insert("rotationRestoredCount".into(), result.get("rotationRestoredCount").cloned().unwrap_or(json!(0)));
    let skipped_items: Vec<Value> = result
        .get("skippedItems")
        .and_then(Value::as_array)
        .map(|arr| arr.iter().map(|v| Value::String(v.as_str().unwrap_or("").to_string())).collect())
        .unwrap_or_default();
    map.insert("skippedItems".into(), Value::Array(skipped_items));
    map.insert("canUndoAgain".into(), Value::Bool(get_bool(&payload, "canUndoAgain", false)));
    map.insert("message".into(), result.get("message").cloned().unwrap_or(Value::Null));
    if !result.get("success").and_then(Value::as_bool).unwrap_or(false) {
        map.insert("errorCode".into(), Value::String(cd(&error_codes, "undoFailed")));
    }
    if let Some(err) = p.get("saveError").and_then(Value::as_str) {
        let complete_now = undo_complete(&result);
        let clear_index = complete_now && paths_equal(&get_str(&payload, "settingsLastManifestPath"), &manifest_path);
        if clear_index {
            map.insert(
                "indexWarning".into(),
                Value::String(format!("撤销已完成，但清空“上一批整理”索引失败：{err}。")),
            );
        }
    }
    Ok(Value::Object(map))
}

// ─────────────────────────── 5. parse_media ───────────────────────────

fn op_parse_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let raw_input = get_str(&args, "url");
    if raw_input.trim().is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "url",
            "请提供待解析的链接或分享文本。",
        )));
    }
    let config_dir = get_str(&payload, "configDirectory");
    let parser_dir = PathBuf::from(&config_dir).join("asset-parser").to_string_lossy().to_string();
    let plan = json!({
        "rawInput": raw_input,
        "shouldDownload": opt_bool(&args, "download").unwrap_or(false),
        "qualityIndex": opt_i64(&args, "qualityIndex").unwrap_or(0),
        "explicitDownloadDir": get_str(&args, "downloadDirectory"),
        "explicitSource": get_str(&args, "source"),
        "parserDir": parser_dir
    });
    Ok(json!({ "blocked": false, "plan": plan }))
}

fn op_parse_validate_url(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    if !get_bool(&payload, "linkValid", false) {
        return Ok(blocked(error_payload(
            &cd(&error_codes, "invalidUrl"),
            "未能提取有效的 http/https 链接，请检查输入文本。",
        )));
    }
    let mut plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    plan["link"] = Value::String(get_str(&payload, "link"));
    Ok(json!({ "blocked": false, "plan": plan }))
}

fn op_parse_exception(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let kind = get_str(&payload, "kind");
    let message = get_str(&payload, "message");
    let result = match kind.as_str() {
        "tool_missing" => {
            let missing = p.get("missingTool").cloned().unwrap_or(Value::Null);
            let mut payload = error_payload(&cd(&error_codes, "missingTools"), message);
            payload["missingTools"] = json!([missing]);
            payload
        }
        "auth" => error_payload(
            &cd(&error_codes, "authRequired"),
            format!("flyparse 媒体解析账号未登录或会话已过期：{message}。请在 MediaTools「设置 → 媒体解析账号」登录后重试。"),
        ),
        "api" => error_payload(&cd(&error_codes, "parseFailed"), format!("媒体解析失败：{message}")),
        other => return Err(payload_failure(format!("未知解析异常类型：{other}"))),
    };
    Ok(json!({ "payload": result }))
}

fn op_parse_after_parse(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let parsed = payload.get("parsed").cloned().unwrap_or_else(|| json!({}));
    let should_download = get_bool(&plan, "shouldDownload", false);
    if !should_download {
        return Ok(json!({ "action": "finish" }));
    }
    let media: Vec<Value> = parsed.get("mediaItems").and_then(Value::as_array).cloned().unwrap_or_default();
    if media.is_empty() {
        return Ok(json!({ "action": "finish" }));
    }
    let quality_index = get_i64(&plan, "qualityIndex", 0);
    if quality_index < 0 || quality_index >= media.len() as i64 {
        let payload = argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "qualityIndex",
            format!(
                "qualityIndex 超出可用范围：{quality_index}（解析结果共有 {} 项，允许 0 到 {}）。",
                media.len(),
                media.len() - 1
            ),
        );
        return Ok(json!({ "action": "error", "payload": payload }));
    }
    let target = media[quality_index as usize].clone();
    Ok(json!({
        "action": "download",
        "plan": plan,
        "targetItem": target,
        "selectedIndex": quality_index
    }))
}

fn op_parse_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let _p = as_obj(&payload, "payload")?;
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let parsed = payload.get("parsed").cloned().unwrap_or_else(|| json!({}));
    let media: Vec<Value> = parsed.get("mediaItems").and_then(Value::as_array).cloned().unwrap_or_default();
    let should_download = get_bool(&plan, "shouldDownload", false);
    let mut media_arr: Vec<Value> = Vec::new();
    for (i, item) in media.iter().enumerate() {
        media_arr.push(json!({
            "index": i,
            "name": item.get("name").cloned().unwrap_or(Value::Null),
            "type": item.get("type").cloned().unwrap_or(Value::Null),
            "quality": item.get("quality").cloned().unwrap_or(Value::Null),
            "bitrate": item.get("bitrate").cloned().unwrap_or(Value::Null),
            "format": item.get("format").cloned().unwrap_or(Value::Null),
            "size": item.get("size").cloned().unwrap_or(Value::Null),
            "url": item.get("url").cloned().unwrap_or(Value::Null),
            "thumbnailUrl": item.get("thumbnailUrl").cloned().unwrap_or(Value::Null)
        }));
    }
    let mut downloaded_path = String::new();
    let mut download_status = if should_download { "未开始".to_string() } else { "未请求下载".to_string() };
    let mut download_ok = true;
    let mut download_error = String::new();
    if should_download {
        if media.is_empty() {
            download_ok = false;
            download_status = "无可下载条目".to_string();
            download_error = "解析结果中不包含可下载的媒体条目。".to_string();
        } else {
            let dl = payload.get("download").cloned().unwrap_or_else(|| json!({}));
            let completed = get_bool(&dl, "completed", false);
            download_ok = completed;
            if completed {
                download_status = "已完成".to_string();
                downloaded_path = get_str(&dl, "path");
            } else {
                download_status = get_str(&dl, "status");
                let raw_error = get_str(&dl, "error");
                download_error = if raw_error.trim().is_empty() {
                    "下载未完成。".to_string()
                } else {
                    raw_error
                };
            }
        }
    }
    let is_empty = get_bool(&parsed, "isEmpty", false);
    let ok = !is_empty && download_ok;
    let error = if !download_ok {
        download_error
    } else if is_empty {
        "解析结果为空。".to_string()
    } else {
        String::new()
    };
    Ok(json!({
        "ok": ok,
        "tool": "parse_media",
        "parseSource": plan.get("selectedSource").cloned().unwrap_or(Value::Null),
        "sourceUrl": plan.get("link").cloned().unwrap_or(Value::Null),
        "title": parsed.get("title").cloned().unwrap_or(Value::Null),
        "text": parsed.get("text").cloned().unwrap_or(Value::Null),
        "summary": parsed.get("summary").cloned().unwrap_or(Value::Null),
        "usedImageFallback": parsed.get("usedImageFallback").cloned().unwrap_or(Value::Bool(false)),
        "fallbackReason": parsed.get("fallbackReason").cloned().unwrap_or(Value::Null),
        "mediaCount": media.len(),
        "mediaItems": media_arr,
        "downloadedPath": downloaded_path,
        "downloadStatus": download_status,
        "error": error
    }))
}

// ─────────────────────────── 6. apply_watermark ───────────────────────────

fn op_watermark_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let raw_inputs = get_str_list(&args, "inputs");
    if raw_inputs.is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "inputs",
            "请提供至少一个图片或文件夹路径。",
        )));
    }
    let watermark = payload.get("watermark").cloned().unwrap_or_else(|| json!({}));
    let presets: Vec<Value> = watermark.get("presets").and_then(Value::as_array).cloned().unwrap_or_default();
    let preset_name = get_str(&args, "presetName");
    let selected = if preset_name.trim().is_empty() {
        watermark.get("activePreset").cloned().filter(|v| !v.is_null())
    } else {
        let target = preset_name.to_lowercase();
        presets.iter().find(|p| {
            get_str(p, "name").to_lowercase() == target
        }).cloned()
    };
    let selected = match selected {
        Some(s) => s,
        None => {
            let hint = if presets.is_empty() {
                "当前配置家尚未创建任何水印预设，请先在 MediaTools「批量水印」页面导入透明 PNG 并保存预设。".to_string()
            } else {
                let names: Vec<String> = presets.iter().map(|p| get_str(p, "name")).collect();
                format!("未找到名为「{preset_name}」的水印预设（可用：{}）。", names.join("、"))
            };
            return Ok(blocked(error_payload(&cd(&error_codes, "presetNotFound"), hint)));
        }
    };
    let opacity_arg = opt_f64(&args, "opacity");
    let explicit_output_dir = get_str(&args, "outputDirectory");
    let format_arg = get_str(&args, "outputFormat").to_lowercase();
    let output_format = match format_arg.as_str() {
        "" => None,
        "jpg" => Some("Jpeg"),
        "png" => Some("Png"),
        "original" => Some("Auto"),
        _ => {
            return Ok(json!({ "blocked": false, "throw": format!("无效的 outputFormat：{format_arg}") }));
        }
    };
    let plan = json!({
        "rawInputs": raw_inputs,
        "presetId": selected.get("id").cloned().unwrap_or(Value::Null),
        "presetName": selected.get("name").cloned().unwrap_or(Value::Null),
        "opacity": opacity_arg,
        "presetOpacity": selected.get("opacity").cloned().unwrap_or(Value::Null),
        "explicitOutputDir": explicit_output_dir,
        "outputFormat": output_format
    });
    Ok(json!({ "blocked": false, "plan": plan }))
}

fn op_watermark_prepare_export(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let preset_name = get_str(&plan, "presetName");
    let expanded_count = get_i64(&payload, "expandedCount", 0) as usize;
    if expanded_count == 0 {
        return Ok(blocked(error_payload(
            &cd(&error_codes, "noSupportedFiles"),
            "输入中未发现受支持的图片文件（JPG/PNG/BMP/TIFF/WebP/HEIC）。",
        )));
    }
    let probed: Vec<Value> = payload.get("probed").and_then(Value::as_array).cloned().unwrap_or_default();
    let mut failed: Vec<Value> = Vec::new();
    for item in &probed {
        if !item.get("ok").and_then(Value::as_bool).unwrap_or(false) {
            failed.push(json!({
                "sourcePath": item.get("sourcePath").cloned().unwrap_or(Value::Null),
                "error": item.get("error").cloned().unwrap_or(Value::Null)
            }));
        }
    }
    let mut missing_slot = false;
    let mut ready_indices: Vec<usize> = Vec::new();
    for (idx, item) in probed.iter().enumerate() {
        if !item.get("ok").and_then(Value::as_bool).unwrap_or(false) {
            continue;
        }
        let ready = item.get("ready").and_then(Value::as_bool).unwrap_or(false);
        if ready {
            ready_indices.push(idx);
        } else {
            missing_slot = true;
            let portrait = item.get("portrait").and_then(Value::as_bool).unwrap_or(false);
            failed.push(json!({
                "sourcePath": item.get("sourcePath").cloned().unwrap_or(Value::Null),
                "error": format!(
                    "水印预设「{preset_name}」缺少{}透明 PNG，请在「批量水印」页面补齐。",
                    if portrait { "竖版" } else { "横版" }
                )
            }));
        }
    }
    if ready_indices.is_empty() {
        let payload = json!({
            "ok": false,
            "errorCode": cd(&error_codes, if missing_slot { "presetSlotMissing" } else { "exportFailed" }),
            "tool": "apply_watermark",
            "presetName": preset_name,
            "totalCount": expanded_count,
            "succeededCount": 0,
            "failedCount": failed.len(),
            "outputDirectories": [],
            "outputs": [],
            "failed": failed,
            "message": format!("未生成任何水印成品：共 {expanded_count} 张，失败 {} 张。", failed.len())
        });
        return Ok(blocked(payload));
    }
    let plan_out = json!({
        "presetName": preset_name,
        "totalCount": expanded_count,
        "initialFailed": failed,
        "readyIndices": ready_indices
    });
    Ok(json!({ "blocked": false, "plan": plan_out }))
}

fn op_watermark_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let preset_name = get_str(&plan, "presetName");
    let total_count = get_i64(&plan, "totalCount", 0);
    let mut failed: Vec<Value> = plan.get("initialFailed").and_then(Value::as_array).cloned().unwrap_or_default();
    let ready_results: Vec<Value> = payload.get("readyResults").and_then(Value::as_array).cloned().unwrap_or_default();
    let mut outputs: Vec<Value> = Vec::new();
    let mut dirs: BTreeMap<String, String> = BTreeMap::new();
    let mut succeeded = 0i64;
    for item in &ready_results {
        let found = item.get("found").and_then(Value::as_bool).unwrap_or(false);
        if !found {
            failed.push(json!({
                "sourcePath": item.get("sourcePath").cloned().unwrap_or(Value::Null),
                "error": item.get("error").cloned().unwrap_or(Value::Null)
            }));
            continue;
        }
        succeeded += 1;
        let source = item.get("sourcePath").cloned().unwrap_or(Value::Null);
        let output = get_str(item, "outputPath");
        if let Some(parent) = Path::new(&output).parent() {
            let d = parent.to_string_lossy().to_string();
            if !d.trim().is_empty() {
                dirs.entry(d.to_lowercase()).or_insert(d);
            }
        }
        outputs.push(json!({ "sourcePath": source, "outputPath": output }));
    }
    let ok = succeeded > 0 && failed.is_empty();
    let message = if ok {
        format!("已完成 {succeeded} 张图片批量水印导出。")
    } else {
        format!("水印导出结束：成功 {succeeded} 张，失败 {} 张。", failed.len())
    };
    let mut map = Map::new();
    map.insert("ok".into(), Value::Bool(ok));
    map.insert("tool".into(), Value::String("apply_watermark".into()));
    map.insert("presetName".into(), Value::String(preset_name));
    map.insert("totalCount".into(), json!(total_count));
    map.insert("succeededCount".into(), json!(succeeded));
    map.insert("failedCount".into(), json!(failed.len()));
    map.insert("processedCount".into(), json!(succeeded));
    map.insert("outputDirectories".into(), json!(dirs.into_values().collect::<Vec<_>>()));
    map.insert("outputs".into(), Value::Array(outputs));
    map.insert("failed".into(), Value::Array(failed));
    map.insert("message".into(), Value::String(message));
    if succeeded == 0 {
        map.insert("errorCode".into(), Value::String(cd(&error_codes, "exportFailed")));
    }
    Ok(Value::Object(map))
}

// ─────────────────────────── 7. create_photo_layout ───────────────────────────

fn op_layout_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let raw_inputs = get_str_list(&args, "inputs");
    if raw_inputs.is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "inputs",
            "请提供至少一个照片文件或文件夹路径。",
        )));
    }
    let mode_arg = get_str(&args, "mode").to_lowercase();
    let mode = if mode_arg.is_empty() {
        None
    } else if matches!(mode_arg.as_str(), "horizontal" | "vertical" | "grid" | "justified") {
        Some(mode_arg)
    } else {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "mode",
            format!("无效的拼版模式：{mode_arg}（可用：horizontal / vertical / grid / justified）。"),
        )));
    };
    let plan = json!({
        "rawInputs": raw_inputs,
        "mode": mode,
        "gap": opt_i64(&args, "gap"),
        "rows": opt_i64(&args, "rows"),
        "columns": opt_i64(&args, "columns"),
        "format": get_str(&args, "format").to_lowercase(),
        "outputWidth": opt_i64(&args, "outputWidth"),
        "maxSizeMb": opt_f64(&args, "maxSizeMb"),
        "transparentBackground": opt_bool(&args, "transparentBackground"),
        "useSavedWatermark": opt_bool(&args, "useSavedWatermark").unwrap_or(true),
        "explicitOutputDir": get_str(&args, "outputDirectory")
    });
    Ok(json!({ "blocked": false, "plan": plan }))
}

fn op_layout_import_failed(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let warning = p.get("warning").and_then(Value::as_str).map(ToOwned::to_owned);
    let message = warning.unwrap_or_else(|| "输入中未找到可用于拼版的照片。".to_string());
    Ok(json!({ "payload": error_payload(&cd(&error_codes, "noSupportedFiles"), message) }))
}

fn op_layout_output_dir(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let explicit = get_str(&plan, "explicitOutputDir");
    let workspace = get_str(&payload, "workspaceOutputDirectory");
    if !explicit.trim().is_empty() {
        return Ok(json!({ "blocked": false, "outputDir": full_path(&explicit), "explicit": true }));
    }
    if !workspace.trim().is_empty() {
        return Ok(json!({ "blocked": false, "outputDir": workspace, "explicit": false }));
    }
    Ok(blocked(argument_payload(
        &cd(&error_codes, "invalidArgument"),
        "outputDirectory",
        "无法确定拼版输出目录，请指定 outputDirectory。",
    )))
}

fn op_layout_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let mode = get_str(&payload, "modeString");
    let photo_count = get_i64(&payload, "photoCount", 0);
    let output_dir = get_str(&payload, "outputDir");
    let committed: Vec<Value> = payload.get("committed").and_then(Value::as_array).cloned().unwrap_or_default();
    let last_feedback = get_str(&payload, "lastFeedback");
    let png_limit = get_bool(&payload, "pngLimitExceeded", false);
    let _ = plan;
    if committed.is_empty() {
        let message = if last_feedback.trim().is_empty() {
            "照片拼版未生成成品文件。".to_string()
        } else {
            last_feedback
        };
        return Ok(json!({
            "payload": error_payload(
                &cd(&error_codes, if png_limit { "pngSizeLimitExceeded" } else { "exportFailed" }),
                message
            )
        }));
    }
    let count = committed.len();
    let message = if last_feedback.trim().is_empty() {
        format!("已导出 {count} 张拼版成品。")
    } else {
        last_feedback
    };
    Ok(json!({
        "payload": {
            "ok": true,
            "tool": "create_photo_layout",
            "mode": mode,
            "photoCount": photo_count,
            "outputDirectory": output_dir,
            "outputCount": count,
            "outputs": committed,
            "message": message
        }
    }))
}

// ─────────────────────────── 8. split_lut ───────────────────────────

fn op_lut_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let raw_input = get_str(&args, "inputPath");
    if raw_input.trim().is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "inputPath",
            "请提供 inputPath（.cube 文件路径，或 builtin:sony-slog3-rec709 / builtin:sony-slog3-lc709）。",
        )));
    }
    let plan = json!({
        "rawInput": raw_input,
        "action": get_str(&args, "action").to_lowercase(),
        "mode": get_str(&args, "mode").to_lowercase(),
        "colorStrength": opt_i64(&args, "colorStrength").unwrap_or(100),
        "lightStrength": opt_i64(&args, "lightStrength").unwrap_or(100),
        "protect": opt_i64(&args, "protect").unwrap_or(0),
        "slogConservative": opt_bool(&args, "slogConservative").unwrap_or(false),
        "overwrite": opt_bool(&args, "overwrite").unwrap_or(false),
        "targetSize": opt_i64(&args, "targetSize"),
        "interpolation": get_str(&args, "interpolation").to_lowercase(),
        "precision": opt_i64(&args, "precision").unwrap_or(9),
        "outputPath": get_str(&args, "outputPath")
    });
    Ok(json!({ "blocked": false, "plan": plan }))
}

fn reserve_non_overwriting(desired: &Path) -> String {
    if !desired.exists() || !desired.is_file() {
        return desired.to_string_lossy().to_string();
    }
    let dir = desired.parent().map(|p| p.to_path_buf()).unwrap_or_default();
    let stem = desired.file_stem().map(|s| s.to_string_lossy().to_string()).unwrap_or_default();
    let ext = desired.extension().map(|s| format!(".{}", s.to_string_lossy())).unwrap_or_default();
    for i in 1..10000 {
        let candidate = dir.join(format!("{stem}_{i}{ext}"));
        if !candidate.is_file() {
            return candidate.to_string_lossy().to_string();
        }
    }
    let fallback = dir.join(format!("{stem}_{}{ext}", std::process::id()));
    fallback.to_string_lossy().to_string()
}

fn op_lut_resolve(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let resolved_input = get_str(&payload, "resolvedInput");
    if !file_exists(&resolved_input) {
        return Ok(blocked(error_payload(
            &cd(&error_codes, "fileNotFound"),
            format!("LUT 文件不存在：{resolved_input}"),
        )));
    }
    let raw_action = get_str(&plan, "action");
    let action = if raw_action.is_empty() { "export".to_string() } else { raw_action };
    if !matches!(action.as_str(), "inspect" | "export") {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "action",
            format!("无效的 action：{action}（可用：inspect / export）。"),
        )));
    }
    let raw_mode = get_str(&plan, "mode");
    let mode = if raw_mode.is_empty() { "all".to_string() } else { raw_mode };
    if !matches!(mode.as_str(), "all" | "color" | "light" | "original" | "rebuild") {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "mode",
            format!("无效的 mode：{mode}（可用：all / color / light / original / rebuild）。"),
        )));
    }
    let overwrite = get_bool(&plan, "overwrite", false);
    let config_dir = get_str(&payload, "configDirectory");
    let explicit_output = get_str(&plan, "outputPath");
    let resolved_path = Path::new(&resolved_input);
    let mut output_path = String::new();
    if action == "export" {
        if explicit_output.trim().is_empty() {
            let parent = resolved_path
                .parent()
                .filter(|p| !p.as_os_str().is_empty())
                .map(|p| p.to_path_buf())
                .unwrap_or_else(|| PathBuf::from(&config_dir));
            if mode == "all" {
                output_path = parent.to_string_lossy().to_string();
            } else {
                let stem = resolved_path.file_stem().map(|s| s.to_string_lossy().to_string()).unwrap_or_default();
                let candidate = parent.join(format!("{stem}_{mode}.cube"));
                output_path = if overwrite {
                    candidate.to_string_lossy().to_string()
                } else {
                    reserve_non_overwriting(&candidate)
                };
            }
        } else {
            let full = PathBuf::from(full_path(&explicit_output));
            if mode != "all" && full.is_dir() {
                let stem = resolved_path.file_stem().map(|s| s.to_string_lossy().to_string()).unwrap_or_default();
                let candidate = full.join(format!("{stem}_{mode}.cube"));
                output_path = if overwrite {
                    candidate.to_string_lossy().to_string()
                } else {
                    reserve_non_overwriting(&candidate)
                };
            } else {
                output_path = full.to_string_lossy().to_string();
            }
        }
    }
    let export_options = if action == "export" {
        let interp = if get_str(&plan, "interpolation") == "trilinear" { "Trilinear" } else { "Tetrahedral" };
        json!({
            "targetSize": plan.get("targetSize").cloned().unwrap_or(Value::Null),
            "interpolation": interp,
            "precision": plan.get("precision").cloned().unwrap_or(json!(9))
        })
    } else {
        Value::Null
    };
    let mut resolved_plan = plan;
    resolved_plan["action"] = Value::String(action.clone());
    resolved_plan["mode"] = Value::String(mode.clone());
    resolved_plan["inputPath"] = Value::String(resolved_input);
    resolved_plan["outputPath"] = Value::String(output_path.clone());
    Ok(json!({ "blocked": false, "plan": resolved_plan, "exportOptions": export_options }))
}

fn op_lut_finish(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let result = payload.get("result").cloned().unwrap_or_else(|| json!({}));
    let success = result.get("success").and_then(Value::as_bool).unwrap_or(false);
    let cancelled = result.get("cancelled").and_then(Value::as_bool).unwrap_or(false);
    let ok = success && !cancelled;
    let verifications: Vec<Value> = result
        .get("verifications")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .map(|v| {
                    json!({
                        "passed": v.get("passed").cloned().unwrap_or(Value::Bool(false)),
                        "summary": v.get("summary").cloned().unwrap_or(Value::Null),
                        "maxChannelError": v.get("maxChannelError").cloned().unwrap_or(Value::Null),
                        "rmseChannel": v.get("rmseChannel").cloned().unwrap_or(Value::Null)
                    })
                })
                .collect()
        })
        .unwrap_or_default();
    let outputs: Vec<Value> = result
        .get("outputs")
        .and_then(Value::as_array)
        .map(|arr| arr.iter().map(|v| Value::String(v.as_str().unwrap_or("").to_string())).collect())
        .unwrap_or_default();
    let _ = p;
    Ok(json!({
        "ok": ok,
        "tool": "split_lut",
        "action": plan.get("action").cloned().unwrap_or(Value::Null),
        "mode": plan.get("mode").cloned().unwrap_or(Value::Null),
        "inputPath": plan.get("inputPath").cloned().unwrap_or(Value::Null),
        "title": result.get("title").cloned().unwrap_or(Value::Null),
        "sourceSize": result.get("sourceSize").cloned().unwrap_or(json!(0)),
        "outputSize": result.get("size").cloned().unwrap_or(json!(0)),
        "message": result.get("message").cloned().unwrap_or(Value::Null),
        "outputs": outputs,
        "verifications": verifications
    }))
}

// ─────────────────────────── 9. convert_timeline ───────────────────────────

fn op_timeline_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let error_codes = p.get("errorCodes").cloned().unwrap_or(Value::Null);
    let args = payload.get("args").cloned().unwrap_or_else(|| json!({}));
    let input_path = get_str(&args, "inputPath");
    let raw_action = get_str(&args, "action").to_lowercase();
    let action = if raw_action.is_empty() {
        if input_path.trim().is_empty() { "list_drafts".to_string() } else { "convert".to_string() }
    } else {
        raw_action
    };
    if action == "list_drafts" {
        let draft_root = if !input_path.trim().is_empty() {
            full_path(&input_path)
        } else {
            let ws = get_str(&payload, "workspaceDraftRoot");
            let rv = get_str(&payload, "resolveDraftRoot");
            if !ws.trim().is_empty() { ws }
            else if !rv.trim().is_empty() { rv }
            else { get_str(&payload, "defaultDraftRoot") }
        };
        let root_path = Path::new(&draft_root);
        if draft_root.trim().is_empty() || (!root_path.is_dir() && !root_path.is_file()) {
            return Ok(blocked(error_payload(
                &cd(&error_codes, "draftRootNotFound"),
                format!("剪映草稿目录不存在：{draft_root}。请先在时间线转换页指定草稿目录，或在 inputPath 中传入目录。"),
            )));
        }
        return Ok(json!({
            "blocked": false,
            "plan": { "action": "list_drafts", "draftRoot": draft_root }
        }));
    }
    if action != "convert" {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "action",
            format!("无效的 action：{action}（可用：list_drafts / convert）。"),
        )));
    }
    if input_path.trim().is_empty() {
        return Ok(blocked(argument_payload(
            &cd(&error_codes, "invalidArgument"),
            "inputPath",
            "convert 模式必须提供 inputPath（草稿目录或 draft_content.json 路径）。",
        )));
    }
    let full_input = full_path(&input_path);
    let full_path_ref = Path::new(&full_input);
    if !full_path_ref.is_file() && !full_path_ref.is_dir() {
        return Ok(blocked(error_payload(
            &cd(&error_codes, "fileNotFound"),
            format!("指定的草稿路径不存在：{full_input}"),
        )));
    }
    let mut output_dir = get_str(&args, "outputDirectory");
    if output_dir.trim().is_empty() {
        output_dir = get_str(&payload, "resolveOutputDirectory");
    }
    let mut output_types = get_str(&args, "outputTypes");
    if output_types.trim().is_empty() {
        output_types = if get_i64(&payload, "timecodeMode", 0) == 1 {
            "audio_comp".to_string()
        } else {
            "audio_df".to_string()
        };
    }
    Ok(json!({
        "blocked": false,
        "plan": {
            "action": "convert",
            "inputPath": full_input,
            "outputDirectory": output_dir,
            "outputTypes": output_types
        }
    }))
}

fn op_timeline_finish_list(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let p = as_obj(&payload, "payload")?;
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let draft_root = get_str(&plan, "draftRoot");
    let projects: Vec<Value> = p.get("projects").and_then(Value::as_array).cloned().unwrap_or_default();
    let project_count = projects.len();
    let mut total_timelines = 0i64;
    let mut proj_arr: Vec<Value> = Vec::new();
    for proj in projects.iter().take(100) {
        let drafts: Vec<Value> = proj.get("drafts").and_then(Value::as_array).cloned().unwrap_or_default();
        let mut drafts_arr: Vec<Value> = Vec::new();
        for d in &drafts {
            total_timelines += 1;
            drafts_arr.push(json!({
                "title": d.get("title").cloned().unwrap_or(Value::Null),
                "jsonPath": d.get("jsonPath").cloned().unwrap_or(Value::Null),
                "outputDirectory": d.get("outputDirectory").cloned().unwrap_or(Value::Null),
                "isSubTimeline": d.get("isSubTimeline").cloned().unwrap_or(Value::Bool(false)),
                "modified": d.get("modified").cloned().unwrap_or(Value::Null)
            }));
        }
        proj_arr.push(json!({
            "name": proj.get("name").cloned().unwrap_or(Value::Null),
            "path": proj.get("path").cloned().unwrap_or(Value::Null),
            "draftCount": proj.get("draftCount").cloned().unwrap_or(json!(0)),
            "modified": proj.get("modified").cloned().unwrap_or(Value::Null),
            "drafts": drafts_arr
        }));
    }
    Ok(json!({
        "ok": true,
        "tool": "convert_timeline",
        "action": "list_drafts",
        "draftRoot": draft_root,
        "projectCount": project_count,
        "timelineCount": total_timelines,
        "projectsTruncated": project_count > 100,
        "projects": proj_arr,
        "message": format!("已发现 {project_count} 个剪映工程（共 {total_timelines} 条时间线）。")
    }))
}

fn op_timeline_finish_convert(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let _p = as_obj(&payload, "payload")?;
    let plan = payload.get("plan").cloned().unwrap_or_else(|| json!({}));
    let result = payload.get("result").cloned().unwrap_or_else(|| json!({}));
    let missing: Vec<Value> = payload.get("missingTools").and_then(Value::as_array).cloned().unwrap_or_default();
    Ok(json!({
        "ok": result.get("success").cloned().unwrap_or(Value::Bool(false)),
        "tool": "convert_timeline",
        "action": "convert",
        "inputPath": plan.get("inputPath").cloned().unwrap_or(Value::Null),
        "outputTypes": plan.get("outputTypes").cloned().unwrap_or(Value::Null),
        "outputDirectory": result.get("outputDirectory").cloned().unwrap_or(Value::Null),
        "summaryPath": result.get("summaryPath").cloned().unwrap_or(Value::Null),
        "finalXml": result.get("finalXml").cloned().unwrap_or(Value::String(String::new())),
        "backupXml": result.get("backupXml").cloned().unwrap_or(Value::String(String::new())),
        "report": result.get("report").cloned().unwrap_or(Value::String(String::new())),
        "message": result.get("message").cloned().unwrap_or(Value::Null),
        "missingTools": missing
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn codes() -> Value {
        json!({
            "settingsUnreadable": "SETTINGS_UNREADABLE",
            "aiAccessDisabled": "AI_ACCESS_DISABLED",
            "unknownTool": "UNKNOWN_TOOL",
            "invalidArgument": "INVALID_ARGUMENT",
            "cancelled": "CANCELLED",
            "toolException": "TOOL_EXCEPTION",
            "noSupportedFiles": "NO_SUPPORTED_FILES",
            "missingTools": "MISSING_TOOLS",
            "directoryNotFound": "DIRECTORY_NOT_FOUND",
            "fileNotFound": "FILE_NOT_FOUND",
            "draftRootNotFound": "DRAFT_ROOT_NOT_FOUND",
            "invalidUrl": "INVALID_URL",
            "authRequired": "AUTH_REQUIRED",
            "parseFailed": "PARSE_FAILED",
            "presetNotFound": "PRESET_NOT_FOUND",
            "presetSlotMissing": "PRESET_SLOT_MISSING",
            "pngSizeLimitExceeded": "PNG_SIZE_LIMIT_EXCEEDED",
            "exportFailed": "EXPORT_FAILED",
            "noSortRecord": "NO_SORT_RECORD",
            "undoNotAvailable": "UNDO_NOT_AVAILABLE",
            "undoFailed": "UNDO_FAILED"
        })
    }

    fn catalog() -> Value {
        json!([
            {
                "name": "parse_media",
                "inputSchema": {
                    "type": "object",
                    "properties": {
                        "url": {"type": "string"},
                        "qualityIndex": {"type": "integer", "minimum": 0},
                        "opacity": {"type": "number", "minimum": 0.05, "maximum": 1.0},
                        "source": {"type": "string", "enum": ["parse-video", "flyparse"]},
                        "inputs": {"type": "array", "minItems": 1, "items": {"type": "string"}}
                    },
                    "required": ["url"]
                }
            },
            {
                "name": "get_ingest_status",
                "inputSchema": {"type": "object", "properties": {"includeToolsStatus": {"type": "boolean"}}, "required": []}
            }
        ])
    }

    #[test]
    fn validate_arguments_matches_exact_messages() {
        let c = codes();
        let out = op_validate_arguments(
            json!({"toolName": "parse_media", "arguments": {"typo": 1, "url": "x"}, "tools": catalog(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["invalid"]["errorCode"], "INVALID_ARGUMENT");
        assert_eq!(out["invalid"]["parameter"], "typo");
        assert_eq!(out["invalid"]["message"], "未知参数：typo（工具 parse_media 不接受该参数）。");

        let out = op_validate_arguments(
            json!({"toolName": "parse_media", "arguments": {}, "tools": catalog(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["invalid"]["parameter"], "url");
        assert_eq!(out["invalid"]["message"], "缺少必填参数：url。");

        let out = op_validate_arguments(
            json!({"toolName": "parse_media", "arguments": {"url": "x", "opacity": 1.5}, "tools": catalog(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["invalid"]["parameter"], "opacity");
        assert_eq!(out["invalid"]["message"], "参数 opacity 超出范围：1.5（允许 0.05 到 1）。");

        let out = op_validate_arguments(
            json!({"toolName": "parse_media", "arguments": {"url": "x", "source": "other"}, "tools": catalog(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["invalid"]["message"], "参数 source 值无效：other（可用：parse-video / flyparse）。");

        let out = op_validate_arguments(
            json!({"toolName": "parse_media", "arguments": {"url": "x", "inputs": 3}, "tools": catalog(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["invalid"]["message"], "参数 inputs 类型错误：需要数组（array）。");

        let out = op_validate_arguments(
            json!({"toolName": "parse_media", "arguments": {"url": "x", "qualityIndex": 1.0}, "tools": catalog(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["invalid"], Value::Null);
    }

    #[test]
    fn protocol_prepare_handles_initialize_ping_list_and_call() {
        let tools = json!([{
            "name": "get_ingest_status",
            "title": "收卡",
            "description": "d",
            "inputSchema": {"type": "object", "properties": {}, "required": []},
            "outputSchema": {"type": "object", "required": ["ok"]},
            "readOnlyHint": true,
            "destructiveHint": false,
            "idempotentHint": true,
            "openWorldHint": false
        }]);
        let out = op_protocol_prepare(
            json!({"line": "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"clientInfo\":{\"name\":\"C\"}}}", "clientName": "AI 客户端", "appVersion": "1.0", "tools": tools}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["response"]["result"]["protocolVersion"], "2024-11-05");
        assert_eq!(out["clientName"], "C");
        assert_eq!(out["heartbeat"], true);

        let out = op_protocol_prepare(
            json!({"line": "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", "clientName": "C", "appVersion": "1.0", "tools": tools}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["response"]["result"]["tools"][0]["annotations"]["readOnlyHint"], true);

        let out = op_protocol_prepare(
            json!({"line": "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ingest_status\",\"arguments\":{}}}", "clientName": "C", "appVersion": "1.0", "tools": tools}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["call"]["toolName"], "get_ingest_status");

        let out = op_protocol_prepare(
            json!({"line": "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", "clientName": "C", "appVersion": "1.0", "tools": tools}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["response"], Value::Null);
    }

    #[test]
    fn protocol_complete_wraps_result_and_errors() {
        let out = op_protocol_complete(
            json!({"id": 1, "notification": false, "ok": true, "payload": {"ok": true, "中文": "值"}}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["response"]["jsonrpc"], "2.0");
        assert_eq!(out["response"]["result"]["isError"], false);
        assert_eq!(out["response"]["result"]["structuredContent"]["中文"], "值");
        let out = op_protocol_complete(
            json!({"id": 2, "notification": true, "ok": false, "payload": {"ok": false}}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["response"], Value::Null);
        let out = op_protocol_complete(
            json!({"id": 3, "notification": false, "errorMessage": "boom"}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["response"]["error"]["code"], -32603);
        assert_eq!(out["response"]["error"]["message"], "服务器内部错误：boom");
    }

    #[test]
    fn ingest_status_builds_payload_and_filters_tools() {
        let plan = op_ingest_plan(
            json!({"args": {"includeToolsStatus": false}, "ingestDestinationRoot": "", "defaultDestinationRoot": "D:\\dest"}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(plan["includeTools"], false);
        assert_eq!(plan["destinationRoot"], "D:\\dest");
        let payload = op_ingest_finish(
            json!({
                "plan": plan,
                "settings": {"ingestCopyXml": true, "ingestCopyAndSort": false, "ingestOpenOutputFolder": true},
                "cards": [{"root": "E:\\", "label": "CARD", "title": "T", "capacityBytes": 100, "availableBytes": 40, "spaceText": "sp"}],
                "destination": {"path": "D:\\dest", "exists": true},
                "appVersion": "1.0.137",
                "configDirectory": "C:\\cfg",
                "missingTools": []
            }),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(payload["ok"], true);
        assert_eq!(payload["cards"][0]["usedBytes"], 60);
        assert!(payload.get("missingTools").is_none());
        assert_eq!(payload["ingestPreferences"]["copyXml"], true);
    }

    #[test]
    fn watermark_plan_selects_preset_and_reports_missing() {
        let c = codes();
        let watermark = json!({
            "activePreset": {"id": "id-1", "name": "默认", "opacity": 1.0},
            "presets": [{"id": "id-1", "name": "默认", "opacity": 1.0}, {"id": "id-2", "name": "其他", "opacity": 0.8}]
        });
        let out = op_watermark_plan(
            json!({"args": {"inputs": ["a.png"], "presetName": "其他", "opacity": 0.5, "outputFormat": "png"}, "watermark": watermark, "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["blocked"], false);
        assert_eq!(out["plan"]["presetId"], "id-2");
        assert_eq!(out["plan"]["opacity"], 0.5);
        assert_eq!(out["plan"]["outputFormat"], "Png");

        let out = op_watermark_plan(
            json!({"args": {"inputs": ["a.png"], "presetName": "缺失"}, "watermark": watermark, "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["blocked"], true);
        assert_eq!(out["payload"]["errorCode"], "PRESET_NOT_FOUND");
        assert!(out["payload"]["message"].as_str().unwrap().contains("可用：默认、其他"));

        let out = op_watermark_plan(
            json!({"args": {"inputs": ["a.png"], "outputFormat": "bmp"}, "watermark": watermark, "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["throw"], "无效的 outputFormat：bmp");
    }

    #[test]
    fn watermark_prepare_and_finish_report_partial_failure() {
        let c = codes();
        let plan = json!({"presetName": "P", "rawInputs": ["a"]});
        let probed = json!([
            {"ok": true, "sourcePath": "a.png", "portrait": true, "ready": false},
            {"ok": true, "sourcePath": "b.png", "portrait": false, "ready": true}
        ]);
        let prep = op_watermark_prepare_export(
            json!({"plan": plan, "expandedCount": 2, "probed": probed, "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(prep["blocked"], false);
        assert_eq!(prep["plan"]["readyIndices"], json!([1]));
        let finish = op_watermark_finish(
            json!({
                "plan": prep["plan"],
                "readyResults": [{"found": false, "sourcePath": "b.png", "error": "fail"}],
                "errorCodes": c
            }),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(finish["ok"], false);
        assert_eq!(finish["failedCount"], 2);
        assert_eq!(finish["errorCode"], "EXPORT_FAILED");
    }

    #[test]
    fn lut_resolve_validates_action_and_mode() {
        let c = codes();
        let dir = std::env::temp_dir().join(format!("automation_rs_test_{}", std::process::id()));
        let _ = fs::create_dir_all(&dir);
        let cube = dir.join("a.cube");
        let _ = fs::write(&cube, "x");
        let input = cube.to_string_lossy().to_string();
        let plan = op_lut_plan(json!({"args": {"inputPath": input}, "errorCodes": c}), &[], &Cancellation::default()).unwrap();
        assert_eq!(plan["blocked"], false);
        let out = op_lut_resolve(
            json!({"plan": plan["plan"], "resolvedInput": input, "configDirectory": dir.to_string_lossy(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["blocked"], false);
        assert_eq!(out["plan"]["action"], "export");
        assert_eq!(out["exportOptions"]["interpolation"], "Tetrahedral");
        let mut bad = plan["plan"].clone();
        bad["action"] = json!("bad");
        let out = op_lut_resolve(
            json!({"plan": bad, "resolvedInput": input, "configDirectory": dir.to_string_lossy(), "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["blocked"], true);
        assert!(out["payload"]["message"].as_str().unwrap().contains("无效的 action：bad"));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sort_finish_truncates_items_and_forces_no_delete() {
        let plan = json!({"directory": "D:\\x", "mode": "extension", "dryRun": true, "missingRelevant": []});
        let files: Vec<Value> = (0..105)
            .map(|i| json!({"path": format!("f{i}"), "targetPath": format!("t{i}"), "isVideo": false, "category": "Image", "group": "g", "review": false, "error": null}))
            .collect();
        let result = json!({"success": true, "cancelled": false, "message": "ok", "files": files, "copied": 0, "skipped": 0, "review": 0, "rotationFixedCount": 0, "horizontalCount": 0, "verticalCount": 0, "squareCount": 0, "imageRawCount": 105, "reviewCount": 0, "reportPath": "", "markdownReportPath": ""});
        let out = op_sort_finish(
            json!({"plan": plan, "result": result, "undoRecordPath": "", "recordIndexError": "denied"}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(out["ok"], true);
        assert_eq!(out["deleteOriginalsAfterVerify"], false);
        assert_eq!(out["requiresConfirmation"], true);
        assert_eq!(out["itemsTruncated"], true);
        assert_eq!(out["items"].as_array().unwrap().len(), 100);
        assert!(out["recordIndexWarning"].as_str().unwrap().contains("denied"));
    }

    #[test]
    fn parse_flow_validates_quality_and_builds_payload() {
        let c = codes();
        let plan = op_parse_plan(json!({"args": {"url": "x", "download": true, "qualityIndex": 2}, "configDirectory": "C:\\cfg", "errorCodes": c}), &[], &Cancellation::default()).unwrap();
        assert_eq!(plan["blocked"], false);
        let link = op_parse_validate_url(json!({"plan": plan["plan"], "link": "https://e/x", "linkValid": true, "selectedSource": "parse-video", "errorCodes": c}), &[], &Cancellation::default()).unwrap();
        let parsed = json!({"isEmpty": false, "title": "T", "mediaItems": [{"id": "1", "name": "a", "url": "u"}]});
        let after = op_parse_after_parse(json!({"plan": link["plan"], "parsed": parsed, "errorCodes": c}), &[], &Cancellation::default()).unwrap();
        assert_eq!(after["action"], "error");
        assert!(after["payload"]["message"].as_str().unwrap().contains("qualityIndex 超出可用范围：2"));
        let mut plan2 = link["plan"].clone();
        plan2["qualityIndex"] = json!(0);
        let after = op_parse_after_parse(json!({"plan": plan2, "parsed": parsed, "errorCodes": c}), &[], &Cancellation::default()).unwrap();
        assert_eq!(after["action"], "download");
        let done = op_parse_finish(
            json!({"plan": plan2, "parsed": parsed, "download": {"completed": true, "status": "Completed", "path": "D:\\out.mp4", "error": ""}, "errorCodes": c}),
            &[],
            &Cancellation::default(),
        ).unwrap();
        assert_eq!(done["ok"], true);
        assert_eq!(done["downloadedPath"], "D:\\out.mp4");
        assert_eq!(done["mediaCount"], 1);
        assert_eq!(done["usedImageFallback"], false);
    }
}
