#![allow(unsafe_code)]

pub mod appearance;
pub mod dialogs;
pub mod dpapi;
pub mod fonts;
pub mod http;
pub mod paths;
pub mod shell_ops;
pub mod startup;

pub use appearance::{FakeSystemAppearance, PlatformHighContrast, SystemAppearance};
pub use dialogs::{FakeFileDialogs, FileDialogProvider, FileFilter};
pub use dpapi::{DpapiStore, FakeDpapiStore};
pub use fonts::{FakeFontCatalog, FontCatalogProvider, UiFontOption};
pub use http::{FakeHttpClient, HttpClient, HttpResponse};
pub use paths::AppPaths;
pub use shell_ops::{FakeShellOps, ShellOps};
pub use startup::{FakeStartupManager, StartupManager};

#[cfg(windows)]
pub use appearance::Win32SystemAppearance;
#[cfg(windows)]
pub use dialogs::Win32FileDialogs;
#[cfg(windows)]
pub use dpapi::Win32DpapiStore;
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
    }

    #[cfg(windows)]
    #[test]
    fn win32_appearance_fonts_and_dpapi_work_on_real_host() {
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
    }
}
