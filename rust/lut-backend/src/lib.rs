//! Versioned native backend dispatcher used by the C# application shell.

use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use std::ffi::c_void;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr;
use std::slice;
use std::time::Instant;
use windows::Win32::Foundation::GENERIC_READ;
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_ContainerFormatPng, GUID_WICPixelFormat24bppBGR,
    GUID_WICPixelFormat24bppRGB, IWICBitmapDecoder, IWICBitmapEncoder, IWICBitmapFrameEncode,
    IWICFormatConverter, IWICImagingFactory, IWICPalette, WICBitmapDitherTypeNone,
    WICBitmapEncoderNoCache, WICBitmapPaletteTypeCustom, WICDecodeMetadataCacheOnDemand,
};
use windows::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
    IStream, STGC,
};
use windows::Win32::UI::Shell::SHCreateStreamOnFileEx;
use windows::core::{IUnknown, PCWSTR};

const API_VERSION: u32 = 1;
const OP_LUT_PREVIEW_BATCH: &str = "lut.preview.batch";
const RPC_E_CHANGED_MODE: i32 = 0x8001_0106_u32 as i32;
const MAX_PREVIEW_EDGE: u32 = 900;

type CancelCallback = unsafe extern "C" fn(context: *mut c_void) -> i32;

#[derive(Debug)]
enum ProcessingError {
    Cancelled,
    TimedOut,
    Failure(String),
}

impl From<String> for ProcessingError {
    fn from(value: String) -> Self {
        Self::Failure(value)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BackendRequest {
    api_version: u32,
    operation: String,
    payload: serde_json::Value,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LutPreviewBatchRequest {
    cube_size: usize,
    domain_min: [f32; 3],
    domain_max: [f32; 3],
    max_long_edge: u32,
    items: Vec<LutPreviewItem>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LutPreviewItem {
    index: usize,
    input_path: String,
    original_png_path: String,
    preview_png_path: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct BackendResponse {
    api_version: u32,
    success: bool,
    cancelled: bool,
    timed_out: bool,
    error: Option<String>,
    items: Vec<LutPreviewItemResult>,
    worker_threads: usize,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LutPreviewItemResult {
    index: usize,
    width: usize,
    height: usize,
    original_bytes: u64,
    preview_bytes: u64,
    decode_resize_ms: f64,
    original_encode_ms: f64,
    lut_apply_ms: f64,
    preview_encode_ms: f64,
    elapsed_ms: f64,
}

struct Cancellation {
    callback: Option<CancelCallback>,
    context: usize,
}

impl Cancellation {
    fn check(&self) -> Result<(), ProcessingError> {
        let Some(callback) = self.callback else {
            return Ok(());
        };
        match unsafe { callback(self.context as *mut c_void) } {
            0 => Ok(()),
            1 => Err(ProcessingError::Cancelled),
            2 => Err(ProcessingError::TimedOut),
            status => Err(ProcessingError::Failure(format!(
                "取消回调返回未知状态 {status}。"
            ))),
        }
    }
}

/// Returns the major ABI version expected by the C# backend host.
#[unsafe(no_mangle)]
pub extern "C" fn mt_backend_abi_version() -> u32 {
    API_VERSION
}

/// Executes a versioned JSON request with an optional binary f32 LUT buffer.
/// The returned byte slice is allocated by this DLL and must be released with
/// `mt_backend_free_buffer`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_execute_json(
    request_ptr: *const u8,
    request_len: usize,
    lut_values_ptr: *const f32,
    lut_values_len: usize,
    cancel_callback: Option<CancelCallback>,
    cancel_context: *mut c_void,
    response_ptr: *mut *mut u8,
    response_len: *mut usize,
) -> i32 {
    if response_ptr.is_null() || response_len.is_null() {
        return -1;
    }
    unsafe {
        *response_ptr = ptr::null_mut();
        *response_len = 0;
    }
    if request_ptr.is_null() && request_len > 0 {
        return -2;
    }
    if lut_values_ptr.is_null() && lut_values_len > 0 {
        return -3;
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let request_bytes = if request_len == 0 {
            &[][..]
        } else {
            unsafe { slice::from_raw_parts(request_ptr, request_len) }
        };
        let lut_values = if lut_values_len == 0 {
            &[][..]
        } else {
            unsafe { slice::from_raw_parts(lut_values_ptr, lut_values_len) }
        };
        let cancellation = Cancellation {
            callback: cancel_callback,
            context: cancel_context as usize,
        };
        execute_request(request_bytes, lut_values, &cancellation)
    }));

    let response = match outcome {
        Ok(Ok(response)) => response,
        Ok(Err(ProcessingError::Cancelled)) => failure_response("已取消 LUT 处理。", true, false),
        Ok(Err(ProcessingError::TimedOut)) => {
            failure_response("LUT 处理超过 5 分钟，已停止处理。", false, true)
        }
        Ok(Err(ProcessingError::Failure(message))) => failure_response(&message, false, false),
        Err(_) => failure_response("Rust 后端内部异常。", false, false),
    };
    let response_bytes = match serde_json::to_vec(&response) {
        Ok(bytes) => bytes,
        Err(_) => return -4,
    };
    let mut boxed = response_bytes.into_boxed_slice();
    unsafe {
        *response_len = boxed.len();
        *response_ptr = boxed.as_mut_ptr();
    }
    let _ = Box::into_raw(boxed);
    0
}

/// Releases a response returned by `mt_backend_execute_json`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_free_buffer(buffer_ptr: *mut u8, buffer_len: usize) {
    if buffer_ptr.is_null() {
        return;
    }
    let raw_slice = ptr::slice_from_raw_parts_mut(buffer_ptr, buffer_len);
    unsafe {
        drop(Box::from_raw(raw_slice));
    }
}

fn failure_response(message: &str, cancelled: bool, timed_out: bool) -> BackendResponse {
    BackendResponse {
        api_version: API_VERSION,
        success: false,
        cancelled,
        timed_out,
        error: Some(message.to_owned()),
        items: Vec::new(),
        worker_threads: rayon::current_num_threads(),
    }
}

fn execute_request(
    request_bytes: &[u8],
    lut_values: &[f32],
    cancellation: &Cancellation,
) -> Result<BackendResponse, ProcessingError> {
    cancellation.check()?;
    let request: BackendRequest = serde_json::from_slice(request_bytes)
        .map_err(|error| ProcessingError::Failure(format!("后端请求 JSON 无效：{error}")))?;
    if request.api_version != API_VERSION {
        return Err(ProcessingError::Failure(format!(
            "后端 API 版本不匹配：请求 {}，当前 {}。",
            request.api_version, API_VERSION
        )));
    }
    if request.operation != OP_LUT_PREVIEW_BATCH {
        return Err(ProcessingError::Failure(format!(
            "未知 Rust 后端操作：{}",
            request.operation
        )));
    }
    let batch: LutPreviewBatchRequest = serde_json::from_value(request.payload)
        .map_err(|error| ProcessingError::Failure(format!("LUT 批量请求无效：{error}")))?;
    validate_batch(&batch, lut_values)?;

    let results = batch
        .items
        .par_iter()
        .map(|item| process_item(item, &batch, lut_values, cancellation))
        .collect::<Vec<_>>();
    let mut completed = Vec::with_capacity(results.len());
    for result in results {
        completed.push(result?);
    }
    cancellation.check()?;
    Ok(BackendResponse {
        api_version: API_VERSION,
        success: true,
        cancelled: false,
        timed_out: false,
        error: None,
        items: completed,
        worker_threads: rayon::current_num_threads(),
    })
}

fn validate_batch(
    batch: &LutPreviewBatchRequest,
    lut_values: &[f32],
) -> Result<(), ProcessingError> {
    if batch.cube_size < 2 || batch.cube_size > 256 {
        return Err(ProcessingError::Failure(
            "LUT 网格尺寸超出 2 至 256 范围。".to_owned(),
        ));
    }
    let expected = batch
        .cube_size
        .checked_mul(batch.cube_size)
        .and_then(|value| value.checked_mul(batch.cube_size))
        .and_then(|value| value.checked_mul(3))
        .ok_or_else(|| ProcessingError::Failure("LUT 数据长度溢出。".to_owned()))?;
    if lut_values.len() != expected {
        return Err(ProcessingError::Failure(format!(
            "LUT 缓冲区长度不符：{}，期望 {}。",
            lut_values.len(),
            expected
        )));
    }
    if lut_values.iter().any(|value| !value.is_finite()) {
        return Err(ProcessingError::Failure(
            "LUT 缓冲区包含非有限采样值。".to_owned(),
        ));
    }
    if batch
        .domain_min
        .iter()
        .zip(batch.domain_max)
        .any(|(min, max)| max <= *min)
    {
        return Err(ProcessingError::Failure("LUT 定义域无效。".to_owned()));
    }
    if batch.max_long_edge == 0 || batch.max_long_edge > MAX_PREVIEW_EDGE {
        return Err(ProcessingError::Failure(format!(
            "预览长边限制必须位于 1 至 {MAX_PREVIEW_EDGE} 像素。"
        )));
    }
    if batch.items.is_empty() {
        return Err(ProcessingError::Failure(
            "LUT 批量请求没有图片。".to_owned(),
        ));
    }
    for item in &batch.items {
        if item.input_path.trim().is_empty()
            || item.original_png_path.trim().is_empty()
            || item.preview_png_path.trim().is_empty()
        {
            return Err(ProcessingError::Failure(format!(
                "第 {} 张图片缺少输入或输出路径。",
                item.index
            )));
        }
        if item
            .original_png_path
            .eq_ignore_ascii_case(&item.preview_png_path)
        {
            return Err(ProcessingError::Failure(format!(
                "第 {} 张图片的原图与预览输出路径相同。",
                item.index
            )));
        }
    }
    Ok(())
}

fn process_item(
    item: &LutPreviewItem,
    batch: &LutPreviewBatchRequest,
    lut_values: &[f32],
    cancellation: &Cancellation,
) -> Result<LutPreviewItemResult, ProcessingError> {
    cancellation.check()?;
    let started = Instant::now();
    let decode_resize_started = Instant::now();
    let mut image = decode_rgb(&item.input_path)?;
    image = load_preview_image(image, batch.max_long_edge as usize, cancellation)?;
    let decode_resize_ms = decode_resize_started.elapsed().as_secs_f64() * 1000.0;
    cancellation.check()?;
    let original_encode_started = Instant::now();
    encode_png(&item.original_png_path, &image)?;
    let original_encode_ms = original_encode_started.elapsed().as_secs_f64() * 1000.0;
    let lut_apply_started = Instant::now();
    let preview = apply_lut(
        &image,
        batch.cube_size,
        batch.domain_min,
        batch.domain_max,
        lut_values,
        cancellation,
    )?;
    let lut_apply_ms = lut_apply_started.elapsed().as_secs_f64() * 1000.0;
    let preview_encode_started = Instant::now();
    encode_png(&item.preview_png_path, &preview)?;
    let preview_encode_ms = preview_encode_started.elapsed().as_secs_f64() * 1000.0;
    let original_bytes = std::fs::metadata(&item.original_png_path)
        .map_err(|error| ProcessingError::Failure(format!("读取原图 PNG 产物大小失败：{error}")))?
        .len();
    let preview_bytes = std::fs::metadata(&item.preview_png_path)
        .map_err(|error| ProcessingError::Failure(format!("读取预览 PNG 产物大小失败：{error}")))?
        .len();
    Ok(LutPreviewItemResult {
        index: item.index,
        width: image.width,
        height: image.height,
        original_bytes,
        preview_bytes,
        decode_resize_ms,
        original_encode_ms,
        lut_apply_ms,
        preview_encode_ms,
        elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
    })
}

#[derive(Clone)]
struct RgbImage {
    width: usize,
    height: usize,
    pixels: Vec<u8>,
}

fn load_preview_image(
    mut image: RgbImage,
    maximum: usize,
    cancellation: &Cancellation,
) -> Result<RgbImage, ProcessingError> {
    if image.width <= maximum && image.height <= maximum {
        return Ok(image);
    }
    let aspect = image.width as f64 / image.height as f64;
    let (width, height) = if aspect <= 1.0 {
        let target = maximum as f64 * aspect;
        let floor = target.floor() as usize;
        let ceiling = target.ceil() as usize;
        let output_width = if (aspect - floor as f64 / maximum as f64).abs()
            <= (aspect - ceiling as f64 / maximum as f64).abs()
        {
            floor
        } else {
            ceiling
        };
        (output_width.max(1), maximum)
    } else {
        let target = maximum as f64 / aspect;
        let floor = target.floor() as usize;
        let ceiling = target.ceil() as usize;
        let floor_error = if floor == 0 {
            0.0
        } else {
            (aspect - maximum as f64 / floor as f64).abs()
        };
        let ceiling_error = (aspect - maximum as f64 / ceiling as f64).abs();
        (
            maximum,
            if floor_error <= ceiling_error {
                floor
            } else {
                ceiling
            }
            .max(1),
        )
    };
    let horizontal_factor = ((image.width as f64 / width as f64 / 2.0) as usize).max(1);
    let vertical_factor = ((image.height as f64 / height as f64 / 2.0) as usize).max(1);
    let mut source_width = image.width as f64;
    let mut source_height = image.height as f64;
    if horizontal_factor > 1 || vertical_factor > 1 {
        image = reduce(image, horizontal_factor, vertical_factor, cancellation)?;
        source_width /= horizontal_factor as f64;
        source_height /= vertical_factor as f64;
    }
    resize_lanczos(
        image,
        width,
        height,
        source_width,
        source_height,
        cancellation,
    )
}

fn reduce(
    image: RgbImage,
    horizontal_factor: usize,
    vertical_factor: usize,
    cancellation: &Cancellation,
) -> Result<RgbImage, ProcessingError> {
    let width = image.width.div_ceil(horizontal_factor);
    let height = image.height.div_ceil(vertical_factor);
    let mut output = vec![0; checked_pixel_bytes(width, height)?];
    for row in 0..height {
        cancellation.check()?;
        let source_top = row * vertical_factor;
        let rows = vertical_factor.min(image.height - source_top);
        for column in 0..width {
            let source_left = column * horizontal_factor;
            let columns = horizontal_factor.min(image.width - source_left);
            let area = rows * columns;
            let complete = rows == vertical_factor && columns == horizontal_factor;
            let shift = complete
                && ((horizontal_factor == 1 && vertical_factor == 2)
                    || (horizontal_factor == 2 && vertical_factor == 1)
                    || (horizontal_factor == vertical_factor
                        && (horizontal_factor == 2 || horizontal_factor == 4)));
            let multiplier = (4_294_967_296.0_f32 / (area as f32 * 256.0)) as u32;
            for channel in 0..3 {
                let mut sum = (area / 2) as u32;
                for source_row in source_top..source_top + rows {
                    if source_row & 63 == 0 {
                        cancellation.check()?;
                    }
                    let offset = (source_row * image.width + source_left) * 3 + channel;
                    for source_column in 0..columns {
                        sum = sum.wrapping_add(image.pixels[offset + source_column * 3] as u32);
                    }
                }
                let value = if shift {
                    sum / area as u32
                } else {
                    sum.wrapping_mul(multiplier) >> 24
                };
                output[(row * width + column) * 3 + channel] = value as u8;
            }
        }
    }
    Ok(RgbImage {
        width,
        height,
        pixels: output,
    })
}

#[derive(Clone)]
struct FilterWeights {
    start: usize,
    coefficients: Vec<i32>,
}

fn resize_lanczos(
    mut image: RgbImage,
    width: usize,
    height: usize,
    source_width: f64,
    source_height: f64,
    cancellation: &Cancellation,
) -> Result<RgbImage, ProcessingError> {
    if image.width != width || source_width != width as f64 {
        let filters = build_filters(image.width, source_width, width);
        let mut horizontal = vec![0; checked_pixel_bytes(width, image.height)?];
        for row in 0..image.height {
            cancellation.check()?;
            for column in 0..width {
                let filter = &filters[column];
                for channel in 0..3 {
                    let mut sum = 1 << 21;
                    let offset = (row * image.width + filter.start) * 3 + channel;
                    for (index, coefficient) in filter.coefficients.iter().enumerate() {
                        sum += image.pixels[offset + index * 3] as i32 * coefficient;
                    }
                    horizontal[(row * width + column) * 3 + channel] =
                        (sum >> 22).clamp(0, 255) as u8;
                }
            }
        }
        image = RgbImage {
            width,
            height: image.height,
            pixels: horizontal,
        };
    }
    if image.height == height && source_height == height as f64 {
        return Ok(image);
    }
    let vertical_filters = build_filters(image.height, source_height, height);
    let mut output = vec![0; checked_pixel_bytes(width, height)?];
    for row in 0..height {
        cancellation.check()?;
        let filter = &vertical_filters[row];
        for column in 0..width {
            for channel in 0..3 {
                let mut sum = 1 << 21;
                for (index, coefficient) in filter.coefficients.iter().enumerate() {
                    let offset = ((filter.start + index) * width + column) * 3 + channel;
                    sum += image.pixels[offset] as i32 * coefficient;
                }
                output[(row * width + column) * 3 + channel] = (sum >> 22).clamp(0, 255) as u8;
            }
        }
    }
    Ok(RgbImage {
        width,
        height,
        pixels: output,
    })
}

fn build_filters(input_size: usize, extent: f64, output_size: usize) -> Vec<FilterWeights> {
    let mut filters = Vec::with_capacity(output_size);
    let scale = (extent as f32) as f64 / output_size as f64;
    let filter_scale = 1.0_f64.max(scale);
    let support = 3.0 * filter_scale;
    for index in 0..output_size {
        let center = (index as f64 + 0.5) * scale;
        let start = (center - support + 0.5).max(0.0) as usize;
        let end = input_size.min((center + support + 0.5) as usize);
        let mut weights = Vec::with_capacity(end - start);
        let mut total = 0.0;
        for position in 0..end - start {
            let coordinate = (position as f64 + start as f64 - center + 0.5) / filter_scale;
            let weight = if (-3.0..3.0).contains(&coordinate) {
                sinc(coordinate) * sinc(coordinate / 3.0)
            } else {
                0.0
            };
            weights.push(weight);
            total += weight;
        }
        let coefficients = weights
            .into_iter()
            .map(|weight| {
                let normalized = if total == 0.0 { weight } else { weight / total };
                (normalized * (1 << 22) as f64 + if normalized < 0.0 { -0.5 } else { 0.5 }) as i32
            })
            .collect();
        filters.push(FilterWeights {
            start,
            coefficients,
        });
    }
    filters
}

fn sinc(value: f64) -> f64 {
    if value == 0.0 {
        1.0
    } else {
        let angle = value * std::f64::consts::PI;
        angle.sin() / angle
    }
}

fn apply_lut(
    image: &RgbImage,
    cube_size: usize,
    domain_min: [f32; 3],
    domain_max: [f32; 3],
    lut_values: &[f32],
    cancellation: &Cancellation,
) -> Result<RgbImage, ProcessingError> {
    let mut output = vec![0; image.pixels.len()];
    output
        .par_chunks_mut(3)
        .zip(image.pixels.par_chunks(3))
        .enumerate()
        .try_for_each(|(index, (output_pixel, input_pixel))| {
            if index & 0x3fff == 0 {
                cancellation.check()?;
            }
            let input = [
                input_pixel[0] as f32 / 255.0,
                input_pixel[1] as f32 / 255.0,
                input_pixel[2] as f32 / 255.0,
            ];
            let transformed = sample_lut(cube_size, domain_min, domain_max, lut_values, input);
            for channel in 0..3 {
                let scaled = transformed[channel] * 255.0;
                output_pixel[channel] = scaled.round_ties_even().clamp(0.0, 255.0) as u8;
            }
            Ok::<(), ProcessingError>(())
        })?;
    Ok(RgbImage {
        width: image.width,
        height: image.height,
        pixels: output,
    })
}

fn sample_lut(
    size: usize,
    domain_min: [f32; 3],
    domain_max: [f32; 3],
    values: &[f32],
    input: [f32; 3],
) -> [f32; 3] {
    let mut normalized = [0.0_f32; 3];
    for channel in 0..3 {
        let span = domain_max[channel] - domain_min[channel];
        normalized[channel] =
            ((input[channel] - domain_min[channel]) / span).clamp(0.0, 1.0) * (size - 1) as f32;
    }
    let x = normalized[0] as usize;
    let y = normalized[1] as usize;
    let z = normalized[2] as usize;
    let x1 = (x + 1).min(size - 1);
    let y1 = (y + 1).min(size - 1);
    let z1 = (z + 1).min(size - 1);
    let fraction = [
        normalized[0] - x as f32,
        normalized[1] - y as f32,
        normalized[2] - z as f32,
    ];
    let a = lerp(
        read_lut(values, size, x, y, z),
        read_lut(values, size, x1, y, z),
        fraction[0],
    );
    let b = lerp(
        read_lut(values, size, x, y1, z),
        read_lut(values, size, x1, y1, z),
        fraction[0],
    );
    let c = lerp(
        read_lut(values, size, x, y, z1),
        read_lut(values, size, x1, y, z1),
        fraction[0],
    );
    let d = lerp(
        read_lut(values, size, x, y1, z1),
        read_lut(values, size, x1, y1, z1),
        fraction[0],
    );
    let lower = lerp(a, b, fraction[1]);
    let upper = lerp(c, d, fraction[1]);
    let output = lerp(lower, upper, fraction[2]);
    output.map(|channel| channel.clamp(0.0, 1.0))
}

fn read_lut(values: &[f32], size: usize, red: usize, green: usize, blue: usize) -> [f32; 3] {
    let index = (blue * size + green) * size + red;
    [
        values[index * 3],
        values[index * 3 + 1],
        values[index * 3 + 2],
    ]
}

fn lerp(start: [f32; 3], end: [f32; 3], amount: f32) -> [f32; 3] {
    [
        start[0] + (end[0] - start[0]) * amount,
        start[1] + (end[1] - start[1]) * amount,
        start[2] + (end[2] - start[2]) * amount,
    ]
}

fn checked_pixel_bytes(width: usize, height: usize) -> Result<usize, ProcessingError> {
    width
        .checked_mul(height)
        .and_then(|pixels| pixels.checked_mul(3))
        .ok_or_else(|| ProcessingError::Failure("图片像素缓冲区长度溢出。".to_owned()))
}

fn decode_rgb(path: &str) -> Result<RgbImage, ProcessingError> {
    let _apartment = ComApartment::enter()?;
    let factory: IWICImagingFactory = unsafe {
        CoCreateInstance(
            &CLSID_WICImagingFactory,
            None::<&IUnknown>,
            CLSCTX_INPROC_SERVER,
        )
        .map_err(|error| ProcessingError::Failure(format!("创建 WIC 解码器失败：{error}")))?
    };
    let path_wide = wide_path(path);
    let decoder: IWICBitmapDecoder = unsafe {
        factory
            .CreateDecoderFromFilename(
                PCWSTR(path_wide.as_ptr()),
                None,
                GENERIC_READ,
                WICDecodeMetadataCacheOnDemand,
            )
            .map_err(|error| {
                ProcessingError::Failure(format!("WIC 解码图片失败 {path}：{error}"))
            })?
    };
    let frame = unsafe {
        decoder.GetFrame(0).map_err(|error| {
            ProcessingError::Failure(format!("WIC 读取图片帧失败 {path}：{error}"))
        })?
    };
    let converter: IWICFormatConverter = unsafe {
        factory.CreateFormatConverter().map_err(|error| {
            ProcessingError::Failure(format!("创建 WIC 格式转换器失败：{error}"))
        })?
    };
    unsafe {
        converter
            .Initialize(
                &frame,
                &GUID_WICPixelFormat24bppRGB,
                WICBitmapDitherTypeNone,
                None::<&IWICPalette>,
                0.0,
                WICBitmapPaletteTypeCustom,
            )
            .map_err(|error| {
                ProcessingError::Failure(format!("WIC 转换图片像素格式失败 {path}：{error}"))
            })?;
    }
    let mut native_width = 0;
    let mut native_height = 0;
    unsafe {
        converter
            .GetSize(&mut native_width, &mut native_height)
            .map_err(|error| {
                ProcessingError::Failure(format!("WIC 读取图片尺寸失败 {path}：{error}"))
            })?;
    }
    let width = native_width as usize;
    let height = native_height as usize;
    if width == 0 || height == 0 {
        return Err(ProcessingError::Failure("参考图片尺寸无效。".to_owned()));
    }
    let stride = width
        .checked_mul(3)
        .ok_or_else(|| ProcessingError::Failure("图片行字节数溢出。".to_owned()))?;
    let mut pixels = vec![0; checked_pixel_bytes(width, height)?];
    unsafe {
        converter
            .CopyPixels(ptr::null(), stride as u32, &mut pixels)
            .map_err(|error| {
                ProcessingError::Failure(format!("WIC 复制图片像素失败 {path}：{error}"))
            })?;
    }
    Ok(RgbImage {
        width,
        height,
        pixels,
    })
}

fn encode_png(path: &str, image: &RgbImage) -> Result<(), ProcessingError> {
    let _apartment = ComApartment::enter()?;
    let factory: IWICImagingFactory = unsafe {
        CoCreateInstance(
            &CLSID_WICImagingFactory,
            None::<&IUnknown>,
            CLSCTX_INPROC_SERVER,
        )
        .map_err(|error| ProcessingError::Failure(format!("创建 WIC 编码器失败：{error}")))?
    };
    let path_wide = wide_path(path);
    let stream: IStream = unsafe {
        SHCreateStreamOnFileEx(
            PCWSTR(path_wide.as_ptr()),
            0x1011,
            0x80,
            true,
            None::<&IStream>,
        )
        .map_err(|error| ProcessingError::Failure(format!("创建 PNG 输出流失败 {path}：{error}")))?
    };
    let encoder: IWICBitmapEncoder = unsafe {
        factory
            .CreateEncoder(&GUID_ContainerFormatPng, ptr::null())
            .map_err(|error| {
                ProcessingError::Failure(format!("创建 WIC PNG 编码器失败：{error}"))
            })?
    };
    unsafe {
        encoder
            .Initialize(&stream, WICBitmapEncoderNoCache)
            .map_err(|error| {
                ProcessingError::Failure(format!("初始化 WIC PNG 编码器失败：{error}"))
            })?;
    }
    let mut frame = None;
    let mut options = None;
    unsafe {
        encoder
            .CreateNewFrame(&mut frame, &mut options)
            .map_err(|error| ProcessingError::Failure(format!("创建 WIC PNG 帧失败：{error}")))?;
    }
    let frame: IWICBitmapFrameEncode =
        frame.ok_or_else(|| ProcessingError::Failure("WIC PNG 编码器没有创建帧。".to_owned()))?;
    unsafe {
        frame
            .Initialize(options.as_ref())
            .map_err(|error| ProcessingError::Failure(format!("初始化 WIC PNG 帧失败：{error}")))?;
        frame
            .SetSize(image.width as u32, image.height as u32)
            .map_err(|error| ProcessingError::Failure(format!("设置 WIC PNG 尺寸失败：{error}")))?;
    }
    let mut pixel_format = GUID_WICPixelFormat24bppRGB;
    unsafe {
        frame.SetPixelFormat(&mut pixel_format).map_err(|error| {
            ProcessingError::Failure(format!("设置 WIC PNG 像素格式失败：{error}"))
        })?;
    }
    let pixels = if pixel_format == GUID_WICPixelFormat24bppRGB {
        image.pixels.clone()
    } else if pixel_format == GUID_WICPixelFormat24bppBGR {
        let mut bgr = image.pixels.clone();
        for pixel in bgr.chunks_exact_mut(3) {
            pixel.swap(0, 2);
        }
        bgr
    } else {
        return Err(ProcessingError::Failure(format!(
            "Windows PNG 编码器未接受 RGB/BGR 8 位像素格式，实际格式 {pixel_format:?}。"
        )));
    };
    unsafe {
        frame
            .WritePixels(image.height as u32, (image.width * 3) as u32, &pixels)
            .map_err(|error| {
                ProcessingError::Failure(format!("写入 WIC PNG 像素失败 {path}：{error}"))
            })?;
        frame.Commit().map_err(|error| {
            ProcessingError::Failure(format!("完成 WIC PNG 帧失败 {path}：{error}"))
        })?;
        encoder.Commit().map_err(|error| {
            ProcessingError::Failure(format!("完成 WIC PNG 编码失败 {path}：{error}"))
        })?;
        stream.Commit(STGC(0)).map_err(|error| {
            ProcessingError::Failure(format!("刷新 PNG 输出流失败 {path}：{error}"))
        })?;
    }
    Ok(())
}

fn wide_path(path: &str) -> Vec<u16> {
    use std::os::windows::ffi::OsStrExt;
    std::ffi::OsStr::new(path)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

struct ComApartment {
    should_uninitialize: bool,
}

impl ComApartment {
    fn enter() -> Result<Self, ProcessingError> {
        let status = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        if status.0 < 0 && status.0 != RPC_E_CHANGED_MODE {
            return Err(ProcessingError::Failure(format!(
                "初始化 WIC COM apartment 失败：{status:?}"
            )));
        }
        Ok(Self {
            should_uninitialize: status.0 >= 0,
        })
    }
}

impl Drop for ComApartment {
    fn drop(&mut self) {
        if self.should_uninitialize {
            unsafe { CoUninitialize() };
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn trilinear_sampling_uses_cube_red_major_order() {
        let size = 2;
        let mut values = Vec::new();
        for blue in 0..size {
            for green in 0..size {
                for red in 0..size {
                    values.extend([red as f32, green as f32, blue as f32]);
                }
            }
        }
        let sampled = sample_lut(size, [0.0; 3], [1.0; 3], &values, [0.25, 0.5, 0.75]);
        assert_eq!(sampled, [0.25, 0.5, 0.75]);
    }

    #[test]
    fn round_ties_even_matches_dotnet_byte_rounding() {
        assert_eq!(10.5_f32.round_ties_even() as u8, 10);
        assert_eq!(11.5_f32.round_ties_even() as u8, 12);
    }
}
