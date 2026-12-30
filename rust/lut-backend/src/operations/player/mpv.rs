//! In-process libmpv software (sw RGBA) render host.

use super::{SessionKind, with_session};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::ffi::{CStr, CString, c_char, c_double, c_int, c_void};
use std::os::windows::ffi::OsStrExt;
use std::path::Path;
use std::ptr;
use std::time::{Duration, Instant};

const LOAD_WITH_ALTERED_SEARCH_PATH: u32 = 0x0000_0008;
const WAIT_OBJECT_0: u32 = 0;
const WAIT_TIMEOUT: u32 = 0x0000_0102;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(file_name: *const u16, file: *mut c_void, flags: u32) -> *mut c_void;
    fn GetProcAddress(module: *mut c_void, name: *const u8) -> *mut c_void;
    fn FreeLibrary(module: *mut c_void) -> i32;
    fn CreateEventW(
        attributes: *mut c_void,
        manual_reset: i32,
        initial_state: i32,
        name: *const u16,
    ) -> *mut c_void;
    fn SetEvent(event: *mut c_void) -> i32;
    fn CloseHandle(object: *mut c_void) -> i32;
    fn WaitForSingleObject(handle: *mut c_void, milliseconds: u32) -> u32;
}

type CreateFn = unsafe extern "C" fn() -> *mut c_void;
type DestroyFn = unsafe extern "C" fn(*mut c_void);
type SetOptFn = unsafe extern "C" fn(*mut c_void, *const c_char, *const c_char) -> c_int;
type InitFn = unsafe extern "C" fn(*mut c_void) -> c_int;
type CmdFn = unsafe extern "C" fn(*mut c_void, *const *const c_char) -> c_int;
type SetPropFn = unsafe extern "C" fn(*mut c_void, *const c_char, *const c_char) -> c_int;
type GetStrFn = unsafe extern "C" fn(*mut c_void, *const c_char) -> *mut c_void;
type FreeFn = unsafe extern "C" fn(*mut c_void);
type GetDoubleFn =
    unsafe extern "C" fn(*mut c_void, *const c_char, c_int, *mut c_double) -> c_int;
type WaitFn = unsafe extern "C" fn(*mut c_void, c_double) -> *mut c_void;
type RenderCreateFn =
    unsafe extern "C" fn(*mut *mut c_void, *mut c_void, *mut c_void) -> c_int;
type RenderUpdateFn = unsafe extern "C" fn(*mut c_void) -> u64;
type UpdateCallbackFn = unsafe extern "C" fn(*mut c_void);
type RenderSetCallbackFn =
    unsafe extern "C" fn(*mut c_void, Option<UpdateCallbackFn>, *mut c_void);
type RenderFn = unsafe extern "C" fn(*mut c_void, *mut c_void) -> c_int;
type ReportSwapFn = unsafe extern "C" fn(*mut c_void);
type RenderFreeFn = unsafe extern "C" fn(*mut c_void);

struct MpvApi {
    module: usize,
    create: CreateFn,
    destroy: DestroyFn,
    set_option: SetOptFn,
    initialize: InitFn,
    command: CmdFn,
    set_property: SetPropFn,
    get_string: GetStrFn,
    free: FreeFn,
    get_double: GetDoubleFn,
    wait_event: WaitFn,
    render_create: RenderCreateFn,
    render_update: RenderUpdateFn,
    render_set_callback: RenderSetCallbackFn,
    render: RenderFn,
    report_swap: Option<ReportSwapFn>,
    render_free: RenderFreeFn,
}

unsafe fn symbol<T: Copy>(module: usize, name: &str) -> Option<T> {
    let name = CString::new(name).ok()?;
    let address = unsafe { GetProcAddress(module as *mut c_void, name.as_ptr() as *const u8) };
    if address.is_null() {
        return None;
    }
    debug_assert_eq!(size_of::<T>(), size_of::<*mut c_void>());
    Some(unsafe { std::mem::transmute_copy::<*mut c_void, T>(&address) })
}

unsafe fn required<T: Copy>(module: usize, name: &str) -> Result<T, String> {
    unsafe { symbol(module, name) }.ok_or_else(|| format!("MPV 缺少接口：{name}"))
}

fn wide(path: &str) -> Vec<u16> {
    std::ffi::OsStr::new(path)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

impl MpvApi {
    unsafe fn load(path: &str) -> Result<Self, String> {
        if !Path::new(path).exists() {
            return Err("未安装 MPV（libmpv）".into());
        }
        let wide_path = wide(path);
        let module = unsafe {
            LoadLibraryExW(
                wide_path.as_ptr(),
                ptr::null_mut(),
                LOAD_WITH_ALTERED_SEARCH_PATH,
            )
        };
        if module.is_null() {
            return Err(format!("MPV 加载失败：无法加载 {path}"));
        }
        let module_addr = module as usize;
        let result = (|| -> Result<Self, String> {
            Ok(Self {
                module: module_addr,
                create: unsafe { required(module_addr, "mpv_create")? },
                destroy: unsafe { required(module_addr, "mpv_destroy")? },
                set_option: unsafe { required(module_addr, "mpv_set_option_string")? },
                initialize: unsafe { required(module_addr, "mpv_initialize")? },
                command: unsafe { required(module_addr, "mpv_command")? },
                set_property: unsafe { required(module_addr, "mpv_set_property_string")? },
                get_string: unsafe { required(module_addr, "mpv_get_property_string")? },
                free: unsafe { required(module_addr, "mpv_free")? },
                get_double: unsafe { required(module_addr, "mpv_get_property")? },
                wait_event: unsafe { required(module_addr, "mpv_wait_event")? },
                render_create: unsafe { required(module_addr, "mpv_render_context_create")? },
                render_update: unsafe { required(module_addr, "mpv_render_context_update")? },
                render_set_callback: unsafe {
                    required(module_addr, "mpv_render_context_set_update_callback")?
                },
                render: unsafe { required(module_addr, "mpv_render_context_render")? },
                report_swap: unsafe { symbol(module_addr, "mpv_render_context_report_swap") },
                render_free: unsafe { required(module_addr, "mpv_render_context_free")? },
            })
        })();
        if result.is_err() {
            unsafe {
                FreeLibrary(module);
            }
        }
        result
    }
}

impl Drop for MpvApi {
    fn drop(&mut self) {
        if self.module != 0 {
            unsafe {
                FreeLibrary(self.module as *mut c_void);
            }
            self.module = 0;
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
struct RenderParam {
    kind: i32,
    data: usize,
}

unsafe extern "C" fn on_render_update(context: *mut c_void) {
    // Never call into mpv from the update callback; only signal the wait event.
    unsafe {
        SetEvent(context);
    }
}

fn format_seconds(milliseconds: i64) -> String {
    format!("{}", milliseconds.max(0) as f64 / 1000.0)
}

pub(crate) struct MpvSession {
    api: Option<MpvApi>,
    handle: usize,
    context: usize,
    event: usize,
    _width: i32,
    _height: i32,
    buffer: Vec<u8>,
    _size: Box<[i32; 2]>,
    _stride: Box<i32>,
    _format: CString,
    params: Box<[RenderParam; 5]>,
    has_delivered_frame: bool,
    start_after_first_frame: bool,
}

impl MpvSession {
    fn set_paused(&mut self, paused: bool) -> Result<(), ProcessingError> {
        let api = self.api.as_ref()
            .ok_or_else(|| ProcessingError::Failure("MPV 会话已关闭。".into()))?;
        let value = if paused { c"yes" } else { c"no" };
        let status = unsafe {
            (api.set_property)(self.handle as *mut c_void, c"pause".as_ptr(), value.as_ptr())
        };
        if status < 0 {
            return Err(ProcessingError::Failure(format!("MPV 设置暂停状态失败：{status}")));
        }
        self.start_after_first_frame = false;
        if !paused {
            self.signal();
        }
        Ok(())
    }

    pub fn signal(&self) {
        if self.event != 0 {
            unsafe {
                SetEvent(self.event as *mut c_void);
            }
        }
    }

    pub fn shutdown(&mut self) {
        let Some(api) = self.api.as_ref() else {
            return;
        };
        unsafe {
            if self.context != 0 {
                (api.render_set_callback)(self.context as *mut c_void, None, ptr::null_mut());
                (api.render_free)(self.context as *mut c_void);
                self.context = 0;
            }
            if self.handle != 0 {
                (api.destroy)(self.handle as *mut c_void);
                self.handle = 0;
            }
        }
        if self.event != 0 {
            unsafe {
                CloseHandle(self.event as *mut c_void);
            }
            self.event = 0;
        }
        self.api = None;
    }

    pub fn copy_frame(&self, destination: *mut u8, byte_length: usize) -> i32 {
        if !self.has_delivered_frame {
            return -3;
        }
        if byte_length != self.buffer.len() {
            return -1;
        }
        unsafe {
            ptr::copy_nonoverlapping(self.buffer.as_ptr(), destination, byte_length);
        }
        0
    }
}

impl Drop for MpvSession {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn set_option(api: &MpvApi, handle: usize, name: &str, value: &str, strict: bool) -> Result<(), String> {
    let c_name = CString::new(name).map_err(|_| "MPV 选项名无效。".to_owned())?;
    let c_value = CString::new(value).map_err(|_| "MPV 选项值无效。".to_owned())?;
    let status = unsafe {
        (api.set_option)(handle as *mut c_void, c_name.as_ptr(), c_value.as_ptr())
    };
    if strict && status < 0 {
        return Err(format!("mpv_set_option {name}={value} 失败，错误码 {status}"));
    }
    Ok(())
}

fn command(api: &MpvApi, handle: usize, args: &[&str]) -> Result<(), ProcessingError> {
    let mut owned = Vec::with_capacity(args.len());
    for value in args {
        owned.push(
            CString::new(*value)
                .map_err(|_| ProcessingError::Failure("MPV 命令参数无效。".into()))?,
        );
    }
    let mut pointers: Vec<*const c_char> = owned.iter().map(|value| value.as_ptr()).collect();
    pointers.push(ptr::null());
    unsafe {
        (api.command)(handle as *mut c_void, pointers.as_ptr());
    }
    Ok(())
}

fn get_string(api: &MpvApi, handle: usize, name: &str) -> Option<String> {
    let c_name = CString::new(name).ok()?;
    let pointer = unsafe { (api.get_string)(handle as *mut c_void, c_name.as_ptr()) };
    if pointer.is_null() {
        return None;
    }
    let value = unsafe { CStr::from_ptr(pointer as *const c_char) }
        .to_string_lossy()
        .into_owned();
    unsafe {
        (api.free)(pointer);
    }
    Some(value)
}

fn get_double(api: &MpvApi, handle: usize, name: &str) -> Option<f64> {
    let c_name = CString::new(name).ok()?;
    let mut value: c_double = 0.0;
    let status = unsafe {
        (api.get_double)(handle as *mut c_void, c_name.as_ptr(), 5, &mut value)
    };
    if status < 0 { None } else { Some(value) }
}

fn has_opaque_pixel(rgba: &[u8]) -> bool {
    let length = rgba.len();
    if length < 4 {
        return false;
    }
    let center = ((length / 4) / 2) * 4;
    if rgba[3] != 0 || rgba[center + 3] != 0 || rgba[length - 1] != 0 {
        return true;
    }
    let mut index = 3;
    while index < length {
        if rgba[index] != 0 {
            return true;
        }
        index += 4;
    }
    false
}

fn parse_request<T: for<'de> Deserialize<'de>>(payload: Value) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("播放器请求无效：{error}")))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OpenRequest {
    dll_path: String,
    path: String,
    width: i32,
    height: i32,
    #[serde(default)]
    position_ms: i64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OpenResponse {
    session_id: u64,
}

pub(crate) fn open(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: OpenRequest = parse_request(payload)?;
    if request.width <= 0 || request.height <= 0 {
        return Err(ProcessingError::Failure("MPV 渲染尺寸无效。".into()));
    }
    let byte_length = (request.width as usize)
        .checked_mul(request.height as usize)
        .and_then(|value| value.checked_mul(4))
        .ok_or_else(|| ProcessingError::Failure("MPV 渲染尺寸溢出。".into()))?;
    let api = unsafe { MpvApi::load(&request.dll_path) }
        .map_err(ProcessingError::Failure)?;

    let handle = unsafe { (api.create)() };
    if handle.is_null() {
        return Err(ProcessingError::Failure("mpv_create 失败".into()));
    }
    let handle_addr = handle as usize;
    let mut context: *mut c_void = ptr::null_mut();

    let outcome: Result<(usize, Vec<u8>, Box<[i32; 2]>, Box<i32>, CString, Box<[RenderParam; 5]>), String> = (|| {
        set_option(&api, handle_addr, "vo", "libmpv", true)?;
        set_option(&api, handle_addr, "gpu-api", "d3d11", true)?;
        set_option(&api, handle_addr, "hwdec", "auto-copy", true)?;
        set_option(&api, handle_addr, "hwdec-codecs", "all", true)?;
        set_option(&api, handle_addr, "keep-open", "yes", true)?;
        // 暂停加载仍能渲染首帧，音频和视频共用的时钟等宿主再次取帧才启动。
        set_option(&api, handle_addr, "pause", "yes", true)?;
        set_option(&api, handle_addr, "config", "no", false)?;
        set_option(&api, handle_addr, "load-scripts", "no", false)?;
        set_option(&api, handle_addr, "osc", "no", false)?;
        set_option(&api, handle_addr, "osd-level", "0", false)?;
        set_option(&api, handle_addr, "hr-seek", "yes", false)?;
        set_option(&api, handle_addr, "audio-display", "no", false)?;
        if let Ok(log_path) = std::env::var("MEDIATOOLS_MPV_LOG") {
            if !log_path.trim().is_empty() {
                set_option(&api, handle_addr, "log-file", &log_path, true)?;
            }
        }
        if request.position_ms > 0 {
            set_option(
                &api,
                handle_addr,
                "start",
                &format_seconds(request.position_ms),
                true,
            )?;
        }
        if unsafe { (api.initialize)(handle as *mut c_void) } < 0 {
            return Err("mpv_initialize 失败".into());
        }
        let load_args = [
            CString::new("loadfile").unwrap(),
            CString::new(request.path.as_str()).map_err(|_| "MPV 文件路径无效。".to_owned())?,
            CString::new("replace").unwrap(),
        ];
        let mut pointers: Vec<*const c_char> = load_args.iter().map(|value| value.as_ptr()).collect();
        pointers.push(ptr::null());
        unsafe {
            (api.command)(handle as *mut c_void, pointers.as_ptr());
        }

        let format_sw = CString::new("sw").unwrap();
        let mut create_params = [
            RenderParam {
                kind: 1,
                data: format_sw.as_ptr() as usize,
            },
            RenderParam {
                kind: 0,
                data: 0,
            },
        ];
        let mut created: *mut c_void = ptr::null_mut();
        let create_status = unsafe {
            (api.render_create)(
                &mut created,
                handle as *mut c_void,
                create_params.as_mut_ptr() as *mut c_void,
            )
        };
        if create_status < 0 || created.is_null() {
            return Err("mpv_render_context_create 失败".into());
        }
        context = created;
        let event = unsafe { CreateEventW(ptr::null_mut(), 0, 0, ptr::null()) };
        if event.is_null() {
            return Err("创建渲染更新事件失败。".into());
        }
        let size = Box::new([request.width, request.height]);
        let stride = Box::new(request.width * 4);
        let format_rgba = CString::new("rgba").unwrap();
        let mut buffer = vec![0u8; byte_length];
        let params = Box::new([
            RenderParam {
                kind: 17,
                data: (&*size as *const [i32; 2]) as usize,
            },
            RenderParam {
                kind: 18,
                data: format_rgba.as_ptr() as usize,
            },
            RenderParam {
                kind: 19,
                data: (&*stride as *const i32) as usize,
            },
            RenderParam {
                kind: 20,
                data: buffer.as_mut_ptr() as usize,
            },
            RenderParam { kind: 0, data: 0 },
        ]);
        unsafe {
            (api.render_set_callback)(context, Some(on_render_update), event);
        }
        Ok((event as usize, buffer, size, stride, format_rgba, params))
    })();

    let (event, buffer, size, stride, format, params) = match outcome {
        Ok(value) => value,
        Err(error) => {
            if !context.is_null() {
                unsafe {
                    (api.render_free)(context);
                }
            }
            unsafe {
                (api.destroy)(handle);
            }
            return Err(ProcessingError::Failure(error));
        }
    };
    let session = MpvSession {
        api: Some(api),
        handle: handle_addr,
        context: context as usize,
        event,
        _width: request.width,
        _height: request.height,
        buffer,
        _size: size,
        _stride: stride,
        _format: format,
        params,
        has_delivered_frame: false,
        start_after_first_frame: true,
    };
    let session_id = super::register(SessionKind::Mpv(std::sync::Mutex::new(session)))
        .map_err(|_| ProcessingError::Failure("注册 MPV 会话失败。".into()))?;
    Ok(serde_json::to_value(OpenResponse { session_id })
        .map_err(|error| ProcessingError::Failure(error.to_string()))?)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RenderRequest {
    session_id: u64,
    require_update: bool,
}

pub(crate) fn render(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: RenderRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let SessionKind::Mpv(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let mut guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("MPV 会话状态损坏。".into()))?;
        if guard.start_after_first_frame && guard.has_delivered_frame {
            guard.set_paused(false)?;
        }
        let api = guard
            .api
            .as_ref()
            .ok_or_else(|| ProcessingError::Failure("MPV 会话已关闭。".into()))?;
        // Drain queued mpv events (up to 64) before checking render update.
        for _ in 0..64 {
            let event = unsafe { (api.wait_event)(guard.handle as *mut c_void, 0.0) };
            if event.is_null() {
                break;
            }
            let event_id = unsafe { ptr::read_unaligned(event as *const i32) };
            if event_id == 0 {
                break;
            }
        }
        let flags = unsafe { (api.render_update)(guard.context as *mut c_void) };
        let has_update = (flags & 1) != 0;
        if request.require_update && !has_update {
            if guard.has_delivered_frame {
                return Ok(serde_json::json!({ "ok": true, "frameReady": false }));
            }
            let configured = get_string(api, guard.handle, "vo-configured")
                .map(|value| value.eq_ignore_ascii_case("yes"))
                .unwrap_or(false);
            if !configured {
                return Ok(serde_json::json!({ "ok": true, "frameReady": false }));
            }
        }
        let status = unsafe {
            (api.render)(
                guard.context as *mut c_void,
                guard.params.as_ptr() as *mut c_void,
            )
        };
        if status < 0 {
            return Ok(serde_json::json!({ "ok": false, "frameReady": false }));
        }
        if let Some(report_swap) = api.report_swap {
            unsafe {
                report_swap(guard.context as *mut c_void);
            }
        }
        if !guard.has_delivered_frame {
            if !has_opaque_pixel(&guard.buffer) {
                return Ok(serde_json::json!({ "ok": true, "frameReady": false }));
            }
            guard.has_delivered_frame = true;
        }
        Ok(serde_json::json!({ "ok": true, "frameReady": true }))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PauseRequest {
    session_id: u64,
    paused: bool,
}

pub(crate) fn pause(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: PauseRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let SessionKind::Mpv(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let mut guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("MPV 会话状态损坏。".into()))?;
        // 用户显式暂停或恢复的优先级高于一次性起播。
        guard.set_paused(request.paused)?;
        Ok(Value::Null)
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SeekRequest {
    session_id: u64,
    position_ms: i64,
    #[serde(default = "default_true")]
    exact: bool,
}

fn default_true() -> bool {
    true
}

pub(crate) fn seek(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: SeekRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let SessionKind::Mpv(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("MPV 会话状态损坏。".into()))?;
        if let Some(api) = guard.api.as_ref() {
            let seconds = format_seconds(request.position_ms);
            let mode = if request.exact {
                "absolute+exact"
            } else {
                "absolute"
            };
            command(api, guard.handle, &["seek", &seconds, mode])?;
            guard.signal();
        }
        Ok(Value::Null)
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WaitRequest {
    session_id: u64,
    timeout_ms: i64,
}

pub(crate) fn wait(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: WaitRequest = parse_request(payload)?;
    let session_id = request.session_id;
    let timeout_ms = request.timeout_ms.max(1) as u64;
    // Extract the signal handle under the registry, then wait without holding
    // any session lock so the update callback and close can signal freely.
    let session = super::acquire(session_id)?;
    let event = {
        let SessionKind::Mpv(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("MPV 会话状态损坏。".into()))?;
        guard.event
    };
    let deadline = Instant::now() + Duration::from_millis(timeout_ms);
    loop {
        cancel.check()?;
        if session.is_closed() {
            return Ok(serde_json::json!({ "signaled": false }));
        }
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            return Ok(serde_json::json!({ "signaled": false }));
        }
        let slice = remaining.as_millis().clamp(1, 10) as u32;
        let result = unsafe { WaitForSingleObject(event as *mut c_void, slice) };
        if result == WAIT_OBJECT_0 {
            return Ok(serde_json::json!({ "signaled": true }));
        }
        if result != WAIT_TIMEOUT && result != WAIT_OBJECT_0 {
            // Fall through and re-check cancellation/timeout.
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PropertyRequest {
    session_id: u64,
    name: String,
}

pub(crate) fn property(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: PropertyRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let SessionKind::Mpv(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("MPV 会话状态损坏。".into()))?;
        let value = guard
            .api
            .as_ref()
            .and_then(|api| get_string(api, guard.handle, &request.name));
        Ok(serde_json::json!({ "value": value }))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PositionRequest {
    session_id: u64,
}

pub(crate) fn position(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: PositionRequest = parse_request(payload)?;
    let session_id = request.session_id;
    let milliseconds = with_session(session_id, |session| {
        let SessionKind::Mpv(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("MPV 会话状态损坏。".into()))?;
        let seconds = guard
            .api
            .as_ref()
            .and_then(|api| get_double(api, guard.handle, "time-pos"))
            .unwrap_or(0.0);
        Ok(((seconds.max(0.0)) * 1000.0) as i64)
    })?;
    Ok(serde_json::json!({ "positionMs": milliseconds }))
}
