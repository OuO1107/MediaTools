use std::ffi::c_void;
use std::time::{Duration, Instant};

use windows::Win32::Foundation::{HANDLE, HWND, LPARAM, WPARAM};
use windows::Win32::System::Diagnostics::Debug::ReadProcessMemory;
use windows::Win32::System::Memory::{
    PAGE_PROTECTION_FLAGS, VIRTUAL_ALLOCATION_TYPE, VIRTUAL_FREE_TYPE, VirtualAllocEx,
    VirtualFreeEx,
};
use windows::Win32::System::Threading::IsWow64Process;
use windows::Win32::UI::WindowsAndMessaging::{
    EnumChildWindows, FindWindowW, GA_ROOT, GetAncestor, GetParent, SEND_MESSAGE_TIMEOUT_FLAGS,
    SendMessageTimeoutW,
};
use windows::core::{BOOL, PCWSTR};

use crate::native::{
    NativeCore, get_class_name, hwnd_of, path_eq_ignore_case, verify_process_handle, window_owner,
    window_pid,
};
use crate::protocol::{BossKeyBinding, new_guid_n, path_file_name};
use crate::recovery::{TrayButton, TraySnapshot};
use crate::winutil::{open_process, query_process_start_ticks, to_wide};

const TB_HIDEBUTTON: u32 = 0x0404;
const TB_GETBUTTON: u32 = 0x0417;
const TB_BUTTONCOUNT: u32 = 0x0418;
const TB_COMMANDTOINDEX: u32 = 0x0419;

struct RemoteAlloc {
    process: HANDLE,
    pointer: *mut c_void,
}

impl Drop for RemoteAlloc {
    fn drop(&mut self) {
        unsafe {
            let _ = VirtualFreeEx(self.process, self.pointer, 0, VIRTUAL_FREE_TYPE(0x8000));
        }
    }
}

fn send_toolbar(toolbar: i64, message: u32, wparam: isize, lparam: isize) -> Option<isize> {
    let mut result: usize = 0;
    let ok = unsafe {
        SendMessageTimeoutW(
            hwnd_of(toolbar),
            message,
            WPARAM(wparam as usize),
            LPARAM(lparam),
            SEND_MESSAGE_TIMEOUT_FLAGS(0x23),
            200,
            Some(&mut result),
        )
    };
    if ok.0 != 0 {
        Some(result as isize)
    } else {
        None
    }
}

fn get_parent_raw(hwnd: isize) -> isize {
    unsafe {
        GetParent(hwnd_of(hwnd as i64))
            .map(|h| h.0 as isize)
            .unwrap_or(0)
    }
}

fn find_window_raw(class_name: &str) -> isize {
    let wide = to_wide(class_name);
    unsafe { FindWindowW(PCWSTR(wide.as_ptr()), None) }
        .map(|h| h.0 as isize)
        .unwrap_or(0)
}

fn read_remote_bytes(handle: HANDLE, address: isize, bytes: &mut [u8]) -> bool {
    let mut read = 0usize;
    let ok = unsafe {
        ReadProcessMemory(
            handle,
            address as *const c_void,
            bytes.as_mut_ptr() as *mut c_void,
            bytes.len(),
            Some(&mut read),
        )
    }
    .is_ok();
    ok && read == bytes.len()
}

impl NativeCore {
    fn is_tray_toolbar(&self, toolbar: i64) -> bool {
        let hwnd = hwnd_of(toolbar);
        let root = unsafe { GetAncestor(hwnd, GA_ROOT) };
        if root.0.is_null() {
            return false;
        }
        let root_raw = root.0 as isize;
        if root_raw == find_window_raw("NotifyIconOverflowWindow") {
            return true;
        }
        if root_raw != find_window_raw("Shell_TrayWnd") {
            return false;
        }
        let root = root_raw;
        let mut parent = get_parent_raw(toolbar as isize);
        while parent != 0 && parent != root {
            if get_class_name(parent) == "TrayNotifyWnd" {
                return true;
            }
            parent = get_parent_raw(parent);
        }
        false
    }

    pub(crate) fn scan_tray(&self) -> (Vec<TrayButton>, String) {
        let mut toolbars: Vec<i64> = Vec::new();
        for root_name in ["Shell_TrayWnd", "NotifyIconOverflowWindow"] {
            let root = find_window_raw(root_name);
            if root == 0 {
                continue;
            }
            struct CollectState<'a> {
                root_name: &'a str,
                toolbars: &'a mut Vec<i64>,
            }
            unsafe extern "system" fn child_callback(hwnd: HWND, lparam: LPARAM) -> BOOL {
                let state = unsafe { &mut *(lparam.0 as *mut CollectState) };
                let window = hwnd.0 as isize;
                if get_class_name(window) == "ToolbarWindow32" {
                    let mut allowed = state.root_name == "NotifyIconOverflowWindow";
                    let mut parent = get_parent_raw(window);
                    while !allowed && parent != 0 {
                        allowed = get_class_name(parent) == "TrayNotifyWnd";
                        parent = get_parent_raw(parent);
                    }
                    if allowed && !state.toolbars.contains(&(window as i64)) {
                        state.toolbars.push(window as i64);
                    }
                }
                BOOL(1)
            }
            let mut state = CollectState {
                root_name,
                toolbars: &mut toolbars,
            };
            unsafe {
                let _ = EnumChildWindows(
                    Some(hwnd_of(root as i64)),
                    Some(child_callback),
                    LPARAM(&mut state as *mut CollectState as isize),
                );
            }
        }
        if toolbars.is_empty() {
            return (
                Vec::new(),
                "当前 Explorer 托盘结构不受支持（Win11 24H2 起可能失效），未操作图标。".to_string(),
            );
        }
        let started = Instant::now();
        let mut result = Vec::new();
        let mut warning = String::new();
        for toolbar in toolbars {
            if !self.is_tray_toolbar(toolbar) {
                warning = "托盘父链已变化或暂不可核验，未操作。".to_string();
                continue;
            }
            let (buttons, one_warning) = self.scan_one_toolbar(toolbar, &started);
            result.extend(buttons);
            if let Some(message) = one_warning {
                warning = message;
            }
        }
        (result, warning)
    }

    fn scan_one_toolbar(
        &self,
        toolbar: i64,
        started: &Instant,
    ) -> (Vec<TrayButton>, Option<String>) {
        let pid = window_pid(toolbar as isize);
        let process = match open_process(pid, 0x1038) {
            Ok(handle) => handle,
            Err(_) => {
                return (
                    Vec::new(),
                    Some("没有权限访问部分 Explorer 托盘。".to_string()),
                );
            }
        };
        let owner_handle = match open_process(pid, 0x101000) {
            Ok(handle) => handle,
            Err(_) => {
                return (
                    Vec::new(),
                    Some("托盘宿主已退出或身份核验失败，未操作其余图标。".to_string()),
                );
            }
        };
        let owner_ticks = match unsafe { query_process_start_ticks(owner_handle.raw()) } {
            Ok(ticks) => ticks,
            Err(_) => {
                return (
                    Vec::new(),
                    Some("托盘宿主已退出或身份核验失败，未操作其余图标。".to_string()),
                );
            }
        };
        if verify_process_handle(
            owner_handle.raw(),
            pid,
            owner_ticks,
            &self.sid,
            self.session,
        )
        .is_err()
        {
            return (
                Vec::new(),
                Some("托盘宿主已退出或身份核验失败，未操作其余图标。".to_string()),
            );
        }
        let Some(path) = crate::native::query_process_image(process.raw()) else {
            return (Vec::new(), Some("托盘宿主身份不匹配，未操作。".to_string()));
        };
        if !path_eq_ignore_case(&path_file_name(&path), "explorer.exe") {
            return (Vec::new(), Some("托盘宿主身份不匹配，未操作。".to_string()));
        }
        let mut wow64 = BOOL(0);
        if unsafe { IsWow64Process(process.raw(), &mut wow64) }.is_err()
            || wow64.as_bool()
            || !cfg!(target_pointer_width = "64")
        {
            return (Vec::new(), Some("托盘宿主位数不匹配，未操作。".to_string()));
        }
        let explorer_start = match unsafe { query_process_start_ticks(process.raw()) } {
            Ok(ticks) => ticks,
            Err(_) => {
                return (
                    Vec::new(),
                    Some("托盘宿主启动时间不可核验，未操作。".to_string()),
                );
            }
        };
        if explorer_start != owner_ticks {
            return (Vec::new(), Some("托盘宿主实例已变化，未操作。".to_string()));
        }
        let explorer = BossKeyBinding {
            id: new_guid_n(),
            process_path: path.clone(),
            process_start_ticks: explorer_start,
            process_id: pid as i32,
            handle: toolbar,
            title: String::new(),
            class_name: "ToolbarWindow32".to_string(),
            needs_reselection: false,
        };
        let remote_ptr = unsafe {
            VirtualAllocEx(
                process.raw(),
                None,
                32,
                VIRTUAL_ALLOCATION_TYPE(0x3000),
                PAGE_PROTECTION_FLAGS(4),
            )
        };
        if remote_ptr.is_null() {
            return (Vec::new(), Some("无法读取托盘按钮。".to_string()));
        }
        let remote = RemoteAlloc {
            process: process.raw(),
            pointer: remote_ptr,
        };
        let remote_address = remote.pointer as isize;
        if self.identity(&explorer) != 0 {
            return (Vec::new(), Some("托盘按钮读取失败或数量超限。".to_string()));
        }
        let count = match send_toolbar(toolbar, TB_BUTTONCOUNT, 0, 0) {
            Some(value) if (0..=512).contains(&value) => value,
            _ => {
                return (Vec::new(), Some("托盘按钮读取失败或数量超限。".to_string()));
            }
        };
        let mut buttons = Vec::new();
        let mut warning: Option<String> = None;
        for index in 0..count {
            if started.elapsed() > Duration::from_secs(3) {
                warning = Some("托盘扫描超时，未扫描部分保持原样。".to_string());
                break;
            }
            if self.identity(&explorer) != 0 {
                warning = Some("部分托盘按钮不可读。".to_string());
                break;
            }
            let get_button = match send_toolbar(toolbar, TB_GETBUTTON, index, remote_address) {
                Some(value) if value != 0 => value,
                _ => {
                    warning = Some("部分托盘按钮不可读。".to_string());
                    break;
                }
            };
            let _ = get_button;
            let mut bytes = [0u8; 32];
            if !read_remote_bytes(process.raw(), remote_address, &mut bytes) {
                warning = Some("部分托盘按钮不可读。".to_string());
                continue;
            }
            let data = i64::from_ne_bytes([
                bytes[16], bytes[17], bytes[18], bytes[19], bytes[20], bytes[21], bytes[22],
                bytes[23],
            ]);
            let mut owner_bytes = [0u8; 8];
            if data == 0 || !read_remote_bytes(process.raw(), data as isize, &mut owner_bytes) {
                warning = Some("部分托盘图标身份不可读。".to_string());
                continue;
            }
            let icon_owner = i64::from_ne_bytes(owner_bytes) as isize;
            let owner_pid = window_pid(icon_owner);
            if owner_pid == 0 || self.identity(&explorer) != 0 || !self.is_tray_toolbar(toolbar) {
                warning = Some("部分托盘图标或宿主身份暂不可核验，扫描不完整。".to_string());
                continue;
            }
            let command = i32::from_ne_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]);
            buttons.push(TrayButton {
                toolbar,
                explorer_pid: pid as i32,
                command,
                owner: icon_owner as i64,
                owner_pid: owner_pid as i32,
                hidden: (bytes[8] & 8) != 0,
                explorer_start_ticks: explorer_start,
                explorer_path: path.clone(),
            });
        }
        let _ = &explorer;
        (buttons, warning)
    }

    fn tray_identity(&self, saved: &TraySnapshot) -> i32 {
        let target = self.process_identity(&saved.target);
        if target != 0 {
            return target;
        }
        let explorer = BossKeyBinding {
            id: new_guid_n(),
            process_path: saved.button.explorer_path.clone(),
            process_start_ticks: saved.explorer_start_ticks,
            process_id: saved.button.explorer_pid,
            handle: saved.button.toolbar,
            title: String::new(),
            class_name: "ToolbarWindow32".to_string(),
            needs_reselection: false,
        };
        let host = self.identity(&explorer);
        if host != 0 {
            return host;
        }
        if !self.is_tray_toolbar(saved.button.toolbar) {
            return 1460;
        }
        if window_owner(saved.button.owner as isize, saved.target.process_id) {
            0
        } else {
            1400
        }
    }

    pub(crate) fn change_tray(&self, saved: &TraySnapshot, hide: bool) -> (bool, i32) {
        let mut error = self.tray_identity(saved);
        if error != 0 {
            return (false, error);
        }
        let (buttons, warning) = self.scan_tray();
        let current = buttons.into_iter().find(|button| {
            button.explorer_pid == saved.button.explorer_pid
                && button.explorer_start_ticks == saved.button.explorer_start_ticks
                && path_eq_ignore_case(&button.explorer_path, &saved.button.explorer_path)
                && button.toolbar == saved.button.toolbar
                && button.command == saved.button.command
                && button.owner == saved.button.owner
                && button.owner_pid == saved.target.process_id
        });
        let Some(current) = current else {
            error = if warning.is_empty() { 1400 } else { 1460 };
            return (false, error);
        };
        let (ok, hidden, read_error) = self.read_tray_button(saved);
        if !ok {
            return (false, read_error);
        }
        error = self.tray_identity(saved);
        if error != 0 {
            return (false, error);
        }
        if hidden == hide {
            return (true, 0);
        }
        if let Some(result) = send_toolbar(
            current.toolbar,
            TB_HIDEBUTTON,
            current.command as isize,
            if hide { 1 } else { 0 },
        ) && result != 0
        {
            return (true, 0);
        }
        (false, 1460)
    }

    fn read_tray_button(&self, saved: &TraySnapshot) -> (bool, bool, i32) {
        let error = self.tray_identity(saved);
        if error != 0 {
            return (false, false, error);
        }
        let process = match open_process(saved.button.explorer_pid as u32, 0x1038) {
            Ok(handle) => handle,
            Err(_) => return (false, false, 5),
        };
        let created = match unsafe { query_process_start_ticks(process.raw()) } {
            Ok(ticks) => ticks,
            Err(_) => return (false, false, 5),
        };
        if created != saved.explorer_start_ticks {
            return (false, false, 1400);
        }
        let remote_ptr = unsafe {
            VirtualAllocEx(
                process.raw(),
                None,
                32,
                VIRTUAL_ALLOCATION_TYPE(0x3000),
                PAGE_PROTECTION_FLAGS(4),
            )
        };
        if remote_ptr.is_null() {
            return (false, false, 5);
        }
        let remote = RemoteAlloc {
            process: process.raw(),
            pointer: remote_ptr,
        };
        self.read_tray_button_inner(saved, process.raw(), remote.pointer as isize)
    }

    fn read_tray_button_inner(
        &self,
        saved: &TraySnapshot,
        process: HANDLE,
        remote_address: isize,
    ) -> (bool, bool, i32) {
        let mut error = self.tray_identity(saved);
        if error != 0 {
            return (false, false, error);
        }
        let index = match send_toolbar(
            saved.button.toolbar,
            TB_COMMANDTOINDEX,
            saved.button.command as isize,
            0,
        ) {
            Some(value) => value,
            None => return (false, false, 1460),
        };
        if index < 0 {
            return (false, false, 1400);
        }
        if index >= 512 {
            return (false, false, 1460);
        }
        error = self.tray_identity(saved);
        if error != 0 {
            return (false, false, error);
        }
        let get_button =
            match send_toolbar(saved.button.toolbar, TB_GETBUTTON, index, remote_address) {
                Some(value) if value != 0 => value,
                _ => return (false, false, 1460),
            };
        let _ = get_button;
        let mut bytes = [0u8; 32];
        if !read_remote_bytes(process, remote_address, &mut bytes) {
            return (false, false, 5);
        }
        let data = i64::from_ne_bytes([
            bytes[16], bytes[17], bytes[18], bytes[19], bytes[20], bytes[21], bytes[22], bytes[23],
        ]);
        let mut owner_bytes = [0u8; 8];
        if data == 0 || !read_remote_bytes(process, data as isize, &mut owner_bytes) {
            return (false, false, 5);
        }
        let command = i32::from_ne_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]);
        let owner = i64::from_ne_bytes(owner_bytes);
        if command != saved.button.command || owner != saved.button.owner {
            return (false, false, 1400);
        }
        error = self.tray_identity(saved);
        if error != 0 {
            return (false, false, error);
        }
        let hidden = (bytes[8] & 8) != 0;
        (true, hidden, 0)
    }
}
