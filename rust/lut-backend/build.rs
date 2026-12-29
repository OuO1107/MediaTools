use std::{env, fs, path::PathBuf};

// 子模块独立注册，按目录名稳定生成静态表，避免不同工作树争写同一入口。
fn main() -> std::io::Result<()> {
    println!("cargo:rerun-if-changed=src/operations");
    let base = PathBuf::from(env::var_os("CARGO_MANIFEST_DIR").unwrap());
    let mut modules = Vec::new();
    for entry in fs::read_dir(base.join("src/operations"))? {
        let file = entry?.path().join("mod.rs");
        if file.is_file() {
            modules.push(file);
        }
    }
    modules.sort();
    let mut source = String::new();
    let mut registry = String::from("const MODULES: &[&[(&str, Handler)]] = &[");
    for file in modules {
        let name = file
            .parent()
            .unwrap()
            .file_name()
            .unwrap()
            .to_str()
            .unwrap();
        assert!(name.chars().all(|c| c.is_ascii_lowercase() || c == '_'));
        source.push_str(&format!("#[path = {file:?}] mod {name};\n"));
        registry.push_str(&format!("{name}::OPERATIONS,"));
    }
    source.push_str(&registry);
    source.push_str("];");
    fs::write(
        PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("operations.rs"),
        source,
    )
}
