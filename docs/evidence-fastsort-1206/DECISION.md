# 极速整理：清单与撤销待决

记录时间：2026-12-06 18:41:50 +08:00（Asia/Shanghai）。任务：tid-xc-fastsort-1206。

续工说明（2026-12-06）：主人已批准 B，下文是裁定前的历史诊断。原文误把本机 16SUPER 称作办公室；真正办公室为 ssh office / LLWBGEAOOTCLROJ。正式验收使用618文件真实批次，最新状态见 HANDOFF.md，不能用下文循环小样本或中断值作为办公室成绩。

本轮状态：待决。生产源码零改动，未完成极速整理，未取得有效的改前／改后提速倍数。

派单明确要求：「清单／撤销（SortManifestSession）如果不拖慢速度就保留；拖慢就先停下报王姐定，不许自作主张砍。」本轮发现这部分既有显著读盘开销，又在真实运行中导致整理中断，因此停在这项决策，不绕过现有清单，不擅自取消撤销。

## 已经亲手核实的结果

- 办公室主机：16SUPER；PowerShell 7.6.10；D 盘 NTFS，卷健康状态 Healthy。
- 已执行 git fetch origin master、git merge --ff-only origin/master。HEAD、master、origin/master 均为 d34516633a7b1ec62e66edf70601b0f55c7c4a10。
- 工作分支：Dylan-1107/fastsort-1206。GitHub 仓库查询结果为 PRIVATE；未改公开状态、未强推、未合入 master。
- 改前 WinUI 真构建：`dotnet build winui\MediaTools.WinUI.sln -c Debug -p:Platform=x64 --nologo -v:minimal`，退出码 0，0 警告，0 错误，16.23 秒。原始输出：baseline-build.txt。
- 将构建出的原版 MediaTools.Services.dll、MediaTools.Shared.dll 固定在 baseline-libs；哈希证据：baseline-assemblies.json。计时工具直接引用此原版程序集，不替换生产逻辑。
- 未改 UI，没有进行新版启动／截图验收；这两项留在真正修改后完成。

## 计时口径和实测

尚未定位主人昨天那批 1600 张照片。本轮从 D:\牛仔 的 14 张真实 JPEG 只读取样，循环复制出测试文件。所有测试素材、分类副本、原件归置和清单都在本项目 runs 目录；未整理、移动或覆盖外部原照片。源清单：source-photos.txt。

夹具准备不计时。每种模式生成名称和字节内容相同的独立输入；计时从调用真实动作开始，到真实动作返回／抛错结束。没有清除系统缓存；小样本包含首次方法调用与 JIT 成本，不用于外推 1600 文件吞吐。

| 模式 | 文件和数据量 | 实测 | 执行结果 | 证据 |
| --- | --- | --- | --- | --- |
| 原版 SorterService.Run | 1 文件，1,988,614 字节 | 73.1820 ms | 分类 1、归置 1；成功；进程读 19,887,521 字节 | sorter-1-timing.json |
| 原版 SortManifestSession.CopyFile＋MoveOriginal＋Finish | 同一文件，1,988,614 字节 | 69.9802 ms | 分类 1、归置 1；成功；进程读 15,910,303 字节 | manifest-1-timing.json |
| 直接 File.Copy＋File.Move 参照 | 同一文件，1,988,614 字节 | 1.4805 ms | 分类 1、归置 1；成功；进程读 1,988,614 字节 | plain-1-timing.json |
| 直接 File.Copy＋File.Move 参照 | 1600 文件，2,902,763,578 字节 | 2684.0949 ms | 分类 1600、归置 1600；成功 | plain-1600-timing.json |
| 原版 SorterService.Run | 相同 1600 文件，2,902,763,578 字节 | 216.9078 ms 后中断 | 只生成分类件 5、归置 4；失败；原生错误码 1175 | sorter-1600-timing.json |

216.9078 ms 是失败中断时间，绝不是 1600 文件整理耗时。直接复制参照没有清单、报告和产品 UI，绝不是修改后的产品成绩，也不是旧 WPF 成绩。没有有效的整批产品基线，因此不计算改前／改后倍数，不声明达到 200 倍。

三次 32 文件原版预跑也都在清单替换时中断。保留完整异常：baseline-pilot-output.txt、baseline-pilot-retry-output.txt，以及 runs 内每次 timing.json。最早一次记录见 HANDOFF.md。计时工具在失败时也保存真实落地文件数，不能用计划文件数代替成功文件数。

## 源码证据与确定的瓶颈

1. src/MediaTools.Modules/Sorter/SortManifestSession.cs：Apply 先 ReadIdentity(source)，写 Pending，再 RequireIdentity(source)，执行复制／移动，RequireIdentity(target)，复制还再 RequireIdentity(source)，最后写 Applied。ReadIdentity 会读取全文件计算 SHA-256。复制加归置仅这层就有七次完整内容读取；单文件实测清单路径读盘约为输入的八倍，其中还包含实际 File.Copy 的一次读取。
2. 同一文件的 Save：每个动作 Pending／Applied 各重写整份 Entries，Flush(true)，再 File.Replace。文件越多，每次写的清单也越大；全批次反复序列化量随条目数增长。基线失败堆栈直接指向此 File.Replace；1600 试跑记录了原生错误 1175。
3. src/MediaTools.Modules/Sorter/SorterService.cs：ArchiveClassifiedOriginal 又做 FilesEqual(source, classified)，并且 RunNative 还有 SourceMatches 与长度复核。小样本中照片识别没有启动 ffprobe，故照片慢不能归因于视频方向探测。
4. src/MediaTools.Modules/Sorter/SortUndoService.cs：RequireOpenIdentity 直接对已打开源／目标 SHA-256 与 entry.Sha256 比较；SortManifestStore.Load 同时强制每条记录必须有 64 位 SHA-256。只把排序中的哈希删除、保留空字段，会让现有撤销失效，不能用填零指纹或放宽断言来糊弄。
5. winui/src/MediaTools.WinUI/Ingest/IngestFinalLocations.cs：RememberCandidates 的视频目标仍按横／竖分类名称推导。视频改按后缀后，需要同步改映射，否则它会登记错误的最终位置。

1175 的微软文档名称为 ERROR_UNABLE_TO_REMOVE_REPLACED，说明被替换文件未能删除；文档没有证明本机哪个进程造成它。本轮没有证据把原因归到杀毒、权限、Orca 或硬盘，暂不作这些判断。

官方来源（2026-12-06 查询）：
- https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-replacefilew
- https://learn.microsoft.com/en-us/dotnet/api/system.io.file.replace?view=net-10.0

## 请王姐定的两种方案

### A：保留撤销，清单改为轻量批量记账（推荐，未实施）

将来用法：选来源和目的地，点「收卡并整理」；照片和视频统一按后缀成批归类，拷贝调用返回即计完成，失败逐项列出；需要撤销时才点「撤销本批整理」。整理期间不读内容、不探测方向、不做长度或哈希核对。旧批次仍使用旧撤销规则。

设计草图：维持 SorterService.Run 的公开签名；内部先按扩展名生成文件动作列表，一次准备本批路径和目录，再执行批量文件动作并限频回报进度。SortManifestSession 提供批量记账入口，记录每个动作和真实返回状态；写前／收尾批量落盘，取消和失败留下未确认状态，不伪造已完成。新记录格式与旧格式区分。新批次的撤销使用独立分支，必要的内容核对移到用户真的点击撤销时；整理结束本身不触发这些核对。

取舍：保留撤销，但批量检查点会扩大异常中断时的未确认范围；未确认动作不能自动猜着回退。保留旧的逐文件全清单强制刷盘，就无法去掉已确认的这部分开销。

需要在原五个文件外额外放行四个直接关联文件，范围仍只在整理／收卡：

- src/MediaTools.Modules/Sorter/SortUndoService.cs：支持不在整理时算哈希的新批次记录，保留旧批次撤销。
- winui/src/MediaTools.WinUI/Ingest/IngestFinalLocations.cs：视频最终位置改按后缀映射。
- winui/src/MediaTools.WinUI/Pages/SorterPage.xaml：移除不再适用的横竖、准确抽样及「核验后删除」提示。
- winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs：同步页面状态与后缀分类显示，不把视频谎报为横版或图片。

### B：本轮不提供新批次撤销，保留结果和失败清单（未实施）

将来用法相同；旧批次撤销仍可用，新批次完成后只显示真实分类位置、失败文件及原因，不提供新批次撤销。

设计草图：执行器只记录源路径、目标路径和真实文件动作结果，收尾输出清单；页面明确禁用新批次撤销入口。取舍是接口简单、记账更轻，但主人需要明确批准这个功能变化。没有批准不能砍掉。

## 继续后仍必须完成的验收

- 先按批准方案处理清单阻塞，不能改配置掩盖基线失败；将同一套 1600 输入复用于改后计时，补冷／热调用说明。
- 定位并测同一批照片的旧 WPF，不能把直接 File.Copy 参照或同源 WinUI 服务冒充旧 WPF。
- 图片、视频、大小写后缀、重名、复制失败、取消、历史清单、新旧撤销和收卡最终路径，按实际获批范围验证；失败必须显示具体文件。
- WinUI 再构建 0 错误，实际启动并截图检查界面；记录改前／改后耗时及有效倍数。200 倍未达到就列出实测与剩余瓶颈，不能降标准报完成。
- 改动留在当前任务分支，正常推送私有 origin；合回 master 必须由主人批准。

交卷信尚未发送 done。本轮发送 pending 求决信；完整任务继续等待清单／撤销方案裁定。

## 2026-12-06 续工裁定

主人已选 B，撤销待决已解除。新批次仅结果与失败记录，不生成可撤销批次；旧批次仍使用原撤销。计时改用 ssh office 的真实目录副本。
