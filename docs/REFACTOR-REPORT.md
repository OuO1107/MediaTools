# 素材工作台（MediaTools）重构评估报告

> 基准：以 **Rush** 作为本次重构的执行角色与验收标准（快速突击式审查 → 定位 → 整改 → 模块化）
> 范围：`src/` 全量源码（3 个工程 / 38 个 C# 与 XAML 文件 / 12,313 行，不含 `bin`、`obj`）
> 对比基线：`baseline/` 快照 + 当前 HEAD（`f6db349`）
> 生成时间：2026-10-15

## 关于「Rush」的说明

我在仓库内做了全量检索（`*.cs` / `*.xaml` / `*.md` / `*.ps1` / `*.py` / `*.json`、git 作者、`UI/` 下 8 份设计文档），**没有找到名为 Rush 的模块、文档、规范文件或协作者**。因此本报告按以下理解执行：

- **Rush = 本次重构的执行角色**（快速突击审查者 + 整改者），即「通读 → 定位 → 出方案 → 拆模块」的完整动作链；
- 报告中所有结论**只依据仓库内的实际代码与文档**，不引入外部规范；
- 如果你所指的 Rush 是某个具体工具、内部规范文件或同事，请告知，我按它的口径重跑这五个维度。

---

## 0. 执行摘要

| 指标 | 现状 | 说明 |
|---|---|---|
| 代码规模 | 12,313 行（C# 9,288 / XAML 3,025） | 相比 baseline 10,334 行增长 19% |
| 工程数 | 3（Core / Modules / App） | 依赖方向 `App → Modules → Core` 成立 |
| 最大单文件 | `Win32.cs` 1,172 行、`Controls.xaml` 1,226 行、`Layout.xaml` 1,194 行 | 已优于原 god file（3,698 / 2,212 / 1,820 行），但仍有明显热点 |
| **缺陷** | **22 项**（P0 级 3 项、P1 级 8 项、P2 级 11 项） | 详见维度二 |
| **死代码** | **约 761 行**（占 Modules 的 16.3%） | 已用全仓引用计数逐条验证 |
| **性能优化点** | **19 项** | 3 项收益显著（启动阻塞、窗口枚举、ffprobe 进程） |
| 冗余 `using` | 237 行（BossKey 9 个文件各带 29–30 行复制块） | 拆分 god file 时头部被整块复制 |
| 未被引用的设计令牌 | **21 个**（含 `Lift.*` 全套、`Padding.Page`、`Size.NavWidth` 等） | 「单一来源」只对 XAML 生效，C# 侧绕开令牌 |
| 未被引用的样式 | 22 个（`Card`/`NavItem`/`Row`/`LogView`/`HotkeyKey*` …） | 与 C# 影子实现构成「两套真相」 |
| 自动化测试 | **0** | 纯逻辑可测点已识别出 30+ 处 |
| 构建状态 | ✅ 0 错误 0 警告，主题 Key 校验通过（Light/Dark 各 72 Key） | `build.ps1` 全链路可用 |

**一句话结论**：这个项目在「主题层单轨化」上已经做得相当扎实（唯一来源、Key 校验脚本、BAML 实测对比都到位），**当前最大的风险不在功能，而在三处**：① 一批「服务层做完了、UI 层没接上」的半成品（取消、Review 统计、工具状态文字），② 约 761 行长得像活代码的死代码，③ 注释与实现大面积脱节——这三样都会让下一个维护者做出错误判断。

---

# 维度一 · 整体结构、模块职责与依赖关系

## 1.1 分层与职责

```
MediaTools.App        （表现层）  App / AppContext / MainWindow / ThemeLoader / Themes/*.xaml / Views/*.cs
      ↓ 引用
MediaTools.Modules    （业务层）  Sorter / Resolve / BossKey
      ↓ 引用
MediaTools.Core       （基础层）  AppPaths / AppLog / Platform / Settings / Shell / Theme
```

| 程序集 | 文件数 | 行数 | 职责 | 对外暴露 |
|---|---|---|---|---|
| `MediaTools.Core` | 10 | 1,590 | 路径、日志、进程、工具探测、设置持久化、自启、窗口几何、主题读写 | `AppPaths`、`AppLog`、`ExternalProcessRunner`、`ToolLocator`、`SettingsStore`、`StartupService`、`WindowStateService`、`ThemeManager`、`Fluent` |
| `MediaTools.Modules` | 14 | 4,670 | 三个业务域：素材整理、剪映→达芬奇、老板键 | `SorterService`、`DraftDiscoveryService`、`ResolveConversionService`、`BossKeyService` |
| `MediaTools.App` | 14 | 6,053 | 入口生命周期、主壳、主题挂载、四个页面、6 个资源字典 | 可执行文件 |

### 依赖方向（已在 csproj 中核验，方向正确）

```
MediaTools.App.csproj  ──ProjectReference──▶ MediaTools.Core
                       ──ProjectReference──▶ MediaTools.Modules
MediaTools.Modules.csproj ──ProjectReference──▶ MediaTools.Core
MediaTools.Core.csproj    （无 ProjectReference，叶子节点）
```

✅ **好的部分**：模块之间零依赖（Sorter / Resolve / BossKey 互不引用）；模块不反向引用 App；`Core` 不依赖 `Modules`（老板键状态通过 `AppSettings.BossKeyRaw` 字符串挂载，是刻意的解耦设计，注释也写明了原因）。

## 1.2 模块职责明细

### `MediaTools.Core`（10 文件 / 1,590 行）

| 文件 | 行 | 职责 | 问题 |
|---|---|---|---|
| `AppPaths.cs` | 90 | `%APPDATA%\MediaTools` 统一配置目录、脚本查找 | 每次访问 `LogFolder` 都 `CreateDirectory` |
| `Logging/AppLog.cs` | 96 | 全应用唯一日志出口 | 7 个重载中 5 个把模块名硬编码为 `"BossKey"` |
| `Platform/ExternalProcessRunner.cs` | 194 | 统一拉起外部进程（UTF-8 / 超时 / 取消） | `KillTree` 名不符实；超时路径二次抛异常 |
| `Platform/ToolLocator.cs` | 163 | Python / ffprobe / ffmpeg 三级回退探测 | `AllDirectories` 递归 + 无缓存 + 同步版本探测 |
| `Settings/AppSettings.cs` | 202 | 统一设置契约（8 个 `[DataContract]` 类） | 单文件承载 8 个类型，职责混合 |
| `Settings/SettingsStore.cs` | 139 | tmp→bak→覆盖 写入、损坏隔离 | 非原子替换；隔离用 Copy 而非 Move |
| `Shell/StartupService.cs` | 138 | 自启（提权走计划任务） | 手写 `ProcessStartInfo` 重定向却不读取 |
| `Shell/WindowStateService.cs` | 69 | 窗口几何 + 多屏校验 | 依赖 WinForms `Screen` |
| **`Theme/ThemeManager.cs`** | 295 | 只「读」：系统深浅 / 强调色 / DWM 属性 | 位置合理（Core），但含 DWM P/Invoke |
| **`Theme/Fluent.cs`** | **588** | 轨 A 的「薄适配层」 | **实为 UI 控件工厂 + 样式 Key 常量表 + 布局组合器，三职责合一** |

### `MediaTools.Modules`（14 文件 / 4,670 行）

| 子域 | 文件 | 行 | 职责 |
|---|---|---|---|
| **Sorter** | `Sorter/SorterService.cs` | 616 | 扫描 + 快速模式整理 + 准确模式（Python）编排 + CSV 报告 |
| | `Sorter/SorterModels.cs` | 107 | `MediaCategory`（const string 冒充枚举）+ 6 个 DTO |
| **Resolve** | `Resolve/DraftDiscoveryService.cs` | 150 | 剪映草稿 BFS 扫描（深度 4）+ 子时间线名解析 |
| | `Resolve/ResolveConversionService.cs` | 178 | 调 Python 流水线生成达芬奇 XML |
| | `Resolve/ResolveModels.cs` | 64 | `DraftEntry` / `ProjectEntry` / 进度 / 结果 |
| **BossKey** | `BossKey/BossKeyService.cs` | 535 | 快捷键注册、绑定管理、隐藏/恢复编排 |
| | `BossKey/Interop/Win32.cs` | **1,172** | 窗口枚举/快照/匹配/规则 + 媒体暂停 + 显隐恢复 |
| | `BossKey/Models/SettingsModels.cs` | 375 | 持久化契约（`BossKeyState` / `WindowRecord` …） |
| | `BossKey/Models/WindowItems.cs` | 231 | 视图模型 —— **整文件死代码** |
| | `BossKey/Models/WindowModels.cs` | 87 | `WindowSnapshot` / `MediaPauseResult` |
| | `BossKey/Services/AudioSessionManager.cs` | 409 | WASAPI 会话静音（COM 互操作） |
| | `BossKey/Services/TrayIconManager.cs` | 374 | 跨进程托盘图标隐藏（读 Explorer 内存） |
| | `BossKey/Infrastructure/Diagnostics.cs` | 119 | `DiagnosticsHelper` + `HotkeyFormatter`（文件名与内容不符） |
| | `BossKey/Infrastructure/KeyboardHookManager.cs` | 253 | 低层键盘钩子 —— **整文件死代码** |

### `MediaTools.App`（14 文件 / 6,053 行）

| 文件 | 行 | 职责 |
|---|---|---|
| `App.cs` | 294 | 单实例、托盘、自启、主题挂载顺序、全局异常、老板键重绑定时器 |
| `MainWindow.cs` | 440 | 248px 导航 + 内容区 + WndProc（WM_HOTKEY / WM_DPICHANGED）+ Toast 层 |
| `ThemeLoader.cs` | 270 | 挂载 5 个字典、切主题、重算强调色令牌 |
| `AppContext.cs` | 39 | 服务定位器（4 个服务 + 设置 + 3 个工具状态 + 3 个委托） |
| `Views/SorterView.cs` | 483 | 素材整理页（C# 手搓视觉树） |
| `Views/BossKeyView.cs` | 518 | 老板键页（含 120 行选窗对话框 + 70 行快捷键录制） |
| `Views/SettingsView.cs` | 328 | 设置页 |
| `Views/ResolveView.cs` | 272 | 时间线转换页 |
| `Themes/*.xaml` | 3,025 | Tokens 208 / Light 175 / Dark 159 / Icons 63 / Controls 1,226 / Layout 1,194 |

## 1.3 结构问题（按严重度）

### S1 · `Core` 名义上是基础层，实际是「UI 基础层」🔴

`MediaTools.Core` 引用了 `Microsoft.WindowsDesktop.App.WPF` **和** `WindowsForms`（`Core.csproj`），并包含：

- `Theme/Fluent.cs`（588 行）：纯 WPF 控件构造 + `Application.Current.Resources` 查找；
- `Theme/ThemeManager.cs`：`DwmSetWindowAttribute` P/Invoke；
- `Shell/WindowStateService.cs`：`System.Windows.Forms.Screen.AllScreens`。

**影响**：任何想复用 `Core` 的场景（单元测试、CLI、未来拆分）都必须拉起整个 WPF/WinForms 运行时；`Core` 的测试将变成 UI 测试。

**整改**：新建 `MediaTools.UI` 工程承接 `Fluent`、`ThemeLoader`、`Themes/*.xaml`、`WindowStateService`；`Core` 只留 `AppPaths` / `AppLog` / `Platform` / `Settings` / `StartupService` + `ThemeManager` 的「状态解析」部分（把 DWM 调用抽到 `MediaTools.UI/DwmWindowChrome.cs`）。

### S2 · `Fluent` 是 588 行的静态上帝类 🟠

| 职责 | 内容 | 行数 |
|---|---|---|
| 样式 Key 常量表 | 60+ 个 `public const string` | 44–117 |
| 资源查找 | `LookupStyle` / `LookupDataTemplate` / `LookupResource` | 118–172 |
| 文本构件工厂 | `Text` / `Title` / `CardTitle` / `Caption` / `Hint` / `Mono` / `PageDesc` | 174–235 |
| 容器构件工厂 | `Card` / `Stat` / `Row` / `InfoBar` / `Pill` / `KeyCap` / `Spacer` / `NavBadge` / `Toast` | 237–504 |
| 图标 | `Icon` | 506–532 |
| 便捷套用 | `Style` / `StyleGridView` | 544–569 |

**影响**：任何一个 View 改动都可能碰到这个文件；它同时被 `Core` 内部和 4 个 View 依赖，是最热的冲突点。

**整改**：拆成 `StyleKeys`（常量）+ `FluentText` / `FluentCard` / `FluentButton` / `FluentIcon` / `FluentPill` / `FluentInfoBar` / `FluentToast`，每个 < 100 行。

### S3 · View 通过静态单例反向依赖主窗口 🟠

```
Views/SorterView.cs:410    MainWindow.Instance.ShowToast(...)
Views/SorterView.cs:455    MainWindow.Instance.ShowToast(...)
Views/BossKeyView.cs:64    MainWindow.Instance.Navigate("settings")   ← 实际在 ResolveView
Views/BossKeyView.cs:182   MainWindow.Instance.PreviewKeyDown += OnCaptureKey
Views/BossKeyView.cs:183   MainWindow.Instance.Focus()
Views/BossKeyView.cs:219   MainWindow.Instance.WindowHandle
Views/BossKeyView.cs:281   picker.Owner = MainWindow.Instance
Views/ResolveView.cs:64    MainWindow.Instance.Navigate("settings")
```

**影响**：View 无法脱离 `MainWindow` 独立实例化 → 无法做设计时预览、无法写 View 层测试；`AppContext` 本来就是为了打破这种耦合而存在的，现在被 `MainWindow.Instance` 绕过了。

**整改**：把「显示 Toast」「切页」「取窗口句柄」「请求键盘捕获」抽象成接口放进 `AppContext`（如 `INotificationHost` / `INavigationHost` / `IHotkeyCaptureHost`），View 只依赖接口。

### S4 · 四个页面全部 eager 构造 🔴（性能与结构双问题）

`MainWindow` 构造函数第 172–175 行一次性 `new` 出全部 4 个 View，每个 View 都在构造函数里手搓整棵视觉树（含 1 个 `ListView` + 1 个 `TextBox` 日志区 + 若干 `Card`）：

```csharp
_pages["sorter"]   = new SorterView(context);     // 483 行构造逻辑
_pages["resolve"]  = new ResolveView(context);    // 272 行
_pages["bosskey"]  = new BossKeyView(context);    // 518 行
_pages["settings"] = new SettingsView(context);   // 328 行
```

叠加 `MainWindow.Navigate()` 每次都 `_contentHost.Child = _pages[page]`（卸载再挂载整棵树），导致：
- 启动时要构建 4 个页面的全部控件（用户只看得到第一个）；
- 切页时整棵视觉树重建 + 布局重算，可见抖动。

**整改**：`Lazy<UIElement>` 首次访问时才构造；切页改为「4 个页面都 Add 一次 + 切换 `Visibility`」，或直接用 `TabControl`。

### S5 · 热键 ID 与消息常量归属混乱 🟡

```csharp
MainWindow.cs:310   const int WM_HOTKEY = 0x0312;                                    // 重复定义
MainWindow.cs:311   const int WM_DPICHANGED = 0x02E0;
MainWindow.cs:313   ... == MediaTools.Modules.BossKey.BossKeyService.HotkeyId        // 全限定名穿透
Modules/BossKey/Interop/Win32.cs:37   public const int WM_HOTKEY = 0x0312;           // 第三处
```

**整改**：`WM_*` 统一进 `Win32`（或新建 `ShellMessages`）；`HotkeyId` 提到 `Core.Shell` 或由 `App` 注入。

### S6 · `Resolve` / `Sorter` 子域平铺，`BossKey` 有分层 🟡

`BossKey` 有 `Interop/ Models/ Services/ Infrastructure/` 四个子目录（好）；`Sorter`（2 文件）和 `Resolve`（3 文件）直接平铺。不致命，但与 BossKey 的组织方式不一致，后续 Sorter 拆分会重复一次「先平铺后拆分」。

---

# 维度二 · 缺陷清单（22 项）

> 排序规则：P0 = 崩溃 / 数据污染 / 功能完全不可用；P1 = 功能缺失或错误但可绕；P2 = 健壮性与一致性问题。
> 每项均给出**问题现象 → 根本原因 → 修复方案 → 代码定位**。

## P0 级

### B01 · 设置页「外部工具」状态文字永不显示（幽灵控件）

- **现象**：设置页「外部工具」三行右侧应显示「已就绪 / 缺失 · 缺了会降级」，实际永远看不到。而 `RefreshToolStatus()` / `SetToolStatus()` 在勤快地给它写文字、写 Foreground —— 改了、也没报错、就是不显示。
- **根本原因**：`BuildToolRow` 里对 `statusText` 只调了 `Grid.SetColumn(statusText, 1)`，**从未执行 `grid.Children.Add(statusText)`**。该 `TextBlock` 从未进入视觉树。代码上方的注释明确写着「挂在 pill 旁边做颜色之外的第二重提示」——意图与实现不符。附带问题：`pill` 与 `statusText` 都被放在 `Grid.SetColumn(..., 1)`，即使补上 `Add` 也会重叠。
- **修复方案**：
  1. 补 `grid.Children.Add(statusText)`；
  2. 重新分配列：`0 = 文本块（Star）`、`1 = pill（Auto）`、`2 = statusText（Auto）`、`3 = 指定按钮（Auto）`；
  3. 加一条「所有创建的 UIElement 必须有 Add 调用」的自查（或改用 XAML，见维度五）。
- **定位**：`src/MediaTools.App/Views/SettingsView.cs:223-281`（缺 `Add` 在 265-270 行附近）

### B02 · 非法的自定义强调色导致**启动即崩**

- **现象**：`%APPDATA%\MediaTools\settings.json` 中 `CustomAccentColor` 是任意非空非法值（`"red"`、`"#12"`、`"0067C0 "` 带空格等）时，程序在 UAC 之后直接闪退，无窗口、无日志提示。
- **根本原因**：`SettingsView` 在 `MainWindow` 构造函数里被创建（`MainWindow.cs:175`），`BuildSwatch` 用 `ThemeManager.FromHex(hex)` 构造色块，而 `FromHex` 解析失败会 `throw new FormatException`（`ThemeManager.cs:241-249`）。异常在 `App.OnStartup` 中抛出，而 `DispatcherUnhandledException` 是在 `MainWindow` 创建**之后**才订阅的（`App.cs:147` vs `App.cs:108`），所以异常逃逸 → 进程终止。同一个类里已经有容错的 `TryParseHex`，这里却没有用；而 `settings.json` 在设计上就是「人手可编辑、容错要宽一些」（`ThemeManager.cs:158-162` 的注释亲口这么说）。
- **修复方案**：
  1. `BuildSwatch` 改用 `ThemeManager.TryParseHex`，失败时回落到默认强调色并写 `WARN` 日志；
  2. `ThemeManager.FromHex` 降级为 `TryFromHex(hex, out brush)`，或在内部改调 `TryParseHex` 后回落而非抛；
  3. 把 `DispatcherUnhandledException` 订阅**提前到 `MainWindow` 创建之前**，保证任何启动期异常都能被兜住并写日志。
- **定位**：`Views/SettingsView.cs:78-82, 172-191`；`Core/Theme/ThemeManager.cs:241-249`；`App.cs:108, 147`

### B03 · `ResolveView` 重复扫描导致标题累积污染

- **现象**：时间线转换页每点一次「重新扫描」，子时间线标题就多一个 `"  └ "` 前缀。扫 5 次变成 `"  └   └   └   └   └ 片段1"`，列表越扫越难看。
- **根本原因**：`OnRescan` 在渲染时**原地修改了领域对象**：

  ```csharp
  // Views/ResolveView.cs:197
  if (draft.IsSubTimeline) draft.Title = "  └ " + draft.Title;
  ```

  而 `_projects` 在多次扫描间复用同一批 `DraftEntry` 实例（`DraftDiscoveryService.Scan` 每次新建 `ProjectEntry`，但同一次 `_projects` 引用被反复遍历）。这是典型的「展示逻辑污染数据模型」。
- **修复方案**：把展示拼接从数据上摘掉 —— 在 `DraftEntry` 加只读计算属性 `DisplayTitle => IsSubTimeline ? "  └ " + Title : Title`，`ListView.DisplayMemberPath = "DisplayTitle"`；或在 View 层引入 `DraftRow` 视图模型。
- **定位**：`Views/ResolveView.cs:193-201`；`Modules/Resolve/ResolveModels.cs:6-24`

## P1 级

### B04 · 「需人工确认」统计恒为 0

- **现象**：素材整理页统计条第二格永远显示 0，即使扫描结果里确实存在需要人工确认的文件。
- **根本原因**：`ScanSummary.ReviewCount` 只有**声明**（`SorterModels.cs:61`）与**读取**（`SorterView.cs:402`），全代码库**没有任何赋值点**。`SorterService.Scan` 只累加 `VideoCount` / `ImageCount` 与四个方向计数；`GroupSummary.Review`（`SorterModels.cs:41`）同样从未自增。`RunNative` 里确实在累加 `result.Review`，但那是**执行阶段**的结果，不回填 `ScanSummary`。
- **修复方案**：在 `Scan` 的 `Parallel.For` 里对「探测失败 / 宽高为 0 / 分类为 Unknown」的文件同步累加 `group.Review`，最后 `summary.ReviewCount = map.Values.Sum(g => g.Review)`。
- **定位**：`Modules/Sorter/SorterService.cs:44-112`；`Modules/Sorter/SorterModels.cs:41,61`

### B05 · 「扫描」与「预览」是两个完全相同的按钮

- **现象**：素材整理页页头三个按钮中，「扫描」和「预览」行为完全一致。
- **根本原因**：`OnScan` 的实现体只有一行转发：`private void OnScan(object sender, RoutedEventArgs e) { OnPreview(sender, e); }`（`SorterView.cs:375-378`）。
- **修复方案**：二选一，并让两者语义分离 —— 按 DESIGN-SPEC §3.1（「主按钮只给开始整理，扫描/预览为次要按钮」）：
  - 「扫描」= 只读枚举 + 分组统计（不写任何文件）；
  - 「预览」= dry-run，输出 CSV 预览但不复制文件；
  - 或直接删掉一个按钮，减少误点。
- **定位**：`Views/SorterView.cs:65-73, 375-378, 380-413`

### B06 · 后台任务抛异常 → 界面永久卡死

- **现象**：一旦扫描 / 整理 / 转换过程中抛出未捕获异常，按钮永久灰掉、进度条停在原地、日志无任何提示，只能重启进程。
- **根本原因**：`Task.Factory.StartNew` 的委托体里**没有 try/catch/finally**，`SetBusy(false)` / `_scanButton.IsEnabled = true` / `_busy = false` 只在成功回调里执行。而这条链路上有多处会抛：`new DirectoryInfo(root).Name`（`SorterService.cs:366`，目录被删/无权限时抛）、`Parallel.For` 的 `AggregateException`、`Directory.CreateDirectory`、`File.Copy` 之外的 IO 异常、`AppPaths.FindScript` 路径拼接等。更隐蔽的是 `Task.Factory.StartNew` 的未观察异常不会冒泡到 `DispatcherUnhandledException`，所以连日志都不会有。
- **修复方案**：
  1. 把整个后台委托包进 `try { … } catch (Exception ex) { AppLog.Error(module, msg, ex); } finally { Dispatcher.BeginInvoke(恢复 UI) }`；
  2. 更好的做法是改用 `async Task` + `try/finally`，并把「恢复 UI」收敛到一个方法（`EndBusy(message)`）；
  3. 加 `TaskScheduler.UnobservedTaskException` 兜底日志。
- **定位**：`Views/SorterView.cs:395-412, 429-457`；`Views/ResolveView.cs:186-208, 224-256`

### B07 · 取消功能整条链路不可达（半成品）

- **现象**：服务层写好了完整的取消机制，但界面上**没有取消按钮**，用户无法取消任何长任务。
- **根本原因**：`_cancelRequested` 在两个 View 里**只有 `= false` 赋值，从未被置 `true`**（已全仓验证）：

  ```
  SorterView.cs:35    private bool _cancelRequested;      // 声明
  SorterView.cs:391   _cancelRequested = false;           // 复位
  SorterView.cs:445   delegate { return _cancelRequested; }  // 读取
  ResolveView.cs:28 / 221 / 240                           // 同上
  ```

  而服务层的取消逻辑是完整的：`SorterService.cs:288-297`（轮询 + `process.Kill()` + 返回「已取消。」）、`ResolveConversionService.cs:97-106`。**功能做了一半**——服务层完成、UI 层缺失。
- **修复方案**：主按钮旁加「取消」按钮（`_busy == true` 时可见），点击时置 `_cancelRequested = true`；同时把「关闭窗口 / 切页」也接到取消；若产品决定不做取消，则**删除整条链路**（约 30 行），不要留半成品。
- **定位**：`Views/SorterView.cs:35,391,445`；`Views/ResolveView.cs:28,221,240`；`Modules/Sorter/SorterService.cs:288-297`

### B08 · 快捷键录制中切页 → 主窗口永久吞掉所有按键

- **现象**：在老板键页点「录制快捷键」后，如果不按 Esc 而是直接点侧栏切到别的页面，此后**所有按键在主窗口层被吞掉**——包括 Enter 确认、Tab 导航、按钮空格键。
- **根本原因**：`OnRecord` 在开始录制时把 `OnCaptureKey` 挂到 `MainWindow.Instance.PreviewKeyDown`，而 `OnCaptureKey` 第一行就是 `e.Handled = true;`。解除订阅只发生在 `OnRecord` 被再次调用时，而切页不会调用它 —— `BossKeyView` 没有 `Unloaded` / `IsVisibleChanged` 处理。于是 handler 一直挂着，把所有按键标记为已处理。
- **修复方案**：
  1. `BossKeyView` 订阅 `Unloaded`（或 `IsVisibleChanged`）时强制 `StopRecording()`；
  2. 把「录制中」的状态改为挂在 `MainWindow` 层由它统一管理生命周期（谁订阅谁负责解除）；
  3. 更稳妥：不用 `PreviewKeyDown`，改用 `Keyboard.AddPreviewKeyDownHandler` + 显式 `RemovePreviewKeyDownHandler`，并在 `finally` 里保证成对。
- **定位**：`Views/BossKeyView.cs:175-223`

### B09 · 外部工具探测阻塞 UI 线程，最坏 +16 秒

- **现象**：装了 Python 但 `python --version` 因某种原因挂起时，点图标后长时间不出窗口（最坏 `8s × 2`）。用户会以为程序没启动。
- **根本原因**：`App.OnStartup` 第 71 行同步调用 `RefreshTools()`，而 `ToolLocator.LocatePython` / `LocateFfprobe` 各自会执行 `QueryVersion(...)` → `ExternalProcessRunner.Run(exe, "--version", null, 8000)` —— **在 UI 线程上同步等待最长 8 秒**，两个工具共 16 秒。此外 `FindPythonInstall` 还会做 `SearchOption.AllDirectories` 全递归（见 B16）。
- **修复方案**：
  1. 启动时只做「文件存在性」探测（`File.Exists`，微秒级），把版本号探测推到后台线程，完成后通过事件刷新设置页；
  2. `QueryVersion` 超时从 8000ms 降到 300–500ms（`--version` 正常在 50ms 内返回）；
  3. 结果做进程内缓存，`RefreshTools` 加 `async`。
- **定位**：`App.cs:71, 188-195`；`Core/Platform/ToolLocator.cs:39,47,147-161`

### B10 · `WindowRecord.Clone()` 不是真克隆（静默丢字段）

- **现象**：克隆出来的记录 `LastMatchedLocal` 与 `RuleMissCount` 为默认值（`null` / `0`）。
- **根本原因**：`Clone()` 手写了 17 个成员的逐项拷贝，**漏掉了后加的 2 个**：

  ```csharp
  // Models/SettingsModels.cs:262-285 —— 拷贝了 Hwnd…HiddenAudioSessions，独缺：
  //   LastMatchedLocal
  //   RuleMissCount
  ```

  `BossKeyService.HideBoundWindows` 用 `record.Clone()` 生成 `_state.LastHiddenWindows`（`BossKeyService.cs:391`），所以隐藏期间这条记录的「上次匹配时间」信息被抹掉。
- **修复方案**：让 `Clone()` 走既有序列化契约（`SettingsStore.ToJson` / `FromJson`）—— 同款 `DataContractJsonSerializer`，新增字段天然不会漏；或补齐字段并加注释「新增 `[DataMember]` 必须同步 `Clone()`」；或在 `WindowRecord` 上实现 `ICloneable` 并加单测断言「字段数 == 拷贝数」。
- **定位**：`Modules/BossKey/Models/SettingsModels.cs:262-321`；调用点 `BossKeyService.cs:391`

### B11 · 静音恢复的粒度错配 —— 会把原本没静音的会话静音掉

- **现象**：若某进程同时有多个音频会话（例如一个播放、一个提示音），且隐藏前只有部分会话是静音状态，恢复后**该进程所有会话都被设为静音**。
- **根本原因**：`MuteProcess` 按**会话**粒度记录（每个 session 一条 `AudioMuteRecord`，`AudioSessionManager.cs:42-65`），但 `RestoreMute` 按**进程**粒度去重并取「任一为真」：

  ```csharp
  // AudioSessionManager.cs:93-111
  HashSet<int> restored = new HashSet<int>();            // 按 ProcessId 去重
  bool targetMute = records.Where(x => x.ProcessId == record.ProcessId).Any(x => x.WasMuted);
  WithProcessVolumes(record.ProcessId, …SetMute(targetMute)…);   // 应用到该进程所有会话
  ```

  信息在「会话 → 进程」的聚合过程中丢失。
- **修复方案**：恢复时按 `(ProcessId, SessionIdentifier)` 定位到具体会话再 `SetMute`；或至少在聚合时用「全部会话原本都静音」才设静音（保守策略）。
- **定位**：`Modules/BossKey/Services/AudioSessionManager.cs:42-65, 86-111`

## P2 级

### B12 · 大段死代码（约 761 行，占 Modules 的 16.3%）

全部经全仓引用计数验证（引用数 = 声明本身）：

| 文件 | 死代码 | 行数 | 验证 |
|---|---|---|---|
| `BossKey/Models/WindowItems.cs` | `WindowItem`、`HotkeyWindowTarget`、`BoundWindowItem`（含 `ResolveIfNeeded`、`RefreshStatus`、`MainWindowShorten`） | **231（整文件）** | 各 0 引用 |
| `BossKey/Infrastructure/KeyboardHookManager.cs` | 整个类 + 8 个 P/Invoke | **253（整文件）** | 0 引用 |
| `BossKey/Interop/Win32.cs` | `GetWindowsForProcessFast`、`GetWindowsForProcess`、`IsSameWindowInstance`、`IsLikelyUserFacingWindow`、`IsSafeSessionRestoreWindow`、`SendMediaPlayPauseToWindowTree`、`SendMediaPlayPauseKey` | ~150 | 各 0 引用 |
| `BossKey/Services/TrayIconManager.cs` | `RestoreIcons`、`GetTrayToolbarCount` | ~60 | 各 0 引用 |
| `BossKey/Services/AudioSessionManager.cs` | `HasActiveAudio` | ~20 | 0 引用 |
| `BossKey/Models/SettingsModels.cs` | `BossKeyState.EnsureDefaults()`（含 `SettingsVersion` 2/3/4/5 四段迁移逻辑） | ~35 | 0 外部调用 |
| `App/ThemeLoader.cs` | `Frozen<T>()` 私有方法、`IndexIcons` 常量 | 8 | 0 引用 |
| `App/MainWindow.cs` | `_dpiScaleX` / `_dpiScaleY`（只写不读） | 4 | 0 读取 |

**特别提醒**：`BossKeyState.EnsureDefaults()` 长得像「配置迁移入口」，**实际从未被调用**。`SettingsStore.Load` 走的是 `AppSettings.EnsureDefaults()`，老板键那套 `SettingsVersion` 迁移是**假的**——将来真要迁移配置时，会以为这里已经处理好了。

**修复方案**：直接删除；若某项能力需要保留（如 `RestoreIcons` 配合 `HideTray` 开关），先接线再保留；`KeyboardHookManager` 与 `WindowItems.cs` 建议整体删除（当前用的是 `RegisterHotKey` + WM_HOTKEY，不是低层钩子）。

### B13 · `ExternalProcessRunner.KillTree` 名不符实 + 超时路径二次抛异常

- **现象**：注释声称「停止时只 Kill 主进程（孙子进程会残留），这里统一 UTF-8、超时与取消」，但实现就是 `process.Kill()`，**没有杀进程树**；超时时 `result.ExitCode` 读到的是 `-1`，与「启动失败」共用同一语义，调用方无法区分。
- **根本原因**：
  1. `KillTree` 只调 `process.Kill()`（`ExternalProcessRunner.cs:116-127`），.NET 5+ 已有 `Kill(bool entireProcessTree)` 未使用；
  2. `KillTree` 后 `process.WaitForExit(3000)` 若仍返回 false，紧接着 `result.ExitCode = process.ExitCode;` 会抛 `InvalidOperationException`，被外层 catch 转成 `result.Stderr = ex.Message` —— 于是「超时」被呈现为「启动进程失败」。
- **修复方案**：`KillTree` 改为 `process.Kill(entireProcessTree: true)`（带 try/fallback 到 `Kill()`）；超时后若仍未退出，不读 `ExitCode`，直接返回 `TimedOut = true` 并写明 stderr；`ProcessResult` 增加 `FailureReason` 枚举区分「启动失败 / 超时 / 非零退出」。
- **定位**：`Core/Platform/ExternalProcessRunner.cs:53-66, 116-127`

### B14 · `SettingsStore.Save` 非原子替换 + 残留 tmp 不清理

- **现象**：极端情况下（`File.Copy` 覆盖途中崩溃 / 断电）`settings.json` 被截断为半截内容；且失败后 `settings.json.tmp` 会残留。
- **根本原因**：`File.Copy(path, bak, true)` → `File.Copy(tmp, path, true)` 是**两步非原子**操作，且没有 `finally` 清理 tmp。
- **修复方案**：改用 `File.Replace(tmp, path, bak, ignoreMetadataErrors: true)`（Windows 上单次原子替换，失败再回落 Copy）；`finally` 里删除残留 tmp；启动时清理历史 `*.tmp`。
- **定位**：`Core/Settings/SettingsStore.cs:41-64`

### B15 · 设置损坏后无限堆积隔离文件（且原文件没被移走）

- **现象**：`settings.json` 一旦损坏，每次启动都会新生成一份 `settings.corrupt.yyyyMMddHHmmss.json`，目录越堆越多；而损坏的原文件仍在，下次启动继续走损坏分支。
- **根本原因**：`TryIsolateCorrupt` 用的是 `File.Copy(path, target, true)` 而**不是** `File.Move` —— 「隔离」没有真的把坏文件移走（`SettingsStore.cs:93-106`）。
- **修复方案**：改为 `File.Move(path, target)`；只保留最近 3 份隔离文件（`Directory.GetFiles("settings.corrupt.*.json").OrderByDescending(...).Skip(3).ForEach(File.Delete)`）。
- **定位**：`Core/Settings/SettingsStore.cs:32-37, 93-106`

### B16 · `ToolLocator.FindPythonInstall` 全递归 + 无缓存

- **现象**：设置页点「指定」选完 Python 后，界面可能卡 1–3 秒；某些机器上会**命中虚拟环境里的 python.exe**（不是用户想要的那个）。
- **根本原因**：`Directory.GetFiles(root, "python.exe", SearchOption.AllDirectories)` 在 `%LOCALAPPDATA%\Programs\Python` 下全递归（`ToolLocator.cs:137`），会扫进 `venv\Scripts`、`Lib\site-packages` 等目录；且每次 `RefreshTools` 都重跑，无缓存。
- **修复方案**：限定 `SearchOption.TopDirectoryOnly`，候选目录显式列出（`Python313\python.exe`、`Python313-64\python.exe`、`Python312\…`）；探测结果加进程内缓存 + `RefreshTools` 改为异步。
- **定位**：`Core/Platform/ToolLocator.cs:119-145`

### B17 · `StartupService.RunSchtasks` 重定向输出却不读取 + 超时读 ExitCode

- **现象**：理论上 schtasks 输出超过管道缓冲（~4KB）会死锁；超时（10s）后 `process.ExitCode` 抛异常，被 catch 吞掉，日志里只留下「创建计划任务失败」而无原因。
- **根本原因**：手写 `ProcessStartInfo` 设了 `RedirectStandardOutput/Error = true` 但**没有任何读取**（`StartupService.cs:124-135`）；`WaitForExit(10000)` 返回后无条件读 `ExitCode`。
- **修复方案**：直接改用既有的 `ExternalProcessRunner.Run(schtasks, args, null, 10000)`，它已经处理了 UTF-8、异步读取、超时与进程树；并在日志里带上 stdout/stderr。
- **定位**：`Core/Shell/StartupService.cs:122-136`

### B18 · 自启的 `elevated` 参数被硬编码为 `true`

- **现象**：当前 manifest 是 `requireAdministrator`，所以碰巧正确。一旦将来改为按需提权（或去掉 manifest 提权），自启会走错分支 —— 静默写计划任务而不是注册表（或反之），用户会看到「勾了自启但不生效」。
- **根本原因**：两处都把 `elevated` 写死：

  ```csharp
  App.cs:132            StartupService.Apply(settings.Startup.StartWithWindows, true);
  SettingsView.cs:96    MediaTools.Core.Shell.StartupService.Apply(…, true);
  ```

  而 `BossKeyService.IsElevated`（→ `DiagnosticsHelper.IsRunningElevated()`）已经能真实判断。
- **修复方案**：传 `_context.BossKey.IsElevated`（或把 `IsElevated` 上提到 `Core.Shell`，避免 App 依赖 Modules 的实现细节）。
- **定位**：`App.cs:132`；`Views/SettingsView.cs:96`

### B19 · `MediaCategory` 用 `const string` 冒充枚举

- **现象**：`MediaFile.Category` 是 `string`，`switch (file.Category)` 用字符串常量作 `case` 标签。拼错一个字符**编译期完全无感**（`case` 标签仍是合法字符串），运行期静默走 `default`。
- **根本原因**：`MediaCategory` 是 `static class` + 6 个 `const string`（`SorterModels.cs:7-29`），`BuildDestination` / `Scan` 都按字符串比较。
- **修复方案**：改为真正的 `enum MediaOrientation { Horizontal, Vertical, Square, Unknown, Image, Review }`；中文目录名映射移到 `SorterText.Suffix(MediaOrientation)`；`MediaFile.Category` 改枚举类型。
- **定位**：`Modules/Sorter/SorterModels.cs:6-29, 104`；`SorterService.cs:85-91, 501-528`

### B20 · 窗口匹配的权重与阈值散落三处

- **现象**：同一套「匹配」语义有三套阈值，调整时必然漏改。
- **根本原因**：

  ```
  ScoreWindowMatch 权重：ProcessPath 80 / ProcessName 45 / ClassName 25 / Title 20|10   （Win32.cs:844-884）
  FindBestWindowMatch          阈值 45                                                  （Win32.cs:789）
  FindBestWindowMatchByProcess 阈值 25，兜底 candidates[0]                              （Win32.cs:821）
  GetWindowsForRecord          阈值 25                                                  （Win32.cs:685）
  IsLikelySameWindow           阈值 45                                                  （Win32.cs:826）
  ```

- **修复方案**：抽 `WindowMatchPolicy`（`const int Weight*` + `const int ThresholdStrong/ThresholdWeak` + `Score()` / `IsSame()` / `IsCandidate()`），全部调用点引用它；补单测覆盖「MuMu 多 Qt 子窗口」「同名多进程」两个场景。
- **定位**：`Modules/BossKey/Interop/Win32.cs:685, 789, 821, 826, 844-884`

### B21 · `MainWindow` 重复定义窗口消息常量

- **现象**：`WM_HOTKEY = 0x0312` 在 `MainWindow.cs:310` 与 `Win32.cs:37` 各定义一次；`WndProc` 里用全限定名 `MediaTools.Modules.BossKey.BossKeyService.HotkeyId` 穿透到模块内部常量。
- **修复方案**：消息常量统一进 `Win32`；`HotkeyId` 提到 `Core.Shell.ShellMessages` 或由 `App` 构造时注入。
- **定位**：`App/MainWindow.cs:310-313`

### B22 · `WindowRecord` 的 XML 注释与实现**相反**

- **现象**：同一个类里两段注释互相矛盾 —— 类头断言「成员必须是属性，不能用字段（历史 bug）」，而 `ToString` 上方的注释又写「本类的成员是**公有字段**（带 `DataMember`，改属性会破坏已落盘的 JSON 兼容）」。实际实现是 auto 属性，**类头是对的**，`ToString` 那段是改造后忘记删除的残留。
- **影响**：维护者会据错误的那段做出「不能改属性」的错误决策。
- **修复方案**：删除 `ToString` 上方的过时注释；`Clone()` 的说明与实现对齐（见 B10）；把这段「字段 vs 属性」的教训移入 `docs/` 或 CHANGELOG。
- **定位**：`Modules/BossKey/Models/SettingsModels.cs:140-155` 与 `:244-256`

### B23 · `ShowToast` 的定时器与提前移除不匹配

- **现象**：连续弹 4 条以上时，第 4 条把最旧的移出视觉树，但那条 toast 的 `DispatcherTimer` 仍在运行，3.2 秒后才自行 `Stop()`；期间该 timer 被 `Dispatcher` 持有。
- **修复方案**：移除时同步 `timer.Stop()`；或统一用一个 `DispatcherTimer` 轮询管理所有 toast（数量少、生命周期短，单定时器足够）；顺便把 3.2s 改为读 `Motion.Ms.ToastHold` 令牌（见维度四 N5）。
- **定位**：`App/MainWindow.cs:193-215`

### B24 · `SorterView` 把可变设置对象跨线程传递

- **现象**：进入后台任务后，UI 线程仍可通过 `OnOptionChanged` / `OnWorkersChanged` 修改同一个 `SorterOptions` 实例，后台线程正在读它 —— 语义上是「读到半新半旧的配置」。
- **根本原因**：`SorterOptions options = _context.Settings.Sorter;`（引用传递）后直接丢给 `Task.Factory.StartNew`。
- **修复方案**：进后台前做值快照（`options = Clone()` 或手写 `Copy()`）；`SorterService` 的签名已接受 `SorterOptions`，天然适合快照。
- **定位**：`Views/SorterView.cs:392-397, 427-432`

### B25 · `ResolveView.OnRescan` 无并发保护

- **现象**：快速连点「重新扫描」会并发启动多个后台扫描，各自 `Dispatcher.BeginInvoke` 写同一批 UI，`_projects` 被并发替换。
- **修复方案**：加 `if (_busy) return;`（`OnConvert` 已有此保护，`OnRescan` 漏了）；`_busy` 改为 `Interlocked` 或统一用 `volatile` 标记。
- **定位**：`Views/ResolveView.cs:180-209`

### B26 · `BossKeyService` 在持锁状态下执行外部代码

- **现象**：`HandleHotkey` 在 `lock (_sync)` 内调用 `HideBoundWindows` / `RestoreLastHidden`，这两个方法末尾会调 `RaiseChanged()` → 触发 `Changed` 订阅者（`MainWindow` 的 `SetBadge`、`BossKeyView` 的刷新）。也就是**在持有服务锁的情况下运行 UI 代码**。同时 30 秒的重绑定时器（`App.cs:213`）也要抢同一把锁，慢操作会拖住它。
- **修复方案**：把 `RaiseChanged()` 全部移出 `lock` 块（用局部 `bool changed` 记录，锁外统一发）；对 `HideBoundWindows` 里的 Win32 慢调用（`SendMessageTimeout` 等）考虑用独立的 `_actionLock` 与状态锁分离。
- **定位**：`Modules/BossKey/BossKeyService.cs:130-137, 369-398, 400-421, 427-453`

### B27 · `build.log` 中文全部乱码

- **现象**：仓库根的 `build.log` 里所有中文都是 mojibake（`娆㈣繋浣跨敤` = 「欢迎使用」被按 GBK 误解码），导致构建日志不可读；出问题时会误导排查。
- **根本原因**：生成该日志的那次调用把 PowerShell 的 UTF-8 输出按 GBK 解码写盘。
- **修复方案**：`build.ps1` 里显式设置 `[Console]::OutputEncoding = [System.Text.Encoding]::UTF8` 与 `$OutputEncoding = [System.Text.Encoding]::UTF8`；写日志用 `Tee-Object` 或 `Out-File -Encoding utf8`；`build.log` 加入 `.gitignore`。
- **定位**：`build.ps1`；仓库根 `build.log`

---

# 维度三 · 性能优化点（19 项）

按「收益 / 成本」排序，前 3 项建议优先做。

## 🥇 P01 · 启动路径上的同步外部进程（最坏 +16s）

| 项 | 内容 |
|---|---|
| **现象** | 点图标后长时间不出窗口；任务管理器里有进程但无 UI |
| **根因** | `App.OnStartup` → `RefreshTools()` → `ToolLocator.LocatePython/LocateFfprobe` → 各自 `QueryVersion` → `ExternalProcessRunner.Run(..., 8000)`，**在 UI 线程同步等待**，两个工具共 16 秒上限 |
| **优化思路** | ① 启动只做 `File.Exists` 探测；② 版本探测改后台 + 完成后事件刷新；③ 超时从 8000ms 降到 300–500ms；④ 结果进程内缓存 |
| **预期收益** | 冷启动从「最坏 16s」降到「< 200ms 可交互」；正常机器上启动感知时间减少 300–800ms（两次进程创建） |
| **定位** | `App.cs:71,188-195`；`ToolLocator.cs:39,47,147-161` |

## 🥈 P02 · 老板键重绑是 O(记录数 × 窗口数) 次窗口枚举

| 项 | 内容 |
|---|---|
| **现象** | 绑定记录多（10 条以上）时，启动重绑与 30s 定时器那一轮会明显卡顿；每轮 CPU 尖峰 |
| **根因** | `RebindByRule` 对**每条记录**调一次 `Win32.FindWindowByRule(record, …)`，而它内部每次都 `GetTopLevelWindowSnapshots(...)` → `EnumWindows` 遍历全部顶层窗口，并对每个窗口调 `ReadWindowText`（`SendMessageTimeout`，60ms 超时）+ `GetClassName` + `GetProcessId` + 可选 `ReadProcessPath`（`OpenProcess`）。10 条记录 × 60 个窗口 = 600 次窗口属性读取 |
| **优化思路** | `RebindByRule` 先**枚举一次**窗口快照（`List<WindowSnapshot>`），再在内存里对全部记录做匹配；`ScoreWindowMatch` 改成先按 `ProcessId` 建索引再比对 |
| **预期收益** | 10 条记录 / 60 窗口场景：重绑耗时从 ~1–3s 降到 ~100ms（约 10–30×）；30s 定时器的 CPU 占用显著下降 |
| **定位** | `BossKeyService.cs:218-306`；`Win32.cs:1136-1168, 886-923, 963-992` |

## 🥉 P03 · `ffprobe` 每文件一个进程（最大热点）

| 项 | 内容 |
|---|---|
| **现象** | 快速模式扫描 1 万个视频需要 5–20 分钟，绝大部分时间在等进程 |
| **根因** | `SorterService.Probe` 每个视频启动一次 `ffprobe` 进程（`ExternalProcessRunner.Run`）。进程创建 + DLL 加载 + 视频头解析单次 30–120ms |
| **优化思路** | ① **首选**：改用 Media Foundation / `Shell32` 属性读宽高与旋转（`MediaPlayer`/`IWMPMedia` 或 `Shell.Application` 的 `GetDetailsOf`），零进程开销，ffprobe 只作兜底；② 次选：把 `-v error` 换成 `-v quiet`，减少 stderr 输出与重定向开销；③ 复用准确模式的 Python 批处理路径（一次进程读多文件） |
| **预期收益** | 方案①下 1 万素材从 5–20 分钟降到 1–3 分钟（进程开销归零，只剩文件头读取）；方案③降 60–80% |
| **定位** | `SorterService.cs:73-94, 461-482` |

## 其余 16 项

| # | 优化点 | 现象 / 根因 | 优化思路 | 预期收益 |
|---|---|---|---|---|
| P04 | 日志写入是串行瓶颈 | 每条日志：`Directory.CreateDirectory` + `File.AppendAllText`（开关句柄）+ `DateTime.Now.ToString`，且 `AppLog` 用全局锁串行化。32 并发探测时所有线程在锁上排队 | 单例 `StreamWriter`（`AutoFlush=false`，定时 flush）；跨天才重建文件；`CreateDirectory` 只首次执行；日志走内存队列 + 后台批量落盘 | 日志相关开销下降 90%+；扫描阶段吞吐提升取决于日志密度 |
| P05 | 目录枚举两次系统调用 | `Directory.GetFiles(dir)` + `Directory.GetDirectories(dir)` 等价于枚举同一目录两遍，且返回全量数组 | 改用 `DirectoryInfo.EnumerateFileSystemInfos()` 一次枚举、流式处理 | 大目录（10k+ 文件）枚举时间约减半；内存峰值下降 |
| P06 | 扩展名判定是线性查找 | `Array.IndexOf(VideoExtensions, ext)`（17 项）+ `Array.IndexOf(ImageExtensions, ext)`（20 项），万级文件 → 37 万次字符串比较 | 改 `HashSet<string>(StringComparer.OrdinalIgnoreCase)` 或 `FrozenSet` | 扩展名判定 O(n) → O(1)，通常占扫描时间 5–10% |
| P07 | `Parallel.For` 内的字典锁 | `lock (map)` 保护整个分组字典的查找与累加（锁外是慢的 `Probe`，所以竞争不重） | 改 `ConcurrentDictionary<string, GroupSummary>` + `Interlocked.Increment` 计数 | 32 并发下锁等待趋近 0 |
| P08 | 每文件都查一次目录是否存在 | `RunNative` 循环内 `if (!Directory.Exists(dir)) Directory.CreateDirectory(dir)` | 用 `HashSet<string> createdDirs` 缓存已确认存在的目录 | 目录检查从 O(文件数) 次系统调用降到 O(目录数) |
| P09 | 日志逐行 `AppendText` + `ScrollToEnd` | 每个日志回调一次 `Dispatcher.BeginInvoke`，`AppendLog` 每次触发一次布局 + 滚动 | 100ms 合并 flush（`StringBuilder` 累积 + 定时器）；`ScrollToEnd` 仅在控件可见时调用 | 日志密集场景 UI 帧率从个位数回到 60fps |
| P10 | 设置页「指定」响应 1–3s | 见 B16：`AllDirectories` 递归 + 两次同步版本探测 | 探测异步化 + 缓存 + `TopDirectoryOnly` | 从 1–3s 降到 <100ms |
| P11 | 切页重建整棵视觉树 | `MainWindow.Navigate` 每次 `_contentHost.Child = _pages[page]`，卸载再挂载重量级 `ScrollViewer` + `ListView` | 4 个页面都 Add 一次 + 切换 `Visibility`；或 `ContentPresenter` + 缓存；配合 S4 的 `Lazy` 化 | 切页从 50–150ms（含 4 个 ListView 虚拟化重算）降到 <5ms，并消除抖动 |
| P12 | 选窗弹层预构造数百个 `Grid` | `OnPickWindow` 对每个窗口 `BuildPickerRow` 造一个 `Grid` 塞进 `Items`，不虚拟化 | 改 `ItemTemplate`（DataTemplate 会被容器复用）；或加搜索框 + 分页 | 窗口多时弹层打开从 200–500ms 降到 <50ms |
| P13 | `ResolveView` 每次全量替换 `ItemsSource` | `_drafts.ItemsSource = flat` 触发全量重绘 | `ObservableCollection` 增量更新 | 中等 |
| P14 | 恢复静音的 COM 开销是 O(N) | `RestoreMute` 对每个进程调一次 `WithProcessSessionControls`，每次都重新 `MMDeviceEnumerator` + `GetDefaultAudioEndpoint` + `Activate` + `GetSessionEnumerator` | 一次枚举全部会话后批量匹配；或缓存 `MMDevice`（注意 COM 线程模型，需固定在同一线程） | N 个绑定窗口时 COM 开销从 O(N) 降到 O(1) |
| P15 | 后台任务占用线程池做阻塞等待 | `Task.Factory.StartNew` 未指定 `LongRunning`，任务体是 `while (!HasExited) Sleep(200)` + `WaitForExit()`；同时 `SorterService.Run` 内部又用 `Parallel.For` 抢线程池 | 服务层改 `async Task` + `Process.WaitForExitAsync()` + `IProgress<T>`；或至少 `TaskCreationOptions.LongRunning` | 消除线程池饥饿，长任务不再影响其他后台工作 |
| P16 | Toast 每条一个 `DispatcherTimer` | `ShowToast` 每次 new 一个定时器 | 单定时器统一管理 | 小 |
| P17 | 进度 JSON 手工字符串解析 | `ParseProgressLine` / `ParseProgress` 用 `IndexOf` / `Substring` 手抠 JSON，`end = json.LastIndexOf('"')` 假设 message 是最后一个字段 | 用 `System.Text.Json` / `JsonDocument`；脚本输出加协议版本号 `{"v":1,…}` | 消除隐式协议脆弱性（改字段顺序就解析错） |
| P18 | `DropShadowEffect` 每卡片每 hover 新建实例 | `CardShell` 的 hover 触发器切换 Effect，`x:Shared="False"` 意味着每次都要新实例（CPU 位图效果） | 当前卡片数少（<10）可接受；若卡片数增长，改为共享已 `Freeze()` 的实例 | 卡片密集页面掉帧风险消除 |
| P19 | 字体 `Wrap` 的测量开销 | `Fluent.Text` 默认 `TextWrapping = Wrap`，单行文本也参与换行测量 | 对确定单行的文本（按钮文案、Pill、键帽）显式 `NoWrap` | 很小，顺手即可 |

---

# 维度四 · 代码规范整改

## N1 · 命名

**已符合**：类型/成员采用 .NET 惯例（公共 PascalCase、私有 `_camelCase`），`I` 前缀接口、`Async` 后缀等未出现违例。

**待整改**：

| 问题 | 现状 | 建议 |
|---|---|---|
| 常量类冒充枚举 | `MediaCategory` 是 `static class` + `const string`，`MediaCategory.Horizontal` 读起来像枚举成员但类型是 `string` | 改真 `enum MediaOrientation`（见 B19） |
| 三个 "Item/Target" 语义重叠 | `WindowItem` / `BoundWindowItem` / `HotkeyWindowTarget`（且全部死代码） | 删除；若保留，统一为 `XxxRowViewModel` |
| 上帝类命名无法表达职责 | `Fluent` 同时是「样式 Key 表 + 控件工厂 + 布局组合器」 | 拆为 `StyleKeys` + `FluentText` / `FluentCard` / … |
| 文件名与内容不符 | `Infrastructure/Diagnostics.cs` 里放了 `DiagnosticsHelper` 与 `HotkeyFormatter` 两个无关类型 | 拆成 `DiagnosticsHelper.cs` + `HotkeyFormatter.cs` |
| 三个 "Models" 靠模糊词区分 | `WindowItems.cs`（视图模型）/ `WindowModels.cs`（DTO）/ `SettingsModels.cs`（持久化契约） | 按职责改目录：`ViewModels/` / `Contracts/` / `Persistence/` |
| `Manager` 后缀给了静态工具类 | `TrayIconManager` / `AudioSessionManager` 都是 `static class`，无状态 | 改 `TrayIconService` / `AudioSessionService`，或明确为 `XxxInterop` |
| 方法名不对称 | `ExternalProcessRunner.Run` 返回 `ProcessResult`，`RunStreaming` 返回 `RunningProcess` | 统一为 `RunCapture` / `RunStream`，或都加 `Async` 语义 |

## N2 · 格式

### 🔴 最刺眼：9 个文件各带 29–30 行完全相同的 `using` 块（共 237 行）

`MediaTools.Modules/BossKey/` 下 9 个文件的前 30 行**逐字相同**：

```csharp
using Microsoft.Win32;              using System.Reflection;
using System;                       using System.Runtime.InteropServices;
using System.Collections.Generic;   using System.Runtime.Serialization;
using System.Collections.ObjectModel; using System.Runtime.Serialization.Json;
using System.ComponentModel;        using System.Security.Principal;
using System.Diagnostics;           using System.Text;
using System.Globalization;         using System.Threading;
using System.IO;                    using System.Windows;
using System.Linq;                  using System.Windows.Controls;
                                    using System.Windows.Controls.Primitives;
                                    using System.Windows.Data;
                                    using System.Windows.Input;
                                    using System.Windows.Interop;
                                    using System.Windows.Media;
                                    using System.Windows.Media.Effects;
                                    using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;
using Drawing = System.Drawing;
```

这是把旧 god file 的头部原样复制到每个拆分文件的结果。**绝大多数未被使用**——例如 `Diagnostics.cs` 实际只需要 `System`、`System.Collections.Generic`、`System.Security.Principal` 三个。而 `WpfApplication` / `WpfMessageBox` / `Drawing` 三个别名在 `SettingsModels.cs`、`Diagnostics.cs` 里完全没用到，误导读者以为这些文件涉及 WPF 与 GDI+。

**整改**：
1. 删除未使用 `using`（IDE 一键可用，但会产生 9 个文件的大 diff，建议单独一个提交）；
2. 加 `.editorconfig` 并启用 `dotnet_diagnostic.IDE0005.severity = warning`；
3. 三个 csproj 的 `<ImplicitUsings>disable</ImplicitUsings>` 保留（显式更清晰），但引入 `GlobalUsings.cs` 收敛 `System` / `System.Collections.Generic` / `System.Linq` 这类每文件必用的。

### 其他格式问题

| 问题 | 示例 | 整改 |
|---|---|---|
| 无 `.editorconfig` / `Directory.Build.props` | 缩进、行宽、`var` 策略全靠人工 | 建 `.editorconfig`（`indent_style=space`、`indent_size=4`、`max_line_length=120`、`csharp_style_*` 全量声明）+ `Directory.Build.props`（`EnforceCodeStyleInBuild=true`、`AnalysisLevel=latest`） |
| `Nullable` 全禁用 | 三个 csproj 都是 `<Nullable>disable</Nullable>` | 新文件启用 `#nullable enable`，逐步迁移；`Win32.cs`、`SorterService.cs` 这类大量判空的地方收益最大 |
| 一行多语句 | `Grid.SetColumn(totalCard, 0); Grid.SetColumn(reviewCard, 1); Grid.SetColumn(groupCard, 2);`（`SorterView.cs:100`） | 拆行 |
| 行宽不统一 | `BossKeyService.cs:266-269` 有 120+ 字符的长行 | 统一 120 |
| 语言特性保守 | `LangVersion=latest`（C# 13/14），但代码基本停留在 C# 5 风格：约 60 处显式 `delegate { }`、`out` 参数前置声明、无字符串插值、无 `nameof`、无 `?.`、无模式匹配 | **不强制**，但既然已是 `latest`，建议统一一种风格。新代码用现代语法；老代码批量替换 `delegate {}` → lambda、`"a" + b` → `$"a{b}"`（可脚本化），用 `.editorconfig` 固化 |
| `#region` 使用不一致 | `SorterService` 5 个、`BossKeyService` 5 个、`Fluent` 6 个、`Win32.cs`（1,172 行）只有 1 个、`Views` 全部没有 | 统一策略：> 400 行的类必须有 region 或清晰的段落标题注释 |

## N3 · 注释

**这是本项目最大的资产，也是最大的负债。**

### ✅ 值得保留的部分

注释密度高，且**大量注释在解释「为什么」而非「是什么」**——例如：

- `MainWindow.cs:53-68`：为什么 Mica 会被自身底色盖住，为什么不能用 `AllowsTransparency`；
- `ExternalProcessRunner.cs:159-173`：`WaitForExit()` 无参重载的实测数据（34 行输出，`HasExited` 后立刻读只有 31 行，等 500ms 才是 34 行）；
- `SorterService.cs:442-458`：为什么跳过列表必须包含图片扩展名目录（否则每跑一次多套一层目录）；
- `Layout.xaml:329-353`：为什么需要 Border 版外壳，为什么 `x:Shared="False"` 不能写在 `Style.Setter` 里。

这类注释直接消灭了「重复踩坑」的成本，重构时必须**原样保留**。

### ❌ 待整改的部分

| 问题 | 具体例子 | 整改 |
|---|---|---|
| **注释与实现脱节**（最严重） | ① `ExternalProcessRunner` 类注释说「停止时只 Kill 主进程（孙子进程会残留），这里统一……」，实现就是 `process.Kill()`；② `WindowRecord.ToString` 注释说成员是字段（实际是属性）；③ `SettingsView.BuildToolRow` 注释说状态文字「挂在 pill 旁边」（实际没 Add 进视觉树）；④ `ThemeLoader` 注释说「四个字典」（实际 5 个）；⑤ `README` 说 Light/Dark 各 70 个 Key（实际 72）；⑥ `README` 说「`Fluent.cs` 595 → 471 行」（实际 588 行） | 建立规则：**注释只描述当前行为与不显然的约束**。每次改动必须同步改注释；CI 里加一条「README 里的数字由脚本生成」的检查（`build.ps1` 已经在生成 `VERSION.txt`，把 Key 数量也带进去） |
| **注释里引用外部编号** | `SorterView.cs:188` 「Bug 3 的修复点」、`SettingsView.cs:166` 「Bug 1 的修复点」、`SorterService` 「Bug 2」、`ThemeManager` 「约定 13」、`MainWindow` 「T15」「决策 A」、`IMPL-*` 「T1-T17」 | 这些是**变更历史**，应该在 CHANGELOG 里。代码注释里改为描述「现状为什么是这样」（保留原因，去掉编号） |
| **类文档被历史叙述占位** | `ThemeManager` 类注释用 15 行讲「改造前还往 `Application.Resources` 写一整套 `ThemeKeys.*` 画笔」；读者想知道「这个类现在做什么」，却先读了 15 行历史 | 类注释第一段必须是「现在做什么」，历史放末段或 CHANGELOG |
| **核心算法缺注释** | `Win32.ScoreWindowMatch`（匹配逻辑的核心，权重 80/45/25/20/10）**完全没有注释**；`FindWindowByRule` 有注释，但它调用的打分函数没有 | 补齐：权重的含义、为什么这么定、阈值 45/25 的取舍、已知误判场景 |
| **XML 文档覆盖率不均** | `Core` 层较完整，`Views` 层几乎没有 `///`，`Win32` 公开方法中 `ScoreWindowMatch` / `UpdateRecordFromSnapshot` / `GetTopLevelWindows` 无文档 | 对 `public` 成员统一要求 `///`（`.editorconfig` 可开启 `CS1591` 警告，先 warning 不 error） |

## N4 · 错误处理

### 🔴 五种风格并存

同一个仓库里能找到全部五种：

| 风格 | 示例 | 评价 |
|---|---|---|
| ① 完全吞掉 | `KeyboardHookManager.Dispose` 的 `catch {}`；`Win32.ReadProcessPath` 的回退 catch；`MainWindow.ApplyDpiChanged` 之外的多处 | ❌ 不可接受（静默失败） |
| ② 静默兜底返回默认值 | `Win32.ReadClassName` / `ReadProcessName` / `GetProcessId` 全用 `catch { return ""; }` | ⚠️ 需补日志 |
| ③ 兜底 + 记日志 | `ToolLocator.QueryVersion`：`catch (Exception ex) { AppLog.Warn(ModuleName, …); return string.Empty; }` | ✅ 推荐模板 |
| ④ 兜底 + 记日志 + 上抛 | 仅 `Fluent.ApplyStyle` / `Fluent.Icon` / `Fluent.StyleGridView` 抛 `InvalidOperationException`（有意的：样式缺失比视觉走样更好排查） | ✅ 合理 |
| ⑤ `catch` 里再抛 | 无 | — |

### 具体整改项

1. **`AppLog` 的 5 个兼容重载必须删除**（`Logging/AppLog.cs:39-64`）：

   ```csharp
   public static void Error(string message, Exception ex)  → Write("ERROR", "BossKey", …)  // 模块名硬编码
   public static void Warn(string message, Exception ex)   → Write("WARN",  "BossKey", …)
   public static void Info(string message)                 → Write("INFO",  "BossKey", …)
   public static void Warn(string message)                 → Write("WARN",  "BossKey", …)
   public static void Error(string message)                → Write("ERROR", "BossKey", …)
   ```

   任何非 BossKey 模块误用单参重载，日志会被错误归到 `[BossKey]` 下。全部改为 `AppLog.X(module, message[, ex])`，调用点约 20 处（都在 BossKey 内，机械替换）。

2. **统一错误处理矩阵**（写进 `.editorconfig` 注释或 `docs/CONVENTIONS.md`）：

   | 场景 | 处理方式 |
   |---|---|
   | 资源清理（`Process` / `RegistryKey` / `Handle`） | `using` / `finally`，失败只记 `Warn` |
   | 外部工具不可用 | 降级 + 记 `Warn` + **在 UI 上明说后果**（本项目已经做得很好，保持） |
   | 用户数据 IO（复制/写入设置） | 记 `Error` + 向调用方返回失败结果，**不吞** |
   | 设计期契约违反（样式/几何 Key 缺失） | **抛异常**（快速失败优于视觉走样） |
   | 后台任务顶层 | `try/catch` + 记 `Error` + `finally` 恢复 UI 状态（当前缺失，见 B06） |
   | 纯探测/可选信息（进程名、类名） | 静默兜底，但**第一次**失败记一次 `Warn`（避免刷屏） |

3. **`ProcessResult` 增加失败原因枚举**（`FailureReason { None, LaunchFailed, TimedOut, NonZeroExit }`），避免把「我们自己的异常」塞进 `Stderr` 字段与「进程的 stderr」混淆（见 B13）。

4. **后台任务异常必须观察**：加 `TaskScheduler.UnobservedTaskException` 处理器写日志。

## N5 · 硬编码与「单一来源」的破口

这是**最容易被忽视但影响最大**的一类：`README` 与 `Tokens.xaml` 都宣称「令牌是唯一来源」，但 **C# 侧完全绕开了令牌**。

### 未被任何文件引用的设计令牌（21 个，已逐项验证）

| 令牌 | 定义值 | 实际使用 | 破口 |
|---|---|---|---|
| `Lift.Card` | `-2` | **0 引用** | `Layout.xaml` 的 hover 触发器里写死 `-2` |
| `Lift.Button` | `-1` | **0 引用** | 同上，写死 `-1` |
| `Lift.Drop` | `-2` | **0 引用** | 写死 |
| `Lift.DropDrag` | `-3` | **0 引用** | 写死 |
| `Motion.Ms.ToastHold` | `2600` | **0 引用** | `MainWindow.cs:208` 写死 `3200` |
| `Padding.Page` | `24,8,24,32` | **0 引用** | 4 个 View 都写 `new Thickness(0,0,24,32)` —— **值还不一致** |
| `Size.NavWidth` | `248` | **0 引用** | `MainWindow.cs:84` 写死 `248` |
| `Space.Page` / `Space.Card` / `Space.CardGap` | `24/20/16` | **0 引用** | C# 侧全写数字 |
| `Size.TitleBarHeight` | `48` | **0 引用** | 自定义标题栏未实现（见维度六） |
| `Size.IconButtonWidth/Height` | `44/40` | **0 引用** | 同上 |
| `Radius.Mark` | `5` | **0 引用** | 同上 |
| `Radius.SegmentedInner` | `3` | **0 引用** | `Controls.xaml:787,789,791` 写死 `CornerRadius="3"` |
| `Size.HitMinDense` | `28` | **0 引用** | 无 |
| `Weight.Medium` / `Weight.Bold` | `Medium/Bold` | **0 引用** | 只用 `SemiBold` |
| `Text.FieldLabel` | 样式 | **0 引用** | 无 |
| `Padding.NavItem` / `Size.NavItemHeight` | `12,0` / `38` | 各 1 引用 | **只被死代码 `NavItem` 样式引用**（见下） |

### 未被引用的样式（22 个）与「两套真相」的残留

| 死样式 | 说明 |
|---|---|
| `Card` / `CardFlat` / `StatCard`（`ContentControl` 版） | `Fluent.Card` / `Fluent.Stat` 返回 `Border`，用的是 `CardShell` / `StatShell`；`ContentControl` 版无人使用 |
| `NavItem`（`RadioButton`，38px，引用 `Size.NavItemHeight` + `Padding.NavItem` + `Radius.NavItem`） | **实际导航用的是 `ListOptionItem`（`ListBoxItem`，32px，`Padding="12,6"` 全部硬编码）**。同一套「导航项」有两个实现，一个活一个死，且令牌只被死的那个引用 |
| `HotkeyKey` / `HotkeyKeyGhost` / `HotkeyKeyJoin`（`ContentControl` 版） | 实际用 `HotkeyKeyShell` / `HotkeyKeyGhostShell`（`Border` 版）；`HotkeyKeyJoin` 无对应 C# 实现（`BossKeyView.RenderKeys` 手搓 `+` 号 `TextBlock`） |
| `Row` / `RowLast` | `Fluent.Row` 在 C# 里自己拼 `Border`（`Padding = 0,12,0,12` + `Brush.Stroke.Divider`），没用这两个样式，也没用 `Padding.Row` 令牌 |
| `TableHeaderRow` / `TableRow` / `TableRowLast` / `TableListItem` | 表格用 `TableList` + `TableHeaderCell` + `TableRowItem`，这四个无人引用 |
| `LogView` / `LogLine` / `LogLineOk` / `LogLineWarn` / `LogLineError` / `LogLineStrong` | 两个 View 都用 `LogBox`（`TextBox` 版），`LogView`（`ListView` 版）与行样式无人引用 |
| `ButtonIcon` / `ButtonClose` | 自定义标题栏按钮未实现 |
| `TextBoxError` / `TextBoxReadOnly` | 无 |
| `Text.CardHint` / `Text.FieldDesc` / `Text.TableHeader` | 无 |

**整改建议**（重要，决定走哪条路）：

- **路线 A（推荐）**：把这些样式的「活的对应物」改为**真正使用令牌**，然后删掉死样式。例如把 `ListOptionItem` 的 `Padding="12,6"` 改成 `{DynamicResource Padding.NavItem}`（并把令牌值改为 `12,6`）、`MinHeight="32"` 改成 `{DynamicResource Size.NavItemHeight}`（令牌值改为 32），然后删除 `NavItem` 样式。同理：`CardShell` 的 hover 偏移改用 `Lift.Card`，`MainWindow` 的 `248` 改用 `Size.NavWidth`，`ShowToast` 的 `3200` 改用 `Motion.Ms.ToastHold`，View 的 `Padding` 改用 `Padding.Page`。
- **路线 B**：承认这些是「为未来预留的设计资产」，把它们集中到 `Themes/_Planned/` 目录并在 README 里标注「未接线」，避免读者误以为在用。

**其他硬编码**：

| 位置 | 内容 | 建议 |
|---|---|---|
| `MainWindow.cs:146` | `"版本 1.0.0 · 管理员权限"` | 用 `AssemblyInformationalVersion` |
| `SettingsView.cs:146` | `"1.0.0 · " + AppPaths.DisplayName` | 同上 |
| `build.ps1:175` | `"素材工作台 1.0.0"` | 同上（版本号目前 4 处硬编码） |
| `SorterView.cs:317, 327` | `3 / 5 / 8 / 10` 抽帧数与下拉索引互转的三元链 | 抽映射表 `int[] Samples = {3,5,8,10}` + `IndexOf` |
| `BossKeyView.cs:210-213` | `0x0002 / 0x0001 / 0x0004 / 0x0008` | 改用 `Win32.MOD_CONTROL` 等 |
| `SorterView.cs:281-288` | 表格列宽 `140 / 60 / 60 / …` | 抽常量或资源 |
| `MainWindow.cs:47-50` | `1180 / 800 / 900 / 620` | 抽 `WindowMetrics` 常量 |
| `SorterView.cs:171` / `:290` / `BossKeyView.cs:88` / `ResolveView.cs:85` | `_log.Height = 132`（令牌 `Size.LogHeight=132` 存在）、`_table.Height = 180`、`_bound.Height = 160`、`_drafts.Height = 240` | 改用令牌 + 改 `MinHeight`（见维度六 UI-13） |

## N6 · 构建与工具链

| 项 | 现状 | 建议 |
|---|---|---|
| 构建日志编码 | `build.log` 中文全乱码（B27） | `build.ps1` 设 `[Console]::OutputEncoding` / `$OutputEncoding` 为 UTF-8 |
| PowerShell 版本 | `build.ps1:106` 用 `powershell`（5.1）调校验脚本 | 按项目约定统一用 `pwsh`（PowerShell 7）；或加探测：有 `pwsh` 用 `pwsh`，否则回落 `powershell` |
| 警告策略 | `<WarningLevel>4</WarningLevel>` + 刻意不开 `TreatWarningsAsErrors`（注释解释得清楚，理由成立） | 保持；但建议加 `EnforceCodeStyleInBuild=true` + `AnalysisLevel=latest`，并在 CI 里把「全量重建的警告数」作为门禁 |
| 代码分析器 | 未启用 | 引入 `Microsoft.CodeAnalysis.NetAnalyzers`（SDK 自带，只需 `<EnableNETAnalyzers>true</EnableNETAnalyzers>`）+ `AnalysisMode=Recommended` |
| 测试 | **0 个测试** | 见维度五 §5.6，这是重构最大的安全网缺口 |
| CI | 无 `.github/workflows` / `azure-pipelines.yml` | `build.ps1` 已经是一键全链路（编译 + Key 校验 + publish + 报告），直接接 CI 即可 |

---

# 维度五 · 分类拆分与模块化方案

## 5.1 现状：文件规模分布

| 分层 | 文件 | 行数 | 超过 400 行的文件 |
|---|---|---|---|
| App | `Controls.xaml` | 1,226 | ✅ |
| App | `Layout.xaml` | 1,194 | ✅ |
| Modules | `BossKey/Interop/Win32.cs` | 1,172 | ✅ |
| Modules | `Sorter/SorterService.cs` | 616 | ✅ |
| Core | `Theme/Fluent.cs` | 588 | ✅ |
| Modules | `BossKey/BossKeyService.cs` | 535 | ✅ |
| App | `Views/BossKeyView.cs` | 518 | ✅ |
| App | `Views/SorterView.cs` | 483 | ✅ |
| App | `MainWindow.cs` | 440 | ✅ |
| Modules | `BossKey/Services/AudioSessionManager.cs` | 409 | ✅ |
| 其余 28 个文件 | — | ≤ 375 | — |

**结论**：已经**不存在「几千行的单文件」**（原 god file 3,698 / 2,212 / 1,820 行都被拆掉了，这是本轮改造最实在的成果）。当前的问题不是「太大」，而是**拆分边界选得不够干净** —— 拆出来的文件带着旧文件的头部（N2）、职责混合（`Fluent`）、以及大量死代码（B12）。

## 5.2 目标工程结构

```
src/
├─ Directory.Build.props                      ← 新增：统一 Nullable / 分析器 / 代码风格
├─ MediaTools.Core/                           ← 纯逻辑，零 UI 依赖（去掉 WPF/WinForms 引用）
│  ├─ AppPaths.cs
│  ├─ Logging/        AppLog.cs, LogWriter.cs（新：单例 StreamWriter + 异步队列）
│  ├─ Settings/       AppSettings.cs, SettingsStore.cs, SettingsMigration.cs（新）
│  ├─ Platform/       ExternalProcessRunner.cs, ProcessResult.cs, ToolLocator.cs
│  └─ Shell/          StartupService.cs, SingleInstanceGuard.cs（新：从 App.cs 抽出）
│
├─ MediaTools.UI/                             ← 新增工程：设计系统（从 Core 剥离，见 S1）
│  ├─ Theme/          ThemeManager.cs（只留状态解析）, AccentPalette.cs,
│  │                  DwmWindowChrome.cs（DWM P/Invoke）, ThemeLoader.cs
│  ├─ Styles/         ThemeLoader 的挂载目标，见 5.4
│  ├─ StyleKeys.cs                            ← 原 Fluent 的 60+ 常量
│  ├─ Controls/       FluentText.cs, FluentCard.cs, FluentButton.cs,
│  │                  FluentIcon.cs, FluentPill.cs, FluentInfoBar.cs,
│  │                  FluentToast.cs, FluentSegmented.cs      ← 每个 <100 行
│  └─ Shell/          WindowStateService.cs, ToastHost.cs, NavigationHost.cs（新）
│
├─ MediaTools.Modules/
│  ├─ Shared/         PythonProgress.cs（统一 PROGRESS:/JSON: 解析，替换两份拷贝）
│  │                  ExternalScriptRunner.cs
│  ├─ Sorter/
│  │  ├─ SorterService.cs                     ← 只留编排（目标 <120 行）
│  │  ├─ Scanning/    MediaEnumerator.cs, MediaExtensions.cs, GroupResolver.cs
│  │  ├─ Probing/     IMediaProbe.cs, FfprobeProbe.cs, ProbeResultParser.cs, ProbeCache.cs
│  │  ├─ Layout/      DestinationBuilder.cs, MediaOrientation.cs（新枚举）, SorterText.cs
│  │  └─ Reporting/   SortReportWriter.cs, ReportCounter.cs
│  ├─ Resolve/
│  │  ├─ DraftDiscoveryService.cs
│  │  ├─ ResolveConversionService.cs
│  │  └─ Timeline/    SubTimelineNameReader.cs
│  └─ BossKey/
│     ├─ BossKeyService.cs                    ← 只留编排（目标 <150 行）
│     ├─ Windowing/   NativeMethods.cs（只放 DllImport，~300 行）
│     │               WindowEnumerator.cs, WindowSnapshotFactory.cs,
│     │               WindowMatchPolicy.cs（新：权重/阈值单点）,
│     │               WindowRuleMatcher.cs, WindowShowRestore.cs,
│     │               MediaCommandSender.cs, ProcessInfoReader.cs
│     ├─ Audio/       AudioSessionService.cs, AudioComInterfaces.cs（只放 COM 声明）
│     ├─ Tray/        TrayIconService.cs, TrayToolbarScanner.cs
│     ├─ Persistence/ BossKeyState.cs, WindowRecord.cs, HotkeySettings.cs, BossKeyStateStore.cs
│     └─ Hotkey/      HotkeyRegistration.cs, HotkeyFormatter.cs
│
├─ MediaTools.App/
│  ├─ App.cs, AppContext.cs
│  ├─ Shell/          MainWindow.xaml(+.cs), NavigationRail.xaml(+.cs),
│  │                  DpiChangeHandler.cs, HotkeyRouter.cs, ToastLayer.cs
│  └─ Views/
│     ├─ Sorter/      SorterView.xaml(+.cs), SorterViewModel.cs
│     ├─ Resolve/     ResolveView.xaml(+.cs), ResolveViewModel.cs
│     ├─ BossKey/     BossKeyView.xaml(+.cs), BossKeyViewModel.cs,
│     │               WindowPickerDialog.xaml(+.cs), HotkeyRecorderControl.xaml(+.cs)
│     └─ Settings/    SettingsView.xaml(+.cs), SettingsViewModel.cs
│
└─ MediaTools.Tests/                          ← 新增：xUnit（见 5.6）
```

## 5.3 三个关键拆分的具体做法

### 拆分 A · `Fluent.cs`（588 → 8 个文件，最大 90 行）

| 新文件 | 内容 | 目标行数 |
|---|---|---|
| `StyleKeys.cs` | 原 `Fluent` 的 60+ `public const string` | 90 |
| `FluentResources.cs` | `LookupStyle` / `LookupDataTemplate` / `LookupResource` / `ApplyStyle` / `Style` / `StyleGridView` | 60 |
| `FluentText.cs` | `Text` / `Title` / `CardTitle` / `Caption` / `Hint` / `Mono` / `PageDesc` + 字号常量 | 80 |
| `FluentCard.cs` | `Card` / `Stat` / `Spacer` | 70 |
| `FluentRow.cs` | `Row` / `InfoBar` | 70 |
| `FluentButton.cs` | `Button` / `SegmentedListBox` | 60 |
| `FluentPill.cs` | `Pill` / `NavBadge` / `KeyCap` | 60 |
| `FluentIcon.cs` | `Icon` | 30 |
| `FluentToast.cs` | `Toast` | 30 |

同时**消掉最脆的一处契约**：`Fluent.Stat` 与 `SorterView` 之间的「反射契约」——

```csharp
// Fluent.cs:270-277 的注释明确要求 .Child 必须是 StackPanel、Children[1] 必须是数值 TextBlock
// SorterView.cs:97-99 依赖这个约定做实时刷新
_statTotal = (TextBlock)((StackPanel)totalCard.Child).Children[1];
```

任何一方改结构就**静默失败**（拿到 `null` 或错误类型 → `NullReferenceException` 或类型转换异常，且发生在启动构建阶段）。整改：`Fluent.Stat` 返回一个小类型 `StatCard { Border Root; TextBlock Value; TextBlock Label; }`，调用方拿 `.Value` 而不是靠索引。

### 拆分 B · `Win32.cs`（1,172 → 7 个文件，最大 300 行）

| 新文件 | 内容 | 行数 |
|---|---|---|
| `NativeMethods.cs` | **只放 `[DllImport]` 声明与 `struct`**（无任何业务逻辑） | ~300 |
| `WindowEnumerator.cs` | `GetTopLevelWindows` / `GetWindowsForProcess` / `GetTopLevelWindowSnapshots`（3 个重载合并为 1 个带默认参数的方法） | ~120 |
| `WindowSnapshotFactory.cs` | `GetWindowSnapshot` / `ReadWindowText` / `ReadClassName` / `ReadProcessName` | ~130 |
| `ProcessInfoReader.cs` | `ReadProcessPath` / `GetProcessId` / `GetProcessStartTimeUtcTicks` / `IsSameProcessInstance` / `NormalizeProcessName` | ~120 |
| `WindowMatchPolicy.cs` | **新**：权重常量 + 阈值常量 + `Score()` / `IsSame()` / `IsCandidate()`（见 B20） | ~80 |
| `WindowRuleMatcher.cs` | `RuleMatches` / `FindWindowByRule` / `FindBestWindowMatch` / `FindBestWindowMatchByProcess` / `UpdateRecordFromSnapshot` / `GetRuleKey` | ~120 |
| `WindowShowRestore.cs` | `HideWindowBestEffort` / `RestoreWindowAsyncBestEffort`（删掉 2 个无人调用的重载） | ~90 |
| `MediaCommandSender.cs` | `SendMediaPauseToWindowTree` / `SendMediaPauseToProcessWindows`（删掉 2 个无人调用的） | ~90 |

**关键收益**：`NativeMethods.cs` 成为「这个项目碰了 Windows 的哪些 API」的完整清单，一眼可审计（对安全审计、跨版本兼容评估都极有价值）。

### 拆分 C · 两个巨型 XAML（1,226 + 1,194 → 18 个文件，最大 200 行）

**⚠️ 前提约束**：`Light.xaml` / `Dark.xaml` **绝对不能拆** —— 「切主题只替换 `MergedDictionaries[1]`」的机制依赖它们是单文件，`verify-theme-keys.ps1` 的 Light/Dark 逐项比对也依赖这个假设。

拆分对象是 `Controls.xaml` 与 `Layout.xaml`（它们只在启动时挂载一次，不含颜色，可以任意拆）：

```
Themes/
├─ Tokens.xaml                     （不动，208 行）
├─ Light.xaml / Dark.xaml          （不动，175 / 159 行）★ 禁止拆
├─ Icons.xaml                      （不动，63 行）
├─ Controls.xaml                   ← 改为「聚合入口」：只含 <ResourceDictionary.MergedDictionaries>
│  └─ Controls/
│     ├─ Button.xaml               Ct.Button.Surface / Ct.Button.Filled + 6 个 Button 样式
│     ├─ TextBox.xaml              TextBox / TextBoxError / TextBoxReadOnly / 可编辑 ComboBox 文本框
│     ├─ ComboBox.xaml             ComboBox / ComboBoxItem
│     ├─ ToggleSwitch.xaml         ToggleSwitch（40×20）
│     ├─ ProgressBar.xaml          含不确定态扫描动画
│     ├─ Segmented.xaml            Segmented / SegmentItem
│     ├─ ListView.xaml             TableHeaderCell / TableHeaderCellNum / TableRowItem / TableListItem / TableList
│     ├─ ListBox.xaml              ListOptionItem / ListOptions
│     └─ ScrollBar.xaml            ScrollBarLineButton / Thumb / ScrollBar
└─ Layout.xaml                     ← 改为「聚合入口」
   └─ Layout/
      ├─ Card.xaml                  Card / CardFlat / StatCard / CardShell / StatShell
      ├─ InfoBar.xaml               InfoBar / InfoBarWarn / InfoBarError
      ├─ Pill.xaml                  Pill / PillOk / PillWarn / PillIdle / PillError
      ├─ NavItem.xaml               NavItem / NavBadge / NavCaption（含 3px 强调色竖条）
      ├─ HotkeyKey.xaml             HotkeyKey / HotkeyKeyGhost / HotkeyKeyJoin / *Shell
      ├─ Typography.xaml            全部 Text.* 样式
      ├─ Row.xaml                   Row / RowLast
      ├─ Table.xaml                 TableHeaderRow / TableRow / TableRowLast / TableCell* / 三个 CellTemplate
      ├─ LogView.xaml               LogView / LogBox / LogLine*
      ├─ DropZone.xaml              DropZone / DropZoneDragOver
      └─ Toast.xaml                 Toast
```

`ThemeLoader.Attach` 的挂载列表从 5 个变成 5 个（`Tokens` / `Light|Dark` / `Controls` / `Layout` / `Icons`）—— **外部行为完全不变**，因为 `Controls.xaml` / `Layout.xaml` 作为聚合入口，内部用 `MergedDictionaries` 引子文件。

**额外收益**：WPF 的 `ResourceDictionary` 支持 `Source` 懒加载，子字典**只在首次被访问时解析**。拆分后启动时不必解析 2,400 行 XAML，首屏更快。

**顺带处理死样式**（见 N5）：拆分时把 22 个无引用样式移到 `Themes/_Planned/` 或直接删除。

## 5.4 View 层：从「C# 手搓视觉树」迁移到「XAML + ViewModel」

**这是本报告里工作量最大、但长期收益最高的一项。**

现状：4 个 View 合计 1,601 行，**全部用 C# 逐行构造视觉树**：

```csharp
// Views/SorterView.cs:54-75 —— 一个页头就要 22 行 C#
DockPanel header = new DockPanel();
header.LastChildFill = false;
header.Margin = new Thickness(0, 16, 0, 20);
StackPanel titles = new StackPanel();
titles.Children.Add(Fluent.Title("素材整理"));
titles.Children.Add(Fluent.Caption("按画面方向归类视频，按后缀归类图片，默认保留原素材"));
header.Children.Add(titles);
StackPanel actions = new StackPanel();
actions.Orientation = Orientation.Horizontal;
DockPanel.SetDock(actions, Dock.Right);
_scanButton = Fluent.Button("扫描", false, false, false);
…
```

**五个具体代价**：

1. **样式 Key 拼错在运行期才炸**。`Fluent.Style(drop, Fluent.StyleDropZone)` 里的字符串不参与编译期检查；写错就是启动时 `InvalidOperationException`。XAML 里 `{DynamicResource}` 的 Key 虽然也不编译期校验，但 `verify-theme-keys.ps1` 已经能覆盖 Light/Dark 的 Key 集合，且 XAML 有智能提示。
2. **无法设计时预览 / 热重载**。1,600 行 C# 布局代码意味着改一个间距必须重新编译 + 重启（还要过 UAC）。
3. **代码量是 XAML 的 3–5 倍**。上面的 22 行 C# 等价于：
   ```xml
   <DockPanel Margin="0,16,0,20" LastChildFill="False">
     <StackPanel>
       <TextBlock Style="{StaticResource Text.PageTitle}" Text="素材整理"/>
       <TextBlock Style="{StaticResource Text.PageDesc}" Text="按画面方向归类视频…"/>
     </StackPanel>
     <StackPanel DockPanel.Dock="Right" Orientation="Horizontal">
       <Button x:Name="ScanButton" Content="扫描"/>
       …
     </StackPanel>
   </DockPanel>
   ```
4. **事件处理器与业务逻辑混在一起**。`SorterView` 一个文件里同时有：布局构造（180 行）、设置读写（`LoadSettings` / `SaveOptions`，40 行）、文件夹选择（`BrowseFolder`，15 行）、扫描与整理编排（`OnPreview` / `OnRun`，85 行）、日志与 Toast（30 行）、表格与拖放区构造（120 行）。**6 个职责**。
5. **无法写 ViewModel 测试**。当前 `Scan` 的编排逻辑（线程切换、进度回调、UI 恢复）只能在真机上手动验证。

**迁移路径（建议分页渐进，每页一次提交）**：

1. 先建 `SorterViewModel`（`INotifyPropertyChanged`）：属性 `RootPath` / `TotalFiles` / `ReviewCount` / `GroupCount` / `Groups` / `Progress` / `ProgressText` / `LogText` / `IsBusy` / `IsIndeterminate`；命令 `ScanCommand` / `PreviewCommand` / `RunCommand` / `CancelCommand` / `BrowseCommand`。
2. `SorterView.xaml` 声明布局，`{Binding}` 接 ViewModel，`{DynamicResource}` 接样式。
3. `SorterView.xaml.cs` 只留拖放事件（`DragEnter` / `DragLeave` / `Drop`，这三个 XAML 里也能挂）与焦点处理。
4. 顺手修掉：B04（Review 统计）、B05（扫描/预览分离）、B06（异常卡死）、B07（取消按钮）、UI-13（固定高度改 `MinHeight`）。
5. 再按同样模式迁移 Resolve → BossKey → Settings。

**预期收益**：4 个 View 的代码量从 1,601 行降到 ~700 行（XAML 600 + code-behind 100）；样式 Key 错误提前到编译期；支持热重载；ViewModel 可单测。

## 5.5 拆分优先级与依赖关系

```
第 1 批（低风险、立即可做，无行为变更）
├─ 删除死代码（B12，-761 行）
├─ 删除冗余 using（N2，-237 行）
├─ 修 22 个缺陷中的 P0/P1（B01–B11）
└─ 加 .editorconfig + Directory.Build.props

第 2 批（结构整理，行为不变，但需回归）
├─ 拆分 A：Fluent.cs → 8 文件（依赖：无）
├─ 拆分 B：Win32.cs → 7 文件（依赖：先抽 WindowMatchPolicy 以固定阈值）
├─ 拆分 C：Controls.xaml / Layout.xaml → 18 文件（依赖：ThemeLoader 挂载列表不变）
└─ 抽 Shared/PythonProgress.cs（消除两份拷贝）

第 3 批（架构调整，需要联调）
├─ 新建 MediaTools.UI，把 Fluent / Themes / ThemeLoader / WindowStateService 迁出 Core
├─ 抽 INotificationHost / INavigationHost，去掉 MainWindow.Instance 反向依赖（S3）
├─ View 全部 Lazy 化 + 切页改 Visibility（S4 / P11）
└─ 服务层改 async（P15）

第 4 批（MVVM 迁移，逐页推进）
└─ Sorter → Resolve → BossKey → Settings（每页独立提交 + 回归）
```

## 5.6 测试工程（当前最大的安全网缺口）

**零测试**意味着上面所有重构都只能靠「编译通过 + 手动点一遍」来验证。可测的纯逻辑已经识别出 30+ 处，**不需要 UI 也能覆盖**：

| 目标 | 测试点 | 价值 |
|---|---|---|
| `SorterService.GroupResolver` | 根目录是日期 / 子目录是日期 / 都不是 / 混合 4 种分组场景 | 直接锁住 `BuildDestination` 的双重前缀 bug 不复发 |
| `SorterService.BuildDestination` | 视频×4 分类、图片×20 后缀、`Review`、空 `RelativePath` | 同上 |
| `SorterService.MediaEnumerator` | 二次执行不套娃（图片扩展名目录被跳过）、`assets`/`export` 不被误判 | 锁住历史 bug |
| `SorterText.Suffix` / `MediaOrientation` 解析 | 全部枚举值 | — |
| `Win32.ScoreWindowMatch` | 路径全同 / 仅进程名同 / 仅类名同 / 标题部分匹配 / 全不同 | 锁住匹配权重语义 |
| `WindowMatchPolicy` 阈值 | 45 与 25 两个阈值的边界 | 防止调权重时破坏语义 |
| `Win32.RuleMatches` | 有路径 / 无路径 / 类名冲突 / 只有标题（应返回 false） | 规则匹配「宁可漏不可错」 |
| `ThemeManager.TryParseHex` | `#RGB`（应失败）、`#RRGGBB`、`#AARRGGBB`、无 `#`、空、非法字符、8 位非法 | **锁住 B02 不复发** |
| `ThemeManager.Adjust` / `EnsureContrast` | 明暗边界、0/255 极值 | 强调色对比度契约 |
| `SettingsStore` 往返 | 序列化→反序列化→字段全等；损坏 JSON 隔离；BOM 跳过 | 持久化契约 |
| `AppSettings.EnsureDefaults` | 每个子对象为 null 时都能补齐 | 兼容旧配置 |
| `PythonProgress` 解析 | `{"percent": 5.3}` / `{"percent": 5}` / 缺字段 / 乱序字段 / 非法 JSON | 锁住「进度条不动」的历史 bug |
| `WindowRecord.Clone` | **断言字段数 == 拷贝数** | 锁住 B10 |
| `HotkeyFormatter.ToText` | Ctrl/Alt/Shift/Win 组合 × 字母/数字/功能键/小键盘 | 消除 `BossKeyView` 的重复实现 |
| `AppLog` 格式化 | 级别/模块/异常链 | — |

**工程配置**：

```xml
<!-- MediaTools.Tests.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="xunit" Version="2.9.*" />
    <PackageReference Include="xunit.runner.visualstudio" Version="2.8.*" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.*" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\MediaTools.Core\MediaTools.Core.csproj" />
    <ProjectReference Include="..\MediaTools.Modules\MediaTools.Modules.csproj" />
  </ItemGroup>
</Project>
```

> 注意：`ThemeManager` 的部分测试需要 `Application` 实例（`Fluent.LookupStyle` 依赖 `Application.Current`）。建议把纯函数（`TryParseHex` / `Adjust` / `EnsureContrast`）与需要 `Application` 的部分分开，纯函数测试无需 STA。

**接入 `build.ps1`**：在第 1 步编译后加 `dotnet test MediaTools.sln -c $Configuration --no-build`，失败即非零退出。

---

# 维度六 · UI 层：Windows 11 设计规范符合度审计

> 依据：仓库自有的 `UI/DESIGN-SPEC.md`（v1.0，明确要求「Win11 Fluent 原生观感 + 跟随系统强调色」）

## 6.1 已符合的部分（做得好的）

| 规范条目 | 实现 | 证据 |
|---|---|---|
| 强调色跟随系统（ABGR 解析） | ✅ | `ThemeManager.ReadAccentColor` 正确按 `a/b/g/r` 位移取字节（`ThemeManager.cs:205-215`） |
| 深色标题栏 | ✅ | `DWMWA_USE_IMMERSIVE_DARK_MODE = 20` |
| Mica 背板 + 版本守卫 | ✅ | `DWMWA_SYSTEMBACKDROP_TYPE = 38`，`SupportsMica` 校验 `Build >= 22621`；窗口背景按能力分两条路（`MainWindow.cs:69-76`） |
| Win11 圆角 | ✅ | `DWMWA_WINDOW_CORNER_PREFERENCE = 33` 设为 2（ROUND） |
| 圆角三档 4/8/12 | ✅ | `Radius.Control` / `Radius.Card` / `Radius.Layer` |
| 4px 间距基数 | ✅ | `Space.4/8/12/16/20/24/32/40` |
| 字体回落链 | ✅ | `Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI` + `Font.Display` / `Font.Mono` |
| 等宽数字对齐 | ✅ | `Font.Mono = Cascadia Mono, Consolas, …` |
| hover 抬升用 `RenderTransform` 而非 `Margin` | ✅ | `CardShell` / `StatShell` 用 `TranslateTransform`；`DESIGN-SPEC §5.2` 的坑已规避 |
| 列表项不抬升 | ✅ | `ListOptionItem`（32px）/ `TableRowItem` 只换背景 |
| `DropShadowEffect` 只在 hover 时启用 | ✅ | 触发器内切换；`x:Shared="False"` 防串扰 |
| 深色下强调色按钮文字反转 | ✅ | `Color.Accent.Fg` 深色 `#1B1B1B` / 浅色 `#FFFFFF` |
| **导航选中态 3px 强调色竖条 + 半透明底** | ✅ | `ListOptionItem` 模板内的 `Bar`（3×16，`RadiusX=1.5`，`Fill=Brush.Accent`）+ 选中底 `Grad.NavSelected`（强调色 18%→5%）。**这一项曾经缺失，已在 `dc39dfa` 补上** —— `UI/QA-theme-single-track.md` 里记录的 m1 遗留项已经过时，文档需同步 |
| 分段控件（内嵌槽 + 选中项白底 + 卡片阴影） | ✅ | `Segmented` / `SegmentItem` |
| `ProgressBar` 高 4 + 圆角槽 + 不确定态扫描动画 | ✅（能力齐备） | 模板里 `Scan` 层 + 三个 `GradientStop` 的 `Offset` 动画（1.2s 循环） |
| PerMonitorV2 + `WM_DPICHANGED` 响应 | ✅ | csproj 单点声明 + `MainWindow.ApplyDpiChanged` 按系统建议 RECT 重排 |
| 焦点可见（2px 强调色轮廓） | ✅ | `SegmentItem` / `NavItem` 有 `FocusRing` 触发器；`IsKeyboardFocused` 驱动 |
| 卡片不套卡片 | ✅ | 逐一核对了 4 个页面的卡片层级 |
| `Pill` 规格（11px 600 / 圆角 9 / 12% 语义底） | ✅ | 令牌齐备且被引用 |
| 键帽规格（34px / 2px 下边框） | ✅ | `Size.KeyCap=34` + `Thickness.Key=1,1,1,2` |
| 窗口几何记忆 + 多屏校验 | ✅ | `WindowStateService` 用 1/4 面积可见性判断 |

## 6.2 不符合 / 缺失的部分（14 项）

| # | 规范条目 | 现状 | 整改 |
|---|---|---|---|
| **UI-01** | §3.4「外部工具区每行带状态 pill（已就绪/缺失）」+ 副说明写清「缺了会怎样」 | ❌ **状态文字永不显示**（B01，幽灵控件）；pill 正常 | 补 `grid.Children.Add(statusText)`（同 B01） |
| **UI-02** | §3.4「强调色提供『跟随系统』+ 三个预设色块」 | ⚠️ 三个预设色块 ✅，但副说明写「选择预设，**或在下方输入 #RRGGBB**」——**根本不存在输入框** | 二选一：补一个 `#RRGGBB` 输入框（带校验），或删掉这半句文案 |
| **UI-03** | §3.1「准确模式缺 OpenCV 时，选中后在说明行提示『未安装 OpenCV，已回退快速模式』，**不禁用控件、不弹窗**」 | ❌ 说明文字是**静态**的：`Fluent.Row("识别模式", "准确模式需要 Python + OpenCV，未就绪时自动回退快速模式", _mode)`，不随实际探测结果变化 | 改为动态：`_context.Python.Found == false` 时说明行显示「未检测到 Python，将使用快速模式」并染警告色 |
| **UI-04** | §3.3「权限提示条…右侧『以管理员重启』——**不静默降级**」 | ❌ `Fluent.InfoBar("info", "当前以标准权限运行…", null)` —— **`action` 传 null，没有按钮** | 补「以管理员重启」按钮（`Process.Start` + `runas` verb + 退出当前实例） |
| **UI-05** | §3.2「顶部环境提示条…（可关闭，本次会话内不再出现）」 | ⚠️ 有「去设置」按钮 ✅，但**不可关闭** | 给 `InfoBar` 加右侧关闭按钮 + 会话内标记 |
| **UI-06** | §3.1「**空状态**：表格区显示『尚未扫描。选择目录后点击「扫描」』，不使用插画」 | ❌ 表格空时是**纯空白**（`ItemsSource` 未设置，无空态文案） | 表格区叠一个空态 `TextBlock`，`ItemsSource.Count == 0` 时可见 |
| **UI-07** | §4「`InfoBar` 左侧 **16px 图标**」 | ⚠️ 用的是文字符号 `i` / `!` / `×`（`Fluent.cs:360`），而 `Icons.xaml` 里已定义 `Geo.Icon.Warn` 且**完全未被使用** | 用 `Fluent.Icon("Geo.Icon.Warn", …)` 替换文字符号；顺便给 `Geo.Icon.Brand` / `Geo.Icon.ResolveDivider` 找去处或删除 |
| **UI-08** | §5.3「所有控件有 `AutomationProperties.Name`（**图标按钮必须**）」 | ❌ 全仓只有 **1 处**（`SettingsView.BuildSwatch` 的 `"强调色 " + hex`）。导航项、拖放区、绑定/移除/录制按钮、选窗弹层全部缺失 | 补全；对导航项还要设 `AutomationProperties.HelpText` 与 `AutomationProperties.ItemType` |
| **UI-09** | §5.3「Tab 顺序：页头操作 → 主内容 → 侧栏，与视觉顺序一致」 | ❌ 侧栏 `navBorder` 在 `shell.Children` 中**先于** `_contentHost` 添加（`MainWindow.cs:153` vs `:158`），WPF 默认按视觉树顺序 → Tab 先走侧栏，与要求相反 | 显式设置 `KeyboardNavigation.TabIndex`（侧栏 = 10，内容区 = 0），或调整 `Children` 顺序 |
| **UI-10** | §4「`Toast`…2.6s 自动消失」 | ❌ 实际 **3.2s**（`MainWindow.cs:208`），而令牌 `Motion.Ms.ToastHold = 2600` **0 引用**；且**无淡出动画**（直接 `Remove`） | 改为读 `Motion.Ms.ToastHold`；补 300ms `Opacity` 淡出（用 `Motion.Duration.Toast`） |
| **UI-11** | §4「`ProgressBar`…不确定态用循环扫描动画」 | ⚠️ 模板能力齐备（见 6.1），但两个 View **从未设 `IsIndeterminate = true`** —— 扫描阶段（无法预估进度）显示静止的 0% | `OnPreview` 开始时 `_progress.IsIndeterminate = true`，整理/转换开始时复位为 `false` |
| **UI-12** | §1.5「统计块 Stat…hover 抬升 -2px + 阴影升到 `--shadow-lift` + 描边染 34% 强调色」 | ⚠️ `StatShell` 存在且被引用，但需确认 hover 触发器是否与 `CardShell` 同规格（`Lift.Card` 令牌 0 引用，说明抬升值是写死的） | 统一改用 `Lift.Card` 令牌 |
| **UI-13** | §5.3「文本缩放到 200% 不截断（**禁固定高度**）」 | ❌ 4 处固定高度：`_log.Height=132`、`_table.Height=180`、`_bound.Height=160`、`_drafts.Height=240` | 改 `MinHeight` + 让卡片自然增高；或改用 `Grid` 的行高（`Auto` + `Star`） |
| **UI-14** | §2「导航规则…侧栏在窄窗口下**可折叠为图标**」 | ❌ 未实现（`MinWidth=900` 硬扛） | 加折叠按钮 + `Width` 动画（用 `Motion.Duration.Normal`）；或明确把这条从设计规范里移除 |

## 6.3 设计规范自身的漂移（文档需同步）

| 位置 | 文档说法 | 实际 | 建议 |
|---|---|---|---|
| `README.md` | Light/Dark「各 70 个 Key」 | 各 **72** 个 | 让 `build.ps1` 把 Key 数量写进 `build-report.txt`（已写 Tokens 数量，补 Light/Dark） |
| `README.md` | 「`Fluent.cs` 595 → 471 行」 | 实际 **588** 行 | 同上：行数由脚本生成 |
| `README.md` | 「`src/MediaTools.App/Themes/` 下**五个**资源字典…索引 0–3」 | 实际 **6 个文件 / 5 个字典**（含 `Icons.xaml`，索引 4） | 补 `Icons.xaml` 说明 |
| `ThemeLoader.cs` 注释 | 「**四个**字典是否已挂上」 | 实际 5 个（`IndexIcons = 4` 常量存在但无注释说明） | 同步注释 |
| `ThemeLoader.cs` | `IndexIcons` 常量 0 引用 | 保留但不注释会被误读 | 要么在 `Attach` 注释里说明索引 4，要么删 |
| `UI/QA-theme-single-track.md` | m1「导航选中态无 3px 强调色竖条」列为遗留项 | **已在 `dc39dfa` 修复**（`ListOptionItem` 模板内有 `Bar`） | 关闭该项，避免后续重复投入 |
| `UI/DESIGN-SPEC.md` §5.1 | 资源字典只列 5 个（无 `Icons.xaml`） | 实际 6 个文件 | 补 `Icons.xaml` |
| `UI/DESIGN-SPEC.md` §1.5 | `--shadow-card` 浅色 `0 1px 2px rgba(0,0,0,.14), 0 0 2px rgba(0,0,0,.06)` | `Shadow.Card` 是 `BlurRadius=3 / ShadowDepth=1 / Opacity=0.20` 单层 | 统一为单层表述，或补第二层 |
| `UI/DESIGN-SPEC.md` | 「约束：WPF / **net48** 实现」 | 实际 `net10.0-windows` | 更新约束章节（已由主题层单轨化轮次改掉，但规范未同步） |

## 6.4 Win11 观感的最后一块拼图：自定义标题栏

`Tokens.xaml` 里有一批**专为自定义标题栏准备、但全部未被引用**的令牌与几何：

```
Size.TitleBarHeight = 48          0 引用
Size.IconButtonWidth = 44         1 引用（只被 ButtonIcon 样式引用，而 ButtonIcon 也无人用）
Size.IconButtonHeight = 40        同上
Radius.Mark = 5                   0 引用（标题栏品牌 mark）
Geo.Icon.Brand                    0 引用（品牌方块内的三横线）
ButtonIcon / ButtonClose 样式      0 引用
```

**这说明设计阶段规划了「Mica 标题栏 + 品牌 mark + 最小化/关闭按钮」，实现阶段没做**。当前用的是 WPF 默认标题栏。

Win11 原生应用（设置、文件资源管理器、画图）的观感**很大程度来自自定义标题栏**：Mica 延伸到标题栏、品牌图标、无边框的图标按钮、深色标题栏随主题切换。既然令牌、图标、样式都已就绪，补齐成本很低：

```xml
<!-- 建议新增 App/Shell/MainWindow.xaml 里的标题栏部分 -->
<Grid Height="{DynamicResource Size.TitleBarHeight}"
      MouseLeftButtonDown="OnTitleBarDrag">
  <StackPanel Orientation="Horizontal" Margin="16,0">
    <Path Data="{DynamicResource Geo.Icon.Brand}" Width="16" Height="16"
          Stroke="{DynamicResource Brush.Text.Primary}"/>
    <TextBlock Text="素材工作台" Margin="8,0,0,0" VerticalAlignment="Center"
               Style="{DynamicResource Text.CardTitle}"/>
  </StackPanel>
  <StackPanel Orientation="Horizontal" HorizontalAlignment="Right">
    <Button Style="{DynamicResource ButtonIcon}" Content="—" AutomationProperties.Name="最小化"/>
    <Button Style="{DynamicResource ButtonIcon}" Content="□" AutomationProperties.Name="最大化"/>
    <Button Style="{DynamicResource ButtonClose}" Content="✕" AutomationProperties.Name="关闭"/>
  </StackPanel>
</Grid>
```

配套：`WindowChrome`（`CaptionHeight` = 48、`GlassFrameThickness` = 0、`ResizeBorderThickness` = 4）+ `WindowChrome.IsHitTestVisibleInChrome` 处理按钮命中。

---

# 维度七 · 重构前后的具体变化（对比呈现）

> 「重构前」= 当前 HEAD 实测；「重构后」= 本报告方案全部落地后的目标状态。

## 7.1 结构变化

| 结构维度 | 重构前 | 重构后 | 变化 |
|---|---|---|---|
| 工程数 | 3（Core / Modules / App） | **4**（Core / UI / Modules / App / Tests → 实际 5 个） | 新增 `MediaTools.UI`、`MediaTools.Tests` |
| `Core` 的 UI 依赖 | 引用 WPF **+** WinForms；含 `Fluent`（588 行 UI 工厂）、DWM P/Invoke、`Screen.AllScreens` | 引用 **零 UI 框架**；只留路径/日志/进程/设置/自启 | `Core` 可被 CLI、测试工程、未来服务端复用 |
| 依赖方向 | `App → Modules → Core` ✅ 但 `Core` 内含 UI | `App → UI → Core`、`App → Modules → Core` | 单向且分层语义清晰 |
| 最大 C# 文件 | `Win32.cs` 1,172 行 | `NativeMethods.cs` ~300 行（只放 DllImport） | **-74%** |
| 最大 XAML 文件 | `Controls.xaml` 1,226 行 | `Controls/ListView.xaml` ~200 行 | **-84%** |
| 超过 400 行的文件 | **10 个** | **0 个** | — |
| 文件总数（C# + XAML） | 38 | ~72 | 平均单文件从 324 行降到 170 行 |
| `Modules` 内部结构 | Sorter/Resolve 平铺，BossKey 分层 | 三个子域**统一**分层（Scanning/Probing/Layout/Reporting 等） | 一致性 |
| View 的构造方式 | C# 手搓视觉树（1,601 行） | XAML 声明 + ViewModel（~700 行） | **-56%** |
| 页面创建时机 | 启动时 4 个 View 全部 eager 构造 | `Lazy<UIElement>`，首次显示才构造 | 启动工作量 **-75%** |
| View 与主窗口的耦合 | 8 处 `MainWindow.Instance.*` 反向调用 | 通过 `INotificationHost` / `INavigationHost` 接口注入 | 可独立实例化与测试 |
| 热键常量归属 | 3 处各自定义（`MainWindow` / `Win32` / `BossKeyService`） | 单点 `ShellMessages` + 注入 | 消除歧义 |
| 死代码 | **761 行**（占 Modules 16.3%） | 0 | — |
| 冗余 `using` | 237 行（9 个文件各 29–30 行） | 0（`.editorconfig` + IDE0005 门禁） | — |

## 7.2 可读性变化

| 可读性维度 | 重构前 | 重构后 | 具体例子 |
|---|---|---|---|
| **单文件职责数** | `SorterView.cs` 一个文件承担 **6 个职责**（布局 180 行 + 设置读写 40 + 文件夹选择 15 + 任务编排 85 + 日志/Toast 30 + 表格/拖放构造 120） | 布局进 XAML，状态与命令进 ViewModel，code-behind 只留拖放事件（~100 行） | 改一个间距不再需要读懂 480 行 C# |
| **跨文件契约的可见性** | `Fluent.Stat` 与 `SorterView` 靠**位置索引**约定：`((StackPanel)card.Child).Children[1]` | `StatCard { Border Root; TextBlock Value; }`，编译期可见 | 契约破坏从「静默拿到 null」变成「编译错误」 |
| **命名是否表达职责** | `Fluent.Text` / `Fluent.StyleXxx` / `Fluent.Card` 混在一个类；`MediaCategory` 是 `const string` 类 | `StyleKeys` + `FluentText` / `FluentCard` / …；`enum MediaOrientation` | 从「Fluent 是什么」到「FluentCard 是卡片的 C# 工厂」 |
| **注释可信度** | 6 处注释与实现相反（B13/B22/B01 + README 4 处数字漂移） | 注释只描述当前行为；数字由 `build.ps1` 生成 | 读者不再需要「先怀疑注释」 |
| **注释的可读性** | 类注释第一段是 15 行「改造前如何如何」；散布「Bug 1 / 约定 13 / T15 / 决策 A」等外部编号 | 第一段是「现在做什么」；历史进 CHANGELOG | 新成员上手时间下降 |
| **核心算法的可理解性** | `Win32.ScoreWindowMatch`（权重 80/45/25/20/10）**零注释**；阈值 45/25 散落 4 处 | `WindowMatchPolicy` 单点定义 + 注释说明权重含义与阈值取舍 + 单测 | 调参不再靠猜 |
| **单文件前置噪声** | 每个 BossKey 文件前 29–30 行是复制来的 `using` 块（其中 20+ 个未使用） | 3–6 行精确 `using` | 打开文件第一屏就能看到代码 |
| **一致性** | 5 种错误处理风格并存；3 种「Models」命名；`#region` 策略不一 | 统一错误处理矩阵 + 按职责命名的目录 + 统一 region 策略 | — |

## 7.3 维护性变化

| 维护性维度 | 重构前 | 重构后 | 量化 |
|---|---|---|---|
| **改一处要动几个文件** | 改「导航项内边距」要同时改 `ListOptionItem`（硬编码 `12,6`）与死样式 `NavItem`（令牌 `Padding.NavItem`），且令牌值还是错的 | 只改 `Padding.NavItem` 令牌 | 1 处 vs 2–3 处 |
| **设计令牌的真实性** | 21 个令牌 **0 引用**（`Lift.*` 全套、`Padding.Page`、`Size.NavWidth`…）；C# 侧硬编码值甚至与令牌**不一致**（`Padding.Page=24,8,24,32` vs 实际 `0,0,24,32`） | 令牌是**唯一**来源，C# 通过访问器读；不一致会被测试抓到 | 令牌有效率从 ~76% → 100% |
| **死样式/死代码的干扰** | 22 个无人引用的样式 + 761 行死代码，其中 `BossKeyState.EnsureDefaults()` 长得像「配置迁移入口」但是假的 | 0 死样式 / 0 死代码 | 读者不再被误导 |
| **回归安全网** | **0 个测试**；重构只能靠「编译 + 手动点 20 项联调清单」 | **~60 个单元测试**覆盖 15 个纯逻辑目标；`build.ps1` 自动跑 | 关键 bug（双重前缀、进度解析、颜色解析、Clone 漏字段）被锁死 |
| **缺陷修复的可验证性** | B01/B04/B07 这类「静默无效」缺陷只能靠肉眼发现 | 补测试后，`ReviewCount` 统计、进度解析、颜色回落在 CI 里自动验证 | — |
| **构建门禁** | 编译 + 主题 Key 校验（2 项） | 编译 + 主题 Key 校验 + 单元测试 + 代码风格（`EnforceCodeStyleInBuild`）+ 分析器（5 项） | 门禁强度 ×2.5 |
| **新页面/新模块的成本** | 需要：改 `MainWindow`（加导航项 + 注册页面）、改 `AppContext`（加服务）、可能改 `Fluent`（加工厂方法） | 加一个 `Views/Xxx/` 目录 + 一个导航注册点；`Fluent` 不再增长 | 触碰的共享文件从 3 个降到 1 个 |
| **UI 改版成本** | 改布局要重编译（含 UAC 提权）并重启；无热重载 | XAML 热重载；样式 Key 错误编译期发现 | — |
| **启动感知** | 最坏 16s（外部工具同步探测）；4 个页面全量构建 | < 200ms 可交互（探测异步化 + 页面 Lazy 化） | — |
| **维护者上手成本** | 需先弄清：哪 761 行是死的、哪些注释是错的、令牌是不是真的、`MainWindow.Instance` 为什么能反向调 | 每一类都有单一答案 | — |

## 7.4 缺陷修复的前后对照（可验证）

| 缺陷 | 重构前行为 | 重构后行为 | 验证方式 |
|---|---|---|---|
| B01 工具状态文字 | 设置页看不到「已就绪 / 缺失」，但代码在勤快地写它 | 三行状态文字正常显示，颜色 + 文字双重提示 | 打开设置页目视；补 UI 测试断言 `statusText.IsVisible` |
| B02 非法强调色 | `settings.json` 写入 `"CustomAccentColor": "red"` → 启动闪退 | 回落默认强调色 + `WARN` 日志，正常启动 | 单测：`TryParseHex("red") == false`；手工改 settings.json 重启 |
| B03 标题累积污染 | 扫 5 次 → `"  └   └   └   └   └ 片段1"` | 永远只加一个前缀（展示层计算） | 连点 5 次「重新扫描」目视；单测断言 `DisplayTitle` 幂等 |
| B04 Review 统计 | 恒为 0 | 等于实际需人工确认的文件数 | 单测：构造含探测失败的输入，断言 `ReviewCount == N` |
| B06 异常卡死 | 后台抛异常 → 按钮永久灰、无日志 | 捕获 + 记 `Error` + `finally` 恢复 UI，Toast 提示失败 | 注入异常（临时让 `Scan` 抛）验证 UI 可恢复 |
| B07 取消 | 无取消按钮，`_cancelRequested` 恒 false | 有取消按钮，点击后 200ms 内终止并返回「已取消。」 | 手动点取消；或删掉整条链路 |
| B08 录制泄漏 | 录制中切页 → 所有按键被吞 | 切页/失焦自动结束录制 | 录制中切页，验证 Enter/Tab 恢复正常 |
| B09 启动阻塞 | 最坏 16s 白屏 | < 200ms 出窗口，版本号异步补齐 | 用一个会 hang 的假 `python.exe` 验证 |
| B12 死代码 | 761 行死代码，含假的 `EnsureDefaults` | 0 | `dotnet build` 0 警告；全仓引用计数复核 |
| B13 `KillTree` | 只杀主进程，孙子进程残留 | `Kill(entireProcessTree: true)` | 用会 spawn 子进程的脚本验证 |
| B19 `MediaCategory` | 拼错 `"horizonal"` 编译期无感 | `enum` 拼错 = 编译错误 | 故意拼错，验证编译失败 |

## 7.5 性能前后对照（可测量）

| 场景 | 重构前 | 重构后（预期） | 主要手段 |
|---|---|---|---|
| 冷启动到可交互 | 300ms – **16s**（取决于 `python --version` / `ffprobe -version` 是否挂起） | **< 200ms** | P01 探测异步化 + 超时 8000→500ms |
| 首次显示某页面 | 4 个页面全部已构建（启动时一次性付出） | 只构建当前页（Lazy） | S4 |
| 页面切换 | 50–150ms（重建视觉树 + ListView 虚拟化重算）+ 可见抖动 | **< 5ms**（切 `Visibility`） | P11 |
| 扫描 10,000 个视频（快速模式） | 5–20 分钟（每文件一个 ffprobe 进程） | **1–3 分钟** | P03 改 Media Foundation / 批量探测 |
| 老板键重绑（10 条记录 / 60 窗口） | ~1–3s（600 次窗口属性读取） | **~100ms** | P02 一次枚举 + 内存匹配 |
| 32 并发扫描时的日志开销 | 全局锁串行化，每条日志一次开/关文件 | 下降 **90%+** | P04 单例 writer + 异步队列 |
| 日志密集时 UI 帧率 | 个位数（每行一次布局 + 滚动） | **~60fps** | P09 100ms 合并刷新 |
| 设置页「指定」外部工具 | 1–3s（全递归 + 同步版本探测） | **< 100ms** | P10 |
| 选窗弹层打开（200 个窗口） | 200–500ms（预构造 200 个 Grid） | **< 50ms** | P12 ItemTemplate + 虚拟化 |
| 恢复 N 个进程的静音 | N 次完整 COM 初始化 | **1 次** | P14 |

---

# 附录 A · 五个维度的结果汇总

| 维度 | 关键结果 |
|---|---|
| **一 · 结构与依赖** | 三层分层与依赖方向**正确**；但 `Core` 实际是 UI 基础层（含 588 行 `Fluent`、DWM P/Invoke、WinForms 依赖）；`Fluent` 是上帝类；4 个 View 全部 eager 构造且通过 `MainWindow.Instance` 反向耦合；热键常量 3 处各自定义 |
| **二 · 缺陷** | **22 项**：P0 三项（幽灵控件 B01、非法强调色启动崩溃 B02、标题累积污染 B03）；P1 八项（Review 恒 0、扫描/预览重复、异常卡死、取消不可达、录制按键泄漏、启动阻塞、Clone 丢字段、静音粒度错配）；P2 十一项（761 行死代码、`KillTree` 名不符实、设置写入非原子、隔离文件堆积、Python 探测全递归、schtasks 重定向不读、elevated 硬编码、常量冒充枚举、匹配阈值散落、消息常量重复、注释与实现相反） |
| **三 · 性能** | **19 项**，三项收益显著：启动同步外部进程（最坏 +16s）、老板键重绑 O(记录×窗口)（1–3s → 100ms）、ffprobe 每文件一进程（5–20min → 1–3min）；其余覆盖日志串行化、目录枚举、锁粒度、UI 刷新、COM 复用、线程池饥饿等 |
| **四 · 代码规范** | 命名整体合规但存在常量冒充枚举 / 上帝类命名 / 三套 "Models"；**格式最大问题是 9 个文件各带 29–30 行复制来的 using（237 行）**；注释是本项目最大资产（大量「为什么」）也是最大负债（6 处与实现相反）；**错误处理五种风格并存**，`AppLog` 5 个重载硬编码模块名；**21 个设计令牌 0 引用、22 个死样式**，C# 侧硬编码值与令牌不一致 |
| **五 · 拆分与模块化** | 已无「几千行单文件」（原 3,698/2,212/1,820 行 god file 已拆掉）；当前 10 个文件超 400 行。方案：`Fluent` → 8 文件、`Win32` → 7 文件（含 `NativeMethods` 纯声明层）、两个巨型 XAML → 18 文件（**Light/Dark 禁止拆**）、View 迁 XAML+MVVM（1,601 → ~700 行）、新增 `MediaTools.UI` 与 `MediaTools.Tests`（~60 个单测覆盖 15 个目标） |
| **六 · UI / Win11 规范** | 已符合 20 项（强调色跟随、Mica、圆角、抬升规则、3px 导航竖条、深色文字反转、PerMonitorV2…）；**14 项不符合**（状态文字不显示、权限提示条缺按钮、空状态缺失、InfoBar 用文字符号而非图标、`AutomationProperties.Name` 几乎全缺、Tab 顺序反了、Toast 3.2s vs 规范 2.6s 且无淡出、不确定态进度未启用、4 处固定高度、侧栏不可折叠、自定义标题栏未实现）；另发现设计规范文档自身 **9 处漂移**（含 QA 文档里已修复的 m1 未关闭） |

# 附录 B · 建议执行顺序（按「风险 × 收益」排序）

| 阶段 | 内容 | 预估工作量 | 风险 |
|---|---|---|---|
| **P0 立刻** | 修 B01 / B02 / B03（三个 P0）；把 `DispatcherUnhandledException` 订阅提到 `MainWindow` 创建之前 | 0.5 天 | 低 |
| **P0 立刻** | 修 B06（异常卡死）+ B08（录制按键泄漏）—— 这两个是「用户会骂人」的级别 | 0.5 天 | 低 |
| **P1** | 删死代码 761 行（B12）+ 删冗余 using 237 行；`build.log` 编码（B27） | 0.5 天 | 低（纯删除） |
| **P1** | 修 B04 / B05 / B07（三个「半成品」，需要产品决策：取消做不做、扫描/预览怎么分） | 1 天 | 低 |
| **P1** | 加 `.editorconfig` + `Directory.Build.props` + `MediaTools.Tests`（先写 15 个目标的测试） | 2 天 | 低 |
| **P2** | 修 B09（启动阻塞）+ P01/P02/P03 三个性能热点 | 2–3 天 | 中（P03 换探测方式需回归） |
| **P2** | 修 B10–B26 其余缺陷 + N5 令牌对齐（21 个令牌接线，删 22 个死样式） | 2–3 天 | 中（视觉回归） |
| **P3** | 拆分 A / B / C（`Fluent`、`Win32`、两个巨型 XAML） | 3–5 天 | 中 |
| **P3** | 新建 `MediaTools.UI`，把 UI 从 `Core` 剥离；抽 `INotificationHost` / `INavigationHost` | 3 天 | 中 |
| **P4** | View 逐页迁 XAML + MVVM（Sorter → Resolve → BossKey → Settings） | 8–12 天 | 中高（每页独立提交 + 回归） |
| **P4** | UI 合规 14 项（含自定义标题栏） | 3–5 天 | 低 |
| **收尾** | 同步 9 处文档漂移；关闭 QA 文档里的 m1；把 Key 数量/行数改为脚本生成 | 1 天 | 低 |

---

*本报告基于 HEAD `f6db349` 全量源码分析，所有代码定位均可在对应文件的行号处复核。*
