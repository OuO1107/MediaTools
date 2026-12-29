//! `layout.export.batch`: photo-layout canvas composition and export.

use super::codec::{self, EncodeOptions, Image, OutputFormat};
use super::scale;
use crate::{Cancellation, ProcessingError, batch_response};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::Path;

const MAXIMUM_PIXELS: f64 = 40_000_000.0;
const MAXIMUM_DIMENSION: f64 = 16_000.0;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BatchRequest {
    items: Vec<Item>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Item {
    #[serde(default)]
    index: usize,
    output_path: String,
    format: String,
    maximum_file_bytes: i64,
    ppi: i32,
    output_width: i32,
    background_b: u8,
    background_g: u8,
    background_r: u8,
    transparent_background: bool,
    bounds: Bounds,
    pixels_per_unit: f64,
    photos: Vec<Photo>,
    watermark: Option<Watermark>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Bounds {
    left: f64,
    top: f64,
    width: f64,
    height: f64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Photo {
    source_path: String,
    x: f64,
    y: f64,
    width: f64,
    height: f64,
    image_scale: f64,
    image_offset_x: f64,
    image_offset_y: f64,
    rotation_degrees: f64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Watermark {
    source_path: String,
    split_ratio: f64,
    top_enabled: bool,
    bottom_enabled: bool,
    width_percent: f64,
    top_x_percent: f64,
    top_y_percent: f64,
    bottom_x_percent: f64,
    bottom_y_percent: f64,
    opacity: f64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ItemResult {
    index: usize,
    width: u32,
    height: u32,
    bytes: u64,
    quality: i32,
}

pub(crate) fn execute(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: BatchRequest = serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("拼版批量请求无效：{error}")))?;
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            process_item(item, cancel).and_then(|result| {
                serde_json::to_value(result)
                    .map_err(|error| ProcessingError::Failure(error.to_string()))
            })
        })
        .collect();
    batch_response(results, cancel)
}

fn process_item(item: &Item, cancel: &Cancellation) -> Result<ItemResult, ProcessingError> {
    cancel.check()?;
    let is_png = match item.format.to_ascii_lowercase().as_str() {
        "png" => true,
        "jpeg" | "jpg" => false,
        other => {
            return Err(ProcessingError::Failure(format!(
                "不支持的拼版输出格式：{other}"
            )))
        }
    };
    let bounds = &item.bounds;
    let natural_width = bounds.width * item.pixels_per_unit;
    let natural_height = bounds.height * item.pixels_per_unit;
    if !natural_width.is_finite()
        || !natural_height.is_finite()
        || natural_width <= 0.0
        || natural_height <= 0.0
    {
        return Err(ProcessingError::Failure("拼版像素尺寸无效。 ".to_owned()));
    }
    let mut scale = if item.output_width > 0 {
        item.output_width as f64 / natural_width
    } else {
        1.0
    };
    scale = scale.min(MAXIMUM_DIMENSION / natural_width);
    scale = scale.min(MAXIMUM_DIMENSION / natural_height);
    scale = scale.min((MAXIMUM_PIXELS / (natural_width * natural_height)).sqrt());
    if !scale.is_finite() || scale <= 0.0 {
        return Err(ProcessingError::Failure("拼版像素尺寸超出安全范围。 ".to_owned()));
    }
    let result = if is_png {
        let width = (natural_width * scale).round_ties_even().max(1.0) as u32;
        let height = (natural_height * scale).round_ties_even().max(1.0) as u32;
        let canvas = render_canvas(item, width, height, scale, true, cancel)?;
        let output = OutputFormat::Png;
        let options = EncodeOptions {
            format: output,
            quality: None,
            dpi_x: item.ppi as f64,
            dpi_y: item.ppi as f64,
            metadata_source: None,
        };
        encode_cleanup(
            &item.output_path,
            &canvas,
            &options,
            cancel,
        )?;
        let bytes = codec::file_length(&item.output_path)?;
        ItemResult {
            index: item.index,
            width,
            height,
            bytes,
            quality: 100,
        }
    } else {
        let mut result = None;
        for attempt in 0..12u32 {
            cancel.check()?;
            if attempt > 0 {
                scale *= 0.82;
            }
            let width = (natural_width * scale).round_ties_even().max(1.0) as u32;
            let height = (natural_height * scale).round_ties_even().max(1.0) as u32;
            let canvas = render_canvas(item, width, height, scale, false, cancel)?;
            for quality in (48..=92).rev().step_by(8) {
                cancel.check()?;
                if Path::new(&item.output_path).exists() {
                    let _ = std::fs::remove_file(&item.output_path);
                }
                let options = EncodeOptions {
                    format: OutputFormat::Jpeg,
                    quality: Some(quality),
                    dpi_x: item.ppi as f64,
                    dpi_y: item.ppi as f64,
                    metadata_source: None,
                };
                if let Err(error) = codec::encode(&item.output_path, &canvas, &options, cancel) {
                    codec::cleanup(&item.output_path);
                    return Err(error);
                }
                let bytes = match codec::file_length(&item.output_path) {
                    Ok(bytes) => bytes,
                    Err(error) => {
                        codec::cleanup(&item.output_path);
                        return Err(error);
                    }
                };
                if bytes > item.maximum_file_bytes as u64 {
                    continue;
                }
                cancel.check()?;
                result = Some(ItemResult {
                    index: item.index,
                    width,
                    height,
                    bytes,
                    quality,
                });
                break;
            }
            if result.is_some() {
                break;
            }
        }
        match result {
            Some(result) => result,
            None => {
                codec::cleanup(&item.output_path);
                let mb = item.maximum_file_bytes.max(0) as f64 / (1024.0 * 1024.0);
                return Err(ProcessingError::Failure(format!(
                    "这组成品仍超过 {}MB 上限，未生成超限文件。 ",
                    format_compact(mb)
                )));
            }
        }
    };
    Ok(result)
}

fn format_compact(value: f64) -> String {
    let text = format!("{value:.2}");
    let trimmed = text.trim_end_matches('0').trim_end_matches('.');
    if trimmed.is_empty() {
        "0".to_owned()
    } else {
        trimmed.to_owned()
    }
}

fn encode_cleanup(
    path: &str,
    image: &Image,
    options: &EncodeOptions<'_>,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    if let Err(error) = codec::encode(path, image, options, cancel) {
        codec::cleanup(path);
        return Err(error);
    }
    Ok(())
}

fn render_canvas(
    item: &Item,
    width: u32,
    height: u32,
    scale: f64,
    is_png: bool,
    cancel: &Cancellation,
) -> Result<Image, ProcessingError> {
    cancel.check()?;
    let byte_count = width as u64 * height as u64 * 4;
    if byte_count > i32::MAX as u64 {
        return Err(ProcessingError::Failure("成品像素尺寸超出安全范围。 ".to_owned()));
    }
    let transparent = is_png && item.transparent_background;
    let (blue, green, red, alpha) = if transparent {
        (0u8, 0u8, 0u8, 0u8)
    } else {
        (item.background_b, item.background_g, item.background_r, 255u8)
    };
    let mut pixels = vec![0u8; byte_count as usize];
    for pixel in pixels.chunks_exact_mut(4) {
        pixel[0] = blue;
        pixel[1] = green;
        pixel[2] = red;
        pixel[3] = alpha;
    }
    let bounds = &item.bounds;
    let pixels_per_unit = item.pixels_per_unit * scale;
    for photo in &item.photos {
        cancel.check()?;
        let left = round_half_even_clamped((photo.x - bounds.left) * pixels_per_unit, 0, width as i64);
        let top = round_half_even_clamped((photo.y - bounds.top) * pixels_per_unit, 0, height as i64);
        let right = round_half_even_clamped(
            (photo.x + photo.width - bounds.left) * pixels_per_unit,
            0,
            width as i64,
        );
        let bottom = round_half_even_clamped(
            (photo.y + photo.height - bounds.top) * pixels_per_unit,
            0,
            height as i64,
        );
        let tile_width = right - left;
        let tile_height = bottom - top;
        if tile_width <= 0 || tile_height <= 0 {
            continue;
        }
        let tile_width = tile_width as u32;
        let tile_height = tile_height as u32;
        let decoded = codec::decode(&photo.source_path, true, 0, cancel)?;
        if decoded.width == 0 || decoded.height == 0 {
            return Err(ProcessingError::Failure(format!(
                "无法读取原图尺寸：{}",
                file_name(&photo.source_path)
            )));
        }
        let fit = ((tile_width as f64 / decoded.width as f64)
            .max(tile_height as f64 / decoded.height as f64))
        .max(0.0);
        let image_scale = photo.image_scale.clamp(1.0, 6.0);
        let scaled_width = tile_width.max((decoded.width as f64 * fit * image_scale).ceil() as u32);
        let scaled_height =
            tile_height.max((decoded.height as f64 * fit * image_scale).ceil() as u32);
        let max_left = scaled_width - tile_width;
        let max_top = scaled_height - tile_height;
        let crop_left = round_half_even_clamped(
            max_left as f64 * (0.5 + photo.image_offset_x.clamp(-1.0, 1.0) / 2.0),
            0,
            max_left as i64,
        ) as u32;
        let crop_top = round_half_even_clamped(
            max_top as f64 * (0.5 + photo.image_offset_y.clamp(-1.0, 1.0) / 2.0),
            0,
            max_top as i64,
        ) as u32;
        let resized = scale::resize(&decoded, scaled_width, scaled_height, cancel)?;
        let mut tile = scale::crop(&resized, crop_left, crop_top, tile_width, tile_height)?;
        rotate_pixels(&mut tile.pixels, tile_width as usize, tile_height as usize, photo.rotation_degrees);
        composite_pixels(
            &mut pixels,
            width as usize,
            &tile.pixels,
            left as usize,
            top as usize,
            tile_width as usize,
            tile_height as usize,
        );
    }
    if let Some(watermark) = item.watermark.as_ref() {
        if watermark.top_enabled || watermark.bottom_enabled {
            apply_watermark(&mut pixels, width, height, watermark, cancel)?;
        }
    }
    Ok(Image::new(width, height, pixels, true))
}

fn file_name(path: &str) -> String {
    Path::new(path)
        .file_name()
        .and_then(|name| name.to_str())
        .unwrap_or(path)
        .to_owned()
}

fn round_half_even_clamped(value: f64, min: i64, max: i64) -> i64 {
    if !value.is_finite() {
        return min;
    }
    (value.round_ties_even() as i64).clamp(min, max)
}

fn composite_pixels(
    canvas: &mut [u8],
    canvas_width: usize,
    source: &[u8],
    left: usize,
    top: usize,
    width: usize,
    height: usize,
) {
    for y in 0..height {
        for x in 0..width {
            let source_offset = (y * width + x) * 4;
            let target_offset = ((top + y) * canvas_width + left + x) * 4;
            let source_alpha = source[source_offset + 3] as i32;
            if source_alpha == 0 {
                continue;
            }
            if source_alpha == 255 {
                canvas[target_offset..target_offset + 4]
                    .copy_from_slice(&source[source_offset..source_offset + 4]);
                continue;
            }
            let inverse = 255 - source_alpha;
            for channel in 0..3 {
                let value = source[source_offset + channel] as i32
                    + (canvas[target_offset + channel] as i32 * inverse + 127) / 255;
                canvas[target_offset + channel] = value.clamp(0, 255) as u8;
            }
            let value = source_alpha
                + (canvas[target_offset + 3] as i32 * inverse + 127) / 255;
            canvas[target_offset + 3] = value.clamp(0, 255) as u8;
        }
    }
}

fn rotate_pixels(pixels: &mut [u8], width: usize, height: usize, angle_degrees: f64) {
    if !angle_degrees.is_finite() || (angle_degrees % 360.0).abs() < 0.001 {
        return;
    }
    let source = pixels.to_vec();
    let radians = angle_degrees * std::f64::consts::PI / 180.0;
    let cosine = radians.cos();
    let sine = radians.sin();
    let center_x = (width as f64 - 1.0) / 2.0;
    let center_y = (height as f64 - 1.0) / 2.0;
    for y in 0..height {
        for x in 0..width {
            let dx = x as f64 - center_x;
            let dy = y as f64 - center_y;
            let source_x = cosine * dx + sine * dy + center_x;
            let source_y = -sine * dx + cosine * dy + center_y;
            let target_offset = (y * width + x) * 4;
            if source_x < 0.0
                || source_y < 0.0
                || source_x >= width as f64
                || source_y >= height as f64
            {
                pixels[target_offset..target_offset + 4].fill(0);
                continue;
            }
            let x0 = source_x as usize;
            let y0 = source_y as usize;
            let x1 = (x0 + 1).min(width - 1);
            let y1 = (y0 + 1).min(height - 1);
            let fx = source_x - x0 as f64;
            let fy = source_y - y0 as f64;
            for channel in 0..4 {
                let top = source[(y0 * width + x0) * 4 + channel] as f64 * (1.0 - fx)
                    + source[(y0 * width + x1) * 4 + channel] as f64 * fx;
                let bottom = source[(y1 * width + x0) * 4 + channel] as f64 * (1.0 - fx)
                    + source[(y1 * width + x1) * 4 + channel] as f64 * fx;
                let value = (top * (1.0 - fy) + bottom * fy).round_ties_even();
                pixels[target_offset + channel] = value.clamp(0.0, 255.0) as u8;
            }
        }
    }
}

fn apply_watermark(
    canvas: &mut [u8],
    width: u32,
    height: u32,
    watermark: &Watermark,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    if !Path::new(&watermark.source_path).exists() {
        return Err(ProcessingError::Failure(format!(
            "拼版水印来源不可用，请重新选择水印。 {}",
            watermark.source_path
        )));
    }
    let source = codec::decode(&watermark.source_path, true, 40_000_000, cancel)?;
    if source.width == 0 || source.height < 2 || source.width as u64 * source.height as u64 > 40_000_000 {
        return Err(ProcessingError::Failure("水印图片尺寸超出安全范围。".to_owned()));
    }
    let split_ratio = if watermark.split_ratio.is_finite() {
        watermark.split_ratio.clamp(0.05, 0.95)
    } else {
        0.5
    };
    let split_y = round_half_even_clamped(
        source.height as f64 * split_ratio,
        1,
        source.height as i64 - 1,
    ) as u32;
    let width_percent = if watermark.width_percent.is_finite() {
        watermark.width_percent.clamp(5.0, 100.0)
    } else {
        100.0
    };
    let opacity = if watermark.opacity.is_finite() {
        watermark.opacity.clamp(0.0, 1.0)
    } else {
        1.0
    };
    if watermark.top_enabled {
        let x = normalize_percent(watermark.top_x_percent, 50.0);
        let y = normalize_percent(watermark.top_y_percent, 0.0);
        blend_watermark_part(
            canvas,
            width,
            height,
            &source.pixels,
            source.width,
            0,
            split_y,
            width_percent / 100.0,
            x / 100.0,
            y / 100.0,
            opacity,
            cancel,
        )?;
    }
    if watermark.bottom_enabled {
        let x = normalize_percent(watermark.bottom_x_percent, 50.0);
        let y = normalize_percent(watermark.bottom_y_percent, 100.0);
        blend_watermark_part(
            canvas,
            width,
            height,
            &source.pixels,
            source.width,
            split_y,
            source.height - split_y,
            width_percent / 100.0,
            x / 100.0,
            y / 100.0,
            opacity,
            cancel,
        )?;
    }
    Ok(())
}

fn normalize_percent(value: f64, default: f64) -> f64 {
    if value.is_finite() {
        value.clamp(0.0, 100.0)
    } else {
        default
    }
}

#[allow(clippy::too_many_arguments)]
fn blend_watermark_part(
    canvas: &mut [u8],
    width: u32,
    height: u32,
    source: &[u8],
    source_width: u32,
    source_y: u32,
    source_height: u32,
    width_ratio: f64,
    x_position: f64,
    y_position: f64,
    opacity: f64,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    let mark_width = round_half_even_clamped(
        width as f64 * width_ratio,
        1,
        width as i64,
    ) as i64;
    let mark_height = ((source_height as f64 * mark_width as f64 / source_width as f64)
        .round_ties_even() as i64)
        .max(1);
    let left = round_half_even_clamped(
        (width as f64 - mark_width as f64) * x_position.clamp(0.0, 1.0),
        i64::MIN / 4,
        i64::MAX / 4,
    );
    let top = round_half_even_clamped(
        (height as f64 - mark_height as f64) * y_position.clamp(0.0, 1.0),
        i64::MIN / 4,
        i64::MAX / 4,
    );
    let visible_top = top.max(0);
    let visible_bottom = (top + mark_height).min(height as i64);
    let visible_left = left.max(0);
    let visible_right = (left + mark_width).min(width as i64);
    if visible_top >= visible_bottom || visible_left >= visible_right {
        return Ok(());
    }
    for y in visible_top..visible_bottom {
        cancel.check()?;
        let source_row = (source_y as i64
            + ((y - top) * source_height as i64 / mark_height).clamp(0, source_height as i64 - 1))
            as usize;
        for x in visible_left..visible_right {
            let source_column = ((x - left) * source_width as i64 / mark_width)
                .clamp(0, source_width as i64 - 1) as usize;
            let source_offset = (source_row * source_width as usize + source_column) * 4;
            let target_offset = (y as usize * width as usize + x as usize) * 4;
            let alpha = source[source_offset + 3] as f64 / 255.0 * opacity;
            if alpha <= 0.0 {
                continue;
            }
            let inverse = 1.0 - alpha;
            for channel in 0..3 {
                let value = (source[source_offset + channel] as f64 * opacity
                    + canvas[target_offset + channel] as f64 * inverse)
                    .round_ties_even();
                canvas[target_offset + channel] = value.clamp(0.0, 255.0) as u8;
            }
            let value = (alpha * 255.0 + canvas[target_offset + 3] as f64 * inverse)
                .round_ties_even();
            canvas[target_offset + 3] = value.clamp(0.0, 255.0) as u8;
        }
    }
    Ok(())
}
