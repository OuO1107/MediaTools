# 闪退修复四轮 · 实时记录

- FLEET-TASK-ID：`tid-xc-winui-startcrashfix-1129r4`
- 2026-11-30 02:33:31 +08:00：在办。沿用 `feat/winui-1127`，起点 `d5fee2724b34ad31b37fdf881bda220e56b4d266`；已读工作记忆、近期 WORKLOG、claude 成员记忆及 CodeGraph 预查，随后按真实符号补查调用关系。
- 可写仅本工作树及指定 DELIVERY。状态板本单已由启动器登记为「已接活」；不越界写板、journal、全局/成员记忆及 WORKLOG，项目记忆在本文件和交付中写回，由王姐推进板行。
- 已加载 diagnosing-bugs。任务明确根因已由真机 CDB 钉死、不再定位，故不重做假设/插桩轮；原始失败信号直接采用本轮亲读的 r3 原生记录。Linux 无法重放 Windows WinRT 事件订阅，且本单只授权单文件语法级自查，不制造替身运行通过来冒充原症状红转绿。真机闭环由王姐终验。

## 已核对的硬证据

1. `../tid-xc-winui-startcrashfix-1129r3/native2-20261130-022432/native2-debugger.txt:4939-4959`：`System.Runtime.InteropServices.COMException`、`HResult: 80070490`，调用链 `WinRT.ExceptionHelpers.ThrowExceptionForHR` → `EventSource.Subscribe` → `AccessibilitySettings.add_HighContrastChanged` → `App.OnLaunched`。`:5058-5071` 是同一异常对象及同源托管栈。
2. 同文件 `:2548-2575`：老板键首次读 `bosskey.json` 的 `FileNotFoundException`、`80070002`。当前 `BossKeyPreferences.cs:104-121` 在自己的构造函数内直接捕获 `FileNotFoundException` 和 `DirectoryNotFoundException`；字段初始化已给出默认热键、默认选项、空绑定和未保存状态，不依赖 MainWindow 或全局兜底。该文件无需修改。
3. `App.xaml.cs` 原先只在 `OnLaunched` 外层记录后重抛，导致可选外观订阅失败阻断后续托盘、激活和结束标记。

## 修改边界与方案

- 唯一拟改生产文件：`winui/src/MediaTools.WinUI/App.xaml.cs`。
- 仅在高对比度订阅处增加局部异常隔离，沿用既有 `ReportRuntimeFailure` 提示入口；成功后置订阅标记，关闭时仅撤销已成功订阅的处理器。
- 不改 `UISettings.ColorValuesChanged`、高对比度回调、UI 线程排队和主题应用；不改 StartupTrace 实现和已有阶段调用。
- 不改 bosskey；不加入会把权限/I/O 故障误当不存在的 `File.Exists` 判断。
- 不解释或修复 `80070005` 双落点拒写，不动 XAML、项目配置、外部目录权限或其他功能。

## 备份与范围基线

- 改前备份：`winui/backups/tid-xc-winui-startcrashfix-1129r4/winui/src/MediaTools.WinUI/App.xaml.cs`。
- 改前 SHA-256：`aae258037ff1b3daabdc2402c412c68c942828aea04988f09e7cc5889705486d`；清单位于该备份目录 `SHA256SUMS`。
- `baseline.json` 记录 957 件原受管文件及 r3 只读目录内 21 件证据的改前校验值；已有 `.gitignore` 修改及未跟踪件均保留，`.deja` 忽略，不作交付门禁。

## 验证计划与未验边界

- 只对目标 C# 做单文件 Roslyn 语法诊断；用内存中的语法错误副本作负控，不运行 WinUI，也不把语法通过写成整包编译通过。
- 复核生产 diff、订阅成功/失败分支及 bosskey 构造器本地 catch；核对 StartupTrace 与 r3 输入字节未变。
- 不运行 restore、MSBuild、整包构建、Windows 程序或任何 UI 替身；真机构建、启动、成功订阅后的外观跟随及退出待王姐终验。

## 已落地与自查结果

- 2026-11-30 02:38:30 +08:00：代码处理完成，待真机终验。生产 diff 仅 `App.xaml.cs` 一件，`+16/-2`；高对比度订阅局部降级、成功标志及对应关闭清理已落地。`production.patch` 封存实际 diff。
- `python3 -I winui/evidence/tid-xc-winui-startcrashfix-1129r4/verify_scope_and_syntax.py`：最终 RC=0，结果 `PASS_SINGLE_FILE_SYNTAX_AND_SCOPE_ONLY`。App 与未修改的 BossKeyPreferences 分别单文件语法解析 RC=0、0 error；独立负控 RC=1、CS1024，符合预期。不是语义/类型检查、WinUI 编译或运行验证。
- 首轮检查工具编译 RC=1：Roslyn 依赖 .NET 9、已有引用是 .NET 10，CS1701 被工具的 warnaserror 升格；未进入生产源码解析。按仓内 `check_bosskey_page_syntax.py` 既有做法，仅给本单检查工具使用 `-nowarn:1701,1702` 后重跑通过，未改项目配置。失败证据在 `syntax-20261130-023553-741352/report.json`；成功证据在 `syntax-20261130-023710-820365/report.json`。首版脚本已备份并记录 SHA-256。
- `git diff --check`：RC=0。`final-audit.json` 证明其余 956 件原受管文件和 r3 只读目录 21 件证据 SHA-256 均未变化；已有 `.gitignore` 修改保持原值。
- StartupTrace 实现及原有调用序列逐字不变；实现片段 SHA-256 为 `660c9c15f493e4240866ac5cc94b4bfb760165407b40124bf6604320963abf42`。
- 独立只读静态复核：无必须修订项，见 `STATIC-REVIEW.md`；不冒充真机验收。
- 没有本单新增生产配置、XAML 或老板键修改，没有构建、restore、安装软件、付费调用、推送或合并。本单未请求提交，未创建新提交；成果为 `feat/winui-1127` 工作树修改，HEAD 仍为 `d5fee27`。
- 状态板只读仍为「已接活」，请王姐推进「待验收」。指定 DELIVERY 在工作树外的授权位置留交付；不越界修改板、journal、WORKLOG 或成员记忆。

## 记忆写回（仅项目内）

1. 本案真正中断启动的是 WinRT 高对比度事件 add 的 `COMException 80070490`，不是看到的老板键首次缺文件，也不能据此解释双日志目录的 `80070005`。
2. `BossKeyPreferences` 已在构造器本地直接接住缺文件/缺目录，沿用默认热键、默认选项、空绑定、`HasSaved=false`、`LoadError=null`；不为消除一次机会异常而加 `File.Exists` 或改成全局吞异常。
3. 可选高对比度监听失败现在只留下既有运行提示；成功订阅才撤订阅。此为源码事实；真机修后启动、事件成功分支和退出仍未验。
4. 自查工具须明确写「单文件语法」，即使 RC=0 也不是 WinUI 编译通过。本单保留首轮工具失败与语法负控证据，避免被后续接手者误读成原症状红转绿。

以上写回本文件及指定交付，不触碰只读的 r3 记录或全局记忆。
