//! WIC Fant resampling for premultiplied BGRA images. Using the same WIC
//! interpolation mode as the previous WinRT pipeline keeps visual parity while
//! avoiding a slow per-pixel software kernel on large upscales.

use super::codec::{self, ComApartment, Image};
use crate::{Cancellation, ProcessingError};
use windows::Win32::Graphics::Imaging::{
    GUID_WICPixelFormat32bppBGRA, GUID_WICPixelFormat32bppPBGRA, WICBitmapInterpolationModeFant,
};

pub fn resize_premul(
    source: &Image,
    width: u32,
    height: u32,
    cancel: &Cancellation,
) -> Result<Image, ProcessingError> {
    cancel.check()?;
    if source.width == width && source.height == height {
        return Ok(source.clone());
    }
    if width == 0 || height == 0 {
        return Err(ProcessingError::Failure("目标像素尺寸无效。".to_owned()));
    }
    let stride = source
        .width
        .checked_mul(4)
        .ok_or_else(|| ProcessingError::Failure("目标像素尺寸无效。".to_owned()))?;
    let byte_count = (width as usize)
        .checked_mul(height as usize)
        .and_then(|pixels| pixels.checked_mul(4))
        .ok_or_else(|| ProcessingError::Failure("目标像素尺寸无效。".to_owned()))?;
    let _apartment = ComApartment::enter()?;
    let factory = codec::factory()?;
    let format = if source.premultiplied {
        &GUID_WICPixelFormat32bppPBGRA
    } else {
        &GUID_WICPixelFormat32bppBGRA
    };
    let bitmap = unsafe {
        factory
            .CreateBitmapFromMemory(source.width, source.height, format, stride, &source.pixels)
            .map_err(|error| ProcessingError::Failure(format!("创建缩放源位图失败：{error}")))?
    };
    let scaler = unsafe {
        factory
            .CreateBitmapScaler()
            .map_err(|error| ProcessingError::Failure(format!("创建 WIC 缩放器失败：{error}")))?
    };
    unsafe {
        scaler
            .Initialize(&bitmap, width, height, WICBitmapInterpolationModeFant)
            .map_err(|error| ProcessingError::Failure(format!("WIC 缩放初始化失败：{error}")))?;
    }
    let mut output = vec![0u8; byte_count];
    let target_stride = width * 4;
    unsafe {
        scaler
            .CopyPixels(std::ptr::null(), target_stride, &mut output)
            .map_err(|error| ProcessingError::Failure(format!("WIC 缩放读取像素失败：{error}")))?;
    }
    cancel.check()?;
    Ok(Image::new(width, height, output, source.premultiplied))
}

/// Backwards-compatible alias used by watermark/layout operations.
pub fn resize(
    source: &Image,
    width: u32,
    height: u32,
    cancel: &Cancellation,
) -> Result<Image, ProcessingError> {
    resize_premul(source, width, height, cancel)
}

/// Crops a region from an image, returning invalid if the region is not inside it.
pub fn crop(
    source: &Image,
    x: u32,
    y: u32,
    width: u32,
    height: u32,
) -> Result<Image, ProcessingError> {
    if x + width > source.width || y + height > source.height || width == 0 || height == 0 {
        return Err(ProcessingError::Failure("裁切区域超出图片尺寸。".to_owned()));
    }
    let mut output = vec![0u8; width as usize * height as usize * 4];
    let source_stride = source.width as usize * 4;
    let target_stride = width as usize * 4;
    for row in 0..height as usize {
        let source_start = (y as usize + row) * source_stride + x as usize * 4;
        output[row * target_stride..(row + 1) * target_stride]
            .copy_from_slice(&source.pixels[source_start..source_start + target_stride]);
    }
    Ok(Image {
        width,
        height,
        pixels: output,
        premultiplied: source.premultiplied,
        dpi_x: source.dpi_x,
        dpi_y: source.dpi_y,
    })
}
