use gpui_kit::{Background, Hsla, linear_color_stop, linear_gradient, rgba};

/// 默认强调色回落值（DESIGN.md / FOUNDATION §3.2）。
pub const DEFAULT_ACCENT_RGB: u32 = 0x0067C0;

/// 预设色块定义（所有十六进制字面量统一收口在 `tokens.rs`）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ColorPreset {
    pub name: &'static str,
    pub hex: &'static str,
    pub rgb: u32,
}

/// 设置页强调色 6 个预设（对齐 `SettingsPage.xaml`）。
pub const ACCENT_PRESETS: [ColorPreset; 6] = [
    ColorPreset {
        name: "默认蓝",
        hex: "#0078D4",
        rgb: 0x0078D4,
    },
    ColorPreset {
        name: "翡翠绿",
        hex: "#0F7B6C",
        rgb: 0x0F7B6C,
    },
    ColorPreset {
        name: "活力橙",
        hex: "#FF6B35",
        rgb: 0xFF6B35,
    },
    ColorPreset {
        name: "紫罗兰",
        hex: "#8B5CF6",
        rgb: 0x8B5CF6,
    },
    ColorPreset {
        name: "玫瑰红",
        hex: "#E11D48",
        rgb: 0xE11D48,
    },
    ColorPreset {
        name: "琥珀黄",
        hex: "#EAB308",
        rgb: 0xEAB308,
    },
];

/// 照片拼图画布背景 4 个快捷预设色。
pub const CANVAS_BG_PRESETS: [ColorPreset; 4] = [
    ColorPreset {
        name: "纯白",
        hex: "#FFFFFF",
        rgb: 0xFFFFFF,
    },
    ColorPreset {
        name: "纯黑",
        hex: "#000000",
        rgb: 0x000000,
    },
    ColorPreset {
        name: "浅灰",
        hex: "#F3F4F6",
        rgb: 0xF3F4F6,
    },
    ColorPreset {
        name: "暗炭",
        hex: "#18181B",
        rgb: 0x18181B,
    },
];

/// 解析 `#RRGGBB` 或 `RRGGBB` 十六进制颜色字符串为 24 位 RGB 整数。
pub fn parse_hex_rgb(raw: &str) -> Option<u32> {
    let s = raw.trim().trim_start_matches('#');
    if s.len() != 6 || !s.chars().all(|c| c.is_ascii_hexdigit()) {
        return None;
    }
    u32::from_str_radix(s, 16).ok()
}

/// 将 24 位 RGB 转为规范 `#RRGGBB` 大写字符串。
pub fn format_hex_rgb(rgb24: u32) -> String {
    format!("#{:06X}", rgb24 & 0x00FF_FFFF)
}

/// 唯一允许将 `#AARRGGBB` 转为 GPUI `Hsla` 的入口（GPUI `rgba()` 接收 `0xRRGGBBAA`）。
pub fn argb(value: u32) -> Hsla {
    let a = (value >> 24) & 0xFF;
    let rgb = value & 0x00FF_FFFF;
    rgba((rgb << 8) | a).into()
}

/// 照片拼版/深色舞台固定黑色画布底色（原版 compare 基线的黑色画布）。
pub fn dark_canvas() -> Hsla {
    argb(0xFF0B_0B0E)
}

/// 将 24 位 `0xRRGGBB` 转为不透明 `Hsla`。
pub fn rgb_hex(rgb24: u32) -> Hsla {
    argb(0xFF00_0000 | (rgb24 & 0x00FF_FFFF))
}

/// 在 sRGB 通道空间线性混合两种颜色，用于强调色悬停/键帽派生（FOUNDATION §3.2）。
pub fn mix_srgb(base: Hsla, target: Hsla, amount: f32) -> Hsla {
    let t = amount.clamp(0.0, 1.0);
    let a = base.to_rgb();
    let b = target.to_rgb();
    let r = (a.r + (b.r - a.r) * t).clamp(0.0, 1.0);
    let g = (a.g + (b.g - a.g) * t).clamp(0.0, 1.0);
    let bl = (a.b + (b.b - a.b) * t).clamp(0.0, 1.0);
    let alpha = (a.a + (b.a - a.a) * t).clamp(0.0, 1.0);
    let ru = (r * 255.0).round() as u32;
    let gu = (g * 255.0).round() as u32;
    let bu = (bl * 255.0).round() as u32;
    let au = (alpha * 255.0).round() as u32;
    rgba((ru << 24) | (gu << 16) | (bu << 8) | au).into()
}

/// 计算 WCAG 相对亮度（0.0..=1.0），用于决定 `text.on_accent`（阈值 0.179）。
pub fn relative_luminance(color: Hsla) -> f32 {
    fn linearize(c: f32) -> f32 {
        if c <= 0.03928 {
            c / 12.92
        } else {
            ((c + 0.055) / 1.055).powf(2.4)
        }
    }
    let c = color.to_rgb();
    0.2126 * linearize(c.r) + 0.7152 * linearize(c.g) + 0.0722 * linearize(c.b)
}

/// 窗口底色亮度读数（0..=255，用于自动化断言浅色 > 220、深色 < 40）。
pub fn perceived_brightness_255(color: Hsla) -> f32 {
    let c = color.to_rgb();
    (0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b) * 255.0
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Scheme {
    Light,
    Dark,
    HighContrast,
}

/// 自上而下两档渐变（T4 已定保留；高对比时 top == bottom 退化为纯色）。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct GradientPair {
    pub top: Hsla,
    pub bottom: Hsla,
}

impl GradientPair {
    pub const fn new(top: Hsla, bottom: Hsla) -> Self {
        Self { top, bottom }
    }

    pub const fn solid(color: Hsla) -> Self {
        Self {
            top: color,
            bottom: color,
        }
    }

    pub fn to_background(self) -> Background {
        if self.top == self.bottom {
            self.top.into()
        } else {
            linear_gradient(
                180.0,
                linear_color_stop(self.top, 0.0),
                linear_color_stop(self.bottom, 1.0),
            )
        }
    }
}

/// Windows 高对比系统色输入。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SystemColors {
    pub window: Hsla,
    pub window_text: Hsla,
    pub button_face: Hsla,
    pub highlight: Hsla,
    pub highlight_text: Hsla,
    pub gray_text: Hsla,
}

impl Default for SystemColors {
    fn default() -> Self {
        // 典型 Windows 高对比黑主题预设，供预览与无头测试使用。
        Self {
            window: argb(0xFF00_0000),
            window_text: argb(0xFFFF_FFFF),
            button_face: argb(0xFF00_0000),
            highlight: argb(0xFF1A_EBFF),
            highlight_text: argb(0xFF00_0000),
            gray_text: argb(0xFF3F_F23F),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Surface {
    pub window: Hsla,
    pub card: Hsla,
    pub inset: Hsla,
    pub recessed: Hsla,
    pub control: Hsla,
    pub toast: Hsla,
    pub media_stage: Hsla,
    pub hover: Hsla,
    pub pressed: Hsla,
    pub overlay: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TextColors {
    pub primary: Hsla,
    pub secondary: Hsla,
    pub tertiary: Hsla,
    pub on_accent: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Borders {
    pub subtle: Hsla,
    pub normal: Hsla,
    pub strong: Hsla,
    pub toast: Hsla,
    pub media_rim: Hsla,
    pub media_empty: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Actions {
    pub primary: Hsla,
    pub primary_hover: Hsla,
    pub primary_pressed: Hsla,
    pub on_primary: Hsla,
    pub caption_close: Hsla,
    pub caption_close_pressed: Hsla,
    pub on_caption_close: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ControlSurfaces {
    pub primary: GradientPair,
    pub primary_hover: GradientPair,
    pub primary_pressed: GradientPair,
    pub button: GradientPair,
    pub button_hover: GradientPair,
    pub button_pressed: GradientPair,
    pub segment_active: GradientPair,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StatusColors {
    pub success: Hsla,
    pub success_subtle: Hsla,
    pub success_border: Hsla,
    pub warning: Hsla,
    pub warning_subtle: Hsla,
    pub warning_border: Hsla,
    pub error: Hsla,
    pub error_subtle: Hsla,
    pub error_border: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct NoticeColors {
    pub info: Hsla,
    pub success: Hsla,
    pub warning: Hsla,
    pub error: Hsla,
    pub info_icon: Hsla,
    pub success_icon: Hsla,
    pub warning_icon: Hsla,
    pub error_icon: Hsla,
    pub border: Hsla,
    pub message: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TopBarColors {
    pub capsule: Hsla,
    pub capsule_hover: Hsla,
    pub capsule_pressed: Hsla,
    pub active_pill: Hsla,
    pub active_pill_border: Hsla,
    pub item_hover: Hsla,
    pub item_pressed: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SliderColors {
    pub track: Hsla,
    pub track_hover: Hsla,
    pub fill: Hsla,
    pub fill_hover: Hsla,
    pub thumb: Hsla,
    pub thumb_hover: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct DarkroomColors {
    pub overlay: Hsla,
    pub overlay_soft: Hsla,
    pub border: Hsla,
    pub wipe_line: Hsla,
    pub wipe_shadow: Hsla,
    pub text_primary: Hsla,
    pub text_secondary: Hsla,
    pub checker: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CategoryColors {
    pub horizontal: Hsla,
    pub vertical: Hsla,
    pub square: Hsla,
    pub image: Hsla,
    pub review: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ScopeColors {
    pub luma: Hsla,
    pub chroma: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct HomeColors {
    pub tile_hover: Hsla,
    pub tile_pressed: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct KeycapColors {
    pub top: Hsla,
    pub bottom: Hsla,
    pub side: Hsla,
    pub accent_top: Hsla,
    pub accent_side: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AccentColors {
    pub base: Hsla,
    /// 用于深/浅背景上的可读强调文字与图标色（对应 WinUI `SystemAccentColorLight3` / `Dark2`）。
    pub text: Hsla,
    pub subtle: Hsla,
    pub border: Hsla,
    pub hover: Hsla,
    pub pressed: Hsla,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Tokens {
    pub scheme: Scheme,
    pub surface: Surface,
    pub text: TextColors,
    pub border: Borders,
    pub action: Actions,
    pub control: ControlSurfaces,
    pub status: StatusColors,
    pub notice: NoticeColors,
    pub topbar: TopBarColors,
    pub slider: SliderColors,
    pub darkroom: DarkroomColors,
    pub category: CategoryColors,
    pub scope: ScopeColors,
    pub home: HomeColors,
    pub keycap: KeycapColors,
    pub accent: AccentColors,
}

impl Tokens {
    fn derive_accent(base: Hsla, dark: bool) -> (AccentColors, Hsla, Hsla, Hsla) {
        let white = argb(0xFFFF_FFFF);
        let black = argb(0xFF00_0000);
        let hover = if dark {
            mix_srgb(base, white, 0.06)
        } else {
            mix_srgb(base, black, 0.06)
        };
        let pressed = base.opacity(0.80);
        let on_accent = if relative_luminance(base) > 0.179 {
            black
        } else {
            white
        };
        let lum = relative_luminance(base);
        let text = if dark {
            if lum < 0.25 {
                mix_srgb(base, white, 0.58)
            } else {
                base
            }
        } else if lum > 0.45 {
            mix_srgb(base, black, 0.38)
        } else {
            base
        };
        let keycap_accent_top = mix_srgb(base, white, 0.16);
        let keycap_accent_side = mix_srgb(base, black, 0.50);
        (
            AccentColors {
                base,
                text,
                subtle: base.opacity(0.08),
                border: base.opacity(0.45),
                hover,
                pressed,
            },
            on_accent,
            keycap_accent_top,
            keycap_accent_side,
        )
    }

    pub fn light(accent_color: Hsla) -> Self {
        let (accent, on_accent, keycap_accent_top, keycap_accent_side) =
            Self::derive_accent(accent_color, false);
        Self {
            scheme: Scheme::Light,
            surface: Surface {
                window: argb(0xFFF3_F4F6),
                card: argb(0xFFFF_FFFF),
                inset: argb(0xFFF7_F7FA),
                recessed: argb(0xFFE9_EBEF),
                control: argb(0xFFEE_EFF3),
                toast: argb(0xFFFF_FFFF),
                media_stage: argb(0xFFF3_F4F6),
                hover: argb(0x0A09_090B),
                pressed: argb(0x1409_090B),
                overlay: argb(0x7009_090B),
            },
            text: TextColors {
                primary: argb(0xFF09_090B),
                secondary: argb(0xFF3F_3F46),
                tertiary: argb(0xFF63_636E),
                on_accent,
            },
            border: Borders {
                subtle: argb(0xFFEC_ECF0),
                normal: argb(0xFFE2_E2E8),
                strong: argb(0xFFC8_C8D2),
                toast: argb(0xFFD8_D8E0),
                media_rim: argb(0x1C09_090B),
                media_empty: argb(0xFFD4_D4DC),
            },
            action: Actions {
                primary: argb(0xFF09_090B),
                primary_hover: argb(0xFF27_272A),
                primary_pressed: argb(0xFF3F_3F46),
                on_primary: argb(0xFFFA_FAFA),
                caption_close: argb(0xFFDC_2626),
                caption_close_pressed: argb(0xFFB9_1C1C),
                on_caption_close: argb(0xFFFF_FFFF),
            },
            control: ControlSurfaces {
                primary: GradientPair::new(argb(0xFF24_242B), argb(0xFF11_1116)),
                primary_hover: GradientPair::new(argb(0xFF32_323B), argb(0xFF1E_1E25)),
                primary_pressed: GradientPair::new(argb(0xFF0B_0B0F), argb(0xFF1A_1A21)),
                button: GradientPair::new(argb(0xFFFF_FFFF), argb(0xFFF5_F5F8)),
                button_hover: GradientPair::new(argb(0xFFFF_FFFF), argb(0xFFEE_EEF3)),
                button_pressed: GradientPair::new(argb(0xFFEA_EAF0), argb(0xFFF3_F3F7)),
                segment_active: GradientPair::new(argb(0xFFFF_FFFF), argb(0xFFF8_F8FB)),
            },
            status: StatusColors {
                success: argb(0xFF16_A34A),
                success_subtle: argb(0xFF16_A34A).opacity(0.09),
                success_border: argb(0xFF16_A34A).opacity(0.28),
                warning: argb(0xFFD9_7706),
                warning_subtle: argb(0xFFD9_7706).opacity(0.09),
                warning_border: argb(0xFFD9_7706).opacity(0.28),
                error: argb(0xFFDC_2626),
                error_subtle: argb(0xFFDC_2626).opacity(0.09),
                error_border: argb(0xFFDC_2626).opacity(0.28),
            },
            notice: NoticeColors {
                info: argb(0xFFF4_F6FA),
                success: argb(0xFFF0_FDF4),
                warning: argb(0xFFFF_F8E6),
                error: argb(0xFFFE_F2F2),
                info_icon: argb(0xFF25_63EB),
                success_icon: argb(0xFF16_A34A),
                warning_icon: argb(0xFFD9_7706),
                error_icon: argb(0xFFDC_2626),
                border: argb(0xFFE2_E2E8),
                message: argb(0xFF27_272A),
            },
            topbar: TopBarColors {
                capsule: argb(0xD9FF_FFFF),
                capsule_hover: argb(0xEBFF_FFFF),
                capsule_pressed: argb(0xF0EA_EAF0),
                active_pill: argb(0xF2FF_FFFF),
                active_pill_border: argb(0x2409_090B),
                item_hover: argb(0x1209_090B),
                item_pressed: argb(0x1F09_090B),
            },
            slider: SliderColors {
                track: argb(0xFFE4_E4E7),
                track_hover: argb(0xFFD4_D4D8),
                fill: argb(0xFF09_090B),
                fill_hover: accent.base,
                thumb: argb(0xFF09_090B),
                thumb_hover: accent.base,
            },
            darkroom: DarkroomColors {
                overlay: argb(0xCC09_090B),
                overlay_soft: argb(0xC809_090B),
                border: argb(0x38FF_FFFF),
                wipe_line: argb(0xE6FF_FFFF),
                wipe_shadow: argb(0x6609_090B),
                text_primary: argb(0xFFF4_F4F6),
                text_secondary: argb(0xFFD4_D4D8),
                checker: argb(0xFF50_535C),
            },
            category: CategoryColors {
                horizontal: argb(0xFF5A_626D),
                vertical: accent.base,
                square: argb(0xFF10_B981),
                image: argb(0xFF7C_8CFF),
                review: argb(0xFFD9_7706),
            },
            scope: ScopeColors {
                luma: argb(0xFF52_525E),
                chroma: argb(0xFF0D_9488),
            },
            home: HomeColors {
                tile_hover: argb(0xFFFF_FFFF),
                tile_pressed: argb(0xFFF7_F8FA),
            },
            keycap: KeycapColors {
                top: argb(0xFFFF_FFFF),
                bottom: argb(0xFFF4_F4F6),
                side: argb(0xFFD4_D4D8),
                accent_top: keycap_accent_top,
                accent_side: keycap_accent_side,
            },
            accent,
        }
    }

    pub fn dark(accent_color: Hsla) -> Self {
        let (accent, on_accent, keycap_accent_top, keycap_accent_side) =
            Self::derive_accent(accent_color, true);
        Self {
            scheme: Scheme::Dark,
            surface: Surface {
                window: argb(0xFF0C_0C0E),
                card: argb(0xFF14_141A),
                inset: argb(0xFF19_1920),
                recessed: argb(0xFF0E_0E13),
                control: argb(0xFF20_2029),
                toast: argb(0xFF18_181F),
                media_stage: argb(0xFF0C_0C0E),
                hover: argb(0x10FF_FFFF),
                pressed: argb(0x1AFF_FFFF),
                overlay: argb(0x8C09_090B),
            },
            text: TextColors {
                primary: argb(0xFFFA_FAFA),
                secondary: argb(0xFFD4_D4D8),
                tertiary: argb(0xFF9E_9EA9),
                on_accent,
            },
            border: Borders {
                subtle: argb(0xFF1B_1B20),
                normal: argb(0xFF24_242E),
                strong: argb(0xFF36_3643),
                toast: argb(0xFF34_3440),
                media_rim: argb(0x24FF_FFFF),
                media_empty: argb(0xFF28_2833),
            },
            action: Actions {
                primary: argb(0xFFFA_FAFA),
                primary_hover: argb(0xFFE4_E4E7),
                primary_pressed: argb(0xFFD4_D4D8),
                on_primary: argb(0xFF09_090B),
                caption_close: argb(0xFFDC_2626),
                caption_close_pressed: argb(0xFFB9_1C1C),
                on_caption_close: argb(0xFFFF_FFFF),
            },
            control: ControlSurfaces {
                primary: GradientPair::new(argb(0xFFF5_F5F8), argb(0xFFE3_E3EA)),
                primary_hover: GradientPair::new(argb(0xFFFF_FFFF), argb(0xFFEE_EEF3)),
                primary_pressed: GradientPair::new(argb(0xFFD4_D4DD), argb(0xFFE2_E2EA)),
                button: GradientPair::new(argb(0xFF22_222B), argb(0xFF1A_1A22)),
                button_hover: GradientPair::new(argb(0xFF2A_2A35), argb(0xFF21_212A)),
                button_pressed: GradientPair::new(argb(0xFF14_141A), argb(0xFF19_1920)),
                segment_active: GradientPair::new(argb(0xFF27_2732), argb(0xFF1E_1E27)),
            },
            status: StatusColors {
                success: argb(0xFF4A_DE80),
                success_subtle: argb(0xFF4A_DE80).opacity(0.10),
                success_border: argb(0xFF4A_DE80).opacity(0.28),
                warning: argb(0xFFFB_BF24),
                warning_subtle: argb(0xFFFB_BF24).opacity(0.10),
                warning_border: argb(0xFFFB_BF24).opacity(0.28),
                error: argb(0xFFF8_7171),
                error_subtle: argb(0xFFF8_7171).opacity(0.10),
                error_border: argb(0xFFF8_7171).opacity(0.28),
            },
            notice: NoticeColors {
                info: argb(0xFF18_1A22),
                success: argb(0xFF13_261B),
                warning: argb(0xFF29_2112),
                error: argb(0xFF2B_1618),
                info_icon: argb(0xFF60_A5FA),
                success_icon: argb(0xFF4A_DE80),
                warning_icon: argb(0xFFFB_BF24),
                error_icon: argb(0xFFF8_7171),
                border: argb(0xFF2D_2D38),
                message: argb(0xFFE4_E4E7),
            },
            topbar: TopBarColors {
                capsule: argb(0xCC14_1418),
                capsule_hover: argb(0xDE22_222A),
                capsule_pressed: argb(0xE80E_0E13),
                active_pill: argb(0x28FF_FFFF),
                active_pill_border: argb(0x3CFF_FFFF),
                item_hover: argb(0x1CFF_FFFF),
                item_pressed: argb(0x2AFF_FFFF),
            },
            slider: SliderColors {
                track: argb(0xFF27_272E),
                track_hover: argb(0xFF32_323B),
                fill: argb(0xFFFA_FAFA),
                fill_hover: accent.base,
                thumb: argb(0xFFFA_FAFA),
                thumb_hover: accent.base,
            },
            darkroom: DarkroomColors {
                overlay: argb(0xCC09_090B),
                overlay_soft: argb(0xC809_090B),
                border: argb(0x38FF_FFFF),
                wipe_line: argb(0xE6FF_FFFF),
                wipe_shadow: argb(0x8009_090B),
                text_primary: argb(0xFFF4_F4F6),
                text_secondary: argb(0xFFD4_D4D8),
                checker: argb(0xFF50_535C),
            },
            category: CategoryColors {
                horizontal: argb(0xFFD9_DEE7),
                vertical: accent.base,
                square: argb(0xFF10_B981),
                image: argb(0xFF7C_8CFF),
                review: argb(0xFFFB_BF24),
            },
            scope: ScopeColors {
                luma: argb(0xFFD4_D4DC),
                chroma: argb(0xFF38_BDF8),
            },
            home: HomeColors {
                tile_hover: argb(0xFF1A_1A23),
                tile_pressed: argb(0xFF10_1015),
            },
            keycap: KeycapColors {
                top: argb(0xFF22_2228),
                bottom: argb(0xFF18_181C),
                side: argb(0xFF09_090B),
                accent_top: keycap_accent_top,
                accent_side: keycap_accent_side,
            },
            accent,
        }
    }

    /// 高对比映射（含 T8 定版：滑杆轨道 WindowText，填充/旋钮 Highlight，提示图标 WindowText）。
    pub fn high_contrast(sys: SystemColors) -> Self {
        let accent = AccentColors {
            base: sys.highlight,
            text: sys.highlight,
            subtle: sys.highlight.opacity(0.08),
            border: sys.highlight.opacity(0.45),
            hover: sys.highlight,
            pressed: sys.highlight,
        };
        Self {
            scheme: Scheme::HighContrast,
            surface: Surface {
                window: sys.window,
                card: sys.window,
                inset: sys.window,
                recessed: sys.window,
                control: sys.button_face,
                toast: sys.window,
                media_stage: sys.window,
                hover: sys.highlight,
                pressed: sys.highlight,
                overlay: sys.window,
            },
            text: TextColors {
                primary: sys.window_text,
                secondary: sys.window_text,
                tertiary: sys.gray_text,
                on_accent: sys.highlight_text,
            },
            border: Borders {
                subtle: sys.window_text,
                normal: sys.window_text,
                strong: sys.window_text,
                toast: sys.window_text,
                media_rim: sys.window_text,
                media_empty: sys.window_text,
            },
            action: Actions {
                primary: sys.highlight,
                primary_hover: sys.highlight,
                primary_pressed: sys.highlight,
                on_primary: sys.highlight_text,
                caption_close: sys.highlight,
                caption_close_pressed: sys.highlight,
                on_caption_close: sys.highlight_text,
            },
            control: ControlSurfaces {
                primary: GradientPair::solid(sys.highlight),
                primary_hover: GradientPair::solid(sys.highlight),
                primary_pressed: GradientPair::solid(sys.highlight),
                button: GradientPair::solid(sys.button_face),
                button_hover: GradientPair::solid(sys.highlight),
                button_pressed: GradientPair::solid(sys.highlight),
                segment_active: GradientPair::solid(sys.highlight),
            },
            status: StatusColors {
                success: sys.window_text,
                success_subtle: sys.window_text.opacity(0.08),
                success_border: sys.window_text.opacity(0.25),
                warning: sys.window_text,
                warning_subtle: sys.window_text.opacity(0.08),
                warning_border: sys.window_text.opacity(0.25),
                error: sys.window_text,
                error_subtle: sys.window_text.opacity(0.08),
                error_border: sys.window_text.opacity(0.25),
            },
            notice: NoticeColors {
                info: sys.window,
                success: sys.window,
                warning: sys.window,
                error: sys.window,
                // T8 定版：提示图标全部用 WindowText
                info_icon: sys.window_text,
                success_icon: sys.window_text,
                warning_icon: sys.window_text,
                error_icon: sys.window_text,
                border: sys.window_text,
                message: sys.window_text,
            },
            topbar: TopBarColors {
                capsule: sys.button_face,
                capsule_hover: sys.highlight,
                capsule_pressed: sys.highlight,
                active_pill: sys.highlight,
                active_pill_border: sys.highlight,
                item_hover: sys.highlight,
                item_pressed: sys.highlight,
            },
            slider: SliderColors {
                // T8 定版：轨道 WindowText，填充和旋钮 Highlight
                track: sys.window_text,
                track_hover: sys.window_text,
                fill: sys.highlight,
                fill_hover: sys.highlight,
                thumb: sys.highlight,
                thumb_hover: sys.highlight,
            },
            darkroom: DarkroomColors {
                overlay: sys.window,
                overlay_soft: sys.window,
                border: sys.window_text,
                wipe_line: sys.highlight,
                wipe_shadow: sys.window,
                text_primary: sys.window_text,
                text_secondary: sys.window_text,
                checker: sys.button_face,
            },
            category: CategoryColors {
                horizontal: sys.window_text,
                vertical: sys.highlight,
                square: sys.window_text,
                image: sys.window_text,
                review: sys.window_text,
            },
            scope: ScopeColors {
                luma: sys.window_text,
                chroma: sys.highlight,
            },
            home: HomeColors {
                tile_hover: sys.highlight,
                tile_pressed: sys.highlight,
            },
            keycap: KeycapColors {
                top: sys.button_face,
                bottom: sys.button_face,
                side: sys.window_text,
                accent_top: sys.highlight,
                accent_side: sys.window_text,
            },
            accent,
        }
    }

    pub fn is_dark(&self) -> bool {
        match self.scheme {
            Scheme::Dark => true,
            Scheme::Light => false,
            Scheme::HighContrast => perceived_brightness_255(self.surface.window) < 128.0,
        }
    }
}

/// 字体族常量（FOUNDATION §3.4）。
pub mod fonts {
    pub const UI: &str = "Segoe UI Variable Text";
    pub const DISPLAY: &str = "Segoe UI Variable Display";
    pub const MONO: &str = "Cascadia Mono";
    pub const FALLBACK_ZH: &str = "Microsoft YaHei UI";
}

/// 间距常量（px）。
pub mod space {
    pub const XS: f32 = 4.0;
    pub const SM: f32 = 8.0;
    pub const MD: f32 = 16.0;
    pub const LG: f32 = 24.0;
    pub const XL: f32 = 32.0;
}

/// 圆角常量（px）。
pub mod radius {
    pub const TAG: f32 = 6.0;
    pub const COMPACT: f32 = 7.0;
    pub const CONTROL: f32 = 8.0;
    pub const INNER: f32 = 10.0;
    pub const CARD: f32 = 12.0;
    pub const DOCK_ITEM: f32 = 16.0;
    pub const CAPSULE: f32 = 20.0;
    pub const FULL: f32 = 9999.0;
}

/// 控件高度常量（px）。
pub mod height {
    pub const PROGRESS: f32 = 2.0;
    pub const TAG: f32 = 22.0;
    pub const SEGMENT: f32 = 26.0;
    pub const COMPACT: f32 = 28.0;
    pub const INPUT: f32 = 32.0;
    pub const BUTTON: f32 = 34.0;
    pub const DISCLOSURE: f32 = 36.0;
    pub const CTA: f32 = 38.0;
    pub const TOPBAR_CAPSULE: f32 = 40.0;
    pub const TOPBAR: f32 = 56.0;
}

/// 字号常量（px，T3 定版：正文不低于 12，元信息和角标保留现值）。
pub mod font_size {
    pub const GREETING: f32 = 26.0;
    pub const TITLE: f32 = 24.0;
    pub const COUNTER: f32 = 19.0;
    pub const CARD_TITLE: f32 = 15.0;
    pub const HOME_TITLE: f32 = 14.5;
    pub const BRAND: f32 = 14.0;
    pub const BODY: f32 = 13.5;
    pub const BUTTON: f32 = 13.0;
    pub const COMPACT: f32 = 12.5;
    pub const CAPTION: f32 = 12.0;
    pub const LABEL: f32 = 12.0;
    pub const META: f32 = 11.5;
    pub const BADGE: f32 = 11.0;
    pub const META_SMALL: f32 = 11.0;
    pub const MICRO: f32 = 10.5;
    pub const BADGE_SMALL: f32 = 10.0;
    pub const CANVAS_FLAG: f32 = 9.5;
    pub const KEYCAP_TAG: f32 = 8.5;
}

/// 行高常量（px，T11 定版：单行控件用控件高居中，多行正文用组件库默认）。
pub mod line_height {
    pub const TOAST: f32 = 19.0;
    pub const TOAST_SUBTITLE: f32 = 17.0;
}

/// 禁用透明度常量（DESIGN.md）。
pub mod opacity {
    pub const DISABLED_PRIMARY: f32 = 0.36;
    pub const DISABLED_SECONDARY: f32 = 0.38;
    pub const DISABLED_GHOST: f32 = 0.40;
    pub const DISABLED_INPUT: f32 = 0.45;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn light_and_dark_window_brightness_match_foundation_bounds() {
        let accent = rgb_hex(DEFAULT_ACCENT_RGB);
        let light = Tokens::light(accent);
        let dark = Tokens::dark(accent);
        assert!(
            perceived_brightness_255(light.surface.window) > 220.0,
            "light window brightness should exceed 220"
        );
        assert!(
            perceived_brightness_255(dark.surface.window) < 40.0,
            "dark window brightness should be below 40"
        );
    }

    #[test]
    fn accent_on_text_luminance_threshold_works() {
        let dark_blue = rgb_hex(0x0067C0);
        let light_yellow = rgb_hex(0xEAB308);
        let t_blue = Tokens::light(dark_blue);
        let t_yellow = Tokens::light(light_yellow);
        assert_eq!(t_blue.text.on_accent, argb(0xFFFF_FFFF));
        assert_eq!(t_yellow.text.on_accent, argb(0xFF00_0000));
    }

    #[test]
    fn accent_text_lifts_dark_system_accent_and_darkens_bright_light_accent() {
        // 办公室主机 Windows 10 深灰系统强调色（#4C4A48）在深色模式下必须提亮可读
        let storm_gray = rgb_hex(0x4C4A48);
        let dark_storm = Tokens::dark(storm_gray);
        assert!(
            relative_luminance(dark_storm.accent.text) > 0.25,
            "深色模式下深灰系统强调色文字必须提亮，实际 lum={}",
            relative_luminance(dark_storm.accent.text)
        );

        // 浅色模式下亮琥珀黄（#EAB308）作为前景文字必须压暗可读
        let bright_amber = rgb_hex(0xEAB308);
        let light_amber = Tokens::light(bright_amber);
        assert!(
            relative_luminance(light_amber.accent.text) < 0.35,
            "浅色模式下亮黄强调文字必须压暗，实际 lum={}",
            relative_luminance(light_amber.accent.text)
        );
    }

    #[test]
    fn high_contrast_t8_mapping_holds() {
        let sys = SystemColors::default();
        let hc = Tokens::high_contrast(sys);
        assert_eq!(hc.slider.track, sys.window_text);
        assert_eq!(hc.slider.fill, sys.highlight);
        assert_eq!(hc.slider.thumb, sys.highlight);
        assert_eq!(hc.notice.info_icon, sys.window_text);
        assert_eq!(hc.notice.error_icon, sys.window_text);
        assert_eq!(hc.control.primary.top, sys.highlight);
        assert_eq!(hc.control.primary.bottom, sys.highlight);
    }

    #[test]
    fn argb_converts_alpha_and_channels_accurately() {
        let c = argb(0x80FF_0000).to_rgb();
        assert!((c.r - 1.0).abs() < 0.01);
        assert!(c.g < 0.01);
        assert!(c.b < 0.01);
        assert!((c.a - (128.0 / 255.0)).abs() < 0.01);
    }
}
