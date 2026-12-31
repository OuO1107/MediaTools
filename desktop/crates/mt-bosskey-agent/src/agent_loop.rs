use std::cell::RefCell;
use std::rc::Rc;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, TryRecvError};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use windows::Win32::Foundation::{
    ERROR_BROKEN_PIPE, ERROR_FILE_NOT_FOUND, ERROR_HANDLE_EOF, ERROR_IO_INCOMPLETE,
    ERROR_IO_PENDING, ERROR_NO_DATA, ERROR_OPERATION_ABORTED, ERROR_PIPE_BUSY,
    ERROR_PIPE_NOT_CONNECTED, HANDLE,
};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, FILE_FLAGS_AND_ATTRIBUTES, FILE_SHARE_NONE, OPEN_EXISTING, ReadFile, WriteFile,
};
use windows::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
use windows::Win32::System::Pipes::WaitNamedPipeW;
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, MSG, MSG_WAIT_FOR_MULTIPLE_OBJECTS_EX_FLAGS, MsgWaitForMultipleObjectsEx,
    QUEUE_STATUS_FLAGS,
};

use crate::diagnostics;
use crate::error::AppError;
use crate::exit_guard::ExitGuard;
use crate::launch::try_parse_arguments;
use crate::native::{
    NativeCore, current_session, process_exited_handle, verify_pipe_peer, verify_process_handle,
    verify_window,
};
use crate::protocol::{BossKeyBinding, BossKeyPacket, MAX_FRAME, decode_body, encode_status_pages};
use crate::session::Session;
use crate::winutil::{
    OwnedHandle, current_sid, open_process, pcwstr, to_wide, win32_code_from_error,
};

const HELLO_BUDGET_SECS: u64 = 30;
const IDLE_BUDGET_SECS: u64 = 6;

const FILE_FLAG_OVERLAPPED_RAW: u32 = 0x4000_0000;
const SECURITY_SQOS_PRESENT: u32 = 0x0010_0000;
const SECURITY_IDENTIFICATION: u32 = 0x0001_0000;

fn is_eof_code(code: u32) -> bool {
    code == ERROR_BROKEN_PIPE.0
        || code == ERROR_HANDLE_EOF.0
        || code == ERROR_PIPE_NOT_CONNECTED.0
        || code == ERROR_NO_DATA.0
}

fn cancel_and_reap(handle: HANDLE, overlapped: &mut OVERLAPPED) {
    unsafe {
        let _ = CancelIoEx(handle, Some(overlapped));
        let mut transferred = 0u32;
        let _ = GetOverlappedResult(handle, overlapped, &mut transferred, true);
    }
}

enum FrameOutcome {
    Packet(BossKeyPacket),
    Timeout,
    Eof,
    Aborted,
}

enum ExactOutcome {
    Complete,
    Eof,
    Timeout,
    Aborted,
}

struct Refresh {
    rx: Receiver<Vec<BossKeyBinding>>,
    join: Option<JoinHandle<()>>,
}

struct PumpState {
    parent_handle: HANDLE,
    ending: Arc<AtomicBool>,
    session: Rc<RefCell<Session>>,
    refresh: Option<Refresh>,
}

impl PumpState {
    fn stop_requested(&self) -> bool {
        process_exited_handle(self.parent_handle) || self.ending.load(Ordering::SeqCst)
    }

    fn pump(&mut self) -> Result<(), AppError> {
        {
            let mut session = self.session.borrow_mut();
            session.apply_pending_hello()?;
        }
        let mut message = MSG::default();
        while NativeCore::peek_message(&mut message) {
            if message.message == 0x0312 {
                let mut session = self.session.borrow_mut();
                session.toggle(message.wParam.0 as i32);
            } else {
                unsafe {
                    let _ = DispatchMessageW(&message);
                }
            }
        }
        Ok(())
    }

    fn poll_refresh(&mut self) {
        let mut clear = false;
        if let Some(refresh) = self.refresh.as_mut() {
            match refresh.rx.try_recv() {
                Ok(windows) => {
                    if let Some(join) = refresh.join.take() {
                        let _ = join.join();
                    }
                    clear = true;
                    let targets = self.session.borrow().targets().clone();
                    targets.refresh_with(windows);
                }
                Err(TryRecvError::Empty) => {}
                Err(TryRecvError::Disconnected) => {
                    if let Some(join) = refresh.join.take() {
                        let _ = join.join();
                    }
                    clear = true;
                }
            }
        }
        if clear {
            self.refresh = None;
        }
    }

    fn pump_once(&mut self) -> Result<(), AppError> {
        self.pump()?;
        self.poll_refresh();
        unsafe {
            let _ = MsgWaitForMultipleObjectsEx(
                None,
                10,
                QUEUE_STATUS_FLAGS(0x04FF),
                MSG_WAIT_FOR_MULTIPLE_OBJECTS_EX_FLAGS(4),
            );
        }
        Ok(())
    }
}

fn read_exact_overlapped(
    handle: HANDLE,
    buffer: &mut [u8],
    deadline: Instant,
    state: &mut PumpState,
) -> Result<ExactOutcome, AppError> {
    let mut offset = 0usize;
    while offset < buffer.len() {
        if state.stop_requested() {
            return Ok(ExactOutcome::Aborted);
        }
        if Instant::now() >= deadline {
            return Ok(ExactOutcome::Timeout);
        }
        let mut overlapped = OVERLAPPED::default();
        let mut immediate_read = 0u32;
        let mut pending = false;
        let slice = &mut buffer[offset..];
        match unsafe {
            ReadFile(
                handle,
                Some(slice),
                Some(&mut immediate_read),
                Some(&mut overlapped),
            )
        } {
            Ok(()) => {}
            Err(error) => {
                let code = win32_code_from_error(&error);
                if code == ERROR_IO_PENDING.0 {
                    pending = true;
                } else if is_eof_code(code) || code == ERROR_OPERATION_ABORTED.0 {
                    return Ok(ExactOutcome::Eof);
                } else {
                    return Err(AppError::windows(&error, None));
                }
            }
        }
        let mut transferred = immediate_read;
        while pending {
            if state.stop_requested() {
                cancel_and_reap(handle, &mut overlapped);
                return Ok(ExactOutcome::Aborted);
            }
            if Instant::now() >= deadline {
                cancel_and_reap(handle, &mut overlapped);
                return Ok(ExactOutcome::Timeout);
            }
            state.pump_once()?;
            let mut completed = 0u32;
            match unsafe { GetOverlappedResult(handle, &overlapped, &mut completed, false) } {
                Ok(()) => {
                    transferred = completed;
                    pending = false;
                }
                Err(error) => {
                    let code = win32_code_from_error(&error);
                    if code == ERROR_IO_INCOMPLETE.0 {
                        continue;
                    }
                    if is_eof_code(code) || code == ERROR_OPERATION_ABORTED.0 {
                        return Ok(ExactOutcome::Eof);
                    }
                    return Err(AppError::windows(&error, None));
                }
            }
        }
        if transferred == 0 {
            return Ok(ExactOutcome::Eof);
        }
        offset += transferred as usize;
    }
    Ok(ExactOutcome::Complete)
}

fn read_frame(
    handle: HANDLE,
    deadline: Instant,
    state: &mut PumpState,
) -> Result<FrameOutcome, AppError> {
    let mut size_bytes = [0u8; 4];
    match read_exact_overlapped(handle, &mut size_bytes, deadline, state)? {
        ExactOutcome::Complete => {}
        ExactOutcome::Eof => return Ok(FrameOutcome::Eof),
        ExactOutcome::Timeout => return Ok(FrameOutcome::Timeout),
        ExactOutcome::Aborted => return Ok(FrameOutcome::Aborted),
    }
    let length = i32::from_le_bytes(size_bytes);
    if !(2..=MAX_FRAME as i32).contains(&length) {
        return Err(AppError::invalid_data("老板键消息长度无效。"));
    }
    let mut body = vec![0u8; length as usize];
    match read_exact_overlapped(handle, &mut body, deadline, state)? {
        ExactOutcome::Complete => {}
        ExactOutcome::Eof => return Ok(FrameOutcome::Eof),
        ExactOutcome::Timeout => return Ok(FrameOutcome::Timeout),
        ExactOutcome::Aborted => return Ok(FrameOutcome::Aborted),
    }
    let packet = decode_body(&body)?;
    Ok(FrameOutcome::Packet(packet))
}

enum WriteOutcome {
    Ok,
    BrokenPipe,
    Timeout,
    Error(AppError),
}

fn write_all_deadline(handle: HANDLE, data: &[u8], deadline: Instant) -> WriteOutcome {
    let mut offset = 0usize;
    while offset < data.len() {
        if Instant::now() >= deadline {
            return WriteOutcome::Timeout;
        }
        let mut overlapped = OVERLAPPED::default();
        let mut immediate_written = 0u32;
        let mut pending = false;
        match unsafe {
            WriteFile(
                handle,
                Some(&data[offset..]),
                Some(&mut immediate_written),
                Some(&mut overlapped),
            )
        } {
            Ok(()) => {}
            Err(error) => {
                let code = win32_code_from_error(&error);
                if code == ERROR_IO_PENDING.0 {
                    pending = true;
                } else if is_eof_code(code) || code == ERROR_OPERATION_ABORTED.0 {
                    return WriteOutcome::BrokenPipe;
                } else {
                    return WriteOutcome::Error(AppError::windows(&error, None));
                }
            }
        }
        let mut transferred = immediate_written;
        while pending {
            if Instant::now() >= deadline {
                cancel_and_reap(handle, &mut overlapped);
                return WriteOutcome::Timeout;
            }
            let mut completed = 0u32;
            match unsafe { GetOverlappedResult(handle, &overlapped, &mut completed, false) } {
                Ok(()) => {
                    transferred = completed;
                    pending = false;
                }
                Err(error) => {
                    let code = win32_code_from_error(&error);
                    if code == ERROR_IO_INCOMPLETE.0 {
                        std::thread::sleep(Duration::from_millis(1));
                        continue;
                    }
                    if is_eof_code(code) || code == ERROR_OPERATION_ABORTED.0 {
                        return WriteOutcome::BrokenPipe;
                    }
                    return WriteOutcome::Error(AppError::windows(&error, None));
                }
            }
        }
        if transferred == 0 {
            return WriteOutcome::BrokenPipe;
        }
        offset += transferred as usize;
    }
    WriteOutcome::Ok
}

fn write_frame(handle: HANDLE, body: &[u8], deadline: Instant) -> WriteOutcome {
    let size = (body.len() as i32).to_le_bytes();
    match write_all_deadline(handle, &size, deadline) {
        WriteOutcome::Ok => {}
        other => return other,
    }
    write_all_deadline(handle, body, deadline)
}

fn connect_pipe(name: &str, timeout: Duration) -> Result<OwnedHandle, AppError> {
    let full = format!("\\\\.\\pipe\\{name}");
    let wide = to_wide(&full);
    let deadline = Instant::now() + timeout;
    let flags = FILE_FLAG_OVERLAPPED_RAW | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION;
    loop {
        let created = unsafe {
            CreateFileW(
                pcwstr(&wide),
                0x8000_0000 | 0x4000_0000,
                FILE_SHARE_NONE,
                None,
                OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES(flags),
                None,
            )
        };
        match created {
            Ok(handle) => return Ok(OwnedHandle::new(handle)),
            Err(error) => {
                let code = win32_code_from_error(&error);
                if code == ERROR_PIPE_BUSY.0 {
                    let remaining = deadline.saturating_duration_since(Instant::now());
                    if remaining.is_zero() {
                        return Err(AppError::windows(&error, None));
                    }
                    let milliseconds = remaining.as_millis().clamp(1, u32::MAX as u128) as u32;
                    unsafe {
                        let _ = WaitNamedPipeW(pcwstr(&wide), milliseconds);
                    }
                    if Instant::now() >= deadline {
                        return Err(AppError::windows(&error, None));
                    }
                    continue;
                }
                if code == ERROR_FILE_NOT_FOUND.0 {
                    let remaining = deadline.saturating_duration_since(Instant::now());
                    if remaining.is_zero() {
                        return Err(AppError::windows(&error, None));
                    }
                    std::thread::sleep(remaining.min(Duration::from_millis(50)));
                    continue;
                }
                return Err(AppError::windows(&error, None));
            }
        }
    }
}

fn spawn_refresh(session: &Rc<RefCell<Session>>) -> Option<Refresh> {
    let core = session.borrow().core();
    let (tx, rx) = mpsc::channel();
    let join = std::thread::Builder::new()
        .name("bosskey-refresh".to_string())
        .spawn(move || {
            let windows = core.enumerate();
            let _ = tx.send(windows);
        })
        .ok()?;
    Some(Refresh {
        rx,
        join: Some(join),
    })
}

fn register_scheduled_task(handoff_directory: Option<String>) {
    let Some(directory) = handoff_directory else {
        return;
    };
    if directory.is_empty() {
        return;
    }
    let Ok(executable) = std::env::current_exe() else {
        return;
    };
    let executable = executable.to_string_lossy().to_string();
    if executable.is_empty() {
        return;
    }
    let _ = std::thread::Builder::new()
        .name("bosskey-task-register".to_string())
        .spawn(move || {
            let (ok, detail) = crate::launch::try_create_task(&executable, &directory);
            if ok {
                diagnostics::report_diagnostic(&format!(
                    "计划任务已按最高权限注册，下次开机自启可用。{detail}"
                ));
            } else {
                diagnostics::report_diagnostic(&format!(
                    "计划任务自注册未成功；自动启动仍会回落到手动提权启动。{detail}"
                ));
            }
        });
}

pub fn run(args: &[String]) -> Result<i32, AppError> {
    if !crate::winutil::is_elevated() {
        diagnostics::report_startup_failure(
            "启动拒绝：需要 Windows 管理员令牌，未启动窗口控制或管道连接。",
        );
        return Ok(4);
    }
    let Some(parameters) = try_parse_arguments(args) else {
        diagnostics::report_startup_failure(&format!(
            "启动拒绝：定位参数无效，参数数量={}，未启动窗口控制或管道连接。",
            args.len()
        ));
        return Ok(5);
    };
    let handoff_directory = if args.len() == 2 && args[0] == "--params-file" {
        std::path::absolute(&args[1])
            .ok()
            .and_then(|path| path.parent().map(|p| p.to_string_lossy().to_string()))
    } else {
        None
    };
    let pid = parameters.main_pid;
    let ticks = parameters.main_start_ticks_utc;
    let hwnd = parameters.main_hwnd;
    let parent = open_process(pid as u32, 0x0010_0000 | 0x1000)
        .map_err(|_| AppError::argument(format!("进程不存在或无法打开：{pid}")))?;
    let sid = current_sid()?;
    let self_session = current_session()?;
    verify_process_handle(parent.raw(), pid as u32, ticks, &sid, self_session)?;
    verify_window(hwnd as isize, pid)?;
    let (core, targets) = NativeCore::create(hwnd as isize, pid)?;
    let session = Rc::new(RefCell::new(Session::new(core.clone(), targets.clone())));

    let pipe = connect_pipe(&parameters.pipe_name, Duration::from_secs(15))?;
    verify_pipe_peer(pipe.raw(), pid)?;
    {
        let mut session_ref = session.borrow_mut();
        if session_ref.has_hidden() && core.retry_on_startup() {
            session_ref.restore()?;
        }
    }
    let guard_session = session.clone();
    let exit_guard = ExitGuard::new(Box::new(move || {
        let mut session_ref = guard_session.borrow_mut();
        session_ref.restore_for_exit()
    }))?;
    NativeCore::peek_messages_setup();
    let mut state = PumpState {
        parent_handle: parent.raw(),
        ending: exit_guard.ending_flag(),
        session: session.clone(),
        refresh: None,
    };

    let loop_result: Result<i32, AppError> = (|| {
        let mut greeted = false;
        let mut previous_id = 0i32;
        loop {
            if state.stop_requested() {
                return Ok(0);
            }
            let budget = if greeted {
                Duration::from_secs(IDLE_BUDGET_SECS)
            } else {
                Duration::from_secs(HELLO_BUDGET_SECS)
            };
            let deadline = Instant::now() + budget;
            let outcome = read_frame(pipe.raw(), deadline, &mut state)?;
            let request = match outcome {
                FrameOutcome::Packet(packet) => packet,
                FrameOutcome::Aborted => return Ok(0),
                FrameOutcome::Timeout => {
                    if state.stop_requested() {
                        return Ok(0);
                    }
                    if greeted {
                        continue;
                    }
                    diagnostics::report_startup_failure(
                        "握手等待超时：30 秒内没有收到 hello，主程序可能已被关闭或提权被拒；本次未注册热键。",
                    );
                    return Ok(3);
                }
                FrameOutcome::Eof => {
                    if !greeted {
                        diagnostics::report_startup_failure(
                            "握手前主程序已关闭管道，本次未注册热键。",
                        );
                        return Ok(3);
                    }
                    return Ok(0);
                }
            };
            if request.id <= previous_id
                || request.kind == "status"
                || (!greeted && request.kind != "hello")
                || (greeted && request.kind == "hello")
            {
                return Err(AppError::invalid_data("老板键握手或请求序号不符。"));
            }
            previous_id = request.id;
            let mut candidates: Vec<BossKeyBinding> = Vec::new();
            if !greeted {
                let mut session_ref = state.session.borrow_mut();
                if session_ref.has_hidden() {
                    session_ref.apply(request.chord())?;
                    session_ref.defer_hello(&request)?;
                } else {
                    session_ref.configure(
                        &request.bindings,
                        &request.options,
                        &request.presets,
                        &request.selected_preset_id,
                    )?;
                    session_ref.apply(request.chord())?;
                }
                drop(session_ref);
                greeted = true;
                register_scheduled_task(handoff_directory.clone());
            } else {
                match request.kind.as_str() {
                    "apply" => {
                        state.session.borrow_mut().apply(request.chord())?;
                    }
                    "suspend" => {
                        state.session.borrow_mut().suspend();
                    }
                    "resume" => {
                        state.session.borrow_mut().resume()?;
                    }
                    "toggle" => {
                        state.session.borrow_mut().toggle_all()?;
                    }
                    "restore" => {
                        state.session.borrow_mut().restore()?;
                    }
                    "stop" => {
                        state.session.borrow_mut().close(true)?;
                    }
                    "configure" => {
                        state.refresh = None;
                        let mut session_ref = state.session.borrow_mut();
                        session_ref.configure(
                            &request.bindings,
                            &request.options,
                            &request.presets,
                            &request.selected_preset_id,
                        )?;
                    }
                    "enumerate" => {
                        candidates = state.session.borrow().enumerate();
                    }
                    "foreground" => {
                        candidates = state.session.borrow_mut().foreground();
                    }
                    "ping" => {
                        let should_start =
                            state.refresh.is_none() && !state.session.borrow().has_hidden();
                        if should_start {
                            state.refresh = spawn_refresh(&state.session);
                        }
                    }
                    _ => {
                        return Err(AppError::invalid_data("老板键命令不允许。"));
                    }
                }
            }
            let mut response = { state.session.borrow().status(request.id) };
            response.candidates = candidates;
            if request.kind == "enumerate" {
                response.ok = true;
                response.error = 0;
                response.detail = format!("已取得 {} 个候选窗口。", response.candidates.len());
            }
            let frames = encode_status_pages(&response)?;
            let write_deadline = Instant::now() + Duration::from_secs(2);
            for frame in frames {
                match write_frame(pipe.raw(), &frame, write_deadline) {
                    WriteOutcome::Ok => {}
                    WriteOutcome::BrokenPipe => {
                        if state.stop_requested() {
                            return Ok(0);
                        }
                        return Err(AppError::new("System.IO.IOException", "老板键管道已断开。"));
                    }
                    WriteOutcome::Timeout => {
                        return Err(AppError::new(
                            "System.OperationCanceledException",
                            "写老板键回复超时。",
                        ));
                    }
                    WriteOutcome::Error(error) => {
                        if state.stop_requested() {
                            return Ok(0);
                        }
                        return Err(error);
                    }
                }
            }
            if request.kind == "stop" {
                return Ok(0);
            }
            state.pump()?;
        }
    })();

    let close_result = {
        let mut session_ref = session.borrow_mut();
        session_ref.close(false)
    };
    drop(state);
    drop(exit_guard);
    drop(pipe);
    targets.drain_effects();
    drop(session);
    drop(targets);
    drop(core);
    match close_result {
        Err(error) => Err(error),
        Ok(()) => loop_result,
    }
}
