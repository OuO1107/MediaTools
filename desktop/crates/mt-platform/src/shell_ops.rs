use std::path::{Path, PathBuf};
use std::sync::Mutex;

#[cfg(windows)]
fn native_path(path: &Path) -> String {
    let text = path.to_string_lossy().replace('/', r"\");
    if text.starts_with(r"\\?\") {
        text
    } else if let Some(unc_path) = text.strip_prefix(r"\\") {
        format!(r"\\?\UNC\{unc_path}")
    } else {
        format!(r"\\?\{}", text)
    }
}

/// 绑定同一个文件句柄完成身份复核与原位恢复，禁止覆盖新建的同名文件。
#[cfg(windows)]
pub fn restore_file(
    archived: &Path,
    original: &Path,
    verify: impl FnOnce(&mut std::fs::File) -> Result<(), String>,
) -> Result<(), String> {
    use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
    use windows::Win32::Foundation::{GENERIC_READ, HANDLE};
    use windows::Win32::Storage::FileSystem::{
        DELETE, FILE_FLAG_OPEN_REPARSE_POINT, FILE_RENAME_INFO, FILE_SHARE_READ, FileRenameInfo,
        SetFileInformationByHandle,
    };

    let native = native_path(original);
    let name: Vec<u16> = native.encode_utf16().collect();
    if !archived.is_absolute() || !original.is_absolute() || name.contains(&0) || name.len() > 32767
    {
        return Err("原件恢复路径无效".into());
    }
    let archived_native = native_path(archived);
    let mut file = std::fs::OpenOptions::new()
        .access_mode(GENERIC_READ.0 | DELETE.0)
        .share_mode(FILE_SHARE_READ.0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(archived_native)
        .map_err(|e| format!("无法锁定分类件：{e}"))?;
    verify(&mut file)?;

    let name_bytes = size_of_val(name.as_slice());
    let bytes = size_of::<FILE_RENAME_INFO>() + name_bytes;
    let mut storage = vec![0usize; bytes.div_ceil(size_of::<usize>())];
    let info = storage.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    // SAFETY: 以指针宽度对齐并为尾部 UTF-16 路径预留空间。清零的标志禁止替换，
    // 句柄和路径缓冲在同步调用结束前均存活。
    unsafe {
        (*info).FileNameLength = name_bytes as u32;
        std::ptr::copy_nonoverlapping(
            name.as_ptr(),
            (&raw mut (*info).FileName).cast(),
            name.len(),
        );
        SetFileInformationByHandle(
            HANDLE(file.as_raw_handle()),
            FileRenameInfo,
            info.cast(),
            bytes as u32,
        )
        .map_err(|e| format!("恢复原位失败：{e}"))
    }
}

pub trait ShellOps: Send + Sync {
    fn open_folder(&self, dir: &Path) -> Result<(), String>;
    fn reveal_file(&self, file: &Path) -> Result<(), String>;
    fn open_url(&self, url: &str) -> Result<(), String>;
    fn is_process_alive(&self, pid: u32) -> bool;
}

#[derive(Default)]
pub struct FakeShellOps {
    pub opened_folders: Mutex<Vec<PathBuf>>,
    pub revealed_files: Mutex<Vec<PathBuf>>,
    pub opened_urls: Mutex<Vec<String>>,
    pub alive_pids: Mutex<Vec<u32>>,
}

impl ShellOps for FakeShellOps {
    fn open_folder(&self, dir: &Path) -> Result<(), String> {
        if let Ok(mut g) = self.opened_folders.lock() {
            g.push(dir.to_path_buf());
        }
        Ok(())
    }

    fn reveal_file(&self, file: &Path) -> Result<(), String> {
        if let Ok(mut g) = self.revealed_files.lock() {
            g.push(file.to_path_buf());
        }
        Ok(())
    }

    fn open_url(&self, url: &str) -> Result<(), String> {
        if let Ok(mut g) = self.opened_urls.lock() {
            g.push(url.to_string());
        }
        Ok(())
    }

    fn is_process_alive(&self, pid: u32) -> bool {
        self.alive_pids
            .lock()
            .map(|g| g.contains(&pid))
            .unwrap_or(false)
    }
}

#[cfg(windows)]
pub struct Win32ShellOps;

#[cfg(windows)]
impl ShellOps for Win32ShellOps {
    fn open_folder(&self, dir: &Path) -> Result<(), String> {
        if !dir.is_dir() {
            return Err(format!("目录不存在：{}", dir.display()));
        }
        std::process::Command::new("explorer.exe")
            .arg(dir)
            .spawn()
            .map_err(|e| format!("无法打开文件夹：{e}"))?;
        Ok(())
    }

    fn reveal_file(&self, file: &Path) -> Result<(), String> {
        if !file.exists() {
            return Err(format!("文件不存在：{}", file.display()));
        }
        let arg = format!("/select,\"{}\"", file.display());
        use std::os::windows::process::CommandExt;
        std::process::Command::new("explorer.exe")
            .raw_arg(&arg)
            .spawn()
            .map_err(|e| format!("无法定位文件：{e}"))?;
        Ok(())
    }

    fn open_url(&self, url: &str) -> Result<(), String> {
        let trimmed = url.trim();
        if !(trimmed.starts_with("https://") || trimmed.starts_with("http://")) {
            return Err("仅允许打开 HTTP(S) 链接".to_string());
        }
        use windows::Win32::UI::Shell::ShellExecuteW;
        use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
        use windows::core::{HSTRING, PCWSTR};

        let verb = HSTRING::from("open");
        let target = HSTRING::from(trimmed);
        let hinst = unsafe {
            ShellExecuteW(
                None,
                PCWSTR(verb.as_ptr()),
                PCWSTR(target.as_ptr()),
                PCWSTR::null(),
                PCWSTR::null(),
                SW_SHOWNORMAL,
            )
        };
        if (hinst.0 as isize) <= 32 {
            return Err(format!("无法打开浏览器链接：{trimmed}"));
        }
        Ok(())
    }

    fn is_process_alive(&self, pid: u32) -> bool {
        use windows::Win32::Foundation::{CloseHandle, STILL_ACTIVE};
        use windows::Win32::System::Threading::{
            GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
        };
        if pid == 0 {
            return false;
        }
        unsafe {
            let Ok(handle) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) else {
                return false;
            };
            let mut code = 0u32;
            let alive =
                GetExitCodeProcess(handle, &mut code).is_ok() && code == STILL_ACTIVE.0 as u32;
            let _ = CloseHandle(handle);
            alive
        }
    }
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;

    #[test]
    fn native_path_prefixes_local_and_unc_like_backend() {
        assert_eq!(
            native_path(Path::new(r"C:\media\clip.mp4")),
            r"\\?\C:\media\clip.mp4"
        );
        assert_eq!(
            native_path(Path::new(r"\\server\share\clip.mp4")),
            r"\\?\UNC\server\share\clip.mp4"
        );
        assert_eq!(
            native_path(Path::new(r"\\?\C:\media\clip.mp4")),
            r"\\?\C:\media\clip.mp4"
        );
        assert_eq!(
            native_path(Path::new(r"\\?\UNC\server\share\clip.mp4")),
            r"\\?\UNC\server\share\clip.mp4"
        );
    }

    fn temp_dir(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("mt-shell-{label}-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).expect("创建测试目录");
        dir
    }

    #[test]
    fn restore_file_handles_long_paths_for_both_names() {
        let root = temp_dir("long");
        let dir = root.join("a".repeat(120)).join("b".repeat(120));
        std::fs::create_dir_all(&dir).expect("创建长路径");
        let archived = dir.join("archived.mp4");
        let original = dir.join("original.mp4");
        assert!(original.as_os_str().len() > 260);
        std::fs::write(&archived, b"original").expect("写入测试文件");
        restore_file(&archived, &original, |_| Ok(())).expect("恢复长路径");
        assert_eq!(std::fs::read(&original).expect("读取恢复文件"), b"original");
        assert!(!archived.exists());
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn restore_file_refuses_to_overwrite_existing_original() {
        let dir = temp_dir("no-overwrite");
        let archived = dir.join("archived.mp4");
        let original = dir.join("original.mp4");
        std::fs::write(&archived, b"archived bytes").expect("写入备份");
        std::fs::write(&original, b"new same-name file").expect("写入同名文件");
        let result = restore_file(&archived, &original, |_| Ok(()));
        assert!(result.is_err(), "同名文件必须拒绝覆盖：{result:?}");
        assert_eq!(
            std::fs::read(&original).expect("读取同名文件"),
            b"new same-name file"
        );
        assert_eq!(
            std::fs::read(&archived).expect("读取备份"),
            b"archived bytes"
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn restore_file_rejects_tampered_backup_before_rename() {
        let dir = temp_dir("tampered");
        let archived = dir.join("archived.mp4");
        let original = dir.join("original.mp4");
        std::fs::write(&archived, b"tampered bytes").expect("写入备份");
        let result = restore_file(&archived, &original, |file| {
            let mut bytes = Vec::new();
            std::io::Read::read_to_end(file, &mut bytes).map_err(|e| e.to_string())?;
            if bytes != b"expected bytes" {
                return Err("分类件指纹不一致".into());
            }
            Ok(())
        });
        assert!(result.is_err(), "篡改备份必须拒绝恢复：{result:?}");
        assert!(!original.exists(), "校验失败不得恢复目标");
        assert_eq!(
            std::fs::read(&archived).expect("读取备份"),
            b"tampered bytes"
        );
        let _ = std::fs::remove_dir_all(&dir);
    }
}
