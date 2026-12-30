//! Application update policy, release parsing, checksum, and install decisions.

mod atom;
mod checksum;
mod decision;
mod source;
mod text;
mod version;

use crate::{Cancellation, Handler, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("updates.version.parse", execute_version_parse),
    ("updates.version.compare", execute_version_compare),
    ("updates.schedule.normalize", execute_schedule_normalize),
    ("updates.schedule.delay", execute_schedule_delay),
    ("updates.schedule.hint", execute_schedule_hint),
    ("updates.atom.candidates", execute_atom_candidates),
    ("updates.page.inspect", execute_page_inspect),
    ("updates.assets.select", execute_assets_select),
    ("updates.checksum.parse", execute_checksum_parse),
    ("updates.package.verify", execute_package_verify),
    ("updates.check.decide", execute_check_decide),
    ("updates.download.decide", execute_download_decide),
    ("updates.install.decide", execute_install_decide),
];

fn deserialize<T: for<'de> Deserialize<'de>>(
    payload: Value,
    operation: &str,
) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("{operation} 请求无效：{error}")))
}

fn serialize<T: Serialize>(value: T) -> Result<Value, ProcessingError> {
    serde_json::to_value(value).map_err(|error| ProcessingError::Failure(error.to_string()))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VersionParseRequest {
    text: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct VersionParseResponse {
    valid: bool,
    value: Option<String>,
}

fn execute_version_parse(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: VersionParseRequest =
        deserialize(payload, "updates.version.parse")?;
    let parsed = version::parse(request.text.as_deref());
    serialize(VersionParseResponse {
        valid: parsed.is_some(),
        value: parsed.map(|item| item.value().to_owned()),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct VersionCompareRequest {
    left: String,
    right: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct VersionCompareResponse {
    result: i32,
}

fn execute_version_compare(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: VersionCompareRequest =
        deserialize(payload, "updates.version.compare")?;
    let left = version::parse(Some(&request.left))
        .ok_or_else(|| ProcessingError::Failure("版本比较左值为无效 SemVer。".to_owned()))?;
    let right = match request.right.as_deref() {
        Some(text) => Some(
            version::parse(Some(text))
                .ok_or_else(|| ProcessingError::Failure("版本比较右值为无效 SemVer。".to_owned()))?,
        ),
        None => None,
    };
    serialize(VersionCompareResponse {
        result: version::compare(&left, right.as_ref()),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct HoursRequest {
    hours: i32,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct HoursResponse {
    hours: i32,
}

fn execute_schedule_normalize(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: HoursRequest = deserialize(payload, "updates.schedule.normalize")?;
    serialize(HoursResponse {
        hours: decision::normalize_interval_hours(request.hours),
    })
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct TicksResponse {
    ticks: i64,
}

fn execute_schedule_delay(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: HoursRequest = deserialize(payload, "updates.schedule.delay")?;
    serialize(TicksResponse {
        ticks: decision::delay_ticks(request.hours),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StateRequest {
    state: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct HintResponse {
    show: bool,
}

fn execute_schedule_hint(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: StateRequest = deserialize(payload, "updates.schedule.hint")?;
    serialize(HintResponse {
        show: decision::should_show_home_hint(&request.state),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AtomCandidatesRequest {
    xml: String,
    current_version: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct AtomCandidateResponse {
    tag: String,
    version: String,
    updated_at_ticks: i64,
    notes: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct AtomCandidatesResponse {
    candidates: Vec<AtomCandidateResponse>,
}

fn execute_atom_candidates(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: AtomCandidatesRequest = deserialize(payload, "updates.atom.candidates")?;
    let current = version::parse(Some(&request.current_version))
        .ok_or_else(|| ProcessingError::Failure("当前程序集版本不是有效 SemVer。".to_owned()))?;
    let candidates = atom::parse_atom(&request.xml, &current).map_err(ProcessingError::Failure)?;
    serialize(AtomCandidatesResponse {
        candidates: candidates
            .into_iter()
            .map(|candidate| AtomCandidateResponse {
                tag: candidate.tag,
                version: candidate.version.value().to_owned(),
                updated_at_ticks: candidate.updated_at_ticks,
                notes: candidate.notes,
            })
            .collect(),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PageInspectRequest {
    html: String,
    channel: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PageInspectResponse {
    prerelease: bool,
    eligible: bool,
}

fn execute_page_inspect(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: PageInspectRequest = deserialize(payload, "updates.page.inspect")?;
    let (prerelease, eligible) =
        source::inspect_page(&request.html, &request.channel).map_err(ProcessingError::Failure)?;
    serialize(PageInspectResponse {
        prerelease,
        eligible,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AssetsSelectRequest {
    html: String,
    tag: String,
    version: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SelectedAssetResponse {
    name: String,
    download_uri: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct AssetsSelectResponse {
    package: SelectedAssetResponse,
    checksums: SelectedAssetResponse,
}

fn execute_assets_select(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: AssetsSelectRequest = deserialize(payload, "updates.assets.select")?;
    let selected = source::select_assets(&request.html, &request.tag, &request.version)
        .map_err(ProcessingError::Failure)?;
    serialize(AssetsSelectResponse {
        package: SelectedAssetResponse {
            name: selected.package.name,
            download_uri: selected.package.download_uri,
        },
        checksums: SelectedAssetResponse {
            name: selected.checksums.name,
            download_uri: selected.checksums.download_uri,
        },
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ChecksumParseRequest {
    text: String,
    asset_name: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ChecksumParseResponse {
    hash: String,
}

fn execute_checksum_parse(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: ChecksumParseRequest = deserialize(payload, "updates.checksum.parse")?;
    let hash = checksum::parse_checksum(&request.text, &request.asset_name)
        .map_err(ProcessingError::Failure)?;
    serialize(ChecksumParseResponse { hash })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PackageVerifyRequest {
    file: String,
    expected: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PackageVerifyResponse {
    status: String,
    sha256: Option<String>,
    message: Option<String>,
}

fn execute_package_verify(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: PackageVerifyRequest = deserialize(payload, "updates.package.verify")?;
    let result = checksum::verify_package(&request.file, &request.expected, cancel)?;
    serialize(PackageVerifyResponse {
        status: result.status,
        sha256: result.sha256,
        message: result.message,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CheckDecideRequest {
    current_version: String,
    skipped_version: Option<String>,
    has_release: bool,
    release_version: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CheckDecideResponse {
    state: String,
    message: String,
}

fn execute_check_decide(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CheckDecideRequest = deserialize(payload, "updates.check.decide")?;
    let current = version::parse(Some(&request.current_version))
        .ok_or_else(|| ProcessingError::Failure("当前程序集版本不是有效 SemVer。".to_owned()))?;
    let release = match request.release_version.as_deref() {
        Some(text) if request.has_release => Some(
            version::parse(Some(text))
                .ok_or_else(|| ProcessingError::Failure("发布版本不是有效 SemVer。".to_owned()))?,
        ),
        _ => None,
    };
    let (state, message) = decision::decide_check(
        &current,
        request.skipped_version.as_deref(),
        request.has_release,
        release.as_ref(),
    )
    .map_err(ProcessingError::Failure)?;
    serialize(CheckDecideResponse { state, message })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadDecideRequest {
    phase: String,
    state: String,
    #[serde(default)]
    has_release: bool,
    #[serde(default)]
    has_checksums: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct DecisionResponse {
    action: String,
    message: Option<String>,
}

fn execute_download_decide(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: DownloadDecideRequest = deserialize(payload, "updates.download.decide")?;
    let result = decision::decide_download(
        &request.phase,
        &request.state,
        request.has_release,
        request.has_checksums,
    )
    .map_err(ProcessingError::Failure)?;
    serialize(DecisionResponse {
        action: result.action,
        message: result.message,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct InstallDecideRequest {
    phase: String,
    state: String,
    #[serde(default)]
    has_package: bool,
    #[serde(default)]
    has_working_directory: bool,
    #[serde(default)]
    has_expected_hash: bool,
    #[serde(default)]
    has_running_tasks: bool,
    #[serde(default)]
    lease_available: bool,
}

fn execute_install_decide(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: InstallDecideRequest = deserialize(payload, "updates.install.decide")?;
    let result = decision::decide_install(
        &request.phase,
        &request.state,
        request.has_package,
        request.has_working_directory,
        request.has_expected_hash,
        request.has_running_tasks,
        request.lease_available,
    )
    .map_err(ProcessingError::Failure)?;
    serialize(DecisionResponse {
        action: result.action,
        message: result.message,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn no_cancel() -> Cancellation {
        Cancellation {
            callback: None,
            context: 0,
        }
    }

    fn ok(handler: Handler, payload: Value) -> Value {
        handler(payload, &[], &no_cancel()).unwrap()
    }

    #[test]
    fn exposes_all_update_operations() {
        assert_eq!(OPERATIONS.len(), 13);
    }

    #[test]
    fn version_operations_round_trip() {
        let parsed = ok(
            execute_version_parse,
            serde_json::json!({"text": "v1.02.0"}),
        );
        assert_eq!(parsed["valid"], false);
        let parsed = ok(
            execute_version_parse,
            serde_json::json!({"text": "v1.2.3-rc.1"}),
        );
        assert_eq!(parsed["valid"], true);
        assert_eq!(parsed["value"], "1.2.3-rc.1");
        let compared = ok(
            execute_version_compare,
            serde_json::json!({"left": "1.2.3", "right": "1.2.3-rc.1"}),
        );
        assert_eq!(compared["result"], 1);
        let compared = ok(
            execute_version_compare,
            serde_json::json!({"left": "1.2.3", "right": null}),
        );
        assert_eq!(compared["result"], 1);
    }

    #[test]
    fn schedule_operations_round_trip() {
        let normalized = ok(execute_schedule_normalize, serde_json::json!({"hours": 0}));
        assert_eq!(normalized["hours"], 6);
        let delay = ok(execute_schedule_delay, serde_json::json!({"hours": 168}));
        assert_eq!(delay["ticks"], 168_i64 * 36_000_000_000);
        let hint = ok(
            execute_schedule_hint,
            serde_json::json!({"state": "Available"}),
        );
        assert_eq!(hint["show"], true);
        let hint = ok(execute_schedule_hint, serde_json::json!({"state": "Error"}));
        assert_eq!(hint["show"], false);
    }

    #[test]
    fn decision_operations_round_trip() {
        let check = ok(
            execute_check_decide,
            serde_json::json!({
                "currentVersion": "1.0.0",
                "skippedVersion": null,
                "hasRelease": true,
                "releaseVersion": "1.1.0"
            }),
        );
        assert_eq!(check["state"], "Available");
        assert_eq!(check["message"], "新版本 v1.1.0 可用");
        let download = ok(
            execute_download_decide,
            serde_json::json!({"phase": "checksums", "state": "Available", "hasRelease": true, "hasChecksums": false}),
        );
        assert_eq!(download["action"], "fail");
        let install = ok(
            execute_install_decide,
            serde_json::json!({"phase": "state", "state": "Available", "hasPackage": true, "hasWorkingDirectory": true, "hasExpectedHash": true}),
        );
        assert_eq!(install["action"], "skip");
    }

    #[test]
    fn parse_and_verify_operations_surface_errors_as_failures() {
        let error = execute_checksum_parse(
            serde_json::json!({"text": "", "assetName": "a.zip"}),
            &[],
            &no_cancel(),
        )
        .unwrap_err();
        assert!(matches!(
            error,
            ProcessingError::Failure(message) if message == "校验清单没有此更新包的 SHA-256，已拒绝安装。"
        ));
        let error = execute_atom_candidates(
            serde_json::json!({"xml": "<!DOCTYPE feed><feed/>", "currentVersion": "1.0.0"}),
            &[],
            &no_cancel(),
        )
        .unwrap_err();
        assert!(matches!(
            error,
            ProcessingError::Failure(message) if message.contains("DTD")
        ));
    }
}
