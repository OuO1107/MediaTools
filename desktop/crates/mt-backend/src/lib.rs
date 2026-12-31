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

    /// 从后端播放会话拷贝当前 RGBA8 帧到调用方缓冲（默认未实现，真 DLL 与假测试可覆写）。
    fn copy_session_frame(
        &self,
        _session: NonZeroU64,
        _rgba: &mut [u8],
    ) -> Result<(), BackendError> {
        Err(BackendError::Protocol(
            "当前后端未支持帧拷贝通道".to_string(),
        ))
    }

    /// 原地执行后端 CPU 3D LUT 渲染（`flags`: bit 0 预乘 BGRA，bit 1 FMA；仅作对照/兜底，主路走 GPU D3D11）。
    #[allow(clippy::too_many_arguments)]
    fn render_lut_rgba_cpu(
        &self,
        _pixels: &mut [u8],
        _values_rgb_f32: &[f32],
        _size: u32,
        _domain: [f32; 6],
        _strength: f32,
        _flags: u32,
        _cancel: &CancelToken,
    ) -> Result<(), BackendError> {
        Err(BackendError::Protocol(
            "当前后端未支持 CPU LUT 原地渲染".to_string(),
        ))
    }
}

/// 类型化调用，为所有 `Backend`（含 `dyn Backend`）自动实现。
pub trait BackendExt: Backend {
    fn call<O: Operation>(
        &self,
        request: &O::Request,
        ctl: &CallControl<'_>,
    ) -> Result<O::Response, BackendError> {
        self.call_binary::<O>(request, &[], ctl)
    }

    fn call_binary<O: Operation>(
        &self,
        request: &O::Request,
        binary: &[u8],
        ctl: &CallControl<'_>,
    ) -> Result<O::Response, BackendError> {
        let payload = serde_json::to_value(request)
            .map_err(|e| BackendError::Protocol(format!("序列化请求失败：{e}")))?;
        let raw = self.call_raw(O::NAME, payload, binary, ctl)?;
        serde_json::from_value(raw)
            .map_err(|e| BackendError::Protocol(format!("反序列化响应失败（{}）：{e}", O::NAME)))
    }
}

impl<T: Backend + ?Sized> BackendExt for T {}

/// 播放器帧拷贝通道（地基定义并实现，分离 LUT 页接入）。
pub trait FrameBackend: Send + Sync {
    fn copy_frame(&self, session: NonZeroU64, rgba: &mut [u8]) -> Result<(), BackendError>;
}
