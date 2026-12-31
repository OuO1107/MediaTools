use std::collections::hash_map::Entry;
use std::collections::{HashMap, HashSet};
use std::sync::mpsc::{self, Sender};
use std::sync::{Arc, Condvar, Mutex, Weak};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use crate::error::AppError;
use crate::native::{NativeCore, WindowSnapshot};
use crate::protocol::{
    BossKeyBinding, BossKeyChord, BossKeyOptions, BossKeyPreset, path_file_name,
    validate_configuration,
};
use crate::winutil::lock;

#[derive(Debug, Clone)]
pub struct TransitionResult {
    pub error: i32,
    pub detail: String,
}

pub enum ConfigureError {
    InvalidOperation(String),
    Fatal(AppError),
}

struct TargetsState {
    bindings: Vec<BossKeyBinding>,
    last_located: Vec<BossKeyBinding>,
    presets: Vec<BossKeyPreset>,
    selected_preset_id: String,
    options: BossKeyOptions,
    hidden: Vec<WindowSnapshot>,
    hotkey_targets: Vec<BossKeyBinding>,
    transition: i64,
    intent_pending: bool,
    restore_posted: bool,
    retry_required: bool,
    last_transition: Option<TransitionResult>,
}

struct Pending {
    count: Mutex<usize>,
    cv: Condvar,
}

impl Pending {
    fn new() -> Self {
        Self {
            count: Mutex::new(0),
            cv: Condvar::new(),
        }
    }

    fn increment(&self) {
        let mut guard = lock(&self.count);
        *guard += 1;
    }

    fn decrement(&self) {
        let mut guard = lock(&self.count);
        if *guard > 0 {
            *guard -= 1;
        }
        self.cv.notify_all();
    }

    fn is_zero(&self) -> bool {
        *lock(&self.count) == 0
    }

    fn wait_zero(&self) {
        let mut guard = lock(&self.count);
        while *guard > 0 {
            guard = self
                .cv
                .wait(guard)
                .unwrap_or_else(|poison| poison.into_inner());
        }
    }
}

struct Job {
    version: i64,
    hide: bool,
    reuse: bool,
    error: i32,
}

pub struct Targets {
    core: Arc<NativeCore>,
    state: Mutex<TargetsState>,
    tx: Sender<Job>,
    pending: Arc<Pending>,
    _worker: Mutex<Option<JoinHandle<()>>>,
}

impl Targets {
    pub fn new(core: Arc<NativeCore>) -> Arc<Self> {
        let (tx, rx) = mpsc::channel::<Job>();
        let pending = Arc::new(Pending::new());
        let targets = Arc::new(Targets {
            core,
            state: Mutex::new(TargetsState {
                bindings: Vec::new(),
                last_located: Vec::new(),
                presets: Vec::new(),
                selected_preset_id: String::new(),
                options: BossKeyOptions::default(),
                hidden: Vec::new(),
                hotkey_targets: Vec::new(),
                transition: 0,
                intent_pending: false,
                restore_posted: false,
                retry_required: false,
                last_transition: None,
            }),
            tx,
            pending: pending.clone(),
            _worker: Mutex::new(None),
        });
        let weak: Weak<Targets> = Arc::downgrade(&targets);
        let worker_pending = pending;
        let handle = std::thread::Builder::new()
            .name("bosskey-targets".to_string())
            .spawn(move || {
                for job in rx {
                    if let Some(target) = weak.upgrade() {
                        target.complete_transition(job.version, job.hide, job.reuse, job.error);
                    }
                    worker_pending.decrement();
                }
            })
            .ok();
        if let Ok(mut slot) = targets._worker.lock() {
            *slot = handle;
        }
        targets
    }

    pub fn has_hidden(&self) -> bool {
        let guard = lock(&self.state);
        if !guard.hidden.is_empty() {
            return true;
        }
        drop(guard);
        self.pending.is_zero() && self.core.has_effects()
    }

    pub fn hidden_count(&self) -> usize {
        lock(&self.state).hidden.len()
    }

    pub fn effects_completed(&self) -> bool {
        self.pending.is_zero()
    }

    pub fn drain_effects(&self) {
        self.pending.wait_zero();
    }

    pub fn checkpoint(&self) -> Result<(), AppError> {
        self.drain_effects();
        self.core.checkpoint()
    }

    pub fn recovery_windows(&self) -> Vec<WindowSnapshot> {
        lock(&self.state).hidden.clone()
    }

    pub fn load_recovery(&self, windows: Vec<WindowSnapshot>) {
        lock(&self.state).hidden.extend(windows);
    }

    pub fn options(&self) -> BossKeyOptions {
        lock(&self.state).options.clone()
    }

    pub fn bindings(&self) -> Vec<BossKeyBinding> {
        lock(&self.state).bindings.clone()
    }

    pub fn presets(&self) -> Vec<BossKeyPreset> {
        lock(&self.state).presets.clone()
    }

    pub fn load_recovery_options(&self, options: BossKeyOptions, retry_on_startup: bool) {
        let mut guard = lock(&self.state);
        guard.options = options;
        guard.retry_required = retry_on_startup;
    }

    pub fn retry_required(&self) -> bool {
        lock(&self.state).retry_required
    }

    pub fn set_recovery_policy(&self, retry_on_startup: bool) {
        let retry = lock(&self.state).retry_required;
        self.core.set_recovery_policy(retry_on_startup || retry);
    }

    pub fn adopt_exit_policy(&self, restore_on_exit: bool) -> Result<(), AppError> {
        let retry_required = {
            let mut guard = lock(&self.state);
            guard.options.restore_on_exit = restore_on_exit;
            guard.retry_required
        };
        self.core
            .set_recovery_policy(restore_on_exit || retry_required);
        self.core.checkpoint()
    }

    pub fn last_transition(&self) -> Option<TransitionResult> {
        lock(&self.state).last_transition.clone()
    }

    pub fn toggle_immediate(&self) {
        let mut guard = lock(&self.state);
        let mut error = 0i32;
        let effects_completed = self.pending.is_zero();
        let has_hidden = !guard.hidden.is_empty() || (effects_completed && self.core.has_effects());
        let hide = !has_hidden || guard.restore_posted;
        let mut reuse = false;
        if hide {
            if guard.restore_posted
                && guard
                    .hidden
                    .iter()
                    .any(|snapshot| !self.core.is_restore_confirmed(snapshot))
            {
                return;
            }
            let mut fresh = Vec::new();
            for target in guard.hotkey_targets.clone() {
                let (ok, snapshot, failure) = self.core.capture_immediate(&target);
                if ok {
                    if let Some(snapshot) = snapshot {
                        fresh.push(snapshot);
                    }
                } else if failure != 0 {
                    error = failure;
                }
            }
            if fresh.is_empty() {
                let final_error = if error == 0 { 1168 } else { error };
                guard.last_transition = Some(TransitionResult {
                    error: final_error,
                    detail: "没有可隐藏的已定位窗口。".to_string(),
                });
                return;
            }
            reuse = guard.restore_posted && fresh == guard.hidden;
            guard.restore_posted = false;
            guard.intent_pending = !reuse;
            guard.hidden = fresh;
            let fresh_count = guard.hidden.len();
            if reuse {
                Self::post_hide_locked(&self.core, &mut guard, &mut error);
            }
            guard.last_transition = Some(TransitionResult {
                error: 997,
                detail: format!("已请求隐藏 {fresh_count} 个窗口，正在确认保护记录。"),
            });
        } else {
            if guard.intent_pending {
                guard.intent_pending = false;
                guard.hidden.clear();
            }
            guard.retry_required = true;
            let hidden = guard.hidden.clone();
            for snapshot in hidden {
                let (ok, failure) = self.core.restore_immediate(&snapshot);
                if !ok {
                    error = if failure == 0 { 1460 } else { failure };
                }
            }
            guard.restore_posted = error == 0 && !guard.hidden.is_empty();
            guard.last_transition = Some(TransitionResult {
                error: 997,
                detail: format!("已请求恢复，正在确认 {} 个窗口。", guard.hidden.len()),
            });
        }
        let version = guard.transition + 1;
        guard.transition = version;
        self.pending.increment();
        let sent = self.tx.send(Job {
            version,
            hide,
            reuse,
            error,
        });
        if sent.is_err() {
            self.pending.decrement();
        }
    }

    fn post_hide_locked(core: &NativeCore, state: &mut TargetsState, error: &mut i32) {
        let mut posted = Vec::new();
        let hidden = state.hidden.clone();
        for snapshot in hidden {
            let (ok, failure) = core.hide_immediate(&snapshot);
            if ok {
                posted.push(snapshot);
            } else if failure != 0 {
                *error = failure;
            }
        }
        state.hidden = posted;
        state.intent_pending = false;
        if state.hidden.is_empty() && *error == 0 {
            *error = 1168;
        }
    }

    fn complete_transition(&self, version: i64, hide: bool, reuse: bool, mut error: i32) {
        let run: Result<(), AppError> = (|| {
            self.core.set_recovery_policy(true);
            let mut warning = String::new();
            if hide {
                if !reuse {
                    self.core.checkpoint()?;
                }
                let targets: Vec<BossKeyBinding>;
                {
                    let mut guard = lock(&self.state);
                    if guard.transition != version {
                        return Ok(());
                    }
                    if !reuse {
                        Self::post_hide_locked(&self.core, &mut guard, &mut error);
                    }
                    guard.retry_required = false;
                    let mut seen = HashSet::new();
                    targets = guard
                        .hidden
                        .iter()
                        .filter(|snapshot| {
                            seen.insert((
                                snapshot.window.process_id,
                                snapshot.window.process_start_ticks,
                            ))
                        })
                        .map(|snapshot| snapshot.window.clone())
                        .collect();
                }
                if !reuse && self.core.has_effects() {
                    let mut recovered_warning = String::new();
                    let _ = self.core.recover_effects(&mut recovered_warning);
                    warning = recovered_warning;
                }
                let (hide_tray, pause_media) = {
                    let guard = lock(&self.state);
                    (guard.options.hide_tray, guard.options.pause_media)
                };
                let still_current = lock(&self.state).transition == version;
                if !targets.is_empty() && !self.core.has_effects() && still_current {
                    warning.push_str(&self.core.prepare(&targets, hide_tray, pause_media)?);
                }
            } else {
                let mut recovered_warning = String::new();
                if !self.core.recover_effects(&mut recovered_warning) && error == 0 {
                    error = 31;
                }
                warning = recovered_warning;
                if !self.confirm_restored(version) {
                    return Ok(());
                }
            }
            if lock(&self.state).transition != version {
                return Ok(());
            }
            self.core.checkpoint()?;
            let mut guard = lock(&self.state);
            if guard.transition != version {
                return Ok(());
            }
            if !hide && guard.retry_required && error == 0 {
                error = 1460;
            }
            let result = if hide {
                format!("已请求隐藏 {} 个窗口。", guard.hidden.len())
            } else if guard.retry_required {
                format!(
                    "仍有 {} 个窗口或保护记录待恢复，请重试。",
                    guard.hidden.len()
                )
            } else {
                "本次隐藏已恢复。".to_string()
            };
            guard.last_transition = Some(TransitionResult {
                error,
                detail: format!("{result}{warning}"),
            });
            Ok(())
        })();
        if let Err(failure) = run {
            self.handle_transition_failure(version, hide, &failure);
        }
    }

    fn handle_transition_failure(&self, version: i64, hide: bool, failure: &AppError) {
        {
            let mut guard = lock(&self.state);
            if guard.transition != version {
                return;
            }
            if guard.intent_pending {
                guard.hidden.clear();
                guard.intent_pending = false;
            } else if hide {
                let hidden = guard.hidden.clone();
                for saved in &hidden {
                    let _ = self.core.restore_immediate(saved);
                }
            }
            guard.retry_required = true;
        }
        let mut ignored = String::new();
        let _ = self.core.recover_effects(&mut ignored);
        let confirmed = self.confirm_restored(version);
        if confirmed {
            let _ = self.core.checkpoint();
        }
        let mut guard = lock(&self.state);
        if guard.transition == version {
            let suffix = if guard.retry_required {
                "仍有记录待恢复，请重试。"
            } else {
                "没有待恢复窗口。"
            };
            guard.last_transition = Some(TransitionResult {
                error: 31,
                detail: format!("后台保护操作失败（0x{:08X}）。{suffix}", failure.hresult),
            });
        }
    }

    fn confirm_restored(&self, version: i64) -> bool {
        let mut pending = lock(&self.state).hidden.clone();
        let deadline = Instant::now() + Duration::from_millis(500);
        loop {
            if lock(&self.state).transition != version {
                return false;
            }
            pending.retain(|snapshot| !self.core.is_restore_confirmed(snapshot));
            if pending.is_empty() || Instant::now() >= deadline {
                break;
            }
            std::thread::sleep(Duration::from_millis(25));
        }
        let mut guard = lock(&self.state);
        if guard.transition != version {
            return false;
        }
        guard.hidden = pending;
        guard.restore_posted = false;
        guard.retry_required = !guard.hidden.is_empty() || self.core.has_effects();
        true
    }

    pub fn configure(
        &self,
        bindings: &[BossKeyBinding],
        options: &BossKeyOptions,
        presets: &[BossKeyPreset],
        selected_preset_id: &str,
    ) -> Result<(), ConfigureError> {
        self.drain_effects();
        validate_configuration(
            bindings,
            options,
            presets,
            selected_preset_id,
            BossKeyChord::default(),
        )
        .map_err(ConfigureError::Fatal)?;
        if self.has_hidden() {
            return Err(ConfigureError::InvalidOperation(
                "请先恢复本次隐藏，再修改绑定或保护设置。".to_string(),
            ));
        }
        {
            let mut guard = lock(&self.state);
            guard.last_located = bindings.to_vec();
            guard.presets = presets.to_vec();
            guard.selected_preset_id = selected_preset_id.to_string();
            guard.options = options.clone();
        }
        self.refresh();
        Ok(())
    }

    pub fn refresh(&self) {
        if self.has_hidden() {
            return;
        }
        let windows = self.core.enumerate();
        self.refresh_with(windows);
    }

    pub fn refresh_with(&self, windows: Vec<BossKeyBinding>) {
        if !self.pending.is_zero() || self.has_hidden() {
            return;
        }
        let mut guard = lock(&self.state);
        let resolved = Self::resolve_all(
            &guard.last_located,
            &windows,
            guard.options.match_by_process_name,
        );
        guard.bindings = resolved;
        for index in 0..guard.bindings.len() {
            if guard.bindings[index].handle != 0 && index < guard.last_located.len() {
                guard.last_located[index] = guard.bindings[index].clone();
            }
        }
        let mut located: Vec<BossKeyBinding> = guard
            .bindings
            .iter()
            .filter(|binding| binding.handle != 0)
            .cloned()
            .collect();
        let hide_self = guard.options.hide_self;
        if hide_self && let Some(own) = self.core.get_own_window() {
            located.push(own);
        }
        let mut seen = HashSet::new();
        guard.hotkey_targets = located
            .into_iter()
            .filter(|binding| seen.insert(binding.handle))
            .collect();
    }

    pub fn hide(&self) -> Result<(bool, i32, String), AppError> {
        let mut error = 0i32;
        self.drain_effects();
        if self.has_hidden() {
            return Ok((false, 0, "本次隐藏尚未恢复。".to_string()));
        }
        self.refresh();
        let (bindings, options) = {
            let guard = lock(&self.state);
            (guard.bindings.clone(), guard.options.clone())
        };
        let mut windows: Vec<BossKeyBinding> = bindings
            .iter()
            .filter(|binding| binding.handle != 0)
            .cloned()
            .collect();
        let own = if options.hide_self {
            self.core.get_own_window()
        } else {
            None
        };
        if let Some(own) = own
            && windows.iter().all(|window| window.handle != own.handle)
        {
            windows.push(own);
        }
        if windows.is_empty() {
            return Ok((
                false,
                1168,
                "没有已定位的绑定窗口，请先绑定或启动目标程序。".to_string(),
            ));
        }
        let missing = bindings
            .iter()
            .filter(|binding| binding.handle == 0)
            .count();
        for window in &windows {
            let (ok, saved, capture_error) = self.core.capture(window);
            if ok {
                if let Some(saved) = saved {
                    lock(&self.state).hidden.push(saved);
                }
            } else if capture_error != 0 {
                error = capture_error;
            }
        }
        if lock(&self.state).hidden.is_empty() {
            return Ok((
                false,
                error,
                "未能取得窗口原状态，没有隐藏任何窗口。".to_string(),
            ));
        }
        self.core.set_recovery_policy(true);
        if let Err(failure) = self.core.checkpoint() {
            lock(&self.state).hidden.clear();
            return Err(failure);
        }
        let targets: Vec<BossKeyBinding> = {
            let guard = lock(&self.state);
            let mut seen = HashSet::new();
            guard
                .hidden
                .iter()
                .filter(|snapshot| {
                    seen.insert((
                        snapshot.window.process_id,
                        snapshot.window.process_start_ticks,
                    ))
                })
                .map(|snapshot| snapshot.window.clone())
                .collect()
        };
        let warning = self
            .core
            .prepare(&targets, options.hide_tray, options.pause_media)?;
        let mut confirmed = 0usize;
        let hidden_snapshot = lock(&self.state).hidden.clone();
        for saved in hidden_snapshot {
            let (ok, hide_error) = self.core.hide(&saved);
            if ok {
                confirmed += 1;
            } else if hide_error != 0 {
                error = hide_error;
            }
        }
        let hidden_count = lock(&self.state).hidden.len();
        let mut detail = format!(
            "已确认隐藏 {confirmed}/{} 个窗口；本次待恢复 {hidden_count} 个。",
            windows.len()
        );
        if missing != 0 {
            detail.push_str(&format!("另有 {missing} 个绑定未定位。"));
        }
        detail.push_str(&warning);
        Ok((
            error == 0 && missing == 0 && confirmed == windows.len(),
            error,
            detail,
        ))
    }

    pub fn restore(&self) -> Result<(bool, i32, String), AppError> {
        let mut error = 0i32;
        self.drain_effects();
        lock(&self.state).retry_required = true;
        self.core.set_recovery_policy(true);
        let mut warning = String::new();
        let effects = self.core.recover_effects(&mut warning);
        let snapshots = lock(&self.state).hidden.clone();
        for saved in snapshots {
            let (ok, restore_error) = self.core.restore(&saved);
            if ok {
                let mut guard = lock(&self.state);
                if let Some(index) = guard.hidden.iter().position(|item| item == &saved) {
                    guard.hidden.remove(index);
                }
            } else if restore_error != 0 {
                error = restore_error;
            }
            self.core.checkpoint()?;
        }
        self.core.checkpoint()?;
        let has_effects = self.core.has_effects();
        let (has_hidden, hidden_count) = {
            let mut guard = lock(&self.state);
            let hidden = !guard.hidden.is_empty() || has_effects;
            guard.retry_required = hidden;
            (hidden, guard.hidden.len())
        };
        let mut detail = if has_hidden {
            format!("仍有 {hidden_count} 个窗口或媒体/托盘记录待恢复，可重试。")
        } else {
            "本次隐藏已恢复。".to_string()
        };
        detail.push_str(&warning);
        Ok((effects && !has_hidden && error == 0, error, detail))
    }

    pub fn resolve(
        saved: &BossKeyBinding,
        windows: &[BossKeyBinding],
        match_by_process_name: bool,
    ) -> Option<BossKeyBinding> {
        if saved.needs_reselection {
            return None;
        }
        let saved_name = path_file_name(&saved.process_path);
        let mut candidates: Vec<&BossKeyBinding> = windows
            .iter()
            .filter(|window| {
                window.class_name == saved.class_name
                    && if match_by_process_name {
                        path_file_name(&window.process_path).to_lowercase()
                            == saved_name.to_lowercase()
                    } else {
                        window.process_path.to_lowercase() == saved.process_path.to_lowercase()
                    }
            })
            .collect();
        if !saved.process_path.is_empty() && !candidates.is_empty() {
            let same_path: Vec<&BossKeyBinding> = candidates
                .iter()
                .copied()
                .filter(|window| {
                    window.process_path.to_lowercase() == saved.process_path.to_lowercase()
                })
                .collect();
            if !same_path.is_empty() {
                candidates = same_path;
            }
        }
        if let Some(exact) = candidates.iter().find(|window| {
            window.handle == saved.handle
                && window.process_id == saved.process_id
                && window.process_start_ticks == saved.process_start_ticks
        }) {
            let mut result = (*exact).clone();
            result.id = saved.id.clone();
            return Some(result);
        }
        let instance: Vec<&BossKeyBinding> = candidates
            .iter()
            .copied()
            .filter(|window| window.process_start_ticks == saved.process_start_ticks)
            .collect();
        if !instance.is_empty() {
            candidates = instance;
        }
        let titled: Vec<&BossKeyBinding> = candidates
            .iter()
            .copied()
            .filter(|window| window.title == saved.title)
            .collect();
        if titled.len() == 1 {
            let mut result = titled[0].clone();
            result.id = saved.id.clone();
            return Some(result);
        }
        if candidates.len() == 1 {
            let mut result = candidates[0].clone();
            result.id = saved.id.clone();
            return Some(result);
        }
        None
    }

    pub fn resolve_all(
        saved: &[BossKeyBinding],
        windows: &[BossKeyBinding],
        match_by_process_name: bool,
    ) -> Vec<BossKeyBinding> {
        let mut located: Vec<BossKeyBinding> = saved
            .iter()
            .map(|binding| {
                let mut copy = binding.clone();
                copy.handle = 0;
                copy
            })
            .collect();
        let mut claimed = HashSet::new();
        let mut seen_live = HashSet::new();
        let live: Vec<&BossKeyBinding> = windows
            .iter()
            .filter(|window| window.handle != 0 && seen_live.insert(window.handle))
            .collect();
        for index in 0..saved.len() {
            let original = &saved[index];
            let exact = live.iter().copied().find(|window| {
                window.handle == original.handle
                    && window.process_id == original.process_id
                    && window.process_start_ticks == original.process_start_ticks
                    && window.class_name == original.class_name
                    && window.process_path.to_lowercase() == original.process_path.to_lowercase()
            });
            let Some(exact) = exact else {
                continue;
            };
            if original.needs_reselection {
                continue;
            }
            if claimed.insert(exact.handle) {
                let mut result = exact.clone();
                result.id = original.id.clone();
                located[index] = result;
            } else {
                located[index].needs_reselection = true;
            }
        }
        let remaining: Vec<BossKeyBinding> = live
            .iter()
            .copied()
            .filter(|window| !claimed.contains(&window.handle))
            .cloned()
            .collect();
        let mut proposals: HashMap<i64, usize> = HashMap::new();
        for index in 0..saved.len() {
            if located[index].handle != 0 || located[index].needs_reselection {
                continue;
            }
            let found = Self::resolve(&saved[index], &remaining, match_by_process_name);
            let Some(found) = found else {
                let saved_name = path_file_name(&saved[index].process_path);
                let has_conflict = live.iter().any(|window| {
                    window.class_name == saved[index].class_name
                        && if match_by_process_name {
                            path_file_name(&window.process_path).to_lowercase()
                                == saved_name.to_lowercase()
                        } else {
                            window.process_path.to_lowercase()
                                == saved[index].process_path.to_lowercase()
                        }
                });
                if has_conflict {
                    located[index].needs_reselection = true;
                }
                continue;
            };
            match proposals.entry(found.handle) {
                Entry::Vacant(slot) => {
                    slot.insert(index);
                    located[index] = found;
                }
                Entry::Occupied(slot) => {
                    let other = *slot.get();
                    let mut replacement = saved[other].clone();
                    replacement.handle = 0;
                    replacement.needs_reselection = true;
                    located[other] = replacement;
                    located[index].needs_reselection = true;
                }
            }
        }
        located
    }
}

#[cfg(test)]
mod tests {
    #![allow(clippy::unwrap_used)]
    use super::*;
    use crate::protocol::new_guid_n;

    fn binding(id: &str, path: &str, pid: i32, handle: i64) -> BossKeyBinding {
        BossKeyBinding {
            id: id.to_string(),
            process_path: path.to_string(),
            process_start_ticks: 100,
            process_id: pid,
            handle,
            title: "Doc".to_string(),
            class_name: "Notepad".to_string(),
            needs_reselection: false,
        }
    }

    #[test]
    fn resolve_exact_and_single_fallback() {
        let saved = binding(
            "0123456789abcdef0123456789abcdef",
            "C:\\Windows\\notepad.exe",
            10,
            100,
        );
        let mut exact = binding(&new_guid_n(), "C:\\Windows\\notepad.exe", 10, 100);
        exact.id = new_guid_n();
        let found = Targets::resolve(&saved, &[exact], true).unwrap();
        assert_eq!(found.id, saved.id);
        assert_eq!(found.handle, 100);
    }

    #[test]
    fn resolve_all_claims_exact_first_and_conflicts() {
        let first = binding("11111111111111111111111111111111", "C:\\a\\app.exe", 1, 10);
        let second = binding("22222222222222222222222222222222", "C:\\b\\app.exe", 2, 20);
        let live = vec![binding(&new_guid_n(), "C:\\a\\app.exe", 1, 10)];
        let resolved = Targets::resolve_all(&[first, second], &live, true);
        assert_eq!(resolved[0].handle, 10);
        assert_eq!(resolved[1].handle, 0);
        assert!(resolved[1].needs_reselection);
    }
}
