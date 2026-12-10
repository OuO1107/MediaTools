# 取证工具退回修复 R8

2026-12-10 16:36 +08:00 开工；group/gpt / high，未开子代理。只改取证工具与留档，不改应用，不接入 MTQA 或快照。当前分支 feat/studio-ui-refactor，开工工作树干净。

替代口径，主人 2026-12-10 批准。改动前读取两份脚本全文；只读宿主QA工作区已回传的 run-forensics-r7.log、fw-*-etw-*.log，以及驱动 run-forensics-r7.ps1、fw-step.ps1。没有执行这些QA驱动，也不复制其中凭据。

关键调用链（逐条源码核实，查询原文另存 calls.txt）：宿主 Run-Guest-Step 使用 schtasks 创建并运行任务，但所有 schtasks 输出均丢弃且没有检查 LASTEXITCODE；无条件输出 task-started。客机 fw-step.ps1 在调用 collect-render.ps1 **之前**就写 FW-STEP-START。返回资料没有 collect 的外层日志/完成文件，因此只能把故障阶段缩到外层入口/落日志之前；不能把180秒宿主等待时间当成 collect 实际运行时间。具体是任务未成功创建/运行、启动身份/登录会话、入口文件或日志目录权限哪一项，当前回传未含任务结果及权限证据，不猜。

先在本机 Windows PowerShell 5.1 复现两个脚本的解析，再复现同等 wrapper 在 collect 解析失败时是否仍留下外层日志。补丁仅针对经证实缺陷；需要王姐补回的调度证据在最终交付中单独列出。

2026-12-10 16:58 +08:00：真实 Windows PowerShell 5.1.26100.9818 / 默认代码页936，两个旧脚本各5个解析错误，证据 parse-before.json。等价外层入口实跑，0.19秒内留下 START、全部解析错误、EXIT 1、DONE 及 done文件，证据 wrapper-before/。因此“collect解析失败导致外层日志也消失”不成立；MTQA外层入口未留痕的具体原因仍缺现场调度证据。第一次验证因遗漏进程级 Bypass 被执行策略拒绝，未改系统策略；补带 Bypass 后成功复现。

2026-12-10 16:59 +08:00：两原路径工具补 UTF-8 BOM；加立即落盘的入口/错误日志、WPR前后标记、每张截图调用前后标记。collect入口日志在OutDir旁边，拒覆盖、缺程序、权限门禁等早期失败也留痕；不改变应用和抓图算法，不推测PrintWindow卡住。日志无法证明“未被调起”时的具体原因，须与外层任务观测一起判断。

2026-12-10 17:00 +08:00：parse-after.json确认两文件EF-BB-BF、PS5.1零解析错误。trace普通权限门禁拒绝，中文正确且入口/异常落盘（trace-gate/non-admin），未实采ETW。首轮采集因命令传入真实AppDir实际启动了应用（证据目录虽名missing-app，但不是缺程序测试）；6张图/manifest均生成。亲看图发现主屏screen被其他窗口遮挡，PrintWindow有Studio内容，因此不拿该轮screen当呈现证据；保留原件，后续用既有VDD位置重新验证。没有改动应用或系统设置。

2026-12-10 17:10 +08:00：可复用verify-tools.ps1在真实PS5.1完成缺exe/拒覆盖两失败分支和passive/probe完整实跑，各6张图、哈希匹配、前台句柄不变。证据verify-run-1703/verification.json；亲看passive/t4-screen.png与probe/t18-screen.png，Studio内容正常，只证明开发侧工具可运行，不代表MTQA通过。前两次验证器运行失败：全目录扫描发现另两个仅开发用脚本同样无BOM（trace-calls.ps1 / verify-render-evidence.ps1，不是本次旁包或QA调用入口，未改动）；随后PS5.1的Stop策略将预期子进程stderr转成了验证器异常，改为隐藏Start-Process分别保存stdout/stderr后通过。失败证据目录保留，不删除、不用它们充作通过。

本轮未触碰QA目录内文件，仅只读宿主已落盘证据；未接入MTQA。首条验证命令含未校验绝对路径的可选递归删除，被自动审批拒绝；实际未执行删除，后续用全新时间戳目录验证，未重试删除。所有日志、脚本和旁包均落本项目路径。
