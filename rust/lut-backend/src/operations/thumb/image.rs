//! 本地图像缩略图解码、缩放与编码（WIC），复刻 WicImageProbe 的格式校验、
//! EXIF 方向、sRGB 色彩管理、Fant 缩放与预乘 BGRA 输出规则。

use crate::{Cancellation, ProcessingError};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;
use std::ptr;
use windows::Win32::Foundation::GENERIC_READ;
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_ContainerFormatBmp, GUID_ContainerFormatHeif,
    GUID_ContainerFormatJpeg, GUID_ContainerFormatPng, GUID_ContainerFormatTiff,
    GUID_ContainerFormatWebp, GUID_WICPixelFormat24bppBGR, GUID_WICPixelFormat32bppBGRA,
    GUID_WICPixelFormat32bppPBGRA, IWICBitmapDecoder, IWICBitmapEncoder, IWICBitmapFrameDecode,
    IWICBitmapFrameEncode, IWICBitmapSource, IWICFormatConverter, IWICImagingFactory, IWICPalette,
    WICBitmapDitherTypeNone, WICBitmapEncoderNoCache, WICBitmapInterpolationModeFant,
    WICBitmapPaletteTypeCustom, WICDecodeMetadataCacheOnDemand,
};
use windows::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
    IStream, STGC,
};
use windows::Win32::UI::Shell::SHCreateStreamOnFileEx;
use windows::core::{GUID, IUnknown, PCWSTR};

const RPC_E_CHANGED_MODE: i32 = 0x8001_0106_u32 as i32;
const MAX_IMAGE_EDGE: u32 = 65_535;
const MAX_IMAGE_PIXELS: u64 = 128_000_000;

pub(crate) struct ProcessedImage {
    pub width: u32,
    pub height: u32,
}

pub(crate) enum ImageMode {
    Probe,
    ThumbnailPng { output_path: String, max_edge: u32 },
    ThumbnailBgra { output_path: String, max_edge: u32 },
    ValidatePng,
}

pub(crate) fn wide_path(path: &str) -> Vec<u16> {
    use std::os::windows::ffi::OsStrExt;
    std::ffi::OsStr::new(path)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

pub(crate) struct ComApartment {
    should_uninitialize: bool,
}

impl ComApartment {
    pub(crate) fn enter() -> Result<Self, ProcessingError> {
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

fn expected_container(extension: &str) -> Result<GUID, ProcessingError> {
    match extension {
        ".jpg" | ".jpeg" => Ok(GUID_ContainerFormatJpeg),
        ".png" => Ok(GUID_ContainerFormatPng),
        ".webp" => Ok(GUID_ContainerFormatWebp),
        ".bmp" => Ok(GUID_ContainerFormatBmp),
        ".tif" | ".tiff" => Ok(GUID_ContainerFormatTiff),
        ".heic" | ".heif" => Ok(GUID_ContainerFormatHeif),
        _ => Err(ProcessingError::Failure("不支持该图片格式。".to_owned())),
    }
}

fn check_animation(path: &str, png: bool, cancel: &Cancellation) -> Result<(), ProcessingError> {
    let mut file = File::open(path)
        .map_err(|error| ProcessingError::Failure(format!("无法打开图片 {path}：{error}")))?;
    if png {
        let length = file.metadata().map(|meta| meta.len()).unwrap_or(0);
        let mut position: i64 = 8;
        while position + 8 <= length as i64 {
            cancel.check()?;
            file.seek(SeekFrom::Start(position as u64))
                .map_err(|error| ProcessingError::Failure(format!("读取图片失败：{error}")))?;
            let mut header = [0u8; 8];
            file.read_exact(&mut header)
                .map_err(|error| ProcessingError::Failure(format!("读取图片失败：{error}")))?;
            if &header[4..8] == b"acTL" {
                return Err(ProcessingError::Failure("不支持动态 PNG。".to_owned()));
            }
            if &header[4..8] == b"IDAT" {
                break;
            }
            let chunk = u32::from_be_bytes([header[0], header[1], header[2], header[3]]) as i64;
            position += 12 + chunk;
        }
        return Ok(());
    }
    let mut header = [0u8; 21];
    file.read_exact(&mut header)
        .map_err(|_| ProcessingError::Failure("读取 WebP 文件头失败。".to_owned()))?;
    if &header[12..16] == b"VP8X" && (header[20] & 2) != 0 {
        return Err(ProcessingError::Failure("不支持动态 WebP。".to_owned()));
    }
    Ok(())
}

/// 读取 JPEG/TIFF 的 EXIF Orientation（0x0112）；其余格式按默认 1 处理。
pub(crate) fn read_exif_orientation(path: &str, extension: &str) -> u16 {
    let head = match extension {
        ".jpg" | ".jpeg" | ".tif" | ".tiff" => read_head(path, 512 * 1024),
        _ => None,
    };
    let Some(bytes) = head else { return 1 };
    let tiff = if extension == ".tif" || extension == ".tiff" {
        &bytes[..]
    } else if bytes.len() >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 {
        match find_exif_tiff(&bytes) {
            Some(slice) => slice,
            None => return 1,
        }
    } else {
        return 1;
    };
    parse_tiff_orientation(tiff).unwrap_or(1)
}

fn read_head(path: &str, limit: u64) -> Option<Vec<u8>> {
    let file = File::open(path).ok()?;
    let mut bytes = Vec::new();
    file.take(limit).read_to_end(&mut bytes).ok()?;
    Some(bytes)
}

fn find_exif_tiff(bytes: &[u8]) -> Option<&[u8]> {
    let mut index = 2usize;
    while index + 4 <= bytes.len() {
        if bytes[index] != 0xFF {
            break;
        }
        let marker = bytes[index + 1];
        if marker == 0xDA || marker == 0xD9 {
            break;
        }
        if marker == 0xD8 || (0xD0..=0xD7).contains(&marker) || marker == 0x01 {
            index += 2;
            continue;
        }
        let length = u16::from_be_bytes([bytes[index + 2], bytes[index + 3]]) as usize;
        if length < 2 || index + 2 + length > bytes.len() {
            break;
        }
        let payload = &bytes[index + 4..index + 2 + length];
        if marker == 0xE1 && payload.len() >= 6 && &payload[..6] == b"Exif\0\0" {
            return Some(&payload[6..]);
        }
        index += 2 + length;
    }
    None
}

fn parse_tiff_orientation(tiff: &[u8]) -> Option<u16> {
    if tiff.len() < 8 {
        return None;
    }
    let little = match &tiff[..2] {
        b"II" => true,
        b"MM" => false,
        _ => return None,
    };
    let u16_at = |offset: usize| -> Option<u16> {
        let bytes = tiff.get(offset..offset + 2)?;
        Some(if little {
            u16::from_le_bytes([bytes[0], bytes[1]])
        } else {
            u16::from_be_bytes([bytes[0], bytes[1]])
        })
    };
    let u32_at = |offset: usize| -> Option<u32> {
        let bytes = tiff.get(offset..offset + 4)?;
        Some(if little {
            u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
        } else {
            u32::from_be_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
        })
    };
    if u16_at(2)? != 42 {
        return None;
    }
    let ifd = u32_at(4)? as usize;
    let count = u16_at(ifd)? as usize;
    for entry in 0..count {
        let base = ifd + 2 + entry * 12;
        if base + 12 > tiff.len() {
            break;
        }
        let tag = u16_at(base)?;
        if tag == 0x0112 {
            let kind = u16_at(base + 2)?;
            let value = if kind == 3 { u16_at(base + 8)? } else { u32_at(base + 8)? as u16 };
            if (1..=8).contains(&value) {
                return Some(value);
            }
        }
    }
    None
}

fn open_decoder(
    factory: &IWICImagingFactory,
    path: &str,
) -> Result<IWICBitmapDecoder, ProcessingError> {
    let path_wide = wide_path(path);
    unsafe {
        factory
            .CreateDecoderFromFilename(
                PCWSTR(path_wide.as_ptr()),
                None,
                GENERIC_READ,
                WICDecodeMetadataCacheOnDemand,
            )
            .map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))
    }
}

fn validate_decoder(
    factory: &IWICImagingFactory,
    path: &str,
    extension: &str,
    cancel: &Cancellation,
) -> Result<(IWICBitmapFrameDecode, u32, u32, u16), ProcessingError> {
    let expected = expected_container(extension)?;
    if extension == ".png" || extension == ".webp" {
        check_animation(path, extension == ".png", cancel)?;
    }
    let decoder = open_decoder(factory, path)?;
    let container = unsafe {
        decoder
            .GetContainerFormat()
            .map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))?
    };
    if container != expected {
        return Err(ProcessingError::Failure(
            "图片内容与文件格式不符，请检查文件。".to_owned(),
        ));
    }
    let frames = unsafe {
        decoder
            .GetFrameCount()
            .map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))?
    };
    if frames != 1 {
        return Err(ProcessingError::Failure("只支持单帧静态图片。".to_owned()));
    }
    let frame = unsafe {
        decoder
            .GetFrame(0)
            .map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))?
    };
    let (mut width, mut height) = (0u32, 0u32);
    unsafe {
        frame
            .GetSize(&mut width, &mut height)
            .map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))?;
    }
    if width == 0
        || height == 0
        || width > MAX_IMAGE_EDGE
        || height > MAX_IMAGE_EDGE
        || (width as u64) * (height as u64) > MAX_IMAGE_PIXELS
    {
        return Err(ProcessingError::Failure(
            "图片尺寸过大，单边最多 65535 像素，总像素最多 1.28 亿。".to_owned(),
        ));
    }
    let orientation = read_exif_orientation(path, extension);
    Ok((frame, width, height, orientation))
}

fn source_to_bgra_premultiplied(
    factory: &IWICImagingFactory,
    frame: &IWICBitmapFrameDecode,
    cancel: &Cancellation,
) -> Result<IWICFormatConverter, ProcessingError> {
    // 仅当源图带色彩上下文时执行到 sRGB 的色彩管理；无上下文等同 sRGB 直通。
    let mut source: Option<IWICBitmapSource> = None;
    let mut count = 0u32;
    let _ = unsafe { frame.GetColorContexts(&mut [], &mut count) };
    if count > 0 {
        let mut contexts: Vec<Option<windows::Win32::Graphics::Imaging::IWICColorContext>> =
            vec![None; count as usize];
        let mut actual = 0u32;
        if unsafe { frame.GetColorContexts(&mut contexts, &mut actual) }.is_ok() {
            contexts.truncate(actual as usize);
            if let Some(source_context) = contexts.into_iter().flatten().next() {
                if let Ok(destination_context) = unsafe { factory.CreateColorContext() } {
                    if unsafe { destination_context.InitializeFromExifColorSpace(1) }.is_ok() {
                        if let Ok(transform) = unsafe { factory.CreateColorTransformer() } {
                            if unsafe {
                                transform.Initialize(
                                    frame,
                                    &source_context,
                                    &destination_context,
                                    &GUID_WICPixelFormat32bppBGRA,
                                )
                            }
                            .is_ok()
                            {
                                source = Some(transform.into());
                            }
                        }
                    }
                }
            }
        }
    }
    cancel.check()?;
    let converter: IWICFormatConverter = unsafe {
        factory
            .CreateFormatConverter()
            .map_err(|error| ProcessingError::Failure(format!("创建 WIC 格式转换器失败：{error}")))?
    };
    let convert_result = if let Some(source) = source.as_ref() {
        unsafe {
            converter.Initialize(
                source,
                &GUID_WICPixelFormat32bppPBGRA,
                WICBitmapDitherTypeNone,
                None::<&IWICPalette>,
                0.0,
                WICBitmapPaletteTypeCustom,
            )
        }
    } else {
        unsafe {
            converter.Initialize(
                frame,
                &GUID_WICPixelFormat32bppPBGRA,
                WICBitmapDitherTypeNone,
                None::<&IWICPalette>,
                0.0,
                WICBitmapPaletteTypeCustom,
            )
        }
    };
    convert_result.map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))?;
    Ok(converter)
}

fn copy_source(
    source: &IWICBitmapSource,
    width: u32,
    height: u32,
) -> Result<Vec<u8>, ProcessingError> {
    let stride = width
        .checked_mul(4)
        .ok_or_else(|| ProcessingError::Failure("图片行字节数溢出。".to_owned()))?;
    let length = (stride as usize)
        .checked_mul(height as usize)
        .ok_or_else(|| ProcessingError::Failure("图片像素缓冲区长度溢出。".to_owned()))?;
    let mut pixels = vec![0u8; length];
    unsafe {
        source
            .CopyPixels(ptr::null(), stride, &mut pixels)
            .map_err(|error| ProcessingError::Failure(format!("图片解码失败：{error}")))?;
    }
    Ok(pixels)
}

pub(crate) fn scaled_dimensions(width: u32, height: u32, max_edge: u32) -> (u32, u32) {
    let longest = width.max(height).max(1) as f64;
    let scale = (max_edge as f64 / longest).min(1.0);
    let scaled_width = ((width as f64 * scale).round_ties_even() as u32).max(1);
    let scaled_height = ((height as f64 * scale).round_ties_even() as u32).max(1);
    (scaled_width, scaled_height)
}

/// 把预乘 BGRA 像素按 EXIF 方向翻正。输入按行紧密排列。
pub(crate) fn apply_orientation(
    pixels: &[u8],
    width: u32,
    height: u32,
    orientation: u16,
) -> (Vec<u8>, u32, u32) {
    if orientation <= 1 || orientation > 8 {
        return (pixels.to_vec(), width, height);
    }
    let w = width as usize;
    let h = height as usize;
    let swap = matches!(orientation, 5..=8);
    let (out_w, out_h) = if swap { (height, width) } else { (width, height) };
    let out_stride = out_w as usize;
    let mut output = vec![0u8; pixels.len()];
    for y in 0..h {
        for x in 0..w {
            // 源像素 (x, y) 在翻正后图像中的目标坐标。
            let (tx, ty) = match orientation {
                2 => (w - 1 - x, y),
                3 => (w - 1 - x, h - 1 - y),
                4 => (x, h - 1 - y),
                5 => (y, x),
                6 => (h - 1 - y, x),
                7 => (h - 1 - y, w - 1 - x),
                8 => (y, w - 1 - x),
                _ => (x, y),
            };
            let src_index = (y * w + x) * 4;
            let dst_index = (ty * out_stride + tx) * 4;
            output[dst_index..dst_index + 4].copy_from_slice(&pixels[src_index..src_index + 4]);
        }
    }
    (output, out_w, out_h)
}

pub(crate) fn unpremultiply(pixels: &[u8]) -> Vec<u8> {
    let mut result = pixels.to_vec();
    for pixel in result.chunks_exact_mut(4) {
        let alpha = pixel[3] as u32;
        if alpha == 0 {
            pixel[0] = 0;
            pixel[1] = 0;
            pixel[2] = 0;
        } else if alpha < 255 {
            for channel in 0..3 {
                let value = (pixel[channel] as u32 * 255 + alpha / 2) / alpha;
                pixel[channel] = value.min(255) as u8;
            }
        }
    }
    result
}

pub(crate) fn encode_png_bgra(
    path: &str,
    width: u32,
    height: u32,
    bgra_straight: &[u8],
) -> Result<(), ProcessingError> {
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
            .map_err(|error| ProcessingError::Failure(format!("创建 WIC PNG 编码器失败：{error}")))?
    };
    unsafe {
        encoder
            .Initialize(&stream, WICBitmapEncoderNoCache)
            .map_err(|error| ProcessingError::Failure(format!("初始化 WIC PNG 编码器失败：{error}")))?;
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
            .SetSize(width, height)
            .map_err(|error| ProcessingError::Failure(format!("设置 WIC PNG 尺寸失败：{error}")))?;
    }
    let mut pixel_format = GUID_WICPixelFormat32bppBGRA;
    unsafe {
        frame
            .SetPixelFormat(&mut pixel_format)
            .map_err(|error| ProcessingError::Failure(format!("设置 WIC PNG 像素格式失败：{error}")))?;
    }
    let stride = width * 4;
    let pixels = if pixel_format == GUID_WICPixelFormat32bppBGRA {
        bgra_straight.to_vec()
    } else if pixel_format == GUID_WICPixelFormat32bppPBGRA {
        premultiply(bgra_straight)
    } else if pixel_format == GUID_WICPixelFormat24bppBGR {
        let mut bgr = Vec::with_capacity((width * height * 3) as usize);
        for pixel in bgra_straight.chunks_exact(4) {
            bgr.extend_from_slice(&pixel[..3]);
        }
        bgr
    } else {
        return Err(ProcessingError::Failure(format!(
            "Windows PNG 编码器未接受 BGRA 像素格式，实际格式 {pixel_format:?}。"
        )));
    };
    let write_stride = if pixel_format == GUID_WICPixelFormat24bppBGR {
        width * 3
    } else {
        stride
    };
    unsafe {
        frame
            .WritePixels(height, write_stride, &pixels)
            .map_err(|error| ProcessingError::Failure(format!("写入 WIC PNG 像素失败 {path}：{error}")))?;
        frame
            .Commit()
            .map_err(|error| ProcessingError::Failure(format!("完成 WIC PNG 帧失败 {path}：{error}")))?;
        encoder
            .Commit()
            .map_err(|error| ProcessingError::Failure(format!("完成 WIC PNG 编码失败 {path}：{error}")))?;
        stream
            .Commit(STGC(0))
            .map_err(|error| ProcessingError::Failure(format!("刷新 PNG 输出流失败 {path}：{error}")))?;
    }
    Ok(())
}

fn premultiply(pixels: &[u8]) -> Vec<u8> {
    let mut result = pixels.to_vec();
    for pixel in result.chunks_exact_mut(4) {
        let alpha = pixel[3] as u32;
        for channel in 0..3 {
            pixel[channel] = ((pixel[channel] as u32 * alpha + 127) / 255) as u8;
        }
    }
    result
}

/// 完整处理单张图片：校验、按需缩放与翻正，再按模式返回或写盘。
pub(crate) fn process_image(
    path: &str,
    mode: &ImageMode,
    cancel: &Cancellation,
) -> Result<(ProcessedImage, Option<(u32, u32)>), ProcessingError> {
    let _apartment = ComApartment::enter()?;
    cancel.check()?;
    let extension = Path::new(path)
        .extension()
        .and_then(|value| value.to_str())
        .map(|value| format!(".{}", value.to_ascii_lowercase()))
        .unwrap_or_default();
    let factory: IWICImagingFactory = unsafe {
        CoCreateInstance(
            &CLSID_WICImagingFactory,
            None::<&IUnknown>,
            CLSCTX_INPROC_SERVER,
        )
        .map_err(|error| ProcessingError::Failure(format!("创建 WIC 解码器失败：{error}")))?
    };
    let (frame, width, height, orientation) =
        validate_decoder(&factory, path, &extension, cancel)?;
    let oriented_width = if matches!(orientation, 5..=8) { height } else { width };
    let oriented_height = if matches!(orientation, 5..=8) { width } else { height };
    if matches!(mode, ImageMode::Probe) {
        return Ok((
            ProcessedImage { width, height },
            Some((oriented_width, oriented_height)),
        ));
    }
    let converter = source_to_bgra_premultiplied(&factory, &frame, cancel)?;
    if matches!(mode, ImageMode::ValidatePng) {
        let pixels = copy_source(&converter, width, height)?;
        let mut transparent = false;
        let mut visible = false;
        for (index, pixel) in pixels.chunks_exact(4).enumerate() {
            if index % 0x100000 == 0 {
                cancel.check()?;
            }
            transparent |= pixel[3] < 255;
            visible |= pixel[3] > 0;
            if transparent && visible {
                return Ok((
                    ProcessedImage {
                        width: oriented_width,
                        height: oriented_height,
                    },
                    Some((oriented_width, oriented_height)),
                ));
            }
        }
        return Err(ProcessingError::Failure(if visible {
            "水印必须是带透明区域的 PNG。".to_owned()
        } else {
            "水印完全透明，请选择可见的 PNG。".to_owned()
        }));
    }
    let max_edge = match mode {
        ImageMode::ThumbnailPng { max_edge, .. } | ImageMode::ThumbnailBgra { max_edge, .. } => {
            *max_edge
        }
        _ => 0,
    };
    if max_edge == 0 {
        return Err(ProcessingError::Failure("缩略图长边限制必须大于 0。".to_owned()));
    }
    let (scaled_width, scaled_height) = scaled_dimensions(width, height, max_edge);
    let (pixels, actual_width, actual_height) = if scaled_width == width && scaled_height == height
    {
        (copy_source(&converter, width, height)?, width, height)
    } else {
        let scaler = unsafe {
            factory
                .CreateBitmapScaler()
                .map_err(|error| ProcessingError::Failure(format!("创建 WIC 缩放器失败：{error}")))?
        };
        unsafe {
            scaler
                .Initialize(&converter, scaled_width, scaled_height, WICBitmapInterpolationModeFant)
                .map_err(|error| ProcessingError::Failure(format!("WIC 缩放图片失败：{error}")))?;
        }
        (copy_source(&scaler, scaled_width, scaled_height)?, scaled_width, scaled_height)
    };
    cancel.check()?;
    let (oriented, out_width, out_height) =
        apply_orientation(&pixels, actual_width, actual_height, orientation);
    match mode {
        ImageMode::ThumbnailPng { output_path, .. } => {
            let straight = unpremultiply(&oriented);
            encode_png_bgra(output_path, out_width, out_height, &straight)?;
        }
        ImageMode::ThumbnailBgra { output_path, .. } => {
            std::fs::write(output_path, &oriented).map_err(|error| {
                ProcessingError::Failure(format!("写入缩略图暂存文件失败 {output_path}：{error}"))
            })?;
        }
        _ => {}
    }
    Ok((
        ProcessedImage {
            width: out_width,
            height: out_height,
        },
        Some((out_width, out_height)),
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scaled_dimensions_match_dotnet_rounding() {
        assert_eq!(scaled_dimensions(600, 400, 360), (360, 240));
        assert_eq!(scaled_dimensions(4000, 8, 360), (360, 1));
        assert_eq!(scaled_dimensions(8, 4000, 360), (1, 360));
        assert_eq!(scaled_dimensions(17, 1, 360), (17, 1));
        assert_eq!(scaled_dimensions(320, 200, 360), (320, 200));
        assert_eq!(scaled_dimensions(1, 1, 360), (1, 1));
        assert_eq!(scaled_dimensions(3, 2, 2), (2, 1));
    }

    #[test]
    fn orientation_maps_all_eight_exif_values() {
        // 2x2 图像：A B / C D（每像素取 B 通道编码）
        let pixels = vec![
            0, 0, 1, 255, 0, 0, 2, 255, 0, 0, 3, 255, 0, 0, 4, 255,
        ];
        let b = |orientation: u16| -> (Vec<u8>, u32, u32) {
            let (bytes, w, h) = apply_orientation(&pixels, 2, 2, orientation);
            let values = bytes.chunks_exact(4).map(|pixel| pixel[2]).collect();
            (values, w, h)
        };
        assert_eq!(b(1).0, vec![1, 2, 3, 4]);
        assert_eq!(b(2).0, vec![2, 1, 4, 3]);
        assert_eq!(b(3).0, vec![4, 3, 2, 1]);
        assert_eq!(b(4).0, vec![3, 4, 1, 2]);
        assert_eq!(b(5), (vec![1, 3, 2, 4], 2, 2));
        assert_eq!(b(6).0, vec![3, 1, 4, 2]);
        assert_eq!(b(7).0, vec![4, 2, 3, 1]);
        assert_eq!(b(8).0, vec![2, 4, 1, 3]);
    }

    #[test]
    fn premultiply_round_trip_is_stable() {
        let pixels = vec![200, 100, 50, 128, 10, 20, 30, 0];
        let straight = unpremultiply(&premultiply(&pixels));
        assert!(straight[0].abs_diff(200) <= 1);
        assert!(straight[1].abs_diff(100) <= 1);
        assert_eq!(&straight[4..], &[0, 0, 0, 0]);
    }
}
