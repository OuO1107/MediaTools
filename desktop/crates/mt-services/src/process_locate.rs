//! 子进程可执行文件定位（T1/B1 定因修复）。
//!
//! 旧版安装目录可能在根目录遗留 framework-dependent .NET apphost
//! （`MediaTools.DecryptWorker.exe` / `MediaTools.BossKeyAgent.exe`，163KB 左右，
//! 依赖共享 .NET 10 运行时），而现行自包含实现在 `decrypt-worker/`、`bosskey/`
//! 子目录。定位必须满足：
//! 1. 自包含子目录优先；
//! 2. 校验候选不是旧 .NET apphost（apphost 内嵌 `hostfxr_main*` 符号，启动会弹
//!    “You must install or update .NET”）；只有原生自包含可执行文件才被接受。
//! 3. 打包侧保证子进程只落子目录、根目录不再出现同名 exe（见 scripts/gpui-pack.py）。

use std::path::{Path, PathBuf};

/// 旧 .NET apphost 内嵌的 hostfxr 入口符号（原生 Rust 可执行文件不含此串）。
const LEGACY_DOTNET_APPHOST_MARKERS: &[&[u8]] = &[b"hostfxr_main", b"hostfxr_set_error_writer"];

fn contains_bytes(haystack: &[u8], needle: &[u8]) -> bool {
    if needle.is_empty() || haystack.len() < needle.len() {
        return false;
    }
    haystack.windows(needle.len()).any(|w| w == needle)
}

/// 候选是否为可用的自包含原生可执行文件。
///
/// - 必须是存在的非空 PE 文件（`MZ` 头）；
/// - 不能是旧 .NET framework-dependent apphost（含 `hostfxr_main*` 标记）。
///
/// 说明：现行 Rust 子进程是静态自包含的原生 exe，子目录不需要 CLR 文件；
/// 办公室旧安装目录的子目录里虽仍有旧 .NET 运行时残留，但新 exe 覆盖后的
/// 原生 exe 本身不含 apphost 标记，会被认可；根目录旧 163KB apphost 会被拒绝。
pub fn is_self_contained_process_exe(path: &Path) -> bool {
    let Ok(meta) = std::fs::metadata(path) else {
        return false;
    };
    if !meta.is_file() || meta.len() == 0 {
        return false;
    }
    let Ok(bytes) = std::fs::read(path) else {
        return false;
    };
    if !bytes.starts_with(b"MZ") {
        return false;
    }
    !LEGACY_DOTNET_APPHOST_MARKERS
        .iter()
        .any(|marker| contains_bytes(&bytes, marker))
}

/// 先自包含子目录、后根目录查找，并逐个校验候选；返回第一个有效可执行文件。
pub fn locate_self_contained_process(base: &Path, subdir: &str, exe_name: &str) -> Option<PathBuf> {
    let candidates = [base.join(subdir).join(exe_name), base.join(exe_name)];
    candidates
        .into_iter()
        .find(|candidate| is_self_contained_process_exe(candidate))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "mt-process-locate-{tag}-{}-{nanos}",
            std::process::id()
        ));
        std::fs::create_dir_all(&dir).expect("创建临时目录");
        dir
    }

    fn write_file(path: &Path, bytes: &[u8]) {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent).expect("创建父目录");
        }
        std::fs::write(path, bytes).expect("写入测试可执行文件");
    }

    #[test]
    fn prefers_valid_subdirectory_over_legacy_root_apphost() {
        let root = temp_dir("prefer-subdir");
        let exe = "MediaTools.DecryptWorker.exe";
        // 根目录：旧 framework-dependent .NET apphost（含 hostfxr 标记）
        let mut legacy = b"MZ".to_vec();
        legacy.extend_from_slice(b"...hostfxr_main_startupinfo...");
        write_file(&root.join(exe), &legacy);
        // 子目录：原生 Rust 自包含 exe
        write_file(
            &root.join("decrypt-worker").join(exe),
            b"MZ native rust self-contained payload",
        );

        let found = locate_self_contained_process(&root, "decrypt-worker", exe)
            .expect("应定位到子目录可执行文件");
        assert_eq!(found, root.join("decrypt-worker").join(exe));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn rejects_legacy_root_apphost_when_subdir_missing() {
        let root = temp_dir("reject-root");
        let exe = "MediaTools.BossKeyAgent.exe";
        let mut legacy = b"MZ".to_vec();
        legacy.extend_from_slice(b"...hostfxr_main...");
        write_file(&root.join(exe), &legacy);

        assert!(locate_self_contained_process(&root, "bosskey", exe).is_none());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn accepts_native_root_only_when_valid() {
        let root = temp_dir("native-root");
        let exe = "MediaTools.DecryptWorker.exe";
        write_file(&root.join(exe), b"MZ native standalone");

        let found = locate_self_contained_process(&root, "decrypt-worker", exe)
            .expect("应定位到子目录可执行文件");
        assert_eq!(found, root.join(exe));
        let _ = std::fs::remove_dir_all(&root);
    }
}
