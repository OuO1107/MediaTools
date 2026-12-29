//! 容器头探测（ISO BMFF / Matroska / AVI）的进程内实现，以及 ffprobe 回落解析。
//! 判定规则与 C# 版 ContainerHeaderProbe / OrientationMetadataProbe 保持一致。

use crate::{Cancellation, ProcessingError};
use std::fs::File;
use std::time::Duration;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

const MAX_EBML_DEPTH: usize = 8;
const MAX_ELEMENT_COUNT: usize = 100_000;

#[derive(Debug, Clone, Default)]
pub(crate) struct HeaderProbe {
    pub width: i64,
    pub height: i64,
    pub rotation: i64,
    pub display_width: i64,
    pub display_height: i64,
    pub duration_seconds: f64,
    pub container: String,
}

struct Reader<'a> {
    file: File,
    len: i64,
    pos: i64,
    _path: &'a Path,
}

impl<'a> Reader<'a> {
    fn open(path: &'a Path) -> Option<Self> {
        let file = File::open(path).ok()?;
        let len = file.metadata().ok()?.len() as i64;
        Some(Self { file, len, pos: 0, _path: path })
    }

    fn seek(&mut self, position: i64) -> bool {
        if position < 0 || position > self.len {
            return false;
        }
        if self.file.seek(SeekFrom::Start(position as u64)).is_err() {
            return false;
        }
        self.pos = position;
        true
    }

    fn read_exact(&mut self, position: i64, buffer: &mut [u8]) -> bool {
        if position < 0 || position.checked_add(buffer.len() as i64).map_or(true, |end| end > self.len) {
            return false;
        }
        if self.file.seek(SeekFrom::Start(position as u64)).is_err() {
            return false;
        }
        if self.file.read_exact(buffer).is_err() {
            return false;
        }
        self.pos = position + buffer.len() as i64;
        true
    }

    fn read_byte(&mut self) -> Option<u8> {
        if self.pos < 0 || self.pos >= self.len {
            return None;
        }
        let mut byte = [0u8; 1];
        if self.file.read_exact(&mut byte).is_err() {
            return None;
        }
        self.pos += 1;
        Some(byte[0])
    }
}

fn read_u32_be(buf: &[u8], offset: usize) -> u32 {
    u32::from_be_bytes([buf[offset], buf[offset + 1], buf[offset + 2], buf[offset + 3]])
}

fn read_i32_be(buf: &[u8], offset: usize) -> i32 {
    i32::from_be_bytes([buf[offset], buf[offset + 1], buf[offset + 2], buf[offset + 3]])
}

fn read_i64_be(buf: &[u8], offset: usize) -> i64 {
    i64::from_be_bytes([
        buf[offset], buf[offset + 1], buf[offset + 2], buf[offset + 3],
        buf[offset + 4], buf[offset + 5], buf[offset + 6], buf[offset + 7],
    ])
}

fn read_u32_le(buf: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes([buf[offset], buf[offset + 1], buf[offset + 2], buf[offset + 3]])
}

fn extension(path: &str) -> String {
    Path::new(path)
        .extension()
        .and_then(|value| value.to_str())
        .map(|value| format!(".{}", value.to_ascii_lowercase()))
        .unwrap_or_default()
}

fn ascii(bytes: &[u8]) -> String {
    String::from_utf8_lossy(bytes).into_owned()
}

pub(crate) fn try_probe(path: &str) -> Option<HeaderProbe> {
    if path.is_empty() {
        return None;
    }
    let ext = extension(path);
    let iso_bmff = matches!(ext.as_str(), ".mp4" | ".mov" | ".m4v" | ".3gp");
    let matroska = matches!(ext.as_str(), ".mkv" | ".webm");
    let riff = ext == ".avi";
    if !iso_bmff && !matroska && !riff {
        return None;
    }
    let mut reader = Reader::open(Path::new(path))?;
    if reader.len < 16 {
        return None;
    }
    let result = if iso_bmff {
        try_probe_iso_bmff(&mut reader)
    } else if matroska {
        try_probe_matroska(&mut reader)
    } else {
        try_probe_avi(&mut reader)
    };
    result.ok().filter(|probe| probe.width > 0 && probe.height > 0)
}

struct BoxHeader {
    box_type: [u8; 4],
    payload_start: i64,
    end: i64,
}

fn try_read_box(reader: &mut Reader, limit: i64) -> Option<BoxHeader> {
    let box_start = reader.pos;
    if box_start + 8 > limit {
        return None;
    }
    let mut header = [0u8; 8];
    if !reader.read_exact(box_start, &mut header) {
        return None;
    }
    let mut size = read_u32_be(&header, 0) as i64;
    let box_type = [header[4], header[5], header[6], header[7]];
    let mut header_length = 8i64;
    if size == 1 {
        let mut large = [0u8; 8];
        if !reader.read_exact(box_start + 8, &mut large) {
            return None;
        }
        size = read_i64_be(&large, 0);
        header_length = 16;
    } else if size == 0 {
        size = limit - box_start;
    }
    if size < header_length {
        return None;
    }
    let payload_start = box_start + header_length;
    let end = (box_start + size).min(limit);
    if end < payload_start {
        return None;
    }
    reader.pos = payload_start;
    Some(BoxHeader { box_type, payload_start, end })
}

fn try_probe_iso_bmff(reader: &mut Reader) -> Result<HeaderProbe, ()> {
    let file_length = reader.len;
    let mut result = HeaderProbe::default();
    let mut moov_start = -1i64;
    let mut moov_end = -1i64;
    reader.seek(0);
    while reader.pos + 8 <= file_length {
        let Some(header) = try_read_box(reader, file_length) else { break };
        if &header.box_type == b"moov" {
            moov_start = header.payload_start;
            moov_end = header.end;
            break;
        }
        if !reader.seek(header.end) {
            break;
        }
    }
    if moov_start < 0 || moov_end <= moov_start {
        return Err(());
    }

    let mut first_width = 0i64;
    let mut first_height = 0i64;
    let mut first_rotation = 0i64;
    let mut video_tracks = 0i64;
    let mut first_valid = false;

    reader.seek(moov_start);
    let mut guard = 0usize;
    while reader.pos + 8 <= moov_end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(header) = try_read_box(reader, moov_end) else { break };
        if &header.box_type == b"mvhd" && header.end - header.payload_start >= 20 {
            let mut head = [0u8; 32];
            let size = ((header.end - header.payload_start) as usize).min(head.len());
            if reader.read_exact(header.payload_start, &mut head[..size])
                && (head[0] == 0 || (head[0] == 1 && size >= 32))
            {
                let (scale_offset, duration_offset, version1) = if head[0] == 1 { (20usize, 24usize, true) } else { (12usize, 16usize, false) };
                let scale = read_u32_be(&head, scale_offset) as i64;
                let duration = if version1 {
                    read_i64_be(&head, duration_offset)
                } else {
                    read_u32_be(&head, duration_offset) as i64
                };
                if scale > 0 && duration > 0 && duration != u32::MAX as i64 {
                    result.duration_seconds = duration as f64 / scale as f64;
                }
            }
        }
        if &header.box_type == b"trak" {
            let (width, height, rotation, handler) = try_read_trak(reader, header.payload_start, header.end);
            if handler.is_none() {
                return Err(());
            }
            if handler.as_deref() == Some("vide") {
                let is_first = video_tracks == 0;
                video_tracks += 1;
                if is_first {
                    first_valid = width > 0 && height > 0;
                    first_width = width;
                    first_height = height;
                    first_rotation = rotation;
                }
            }
        }
        if header.end <= header.payload_start {
            break;
        }
        if !reader.seek(header.end) {
            break;
        }
    }

    if !first_valid {
        return Err(());
    }
    result.width = first_width;
    result.height = first_height;
    result.rotation = first_rotation;
    result.container = "isobmff".to_owned();
    Ok(result)
}

fn try_read_trak(reader: &mut Reader, start: i64, end: i64) -> (i64, i64, i64, Option<String>) {
    let mut width = 0i64;
    let mut height = 0i64;
    let mut rotation = 0i64;
    let mut handler: Option<String> = None;
    let saved = reader.pos;
    let mut got_tkhd = false;
    reader.seek(start);
    let mut guard = 0usize;
    while reader.pos + 8 <= end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(header) = try_read_box(reader, end) else { break };
        if &header.box_type == b"tkhd" {
            if let Some(parsed) = try_parse_tkhd(reader, &header) {
                width = parsed.0;
                height = parsed.1;
                rotation = parsed.2;
                got_tkhd = true;
            } else {
                got_tkhd = false;
            }
        } else if &header.box_type == b"mdia" {
            handler = read_handler_type(reader, header.payload_start, header.end);
        }
        if !reader.seek(header.end) {
            break;
        }
    }
    reader.pos = saved;
    (if got_tkhd { width } else { 0 }, if got_tkhd { height } else { 0 }, if got_tkhd { rotation } else { 0 }, handler)
}

fn try_parse_tkhd(reader: &mut Reader, header: &BoxHeader) -> Option<(i64, i64, i64)> {
    let size = header.end - header.payload_start;
    if size < 84 {
        return None;
    }
    let buffer_len = size.min(128) as usize;
    let mut buffer = [0u8; 128];
    if !reader.read_exact(header.payload_start, &mut buffer[..buffer_len]) {
        return None;
    }
    let version = buffer[0];
    if version != 0 && version != 1 {
        return None;
    }
    let matrix_offset = if version == 1 { 52 } else { 40 };
    let width_offset = if version == 1 { 88 } else { 76 };
    let height_offset = if version == 1 { 92 } else { 80 };
    if height_offset + 4 > buffer_len {
        return None;
    }
    let a = read_i32_be(&buffer, matrix_offset);
    let b = read_i32_be(&buffer, matrix_offset + 4);
    let u = read_i32_be(&buffer, matrix_offset + 8);
    let c = read_i32_be(&buffer, matrix_offset + 12);
    let d = read_i32_be(&buffer, matrix_offset + 16);
    let v = read_i32_be(&buffer, matrix_offset + 20);
    let x = read_i32_be(&buffer, matrix_offset + 24);
    let y = read_i32_be(&buffer, matrix_offset + 28);
    let w = read_i32_be(&buffer, matrix_offset + 32);
    let raw_width = read_u32_be(&buffer, width_offset) as u64;
    let raw_height = read_u32_be(&buffer, height_offset) as u64;
    if (raw_width & 0xffff) != 0 || (raw_height & 0xffff) != 0 {
        return None;
    }
    let width = (raw_width >> 16) as i64;
    let height = (raw_height >> 16) as i64;
    if width <= 0 || height <= 0 {
        return None;
    }
    if !is_orthogonal_rotation_matrix(a, b, u, c, d, v, x, y, w) {
        return None;
    }
    let rotation = rotation_from_matrix(a, b)?;
    Some((width, height, rotation))
}

fn is_orthogonal_rotation_matrix(a: i32, b: i32, u: i32, c: i32, d: i32, v: i32, _x: i32, _y: i32, w: i32) -> bool {
    const SCALE: f64 = 65536.0;
    let da = a as f64 / SCALE;
    let db = b as f64 / SCALE;
    let dc = c as f64 / SCALE;
    let dd = d as f64 / SCALE;
    let tolerance = 0.0001;
    let determinant = da * dd - db * dc;
    let dot = da * dc + db * dd;
    u == 0
        && v == 0
        && w == 1_073_741_824
        && (determinant - 1.0).abs() <= tolerance
        && dot.abs() <= tolerance
        && (da.abs() + db.abs() - 1.0).abs() <= tolerance
        && (dc.abs() + dd.abs() - 1.0).abs() <= tolerance
}

fn rotation_from_matrix(a: i32, b: i32) -> Option<i64> {
    if a == 0 && b == 0 {
        return None;
    }
    let mut degrees = -(b as f64).atan2(a as f64) * 180.0 / std::f64::consts::PI;
    if degrees < 0.0 {
        degrees += 360.0;
    }
    let snapped = (degrees / 90.0).round() as i64 * 90;
    if (degrees - snapped as f64).abs() > 0.5 {
        return None;
    }
    Some((snapped % 360 + 360) % 360)
}

fn read_handler_type(reader: &mut Reader, start: i64, end: i64) -> Option<String> {
    let saved = reader.pos;
    let mut handler = None;
    reader.seek(start);
    let mut guard = 0usize;
    while reader.pos + 8 <= end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(header) = try_read_box(reader, end) else { break };
        if &header.box_type == b"hdlr" {
            if header.end - header.payload_start >= 12 {
                let mut buffer = [0u8; 12];
                if reader.read_exact(header.payload_start, &mut buffer) {
                    handler = Some(ascii(&buffer[8..12]));
                }
            }
            break;
        }
        if !reader.seek(header.end) {
            break;
        }
    }
    reader.pos = saved;
    handler
}

#[derive(Default)]
struct MatroskaState {
    width: i64,
    height: i64,
    display_width: i64,
    display_height: i64,
    valid: bool,
    error: Option<String>,
    found: bool,
}

fn read_ebml_id(reader: &mut Reader) -> Option<u64> {
    let first = reader.read_byte()?;
    let length = ebml_length(first);
    if !(1..=4).contains(&length) {
        return None;
    }
    let mut id = first as u64;
    for _ in 1..length {
        let next = reader.read_byte()?;
        id = (id << 8) | next as u64;
    }
    Some(id)
}

fn read_ebml_size(reader: &mut Reader) -> Option<(i64, bool)> {
    let first = reader.read_byte()?;
    let length = ebml_length(first);
    if !(1..=8).contains(&length) {
        return None;
    }
    let mask = 0xFFi64 >> length;
    let mut value = (first as i64) & mask;
    let mut all_ones = value == mask;
    for _ in 1..length {
        let next = reader.read_byte()?;
        value = (value << 8) | next as i64;
        if next != 0xFF {
            all_ones = false;
        }
    }
    if all_ones {
        return Some((i64::MAX, true));
    }
    Some((value, false))
}

fn ebml_length(first: u8) -> usize {
    for i in 0..8 {
        if (first & (0x80 >> i)) != 0 {
            return i + 1;
        }
    }
    0
}

fn read_ebml_uint(reader: &mut Reader, payload_start: i64, payload_end: i64) -> Option<i64> {
    let length = payload_end - payload_start;
    if !(1..=8).contains(&length) {
        return None;
    }
    if payload_start + length > reader.len {
        return None;
    }
    if !reader.seek(payload_start) {
        return None;
    }
    let mut value = 0i64;
    for _ in 0..length {
        let next = reader.read_byte()? as i64;
        value = (value << 8) | next;
    }
    Some(value)
}

fn try_probe_matroska(reader: &mut Reader) -> Result<HeaderProbe, ()> {
    let file_length = reader.len;
    let mut segment_start = -1i64;
    let mut segment_end = -1i64;
    reader.seek(0);
    while reader.pos + 2 <= file_length {
        let Some(id) = read_ebml_id(reader) else { break };
        let Some((size, unknown)) = read_ebml_size(reader) else { break };
        let payload_start = reader.pos;
        let mut end = if unknown { file_length } else { payload_start + size };
        if end > file_length {
            end = file_length;
        }
        if id == 0x18538067 {
            segment_start = payload_start;
            segment_end = end;
            break;
        }
        if unknown || end < payload_start {
            break;
        }
        if !reader.seek(end) {
            break;
        }
    }
    if segment_start < 0 {
        return Err(());
    }
    let mut state = MatroskaState::default();
    find_tracks(reader, segment_start, segment_end, &mut state, 0);
    if !state.found || !state.valid || state.width <= 0 || state.height <= 0 {
        return Err(());
    }
    Ok(HeaderProbe {
        width: state.width,
        height: state.height,
        rotation: 0,
        display_width: if state.display_width > 0 { state.display_width } else { state.width },
        display_height: if state.display_height > 0 { state.display_height } else { state.height },
        duration_seconds: 0.0,
        container: "matroska".to_owned(),
    })
}

fn find_tracks(reader: &mut Reader, start: i64, end: i64, state: &mut MatroskaState, depth: usize) {
    if depth > MAX_EBML_DEPTH || state.found {
        return;
    }
    let saved = reader.pos;
    reader.seek(start);
    let mut guard = 0usize;
    while reader.pos < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(reader) else { break };
        let Some((size, unknown)) = read_ebml_size(reader) else { break };
        let payload_start = reader.pos;
        let mut payload_end = if unknown { end } else { payload_start + size };
        if payload_end > end {
            payload_end = end;
        }
        if id == 0x1654AE6B {
            read_track_entries(reader, payload_start, payload_end, state, depth + 1);
        }
        if state.found || unknown || payload_end < payload_start {
            break;
        }
        reader.pos = payload_end;
    }
    reader.pos = saved;
}

fn read_track_entries(reader: &mut Reader, start: i64, end: i64, state: &mut MatroskaState, depth: usize) {
    if depth > MAX_EBML_DEPTH || state.found {
        return;
    }
    let saved = reader.pos;
    reader.seek(start);
    let mut guard = 0usize;
    while reader.pos < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(reader) else { break };
        let Some((size, unknown)) = read_ebml_size(reader) else { break };
        let payload_start = reader.pos;
        let mut payload_end = if unknown { end } else { payload_start + size };
        if payload_end > end {
            payload_end = end;
        }
        if id == 0xAE {
            read_one_track_entry(reader, payload_start, payload_end, state, depth + 1);
        }
        if state.found || unknown || payload_end < payload_start {
            break;
        }
        reader.pos = payload_end;
    }
    reader.pos = saved;
}

fn read_one_track_entry(reader: &mut Reader, start: i64, end: i64, state: &mut MatroskaState, depth: usize) {
    if depth > MAX_EBML_DEPTH || state.found {
        return;
    }
    let mut track_type = -1i64;
    let mut width = 0i64;
    let mut height = 0i64;
    let mut display_width = 0i64;
    let mut display_height = 0i64;
    let mut supported = true;
    let saved = reader.pos;
    reader.seek(start);
    let mut guard = 0usize;
    while reader.pos < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(reader) else { break };
        let Some((size, unknown)) = read_ebml_size(reader) else { break };
        let payload_start = reader.pos;
        let mut payload_end = if unknown { end } else { payload_start + size };
        if payload_end > end {
            payload_end = end;
        }
        if id == 0x83 {
            if let Some(value) = read_ebml_uint(reader, payload_start, payload_end) {
                track_type = value;
            }
        } else if id == 0xE0 {
            supported = read_video_element(reader, payload_start, payload_end, &mut width, &mut height,
                &mut display_width, &mut display_height, depth + 1);
        }
        if unknown || payload_end < payload_start {
            break;
        }
        reader.pos = payload_end;
    }
    reader.pos = saved;
    if track_type == 1 || track_type < 0 {
        state.found = true;
        state.valid = track_type == 1 && supported && width > 0 && height > 0;
        state.width = width;
        state.height = height;
        state.display_width = display_width;
        state.display_height = display_height;
        state.error = if state.valid { None } else { Some("Matroska 第一主视频轨尺寸、显示单位或变换不受快路支持".to_owned()) };
    }
}

fn read_video_element(reader: &mut Reader, start: i64, end: i64, width: &mut i64, height: &mut i64,
    display_width: &mut i64, display_height: &mut i64, depth: usize) -> bool {
    if depth > MAX_EBML_DEPTH {
        return false;
    }
    let saved = reader.pos;
    let mut supported = true;
    reader.seek(start);
    let mut guard = 0usize;
    while reader.pos < end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let Some(id) = read_ebml_id(reader) else { break };
        let Some((size, unknown)) = read_ebml_size(reader) else { break };
        let payload_start = reader.pos;
        let mut payload_end = if unknown { end } else { payload_start + size };
        if payload_end > end {
            payload_end = end;
        }
        if matches!(id, 0xB0 | 0xBA | 0x54B0 | 0x54BA) {
            match read_ebml_uint(reader, payload_start, payload_end) {
                Some(value) if value > 0 && value <= i32::MAX as i64 => {
                    match id {
                        0xB0 => *width = value,
                        0xBA => *height = value,
                        0x54B0 => *display_width = value,
                        _ => *display_height = value,
                    }
                }
                _ => supported = false,
            }
        } else if matches!(id, 0x54B2 | 0x54AA | 0x54BB | 0x54CC | 0x54DD) {
            match read_ebml_uint(reader, payload_start, payload_end) {
                Some(0) => {}
                _ => supported = false,
            }
        } else if id == 0x7670 {
            supported = false;
        }
        if unknown || payload_end < payload_start {
            break;
        }
        reader.pos = payload_end;
    }
    reader.pos = saved;
    supported
}

fn try_probe_avi(reader: &mut Reader) -> Result<HeaderProbe, ()> {
    let file_length = reader.len;
    if file_length < 12 {
        return Err(());
    }
    let mut header = [0u8; 12];
    if !reader.read_exact(0, &mut header) {
        return Err(());
    }
    if &header[0..4] != b"RIFF" || &header[8..12] != b"AVI " {
        return Err(());
    }
    let riff_end = file_length.min(8 + read_u32_le(&header, 4) as i64);
    let mut width = 0i64;
    let mut height = 0i64;
    let mut position = 12i64;
    let mut guard = 0usize;
    while position + 8 <= riff_end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let mut chunk = [0u8; 8];
        if !reader.read_exact(position, &mut chunk) {
            break;
        }
        let id = &chunk[0..4];
        let size = read_u32_le(&chunk, 4) as i64;
        let payload_start = position + 8;
        let payload_end = riff_end.min(payload_start + size);
        if id == b"LIST" && payload_end - payload_start >= 4 {
            let mut list_type = [0u8; 4];
            if reader.read_exact(payload_start, &mut list_type) && &list_type == b"hdrl" {
                read_avi_hdrl(reader, payload_start + 4, payload_end, &mut width, &mut height);
                if width > 0 && height > 0 {
                    break;
                }
            }
        }
        position = payload_end + (payload_end & 1);
    }
    if width <= 0 || height <= 0 {
        return Err(());
    }
    Ok(HeaderProbe {
        width,
        height,
        rotation: 0,
        display_width: 0,
        display_height: 0,
        duration_seconds: 0.0,
        container: "riff-avi".to_owned(),
    })
}

fn read_avi_hdrl(reader: &mut Reader, start: i64, end: i64, width: &mut i64, height: &mut i64) {
    let mut position = start;
    let mut guard = 0usize;
    while position + 8 <= end && guard < MAX_ELEMENT_COUNT {
        guard += 1;
        let mut chunk = [0u8; 8];
        if !reader.read_exact(position, &mut chunk) {
            return;
        }
        let id = &chunk[0..4];
        let size = read_u32_le(&chunk, 4) as i64;
        let payload_start = position + 8;
        let payload_end = end.min(payload_start + size);
        if id == b"avih" && size >= 40 {
            let mut buffer = [0u8; 40];
            if reader.read_exact(payload_start, &mut buffer) {
                *width = read_u32_le(&buffer, 32) as i64;
                *height = read_u32_le(&buffer, 36) as i64;
                return;
            }
        }
        position = payload_end + (payload_end & 1);
    }
}

// ============================================================ ffprobe JSON

#[derive(Debug, Clone, Default)]
pub(crate) struct Metadata {
    pub width: Option<i64>,
    pub height: Option<i64>,
    pub rotation: i64,
    pub display_width: Option<i64>,
    pub display_height: Option<i64>,
    pub duration_seconds: f64,
    pub error: String,
    pub in_process: bool,
    pub container: String,
}

impl Metadata {
    pub fn from_header(header: &HeaderProbe) -> Self {
        Self {
            width: Some(header.width),
            height: Some(header.height),
            rotation: header.rotation,
            display_width: Some(if header.display_width > 0 { header.display_width } else { header.width }),
            display_height: Some(if header.display_height > 0 { header.display_height } else { header.height }),
            duration_seconds: header.duration_seconds,
            error: String::new(),
            in_process: true,
            container: header.container.clone(),
        }
    }

    pub fn error(message: String, width: Option<i64>, height: Option<i64>, rotation: i64) -> Self {
        Self {
            width,
            height,
            rotation,
            display_width: None,
            display_height: None,
            duration_seconds: 0.0,
            error: message,
            in_process: false,
            container: String::new(),
        }
    }
}

fn value_as_string(value: &serde_json::Value) -> String {
    match value {
        serde_json::Value::String(text) => text.clone(),
        serde_json::Value::Number(number) => number.to_string(),
        other => other.to_string(),
    }
}

fn dimension(stream: &serde_json::Value, name: &str) -> Option<i64> {
    let value = stream.get(name)?;
    value_as_string(value).parse::<i64>().ok().filter(|value| *value > 0)
}

fn ratio(stream: &serde_json::Value, name: &str) -> Option<f64> {
    let value = stream.get(name)?;
    let text = value_as_string(value);
    let parts: Vec<&str> = text.split(':').collect();
    if parts.len() != 2 {
        return None;
    }
    let numerator = parts[0].parse::<f64>().ok()?;
    let denominator = parts[1].parse::<f64>().ok()?;
    if numerator <= 0.0 || denominator <= 0.0 {
        return None;
    }
    let ratio = numerator / denominator;
    ratio.is_finite().then_some(ratio)
}

fn parse_duration(element: &serde_json::Value) -> f64 {
    element
        .get("duration")
        .and_then(|value| value_as_string(value).parse::<f64>().ok())
        .filter(|seconds| seconds.is_finite() && *seconds > 0.0)
        .unwrap_or(0.0)
}

fn validate_display_matrix(text: &str) -> Result<(), String> {
    let mut values = Vec::new();
    for row in text.split('\n') {
        if let Some(index) = row.find(':') {
            for token in row[index + 1..].split_whitespace() {
                let parsed = token.parse::<i64>().map_err(|_| "invalid display matrix".to_owned())?;
                values.push(parsed);
            }
        }
    }
    if values.len() != 9 {
        return Err("invalid display matrix".to_owned());
    }
    let first = values[0] as f64 / 65536.0;
    let second = values[1] as f64 / 65536.0;
    let third = values[3] as f64 / 65536.0;
    let fourth = values[4] as f64 / 65536.0;
    if values[2] != 0
        || values[5] != 0
        || values[8] != 1_073_741_824
        || (first * fourth - second * third - 1.0).abs() > 0.0001
        || (first * third + second * fourth).abs() > 0.0001
        || (first.abs() + second.abs() - 1.0).abs() > 0.0001
        || (third.abs() + fourth.abs() - 1.0).abs() > 0.0001
    {
        return Err("unsupported display matrix; manual review required".to_owned());
    }
    Ok(())
}

fn read_rotation(stream: &serde_json::Value) -> Result<i64, String> {
    let mut candidates: Vec<serde_json::Value> = Vec::new();
    if let Some(tags) = stream.get("tags") {
        if !tags.is_null() {
            let Some(object) = tags.as_object() else { return Err("invalid rotation tags".to_owned()) };
            if let Some(rotate) = object.get("rotate") {
                candidates.push(rotate.clone());
            }
        }
    }
    if let Some(sides) = stream.get("side_data_list") {
        if !sides.is_null() {
            let Some(array) = sides.as_array() else { return Err("invalid display side data".to_owned()) };
            for side in array {
                let Some(object) = side.as_object() else { return Err("invalid display side data".to_owned()) };
                if let Some(matrix) = object.get("displaymatrix") {
                    validate_display_matrix(&value_as_string(matrix))?;
                }
                if let Some(rotate) = object.get("rotation") {
                    candidates.push(rotate.clone());
                }
            }
        }
    }
    let mut selected = 0i64;
    for candidate in candidates {
        let raw = candidate.as_f64().or_else(|| value_as_string(&candidate).parse::<f64>().ok());
        let Some(mut angle) = raw else { return Err("invalid rotation value".to_owned()) };
        angle = (angle % 360.0 + 360.0) % 360.0;
        let rounded = (angle / 90.0).round() * 90.0;
        if !angle.is_finite() || (angle - rounded).abs() > 0.01 {
            return Err("non-right-angle rotation; manual review required".to_owned());
        }
        selected = (rounded as i64).rem_euclid(360);
    }
    Ok(selected)
}

pub(crate) fn parse_ffprobe_json(text: &str) -> Metadata {
    let mut width: Option<i64> = None;
    let mut height: Option<i64> = None;
    let mut rotation = 0i64;
    let result: Result<Metadata, String> = (|| {
        let root: serde_json::Value = serde_json::from_str(text).map_err(|error| error.to_string())?;
        let streams = root
            .get("streams")
            .and_then(|streams| streams.as_array())
            .filter(|streams| !streams.is_empty())
            .ok_or_else(|| "no valid first video stream".to_owned())?;
        let stream = streams[0]
            .as_object()
            .ok_or_else(|| "no valid first video stream".to_owned())?;
        let stream_value = serde_json::Value::Object(stream.clone());
        width = dimension(&stream_value, "width");
        height = dimension(&stream_value, "height");
        if width.is_none() || height.is_none() {
            return Err("invalid first video stream dimensions".to_owned());
        }
        rotation = read_rotation(&stream_value)?;
        let aspect = ratio(&stream_value, "sample_aspect_ratio");
        let display = if let Some(aspect) = aspect {
            (width.unwrap() as f64 * aspect).round()
        } else if let Some(dar) = ratio(&stream_value, "display_aspect_ratio") {
            (height.unwrap() as f64 * dar).round()
        } else {
            width.unwrap() as f64
        };
        if !display.is_finite() || display <= 0.0 || display > i32::MAX as f64 {
            return Err("invalid display dimensions".to_owned());
        }
        let mut duration = parse_duration(&stream_value);
        if duration <= 0.0 {
            if let Some(format) = root.get("format") {
                duration = parse_duration(format);
            }
        }
        Ok(Metadata {
            width,
            height,
            rotation,
            display_width: Some(display as i64),
            display_height: height,
            duration_seconds: duration,
            error: String::new(),
            in_process: false,
            container: String::new(),
        })
    })();
    match result {
        Ok(metadata) => metadata,
        Err(message) => Metadata::error(message, width, height, rotation),
    }
}

pub(crate) fn inspect(
    path: &str,
    ffprobe: &str,
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<Metadata, ProcessingError> {
    cancel.check()?;
    if let Some(header) = try_probe(path) {
        return Ok(Metadata::from_header(&header));
    }
    if ffprobe.is_empty() {
        return Err(ProcessingError::Failure("无法读取媒体流信息。".into()));
    }
    let args: Vec<_> = [
        "-v", "error", "-select_streams", "v:0", "-show_entries",
        "stream=width,height,duration,sample_aspect_ratio,display_aspect_ratio:stream_tags=rotate:stream_side_data=rotation,displaymatrix:format=duration",
        "-of", "json", path,
    ].into_iter().map(str::to_owned).collect();
    let output = super::run_tool(ffprobe, &args, timeout, cancel)?;
    if !output.status.success() {
        let message = String::from_utf8_lossy(&output.stderr).trim().to_owned();
        return Err(ProcessingError::Failure(if message.is_empty() {
            format!("ffprobe 探测失败（{}）", output.status)
        } else {
            message
        }));
    }
    let metadata = parse_ffprobe_json(&String::from_utf8_lossy(&output.stdout));
    if !metadata.error.is_empty() && metadata.width.is_none() {
        return Err(ProcessingError::Failure(metadata.error));
    }
    Ok(metadata)
}

pub(crate) fn parse_duration_json(text: &str) -> Option<f64> {
    let root: serde_json::Value = serde_json::from_str(text).ok()?;
    if let Some(stream) = root.get("streams").and_then(|value| value.as_array()).and_then(|array| array.first()) {
        let duration = parse_duration(stream);
        if duration > 0.0 {
            return Some(duration);
        }
    }
    if let Some(format) = root.get("format") {
        let duration = parse_duration(format);
        if duration > 0.0 {
            return Some(duration);
        }
    }
    None
}
