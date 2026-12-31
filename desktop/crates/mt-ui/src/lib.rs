pub mod components;
pub mod icons;
pub mod layout;
pub mod motion;
pub mod theme;
pub mod tokens;

pub use components::*;
pub use icons::{Icon, svg_data_element};
pub use layout::{PageInsetSpec, PageInsets, SETTINGS_CONTENT_WIDTH, WidthClass};
pub use motion::{Curve, LoopKeyframe, LoopKeyframes, PRESS_OFFSET, apply_button_press};
pub use theme::{ActiveTokens, apply, apply_ui_font, init, sync_reduce_motion};
pub use tokens::{
    ACCENT_PRESETS, CANVAS_BG_PRESETS, ColorPreset, DEFAULT_ACCENT_RGB, GradientPair, Scheme,
    SystemColors, Tokens, argb, font_size, fonts, format_hex_rgb, height, line_height, opacity,
    parse_hex_rgb, perceived_brightness_255, radius, rgb_hex, space,
};

// Re-export stateful component types needed by pages without exposing gpui_kit::component directly.
pub use gpui_kit::UniformListScrollHandle;
pub use gpui_kit::component::input::{InputEvent, InputState};
pub use gpui_kit::component::scroll::ScrollableElement;
pub use gpui_kit::component::select::{SelectDelegate, SelectItem, SelectState};
