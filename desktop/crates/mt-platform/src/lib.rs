#![allow(unsafe_code)]

pub mod appearance;
pub mod d3d11_lut;
pub mod dialogs;
pub mod dpapi;
pub mod drives;
pub mod fonts;
pub mod host_env;
pub mod http;
pub mod paths;
pub mod pipes;
pub mod shell_ops;
pub mod startup;
pub mod tray;

pub use appearance::{FakeSystemAppearance, PlatformHighContrast, SystemAppearance};
pub use d3d11_lut::D3D11LutRenderer;
pub use dialogs::{FakeFileDialogs, FileDialogProvider, FileFilter};
pub use dpapi::{DpapiStore, FakeDpapiStore};
pub use drives::{DriveProvider, FakeDriveProvider, RemovableDriveInfo};
pub use fonts::{FakeFontCatalog, FontCatalogProvider, UiFontOption};
pub use host_env::{HostSystemFolders, ToolHostEnvironment};
pub use http::{FakeHttpClient, HttpClient, HttpResponse};
pub use paths::AppPaths;
pub use pipes::{
    LocalWindowInfo, NamedPipeServer, current_process_start_ticks_utc, enumerate_top_level_windows,
    find_other_mediatools_winui_pids, foreground_window_info, launch_elevated_uac,
};
pub use shell_ops::{FakeShellOps, ShellOps};
pub use startup::{FakeStartupManager, StartupManager};
pub use tray::{
    SingleInstanceGuard, SingleInstanceStatus, TrayCommand, TrayController,
    exit_for_install_event_name, find_current_process_main_hwnd, hide_window_to_tray,
    show_window_from_tray, stable_tray_guid_bytes,
};

#[cfg(windows)]
pub use appearance::Win32SystemAppearance;
#[cfg(windows)]
pub use dialogs::Win32FileDialogs;
#[cfg(windows)]
pub use dpapi::Win32DpapiStore;
#[cfg(windows)]
pub use drives::Win32DriveProvider;
#[cfg(windows)]
pub use fonts::Win32FontCatalog;
#[cfg(windows)]
pub use http::WinHttpClient;
#[cfg(windows)]
pub use shell_ops::Win32ShellOps;
#[cfg(windows)]
pub use startup::Win32StartupManager;

use std::sync::Arc;

/// 集中注入给 `mt-services` 与 `mt-app` 的平台能力包，测试中可全量替换为假实现。
#[derive(Clone)]
pub struct PlatformBundle {
    pub paths: AppPaths,
    pub appearance: Arc<dyn SystemAppearance>,
    pub dialogs: Arc<dyn FileDialogProvider>,
    pub shell: Arc<dyn ShellOps>,
    pub fonts: Arc<dyn FontCatalogProvider>,
    pub startup: Arc<dyn StartupManager>,
    pub dpapi: Arc<dyn DpapiStore>,
    pub http: Arc<dyn HttpClient>,
    pub drives: Arc<dyn DriveProvider>,
}

impl PlatformBundle {
    #[cfg(windows)]
    pub fn native() -> Self {
        Self {
            paths: AppPaths::resolve(),
            appearance: Arc::new(Win32SystemAppearance),
            dialogs: Arc::new(Win32FileDialogs),
            shell: Arc::new(Win32ShellOps),
            fonts: Arc::new(Win32FontCatalog),
            startup: Arc::new(Win32StartupManager),
            dpapi: Arc::new(Win32DpapiStore),
            http: Arc::new(WinHttpClient),
            drives: Arc::new(Win32DriveProvider),
        }
    }

    pub fn fake(root: std::path::PathBuf) -> Self {
        Self {
            paths: AppPaths::for_test_root(root),
            appearance: Arc::new(FakeSystemAppearance::default()),
            dialogs: Arc::new(FakeFileDialogs::default()),
            shell: Arc::new(FakeShellOps::default()),
            fonts: Arc::new(FakeFontCatalog::default()),
            startup: Arc::new(FakeStartupManager::default()),
            dpapi: Arc::new(FakeDpapiStore),
            http: Arc::new(FakeHttpClient::default()),
            drives: Arc::new(FakeDriveProvider::default()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fake_bundle_and_dpapi_roundtrip() {
        let root = std::env::temp_dir().join("mt-platform-unit-fake");
        let bundle = PlatformBundle::fake(root.clone());
        assert_eq!(
            bundle.paths.config_dir(),
            root.join("Local").join("MediaTools.WinUI")
        );
        let encrypted = bundle
            .dpapi
            .protect(b"secret-cookie", b"MediaTools.Test")
            .expect("fake protect");
        let plain = bundle
            .dpapi
            .unprotect(&encrypted, b"MediaTools.Test")
            .expect("fake unprotect");
        assert_eq!(plain, b"secret-cookie");

        let ev = exit_for_install_event_name(std::path::Path::new(r"C:\MediaTools\"));
        assert!(ev.starts_with("Local\\MediaTools.ExitForInstall."));
        assert_eq!(ev.len(), "Local\\MediaTools.ExitForInstall.".len() + 32);
    }

    #[cfg(windows)]
    #[test]
    fn win32_appearance_fonts_dpapi_and_d3d11_lut_work_on_real_host() {
        let appearance = Win32SystemAppearance;
        let _accent = appearance.accent();
        let _light = appearance.apps_use_light_theme();
        let _hc = appearance.high_contrast();
        let _reduce = appearance.reduce_motion();

        let fonts = Win32FontCatalog.list_fonts();
        assert!(!fonts.is_empty(), "DirectWrite 应返回本机已安装字体列表");

        let dpapi = Win32DpapiStore;
        let cipher = dpapi
            .protect(b"mediatools-dpapi-check", b"MediaTools.AssetParser.Auth.v1")
            .expect("Win32 CryptProtectData");
        assert_ne!(cipher, b"mediatools-dpapi-check");
        let roundtrip = dpapi
            .unprotect(&cipher, b"MediaTools.AssetParser.Auth.v1")
            .expect("Win32 CryptUnprotectData");
        assert_eq!(roundtrip, b"mediatools-dpapi-check");

        // 在真机硬件 GPU（RTX 3060）上构造 D3D11 Compute Shader LUT 渲染器并执行构造期自检
        let gpu = D3D11LutRenderer::new().expect("真实硬件 D3D11 LUT 初始化与自检应成功");
        assert!(!gpu.adapter_name().is_empty());
        assert!(gpu.feature_level() >= 0xb000);
    }
}
