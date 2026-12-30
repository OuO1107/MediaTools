use super::error::{self, Err, R};
use super::json::{parse_json, to_json, J};
use super::manifest;
use super::paths::{self, Context, LEGACY_LOCATIONS};
use super::undo::{check_cancelled, UndoResultData};
use super::win::{self, Handle, CREATE_NEW, GENERIC_READ, GENERIC_WRITE, OPEN_ALWAYS, OPEN_EXISTING, SHARE_READ};
use crate::Cancellation;
use std::io::{Read, Write};

#[derive(Clone, Debug)]
pub(crate) struct Outcome {
    pub(crate) source: String,
    pub(crate) target: String,
    pub(crate) copied: bool,
    pub(crate) move_method: String,
    pub(crate) retained_copy: bool,
    pub(crate) cancelled: bool,
    pub(crate) archive: String,
    pub(crate) error: String,
}

fn outcome_to_json(outcome: &Outcome) -> J {
    J::obj(vec![
        ("Source", J::Str(outcome.source.clone())),
        ("Target", J::Str(outcome.target.clone())),
        ("Copied", J::Bool(outcome.copied)),
        ("MoveMethod", J::Str(outcome.move_method.clone())),
        ("RetainedCopy", J::Bool(outcome.retained_copy)),
        ("Cancelled", J::Bool(outcome.cancelled)),
        ("Archive", J::Str(outcome.archive.clone())),
        ("Error", J::Str(outcome.error.clone())),
    ])
}

fn outcomes_json(outcomes: &[Outcome]) -> J {
    J::Arr(outcomes.iter().map(outcome_to_json).collect())
}

fn temp_for(ctx: &Context, path: &str) -> R<String> {
    paths::check_state_path(ctx, &format!("{path}.tmp-{}", win::guid_n()))
}

pub(crate) fn begin_prepare(ctx: &Context, root: &str, outcomes: &[Outcome]) -> R<(String, String, String)> {
    let locations = paths::state_directory(ctx, root, "locations")?;
    let directory = paths::check_state_path(ctx, &locations)?;
    std::fs::create_dir_all(&directory).map_err(|e| error::io(e.to_string()))?;
    let now = win::local_now();
    let path = win::combine(&directory, &format!("pending-{}-{}.json", now.stamp_hms(), win::guid_n()));
    let record = J::obj(vec![
        ("SchemaVersion", J::num_i(1)),
        ("RecordType", J::Str("ExtensionSortIntent".to_owned())),
        ("UndoSupported", J::Bool(false)),
        ("Root", J::Str(root.to_owned())),
        ("CreatedAt", J::RawString(now.iso_offset())),
        ("State", J::Str("Pending".to_owned())),
        ("Files", outcomes_json(outcomes)),
    ]);
    let json = to_json(&record, false);
    let temp_path = temp_for(ctx, &path)?;
    Ok((path, json, temp_path))
}

pub(crate) fn save_build(ctx: &Context, root: &str, pending: &str, outcomes: &[Outcome], success: bool,
    message: &str, cancelled: bool, enumeration_errors: &[String]) -> R<(String, String, String)> {
    let pending_checked = paths::check_state_path(ctx, pending)?;
    let pending_name = win::file_name(&pending_checked);
    let suffix = pending_name.strip_prefix("pending-").unwrap_or(&pending_name);
    let locations = paths::state_directory(ctx, root, "locations")?;
    let path = win::combine(&locations, &format!("results-{suffix}"));
    let mut entries: Vec<J> = Vec::new();
    for item in outcomes {
        if item.retained_copy {
            entries.push(J::obj(vec![
                ("Kind", J::Str("Copy".to_owned())),
                ("Source", J::Str(item.source.clone())),
                ("Target", J::Str(item.target.clone())),
                ("State", J::Str("Applied".to_owned())),
                ("UndoState", J::Str("None".to_owned())),
            ]));
        }
        if !item.archive.is_empty() {
            entries.push(J::obj(vec![
                ("Kind", J::Str("Archive".to_owned())),
                ("Source", J::Str(item.source.clone())),
                ("Target", J::Str(item.archive.clone())),
                ("State", J::Str("Applied".to_owned())),
                ("UndoState", J::Str("None".to_owned())),
            ]));
        }
    }
    let now = win::local_now();
    let record = J::obj(vec![
        ("SchemaVersion", J::num_i(1)),
        ("RecordType", J::Str("ExtensionSortResult".to_owned())),
        ("UndoSupported", J::Bool(true)),
        ("Root", J::Str(root.to_owned())),
        ("CreatedAt", J::RawString(now.iso_offset())),
        ("State", J::Str(if success { "Completed" } else { "Interrupted" }.to_owned())),
        ("Message", J::Str(message.to_owned())),
        ("Cancelled", J::Bool(cancelled)),
        ("Entries", J::Arr(entries)),
        ("Files", outcomes_json(outcomes)),
        ("Errors", J::Arr(enumeration_errors.iter().cloned().map(J::Str).collect())),
    ]);
    let json = to_json(&record, false);
    let temp_path = temp_for(ctx, &path)?;
    Ok((path, json, temp_path))
}

#[derive(Clone)]
struct Record {
    path: String,
    root: String,
    in_state_root: bool,
    undo_supported: bool,
    state: String,
    node: J,
}

fn try_string(node: &J, name: &str) -> Option<String> {
    match node.get(name) { Some(J::Str(v)) => Some(v.clone()), _ => None }
}
fn try_int(node: &J, name: &str) -> Option<i32> {
    match node.get(name) { Some(J::Num(v)) => v.parse::<i32>().ok(), _ => None }
}
fn try_bool(node: &J, name: &str) -> Option<bool> {
    match node.get(name) { Some(J::Bool(v)) => Some(*v), _ => None }
}

fn entries_node(record: &Record) -> Option<&Vec<J>> {
    record.node.get("Entries").and_then(|v| v.as_arr())
}

fn load_record(ctx: &Context, path: Option<&str>) -> R<Record> {
    let path = paths::absolute_path(path)?;
    let file_name = win::file_name(&path);
    let lower_name = file_name.to_lowercase();
    if !(lower_name.starts_with("results-") && lower_name.ends_with(".json")) {
        return Err(error::io(format!("位置记录文件名无效：{path}")));
    }
    match win::attrs_raw(&path) {
        Some(a) if (a & win::FILE_ATTRIBUTE_DIRECTORY) == 0 => {}
        _ => return Err(error::io(format!("整理记录不存在：{path}"))),
    }
    let handle = Handle::open(&path, GENERIC_READ, SHARE_READ | 0x2, OPEN_EXISTING, 0)
        .map_err(|code| error::io(win::format_win32_error(code)))?;
    let mut file = handle.into_file();
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes).map_err(|e| error::io(e.to_string()))?;
    let node = parse_json(&bytes).map_err(error::json)?;
    if node.as_obj().is_none() { return Err(error::io("整理记录必须是 JSON 对象。")); }
    if try_string(&node, "RecordType").as_deref() != Some("ExtensionSortResult") {
        return Err(error::io("整理记录类型无效。"));
    }
    if try_int(&node, "SchemaVersion") != Some(1) { return Err(error::io("未知整理记录版本。")); }
    let undo_supported = try_bool(&node, "UndoSupported").ok_or_else(|| error::io("整理记录缺少撤销支持标记。"))?;
    let declared_root = match try_string(&node, "Root") {
        Some(v) if !v.chars().all(char::is_whitespace) => v,
        _ => return Err(error::io("整理记录缺少素材根目录。")),
    };
    let root = paths::canonical_root(Some(&declared_root))?;
    if ctx.isolated && !paths::is_within_test_root(ctx, &root) {
        return Err(error::io("隔离模式只允许撤销测试目录内的整理记录。"));
    }
    let directory = win::directory_name(&path).ok_or_else(|| error::io("整理记录缺少目录。"))?;
    let locations = paths::state_directory(ctx, &root, "locations")?;
    let parent_name = win::directory_name(&directory).map(|p| win::file_name(&p)).unwrap_or_default();
    let in_state_root = paths::same_path(&directory, &locations)?
        && parent_name.eq_ignore_ascii_case(&paths::root_key(&root)?);
    if in_state_root {
        paths::check_state_path(ctx, &path)?;
    } else {
        if !paths::same_path(&directory, &win::combine(&root, LEGACY_LOCATIONS))? {
            return Err(error::io(format!("整理记录不在该素材根的位置记录目录中：{path}")));
        }
        paths::check_path(&root, &path, true)?;
    }
    let state = try_string(&node, "State").ok_or_else(|| error::io("整理记录缺少状态。"))?;
    let entries = match node.get("Entries") { Some(J::Arr(items)) => items, _ => return Err(error::io("整理记录缺少动作列表。")) };
    match node.get("Files") { Some(J::Arr(_)) => {}, _ => return Err(error::io("整理记录缺少文件列表。")) };
    for item in entries {
        if item.as_obj().is_none() { return Err(error::io("整理记录动作格式无效。")); }
        let kind = try_string(item, "Kind");
        let source = try_string(item, "Source");
        let target = try_string(item, "Target");
        let entry_state = try_string(item, "State");
        let undo_state = try_string(item, "UndoState");
        let (Some(kind), Some(source), Some(target), Some(entry_state), Some(undo_state)) = (kind, source, target, entry_state, undo_state)
        else { return Err(error::io("整理记录动作字段缺失。")); };
        if !matches!(kind.as_str(), "Archive" | "Copy") { return Err(error::io(format!("未知整理动作：{kind}"))); }
        if !matches!(entry_state.as_str(), "Applied" | "NotApplied" | "Pending") { return Err(error::io("整理动作状态无效。")); }
        if !matches!(undo_state.as_str(), "None" | "Pending" | "Applied" | "Skipped") { return Err(error::io("撤销动作状态无效。")); }
        let source_path = paths::check_path(&root, &source, false)?;
        let target_path = paths::check_path(&root, &target, false)?;
        if paths::same_path(&source_path, &target_path)? { return Err(error::io("记录的源与目标相同。")); }
    }
    Ok(Record { path, root, in_state_root, undo_supported, state, node })
}

fn has_pending(record: &Record) -> bool {
    entries_node(record).map(|entries| entries.iter().any(|item| {
        try_string(item, "State").as_deref() == Some("Pending") || try_string(item, "UndoState").as_deref() == Some("Pending")
    })).unwrap_or(false)
}

fn undoable_entries(record: &Record) -> bool {
    entries_node(record).map(|entries| entries.iter().any(|item| {
        try_string(item, "Kind").as_deref() == Some("Archive")
            && try_string(item, "State").as_deref() == Some("Applied")
            && try_string(item, "UndoState").map(|s| s != "Applied").unwrap_or(false)
    })).unwrap_or(false)
}

fn build_message(restored: i32, skipped: &[String]) -> String {
    let mut text = if restored > 0 {
        if !skipped.is_empty() {
            format!("撤销完成：已移回 {restored} 个文件，跳过 {} 项（不覆盖、不删除）。", skipped.len())
        } else {
            format!("撤销完成：已把 {restored} 个文件移回原位。")
        }
    } else if !skipped.is_empty() {
        format!("撤销完成：没有文件被移回，跳过 {} 项（不覆盖、不删除）。", skipped.len())
    } else {
        "本批次没有可撤销的动作，未修改任何文件。".to_owned()
    };
    if !skipped.is_empty() {
        text.push('\n');
        text.push_str(&skipped.iter().map(|item| format!("· {item}")).collect::<Vec<_>>().join("\n"));
        text.push_str("\n处理冲突后可再次点击「一键撤销」重试剩余项。");
    }
    text
}

fn save_record(ctx: &Context, record: &mut Record) -> R<()> {
    let temporary = format!("{}.tmp-{}", record.path, win::guid_n());
    if record.in_state_root { paths::check_state_path(ctx, &temporary)?; }
    else { paths::check_path(&record.root, &temporary, true)?; }
    let json = to_json(&record.node, true);
    let handle = Handle::open(&temporary, GENERIC_WRITE, 0, CREATE_NEW, 0)
        .map_err(|code| error::io(win::format_win32_error(code)))?;
    let mut file = handle.into_file();
    file.write_all(json.as_bytes()).map_err(|e| error::io(e.to_string()))?;
    file.flush().map_err(|e| error::io(e.to_string()))?;
    file.sync_all().map_err(|e| error::io(e.to_string()))?;
    drop(file);
    let mut published = false;
    let mut last_code = 0u32;
    for attempt in 0..=5 {
        if record.in_state_root { paths::check_state_path(ctx, &temporary)?; paths::check_state_path(ctx, &record.path)?; }
        else { paths::check_path(&record.root, &temporary, true)?; paths::check_path(&record.root, &record.path, true)?; }
        let result = if win::attrs_raw(&record.path).is_some() {
            win::move_file_replace(&temporary, &record.path)
        } else {
            win::move_file_no_replace(&temporary, &record.path)
        };
        match result {
            Ok(()) => { published = true; break; }
            Err(code) => {
                last_code = code;
                if attempt < 5 && matches!(code & 0xffff, 32 | 33 | 1175) {
                    std::thread::sleep(std::time::Duration::from_millis(50));
                    continue;
                }
                break;
            }
        }
    }
    if !published {
        if win::attrs_raw(&temporary).is_some() { let _ = win::delete_file_win(&temporary); }
        return Err(error::io(win::format_win32_error(last_code)));
    }
    Ok(())
}

fn path_exists(path: &str) -> bool { win::attrs_raw(path).is_some() }
fn is_regular_file(path: &str) -> bool {
    win::attrs_raw(path).map(|a| (a & (win::FILE_ATTRIBUTE_DIRECTORY | win::FILE_ATTRIBUTE_REPARSE_POINT)) == 0).unwrap_or(false)
}

fn move_back(root: &str, source: &str, target: &str) -> R<()> {
    paths::check_path(root, source, false)?;
    paths::check_path(root, target, false)?;
    match win::move_file_no_replace(target, source) {
        Ok(()) => {}
        Err(17) => return Err(error::io("原位置与目标不在同一卷，未自动跨卷移回，文件保留在目标位置")),
        Err(code) => return Err(error::io(win::format_win32_error(code))),
    }
    if !(win::attrs_raw(source).map(|a| (a & win::FILE_ATTRIBUTE_DIRECTORY) == 0).unwrap_or(false)) || path_exists(target) {
        return Err(error::io(format!("移回后复核失败，请人工核对：{source}")));
    }
    Ok(())
}

pub(crate) fn can_undo_ctx(ctx: &Context, path: Option<&str>) -> (bool, String) {
    let result = (|| -> R<String> {
        let record = load_record(ctx, path)?;
        if !record.undo_supported { return Ok("旧版本位置记录不支持撤销。".to_owned()); }
        if record.state == "Undone" { return Ok("本批次已经撤销。".to_owned()); }
        if !matches!(record.state.as_str(), "Completed" | "Interrupted" | "Undoing" | "UndoStopped") {
            return Ok("本批次尚未结束。".to_owned());
        }
        if has_pending(&record) { return Ok("存在未确认的动作，请保留记录人工核对。".to_owned()); }
        if !undoable_entries(&record) { return Ok("本批次没有可撤销的动作。".to_owned()); }
        Ok(String::new())
    })();
    match result {
        Ok(reason) => (reason.is_empty(), reason),
        Err(err) => (false, format!("整理记录不可撤销：{}", err.message())),
    }
}

pub(crate) fn undo(ctx: &Context, record_path: Option<&str>, cancel: &Cancellation) -> (UndoResultData, Vec<String>) {
    let original_path = record_path.unwrap_or("").to_owned();
    let mut result = UndoResultData { success: false, message: String::new(), restored_count: 0, skipped_count: 0,
        rotation_restored_count: 0, skipped_items: Vec::new(), manifest_path: original_path.clone() };
    let mut logs: Vec<String> = Vec::new();
    let mut record: Option<Record> = None;
    let mut skipped: Vec<String> = Vec::new();
    let mut early_return = false;
    let outcome = (|| -> R<()> {
        if record_path.map(|p| p.chars().all(char::is_whitespace)).unwrap_or(true) {
            return Err(error::io("缺少整理记录路径。"));
        }
        let loaded = load_record(ctx, record_path)?;
        result.manifest_path = loaded.path.clone();
        let path_for_load = loaded.path.clone();
        let mut current = loaded;
        record = Some(current.clone());
        // Acquire lock for the whole undo operation.
        let lock_path = format!("{}.lock", current.path);
        if current.in_state_root { paths::check_state_path(ctx, &lock_path)?; }
        else { paths::check_path(&current.root, &lock_path, true)?; }
        let _lock = Handle::open(&lock_path, GENERIC_READ | GENERIC_WRITE, 0, OPEN_ALWAYS, 0)
            .map_err(|code| error::io(win::format_win32_error(code)))?;
        current = load_record(ctx, Some(&path_for_load))?;
        record = Some(current.clone());
        if !current.undo_supported { return Err(error::io("旧版本位置记录不支持撤销，未修改任何文件。")); }
        if current.state == "Undone" {
            result.success = true;
            result.message = "本批次已经撤销，未修改任何文件。".to_owned();
            early_return = true;
            return Ok(());
        }
        if !matches!(current.state.as_str(), "Completed" | "Interrupted" | "Undoing" | "UndoStopped") {
            return Err(error::io("本批次尚未结束，不能撤销。"));
        }
        if has_pending(&current) {
            return Err(error::io("存在未确认的动作，不能自动撤销；请保留记录人工核对。"));
        }
        check_cancelled(cancel)?;
        if !undoable_entries(&current) {
            result.success = true;
            result.message = "本批次没有可撤销的动作，未修改任何文件。".to_owned();
            early_return = true;
            return Ok(());
        }
        current.state = "Undoing".to_owned();
        current.node.set_str("State", "Undoing");
        save_record(ctx, &mut current)?;
        record = Some(current.clone());
        let mut index = entries_node(&current).map(|e| e.len() as i64 - 1).unwrap_or(-1);
        while index >= 0 {
            check_cancelled(cancel)?;
            let idx = index as usize;
            let item_clone = entries_node(&current).and_then(|e| e.get(idx)).cloned()
                .ok_or_else(|| error::io("整理记录动作格式无效。"))?;
            if item_clone.as_obj().is_none() { return Err(error::io("整理记录动作格式无效。")); }
            let kind = match try_string(&item_clone, "Kind") { Some(v) => v, None => { index -= 1; continue; } };
            if kind != "Archive" { index -= 1; continue; }
            let entry_state = match try_string(&item_clone, "State") { Some(v) => v, None => { index -= 1; continue; } };
            if entry_state != "Applied" { index -= 1; continue; }
            let undo_state = match try_string(&item_clone, "UndoState") { Some(v) => v, None => { index -= 1; continue; } };
            if undo_state == "Applied" { index -= 1; continue; }
            let source = try_string(&item_clone, "Source");
            let target = try_string(&item_clone, "Target");
            let (Some(source), Some(target)) = (source, target)
            else { return Err(error::io("整理记录动作缺少路径。")); };
            let skip_reason = (|| -> R<Option<String>> {
                let source_path = paths::check_path(&current.root, &source, false)?;
                let target_path = paths::check_path(&current.root, &target, false)?;
                if !path_exists(&target_path) {
                    return Ok(Some(format!("分类后的目标文件已不存在，无法移回：{target_path}")));
                }
                if !is_regular_file(&target_path) {
                    return Ok(Some(format!("分类后的目标不是普通文件，跳过：{target_path}")));
                }
                if path_exists(&source_path) {
                    return Ok(Some(format!("原位置已有文件，未覆盖：{source_path}")));
                }
                let parent = win::directory_name(&source_path).ok_or_else(|| error::io(format!("原件路径缺少父目录：{source_path}")))?;
                std::fs::create_dir_all(&parent).map_err(|e| error::io(e.to_string()))?;
                paths::check_path(&current.root, &source_path, false)?;
                if path_exists(&source_path) {
                    return Ok(Some(format!("原位置已有文件，未覆盖：{source_path}")));
                }
                move_back(&current.root, &source_path, &target_path)?;
                Ok(None)
            })();
            let skip_reason = match skip_reason {
                Ok(reason) => reason,
                Err(err) => {
                    if matches!(err, Err::Io(_) | Err::Unauthorized(_) | Err::Win32(_, _) | Err::Arg(_, _) | Err::NotSupported(_)) {
                        Some(format!("未能移回原位：{source}：{}", err.message()))
                    } else { return Err(err); }
                }
            };
            let entry_mut = current.node.as_obj_mut().and_then(|props| props.iter_mut().find(|(k, _)| k == "Entries"))
                .and_then(|(_, v)| v.as_arr_mut()).and_then(|arr| arr.get_mut(idx));
            let Some(entry_mut) = entry_mut else { return Err(error::io("整理记录动作格式无效。")); };
            if skip_reason.is_none() {
                entry_mut.set_str("UndoState", "Applied");
                entry_mut.remove("UndoError");
                result.restored_count += 1;
                logs.push(format!("已移回原位：{source}"));
            } else {
                let reason = skip_reason.unwrap();
                entry_mut.set_str("UndoState", "Skipped");
                entry_mut.set_str("UndoError", &reason);
                result.skipped_count += 1;
                result.skipped_items.push(reason.clone());
                skipped.push(reason.clone());
                logs.push(format!("已跳过：{reason}"));
            }
            save_record(ctx, &mut current)?;
            record = Some(current.clone());
            index -= 1;
        }
        let remaining = undoable_entries(&current);
        let new_state = if remaining { "UndoStopped" } else { "Undone" };
        current.state = new_state.to_owned();
        current.node.set_str("State", new_state);
        let message = build_message(result.restored_count, &skipped);
        current.node.set_str("UndoMessage", &message);
        if !remaining {
            current.node.set_str("UndoCompletedAt", &win::local_now().iso_offset());
        }
        save_record(ctx, &mut current)?;
        record = Some(current);
        result.message = message;
        result.success = true;
        Ok(())
    })();
    if let Err(err) = outcome {
        result.success = false;
        result.message = format!("撤销已停止：{}；本次已移回 {} 个文件，跳过 {} 项。",
            err.message(), result.restored_count, result.skipped_count);
        if let Some(mut failed_record) = record.clone() {
            failed_record.state = "UndoStopped".to_owned();
            failed_record.node.set_str("State", "UndoStopped");
            if let Err(record_error) = save_record(ctx, &mut failed_record) {
                result.message.push_str(&format!(" 停止状态也未能保存：{}", record_error.message()));
            }
        }
        logs.push(result.message.clone());
    } else if !early_return {
        logs.push(result.message.clone());
    }
    (result, logs)
}
