use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::time::Duration;

use windows::Win32::Foundation::{HWND, LPARAM, WAIT_EVENT, WPARAM};
use windows::Win32::System::Pipes::GetNamedPipeServerProcessId;
use windows::Win32::System::RemoteDesktop::ProcessIdToSessionId;
use windows::Win32::System::Threading::{
    GetCurrentProcessId, QueryFullProcessImageNameW, WaitForSingleObject,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    HOT_KEY_MODIFIERS, RegisterHotKey, UnregisterHotKey,
};
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, EnumChildWindows, EnumWindows, GA_ROOT, GetAncestor, GetClassNameW,
    GetDesktopWindow, GetForegroundWindow, GetShellWindow, GetWindowPlacement, GetWindowTextW,
    GetWindowThreadProcessId, IsWindow, IsWindowVisible, MSG, PM_REMOVE, PeekMessageW,
    PostMessageW, SHOW_WINDOW_CMD, SW_HIDE, SetForegroundWindow, SetWindowPlacement,
    ShowWindowAsync, WINDOWPLACEMENT, WINDOWPLACEMENT_FLAGS,
};

use crate::audio::{self, AudioState};
use crate::error::AppError;
use crate::protocol::{BossKeyBinding, BossKeyChord, new_guid_n};
use crate::recovery::{
    RecoveryDocument, RecoveryPlacement, RecoveryPoint, RecoveryRect, RecoveryStore,
    RecoveryWindow, SavedWindow, TraySnapshot, parse_recovery_document, recovery_directory,
};
use crate::targets::Targets;
use crate::winutil::{
    current_sid, last_error_code, lock, open_process, open_process_token,
    query_process_start_ticks, token_user_sid, win32_code_from_error,
};

pub const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
pub const SYNCHRONIZE: u32 = 0x0010_0000;
const TOKEN_QUERY_ACCESS: u32 = 8;
const PROCESS_IDENTITY_ACCESS: u32 = PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE;
const ERROR_INVALID_PARAMETER: u32 = 87;
const ERROR_ACCESS_DENIED: u32 = 5;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WindowSnapshot {
    pub window: BossKeyBinding,
    pub state: SavedWindow,
}

pub struct NativeCore {
    pub(crate) window: isize,
    pub(crate) pid: i32,
    pub(crate) sid: String,
    pub(crate) session: u32,
    retry_on_startup: AtomicBool,
    targets: OnceLock<Weak<Targets>>,
    pub(crate) recovery: Mutex<RecoveryStore>,
    pub(crate) tray: Mutex<Vec<TraySnapshot>>,
    pub(crate) audio: Mutex<AudioState>,
}

pub fn hwnd_of(handle: i64) -> HWND {
    HWND(handle as usize as *mut c_void)
}

pub fn window_pid(hwnd: isize) -> u32 {
    let mut pid = 0u32;
    let thread =
        unsafe { GetWindowThreadProcessId(HWND(hwnd as usize as *mut c_void), Some(&mut pid)) };
    if thread == 0 { 0 } else { pid }
}

pub fn window_owner(hwnd: isize, pid: i32) -> bool {
    let window = HWND(hwnd as usize as *mut c_void);
    (unsafe { IsWindow(Some(window)).as_bool() })
        && window_pid(hwnd) != 0
        && window_pid(hwnd) == pid as u32
}

pub fn get_class_name(hwnd: isize) -> String {
    let mut buffer = [0u16; 257];
    let len = unsafe { GetClassNameW(HWND(hwnd as usize as *mut c_void), &mut buffer) };
    if len <= 0 {
        return String::new();
    }
    String::from_utf16_lossy(&buffer[..(len as usize).min(buffer.len())])
}

pub fn get_window_text(hwnd: isize) -> String {
    let mut buffer = [0u16; 513];
    let len = unsafe { GetWindowTextW(HWND(hwnd as usize as *mut c_void), &mut buffer) };
    if len <= 0 {
        return String::new();
    }
    String::from_utf16_lossy(&buffer[..(len as usize).min(buffer.len())])
}

pub fn current_session() -> Result<u32, AppError> {
    let mut session = 0u32;
    unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session) }
        .map_err(|e| AppError::windows(&e, None))?;
    Ok(session)
}

pub fn session_of(pid: u32) -> Option<u32> {
    let mut session = 0u32;
    unsafe { ProcessIdToSessionId(pid, &mut session) }
        .ok()
        .map(|_| session)
}

pub fn query_process_image(handle: windows::Win32::Foundation::HANDLE) -> Option<String> {
    let mut buffer = [0u16; 1025];
    let mut size = 1024u32;
    unsafe {
        QueryFullProcessImageNameW(
            handle,
            windows::Win32::System::Threading::PROCESS_NAME_FORMAT(0),
            windows::core::PWSTR(buffer.as_mut_ptr()),
            &mut size,
        )
    }
    .ok()?;
    let len = (size as usize).min(buffer.len());
    Some(String::from_utf16_lossy(&buffer[..len]))
}

pub fn path_eq_ignore_case(a: &str, b: &str) -> bool {
    a.to_lowercase() == b.to_lowercase()
}

pub fn process_exited_handle(handle: windows::Win32::Foundation::HANDLE) -> bool {
    let result = unsafe { WaitForSingleObject(handle, 0) };
    result == WAIT_EVENT(0)
}

pub fn verify_process_handle(
    handle: windows::Win32::Foundation::HANDLE,
    pid: u32,
    start_ticks: i64,
    expected_sid: &str,
    self_session: u32,
) -> Result<(), AppError> {
    let exited = process_exited_handle(handle);
    let start = unsafe { query_process_start_ticks(handle) }
        .map_err(|e| AppError::win32(e.hresult & 0xFFFF, "读取老板键对端启动时间失败。"))?;
    let session_ok = session_of(pid) == Some(self_session);
    if exited || start != start_ticks || !session_ok {
        return Err(AppError::identity(
            "老板键对端进程身份、启动时间或会话不匹配。",
        ));
    }
    let token = match open_process_token(handle) {
        Ok(token) => token,
        Err(error) => {
            return Err(AppError::win32(
                error.hresult & 0xFFFF,
                "读取老板键对端身份失败。",
            ));
        }
    };
    let sid = token_user_sid(token.raw())
        .map_err(|_| AppError::win32(ERROR_ACCESS_DENIED, "读取老板键对端身份失败。"))?;
    if sid != expected_sid {
        return Err(AppError::identity("老板键只允许同一用户账号授权。"));
    }
    Ok(())
}

pub fn verify_window(window: isize, pid: i32) -> Result<(), AppError> {
    let hwnd = HWND(window as usize as *mut c_void);
    if !unsafe { IsWindow(Some(hwnd)).as_bool() } {
        return Err(AppError::invalid_data("授权窗口不属于本次主进程。"));
    }
    let owner = window_pid(window);
    if owner == 0 || owner != pid as u32 {
        return Err(AppError::invalid_data("授权窗口不属于本次主进程。"));
    }
    Ok(())
}

pub fn verify_pipe_peer(
    pipe: windows::Win32::Foundation::HANDLE,
    expected_pid: i32,
) -> Result<(), AppError> {
    let mut actual = 0u32;
    let result = unsafe { GetNamedPipeServerProcessId(pipe, &mut actual) };
    if result.is_err() || actual != expected_pid as u32 {
        return Err(AppError::invalid_data("命名管道真实对端PID不匹配。"));
    }
    Ok(())
}

fn placement_from_win(value: &WINDOWPLACEMENT) -> RecoveryPlacement {
    RecoveryPlacement {
        length: value.length,
        flags: value.flags.0,
        show_command: value.showCmd,
        min_position: RecoveryPoint {
            x: value.ptMinPosition.x,
            y: value.ptMinPosition.y,
        },
        max_position: RecoveryPoint {
            x: value.ptMaxPosition.x,
            y: value.ptMaxPosition.y,
        },
        normal_position: RecoveryRect {
            left: value.rcNormalPosition.left,
            top: value.rcNormalPosition.top,
            right: value.rcNormalPosition.right,
            bottom: value.rcNormalPosition.bottom,
        },
    }
}

fn placement_to_win(value: &RecoveryPlacement) -> WINDOWPLACEMENT {
    WINDOWPLACEMENT {
        length: value.length,
        flags: WINDOWPLACEMENT_FLAGS(value.flags),
        showCmd: value.show_command,
        ptMinPosition: windows::Win32::Foundation::POINT {
            x: value.min_position.x,
            y: value.min_position.y,
        },
        ptMaxPosition: windows::Win32::Foundation::POINT {
            x: value.max_position.x,
            y: value.max_position.y,
        },
        rcNormalPosition: windows::Win32::Foundation::RECT {
            left: value.normal_position.left,
            top: value.normal_position.top,
            right: value.normal_position.right,
            bottom: value.normal_position.bottom,
        },
    }
}

impl NativeCore {
    pub fn create(window: isize, pid: i32) -> Result<(Arc<NativeCore>, Arc<Targets>), AppError> {
        if std::env::var("MEDIA_TOOLS_TEST_NO_BOSSKEY")
            .map(|v| v == "1")
            .unwrap_or(false)
        {
            return Err(AppError::invalid_operation(
                "隔离测试禁止启动老板键代理或打开正式恢复账本。",
            ));
        }
        let sid = current_sid()?;
        let session = current_session()?;
        let directory = recovery_directory(&sid, session)?;
        let store = RecoveryStore::new(&directory)?;
        let core = Arc::new(NativeCore {
            window,
            pid,
            sid,
            session,
            retry_on_startup: AtomicBool::new(true),
            targets: OnceLock::new(),
            recovery: Mutex::new(store),
            tray: Mutex::new(Vec::new()),
            audio: Mutex::new(AudioState::new()),
        });
        let targets = Targets::new(core.clone());
        let _ = core.targets.set(Arc::downgrade(&targets));
        Self::load_recovery(&core, &targets)?;
        Ok((core, targets))
    }

    fn load_recovery(core: &Arc<NativeCore>, targets: &Arc<Targets>) -> Result<(), AppError> {
        let json = {
            let store = lock(&core.recovery);
            store.read()?
        };
        let Some(json) = json else {
            return Ok(());
        };
        let data = parse_recovery_document(&json, &core.sid, core.session)?;
        core.retry_on_startup
            .store(data.retry_on_startup, Ordering::SeqCst);
        targets.load_recovery_options(data.options, data.retry_on_startup);
        let snapshots: Vec<WindowSnapshot> = data
            .windows
            .into_iter()
            .map(|(window, state)| WindowSnapshot { window, state })
            .collect();
        targets.load_recovery(snapshots);
        {
            let mut tray = lock(&core.tray);
            tray.extend(data.tray);
        }
        {
            let mut audio = lock(&core.audio);
            audio.load(&data.audio);
        }
        Ok(())
    }

    pub fn targets(&self) -> Option<Arc<Targets>> {
        self.targets.get().and_then(Weak::upgrade)
    }

    pub fn set_recovery_policy(&self, retry: bool) {
        self.retry_on_startup.store(retry, Ordering::SeqCst);
    }

    pub fn retry_on_startup(&self) -> bool {
        self.retry_on_startup.load(Ordering::SeqCst)
    }

    pub fn has_effects(&self) -> bool {
        !lock(&self.tray).is_empty() || lock(&self.audio).has_records()
    }

    pub fn checkpoint(&self) -> Result<(), AppError> {
        let targets = self.targets();
        let windows: Vec<WindowSnapshot> = targets
            .as_ref()
            .map(|t| t.recovery_windows())
            .unwrap_or_default();
        if windows.is_empty() && !self.has_effects() {
            let store = lock(&self.recovery);
            return store.save(None);
        }
        let options = targets.as_ref().map(|t| t.options()).unwrap_or_default();
        let tray = lock(&self.tray).clone();
        let audio = lock(&self.audio).export();
        let document = RecoveryDocument {
            version: 1,
            sid: self.sid.clone(),
            session: self.session as i32,
            retry_on_startup: self.retry_on_startup.load(Ordering::SeqCst),
            options,
            windows: windows
                .into_iter()
                .map(|snapshot| RecoveryWindow {
                    window: snapshot.window,
                    state: snapshot.state,
                })
                .collect(),
            tray,
            audio,
        };
        let json = serde_json::to_string(&document)
            .map_err(|e| AppError::new("System.Text.Json.JsonException", e.to_string()))?;
        let store = lock(&self.recovery);
        store.save(Some(&json))
    }

    pub fn is_visible(&self) -> bool {
        self.owns_window() && unsafe { IsWindowVisible(hwnd_of(self.window as i64)).as_bool() }
    }

    pub fn owns_window(&self) -> bool {
        window_owner(self.window, self.pid)
    }

    pub fn register_hotkey(&self, id: i32, chord: BossKeyChord) -> (bool, i32) {
        let result = unsafe {
            RegisterHotKey(
                None,
                id,
                HOT_KEY_MODIFIERS(chord.modifiers | 0x4000),
                chord.key,
            )
        };
        match result {
            Ok(()) => (true, 0),
            Err(error) => (false, win32_code_from_error(&error) as i32),
        }
    }

    pub fn unregister_hotkey(&self, id: i32) -> (bool, i32) {
        let result = unsafe { UnregisterHotKey(None, id) };
        match result {
            Ok(()) => (true, 0),
            Err(error) => (false, win32_code_from_error(&error) as i32),
        }
    }

    pub(crate) fn process_identity(&self, window: &BossKeyBinding) -> i32 {
        let pid = window.process_id as u32;
        let handle = match open_process(pid, PROCESS_IDENTITY_ACCESS) {
            Ok(handle) => handle,
            Err(error) => {
                let code = error.hresult & 0xFFFF;
                if code == ERROR_INVALID_PARAMETER {
                    return 1400;
                }
                return if code == 0 { 5 } else { code as i32 };
            }
        };
        if process_exited_handle(handle.raw()) {
            return 1400;
        }
        let ticks = match unsafe { query_process_start_ticks(handle.raw()) } {
            Ok(ticks) => ticks,
            Err(error) => {
                let code = error.hresult & 0xFFFF;
                return if code == 0 { 5 } else { code as i32 };
            }
        };
        if ticks != window.process_start_ticks {
            return 1400;
        }
        if session_of(pid) != Some(self.session) {
            return 1400;
        }
        let token = match open_process_token(handle.raw()) {
            Ok(token) => token,
            Err(error) => {
                let code = error.hresult & 0xFFFF;
                return if code == 0 { 5 } else { code as i32 };
            }
        };
        let sid = match token_user_sid(token.raw()) {
            Ok(sid) => sid,
            Err(_) => return 5,
        };
        if sid != self.sid {
            return 1400;
        }
        let image_handle = match open_process(pid, PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE)
        {
            Ok(handle) => handle,
            Err(_) => return 5,
        };
        let path = match query_process_image(image_handle.raw()) {
            Some(path) => path,
            None => return 5,
        };
        let created = match unsafe { query_process_start_ticks(image_handle.raw()) } {
            Ok(ticks) => ticks,
            Err(_) => return 5,
        };
        if created != window.process_start_ticks {
            return 1400;
        }
        if path_eq_ignore_case(&path, &window.process_path) {
            0
        } else {
            1400
        }
    }

    pub(crate) fn identity(&self, window: &BossKeyBinding) -> i32 {
        let hwnd = window.handle as isize;
        if !window_owner(hwnd, window.process_id) {
            return 1400;
        }
        let identity = self.process_identity(window);
        if identity != 0 {
            return identity;
        }
        let class = get_class_name(hwnd);
        if class != window.class_name {
            return 1400;
        }
        if window_owner(hwnd, window.process_id) {
            0
        } else {
            1400
        }
    }

    pub(crate) fn cached_identity(&self, window: &BossKeyBinding) -> i32 {
        let hwnd = window.handle as isize;
        if !window_owner(hwnd, window.process_id) {
            return 1400;
        }
        let handle = match open_process(window.process_id as u32, PROCESS_QUERY_LIMITED_INFORMATION)
        {
            Ok(handle) => handle,
            Err(_) => return 5,
        };
        let ticks = match unsafe { query_process_start_ticks(handle.raw()) } {
            Ok(ticks) => ticks,
            Err(_) => return 5,
        };
        if ticks == window.process_start_ticks
            && get_class_name(hwnd) == window.class_name
            && window_owner(hwnd, window.process_id)
        {
            0
        } else {
            1400
        }
    }

    fn read_window(&self, window: isize, include_own: bool) -> Option<BossKeyBinding> {
        let hwnd = HWND(window as usize as *mut c_void);
        if window == 0
            || !unsafe { IsWindow(Some(hwnd)).as_bool() }
            || !unsafe { IsWindowVisible(hwnd).as_bool() }
            || window == unsafe { GetShellWindow().0 as isize }
            || window == unsafe { GetDesktopWindow().0 as isize }
            || unsafe { GetAncestor(hwnd, GA_ROOT).0 as isize } != window
            || (!include_own && window == self.window)
        {
            return None;
        }
        let title = get_window_text(window);
        if title.is_empty() {
            return None;
        }
        let class_name = get_class_name(window);
        let pid = window_pid(window);
        if pid == 0
            || pid == unsafe { GetCurrentProcessId() }
            || (!include_own && pid == self.pid as u32)
        {
            return None;
        }
        if session_of(pid) != Some(self.session) {
            return None;
        }
        let handle = open_process(pid, PROCESS_QUERY_LIMITED_INFORMATION).ok()?;
        let token = open_process_token(handle.raw()).ok()?;
        let sid = token_user_sid(token.raw()).ok()?;
        if sid != self.sid {
            return None;
        }
        let process_path = query_process_image(handle.raw())?;
        let process_start_ticks = unsafe { query_process_start_ticks(handle.raw()) }.ok()?;
        let binding = BossKeyBinding {
            id: new_guid_n(),
            process_path,
            process_start_ticks,
            process_id: pid as i32,
            handle: window as i64,
            title,
            class_name,
            needs_reselection: false,
        };
        if binding.is_valid() {
            Some(binding)
        } else {
            None
        }
    }

    pub fn enumerate(&self) -> Vec<BossKeyBinding> {
        struct State<'a> {
            core: &'a NativeCore,
            result: Vec<BossKeyBinding>,
        }
        unsafe extern "system" fn callback(hwnd: HWND, lparam: LPARAM) -> windows::core::BOOL {
            let state = unsafe { &mut *(lparam.0 as *mut State) };
            if state.result.len() >= 128 {
                return windows::core::BOOL(0);
            }
            if let Some(binding) = state.core.read_window(hwnd.0 as isize, false) {
                state.result.push(binding);
            }
            windows::core::BOOL(1)
        }
        let mut state = State {
            core: self,
            result: Vec::new(),
        };
        unsafe {
            let _ = EnumWindows(Some(callback), LPARAM(&mut state as *mut State as isize));
        }
        state.result
    }

    pub fn get_foreground(&self) -> Option<BossKeyBinding> {
        let hwnd = unsafe { GetForegroundWindow().0 as isize };
        self.read_window(hwnd, false)
    }

    pub fn get_own_window(&self) -> Option<BossKeyBinding> {
        self.read_window(self.window, true)
    }

    fn capture_placement(
        &self,
        window: &BossKeyBinding,
        identity: i32,
    ) -> (bool, Option<WindowSnapshot>, i32) {
        if identity != 0 || !unsafe { IsWindowVisible(hwnd_of(window.handle)).as_bool() } {
            return (false, None, identity);
        }
        let mut placement = WINDOWPLACEMENT {
            length: std::mem::size_of::<WINDOWPLACEMENT>() as u32,
            ..Default::default()
        };
        if let Err(error) = unsafe { GetWindowPlacement(hwnd_of(window.handle), &mut placement) } {
            return (false, None, win32_code_from_error(&error) as i32);
        }
        let foreground = unsafe { GetForegroundWindow().0 as isize } == window.handle as isize;
        let snapshot = WindowSnapshot {
            window: window.clone(),
            state: SavedWindow {
                placement: placement_from_win(&placement),
                foreground,
            },
        };
        (true, Some(snapshot), 0)
    }

    pub fn capture(&self, window: &BossKeyBinding) -> (bool, Option<WindowSnapshot>, i32) {
        let identity = self.identity(window);
        self.capture_placement(window, identity)
    }

    pub fn capture_immediate(
        &self,
        window: &BossKeyBinding,
    ) -> (bool, Option<WindowSnapshot>, i32) {
        let identity = self.cached_identity(window);
        self.capture_placement(window, identity)
    }

    pub fn hide(&self, snapshot: &WindowSnapshot) -> (bool, i32) {
        let error = self.identity(&snapshot.window);
        if error != 0 {
            return (false, error);
        }
        unsafe {
            let _ = ShowWindowAsync(hwnd_of(snapshot.window.handle), SW_HIDE);
        }
        if self.wait_visibility(&snapshot.window, false) {
            (true, 0)
        } else {
            (false, 1460)
        }
    }

    pub fn hide_immediate(&self, snapshot: &WindowSnapshot) -> (bool, i32) {
        let error = self.cached_identity(&snapshot.window);
        if error != 0 || !unsafe { IsWindowVisible(hwnd_of(snapshot.window.handle)).as_bool() } {
            return (false, error);
        }
        let ok = unsafe { ShowWindowAsync(hwnd_of(snapshot.window.handle), SW_HIDE).as_bool() };
        if ok {
            return (true, 0);
        }
        let mut error = last_error_code();
        if error == 0 {
            error = 31;
        }
        (false, error as i32)
    }

    pub fn restore(&self, snapshot: &WindowSnapshot) -> (bool, i32) {
        let mut error = self.identity(&snapshot.window);
        if error == 1400 {
            return (true, 0);
        }
        if error != 0 {
            return (false, error);
        }
        let mut placement = placement_to_win(&snapshot.state.placement);
        placement.flags |= WINDOWPLACEMENT_FLAGS(4);
        if let Err(e) = unsafe { SetWindowPlacement(hwnd_of(snapshot.window.handle), &placement) } {
            error = win32_code_from_error(&e) as i32;
            return (false, error);
        }
        error = self.identity(&snapshot.window);
        if error == 1400 {
            return (true, 0);
        }
        if error != 0 {
            return (false, error);
        }
        unsafe {
            let _ = ShowWindowAsync(
                hwnd_of(snapshot.window.handle),
                SHOW_WINDOW_CMD(placement.showCmd as i32),
            );
        }
        if !self.wait_visibility(&snapshot.window, true) {
            return (false, 1460);
        }
        if snapshot.state.foreground && self.identity(&snapshot.window) == 0 {
            unsafe {
                let _ = SetForegroundWindow(hwnd_of(snapshot.window.handle));
            }
        }
        (true, 0)
    }

    pub fn restore_immediate(&self, snapshot: &WindowSnapshot) -> (bool, i32) {
        let mut error = self.cached_identity(&snapshot.window);
        if error == 1400 {
            return (true, 0);
        }
        if error != 0 {
            return (false, error);
        }
        let mut placement = placement_to_win(&snapshot.state.placement);
        placement.flags |= WINDOWPLACEMENT_FLAGS(4);
        if let Err(e) = unsafe { SetWindowPlacement(hwnd_of(snapshot.window.handle), &placement) } {
            error = win32_code_from_error(&e) as i32;
            return (false, error);
        }
        let shown = unsafe {
            ShowWindowAsync(
                hwnd_of(snapshot.window.handle),
                SHOW_WINDOW_CMD(placement.showCmd as i32),
            )
            .as_bool()
        };
        if !shown {
            error = last_error_code() as i32;
            return (false, error);
        }
        if snapshot.state.foreground {
            unsafe {
                let _ = SetForegroundWindow(hwnd_of(snapshot.window.handle));
            }
        }
        (true, 0)
    }

    pub fn is_restore_confirmed(&self, snapshot: &WindowSnapshot) -> bool {
        let identity = self.cached_identity(&snapshot.window);
        identity == 1400
            || (identity == 0
                && unsafe { IsWindowVisible(hwnd_of(snapshot.window.handle)).as_bool() })
    }

    fn wait_visibility(&self, window: &BossKeyBinding, expected: bool) -> bool {
        for _ in 0..20 {
            if self.identity(window) != 0 {
                return false;
            }
            if unsafe { IsWindowVisible(hwnd_of(window.handle)).as_bool() } == expected {
                return true;
            }
            std::thread::sleep(Duration::from_millis(25));
        }
        false
    }

    pub fn prepare(
        &self,
        windows: &[BossKeyBinding],
        hide_tray: bool,
        pause_media: bool,
    ) -> Result<String, AppError> {
        let mut warnings: Vec<String> = Vec::new();
        let mut processes: HashMap<i32, &BossKeyBinding> = HashMap::new();
        for window in windows {
            if self.identity(window) == 0 && !processes.contains_key(&window.process_id) {
                processes.insert(window.process_id, window);
            }
        }
        let mut failed = 0i32;
        if pause_media {
            struct PauseState<'a> {
                core: &'a NativeCore,
                processes: &'a HashMap<i32, &'a BossKeyBinding>,
                sent: HashSet<isize>,
                failed: i32,
            }
            impl PauseState<'_> {
                fn pause(&mut self, window: isize) -> bool {
                    let pid = window_pid(window);
                    if let Some(target) = self.processes.get(&(pid as i32))
                        && self.sent.len() < 4096
                        && self.sent.insert(window)
                    {
                        let posted = self.core.process_identity(target) == 0
                            && window_owner(window, target.process_id)
                            && unsafe {
                                PostMessageW(
                                    Some(hwnd_of(window as i64)),
                                    0x0319,
                                    WPARAM(window as usize),
                                    LPARAM((47usize << 16) as isize),
                                )
                            }
                            .is_ok();
                        if !posted {
                            self.failed += 1;
                        }
                    }
                    self.sent.len() < 4096
                }
            }
            unsafe extern "system" fn top_callback(
                hwnd: HWND,
                lparam: LPARAM,
            ) -> windows::core::BOOL {
                let state = unsafe { &mut *(lparam.0 as *mut PauseState) };
                let window = hwnd.0 as isize;
                state.pause(window);
                let pid = window_pid(window) as i32;
                let continue_flag = state.sent.len() < 4096;
                if state.processes.contains_key(&pid) {
                    unsafe {
                        let _ = EnumChildWindows(
                            Some(hwnd),
                            Some(child_callback),
                            LPARAM(state as *mut PauseState as isize),
                        );
                    }
                }
                windows::core::BOOL(continue_flag as i32)
            }
            unsafe extern "system" fn child_callback(
                hwnd: HWND,
                lparam: LPARAM,
            ) -> windows::core::BOOL {
                let state = unsafe { &mut *(lparam.0 as *mut PauseState) };
                let keep = state.pause(hwnd.0 as isize);
                windows::core::BOOL(keep as i32)
            }
            let mut state = PauseState {
                core: self,
                processes: &processes,
                sent: HashSet::new(),
                failed: 0,
            };
            unsafe {
                let _ = EnumWindows(
                    Some(top_callback),
                    LPARAM(&mut state as *mut PauseState as isize),
                );
            }
            failed = state.failed;
        }
        if failed != 0 {
            warnings.push("部分暂停消息未投递。".to_string());
        }
        if pause_media {
            let audio_warning = audio::mute(self, &self.audio, windows, &|| self.checkpoint())?;
            if !audio_warning.is_empty() {
                warnings.push(audio_warning);
            }
        }
        if hide_tray {
            let (buttons, tray_warning) = self.scan_tray();
            if !tray_warning.is_empty() {
                warnings.push(tray_warning);
            }
            for button in buttons.into_iter().filter(|b| !b.hidden) {
                let target = windows
                    .iter()
                    .find(|w| w.process_id == button.owner_pid && self.identity(w) == 0)
                    .cloned();
                let Some(target) = target else {
                    continue;
                };
                let saved = TraySnapshot {
                    button: button.clone(),
                    target,
                    explorer_start_ticks: button.explorer_start_ticks,
                };
                {
                    let mut tray = lock(&self.tray);
                    tray.push(saved.clone());
                }
                self.checkpoint()?;
                let (hidden, _) = self.change_tray(&saved, true);
                if !hidden {
                    warnings.push("部分托盘图标未确认隐藏。".to_string());
                }
            }
        }
        let mut seen = HashSet::new();
        let mut result = String::new();
        for warning in warnings {
            if seen.insert(warning.clone()) {
                result.push_str(&warning);
            }
        }
        Ok(result)
    }

    pub fn recover_effects(&self, warning: &mut String) -> bool {
        let (audio_ok, audio_warning) = audio::restore(self, &self.audio);
        let mut tray_warning = String::new();
        let snapshots = lock(&self.tray).clone();
        for saved in snapshots {
            let identity = self.process_identity(&saved.target);
            if identity == 1400 {
                self.remove_tray_snapshot(&saved);
                continue;
            }
            if identity != 0 {
                tray_warning = "部分托盘目标身份暂不可核验，保留恢复记录。".to_string();
                continue;
            }
            let (changed, error) = self.change_tray(&saved, false);
            if changed || error == 1400 {
                self.remove_tray_snapshot(&saved);
            } else {
                tray_warning = "部分托盘图标仍待恢复，恢复记录已保留。".to_string();
            }
        }
        *warning = format!("{audio_warning}{tray_warning}");
        audio_ok && lock(&self.tray).is_empty()
    }

    fn remove_tray_snapshot(&self, target: &TraySnapshot) {
        let mut tray = lock(&self.tray);
        if let Some(index) = tray.iter().position(|item| item == target) {
            tray.remove(index);
        }
    }

    pub fn peek_messages_setup() {
        let mut message = MSG::default();
        unsafe {
            let _ = PeekMessageW(
                &mut message,
                None,
                0,
                0,
                windows::Win32::UI::WindowsAndMessaging::PM_NOREMOVE,
            );
        }
    }

    pub fn pump_dispatch_message(message: &MSG) {
        unsafe {
            let _ = DispatchMessageW(message);
        }
    }

    pub fn peek_message(message: &mut MSG) -> bool {
        unsafe { PeekMessageW(message, None, 0, 0, PM_REMOVE).as_bool() }
    }
}
