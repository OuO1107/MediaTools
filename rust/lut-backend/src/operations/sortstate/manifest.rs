use super::error::{self, Err, R};
use super::json::{parse_json, to_json, J};
use super::paths::{self, Context, BATCH_FOLDER, CURRENT_SCHEMA_VERSION};
use super::win::{self, Handle, CREATE_NEW, GENERIC_READ, GENERIC_WRITE, OPEN_ALWAYS, OPEN_EXISTING, SHARE_READ};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::fs::{File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Duration;

#[derive(Clone, Debug)]
pub(crate) struct Entry {
    pub(crate) id: i64,
    pub(crate) kind: String,
    pub(crate) source: String,
    pub(crate) target: String,
    pub(crate) sha256: String,
    pub(crate) rename_id: Option<String>,
    pub(crate) length: i64,
    pub(crate) state: String,
    pub(crate) undo_state: String,
    pub(crate) source_sha256: Option<String>,
    pub(crate) source_length: Option<i64>,
    pub(crate) original_rotation: Option<i32>,
    pub(crate) target_rotation: Option<i32>,
    pub(crate) original_matrix_hex: Option<String>,
}

#[derive(Clone, Debug)]
pub(crate) struct Manifest {
    pub(crate) schema_version: i32,
    pub(crate) run_id: String,
    pub(crate) journal_id: Option<String>,
    pub(crate) root: String,
    pub(crate) root_key: String,
    pub(crate) created_at: String,
    pub(crate) state: String,
    pub(crate) entries: Vec<Entry>,
}

fn is_lower_hex(s: &str) -> bool {
    s.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}
fn is_hex(s: &str) -> bool { s.bytes().all(|b| b.is_ascii_hexdigit()) }
fn is_run_id(s: &str) -> bool { s.len() == 32 && is_lower_hex(s) }
fn is_one_of(value: &str, choices: &[&str]) -> bool { choices.iter().any(|c| *c == value) }

pub(crate) fn entry_to_json(entry: &Entry, escaped: bool) -> J {
    let s = |v: &str| if escaped { J::Str(v.to_owned()) } else { J::Str(v.to_owned()) };
    let mut items: Vec<(String, J)> = Vec::new();
    items.push(("Id".into(), J::num_i(entry.id)));
    items.push(("Kind".into(), s(&entry.kind)));
    items.push(("Source".into(), s(&entry.source)));
    items.push(("Target".into(), s(&entry.target)));
    items.push(("Sha256".into(), s(&entry.sha256)));
    if let Some(v) = &entry.rename_id { items.push(("RenameId".into(), s(v))); }
    items.push(("Length".into(), J::num_i(entry.length)));
    items.push(("State".into(), s(&entry.state)));
    items.push(("UndoState".into(), s(&entry.undo_state)));
    if let Some(v) = &entry.source_sha256 { items.push(("SourceSha256".into(), s(v))); }
    if let Some(v) = entry.source_length { items.push(("SourceLength".into(), J::num_i(v))); }
    if let Some(v) = entry.original_rotation { items.push(("OriginalRotation".into(), J::num_i(v as i64))); }
    if let Some(v) = entry.target_rotation { items.push(("TargetRotation".into(), J::num_i(v as i64))); }
    if let Some(v) = &entry.original_matrix_hex { items.push(("OriginalMatrixHex".into(), s(v))); }
    J::Obj(items)
}

pub(crate) fn manifest_to_json(manifest: &Manifest) -> J {
    let mut items: Vec<(String, J)> = Vec::new();
    items.push(("SchemaVersion".into(), J::num_i(manifest.schema_version as i64)));
    items.push(("RunId".into(), J::Str(manifest.run_id.clone())));
    if let Some(id) = &manifest.journal_id { items.push(("JournalId".into(), J::Str(id.clone()))); }
    items.push(("Root".into(), J::Str(manifest.root.clone())));
    items.push(("RootKey".into(), J::Str(manifest.root_key.clone())));
    items.push(("CreatedAt".into(), J::RawString(manifest.created_at.clone())));
    items.push(("State".into(), J::Str(manifest.state.clone())));
    items.push(("Entries".into(), J::Arr(manifest.entries.iter().map(|e| entry_to_json(e, true)).collect())));
    J::Obj(items)
}

fn get_str(obj: &J, name: &str) -> Result<String, Err> {
    match obj.get(name) {
        Some(J::Str(v)) => Ok(v.clone()),
        _ => Err(error::json(format!("JSON 字段 {name} 必须是字符串。"))),
    }
}
fn opt_str(obj: &J, name: &str) -> Result<Option<String>, Err> {
    match obj.get(name) {
        None | Some(J::Null) => Ok(None),
        Some(J::Str(v)) => Ok(Some(v.clone())),
        _ => Err(error::json(format!("JSON 字段 {name} 必须是字符串或 null。"))),
    }
}
fn get_i64(obj: &J, name: &str, default: Option<i64>) -> Result<Option<i64>, Err> {
    match obj.get(name) {
        None | Some(J::Null) => Ok(default),
        Some(J::Num(v)) => v.parse::<i64>().map(Some).map_err(|_| error::json(format!("JSON 字段 {name} 不是整数。"))),
        _ => Err(error::json(format!("JSON 字段 {name} 不是整数。"))),
    }
}

fn parse_entry(value: &J) -> Result<Entry, Err> {
    if value.as_obj().is_none() { return Err(error::json("操作记录不是 JSON 对象。")); }
    let id = get_i64(value, "Id", Some(0))?.unwrap_or(0);
    let kind = opt_str(value, "Kind")?.unwrap_or_default();
    let source = opt_str(value, "Source")?.unwrap_or_default();
    let target = opt_str(value, "Target")?.unwrap_or_default();
    let sha256 = opt_str(value, "Sha256")?.unwrap_or_default();
    let rename_id = opt_str(value, "RenameId")?;
    let length = get_i64(value, "Length", Some(0))?.unwrap_or(0);
    let state = opt_str(value, "State")?.unwrap_or_default();
    let undo_state = opt_str(value, "UndoState")?.unwrap_or_default();
    let source_sha256 = opt_str(value, "SourceSha256")?;
    let source_length = get_i64(value, "SourceLength", None)?;
    let original_rotation = get_i64(value, "OriginalRotation", None)?.map(|v| v as i32);
    let target_rotation = get_i64(value, "TargetRotation", None)?.map(|v| v as i32);
    let original_matrix_hex = opt_str(value, "OriginalMatrixHex")?;
    Ok(Entry { id, kind, source, target, sha256, rename_id, length, state, undo_state,
        source_sha256, source_length, original_rotation, target_rotation, original_matrix_hex })
}

fn parse_manifest(value: &J) -> Result<Manifest, Err> {
    if value.as_obj().is_none() { return Err(error::io("记录必须是 JSON 对象。")); }
    let schema_version = get_i64(value, "SchemaVersion", Some(0))?.unwrap_or(0) as i32;
    let run_id = opt_str(value, "RunId")?.unwrap_or_default();
    let journal_id = opt_str(value, "JournalId")?;
    let root = opt_str(value, "Root")?.unwrap_or_default();
    let root_key = opt_str(value, "RootKey")?.unwrap_or_default();
    let created_at = opt_str(value, "CreatedAt")?.unwrap_or_default();
    let state = opt_str(value, "State")?.unwrap_or_default();
    let entries_arr = match value.get("Entries") {
        Some(J::Arr(items)) => items,
        None => &Vec::new(),
        _ => return Err(error::json("Entries 必须是数组。")),
    };
    let mut entries = Vec::with_capacity(entries_arr.len());
    for item in entries_arr { entries.push(parse_entry(item)?); }
    Ok(Manifest { schema_version, run_id, journal_id, root, root_key, created_at, state, entries })
}

fn require_properties(element: &J, names: &[&str]) -> R<()> {
    let Some(items) = element.as_obj() else { return Err(error::io("记录必须是 JSON 对象。")); };
    let mut expected: HashSet<&str> = names.iter().copied().collect();
    for (name, _) in items {
        if !expected.remove(name.as_str()) {
            return Err(error::io(format!("重复或未知 JSON 属性：{name}")));
        }
    }
    if !expected.is_empty() { return Err(error::io("JSON 缺少必要属性。")); }
    Ok(())
}

fn valid_iso_offset(text: &str) -> bool {
    let bytes = text.as_bytes();
    if bytes.len() < 20 { return false; }
    if !bytes.iter().all(|b| b.is_ascii()) { return false; }
    let has_z = text.ends_with('Z');
    let has_offset = text.len() >= 6 && {
        let b = bytes;
        let pos = b.len() - 6;
        (b[pos] == b'+' || b[pos] == b'-') && b[pos + 3] == b':'
    };
    if !has_z && !has_offset { return false; }
    let body = if let Some(stripped) = text.strip_suffix('Z') { stripped }
        else if has_offset { &text[..text.len() - 6] } else { return false; };
    // Date and time separated by T.
    let b = body.as_bytes();
    if b.len() < 19 || b[4] != b'-' || b[7] != b'-' || (b[10] != b'T' && b[10] != b't') || b[13] != b':' || b[16] != b':' { return false; }
    let digits = |s: &str| s.bytes().all(|c| c.is_ascii_digit());
    if !digits(&body[0..4]) || !digits(&body[5..7]) || !digits(&body[8..10]) || !digits(&body[11..13]) || !digits(&body[14..16]) || !digits(&body[17..19]) { return false; }
    let year: i32 = body[0..4].parse().unwrap_or(0);
    let month: u32 = body[5..7].parse().unwrap_or(0);
    let day: u32 = body[8..10].parse().unwrap_or(0);
    let hour: u32 = body[11..13].parse().unwrap_or(99);
    let minute: u32 = body[14..16].parse().unwrap_or(99);
    let second: u32 = body[17..19].parse().unwrap_or(99);
    if body.len() > 19 {
        let frac = &body[19..];
        if !frac.starts_with('.') || frac.len() < 2 || !digits(&frac[1..]) { return false; }
    }
    if !(1..=12).contains(&month) || hour > 23 || minute > 59 || second > 59 { return false; }
    let leap = (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
    let dim = match month { 1 | 3 | 5 | 7 | 8 | 10 | 12 => 31, 4 | 6 | 9 | 11 => 30, 2 => if leap { 29 } else { 28 }, _ => 0 };
    if day < 1 || day > dim { return false; }
    if has_offset && !has_z {
        let pos = bytes.len() - 6;
        let oh = text[pos + 1..pos + 3].parse::<u32>().unwrap_or(99);
        let om = text[pos + 4..pos + 6].parse::<u32>().unwrap_or(99);
        if oh > 14 || om > 59 || (oh == 14 && om != 0) { return false; }
    }
    true
}

fn journal_log_path(ctx: &Context, path: &str, id: &str) -> R<String> {
    if id.len() != 32 || !is_hex(id) { return Err(error::io("清单日志编号无效。")); }
    paths::check_state_path(ctx, &format!("{path}.{id}.wal"))
}

pub(crate) struct Journal {
    pub(crate) path: String,
    pub(crate) file: Option<File>,
    pub(crate) sequence: i32,
}

fn sha256_raw(data: &[u8]) -> [u8; 32] {
    let digest = Sha256::digest(data);
    let mut out = [0u8; 32];
    out.copy_from_slice(&digest);
    out
}

fn change_to_json(journal_id: &str, sequence: i32, id: i64, state: &str, entry: Option<&Entry>) -> J {
    J::obj(vec![
        ("JournalId", J::Str(journal_id.to_owned())),
        ("Sequence", J::num_i(sequence as i64)),
        ("Id", J::num_i(id)),
        ("State", J::Str(state.to_owned())),
        ("Entry", match entry { Some(e) => entry_to_json(e, true), None => J::Null }),
    ])
}

fn write_new_wal(ctx: &Context, path: &str, id: &str) -> R<File> {
    let log_path = journal_log_path(ctx, path, id)?;
    let handle = Handle::open(&log_path, GENERIC_WRITE, SHARE_READ, CREATE_NEW, 0)
        .map_err(|code| error::io(win::format_win32_error(code)))?;
    let file = handle.into_file();
    file.sync_all().map_err(|e| error::io(e.to_string()))?;
    Ok(file)
}

impl Journal {
    pub(crate) fn new(ctx: &Context, path: &str, manifest: &mut Manifest) -> R<Journal> {
        let mut journal = Journal { path: path.to_owned(), file: None, sequence: 0 };
        journal.checkpoint(ctx, manifest)?;
        Ok(journal)
    }

    pub(crate) fn log_path(ctx: &Context, path: &str, id: &str) -> R<String> {
        journal_log_path(ctx, path, id)
    }

    pub(crate) fn checkpoint(&mut self, ctx: &Context, manifest: &mut Manifest) -> R<()> {
        let old = manifest.journal_id.clone();
        if manifest.schema_version < CURRENT_SCHEMA_VERSION {
            save_manifest(ctx, &self.path, manifest)?;
            return Ok(());
        }
        let id = win::guid_n();
        let next = write_new_wal(ctx, &self.path, &id)?;
        let result = (|| -> R<()> {
            manifest.journal_id = Some(id.clone());
            let mut snapshot = manifest.clone();
            snapshot.journal_id = Some(id.clone());
            snapshot.state = if manifest.state == "Running" { "Interrupted".to_owned() } else { "UndoStopped".to_owned() };
            save_manifest(ctx, &self.path, &snapshot)
        })();
        if let Err(err) = result {
            manifest.journal_id = old;
            return Err(err);
        }
        self.file = Some(next);
        self.sequence = 0;
        Self::retire(ctx, &self.path, old.as_deref());
        Ok(())
    }

    fn retire(ctx: &Context, path: &str, id: Option<&str>) {
        let Some(id) = id else { return; };
        if let Ok(log_path) = journal_log_path(ctx, path, id) {
            let _ = win::delete_file_win(&log_path);
        }
    }

    pub(crate) fn finish(ctx: &Context, path: &str, persisted: &mut Manifest) -> R<()> {
        let retired = persisted.journal_id.take();
        save_manifest(ctx, path, persisted)?;
        Self::retire(ctx, path, retired.as_deref());
        Ok(())
    }

    pub(crate) fn confirm_rename_and_prepare_next(&mut self, ctx: &Context, path: &str, manifest: &mut Manifest,
        entry_index: usize, next_index: Option<usize>) -> R<bool> {
        let can_shortcut = self.file.is_some()
            && manifest.entries[entry_index].rename_id.is_some()
            && next_index.map(|i| manifest.entries[i].rename_id.is_some()
                && manifest.entries[i].state == "Applied" && manifest.entries[i].undo_state == "None").unwrap_or(false)
            && self.sequence < 126;
        if !can_shortcut {
            let entry_id = manifest.entries[entry_index].id;
            self.append(ctx, path, manifest, entry_id, "Applied", None, true)?;
            return Ok(false);
        }
        let entry_id = manifest.entries[entry_index].id;
        self.append(ctx, path, manifest, entry_id, "Applied", None, false)?;
        let next_idx = next_index.unwrap();
        manifest.entries[next_idx].undo_state = "Pending".to_owned();
        let next_id = manifest.entries[next_idx].id;
        self.append(ctx, path, manifest, next_id, "Pending", None, true)?;
        Ok(true)
    }

    pub(crate) fn append(&mut self, ctx: &Context, path: &str, manifest: &mut Manifest,
        entry_id: i64, state: &str, include_entry: Option<&Entry>, flush: bool) -> R<()> {
        if self.file.is_none() { save_manifest(ctx, path, manifest)?; return Ok(()); }
        if self.sequence >= 127 { self.checkpoint(ctx, manifest)?; return Ok(()); }
        let journal_id = manifest.journal_id.clone().ok_or_else(|| error::io("清单日志编号无效。"))?;
        self.sequence += 1;
        let data_json = change_to_json(&journal_id, self.sequence, entry_id, state, include_entry);
        let data = to_json(&data_json, false).into_bytes();
        if data.len() > 1024 * 1024 { return Err(error::io("整理日志单条记录过长。")); }
        let file = self.file.as_mut().unwrap();
        let len = (data.len() as i32).to_le_bytes();
        file.write_all(&len).map_err(|e| error::io(e.to_string()))?;
        file.write_all(&data).map_err(|e| error::io(e.to_string()))?;
        let hash = sha256_raw(&data);
        file.write_all(&hash).map_err(|e| error::io(e.to_string()))?;
        if flush {
            file.flush().map_err(|e| error::io(e.to_string()))?;
            file.sync_all().map_err(|e| error::io(e.to_string()))?;
        }
        Ok(())
    }
}

pub(crate) fn replay(ctx: &Context, path: &str, manifest: &mut Manifest) -> R<()> {
    let Some(journal_id) = manifest.journal_id.clone() else { return Ok(()); };
    if manifest.schema_version != CURRENT_SCHEMA_VERSION || !matches!(manifest.state.as_str(), "Interrupted" | "UndoStopped") {
        return Err(error::io("清单与活动日志状态矛盾。"));
    }
    let log_path = journal_log_path(ctx, path, &journal_id)?;
    let handle = Handle::open(&log_path, GENERIC_READ, SHARE_READ | 0x2, OPEN_EXISTING, 0)
        .map_err(|code| error::io(win::format_win32_error(code)))?;
    let mut file = handle.into_file();
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes).map_err(|e| error::io(e.to_string()))?;
    let mut position = 0usize;
    let mut sequence = 0i32;
    while position < bytes.len() {
        if position + 4 > bytes.len() { return Err(error::io("整理日志不完整或校验失败，不能自动撤销。")); }
        let size = i32::from_le_bytes([bytes[position], bytes[position + 1], bytes[position + 2], bytes[position + 3]]);
        position += 4;
        sequence += 1;
        if size <= 0 || size > 1024 * 1024 || sequence >= 128 {
            return Err(error::io("整理日志长度无效。"));
        }
        let size = size as usize;
        if position + size + 32 > bytes.len() { return Err(error::io("整理日志不完整或校验失败，不能自动撤销。")); }
        let data = &bytes[position..position + size];
        position += size;
        let expected_hash = &bytes[position..position + 32];
        position += 32;
        if sha256_raw(data).as_slice() != expected_hash {
            return Err(error::io("整理日志不完整或校验失败，不能自动撤销。"));
        }
        let parsed = parse_json(data).map_err(error::json)?;
        if parsed.as_obj().is_none() { return Err(error::io("整理日志身份、序号或格式错误。")); }
        let delta_journal = opt_str(&parsed, "JournalId")?;
        let delta_sequence = get_i64(&parsed, "Sequence", Some(0))?.unwrap_or(0);
        let delta_id = get_i64(&parsed, "Id", Some(0))?.unwrap_or(0);
        let delta_state = opt_str(&parsed, "State")?.unwrap_or_default();
        let delta_entry = match parsed.get("Entry") {
            None | Some(J::Null) => None,
            Some(value) => Some(parse_entry(value)?),
        };
        if delta_journal.as_deref() != Some(journal_id.as_str()) || delta_sequence != sequence as i64 {
            return Err(error::io("整理日志身份、序号或格式错误。"));
        }
        let canonical = change_to_json(&journal_id, delta_sequence as i32, delta_id, &delta_state, delta_entry.as_ref());
        let canonical_bytes = to_json(&canonical, false).into_bytes();
        if canonical_bytes != data {
            return Err(error::io("整理日志身份、序号或格式错误。"));
        }
        let undo = manifest.state == "UndoStopped";
        if delta_state == "Begin" && !undo {
            if let Some(pending) = delta_entry.as_ref() {
                if pending.state == "Pending" && pending.undo_state == "None"
                    && delta_id == (manifest.entries.len() as i64 + 1) && pending.id == delta_id
                {
                    manifest.entries.push(pending.clone());
                    continue;
                }
            }
        }
        if delta_entry.is_some() || delta_id < 1 || delta_id > manifest.entries.len() as i64 {
            return Err(error::io("整理日志引用了未知动作。"));
        }
        let entry = &mut manifest.entries[(delta_id - 1) as usize];
        if !undo && entry.state == "Pending" && matches!(delta_state.as_str(), "Applied" | "NotApplied") {
            entry.state = delta_state;
        } else if undo && entry.state == "Applied"
            && ((entry.undo_state == "None" && delta_state == "Pending")
                || (entry.undo_state == "Pending" && delta_state == "Applied"))
        {
            entry.undo_state = delta_state;
        } else {
            return Err(error::io("整理日志动作顺序无效。"));
        }
    }
    Ok(())
}

pub(crate) fn load_manifest(ctx: &Context, path: &str) -> R<Manifest> {
    let location = paths::resolve_location(ctx, Some(path))?;
    let handle = Handle::open(path, GENERIC_READ, SHARE_READ, OPEN_EXISTING, 0)
        .map_err(|code| error::io(win::format_win32_error(code)))?;
    let mut file = handle.into_file();
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes).map_err(|e| error::io(e.to_string()))?;
    let value = parse_json(&bytes).map_err(error::json)?;
    if value.as_obj().is_none() { return Err(error::io("记录必须是 JSON 对象。")); }
    let schema = match value.get("SchemaVersion") {
        Some(J::Num(v)) => v.parse::<i32>().ok(),
        _ => None,
    };
    let Some(schema) = schema else { return Err(error::io("未知整理记录版本。")); };
    if schema != 1 && schema != 2 && schema != CURRENT_SCHEMA_VERSION {
        return Err(error::io("未知整理记录版本。"));
    }
    if schema == CURRENT_SCHEMA_VERSION && value.has("JournalId") {
        match value.get("JournalId") {
            Some(J::Str(_)) => {}
            _ => return Err(error::io("清单日志字段无效。")),
        }
        require_properties(&value, &["SchemaVersion", "RunId", "Root", "RootKey", "CreatedAt", "State", "Entries", "JournalId"])?;
    } else if schema >= CURRENT_SCHEMA_VERSION {
        require_properties(&value, &["SchemaVersion", "RunId", "Root", "RootKey", "CreatedAt", "State", "Entries"])?;
    } else {
        require_properties(&value, &["SchemaVersion", "RunId", "Root", "CreatedAt", "State", "Entries"])?;
    }
    let mut manifest = parse_manifest(&value)?;
    manifest.schema_version = schema;
    let batch_name = win::directory_name(path).map(|p| win::file_name(&p)).unwrap_or_default();
    if !is_run_id(&manifest.run_id) || batch_name.is_empty() || !batch_name.ends_with(&format!("-{}", manifest.run_id)) {
        return Err(error::io("RunId 与批次目录不匹配。"));
    }
    paths::require_isolated_input_root(ctx, &manifest.root)?;
    let canonical = paths::canonical_root(Some(&manifest.root))?;
    if location.kind == "legacy" {
        if !paths::same_path(&canonical, &location.root)? {
            return Err(error::io("Root 与批次位置不匹配。"));
        }
    } else {
        let expected_key = paths::root_key(&canonical)?;
        if !expected_key.eq_ignore_ascii_case(&location.root_key) {
            return Err(error::io("清单 RootKey 与状态目录不匹配。"));
        }
        if !manifest.root_key.is_empty()
            && (!is_lower_hex(&manifest.root_key) || manifest.root_key.len() != 16
                || !manifest.root_key.eq_ignore_ascii_case(&expected_key))
        {
            return Err(error::io("清单 RootKey 与 Root 不匹配。"));
        }
    }
    let created_at = match value.get("CreatedAt") {
        Some(J::Str(v)) => v.clone(),
        _ => String::new(),
    };
    if !valid_iso_offset(&created_at) {
        return Err(error::io("CreatedAt 必须是明确带 Z 或时区偏移的 ISO 时间。"));
    }
    manifest.created_at = created_at;
    let entries_value = value.get("Entries");
    let entries_array = match entries_value {
        Some(J::Arr(items)) => items,
        _ => return Err(error::io("批次状态或 Entries 无效。")),
    };
    if !is_one_of(&manifest.state, &["Running", "Completed", "Interrupted", "Undoing", "Undone", "UndoStopped"]) {
        return Err(error::io("批次状态或 Entries 无效。"));
    }
    let snapshot = entries_array.clone();
    let snapshot_count = snapshot.len();
    replay(ctx, path, &mut manifest)?;
    let mut index = 0usize;
    let mut seen_undone = false;
    let mut file_paths: Vec<String> = Vec::new();
    let mut file_path_set: HashSet<String> = HashSet::new();
    while index < manifest.entries.len() {
        let item_owned;
        let item: &J = if index < snapshot_count { &snapshot[index] } else {
            item_owned = entry_to_json(&manifest.entries[index], true);
            &item_owned
        };
        let transformed = schema >= 2 && item.has("SourceSha256");
        let renamed = schema >= 3 && item.has("RenameId");
        let rotated = item.has("OriginalRotation");
        if rotated {
            require_properties(item, &["Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState",
                "SourceSha256", "SourceLength", "OriginalRotation", "TargetRotation", "OriginalMatrixHex"])?;
        } else if renamed {
            require_properties(item, &["Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState", "RenameId"])?;
        } else if transformed && item.get("Kind").and_then(|v| v.as_str()) == Some("Copy") {
            require_properties(item, &["Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState", "SourceSha256", "SourceLength"])?;
        } else {
            require_properties(item, &["Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState"])?;
        }
        let number = index + 1;
        index += 1;
        let entry = &mut manifest.entries[index - 1];
        let valid_sha = if renamed {
            entry.kind == "Archive" && entry.sha256.is_empty()
                && entry.rename_id.as_deref().map(|v| v.len() == 56 && is_lower_hex(v)).unwrap_or(false)
        } else {
            entry.sha256.len() == 64 && is_lower_hex(&entry.sha256)
        };
        if entry.id != number as i64
            || !is_one_of(&entry.kind, &["Copy", "Archive", "Delete", "Rotate"])
            || entry.length < 0 || !valid_sha
            || !is_one_of(&entry.state, &["Pending", "Applied", "NotApplied"])
            || !is_one_of(&entry.undo_state, &["None", "Pending", "Applied"])
        {
            return Err(error::io(format!("操作记录损坏，第 {number} 项。")));
        }
        if rotated && (entry.kind != "Rotate" || entry.source_length.map(|v| v < 0).unwrap_or(true)
            || entry.source_sha256.as_deref().map(|v| v.len() != 64 || !is_lower_hex(v)).unwrap_or(true))
        {
            return Err(error::io("旋转修正的原件指纹损坏。"));
        }
        if entry.kind == "Rotate" && (!rotated
            || !matches!(entry.original_rotation, Some(0 | 90 | 180 | 270))
            || !matches!(entry.target_rotation, Some(0 | 90 | 180 | 270))
            || entry.original_matrix_hex.as_deref().map(|v| v.len() != 72 || !is_lower_hex(v)).unwrap_or(true))
        {
            return Err(error::io("旋转修正角度损坏。"));
        }
        if transformed && !rotated && (entry.kind != "Copy" || entry.source_length.map(|v| v < 0).unwrap_or(true)
            || entry.source_sha256.as_deref().map(|v| v.len() != 64 || !is_lower_hex(v)).unwrap_or(true))
        {
            return Err(error::io("修正副本的原件指纹损坏。"));
        }
        entry.source = paths::check_path(&manifest.root, &entry.source, false)?;
        entry.target = paths::check_path(&manifest.root, &entry.target, false)?;
        let source = entry.source.clone();
        let target = entry.target.clone();
        file_path_set.insert(source.to_lowercase());
        file_path_set.insert(target.to_lowercase());
        file_paths.push(source.clone());
        file_paths.push(target.clone());
        let same = paths::same_path(&source, &target)?;
        if same && entry.kind != "Rotate" { return Err(error::io("记录的源与目标相同。")); }
        if entry.kind == "Rotate" && !same { return Err(error::io("旋转修正的源与目标必须相同。")); }
        if entry.state != "Applied" && entry.undo_state != "None" { return Err(error::io("未执行动作不能已撤销。")); }
        if entry.undo_state != "None" && !matches!(manifest.state.as_str(), "Undoing" | "Undone" | "UndoStopped") {
            return Err(error::io("批次与撤销状态矛盾。"));
        }
        if manifest.state == "Undone" && (entry.state == "Pending" || (entry.state == "Applied" && entry.undo_state != "Applied")) {
            return Err(error::io("Undone 仍有未确认动作。"));
        }
        if entry.state == "Applied" {
            if seen_undone && entry.undo_state != "Applied" { return Err(error::io("撤销进度不是已确认的逆序后缀。")); }
            if entry.undo_state == "Applied" { seen_undone = true; }
        }
    }
    for file_path in &file_paths {
        let mut current = win::directory_name(file_path);
        while let Some(parent) = current {
            if parent.is_empty() { break; }
            if file_path_set.contains(&parent.to_lowercase()) {
                return Err(error::io(format!("文件路径与父目录相互冲突：{file_path}")));
            }
            current = win::directory_name(&parent);
        }
    }
    Ok(manifest)
}

pub(crate) fn save_manifest(ctx: &Context, path: &str, manifest: &Manifest) -> R<()> {
    let mut inner = || -> R<()> {
        let location = paths::resolve_location(ctx, Some(path))?;
        if manifest.schema_version >= CURRENT_SCHEMA_VERSION {
            let expected_key = paths::root_key(&manifest.root)?;
            if location.kind != "state"
                || !manifest.root_key.eq_ignore_ascii_case(&expected_key)
                || !location.root_key.eq_ignore_ascii_case(&expected_key)
            {
                return Err(error::io("清单 RootKey 与状态目录或素材根不一致。"));
            }
        }
        let temporary = format!("{path}.tmp-{}", win::guid_n());
        if location.kind == "state" { paths::check_state_path(ctx, &temporary)?; }
        else { paths::check_path(&manifest.root, &temporary, true)?; }
        let json = to_json(&manifest_to_json(manifest), true);
        let handle = Handle::open(&temporary, GENERIC_WRITE, 0, CREATE_NEW, 0)
            .map_err(|code| error::io(win::format_win32_error(code)))?;
        let mut file = handle.into_file();
        file.write_all(json.as_bytes()).map_err(|e| error::io(e.to_string()))?;
        file.flush().map_err(|e| error::io(e.to_string()))?;
        file.sync_all().map_err(|e| error::io(e.to_string()))?;
        drop(file);
        let mut last_error_message = String::new();
        for attempt in 0..=5 {
            if location.kind == "state" {
                paths::check_state_path(ctx, &temporary)?;
                paths::check_state_path(ctx, path)?;
            } else {
                paths::check_path(&manifest.root, &temporary, true)?;
                paths::check_path(&manifest.root, path, true)?;
            }
            let move_result = if win::attrs_raw(path).is_some() {
                win::move_file_replace(&temporary, path)
            } else {
                win::move_file_no_replace(&temporary, path)
            };
            match move_result {
                Ok(()) => return Ok(()),
                Err(code) => {
                    last_error_message = win::format_win32_error(code);
                    if attempt < 5 && matches!(code & 0xffff, 32 | 33 | 1175) {
                        std::thread::sleep(Duration::from_millis(50));
                        continue;
                    }
                    return Err(error::io(last_error_message));
                }
            }
        }
        Err(error::io(last_error_message))
    };
    inner().map_err(|err| match err {
        Err::Manifest(_, _) => err,
        other => error::manifest(format!("整理记录原子保存失败：{}", other.message()), path),
    })
}

pub(crate) fn acquire_lock(ctx: &Context, path: &str, suffix: &str) -> R<File> {
    let lock_path = paths::lock_target(ctx, path, suffix)?;
    let handle = Handle::open(&lock_path, GENERIC_READ | GENERIC_WRITE, 0, OPEN_ALWAYS, 0)
        .map_err(|code| error::io(win::format_win32_error(code)))?;
    Ok(handle.into_file())
}

struct Stage {
    source: String,
    target: String,
    staged_source: String,
    staged_target: String,
    original_length: i64,
    original_sha: String,
}

struct Session {
    ctx: Context,
    manifest: Manifest,
    journal: Option<Journal>,
    faulted: bool,
    path: String,
    files: HashSet<String>,
    parents: HashSet<String>,
    batch_lock: Option<File>,
    writer_lock: Option<File>,
    stage: Option<Stage>,
}

static SESSIONS: OnceLock<Mutex<HashMap<u64, Arc<Mutex<Session>>>>> = OnceLock::new();
static NEXT_SESSION: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);

fn sessions() -> &'static Mutex<HashMap<u64, Arc<Mutex<Session>>>> {
    SESSIONS.get_or_init(|| Mutex::new(HashMap::new()))
}
fn session(id: u64) -> R<Arc<Mutex<Session>>> {
    sessions().lock().unwrap().get(&id).cloned().ok_or_else(|| error::manifest("整理记录会话不存在。", ""))
}

fn check_topology(session: &mut Session, source: &str, target: &str) -> R<()> {
    for path in [source, target] {
        let lower = path.to_lowercase();
        if session.parents.contains(&lower) {
            return Err(error::manifest("清单中文件路径与父目录相互冲突。", session.path.clone()));
        }
        let source_low = source.to_lowercase();
        let target_low = target.to_lowercase();
        let mut current = win::directory_name(path);
        while let Some(parent) = current {
            if parent.is_empty() { break; }
            let parent_low = parent.to_lowercase();
            if session.files.contains(&parent_low) || parent_low == source_low || parent_low == target_low {
                return Err(error::manifest("清单中文件路径与父目录相互冲突。", session.path.clone()));
            }
            if !session.parents.insert(parent_low) { break; }
            current = win::directory_name(&parent);
        }
        session.files.insert(lower);
    }
    Ok(())
}

fn record(session: &mut Session, ctx: &Context, entry_id: i64, state: &str, include: Option<&Entry>) -> R<()> {
    if session.journal.is_none() { return Err(error::manifest("整理日志已关闭。", session.path.clone())); }
    let path = session.path.clone();
    let mut manifest = session.manifest.clone();
    let result = {
        let journal = session.journal.as_mut().unwrap();
        journal.append(ctx, &path, &mut manifest, entry_id, state, include, true)
    };
    match result {
        Ok(()) => { session.manifest = manifest; Ok(()) }
        Err(err) => {
            session.faulted = true;
            Err(error::manifest(format!("整理日志保存失败：{}", err.message()), path))
        }
    }
}

fn ensure_writable(session: &Session) -> R<()> {
    if session.faulted || session.manifest.state != "Running" {
        return Err(error::manifest("清单曾写入失败或不再处于 Running，停止后续文件动作。", session.path.clone()));
    }
    Ok(())
}

fn begin_core(session: &mut Session, ctx: &Context, kind: &str, source: &str, target: &str,
    sha256: &str, length: i64, rename_id: Option<String>) -> R<i64> {
    ensure_writable(session)?;
    if !matches!(kind, "Copy" | "Archive" | "Delete") {
        return Err(error::arg("无效的整理动作。", "kind"));
    }
    if length < 0 || (rename_id.is_none() && (sha256.len() != 64 || !is_lower_hex(sha256))) {
        return Err(error::arg("SHA256 或长度无效。", ""));
    }
    let root = session.manifest.root.clone();
    let source_abs = paths::check_path(&root, source, false)?;
    let target_abs = paths::check_path(&root, target, false)?;
    if paths::same_path(&source_abs, &target_abs)? {
        return Err(error::manifest("记录的源与目标不能相同。", session.path.clone()));
    }
    check_topology(session, &source_abs, &target_abs)?;
    let id = session.manifest.entries.len() as i64 + 1;
    let entry = Entry {
        id, kind: kind.to_owned(), source: source_abs, target: target_abs,
        sha256: sha256.to_owned(), rename_id, length, state: "Pending".to_owned(),
        undo_state: "None".to_owned(), source_sha256: None, source_length: None,
        original_rotation: None, target_rotation: None, original_matrix_hex: None,
    };
    session.manifest.entries.push(entry.clone());
    record(session, ctx, id, "Begin", Some(&entry))?;
    Ok(id)
}

fn apply_operation(session: &mut Session, ctx: &Context, kind: &str, source: &str, target: &str) -> R<()> {
    if session.faulted || session.manifest.state != "Running" {
        return Err(error::manifest("本批次已停止，不能继续文件动作。", session.path.clone()));
    }
    let path = session.path.clone();
    let root = session.manifest.root.clone();
    let mut inner = || -> R<()> {
        let source_abs = paths::check_path(&root, source, false)?;
        let target_abs = paths::check_path(&root, target, false)?;
        if paths::same_path(&source_abs, &target_abs)? { return Err(error::io("源与目标相同。")); }
        paths::require_absent(&target_abs)?;
        let (length, sha) = paths::read_identity(&source_abs)?;
        let id = session.manifest.entries.len() as i64 + 1;
        let entry = Entry {
            id, kind: kind.to_owned(), source: source_abs.clone(), target: target_abs.clone(),
            sha256: sha.clone(), rename_id: None, length, state: "Pending".to_owned(),
            undo_state: "None".to_owned(), source_sha256: None, source_length: None,
            original_rotation: None, target_rotation: None, original_matrix_hex: None,
        };
        let pending_entry = entry.clone();
        check_topology(session, &entry.source, &entry.target)?;
        session.manifest.entries.push(pending_entry.clone());
        record(session, ctx, id, "Begin", Some(&pending_entry))?;
        paths::check_path(&root, &source_abs, false)?;
        paths::check_path(&root, &target_abs, false)?;
        paths::require_identity(&source_abs, None, length, &sha)?;
        paths::require_absent(&target_abs)?;
        let parent = win::directory_name(&target_abs).ok_or_else(|| error::io(format!("目标路径缺少父目录：{target_abs}")))?;
        std::fs::create_dir_all(&parent).map_err(|e| error::io(e.to_string()))?;
        paths::check_path(&root, &target_abs, false)?;
        if kind == "Copy" {
            win::copy_file_stream(&source_abs, &target_abs).map_err(error::io)?;
        } else {
            win::move_file_no_replace(&source_abs, &target_abs).map_err(|code| error::io(win::format_win32_error(code)))?;
        }
        paths::require_identity(&target_abs, None, length, &sha)?;
        if kind == "Copy" { paths::require_identity(&source_abs, None, length, &sha)?; }
        else { paths::require_absent(&source_abs)?; }
        session.manifest.entries[(id - 1) as usize].state = "Applied".to_owned();
        record(session, ctx, id, "Applied", None)?;
        Ok(())
    };
    match inner() {
        Ok(()) => Ok(()),
        Err(err) => {
            session.faulted = true;
            Err(error::manifest(format!("整理动作或记录写入失败，已中断：{}", err.message()), path))
        }
    }
}

pub(crate) fn create(ctx: &Context, root: &str) -> R<(u64, String, String)> {
    let mut path = String::new();
    let mut canonical_out = String::new();
    let result = (|| -> R<u64> {
        paths::require_isolated_input_root(ctx, root)?;
        let canonical = paths::canonical_root(Some(root))?;
        canonical_out = canonical.clone();
        let run_id = win::guid_n();
        let batches = paths::state_directory(ctx, &canonical, "batches")?;
        std::fs::create_dir_all(&batches).map_err(|e| error::io(e.to_string()))?;
        let now = win::local_now();
        let batch = win::combine(&batches, &format!("{}-{}", now.stamp_hms(), run_id));
        std::fs::create_dir_all(&batch).map_err(|e| error::io(e.to_string()))?;
        path = win::combine(&batch, "manifest.json");
        let batch_lock = acquire_lock(ctx, &path, ".lock")?;
        let writer_lock = match acquire_lock(ctx, &path, ".writer.lock") {
            Ok(lock) => lock,
            Err(err) => { drop(batch_lock); return Err(err); }
        };
        let root_key = paths::root_key(&canonical)?;
        let mut manifest = Manifest {
            schema_version: CURRENT_SCHEMA_VERSION, run_id, journal_id: None, root: canonical.clone(),
            root_key, created_at: now.iso_offset(), state: "Running".to_owned(), entries: Vec::new(),
        };
        let journal = match Journal::new(ctx, &path, &mut manifest) {
            Ok(j) => j,
            Err(err) => { drop(writer_lock); drop(batch_lock); return Err(err); }
        };
        let id = NEXT_SESSION.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        let session = Session {
            ctx: ctx.clone(),
            manifest, journal: Some(journal), faulted: false, path: path.clone(),
            files: HashSet::new(), parents: HashSet::new(),
            batch_lock: Some(batch_lock), writer_lock: Some(writer_lock), stage: None,
        };
        sessions().lock().unwrap().insert(id, Arc::new(Mutex::new(session)));
        Ok(id)
    })();
    match result {
        Ok(id) => Ok((id, path, canonical_out)),
        Err(err) => Err(error::manifest(format!("无法创建整理记录：{}", err.message()), path)),
    }
}

fn with_session<T>(id: u64, f: impl FnOnce(&mut Session) -> R<T>) -> R<T> {
    let arc = session(id)?;
    let mut guard = arc.lock().unwrap();
    f(&mut guard)
}

pub(crate) fn root(id: u64) -> R<String> { with_session(id, |s| Ok(s.manifest.root.clone())) }

pub(crate) fn has_pending(id: u64) -> R<bool> {
    with_session(id, |s| Ok(s.manifest.entries.iter().any(|e| e.state == "Pending")))
}

pub(crate) fn ensure_writable_op(id: u64) -> R<()> { with_session(id, |s| ensure_writable(s)) }

pub(crate) fn check_paths_op(id: u64, source: &str, target: &str) -> R<()> {
    with_session(id, |s| {
        let root = s.manifest.root.clone();
        let source_abs = paths::check_path(&root, source, false)?;
        let target_abs = paths::check_path(&root, target, false)?;
        if paths::same_path(&source_abs, &target_abs)? {
            return Err(error::manifest("记录的源与目标不能相同。", s.path.clone()));
        }
        Ok(())
    })
}

pub(crate) fn begin(id: u64, kind: &str, source: &str, target: &str,
    sha256: &str, length: i64, rename_id: Option<String>) -> R<i64> {
    with_session(id, |s| { let ctx = s.ctx.clone(); begin_core(s, &ctx, kind, source, target, sha256, length, rename_id) })
}

pub(crate) fn begin_rotation(id: u64, source: &str, original_rotation: i32,
    target_rotation: i32, original_matrix_hex: &str, before_len: i64, before_sha: &str,
    after_len: i64, after_sha: &str) -> R<i64> {
    with_session(id, |s| {
        let ctx = s.ctx.clone();
        ensure_writable(s)?;
        if !matches!(original_rotation, 0 | 90 | 180 | 270)
            || !matches!(target_rotation, 0 | 90 | 180 | 270)
            || original_matrix_hex.len() != 72 || !is_lower_hex(original_matrix_hex)
            || before_len < 0 || after_len != before_len
            || before_sha.len() != 64 || after_sha.len() != 64
        {
            return Err(error::arg("旋转修正记录参数无效。", ""));
        }
        let root = s.manifest.root.clone();
        let source_abs = paths::check_path(&root, source, false)?;
        let id = s.manifest.entries.len() as i64 + 1;
        let pending = Entry {
            id, kind: "Rotate".to_owned(), source: source_abs.clone(), target: source_abs.clone(),
            sha256: after_sha.to_owned(), rename_id: None, length: after_len,
            state: "Pending".to_owned(), undo_state: "None".to_owned(),
            source_sha256: Some(before_sha.to_owned()), source_length: Some(before_len),
            original_rotation: Some(original_rotation), target_rotation: Some(target_rotation),
            original_matrix_hex: Some(original_matrix_hex.to_owned()),
        };
        check_topology(s, &source_abs, &source_abs)?;
        s.manifest.entries.push(pending.clone());
        record(s, &ctx, id, "Begin", Some(&pending))?;
        Ok(id)
    })
}

pub(crate) fn mark(id: u64, entry_id: i64, state: &str) -> R<()> {
    with_session(id, |s| {
        let ctx = s.ctx.clone();
        ensure_writable(s)?;
        if !matches!(state, "Applied" | "NotApplied") {
            return Err(error::arg("无效的整理动作结果。", "state"));
        }
        if entry_id < 1 || entry_id > s.manifest.entries.len() as i64
            || s.manifest.entries[(entry_id - 1) as usize].state != "Pending"
        {
            return Err(error::manifest("只能确认当前 Pending 动作。", s.path.clone()));
        }
        s.manifest.entries[(entry_id - 1) as usize].state = state.to_owned();
        record(s, &ctx, entry_id, state, None)
    })
}

pub(crate) fn commit_removal_begin(id: u64, entry_id: i64) -> R<Entry> {
    with_session(id, |s| {
        ensure_writable(s)?;
        if entry_id < 1 || entry_id > s.manifest.entries.len() as i64 {
            return Err(error::manifest("移除动作不存在。", s.path.clone()));
        }
        let entry = &s.manifest.entries[(entry_id - 1) as usize];
        if entry.state != "Pending" || !matches!(entry.kind.as_str(), "Archive" | "Delete") {
            return Err(error::manifest("只能提交已登记的 Pending 原件移除动作。", s.path.clone()));
        }
        Ok(entry.clone())
    })
}

pub(crate) fn apply_op(id: u64, kind: &str, source: &str, target: &str) -> R<()> {
    with_session(id, |s| { let ctx = s.ctx.clone(); apply_operation(s, &ctx, kind, source, target) })
}

pub(crate) fn transformed_prepare(id: u64, source: &str, target: &str) -> R<(String, String, i64, String)> {
    with_session(id, |s| {
        let ctx = s.ctx.clone();
        if s.faulted || s.manifest.state != "Running" {
            return Err(error::manifest("本批次已停止，不能继续文件动作。", s.path.clone()));
        }
        let path = s.path.clone();
        let root = s.manifest.root.clone();
        let mut inner = || -> R<(String, String, i64, String)> {
            let source_abs = paths::check_path(&root, source, false)?;
            let target_abs = paths::check_path(&root, target, false)?;
            paths::require_absent(&target_abs)?;
            let directory = win::directory_name(&path).ok_or_else(|| error::io("整理记录缺少目录。"))?;
            let staged_source = win::combine(&directory, &format!("source-{}.mp4", win::guid_n()));
            let staged_target = win::combine(&directory, &format!("fixed-{}.mp4", win::guid_n()));
            let handle = Handle::open(&source_abs, GENERIC_READ, SHARE_READ, OPEN_EXISTING, 0x0800_0000)
                .map_err(|code| error::io(win::format_win32_error(code)))?;
            let mut input = handle.into_file();
            let original_length = win::file_size(&input).map_err(error::io)?;
            let (_, original_sha) = win::hash_file_handle(&mut input).map_err(error::io)?;
            input.seek(SeekFrom::Start(0)).map_err(|e| error::io(e.to_string()))?;
            let staging_handle = Handle::open(&staged_source, GENERIC_WRITE, 0, CREATE_NEW, 0)
                .map_err(|code| error::io(win::format_win32_error(code)))?;
            let mut staging = staging_handle.into_file();
            std::io::copy(&mut input, &mut staging).map_err(|e| error::io(e.to_string()))?;
            staging.flush().map_err(|e| error::io(e.to_string()))?;
            Ok((staged_source, staged_target, original_length, original_sha))
        };
        match inner() {
            Ok((staged_source, staged_target, original_length, original_sha)) => {
                s.stage = Some(Stage { source: source.to_owned(), target: target.to_owned(),
                    staged_source: staged_source.clone(), staged_target: staged_target.clone(),
                    original_length, original_sha: original_sha.clone() });
                Ok((staged_source, staged_target, original_length, original_sha))
            }
            Err(err) => {
                s.faulted = true;
                Err(error::manifest(format!("修正副本或记录写入失败，已中断：{}", err.message()), path))
            }
        }
    })
}

pub(crate) fn transformed_commit(id: u64) -> R<()> {
    with_session(id, |s| {
        let ctx = s.ctx.clone();
        let path = s.path.clone();
        let root = s.manifest.root.clone();
        let stage = match s.stage.as_ref() {
            Some(stage) => (stage.source.clone(), stage.target.clone(), stage.staged_source.clone(),
                stage.staged_target.clone(), stage.original_length, stage.original_sha.clone()),
            None => return Err(error::manifest("修正副本暂存状态不存在。", path)),
        };
        let (source_arg, target_arg, staged_source, staged_target, original_length, original_sha) = stage;
        let mut inner = || -> R<()> {
            let source_abs = paths::check_path(&root, &source_arg, false)?;
            let target_abs = paths::check_path(&root, &target_arg, false)?;
            let (corrected_len, corrected_sha) = paths::read_identity(&staged_target)?;
            s.manifest.schema_version = CURRENT_SCHEMA_VERSION;
            let entry_id = s.manifest.entries.len() as i64 + 1;
            let entry = Entry {
                id: entry_id, kind: "Copy".to_owned(), source: source_abs.clone(), target: target_abs.clone(),
                sha256: corrected_sha.clone(), rename_id: None, length: corrected_len,
                state: "Pending".to_owned(), undo_state: "None".to_owned(),
                source_sha256: Some(original_sha.clone()), source_length: Some(original_length),
                original_rotation: None, target_rotation: None, original_matrix_hex: None,
            };
            check_topology(s, &entry.source, &entry.target)?;
            s.manifest.entries.push(entry.clone());
            record(s, &ctx, entry_id, "Begin", Some(&entry))?;
            paths::require_source_identity(&source_abs, Some(original_length), Some(&original_sha), corrected_len, &corrected_sha)?;
            paths::require_absent(&target_abs)?;
            let parent = win::directory_name(&target_abs).ok_or_else(|| error::io(format!("目标路径缺少父目录：{target_abs}")))?;
            std::fs::create_dir_all(&parent).map_err(|e| error::io(e.to_string()))?;
            paths::check_path(&root, &target_abs, false)?;
            win::copy_file_stream(&staged_target, &target_abs).map_err(error::io)?;
            paths::require_identity(&target_abs, None, corrected_len, &corrected_sha)?;
            paths::require_source_identity(&source_abs, Some(original_length), Some(&original_sha), corrected_len, &corrected_sha)?;
            s.manifest.entries[(entry_id - 1) as usize].state = "Applied".to_owned();
            record(s, &ctx, entry_id, "Applied", None)?;
            let _ = staged_source;
            Ok(())
        };
        match inner() {
            Ok(()) => Ok(()),
            Err(err) => {
                s.faulted = true;
                Err(error::manifest(format!("修正副本或记录写入失败，已中断：{}", err.message()), path))
            }
        }
    })
}

pub(crate) fn transformed_fail(id: u64, message: &str) -> R<String> {
    with_session(id, |s| {
        s.faulted = true;
        Ok(format!("修正副本或记录写入失败，已中断：{message}"))
    })
}

pub(crate) fn transformed_cleanup(staged_source: &str, staged_target: &str) -> R<()> {
    for staged in [staged_source, staged_target] {
        if win::attrs_raw(staged).is_some() {
            win::delete_file_win(staged).map_err(|code| error::io(win::format_win32_error(code)))?;
        }
    }
    Ok(())
}

pub(crate) fn reload(id: u64) -> R<()> {
    with_session(id, |s| {
        let ctx = s.ctx.clone();
        let path = s.path.clone();
        let result = (|| -> R<()> {
            let loaded = load_manifest(&ctx, &path)?;
            if loaded.run_id != s.manifest.run_id || !paths::same_path(&loaded.root, &s.manifest.root)?
                || loaded.created_at != s.manifest.created_at
            {
                return Err(error::io("整理记录身份已改变。"));
            }
            s.journal = None;
            s.manifest = loaded;
            Ok(())
        })();
        match result {
            Ok(()) => Ok(()),
            Err(err) => {
                s.faulted = true;
                Err(error::manifest(format!("无法重读整理记录：{}", err.message()), path))
            }
        }
    })
}

pub(crate) fn finish(id: u64, success: bool) -> R<()> {
    with_session(id, |s| {
        let ctx = s.ctx.clone();
        let path = s.path.clone();
        let loaded = match load_manifest(&ctx, &path) {
            Ok(value) => value,
            Err(err) => {
                s.faulted = true;
                return Err(error::manifest(format!("无法重读整理记录：{}", err.message()), path));
            }
        };
        if loaded.run_id != s.manifest.run_id || !paths::same_path(&loaded.root, &s.manifest.root)?
            || loaded.created_at != s.manifest.created_at
        {
            s.faulted = true;
            return Err(error::manifest("无法重读整理记录：整理记录身份已改变。", path));
        }
        s.journal = None;
        s.manifest = loaded;
        if !matches!(s.manifest.state.as_str(), "Running" | "Completed" | "Interrupted") {
            return Err(error::manifest("整理记录已经进入撤销流程。", path));
        }
        if success && (s.faulted || s.manifest.entries.iter().any(|e| e.state == "Pending")) {
            return Err(error::manifest("存在未确认动作，不能标记整理成功。", path));
        }
        s.manifest.state = if success { "Completed".to_owned() } else { "Interrupted".to_owned() };
        Journal::finish(&ctx, &path, &mut s.manifest)
    })
}

pub(crate) fn dispose(id: u64) -> R<()> {
    let removed = sessions().lock().unwrap().remove(&id);
    if let Some(arc) = removed {
        if let Ok(mut guard) = arc.lock() {
            guard.journal = None;
            guard.batch_lock = None;
            guard.writer_lock = None;
        }
    }
    Ok(())
}

pub(crate) fn manifest_to_camel_json(manifest: &Manifest) -> J {
    let mut items: Vec<(String, J)> = Vec::new();
    items.push(("schemaVersion".into(), J::num_i(manifest.schema_version as i64)));
    items.push(("runId".into(), J::Str(manifest.run_id.clone())));
    if let Some(id) = &manifest.journal_id { items.push(("journalId".into(), J::Str(id.clone()))); }
    items.push(("root".into(), J::Str(manifest.root.clone())));
    items.push(("rootKey".into(), J::Str(manifest.root_key.clone())));
    items.push(("createdAt".into(), J::Str(manifest.created_at.clone())));
    items.push(("state".into(), J::Str(manifest.state.clone())));
    let entries: Vec<J> = manifest.entries.iter().map(|entry| {
        let mut e: Vec<(String, J)> = Vec::new();
        e.push(("id".into(), J::num_i(entry.id)));
        e.push(("kind".into(), J::Str(entry.kind.clone())));
        e.push(("source".into(), J::Str(entry.source.clone())));
        e.push(("target".into(), J::Str(entry.target.clone())));
        e.push(("sha256".into(), J::Str(entry.sha256.clone())));
        if let Some(v) = &entry.rename_id { e.push(("renameId".into(), J::Str(v.clone()))); }
        e.push(("length".into(), J::num_i(entry.length)));
        e.push(("state".into(), J::Str(entry.state.clone())));
        e.push(("undoState".into(), J::Str(entry.undo_state.clone())));
        if let Some(v) = &entry.source_sha256 { e.push(("sourceSha256".into(), J::Str(v.clone()))); }
        if let Some(v) = entry.source_length { e.push(("sourceLength".into(), J::num_i(v))); }
        if let Some(v) = entry.original_rotation { e.push(("originalRotation".into(), J::num_i(v as i64))); }
        if let Some(v) = entry.target_rotation { e.push(("targetRotation".into(), J::num_i(v as i64))); }
        if let Some(v) = &entry.original_matrix_hex { e.push(("originalMatrixHex".into(), J::Str(v.clone()))); }
        J::Obj(e)
    }).collect();
    items.push(("entries".into(), J::Arr(entries)));
    J::Obj(items)
}

pub(crate) fn entry_to_camel_json(entry: &Entry) -> J {
    let mut e: Vec<(String, J)> = Vec::new();
    e.push(("id".into(), J::num_i(entry.id)));
    e.push(("kind".into(), J::Str(entry.kind.clone())));
    e.push(("source".into(), J::Str(entry.source.clone())));
    e.push(("target".into(), J::Str(entry.target.clone())));
    e.push(("sha256".into(), J::Str(entry.sha256.clone())));
    if let Some(v) = &entry.rename_id { e.push(("renameId".into(), J::Str(v.clone()))); }
    e.push(("length".into(), J::num_i(entry.length)));
    e.push(("state".into(), J::Str(entry.state.clone())));
    e.push(("undoState".into(), J::Str(entry.undo_state.clone())));
    if let Some(v) = &entry.source_sha256 { e.push(("sourceSha256".into(), J::Str(v.clone()))); }
    if let Some(v) = entry.source_length { e.push(("sourceLength".into(), J::num_i(v))); }
    if let Some(v) = entry.original_rotation { e.push(("originalRotation".into(), J::num_i(v as i64))); }
    if let Some(v) = entry.target_rotation { e.push(("targetRotation".into(), J::num_i(v as i64))); }
    if let Some(v) = &entry.original_matrix_hex { e.push(("originalMatrixHex".into(), J::Str(v.clone()))); }
    J::Obj(e)
}
