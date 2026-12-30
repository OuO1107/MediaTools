use super::version::{self, ParsedVersion};

pub(super) const DEFAULT_INTERVAL_HOURS: i32 = 6;
pub(super) const MIN_INTERVAL_HOURS: i32 = 1;
pub(super) const MAX_INTERVAL_HOURS: i32 = 168;
pub(super) const BUSY_MESSAGE: &str = "还有后台任务正在运行，请等待任务结束后再重启安装。";
pub(super) const LATE_TASK_MESSAGE: &str =
    "检测到新的后台任务，请等待任务结束后再重启安装。";

pub(super) fn normalize_interval_hours(hours: i32) -> i32 {
    if (MIN_INTERVAL_HOURS..=MAX_INTERVAL_HOURS).contains(&hours) {
        hours
    } else {
        DEFAULT_INTERVAL_HOURS
    }
}

pub(super) fn delay_ticks(hours: i32) -> i64 {
    i64::from(normalize_interval_hours(hours)) * 36_000_000_000
}

pub(super) fn should_show_home_hint(state: &str) -> bool {
    matches!(state, "Available" | "Downloading" | "ReadyToInstall")
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Decision {
    pub action: String,
    pub message: Option<String>,
}

impl Decision {
    fn new(action: &str, message: Option<&str>) -> Self {
        Self {
            action: action.to_owned(),
            message: message.map(str::to_owned),
        }
    }
}

pub(super) fn decide_check(
    current: &ParsedVersion,
    skipped: Option<&str>,
    has_release: bool,
    release: Option<&ParsedVersion>,
) -> Result<(String, String), String> {
    let release = if has_release { release } else { None };
    let is_skipped = match (release, skipped.and_then(|text| version::parse(Some(text)))) {
        (Some(available), Some(skipped_version)) => version::compare(available, Some(&skipped_version)) <= 0,
        _ => false,
    };
    if let Some(available) = release {
        if version::compare(available, Some(current)) > 0 && !is_skipped {
            return Ok((
                "Available".to_owned(),
                format!("新版本 v{} 可用", available.value()),
            ));
        }
    }
    let message = if is_skipped {
        "已跳过此版本，下次发布再提醒"
    } else {
        "已是最新版本"
    };
    Ok(("UpToDate".to_owned(), message.to_owned()))
}

pub(super) fn decide_download(
    phase: &str,
    state: &str,
    has_release: bool,
    has_checksums: bool,
) -> Result<Decision, String> {
    match phase {
        "start" => {
            if state != "Available" || !has_release {
                Ok(Decision::new("skip", None))
            } else {
                Ok(Decision::new("proceed", None))
            }
        }
        "checksums" => {
            if !has_release || !has_checksums {
                Ok(Decision::new(
                    "fail",
                    Some("Release 缺少 SHA256SUMS.txt 或 VERSION.txt，已拒绝下载和安装。"),
                ))
            } else {
                Ok(Decision::new("proceed", None))
            }
        }
        other => Err(format!("未知的下载决策阶段：{other}")),
    }
}

pub(super) fn decide_install(
    phase: &str,
    state: &str,
    has_package: bool,
    has_working_directory: bool,
    has_expected_hash: bool,
    has_running_tasks: bool,
    lease_available: bool,
) -> Result<Decision, String> {
    match phase {
        "state" => {
            if state == "ReadyToInstall" && has_package && has_working_directory && has_expected_hash
            {
                Ok(Decision::new("proceed", None))
            } else {
                Ok(Decision::new("skip", None))
            }
        }
        "precheck" => {
            if has_running_tasks {
                Ok(Decision::new("wait", Some(BUSY_MESSAGE)))
            } else {
                Ok(Decision::new("proceed", None))
            }
        }
        "lease" => {
            if lease_available {
                Ok(Decision::new("proceed", None))
            } else {
                Ok(Decision::new("wait", Some(BUSY_MESSAGE)))
            }
        }
        "postStop" => {
            if has_running_tasks {
                Ok(Decision::new("wait", Some(LATE_TASK_MESSAGE)))
            } else {
                Ok(Decision::new("proceed", None))
            }
        }
        other => Err(format!("未知的安装决策阶段：{other}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parsed(text: &str) -> ParsedVersion {
        version::parse(Some(text)).unwrap()
    }

    #[test]
    fn normalizes_interval_and_delay() {
        assert_eq!(normalize_interval_hours(0), 6);
        assert_eq!(normalize_interval_hours(1), 1);
        assert_eq!(normalize_interval_hours(168), 168);
        assert_eq!(normalize_interval_hours(169), 6);
        assert_eq!(normalize_interval_hours(i32::MIN), 6);
        assert_eq!(delay_ticks(2), 2 * 36_000_000_000);
        assert_eq!(delay_ticks(-5), 6 * 36_000_000_000);
    }

    #[test]
    fn hints_only_for_actionable_states() {
        for state in ["Available", "Downloading", "ReadyToInstall"] {
            assert!(should_show_home_hint(state));
        }
        for state in ["Checking", "UpToDate", "Error", "available", ""] {
            assert!(!should_show_home_hint(state));
        }
    }

    #[test]
    fn check_decisions_cover_fresh_skipped_and_newer_release() {
        let current = parsed("1.0.0");
        assert_eq!(
            decide_check(&current, None, false, None).unwrap(),
            ("UpToDate".to_owned(), "已是最新版本".to_owned())
        );
        let same = parsed("1.0.0");
        assert_eq!(
            decide_check(&current, None, true, Some(&same)).unwrap().0,
            "UpToDate"
        );
        let newer = parsed("1.2.0");
        assert_eq!(
            decide_check(&current, None, true, Some(&newer)).unwrap(),
            ("Available".to_owned(), "新版本 v1.2.0 可用".to_owned())
        );
        assert_eq!(
            decide_check(&current, Some("1.2.0"), true, Some(&newer))
                .unwrap()
                .1,
            "已跳过此版本，下次发布再提醒"
        );
        let newer_still = parsed("1.3.0");
        assert_eq!(
            decide_check(&current, Some("1.2.0"), true, Some(&newer_still))
                .unwrap()
                .0,
            "Available"
        );
        assert_eq!(
            decide_check(&current, Some("not-semver"), true, Some(&newer))
                .unwrap()
                .0,
            "Available"
        );
    }

    #[test]
    fn download_decision_preserves_checksum_gate() {
        assert_eq!(
            decide_download("start", "Available", true, true)
                .unwrap()
                .action,
            "proceed"
        );
        assert_eq!(
            decide_download("start", "UpToDate", true, true)
                .unwrap()
                .action,
            "skip"
        );
        assert_eq!(
            decide_download("start", "Available", false, false)
                .unwrap()
                .action,
            "skip"
        );
        assert_eq!(
            decide_download("checksums", "Available", true, false)
                .unwrap()
                .message
                .as_deref(),
            Some("Release 缺少 SHA256SUMS.txt 或 VERSION.txt，已拒绝下载和安装。")
        );
        assert_eq!(
            decide_download("checksums", "Available", true, true)
                .unwrap()
                .action,
            "proceed"
        );
        assert!(decide_download("unknown", "Available", true, true).is_err());
    }

    #[test]
    fn install_decisions_cover_state_busy_lease_and_late_task() {
        assert_eq!(
            decide_install("state", "ReadyToInstall", true, true, true, false, true)
                .unwrap()
                .action,
            "proceed"
        );
        for (state, package, working, hash) in [
            ("Available", true, true, true),
            ("ReadyToInstall", false, true, true),
            ("ReadyToInstall", true, false, true),
            ("ReadyToInstall", true, true, false),
        ] {
            assert_eq!(
                decide_install("state", state, package, working, hash, false, true)
                    .unwrap()
                    .action,
                "skip"
            );
        }
        let busy = decide_install("precheck", "ReadyToInstall", true, true, true, true, true)
            .unwrap();
        assert_eq!(busy.action, "wait");
        assert_eq!(busy.message.as_deref(), Some(BUSY_MESSAGE));
        let lease =
            decide_install("lease", "ReadyToInstall", true, true, true, false, false).unwrap();
        assert_eq!(lease.action, "wait");
        assert_eq!(lease.message.as_deref(), Some(BUSY_MESSAGE));
        let late =
            decide_install("postStop", "ReadyToInstall", true, true, true, true, true).unwrap();
        assert_eq!(late.action, "wait");
        assert_eq!(late.message.as_deref(), Some(LATE_TASK_MESSAGE));
        assert!(decide_install("unknown", "ReadyToInstall", true, true, true, false, true).is_err());
    }
}
