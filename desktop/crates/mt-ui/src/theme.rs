use crate::tokens::{Tokens, fonts, radius};
use gpui_kit::component::{Theme, ThemeMode};
use gpui_kit::{App, Global, px};

impl Global for Tokens {}

pub trait ActiveTokens {
    fn tokens(&self) -> &Tokens;
}

impl ActiveTokens for App {
    fn tokens(&self) -> &Tokens {
        self.global::<Tokens>()
    }
}

/// 将 `Tokens` 存入全局并同步映射到组件库 `Theme`（FOUNDATION §3.1 & §3.3）。
/// 顺序必须先 `Theme::change(mode)` 再 `Theme::update`，避免被组件库默认主题覆盖。
pub fn apply(tokens: Tokens, cx: &mut App) {
    let mode = if tokens.is_dark() {
        ThemeMode::Dark
    } else {
        ThemeMode::Light
    };
    Theme::change(mode, None, cx);

    Theme::update(cx, |theme| {
        theme.colors.background = tokens.surface.window;
        theme.colors.foreground = tokens.text.primary;

        // primary 管开关、复选框、单选、选中态（使用强调色）
        theme.colors.primary = tokens.accent.base;
        theme.colors.primary_hover = tokens.accent.hover;
        theme.colors.primary_active = tokens.accent.pressed;
        theme.colors.primary_foreground = tokens.text.on_accent;

        // button_primary 单独管主按钮（黑白对调，不走强调色）
        theme.colors.button_primary = tokens.action.primary;
        theme.colors.button_primary_hover = tokens.action.primary_hover;
        theme.colors.button_primary_active = tokens.action.primary_pressed;
        theme.colors.button_primary_foreground = tokens.action.on_primary;

        theme.colors.secondary = tokens.surface.control;
        theme.colors.secondary_hover = tokens.surface.hover;
        theme.colors.secondary_active = tokens.surface.pressed;
        theme.colors.secondary_foreground = tokens.text.primary;

        theme.colors.ring = tokens.accent.base;
        theme.colors.link = tokens.accent.base;
        theme.colors.link_hover = tokens.accent.hover;
        theme.colors.link_active = tokens.accent.pressed;
        theme.colors.progress_bar = tokens.accent.base;
        theme.colors.caret = tokens.text.primary;

        theme.colors.border = tokens.border.normal;
        theme.colors.input = tokens.border.normal;

        theme.colors.popover = tokens.surface.card;
        theme.colors.popover_foreground = tokens.text.primary;

        theme.colors.muted = tokens.surface.inset;
        theme.colors.muted_foreground = tokens.text.tertiary;

        // 组件库的 accent 是悬停底，不是系统强调色
        theme.colors.accent = tokens.surface.hover;
        theme.colors.accent_foreground = tokens.text.primary;

        theme.colors.switch = tokens.surface.control;
        theme.colors.switch_thumb = tokens.text.secondary;
        theme.colors.slider_bar = tokens.slider.fill;
        theme.colors.slider_thumb = tokens.slider.thumb;

        theme.colors.danger = tokens.status.error;
        theme.colors.danger_foreground = tokens.action.on_caption_close;
        theme.colors.success = tokens.status.success;
        theme.colors.warning = tokens.status.warning;
        theme.colors.info = tokens.notice.info_icon;

        theme.colors.selection = tokens.accent.base.opacity(0.30);
        theme.colors.overlay = tokens.surface.overlay;

        theme.colors.sidebar = tokens.surface.window;
        theme.colors.sidebar_border = tokens.border.subtle;
        theme.colors.sidebar_foreground = tokens.text.secondary;
        theme.colors.sidebar_accent = tokens.surface.hover;
        theme.colors.sidebar_accent_foreground = tokens.text.primary;
        theme.colors.sidebar_primary = tokens.accent.base;
        theme.colors.sidebar_primary_foreground = tokens.text.on_accent;

        theme.radius = px(radius::CONTROL);
        theme.radius_lg = px(radius::CARD);
        // 保持 16px 作为组件库 rem 基准，正文字号 13.5px 在窗口根节点显式设置
        theme.font_size = px(16.0);
        if theme.font_family.is_empty() {
            theme.font_family = fonts::UI.into();
        }
        theme.mono_font_family = fonts::MONO.into();
    });

    cx.set_global(tokens);
}

/// 更新界面字体（空字符串恢复默认 `Segoe UI Variable Text`）。
pub fn apply_ui_font(font_family: &str, cx: &mut App) {
    let trimmed = font_family.trim();
    let target = if trimmed.is_empty() {
        fonts::UI.to_string()
    } else {
        trimmed.to_string()
    };
    Theme::update(cx, |theme| {
        theme.font_family = target.into();
    });
}

/// 同步系统关闭动画设置到 GPUI（FOUNDATION §3.5）。
pub fn sync_reduce_motion(reduced: bool, cx: &mut App) {
    cx.set_reduce_motion(reduced);
}

/// 初始化 `mt-ui`（组件库 + 中文文案 + 默认浅色令牌）。
pub fn init(cx: &mut App) {
    gpui_kit::init(cx);
    gpui_kit::component::set_locale("zh-CN");
    let default_accent = crate::tokens::rgb_hex(crate::tokens::DEFAULT_ACCENT_RGB);
    apply(Tokens::light(default_accent), cx);
}
