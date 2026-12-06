# 四线对账合并（续）· r2 阻断交接

**状态：卡住。已按「图外冲突停手」处理；对账合并未完成，生产文件一件未动。**

- 任务：`tid-xc-winui-reconcile-1129r2`。
- 记录时间：2026-11-29 13:29（Asia/Shanghai，+08:00）。
- 工作树：`/home/hatch/workspace/fish/wt-mediatools-winui`。
- 分支：`feat/winui-1127`；HEAD 仍为 `91d30510e91e40b33a1e17006d4613c7355d4c8e`。
- 本轮仅新增本交接文件和 `winui/evidence/tid-xc-winui-reconcile-1129r2/` 内的材料。未暂存、未提交、未推送；未完成验收前不提交半套合并。
- 状态板在 13:29 读取时仍是「已接活」。本单可写范围不含状态板/journal，请王姐侧改「卡住」并登记下述扩围项。

## 一、唯一已确认的阻断：协调器隐藏了实际运行服务

需额外授权的文件：

`winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs`

已亲读实际代码，并运行本轮只读核查，9/9 项源码事实成立。**这是源码接缝核查，不是业务运行复现，也不是合后自测。** 证据：`winui/evidence/tid-xc-winui-reconcile-1129r2/blocker-evidence.json`。

| 实际代码位置 | 核查事实及影响 |
|---|---|
| 主树 `Pages/SorterPage.xaml.cs:355–357` | 通过 `_tasks.SortAsync(...)` 进入收卡共用协调器。 |
| 主树 `Ingest/IngestTaskCoordinator.cs:116–143` | 唯一 `SortAsync` 入口不能接收已有服务；内部另建 `SorterService` 后运行，页面取不到该实例。 |
| 源 `wt-sorttl/.../Pages/SorterPage.xaml.cs:361–380,413–444` | 扫描保存 `_scanService`，开始整理时复用同一实例。主树服务缓存是实例字段，见 `src/MediaTools.Modules/Sorter/SorterService.cs:30–32`。 |
| 源 `wt-sorttl/.../Pages/SorterPage.xaml.cs:494–499` | 正常结果未返回时，必须从实际运行的同一服务读取 `LastReportPath`，才能留存本批确切 CSV。 |
| 主树 `Ingest/IngestTaskCoordinator.cs:129–159` | 现有共用流程还负责检查点、清单关联、最终候选路径和 Recent/Revision 登记。不能把源页面的直接 `sorter.Run` 搬回来绕过，也不能只套一次公开 `MutateAsync` 冒充完整生命周期。 |

因此，仅合任务指定的三件交叉文件，无法同时保留「预扫描缓存复用＋异常 CSV 留存＋收卡共用登记/互斥/撤销生命周期」。没有用反射、另造运行通路、复制私有登记流程或改静态缓存来绕围栏。

**建议的最小扩围，尚未实施：**只额外放行上述协调器文件。保留现有收卡调用入口及全部检查点/登记/收尾，增加接收页面本批 `SorterService` 的重载；原入口继续新建服务后转调。整理页把已扫描的同一实例传入，异常时也读取同一实例。不要扩大到其他 Ingest 文件、过滤逻辑、撤销算法或清单格式。未获授权前不继续。

## 二、已完成的只读对账与准备，不是已合并成果

逐件来源、改前与来源 SHA-256、计划动作、备份相对路径：本轮 `file-plan.json`，共 **29 件计划：26 件直取＋3 件手工合并**。全部仍为未应用状态。

| 来源 | 计划与核对结果 |
|---|---|
| `wt-bosskey` | 8 件生产差异：两件 BossKeyPage、五件 BossKey Windows 服务、`BossKeyAgentLoop.cs`。Agent 目录其余三件及 `tests/BossKeySelfTest.cs` 相同，不重复搬。 |
| `wt-settings` | 13 件直接取用计划：任务点名的 7 件新增、6 件覆盖；另手工合 `WinUiSettings.cs`。本轮 `settings-preflight.json` 逐件记录。 |
| `wt-sorttl` | 五件直接取用计划；另手工合 `SorterPage.xaml.cs` 和根 `src/MediaTools.Modules/Sorter/SorterService.cs`。 |
| 主树 ingestskip | 白名单入口、Ingest 源码/测试、原撤销服务均未改。三个副本的图外过期差异一律未搬。 |

三处手工文件**均未修改**；只保存了 `manual-diffs/` 对照，后续并法为：

1. `WinUiSettings.cs`：以主树为底补颜色、Startup、Tools、扩展段及 Normalize/Copy；保留 `IngestCopyXml`、`IngestCopyAndSort` 及 Copy。已准备额外设置互保夹具，**未编译、未运行**。
2. `SorterPage.xaml.cs`：必须先解决上文协调器授权；保留主树共享 Revision、清单同步、互斥及撤销接线，再接扫描/CSV。没有假称本轮已自证成功。
3. `SorterService.cs`：后续只加 `LastReportPath` 属性与三处赋值；不整覆。已核源副本缺少主树 `onlyFiles` 白名单链，整覆会回退收卡功能。

其他核对：

- 任务写的 `DELIVERY-xc-winui-bosskeyrestore-1129r5.md` 未找到。实际最终报告为 `~/workspace/fish/DELIVERY-xc-winui-bosskeyfix-1129r5.md`；累计清单结合 restore r2 和现行差异核对。317 是历史报告和本次复跑目标，**不是本轮已跑结果**。
- 设置副本 `winui/.gitignore` 仅多 `.deja` 辅助忽略，不是设置功能忽略项，未取。主树该文件及 r1 根 `.gitignore` 的三行改动都原样保留。
- 22 件已有围栏文件已备份，全部 SHA-256 校验一致；7 件拟新增文件在主树仍不存在。备份位于本轮 `backups/`，校验表 `BACKUP-SHA256SUMS`。
- 仅在本轮目录准备了设置、收卡及老板键自测副本，保留原 C# 断言。Python 的路径/新增引用/本轮归属适配均有来源哈希和 diff；**这些只是准备材料，没有运行产出**。整理转换复跑入口仅定位，未迁移执行。

## 三、验收实况：四套合后检查全部未运行

| 要求 | 本轮实际结果 |
|---|---|
| 老板键 317 项 | **未运行**：未形成合后主树。 |
| 设置 127＋54 | **未运行**：未形成合后主树。 |
| 整理转换 48/60/54 | **未运行**。源报告已披露 Timeline 原断言有一条过时文案；54 指隔离适配版，不得冒充原测试原样全绿。 |
| 收卡本轮 16 项、1665 断言 | **未运行**。历史 Windows 阻项和 5 项旧失效断言不能抹去。 |
| WinUI `ui-types` | **未运行**。不能把本轮 Python 证据工具类型检查当成 WinUI 类型检查。 |
| 真机构建/原生运行/截图 | **未运行**，仍归王姐整包验；未用网页替身冒充。 |

本轮真正执行的检查：

```sh
python3 -I winui/evidence/tid-xc-winui-reconcile-1129r2/verify_blocker.py
# BLOCKER_CONFIRMED_SOURCE_ONLY source_checks=9/9
python3 -I winui/evidence/tid-xc-winui-reconcile-1129r2/audit_blocked.py --label initial
# PASS_STOPPED_WITHOUT_PRODUCTION_CHANGES；生产差异0，备份22，副本差异0，暂存0
# 五件本轮 Python 证据工具的 pyright 检查 rc=0，见 evidence-drivers-typecheck.txt。
```

停手审计：`blocked-audit-initial.json`；交接落盘后的复核：`blocked-audit-final.json`。主树 7170 件既有受审文件、三个来源副本分别 3999/3748/3721 件均按开工快照核对；SDK、构建缓存、Git、CodeGraph、`.deja` 辅助物及本轮证据目录明确不作为该快照集合。旧证据包含在既有集合内，未回写。完整 `git status` 见 `status-before.txt`、`status-blocked-final.txt`；原有大量未跟踪骨架不属于本轮新增生产改动，不声称工作树干净。

## 四、记忆写回与续办条件

未改全局/成员记忆、WORKLOG 或 journal：均在可写范围外。本轮事实与候选写入 `CHECK-NOTES.md`，请王姐授权侧按需接续。没有写入密钥或凭据。

**请裁定：是否只额外放行 `winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs`？** 获准后沿用当前工作树和本轮快照/备份，先定该最小重载接缝，再应用合并、跑齐四套及 ui-types、精确暂存并提交。不重新复制过期副本，不擅自合并或推送。

还没合并
