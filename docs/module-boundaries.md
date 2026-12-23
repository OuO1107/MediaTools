# MediaTools 模块边界与耦合审计（基线 `main@e714650` · `v1.0.96` · 2026-12-23）

> 审计范围：`winui/src/` 下 5 个生产工程 + `installer/` 独立安装卸载源码 + `tools/` 下 6 个核验/打包脚本（另附 `package_studio_installer.ps1` 与 `scripts/selftest.ps1`；不含 `winui/tests/` 下 18 个测试 `.csproj` 的业务源码审计）。全程只读不动代码，延续 WinUI 3 code-behind 与既有协调器风格（`StudioTaskHub.cs`、`IngestTaskCoordinator.cs`、`AssetParserQueueCoordinator.cs`），不引入 MVVM/DI 重写。

---

## 1. 模块现状表（5 生产工程 + 安装器）

| 工程 / 目录 | TFM / 类型 | 源码文件数 | 代码规模（行） | 核心职责与入口 |
|---|---|---:|---:|---|
| `winui/src/MediaTools.WinUI` | `net10.0-windows10.0.26100.0` / `WinExe` | 99（84 `.cs` + 15 `.xaml`） | 32,117 | 外壳 `App.xaml.cs`、`MainWindow*.cs/xaml`（6 文件 2,554L）、10 个业务页 `Pages/*`、复用控件 `Controls/*`（4 文件 246L）、主题 `Themes/StudioTokens.xaml`（938L）、壳层契约 `StudioShellContracts.cs`（81L）、设置/迁移/备份/字体 `Settings/*`（14 文件，含 `ConfigBackupService.cs` 722L、`ConfigHomeMigration.cs` 173L、`UiFontCatalog.cs` 351L、`UiFontRuntime.cs` 135L）、`Pages/MediaToolStatus.cs`（124L）；**越界滞留** `Ingest/*` 6 个纯服务文件（2,185L） |
| `winui/src/MediaTools.Services` | `net10.0` / `Library` | 76（76 `.cs`） | 20,384 | 跨平台/纯 .NET 业务引擎：`Sorter`（16 文件 5,557L）、`Lut`（16 文件 5,244L，含 D3D11/GPU 与高精度重采样）、`Resolve`（9 文件 2,949L）、`AssetParser`（7 文件 2,647L）、`PhotoLayout`（11 文件 1,416L）、`Updates`（5 `.cs` 662L + `Install-Update.ps1` 105L，其中 `GitHubReleaseSource.cs` 281L 走 Atom + `expanded_assets` + 系统代理）、`Watermark`（4 文件 423L）、`Orientation`（2 文件 312L）、`Gpu`（2 文件 304L）、`Ingest`（3 辅助文件 224L）、`MediaDependencies.cs`（646L） |
| `winui/src/MediaTools.Windows` | `net10.0-windows10.0.26100.0` / `Library` | 11（11 `.cs`） | 3,672 | Windows 专属能力：老板键原生封装与协议（`BossKey*.cs` 6 文件 3,081L）、`PhotoLayout`（2 文件 332L：`WicPhotoLayoutExporter.cs`、`ExplorerFileLauncher.cs`）、`Watermark`（3 文件 259L） |
| `winui/src/MediaTools.Shared` | `net10.0` / `Library` | 6（6 `.cs`） | 1,610 | 底层基础设施：`AppPaths.cs`（默认 `%APPDATA%\MediaTools`、回退与测试隔离）、`FaultBoundary.cs`（两文件合计 637L）、`Logging/AppLog.cs`（306L）、`Platform/*`（2 文件 454L）、`Settings/AppSettings.cs`（213L） |
| `winui/src/MediaTools.BossKeyAgent` | `net10.0-windows10.0.26100.0` / `WinExe` | 2（2 `.cs`） | 245 | 独立提权老板键守护小进程：`Program.cs`、`BossKeyAgentLoop.cs`；由 `MediaTools.WinUI.csproj:85–109` 编后拷入 `bosskey-agent\` 或 Lite 根目录 |
| `installer/`（独立工具） | 单文件安装/卸载器 | 3（3 `.cs`） | 3,399 | `SetupProgram.cs`（1,902L，含运行中确认退出与 `Local\MediaTools.ExitForInstall.<hash>` 事件通信）、`InstallManifest.cs`（960L）、`UninstallProgram.cs`（537L） |

> 五个 `winui/src/` 生产工程合计 **194 文件，58,028 行**（不含 `bin/`、`obj/`、`installer/` 与测试工程）。

---

## 2. 依赖方向矩阵与违规收口

### 2.1 工程间依赖矩阵（实测 `csproj` + 源码引用）
| 调用方 \ 被依赖方 | `Shared` | `Services` | `Windows` | `BossKeyAgent` | `WinUI` | 结论 |
|---|---|---|---|---|---|---|
| `MediaTools.Shared` | — | 无 | 无 | 无 | 无 | 干净底层 |
| `MediaTools.Services` | `ProjectRef` | — | 无 | 无 | **隐式字符串与资源反向依赖** | `Updates/UpdateInstaller.cs:44,65` 与 `Install-Update.ps1:29,99` 硬编码 `"MediaTools.WinUI.exe"`；`MediaTools.Services.csproj:20–21` 链接 `..\MediaTools.WinUI\Assets\Models\orientation.onnx` |
| `MediaTools.Windows` | `ProjectRef` | `ProjectRef` | — | 无 | 无 | 合法单向 |
| `MediaTools.BossKeyAgent` | 传递 | 传递 | `ProjectRef` | — | **隐式路径反向依赖** | `Program.cs:50` 硬编码 `"MediaTools.WinUI"` 诊断目录名 |
| `MediaTools.WinUI` | 传递 | `ProjectRef` | `ProjectRef` | `ProjectRef(RefOut=false)` | — | 编译无循环；壳层↔页面硬耦合已清，仅存 **Ingest 错层** |

### 2.2 违规核查状态（已修 / 未修）
- **已修（无须继续处置）**：
  1. `MainWindow.Commands.cs` 硬转具体业务页：原 6 处强转已全部改为 `IStudioShortcutGuard`（L48,90,109,148）与 `IStudioShellAction`（L219,223）；`MainWindow.Visuals.cs:58` 已改为 `IStudioRevealable`。
  2. 静态 `MainWindow.ActiveShell` 与 `!` 强解引用：全仓已清零（**0 处**），全部 10 页与 `MediaToolPrompt.cs:67`、`TestScreenshotCapture.cs:16` 统一走 `IStudioShellHost` / `StudioShell.Current`（`StudioShellContracts.cs:15–52`）。
  3. 页面绕过壳层直调 `Frame.Navigate` 与路由失步：全仓页面直调为 **0 处**（已改 `Shell?.NavigateTo(...)`，见 `IngestPage.xaml.cs:1286`、`LutSplitPage.xaml.cs:1596`；仅 `MainWindow.xaml.cs:229,370` 调用 `ContentFrame.Navigate`）。`StudioPages.Order` 已齐 10 页（`StudioTaskHub.cs:117`），`ContentFrame.CacheSize="12"`（`MainWindow.xaml:495`）。
  4. `IngestPage.xaml.cs` 违规 `new AccessibilitySettings()`：已清零（**0 处**）。
- **未修（保留现状与行号证据）**：
  1. **`WinUI/Ingest/` 跨层错放**：6 文件 **2,185L**（含 `CardIngestService.cs` 1,412L、`CardIngestService.Batch.cs` 89L、`IngestBatchProcessor.cs` 138L、`IngestFinalLocations.cs` 200L、`IngestTaskCoordinator.cs` 215L、`ProjectSuffixPath.cs` 131L）仍滞留 UI 工程，与 `Services/Ingest/`（3 文件 224L）割裂。
  2. **下层工程对 `WinUI` 隐式命名/资源反向依赖**：`Services/Updates/UpdateInstaller.cs:44,65`、`Services/Updates/Install-Update.ps1:29,99`、`BossKeyAgent/Program.cs:50` 硬编码主程序名/目录名；`MediaTools.Services.csproj:20–21` 跨工程链接 `orientation.onnx`。
  3. **壳层数字快捷键未齐 10 页**：`MainWindow.Commands.cs:99` 仅拦截 `VirtualKey.Number1..Number8`，第 9/10 页（`assetparser`/`photolayout`）无 `Alt+9/0` 映射（`MainWindow.xaml:544` 文案同步写为 `Alt + 1 ~ 8`）。

---

## 3. 耦合热点 Top 12、巨无霸页切分与 XAML 复用现状

### 3.1 耦合热点 Top 12
| # | 路径 | 规模 | 现状与主要职责 / 耦合点 | 风险 |
|---:|---|---:|---|---|
| 1 | `WinUI/Pages/LutSplitPage.{xaml,xaml.cs,Studio.cs,Gpu.cs}` | 4,007L | 全站最大单页：揉合 LUT 管线、目录库、MPV/FFmpeg 后端、GPU 渲染、空格快捷键与高精度重采样导出；`Studio.cs:433–438` 响应边距未走令牌 | **高** |
| 2 | `installer/{SetupProgram,InstallManifest,UninstallProgram}.cs` | 3,399L | 单文件安装/卸载事务、运行中确认退出与进程清理集中于 `SetupProgram.cs`（1,902L） | **中高** |
| 3 | `WinUI/Pages/AssetParserPage.{xaml,xaml.cs}` + `CardLayout` + `QueueCoordinator` | 2,734L | 协调器（503L）与宽高比布局（99L）已拆出；`.xaml.cs`（1,381L）仍承载下载、缩略图与历史抽屉交互 | **中高** |
| 4 | `WinUI/Pages/PhotoLayoutPage.{xaml,xaml.cs,Verify.cs}` + `SettingsSource` | 2,363L | `.xaml.cs`（1,712L）混写画布手势、磁吸排布、水印预览与导出 | **高** |
| 5 | `WinUI/Ingest/*`（6 文件） | 2,185L | 零 UI 引用纯领域拷贝/批处理/协调逻辑仍滞留 UI 工程，与 `Services/Ingest/*`（224L）割裂 | **高** |
| 6 | `WinUI/Pages/SettingsPage.{xaml,xaml.cs,Backup,Dependencies,Layout,Parser,Studio}` | 2,056L | 7 文件聚合 9 组设置（含外部工具下载、应用更新、单 JSON 配置备份 `Backup.cs` 242L、界面字体切换） | **中** |
| 7 | `WinUI/Pages/SorterPage.{xaml,xaml.cs,Support.cs}` | 1,985L | `.xaml.cs`（1,505L）聚合扫描、分类、撤销、Win2D 筛选与报告逻辑；`L162–170` 响应边距未走令牌 | **中高** |
| 8 | `WinUI/Pages/TimelinePage.*` + `Stage4*.cs`（8 文件） | 1,752L | 草稿发现、Win2D 绘制、波形读取与转码逻辑分布于 8 文件；`Studio.cs:301–305` 响应边距未走令牌 | **中** |
| 9 | `WinUI/Pages/IngestPage.{xaml,xaml.cs}` | 1,627L | `.xaml.cs`（1,326L）揉合盘符监听、速率采样与拷贝进度 UI；`L171–176` 响应边距未走令牌 | **中高** |
| 10 | `WinUI/Pages/BossKeyPage.{xaml,xaml.cs,Desktop.cs}` | 1,330L | 热键录制、微缩桌面自绘、多选弹窗与守护 IPC；页内 2 处主强调按钮冲突未修 | **中** |
| 11 | `WinUI/Pages/WatermarkPage.*`（5 文件 1,118L） / `HomePage.*`（2 文件 1,116L） | 2,234L | 水印页模块较清晰；首页聚合问候、缺失工具检测、Bento 插画与封面柔光铺底 | **低中** |
| 12 | `Services/Updates/UpdateInstaller.cs:44,65` + `Install-Update.ps1:29,99` + `BossKeyAgent/Program.cs:50` + `MediaTools.Services.csproj:20–21` | — | 下层工程硬编码主程序名/诊断目录名并跨工程链接 `orientation.onnx` | **低中** |

### 3.2 巨无霸页职责切分原则（延续 `StudioTaskHub` / `IngestTaskCoordinator` / `AssetParserQueueCoordinator` 模式）
- **UI 壳（`.xaml` + `.xaml.cs` 目标 ≤ 600L）**：只负责控件事件绑定、视图状态映射、`StudioMotion` 调用与 `IStudioShellHost` 交互。
- **已拆出范例**：`AssetParserQueueCoordinator.cs`（503L）与 `AssetParserCardLayout.cs`（99L）已从 `AssetParserPage` 独立；`ConfigBackupService.cs`（722L）与 `ConfigHomeMigration.cs`（173L）已独立于 `Settings/`。
- **待切分重点**：
  - `LutSplitPage`（4,007L）→ `LutLibraryStore` 与 `LutPreviewScheduler`。
  - `PhotoLayoutPage`（2,363L）→ `PhotoLayoutCanvasInteraction`。
  - `SorterPage`（1,985L）→ `SorterSessionController`。
  - `IngestPage`（1,627L）→ `WinUI/Ingest/*` 下沉 `MediaTools.Services/Ingest/`，页内抽 `IngestTelemetrySampler`。
  - `TimelinePage`（1,752L）→ `TimelineBoardRenderer`。

### 3.3 重复 XAML 复用现状
- **已收口 `StudioTokens.xaml` 公共 Style**：`StudioCardBorderStyle`、`StudioInsetFieldBorderStyle`、`StudioSectionLabelStyle`、`StudioCaptionTextStyle`、`StudioMonoPathStyle`、`StudioMetricCounterStyle`、`StudioBadgeBorderStyle`、`StudioIconButtonStyle`。
- **已抽轻量 UserControl（2 项）**：`Controls/StudioPageHeader.xaml`（9 页复用）、`Controls/StudioSegmentBar.xaml`（8 页复用）。
- **明确不抽空壳**：单页专属视觉（Home Bento 磁贴插画、BossKey 机械键帽、Lut 暗房卷帘、PhotoLayout 拼版画布）保持页内独立。

---

## 4. 脚本与打包兼容审计（6 份核心 `tools/` 脚本 + 2 份配套脚本）

| 脚本路径 | 路径 / 命名空间 / UIA 依赖点 | 现状与迁移注意事项 |
|---|---|---|
| `tools/check_studio.ps1` (34L) | `L22` 并行编译 `winui/MediaTools.WinUI.sln`（已去 `-m:1`）；`L27` 调 `winui/tools/verify_bosskey_ui_v2.py`；`L29` 跑 5 个自测 `.csproj` | 将 `WinUI/Ingest/*` 下沉 `Services` 时，须同步核对 5 个测试工程与 `scripts/selftest.ps1` 的引用 |
| `tools/verify_studio_ui.ps1` (571L) | `L71` 检 `MediaTools.WinUI.exe`；`L266` 断言标题 `'MediaTools'`；`L286` 校验顶栏折叠态 10 图标；`L323–332` 覆盖全部 10 页；`L509–531` 命令面板校验 10 页 | 标题、流按钮前缀与 10 页探针均已同步；**注意点**：`L218–219,320` 仍写读旧路径 `Local\MediaTools.WinUI\settings.json`，依赖启动时 `ConfigHomeMigration.Consolidate` 自动迁入测试根 `Roaming\MediaTools` |
| `tools/verify_watermark_ui.py` (382L) | `L19` 硬路径 `bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe`；`L179,213` 依赖 `Watermark*` AX ID 与中文状态词 | 重构 `WatermarkPage` 时必须保持 `Watermark*` 前缀与 `待处理/已完成/跳过/缺横版水印/缺竖版水印/失败` 精确匹配 |
| `tools/package_studio_clean.ps1` (339L) | `L53–55` 依赖 `winui/src/MediaTools.WinUI`；`L208,265–268` 硬检 `MediaTools.WinUI.pri` 与 `App.xbf`/`MainWindow.xbf`/`Pages\HomePage.xbf`/`Themes\StudioTokens.xbf`；`L251` 检 `bosskey-agent\MediaTools.BossKeyAgent.exe` | **严禁改名或移动** `StudioTokens.xaml`、`HomePage.xaml` 与 `BossKeyAgent` 输出路径 |
| `tools/package_studio_lite.ps1` (91L) | `L16–19,38–39` 依赖 `WinUI.csproj`、`Directory.Build.props`、`Services/Updates/Install-Update.ps1`；`L42` 硬检主程序、`BossKeyAgent.*`、`Pages/SettingsPage.xbf`；`L56` 校验文件版本 | 不得移动 `SettingsPage.xaml` 与 `Install-Update.ps1`；新增 `Controls/*.xaml` 须确保 `.xbf` 随包复制 |
| `tools/studio_publish_directory.ps1` (81L) | 纯 Win32 完整性级别创建与校验函数，无项目路径/命名空间耦合 | 零必改项，各打包脚本继续复用 |
| `tools/package_studio_installer.ps1` (190L) | `L65–125` 编译 Lite 载荷、拷入 `Install-Update.ps1`、补丁 `app.manifest` 版本并构建 `MediaTools.Uninstall.exe` | 涉及安装确认退出与版本一致性校验，改动 `installer/` 时必跑 |
| `scripts/selftest.ps1` (25L) | 分 `fast` / `full` 两档，汇集 `lut`/`layout`/`misc`/`shell` 共 16 个自测工程并按需传入夹具目录 | 改单个模块时先跑 `-Module`，交卷前按 `-Tier full` 全量回归（另有 `Batch1RestSelfTest` / `ParseLayoutSelfTest` 独立工程） |

---

## 5. 拆分阶段状态与后续顺序

| Phase | 现状 | 核心范围与遗留项 | 最小回归命令 |
|---|---|---|---|
| **Phase 1–3** | **已完成** | `StudioTokens.xaml` 8pt 双档令牌与暗房/分类色刷、`Controls/StudioPageHeader` 与 `StudioSegmentBar`、`IStudioShellHost`/`IStudioShortcutGuard`/`IStudioRevealable`/`IStudioShellAction` 解耦、`StudioPages.Order` 补齐 10 页与 `CacheSize="12"`、消除 `ActiveShell` 与页面直调 `Frame.Navigate`、清违规 `AccessibilitySettings`、同步 `tools/verify_studio_ui.ps1` | —（已合入 `main`） |
| **Phase 4（推进中）** | **部分落地** | **已落地**：`AssetParserPage` 单列布局、`SplitView` 历史抽屉、`AssetParserQueueCoordinator`、`AssetParserCardLayout`。<br>**待按单推进**：① 小修收口：`BossKeyPage` 双主按钮、`MainWindow.Commands.cs:99` `Alt+9/0`、`LutSplitPage.xaml:662` `10.5px`、`SettingsPage` `MaxWidth=880` 与 5 页 `sidePad` 改读令牌；② `WinUI/Ingest/*`（2,185L）下沉 `Services/Ingest/`；③ 依次瘦身 `TimelinePage` → `SorterPage` → `IngestPage` → `PhotoLayoutPage` → `LutSplitPage`（每单严守单页 + 协调器）；④ 下层工程硬编码主程序名/资源路径参数化 | `pwsh -File scripts/selftest.ps1 -Tier full` + `pwsh -File tools/check_studio.ps1 -Step all` + 对应页面 3 视口浅/深主题截图验收 |
