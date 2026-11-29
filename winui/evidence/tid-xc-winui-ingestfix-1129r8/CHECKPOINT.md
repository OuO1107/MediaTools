# 先拷后验修复结单 · r8 实时留档

- 任务：tid-xc-winui-ingestfix-1129r8；工作区沿用 `wt-mediatools-winui`，分支 `feat/winui-1127`。时区 Asia/Shanghai。
- 2026-11-29 08:14 +08:00：已读全局/成员记忆、近期 WORKLOG、r7 CHECKPOINT/review-findings/intermediate-runs、r5/独验报告及 CodeGraph 预查。CodeGraph 按 CardIngestService/CopyFinished 重新查询，确认服务、页面和测试调用边界。
- 三件在盘 diff 与 r7 一致；仅 `.gitignore` 是范围外既有受管改动，保留不提交。非收卡源码 30 件沿用父单指纹作保护。
- 2026-11-29 08:16 +08:00：五件现场文件原字节备份到 `backups/`，SHA-256 在 `baseline.json`；`r8-start.patch` 记录继承 diff。复制 r7 运行器到本目录；verify_final.py 的服务用例数从 21 更新为现有 22，未降低断言或通过条件。
- 复现 r7 最后发现：`case-20261129-081649-128831.json`，局部 csc 成功、真实服务回归 rc=1，错误精确为“缺隔离元数据的旧坏项必须迁移为待显式续验，而非永久冲突”。不是编译失败冒充红控。
- 最小补齐：在 `LoadManifestAsync` 的 Passed 一致性拒绝之后，把缺隔离元数据的 Corrupt 项迁移为 Copied/Incomplete，并提示显式继续校验。导入不打开内容，Retry 不新增内容读取。
- 2026-11-29 08:17 +08:00：启动同一夹具绿控、service、legacy、ui-types 与全部正负控串行执行。每项运行器记录实际快照 SHA；此前数字一律不作为最终结果。
- 首轮复跑发现两个边界：迁移条件过宽会把当前 v3 缺失副本的 Corrupt 误改为 Copied；批处理一次把参数作为单字符串导致五项 argparse rc=2。两者均未计通过；对应证据/修正已留在 `migration-filter-backup.json`，随后按逐项参数重新复跑。
- 2026-11-29 08:40 +08:00：最终 service `service-20261129-083303-226294.json` 为 22 用例/280 断言全 PASS；legacy 46 断言 PASS；ui-types PASS；三组正负控 `controls-all-20261129-083532-918996.json` 总结 PASS（负控按预期拒绝）；最终审计 `audit-20261129-084017-244158.json` 572 项全 PASS，五件源码 SHA 按审计记录。
- 未运行 MSBuild/restore/全量构建；不做 Windows/WinUI/真卡验收；不以 `.deja` 作门禁；不合并、不推送。
- 范围约束：状态板已由启动器登记为“已接活”；本单只授权 winui 与指定交付文件，不写范围外状态板、WORKLOG 或成员记忆，由王姐推进登记。
