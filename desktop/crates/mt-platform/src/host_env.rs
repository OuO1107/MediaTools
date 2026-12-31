//! 宿主环境快照：对齐 WinUI `MediaDependencies.FindTool` 传入的
//! `systemFolders` / `pathEnv` / `loadedRuntimeModule` / `xamlModulePath`。

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct HostSystemFolders {
    pub program_files: String,
    pub program_files_x86: String,
    pub local_application_data: String,
    pub user_profile: String,
    pub common_application_data: String,
    pub application_data: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ToolHostEnvironment {
    pub system_folders: HostSystemFolders,
    pub path_env: Option<String>,
    pub loaded_runtime_module: Option<String>,
    pub xaml_module_path: Option<String>,
}

impl ToolHostEnvironment {
    /// 采集当前进程的宿主环境。`loaded_runtime_module` / `xaml_module_path`
    /// 与 WinUI 一致，查询当前进程已加载模块中的 `onnxruntime.dll` 与
    /// `Microsoft.UI.Xaml.dll`；若未加载则为空。
    pub fn capture() -> Self {
        let (loaded_runtime_module, xaml_module_path) = query_loaded_runtime_modules();
        Self {
            system_folders: capture_system_folders(),
            path_env: non_empty_env("PATH"),
            loaded_runtime_module,
            xaml_module_path,
        }
    }
}

fn non_empty_env(key: &str) -> Option<String> {
    std::env::var(key)
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
}

fn capture_system_folders() -> HostSystemFolders {
    let local_application_data = non_empty_env("LOCALAPPDATA").unwrap_or_else(|| {
        dirs::data_local_dir()
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_default()
    });
    let application_data = non_empty_env("APPDATA").unwrap_or_else(|| {
        dirs::config_dir()
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_default()
    });
    HostSystemFolders {
        program_files: non_empty_env("ProgramFiles").unwrap_or_default(),
        program_files_x86: non_empty_env("ProgramFiles(x86)").unwrap_or_default(),
        local_application_data,
        user_profile: non_empty_env("USERPROFILE").unwrap_or_default(),
        common_application_data: non_empty_env("ProgramData").unwrap_or_default(),
        application_data,
    }
}

#[cfg(windows)]
fn query_loaded_runtime_modules() -> (Option<String>, Option<String>) {
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, MODULEENTRY32W, Module32FirstW, Module32NextW, TH32CS_SNAPMODULE,
        TH32CS_SNAPMODULE32,
    };

    let mut loaded = None;
    let mut xaml = None;
    unsafe {
        let Ok(snapshot) =
            CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, std::process::id())
        else {
            return (None, None);
        };
        let mut entry = MODULEENTRY32W {
            dwSize: std::mem::size_of::<MODULEENTRY32W>() as u32,
            ..Default::default()
        };
        if Module32FirstW(snapshot, &mut entry).is_ok() {
            loop {
                let name = wide_field(&entry.szModule);
                if loaded.is_none() && name.eq_ignore_ascii_case("onnxruntime.dll") {
                    loaded = Some(wide_field(&entry.szExePath));
                }
                if xaml.is_none() && name.eq_ignore_ascii_case("Microsoft.UI.Xaml.dll") {
                    xaml = Some(wide_field(&entry.szExePath));
                }
                if loaded.is_some() && xaml.is_some() {
                    break;
                }
                if Module32NextW(snapshot, &mut entry).is_err() {
                    break;
                }
            }
        }
        let _ = CloseHandle(snapshot);
    }
    (loaded, xaml)
}

#[cfg(windows)]
fn wide_field(buffer: &[u16]) -> String {
    let len = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
    String::from_utf16_lossy(&buffer[..len])
}

#[cfg(not(windows))]
fn query_loaded_runtime_modules() -> (Option<String>, Option<String>) {
    (None, None)
}
