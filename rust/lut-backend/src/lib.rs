//! Versioned native backend dispatcher used by the C# application shell.

use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::ffi::c_void;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr;
use std::slice;

mod media;
mod file_move;
include!(concat!(env!("OUT_DIR"), "/operations.rs"));

const API_VERSION: u32 = 2;

type CancelCallback = unsafe extern "C" fn(context: *mut c_void) -> i32;
type ProgressCallback =
    unsafe extern "C" fn(context: *mut c_void, json: *const u8, len: usize) -> i32;

#[derive(Debug)]
pub(crate) enum ProcessingError {
    Cancelled,
    TimedOut,
    Failure(String),
}

impl From<String> for ProcessingError {
    fn from(value: String) -> Self {
        Self::Failure(value)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BackendRequest {
    api_version: u32,
    operation: String,
    payload: serde_json::Value,
}

pub(crate) type Handler = fn(Value, &[u8], &Cancellation) -> Result<Value, ProcessingError>;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct BackendResponse {
    api_version: u32,
    success: bool,
    cancelled: bool,
    timed_out: bool,
    error: Option<String>,
    payload: Option<Value>,
}

#[derive(Serialize)]
pub(crate) struct ByteProgress {
    pub(crate) bytes: u64,
    pub(crate) total: u64,
}

#[derive(Default)]
pub(crate) struct Cancellation {
    callback: Option<CancelCallback>,
    progress: Option<ProgressCallback>,
    context: usize,
}

impl Cancellation {
    pub(crate) fn check(&self) -> Result<(), ProcessingError> {
        let Some(callback) = self.callback else {
            return Ok(());
        };
        Self::callback_result(unsafe { callback(self.context as *mut c_void) }, "取消")
    }

    pub(crate) fn report(&self, progress: &impl Serialize) -> Result<(), ProcessingError> {
        let Some(callback) = self.progress else {
            return Ok(());
        };
        let bytes = serde_json::to_vec(progress).map_err(|e| format!("进度序列化失败：{e}"))?;
        let status = unsafe { callback(self.context as *mut c_void, bytes.as_ptr(), bytes.len()) };
        Self::callback_result(status, "进度")
    }

    fn callback_result(status: i32, kind: &str) -> Result<(), ProcessingError> {
        match status {
            0 => Ok(()),
            1 => Err(ProcessingError::Cancelled),
            2 => Err(ProcessingError::TimedOut),
            3 => Err(ProcessingError::Failure(format!(
                "{kind}回调发生内部异常。"
            ))),
            status => Err(ProcessingError::Failure(format!(
                "{kind}回调返回未知状态 {status}。"
            ))),
        }
    }
}

/// Returns the major ABI version expected by the C# backend host.
#[unsafe(no_mangle)]
pub extern "C" fn mt_backend_abi_version() -> u32 {
    API_VERSION
}

/// Executes a versioned JSON request with an optional binary byte buffer.
/// The returned byte slice is allocated by this DLL and must be released with
/// `mt_backend_free_buffer`.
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

/// 与 execute_json 共享缓冲区所有权。进度 JSON 只在同步回调期间有效。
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
    if request_len > isize::MAX as usize || (request_ptr.is_null() && request_len > 0) {
        return -2;
    }
    if binary_len > isize::MAX as usize || (binary_ptr.is_null() && binary_len > 0) {
        return -3;
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let request_bytes = if request_len == 0 {
            &[][..]
        } else {
            unsafe { slice::from_raw_parts(request_ptr, request_len) }
        };
        let binary = if binary_len == 0 {
            &[][..]
        } else {
            unsafe { slice::from_raw_parts(binary_ptr, binary_len) }
        };
        let cancellation = Cancellation {
            callback: cancel_callback,
            progress: progress_callback,
            context: cancel_context as usize,
        };
        execute_request(request_bytes, binary, &cancellation)
    }));

    let response = match outcome {
        Ok(Ok(response)) => response,
        Ok(Err(error)) => BackendResponse::new(None, Some(error)),
        Err(_) => BackendResponse::new(
            None,
            Some(ProcessingError::Failure("Rust 后端内部异常。".into())),
        ),
    };
    let response_bytes = match serde_json::to_vec(&response) {
        Ok(bytes) => bytes,
        Err(_) => return -4,
    };
    let mut boxed = response_bytes.into_boxed_slice();
    unsafe {
        *response_len = boxed.len();
        *response_ptr = boxed.as_mut_ptr();
    }
    let _ = Box::into_raw(boxed);
    0
}

/// Releases a response returned by `mt_backend_execute_json`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_free_buffer(buffer_ptr: *mut u8, buffer_len: usize) {
    if buffer_ptr.is_null() {
        return;
    }
    let raw_slice = ptr::slice_from_raw_parts_mut(buffer_ptr, buffer_len);
    unsafe {
        drop(Box::from_raw(raw_slice));
    }
}

impl ProcessingError {
    fn message(&self) -> &str {
        match self {
            Self::Cancelled => "操作已取消。",
            Self::TimedOut => "操作超时。",
            Self::Failure(text) => text,
        }
    }
}

impl BackendResponse {
    fn new(payload: Option<Value>, error: Option<ProcessingError>) -> Self {
        Self {
            api_version: API_VERSION,
            success: error.is_none(),
            cancelled: matches!(error, Some(ProcessingError::Cancelled)),
            timed_out: matches!(error, Some(ProcessingError::TimedOut)),
            error: error.map(|reason| reason.message().to_owned()),
            payload,
        }
    }
}

fn execute_request(
    request_bytes: &[u8],
    binary: &[u8],
    cancellation: &Cancellation,
) -> Result<BackendResponse, ProcessingError> {
    cancellation.check()?;
    let request: BackendRequest = serde_json::from_slice(request_bytes)
        .map_err(|error| ProcessingError::Failure(format!("后端请求 JSON 无效：{error}")))?;
    if request.api_version != API_VERSION {
        return Err(ProcessingError::Failure(format!(
            "后端 API 版本不匹配：请求 {}，当前 {}。",
            request.api_version, API_VERSION
        )));
    }
    let handler = MODULES
        .iter()
        .flat_map(|entries| entries.iter())
        .find(|(name, _)| *name == request.operation)
        .map(|(_, handler)| *handler)
        .ok_or_else(|| ProcessingError::Failure(format!("未知后端操作：{}", request.operation)))?;
    if !request.payload.is_object() {
        return Err(ProcessingError::Failure("payload 必须是对象。".into()));
    }
    let mut count = None;
    if request.operation.ends_with(".batch") {
        let items = request.payload["items"]
            .as_array()
            .ok_or_else(|| ProcessingError::Failure("批次缺少 items。".into()))?;
        if items.is_empty()
            || items
                .iter()
                .enumerate()
                .any(|(i, item)| item["index"].as_u64() != Some(i as u64))
        {
            return Err(ProcessingError::Failure("批次为空或序号不连续。".into()));
        }
        count = Some(items.len());
    }
    let payload = handler(request.payload, binary, cancellation)?;
    let mut failure = cancellation.check().err();
    if let Some(count) = count {
        let items = payload["items"]
            .as_array()
            .filter(|items| items.len() == count)
            .ok_or_else(|| ProcessingError::Failure("批次返回数量错误。".into()))?;
        if failure.is_none() {
            if let Some(item) = items.iter().find(|item| item["ok"] != true) {
                failure = Some(if item["cancelled"] == true {
                    ProcessingError::Cancelled
                } else if item["timedOut"] == true {
                    ProcessingError::TimedOut
                } else {
                    ProcessingError::Failure(item["error"].as_str().unwrap_or("处理失败。").into())
                });
            }
        }
    }
    Ok(BackendResponse::new(Some(payload), failure))
}

pub(crate) fn batch_response(
    results: Vec<Result<Value, ProcessingError>>,
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let items: Vec<_> = results
        .into_iter()
        .enumerate()
        .map(|(index, result)| {
            let (data, error) = match result {
                Ok(data) => (data, None),
                Err(error) => (Value::Null, Some(error)),
            };
            serde_json::json!({
                "index": index, "ok": error.is_none(), "data": data,
                "cancelled": matches!(error, Some(ProcessingError::Cancelled)),
                "timedOut": matches!(error, Some(ProcessingError::TimedOut)),
                "error": error.as_ref().map(ProcessingError::message),
            })
        })
        .collect();
    // 最终停止状态在信封层检查，保留已完成的逐项结果。
    Ok(serde_json::json!({"workerThreads": rayon::current_num_threads(), "items": items}))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    #[test]
    fn registered_operations_have_unique_names() {
        let mut seen = HashSet::new();
        for &(name, _) in MODULES.iter().flat_map(|module| module.iter()) {
            assert!(seen.insert(name), "重复注册 {name}");
            assert!(name.split('.').all(|part| !part.is_empty()
                && part.is_ascii()
                && part == part.to_ascii_lowercase()));
        }
    }

    #[test]
    fn batch_keeps_success_failure_and_stop_reasons_in_input_order() {
        let cancel = Cancellation::default();
        let payload = batch_response(
            vec![
                Ok(serde_json::json!({"size": 7})),
                Err(ProcessingError::Failure("坏数据".into())),
                Err(ProcessingError::Cancelled),
                Err(ProcessingError::TimedOut),
            ],
            &cancel,
        )
        .unwrap();
        let items = payload["items"].as_array().unwrap();
        assert_eq!(items.len(), 4);
        assert_eq!(items[0]["data"]["size"], 7);
        assert_eq!(items[1]["error"], "坏数据");
        assert_eq!(items[2]["cancelled"], true);
        assert_eq!(items[3]["timedOut"], true);
        for (i, item) in items.iter().enumerate() {
            assert_eq!(item["index"], i);
            assert_eq!(item["ok"], i == 0);
        }
    }

    #[test]
    fn parse_timeline_stops_when_cancelled() {
        unsafe extern "C" fn always_cancelled(_context: *mut c_void) -> i32 {
            1
        }
        let cancel = Cancellation {
            callback: Some(always_cancelled),
            progress: None,
            context: 0,
        };
        let request = serde_json::json!({
            "apiVersion": API_VERSION,
            "operation": "resolve.timeline.parse",
            "payload": { "rootJson": "{\"tracks\":[]}" }
        });
        let bytes = serde_json::to_vec(&request).unwrap();
        let outcome = execute_request(&bytes, &[], &cancel);
        assert!(matches!(outcome, Err(ProcessingError::Cancelled)));
    }

    #[test]
    fn invalid_binary_pointer_clears_response_slots() {
        let mut response = ptr::dangling_mut();
        let mut length = usize::MAX;
        let status = unsafe {
            mt_backend_execute_json(
                ptr::null(),
                0,
                ptr::null(),
                4,
                None,
                ptr::null_mut(),
                &mut response,
                &mut length,
            )
        };
        assert_eq!(status, -3);
        assert!(response.is_null());
        assert_eq!(length, 0);
    }
}
