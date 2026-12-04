# 老板键小进程静默自启 · 交付

任务：`tid-xc-winui-bosskeyauto-1205`。日期：2026-12-05（北京时间）。

## 状态与结论

**WIP 交接，尚未完成最终验收。** 既有七份自测曾 7/7 PASS（730 条断言，另加 12 条跨进程回读）；审查 r1 的 controller 43 条及平台 csc 曾通过。最新 r2 增加交接锁、关闭/触发互斥、已核验握手失败等待 EOF、5 秒参数读取期限；参数夹具已 56 条 PASS，但 controller 最新运行在“看护tick不自动重试计划任务”断言失败，后续平台检查因 `&&` 未执行。已将该失败场景的夹具启动时限由 150ms 调整为 2s，**尚未复测**。下文历史 PASS 不代表当前 r2 全部通过。按会话交接指令先提交 WIP，后续以 `.magpie/handoffs/` 交接文件继续收口；未做 Windows 构建。

沿用 `feat/winui-1127@42f2370` 的热工作区。开工冻结 9,495 份既有文件及完整 git status；不清理、不回滚任何未提交产物。不注册或修改计划任务，不动系统配置，不提交、不推送。

**未做 Windows 构建、MSBuild、XAML 编译或 Windows 真运行。** 办公室真实构建、任务注册及登录验收归王姐。

## 改动文件

生产部分：

| 文件 | 本单改动 |
| --- | --- |
| `src/MediaTools.Windows/BossKeyLaunch.cs`（新） | 四项运行时参数、原四位置参数共用解析、`--params-file` 读取、有界 JSON、同目录临时文件加 flush 后原子替换。 |
| `src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs` | 入口将两种参数形式归一化；参数解析之后的主进程/窗口/管道身份核验、消息循环与退出流程保持不变。 |
| `src/MediaTools.Windows/BossKeyController.cs` | 构造时后台排队唯一一次自动尝试；静默触发固定计划任务，管道取 PID 后握手；自动失败回到未启动，保持手动兜底；在线依管道心跳/EOF 看护。 |
| `src/MediaTools.Windows/BossKeyNative.cs` | 只增加从本次管道读取真实客户端 PID 的窄方法；原身份/ACL/窗口/恢复函数逐字不变。 |
| `src/MediaTools.Windows/MediaTools.Windows.csproj` | 显式编译清单仅增加 `BossKeyLaunch.cs`。不改依赖、目标框架或权限。 |

新增自测：`tests/BossKeyLaunchSelfTest.cs`、`tests/BossKeyAutoControllerSelfTest.cs`、`tests/run_bosskey_auto_checks.py`。

为达到既有七份自测全过，仅订正四份过期夹具（精确补丁见 `baseline-tests/test-fixture-changes.diff`）：

- `tests/BossKeySelfTest.cs`：使用现有协议版本 2 / 1MiB 上限；仍拒绝旧/未来版本、非法命令、超限与未知字段，补合法绑定往返和夹带绑定拒绝；未来偏好版本用 3 并验证原件不覆盖。
- `tests/CardIngestSelfTest.cs`：原 XML 完整性场景显式开启 XML；补默认跳过 XML、源文件不变、记账仅在应用域、跨日目录完整关联断言。
- `tests/IngestVerifySelfTest.cs`：保留原 22 组名称和顺序；补明确 XML 选项、真实 v3 迁移夹具、外部历史不覆盖/同域记录原位更新验证；保持伪造 Passed 等失败验证。
- `tests/TimelinePageSupportSelfTest.cs`：仅更新已存在的设置入口及 Python 3.10+ 提示，仍要求不自动下载安装。

生产协议、偏好设置结构、页面及服务代码不为旧测试让步。

## 自动启动状态机

```text
主窗已取得 HWND → 构造唯一 BossKeyController
  → 后台排队一次，进入与手动操作/心跳共用的 gate
  → 启动中（没有握手、没有假称注册）
  → 创建本次随机命名管道
  → 原子覆写同隔离目录的 bosskey-launch.json
  → 普通权限运行 schtasks.exe /Run /TN MediaTools-BossKeyAgent
  → 等待本次管道连接
  → 从管道取得真实 agent PID，核验 PID / SID / 会话 / 启动时间
  → 原 hello / status 序号匹配
  → 运行中（热键实际注册结果仍独立展示）

缺任务 / 触发失败 / 触发等待或连接超时 / 参数写入失败 / 身份或 hello 拒绝
  → 关闭本次管道 → 未启动，手动按钮可用
  → 不弹窗，不转 runas，不显示原本隐藏的主窗，不自动重试

在线 → 心跳失败 / 异常数据 → 连接中断，普通权限窗口自救；保持不可重拉，等真实 EOF
连接中断 → 真实 EOF / 已确认断管 → 已退出，可手动重启
停止 → stop 回执 → 等管道 EOF → 已退出，可手动重启
停止等 EOF 超时 / 多余数据 → 连接中断，继续等真实 EOF；没有句柄不等于已退出
主 GUI 退出 → 取消进行中的启动/通信并关闭管道 → agent 沿原父进程/EOF路径退出
```

- 生产触发及连接共用 20 秒等待期限；`hello` 沿用原通信超时，不改协议。
- 不保存“自启开关”；唯一一次排队只发生在窗口级 controller 构造处。停止、切页、心跳或断联均不会重新触发任务。
- 手动 `StartAsync` 方法体与开工备份逐字一致，仍由按钮显式 `runas`；保留 ShellExecute 句柄、早退退出码和旧进程防重拉守卫。
- 自动路径不依赖任务返回 agent 的 `Process`；临时打开真实管道 PID 对应进程仅用于原身份核验，随后释放。在线退出以管道心跳/EOF 判断。
- 原子文件恰好四个 camelCase 字段：`pipeName`、`mainPid`、`mainStartTicksUtc`、`mainHwnd`。不写入热键、偏好或新的 IPC 字段。agent 只读、不删除、不消费该文件。

## 与段 5 合同的对应关系

- 本任务明确变更早期合同的“只能按钮启动”：GUI 启动现在先静默尝试任务；依旧只有人工兜底可以请求 UAC，GUI 从不提权。
- 随机 pipe、当前 SID DACL、拒绝远程管道、Identification SQOS、双方真实管道 PID、主 PID/start ticks、SID/会话与 HWND 归属核验均保留。`VerifyProcess`、`VerifyWindow`、`VerifyPipePeer` 和 `CreateLocalPipe` 原函数未改。
- 自动模式无法将 PID 对比 ShellExecute 返回值，按任务书改为从本次管道真实客户端取得，再进入既有进程核验；手动模式仍对比 ShellExecute 返回 PID。
- 原 `BossKeyPacket/Wire`、`BossKeySession`、`BossKeyPreferences`、两端 manifest、主窗口生命周期代码及 agent 的参数解析后流程未变。证据：`evidence/tid-xc-winui-bosskeyauto-1205/contract-boundaries.json`。
- 段 5 文档含早期版本/命令及单窗口快照；开工现源码已有后续协议和绑定扩展。本单不将协议或设置倒改成旧文档，也不改变这些既有扩展。
- 保留主进程退出、管道 EOF、通信超时进入清理的原语义。没有独立常驻、轮询自启、自动 UAC、强杀或恢复成功保证。

## VM 验证证据

证据根：`evidence/tid-xc-winui-bosskeyauto-1205/`。部分文件名使用 UTC 时间，任务日期按北京时间。

| 检查 | 命令 / 结果 |
| --- | --- |
| 参数解析与原子写夹具 | `python3 -I winui/tests/run_bosskey_auto_checks.py --mode launch`：52 条断言 PASS；包括旧命令行、中文空格路径、64 位 HWND、缺参/坏 JSON/类型范围/未知字段、只读、覆盖、并发读写、失败清理。 |
| 自动启动状态机夹具 | `python3 -I winui/tests/run_bosskey_auto_checks.py --mode controller`：43 条断言 PASS；包括失败/超时、不重试、手动入口、身份/hello 拒绝、真正回执后上线、stop 后 EOF、停止超时/多余数据不得提前重拉、迟到 EOF、在线断管、GUI 在在线/触发/断管确认中退出。 |
| 真实平台源码局部类型检查 | `python3 -I winui/tests/run_bosskey_auto_checks.py --mode platform`：csc 警告视为错误，PASS；不是 Windows 构建。 |
| 两程序集边界 | 按两份 `.csproj` 显式 Compile 清单分别 csc，读取既有 InternalsVisibleTo 元数据：`MediaTools.Windows` 与 `MediaTools.BossKeyAgent` 均 rc=0；见 `assembly-boundary-*/result.json`。 |
| 新 Python 入口 | `pyright winui/tests/run_bosskey_auto_checks.py`：0 errors / 0 warnings；AST 解析 PASS。 |
| 既有七份 SelfTest | 开工核验 3 PASS / 4 过期夹具未通过；原失败证据保留在 `baseline-tests/summary.json`。最终结果待回填。 |
| 手动/协议/身份边界 | 12 项逐字/字节比对 PASS；见 `contract-boundaries.json`。 |
| 范围及最终文件校验 | 待交件前回填。 |

controller 测试注入任务触发器，并以本机管道模拟应答；Win32 身份边界由测试桩记录调用。因此这些结果**不证明 Windows 身份校验、真实任务、UAC、热键或桌面效果已实测**。

Linux 管道夹具使用短 `/tmp` 套接字路径，避免长证据目录触及 Unix socket 路径上限；持久测试结果仍写本单证据目录。实现前缺模块失败、首次夹具发现的解析异常漏接，以及该环境失配的失败记录都保留，不覆盖历史证据。

## 办公室部署与真验点

1. 王姐在办公室完成 Windows 真构建与完整部署，确认 `bosskey-agent/` 的 exe、dll、runtimeconfig、依赖一并更新。检查原手动启动仍能正常授权或取消；不以 VM csc 代替构建。
2. **任务名固定：`MediaTools-BossKeyAgent`。** 注册归王姐，不由应用自行创建、提权注册或修改。
3. 任务动作的程序为实际部署的 `MediaTools.BossKeyAgent.exe`。参数：
   ```text
   --params-file "<实际隔离设置目录>\bosskey-launch.json"
   ```
   路径必须是目标用户当前 `bosskey.json` 的同目录，不能用旧 WPF 设置目录或诊断日志目录。
4. 目录真值链：`App.xaml.cs` 的 `ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI").LocalPath` → `Settings.FilePath` 的目录 → `MainWindow` 传给 controller 的 `settingsDirectory` → 原 `BossKeyPreferences` 的 `bosskey.json`。本单直接复用该目录，不另猜 `%LOCALAPPDATA%` 拼接规则；请以办公室实际解析路径注册绝对参数。
5. 任务必须使用**同一登录账号、同一交互会话、最高权限**，并允许普通 GUI 账号按需运行；不要配置为 SYSTEM、其他账号或非交互后台会话。验证普通权限 GUI 可以 `/Run`，过程中无 UAC、控制台或弹窗。权限不符只应未启动，不得以主 GUI 提权修正。
6. 由既有主程序登录任务以 `--minimized` 启动：未打开老板键页、未点启动按钮时，agent 自动就位；按已保存热键实际可用。主窗保持原启动可见性，其他页面工作流不变。
7. 分别验证任务未注册、禁用/拒绝运行、错误 exe/参数路径、agent 未连接与连接超时：安静回到“未启动”，手动按钮可用；等待后无重复触发或 UAC。修好注册后重启 GUI 才再自动尝试。
8. 验证 `hello` 以前不报“运行中”；热键冲突应独立显示“未布防”，不能把任务 `/Run` 返回成功当作握手成功。
9. 复验原身份拒绝：不同 SID/会话、过期 main PID/start ticks、不属于主 PID 的 HWND 均拒绝；正常手动与 params-file 入口结果一致。
10. 在线强杀 agent、主动断管、点“停止并恢复”、关闭主 GUI、在触发/握手中退出 GUI，核对旧合同的恢复/释放与退出边界；无自动重拉、无脱离主窗常驻。停止要等真实 EOF 后开放重拉。
11. 重启 GUI 后核对 JSON 的随机 pipe/PID/ticks/HWND 已更新、四项完整、无临时文件残留，`bosskey.json` 与 `settings.json` 未因自启发生改写。含空格/中文路径、登录初期文件权限与替换行为须真机复验。

## 备份、范围与审查

- 初始清单：`baseline-files.json`；初始状态：`git-status-before.txt`。
- 既有源文件修改前备份在各自同目录 `backups/tid-xc-winui-bosskeyauto-1205/`；首批 5 件 SHA-256 见 `SHA256SUMS-before.txt`。追加测试备份及最终哈希待回填。
- `.gitignore` 原有未提交改动保持原字节；不读 `.deja` 作门禁，不清理任何旧证据/未提交文件。
- Standards / Spec 两轴审查：待回填，不将 pending 当通过。

## 状态板与记忆写回

本单可写授权仅工作树内 `winui/` 老板键相关文件与必要 tests。没有改写树外状态板、journal、WORKLOG、全局或成员记忆。开工板面已存在本任务“已接活”行；交件时需王姐从唯一 journal 正式推进到“待验收”，办公室验收通过后再关行。

无新增用户偏好或系统配置需要长期记忆。可复用的现场注意点已归档本报告（Windows 真构建归王姐、隔离目录真值链、夹具边界及 Linux 短套接字路径），不另写一份代码结构记忆。
