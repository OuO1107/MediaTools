//! 阶段 4：MCP stdio 协议与 9 项工具基础路径测试。

#![allow(clippy::unwrap_used)]

use mt_backend::{FakeBackend, NativeBackend};
use mt_contract::ops::names;
use mt_platform::PlatformBundle;
use mt_services::mcp_guide::{McpSession, is_mcp_argument_present, resolve_config_directory};
use serde_json::{Value, json};
use std::io::Cursor;
use std::path::PathBuf;
use std::sync::Arc;

fn fresh_dir(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("mt-mcp-{tag}-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&d);
    d
}

fn make_session(enabled: bool) -> (McpSession, PathBuf) {
    let root = fresh_dir(if enabled { "on" } else { "off" });
    let platform = PlatformBundle::fake(root.clone());
    let config_dir = platform.paths.config_dir();
    let _ = std::fs::create_dir_all(&config_dir);
    let settings = json!({ "AiAccess": { "Enabled": enabled } });
    std::fs::write(config_dir.join("settings.json"), settings.to_string()).unwrap();
    let dll = mt_backend::find_dll_path().expect("设置 MT_BACKEND_DLL");
    let backend = Arc::new(NativeBackend::load_verified(&dll).expect("加载后端"));
    let session = McpSession::new(
        config_dir.clone(),
        backend,
        platform,
        "1.0.140-gpui-preview".to_string(),
    );
    (session, root)
}

fn parse_line(line: &str) -> Value {
    serde_json::from_str(line).unwrap()
}

#[test]
#[ignore = "需要 ABI 2 真实 DLL 的 automation.* 操作，设置 MT_BACKEND_DLL"]
fn protocol_initialize_list_ping_and_errors() {
    let (mut session, root) = make_session(true);

    let init = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0",
                "id": 1,
                "method": "initialize",
                "params": {
                    "protocolVersion": "2025-06-18",
                    "clientInfo": { "name": "test-client", "version": "1.0" }
                }
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(init["jsonrpc"], "2.0");
    assert_eq!(init["id"], 1);
    assert_eq!(init["result"]["protocolVersion"], "2025-06-18");
    assert_eq!(init["result"]["serverInfo"]["name"], "mediatools");
    assert_eq!(
        init["result"]["serverInfo"]["version"],
        "1.0.140-gpui-preview"
    );
    assert_eq!(
        init["result"]["capabilities"]["tools"]["listChanged"],
        false
    );
    assert!(
        init["result"]["instructions"]
            .as_str()
            .unwrap()
            .contains("9 项工具")
    );

    let initialized = session
        .handle_line(&json!({"jsonrpc": "2.0", "method": "notifications/initialized"}).to_string());
    assert!(initialized.is_none());

    let list = session
        .handle_line(&json!({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}).to_string())
        .unwrap();
    let tools = list["result"]["tools"].as_array().unwrap();
    assert_eq!(tools.len(), 9);
    let names: Vec<&str> = tools.iter().map(|t| t["name"].as_str().unwrap()).collect();
    for expected in [
        "get_ingest_status",
        "convert_format",
        "sort_media",
        "undo_sort",
        "parse_media",
        "apply_watermark",
        "create_photo_layout",
        "split_lut",
        "convert_timeline",
    ] {
        assert!(names.contains(&expected), "缺少工具 {expected}");
    }
    for tool in tools {
        assert_eq!(tool["inputSchema"]["type"], "object");
        assert_eq!(tool["inputSchema"]["additionalProperties"], false);
        assert_eq!(tool["outputSchema"]["required"][0], "ok");
        assert!(tool["annotations"].is_object());
    }

    let ping = session
        .handle_line(&json!({"jsonrpc": "2.0", "id": 3, "method": "ping"}).to_string())
        .unwrap();
    assert_eq!(ping["result"], json!({}));

    let unknown = session
        .handle_line(&json!({"jsonrpc": "2.0", "id": 4, "method": "nope"}).to_string())
        .unwrap();
    assert_eq!(unknown["error"]["code"], -32601);
    assert!(
        unknown["error"]["message"]
            .as_str()
            .unwrap()
            .contains("nope")
    );

    let parse_err = session.handle_line("{not json").unwrap();
    assert_eq!(parse_err["error"]["code"], -32700);
    assert!(
        parse_err["error"]["message"]
            .as_str()
            .unwrap()
            .contains("JSON 解析失败")
    );

    let non_object = session.handle_line("[]").unwrap();
    assert_eq!(non_object["error"]["code"], -32600);

    let missing_method = session
        .handle_line(&json!({"jsonrpc": "2.0", "id": 6}).to_string())
        .unwrap();
    assert_eq!(missing_method["error"]["code"], -32600);

    let bad_tool = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 5, "method": "tools/call",
                "params": {"name": "missing_tool", "arguments": {}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(bad_tool["error"]["code"], -32602);
    assert!(
        bad_tool["error"]["message"]
            .as_str()
            .unwrap()
            .contains("未知工具")
    );

    // 存在性信标使用 camelCase 字段
    let state =
        std::fs::read_to_string(root.join("Local/MediaTools.WinUI/mcp-state.json")).unwrap();
    let state: Value = serde_json::from_str(&state).unwrap();
    assert!(state["pid"].is_u64());
    assert_eq!(state["clientName"], "test-client");
    assert!(state["startedAtUtc"].is_string());
    assert!(state["lastActivityUtc"].is_string());
}

#[test]
#[ignore = "需要 ABI 2 真实 DLL 的 automation.* 操作，设置 MT_BACKEND_DLL"]
fn ai_access_disabled_rejects_tool_calls() {
    let (mut session, _root) = make_session(false);
    let response = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 9, "method": "tools/call",
                "params": {"name": "get_ingest_status", "arguments": {}}
            })
            .to_string(),
        )
        .unwrap();
    let result = &response["result"];
    assert_eq!(result["isError"], true);
    let payload = &result["structuredContent"];
    assert_eq!(payload["ok"], false);
    assert_eq!(payload["errorCode"], "AI_ACCESS_DISABLED");
    assert!(
        payload["message"]
            .as_str()
            .unwrap()
            .contains("AI 客户端访问当前已关闭")
    );
}

#[test]
#[ignore = "需要 ABI 2 真实 DLL 的 automation.* 操作，设置 MT_BACKEND_DLL"]
fn invalid_arguments_and_basic_tool_paths() {
    let (mut session, _root) = make_session(true);

    let invalid = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 10, "method": "tools/call",
                "params": {"name": "convert_format", "arguments": {}}
            })
            .to_string(),
        )
        .unwrap();
    let payload = &invalid["result"]["structuredContent"];
    assert_eq!(payload["ok"], false);
    assert_eq!(payload["errorCode"], "INVALID_ARGUMENT");
    assert_eq!(payload["parameter"], "inputs");

    let notification = session.handle_line(&json!({"jsonrpc":"2.0","method":"tools/call","params":{"name":"convert_format","arguments":{}}}).to_string());
    assert!(notification.is_none(), "通知必须保持静默");

    // get_ingest_status 基本路径
    let ingest = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 11, "method": "tools/call",
                "params": {"name": "get_ingest_status", "arguments": {"includeToolsStatus": false}}
            })
            .to_string(),
        )
        .unwrap();
    let ingest_payload = &ingest["result"]["structuredContent"];
    assert_eq!(ingest_payload["ok"], true, "ingest response = {ingest}");
    assert_eq!(ingest_payload["tool"], "get_ingest_status");
    assert_eq!(ingest_payload["cardCount"], 0);
    assert_eq!(ingest_payload["appVersion"], "1.0.140-gpui-preview");
    assert!(ingest_payload["ingestPreferences"].is_object());

    // convert_format 缺失输入
    let convert = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 12, "method": "tools/call",
                "params": {"name": "convert_format", "arguments": {"inputs": ["Z:/definitely-missing-mt-mcp.mp4"]}}
            })
            .to_string(),
        )
        .unwrap();
    let convert_payload = &convert["result"]["structuredContent"];
    assert_eq!(convert_payload["ok"], false);
    assert_eq!(convert_payload["errorCode"], "NO_SUPPORTED_FILES");

    // sort_media 默认 dryRun 与不存在目录
    let sort = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 13, "method": "tools/call",
                "params": {"name": "sort_media", "arguments": {"directory": "Z:/no-such-mt-mcp-dir"}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        sort["result"]["structuredContent"]["errorCode"],
        "DIRECTORY_NOT_FOUND"
    );

    // undo_sort 无记录
    let undo = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 14, "method": "tools/call",
                "params": {"name": "undo_sort", "arguments": {}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        undo["result"]["structuredContent"]["errorCode"],
        "NO_SORT_RECORD"
    );

    // parse_media 无效链接
    let parse = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 15, "method": "tools/call",
                "params": {"name": "parse_media", "arguments": {"url": "不是链接"}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        parse["result"]["structuredContent"]["errorCode"],
        "INVALID_URL"
    );

    // apply_watermark 无预设
    let wm = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 16, "method": "tools/call",
                "params": {"name": "apply_watermark", "arguments": {"inputs": ["a.jpg"]}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        wm["result"]["structuredContent"]["errorCode"],
        "PRESET_NOT_FOUND"
    );

    // create_photo_layout 输入不存在
    let layout = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 17, "method": "tools/call",
                "params": {"name": "create_photo_layout", "arguments": {"inputs": ["Z:/no-such-layout-image.jpg"]}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        layout["result"]["structuredContent"]["errorCode"],
        "NO_SUPPORTED_FILES"
    );

    // split_lut 文件不存在
    let lut = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 18, "method": "tools/call",
                "params": {"name": "split_lut", "arguments": {"inputPath": "Z:/no-such-mt-mcp.cube"}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        lut["result"]["structuredContent"]["errorCode"],
        "FILE_NOT_FOUND"
    );

    // convert_timeline 草稿目录不存在
    let timeline = session
        .handle_line(
            &json!({
                "jsonrpc": "2.0", "id": 19, "method": "tools/call",
                "params": {"name": "convert_timeline", "arguments": {"action": "list_drafts", "inputPath": "Z:/no-such-drafts"}}
            })
            .to_string(),
        )
        .unwrap();
    assert_eq!(
        timeline["result"]["structuredContent"]["errorCode"],
        "DRAFT_ROOT_NOT_FOUND"
    );
}

#[test]
fn stdio_session_writes_only_json_lines_and_clears_presence() {
    let root = fresh_dir("stdio");
    let platform = PlatformBundle::fake(root.clone());
    let backend = Arc::new(FakeBackend::new());
    backend.on(names::AUTOMATION_PROTOCOL_PREPARE, |request| {
        let packet = parse_line(request["line"].as_str().unwrap());
        assert_eq!(request["tools"].as_array().unwrap().len(), 9);
        if packet["method"] == "ping" {
            Ok(json!({"response":{"jsonrpc":"2.0","id":packet["id"],"result":{}}}))
        } else {
            Ok(json!({"response":null}))
        }
    });
    let mut session = McpSession::new(
        platform.paths.config_dir(),
        backend,
        platform,
        "test".into(),
    );
    let input = "\n{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n";
    let mut output: Vec<u8> = Vec::new();
    session
        .run(Cursor::new(input.as_bytes()), &mut output)
        .unwrap();
    let text = String::from_utf8(output).unwrap();
    let lines: Vec<&str> = text.lines().collect();
    assert_eq!(lines.len(), 1, "通知不应输出响应行：{text}");
    assert_eq!(parse_line(lines[0])["result"], json!({}));
    assert!(
        !root.join("Local/MediaTools.WinUI/mcp-state.json").exists(),
        "会话结束后应清理自己的 mcp-state.json"
    );
}

#[test]
fn config_dir_argument_and_mcp_flag_resolution() {
    assert!(is_mcp_argument_present(&["--MCP".to_string()]));
    assert!(!is_mcp_argument_present(&["--other".to_string()]));
    let root = fresh_dir("args");
    let platform = PlatformBundle::fake(root.clone());
    let explicit = root.join("custom-config");
    let resolved = resolve_config_directory(
        &[
            "app.exe".to_string(),
            "--config-dir".to_string(),
            explicit.to_string_lossy().into_owned(),
        ],
        &platform,
    );
    assert_eq!(resolved, explicit);
    let resolved_eq = resolve_config_directory(
        &[format!("--config-dir=\"{}\"", explicit.to_string_lossy())],
        &platform,
    );
    assert_eq!(resolved_eq, explicit);
    assert_eq!(
        resolve_config_directory(&[], &platform),
        root.join("Local").join("MediaTools.WinUI")
    );
}

#[test]
fn presence_round_trip_supports_winui_and_gpui() {
    use mt_platform::shell_ops::FakeShellOps;
    use mt_services::mcp_guide::{
        McpConnectionStatus, clear_if_owned, read_mcp_status, write_heartbeat,
    };
    let root = fresh_dir("presence");
    let shell = FakeShellOps::default();
    shell.alive_pids.lock().unwrap().push(std::process::id());
    let path = root.join("mcp-state.json");
    write_heartbeat(&root, "GPUI");
    assert_eq!(
        read_mcp_status(true, &path, &shell),
        McpConnectionStatus::Connected {
            client_name: "GPUI".into()
        }
    );
    std::fs::write(
        &path,
        json!({"Pid":std::process::id(), "ClientName":"WinUI"}).to_string(),
    )
    .unwrap();
    assert_eq!(
        read_mcp_status(true, &path, &shell),
        McpConnectionStatus::Connected {
            client_name: "WinUI".into()
        }
    );
    clear_if_owned(&root);
    assert!(path.exists());
}
