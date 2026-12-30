//! 保序 JSON 解析，避免 BTreeMap 重排字段影响首个字段与附加信息顺序。

#[derive(Clone, Debug)]
pub enum Val {
    Null,
    Bool(bool),
    Num(String),
    Str(String),
    Arr(Vec<Val>),
    Obj(Vec<(String, Val)>),
}

impl Val {
    pub fn obj(&self) -> Option<&[(String, Val)]> { if let Val::Obj(v) = self { Some(v) } else { None } }
    pub fn get(&self, name: &str) -> Option<&Val> {
        self.obj()?.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v)
    }
    pub fn as_str(&self) -> Option<&str> { if let Val::Str(s) = self { Some(s) } else { None } }
    pub fn string_value(&self) -> Option<String> {
        match self {
            Val::Str(s) => Some(s.clone()),
            Val::Num(s) => Some(s.clone()),
            Val::Bool(b) => Some(if *b { "True" } else { "False" }.to_string()),
            _ => None,
        }
    }
    pub fn to_json_text(&self) -> String {
        match self {
            Val::Null => "null".into(), Val::Bool(b) => b.to_string(), Val::Num(n) => n.clone(),
            Val::Str(s) => serde_json::to_string(s).unwrap_or_else(|_| "\"\"".into()),
            Val::Arr(v) => format!("[{}]", v.iter().map(Val::to_json_text).collect::<Vec<_>>().join(",")),
            Val::Obj(v) => format!("{{{}}}", v.iter().map(|(k, x)| format!("{}:{}", serde_json::to_string(k).unwrap(), x.to_json_text())).collect::<Vec<_>>().join(",")),
        }
    }
    pub fn to_text(&self) -> String {
        match self {
            Val::Str(s) => s.clone(),
            Val::Num(s) => s.clone(),
            Val::Bool(b) => if *b { "True" } else { "False" }.to_string(),
            Val::Null => String::new(),
            Val::Arr(v) => format!("[{}]", v.iter().map(Val::to_text).collect::<Vec<_>>().join(",")),
            Val::Obj(v) => format!("{{{}}}", v.iter().map(|(k, x)| format!("\"{}\":{}", k, x.to_text())).collect::<Vec<_>>().join(",")),
        }
    }
}

struct Parser<'a> { s: &'a [u8], i: usize }
impl<'a> Parser<'a> {
    fn ws(&mut self) { while self.i < self.s.len() && matches!(self.s[self.i], b' ' | b'\n' | b'\r' | b'\t') { self.i += 1; } }
    fn parse(&mut self) -> Result<Val, String> {
        self.ws();
        let v = self.value()?;
        self.ws();
        if self.i != self.s.len() { return Err("trailing".into()); }
        Ok(v)
    }
    fn value(&mut self) -> Result<Val, String> {
        self.ws();
        let c = *self.s.get(self.i).ok_or("eof")?;
        match c {
            b'{' => { self.i += 1; let mut out = Vec::new(); self.ws(); if self.s.get(self.i) == Some(&b'}') { self.i += 1; return Ok(Val::Obj(out)); }
                loop { self.ws(); let key = match self.value()? { Val::Str(s) => s, _ => return Err("key".into()) }; self.ws(); if self.s.get(self.i) != Some(&b':') { return Err("colon".into()); } self.i += 1; let val = self.value()?; out.push((key, val)); self.ws(); match self.s.get(self.i) { Some(b',') => self.i += 1, Some(b'}') => { self.i += 1; break; }, _ => return Err("obj".into()) } }
                Ok(Val::Obj(out)) }
            b'[' => { self.i += 1; let mut out = Vec::new(); self.ws(); if self.s.get(self.i) == Some(&b']') { self.i += 1; return Ok(Val::Arr(out)); }
                loop { out.push(self.value()?); self.ws(); match self.s.get(self.i) { Some(b',') => self.i += 1, Some(b']') => { self.i += 1; break; }, _ => return Err("arr".into()) } }
                Ok(Val::Arr(out)) }
            b'"' => self.string().map(Val::Str),
            b't' => { self.lit("true")?; Ok(Val::Bool(true)) }
            b'f' => { self.lit("false")?; Ok(Val::Bool(false)) }
            b'n' => { self.lit("null")?; Ok(Val::Null) }
            b'-' | b'0'..=b'9' => { let start = self.i; while self.i < self.s.len() && matches!(self.s[self.i], b'-' | b'+' | b'.' | b'e' | b'E' | b'0'..=b'9') { self.i += 1; } let raw = std::str::from_utf8(&self.s[start..self.i]).map_err(|_| "num")?.to_string(); raw.parse::<f64>().map_err(|_| "num")?; Ok(Val::Num(raw)) }
            _ => Err("value".into()),
        }
    }
    fn lit(&mut self, word: &str) -> Result<(), String> { if self.s[self.i..].starts_with(word.as_bytes()) { self.i += word.len(); Ok(()) } else { Err("lit".into()) } }
    fn string(&mut self) -> Result<String, String> {
        self.i += 1; let start = self.i; let mut escaped = false;
        while self.i < self.s.len() { let c = self.s[self.i]; if c == b'\\' { escaped = true; self.i += 2; continue; } if c == b'"' { let end = self.i; self.i += 1; let raw = &self.s[start..end]; if !escaped { return String::from_utf8(raw.to_vec()).map_err(|_| "utf8".into()); } let quoted = format!("\"{}\"", std::str::from_utf8(raw).map_err(|_| "utf8")?); return serde_json::from_str::<String>(&quoted).map_err(|e| e.to_string()); } self.i += 1; }
        Err("str".into())
    }
}

pub fn parse(input: &str) -> Result<Val, String> { Parser { s: input.as_bytes(), i: 0 }.parse() }
