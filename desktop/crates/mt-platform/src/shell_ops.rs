use std::path::{Path, PathBuf};
use std::sync::Mutex;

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
