# 对账缺陷修复 · tid-xc-winui-reconcile-1129r4

- 开工：2026-11-29 15:18 +08:00（Asia/Shanghai）。分支 `feat/winui-1127`；基线 `37fcd12a652acca00ff9c749022ddd6fb04bc755`。
- 状态：在办。只修同秒 CSV 源报告覆盖与 OnScan 收尾按钮刷新顺序。
- 依据：`/home/hatch/workspace/fish/DELIVERY-xc-winui-reconcileaudit-1129r2.md`；原反例在 `/home/hatch/workspace/fish/reconcile-collision-evidence-1129/`。
- 方案：报告日期秒前缀＋GUID 批次标识、排他创建；CSV 内容/返回路径接口不变。页面仍按本批精确源路径留存，不猜最新文件，保留留存目标的防重名后缀。OnScan 同步共享清单后补 UpdateControls。
- 本目录保存改前备份/校验、复用工具来源与适配 diff、改前红灯、改后报告独立性、按钮控制流及冒烟回归。
- 不动收卡白名单链、撤销算法、协调器业务体、清单格式、其他页面/服务；不运行 MSBuild、XAML、正式构建、依赖还原、Windows UI。`.deja` 不作门禁。
- 授权围栏不含 TASK-STATUS.md、journal、WORKLOG.md、成员记忆；这些文件只读。启动器板行目前为“已接活”，交付后由王姐授权侧推进。
- 此文件也是本单就地留档入口；后续阶段追加结果，不改旧证据。

## 15:21 +08:00 · 改前红灯已复现

- `run_defect_checks.py --expect before`：Roslyn rc=0、真实服务 rc=0，复现 `REPRODUCED_WRONG_BATCH_CSV`。第一批源 SHA-256 从 `1E69C70176BB929430E19EABFB58DF22328503259C2B67228E2977C6F08B5A71` 变为 `769AF3ACBFDD96E913B22036B97399CF8EC4F0D46607BF93128010FDFD484BAE`。
- 精确证据：`before-20261129-152033-317440/report.json`。按钮控制流后置刷新为 false，空清单/已撤销清单→新可撤销清单的两个状态模型均红。
- 新正向断言先在未改代码上跑：`after-20261129-152058-759745/report.json`，编译 rc=0、运行 rc=-6，错误“同秒两批仍共用报告路径”；runner rc=1。此为预期负控，不计 PASS。
- 改前备份三件全部校验相同，见 `baseline.json`、`backups/SHA256SUMS`。随后仅在三个围栏产品文件实施最小修改。
