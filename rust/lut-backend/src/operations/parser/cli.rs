//! parse-video 外部 CLI 错误解释与 JSON 提取。

pub fn extract_json_object(stdout: &str) -> String {
    if stdout.trim().is_empty() { return String::new(); }
    let trimmed = stdout.trim();
    match (trimmed.find('{'), trimmed.rfind('}')) {
        (Some(a), Some(b)) if b > a => trimmed[a..=b].to_string(),
        _ => trimmed.to_string(),
    }
}
pub fn format_cli_error(stderr: &str, stdout: &str, exit_code: i32) -> String {
    let parts: Vec<&str> = [stderr, stdout].into_iter().filter(|s| !s.trim().is_empty()).collect();
    let combined = parts.join("\n");
    let lower = combined.to_ascii_lowercase();
    if lower.contains("does not match a supported platform") { return "parse-video 暂不支持该平台链接，可尝试切换解析源为 flyparse。".into(); }
    if lower.contains("parse_video_douyin_cookie") || lower.contains("cookie") { return "该链接需要平台登录态校验，parse-video 匿名解析受限，可换用 App 分享短链或切换解析源为 flyparse。".into(); }
    if lower.contains("context deadline exceeded") || lower.contains("timeout") { return "parse-video 请求目标平台超时，请稍后重试。".into(); }
    let mut first_line = String::new();
    for line in combined.split('\n') {
        let line = line.trim();
        if line.is_empty() { continue; }
        let l = line.to_ascii_lowercase();
        if l.starts_with("usage:") || l.starts_with("flags:") || l.starts_with("global flags:") || line.starts_with('-') { continue; }
        first_line = line.to_string();
        break;
    }
    if first_line.to_ascii_lowercase().starts_with("error:") { first_line = first_line[6..].trim().to_string(); }
    if first_line.starts_with("解析失败:") || first_line.starts_with("解析失败：") { return first_line; }
    if first_line.trim().is_empty() { return format!("parse-video 解析失败（退出码 {exit_code}）。"); }
    let bounded: String = first_line.chars().take(180).collect();
    format!("parse-video 解析失败：{bounded}")
}
