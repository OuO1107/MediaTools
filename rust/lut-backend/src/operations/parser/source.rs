//! 解析源选择与微信视频号识别。

pub const PARSE_VIDEO: &str = "parse-video";
pub const FLYPARSE: &str = "flyparse";

pub fn normalize(raw: &str) -> String {
    if raw.trim().eq_ignore_ascii_case(FLYPARSE) { FLYPARSE.to_string() } else { PARSE_VIDEO.to_string() }
}

pub fn is_wechat_channels_url(raw: &str) -> bool {
    if raw.trim().is_empty() { return false; }
    let Some(uri) = super::url::parse_web_url(raw) else { return false; };
    let rest = uri.split("://").nth(1).unwrap_or("");
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    let host = authority.rsplit('@').next().unwrap_or(authority).split(':').next().unwrap_or("").to_ascii_lowercase();
    const EXACT: [&str; 4] = ["channels.weixin.qq.com", "finder.video.qq.com", "weixin.qq.com", "wechat.com"];
    EXACT.iter().any(|base| host == *base || host.ends_with(&format!(".{base}")))
}
