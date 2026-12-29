//! 扫描目录树：跳过已归类文件夹，保持与 C# OrientationSortService.Enumerate 相同的扩展名与跳过规则。

use serde::Deserialize;
use serde_json::{json, Value};
use std::path::{Path, PathBuf};

use crate::{Cancellation, ProcessingError};

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct EnumerateRequest {
    pub root: String,
    pub image_extensions: Vec<String>,
    pub video_extensions: Vec<String>,
    pub legacy_folders: Vec<String>,
    pub skip_suffixes: Vec<String>,
    pub horizontal_folder_name: String,
    pub vertical_folder_name: String,
}

fn lower(value: &str) -> String {
    value.to_lowercase()
}

fn trailing_digits_in_parens(name: &str) -> Option<usize> {
    let chars: Vec<(usize, char)> = name.char_indices().collect();
    let (last_idx, last) = *chars.last()?;
    let close = last;
    if close != ')' && close != '）' {
        return None;
    }
    let open = if close == ')' { '(' } else { '（' };
    let mut index = chars.len().saturating_sub(2);
    while index < chars.len() {
        let (_, ch) = chars[index];
        if ch == open {
            break;
        }
        if !ch.is_ascii_digit() {
            return None;
        }
        if index == 0 {
            return None;
        }
        index -= 1;
    }
    let (open_idx, open_ch) = *chars.get(index)?;
    if open_ch != open || open_idx + 1 >= last_idx {
        return None;
    }
    // 去掉括号前空白一并由调用方 trim 处理。
    Some(open_idx)
}

fn strip_duplicate_tail_once(name: &str) -> Option<String> {
    let trimmed = name.trim_end();
    if let Some(open_idx) = trailing_digits_in_parens(trimmed) {
        let prefix = trimmed[..open_idx].trim_end();
        return Some(prefix.to_owned());
    }
    let lowered = lower(trimmed);
    for tail in ["副本", "copy"] {
        let tail_lower = lower(tail);
        if lowered.ends_with(&tail_lower) {
            let without_tail = trimmed[..trimmed.len() - tail.len()].trim_end();
            // 匹配 \s*-\s* 前缀
            if let Some(before_dash) = without_tail.strip_suffix('-') {
                return Some(before_dash.trim_end().to_owned());
            }
        }
    }
    None
}

fn base_name(batch_name_or_path: &str) -> String {
    if batch_name_or_path.trim().is_empty() {
        return String::new();
    }
    let mut name = batch_name_or_path;
    if name.contains('\\') || name.contains('/') {
        let trimmed = name.trim_end_matches(['\\', '/']);
        name = trimmed.rsplit(['\\', '/']).next().unwrap_or(trimmed);
    }
    let name = name.trim();
    if name.is_empty() {
        return String::new();
    }
    let digit_count = name.chars().take_while(|ch| ch.is_ascii_digit()).count();
    if digit_count >= 4 && digit_count <= 6 {
        let boundary_ok = name.chars().nth(digit_count).map_or(true, |ch| !ch.is_ascii_digit());
        if boundary_ok {
            return name.chars().take(digit_count).collect();
        }
    }
    let mut stripped = name.to_owned();
    loop {
        match strip_duplicate_tail_once(&stripped) {
            Some(next) if next != stripped => stripped = next.trim_end().to_owned(),
            _ => break,
        }
    }
    if stripped.is_empty() {
        name.to_owned()
    } else {
        stripped
    }
}

fn eq_ignore_case(left: &str, right: &str) -> bool {
    left.to_lowercase() == right.to_lowercase()
}

fn is_category_folder(name: &str, parent_name: &str, request: &EnumerateRequest) -> bool {
    if request.legacy_folders.iter().any(|folder| eq_ignore_case(name, folder)) {
        return true;
    }
    if request.skip_suffixes.iter().any(|suffix| {
        let n = lower(name);
        let s = lower(suffix);
        n.ends_with(&s)
    }) {
        return true;
    }
    let base = base_name(parent_name);
    for extension in request.image_extensions.iter().chain(request.video_extensions.iter()) {
        let bare = extension.trim_start_matches('.');
        if eq_ignore_case(name, bare)
            || eq_ignore_case(name, &format!("{parent_name}{bare}"))
            || (!base.is_empty() && eq_ignore_case(name, &format!("{base}{bare}")))
        {
            return true;
        }
    }
    if !base.is_empty() && name.to_lowercase().starts_with(&base.to_lowercase()) {
        let base_chars = base.chars().count();
        let suffix: String = name.chars().skip(base_chars).collect();
        let suffix_lower = lower(&suffix);
        for bucket in [
            request.horizontal_folder_name.as_str(),
            request.vertical_folder_name.as_str(),
            "方版素材",
        ] {
            if suffix_lower.ends_with(&lower(bucket)) {
                return true;
            }
        }
    }
    false
}

fn file_extension(path: &Path) -> Option<String> {
    path.extension()
        .and_then(|value| value.to_str())
        .map(|value| format!(".{}", value.to_ascii_lowercase()))
}

pub(crate) fn run(
    request: EnumerateRequest,
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let root = PathBuf::from(&request.root);
    if !root.is_absolute() {
        return Err(ProcessingError::Failure("枚举根目录必须是绝对路径。".to_owned()));
    }
    let mut image_set = std::collections::HashSet::new();
    for extension in &request.image_extensions {
        image_set.insert(lower(extension));
    }
    let mut video_set = std::collections::HashSet::new();
    for extension in &request.video_extensions {
        video_set.insert(lower(extension));
    }

    let mut result: Vec<String> = Vec::new();
    let mut checked_files: usize = 0;
    let mut stack: Vec<PathBuf> = vec![root.clone()];
    while let Some(directory) = stack.pop() {
        cancel.check()?;
        let parent_name = directory
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or("")
            .to_owned();
        let entries = std::fs::read_dir(&directory).map_err(|error| {
            ProcessingError::Failure(format!("{}：目录枚举失败：{}", directory.display(), error))
        })?;
        let mut child_directories: Vec<PathBuf> = Vec::new();
        let mut child_files: Vec<PathBuf> = Vec::new();
        for entry in entries {
            cancel.check()?;
            let entry = entry.map_err(|error| {
                ProcessingError::Failure(format!("{}：目录枚举失败：{}", directory.display(), error))
            })?;
            let path = entry.path();
            let metadata = entry.metadata();
            let is_directory = match &metadata {
                Ok(metadata) => metadata.is_dir(),
                Err(_) => path.is_dir(),
            };
            let reparse = metadata.as_ref().map_or(false, |metadata| {
                #[cfg(windows)]
                {
                    use std::os::windows::fs::MetadataExt;
                    (metadata.file_attributes() & 0x400) != 0
                }
                #[cfg(not(windows))]
                {
                    let _ = metadata;
                    false
                }
            }) || entry.file_type().map_or(false, |kind| kind.is_symlink());
            if is_directory {
                let name = entry.file_name().to_string_lossy().into_owned();
                if reparse {
                    return Err(ProcessingError::Failure(format!("路径经过重解析点：{}", path.display())));
                }
                if !is_category_folder(&name, &parent_name, &request) {
                    child_directories.push(path);
                }
            } else {
                if reparse {
                    // 与旧版 SortManifestStore.CheckPath 一致：重解析文件交由上层拒绝。
                    return Err(ProcessingError::Failure(format!("路径经过重解析点：{}", path.display())));
                }
                child_files.push(path);
            }
        }
        for file in child_files {
            cancel.check()?;
            checked_files += 1;
            let ext = file_extension(&file).unwrap_or_default();
            if image_set.contains(&ext) || video_set.contains(&ext) {
                result.push(file.to_string_lossy().into_owned());
            }
        }
        // 保持旧实现语义：子目录全部压栈，顺序由上层最终排序决定。
        for child in child_directories {
            stack.push(child);
        }
    }
    result.sort_by(|left, right| lower(left).cmp(&lower(right)));
    Ok(json!({
        "files": result,
        "checkedFiles": checked_files,
    }))
}
