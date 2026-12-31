use crate::pages::{NavParam, PageId};
use crate::shell::AppShell;
use crate::shell::toast::ToastSpec;
use crate::task_hub::TaskHub;
use gpui_kit::{App, Global, WeakEntity, Window};
use mt_backend::{Backend, FakeBackend, NativeBackend, find_dll_path};
use mt_platform::{PlatformBundle, PlatformHighContrast};
use mt_services::{
    AssetParserService, BossKeyService, FormatConvertService, HomeService, IngestService,
    LutSplitService, PhotoLayoutService, SettingsDocument, SettingsService, SorterService,
    TimelineService, ToolsService, WatermarkService,
};
use mt_ui::{
    DEFAULT_ACCENT_RGB, Scheme, SystemColors, Tokens, argb, format_hex_rgb, parse_hex_rgb, rgb_hex,
};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicIsize};
use std::sync::{Arc, Mutex};

pub const APP_VERSION: &str = "1.0.140-gpui-preview";

pub type NavRequestSlot = Arc<Mutex<Option<(PageId, Option<NavParam>)>>>;

pub struct AppState {
    pub backend: Arc<dyn Backend>,
    pub backend_load_error: Option<String>,
    pub platform: PlatformBundle,
    pub settings: Arc<SettingsService>,
    pub tools: Arc<ToolsService>,
    pub format_convert: Arc<FormatConvertService>,
    pub photo_layout: Arc<PhotoLayoutService>,
    pub lut: Arc<LutSplitService>,
    pub ingest: Arc<IngestService>,
    pub sorter: Arc<SorterService>,
    pub boss_key: Arc<BossKeyService>,
    pub watermark: Arc<WatermarkService>,
    pub timeline: Arc<TimelineService>,
    pub parser: Arc<AssetParserService>,
    pub home: Arc<HomeService>,
    pub task_hub: TaskHub,
    pub theme_mode: String,
    pub follow_accent_color: bool,
    pub custom_accent_hex: String,
    pub preferred_scheme: Scheme,
    pub accent_rgb: u32,
    pub install_in_progress: bool,
    pub main_hwnd: Arc<AtomicIsize>,
    pub tray_available: Arc<AtomicBool>,
    pub force_exit: Arc<AtomicBool>,
    shell_handle: Option<WeakEntity<AppShell>>,
    pub recent_toasts: Arc<Mutex<Vec<ToastSpec>>>,
    pub last_nav_request: NavRequestSlot,
}

impl Global for AppState {}

impl AppState {
    /// 测试与无头默认构造（使用全量假平台与假后端，零磁盘副作用）。
    pub fn new_default() -> Self {
        let test_root =
            std::env::temp_dir().join(format!("mt-app-test-{}", uuid::Uuid::new_v4().simple()));
        let platform = PlatformBundle::fake(test_root);
        let backend: Arc<dyn Backend> = Arc::new(FakeBackend::new());
        Self::new_with_parts(backend, platform, None)
    }

    pub fn new_with_parts(
        backend: Arc<dyn Backend>,
        platform: PlatformBundle,
        backend_load_error: Option<String>,
    ) -> Self {
        let settings = Arc::new(SettingsService::new(backend.clone(), platform.clone()));
        let tools = Arc::new(ToolsService::new(backend.clone(), platform.clone()));
        let format_convert = Arc::new(FormatConvertService::new(backend.clone()));
        let photo_layout = Arc::new(PhotoLayoutService::new(backend.clone()));
        let lut = Arc::new(LutSplitService::new(backend.clone()));
        let ingest = Arc::new(IngestService::new(backend.clone(), platform.clone()));
        let sorter = Arc::new(SorterService::new(backend.clone(), platform.clone()));
        let boss_key = Arc::new(BossKeyService::new(platform.clone()));
        let watermark = Arc::new(WatermarkService::new(backend.clone(), platform.clone()));
        let timeline = Arc::new(TimelineService::new(backend.clone(), platform.clone()));
        let parser = Arc::new(AssetParserService::new(backend.clone(), platform.clone()));
        let home = Arc::new(HomeService::new(backend.clone()));

        Self {
            backend,
            backend_load_error,
            platform,
            settings,
            tools,
            format_convert,
            photo_layout,
            lut,
            ingest,
            sorter,
            boss_key,
            watermark,
            timeline,
            parser,
            home,
            task_hub: TaskHub::new(),
            theme_mode: "System".to_string(),
            follow_accent_color: true,
            custom_accent_hex: format_hex_rgb(DEFAULT_ACCENT_RGB),
            preferred_scheme: Scheme::Light,
            accent_rgb: DEFAULT_ACCENT_RGB,
            install_in_progress: false,
            main_hwnd: Arc::new(AtomicIsize::new(0)),
            tray_available: Arc::new(AtomicBool::new(false)),
            force_exit: Arc::new(AtomicBool::new(false)),
            shell_handle: None,
            recent_toasts: Arc::new(Mutex::new(Vec::new())),
            last_nav_request: Arc::new(Mutex::new(None)),
        }
    }

    /// 真实桌面启动：自动查找并加载 `rust_lut_backend.dll`、读取设置并在首次启动前自动备份 `settings.json`。
    #[cfg(windows)]
    pub fn new_native(explicit_dll: Option<&Path>) -> Self {
        let platform = PlatformBundle::native();
        let (backend, load_err) = load_backend_or_fallback(explicit_dll);
        let mut state = Self::new_with_parts(backend, platform, load_err);
        let doc = state.settings.load_on_startup();
        state.apply_settings_fields(&doc);
        state
    }

    pub fn register_shell(&mut self, shell: WeakEntity<AppShell>) {
        self.shell_handle = Some(shell);
    }

    pub fn apply_settings_fields(&mut self, doc: &SettingsDocument) {
        self.theme_mode = doc.theme_mode();
        self.follow_accent_color = doc.follow_accent_color();
        self.custom_accent_hex = doc.custom_accent_color();
        self.accent_rgb = parse_hex_rgb(&self.custom_accent_hex).unwrap_or(DEFAULT_ACCENT_RGB);
        self.preferred_scheme = self.resolve_effective_scheme();
    }

    pub fn resolve_effective_scheme(&self) -> Scheme {
        match self.theme_mode.as_str() {
            "Dark" => Scheme::Dark,
            "Light" => Scheme::Light,
            _ => {
                if self.platform.appearance.apps_use_light_theme() {
                    Scheme::Light
                } else {
                    Scheme::Dark
                }
            }
        }
    }

    pub fn build_tokens(&self) -> Tokens {
        if let Some(hc) = self.platform.appearance.high_contrast() {
            return Tokens::high_contrast(map_high_contrast(hc));
        }
        let accent_u32 = if self.follow_accent_color {
            self.platform.appearance.accent().unwrap_or(self.accent_rgb)
        } else {
            self.accent_rgb
        };
        let accent = rgb_hex(accent_u32);
        let scheme = match self.preferred_scheme {
            Scheme::HighContrast => Scheme::HighContrast,
            _ => self.resolve_effective_scheme(),
        };
        match scheme {
            Scheme::Light => Tokens::light(accent),
            Scheme::Dark => Tokens::dark(accent),
            Scheme::HighContrast => Tokens::high_contrast(SystemColors::default()),
        }
    }

    pub fn apply_appearance(cx: &mut App) {
        let (tokens, reduce_motion) = {
            let s = cx.global::<AppState>();
            (s.build_tokens(), s.platform.appearance.reduce_motion())
        };
        mt_ui::apply(tokens, cx);
        mt_ui::sync_reduce_motion(reduce_motion, cx);
    }

    /// 设置页保存外观变更后刷新全局主题与字体。
    pub fn sync_from_settings(doc: &SettingsDocument, cx: &mut App) {
        let font = doc.ui_font_family();
        cx.global_mut::<AppState>().apply_settings_fields(doc);
        Self::apply_appearance(cx);
        mt_ui::apply_ui_font(&font, cx);
    }

    /// 任何页面可调用：向外壳推送 Toast（在独立页面测试中也记录到 `recent_toasts`）。
    pub fn toast(spec: ToastSpec, cx: &mut App) {
        let shell_opt = {
            let state = cx.global::<AppState>();
            if let Ok(mut g) = state.recent_toasts.lock() {
                g.push(spec.clone());
            }
            state.shell_handle.clone()
        };
        if let Some(weak) = shell_opt
            && let Some(shell) = weak.upgrade()
        {
            shell.update(cx, |s, cx| s.push_toast(spec, cx));
        }
    }

    /// 任何页面可调用：请求外壳切换到指定页面（可附带分区参数）。
    pub fn navigate(page: PageId, param: Option<NavParam>, window: &mut Window, cx: &mut App) {
        let shell_opt = {
            let state = cx.global::<AppState>();
            if let Ok(mut g) = state.last_nav_request.lock() {
                *g = Some((page, param.clone()));
            }
            state.shell_handle.clone()
        };
        if let Some(weak) = shell_opt {
            // 页内监听器仍持有当前页，等它释放后再由外壳调用 on_leave / on_enter。
            window.defer(cx, move |window, cx| {
                if let Some(shell) = weak.upgrade() {
                    shell.update(cx, |s, cx| s.navigate(page, param, window, cx));
                }
            });
        }
    }

    /// 打开外壳快捷键速查浮层（设置页「关于 -> 快捷键」入口）。
    pub fn open_shortcuts(cx: &mut App) {
        let shell_opt = cx.global::<AppState>().shell_handle.clone();
        if let Some(weak) = shell_opt
            && let Some(shell) = weak.upgrade()
        {
            shell.update(cx, |s, cx| s.open_shortcuts(cx));
        }
    }

    /// 查找 D2 加密音乐辅助进程（程序同目录优先，开发期兼容仓库 Release 输出目录）。
    pub fn find_encrypted_music_helper(&self) -> Option<PathBuf> {
        if let Ok(exe) = std::env::current_exe()
            && let Some(dir) = exe.parent()
        {
            let beside = dir.join("MediaTools.EncryptedMusicHelper.exe");
            if beside.is_file() {
                return Some(beside);
            }
        }
        if cfg!(debug_assertions) {
            let dev = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                .join("../../../winui/src/MediaTools.EncryptedMusicHelper/bin/Release/net10.0/win-x64/MediaTools.EncryptedMusicHelper.exe");
            if dev.is_file() {
                return Some(dev);
            }
        }
        None
    }
}

fn map_high_contrast(hc: PlatformHighContrast) -> SystemColors {
    SystemColors {
        window: argb(0xFF00_0000 | hc.window),
        window_text: argb(0xFF00_0000 | hc.window_text),
        button_face: argb(0xFF00_0000 | hc.button_face),
        highlight: argb(0xFF00_0000 | hc.highlight),
        highlight_text: argb(0xFF00_0000 | hc.highlight_text),
        gray_text: argb(0xFF00_0000 | hc.gray_text),
    }
}

#[cfg(windows)]
fn load_backend_or_fallback(explicit: Option<&Path>) -> (Arc<dyn Backend>, Option<String>) {
    let mut candidates: Vec<PathBuf> = Vec::new();
    if let Some(p) = explicit {
        candidates.push(p.to_path_buf());
    }
    if let Ok(p) = find_dll_path() {
        candidates.push(p);
    }
    if cfg!(debug_assertions) {
        let dev_skeleton =
            PathBuf::from(r"D:\muse\MediaTools-gpui-skeleton\backend\rust_lut_backend.dll");
        if dev_skeleton.is_file() {
            candidates.push(dev_skeleton);
        }
    }

    let mut last_err = "未找到 rust_lut_backend.dll，当前以降级演示模式运行。".to_string();
    for path in candidates {
        match NativeBackend::load_verified(&path) {
            Ok(native) => return (Arc::new(native), None),
            Err(e) => {
                last_err = format!("加载后端失败（{}）：{e}", path.display());
            }
        }
    }
    (Arc::new(FakeBackend::new()), Some(last_err))
}
