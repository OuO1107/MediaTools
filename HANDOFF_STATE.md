历史快照（2026-12-13），已过期；现状以仓库 README 与 v1.0.124 为准。

# 素材工作台交接

更新于 2026-12-13 19:58，东八区。工作目录 `[LOCAL_PATH] `feat/studio-merge-b-1212`。只做本地提交，不推送、不合并。

## 交付结果

- 成品 `dist/studio-lite-20261213-193213/素材工作台.exe` 和同名目录对应的 ZIP。七页共 35 个场景通过 33 个，时间线保留末刻度差 1 毫秒、切工程后旧提示残留两项。另有四类真实系统操作未执行，见 `MORNING_REPORT.md`。独立验收员完成界面实测，用户随后要求取消额外独立终审。
- 19:48:48 从成品中文入口 59096 冷启动主进程 31136。`evidence/desktop-final-20261213/regression/30-release-D.json`、`session-D.json` 和 `D-cold.png` 单独绑定成品。`D-boss-detail.png`、`D-theme-view.png` 验证详情为正常隔离状态，深浅提示清晰，守护、录制和应用禁用。相关源码验后提交 `3ce5a34`。`D-tl-scroll.png`、`D-tl-result.png` 和 `34-D-convert-close.log` 记录 760×650 DIP 窄屏滚入按钮并点击，19:50:58 生成 XML、摘要、报告，音视频各一轨源帧 223160，0 警告、0 缺失。19:51:00 进程退出码 0，无残留、无 ui_error_log.txt。独立桌面仍有托盘创建失败记录。
- 19:51:55 `originals-20261213-195155-213.json` 核对本机设置与老板键文件 4/4 大小、时间和指纹均与下午基线一致，G 盘两件登记原件 2/2 与早期内容指纹相同。不是对整盘或全天写入情况的证明。14:25 的既有启动来源仍未知。
- 19:57 已核对 `cleanup/apply-*.json` 和 `cleanup-next/` 内带时间戳的 Pilot、Remaining 回执。旧验收包及其样本 6229 件、旧候选和两个隔离根 450 件、重复 LUT 11 件，合计 6690 件 5,473,003,218 字节。实查旧包、两个 TestRoot 和两份项目内 ARW 副本均已移除，保留四种 LUT、截图、账本及报告。早期留证在 `cleanup/retained/`，原 TestRoot 的日志、XML 等在 `cleanup-next/retained/996f955b75c840cfb9cdc948f33fcaa1/` 下，成品退出记录在其中 `regression/StartupDiagnostics/startup-20261213-194849.0443679-p31136.log` 第 57 行。下方有时间的记录为各阶段当时的状态。

## 实测与修复记录

- 16:38 已将 live6 对应的隔离保护、样本收卡和操作工具提交为 `22b690c`。该版 Release x64 的构建输出为 0 警告、0 错误。独立实测已进入七页，涵盖明文草稿发现、搜索、子时间线选择、LUT 模式切换、设置颜色变化及收卡。不能据此认定其余操作已通过。
- 16:47 `ad1fd50` 修正时间线自测把测试目录误当作数字 1 的判断，隔离时不再探测个人加密草稿。该项未单独运行全量测试。没有重新审计旧 Runner，也不以它判定通过。
- 16:48 独立操作员在 live6 上补测。记录在 `evidence/live-acceptance-20261213/live6-20261213-164250-601/`。LUT 按钮改为仅在隔离时用配置中的测试路径替代文件弹窗，两种导出共用正式处理流程，待构建实测。方向识别和转换正在分别处理。收卡页已分别修过历史关联显示、页面目标和服务目标三次，不再追加页面修复轮次。

- 16:57 补测已结束，两个进程正常关闭。独立报告 `evidence/live-acceptance-20261213/live6-20261213-164250-601/LIVE6-20261213-164250.txt` 记录命令跳转、按后缀实际归档两件、切页、深浅色和重启保持。发现目录提示未更新、色号框显示默认蓝色、参考图归档后路径过期。归档见 `evidence/desktop-final-20261213/live6-sorter/`、`live6-ledger.json`、`package-fingerprints.json`。同目录 `orientation-second-set.json` 记录另一套横竖方样本。
- 17:07 正式老板键交接记录的写入为 14:25:30，记录进程 22308，来源尚未证实。仅查阅必要元数据，未改动。见 `evidence/desktop-final-20261213/bosskey-before.json`。方向识别和时间线代码已落盘，待编译与验收。

- 17:18 修正设置页用默认蓝色替换真实色值、聚焦色号框宽度，恢复内置取色器。整理页处理已选目录还显示未选择、切页丢失分组视图、按后缀移动了参考图后路径未跟随、正式撤销可用性检查被隔离条件误拦。已改，未验。`evidence/20261213-171614/build.log` 退出码 0，警告和错误均为 0。候选轻量包 `dist/studio-lite-20261213-171714/` 共 86 文件、47.57 MiB，ZIP 逐项相符，中文入口依赖检查退出 0。见 `evidence/lite-20261213-171714/build-report.txt`、`launcher-check.json`。已交独立验收员操作。

- 17:27 `evidence/desktop-final-20261213/launch-origin.json` 记录了对 PID 22308 的一次只读追查。启动诊断有启动完成标记，未载明可执行文件或包名，来源未知。`card-copies-check.json` 核对了两份项目内相机副本与早期登记的大小、指纹相符。`build-history/ui-package-*/index.json` 保留 07:51 产生的 756 项和 07:52 产生的 766 项清单，前者无原始清单，后者已核对原 764 项。此时尚未清理。

- 17:29 原中文启动器进程 41324 启动轻量目录内进程 2304，独立操作员已绑定主窗口并实点快速扫描，共 3 个文件、1 组、需确认 0。`evidence/desktop-final-20261213/ui/actions.log` 第 7–16 行及隔离区 `StartupDiagnostics/startup-20261213-172649.8981039-p2304.log` 可核对启动及跳过真实老板键。七页串联另用 `regression/` 下的独立小样。

- 17:34 轻量包快速方向三件已实际分类，独立核验原件和归档指纹相同。准确模式扫描与执行均失败，系统 onnxruntime.dll 缺少 OrtGetApiBase。见 `evidence/desktop-final-20261213/ui/15-acc-ready-uia.json`、`ui/A-Fast/`、`ui/A-Accurate/` 及 17:33:43 运行 CSV。不能把快速当成准确模式，下一轮按同一组视频复测。

- 17:49 `dd01f02` 为时间线修复。独立操作员已实测搜索、拖动和两次转换，`evidence/desktop-final-20261213/ui/34-xml-check.json` 两份 XML 均可解析，引用指向隔离样本。25 帧片源无时间码，两份内容相同，不能据此判断带时码补偿。`981a7ee` 为 LUT 修复。`ui/68-lut-20261213-174725.json` 记录了调参、四模式预览与重置，导出当前 1 份、全部 4 份，每份 4913 个节点，误差超过百万分之一的节点为 0。`ui/67-closed.json` 记录进程 2304 退出，未见黑匣子日志。
- 17:49 系统自带的应用框架 2.7 含可用的 ONNX Runtime 1.28.3，直接查询其 API 24 与 DirectML 入口均存在。`evidence/desktop-final-20261213/runtime-probe.json` 是本机已安装版本记录。下一版轻量程序将使用已加载的应用框架，不改变包体组成，保留自包含版原依赖。尚未实测新加载路径。

- 17:56 独立图检 `ui/70-observations-20261213-175035.json` 定位了整理页错误说明截断、空态重复、时间线短片标尺重复与首屏裁切、LUT 首次进入浅色模式按钮仍深色和日志右端裁切。三页开始第二轮处理。带真实源时间码的 59.94 帧假素材已备妥，直接读取和管道探测均为 `01:02:03;04`，见 `TC5994-20261213-175116-verified.json`。待实际应用两种转换核对。

- 17:59 已从当前 WinUI 框架目录加载模型运行库，采用微软提供的绑定入口，原模型和置信度不变。整理反馈移至滚动区外，底部详情换行。LUT 进入页面和切换主题时同步配色，日志限制宽度换行。独立施工调整时间线标尺、长路径和操作区。`evidence/20261213-175816/build.log` 中 0 警告、0 错误。两次编译前残留均为 0。原脚本产出 `dist/studio-lite-20261213-175853/`，共 86 项、47.57 MiB，ZIP 13.84 MiB。`evidence/lite-20261213-175853/` 中包体与压缩内容核对一致、中文入口依赖检查退出 0。已交原独立验收员复测，待查实测结果。

- 18:00 核对构建时间发现 `TimelinePage.Studio.cs` 有一处短时间刻度细化在 17:59:31 才写入，晚于 17:59:15 的成品主 DLL。175853 只作复测候选，下一包必须重新构建，在完整串联中检查 4 秒刻度到毫秒及首尾。

- 18:16 独立复测 175853 版，中文入口 45052 启动 WinUI 46112。`ui/B10-onnx.json` 记录应用框架运行库 1.28.3。`ui/B-Accurate/` 的 180327 逐文件记录中，方屏 0.95、横屏 0.96 均归档，竖屏 0.95 与文件方向冲突，原位留待确认。`ui/B11-sorted-hashes.json` 中 5 份指纹与输入相符。已本地提交方向服务 `df58121`。`ui/B12-stable-uia.json` 显示整理统计仅 18 像素，滚动后为 28 像素。
- 18:16 `ui/B-DF/`、`ui/B-NDF/` 两份 59.94 帧 XML 实际音视频都在第 223160 帧，分别为 `01:02:03;04`、`01:01:59:20`。两份报告均为 0 警告。`ui/B33-log-uia.json` 证明中文“警告 0”被误判。整理统计与零警告提示进入各自第三轮修复。LUT 浅色首次按钮和长路径换行已独立看图，见 `ui/B01-first.png`、`B43-details.png`、`B45-bottom.png` 和 `B-All/proof.json`。
- 18:16 旧验收包与旧小样清理工具在 `evidence/desktop-final-20261213/cleanup/`，两次预演列出 6229 个文件共 4659715105 字节，未执行删除。

- 18:19 LUT 第二轮在本地提交为 `278567f`。`ui/B54-error-top-uia.json` 有完整缺模型原因。`ui/B56-restored.json` 显示原名、字节数、模型指纹及两件测试视频均与操作前一致。`ui/B57-closed.json` 记录 18:17:40 退出，同包进程和黑匣子记录均为 0。已将统计与状态行移到图表上方，保留顶栏完成信息，转换页面只排除完整中英文零警告摘要。补充 `TimelineReworkSelfTest.cs` 的中文零警告、正数、同一行真实警告断言，未执行全量自测。待新包真机复测。

- 18:22 `evidence/lite-20261213-182006/` 为第三轮代码尚未全部落盘时的中间包。原版 B 补充图 `ui/B50-missing-scan-result.png`、`B55-error-bottom.png`、`B14-scroll.png` 对照 `ui/B-logs/` 显示扫描失败又恢复上批计数、隔离清单路径被清空及同一件重复计作跳过与待确认。上述情况与统计裁切合并为整理页第三轮修复，等同一现场验收员复测，不另开第四轮。

- 18:38 第三轮已写入。扫描时清空旧进度和计数，只保留最近一次整理报告，显示隔离清单且仍禁撤销。`FillCounts` 只算图例，保留业务层的已跳过数和待确认数。服务和页面最后写入为 18:25:54、18:25:55。`evidence/desktop-final-20261213/build-session-20261213-182619-489.log` 记录两次编译前残留 0、构建退出 0、警告错误各 0。`dist/studio-lite-20261213-182645/` 服务和主程序分别在 18:26:48、18:27:09 生成。`evidence/lite-20261213-182645/` 记录 86 件、49,881,799 字节，ZIP 逐项一致，中文入口依赖检查退出 0。`ui/B-tc5994-20261213-182457.json` 和 `ui/B58-lut-hashes.json` 已保留第二版双时间码核验与导出对照。新包交原验收员 C 批复测，串联使用独立的 `regression/TestRoot`。

- 18:45 独立验收员从 182645 版中文入口 35920 进入主进程 40268，见 `ui/session-C.json`。`ui/C05-scanned.png`、`C07-sorted.png`、`C10-bottom.png`、`C09-hashes.json` 记录本批 2 项，方屏归档 1 项，竖屏原位留待确认 1 项，跳过 0 项。首屏统计完整，3 份文件与输入指纹相符。`C12-scan-result.png`、`C18-failed-top.png`、`C19-failed-bottom.png` 和 `C22-failed-check.json` 确认缺模型扫描没有旧成功数字，失败清单和日志对应，0 次操作，`C17-restored.json` 核对模型已恢复。分类统计提交 `e9b4dce`，整理页提交 `5fba235`。`regression/05-release.json` 逐件核对串联使用的 86 件成品。另一次从 PowerShell 直接加载 WinUI 程序集的补充检查退出 50，无诊断输出，不算通过。

- 18:49 时间线本地提交 `9900c93`。`ui/C-tc5994-20261213-184525.json` 记录 DF 与 NDF 各 10 项对照，音视频均为 223160 帧。`C28-df-result.png`、`C33-ndf-result.png` 中 0 警告显示正常完成，`C36-old-result.png`、`C38-true-log-uia.json` 中旧夹具保留 2 条真实警告。独立图检确认 4 秒样本标尺首尾清楚，4.004 秒样本末端画成 4.003 秒，按 3 轮上限留下该显示偏差。`C47-closed.json` 确认 18:47:24 同包进程 0，未发现界面错误日志。已交独立验收员实跑七页。
- 18:49 另用原 `TimelineReworkSelfTest` 项目单独构建，编译前进程 0，警告错误各 0。`specific-20261213-184725-833.log` 记录 3 条 `ConversionFeedbackChecks` 以及 6 种中英文输入。该进程已加载自测版服务，再加载成品同名程序集失败。分进程用成品服务核对待确认 1 件时实际跳过 0 和 2 均不被覆盖，见 `sorter-specific-20261213-184806-472.log`。只运行上述专项，未运行整套自测。原完整方向测试会执行撤销，解密测试依赖非隔离路径和组件，不据此放宽隔离。

- 19:03 复测意见见 `ui/C-observations-20261213-190053.json`。`C-stable-hover-20261213-185015.png` 对照扫描、转换、时间码、光影及选择 LUT 的悬停，亦有按住和聚焦图。`C48-timeline-readback.json` 将末刻度偏差定位到换算后截断。另有 `C34-old.png` 显示切换工程后仍保留上次成功提示，不能据此认定新工程已转换。两处问题均按三轮上限留档。
- 19:03 `regression/session-A.json` 记录 18:51:06 中文入口 1252 → 主进程 31976，零字节隔离设置恢复到 1840 字节，关窗后仍可读。`regression/09-A-close-B-start.log` 和 `closed-A.json` 记录进程关闭，退出码为空。18:59:42 入口 60208 → 29424，独立样本串联开始。`originals-20261213-185107-647.json` 因检查工具取不到父目录附加属性而没读到文件，已改用目录自身属性，`originals-20261213-185218-789.json` 核对正式文件 4/4 与基线相符。

- 19:06 设置修复本地提交 `f6f44d7`。`regression/B-04-settings.png`、`B-hex-focus.png` 与 `B-picker-disk.json` 记录初始 #0F7B6C，界面像素 RGB(15,123,108)，聚焦后末位完整。操作内置取色器后色号 #18C7AF，切页后与隔离设置相符。19:07:14 和 19:07:17 是验收工具在切页后枚举控件遇到空值。两次导航已切到素材整理、时间线，等 800 毫秒后各读到 67、71 个节点，见 `regression/16-views.log`、`B-dark-more-Sorter.png`、`B-dark-more-Timeline.png`。
- 19:10 `regression/19-files-proof.json` 确认收卡 1/1，应用内部跳过内容校验，外部核对两份文件各 1,053,673 字节且指纹相同。按后缀整理 2 段视频和 1 张参考图，归档前后逐件指纹相同。`B-sort-done-disk.json` 记录引用已改为 `SorterInput/SorterInputpng/ReferenceImage.png`。`19-switch-proof.json`、`B-sort-switch-times.json` 对照业务记录，19:10:27.493 开始整理，.497 发出切页请求，.571 已完成整理，19:10:29.515 导航完成。证明已在整理期间请求切页，未证明离开页面后后台仍在整理。
- 19:22 `regression/20-narrow.log`、`B-narrow-*.png` 有 760×650 DIP 深浅色七页，`19-dark-ruler.png`、`21-light-ruler-result.png` 可见两种主题末刻度均少 1 毫秒。DF 再次生成音视频源帧 223160。`23-entries.log` 记录 4 个流程及 5 张卡片的去向，`24-keys.log`、`25-reopen.log` 记录无结果回车、退出搜索、选中整理和正常关窗，重开后进程 40836。

- 19:26 `regression/26-C-verify.log`、`C-settings.png` 和 `C-running-disk.json` 证明重开后浅色、#18C7AF、按文件夹、整理根和已移动参考图均保留。`27-C-scroll-close.log`、`27-scroll.jpg` 记录七页滚动。窄屏时间线首次请求到底，读回 2.96%，尚未看到转换按钮。`28-ABC-closed.json` 和 `29-ABC-review.json` 中，三次关窗的单份记录虽无退出码，产品启动诊断均有 ProcessExit code=0，无残余进程或 ui_error_log.txt。独立桌面的托盘创建三次失败（0x80131509），关闭窗口后直接退出。没有改动托盘逻辑或在用户桌面另试。19:07 的两次取证异常在同期业务日志没有对应异常。
- 19:32 独立图检确认初次浅色老板键提示是暗红底黑字，对比度 1.52:1。正常隔离只读提示与真正的文件加载失败共用了错误级别。修正后，只有路径校验成功、明确跳过读取时才用信息提示，保留错误和只读限制。原 `tools/package_studio_lite.ps1` 发布 `dist/studio-lite-20261213-193213/`，`evidence/20261213-193135/build.log`、`build-session-20261213-193135-479.log` 记录两次编译前进程均 0、Release x64 构建 0 警告 0 错误。`evidence/lite-20261213-193213/` 记录 86 项 49,881,799 字节，中文入口检查退出 0。ZIP 指纹 `5BADB678E57FC08B32F23B731F2B7AE98CD937AD611475BD7EEF60E24494A6FF`。
- 19:36 `release-compare-20261213-193420.json` 两版目录和 ZIP 各自均与清单相符。182645 到 193213 无新增缺失，78 项相同、8 项不同。主程序集内的版本分别对应构建时的 278567f 与 f6f44d7，后者还包含当时待验证的老板键提示改动。`methods-20261213-193617-690.json` 比较原始方法指令，服务 1910、共享 177、老板键守护 10、中文入口 19 均相同。桌面组件与界面组件有差异，不能以此宣称两个包完全一样。场景按实际测试版本记录。

## 证据与口径

- `evidence/live-acceptance-20261213/` 内以原始截图、带时刻的操作记录、控件快照、`live6-copy-proof.json` 为准。现场综述曾经由主会话补写。早先的整理扫描发生在 live2。live6 原始进程 45236 已退出，复制了 1 个 1,053,673 字节样本，原件与副本的外部 SHA-256 一致，应用内部未做内容校验。`32-live6-ingest-before-copy.png`、`33-live6-copy-result.png` 记录了路径与完成状态。该次目的地和账本均在隔离区。
- `evidence/desktop-final-20261213/` 内的 `settings-before.json` 仅记录后半程两份正式设置的时间和指纹，不是全天基线。`fixtures-before.json` 记录新隔离区 13 个文件和指纹，共 538,951,669 字节，含现有媒体工具和项目模型的物理副本。`video-properties.json` 记录横屏 640×360、竖屏 360×640。时间线和 LUT 使用独立的 Media 目录，整理不会移走它们。
- 原发布方式见 `docs/studio-ui/集成记录.md` 及 `tools/package_studio_lite.ps1`，入口 `dist/studio-lite-日期时间/素材工作台.exe`。`package_studio_clean.ps1` 生成的是调试验收用自包含目录，不能用它代替轻量交付。

## 晨报场景对应证据

同一目标的多次运行只计一次。按本轮真机反馈后的修复批次计轮次，不把构建、静态改动、补拍和同一批次内的拆分提交另算一轮。以下路径以 `evidence/desktop-final-20261213` 为基准。

| 页面 | 独立操作或核对目标 | 原始证据 |
| --- | --- | --- |
| 概览 | 4 个流程入口、5 张功能卡、连续点击、空搜与无匹配退出、点选或回车跳转 | `regression/23-entries.log`、`24-keys.log`、`25-reopen.log`，鼠标实点和连点另见早期 `live6-20261213-164250-601/02-home-double.png`、`07-command-result.png` 与操作记录 |
| 收卡台 | 指定来源和目的地、复制后两份内容一致、实际账本与完成提示相符 | `live6-ledger.json`、`regression/17-ingest.log`、`19-files-proof.json`、`B-ingest-result.png` |
| 素材整理 | 扫描并按后缀归档、立即请求切页及返回分组、移动参考图后更新引用、快速识别三种方向、准确识别归档、方向冲突保留并正确统计、缺模型时的失败提示和清单 | `regression/19-files-proof.json`、`19-switch-proof.json`、`29-ABC-review.json`、`ui/A-Fast/`、`B-Accurate/`、`C09-hashes.json`、`C22-failed-check.json` |
| 时间线转换 | 搜索切换草稿和子时间线、拖动播放位置、DF、NDF、区分零警告和真实警告、窄屏转换按钮。另查末刻度和切工程清除旧状态 | `ui/70-observations-20261213-175035.json`、`C-tc5994-20261213-184525.json`、`C-observations-20261213-190053.json`、`regression/21-light-ruler-result.png` |
| 分离 LUT | 读入文件和参考图、四模式、调参和 S-Log、分屏和重置、两种导出逐点对照、初次配色及日志长路径 | `ui/68-lut-20261213-174725.json`、同名图、`B01-first.png`、`B45-bottom.png`、`B-All/proof.json` |
| 老板键 | 隔离状态和禁止启动、浅色及深色提示与详情 | `regression/29-ABC-review.json` 保留整改前证据 |
| 设置 | 空文件启动恢复、颜色和聚焦显示、取色保存与重开、主题和宽窄窗口切换 | `regression/29-ABC-review.json`、`14-settings-view.png`、`20-narrow-one.jpg`、`20-narrow-two.jpg`、`26-reopen.jpg`、`27-scroll.jpg` |

## 使用边界

启动前注入隔离环境。真实卡、个人素材、正式设置只读，不操作真实老板键、真实自启、原生文件弹窗，不启动剪映或达芬奇。每次编译和发布前先停产品进程。测试用 XML 引用了临时样本，清理后不能直接用于核画面。真正交片前需要在自己的工程中重新导出，导入达芬奇核对。
