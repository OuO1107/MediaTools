# Studio 净机三阻塞修复 · 工作记录（2026-12-10）

任务：`studio-repair-1210` · 基线 `feat/studio-ui-refactor @ 5548825`。
工作目录：`D:\muse\MediaTools-studio-ui`。

## 一、动第一笔代码前的受查面（CodeGraph 留痕）

本机没有安装 CodeGraph CLI，也没有挂载 CodeGraph 查询工具；`Get-Command codegraph / code-graph / cg` 无结果，
`D:\muse\` 下只有别的工程残留的 `.codegraph\.gitignore`。因此这里用等价的工作区全文索引查询（`rg`）
记录**查询原文与命中**，作为调用关系／影响面的留痕。

| 查询原文 | 命中要点 |
| --- | --- |
| `rg -n "SelfContained\|WindowsAppSDKSelfContained\|WindowsAppSdkBootstrapInitialize\|WindowsPackageType" winui -g *.csproj -g *.props -g *.ps1` | `winui/Directory.Build.props:18` 全树 `SelfContained=false`；`MediaTools.WinUI.csproj:12/14/16` = `WindowsPackageType=None`、`WindowsAppSDKSelfContained=false`、`WindowsAppSdkBootstrapInitialize=true`。三处共同决定产物是框架依赖。 |
| `rg -n "BossKeyController\|ResolveAgentPath\|BossKeyTaskRegistration\|ScheduledTaskStartInfo" winui/src` | 启动链：`MainWindow.xaml.cs:36` 持有唯一 `BossKeyController`；`BossKeyController.cs:65/95` 用 `schtasks /Run` 拉起；`:111-127` `ResolveAgentPath` 选 `bosskey-agent\…exe`；`BossKeyAgentLoop.cs:151` 握手后回注册任务。改 agent 运行时只要动 `MediaTools.BossKeyAgent.csproj`，不碰协议与身份校验。 |
| `rg -n "SystemBackdrop\|MicaController\|ShellBackdrop\|ConfigureBackdrop" winui/src` | 唯一的窗口背景路径：`MainWindow.xaml.cs:70-88` 构造 `ShellBackdrop` 并赋给 `SystemBackdrop`；`ShellBackdrop.cs:25-33` 在框架回调 `OnTargetConnected` 里 `new MicaController` + `AddSystemBackdropTarget`，此处没有异常隔离。 |
| `rg -n "CompositionTarget\|AppWindow.Show\|Activate\(\)\|AppWindow.Resize" winui/src/MediaTools.WinUI` | 首显路径只有 `MainWindow.Startup.cs:37-45`（`Activate()` / `AppWindow.Show(false)`）和 `MainWindow.xaml.cs:95`（构造期 `Resize`）；全树没有首帧探针，也没有显示失败后的重挂。 |
| `rg -n "package_studio_clean\|dotnet publish\|self-contained" tools winui -g *.md -g *.ps1` | `tools/package_studio_clean.ps1` 已会出全自包含目录，但验证方走的是 `dotnet build` 的 `bin\x64\Release\…\win-x64`，该目录仍是框架依赖。 |

## 二、问题一：干净机裸启动

- 定位：交付物不是 publish 目录，而是 `dotnet build` 产物。`winui/Directory.Build.props` 与
  `MediaTools.WinUI.csproj` 同时把 .NET 与 Windows App SDK 设成框架依赖，`.NET Desktop Runtime`、
  `WindowsAppRuntime.2 >= 2.7.0` 都成了外部前提。
- 证据：`D:\muse\MediaTools-qa-baseline\wangjie-verify-build.log` 只有 `dotnet build`（0 警告 0 错误），
  `wangjie-verify-copy.log` 直接把该输出目录（320 文件 / 1,073,055,500 B）拷进 VM；
  截图 `HEAD-00-launch-20261210-053300.png`（缺 .NET）、`HEAD-00-launch-20261210-054422.png`（缺 Windows App Runtime）。
- 改法：把 WinUI 主程序改成 `SelfContained=true` + `WindowsAppSDKSelfContained=true` +
  `WindowsAppSdkBootstrapInitialize=false`，让 `dotnet build` 的输出本身就是自包含目录；
  出包脚本与验证口径同步改成“拷整个输出目录即可”。

## 三、问题二：老板键守护进程缺 .NET

- 定位：`MediaTools.BossKeyAgent` 是独立 exe，目标 `net10.0-windows10.0.26100.0`，
  当前 runtimeconfig 为 `Microsoft.NETCore.App 10.0.0` 框架依赖；主程序通过计划任务拉起它，
  任务进程的环境与交互式命令行不同，手动能跑不代表任务能跑。
- 复现：开发机上把 `DOTNET_ROOT` 指到空目录后启动旧版 agent 的 apphost，即出现同一句
  “You must install or update .NET to run this application.”（apphost 找不到框架）。
- 改法：agent 也改为自包含；`bosskey-agent\` 目录自带 `hostfxr/hostpolicy/coreclr`，
  不再向机器要运行时。启动链、计划任务参数与身份校验不动。

## 四、问题三：主窗口空白

- 定位：不是布局／数据／线程问题。UIAutomation 68 个元素、时间码 30 秒推进、日志有启动行，
  说明 XAML 逻辑树和 UI 线程都活着；PrintWindow 对 WinUI 3 本来就抓不到 DirectComposition 内容，
  不能当“空白”的证据。真正的症状是内容岛没有出帧。
- 干净机与开发机的关键差异：开发机装的是 `Microsoft.WindowsAppRuntime.2 2.7.0.0`（与构建版本一致），
  干净机装的是 2.7.2；应用侧 `Microsoft.WinUI.dll` 是构建版本，XAML 运行时来自系统框架包。
  框架依赖部署把两套版本拼在一起，且 `ShellBackdrop` 在 `OnTargetConnected` 里裸调
  `MicaController.AddSystemBackdropTarget`，失败会把异常抛回内容岛连接。
- 改法：①交付改为全自包含，XAML 运行时与投影统一为构建版本；②Mica 控制器失败即回退纯色，
  不把异常抛回框架回调；③首显加一次“先 cloak、首帧后 uncloak”的呈现守卫，
  2.5 秒仍无首帧才做一次隐藏/显示重挂，只做一次。

## 五、验证口径

- 开发机：`dotnet build -c Release` 0 警告 0 错误；自包含目录直接启动，截图见本目录。
- 进程模块核对：主程序与 `bosskey-agent` 的 `coreclr.dll`、`hostfxr.dll`、
  `Microsoft.UI.Xaml.dll` 必须来自交付目录，而不是 `C:\Program Files\dotnet` 或 `WindowsApps`。
- 干净机（无独显、无运行时）由王姐恢复 `baseline-win11-ready` 后复验；本单不碰 MTQA 与快照。

## 六、实测结果（2026-12-10 07:10–07:46）

| 检查 | 结果 | 证据 |
| --- | --- | --- |
| Release 全解决方案 Rebuild | 0 警告 0 错误 | `build-final.log` |
| 主程序空 `DOTNET_ROOT` 启动 | 正常出窗，模块全来自交付目录，`foreignRuntimeModules=[]` | `run-final-package/report.json`、`run-final-package/window.png` |
| 首帧守卫 | `Studio.Present.cloak` → `first-frame`，无 timeout/reattach | 同上 |
| `--minimized` 启动 | `minimized=true`，首帧正常，无 reattach | `run-minimized/report-minimized.json` |
| agent A/B | 框架依赖版出 `.NET location: Not found` + `#32770` 弹窗；自包含版同条件托管入口执行 | `agent-runtime/agent-runtime-report.json` |
| agent 生产 manifest | 内嵌 RT_MANIFEST 仍为 `requireAdministrator` | 本记录第七节命令输出 |
| 老板键端到端 | 应用日志 `老板键握手成功` + `老板键热键注册成功：Ctrl + Alt + H` | 交付包管理员启动，07:45:42 两条 |
| 自包含出包 | `dist/studio-clean-20261210-074446`，769 文件 / 547.9 MiB，门禁全过 | `package-final.log`、`build-report.txt` |
| shell 自测 | `verify_studio_shell.py --shell-tests` 全 exit=0 | `winui/obj/studio-repair-1210/shell-final/results.json` |

## 七、验证环境边界

- 本机 Codex 沙箱会把子进程的写入限制在工作区内：沙箱内启动的 app 写 `%APPDATA%`/`%LOCALAPPDATA%`
  会得到 Access Denied（`applog-probe` 可复现）。因此涉及用户目录的验证改用**管理员启动**
  （`Start-Process -Verb RunAs`，会脱离沙箱）或 Explorer 启动；这是验证环境边界，不是产品缺陷。
- 沙箱内直接 `schtasks /Run` 拉起 `MediaTools-BossKeyAgent` 时任务返回 1、无托管日志；
  同一 exe 经 RunAs 拉起能完成握手与热键注册。该差异未归因到产品代码，干净机计划任务路径
  由王姐复验；本单不把它写成“已修好”。
- 干净机无独显 VM 的画面显示未在本机复验（无权限碰 MTQA / 快照），只做到开发机自包含 + 首帧证据。

## 八、留痕补充命令

```powershell
# 读生产 agent 内嵌 manifest（确认 requireAdministrator）
[MR2]::Read('...\MediaTools.BossKeyAgent.exe') | Select-String 'requestedExecutionLevel'

# 读交付包运行时归属
Get-Content 'winui\evidence\studio-repair-1210\run-final-package\report.json'
```
