# 素材工作台（MediaTools）

把 **素材工作台（剪映转达芬奇）**、**视频素材整理器**、**老板键** 三个 Windows 桌面工具合并成一个应用。
UI 按 `..\MediaTools-UI\DESIGN-SPEC.md`（Win11 Fluent 原生 + 强调色跟随系统）实现。

> **本轮变更（主题层单轨化）**：样式来源从「两套并行的真相」收敛为轨 A 一套，
> 构建链从 .NET Framework 的 C# 5 编译器换成 `dotnet publish`。
> 详见 `..\MediaTools-UI\IMPL-theme-single-track.md`。

---

## 一、怎么跑起来

### 构建

```powershell
cd C:\Users\Administrator\WorkBuddy\软件开发\MediaTools
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本会依次做四件事：

1. `dotnet build MediaTools.sln -c Release`
2. 跑 `tools\verify-theme-keys.ps1` —— 校验 `Light.xaml` 与 `Dark.xaml` 的 `x:Key`
   集合严格一一对应（不一致就报错并以非零码退出）
3. `dotnet publish` 单文件到 `dist\`
4. 生成 `dist\VERSION.txt` 与 `dist\build-report.txt`

产物：

```
dist\素材工作台.exe       单文件可执行（646 KB）
dist\scripts\*.py         3 个 Python 脚本（剪映解密 / XML 生成 / 素材分类）
dist\VERSION.txt          版本 / SDK / 大小 / SHA256
dist\build-report.txt     构建报告（含主题 Key 校验结果）
```

> **需要 .NET 10 SDK**（本机已装 10.0.401）。没装：`winget install Microsoft.DotNet.SDK.10`。
>
> `SelfContained=false`，所以**目标机器需要装 .NET 10 Desktop Runtime** ——
> 换来的是 646 KB 而不是 70 MB。
>
> 只编译不发布：`dotnet build MediaTools.sln -c Release`（产物在 `src\*\bin\`，主题字典同样完整）。

### 已被停用的旧构建方式

`tools\archive\legacy-csharp-compiler.ps1.txt` 是上一版的构建脚本，改扩展名为 `.txt` 就是为了防止误执行。

它**不是过时，是有害**：它走 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
（C# 5 编译器），**完全不处理 XAML** —— 产物里没有任何 BAML。而 `ThemeLoader` 用
`pack://application:,,,/{程序集名};component/Themes/{file}` 加载主题字典，
找不到 BAML 就**启动即崩**。

实测对比（本轮做过的验证）：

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

## 二、项目结构

```
MediaTools/
├─ build.ps1                      构建入口（dotnet build + 校验 + publish）
├─ tools/
│  ├─ verify-theme-keys.ps1       主题 Key 一致性校验（由 build.ps1 自动调用）
│  └─ archive/                    已停用的旧构建脚本
├─ MediaTools.sln + 3 个 csproj   目标框架 net10.0-windows
├─ assets/app.ico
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
   │     └─ Fluent.cs             轨 A 的薄适配层（不定义任何样式）
   ├─ MediaTools.Modules/
   │  ├─ Sorter/SorterService.cs          素材整理：内置 C#（含图片分类）+ Python 准确模式
   │  ├─ Resolve/DraftDiscoveryService.cs 剪映草稿扫描（BFS 深度 4）
   │  ├─ Resolve/ResolveConversionService.cs  调用 Python 流水线生成达芬奇 XML
   │  ├─ BossKey/                         从老板键仓库整搬：Win32(1023行) / AudioSessionManager / TrayIconManager / Models
   │  ├─ BossKey/BossKeyService.cs        新增的服务层（把 Session 逻辑从 MainWindow 抽出来）
   │  └─ Scripts/*.py                     3 个真实可用的 Python 脚本
   └─ MediaTools.App/
      ├─ App.cs            入口：单实例 / 托盘 / 自启 / 释放隐藏窗口 / 全局异常
      ├─ ThemeLoader.cs    主题字典的唯一挂载点 + 强调色令牌重算
      ├─ MainWindow.cs     248px 导航 + 内容区 + 快捷键路由 + WM_DPICHANGED
      ├─ AppContext.cs     页面共享上下文（服务 + 设置）
      ├─ Themes/           ★ 样式的唯一来源（见下）
      ├─ Views/*.cs        四个页面
      └─ app.manifest      requireAdministrator（整体提权）
```

**依赖方向**：`App → Modules → Core`，模块之间零依赖，模块不反向引用 App。

### 主题层：轨 A 是唯一来源

`src/MediaTools.App/Themes/` 下五个资源字典，加载顺序**不可颠倒**：

| 索引 | 文件 | 内容 |
|---|---|---|
| 0 | `Tokens.xaml` | 字体 / 字号 / 间距 / 圆角 / 尺寸 / 动效 —— **不含任何颜色** |
| 1 | `Light.xaml` / `Dark.xaml` | 颜色 / 画笔 / 渐变 / 阴影。两者 `x:Key` 严格一一对应（各 70 个） |
| 2 | `Controls.xaml` | Button / TextBox / ComboBox / ToggleSwitch / ProgressBar / ScrollBar / ListView / GridView |
| 3 | `Layout.xaml` | Card / StatCard / Table / DropZone / Toast / Row / LogView / NavItem / Pill / InfoBar |

切主题 = 整体替换索引 1 的那一个字典，已创建的元素靠 `DynamicResource` 自动刷新，
不需要重建视觉树。挂载点是 `ThemeLoader.Attach()`。

**职责切分**（本轮之前 `ThemeManager` 两头都管，是两套真相的根源）：

- `ThemeManager`（Core）：只**读** —— 系统深浅、系统强调色、DWM 窗口属性。不持有任何 Brush。
- `ThemeLoader`（App）：只**写** —— 挂载字典、切主题、按强调色重算那批带 ▲ 标记的令牌。
- `Fluent`（Core）：轨 A 的薄适配层，把 C# 构造的元素挂上轨 A 样式。**不定义样式**。

改动 `Themes/*.xaml` 之后请跑一次 `tools\verify-theme-keys.ps1`。

---

## 三、三个旧仓库的去向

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

## 四、已验证 / 待你本机确认

### 已验证（构建层面）

- [x] `dotnet build MediaTools.sln -c Release` 全量重建：**0 错误 0 警告**
- [x] `build.ps1` 跑通，产出可用的 `dist\素材工作台.exe`（646 KB）
- [x] 产物内含全部 5 个 `themes/*.baml`（对照旧脚本产物为 0 个，见上文实测表）
- [x] `tools\verify-theme-keys.ps1` 通过：Light / Dark 各 70 个 Key，零差异；
      并反向验证过它能抓出人为注入的 Key 漂移（退出码 1）
- [x] `Fluent.cs` 595 → 471 行，`FrameworkElementFactory` 全部移除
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

## 五、已知限制（沿用旧实现，未在本轮扩大范围）

- 剪映的**变速 / 转场 / 蒙版 / 滤镜 / 贴纸 / 文字样式 / 模板**无法转成 XML，会以标记形式保留
- 整理后删除原素材仍只做**大小校验**，未升级到哈希；默认为关闭，且只作用于视频
- 59.94 DF 时间码仍按 60fps 硬编码规则处理，未改为按素材实际帧率判断
- `TrayIconManager`（跨进程隐藏其他程序托盘图标）依赖 Explorer 内部结构，Win11 24H2 起可能失效，默认关闭
- 老板键隐藏窗口后若进程被强杀，只能靠下次启动的清理逻辑恢复
- **准确模式的业务逻辑本轮一行未改**（`SorterService.cs` 的「准确模式（Python + OpenCV）」区域），
  缺 cv2 时回退快速模式的策略保持原样

后续加固项见 `MERGE-PLAN.md` 的 P5 阶段。