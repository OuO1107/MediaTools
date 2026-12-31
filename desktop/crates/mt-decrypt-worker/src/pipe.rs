//! 当前用户命名管道客户端（对应 .NET `NamedPipeClientStream(..., PipeDirection.InOut, PipeOptions.CurrentUserOnly)`）。

use std::ffi::c_void;
use std::io::{self, Read, Write};
use std::time::Instant;

use windows::Win32::Foundation::{
    CloseHandle, ERROR_BROKEN_PIPE, ERROR_FILE_NOT_FOUND, ERROR_PIPE_BUSY,
    ERROR_PIPE_NOT_CONNECTED, ERROR_SEM_TIMEOUT, GENERIC_READ, GENERIC_WRITE, GetLastError, HANDLE,
    HLOCAL, LocalFree,
};
use windows::Win32::Security::Authorization::{GetSecurityInfo, SE_KERNEL_OBJECT};
use windows::Win32::Security::{
    EqualSid, GetTokenInformation, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID,
    TOKEN_OWNER, TOKEN_QUERY, TokenOwner,
};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, FILE_FLAGS_AND_ATTRIBUTES, FILE_SHARE_NONE, FlushFileBuffers, OPEN_EXISTING,
    ReadFile, WriteFile,
};
use windows::Win32::System::Pipes::WaitNamedPipeW;
use windows::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};
use windows::core::PCWSTR;

pub enum ConnectError {
    Timeout,
    Other,
}

pub struct PipeStream {
    handle: HANDLE,
}

impl Drop for PipeStream {
    fn drop(&mut self) {
        // SAFETY: handle 由 CreateFileW 成功返回，且仅由本结构体持有。
        let _ = unsafe { CloseHandle(self.handle) };
    }
}

impl Read for PipeStream {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if buf.is_empty() {
            return Ok(0);
        }
        let len = buf.len().min(u32::MAX as usize) as u32;
        let mut read = 0u32;
        // SAFETY: handle 有效，buf 可写且长度与传入的 len 一致。
        let result = unsafe {
            ReadFile(
                self.handle,
                Some(&mut buf[..len as usize]),
                Some(&mut read),
                None,
            )
        };
        match result {
            Ok(()) => Ok(read as usize),
            Err(error) => {
                let code = win32_code(&error);
                if code == ERROR_BROKEN_PIPE.0 || code == ERROR_PIPE_NOT_CONNECTED.0 {
                    Ok(0)
                } else {
                    Err(io::Error::from_raw_os_error(code as i32))
                }
            }
        }
    }
}

impl Write for PipeStream {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        if buf.is_empty() {
            return Ok(0);
        }
        let len = buf.len().min(u32::MAX as usize) as u32;
        let mut written = 0u32;
        // SAFETY: handle 有效，buf 在调用期间只读且长度与传入的 len 一致。
        let result = unsafe {
            WriteFile(
                self.handle,
                Some(&buf[..len as usize]),
                Some(&mut written),
                None,
            )
        };
        match result {
            Ok(()) => Ok(written as usize),
            Err(error) => Err(io::Error::from_raw_os_error(win32_code(&error) as i32)),
        }
    }

    fn flush(&mut self) -> io::Result<()> {
        // SAFETY: handle 是有效的管道句柄。
        let result = unsafe { FlushFileBuffers(self.handle) };
        match result {
            Ok(()) => Ok(()),
            Err(error) => Err(io::Error::from_raw_os_error(win32_code(&error) as i32)),
        }
    }
}

/// 连接 `\\.\pipe\<pipe_name>`：10 秒超时语义对应 `NamedPipeClientStream.Connect(10_000)`。
pub fn connect_pipe(pipe_name: &str, timeout_ms: u64) -> Result<PipeStream, ConnectError> {
    let path = format!("\\\\.\\pipe\\{pipe_name}");
    let wide: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
    let start = Instant::now();
    let mut elapsed_ms = 0u64;
    loop {
        let remaining = timeout_ms.saturating_sub(elapsed_ms);
        let wait_ms = remaining.min(u64::from(u32::MAX)) as u32;
        if let Some(handle) = try_connect(&wide, wait_ms)? {
            return Ok(PipeStream { handle });
        }
        elapsed_ms = start.elapsed().as_millis() as u64;
        if elapsed_ms >= timeout_ms {
            return Err(ConnectError::Timeout);
        }
        // 管道尚未创建时避免忙等，同时仍按总截止时间返回 Timeout。
        let remaining = timeout_ms.saturating_sub(elapsed_ms);
        std::thread::sleep(std::time::Duration::from_millis(remaining.min(20)));
    }
}

fn try_connect(wide_path: &[u16], wait_ms: u32) -> Result<Option<HANDLE>, ConnectError> {
    match create_pipe_client(wide_path) {
        Ok(handle) => finish_connect(handle),
        Err(error) => {
            let code = win32_code(&error);
            if code == ERROR_FILE_NOT_FOUND.0 {
                return Ok(None);
            }
            if code != ERROR_PIPE_BUSY.0 {
                return Err(ConnectError::Other);
            }
            // SAFETY: wide_path 是以 NUL 结尾的 UTF-16 字符串。
            let waited = unsafe { WaitNamedPipeW(PCWSTR(wide_path.as_ptr()), wait_ms) };
            if !waited.as_bool() {
                // SAFETY: 读取紧邻 API 的最后错误码。
                let wait_error = unsafe { GetLastError() };
                if wait_error == ERROR_FILE_NOT_FOUND || wait_error == ERROR_SEM_TIMEOUT {
                    return Ok(None);
                }
                return Err(ConnectError::Other);
            }
            match create_pipe_client(wide_path) {
                Ok(handle) => finish_connect(handle),
                Err(error) => {
                    let code = win32_code(&error);
                    if code == ERROR_PIPE_BUSY.0 || code == ERROR_FILE_NOT_FOUND.0 {
                        Ok(None)
                    } else {
                        Err(ConnectError::Other)
                    }
                }
            }
        }
    }
}

fn create_pipe_client(wide_path: &[u16]) -> windows::core::Result<HANDLE> {
    // SAFETY: wide_path 是以 NUL 结尾的 UTF-16 字符串；句柄为同步字节模式客户端。
    unsafe {
        CreateFileW(
            PCWSTR(wide_path.as_ptr()),
            GENERIC_READ.0 | GENERIC_WRITE.0,
            FILE_SHARE_NONE,
            None,
            OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES(0),
            None,
        )
    }
}

fn finish_connect(handle: HANDLE) -> Result<Option<HANDLE>, ConnectError> {
    if validate_remote_pipe_user(handle) {
        Ok(Some(handle))
    } else {
        // SAFETY: 句柄由本函数接管且验证失败后不再使用。
        let _ = unsafe { CloseHandle(handle) };
        Err(ConnectError::Other)
    }
}

/// 对应 .NET `PipeOptions.CurrentUserOnly` 的客户端校验：管道所有者必须等于当前用户 SID。
fn validate_remote_pipe_user(handle: HANDLE) -> bool {
    // SAFETY: handle 是有效管道句柄；返回的安全描述符与 SID 在释放前保持有效。
    unsafe {
        let mut owner = PSID::default();
        let mut descriptor = PSECURITY_DESCRIPTOR::default();
        let security_result = GetSecurityInfo(
            handle,
            SE_KERNEL_OBJECT,
            OWNER_SECURITY_INFORMATION,
            Some(&mut owner),
            None,
            None,
            None,
            Some(&mut descriptor),
        );
        if security_result.0 != 0 || owner.is_invalid() {
            if !descriptor.is_invalid() {
                let _ = LocalFree(Some(HLOCAL(descriptor.0)));
            }
            return false;
        }

        let mut token = HANDLE::default();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token).is_err() {
            let _ = LocalFree(Some(HLOCAL(descriptor.0)));
            return false;
        }

        let mut needed = 0u32;
        let _ = GetTokenInformation(token, TokenOwner, None, 0, &mut needed);
        let mut same_user = false;
        if needed > 0 {
            let mut buffer = vec![0u8; needed as usize];
            let info_ok = GetTokenInformation(
                token,
                TokenOwner,
                Some(buffer.as_mut_ptr().cast::<c_void>()),
                needed,
                &mut needed,
            )
            .is_ok();
            if info_ok && needed as usize >= std::mem::size_of::<TOKEN_OWNER>() {
                let token_owner = &*(buffer.as_ptr() as *const TOKEN_OWNER);
                same_user = EqualSid(owner, token_owner.Owner).is_ok();
            }
        }

        let _ = CloseHandle(token);
        let _ = LocalFree(Some(HLOCAL(descriptor.0)));
        same_user
    }
}

fn win32_code(error: &windows::core::Error) -> u32 {
    (error.code().0 as u32) & 0xFFFF
}
