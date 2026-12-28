---
version: alpha
name: MediaTools
description: MediaTools WinUI 3 桌面工作台设计系统。口径以 decisions.md 定版与本仓 v1.0.130（7e3860e）代码为准。强调色跟随系统；外壳为不透明纯色（窗口级 Mica/SystemBackdrop 已禁用）；顶栏胶囊使用 AcrylicBrush。ThemeResource 键名与出处写在正文。
colors:
  primary: "#0067C0"
  on-primary: "#FFFFFF"
  secondary: "#3F3F46"
  tertiary: "#DC2626"
  neutral: "#F3F4F6"
  error: "#DC2626"
  success: "#16A34A"
  warning: "#D97706"
  light:
    surface: "#F3F4F6"
    on-surface: "#09090B"
    surface-container: "#FFFFFF"
    surface-container-low: "#F7F7FA"
    surface-recessed: "#E9EBEF"
    surface-control: "#EEEFF3"
    on-surface-secondary: "#3F3F46"
    on-surface-tertiary: "#63636E"
    outline: "#E2E2E8"
    outline-strong: "#C8C8D2"
    outline-subtle: "#ECECF0"
    toast-surface: "#FFFFFF"
    toast-outline: "#D8D8E0"
    media-stage: "#F3F4F6"
    hover: "#0A09090B"
    pressed: "#1409090B"
    overlay: "#7009090B"
    primary-action: "#09090B"
    on-primary-action: "#FAFAFA"
    caption-close: "#DC2626"
    topbar-capsule-fallback: "#D9FFFFFF"
    topbar-active-pill: "#F2FFFFFF"
    home-tile-pressed: "#F7F8FA"
    error: "#DC2626"
    success: "#16A34A"
    warning: "#D97706"
  dark:
    surface: "#0C0C0E"
    on-surface: "#FAFAFA"
    surface-container: "#14141A"
    surface-container-low: "#191920"
    surface-recessed: "#0E0E13"
    surface-control: "#202029"
    on-surface-secondary: "#D4D4D8"
    on-surface-tertiary: "#9E9EA9"
    outline: "#24242E"
    outline-strong: "#363643"
    outline-subtle: "#1B1B20"
    toast-surface: "#18181F"
    toast-outline: "#343440"
    media-stage: "#0C0C0E"
    hover: "#10FFFFFF"
    pressed: "#1AFFFFFF"
    overlay: "#8C09090B"
    primary-action: "#FAFAFA"
    on-primary-action: "#09090B"
    caption-close: "#DC2626"
    topbar-capsule-fallback: "#CC141418"
    topbar-active-pill: "#28FFFFFF"
    home-tile-hover: "#1A1A23"
    home-tile-pressed: "#101015"
    error: "#F87171"
    success: "#4ADE80"
    warning: "#FBBF24"
typography:
  greeting:
    fontFamily: Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI
    fontSize: 26px
    fontWeight: 600
  headline:
    fontFamily: Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI
    fontSize: 24px
    fontWeight: 600
  card-title:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 15px
    fontWeight: 600
  body:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 13.5px
    fontWeight: 400
  body-medium:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 13.5px
    fontWeight: 500
  button-primary:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 13.5px
    fontWeight: 600
  button-secondary:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 13px
    fontWeight: 500
  caption:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 12px
    fontWeight: 400
  label:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 12px
    fontWeight: 600
    letterSpacing: 0.06em
  counter:
    fontFamily: Cascadia Mono, Consolas
    fontSize: 19px
    fontWeight: 600
  toast:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 13px
    fontWeight: 500
    lineHeight: 19px
  toast-subtitle:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 12px
    fontWeight: 400
    lineHeight: 17px
  brand:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 14px
    fontWeight: 600
  nav:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 13px
    fontWeight: 500
  dock-label:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 12.5px
    fontWeight: 500
  home-title:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 14.5px
    fontWeight: 600
  home-label:
    fontFamily: Cascadia Mono, Consolas
    fontSize: 11.5px
    fontWeight: 500
    letterSpacing: 0.04em
  compact:
    fontFamily: Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI
    fontSize: 12.5px
    fontWeight: 500
rounded:
  none: 0px
  tag: 6px
  compact: 7px
  sm: 8px
  keycap: 10px
  md: 12px
  home-shadow-mask: 14px
  dock-item: 16px
  capsule: 20px
  full: 9999px
spacing:
  0: 0px
  2: 2px
  xs: 4px
  sm: 8px
  md: 16px
  lg: 24px
  xl: 32px
  40: 40px
  48: 48px
  56: 56px
  64: 64px
  72: 72px
  card-gap: 16px
  section-gap: 24px
  row-gap: 8px
  header-gap: 16px
  page-inset: 24px
  page-inset-narrow: 16px
  page-top: 24px
  page-bottom: 32px
  card-inset: 16px
  compact-card-inset: 8px
  topbar-clearance: 56px
  sidebar-width: 212px
  settings-nav-width: 172px
  parser-history-width: 344px
  parser-max-width: 1280px
  settings-max-width: 880px
  settings-page-max-width: 900px
  home-gap: 12px
  home-gap-spacious: 14px
motion:
  selection:
    duration: 68ms
    delay: 0ms
    timingFunction: linear
  button-press:
    duration: 26ms
    delay: 0ms
    timingFunction: linear
  button-release:
    duration: 58ms
    delay: 0ms
    timingFunction: linear
  page-slide:
    duration: 92ms
    delay: 0ms
    timingFunction: cubic-bezier(0.16, 1, 0.30, 1)
  page-fade:
    duration: 78ms
    delay: 0ms
    timingFunction: cubic-bezier(0.16, 1, 0.30, 1)
  toast-enter:
    duration: 260ms
    delay: 0ms
    timingFunction: cubic-bezier(0.16, 1, 0.3, 1)
  hover:
    duration: 18ms
    delay: 0ms
    timingFunction: linear
  toggle:
    duration: 17ms
    delay: 0ms
    timingFunction: linear
  reselect:
    duration: 30ms
    delay: 0ms
    timingFunction: linear
  dock-adjacent:
    duration: 73.5ms
    delay: 0ms
    timingFunction: linear
  visual-state:
    duration: 140ms
    delay: 0ms
    timingFunction: linear
  toast-hold:
    duration: 2600ms
    delay: 0ms
    timingFunction: linear
components:
  button-primary:
    backgroundColor: "{colors.light.primary-action}"
    textColor: "{colors.light.on-primary-action}"
    typography: "{typography.button-primary}"
    rounded: "{rounded.sm}"
    padding: 14px
    height: 34px
  button-primary-dark:
    backgroundColor: "{colors.dark.primary-action}"
    textColor: "{colors.dark.on-primary-action}"
    typography: "{typography.button-primary}"
    rounded: "{rounded.sm}"
    height: 34px
  button-cta:
    backgroundColor: "{colors.light.primary-action}"
    textColor: "{colors.light.on-primary-action}"
    rounded: "{rounded.sm}"
    padding: 16px
    height: 38px
  button-secondary:
    backgroundColor: "{colors.light.surface-container}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.button-secondary}"
    rounded: "{rounded.sm}"
    padding: 12px
    height: 34px
  button-compact:
    backgroundColor: "{colors.light.surface-container}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.compact}"
    rounded: "{rounded.compact}"
    padding: 10px
    height: 28px
  button-ghost:
    textColor: "{colors.light.on-surface-secondary}"
    typography: "{typography.button-secondary}"
    rounded: "{rounded.sm}"
    padding: 8px
    height: 28px
  button-icon:
    rounded: "{rounded.compact}"
    size: 28px
    height: 28px
    width: 28px
  button-circle-topbar:
    backgroundColor: "{colors.light.topbar-capsule-fallback}"
    textColor: "{colors.light.on-surface-secondary}"
    rounded: "{rounded.capsule}"
    size: 40px
    height: 40px
    width: 40px
  toast:
    backgroundColor: "{colors.light.toast-surface}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.toast}"
    rounded: "{rounded.full}"
    padding: 18px
  toast-error:
    backgroundColor: "{colors.light.toast-surface}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.toast}"
    rounded: "{rounded.full}"
  card:
    backgroundColor: "{colors.light.surface-container}"
    textColor: "{colors.light.on-surface}"
    rounded: "{rounded.md}"
    padding: 16px
  home-tile:
    backgroundColor: "{colors.light.surface-container}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.home-title}"
    rounded: "{rounded.md}"
    padding: 16px
    height: 182px
  sidebar:
    backgroundColor: "{colors.light.surface}"
    width: 212px
  sidebar-item:
    textColor: "{colors.light.on-surface-secondary}"
    typography: "{typography.nav}"
    rounded: "{rounded.sm}"
    height: 36px
    padding: 11px
  topbar-capsule:
    backgroundColor: "{colors.light.topbar-capsule-fallback}"
    rounded: "{rounded.capsule}"
    height: 40px
  brand-capsule:
    backgroundColor: "{colors.light.topbar-capsule-fallback}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.brand}"
    rounded: "{rounded.capsule}"
    height: 40px
    padding: 16px
  dock-item:
    textColor: "{colors.light.on-surface-tertiary}"
    typography: "{typography.dock-label}"
    rounded: "{rounded.dock-item}"
    height: 32px
    width: 40px
  expander:
    backgroundColor: "{colors.light.surface-container}"
    textColor: "{colors.light.on-surface}"
    rounded: "{rounded.sm}"
    padding: 10px
    height: 36px
  input:
    backgroundColor: "{colors.light.surface-recessed}"
    textColor: "{colors.light.on-surface}"
    typography: "{typography.body}"
    rounded: "{rounded.sm}"
    height: 32px
    padding: 9px
  toggle-switch:
    rounded: "{rounded.keycap}"
    width: 36px
    height: 20px
  segment:
    backgroundColor: "{colors.light.surface-recessed}"
    rounded: "{rounded.sm}"
    padding: 2px
  media-stage:
    backgroundColor: "{colors.light.media-stage}"
    rounded: "{rounded.none}"
  parser-history-card:
    backgroundColor: "{colors.light.surface-container-low}"
    rounded: "{rounded.keycap}"
    padding: 10px
    height: 118px
  settings-row:
    textColor: "{colors.light.on-surface}"
    typography: "{typography.body-medium}"
    padding: 12px
---

# MediaTools 设计系统

基线：本 worktree `v1.0.130`（`7e3860e`）。定版口径正本：记忆仓 `projects/mediatools/decisions.md`。令牌值取自本仓代码，并在正文标注出处文件。旧规范 `old-DESIGN-SPEC-v1.md` 只继承仍成立的主张。

## Overview

MediaTools 是面向 Windows 摄影与视频后期的本地素材工作台（WinUI 3）。界面性格继承旧规范仍成立的四条主张：**Win11 Fluent 原生观感**、**跟随系统强调色**、**安静可靠不抢戏**、**功能密度优先**。个性交给系统主题与强调色；装饰降到最低。

现行外壳是不透明纯色底 `StudioWindowBrush`。`MainWindow.xaml.cs` 的 `ConfigureBackdrop()` 将 `SystemBackdrop` 设为 `null`，窗口级 Mica 已禁用。顶栏悬浮胶囊使用 `AcrylicBrush` 半透明，内容铺满并从胶囊下方透出。

页面共 11 个，注册于 `StudioTaskHub.cs` 的 `StudioPages.Order` / `Titles`：概览、收卡台、素材整理、时间线转换、分离 LUT、批量水印、老板键、设置、媒体解析、照片拼版、格式转换。导航同时提供顶部图标坞与可收放侧边栏。

两条性能红线（decisions.md）：性能提升靠把实现做快；全部动效与功能都保留；任何改动都不得引入行为回归。

动效配方来源：夏夏的AI灵感 `xiaxia-motion-library`（MIT）第 37 期 01「伸缩标签」与第 29 期 08「重力回弹」。网页库代码不直搬 WinUI，只借时序与弹簧参数。README 致谢区已列 `xiaxia-motion-library`。备料正本：`mediatools-motion-spec-20261227.md`。手感以 2026-12-28 主人真机定版与本仓 `StudioInteractionMotion.cs` 现行参数为准。

拿不准或代码未给出的数值，正文标「待核」，不编造。

## Colors

调色是冷灰中性底加单点强调色。浅色外壳 `#F3F4F6`，深色外壳 `#0C0C0E`，卡片分别为 `#FFFFFF` / `#14141A`。正文主色浅色 `#09090B`、深色 `#FAFAFA`。语义色：成功、警告、错误各有实色与浅底。

强调色默认跟随 Windows 系统色（`WinUiSettings.FollowAccentColor = true`）。`AccentResources.Apply` 把系统 `UIColorType.Accent` 写入 `SystemAccentColor` 与 `StudioAccentBrush`。关闭跟随后使用自定义色；规范化失败时回落 `AccentColorSettings.DefaultColor` = `#0067C0`。frontmatter 的 `colors.primary` 记录该回落值，运行时以系统色为准。设置页另提供预设色块，其中 Windows 蓝为 `#0078D4`。

主操作按钮走黑白对调，不走强调色填充：浅色 `StudioPrimaryActionBackgroundBrush` `#09090B` 配 `#FAFAFA` 字；深色 `#FAFAFA` 底配 `#09090B` 字。强调色用于选中、进度、焦点描边、侧栏指示条与坞选中前景。

高对比字典 `HighContrast` 全部映射到 `SystemColor*`，无固定 hex。

ThemeResource 键与浅/深色值（`Themes/StudioTokens.xaml`）：

| ThemeResource 键 | 浅色 Light | 深色 Default | 用途 |
|---|---|---|---|
| `StudioWindowBrush` | `#F3F4F6` | `#0C0C0E` | 窗口与侧栏底 |
| `StudioSurfaceCardBrush` | `#FFFFFF` | `#14141A` | 卡片 |
| `StudioSurfaceInsetBrush` | `#F7F7FA` | `#191920` | 内嵌面 |
| `StudioSurfaceRecessedBrush` | `#E9EBEF` | `#0E0E13` | 凹槽、输入底 |
| `StudioSurfaceControlBrush` | `#EEEFF3` | `#202029` | 控件底 |
| `StudioTextPrimaryBrush` | `#09090B` | `#FAFAFA` | 标题正文 |
| `StudioTextSecondaryBrush` | `#3F3F46` | `#D4D4D8` | 次级说明 |
| `StudioTextTertiaryBrush` | `#63636E` | `#9E9EA9` | 提示 |
| `StudioBorderBrush` | `#E2E2E8` | `#24242E` | 默认描边 |
| `StudioBorderStrongBrush` | `#C8C8D2` | `#363643` | 强描边 |
| `StudioToastBackgroundBrush` | `#FFFFFF` | `#18181F` | Toast 底 |
| `StudioToastBorderBrush` | `#D8D8E0` | `#343440` | Toast 常态描边 |
| `StudioErrorBrush` | `#DC2626` | `#F87171` | 错误、Toast 错误描边 |
| `StudioSuccessBrush` | `#16A34A` | `#4ADE80` | 成功 |
| `StudioWarningBrush` | `#D97706` | `#FBBF24` | 警告 |
| `StudioMediaStageBrush` | `#F3F4F6` | `#0C0C0E` | 播放框 / LUT 舞台，与外壳同色 |
| `StudioAccentBrush` | `SystemAccentColor` | `SystemAccentColor` | 强调色 |
| `StudioTopBarCapsuleBrush` | Acrylic 白雾，Fallback `#D9FFFFFF` | Acrylic 深烟，Fallback `#CC141418` | 顶栏胶囊 |

浅色顶栏 Acrylic：`TintColor=#FFFFFFFF`，`TintOpacity=0.62`，`TintLuminosityOpacity=0.56`。深色：`TintColor=#FF141418`，`TintOpacity=0.56`，`TintLuminosityOpacity=0.46`。frontmatter 胶囊色取 FallbackColor，便于机器读取。

`AccentResources.Apply` 运行时把 `StudioAccentSubtleBrush` 写成强调色透明度 `0.08`。XAML 初值浅色 `0.10`、深色 `0.12`，以运行时写入为准。

旧规范里的 `--bg-app` `#F3F3F3` / `#202020`、成功 `#0F7B0F` 等 WPF 汇编值已不对应当前字典，不写入本文件令牌。

## Typography

字体使用 Windows 内建族，不随包携带第三方字体（`StudioTokens.xaml`）：

- 界面默认：`ContentControlThemeFontFamily` = `Segoe UI Variable, Segoe UI, Microsoft YaHei UI`
- 展示：`StudioDisplayFontFamily` = `Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI`
- 正文：`StudioTextFontFamily` = `Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI`
- 等宽：`StudioMonoFontFamily` = `Cascadia Mono, Consolas`

设置页可改界面字体，保存后下次启动生效。

字号阶梯（`StudioTokens.xaml` 与页面实测）：

| 角色 | 令牌 / 出处 | 字号 | 字重 |
|---|---|---|---|
| 首页问候 | `StudioGreetingFontSize` | 26 | 待核（令牌未绑字重） |
| 页标题 | `StudioTitleFontSize` | 24 | 待核 |
| 卡片标题 | `StudioCardTitleFontSize` | 15 | SemiBold（旧审计与首页 `HomeTitle` 14.5 SemiBold 并存，首页卡标题以 `HomePage.xaml` 为准） |
| 正文 | `StudioBodyFontSize` | 13.5 | TextBox / ComboBox 用 13.5 |
| 说明 | `StudioCaptionFontSize` | 12 | Regular |
| 区段小标 | `StudioLabelFontSize` | 12 | SemiBold；`StudioLabelCharacterSpacing` = 60，按 WinUI 千分之一 em 记为 `0.06em` |
| 计数 | `StudioCounterFontSize` | 19 | SemiBold，Tabular |
| 品牌名 | `MainWindow.xaml` `AppNameText` | 14 | SemiBold |
| 坞标签 | `MainWindow.xaml` | 12.5 | Medium |
| Toast 主文 | `MainWindow.xaml` `ToastText` | 13 | Medium，行高 19 |
| Toast 副文 | `ToastSubText` | 12 | Regular，行高 17 |

多数层级未在代码里写死 `LineHeight`，这些行高标「待核」。旧规范 H1 26px、正文 14px 已不对应当前阶梯。

## Layout

布局是单窗口工作台：顶栏高 56px 悬浮，内容铺满到窗口顶部，页面用 `StudioTopBarClearance` = 56 与 `StudioPagePaddingWide` = `24,68,24,32` 避开顶栏。窄窗 `StudioPagePaddingNarrow` = `16,66,16,24`。

间距基数以 8 为主，并保留 2 / 4 半步（`StudioSpace*`）。卡片内边距 `StudioCardPadding` = 16，紧凑卡 `StudioCompactCardInset` = 8。卡距双档：`StudioCardGap` = 16（工具双栏），`StudioSectionGap` = 24（分组阅读）。设置页内容 `MaxWidth` 页面写 900，令牌 `StudioSettingsMaxWidth` = 880，两处并存，改版时先对代码。

断点：导航 `StudioNavigationBreakpoint` = 720，搜索 `StudioSearchBreakpoint` = 860，页中 `StudioPageMediumBreakpoint` = 1080，页窄 `StudioPageNarrowBreakpoint` = 760。首页网格另用 `HomeGridLayout`：宽 ≥1000 为 3 列，≥680 为 2 列，否则 1 列；间距宽屏 12、≥1440 为 14。

侧栏展开宽 `OpenPaneLength` = 212（`MainWindow.xaml`）。解析页历史列宽 344，内容最大宽 1280。设置快捷跳转栏宽 172。

解析页结构（decisions 定版 + `AssetParserPage.xaml`）：输入整行常驻顶部，可直接继续粘贴解析；结果只出现在中区；历史在右侧整列常驻、区内滚动；结果与历史互不顶挤。格式转换历史为底部单列条状列表，从顶部往下排。

首页九卡等宽等高。宽屏默认 3×3。行高桌面最小 186、最大 224，窄窗 182（`HomeGridLayout.cs`）。

## Elevation & Depth

层次靠色面与 1px 描边，不靠重阴影。窗口、侧栏、内容共用 `StudioWindowBrush`。卡片用 `StudioSurfaceCardBrush` 加 `StudioCardBevelBorderBrush`。凹槽用 `StudioSurfaceRecessedBrush`。

`MainWindow.xaml.cs` 记录：ThemeShadow / BrushTransition 已移除；CommandOverlay 改用实色，Acrylic 已从命令层拿掉。顶栏胶囊是现行仍保留的 Acrylic 半透明层。

按钮按压底块使用 Composition `DropShadow`：浅色阴影色 `rgb(15,23,42)`，深色黑，Opacity `0.12`，BlurRadius `3`，Offset Y=`1`（`MainWindow.Visuals.cs`）。阴影按按钮自身 `CornerRadius` 做 `RectangleClip` 同形裁切，圆角与胶囊四角不露出方形残影。点击处留黑块、顶栏圆钮黑晕属于已定版要修掉的缺陷。

首页卡模板内有 `TileShadowMask`，`RadiusX/Y=14`，与卡圆角 12 不是同一数值。

媒体舞台 `StudioMediaStageBrush` 与外壳同色，画幅细边 `StudioMediaFrameRimBrush`，无整块黑框，无发光呼吸。

## Shapes

圆角取自 `StudioTokens.xaml` 与控件实测，不用旧规范 4 / 8 / 12 三档：

| 令牌 / 控件 | 值 | 出处 |
|---|---|---|
| `StudioCardRadius` / `StudioBentoRadius` / `StudioCommandRadius` | 12 | 卡片、首页卡、命令面板 |
| `StudioButtonRadius` / `StudioInputRadius` / `StudioNavRadius` | 8 | 按钮、输入、导航、Expander、分段槽 |
| `StudioTagRadius` | 6 | 标签 |
| `StudioSegmentToggleStyle` CornerRadius | 6 | 分段项 |
| `StudioCompactButtonStyle` CornerRadius | 7 | 紧凑按钮 |
| `StudioKeycapRadius` | 10 | 键帽；解析历史卡 CornerRadius 10 |
| 顶栏坞项 | 16 | `StudioTopNavButtonStyle`，高 32 |
| 顶栏胶囊 / 品牌胶囊 / 圆钮 | 20 | 高 40，正圆胶囊 |
| Toast | 高度的一半 | `OnToastHostSizeChanged`；初始 CornerRadius 18 |
| `StudioToggleSwitch` | 10 | 高 20 的胶囊轨道 |

边框统一 1px。开关轨道 36×20，旋钮 14。侧栏选中指示条 3×18，圆角 1.5。

## Motion & Micro-interaction

全应用动效开关：`StudioMotion.Enabled` = 未开 `no-motion` 且系统动画效果开启。关闭后瞬时落到终态。

配方来源与致谢：时序与弹簧参数借自夏夏的AI灵感 `xiaxia-motion-library` 01「伸缩标签」；按钮按压回弹借 08「重力回弹」。README 已致谢。网页源参数见 `mediatools-motion-spec-20261227.md`。WinUI 落地只保留时序与弹簧，不搬网页代码。

主人 2026-12-28 手感定版：方向保持；整体再快一倍；顶部栏动画与全应用统一成一套速率；侧栏与页面跳转加快，侧栏幅度收小并提高阻尼。全部页面的分段 / 单选组、顶坞、侧边栏、普通按钮都做同一套伸缩标签语言。现行代码落点如下。

共享弹簧与时长（`StudioInteractionMotion.cs`，坞 / 侧栏 / 分段组共用 `Selection`）：

| 参数 | 现行值 | 说明 |
|---|---|---|
| `Selection` | DampingRatio `0.80`，Period `68ms` | 坞、侧栏指示、分段药丸 |
| `ButtonPress` | `26ms`，`PressDamping` `0.86` | 按下 |
| `ButtonRelease` | DampingRatio `0.72`，Period `58ms` | 松手回弹 |
| `PrimaryScale` / `ButtonScale` | `0.96` / `0.98` | 主按钮 / 普通按钮按下缩放 |
| `LabelRevealStart` / `End` | `0.765` / `0.979` | 坞标签在展开后段才显形 |
| `ReselectMilliseconds` | `30` | 同项再点 |
| `PulseSigmaMilliseconds` | `27` | 坞图标点击脉冲 |
| `PageSlide` / `PageFade` | `92ms` / `78ms` | 切页微滑；透明度从 0.92 到 1，不归零 |
| `DockDuration(distance)` | `63 + 10.5 × 格数` ms | 函数仍在文件中；本仓未检索到调用点，待核 |
| `DockBreathRatio` / `DockLandingRatio` | `37/351` / `27/351` | 常量仍在；本仓未检索到调用点，待核 |

`StudioMotion` 悬停：`HoverDamping` `0.78`，`HoverPeriodMs` `18`。开关：`ToggleDamping` `0.66`，`TogglePeriodMs` `17`。Toast 入场 Opacity `260ms`，位移弹簧 damping `0.78`、period `42ms`（`MainWindow.Visuals.cs`）。按钮模板视觉过渡 `0.14s`。

顶栏坞：选中页常驻展开「图标 + 名称」，悬停其他项跟手预览展开，移开回到选中态。背景胶囊与前景层分离，前景无父级 Clip，展开两端不裁切。标签槽尾部预留 8px，末字不裁。坞与侧栏走同一 `Selection` 弹簧。

侧栏：`NavActiveSurface` 高 36、圆角 8，与 `NavActiveIndicator` 一起用 `Selection` 弹簧纵向滑到新项。切页位移：有方向时水平 12px，否则垂直 6px。

分段 / 单选组：`StudioSelectionGroup` 用同一 `Selection` 弹簧移动药丸的 Offset 与 Size。

首页九卡：悬停期间按功能各自循环，九张不重样；移开或离页停止并归位（`HomePage.Motion.cs`）。循环时长按卡不同，例如整理准星旋转 2400ms、收卡卡片位移 1500ms。完整关键帧以该文件为准。

按钮按压：共享行为；禁用态无动效。按压底块同形裁切。

动效只服务状态变化。系统关闭动画时全部瞬时切换。

## Voice & Content Strategy

语气安静、具体、可执行。按钮用动词短语：解析链接、粘贴、停止、一键清理、检查更新。设置行标题加一句后果说明，例如「手动打开时始终显示主界面」「老板键需后台运行」。

产品名在顶栏只出现 `MediaTools`。页名用药丸的旧做法已去掉。解析源名称直接列出 `parse-video` 与 `flyparse`，由用户选择，不做自动切换。

Toast 只写结果或下一步，错误用红色描边区分，不加图标。空态说明缺什么、下一步做什么。工具未下载时首页红字标明，点击说明受影响功能并跳到设置页下载。

中文界面，句子式标点。数字与版本可用 `Cascadia Mono`。路径过长省略，完整路径放 ToolTip。

## Components

### 顶栏悬浮半透明胶囊与顶部图标坞

顶栏 `TitleBarSurface` 透明，高 56，左右 Margin 16。三段：

1. 左侧品牌胶囊 `BrandCapsule`：高 40，CornerRadius 20，内含侧栏切换钮与文字 `MediaTools`。全页面只保留这一枚名称，不显示页名药丸。
2. 中间图标坞：背景 `CenterNavCapsule` 高 40、CornerRadius 20、Acrylic；前景 `TopNavGrid` 无裁剪。项收起宽 40、高 32。选中项常驻展开名称，悬停预览展开。选中前景 `StudioAccentBrush`。坞内选中药丸与文字须在胶囊内垂直水平居中；顶栏药丸不居中是共用模板通病，改模板一处并逐个量验（decisions.md UI 结构定版）。
3. 右侧：后台任务胶囊（有任务才显示）、搜索 / 深浅色 / 设置三个 40×40 圆钮、窗口三键一体化胶囊。关闭钮悬停红底白字。

内容从胶囊间隙与毛玻璃后透出。坞项共 10 个入口（设置走右侧齿轮，不进坞）。老板键项带状态点。

### 侧边栏

`SplitView` `OpenPaneLength` 212，默认收起。分组：工作台、素材管线、辅助工具；设置钉在底部。项高 36，圆角 8，图标 16。选中底 `NavActiveSurface` 加左侧 3px 强调色条，弹簧滑移。窄窗可 overlay。侧栏开关在品牌胶囊内。

### 首页九卡

九卡：素材整理、收卡台、照片拼版、分离 LUT、最近草稿、批量水印、格式转换、媒体解析、老板键。样式 `HomeTile`：卡底、1px 斜边、圆角 12、Padding `16,14`、MinHeight 182。每卡三行：模块名、统一细线装饰图舞台、标题与说明。悬停描边转强调色，并启动该卡专属循环动效。上方可有流程快捷按钮、更新条（点击跳设置页）、缺失工具红字条（点击说明受影响功能并跳设置页下载）。

### Expander 分段

可展开区块全应用统一 `StudioExpanderStyle`：MinHeight 36，CornerRadius 8，Padding 10，FontSize 13 Medium，底 `StudioSurfaceCardBrush`，边 `StudioBorderBrush`。已用于收卡「更多收卡选项」、整理「高级设置」、时间线详情与诊断、水印「输出设置」等。页内分段器用 `StudioSegmentBar`：凹槽底、圆角 8、Padding 2，内嵌滑动药丸。

### 按钮规范

全应用按钮走 `StudioTokens.xaml` 共享样式，同一视口主强调按钮保持单一主操作。

| 样式 | 高度 | 圆角 | 字号 / 字重 | 表面 |
|---|---|---|---|---|
| `StudioPrimaryButtonStyle` / `AccentButtonStyle` | MinHeight 34 | 8 | 13.5 SemiBold | 浅色黑底 / 深色白底 |
| `StudioCtaButtonStyle` | MinHeight 38 | 8 | 同上 | 同主按钮 |
| `StudioSecondaryButtonStyle` | MinHeight 34 | 8 | 13 Medium | 抬起实底 + 斜边 |
| `StudioCompactButtonStyle` | 28 | 7 | 12.5 | 同次按钮 |
| `StudioCompactDangerButtonStyle` | 28 | 7 | 12.5 | 错误色前景 |
| `StudioGhostButtonStyle` | MinHeight 28 | 8 | 13 Medium | 透明底 |
| `StudioIconButtonStyle` | 28×28 | 7 | — | 紧凑图标钮 |
| 顶栏圆钮 | 40×40 | 20 | — | Acrylic 胶囊 |

按下缩放主按钮 0.96、普通 0.98，松手按 `ButtonRelease` 回弹。按压底块按 CornerRadius 裁切。

### Toast

定版：胶囊形、无前置图标、文字居中；正常提示纯文字；错误提示纯文字加红色描边沿胶囊边走。

实现（`MainWindow.xaml` / `MainWindow.xaml.cs`）：`ToastHost` 底部水平居中，Padding `18,9`，MinWidth 180，MaxWidth 560，初始圆角 18，尺寸变化后圆角改为高度一半。主文居中 13 Medium。错误描边 `StudioErrorBrush`，其余 `StudioToastBorderBrush`。显示时长令牌 `StudioToastDurationMilliseconds` = 2600。`StudioToast.Glyph` 仍留在数据记录里，展示层不放图标。自测断言无 `FontIcon`、文字水平居中、错误红边、胶囊全圆角。

### 解析页布局

自上而下：页头；输入配置卡常驻（链接框、粘贴、解析链接、停止、清空，以及解析源 / 模式 / 自动下载四项 / 保存路径）；反馈条；下方左右分栏。左栏结果只在中区出现，区内滚动；右栏「解析历史」宽 344，常驻，区内滚动。历史卡高 118，封面列宽 84，图在列内居中、`Stretch=Uniform` 保比例；标题、元信息与按钮行从同一条竖线起。定版要求历史缩略图按横竖版设计；现行模板是固定列宽加保比例居中，横竖版专用框是否已落地标「待核」。设置页可看缩略图占用并一键清理。结果卡按原始比例完整显示，不裁切、不压扁。横版视频若平台返回方图封面，原样显示。自动下载记住音频 / 视频 / 图片 / 文案四项。解析源手动选 `parse-video` 或 `flyparse`，主关注微信视频号与抖音。输入行在出结果后保持可见，可直接粘贴下一条。解析过程提供停止按钮。页面仍留有「新解析」按钮，其职责是清空结果并聚焦输入框，输入卡本身不收起。

### 设置页

左栏快捷跳转宽 172：应用更新、外观与通用、外部工具、工作区路径、配置备份、AI 访问、关于。右栏卡片行：左标题加副说明，右控件。应用更新置顶。外观含主题三预览（系统 / 浅色 / 深色）、跟随系统强调色、预设色与 HEX。通用与托盘三行：「开机自启」「开机自启后最小化到托盘」（副文「手动打开时始终显示主界面」）「关闭窗口时退到托盘」（副文「老板键需后台运行」）。解析历史缩略图显示占用并可一键清理。

### 托盘与启动

视觉与文案口径：

- 仅开机自启且带 `--startup`、并打开「开机自启后最小化到托盘」时，启动后隐藏到托盘（`ShellBehavior.StartHidden`）。
- 用户手动点击或双击图标启动时，一律显示主界面。
- 「关闭窗口时退到托盘」是独立设置。自定义关闭钮与窗口关闭共用 `HandleCloseRequest`。
- 托盘提示文字 `MediaTools`；左键单击恢复主窗口；菜单为「显示主窗口」「退出」（`TrayApplicationIcon.cs`）。

### 播放框与 LUT 预览

LUT 预览舞台 `PreviewStage` 背景 `StudioMediaStageBrush`，`BorderThickness=0`，与窗口底同色。画幅细边，无整块黑框，无发光、无呼吸。水印与拼版预览同样走 `StudioMediaStageBrush`。素材整理页用 `CategoryBlocksCanvas` 做扫描与整理飞块可视化，飞块不发光。

## Do's and Don'ts

- Do 跟随系统强调色；关闭跟随后才用自定义色。
- Do 用 `StudioTokens.xaml` 的 ThemeResource 键取色，浅色 / 深色 / 高对比三套一起改。
- Do 保持顶栏悬浮半透明胶囊，内容铺满并从下方透出。
- Do 顶栏只保留 `MediaTools` 品牌胶囊，全页面统一。
- Do 顶部图标坞：悬停展开、选中页常驻展开、动效跟手、展开不裁断、点击有反馈。
- Do 顶栏药丸在共用模板内居中，改一处后逐个量验。
- Do 按钮全应用走同一套共享样式与按压回弹。
- Do 可展开区块全应用统一 `StudioExpanderStyle`。
- Do 首页九卡悬浮持续循环，每卡按功能设计，九张不重样。
- Do Toast 做成胶囊、无前置图标、文字居中；正常纯文字；错误纯文字加红色描边沿胶囊边走。
- Do 解析页输入整行常驻，可直接继续粘贴解析；结果只在中区；历史在右侧整列常驻内滚。
- Do 解析结果完整显示，封面保比例。
- Do 播放框与 LUT 预览去黑框，融进背景，不发光、不呼吸。
- Do 仅开机自启时允许最小化到托盘；手动启动必显主窗；关窗进托盘保持独立设置。
- Do 保留全部动效与功能；性能只靠把实现做快。
- Do 改动后保持既有行为，避免回归。
- Do 引用第三方时在 README 致谢；动效库致谢 `xiaxia-motion-library`。
- Don't 把窗口级 Mica / SystemBackdrop 重新打开，除非先解决内容像素不上屏的问题。
- Don't 在 Toast 前加图标，或把错误做成整块红底。
- Don't 收起解析输入行、逼用户先点「新解析」才能继续贴链接。
- Don't 把解析历史再做成右上角抽屉，或把历史放回页底替代右列。
- Don't 裁切解析结果、坞展开文字或历史标题。
- Don't 给播放框或 LUT 预览加黑框、发光或呼吸。
- Don't 在顶栏再挂页名药丸。
- Don't 为性能关掉动效或拿掉功能。
- Don't 让按压底块露出方形黑角，或在点击处留下黑晕。
- Don't 把旧规范里已经过时的落地说明和旧信息架构数值写回现行令牌。
- Don't 把 install-space 未验收改动写进本设计定版。

### 待核清单

- 多数排版层级的 `lineHeight`：代码未统一给出。
- 首页问候与页标题字重：令牌只给了字号。
- `StudioInteractionMotion.DockDuration`、`DockBreathRatio`、`DockLandingRatio`：常量仍在，本仓未检索到调用点。
- 高对比主题：只有系统色映射，无固定 hex。
- 设置页 `MaxWidth=900` 与令牌 `StudioSettingsMaxWidth=880` 并存。
- 首页网格间距 12 / 14 与 `StudioCardGap=16` 不是同一档。
- `StudioAccentSubtleBrush` 的 XAML 初值与 `AccentResources.Apply` 运行时透明度 0.08 不一致，运行时以后者为准。
- 首页卡 `TileShadowMask` 圆角 14 与卡圆角 12 的视觉对齐，待真机核对。
- 解析页「新解析」按钮在输入行常驻前提下的去留，定版只要求不许收起输入行。
- Toast 单行实际高度：Padding `18,9` 加行高 19，未在运行中量过，frontmatter 不写猜测高度。
- 坞选中药丸在现行模板中的实测居中偏差：定版要求改模板并逐个量验，本文件未做真机量测。
- 解析历史缩略图「按横竖版设计」：定版已写，现行历史卡是固定 84×96 列加 `Uniform` 居中，横竖专用框是否落地待核。
