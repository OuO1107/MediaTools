# 三修三段独立验收

FLEET-TASK-ID: `tid-xc-mediatools3-1126-c3-r4-audit-r2`

## 结论

**总判定：带残留通过。** 独验流程和保护范围核对通过；准确模式的三条矛盾合成样本仍有 1 条被既有启发式误放行，因此“矛盾样本全部转人工或明确拒绝自动归类”这一产品目标不通过。该残留不是本段新引入的评分算法，但本段解除全人工门后会再次暴露，不能按静态通过数豁免。

证据根目录：`docs/evidence-xc-mediatools3-1126-c3-r4-audit/r2/`。本轮六个运行阶段均重新执行；准确模式 48 条整批独立重跑，没有拼接首轮被中断数据。

## 逐项核验

### 1. 静态全套

**通过。**

- 实测 `tools/verify_recognition_static.py --phase all`：RC0，**173/173**。
- 实测 `--phase c2`：RC0，**51/51**。
- 与被验交付主张 **173/173、51/51** 一致。
- 证据：`static-independent-count.json`、`static-all.stdout.log`、`static-c2.stdout.log`。

### 2. 三条矛盾样本复现与残留来源

**产品目标不通过；残留来源结论通过。**

准确模式实测三条 1920×1080、无 rotation、无 XML 方向字段的合成样本：

| 样本 | 实测准确模式 | 主张 | 结果 |
|---|---|---|---|
| `synthetic-6469.MP4` | `review / visual_conflict_review`，90°，分数差 1927.32，原位 | Review | 一致 |
| `synthetic-6480.MP4` | `review / visual_conflict_review`，270°，分数差 1296.18，原位 | Review | 一致 |
| `synthetic-6483.MP4` | `horizontal / visual_agrees_metadata_v5`，0°，分数差 2295.94，自动放行 | Review | **不一致** |

实测为 **2 条 Review、1 条误放行**；严格 3 条全 Review 断言 RC1。快速模式三条均按元数据归类为 `horizontal / metadata`，符合快速模式定位。准确模式另有 1 条正常横版合成样本自动归类，说明并非恒定全人工。

我打开了被验 `decoded-contact-sheet.png`，并独立用 ffmpeg 解码 `synthetic-6483.MP4` 首帧；画面中人物头身明显横倒，确认这是内容与元数据矛盾，不是查看误差。证据：`visual-media-check.json`、`decoded-6483.png`、`functional/reproduction-accurate.json`、`functional/reproduction.stdout.log`。

启发式历史核对：`git log -S` 定位 `_score_orientation_frame` 及 `sideways >= 50 and sideways >= upright * 1.35` 的最早可见提交为 `da044749ba2376e27a99da76963a9929f23affe5`（2026-10-06）；评分函数和决策块在三修前、r4 入场备份、当前源码的 SHA 均一致。结论：**误放行属三修前既有启发式行为，非本段引入；但本段扩大准确模式覆盖后会使该既有假一致进入自动出口。** 影响面是含人脸/人体且启发式方向分数与元数据一致、实际画面横倒的准确模式视频，可能被复制到错误方向目录；本轮没有扩大算法修复范围。证据：`heuristic-history.json`、`heuristic-blame.txt`。

### 3. 冒烟与缺 OpenCV 回退

**通过。**

- `smoke` 实测 **25/25**，RC0。
- 缺 OpenCV 的真实 CLI 实测 **Review 1、复制 0**；`--execute --delete-originals-after-verify` 后原件 SHA 前后相同。
- stderr 和逐文件 CSV 均明示“准确模式内容核查不可用，回退人工确认”，没有静默归类。
- 与主张 **25/25、Review 1/复制 0、原件 SHA 不变** 一致。
- 证据：`functional/smoke.result.json`、`functional-smoke.json`、`fallback-independent.json`、`fallback-independent-check.json`。

### 4. 48 条双模式计时与原件校验

**通过计时与校验；数字与主张有差异。**

同一批 48 条、8 并发、准确 5 帧，输入哈希在两模式间一致，逐条原件校验 **48/48**，CSV 记录 **48/48**。

| 模式 | 实测总计 | 被验主张 | 实测识别/调用计数 |
|---|---:|---:|---|
| 准确 | **252.424539 秒** | 240.067 秒 | `probe_video` 48，`detect_content_axis` 48，评分 240 帧 |
| 快速 | **3.968551 秒** | 3.342 秒 | `probe_video` 48，内容核查 0，评分 0 帧 |

实测准确比主张多 12.357100 秒；快速比主张多 0.626551 秒。两边均 RC0、`verify_result=[48,0]`，未发现原件 SHA 漂移。证据：`timing-independent-check.json`、`timing-accurate.json`、`timing-fast.json`、`timing-independent-check.json`。

该计时是 Linux Python 源码路径；没有构建或运行 Windows/WPF/C#，不外推桌面端吞吐。

### 5. 断言清单

**通过。** 独立按 AST 节点、源码行号和前后表达式交叉核对：

- `require` 节点 **113 → 113**；
- 改写 **19 组**；
- 新增 **0**；删除 **0**；
- 清单映射 **19/19** 覆盖并匹配。

证据：`assertion-audit-final.json`。首轮 `assertion-audit.json` 中的部分 3/19 是初始核对器误把源码顺序套到 `ast.walk` 序号；已用同一 AST 序号、行号和表达式重新交叉核对，最终为 **19/19**，不是产品或成员清单缺项。

### 6. 保护范围与 Git 状态

**通过。**

- HEAD：`0504434b4aaf67748cc21f218bd03a916aa8bdd7`；分支：`fix/recognition-1125`，均未变。
- 被验段声称的 4 个既有源码文件与独立入场映射一致：`SorterView.cs`、`sort_selected_folder_by_orientation.py`、`SorterService.cs`、`verify_recognition_static.py`。
- `preserved-scope.json` 抽查 3 个函数，当前源码与入场备份 SHA 一致：`archive_classified_original`、`is_category_folder`、`resolve_group`。
- 二段基线文件 SHA：`47f69b87b7b0f0d1e10a4288675b093e16ebd1ad66e2f3ea97cdfb53f3905010`，一致。
- 按任务口径，HEAD/分支不变作为没有 Git 写操作的据；这不声称能从静态状态证明历史上不存在可逆 Git 操作。

证据：`scope-audit.json`、`entry-state.json`、`final-integrity.json`。

### 7. 交付落盘与口径

**通过。** 被验交付文件存在于工作树根：`DELIVERY-xc-mediatools3-1126-c3-r4.md`，大小 10,636 字节，SHA `1948883318c1678775b1b17ef80bfe8943ae873d54127a74e951d25cb54477a1`。我已打开并核对其状态行为“待验收（带残留）”，花费行 **11,143,240 tokens**，且与其日志终稿口径一致。

注意：启动器日志另有按 fish 根目录查找交付文件的 `NO_DELIVERABLE`，而任务指定交付实际在 worktree 根；本验收按任务指定路径核对，没有把这个路径口径差异改写成成员交付缺失。证据：`delivery-artifact-audit.json`。

## 独立结论

残留误判**属实**：`synthetic-6483` 画面横倒，准确模式却按 `visual_agrees_metadata_v5` 自动放行。它是三修之前已存在的 Haar/评分启发式，不是本段新写入；本段的策略修正使其重新成为准确模式自动出口上的有效残留。静态 173/173 和冒烟 25/25 不能消除该行为级问题。

## 记忆写回

本单授权只写独立证据目录和本交付文件，未写公共状态板或正式 `member-memory/codex.md`。新增交接事实已写入证据：双模式实测计时、三样本 2/3 Review 残留、启发式历史来源、缺 OpenCV 回退和保护范围核对。

## 花费

- 被验交付主张：`11,143,240 tokens`（截至 2026-11-26 13:41:35 UTC 的成员累计快照，非最终结账）。
- 本独验当前会话可读快照：`4,907,328 tokens`（截至 2026-11-26 15:30:41 UTC；本次报告刷新后的写盘和最终回复未计入）。
