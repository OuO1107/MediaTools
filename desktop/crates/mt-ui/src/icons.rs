use gpui_kit::component::Icon as KitIcon;
use gpui_kit::{Styled, px};

/// `mt-ui` 统一图标枚举（路径全部验证存在于 `gpui_kit::assets::AllAssets`）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Icon {
    // 11 个页面
    Home,
    Ingest,
    Sorter,
    Timeline,
    Lut,
    Watermark,
    PhotoLayout,
    FormatConvert,
    AssetParser,
    BossKey,
    Settings,
    // 顶栏与通用控件
    Search,
    ThemeToggle,
    SidebarToggle,
    Trash,
    History,
    ChevronDown,
    ChevronRight,
    Close,
    Check,
    Info,
    Success,
    Warning,
    Error,
    WindowMinimize,
    WindowMaximize,
    WindowRestore,
    WindowClose,
    Sun,
    Moon,
    Plus,
    Copy,
}

impl Icon {
    pub const fn path(self) -> &'static str {
        match self {
            Self::Home => "icons/house.svg",
            Self::Ingest => "icons/card-sim.svg",
            Self::Sorter => "icons/folder-open.svg",
            Self::Timeline => "icons/chart-gantt.svg",
            Self::Lut => "icons/blend.svg",
            Self::Watermark => "icons/stamp.svg",
            Self::PhotoLayout => "icons/layout-grid.svg",
            Self::FormatConvert => "icons/arrow-right-left.svg",
            Self::AssetParser => "icons/link.svg",
            Self::BossKey => "icons/keyboard.svg",
            Self::Settings => "icons/settings.svg",
            Self::Search => "icons/search.svg",
            Self::ThemeToggle => "icons/sun-moon.svg",
            Self::SidebarToggle => "icons/panel-left.svg",
            Self::Trash => "icons/trash.svg",
            Self::History => "icons/rotate-ccw-clock.svg",
            Self::ChevronDown => "icons/chevron-down.svg",
            Self::ChevronRight => "icons/chevron-right.svg",
            Self::Close => "icons/x.svg",
            Self::Check => "icons/check.svg",
            Self::Info => "icons/info.svg",
            Self::Success => "icons/circle-check.svg",
            Self::Warning => "icons/triangle-alert.svg",
            Self::Error => "icons/circle-x.svg",
            Self::WindowMinimize => "icons/window-minimize.svg",
            Self::WindowMaximize => "icons/window-maximize.svg",
            Self::WindowRestore => "icons/window-restore.svg",
            Self::WindowClose => "icons/window-close.svg",
            Self::Sun => "icons/sun.svg",
            Self::Moon => "icons/moon.svg",
            Self::Plus => "icons/plus.svg",
            Self::Copy => "icons/copy.svg",
        }
    }

    pub fn element(self, size_px: f32) -> KitIcon {
        KitIcon::default().path(self.path()).size(px(size_px))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use gpui_kit::AssetSource as _;
    use gpui_kit::assets::AllAssets;

    #[test]
    fn every_icon_exists_in_bundled_all_assets() {
        let all = [
            Icon::Home,
            Icon::Ingest,
            Icon::Sorter,
            Icon::Timeline,
            Icon::Lut,
            Icon::Watermark,
            Icon::PhotoLayout,
            Icon::FormatConvert,
            Icon::AssetParser,
            Icon::BossKey,
            Icon::Settings,
            Icon::Search,
            Icon::ThemeToggle,
            Icon::SidebarToggle,
            Icon::Trash,
            Icon::History,
            Icon::ChevronDown,
            Icon::ChevronRight,
            Icon::Close,
            Icon::Check,
            Icon::Info,
            Icon::Success,
            Icon::Warning,
            Icon::Error,
            Icon::WindowMinimize,
            Icon::WindowMaximize,
            Icon::WindowRestore,
            Icon::WindowClose,
            Icon::Sun,
            Icon::Moon,
            Icon::Plus,
            Icon::Copy,
        ];
        for icon in all {
            let loaded = AllAssets.load(icon.path());
            assert!(
                matches!(loaded, Ok(Some(_))),
                "图标 {:?} 路径 {} 在 AllAssets 中不存在",
                icon,
                icon.path()
            );
        }
    }
}
