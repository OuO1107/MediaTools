//! LUT 非播放器服务（CUBE 解析/内置表/重采样/导出/目录缓存/预览映射/抽帧/拆解）。
//! 全部操作使用私有命名空间 `lutcube.*`，由 C# 服务层薄包装调用。

mod cube;
mod dircache;
mod frame;
mod mapper;
mod quick;
mod resample;
mod split;

use crate::{Cancellation, Handler, ProcessingError};
use serde_json::{Map, Value};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("lutcube.cube.load", cube::op_load),
    ("lutcube.cube.tryreadgridsize", cube::op_try_read_grid_size),
    ("lutcube.cube.validdomain", cube::op_valid_domain),
    ("lutcube.builtin.build", cube::op_builtin_build),
    ("lutcube.builtin.ensure", cube::op_builtin_ensure),
    ("lutcube.builtin.match", cube::op_builtin_match),
    ("lutcube.mapper.map", mapper::op_map),
    ("lutcube.mapper.normalizemode", mapper::op_normalize_mode),
    ("lutcube.sizing.resolve", quick::op_sizing_resolve),
    ("lutcube.sizing.buildfilter", quick::op_sizing_build_filter),
    ("lutcube.sizing.buildcontainfilter", quick::op_sizing_build_contain_filter),
    ("lutcube.sizing.normalizefps", quick::op_sizing_normalize_fps),
    ("lutcube.drop.classify", quick::op_drop_classify),
    ("lutcube.drop.plan", quick::op_drop_plan),
    ("lutcube.dircache.normalizeroot", dircache::op_normalize_root),
    ("lutcube.dircache.trystat", dircache::op_try_stat),
    ("lutcube.dircache.matchesfile", dircache::op_matches_file),
    ("lutcube.dircache.load", dircache::op_load),
    ("lutcube.dircache.save", dircache::op_save),
    ("lutcube.dircache.clear", dircache::op_clear),
    ("lutcube.frame.clamp", frame::op_clamp),
    ("lutcube.frame.describe", frame::op_describe),
    ("lutcube.frame.plan", frame::op_plan),
    ("lutcube.frame.arguments", frame::op_arguments),
    ("lutcube.frame.isvalidpng", frame::op_is_valid_png),
    ("lutcube.frame.extract", frame::op_extract),
    ("lutcube.resampler.parsegrid", resample::op_parse_grid),
    ("lutcube.resampler.validateoptions", resample::op_validate_options),
    ("lutcube.resampler.validatelut", resample::op_validate_lut),
    ("lutcube.resampler.samplenormalized", resample::op_sample_normalized),
    ("lutcube.resampler.sample", resample::op_sample),
    ("lutcube.resampler.resample", resample::op_resample),
    ("lutcube.resampler.writecube", resample::op_write_cube),
    ("lutcube.resampler.verify", resample::op_verify),
    ("lutcube.split.validate", split::op_validate),
    ("lutcube.split.suggestedfilename", split::op_suggested_file_name),
    ("lutcube.split.quote", split::op_quote),
    ("lutcube.split.title", split::op_title),
    ("lutcube.split.modelabel", split::op_mode_label),
];

pub(crate) struct OpError {
    pub code: &'static str,
    pub param: String,
    pub message: String,
}

impl OpError {
    pub fn new(code: &'static str, message: impl Into<String>) -> Self {
        Self { code, param: String::new(), message: message.into() }
    }
    pub fn arg(param: &str, message: impl Into<String>) -> Self {
        Self { code: "A", param: param.to_string(), message: message.into() }
    }
    pub fn io_code(err: &std::io::Error) -> &'static str {
        if err.kind() == std::io::ErrorKind::PermissionDenied { "U" } else { "IO" }
    }
    pub fn io(err: std::io::Error) -> Self {
        Self { code: Self::io_code(&err), param: String::new(), message: err.to_string() }
    }
}

pub(crate) type OpResult<T> = Result<T, OpError>;

pub(crate) fn wrap(result: OpResult<Value>) -> Result<Value, ProcessingError> {
    result.map_err(|e| ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message)))
}

pub(crate) fn payload_obj(payload: &Value) -> OpResult<&Map<String, Value>> {
    payload.as_object().ok_or_else(|| OpError::new("A", "payload 必须是对象。"))
}

pub(crate) fn req_str<'a>(p: &'a Map<String, Value>, key: &str) -> OpResult<&'a str> {
    p.get(key).and_then(Value::as_str).ok_or_else(|| OpError::new("A", format!("缺少参数字符串 {key}。")))
}

pub(crate) fn opt_str<'a>(p: &'a Map<String, Value>, key: &str) -> Option<&'a str> {
    p.get(key).and_then(Value::as_str)
}

pub(crate) fn req_i64(p: &Map<String, Value>, key: &str) -> OpResult<i64> {
    p.get(key).and_then(Value::as_i64).ok_or_else(|| OpError::new("A", format!("缺少整数参数 {key}。")))
}

pub(crate) fn opt_i64(p: &Map<String, Value>, key: &str) -> Option<i64> {
    p.get(key).and_then(Value::as_i64)
}

pub(crate) fn req_f64(p: &Map<String, Value>, key: &str) -> OpResult<f64> {
    p.get(key).and_then(Value::as_f64).ok_or_else(|| OpError::new("A", format!("缺少数值参数 {key}。")))
}

pub(crate) fn opt_f64(p: &Map<String, Value>, key: &str) -> Option<f64> {
    p.get(key).and_then(Value::as_f64)
}

pub(crate) fn opt_bool(p: &Map<String, Value>, key: &str, default: bool) -> bool {
    p.get(key).and_then(Value::as_bool).unwrap_or(default)
}

pub(crate) fn req_bool(p: &Map<String, Value>, key: &str) -> OpResult<bool> {
    p.get(key).and_then(Value::as_bool).ok_or_else(|| OpError::new("A", format!("缺少布尔参数 {key}。")))
}

pub(crate) fn req_f64_array<const N: usize>(p: &Map<String, Value>, key: &str) -> OpResult<[f64; N]> {
    let arr = p.get(key).and_then(Value::as_array).ok_or_else(|| OpError::new("A", format!("缺少数组参数 {key}。")))?;
    if arr.len() != N {
        return Err(OpError::new("A", format!("数组参数 {key} 长度无效。")));
    }
    let mut out = [0.0f64; N];
    for (i, v) in arr.iter().enumerate() {
        out[i] = v.as_f64().ok_or_else(|| OpError::new("A", format!("数组参数 {key} 含非数值。")))?;
    }
    Ok(out)
}

// ---- base64（无外部依赖） ----
const B64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub(crate) fn b64_encode(data: &[u8]) -> String {
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = *chunk.get(1).unwrap_or(&0) as u32;
        let b2 = *chunk.get(2).unwrap_or(&0) as u32;
        let n = (b0 << 16) | (b1 << 8) | b2;
        out.push(B64[((n >> 18) & 63) as usize] as char);
        out.push(B64[((n >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 { B64[((n >> 6) & 63) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { B64[(n & 63) as usize] as char } else { '=' });
    }
    out
}

pub(crate) fn f32s_to_b64(data: &[f32]) -> String {
    let mut bytes = Vec::with_capacity(data.len() * 4);
    for v in data {
        bytes.extend_from_slice(&v.to_le_bytes());
    }
    b64_encode(&bytes)
}

pub(crate) fn f64s_to_b64(data: &[f64]) -> String {
    let mut bytes = Vec::with_capacity(data.len() * 8);
    for v in data {
        bytes.extend_from_slice(&v.to_le_bytes());
    }
    b64_encode(&bytes)
}

pub(crate) fn bytes_to_f64(binary: &[u8]) -> OpResult<Vec<f64>> {
    if binary.len() % 8 != 0 {
        return Err(OpError::new("A", "二进制采样数据长度无效。"));
    }
    Ok(binary.chunks_exact(8).map(|c| f64::from_le_bytes(c.try_into().unwrap())).collect())
}

pub(crate) fn bytes_to_f32(binary: &[u8]) -> OpResult<Vec<f32>> {
    if binary.len() % 4 != 0 {
        return Err(OpError::new("A", "二进制采样数据长度无效。"));
    }
    Ok(binary.chunks_exact(4).map(|c| f32::from_le_bytes(c.try_into().unwrap())).collect())
}

pub(crate) fn validate_domain_double(min: [f64; 3], max: [f64; 3], require_float: bool) -> bool {
    if !min.iter().all(|v| v.is_finite()) || !max.iter().all(|v| v.is_finite()) {
        return false;
    }
    let mut spans = [0.0f64; 3];
    for i in 0..3 {
        let d = max[i] - min[i];
        if d <= 0.0 || !d.is_finite() || !(1.0 / d).is_finite() {
            return false;
        }
        spans[i] = d;
    }
    if require_float {
        let min_f: Vec<f32> = min.iter().map(|v| *v as f32).collect();
        let max_f: Vec<f32> = max.iter().map(|v| *v as f32).collect();
        if !min_f.iter().all(|v| v.is_finite()) || !max_f.iter().all(|v| v.is_finite()) {
            return false;
        }
        for i in 0..3 {
            let d = max_f[i] - min_f[i];
            if !(d > 0.0) || !d.is_finite() || !(1.0f32 / d).is_finite() {
                return false;
            }
        }
    }
    true
}

pub(crate) fn validate_domain_vector(min: [f32; 3], max: [f32; 3]) -> bool {
    if !min.iter().all(|v| v.is_finite()) || !max.iter().all(|v| v.is_finite()) {
        return false;
    }
    for i in 0..3 {
        let d = max[i] - min[i];
        if !(d > 0.0) || !d.is_finite() || !(1.0f32 / d).is_finite() {
            return false;
        }
    }
    true
}

/// 生成 32 位小写十六进制 GUID（无连字符），用于临时文件名。
pub(crate) fn new_guid_n() -> String {
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::time::{SystemTime, UNIX_EPOCH};
    static COUNTER: AtomicU64 = AtomicU64::new(1);
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
    let c = COUNTER.fetch_add(1, Ordering::Relaxed) as u128;
    let mut hi = (nanos ^ ((c as u128) << 64) ^ 0x9e3779b97f4a7c15u128) as u64;
    let mut lo = (nanos as u64).rotate_left(29) ^ (c as u64).rotate_left(17) ^ 0xd1b54a32d192ed03u64;
    hi ^= hi >> 33;
    hi = hi.wrapping_mul(0xff51afd7ed558ccd);
    hi ^= hi >> 33;
    lo ^= lo >> 33;
    lo = lo.wrapping_mul(0xc4ceb9fe1a85ec53);
    lo ^= lo >> 33;
    format!("{hi:016x}{lo:016x}")
}

/// C# 风格全路径（词法规范化，不解析符号链接）。
pub(crate) fn full_path(path: &str) -> String {
    let trimmed = path.trim();
    let input = if trimmed.is_empty() { path } else { trimmed };
    // 处理 ~ 展开由调用方完成；这里只做绝对化。
    match std::path::absolute(input) {
        Ok(p) => {
            let s = p.to_string_lossy().into_owned();
            if s.starts_with(r"\\?\UNC\") {
                format!(r"\\{}", &s[8..])
            } else if let Some(rest) = s.strip_prefix(r"\\?\") {
                rest.to_string()
            } else {
                s
            }
        }
        Err(_) => input.to_string(),
    }
}

pub(crate) fn eq_ignore_case(a: &str, b: &str) -> bool {
    a.to_lowercase() == b.to_lowercase()
}

/// 模拟 C# `Path.GetFileName`：仅按 Windows 分隔符取最后一段。
pub(crate) fn file_name(path: &str) -> String {
    let idx = path.rfind(['/', '\\']);
    match idx {
        Some(i) => path[i + 1..].to_string(),
        None => path.to_string(),
    }
}

pub(crate) fn file_stem(path: &str) -> String {
    let name = file_name(path);
    let trimmed = name.trim_end_matches([' ', '.']);
    match trimmed.rfind('.') {
        Some(i) if i > 0 => name[..i].to_string(),
        _ => name,
    }
}
