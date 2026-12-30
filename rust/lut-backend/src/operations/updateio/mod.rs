//! Private update installer/service policy operations used by the WinUI update layer.

use crate::{Cancellation, Handler, ProcessingError};
use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashSet;
use std::path::Path;
use std::sync::LazyLock;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("updates.io.version.error", execute_version_error),
    ("updates.io.cache.cleanup.versions", execute_cache_cleanup_versions),
    ("updates.io.cache.cleanup.runs", execute_cache_cleanup_runs),
    ("updates.io.cache.clean.check", execute_cache_clean_check),
    ("updates.io.cache.clean.failure", execute_cache_clean_failure),
    ("updates.io.cache.run.layout", execute_cache_run_layout),
    ("updates.io.stage.directory", execute_stage_directory),
    ("updates.io.stage.count", execute_stage_count),
    ("updates.io.stage.plan", execute_stage_plan),
    ("updates.io.stage.verify", execute_stage_verify),
    ("updates.io.launch.plan", execute_launch_plan),
    ("updates.io.service.check.start", execute_service_check_start),
    ("updates.io.service.check.finish", execute_service_check_finish),
    ("updates.io.service.check.cancel", execute_service_check_cancel),
    ("updates.io.service.mark_skipped", execute_service_mark_skipped),
    ("updates.io.service.download.start", execute_service_download_start),
    ("updates.io.service.download.progress", execute_service_download_progress),
    ("updates.io.service.download.verifying", execute_service_download_verifying),
    ("updates.io.service.download.ready", execute_service_download_ready),
    ("updates.io.service.download.cancel", execute_service_download_cancel),
    ("updates.io.service.error.describe", execute_service_error_describe),
    ("updates.io.source.policy", execute_source_policy),
    ("updates.io.source.candidate_error", execute_source_candidate_error),
    ("updates.io.source.request.plan", execute_source_request_plan),
    ("updates.io.source.uri.check", execute_source_uri_check),
    ("updates.io.source.response.status", execute_source_response_status),
    ("updates.io.download.limits", execute_download_limits),
    ("updates.io.download.resume", execute_download_resume),
    ("updates.io.download.transfer", execute_download_transfer),
    ("updates.io.download.announced", execute_download_announced),
    ("updates.io.download.complete", execute_download_complete),
    ("updates.io.download.retry", execute_download_retry),
];

const PATH_ERROR: &str = "更新包包含越界、链接或重复路径，已拒绝安装。";
const COUNT_ERROR: &str = "更新包文件数量超出限制。";
const SIZE_ERROR: &str = "更新包解压大小超出限制。";
const MISSING_FILES: &str = "更新包缺少完整的 WinUI 运行文件，已拒绝安装。";
const LAUNCH_INVALID: &str = "更新辅助文件缺失或缓存路径无效。";
const LAUNCH_START_FAILURE: &str = "无法启动隐藏更新辅助进程。";
const CACHE_OUTSIDE: &str = "缓存清理路径越界。";
const TRY_CLEAN_FAILURE: &str = "临时缓存未能清除，请检查目录权限后重试；安装已禁止。";
const INSTALL_CLEANUP_SUFFIX: &str = "临时缓存未能清除，请检查目录权限后重试。";
const CHECK_START: &str = "正在查询 GitHub 发布页…";
const CHECK_CANCELLED: &str = "检查已取消";
const CHECK_TIMEOUT: &str = "查询超时，请稍后重试";
const CHECK_WARN_PREFIX: &str = "检查更新未完成：";
const SKIPPED_MESSAGE: &str = "已跳过此版本，下次发布再提醒";
const DOWNLOAD_START: &str = "正在下载并校验更新";
const VERIFYING: &str = "正在校验 SHA-256…";
const DOWNLOAD_CANCELLED: &str = "已取消下载，可重新下载";
const DOWNLOAD_CANCEL_LOG_PREFIX: &str = "下载已取消：";
const TOO_LARGE: &str = "下载内容超出大小限制。";
const RANGE_MISMATCH: &str = "断点下载范围与更新包不一致。";
const SIZE_OUT_OF_RANGE: &str = "更新包大小超出支持范围。";
const INCOMPLETE: &str = "更新包传输未完成。";
const TOO_MANY_REDIRECTS: &str = "GitHub 发布页重定向次数过多，请稍后重试。";
const RELEASES_PAGE: &str = "https://github.com/OuO1107/MediaTools/releases";
const HTML_ACCEPT: &str = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
const ATOM_ACCEPT: &str = "application/atom+xml,application/xml;q=0.9,text/xml;q=0.8";
const ASSET_ACCEPT: &str = "application/octet-stream";
const MAX_PAGE_BYTES: i64 = 4 * 1024 * 1024;
const MAX_ATOM_BYTES: i64 = 2 * 1024 * 1024;
const MAX_ASSET_LIST_BYTES: i64 = 1024 * 1024;
const MAX_TEXT_ASSET_BYTES: i64 = 1024 * 1024;
const MAX_BINARY_ASSET_BYTES: i64 = 4 * 1024 * 1024 * 1024;
const MAX_STAGE_ENTRIES: usize = 20_000;
const MAX_EXPANDED_BYTES: i128 = 8_i128 * 1024 * 1024 * 1024;
const REQUIRED_STAGE_FILES: [&str; 4] = [
    "MediaTools.WinUI.exe",
    "MediaTools.WinUI.dll",
    "MediaTools.WinUI.deps.json",
    "MediaTools.WinUI.runtimeconfig.json",
];
const TICKS_PER_DAY: i64 = 86_400 * 10_000_000;
const CACHE_RETENTION_DAYS: i64 = 14;

static SEMVER_PATTERN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z",
    )
    .expect("semver pattern")
});

fn deserialize<T: for<'de> Deserialize<'de>>(payload: Value, operation: &str) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("{operation} 请求无效：{error}")))
}

fn is_valid_semver(text: &str) -> bool {
    if text.encode_utf16().count() > 256 {
        return false;
    }
    let Some(captures) = SEMVER_PATTERN.captures(text) else {
        return false;
    };
    if let Some(prerelease) = captures.get(4) {
        for identifier in prerelease.as_str().split('.') {
            if identifier.len() > 1
                && identifier.bytes().all(|byte| byte.is_ascii_digit())
                && identifier.starts_with('0')
            {
                return false;
            }
        }
    }
    true
}

fn is_guid_n(text: &str) -> bool {
    text.len() == 32 && text.bytes().all(|byte| byte.is_ascii_hexdigit())
}

fn ic_starts_with(value: &str, prefix: &str) -> bool {
    value.to_lowercase().starts_with(&prefix.to_lowercase())
}

fn ic_ends_with(value: &str, suffix: &str) -> bool {
    value.to_lowercase().ends_with(&suffix.to_lowercase())
}

fn ic_equals(left: &str, right: &str) -> bool {
    left.to_lowercase() == right.to_lowercase()
}

fn percent_encode(value: &str) -> String {
    let mut output = String::new();
    for byte in value.as_bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            output.push(*byte as char);
        } else {
            output.push_str(&format!("%{byte:02X}"));
        }
    }
    output
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VersionErrorRequest {
    param_name: Option<String>,
}

fn execute_version_error(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: VersionErrorRequest = deserialize(payload, "updates.io.version.error")?;
    Ok(json!({
        "message": "当前程序集版本不是有效 SemVer。",
        "paramName": request.param_name,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VersionDirEntry {
    name: String,
    reparse_point: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VersionsRequest {
    versions: Vec<VersionDirEntry>,
}

fn execute_cache_cleanup_versions(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: VersionsRequest = deserialize(payload, "updates.io.cache.cleanup.versions")?;
    let eligible_indexes: Vec<usize> = request
        .versions
        .iter()
        .enumerate()
        .filter(|(_, entry)| !entry.reparse_point && is_valid_semver(&entry.name))
        .map(|(index, _)| index)
        .collect();
    Ok(json!({ "eligibleIndexes": eligible_indexes }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RunEntry {
    name: String,
    last_write_utc_ticks: i64,
    reparse_point: bool,
    full_path: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RunsRequest {
    cache_root: String,
    now_utc_ticks: i64,
    version_name: String,
    runs: Vec<RunEntry>,
}

fn execute_cache_cleanup_runs(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: RunsRequest = deserialize(payload, "updates.io.cache.cleanup.runs")?;
    let cutoff = request
        .now_utc_ticks
        .saturating_sub(CACHE_RETENTION_DAYS.saturating_mul(TICKS_PER_DAY));
    let root_prefix = format!("{}\\", request.cache_root.trim_end_matches('\\'));
    let mut targets = Vec::new();
    if is_valid_semver(&request.version_name) {
        for run in &request.runs {
            if !is_guid_n(&run.name)
                || run.reparse_point
                || run.last_write_utc_ticks > cutoff
                || !ic_starts_with(&run.full_path, &root_prefix)
            {
                continue;
            }
            let lock_path = Path::new(&run.full_path)
                .join(".active.lock")
                .to_string_lossy()
                .into_owned();
            targets.push(json!({
                "directory": run.full_path,
                "lockPath": lock_path,
            }));
        }
    }
    Ok(json!({ "targets": targets }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CleanCheckRequest {
    root: String,
    directory: String,
}

fn execute_cache_clean_check(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CleanCheckRequest = deserialize(payload, "updates.io.cache.clean.check")?;
    let root_prefix = format!("{}\\", request.root.trim_end_matches('\\'));
    let valid = ic_starts_with(&request.directory, &root_prefix);
    let message = if valid { String::new() } else { CACHE_OUTSIDE.to_owned() };
    Ok(json!({ "valid": valid, "message": message }))
}

fn execute_cache_clean_failure(
    _payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    Ok(json!({ "message": TRY_CLEAN_FAILURE }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RunLayoutRequest {
    cache_root: String,
    version: String,
    run_id: String,
}

fn execute_cache_run_layout(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: RunLayoutRequest = deserialize(payload, "updates.io.cache.run.layout")?;
    let working = Path::new(&request.cache_root)
        .join(&request.version)
        .join(&request.run_id);
    let working_text = working.to_string_lossy().into_owned();
    let lock_path = working.join(".active.lock").to_string_lossy().into_owned();
    let checksum_path = working.join("checksums.txt").to_string_lossy().into_owned();
    let package_path = working.join("package.zip").to_string_lossy().into_owned();
    Ok(json!({
        "workingDirectory": working_text,
        "lockPath": lock_path,
        "checksumPath": checksum_path,
        "packagePath": package_path,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StageDirectoryRequest {
    working_directory: String,
}

fn execute_stage_directory(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: StageDirectoryRequest = deserialize(payload, "updates.io.stage.directory")?;
    let stage = Path::new(&request.working_directory)
        .join("staged")
        .to_string_lossy()
        .into_owned();
    Ok(json!({ "stageDirectory": stage }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StageCountRequest {
    count: usize,
}

fn execute_stage_count(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: StageCountRequest = deserialize(payload, "updates.io.stage.count")?;
    Ok(json!({
        "error": if request.count > MAX_STAGE_ENTRIES { COUNT_ERROR } else { "" },
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StageEntry {
    relative: String,
    length: i64,
    external_attributes: i32,
    target_path: String,
    directory_entry: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StagePlanRequest {
    stage_directory: String,
    entries: Vec<StageEntry>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct StagePlanItem {
    target_path: String,
    create_directory: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct StagePlanResponse {
    items: Vec<StagePlanItem>,
    error: String,
    error_before_loop: bool,
}

fn execute_stage_plan(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: StagePlanRequest = deserialize(payload, "updates.io.stage.plan")?;
    if request.entries.len() > MAX_STAGE_ENTRIES {
        return serde_json::to_value(StagePlanResponse {
            items: Vec::new(),
            error: COUNT_ERROR.to_owned(),
            error_before_loop: true,
        })
        .map_err(|error| ProcessingError::Failure(error.to_string()));
    }
    let stage_prefix = format!("{}\\", request.stage_directory);
    let mut items = Vec::new();
    let mut names: HashSet<String> = HashSet::new();
    let mut expanded: i128 = 0;
    let mut error = String::new();
    for entry in request.entries {
        let link = ((entry.external_attributes >> 16) & 0xF000) == 0xA000;
        let rooted = entry.relative.starts_with('\\');
        let colon = entry.relative.contains(':');
        let inside = ic_starts_with(&entry.target_path, &stage_prefix);
        if link || rooted || colon || !inside || !names.insert(entry.target_path.to_lowercase()) {
            error = PATH_ERROR.to_owned();
            break;
        }
        expanded += i128::from(entry.length);
        if expanded > MAX_EXPANDED_BYTES {
            error = SIZE_ERROR.to_owned();
            break;
        }
        items.push(StagePlanItem {
            target_path: entry.target_path,
            create_directory: entry.directory_entry,
        });
    }
    serde_json::to_value(StagePlanResponse {
        items,
        error,
        error_before_loop: false,
    })
    .map_err(|error| ProcessingError::Failure(error.to_string()))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StageVerifyRequest {
    stage_directory: String,
}

fn execute_stage_verify(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: StageVerifyRequest = deserialize(payload, "updates.io.stage.verify")?;
    let stage = Path::new(&request.stage_directory);
    for required in REQUIRED_STAGE_FILES {
        if !stage.join(required).is_file() {
            return Ok(json!({ "ok": false, "message": MISSING_FILES }));
        }
    }
    Ok(json!({ "ok": true, "message": "" }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LaunchPlanRequest {
    stage_directory: String,
    working_directory: String,
    application_directory: String,
    script_path: String,
    program_files_directory: String,
    windows_directory: String,
    process_id: u32,
    process_start_utc_ticks: String,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct InstallPlan<'a> {
    process_id: u32,
    process_start_utc_ticks: &'a str,
    install_directory: &'a str,
    working_directory: &'a str,
    stage_directory: &'a str,
    executable: &'static str,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LaunchPlanResponse {
    ok: bool,
    error: String,
    helper_path: String,
    plan_path: String,
    plan_json: String,
    powershell_path: String,
    arguments: Vec<String>,
    working_directory: String,
    start_failure_message: String,
}

fn launch_failure(error: &str) -> LaunchPlanResponse {
    LaunchPlanResponse {
        ok: false,
        error: error.to_owned(),
        helper_path: String::new(),
        plan_path: String::new(),
        plan_json: String::new(),
        powershell_path: String::new(),
        arguments: Vec::new(),
        working_directory: String::new(),
        start_failure_message: LAUNCH_START_FAILURE.to_owned(),
    }
}

fn execute_launch_plan(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: LaunchPlanRequest = deserialize(payload, "updates.io.launch.plan")?;
    let install = request.application_directory.trim_end_matches('\\');
    let work = request.working_directory.trim_end_matches('\\');
    let install_prefix = format!("{install}\\");
    if !Path::new(&request.script_path).is_file()
        || !Path::new(&request.stage_directory).is_dir()
        || ic_equals(install, work)
        || ic_starts_with(work, &install_prefix)
    {
        return serde_json::to_value(launch_failure(LAUNCH_INVALID))
            .map_err(|error| ProcessingError::Failure(error.to_string()));
    }
    let helper = Path::new(work).join("Install-Update.ps1");
    let plan_path = Path::new(work).join("install-plan.json");
    let plan = InstallPlan {
        process_id: request.process_id,
        process_start_utc_ticks: &request.process_start_utc_ticks,
        install_directory: install,
        working_directory: work,
        stage_directory: &request.stage_directory,
        executable: "MediaTools.WinUI.exe",
    };
    let plan_json = serde_json::to_string(&plan)
        .map_err(|error| ProcessingError::Failure(error.to_string()))?;
    let modern = Path::new(&request.program_files_directory)
        .join("PowerShell")
        .join("7")
        .join("pwsh.exe");
    let powershell = if modern.is_file() {
        modern
    } else {
        Path::new(&request.windows_directory)
            .join("System32")
            .join("WindowsPowerShell")
            .join("v1.0")
            .join("powershell.exe")
    };
    let helper_path = helper.to_string_lossy().into_owned();
    let plan_path_text = plan_path.to_string_lossy().into_owned();
    let arguments = vec![
        "-NoProfile".to_owned(),
        "-NonInteractive".to_owned(),
        "-WindowStyle".to_owned(),
        "Hidden".to_owned(),
        "-ExecutionPolicy".to_owned(),
        "Bypass".to_owned(),
        "-File".to_owned(),
        helper_path.clone(),
        "-Plan".to_owned(),
        plan_path_text.clone(),
    ];
    serde_json::to_value(LaunchPlanResponse {
        ok: true,
        error: String::new(),
        helper_path,
        plan_path: plan_path_text,
        plan_json,
        powershell_path: powershell.to_string_lossy().into_owned(),
        arguments,
        working_directory: work.to_owned(),
        start_failure_message: LAUNCH_START_FAILURE.to_owned(),
    })
    .map_err(|error| ProcessingError::Failure(error.to_string()))
}

fn execute_service_check_start(
    _payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    Ok(json!({ "message": CHECK_START }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CheckFinishRequest {
    channel: String,
    decision_state: String,
    decision_message: String,
    has_release: bool,
    release_version: Option<String>,
    package_name: Option<String>,
}

fn execute_service_check_finish(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CheckFinishRequest = deserialize(payload, "updates.io.service.check.finish")?;
    let available = request.decision_state == "Available" && request.has_release;
    if available {
        let version = request.release_version.as_deref().unwrap_or("");
        let package = request.package_name.as_deref().unwrap_or("");
        Ok(json!({
            "state": "Available",
            "message": request.decision_message,
            "logMessage": format!(
                "检查完成 channel={} state=Available release=v{} package={}",
                request.channel, version, package
            ),
        }))
    } else {
        let release_text = match (request.has_release, request.release_version.as_deref()) {
            (true, Some(version)) => format!("v{version}"),
            _ => "<none>".to_owned(),
        };
        Ok(json!({
            "state": "UpToDate",
            "message": request.decision_message,
            "logMessage": format!(
                "检查完成 channel={} state=UpToDate release={}",
                request.channel, release_text
            ),
        }))
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CheckCancelRequest {
    cancel_requested: bool,
}

fn execute_service_check_cancel(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CheckCancelRequest = deserialize(payload, "updates.io.service.check.cancel")?;
    let message = if request.cancel_requested {
        CHECK_CANCELLED
    } else {
        CHECK_TIMEOUT
    };
    Ok(json!({
        "state": "Error",
        "message": message,
        "logMessage": format!("{CHECK_WARN_PREFIX}{message}"),
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MarkSkippedRequest {
    state: String,
}

fn execute_service_mark_skipped(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: MarkSkippedRequest = deserialize(payload, "updates.io.service.mark_skipped")?;
    if request.state == "Available" {
        Ok(json!({
            "apply": true,
            "state": "UpToDate",
            "message": SKIPPED_MESSAGE,
        }))
    } else {
        Ok(json!({
            "apply": false,
            "state": request.state,
            "message": "",
        }))
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadStartRequest {
    package_size: i64,
}

fn execute_service_download_start(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadStartRequest =
        deserialize(payload, "updates.io.service.download.start")?;
    Ok(json!({
        "state": "Downloading",
        "message": DOWNLOAD_START,
        "total": request.package_size,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadProgressRequest {
    version: String,
    total: i64,
    package_size: i64,
}

fn execute_service_download_progress(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadProgressRequest =
        deserialize(payload, "updates.io.service.download.progress")?;
    Ok(json!({
        "state": "Downloading",
        "message": format!("正在下载 v{}", request.version),
        "total": if request.total > 0 { request.total } else { request.package_size },
    }))
}

fn execute_service_download_verifying(
    _payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    Ok(json!({
        "message": VERIFYING,
        "bytesPerSecond": 0.0,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadReadyRequest {
    version: String,
    package_name: String,
    expected_hash: String,
}

fn execute_service_download_ready(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadReadyRequest =
        deserialize(payload, "updates.io.service.download.ready")?;
    Ok(json!({
        "state": "ReadyToInstall",
        "message": format!("v{} 已下载并校验通过 · SHA-256 一致", request.version),
        "logMessage": format!(
            "更新包下载并校验通过 v{} package={} sha256={}",
            request.version, request.package_name, request.expected_hash
        ),
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadCancelRequest {
    cleanup_failed: bool,
}

fn execute_service_download_cancel(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadCancelRequest =
        deserialize(payload, "updates.io.service.download.cancel")?;
    let message = if request.cleanup_failed {
        TRY_CLEAN_FAILURE
    } else {
        DOWNLOAD_CANCELLED
    };
    Ok(json!({
        "state": if request.cleanup_failed { "Error" } else { "Available" },
        "message": message,
        "logMessage": format!("{DOWNLOAD_CANCEL_LOG_PREFIX}{message}"),
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ErrorDescribeRequest {
    types: Vec<String>,
    message: String,
    context: String,
    cleanup_failed: bool,
}

fn execute_service_error_describe(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: ErrorDescribeRequest =
        deserialize(payload, "updates.io.service.error.describe")?;
    let detail = if request.message.trim().is_empty() {
        request.types.first().cloned().unwrap_or_default()
    } else {
        request.message.trim().to_owned()
    };
    let has = |name: &str| request.types.iter().any(|item| item == name);
    let described = if has("InvalidDataException")
        || has("InvalidOperationException")
        || has("HttpRequestException")
    {
        detail
    } else if has("OperationCanceledException") {
        "更新已取消或等待超时，请重试。".to_owned()
    } else if has("UnauthorizedAccessException") {
        format!("更新缓存无法写入，请检查本地目录权限：{detail}")
    } else if has("IOException") {
        format!("更新文件读写失败，请检查磁盘空间后重试：{detail}")
    } else {
        format!("更新失败：{detail}")
    };
    let (message, prefix) = match request.context.as_str() {
        "check" => (described, "检查更新失败："),
        "download" => {
            let message = if request.cleanup_failed {
                format!("{described} {TRY_CLEAN_FAILURE}")
            } else {
                described
            };
            (message, "下载或校验失败：")
        }
        "install" => {
            let message = if request.cleanup_failed {
                format!("{described} {INSTALL_CLEANUP_SUFFIX}")
            } else {
                described
            };
            (message, "安装更新失败：")
        }
        _ => {
            return Err(ProcessingError::Failure(
                "updates.io.service.error.describe 请求无效：未知错误上下文。".to_owned(),
            ))
        }
    };
    Ok(json!({
        "state": "Error",
        "message": message,
        "logMessage": format!("{prefix}{message}"),
    }))
}

fn execute_source_policy(
    _payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    Ok(json!({
        "deadlineMs": 25_000,
        "tooLargeMessage": TOO_LARGE,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CandidateErrorRequest {
    version: String,
}

fn execute_source_candidate_error(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CandidateErrorRequest =
        deserialize(payload, "updates.io.source.candidate_error")?;
    Ok(json!({
        "message": format!("Atom 候选版本无效：{}", request.version),
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SourceRequestPlanRequest {
    kind: String,
    tag: Option<String>,
    version: String,
    offset: i64,
    etag: Option<String>,
    etag_weak: bool,
}

fn execute_source_request_plan(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: SourceRequestPlanRequest =
        deserialize(payload, "updates.io.source.request.plan")?;
    let tag = request.tag.as_deref().unwrap_or("");
    let (url, accept, limit) = match request.kind.as_str() {
        "atom" => (format!("{RELEASES_PAGE}.atom"), ATOM_ACCEPT, MAX_ATOM_BYTES),
        "page" => (
            format!("{RELEASES_PAGE}/tag/{}", percent_encode(tag)),
            HTML_ACCEPT,
            MAX_PAGE_BYTES,
        ),
        "assets" => (
            format!("{RELEASES_PAGE}/expanded_assets/{}", percent_encode(tag)),
            HTML_ACCEPT,
            MAX_ASSET_LIST_BYTES,
        ),
        "asset" => (String::new(), ASSET_ACCEPT, 0),
        _ => {
            return Err(ProcessingError::Failure(
                "updates.io.source.request.plan 请求无效：未知请求类型。".to_owned(),
            ))
        }
    };
    let has_range = request.offset > 0;
    let if_range = has_range
        && !request.etag_weak
        && request.etag.as_deref().is_some_and(|value| !value.is_empty());
    Ok(json!({
        "url": url,
        "accept": accept,
        "limit": limit,
        "userAgent": format!("MediaTools/{}", request.version),
        "rangeFrom": if has_range { Some(request.offset) } else { None },
        "ifRange": if_range,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SourceUriCheckRequest {
    kind: String,
    scheme: String,
    host: String,
    path: String,
}

fn execute_source_uri_check(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: SourceUriCheckRequest = deserialize(payload, "updates.io.source.uri.check")?;
    let error = match request.kind.as_str() {
        "request" => {
            if request.scheme != "https" {
                Some("更新地址必须使用 HTTPS。")
            } else if ic_equals(&request.host, "github.com") {
                if !ic_starts_with(&request.path, "/OuO1107/MediaTools/") {
                    Some("更新地址不属于 MediaTools 公开仓库。")
                } else {
                    None
                }
            } else if ic_ends_with(&request.host, ".githubusercontent.com")
                && request.host.len() > ".githubusercontent.com".len()
            {
                None
            } else {
                Some("更新下载地址不属于 GitHub 安全分发域。")
            }
        }
        "asset" => {
            if request.scheme != "https"
                || !ic_equals(&request.host, "github.com")
                || !ic_starts_with(&request.path, "/OuO1107/MediaTools/releases/download/")
            {
                Some("更新资产地址无效。")
            } else {
                None
            }
        }
        _ => {
            return Err(ProcessingError::Failure(
                "updates.io.source.uri.check 请求无效：未知地址类型。".to_owned(),
            ))
        }
    };
    Ok(json!({
        "valid": error.is_none(),
        "message": error.unwrap_or(""),
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SourceStatusRequest {
    status_code: i32,
    has_location: bool,
    redirect_index: u32,
}

fn describe_http_error(code: i32) -> String {
    match code {
        404 => "未找到 GitHub 发布页或发布版本（HTTP 404），请确认仓库已公开且已发布版本。".to_owned(),
        403 | 429 => format!("GitHub 发布页请求被拒绝或限流（HTTP {code}），请稍后重试。"),
        _ => format!("GitHub 发布页请求失败（HTTP {code}），请稍后重试。"),
    }
}

fn execute_source_response_status(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: SourceStatusRequest =
        deserialize(payload, "updates.io.source.response.status")?;
    let code = request.status_code;
    if (300..400).contains(&code) && request.has_location {
        if request.redirect_index >= 7 {
            return Ok(json!({ "action": "exhausted", "message": TOO_MANY_REDIRECTS }));
        }
        return Ok(json!({ "action": "redirect", "message": "" }));
    }
    if (200..300).contains(&code) {
        return Ok(json!({ "action": "success", "message": "" }));
    }
    Ok(json!({ "action": "error", "message": describe_http_error(code) }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadLimitsRequest {
    asset_name: String,
    asset_size: i64,
}

fn execute_download_limits(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadLimitsRequest = deserialize(payload, "updates.io.download.limits")?;
    let suffix_start = request.asset_name.len().saturating_sub(4);
    let limit = if request.asset_name.len() >= 4
        && request
            .asset_name
            .get(suffix_start..)
            .is_some_and(|suffix| suffix.eq_ignore_ascii_case(".txt"))
    {
        MAX_TEXT_ASSET_BYTES
    } else {
        MAX_BINARY_ASSET_BYTES
    };
    let maximum = limit.min(if request.asset_size > 0 {
        request.asset_size
    } else {
        limit
    });
    Ok(json!({
        "limit": limit,
        "maximum": maximum,
        "tooLargeMessage": TOO_LARGE,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadResumeRequest {
    offset: i64,
    status_code: i32,
    content_range_from: Option<i64>,
    content_range_length: Option<i64>,
    asset_size: i64,
}

fn execute_download_resume(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadResumeRequest = deserialize(payload, "updates.io.download.resume")?;
    if request.offset <= 0 {
        return Ok(json!({ "valid": true, "reset": false, "message": "" }));
    }
    if request.status_code == 206 {
        let mismatch = request.content_range_from != Some(request.offset)
            || matches!(
                request.content_range_length,
                Some(total) if request.asset_size > 0 && total != request.asset_size
            );
        if mismatch {
            return Ok(json!({
                "valid": false,
                "reset": false,
                "message": RANGE_MISMATCH,
            }));
        }
        Ok(json!({ "valid": true, "reset": false, "message": "" }))
    } else {
        Ok(json!({ "valid": true, "reset": true, "message": "" }))
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadTransferRequest {
    offset: i64,
    content_range_length: Option<i64>,
    content_length: Option<i64>,
    maximum: i64,
    asset_size: i64,
}

fn execute_download_transfer(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadTransferRequest =
        deserialize(payload, "updates.io.download.transfer")?;
    let expected = request.content_range_length.or_else(|| {
        request
            .content_length
            .map(|length| length.wrapping_add(request.offset))
    });
    let invalid = matches!(
        expected,
        Some(size) if size <= 0 || size > request.maximum
    );
    let total = expected.unwrap_or(request.asset_size);
    Ok(json!({
        "invalid": invalid,
        "message": if invalid { SIZE_OUT_OF_RANGE } else { "" },
        "expected": expected,
        "total": total,
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadAnnouncedRequest {
    content_length: i64,
    maximum: i64,
    offset: i64,
}

fn execute_download_announced(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadAnnouncedRequest =
        deserialize(payload, "updates.io.download.announced")?;
    let exceeded = i128::from(request.content_length)
        > i128::from(request.maximum) - i128::from(request.offset);
    Ok(json!({
        "exceeded": exceeded,
        "message": if exceeded { TOO_LARGE } else { "" },
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadCompleteRequest {
    file_length: i64,
    asset_size: i64,
    expected_length: Option<i64>,
}

fn execute_download_complete(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadCompleteRequest =
        deserialize(payload, "updates.io.download.complete")?;
    let incomplete = (request.asset_size > 0 && request.file_length != request.asset_size)
        || matches!(request.expected_length, Some(expected) if request.file_length != expected);
    Ok(json!({
        "ok": !incomplete,
        "message": if incomplete { INCOMPLETE } else { "" },
    }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadRetryRequest {
    attempt: i32,
    cancelled: bool,
    kind: String,
}

fn execute_download_retry(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadRetryRequest = deserialize(payload, "updates.io.download.retry")?;
    let retry = !request.cancelled
        && (0..2).contains(&request.attempt)
        && (request.kind == "io" || request.kind == "httpNull");
    Ok(json!({
        "retry": retry,
        "delayMs": if retry { Some(500_i64 * (i64::from(request.attempt) + 1)) } else { None },
    }))
}

#[cfg(test)]
mod tests;
