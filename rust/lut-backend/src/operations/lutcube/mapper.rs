use super::*;
use serde_json::{Value, json};

#[inline]
fn dot(a: [f32; 3], b: [f32; 3]) -> f32 {
    // System.Numerics.Vector3.Dot：逐分量乘积后从左到右累加。
    (a[0] * b[0] + a[1] * b[1]) + a[2] * b[2]
}

#[inline]
fn clamp01(v: [f32; 3]) -> [f32; 3] {
    [
        v[0].max(0.0f32).min(1.0f32),
        v[1].max(0.0f32).min(1.0f32),
        v[2].max(0.0f32).min(1.0f32),
    ]
}

#[inline]
fn add(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] + b[0], a[1] + b[1], a[2] + b[2]]
}

#[inline]
fn sub(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
}

#[inline]
fn mul(a: [f32; 3], s: f32) -> [f32; 3] {
    [a[0] * s, a[1] * s, a[2] * s]
}

pub(crate) fn normalize_mode(mode: &str) -> &'static str {
    match mode {
        "color" => "color",
        "light" => "light",
        "original" => "original",
        "rebuild" => "rebuild",
        _ => "color",
    }
}

pub(crate) fn op_normalize_mode(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let mode = opt_str(p, "mode").unwrap_or("");
        Ok(json!({"mode": normalize_mode(mode)}))
    })())
}

pub(crate) fn map_values(
    size: usize,
    values: &[f32],
    mode_raw: &str,
    color_strength: i32,
    light_strength: i32,
    protect_raw: i32,
    slog: bool,
    cancel: &Cancellation,
) -> Result<Vec<f32>, ProcessingError> {
    cancel.check()?;
    let mode = match mode_raw {
        "color" | "light" | "original" | "rebuild" => mode_raw,
        _ => "color",
    };
    let protect = (protect_raw.clamp(0, 100) as f32) / 100.0f32;
    let color_uncapped = (color_strength as f32) / 100.0f32
        * (1.0f32 - protect * 0.45f32)
        * (if slog { 0.85f32 } else { 1.0f32 });
    let color = color_uncapped.max(0.0f32).min(2.0f32);
    let light_uncapped = (light_strength as f32) / 100.0f32 * (1.0f32 - protect * 0.35f32);
    let mut light = light_uncapped.max(0.0f32).min(2.0f32);
    if slog && mode == "rebuild" {
        light = light.min(0.35f32);
    }
    let weights = [0.2126f32, 0.7152f32, 0.0722f32];
    let n = size;
    let divisor = (size - 1) as f32;
    let inv_divisor = 1.0f32 / divisor;
    let mut out = vec![0.0f32; values.len()];
    for index in 0..out.len() / 3 {
        if index & 0x1fff == 0 {
            cancel.check()?;
        }
        let ix = (index % n) as f32;
        let iy = ((index / n) % n) as f32;
        let iz = (index / (n * n)) as f32;
        // C# Vector3 / float（System.Numerics 将除法实现为乘以倒数）。
        let input = [ix * inv_divisor, iy * inv_divisor, iz * inv_divisor];
        let src = [values[index * 3], values[index * 3 + 1], values[index * 3 + 2]];
        let output = clamp01(src);
        let before = dot(input, weights);
        let after = dot(output, weights);
        let chroma_delta = sub(sub(output, [after, after, after]), sub(input, [before, before, before]));
        let mut chroma = add(input, mul(chroma_delta, color));
        let chroma_luma = dot(chroma, weights);
        chroma = add(chroma, [before - chroma_luma, before - chroma_luma, before - chroma_luma]);
        let target = before + (after - before) * light;
        let mut rebuilt = add(chroma, [target - before, target - before, target - before]);
        let rebuilt_luma = dot(rebuilt, weights);
        rebuilt = add(rebuilt, [target - rebuilt_luma, target - rebuilt_luma, target - rebuilt_luma]);
        let final_v = match mode {
            "original" => output,
            "color" => chroma,
            "light" => add(input, [target - before, target - before, target - before]),
            _ => rebuilt,
        };
        let clamped = clamp01(final_v);
        out[index * 3] = clamped[0];
        out[index * 3 + 1] = clamped[1];
        out[index * 3 + 2] = clamped[2];
    }
    Ok(out)
}

pub(crate) fn op_map(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let result: OpResult<Value> = (|| {
        let p = payload_obj(payload)?;
        let size = req_i64(p, "size")? as usize;
        let mode = req_str(p, "mode")?;
        let cs = req_i64(p, "colorStrength")? as i32;
        let ls = req_i64(p, "lightStrength")? as i32;
        let protect = req_i64(p, "protect")? as i32;
        let slog = req_bool(p, "slogConservative")?;
        let values = bytes_to_f32(binary)?;
        if size < 2 || values.len() != size * size * size * 3 {
            return Err(OpError::arg("source", "LUT 网格点数不匹配。"));
        }
        let mapped = map_values(size, &values, mode, cs, ls, protect, slog, cancel)
            .map_err(|e| match e {
                ProcessingError::Cancelled => OpError::new("OC", "已取消。"),
                ProcessingError::TimedOut => OpError::new("T", "已超时。"),
                ProcessingError::Failure(msg) => OpError::new("F", msg),
            })?;
        Ok(json!({"valuesBase64": f32s_to_b64(&mapped)}))
    })();
    wrap(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::Cancellation;

    #[test]
    fn identity_original_preserves_input() {
        let vals: Vec<f32> = (0..27).map(|i| i as f32 / 26.0).collect();
        let out = map_values(3, &vals, "original", 100, 100, 0, false, &Cancellation::default()).unwrap();
        assert_eq!(out, vals);
    }
}
