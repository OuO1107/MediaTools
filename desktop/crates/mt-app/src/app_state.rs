use crate::task_hub::TaskHub;
use gpui_kit::{App, Global};
use mt_backend::{Backend, FakeBackend};
use mt_ui::{DEFAULT_ACCENT_RGB, Scheme, SystemColors, Tokens, rgb_hex};
use std::sync::{Arc, Mutex};

/// FOUNDATION §4.6 系统外观能力抽象，阶段 2 由 `mt-platform` 提供 Win32 实现。
pub trait SystemAppearance: Send + Sync {
    /// 系统强调色（`0xRRGGBB`），未知返回 `None`。
    fn accent(&self) -> Option<u32>;
    /// 是否开启高对比主题及其系统色。
    fn high_contrast(&self) -> Option<SystemColors>;
}

#[derive(Default)]
pub struct FakeSystemAppearance {
    accent: Mutex<Option<u32>>,
    high_contrast: Mutex<Option<SystemColors>>,
}

impl FakeSystemAppearance {
    pub fn new(accent: Option<u32>, high_contrast: Option<SystemColors>) -> Self {
        Self {
            accent: Mutex::new(accent),
            high_contrast: Mutex::new(high_contrast),
        }
    }

    pub fn set_accent(&self, accent: Option<u32>) {
        if let Ok(mut g) = self.accent.lock() {
            *g = accent;
        }
    }

    pub fn set_high_contrast(&self, hc: Option<SystemColors>) {
        if let Ok(mut g) = self.high_contrast.lock() {
            *g = hc;
        }
    }
}

impl SystemAppearance for FakeSystemAppearance {
    fn accent(&self) -> Option<u32> {
        self.accent.lock().ok().and_then(|g| *g)
    }

    fn high_contrast(&self) -> Option<SystemColors> {
        self.high_contrast.lock().ok().and_then(|g| *g)
    }
}

pub struct AppState {
    pub backend: Arc<dyn Backend>,
    pub task_hub: TaskHub,
    pub appearance: Arc<dyn SystemAppearance>,
    pub preferred_scheme: Scheme,
    pub accent_rgb: u32,
    pub install_in_progress: bool,
}

impl Global for AppState {}

impl AppState {
    pub fn new_default() -> Self {
        Self {
            backend: Arc::new(FakeBackend::new()),
            task_hub: TaskHub::new(),
            appearance: Arc::new(FakeSystemAppearance::new(Some(DEFAULT_ACCENT_RGB), None)),
            preferred_scheme: Scheme::Light,
            accent_rgb: DEFAULT_ACCENT_RGB,
            install_in_progress: false,
        }
    }

    pub fn build_tokens(&self) -> Tokens {
        if let Some(hc) = self.appearance.high_contrast() {
            return Tokens::high_contrast(hc);
        }
        let accent = rgb_hex(self.appearance.accent().unwrap_or(self.accent_rgb));
        match self.preferred_scheme {
            Scheme::Light => Tokens::light(accent),
            Scheme::Dark => Tokens::dark(accent),
            Scheme::HighContrast => Tokens::high_contrast(SystemColors::default()),
        }
    }

    pub fn apply_appearance(cx: &mut App) {
        let tokens = cx.global::<AppState>().build_tokens();
        mt_ui::apply(tokens, cx);
    }
}
