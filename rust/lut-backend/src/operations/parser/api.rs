//! 解析服务响应信封、瞬时重试分类与用户可读错误。

pub struct Envelope { pub success: bool, pub invalid_session: bool, pub message: String, pub data_json: Option<String> }
pub fn read_envelope(status: i32, http_success: bool, body: &str) -> Envelope {
    let Ok(root) = super::ordered_json::parse(body) else {
        return Envelope { success: false, invalid_session: status == 401 || status == 403, message: if http_success { "网站返回的数据格式无效。".into() } else { format!("网站请求失败（HTTP {status}）。") }, data_json: None };
    };
    let code = root.get("code").and_then(|v| v.string_value()).and_then(|s| s.trim().parse::<i32>().ok());
    let message = root.get("message").and_then(|v| v.string_value()).unwrap_or_default();
    let data_json = root.get("data").map(|v| v.to_json_text());
    let lower_msg = message.to_ascii_lowercase();
    let msg_session = ["登录", "登入", "设备", "login", "device"].iter().any(|k| message.contains(k) || lower_msg.contains(&k.to_ascii_lowercase()));
    Envelope {
        success: http_success && matches!(code, Some(0) | Some(200)),
        invalid_session: status == 401 || status == 403 || matches!(code, Some(401) | Some(403)) || msg_session,
        message, data_json,
    }
}
pub fn is_transient_envelope(status: i32, message: &str) -> bool {
    if matches!(status, 408 | 429 | 502 | 503 | 504) { return true; }
    let lower = message.to_ascii_lowercase();
    let keys = ["timed out", "timeout", "0 bytes received", "连接失败", "连接超时", "网络", "繁忙", "稍后再试", "稍后重试"];
    keys.iter().any(|k| lower.contains(&k.to_ascii_lowercase()))
}
pub fn format_human_error(raw: &str, status: i32) -> String {
    let msg = raw.trim();
    let lower = msg.to_ascii_lowercase();
    if lower.contains("timed out") || lower.contains("0 bytes received") || msg.contains("连接超时") { return "解析服务连接超时（已自动重试），请稍后再试或确认链接是否有效。".into(); }
    if msg.contains("连接失败") { return "解析服务暂时连不上目标平台，已自动重试，请稍后再试。".into(); }
    if matches!(status, 502 | 503 | 504) { return format!("解析服务暂时不可用（HTTP {status}），请稍后重试。"); }
    if status == 429 { return "请求过于频繁，请稍等几秒再解析。".into(); }
    if msg.is_empty() { return if status == 0 || status == 200 { "解析失败，服务未返回具体原因。".into() } else { format!("解析请求失败（HTTP {status}）。") }; }
    if msg.starts_with("解析失败") { msg.to_string() } else { format!("解析失败：{msg}") }
}
