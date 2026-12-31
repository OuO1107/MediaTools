pub mod format_convert;
pub mod photo_layout;
pub mod settings;

pub use format_convert::FormatConvertPage;
pub use photo_layout::PhotoLayoutPage;
pub use settings::SettingsPage;

use gpui_kit::{
    AnyElement, App, AppContext as _, Context, Entity, IntoElement, ParentElement as _, Render,
    SharedString, Styled as _, Window, div, px,
};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Card, EmptyState, Icon, PageInsetSpec, PageScaffold,
    font_size, layout,
};
use std::sync::atomic::{AtomicUsize, Ordering};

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
    FormatConvert(Entity<FormatConvertPage>),
    Settings(Entity<SettingsPage>),
    PhotoLayout(Entity<PhotoLayoutPage>),
    Placeholder(Entity<PlaceholderPage>),
}

impl PageSlot {
    pub fn create(page: PageId, window: &mut Window, cx: &mut App) -> Self {
        match page {
            PageId::FormatConvert => {
                Self::FormatConvert(cx.new(|cx| FormatConvertPage::new(window, cx)))
            }
            PageId::Settings => Self::Settings(cx.new(|cx| SettingsPage::new(window, cx))),
            PageId::PhotoLayout => Self::PhotoLayout(cx.new(|cx| PhotoLayoutPage::new(window, cx))),
            other => Self::Placeholder(cx.new(|_| PlaceholderPage::new(other))),
        }
    }

    pub fn on_enter(&self, param: Option<NavParam>, window: &mut Window, cx: &mut App) {
        match self {
            Self::FormatConvert(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Settings(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::PhotoLayout(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
            Self::Placeholder(e) => e.update(cx, |p, cx| p.on_enter(param, window, cx)),
        }
    }

    pub fn on_leave(&self, cx: &mut App) {
        match self {
            Self::FormatConvert(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Settings(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::PhotoLayout(e) => e.update(cx, |p, cx| p.on_leave(cx)),
            Self::Placeholder(e) => e.update(cx, |p, cx| p.on_leave(cx)),
        }
    }

    pub fn blocks_shell_shortcuts(&self, cx: &App) -> bool {
        match self {
            Self::FormatConvert(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Settings(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::PhotoLayout(e) => e.read(cx).blocks_shell_shortcuts(cx),
            Self::Placeholder(e) => e.read(cx).blocks_shell_shortcuts(cx),
        }
    }

    pub fn entity_id(&self) -> gpui_kit::EntityId {
        match self {
            Self::FormatConvert(e) => e.entity_id(),
            Self::Settings(e) => e.entity_id(),
            Self::PhotoLayout(e) => e.entity_id(),
            Self::Placeholder(e) => e.entity_id(),
        }
    }

    pub fn placeholder(&self) -> Option<Entity<PlaceholderPage>> {
        match self {
            Self::Placeholder(e) => Some(e.clone()),
            _ => None,
        }
    }

    pub fn into_any_element(self) -> AnyElement {
        match self {
            Self::FormatConvert(e) => e.into_any_element(),
            Self::Settings(e) => e.into_any_element(),
            Self::PhotoLayout(e) => e.into_any_element(),
            Self::Placeholder(e) => e.into_any_element(),
        }
    }
}

static NEXT_INSTANCE_ID: AtomicUsize = AtomicUsize::new(1);

/// 尚未迁移页面的占位视图（记录实例编号与进入次数，验证切页不重建实体）。
pub struct PlaceholderPage {
    page: PageId,
    instance_id: usize,
    enter_count: usize,
}

impl PlaceholderPage {
    pub fn new(page: PageId) -> Self {
        Self {
            page,
            instance_id: NEXT_INSTANCE_ID.fetch_add(1, Ordering::Relaxed),
            enter_count: 1,
        }
    }

    pub fn instance_id(&self) -> usize {
        self.instance_id
    }

    pub fn enter_count(&self) -> usize {
        self.enter_count
    }
}

impl StudioPage for PlaceholderPage {
    fn on_enter(&mut self, _param: Option<NavParam>, _window: &mut Window, cx: &mut Context<Self>) {
        self.enter_count += 1;
        cx.notify();
    }
}

impl Render for PlaceholderPage {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let page = self.page;
        let instance_id = self.instance_id;
        let enter_count = self.enter_count;

        PageScaffold::new(page.title())
            .subtitle(format!(
                "快捷键 {} · 实体 #{}（进入 {} 次）",
                page.shortcut_label(),
                instance_id,
                enter_count
            ))
            .badge(Badge::new("尚未迁移", BadgeTone::Neutral))
            .insets(page.insets())
            .body(move |_| {
                Card::new().child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(8.0))
                        .child(EmptyState::new(
                            page.icon(),
                            format!("{} — 尚未迁移", page.title()),
                            "当前处于阶段 2 样板页验证，其余页面将在阶段 3 按图纸接入。",
                        ))
                        .child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.tertiary)
                                .child(format!(
                                    "PageId::{} / AutomationId={}",
                                    page.key(),
                                    page.automation_id()
                                )),
                        ),
                )
            })
    }
}
