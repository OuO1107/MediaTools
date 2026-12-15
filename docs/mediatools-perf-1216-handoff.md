# 素材工具箱全性能审查 · 2026-12-16

任务 `mediatools-perf-1216`。工程基线 `8ce381a`，当前分支 `feat/perf-1216-debug`。

- 103 项逐项台账：`evidence/mediatools-perf-1216/performance-103-summary.json`、`performance-matrix-final.md`。
- 8 页隔离桌面截图：`evidence/mediatools-perf-1216/desktop/pair6/after/fixture/`。
- 收卡/整理服务 22 项：`evidence/mediatools-perf-1216/ingest/summary.json`；时间线 7 项：`timeline/summary.json`；水印 14 项：`watermark/summary.json`。
- 页面切换不再重复同步壳层；保留切页动画；动效接线避免重复遍历；设置页启用缓存并回访刷新；整理画布限制最多预览 96 组以避免超出设备 Canvas 尺寸；水印队列分批回写并双路导出，大图回退单路；CUBE 解析减少逐行分配。
- 关键结果：水印 100 张 1920×1080 为 4,222.6ms → 2,796.4ms，600 张哈希逐项一致；水印队列 561.0ms → 312.8ms；整理首帧 57.4ms → 38.3ms；时间线首帧 96.6ms → 62.9ms；LUT 首帧 91.4ms → 39.4ms；设置首帧 132.0ms → 39.8ms；回访 Wire 调用大幅下降。
- 完整 Release/Lite Release 构建均 0 警告、0 错误；工作台回归 94 项、时间线 83 项、水印逻辑 33 项/WIC 25 项、LUT 106 项均通过。真实加密草稿、全局热键权限、暂停功能和第二备份无可用/安全入口，对应项目明确标 `N/A` 或替代实测，未伪造数字。
