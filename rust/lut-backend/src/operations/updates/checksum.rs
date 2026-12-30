use crate::{Cancellation, ProcessingError};
use regex::Regex;
use sha2::{Digest, Sha256};
use std::fs::OpenOptions;
use std::io::Read;
use std::os::windows::fs::OpenOptionsExt;
use std::sync::LazyLock;

const MAX_CHECKSUM_BYTES: usize = 1024 * 1024;
const FILE_SHARE_READ: u32 = 0x0000_0001;
const READ_BUFFER_SIZE: usize = 131_072;
const MISMATCH_MESSAGE: &str = "SHA-256 校验失败，更新包已被删除，请重新检查并下载。";

static GNU_PATTERN: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^([0-9a-fA-F]{64})\s+\*?(.+)$").expect("gnu checksum pattern"));
static BSD_PATTERN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)^SHA256\s*\((.+)\)\s*=\s*([0-9a-fA-F]{64})$").expect("bsd checksum pattern")
});

pub(super) fn parse_checksum(text: &str, asset_name: &str) -> Result<String, String> {
    if text.encode_utf16().count() > MAX_CHECKSUM_BYTES {
        return Err("校验清单过大。".to_owned());
    }
    let mut result: Option<String> = None;
    for raw in text.split('\n') {
        let line = raw.trim().trim_start_matches('\u{FEFF}');
        let gnu = GNU_PATTERN.captures(line);
        let bsd = BSD_PATTERN.captures(line);
        let (name, hash) = if let Some(captures) = gnu {
            (
                captures.get(2).map(|m| m.as_str().trim()),
                captures.get(1).map(|m| m.as_str()),
            )
        } else if let Some(captures) = bsd {
            (
                captures.get(1).map(|m| m.as_str().trim()),
                captures.get(2).map(|m| m.as_str()),
            )
        } else {
            (None, None)
        };
        if name != Some(asset_name) {
            continue;
        }
        if result.is_some() {
            return Err("校验清单包含重复产物，已拒绝安装。".to_owned());
        }
        result = hash.map(str::to_owned);
    }
    result.ok_or_else(|| "校验清单没有此更新包的 SHA-256，已拒绝安装。".to_owned())
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct VerifyPayload {
    pub status: String,
    pub sha256: Option<String>,
    pub message: Option<String>,
}

fn payload(status: &str, message: Option<String>) -> VerifyPayload {
    VerifyPayload {
        status: status.to_owned(),
        sha256: None,
        message,
    }
}

fn decode_hex(text: &str) -> Option<Vec<u8>> {
    let bytes = text.as_bytes();
    if bytes.len() % 2 != 0 {
        return None;
    }
    let mut decoded = Vec::with_capacity(bytes.len() / 2);
    for pair in bytes.chunks_exact(2) {
        let high = hex_value(pair[0])?;
        let low = hex_value(pair[1])?;
        decoded.push((high << 4) | low);
    }
    Some(decoded)
}

fn hex_value(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

fn constant_time_equals(left: &[u8; 32], right: &[u8]) -> bool {
    if right.len() != left.len() {
        return false;
    }
    let mut difference = 0_u8;
    for (a, b) in left.iter().zip(right.iter()) {
        difference |= a ^ b;
    }
    difference == 0
}

fn encode_hex(bytes: &[u8]) -> String {
    let mut output = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        output.push_str(&format!("{byte:02x}"));
    }
    output
}

pub(super) fn verify_package(
    file: &str,
    expected: &str,
    cancel: &Cancellation,
) -> Result<VerifyPayload, ProcessingError> {
    let mut handle = match OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(file)
    {
        Ok(handle) => handle,
        Err(error) => {
            let status = match error.kind() {
                std::io::ErrorKind::NotFound => "notFound",
                std::io::ErrorKind::PermissionDenied => "accessDenied",
                _ => "io",
            };
            return Ok(payload(status, Some(error.to_string())));
        }
    };
    let mut hasher = Sha256::new();
    let total = handle.metadata().map(|info| info.len()).unwrap_or(0);
    let mut bytes = 0_u64;
    let mut buffer = vec![0_u8; READ_BUFFER_SIZE];
    loop {
        cancel.check()?;
        let read = match handle.read(&mut buffer) {
            Ok(0) => break,
            Ok(read) => read,
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(error) => return Ok(payload("io", Some(error.to_string()))),
        };
        hasher.update(&buffer[..read]);
        bytes += read as u64;
        cancel.report(&crate::ByteProgress { bytes, total })?;
    }
    cancel.check()?;
    let actual: [u8; 32] = hasher.finalize().into();
    let Some(expected_bytes) = decode_hex(expected) else {
        return Ok(payload(
            "invalidExpected",
            Some("The expected hash is not a valid hexadecimal string.".to_owned()),
        ));
    };
    if !constant_time_equals(&actual, &expected_bytes) {
        return Ok(payload("mismatch", Some(MISMATCH_MESSAGE.to_owned())));
    }
    Ok(VerifyPayload {
        status: "ok".to_owned(),
        sha256: Some(encode_hex(&actual)),
        message: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::Cancellation;
    use std::fs;
    use std::sync::atomic::{AtomicI32, Ordering};

    fn no_cancel() -> Cancellation {
        Cancellation::default()
    }

    fn temp_path(name: &str) -> std::path::PathBuf {
        std::env::temp_dir()
            .join(format!("rust_updates_test_{}_{}", std::process::id(), name))
    }

    #[test]
    fn parses_gnu_bsd_and_rejects_duplicates_missing_oversized() {
        let hash = "A".repeat(64);
        assert_eq!(
            parse_checksum(&format!("{hash} *asset.zip"), "asset.zip").unwrap(),
            hash
        );
        assert_eq!(
            parse_checksum(&format!("{hash}  asset.zip\n"), "asset.zip").unwrap(),
            hash
        );
        assert_eq!(
            parse_checksum(&format!("SHA256 (asset.zip) = {hash}"), "asset.zip").unwrap(),
            hash
        );
        assert_eq!(
            parse_checksum(&format!("\u{FEFF}{hash}   asset.zip  "), "asset.zip").unwrap(),
            hash
        );
        assert_eq!(
            parse_checksum(&format!("{hash}  other.zip"), "asset.zip").unwrap_err(),
            "校验清单没有此更新包的 SHA-256，已拒绝安装。"
        );
        assert_eq!(
            parse_checksum(&format!("{hash}  asset.zip\n{hash}  asset.zip"), "asset.zip")
                .unwrap_err(),
            "校验清单包含重复产物，已拒绝安装。"
        );
        assert_eq!(
            parse_checksum(&"a".repeat(MAX_CHECKSUM_BYTES + 1), "asset.zip").unwrap_err(),
            "校验清单过大。"
        );
        assert_eq!(
            parse_checksum(
                &format!("sha256 (asset.zip) = {hash}"),
                "asset.zip"
            )
            .unwrap(),
            hash
        );
        assert!(parse_checksum(&format!("{hash}  ASSET.ZIP"), "asset.zip").is_err());
    }

    #[test]
    fn verifies_hash_ok_mismatch_and_missing_file() {
        let path = temp_path("hash_ok.bin");
        fs::write(&path, b"good").unwrap();
        let hash = encode_hex(&Sha256::digest(b"good")).to_ascii_uppercase();
        let result = verify_package(path.to_str().unwrap(), &hash, &no_cancel()).unwrap();
        assert_eq!(result.status, "ok");
        assert_eq!(
            result.sha256,
            Some(encode_hex(&Sha256::digest(b"good")))
        );
        let result = verify_package(
            path.to_str().unwrap(),
            &encode_hex(&Sha256::digest(b"other")),
            &no_cancel(),
        )
        .unwrap();
        assert_eq!(result.status, "mismatch");
        assert_eq!(result.message.as_deref(), Some(MISMATCH_MESSAGE));
        let result = verify_package(path.to_str().unwrap(), "abc", &no_cancel()).unwrap();
        assert_eq!(result.status, "invalidExpected");
        let result = verify_package(path.to_str().unwrap(), "abcd", &no_cancel()).unwrap();
        assert_eq!(result.status, "mismatch");
        let missing = temp_path("missing_hash.bin");
        let result = verify_package(missing.to_str().unwrap(), &hash, &no_cancel()).unwrap();
        assert_eq!(result.status, "notFound");
        let _ = fs::remove_file(&path);
        let _ = fs::remove_file(&missing);
    }

    static CANCEL_STATUS: AtomicI32 = AtomicI32::new(1);

    unsafe extern "C" fn cancel_callback(_context: *mut std::ffi::c_void) -> i32 {
        CANCEL_STATUS.load(Ordering::SeqCst)
    }

    #[test]
    fn verification_honors_cancellation() {
        let path = temp_path("hash_cancel.bin");
        fs::write(&path, b"cancel me").unwrap();
        CANCEL_STATUS.store(1, Ordering::SeqCst);
        let cancel = Cancellation {
            callback: Some(cancel_callback),
            ..Cancellation::default()
        };
        let result = verify_package(path.to_str().unwrap(), &"0".repeat(64), &cancel);
        assert!(matches!(result, Err(ProcessingError::Cancelled)));
        CANCEL_STATUS.store(1 << 20, Ordering::SeqCst);
        let _ = fs::remove_file(&path);
    }
}
