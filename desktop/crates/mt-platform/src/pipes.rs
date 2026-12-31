//! Win32 命名管道服务端、窗口枚举、进程信息与提权启动能力。
//! 供剪映解密小进程（`MediaTools.DecryptWorker.exe`）与老板键守护（`MediaTools.BossKeyAgent.exe`）共用。

#[cfg(not(windows))]
use std::path::Path;
#[cfg(not(windows))]
use std::time::Duration;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LocalWindowInfo {
    pub handle: isize,
    pub process_id: u32,
    pub process_start_ticks: i64,
    pub process_path: String,
    pub title: String,
    pub class_name: String,
}

#[cfg(windows)]
mod win_impl {
    use super::LocalWindowInfo;
    use std::path::Path;
    use std::time::{Duration, Instant};
    use windows::Win32::Foundation::{
        CloseHandle, ERROR_IO_PENDING, ERROR_PIPE_CONNECTED, FILETIME, GetLastError, HANDLE, HWND,
        INVALID_HANDLE_VALUE, LPARAM, WAIT_OBJECT_0,
    };
    use windows::Win32::Storage::FileSystem::{
        FlushFileBuffers, PIPE_ACCESS_DUPLEX, ReadFile, WriteFile,
    };
    use windows::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    };
    use windows::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
    use windows::Win32::System::Pipes::{
        ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE,
        PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT,
    };
    use windows::Win32::System::Threading::{
        CreateEventW, GetCurrentProcess, GetProcessTimes, OpenProcess,
        PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW, WaitForSingleObject,
    };
    use windows::Win32::UI::Shell::ShellExecuteW;
    use windows::Win32::UI::WindowsAndMessaging::{
        EnumWindows, GW_OWNER, GetClassNameW, GetForegroundWindow, GetWindow, GetWindowTextLengthW,
        GetWindowTextW, GetWindowThreadProcessId, IsWindowVisible, SW_SHOWNORMAL,
    };
    use windows::core::{BOOL, HSTRING, PCWSTR, PWSTR};

    const FILE_FLAG_OVERLAPPED_RAW: u32 = 0x4000_0000;
    const FILETIME_EPOCH_OFFSET_TICKS: i64 = 504_911_232_000_000_000; // 1601-01-01 -> .NET 0001-01-01

    pub fn filetime_to_dotnet_ticks(ft: FILETIME) -> i64 {
        let raw = ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64);
        (raw as i64).saturating_add(FILETIME_EPOCH_OFFSET_TICKS)
    }

    pub fn current_process_start_ticks_utc() -> i64 {
        unsafe {
            let mut creation = FILETIME::default();
            let mut exit = FILETIME::default();
            let mut kernel = FILETIME::default();
            let mut user = FILETIME::default();
            if GetProcessTimes(
                GetCurrentProcess(),
                &mut creation,
                &mut exit,
                &mut kernel,
                &mut user,
            )
            .is_ok()
            {
                filetime_to_dotnet_ticks(creation)
            } else {
                0
            }
        }
    }

    /// 本地可超时/可取消单实例双向命名管道服务端（拒绝远程客户端）。
    pub struct NamedPipeServer {
        handle: HANDLE,
        connected: bool,
    }

    unsafe impl Send for NamedPipeServer {}

    impl NamedPipeServer {
        pub fn create(pipe_name: &str) -> Result<Self, String> {
            let full = format!("\\\\.\\pipe\\{pipe_name}");
            let w = HSTRING::from(full.as_str());
            let open_mode = PIPE_ACCESS_DUPLEX
                | windows::Win32::Storage::FileSystem::FILE_FLAGS_AND_ATTRIBUTES(
                    FILE_FLAG_OVERLAPPED_RAW,
                );
            let pipe_mode =
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;
            let handle = unsafe {
                CreateNamedPipeW(
                    PCWSTR(w.as_ptr()),
                    open_mode,
                    pipe_mode,
                    1,
                    1024 * 1024,
                    1024 * 1024,
                    5_000,
                    None,
                )
            };
            if handle == INVALID_HANDLE_VALUE || handle.is_invalid() {
                return Err(format!("创建命名管道失败（{pipe_name}）"));
            }
            Ok(Self {
                handle,
                connected: false,
            })
        }

        pub fn wait_connect(
            &mut self,
            timeout: Duration,
            is_cancelled: &dyn Fn() -> bool,
        ) -> Result<(), String> {
            let event = unsafe { CreateEventW(None, true, false, PCWSTR::null()) }
                .map_err(|e| format!("创建管道事件失败：{e}"))?;
            let mut ov = OVERLAPPED {
                hEvent: event,
                ..Default::default()
            };
            let res = unsafe { ConnectNamedPipe(self.handle, Some(&mut ov)) };
            let wait_res = match res {
                Ok(()) => Ok(()),
                Err(_) => {
                    let err = unsafe { GetLastError() };
                    if err == ERROR_PIPE_CONNECTED {
                        Ok(())
                    } else if err == ERROR_IO_PENDING {
                        self.wait_overlapped(event, &mut ov, timeout, is_cancelled)
                            .map(|_| ())
                    } else {
                        Err(format!("等待管道连接失败：{err:?}"))
                    }
                }
            };
            unsafe {
                let _ = CloseHandle(event);
            }
            wait_res?;
            self.connected = true;
            Ok(())
        }

        pub fn write_all(
            &self,
            data: &[u8],
            timeout: Duration,
            is_cancelled: &dyn Fn() -> bool,
        ) -> Result<(), String> {
            let mut offset = 0usize;
            let deadline = Instant::now() + timeout;
            while offset < data.len() {
                if is_cancelled() {
                    return Err("已取消管道写入".to_string());
                }
                let remain = deadline.saturating_duration_since(Instant::now());
                if remain.is_zero() {
                    return Err("管道写入超时".to_string());
                }
                let event = unsafe { CreateEventW(None, true, false, PCWSTR::null()) }
                    .map_err(|e| format!("创建写入事件失败：{e}"))?;
                let mut ov = OVERLAPPED {
                    hEvent: event,
                    ..Default::default()
                };
                let mut written = 0u32;
                let res = unsafe {
                    WriteFile(
                        self.handle,
                        Some(&data[offset..]),
                        Some(&mut written),
                        Some(&mut ov),
                    )
                };
                let step = match res {
                    Ok(()) => Ok(written as usize),
                    Err(_) => {
                        let err = unsafe { GetLastError() };
                        if err == ERROR_IO_PENDING {
                            self.wait_overlapped(event, &mut ov, remain, is_cancelled)
                        } else {
                            Err(format!("管道写入失败：{err:?}"))
                        }
                    }
                };
                unsafe {
                    let _ = CloseHandle(event);
                }
                let n = step?;
                if n == 0 {
                    return Err("管道对端提前关闭".to_string());
                }
                offset += n;
            }
            let _ = unsafe { FlushFileBuffers(self.handle) };
            Ok(())
        }

        pub fn read_exact(
            &self,
            buf: &mut [u8],
            timeout: Duration,
            is_cancelled: &dyn Fn() -> bool,
        ) -> Result<(), String> {
            let mut offset = 0usize;
            let deadline = Instant::now() + timeout;
            while offset < buf.len() {
                if is_cancelled() {
                    return Err("已取消管道读取".to_string());
                }
                let remain = deadline.saturating_duration_since(Instant::now());
                if remain.is_zero() {
                    return Err("管道读取超时".to_string());
                }
                let event = unsafe { CreateEventW(None, true, false, PCWSTR::null()) }
                    .map_err(|e| format!("创建读取事件失败：{e}"))?;
                let mut ov = OVERLAPPED {
                    hEvent: event,
                    ..Default::default()
                };
                let mut read = 0u32;
                let res = unsafe {
                    ReadFile(
                        self.handle,
                        Some(&mut buf[offset..]),
                        Some(&mut read),
                        Some(&mut ov),
                    )
                };
                let step = match res {
                    Ok(()) => Ok(read as usize),
                    Err(_) => {
                        let err = unsafe { GetLastError() };
                        if err == ERROR_IO_PENDING {
                            self.wait_overlapped(event, &mut ov, remain, is_cancelled)
                        } else {
                            Err(format!("管道读取失败：{err:?}"))
                        }
                    }
                };
                unsafe {
                    let _ = CloseHandle(event);
                }
                let n = step?;
                if n == 0 {
                    return Err("管道对端已关闭".to_string());
                }
                offset += n;
            }
            Ok(())
        }

        fn wait_overlapped(
            &self,
            event: HANDLE,
            ov: &mut OVERLAPPED,
            timeout: Duration,
            is_cancelled: &dyn Fn() -> bool,
        ) -> Result<usize, String> {
            let deadline = Instant::now() + timeout;
            loop {
                if is_cancelled() {
                    unsafe {
                        let _ = CancelIoEx(self.handle, Some(ov));
                    }
                    return Err("操作已取消".to_string());
                }
                let remain = deadline.saturating_duration_since(Instant::now());
                if remain.is_zero() {
                    unsafe {
                        let _ = CancelIoEx(self.handle, Some(ov));
                    }
                    return Err("等待管道 IO 超时".to_string());
                }
                let slice_ms = remain.as_millis().min(50) as u32;
                let w = unsafe { WaitForSingleObject(event, slice_ms) };
                if w == WAIT_OBJECT_0 {
                    let mut transferred = 0u32;
                    unsafe {
                        GetOverlappedResult(self.handle, ov, &mut transferred, false)
                            .map_err(|e| format!("管道完成结果失败：{e}"))?;
                    }
                    return Ok(transferred as usize);
                }
            }
        }
    }

    impl Drop for NamedPipeServer {
        fn drop(&mut self) {
            unsafe {
                if self.connected {
                    let _ = DisconnectNamedPipe(self.handle);
                }
                let _ = CloseHandle(self.handle);
            }
        }
    }

    fn query_window_info(hwnd: HWND) -> Option<LocalWindowInfo> {
        unsafe {
            let mut pid = 0u32;
            GetWindowThreadProcessId(hwnd, Some(&mut pid));
            if pid == 0 || pid == std::process::id() {
                return None;
            }
            let title_len = GetWindowTextLengthW(hwnd);
            if title_len <= 0 {
                return None;
            }
            let mut title_buf = vec![0u16; (title_len + 1) as usize];
            let actual = GetWindowTextW(hwnd, &mut title_buf) as usize;
            let title = String::from_utf16_lossy(&title_buf[..actual])
                .trim()
                .to_string();
            if title.is_empty() {
                return None;
            }
            let mut cls_buf = [0u16; 256];
            let cls_len = GetClassNameW(hwnd, &mut cls_buf) as usize;
            let class_name = String::from_utf16_lossy(&cls_buf[..cls_len]);
            if class_name.is_empty() {
                return None;
            }

            let proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?;
            let path = process_image_path(proc);
            let mut creation = FILETIME::default();
            let mut exit = FILETIME::default();
            let mut kernel = FILETIME::default();
            let mut user = FILETIME::default();
            let times_ok =
                GetProcessTimes(proc, &mut creation, &mut exit, &mut kernel, &mut user).is_ok();
            let _ = CloseHandle(proc);
            if !times_ok {
                return None;
            }
            let process_path = path?;
            Some(LocalWindowInfo {
                handle: hwnd.0 as isize,
                process_id: pid,
                process_start_ticks: filetime_to_dotnet_ticks(creation),
                process_path,
                title,
                class_name,
            })
        }
    }

    pub fn enumerate_top_level_windows() -> Vec<LocalWindowInfo> {
        unsafe extern "system" fn enum_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
            unsafe {
                if !IsWindowVisible(hwnd).as_bool() {
                    return BOOL(1);
                }
                if let Ok(owner) = GetWindow(hwnd, GW_OWNER)
                    && !owner.0.is_null()
                {
                    return BOOL(1);
                }
                if let Some(info) = query_window_info(hwnd) {
                    let list = &mut *(lparam.0 as *mut Vec<LocalWindowInfo>);
                    if list.len() < 128 {
                        list.push(info);
                    }
                }
                BOOL(1)
            }
        }

        let mut list: Vec<LocalWindowInfo> = Vec::new();
        unsafe {
            let _ = EnumWindows(Some(enum_proc), LPARAM((&mut list as *mut Vec<_>) as isize));
        }
        list
    }

    pub fn foreground_window_info() -> Option<LocalWindowInfo> {
        let hwnd = unsafe { GetForegroundWindow() };
        if hwnd.0.is_null() {
            return None;
        }
        query_window_info(hwnd)
    }

    pub fn launch_elevated_uac(exe: &Path, args: &str, working_dir: &Path) -> Result<(), String> {
        let verb = HSTRING::from("runas");
        let file = HSTRING::from(exe.to_string_lossy().as_ref());
        let params = HSTRING::from(args);
        let dir = HSTRING::from(working_dir.to_string_lossy().as_ref());
        let res = unsafe {
            ShellExecuteW(
                None,
                PCWSTR(verb.as_ptr()),
                PCWSTR(file.as_ptr()),
                PCWSTR(params.as_ptr()),
                PCWSTR(dir.as_ptr()),
                SW_SHOWNORMAL,
            )
        };
        if (res.0 as isize) > 32 {
            Ok(())
        } else {
            Err(format!("提权启动被拒或失败（ShellExecute={:?}）", res.0))
        }
    }

    fn process_image_path(process: HANDLE) -> Option<String> {
        let mut buffer = vec![0u16; 32768];
        let mut len = buffer.len() as u32;
        // SAFETY: 调用期间进程句柄有效，len 是缓冲区可写的 UTF-16 单元数。
        unsafe {
            QueryFullProcessImageNameW(
                process,
                Default::default(),
                PWSTR(buffer.as_mut_ptr()),
                &mut len,
            )
            .ok()?;
        }
        Some(String::from_utf16_lossy(&buffer[..len as usize]))
    }

    /// 主窗口已由单实例互斥锁保护。同一路径的 --mcp 进程与主窗口共用文件名，
    /// 仅把其他安装目录或无法查询路径的同名进程当成旧版冲突。
    pub fn find_other_mediatools_winui_pids() -> Vec<u32> {
        let self_pid = std::process::id();
        let current = std::env::current_exe().ok();
        let mut out = Vec::new();
        unsafe {
            let Ok(snap) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
                return out;
            };
            let mut entry = PROCESSENTRY32W {
                dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
                ..Default::default()
            };
            if Process32FirstW(snap, &mut entry).is_ok() {
                loop {
                    let len = entry
                        .szExeFile
                        .iter()
                        .position(|&c| c == 0)
                        .unwrap_or(entry.szExeFile.len());
                    let name = String::from_utf16_lossy(&entry.szExeFile[..len]);
                    if entry.th32ProcessID != self_pid
                        && name.eq_ignore_ascii_case("MediaTools.WinUI.exe")
                    {
                        let same_exe = OpenProcess(
                            PROCESS_QUERY_LIMITED_INFORMATION,
                            false,
                            entry.th32ProcessID,
                        )
                        .ok()
                        .and_then(|process| {
                            let path = process_image_path(process);
                            let _ = CloseHandle(process);
                            path
                        })
                        .zip(current.as_ref())
                        .is_some_and(|(image, exe)| {
                            image.eq_ignore_ascii_case(&exe.to_string_lossy())
                        });
                        if !same_exe {
                            out.push(entry.th32ProcessID);
                        }
                    }
                    if Process32NextW(snap, &mut entry).is_err() {
                        break;
                    }
                }
            }
            let _ = CloseHandle(snap);
        }
        out
    }
}

#[cfg(windows)]
pub use win_impl::{
    NamedPipeServer, current_process_start_ticks_utc, enumerate_top_level_windows,
    find_other_mediatools_winui_pids, foreground_window_info, launch_elevated_uac,
};

#[cfg(not(windows))]
pub struct NamedPipeServer;

#[cfg(not(windows))]
impl NamedPipeServer {
    pub fn create(_: &str) -> Result<Self, String> {
        Err("命名管道仅支持 Windows".to_string())
    }
    pub fn wait_connect(&mut self, _: Duration, _: &dyn Fn() -> bool) -> Result<(), String> {
        Err("命名管道仅支持 Windows".to_string())
    }
    pub fn write_all(&self, _: &[u8], _: Duration, _: &dyn Fn() -> bool) -> Result<(), String> {
        Err("命名管道仅支持 Windows".to_string())
    }
    pub fn read_exact(
        &self,
        _: &mut [u8],
        _: Duration,
        _: &dyn Fn() -> bool,
    ) -> Result<(), String> {
        Err("命名管道仅支持 Windows".to_string())
    }
}

#[cfg(not(windows))]
pub fn current_process_start_ticks_utc() -> i64 {
    0
}
#[cfg(not(windows))]
pub fn enumerate_top_level_windows() -> Vec<LocalWindowInfo> {
    Vec::new()
}
#[cfg(not(windows))]
pub fn foreground_window_info() -> Option<LocalWindowInfo> {
    None
}
#[cfg(not(windows))]
pub fn launch_elevated_uac(_: &Path, _: &str, _: &Path) -> Result<(), String> {
    Err("仅支持 Windows".to_string())
}
#[cfg(not(windows))]
pub fn find_other_mediatools_winui_pids() -> Vec<u32> {
    Vec::new()
}
