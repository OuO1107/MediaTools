use super::*;
use crate::{Cancellation, ProcessingError};
use quick_xml::events::Event;
use serde_json::{json, Value};
use std::fs;
use std::path::Path;

#[derive(Clone, Debug)]
pub(crate) enum Node {
    Elem(Elem),
    Text(String),
}

#[derive(Clone, Debug)]
pub(crate) struct Elem {
    pub name: String,
    pub attrs: Vec<(String, String)>,
    pub children: Vec<Node>,
}

impl Elem {
    pub(crate) fn new(name: impl Into<String>) -> Self {
        Self { name: name.into(), attrs: Vec::new(), children: Vec::new() }
    }
    pub(crate) fn text(name: impl Into<String>, value: impl Into<String>) -> Self {
        let mut e = Elem::new(name);
        e.children.push(Node::Text(value.into()));
        e
    }
    pub(crate) fn attr(mut self, key: impl Into<String>, value: impl Into<String>) -> Self {
        self.attrs.push((key.into(), value.into()));
        self
    }
    pub(crate) fn child(mut self, child: Elem) -> Self {
        self.children.push(Node::Elem(child));
        self
    }
    pub(crate) fn push(&mut self, child: Elem) {
        self.children.push(Node::Elem(child));
    }
    pub(crate) fn get_attr(&self, key: &str) -> Option<&str> {
        self.attrs.iter().find(|(k, _)| k == key).map(|(_, v)| v.as_str())
    }
    pub(crate) fn set_attr(&mut self, key: &str, value: String) {
        if let Some((_, v)) = self.attrs.iter_mut().find(|(k, _)| k == key) {
            *v = value;
        } else {
            self.attrs.push((key.to_string(), value));
        }
    }
    pub(crate) fn child_elem(&self, name: &str) -> Option<&Elem> {
        self.children.iter().find_map(|n| match n {
            Node::Elem(e) if e.name == name => Some(e),
            _ => None,
        })
    }
    pub(crate) fn children_elems(&self) -> Vec<&Elem> {
        self.children
            .iter()
            .filter_map(|n| match n {
                Node::Elem(e) => Some(e),
                _ => None,
            })
            .collect()
    }
    pub(crate) fn text_value(&self) -> String {
        let mut s = String::new();
        for n in &self.children {
            if let Node::Text(t) = n {
                s.push_str(t);
            }
        }
        s
    }
    pub(crate) fn set_text(&mut self, value: String) {
        self.children.retain(|n| !matches!(n, Node::Text(_)));
        if !value.is_empty() {
            self.children.push(Node::Text(value));
        }
    }
}


fn parse_xml(text: &str, preserve_whitespace: bool) -> Result<Elem, String> {
    let mut reader = quick_xml::Reader::from_str(text);
    reader.config_mut().trim_text(false);
    let mut stack: Vec<Elem> = Vec::new();
    let mut root: Option<Elem> = None;
    loop {
        match reader.read_event() {
            Ok(Event::Start(e)) => {
                let name = String::from_utf8_lossy(e.name().as_ref()).to_string();
                let mut elem = Elem::new(name);
                for attr in e.attributes() {
                    let attr = attr.map_err(|err| format!("XML 属性解析失败：{err}"))?;
                    let key = String::from_utf8_lossy(attr.key.as_ref()).to_string();
                    let value = attr.unescape_value().map_err(|err| format!("XML 属性解析失败：{err}"))?.into_owned();
                    elem.attrs.push((key, value));
                }
                stack.push(elem);
            }
            Ok(Event::Empty(e)) => {
                let name = String::from_utf8_lossy(e.name().as_ref()).to_string();
                let mut elem = Elem::new(name);
                for attr in e.attributes() {
                    let attr = attr.map_err(|err| format!("XML 属性解析失败：{err}"))?;
                    let key = String::from_utf8_lossy(attr.key.as_ref()).to_string();
                    let value = attr.unescape_value().map_err(|err| format!("XML 属性解析失败：{err}"))?.into_owned();
                    elem.attrs.push((key, value));
                }
                if let Some(parent) = stack.last_mut() {
                    parent.children.push(Node::Elem(elem));
                } else {
                    root = Some(elem);
                }
            }
            Ok(Event::End(_)) => {
                if let Some(mut elem) = stack.pop() {
                    // 实体引用会把相邻文本拆开，等读完整个元素再区分缩进与正文空白。
                    if !preserve_whitespace && elem.children.iter().any(|n| matches!(n, Node::Elem(_))) {
                        elem.children.retain(|n| !matches!(n, Node::Text(s) if s.trim().is_empty()));
                    }
                    if let Some(parent) = stack.last_mut() {
                        parent.children.push(Node::Elem(elem));
                    } else {
                        root = Some(elem);
                    }
                }
            }
            Ok(Event::Text(e)) => {
                let decoded = e.decode().map_err(|err| format!("XML 文本解析失败：{err}"))?;
                let unescaped = quick_xml::escape::unescape(&decoded)
                    .map_err(|err| format!("XML 文本解析失败：{err}"))?
                    .into_owned();
                if let Some(parent) = stack.last_mut() {
                    parent.children.push(Node::Text(unescaped));
                }
            }
            Ok(Event::GeneralRef(reference)) => {
                let name = reference.decode().map_err(|err| format!("XML 引用解析失败：{err}"))?;
                let value = match reference.resolve_char_ref().map_err(|err| err.to_string())? {
                    Some(ch) => ch.to_string(),
                    None => quick_xml::escape::resolve_xml_entity(&name)
                        .ok_or_else(|| format!("XML 中存在未知引用 &{name};"))?
                        .to_owned(),
                };
                if let Some(parent) = stack.last_mut() {
                    parent.children.push(Node::Text(value));
                }
            }
            Ok(Event::CData(e)) => {
                let decoded = String::from_utf8_lossy(e.as_ref()).to_string();
                if let Some(parent) = stack.last_mut() {
                    parent.children.push(Node::Text(decoded));
                }
            }
            Ok(Event::Eof) => break,
            Ok(_) => {}
            Err(err) => return Err(format!("XML 解析失败：{err}")),
        }
    }
    root.ok_or_else(|| "XML 缺少根元素。".to_string())
}

fn escape_text(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '\r' => out.push_str("&#xD;"),
            _ => out.push(c),
        }
    }
    out
}

fn escape_attr(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\r' => out.push_str("&#xD;"),
            '\n' => out.push_str("&#xA;"),
            '\t' => out.push_str("&#x9;"),
            _ => out.push(c),
        }
    }
    out
}

fn write_elem(elem: &Elem, depth: usize, out: &mut String) {
    out.push('<');
    out.push_str(&elem.name);
    for (k, v) in &elem.attrs {
        out.push(' ');
        out.push_str(k);
        out.push_str("=\"");
        out.push_str(&escape_attr(v));
        out.push('"');
    }
    if elem.children.is_empty() {
        out.push_str(" />");
        return;
    }
    // 已有文本节点（含 XmlReader 留下的缩进）按原顺序写回，只为纯元素树补缩进。
    let indent = elem.children.iter().all(|node| matches!(node, Node::Elem(_)));
    out.push('>');
    for node in &elem.children {
        match node {
            Node::Text(text) => out.push_str(&escape_text(text)),
            Node::Elem(child) => {
                if indent {
                    out.push('\n');
                    out.push_str(&"  ".repeat(depth + 1));
                }
                write_elem(child, depth + 1, out);
            }
        }
    }
    if indent {
        out.push('\n');
        out.push_str(&"  ".repeat(depth));
    }
    out.push_str("</");
    out.push_str(&elem.name);
    out.push('>');
}

#[test]
fn xml_roundtrip_keeps_references_and_existing_indentation() {
    let input = "<xmeml>\n  <name>片段 &amp; A&lt;B &#xD;</name>\n  \n</xmeml>";
    let doc = parse_xml(input, true).unwrap();
    assert_eq!(doc.child_elem("name").unwrap().text_value(), "片段 & A<B \r");
    let mut output = String::new();
    write_elem(&doc, 0, &mut output);
    assert_eq!(output, input);
    let plain = parse_xml("<xmeml><name>A&amp; &amp;B</name></xmeml>", false).unwrap();
    output.clear();
    write_elem(&plain, 0, &mut output);
    assert_eq!(output, "<xmeml>\n  <name>A&amp; &amp;B</name>\n</xmeml>");
}

pub(crate) fn save_xml(document: &Elem, output: &str) -> Result<(), String> {
    check_output(output, Some(".xml"))?;
    let mut out = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
    write_elem(document, 0, &mut out);
    fs::write(output, out.as_bytes()).map_err(|e| format!("写入 XML 失败：{e}"))
}

impl Elem {
    pub(crate) fn descendants<'a>(&'a self, name: &'a str, out: &mut Vec<&'a Elem>) {
        if self.name == name {
            out.push(self);
        }
        for n in &self.children {
            if let Node::Elem(e) = n {
                e.descendants(name, out);
            }
        }
    }
}

pub(crate) fn fmt_timecode(rate: (i32, bool), frame: i64, drop_frame: bool) -> String {
    let (timebase, ntsc) = rate;
    let drop_count = if ntsc && (timebase == 30 || timebase == 60) { timebase / 15 } else { 0 };
    let drop = if drop_frame { drop_count } else { 0 };
    let mut f = frame;
    if drop > 0 {
        let ten_minutes = 600i64 * timebase as i64 - 9 * drop as i64;
        let minutes = f / ten_minutes * 9 + (f % ten_minutes - drop as i64).max(0) / (60 * timebase as i64 - drop as i64);
        f += drop as i64 * minutes;
    }
    let seconds = f / timebase as i64;
    let sep = if drop > 0 { ';' } else { ':' };
    format!(
        "{:02}:{:02}:{:02}{}{:02}",
        seconds / 3600,
        (seconds / 60) % 60,
        seconds % 60,
        sep,
        f % timebase as i64
    )
}

pub(crate) fn decode_url(url: &str) -> String {
    let mut u = url.to_string();
    for prefix in ["file://localhost/", "file:///", "file://"] {
        if u.get(..prefix.len()).is_some_and(|start| start.eq_ignore_ascii_case(prefix)) {
            u = u[prefix.len()..].to_string();
            break;
        }
    }
    let mut decoded = percent_decode(&u);
    if decoded.len() > 2 && decoded.as_bytes()[1] == b':' && decoded.as_bytes()[2] == b'/' {
        decoded = decoded.replace('/', "\\");
    }
    decoded
}

pub(crate) fn encode_url(path: &str) -> String {
    let normalized = path.replace('\\', "/");
    let quoted: Vec<String> = normalized
        .split('/')
        .map(|part| percent_encode_uri_part(part).replace("%20", " "))
        .collect();
    format!("file://localhost/{}", quoted.join("/"))
}

fn find_child_mut<'a>(elem: &'a mut Elem, name: &str) -> Option<&'a mut Elem> {
    elem.children.iter_mut().find_map(|n| match n {
        Node::Elem(e) if e.name == name => Some(e),
        _ => None,
    })
}

fn find_child_index(elem: &Elem, name: &str) -> Option<usize> {
    elem.children.iter().position(|n| matches!(n, Node::Elem(e) if e.name == name))
}

fn collect_paths<'a>(elem: &'a Elem, target: &str, path: &mut Vec<usize>, out: &mut Vec<Vec<usize>>) {
    if elem.name == target {
        out.push(path.clone());
    }
    for (idx, n) in elem.children.iter().enumerate() {
        if let Node::Elem(child) = n {
            path.push(idx);
            collect_paths(child, target, path, out);
            path.pop();
        }
    }
}

fn get_mut_by_path<'a>(root: &'a mut Elem, path: &[usize]) -> Option<&'a mut Elem> {
    let mut cur = root;
    for &idx in path {
        let Node::Elem(child) = cur.children.get_mut(idx)? else { return None };
        cur = child;
    }
    Some(cur)
}

pub(crate) fn patch(
    input_xml: &str,
    output_xml: &str,
    drop_frame: bool,
    cancel: &Cancellation,
) -> Result<(Value, Vec<String>), ProcessingError> {
    cancel.check()?;
    check_output(input_xml, Some(".xml")).map_err(ProcessingError::Failure)?;
    check_output(output_xml, Some(".xml")).map_err(ProcessingError::Failure)?;
    let isolated = isolated_root().is_some();
    let text = fs::read_to_string(input_xml).map_err(|e| ProcessingError::Failure(format!("IO|{e}")))?;
    let mut doc = parse_xml(&text, isolated).map_err(ProcessingError::Failure)?;

    // pathurl rewrite
    {
        let mut url_paths: Vec<Vec<usize>> = Vec::new();
        let mut path = Vec::new();
        collect_paths(&doc, "pathurl", &mut path, &mut url_paths);
        for up in url_paths {
            let url = get_mut_by_path(&mut doc, &up)
                .ok_or_else(|| ProcessingError::Failure("XML 路径结构无效。".into()))?;
            let path_text = decode_url(&url.text_value());
            let final_path = if isolated {
                check_media(&path_text).map_err(ProcessingError::Failure)?
            } else {
                path_text
            };
            url.set_text(encode_url(&final_path));
        }
    }

    // definitions: last file with elements per id attribute
    let mut definitions: std::collections::HashMap<String, Elem> = std::collections::HashMap::new();
    {
        let mut files: Vec<&Elem> = Vec::new();
        doc.descendants("file", &mut files);
        for file in files {
            if file.children_elems().is_empty() {
                continue;
            }
            if let Some(id) = file.get_attr("id") {
                definitions.insert(id.to_string(), file.clone());
            }
        }
    }

    let mut statistics = json!({
        "expanded": 0, "timecodes": 0, "clips": 0, "video": 0, "audio": 0,
        "paths": 0, "missing": 0, "missingSample": Vec::<String>::new()
    });
    let mut clip_paths: Vec<Vec<usize>> = Vec::new();
    {
        let mut path = Vec::new();
        collect_paths(&doc, "clipitem", &mut path, &mut clip_paths);
    }
    for cp in clip_paths {
        cancel.check()?;
        let clip = get_mut_by_path(&mut doc, &cp).ok_or_else(|| ProcessingError::Failure("XML 片段结构无效。".into()))?;
        let old_id = clip.child_elem("file").and_then(|f| f.get_attr("id")).map(str::to_string);
        if let Some(old_id) = old_id {
            if let Some(definition) = definitions.get(&old_id) {
                let expanded = statistics["expanded"].as_i64().unwrap_or(0) + 1;
                statistics["expanded"] = json!(expanded);
                let mut replacement = definition.clone();
                let clip_id = clip.get_attr("id").unwrap_or("").to_string();
                let sanitized: String = clip_id
                    .chars()
                    .map(|c| if c.is_ascii_alphanumeric() || c == '_' || c == '-' { c } else { '_' })
                    .collect();
                replacement.set_attr("id", format!("{}_{}_{}", old_id, expanded, sanitized));
                if let Some(new_name) = replacement.child_elem("name").map(|e| e.text_value()) {
                    if let Some(clip_name) = find_child_mut(clip, "name") {
                        clip_name.set_text(new_name);
                    }
                }
                if let Some(idx) = find_child_index(clip, "file") {
                    clip.children[idx] = Node::Elem(replacement);
                }
            }
        }
        let media_type = clip
            .child_elem("sourcetrack")
            .and_then(|s| s.child_elem("mediatype"))
            .map(|e| e.text_value())
            .unwrap_or_default();
        if let Some(file) = clip.children.iter_mut().find_map(|n| match n {
            Node::Elem(e) if e.name == "file" => Some(e),
            _ => None,
        }) {
            if let Some(media) = find_child_mut(file, "media") {
                if media_type == "video" {
                    media.children.retain(|n| !matches!(n, Node::Elem(e) if e.name == "audio"));
                } else if media_type == "audio" {
                    media.children.retain(|n| !matches!(n, Node::Elem(e) if e.name == "video"));
                }
            }
        }
    }

    let mut tc_paths: Vec<Vec<usize>> = Vec::new();
    {
        let mut path = Vec::new();
        collect_paths(&doc, "timecode", &mut path, &mut tc_paths);
    }
    for tp in tc_paths {
        cancel.check()?;
        let parent_is_file = tp.len() >= 2
            && get_mut_by_path(&mut doc, &tp[..tp.len() - 1])
                .map(|p| p.name == "file")
                .unwrap_or(false);
        let tc = get_mut_by_path(&mut doc, &tp).ok_or_else(|| ProcessingError::Failure("XML 时间码结构无效。".into()))?;
        let rate = tc.child_elem("rate");
        let timebase = rate
            .and_then(|r| r.child_elem("timebase"))
            .and_then(|e| e.text_value().trim().parse::<i32>().ok())
            .unwrap_or(30);
        let ntsc = rate
            .and_then(|r| r.child_elem("ntsc"))
            .map(|e| e.text_value() == "TRUE")
            .unwrap_or(false);
        let drop_count = if ntsc && (timebase == 30 || timebase == 60) { timebase / 15 } else { 0 };
        let display_df = drop_frame && drop_count > 0;
        let frame = tc
            .child_elem("frame")
            .and_then(|e| e.text_value().trim().parse::<i64>().ok())
            .unwrap_or(0);
        let string_value = fmt_timecode((timebase, ntsc), frame, display_df);
        if let Some(e) = find_child_mut(tc, "string") {
            e.set_text(string_value);
        } else {
            tc.push(Elem::text("string", string_value));
        }
        let format_value = if display_df { "DF" } else { "NDF" };
        if let Some(e) = find_child_mut(tc, "displayformat") {
            e.set_text(format_value.to_string());
        } else {
            tc.push(Elem::text("displayformat", format_value));
        }
        if parent_is_file {
            let n = statistics["timecodes"].as_i64().unwrap_or(0) + 1;
            statistics["timecodes"] = json!(n);
        }
    }
    cancel.check()?;
    save_xml(&doc, output_xml).map_err(ProcessingError::Failure)?;

    let mut url_elems: Vec<&Elem> = Vec::new();
    doc.descendants("pathurl", &mut url_elems);
    let mut paths: Vec<String> = Vec::new();
    for url in url_elems {
        let mut p = decode_url(&url.text_value());
        if isolated {
            p = check_media(&p).map_err(ProcessingError::Failure)?;
        }
        if !paths.contains(&p) {
            paths.push(p);
        }
    }
    paths.sort();
    let mut missing: Vec<String> = Vec::new();
    for p in &paths {
        if !Path::new(p).exists() {
            missing.push(p.clone());
        }
    }
    let mut clipitems: Vec<&Elem> = Vec::new();
    doc.descendants("clipitem", &mut clipitems);
    let mut tracks: Vec<&Elem> = Vec::new();
    doc.descendants("sourcetrack", &mut tracks);
    let video = tracks
        .iter()
        .filter(|t| t.child_elem("mediatype").map(|m| m.text_value() == "video").unwrap_or(false))
        .count();
    let audio = tracks
        .iter()
        .filter(|t| t.child_elem("mediatype").map(|m| m.text_value() == "audio").unwrap_or(false))
        .count();
    let mut logs = Vec::new();
    if !missing.is_empty() {
        logs.push(format!("警告：有 {} 个媒体路径不存在，详见转换摘要。", missing.len()));
    }
    statistics["clips"] = json!(clipitems.len());
    statistics["video"] = json!(video);
    statistics["audio"] = json!(audio);
    statistics["paths"] = json!(paths.len());
    statistics["missing"] = json!(missing.len());
    statistics["missingSample"] = json!(missing.into_iter().take(10).collect::<Vec<_>>());
    Ok((statistics, logs))
}

pub(crate) fn op_patch(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let input = payload.get("inputXml").and_then(|v| v.as_str()).unwrap_or("");
    let output = payload.get("outputXml").and_then(|v| v.as_str()).unwrap_or("");
    let drop_frame = payload.get("dropFrame").and_then(|v| v.as_bool()).unwrap_or(false);
    let (stats, logs) = patch(input, output, drop_frame, cancel)?;
    for line in &logs {
        cancel.report(&json!({ "type": "log", "message": line }))?;
    }
    Ok(json!({ "stats": stats }))
}
