use std::path::PathBuf;

/// 稳定版 Cargo/rustc 要求 bin 目标名是合法 crate 名（不能含 `.`），并把它原样作为
/// `--crate-name` 传给 rustc。这里在 release 构建时让 MSVC 链接器把最终可执行文件直接
/// 输出为 `target/release/MediaTools.DecryptWorker.exe`，保持与 .NET 版完全一致的产物名。
fn main() {
    let profile = std::env::var("PROFILE").unwrap_or_default();
    if profile != "release" {
        return;
    }
    let out_dir = PathBuf::from(std::env::var("OUT_DIR").unwrap_or_default());
    let Some(profile_dir) = out_dir.ancestors().find(|candidate| {
        candidate
            .file_name()
            .is_some_and(|name| name == profile.as_str())
    }) else {
        return;
    };
    let exe_path = profile_dir.join("MediaTools.DecryptWorker.exe");
    let pdb_path = profile_dir.join("MediaTools.DecryptWorker.pdb");
    println!("cargo:rustc-link-arg-bins=/OUT:{}", exe_path.display());
    println!("cargo:rustc-link-arg-bins=/PDB:{}", pdb_path.display());
}
