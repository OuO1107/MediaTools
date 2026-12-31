use crate::pages::PageId;
use gpui_kit::{AnyElement, FontWeight, IntoElement, ParentElement as _, Styled as _, div, px};
use mt_ui::{Curve, LoopKeyframe, LoopKeyframes, Tokens, font_size, fonts, radius};
use std::f32::consts::PI;

/// 概览首页九张功能卡片的语义标识（顺序与 `HomePage.xaml` 的 Bento 网格一致）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum HomeTileKind {
    Sorter,
    Ingest,
    PhotoLayout,
    Lut,
    Timeline,
    Watermark,
    FormatConvert,
    AssetParser,
    BossKey,
}

impl HomeTileKind {
    pub const ALL: [Self; 9] = [
        Self::Sorter,
        Self::Ingest,
        Self::PhotoLayout,
        Self::Lut,
        Self::Timeline,
        Self::Watermark,
        Self::FormatConvert,
        Self::AssetParser,
        Self::BossKey,
    ];

    pub const fn index(self) -> usize {
        match self {
            Self::Sorter => 0,
            Self::Ingest => 1,
            Self::PhotoLayout => 2,
            Self::Lut => 3,
            Self::Timeline => 4,
            Self::Watermark => 5,
            Self::FormatConvert => 6,
            Self::AssetParser => 7,
            Self::BossKey => 8,
        }
    }

    pub const fn element_id(self) -> &'static str {
        match self {
            Self::Sorter => "HomeTileSorter",
            Self::Ingest => "HomeTileIngest",
            Self::PhotoLayout => "HomeTilePhotoLayout",
            Self::Lut => "HomeTileLut",
            Self::Timeline => "HomeTileTimeline",
            Self::Watermark => "HomeTileWatermark",
            Self::FormatConvert => "HomeTileFormatConvert",
            Self::AssetParser => "HomeTileAssetParser",
            Self::BossKey => "HomeTileBossKey",
        }
    }

    pub const fn module_label(self) -> &'static str {
        match self {
            Self::Sorter => "素材整理",
            Self::Ingest => "收卡台",
            Self::PhotoLayout => "照片拼版",
            Self::Lut => "分离 LUT",
            Self::Timeline => "时间线转换",
            Self::Watermark => "批量水印",
            Self::FormatConvert => "格式转换",
            Self::AssetParser => "媒体解析",
            Self::BossKey => "老板键",
        }
    }

    pub const fn nav_page(self) -> PageId {
        match self {
            Self::Sorter => PageId::Sorter,
            Self::Ingest => PageId::Ingest,
            Self::PhotoLayout => PageId::PhotoLayout,
            Self::Lut => PageId::Lut,
            Self::Timeline => PageId::Timeline,
            Self::Watermark => PageId::Watermark,
            Self::FormatConvert => PageId::FormatConvert,
            Self::AssetParser => PageId::AssetParser,
            Self::BossKey => PageId::BossKey,
        }
    }

    pub const fn accepts_drop(self) -> bool {
        matches!(
            self,
            Self::Sorter | Self::Lut | Self::Watermark | Self::PhotoLayout | Self::FormatConvert
        )
    }
}

/// 动效通道：所有通道值均由 `LoopKeyframes` 采样，`reduce_motion` 时严格回落静止值。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum MotionChannel {
    TranslateX,
    TranslateY,
    Opacity,
    Scale,
    ScaleX,
    ScaleY,
    Rotation,
}

#[derive(Debug, Clone)]
pub struct MotionTrack {
    pub element: &'static str,
    pub channel: MotionChannel,
    pub keyframes: LoopKeyframes,
}

const fn k(progress: f32, value: f32, curve: Curve) -> LoopKeyframe {
    LoopKeyframe::new(progress, value, curve)
}

// ── 1. 素材整理：准星步进旋转 + 样本脉冲点右移 + 横竖卡反相分拣位移 ──
static SORTER_RETICLE_ROT: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Linear),
    k(0.25, 90.0, Curve::Crisp),
    k(0.50, 180.0, Curve::Crisp),
    k(0.75, 270.0, Curve::Crisp),
    k(1.0, 360.0, Curve::Crisp),
];
static SORTER_RETICLE_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.50, 1.08, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static SORTER_FLOW_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Linear),
    k(0.65, 24.0, Curve::Smooth),
    k(1.0, 24.0, Curve::Linear),
];
static SORTER_FLOW_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.14, 1.0, Curve::Smooth),
    k(0.55, 1.0, Curve::Smooth),
    k(0.70, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static SORTER_LANDSCAPE_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.28, 5.5, Curve::Smooth),
    k(0.56, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static SORTER_LANDSCAPE_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.28, -2.5, Curve::Smooth),
    k(0.56, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static SORTER_PORTRAIT_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.45, 0.0, Curve::Smooth),
    k(0.74, 4.5, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static SORTER_PORTRAIT_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.45, 0.0, Curve::Smooth),
    k(0.74, 3.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];

// ── 2. 收卡台：SD 卡微推 + 双通道数据包连续流 + SSD 指示灯节拍闪烁 ──
static INGEST_CARD_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, 2.5, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static INGEST_BULK_X: &[LoopKeyframe] = &[k(0.0, -8.0, Curve::Linear), k(1.0, 60.0, Curve::Linear)];
static INGEST_BULK_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.14, 1.0, Curve::Smooth),
    k(0.82, 1.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static INGEST_SMALL_X: &[LoopKeyframe] =
    &[k(0.0, -40.0, Curve::Linear), k(1.0, 26.0, Curve::Linear)];
static INGEST_MINI_X: &[LoopKeyframe] = &[k(0.0, -8.0, Curve::Linear), k(1.0, 22.0, Curve::Linear)];
static INGEST_MINI_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.2, Curve::Smooth),
    k(0.18, 1.0, Curve::Smooth),
    k(0.78, 1.0, Curve::Smooth),
    k(1.0, 0.2, Curve::Smooth),
];
static INGEST_LED_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.32, 0.22, Curve::Smooth),
    k(0.55, 1.0, Curve::Smooth),
    k(0.80, 0.35, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];

// ── 3. 照片拼版：散片错峰推入 + 引导箭头 + 四格顺次磁吸呼吸 ──
static PHOTO_BACK_ROT: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Crisp),
    k(0.50, -4.5, Curve::Crisp),
    k(1.0, 0.0, Curve::Crisp),
];
static PHOTO_MID_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, 3.5, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PHOTO_MID_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, -1.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PHOTO_FRONT_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.45, 6.5, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PHOTO_FRONT_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.45, -1.8, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PHOTO_ARROW_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, 3.5, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PHOTO_CELL_1: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.14, 1.06, Curve::Smooth),
    k(0.32, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static PHOTO_CELL_2: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.22, 1.0, Curve::Smooth),
    k(0.36, 1.07, Curve::Smooth),
    k(0.54, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static PHOTO_CELL_3: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.44, 1.0, Curve::Smooth),
    k(0.58, 1.10, Curve::Smooth),
    k(0.76, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static PHOTO_CELL_4: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.66, 1.0, Curve::Smooth),
    k(0.80, 1.10, Curve::Smooth),
    k(0.98, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];

// ── 4. 分离 LUT：立方体悬浮 + 分屏扫掠线 + 色彩/光影信号巡航与轨条律动 ──
static LUT_CUBE_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.30, -3.2, Curve::Smooth),
    k(0.75, 2.2, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static LUT_DIVIDER_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, 14.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static LUT_COLOR_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.25, 2.8, Curve::Smooth),
    k(0.50, -2.6, Curve::Smooth),
    k(0.75, -5.8, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static LUT_COLOR_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.25, 3.8, Curve::Smooth),
    k(0.50, 6.2, Curve::Smooth),
    k(0.75, 2.2, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static LUT_SIGNAL_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.50, 1.26, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static LUT_COLOR_BAR_X: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.32, 1.32, Curve::Smooth),
    k(0.68, 0.76, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static LUT_LIGHT_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.28, 6.2, Curve::Smooth),
    k(0.54, 0.0, Curve::Smooth),
    k(0.80, -5.6, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static LUT_LIGHT_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.28, -5.8, Curve::Smooth),
    k(0.54, 0.0, Curve::Smooth),
    k(0.80, 6.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static LUT_LIGHT_BAR_X: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.35, 1.42, Curve::Smooth),
    k(0.72, 0.72, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];

// ── 5. 时间线转换：播放头扫轨回卷 + V2/V1 片段点亮 + 标记点与 XML 脉冲 ──
static DRAFT_PLAYHEAD_X: &[LoopKeyframe] = &[
    k(0.0, -30.0, Curve::Linear),
    k(0.82, 64.0, Curve::Linear),
    k(0.95, -30.0, Curve::Smooth),
    k(1.0, -30.0, Curve::Linear),
];
static DRAFT_V2_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.65, Curve::Smooth),
    k(0.18, 1.0, Curve::Smooth),
    k(0.40, 0.65, Curve::Smooth),
    k(1.0, 0.65, Curve::Smooth),
];
static DRAFT_V1_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.65, Curve::Smooth),
    k(0.52, 0.65, Curve::Smooth),
    k(0.70, 1.0, Curve::Smooth),
    k(0.88, 0.65, Curve::Smooth),
    k(1.0, 0.65, Curve::Smooth),
];
static DRAFT_XML_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.76, 1.0, Curve::Smooth),
    k(0.86, 1.12, Curve::Smooth),
    k(0.98, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static DRAFT_MARKER_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.25, Curve::Smooth),
    k(0.30, 1.0, Curve::Smooth),
    k(0.55, 0.25, Curve::Smooth),
    k(0.78, 1.0, Curve::Smooth),
    k(1.0, 0.25, Curve::Smooth),
];

// ── 6. 批量水印：角标印章轻落盖印 + 定位准线闪亮 + 透明波纹扩散 ──
static WATERMARK_STAMP_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.26, -5.5, Curve::Smooth),
    k(0.44, 0.8, Curve::Smooth),
    k(0.56, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static WATERMARK_STAMP_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.26, -2.5, Curve::Smooth),
    k(0.44, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static WATERMARK_STAMP_SX: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.26, 1.22, Curve::Smooth),
    k(0.44, 1.08, Curve::Smooth),
    k(0.56, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static WATERMARK_STAMP_SY: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.26, 1.22, Curve::Smooth),
    k(0.44, 0.86, Curve::Smooth),
    k(0.56, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static WATERMARK_GUIDE_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.35, Curve::Smooth),
    k(0.36, 0.35, Curve::Smooth),
    k(0.46, 1.0, Curve::Smooth),
    k(0.72, 1.0, Curve::Smooth),
    k(0.92, 0.35, Curve::Smooth),
    k(1.0, 0.35, Curve::Smooth),
];
static WATERMARK_GHOST_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, -4.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static WATERMARK_GHOST_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, -2.5, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static WATERMARK_LANDSCAPE_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.65, 1.0, Curve::Smooth),
    k(0.80, 1.16, Curve::Smooth),
    k(0.96, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static WATERMARK_RIPPLE_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.55, 1.8, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static WATERMARK_RIPPLE_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.55, Curve::Smooth),
    k(0.55, 0.0, Curve::Smooth),
    k(1.0, 0.55, Curve::Smooth),
];

// ── 7. 格式转换：枢纽虚线环旋转 + 双箭头交错 + 六路频谱柱律动 ──
static CONVERT_RING_ROT: &[LoopKeyframe] =
    &[k(0.0, 0.0, Curve::Linear), k(1.0, 360.0, Curve::Linear)];
static CONVERT_TOP_X: &[LoopKeyframe] = &[
    k(0.0, -1.8, Curve::Smooth),
    k(0.50, 2.8, Curve::Smooth),
    k(1.0, -1.8, Curve::Smooth),
];
static CONVERT_BOTTOM_X: &[LoopKeyframe] = &[
    k(0.0, 1.8, Curve::Smooth),
    k(0.50, -2.8, Curve::Smooth),
    k(1.0, 1.8, Curve::Smooth),
];
static CONVERT_EQ_1: &[LoopKeyframe] = &[
    k(0.0, 0.70, Curve::Smooth),
    k(0.45, 1.48, Curve::Smooth),
    k(1.0, 0.70, Curve::Smooth),
];
static CONVERT_EQ_2: &[LoopKeyframe] = &[
    k(0.0, 1.15, Curve::Smooth),
    k(0.38, 0.52, Curve::Smooth),
    k(0.75, 1.28, Curve::Smooth),
    k(1.0, 1.15, Curve::Smooth),
];
static CONVERT_EQ_3: &[LoopKeyframe] = &[
    k(0.0, 0.62, Curve::Smooth),
    k(0.52, 1.18, Curve::Smooth),
    k(1.0, 0.62, Curve::Smooth),
];
static CONVERT_EQ_4: &[LoopKeyframe] = &[
    k(0.0, 0.80, Curve::Smooth),
    k(0.35, 1.52, Curve::Smooth),
    k(0.72, 0.60, Curve::Smooth),
    k(1.0, 0.80, Curve::Smooth),
];
static CONVERT_EQ_5: &[LoopKeyframe] = &[
    k(0.0, 1.12, Curve::Smooth),
    k(0.48, 0.48, Curve::Smooth),
    k(1.0, 1.12, Curve::Smooth),
];
static CONVERT_EQ_6: &[LoopKeyframe] = &[
    k(0.0, 0.85, Curve::Smooth),
    k(0.50, 1.75, Curve::Smooth),
    k(1.0, 0.85, Curve::Smooth),
];
static CONVERT_DONE_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.50, 1.13, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static CONVERT_CAPSULE_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.50, 10.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];

// ── 8. 媒体解析：链接光束横扫 + 结果卡与 4K/播放/下载标错峰浮现 ──
static PARSER_BEAM_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Linear),
    k(0.62, 56.0, Curve::Smooth),
    k(1.0, 56.0, Curve::Linear),
];
static PARSER_BEAM_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.14, 0.85, Curve::Smooth),
    k(0.52, 0.85, Curve::Smooth),
    k(0.66, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PARSER_4K_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.52, 1.0, Curve::Smooth),
    k(0.68, 1.12, Curve::Smooth),
    k(0.86, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static PARSER_PLAY_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.50, 1.14, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static PARSER_DOWNLOAD_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.50, 1.06, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static PARSER_ARROW_Y: &[LoopKeyframe] = &[
    k(0.0, -5.5, Curve::Linear),
    k(0.76, 5.5, Curve::Smooth),
    k(1.0, 5.5, Curve::Linear),
];
static PARSER_ARROW_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.22, 1.0, Curve::Smooth),
    k(0.64, 1.0, Curve::Smooth),
    k(0.84, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static PARSER_RESULT_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.65, Curve::Smooth),
    k(0.18, 1.0, Curve::Smooth),
    k(0.78, 1.0, Curve::Smooth),
    k(1.0, 0.65, Curve::Smooth),
];

// ── 9. 老板键：双键帽交替按下 + 脉冲沿线直击 + 伪装窗口瞬间切换闪烁 ──
static BOSS_KEYCAP_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.10, 0.0, Curve::Smooth),
    k(0.18, 2.8, Curve::Smooth),
    k(0.30, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static BOSS_KEYCAP_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.10, 1.0, Curve::Smooth),
    k(0.18, 0.92, Curve::Smooth),
    k(0.30, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static BOSS_SECOND_KEYCAP_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.52, 0.0, Curve::Smooth),
    k(0.60, 2.4, Curve::Smooth),
    k(0.72, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static BOSS_PULSE_X: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Linear),
    k(0.18, 0.0, Curve::Linear),
    k(0.34, 18.0, Curve::Smooth),
    k(1.0, 18.0, Curve::Linear),
];
static BOSS_PULSE_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.18, 0.0, Curve::Smooth),
    k(0.22, 1.0, Curve::Smooth),
    k(0.34, 1.0, Curve::Smooth),
    k(0.40, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];
static BOSS_STEALTH_OPACITY: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.32, 1.0, Curve::Smooth),
    k(0.44, 0.16, Curve::Smooth),
    k(0.76, 0.16, Curve::Smooth),
    k(0.90, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static BOSS_STEALTH_SCALE: &[LoopKeyframe] = &[
    k(0.0, 1.0, Curve::Smooth),
    k(0.32, 1.0, Curve::Smooth),
    k(0.44, 0.92, Curve::Smooth),
    k(0.76, 0.92, Curve::Smooth),
    k(0.90, 1.0, Curve::Smooth),
    k(1.0, 1.0, Curve::Smooth),
];
static BOSS_STEALTH_Y: &[LoopKeyframe] = &[
    k(0.0, 0.0, Curve::Smooth),
    k(0.32, 0.0, Curve::Smooth),
    k(0.44, -3.5, Curve::Smooth),
    k(0.76, -3.5, Curve::Smooth),
    k(0.90, 0.0, Curve::Smooth),
    k(1.0, 0.0, Curve::Smooth),
];

fn track(
    element: &'static str,
    channel: MotionChannel,
    duration_ms: f32,
    delay_ms: f32,
    resting_value: f32,
    frames: &'static [LoopKeyframe],
) -> MotionTrack {
    MotionTrack {
        element,
        channel,
        keyframes: LoopKeyframes {
            duration_ms,
            delay_ms,
            resting_value,
            frames,
        },
    }
}

/// 返回某张卡片的全部循环动效轨道（每卡独立语义，绝不重样）。
pub fn tracks_for(tile: HomeTileKind) -> Vec<MotionTrack> {
    match tile {
        HomeTileKind::Sorter => vec![
            track(
                "SorterReticle",
                MotionChannel::Rotation,
                2400.0,
                0.0,
                0.0,
                SORTER_RETICLE_ROT,
            ),
            track(
                "SorterReticle",
                MotionChannel::Scale,
                1200.0,
                0.0,
                1.0,
                SORTER_RETICLE_SCALE,
            ),
            track(
                "SorterFlowDot",
                MotionChannel::TranslateX,
                1600.0,
                0.0,
                0.0,
                SORTER_FLOW_X,
            ),
            track(
                "SorterFlowDot",
                MotionChannel::Opacity,
                1600.0,
                0.0,
                0.0,
                SORTER_FLOW_OPACITY,
            ),
            track(
                "SorterLandscapeCard",
                MotionChannel::TranslateX,
                1800.0,
                0.0,
                0.0,
                SORTER_LANDSCAPE_X,
            ),
            track(
                "SorterLandscapeCard",
                MotionChannel::TranslateY,
                1800.0,
                0.0,
                0.0,
                SORTER_LANDSCAPE_Y,
            ),
            track(
                "SorterPortraitCard",
                MotionChannel::TranslateX,
                1800.0,
                0.0,
                0.0,
                SORTER_PORTRAIT_X,
            ),
            track(
                "SorterPortraitCard",
                MotionChannel::TranslateY,
                1800.0,
                0.0,
                0.0,
                SORTER_PORTRAIT_Y,
            ),
        ],
        HomeTileKind::Ingest => vec![
            track(
                "IngestCardVisual",
                MotionChannel::TranslateX,
                1500.0,
                0.0,
                0.0,
                INGEST_CARD_X,
            ),
            track(
                "IngestBulkPacket",
                MotionChannel::TranslateX,
                1350.0,
                0.0,
                0.0,
                INGEST_BULK_X,
            ),
            track(
                "IngestBulkPacket",
                MotionChannel::Opacity,
                1350.0,
                0.0,
                0.0,
                INGEST_BULK_OPACITY,
            ),
            track(
                "IngestSmallPacket",
                MotionChannel::TranslateX,
                1350.0,
                675.0,
                0.0,
                INGEST_SMALL_X,
            ),
            track(
                "IngestSmallPacket",
                MotionChannel::Opacity,
                1350.0,
                675.0,
                0.0,
                INGEST_BULK_OPACITY,
            ),
            track(
                "IngestMiniLane",
                MotionChannel::TranslateX,
                1050.0,
                0.0,
                0.0,
                INGEST_MINI_X,
            ),
            track(
                "IngestMiniLane",
                MotionChannel::Opacity,
                1050.0,
                0.0,
                1.0,
                INGEST_MINI_OPACITY,
            ),
            track(
                "IngestSsdLed",
                MotionChannel::Opacity,
                620.0,
                0.0,
                1.0,
                INGEST_LED_OPACITY,
            ),
        ],
        HomeTileKind::PhotoLayout => vec![
            track(
                "PhotoStackBack",
                MotionChannel::Rotation,
                2000.0,
                0.0,
                0.0,
                PHOTO_BACK_ROT,
            ),
            track(
                "PhotoStackMid",
                MotionChannel::TranslateX,
                2000.0,
                0.0,
                0.0,
                PHOTO_MID_X,
            ),
            track(
                "PhotoStackMid",
                MotionChannel::TranslateY,
                2000.0,
                0.0,
                0.0,
                PHOTO_MID_Y,
            ),
            track(
                "PhotoStackFront",
                MotionChannel::TranslateX,
                2000.0,
                0.0,
                0.0,
                PHOTO_FRONT_X,
            ),
            track(
                "PhotoStackFront",
                MotionChannel::TranslateY,
                2000.0,
                0.0,
                0.0,
                PHOTO_FRONT_Y,
            ),
            track(
                "PhotoLayoutArrowGuide",
                MotionChannel::TranslateX,
                1200.0,
                0.0,
                0.0,
                PHOTO_ARROW_X,
            ),
            track(
                "PhotoLayoutHeroCell",
                MotionChannel::Scale,
                2000.0,
                0.0,
                1.0,
                PHOTO_CELL_1,
            ),
            track(
                "PhotoLayoutTopRightCell",
                MotionChannel::Scale,
                2000.0,
                0.0,
                1.0,
                PHOTO_CELL_2,
            ),
            track(
                "PhotoLayoutBottomLeftCell",
                MotionChannel::Scale,
                2000.0,
                0.0,
                1.0,
                PHOTO_CELL_3,
            ),
            track(
                "PhotoLayoutBottomRightCell",
                MotionChannel::Scale,
                2000.0,
                0.0,
                1.0,
                PHOTO_CELL_4,
            ),
        ],
        HomeTileKind::Lut => vec![
            track(
                "LutCubeVisual",
                MotionChannel::TranslateY,
                2400.0,
                0.0,
                0.0,
                LUT_CUBE_Y,
            ),
            track(
                "LutSplitDivider",
                MotionChannel::TranslateX,
                1900.0,
                0.0,
                0.0,
                LUT_DIVIDER_X,
            ),
            track(
                "LutColorSignal",
                MotionChannel::TranslateX,
                1900.0,
                0.0,
                0.0,
                LUT_COLOR_X,
            ),
            track(
                "LutColorSignal",
                MotionChannel::TranslateY,
                1900.0,
                0.0,
                0.0,
                LUT_COLOR_Y,
            ),
            track(
                "LutColorSignal",
                MotionChannel::Scale,
                1900.0,
                0.0,
                1.0,
                LUT_SIGNAL_SCALE,
            ),
            track(
                "LutColorBar",
                MotionChannel::ScaleX,
                1900.0,
                0.0,
                1.0,
                LUT_COLOR_BAR_X,
            ),
            track(
                "LutLightSignal",
                MotionChannel::TranslateX,
                2200.0,
                0.0,
                0.0,
                LUT_LIGHT_X,
            ),
            track(
                "LutLightSignal",
                MotionChannel::TranslateY,
                2200.0,
                0.0,
                0.0,
                LUT_LIGHT_Y,
            ),
            track(
                "LutLightSignal",
                MotionChannel::Scale,
                2200.0,
                0.0,
                1.0,
                LUT_SIGNAL_SCALE,
            ),
            track(
                "LutLightBar",
                MotionChannel::ScaleX,
                2200.0,
                0.0,
                1.0,
                LUT_LIGHT_BAR_X,
            ),
        ],
        HomeTileKind::Timeline => vec![
            track(
                "DraftPlayheadVisual",
                MotionChannel::TranslateX,
                2400.0,
                0.0,
                0.0,
                DRAFT_PLAYHEAD_X,
            ),
            track(
                "DraftClipV2Accent",
                MotionChannel::Opacity,
                2400.0,
                0.0,
                0.65,
                DRAFT_V2_OPACITY,
            ),
            track(
                "DraftClipV1Accent",
                MotionChannel::Opacity,
                2400.0,
                0.0,
                0.65,
                DRAFT_V1_OPACITY,
            ),
            track(
                "DraftXmlBadge",
                MotionChannel::Scale,
                2400.0,
                0.0,
                1.0,
                DRAFT_XML_SCALE,
            ),
            track(
                "DraftMarkerDot",
                MotionChannel::Opacity,
                2400.0,
                0.0,
                0.25,
                DRAFT_MARKER_OPACITY,
            ),
        ],
        HomeTileKind::Watermark => vec![
            track(
                "WatermarkStamp",
                MotionChannel::TranslateX,
                1700.0,
                0.0,
                0.0,
                WATERMARK_STAMP_X,
            ),
            track(
                "WatermarkStamp",
                MotionChannel::TranslateY,
                1700.0,
                0.0,
                0.0,
                WATERMARK_STAMP_Y,
            ),
            track(
                "WatermarkStamp",
                MotionChannel::ScaleX,
                1700.0,
                0.0,
                1.0,
                WATERMARK_STAMP_SX,
            ),
            track(
                "WatermarkStamp",
                MotionChannel::ScaleY,
                1700.0,
                0.0,
                1.0,
                WATERMARK_STAMP_SY,
            ),
            track(
                "WatermarkGuideLines",
                MotionChannel::Opacity,
                1700.0,
                0.0,
                0.35,
                WATERMARK_GUIDE_OPACITY,
            ),
            track(
                "WatermarkBatchGhost",
                MotionChannel::TranslateX,
                1700.0,
                0.0,
                0.0,
                WATERMARK_GHOST_X,
            ),
            track(
                "WatermarkBatchGhost",
                MotionChannel::TranslateY,
                1700.0,
                0.0,
                0.0,
                WATERMARK_GHOST_Y,
            ),
            track(
                "WatermarkLandscapeStamp",
                MotionChannel::Scale,
                1700.0,
                0.0,
                1.0,
                WATERMARK_LANDSCAPE_SCALE,
            ),
            track(
                "WatermarkRipple",
                MotionChannel::Scale,
                1700.0,
                0.0,
                1.0,
                WATERMARK_RIPPLE_SCALE,
            ),
            track(
                "WatermarkRipple",
                MotionChannel::Opacity,
                1700.0,
                0.0,
                0.55,
                WATERMARK_RIPPLE_OPACITY,
            ),
        ],
        HomeTileKind::FormatConvert => vec![
            track(
                "ConvertHubRing",
                MotionChannel::Rotation,
                2600.0,
                0.0,
                0.0,
                CONVERT_RING_ROT,
            ),
            track(
                "ConvertHubArrowTop",
                MotionChannel::TranslateX,
                1200.0,
                0.0,
                0.0,
                CONVERT_TOP_X,
            ),
            track(
                "ConvertHubArrowBottom",
                MotionChannel::TranslateX,
                1200.0,
                0.0,
                0.0,
                CONVERT_BOTTOM_X,
            ),
            track(
                "ConvertEqBar1",
                MotionChannel::ScaleY,
                760.0,
                0.0,
                0.70,
                CONVERT_EQ_1,
            ),
            track(
                "ConvertEqBar2",
                MotionChannel::ScaleY,
                920.0,
                0.0,
                1.15,
                CONVERT_EQ_2,
            ),
            track(
                "ConvertEqBar3",
                MotionChannel::ScaleY,
                840.0,
                0.0,
                0.62,
                CONVERT_EQ_3,
            ),
            track(
                "ConvertEqBar4",
                MotionChannel::ScaleY,
                1040.0,
                0.0,
                0.80,
                CONVERT_EQ_4,
            ),
            track(
                "ConvertEqBar5",
                MotionChannel::ScaleY,
                880.0,
                0.0,
                1.12,
                CONVERT_EQ_5,
            ),
            track(
                "ConvertEqBar6",
                MotionChannel::ScaleY,
                700.0,
                0.0,
                0.85,
                CONVERT_EQ_6,
            ),
            track(
                "ConvertDoneBadge",
                MotionChannel::Scale,
                1600.0,
                0.0,
                1.0,
                CONVERT_DONE_SCALE,
            ),
            track(
                "ConvertCapsule",
                MotionChannel::TranslateX,
                1400.0,
                0.0,
                0.0,
                CONVERT_CAPSULE_X,
            ),
        ],
        HomeTileKind::AssetParser => vec![
            track(
                "ParserScanBeam",
                MotionChannel::TranslateX,
                1650.0,
                0.0,
                0.0,
                PARSER_BEAM_X,
            ),
            track(
                "ParserScanBeam",
                MotionChannel::Opacity,
                1650.0,
                0.0,
                0.0,
                PARSER_BEAM_OPACITY,
            ),
            track(
                "ParserQuality4K",
                MotionChannel::Scale,
                1650.0,
                0.0,
                1.0,
                PARSER_4K_SCALE,
            ),
            track(
                "ParserPlayTriangle",
                MotionChannel::Scale,
                1650.0,
                0.0,
                1.0,
                PARSER_PLAY_SCALE,
            ),
            track(
                "ParserDownloadBadge",
                MotionChannel::Scale,
                1100.0,
                0.0,
                1.0,
                PARSER_DOWNLOAD_SCALE,
            ),
            track(
                "ParserDownloadArrow",
                MotionChannel::TranslateY,
                1100.0,
                0.0,
                0.0,
                PARSER_ARROW_Y,
            ),
            track(
                "ParserDownloadArrow",
                MotionChannel::Opacity,
                1100.0,
                0.0,
                0.0,
                PARSER_ARROW_OPACITY,
            ),
            track(
                "ParserResultCard",
                MotionChannel::Opacity,
                1650.0,
                0.0,
                0.65,
                PARSER_RESULT_OPACITY,
            ),
        ],
        HomeTileKind::BossKey => vec![
            track(
                "BossAccentKeycap",
                MotionChannel::TranslateY,
                2200.0,
                0.0,
                0.0,
                BOSS_KEYCAP_Y,
            ),
            track(
                "BossAccentKeycap",
                MotionChannel::Scale,
                2200.0,
                0.0,
                1.0,
                BOSS_KEYCAP_SCALE,
            ),
            track(
                "BossSecondKeycap",
                MotionChannel::TranslateY,
                2200.0,
                0.0,
                0.0,
                BOSS_SECOND_KEYCAP_Y,
            ),
            track(
                "BossSignalPulse",
                MotionChannel::TranslateX,
                2200.0,
                0.0,
                0.0,
                BOSS_PULSE_X,
            ),
            track(
                "BossSignalPulse",
                MotionChannel::Opacity,
                2200.0,
                0.0,
                0.0,
                BOSS_PULSE_OPACITY,
            ),
            track(
                "BossStealthVisual",
                MotionChannel::Opacity,
                2200.0,
                0.0,
                1.0,
                BOSS_STEALTH_OPACITY,
            ),
            track(
                "BossStealthVisual",
                MotionChannel::Scale,
                2200.0,
                0.0,
                1.0,
                BOSS_STEALTH_SCALE,
            ),
            track(
                "BossStealthVisual",
                MotionChannel::TranslateY,
                2200.0,
                0.0,
                0.0,
                BOSS_STEALTH_Y,
            ),
        ],
    }
}

/// 采样指定元素通道；无轨道时返回 `None`（调用方按默认静止值处理）。
pub fn sample_channel(
    tile: HomeTileKind,
    element: &str,
    channel: MotionChannel,
    elapsed_ms: f32,
    reduce_motion: bool,
) -> Option<f32> {
    let tracks = tracks_for(tile);
    tracks
        .into_iter()
        .find(|t| t.element == element && t.channel == channel)
        .map(|t| t.keyframes.sample(elapsed_ms, reduce_motion))
}

fn sample_or(
    tile: HomeTileKind,
    element: &str,
    channel: MotionChannel,
    elapsed_ms: f32,
    reduce_motion: bool,
    default: f32,
) -> f32 {
    sample_channel(tile, element, channel, elapsed_ms, reduce_motion).unwrap_or(default)
}

#[derive(Clone, Copy)]
struct ElementMotion {
    dx: f32,
    dy: f32,
    opacity: f32,
    sx: f32,
    sy: f32,
    rotation_deg: f32,
}

fn motion_of(
    tile: HomeTileKind,
    element: &str,
    elapsed_ms: f32,
    reduce_motion: bool,
) -> ElementMotion {
    let dx = sample_or(
        tile,
        element,
        MotionChannel::TranslateX,
        elapsed_ms,
        reduce_motion,
        0.0,
    );
    let dy = sample_or(
        tile,
        element,
        MotionChannel::TranslateY,
        elapsed_ms,
        reduce_motion,
        0.0,
    );
    let opacity = sample_or(
        tile,
        element,
        MotionChannel::Opacity,
        elapsed_ms,
        reduce_motion,
        1.0,
    );
    let uniform = sample_or(
        tile,
        element,
        MotionChannel::Scale,
        elapsed_ms,
        reduce_motion,
        1.0,
    );
    let sx = sample_channel(
        tile,
        element,
        MotionChannel::ScaleX,
        elapsed_ms,
        reduce_motion,
    )
    .unwrap_or(uniform);
    let sy = sample_channel(
        tile,
        element,
        MotionChannel::ScaleY,
        elapsed_ms,
        reduce_motion,
    )
    .unwrap_or(uniform);
    let rotation_deg = sample_or(
        tile,
        element,
        MotionChannel::Rotation,
        elapsed_ms,
        reduce_motion,
        0.0,
    );
    ElementMotion {
        dx,
        dy,
        opacity,
        sx,
        sy,
        rotation_deg,
    }
}

/// 绝对定位小方块（不做 CSS scale，缩放通过宽高与中心回退实现）。
#[allow(clippy::too_many_arguments)]
fn block(
    x: f32,
    y: f32,
    w: f32,
    h: f32,
    bg: gpui_kit::Hsla,
    border: gpui_kit::Hsla,
    radius_px: f32,
    m: ElementMotion,
    centered_scale: bool,
) -> gpui_kit::Div {
    let (left, top, width, height) = if centered_scale {
        let sw = (w * m.sx).max(0.5);
        let sh = (h * m.sy).max(0.5);
        (x + m.dx - (sw - w) / 2.0, y + m.dy - (sh - h) / 2.0, sw, sh)
    } else {
        let sw = (w * m.sx).max(0.5);
        let sh = (h * m.sy).max(0.5);
        (x + m.dx, y + m.dy, sw, sh)
    };
    div()
        .absolute()
        .left(px(left))
        .top(px(top))
        .w(px(width))
        .h(px(height))
        .rounded(px(radius_px))
        .bg(bg)
        .border_1()
        .border_color(border)
        .opacity(m.opacity)
}

fn flat_block(x: f32, y: f32, w: f32, h: f32, bg: gpui_kit::Hsla, radius_px: f32) -> gpui_kit::Div {
    div()
        .absolute()
        .left(px(x))
        .top(px(y))
        .w(px(w))
        .h(px(h))
        .rounded(px(radius_px))
        .bg(bg)
}

fn mini_label(text: &'static str, x: f32, y: f32, color: gpui_kit::Hsla) -> gpui_kit::Div {
    div()
        .absolute()
        .left(px(x))
        .top(px(y))
        .text_size(px(font_size::KEYCAP_TAG))
        .font_family(fonts::MONO)
        .text_color(color)
        .child(text)
}

pub fn stage_background(tokens: &Tokens) -> gpui_kit::Hsla {
    tokens.surface.inset
}

/// 依据 240×80 画布绘制九张卡片各自的纯元素几何微缩动效场景。
pub fn render_illustration(
    tile: HomeTileKind,
    tokens: &Tokens,
    elapsed_ms: f32,
    reduce_motion: bool,
) -> AnyElement {
    let mut canvas = div().relative().w(px(240.0)).h(px(80.0));
    match tile {
        HomeTileKind::Sorter => {
            let reticle = motion_of(tile, "SorterReticle", elapsed_ms, reduce_motion);
            let flow = motion_of(tile, "SorterFlowDot", elapsed_ms, reduce_motion);
            let land = motion_of(tile, "SorterLandscapeCard", elapsed_ms, reduce_motion);
            let port = motion_of(tile, "SorterPortraitCard", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(
                    div()
                        .absolute()
                        .left(px(68.0))
                        .top(px(40.0))
                        .w(px(84.0))
                        .h(px(1.0))
                        .bg(tokens.border.normal),
                )
                .child(block(
                    70.0 + flow.dx,
                    37.75,
                    4.5,
                    4.5,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.25,
                    flow,
                    false,
                ))
                .child(block(
                    14.0,
                    22.0,
                    54.0,
                    40.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    4.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(flat_block(
                    24.0,
                    34.0,
                    20.0,
                    13.0,
                    tokens.surface.inset,
                    2.0,
                ))
                .child(block(
                    46.0,
                    31.0,
                    12.0,
                    18.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    2.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ));

            // 准星：按采样得到的步进旋转角把四向刻痕绕中心旋转（不使用 CSS transform）
            let center_x = 112.0;
            let center_y = 40.0;
            let radius = 14.0 * reticle.sx;
            let rad = reticle.rotation_deg * PI / 180.0;
            canvas = canvas.child(
                div()
                    .absolute()
                    .left(px(center_x - 11.0))
                    .top(px(center_y - 11.0))
                    .w(px(22.0))
                    .h(px(22.0))
                    .rounded(px(11.0))
                    .bg(tokens.surface.card)
                    .border_1()
                    .border_color(tokens.border.strong),
            );
            for index in 0..4 {
                let angle = rad + index as f32 * PI / 2.0;
                let tick_x = center_x + angle.cos() * radius - 1.5;
                let tick_y = center_y + angle.sin() * radius - 1.5;
                let tick_color = if index % 2 == 0 {
                    tokens.accent.base
                } else {
                    tokens.border.strong
                };
                canvas = canvas.child(flat_block(tick_x, tick_y, 3.0, 3.0, tick_color, 1.5));
            }
            canvas = canvas.child(flat_block(
                center_x - 2.0,
                center_y - 2.0,
                4.0,
                4.0,
                tokens.accent.base,
                2.0,
            ));

            // 16:9 横屏卡与 9:16 竖屏卡反相分拣位移
            canvas = canvas
                .child(block(
                    149.0,
                    8.0,
                    60.0,
                    34.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    5.0,
                    land,
                    false,
                ))
                .child(mini_label(
                    "16:9",
                    157.0 + land.dx,
                    13.0 + land.dy,
                    tokens.text.tertiary,
                ))
                .child(block(
                    188.0,
                    24.0,
                    38.0,
                    48.0,
                    tokens.accent.subtle,
                    tokens.accent.base,
                    5.0,
                    port,
                    false,
                ))
                .child(mini_label(
                    "9:16",
                    197.0 + port.dx,
                    57.0 + port.dy,
                    tokens.accent.base,
                ));
        }
        HomeTileKind::Ingest => {
            let card = motion_of(tile, "IngestCardVisual", elapsed_ms, reduce_motion);
            let bulk = motion_of(tile, "IngestBulkPacket", elapsed_ms, reduce_motion);
            let small = motion_of(tile, "IngestSmallPacket", elapsed_ms, reduce_motion);
            let lane = motion_of(tile, "IngestMiniLane", elapsed_ms, reduce_motion);
            let led = motion_of(tile, "IngestSsdLed", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(block(
                    12.0,
                    10.0,
                    52.0,
                    60.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    6.0,
                    card,
                    false,
                ))
                .child(flat_block(20.0, 16.0, 5.0, 11.0, tokens.accent.base, 1.2))
                .child(flat_block(28.0, 16.0, 5.0, 11.0, tokens.accent.border, 1.2))
                .child(flat_block(36.0, 16.0, 5.0, 11.0, tokens.accent.border, 1.2))
                .child(flat_block(
                    22.0,
                    36.0,
                    32.0,
                    24.0,
                    tokens.surface.inset,
                    3.0,
                ))
                .child(
                    div()
                        .absolute()
                        .left(px(68.0))
                        .top(px(29.0))
                        .w(px(94.0))
                        .h(px(1.25))
                        .bg(tokens.accent.border),
                )
                .child(block(
                    76.0 + bulk.dx,
                    24.5,
                    24.0,
                    9.0,
                    tokens.accent.subtle,
                    tokens.accent.base,
                    4.5,
                    bulk,
                    false,
                ))
                .child(block(
                    108.0 + small.dx,
                    24.5,
                    28.0,
                    9.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    4.5,
                    small,
                    false,
                ))
                .child(
                    div()
                        .absolute()
                        .left(px(68.0))
                        .top(px(51.0))
                        .w(px(94.0))
                        .h(px(1.0))
                        .bg(tokens.border.strong),
                )
                .child(block(
                    78.0 + lane.dx,
                    47.5,
                    20.0,
                    7.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    2.0,
                    lane,
                    false,
                ))
                .child(block(
                    168.0,
                    14.0,
                    60.0,
                    52.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    7.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(flat_block(
                    175.0,
                    21.0,
                    46.0,
                    15.0,
                    tokens.surface.inset,
                    3.5,
                ))
                .child(block(
                    180.0,
                    26.0,
                    5.0,
                    5.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.5,
                    led,
                    false,
                ))
                .child(flat_block(
                    190.0,
                    28.0,
                    24.0,
                    1.3,
                    tokens.border.strong,
                    0.6,
                ))
                .child(flat_block(
                    175.0,
                    41.0,
                    46.0,
                    18.0,
                    tokens.surface.inset,
                    3.5,
                ))
                .child(flat_block(
                    181.0,
                    47.0,
                    24.0,
                    1.2,
                    tokens.border.strong,
                    0.6,
                ))
                .child(flat_block(
                    181.0,
                    53.0,
                    32.0,
                    1.2,
                    tokens.border.normal,
                    0.6,
                ));
        }
        HomeTileKind::PhotoLayout => {
            let back = motion_of(tile, "PhotoStackBack", elapsed_ms, reduce_motion);
            let mid = motion_of(tile, "PhotoStackMid", elapsed_ms, reduce_motion);
            let front = motion_of(tile, "PhotoStackFront", elapsed_ms, reduce_motion);
            let arrow = motion_of(tile, "PhotoLayoutArrowGuide", elapsed_ms, reduce_motion);
            let hero = motion_of(tile, "PhotoLayoutHeroCell", elapsed_ms, reduce_motion);
            let tr = motion_of(tile, "PhotoLayoutTopRightCell", elapsed_ms, reduce_motion);
            let bl = motion_of(tile, "PhotoLayoutBottomLeftCell", elapsed_ms, reduce_motion);
            let br = motion_of(
                tile,
                "PhotoLayoutBottomRightCell",
                elapsed_ms,
                reduce_motion,
            );

            // 散片后卡倾斜用右上角指示点位移表达（不使用 CSS transform）
            let tilt_x = (back.rotation_deg * PI / 180.0).sin() * 10.0;
            canvas = canvas
                .child(block(
                    14.0,
                    28.0,
                    40.0,
                    28.0,
                    tokens.surface.card,
                    tokens.border.normal,
                    4.0,
                    ElementMotion {
                        dx: tilt_x,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(block(
                    24.0,
                    21.0,
                    40.0,
                    28.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    4.0,
                    mid,
                    false,
                ))
                .child(block(
                    34.0,
                    14.0,
                    40.0,
                    28.0,
                    tokens.surface.card,
                    tokens.accent.border,
                    4.0,
                    front,
                    false,
                ))
                .child(flat_block(
                    63.0 + front.dx,
                    19.0 + front.dy,
                    5.0,
                    5.0,
                    tokens.accent.base,
                    2.5,
                ))
                .child(block(
                    82.0 + arrow.dx,
                    38.0,
                    26.0,
                    3.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    1.5,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(flat_block(
                    108.0 + arrow.dx,
                    38.0,
                    6.0,
                    3.0,
                    tokens.accent.base,
                    1.5,
                ))
                .child(block(
                    121.0,
                    11.0,
                    98.0,
                    58.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    6.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(block(
                    127.0,
                    17.0,
                    38.0,
                    46.0,
                    tokens.accent.subtle,
                    tokens.accent.base,
                    3.5,
                    hero,
                    true,
                ))
                .child(block(
                    170.0,
                    17.0,
                    43.0,
                    21.0,
                    tokens.surface.inset,
                    tokens.border.strong,
                    3.0,
                    tr,
                    true,
                ))
                .child(block(
                    170.0,
                    42.0,
                    20.0,
                    21.0,
                    tokens.surface.inset,
                    tokens.border.strong,
                    3.0,
                    bl,
                    true,
                ))
                .child(block(
                    193.0,
                    42.0,
                    20.0,
                    21.0,
                    tokens.surface.inset,
                    tokens.border.strong,
                    3.0,
                    br,
                    true,
                ));
        }
        HomeTileKind::Lut => {
            let cube = motion_of(tile, "LutCubeVisual", elapsed_ms, reduce_motion);
            let divider = motion_of(tile, "LutSplitDivider", elapsed_ms, reduce_motion);
            let color = motion_of(tile, "LutColorSignal", elapsed_ms, reduce_motion);
            let color_bar = motion_of(tile, "LutColorBar", elapsed_ms, reduce_motion);
            let light = motion_of(tile, "LutLightSignal", elapsed_ms, reduce_motion);
            let light_bar = motion_of(tile, "LutLightBar", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(block(
                    14.0,
                    6.0,
                    58.0,
                    65.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    6.0,
                    cube,
                    false,
                ))
                .child(flat_block(
                    28.0 + cube.dx,
                    12.0 + cube.dy,
                    6.0,
                    6.0,
                    tokens.accent.base,
                    3.0,
                ))
                .child(flat_block(
                    53.0 + cube.dx,
                    26.0 + cube.dy,
                    5.0,
                    5.0,
                    tokens.scope.chroma,
                    2.5,
                ))
                // 前后分屏分割线：左右往复扫掠
                .child(block(
                    118.0 + divider.dx,
                    8.0,
                    1.5,
                    64.0,
                    tokens.accent.border,
                    tokens.accent.border,
                    0.75,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                // 右上色彩矢量示波器
                .child(block(
                    120.0,
                    7.0,
                    110.0,
                    31.0,
                    tokens.surface.card,
                    tokens.accent.border,
                    6.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(flat_block(
                    129.0,
                    11.5,
                    22.0,
                    22.0,
                    tokens.surface.inset,
                    11.0,
                ))
                .child(block(
                    143.5 + color.dx - (4.5 * color.sx - 4.5) / 2.0,
                    16.0 + color.dy - (4.5 * color.sy - 4.5) / 2.0,
                    4.5 * color.sx,
                    4.5 * color.sy,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.25,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(mini_label("COLOR", 160.0, 12.0, tokens.accent.base))
                .child(flat_block(
                    160.0,
                    26.0,
                    58.0,
                    3.5,
                    tokens.surface.control,
                    1.75,
                ))
                .child(block(
                    160.0,
                    26.0,
                    39.0,
                    3.5,
                    tokens.accent.base,
                    tokens.accent.base,
                    1.75,
                    color_bar,
                    false,
                ))
                // 右下 S-Log3 影调示波器
                .child(block(
                    120.0,
                    42.0,
                    110.0,
                    31.0,
                    tokens.surface.card,
                    tokens.border.normal,
                    6.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(block(
                    138.5 + light.dx - (4.5 * light.sx - 4.5) / 2.0,
                    55.0 + light.dy - (4.5 * light.sy - 4.5) / 2.0,
                    4.5 * light.sx,
                    4.5 * light.sy,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.25,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(mini_label("LIGHT", 160.0, 47.0, tokens.text.secondary))
                .child(flat_block(
                    160.0,
                    61.0,
                    58.0,
                    3.5,
                    tokens.surface.control,
                    1.75,
                ))
                .child(block(
                    160.0,
                    61.0,
                    32.0,
                    3.5,
                    tokens.scope.luma,
                    tokens.scope.luma,
                    1.75,
                    light_bar,
                    false,
                ));
        }
        HomeTileKind::Timeline => {
            let playhead = motion_of(tile, "DraftPlayheadVisual", elapsed_ms, reduce_motion);
            let v2 = motion_of(tile, "DraftClipV2Accent", elapsed_ms, reduce_motion);
            let v1 = motion_of(tile, "DraftClipV1Accent", elapsed_ms, reduce_motion);
            let xml = motion_of(tile, "DraftXmlBadge", elapsed_ms, reduce_motion);
            let marker = motion_of(tile, "DraftMarkerDot", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(flat_block(
                    10.0,
                    10.0,
                    128.0,
                    60.0,
                    tokens.surface.card,
                    6.0,
                ))
                .child(flat_block(
                    10.0,
                    22.0,
                    128.0,
                    1.0,
                    tokens.border.normal,
                    0.5,
                ))
                .child(mini_label("V2", 15.0, 27.0, tokens.text.tertiary))
                .child(block(
                    29.0,
                    27.0,
                    34.0,
                    9.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    2.5,
                    v2,
                    false,
                ))
                .child(flat_block(70.0, 27.0, 56.0, 9.0, tokens.surface.inset, 2.5))
                .child(mini_label("V1", 15.0, 40.0, tokens.text.tertiary))
                .child(flat_block(29.0, 40.0, 58.0, 9.0, tokens.surface.inset, 2.5))
                .child(block(
                    91.0,
                    40.0,
                    41.0,
                    9.0,
                    tokens.accent.subtle,
                    tokens.accent.base,
                    2.5,
                    v1,
                    false,
                ))
                .child(mini_label("A1", 15.0, 53.0, tokens.text.tertiary))
                .child(flat_block(
                    29.0,
                    53.0,
                    100.0,
                    9.0,
                    tokens.surface.inset,
                    2.5,
                ))
                .child(block(
                    62.0 + playhead.dx,
                    11.0,
                    8.0,
                    58.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(flat_block(143.0, 39.0, 22.0, 2.0, tokens.accent.base, 1.0))
                .child(flat_block(165.0, 36.0, 6.0, 8.0, tokens.accent.base, 2.0))
                .child(flat_block(
                    172.0,
                    11.0,
                    56.0,
                    62.0,
                    tokens.surface.card,
                    5.0,
                ))
                .child(block(
                    179.0,
                    28.0,
                    32.0,
                    13.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    3.0,
                    xml,
                    true,
                ))
                .child(flat_block(
                    180.0,
                    49.0,
                    38.0,
                    1.25,
                    tokens.border.strong,
                    0.6,
                ))
                .child(flat_block(
                    185.0,
                    56.0,
                    28.0,
                    1.2,
                    tokens.border.normal,
                    0.6,
                ))
                // 标记点逐次点亮
                .child(block(
                    34.0,
                    36.0,
                    3.0,
                    3.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    1.5,
                    marker,
                    false,
                ))
                .child(block(
                    96.0,
                    49.0,
                    3.0,
                    3.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    1.5,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0 - marker.opacity * 0.75,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ));
        }
        HomeTileKind::Watermark => {
            let ghost = motion_of(tile, "WatermarkBatchGhost", elapsed_ms, reduce_motion);
            let guide = motion_of(tile, "WatermarkGuideLines", elapsed_ms, reduce_motion);
            let stamp = motion_of(tile, "WatermarkStamp", elapsed_ms, reduce_motion);
            let land_stamp = motion_of(tile, "WatermarkLandscapeStamp", elapsed_ms, reduce_motion);
            let ripple = motion_of(tile, "WatermarkRipple", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(block(
                    24.0,
                    14.0,
                    96.0,
                    56.0,
                    tokens.surface.card,
                    tokens.border.normal,
                    6.0,
                    ghost,
                    false,
                ))
                .child(flat_block(32.0, 18.0, 98.0, 54.0, tokens.surface.card, 6.0))
                .child(flat_block(46.0, 28.0, 8.0, 8.0, tokens.surface.inset, 4.0))
                .child(block(
                    40.0,
                    58.0,
                    20.0,
                    7.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    2.0,
                    land_stamp,
                    true,
                ))
                // 竖版前景成片
                .child(flat_block(140.0, 8.0, 56.0, 66.0, tokens.surface.card, 6.0))
                .child(block(
                    140.0,
                    48.0,
                    56.0,
                    1.0,
                    tokens.accent.border,
                    tokens.accent.border,
                    0.5,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: guide.opacity,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(block(
                    173.0,
                    48.0,
                    1.0,
                    26.0,
                    tokens.accent.border,
                    tokens.accent.border,
                    0.5,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: guide.opacity,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                // 透明波纹扩散
                .child(block(
                    173.0 - (17.0 * ripple.sx - 17.0) / 2.0,
                    60.0 - (8.0 * ripple.sy - 8.0) / 2.0,
                    17.0 * ripple.sx,
                    8.0 * ripple.sy,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    4.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: ripple.opacity,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    false,
                ))
                .child(block(
                    173.0,
                    60.0,
                    17.0,
                    8.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.5,
                    stamp,
                    true,
                ))
                .child(mini_label("×N", 204.0, 14.0, tokens.accent.base))
                .child(mini_label("PNG", 204.0, 58.0, tokens.text.tertiary));
        }
        HomeTileKind::FormatConvert => {
            let ring = motion_of(tile, "ConvertHubRing", elapsed_ms, reduce_motion);
            let top = motion_of(tile, "ConvertHubArrowTop", elapsed_ms, reduce_motion);
            let bottom = motion_of(tile, "ConvertHubArrowBottom", elapsed_ms, reduce_motion);
            let capsule = motion_of(tile, "ConvertCapsule", elapsed_ms, reduce_motion);
            let done = motion_of(tile, "ConvertDoneBadge", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(block(
                    12.0,
                    10.0,
                    46.0,
                    17.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    4.0,
                    capsule,
                    false,
                ))
                .child(mini_label(
                    "MOV",
                    24.0 + capsule.dx,
                    13.0,
                    tokens.text.secondary,
                ))
                .child(flat_block(12.0, 31.5, 46.0, 17.0, tokens.surface.card, 4.0))
                .child(mini_label("JPG", 24.0, 34.5, tokens.text.secondary))
                .child(flat_block(
                    12.0,
                    53.0,
                    46.0,
                    17.0,
                    tokens.accent.subtle,
                    4.0,
                ))
                .child(mini_label("NCM", 23.0, 56.0, tokens.accent.base))
                .child(flat_block(58.0, 18.0, 38.0, 1.2, tokens.border.strong, 0.6))
                .child(flat_block(58.0, 40.0, 38.0, 1.2, tokens.border.strong, 0.6))
                .child(flat_block(58.0, 61.0, 38.0, 1.2, tokens.border.strong, 0.6))
                .child(flat_block(
                    96.0,
                    20.0,
                    40.0,
                    40.0,
                    tokens.surface.card,
                    20.0,
                ))
                // 枢纽虚线环：用旋转角驱动六个环绕刻度点表达 360° 永动
                .child(flat_block(
                    96.0,
                    20.0,
                    40.0,
                    1.35,
                    tokens.accent.border,
                    0.6,
                ))
                .child(mini_label("⇄", 109.0 + top.dx, 28.0, tokens.accent.base))
                .child(mini_label(
                    "⇆",
                    109.0 + bottom.dx,
                    34.0,
                    tokens.text.secondary,
                ))
                .child(flat_block(136.0, 39.0, 23.0, 2.0, tokens.accent.base, 1.0))
                .child(flat_block(159.0, 36.0, 6.0, 8.0, tokens.accent.base, 2.0))
                .child(flat_block(
                    163.0,
                    12.0,
                    66.0,
                    56.0,
                    tokens.surface.card,
                    6.0,
                ))
                .child(mini_label("FLAC · PNG", 171.0, 19.0, tokens.accent.base));
            for (index, track_index) in (1..=6).enumerate() {
                let bar = motion_of(
                    tile,
                    match track_index {
                        1 => "ConvertEqBar1",
                        2 => "ConvertEqBar2",
                        3 => "ConvertEqBar3",
                        4 => "ConvertEqBar4",
                        5 => "ConvertEqBar5",
                        _ => "ConvertEqBar6",
                    },
                    elapsed_ms,
                    reduce_motion,
                );
                let base_h = [8.0, 14.0, 18.0, 10.0, 16.0, 6.0][index];
                let base_y = [27.0, 24.0, 22.0, 26.0, 23.0, 28.0][index];
                let color = if index % 2 == 0 {
                    tokens.border.strong
                } else {
                    tokens.accent.base
                };
                let height = (base_h * bar.sy).max(2.0);
                canvas = canvas.child(flat_block(
                    174.0 + index as f32 * 6.0,
                    base_y + base_h - height,
                    2.0,
                    height,
                    color,
                    1.0,
                ));
            }
            canvas = canvas
                .child(block(
                    212.0,
                    24.0,
                    11.0,
                    11.0,
                    tokens.accent.subtle,
                    tokens.accent.base,
                    5.5,
                    done,
                    true,
                ))
                .child(flat_block(
                    172.0,
                    47.0,
                    50.0,
                    1.0,
                    tokens.border.normal,
                    0.5,
                ));
            // 环上六枚刻度随 ring 旋转角绕圆心分布
            let rad = ring.rotation_deg * PI / 180.0;
            for index in 0..6 {
                let angle = rad + index as f32 * PI / 3.0;
                let dot_x = 116.0 + angle.cos() * 15.0;
                let dot_y = 40.0 + angle.sin() * 15.0;
                canvas = canvas.child(flat_block(
                    dot_x,
                    dot_y,
                    2.5,
                    2.5,
                    tokens.accent.border,
                    1.25,
                ));
            }
        }
        HomeTileKind::AssetParser => {
            let beam = motion_of(tile, "ParserScanBeam", elapsed_ms, reduce_motion);
            let quality = motion_of(tile, "ParserQuality4K", elapsed_ms, reduce_motion);
            let play = motion_of(tile, "ParserPlayTriangle", elapsed_ms, reduce_motion);
            let badge = motion_of(tile, "ParserDownloadBadge", elapsed_ms, reduce_motion);
            let arrow = motion_of(tile, "ParserDownloadArrow", elapsed_ms, reduce_motion);
            let result = motion_of(tile, "ParserResultCard", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(flat_block(
                    10.0,
                    14.0,
                    96.0,
                    24.0,
                    tokens.surface.card,
                    12.0,
                ))
                .child(block(
                    28.0 + beam.dx,
                    18.0,
                    18.0,
                    16.0,
                    tokens.accent.subtle,
                    tokens.accent.subtle,
                    6.0,
                    beam,
                    false,
                ))
                .child(flat_block(18.0, 22.0, 8.0, 8.0, tokens.surface.inset, 4.0))
                .child(flat_block(
                    31.0,
                    25.5,
                    41.0,
                    1.4,
                    tokens.text.secondary,
                    0.7,
                ))
                .child(flat_block(78.0, 25.5, 18.0, 1.4, tokens.border.strong, 0.7))
                .child(flat_block(14.0, 48.0, 28.0, 16.0, tokens.surface.card, 4.0))
                .child(mini_label("URL", 20.0, 51.0, tokens.text.tertiary))
                .child(block(
                    48.0,
                    48.0,
                    28.0,
                    16.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    4.0,
                    quality,
                    true,
                ))
                .child(mini_label("4K", 56.0, 51.0, tokens.accent.base))
                .child(flat_block(82.0, 48.0, 24.0, 16.0, tokens.surface.card, 4.0))
                .child(mini_label("HD", 87.0, 51.0, tokens.text.tertiary))
                .child(flat_block(106.0, 25.0, 22.0, 2.0, tokens.accent.base, 1.0))
                .child(flat_block(123.0, 22.0, 6.0, 8.0, tokens.accent.base, 2.0))
                // 右侧结果卡：错峰浮现
                .child(block(
                    134.0,
                    10.0,
                    88.0,
                    56.0,
                    tokens.surface.card,
                    tokens.border.strong,
                    7.0,
                    result,
                    false,
                ))
                .child(flat_block(
                    141.0,
                    17.0,
                    56.0,
                    30.0,
                    tokens.surface.inset,
                    4.0,
                ))
                .child(block(
                    163.0,
                    24.0,
                    14.0,
                    16.0,
                    tokens.accent.subtle,
                    tokens.accent.base,
                    4.0,
                    play,
                    true,
                ))
                .child(flat_block(
                    141.0,
                    55.0,
                    39.0,
                    1.3,
                    tokens.border.strong,
                    0.6,
                ))
                .child(flat_block(
                    141.0,
                    60.0,
                    26.0,
                    1.15,
                    tokens.border.normal,
                    0.6,
                ))
                .child(block(
                    198.0,
                    44.0,
                    28.0,
                    28.0,
                    tokens.surface.card,
                    tokens.accent.base,
                    14.0,
                    badge,
                    true,
                ))
                .child(block(
                    207.0 + arrow.dx,
                    52.0 + arrow.dy,
                    3.0,
                    8.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    1.5,
                    arrow,
                    false,
                ));
        }
        HomeTileKind::BossKey => {
            let keycap = motion_of(tile, "BossAccentKeycap", elapsed_ms, reduce_motion);
            let second = motion_of(tile, "BossSecondKeycap", elapsed_ms, reduce_motion);
            let pulse = motion_of(tile, "BossSignalPulse", elapsed_ms, reduce_motion);
            let stealth = motion_of(tile, "BossStealthVisual", elapsed_ms, reduce_motion);

            canvas = canvas
                .child(flat_block(10.0, 18.0, 74.0, 44.0, tokens.surface.card, 7.0))
                .child(mini_label("HOTKEY", 18.0, 23.0, tokens.text.tertiary))
                // 机械双键帽（使用 tokens.keycap 立体键帽色，交替按下）
                .child(block(
                    17.0,
                    36.0,
                    18.0,
                    18.0,
                    tokens.keycap.top,
                    tokens.keycap.side,
                    4.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: second.dy,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    true,
                ))
                .child(flat_block(
                    24.0,
                    45.0 + second.dy,
                    6.0,
                    1.2,
                    tokens.text.secondary,
                    0.6,
                ))
                .child(block(
                    38.0,
                    36.0,
                    18.0,
                    18.0,
                    tokens.keycap.bottom,
                    tokens.keycap.side,
                    4.0,
                    ElementMotion {
                        dx: 0.0,
                        dy: 0.0,
                        opacity: 1.0,
                        sx: 1.0,
                        sy: 1.0,
                        rotation_deg: 0.0,
                    },
                    true,
                ))
                .child(flat_block(45.0, 45.0, 6.0, 1.2, tokens.text.secondary, 0.6))
                .child(block(
                    59.0,
                    36.0,
                    18.0,
                    18.0,
                    tokens.keycap.accent_top,
                    tokens.keycap.accent_side,
                    4.0,
                    keycap,
                    true,
                ))
                .child(flat_block(
                    65.0,
                    45.0 + keycap.dy,
                    6.0,
                    1.35,
                    tokens.text.on_accent,
                    0.6,
                ))
                // 脉冲线与信号点
                .child(flat_block(84.0, 40.0, 20.0, 1.1, tokens.accent.base, 0.5))
                .child(block(
                    84.0 + pulse.dx,
                    37.5,
                    5.0,
                    5.0,
                    tokens.accent.base,
                    tokens.accent.base,
                    2.5,
                    pulse,
                    false,
                ))
                .child(flat_block(99.5, 36.0, 5.0, 8.0, tokens.accent.base, 2.0))
                // 显示器与伪装窗口
                .child(flat_block(
                    108.0,
                    8.0,
                    120.0,
                    58.0,
                    tokens.surface.card,
                    7.0,
                ))
                .child(flat_block(
                    116.0,
                    16.0,
                    48.0,
                    34.0,
                    tokens.surface.inset,
                    4.0,
                ))
                .child(flat_block(
                    121.0,
                    23.0,
                    22.0,
                    1.3,
                    tokens.text.tertiary,
                    0.6,
                ))
                .child(flat_block(
                    121.0,
                    30.0,
                    35.0,
                    1.1,
                    tokens.border.normal,
                    0.6,
                ))
                .child(block(
                    156.0,
                    20.0,
                    64.0,
                    36.0,
                    tokens.accent.subtle,
                    tokens.accent.border,
                    4.5,
                    stealth,
                    true,
                ))
                .child(flat_block(
                    168.0 - (22.0 * stealth.sx - 22.0) / 2.0,
                    27.0 + stealth.dy - (22.0 * stealth.sy - 22.0) / 2.0,
                    22.0 * stealth.sx,
                    22.0 * stealth.sy,
                    tokens.surface.card,
                    11.0,
                ))
                .child(flat_block(
                    114.0,
                    59.0,
                    108.0,
                    3.5,
                    tokens.surface.control,
                    1.75,
                ))
                .child(flat_block(216.0, 59.3, 3.0, 3.0, tokens.accent.base, 1.5));
        }
    }
    canvas.into_any_element()
}

/// 卡片右上角箭头（悬停时轻移并提亮，与卡片专属循环动效独立）。
pub fn arrow_element(tokens: &Tokens, hovered: bool) -> AnyElement {
    div()
        .absolute()
        .right(px(if hovered { 10.5 } else { 14.0 }))
        .top(px(if hovered { 10.5 } else { 14.0 }))
        .text_size(px(font_size::CAPTION))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(if hovered {
            tokens.accent.text
        } else {
            tokens.text.tertiary
        })
        .opacity(if hovered { 1.0 } else { 0.62 })
        .child("↗")
        .into_any_element()
}

pub fn keycap_badge(tokens: &Tokens, label: &str, modifier: bool, min_width: f32) -> AnyElement {
    let bg = if modifier {
        tokens.surface.inset
    } else {
        tokens.accent.base
    };
    let border = if modifier {
        tokens.border.strong
    } else {
        tokens.accent.base
    };
    let fg = if modifier {
        tokens.text.primary
    } else {
        tokens.text.on_accent
    };
    div()
        .h(px(height_keycap()))
        .min_w(px(min_width))
        .px(px(6.0))
        .rounded(px(radius::TAG))
        .bg(bg)
        .border_1()
        .border_color(border)
        .flex()
        .items_center()
        .justify_center()
        .text_size(px(font_size::BADGE_SMALL))
        .font_family(fonts::MONO)
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(fg)
        .child(label.to_string())
        .into_any_element()
}

fn height_keycap() -> f32 {
    22.0
}
