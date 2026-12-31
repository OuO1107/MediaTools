use std::fmt;

/// Error carrying a .NET-style exception kind, message and HRESULT so that
/// diagnostics and transition results can mirror the managed implementation.
#[derive(Debug, Clone)]
pub struct AppError {
    pub kind: &'static str,
    pub message: String,
    pub hresult: u32,
    pub identity: bool,
}

impl AppError {
    pub fn new(kind: &'static str, message: impl Into<String>) -> Self {
        Self {
            kind,
            message: message.into(),
            hresult: 0x8013_1500,
            identity: false,
        }
    }

    pub fn invalid_data(message: impl Into<String>) -> Self {
        Self {
            kind: "System.IO.InvalidDataException",
            message: message.into(),
            hresult: 0x8013_1500,
            identity: false,
        }
    }

    pub fn invalid_operation(message: impl Into<String>) -> Self {
        Self {
            kind: "System.InvalidOperationException",
            message: message.into(),
            hresult: 0x8013_1515,
            identity: false,
        }
    }

    pub fn argument(message: impl Into<String>) -> Self {
        Self {
            kind: "System.ArgumentException",
            message: message.into(),
            hresult: 0x8007_0057,
            identity: false,
        }
    }

    pub fn identity(message: impl Into<String>) -> Self {
        Self {
            kind: "MediaTools.Windows.BossKey.BossKeyIdentityException",
            message: message.into(),
            hresult: 0x8013_1500,
            identity: true,
        }
    }

    pub fn win32(code: u32, message: impl Into<String>) -> Self {
        let base = message.into();
        Self {
            kind: "System.ComponentModel.Win32Exception",
            message: base,
            hresult: 0x8007_0000 | (code & 0xFFFF),
            identity: false,
        }
    }

    pub fn windows(error: &windows::core::Error, context: Option<&str>) -> Self {
        let hr = error.code().0 as u32;
        let code = if (hr & 0xFFFF_0000) == 0x8007_0000 {
            hr & 0xFFFF
        } else {
            hr
        };
        let message = match context {
            Some(prefix) => format!("{prefix}（{code}）"),
            None => format!("{error}"),
        };
        Self {
            kind: "System.ComponentModel.Win32Exception",
            message,
            hresult: hr,
            identity: false,
        }
    }

    pub fn com(error: &windows::core::Error) -> Self {
        let hr = error.code().0 as u32;
        Self {
            kind: "System.Runtime.InteropServices.COMException",
            message: format!("{error}"),
            hresult: hr,
            identity: false,
        }
    }

    pub fn from_io(error: &std::io::Error) -> Self {
        let code = error.raw_os_error().unwrap_or(0) as u32;
        let hresult = if code != 0 {
            0x8007_0000 | (code & 0xFFFF)
        } else {
            0x8000_4005
        };
        Self {
            kind: "System.IO.IOException",
            message: error.to_string(),
            hresult,
            identity: false,
        }
    }

    pub fn to_log_string(&self) -> String {
        format!("{}: {}", self.kind, self.message)
    }
}

impl fmt::Display for AppError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.message)
    }
}

impl std::error::Error for AppError {}

impl From<std::io::Error> for AppError {
    fn from(value: std::io::Error) -> Self {
        Self::from_io(&value)
    }
}

impl From<serde_json::Error> for AppError {
    fn from(value: serde_json::Error) -> Self {
        Self::new("System.Text.Json.JsonException", value.to_string())
    }
}
