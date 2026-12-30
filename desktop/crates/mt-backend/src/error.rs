use serde_json::Value;
use std::fmt;

#[derive(Debug)]
pub enum BackendError {
    /// DLL 缺失、路径非绝对路径、缺导出或 ABI 版本不是 2。
    Load(String),
    /// 导出函数返回非 0 状态码。
    Status(i32),
    /// 请求/响应信封或字段与契约不符。
    Protocol(String),
    /// 进度回调发生 panic 或后端送入无效进度 JSON。
    Callback,
    /// 操作被取消（批次场景保留已完成项）。
    Cancelled { partial: Option<Value> },
    /// 操作超时（批次场景保留已完成项）。
    TimedOut { partial: Option<Value> },
    /// 业务或后端返回失败（批次场景保留已完成项）。
    Failed {
        message: String,
        partial: Option<Value>,
    },
}

impl fmt::Display for BackendError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Load(msg) => write!(f, "加载后端 DLL 失败：{msg}"),
            Self::Status(code) => write!(f, "后端导出函数返回非零状态码：{code}"),
            Self::Protocol(msg) => write!(f, "后端协议错误：{msg}"),
            Self::Callback => write!(f, "后端回调发生异常或进度数据无效"),
            Self::Cancelled { .. } => write!(f, "操作已取消"),
            Self::TimedOut { .. } => write!(f, "操作超时"),
            Self::Failed { message, .. } => write!(f, "{message}"),
        }
    }
}

impl std::error::Error for BackendError {}
