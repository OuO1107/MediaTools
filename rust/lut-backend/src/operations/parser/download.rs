use super::url::{extension_of_path, parse_web_url, url_path};

pub fn resolve_referer(url: &str, original_link: Option<&str>) -> Option<String> {
    let Some(web) = parse_web_url(url) else { return None; };
    let rest = web.split("://").nth(1).unwrap_or("");
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    let host = authority.rsplit('@').next().unwrap_or(authority).split(':').next().unwrap_or("").to_ascii_lowercase();
    let has = |keys: &[&str]| keys.iter().any(|k| host.contains(k));
    if has(&["sinaimg", "weibo"]) { return Some("https://weibo.com/".into()); }
    if has(&["hdslb", "bilivideo", "bilibili"]) { return Some("https://www.bilibili.com/".into()); }
    if has(&["douyin"]) { return Some("https://www.douyin.com/".into()); }
    if has(&["kuaishou", "yximgs"]) { return Some("https://www.kuaishou.com/".into()); }
    if has(&["xhscdn", "xiaohongshu"]) { return Some("https://www.xiaohongshu.com/".into()); }
    if let Some(orig) = original_link {
        if let Some(ow) = parse_web_url(orig) {
            let rest = ow.split("://").nth(1).unwrap_or("");
            let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
            return Some(format!("{}://{}/", ow.split("://").next().unwrap_or("https"), authority));
        }
    }
    None
}
pub fn escape_data_string(value: &str) -> String {
    let mut out = String::new();
    for b in value.bytes() {
        let c = b as char;
        if c.is_ascii_alphanumeric() || "-_.~".contains(c) { out.push(c); }
        else { out.push_str(&format!("%{b:02X}")); }
    }
    out
}
pub fn sanitize_file_name(value: &str) -> String {
    if value.trim().is_empty() { return String::new(); }
    let mut cleaned: String = value.chars().map(|c| if c.is_control() || "<>:\"/\\|?*".contains(c) { '_' } else { c }).collect();
    cleaned = cleaned.trim().trim_end_matches(['.', ' ']).to_string();
    if cleaned.chars().count() > 140 { cleaned = cleaned.chars().take(140).collect::<String>().trim_end_matches(['.', ' ']).to_string(); }
    let root = cleaned.rsplit('/').next().unwrap_or(&cleaned);
    let root = root.find('.').map(|i| &root[..i]).unwrap_or(root);
    const RESERVED: [&str; 22] = ["CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"];
    if RESERVED.iter().any(|r| r.eq_ignore_ascii_case(root)) { cleaned = format!("_{cleaned}"); }
    cleaned
}
pub fn safe_key(value: &str, fallback: &str) -> String {
    let safe: String = value.chars().filter(|c| c.is_alphanumeric()).collect();
    if safe.is_empty() { fallback.to_string() } else { safe }
}
pub fn base_name(title: &str, item_name: &str) -> String {
    let title_clean = sanitize_file_name(if title.trim().is_empty() { item_name } else { title });
    let item_clean = sanitize_file_name(item_name);
    let item_root = item_clean.rsplit('/').next().unwrap_or(&item_clean);
    let item_root = item_root.find('.').map(|i| &item_root[..i]).unwrap_or(item_root);
    let base = if item_root.trim().is_empty() || item_root.eq_ignore_ascii_case(&title_clean) { title_clean } else { format!("{title_clean} - {item_root}") };
    if base.trim().is_empty() { "素材".into() } else { base }
}
pub fn safe_extension(value: &str) -> bool {
    value.len() > 1 && value.len() <= 10 && value.starts_with('.') && value[1..].chars().all(|c| c.is_alphanumeric())
}
pub fn final_extension(format: &str, url: &str, disposition_name: &str, content_type: &str) -> String {
    let file_name = disposition_name.trim_matches('"');
    let ext = extension_of_path(file_name);
    let dotted = if ext.is_empty() { String::new() } else { format!(".{ext}") };
    if safe_extension(&dotted) { return dotted.to_ascii_lowercase(); }
    let mut fmt = format.trim().trim_start_matches('.').to_string();
    if let Some(i) = fmt.rfind('/') { fmt = fmt[i + 1..].to_string(); }
    let dotted_fmt = format!(".{fmt}");
    if safe_extension(&dotted_fmt) { return dotted_fmt.to_ascii_lowercase(); }
    if let Some(web) = parse_web_url(url) {
        let from_url = extension_of_path(&url_path(&web));
        let dotted_url = if from_url.is_empty() { String::new() } else { format!(".{from_url}") };
        if safe_extension(&dotted_url) { return dotted_url.to_ascii_lowercase(); }
    }
    match content_type.trim().to_ascii_lowercase().as_str() {
        "video/mp4" => ".mp4".into(), "video/webm" => ".webm".into(), "image/jpeg" => ".jpg".into(), "image/png" => ".png".into(),
        "image/webp" => ".webp".into(), "image/gif" => ".gif".into(), "image/avif" => ".avif".into(), "image/bmp" => ".bmp".into(), _ => ".download".into(),
    }
}
pub fn build_proxy_uri(raw_url: &str, original_link: Option<&str>, title: &str, item_name: &str, item_type: &str) -> String {
    let referer = resolve_referer(raw_url, original_link).unwrap_or_default();
    let raw = parse_web_url(raw_url).unwrap_or_else(|| raw_url.trim().to_string());
    let is_m3u8 = raw.to_ascii_lowercase().contains(".m3u8");
    let media_type = match item_type { "视频" => "video", "图片" => "image", "音频" => "audio", _ => "file" };
    let mut file_name = sanitize_file_name(if title.trim().is_empty() { item_name } else { title });
    if file_name.trim().is_empty() { file_name = "media".into(); }
    let endpoint = if is_m3u8 { "m3u8_download.php" } else { "media_proxy.php" };
    let query = if is_m3u8 {
        format!("url={}&referer={}&filename={}", escape_data_string(&raw), escape_data_string(&referer), escape_data_string(&file_name))
    } else {
        format!("url={}&referer={}&type={}&download=1&filename={}", escape_data_string(&raw), escape_data_string(&referer), escape_data_string(media_type), escape_data_string(&file_name))
    };
    format!("https://parse.flyinglife.cn/api/{endpoint}?{query}")
}
pub fn format_download_error(kind: &str, status: i32, allow_proxy: bool, fallback: &str) -> String {
    match kind {
        "http" => match status {
            401 | 403 => if allow_proxy { format!("服务器拒绝访问（HTTP {status}），已尝试代理仍失败。") } else { format!("服务器拒绝访问（HTTP {status}），可重新解析或切换解析源后重试。") },
            404 | 410 => format!("链接已失效（HTTP {status}），请重新解析。"),
            _ => if allow_proxy { format!("下载失败（HTTP {status}），已重试与切换代理。") } else { format!("下载失败（HTTP {status}），已自动重试。") },
        },
        "timeout" => if allow_proxy { "下载超时，已自动重试与切换代理，请稍后重试。".into() } else { "下载超时，已自动重试，请稍后重试。".into() },
        "other" => if allow_proxy { "下载失败，已自动重试并尝试代理。任务已保留，可稍后重新下载。".into() } else { "下载失败，已自动重试。任务已保留，可稍后重新下载。".into() },
        _ => fallback.to_string(),
    }
}
pub fn safe_host(url: &str) -> String {
    match parse_web_url(url) {
        Some(web) => {
            let rest = web.split("://").nth(1).unwrap_or("");
            let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
            authority.rsplit('@').next().unwrap_or(authority).split(':').next().unwrap_or("").to_string()
        }
        None => "无效地址".into(),
    }
}
