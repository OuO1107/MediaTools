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

- 2026-12-06 18:54:50 +08:00 主人明确批准 B：本轮新批次不提供撤销；仅修改派单五个生产文件。续工核实：本机 16SUPER 并非办公室；办公室 ssh office 实际主机 LLWBGEAOOTCLROJ。此前 16SUPER 构建/计时只作为本机诊断，不能称为办公室验收。真实批目录 F:\小梁素材\视频素材\2612\261205牛仔派对，递归共618文件/21969559816字节，含旧分类、XML和清单；清点证据 office-inventory.json。

- 2026-12-06 19:03:31 +08:00 办公室基线 d345166 通过原 WinUI dotnet build：0警告0错误，28.84秒。证据 office-baseline-build.txt。首次全仓 tar 传输慢且远端 tar 将 D: 当主机，未形成有效构建；改用仅源文件zip（595960字节），未改构建配置。现在开始五文件生产改动。
- 2026-12-06 19:15:49 +08:00 本机改后初次构建通过0警告0错误（12.31秒，current-build-local.txt）；办公室基线真实计时进程14312仍在跑，19:12时夹具已由618增至698文件，不能提前取中间数计算倍数。手动整理的位置投影衔接已纳入五文件内修补。
2026-12-06 19:19:03 +08:00 本机真实服务7组38断言通过（validation-result.json）。包含准确模式设置下无效MP4仍按后缀、文件占用/冲突/取消、自动/手动整理位置同步、记录重开与历史撤销。最初断言过度匹配提示语导致失败已保留在首轮夹具；复跑全通过。本机WinUI最终构建0警告0错误7.78秒（current-build-local.txt）。

- 2026-12-06 19:22:55 +08:00 最终真实服务验证增加附件与扫描协议，8组41项断言通过；最新结果覆盖 validation-result.json。照片、视频、手动/自动整理、历史撤销均实际操作隔离文件。WinUI 最终本机构建0警告0错误9.11秒；真实窗口PID33068，截图 ingest-final-dark.png，界面提示已核对。未通过UI对618批次收卡；磁盘动作由真实服务实跑。
- 2026-12-06 19:28:27 +08:00 办公室基线完整计时已结束：1151370.1221 ms（19分11.37秒），480分类、480归置、0错误。指定目录618个物理文件/21969559816字节，媒体480，其余XML及旧记录；未把中途耗时当成绩。日志识别44193.7 ms、搬运1105681.7 ms；进程读取219696202768字节。原始证据 office-baseline-all618-w32-timing.json。
- 2026-12-06 19:29 +08:00 办公室最终五文件与本机hash全部一致（office-source-comparison.json）；WinUI原构建命令通过，0警告0错误23.94秒（office-current-build.txt）。current/all618/w32开始后将串行测WPF全批及照片子集，不能并发测不同版本。诊断监控的首次脚本因PS5.1换行-or报错，已修监控脚本；未触及计时进程或生产逻辑。
- 2026-12-06 19:43:15 +08:00 办公室首轮改后all618/w32有效完成：449324.09ms、480分类/480归置、0失败；对1151370.1221ms基线提速2.56244913倍，未达200倍。CPU 2468.75ms（基线892718.75ms），进程读取21969187446字节（基线219696202768）。WPF全批测试中；Tune-Office.ps1等待Finish后串行测照片w1/w4，避免I/O重叠。生产五文件提交b7d31ed并正常推送origin任务分支，无合并。

- 2026-12-06 19:49:10 +08:00 已核对浅色/深色真实收卡页：ingest-final-light.png、ingest-final-dark.png；不溢出，新提示可见，恢复原深色且PID33068继续运行。正式基线/改后夹具记录来源顺序、声明长度一致（fixture-comparison.json），未重读媒体校验。证据打包脚本曾因使用PowerShell自动变量input停滞，已改sourceStream并成功收回15个小文件；未触及计时进程。
- 2026-12-06 20:04:11 +08:00 WPF真实整批有效完成1074327.7438ms（17分54.33秒），480分类/480归置/0错误；新版449324.09ms相对WPF快2.39098630倍。新版照片270/4355695782字节为45289.525ms，270分类/归置/0错误。正式原始计时、程序集hash、实际后缀结果记录与CSV已收回office-results；同批WPF照片及并发对照继续。
- 2026-12-06 20:10 +08:00 WPF同270照片完整完成274502.0559ms，新版w32为45289.525ms，约快6.06倍。新版照片w1=69817.9288ms、w4=44814.2243ms，均270分类/270归置/0错误；w4比w32只低约1%，单次测量不足以证明固定w4更快，暂不改变生产源码。全618/w1已开始准备独立夹具，串行排在照片调优之后，准备不计时；最终交卷信未发。
