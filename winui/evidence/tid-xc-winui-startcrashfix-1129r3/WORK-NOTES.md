# 闪退修复续 r3 · 实时记录

- FLEET-TASK-ID：`tid-xc-winui-startcrashfix-1129r3`
- 2026-11-29 20:52 +08:00：在办，定位阶段。沿用 `feat/winui-1127`、基线 `9ec1aba`；已读首轮交付、原 WORK-NOTES、r2 20:31 夹具报告、round1 两份 JSON；宿主 trace 全文由独立只读核查同步分析。
- 本单可写仅工作树与指定 DELIVERY。状态板本单行 1137 为「已接活」；不越权写板/journal/全局记忆/WORKLOG，由王姐推进。项目事实写本文件及交付「记忆写回」节。
- 已加载 diagnosing-bugs；任务书明确准许 VM 最小复现或说明真机限定，故不能把 Linux 替身夹具作为 Windows 原闪退复现。原症状红信号是 round1 `collector-result.json`：PID=9432、`0xC000027B`、无主窗；无 Windows 环境，原采集命令的修后闭环留家里 PC。
- 计划：①定位宿主/托管/WinUI 启动边界；②构造可证伪最小回路；③仅修证实根因，窄自检、独立复核、本地提交；无法证实时停止猜改，交明确卡点与下一轮取证命令。
- 围栏：保留 9ec1aba 插桩；不改 748fa53 友元、4d9c98b 报告命名与撤销刷新；不构建、不 restore、不装软件、不花钱、不合并、不推送。已有 .gitignore 改动、大量未跟踪件与 .deja 不作门禁、不纳入提交。

## 定位结果与明确卡点

- 宿主 trace 全文 293,240 字节、2,470 行；第 2449 行明确有 `STARTUP_HOOKS`，2452 行已加载 CoreCLR，2453 行为 launch 标记。它不是托管 Main 探针，不能把 deps/TPA 当 AssemblyLoad。
- 2457–2469 行 13 次 `0x80070005` 属于后台 breadcrumb 写入，2470 行的 0 是写入结果 false；不是 exe 退出码。默认 breadcrumb 目录与应用双日志落点不同。
- 按所存官方 v10.0.15 源码，breadcrumb 创建失败记录后返回 false，不直接抛出/传播 `0xC000027B`；不得据此改 ProgramData ACL、要求管理员运行或当根因修复。
- **纠正前轮判据**：无 preapp 日志不能单独证明钩子未执行或 Main 未进入；钩子首次写入前有入口过滤，且写失败可静默返回。原稿保留，新口径见 `SOURCE-AUDIT.md`。
- **本单卡住**：缺 stowed exception 原始 HRESULT/回溯/嵌套异常；本机无 Windows 运行与原生调试条件，不能定位到具体 WinUI/Bootstrap/业务环节。停止生产猜改，不删除托盘、不改自动初始化。

## 验证和留档

- 2026-11-29 21:02:08 +08:00：内联 `python3 -I` 全文审计 **14/14 PASS_INPUT_AND_BOUNDARY_AUDIT_ONLY**，含原红信号与 134 件围栏文件 SHA-256 全不变；结果 `trace-audit.json`。这不是业务回归通过。
- 2026-11-29 21:03:40 +08:00：主执行者亲取官方 tag URL 的四份源码，HTTP 200，原文/请求地址/SHA-256 留 `official-sources/`；按原文订正独立核查转述的源码行号。现场 runtime commit 的精确源码/二进制一致性未验。
- `NATIVE-REPRO.md` 给出不构建、不安装、不改系统配置的现有 x64 CDB/WinDbg 异常现场取证步骤。命令未在 Windows 执行；缺现有调试器就回报卡点，不自行安装。
- 本轮没有重复编译十个旧夹具；r2 已跑过，它们无法补齐 WinRT 原始异常。没有生产源码/配置修复，无原症状红转绿。
- 只提交本轮诊断证据和 round1 三份输入正本；不把证据提交写成“闪退修复提交”。最终提交号、暂存清单与 diff 校验见指定 DELIVERY。

## 记忆写回（限定项目内）

1. `STARTUP_HOOKS` 已传入不等于钩子已执行；无日志也不单独证明执行阶段。
2. breadcrumb 的权限失败是独立后台记账结果，不能用日志最后一行给业务归因；其默认目录与应用日志目录分开。
3. `0xC000027B` 是外层 stowed 码，要以异常记录/full-memory dump 中的原始 HRESULT 和回溯归因。

这些是本项目取证口径，已写入本文件及 SOURCE-AUDIT，不越界写全局/成员记忆或状态板。当前收尾状态为“卡住：根因未坐实”，不是“办完”或“修好”。
