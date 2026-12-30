//! 文件安全规则：句柄属性校验、文件标识键、隔离资源授权与跨卷删除前置判定。
//! Win32 句柄打开/持有/重命名仍由宿主系统接缝完成。

use super::{check_cancel, parse};
use crate::{Cancellation, ProcessingError};
use serde::Deserialize;
use serde_json::{json, Value};
use std::path::Path;

const ATTR_READONLY: u32 = 0x1;
const ATTR_DIRECTORY: u32 = 0x10;
const ATTR_REPARSE_POINT: u32 = 0x400;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct HandleInfo {
    path: String,
    #[serde(default)]
    attributes: u32,
    #[serde(default)]
    links: u32,
    #[serde(default)]
    volume: u32,
    #[serde(default)]
    size_high: u32,
    #[serde(default)]
    size_low: u32,
    #[serde(default)]
    index_high: u32,
    #[serde(default)]
    index_low: u32,
    #[serde(default)]
    creation_high: u32,
    #[serde(default)]
    creation_low: u32,
    #[serde(default)]
    write_high: u32,
    #[serde(default)]
    write_low: u32,
}

fn build_rename_identity(info: &HandleInfo) -> Result<(i64, String), String> {
    if (info.attributes & 0x410) != 0 || info.links != 1 || (info.index_high | info.index_low) == 0 {
        return Err(format!("无法确认独立文件标识，原件保留：{}", info.path));
    }
    let length = ((i64::from(info.size_high)) << 32) | i64::from(info.size_low);
    let key = format!(
        "{:08x}{:08x}{:08x}{:08x}{:08x}{:08x}{:08x}",
        info.volume,
        info.index_high,
        info.index_low,
        info.creation_high,
        info.creation_low,
        info.write_high,
        info.write_low
    );
    Ok((length, key))
}

pub(crate) fn rename_identity(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let info: HandleInfo = parse(payload, "orient.safety.rename_identity")?;
    match build_rename_identity(&info) {
        Ok((length, key)) => Ok(json!({ "ok": true, "length": length, "key": key, "error": Value::Null })),
        Err(error) => Ok(json!({ "ok": false, "length": 0, "key": "", "error": error })),
    }
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct IndependentRequest {
    path: String,
    attributes: u32,
    links: u32,
}

pub(crate) fn validate_independent(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: IndependentRequest = parse(payload, "orient.safety.validate_independent")?;
    let error = if (request.attributes & (ATTR_DIRECTORY | ATTR_REPARSE_POINT)) != 0 || request.links != 1 {
        Some(format!("隔离模式只接受独立文件副本，拒绝链接：{}", request.path))
    } else {
        None
    };
    Ok(json!({ "error": error }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemovalRequest {
    path: String,
    attributes: u32,
    #[serde(default)]
    deleting: bool,
}

pub(crate) fn validate_removal(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: RemovalRequest = parse(payload, "orient.safety.validate_removal")?;
    let error = if (request.attributes & 0x410) != 0
        || (request.deleting && (request.attributes & ATTR_READONLY) != 0)
    {
        Some(format!("文件不可移动或删除：{}", request.path))
    } else {
        None
    };
    Ok(json!({ "error": error }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrepareDecisionRequest {
    source: HandleInfo,
    backup: HandleInfo,
    #[serde(default)]
    source_id: Option<String>,
    #[serde(default)]
    backup_id: Option<String>,
    #[serde(default)]
    same_file: bool,
}

pub(crate) fn prepare_decision(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: PrepareDecisionRequest = parse(payload, "orient.safety.prepare_decision")?;
    let mut error_kind: Option<&str> = None;
    let mut error: Option<String> = None;
    if (request.source.attributes & 0x410) != 0 || (request.backup.attributes & 0x410) != 0 {
        error_kind = Some("verification");
        error = Some("拒绝非普通文件或重解析点句柄。".to_owned());
    }
    if error.is_none() {
        for (info, expected) in [
            (&request.source, request.source_id.as_deref()),
            (&request.backup, request.backup_id.as_deref()),
        ] {
            if let Some(expected) = expected {
                match build_rename_identity(info) {
                    Ok((_, key)) if key == expected => {}
                    Ok(_) => {
                        error_kind = Some("verification");
                        error = Some("跨卷源或目标已更换，拒绝删源。".to_owned());
                        break;
                    }
                    Err(message) => {
                        error_kind = Some("io");
                        error = Some(message);
                        break;
                    }
                }
            }
        }
    }
    if error.is_none()
        && request.same_file
        && (request.source.volume != request.backup.volume
            || request.source.index_high != request.backup.index_high
            || request.source.index_low != request.backup.index_low)
    {
        error_kind = Some("verification");
        error = Some("归置备份与原件不是同一硬链接文件。".to_owned());
    }
    let hash_samefile = request.same_file && (request.source.index_high | request.source.index_low) != 0;
    Ok(json!({
        "ok": error.is_none(),
        "errorKind": error_kind,
        "error": error,
        "hashSamefile": hash_samefile,
    }))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct IsolatedResourceRequest {
    configured: String,
    name: String,
    test_root: String,
}

fn same_path(left: &str, right: &str) -> bool {
    fn canonical(path: &str) -> String {
        let absolute = std::path::absolute(Path::new(path.trim()))
            .map(|value| value.to_string_lossy().into_owned())
            .unwrap_or_else(|_| path.trim().to_owned());
        absolute.trim_end_matches(['\\', '/']).to_lowercase()
    }
    canonical(left) == canonical(right)
}

pub(crate) fn isolated_resource(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    check_cancel(cancel)?;
    let request: IsolatedResourceRequest = parse(payload, "orient.safety.isolated_resource")?;
    let expected = Path::new(&request.test_root).join("Tools").join(&request.name);
    let expected_text = expected.to_string_lossy().into_owned();
    let configured = request.configured.as_str();
    let file_stem = Path::new(&request.name)
        .file_stem()
        .and_then(|value| value.to_str())
        .unwrap_or(&request.name);
    let error = if !configured.trim().is_empty()
        && configured != file_stem
        && (!Path::new(configured).is_absolute() || !same_path(configured, &expected_text))
    {
        Some(format!("隔离方向识别仅允许使用 TestRoot/Tools 下的 {}。", request.name))
    } else {
        None
    };
    Ok(json!({ "path": expected_text, "error": error }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn info(attributes: u32) -> HandleInfo {
        HandleInfo {
            path: "C:\\a.mp4".to_owned(),
            attributes,
            links: 1,
            volume: 0x1234,
            size_high: 0,
            size_low: 42,
            index_high: 0xabcd,
            index_low: 0x0001,
            creation_high: 0x0102,
            creation_low: 0x0304,
            write_high: 0x0506,
            write_low: 0x0708,
        }
    }

    #[test]
    fn rejects_links_and_formats_identity_key() {
        let mut linked = info(0);
        linked.links = 2;
        assert!(build_rename_identity(&linked).unwrap_err().contains("原件保留"));
        let (length, key) = build_rename_identity(&info(0)).unwrap();
        assert_eq!(length, 42);
        assert_eq!(key, "000012340000abcd0000000100000102000003040000050600000708");
        assert!(build_rename_identity(&info(0x400)).is_err());
    }
}
