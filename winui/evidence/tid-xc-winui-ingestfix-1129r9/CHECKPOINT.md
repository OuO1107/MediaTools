# 先拷后验修复结单 · r9 实时留档

- 任务：`tid-xc-winui-ingestfix-1129r9`；工作区 `wt-mediatools-winui`；分支 `feat/winui-1127`；时间口径 Asia/Shanghai。
- 2026-11-29 09:02 +08:00：已读全局/成员记忆、近期 WORKLOG、r7/r8 CHECKPOINT、r7 review-findings、独验不通过报告、启动器 CodeGraph 预查，并以真实符号补查 CodeGraph（索引提示服务源码已变，后续以当前文件为准）。
- 现场只有三件收卡源码/测试受管改动；另有范围外 `.gitignore` 既有改动，暂存区为空。本单不改生产源码，不碰既有范围外改动。
- 按任务先核 r8 指定最终证据：case 08:47:35、service 08:48:02、legacy 08:49:23、ui-types 08:49:42，以及 08:35:32 正负控与 08:40:17 审计；不无故重跑。
- 状态板已由启动器登记“已接活”；本单授权只含 winui 与指定交付文件，不改范围外状态板、WORKLOG、成员记忆，由王姐推进登记。
- 只读查指令时一度误将目录范围设为上级，已停止该查找，随后限定当前仓库；未改变任何文件或执行构建。
- 禁止事项：MSBuild/restore/全量构建、Windows/WinUI 真机验收、合并、推送；`.deja` 永不作门禁。
