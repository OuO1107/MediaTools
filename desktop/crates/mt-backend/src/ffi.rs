use crate::control::{CallControl, CancelToken};
use crate::error::BackendError;
use crate::{Backend, FrameBackend};
use libloading::Library;
use mt_contract::API_VERSION;
use mt_contract::envelope::{RequestEnvelope, ResponseEnvelope};
use serde_json::Value;
use std::ffi::c_void;
use std::num::NonZeroU64;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::{Path, PathBuf};
use std::ptr;
use std::slice;
use std::sync::atomic::{AtomicBool, Ordering};

type AbiVersionFn = unsafe extern "C" fn() -> u32;
type CancelCallback = unsafe extern "C" fn(context: *mut c_void) -> i32;
type ProgressCallback =
    unsafe extern "C" fn(context: *mut c_void, json: *const u8, len: usize) -> i32;
type ExecuteProgressFn = unsafe extern "C" fn(
    request_ptr: *const u8,
    request_len: usize,
    binary_ptr: *const u8,
    binary_len: usize,
    cancel_callback: Option<CancelCallback>,
    cancel_context: *mut c_void,
    progress_callback: Option<ProgressCallback>,
    response_ptr: *mut *mut u8,
    response_len: *mut usize,
) -> i32;
type FreeBufferFn = unsafe extern "C" fn(buffer_ptr: *mut u8, buffer_len: usize);
type CopyFrameFn =
    unsafe extern "C" fn(session_id: u64, destination: *mut u8, byte_length: usize) -> i32;
type RenderLutRgbaFn = unsafe extern "C" fn(
    pixels: *mut u8,
    length: usize,
    values: *const u8,
    values_length: usize,
    size: u32,
    domain: *const [f32; 6],
    strength: f32,
    flags: u32,
    callback: Option<CancelCallback>,
    context: *mut c_void,
) -> i32;

const CALLBACK_ERROR_STATUS: i32 = 3;

struct CallbackContext<'a> {
    cancel: &'a CancelToken,
    progress: Option<&'a (dyn Fn(Value) + Send + Sync)>,
    failed: AtomicBool,
}

unsafe extern "C" fn on_cancel(context: *mut c_void) -> i32 {
    if context.is_null() {
        return 0;
    }
    let result = catch_unwind(AssertUnwindSafe(|| {
        let ctx = unsafe { &*(context as *const CallbackContext<'_>) };
        ctx.cancel.status()
    }));
    match result {
        Ok(status) => status,
        Err(_) => {
            let ctx = unsafe { &*(context as *const CallbackContext<'_>) };
            ctx.failed.store(true, Ordering::SeqCst);
            CALLBACK_ERROR_STATUS
        }
    }
}

unsafe extern "C" fn on_progress(context: *mut c_void, json: *const u8, len: usize) -> i32 {
    if context.is_null() {
        return CALLBACK_ERROR_STATUS;
    }
    let ctx = unsafe { &*(context as *const CallbackContext<'_>) };
    let result = catch_unwind(AssertUnwindSafe(|| {
        let status = ctx.cancel.status();
        if status != 0 {
            return status;
        }
        let Some(callback) = ctx.progress else {
            return 0;
        };
        if len > 0 && json.is_null() {
            ctx.failed.store(true, Ordering::SeqCst);
            return CALLBACK_ERROR_STATUS;
        }
        let bytes = if len == 0 {
            &[][..]
        } else {
            unsafe { slice::from_raw_parts(json, len) }
        };
        match serde_json::from_slice::<Value>(bytes) {
            Ok(value) => {
                callback(value);
                ctx.cancel.status()
            }
            Err(_) => {
                ctx.failed.store(true, Ordering::SeqCst);
                CALLBACK_ERROR_STATUS
            }
        }
    }));
    match result {
        Ok(status) => status,
        Err(_) => {
            ctx.failed.store(true, Ordering::SeqCst);
            CALLBACK_ERROR_STATUS
        }
    }
}

struct BufferGuard {
    ptr: *mut u8,
    len: usize,
    free: FreeBufferFn,
}

impl Drop for BufferGuard {
    fn drop(&mut self) {
        if !self.ptr.is_null() {
            unsafe { (self.free)(self.ptr, self.len) };
        }
    }
}

pub struct NativeBackend {
    execute_progress: ExecuteProgressFn,
    free_buffer: FreeBufferFn,
    copy_frame: CopyFrameFn,
    render_lut_rgba: Option<RenderLutRgbaFn>,
    _library: Library,
}

// 函数指针与 libloading::Library 在加载后只读且跨线程同步调用由后端自身保证线程安全。
unsafe impl Send for NativeBackend {}
unsafe impl Sync for NativeBackend {}

impl NativeBackend {
    /// 加载后端 DLL 并校验 ABI 版本等于 2。只接受绝对路径，不走系统搜索路径。
    ///
    /// # Safety
    /// 调用方须确保目标 DLL 遵循 MediaTools ABI v2 约定。
    pub unsafe fn load(path: &Path) -> Result<Self, BackendError> {
        if !path.is_absolute() {
            return Err(BackendError::Load(format!(
                "只允许用绝对路径加载 DLL：{}",
                path.display()
            )));
        }
        if !path.is_file() {
            return Err(BackendError::Load(format!(
                "找不到后端 DLL：{}",
                path.display()
            )));
        }
        let library = unsafe { Library::new(path) }
            .map_err(|e| BackendError::Load(format!("加载 {} 失败：{e}", path.display())))?;

        let abi_version: AbiVersionFn = unsafe {
            *library
                .get::<AbiVersionFn>(b"mt_backend_abi_version\0")
                .map_err(|e| BackendError::Load(format!("缺少 mt_backend_abi_version：{e}")))?
        };
        let actual_version = unsafe { abi_version() };
        if actual_version != API_VERSION {
            return Err(BackendError::Load(format!(
                "ABI 版本不匹配：期望 {API_VERSION}，实际 {actual_version}"
            )));
        }

        let execute_progress: ExecuteProgressFn = unsafe {
            *library
                .get::<ExecuteProgressFn>(b"mt_backend_execute_progress\0")
                .map_err(|e| BackendError::Load(format!("缺少 mt_backend_execute_progress：{e}")))?
        };
        let free_buffer: FreeBufferFn = unsafe {
            *library
                .get::<FreeBufferFn>(b"mt_backend_free_buffer\0")
                .map_err(|e| BackendError::Load(format!("缺少 mt_backend_free_buffer：{e}")))?
        };
        let copy_frame: CopyFrameFn = unsafe {
            *library
                .get::<CopyFrameFn>(b"mt_backend_copy_frame\0")
                .map_err(|e| BackendError::Load(format!("缺少 mt_backend_copy_frame：{e}")))?
        };
        let render_lut_rgba: Option<RenderLutRgbaFn> = unsafe {
            library
                .get::<RenderLutRgbaFn>(b"mt_backend_render_lut_rgba\0")
                .ok()
                .map(|s| *s)
        };

        Ok(Self {
            execute_progress,
            free_buffer,
            copy_frame,
            render_lut_rgba,
            _library: library,
        })
    }
}

impl Backend for NativeBackend {
    fn call_raw(
        &self,
        op: &str,
        payload: Value,
        binary: &[u8],
        ctl: &CallControl<'_>,
    ) -> Result<Value, BackendError> {
        let envelope = RequestEnvelope {
            api_version: API_VERSION,
            operation: op,
            payload: &payload,
        };
        let request_bytes = serde_json::to_vec(&envelope)
            .map_err(|e| BackendError::Protocol(format!("编码请求信封失败：{e}")))?;

        let (bin_ptr, bin_len) = if binary.is_empty() {
            (ptr::null(), 0)
        } else {
            (binary.as_ptr(), binary.len())
        };

        let ctx = CallbackContext {
            cancel: &ctl.cancel,
            progress: ctl.progress,
            failed: AtomicBool::new(false),
        };
        let progress_cb: Option<ProgressCallback> = if ctl.progress.is_some() {
            Some(on_progress)
        } else {
            None
        };

        let mut response_ptr: *mut u8 = ptr::null_mut();
        let mut response_len: usize = 0;

        let status = unsafe {
            (self.execute_progress)(
                request_bytes.as_ptr(),
                request_bytes.len(),
                bin_ptr,
                bin_len,
                Some(on_cancel),
                (&ctx as *const CallbackContext<'_>) as *mut c_void,
                progress_cb,
                &mut response_ptr,
                &mut response_len,
            )
        };

        // RAII 守卫确保无论后续成功、解析失败还是错误分支，均恰好释放一次缓冲区。
        let _guard = BufferGuard {
            ptr: response_ptr,
            len: response_len,
            free: self.free_buffer,
        };

        let copied_bytes = if !response_ptr.is_null() && response_len > 0 {
            unsafe { slice::from_raw_parts(response_ptr, response_len) }.to_vec()
        } else {
            Vec::new()
        };
        drop(_guard);

        if ctx.failed.load(Ordering::SeqCst) {
            return Err(BackendError::Callback);
        }
        if status != 0 {
            return Err(BackendError::Status(status));
        }
        if copied_bytes.is_empty() {
            return Err(BackendError::Protocol("后端返回空响应缓冲区".to_string()));
        }

        let response: ResponseEnvelope = serde_json::from_slice(&copied_bytes)
            .map_err(|e| BackendError::Protocol(format!("解析响应信封失败：{e}")))?;

        if response.api_version != API_VERSION {
            return Err(BackendError::Protocol(format!(
                "响应 API 版本不匹配：期望 {API_VERSION}，实际 {}",
                response.api_version
            )));
        }

        if response.success {
            Ok(response.payload.unwrap_or(Value::Null))
        } else if response.cancelled {
            Err(BackendError::Cancelled {
                partial: response.payload,
            })
        } else if response.timed_out {
            Err(BackendError::TimedOut {
                partial: response.payload,
            })
        } else {
            Err(BackendError::Failed {
                message: response
                    .error
                    .unwrap_or_else(|| "后端执行失败。".to_string()),
                partial: response.payload,
            })
        }
    }

    fn copy_session_frame(&self, session: NonZeroU64, rgba: &mut [u8]) -> Result<(), BackendError> {
        FrameBackend::copy_frame(self, session, rgba)
    }

    fn render_lut_rgba_cpu(
        &self,
        pixels: &mut [u8],
        values_rgb_f32: &[f32],
        size: u32,
        domain: [f32; 6],
        strength: f32,
        flags: u32,
        cancel: &CancelToken,
    ) -> Result<(), BackendError> {
        let Some(func) = self.render_lut_rgba else {
            return Err(BackendError::Protocol(
                "后端 DLL 未导出 mt_backend_render_lut_rgba".to_string(),
            ));
        };
        if pixels.is_empty() || values_rgb_f32.is_empty() {
            return Err(BackendError::Status(-1));
        }
        let ctx = CallbackContext {
            cancel,
            progress: None,
            failed: AtomicBool::new(false),
        };
        let values_bytes_len = std::mem::size_of_val(values_rgb_f32);
        let code = unsafe {
            func(
                pixels.as_mut_ptr(),
                pixels.len(),
                values_rgb_f32.as_ptr().cast::<u8>(),
                values_bytes_len,
                size,
                &domain as *const [f32; 6],
                strength,
                flags,
                Some(on_cancel),
                (&ctx as *const CallbackContext<'_>) as *mut c_void,
            )
        };
        match code {
            0 => Ok(()),
            1 => Err(BackendError::Cancelled { partial: None }),
            other => Err(BackendError::Status(other)),
        }
    }
}

impl FrameBackend for NativeBackend {
    fn copy_frame(&self, session: NonZeroU64, rgba: &mut [u8]) -> Result<(), BackendError> {
        if rgba.is_empty() {
            return Err(BackendError::Status(-1));
        }
        let code = unsafe { (self.copy_frame)(session.get(), rgba.as_mut_ptr(), rgba.len()) };
        if code == 0 {
            Ok(())
        } else {
            Err(BackendError::Status(code))
        }
    }
}

/// 按 FOUNDATION §2.2 查找后端 DLL：主程序所在目录优先；调试构建允许 `MT_BACKEND_DLL`。
pub fn find_dll_path() -> Result<PathBuf, BackendError> {
    if cfg!(debug_assertions)
        && let Ok(env_path) = std::env::var("MT_BACKEND_DLL")
    {
        let trimmed = env_path.trim();
        if !trimmed.is_empty() {
            let p = PathBuf::from(trimmed);
            if p.is_absolute() && p.is_file() {
                return Ok(p);
            }
            return Err(BackendError::Load(format!(
                "环境变量 MT_BACKEND_DLL 无效或不是绝对路径文件：{trimmed}"
            )));
        }
    }
    let exe = std::env::current_exe()
        .map_err(|e| BackendError::Load(format!("无法获取主程序路径：{e}")))?;
    let dir = exe
        .parent()
        .ok_or_else(|| BackendError::Load("主程序缺少父目录".to_string()))?;
    let candidate = dir.join("rust_lut_backend.dll");
    if candidate.is_file() {
        Ok(candidate)
    } else {
        Err(BackendError::Load(format!(
            "主程序目录未找到 rust_lut_backend.dll：{}",
            candidate.display()
        )))
    }
}

impl NativeBackend {
    /// 安全封装：加载指定路径的 `rust_lut_backend.dll` 并校验 ABI 版本等于 2。
    pub fn load_verified(path: &Path) -> Result<Self, BackendError> {
        // SAFETY: 本模块负责校验 ABI=2 与导出符号签名，外部 crate 无需直接写 unsafe。
        unsafe { Self::load(path) }
    }
}
