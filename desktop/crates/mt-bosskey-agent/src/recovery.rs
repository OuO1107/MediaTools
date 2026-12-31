use std::ffi::c_void;
use std::path::{Path, PathBuf};
use std::ptr::null_mut;

use serde::{Deserialize, Serialize};
use windows::Win32::Foundation::{
    ERROR_ALREADY_EXISTS, ERROR_FILE_EXISTS, ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND,
    GetLastError, HANDLE, HLOCAL, LocalFree, NO_ERROR,
};
use windows::Win32::Security::Authorization::{
    ConvertStringSecurityDescriptorToSecurityDescriptorW, GetNamedSecurityInfoW, SE_FILE_OBJECT,
};
use windows::Win32::Security::{
    ACCESS_ALLOWED_ACE, ACL, DACL_SECURITY_INFORMATION, GetAce, GetSecurityDescriptorControl,
    GetSecurityDescriptorDacl, GetSecurityDescriptorOwner, OWNER_SECURITY_INFORMATION,
    PSECURITY_DESCRIPTOR, PSID, SE_DACL_PROTECTED, SECURITY_ATTRIBUTES,
};
use windows::Win32::Storage::FileSystem::{
    CREATE_NEW, CreateDirectoryW, CreateFileW, DeleteFileW, FILE_ATTRIBUTE_NORMAL, FILE_SHARE_NONE,
    FILE_SHARE_READ, FlushFileBuffers, GetFileAttributesW, GetFileSizeEx, INVALID_FILE_ATTRIBUTES,
    MOVEFILE_REPLACE_EXISTING, MoveFileExW, OPEN_EXISTING, ReadFile, WriteFile,
};
use windows::core::BOOL;

use crate::error::AppError;
use crate::protocol::{BossKeyBinding, BossKeyOptions};
use crate::winutil::{
    OwnedHandle, last_error_code, pcwstr, sid_to_string, to_wide, win32_code_from_error,
};

pub const DIRECTORY_SDDL: &str = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
pub const FILE_SDDL: &str = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
const MAX_RECOVERY_BYTES: usize = 4 * 1024 * 1024;
const FULL_CONTROL_MASK: u32 = 0x001F_01FF;
const ACCESS_ALLOWED_ACE_TYPE: u8 = 0;
const FILE_ATTRIBUTE_DIRECTORY_RAW: u32 = 0x10;
const FILE_ATTRIBUTE_REPARSE_RAW: u32 = 0x400;

pub struct SecurityDescriptor(PSECURITY_DESCRIPTOR);

impl Drop for SecurityDescriptor {
    fn drop(&mut self) {
        if !self.0.0.is_null() {
            unsafe {
                let _ = LocalFree(Some(HLOCAL(self.0.0)));
            }
        }
    }
}

pub fn convert_sddl(sddl: &str) -> Result<SecurityDescriptor, AppError> {
    let wide = to_wide(sddl);
    let mut descriptor = PSECURITY_DESCRIPTOR(null_mut());
    unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            pcwstr(&wide),
            1,
            &mut descriptor,
            None,
        )
    }
    .map_err(|e| AppError::windows(&e, None))?;
    Ok(SecurityDescriptor(descriptor))
}

fn named_security(path: &str) -> Result<SecurityDescriptor, AppError> {
    let wide = to_wide(path);
    let mut descriptor = PSECURITY_DESCRIPTOR(null_mut());
    let result = unsafe {
        GetNamedSecurityInfoW(
            pcwstr(&wide),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            None,
            None,
            None,
            None,
            &mut descriptor,
        )
    };
    if result != NO_ERROR {
        let code = result.0;
        return Err(AppError::win32(code, format!("读取安全描述符失败：{path}")));
    }
    Ok(SecurityDescriptor(descriptor))
}

unsafe fn verify_security_descriptor(
    descriptor: &SecurityDescriptor,
    is_directory: bool,
    primary_message: &str,
    rule_message: &str,
) -> Result<(), AppError> {
    unsafe {
        let mut control = 0u16;
        let mut revision = 0u32;
        GetSecurityDescriptorControl(descriptor.0, &mut control, &mut revision)
            .map_err(|e| AppError::invalid_data(format!("{primary_message}{e}")))?;
        let protected = (control & SE_DACL_PROTECTED.0) != 0;
        let mut owner = PSID(null_mut());
        let mut owner_defaulted = BOOL(0);
        GetSecurityDescriptorOwner(descriptor.0, &mut owner, &mut owner_defaulted)
            .map_err(|_| AppError::invalid_data(primary_message))?;
        let owner_ok = sid_to_string(owner).as_deref() == Some("S-1-5-32-544");

        let mut present = BOOL(0);
        let mut dacl: *mut ACL = null_mut();
        let mut defaulted = BOOL(0);
        GetSecurityDescriptorDacl(descriptor.0, &mut present, &mut dacl, &mut defaulted)
            .map_err(|_| AppError::invalid_data(primary_message))?;
        let count = if present.as_bool() && !dacl.is_null() {
            (*dacl).AceCount as usize
        } else {
            0
        };
        if !owner_ok || !protected || count != 2 {
            return Err(AppError::invalid_data(primary_message));
        }
        for index in 0..count as u32 {
            let mut ace_ptr: *mut c_void = null_mut();
            GetAce(dacl, index, &mut ace_ptr).map_err(|_| AppError::invalid_data(rule_message))?;
            if ace_ptr.is_null() {
                return Err(AppError::invalid_data(rule_message));
            }
            let ace = &*(ace_ptr as *const ACCESS_ALLOWED_ACE);
            let allowed_type = ace.Header.AceType == ACCESS_ALLOWED_ACE_TYPE;
            let expected_flags = if is_directory { 0x03u8 } else { 0x00u8 };
            let flags_ok = ace.Header.AceFlags == expected_flags;
            let mask_ok = ace.Mask == FULL_CONTROL_MASK;
            let sid = PSID((&ace.SidStart as *const u32) as *mut c_void);
            let sid_ok = matches!(
                sid_to_string(sid).as_deref(),
                Some("S-1-5-18") | Some("S-1-5-32-544")
            );
            if !(allowed_type && flags_ok && mask_ok && sid_ok) {
                return Err(AppError::invalid_data(rule_message));
            }
        }
    }
    Ok(())
}

fn verify_directory(path: &str) -> Result<(), AppError> {
    let descriptor = named_security(path)?;
    unsafe {
        verify_security_descriptor(
            &descriptor,
            true,
            "老板键恢复目录不是受保护的管理员目录，拒绝读取。",
            "老板键恢复目录 ACL 不符合约束，拒绝读取。",
        )
    }
}

fn create_directory_with_sddl(path: &str) -> Result<(), AppError> {
    let wide = to_wide(path);
    let attrs = unsafe { GetFileAttributesW(pcwstr(&wide)) };
    if attrs != INVALID_FILE_ATTRIBUTES {
        return Ok(());
    }
    let descriptor = convert_sddl(DIRECTORY_SDDL)?;
    let sa = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: descriptor.0.0,
        bInheritHandle: BOOL(0),
    };
    let result = unsafe { CreateDirectoryW(pcwstr(&wide), Some(&sa)) };
    if let Err(error) = result {
        let code = win32_code_from_error(&error);
        if code == ERROR_ALREADY_EXISTS.0 {
            return Ok(());
        }
        return Err(AppError::win32(
            code,
            format!("创建老板键恢复目录失败：{path}"),
        ));
    }
    Ok(())
}

/// Creates/validates `%ProgramData%\MediaTools.BossKeyRecovery\<sid>\<session>`.
pub fn recovery_directory(sid: &str, session: u32) -> Result<String, AppError> {
    let program_data =
        std::env::var("ProgramData").unwrap_or_else(|_| "C:\\ProgramData".to_string());
    let root = Path::new(&program_data).join("MediaTools.BossKeyRecovery");
    let sid_dir = root.join(sid);
    let session_dir = sid_dir.join(session.to_string());
    for dir in [&root, &sid_dir, &session_dir] {
        let text = dir.to_string_lossy().to_string();
        create_directory_with_sddl(&text)?;
        let wide = to_wide(&text);
        let attrs = unsafe { GetFileAttributesW(pcwstr(&wide)) };
        if attrs == INVALID_FILE_ATTRIBUTES {
            let code = last_error_code();
            return Err(AppError::win32(
                code,
                format!("无法读取老板键恢复目录：{text}"),
            ));
        }
        if (attrs & FILE_ATTRIBUTE_REPARSE_RAW) != 0 {
            return Err(AppError::invalid_data(
                "老板键恢复目录是重解析点，拒绝使用。",
            ));
        }
        verify_directory(&text)?;
    }
    Ok(session_dir.to_string_lossy().to_string())
}

fn file_attributes(path: &str) -> Result<u32, u32> {
    let wide = to_wide(path);
    let attrs = unsafe { GetFileAttributesW(pcwstr(&wide)) };
    if attrs == INVALID_FILE_ATTRIBUTES {
        let code = last_error_code();
        Err(code)
    } else {
        Ok(attrs)
    }
}

fn open_file_with_sddl(
    path: &str,
    disposition: windows::Win32::Storage::FileSystem::FILE_CREATION_DISPOSITION,
    share: windows::Win32::Storage::FileSystem::FILE_SHARE_MODE,
) -> Result<OwnedHandle, AppError> {
    let wide = to_wide(path);
    let descriptor = convert_sddl(FILE_SDDL)?;
    let sa = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: descriptor.0.0,
        bInheritHandle: BOOL(0),
    };
    let handle = unsafe {
        CreateFileW(
            pcwstr(&wide),
            0x8000_0000 | 0x4000_0000,
            share,
            Some(&sa),
            disposition,
            FILE_ATTRIBUTE_NORMAL,
            None,
        )
    }
    .map_err(|e| AppError::windows(&e, None))?;
    Ok(OwnedHandle::new(handle))
}

fn open_existing_file(
    path: &str,
    share: windows::Win32::Storage::FileSystem::FILE_SHARE_MODE,
) -> Result<OwnedHandle, AppError> {
    let wide = to_wide(path);
    let handle = unsafe {
        CreateFileW(
            pcwstr(&wide),
            0x8000_0000 | 0x4000_0000,
            share,
            None,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            None,
        )
    }
    .map_err(|e| AppError::windows(&e, None))?;
    Ok(OwnedHandle::new(handle))
}

fn read_handle_bytes(handle: HANDLE, max_bytes: usize) -> Result<Vec<u8>, AppError> {
    let mut data = Vec::new();
    let mut buffer = [0u8; 8192];
    loop {
        let mut read = 0u32;
        let result = unsafe { ReadFile(handle, Some(&mut buffer), Some(&mut read), None) };
        if let Err(e) = result {
            return Err(AppError::windows(&e, None));
        }
        if read == 0 {
            break;
        }
        data.extend_from_slice(&buffer[..read as usize]);
        if data.len() > max_bytes {
            break;
        }
    }
    Ok(data)
}

fn decode_text(bytes: &[u8]) -> String {
    if bytes.len() >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE {
        let units: Vec<u16> = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|c| u16::from_le_bytes(*c))
            .collect();
        return String::from_utf16_lossy(&units);
    }
    if bytes.len() >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF {
        let units: Vec<u16> = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|c| u16::from_be_bytes(*c))
            .collect();
        return String::from_utf16_lossy(&units);
    }
    if bytes.len() >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF {
        return String::from_utf8_lossy(&bytes[3..]).to_string();
    }
    String::from_utf8_lossy(bytes).to_string()
}

pub struct RecoveryStore {
    file: PathBuf,
    _lease: OwnedHandle,
}

impl RecoveryStore {
    pub fn new(directory: &str) -> Result<Self, AppError> {
        std::fs::create_dir_all(directory)?;
        let file = Path::new(directory).join("pending.json");
        let lease_path = Path::new(directory).join("recovery.lock");
        let lease_text = lease_path.to_string_lossy().to_string();
        let lease = match open_file_with_sddl(&lease_text, CREATE_NEW, FILE_SHARE_NONE) {
            Ok(handle) => handle,
            Err(error) => {
                // CreateFileW with CREATE_NEW reports ERROR_FILE_EXISTS (80) when
                // the lease already exists; accept the legacy Win32 mapping too.
                if error.hresult == (0x8007_0000 | ERROR_FILE_EXISTS.0)
                    || error.hresult == (0x8007_0000 | ERROR_ALREADY_EXISTS.0)
                {
                    open_file_with_sddl(&lease_text, OPEN_EXISTING, FILE_SHARE_NONE)?
                } else {
                    return Err(error);
                }
            }
        };
        Ok(Self {
            file,
            _lease: lease,
        })
    }

    fn verify_file(path: &str) -> Result<(), AppError> {
        let attrs = file_attributes(path)
            .map_err(|code| AppError::win32(code, format!("无法读取老板键账本文件属性：{path}")))?;
        if (attrs & FILE_ATTRIBUTE_REPARSE_RAW) != 0 {
            return Err(AppError::invalid_data(
                "老板键账本文件是重解析点，拒绝读取。",
            ));
        }
        let descriptor = named_security(path)?;
        unsafe {
            verify_security_descriptor(
                &descriptor,
                false,
                "老板键账本文件权限或来源无效，保留原件并停止启动。",
                "老板键账本文件 ACL 无效，拒绝读取。",
            )
        }
    }

    pub fn read(&self) -> Result<Option<String>, AppError> {
        let text = self.file.to_string_lossy().to_string();
        match file_attributes(&text) {
            Ok(_) => {}
            Err(code) if code == ERROR_FILE_NOT_FOUND.0 || code == ERROR_PATH_NOT_FOUND.0 => {
                return Ok(None);
            }
            Err(code) => {
                return Err(AppError::win32(
                    code,
                    format!("无法读取老板键账本文件：{text}"),
                ));
            }
        }
        Self::verify_file(&text)?;
        let handle = open_existing_file(&text, FILE_SHARE_READ)?;
        let mut size = 0i64;
        unsafe { GetFileSizeEx(handle.raw(), &mut size) }
            .map_err(|e| AppError::windows(&e, None))?;
        if size > MAX_RECOVERY_BYTES as i64 {
            return Err(AppError::invalid_data(
                "老板键恢复账本超限；保留原文件，停止启动。",
            ));
        }
        let bytes = read_handle_bytes(handle.raw(), MAX_RECOVERY_BYTES)?;
        if bytes.len() > MAX_RECOVERY_BYTES {
            return Err(AppError::invalid_data(
                "老板键恢复账本超限；保留原文件，停止启动。",
            ));
        }
        Ok(Some(decode_text(&bytes)))
    }

    pub fn save(&self, document: Option<&str>) -> Result<(), AppError> {
        let target = self.file.to_string_lossy().to_string();
        let Some(document) = document else {
            match std::fs::remove_file(&self.file) {
                Ok(()) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(error) => return Err(AppError::from_io(&error)),
            }
            return Ok(());
        };
        if document.len() > MAX_RECOVERY_BYTES {
            return Err(AppError::invalid_data("老板键恢复账本超限，未继续隐藏。"));
        }
        let temporary = format!("{target}.{}.tmp", uuid::Uuid::new_v4().simple());
        let result = (|| -> Result<(), AppError> {
            let handle = open_file_with_sddl(&temporary, CREATE_NEW, FILE_SHARE_NONE)?;
            let mut offset = 0usize;
            let bytes = document.as_bytes();
            while offset < bytes.len() {
                let mut written = 0u32;
                unsafe {
                    WriteFile(
                        handle.raw(),
                        Some(&bytes[offset..]),
                        Some(&mut written),
                        None,
                    )
                }
                .map_err(|e| AppError::windows(&e, None))?;
                if written == 0 {
                    return Err(AppError::win32(
                        unsafe { GetLastError().0 },
                        "写入老板键恢复账本失败。",
                    ));
                }
                offset += written as usize;
            }
            unsafe { FlushFileBuffers(handle.raw()) }.map_err(|e| AppError::windows(&e, None))?;
            drop(handle);
            let temp_wide = to_wide(&temporary);
            let target_wide = to_wide(&target);
            unsafe {
                MoveFileExW(
                    pcwstr(&temp_wide),
                    pcwstr(&target_wide),
                    MOVEFILE_REPLACE_EXISTING,
                )
            }
            .map_err(|e| AppError::windows(&e, None))?;
            Ok(())
        })();
        if result.is_err() {
            let temp_wide = to_wide(&temporary);
            unsafe {
                let _ = DeleteFileW(pcwstr(&temp_wide));
            }
        }
        result
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", deny_unknown_fields, default)]
pub struct RecoveryPoint {
    #[serde(rename = "X")]
    pub x: i32,
    #[serde(rename = "Y")]
    pub y: i32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", deny_unknown_fields, default)]
pub struct RecoveryRect {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", deny_unknown_fields, default)]
pub struct RecoveryPlacement {
    pub length: u32,
    pub flags: u32,
    pub show_command: u32,
    pub min_position: RecoveryPoint,
    pub max_position: RecoveryPoint,
    pub normal_position: RecoveryRect,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct SavedWindow {
    #[serde(default)]
    pub placement: RecoveryPlacement,
    #[serde(default)]
    pub foreground: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct TrayButton {
    #[serde(default)]
    pub toolbar: i64,
    #[serde(default)]
    pub explorer_pid: i32,
    #[serde(default)]
    pub command: i32,
    #[serde(default)]
    pub owner: i64,
    #[serde(default)]
    pub owner_pid: i32,
    #[serde(default)]
    pub hidden: bool,
    #[serde(default)]
    pub explorer_start_ticks: i64,
    #[serde(default)]
    pub explorer_path: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct TraySnapshot {
    pub button: TrayButton,
    pub target: BossKeyBinding,
    #[serde(default)]
    pub explorer_start_ticks: i64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct AudioSnapshot {
    pub process: BossKeyBinding,
    pub device_id: String,
    pub instance_id: String,
    #[serde(default)]
    pub was_muted: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct RecoveryWindow {
    pub window: BossKeyBinding,
    pub state: SavedWindow,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct RecoveryDocument {
    pub version: i32,
    pub sid: String,
    pub session: i32,
    pub retry_on_startup: bool,
    pub options: BossKeyOptions,
    pub windows: Vec<RecoveryWindow>,
    pub tray: Vec<TraySnapshot>,
    pub audio: Vec<AudioSnapshot>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawRecoveryWindow {
    #[serde(default)]
    window: Option<BossKeyBinding>,
    #[serde(default)]
    state: Option<SavedWindow>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawTraySnapshot {
    #[serde(default)]
    button: Option<TrayButton>,
    #[serde(default)]
    target: Option<BossKeyBinding>,
    #[serde(default)]
    explorer_start_ticks: i64,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawAudioSnapshot {
    #[serde(default)]
    process: Option<BossKeyBinding>,
    #[serde(default)]
    device_id: Option<String>,
    #[serde(default)]
    instance_id: Option<String>,
    #[serde(default)]
    was_muted: bool,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct RawRecoveryDocument {
    #[serde(default)]
    version: i32,
    #[serde(default)]
    sid: Option<String>,
    #[serde(default)]
    session: i32,
    #[serde(default)]
    retry_on_startup: bool,
    #[serde(default)]
    options: Option<BossKeyOptions>,
    #[serde(default)]
    windows: Option<Vec<RawRecoveryWindow>>,
    #[serde(default)]
    tray: Option<Vec<RawTraySnapshot>>,
    #[serde(default)]
    audio: Option<Vec<RawAudioSnapshot>>,
}

#[derive(Debug)]
pub struct RecoveryData {
    pub retry_on_startup: bool,
    pub options: BossKeyOptions,
    pub windows: Vec<(BossKeyBinding, SavedWindow)>,
    pub tray: Vec<TraySnapshot>,
    pub audio: Vec<AudioSnapshot>,
}

pub const INVALID_RECOVERY_MESSAGE: &str =
    "老板键恢复账本身份、版本或内容无效；原文件保留，停止启动。";

pub fn parse_recovery_document(
    json: &str,
    expected_sid: &str,
    expected_session: u32,
) -> Result<RecoveryData, AppError> {
    let raw: RawRecoveryDocument =
        serde_json::from_str(json).map_err(|_| AppError::invalid_data(INVALID_RECOVERY_MESSAGE))?;
    let invalid = || AppError::invalid_data(INVALID_RECOVERY_MESSAGE);
    if raw.version != 1
        || raw.sid.as_deref() != Some(expected_sid)
        || raw.session != expected_session as i32
    {
        return Err(invalid());
    }
    let options = raw.options.ok_or_else(invalid)?;
    let raw_windows = raw.windows.ok_or_else(invalid)?;
    let raw_tray = raw.tray.ok_or_else(invalid)?;
    let raw_audio = raw.audio.ok_or_else(invalid)?;
    if raw_windows.len() > 65 || raw_tray.len() > 1024 || raw_audio.len() > 512 {
        return Err(invalid());
    }
    let mut windows = Vec::with_capacity(raw_windows.len());
    for item in raw_windows {
        let window = item.window.ok_or_else(invalid)?;
        let state = item.state.ok_or_else(invalid)?;
        if !window.is_valid()
            || state.placement.length != std::mem::size_of::<RecoveryPlacement>() as u32
            || state.placement.show_command > 11
        {
            return Err(invalid());
        }
        windows.push((window, state));
    }
    let mut tray = Vec::with_capacity(raw_tray.len());
    for item in raw_tray {
        let button = item.button.ok_or_else(invalid)?;
        let target = item.target.ok_or_else(invalid)?;
        if !target.is_valid()
            || button.toolbar == 0
            || button.owner == 0
            || button.explorer_pid <= 0
            || item.explorer_start_ticks <= 0
            || item.explorer_start_ticks != button.explorer_start_ticks
            || button.explorer_path.trim().is_empty()
        {
            return Err(invalid());
        }
        tray.push(TraySnapshot {
            button,
            target,
            explorer_start_ticks: item.explorer_start_ticks,
        });
    }
    let mut audio = Vec::with_capacity(raw_audio.len());
    for item in raw_audio {
        let process = item.process.ok_or_else(invalid)?;
        let device_id = item.device_id.ok_or_else(invalid)?;
        let instance_id = item.instance_id.ok_or_else(invalid)?;
        if !process.is_valid() || device_id.is_empty() || instance_id.is_empty() {
            return Err(invalid());
        }
        audio.push(AudioSnapshot {
            process,
            device_id,
            instance_id,
            was_muted: item.was_muted,
        });
    }
    Ok(RecoveryData {
        retry_on_startup: raw.retry_on_startup,
        options,
        windows,
        tray,
        audio,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::new_guid_n;

    fn binding() -> BossKeyBinding {
        BossKeyBinding {
            id: new_guid_n(),
            process_path: "C:\\Windows\\notepad.exe".to_string(),
            process_start_ticks: 123456789,
            process_id: 42,
            handle: 100,
            title: "Test".to_string(),
            class_name: "Notepad".to_string(),
            needs_reselection: false,
        }
    }

    #[test]
    fn placement_size_matches() {
        assert_eq!(std::mem::size_of::<RecoveryPlacement>(), 44);
    }

    #[test]
    fn recovery_document_validation_and_roundtrip() {
        let sid = "S-1-5-21-1-2-3-1001";
        let doc = RecoveryDocument {
            version: 1,
            sid: sid.to_string(),
            session: 1,
            retry_on_startup: true,
            options: BossKeyOptions::default(),
            windows: vec![RecoveryWindow {
                window: binding(),
                state: SavedWindow {
                    placement: RecoveryPlacement {
                        length: 44,
                        flags: 0,
                        show_command: 1,
                        ..RecoveryPlacement::default()
                    },
                    foreground: true,
                },
            }],
            tray: Vec::new(),
            audio: Vec::new(),
        };
        let json = serde_json::to_string(&doc).unwrap();
        assert!(json.contains("\"Version\":1"));
        assert!(json.contains("\"ShowCommand\":1"));
        assert!(json.contains("\"Length\":44"));
        let parsed = parse_recovery_document(&json, sid, 1).unwrap();
        assert!(parsed.retry_on_startup);
        assert_eq!(parsed.windows.len(), 1);
        assert!(parsed.windows[0].1.foreground);

        assert!(parse_recovery_document(&json, "S-1-5-21-other", 1).is_err());
        let bad = json.replace("\"Length\":44", "\"Length\":43");
        assert_eq!(
            parse_recovery_document(&bad, sid, 1).unwrap_err().message,
            INVALID_RECOVERY_MESSAGE
        );
        let mut bad_doc = json.clone();
        bad_doc = bad_doc.replace("\"Version\":1", "\"Version\":2");
        assert!(parse_recovery_document(&bad_doc, sid, 1).is_err());
    }
}
