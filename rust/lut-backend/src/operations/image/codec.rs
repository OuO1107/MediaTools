//! Shared WIC decoding, EXIF orientation, encoding and metadata helpers for the
//! watermark, photo-layout and image-conversion operations.

use crate::{Cancellation, ProcessingError};
use std::os::windows::ffi::OsStrExt;
use std::ptr;
use std::ffi::c_void;
use windows::core::{Interface, IUnknown, PCWSTR};
use windows::Win32::Foundation::GENERIC_READ;
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_ContainerFormatBmp, GUID_ContainerFormatJpeg,
    GUID_ContainerFormatPng, GUID_ContainerFormatTiff, GUID_WICPixelFormat24bppBGR,
    GUID_WICPixelFormat24bppRGB, GUID_WICPixelFormat32bppBGRA, GUID_WICPixelFormat32bppPBGRA, IWICBitmapDecoder,
    IWICBitmapEncoder, IWICBitmapFrameDecode, IWICBitmapFrameEncode, IWICFormatConverter,
    IWICImagingFactory, IWICPalette, WICBitmapDitherTypeNone, WICBitmapEncoderNoCache,
    WICBitmapPaletteTypeCustom, WICDecodeMetadataCacheOnDemand,
};
use windows::Win32::System::Com::StructuredStorage::IPropertyBag2;
use windows::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
    IStream, STGC,
};
use windows::Win32::UI::Shell::SHCreateStreamOnFileEx;

const RPC_E_CHANGED_MODE: i32 = 0x8001_0106_u32 as i32;

#[derive(Clone, Debug)]
pub struct Image {
    pub width: u32,
    pub height: u32,
    /// BGRA, either straight or premultiplied depending on `premultiplied`.
    pub pixels: Vec<u8>,
    pub premultiplied: bool,
    pub dpi_x: f64,
    pub dpi_y: f64,
}

impl Image {
    pub fn new(width: u32, height: u32, pixels: Vec<u8>, premultiplied: bool) -> Self {
        Self {
            width,
            height,
            pixels,
            premultiplied,
            dpi_x: 96.0,
            dpi_y: 96.0,
        }
    }

}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OutputFormat {
    Jpeg,
    Png,
    Bmp,
    Tiff,
}

impl OutputFormat {
    pub fn from_extension(extension: &str) -> Result<Self, ProcessingError> {
        match extension.to_ascii_lowercase().as_str() {
            ".jpg" | ".jpeg" => Ok(Self::Jpeg),
            ".png" => Ok(Self::Png),
            ".bmp" => Ok(Self::Bmp),
            ".tif" | ".tiff" => Ok(Self::Tiff),
            _ => Err(ProcessingError::Failure("不支持该输出格式。".to_owned())),
        }
    }
}

pub struct ComApartment {
    should_uninitialize: bool,
}

impl ComApartment {
    pub fn enter() -> Result<Self, ProcessingError> {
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

pub fn wide(value: &str) -> Vec<u16> {
    std::ffi::OsStr::new(value)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

pub fn factory() -> Result<IWICImagingFactory, ProcessingError> {
    unsafe {
        CoCreateInstance(
            &CLSID_WICImagingFactory,
            None::<&IUnknown>,
            CLSCTX_INPROC_SERVER,
        )
        .map_err(|error| ProcessingError::Failure(format!("创建 WIC 工厂失败：{error}")))
    }
}

fn open_decoder(
    factory: &IWICImagingFactory,
    path: &str,
) -> Result<(IWICBitmapDecoder, IWICBitmapFrameDecode), ProcessingError> {
    let path_wide = wide(path);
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
    Ok((decoder, frame))
}

pub fn encoded_dimensions(path: &str) -> Result<(u32, u32), ProcessingError> {
    // WebP 的 WIC 扩展在精简系统上可选，直接读 FFmpeg 写出的首块尺寸。
    if path.to_ascii_lowercase().ends_with(".webp") {
        use std::io::Read;
        let mut header = [0u8; 30];
        std::fs::File::open(path).and_then(|mut f| f.read_exact(&mut header))
            .map_err(|e| e.to_string())?;
        let word = |offset: usize| u32::from_le_bytes(header[offset..offset + 4].try_into().unwrap());
        match &header[12..16] {
            b"VP8L" if header[20] == 0x2f => {
                let size = word(21);
                return Ok(((size & 0x3fff) + 1, ((size >> 14) & 0x3fff) + 1));
            }
            b"VP8X" => return Ok(((word(24) & 0xffffff) + 1, (word(26) >> 8) + 1)),
            b"VP8 " => return Ok((word(26) & 0x3fff, (word(26) >> 16) & 0x3fff)),
            _ => return Err(ProcessingError::Failure("WebP 输出头无效。".into())),
        }
    }
    let _apartment = ComApartment::enter()?;
    let (_decoder, frame) = open_decoder(&factory()?, path)?;
    let (mut width, mut height) = (0, 0);
    unsafe { frame.GetSize(&mut width, &mut height) }.map_err(|e| e.to_string())?;
    Ok((width, height))
}

fn convert_frame(
    factory: &IWICImagingFactory,
    frame: &IWICBitmapFrameDecode,
    pixel_format: &windows::core::GUID,
    path: &str,
) -> Result<IWICFormatConverter, ProcessingError> {
    let converter: IWICFormatConverter = unsafe {
        factory.CreateFormatConverter().map_err(|error| {
            ProcessingError::Failure(format!("创建 WIC 格式转换器失败：{error}"))
        })?
    };
    unsafe {
        converter
            .Initialize(
                frame,
                pixel_format,
                WICBitmapDitherTypeNone,
                None::<&IWICPalette>,
                0.0,
                WICBitmapPaletteTypeCustom,
            )
            .map_err(|error| {
                ProcessingError::Failure(format!("WIC 转换图片像素格式失败 {path}：{error}"))
            })?;
    }
    Ok(converter)
}

/// Reads pixels through WIC, optionally premultiplying alpha, then applies the
/// EXIF orientation manually so orientation is identical across decoders.
pub fn decode(
    path: &str,
    premultiplied: bool,
    max_pixels: u64,
    cancel: &Cancellation,
) -> Result<Image, ProcessingError> {
    cancel.check()?;
    let _apartment = ComApartment::enter()?;
    let factory = factory()?;
    let (_decoder, frame) = open_decoder(&factory, path)?;
    let mut raw_width = 0u32;
    let mut raw_height = 0u32;
    unsafe {
        frame.GetSize(&mut raw_width, &mut raw_height).map_err(|error| {
            ProcessingError::Failure(format!("WIC 读取图片尺寸失败 {path}：{error}"))
        })?;
    }
    if raw_width == 0 || raw_height == 0 {
        return Err(ProcessingError::Failure("图片尺寸无效。".to_owned()));
    }
    if max_pixels > 0 && raw_width as u64 * raw_height as u64 > max_pixels {
        return Err(ProcessingError::Failure("图片尺寸过大。".to_owned()));
    }
    let mut dpi_x = 96.0f64;
    let mut dpi_y = 96.0f64;
    let _ = unsafe { frame.GetResolution(&mut dpi_x, &mut dpi_y) };
    if !dpi_x.is_finite() || dpi_x <= 0.0 {
        dpi_x = 96.0;
    }
    if !dpi_y.is_finite() || dpi_y <= 0.0 {
        dpi_y = 96.0;
    }
    let format = if premultiplied {
        GUID_WICPixelFormat32bppPBGRA
    } else {
        GUID_WICPixelFormat32bppBGRA
    };
    let converter = convert_frame(&factory, &frame, &format, path)?;
    let mut width = 0u32;
    let mut height = 0u32;
    unsafe {
        converter.GetSize(&mut width, &mut height).map_err(|error| {
            ProcessingError::Failure(format!("WIC 读取转换后尺寸失败 {path}：{error}"))
        })?;
    }
    if width == 0 || height == 0 {
        return Err(ProcessingError::Failure("图片尺寸无效。".to_owned()));
    }
    let stride = width as usize * 4;
    let mut pixels = vec![0u8; stride * height as usize];
    unsafe {
        converter
            .CopyPixels(ptr::null(), stride as u32, &mut pixels)
            .map_err(|error| {
                ProcessingError::Failure(format!("WIC 复制图片像素失败 {path}：{error}"))
            })?;
    }
    cancel.check()?;
    let orientation = read_exif_orientation(path);
    let (pixels, width, height) = apply_orientation(pixels, width, height, orientation);
    Ok(Image {
        width,
        height,
        pixels,
        premultiplied,
        dpi_x,
        dpi_y,
    })
}

fn read_exif_orientation(path: &str) -> u16 {
    let Ok(bytes) = std::fs::read(path) else {
        return 1;
    };
    if bytes.len() >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 {
        // JPEG: find APP1 Exif segment.
        let mut offset = 2usize;
        while offset + 4 <= bytes.len() {
            if bytes[offset] != 0xFF {
                offset += 1;
                continue;
            }
            let marker = bytes[offset + 1];
            if marker == 0xD9 || marker == 0xDA {
                break;
            }
            if marker == 0xFF || marker == 0x01 || (0xD0..=0xD7).contains(&marker) {
                offset += 1;
                continue;
            }
            if offset + 4 > bytes.len() {
                break;
            }
            let length = u16::from_be_bytes([bytes[offset + 2], bytes[offset + 3]]) as usize;
            if length < 2 || offset + 2 + length > bytes.len() {
                break;
            }
            let payload = &bytes[offset + 4..offset + 2 + length];
            if marker == 0xE1 && payload.len() >= 14 && &payload[..6] == b"Exif\0\0" {
                if let Some(value) = parse_tiff_orientation(&payload[6..]) {
                    return value;
                }
            }
            offset += 2 + length;
        }
        return 1;
    }
    if bytes.len() >= 8 {
        let little = match &bytes[..4] {
            b"II*\0" => Some(true),
            b"MM\0*" => Some(false),
            _ => None,
        };
        if let Some(little) = little {
            if let Some(value) = parse_tiff_orientation_from(&bytes, 0, little) {
                return value;
            }
        }
    }
    1
}

fn parse_tiff_orientation(data: &[u8]) -> Option<u16> {
    if data.len() < 8 {
        return None;
    }
    let little = match &data[..4] {
        b"II*\0" => true,
        b"MM\0*" => false,
        _ => return None,
    };
    parse_tiff_orientation_from(data, 0, little)
}

fn parse_tiff_orientation_from(data: &[u8], base: usize, little: bool) -> Option<u16> {
    if data.len() < base + 8 {
        return None;
    }
    let read_u16 = |offset: usize| -> Option<u16> {
        let slice = data.get(offset..offset + 2)?;
        Some(if little {
            u16::from_le_bytes([slice[0], slice[1]])
        } else {
            u16::from_be_bytes([slice[0], slice[1]])
        })
    };
    let read_u32 = |offset: usize| -> Option<u32> {
        let slice = data.get(offset..offset + 4)?;
        Some(if little {
            u32::from_le_bytes([slice[0], slice[1], slice[2], slice[3]])
        } else {
            u32::from_be_bytes([slice[0], slice[1], slice[2], slice[3]])
        })
    };
    let ifd_offset = read_u32(base + 4)? as usize;
    let ifd = base.checked_add(ifd_offset)?;
    let count = read_u16(ifd)? as usize;
    for index in 0..count {
        let entry = ifd + 2 + index * 12;
        let tag = read_u16(entry)?;
        if tag == 0x0112 {
            let kind = read_u16(entry + 2)?;
            let value_count = read_u32(entry + 4)?;
            if value_count >= 1 {
                return match kind {
                    3 => read_u16(entry + 8),
                    _ => None,
                };
            }
        }
    }
    None
}

fn apply_orientation(pixels: Vec<u8>, width: u32, height: u32, orientation: u16) -> (Vec<u8>, u32, u32) {
    let orientation = if (1..=8).contains(&orientation) { orientation } else { 1 };
    if orientation == 1 {
        return (pixels, width, height);
    }
    let w = width as usize;
    let h = height as usize;
    let swapped = matches!(orientation, 5..=8);
    let out_w = if swapped { h } else { w };
    let out_h = if swapped { w } else { h };
    let mut output = vec![0u8; pixels.len()];
    for ny in 0..out_h {
        for nx in 0..out_w {
            let (ox, oy) = match orientation {
                2 => (w - 1 - nx, ny),
                3 => (w - 1 - nx, h - 1 - ny),
                4 => (nx, h - 1 - ny),
                5 => (ny, nx),
                6 => (ny, h - 1 - nx),
                7 => (w - 1 - ny, h - 1 - nx),
                8 => (w - 1 - ny, nx),
                _ => (nx, ny),
            };
            let source = (oy * w + ox) * 4;
            let target = (ny * out_w + nx) * 4;
            output[target..target + 4].copy_from_slice(&pixels[source..source + 4]);
        }
    }
    (output, out_w as u32, out_h as u32)
}

fn unpremultiply(pixels: &[u8]) -> Vec<u8> {
    let mut result = vec![0u8; pixels.len()];
    for (source, target) in pixels.chunks_exact(4).zip(result.chunks_exact_mut(4)) {
        let alpha = source[3] as u32;
        if alpha == 0 {
            continue;
        }
        if alpha == 255 {
            target.copy_from_slice(source);
            continue;
        }
        for channel in 0..3 {
            let value = (source[channel] as u32 * 255 + alpha / 2) / alpha;
            target[channel] = value.min(255) as u8;
        }
        target[3] = source[3];
    }
    result
}

const VT_EMPTY: u16 = 0;
const VT_NULL: u16 = 1;
const VT_R4: u16 = 4;

#[repr(C, align(8))]
struct RawPropVariant {
    vt: u16,
    reserved1: u16,
    reserved2: u16,
    reserved3: u16,
    data: [u8; 16],
}

impl RawPropVariant {
    fn zeroed() -> Self {
        Self {
            vt: VT_EMPTY,
            reserved1: 0,
            reserved2: 0,
            reserved3: 0,
            data: [0; 16],
        }
    }
}

#[repr(C)]
struct RawPropBag2 {
    dw_type: u32,
    vt: i32,
    cf_type: u16,
    padding: u16,
    dw_hint: u32,
    name: *mut u16,
    clsid: [u32; 4],
}

#[repr(C)]
struct UnknownVtbl {
    query_interface: usize,
    add_ref: usize,
    release: usize,
}

#[repr(C)]
struct PropertyBag2Vtbl {
    base: UnknownVtbl,
    read: usize,
    write: unsafe extern "system" fn(*mut c_void, u32, *const RawPropBag2, *const RawPropVariant) -> i32,
}

#[repr(C)]
struct MetadataReaderVtbl {
    base: UnknownVtbl,
    get_container_format: usize,
    get_location: usize,
    get_metadata_by_name:
        unsafe extern "system" fn(*mut c_void, *const u16, *mut RawPropVariant) -> i32,
    get_enumerator: usize,
}

#[repr(C)]
struct MetadataWriterVtbl {
    reader: MetadataReaderVtbl,
    set_metadata_by_name:
        unsafe extern "system" fn(*mut c_void, *const u16, *const RawPropVariant) -> i32,
    remove_metadata_by_name: usize,
}

#[link(name = "ole32")]
unsafe extern "system" {
    fn PropVariantClear(pvar: *mut RawPropVariant) -> i32;
}

fn com_ptr_from_interface<T: Interface>(ptr: &T) -> *mut c_void {
    Interface::as_raw(ptr)
}

fn write_options_quality(options: &IPropertyBag2, quality: f32) -> Result<(), ProcessingError> {
    let raw = com_ptr_from_interface(options);
    if raw.is_null() {
        return Err(ProcessingError::Failure(
            "WIC 编码选项接口为空。".to_owned(),
        ));
    }
    let mut name: Vec<u16> = "ImageQuality".encode_utf16().chain(std::iter::once(0)).collect();
    let mut property = RawPropBag2 {
        dw_type: 0,
        vt: VT_R4 as i32,
        cf_type: 0,
        padding: 0,
        dw_hint: 0,
        name: name.as_mut_ptr(),
        clsid: [0; 4],
    };
    let mut value = RawPropVariant::zeroed();
    value.vt = VT_R4;
    value.data[..4].copy_from_slice(&quality.to_le_bytes());
    // IPropertyBag2::Write is not generated without the Variant feature; the
    // COM vtable is stable and takes the same property name/value layout.
    let vtbl = unsafe { *(raw as *const *const PropertyBag2Vtbl) };
    let hr = unsafe { ((*vtbl).write)(raw, 1, &mut property, &value) };
    if hr < 0 {
        return Err(ProcessingError::Failure(format!(
            "设置 WIC 编码质量失败：HRESULT 0x{hr:08X}"
        )));
    }
    Ok(())
}

pub struct EncodeOptions<'a> {
    pub format: OutputFormat,
    pub quality: Option<i32>,
    pub dpi_x: f64,
    pub dpi_y: f64,
    /// Copy the selected camera/EXIF/GPS tags from this source file when both
    /// source and target expose a TIFF-style metadata tree.
    pub metadata_source: Option<&'a str>,
}

pub fn encode(
    path: &str,
    image: &Image,
    options: &EncodeOptions<'_>,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    cancel.check()?;
    let _apartment = ComApartment::enter()?;
    let factory = factory()?;
    let (container, metadata_kind) = match options.format {
        OutputFormat::Jpeg => (&GUID_ContainerFormatJpeg, MetadataKind::Jpeg),
        OutputFormat::Png => (&GUID_ContainerFormatPng, MetadataKind::None),
        OutputFormat::Bmp => (&GUID_ContainerFormatBmp, MetadataKind::None),
        OutputFormat::Tiff => (&GUID_ContainerFormatTiff, MetadataKind::Tiff),
    };
    let path_wide = wide(path);
    let stream: IStream = unsafe {
        SHCreateStreamOnFileEx(
            PCWSTR(path_wide.as_ptr()),
            0x1011,
            0x80,
            true,
            None::<&IStream>,
        )
        .map_err(|error| ProcessingError::Failure(format!("创建输出流失败 {path}：{error}")))?
    };
    let encoder: IWICBitmapEncoder = unsafe {
        factory
            .CreateEncoder(container, ptr::null())
            .map_err(|error| ProcessingError::Failure(format!("创建 WIC 编码器失败：{error}")))?
    };
    unsafe {
        encoder
            .Initialize(&stream, WICBitmapEncoderNoCache)
            .map_err(|error| ProcessingError::Failure(format!("初始化 WIC 编码器失败：{error}")))?;
    }
    cancel.check()?;
    let mut frame_slot = None;
    let mut options_slot: Option<IPropertyBag2> = None;
    unsafe {
        encoder
            .CreateNewFrame(&mut frame_slot, &mut options_slot)
            .map_err(|error| ProcessingError::Failure(format!("创建 WIC 编码帧失败：{error}")))?;
    }
    let frame: IWICBitmapFrameEncode =
        frame_slot.ok_or_else(|| ProcessingError::Failure("WIC 编码器没有创建帧。".to_owned()))?;
    if let Some(quality) = options.quality {
        if let Some(bag) = options_slot.as_ref() {
            write_options_quality(bag, (quality.clamp(60, 100) as f32) / 100.0)?;
        }
    }
    unsafe {
        frame
            .Initialize(options_slot.as_ref())
            .map_err(|error| ProcessingError::Failure(format!("初始化 WIC 编码帧失败：{error}")))?;
        frame
            .SetSize(image.width, image.height)
            .map_err(|error| ProcessingError::Failure(format!("设置 WIC 编码尺寸失败：{error}")))?;
        frame
            .SetResolution(options.dpi_x, options.dpi_y)
            .map_err(|error| ProcessingError::Failure(format!("设置 WIC 分辨率失败：{error}")))?;
    }
    let pixel_format = if options.format == OutputFormat::Jpeg {
        let mut format = GUID_WICPixelFormat24bppBGR;
        unsafe {
            frame.SetPixelFormat(&mut format).map_err(|error| {
                ProcessingError::Failure(format!("设置 WIC JPEG 像素格式失败：{error}"))
            })?;
        }
        if format != GUID_WICPixelFormat24bppBGR && format != GUID_WICPixelFormat24bppRGB {
            return Err(ProcessingError::Failure(format!(
                "Windows JPEG 编码器未接受 24 位像素格式：{format:?}"
            )));
        }
        format
    } else {
        let mut format = GUID_WICPixelFormat32bppBGRA;
        unsafe {
            frame.SetPixelFormat(&mut format).map_err(|error| {
                ProcessingError::Failure(format!("设置 WIC 32 位像素格式失败：{error}"))
            })?;
        }
        if format != GUID_WICPixelFormat32bppBGRA && format != GUID_WICPixelFormat32bppPBGRA {
            return Err(ProcessingError::Failure(format!(
                "Windows 编码器未接受 32 位像素格式：{format:?}"
            )));
        }
        format
    };
    cancel.check()?;
    if let Some(source) = options.metadata_source {
        if metadata_kind != MetadataKind::None {
            copy_metadata(&factory, source, &frame, metadata_kind, cancel)?;
        }
    }
    let bytes;
    let stride;
    if options.format == OutputFormat::Jpeg {
        let mut bgr = Vec::with_capacity(image.width as usize * image.height as usize * 3);
        let source = if image.premultiplied {
            unpremultiply(&image.pixels)
        } else {
            image.pixels.clone()
        };
        for pixel in source.chunks_exact(4) {
            bgr.extend_from_slice(&pixel[..3]);
        }
        stride = image.width as usize * 3;
        bytes = bgr;
    } else {
        let straight;
        let data = if image.premultiplied && pixel_format == GUID_WICPixelFormat32bppBGRA {
            straight = unpremultiply(&image.pixels);
            &straight[..]
        } else {
            &image.pixels[..]
        };
        stride = image.width as usize * 4;
        bytes = data.to_vec();
    }
    unsafe {
        frame
            .WritePixels(image.height, stride as u32, &bytes)
            .map_err(|error| ProcessingError::Failure(format!("写入 WIC 像素失败 {path}：{error}")))?;
    }
    cancel.check()?;
    unsafe {
        frame
            .Commit()
            .map_err(|error| ProcessingError::Failure(format!("提交 WIC 帧失败 {path}：{error}")))?;
        encoder
            .Commit()
            .map_err(|error| ProcessingError::Failure(format!("提交 WIC 编码失败 {path}：{error}")))?;
        stream
            .Commit(STGC(0))
            .map_err(|error| ProcessingError::Failure(format!("刷新输出流失败 {path}：{error}")))?;
    }
    cancel.check()?;
    Ok(())
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum MetadataKind {
    None,
    Jpeg,
    Tiff,
}

fn source_metadata_kind(path: &str) -> MetadataKind {
    match std::path::Path::new(path)
        .extension()
        .and_then(|ext| ext.to_str())
        .unwrap_or("")
        .to_ascii_lowercase()
        .as_str()
    {
        "jpg" | "jpeg" => MetadataKind::Jpeg,
        "tif" | "tiff" => MetadataKind::Tiff,
        _ => MetadataKind::None,
    }
}

fn metadata_tags() -> Vec<String> {
    let camera = [270u32, 271, 272, 305, 306, 315, 33432];
    let exif = [
        33434u32, 33437, 34850, 34855, 34864, 34865, 34866, 34867, 36864, 36867, 36868, 36880,
        36881, 36882, 37377, 37378, 37379, 37380, 37381, 37382, 37383, 37384, 37385, 37386,
        37510, 37520, 37521, 37522, 40960, 41483, 41486, 41487, 41488, 41495, 41728, 41729, 41985,
        41986, 41987, 41988, 41989, 41990, 41991, 41992, 41993, 41994, 41996, 42016, 42032, 42033,
        42034, 42035, 42036, 42037,
    ];
    let mut tags = Vec::new();
    for tag in camera {
        tags.push(format!("/{{ushort={tag}}}"));
    }
    for tag in exif {
        tags.push(format!("/exif/{{ushort={tag}}}"));
    }
    for tag in 0..32u32 {
        tags.push(format!("/gps/{{ushort={tag}}}"));
    }
    tags
}

fn metadata_prefix(kind: MetadataKind) -> &'static str {
    match kind {
        MetadataKind::Jpeg => "/app1/ifd",
        MetadataKind::Tiff => "/ifd",
        MetadataKind::None => "",
    }
}

fn copy_metadata(
    factory: &IWICImagingFactory,
    source_path: &str,
    frame: &IWICBitmapFrameEncode,
    target_kind: MetadataKind,
    cancel: &Cancellation,
) -> Result<(), ProcessingError> {
    let source_kind = source_metadata_kind(source_path);
    if source_kind == MetadataKind::None || target_kind == MetadataKind::None {
        return Ok(());
    }
    let source_wide = wide(source_path);
    let decoder: IWICBitmapDecoder = match unsafe {
        factory.CreateDecoderFromFilename(
            PCWSTR(source_wide.as_ptr()),
            None,
            GENERIC_READ,
            WICDecodeMetadataCacheOnDemand,
        )
    } {
        Ok(decoder) => decoder,
        Err(_) => return Ok(()),
    };
    let source_frame = match unsafe { decoder.GetFrame(0) } {
        Ok(frame) => frame,
        Err(_) => return Ok(()),
    };
    let reader = match unsafe { source_frame.GetMetadataQueryReader() } {
        Ok(reader) => reader,
        Err(_) => return Ok(()),
    };
    let writer = match unsafe { frame.GetMetadataQueryWriter() } {
        Ok(writer) => writer,
        Err(_) => return Ok(()),
    };
    let from = metadata_prefix(source_kind);
    let to = metadata_prefix(target_kind);
    for tag in metadata_tags() {
        cancel.check()?;
        let source_name = format!("{from}{tag}");
        let target_name = format!("{to}{tag}");
        let source_wide = wide(&source_name);
        let mut property = RawPropVariant::zeroed();
        let reader_raw = com_ptr_from_interface(&reader);
        let reader_vtbl = unsafe { *(reader_raw as *const *const MetadataReaderVtbl) };
        let read = unsafe { ((*reader_vtbl).get_metadata_by_name)(reader_raw, source_wide.as_ptr(), &mut property) };
        if read < 0 {
            unsafe { PropVariantClear(&mut property) };
            continue;
        }
        if property.vt == VT_NULL || property.vt == VT_EMPTY {
            unsafe { PropVariantClear(&mut property) };
            continue;
        }
        let target_wide = wide(&target_name);
        let writer_raw = com_ptr_from_interface(&writer);
        let writer_vtbl = unsafe { *(writer_raw as *const *const MetadataWriterVtbl) };
        let _ = unsafe { ((*writer_vtbl).set_metadata_by_name)(writer_raw, target_wide.as_ptr(), &property) };
        unsafe { PropVariantClear(&mut property) };
    }
    Ok(())
}

/// Removes a partially written output file without masking the original error.
pub fn cleanup(path: &str) {
    let _ = std::fs::remove_file(path);
}

pub fn file_length(path: &str) -> Result<u64, ProcessingError> {
    std::fs::metadata(path)
        .map(|meta| meta.len())
        .map_err(|error| ProcessingError::Failure(format!("读取输出文件大小失败 {path}：{error}")))
}
