//! Unit tests for the dependency tools module.

use super::model::{hash_file, load_catalog, ToolDefinition, ToolFileDefinition};
use super::OPERATIONS;
use crate::{Cancellation, ProcessingError};
use serde_json::{json, Value};
use std::ffi::c_void;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

static DIR_COUNTER: AtomicU64 = AtomicU64::new(0);

struct TempDir(PathBuf);

impl TempDir {
    fn new(label: &str) -> Self {
        let id = DIR_COUNTER.fetch_add(1, Ordering::Relaxed);
        let path = std::env::temp_dir().join(format!(
            "mt-tools-test-{}-{}-{}",
            std::process::id(),
            label,
            id
        ));
        fs::create_dir_all(&path).unwrap();
        Self(path)
    }

    fn path(&self) -> &Path {
        &self.0
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn call_with(name: &str, payload: Value, cancel: &Cancellation) -> Value {
    let handler = OPERATIONS
        .iter()
        .find(|(operation, _)| *operation == name)
        .map(|(_, handler)| *handler)
        .unwrap_or_else(|| panic!("missing operation {name}"));
    handler(payload, &[], cancel).unwrap()
}

fn call(name: &str, payload: Value) -> Value {
    call_with(name, payload, &Cancellation::default())
}

fn demo_tool(id: &str, kind: &str) -> ToolDefinition {
    ToolDefinition {
        id: id.to_owned(),
        display_name: format!("演示 {id}"),
        kind: kind.to_owned(),
        version: "1.0".to_owned(),
        file_name: format!("{id}.bin"),
        download_url: format!("https://example.invalid/{id}"),
        file_sha256: "00".to_owned(),
        official_url: "https://example.invalid".to_owned(),
        latest_version_url: "https://example.invalid/latest".to_owned(),
        ..ToolDefinition::default()
    }
}

fn tool_json(tool: &ToolDefinition) -> Value {
    serde_json::to_value(tool).unwrap()
}

fn write_file(path: &Path, bytes: &[u8]) -> String {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).unwrap();
    }
    fs::write(path, bytes).unwrap();
    hash_file(path).unwrap()
}

#[test]
fn registers_tools_operations() {
    assert_eq!(OPERATIONS.len(), 15);
    let names: Vec<&str> = OPERATIONS.iter().map(|(name, _)| *name).collect();
    assert!(names.contains(&"tools.catalog.load"));
    assert!(names.contains(&"tools.install.commit"));
    assert!(names.contains(&"tools.version.latest"));
}

#[test]
fn catalog_validation_rejects_empty_and_duplicate_ids() {
    let mut catalog = ToolDefinition {
        id: "demo".to_owned(),
        display_name: "Demo".to_owned(),
        kind: "file".to_owned(),
        version: "1.0".to_owned(),
        file_name: "demo.exe".to_owned(),
        download_url: "https://example.invalid/demo".to_owned(),
        file_sha256: "00".to_owned(),
        official_url: "https://example.invalid".to_owned(),
        latest_version_url: "https://example.invalid/latest".to_owned(),
        ..ToolDefinition::default()
    };
    let json = serde_json::json!({ "tools": [catalog] }).to_string();
    assert!(load_catalog(&json).is_ok());
    catalog.id = "DEMO".to_owned();
    let duplicate = serde_json::json!({ "tools": [
        { "id": "demo", "displayName": "Demo", "version": "1", "fileName": "a", "downloadUrl": "https://x", "fileSha256": "00", "officialUrl": "https://x", "latestVersionUrl": "https://x" },
        { "id": "DEMO", "displayName": "Demo", "version": "1", "fileName": "a", "downloadUrl": "https://x", "fileSha256": "00", "officialUrl": "https://x", "latestVersionUrl": "https://x" }
    ] })
    .to_string();
    assert_eq!(load_catalog(&duplicate).unwrap_err().1, "外部工具清单含重复 ID。");
}

#[test]
fn catalog_load_is_case_insensitive_and_reports_errors() {
    let text = r#"{
        "TOOLS": [{
            "ID": "Demo", "DisplayName": "演示", "Kind": "file", "Version": "2.0",
            "FileName": "demo.bin", "DownloadUrl": "https://example.invalid/d",
            "FileSha256": "abc", "OfficialUrl": "https://example.invalid",
            "LatestVersionUrl": "https://example.invalid/latest",
            "AlternateFileNames": ["ALT.bin", ""],
            "CompanionFiles": [{"FileName": "extra.dll", "EntryPath": "lib/extra.dll", "FileSha256": "def"}]
        }]
    }"#;
    let response = call("tools.catalog.load", json!({ "text": text }));
    assert_eq!(response["status"], "ok");
    let tool = &response["catalog"]["tools"][0];
    assert_eq!(tool["id"], "Demo");
    assert_eq!(tool["alternateFileNames"][0], "ALT.bin");
    assert_eq!(tool["companionFiles"][0]["entryPath"], "lib/extra.dll");

    for (text, code, message) in [
        ("not json", "json", None),
        ("null", "invalidData", Some("外部工具清单为空。")),
        ("{\"tools\":[]}", "invalidData", Some("外部工具清单有字段缺失。")),
        (
            r#"{"tools":[{"id":"a","displayName":"A","version":"1","fileName":"a","downloadUrl":"https://x","fileSha256":"00","officialUrl":"https://x"}]}"#,
            "invalidData",
            Some("外部工具清单有字段缺失。"),
        ),
    ] {
        let response = call("tools.catalog.load", json!({ "text": text }));
        assert_eq!(response["status"], "error", "{text}");
        assert_eq!(response["code"], code, "{text}");
        if let Some(message) = message {
            assert_eq!(response["message"], message, "{text}");
        }
    }
}

#[test]
fn catalog_get_matches_id_case_insensitively() {
    let tool = demo_tool("Parse-Video", "executable");
    let response = call("tools.catalog.get", json!({ "tools": [tool_json(&tool)], "id": "parse-video" }));
    assert_eq!(response["status"], "ok");
    assert_eq!(response["tool"]["id"], "Parse-Video");
    let missing = call("tools.catalog.get", json!({ "tools": [tool_json(&tool)], "id": "absent" }));
    assert_eq!(missing["status"], "error");
    assert_eq!(missing["code"], "keyNotFound");
    assert_eq!(missing["message"], "工具清单中没有 absent。");
}

#[test]
fn cache_find_checks_root_then_version_directory_and_alternate_names() {
    let temp = TempDir::new("cache");
    let mut tool = demo_tool("orientation-model", "model");
    tool.version = "2.0".to_owned();
    tool.file_name = "model.onnx".to_owned();
    tool.alternate_file_names = vec!["legacy.onnx".to_owned(), "  ".to_owned()];
    let version_dir = temp.path().join("orientation-model").join("2.0");
    let legacy = version_dir.join("legacy.onnx");
    write_file(&legacy, b"model");
    let response = call(
        "tools.cache.find",
        json!({ "tool": tool_json(&tool), "cacheDirectory": temp.path() }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(Path::new(response["path"].as_str().unwrap()), legacy.as_path());

    let root_model = temp.path().join("model.onnx");
    write_file(&root_model, b"root");
    let response = call(
        "tools.cache.find",
        json!({ "tool": tool_json(&tool), "cacheDirectory": temp.path() }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), root_model.as_path());

    let missing = call(
        "tools.cache.find",
        json!({ "tool": tool_json(&demo_tool("missing", "file")), "cacheDirectory": temp.path() }),
    );
    assert_eq!(missing["status"], "ok");
    assert!(missing["path"].is_null());
    let whitespace = call(
        "tools.cache.find",
        json!({ "tool": tool_json(&tool), "cacheDirectory": "   " }),
    );
    assert!(whitespace["path"].is_null());
}

#[test]
fn local_and_folder_scan_respect_depth_and_missing_directory_errors() {
    let temp = TempDir::new("local");
    let mut ffmpeg = demo_tool("ffmpeg", "range-entry");
    ffmpeg.file_name = "ffmpeg.exe".to_owned();
    let mut ffprobe = demo_tool("ffprobe", "range-entry");
    ffprobe.file_name = "ffprobe.exe".to_owned();
    let mut model = demo_tool("orientation-model", "model");
    model.file_name = "orientation.onnx".to_owned();
    let tools = vec![tool_json(&ffmpeg), tool_json(&ffprobe), tool_json(&model)];

    let deep = temp.path().join("one").join("two");
    let ffmpeg_path = deep.join("ffmpeg.exe");
    write_file(&ffmpeg_path, b"ffmpeg");
    let too_deep = temp.path().join("a").join("b").join("c").join("orientation.onnx");
    write_file(&too_deep, b"model");
    let ffprobe_path = temp.path().join("ffprobe.exe");
    write_file(&ffprobe_path, b"ffprobe");

    let response = call("tools.locate.local", json!({ "folder": temp.path(), "tools": tools }));
    assert_eq!(response["status"], "ok");
    assert_eq!(Path::new(response["paths"]["ffmpeg"].as_str().unwrap()), ffmpeg_path.as_path());
    assert_eq!(Path::new(response["paths"]["ffprobe"].as_str().unwrap()), ffprobe_path.as_path());
    assert!(response["paths"]["model"].is_null());

    let missing = call("tools.locate.local", json!({ "folder": temp.path().join("absent"), "tools": tools }));
    assert_eq!(missing["code"], "directoryNotFound");
    assert_eq!(missing["message"], "所选工具目录不存在。");

    let okay = call(
        "tools.locate.folder",
        json!({ "id": "FFMPEG", "folder": temp.path(), "maxDepth": 2, "tools": tools }),
    );
    assert_eq!(Path::new(okay["path"].as_str().unwrap()), ffmpeg_path.as_path());
    let none = call(
        "tools.locate.folder",
        json!({ "id": "ffmpeg", "folder": temp.path(), "maxDepth": 0, "tools": tools }),
    );
    assert!(none["path"].is_null());
    let invalid = call(
        "tools.locate.folder",
        json!({ "id": "ffmpeg", "folder": temp.path(), "maxDepth": 3, "tools": tools }),
    );
    assert_eq!(invalid["code"], "argumentOutOfRange");
    assert_eq!(invalid["message"], "手动扫描最多向下两层。");
    assert_eq!(invalid["path"], "maxDepth");
}

#[test]
fn find_tool_uses_configured_fixed_path_common_dirs_and_loaded_runtime() {
    let temp = TempDir::new("find");
    let mut demo = demo_tool("demo", "file");
    demo.file_name = "demo.exe".to_owned();
    let tool = tool_json(&demo);
    let base = temp.path().join("base");
    fs::create_dir_all(&base).unwrap();
    let base = serde_json::to_value(base.to_string_lossy()).unwrap();

    let configured = temp.path().join("chosen").join("demo.exe");
    write_file(&configured, b"x");
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool,
            "configuredPath": configured,
            "baseDirectory": base,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": null,
            "loadedRuntimeModule": null,
            "xamlModulePath": null
        }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), configured.as_path());

    let wrong_name = temp.path().join("chosen").join("other.exe");
    write_file(&wrong_name, b"x");
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool,
            "configuredPath": wrong_name,
            "baseDirectory": base,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": null
        }),
    );
    assert!(response["path"].is_null());

    let fixed_file = temp.path().join("base").join("tools").join("sub").join("demo.exe");
    write_file(&fixed_file, b"x");
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool,
            "baseDirectory": base,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": null
        }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), fixed_file.as_path());

    let temp2 = TempDir::new("path");
    let path_a = temp2.path().join("a");
    let path_b = temp2.path().join("b");
    fs::create_dir_all(&path_a).unwrap();
    let in_path = path_b.join("demo.exe");
    write_file(&in_path, b"x");
    let path_env = format!("\"{}\";;{}", path_a.display(), path_b.display());
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool,
            "baseDirectory": null,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": path_env
        }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), in_path.as_path());

    let mut mpv = demo_tool("mpv", "archive-files");
    mpv.file_name = "mpv.exe".to_owned();
    let mpv_path = temp2.path().join("mpvbin").join("mpv.exe");
    write_file(&mpv_path, b"x");
    let mpv_path_env = temp2.path().join("mpvbin").display().to_string();
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool_json(&mpv),
            "baseDirectory": null,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": mpv_path_env
        }),
    );
    assert!(response["path"].is_null());

    let mut onnx = demo_tool("onnx-runtime", "onnx-runtime");
    onnx.file_name = "onnxruntime.dll".to_owned();
    let sibling = temp2.path().join("runtime").join("onnxruntime.dll");
    write_file(&sibling, b"onnx");
    let xaml = temp2.path().join("runtime").join("Microsoft.UI.Xaml.dll");
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool_json(&onnx),
            "baseDirectory": null,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": null,
            "loadedRuntimeModule": null,
            "xamlModulePath": xaml
        }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), sibling.as_path());
    let loaded = temp2.path().join("loaded").join("onnxruntime.dll");
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool_json(&onnx),
            "baseDirectory": null,
            "dependencyCacheCandidates": [],
            "systemFolders": {},
            "pathEnv": null,
            "loadedRuntimeModule": loaded
        }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), loaded.as_path());

    let mut ffmpeg = demo_tool("ffmpeg", "range-entry");
    ffmpeg.file_name = "ffmpeg.exe".to_owned();
    let common = temp2.path().join("programs").join("FFmpeg").join("bin").join("ffmpeg.exe");
    write_file(&common, b"x");
    let response = call(
        "tools.locate.find",
        json!({
            "tool": tool_json(&ffmpeg),
            "baseDirectory": null,
            "dependencyCacheCandidates": [],
            "systemFolders": { "programFiles": temp2.path().join("programs") },
            "pathEnv": null
        }),
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), common.as_path());
}

#[test]
fn validate_missing_file_and_invalid_kind_return_exact_outcomes() {
    let temp = TempDir::new("validate-missing");
    let tool = demo_tool("demo", "model");
    let missing = temp.path().join("missing.bin");
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&tool), "path": missing }),
    );
    assert_eq!(response["status"], "error");
    assert_eq!(response["code"], "fileNotFound");
    assert_eq!(
        response["message"],
        format!("未找到 {} 文件，路径：{}", tool.display_name, missing.display())
    );
    assert_eq!(Path::new(response["path"].as_str().unwrap()), missing.as_path());

    let existing = temp.path().join("x.bin");
    write_file(&existing, b"x");
    let odd = demo_tool("odd", "mystery");
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&odd), "path": existing }),
    );
    assert_eq!(response["code"], "invalidData");
    assert_eq!(response["message"], "工具清单中的类型无效：mystery");
}

#[test]
fn validate_executable_version_and_failures() {
    let temp = TempDir::new("validate-exec");
    let cmd = Path::new(&std::env::var("SystemRoot").unwrap())
        .join("System32")
        .join("cmd.exe");
    let fake = temp.path().join("fake.exe");
    fs::copy(cmd, &fake).unwrap();

    let mut tool = demo_tool("demo", "executable");
    tool.version_arguments = "/c echo demo 4.5.6".to_owned();
    tool.version_prefix = "DEMO ".to_owned();
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&tool), "path": fake }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["statusKind"], "version");
    assert_eq!(response["version"], "demo 4.5.6");

    let mut failing = tool.clone();
    failing.version_arguments = "/c exit 7".to_owned();
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&failing), "path": fake }),
    );
    assert_eq!(response["code"], "invalidData");
    assert_eq!(
        response["message"],
        format!("所选 {} 未通过版本校验。", failing.display_name)
    );

    let mut no_prefix = tool.clone();
    no_prefix.version_prefix = "absent ".to_owned();
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&no_prefix), "path": fake }),
    );
    assert_eq!(response["code"], "invalidData");

    let text_file = temp.path().join("not-an-exe.exe");
    write_file(&text_file, b"not a PE");
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&tool), "path": text_file }),
    );
    assert_eq!(response["code"], "launchFailed");
    assert_eq!(
        response["message"],
        format!("无法启动 {}。", tool.display_name)
    );
}

#[test]
fn validate_executable_timeout_is_reported() {
    let temp = TempDir::new("validate-timeout");
    let cmd = Path::new(&std::env::var("SystemRoot").unwrap())
        .join("System32")
        .join("cmd.exe");
    let fake = temp.path().join("slow.exe");
    fs::copy(cmd, &fake).unwrap();
    let mut tool = demo_tool("slow", "executable");
    tool.version_arguments = "/c ping -n 8 127.0.0.1 > nul".to_owned();
    let response = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&tool), "path": fake }),
    );
    assert_eq!(response["code"], "timeout");
    assert_eq!(response["message"], format!("{} 版本检查超时。", tool.display_name));
}

#[test]
fn validate_probe_selection_and_finish_rules() {
    let temp = TempDir::new("validate-probes");
    let model_path = temp.path().join("model.onnx");
    let mut tool = demo_tool("orientation-model", "model");
    tool.file_sha256 = write_file(&model_path, b"model-bytes");
    let start = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&tool), "path": model_path }),
    );
    assert_eq!(start["status"], "ok");
    assert_eq!(start["statusKind"], "probe");
    assert_eq!(start["probeKind"], "model");
    let finish = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&tool), "probeKind": "model", "path": start["path"], "ok": true }),
    );
    assert_eq!(finish["status"], "ok");
    assert_eq!(finish["version"], "1.0");

    let other_path = temp.path().join("other.onnx");
    write_file(&other_path, b"different");
    let custom = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&tool), "probeKind": "model", "path": other_path, "ok": true }),
    );
    assert_eq!(custom["version"], "自选模型");

    let onnx = demo_tool("onnx-runtime", "onnx-runtime");
    let start = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&onnx), "path": model_path }),
    );
    assert_eq!(start["probeKind"], "onnxRuntime");
    let failed = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&onnx), "probeKind": "onnxRuntime", "path": model_path, "ok": false }),
    );
    assert_eq!(failed["code"], "invalidData");
    assert_eq!(
        failed["message"],
        format!("推理库缺少 OrtGetApiBase 接口，路径：{}", start["path"].as_str().unwrap())
    );
    let ok = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&onnx), "probeKind": "onnxRuntime", "path": model_path, "ok": true, "productVersion": "  1.24.4 " }),
    );
    assert_eq!(ok["version"], "  1.24.4 ");
    let fallback = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&onnx), "probeKind": "onnxRuntime", "path": model_path, "ok": true, "productVersion": "  " }),
    );
    assert_eq!(fallback["version"], "1.0");

    let mpv = demo_tool("mpv", "archive-files");
    let start = call(
        "tools.validate.start",
        json!({ "tool": tool_json(&mpv), "path": model_path }),
    );
    assert_eq!(start["probeKind"], "mpv");
    let failed = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&mpv), "probeKind": "mpv", "path": model_path, "ok": false, "error": "不兼容" }),
    );
    assert_eq!(failed["code"], "invalidData");
    assert_eq!(failed["message"], "不兼容");
    let ok = call(
        "tools.validate.finish",
        json!({ "tool": tool_json(&mpv), "probeKind": "mpv", "path": model_path, "ok": true }),
    );
    assert_eq!(ok["version"], "1.0");
}

#[test]
fn install_begin_reuses_cache_and_plans_package_and_range() {
    let temp = TempDir::new("begin");
    let cache = temp.path().join("cache");
    let mut tool = demo_tool("demo", "file");
    let cached = cache.join("demo.bin");
    tool.file_sha256 = write_file(&cached, b"cached");
    let response = call(
        "tools.install.begin",
        json!({ "tool": tool_json(&tool), "cacheDirectory": cache }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["action"], "reuse");
    assert_eq!(Path::new(response["path"].as_str().unwrap()), cached.as_path());

    let other_cache = temp.path().join("other-cache");
    let response = call(
        "tools.install.begin",
        json!({ "tool": tool_json(&tool), "cacheDirectory": other_cache }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["action"], "downloadPackage");
    let target_dir = other_cache.join("demo").join("1.0");
    let target = target_dir.join("demo.bin");
    assert_eq!(Path::new(response["targetDirectory"].as_str().unwrap()), target_dir.as_path());
    assert_eq!(Path::new(response["target"].as_str().unwrap()), target.as_path());
    assert!(response["stagedPackage"].as_str().unwrap().ends_with(".part"));
    assert_eq!(response["expectedPackageSha256"], tool.file_sha256);
    assert_eq!(response["maximumBytes"], 256 * 1024 * 1024);
    assert!(target_dir.is_dir());

    tool.package_sha256 = "packagehash".to_owned();
    let response = call(
        "tools.install.begin",
        json!({ "tool": tool_json(&tool), "cacheDirectory": temp.path().join("pkg") }),
    );
    assert_eq!(response["expectedPackageSha256"], "packagehash");

    tool.kind = "range-entry".to_owned();
    tool.byte_range_offset = 10;
    tool.byte_range_length = 99;
    tool.compression_method = 8;
    let response = call(
        "tools.install.begin",
        json!({ "tool": tool_json(&tool), "cacheDirectory": temp.path().join("rng") }),
    );
    assert_eq!(response["action"], "downloadRange");
    let range_target = response["target"].as_str().unwrap();
    let temporary = response["temporary"].as_str().unwrap();
    assert!(temporary.starts_with(&format!("{range_target}.")));
    assert!(temporary.ends_with(".part"));
    assert_eq!(response["offset"], 10);
    assert_eq!(response["length"], 99);
    assert_eq!(response["compressionMethod"], 8);
    assert_eq!(response["expectedSha256"], tool.file_sha256);

    for (offset, length, method) in [(-1, 10, 0), (0, 0, 0), (0, 256 * 1024 * 1024 + 1, 0), (0, 1, 7)] {
        tool.byte_range_offset = offset;
        tool.byte_range_length = length;
        tool.compression_method = method;
        let response = call(
            "tools.install.begin",
            json!({ "tool": tool_json(&tool), "cacheDirectory": temp.path().join("bad-range") }),
        );
        assert_eq!(response["code"], "invalidData");
        assert_eq!(response["message"], format!("{} 单文件下载范围无效。", tool.display_name));
    }

    let bad_cache = temp.path().join("bad-cache");
    write_file(&bad_cache, b"file blocks directory");
    let response = call(
        "tools.install.begin",
        json!({ "tool": tool_json(&demo_tool("demo", "file")), "cacheDirectory": bad_cache }),
    );
    assert_eq!(response["code"], "prepareDirectory");
    assert_eq!(Path::new(response["path"].as_str().unwrap()), bad_cache.join("demo").join("1.0").as_path());
    assert!(response["detail"].is_string());
}

#[test]
fn install_package_verifies_hash_moves_direct_files_and_plans_archives() {
    let temp = TempDir::new("package");
    let target_dir = temp.path().join("out");
    fs::create_dir_all(&target_dir).unwrap();
    let staged = temp.path().join("staged.part");
    let content_hash = write_file(&staged, b"payload");

    let mut tool = demo_tool("demo", "file");
    tool.file_sha256 = content_hash.clone();
    let target = target_dir.join("demo.bin");
    let response = call(
        "tools.install.package",
        json!({
            "tool": tool_json(&tool), "stagedPackage": staged,
            "targetDirectory": target_dir, "target": target
        }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["action"], "complete");
    assert_eq!(Path::new(response["path"].as_str().unwrap()), target.as_path());
    assert!(!staged.exists());
    assert_eq!(fs::read(&target).unwrap(), b"payload");

    let bad_staged = temp.path().join("bad.part");
    write_file(&bad_staged, b"wrong");
    let response = call(
        "tools.install.package",
        json!({
            "tool": tool_json(&tool), "stagedPackage": bad_staged,
            "targetDirectory": target_dir, "target": target
        }),
    );
    assert_eq!(response["status"], "error");
    assert_eq!(response["code"], "invalidData");
    assert_eq!(
        response["message"],
        format!("{} SHA-256 校验失败，未登记该文件。", tool.display_name)
    );

    let mut invalid_kind = demo_tool("odd", "mystery");
    invalid_kind.file_sha256 = content_hash.clone();
    let odd_staged = temp.path().join("odd.part");
    write_file(&odd_staged, b"payload");
    let response = call(
        "tools.install.package",
        json!({
            "tool": tool_json(&invalid_kind), "stagedPackage": odd_staged,
            "targetDirectory": target_dir, "target": target
        }),
    );
    assert_eq!(response["code"], "invalidData");
    assert_eq!(response["message"], "工具清单中的下载类型无效：mystery");

    let mut archived = demo_tool("parse-video", "executable");
    archived.file_sha256 = content_hash.clone();
    archived.entry_path = "bin/parse-video.exe".to_owned();
    archived.file_name = "parse-video.exe".to_owned();
    let zip_staged = temp.path().join("archive.zip");
    write_file(&zip_staged, b"payload");
    let response = call(
        "tools.install.package",
        json!({
            "tool": tool_json(&archived), "stagedPackage": zip_staged,
            "targetDirectory": target_dir, "target": target_dir.join("parse-video.exe")
        }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["action"], "extract");
    assert_eq!(response["archiveFormat"], "zip");
    assert_eq!(response["maximumBytes"], 256 * 1024 * 1024);
    assert_eq!(response["maximumArchiveDictionaryBytes"], 128 * 1024 * 1024);
    assert_eq!(response["entrySizeError"], "推理库文件大小异常。");
    let entry = &response["entries"][0];
    assert_eq!(entry["entryPath"], "bin/parse-video.exe");
    assert_eq!(entry["hashMessageName"], "parse-video.exe");
    assert_eq!(entry["missingMessage"], "演示 parse-video 包内缺少 bin/parse-video.exe。");
    let destination = target_dir.join("parse-video.exe");
    assert_eq!(Path::new(entry["destination"].as_str().unwrap()), destination.as_path());
    let temporary = entry["temporary"].as_str().unwrap();
    assert!(temporary.starts_with(&format!("{}.", destination.display())));
    assert!(temporary.ends_with(".part"));

    let mut seven = demo_tool("mpv", "archive-files");
    seven.display_name = "MPV 播放器".to_owned();
    seven.file_name = "mpv.exe".to_owned();
    seven.entry_path = "mpv.exe".to_owned();
    seven.file_sha256 = content_hash.clone();
    seven.download_url = "https://example.invalid/mpv.7z".to_owned();
    seven.companion_files = vec![ToolFileDefinition {
        file_name: "lib.dll".to_owned(),
        entry_path: "lib.dll".to_owned(),
        file_sha256: "companion".to_owned(),
    }];
    let seven_staged = temp.path().join("archive.part");
    write_file(&seven_staged, b"payload");
    let response = call(
        "tools.install.package",
        json!({
            "tool": tool_json(&seven), "stagedPackage": seven_staged,
            "targetDirectory": target_dir, "target": target_dir.join("mpv.exe")
        }),
    );
    assert_eq!(response["archiveFormat"], "sevenZip");
    let entries = response["entries"].as_array().unwrap();
    assert_eq!(entries.len(), 2);
    for entry in entries {
        assert_eq!(entry["hashMessageName"], "MPV 播放器");
        let destination = entry["destination"].as_str().unwrap();
        assert_eq!(entry["temporary"].as_str().unwrap(), format!("{destination}.part"));
    }
    assert_eq!(entries[1]["missingMessage"], "MPV 播放器 包内缺少 lib.dll。");
}

#[test]
fn install_commit_replaces_files_and_removes_temps_and_backups() {
    let temp = TempDir::new("commit-ok");
    let first_temp = temp.path().join("a.part");
    let second_temp = temp.path().join("b.part");
    let first_hash = write_file(&first_temp, b"new-a");
    let second_hash = write_file(&second_temp, b"new-b");
    let first_dest = temp.path().join("out").join("a.bin");
    let second_dest = temp.path().join("out").join("nested").join("b.bin");
    write_file(&first_dest, b"old-a");
    let response = call(
        "tools.install.commit",
        json!({ "entries": [
            { "temporary": first_temp, "destination": first_dest, "sha256": first_hash, "hashMessageName": "a.bin" },
            { "temporary": second_temp, "destination": second_dest, "sha256": second_hash, "hashMessageName": "b.bin" }
        ] }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(fs::read(&first_dest).unwrap(), b"new-a");
    assert_eq!(fs::read(&second_dest).unwrap(), b"new-b");
    assert!(!first_temp.exists());
    assert!(!second_temp.exists());
    let leftovers: Vec<_> = fs::read_dir(first_dest.parent().unwrap())
        .unwrap()
        .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
        .filter(|name| name.ends_with(".bak"))
        .collect();
    assert!(leftovers.is_empty());
}

#[test]
fn install_commit_hash_mismatch_cleans_temps_and_leaves_destinations() {
    let temp = TempDir::new("commit-mismatch");
    let first_temp = temp.path().join("a.part");
    let second_temp = temp.path().join("b.part");
    let first_hash = write_file(&first_temp, b"good");
    write_file(&second_temp, b"bad");
    let first_dest = temp.path().join("a.bin");
    let second_dest = temp.path().join("b.bin");
    write_file(&first_dest, b"old-a");
    let response = call(
        "tools.install.commit",
        json!({ "entries": [
            { "temporary": first_temp, "destination": first_dest, "sha256": first_hash, "hashMessageName": "a.bin" },
            { "temporary": second_temp, "destination": second_dest, "sha256": "expected", "hashMessageName": "b.bin" }
        ] }),
    );
    assert_eq!(response["code"], "invalidData");
    assert_eq!(response["message"], "b.bin SHA-256 校验失败，未登记该文件。");
    assert_eq!(fs::read(&first_dest).unwrap(), b"old-a");
    assert!(!second_dest.exists());
    assert!(!first_temp.exists());
    assert!(!second_temp.exists());
}

#[test]
fn install_commit_rolls_back_when_later_destination_fails() {
    let temp = TempDir::new("commit-rollback");
    let first_temp = temp.path().join("a.part");
    let second_temp = temp.path().join("b.part");
    let first_hash = write_file(&first_temp, b"new-a");
    let second_hash = write_file(&second_temp, b"new-b");
    let first_dest = temp.path().join("a.bin");
    write_file(&first_dest, b"old-a");
    let blocked_parent = temp.path().join("blocked");
    write_file(&blocked_parent, b"i am a file");
    let second_dest = blocked_parent.join("b.bin");
    let response = call(
        "tools.install.commit",
        json!({ "entries": [
            { "temporary": first_temp, "destination": first_dest, "sha256": first_hash, "hashMessageName": "a.bin" },
            { "temporary": second_temp, "destination": second_dest, "sha256": second_hash, "hashMessageName": "b.bin" }
        ] }),
    );
    assert_eq!(response["code"], "saveIo");
    assert_eq!(fs::read(&first_dest).unwrap(), b"old-a");
    assert!(!second_dest.exists());
    assert!(!first_temp.exists());
    assert!(!second_temp.exists());
    let backups: Vec<_> = fs::read_dir(temp.path())
        .unwrap()
        .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
        .filter(|name| name.ends_with(".bak"))
        .collect();
    assert!(backups.is_empty());
}

#[test]
fn install_cleanup_removes_files_quietly() {
    let temp = TempDir::new("cleanup");
    let one = temp.path().join("one.part");
    let two = temp.path().join("two.part");
    write_file(&one, b"1");
    write_file(&two, b"2");
    let missing = temp.path().join("missing.part");
    let response = call(
        "tools.install.cleanup",
        json!({ "files": [one, two, missing] }),
    );
    assert_eq!(response["status"], "ok");
    assert!(!one.exists());
    assert!(!two.exists());
}

#[test]
fn install_cancellation_propagates_and_cleans_temporaries() {
    extern "C" fn cancelled(_context: *mut c_void) -> i32 {
        1
    }
    let cancel = Cancellation {
        callback: Some(cancelled),
        progress: None,
        context: 0,
    };
    let temp = TempDir::new("cancel");
    let temporary = temp.path().join("a.part");
    let hash = write_file(&temporary, b"payload");
    let destination = temp.path().join("a.bin");
    let payload = json!({ "entries": [
        { "temporary": temporary, "destination": destination, "sha256": hash, "hashMessageName": "a.bin" }
    ] });
    let result = OPERATIONS
        .iter()
        .find(|(name, _)| *name == "tools.install.commit")
        .unwrap()
        .1(payload, &[], &cancel);
    assert!(matches!(result, Err(ProcessingError::Cancelled)));
    assert!(!temporary.exists());
    assert!(!destination.exists());
}

#[test]
fn range_head_and_accept_enforce_https_length_and_exact_content_range() {
    let mut tool = demo_tool("ffmpeg", "range-entry");
    tool.byte_range_offset = 100;
    tool.byte_range_length = 50;
    let response = call(
        "tools.install.range-head",
        json!({ "tool": tool_json(&tool), "effectiveUrl": "https://example.invalid/file", "contentLength": 150 }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["total"], 150);

    for (url, length) in [
        ("http://example.invalid/file", Some(150)),
        ("https://example.invalid/file", None),
        ("https://example.invalid/file", Some(149)),
    ] {
        let response = call(
            "tools.install.range-head",
            json!({ "tool": tool_json(&tool), "effectiveUrl": url, "contentLength": length }),
        );
        assert_eq!(response["code"], "invalidData");
        assert_eq!(
            response["message"],
            format!("{} 官方下载源不支持此版本的单文件范围。", tool.display_name)
        );
    }

    let accepted = call(
        "tools.install.range-accept",
        json!({
            "tool": tool_json(&tool), "offset": 100, "length": 50, "total": 150,
            "statusCode": 206, "contentRangeFrom": 100, "contentRangeTo": 149, "contentRangeLength": 150
        }),
    );
    assert_eq!(accepted["status"], "ok");
    for (status, from, to, length) in [(200, 100, 149, 150), (206, 99, 149, 150), (206, 100, 148, 150), (206, 100, 149, 151)] {
        let response = call(
            "tools.install.range-accept",
            json!({
                "tool": tool_json(&tool), "offset": 100, "length": 50, "total": 150,
                "statusCode": status, "contentRangeFrom": from, "contentRangeTo": to, "contentRangeLength": length
            }),
        );
        assert_eq!(response["code"], "invalidData");
        assert_eq!(
            response["message"],
            format!("{} 下载源没有返回清单中的单文件范围。", tool.display_name)
        );
    }
}

#[test]
fn version_latest_handles_atom_feed_titles() {
    let mut tool = demo_tool("demo", "file");
    tool.latest_version_url = "https://example.invalid/releases.atom".to_owned();
    let xml = r#"<?xml version="1.0"?>
        <feed xmlns="http://www.w3.org/2005/Atom">
          <title>feed title</title>
          <entry><title>  v2.3.4 &amp; beta  </title></entry>
        </feed>"#;
    let response = call("tools.version.latest", json!({ "tool": tool_json(&tool), "text": xml }));
    assert_eq!(response["status"], "ok");
    assert_eq!(response["version"], "v2.3.4 & beta");

    let with_cdata = r#"<feed xmlns="http://www.w3.org/2005/Atom">
        <entry><title><![CDATA[3.0.0]]></title></entry></feed>"#;
    let response = call("tools.version.latest", json!({ "tool": tool_json(&tool), "text": with_cdata }));
    assert_eq!(response["version"], "3.0.0");

    for (text, code, message) in [
        ("<feed xmlns=\"http://www.w3.org/2005/Atom\"></feed>", "invalidData", Some("Atom 订阅未返回可读的最新版本条目。")),
        ("<feed><entry>", "xml", None),
    ] {
        let response = call("tools.version.latest", json!({ "tool": tool_json(&tool), "text": text }));
        assert_eq!(response["code"], code);
        if let Some(message) = message {
            assert_eq!(response["message"], message);
        }
    }
}

#[test]
fn version_latest_handles_nuget_and_github_payloads() {
    let mut nuget = demo_tool("demo", "file");
    nuget.latest_version_url = "https://api.nuget.org/v3-flatcontainer/demo/index.json".to_owned();
    let response = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&nuget), "text": r#"{"versions":["1.0.0","bad","2.1.0.0","3.0"]}"# }),
    );
    assert_eq!(response["status"], "ok");
    assert_eq!(response["version"], "3.0");

    let none = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&nuget), "text": r#"{"versions":["bad",null,"1"]}"# }),
    );
    assert_eq!(none["code"], "invalidData");
    assert_eq!(none["message"], "NuGet 没有返回可读的稳定版本号。");
    let missing = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&nuget), "text": "{}" }),
    );
    assert_eq!(missing["code"], "keyNotFound");

    let mut github = demo_tool("demo", "file");
    github.latest_version_url = "https://api.github.com/repos/example/demo/releases/latest".to_owned();
    let response = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&github), "text": r#"{"tag_name":"v1.24.4"}"# }),
    );
    assert_eq!(response["version"], "1.24.4");
    let null_tag = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&github), "text": r#"{"tag_name":null}"# }),
    );
    assert_eq!(null_tag["code"], "invalidData");
    assert_eq!(null_tag["message"], "发布页没有返回可读的稳定版本号。");
    let malformed = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&github), "text": "not-json" }),
    );
    assert_eq!(malformed["code"], "json");
    let non_object = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&github), "text": "[]" }),
    );
    assert_eq!(non_object["code"], "invalidOperation");
    let missing = call(
        "tools.version.latest",
        json!({ "tool": tool_json(&github), "text": "{}" }),
    );
    assert_eq!(missing["code"], "keyNotFound");
}
