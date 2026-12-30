use super::ordered_json::{self, Val};
use super::response::{is_valid_cover_url, MediaItem, ParseResponse, COVER_SCOPE_NON_ROOT, COVER_SCOPE_ROOT};
use super::url::{extension_of_path, is_web_url, parse_web_url, url_path};
use std::collections::HashSet;

fn infer_extension(url: &str, fallback: &str) -> String {
    if let Some(uri) = parse_web_url(url) {
        let path = url_path(&uri);
        let ext = extension_of_path(&path).trim_start_matches('.').to_ascii_lowercase();
        if !ext.is_empty() && ext.len() <= 8 && ext.chars().all(|c| c.is_ascii_alphanumeric()) { return ext; }
    }
    fallback.to_string()
}
fn read_str(v: &Val, name: &str) -> String { v.get(name).and_then(Val::string_value).unwrap_or_default() }

// 返回 (错误种类, 消息)：empty / invalid / root
pub fn parse_text(json: &str) -> Result<ParseResponse, (&'static str, String)> {
    if json.trim().is_empty() { return Err(("empty", "parse-video 未返回有效解析结果。".into())); }
    let root = ordered_json::parse(json).map_err(|_| ("invalid", "parse-video 返回的 JSON 格式无效。".into()))?;
    parse_root(&root)
}
pub fn parse_root(root: &Val) -> Result<ParseResponse, (&'static str, String)> {
    if root.obj().is_none() { return Err(("root", "parse-video 返回结果不是有效的对象结构。".into())); }
    let title = read_str(root, "title").trim().to_string();
    let mut author_name = String::new();
    let mut author_uid = String::new();
    if let Some(author) = root.get("author") { if author.obj().is_some() { author_name = read_str(author, "name").trim().to_string(); author_uid = read_str(author, "uid").trim().to_string(); } }
    let video_url = read_str(root, "video_url").trim().to_string();
    let music_url = read_str(root, "music_url").trim().to_string();
    let raw_cover = read_str(root, "cover_url").trim().to_string();
    let cover = if is_valid_cover_url(Some(&raw_cover), None, false) { raw_cover } else { String::new() };
    let mut items: Vec<MediaItem> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    if is_web_url(&video_url) && seen.insert(video_url.clone()) {
        let format = infer_extension(&video_url, "mp4");
        items.push(MediaItem { group_key: "videos:0".into(), cover_group_scope: Some(COVER_SCOPE_ROOT.into()), name: if title.trim().is_empty() { "视频".into() } else { title.clone() }, url: video_url, thumbnail_url: cover.clone(), kind: "视频".into(), quality: "无水印".into(), format, ..Default::default() });
    }
    if let Some(Val::Arr(images)) = root.get("images") {
        for (index, element) in images.iter().enumerate() {
            let (img_url, live_url) = match element {
                Val::Str(s) => (s.trim().to_string(), String::new()),
                Val::Obj(_) => (read_str(element, "url").trim().to_string(), read_str(element, "live_photo_url").trim().to_string()),
                _ => (String::new(), String::new()),
            };
            if is_web_url(&img_url) && seen.insert(img_url.clone()) {
                items.push(MediaItem { group_key: format!("images:{index}"), cover_group_scope: Some(COVER_SCOPE_ROOT.into()), name: format!("图片 {}", index + 1), url: img_url.clone(), thumbnail_url: img_url.clone(), kind: "图片".into(), quality: "原图".into(), format: infer_extension(&img_url, "jpg"), ..Default::default() });
            }
            if is_web_url(&live_url) && seen.insert(live_url.clone()) {
                let thumb = if is_valid_cover_url(Some(&img_url), None, false) { img_url } else { cover.clone() };
                items.push(MediaItem { group_key: format!("livephoto:{index}"), cover_group_scope: Some(COVER_SCOPE_NON_ROOT.into()), name: format!("实况视频 {}", index + 1), url: live_url.clone(), thumbnail_url: thumb, kind: "视频".into(), quality: "LivePhoto".into(), format: infer_extension(&live_url, "mp4"), ..Default::default() });
            }
        }
    }
    if is_web_url(&music_url) && seen.insert(music_url.clone()) {
        items.push(MediaItem { group_key: "audios:0".into(), cover_group_scope: Some(COVER_SCOPE_NON_ROOT.into()), name: "背景音乐".into(), url: music_url.clone(), thumbnail_url: cover, kind: "音频".into(), quality: "音频".into(), format: infer_extension(&music_url, "mp3"), ..Default::default() });
    }
    super::cover::apply_image_cover_fallbacks(&mut items, false);
    let mut extra = Vec::new();
    if !author_name.trim().is_empty() { extra.push(format!("作者：{author_name}")); }
    if !author_uid.trim().is_empty() { extra.push(format!("UID：{author_uid}")); }
    extra.push("解析源：parse-video".into());
    let count = |t: &str| items.iter().filter(|i| i.kind == t).count();
    let summary = format!("{} 项素材 · 视频 {} · 图片 {} · 音频 {}", items.len(), count("视频"), count("图片"), count("音频"));
    Ok(ParseResponse { title: if title.trim().is_empty() { author_name } else { title.clone() }, text: title, additional_info: extra.join(" · "), media_items: items, summary, used_image_fallback: false, fallback_reason: String::new() })
}
