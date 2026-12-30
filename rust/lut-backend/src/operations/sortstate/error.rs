pub(crate) type R<T> = Result<T, Err>;

#[derive(Debug, Clone)]
pub(crate) enum Err {
    Io(String),
    Manifest(String, String),
    Arg(String, String),
    Invalid(String),
    Cancel(String),
    Unauthorized(String),
    Win32(u32, String),
    Json(String),
    NotSupported(String),
}

fn b64(input: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity((input.len() + 2) / 3 * 4);
    let mut i = 0;
    while i < input.len() {
        let b0 = input[i] as u32;
        let b1 = if i + 1 < input.len() { input[i + 1] as u32 } else { 0 };
        let b2 = if i + 2 < input.len() { input[i + 2] as u32 } else { 0 };
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((triple >> 18) & 63) as usize] as char);
        out.push(TABLE[((triple >> 12) & 63) as usize] as char);
        if i + 1 < input.len() { out.push(TABLE[((triple >> 6) & 63) as usize] as char); } else { out.push('='); }
        if i + 2 < input.len() { out.push(TABLE[(triple & 63) as usize] as char); } else { out.push('='); }
        i += 3;
    }
    out
}

impl Err {
    pub(crate) fn message(&self) -> &str {
        match self {
            Err::Io(m) | Err::Manifest(m, _) | Err::Arg(m, _) | Err::Invalid(m) | Err::Cancel(m)
            | Err::Unauthorized(m) | Err::Win32(_, m) | Err::Json(m) | Err::NotSupported(m) => m,
        }
    }
    pub(crate) fn encode(&self) -> String {
        let (tag, arg, path) = match self {
            Err::Io(m) => ("io", String::new(), String::new()),
            Err::Manifest(m, p) => ("manifest", String::new(), p.clone()),
            Err::Arg(m, a) => ("arg", a.clone(), String::new()),
            Err::Invalid(m) => ("invalid", String::new(), String::new()),
            Err::Cancel(m) => ("cancel", String::new(), String::new()),
            Err::Unauthorized(m) => ("unauthorized", String::new(), String::new()),
            Err::Win32(c, _) => ("win32", c.to_string(), String::new()),
            Err::Json(m) => ("json", String::new(), String::new()),
            Err::NotSupported(m) => ("notsupported", String::new(), String::new()),
        };
        let _ = match self { Err::Io(m) | Err::Manifest(m, _) | Err::Arg(m, _) | Err::Invalid(m) | Err::Cancel(m)
            | Err::Unauthorized(m) | Err::Win32(_, m) | Err::Json(m) | Err::NotSupported(m) => m };
        format!("SS|{}|{}|{}|{}", tag, arg, b64(self.message().as_bytes()), b64(path.as_bytes()))
    }
}

pub(crate) fn io<S: Into<String>>(msg: S) -> Err { Err::Io(msg.into()) }
pub(crate) fn manifest<S: Into<String>, P: Into<String>>(msg: S, path: P) -> Err { Err::Manifest(msg.into(), path.into()) }
pub(crate) fn arg<S: Into<String>, P: Into<String>>(msg: S, param: P) -> Err { Err::Arg(msg.into(), param.into()) }
pub(crate) fn invalid<S: Into<String>>(msg: S) -> Err { Err::Invalid(msg.into()) }
pub(crate) fn unauthorized<S: Into<String>>(msg: S) -> Err { Err::Unauthorized(msg.into()) }
pub(crate) fn win32<S: Into<String>>(code: u32, msg: S) -> Err { Err::Win32(code, msg.into()) }
pub(crate) fn json<S: Into<String>>(msg: S) -> Err { Err::Json(msg.into()) }
pub(crate) fn not_supported<S: Into<String>>(msg: S) -> Err { Err::NotSupported(msg.into()) }
