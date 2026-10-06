# 素材工作台（MediaTools）

把 **素材工作台（剪映转达芬奇）**、**视频素材整理器**、**老板键** 三个 Windows 桌面工具合并成一个应用。
UI 按 `..\MediaTools-UI\DESIGN-SPEC.md`（Win11 Fluent 原生 + 强调色跟随系统）实现。

---

## 一、怎么跑起来

### 方式 A：今天就能用（本机无 .NET SDK / VS，直接调 csc.exe）

```powershell
cd C:\Users\Administrator\WorkBuddy\软件开发\MediaTools
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

产物：

```
dist\素材工作台.exe          单文件可执行，无托管 DLL
dist\scripts\*.py            3 个 Python 脚本（剪映解密 / XML 生成 / 素材分类）
dist\VERSION.txt
```

> 编译用的是 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（C# 5），
> 所以源码刻意保持了 C# 5 语法，不依赖 NuGet、不联网。

### 方式 B：装了 .NET 10 SDK 之后

```powershell
dotnet build MediaTools.sln -c Release
```

csproj 已按你的要求把目标框架设为 `net10.0-windows`（`UseWPF` + `UseWindowsForms`）。
**当前本机没有 SDK，这条命令暂时跑不了**，等装好即可直接切换，源码两套都能编。

### 外部依赖

| 依赖 | 用途 | 缺失时 |
|---|---|---|
| Python 3.10+ | 准确模式抽帧（OpenCV）、剪映草稿解密与 XML 生成 | 准确模式自动回退元数据判定；转换不可用。设置页可手动指定 `python.exe` |
| OpenCV (`cv2`) | 准确模式画面方向检测 | 同上，静默降级并在日志写明原因 |
| ffprobe | 读取宽高 / 旋转 / 源时间码 | 时间码留空，视频列"无法识别"。设置页可指定 |
| 剪映 | 解密新版加密草稿 | 加密草稿转换失败 |

---

## 二、项目结构

```
MediaTools/
├─ build.ps1                      构建入口（csc.exe）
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
   │  └─ Theme/                   ThemeManager（系统主题 + 强调色 + Mica）+ Fluent（控件工厂）
   ├─ MediaTools.Modules/
   │  ├─ Sorter/SorterService.cs          素材整理：内置 C#（含图片分类）+ Python 准确模式
   │  ├─ Resolve/DraftDiscoveryService.cs 剪映草稿扫描（BFS 深度 4）
   │  ├─ Resolve/ResolveConversionService.cs  调用 Python 流水线生成达芬奇 XML
   │  ├─ BossKey/                         从老板键仓库整搬：Win32(1023行) / AudioSessionManager / TrayIconManager / Models
   │  ├─ BossKey/BossKeyService.cs        新增的服务层（把 Session 逻辑从 MainWindow 抽出来）
   │  └─ Scripts/*.py                     3 个真实可用的 Python 脚本
   └─ MediaTools.App/
      ├─ App.cs            入口：单实例 / 托盘 / 自启 / 释放隐藏窗口 / 全局异常
      ├─ MainWindow.cs     248px 导航 + 内容区 + 快捷键路由
      ├─ AppContext.cs     页面共享上下文（服务 + 设置）
      ├─ Views/*.cs        四个页面
      └─ app.manifest      requireAdministrator（按你的选择：整体提权）
```

**依赖方向**：`App → Modules → Core`，模块之间零依赖，模块不反向引用 App。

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

### 已验证

- [x] `build.ps1` 编译 31 个源文件，**0 错误 0 警告**
- [x] 产物 `dist\素材工作台.exe`（274 KB）+ 3 个 Python 脚本就位
- [x] 三个旧仓库的硬编码 `F:\小梁素材\...` 全部清除（改为 ToolLocator 三级回退）
- [x] 单实例 Mutex、托盘、自启、SessionEnding / ProcessExit 释放隐藏窗口全部收口到 App

### 联调检查清单（需要你在真机上过一遍）

- [ ] 首次启动弹 UAC 后，四个页面能正常切换，深色 / 浅色主题切换不留硬编码色块
- [ ] 拖入一个素材目录 → 扫描 → 统计数字与分组正确（`2667横版素材` 这类命名）
- [ ] 图片分类生效：`.arw` / `.jpg` 应进 `2667arw` / `2667jpg`
- [ ] 装了 OpenCV 时切"准确模式"，进度条随 Python 输出走动；没装时应自动回退且日志写明原因
- [ ] 时间线转换：选一条剪映时间线 → 输出 XML → 达芬奇导入无整体偏移（重点看 59.94 DF）
- [ ] 老板键：录一个 `Ctrl+Alt+H` 之外的组合键，绑定窗口后隐藏 / 恢复，且媒体暂停生效
- [ ] 关闭窗口退托盘；托盘退出后隐藏的窗口必须全部回来
- [ ] 任务管理器杀掉进程后，下次启动是否恢复上次遗留的隐藏窗口

---

## 五、已知限制（沿用旧实现，未在本轮扩大范围）

- 剪映的**变速 / 转场 / 蒙版 / 滤镜 / 贴纸 / 文字样式 / 模板**无法转成 XML，会以标记形式保留
- 整理后删除原素材仍只做**大小校验**，未升级到哈希；默认为关闭，且只作用于视频
- 59.94 DF 时间码仍按 60fps 硬编码规则处理，未改为按素材实际帧率判断
- `TrayIconManager`（跨进程隐藏其他程序托盘图标）依赖 Explorer 内部结构，Win11 24H2 起可能失效，默认关闭
- 老板键隐藏窗口后若进程被强杀，只能靠下次启动的清理逻辑恢复

这几条都在 `MERGE-PLAN.md` 的 P5 加固阶段，需要的话我接着做。
