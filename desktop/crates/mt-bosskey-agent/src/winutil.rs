use windows::Win32::Foundation::{CloseHandle, FILETIME, HANDLE, HLOCAL, LocalFree};
use windows::Win32::Security::Authorization::ConvertSidToStringSidW;
use windows::Win32::Security::{
    CheckTokenMembership, CreateWellKnownSid, GetTokenInformation, PSID, TOKEN_QUERY, TOKEN_USER,
    TokenUser, WinBuiltinAdministratorsSid,
};
use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::System::Threading::{
    GetCurrentProcess, OpenProcessToken, PROCESS_ACCESS_RIGHTS,
};
use windows::core::{PCWSTR, PWSTR};

use crate::error::AppError;

pub fn lock<T>(mutex: &std::sync::Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|poison| poison.into_inner())
}

pub const FILETIME_EPOCH_OFFSET_TICKS: i64 = 504_911_232_000_000_000;

pub fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn from_wide(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

pub fn pcwstr(wide: &[u16]) -> PCWSTR {
    PCWSTR(wide.as_ptr())
}

pub fn win32_code_from_error(error: &windows::core::Error) -> u32 {
    let hr = error.code().0 as u32;
    if (hr & 0xFFFF_0000) == 0x8007_0000 {
        hr & 0xFFFF
    } else {
        hr
    }
}

pub fn last_error_code() -> u32 {
    unsafe { windows::Win32::Foundation::GetLastError().0 }
}

/// Owned Win32 handle; safe to move between threads because handle ownership is unique.
pub struct OwnedHandle(pub HANDLE);

unsafe impl Send for OwnedHandle {}
unsafe impl Sync for OwnedHandle {}

impl OwnedHandle {
    pub fn new(handle: HANDLE) -> Self {
        Self(handle)
    }

    pub fn raw(&self) -> HANDLE {
        self.0
    }
}

impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.0.is_null() && !self.0.is_invalid() {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
}

pub fn pwstr_to_string_free(ptr: PWSTR) -> String {
    if ptr.0.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    unsafe {
        while *ptr.0.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(ptr.0, len);
        let text = String::from_utf16_lossy(slice);
        CoTaskMemFree(Some(ptr.0 as *const core::ffi::c_void));
        text
    }
}

pub fn sid_to_string(sid: PSID) -> Option<String> {
    if sid.0.is_null() {
        return None;
    }
    let mut text = PWSTR::null();
    unsafe {
        ConvertSidToStringSidW(sid, &mut text).ok()?;
        if text.0.is_null() {
            return None;
        }
        let mut len = 0usize;
        while *text.0.add(len) != 0 {
            len += 1;
        }
        let text_value = String::from_utf16_lossy(std::slice::from_raw_parts(text.0, len));
        let _ = LocalFree(Some(HLOCAL(text.0 as *mut core::ffi::c_void)));
        Some(text_value)
    }
}

pub fn token_user_sid(token: HANDLE) -> Result<String, AppError> {
    let mut length = 0u32;
    let _ = unsafe { GetTokenInformation(token, TokenUser, None, 0, &mut length) };
    if length == 0 {
        return Err(AppError::win32(last_error_code(), "无法读取访问令牌用户。"));
    }
    let words = (length as usize).div_ceil(8);
    let mut buffer = vec![0u64; words.max(1)];
    unsafe {
        GetTokenInformation(
            token,
            TokenUser,
            Some(buffer.as_mut_ptr() as *mut core::ffi::c_void),
            length,
            &mut length,
        )
    }
    .map_err(|e| AppError::windows(&e, None))?;
    let user = unsafe { &*(buffer.as_ptr() as *const TOKEN_USER) };
    sid_to_string(user.User.Sid).ok_or_else(|| AppError::invalid_operation("无法读取当前用户SID。"))
}

pub fn open_process_token(process: HANDLE) -> Result<OwnedHandle, AppError> {
    let mut token = HANDLE::default();
    unsafe { OpenProcessToken(process, TOKEN_QUERY, &mut token) }
        .map_err(|e| AppError::windows(&e, None))?;
    Ok(OwnedHandle::new(token))
}

pub fn process_user_sid(process: HANDLE) -> Result<String, AppError> {
    let token = open_process_token(process)?;
    token_user_sid(token.raw())
}

pub fn current_sid() -> Result<String, AppError> {
    let token = open_process_token(unsafe { GetCurrentProcess() })?;
    token_user_sid(token.raw())
}

pub fn is_elevated() -> bool {
    unsafe {
        let mut buffer = [0u64; 16];
        let mut size: u32 = (buffer.len() * 8) as u32;
        let sid = PSID(buffer.as_mut_ptr() as *mut core::ffi::c_void);
        if CreateWellKnownSid(WinBuiltinAdministratorsSid, None, Some(sid), &mut size).is_err() {
            return false;
        }
        let mut member = windows::core::BOOL(0);
        if CheckTokenMembership(None, sid, &mut member).is_err() {
            return false;
        }
        member.as_bool()
    }
}

pub fn filetime_to_ticks(ft: FILETIME) -> i64 {
    let raw = ((ft.dwHighDateTime as u64) << 32) | ft.dwLowDateTime as u64;
    (raw as i64).saturating_add(FILETIME_EPOCH_OFFSET_TICKS)
}

pub unsafe fn query_process_start_ticks(handle: HANDLE) -> Result<i64, AppError> {
    let mut created = FILETIME::default();
    let mut exit = FILETIME::default();
    let mut kernel = FILETIME::default();
    let mut user = FILETIME::default();
    unsafe {
        windows::Win32::System::Threading::GetProcessTimes(
            handle,
            &mut created,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    }
    .map_err(|e| AppError::windows(&e, None))?;
    Ok(filetime_to_ticks(created))
}

pub fn open_process(pid: u32, access: u32) -> Result<OwnedHandle, AppError> {
    unsafe {
        windows::Win32::System::Threading::OpenProcess(PROCESS_ACCESS_RIGHTS(access), false, pid)
    }
    .map_err(|e| AppError::windows(&e, None))
    .map(OwnedHandle::new)
}
