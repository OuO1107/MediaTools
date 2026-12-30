use regex::Regex;
use std::sync::LazyLock;

static NUMERIC_REFERENCE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"&#(?:[xX][0-9a-fA-F]+|[0-9]+);").expect("numeric ref pattern"));
static BREAK_TAG: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)<br\s*/?>").expect("br pattern"));
static BLOCK_CLOSE_TAG: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)</(p|div|li|h[1-6]|ul|ol)>").expect("block close pattern"));
static LIST_ITEM_TAG: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)<li[^>]*>").expect("list item pattern"));
static ANY_TAG: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"<[^>]+>").expect("tag pattern"));

pub(super) fn is_valid_xml_code_point(value: i32) -> bool {
    if matches!(value, 0x9 | 0xA | 0xD) {
        return true;
    }
    if value < 0x20 || (0x7F..=0x9F).contains(&value) {
        return false;
    }
    (0x20..=0xD7FF).contains(&value)
        || (0xE000..=0xFFFD).contains(&value)
        || (0x10000..=0x10FFFF).contains(&value)
}

pub(super) fn strip_invalid_xml_characters(text: &str) -> String {
    if text.is_empty() {
        return String::new();
    }
    let mut builder = String::with_capacity(text.len());
    for character in text.chars() {
        let code = character as i32;
        if is_valid_xml_code_point(code) {
            builder.push(character);
        }
    }
    builder
}

fn parse_csharp_int(value: &str, hex: bool) -> Option<i32> {
    if value.is_empty() {
        return None;
    }
    if hex {
        if value.len() > 8 || !value.bytes().all(|byte| byte.is_ascii_hexdigit()) {
            return None;
        }
        u32::from_str_radix(value, 16).ok().map(|parsed| parsed as i32)
    } else {
        if !value.bytes().all(|byte| byte.is_ascii_digit()) {
            return None;
        }
        value.parse::<i32>().ok()
    }
}

pub(super) fn sanitize_xml_characters(text: &str) -> String {
    if text.is_empty() {
        return String::new();
    }
    let cleaned = strip_invalid_xml_characters(text);
    NUMERIC_REFERENCE
        .replace_all(&cleaned, |captures: &regex::Captures<'_>| {
            let matched = captures.get(0).expect("whole match").as_str();
            let value = &matched[2..matched.len() - 1];
            let hex = value.starts_with('x') || value.starts_with('X');
            let digits = if hex { &value[1..] } else { value };
            match parse_csharp_int(digits, hex) {
                Some(code_point) => {
                    if is_valid_xml_code_point(code_point) {
                        matched.to_owned()
                    } else {
                        String::new()
                    }
                }
                None => matched.to_owned(),
            }
        })
        .into_owned()
}

pub(super) fn html_decode(text: &str) -> String {
    if !text.contains('&') {
        return text.to_owned();
    }
    let mut output = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(index) = rest.find('&') {
        output.push_str(&rest[..index]);
        rest = &rest[index..];
        let Some(end) = rest.find(';') else {
            output.push_str(rest);
            return output;
        };
        if end > 40 {
            output.push('&');
            rest = &rest[1..];
            continue;
        }
        let entity = &rest[1..end];
        let decoded = if let Some(number) = entity.strip_prefix("#x").or_else(|| entity.strip_prefix("#X")) {
            u32::from_str_radix(number, 16)
                .ok()
                .and_then(char::from_u32)
                .map(|character| character.to_string())
        } else if let Some(number) = entity.strip_prefix('#') {
            number
                .parse::<u32>()
                .ok()
                .and_then(char::from_u32)
                .map(|character| character.to_string())
        } else {
            match entity {
                "amp" => Some("&".to_owned()),
                "lt" => Some("<".to_owned()),
                "gt" => Some(">".to_owned()),
                "quot" => Some("\"".to_owned()),
                "apos" => Some("'".to_owned()),
                "nbsp" => Some("\u{00A0}".to_owned()),
                "copy" => Some("\u{00A9}".to_owned()),
                "reg" => Some("\u{00AE}".to_owned()),
                "trade" => Some("\u{2122}".to_owned()),
                "hellip" => Some("\u{2026}".to_owned()),
                "mdash" => Some("\u{2014}".to_owned()),
                "ndash" => Some("\u{2013}".to_owned()),
                "middot" => Some("\u{00B7}".to_owned()),
                "bull" => Some("\u{2022}".to_owned()),
                _ => None,
            }
        };
        match decoded {
            Some(value) => {
                output.push_str(&value);
                rest = &rest[end + 1..];
            }
            None => {
                output.push('&');
                rest = &rest[1..];
            }
        }
    }
    output.push_str(rest);
    output
}

pub(super) fn percent_decode(text: &str) -> String {
    if !text.contains('%') {
        return text.to_owned();
    }
    let bytes = text.as_bytes();
    let mut decoded = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        if bytes[index] == b'%' && index + 2 < bytes.len() {
            if let (Some(high), Some(low)) = (hex_value(bytes[index + 1]), hex_value(bytes[index + 2])) {
                decoded.push((high << 4) | low);
                index += 3;
                continue;
            }
        }
        decoded.push(bytes[index]);
        index += 1;
    }
    String::from_utf8_lossy(&decoded).into_owned()
}

fn hex_value(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

pub(super) fn html_to_text(html: &str) -> String {
    if html.trim().is_empty() {
        return String::new();
    }
    let text = BREAK_TAG.replace_all(html, "\n");
    let text = BLOCK_CLOSE_TAG.replace_all(&text, "\n");
    let text = LIST_ITEM_TAG.replace_all(&text, "• ");
    let text = ANY_TAG.replace_all(&text, "");
    let decoded = strip_invalid_xml_characters(&html_decode(&text));
    let normalized = decoded.replace("\r\n", "\n").replace('\r', "\n");
    normalized
        .split('\n')
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .collect::<Vec<_>>()
        .join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sanitizes_control_characters_and_invalid_numeric_refs() {
        let dirty = "a\u{1}b&#x1;c&#x7F;d&#65;e&#99999999999;f";
        let sanitized = sanitize_xml_characters(dirty);
        assert_eq!(sanitized, "abcd&#65;e&#99999999999;f");
        assert!(!sanitized.chars().any(|c| c == '\u{1}' || c == '\u{7f}'));
        assert_eq!(sanitize_xml_characters(""), "");
    }

    #[test]
    fn html_to_text_converts_breaks_lists_and_strips_controls() {
        assert_eq!(html_to_text(""), "");
        assert_eq!(html_to_text("   "), "");
        assert_eq!(
            html_to_text("<p>正式版</p><ul><li>修复 A</li></ul>"),
            "正式版\n• 修复 A"
        );
        assert_eq!(
            html_to_text("<p>line1<br/>line2</p>&amp;tail\u{1}"),
            "line1\nline2\n&tail"
        );
    }

    #[test]
    fn percent_decode_handles_utf8_and_literal_percent() {
        assert_eq!(percent_decode("MediaTools-1.2.0-win-x64.zip"), "MediaTools-1.2.0-win-x64.zip");
        assert_eq!(percent_decode("a%20b+c%2"), "a b+c%2");
        assert_eq!(percent_decode("%E4%B8%AD.zip"), "中.zip");
    }

    #[test]
    fn html_decode_handles_named_and_numeric_entities() {
        assert_eq!(html_decode("&lt;a&gt;&amp;&#65;&#x42;&quot;"), "<a>&AB\"");
        assert_eq!(html_decode("a&unknown;b"), "a&unknown;b");
    }
}
