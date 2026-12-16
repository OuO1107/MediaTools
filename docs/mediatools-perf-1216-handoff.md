# 素材工具箱全性能审查 · 2026-12-16

本次重建按主人新增规则通过 `tools/perf1216/build_version.py` 递增应用小版本；版本账本和各次 build 日志位于 `evidence/mediatools-perf-1216/repair-final/build-versions.json`。本轮最终产品版本以最终 proof 中的 `app_version` 为准，并写入完工 R2 信。

任务 `mediatools-perf-1216`。固定对照为 `8ce381a2b5a67579c3074540c91d2ef1877d2257` → `ae9bd484f807dce260ee8263bfad45d9fe5fd661`；两提交同父平行合并。源快照、tree、desktop probe 和构建 DLL SHA 见 `evidence/mediatools-perf-1216/desktop/proofae9/{before,after}`。

- 103 项逐项台账：`evidence/mediatools-perf-1216/performance-103-summary.json`、`performance-matrix-final.md`。
- 8 页隔离桌面截图：`evidence/mediatools-perf-1216/desktop/proofae9/after/fixture/`。
- 收卡/整理服务 22 项：`evidence/mediatools-perf-1216/ingest-ae9bd48/summary.json`；时间线 7 项：`timeline-ae9bd48/summary.json`；水印固定版本配对：`watermark-real-paired-ae9/summary.json`。
- 103 项矩阵与逐项覆盖/未测原因：`performance-103-summary.json`、`performance-matrix-final.md`、`performance-coverage.md`。
- 修改逐项正负面：
  - `MainWindow.NavigateTo` 只让 Frame 的 `Navigated` 处理真实导航后的壳层同步。正面：导航时少一次同步，改前没有可比配对专项计时；负面：同页激活仍执行同步，导航失败依赖失败回调恢复。
  - 恢复 `EntranceNavigationTransitionInfo`。正面：保留切页动画并覆盖加载体感；负面：转场本身有动画成本，首帧并非零延迟；首帧数据见 103 项台账。
  - `StudioMotion.Wire` 为已接线元素加快速出口，动态元素仅 Loaded 后递归接线。正面：AE9 第三轮单次页面 Wire 调用：概览 `15462→0`、收卡 `6319→15`、整理 `8096→0`、时间线 `13351→264`、LUT `8925→0`、水印 `6856→0`、老板键 `5183→0`、设置 `8686→0`；负面：时间线仍有 264 次新动态元素接线，动态控件依赖 Loaded/容器事件正确触发。
  - 设置页启用导航缓存、回访时刷新偏好。正面：设置首帧 `152.25ms → 40.54ms`；负面：页面对象长期驻留，8 轮工作集增量 `33,837,056 B → 27,217,920 B`，不是长期无泄漏结论。
  - 概览时钟只在小时变化时更新日期/问候，草稿画布复用主题画刷。正面：减少 25 FPS 时钟 tick 的字符串和资源查找；负面：小时边界依赖下一次 tick，显示最多延迟 40ms。
  - 整理页保留扫描预览，并将 Win2D 画布最多绘制 96 组。正面：1,000 组不再申请超限 Canvas，避免 `CanvasImageSource 1398×166536` 崩溃；负面：画布只预览前 96 组，完整分组仍在下方清单，用户需滚动清单查看其余组。
  - 水印队列按批次回写 UI、导出最多双路、大于 1,200 万像素自动单路。正面：25 张不同真实照片、输入哈希唯一，8ce 单路 `1823.29ms`、AE9 双路 `984.91ms`，150 组逐来源输出 SHA 全匹配。负面：这是双路与单路配置配对，不等价代码改前后；单图 `20.98ms → 22.21ms`、立即取消 `0.432ms → 0.383ms`，取消不是批次中段。
  - CUBE 采样解析改为 Span 路径。正面：减少逐行数组分配；负面：只影响解析 CPU，不能改善 GPU/FFmpeg 抽帧耗时；LUT 回归 106 项通过。
- 关键实测：AE9 固定证据整理页首帧 `90.99ms → 36.27ms`；时间线 `95.12ms → 62.32ms`；LUT `94.89ms → 37.38ms`；水印 `52.94ms → 36.78ms`；设置 `152.25ms → 40.54ms`。所有桌面探针均为 1.5x 隔离桌面、非物理屏幕录制。
- 真实加密草稿：单样本 SHA `A07B…4669` / 336,604B，11.1.0.14287 解密组件；独立进程按 `A-B-B-A-A-B` 交错运行，仅对 `Stage4DraftReader.Read` 计时，中位 `37.7061ms → 37.7799ms`。较早的非交错首轮有约 `2.98s` 组件冷初始化；样本只有一份，不能推断普遍提速。
- Release/Lite Release 构建均 0 警告、0 错误。固定版回归：工作台 94、时间线 83、水印逻辑 33/WIC 25、LUT 106 项通过；静态审查只给源码风险线索，不代替运行态保证。
- 水印旧结论 `100×100图=600张哈希一致` 基于同字节重复夹具，现明确作废；只引用上面 25 张真实照片的逐源 SHA 对照。
- 固定版矩阵曾列同卷方向移动 `716.6024→1204.2674ms`（#38），该前后数对应旧16文件样本/路径，随后同卷真实照片测试改用每组相同9 JPG，不能直接把旧数字当成修复版回退。#38现按真实同源A/B ABBA同口径重测并取代旧值；详情见下方补测。

## 同卷整理与滚动回退修复

- 修复前已经发现实际画布仍对96个可视组按50ms错开、每组400ms入场，并使动画期间Canvas每帧Invalidate；千行滚动中位回调间隔约108ms。现仍保留入场动画，只让前2组以20ms间隔入场，其他组进入最终状态，收敛渲染期限。
- 素材整理预览列表原来每行由6个TextBlock组成；现用摘要字段合并为单个摘要行，并保留标题和独立待确认提示。摘要计数仍由原扫描数据生成，`SorterPageSupportSelfTest` 增加两种模式的断言。
- 同卷快速方向整理的服务差异不是文件API改写，而是并行度：4路在小文件 rename 路径争用文件系统、同一事务日志序列化器；真实样本线程数A/B交错表明2路稳定快于4路，1路在A组反而慢。现将快速不删原方向整理的移动阶段worker上限设为2；识别保留设定并发。
- 第38项用真实JPG A/B（每组9张、SHA固定），原版 `8ce381a` 对最终修复工作树ABBA。A组每侧8次，中位 `501.734→483.584ms`（`-3.618%`）；B组清洁有效每侧10次，中位 `498.800→493.671ms`（`-1.028%`）。B组首轮某ABBA区块的基线测次队列长度达到2；该区块4+4试次整体排除，另补跑一整组ABBA后纳入。
- 第40–41项用3组独立Release构建配对、同素材、同位移汇总：绑定布局 `24.1299→22.5774ms`（`-6.43%`）；Rendering间隔中位 `31.0041→30.8973ms`（`-0.345%`），最大间隔 `33.0402→32.2723ms`（`-2.324%`）。每次仍是1000组、64帧、0→630px。回调是隔离桌面探针，不等同物理显示器FPS。
- 本轮最终产品构建 `winui/MediaTools.WinUI.sln Release x64` 为0警告/0错误；`StudioOverhaulSelfTest` 95项及 `StudioShellSelfTestRunner` 98项通过，后者包括SorterPageSupport 50项。
- ABBA最终源码SHA和同卷逐轮样本见 `run-20261216-201918`、`run-20261216-202436`、`run-20261216-204046`；`run-20261216-191104`和静稳超时扩展批均作废。滚动聚合/源码SHA见 `desktop/scroll-fix-abba/summary.json`；最终矩阵和九项核验见 `performance-matrix-final.md`、`review-ae9bd48/acceptance-check.json`。
- Review4列出的#37混合A后缀整理负结果按最终提交另补清洁ABBA；若数值仍回退，矩阵保留基线/最终中位与吞吐，并明确标注“最终代码未解决的性能负结果”，不算通过。最终真实跑分及所有回归日志统一由`evidence/mediatools-perf-1216/repair-final/final-proof.json`绑定同一提交/tree，旧工作树日志不引用。
- 性能矩阵第38项同步使用矩阵内明确的 A 每侧8次、B每侧10次；覆盖说明按生成器复建并核验。定稿矩阵与证据均只使用已提交源码。
- 正负复核：修复只在快速不删方向整理限制移动并发、压缩扫描行绑定和限制预览动画数量，未改收卡、后缀整理或准确模式文件动作。95项功能回归通过，未见确定性功能回归；ABBA样本域之外仍可能有表现差异。须王姐复核后再放行。
