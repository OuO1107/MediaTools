use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};

pub fn check(desktop_root: &Path) -> Result<(), String> {
    let crates_dir = desktop_root.join("crates");
    let mut violations: Vec<String> = Vec::new();

    let mut crate_dirs = Vec::new();
    for entry in fs::read_dir(&crates_dir).map_err(|e| format!("读取 crates/ 失败：{e}"))? {
        let path = entry.map_err(|e| e.to_string())?.path();
        if path.is_dir() {
            crate_dirs.push(path);
        }
    }
    crate_dirs.sort();

    for crate_dir in &crate_dirs {
        let crate_name = crate_dir
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or_default();

        // 检查 Cargo.toml 禁止直接依赖 gpui / gpui-fast / gpui-component / gpui-base
        let cargo_toml = crate_dir.join("Cargo.toml");
        if cargo_toml.is_file() {
            let text = fs::read_to_string(&cargo_toml).map_err(|e| e.to_string())?;
            for (idx, line) in text.lines().enumerate() {
                if line.contains("xtask-allow:") {
                    continue;
                }
                let trimmed = line.trim();
                if trimmed.starts_with('#') {
                    continue;
                }
                for forbidden_dep in [
                    "gpui ",
                    "gpui=",
                    "gpui.",
                    "gpui-fast",
                    "gpui-component",
                    "gpui-base",
                ] {
                    if trimmed.starts_with(forbidden_dep) {
                        violations.push(format!(
                            "{}:{}: 禁止直接依赖底层引擎/组件包（必须经 gpui-kit 引入）：{}",
                            rel(desktop_root, &cargo_toml),
                            idx + 1,
                            trimmed
                        ));
                    }
                }
            }
        }

        let src_dir = crate_dir.join("src");
        if !src_dir.is_dir() {
            continue;
        }
        let mut rs_files = Vec::new();
        collect_rs_files(&src_dir, &mut rs_files)?;
        for file in rs_files {
            check_source_file(desktop_root, crate_name, &file, &mut violations)?;
        }
    }

    // 检查规则 5：mt-ui/src/components 下每个组件文件都在 mt-gallery 中出现
    check_gallery_coverage(desktop_root, &mut violations)?;

    if !violations.is_empty() {
        let mut msg = format!("发现 {} 处架构规范违规：\n", violations.len());
        for v in violations {
            msg.push_str("  - ");
            msg.push_str(&v);
            msg.push('\n');
        }
        return Err(msg);
    }

    eprintln!("xtask rules: 全部架构规则检查通过");
    Ok(())
}

fn check_source_file(
    desktop_root: &Path,
    crate_name: &str,
    file: &Path,
    violations: &mut Vec<String>,
) -> Result<(), String> {
    let text = fs::read_to_string(file).map_err(|e| e.to_string())?;
    let rel_path = rel(desktop_root, file);
    let is_tokens_rs = rel_path == "crates/mt-ui/src/tokens.rs";
    let allows_component = crate_name == "mt-ui"
        || rel_path == "crates/mt-app/src/main.rs"
        || rel_path == "crates/mt-gallery/src/main.rs";
    let allows_ffi = crate_name == "mt-backend" || crate_name == "mt-fake-dll";

    let mut in_cfg_test = false;
    let mut test_brace_depth: i32 = 0;

    for (idx, raw_line) in text.lines().enumerate() {
        let line_no = idx + 1;
        let trimmed = raw_line.trim();
        if trimmed.starts_with("#[cfg(test)]") {
            in_cfg_test = true;
            test_brace_depth = 0;
        }
        if in_cfg_test {
            test_brace_depth += raw_line.matches('{').count() as i32;
            test_brace_depth -= raw_line.matches('}').count() as i32;
            if test_brace_depth <= 0 && raw_line.contains('}') {
                in_cfg_test = false;
            }
        }

        if raw_line.contains("xtask-allow:") {
            continue;
        }
        let code = strip_line_comment(raw_line);
        if code.trim().is_empty() {
            continue;
        }

        // 规则 1：不许直接引用 gpui:: / gpui_component:: / gpui_fast::
        for forbidden in [
            "gpui::",
            "gpui_component::",
            "gpui_fast::",
            "extern crate gpui",
        ] {
            if contains_standalone_token(code, forbidden) {
                violations.push(format!(
                    "{rel_path}:{line_no}: 禁止直接引用 `{forbidden}`，必须经 `gpui_kit::` 引入"
                ));
            }
        }

        // 规则 2：除 mt-ui/src/tokens.rs 外不许出现颜色字面量（跳过 #[cfg(test)]）
        if !is_tokens_rs && !in_cfg_test {
            for fn_lit in ["rgb(", "rgba(", "hsla("] {
                if contains_call(code, fn_lit) {
                    violations.push(format!(
                        "{rel_path}:{line_no}: 禁止在 tokens.rs 外直接写颜色构造 `{fn_lit}`"
                    ));
                }
            }
            if contains_hex_color(code) {
                violations.push(format!(
                    "{rel_path}:{line_no}: 禁止在 tokens.rs 外直接写十六进制颜色字面量"
                ));
            }
        }

        // 规则 3：除 mt-ui 和初始化入口外不许直接使用 gpui_kit::component
        if !allows_component && code.contains("gpui_kit::component") {
            violations.push(format!(
                "{rel_path}:{line_no}: 禁止在 mt-ui 外直接使用 `gpui_kit::component`"
            ));
        }

        // 规则 4：除 mt-backend 和 mt-fake-dll 外不许 extern "C" 或 libloading
        if !allows_ffi && (code.contains("extern \"C\"") || code.contains("libloading")) {
            violations.push(format!(
                "{rel_path}:{line_no}: 禁止在 mt-backend/mt-fake-dll 外使用 FFI (`extern \"C\"` / `libloading`)"
            ));
        }
    }
    Ok(())
}

fn check_gallery_coverage(desktop_root: &Path, violations: &mut Vec<String>) -> Result<(), String> {
    let comp_dir = desktop_root.join("crates/mt-ui/src/components");
    if !comp_dir.is_dir() {
        return Ok(());
    }
    let gallery_src = desktop_root.join("crates/mt-gallery/src");
    let mut gallery_files = Vec::new();
    if gallery_src.is_dir() {
        collect_rs_files(&gallery_src, &mut gallery_files)?;
    }
    let mut gallery_corpus = String::new();
    for file in gallery_files {
        gallery_corpus.push_str(&fs::read_to_string(&file).map_err(|e| e.to_string())?);
        gallery_corpus.push('\n');
    }

    let mut comp_files = BTreeSet::new();
    for entry in fs::read_dir(&comp_dir).map_err(|e| e.to_string())? {
        let path = entry.map_err(|e| e.to_string())?.path();
        if path.extension().and_then(|e| e.to_str()) == Some("rs")
            && let Some(stem) = path.file_stem().and_then(|s| s.to_str())
            && stem != "mod"
        {
            comp_files.insert(stem.to_string());
        }
    }

    for stem in comp_files {
        let pascal = snake_to_pascal(&stem);
        // 接受模块名（snake_case）或组件类型名（PascalCase）出现在 gallery 中
        let covered = gallery_corpus.contains(&pascal) || gallery_corpus.contains(&stem);
        if !covered {
            violations.push(format!(
                "crates/mt-ui/src/components/{stem}.rs 未在 mt-gallery 中展示（未找到 `{pascal}` 或 `{stem}`）"
            ));
        }
    }
    Ok(())
}

fn snake_to_pascal(s: &str) -> String {
    s.split('_')
        .filter(|part| !part.is_empty())
        .map(|part| {
            let mut chars = part.chars();
            match chars.next() {
                Some(first) => first.to_ascii_uppercase().to_string() + chars.as_str(),
                None => String::new(),
            }
        })
        .collect()
}

fn strip_line_comment(line: &str) -> &str {
    let bytes = line.as_bytes();
    let mut in_str = false;
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'"' && (i == 0 || bytes[i - 1] != b'\\') {
            in_str = !in_str;
        } else if !in_str && i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'/' {
            return &line[..i];
        }
        i += 1;
    }
    line
}

fn contains_standalone_token(code: &str, needle: &str) -> bool {
    let mut start = 0;
    while let Some(pos) = code[start..].find(needle) {
        let abs = start + pos;
        let prev_ok = abs == 0
            || !code.as_bytes()[abs - 1].is_ascii_alphanumeric()
                && code.as_bytes()[abs - 1] != b'_'
                && code.as_bytes()[abs - 1] != b':';
        if prev_ok {
            return true;
        }
        start = abs + needle.len();
    }
    false
}

fn contains_call(code: &str, needle: &str) -> bool {
    let mut start = 0;
    while let Some(pos) = code[start..].find(needle) {
        let abs = start + pos;
        let prev_ok = abs == 0
            || !code.as_bytes()[abs - 1].is_ascii_alphanumeric()
                && code.as_bytes()[abs - 1] != b'_'
                && code.as_bytes()[abs - 1] != b'.';
        if prev_ok {
            return true;
        }
        start = abs + needle.len();
    }
    false
}

fn contains_hex_color(code: &str) -> bool {
    let bytes = code.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'#' {
            let mut j = i + 1;
            while j < bytes.len() && bytes[j].is_ascii_hexdigit() {
                j += 1;
            }
            let len = j - (i + 1);
            let next_ok = j >= bytes.len() || !bytes[j].is_ascii_alphanumeric();
            if (len == 6 || len == 8) && next_ok {
                return true;
            }
            i = j;
        } else {
            i += 1;
        }
    }
    false
}

fn collect_rs_files(dir: &Path, out: &mut Vec<PathBuf>) -> Result<(), String> {
    for entry in fs::read_dir(dir).map_err(|e| format!("读取 {} 失败：{e}", dir.display()))? {
        let path = entry.map_err(|e| e.to_string())?.path();
        if path.is_dir() {
            collect_rs_files(&path, out)?;
        } else if path.extension().and_then(|e| e.to_str()) == Some("rs") {
            out.push(path);
        }
    }
    Ok(())
}

fn rel(base: &Path, path: &Path) -> String {
    path.strip_prefix(base)
        .unwrap_or(path)
        .to_string_lossy()
        .replace('\\', "/")
}
