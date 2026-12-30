#![allow(unsafe_code)]

pub mod control;
pub mod error;
pub mod fake;
pub mod ffi;

pub use control::{CallControl, CancelToken};
pub use error::BackendError;
pub use fake::FakeBackend;
pub use ffi::{NativeBackend, find_dll_path};

use mt_contract::Operation;
use serde_json::Value;
use std::num::NonZeroU64;

pub trait Backend: Send + Sync {
    fn call_raw(
        &self,
        op: &str,
        payload: Value,
        binary: &[u8],
        ctl: &CallControl<'_>,
    ) -> Result<Value, BackendError>;
}

/// 类型化调用，为所有 `Backend`（含 `dyn Backend`）自动实现。
pub trait BackendExt: Backend {
    fn call<O: Operation>(
        &self,
        request: &O::Request,
        ctl: &CallControl<'_>,
    ) -> Result<O::Response, BackendError> {
        let payload = serde_json::to_value(request)
            .map_err(|e| BackendError::Protocol(format!("序列化请求失败：{e}")))?;
        let raw = self.call_raw(O::NAME, payload, &[], ctl)?;
        serde_json::from_value(raw)
            .map_err(|e| BackendError::Protocol(format!("反序列化响应失败（{}）：{e}", O::NAME)))
    }
}

impl<T: Backend + ?Sized> BackendExt for T {}

/// 播放器帧拷贝通道（地基定义并实现，分离 LUT 页接入）。
pub trait FrameBackend: Send + Sync {
    fn copy_frame(&self, session: NonZeroU64, rgba: &mut [u8]) -> Result<(), BackendError>;
}
