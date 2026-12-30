use super::interpolate;
use crate::{CancelCallback, Cancellation, ProcessingError};
use rayon::prelude::*;
use serde::Deserialize;
use serde_json::{Value, json};
use std::borrow::Cow;
use std::ffi::c_void;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Preview {
    size: usize,
    domain_min: [f32; 3],
    domain_max: [f32; 3],
    fused: bool,
    input: Option<[f32; 3]>,
}

impl Preview {
    fn channels<'a>(&self, bytes: &'a [u8]) -> Result<Cow<'a, [f32]>, ProcessingError> {
        if !(2..=256).contains(&self.size)
            || bytes.len() != self.size.pow(3) * 3 * size_of::<f32>()
            || self
                .domain_min
                .iter()
                .zip(self.domain_max)
                .any(|(&min, max)| !min.is_finite() || !max.is_finite() || min >= max)
        {
            return Err(ProcessingError::Failure("LUT 网格或定义域无效。".into()));
        }
        // SAFETY: f32 允许任意位模式。借用仅在调用期间有效，未对齐的输入另行解码。
        let (prefix, channels, suffix) = unsafe { bytes.align_to::<f32>() };
        if cfg!(target_endian = "little") && prefix.is_empty() && suffix.is_empty() {
            return Ok(Cow::Borrowed(channels));
        }
        Ok(Cow::Owned(
            bytes
                .chunks_exact(4)
                .map(|part| f32::from_le_bytes(part.try_into().unwrap()))
                .collect(),
        ))
    }

    fn map(&self, values: &[f32], point: [f32; 3]) -> [f32; 3] {
        // 实时预览的 Vector3.Lerp 和静图的差值插值有不同的浮点舍入顺序。
        interpolate(
            self.size,
            self.domain_min,
            self.domain_max,
            values,
            point,
            |a, b, t| {
                std::array::from_fn(|i| {
                    let right = b[i] * t;
                    if self.fused {
                        a[i].mul_add(1.0 - t, right)
                    } else {
                        a[i] * (1.0 - t) + right
                    }
                })
            },
        )
    }

    fn deviation(&self, values: &[f32]) -> f32 {
        let mut worst = 0.0_f32;
        for b in [0.0, 0.5, 1.0] {
            for g in [0.0, 0.5, 1.0] {
                for r in [0.0, 1.0] {
                    let input = [r, g, b];
                    for (mapped, original) in self.map(values, input).into_iter().zip(input) {
                        worst = worst.max((mapped - original).abs());
                    }
                }
            }
        }
        worst
    }
}

pub(super) fn sample(
    payload: Value,
    bytes: &[u8],
    _: &Cancellation,
) -> Result<Value, ProcessingError> {
    let preview: Preview = serde_json::from_value(payload).map_err(|e| e.to_string())?;
    let values = preview.channels(bytes)?;
    match preview.input {
        Some(input) => Ok(json!({ "rgb": preview.map(&values, input) })),
        None => Ok(json!({ "deviation": preview.deviation(&values) })),
    }
}

/// # Safety
/// 宿主独占可写帧，两份只读输入分别提供指定字节数和六个 f32，所有借用及回调随本次调用结束。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_render_lut_rgba(
    pixels: *mut u8,
    length: usize,
    values: *const u8,
    values_length: usize,
    size: u32,
    domain: *const [f32; 6],
    strength: f32,
    flags: u32,
    callback: Option<CancelCallback>,
    context: *mut c_void,
) -> i32 {
    if pixels.is_null()
        || length == 0
        || length > isize::MAX as usize
        || length % 4 != 0
        || values.is_null()
        || domain.is_null()
        || !(2..=256).contains(&size)
        || values_length != (size as usize).pow(3) * 12
        || flags > 3
        || !(0.0..=1.0).contains(&strength)
    {
        return -1;
    }
    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let [r0, g0, b0, r1, g1, b1] = unsafe { domain.read_unaligned() };
        let preview = Preview {
            size: size as usize,
            domain_min: [r0, g0, b0],
            domain_max: [r1, g1, b1],
            fused: flags & 2 != 0,
            input: None,
        };
        let bytes = unsafe { slice::from_raw_parts(values, values_length) };
        let channels = preview.channels(bytes)?;
        let frame = unsafe { slice::from_raw_parts_mut(pixels, length) };
        let cancel = Cancellation {
            callback,
            context: context as usize,
            progress: None,
        };
        frame.par_chunks_mut(16384).try_for_each(|chunk| {
            cancel.check()?;
            for pixel in chunk.chunks_exact_mut(4) {
                let input = [pixel[0], pixel[1], pixel[2]].map(|v| v as f32 / 255.0);
                let mapped = preview.map(&channels, input);
                for c in 0..3 {
                    let mixed = input[c] + (mapped[c] - input[c]) * strength;
                    pixel[c] = (mixed * 255.0).round_ties_even().clamp(0.0, 255.0) as u8;
                }
                if flags & 1 != 0 {
                    pixel.swap(0, 2);
                    let alpha = pixel[3] as u16;
                    for value in &mut pixel[..3] {
                        *value = (*value as u16 * alpha / 255) as u8;
                    }
                }
            }
            Ok::<_, ProcessingError>(())
        })
    }));
    match outcome {
        Ok(Ok(())) => 0,
        Ok(Err(ProcessingError::Cancelled)) => 1,
        Ok(Err(_)) => -1,
        Err(_) => -4,
    }
}
