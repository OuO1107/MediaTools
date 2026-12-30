use super::error::{self, Err, R};
use super::json::J;
use super::manifest::{self, Entry, Journal, Manifest};
use super::paths::{self, Context, BATCH_FOLDER};
use super::win::{self, Handle, DELETE_ACCESS, GENERIC_READ, OPEN_EXISTING, OPEN_REPARSE, SHARE_READ};
use crate::{Cancellation, ProcessingError};
use std::collections::HashMap;
use std::fs::File;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::{FromRawHandle, RawHandle};
use std::sync::{Mutex, OnceLock};

#[derive(Clone, Debug)]
pub(crate) struct UndoResultData {
    pub(crate) success: bool,
    pub(crate) message: String,
    pub(crate) restored_count: i32,
    pub(crate) skipped_count: i32,
    pub(crate) rotation_restored_count: i32,
    pub(crate) skipped_items: Vec<String>,
    pub(crate) manifest_path: String,
}

impl UndoResultData {
    pub(crate) fn to_json(&self) -> J {
        J::obj(vec![
            ("success", J::Bool(self.success)),
            ("message", J::Str(self.message.clone())),
            ("restoredCount", J::num_i(self.restored_count as i64)),
            ("skippedCount", J::num_i(self.skipped_count as i64)),
            ("rotationRestoredCount", J::num_i(self.rotation_restored_count as i64)),
            ("skippedItems", J::Arr(self.skipped_items.iter().cloned().map(J::Str).collect())),
            ("manifestPath", J::Str(self.manifest_path.clone())),
        ])
    }
}

pub(crate) fn is_extension_record_path(path: Option<&str>) -> bool {
    let Some(raw) = path else { return false; };
    if raw.chars().all(char::is_whitespace) { return false; }
    let name = win::file_name(raw.trim());
    let lower = name.to_lowercase();
    lower.starts_with("results-") && lower.ends_with(".json")
}

pub(crate) fn check_cancelled(cancel: &Cancellation) -> R<()> {
    match cancel.check() {
        Ok(()) => Ok(()),
        Err(ProcessingError::Cancelled) => Err(Err::Cancel("用户已取消。".to_owned())),
        Err(ProcessingError::TimedOut) => Err(error::invalid("操作已超时。")),
        Err(ProcessingError::Failure(message)) => Err(error::invalid(message)),
    }
}

pub(crate) fn can_undo(ctx: &Context, path: Option<&str>) -> J {
    if is_extension_record_path(path) {
        let (can, reason) = super::extension::can_undo_ctx(ctx, path);
        return J::obj(vec![("can", J::Bool(can)), ("reason", J::Str(reason))]);
    }
    let result = (|| -> R<String> {
        let absolute = paths::absolute_path(path)?;
        let manifest = manifest::load_manifest(ctx, &absolute)?;
        let reason = if manifest.entries.iter().any(|e| e.state == "Pending" || e.undo_state == "Pending") {
            "存在未确认的动作，请保留记录人工核对。".to_owned()
        } else if !matches!(manifest.state.as_str(), "Completed" | "Interrupted" | "UndoStopped") {
            if manifest.state == "Undone" { "本批次已经撤销。".to_owned() } else { "本批次尚未结束。".to_owned() }
        } else if !manifest.entries.iter().any(|e| e.state == "Applied" && e.undo_state != "Applied") {
            "本批次没有可撤销的动作。".to_owned()
        } else { String::new() };
        Ok(reason)
    })();
    match result {
        Ok(reason) => J::obj(vec![("can", J::Bool(reason.is_empty())), ("reason", J::Str(reason))]),
        Err(err) => J::obj(vec![("can", J::Bool(false)), ("reason", J::Str(format!("整理记录不可撤销：{}", err.message())))]),
    }
}

fn require_independent_file(path: &str) -> R<()> {
    let handle = Handle::open(path, GENERIC_READ, SHARE_READ, OPEN_EXISTING, OPEN_REPARSE)
        .map_err(|code| error::win32(code, format!("无法保护文件句柄：{path}")))?;
    let info = handle.info().map_err(|e| error::io(e))?;
    if (info.attributes & 0x410) != 0 || info.links != 1 {
        return Err(error::io(format!("隔离模式只接受独立文件副本，拒绝链接：{path}")));
    }
    Ok(())
}

fn check_removal_access(path: &str, deleting: bool) -> R<()> {
    let handle = Handle::open(path, GENERIC_READ | DELETE_ACCESS, SHARE_READ, OPEN_EXISTING, OPEN_REPARSE)
        .map_err(|code| error::win32(code, format!("无法保护文件句柄：{path}")))?;
    let info = handle.info().map_err(|e| error::io(e))?;
    if (info.attributes & 0x410) != 0 || (deleting && (info.attributes & win::FILE_ATTRIBUTE_READONLY) != 0) {
        return Err(error::io(format!("文件不可移动或删除：{path}")));
    }
    Ok(())
}

fn validate_rotation_fields(entry: &Entry) -> R<()> {
    if entry.source_length.is_none() || entry.source_sha256.is_none()
        || !matches!(entry.original_rotation, Some(0 | 90 | 180 | 270))
        || !matches!(entry.target_rotation, Some(0 | 90 | 180 | 270))
        || entry.original_matrix_hex.as_ref().map(|v| v.len() != 72).unwrap_or(true)
    {
        return Err(error::io(format!("旋转修正记录不完整：{}", entry.source)));
    }
    Ok(())
}

fn require_identity(entry: &Entry, path: &str) -> R<()> {
    paths::require_identity(path, entry.rename_id.as_deref(), entry.length, &entry.sha256)
}

fn require_source_identity(entry: &Entry, path: &str) -> R<()> {
    paths::require_source_identity(path, entry.source_length, entry.source_sha256.as_deref(), entry.length, &entry.sha256)
}

fn check_step(manifest: &Manifest, entry: &Entry) -> R<()> {
    paths::check_path(&manifest.root, &entry.source, false)?;
    paths::check_path(&manifest.root, &entry.target, false)?;
    if entry.kind == "Rotate" {
        paths::require_identity(&entry.source, None, entry.length, &entry.sha256)?;
        validate_rotation_fields(entry)?;
        return Ok(());
    }
    require_identity(entry, &entry.target)?;
    if entry.kind == "Copy" { require_source_identity(entry, &entry.source)?; }
    else { paths::require_absent(&entry.source)?; }
    Ok(())
}

type Identity = (i64, String);
fn read_virtual(state: &mut HashMap<String, Option<Identity>>, path: &str) -> R<Option<Identity>> {
    let key = path.to_lowercase();
    if let Some(value) = state.get(&key) { return Ok(value.clone()); }
    let value = paths::read_identity_or_absent(path)?;
    state.insert(key, value.clone());
    Ok(value)
}

fn require_virtual(actual: Option<Identity>, path: &str, length: i64, sha256: &str) -> R<()> {
    match actual {
        None => Err(error::io(format!("预检文件缺失：{path}"))),
        Some((len, sha)) if len != length || sha != sha256 => Err(error::io(format!("预检文件内容已变化：{path}"))),
        _ => Ok(()),
    }
}

fn preflight(ctx: &Context, manifest: &Manifest, cancel: &Cancellation) -> R<()> {
    let mut state: HashMap<String, Option<Identity>> = HashMap::new();
    for entry in manifest.entries.iter().rev() {
        check_cancelled(cancel)?;
        if entry.state != "Applied" || entry.undo_state == "Applied" { continue; }
        let source = paths::check_path(&manifest.root, &entry.source, false)?;
        let target = paths::check_path(&manifest.root, &entry.target, false)?;
        if ctx.isolated && win::attrs_raw(&target).is_some() { require_independent_file(&target)?; }
        if entry.kind == "Rotate" {
            require_virtual(read_virtual(&mut state, &source)?, &source, entry.length, &entry.sha256)?;
            if entry.source_length.is_none() || entry.source_sha256.is_none()
                || !matches!(entry.original_rotation, Some(0 | 90 | 180 | 270))
                || !matches!(entry.target_rotation, Some(0 | 90 | 180 | 270))
                || entry.original_matrix_hex.as_ref().map(|v| v.len() != 72).unwrap_or(true)
            {
                return Err(error::io(format!("旋转修正记录不完整：{source}")));
            }
            state.insert(source.to_lowercase(), Some((entry.source_length.unwrap(), entry.source_sha256.clone().unwrap())));
            continue;
        }
        if entry.kind != "Delete" && (!state.contains_key(&target.to_lowercase()) || win::attrs_raw(&target).is_some()) {
            check_removal_access(&target, entry.kind == "Copy")?;
        }
        if let Some(rename_id) = &entry.rename_id {
            if state.contains_key(&target.to_lowercase()) || state.contains_key(&source.to_lowercase()) {
                return Err(error::io("重命名记录包含重复路径。"));
            }
            paths::require_identity(&target, Some(rename_id), entry.length, &entry.sha256)?;
            paths::require_absent(&source)?;
            state.insert(target.to_lowercase(), None);
            state.insert(source.to_lowercase(), Some((entry.length, rename_id.clone())));
            continue;
        }
        require_virtual(read_virtual(&mut state, &target)?, &target, entry.length, &entry.sha256)?;
        let source_state = read_virtual(&mut state, &source)?;
        if entry.kind == "Copy" {
            require_virtual(source_state, &source, entry.source_length.unwrap_or(entry.length),
                entry.source_sha256.as_deref().unwrap_or(&entry.sha256))?;
            state.insert(target.to_lowercase(), None);
        } else {
            if source_state.is_some() { return Err(error::io(format!("原位置同名冲突，拒绝覆盖：{source}"))); }
            state.insert(source.to_lowercase(), Some((entry.length, entry.sha256.clone())));
            if entry.kind == "Archive" { state.insert(target.to_lowercase(), None); }
        }
    }
    Ok(())
}

fn delete_verified_copy(manifest: &Manifest, entry: &Entry) -> R<()> {
    let mut source = std::fs::OpenOptions::new().read(true).share_mode(SHARE_READ).open(&entry.source)
        .map_err(|e| error::io(e.to_string()))?;
    let handle = Handle::open(&entry.target, GENERIC_READ | DELETE_ACCESS, SHARE_READ, OPEN_EXISTING, OPEN_REPARSE)
        .map_err(|code| error::win32(code, format!("无法独占校验并删除分类副本：{}", entry.target)))?;
    let raw = handle.raw();
    std::mem::forget(handle);
    let mut target_file = unsafe { File::from_raw_handle(raw as RawHandle) };
    paths::check_path(&manifest.root, &entry.source, false)?;
    paths::check_path(&manifest.root, &entry.target, false)?;
    let source_len = source.metadata().map_err(|e| error::io(e.to_string()))?.len() as i64;
    let (_, source_sha) = win::hash_file_handle(&mut source).map_err(error::io)?;
    let expected_source_len = entry.source_length.unwrap_or(entry.length);
    let expected_source_sha = entry.source_sha256.as_deref().unwrap_or(&entry.sha256);
    if source_len != expected_source_len || !source_sha.eq_ignore_ascii_case(expected_source_sha) {
        return Err(error::io("已打开的文件内容变化，拒绝删除分类副本。"));
    }
    let target_len = target_file.metadata().map_err(|e| error::io(e.to_string()))?.len() as i64;
    let (_, target_sha) = win::hash_file_handle(&mut target_file).map_err(error::io)?;
    if target_len != entry.length || !target_sha.eq_ignore_ascii_case(&entry.sha256) {
        return Err(error::io("已打开的文件内容变化，拒绝删除分类副本。"));
    }
    win::set_delete_disposition_raw(raw).map_err(|e| error::win32(0, format!("分类副本未能按句柄删除：{}：{e}", entry.target)))?;
    drop(target_file);
    Ok(())
}

struct WaitingAction {
    entry_index: usize,
    kind: String,
    entry: Entry,
}

struct UndoSession {
    ctx: Context,
    path: String,
    manifest: Manifest,
    journal: Option<Journal>,
    started: bool,
    retry_candidate: i64,
    confirmed: i32,
    restored: i32,
    rotation_restored: i32,
    index: i32,
    waiting: Option<WaitingAction>,
    logs: Vec<String>,
    done: bool,
    final_result: Option<UndoResultData>,
    _batch_lock: Option<File>,
    _writer_lock: Option<File>,
}

static UNDO_SESSIONS: OnceLock<Mutex<HashMap<u64, std::sync::Arc<Mutex<UndoSession>>>>> = OnceLock::new();
static NEXT_UNDO: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);

fn undo_sessions() -> &'static Mutex<HashMap<u64, std::sync::Arc<Mutex<UndoSession>>>> {
    UNDO_SESSIONS.get_or_init(|| Mutex::new(HashMap::new()))
}

fn done_result(success: bool, message: String, manifest_path: String, restored: i32, rotation: i32) -> UndoResultData {
    UndoResultData { success, message, restored_count: restored, skipped_count: 0,
        rotation_restored_count: rotation, skipped_items: Vec::new(), manifest_path }
}

fn stop_failed(sess: &mut UndoSession, error_message: &str, keep_pending: bool, check_message: Option<&str>) -> UndoResultData {
    let mut stop_failure = String::new();
    sess.journal = None;
    let mut persisted_result = manifest::load_manifest(&sess.ctx, &sess.path);
    if let Ok(persisted) = persisted_result.as_mut() {
        if persisted.run_id != sess.manifest.run_id || !paths::same_path(&persisted.root, &sess.manifest.root).unwrap_or(false) {
            stop_failure = "；停止状态也未能保存：记录身份已变化，未覆盖。".to_owned();
        } else {
            if sess.retry_candidate > 0 && sess.retry_candidate <= persisted.entries.len() as i64 {
                let idx = (sess.retry_candidate - 1) as usize;
                if persisted.entries[idx].undo_state == "Pending" {
                    let pending = persisted.entries[idx].clone();
                    if keep_pending && pending.kind == "Rotate" {
                        stop_failure = format!("；未能证明动作未执行：{}", check_message.unwrap_or(error_message));
                    } else {
                        match check_step(persisted, &pending) {
                            Ok(()) => { persisted.entries[idx].undo_state = "None".to_owned(); }
                            Err(check_error) => {
                                stop_failure = format!("；未能证明动作未执行：{}", check_error.message());
                            }
                        }
                    }
                }
            }
            persisted.state = "UndoStopped".to_owned();
            if let Err(record_error) = Journal::finish(&sess.ctx, &sess.path, persisted) {
                stop_failure = format!("；停止状态也未能保存：{}", record_error.message());
            }
        }
    } else if let Err(load_error) = persisted_result {
        stop_failure = format!("；停止状态也未能保存：{}", load_error.message());
    }
    let message = format!("撤销已停止：{error_message}；本次已恢复 {} 个原件，已确认 {} 项。未确认动作不会自动重试。{stop_failure}",
        sess.restored, sess.confirmed);
    let result = done_result(false, message.clone(), sess.path.clone(), sess.restored, sess.rotation_restored);
    sess.logs.push(message);
    sess.done = true;
    sess.waiting = None;
    sess.final_result = Some(result.clone());
    result
}

enum StepOutcome {
    Wait { kind: String, entry: Entry, entry_index: usize },
    Completed(UndoResultData),
}

fn append_undo(sess: &mut UndoSession, entry_id: i64, state: &str) -> R<()> {
    let mut manifest_snapshot = sess.manifest.clone();
    let journal = sess.journal.as_mut().ok_or_else(|| error::io("整理日志已关闭。"))?;
    journal.append(&sess.ctx, &sess.path, &mut manifest_snapshot, entry_id, state, None, true)?;
    sess.manifest = manifest_snapshot;
    Ok(())
}

fn confirm_rename(sess: &mut UndoSession, entry_index: usize, next_index: Option<usize>) -> R<bool> {
    let mut manifest_snapshot = sess.manifest.clone();
    let journal = sess.journal.as_mut().ok_or_else(|| error::io("整理日志已关闭。"))?;
    let result = journal.confirm_rename_and_prepare_next(&sess.ctx, &sess.path, &mut manifest_snapshot, entry_index, next_index)?;
    sess.manifest = manifest_snapshot;
    Ok(result)
}

fn step_loop(sess: &mut UndoSession, cancel: &Cancellation) -> R<StepOutcome> {
    loop {
        if sess.index < 0 {
            sess.journal = None;
            let mut persisted = manifest::load_manifest(&sess.ctx, &sess.path)?;
            if persisted.entries.iter().any(|e| e.state == "Pending" || (e.state == "Applied" && e.undo_state != "Applied")) {
                return Err(error::io("撤销日志未完整确认，保留清单供核对。"));
            }
            persisted.state = "Undone".to_owned();
            Journal::finish(&sess.ctx, &sess.path, &mut persisted)?;
            let mut message = format!("撤销完成：本次恢复 {} 个原件，确认 {} 项逆操作。", sess.restored, sess.confirmed);
            if sess.rotation_restored > 0 {
                message.push_str(&format!("已还原 {} 个文件的原始旋转标记。", sess.rotation_restored));
            }
            if persisted.entries.iter().any(|e| e.rename_id.is_some() && e.state == "Applied") {
                message.push_str("快速同卷移动只恢复位置，不校验文件内容。");
            }
            let result = done_result(true, message.clone(), sess.path.clone(), sess.restored, sess.rotation_restored);
            sess.logs.push(message);
            sess.done = true;
            sess.final_result = Some(result.clone());
            return Ok(StepOutcome::Completed(result));
        }
        let idx = sess.index as usize;
        let entry = sess.manifest.entries[idx].clone();
        if entry.state != "Applied" || entry.undo_state == "Applied" {
            sess.index -= 1;
            continue;
        }
        check_cancelled(cancel)?;
        check_step(&sess.manifest, &entry)?;
        if sess.retry_candidate != entry.id {
            sess.manifest.entries[idx].undo_state = "Pending".to_owned();
            append_undo(sess, entry.id, "Pending")?;
            sess.retry_candidate = entry.id;
        }
        check_step(&sess.manifest, &entry)?;
        return Ok(StepOutcome::Wait { kind: entry.kind.clone(), entry, entry_index: idx });
    }
}

fn finish_success(sess: &mut UndoSession, entry: &Entry, idx: usize) -> R<()> {
    sess.manifest.entries[idx].undo_state = "Applied".to_owned();
    let next_index = if idx > 0 { Some(idx - 1) } else { None };
    if confirm_rename(sess, idx, next_index)? {
        sess.retry_candidate = entry.id - 1;
    }
    sess.confirmed += 1;
    sess.logs.push(format!("已确认撤销第 {} 项（{}）。", entry.id, entry.kind));
    Ok(())
}

fn complete_action(sess: &mut UndoSession, wait: WaitingAction, callback_ok: bool, callback_error: Option<String>, _callback_stage: Option<String>) -> StepOutcome {
    let idx = wait.entry_index;
    let entry = wait.entry.clone();
    if !callback_ok {
        let message = callback_error.unwrap_or_else(|| "撤销动作失败。".to_owned());
        let keep = wait.kind == "Rotate";
        let result = stop_failed(sess, &message, keep, Some(&message));
        return StepOutcome::Completed(result);
    }
    let branch_result = (|| -> R<()> {
        match wait.kind.as_str() {
            "Rotate" => {
                validate_rotation_fields(&entry)?;
                sess.retry_candidate = 0;
                sess.rotation_restored += 1;
                require_source_identity(&entry, &entry.source)?;
            }
            "Archive" => {
                sess.retry_candidate = 0;
                sess.restored += 1;
                require_identity(&entry, &entry.source)?;
                paths::require_absent(&entry.target)?;
            }
            _ => return Err(error::io("撤销动作类型无效。")),
        }
        finish_success(sess, &entry, idx)?;
        Ok(())
    })();
    if let Err(err) = branch_result {
        let result = stop_failed(sess, err.message(), false, None);
        return StepOutcome::Completed(result);
    }
    sess.index -= 1;
    StepOutcome::Wait { kind: String::new(), entry, entry_index: idx }
}

fn advance_session(sess: &mut UndoSession, cancel: &Cancellation, callback_ok: Option<bool>, callback_error: Option<String>, callback_stage: Option<String>) -> UndoResultData {
    if sess.done {
        return sess.final_result.clone().unwrap_or_else(|| done_result(false, "撤销已停止。".to_owned(), sess.path.clone(), sess.restored, sess.rotation_restored));
    }
    if let Some(wait) = sess.waiting.take() {
        match complete_action(sess, wait, callback_ok.unwrap_or(false), callback_error, callback_stage) {
            StepOutcome::Completed(result) => return result,
            StepOutcome::Wait { .. } => {}
        }
    }
    loop {
        match step_loop(sess, cancel) {
            Ok(StepOutcome::Completed(result)) => return result,
            Ok(StepOutcome::Wait { kind, entry, entry_index }) => {
                if kind == "Archive" || kind == "Delete" || kind == "Rotate" {
                    // Archive/CreateDirectory and check_step are part of the native loop; wait callback follows.
                    // Rotate callbacks are performed by C# using IsoBmffRotationWriter.
                }
                if kind == "Archive" || kind == "Rotate" {
                    // Create parent directory and re-check before the external action.
                    let prep = (|| -> R<()> {
                        if kind == "Archive" {
                            let parent = win::directory_name(&entry.source).ok_or_else(|| error::io(format!("原件路径缺少父目录：{}", entry.source)))?;
                            std::fs::create_dir_all(&parent).map_err(|e| error::io(e.to_string()))?;
                            check_step(&sess.manifest, &entry)?;
                        } else {
                            validate_rotation_fields(&entry)?;
                        }
                        Ok(())
                    })();
                    if let Err(err) = prep {
                        let result = stop_failed(sess, err.message(), kind == "Rotate", Some(err.message()));
                        return result;
                    }
                }
                if kind == "Delete" {
                    let prep = (|| -> R<()> {
                        let parent = win::directory_name(&entry.source).ok_or_else(|| error::io(format!("原件路径缺少父目录：{}", entry.source)))?;
                        std::fs::create_dir_all(&parent).map_err(|e| error::io(e.to_string()))?;
                        check_step(&sess.manifest, &entry)?;
                        win::copy_file_stream(&entry.target, &entry.source).map_err(error::io)?;
                        Ok(())
                    })();
                    match prep {
                        Ok(()) => {
                            let verify = (|| -> R<()> {
                                sess.retry_candidate = 0;
                                sess.restored += 1;
                                require_identity(&entry, &entry.source)?;
                                require_identity(&entry, &entry.target)?;
                                Ok(())
                            })();
                            if let Err(err) = verify {
                                let result = stop_failed(sess, err.message(), false, None);
                                return result;
                            }
                            if let Err(err) = finish_success(sess, &entry, entry_index) {
                                let result = stop_failed(sess, err.message(), false, None);
                                return result;
                            }
                            sess.index -= 1;
                            continue;
                        }
                        Err(err) => {
                            let result = stop_failed(sess, err.message(), false, None);
                            return result;
                        }
                    }
                }
                if kind == "Copy" {
                    let copy_result = (|| -> R<()> {
                        delete_verified_copy(&sess.manifest, &entry)?;
                        sess.retry_candidate = 0;
                        paths::require_absent(&entry.target)?;
                        require_source_identity(&entry, &entry.source)?;
                        Ok(())
                    })();
                    if let Err(err) = copy_result {
                        let result = stop_failed(sess, err.message(), false, None);
                        return result;
                    }
                    if let Err(err) = finish_success(sess, &entry, entry_index) {
                        let result = stop_failed(sess, err.message(), false, None);
                        return result;
                    }
                    sess.index -= 1;
                    continue;
                }
                sess.waiting = Some(WaitingAction { entry_index, kind, entry });
                return sess.final_result.clone().unwrap_or_else(|| done_result(false, String::new(), sess.path.clone(), sess.restored, sess.rotation_restored));
            }
            Err(err) => {
                return stop_failed(sess, err.message(), false, None);
            }
        }
    }
}

pub(crate) fn begin(ctx: &Context, manifest_path: Option<&str>, cancel: &Cancellation) -> J {
    if is_extension_record_path(manifest_path) {
        return J::obj(vec![("owner", J::Str("extension".to_owned()))]);
    }
    let original_path = manifest_path.unwrap_or("").to_owned();
    let mut result_path = original_path.clone();
    let fail_early = |message: String, path: &str| -> J {
        let result = done_result(false, message, path.to_owned(), 0, 0);
        let message_json = result.message.clone();
        J::obj(vec![("owner", J::Str("manifest".to_owned())), ("done", J::Bool(true)),
            ("result", result.to_json()), ("logs", J::Arr(vec![J::Str(message_json)]))])
    };
    let absolute = match paths::absolute_path(manifest_path) {
        Ok(p) => p,
        Err(err) => return fail_early(format!("撤销已停止：{}；本次已恢复 0 个原件，已确认 0 项。未确认动作不会自动重试。", err.message()), &original_path),
    };
    result_path = absolute.clone();
    let start_result = (|| -> R<Option<J>> {
        let batch_lock = match manifest::acquire_lock(ctx, &absolute, ".lock") {
            Ok(lock) => lock,
            Err(err) => return Err(err),
        };
        let writer_lock = match manifest::acquire_lock(ctx, &absolute, ".writer.lock") {
            Ok(lock) => lock,
            Err(err) => { drop(batch_lock); return Err(err); }
        };
        let mut manifest = match manifest::load_manifest(ctx, &absolute) {
            Ok(m) => m,
            Err(err) => { drop(writer_lock); drop(batch_lock); return Err(err); }
        };
        if manifest.entries.iter().any(|e| e.state == "Pending" || e.undo_state == "Pending") {
            drop(writer_lock); drop(batch_lock);
            return Err(error::io("存在未确认的 Pending 动作，不能自动撤销；请保留记录人工核对。"));
        }
        if manifest.state == "Undone" {
            return Ok(Some(J::obj(vec![("owner", J::Str("manifest".to_owned())), ("done", J::Bool(true)),
                ("result", done_result(true, "本批次已经撤销，未修改任何文件。".to_owned(), absolute.clone(), 0, 0).to_json()),
                ("logs", J::Arr(vec![J::Str("本批次已经撤销，未修改任何文件。".to_owned())]))])));
        }
        if let Err(err) = check_cancelled(cancel) { drop(writer_lock); drop(batch_lock); return Err(err); }
        if let Err(err) = preflight(ctx, &manifest, cancel) { drop(writer_lock); drop(batch_lock); return Err(err); }
        if let Err(err) = check_cancelled(cancel) { drop(writer_lock); drop(batch_lock); return Err(err); }
        manifest.state = "Undoing".to_owned();
        let journal = match Journal::new(ctx, &absolute, &mut manifest) {
            Ok(j) => j,
            Err(err) => { drop(writer_lock); drop(batch_lock); return Err(err); }
        };
        let id = NEXT_UNDO.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        let session = UndoSession {
            ctx: ctx.clone(), path: absolute.clone(), manifest, journal: Some(journal), started: true,
            retry_candidate: 0, confirmed: 0, restored: 0, rotation_restored: 0,
            index: 0, waiting: None, logs: Vec::new(), done: false, final_result: None,
            _batch_lock: Some(batch_lock), _writer_lock: Some(writer_lock),
        };
        let mut session = session;
        session.index = session.manifest.entries.len() as i32 - 1;
        undo_sessions().lock().unwrap().insert(id, std::sync::Arc::new(Mutex::new(session)));
        Ok(Some(J::obj(vec![("owner", J::Str("manifest".to_owned())), ("done", J::Bool(false)), ("sessionId", J::num_u(id)), ("manifestPath", J::Str(absolute.clone()))])))
    })();
    match start_result {
        Ok(Some(j)) => j,
        Ok(None) => fail_early("撤销已停止：未知错误；本次已恢复 0 个原件，已确认 0 项。未确认动作不会自动重试。".to_owned(), &result_path),
        Err(err) => fail_early(format!("撤销已停止：{}；本次已恢复 0 个原件，已确认 0 项。未确认动作不会自动重试。", err.message()), &result_path),
    }
}

pub(crate) fn advance(session_id: u64, cancel: &Cancellation, callback_ok: Option<bool>, callback_error: Option<String>, callback_stage: Option<String>) -> R<J> {
    let arc = undo_sessions().lock().unwrap().get(&session_id).cloned().ok_or_else(|| error::io("撤销会话不存在。"))?;
    let mut sess = arc.lock().unwrap();
    let result = advance_session(&mut sess, cancel, callback_ok, callback_error, callback_stage);
    let logs: Vec<J> = sess.logs.drain(..).map(J::Str).collect();
    let waiting = if let Some(w) = sess.waiting.as_ref() {
        let entry = if w.kind == "Archive" || w.kind == "Rotate" { Some(J::obj(vec![
            ("entryIndex", J::num_i(w.entry_index as i64)),
            ("kind", J::Str(w.kind.clone())),
            ("entry", manifest::entry_to_camel_json(&w.entry)),
        ])) } else { None };
        entry
    } else { None };
    let done = sess.done;
    let out = if let Some(waiting) = waiting {
        J::obj(vec![
            ("done", J::Bool(false)),
            ("action", J::Str(sess.waiting.as_ref().map(|w| w.kind.to_lowercase()).unwrap_or_default())),
            ("waiting", waiting),
            ("logs", J::Arr(logs)),
            ("root", J::Str(sess.manifest.root.clone())),
        ])
    } else if done {
        J::obj(vec![
            ("done", J::Bool(true)),
            ("result", result.to_json()),
            ("logs", J::Arr(logs)),
            ("root", J::Str(sess.manifest.root.clone())),
        ])
    } else {
        J::obj(vec![
            ("done", J::Bool(false)),
            ("action", J::Str("".to_owned())),
            ("logs", J::Arr(logs)),
        ])
    };
    if done {
        undo_sessions().lock().unwrap().remove(&session_id);
    }
    Ok(out)
}

pub(crate) fn fail(session_id: u64, message: &str) -> R<J> {
    let arc = undo_sessions().lock().unwrap().get(&session_id).cloned().ok_or_else(|| error::io("撤销会话不存在。"))?;
    let mut sess = arc.lock().unwrap();
    if sess.done {
        return Ok(J::obj(vec![("done", J::Bool(true)), ("result", sess.final_result.clone().unwrap().to_json()), ("logs", J::Arr(vec![]))]));
    }
    let result = stop_failed(&mut sess, message, false, None);
    let logs: Vec<J> = sess.logs.drain(..).map(J::Str).collect();
    undo_sessions().lock().unwrap().remove(&session_id);
    Ok(J::obj(vec![("done", J::Bool(true)), ("result", result.to_json()), ("logs", J::Arr(logs))]))
}

pub(crate) fn find_latest_manifest(ctx: &Context, root: &str) -> R<String> {
    paths::require_isolated_input_root(ctx, root)?;
    let root = paths::canonical_root(Some(root))?;
    let batches = paths::state_directory(ctx, &root, "batches")?;
    let current = paths::check_state_path(ctx, &batches)?;
    let legacy = paths::check_path(&root, &win::combine(&root, BATCH_FOLDER), true)?;
    let dirs: Vec<String> = if ctx.isolated { vec![current] } else { vec![current, legacy] };
    let mut newest = String::new();
    let mut newest_time: Option<std::time::SystemTime> = None;
    for directory in dirs {
        if !std::path::Path::new(&directory).is_dir() { continue; }
        let entries = std::fs::read_dir(&directory).map_err(|e| error::io(e.to_string()))?;
        for entry in entries {
            let entry = entry.map_err(|e| error::io(e.to_string()))?;
            let path = entry.path();
            if !path.is_dir() { continue; }
            let created = entry.metadata().ok().and_then(|m| m.created().ok());
            let Some(created) = created else { continue; };
            if let Some(previous) = newest_time {
                if created <= previous { continue; }
            }
            newest_time = Some(created);
            newest = path.to_string_lossy().into_owned();
        }
    }
    if newest.is_empty() { return Ok(String::new()); }
    Ok(win::combine(&newest, "manifest.json"))
}
