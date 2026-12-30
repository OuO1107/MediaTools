use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::Path;

pub struct ScannedOps {
    pub module_count: usize,
    pub ops_by_module: BTreeMap<String, Vec<String>>,
    pub all_ops: Vec<String>,
}

pub fn scan_backend_ops(repo_root: &Path) -> Result<ScannedOps, String> {
    let ops_dir = repo_root.join("rust/lut-backend/src/operations");
    let entries = fs::read_dir(&ops_dir)
        .map_err(|e| format!("无法读取后端操作目录 {}：{e}", ops_dir.display()))?;

    let mut ops_by_module: BTreeMap<String, Vec<String>> = BTreeMap::new();
    let mut seen_names: BTreeSet<String> = BTreeSet::new();
    let mut seen_consts: BTreeSet<String> = BTreeSet::new();
    let mut all_ops: Vec<String> = Vec::new();

    let mut module_dirs = Vec::new();
    for entry in entries {
        let entry = entry.map_err(|e| format!("遍历目录失败：{e}"))?;
        let path = entry.path();
        if path.is_dir() && path.join("mod.rs").is_file() {
            module_dirs.push(path);
        }
    }
    module_dirs.sort();

    for dir in module_dirs {
        let module_name = dir
            .file_name()
            .and_then(|n| n.to_str())
            .ok_or_else(|| format!("模块名非 UTF-8：{}", dir.display()))?
            .to_string();
        let mod_rs = dir.join("mod.rs");
        let text = fs::read_to_string(&mod_rs)
            .map_err(|e| format!("读取 {} 失败：{e}", mod_rs.display()))?;
        let extracted = extract_operations_array(&text, &mod_rs)?;
        if extracted.is_empty() {
            return Err(format!("{} 的 OPERATIONS 为空", mod_rs.display()));
        }
        for name in &extracted {
            if !seen_names.insert(name.clone()) {
                return Err(format!("后端存在重复操作名：{name}"));
            }
            let const_name = to_const_name(name);
            if !seen_consts.insert(const_name.clone()) {
                return Err(format!("操作名 {name} 转常量名 {const_name} 冲突"));
            }
            all_ops.push(name.clone());
        }
        ops_by_module.insert(module_name, extracted);
    }

    let module_count = ops_by_module.len();
    if module_count < 20 {
        return Err(format!(
            "后端模块数异常：仅扫描到 {module_count} 个模块（基线至少 20 个）"
        ));
    }
    if all_ops.len() < 481 {
        return Err(format!(
            "后端操作数异常：仅扫描到 {} 个操作（基线至少 481 个）",
            all_ops.len()
        ));
    }

    Ok(ScannedOps {
        module_count,
        ops_by_module,
        all_ops,
    })
}

fn extract_operations_array(source: &str, file: &Path) -> Result<Vec<String>, String> {
    let marker = "const OPERATIONS";
    let start_pos = source
        .find(marker)
        .ok_or_else(|| format!("{} 未找到 {marker}", file.display()))?;
    let after = &source[start_pos..];
    let eq_pos = after
        .find("= &[")
        .ok_or_else(|| format!("{} 中 {marker} 未找到 '= &['", file.display()))?;
    let body = &after[eq_pos + 4..];

    let mut ops = Vec::new();
    let bytes = body.as_bytes();
    let mut i = 0;
    let mut depth = 1usize;
    let mut in_line_comment = false;
    let mut in_block_comment = false;

    while i < bytes.len() && depth > 0 {
        if in_line_comment {
            if bytes[i] == b'\n' {
                in_line_comment = false;
            }
            i += 1;
            continue;
        }
        if in_block_comment {
            if i + 1 < bytes.len() && bytes[i] == b'*' && bytes[i + 1] == b'/' {
                in_block_comment = false;
                i += 2;
            } else {
                i += 1;
            }
            continue;
        }
        if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'/' {
            in_line_comment = true;
            i += 2;
            continue;
        }
        if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'*' {
            in_block_comment = true;
            i += 2;
            continue;
        }
        match bytes[i] {
            b'[' => {
                depth += 1;
                i += 1;
            }
            b']' => {
                depth -= 1;
                i += 1;
            }
            b'"' => {
                let start = i + 1;
                i += 1;
                while i < bytes.len() && bytes[i] != b'"' {
                    if bytes[i] == b'\\' {
                        i += 2;
                    } else {
                        i += 1;
                    }
                }
                if i < bytes.len() {
                    let s = std::str::from_utf8(&bytes[start..i])
                        .map_err(|e| format!("{} 字符串非 UTF-8：{e}", file.display()))?;
                    ops.push(s.to_string());
                    i += 1;
                }
            }
            _ => i += 1,
        }
    }

    if depth != 0 {
        return Err(format!("{} 中 OPERATIONS 数组未正确闭合", file.display()));
    }
    Ok(ops)
}

pub fn to_const_name(op: &str) -> String {
    op.chars()
        .map(|c| match c {
            '.' | '-' => '_',
            other => other.to_ascii_uppercase(),
        })
        .collect()
}

pub fn render_ops_rs(scanned: &ScannedOps) -> String {
    let mut out = String::new();
    out.push_str(
        "// 由 `cargo xtask ops` 从 rust/lut-backend/src/operations 自动生成，勿手改。\n\n",
    );
    out.push_str("#[rustfmt::skip]\npub mod names {\n");
    for (module, ops) in &scanned.ops_by_module {
        out.push_str(&format!("    // {module} ({})\n", ops.len()));
        for op in ops {
            let ident = to_const_name(op);
            out.push_str(&format!("    pub const {ident}: &str = \"{op}\";\n"));
        }
    }
    out.push_str("}\n\n");
    out.push_str("#[rustfmt::skip]\npub const ALL_OPERATIONS: &[&str] = &[\n");
    for op in &scanned.all_ops {
        out.push_str(&format!("    names::{},\n", to_const_name(op)));
    }
    out.push_str("];\n");
    out
}

pub fn render_ops_lock(scanned: &ScannedOps) -> String {
    let mut out = String::new();
    for op in &scanned.all_ops {
        out.push_str(op);
        out.push('\n');
    }
    out
}

pub fn generate(repo_root: &Path, desktop_root: &Path) -> Result<(), String> {
    let scanned = scan_backend_ops(repo_root)?;
    let ops_rs_path = desktop_root.join("crates/mt-contract/src/ops.rs");
    let ops_lock_path = desktop_root.join("crates/mt-contract/ops.lock");

    if let Some(parent) = ops_rs_path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("创建目录失败：{e}"))?;
    }
    fs::write(&ops_rs_path, render_ops_rs(&scanned))
        .map_err(|e| format!("写入 {} 失败：{e}", ops_rs_path.display()))?;
    fs::write(&ops_lock_path, render_ops_lock(&scanned))
        .map_err(|e| format!("写入 {} 失败：{e}", ops_lock_path.display()))?;

    eprintln!(
        "xtask ops: 已从 {} 个后端模块生成 {} 个操作常量 -> {}",
        scanned.module_count,
        scanned.all_ops.len(),
        ops_rs_path.display()
    );
    Ok(())
}
