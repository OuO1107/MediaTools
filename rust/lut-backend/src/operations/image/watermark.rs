//! `watermark.render.batch`: full-frame/local overlay rendering.

use super::codec::{self, EncodeOptions, Image, OutputFormat};
use super::scale;
use crate::{Cancellation, ProcessingError, batch_response};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, LazyLock};

// 原图、缩放后的标章和编码缓冲会同时驻留。多个批次也共用这两个工作线程。
static RENDER_POOL: LazyLock<Result<rayon::ThreadPool, rayon::ThreadPoolBuildError>> =
    LazyLock::new(|| rayon::ThreadPoolBuilder::new().num_threads(2).build());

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
    source_path: String,
    watermark_path: String,
    output_path: String,
    extension: String,
    quality: i32,
    keep_metadata: bool,
    opacity: f64,
    x: i64,
    y: i64,
    width: i64,
    height: i64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ItemResult {
    index: usize,
    width: u32,
    height: u32,
    bytes: u64,
}

pub(crate) fn execute(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let batch: BatchRequest = serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("水印批量请求无效：{error}")))?;
    let pool = RENDER_POOL.as_ref().map_err(|error| {
        ProcessingError::Failure(format!("创建水印工作线程失败：{error}"))
    })?;
    pool.install(|| render_batch(&batch, cancel))
}

fn render_batch(batch: &BatchRequest, cancel: &Cancellation) -> Result<Value, ProcessingError> {
    // A batch normally shares one stamp PNG across every item. Validate/decode
    // each distinct stamp once and share the immutable pixels across workers.
    let mut marks: HashMap<&str, Result<Arc<Image>, String>> = HashMap::new();
    for item in &batch.items {
        if marks.contains_key(item.watermark_path.as_str()) {
            continue;
        }
        let entry = match codec::decode(&item.watermark_path, true, 128_000_000, cancel) {
            Ok(image) => Ok(Arc::new(image)),
            Err(ProcessingError::Failure(message)) => Err(message),
            Err(ProcessingError::Cancelled) => return Err(ProcessingError::Cancelled),
            Err(ProcessingError::TimedOut) => return Err(ProcessingError::TimedOut),
        };
        marks.insert(item.watermark_path.as_str(), entry);
    }
    let results = batch
        .items
        .par_iter()
        .map(|item| {
            let mark = marks
                .get(item.watermark_path.as_str())
                .expect("every watermark path was decoded");
            process_item(item, mark, cancel).and_then(|result| {
                serde_json::to_value(result)
                    .map_err(|error| ProcessingError::Failure(error.to_string()))
            })
        })
        .collect();
    batch_response(results, cancel)
}

fn process_item(
    item: &Item,
    mark: &Result<Arc<Image>, String>,
    cancel: &Cancellation,
) -> Result<ItemResult, ProcessingError> {
    cancel.check()?;
    let source = codec::decode(&item.source_path, true, 128_000_000, cancel)?;
    let width_i = source.width as i64;
    let height = source.height as i64;
    let left = item.x.max(0);
    let top = item.y.max(0);
    let visible_width = (width_i.min(item.x.saturating_add(item.width)) - left).max(0);
    let visible_height = (height.min(item.y.saturating_add(item.height)) - top).max(0);
    if visible_width <= 0
        || visible_height <= 0
        || !(item.opacity > 0.0 && item.opacity <= 1.0)
    {
        return Err(ProcessingError::Failure(
            "水印不可见，请调整位置和不透明度。".to_owned(),
        ));
    }
    if item.width <= 0
        || item.height <= 0
        || item.width > 65535
        || item.height > 65535
        || item.width.saturating_mul(item.height) > 160_000_000
    {
        return Err(ProcessingError::Failure(
            "水印铺满后尺寸过大，请改用等比居中或更换水印。".to_owned(),
        ));
    }
    cancel.check()?;
    let mark = match mark {
        Ok(mark) => mark,
        Err(message) => return Err(ProcessingError::Failure(message.clone())),
    };
    let scaled_mark = scale::resize(mark, item.width as u32, item.height as u32, cancel)?;
    let bounds_x = (left - item.x) as u32;
    let bounds_y = (top - item.y) as u32;
    let overlay = scale::crop(
        &scaled_mark,
        bounds_x,
        bounds_y,
        visible_width as u32,
        visible_height as u32,
    )?;
    let mut output = source;
    composite(
        &mut output,
        left as usize,
        top as usize,
        &overlay,
        item.opacity,
        cancel,
    )?;
    cancel.check()?;
    let format = OutputFormat::from_extension(&item.extension)?;
    if Path::new(&item.output_path).exists() {
        return Err(ProcessingError::Failure(format!(
            "输出文件已存在：{}",
            item.output_path
        )));
    }
    let options = EncodeOptions {
        format,
        quality: if format == OutputFormat::Jpeg {
            Some(item.quality)
        } else {
            None
        },
        dpi_x: output.dpi_x,
        dpi_y: output.dpi_y,
        metadata_source: if item.keep_metadata {
            Some(item.source_path.as_str())
        } else {
            None
        },
    };
    if let Err(error) = codec::encode(&item.output_path, &output, &options, cancel) {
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
    Ok(ItemResult {
        index: item.index,
        width: output.width,
        height: output.height,
        bytes,
    })
}

fn composite(
    base: &mut Image,
    left: usize,
    top: usize,
    overlay: &Image,
    opacity: f64,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    let opacity_int = (255.0 * opacity).round_ties_even() as i32;
    let mut visible = false;
    let base_width = base.width as usize;
    for row in 0..overlay.height as usize {
        if row & 31 == 0 {
            cancel.check()?;
        }
        let target_start = ((top + row) * base_width + left) * 4;
        let source_start = row * overlay.width as usize * 4;
        for column in 0..overlay.width as usize {
            let source_offset = source_start + column * 4;
            let target_offset = target_start + column * 4;
            let alpha = (overlay.pixels[source_offset + 3] as i32 * opacity_int + 127) / 255;
            if alpha == 0 {
                continue;
            }
            visible = true;
            for channel in 0..4 {
                let value = overlay.pixels[source_offset + channel] as i32 * opacity_int
                    + base.pixels[target_offset + channel] as i32 * (255 - alpha);
                base.pixels[target_offset + channel] = ((value + 127) / 255) as u8;
            }
        }
    }
    if !visible {
        return Err(ProcessingError::Failure(
            "当前可见区域内的水印完全透明，请调整位置或适配方式。".to_owned(),
        ));
    }
    Ok(())
}
