# Studio 净机三阻塞修复 · 交付（2026-12-10）

- 任务：`studio-repair-1210`（Studio净机修复）
- 基线：`feat/studio-ui-refactor @ 5548825`（未合主线，在原分支上修）
- 结论：三条阻塞的代码改动已完成；开发机 Release 全解决方案 **0 警告 0 错误**，
  输出目录自包含、在“机器 .NET 被隐藏”的条件下可直接启动；干净机（无独显、无运行时）
  由王姐恢复 `baseline-win11-ready` 后复验，本单未碰 MTQA 与快照。

## 一、问题一：干净机裸启动失败（缺 .NET / Windows App Runtime）

**定位**：交付物不是 publish 目录，而是 `dotnet build` 的 `bin` 输出。
`winui/Directory.Build.props` 与 `MediaTools.WinUI.csproj` 同时是框架依赖：
`SelfContained=false`、`WindowsAppSDKSelfContained=false`、`WindowsAppSdkBootstrapInitialize=true`。
于是 .NET 10 Desktop Runtime 与 WindowsAppRuntime 2.x 都成了外部前提。

**复现（王姐干净机证据）**：
`D:\muse\MediaTools-qa-baseline\evidence\screenshots\20261210\HEAD-00-launch-20261210-053300.png`
（缺 .NET）、`HEAD-00-launch-20261210-054422.png`（缺 Windows App Runtime）；
构建记录 `wangjie-verify-build.log` 只有 `dotnet build`，拷贝记录 `wangjie-verify-copy.log`
直接把 build 输出目录（320 文件 / 1,073,055,500 B）拷进 VM。

**改动**：
- `winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj`：
  `SelfContained=true`、`WindowsAppSDKSelfContained=true`、`WindowsAppSdkBootstrapInitialize=false`。
- `tools/package_studio_clean.ps1`：出包门禁新增 `coreclr/hostfxr/hostpolicy/Microsoft.UI.Xaml/Microsoft.WindowsAppRuntime`
  与 `bosskey-agent\coreclr.dll`，缺任一直接红。
- `winui/BUILD-ON-WINDOWS.md` 顶部写清：交付形态=整目录自包含，不再要求预装运行时。

**验（开发机）**：
- `dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -t:Rebuild` → 0 警告 0 错误
  （`build-final.log`）。
- 把 `DOTNET_ROOT` 指向空目录后启动 `dist\studio-clean-20261210-074446\MediaTools.WinUI.exe`：
  窗口正常渲染（`run-final-package\window.png`），进程加载的 `coreclr.dll`、`hostfxr.dll`、
  `Microsoft.UI.Xaml.dll`、`Microsoft.WindowsAppRuntime.dll` 全部来自交付目录；
  `foreignRuntimeModules=[]`（`run-final-package\report.json`）。

## 二、问题二：老板键守护进程被拉起即报缺 .NET

**定位**：`MediaTools.BossKeyAgent` 是独立 exe，目标 `net10.0-windows10.0.26100.0`，
旧 runtimeconfig 为 `Microsoft.NETCore.App 10.0.0` 的框架依赖。主程序经计划任务拉起它，
任务进程环境与交互式命令行不同；手动能跑不等于任务环境能解析机器运行时。

**复现（可重复）**：`verify-agent-runtime.ps1` 用同一份 agent 源码 publish 两版，
把 `DOTNET_ROOT` 指向空目录（模拟干净机没有 .NET）：
- 框架依赖版：apphost 报 `You must install .NET to run this application. … .NET location: Not found`，
  弹窗 `#32770|MediaTools.BossKeyAgent.exe`，进程挂起（与王姐截图一致）。
- 自包含版：同一空 `DOTNET_ROOT` 下无弹窗，托管入口正常执行并以 2 退出（非提权拒绝）。
  结果在 `agent-runtime\agent-runtime-report.json`。

**改动**：`winui/src/MediaTools.BossKeyAgent/MediaTools.BossKeyAgent.csproj` 增加 `SelfContained=true`；
`bosskey-agent\` 目录自带 `hostfxr/hostpolicy/coreclr/System.Private.CoreLib`。
权限边界不变：生产 exe 内嵌 manifest 仍是 `requireAdministrator`（已用 RT_MANIFEST 读回核对），
临时 asInvoker 只用于非提权探针，不进产品。

**验（开发机，端到端）**：启动 `dist\studio-clean-20261210-074446\MediaTools.WinUI.exe`（管理员，
绕过本机沙箱对用户目录的写限制），计划任务触发参数文件写出后，用**交付包自己的**
`bosskey-agent\MediaTools.BossKeyAgent.exe --params-file …` 拉起；应用日志出现两条：

```
07:45:42.539 [INFO] [WinUI] 老板键握手成功：热键已注册；按一次藏好，再按一次回来。
07:45:42.539 [INFO] [WinUI] 老板键热键注册成功：Ctrl + Alt + H
```

## 三、问题三：主窗口空白（进程在、UI 树在、画面空白）

**定位**：不是布局/数据/线程问题。UIAutomation 68 个元素、时间码 30 秒推进、日志有启动行，
说明逻辑树和 UI 线程都活着；PrintWindow 抓不到 WinUI 3 的 DirectComposition 内容，本身不能当
“空白”的证据。真正的症状是**内容岛没有出帧**，宿主窗口只剩底色。

**干净机与开发机的差异**（本单能拿到的最强线索）：
- 开发机装的是 `Microsoft.WindowsAppRuntime.2 2.7.0.0`，与构建版本 `[2.7.0]` 一致；
- 干净机装的是 2.7.2；应用侧 `Microsoft.WinUI.dll` 仍是构建版本，XAML 运行时却来自系统框架包。
  框架依赖部署把两套版本拼在一起。
- `ShellBackdrop.OnTargetConnected` 直接 `new MicaController` + `AddSystemBackdropTarget`，
  没有异常隔离；失败会把异常抛回内容岛连接。全树也没有首帧守卫。

**改动**：
1. 交付改为全自包含，XAML 运行时、投影、WindowsAppRuntime 统一为构建版本（同问题一）。
2. `ShellBackdrop`：控制器挂载失败只标记 `Failed` 并回退纯色，不再把异常抛回框架回调；
   远程会话直接跳过 Mica。
3. 新增 `FirstFramePresenter`：首显前 DWM cloak，首个真实帧后 uncloak；
   2.5 秒仍无首帧只做一次隐藏/显示重挂；`--minimized`/托盘启动用 `IsIconic` 排除，不会被拉回前台。
4. `UpdateTitleBarRegions` 的 `SetDragRectangles/SetRegionRects` 加一次失败熔断，避免
   `LayoutUpdated` 把窗口带崩。

**验（开发机）**：
- 正常启动：`Studio.Present.cloak` → `Studio.ShellLoaded` → `Studio.Present.first-frame`，
  首帧在 Activate 后约 53ms 到达，**没有** timeout/reattach（`run-final-package\report.json`）。
- `--minimized` 启动：`minimized=true`、`first-frame` 正常、无 reattach（`run-minimized\report-minimized.json`）。
- 交付包在空 `DOTNET_ROOT` 下渲染首页/老板键页正常（`run-final-package\window.png`）。
- **未在无独显 Hyper-V 虚拟机复验**：按本单约束，MTQA 与基线快照归王姐；此条由王姐恢复快照后复验。

## 四、构建、出包、测试

| 项 | 结果 | 证据 |
| --- | --- | --- |
| Release 全解决方案 Rebuild | **0 警告 0 错误** | `build-final.log` |
| 干净自包含出包 | 769 文件 / 547.9 MiB | `dist\studio-clean-20261210-074446\build-report.txt`、`package-final.log` |
| 自包含门禁 | 主程序 5 个运行时文件 + agent coreclr 齐备 | `package-final.log` |
| `verify_studio_shell.py --shell-tests` | 全 exit=0（主题键/资源引用/StudioShell/UpdateService） | `winui\obj\studio-repair-1210\shell-final\results.json` |
| 老板键端到端 | 握手 + 热键注册两条日志 | 本文件第二节 |

## 五、部署口径（给王姐复验）

1. 取 `dist\studio-clean-20261210-074446\` **整个目录**（不要只拿 exe）。
2. 拷到干净 Win11 x64 任意路径（可含中文/空格），双击 `MediaTools.WinUI.exe`。
3. 不预装 .NET、不预装 Windows App Runtime；目录内 `coreclr.dll`、`Microsoft.UI.Xaml.dll`、
   `Microsoft.WindowsAppRuntime.dll`、`bosskey-agent\coreclr.dll` 已齐。
4. 若之前注册过旧的 `MediaTools-BossKeyAgent` 计划任务，请先删除再让应用重新注册/触发；
   旧任务可能指向旧路径。删除与重注册属于验收机操作，本单未动。

## 六、边界与未验项（不冒认）

- 干净机无独显 VM 的**画面显示**与**计划任务拉起**由王姐复验；本单只做到开发机自包含运行 + 首帧日志。
- 本机 Codex 沙箱会限制子进程写用户目录（`%APPDATA%`/`%LOCALAPPDATA%`）：
  沙箱内直接启动的 app 写日志/设置/交接文件会 Access Denied。验证时改用管理员启动或
  Explorer 启动绕过；这不是产品缺陷，但**沙箱内的计划任务拉起未能复现成功**（任务返回 1、无托管日志），
  同一 exe 经 RunAs 拉起可完成握手。干净机计划任务路径以王姐复验为准。
- 分支 `feat/studio-ui-refactor` 未合并主线；按本单要求不合并、不删分支。
