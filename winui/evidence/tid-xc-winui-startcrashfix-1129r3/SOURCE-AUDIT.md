# Round 1 宿主追踪全文核查

任务：`tid-xc-winui-startcrashfix-1129r3`。以下区分现场原件、官方源码对照与尚未知事项。**结论不是“根因修好”。**

## 现场证据

输入正本：`../tid-xc-winui-startcrashfix-1129/round1-results/`。

- `host-trace.log`：293,240 字节、2,470 行。独立只读核查已逐行处理，含第 2440 行完整 TPA 长列表；后附机器审计再次按全文核对计数与关键断言。
- `collector-result.json:8–14`：PID 9432，进程已退出、应用退出码 `0xC000027B`、未观察到主窗口。时间窗 `20:25:06.8809298–20:25:08.4141710 +08:00` 是采集脚本总窗口，**不重新宣称它就是进程寿命 0.89 秒**；0.89 秒仅是更早轮次任务书所述现象。
- `preapp-result.json:7–18`：两个应用诊断目录可写，宿主 trace 存在；`collector_exit_code=1` 是采集器结果，不是 exe 的退出码。

| trace 行 | 现场能证明什么 | 不能证明什么 |
|---|---|---|
| 31、43、50、54 | runtimeconfig 可读，选中系统 .NET 10.0.15，framework-dependent，hostpolicy DLL 已加载 | 不能保证 WinAppSDK 或 WinUI 初始化成功 |
| 2439–2450，尤其 2449 | 打印出的运行时属性中确有 `STARTUP_HOOKS` 指向 `StartupEarlyTrace.dll` | 不能说环境变量丢失；也不能说钩子 Initialize 已执行 |
| 2451–2452 | 确定 CoreCLR 路径并实际加载 `coreclr.dll` | 不等于受管 Main 已进入 |
| 2453 | `Launch host` 已输出；按 v10.0.15 官方源码控制流，对应 create_coreclr 成功之后的分支 | 不是 `coreclr_execute_assembly` 已进入或 Main 已执行的探针；源码对照并非现场 DLL 精确二进制验证 |
| 2454–2456 | breadcrumb 写入启动，明确是后台线程及其回调 | 后台日志顺序不能定位主线程的同步致崩点 |
| 2457–2469 | 13 次 breadcrumb 创建失败，HRESULT `0x80070005` | 不能直接认定它产生了应用的 `0xC000027B` |
| 2470 | `End breadcrumb write 0`，写入循环的布尔失败结果 | 不是应用退出码 0，更不是成功启动 |

全文无 `System.StartupHookProvider.IsSupported` 或 `StartupHookSupport` 显式禁用项。**只排除“打印出的运行时属性显式禁用钩子”，不能证明实际执行到了其判断。** deps/TPA 是待解析路径/受信平台程序集列表，不是 AssemblyLoad 事件，不能用其证明托盘、WinUI 或 Bootstrap 已执行。

## 为什么 breadcrumb 权限错误不能直接当根因

官方 `dotnet/runtime` **v10.0.15** 源码对照：

- `src/native/corehost/hostmisc/pal.windows.cpp:153–162` 的 `pal::touch_file` 在 `CreateFileW` 新建失败时记录 HRESULT，返回 `false`；该分支不是抛出 `0xC000027B`。
- 同文件 `343–358`：默认 breadcrumb store 是 `%ProgramData%\Microsoft\NetFramework\BreadcrumbStore`，**不是**包装器测试的两个应用日志目录。双落点可写不能反证 breadcrumb 目录有权限。
- `src/native/corehost/hostpolicy/breadcrumbs.cpp:40–60`：后台回调逐项写入，失败令 `successful=false` 并继续；末尾的 `0` 来自这个布尔值。
- `src/native/corehost/hostpolicy/hostpolicy.cpp:410–426`：先检查 CoreCLR 创建结果，再进入运行应用路径；`:230–254` 则是 launch 日志、启动 breadcrumb、调用 execute_assembly 的实际顺序。后台回调与主线程交错，最后一行不等于故障位置。

以上四份官方源码已由主执行者亲自按 tag URL 取得 HTTP 200 并保留原文；`official-sources/manifest.json` 记录时间、请求/最终 URL、字节数及 SHA-256。**此处行号以亲取原件为准，已订正独立核查转述的旧行号。** `StartupHookProvider.cs:19–35` 的默认开关语义也已在所存原文核对。

因此，**存在 breadcrumb 权限失败是事实；它就是本次业务闪退根因，证据不成立。** 本单不改 ProgramData ACL，不用“管理员运行”、清配置或升级运行时替代定位。

源码依据（已核对，未声称和现场 commit/DLL 逐字节一致）：

```text
https://github.com/dotnet/runtime/blob/v10.0.15/src/native/corehost/hostmisc/pal.windows.cpp
https://github.com/dotnet/runtime/blob/v10.0.15/src/native/corehost/hostpolicy/breadcrumbs.cpp
https://github.com/dotnet/runtime/blob/v10.0.15/src/native/corehost/hostpolicy/hostpolicy.cpp
https://github.com/dotnet/runtime/blob/v10.0.15/src/native/corehost/hostpolicy/hostpolicy_context.cpp
https://github.com/dotnet/runtime/blob/v10.0.15/src/native/corehost/hostpolicy/coreclr.cpp
https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/StartupHookProvider.cs
```

现场自报 runtime commit 是 `8e0f8ed2312954727f8919d7d1c2f78b483b4ee7`；本轮未取得该 commit 的公开源码，**不把 tag 对照冒充其精确校验**。源码行号均指上述 tag。

## 纠正上一轮判据

上一轮交付第②节“无 preapp 日志但目录可写 → 故障仍在 startup hook 之前、纯原生层”等表述过强，本轮撤回这个推断，保留原文件作为历史记录。

理由：`StartupEarlyTrace.cs:27–32` 首次写入前仍有入口程序集读取/过滤；`:114–119` 允许双落点写失败后静默返回。无 PID 日志只证明**未取得日志**，不能单独证明钩子未执行、Main 未进入或故障一定是纯原生。

当前 `STARTUP_HOOKS` 已传入，继续只重跑相同十个 Linux 钩子夹具不会补上 Windows 的异常现场。

## 尚缺什么，为什么停止猜改

`0xC000027B` 是 WinRT stowed 外层异常码。真正 HRESULT、原始回溯、可能的嵌套异常在其参数指向的结构中；退出码和宿主 trace 没有这些内容。现有资料不足以把故障落到 Bootstrap、生成入口、XAML 激活、托盘或某一业务调用。

本机是 Linux，无 wine/pwsh/cdb/windbg，不具备原程序原生复现条件。旧 ModuleInitializer 夹具的 `TypeLoadException` 与 RC=-6 不是原 `0xC000027B`，不能用它的红绿替代业务修复验收。

下一步不是扩大生产 diff，而是按 `NATIVE-REPRO.md` 在同一失败产物上捕获异常记录与 full-memory dump。拿到可归因现场后，再依“定位 → 原症状复现 → 最小根因修复”继续。本轮不以猜测关闭 bootstrap、删除托盘或回滚已验收修复。
