use std::path::PathBuf;
use std::sync::Mutex;

#[derive(Debug, Clone)]
pub struct FileFilter {
    pub name: String,
    /// 分号分隔通配符，例如 `"*.jpg;*.png;*.webp"` 或 `"*.*"`。
    pub patterns: String,
}

impl FileFilter {
    pub fn new(name: impl Into<String>, patterns: impl Into<String>) -> Self {
        Self {
            name: name.into(),
            patterns: patterns.into(),
        }
    }
}

/// 文件/目录选择对话框抽象（真机在独立 STA 线程弹出，绝不阻塞或重入 GPUI 主线程）。
pub trait FileDialogProvider: Send + Sync {
    fn pick_files(&self, title: &str, filters: &[FileFilter], multi: bool) -> Vec<PathBuf>;
    fn pick_folder(&self, title: &str) -> Option<PathBuf>;
    fn save_file(&self, title: &str, default_name: &str, filters: &[FileFilter])
    -> Option<PathBuf>;
}

#[derive(Default)]
pub struct FakeFileDialogs {
    pub next_files: Mutex<Vec<PathBuf>>,
    pub next_folder: Mutex<Option<PathBuf>>,
    pub next_save: Mutex<Option<PathBuf>>,
}

impl FileDialogProvider for FakeFileDialogs {
    fn pick_files(&self, _title: &str, _filters: &[FileFilter], _multi: bool) -> Vec<PathBuf> {
        self.next_files
            .lock()
            .map(|mut g| std::mem::take(&mut *g))
            .unwrap_or_default()
    }

    fn pick_folder(&self, _title: &str) -> Option<PathBuf> {
        self.next_folder.lock().ok().and_then(|mut g| g.take())
    }

    fn save_file(
        &self,
        _title: &str,
        _default_name: &str,
        _filters: &[FileFilter],
    ) -> Option<PathBuf> {
        self.next_save.lock().ok().and_then(|mut g| g.take())
    }
}

#[cfg(windows)]
pub struct Win32FileDialogs;

#[cfg(windows)]
impl FileDialogProvider for Win32FileDialogs {
    fn pick_files(&self, title: &str, filters: &[FileFilter], multi: bool) -> Vec<PathBuf> {
        let title = title.to_string();
        let filters = filters.to_vec();
        std::thread::spawn(move || win32_open_dialog(&title, &filters, multi, false))
            .join()
            .unwrap_or_default()
    }

    fn pick_folder(&self, title: &str) -> Option<PathBuf> {
        let title = title.to_string();
        std::thread::spawn(move || win32_open_dialog(&title, &[], false, true))
            .join()
            .unwrap_or_default()
            .into_iter()
            .next()
    }

    fn save_file(
        &self,
        title: &str,
        default_name: &str,
        filters: &[FileFilter],
    ) -> Option<PathBuf> {
        let title = title.to_string();
        let default_name = default_name.to_string();
        let filters = filters.to_vec();
        std::thread::spawn(move || win32_save_dialog(&title, &default_name, &filters))
            .join()
            .ok()
            .flatten()
    }
}

#[cfg(windows)]
fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

#[cfg(windows)]
fn win32_open_dialog(
    title: &str,
    filters: &[FileFilter],
    multi: bool,
    folder_only: bool,
) -> Vec<PathBuf> {
    use windows::Win32::System::Com::{
        CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
        CoTaskMemFree, CoUninitialize,
    };
    use windows::Win32::UI::Shell::Common::COMDLG_FILTERSPEC;
    use windows::Win32::UI::Shell::{
        FOS_ALLOWMULTISELECT, FOS_FORCEFILESYSTEM, FOS_PATHMUSTEXIST, FOS_PICKFOLDERS,
        FileOpenDialog, IFileOpenDialog, SIGDN_FILESYSPATH,
    };
    use windows::core::PCWSTR;

    unsafe {
        let hr = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let com_inited = hr.is_ok();
        let result = (|| -> Vec<PathBuf> {
            let Ok(dialog): Result<IFileOpenDialog, _> =
                CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER)
            else {
                return Vec::new();
            };

            let mut opts = dialog.GetOptions().unwrap_or_default();
            opts |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST;
            if folder_only {
                opts |= FOS_PICKFOLDERS;
            } else if multi {
                opts |= FOS_ALLOWMULTISELECT;
            }
            let _ = dialog.SetOptions(opts);

            let title_w = to_wide(title);
            let _ = dialog.SetTitle(PCWSTR(title_w.as_ptr()));

            let wide_pairs: Vec<(Vec<u16>, Vec<u16>)> = filters
                .iter()
                .map(|f| (to_wide(&f.name), to_wide(&f.patterns)))
                .collect();
            if !folder_only && !wide_pairs.is_empty() {
                let specs: Vec<COMDLG_FILTERSPEC> = wide_pairs
                    .iter()
                    .map(|(n, p)| COMDLG_FILTERSPEC {
                        pszName: PCWSTR(n.as_ptr()),
                        pszSpec: PCWSTR(p.as_ptr()),
                    })
                    .collect();
                let _ = dialog.SetFileTypes(&specs);
            }

            if dialog.Show(None).is_err() {
                return Vec::new();
            }

            let mut out = Vec::new();
            if let Ok(items) = dialog.GetResults() {
                let count = items.GetCount().unwrap_or(0);
                for idx in 0..count {
                    if let Ok(item) = items.GetItemAt(idx)
                        && let Ok(pwstr) = item.GetDisplayName(SIGDN_FILESYSPATH)
                    {
                        if let Ok(s) = pwstr.to_string() {
                            out.push(PathBuf::from(s));
                        }
                        CoTaskMemFree(Some(pwstr.0.cast()));
                    }
                }
            }
            out
        })();
        if com_inited {
            CoUninitialize();
        }
        result
    }
}

#[cfg(windows)]
fn win32_save_dialog(title: &str, default_name: &str, filters: &[FileFilter]) -> Option<PathBuf> {
    use windows::Win32::System::Com::{
        CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
        CoTaskMemFree, CoUninitialize,
    };
    use windows::Win32::UI::Shell::Common::COMDLG_FILTERSPEC;
    use windows::Win32::UI::Shell::{
        FOS_FORCEFILESYSTEM, FOS_OVERWRITEPROMPT, FileSaveDialog, IFileSaveDialog,
        SIGDN_FILESYSPATH,
    };
    use windows::core::PCWSTR;

    unsafe {
        let hr = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let com_inited = hr.is_ok();
        let result = (|| -> Option<PathBuf> {
            let dialog: IFileSaveDialog =
                CoCreateInstance(&FileSaveDialog, None, CLSCTX_INPROC_SERVER).ok()?;
            let mut opts = dialog.GetOptions().unwrap_or_default();
            opts |= FOS_FORCEFILESYSTEM | FOS_OVERWRITEPROMPT;
            let _ = dialog.SetOptions(opts);

            let title_w = to_wide(title);
            let _ = dialog.SetTitle(PCWSTR(title_w.as_ptr()));
            if !default_name.is_empty() {
                let name_w = to_wide(default_name);
                let _ = dialog.SetFileName(PCWSTR(name_w.as_ptr()));
            }
            let wide_pairs: Vec<(Vec<u16>, Vec<u16>)> = filters
                .iter()
                .map(|f| (to_wide(&f.name), to_wide(&f.patterns)))
                .collect();
            if !wide_pairs.is_empty() {
                let specs: Vec<COMDLG_FILTERSPEC> = wide_pairs
                    .iter()
                    .map(|(n, p)| COMDLG_FILTERSPEC {
                        pszName: PCWSTR(n.as_ptr()),
                        pszSpec: PCWSTR(p.as_ptr()),
                    })
                    .collect();
                let _ = dialog.SetFileTypes(&specs);
            }
            dialog.Show(None).ok()?;
            let item = dialog.GetResult().ok()?;
            let pwstr = item.GetDisplayName(SIGDN_FILESYSPATH).ok()?;
            let path = pwstr.to_string().ok().map(PathBuf::from);
            CoTaskMemFree(Some(pwstr.0.cast()));
            path
        })();
        if com_inited {
            CoUninitialize();
        }
        result
    }
}
