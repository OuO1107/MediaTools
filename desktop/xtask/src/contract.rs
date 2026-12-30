use crate::ops;
use std::collections::BTreeSet;
use std::fs;
use std::path::Path;

pub fn check(repo_root: &Path, desktop_root: &Path) -> Result<(), String> {
    let scanned = ops::scan_backend_ops(repo_root)?;
    let backend_set: BTreeSet<&str> = scanned.all_ops.iter().map(String::as_str).collect();

    // 1. 检查 ops.lock（D1：只增不改，已有操作名不许消失）
    let lock_path = desktop_root.join("crates/mt-contract/ops.lock");
    let lock_text = fs::read_to_string(&lock_path).map_err(|e| {
        format!(
            "读取 {} 失败，请先运行 `cargo xtask ops`：{e}",
            lock_path.display()
        )
    })?;
    let locked_set: BTreeSet<String> = lock_text
        .lines()
        .map(str::trim)
        .filter(|l| !l.is_empty())
        .map(ToString::to_string)
        .collect();

    let mut missing = Vec::new();
    for op in &locked_set {
        if !backend_set.contains(op.as_str()) {
            missing.push(op.as_str());
        }
    }
    if !missing.is_empty() {
        return Err(format!(
            "违反 D1 只增不改：ops.lock 中以下操作已从后端消失：{}",
            missing.join(", ")
        ));
    }

    let added: Vec<&str> = scanned
        .all_ops
        .iter()
        .map(String::as_str)
        .filter(|op| !locked_set.contains(*op))
        .collect();
    if !added.is_empty() {
        eprintln!(
            "xtask contract 提示：后端新增 {} 个操作（允许，需同步运行 cargo xtask ops）：{}",
            added.len(),
            added.join(", ")
        );
    }

    // 2. 检查生成的 ops.rs 与后端源码一致
    let ops_rs_path = desktop_root.join("crates/mt-contract/src/ops.rs");
    let actual = fs::read_to_string(&ops_rs_path)
        .map_err(|e| format!("读取 {} 失败：{e}", ops_rs_path.display()))?;
    let expected = ops::render_ops_rs(&scanned);
    if normalize_newlines(&actual) != normalize_newlines(&expected) {
        return Err(format!(
            "{} 与后端源码不一致，请运行 `cargo xtask ops` 重新生成",
            ops_rs_path.display()
        ));
    }

    // 3. 检查 mt-contract 中所有类型化 Operation::NAME 都在后端注册表内
    let contract_src = desktop_root.join("crates/mt-contract/src");
    let const_to_op: std::collections::BTreeMap<String, String> = scanned
        .all_ops
        .iter()
        .map(|op| (ops::to_const_name(op), op.clone()))
        .collect();
    let mut checked_typed = 0usize;

    for entry in
        fs::read_dir(&contract_src).map_err(|e| format!("读取 mt-contract/src 失败：{e}"))?
    {
        let path = entry.map_err(|e| e.to_string())?.path();
        if path.extension().and_then(|e| e.to_str()) != Some("rs") {
            continue;
        }
        if path.file_name().and_then(|n| n.to_str()) == Some("ops.rs") {
            continue;
        }
        let text = fs::read_to_string(&path).map_err(|e| e.to_string())?;
        for (line_no, line) in text.lines().enumerate() {
            let trimmed = line.trim();
            if let Some(rest) = trimmed.strip_prefix("const NAME: &'static str =") {
                let rhs = rest.trim().trim_end_matches(';').trim();
                checked_typed += 1;
                if let Some(ident) = rhs.strip_prefix("names::") {
                    if !const_to_op.contains_key(ident) {
                        return Err(format!(
                            "{}:{} 引用了未知操作常量 names::{ident}",
                            path.display(),
                            line_no + 1
                        ));
                    }
                } else if let Some(lit) = rhs.strip_prefix('"').and_then(|s| s.strip_suffix('"')) {
                    if !backend_set.contains(lit) {
                        return Err(format!(
                            "{}:{} 声明了不存在的后端操作 \"{lit}\"",
                            path.display(),
                            line_no + 1
                        ));
                    }
                } else {
                    return Err(format!(
                        "{}:{} 的 Operation::NAME 应使用 names:: 常量，当前为 `{rhs}`",
                        path.display(),
                        line_no + 1
                    ));
                }
            }
        }
    }

    eprintln!(
        "xtask contract: 通过（{} 模块 / {} 操作 / {} 个类型化操作，0 缺失）",
        scanned.module_count,
        scanned.all_ops.len(),
        checked_typed
    );
    Ok(())
}

fn normalize_newlines(s: &str) -> String {
    s.replace("\r\n", "\n")
}
