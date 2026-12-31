//! Windows 系统托盘、单实例互斥锁、安装器优雅退出事件与主窗隐藏/恢复。
//!
//! 托盘图标运行在独立轻量的 Win32 消息窗口线程上，避免侵入 GPUI 窗口过程导致重入。

use sha2::{Digest, Sha256};
use std::path::Path;

/// 单实例检测结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SingleInstanceStatus {
    Primary,
    SecondaryActivated,
    WinUiConflict { pids: Vec<u32> },
}

/// 在读取共享配置之前提示并退出，此时 GPUI 主窗还没有创建。
pub fn show_winui_conflict(pids: &[u32]) {
    let message = format!("旧版 MediaTools 正在运行（PID {pids:?}）。请先退出旧版，再打开预览版。");
    #[cfg(windows)]
    {
        use windows::Win32::UI::WindowsAndMessaging::{MB_ICONINFORMATION, MB_OK, MessageBoxW};
        use windows::core::{HSTRING, w};
        unsafe {
            let _ = MessageBoxW(
                None,
                &HSTRING::from(message),
                w!("MediaTools"),
                MB_OK | MB_ICONINFORMATION,
            );
        }
    }
    #[cfg(not(windows))]
    eprintln!("{message}");
}

/// 生成与 `installer/SetupProgram.cs` 一致的安装器退出事件名：`Local\MediaTools.ExitForInstall.<32hex>`。
pub fn exit_for_install_event_name(install_dir: &Path) -> String {
    let norm = install_dir
        .to_string_lossy()
        .trim_end_matches(['\\', '/'])
        .to_ascii_uppercase();
    let hash = Sha256::digest(norm.as_bytes());
    let mut hex = String::with_capacity(32);
    for b in &hash[..16] {
        hex.push_str(&format!("{b:02x}"));
    }
    format!("Local\\MediaTools.ExitForInstall.{hex}")
}

/// 计算托盘图标稳定 GUID 16 字节（与 `TrayRegistrationId.cs` 同算法）。
pub fn stable_tray_guid_bytes(exe_path: &Path) -> [u8; 16] {
    let norm = exe_path.to_string_lossy().to_ascii_uppercase();
    let hash = Sha256::digest(norm.as_bytes());
    let mut bytes = [0u8; 16];
    bytes.copy_from_slice(&hash[..16]);
    bytes[6] = (bytes[6] & 0x0F) | 0x80;
    bytes[8] = (bytes[8] & 0x3F) | 0x80;
    bytes
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TrayCommand {
    ShowWindow,
    ExitApp,
}

#[cfg(windows)]
mod win_impl {
    use super::{
        SingleInstanceStatus, TrayCommand, exit_for_install_event_name, stable_tray_guid_bytes,
    };
    use crate::pipes::find_other_mediatools_winui_pids;
    use std::path::Path;
    use std::sync::Arc;
    use std::sync::atomic::{AtomicBool, AtomicIsize, Ordering};
    use windows::Win32::Foundation::{
        CloseHandle, ERROR_ALREADY_EXISTS, GetLastError, HANDLE, HWND, LPARAM, LRESULT, POINT,
        WAIT_OBJECT_0, WPARAM,
    };
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::System::Memory::SetProcessWorkingSetSizeEx;
    use windows::Win32::System::Threading::{
        CreateEventW, CreateMutexW, GetCurrentProcess, OpenEventW, SYNCHRONIZATION_ACCESS_RIGHTS,
        SetEvent, WaitForSingleObject,
    };
    use windows::Win32::UI::Shell::{
        NIF_GUID, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW,
        Shell_NotifyIconW,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyMenu, DestroyWindow,
        DispatchMessageW, EnumWindows, GetClassNameW, GetCursorPos, GetMessageW,
        GetWindowThreadProcessId, IDI_APPLICATION, IsWindowVisible, LoadIconW, MF_SEPARATOR,
        MF_STRING, MSG, PostMessageW, PostQuitMessage, RegisterClassW, RegisterWindowMessageW,
        SW_HIDE, SW_RESTORE, SW_SHOW, SetForegroundWindow, ShowWindowAsync, TPM_BOTTOMALIGN,
        TPM_LEFTALIGN, TPM_RIGHTBUTTON, TrackPopupMenu, TranslateMessage, WM_APP, WM_CLOSE,
        WM_COMMAND, WM_LBUTTONDBLCLK, WM_LBUTTONUP, WM_RBUTTONUP, WNDCLASSW,
    };
    use windows::core::{BOOL, GUID, HSTRING, PCWSTR};

    const WM_TRAY_ICON: u32 = WM_APP + 101;
    const CMD_SHOW: usize = 1001;
    const CMD_EXIT: usize = 1002;
    const GPUI_MUTEX_NAME: &str = "Local\\MediaTools-GPUI-SingleInstance";
    const GPUI_ACTIVATE_EVENT: &str = "Local\\MediaTools-GPUI-Activate";

    /// 单实例锁 + 激活监听 + 安装器优雅退出监听。
    pub struct SingleInstanceGuard {
        mutex: HANDLE,
        activate_event: HANDLE,
        install_event: HANDLE,
        stop: Arc<AtomicBool>,
    }

    unsafe impl Send for SingleInstanceGuard {}
    unsafe impl Sync for SingleInstanceGuard {}

    impl SingleInstanceGuard {
        pub fn acquire(
            install_dir: &Path,
            isolated: bool,
            on_activate: impl Fn() + Send + Sync + 'static,
            on_exit_for_install: impl Fn() + Send + Sync + 'static,
        ) -> (SingleInstanceStatus, Option<Self>) {
            if isolated {
                return (SingleInstanceStatus::Primary, None);
            }

            // 1. 先尝试本版单实例互斥锁
            let mutex_name = HSTRING::from(GPUI_MUTEX_NAME);
            let Ok(mutex) = (unsafe { CreateMutexW(None, true, PCWSTR(mutex_name.as_ptr())) })
            else {
                return (SingleInstanceStatus::Primary, None);
            };
            if unsafe { GetLastError() } == ERROR_ALREADY_EXISTS {
                // 通知已有主实例置前显示并立刻退出
                let ev_name = HSTRING::from(GPUI_ACTIVATE_EVENT);
                if let Ok(ev) = unsafe {
                    OpenEventW(
                        SYNCHRONIZATION_ACCESS_RIGHTS(0x0002), // EVENT_MODIFY_STATE
                        false,
                        PCWSTR(ev_name.as_ptr()),
                    )
                } {
                    unsafe {
                        let _ = SetEvent(ev);
                        let _ = CloseHandle(ev);
                    }
                }
                unsafe {
                    let _ = CloseHandle(mutex);
                }
                return (SingleInstanceStatus::SecondaryActivated, None);
            }

            // 2. 检测是否已有老版 WinUI `MediaTools.WinUI.exe` 并发运行（PLAN §7.2）
            let other_pids = find_other_mediatools_winui_pids();
            if !other_pids.is_empty() {
                unsafe {
                    let _ = CloseHandle(mutex);
                }
                return (
                    SingleInstanceStatus::WinUiConflict { pids: other_pids },
                    None,
                );
            }

            let act_name = HSTRING::from(GPUI_ACTIVATE_EVENT);
            let activate_event = unsafe {
                CreateEventW(None, false, false, PCWSTR(act_name.as_ptr()))
                    .unwrap_or(HANDLE::default())
            };
            let inst_name = HSTRING::from(exit_for_install_event_name(install_dir));
            let install_event = unsafe {
                CreateEventW(None, true, false, PCWSTR(inst_name.as_ptr()))
                    .unwrap_or(HANDLE::default())
            };

            let stop = Arc::new(AtomicBool::new(false));
            if !activate_event.is_invalid() {
                let stop_a = stop.clone();
                let raw_a = activate_event.0 as usize;
                std::thread::Builder::new()
                    .name("mt-single-instance".into())
                    .spawn(move || {
                        let h = HANDLE(raw_a as *mut core::ffi::c_void);
                        while !stop_a.load(Ordering::Relaxed) {
                            let r = unsafe { WaitForSingleObject(h, 250) };
                            if r == WAIT_OBJECT_0 && !stop_a.load(Ordering::Relaxed) {
                                on_activate();
                            }
                        }
                    })
                    .ok();
            }
            if !install_event.is_invalid() {
                let stop_i = stop.clone();
                let raw_i = install_event.0 as usize;
                std::thread::Builder::new()
                    .name("mt-exit-for-install".into())
                    .spawn(move || {
                        let h = HANDLE(raw_i as *mut core::ffi::c_void);
                        while !stop_i.load(Ordering::Relaxed) {
                            let r = unsafe { WaitForSingleObject(h, 250) };
                            if r == WAIT_OBJECT_0 && !stop_i.load(Ordering::Relaxed) {
                                on_exit_for_install();
                                break;
                            }
                        }
                    })
                    .ok();
            }

            (
                SingleInstanceStatus::Primary,
                Some(Self {
                    mutex,
                    activate_event,
                    install_event,
                    stop,
                }),
            )
        }
    }

    impl Drop for SingleInstanceGuard {
        fn drop(&mut self) {
            self.stop.store(true, Ordering::SeqCst);
            unsafe {
                if !self.activate_event.is_invalid() {
                    let _ = CloseHandle(self.activate_event);
                }
                if !self.install_event.is_invalid() {
                    let _ = CloseHandle(self.install_event);
                }
                if !self.mutex.is_invalid() {
                    let _ = CloseHandle(self.mutex);
                }
            }
        }
    }

    /// 查找当前进程的主可见顶层窗口 HWND（排除托盘隐藏消息窗口），供隐藏到托盘与恢复使用。
    pub fn find_current_process_main_hwnd() -> isize {
        struct SearchState {
            pid: u32,
            found: isize,
        }
        unsafe extern "system" fn enum_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
            let st = unsafe { &mut *(lparam.0 as *mut SearchState) };
            let mut pid = 0u32;
            unsafe {
                GetWindowThreadProcessId(hwnd, Some(&mut pid));
            }
            if pid != st.pid {
                return BOOL(1);
            }
            if unsafe { !IsWindowVisible(hwnd).as_bool() } {
                return BOOL(1);
            }
            let mut cls = [0u16; 128];
            let len = unsafe { GetClassNameW(hwnd, &mut cls) } as usize;
            let cls_name = String::from_utf16_lossy(&cls[..len]);
            if cls_name == "MediaToolsGpuiTrayMsgWnd" {
                return BOOL(1);
            }
            st.found = hwnd.0 as isize;
            BOOL(0)
        }
        let mut st = SearchState {
            pid: std::process::id(),
            found: 0,
        };
        unsafe {
            let _ = EnumWindows(
                Some(enum_proc),
                LPARAM(&mut st as *mut SearchState as isize),
            );
        }
        st.found
    }

    /// 隐藏主窗口到托盘并轻度修剪工作集（绕开 GPUI `cx.hide()` 在 Windows 下的空实现）。
    pub fn hide_window_to_tray(hwnd_raw: isize) {
        if hwnd_raw == 0 {
            return;
        }
        unsafe {
            let hwnd = HWND(hwnd_raw as *mut core::ffi::c_void);
            let _ = ShowWindowAsync(hwnd, SW_HIDE);
            let _ = SetProcessWorkingSetSizeEx(
                GetCurrentProcess(),
                usize::MAX,
                usize::MAX,
                Default::default(),
            );
        }
    }

    /// 从托盘恢复主窗口并置前激活。
    pub fn show_window_from_tray(hwnd_raw: isize) {
        if hwnd_raw == 0 {
            return;
        }
        unsafe {
            let hwnd = HWND(hwnd_raw as *mut core::ffi::c_void);
            let _ = ShowWindowAsync(hwnd, SW_SHOW);
            let _ = ShowWindowAsync(hwnd, SW_RESTORE);
            let _ = SetForegroundWindow(hwnd);
        }
    }

    struct TrayThreadState {
        guid: GUID,
        taskbar_created: u32,
        available: Arc<AtomicBool>,
        on_cmd: Arc<dyn Fn(TrayCommand) + Send + Sync>,
    }

    std::thread_local! {
        static TRAY_STATE: std::cell::RefCell<Option<TrayThreadState>> = const { std::cell::RefCell::new(None) };
    }

    /// 独立消息线程系统托盘控制器。
    pub struct TrayController {
        msg_hwnd: Arc<AtomicIsize>,
        available: Arc<AtomicBool>,
    }

    impl TrayController {
        pub fn start(
            exe_path: &Path,
            on_cmd: impl Fn(TrayCommand) + Send + Sync + 'static,
        ) -> Self {
            let guid_bytes = stable_tray_guid_bytes(exe_path);
            let guid = GUID::from_values(
                u32::from_le_bytes([guid_bytes[0], guid_bytes[1], guid_bytes[2], guid_bytes[3]]),
                u16::from_le_bytes([guid_bytes[4], guid_bytes[5]]),
                u16::from_le_bytes([guid_bytes[6], guid_bytes[7]]),
                [
                    guid_bytes[8],
                    guid_bytes[9],
                    guid_bytes[10],
                    guid_bytes[11],
                    guid_bytes[12],
                    guid_bytes[13],
                    guid_bytes[14],
                    guid_bytes[15],
                ],
            );
            let msg_hwnd = Arc::new(AtomicIsize::new(0));
            let available = Arc::new(AtomicBool::new(false));
            let hwnd_out = msg_hwnd.clone();
            let avail_out = available.clone();
            let on_cmd: Arc<dyn Fn(TrayCommand) + Send + Sync> = Arc::new(on_cmd);

            std::thread::Builder::new()
                .name("mt-tray-icon".into())
                .spawn(move || unsafe {
                    let hinst = GetModuleHandleW(PCWSTR::null()).unwrap_or_default();
                    let cls_name = HSTRING::from("MediaToolsGpuiTrayMsgWnd");
                    let wc = WNDCLASSW {
                        lpfnWndProc: Some(tray_wnd_proc),
                        hInstance: hinst.into(),
                        lpszClassName: PCWSTR(cls_name.as_ptr()),
                        ..Default::default()
                    };
                    let _ = RegisterClassW(&wc);
                    let Ok(hwnd) = CreateWindowExW(
                        Default::default(),
                        PCWSTR(cls_name.as_ptr()),
                        PCWSTR(cls_name.as_ptr()),
                        Default::default(),
                        0,
                        0,
                        0,
                        0,
                        None,
                        None,
                        Some(hinst.into()),
                        None,
                    ) else {
                        return;
                    };
                    hwnd_out.store(hwnd.0 as isize, Ordering::SeqCst);
                    let tb_msg_name = HSTRING::from("TaskbarCreated");
                    let taskbar_created = RegisterWindowMessageW(PCWSTR(tb_msg_name.as_ptr()));
                    TRAY_STATE.with(|s| {
                        *s.borrow_mut() = Some(TrayThreadState {
                            guid,
                            taskbar_created,
                            available: avail_out.clone(),
                            on_cmd,
                        });
                    });

                    // 容错重试注册托盘图标（600ms / 2s）
                    for delay_ms in [0u64, 600, 2000] {
                        if delay_ms > 0 {
                            std::thread::sleep(std::time::Duration::from_millis(delay_ms));
                        }
                        if add_tray_icon(hwnd, guid) {
                            avail_out.store(true, Ordering::SeqCst);
                            break;
                        }
                    }

                    let mut msg = MSG::default();
                    while GetMessageW(&mut msg, None, 0, 0).as_bool() {
                        let _ = TranslateMessage(&msg);
                        DispatchMessageW(&msg);
                    }
                    avail_out.store(false, Ordering::Release);
                    remove_tray_icon(hwnd, guid);
                    let _ = DestroyWindow(hwnd);
                    TRAY_STATE.with(|s| *s.borrow_mut() = None);
                })
                .ok();

            Self {
                msg_hwnd,
                available,
            }
        }

        pub fn is_available(&self) -> bool {
            self.available.load(Ordering::Relaxed)
        }
    }

    impl Drop for TrayController {
        fn drop(&mut self) {
            let raw = self.msg_hwnd.load(Ordering::SeqCst);
            if raw != 0 {
                unsafe {
                    let _ = PostMessageW(
                        Some(HWND(raw as *mut core::ffi::c_void)),
                        WM_CLOSE,
                        WPARAM(0),
                        LPARAM(0),
                    );
                }
            }
        }
    }

    unsafe fn add_tray_icon(hwnd: HWND, guid: GUID) -> bool {
        let mut nid = NOTIFYICONDATAW {
            cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uFlags: NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_GUID,
            uCallbackMessage: WM_TRAY_ICON,
            guidItem: guid,
            hIcon: unsafe { LoadIconW(None, IDI_APPLICATION).unwrap_or_default() },
            ..Default::default()
        };
        let tip: Vec<u16> = "MediaTools".encode_utf16().collect();
        let n = tip.len().min(nid.szTip.len().saturating_sub(1));
        nid.szTip[..n].copy_from_slice(&tip[..n]);
        unsafe { Shell_NotifyIconW(NIM_ADD, &nid).as_bool() }
    }

    unsafe fn remove_tray_icon(hwnd: HWND, guid: GUID) {
        let nid = NOTIFYICONDATAW {
            cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uFlags: NIF_GUID,
            guidItem: guid,
            ..Default::default()
        };
        unsafe {
            let _ = Shell_NotifyIconW(NIM_DELETE, &nid);
        }
    }

    unsafe extern "system" fn tray_wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        if msg == WM_CLOSE {
            unsafe { PostQuitMessage(0) };
            return LRESULT(0);
        }
        if msg == WM_TRAY_ICON {
            let ev = (lparam.0 & 0xFFFF) as u32;
            if ev == WM_LBUTTONUP || ev == WM_LBUTTONDBLCLK {
                TRAY_STATE.with(|s| {
                    if let Some(st) = s.borrow().as_ref() {
                        (st.on_cmd)(TrayCommand::ShowWindow);
                    }
                });
                return LRESULT(0);
            }
            if ev == WM_RBUTTONUP {
                unsafe {
                    if let Ok(menu) = CreatePopupMenu() {
                        let show_txt = HSTRING::from("显示主窗口");
                        let exit_txt = HSTRING::from("退出");
                        let _ = AppendMenuW(menu, MF_STRING, CMD_SHOW, PCWSTR(show_txt.as_ptr()));
                        let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());
                        let _ = AppendMenuW(menu, MF_STRING, CMD_EXIT, PCWSTR(exit_txt.as_ptr()));
                        let mut pt = POINT::default();
                        let _ = GetCursorPos(&mut pt);
                        let _ = SetForegroundWindow(hwnd);
                        let _ = TrackPopupMenu(
                            menu,
                            TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_RIGHTBUTTON,
                            pt.x,
                            pt.y,
                            None,
                            hwnd,
                            None,
                        );
                        let _ = DestroyMenu(menu);
                    }
                }
                return LRESULT(0);
            }
        }
        if msg == WM_COMMAND {
            let cmd = wparam.0 & 0xFFFF;
            TRAY_STATE.with(|s| {
                if let Some(st) = s.borrow().as_ref() {
                    if cmd == CMD_SHOW {
                        (st.on_cmd)(TrayCommand::ShowWindow);
                    } else if cmd == CMD_EXIT {
                        (st.on_cmd)(TrayCommand::ExitApp);
                    }
                }
            });
            return LRESULT(0);
        }
        // Explorer 重启后自动重新注册托盘图标
        TRAY_STATE.with(|s| {
            if let Some(st) = s.borrow().as_ref()
                && st.taskbar_created != 0
                && msg == st.taskbar_created
            {
                unsafe {
                    st.available
                        .store(add_tray_icon(hwnd, st.guid), Ordering::Release);
                }
            }
        });
        unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
    }
}

#[cfg(windows)]
pub use win_impl::{
    SingleInstanceGuard, TrayController, find_current_process_main_hwnd, hide_window_to_tray,
    show_window_from_tray,
};

#[cfg(not(windows))]
pub struct SingleInstanceGuard;
#[cfg(not(windows))]
impl SingleInstanceGuard {
    pub fn acquire(
        _: &Path,
        _: bool,
        _: impl Fn() + Send + Sync + 'static,
        _: impl Fn() + Send + Sync + 'static,
    ) -> (SingleInstanceStatus, Option<Self>) {
        (SingleInstanceStatus::Primary, None)
    }
}
#[cfg(not(windows))]
pub struct TrayController;
#[cfg(not(windows))]
impl TrayController {
    pub fn start(_: &Path, _: impl Fn(TrayCommand) + Send + Sync + 'static) -> Self {
        Self
    }
    pub fn is_available(&self) -> bool {
        false
    }
}
#[cfg(not(windows))]
pub fn find_current_process_main_hwnd() -> isize {
    0
}
#[cfg(not(windows))]
pub fn hide_window_to_tray(_: isize) {}
#[cfg(not(windows))]
pub fn show_window_from_tray(_: isize) {}
