//! 分享文本链接提取。

pub fn is_web_link(value: &str) -> bool { super::url::is_web_url(value) }

fn trailing_balance(candidate: &str, open: char, close: char) -> i32 {
    let mut balance = 0i32;
    for ch in candidate.chars() {
        if ch == open { balance += 1; } else if ch == close { balance -= 1; }
    }
    balance
}

pub fn extract_web_links(text: &str) -> Vec<String> {
    if text.trim().is_empty() { return Vec::new(); }
    let is_url_char = |c: char| c.is_ascii_alphanumeric() || "-._~:/?#[]@!$&'()*+,;=%".contains(c);
    let lower = text.to_ascii_lowercase();
    let mut out: Vec<String> = Vec::new();
    let boundaries: Vec<usize> = text.char_indices().map(|(i, _)| i).collect();
    let mut bi = 0usize;
    while bi < boundaries.len() {
        let i = boundaries[bi];
        let start = if lower[i..].starts_with("https://") { Some(i) } else if lower[i..].starts_with("http://") { Some(i) } else { None };
        let Some(start) = start else { bi += 1; continue; };
        let mut end = start;
        for (off, ch) in text[start..].char_indices() {
            if is_url_char(ch) { end = start + off + ch.len_utf8(); } else { break; }
        }
        let mut candidate = &text[start..end];
        loop {
            let before = candidate;
            candidate = candidate.trim_end_matches(['.', ',', ';', ':', '!', '?', '"', '\'', '>', '<']);
            if candidate.ends_with(')') && trailing_balance(candidate, '(', ')') < 0 { candidate = &candidate[..candidate.len() - 1]; continue; }
            if candidate.ends_with(']') && trailing_balance(candidate, '[', ']') < 0 { candidate = &candidate[..candidate.len() - 1]; continue; }
            if candidate == before { break; }
        }
        if is_web_link(candidate) && !out.iter().any(|v| v == candidate) {
            out.push(candidate.to_string());
        }
        while bi < boundaries.len() && boundaries[bi] < end.max(start + 1) { bi += 1; }
    }
    out
}
