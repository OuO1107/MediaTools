pub mod asset_parser;
pub mod boss_key;
pub mod format_convert;
pub mod home;
pub mod ingest;
pub mod photo_layout;
pub mod settings;
pub mod sorter;
pub mod split_lut;
pub mod timeline;
pub mod watermark;

pub use asset_parser::AssetParserPage;
pub use boss_key::BossKeyPage;
pub use format_convert::FormatConvertPage;
pub use home::HomePage;
pub use ingest::IngestPage;
pub use photo_layout::PhotoLayoutPage;
pub use settings::SettingsPage;
pub use sorter::SorterPage;
pub use split_lut::SplitLutPage;
pub use timeline::TimelinePage;
pub use watermark::WatermarkPage;

use gpui_kit::{
    AnyElement, App, AppContext as _, Context, Entity, IntoElement as _, Render, SharedString,
    Window,
};
use mt_ui::{Icon, PageInsetSpec, layout};

/// 页面导航附带参数（如从首页或格式转换页直达设置页外部工具区，或跨页带入路径/批量拖入文件）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum NavParam {
    Section(SharedString),
    Path(SharedString),
    Paths(Vec<std::path::PathBuf>),
}

/// 11 个正式页面枚举，键名与旧 `settings.json` 的 `Shell.LastPage` 保持一致。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum PageId {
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
}

/// 导航顺序（坞、侧栏、切页方向，DESIGN.md「外壳」）。
pub const NAV_ORDER: [PageId; 11] = [
    PageId::Home,
    PageId::Ingest,
    PageId::Sorter,
    PageId::Timeline,
    PageId::Lut,
    PageId::Watermark,
    PageId::PhotoLayout,
    PageId::FormatConvert,
    PageId::AssetParser,
    PageId::BossKey,
    PageId::Settings,
];

/// 顶栏图标坞入口（10 项，设置走右侧齿轮圆钮）。
pub const DOCK_ORDER: [PageId; 10] = [
    PageId::Home,
    PageId::Ingest,
    PageId::Sorter,
    PageId::Timeline,
    PageId::Lut,
    PageId::Watermark,
    PageId::PhotoLayout,
    PageId::FormatConvert,
    PageId::AssetParser,
    PageId::BossKey,
];

/// T10 唯一落点：`Alt+1~9`、`Alt+0`、`Alt+-` 快捷键顺序（保持老用户习惯，与导航顺序分开）。
pub const SHORTCUT_ORDER: [PageId; 11] = [
    PageId::Home,
    PageId::Ingest,
    PageId::Sorter,
    PageId::Timeline,
    PageId::Lut,
    PageId::Watermark,
    PageId::BossKey,
    PageId::Settings,
    PageId::AssetParser,
    PageId::PhotoLayout,
    PageId::FormatConvert,
];

pub struct SidebarGroup {
    pub title: &'static str,
    pub pages: &'static [PageId],
}

pub const SIDEBAR_GROUPS: &[SidebarGroup] = &[
    SidebarGroup {
        title: "工作台",
        pages: &[PageId::Home, PageId::Ingest, PageId::Sorter],
    },
    SidebarGroup {
        title: "素材管线",
        pages: &[
            PageId::Timeline,
            PageId::Lut,
            PageId::Watermark,
            PageId::PhotoLayout,
            PageId::FormatConvert,
            PageId::AssetParser,
        ],
    },
    SidebarGroup {
        title: "辅助工具",
        pages: &[PageId::BossKey],
    },
];

impl PageId {
    pub const fn key(self) -> &'static str {
        match self {
            Self::Home => "home",
            Self::Ingest => "ingest",
            Self::Sorter => "sorter",
            Self::Timeline => "timeline",
            Self::Lut => "lut",
            Self::Watermark => "watermark",
            Self::PhotoLayout => "photolayout",
            Self::FormatConvert => "convert",
            Self::AssetParser => "assetparser",
            Self::BossKey => "bosskey",
            Self::Settings => "settings",
        }
    }

    pub fn from_key(key: &str) -> Option<Self> {
        NAV_ORDER
            .into_iter()
            .find(|p| p.key().eq_ignore_ascii_case(key))
    }

    pub const fn title(self) -> &'static str {
        match self {
            Self::Home => "概览",
            Self::Ingest => "收卡台",
            Self::Sorter => "素材整理",
            Self::Timeline => "时间线转换",
            Self::Lut => "分离 LUT",
            Self::Watermark => "批量水印",
            Self::PhotoLayout => "照片拼版",
            Self::FormatConvert => "格式转换",
            Self::AssetParser => "媒体解析",
            Self::BossKey => "老板键",
            Self::Settings => "设置",
        }
    }

    pub const fn icon(self) -> Icon {
        match self {
            Self::Home => Icon::Home,
            Self::Ingest => Icon::Ingest,
            Self::Sorter => Icon::Sorter,
            Self::Timeline => Icon::Timeline,
            Self::Lut => Icon::Lut,
            Self::Watermark => Icon::Watermark,
            Self::PhotoLayout => Icon::PhotoLayout,
            Self::FormatConvert => Icon::FormatConvert,
            Self::AssetParser => Icon::AssetParser,
            Self::BossKey => Icon::BossKey,
            Self::Settings => Icon::Settings,
        }
    }

    pub const fn automation_id(self) -> &'static str {
        match self {
            Self::Home => "NavHome",
            Self::Ingest => "NavIngest",
            Self::Sorter => "NavSorter",
            Self::Timeline => "NavTimeline",
            Self::Lut => "NavLut",
            Self::Watermark => "NavWatermark",
            Self::PhotoLayout => "NavPhotoLayout",
            Self::FormatConvert => "NavFormatConvert",
            Self::AssetParser => "NavAssetParser",
            Self::BossKey => "NavBossKey",
            Self::Settings => "NavSettings",
        }
    }

    pub const fn shortcut_label(self) -> &'static str {
        match self {
            Self::Home => "Alt+1",
            Self::Ingest => "Alt+2",
            Self::Sorter => "Alt+3",
            Self::Timeline => "Alt+4",
            Self::Lut => "Alt+5",
            Self::Watermark => "Alt+6",
            Self::BossKey => "Alt+7",
            Self::Settings => "Alt+8",
            Self::AssetParser => "Alt+9",
            Self::PhotoLayout => "Alt+0",
            Self::FormatConvert => "Alt+-",
        }
    }

    pub const fn insets(self) -> PageInsetSpec {
        match self {
            Self::Home => layout::HOME_INSETS,
            Self::Ingest => layout::INGEST_INSETS,
            Self::Sorter => layout::SORTER_INSETS,
            Self::Timeline => layout::TIMELINE_INSETS,
            Self::Lut => layout::LUT_INSETS,
            Self::Watermark => layout::WATERMARK_INSETS,
            Self::PhotoLayout => layout::PHOTOLAYOUT_INSETS,
            Self::FormatConvert => layout::FORMAT_CONVERT_INSETS,
            Self::AssetParser => layout::ASSET_PARSER_INSETS,
            Self::BossKey => layout::BOSSKEY_INSETS,
            Self::Settings => layout::SETTINGS_INSETS,
        }
    }

    pub fn nav_index(self) -> usize {
        NAV_ORDER.iter().position(|&p| p == self).unwrap_or(0)
    }
}

pub trait StudioPage: Render {
    fn on_enter(&mut self, _param: Option<NavParam>, _window: &mut Window, _cx: &mut Context<Self>)
    where
        Self: Sized,
    {
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>)
    where
        Self: Sized,
    {
    }

    fn blocks_shell_shortcuts(&self, _cx: &App) -> bool {
        false
    }
}

/// 外壳页面槽位：首次打开按页面类型懒创建并长驻，切页不重建实体。
#[derive(Clone)]
pub enum PageSlot {
    Home(Entity<HomePage>),
    Ingest(Entity<IngestPage>),
    Sorter(Entity<SorterPage>),
    Timeline(Entity<TimelinePage>),
    SplitLut(Entity<SplitLutPage>),
    Watermark(Entity<WatermarkPage>),
    BossKey(Entity<BossKeyPage>),
    FormatConvert(Entity<FormatConvertPage>),
    Settings(Entity<SettingsPage>),
    PhotoLayout(Entity<PhotoLayoutPage>),
    AssetParser(Entity<AssetParserPage>),
}

impl PageSlot {
    pub fn create(page: PageId, window: &mut Window, cx: &mut App) -> Self {
        match page {
            PageId::Home => Self::Home(cx.new(|cx| HomePage::new(window, cx))),
            PageId::Ingest => Self::Ingest(cx.new(|cx| IngestPage::new(window, cx))),
            PageId::Sorter => Self::Sorter(cx.new(|cx| SorterPage::new(window, cx))),
            PageId::Timeline => Self::Timeline(cx.new(|cx| TimelinePage::new(window, cx))),
            PageId::Lut => Self::SplitLut(cx.new(|cx| SplitLutPage::new(window, cx))),
            PageId::Watermark => Self::Watermark(cx.new(|cx| WatermarkPage::new(window, cx))),
            PageId::BossKey => Self::BossKey(cx.new(|cx| BossKeyPage::new(window, cx))),
            PageId::FormatConvert => {
                Self::FormatConvert(cx.new(|cx| FormatConvertPage::new(window, cx)))
            }
            PageId::Settings => Self::Settings(cx.new(|cx| SettingsPage::new(window, cx))),
            PageId::PhotoLayout => Self::PhotoLayout(cx.new(|cx| PhotoLayoutPage::new(window, cx))),
            PageId::AssetParser => Self::AssetParser(cx.new(|cx| AssetParserPage::new(window, cx))),
        }
    }

    pub fn on_enter(&self, param: Option<NavParam>, window: &mut Window, cx: &mut App) {
        match self {
            Self::Home(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Ingest(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Sorter(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Timeline(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::SplitLut(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Watermark(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::BossKey(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::FormatConvert(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Settings(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::PhotoLayout(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::AssetParser(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
        }
    }

    pub fn on_leave(&self, cx: &mut App) {
        match self {
            Self::Home(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Ingest(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Sorter(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Timeline(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::SplitLut(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Watermark(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::BossKey(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::FormatConvert(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Settings(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::PhotoLayout(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::AssetParser(e) => e.update(cx, |p, cx| p.on_leave(cx)),
        }
    }

    pub fn blocks_shell_shortcuts(&self, cx: &App) -> bool {
        match self {
            Self::Home(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Ingest(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Sorter(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Timeline(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::SplitLut(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Watermark(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::BossKey(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::FormatConvert(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Settings(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::PhotoLayout(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::AssetParser(e) => e.read(cx).blocks_shell_shortcuts(cx),
        }
    }

    pub fn entity_id(&self) -> gpui_kit::EntityId {
        match self {
            Self::Home(e) => e.entity_id(),
            Self::Ingest(e) => e.entity_id(),
            Self::Sorter(e) => e.entity_id(),
            Self::Timeline(e) => e.entity_id(),
            Self::SplitLut(e) => e.entity_id(),
            Self::Watermark(e) => e.entity_id(),
            Self::BossKey(e) => e.entity_id(),
            Self::FormatConvert(e) => e.entity_id(),
            Self::Settings(e) => e.entity_id(),
            Self::PhotoLayout(e) => e.entity_id(),
            Self::AssetParser(e) => e.entity_id(),
        }
    }

    pub fn into_any_element(self) -> AnyElement {
        match self {
            Self::Home(e) => e.into_any_element(),
            Self::Ingest(e) => e.into_any_element(),
            Self::Sorter(e) => e.into_any_element(),
            Self::Timeline(e) => e.into_any_element(),
            Self::SplitLut(e) => e.into_any_element(),
            Self::Watermark(e) => e.into_any_element(),
            Self::BossKey(e) => e.into_any_element(),
            Self::FormatConvert(e) => e.into_any_element(),
            Self::Settings(e) => e.into_any_element(),
            Self::PhotoLayout(e) => e.into_any_element(),
            Self::AssetParser(e) => e.into_any_element(),
        }
    }
}
