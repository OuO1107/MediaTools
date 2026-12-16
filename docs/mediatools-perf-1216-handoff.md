# 素材工具箱全性能审查 · 2026-12-16

任务 `mediatools-perf-1216`。固定对照为 `8ce381a2b5a67579c3074540c91d2ef1877d2257` → `ae9bd484f807dce260ee8263bfad45d9fe5fd661`；两提交同父平行合并。源快照、tree、desktop probe 和构建 DLL SHA 见 `evidence/mediatools-perf-1216/desktop/proofae9/{before,after}`。

- 103 项逐项台账：`evidence/mediatools-perf-1216/performance-103-summary.json`、`performance-matrix-final.md`。
- 8 页隔离桌面截图：`evidence/mediatools-perf-1216/desktop/proofae9/after/fixture/`。
- 收卡/整理服务 22 项：`evidence/mediatools-perf-1216/ingest-ae9bd48/summary.json`；时间线 7 项：`timeline-ae9bd48/summary.json`；水印固定版本配对：`watermark-real-paired-ae9/summary.json`。
- 103 项矩阵与逐项覆盖/未测原因：`performance-103-summary.json`、`performance-matrix-final.md`、`performance-coverage.md`。
- 修改逐项正负面：
  - `MainWindow.NavigateTo` 只让 Frame 的 `Navigated` 处理真实导航后的壳层同步。正面：导航时少一次同步，改前没有可比配对专项计时；负面：同页激活仍执行同步，导航失败依赖失败回调恢复。
  - 恢复 `EntranceNavigationTransitionInfo`。正面：保留切页动画并覆盖加载体感；负面：转场本身有动画成本，首帧并非零延迟；首帧数据见 103 项台账。
  - `StudioMotion.Wire` 为已接线元素加快速出口，动态元素仅 Loaded 后递归接线。正面：AE9 第三轮单次页面 Wire 调用：概览 `15462→0`、收卡 `6319→15`、整理 `8096→0`、时间线 `13351→264`、LUT `8925→0`、水印 `6856→0`、老板键 `5183→0`、设置 `8686→0`；负面：时间线仍有 264 次新动态元素接线，动态控件依赖 Loaded/容器事件正确触发。
  - 设置页启用导航缓存、回访时刷新偏好。正面：设置首帧 `152.25ms → 40.54ms`；负面：页面对象长期驻留，8 轮工作集增量约 `27.3 MB → 22.7 MB`，不是长期无泄漏结论。
  - 概览时钟只在小时变化时更新日期/问候，草稿画布复用主题画刷。正面：减少 25 FPS 时钟 tick 的字符串和资源查找；负面：小时边界依赖下一次 tick，显示最多延迟 40ms。
  - 整理页保留扫描预览，并将 Win2D 画布最多绘制 96 组。正面：1,000 组不再申请超限 Canvas，避免 `CanvasImageSource 1398×166536` 崩溃；负面：画布只预览前 96 组，完整分组仍在下方清单，用户需滚动清单查看其余组。
  - 水印队列按批次回写 UI、导出最多双路、大于 1,200 万像素自动单路。正面：25 张不同真实照片、输入哈希唯一，8ce 单路 `1823.29ms`、AE9 双路 `984.91ms`，150 组逐来源输出 SHA 全匹配。负面：这是双路与单路配置配对，不等价代码改前后；单图 `20.98ms → 22.21ms`、立即取消 `0.432ms → 0.383ms`，取消不是批次中段。
  - CUBE 采样解析改为 Span 路径。正面：减少逐行数组分配；负面：只影响解析 CPU，不能改善 GPU/FFmpeg 抽帧耗时；LUT 回归 106 项通过。
- 关键实测：AE9 固定证据整理页首帧 `90.99ms → 36.27ms`；时间线 `95.12ms → 62.32ms`；LUT `94.89ms → 37.38ms`；水印 `52.94ms → 36.78ms`；设置 `152.25ms → 40.54ms`。所有桌面探针均为 1.5x 隔离桌面、非物理屏幕录制。
- 真实加密草稿：单样本 SHA `A07B…4669` / 336,604B，11.1.0.14287 解密组件；独立进程交错运行，仅对 `Stage4DraftReader.Read` 计时，中位 `46.8017ms → 37.7799ms`。首轮有约 `2.98s` 组件冷初始化，样本只有一份，不能推断普遍提速。
- Release/Lite Release 构建均 0 警告、0 错误。固定版回归：工作台 94、时间线 83、水印逻辑 33/WIC 25、LUT 106 项通过；静态审查只给源码风险线索，不代替运行态保证。
- 水印旧结论 `100×100图=600张哈希一致` 基于同字节重复夹具，现明确作废；只引用上面 25 张真实照片的逐源 SHA 对照。
- 已知负面结果：收卡小文件吞吐 `2.16→3.95MiB/s`、后缀整理 `2574.7→2633.4ms`、同卷移动 `1413.5→2118.9ms`、转换取消 `20.5→25.2ms` 均未证明提速；台账保留原始数值，不因“优化目标”隐藏回退。
