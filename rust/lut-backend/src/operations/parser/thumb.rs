use super::response::{collect_video_url_set, is_valid_cover_url, MediaItem};
use super::cover::resolve_fallback_thumbnail_map;
fn be16(d: &[u8], o: usize) -> u32 { ((d[o] as u32) << 8) | d[o+1] as u32 }
fn be32(d: &[u8], o: usize) -> u32 { ((d[o] as u32) << 24) | ((d[o+1] as u32) << 16) | ((d[o+2] as u32) << 8) | d[o+3] as u32 }
fn le16(d: &[u8], o: usize) -> u32 { (d[o] as u32) | ((d[o+1] as u32) << 8) }
fn le32(d: &[u8], o: usize) -> u32 { (d[o] as u32) | ((d[o+1] as u32) << 8) | ((d[o+2] as u32) << 16) | ((d[o+3] as u32) << 24) }

pub fn read_image_dimensions(data: &[u8]) -> Option<(i32, i32, String)> {
    if data.len() < 10 { return None; }
    if data.len() >= 24 && data[..8] == [0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A] {
        let w = be32(data, 16) as i32; let h = be32(data, 20) as i32;
        if w > 0 && h > 0 { return Some((w, h, ".png".into())); }
    }
    if data.len() >= 10 && (&data[..6] == b"GIF87a" || &data[..6] == b"GIF89a") {
        let w = le16(data, 6) as i32; let h = le16(data, 8) as i32;
        if w > 0 && h > 0 { return Some((w, h, ".gif".into())); }
    }
    if data.len() >= 26 && &data[..2] == b"BM" {
        let w = le32(data, 18) as i32; let h = (le32(data, 22) as i32).abs();
        if w > 0 && h > 0 { return Some((w, h, ".bmp".into())); }
    }
    if data.len() >= 30 && &data[..4] == b"RIFF" && &data[8..12] == b"WEBP" {
        let chunk = &data[12..16];
        if chunk == b"VP8X" {
            let w = 1 + (data[24] as i32 | (data[25] as i32) << 8 | (data[26] as i32) << 16);
            let h = 1 + (data[27] as i32 | (data[28] as i32) << 8 | (data[29] as i32) << 16);
            if w > 0 && h > 0 { return Some((w, h, ".webp".into())); }
        } else if chunk == b"VP8 " && data.len() >= 30 && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A {
            let w = (le16(data, 26) & 0x3FFF) as i32; let h = (le16(data, 28) & 0x3FFF) as i32;
            if w > 0 && h > 0 { return Some((w, h, ".webp".into())); }
        } else if chunk == b"VP8L" && data[20] == 0x2F {
            let bits = le32(data, 21);
            let w = (bits & 0x3FFF) as i32 + 1; let h = ((bits >> 14) & 0x3FFF) as i32 + 1;
            if w > 0 && h > 0 { return Some((w, h, ".webp".into())); }
        }
    }
    if data.len() >= 4 && data[0] == 0xFF && data[1] == 0xD8 {
        let mut offset = 2usize;
        while offset + 4 <= data.len() {
            if data[offset] != 0xFF { offset += 1; continue; }
            while offset < data.len() && data[offset] == 0xFF { offset += 1; }
            if offset >= data.len() { break; }
            let marker = data[offset]; offset += 1;
            if marker == 0xD9 || marker == 0xDA { break; }
            if marker == 0x01 || (0xD0..=0xD7).contains(&marker) { continue; }
            if offset + 2 > data.len() { break; }
            let len = be16(data, offset) as usize;
            if len < 2 || offset + len > data.len() { break; }
            let is_sof = (0xC0..=0xCF).contains(&marker) && !matches!(marker, 0xC4 | 0xC8 | 0xCC);
            if is_sof && len >= 7 {
                let h = be16(data, offset + 3) as i32; let w = be16(data, offset + 5) as i32;
                if w > 0 && h > 0 { return Some((w, h, ".jpg".into())); }
                break;
            }
            offset += len;
        }
        return Some((0, 0, ".jpg".into()));
    }
    None
}
pub fn format_bytes(bytes: i64) -> String {
    if bytes <= 0 { return "0 B".into(); }
    let units = ["B","KB","MB","GB","TB"];
    let mut value = bytes as f64; let mut unit = 0usize;
    while value >= 1024.0 && unit < 4 { value /= 1024.0; unit += 1; }
    if unit == 0 { format!("{} B", value as i64) } else { format!("{} {}", super::response::format_round2(value), units[unit]) }
}
pub fn resolve_primary_cover(entry_thumbnail: Option<&str>, items: &[MediaItem], allow_isolated: bool) -> Option<String> {
    let video_urls = collect_video_url_set(items);
    if is_valid_cover_url(entry_thumbnail, Some(&video_urls), allow_isolated) { return Some(entry_thumbnail.unwrap().trim().to_string()); }
    for item in items { if is_valid_cover_url(Some(&item.thumbnail_url), Some(&video_urls), allow_isolated) { return Some(item.thumbnail_url.trim().to_string()); } }
    for item in items { if item.kind == "图片" && is_valid_cover_url(Some(&item.url), Some(&video_urls), allow_isolated) { return Some(item.url.trim().to_string()); } }
    let map = resolve_fallback_thumbnail_map(items, allow_isolated);
    for pair in map { let value = pair.1; if is_valid_cover_url(Some(&value), Some(&video_urls), allow_isolated) { return Some(value.trim().to_string()); } }
    None
}
pub fn url_hash12(value: &str) -> String {
    use sha2::{Digest, Sha256};
    let digest = Sha256::digest(value.as_bytes());
    digest[..12].iter().map(|b| format!("{b:02x}")).collect()
}
pub fn cache_extension(content_type: Option<&str>, url: &str) -> String {
    let ct = content_type.unwrap_or("").to_ascii_lowercase();
    let ct = ct.split(';').next().unwrap_or("").trim().to_string();
    match ct.as_str() {
        "image/jpeg" | "image/jpg" => return ".jpg".into(),
        "image/png" => return ".png".into(),
        "image/webp" => return ".webp".into(),
        "image/gif" => return ".gif".into(),
        "image/bmp" => return ".bmp".into(),
        _ => {}
    }
    let ext = super::url::url_extension(url);
    let e = format!(".{ext}");
    if [".jpg",".jpeg",".png",".webp",".gif",".bmp"].contains(&e.as_str()) { e } else { String::new() }
}
