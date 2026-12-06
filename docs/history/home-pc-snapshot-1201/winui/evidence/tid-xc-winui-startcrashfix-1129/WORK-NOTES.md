# 闪退修复轮工作记录

- FLEET-TASK-ID：`tid-xc-winui-startcrashfix-1129`。
- 开工：2026-11-29 17:52 +08:00（Asia/Shanghai）。工作区沿用 `wt-mediatools-winui`，分支 `feat/winui-1127`，基线 `9ec1aba`。
- 板行 `TASK-STATUS.md:1133` 已接活；板文件与 journal 不在本单可写路径，仅读取，不越界修改。请王姐侧推进状态。
- 前置：已读 fish/MEMORY、WORKLOG 最近条、claude 成员记忆、前轮交付与 CodeGraph 预查；项目内未检出 GLOSSARY/ADR/额外 CLAUDE/AGENTS。全局记忆“免自验”与当前任务的自检要求冲突，以本单要求为准。

## 原症状与反馈回路

- 原红信号来自任务书转述的王姐 Windows 真机采证（未取得原 result.json）：17:44，BUILD_RC=0，0.89 s 后退出 -1073741189 / 0xC000027B，window_seen=false，两处无 App 探针日志。
- 现有 `../tid-xc-winui-startcrash-1129/Collect-StartupCrash.ps1` 直接启动产物并观察 10 s；退出或无主窗均返回失败；同一命令留给修复后 Windows 再跑。
- VM 无 Windows/WinUI，本机不能运行上述原症状回路。按任务书明确许可先查静态可坐实错误、分程序集 csc/运行时夹具；不把替身夹具称作 Windows 闪退复现。

## 待证伪排序（不是根因结论）

1. 自动引导／模块初始化：预测生成入口或 SDK 初始化代码、版本配置存在在 App 前失败的依据。
2. App 类型牵连的程序集／类型加载：预测运行时类型检查可失败，即使 csc 可通过；优先核查新增字段与跨程序集继承/接口。
3. Windows 运行产物依赖错配：预测 exe/dll 与采证版本或输出依赖缺失，需真机清单/哈希才能确认。
4. App.xaml 合并资源：预测构造/InitializeComponent 阶段失败；当前无 App 日志使其降级，不能静态直接排除。

## 2026-11-29 17:58 +08:00 · 类型加载检查结果

- 运行 `python3 -I winui/evidence/tid-xc-winui-startcrashfix-1129/inspect_startup_types.py`，诊断器 csc RC=0，真实引用装载 RC=0。
- 复用前轮分程序集 csc 产物，`App` / `MainWindow` / `TrayApplicationIcon` / `AccentResources` 的基类、字段及声明方法签名均可解析，`TYPE_LOAD_FAILURES=0`。
- 证据：`types-20261129-175739-968309/report.json`、`type-load.log`。这排除了这组既有 DLL 在当前 Linux 运行时的简单缺失/签名装载错误；没有验证 Windows 真包的生成代码、模块初始化器、原生激活或 App 构造，不能据此判原闪退已复现/消除。

## 2026-11-29 18:14 +08:00 · Main 前诊断钩子与托盘注册检查

- 新增只读诊断器 `StartupEarlyTrace.cs`：通过 `.NET DOTNET_STARTUP_HOOKS` 在 Main 前安装 FirstChance/AssemblyLoad/UnhandledException/ProcessExit 观察，写入与前轮相同双落点；有 30 秒、64 条异常、128 个程序集上限，日志失败隔离，不加载业务类型、不设置 Handled/Observed。
- 新增 Windows 包装器 `Run-WithPreAppTrace.ps1`：校验载荷 SHA-256，仅进程范围设置 `DOTNET_STARTUP_HOOKS` 与宿主追踪变量，先做双落点可写性探测，调用前轮 Collect 脚本，finally 原样恢复环境；已有启动钩子时拒绝覆盖。
- 新增 `build_preapp_payload.py` 与 `payload/StartupEarlyTrace.dll`；简化后复跑 csc RC=0，SHA-256 `846b14e9cb7ae7abcc56e8340de313e56dfb26dbbbcd2bee7966eeae59c0ec10`，8704 字节。未运行 PowerShell/Windows exe。
- `verify_early_hook.py` 复跑十个夹具场景均 `PASS_PRE_MAIN_HOOK_FIXTURES_ONLY`：ModuleInitializer 红例保持 RC=-6 且无 Main 标记；前置钩子记录 `TypeLoadException/FIXTURE_PRE_MAIN_TYPELOAD`；绿例进 Main；双目录阻断不改变结果；宿主追踪文件生成。最终证据 `hook-check-20261129-184530-573168/report.json`。
- H.NotifyIcon.WinUI 2.4.1 的固定 DLL 通过 `RuntimeHelpers.RunModuleConstructor` 纯托管注册检查，输出 `NOTIFY_MODULE_INITIALIZER_PASS`；与 WinRT.Runtime 版本引用匹配。此只排除托管注册链，不排除 Windows 原生/宿主问题。复验证据 `types-20261129-184545-752362/report.json`。
- 简化代理复核后重新执行 csc、类型加载、夹具、载荷编译和 Python 语法检查，均通过；代理只改诊断文件可读性/重复，未改生产代码。
- 独立静态核查：恢复前后 snapshot 的 UI csproj 唯一 UI 增量是 H.NotifyIcon.WinUI `[2.4.1]`；bootstrap 开关、版本、RID、Windows manifest 未变；SDK 自动初始化器在 App 前执行 Bootstrap，失败可直接 `Environment.Exit(hr)`。这是启动边界和候选，不是根因结论；对照不是实际 00:44 正常包。

## 围栏

- 保留 9ec1aba 全部启动插桩；不改 748fa53 可见性与友元；不动 Ingest 校验和 4d9c98b 报告命名。
- 不全量构建、不 restore、不安装软件；只做窄范围自检。本地提交，带任务 ID，不推送、不合并。
- 原 `.gitignore` 修改及大量既有未跟踪产物保留；`.deja` 不作门禁。
