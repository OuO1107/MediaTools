// Ordered JSON model matching System.Text.Json's default pretty/compact output
// (2-space indentation, CRLF, default JavaScriptEncoder escaping, property order preserved).
#[derive(Clone, Debug)]
pub(crate) enum J {
    Null,
    Bool(bool),
    Num(String),
    Str(String),
    RawString(String),
    Arr(Vec<J>),
    Obj(Vec<(String, J)>),
}

impl J {
    pub(crate) fn obj(items: Vec<(&str, J)>) -> J {
        J::Obj(items.into_iter().map(|(k, v)| (k.to_owned(), v)).collect())
    }
    pub(crate) fn str<S: Into<String>>(s: S) -> J { J::Str(s.into()) }
    pub(crate) fn num_i(v: i64) -> J { J::Num(v.to_string()) }
    pub(crate) fn num_u(v: u64) -> J { J::Num(v.to_string()) }
    pub(crate) fn as_obj(&self) -> Option<&Vec<(String, J)>> { if let J::Obj(v) = self { Some(v) } else { None } }
    pub(crate) fn as_obj_mut(&mut self) -> Option<&mut Vec<(String, J)>> { if let J::Obj(v) = self { Some(v) } else { None } }
    pub(crate) fn as_arr(&self) -> Option<&Vec<J>> { if let J::Arr(v) = self { Some(v) } else { None } }
    pub(crate) fn as_arr_mut(&mut self) -> Option<&mut Vec<J>> { if let J::Arr(v) = self { Some(v) } else { None } }
    pub(crate) fn as_str(&self) -> Option<&str> { if let J::Str(v) = self { Some(v) } else { None } }
    pub(crate) fn as_i64(&self) -> Option<i64> { if let J::Num(v) = self { v.parse().ok() } else { None } }
    pub(crate) fn as_bool(&self) -> Option<bool> { if let J::Bool(v) = self { Some(*v) } else { None } }
    pub(crate) fn get(&self, key: &str) -> Option<&J> {
        self.as_obj()?.iter().find(|(k, _)| k == key).map(|(_, v)| v)
    }
    pub(crate) fn has(&self, key: &str) -> bool {
        self.as_obj().map(|v| v.iter().any(|(k, _)| k == key)).unwrap_or(false)
    }
    pub(crate) fn set_str(&mut self, key: &str, value: &str) {
        if let Some(items) = self.as_obj_mut() {
            if let Some(item) = items.iter_mut().find(|(k, _)| k == key) {
                item.1 = J::Str(value.to_owned());
            } else {
                items.push((key.to_owned(), J::Str(value.to_owned())));
            }
        }
    }
    pub(crate) fn remove(&mut self, key: &str) {
        if let Some(items) = self.as_obj_mut() {
            items.retain(|(k, _)| k != key);
        }
    }
}

struct Parser<'a> {
    input: &'a [u8],
    pos: usize,
}

impl<'a> Parser<'a> {
    fn skip_ws(&mut self) {
        while self.pos < self.input.len() && matches!(self.input[self.pos], b' ' | b'\t' | b'\r' | b'\n') {
            self.pos += 1;
        }
    }
    fn peek(&self) -> Option<u8> { self.input.get(self.pos).copied() }
    fn expect(&mut self, b: u8) -> Result<(), String> {
        if self.peek() == Some(b) { self.pos += 1; Ok(()) } else { Err(format!("JSON 语法错误：位置 {}", self.pos)) }
    }
    fn parse_value(&mut self) -> Result<J, String> {
        self.skip_ws();
        match self.peek() {
            Some(b'n') => { self.literal(b"null")?; Ok(J::Null) }
            Some(b't') => { self.literal(b"true")?; Ok(J::Bool(true)) }
            Some(b'f') => { self.literal(b"false")?; Ok(J::Bool(false)) }
            Some(b'"') => Ok(J::Str(self.parse_string()?)),
            Some(b'[') => self.parse_array(),
            Some(b'{') => self.parse_object(),
            Some(c) if c == b'-' || c.is_ascii_digit() => self.parse_number(),
            _ => Err(format!("JSON 值无效：位置 {}", self.pos)),
        }
    }
    fn literal(&mut self, text: &[u8]) -> Result<(), String> {
        if self.input.len() >= self.pos + text.len() && &self.input[self.pos..self.pos + text.len()] == text {
            self.pos += text.len();
            Ok(())
        } else {
            Err(format!("JSON 字面量无效：位置 {}", self.pos))
        }
    }
    fn parse_number(&mut self) -> Result<J, String> {
        let start = self.pos;
        if self.peek() == Some(b'-') { self.pos += 1; }
        while self.pos < self.input.len() && self.input[self.pos].is_ascii_digit() { self.pos += 1; }
        if self.peek() == Some(b'.') {
            self.pos += 1;
            while self.pos < self.input.len() && self.input[self.pos].is_ascii_digit() { self.pos += 1; }
        }
        if matches!(self.peek(), Some(b'e') | Some(b'E')) {
            self.pos += 1;
            if matches!(self.peek(), Some(b'+') | Some(b'-')) { self.pos += 1; }
            while self.pos < self.input.len() && self.input[self.pos].is_ascii_digit() { self.pos += 1; }
        }
        Ok(J::Num(String::from_utf8_lossy(&self.input[start..self.pos]).into_owned()))
    }
    fn parse_hex4(&mut self) -> Result<u16, String> {
        if self.pos + 4 > self.input.len() { return Err("JSON 转义不完整。".to_owned()); }
        let mut value = 0u16;
        for i in 0..4 {
            let b = self.input[self.pos + i];
            let digit = match b {
                b'0'..=b'9' => (b - b'0') as u16,
                b'a'..=b'f' => (b - b'a' + 10) as u16,
                b'A'..=b'F' => (b - b'A' + 10) as u16,
                _ => return Err("JSON 转义无效。".to_owned()),
            };
            value = (value << 4) | digit;
        }
        self.pos += 4;
        Ok(value)
    }
    fn parse_string(&mut self) -> Result<String, String> {
        self.expect(b'"')?;
        let mut out = String::new();
        loop {
            if self.pos >= self.input.len() { return Err("JSON 字符串未结束。".to_owned()); }
            let b = self.input[self.pos];
            if b == b'"' { self.pos += 1; return Ok(out); }
            if b == b'\\' {
                self.pos += 1;
                if self.pos >= self.input.len() { return Err("JSON 转义不完整。".to_owned()); }
                let esc = self.input[self.pos];
                self.pos += 1;
                match esc {
                    b'"' => out.push('"'),
                    b'\\' => out.push('\\'),
                    b'/' => out.push('/'),
                    b'b' => out.push('\u{0008}'),
                    b'f' => out.push('\u{000C}'),
                    b'n' => out.push('\n'),
                    b'r' => out.push('\r'),
                    b't' => out.push('\t'),
                    b'u' => {
                        let first = self.parse_hex4()?;
                        if (0xD800..=0xDBFF).contains(&first) {
                            if self.pos + 2 <= self.input.len() && self.input[self.pos] == b'\\' && self.input[self.pos + 1] == b'u' {
                                self.pos += 2;
                                let second = self.parse_hex4()?;
                                if !(0xDC00..=0xDFFF).contains(&second) { return Err("JSON 代理对无效。".to_owned()); }
                                let cp = 0x10000 + (((first as u32 - 0xD800) << 10) | (second as u32 - 0xDC00));
                                if let Some(ch) = char::from_u32(cp) { out.push(ch); } else { return Err("JSON 代理对无效。".to_owned()); }
                            } else { return Err("JSON 代理对无效。".to_owned()); }
                        } else if let Some(ch) = char::from_u32(first as u32) {
                            out.push(ch);
                        } else {
                            return Err("JSON 转义无效。".to_owned());
                        }
                    }
                    _ => return Err("JSON 转义无效。".to_owned()),
                }
            } else {
                let start = self.pos;
                while self.pos < self.input.len() && self.input[self.pos] != b'"' && self.input[self.pos] != b'\\' {
                    self.pos += 1;
                }
                let text = std::str::from_utf8(&self.input[start..self.pos]).map_err(|_| "JSON 不是有效 UTF-8。".to_owned())?;
                out.push_str(text);
            }
        }
    }
    fn parse_array(&mut self) -> Result<J, String> {
        self.expect(b'[')?;
        let mut items = Vec::new();
        self.skip_ws();
        if self.peek() == Some(b']') { self.pos += 1; return Ok(J::Arr(items)); }
        loop {
            items.push(self.parse_value()?);
            self.skip_ws();
            match self.peek() {
                Some(b',') => { self.pos += 1; }
                Some(b']') => { self.pos += 1; return Ok(J::Arr(items)); }
                _ => return Err(format!("JSON 数组语法错误：位置 {}", self.pos)),
            }
        }
    }
    fn parse_object(&mut self) -> Result<J, String> {
        self.expect(b'{')?;
        let mut items = Vec::new();
        self.skip_ws();
        if self.peek() == Some(b'}') { self.pos += 1; return Ok(J::Obj(items)); }
        loop {
            self.skip_ws();
            if self.peek() != Some(b'"') { return Err(format!("JSON 对象键无效：位置 {}", self.pos)); }
            let key = self.parse_string()?;
            self.skip_ws();
            self.expect(b':')?;
            let value = self.parse_value()?;
            items.push((key, value));
            self.skip_ws();
            match self.peek() {
                Some(b',') => { self.pos += 1; }
                Some(b'}') => { self.pos += 1; return Ok(J::Obj(items)); }
                _ => return Err(format!("JSON 对象语法错误：位置 {}", self.pos)),
            }
        }
    }
}

pub(crate) fn parse_json(input: &[u8]) -> Result<J, String> {
    let mut parser = Parser { input, pos: 0 };
    let value = parser.parse_value()?;
    parser.skip_ws();
    if parser.pos != parser.input.len() { return Err(format!("JSON 末尾有多余内容：位置 {}", parser.pos)); }
    Ok(value)
}

fn escape_into(out: &mut String, text: &str, escape_plus: bool) {
    out.push('"');
    for ch in text.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\u{0008}' => out.push_str("\\b"),
            '\u{000C}' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04X}", c as u32)),
            c if (c as u32) >= 0x7F || matches!(c, '<' | '>' | '&' | '\'' | '+') || (escape_plus && c == '+') => {
                let cp = c as u32;
                if cp <= 0xFFFF {
                    out.push_str(&format!("\\u{cp:04X}"));
                } else {
                    let v = cp - 0x10000;
                    let hi = 0xD800 + (v >> 10);
                    let lo = 0xDC00 + (v & 0x3FF);
                    out.push_str(&format!("\\u{hi:04X}\\u{lo:04X}"));
                }
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

fn write_indent(out: &mut String, depth: usize) {
    for _ in 0..depth { out.push_str("  "); }
}

fn write_value(value: &J, pretty: bool, depth: usize, out: &mut String) {
    match value {
        J::Null => out.push_str("null"),
        J::Bool(v) => out.push_str(if *v { "true" } else { "false" }),
        J::Num(v) => out.push_str(v),
        J::Str(v) => escape_into(out, v, true),
        J::RawString(v) => { out.push('"'); out.push_str(v); out.push('"'); }
        J::Arr(items) => {
            if items.is_empty() { out.push_str("[]"); return; }
            out.push('[');
            if pretty { out.push_str("\r\n"); }
            for (index, item) in items.iter().enumerate() {
                if pretty { write_indent(out, depth + 1); }
                write_value(item, pretty, depth + 1, out);
                if index + 1 < items.len() { out.push(','); }
                if pretty { out.push_str("\r\n"); }
            }
            if pretty { write_indent(out, depth); }
            out.push(']');
        }
        J::Obj(items) => {
            if items.is_empty() { out.push_str("{}"); return; }
            out.push('{');
            if pretty { out.push_str("\r\n"); }
            for (index, (key, val)) in items.iter().enumerate() {
                if pretty { write_indent(out, depth + 1); }
                escape_into(out, key, true);
                out.push(':');
                if pretty { out.push(' '); }
                write_value(val, pretty, depth + 1, out);
                if index + 1 < items.len() { out.push(','); }
                if pretty { out.push_str("\r\n"); }
            }
            if pretty { write_indent(out, depth); }
            out.push('}');
        }
    }
}

pub(crate) fn to_json(value: &J, pretty: bool) -> String {
    let mut out = String::new();
    write_value(value, pretty, 0, &mut out);
    out
}
