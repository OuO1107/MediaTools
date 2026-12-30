use super::*;
use std::borrow::Cow;
use serde_json::{Value, json};

const MIN_GRID: i64 = 2;
const MAX_GRID: i64 = 256;

fn perr(e: OpError) -> ProcessingError {
    ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))
}

fn failure_id(message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("ID||{}", message.into()))
}

fn failure_arg(param: &str, message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("A|{param}|{}", message.into()))
}

fn failure_range(param: &str, message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("AO|{param}|{}", message.into()))
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum Interp {
    Tetrahedral = 0,
    Trilinear = 1,
    None = 2,
}

impl Interp {
    fn from_i64(v: i64) -> Option<Self> {
        match v {
            0 => Some(Interp::Tetrahedral),
            1 => Some(Interp::Trilinear),
            2 => Some(Interp::None),
            _ => None,
        }
    }
}

struct HpLut<'a> {
    pub size: usize,
    pub values: Cow<'a, [f64]>,
    pub min: [f64; 3],
    pub max: [f64; 3],
}

fn clamp01(v: f64) -> f64 {
    if v < 0.0 {
        0.0
    } else if v > 1.0 {
        1.0
    } else {
        v
    }
}

fn combine4(a: [f64; 3], w0: f64, b: [f64; 3], w1: f64, c: [f64; 3], w2: f64, d: [f64; 3], w3: f64) -> [f64; 3] {
    [
        a[0] * w0 + b[0] * w1 + c[0] * w2 + d[0] * w3,
        a[1] * w0 + b[1] * w1 + c[1] * w2 + d[1] * w3,
        a[2] * w0 + b[2] * w1 + c[2] * w2 + d[2] * w3,
    ]
}

fn lerp(a: [f64; 3], b: [f64; 3], t: f64) -> [f64; 3] {
    [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t]
}

fn node(values: &[f64], index: usize) -> [f64; 3] {
    [values[index * 3], values[index * 3 + 1], values[index * 3 + 2]]
}

/// 返回是否成功；错误通过 Err 抛出（与 C# 抛异常对应）。注意精确命中节点时先返回，不检查 method。
fn sample_normalized(
    lut: &HpLut,
    ur: f64,
    ug: f64,
    ub: f64,
    method_i64: i64,
) -> Result<[f64; 3], ProcessingError> {
    let n = lut.size;
    if !(2..=MAX_GRID as usize).contains(&n) || lut.values.len() != n * n * n * 3 {
        return Err(failure_arg("lut", "LUT 网格点数不匹配。"));
    }
    let last = (n - 1) as i64;
    let x = clamp01(ur) * last as f64;
    let y = clamp01(ug) * last as f64;
    let z = clamp01(ub) * last as f64;
    let i0 = ((x.floor() as i64).min(last)) as usize;
    let j0 = ((y.floor() as i64).min(last)) as usize;
    let k0 = ((z.floor() as i64).min(last)) as usize;
    let i1 = ((i0 as i64 + 1).min(last)) as usize;
    let j1 = ((j0 as i64 + 1).min(last)) as usize;
    let k1 = ((k0 as i64 + 1).min(last)) as usize;
    let fr = x - i0 as f64;
    let fg = y - j0 as f64;
    let fb = z - k0 as f64;
    let n2 = n * n;
    let row00 = k0 * n2 + j0 * n;
    if fr == 0.0 && fg == 0.0 && fb == 0.0 {
        return Ok(node(&lut.values, row00 + i0));
    }
    let row10 = k0 * n2 + j1 * n;
    let row01 = k1 * n2 + j0 * n;
    let row11 = k1 * n2 + j1 * n;
    let c000 = node(&lut.values, row00 + i0);
    let c111 = node(&lut.values, row11 + i1);
    if method_i64 == Interp::Tetrahedral as i64 {
        if fr > fg {
            if fg > fb {
                let c100 = node(&lut.values, row00 + i1);
                let c110 = node(&lut.values, row10 + i1);
                return Ok(combine4(c000, 1.0 - fr, c100, fr - fg, c110, fg - fb, c111, fb));
            } else if fr > fb {
                let c100 = node(&lut.values, row00 + i1);
                let c101 = node(&lut.values, row01 + i1);
                return Ok(combine4(c000, 1.0 - fr, c100, fr - fb, c101, fb - fg, c111, fg));
            } else {
                let c001 = node(&lut.values, row01 + i0);
                let c101 = node(&lut.values, row01 + i1);
                return Ok(combine4(c000, 1.0 - fb, c001, fb - fr, c101, fr - fg, c111, fg));
            }
        } else if fb > fg {
            let c001 = node(&lut.values, row01 + i0);
            let c011 = node(&lut.values, row11 + i0);
            return Ok(combine4(c000, 1.0 - fb, c001, fb - fg, c011, fg - fr, c111, fr));
        } else if fb > fr {
            let c010 = node(&lut.values, row10 + i0);
            let c011 = node(&lut.values, row11 + i0);
            return Ok(combine4(c000, 1.0 - fg, c010, fg - fb, c011, fb - fr, c111, fr));
        } else {
            let c010 = node(&lut.values, row10 + i0);
            let c110 = node(&lut.values, row10 + i1);
            return Ok(combine4(c000, 1.0 - fg, c010, fg - fr, c110, fr - fb, c111, fb));
        }
    }
    if method_i64 == Interp::Trilinear as i64 {
        let c100 = node(&lut.values, row00 + i1);
        let c010 = node(&lut.values, row10 + i0);
        let c110 = node(&lut.values, row10 + i1);
        let c001 = node(&lut.values, row01 + i0);
        let c101 = node(&lut.values, row01 + i1);
        let c011 = node(&lut.values, row11 + i0);
        let c00 = lerp(c000, c100, fr);
        let c10 = lerp(c010, c110, fr);
        let c01 = lerp(c001, c101, fr);
        let c11 = lerp(c011, c111, fr);
        let c0 = lerp(c00, c10, fg);
        let c1 = lerp(c01, c11, fg);
        return Ok(lerp(c0, c1, fb));
    }
    Err(failure_range("method", "不支持的 LUT 插值方式。"))
}

fn validate_options(
    target_size: Option<i64>,
    interpolation: i64,
    decimal_places: i64,
    source_size: Option<i64>,
) -> Result<(), ProcessingError> {
    if let Some(target) = target_size {
        if target < MIN_GRID || target > MAX_GRID {
            return Err(failure_range("options", format!("目标网格尺寸 {target} 超出合法范围（2~256）。")));
        }
    }
    if Interp::from_i64(interpolation).is_none() {
        return Err(failure_range("options", "不支持的 LUT 插值方式。"));
    }
    if decimal_places != 6 && decimal_places != 9 && decimal_places != 15 {
        return Err(failure_range("options", "小数精度仅支持 6、9 或 15 位。"));
    }
    if let Some(src) = source_size {
        if src < MIN_GRID || src > MAX_GRID {
            return Err(failure_range("sourceSize", "源 LUT 网格尺寸无效。"));
        }
        let effective_target = target_size.unwrap_or(src);
        if interpolation == Interp::None as i64 && effective_target != src {
            return Err(failure_arg(
                "options",
                format!("插值方式为「不重采样」时，输出尺寸（{effective_target}³）必须与源 LUT 尺寸（{src}³）一致。"),
            ));
        }
    }
    Ok(())
}

fn validate_lut(
    size: i64,
    values: &[f64],
    min: [f64; 3],
    max: [f64; 3],
    cancel: &Cancellation,
) -> Result<usize, ProcessingError> {
    if size < MIN_GRID || size > MAX_GRID {
        return Err(failure_arg("lut", format!("LUT 网格尺寸无效：{size}。")));
    }
    let expected = size * size * size;
    let actual = (values.len() / 3) as i64;
    if values.len() % 3 != 0 || actual != expected {
        return Err(failure_arg("lut", format!("LUT 网格点数不匹配：期望 {expected}，实际 {actual}。")));
    }
    if !validate_domain_double(min, max, false) {
        return Err(failure_arg("lut", "LUT 定义域无效（DOMAIN_MIN 必须小于 DOMAIN_MAX 且均为有限值）。"));
    }
    for i in 0..actual as usize {
        if i & 4095 == 0 {
            cancel.check()?;
        }
        for c in 0..3 {
            if !values[i * 3 + c].is_finite() {
                return Err(failure_id(format!("LUT 第 {i} 个采样点包含 NaN 或 Infinity。")));
            }
        }
    }
    Ok(size as usize)
}

// 固定的托管数组可在同步调用内直接借用。对未对齐的 v2 输入仍按字节解码。
fn channel_values(binary: &[u8]) -> Result<Cow<'_, [f64]>, ProcessingError> {
    // SAFETY: f64 的所有位模式均有效，借用范围及生命周期均由 binary 限制。
    let (prefix, values, suffix) = unsafe { binary.align_to::<f64>() };
    if cfg!(target_endian = "little") && prefix.is_empty() && suffix.is_empty() {
        return Ok(Cow::Borrowed(values));
    }
    Ok(Cow::Owned(bytes_to_f64(binary).map_err(perr)?))
}

fn json_lut<'a>(payload: &Map<String, Value>, binary: &'a [u8]) -> Result<HpLut<'a>, ProcessingError> {
    let size = req_i64(payload, "size").map_err(perr)? as usize;
    let min = req_f64_array::<3>(payload, "domainMin").map_err(perr)?;
    let max = req_f64_array::<3>(payload, "domainMax").map_err(perr)?;
    let values = channel_values(binary)?;
    Ok(HpLut { size, values, min, max })
}

fn format_fixed(value: f64, decimals: usize) -> String {
    format!("{:.*}", decimals, value)
}

fn format_g17(value: f64) -> String {
    // 尽量模拟 .NET G17：最多 17 位有效数字，去掉多余的尾随零；指数 < -4 或 >= 17 用大写 E。
    if value == 0.0 {
        return "0".to_string();
    }
    let neg = value < 0.0;
    let abs = value.abs();
    let sci = format!("{:.16e}", abs);
    let (mantissa, exp_str) = sci.split_once('e').unwrap();
    let exp: i32 = exp_str.parse().unwrap();
    let digits: String = mantissa.chars().filter(|c| *c != '.').collect(); // 17 digits
    let trimmed = digits.trim_end_matches('0');
    let digits = if trimmed.is_empty() { "0" } else { trimmed };
    let mut out = String::new();
    if neg {
        out.push('-');
    }
    if exp >= -4 && exp < 17 {
        if exp >= 0 {
            let int_len = (exp + 1) as usize;
            if digits.len() <= int_len {
                out.push_str(digits);
                out.push_str(&"0".repeat(int_len - digits.len()));
            } else {
                out.push_str(&digits[..int_len]);
                out.push('.');
                out.push_str(&digits[int_len..]);
            }
        } else {
            out.push_str("0.");
            out.push_str(&"0".repeat((-exp - 1) as usize));
            out.push_str(digits);
        }
    } else {
        out.push_str(&digits[..1]);
        if digits.len() > 1 {
            out.push('.');
            out.push_str(&digits[1..]);
        }
        out.push('E');
        if exp < 0 {
            out.push('-');
        } else {
            out.push('+');
        }
        out.push_str(&format!("{:02}", exp.abs()));
    }
    out
}

fn format_channel(value: f64, decimals: usize, zero_threshold: f64) -> String {
    let mut v = value;
    if v == 0.0 || (v < 0.0 && v.abs() < zero_threshold) {
        v = 0.0;
    }
    format_fixed(v, decimals)
}

fn format_domain(min: [f64; 3], max: [f64; 3], decimals: usize, zero_threshold: f64) -> (String, String) {
    let fmt_one = |channel: f64| -> String {
        let fixed_text = format_channel(channel, decimals, zero_threshold);
        if let Ok(round) = fixed_text.parse::<f64>() {
            let tol = if decimals <= 6 { 1e-12 } else { 1e-15 };
            if (round - channel).abs() <= tol {
                return fixed_text;
            }
        }
        if channel == 0.0 {
            return fixed_text;
        }
        format_g17(channel)
    };
    let min_text = format!("{} {} {}", fmt_one(min[0]), fmt_one(min[1]), fmt_one(min[2]));
    let max_text = format!("{} {} {}", fmt_one(max[0]), fmt_one(max[1]), fmt_one(max[2]));
    (min_text, max_text)
}

fn sanitize_title(title: Option<&str>) -> String {
    let Some(t) = title else {
        return String::new();
    };
    if t.trim().is_empty() {
        return String::new();
    }
    t.replace(['\r', '\n'], " ").replace('"', "'").trim().to_string()
}

fn write_cube_text(
    lut: &HpLut,
    title: Option<&str>,
    title_override: Option<&str>,
    decimals: i64,
    cancel: &Cancellation,
) -> Result<String, ProcessingError> {
    if decimals != 6 && decimals != 9 && decimals != 15 {
        return Err(failure_range("decimalPlaces", "小数精度仅支持 6、9 或 15 位。"));
    }
    validate_lut(lut.size as i64, &lut.values, lut.min, lut.max, cancel)?;
    let decimals_usize = decimals as usize;
    let zero_threshold = 0.5 * 10.0f64.powi(-(decimals as i32));
    let resolved_title = title_override.or(title);
    let title_text = sanitize_title(resolved_title);
    let mut out = String::with_capacity(lut.values.len() * (decimals_usize + 8));
    if !title_text.is_empty() {
        out.push_str(&format!("TITLE \"{title_text}\"\n"));
    }
    out.push_str(&format!("LUT_3D_SIZE {}\n", lut.size));
    let (min_text, max_text) = format_domain(lut.min, lut.max, decimals_usize, zero_threshold);
    out.push_str(&format!("DOMAIN_MIN {min_text}\n"));
    out.push_str(&format!("DOMAIN_MAX {max_text}\n"));
    let count = lut.values.len() / 3;
    for i in 0..count {
        if i & 1023 == 0 {
            cancel.check()?;
        }
        let r = format_channel(lut.values[i * 3], decimals_usize, zero_threshold);
        let g = format_channel(lut.values[i * 3 + 1], decimals_usize, zero_threshold);
        let b = format_channel(lut.values[i * 3 + 2], decimals_usize, zero_threshold);
        out.push_str(&format!("{r} {g} {b}\n"));
    }
    Ok(out)
}

pub(crate) fn op_parse_grid(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = match payload_obj(payload) {
        Ok(p) => p,
        Err(e) => return Err(perr(e)),
    };
    let text = p.get("text").and_then(Value::as_str);
    let Some(text) = text else {
        return Ok(json!({"ok": false, "size": 0, "error": "请输入 2 至 256 之间的整数。"}));
    };
    if text.trim().is_empty() {
        return Ok(json!({"ok": false, "size": 0, "error": "请输入 2 至 256 之间的整数。"}));
    }
    let trimmed = text.trim();
    let parsed = match trimmed.parse::<i64>() {
        Ok(v) if v >= i32::MIN as i64 && v <= i32::MAX as i64 => v,
        _ => return Ok(json!({"ok": false, "size": 0, "error": "网格尺寸必须为整数。"})),
    };
    if parsed < MIN_GRID || parsed > MAX_GRID {
        return Ok(json!({"ok": false, "size": 0, "error": "网格尺寸超出范围（允许 2~256）。"}));
    }
    Ok(json!({"ok": true, "size": parsed, "error": ""}))
}

pub(crate) fn op_validate_options(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = match payload_obj(payload) {
        Ok(p) => p,
        Err(e) => return Err(perr(e)),
    };
    let target = opt_i64(p, "targetSize");
    let interpolation = opt_i64(p, "interpolation").unwrap_or(0);
    let decimals = opt_i64(p, "decimalPlaces").unwrap_or(9);
    let source = opt_i64(p, "sourceSize");
    validate_options(target, interpolation, decimals, source)?;
    Ok(json!({}))
}

pub(crate) fn op_validate_lut(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let size = req_i64(p, "size").map_err(perr)?;
    let min = req_f64_array::<3>(p, "domainMin").map_err(perr)?;
    let max = req_f64_array::<3>(p, "domainMax").map_err(perr)?;
    let values = channel_values(binary)?;
    validate_lut(size, &values, min, max, cancel)?;
    Ok(json!({}))
}

pub(crate) fn op_sample_normalized(payload: Value, binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let lut = json_lut(p, binary)?;
    let ur = req_f64(p, "ur").map_err(perr)?;
    let ug = req_f64(p, "ug").map_err(perr)?;
    let ub = req_f64(p, "ub").map_err(perr)?;
    let method = req_i64(p, "method").map_err(perr)?;
    let out = sample_normalized(&lut, ur, ug, ub, method)?;
    Ok(json!({"r": out[0], "g": out[1], "b": out[2]}))
}

pub(crate) fn op_sample(payload: Value, binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let lut = json_lut(p, binary)?;
    let input = req_f64_array::<3>(p, "input").map_err(perr)?;
    let method = req_i64(p, "method").map_err(perr)?;
    if method == Interp::None as i64 {
        return Err(failure_arg("method", "任意 RGB 点采样需要四面体或三线性插值。"));
    }
    let ur = clamp01((input[0] - lut.min[0]) / (lut.max[0] - lut.min[0]));
    let ug = clamp01((input[1] - lut.min[1]) / (lut.max[1] - lut.min[1]));
    let ub = clamp01((input[2] - lut.min[2]) / (lut.max[2] - lut.min[2]));
    let out = sample_normalized(&lut, ur, ug, ub, method)?;
    Ok(json!({"r": out[0], "g": out[1], "b": out[2]}))
}

pub(crate) fn op_resample(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let lut = json_lut(p, binary)?;
    let target_opt = opt_i64(p, "targetSize");
    let interpolation = opt_i64(p, "interpolation").unwrap_or(0);
    let decimals = opt_i64(p, "decimalPlaces").unwrap_or(9);
    let source_size = validate_lut(lut.size as i64, &lut.values, lut.min, lut.max, cancel)?;
    validate_options(target_opt, interpolation, decimals, Some(source_size as i64))?;
    let target = target_opt.unwrap_or(source_size as i64) as usize;
    if target == source_size {
        return Ok(json!({"size": target, "valuesBase64": f64s_to_b64(&lut.values)}));
    }
    let total = target * target * target;
    let mut output = Vec::with_capacity(total * 3);
    let denom = (target - 1) as f64;
    let mut index = 0usize;
    for b in 0..target {
        let ub = b as f64 / denom;
        for g in 0..target {
            let ug = g as f64 / denom;
            for r in 0..target {
                if index & 4095 == 0 {
                    cancel.check()?;
                }
                let ur = r as f64 / denom;
                let sampled = sample_normalized(&lut, ur, ug, ub, interpolation)?;
                if !sampled.iter().all(|v| v.is_finite()) {
                    return Err(failure_id(format!("重采样节点 ({r},{g},{b}) 产生非有限数值。")));
                }
                output.extend_from_slice(&sampled);
                index += 1;
            }
        }
    }
    Ok(json!({"size": target, "valuesBase64": f64s_to_b64(&output)}))
}

pub(crate) fn op_write_cube(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let decimals = req_i64(p, "decimalPlaces").map_err(perr)?;
    if decimals != 6 && decimals != 9 && decimals != 15 {
        return Err(failure_range("decimalPlaces", "小数精度仅支持 6、9 或 15 位。"));
    }
    let lut = json_lut(p, binary)?;
    let title = p.get("title").and_then(Value::as_str);
    let title_override = p.get("titleOverride").and_then(Value::as_str);
    let text = write_cube_text(&lut, title, title_override, decimals, cancel)?;
    Ok(json!({"text": text}))
}

fn sample_for_verify(lut: &HpLut, input: [f64; 3], method: i64) -> Result<[f64; 3], ProcessingError> {
    let ur = clamp01((input[0] - lut.min[0]) / (lut.max[0] - lut.min[0]));
    let ug = clamp01((input[1] - lut.min[1]) / (lut.max[1] - lut.min[1]));
    let ub = clamp01((input[2] - lut.min[2]) / (lut.max[2] - lut.min[2]));
    sample_normalized(lut, ur, ug, ub, method)
}

pub(crate) fn op_verify(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let ref_size = req_i64(p, "refSize").map_err(perr)? as usize;
    let ref_min = req_f64_array::<3>(p, "refDomainMin").map_err(perr)?;
    let ref_max = req_f64_array::<3>(p, "refDomainMax").map_err(perr)?;
    let cand_size = req_i64(p, "candidateSize").map_err(perr)? as usize;
    let cand_min = req_f64_array::<3>(p, "candidateDomainMin").map_err(perr)?;
    let cand_max = req_f64_array::<3>(p, "candidateDomainMax").map_err(perr)?;
    let expected_size = req_i64(p, "expectedSize").map_err(perr)?;
    let interpolation = opt_i64(p, "interpolation").unwrap_or(0);
    let _decimals = opt_i64(p, "decimalPlaces").unwrap_or(9);
    let probe_grid = req_i64(p, "probeGridSize").map_err(perr)? as usize;
    let ref_count = p.get("refValueCount").and_then(Value::as_u64).map(|v| v as usize);
    let cand_count = p.get("candidateValueCount").and_then(Value::as_u64).map(|v| v as usize);
    let all_vals = channel_values(binary)?;
    let (Some(rc), Some(cc)) = (ref_count, cand_count) else {
        return Err(failure_arg("candidate", "缺少采样点数。"));
    };
    if rc.checked_add(cc).and_then(|n| n.checked_mul(3)) != Some(all_vals.len()) {
        return Err(failure_arg("candidate", "LUT 采样数据长度无效。"));
    }
    let (ref_vals, cand_vals) = all_vals.split_at(rc * 3);
    let reference = HpLut { size: ref_size, values: ref_vals.into(), min: ref_min, max: ref_max };
    let candidate = HpLut { size: cand_size, values: cand_vals.into(), min: cand_min, max: cand_max };

    let expected_count = expected_size.wrapping_mul(expected_size).wrapping_mul(expected_size);
    let actual_count = candidate.values.len() as i64 / 3;
    let grid_count_valid = candidate.size as i64 == expected_size && actual_count == expected_count;
    let mut all_finite = candidate.min.iter().all(|v| v.is_finite()) && candidate.max.iter().all(|v| v.is_finite());
    if all_finite {
        let count = candidate.values.len() / 3;
        for i in 0..count {
            if i & 4095 == 0 {
                cancel.check()?;
            }
            let n = node(&candidate.values, i);
            if !n.iter().all(|v| v.is_finite()) {
                all_finite = false;
                break;
            }
        }
    }
    const DOMAIN_TOL: f64 = 1e-9;
    let domain_preserved = validate_domain_double(candidate.min, candidate.max, false)
        && (candidate.min[0] - reference.min[0]).abs() <= DOMAIN_TOL
        && (candidate.min[1] - reference.min[1]).abs() <= DOMAIN_TOL
        && (candidate.min[2] - reference.min[2]).abs() <= DOMAIN_TOL
        && (candidate.max[0] - reference.max[0]).abs() <= DOMAIN_TOL
        && (candidate.max[1] - reference.max[1]).abs() <= DOMAIN_TOL
        && (candidate.max[2] - reference.max[2]).abs() <= DOMAIN_TOL;
    let probe_points = (probe_grid * probe_grid * probe_grid) as i32;
    if !grid_count_valid || !all_finite || !domain_preserved {
        // 与 .NET double.NaN 的位模式一致（负静默 NaN）。
        let csharp_nan_bits = 0xFFF8_0000_0000_0000u64 as i64;
        return Ok(json!({
            "sourceSize": reference.size,
            "targetSize": candidate.size,
            "pointCount": actual_count,
            "expectedPointCount": expected_count,
            "gridCountValid": grid_count_valid,
            "allFinite": all_finite,
            "domainPreserved": domain_preserved,
            "probeGridSize": probe_grid,
            "probePointCount": probe_points,
            "maxChannelBits": csharp_nan_bits,
            "meanChannelBits": csharp_nan_bits,
            "rmseChannelBits": csharp_nan_bits,
            "maxEuclideanBits": csharp_nan_bits,
            "meanEuclideanBits": csharp_nan_bits,
            "rmseEuclideanBits": csharp_nan_bits,
        }));
    }
    let eval_method = if interpolation == Interp::None as i64 { Interp::Tetrahedral as i64 } else { interpolation };
    let min_r = reference.min[0];
    let span_r = reference.max[0] - min_r;
    let min_g = reference.min[1];
    let span_g = reference.max[1] - min_g;
    let min_b = reference.min[2];
    let span_b = reference.max[2] - min_b;
    let denom = (probe_grid - 1) as f64;
    let mut max_chan = 0.0f64;
    let mut sum_chan = 0.0f64;
    let mut sum_chan_sq = 0.0f64;
    let mut max_euc = 0.0f64;
    let mut sum_euc = 0.0f64;
    let mut sum_euc_sq = 0.0f64;
    let mut checked_count = 0usize;
    for b in 0..probe_grid {
        let in_b = min_b + (b as f64 / denom) * span_b;
        for g in 0..probe_grid {
            let in_g = min_g + (g as f64 / denom) * span_g;
            for r in 0..probe_grid {
                if checked_count & 4095 == 0 {
                    cancel.check()?;
                }
                checked_count += 1;
                let in_r = min_r + (r as f64 / denom) * span_r;
                let point = [in_r, in_g, in_b];
                let expected = sample_for_verify(&reference, point, eval_method)?;
                let actual = sample_for_verify(&candidate, point, eval_method)?;
                let dr = (actual[0] - expected[0]).abs();
                let dg = (actual[1] - expected[1]).abs();
                let db = (actual[2] - expected[2]).abs();
                if dr > max_chan {
                    max_chan = dr;
                }
                if dg > max_chan {
                    max_chan = dg;
                }
                if db > max_chan {
                    max_chan = db;
                }
                sum_chan += dr + dg + db;
                let sq = dr * dr + dg * dg + db * db;
                sum_chan_sq += sq;
                let euc = sq.sqrt();
                if euc > max_euc {
                    max_euc = euc;
                }
                sum_euc += euc;
                sum_euc_sq += sq;
            }
        }
    }
    let total_channels = probe_points as f64 * 3.0;
    Ok(json!({
        "sourceSize": reference.size,
        "targetSize": candidate.size,
        "pointCount": actual_count,
        "expectedPointCount": expected_count,
        "gridCountValid": grid_count_valid,
        "allFinite": all_finite,
        "domainPreserved": domain_preserved,
        "probeGridSize": probe_grid,
        "probePointCount": probe_points,
        "maxChannelBits": max_chan.to_bits() as i64,
        "meanChannelBits": (sum_chan / total_channels).to_bits() as i64,
        "rmseChannelBits": (sum_chan_sq / total_channels).sqrt().to_bits() as i64,
        "maxEuclideanBits": max_euc.to_bits() as i64,
        "meanEuclideanBits": (sum_euc / probe_points as f64).to_bits() as i64,
        "rmseEuclideanBits": (sum_euc_sq / probe_points as f64).sqrt().to_bits() as i64,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::Cancellation;

    fn identity2() -> HpLut<'static> {
        HpLut {
            size: 2,
            values: vec![0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 0.0, 0.0, 1.0, 1.0, 0.0, 1.0, 0.0, 1.0, 1.0, 1.0, 1.0, 1.0].into(),
            min: [0.0, 0.0, 0.0],
            max: [1.0, 1.0, 1.0],
        }
    }

    #[test]
    fn sample_exact_node_returns_value_even_for_bad_method() {
        let lut = identity2();
        let out = sample_normalized(&lut, 0.0, 0.0, 0.0, 99).unwrap();
        assert_eq!(out, [0.0, 0.0, 0.0]);
        let err = sample_normalized(&lut, 0.5, 0.5, 0.5, 99).unwrap_err();
        assert!(format!("{err:?}").contains("不支持的 LUT 插值方式"));
    }

    #[test]
    fn parse_grid_boundaries() {
        let c = Cancellation::default();
        let r = op_parse_grid(json!({"text": " 33 "}), &[], &c).unwrap();
        assert_eq!(r["ok"], true);
        let r = op_parse_grid(json!({"text": "1"}), &[], &c).unwrap();
        assert_eq!(r["ok"], false);
    }
}
