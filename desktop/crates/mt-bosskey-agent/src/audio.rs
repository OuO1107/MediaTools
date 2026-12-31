use std::sync::Mutex;

use windows::Win32::Foundation::E_FAIL;
use windows::Win32::Media::Audio::{
    IAudioSessionControl2, IAudioSessionEnumerator, IAudioSessionManager2, IMMDeviceEnumerator,
    ISimpleAudioVolume, MMDeviceEnumerator, eConsole, eMultimedia, eRender,
};
use windows::Win32::System::Com::{
    CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
};
use windows::core::{GUID, Interface, PCWSTR};

use crate::error::AppError;
use crate::native::NativeCore;
use crate::protocol::BossKeyBinding;
use crate::recovery::AudioSnapshot;
use crate::winutil::{lock, pwstr_to_string_free, to_wide};

pub const AUDIO_CONTEXT: GUID = GUID::from_u128(0xb055_b055_b055_4000_9000_0000_0000_0001);

struct ComGuard {
    initialized: bool,
}

impl ComGuard {
    fn new() -> Self {
        let hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        Self {
            initialized: hr.is_ok(),
        }
    }
}

impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.initialized {
            unsafe { CoUninitialize() };
        }
    }
}

pub struct AudioRecord {
    pub process: BossKeyBinding,
    pub volume: ISimpleAudioVolume,
    pub was_muted: bool,
    pub device_id: String,
    pub instance_id: String,
}

unsafe impl Send for AudioRecord {}

pub struct AudioState {
    pub pending: Vec<AudioSnapshot>,
    pub records: Vec<AudioRecord>,
}

impl AudioState {
    pub fn new() -> Self {
        Self {
            pending: Vec::new(),
            records: Vec::new(),
        }
    }

    pub fn has_records(&self) -> bool {
        !self.records.is_empty() || !self.pending.is_empty()
    }

    pub fn export(&self) -> Vec<AudioSnapshot> {
        let mut result = self.pending.clone();
        for record in &self.records {
            result.push(AudioSnapshot {
                process: record.process.clone(),
                device_id: record.device_id.clone(),
                instance_id: record.instance_id.clone(),
                was_muted: record.was_muted,
            });
        }
        result
    }

    pub fn load(&mut self, records: &[AudioSnapshot]) {
        self.pending.extend_from_slice(records);
    }
}

impl Default for AudioState {
    fn default() -> Self {
        Self::new()
    }
}

pub fn mute(
    core: &NativeCore,
    state: &Mutex<AudioState>,
    windows: &[BossKeyBinding],
    persist: &dyn Fn() -> Result<(), AppError>,
) -> Result<String, AppError> {
    let _com = ComGuard::new();
    let outer: Result<Result<String, AppError>, windows::core::Error> = (|| {
        let enumerator: IMMDeviceEnumerator =
            unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) }?;
        let device = match unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia) } {
            Ok(device) => device,
            Err(_) => unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }?,
        };
        let device_id = pwstr_to_string_free(unsafe { device.GetId()? });
        let manager: IAudioSessionManager2 = unsafe { device.Activate(CLSCTX_ALL, None) }?;
        let sessions: IAudioSessionEnumerator = unsafe { manager.GetSessionEnumerator()? };
        let count = unsafe { sessions.GetCount()? };
        if count > 512 {
            return Ok(Ok("音频会话数量超限，未执行静音兜底。".to_string()));
        }
        let mut warning = String::new();
        for index in 0..count {
            let outcome: Result<Option<(BossKeyBinding, usize, bool)>, windows::core::Error> =
                (|| {
                    let control = unsafe { sessions.GetSession(index)? };
                    let Ok(control2) = control.cast::<IAudioSessionControl2>() else {
                        return Ok(None);
                    };
                    let Ok(volume) = control.cast::<ISimpleAudioVolume>() else {
                        return Ok(None);
                    };
                    let pid = unsafe { control2.GetProcessId()? };
                    let Some(target) = windows
                        .iter()
                        .find(|w| w.process_id as u32 == pid && core.process_identity(w) == 0)
                        .cloned()
                    else {
                        return Ok(None);
                    };
                    let muted = unsafe { volume.GetMute()? }.as_bool();
                    let instance_id =
                        pwstr_to_string_free(unsafe { control2.GetSessionInstanceIdentifier()? });
                    if device_id.is_empty() || instance_id.is_empty() {
                        return Err(windows::core::Error::from(E_FAIL));
                    }
                    let record_index = {
                        let mut guard = lock(state);
                        guard.records.push(AudioRecord {
                            process: target.clone(),
                            volume,
                            was_muted: muted,
                            device_id: device_id.clone(),
                            instance_id,
                        });
                        guard.records.len() - 1
                    };
                    Ok(Some((target, record_index, muted)))
                })();
            match outcome {
                Err(_) => {
                    warning = "部分音频会话未确认静音；暂停消息已单独尝试。".to_string();
                }
                Ok(None) => {}
                Ok(Some((target, record_index, muted))) => {
                    if let Err(error) = persist() {
                        return Ok(Err(error));
                    }
                    if core.process_identity(&target) != 0 {
                        continue;
                    }
                    if !muted {
                        let result = {
                            let guard = lock(state);
                            if let Some(record) = guard.records.get(record_index) {
                                unsafe { record.volume.SetMute(true, &AUDIO_CONTEXT) }
                            } else {
                                Ok(())
                            }
                        };
                        if result.is_err() {
                            warning = "部分音频会话未确认静音；暂停消息已单独尝试。".to_string();
                        }
                    }
                }
            }
        }
        Ok(Ok(warning))
    })();
    match outer {
        Ok(Ok(value)) => Ok(value),
        Ok(Err(fatal)) => Err(fatal),
        Err(_) => Ok("媒体暂停已尝试；音频静音兜底不可用。".to_string()),
    }
}

pub fn restore(core: &NativeCore, state: &Mutex<AudioState>) -> (bool, String) {
    let _com = ComGuard::new();
    let mut warning = String::new();
    let records = {
        let mut guard = lock(state);
        std::mem::take(&mut guard.records)
    };
    let mut kept_records = Vec::new();
    for record in records {
        let identity = core.process_identity(&record.process);
        if identity != 1400 {
            if identity != 0 {
                warning = "部分音频会话身份暂不可核验，保留恢复记录。".to_string();
                kept_records.push(record);
                continue;
            }
            let result = unsafe { record.volume.SetMute(record.was_muted, &AUDIO_CONTEXT) };
            if result.is_err() {
                warning = "部分音频静音状态未恢复，可重试。".to_string();
                kept_records.push(record);
                continue;
            }
        }
    }
    {
        let mut guard = lock(state);
        let mut merged = kept_records;
        merged.append(&mut guard.records);
        guard.records = merged;
    }

    let pending = {
        let mut guard = lock(state);
        std::mem::take(&mut guard.pending)
    };
    let mut kept_pending = Vec::new();
    for saved in pending {
        let identity = core.process_identity(&saved.process);
        if identity == 1400 {
            continue;
        }
        if identity != 0 {
            warning = "部分音频会话身份暂不可核验，保留恢复记录。".to_string();
            kept_pending.push(saved);
            continue;
        }
        match restore_persisted(core, &saved) {
            Ok(true) => {}
            Ok(false) => {
                warning = "部分原音频会话暂不可恢复，保留恢复记录。".to_string();
                kept_pending.push(saved);
            }
            Err(_) => {
                warning = "部分原音频设备/会话不可访问，保留恢复记录。".to_string();
                kept_pending.push(saved);
            }
        }
    }
    {
        let mut guard = lock(state);
        let mut merged = kept_pending;
        merged.append(&mut guard.pending);
        guard.pending = merged;
    }
    let complete = {
        let guard = lock(state);
        guard.records.is_empty() && guard.pending.is_empty()
    };
    (complete, warning)
}

fn restore_persisted(
    core: &NativeCore,
    saved: &AudioSnapshot,
) -> Result<bool, windows::core::Error> {
    let _com = ComGuard::new();
    let enumerator: IMMDeviceEnumerator =
        unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) }?;
    let wide_id = to_wide(&saved.device_id);
    let device = unsafe { enumerator.GetDevice(PCWSTR(wide_id.as_ptr()))? };
    let manager: IAudioSessionManager2 = unsafe { device.Activate(CLSCTX_ALL, None) }?;
    let sessions: IAudioSessionEnumerator = unsafe { manager.GetSessionEnumerator()? };
    let count = unsafe { sessions.GetCount()? };
    if count > 512 {
        return Ok(false);
    }
    for index in 0..count {
        let result: Result<Option<bool>, windows::core::Error> = (|| {
            let control = unsafe { sessions.GetSession(index)? };
            let Ok(control2) = control.cast::<IAudioSessionControl2>() else {
                return Ok(None);
            };
            let Ok(volume) = control.cast::<ISimpleAudioVolume>() else {
                return Ok(None);
            };
            let pid = unsafe { control2.GetProcessId()? };
            let instance =
                pwstr_to_string_free(unsafe { control2.GetSessionInstanceIdentifier()? });
            if pid != saved.process.process_id as u32 || instance != saved.instance_id {
                return Ok(None);
            }
            if core.process_identity(&saved.process) != 0 {
                return Ok(Some(false));
            }
            unsafe { volume.SetMute(saved.was_muted, &AUDIO_CONTEXT)? };
            Ok(Some(true))
        })();
        match result {
            Ok(None) => continue,
            Ok(Some(false)) => return Ok(false),
            Ok(Some(true)) => return Ok(true),
            Err(error) => return Err(error),
        }
    }
    Ok(true)
}
