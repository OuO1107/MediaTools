//! Latest-version parsing for Atom feeds, NuGet registration, and GitHub
//! release pages.

use super::model::{deserialize, serialize, OperationOutcome, ToolDefinition};
use crate::{Cancellation, ProcessingError};
use quick_xml::events::{BytesRef, BytesStart, BytesText, Event};
use quick_xml::name::{Namespace, ResolveResult};
use quick_xml::NsReader;
use serde::{Deserialize, Serialize};
use serde_json::Value;

const ATOM_NAMESPACE: &[u8] = b"http://www.w3.org/2005/Atom";

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct LatestRequest {
    tool: Option<ToolDefinition>,
    text: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LatestResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    version: Option<String>,
}

fn error(code: &str, message: impl Into<String>) -> LatestResponse {
    LatestResponse { outcome: OperationOutcome::error(code, message), version: None }
}

fn success(version: String) -> LatestResponse {
    LatestResponse { outcome: OperationOutcome::ok(), version: Some(version) }
}

fn version_parse(text: &str) -> bool {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return false;
    }
    let parts: Vec<&str> = trimmed.split('.').collect();
    if !(2..=4).contains(&parts.len()) {
        return false;
    }
    parts.iter().all(|part| {
        let part = part.trim();
        !part.is_empty()
            && part
                .parse::<i32>()
                .map(|value| value >= 0)
                .unwrap_or(false)
    })
}

fn resolve_namespace(result: &ResolveResult<'_>) -> Option<Vec<u8>> {
    match result {
        ResolveResult::Bound(Namespace(namespace)) => Some(namespace.to_vec()),
        _ => None,
    }
}

struct AtomTitleParser {
    stack: Vec<(Option<Vec<u8>>, Vec<u8>)>,
    entry_depth: Option<usize>,
    capture_depth: Option<usize>,
    title: Option<String>,
    captured: bool,
}

impl AtomTitleParser {
    fn new() -> Self {
        Self {
            stack: Vec::new(),
            entry_depth: None,
            capture_depth: None,
            title: None,
            captured: false,
        }
    }

    fn on_start(&mut self, start: &BytesStart<'_>, resolved: &ResolveResult<'_>) -> Result<(), String> {
        let namespace = resolve_namespace(resolved);
        let local = start.local_name().as_ref().to_vec();
        self.stack.push((namespace, local));
        let depth = self.stack.len();
        let is_atom = self.stack.last().and_then(|(ns, _)| ns.as_deref()) == Some(ATOM_NAMESPACE);
        let local = self.stack.last().expect("pushed").1.clone();
        if depth == 2 && is_atom && local == b"entry" && self.entry_depth.is_none() {
            self.entry_depth = Some(depth);
            return Ok(());
        }
        if depth == 3
            && self.entry_depth == Some(2)
            && is_atom
            && local == b"title"
            && !self.captured
        {
            self.captured = true;
            self.capture_depth = Some(depth);
            self.title = Some(String::new());
        }
        Ok(())
    }

    fn on_end(&mut self) {
        let ended_depth = self.stack.len();
        self.stack.pop();
        if self.capture_depth == Some(ended_depth) {
            self.capture_depth = None;
        }
        if self.entry_depth == Some(ended_depth) {
            self.entry_depth = None;
            self.capture_depth = None;
        }
    }

    fn append_text(&mut self, text: &BytesText<'_>) -> Result<(), String> {
        if self.capture_depth.is_none() {
            return Ok(());
        }
        let decoded = text.decode().map_err(|error| error.to_string())?;
        let unescaped = quick_xml::escape::unescape(&decoded).map_err(|error| error.to_string())?;
        if let Some(title) = self.title.as_mut() {
            title.push_str(&unescaped);
        }
        Ok(())
    }

    fn append_cdata(&mut self, data: &quick_xml::events::BytesCData<'_>) -> Result<(), String> {
        if self.capture_depth.is_none() {
            return Ok(());
        }
        let decoded = data.decode().map_err(|error| error.to_string())?;
        if let Some(title) = self.title.as_mut() {
            title.push_str(&decoded);
        }
        Ok(())
    }

    fn append_reference(&mut self, reference: &BytesRef<'_>) -> Result<(), String> {
        if self.capture_depth.is_none() {
            return Ok(());
        }
        let name = reference.decode().map_err(|error| error.to_string())?;
        let resolved = if let Some(character) = reference.resolve_char_ref().map_err(|error| error.to_string())? {
            Some(character.to_string())
        } else {
            quick_xml::escape::resolve_xml_entity(&name).map(str::to_owned)
        };
        let Some(resolved) = resolved else {
            return Err(format!("未知实体引用 &{name};"));
        };
        if let Some(title) = self.title.as_mut() {
            title.push_str(&resolved);
        }
        Ok(())
    }
}

fn parse_atom_title(xml: &str) -> Result<Option<String>, String> {
    let mut reader = NsReader::from_str(xml);
    let mut parser = AtomTitleParser::new();
    loop {
        let (resolved, event) = reader.read_resolved_event().map_err(|error| error.to_string())?;
        match event {
            Event::Start(start) => parser.on_start(&start, &resolved)?,
            Event::Empty(start) => {
                parser.on_start(&start, &resolved)?;
                parser.on_end();
            }
            Event::End(_) => parser.on_end(),
            Event::Text(text) => parser.append_text(&text)?,
            Event::CData(data) => parser.append_cdata(&data)?,
            Event::GeneralRef(reference) => parser.append_reference(&reference)?,
            Event::DocType(_) => return Err("Atom 订阅包含 DTD。".to_owned()),
            Event::Eof => break,
            Event::Decl(_) | Event::PI(_) | Event::Comment(_) => {}
        }
    }
    if !parser.stack.is_empty() {
        return Err("文档未完整闭合。".to_owned());
    }
    Ok(parser.title)
}

fn parse_latest(request: LatestRequest) -> LatestResponse {
    let Some(tool) = request.tool else {
        return error("keyNotFound", "工具清单中没有该工具。");
    };
    let text = request.text.unwrap_or_default();
    let url = tool.latest_version_url;
    if url.to_lowercase().ends_with(".atom") {
        let title = match parse_atom_title(&text) {
            Ok(title) => title,
            Err(message) => return error("xml", message),
        };
        let title = title.map(|value| value.trim().to_owned()).unwrap_or_default();
        if title.is_empty() {
            return error("invalidData", "Atom 订阅未返回可读的最新版本条目。");
        }
        return success(title);
    }
    let root: Value = match serde_json::from_str(&text) {
        Ok(value) => value,
        Err(problem) => return error("json", problem.to_string()),
    };
    let Some(object) = root.as_object() else {
        return error("invalidOperation", "最新版本响应不是 JSON 对象。");
    };
    if url.to_lowercase().contains("api.nuget.org") {
        let Some(versions) = object.get("versions") else {
            return error("keyNotFound", "The given key 'versions' was not present in the dictionary.");
        };
        let Some(items) = versions.as_array() else {
            return error("invalidOperation", "versions 属性不是数组。");
        };
        for item in items.iter().rev() {
            if item.is_null() {
                continue;
            }
            let Some(candidate) = item.as_str() else {
                return error("invalidOperation", "versions 数组包含非字符串元素。");
            };
            if version_parse(candidate) {
                return success(candidate.to_owned());
            }
        }
        return error("invalidData", "NuGet 没有返回可读的稳定版本号。");
    }
    let Some(tag_value) = object.get("tag_name") else {
        return error("keyNotFound", "The given key 'tag_name' was not present in the dictionary.");
    };
    let mut tag = if tag_value.is_null() {
        String::new()
    } else {
        match tag_value.as_str() {
            Some(text) => text.to_owned(),
            None => return error("invalidOperation", "tag_name 不是字符串。"),
        }
    };
    if let Some(rest) = tag.strip_prefix('v').or_else(|| tag.strip_prefix('V')) {
        tag = rest.to_owned();
    }
    if !version_parse(&tag) {
        return error("invalidData", "发布页没有返回可读的稳定版本号。");
    }
    success(tag)
}

pub(super) fn execute_latest(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: LatestRequest = deserialize(payload, "tools.version.latest")?;
    serialize(parse_latest(request))
}
