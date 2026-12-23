# MediaTools 模块边界与耦合审计（基线 `feat/main-1216@4d128a0`）

> 审计范围：`winui/src/` 下 5 个生产工程 + `tools/` 下 6 个核验/打包脚本（不含 `winui/tests/` 业务源码审计）。全程只读不动代码，方案延续 WinUI 3 code-behind 与既有协调器风格（`StudioTaskHub.cs`、`IngestTaskCoordinator.cs`），不引入 MVVM/DI 重写。

---

## 1. 五工程模块现状表

| 工程 (`winui/src/`) | TFM / 类型 | 源码文件数 | 代码规模（行） | 核心职责与入口 |
|---|---|---:|---:|---|
| `MediaTools.WinUI` | `net10.0-windows10.0.26100.0` / `WinExe` | 84 | 27,205 | 外壳 `App.xaml.cs`、`MainWindow*.cs`（6 文件 2,301L）、10 个业务页 `Pages/*`、主题 `Themes/*`、Win2D 自绘 `Win2D/*`、设置存储 `Settings/*`；**越界滞留** `Ingest/*` 6 个纯服务文件（2,061L） |
| `MediaTools.Services` | `net10.0` / `Library` | 65 | 15,531 | 跨平台/纯 .NET 业务引擎：`AssetParser`、`Lut`（含 D3D11/GPU）、`Resolve`、`Sorter`、`Watermark`、`PhotoLayout`、`Orientation`、`Gpu`、`Updates`、`Ingest`（仅 3 辅助文件 224L）、`MediaDependencies.cs` |
| `MediaTools.Windows` | `net10.0-windows10.0.26100.0` / `Library` | 10 | 3,635 | Windows 专属能力：老板键原生封装与协议（`BossKey*.cs` 6 文件 3,061L）、WIC 图像处理（`WicPhotoLayoutExporter.cs`、`WicWatermarkProcessor.cs`、`WicImageProbe.cs`、`WicPhotoMetadata.cs`） |
| `MediaTools.Shared` | `net10.0` / `Library` | 5 | 1,524 | 底层基础设施：`AppPaths.cs`（含测试隔离开关）、`Logging/AppLog.cs`、`Platform/ExternalProcessRunner.cs`、`Platform/ToolLocator.cs`、`Settings/AppSettings.cs` |
| `MediaTools.BossKeyAgent` | `net10.0-windows10.0.26100.0` / `WinExe` | 2 | 245 | 独立提权老板键守护小进程：`Program.cs`、`BossKeyAgentLoop.cs`；由 `WinUI.csproj:70–110` 编后拷入 `bosskey-agent\` 或 Lite 根目录 |

---

## 2. 依赖方向矩阵与违规收口

### 2.1 工程间依赖矩阵（实测 `csproj` + 源码引用）
| 调用方 \ 被依赖方 | `Shared` | `Services` | `Windows` | `BossKeyAgent` | `WinUI` | 结论 |
|---|---|---|---|---|---|---|
| `MediaTools.Shared` | — | 无 | 无 | 无 | 无 | 干净底层 |
| `MediaTools.Services` | `ProjectRef` | — | 无 | 无 | **隐式字符串反向依赖** | `Updates/UpdateInstaller.cs:44,65` 硬编码 `"MediaTools.WinUI.exe"` |
| `MediaTools.Windows` | `ProjectRef` | `ProjectRef` | — | 无 | 无 | 合法单向 |
| `MediaTools.BossKeyAgent` | 传递 | 传递 | `ProjectRef` | — | **隐式路径反向依赖** | `Program.cs:50` 硬编码 `"MediaTools.WinUI"` 诊断目录名 |
| `MediaTools.WinUI` | 传递 | `ProjectRef` | `ProjectRef` | `ProjectRef(RefOut=false)` | — | 编译无循环，但内部存在**壳层↔页面双向耦合**与 **Ingest 错层** |

### 2.2 三类重点违规与轻量收口方案
1. **`MainWindow.Commands.cs` 硬转具体业务页**：
   - **证据**：`MainWindow.Commands.cs:49,96,115,154` 四处硬转 `Pages.BossKeyPage { IsRecordingHotkey: true }`；`L225` 硬转 `Pages.LutSplitPage` 调 `ToggleSlog3BaseFromShell()`；`L229` 硬转 `Pages.BossKeyPage` 调 `RecordFromShell()`；同类 `MainWindow.Visuals.cs:58–59` 硬转 `HomePage`/`SettingsPage` 调 `Reveal()`。
   - **收口方案**：引入 3 个极简内部接口（零框架开销）：`IStudioShortcutGuard { bool BlocksShellShortcuts { get; } }`（由 `BossKeyPage` 实现）、`IStudioRevealable { void Reveal(); }`（由 `HomePage`/`SettingsPage` 实现）、`IStudioShellAction { bool TryInvokeShellAction(string actionId); }` 或由页加载时通过既有 `MainWindow.ReplaceCommands` 注册自身动作，壳层命令面板只按 `actionId` 分发，不再 `using MediaTools.WinUI.Pages` 做具体页强转。
2. **全仓反调静态 `MainWindow.ActiveShell`（实测 101 处）**：
   - **证据**：覆盖全部 10 页 + `FirstFramePresenter.cs:87`、`MediaToolPrompt.cs:54`、`TestScreenshotCapture.cs:16`。其中 **8 处使用空宽容 `!` 强解引用**（`PhotoLayoutPage.xaml.cs:379,426,632,641,1120,1758`、`WatermarkPage.Export.cs:73`、`WatermarkPage.Input.cs:212`），窗口关闭或隔离测试脱离壳层时存在 `NullReferenceException` 风险。
   - **收口方案**：定义薄接口 `IStudioShellHost`（成员：`ShowToast`、`NavigateTo`、`Tasks`、`Updates`、`BossKey`、`WindowHandle`、`ReplaceCommands`、`OpenShortcuts`），由 `MainWindow` 实现并在 `App` 或 `StudioShell.Current` 暴露；页面调用统一走安全空判断，文件选择器句柄封装为 `TryGetWindowHandle(out nint hwnd)`，消除页面对 `MainWindow` 实体与 `WinRT.Interop.WindowNative` 的散落直连。
3. **绕过壳层直调 `Frame.Navigate`（2 处）与路由表失步**：
   - **证据**：`IngestPage.xaml.cs:1287` 直调 `Frame.Navigate(typeof(SorterPage), directory)`；`LutSplitPage.xaml.cs:1039` 直调 `Frame.Navigate(typeof(SettingsPage), "tools")` 并手清 `Frame.BackStack.Clear()`；且 `StudioTaskHub.cs:117` 的 `StudioPages.Order` 漏掉 `"photolayout"`（导致 `MainWindow.Commands.cs:219` Ctrl+K 搜不到照片拼版），`MainWindow.xaml:498` `CacheSize="8"` 小于 10 页数。
   - **收口方案**：两处全部改走 `IStudioShellHost.NavigateTo("sorter", directory)` / `NavigateTo("settings", "tools")`；`StudioPages.Order` 补齐 10 页并将 `ContentFrame.CacheSize` 扩至 `12`。

---

## 3. 耦合热点 Top 12、巨无霸页切分与 XAML 复用门槛

### 3.1 耦合热点 Top 12
| # | 路径:行号 | 规模 | 症状 | 违规依赖 | 风险 |
|---:|---|---:|---|---|---|
| 1 | `WinUI/Pages/LutSplitPage.{xaml,xaml.cs,Studio.cs,Gpu.cs}` | 2,927L | 单页揉合 LUT 管线/目录库/预览缩放/GPU 渲染/快捷键/导出 | 反向被 `MainWindow.Commands.cs:225` 硬转；`L1039` 直调 `Frame.Navigate` | **高** |
| 2 | `WinUI/Pages/AssetParserPage.{xaml,xaml.cs}` | 2,252L | 单页直控 API 队列/下载调度/缩略图缓存/历史读写/双栏 UI | 10 处 `ActiveShell`；与 `SettingsPage.Parser.cs` 共享凭据弹框状态 | **高** |
| 3 | `WinUI/Pages/PhotoLayoutPage.{xaml,xaml.cs}` | 2,103L | 1,907L 单文件混写画布手势、磁吸排布、水印预览与导出 | 6 处 `MainWindow.ActiveShell!` 强解引用 + 直调 `WindowNative` | **高** |
| 4 | `WinUI/Ingest/CardIngestService.cs`（含同目录 6 文件） | 2,061L | 零 UI 引用纯领域拷贝/批处理/协调逻辑滞留 UI 工程 | 跨层错放：与 `Services/Ingest/*`(224L) 割裂在两个工程 | **高** |
| 5 | `WinUI/Pages/SorterPage.{xaml,xaml.cs,Support.cs}` | 1,963L | 扫描/分类/撤销/Win2D 筛选/报告日志全部压在单页后置 | 依赖旧 `Stage3Controls.xaml`；5 分类色与 2 个 Win2D 控件重复定义 | **中高** |
| 6 | `WinUI/Pages/IngestPage.{xaml,xaml.cs}` | 1,661L | 盘符监听、速率采样、拷贝进度、补拷与 UI 渲染强耦合 | `L1287` 直调 `Frame.Navigate`；`L1296` 违规 `new AccessibilitySettings()` | **高** |
| 7 | `WinUI/Pages/TimelinePage.{xaml,xaml.cs,Studio.cs,Support.cs}` | 1,539L | 草稿发现、时间线 Win2D 绘制、转码状态与响应布局混杂 | 3 处硬编码色值；私有 `Stage4*` 样式重复定义 | **中** |
| 8 | `WinUI/MainWindow.Commands.cs:49,96,115,154,225,229` | 311L | 壳层命令面板与全局快捷键强依赖具体页面内部方法与属性 | 壳层反向硬转 `LutSplitPage`/`BossKeyPage` | **中高** |
| 9 | `WinUI/MainWindow.xaml.cs:44` + 全仓 101 处调用 | 527L | 静态单例 `ActiveShell` 充当全局服务定位器 | 10 页 + 3 辅助类直连 `MainWindow` 具体类，8 处 `!` 强解引用 | **高** |
| 10 | `WinUI/StudioTaskHub.cs:117` + `MainWindow.xaml:498` | 122L | `StudioPages.Order` 缺 `photolayout`；`Frame.CacheSize="8"` | 新增页漏入路由单源与缓存容量，Ctrl+K 缺失且切页触发淘汰重建 | **高** |
| 11 | `WinUI/Pages/BossKeyPage.{xaml,xaml.cs,Desktop.cs}` | 1,291L | 热键录制、微缩桌面自绘、多选弹窗与守护 IPC 状态耦合 | `L84,362,392` 直取 `ActiveShell.BossKey` 与 HWND；4 处主强调按钮冲突 | **中** |
| 12 | `Services/Updates/UpdateInstaller.cs:44,65` + `BossKeyAgent/Program.cs:50` | 130L | 下层工程硬编码主程序名与诊断路径字符串 | 下层对 `MediaTools.WinUI` 隐式命名依赖 | **低中** |

### 3.2 巨无霸页职责切分原则（对齐 `StudioTaskHub` / `IngestTaskCoordinator` 模式）
- **UI 壳（`.xaml` + `.xaml.cs` 目标 ≤ 600L）**：只负责控件事件绑定、视图状态映射、`StudioMotion` 调用与 `IStudioShellHost` 交互。
- **页级状态/任务协调器（`*Coordinator.cs` / `*Controller.cs`，不依赖 XAML 控件）**：
  - `LutSplitPage` (2,927L) → 拆出 `LutLibraryStore`（目录库/收藏/盲刷回滚）与 `LutPreviewScheduler`（防抖抽帧/GPU 调度），`LutSplitPage.xaml.cs` 仅保留视口手势与 UI 刷新。
  - `SorterPage` (1,963L) → 复用并扩展 `IngestTaskCoordinator`，拆出 `SorterSessionController`（扫描/整理/撤销状态机与计数投影）。
  - `IngestPage` (1,661L) → `WinUI/Ingest/*` 下沉 `MediaTools.Services/Ingest/`，页内抽 `IngestTelemetrySampler`（速率曲线采样与峰值统计）。
  - `TimelinePage` (1,539L) → 抽 `TimelineBoardRenderer`（独立 Win2D 绘制器，接 `StudioTokens` 画刷），`.xaml.cs` 仅保留草稿列表与转换触发。
  - `AssetParserPage` (2,252L) & `PhotoLayoutPage` (2,103L) → 分别抽 `AssetParserQueueCoordinator`（队列/并发下载/筛选计数）与 `PhotoLayoutCanvasInteraction`（指针拖拽/磁吸/缩放状态机）。

### 3.3 重复 XAML 抽离门槛（仅抽出现 ≥ 2 次且结构稳定者，不造空壳）
- **收口为 `StudioTokens.xaml` 公共 Style（6 项）**：`StudioCardBorderStyle`（8 页重复）、`StudioSectionLabelStyle`（7 页）、`StudioCaptionTextStyle`（8 页）、`StudioBadgeBorderStyle`（5 页）、`StudioIconButtonStyle`（3 页）、`StudioInsetFieldBorderStyle`（2 页）。
- **抽为轻量 UserControl（仅 2 项）**：
  1. `Controls/StudioPageHeader.xaml`（左 24px 标题 + 可选状态胶囊 + 右侧操作槽 + 统一 8pt 响应边距，复用 8 页）；
  2. `Controls/StudioSegmentBar.xaml`（凹槽底框 `StudioSurfaceRecessedBrush` + `Padding="2"` + 分段按钮容器，复用 5 页：Ingest/Sorter/Timeline/Lut/Settings）。
- **明确不抽空壳**：单页专属视觉（Home Bento 磁贴插画、BossKey 机械键帽、Lut 暗房卷帘、PhotoLayout 拼版画布）保持页内独立。

---

## 4. 脚本与打包兼容审计（6 份 `tools/` 脚本）

| 脚本路径 | 路径 / 命名空间 / UIA 依赖点 | 迁移必改处与风险 |
|---|---|---|
| `tools/check_studio.ps1` (34L) | `L22` 编 `winui/MediaTools.WinUI.sln`；`L27` 调 `winui/tools/verify_bosskey_ui_v2.py`；`L29` 跑 5 个自测 `.csproj` | Phase 4 将 `WinUI/Ingest/*` 下沉 `Services` 时，须核对 5 个测试工程是否直接 `<Compile Include>` 或引用 `MediaTools.WinUI.Ingest` 命名空间 |
| `tools/verify_studio_ui.ps1` (470L) | `L71` 检 `MediaTools.WinUI.exe`；`L266` 断言标题 `'素材工作台'`；`L288` 断言 `HomeFlowIngest='01 插卡收卡'`；`L287–295` 仅校验旧 7 页与 100+ 静态 AX ID | **已存在 3 处脚本过时**：① `L266` 主窗标题已改为 `'MediaTools'`；② `L288` 流按钮前缀 `'01 '` 已移除；③ 缺 `Watermark`/`PhotoLayout`/`AssetParser` 三页及顶栏折叠态探针。Phase 3 必须同步更新；未改脚本前禁止改 `BossKeyPage` 裸 AX ID |
| `tools/verify_watermark_ui.py` (382L) | `L19` 硬路径 `bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe`；`L179,213` 依赖 `Watermark*` AX ID 与中文状态词 | 重构 `WatermarkPage` 控件/文案时，必须保持 `Watermark*` 前缀与 `待处理/已完成/跳过/缺横版水印/缺竖版水印/失败` 精确匹配 |
| `tools/package_studio_clean.ps1` (339L) | `L53–55` 依赖 `winui/src/MediaTools.WinUI`、`Assets\MediaTools.ico`；`L208,265–268` 硬检 `MediaTools.WinUI.pri` 与 `App.xbf`/`MainWindow.xbf`/`Pages\HomePage.xbf`/`Themes\StudioTokens.xbf`；`L251` 检 `bosskey-agent\MediaTools.BossKeyAgent.exe` | **严禁改名或移动** `StudioTokens.xaml`、`HomePage.xaml` 与 `BossKeyAgent` 输出路径；删除 `Stage3Controls.xaml` 不影响其校验清单 |
| `tools/package_studio_lite.ps1` (85L) | `L16–17,38` 依赖 `WinUI.csproj`、`Directory.Build.props`、`Services/Updates/Install-Update.ps1`；`L42` 硬检 `MediaTools.WinUI.{exe,pri,dll}`、`BossKeyAgent.*`、`Pages/SettingsPage.xbf` | 不得移动 `SettingsPage.xaml` 与 `Install-Update.ps1`；若新增 `Controls/*.xaml`，确认 `.xbf` 自动随 `package_studio_clean/lite` 复制 |
| `tools/studio_publish_directory.ps1` (81L) | 纯 Win32 完整性级别（Medium Integrity）创建与校验函数，无项目路径/命名空间耦合 | 零必改项，各打包脚本继续复用 |

---

## 5. 低到高风险拆分 Phase 顺序

| Phase | 核心目标与改动文件 | 不动范围 | 回滚命令 | 必跑回归命令与最小验证 |
|---|---|---|---|---|
| **Phase 1**<br>令牌与红线清理（最低风险） | 1) `StudioTokens.xaml` 补 8pt 令牌、暗房/分类刷、6 个公共 Style；<br>2) 迁移并删除 `Stage3Controls.xaml` 与 `Stage3Motion.cs`；<br>3) 清 19 处暗房/业务硬编码色；<br>4) 修 `IngestPage.xaml.cs:1296` 违规 `AccessibilitySettings` | 不改页面骨架、不改导航与路由、不改 AX ID、不动 `Services/` | `git revert <phase1_sha>`（或单分支丢弃） | `dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal`<br>最小验证：浅/深/高对比三主题切换无拼花、Lut/Watermark 暗房角标可读、Ingest 完成页动效正常 |
| **Phase 2**<br>高频样式与 2 个控件抽离（低中风险） | 1) 抽 `Controls/StudioPageHeader.xaml` 与 `Controls/StudioSegmentBar.xaml`；<br>2) 清理 10 页 14 项纯别名私有 Style；<br>3) 落地 `docs/design.md` 4.2 全仓文案纠错与 4.3 副标题删留 | 不改 `MainWindow` 导航状态机、不动业务服务逻辑与 AX ID | `git revert <phase2_sha>` | `pwsh -File tools/check_studio.ps1 -Step all` + `python tools/verify_watermark_ui.py`<br>最小验证：确认新 `.xbf` 随 `package_studio_lite.ps1` 出包且 Watermark/Lut/AssetParser 文案零截断 |
| **Phase 3**<br>壳层解耦与路由收口（中高风险） | 1) 引入 `IStudioShellHost`/`IStudioShortcutGuard`/`IStudioRevealable`；<br>2) 消除 `MainWindow.Commands.cs:49,96,115,154,225,229` 硬转与 2 处 `Frame.Navigate`；<br>3) 清 8 处 `ActiveShell!` 强解引用；<br>4) 修 `StudioPages.Order` 补 `photolayout` + `CacheSize=12`；<br>5) 同步修复 `tools/verify_studio_ui.ps1` | 不做巨页内部算法重构、不动 `WinUI/Ingest` 物理移动 | `git revert <phase3_sha>` | `pwsh -File tools/check_studio.ps1 -Step all` + `pwsh -File tools/verify_studio_ui.ps1`<br>最小验证：Ctrl+K 搜到全部 10 页、Ingest→Sorter 与 Lut→Settings 跳转顶栏/侧栏高亮同步、BossKey 录键拦截 Ctrl+K |
| **Phase 4**<br>按页瘦身与首迁试点（高风险） | 1) **首迁试点：`AssetParserPage`**（单列骨架改造 + 历史改抽屉 + 抽 `AssetParserQueueCoordinator`）；<br>2) 按风险递增依次瘦身 `TimelinePage` → `SorterPage` → `IngestPage`（同步将 `WinUI/Ingest/*` 下沉 `Services/Ingest/`）→ `PhotoLayoutPage` → `LutSplitPage` | 每张子单严守「单页 + 其协调器」，禁止多页混改；`UpdateInstaller.cs` 与 `BossKeyAgent` 仅按需参数化 | 按子单独立分支逐单 `git revert <sub_sha>` | 每子单必跑 `check_studio.ps1` + 对应页面真机 3 视口（`1000×700`/`1280×800`/`1920×1080`）浅/深主题截图验收 + `package_studio_clean.ps1` 出包核验 |
