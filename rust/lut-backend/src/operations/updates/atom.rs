use super::text::{html_to_text, percent_decode, sanitize_xml_characters};
use super::version::{self, ParsedVersion};
use quick_xml::events::{BytesRef, BytesStart, BytesText, Event};
use quick_xml::name::{Namespace, ResolveResult};
use quick_xml::NsReader;
use regex::Regex;
use std::sync::LazyLock;

const ATOM_NAMESPACE: &[u8] = b"http://www.w3.org/2005/Atom";
const MAX_ATOM_CHARACTERS: usize = 2 * 1024 * 1024;
const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;
const MAX_DATETIME_TICKS: i64 = 3_155_378_975_999_999_999;

static TAG_LINK_PATTERN: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"/releases/tag/([^/?#]+)").expect("tag link pattern"));

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct AtomCandidate {
    pub tag: String,
    pub version: ParsedVersion,
    pub updated_at_ticks: i64,
    pub notes: String,
}

struct LinkAttributes {
    rel: Option<String>,
    href: Option<String>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum CaptureKind {
    Updated,
    Content,
}

struct EntryBuilder {
    link_decided: bool,
    href: Option<String>,
    updated_seen: bool,
    updated_value: Option<String>,
    updated_active: Option<String>,
    content_seen: bool,
    content_value: Option<String>,
    content_active: Option<String>,
}

impl EntryBuilder {
    fn new() -> Self {
        Self {
            link_decided: false,
            href: None,
            updated_seen: false,
            updated_value: None,
            updated_active: None,
            content_seen: false,
            content_value: None,
            content_active: None,
        }
    }

    fn finish_capture(&mut self, kind: CaptureKind) {
        match kind {
            CaptureKind::Updated => {
                if let Some(buffer) = self.updated_active.take() {
                    self.updated_value = Some(buffer);
                }
            }
            CaptureKind::Content => {
                if let Some(buffer) = self.content_active.take() {
                    self.content_value = Some(buffer);
                }
            }
        }
    }

    fn active_buffer_mut(&mut self, kind: Option<CaptureKind>) -> Option<&mut String> {
        match kind {
            Some(CaptureKind::Updated) => self.updated_active.as_mut(),
            Some(CaptureKind::Content) => self.content_active.as_mut(),
            None => None,
        }
    }
}

fn decode_error(error: impl std::fmt::Display) -> String {
    format!("ATOM 发布源解析失败：{error}")
}

fn append_reference(reference: &BytesRef, output: &mut String) -> Result<(), String> {
    let name = reference.decode().map_err(decode_error)?;
    if let Some(character) = reference.resolve_char_ref().map_err(decode_error)? {
        output.push(character);
        return Ok(());
    }
    if let Some(resolved) = quick_xml::escape::resolve_xml_entity(&name) {
        output.push_str(resolved);
        return Ok(());
    }
    Err(format!("ATOM 发布源解析失败：未知实体引用 &{name};"))
}

fn append_text(text: &BytesText, output: &mut String) -> Result<(), String> {
    let decoded = text.decode().map_err(decode_error)?;
    let unescaped = quick_xml::escape::unescape(&decoded).map_err(decode_error)?;
    output.push_str(&unescaped);
    Ok(())
}

fn unqualified_attribute(start: &BytesStart<'_>, wanted: &str) -> Result<Option<String>, String> {
    for attribute in start.attributes() {
        let attribute = attribute.map_err(decode_error)?;
        if attribute.key.as_ref() == wanted.as_bytes() {
            let value = attribute.unescape_value().map_err(decode_error)?;
            return Ok(Some(value.into_owned()));
        }
    }
    Ok(None)
}

fn link_attributes(start: &BytesStart<'_>) -> Result<LinkAttributes, String> {
    Ok(LinkAttributes {
        rel: unqualified_attribute(start, "rel")?,
        href: unqualified_attribute(start, "href")?,
    })
}

fn resolve_namespace(result: &ResolveResult<'_>) -> Option<Vec<u8>> {
    match result {
        ResolveResult::Bound(Namespace(namespace)) => Some(namespace.to_vec()),
        _ => None,
    }
}

struct AtomParser {
    stack: Vec<(Option<Vec<u8>>, Vec<u8>)>,
    root_namespace: Option<Vec<u8>>,
    entry_depth: Option<usize>,
    capture_depth: Option<usize>,
    capture_kind: Option<CaptureKind>,
    entries: Vec<EntryBuilder>,
}

impl AtomParser {
    fn new() -> Self {
        Self {
            stack: Vec::new(),
            root_namespace: None,
            entry_depth: None,
            capture_depth: None,
            capture_kind: None,
            entries: Vec::new(),
        }
    }

    fn on_start(&mut self, start: &BytesStart<'_>, resolved: &ResolveResult<'_>) -> Result<(), String> {
        let namespace = resolve_namespace(resolved);
        let local = start.local_name().as_ref().to_vec();
        self.stack.push((namespace.clone(), local));
        let depth = self.stack.len();
        if depth == 1 {
            self.root_namespace = namespace;
            return Ok(());
        }
        let is_atom = self.stack.last().and_then(|(ns, _)| ns.as_deref()) == Some(ATOM_NAMESPACE);
        let local = self.stack.last().expect("pushed").1.clone();
        if depth == 2
            && self.entry_depth.is_none()
            && is_atom
            && local == b"entry"
            && self.root_namespace.as_deref() == Some(ATOM_NAMESPACE)
        {
            self.entry_depth = Some(depth);
            self.entries.push(EntryBuilder::new());
            return Ok(());
        }
        let Some(entry_level) = self.entry_depth else {
            return Ok(());
        };
        if depth != entry_level + 1 {
            return Ok(());
        }
        let Some(entry) = self.entries.last_mut() else {
            return Ok(());
        };
        if is_atom && local == b"link" {
            if !entry.link_decided {
                let attributes = link_attributes(start)?;
                let alternate = attributes
                    .rel
                    .as_deref()
                    .is_some_and(|rel| rel.eq_ignore_ascii_case("alternate"));
                if alternate {
                    entry.link_decided = true;
                    entry.href = attributes.href;
                }
            }
        } else if is_atom && local == b"updated" {
            if !entry.updated_seen {
                entry.updated_seen = true;
                entry.updated_active = Some(String::new());
                self.capture_depth = Some(depth);
                self.capture_kind = Some(CaptureKind::Updated);
            }
        } else if is_atom && local == b"content" && !entry.content_seen {
            entry.content_seen = true;
            entry.content_active = Some(String::new());
            self.capture_depth = Some(depth);
            self.capture_kind = Some(CaptureKind::Content);
        }
        Ok(())
    }

    fn on_end(&mut self) {
        let ended_depth = self.stack.len();
        self.stack.pop();
        if self.capture_depth == Some(ended_depth) {
            let kind = self.capture_kind.take();
            self.capture_depth = None;
            if let (Some(kind), Some(entry)) = (kind, self.entries.last_mut()) {
                entry.finish_capture(kind);
            }
        }
        if self.entry_depth == Some(ended_depth) {
            self.entry_depth = None;
            self.capture_depth = None;
            self.capture_kind = None;
        }
    }

    fn append_reference(&mut self, reference: &BytesRef) -> Result<(), String> {
        let Some(kind) = self.capture_kind else {
            return Ok(());
        };
        let Some(entry) = self.entries.last_mut() else {
            return Ok(());
        };
        if let Some(buffer) = entry.active_buffer_mut(Some(kind)) {
            append_reference(reference, buffer)?;
        }
        Ok(())
    }

    fn append_text(&mut self, text: &BytesText) -> Result<(), String> {
        let Some(kind) = self.capture_kind else {
            return Ok(());
        };
        if self.entry_depth.is_none() || self.stack.len() < self.entry_depth.unwrap_or(0) {
            return Ok(());
        }
        let Some(entry) = self.entries.last_mut() else {
            return Ok(());
        };
        if let Some(buffer) = entry.active_buffer_mut(Some(kind)) {
            append_text(text, buffer)?;
        }
        Ok(())
    }

    fn append_cdata(&mut self, data: &quick_xml::events::BytesCData) -> Result<(), String> {
        let Some(kind) = self.capture_kind else {
            return Ok(());
        };
        let Some(entry) = self.entries.last_mut() else {
            return Ok(());
        };
        if let Some(buffer) = entry.active_buffer_mut(Some(kind)) {
            let decoded = data.decode().map_err(decode_error)?;
            buffer.push_str(&decoded);
        }
        Ok(())
    }
}

pub(super) fn parse_atom(xml: &str, current: &ParsedVersion) -> Result<Vec<AtomCandidate>, String> {
    let sanitized = sanitize_xml_characters(xml);
    if sanitized.encode_utf16().count() > MAX_ATOM_CHARACTERS {
        return Err("ATOM 发布源超出大小限制。".to_owned());
    }
    let mut reader = NsReader::from_str(&sanitized);
    let mut state = AtomParser::new();
    loop {
        let (resolved, event) = reader.read_resolved_event().map_err(decode_error)?;
        match event {
            Event::Start(start) => state.on_start(&start, &resolved)?,
            Event::Empty(start) => {
                state.on_start(&start, &resolved)?;
                state.on_end();
            }
            Event::End(_) => state.on_end(),
            Event::Text(text) => state.append_text(&text)?,
            Event::CData(data) => state.append_cdata(&data)?,
            Event::GeneralRef(reference) => state.append_reference(&reference)?,
            Event::DocType(_) => {
                return Err("ATOM 发布源包含 DTD，已拒绝解析。".to_owned());
            }
            Event::Eof => break,
            Event::Decl(_) | Event::PI(_) | Event::Comment(_) => {}
        }
    }
    if !state.stack.is_empty() {
        return Err("ATOM 发布源解析失败：文档未完整闭合。".to_owned());
    }

    let mut candidates = Vec::new();
    for builder in state.entries {
        if let Some(candidate) = build_candidate(builder)? {
            if version::compare(&candidate.version, Some(current)) > 0 {
                candidates.push(candidate);
            }
        }
    }
    candidates.sort_by(|left, right| {
        version::compare(&right.version, Some(&left.version))
            .cmp(&0)
            .then_with(|| right.updated_at_ticks.cmp(&left.updated_at_ticks))
    });
    Ok(candidates)
}

fn build_candidate(builder: EntryBuilder) -> Result<Option<AtomCandidate>, String> {
    let href = builder.href.unwrap_or_default();
    let Some(tag_match) = TAG_LINK_PATTERN.captures(&href) else {
        return Ok(None);
    };
    let tag = percent_decode(tag_match.get(1).expect("tag group").as_str());
    if !tag.starts_with('v') {
        return Ok(None);
    }
    let Some(version) = version::parse(Some(&tag)) else {
        return Ok(None);
    };
    let updated_at_ticks = builder
        .updated_value
        .as_deref()
        .and_then(parse_datetime_ticks)
        .unwrap_or(0);
    let notes = html_to_text(builder.content_value.as_deref().unwrap_or(""));
    Ok(Some(AtomCandidate {
        tag,
        version,
        updated_at_ticks,
        notes,
    }))
}

fn to_ticks_from_seconds(seconds: i64, fraction_ticks: i64) -> Option<i64> {
    seconds
        .checked_mul(10_000_000)?
        .checked_add(fraction_ticks)?
        .checked_add(UNIX_EPOCH_TICKS)
        .filter(|ticks| (0..=MAX_DATETIME_TICKS).contains(ticks))
}

fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let year = year - i64::from(month <= 2);
    let era = if year >= 0 { year } else { year - 399 } / 400;
    let year_of_era = year - era * 400;
    let month_prime = month + if month > 2 { -3 } else { 9 };
    let day_of_year = (153 * month_prime + 2) / 5 + day - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}

fn is_leap_year(year: i64) -> bool {
    (year % 4 == 0 && year % 100 != 0) || year % 400 == 0
}

fn days_in_month(year: i64, month: i64) -> i64 {
    match month {
        1 | 3 | 5 | 7 | 8 | 10 | 12 => 31,
        4 | 6 | 9 | 11 => 30,
        2 if is_leap_year(year) => 29,
        2 => 28,
        _ => 0,
    }
}

fn parse_digits(bytes: &[u8], start: usize, length: usize) -> Option<i64> {
    if start + length > bytes.len() {
        return None;
    }
    let slice = &bytes[start..start + length];
    if !slice.iter().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    std::str::from_utf8(slice).ok()?.parse::<i64>().ok()
}

fn parse_datetime_ticks(text: &str) -> Option<i64> {
    let bytes = text.trim().as_bytes();
    if bytes.len() < 10 {
        return None;
    }
    let year = parse_digits(bytes, 0, 4)?;
    if bytes[4] != b'-' {
        return None;
    }
    let month = parse_digits(bytes, 5, 2)?;
    if bytes[7] != b'-' {
        return None;
    }
    let day = parse_digits(bytes, 8, 2)?;
    if !(1..=9999).contains(&year)
        || !(1..=12).contains(&month)
        || day < 1
        || day > days_in_month(year, month)
    {
        return None;
    }
    let mut index = 10;
    let mut hour = 0_i64;
    let mut minute = 0_i64;
    let mut second = 0_i64;
    let mut fraction_ticks = 0_i64;
    if index < bytes.len() && matches!(bytes[index], b'T' | b't' | b' ') {
        index += 1;
        hour = parse_digits(bytes, index, 2)?;
        index += 2;
        if bytes.get(index) != Some(&b':') {
            return None;
        }
        index += 1;
        minute = parse_digits(bytes, index, 2)?;
        index += 2;
        if bytes.get(index) == Some(&b':') {
            index += 1;
            second = parse_digits(bytes, index, 2)?;
            index += 2;
            if bytes.get(index) == Some(&b'.') {
                index += 1;
                let digit_start = index;
                while bytes.get(index).is_some_and(u8::is_ascii_digit) {
                    index += 1;
                }
                let digit_count = index - digit_start;
                if digit_count == 0 {
                    return None;
                }
                let mut scaled = 0_i64;
                for position in 0..7 {
                    scaled *= 10;
                    if position < digit_count {
                        scaled += i64::from(bytes[digit_start + position] - b'0');
                    }
                }
                fraction_ticks = scaled;
            }
        }
        if hour > 23 || minute > 59 || second > 59 {
            return None;
        }
    }
    let mut offset_seconds = 0_i64;
    if index < bytes.len() {
        match bytes[index] {
            b'Z' | b'z' => {
                index += 1;
            }
            sign @ (b'+' | b'-') => {
                index += 1;
                let offset_hour = parse_digits(bytes, index, 2)?;
                index += 2;
                let offset_minute = if bytes.get(index) == Some(&b':') {
                    index += 1;
                    let value = parse_digits(bytes, index, 2)?;
                    index += 2;
                    value
                } else if bytes.get(index).is_some_and(u8::is_ascii_digit) {
                    let value = parse_digits(bytes, index, 2)?;
                    index += 2;
                    value
                } else {
                    0
                };
                if offset_hour > 14
                    || offset_minute > 59
                    || (offset_hour == 14 && offset_minute != 0)
                {
                    return None;
                }
                let magnitude = offset_hour * 3600 + offset_minute * 60;
                offset_seconds = if sign == b'+' { magnitude } else { -magnitude };
            }
            _ => return None,
        }
    }
    if index != bytes.len() {
        return None;
    }
    let days = days_from_civil(year, month, day);
    let seconds = days * 86_400 + hour * 3600 + minute * 60 + second - offset_seconds;
    to_ticks_from_seconds(seconds, fraction_ticks)
}

#[cfg(test)]
mod tests {
    use super::*;

    const SAMPLE: &str = r#"<?xml version="1.0" encoding="UTF-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <entry><updated>2026-12-20T00:00:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v0.9.0-test.1"/><content type="html">&lt;p&gt;旧预发布&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-20T01:00:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v0.9.1"/><content type="html">&lt;p&gt;旧正式版&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-21T10:00:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/mpv-libmpv-20261221"/><content type="html">&lt;p&gt;libmpv 依赖包&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-21T10:01:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/app-v1.0.82"/><content type="html">&lt;p&gt;旧 tag 命名&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-21T10:02:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v1.2.0"/><content type="html">&lt;p&gt;正式版&lt;/p&gt;&lt;ul&gt;&lt;li&gt;修复 A&lt;/li&gt;&lt;/ul&gt;</content></entry>
  <entry><updated>2026-12-21T10:03:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v1.3.0-rc.1"/><content type="html">&lt;p&gt;支线尝鲜&lt;/p&gt;</content></entry>
</feed>"#;

    fn current() -> ParsedVersion {
        version::parse(Some("1.0.0")).expect("current")
    }

    #[test]
    fn parses_filters_and_sorts_atom_candidates() {
        let candidates = parse_atom(SAMPLE, &current()).expect("parse");
        let tags: Vec<_> = candidates.iter().map(|c| c.tag.as_str()).collect();
        assert_eq!(tags, vec!["v1.3.0-rc.1", "v1.2.0"]);
        assert_eq!(candidates[1].notes, "正式版\n• 修复 A");
        assert_eq!(
            candidates[1].updated_at_ticks,
            parse_datetime_ticks("2026-12-21T10:02:00Z").expect("date")
        );
    }

    #[test]
    fn sanitizes_dirty_atom_control_characters() {
        let dirty = SAMPLE
            .replace("<entry>", "<entry><title>控制字符\u{1}&#x1;</title>")
            .replace("&lt;li&gt;修复 A", "&lt;li&gt;修复 A\u{1}&#x7F;");
        let candidates = parse_atom(&dirty, &current()).expect("dirty parse");
        let stable = candidates
            .iter()
            .find(|c| c.tag == "v1.2.0")
            .expect("stable");
        assert_eq!(stable.notes, "正式版\n• 修复 A");
        assert!(!stable
            .notes
            .chars()
            .any(|c| c.is_control() && c != '\n' && c != '\r' && c != '\t'));
    }

    #[test]
    fn rejects_doctype_and_malformed_xml() {
        let doctype = "<!DOCTYPE feed [<!ENTITY x \"y\">]><feed xmlns=\"http://www.w3.org/2005/Atom\"/>";
        assert!(parse_atom(doctype, &current()).unwrap_err().contains("DTD"));
        assert!(parse_atom("<feed><entry></feed>", &current()).is_err());
    }

    #[test]
    fn only_takes_first_alternate_link_and_first_content() {
        let xml = r#"<feed xmlns="http://www.w3.org/2005/Atom"><entry>
          <link rel="alternate"/>
          <link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v9.9.9"/>
          <updated>not-a-date</updated>
          <content>first</content><content>second</content>
        </entry></feed>"#;
        let candidates = parse_atom(xml, &current()).expect("parse");
        assert!(candidates.is_empty());
        let xml2 = r#"<feed xmlns="http://www.w3.org/2005/Atom"><entry>
          <content>first &amp; only</content><content>second</content>
          <updated>not-a-date</updated>
          <link href="/OuO1107/MediaTools/releases/tag/v9.9.9" rel="ALTERNATE" extra="1"/>
        </entry></feed>"#;
        let candidates = parse_atom(xml2, &current()).expect("parse");
        assert_eq!(candidates.len(), 1);
        assert_eq!(candidates[0].notes, "first & only");
        assert_eq!(candidates[0].updated_at_ticks, 0);
    }

    #[test]
    fn parses_datetime_variants_and_rejects_invalid() {
        let epoch = parse_datetime_ticks("2026-12-20T00:00:00Z").expect("date");
        assert_eq!(parse_datetime_ticks("2026-12-20T08:00:00+08:00"), Some(epoch));
        assert_eq!(
            parse_datetime_ticks("2026-12-20T00:00:00.1234567Z"),
            Some(epoch + 1_234_567)
        );
        assert_eq!(parse_datetime_ticks("0001-01-01T00:00:00Z"), Some(0));
        assert_eq!(parse_datetime_ticks("bad"), None);
        assert_eq!(parse_datetime_ticks("2026-02-30T00:00:00Z"), None);
        assert_eq!(parse_datetime_ticks("2026-12-20T25:00:00Z"), None);
        assert_eq!(parse_datetime_ticks("2026-12-20T00:00:00+15:00"), None);
    }
}
