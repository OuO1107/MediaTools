//! 轻量 URL 规则，与 C# Uri.AbsoluteUri 在本模块使用范围内保持一致。

pub fn parse_web_url(value: &str) -> Option<String> {
    let trimmed = value.trim();
    let lower = trimmed.to_ascii_lowercase();
    let scheme = if lower.starts_with("https://") { "https" } else if lower.starts_with("http://") { "http" } else { return None; };
    let rest = &trimmed[scheme.len() + 3..];
    let mut split = rest.len();
    for (i, ch) in rest.char_indices() {
        if ch == '/' || ch == '?' || ch == '#' {
            split = i;
            break;
        }
    }
    let authority = &rest[..split];
    let tail = &rest[split..];
    if authority.is_empty() || authority.contains(' ') { return None; }
    let mut userinfo = String::new();
    let mut hostport = authority;
    if let Some(at) = authority.rfind('@') {
        userinfo = format!("{}@", &authority[..at]);
        hostport = &authority[at + 1..];
    }
    let (host, port) = if hostport.starts_with('[') {
        match hostport.find(']') {
            Some(end) => (hostport[..=end].to_ascii_lowercase(), hostport.get(end + 1..).and_then(|p| p.strip_prefix(':')).unwrap_or("").to_string()),
            None => return None,
        }
    } else {
        let mut it = hostport.rsplitn(2, ':');
        let second = it.next().unwrap_or("");
        let first = it.next();
        match first {
            Some(h) => (h.to_ascii_lowercase(), second.to_string()),
            None => (hostport.to_ascii_lowercase(), String::new()),
        }
    };
    if host.is_empty() || host.contains(' ') { return None; }
    if !port.is_empty() && !port.chars().all(|c| c.is_ascii_digit()) { return None; }
    let port_part = if port.is_empty() || (scheme == "http" && port == "80") || (scheme == "https" && port == "443") { String::new() } else { format!(":{port}") };
    let mut path = tail.to_string();
    if path.is_empty() || path.starts_with('?') || path.starts_with('#') { path.insert(0, '/'); }
    Some(format!("{scheme}://{userinfo}{host}{port_part}{path}"))
}

pub fn absolute_uri(value: &str) -> Option<String> {
    let trimmed = value.trim();
    if let Some(web) = parse_web_url(trimmed) { return Some(web); }
    let colon = trimmed.find(':')?;
    if colon == 0 { return None; }
    let scheme = &trimmed[..colon];
    if !scheme.chars().next().map(|c| c.is_ascii_alphabetic()).unwrap_or(false) { return None; }
    if !scheme.chars().all(|c| c.is_ascii_alphanumeric() || c == '+' || c == '-' || c == '.') { return None; }
    if trimmed[colon + 1..].starts_with("//") {
        let rest = &trimmed[colon + 3..];
        let split = rest.find(|c| c == '/' || c == '?' || c == '#').unwrap_or(rest.len());
        return Some(format!("{}://{}{}", scheme.to_ascii_lowercase(), rest[..split].to_ascii_lowercase(), &rest[split..]));
    }
    Some(trimmed.to_string())
}

pub fn normalize_url_key(value: &str) -> String {
    let trimmed = value.trim();
    absolute_uri(trimmed).unwrap_or_else(|| trimmed.to_string())
}

pub fn url_path(value: &str) -> String {
    if let Some(rest) = value.strip_prefix("http://").or_else(|| value.strip_prefix("https://")) {
        let after = rest.find('/').map(|i| &rest[i..]).unwrap_or("/");
        return after.split(['?', '#']).next().unwrap_or("/").to_string();
    }
    if let Some(rest) = value.strip_prefix("file://") {
        return rest.split(['?', '#']).next().unwrap_or("").to_string();
    }
    value.split(['?', '#']).next().unwrap_or(value).to_string()
}

pub fn extension_of_path(path: &str) -> String {
    let last = path.rsplit('/').next().unwrap_or(path);
    match last.rfind('.') {
        Some(i) if i + 1 < last.len() => last[i + 1..].to_string(),
        _ => String::new(),
    }
}

pub fn url_extension(value: &str) -> String {
    let path = url_path(value);
    let ext = extension_of_path(&path).trim_start_matches('.').to_ascii_lowercase();
    if ext.is_empty() || ext.len() > 8 { String::new() } else { ext }
}

pub fn is_web_url(value: &str) -> bool { parse_web_url(value).is_some() }

pub fn unescape_segment(segment: &str) -> String {
    let bytes = segment.as_bytes();
    let mut out = Vec::new();
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let Ok(byte) = u8::from_str_radix(&segment[i + 1..i + 3], 16) {
                out.push(byte); i += 3; continue;
            }
        }
        out.push(bytes[i]); i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}
