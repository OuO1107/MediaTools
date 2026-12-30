//! 解析历史与素材展示文案、缩略图布局。

pub fn auto_targets_summary(audio: bool, video: bool, image: bool, text: bool) -> String {
    let mut names = Vec::new();
    if audio { names.push("音频"); }
    if video { names.push("视频"); }
    if image { names.push("图片"); }
    if text { names.push("文案"); }
    if names.is_empty() { "未勾选".into() } else { names.join(" · ") }
}
pub struct Layout { pub orientation: &'static str, pub label: &'static str, pub card_width: i32, pub thumb_w: i32, pub thumb_h: i32, pub title_lines: i32, pub drawer_top: bool, pub drawer_w: i32, pub drawer_h: i32 }
pub fn compute_layout(width: i32, height: i32, has_thumbnail: bool) -> Layout {
    let none = Layout { orientation: "none", label: "", card_width: 340, thumb_w: 48, thumb_h: 48, title_lines: 2, drawer_top: false, drawer_w: 48, drawer_h: 48 };
    if !has_thumbnail || width <= 0 || height <= 0 { return none; }
    let ratio = width as f64 / height as f64;
    if ratio >= 1.15 { Layout { orientation: "landscape", label: "横版", card_width: 340, thumb_w: 120, thumb_h: 96, title_lines: 2, drawer_top: false, drawer_w: 120, drawer_h: 96 } }
    else if ratio <= 0.85 { Layout { orientation: "portrait", label: "竖版", card_width: 340, thumb_w: 64, thumb_h: 96, title_lines: 2, drawer_top: false, drawer_w: 64, drawer_h: 96 } }
    else { Layout { orientation: "square", label: "方版", card_width: 340, thumb_w: 96, thumb_h: 96, title_lines: 2, drawer_top: false, drawer_w: 96, drawer_h: 96 } }
}
pub struct HistoryDisplay {
    pub media_count: String, pub summary: String, pub status: String, pub download_summary: String, pub compact_meta: String, pub primary_glyph: String,
}
pub fn history_display(created: &str, compact_time: &str, source: &str, status: &str, summary: &str, download_status: &str, text: &str, video: i32, image: i32, audio: i32, other: i32) -> HistoryDisplay {
    let media_count = format!("视频 {video} · 图片 {image} · 音频 {audio} · 其他 {other}");
    let display_summary = format!("{created} · {source} · {status} · {summary} · {media_count} · {download_status}");
    let status_display = format!("{created} · {source} · {status}");
    let download_summary = format!("{media_count} · {download_status}");
    let mut parts: Vec<String> = Vec::new();
    if !compact_time.is_empty() { parts.push(compact_time.to_string()); }
    let mut counts: Vec<String> = Vec::new();
    if video > 0 { counts.push(format!("视频 {video}")); }
    if image > 0 { counts.push(format!("图片 {image}")); }
    if audio > 0 { counts.push(format!("音频 {audio}")); }
    if other > 0 { counts.push(format!("其他 {other}")); }
    if !counts.is_empty() { parts.push(counts.join(" ")); }
    else if !text.trim().is_empty() { parts.push("文案".into()); }
    else if !source.trim().is_empty() { parts.push(source.into()); }
    let state = if !download_status.trim().is_empty() && download_status != "待下载" { download_status } else if !status.trim().is_empty() { status } else { download_status };
    if !state.trim().is_empty() { parts.push(state.into()); }
    let compact = parts.join(" · ");
    let glyph = if video > 0 { "\u{E714}" } else if image > 0 { "\u{EB9F}" } else if audio > 0 { "\u{E8D6}" } else if !text.trim().is_empty() { "\u{E8A5}" } else { "\u{E81C}" };
    HistoryDisplay { media_count, summary: display_summary, status: status_display, download_summary, compact_meta: compact, primary_glyph: glyph.to_string() }
}
pub struct MediaDisplay { pub status_display: String, pub metadata: String, pub quality_option: String, pub action_label: String }
pub fn media_display(status: i32, progress: f64, quality: &str, bitrate: &str, format: &str, size: &str) -> MediaDisplay {
    let status_display = match status {
        1 => "排队中".into(), 2 => format!("下载中 {:.0}%", progress.round()), 3 => "已暂停".into(), 4 => "已完成".into(), 5 => "下载失败".into(), 6 => "已取消".into(), _ => "待下载".into(),
    };
    let join = |vals: &[&str]| vals.iter().map(|v| v.trim()).filter(|v| !v.is_empty()).collect::<Vec<_>>().join(" · ");
    let metadata = join(&[quality, bitrate, format, size]);
    let q = if quality.trim().is_empty() { "清晰度未提供" } else { quality.trim() };
    let b = if bitrate.trim().is_empty() { "码率未提供" } else { bitrate.trim() };
    let s = if size.trim().is_empty() { "大小未提供" } else { size.trim() };
    let quality_option = format!("{q} · {b} · {s}");
    let action_label = match status { 2 => "暂停", 3 => "继续", 1 => "排队中", 4 => "重新下载", _ => "下载此项" }.to_string();
    MediaDisplay { status_display, metadata, quality_option, action_label }
}

pub fn order_paths(active: &str, candidates: &[String]) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    let mut seen: Vec<String> = Vec::new();
    for raw in std::iter::once(active.to_string()).chain(candidates.iter().cloned()) {
        if raw.trim().is_empty() { continue; }
        let key = raw.to_ascii_lowercase();
        if seen.contains(&key) { continue; }
        seen.push(key);
        out.push(raw);
    }
    out
}
pub fn auth_save_error(email: &str, password: &str, session: &str) -> Option<&'static str> {
    if email.encode_utf16().count() > 320 || password.encode_utf16().count() > 4096 || session.encode_utf16().count() > 8192 { Some("素材解析账号信息无效，请检查邮箱与密码长度。") } else { None }
}
pub fn credentials_error(email: &str, password: &str) -> Option<&'static str> {
    if email.trim().is_empty() || password.is_empty() { Some("请填写邮箱和密码。") } else { None }
}
pub fn fallback_notice(prefix: &str, target: &str, kind: &str, fell_back: bool, had_failure: bool) -> Option<String> {
    if !fell_back { return None; }
    if had_failure {
        if kind == "auth" { Some(format!("{prefix} 已自动保存至备用目录：{target}")) } else { Some(format!("{prefix} 已自动切换至备用目录：{target}")) }
    } else if kind == "auth" { Some(format!("账号已加密保存至备用目录：{target}")) } else { Some(format!("解析历史已保存至备用目录：{target}")) }
}
