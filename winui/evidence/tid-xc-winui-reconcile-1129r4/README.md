# 对账缺陷修复 · tid-xc-winui-reconcile-1129r4

- 开工：2026-11-29 15:18 +08:00（Asia/Shanghai）。分支 `feat/winui-1127`；基线 `37fcd12a652acca00ff9c749022ddd6fb04bc755`。
- 状态：两处修复与本地自证完成，准备本地提交，待王姐验收。只修同秒 CSV 源报告覆盖与 OnScan 收尾按钮刷新顺序。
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

## 15:25 +08:00 · 定向绿灯与过程失败

- 最终定向报告 `after-20261129-152421-052937/report.json`：编译/运行 rc=0，真实同秒两批各自独立；第一批哈希前后不变；两批页面留存及同批重复留存均与各自源一致；96 个并发报告路径唯一，共 20 个 C# 断言。
- 按钮：最终源码条件 6/6；按真实 finally 调用序列的状态模型 4/4。修正后的同一源码检查器回查备份：只缺“同步后刷新”，旧空清单/已撤销→新可撤销两个模型均失败；门禁提取正确。不是 Windows UI 实跑。
- 过程失败保留：`after-20261129-152211-577293/report.json`，真实服务隔离已通过，但我新写正则误用 `locked` 而不是源代码的 `IsLocked`，导致 runner rc=1。只修正测试正则，不改生产门禁；首次工具实物在 `backups/tools/run_defect_checks.py`。
- 已生成 r4 两份 runner。`verify_restore.py` 7 处适配：独立 r3 输入根、任务号、夹具/helper/DLL 输入、围栏 baseline 与本单三件清单。`run_ingest_checks.py` 4 处适配：任务号/输入根、夹具/helper/DLL 输入。逐项见 `runner-provenance.json` 与两份 `*.adaptation.diff`；C# 业务断言不改。
- 开始顺序复跑恢复48＋Sorter60、收卡新组和旧22组、ui-types；收卡预期仍为 rc=2（1 Windows 阻项和5旧断言失效），不抹失败凑全绿。

## 15:31 +08:00 · 回归结束与最终证据

- `regression-20261129-152536-342513/report.json`：三个入口依次 rc=0/2/0，预期结果全部保留，非全绿宣称。
- `check-20261129-152536-946902/report.json`：整理恢复48/48、Sorter60/60、恢复入口 ui-types rc=0；csc负控 rc=1（按预期）。CSV逐行同源、并发1000行、原版报告哈希均通过。
- `runs/service-20261129-152626-338645/report.json`：新组16 PASS＋0 FAIL＋1 BLOCKED_WINDOWS，1665断言；旧22组17 PASS＋5 OBSOLETE_ASSERTION_NOT_PASS；新增非预期回归0。新旧业务断言均未改；输入漂移0。
- `runs/ui-types-20261129-152838-936788/report.json`：ui-types rc=0；输入漂移0。不是 XAML 构建或 Windows 界面验收。
- `scope-final-20261129-152931-460570/report.json`：三件产品范围、备份、断言来源、精确补丁与语法共12项均通过。服务 WriteReport 以外逐字节相同，CSV 行生成相同；页面仅收尾新增刷新，留存仅注释变化。
- `test-summary.json`：实读实物哈希和所有最终报告SHA。旧 `r3/verify_integration.py:28–35` 的“服务只改LastReportPath五行”合同改前true/改后false，明确由本单“仅改报告方法、其余逐字节不变”口径替代；未修改或重跑那套历史整合 runner，也不把旧合同计PASS。
- 独立最小差异复核未发现问题，无需再简化，见 `REVIEW-NOTES.md`。未加调试日志。
- 记忆写回：可写围栏未含成员记忆、状态板/journal、WORKLOG，未写这些文件。复现命令、门禁原理和平台边界已就地记录，供下一位接手；由王姐授权侧推进板行。
