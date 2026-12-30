use sha2::{Digest, Sha256};
use std::ffi::{c_void, OsStr};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, RawHandle};
use std::ptr;

pub(crate) const INVALID_HANDLE_VALUE: *mut c_void = -1isize as *mut c_void;
pub(crate) const GENERIC_READ: u32 = 0x8000_0000;
pub(crate) const GENERIC_WRITE: u32 = 0x4000_0000;
pub(crate) const DELETE_ACCESS: u32 = 0x0001_0000;
pub(crate) const SHARE_READ: u32 = 0x1;
pub(crate) const SHARE_WRITE: u32 = 0x2;
pub(crate) const SHARE_DELETE: u32 = 0x4;
pub(crate) const OPEN_EXISTING: u32 = 3;
pub(crate) const CREATE_NEW: u32 = 1;
pub(crate) const OPEN_ALWAYS: u32 = 4;
pub(crate) const OPEN_REPARSE: u32 = 0x0020_0000;
pub(crate) const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x10;
pub(crate) const FILE_ATTRIBUTE_READONLY: u32 = 0x1;
pub(crate) const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
pub(crate) const FILE_ATTRIBUTE_OFFLINE: u32 = 0x1000;
pub(crate) const INVALID_FILE_ATTRIBUTES: u32 = 0xFFFF_FFFF;
pub(crate) const MOVEFILE_REPLACE_EXISTING: u32 = 0x1;

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct FileTime {
    pub(crate) low: u32,
    pub(crate) high: u32,
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct ByHandleFileInformation {
    pub(crate) attributes: u32,
    pub(crate) creation: FileTime,
    pub(crate) access: FileTime,
    pub(crate) write: FileTime,
    pub(crate) volume_serial: u32,
    pub(crate) size_high: u32,
    pub(crate) size_low: u32,
    pub(crate) links: u32,
    pub(crate) file_index_high: u32,
    pub(crate) file_index_low: u32,
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct SystemTime {
    pub(crate) year: u16,
    pub(crate) month: u16,
    pub(crate) day_of_week: u16,
    pub(crate) day: u16,
    pub(crate) hour: u16,
    pub(crate) minute: u16,
    pub(crate) second: u16,
    pub(crate) milliseconds: u16,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub(crate) struct Guid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateFileW(file_name: *const u16, desired_access: u32, share_mode: u32, security: *mut c_void,
        creation: u32, flags: u32, template: *mut c_void) -> *mut c_void;
    fn CloseHandle(handle: *mut c_void) -> i32;
    fn GetFileInformationByHandle(handle: *mut c_void, info: *mut ByHandleFileInformation) -> i32;
    fn SetFileInformationByHandle(handle: *mut c_void, class: u32, info: *const c_void, size: u32) -> i32;
    fn GetFileAttributesW(name: *const u16) -> u32;
    fn GetFullPathNameW(name: *const u16, len: u32, buffer: *mut u16, file_part: *mut *mut u16) -> u32;
    fn GetLastError() -> u32;
    fn GetSystemTimePreciseAsFileTime(ft: *mut FileTime);
    fn FileTimeToLocalFileTime(ft: *const FileTime, local: *mut FileTime) -> i32;
    fn FileTimeToSystemTime(ft: *const FileTime, st: *mut SystemTime) -> i32;
    fn MoveFileExW(existing: *const u16, new_name: *const u16, flags: u32) -> i32;
    fn CopyFileW(existing: *const u16, new_name: *const u16, fail_if_exists: i32) -> i32;
    fn DeleteFileW(name: *const u16) -> i32;
    fn SetFileAttributesW(name: *const u16, attrs: u32) -> i32;
    fn RemoveDirectoryW(name: *const u16) -> i32;
    fn CreateDirectoryW(name: *const u16, security: *mut c_void) -> i32;
    fn SetFileTime(handle: *mut c_void, creation: *const FileTime, access: *const FileTime, write: *const FileTime) -> i32;
    fn FormatMessageW(flags: u32, source: *const c_void, message_id: u32, language_id: u32,
        buffer: *mut *mut u16, size: u32, args: *const *const c_void) -> u32;
    fn LocalFree(ptr: *mut c_void) -> *mut c_void;
    fn CoTaskMemFree(ptr: *mut c_void);
}

#[link(name = "ole32")]
unsafe extern "system" {
    fn CoCreateGuid(guid: *mut Guid) -> i32;
}

pub(crate) fn last_error() -> u32 { unsafe { GetLastError() } }

pub(crate) fn wide(path: &str) -> Vec<u16> {
    OsStr::new(path).encode_wide().chain(std::iter::once(0)).collect()
}

pub(crate) fn native_wide(path: &str) -> Vec<u16> {
    let full = if path.starts_with("\\\\?\\") {
        path.to_owned()
    } else if path.starts_with("\\\\") {
        format!("\\\\?\\UNC\\{}", &path[2..])
    } else {
        format!("\\\\?\\{path}")
    };
    wide(&full)
}

pub(crate) fn format_win32_error(code: u32) -> String {
    unsafe {
        let mut buffer: *mut u16 = ptr::null_mut();
        let len = FormatMessageW(0x0000_0100 | 0x0000_0200 | 0x0000_1000, ptr::null(), code, 0, &mut buffer, 0, ptr::null());
        if len == 0 || buffer.is_null() { return format!("Windows 错误 {code}。"); }
        let slice = std::slice::from_raw_parts(buffer, len as usize);
        let mut text = String::from_utf16_lossy(slice).trim().to_owned();
        LocalFree(buffer as *mut c_void);
        if !text.ends_with('。') && !text.ends_with('.') { text.push('。'); }
        text
    }
}

pub(crate) fn encode_hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes { out.push_str(&format!("{b:02x}")); }
    out
}

pub(crate) fn sha256_bytes(data: &[u8]) -> String {
    encode_hex(&Sha256::digest(data))
}

pub(crate) fn guid_n() -> String {
    let mut guid = Guid { data1: 0, data2: 0, data3: 0, data4: [0; 8] };
    unsafe { CoCreateGuid(&mut guid); }
    format!("{:08x}{:04x}{:04x}{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        guid.data1, guid.data2, guid.data3, guid.data4[0], guid.data4[1], guid.data4[2], guid.data4[3],
        guid.data4[4], guid.data4[5], guid.data4[6], guid.data4[7])
}

pub(crate) struct LocalNow {
    pub(crate) year: i32,
    pub(crate) month: u32,
    pub(crate) day: u32,
    pub(crate) hour: u32,
    pub(crate) minute: u32,
    pub(crate) second: u32,
    pub(crate) fraction: u32,
    pub(crate) offset_minutes: i32,
}

pub(crate) fn local_now() -> LocalNow {
    unsafe {
        let mut ft = FileTime::default();
        GetSystemTimePreciseAsFileTime(&mut ft);
        let mut local_ft = FileTime::default();
        FileTimeToLocalFileTime(&ft, &mut local_ft);
        let mut st = SystemTime::default();
        FileTimeToSystemTime(&local_ft, &mut st);
        let utc_ticks = ((ft.high as u64) << 32) | ft.low as u64;
        let local_ticks = ((local_ft.high as u64) << 32) | local_ft.low as u64;
        let diff = local_ticks as i128 - utc_ticks as i128;
        let offset_minutes = (diff / 600_000_000i128) as i32;
        let fraction = (local_ticks % 10_000_000u64) as u32;
        LocalNow {
            year: st.year as i32, month: st.month as u32, day: st.day as u32,
            hour: st.hour as u32, minute: st.minute as u32, second: st.second as u32,
            fraction, offset_minutes,
        }
    }
}

impl LocalNow {
    pub(crate) fn stamp_hms(&self) -> String {
        format!("{:04}{:02}{:02}-{:02}{:02}{:02}", self.year, self.month, self.day, self.hour, self.minute, self.second)
    }
    pub(crate) fn stamp_underscore(&self) -> String {
        format!("{:04}{:02}{:02}_{:02}{:02}{:02}", self.year, self.month, self.day, self.hour, self.minute, self.second)
    }
    pub(crate) fn date_compact(&self) -> String {
        format!("{:04}{:02}{:02}", self.year, self.month, self.day)
    }
    pub(crate) fn iso_offset(&self) -> String {
        let sign = if self.offset_minutes < 0 { '-' } else { '+' };
        let abs = self.offset_minutes.abs();
        format!("{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:07}{}{:02}:{:02}",
            self.year, self.month, self.day, self.hour, self.minute, self.second,
            self.fraction * 10, sign, abs / 60, abs % 60)
    }
}

pub(crate) fn is_sep(b: u8) -> bool { b == b'\\' || b == b'/' }

pub(crate) fn is_drive_absolute(path: &str) -> bool {
    let b = path.as_bytes();
    b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && is_sep(b[2])
}

pub(crate) fn is_unc_absolute(path: &str) -> bool {
    let b = path.as_bytes();
    if b.len() < 5 || !is_sep(b[0]) || !is_sep(b[1]) { return false; }
    if b[2] == b'?' || b[2] == b'.' { return true; }
    let rest = &path[2..];
    let mut parts = rest.split(['\\', '/']).filter(|p| !p.is_empty());
    parts.next().is_some() && parts.next().is_some()
}

pub(crate) fn is_fully_qualified(path: &str) -> bool {
    is_drive_absolute(path) || (path.starts_with("\\\\") || path.starts_with("//")) && is_unc_absolute(path)
}

pub(crate) fn get_full_path(path: &str) -> Result<String, String> {
    let w = wide(path);
    let needed = unsafe { GetFullPathNameW(w.as_ptr(), 0, ptr::null_mut(), ptr::null_mut()) };
    if needed == 0 { return Err(format_win32_error(last_error())); }
    let mut buffer = vec![0u16; needed as usize + 1];
    let length = unsafe { GetFullPathNameW(w.as_ptr(), buffer.len() as u32, buffer.as_mut_ptr(), ptr::null_mut()) };
    if length == 0 || length as usize >= buffer.len() { return Err(format_win32_error(last_error())); }
    Ok(String::from_utf16_lossy(&buffer[..length as usize]))
}

pub(crate) fn path_root(path: &str) -> String {
    if is_drive_absolute(path) { return path[..3].to_owned(); }
    if (path.starts_with("\\\\") || path.starts_with("//")) && !path.starts_with("\\\\?\\") && !path.starts_with("\\\\.\\") {
        let rest = &path[2..];
        let mut parts = rest.split(['\\', '/']);
        if let (Some(server), Some(share)) = (parts.next(), parts.next()) {
            if !server.is_empty() && !share.is_empty() {
                return format!("\\\\{}\\{}\\", server, share);
            }
        }
    }
    String::new()
}

pub(crate) fn trim_ending_separator(path: &str) -> String {
    let bytes = path.as_bytes();
    if bytes.is_empty() { return String::new(); }
    let root = path_root(path);
    if !root.is_empty() && path.len() <= root.len() { return path.to_owned(); }
    let mut end = path.len();
    while end > root.len() && is_sep(bytes[end - 1]) { end -= 1; }
    path[..end].to_owned()
}

pub(crate) fn file_name(path: &str) -> String {
    let bytes = path.as_bytes();
    if bytes.is_empty() { return String::new(); }
    if is_sep(bytes[bytes.len() - 1]) { return String::new(); }
    let mut start = 0;
    for i in 0..bytes.len() { if is_sep(bytes[i]) { start = i + 1; } }
    path[start..].to_owned()
}

pub(crate) fn directory_name(path: &str) -> Option<String> {
    let trimmed = path.trim_end_matches(['\\', '/']);
    if trimmed.is_empty() { return None; }
    let bytes = trimmed.as_bytes();
    let mut last = None;
    for i in 0..bytes.len() { if is_sep(bytes[i]) { last = Some(i); } }
    let idx = last?;
    // drive root: C:\foo -> C:\
    if idx == 2 && bytes.len() > 1 && bytes[1] == b':' && bytes[0].is_ascii_alphabetic() {
        return Some(trimmed[..3].to_owned());
    }
    let mut end = idx;
    while end > 0 && is_sep(bytes[end - 1]) && !(end == 3 && bytes[1] == b':') { end -= 1; }
    if end == 0 { return Some(trimmed[..1].to_owned()); }
    let mut result = trimmed[..end].to_owned();
    if result.len() == 2 && result.as_bytes()[1] == b':' { result.push('\\'); }
    Some(result)
}

pub(crate) fn combine(base: &str, part: &str) -> String {
    if is_fully_qualified(part) || part.starts_with('\\') || part.starts_with('/') { return part.to_owned(); }
    if base.is_empty() { return part.to_owned(); }
    if base.ends_with('\\') || base.ends_with('/') { format!("{base}{part}") } else { format!("{base}\\{part}") }
}

pub(crate) fn attrs_raw(path: &str) -> Option<u32> {
    let w = native_wide(path);
    let value = unsafe { GetFileAttributesW(w.as_ptr()) };
    if value == INVALID_FILE_ATTRIBUTES { None } else { Some(value) }
}

pub(crate) fn attrs(path: &str) -> Result<Option<u32>, String> {
    let w = native_wide(path);
    let value = unsafe { GetFileAttributesW(w.as_ptr()) };
    if value != INVALID_FILE_ATTRIBUTES { return Ok(Some(value)); }
    let code = last_error();
    if code == 2 || code == 3 { Ok(None) } else { Err(format_win32_error(code)) }
}

pub(crate) fn exists(path: &str) -> bool { attrs_raw(path).is_some() }

pub(crate) fn create_dir_all(path: &str) -> Result<(), String> {
    std::fs::create_dir_all(path).map_err(|e| e.to_string())
}

pub(crate) struct Handle(*mut c_void);
impl Handle {
    pub(crate) fn open(path: &str, access: u32, share: u32, creation: u32, flags: u32) -> Result<Handle, u32> {
        let w = native_wide(path);
        let h = unsafe { CreateFileW(w.as_ptr(), access, share, ptr::null_mut(), creation, flags, ptr::null_mut()) };
        if h == INVALID_HANDLE_VALUE { Err(last_error()) } else { Ok(Handle(h)) }
    }
    pub(crate) fn raw(&self) -> *mut c_void { self.0 }
    pub(crate) fn into_file(self) -> File {
        let raw = self.0;
        std::mem::forget(self);
        unsafe { File::from_raw_handle(raw as RawHandle) }
    }
    pub(crate) fn info(&self) -> Result<ByHandleFileInformation, String> {
        let mut info = ByHandleFileInformation::default();
        let ok = unsafe { GetFileInformationByHandle(self.0, &mut info) };
        if ok == 0 { Err(format_win32_error(last_error())) } else { Ok(info) }
    }
    pub(crate) fn delete_on_close(&self) -> Result<(), String> {
        let mut value: u8 = 1;
        let ok = unsafe { SetFileInformationByHandle(self.0, 4, &value as *const u8 as *const c_void, 1) };
        if ok == 0 { Err(format_win32_error(last_error())) } else { Ok(()) }
    }
    pub(crate) fn set_write_time(&self, write: FileTime) -> Result<(), String> {
        let ok = unsafe { SetFileTime(self.0, ptr::null(), ptr::null(), &write) };
        if ok == 0 { Err(format_win32_error(last_error())) } else { Ok(()) }
    }
}

pub(crate) fn set_delete_disposition_raw(handle: *mut c_void) -> Result<(), String> {
    let mut value: u8 = 1;
    let ok = unsafe { SetFileInformationByHandle(handle, 4, &value as *const u8 as *const c_void, 1) };
    if ok == 0 { Err(format_win32_error(last_error())) } else { Ok(()) }
}

pub(crate) fn hash_raw_handle(file: &mut File) -> Result<(i64, String), String> {
    hash_file_handle(file)
}

impl Drop for Handle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE { unsafe { CloseHandle(self.0); } }
    }
}

pub(crate) fn hash_file_handle(file: &mut File) -> Result<(i64, String), String> {
    file.seek(SeekFrom::Start(0)).map_err(|e| e.to_string())?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 1024 * 1024];
    let mut total: i64 = 0;
    loop {
        let n = file.read(&mut buffer).map_err(|e| e.to_string())?;
        if n == 0 { break; }
        total += n as i64;
        hasher.update(&buffer[..n]);
    }
    Ok((total, encode_hex(&hasher.finalize())))
}

pub(crate) fn file_size(file: &File) -> Result<i64, String> {
    file.metadata().map(|m| m.len() as i64).map_err(|e| e.to_string())
}

pub(crate) fn read_identity(path: &str) -> Result<(i64, String), String> {
    match attrs_raw(path) {
        None => return Err(format!("文件缺失或不是普通文件：{path}")),
        Some(a) if (a & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0 => {
            return Err(format!("文件缺失或不是普通文件：{path}"));
        }
        _ => {}
    }
    let handle = Handle::open(path, GENERIC_READ, SHARE_READ, OPEN_EXISTING, 0x0800_0000)
        .map_err(|_| format!("文件缺失或不是普通文件：{path}"))?;
    let mut file = handle.into_file();
    let length = file_size(&file).map_err(|e| format!("文件缺失或不是普通文件：{path}：{e}"))?;
    let (actual_len, sha) = hash_file_handle(&mut file).map_err(|e| format!("无法读取文件：{path}：{e}"))?;
    Ok((actual_len.max(length), sha))
}

pub(crate) fn rename_identity(path: &str) -> Result<(i64, String), String> {
    let handle = Handle::open(path, GENERIC_READ, SHARE_READ | SHARE_WRITE | SHARE_DELETE, OPEN_EXISTING, OPEN_REPARSE)
        .map_err(|code| format!("无法确认独立文件标识，原件保留：{path}：{}", format_win32_error(code)))?;
    let info = handle.info().map_err(|e| format!("无法确认独立文件标识，原件保留：{path}：{e}"))?;
    if (info.attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE)) != 0
        || info.links != 1 || (info.file_index_high == 0 && info.file_index_low == 0)
    {
        return Err(format!("无法确认独立文件标识，原件保留：{path}"));
    }
    let length = ((info.size_high as u64) << 32 | info.size_low as u64) as i64;
    let key = format!("{:08x}{:08x}{:08x}{:08x}{:08x}{:08x}{:08x}",
        info.volume_serial, info.file_index_high, info.file_index_low,
        info.creation.high, info.creation.low, info.write.high, info.write.low);
    Ok((length, key))
}

pub(crate) fn move_file_no_replace(source: &str, target: &str) -> Result<(), u32> {
    let s = native_wide(source);
    let t = native_wide(target);
    let ok = unsafe { MoveFileExW(s.as_ptr(), t.as_ptr(), 0) };
    if ok != 0 { Ok(()) } else { Err(last_error()) }
}

pub(crate) fn move_file_replace(source: &str, target: &str) -> Result<(), u32> {
    let s = native_wide(source);
    let t = native_wide(target);
    let ok = unsafe { MoveFileExW(s.as_ptr(), t.as_ptr(), MOVEFILE_REPLACE_EXISTING) };
    if ok != 0 { Ok(()) } else { Err(last_error()) }
}

pub(crate) fn copy_file_no_replace(source: &str, target: &str) -> Result<(), String> {
    let s = native_wide(source);
    let t = native_wide(target);
    let ok = unsafe { CopyFileW(s.as_ptr(), t.as_ptr(), 1) };
    if ok != 0 { Ok(()) } else { Err(format_win32_error(last_error())) }
}

pub(crate) fn copy_file_stream(source: &str, target: &str) -> Result<(), String> {
    use std::io::Write;
    use std::os::windows::fs::OpenOptionsExt;
    let mut input = std::fs::OpenOptions::new().read(true).share_mode(SHARE_READ).open(source).map_err(|e| e.to_string())?;
    let mut output = std::fs::OpenOptions::new().write(true).create_new(true).share_mode(0).open(target).map_err(|e| e.to_string())?;
    std::io::copy(&mut input, &mut output).map_err(|e| e.to_string())?;
    output.flush().map_err(|e| e.to_string())
}

pub(crate) fn delete_file_if_exists(path: &str) -> Result<(), std::io::Error> {
    match std::fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e),
    }
}

pub(crate) fn delete_file_win(path: &str) -> Result<(), u32> {
    let w = native_wide(path);
    if unsafe { DeleteFileW(w.as_ptr()) } != 0 { Ok(()) } else { Err(last_error()) }
}

pub(crate) fn remove_dir(path: &str) -> Result<(), u32> {
    let w = native_wide(path);
    if unsafe { RemoveDirectoryW(w.as_ptr()) } != 0 { Ok(()) } else { Err(last_error()) }
}

pub(crate) fn create_dir(path: &str) -> Result<(), u32> {
    let w = native_wide(path);
    unsafe {
        if CreateDirectoryW(w.as_ptr(), ptr::null_mut()) != 0 { return Ok(()); }
        let code = last_error();
        if code == 183 { return Ok(()); }
        Err(code)
    }
}

pub(crate) fn clear_readonly(path: &str) -> Result<(), String> {
    let current = attrs_raw(path).unwrap_or(0);
    let w = native_wide(path);
    if unsafe { SetFileAttributesW(w.as_ptr(), current & !FILE_ATTRIBUTE_READONLY) } == 0 {
        Err(format_win32_error(last_error()))
    } else { Ok(()) }
}

pub(crate) fn now_local() -> LocalNow { local_now() }

#[allow(dead_code)]
pub(crate) fn file_raw(file: &File) -> RawHandle { file.as_raw_handle() }
