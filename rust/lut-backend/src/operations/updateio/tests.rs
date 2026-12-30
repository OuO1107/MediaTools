use super::*;
use serde_json::json;
use std::fs;
use std::path::PathBuf;

fn cancel() -> Cancellation {
    Cancellation::default()
}

fn ok(handler: Handler, payload: Value) -> Value {
    handler(payload, &[], &cancel()).unwrap()
}

fn temp_dir(label: &str) -> PathBuf {
    let path = std::env::temp_dir().join(format!(
        "mediatools-updateio-{}-{label}",
        std::process::id()
    ));
    let _ = fs::remove_dir_all(&path);
    fs::create_dir_all(&path).unwrap();
    path
}

fn path_text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

#[test]
fn exposes_all_private_operations() {
    assert_eq!(OPERATIONS.len(), 32);
    assert!(OPERATIONS
        .iter()
        .all(|(name, _)| name.starts_with("updates.io.")));
}

#[test]
fn version_and_candidate_error_copy_comes_from_backend() {
    let version = ok(
        execute_version_error,
        json!({"paramName": "version"}),
    );
    assert_eq!(version["message"], "当前程序集版本不是有效 SemVer。");
    assert_eq!(version["paramName"], "version");
    let candidate = ok(
        execute_source_candidate_error,
        json!({"version": "v1.2"}),
    );
    assert_eq!(candidate["message"], "Atom 候选版本无效：v1.2");
}

#[test]
fn semver_and_guid_validation_matches_service_rules() {
    for valid in ["1.2.3", "v1.2.3", "1.2.3-rc.1+001"] {
        assert!(is_valid_semver(valid), "{valid}");
    }
    for invalid in ["1.2", "01.2.3", "1.2.3-01", "1.2.3-a..b", "V1.2.3"] {
        assert!(!is_valid_semver(invalid), "{invalid}");
    }
    assert!(is_guid_n("0123456789abcdefABCDEF0123456789"));
    assert!(!is_guid_n("0123456789abcdefABCDEF012345678"));
    assert!(!is_guid_n("0123456789abcdefABCDEF012345678g"));
}

#[test]
fn cache_cleanup_selects_only_valid_version_directories() {
    let result = ok(
        execute_cache_cleanup_versions,
        json!({
            "versions": [
                {"name": "1.2.3", "reparsePoint": false},
                {"name": "1.2", "reparsePoint": false},
                {"name": "1.2.4", "reparsePoint": true},
                {"name": "v2.0.0-rc.1", "reparsePoint": false}
            ]
        }),
    );
    assert_eq!(result["eligibleIndexes"], json!([0, 3]));
}

#[test]
fn cache_cleanup_plans_old_unlocked_looking_runs_with_retention() {
    let now = 200 * TICKS_PER_DAY;
    let root = r"C:\cache";
    let result = ok(
        execute_cache_cleanup_runs,
        json!({
            "cacheRoot": root,
            "nowUtcTicks": now,
            "versionName": "1.2.3",
            "runs": [
                {"name": "0123456789abcdef0123456789abcdef", "lastWriteUtcTicks": now - 15 * TICKS_PER_DAY, "reparsePoint": false, "fullPath": r"C:\cache\1.2.3\0123456789abcdef0123456789abcdef"},
                {"name": "1123456789abcdef0123456789abcdef", "lastWriteUtcTicks": now - 13 * TICKS_PER_DAY, "reparsePoint": false, "fullPath": r"C:\cache\1.2.3\1123456789abcdef0123456789abcdef"},
                {"name": "not-a-guid", "lastWriteUtcTicks": now - 15 * TICKS_PER_DAY, "reparsePoint": false, "fullPath": r"C:\cache\1.2.3\not-a-guid"},
                {"name": "2123456789abcdef0123456789abcdef", "lastWriteUtcTicks": now - 15 * TICKS_PER_DAY, "reparsePoint": true, "fullPath": r"C:\cache\1.2.3\2123456789abcdef0123456789abcdef"},
                {"name": "3123456789abcdef0123456789abcdef", "lastWriteUtcTicks": now - 15 * TICKS_PER_DAY, "reparsePoint": false, "fullPath": r"D:\outside\3123456789abcdef0123456789abcdef"}
            ]
        }),
    );
    assert_eq!(result["targets"].as_array().unwrap().len(), 1);
    assert_eq!(
        result["targets"][0]["directory"],
        r"C:\cache\1.2.3\0123456789abcdef0123456789abcdef"
    );
    assert_eq!(
        result["targets"][0]["lockPath"],
        r"C:\cache\1.2.3\0123456789abcdef0123456789abcdef\.active.lock"
    );
    let invalid_version = ok(
        execute_cache_cleanup_runs,
        json!({
            "cacheRoot": root,
            "nowUtcTicks": now,
            "versionName": "1.2",
            "runs": [{"name": "0123456789abcdef0123456789abcdef", "lastWriteUtcTicks": 0, "reparsePoint": false, "fullPath": r"C:\cache\1.2\0123456789abcdef0123456789abcdef"}]
        }),
    );
    assert!(invalid_version["targets"].as_array().unwrap().is_empty());
}

#[test]
fn cache_cleanup_check_and_failure_messages() {
    let inside = ok(
        execute_cache_clean_check,
        json!({"root": r"C:\Cache", "directory": r"c:\cache\1.2.3\run"}),
    );
    assert_eq!(inside["valid"], true);
    let outside = ok(
        execute_cache_clean_check,
        json!({"root": r"C:\cache", "directory": r"C:\cache-other\run"}),
    );
    assert_eq!(outside["valid"], false);
    assert_eq!(outside["message"], CACHE_OUTSIDE);
    let failure = ok(execute_cache_clean_failure, json!({}));
    assert_eq!(failure["message"], TRY_CLEAN_FAILURE);
}

#[test]
fn cache_run_layout_builds_named_paths() {
    let result = ok(
        execute_cache_run_layout,
        json!({"cacheRoot": r"C:\cache", "version": "1.2.3", "runId": "abc"}),
    );
    assert_eq!(result["workingDirectory"], r"C:\cache\1.2.3\abc");
    assert_eq!(result["lockPath"], r"C:\cache\1.2.3\abc\.active.lock");
    assert_eq!(result["checksumPath"], r"C:\cache\1.2.3\abc\checksums.txt");
    assert_eq!(result["packagePath"], r"C:\cache\1.2.3\abc\package.zip");
    let staged = ok(
        execute_stage_directory,
        json!({"workingDirectory": r"C:\cache\1.2.3\abc"}),
    );
    assert_eq!(staged["stageDirectory"], r"C:\cache\1.2.3\abc\staged");
}

#[test]
fn stage_count_checks_limit_before_entries_are_inspected() {
    let allowed = ok(execute_stage_count, json!({"count": 20_000}));
    assert_eq!(allowed["error"], "");
    let rejected = ok(execute_stage_count, json!({"count": 20_001}));
    assert_eq!(rejected["error"], COUNT_ERROR);
}

#[test]
fn stage_plan_accepts_safe_files_and_directories_in_order() {
    let result = ok(
        execute_stage_plan,
        json!({
            "stageDirectory": r"C:\work\staged",
            "entries": [
                {"relative": "bin", "length": 0, "externalAttributes": 16, "targetPath": r"C:\work\staged\bin", "directoryEntry": true},
                {"relative": r"bin\a.dll", "length": 10, "externalAttributes": 0, "targetPath": r"C:\work\staged\bin\a.dll", "directoryEntry": false}
            ]
        }),
    );
    assert_eq!(result["error"], "");
    assert_eq!(result["errorBeforeLoop"], false);
    assert_eq!(result["items"].as_array().unwrap().len(), 2);
    assert_eq!(result["items"][0]["createDirectory"], true);
    assert_eq!(result["items"][1]["targetPath"], r"C:\work\staged\bin\a.dll");
}

#[test]
fn stage_plan_rejects_unsafe_paths_links_and_duplicates() {
    let stage = r"C:\work\staged";
    let cases = [
        json!({"relative": r"..\evil", "length": 1, "externalAttributes": 0, "targetPath": r"C:\work\evil", "directoryEntry": false}),
        json!({"relative": r"\absolute", "length": 1, "externalAttributes": 0, "targetPath": r"C:\work\staged\absolute", "directoryEntry": false}),
        json!({"relative": "C:drive", "length": 1, "externalAttributes": 0, "targetPath": r"C:\work\staged\C:drive", "directoryEntry": false}),
        json!({"relative": "link", "length": 1, "externalAttributes": unchecked_link(), "targetPath": r"C:\work\staged\link", "directoryEntry": false}),
    ];
    for entry in cases {
        let result = ok(
            execute_stage_plan,
            json!({"stageDirectory": stage, "entries": [entry]}),
        );
        assert_eq!(result["error"], PATH_ERROR);
    }
    let duplicate = ok(
        execute_stage_plan,
        json!({
            "stageDirectory": stage,
            "entries": [
                {"relative": "A.dll", "length": 1, "externalAttributes": 0, "targetPath": r"C:\work\staged\A.dll", "directoryEntry": false},
                {"relative": "a.dll", "length": 1, "externalAttributes": 0, "targetPath": r"C:\work\staged\a.dll", "directoryEntry": false}
            ]
        }),
    );
    assert_eq!(duplicate["error"], PATH_ERROR);
    assert_eq!(duplicate["items"].as_array().unwrap().len(), 1);
}

fn unchecked_link() -> i32 {
    ((0xA000_i32) << 16) | 0x1FF
}

#[test]
fn stage_plan_enforces_entry_count_and_expanded_size_boundaries() {
    let entry = json!({"relative": "a", "length": 0, "externalAttributes": 0, "targetPath": r"C:\work\staged\a", "directoryEntry": false});
    let too_many = ok(
        execute_stage_plan,
        json!({"stageDirectory": r"C:\work\staged", "entries": vec![entry.clone(); 20_001]}),
    );
    assert_eq!(too_many["error"], COUNT_ERROR);
    assert_eq!(too_many["errorBeforeLoop"], true);
    assert!(too_many["items"].as_array().unwrap().is_empty());
    let exact_count = ok(
        execute_stage_plan,
        json!({"stageDirectory": r"C:\work\staged", "entries": vec![entry; 20_000]}),
    );
    assert_eq!(exact_count["error"], PATH_ERROR);
    assert_eq!(exact_count["errorBeforeLoop"], false);
    let exact_size = ok(
        execute_stage_plan,
        json!({
            "stageDirectory": r"C:\work\staged",
            "entries": [
                {"relative": "a", "length": 4 * 1024 * 1024 * 1024_i64, "externalAttributes": 0, "targetPath": r"C:\work\staged\a", "directoryEntry": false},
                {"relative": "b", "length": 4 * 1024 * 1024 * 1024_i64, "externalAttributes": 0, "targetPath": r"C:\work\staged\b", "directoryEntry": false}
            ]
        }),
    );
    assert_eq!(exact_size["error"], "");
    let over = ok(
        execute_stage_plan,
        json!({
            "stageDirectory": r"C:\work\staged",
            "entries": [
                {"relative": "a", "length": 4 * 1024 * 1024 * 1024_i64, "externalAttributes": 0, "targetPath": r"C:\work\staged\a", "directoryEntry": false},
                {"relative": "b", "length": 4 * 1024 * 1024 * 1024_i64 + 1, "externalAttributes": 0, "targetPath": r"C:\work\staged\b", "directoryEntry": false}
            ]
        }),
    );
    assert_eq!(over["error"], SIZE_ERROR);
    assert_eq!(over["items"].as_array().unwrap().len(), 1);
}

#[test]
fn stage_verify_requires_all_runtime_files() {
    let root = temp_dir("stage-verify");
    let missing = ok(
        execute_stage_verify,
        json!({"stageDirectory": path_text(&root)}),
    );
    assert_eq!(missing["ok"], false);
    assert_eq!(missing["message"], MISSING_FILES);
    for file in REQUIRED_STAGE_FILES {
        fs::write(root.join(file), b"x").unwrap();
    }
    let present = ok(
        execute_stage_verify,
        json!({"stageDirectory": path_text(&root)}),
    );
    assert_eq!(present["ok"], true);
    assert_eq!(present["message"], "");
    let _ = fs::remove_dir_all(&root);
}

#[test]
fn launch_plan_checks_paths_and_builds_plan_and_arguments() {
    let root = temp_dir("launch");
    let stage = root.join("work").join("staged");
    let work = root.join("work");
    let install = root.join("app");
    let script = root.join("Install-Update.ps1");
    let program_files = root.join("pf");
    let windows = root.join("win");
    fs::create_dir_all(&stage).unwrap();
    fs::create_dir_all(&install).unwrap();
    fs::write(&script, b"# script").unwrap();
    let modern = program_files.join("PowerShell").join("7").join("pwsh.exe");
    fs::create_dir_all(modern.parent().unwrap()).unwrap();
    fs::write(&modern, b"").unwrap();
    let payload = |stage: &Path, work: &Path, install: &Path, script: &Path| {
        json!({
            "stageDirectory": path_text(stage),
            "workingDirectory": path_text(work),
            "applicationDirectory": path_text(install),
            "scriptPath": path_text(script),
            "programFilesDirectory": path_text(&program_files),
            "windowsDirectory": path_text(&windows),
            "processId": 4242_u32,
            "processStartUtcTicks": "638000000000000000"
        })
    };
    let result = ok(
        execute_launch_plan,
        payload(&stage, &work, &install, &script),
    );
    assert_eq!(result["ok"], true);
    assert_eq!(result["workingDirectory"], path_text(&work));
    assert_eq!(result["helperPath"], path_text(&work.join("Install-Update.ps1")));
    assert_eq!(result["planPath"], path_text(&work.join("install-plan.json")));
    assert_eq!(result["powershellPath"], path_text(&modern));
    let plan_json: Value = serde_json::from_str(result["planJson"].as_str().unwrap()).unwrap();
    assert_eq!(plan_json["ProcessId"], 4242);
    assert_eq!(plan_json["ProcessStartUtcTicks"], "638000000000000000");
    assert_eq!(plan_json["InstallDirectory"], path_text(&install));
    assert_eq!(plan_json["WorkingDirectory"], path_text(&work));
    assert_eq!(plan_json["StageDirectory"], path_text(&stage));
    assert_eq!(plan_json["Executable"], "MediaTools.WinUI.exe");
    let raw_plan = result["planJson"].as_str().unwrap();
    let expected_prefix = "{\"ProcessId\":4242,\"ProcessStartUtcTicks\":\"638000000000000000\",\"InstallDirectory\":";
    assert!(raw_plan.starts_with(expected_prefix), "{raw_plan}");
    let arguments = result["arguments"].as_array().unwrap();
    assert_eq!(arguments.len(), 10);
    assert_eq!(arguments[0], "-NoProfile");
    assert_eq!(arguments[7], result["helperPath"]);
    assert_eq!(arguments[9], result["planPath"]);

    let invalid_work = install.join("cache");
    for bad in [
        payload(&root.join("missing-stage"), &work, &install, &script),
        payload(&stage, &work, &install, &root.join("missing.ps1")),
        payload(&stage, &install, &install, &script),
        payload(&stage, &invalid_work, &install, &script),
    ] {
        let failure = ok(execute_launch_plan, bad);
        assert_eq!(failure["ok"], false);
        assert_eq!(failure["error"], LAUNCH_INVALID);
        assert_eq!(failure["startFailureMessage"], LAUNCH_START_FAILURE);
    }

    fs::remove_file(&modern).unwrap();
    let fallback = ok(
        execute_launch_plan,
        payload(&stage, &work, &install, &script),
    );
    assert_eq!(
        fallback["powershellPath"],
        path_text(&windows.join("System32").join("WindowsPowerShell").join("v1.0").join("powershell.exe"))
    );
    let _ = fs::remove_dir_all(&root);
}

#[test]
fn service_check_and_skip_messages() {
    assert_eq!(ok(execute_service_check_start, json!({}))["message"], CHECK_START);
    let available = ok(
        execute_service_check_finish,
        json!({
            "channel": "Stable",
            "decisionState": "Available",
            "decisionMessage": "新版本 v1.2.3 可用",
            "hasRelease": true,
            "releaseVersion": "1.2.3",
            "packageName": "MediaTools-1.2.3.zip"
        }),
    );
    assert_eq!(available["state"], "Available");
    assert_eq!(available["message"], "新版本 v1.2.3 可用");
    assert_eq!(
        available["logMessage"],
        "检查完成 channel=Stable state=Available release=v1.2.3 package=MediaTools-1.2.3.zip"
    );
    let skipped = ok(
        execute_service_check_finish,
        json!({
            "channel": "Prerelease",
            "decisionState": "UpToDate",
            "decisionMessage": "已是最新版本",
            "hasRelease": true,
            "releaseVersion": "1.2.3",
            "packageName": "MediaTools-1.2.3.zip"
        }),
    );
    assert_eq!(skipped["state"], "UpToDate");
    assert_eq!(
        skipped["logMessage"],
        "检查完成 channel=Prerelease state=UpToDate release=v1.2.3"
    );
    let none = ok(
        execute_service_check_finish,
        json!({
            "channel": "Stable",
            "decisionState": "UpToDate",
            "decisionMessage": "已是最新版本",
            "hasRelease": false,
            "releaseVersion": null,
            "packageName": null
        }),
    );
    assert_eq!(
        none["logMessage"],
        "检查完成 channel=Stable state=UpToDate release=<none>"
    );
    let cancelled = ok(
        execute_service_check_cancel,
        json!({"cancelRequested": true}),
    );
    assert_eq!(cancelled["message"], CHECK_CANCELLED);
    assert_eq!(cancelled["state"], "Error");
    assert_eq!(cancelled["logMessage"], "检查更新未完成：检查已取消");
    let timed_out = ok(
        execute_service_check_cancel,
        json!({"cancelRequested": false}),
    );
    assert_eq!(timed_out["message"], CHECK_TIMEOUT);
    let applied = ok(execute_service_mark_skipped, json!({"state": "Available"}));
    assert_eq!(applied["apply"], true);
    assert_eq!(applied["state"], "UpToDate");
    assert_eq!(applied["message"], SKIPPED_MESSAGE);
    let ignored = ok(execute_service_mark_skipped, json!({"state": "Error"}));
    assert_eq!(ignored["apply"], false);
    assert_eq!(ignored["state"], "Error");
}

#[test]
fn service_download_display_and_cancel() {
    let start = ok(
        execute_service_download_start,
        json!({"packageSize": 1234}),
    );
    assert_eq!(start, json!({"state": "Downloading", "message": DOWNLOAD_START, "total": 1234}));
    let progress = ok(
        execute_service_download_progress,
        json!({"version": "1.2.3", "total": 0, "packageSize": 1234}),
    );
    assert_eq!(
        progress,
        json!({"state": "Downloading", "message": "正在下载 v1.2.3", "total": 1234})
    );
    let progress = ok(
        execute_service_download_progress,
        json!({"version": "1.2.3", "total": 99, "packageSize": 1234}),
    );
    assert_eq!(progress["total"], 99);
    let verifying = ok(execute_service_download_verifying, json!({}));
    assert_eq!(verifying, json!({"message": VERIFYING, "bytesPerSecond": 0.0}));
    let ready = ok(
        execute_service_download_ready,
        json!({"version": "1.2.3", "packageName": "pkg.zip", "expectedHash": "abc"}),
    );
    assert_eq!(ready["state"], "ReadyToInstall");
    assert_eq!(ready["message"], "v1.2.3 已下载并校验通过 · SHA-256 一致");
    assert_eq!(
        ready["logMessage"],
        "更新包下载并校验通过 v1.2.3 package=pkg.zip sha256=abc"
    );
    let cancelled = ok(
        execute_service_download_cancel,
        json!({"cleanupFailed": false}),
    );
    assert_eq!(
        cancelled,
        json!({"state": "Available", "message": DOWNLOAD_CANCELLED, "logMessage": "下载已取消：已取消下载，可重新下载"})
    );
    let failed = ok(
        execute_service_download_cancel,
        json!({"cleanupFailed": true}),
    );
    assert_eq!(failed["state"], "Error");
    assert_eq!(failed["message"], TRY_CLEAN_FAILURE);
    assert_eq!(
        failed["logMessage"],
        format!("下载已取消：{TRY_CLEAN_FAILURE}")
    );
}

#[test]
fn service_error_description_preserves_type_priority_and_contexts() {
    let base = json!({
        "types": ["InvalidDataException", "IOException"],
        "message": "  bad data  ",
        "context": "check",
        "cleanupFailed": false
    });
    let described = ok(execute_service_error_describe, base.clone());
    assert_eq!(described["state"], "Error");
    assert_eq!(described["message"], "bad data");
    assert_eq!(described["logMessage"], "检查更新失败：bad data");

    let mut download = base.clone();
    download["context"] = json!("download");
    download["cleanupFailed"] = json!(true);
    let described = ok(execute_service_error_describe, download);
    assert_eq!(
        described["message"],
        format!("bad data {TRY_CLEAN_FAILURE}")
    );
    assert_eq!(
        described["logMessage"],
        format!("下载或校验失败：bad data {TRY_CLEAN_FAILURE}")
    );

    let mut install = base.clone();
    install["context"] = json!("install");
    install["cleanupFailed"] = json!(true);
    let described = ok(execute_service_error_describe, install);
    assert_eq!(
        described["message"],
        format!("bad data {INSTALL_CLEANUP_SUFFIX}")
    );

    let cases = [
        (json!({"types": ["TaskCanceledException", "OperationCanceledException"], "message": "x", "context": "check", "cleanupFailed": false}), "更新已取消或等待超时，请重试。"),
        (json!({"types": ["UnauthorizedAccessException"], "message": "denied", "context": "check", "cleanupFailed": false}), "更新缓存无法写入，请检查本地目录权限：denied"),
        (json!({"types": ["IOException"], "message": "disk", "context": "check", "cleanupFailed": false}), "更新文件读写失败，请检查磁盘空间后重试：disk"),
        (json!({"types": ["ApplicationException"], "message": "   ", "context": "check", "cleanupFailed": false}), "更新失败：ApplicationException"),
        (json!({"types": ["HttpRequestException"], "message": "404", "context": "check", "cleanupFailed": false}), "404"),
    ];
    for (payload, expected) in cases {
        assert_eq!(
            ok(execute_service_error_describe, payload)["message"],
            expected
        );
    }
}

#[test]
fn source_policy_plan_uri_and_status_rules() {
    let policy = ok(execute_source_policy, json!({}));
    assert_eq!(policy["deadlineMs"], 25_000);
    assert_eq!(policy["tooLargeMessage"], TOO_LARGE);

    let atom = ok(
        execute_source_request_plan,
        json!({"kind": "atom", "tag": null, "version": "2.0.0", "offset": 0, "etag": null, "etagWeak": false}),
    );
    assert_eq!(atom["url"], "https://github.com/OuO1107/MediaTools/releases.atom");
    assert_eq!(atom["accept"], ATOM_ACCEPT);
    assert_eq!(atom["limit"], MAX_ATOM_BYTES);
    assert_eq!(atom["userAgent"], "MediaTools/2.0.0");
    assert_eq!(atom["rangeFrom"], Value::Null);
    assert_eq!(atom["ifRange"], false);

    let page = ok(
        execute_source_request_plan,
        json!({"kind": "page", "tag": "v1.2.3-rc.1+中文", "version": "2.0.0", "offset": 0, "etag": null, "etagWeak": false}),
    );
    assert_eq!(
        page["url"],
        format!("{RELEASES_PAGE}/tag/v1.2.3-rc.1%2B%E4%B8%AD%E6%96%87")
    );
    assert_eq!(page["accept"], HTML_ACCEPT);
    assert_eq!(page["limit"], MAX_PAGE_BYTES);
    let assets = ok(
        execute_source_request_plan,
        json!({"kind": "assets", "tag": "v1.2.3", "version": "2.0.0", "offset": 0, "etag": null, "etagWeak": false}),
    );
    assert_eq!(assets["url"], format!("{RELEASES_PAGE}/expanded_assets/v1.2.3"));
    assert_eq!(assets["limit"], MAX_ASSET_LIST_BYTES);
    let asset = ok(
        execute_source_request_plan,
        json!({"kind": "asset", "tag": null, "version": "2.0.0", "offset": 5, "etag": "\"abc\"", "etagWeak": false}),
    );
    assert_eq!(asset["url"], "");
    assert_eq!(asset["accept"], ASSET_ACCEPT);
    assert_eq!(asset["rangeFrom"], 5);
    assert_eq!(asset["ifRange"], true);
    let weak = ok(
        execute_source_request_plan,
        json!({"kind": "asset", "tag": null, "version": "2.0.0", "offset": 5, "etag": "W/\"abc\"", "etagWeak": true}),
    );
    assert_eq!(weak["ifRange"], false);

    let uri_cases = [
        (json!({"kind": "request", "scheme": "http", "host": "github.com", "path": "/OuO1107/MediaTools/releases"}), false, "更新地址必须使用 HTTPS。"),
        (json!({"kind": "request", "scheme": "https", "host": "github.com", "path": "/Other/Repo/releases"}), false, "更新地址不属于 MediaTools 公开仓库。"),
        (json!({"kind": "request", "scheme": "https", "host": "github.com", "path": "/OuO1107/MediaTools/releases"}), true, ""),
        (json!({"kind": "request", "scheme": "https", "host": "release-assets.githubusercontent.com", "path": "/x"}), true, ""),
        (json!({"kind": "request", "scheme": "https", "host": "githubusercontent.com", "path": "/x"}), false, "更新下载地址不属于 GitHub 安全分发域。"),
        (json!({"kind": "request", "scheme": "https", "host": "evil.example", "path": "/x"}), false, "更新下载地址不属于 GitHub 安全分发域。"),
    ];
    for (payload, valid, message) in uri_cases {
        let result = ok(execute_source_uri_check, payload);
        assert_eq!(result["valid"], valid);
        assert_eq!(result["message"], message);
    }
    let asset_ok = ok(
        execute_source_uri_check,
        json!({"kind": "asset", "scheme": "https", "host": "github.com", "path": "/OuO1107/MediaTools/releases/download/v1/a.zip"}),
    );
    assert_eq!(asset_ok["valid"], true);
    for payload in [
        json!({"kind": "asset", "scheme": "http", "host": "github.com", "path": "/OuO1107/MediaTools/releases/download/v1/a.zip"}),
        json!({"kind": "asset", "scheme": "https", "host": "release-assets.githubusercontent.com", "path": "/OuO1107/MediaTools/releases/download/v1/a.zip"}),
        json!({"kind": "asset", "scheme": "https", "host": "github.com", "path": "/OuO1107/MediaTools/releases/tag/v1"}),
    ] {
        let result = ok(execute_source_uri_check, payload);
        assert_eq!(result["valid"], false);
        assert_eq!(result["message"], "更新资产地址无效。");
    }

    let status_cases = [
        (json!({"statusCode": 301, "hasLocation": true, "redirectIndex": 0}), "redirect", ""),
        (json!({"statusCode": 301, "hasLocation": true, "redirectIndex": 7}), "exhausted", TOO_MANY_REDIRECTS),
        (json!({"statusCode": 302, "hasLocation": false, "redirectIndex": 0}), "error", "GitHub 发布页请求失败（HTTP 302），请稍后重试。"),
        (json!({"statusCode": 200, "hasLocation": false, "redirectIndex": 0}), "success", ""),
        (json!({"statusCode": 404, "hasLocation": false, "redirectIndex": 0}), "error", "未找到 GitHub 发布页或发布版本（HTTP 404），请确认仓库已公开且已发布版本。"),
        (json!({"statusCode": 403, "hasLocation": false, "redirectIndex": 0}), "error", "GitHub 发布页请求被拒绝或限流（HTTP 403），请稍后重试。"),
        (json!({"statusCode": 429, "hasLocation": false, "redirectIndex": 0}), "error", "GitHub 发布页请求被拒绝或限流（HTTP 429），请稍后重试。"),
        (json!({"statusCode": 500, "hasLocation": false, "redirectIndex": 0}), "error", "GitHub 发布页请求失败（HTTP 500），请稍后重试。"),
    ];
    for (payload, action, message) in status_cases {
        let result = ok(execute_source_response_status, payload);
        assert_eq!(result["action"], action);
        assert_eq!(result["message"], message);
    }
}

#[test]
fn download_limits_resume_transfer_and_completion_boundaries() {
    let binary = ok(
        execute_download_limits,
        json!({"assetName": "pkg.zip", "assetSize": 0}),
    );
    assert_eq!(binary["limit"], MAX_BINARY_ASSET_BYTES);
    assert_eq!(binary["maximum"], MAX_BINARY_ASSET_BYTES);
    assert_eq!(binary["tooLargeMessage"], TOO_LARGE);
    let text = ok(
        execute_download_limits,
        json!({"assetName": "SHA256SUMS.TXT", "assetSize": 500}),
    );
    assert_eq!(text["limit"], MAX_TEXT_ASSET_BYTES);
    assert_eq!(text["maximum"], 500);
    let text_limit = ok(
        execute_download_limits,
        json!({"assetName": "a.txt", "assetSize": MAX_TEXT_ASSET_BYTES + 1}),
    );
    assert_eq!(text_limit["maximum"], MAX_TEXT_ASSET_BYTES);

    let range_ok = ok(
        execute_download_resume,
        json!({"offset": 5, "statusCode": 206, "contentRangeFrom": 5, "contentRangeLength": 26, "assetSize": 26}),
    );
    assert_eq!(range_ok["valid"], true);
    assert_eq!(range_ok["reset"], false);
    let range_bad = ok(
        execute_download_resume,
        json!({"offset": 5, "statusCode": 206, "contentRangeFrom": 4, "contentRangeLength": 26, "assetSize": 26}),
    );
    assert_eq!(range_bad["valid"], false);
    assert_eq!(range_bad["message"], RANGE_MISMATCH);
    let range_total = ok(
        execute_download_resume,
        json!({"offset": 5, "statusCode": 206, "contentRangeFrom": 5, "contentRangeLength": 27, "assetSize": 26}),
    );
    assert_eq!(range_total["valid"], false);
    let reset = ok(
        execute_download_resume,
        json!({"offset": 5, "statusCode": 200, "contentRangeFrom": null, "contentRangeLength": null, "assetSize": 26}),
    );
    assert_eq!(reset["valid"], true);
    assert_eq!(reset["reset"], true);

    let transfer = ok(
        execute_download_transfer,
        json!({"offset": 0, "contentRangeLength": null, "contentLength": 26, "maximum": 26, "assetSize": 27}),
    );
    assert_eq!(transfer["invalid"], false);
    assert_eq!(transfer["expected"], 26);
    assert_eq!(transfer["total"], 26);
    let no_lengths = ok(
        execute_download_transfer,
        json!({"offset": 0, "contentRangeLength": null, "contentLength": null, "maximum": 26, "assetSize": 27}),
    );
    assert_eq!(no_lengths["expected"], Value::Null);
    assert_eq!(no_lengths["total"], 27);
    for expected in [0_i64, 27] {
        let invalid = ok(
            execute_download_transfer,
            json!({"offset": 0, "contentRangeLength": null, "contentLength": expected, "maximum": 26, "assetSize": 27}),
        );
        assert_eq!(invalid["invalid"], true);
        assert_eq!(invalid["message"], SIZE_OUT_OF_RANGE);
    }
    let announced_bad = ok(
        execute_download_announced,
        json!({"contentLength": 27, "maximum": 26, "offset": 0}),
    );
    assert_eq!(announced_bad["exceeded"], true);
    assert_eq!(announced_bad["message"], TOO_LARGE);
    let announced_ok = ok(
        execute_download_announced,
        json!({"contentLength": 26, "maximum": 26, "offset": 5}),
    );
    assert_eq!(announced_ok["exceeded"], true);
    let announced_exact = ok(
        execute_download_announced,
        json!({"contentLength": 21, "maximum": 26, "offset": 5}),
    );
    assert_eq!(announced_exact["exceeded"], false);

    let complete = ok(
        execute_download_complete,
        json!({"fileLength": 26, "assetSize": 26, "expectedLength": 26}),
    );
    assert_eq!(complete["ok"], true);
    for payload in [
        json!({"fileLength": 25, "assetSize": 26, "expectedLength": null}),
        json!({"fileLength": 5, "assetSize": 0, "expectedLength": 26}),
    ] {
        let incomplete = ok(execute_download_complete, payload);
        assert_eq!(incomplete["ok"], false);
        assert_eq!(incomplete["message"], INCOMPLETE);
    }
}

#[test]
fn download_retry_and_kind_matrix() {
    for (attempt, cancelled, kind, retry, delay) in [
        (0, false, "io", true, Some(500)),
        (1, false, "httpNull", true, Some(1000)),
        (2, false, "io", false, None),
        (0, true, "io", false, None),
        (0, false, "invalidData", false, None),
        (0, false, "httpStatus", false, None),
        (0, false, "cancelled", false, None),
        (0, false, "other", false, None),
    ] {
        let result = ok(
            execute_download_retry,
            json!({"attempt": attempt, "cancelled": cancelled, "kind": kind}),
        );
        assert_eq!(result["retry"], retry, "{kind} attempt={attempt}");
        assert_eq!(result["delayMs"], json!(delay));
    }
}
