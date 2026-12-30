use super::error::{self, Err, R};
use super::win;
use std::sync::atomic::{AtomicBool, Ordering};

pub(crate) const LEGACY_BATCHES: &str = "_orientation_sort_batches";
pub(crate) const LEGACY_REPORTS: &str = "_orientation_sort_reports";
pub(crate) const LEGACY_LOCATIONS: &str = "_extension_sort_results";
pub(crate) const BATCH_FOLDER: &str = "_orientation_sort_batches";
pub(crate) const CURRENT_SCHEMA_VERSION: i32 = 3;
pub(crate) const LEGACY_FOLDERS: [&str; 3] = [LEGACY_BATCHES, LEGACY_REPORTS, LEGACY_LOCATIONS];

#[derive(Clone, Debug)]
pub(crate) struct Context {
    pub(crate) isolated: bool,
    pub(crate) test_root: String,
    pub(crate) app_data: String,
    pub(crate) local_app_data: String,
}

static OVERRIDE_WARNED: AtomicBool = AtomicBool::new(false);

fn is_white(s: &str) -> bool { s.chars().all(char::is_whitespace) }

fn trim_quotes(s: &str) -> &str { s.trim_matches('"') }

pub(crate) fn is_valid_override(full_path: &str) -> bool {
    let trimmed = win::trim_ending_separator(full_path);
    if trimmed.is_empty() || !win::is_fully_qualified(&trimmed) { return false; }
    let root = win::path_root(&trimmed);
    if root.is_empty() { return false; }
    if trimmed.eq_ignore_ascii_case(&win::trim_ending_separator(&root)) { return false; }
    win::file_name(&trimmed).eq_ignore_ascii_case("sorter-state")
}

pub(crate) fn resolve_test_root_path(ctx: &Context) -> Option<String> {
    if !ctx.isolated || is_white(&ctx.test_root) { return None; }
    match win::get_full_path(ctx.test_root.trim()) {
        Ok(p) => Some(win::trim_ending_separator(&p)),
        Err(_) => None,
    }
}

pub(crate) fn is_within_test_root(ctx: &Context, path: &str) -> bool {
    if !ctx.isolated || is_white(path) { return false; }
    let Some(root) = resolve_test_root_path(ctx) else { return false; };
    let Ok(full) = win::get_full_path(path) else { return false; };
    let full = win::trim_ending_separator(&full);
    let prefix = format!("{root}\\");
    if !full.to_lowercase().starts_with(&prefix.to_lowercase()) { return false; }
    let mut cursor = Some(full);
    while let Some(current) = cursor.clone() {
        if current.eq_ignore_ascii_case(&root) { break; }
        if let Some(a) = win::attrs_raw(&current) {
            if (a & win::FILE_ATTRIBUTE_REPARSE_POINT) != 0 { return false; }
        }
        cursor = win::directory_name(&current);
    }
    cursor.is_some() && win::attrs_raw(&root).map(|a| (a & win::FILE_ATTRIBUTE_REPARSE_POINT) == 0).unwrap_or(false)
}

fn warn_ignored(configured: &str, reason: &str) -> Option<String> {
    if OVERRIDE_WARNED.swap(true, Ordering::SeqCst) { return None; }
    Some(format!("忽略 MEDIATOOLS_SORTER_STATE={configured}：{reason}；已退回定版状态目录。"))
}

pub(crate) fn state_root_with_warning(ctx: &Context) -> R<(String, Option<String>)> {
    let configured = std::env::var("MEDIATOOLS_SORTER_STATE").ok();
    if ctx.isolated {
        let path = trim_quotes(configured.as_deref().unwrap_or("").trim()).to_owned();
        if !is_valid_override(&path) || !is_within_test_root(ctx, &path) {
            return Err(error::invalid("隔离模式需要 TestRoot 内有效的 sorter-state 目录，不回退到正式状态目录。"));
        }
        let checked = check_path(&ctx.test_root, &path, true)?;
        return Ok((checked, None));
    }
    if let Some(text) = configured.as_deref() {
        if !is_white(text) {
            let candidate = win::get_full_path(trim_quotes(text.trim()));
            match candidate {
                Ok(candidate) => {
                    if is_valid_override(&candidate) { return Ok((candidate, None)); }
                    let warning = warn_ignored(text, "必须是绝对路径、末段名为 sorter-state，且不能是驱动器根");
                    return Ok((default_root(ctx), warning));
                }
                Err(err) => {
                    let warning = warn_ignored(text, &err);
                    return Ok((default_root(ctx), warning));
                }
            }
        }
    }
    Ok((default_root(ctx), None))
}

pub(crate) fn state_root(ctx: &Context) -> R<String> {
    Ok(state_root_with_warning(ctx)?.0)
}

pub(crate) fn default_root(ctx: &Context) -> String {
    win::combine(&win::combine(&ctx.local_app_data, "MediaTools"), "sorter-state")
}

pub(crate) fn normalize_root(root: &str) -> R<String> {
    let full = win::get_full_path(root).map_err(|e| error::io(e))?;
    Ok(win::trim_ending_separator(&full).to_lowercase())
}

pub(crate) fn root_key(root: &str) -> R<String> {
    let normalized = normalize_root(root)?;
    let digest = win::sha256_bytes(normalized.as_bytes());
    Ok(digest[..16].to_owned())
}

pub(crate) fn for_root(ctx: &Context, root: &str) -> R<String> {
    let state = state_root(ctx)?;
    Ok(win::combine(&state, &root_key(root)?))
}

pub(crate) fn state_directory(ctx: &Context, root: &str, name: &str) -> R<String> {
    let path = win::combine(&for_root(ctx, root)?, name);
    if ctx.isolated { check_state_path(ctx, &path) } else { Ok(path) }
}

pub(crate) fn report_root(ctx: &Context) -> R<String> {
    let app_data = if ctx.isolated { win::combine(&ctx.test_root, "Roaming") } else { ctx.app_data.clone() };
    if is_white(&app_data) { return Err(error::io("无法定位 AppData 目录，整理报告未生成。")); }
    report_check(ctx, &win::combine(&win::combine(&app_data, "MediaTools"), "reports"))
}

pub(crate) fn report_for_date(ctx: &Context, year: i32, month: u32, day: u32) -> R<String> {
    let dir = format!("{year:04}{month:02}{day:02}");
    report_check(ctx, &win::combine(&report_root(ctx)?, &dir))
}

pub(crate) fn report_today(ctx: &Context) -> R<String> {
    let now = win::local_now();
    report_for_date(ctx, now.year, now.month, now.day)
}

pub(crate) fn report_ensure_directory(ctx: &Context, directory: &str) -> R<String> {
    let checked = report_check(ctx, directory)?;
    std::fs::create_dir_all(&checked).map_err(|e| {
        if e.kind() == std::io::ErrorKind::PermissionDenied { error::unauthorized(e.to_string()) } else { error::io(e.to_string()) }
    })?;
    report_check(ctx, &checked)
}

pub(crate) fn report_ensure_today(ctx: &Context) -> R<String> {
    let today = report_today(ctx)?;
    report_ensure_directory(ctx, &today)
}

pub(crate) fn report_new_path(ctx: &Context, directory: &str, prefix: &str, extension: &str) -> R<String> {
    let now = win::local_now();
    let stamp = format!("{}_{}", now.stamp_underscore(), win::guid_n());
    let name = format!("{prefix}_{stamp}{extension}");
    report_check(ctx, &win::combine(directory, &name))
}

pub(crate) fn report_check(ctx: &Context, path: &str) -> R<String> {
    let full = absolute_path(Some(path))?;
    if ctx.isolated { return check_path(&ctx.test_root, &full, true); }
    let mut current = Some(full.clone());
    while let Some(cursor) = current {
        if cursor.is_empty() { break; }
        if let Some(a) = win::attrs_raw(&cursor) {
            if (a & win::FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                return Err(error::io(format!("报告路径经过重解析点：{cursor}")));
            }
        }
        current = win::directory_name(&cursor);
    }
    Ok(full)
}

pub(crate) fn absolute_path(path: Option<&str>) -> R<String> {
    let raw = path.unwrap_or("");
    let reject = || error::io(format!("路径必须是普通绝对路径：{raw}"));
    if is_white(raw) || !win::is_fully_qualified(raw) || raw.starts_with("\\\\?\\") || raw.starts_with("\\\\.\\") {
        return Err(reject());
    }
    let full = win::get_full_path(raw).map_err(|_| reject())?;
    let volume = win::path_root(&full);
    if volume.is_empty() { return Err(error::io(format!("路径缺少卷根目录：{raw}"))); }
    for component in full[volume.len()..].split(['\\', '/']).filter(|p| !p.is_empty()) {
        if component.ends_with(' ') || component.ends_with('.') || component.contains(':') {
            return Err(error::io(format!("拒绝存在路径别名或备用数据流的路径：{raw}")));
        }
    }
    Ok(win::trim_ending_separator(&full))
}

pub(crate) fn same_path(left: &str, right: &str) -> R<bool> {
    let l = win::get_full_path(left).map_err(|e| error::io(e))?;
    let r = win::get_full_path(right).map_err(|e| error::io(e))?;
    Ok(l.eq_ignore_ascii_case(&r))
}

fn check_no_reparse(path: &str) -> R<()> {
    let mut leaf = true;
    let mut current = Some(path.to_owned());
    while let Some(cursor) = current {
        if cursor.is_empty() { break; }
        if let Some(a) = win::attrs_raw(&cursor) {
            if (a & win::FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                return Err(error::io(format!("路径经过重解析点：{cursor}")));
            }
            if !leaf && (a & win::FILE_ATTRIBUTE_DIRECTORY) == 0 {
                return Err(error::io(format!("父路径不是目录：{cursor}")));
            }
        }
        leaf = false;
        current = win::directory_name(&cursor);
    }
    Ok(())
}

pub(crate) fn canonical_root(root: Option<&str>) -> R<String> {
    let root = absolute_path(root)?;
    check_no_reparse(&root)?;
    match win::attrs_raw(&root) {
        Some(a) if (a & win::FILE_ATTRIBUTE_DIRECTORY) != 0 => Ok(root),
        _ => Err(error::io(format!("整理根目录不存在：{root}"))),
    }
}

pub(crate) fn check_path(root: &str, path: &str, allow_batch: bool) -> R<String> {
    let root = absolute_path(Some(root))?;
    let full = absolute_path(Some(path))?;
    let root_low = root.to_lowercase();
    let full_low = full.to_lowercase();
    let relative = if full_low == root_low {
        ".".to_owned()
    } else if full_low.starts_with(&format!("{root_low}\\")) || full_low.starts_with(&format!("{root_low}/")) {
        full[root.len()..].trim_start_matches(['\\', '/']).to_owned()
    } else {
        full.clone()
    };
    if relative == "." || relative == ".." || win::is_fully_qualified(&relative)
        || relative.starts_with("..\\") || relative.starts_with("../")
    {
        return Err(error::io(format!("路径越出整理根目录或指向根目录：{path}")));
    }
    if !allow_batch {
        for part in relative.split(['\\', '/']).filter(|p| !p.is_empty()) {
            if LEGACY_FOLDERS.iter().any(|name| part.eq_ignore_ascii_case(name)) {
                return Err(error::io(format!("文件动作不能指向素材根内的内部/批次目录：{path}")));
            }
        }
    }
    check_no_reparse(&full)?;
    Ok(full)
}

pub(crate) fn check_state_path(ctx: &Context, path: &str) -> R<String> {
    let full = absolute_path(Some(path))?;
    let state = absolute_path(Some(&state_root(ctx)?))?;
    let state_low = state.to_lowercase();
    let full_low = full.to_lowercase();
    if full_low == state_low || !(full_low.starts_with(&format!("{state_low}\\")) || full_low.starts_with(&format!("{state_low}/"))) {
        return Err(error::io(format!("状态路径越出应用数据目录：{path}")));
    }
    check_no_reparse(&full)?;
    Ok(full)
}

pub(crate) fn require_absent(path: &str) -> R<()> {
    if win::attrs_raw(path).is_some() {
        return Err(error::io(format!("同名路径已存在，拒绝覆盖：{path}")));
    }
    Ok(())
}

pub(crate) fn read_identity(path: &str) -> R<(i64, String)> {
    win::read_identity(path).map_err(|e| if e.starts_with("文件缺失") { error::io(e) } else { error::io(e) })
}

pub(crate) fn read_identity_or_absent(path: &str) -> R<Option<(i64, String)>> {
    if win::attrs_raw(path).is_none() { return Ok(None); }
    read_identity(path).map(Some)
}

pub(crate) fn require_identity(path: &str, rename_id: Option<&str>, length: i64, sha256: &str) -> R<()> {
    let actual = match rename_id {
        Some(_) => win::rename_identity(path).map_err(error::io)?,
        None => read_identity(path)?,
    };
    let expected_sha = rename_id.unwrap_or(sha256);
    if actual.0 != length || actual.1 != expected_sha {
        return Err(error::io(format!("文件内容已变化，拒绝操作：{path}")));
    }
    Ok(())
}

pub(crate) fn require_source_identity(path: &str, source_length: Option<i64>, source_sha: Option<&str>, length: i64, sha256: &str) -> R<()> {
    let actual = read_identity(path)?;
    if actual.0 != source_length.unwrap_or(length) || actual.1 != source_sha.unwrap_or(sha256) {
        return Err(error::io(format!("原件内容已变化，拒绝操作：{path}")));
    }
    Ok(())
}

#[derive(Clone, Debug)]
pub(crate) struct LocationInfo {
    pub(crate) path: String,
    pub(crate) kind: &'static str,
    pub(crate) root: String,
    pub(crate) root_key: String,
}

fn is_lower_hex(s: &str) -> bool {
    s.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn valid_batch_stamp(text: &str) -> bool {
    if text.len() != 15 || text.as_bytes()[8] != b'-' { return false; }
    let digits: String = text.chars().filter(|c| *c != '-').collect();
    if digits.len() != 14 || !digits.bytes().all(|b| b.is_ascii_digit()) { return false; }
    let num = |a: usize, b: usize| digits[a..b].parse::<u32>().unwrap_or(0);
    let year = num(0, 4) as i32; let month = num(4, 6); let day = num(6, 8);
    let hour = num(8, 10); let minute = num(10, 12); let second = num(12, 14);
    if !(1..=12).contains(&month) || hour > 23 || minute > 59 || second > 59 { return false; }
    let leap = (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
    let dim = match month { 1 | 3 | 5 | 7 | 8 | 10 | 12 => 31, 4 | 6 | 9 | 11 => 30, 2 => if leap { 29 } else { 28 }, _ => 0 };
    day >= 1 && day <= dim
}

pub(crate) fn resolve_location(ctx: &Context, path: Option<&str>) -> R<LocationInfo> {
    let path = absolute_path(path)?;
    if ctx.isolated {
        let input = win::combine(&ctx.test_root, "SorterInput");
        let expected = state_directory(ctx, &input, "batches")?;
        let batch = win::directory_name(&path);
        let container = batch.as_deref().and_then(win::directory_name);
        let actual_container = container.clone().unwrap_or_default();
        if !is_within_test_root(ctx, &path) || !actual_container.eq_ignore_ascii_case(&expected) {
            return Err(error::io("隔离撤销只允许 SorterInput 的状态清单。"));
        }
    }
    if win::file_name(&path) != "manifest.json" {
        return Err(error::io("记录文件名必须是 manifest.json。"));
    }
    let batch = win::directory_name(&path).ok_or_else(|| error::io("记录不在批次目录中。"))?;
    let container = win::directory_name(&batch).ok_or_else(|| error::io("记录不在批次目录中。"))?;
    let name = win::file_name(&batch);
    if name.len() != 48 || name.as_bytes()[15] != b'-'
        || !valid_batch_stamp(&name[..15]) || !(name.len() - 16 == 32)
        || !is_lower_hex(&name[16..])
    {
        return Err(error::io("批次目录名无效。"));
    }
    let container_name = win::file_name(&container);
    if container_name.eq_ignore_ascii_case("batches") {
        let key_dir = win::directory_name(&container).ok_or_else(|| error::io("记录不在 sorter-state 批次目录中。"))?;
        let state = win::directory_name(&key_dir).ok_or_else(|| error::io("记录不在 sorter-state 批次目录中。"))?;
        if !win::file_name(&state).eq_ignore_ascii_case("sorter-state") {
            return Err(error::io("记录不在 sorter-state 批次目录中。"));
        }
        let key = win::file_name(&key_dir);
        if key.len() != 16 || !is_lower_hex(&key) { return Err(error::io("状态目录索引无效。")); }
        check_state_path(ctx, &path)?;
        return Ok(LocationInfo { path, kind: "state", root: String::new(), root_key: key });
    }
    if container_name.eq_ignore_ascii_case(BATCH_FOLDER) {
        let root = win::directory_name(&container).ok_or_else(|| error::io("记录不在批次目录中。"))?;
        let root = canonical_root(Some(&root))?;
        check_path(&root, &path, true)?;
        return Ok(LocationInfo { path, kind: "legacy", root, root_key: String::new() });
    }
    Err(error::io("记录不在批次目录中。"))
}

pub(crate) fn lock_target(ctx: &Context, path: &str, suffix: &str) -> R<String> {
    let location = resolve_location(ctx, Some(path))?;
    let lock_path = format!("{path}{suffix}");
    if location.kind == "state" { check_state_path(ctx, &lock_path) } else { check_path(&location.root, &lock_path, true) }
}

pub(crate) fn require_isolated_input_root(ctx: &Context, root: &str) -> R<()> {
    if ctx.isolated {
        let full = win::get_full_path(root).unwrap_or_else(|_| root.to_owned());
        let expected = win::combine(&ctx.test_root, "SorterInput");
        if !win::is_fully_qualified(root)
            || !is_within_test_root(ctx, root)
            || !win::trim_ending_separator(&full).eq_ignore_ascii_case(&win::trim_ending_separator(&expected))
        {
            return Err(error::io("隔离模式只允许扫描和整理固定 TestRoot/SorterInput 样本目录。"));
        }
    }
    Ok(())
}

pub(crate) fn report_matches_expected(ctx: &Context, path: &str) -> bool {
    let _ = ctx;
    let _ = path;
    false
}

#[allow(dead_code)]
pub(crate) fn _unused() -> Err { error::io("") }
