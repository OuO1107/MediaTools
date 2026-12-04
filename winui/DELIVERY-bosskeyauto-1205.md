# 老板键自启 · 最终交付

主单：`tid-xc-winui-bosskeyauto-1205`。收口：`tid-xc-winui-bosskeyauto-1205-r3`。日期：2026-12-05（北京时间）。

## 状态与结论

**本轮收口清单已完成，待王姐办公室验收。** 本轮 controller **43 条断言 PASS**；platform 局部 csc PASS；pyright **0 errors / 0 warnings / 0 informations**。此前失败的“看护 tick 不自动重试计划任务”本轮通过。r3 没有修改生产代码、测试、断言或时限；未复现的前轮失败不冒认已查明根因。

复用主实现提交 `9d18d33`，分支 `feat/winui-1127`，工作树 `/home/hatch/workspace/fish/wt-mediatools-winui`。参数夹具 56 条、既有七份自测 7/7（730 条，另 12 条跨进程回读）沿用既有通过证据；本轮逐份核对报告 SHA-256 和全部输入源码 SHA-256，均无漂移，不冒称本轮重跑。

**没有运行或声称通过 Windows 构建、MSBuild、restore、XAML 编译或 Windows 真运行。VM 夹具不等于 Windows 真验。** 不注册或调用真实计划任务，不改系统配置，不推送。

板上仍为“已接活”。本单授权不含状态板、journal 或其他树外管理文件；需王姐按唯一 journal 推进“待验收”，办公室验收通过后再关行。

## 改动文件

以下路径相对上述工作树。主体全部复用 `9d18d33`：

| 文件 | 主单改动 |
| --- | --- |
| `winui/src/MediaTools.Windows/BossKeyLaunch.cs` | 新增四项启动参数的共用解析、`--params-file`、有界普通文件读取、原子写与交接锁。保留旧四位置参数入口。 |
| `winui/src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs` | 仅归一化两种参数入口；解析之后原身份、消息及父进程看护流程不改。 |
| `winui/src/MediaTools.Windows/BossKeyController.cs` | 构造时唯一一次后台自动尝试；固定任务静默触发、真实管道 PID 核验、握手后上线，管道心跳/EOF 看护与手动兜底。 |
| `winui/src/MediaTools.Windows/BossKeyNative.cs` | 仅增加读取真实管道客户端 PID 的窄方法；原身份、ACL、窗口及恢复方法不改。 |
| `winui/src/MediaTools.Windows/MediaTools.Windows.csproj` | 显式 Compile 清单加入 `BossKeyLaunch.cs`，不改依赖、目标框架或权限。 |
| `winui/tests/BossKeyLaunchSelfTest.cs`、`BossKeyAutoControllerSelfTest.cs`、`run_bosskey_auto_checks.py` | 新增参数夹具、controller 夹具及局部检查入口。 |
| `winui/tests/BossKeySelfTest.cs`、`CardIngestSelfTest.cs`、`IngestVerifySelfTest.cs`、`TimelinePageSupportSelfTest.cs` | 主单已订正四份过期夹具；生产协议、页面、服务和偏好结构没有为旧测试让步。精确补丁见 `baseline-tests/test-fixture-changes.diff`。 |

**r3 新改动仅本报告和本轮检查证据。** `git diff 9d18d33 -- winui/src winui/tests` 为空；未重画实现，未新增广泛审查。

## 自动启动状态机

```text
主窗取得 HWND → 构造唯一 controller → 后台排队一次，进入共用 gate
  → 取得同隔离目录 bosskey-launch.lock 的独占交接租约
  → 启动中 → 创建本次随机 pipe → 原子写 bosskey-launch.json
  → 普通权限静默执行 schtasks.exe /Run /TN MediaTools-BossKeyAgent
  → 等管道连接 → 读取真实客户端 PID → 沿用原身份核验
  → hello/status 序号匹配 → 运行中；实际热键注册结果独立展示
```

- 自动触发、等待连接及 hello 共用 **20 秒启动期限**；自动 hello 同时受原通信超时约束，不改 IPC。写参后再检查取消；关闭与真正触发通过 `_startupLock` 互斥。
- 未连接/未核验时的缺任务、锁冲突、写参失败、触发失败、超时或身份拒绝：关闭本次管道，安静回“未启动”，手动按钮可用。不显示原本隐藏的主窗，不自动请求 UAC，不重试任务。
- **已核验对端的 hello 失败不直接开放重拉**：进入断联确认，等真实 EOF。在线心跳失败、异常消息同样沿原普通权限窗口自救路径处理；没有 `Process` 句柄不等于进程已退出。
- 停止收到回执后仍等 EOF；停止超时或多余数据不假称退出，迟到的真实 EOF 才开放手动重启。停止、切页、tick、断联均不自动重拉。
- GUI 退出取消启动/通信并关闭管道；agent 沿原父进程与 EOF 清理路径退出，不变成独立常驻。原手动 `StartAsync` 方法体保留，只有用户显式按钮才走原 `runas`，主 GUI 不提权。
- JSON 恰好四项：`pipeName`、`mainPid`、`mainStartTicksUtc`、`mainHwnd`。临时文件 flush 后同目录替换；agent 只读，不删除、不消费，不写热键、偏好或新的 IPC 字段。参数读取有 **5 秒期限**、16 KiB 上限及普通本地文件限制。
- `bosskey-launch.lock` 是空的运行态句柄租约，不是持久设置；持有至本次交接结束，避免并发 GUI 覆盖尚未完成交接的参数。

协议、设置与身份语义红线保持：随机 pipe、当前 SID DACL、拒绝远程管道、Identification SQOS、真实管道对端 PID、主 PID/start ticks、SID/会话与 HWND 归属核验沿用原实现。自动模式按既定方案从本次真实管道取得 PID；手动模式仍对比 ShellExecute 返回 PID。`BossKeyProtocol`、`BossKeySession`、`BossKeyPreferences`、两端 manifest、`Program.cs`、`MainWindow.xaml.cs`、`App.xaml.cs` 与开工快照逐字节一致；没有新增身份锚或改 IPC。

## 最终自测结果与证据

证据根（下表证据路径均相对此处）：

`/home/hatch/workspace/fish/wt-mediatools-winui/winui/evidence/tid-xc-winui-bosskeyauto-1205/`

| 检查 | 最终结果 | 证据与本轮执行口径 |
| --- | --- | --- |
| BossKeyAutoControllerSelfTest | **43 条 PASS** | **r3 直接重跑**；`controller-20261204-194438-499582/result.json`。含 tick 不重试、握手后上线、停止等 EOF、断联不重拉及退出取消。 |
| 当前平台源码局部 csc | **PASS，rc=0** | **r3 顺跑**；`platform-20261204-194517-788086/result.json`，当前 8 个平台/agent 源文件、警告视为错误。不是工程或 Windows 构建，无运行断言数。 |
| 新 Python 入口 pyright | **0 错误、0 警告、0 提示，rc=0** | **r3 执行并记录**；`closeout-r3/result.json` 的 `pyright`。 |
| BossKeyLaunchSelfTest | **56 条 PASS** | 复用 `launch-20261204-192504-721459/result.json`，2 个输入源码哈希一致。含交接锁、参数读取期限、异常/超限拒绝与原子写。 |
| BossKeySelfTest | **86 条 PASS** | 复用 `baseline-tests/final-regression/bosskey-logic.json`，报告及源码哈希一致。 |
| CardIngestSelfTest | **52 条 PASS** | 复用 `baseline-tests/final-regression/card-ingest.json`，报告及源码哈希一致。 |
| IngestVerifySelfTest | **22/22 组，297 条 PASS** | 复用 `baseline-tests/final-regression/ingest-verify.json`，报告及源码哈希一致。 |
| SettingsPersistenceSelfTest | **54 条 PASS；另 8 条跨进程回读 PASS** | 复用 `baseline-tests/final-regression/settings-persistence.json`，报告及源码哈希一致，write/read 均 rc=0。 |
| SettingsRestoreSelfTest | **127 条 PASS；另 4 条跨进程回读 PASS** | 复用 `baseline-tests/final-regression/settings-restore.json`，报告及源码哈希一致，write/read 均 rc=0。 |
| SorterPageSupportSelfTest | **60 条 PASS** | 复用 `baseline-tests/final-regression/sorter-support.json`，报告及源码哈希一致。 |
| TimelinePageSupportSelfTest | **54 条 PASS** | 复用 `baseline-tests/final-regression/timeline-support.json`，报告及源码哈希一致。 |

既有七份合计 **730 条**；加 launch 56 与本轮 controller 43，证据覆盖合计 **829 条**，另 **12 条跨进程回读**。不是“r3 重跑 829 条”。汇总、每份报告 SHA-256、输入源码 SHA-256、边界复核及备份校验统一记录在 `closeout-r3/result.json`。

本轮直接执行的入口：

```sh
python3 -I winui/tests/run_bosskey_auto_checks.py --mode controller
python3 -I winui/tests/run_bosskey_auto_checks.py --mode platform
pyright winui/tests/run_bosskey_auto_checks.py
```

三项均 rc=0。controller 入口内部 `TMPDIR=/tmp`，持久证据仍写本单目录；避免长证据目录造成 Linux 套接字路径假失败。夹具注入任务触发器，以本机管道模拟应答；Win32 身份方法由桩记录。因此**不证明真实 Windows 身份校验、计划任务、UAC、热键、登录或桌面效果已实测**。

历史失败证据全部保留，不覆盖。旧两程序集分别 csc 的证据中 Controller/Launch 哈希早于当前版本，**不列为本轮当前通过项**；当前平台局部检查以上表 r3 结果为准。

## 办公室真构建与验点

1. 王姐完成 Windows 真构建、XAML/工程引用检查及完整部署。确认 `bosskey-agent/` 的 exe、dll、runtimeconfig 和依赖一并更新；VM 局部 csc 不能替代这一步。
2. 由王姐注册固定任务 **`MediaTools-BossKeyAgent`**。程序为实际部署的 `MediaTools.BossKeyAgent.exe`，参数为 `--params-file "<实际隔离设置目录>\bosskey-launch.json"`。应用不创建、修改或提权注册任务。
3. 目录真值链：`App.xaml.cs` 的 `ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI").LocalPath` → `Settings.FilePath` 所在目录 → `MainWindow` 传给 controller 的 `settingsDirectory` → `bosskey.json` 同目录。以办公室实际绝对路径注册，不能猜另一个 LocalAppData、旧 WPF 或日志目录。
4. 使用**同一登录账号、同一交互会话、最高权限**的任务，并允许普通 GUI 账号按需运行；不能用 SYSTEM、其他账号或非交互会话代替。实测普通权限 GUI 能 `/Run`，无 UAC、控制台或弹窗。
5. 登录任务以 `--minimized` 启动 GUI：不打开老板键页、不点按钮，agent 也能就位并响应已保存热键；主窗保持原可见性。任务返回成功不能当作握手成功；热键冲突应独立显示未布防。
6. 分别测试任务缺失、禁用/拒绝、错误 exe/参数路径、未连接、超时及并发 GUI：失败安静回落、不反复触发、不自动 UAC；人工修正后重启 GUI 才再次自动尝试。原手动授权成功和取消都要复验。
7. 复验不同 SID/会话、过期 main PID/start ticks、非主 PID 的 HWND 等原拒绝边界；正常旧四参数与 params-file 入口一致。在线终止 agent、主动断管、停止恢复、GUI 在触发/握手/断管确认中退出，检查恢复与释放、真实 EOF 前禁止重拉、无脱离主窗常驻。
8. 含空格/中文的实际隔离目录、登录初期权限与原子替换必须真验。GUI 重启后四项参数更新，无临时文件残留；`bosskey.json`、`settings.json` 不因自动启动被改写。

## 备份、范围与提交

- 主单冻结 9,495 份文件；初始清单、状态、既有源文件备份及 SHA-256 保留。主单范围证据见 `baseline-files.json`、`git-status-before.txt`、`scope-final.json`；未清理、回滚或 stash 任何既有产物。
- r3 改报告前先备份：`winui/backups/tid-xc-winui-bosskeyauto-1205-r3/DELIVERY-bosskeyauto-1205.md.before-final`。备份及原稿 SHA-256 均为 `3ac17644f977c5ec9a42868870a6aeab79a30ad0459f5d7689a61f26faa87472`；清单在同目录 `SHA256SUMS-before-final.txt`。
- 本轮对原协议/宿主边界 8 件及原 `.gitignore` 共 9 件复核开工哈希一致；`winui/src`、`winui/tests` 相对 `9d18d33` 无差异。未改 IPC、身份核验语义、主窗生命周期、系统配置或其他业务区域。
- 树内最终报告：`/home/hatch/workspace/fish/wt-mediatools-winui/winui/DELIVERY-bosskeyauto-1205.md`。
- 启动器登记的树外交付副本：`/home/hatch/workspace/fish/DELIVERY-winui-bosskeyauto-1205.md`，落地同一正文。
- r3 追加提交限定本报告及本轮证据，提交号见最终交件回执；不推送。不把未授权的状态板写入或办公室验收写成已做。

## 记忆写回

本轮没有新增已确认根因、用户偏好或需树外长期保存的新事实；复用证据、短 TMPDIR 与真验边界已写入本报告及本单证据。按授权范围未改成员记忆、全局记忆、WORKLOG、状态板或 journal。王姐据本报告登记待验收即可。
