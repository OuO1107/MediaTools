# MediaTools 设计规范与全仓 UI 审计（基线 `feat/main-1216@4d128a0`）

> 架构红线：保持 WinUI 3 code-behind，不引入 MVVM/DI/`{x:Bind}` 重写；`Themes/StudioTokens.xaml` 为唯一基础资源字典，保持 `App.xaml` 合并顺序（`XamlControlsResources` → `StudioTokens.xaml`）、`SystemBackdrop = null`（`MainWindow.xaml.cs:97`）与 `ElementTheme.Default` 兜底（`App.xaml.cs:170`）。全仓无 `.resw` 文件（实测 0 个），UI 文案全部位于 `.xaml` 与页面 `.cs`。

---

## 1. 现状取证

### 1.1 `Themes/Stage3Controls.xaml`（53 行，10 项旧样式）处置表
仅 `IngestPage.xaml:6` 与 `SorterPage.xaml:10` 合并引用；其中 2 项零引用、3 项纯薄包装。Phase 1 全部迁入 `StudioTokens.xaml` 或废弃后删除该文件。

| 旧键 (`Stage3Controls.xaml`) | 引用数 | 引用位置 | 处置决策 | 目标键 / 理由 |
|---|---:|---|---|---|
| `Stage3Label` (L3) | 18 | `IngestPage.xaml:87..263`(8), `SorterPage.xaml:120..209`(10) | 合并进 StudioTokens | 改名 `StudioSectionLabelStyle`（覆盖 Lut/BossKey/Timeline/Settings 同构标签） |
| `Stage3Caption` (L9) | 0 | 无 | **废弃** | 零引用，改用新增 `StudioCaptionTextStyle` |
| `StageThreeCompactAction` (L14) | 4 | `SorterPage.xaml:102–104,121` | **废弃** | `StudioCompactButtonStyle` 纯别名，直接替换 |
| `Stage3Tag` (L15) | 7 | `IngestPage.xaml:69,168,251–253,287`(6), `SorterPage.xaml:105`(1) | 合并进 StudioTokens | 改名 `StudioBadgeBorderStyle`（统一状态胶囊） |
| `Stage3Panel` (L24) | 2 | `IngestPage.xaml:143`, `SorterPage.xaml:141` | 合并进 StudioTokens | 改名 `StudioCardBorderStyle`（与 7 页私有卡片同构） |
| `Stage3Folder` (L30) | 2 | `IngestPage.xaml:105`, `SorterPage.xaml:121` | 合并进 StudioTokens | 改名 `StudioInsetFieldBorderStyle`，`Padding` 归 8pt 为 `12,8` |
| `Stage3Counter` (L37) | 10 | `IngestPage.xaml:159–165`(5), `SorterPage.xaml:147–159`(5) | 合并进 StudioTokens | 改名 `StudioMetricCounterStyle`（保留等宽 `Tabular`） |
| `Stage3Status` (L44) | 0 | 无 | **废弃** | 零引用，改用新增 `StudioMonoCaptionStyle` |
| `Stage3Switch` (L51) | 4 | `IngestPage.xaml:122,126,127`, `SorterPage.xaml:133` | **废弃** | `StudioToggleSwitch` 纯别名，直接替换 |
| `StageThreeDisclosure` (L52) | 2 | `IngestPage.xaml:124`, `SorterPage.xaml:133` | **废弃** | `StudioDisclosureStyle` 纯别名，直接替换 |

### 1.2 外壳与 10 页私有资源盘点及合并映射
| 文件 | 私有资源项数 | 私有项明细 | 合并映射去向 |
|---|---:|---|---|
| `SorterPage.xaml` | 22（4 Style + 3 主题×5 Brush + 3 键） | `SorterCardStyle`/`SorterButtonStyle`/`SorterSegmentStyle`/`SorterCounterFilterStyle` + 5 分类画刷 | Card→`StudioCardBorderStyle`；Button/Segment 直接用 `StudioSecondaryButtonStyle`/`StudioSegmentRadioStyle`；5 分类画刷上收 `StudioTokens` 语义数据色 |
| `BossKeyPage.xaml` | 17（Page.Res 14 + Dialog.Res 3） | 11 Style + 3 DataTemplate + Dialog 3 尺寸 | `BossKeyLabelStyle`→`StudioSectionLabelStyle`；`BossKeyCardStyle`→`StudioCardBorderStyle`；4 个按钮别名直接用 `Studio*ButtonStyle`；`BossKeyPillSwitchStyle`→`StudioToggleSwitch`；键帽/窗口模板页内保留 |
| `SettingsPage.xaml` | 13（12 键 + 1 隐式 TextBlock） | 10 Style + 3 `x:Double` | `SettingsSectionHeader*`→`StudioSectionLabelStyle`；`SettingsCaption`/`SettingsPath`→`StudioCaptionTextStyle`/`StudioMonoPathStyle`；`SettingsButton`/`UpdateSegment` 删别名；`SettingsPanel`→`StudioCardBorderStyle`；隐式 TextBlock 样式须移除避免污染全局 |
| `AssetParserPage.xaml` | 8（6 Style + 2 Template） | `ParserPanelCard`/`ParserMicroAction`/`ParserModeButton`/`ParserFilterButton` 等 | `ParserPanelCard`→`StudioCardBorderStyle`；`ParserModeButton`/`ParserFilterButton` 改用 `StudioSegmentToggleStyle`；`ParserMicroAction`→`StudioGhostButtonStyle`（28px 档） |
| `MainWindow.xaml` | 8（8 Style + 1 内联 ListViewItem） | 顶栏胶囊/圆钮/侧栏 8 项壳层专属样式 | 壳层专属，保留于 `MainWindow.xaml`（`StudioSidebarSectionLabel` 可复用 `StudioSectionLabelStyle`） |
| `LutSplitPage.xaml` | 6（6 Style + 1 内联 ListViewItem） | `LutCaptionStyle`/`LutSectionLabelStyle`/`LutCompareSegmentStyle`/`LutIconToolButtonStyle`/`LutMiniResetButtonStyle`/`LutModeStyle` | Caption/SectionLabel 合并公共样式；`LutIconToolButtonStyle` 抽 `StudioIconButtonStyle`；`LutModeStyle` 保留 |
| `HomePage.xaml` | 5 | `HomeLabel`/`HomeTitle`/`HomeCaption`/`HomeTile`/`WorkflowButton` | Caption 合并；`WorkflowButton` 直接用 `StudioCompactButtonStyle`；`HomeTile` 专属保留 |
| `IngestPage.xaml` | 5（+1 内联 ListViewItem） | `IngestCaption`/`IngestTitle`/`IngestSmallButton`/`IngestPanel`/`IngestCardSlot` | Caption/Panel 合并；`IngestSmallButton` 删别名；`IngestCardSlot` 保留 |
| `TimelinePage.xaml` | 5（+1 内联 ListViewItem） | `Stage4Caption`/`Stage4Label`/`Stage4Panel`/`Stage4Switch`/`Stage4Segment` | 全部可由 `StudioTokens` 公共样式取代，实现 `Page.Resources` 清零 |
| `WatermarkPage.xaml` | 5（4 Style + 1 `x:Double` + 1 内联） | `PanelCard`/`Caption`/`Tool`/`SlotButton` + `QueueRowHeight` | `PanelCard`/`Caption` 合并；`Tool`→`StudioIconButtonStyle`；`SlotButton` 保留 |
| `PhotoLayoutPage.xaml` | 3 | `PhotoLayoutPanel`/`PhotoLayoutCaption`/`PhotoLayoutGroupFrame` | `PhotoLayoutPanel`/`Caption` 合并；`PhotoLayoutGroupFrame` 保留 |

### 1.3 全仓 XAML / C# 硬编码色值审计（实测 104 处，排除 `StudioTokens.xaml` 字典本身）
> 注：`MainWindow.xaml` 当前 `feat/main-1216` 全文（含原 336 行附近 BrandCapsule）已全部走 `{ThemeResource}`，无字面 hex；外壳仅 `MainWindow.TitleBar.cs:208` 存在深浅兜底白/黑与 `MainWindow.xaml:502,519` 固定 `Opacity="0.52"` 遮罩。

| 分类 | 源码位置 | 现状色值 | 处置 | 目标 Token / 理由 |
|---|---|---|---|---|
| **必须换 ThemeResource** | `LutSplitPage.xaml:358–366,373–398` (14 处) | `#CC09090B`/`#C809090B`/`#38FFFFFF`/`#FFF4F4F6`/`#FFD4D4D8`/`#FFA1A1AA`/`#E6FFFFFF`/`#FFFFFFFF` | 替换 | 新增暗房专用语义刷 `StudioDarkroomOverlayBrush`/`StudioDarkroomBorderBrush`/`StudioDarkroomTextPrimaryBrush`/`StudioDarkroomTextSecondaryBrush`（确保 HighContrast 可读） |
| **必须换 ThemeResource** | `WatermarkPage.xaml:60–62,137,143` (5 处) | `#FFB7BBC4`/`White`/`#FF50535C` | 替换 | 空态用暗房语义刷；缩略图棋盘/底色新增 `StudioCheckerBackdropBrush`（中灰底衬白/黑透明 PNG） |
| **必须换 ThemeResource** | `BossKeyPage.xaml:35`; `BossKeyPage.xaml.cs:536,538`; `BossKeyPage.Desktop.cs:35` | `Foreground="White"`, `FromArgb(255,255,59,48)`, `Colors.Gray` | 替换 | 改用 `StudioTextOnAccentBrush`、`StudioErrorBrush`（录制红点）、`StudioTextTertiaryBrush` |
| **必须换 ThemeResource** | `HomePage.xaml.cs:253–254` | `FromArgb(165,243,244,246)` / `FromArgb(155,14,14,18)` | 替换 | 读取 `StudioWindowBrush` 叠加 `Opacity=0.65`（避免浅/深底色改值脱节） |
| **必须换 ThemeResource** | `TimelinePage.Studio.cs:377–378,571` | `FromArgb(255,9,9,11)`/`(255,250,250,250)`/`(255,128,128,128)` | 替换 | 改读 `StudioTextPrimaryBrush` / `StudioTextOnAccentBrush` / `StudioTextTertiaryBrush` |
| **必须换 ThemeResource** | `CategoryBlocksCanvas.cs:457`; `CategoryShareBar.cs:122` | `Color.FromArgb(255,124,140,255)` 硬编码图色 | 替换 | 改读上收后的 `StudioCategoryImageBrush`（与 `SorterPage.xaml:75,82` 同源） |
| **必须换 ThemeResource** | `SorterPage.xaml:72–90` (15 处) | 私有 `Category*Brush` 写死在 Page 字典 | 上收合并 | 迁入 `StudioTokens.xaml` 三主题字典，供 `SorterPage` + 两个 Win2D 控件共享单一色源 |
| **允许保留（语义预设/机制）** | `SettingsPage.xaml:65–70,75`; `SettingsPage.Studio.cs:111–116`; `AccentColorSettings.cs:11` | 6 枚强调色预设 `#0078D4`…`#EAB308`、6 扇区色轮图标、默认蓝 `#0067C0` | **保留** | 用户可选品牌预设色与色轮本体，属于数据而非主题表面 |
| **允许保留（机制/兜底）** | `AccentResources.cs:53–121`; `MainWindow.TitleBar.cs:208`; `PhotoLayoutPage.xaml.cs:90,93,322,858`; `CategoryBlocksCanvas.cs:255–325` fallback; `LutSplitPage.Studio.cs:65,73` | 混色 `Colors.White/Black`、`Colors.Transparent`、导图背景色 `#000000`、Win2D 未就绪回退默认值 | **保留** | 算法基准、透明命中层或异常回退值，不参与常规主题渲染 |

---

## 2. 基础令牌与组件规范

### 2.1 令牌矩阵（唯一字典 `Themes/StudioTokens.xaml`）
- **主题双字典 + 高对比**：`ThemeDictionaries` 严格使用 `x:Key="Light"`、`x:Key="Default"`（深色默认，严禁改名 `Dark`）与 `x:Key="HighContrast"`。`AccentResources.cs:27–31` 仅覆写 `Light`/`Default` 下的 `SystemAccentColor*` 与 `StudioAccent*` 刷，绝不触碰 `HighContrast`。
- **8pt 间距体系**（融合 `feat/global-spacing-spec`）：页外边距宽/中 `24,24,24,32`、窄 `16,16,16,24`；普通卡片内边距 `16`（紧凑卡 `8`）；卡间距默认 `16`（工具双栏紧凑）或 `24`（表单/分组阅读页，详见第 6 节冲突裁决）；列表行 `Padding="0,8"` 与 `Spacing="8"` 择一不双算；标题到内容 `0,0,0,8`。
- **字号字重**（`HarmonyOS Sans SC` / `Cascadia Mono`）：首页问候 `26/SemiBold`、页标题 `24/SemiBold`（修正 `AssetParserPage:302` 的 18px 与 `WatermarkPage:36`/`PhotoLayoutPage:31` 的 20px、`SettingsPage:27` 的 22px）、卡片标题 `15/SemiBold`、正文 `13.5/Normal-Medium`、说明 `12/Normal`、区段小标 `12/SemiBold`、数据大计数 `19/SemiBold Tabular`。全站禁止 `<11px` 字号（消除 `AssetParserPage` 10/10.5px 与 `HomePage` 8.5/9px 数据字）。
- **圆角与边框**：主卡片 `12`（`StudioCardRadius`）、内嵌块 `8`（`StudioInputRadius`/`StudioButtonRadius`）、状态标签 `6`（`StudioTagRadius`）、胶囊按钮 `Height/2`。边框统一 `1px`：`StudioCardBevelBorderBrush`（主卡）、`StudioBorderBrush`（内嵌/分割线）、`StudioBorderStrongBrush`（交互输入/聚焦）。

### 2.2 `StudioTokens.xaml` 现有键三表（83 个非主题键，其中 60 个外部零引用）
| 分类 | 键清单与落地动作 |
|---|---|
| **保留复用** | 框架覆写 4 键（`ContentControlThemeFontFamily`, `FocusVisual*`）；已广泛复用键：`StudioCardRadius`(9), `StudioBentoRadius`(1), `StudioTagRadius`(1), `StudioCommandRadius`(2), `StudioDisplayFontFamily`(3), `StudioTextFontFamily`(5), `StudioMonoFontFamily`(104), `StudioLinePath`(41), 10 个活动按钮/分段样式（见 2.3）；尺寸/字号/断点令牌保留并强制各页替换字面量（`StudioTitleFontSize`, `StudioCardTitleFontSize`, `StudioBodyFontSize`, `StudioCaptionFontSize`, `StudioCounterFontSize`, `StudioPrimaryButtonHeight`, `StudioButtonHeight`, `StudioCompactButtonHeight`, `StudioInputHeight`, `StudioTagHeight`, `StudioPageMediumBreakpoint`=1080, `StudioPageNarrowBreakpoint`=760, `StudioCardPadding`=16, `StudioSegmentPadding`, `StudioRowPadding`）。 |
| **改名修正** | `StudioPagePaddingWide` `28,16,28,32`→`24,24,24,32`；`StudioPagePaddingMedium` `20,16,20,28`→`24,24,24,32`；`StudioPagePaddingNarrow` `14,14,14,24`→`16,16,16,24`；`StudioRowPadding` `0,10`→`0,8`；`StudioPageHeaderMargin` `0,0,0,16`→`0,0,0,8`；`StudioCardGap` `12`→`16`（工具工作区）并新增 `StudioSectionGap=24`（分组页）；`StudioSettingsMaxWidth` `780`→`880`（对齐当前 `SettingsPage:24` `900` 归 8pt 栅格）；`StudioGreetingFontSize` `30`→`26`（对齐 `HomePage:83` 实装）。 |
| **新增 / 废弃** | **新增**：`StudioSpace0..StudioSpace72`、`StudioPageInset(24/16)`、`StudioPageTopInset(24/16)`、`StudioPageBottomInset(32/24)`、`StudioCardInset(16)`、`StudioCompactCardInset(8)`、`StudioRowGap(8)`、`StudioCardBorderStyle`、`StudioInsetFieldBorderStyle`、`StudioSectionLabelStyle`、`StudioCaptionTextStyle`、`StudioMonoPathStyle`、`StudioMetricCounterStyle`、`StudioBadgeBorderStyle`、`StudioIconButtonStyle`、`StudioDarkroomOverlayBrush`/`BorderBrush`/`TextPrimaryBrush`/`TextSecondaryBrush`、`StudioCheckerBackdropBrush`、`StudioCategory*Brush`(5 色)。<br>**废弃（共 21 键，0 外部引用且已过时）**：`StudioRailWidth`(60，旧窄轨已改为 212px SplitView)、`StudioTitleBarHeight`(42，现 56)、`StudioNavButtonSize`(38)、`StudioNavIconSize`(17)、`StudioNavIndicatorWidth/Height`、`StudioMaterial*`(6 键)、`StudioTrackHeight`/`RulerHeight`/`TrackLabelWidth`、`StudioKeycapSize/CompactSize/Depth/PressOffset`(4 键)、`StudioMotionDuration`(0 引用)、`StudioVerticalOptions`(0 引用)。 |

### 2.3 按钮体系收口（12 命名样式 + 单视图主强调规则）
`StudioTokens.xaml`（及 `App.xaml`）现有 12 个命名控件样式收口如下：
1. **主操作（仅 1 个入口）**：`StudioPrimaryButtonStyle`（34px）与 `StudioCtaButtonStyle`（38px，用于工作区底部主执行）；`AccentButtonStyle` 作为系统覆写保留但业务页统一写 `StudioCtaButtonStyle` / `StudioPrimaryButtonStyle`。
2. **次操作**：`StudioSecondaryButtonStyle`（34px，次级执行如「事前扫描」「导出全套 4 份」）、`StudioCompactButtonStyle`（28px，页头工具条与行内操作）、`StudioGhostButtonStyle`（28px，轻操作如「清空」「重置参数」）。
3. **切换/分段/路径**：`StudioSegmentToggleStyle`、`StudioSegmentRadioStyle`、`StudioHorizontalSegments`、`StudioDisclosureStyle`、`StudioToggleSwitch`（`App.xaml:12`）、`StudioLinePath`；废弃 `StudioVerticalOptions`（0 引用）。
4. **单视图主强调规则（强约束）**：同一可见视口内最多允许 **1 个** 主强调按钮（`StudioPrimaryButtonStyle` / `StudioCtaButtonStyle`）。当前违规点必须在改造单修复：
   - `AssetParserPage.xaml:364,547,256`：同时出现「解析链接」主按钮 +「下载已选」主按钮 + 每张结果卡内 `StudioAccentBrush` 实色下载钮 → 卡片下载改 `StudioCompactButtonStyle`，空态主按钮为「解析链接」，结果态主按钮切换为「下载已选」（「解析链接」降为 `StudioSecondaryButtonStyle`）。
   - `BossKeyPage.xaml:53,80,98,109,144`：同屏多达 4 处主按钮（启动守护/应用热键/隐藏全部/保存为新场景）→ 仅顶栏「启动守护」（未启动态）或「隐藏全部」（已启动态）为主按钮，其余降为 `StudioSecondaryButtonStyle`/`StudioCompactButtonStyle`。
   - `SorterPage.xaml:134,183`：「开始整理」与空态「立即扫描当前目录」同时为 `AccentButtonStyle` → 空态扫描降为 `StudioSecondaryButtonStyle`。

### 2.4 动效与辅助功能 / AX ID 规范
- **动效规范**：`Stage3Motion.cs`（16 行）全仓仅 `IngestPage.xaml.cs:1197` 一处调用，直接替换为 `StudioMotion.Reveal(CompletionPanel, 0, 350)` 后删除 `Stage3Motion.cs`。所有页面/控件动效必须走 `StudioMotion`（`MainWindow.Visuals.cs:211`），强制遵守 `StudioMotion.Enabled`（同时校验 `SafeMode.Has("no-motion")` 与 `StudioAccessibility.AnimationsEnabled`）。切页入场统一 `fadeIn: false`（`MainWindow.Visuals.cs:55,64–65`），杜绝缓存页回切闪屏；禁止新增 `ThemeShadow` / `AcrylicBrush` / `SystemBackdrop`。
- **辅助功能与 AX ID 规范**：
  - 高对比与系统动画开关唯一入口：`StudioAccessibility.cs`（Win32 SPI）。禁止任何页面调用 `new AccessibilitySettings()`（必须清理 `IngestPage.xaml.cs:1296` 残留违规）。
  - 静态控件 AX ID：统一 `<PagePrefix><Role><Action>` 大驼峰（如 `AssetParserParseButton`、`SettingsOpenWorkspaceIngestButton`），禁止裸名 `StartButton`/`ToggleButton`/`RestoreButton`（`BossKeyPage.xaml:52,53,98` 历史遗留，需在回归脚本同步迁移时收口）。
  - 虚拟列表项 AX ID：强制调用 `StudioAutomationIds.Hook`/`ForStableKey`/`ForPath`/`ForWindow`（`StudioAutomationIds.cs:53–81`），禁止用列表下标拼接 ID。
  - **新功能页接入 Checklist**：① 在 `StudioPages.Order` & `Titles`（`StudioTaskHub.cs:117`）注册并同步 `ContentFrame.CacheSize`（当前仅 8，须≥10）；② `MainWindow.xaml` 顶栏+侧栏同步加入口与 AX ID；③ `MainWindow.xaml.cs:177,233` 注册路由映射；④ 快捷键面板 `MainWindow.xaml:547` 与 `Alt+1..0` 保持同步；⑤ `Page.Resources` 零复制公共样式，全部使用 `StudioTokens`；⑥ 补齐 `tools/verify_studio_ui.ps1` 页级 AX ID 探针；⑦ 通过 `1000×700`/`1280×800`/`1920×1080` 三视口与浅/深/高对比验证。

---

## 3. 页面骨架与 AssetParserPage 单列专项

### 3.1 锁定三视口布局矩阵（`1000×700` / `1280×800` / `1920×1080`）
| 视口档位 | 窗口宽度区间 | 外边距 (`L,T,R,B`) | 主区布局模式 | 右/左检视列宽 | 表单页 `MaxWidth` | 空状态容器高度上限 |
|---|---|---|---|---|---|---|
| **窄窗（堆叠）** | `< 760px` | `16,16,16,24` | 单列上下堆叠，外层 `ScrollViewer` | `100%` | `100%` | `≤ 220px` |
| **中窗（标准最小）** | `760–1079px`（含 `1000×700`） | `24,24,24,32` | 工具页两栏紧凑或可折叠侧栏；`AssetParserPage` 单列 | `268–308px`（`Timeline` `236px`） | `880px` | `≤ 240px` |
| **宽窗（主工作区）** | `≥ 1080px`（含 `1280×800`, `1920×1080`） | `24,24,24,32` | 工具页两栏全高撑满；`HomePage` Bento 3 列；表单页居中 | `288–340px`（主视口 `*`） | `880px`（`AssetParser` `1280px`） | `≤ 260px`（暗房画布区除外） |

> 约束：主工作区禁止出现「空状态占满 `Height="*"` 造成大面积空白」；非画布类页面（`AssetParserPage`、`IngestPage` 未插卡、`BossKeyPage` 未绑定）空态卡须设 `MaxHeight="260"` 或 `VerticalAlignment="Top"` + 明确下一步动作。

### 3.2 `AssetParserPage` 单列专项架构（最高优先级）
**现状痛点**（`AssetParserPage.xaml:286–701`）：
1. 在 `1000×700` 下左侧结果卡 GridView 与右侧 `SideColumn=244px` 历史侧栏并排（`AssetParserPage.xaml:494`，代码后置仅在 `<1040` 缩到 `216px`，`AssetParserPage.xaml.cs:77`），结果卡固定 `Width="256"`（行 94）在 `1000px` 下仅能排 2 列且右侧留出窄缝；空态时下方 `RowDefinition Height="*"`（行 291, 505）把空结果卡与空历史卡拉成两块高达 `420px+` 的巨型空白盒。
2. 工具条行（行 381–470）塞入「模式2钮 + 保存路径 + 更改 + 完后打开 + 平台列表」共 7 个控件，在 `1000px` 宽度下路径框被压扁且文字截断。
3. 标题 `18px`（行 302）、外边距 `18,10,18,12`（行 286）、同屏 3 处主强调按钮（行 256, 364, 547），视觉与全站脱节。

**单列专项改造骨架**：
- **整体容器**：单列居中布局（`MaxWidth="1280"`，外边距 `StudioPagePaddingWide/Narrow`），拆除固定 `244px` 右侧历史常驻栏，改为页头「历史记录 (N)」按钮唤起 `SplitView` 覆盖抽屉（宽 `320px`）或顶部可折叠面板，彻底消除空历史半屏占位。
- **四区垂直分配**：
  1. **页头区（`Row 0`）**：左 `24px` 标题「媒体解析」+ 队列状态胶囊（`Stage3Tag`→`StudioBadgeBorderStyle`）；右「历史记录 (N)」「账号管理」（均 `StudioCompactButtonStyle`）。
  2. **输入与配置卡（`Row 1`，`StudioCardBorderStyle`，`Padding="16"`）**：第 1 行多行 `LinksBox`（`MinHeight="40" MaxHeight="88"`）+「粘贴」(`StudioCompactButtonStyle`) +「解析链接」（空态为主按钮 `StudioPrimaryButtonStyle`，有结果态降 `StudioSecondaryButtonStyle`）+「清空」(`StudioGhostButtonStyle`)；第 2 行用 `StudioWrapPanel Spacing="8"` 承载：模式分段器（`StudioSegmentToggleStyle`：`先预览` / `自动下载最高画质`）+ 保存目录只读框（`MinWidth="220"`）+「更改」+「下载完成后打开」CheckBox；支持平台提示收进输入框下方或 Info Tooltip，不挤占操作行。
  3. **错误/账号反馈条（`Row 2`）**：`InfoBar` 折叠态不占位。
  4. **结果区（`Row 3`）**：
     - **空态**：紧凑提示卡（`MaxHeight="220"`，`VerticalAlignment="Top"`），仅展示图标 + 1 句引导 + 支持平台精简列表（抖音 · 视频号 · 小红书 · B站等），**禁止撑满剩余屏幕**，隐藏筛选栏与「下载已选」按钮。
     - **结果态**：自动显示结果顶栏（标题 + 统计 + 唯一主强调钮 `DownloadSelectedButton` `StudioCtaButtonStyle`）→ 筛选分段器（`全部 / 图片 / 视频 / 音频` 改 `StudioSegmentToggleStyle`）+ 快捷勾选（`全选 / 清空选择 / 只选视频 / 只选图片`）→ 自适应多列 `GridView`（`1000px` 排 3 列、`1280px` 排 4 列、`1920px` 排 5 列，卡内「下载」按钮统一 `StudioCompactButtonStyle`）。

---

## 4. 文字口径、全仓纠错与副标题删留表

### 4.1 统一文字口径
- **说人话，贴摄影/后期直觉**：优先用「保留色彩 / 保留明暗 / 色彩明暗混合 / 原始效果」，禁用「剥离明暗，仅留色偏」「原样直通」「实时盲刷」「原子落盘」「Windows DPAPI」「接口」等开发/底层术语。
- **动作一致**：所有「完成后打开」统一写「完成后打开输出目录」（下载页写「下载完成后打开」），禁止「完后打开」「拷完自动打开」。短句标签与提示末尾不加句号；仅完整多句警告保留句号。

### 4.2 全仓文案纠错表（`.xaml` + UI `.cs`，实测 0 `.resw`）
| 路径:行号 | 当前文案 | 问题类型 | 替换为 |
|---|---|---|---|
| `AssetParserPage.xaml:447` | `完后打开` | 错字/截断 | `下载完成后打开` |
| `AssetParserPage.xaml:355` | `粘贴链接自动识别视频/图片（视频失败自动切图片接口），支持换行批量` | 底层词+长括号 | `粘贴链接（支持多行批量），自动识别视频与图片` |
| `AssetParserPage.xaml:529` & `.xaml.cs:443–444` | `已自动切图片接口` / `视频接口返回失败或无视频，已自动改用图片结果。` | 暴露“接口” | `已改用图片结果` / `未解析到视频，已自动展示图片结果` |
| `AssetParserPage.xaml.cs:899,1467,1521` | `接口未提供封面` / `接口仅提供此一档清晰度` | 暴露“接口” | `暂无封面` / `仅此一档清晰度` |
| `AssetParserPage.xaml:581` | `取消`（快捷勾选栏） | 与下载取消重名 | `清空选择` |
| `AssetParserPage.xaml:641` | `粘贴链接并点击「解析链接」，素材将铺满显示在这里。` | 开发腔+冗余句号 | `粘贴链接并点击「解析链接」，解析出的素材会显示在这里` |
| `LutSplitPage.xaml:366,391,397,439,472–473` & `.xaml.cs:591,595` | `只保留颜色` / `剥离明暗，仅留色偏` | 反例/晦涩 | `保留色彩` / `保持原片明暗` |
| `LutSplitPage.xaml:478–479` & `.xaml.cs:592` | `只保留光影` / `剥离色彩，仅留影调` | 反例/晦涩 | `保留明暗` / `保持原片色彩` |
| `LutSplitPage.xaml:484–485` & `.xaml.cs:593` | `颜色＋光影重组` / `按比例独立混合两路` | 术语生硬 | `色彩明暗混合` / `分别调节色彩与明暗比例` |
| `LutSplitPage.xaml:490–491,629` & `.xaml.cs:231,233,594` & `.Studio.cs:472` | `原 LUT 效果` / `原样直通，作基准对照` | 术语生硬 | `原始效果` / `直接套用原 LUT 对照` |
| `LutSplitPage.xaml:195` & `MainWindow.xaml:558` | `实时盲刷` | 黑话晦涩 | `实时预览` |
| `LutSplitPage.xaml:576` & `.Studio.cs:477,479` | `颜色 ×0.85 · 重组光影封顶 35%` | 公式腔 | `色彩 85% · 明暗上限 35%` |
| `LutSplitPage.xaml:639` | `UTF-8 · 6 位小数 · 不覆盖原文件` | 底层编码细节 | `导出不覆盖原文件` |
| `MainWindow.xaml:547` | `直达 8 个工作台页面` | 数字过期（现 10 页） | `直达工作台页面`（同步快捷键支持至 10 页） |
| `SettingsPage.xaml:35,121` & `ParserAccountDialog.cs:51` | `使用 Windows DPAPI 加密保存` | 底层 API 名 | `仅在本机加密保存` |
| `IngestPage.xaml:127` | `拷完自动打开输出目录` | 口语不统一 | `拷贝完成后打开输出目录` |
| `IngestPage.xaml:248,251,253` | `大文件 4MB 双缓冲顺序读写…` / `临时文件原子落盘` | 底层实现词 | `高速拷贝且全程只读源卡，实时查看速率与进度` / `写完再落盘，中断不损文件` |
| `SorterPage.xaml:213` | `识别数量，不代表复制成功数量。` | 动作不准（整理为移动） | `统计为识别数，非最终移动数` |
| `PhotoLayoutPage.xaml:44` | `新拼接` | 含义模糊 | `清空画布` |

### 4.3 副标题与提示语删留表
> 删留规则：① **删除**：纯复述标题或开发实现细节的废话；② **精简**：超 16 字但含有效操作指引的副标题；③ **保留**：告知安全边界/状态约束/快捷键的短句（不为砍而砍）。

| 页面控件 (`路径:行号`) | 原文 | 决策 | 理由 | 改后文案 |
|---|---|---|---|---|
| `HomePage.xaml:87` | `25 FPS · 实时时间码` | 保留 | 强化摄影工作台特征且极短（8 字） | 保持不变 |
| `HomePage.xaml:140` | `视频 / 图片 / RAW · 拖入目录即开工` | 保留 | 直接告知支持格式与拖放快捷入口 | 保持不变 |
| `HomePage.xaml:162` | `拷入素材，可选按后缀整理` | 保留 | 清晰说明收卡与后续整理联动 | 保持不变 |
| `HomePage.xaml:269` | `多张照片 · 直接拼版导出` | 保留 | 一眼明确拼版用途 | 保持不变 |
| `HomePage.xaml:288` | `将 .cube 拆分为纯颜色与纯光影，支持目录快切与 S-Log3 还原` | 精简 | 过长（28 字），压缩为功能要点 | `拆解色彩与明暗 · 支持 S-Log3 还原` |
| `HomePage.xaml:364` | `剪映转达芬奇` | 保留 | 5 字直达核心场景 | 保持不变 |
| `HomePage.xaml:421` | `粘贴链接，预览后下载素材` | 保留 | 说明默认先预览机制 | 保持不变 |
| `IngestPage.xaml:248` | `大文件 4MB 双缓冲顺序读写 + 小文件 4 路并发高速拷入…` | 精简 | 含过多底层实现词，影响主提示阅读 | `高速拷贝且全程只读源卡，实时查看速率与进度` |
| `LutSplitPage.xaml:473,479,485,491` | `剥离明暗，仅留色偏` 等 4 条模式副标题 | 精简 | 原文晦涩，保留副标题槽位但换人话 | 见 4.2 表（`保持原片明暗` 等） |
| `LutSplitPage.xaml:440` | `按住 \ 看原图 · [ ] 切 LUT · 双击归中` | 保留 | 高频快捷键引导，极实用 | 保持不变 |
| `LutSplitPage.xaml:639` | `UTF-8 · 6 位小数 · 不覆盖原文件` | 精简 | 删编码精度废话，留防覆盖安心提示 | `导出不覆盖原文件` |
| `WatermarkPage.xaml:62` | `自动匹配横版和竖版水印` | 保留 | 说明核心自动匹配能力 | 保持不变 |
| `PhotoLayoutPage.xaml:34` | `高质量 JPG · 一批一张` | 精简 | 与下方格式可改（PNG）潜在矛盾 | 动态反映当前导出格式（如 `JPG · 每组一张`） |
| `PhotoLayoutPage.xaml:168` | `可在预览中拖动分割线；未选择水印时不会干扰操作。` | 精简 | 后半句“不会干扰操作”属防御废话 | `拖动分割线调整上下水印位置` |
| `PhotoLayoutPage.xaml:186` | `导出后仍保留当前预览。` | **删除** | 属常规预期行为，无需常驻占导出坞高度 | 删除（导出成功 Toast 提示即可） |
| `SettingsPage.xaml:83,85` | `普通权限计划任务，不弹 UAC` / `老板键需后台运行` | 保留 | 关键安全/功能前置说明，防止误关 | 保持不变 |
| `BossKeyPage.xaml:64` | `托盘隐藏依赖资源管理器，Windows 11 24H2 及以上版本可能失效。` | 保留 | 重要系统兼容性边界提醒 | 保持不变 |

---

## 5. 逐页现状与改造清单（`AssetParserPage` 优先）

| 页面 | 信息块数 | 副标题数 | 按钮数（主强调数） | 空置/失衡定位 | 间距规范偏差（相对 8pt） | 关键改造项（控件 → 写法/Token + 优先级） |
|---|---:|---:|---:|---|---|---|
| **1. AssetParserPage** | 4（顶栏/输入卡/结果卡/历史栏） | 4 | 25（**3** 违规） | 空态结果卡+空历史栏撑满 `420px+` 死白；1000px 下工具行拥挤 | `RootGrid` `18,10,18,12`；卡内 `10,8`/`12,10`；字号 18/10.5px | **P0** 改单列骨架+历史改抽屉（`WorkspaceGrid` 拆 `SideColumn`）；空态限高 `220px`；修 `OpenFolderCheckBox:447` 错字与全页“接口”文案；收口主按钮为单强调。<br>**P1** 标题改 `StudioTitleFontSize`(24)；`RootGrid` 改 `StudioPagePadding*`；模式/筛选改 `StudioSegmentToggleStyle`。 |
| **2. MainWindow** | 5（顶栏/侧栏/主内容/命令面板/快捷键面板） | 0 | 29（0） | 顶栏 9 图标在 `1000px` 宽较紧凑但无溢界；`CacheSize="8"` 容不下 10 页 | 47 处非 8pt（`NavRailGrid` `12,6,12,14` 等） | **P0** `ContentFrame` `CacheSize="8"`→`12`（L498）；`StudioPages.Order` 补入 `photolayout`；快捷键文案 `MainWindow.xaml:547` 修正。<br>**P1** 顶栏/侧栏外边距对齐 `16`/`12` 栅格；`ShortcutPanel` 边距读 `StudioTokens`。 |
| **3. HomePage** | 10（问候/流程条/8 磁贴） | 8 | 13（0） | 8 张 Bento 磁贴内容密度不一（`ParserTile` 偏空、`Ingest/Lut` 插画密） | 34 处偏差（`PageContent` `24,10,24,16`，`Bento` 间距 12） | **P1** `PageContent` 改 `StudioPagePaddingWide/Narrow`；`Bento` 间距改 `StudioCardGap`(16)；`WorkflowButton` 改用 `StudioCompactButtonStyle`；`HomePage.xaml.cs:253` 蒙层换 `ThemeResource`。<br>**P2** `ParserTile` 补最近解析数，平衡 8 磁贴密度。 |
| **4. IngestPage** | 3（顶栏/左参数/右监视台） | 3 | 15（1） | 未插卡空态卡居中撑满右栏合理，但 `IdleDetailText` 技术词堆砌 | 61 处偏差（`HeaderGrid` `28,16,28,14`；`ContentGrid` `28,0,28,22`） | **P0** 移除 `IngestPage.xaml.cs:1296` `new AccessibilitySettings()` 改用 `StudioMotion.Brush`；`Stage3Motion.Enter`→`StudioMotion.Reveal`。<br>**P1** 迁移 7 个 `Stage3*` 样式，移除 `Stage3Controls.xaml` 引用；响应边距改读 `StudioPageInset*`；精简 L248/L251–253 底层术语。 |
| **5. SorterPage** | 3（顶栏/左配置/右画布） | 2 | 16（**2** 违规） | `SmartEmptyActionPanel` 与左栏「开始整理」双主按钮竞争焦点 | 33 处偏差（`HeaderGrid` `28,16,28,16`；`SorterWorkspace` `28,0,28,32`） | **P0** `SmartScanNowButton:183` 降 `StudioSecondaryButtonStyle`；5 个 `Category*Brush` 上收 `StudioTokens` 供 Win2D 共享。<br>**P1** 清除 `Stage3Controls.xaml` 引用；响应边距（`.xaml.cs:133–138`）改读 `StudioPageInset*`；修 L213 错词。 |
| **6. LutSplitPage** | 3（顶栏快切/左暗房/右检视器） | 7 | 42（1） | 右检视器滚动正常，顶栏快切槽在 `1000px` 偏挤需提前折行 | 101 处偏差（全站最多：`28,14,28,12`、`Padding="6,1"`/`"11,9"` 等） | **P0** 4 模式文案按正例重写（L470–493 & `.xaml.cs:591–595`）；14 处暗房硬编码色换 `StudioDarkroom*Brush`。<br>**P1** 顶栏/主区边距归 8pt（`.Studio.cs:207–211`）；`LutCaptionStyle`/`LutSectionLabelStyle` 合并公共样式。 |
| **7. TimelinePage** | 3（顶栏/左草稿/右轨与配置） | 3 | 14（1） | 布局均衡；底部折叠面板默认收起无空置 | 67 处偏差（`HeaderGrid` `28,16,28,16`；`WorkspaceGrid` `28,0,28,24`） | **P1** `Page.Resources` 5 个 `Stage4*` 全换 `StudioTokens` 实现清零；`.Studio.cs:301–305` 改读 `StudioPageInset*`；`.Studio.cs:377–378,571` 硬编码色换 `ThemeResource`。 |
| **8. WatermarkPage** | 4（顶栏/预览/队列/右检视器） | 4 | 18（1） | 结构紧凑；空态提示在暗房内使用硬编码灰白字 | 36 处偏差（`Workspace` `Margin="16,12,16,16"`；标题 `20px`） | **P1** 标题改 `StudioTitleFontSize`(24)；空态色与缩略图底色（L60–62,137,143）换暗房/棋盘语义刷；`Workspace` 边距改 `StudioPagePadding*`；`PanelCard`/`Caption` 合并公共样式。 |
| **9. PhotoLayoutPage** | 4（顶栏/命令栏/画布/右检视器） | 5 | 9 + 8 AppBar（1） | `Inspector` 内 L91/L108 两块编辑与导出设置直接 `Visibility="Collapsed"`（代码未展开时右栏仅剩水印区显得失衡） | 未入旧间距盘点；`Root` `Padding="18,12,18,14"`；标题 `20px`；缩放钮无样式 | **P1** 标题改 `StudioTitleFontSize`(24)；`Root` 改 `StudioPagePadding*`；L70/72 缩放钮套 `StudioIconButtonStyle`；删 L186 废话、精简 L168；L44「新拼接」→「清空画布」；`Panel`/`Caption` 合并公共样式。 |
| **10. BossKeyPage** | 5（顶栏/键帽台/微缩桌/窗口卡/保护卡） | 2 | 23（**4** 违规） | 同屏 4 处主强调按钮；未绑定时右栏空提示与场景管理并列略挤 | 58 处偏差（`PageHeader` `28,16,28,16`；`.xaml.cs:504–508` 魔数） | **P0** 主按钮收口为唯一强调（启动/隐藏二选一，保存/应用降次级）；`.xaml.cs:536,538` 录制红点与 L35 白色字改 `ThemeResource`。<br>**P1** 删 4 个按钮别名与 `BossKeyPillSwitchStyle`；响应边距改读 `StudioPageInset*`。 |
| **11. SettingsPage** | 7 分组卡（单列 `MaxWidth=900`） | 6 | 40（2，互斥可见） | 顶部新增「媒体解析账号」独立卡未走 `SettingsPanel` 样式，间距略跳 | 48 处偏差（`PageContent` `24,12,24,24`；标题 `22px`） | **P1** 标题改 `24px` + `StudioPageHeaderMargin`；`PageContent` 改 `StudioPagePaddingWide` + `MaxWidth=880`；移除 L5 隐式 `TextBlock` 样式；DPAPI 文案改「仅在本机加密保存」；解析账号卡并入统一分组风格。 |

---

## 6. 与 `feat/global-spacing-spec`（`d22c1fc`）对比融合表

> 原规范基于 `main@44315e2`（8 页，684 字面间距值），本规范**完整继承不废弃**，仅做基线对齐、冲突唯一裁决与新页补齐。

| 融合类别 | 项目 | `feat/global-spacing-spec` 原口径 | 本规范融合裁决 |
|---|---|---|---|
| **完全一致** | 页面主外边距 | 宽/中 `24,24,24,32`；窄 `16,16,16,24` | 完全采纳，替换 6 页代码后置 `sidePad=28/20/14` 魔数 |
| **完全一致** | 卡片内边距 & 行间距 & 标题距 | 主卡 `16`、紧凑卡 `8`、行 `8`（不双算）、标题距 `8` | 完全采纳，`StudioRowPadding=0,8`、`StudioPageHeaderMargin=0,0,0,8` |
| **完全一致** | 8pt 基础栅格档 | `StudioSpace0`…`StudioSpace72`（小控件允 2/4） | 完全采纳并合入 `StudioTokens.xaml` |
| **冲突（Tier A #1）** | `StudioCardGap`（卡片/分栏间距） | 统一改为 `24`（`feat/main-1216` 现为 `12`） | **唯一推荐：双档分离**——工作台双栏/网格（Home Bento、Ingest/Sorter/Timeline/Lut/Watermark/PhotoLayout 分栏）用 `StudioCardGap=16`；单列阅读分组页（Settings、AssetParser 区块）用 `StudioSectionGap=24`。避免 `1000×700` 双栏工具页浪费横向宽度 |
| **原规范缺失补齐** | 新增 2 页覆盖 | 仅扫旧 8 页，缺 `PhotoLayoutPage` 与 `AssetParserPage` | 补齐两页间距盘点：`AssetParserPage` `18,10,18,12`→`StudioPagePadding*`、`PhotoLayoutPage` `18,12,18,14`→`StudioPagePadding*` |
| **原规范缺失补齐** | 窄窗/中窗断点口径 | 原文仅给 `Wide/Medium/Narrow` 值，未锁 `1000×700` 行为 | 明确 `StudioPageNarrowBreakpoint=760`、`StudioPageMediumBreakpoint=1080`，`1000×700` 归中窗并锁定单列/双栏策略 |

---

## 7. 附录：Tier B 自动裁决项（纯视觉/排版/命名，默认落地不打扰主人）

1. **页标题字号统一 `24px / SemiBold`**：修正 `AssetParserPage`(18)、`WatermarkPage`(20)、`PhotoLayoutPage`(20)、`SettingsPage`(22)，不再单独保留四套页标题字号。
2. **字号下限 `11px`**：全站所有 `8.5/9/9.5/10/10.5px` 辅助字统一上调至 `11px`（仅 `HomePage` 装饰矢量插画内角标例外保留 `9px`）。
3. **`Stage3Controls.xaml` 与 `Stage3Motion.cs` 退场**：合并 5 个有效样式入 `StudioTokens.xaml`、废弃 5 个零引用/纯别名键，删除两份历史阶段文件。
4. **`StudioTokens.xaml` 清理 21 个废弃死键**：删除 `StudioRailWidth`/`StudioMaterial*`/`StudioKeycap*` 等 0 引用过时令牌，保持字典整洁。
5. **暗房叠加色独立命名空间**：统一用 `StudioDarkroom*Brush` 替代 `LutSplitPage`/`WatermarkPage` 中 19 处暗房字面 hex，同时保证 `HighContrast` 走系统高对比色。
6. **单页私有样式去别名化**：凡仅 `BasedOn` 公共样式且零属性增改的私有别名（`SettingsButton`/`IngestSmallButton`/`StageThreeCompactAction`/`BossKeySecondaryButtonStyle`/`WorkflowButton`/`Stage4Switch`/`BossKeyPillSwitchStyle`/`UpdateSegment` 等 14 项）一律直接改用公共键。
7. **AX ID 历史裸名渐进迁移**：`BossKeyPage` 裸名 `StartButton`/`RestoreButton`/`ToggleButton` 在 Phase 3/4 同步改脚本 `verify_studio_ui.ps1` 时再更名，Phase 1–2 不破坏现有 UIA 探针。
8. **`PhotoLayoutPage` 隐藏区块清理**：`PhotoLayoutPage.xaml:91,108` 的两段硬编码 `Visibility="Collapsed"` 与导出提示废话由后续拼版单核对代码控制逻辑后再决定显隐，本规范先要求移除 L186 废话并对齐标题/边距/缩放钮样式。
