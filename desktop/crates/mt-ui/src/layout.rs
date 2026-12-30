/// T1 唯一落点：设置页内容最大宽度（px）。
pub const SETTINGS_CONTENT_WIDTH: f32 = 800.0;

/// 断点（按页面内容区宽度计算，px）。
pub const NARROW_BREAKPOINT: f32 = 760.0;
pub const MEDIUM_BREAKPOINT: f32 = 1080.0;
pub const SETTING_ROW_WRAP_BREAKPOINT: f32 = 560.0;
pub const SIDEBAR_OVERLAY_BREAKPOINT: f32 = 720.0;
pub const SIDEBAR_WIDTH: f32 = 212.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WidthClass {
    Narrow,
    Medium,
    Wide,
}

impl WidthClass {
    pub fn from_width(width_px: f32) -> Self {
        if width_px < NARROW_BREAKPOINT {
            Self::Narrow
        } else if width_px < MEDIUM_BREAKPOINT {
            Self::Medium
        } else {
            Self::Wide
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PageInsets {
    pub left: f32,
    pub top: f32,
    pub right: f32,
    pub bottom: f32,
}

impl PageInsets {
    pub const fn new(left: f32, top: f32, right: f32, bottom: f32) -> Self {
        Self {
            left,
            top,
            right,
            bottom,
        }
    }
}

/// T2 唯一落点：每页按 DESIGN.md「页面边距档位」逐页保留的边距表。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PageInsetSpec {
    pub narrow: PageInsets,
    pub medium: PageInsets,
    pub wide: PageInsets,
    pub xwide: Option<PageInsets>,
    pub narrow_max: f32,
    pub medium_max: f32,
    pub xwide_min: f32,
    pub medium_inclusive: bool,
}

impl PageInsetSpec {
    pub fn resolve(&self, content_width: f32) -> PageInsets {
        if let Some(xw) = self.xwide
            && content_width >= self.xwide_min
        {
            return xw;
        }
        if content_width < self.narrow_max {
            self.narrow
        } else if (self.medium_inclusive && content_width <= self.medium_max)
            || (!self.medium_inclusive && content_width < self.medium_max)
        {
            self.medium
        } else {
            self.wide
        }
    }
}

pub const HOME_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 68.0, 14.0, 18.0),
    medium: PageInsets::new(18.0, 68.0, 18.0, 18.0),
    wide: PageInsets::new(24.0, 68.0, 24.0, 18.0),
    xwide: Some(PageInsets::new(32.0, 72.0, 32.0, 22.0)),
    narrow_max: 680.0,
    medium_max: 1000.0,
    xwide_min: 1440.0,
    medium_inclusive: false,
};

pub const INGEST_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 68.0, 14.0, 20.0),
    medium: PageInsets::new(20.0, 70.0, 20.0, 22.0),
    wide: PageInsets::new(28.0, 70.0, 28.0, 22.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const SORTER_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 68.0, 18.0, 24.0),
    medium: PageInsets::new(20.0, 70.0, 20.0, 28.0),
    wide: PageInsets::new(28.0, 70.0, 28.0, 22.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const TIMELINE_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 68.0, 14.0, 28.0),
    medium: PageInsets::new(20.0, 70.0, 20.0, 28.0),
    wide: PageInsets::new(28.0, 70.0, 28.0, 32.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: true,
};

pub const LUT_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 66.0, 14.0, 20.0),
    medium: PageInsets::new(20.0, 68.0, 20.0, 24.0),
    wide: PageInsets::new(28.0, 68.0, 28.0, 20.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: true,
};

pub const BOSSKEY_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 68.0, 14.0, 24.0),
    medium: PageInsets::new(20.0, 70.0, 20.0, 28.0),
    wide: PageInsets::new(28.0, 70.0, 28.0, 32.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const SETTINGS_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(14.0, 68.0, 14.0, 24.0),
    medium: PageInsets::new(20.0, 70.0, 20.0, 28.0),
    wide: PageInsets::new(28.0, 70.0, 28.0, 32.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1040.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const WATERMARK_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(16.0, 68.0, 16.0, 16.0),
    medium: PageInsets::new(16.0, 68.0, 16.0, 16.0),
    wide: PageInsets::new(16.0, 68.0, 16.0, 16.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const PHOTOLAYOUT_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(18.0, 68.0, 18.0, 14.0),
    medium: PageInsets::new(18.0, 68.0, 18.0, 14.0),
    wide: PageInsets::new(18.0, 68.0, 18.0, 14.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const FORMAT_CONVERT_INSETS: PageInsetSpec = PageInsetSpec {
    narrow: PageInsets::new(16.0, 66.0, 16.0, 24.0),
    medium: PageInsets::new(24.0, 68.0, 24.0, 32.0),
    wide: PageInsets::new(24.0, 68.0, 24.0, 32.0),
    xwide: None,
    narrow_max: 760.0,
    medium_max: 1080.0,
    xwide_min: f32::INFINITY,
    medium_inclusive: false,
};

pub const ASSET_PARSER_INSETS: PageInsetSpec = FORMAT_CONVERT_INSETS;
