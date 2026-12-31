use std::sync::Mutex;

/// Windows 高对比系统色（0xRRGGBB 整数，避免 `mt-platform` 反向依赖 `mt-ui`）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PlatformHighContrast {
    pub window: u32,
    pub window_text: u32,
    pub highlight: u32,
    pub highlight_text: u32,
    pub button_face: u32,
    pub button_text: u32,
    pub gray_text: u32,
}

impl Default for PlatformHighContrast {
    fn default() -> Self {
        Self {
            window: 0x000000,
            window_text: 0xFFFFFF,
            highlight: 0x1AEBFF,
            highlight_text: 0x000000,
            button_face: 0x000000,
            button_text: 0xFFFFFF,
            gray_text: 0x3FF23F,
        }
    }
}

/// FOUNDATION §4.6 系统外观能力抽象。
pub trait SystemAppearance: Send + Sync {
    /// 系统强调色（`0xRRGGBB`），未知返回 `None`。
    fn accent(&self) -> Option<u32>;
    /// 系统高对比色板；未开启高对比返回 `None`。
    fn high_contrast(&self) -> Option<PlatformHighContrast>;
    /// 系统应用主题偏好是否为浅色（`AppsUseLightTheme != 0`）。
    fn apps_use_light_theme(&self) -> bool;
    /// 系统是否关闭客户端区动画（true 表示减少动效）。
    fn reduce_motion(&self) -> bool;
}

pub struct FakeSystemAppearance {
    accent: Mutex<Option<u32>>,
    high_contrast: Mutex<Option<PlatformHighContrast>>,
    apps_use_light: Mutex<bool>,
    reduce_motion: Mutex<bool>,
}

impl Default for FakeSystemAppearance {
    fn default() -> Self {
        Self {
            accent: Mutex::new(Some(0x0067C0)),
            high_contrast: Mutex::new(None),
            apps_use_light: Mutex::new(true),
            reduce_motion: Mutex::new(false),
        }
    }
}

impl FakeSystemAppearance {
    pub fn new(accent: Option<u32>, high_contrast: Option<PlatformHighContrast>) -> Self {
        Self {
            accent: Mutex::new(accent),
            high_contrast: Mutex::new(high_contrast),
            apps_use_light: Mutex::new(true),
            reduce_motion: Mutex::new(false),
        }
    }

    pub fn set_accent(&self, accent: Option<u32>) {
        if let Ok(mut g) = self.accent.lock() {
            *g = accent;
        }
    }

    pub fn set_high_contrast(&self, hc: Option<PlatformHighContrast>) {
        if let Ok(mut g) = self.high_contrast.lock() {
            *g = hc;
        }
    }

    pub fn set_apps_use_light(&self, light: bool) {
        if let Ok(mut g) = self.apps_use_light.lock() {
            *g = light;
        }
    }

    pub fn set_reduce_motion(&self, reduce: bool) {
        if let Ok(mut g) = self.reduce_motion.lock() {
            *g = reduce;
        }
    }
}

impl SystemAppearance for FakeSystemAppearance {
    fn accent(&self) -> Option<u32> {
        self.accent.lock().ok().and_then(|g| *g)
    }

    fn high_contrast(&self) -> Option<PlatformHighContrast> {
        self.high_contrast.lock().ok().and_then(|g| *g)
    }

    fn apps_use_light_theme(&self) -> bool {
        self.apps_use_light.lock().map(|g| *g).unwrap_or(true)
    }

    fn reduce_motion(&self) -> bool {
        self.reduce_motion.lock().map(|g| *g).unwrap_or(false)
    }
}

#[cfg(windows)]
pub struct Win32SystemAppearance;

#[cfg(windows)]
fn colorref_to_rgb(colorref: u32) -> u32 {
    let r = colorref & 0xFF;
    let g = (colorref >> 8) & 0xFF;
    let b = (colorref >> 16) & 0xFF;
    (r << 16) | (g << 8) | b
}

#[cfg(windows)]
impl SystemAppearance for Win32SystemAppearance {
    fn accent(&self) -> Option<u32> {
        use winreg::RegKey;
        use winreg::enums::HKEY_CURRENT_USER;

        let hkcu = RegKey::predef(HKEY_CURRENT_USER);
        if let Ok(dwm) = hkcu.open_subkey(r"Software\Microsoft\Windows\DWM") {
            // AccentColor 存储为 0xAABBGGRR（COLORREF 字节序）
            if let Ok(abgr) = dwm.get_value::<u32, _>("AccentColor") {
                return Some(colorref_to_rgb(abgr));
            }
            // 回落 ColorizationColor（0xAARRGGBB）
            if let Ok(argb) = dwm.get_value::<u32, _>("ColorizationColor") {
                return Some(argb & 0x00FF_FFFF);
            }
        }
        None
    }

    fn high_contrast(&self) -> Option<PlatformHighContrast> {
        use windows::Win32::Graphics::Gdi::{
            COLOR_BTNFACE, COLOR_BTNTEXT, COLOR_GRAYTEXT, COLOR_HIGHLIGHT, COLOR_HIGHLIGHTTEXT,
            COLOR_WINDOW, COLOR_WINDOWTEXT, GetSysColor,
        };
        use windows::Win32::UI::Accessibility::{HCF_HIGHCONTRASTON, HIGHCONTRASTW};
        use windows::Win32::UI::WindowsAndMessaging::{
            SPI_GETHIGHCONTRAST, SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS, SystemParametersInfoW,
        };

        let mut hc = HIGHCONTRASTW {
            cbSize: std::mem::size_of::<HIGHCONTRASTW>() as u32,
            ..Default::default()
        };
        let ok = unsafe {
            SystemParametersInfoW(
                SPI_GETHIGHCONTRAST,
                hc.cbSize,
                Some((&mut hc as *mut HIGHCONTRASTW).cast()),
                SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0),
            )
            .is_ok()
        };
        if !ok
            || (hc.dwFlags & HCF_HIGHCONTRASTON)
                == windows::Win32::UI::Accessibility::HIGHCONTRASTW_FLAGS(0)
        {
            return None;
        }
        unsafe {
            Some(PlatformHighContrast {
                window: colorref_to_rgb(GetSysColor(COLOR_WINDOW)),
                window_text: colorref_to_rgb(GetSysColor(COLOR_WINDOWTEXT)),
                highlight: colorref_to_rgb(GetSysColor(COLOR_HIGHLIGHT)),
                highlight_text: colorref_to_rgb(GetSysColor(COLOR_HIGHLIGHTTEXT)),
                button_face: colorref_to_rgb(GetSysColor(COLOR_BTNFACE)),
                button_text: colorref_to_rgb(GetSysColor(COLOR_BTNTEXT)),
                gray_text: colorref_to_rgb(GetSysColor(COLOR_GRAYTEXT)),
            })
        }
    }

    fn apps_use_light_theme(&self) -> bool {
        use winreg::RegKey;
        use winreg::enums::HKEY_CURRENT_USER;

        let hkcu = RegKey::predef(HKEY_CURRENT_USER);
        if let Ok(key) =
            hkcu.open_subkey(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")
            && let Ok(val) = key.get_value::<u32, _>("AppsUseLightTheme")
        {
            return val != 0;
        }
        true
    }

    fn reduce_motion(&self) -> bool {
        use windows::Win32::UI::WindowsAndMessaging::{
            SPI_GETCLIENTAREAANIMATION, SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS, SystemParametersInfoW,
        };
        let mut enabled: i32 = 1;
        let ok = unsafe {
            SystemParametersInfoW(
                SPI_GETCLIENTAREAANIMATION,
                0,
                Some((&mut enabled as *mut i32).cast()),
                SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0),
            )
            .is_ok()
        };
        ok && enabled == 0
    }
}
