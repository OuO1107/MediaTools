//! 与 WinUI 共用 ABI 2 的 automation.* 协议、参数校验和结果封装。
use mt_backend::{Backend, CallControl};
use serde_json::Value;

pub(super) fn invoke(
    backend: &dyn Backend,
    operation: &str,
    payload: Value,
) -> Result<Value, String> {
    backend
        .call_raw(operation, payload, &[], &CallControl::new())
        .map_err(|err| format!("{operation}：{err}"))
}
