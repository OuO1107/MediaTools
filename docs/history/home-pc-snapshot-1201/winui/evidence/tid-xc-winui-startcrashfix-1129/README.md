# 闪退修复轮 · 验证入口

FLEET-TASK-ID：`tid-xc-winui-startcrashfix-1129`。时间：2026-11-29 17:58 +08:00。

## 用法先行：窄范围类型检查（不启动 WinUI）

供本轮执行者使用既有 .NET 10 SDK，对当前程序集及固定引用做元数据/运行时类型加载检查。不跑 MSBuild、XAML 编译器或 restore，不安装依赖。

命令：

```sh
python3 -I winui/evidence/tid-xc-winui-startcrashfix-1129/inspect_startup_types.py --initialize-notify-module
```

复验实测：csc RC=0，`TYPE_LOAD_FAILURES=0`；固定 H.NotifyIcon.WinUI 模块注册初始化输出 `NOTIFY_MODULE_INITIALIZER_PASS`。证据：`types-20261129-184545-752362/report.json`、`type-load.log`。脚本在独立时间戳目录中保存报告、执行命令及原始输出。它只能证明程序集引用、类型装载及该托盘 DLL 的托管注册链，不证明 Windows 引导、原生激活、XAML 或窗口显示。

接口草图：Python 负责收集既有 SDK/引用路径、csc 编译小型诊断入口并运行；C# 入口仅从参数接收待查程序集和显式依赖目录，输出程序集版本/引用与 `App` 相关类型装载结果。不调用生产业务方法，不修改设置、不触发 App 构造，不访问网络。

## 用法先行：Main 之前的临时诊断钩子

目的：下一轮仍运行原 exe、原 SDK 引导和原插桩，不改生产代码。在仅本次进程环境注入 `.NET DOTNET_STARTUP_HOOKS`，于 Main 前订阅启动期加载/异常观察。它不能修复故障，也不能保证捕获纯原生 fail-fast。

王姐在 Windows 的调用草图：

```powershell
powershell -NoProfile -File .\evidence\tid-xc-winui-startcrashfix-1129\Run-WithPreAppTrace.ps1 -ExePath .\src\MediaTools.WinUI\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\MediaTools.WinUI.exe
```

按输出找到本次证据：

- `EVIDENCE` 指向前轮 Collect 脚本的采证目录，`result.json` 记录 PID、退出码和已采集的日志。
- `PREAPP_EVIDENCE` 指向包装器的运行目录，内有 `preapp-result.json` 和宿主写出的 `host-trace.log`（如果生成）。`directory_writability` 仅是启动前的双落点写入预检。
- 在 `%LOCALAPPDATA%\MediaTools.WinUI\StartupDiagnostics` 和 `%TEMP%\MediaTools.WinUI-StartupDiagnostics` 按同一 PID 对照 App 日志和独立的 `startup-preapp-...-p<PID>.log`。

包装器先校验载荷，只注入进程环境并在 `finally` 中恢复；已有 `DOTNET_STARTUP_HOOKS` 则拒绝覆盖。不写注册表或系统配置。

核心设计（诊断单一方案，无业务接口变化）：
- `StartupHook.Initialize(): void`：遵守 .NET 官方无命名空间约定，只用 BCL；入口类型过滤，避免子进程受到日志钩子影响。
- 只观察前 30 秒，装载记录与异常记录有上限；ThreadStatic 重入守卫，日志错误隔离。记录类型加载/文件加载/COM/类型初始化异常与原文，不设置 Handled/Observed，不安装解析器，不修改返回结果。
- `verify_early_hook.py`：既有 SDK 的直接 csc 编译钩子与最小 ModuleInitializer 夹具；红例必须无 Main/无 App 标记但有 preapp 及原异常，绿例同样回路进 Main；双落点不可写时程序原结果不变，并核对 `.NET` 宿主追踪文件确实生成。这个夹具验证探针边界，不冒充原 0xC000027B。

命令与证据：

```sh
PYTHONDONTWRITEBYTECODE=1 python3 -I winui/evidence/tid-xc-winui-startcrashfix-1129/verify_early_hook.py
PYTHONDONTWRITEBYTECODE=1 python3 -I winui/evidence/tid-xc-winui-startcrashfix-1129/build_preapp_payload.py
```

复跑后的十个夹具场景结果均为 `PASS_PRE_MAIN_HOOK_FIXTURES_ONLY`；最终证据是 `hook-check-20261129-184530-573168/report.json`。当前载荷为 `payload/StartupEarlyTrace.dll`，SHA-256 为 `846b14e9cb7ae7abcc56e8340de313e56dfb26dbbbcd2bee7966eeae59c0ec10`，大小 8704 字节，清单在 `payload/SHA256.json`。Python 脚本语法检查 RC=0。VM 无 PowerShell，未用 PowerShell 解析或执行包装器，也未验证 Windows 原 exe 回路。

依据：微软 `.NET` startup-hook 设计文档，Context7 返回 v10.0.15（无 10.0.0 索引），约定是在 Main 前调用 `StartupHook.Initialize()`。本机实际使用 10.0.0 验证顺序。

## 原症状回路（仍由王姐在 Windows 执行）

沿用前轮 `../tid-xc-winui-startcrash-1129/Collect-StartupCrash.ps1`，具体轮次与命令以交付文件为准。原任务书提供的 result 仍是红信号；VM 不具备亲跑原症状的条件。只有 Windows 修复后重跑结果、双落点日志与主窗截图才能终验。
