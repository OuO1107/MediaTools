# Studio修C3 取证工具返修交付 R8

日期：2026-12-10（北京时间）；FLEET-TASK-ID：`studio-repair-1210-r3`。

结论：两取证脚本已修为 UTF-8 BOM，Windows PowerShell 5.1 解析通过；开发机 PS 5.1 passive/probe 实跑均完整采集。应用代码未改，MTQA 与快照未触碰，C 本体未定位。

原路径已更新：

- `winui/evidence/studio-repair-1210-r3/collect-render.ps1`
- `winui/evidence/studio-repair-1210-r3/trace-render.ps1`

## 取证结果

- PS 5.1.26100.9818、代码页936的修改前解析报告：`tools-r8/parse-before.json`；每个脚本5个解析错误，包含中文乱码和字符串/语法结构错误。
- 修改后报告：`tools-r8/parse-after.json`；两文件前缀均为`EF-BB-BF`，解析错误均为0。
- 实测复现旧编码解析失败：`tools-r8/wrapper-before/fw-passive-collect.log`。约0.19秒内 wrapper 已落盘 START、子脚本解析错误、EXIT 1、DONE 与 done 文件。这证实“collect解析错误”本身不会令已启动的 wrapper 没有外层日志。
- 真实脚本回归：`tools-r8/verify-run-1703/verification.json`。缺 exe、OutDir 已存在两类失败均退出码1且各自留入口日志；passive/probe均退出码0、manifest=captured、各6张PNG、图片哈希匹配、前台句柄不变。开发机屏幕图已目视检查；仅证明开发环境工具链可用，不代表MTQA结果。
- `tools-r8/trace-gate/non-admin/`证明ETW普通权限门禁会留下入口和错误日志；没有管理员令牌，本轮没有实采WPR/ETW。
- 工具旁包：`dist/studio-forensics-tools-r8-20261210-1713.zip`，SHA256 `8069C54013EBE4D20EEEE762644E545BE2B28A9C5AB2C797EF7DB60E78287DB1`；包内脚本与上列原路径一致。不要再使用有缺陷的145153旧旁包。
- 分组路由核验：`tools-r8/route-check.json`，本会话 asked=`group/gpt`、asked_effort=`high`；无子代理。

## collect 外层日志缺失原因

**现有回执不能确定上轮 MTQA 的具体调度失败点。** 回传只包含4个ETW步骤日志，不包含两份collect外层日志、done文件或任务结果。只读核了宿主驱动源码：schtasks Create/Run 的输出和退出码被丢弃，随后无条件记 `task-started`；宿主180秒只轮询done文件。因此 `task-started` 不证明任务成功创建或运行，180秒也不证明collect执行了180秒。等价客机wrapper实测说明，如果它实际启动，旧collect的解析错误会由PowerShell写进外层日志，而不是令日志消失。

可判定的是调度观测不足；不能臆断具体是Create失败、Run失败、任务登录态、入口启动或日志目录权限。王姐重跑后如仍缺日志，请补对应schtasks Create/Run返回码与错误、任务最终状态/LastTaskResult、TaskScheduler Operational 对应事件；无需提供密码。详见 `MTQA-取证清单.md` 的R8补充。

R8增加入口side log、异常记录、WPR启停边界及每张图采集前后标记，不更改截图算法或应用代码。任务按替代口径核查：主人2026-12-10批准的 rg 调用链与逐条源码行号，查询原文/要点见 `tools-r8/calls.txt`、`tools-r8/WORKLOG.md`；不称CodeGraph或查图通过。

当前成果在 `feat/studio-ui-refactor`；尚未合并主线，也未删除分支。工作树后续提交/推送状态以本目录信件回执与Git记录为准。

## 提交与通知

- 提交 `a23fdd46f0751a2ce677f438cfbefe5624fd9020` 已推送至既有 `origin/feat/studio-ui-refactor`；包含仅工具与证据/文档的改动，未改应用代码。分支未合并。
- R2待决信已发（HTTP 200）：`letters/20261210T091810Z-codex-home-Studio-C3.txt`。
- 待决群播报已发，messageId `1893`。
- 已请求王姐重跑；若仍缺外层日志，补回任务Create/Run结果、LastTaskResult和TaskScheduler事件，以查明具体调度失败点。
