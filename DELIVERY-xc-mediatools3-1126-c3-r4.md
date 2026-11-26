# 素材三修三段交付

FLEET-TASK-ID: tid-xc-mediatools3-1126-c3-r4

状态：待验收（带准确模式残留）。双模式策略源码已改，静态全套173/173、二段专项51/51、搬运/回退冒烟25/25。三条1920×1080合成矛盾样本实际为2条转人工、1条既有启发式假一致；严格3条全Review断言失败。不能报“三条误判已全修好”。

落盘时间：2026-11-26T13:42:33.614241+00:00（Etc/UTC）。HEAD沿用`0504434b4aaf67748cc21f218bd03a916aa8bdd7`，分支沿用`fix/recognition-1125`。本段未做git写操作，未构建/编译C#、未运行Windows/WPF，未碰主人素材。

## 定位

二段终稿SHA-256实测为`47f69b87b7b0f0d1e10a4288675b093e16ebd1ad66e2f3ea97cdfb53f3905010`，与裁定一致。r3入场记录内全部文件SHA和tracked diff均相同，六个既有修改无新增源码变化。直接采用r2对二段的核对结论，没有因旧骨架或r3死亡重走停单。

第一段把C#识别/目标出口、Python分类/规划/复制/删除出口都改为全视频人工确认，准确和快速均失去自动归类。HEAD0504434中的旧候选门又只允许方形。定位证据：`entry-state.json`、`entry.diff`和四份`*.c3.diff`。

## 复现

命令：`PYTHONPATH="$PWD/docs/evidence-xc-mediatools3-1126-c3-r4/python-deps" python3 -u -B tools/verify_sorter_c3.py reproduce`。它用真实ffprobe、OpenCV和既有Haar级联，不注入检测结果。该命令最终RC1：严格三条全转Review断言未通过，失败保留于`reproduce.log`。

用OpenCV公开测试脸图拼成三条横倒画面，编码1920×1080、rotation=0、无rotate标签/显示矩阵；XML只写尺寸，无方向字段。三条都不是主人原片。`media-audit.json`保留ffprobe字段与XML检查，`decoded-contact-sheet.png`由实际视频解码首帧，已打开目视检查。没有改夹具或阈值凑通过。

|合成样本|准确模式实际分类/来源|最佳角/分数差|是否原位保留|
|---|---|---:|---|
|synthetic-6469.MP4|review / visual_conflict_review|90° / 1927.32|是|
|synthetic-6480.MP4|review / visual_conflict_review|270° / 1296.18|是|
|synthetic-6483.MP4|horizontal / visual_agrees_metadata_v5|0° / 2295.94|否，产生横版目标（残留误判）|

快速模式对同三条均判`horizontal / metadata`，没有内容核查。这是信元数据的模式预期，不算快速模式故障。

另一个正常横版合成样本实际得到`horizontal / visual_agrees_metadata_v5`，证明准确模式不是全人工：明确一致仍自动归类。三条矛盾加正常件共4条，实际核查4次/20帧。来源：`reproduction-fast.json`、`reproduction-accurate.json`、`reproduction-summary.json`。

准确模式残留：`synthetic-6483.MP4`画面明显横倒，但既有Haar启发式给出明确的一致结论。它会生成横版目标，不能据此宣称方向正确。本段按任务恢复既有内容链，没有扩展为识别算法改造；该假一致交王姐裁定是否追加算法单。原第一段简笔人物样本和48条计时样本则全部因低置信留原位，不能把低置信保护说成准确识别竖版。

## 改动

仅修改4个既有文件，新增`tools/verify_sorter_c3.py`和本段交付/证据。改前备份在各文件同目录`backups/tid-xc-mediatools3-1126-c3-r4/`，路径和SHA见`backup-sha256.json`。

- `sort_selected_folder_by_orientation.py:395,565,604`：准确模式全视频进入既有内容链；明确且与元数据一致才归类。矛盾、低置信、异常数据Review原位。快速模式直接信元数据，不导入OpenCV。
- `SorterService.cs:204,613,735,808`：恢复双模式分流；准确候选不再筛方形。Python/ffprobe/脚本缺失、核查启动失败时，全人工兜底并记录原因；取消仍抛出取消。源状态校验、工具和脚本指纹恢复，策略版本升为v5，拒绝陈旧结论。
- Python规划/复制/删除及C#目标出口：解除全视频禁写，继续拦Review/Unknown、视频伪装image和不符当前准确策略的旧清单。准确识别清单执行时不重复抽帧；未开启删除时，成功件仍按二段归置原素材，Review原位。用户开启删除后，有效分类视频仍可沿既有校验删除。
- `SorterView.cs:412,862`：说明随模式切换。准确说明全量核查/失败人工；快速说明元数据矛盾可能分错；运行中缺OpenCV等原因会更新警示并留日志。

与前段冲突点：第一段“所有视频全人工、两种模式不探测、抽帧数不生效”口径按本单明确授权替换；第一段历史报告未改。前两段原件归置、管理员Shell-drop、老板键、滚轮零改动、20种图片后缀、批次名+归类名均保留。`MainWindow.cs`/`SorterModels.cs`及其他既有源码SHA不变；C#/Python归置、跳过目录等函数逐字不变，见`preserved-scope.json`。

## 双模式分段计时对照

命令：`PYTHONPATH="$PWD/docs/evidence-xc-mediatools3-1126-c3-r4/python-deps" timeout 580s python3 -u -B tools/verify_sorter_c3.py timing --mode accurate`，再同入口`--mode fast`（上限120s）。两次均RC0；同48条第一段视频逐字节复制，8并发、每视频5帧，每模式单次实跑。准备夹具不计时；准确首次OpenCV导入/预检计入识别。无会话缓存复用。

|阶段|准确模式 ms|快速模式 ms|
|---|---:|---:|
|枚举|1.284|0.828|
|识别|239985.946|3162.656|
|分类复制|5.300|159.204|
|副本校验|11.387|0.811|
|原件归置|0.005|11.966|
|报告|63.517|6.670|
|总计|240067.439|3342.135|

准确总计240.067秒；快速总计3.342秒；本批总计比例71.83倍。准确48次内容核查、240次帧评分；快速内容核查0/帧评分0；两边ffprobe均48次。准确48条均低置信Review，复制/归置耗时主要是守卫返回；快速25横/23竖，48条复制及归置。两边校验48/48，全部原件SHA不变。

范围：Linux Python源码路径，Python3.12.3、OpenCV4.10.0、NumPy1.26.4、OpenCV默认4线程；本地依赖只在本工作树`python-deps`，未安装全局软件。C#快速模式走进程内容器链，本机没有dotnet/csc，未编译/运行；不能把本表冒充Windows/C#吞吐。全部是0.24秒短合成片，不外推主人长原片。完整计时、输入SHA及逐条计划见`timing-accurate.json`、`timing-fast.json`、`timing-comparison.json`。

## 断言变更清单

既有require源码节点113→113，改写19组、无删除。执行全套173→173；二段专项保持51。完整前后表达式、文件行号见`assertion-mapping.json`。

|编号|变更点|理由|
|---|---|---|
|C3-01|分类调用链|恢复准确内容核查，保留关闭解码器自动旋转。|
|C3-02|缓存指纹|恢复工具/脚本指纹，v5淘汰旧全人工和metadata_final结论。|
|C3-03|48条逐条|准确每条核查，明确一致可归类；快速不抽帧。|
|C3-04|48条汇总|改为准确核查48/快速核查0；注入一致结论不冒充真实精度。|
|C3-05|C#候选门|全视频候选，不筛方形，图片不入链。|
|C3-06|三类Review|矛盾、低置信、缺链均经过内容入口并分别标因。|
|C3-07|零旋转方形|低置信仍Review，但必须核查一次。|
|C3-08|已旋转方形|不按旋转跳过核查。|
|C3-09|缺尺寸/异常旋转|也入核查，异常数据仍不能自动归类。|
|C3-10|C#调用次序|快速才Probe；准确先全量核查，失败才全人工兜底。|
|C3-11|候选交接|保留候选与失败集合守卫，候选从空恢复全部视频。|
|C3-12|OpenCV预检|仍延迟到内容入口；准确全量，快速不导入。|
|C3-13|Python规划|恢复视频ffprobe和模式分类，图片仍按扩展名。|
|C3-14|C#目标出口|解除全视频禁写；保留Review/Unknown与伪造Image门。|
|C3-15|Run分流|恢复准确执行；缺依赖明示回退人工。|
|C3-16|源状态|视频和图片都核对源状态，恢复待写视频保护。|
|C3-17|Python复制门|按有效类别/来源放行，拒绝伪造Image和旧清单。|
|C3-18|Python删除门|有效视频可沿用删除选项；Review/源状态/副本守卫仍在。|
|C3-19|双模式四旋转|快速元数据定案，准确相反内容转Review；不再恒Review。|

新增真实复现严格3/3Review断言保留为失败；未用静态通过数掩盖该残留。搬运冒烟按真实识别清单测试交接，不等同方向精度。

## 验证证据

|命令/检查|实际结果|证据|
|---|---|---|
|`python3 -B tools/verify_recognition_static.py --phase all`|RC0，173/173|`static-all.log`|
|同入口`--phase c2`|RC0，51/51|`static-c2.log`|
|`tools/verify_sorter_c3.py reproduce`（带本地依赖）|RC1，严格3条Review失败，实际2/3；正常横版可自动分类|`reproduce.log`、`reproduction-summary.json`|
|同入口`timing --mode accurate` / `--mode fast`|均RC0，48条真实核查/快速对照|`timing-*.json`、`timing-*.log`|
|同入口`smoke`|RC0，25/25；归置/复扫/删除/旧清单/20后缀/源变化/归置冲突/缺OpenCV真实CLI|`functional-smoke.json`、`functional-smoke.log`|
|缺OpenCV独立CLI导入阻断|Review1/复制0，execute+delete原件SHA不变；stderr与CSV明示回退|`fallback.stdout.log`、`fallback.stderr.log`|
|3个Python文件内存compile|通过，无pycache|`syntax-check.json`|
|`git diff --check`|RC0，无输出|`diff-check-final.log`|
|基线/保护范围|二段SHA、HEAD、分支不变；仅4个既有文件改动|`entry-state.json`、`preserved-scope.json`|

静态首轮曾因检查器使用屏蔽字符串后的C#正文查指纹字面量失败，已改为从原始源码检查；没有修改产品绕过，见`static-attempt-1.log`/`static-attempt-2.log`。C#仅做分隔符/接线自检，不称编译通过；UI仅订正文案，未截图运行WPF，未声称真机通过。

## 记忆写回

正式状态板和`member-memory/codex.md`不在唯一可写路径内，本单未越界写入，正式记忆新增0/订正0。4条项目事实/环境坑候选与状态同步说明已留在`MEMORY-STATUS-HANDOFF.md`：双模式v5边界、1条启发式假一致残留、48短视频计时适用范围、本地OpenCV依赖。请王姐据此同步“待验收（带残留）”，不要记成全部修复。

## 花费

花费行：tokens=11143240 input_tokens=11083416 cached_input_tokens=9321654 output_tokens=59824 reasoning_output_tokens=22458。

截至2026-11-26T13:41:35.773Z，仅本r4新会话累计可读快照。缓存已包含在输入，推理输出不重复相加；本次写盘和最终回复尾部未计入，非最终结账，不估算金额。白名单原计数字段见`token-usage.json`。
