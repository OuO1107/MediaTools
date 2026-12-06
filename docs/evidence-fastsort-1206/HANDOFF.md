# 极速整理接手记录

- 时间：2026-12-06 18:33:09 +08:00（Asia/Shanghai）。
- 任务：tid-xc-fastsort-1206；主机：16SUPER。
- 工作目录：D:\muse\Orca\MediaTools\fastsort-1206。
- 当前分支：Dylan-1107/fastsort-1206；HEAD 与 origin/master 均为 d34516633a7b1ec62e66edf70601b0f55c7c4a10，初始工作树干净。
- 已执行 git fetch origin master，远端基线未变化；生产源码未改。
- 授权范围：派单五个生产文件；本目录保存测量脚本、日志及交接证据。
- 当前步骤：先在办公室主机完成基线 WinUI 构建，再测同批素材整理与清单开销。
- 初读发现：SortManifestSession.Apply 内每个动作多次 SHA-256 身份读取，并在 Pending/Applied 状态各重写整份清单；这可能是派单现状未列出的耗时点。需要计时确认。清单/撤销若拖慢，遵守派单先报王姐，不自行删减。

- 2026-12-06 18:33:26 +08:00 基线构建退出码：0。完整输出：baseline-build.txt。

- 2026-12-06 18:36:48 +08:00 首次 32 文件基线预跑失败：SortManifestStore.Save 的 File.Replace 报‘无法删除要被替换的文件’，在 MoveOriginal 途中中断。夹具路径：runs/20261206-183623-012-sorter/photos。未改生产代码或构建配置；计时工具补充失败落盘后原样重跑。

- 2026-12-06 18:37:20 +08:00 plain 32 文件实测已落盘：plain-32-timing.json；测试目录：D:\muse\Orca\MediaTools\fastsort-1206\docs\evidence-fastsort-1206\runs\20261206-183720-450-plain。

- 2026-12-06 18:38:03 +08:00 sorter 1 文件实测已落盘：sorter-1-timing.json；测试目录：D:\muse\Orca\MediaTools\fastsort-1206\docs\evidence-fastsort-1206\runs\20261206-183803-349-sorter。

- 2026-12-06 18:38:04 +08:00 manifest 1 文件实测已落盘：manifest-1-timing.json；测试目录：D:\muse\Orca\MediaTools\fastsort-1206\docs\evidence-fastsort-1206\runs\20261206-183804-280-manifest。

- 2026-12-06 18:38:05 +08:00 plain 1 文件实测已落盘：plain-1-timing.json；测试目录：D:\muse\Orca\MediaTools\fastsort-1206\docs\evidence-fastsort-1206\runs\20261206-183805-197-plain。

- 2026-12-06 18:39:16 +08:00 plain 1600 文件运行已落盘：plain-1600-timing.json；退出码：0；测试目录：D:\muse\Orca\MediaTools\fastsort-1206\docs\evidence-fastsort-1206\runs\20261206-183912-018-plain。

- 2026-12-06 18:39:18 +08:00 sorter 1600 文件运行已落盘：sorter-1600-timing.json；退出码：1；测试目录：D:\muse\Orca\MediaTools\fastsort-1206\docs\evidence-fastsort-1206\runs\20261206-183917-038-sorter。

- 2026-12-06 18:41:50 +08:00 状态待决：1600 文件基线因清单 File.Replace 错误 1175 中断，分类 5、归置 4；直接文件动作参照 2684.0949 ms 完成 1600，绝非产品改后成绩。生产五文件均未改；清单/撤销是否轻量批量化触发派单停手条件。具体方案、四个额外关联文件、验收缺项和全部证据见 DECISION.md。

- 2026-12-06 18:42:31 +08:00 R2 pending 求决信已发，notify.cmd 返回 letter sent / HTTP 200；回执：letter-pending-receipt.txt。诊断证据已正常推送到 origin/Dylan-1107/fastsort-1206（首提交 39759ef）；未改生产源码，继续等王姐裁定 A/B，不自动续做其他操作。
