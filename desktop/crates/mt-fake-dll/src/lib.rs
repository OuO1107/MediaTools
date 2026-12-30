#![allow(unsafe_code)]

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::ffi::c_void;
use std::ptr;
use std::slice;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::thread;

const API_VERSION: u32 = 2;

static ACTIVE_BUFFERS: AtomicUsize = AtomicUsize::new(0);

type CancelCallback = unsafe extern "C" fn(context: *mut c_void) -> i32;
type ProgressCallback =
    unsafe extern "C" fn(context: *mut c_void, json: *const u8, len: usize) -> i32;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Request {
    api_version: u32,
    operation: String,
    payload: Value,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Response {
    api_version: u32,
    success: bool,
    cancelled: bool,
    timed_out: bool,
    error: Option<String>,
    payload: Option<Value>,
}

#[unsafe(no_mangle)]
pub extern "C" fn mt_backend_abi_version() -> u32 {
    API_VERSION
}

#[unsafe(no_mangle)]
pub extern "C" fn mt_fake_active_buffers() -> usize {
    ACTIVE_BUFFERS.load(Ordering::SeqCst)
}

/// 释放假 DLL 分配的响应缓冲区。
///
/// # Safety
/// `buffer_ptr` 与 `buffer_len` 必须来自本假 DLL 返回且尚未释放。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_free_buffer(buffer_ptr: *mut u8, buffer_len: usize) {
    if buffer_ptr.is_null() {
        return;
    }
    let raw_slice = ptr::slice_from_raw_parts_mut(buffer_ptr, buffer_len);
    unsafe {
        drop(Box::from_raw(raw_slice));
    }
    ACTIVE_BUFFERS.fetch_sub(1, Ordering::SeqCst);
}

/// 将假帧写入调用方缓冲区。
///
/// # Safety
/// `destination` 必须指向长度至少为 `byte_length` 的可写内存。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_copy_frame(
    session_id: u64,
    destination: *mut u8,
    byte_length: usize,
) -> i32 {
    if destination.is_null() || byte_length == 0 {
        return -1;
    }
    if session_id == 999 {
        return -2;
    }
    let out = unsafe { slice::from_raw_parts_mut(destination, byte_length) };
    for (idx, byte) in out.iter_mut().enumerate() {
        *byte = ((idx as u64).wrapping_add(session_id) & 0xff) as u8;
    }
    0
}

/// 执行假 JSON 请求。
///
/// # Safety
/// 指针与长度须满足 C ABI 约定。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_execute_json(
    request_ptr: *const u8,
    request_len: usize,
    binary_ptr: *const u8,
    binary_len: usize,
    cancel_callback: Option<CancelCallback>,
    cancel_context: *mut c_void,
    response_ptr: *mut *mut u8,
    response_len: *mut usize,
) -> i32 {
    unsafe {
        mt_backend_execute_progress(
            request_ptr,
            request_len,
            binary_ptr,
            binary_len,
            cancel_callback,
            cancel_context,
            None,
            response_ptr,
            response_len,
        )
    }
}

/// 执行带进度回调的假 JSON 请求。
///
/// # Safety
/// 指针、长度与回调上下文须满足 C ABI 约定。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_execute_progress(
    request_ptr: *const u8,
    request_len: usize,
    binary_ptr: *const u8,
    binary_len: usize,
    cancel_callback: Option<CancelCallback>,
    cancel_context: *mut c_void,
    progress_callback: Option<ProgressCallback>,
    response_ptr: *mut *mut u8,
    response_len: *mut usize,
) -> i32 {
    if response_ptr.is_null() || response_len.is_null() {
        return -1;
    }
    unsafe {
        *response_ptr = ptr::null_mut();
        *response_len = 0;
    }
    if binary_len == 0 && !binary_ptr.is_null() {
        // 规则 2：空二进制必须传空指针 + 长度 0。
        return -30;
    }

    let req_bytes = unsafe { slice::from_raw_parts(request_ptr, request_len) };
    let req: Request = match serde_json::from_slice(req_bytes) {
        Ok(r) => r,
        Err(e) => {
            return write_response(
                Response {
                    api_version: API_VERSION,
                    success: false,
                    cancelled: false,
                    timed_out: false,
                    error: Some(format!("bad request: {e}")),
                    payload: None,
                },
                response_ptr,
                response_len,
            );
        }
    };

    if let Some(cb) = cancel_callback {
        match unsafe { cb(cancel_context) } {
            1 => {
                return write_response(
                    Response {
                        api_version: API_VERSION,
                        success: false,
                        cancelled: true,
                        timed_out: false,
                        error: Some("操作已取消。".into()),
                        payload: Some(json!({"partial": "before"})),
                    },
                    response_ptr,
                    response_len,
                );
            }
            2 => {
                return write_response(
                    Response {
                        api_version: API_VERSION,
                        success: false,
                        cancelled: false,
                        timed_out: true,
                        error: Some("操作超时。".into()),
                        payload: Some(json!({"partial": "timeout"})),
                    },
                    response_ptr,
                    response_len,
                );
            }
            _ => {}
        }
    }

    let response = match req.operation.as_str() {
        "fake.echo" => {
            let bin_sum: u64 = if binary_len == 0 {
                0
            } else {
                unsafe { slice::from_raw_parts(binary_ptr, binary_len) }
                    .iter()
                    .map(|b| *b as u64)
                    .sum()
            };
            Response {
                api_version: req.api_version,
                success: true,
                cancelled: false,
                timed_out: false,
                error: None,
                payload: Some(json!({
                    "echo": req.payload,
                    "binaryLen": binary_len,
                    "binarySum": bin_sum,
                })),
            }
        }
        "fake.partial.batch" => Response {
            api_version: API_VERSION,
            success: false,
            cancelled: false,
            timed_out: false,
            error: Some("部分失败".into()),
            payload: Some(json!({
                "workerThreads": 2,
                "items": [
                    {"index": 0, "ok": true, "data": {"name": "中文成功"}},
                    {"index": 1, "ok": false, "error": "损坏"}
                ]
            })),
        },
        "fake.parallel.progress" => {
            let ctx_addr = cancel_context as usize;
            let mut handles = Vec::new();
            for tid in 0..4usize {
                handles.push(thread::spawn(move || {
                    if let Some(cb) = progress_callback {
                        for step in 0..5usize {
                            let msg = format!("{{\"thread\":{tid},\"step\":{step}}}");
                            let rc =
                                unsafe { cb(ctx_addr as *mut c_void, msg.as_ptr(), msg.len()) };
                            if rc != 0 {
                                return rc;
                            }
                        }
                    }
                    0
                }));
            }
            let mut worst = 0;
            for h in handles {
                let rc = h.join().unwrap_or(3);
                if rc != 0 && worst == 0 {
                    worst = rc;
                }
            }
            Response {
                api_version: API_VERSION,
                success: worst == 0,
                cancelled: worst == 1,
                timed_out: worst == 2,
                error: (worst != 0).then(|| format!("callback status {worst}")),
                payload: Some(json!({"reported": 20})),
            }
        }
        "fake.bad.progress.json" => {
            if let Some(cb) = progress_callback {
                let bad = b"{not-json";
                let rc = unsafe { cb(cancel_context, bad.as_ptr(), bad.len()) };
                Response {
                    api_version: API_VERSION,
                    success: false,
                    cancelled: false,
                    timed_out: false,
                    error: Some(format!("status={rc}")),
                    payload: None,
                }
            } else {
                Response {
                    api_version: API_VERSION,
                    success: true,
                    cancelled: false,
                    timed_out: false,
                    error: None,
                    payload: Some(json!({})),
                }
            }
        }
        "fake.status.error" => {
            let _ = write_response(
                Response {
                    api_version: API_VERSION,
                    success: false,
                    cancelled: false,
                    timed_out: false,
                    error: Some("allocated even on non-zero status".into()),
                    payload: None,
                },
                response_ptr,
                response_len,
            );
            return -9;
        }
        other => Response {
            api_version: API_VERSION,
            success: false,
            cancelled: false,
            timed_out: false,
            error: Some(format!("未知后端操作：{other}")),
            payload: None,
        },
    };

    write_response(response, response_ptr, response_len)
}

fn write_response(response: Response, response_ptr: *mut *mut u8, response_len: *mut usize) -> i32 {
    let Ok(bytes) = serde_json::to_vec(&response) else {
        return -4;
    };
    let mut boxed = bytes.into_boxed_slice();
    unsafe {
        *response_len = boxed.len();
        *response_ptr = boxed.as_mut_ptr();
    }
    let _ = Box::into_raw(boxed);
    ACTIVE_BUFFERS.fetch_add(1, Ordering::SeqCst);
    0
}
