use crate::{Cancellation, ProcessingError};
use serde_json::{Value, json};
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

const MAX_BYTES: u64 = 64 * 1024 * 1024;

fn cache_path(payload: &Value) -> Result<&Path, ProcessingError> {
    payload["path"]
        .as_str()
        .map(Path::new)
        .filter(|p| p.is_absolute())
        .ok_or_else(|| ProcessingError::Failure("缓存路径须为绝对路径。".into()))
}

fn read_text(path: &Path) -> Option<String> {
    // 与 FileShare.ReadWrite 一致，打开后的长度与有界读取共同限制增长中的文件。
    let file = File::options().read(true).share_mode(3).open(path).ok()?;
    let size = file.metadata().ok()?.len();
    if !(1..=MAX_BYTES).contains(&size) {
        return None;
    }
    let mut text = String::with_capacity(size as usize);
    let bytes = file.take(MAX_BYTES + 1).read_to_string(&mut text).ok()?;
    if bytes == 0 || bytes as u64 > MAX_BYTES {
        return None;
    }
    if text.starts_with('\u{feff}') {
        text.remove(0);
    }
    Some(text)
}

pub(super) fn read(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let text = read_text(cache_path(&payload)?);
    Ok(json!({"text":text}))
}

fn save(path: &Path, data: &[u8]) -> std::io::Result<()> {
    static NONCE: AtomicU64 = AtomicU64::new(0);
    let parent = path.parent().ok_or(std::io::ErrorKind::InvalidInput)?;
    fs::create_dir_all(parent)?;
    let mut temp = PathBuf::from(path);
    let id = NONCE.fetch_add(1, Ordering::Relaxed);
    temp.as_mut_os_string()
        .push(format!(".{}.{id}.tmp", std::process::id()));
    let mut file = OpenOptions::new()
        .write(true)
        .create_new(true)
        .share_mode(0)
        .open(&temp)?;
    let written = file.write_all(data).and_then(|()| file.sync_all());
    drop(file);
    let result = written.and_then(|()| fs::rename(&temp, path));
    if result.is_err() {
        let _ = fs::remove_file(temp);
    }
    result
}

pub(super) fn write(
    payload: Value,
    data: &[u8],
    _: &Cancellation,
) -> Result<Value, ProcessingError> {
    let path = cache_path(&payload)?;
    let saved = !data.is_empty() && save(path, data).is_ok();
    Ok(json!({"saved":saved}))
}

pub(super) fn clear(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let path = cache_path(&payload)?;
    if path.is_file() {
        let _ = fs::remove_file(path);
    }
    Ok(json!({}))
}
