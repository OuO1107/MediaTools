# 极速整理证据与复跑

2026-12-06（Asia/Shanghai），任务 tid-xc-fastsort-1206。最新移动轮已通过200倍：办公室重新准备的独立618文件，真实服务完整Run为254.62ms，对d345166原1151370.1221ms提速4521.91549倍。最终480媒体唯一归属、附件138、0失败；WinUI构建0警告0错误。最新交付见 **move/REPORT.md**、move/measurement-summary.json，发信及当前交接状态见move/status.json。

原复制版八轮实测和“200倍未过”的旧结论保留在本层REPORT.md，旧状态快照保存在move/previous-copy-status.json；仅代表20:20那轮。新轮按主人后续授权把整理改为移动，收卡复制不动，新批仍不校验/不撤销；累计生产改动仅派单五文件。时间线继续写HANDOFF.md，根status.json与move/status.json均指向最新移动轮。

正式测试主机为 ssh office / LLWBGEAOOTCLROJ。本机 16SUPER 的早期14张循环样本、1600文件中断值仅用于诊断，不参与正式倍数。旧诊断保留以便追溯，DECISION.md 开头已更正机器口径。

真实素材目录共618个物理文件，21,969,559,816字节：270个照片文件（243 ARW、27 DNG）、210个视频物理文件、135 XML、3个旧记录/锁文件。其中包含原目录已有整理副本，不能称618张独立照片。照片对照取同一清单的270个ARW/DNG文件。

每次 prepare 按固定清单逐物理文件复制并编号，保留扩展名，不循环生成素材。原目录只读，默认复制和原件归置均发生在办公室D盘隔离夹具。准备不计时。未清系统缓存；不能称冷盘，不含UI启动。每版独立进程、串行运行，直接反射调用该版真实 SorterService.Run。WPF程序集来自办公室原WPF安装产物，绝非直接File.Copy参考实现。

## 工具

- Measure-Office.ps1：办公室目录内执行，参数 Version=baseline/current/wpf、Set=all618/photos270、Workers及唯一Label。已存在运行目录会拒绝覆盖。
- Finish-Office.ps1：等待基线结束，严格只从补丁包取五个生产文件，原命令构建，再串行跑全批与照片对照。
- Tune-Office.ps1：等待指定前一进程结束，再串行测并发；默认照片并发1和4，也支持 `-Set all618 -WorkerCounts 1` 测全批单路。
- Read-OfficeProgress.ps1：本机通过SSH读取小型进度和磁盘采样；不修改正在运行的夹具。
- Collect-OfficeEvidence.ps1：只打包计时、清单、日志、结果记录和CSV，不传输大素材。原始材料在 office-results/；大夹具/二进制在忽略的 runs/。
- Summarize-Measurements.ps1：从原始 timing.json 生成 measurement-summary.json/csv，并比较夹具清单的来源路径和声明长度、保存 fixture-comparison.json；只有同机执行成功、错误为空且实际分类/归置数量相同才计算倍数。来源清单不一致则拒绝生成汇总，不回读媒体做内容校验。
- validation/FastSortValidation.csproj：真实服务隔离验证，覆盖后缀、无工具、冲突、文件占用、缺失、取消、真实收卡/整理、位置重开与历史撤销。当前8组41断言结果见 validation-result.json。

WinUI现有构建命令：`dotnet build winui\MediaTools.WinUI.sln -c Debug -p:Platform=x64 --nologo -v:minimal`。未改工程配置。办公室及本机构建原始输出已保存。

办公室计时工具可用 `dotnet build docs\evidence-fastsort-1206\benchmark\FastSortOfficeBenchmark.csproj -c Release` 构建。为保持先前本机诊断脚本可复跑，旧 FastSortBenchmark.csproj 继续编译 Program.cs；办公室工具单独编译 OfficeProgram.cs、沿用程序集名 FastSortBenchmark。拆分仅处理工具包装，未改变实际计时调用代码。

验证工具复跑：`dotnet run --project docs\evidence-fastsort-1206\validation\FastSortValidation.csproj -c Debug -- <项目runs内全新夹具路径>`。夹具目录已存在则拒绝运行。不要对用户原素材运行这些破坏性夹具动作。

## 已知范围限制

收卡页已亲看深/浅色截图。由于指定五文件中没有 SorterPage.xaml/.xaml.cs，手动整理页现有横竖、准确模式和旧删除选项文字没有同步修改；真实新整理服务不再执行这些选项的媒体探测或校验。新结果明确不提供撤销，历史可撤销清单仍走原历史流程；仓库保留的旧SHA代码不参与新整理。

完整结果记录是收尾一次写入，不是逐动作持久化撤销日志。进程或系统在动作期间异常终止，不能把未落盘动作自动推断为已完成或自动撤销。这是获准B方案的边界。
