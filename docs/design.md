# MediaTools 设计规范与全仓 UI 审计（基线 `main@e714650` · `v1.0.96` · 2026-12-23）

> 架构红线：保持 WinUI 3 code-behind，不引入 MVVM/DI/`{x:Bind}` 重写；`Themes/StudioTokens.xaml` 为唯一基础资源字典，保持 `App.xaml:7–10` 合并顺序（`XamlControlsResources` → `StudioTokens.xaml`）、`SystemBackdrop = null`（`MainWindow.xaml.cs:131`）与 `ElementTheme.Default` 兜底（`App.xaml.cs:174`）。全仓无 `.resw` 文件（实测 0 个），UI 文案全部位于 `.xaml` 与页面 `.cs`。配置根目录默认收拢至 `%APPDATA%\MediaTools`（`MediaTools.Shared/AppPaths.cs:127–140,396–407`）。

---

## 1. 现状取证

### 1.1 公共样式与复用控件现状（`StudioTokens.xaml` 与 `Controls/`）
`Themes/StudioTokens.xaml`（938 行）已收口原跨页公共排版、容器与暗房语义刷；`Controls/` 目录承载 2 个复用控件：
- `Controls/StudioPageHeader.xaml`（47L，`.xaml.cs` 167L）：统一 `StudioTitleFontSize`（24px）页标题、徽章与右侧操作槽，已接入除 `HomePage` 外的全部 9 个业务页。
- `Controls/StudioSegmentBar.xaml`（14L，`.xaml.cs` 18L）：统一分段器凹槽容器，已接入除 `HomePage`、`WatermarkPage` 外的 8 个业务页。
- 公共样式（`StudioTokens.xaml:882–937`）：`StudioSectionLabelStyle`、`StudioCaptionTextStyle`、`StudioMonoPathStyle`、`StudioMetricCounterStyle`、`StudioBadgeBorderStyle`、`StudioCardBorderStyle`、`StudioInsetFieldBorderStyle`、`StudioIconButtonStyle`。

### 1.2 外壳与 10 页私有资源盘点
| 文件 | `x:Key` 资源数 | 私有项明细 | 备注 |
|---|---:|---|---|
| `MainWindow.xaml` | 8 | `StudioCircleIconButtonStyle`/`ActiveStyle`、`StudioCapsuleToggleStyle`、`StudioTopNavButtonStyle`、`StudioCaptionCapsuleButtonStyle`/`CloseButtonStyle`、`StudioSidebarSectionLabel`、`StudioSidebarItemStyle` | 壳层专属，保留（含 1 处内联 `ListViewItem`） |
| `BossKeyPage.xaml` | 8（+1 隐式 `ListViewItem`） | 键帽/预设/窗口模板 8 项 + 弹窗内隐式 `ListViewItem`（L135） | 专属模板保留；已无重复按钮与开关别名 |
| `SettingsPage.xaml` | 7 | `SettingsCardWrapThreshold`、`SettingsCardHorizontal/VerticalHeaderContentSpacing`、`SettingsRowTitleStyle`、`SettingsCardStyle`、`ThemePreview`、`StudioSwatchButtonStyle` | 旧隐式 `TextBlock` 已移除 |
| `AssetParserPage.xaml` | 3 | `ParserHistoryItemContainer`、`ParserHistoryItemTemplate`、`ParserResultCardTemplate` | 仅保留列表容器与卡片模板 |
| `HomePage.xaml` | 3 | `HomeLabel`、`HomeTitle`、`HomeTile` | Bento 磁贴专属样式 |
| `IngestPage.xaml` | 2（+1 内联） | `IngestTitle`、`IngestCardSlot` | 卡片槽位专属 |
| `LutSplitPage.xaml` | 2（+1 内联） | `LutMiniResetButtonStyle`、`LutModeStyle` | 模式卡与微重置按钮专属 |
| `WatermarkPage.xaml` | 2（+1 内联） | `QueueRowHeight`、`SlotButton` | 队列行高与槽位钮专属 |
| `PhotoLayoutPage.xaml` | 1 | `PhotoLayoutModeRadioStyle` | 拼版模式单选专属 |
| `SorterPage.xaml` | 1 | `SorterCounterFilterStyle` | 分类计数筛选专属；5 个分类刷已上收 `StudioTokens.xaml` |
| `TimelinePage.xaml` | 0（+1 内联） | 无 | 已清零 `Page.Resources` |

### 1.3 全仓 XAML / C# 硬编码色值审计（排除 `StudioTokens.xaml`）
实测字面 hex 共 **32 处**（15 行）、`Color.FromArgb` 共 **31 处**；业务暗房与警示硬编码色均已迁入主题刷，剩余均为预设数据或算法兜底：

| 状态 / 分类 | 源码位置 | 现状色值 | 说明 |
|---|---|---|---|
| **已修（改走主题刷）** | `LutSplitPage.xaml:319–382`、`WatermarkPage.xaml:30–47,122,128` | `{ThemeResource StudioDarkroom*Brush}` / `StudioCheckerBackdropBrush` | 暗房角标、空态与水印缩略图棋盘底已全部主题化 |
| **已修（改走主题刷）** | `BossKeyPage.xaml:38`、`BossKeyPage.xaml.cs:543,546`、`TimelinePage.Studio.cs:378–381` | `StudioTextOnAccentBrush` / `StudioErrorBrush` / `ReadColor(...)` | 白色字、录制红点与时间线字色已走主题刷 |
| **允许保留（语义预设/数据）** | `SettingsPage.xaml:61–66,71`、`SettingsPage.Studio.cs:111–116`、`AccentColorSettings.cs:11`、`PhotoLayoutPage.xaml.cs:282` | 6 枚强调色预设 `#0078D4`…`#EAB308`、6 扇区色轮、默认蓝 `#0067C0`、导图背景 `#000000` | 用户可选品牌色、色轮与拼版输出背景数据 |
| **允许保留（机制/兜底）** | `AccentResources.cs:53–89`、`MainWindow.TitleBar.cs:210`、`HomePage.xaml.cs:313–315`、`BossKeyPage.Desktop.cs:38`、`CategoryBlocksCanvas.cs:257–460`、`TimelinePage.Studio.cs:83,342,563–582`、多处 `Colors.Transparent` | 混色 `Colors.White/Black`、Win2D 未就绪回退值、透明命中层、`StudioWindowBrush` 叠加半透罩层 | 算法基准或异常回退，不主导常规主题表面 |

---

## 2. 基础令牌与组件规范

### 2.1 令牌矩阵（唯一字典 `Themes/StudioTokens.xaml`）
- **主题双字典 + 高对比**：`ThemeDictionaries` 严格使用 `x:Key="Light"`（L5，111 键）、`x:Key="Default"`（L166，111 键，深色默认，严禁改名 `Dark`）与 `x:Key="HighContrast"`（L330，86 键）。`AccentResources.cs` 仅覆写 `Light`/`Default` 下的 `SystemAccentColor*` 与 `StudioAccent*` 刷，不触碰 `HighContrast`。
- **8pt 间距体系**：页外边距令牌宽/中 `24,24,24,32`、窄 `16,16,16,24`；普通卡片内边距 `16`（紧凑卡 `8`）；卡间距双档：`StudioCardGap=16`（工具双栏紧凑）与 `StudioSectionGap=24`（分组阅读页）；列表行 `StudioRowPadding=0,8` 与 `Spacing="8"` 择一不双算；标题到内容 `StudioPageHeaderMargin=0,0,0,8`。
- **字体与字号**：默认使用 Windows 内建系统字体（`Segoe UI Variable, Segoe UI, Microsoft YaHei UI` / `Cascadia Mono, Consolas`，见 `StudioTokens.xaml:420–421,494–496`），不随包携带第三方字体；支持在设置页选择已安装系统字体并安全重启切换（`Settings/UiFontCatalog.cs`、`Settings/UiFontRuntime.cs`、`SettingsPage.xaml:80–83`）。字号阶梯：首页问候 `StudioGreetingFontSize=26`、页标题 `StudioTitleFontSize=24`（9 个业务页已通过 `StudioPageHeader` 统一）、卡片标题 `15/SemiBold`、正文 `13.5`、说明/区段小标 `12`、数据大计数 `19/SemiBold Tabular`。
- **字号 `<11px` 现存项**：全站装饰插画与微图标存在少量 8.5–10.5px（`MainWindow.xaml:398–404,502,506,530,592`、`HomePage.xaml:123–130,154,180–207,302–326,442`、`LutSplitPage.xaml:131,523,546,569`、`BossKeyPage.xaml:32`、`StudioTokens.xaml:859`、`TimelinePage.xaml:34`）；业务正文提示仅剩 `LutSplitPage.xaml:662`（`ExportResampleNoteText`，`FontSize="10.5"`）待抬至 `11`。
- **圆角与边框**：主卡片 `12`（`StudioCardRadius`）、内嵌块 `8`（`StudioInputRadius`/`StudioButtonRadius`）、状态标签 `6`（`StudioTagRadius`）、导航 `8`（`StudioNavRadius`）、键帽 `10`（`StudioKeycapRadius`）。边框统一 `1px`：`StudioCardBevelBorderBrush` / `StudioBorderBrush` / `StudioBorderStrongBrush`。

### 2.2 `StudioTokens.xaml` 现有键三表（93 个非主题键，57 个外部零引用）
| 分类 | 数量 | 键清单与现状 |
|---|---:|---|
| **外部已引用** | 36 | 框架覆写 `ContentControlThemeFontFamily`、字体族（`StudioDisplayFontFamily`/`StudioTextFontFamily`/`StudioMonoFontFamily`）、圆角（`StudioCardRadius`/`StudioBentoRadius`/`StudioButtonRadius`/`StudioTagRadius`）、字号（`StudioTitleFontSize`/`StudioCardTitleFontSize`/`StudioBodyFontSize`）、`StudioCardPadding`、`StudioPagePaddingWide`/`Narrow`、`StudioPageHeaderMargin`、`StudioPageNarrowBreakpoint`、`StudioLinePath` 及 19 个命名控件样式（见 2.3） |
| **仅字典内自引用** | 8 | `StudioCardGap`(16)、`StudioSectionGap`(24)、`StudioCaptionFontSize`(12)、`StudioLabelFontSize`(12)、`StudioCounterFontSize`(19)、`StudioTagHeight`(22)、`StudioSegmentPadding`(10,4)、`StudioInputRadius`(8) |
| **全仓零引用（待页面逐步替换字面量）** | 49 | `FocusVisual*`(3)、`StudioSpace0..StudioSpace72`(12)、`StudioZeroThickness`、`StudioPageInset*`/`TopInset*`/`BottomInset*`(6)、`StudioCardInset`/`CompactCardInset`、`StudioRowGap`/`HeaderGap`、`Studio*ColumnWidth`(6)、`StudioSettingsMaxWidth`(880)、`StudioGreetingFontSize`(26)、`StudioLabelCharacterSpacing`、`Studio*ButtonHeight`(3)、`StudioInputHeight`、`StudioProgressHeight`、`StudioToastDurationMilliseconds`、`StudioNavigationBreakpoint`(720)、`StudioSearchBreakpoint`(860)、`StudioPageMediumBreakpoint`(1080)、`StudioPagePaddingMedium`、`StudioOptionPadding`、`StudioRowPadding`、`StudioNavRadius`、`StudioKeycapRadius` |

### 2.3 按钮体系收口（20 命名样式 + 单视图主强调规则）
`StudioTokens.xaml`（19 个）与 `App.xaml:12`（1 个）现有 **20 个**命名控件样式：
1. **主操作**：`StudioPrimaryButtonStyle`（34px）、`StudioCtaButtonStyle`（38px）、`AccentButtonStyle`（系统别名，基于 `StudioPrimaryButtonStyle`）。
2. **次操作**：`StudioSecondaryButtonStyle`（34px）、`StudioCompactButtonStyle`（28px）、`StudioIconButtonStyle`（28×28）、`StudioGhostButtonStyle`（28px）。
3. **切换/分段/路径/排版/容器**：`StudioDisclosureStyle`、`StudioSegmentToggleStyle`、`StudioSegmentRadioStyle`、`StudioHorizontalSegments`、`StudioToggleSwitch`（`App.xaml:12`）、`StudioLinePath`、`StudioSectionLabelStyle`、`StudioCaptionTextStyle`、`StudioMonoPathStyle`、`StudioMetricCounterStyle`、`StudioBadgeBorderStyle`、`StudioCardBorderStyle`、`StudioInsetFieldBorderStyle`。
4. **单视图主强调规则（强约束）**：同一可见视口内最多允许 **1 个** 主强调按钮。核查现状：
   - `AssetParserPage.xaml`：**已修**（运行时在 `ParseButton` 与 `DownloadSelectedButton` 之间动态切换唯一主按钮，见 `AssetParserPage.xaml.cs:484–488`）。
   - `SorterPage.xaml`：**已修**（`SmartScanNowButton:183` 已降为 `StudioSecondaryButtonStyle`，仅 `StartButton:134` 为主按钮）。
   - `SettingsPage.xaml:124`：合规互斥（`DownloadUpdateButton` 与 `InstallUpdateButton` 均用 `AccentButtonStyle`，按更新状态互斥显隐）。
   - `BossKeyPage.xaml`：**未修**（页内 `StartButton:53` 与 `ToggleButton:99` 同用 `StudioPrimaryButtonStyle`；弹窗内另有 `PickerDoneButton:155`）。

### 2.4 动效、辅助功能 / AX ID 与现行产品交互规范
- **动效规范**：统一走 `StudioMotion`（`MainWindow.Visuals.cs:210`），遵守 `StudioMotion.Enabled`（校验 `SafeMode.Has("no-motion")` 与 `StudioAccessibility.AnimationsEnabled`）。切页入场统一 `fadeIn: false`（`MainWindow.Visuals.cs:55,63–64`），禁止新增 `ThemeShadow` / `AcrylicBrush` / `SystemBackdrop`。`IngestPage.xaml.cs:1196` 已直调 `StudioMotion.Reveal(CompletionPanel, 0, 350)`。
- **辅助功能与 AX ID 规范**：高对比与动画开关唯一入口为 `StudioAccessibility.cs`（Win32 SPI）；全仓已无业务代码调用 `new AccessibilitySettings()`（`IngestPage` **已修**）。静态控件 AX ID 统一 `<PagePrefix><Role><Action>`（`BossKeyPage` 已统一 `BossKeyStartButton`/`BossKeyToggleButton`/`BossKeyRestoreButton`）；虚拟列表项 AX ID 走 `StudioAutomationIds.cs`（82L，L53/59/67 `ForStableKey`/`ForPath`/`ForWindow`）。
- **新功能页接入 Checklist**：① 在 `StudioPages.Order` & `Titles`（`StudioTaskHub.cs:117–118`）注册并确认 `ContentFrame.CacheSize`（现为 `12`，`MainWindow.xaml:495`）；② `MainWindow.xaml` 顶栏+侧栏加入口与 AX ID；③ `MainWindow.xaml.cs:250–251` 附近注册路由映射；④ 快捷键面板 `MainWindow.xaml:544` 与 `MainWindow.Commands.cs:99` 同步（注：当前仍仅实现 `Alt + 1 ~ 8`，未覆盖第 9/10 页）；⑤ 复用 `StudioPageHeader`/`StudioSegmentBar`/`StudioTokens`；⑥ 补齐 `tools/verify_studio_ui.ps1` 页级与命令面板探针；⑦ 通过三视口与浅/深/高对比验证。
- **现行跨页产品交互口径（`v1.0.80`–`v1.0.96`）**：
  - **统一配置家与单 JSON 备份**：配置默认收拢 `%APPDATA%\MediaTools`（不可写时依次回退 `LocalAppData` → `Temp` → 程序目录 `\data`，见 `AppPaths.cs:127–140,197–206,396–407`）；启动时由 `ConfigHomeMigration.Consolidate` 非破坏迁入旧目录配置（`App.xaml.cs:108,129`、`ConfigHomeMigration.cs:9–35`）。设置页支持导出/校验导入/导入前自动备份/回滚单 JSON 配置（`ConfigBackupService.cs:36–70`、`SettingsPage.xaml:160–174`、`SettingsPage.Backup.cs`），不含日志、缓存、整理批次与大工具本体。
  - **首页工具缺失红字提醒**：纯本地只读检测缺失依赖（`ffmpeg`/`ffprobe`/`orientation-model`/`mpv`/`onnx-runtime`），缺失时在首页问候区下方显示 `MissingToolsBanner` 红字（`StudioErrorBrush`，`HomePage.xaml:92–95`、`Pages/MediaToolStatus.cs:11–124`），点击查看影响并可直达设置页外部工具区（`Pages/MediaToolPrompt.cs:67`）。
  - **安装运行中确认退出**：安装器检测到主程序或老板键守护仍在运行时弹出确认框（`installer/SetupProgram.cs:119–166`），通过命名事件 `Local\MediaTools.ExitForInstall.<hash>` 通知主程序优雅退出（`App.xaml.cs:244–282`），8 秒超时后先结束主程序并再等守护退出，仍无法退出则中止且不改现有版本（`SetupProgram.cs:116–117,249–304`）。
  - **应用内更新走代理发布页**：读取 GitHub 公开 `releases.atom` 与 `expanded_assets` HTML（避开需配额与令牌的 `api.github.com`），`HttpClientHandler` 保持 `UseProxy = true, Proxy = null` 走系统默认代理且匿名无令牌（`Services/Updates/GitHubReleaseSource.cs:21–54,59–106,161–174`）；下载前强制校验 `SHA256SUMS.txt`（`UpdateService.cs:93`）。
  - **LUT 预览后端与重采样导出**：默认支持同进程 MPV 预览并保留 FFmpeg 回退（`LutSplitPage.xaml:437–445`）；空格键播放/暂停受 `_flyoutOpen || InputFocused()` 保护防止误触（`LutSplitPage.Studio.cs:283`）；导出提供独立高精度网格重采样（`65³` 等，保留 `TITLE/DOMAIN` 与超域值，`LutSplitPage.xaml:612–662`）。

---

## 3. 页面骨架与 `AssetParserPage` 单列专项

### 3.1 锁定三视口布局矩阵（`1000×700` / `1280×800` / `1920×1080`）
| 视口档位 | 窗口宽度区间 | 外边距 (`L,T,R,B`) | 主区布局模式 | 右/左检视列宽 | 表单页 `MaxWidth` | 空状态容器高度上限 |
|---|---|---|---|---|---|---|
| **窄窗（堆叠）** | `< 760px` | `16,16,16,24` | 单列上下堆叠，外层 `ScrollViewer` | `100%` | `100%` | `≤ 220px` |
| **中窗（标准最小）** | `760–1079px`（含 `1000×700`） | `24,24,24,32` | 工具页两栏紧凑或可折叠侧栏；`AssetParserPage` 单列 | `268–308px`（`Timeline` `236px`） | `880px` | `≤ 240px` |
| **宽窗（主工作区）** | `≥ 1080px`（含 `1280×800`, `1920×1080`） | `24,24,24,32` | 工具页两栏全高撑满；`HomePage` Bento 3 列；表单页居中 | `288–340px`（主视口 `*`） | `880px`（`AssetParser` `1280px`） | `≤ 260px`（暗房画布区除外） |

> 约束：主工作区禁止出现「空状态占满 `Height="*"` 造成大面积空白」；非画布类页面空态卡须设 `MaxHeight` 或 `VerticalAlignment="Top"` + 明确下一步动作。

### 3.2 `AssetParserPage` 单列专项架构（已落地 · `v1.0.96` 宽高比与留白收口）
1. **单列容器与历史抽屉**：`SplitView`（`HistoryDrawer`，`AssetParserPage.xaml:253–335`）承载历史记录覆盖抽屉（宽度 `Math.Min(320, Math.Max(260, width - 32))`，`AssetParserPage.xaml.cs:88`）；主内容区 `MainContentGrid MaxWidth="1280"`（`AssetParserPage.xaml:342–343`），`RowSpacing=0` 配合条件 `Margin` 避免反馈区折叠时出现双倍空距。
2. **输入与配置区**：`StudioPageHeader`（L353）+ 多行输入框（`MaxHeight="88"`）+「粘贴 / 解析链接 / 清空」（L424–442）+ `StudioWrapPanel Spacing="8"` 换行配置行（L446），模式分段器复用 `StudioSegmentBar`（L448）。
3. **结果区留白与自适应卡片（`v1.0.96`）**：
   - 空态：`CurrentResultPanel` 置顶并限高 `MaxHeight="220"`（`AssetParserPage.xaml:571–576`、`AssetParserPage.xaml.cs:463–464`），无结果时隐藏结果顶栏（L587）。
   - 结果态：放开 `MaxHeight = double.PositiveInfinity` 并保持 `VerticalAlignment="Top"`（`.xaml.cs:475–476`），主强调按钮切至 `DownloadSelectedButton`（`.xaml.cs:484–488`）。
   - 卡片几何：由纯计算类 `AssetParserCardLayout.cs:22–99` 按素材原始宽高比推导等视觉面积尺寸（`TargetCoverSide=192`，`MinCardWidth=200` / `MaxCardWidth=296`，`MinCoverHeight=108` / `MaxCoverHeight=324`，未知/音频默认 `1:1` 防止偏向横版裁切），并由 `ParserResultWrapPanel`（`AssetParserPage.xaml:739`、`AssetParserPage.xaml.cs:1336–1373`）执行顶对齐流式换行。队列/快照/筛选计数/画质模型已拆入 `AssetParserQueueCoordinator.cs`（503L）。

---

## 4. 文字口径、文案核查与副标题规范

### 4.1 统一文字口径
- **说人话，贴摄影/后期直觉**：优先用「保留色彩 / 保留明暗 / 色彩明暗混合 / 原始效果」，禁用「剥离明暗」「原样直通」「实时盲刷」「原子落盘」「Windows DPAPI」「接口」等开发/底层术语。
- **动作一致**：所有「完成后打开」统一写「完成后打开输出目录」（下载页写「下载完成后打开」）。短句标签与提示末尾不加句号；仅完整多句警告保留句号。

### 4.2 全仓文案纠错核查（`.xaml` + UI `.cs`，实测 0 `.resw`）
全部 UI 层文案纠错项均已修复（`AssetParserPage` 已去“接口”并统一「清空选择 / 下载完成后打开」，`LutSplitPage` 已统一「保留色彩 / 保留明暗 / 色彩明暗混合 / 原始效果 / 导出不覆盖原文件」，`SettingsPage` 已改「仅在本机加密保存」，`IngestPage` 已改「拷贝完成后打开输出目录 / 大文件高速读写 · 小文件并发 / 写完再落盘，中断不损文件」，`SorterPage:213` 已改「统计为识别数，非最终移动数」，`PhotoLayoutPage:98` 已改「清空画布」，`MainWindow.xaml:544,555` 已改「直达工作台页面 / 浮层实时预览 / 还原」）。仅剩 2 处细节：

| 路径:行号 | 现状 | 状态 |
|---|---|---|
| `MainWindow.xaml:544` & `MainWindow.Commands.cs:99` | 文案与键盘监听仍限定 `Alt + 1 ~ 8` | **未修**：未扩至覆盖第 9/10 页（媒体解析、照片拼版） |
| `LutSplitPage.xaml.cs:330` | 代码注释中含「只保留颜色 / 剥离明暗」 | 仅注释，非 UI 文案，顺手改动时同步即可 |

### 4.3 现行副标题与提示语保留表
| 页面控件 (`路径:行号`) | 现行文案 | 规则 |
|---|---|---|
| `HomePage.xaml:80` | `25 FPS · 实时时间码` | 保留（强化摄影工作台特征） |
| `HomePage.xaml:288` | `拆解色彩与明暗 · 支持 S-Log3 还原` | 保留（已精简为功能要点） |
| `IngestPage.xaml:235–237` | `大文件高速读写 · 小文件并发` / `源卡只读 · 不覆盖` / `写完再落盘，中断不损文件` | 保留（无底层术语的安全边界提示） |
| `LutSplitPage.xaml:428` | `按住 \ 看原图 · [ ] 切 LUT · 双击/F 全屏 · Esc 退出` | 保留（高频快捷键引导） |
| `LutSplitPage.xaml:697` | `导出不覆盖原文件` | 保留（防覆盖提示） |
| `WatermarkPage.xaml:47` | `自动匹配横版和竖版水印` | 保留（核心自动匹配能力） |
| `PhotoLayoutPage.xaml:76` | `JPG · 每组一张` | 保留（`ExportSummary` 动态更新） |
| `PhotoLayoutPage.xaml:241` | `拖动分割线调整上下水印位置` | 保留（操作指引） |

---

## 5. 逐页现状与待办清单（外壳 + 10 页）

| 页面 | XAML 行数 | 私有 `x:Key` | 按钮数（主强调） | 字面非 8pt 偏差（非 8pt / 总数） | 现状与剩余待办 |
|---|---:|---:|---:|---:|---|
| **MainWindow** | 601 | 8 | 29（0） | 29 / 33 | `CacheSize="12"`（L495）与 `StudioPages.Order`（10 页）已齐；**待办**：`MainWindow.Commands.cs:99` 与 `MainWindow.xaml:544` 快捷键仅 `Alt+1~8`；微图标/浮层 10–10.5px 待评估 |
| **AssetParserPage** | 751 | 3 | 27（1，运行时切换） | 40 / 49 | 单列 + `SplitView` 抽屉 + `AssetParserCardLayout` + `AssetParserQueueCoordinator` 已落地；**待办**：字面间距逐步对齐 8pt 令牌；`.xaml.cs`（1,381L）后续按需继续瘦身 |
| **HomePage** | 477 | 3 | 14（0） | 17 / 20 | 已接入缺失工具红字条 `MissingToolsBanner`（L92–95）；**待办**：`PageContent`（`24,10,24,16`）与 `Bento`（`ColumnSpacing/RowSpacing="12"`）对齐 `StudioPagePadding*` 与 `StudioCardGap=16` |
| **IngestPage** | 301 | 2 | 15（1） | 20 / 23 | 已迁 `StudioPageHeader` / `StudioSegmentBar` / `StudioCardBorderStyle` / `StudioMotion.Reveal`，已删违规 `AccessibilitySettings`；**待办**：`IngestPage.xaml.cs:171–176` 响应 `sidePad`（28/20/14）改读令牌 |
| **SorterPage** | 219 | 1 | 17（1） | 18 / 24 | 双主按钮已修，分类色刷已上收 `StudioTokens`；**待办**：`SorterPage.xaml.cs:162–170` 响应 `sidePad`（28/20/14）改读令牌 |
| **TimelinePage** | 97 | 0 | 14（1） | 31 / 35 | `Page.Resources` 已清零，时间线字色已走读刷；**待办**：`TimelinePage.Studio.cs:301–305` 响应 `sidePad`（28/20/14）改读令牌；L34 微字号 10–10.5px |
| **LutSplitPage** | 711 | 2 | 46（1） | 59 / 65 | 暗房色刷、4 模式正例、MPV/FFmpeg 后端、空格防冲突与重采样导出已落地；**待办**：`LutSplitPage.Studio.cs:433–438` 响应 `sidePad` 改读令牌；L662 `ExportResampleNoteText` `10.5px` 抬至 `11px`；非 8pt 间距全站最多 |
| **WatermarkPage** | 185 | 2 | 18（1） | 8 / 9 | `StudioPageHeader`、暗房与棋盘语义刷已落地；仅 8 处字面非 8pt 间距 |
| **PhotoLayoutPage** | 271 | 1 | 17（1） | 11 / 14 | 已接入 `StudioPageHeader`、`StudioSegmentBar`、`StudioIconButtonStyle`（L134,136）与文案修正；**待办**：`Root` `Padding="18,12,18,14"`（L70）对齐令牌；L144/146/185 `Visibility="Collapsed"` 检查显隐策略 |
| **BossKeyPage** | 161 | 8（+1 隐式） | 24（**2 页内** + 1 弹窗） | 30 / 40 | 录制红点与白色字已走主题刷，AX ID 已带前缀；**待办**：页内 `StartButton:53` 与 `ToggleButton:99` 同用 `StudioPrimaryButtonStyle` 未收口；`BossKeyPage.xaml.cs:511–515` 响应 `sidePad` 改读令牌 |
| **SettingsPage** | 183 | 7 | 43（2 互斥） | 30 / 32 | 已接入 9 分组（含界面字体、应用更新、单 JSON 配置备份与恢复）、移除旧隐式 `TextBlock`；**待办**：`PageContent`（L14）`MaxWidth="900"` / `Padding="24,12,24,24"` 对齐 `StudioSettingsMaxWidth=880` 与 `StudioPagePaddingWide` |

---

## 6. 全局间距令牌融合口径（双档分离）

> 以下 8pt 规范已落地至 `Themes/StudioTokens.xaml:427–492`，作为 10 个业务页后续间距微调的唯一真源。

| 项目 | 令牌 | 现行值 | 适用范围 |
|---|---|---|---|
| 页面主外边距 | `StudioPagePaddingWide` / `Medium` / `Narrow` | `24,24,24,32` / `24,24,24,32` / `16,16,16,24` | 替换 5 页代码后置 `sidePad=28/20/14` 与 `Home`/`PhotoLayout`/`Settings` 字面量 |
| 卡片内边距 / 行距 / 标题距 | `StudioCardPadding` / `StudioRowPadding` / `StudioPageHeaderMargin` | `16` / `0,8` / `0,0,0,8` | 列表行内距与 `Spacing="8"` 择一不双算 |
| 双档卡距 | `StudioCardGap` / `StudioSectionGap` | `16` / `24` | 工具双栏与 Bento 网格用 `16`；单列阅读分组页用 `24` |
| 8pt 基础栅格档 | `StudioSpace0..StudioSpace72` | `0, 2, 4, 8, 16, 24, 32, 40, 48, 56, 64, 72` | 小控件允许 `2/4` |
| 窄/中窗断点 | `StudioPageNarrowBreakpoint` / `StudioPageMediumBreakpoint` | `760` / `1080` | `1000×700` 归中窗并锁定单列/紧凑双栏 |
| 表单阅读宽 | `StudioSettingsMaxWidth` | `880` | 设置页 `MaxWidth`（现 `900` 待对齐） |

---

## 7. 附录：长期视觉与排版约束

1. **页标题统一 `24px / SemiBold`**：业务页统一通过 `Controls/StudioPageHeader` 输出，禁止手写独立页标题字号。
2. **字号下限 `11px`**：新增业务正文、说明与提示字号不得低于 `11px`（装饰矢量插画与极小符号图标除外；待修 `LutSplitPage.xaml:662`）。
3. **暗房叠加色独立语义刷**：暗房画布叠加层与空态统一使用 `StudioDarkroom*Brush` / `StudioCheckerBackdropBrush`，保证 `HighContrast` 可读。
4. **单页私有样式去别名化**：禁止新增仅 `BasedOn` 公共样式且零属性增改的私有别名；复用结构走 `StudioTokens.xaml`、`StudioPageHeader` 或 `StudioSegmentBar`。
5. **单视图单主强调**：同一可见视口最多保留 1 个 `StudioPrimaryButtonStyle` / `StudioCtaButtonStyle` / `AccentButtonStyle`（待修 `BossKeyPage`）。
6. **AX ID 命名规范**：静态控件保持 `<PagePrefix><Role><Action>`，虚拟列表走 `StudioAutomationIds.cs`；改动 ID 时须同步更新 `tools/verify_studio_ui.ps1` 与 `tools/verify_watermark_ui.py`。
7. **`PhotoLayoutPage` 隐藏区块**：`PhotoLayoutPage.xaml:144,146,185` 的 `Visibility="Collapsed"` 由运行时状态切换，改动前须核对 `PhotoLayoutPage.xaml.cs` 显隐控制逻辑。
