# 素材工作台（MediaTools）

把 **素材工作台（剪映转达芬奇）**、**视频素材整理器**、**老板键** 三个 Windows 桌面工具合并成一个应用。
UI 按 `..\MediaTools-UI\DESIGN-SPEC.md`（Win11 Fluent 原生 + 强调色跟随系统）实现。

> **本轮变更（主题层单轨化）**：样式来源从「两套并行的真相」收敛为轨 A 一套，
> 构建链从 .NET Framework 的 C# 5 编译器换成 `dotnet publish`。
> 详见 `..\MediaTools-UI\IMPL-theme-single-track.md`。
>
> 其后又经历两轮改造：**方案 A**（8 项 C# 定向性能优化，前后基线见
> `tools/perf-baseline/`，结果见 `docs/PERF-IMPL-RESULT.md`）与**拆弹批**
> （删死代码、统一规范、补高对比度与键盘焦点环，报告见 `docs/REFACTOR-REPORT.md`）。
>
> **最近一轮（2026-10-19）**：Win11 Fluent 全面重构 —— 材质层级、浮层与系统对话框、
> 沉浸式标题栏、导航图标体系。审计清单见 `docs/FLUENT-AUDIT-2026-10-19.md`，
> 改造报告见 `docs/FLUENT-REFACTOR-2026-10-19.md`，架构红线见 `docs/FLUENT-REFACTOR-CONTRACT.md`。

---

## 零、直接运行（推荐，无需安装任何东西）

**[⬇ 下载最新版](https://github.com/Dylan-1107/MediaTools/releases/latest)**
（`MediaTools-1.0.0-win-x64.exe`，72 MB）

```
下载 → 双击
```

> 仓库是 **private**，下载页需要先登录有权限的 GitHub 账号。

**不需要装 .NET、不需要装 Python、不需要改配置。** 这个 exe 是 self-contained
单文件发布（自带 .NET 10 运行时 + WPF，压缩后约 72 MB），拷到任何 64 位
Windows 10/11 上双击即可运行。

启动时会弹一次 **UAC 提权**（`requireAdministrator`）—— 这是功能需要：
老板键要控制管理员级窗口、跨进程隐藏托盘图标。拒绝提权则无法启动。

首次运行会自己在 `%APPDATA%\MediaTools\` 建配置与日志目录，不写注册表、
不写系统目录；卸载时删掉 exe 和这个目录即可。

### 可选增强（不装也能用，只是相关功能降级）

| 组件 | 影响的功能 | 缺失时的表现 |
|---|---|---|
| Python 3.10+ | 素材整理「准确模式」、剪映草稿转换 | 自动回退到快速模式（读容器头）；转换不可用并在界面提示 |
| OpenCV (`cv2`) | 准确模式的画面方向检测 | 同上，日志写明原因 |
| ffprobe | 读取宽高 / 旋转 / 源时间码 | 视频列显示「无法识别」 |

Python 与 ffprobe 都可以在**设置页**里手动指定路径，不一定要进 PATH。

---

## 一、怎么跑起来

### 构建

```powershell
cd C:\Users\Administrator\WorkBuddy\软件开发\MediaTools
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本会依次做四件事：

1. `dotnet build MediaTools.sln -c Release --no-incremental` —— **全量编译**。
   `--no-incremental` 是必须的，不是优化选项：增量构建遇到「输出比输入新」
   会整段跳过 CSC，于是汇报「0 个警告」—— 明明代码里有几十条。带上它，
   分析器与 IDE 风格规则（IDE0005 冗余 using / CA 规则）的诊断才会真正产出，
   警告不再假绿。代价是构建从约 1s 涨到约 5s，作为门禁值得。
2. 跑 `tools\verify-theme-keys.ps1` —— 校验 `Light.xaml` 与 `Dark.xaml` 的 `x:Key`
   集合严格一一对应（不一致就报错并以非零码退出）
3. `dotnet publish` 单文件到 `dist\`
4. 生成 `dist\VERSION.txt` 与 `dist\build-report.txt`

产物：

```
dist\素材工作台.exe       单文件可执行（self-contained，约 72 MB）
dist\Scripts\*.py         3 个 Python 脚本（剪映解密 / XML 生成 / 素材分类）
dist\VERSION.txt          版本 / SDK / 大小 / SHA256
dist\build-report.txt     构建报告（含主题 Key 校验结果）
```

> **构建**需要 .NET 10 SDK（最近一次用 10.0.402）。没装：`winget install Microsoft.DotNet.SDK.10`。
> 构建机要 SDK，**运行机不需要任何运行时** —— 这正是默认 self-contained 的目的。
>
> 默认自带运行时（约 72 MB）。要瘦身版（约 0.7 MB，目标机器需装 .NET 10 Desktop Runtime），
> 构建时加 `-FrameworkDependent` 开关即可。
>
> 只编译不发布：`dotnet build MediaTools.sln -c Release`（产物在 `src\*\bin\`，主题字典同样完整）。

### 已被停用的旧构建方式

`tools\archive\legacy-csharp-compiler.ps1.txt` 是上一版的构建脚本，改扩展名为 `.txt` 就是为了防止误执行。

它**不是过时，是有害**：它走 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
（C# 5 编译器），**完全不处理 XAML** —— 产物里没有任何 BAML。而 `ThemeLoader` 用
`pack://application:,,,/{程序集名};component/Themes/{file}` 加载主题字典，
找不到 BAML 就**启动即崩**。

实测对比（下列 0/5、5/5 为改造时验证；此后主题字典拆为子目录分片，运行时仍合并为 5 个字典）：

| 产物 | `themes/*.baml` 命中 |
|---|---|
| 旧脚本产物 `素材工作台.exe` | **0 / 5** |
| 新脚本产物 `素材工作台.exe` | **5 / 5** |

所以上一版 README 里「源码刻意保持了 C# 5 语法」这句话已经不成立：
源码是 C# 12（`LangVersion=latest`），当年为了迁就那个编译器才压制了写法，
现在没有这个约束了。

### 外部依赖

| 依赖 | 用途 | 缺失时 |
|---|---|---|
| Python 3.10+ | 准确模式抽帧（OpenCV）、剪映草稿解密与 XML 生成 | 准确模式自动回退元数据判定；转换不可用。设置页可手动指定 `python.exe` |
| OpenCV (`cv2`) | 准确模式画面方向检测 | 同上，静默降级并在日志写明原因 |
| ffprobe | 读取宽高 / 旋转 / 源时间码 | 时间码留空，视频列"无法识别"。设置页可指定 |
| 剪映 | 解密新版加密草稿 | 加密草稿转换失败 |

零第三方 NuGet 包，只依赖 WPF 与 Windows Forms 两个框架引用。

---

## 二、使用说明

启动后左侧是导航（可点标题栏的 ☰ 收成 64px 图标栏），右侧是当前页面。

### 1. 素材整理

按**画面方向**归类视频、按**后缀**归类图片，默认保留原素材。

1. 把素材文件夹拖进虚线框，或点「浏览…」选目录；
2. 识别模式：**快速（元数据）** 读容器头，秒级；**准确（抽帧）** 调 Python + OpenCV 抽帧判断，慢但能处理旋转/异常封装的素材；
3. 分组方式：自动识别日期文件夹 / 整个选中目录一组 / 按日期分组；
4. 三个按钮的语义不同，别混用：
   - **扫描** —— 只读枚举 + 统计，不写任何文件；
   - **预览** —— 扫描 + 生成 CSV 报告，让你先看到「会复制到哪」，但不复制；
   - **开始整理** —— 真正执行复制/移动（原素材默认保留）。
5. 长任务可随时点「取消」。

结果分组形如 `2667横版素材`、`2667arw`（日期 + 方向 / 后缀）。

### 2. 时间线转换

把剪映草稿转成达芬奇可导入的 XML。

1. 「浏览…」选剪映草稿根目录（默认位置通常在 `C:\Users\<你>\AppData\Local\JianyingPro\User Data\Projects\com.lveditor.draft`）；
2. 列表里选一条时间线 → 「转换所选时间线」；
3. 输出 XML，在达芬奇里 `文件 → 导入 → 时间线` 导入。

> 变速 / 转场 / 蒙版 / 滤镜 / 贴纸 / 文字样式无法转成 XML，会以标记形式保留（见「已知限制」）。
> 新版加密草稿需要装剪映本身来解密。

### 3. 老板键

1. 点「录制快捷键」，按下组合键（如 `Ctrl+Alt+H`）；
2. 点「绑定当前前台窗口」，或「从窗口列表选择」挑一个窗口；
3. 之后按快捷键即可**隐藏 / 恢复**该窗口，隐藏时自动暂停媒体播放；
4. 「退出保护」三个开关控制异常退出时的恢复行为。

### 4. 设置

| 分组 | 内容 |
|---|---|
| 外观 | 主题（跟随系统 / 浅色 / 深色）、是否跟随系统强调色、三个预设色块 + 自定义 `#RRGGBB` |
| 启动 | 开机自启（走计划任务，**不会再弹 UAC**）、启动后最小化到托盘、关闭窗口退到托盘 |
| 外部工具 | Python / ffprobe / ffmpeg 的路径与状态，可手动「指定」 |

### 托盘与快捷键

- **双击**托盘图标：显示主窗口；
- **右键**托盘图标：显示素材工作台 / 隐藏·恢复绑定窗口 / 退出；
- 关闭窗口默认退到托盘（可在设置里改），从托盘「退出」才会真正结束进程；
- 全局快捷键由老板键页录制，不占用其它程序已注册的组合。

### 数据放在哪

```
%APPDATA%\MediaTools\settings.json     所有设置（含老板键绑定）
%APPDATA%\MediaTools\logs\YYYY-MM-DD.log  运行日志
```

设置损坏会自动隔离并回落默认值；想恢复出厂设置，删掉 `settings.json` 重启即可。

---

## 三、项目结构

```
MediaTools/
├─ build.ps1                      构建入口（全量编译 + 校验 + publish）
├─ .editorconfig                  代码风格约定（IDE 规则，构建期生效；只提示不阻断）
├─ Directory.Build.props          三个 csproj 的公共编译期属性（框架 / 分析器 / Nullable）
├─ MediaTools.sln + 3 个 csproj   目标框架 net10.0-windows
├─ assets/app.ico
├─ tools/
│  ├─ verify-theme-keys.ps1       主题 Key 一致性校验（由 build.ps1 自动调用）
│  ├─ perf-baseline/              性能基线采集器（改造前后各跑一次做 diff）
│  │  ├─ Program.cs               采集启动 / 探测 / 日志 / 查找 / 设置 / 窗口等场景耗时
│  │  ├─ PerfBaseline.csproj
│  │  ├─ BASELINE-2026-10-15.md         方案 A 改造前基线
│  │  └─ BASELINE-AFTER-2026-10-17.md   方案 A 改造后基线（含跨轮可比性说明）
│  ├─ icon-preview/               图标几何渲染器（读 Icons.xaml → preview.png，目视校验用）
│  └─ archive/                    已停用的旧构建脚本
└─ src/
   ├─ MediaTools.Core/            公共基础层（三个模块共用）
   │  ├─ AppPaths.cs              %APPDATA%\MediaTools，统一配置目录
   │  ├─ Logging/AppLog.cs        全应用唯一日志
   │  ├─ Settings/                AppSettings + SettingsStore（tmp→bak，损坏隔离）
   │  ├─ Platform/ToolLocator.cs  Python / ffprobe / ffmpeg 三级回退探测
   │  ├─ Platform/ExternalProcessRunner.cs   统一拉起外部进程（UTF-8 / 超时 / 取消）
   │  ├─ Shell/StartupService.cs  自启（提权走计划任务，不弹 UAC）
   │  ├─ Shell/WindowStateService.cs  窗口几何 + 多屏校验
   │  └─ Theme/
   │     ├─ ThemeManager.cs       只「读」：系统深浅 / 强调色 / DWM 窗口属性
   │     ├─ Fluent.cs             轨 A 薄适配层入口（65 行，partial 分部类）
   │     ├─ FluentButton/Card/Icon/Pill/Resources/Row/Text/Toast/Tokens.cs
   │     │                        按控件与职责拆分的适配层（不定义任何样式）
   │     └─ StyleKeys.cs          轨 A 样式 Key 常量表（按类别分区）
   ├─ MediaTools.Modules/
   │  ├─ Sorter/SorterService.cs          素材整理：内置 C#（含图片分类）+ Python 准确模式
   │  ├─ Sorter/SorterModels.cs           整理结果模型
   │  ├─ Sorter/Probing/                  进程内容器头探测（替代每文件 ffprobe）
   │  │  ├─ ContainerHeaderProbe.cs       mp4/mov/mkv/avi/webm 容器头解析
   │  │  ├─ MediaProbeChain.cs            探测链：进程内优先、ffprobe 兜底、统计回落率
   │  │  └─ MediaProbeResult.cs           宽高 / 旋转 / 时间码结果
   │  ├─ Resolve/DraftDiscoveryService.cs 剪映草稿扫描（BFS 深度 4）
   │  ├─ Resolve/ResolveConversionService.cs  调用 Python 流水线生成达芬奇 XML
   │  ├─ BossKey/                         从老板键仓库整搬：Win32 / AudioSessionManager / TrayIconManager / Models
   │  ├─ BossKey/BossKeyService.cs        新增的服务层（把 Session 逻辑从 MainWindow 抽出来）
   │  ├─ BossKey/Interop/WindowMatchPolicy.cs   窗口匹配权重与阈值（改造前散落 5 处）
   │  ├─ Shared/PythonProgress.cs         统一解析 Python 进度协议（PROGRESS:{...} JSON）
   │  └─ Scripts/*.py                     3 个真实可用的 Python 脚本
   └─ MediaTools.App/
      ├─ App.cs            入口：单实例 / 托盘 / 自启 / 释放隐藏窗口 / 全局异常
      ├─ ThemeLoader.cs    主题字典的唯一挂载点 + 强调色令牌重算
      ├─ MainWindow.cs     沉浸式标题栏 + 两态导航（248 展开 / 64 图标栏）+ 内容区 + 快捷键路由 + WM_DPICHANGED
      ├─ AppContext.cs     页面共享上下文（服务 + 设置）
      ├─ Dialogs/          系统级对话框出口（2026-10-19 新增，替代 Win32/WinForms 旧框）
      │  ├─ FluentDialog.cs  ContentDialog 形态模态框（遮罩 + 圆角卡片 + 回车/Esc）
      │  └─ FolderPicker.cs  IFileOpenDialog + FOS_PICKFOLDERS 文件夹选择器
      ├─ Themes/           ★ 样式的唯一来源（7 个顶层文件 + Controls/ 与 Layout/ 两个子目录，见下）
      ├─ Views/*.cs        四个页面
      └─ app.manifest      requireAdministrator（整体提权）
```

**依赖方向**：`App → Modules → Core`，模块之间零依赖，模块不反向引用 App。

### 主题层：轨 A 是唯一来源

`src/MediaTools.App/Themes/` 下 **7 个顶层文件 + `Controls/`（10 个分片）与 `Layout/`（12 个分片）两个子目录**，
运行时合并为 **5 个字典**，加载顺序**不可颠倒**：

| 索引 | 文件 | 内容 |
|---|---|---|
| 0 | `Tokens.xaml` | 字体 / 字号 / 间距 / 圆角 / 尺寸 / 动效 —— **不含任何颜色**（110 个 Key） |
| 1 | `Light.xaml` / `Dark.xaml`；高对比度时换 `HighContrast.xaml` | 颜色 / 画笔 / 渐变 / 阴影。三份文件 `x:Key` 严格一一对应（各 72 个，已 diff 验证零差异） |
| 2 | `Controls.xaml`（聚合入口） | 合并 `Controls/` 子目录 10 个分片：Button / TextBox / ComboBox / ToggleSwitch / ProgressBar / Segmented / ListView / ListBox / ScrollBar / Icon |
| 3 | `Layout.xaml`（聚合入口） | 合并 `Layout/` 子目录 12 个分片：Card / InfoBar / Pill / NavItem / HotkeyKey / Typography / Row / Table / DropZone / Toast / LogView / **Overlay**（ToolTip / ContextMenu / MenuItem / Separator） |
| 4 | `Icons.xaml` | 13 个 `Geo.Icon.*` 几何资源（与深浅色无关，故排在最后） |

- `Controls.xaml` / `Layout.xaml` 本体只剩头部「通用约定」注释 + `MergedDictionaries`
  合并清单，实际样式在子目录里按控件一个文件一个。**入口的加载顺序即上表索引 2 / 3，
  不可颠倒**（分片间也按清单顺序合并，改清单等于改加载顺序）。
- **高对比度优先于深浅色**：系统启用高对比度时，索引 1 挂的是 `HighContrast.xaml`
  而不是 Light/Dark —— 系统的高对比度调色会完全覆盖应用前景色，深浅色字典在
  高对比度下不可用。挂载判断在 `ThemeLoader.Attach()`（读 `Fluent.HighContrastEnabled`）。
- 切主题 = 整体替换索引 1 的那一个字典，已创建的元素靠 `DynamicResource` 自动刷新，
  不需要重建视觉树。挂载点是 `ThemeLoader.Attach()`。
- `Dark.xaml` / `HighContrast.xaml` 也参与编译（各出一份 BAML），但运行时只有
  索引 1 的那一个被挂载，另外两个是「待命」字典。

改动 `Themes/*.xaml`（含子目录分片）之后请跑一次 `tools\verify-theme-keys.ps1`
（它只校验 Light / Dark 的 Key 集合；HighContrast 与 Light 的对应关系靠 diff 人工核对）。

### 性能基线（tools/perf-baseline）

用途：方案 A 的 8 项 C# 定向优化（日志缓冲 / 启动探测异步 / 设置原子替换 /
重绑一次枚举 / 切页不重建视觉树等）**改造前后各跑一次**，对比两份基线做 diff，
判断优化是否真的生效。采集器直接测热点代码路径（启动探测、每文件探测、
日志写入、枚举两遍 vs 一遍、设置读写、窗口枚举、进程内 vs ffprobe 每文件耗时、
端到端扫描），不依赖外部基准框架。

运行：

```powershell
dotnet run --project tools/perf-baseline -c Release
```

基线文档在 `tools/perf-baseline/`：`BASELINE-2026-10-15.md`（改造前）与
`BASELINE-AFTER-2026-10-17.md`（改造后）。**跨轮对比绝对值有 1.5–2× 的正常波动**
（机器负载差异），结论以「同轮对照」（同一轮内两条路径的比值）为强证据，
详见改造后基线文档开头的可比性说明。

**职责切分**（本轮之前 `ThemeManager` 两头都管，是两套真相的根源）：

- `ThemeManager`（Core）：只**读** —— 系统深浅、系统强调色、DWM 窗口属性。不持有任何 Brush。
- `ThemeLoader`（App）：只**写** —— 挂载字典、切主题、按强调色重算那批带 ▲ 标记的令牌。
- `Fluent`（Core）：轨 A 的薄适配层（partial 分部类，按控件拆分），把 C# 构造的元素挂上轨 A 样式。**不定义样式**。

---

## 四、三个旧仓库的去向

| 旧代码 | 去向 |
|---|---|
| jianying-resolve-app `WpfApp.cs`（3698 行单文件） | 拆成 DraftDiscoveryService / ResolveConversionService / ResolveView；3698 行的上帝类不再存在 |
| jianying-resolve-app `App.cs`（1820 行 WinForms 遗留） | 删除（本来就未参与构建） |
| video-orientation-sorter-app `App.cs`（2212 行 WinForms） | 逻辑重写为 `SorterService`（WPF 化）；**保住了它独有的 20 种图片 / RAW 分类** |
| bosskey `Interop/Win32.cs`（1023 行）+ `Services/` + `Models/` | **整块复制**，只改命名空间与日志引用 |
| bosskey `UI/MainWindow.*.cs`（约 3900 行） | 重写为 `BossKeyService` + `BossKeyView` |
| 三个仓库各自的托盘 / 自启 / 单实例 | 合并为 App 里的一套 |
| `jianying_to_resolve.py`（原本只在 dist 里，仓库里没有） | 已纳入 `Modules/Scripts/`，干净克隆也能构建 |

---

## 五、已验证 / 待你本机确认

### 已验证（构建层面）

- [x] `dotnet build MediaTools.sln -c Release` 全量重建通过（build.ps1 走
      `--no-incremental` 全量编译，分析器与 IDE 风格规则的警告全部产出、不假绿）
- [x] `build.ps1` 跑通，产出可用的 `dist\素材工作台.exe`（0.65 MB，2026-10-17 构建，
      `ThemeKeyCheck: PASSED`，明细见 `dist\build-report.txt`）
- [x] 主题字典全部编译出 BAML（2026-10-17 复核 `obj/` 下 `Themes/*.baml` 齐全，
      含待命的 Dark / HighContrast；旧脚本产物为 0 个，见上文实测表）
- [x] `tools\verify-theme-keys.ps1` 通过：Light / Dark 各 72 个 Key，零差异；
      并反向验证过它能抓出人为注入的 Key 漂移（退出码 1）
- [x] HighContrast.xaml 与 Light.xaml 的 Key 集合 diff 零差异（各 72 个，人工核对）
- [x] `Fluent.cs` 已拆为 partial 分部类：入口 65 行 + `FluentButton` / `Card` / `Icon` /
      `Pill` / `Resources` / `Row` / `Text` / `Toast` / `Tokens`（9 个按职责拆分的适配层，
      合计 668 行）+ `StyleKeys.cs`（90 行，样式 Key 常量表）；
      `FrameworkElementFactory` 全部移除，调用点 `Fluent.XXX` 零改动
- [x] 全局搜索无 `ThemeKeys.*` 引用（常量类已删除）

### 联调检查清单（需要你在真机上过一遍）

- [ ] 首次启动弹 UAC 后，四个页面能正常切换
- [ ] 深色 / 浅色主题切换：卡片、表格、拖放区、提示条都不留硬编码色块
- [ ] 设置页点三个预设强调色块 → 界面**立即变色**（这一条本轮之前是坏的）
- [ ] 设置页关掉「跟随系统强调色」→ 重启后仍是自定义色
- [ ] 拖入一个素材目录 → 扫描 → 统计数字与分组正确（`2667横版素材` 这类命名）
- [ ] 素材整理页拖放区：悬停变强调色虚线、拖入时抬升更深
- [ ] 图片分类生效：`.arw` / `.jpg` 应进 `2667arw` / `2667jpg`
- [ ] 装了 OpenCV 时切"准确模式"，进度条随 Python 输出走动；没装时应自动回退且日志写明原因
- [ ] 时间线转换：选一条剪映时间线 → 输出 XML → 达芬奇导入无整体偏移（重点看 59.94 DF）
- [ ] 老板键：录一个 `Ctrl+Alt+H` 之外的组合键，绑定窗口后隐藏 / 恢复，且媒体暂停生效
- [ ] 老板键「退出保护」三个开关：勾选后重启，状态还在（本轮之前是纯装饰）
- [ ] 关闭窗口退托盘；托盘退出后隐藏的窗口必须全部回来
- [ ] 任务管理器杀掉进程后，下次启动是否恢复上次遗留的隐藏窗口
- [ ] 把窗口从 100% 缩放显示器拖到 150% 显示器：内容按新 DPI 重排，不是被拉伸（PerMonitorV2）

---

## 六、已知限制（沿用旧实现，未在本轮扩大范围）

- 剪映的**变速 / 转场 / 蒙版 / 滤镜 / 贴纸 / 文字样式 / 模板**无法转成 XML，会以标记形式保留
- 整理后删除原素材仍只做**大小校验**，未升级到哈希；默认为关闭，且只作用于视频
- 59.94 DF 时间码仍按 60fps 硬编码规则处理，未改为按素材实际帧率判断
- `TrayIconManager`（跨进程隐藏其他程序托盘图标）依赖 Explorer 内部结构，Win11 24H2 起可能失效，默认关闭
- 老板键隐藏窗口后若进程被强杀，只能靠下次启动的清理逻辑恢复
- **准确模式的业务逻辑本轮一行未改**（`SorterService.cs` 的「准确模式（Python + OpenCV）」区域），
  缺 cv2 时回退快速模式的策略保持原样

后续加固项见 `MERGE-PLAN.md` 的 P5 阶段。