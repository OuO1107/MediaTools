use std::sync::Arc;

use crate::error::AppError;
use crate::native::NativeCore;
use crate::protocol::{
    BossKeyBinding, BossKeyChord, BossKeyOptions, BossKeyPacket, BossKeyPreset, truncate_utf16,
};
use crate::targets::{ConfigureError, Targets};

pub struct Session {
    core: Arc<NativeCore>,
    targets: Arc<Targets>,
    registration: i32,
    error: i32,
    detail: String,
    ok: bool,
    resume_registered: bool,
    last_was_hotkey: bool,
    pending_hello: Option<BossKeyPacket>,
    chord: BossKeyChord,
    registered: bool,
    suspended: bool,
}

impl Session {
    pub fn new(core: Arc<NativeCore>, targets: Arc<Targets>) -> Self {
        Self {
            core,
            targets,
            registration: 1,
            error: 0,
            detail: "尚未注册热键。".to_string(),
            ok: true,
            resume_registered: false,
            last_was_hotkey: false,
            pending_hello: None,
            chord: BossKeyChord::default(),
            registered: false,
            suspended: false,
        }
    }

    pub fn targets(&self) -> &Arc<Targets> {
        &self.targets
    }

    pub fn core(&self) -> Arc<NativeCore> {
        self.core.clone()
    }

    pub fn chord(&self) -> BossKeyChord {
        self.chord
    }

    pub fn has_hidden(&self) -> bool {
        self.targets.has_hidden()
    }

    pub fn status(&self, id: i32) -> BossKeyPacket {
        let transition = if self.last_was_hotkey {
            self.targets.last_transition()
        } else {
            None
        };
        let detail_raw = match &transition {
            Some(value) => value.detail.clone(),
            None => self.detail.clone(),
        };
        let detail = truncate_utf16(&detail_raw, 512);
        let (ok, error) = match &transition {
            Some(value) => (value.error == 0, value.error),
            None => (self.ok, self.error),
        };
        BossKeyPacket {
            version: 2,
            id,
            kind: "status".to_string(),
            modifiers: self.chord.modifiers,
            key: self.chord.key,
            registered: self.registered,
            suspended: self.suspended,
            hidden: self.has_hidden(),
            ok,
            error,
            detail,
            bindings: self.targets.bindings(),
            presets: Vec::new(),
            selected_preset_id: String::new(),
            candidates: Vec::new(),
            options: self.targets.options(),
            hidden_count: self.targets.hidden_count() as i32,
            more_candidates: false,
        }
    }

    pub fn defer_hello(&mut self, request: &BossKeyPacket) -> Result<(), AppError> {
        self.pending_hello = Some(request.clone());
        self.targets
            .adopt_exit_policy(request.options.restore_on_exit)?;
        if self.registered {
            self.result(
                false,
                170,
                "有上次未恢复的记录，恢复后将应用绑定和保护设置。",
            );
        }
        Ok(())
    }

    pub fn apply_pending_hello(&mut self) -> Result<(), AppError> {
        let Some(request) = self.pending_hello.clone() else {
            return Ok(());
        };
        if self.has_hidden() || !self.targets.effects_completed() {
            return Ok(());
        }
        match self.targets.configure(
            &request.bindings,
            &request.options,
            &request.presets,
            &request.selected_preset_id,
        ) {
            Ok(()) => {
                self.pending_hello = None;
                Ok(())
            }
            Err(ConfigureError::InvalidOperation(message)) => {
                Err(AppError::invalid_operation(message))
            }
            Err(ConfigureError::Fatal(error)) => Err(error),
        }
    }

    pub fn configure(
        &mut self,
        bindings: &[BossKeyBinding],
        options: &BossKeyOptions,
        presets: &[BossKeyPreset],
        selected_preset_id: &str,
    ) -> Result<(), AppError> {
        match self
            .targets
            .configure(bindings, options, presets, selected_preset_id)
        {
            Ok(()) => {
                self.pending_hello = None;
                self.result(
                    true,
                    0,
                    &format!("已应用 {} 个绑定窗口及保护设置。", bindings.len()),
                );
                Ok(())
            }
            Err(ConfigureError::InvalidOperation(message)) => {
                self.result(false, 170, &message);
                Ok(())
            }
            Err(ConfigureError::Fatal(error)) => Err(error),
        }
    }

    pub fn refresh(&self) {
        self.targets.refresh();
    }

    pub fn enumerate(&self) -> Vec<BossKeyBinding> {
        self.core.enumerate()
    }

    pub fn foreground(&mut self) -> Vec<BossKeyBinding> {
        let window = self.core.get_foreground();
        self.result(
            window.is_some(),
            if window.is_some() { 0 } else { 1168 },
            if window.is_some() {
                "已取得当前前台窗口。"
            } else {
                "当前前台窗口不可绑定，请切换到其他程序后重试。"
            },
        );
        match window {
            Some(window) => vec![window],
            None => Vec::new(),
        }
    }

    fn result(&mut self, ok: bool, error: i32, detail: &str) {
        self.last_was_hotkey = false;
        self.ok = ok;
        self.error = error;
        self.detail = detail.to_string();
    }

    pub fn apply(&mut self, chord: BossKeyChord) -> Result<(), AppError> {
        if !chord.is_valid() {
            self.result(false, 87, "热键无效。F12为系统保留键；单键只允许功能键。");
            return Ok(());
        }
        if self.registered && chord == self.chord {
            self.result(true, 0, "热键已注册。 ");
            return Ok(());
        }
        let next = if self.registration == 1 { 2 } else { 1 };
        let (ok, error) = self.core.register_hotkey(next, chord);
        if !ok {
            self.result(false, error, "热键注册失败，可能被占用；原热键未改变。");
            return Ok(());
        }
        if self.registered {
            let (unregistered, old_error) = self.core.unregister_hotkey(self.registration);
            if !unregistered {
                let (rolled_back, rollback_error) = self.core.unregister_hotkey(next);
                if !rolled_back {
                    return Err(AppError::invalid_operation(format!(
                        "释放热键失败（{old_error}），回滚也失败（{rollback_error}），退出清理。"
                    )));
                }
                self.result(false, old_error, "释放旧热键失败，已撤回新注册。");
                return Ok(());
            }
        }
        self.registration = next;
        self.chord = chord;
        self.registered = true;
        self.suspended = false;
        self.result(true, 0, "热键已注册；按一次藏好，再按一次回来。");
        Ok(())
    }

    pub fn suspend(&mut self) {
        if self.suspended {
            self.result(true, 0, "热键已经暂停。");
            return;
        }
        let was_registered = self.registered;
        if self.registered {
            let (ok, error) = self.core.unregister_hotkey(self.registration);
            if !ok {
                self.result(false, error, "无法暂停热键，未进入录制。");
                return;
            }
        }
        self.resume_registered = was_registered;
        self.registered = false;
        self.suspended = true;
        self.result(true, 0, "录制期间热键已暂停；取消或离页时恢复。");
    }

    pub fn resume(&mut self) -> Result<(), AppError> {
        if !self.suspended {
            self.result(
                true,
                0,
                if self.registered {
                    "热键保持注册。"
                } else {
                    "此前未注册，仍未布防。"
                },
            );
            return Ok(());
        }
        if !self.resume_registered {
            self.suspended = false;
            self.result(true, 0, "录制已结束；此前未注册，仍未布防。");
            return Ok(());
        }
        let chord = self.chord;
        self.apply(chord)
    }

    pub fn toggle(&mut self, id: i32) {
        if !self.registered || self.suspended || id != self.registration {
            return;
        }
        self.targets.toggle_immediate();
        self.last_was_hotkey = true;
    }

    pub fn toggle_all(&mut self) -> Result<(), AppError> {
        self.targets.drain_effects();
        if self.has_hidden() {
            return self.restore();
        }
        let (ok, error, detail) = self.targets.hide()?;
        self.result(ok, error, &detail);
        Ok(())
    }

    pub fn restore(&mut self) -> Result<(), AppError> {
        self.targets.drain_effects();
        self.targets.set_recovery_policy(true);
        let (ok, error, detail) = self.targets.restore()?;
        if ok {
            self.apply_pending_hello()?;
        }
        self.result(ok, error, &detail);
        Ok(())
    }

    pub fn restore_for_exit(&mut self) -> Result<(), AppError> {
        if self.targets.options().restore_on_exit {
            self.restore()?;
        }
        Ok(())
    }

    pub fn close(&mut self, force_restore: bool) -> Result<(), AppError> {
        let outcome: Result<(), AppError> = (|| {
            self.targets.drain_effects();
            let restore_on_exit = self.targets.options().restore_on_exit;
            if force_restore || restore_on_exit {
                self.restore()?;
            } else if !self.targets.retry_required() {
                self.targets.set_recovery_policy(false);
                self.result(true, 0, "退出自动恢复已关闭；显式恢复仍可用。");
            }
            Ok(())
        })();
        let mut pending_error = outcome.err();
        let checkpoint_result = self.targets.checkpoint();
        if self.registered {
            let (ok, error) = self.core.unregister_hotkey(self.registration);
            if !ok {
                self.result(false, error, "窗口已请求恢复，但热键释放失败，进程将退出。");
            } else {
                self.registered = false;
                self.suspended = false;
            }
        } else {
            self.registered = false;
            self.suspended = false;
        }
        checkpoint_result?;
        if let Some(error) = pending_error.take() {
            return Err(error);
        }
        Ok(())
    }
}
