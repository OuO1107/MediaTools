# MTQA 取证清单（第一段诊断包）

2026-12-10，北京时间。执行人：王姐。本会话没有操作 MTQA 或基线快照。

本包只新增诊断，C 未修复。应用目录 `studio-clean-20261210-145153`，771 文件 / 574,642,328 B，`MediaTools.WinUI.dll` SHA256 为 `7153B80B5CEAAEB1542EF66622F2FD4C1B2D59DCADEC21A30C53F56E2B0E348C`；逐文件清单在包内 SHA256SUMS.txt（不包含它自身及 build-report.txt）。包内没有 safe-mode.ini，不需要先删任何文件。

## 同次取证流程

准备新的证据总目录；应用包、工具和证据都复制到本次 QA 工作目录，不覆盖旧样本。保持 MTQA 既有主题和设置口径；不要为了诊断改九项已排除特性，不恢复 Mica，不改变快照。若已有 Studio 进程，先由其所有者正常退出；脚本拒绝杀既有进程。普通账号交互桌面须已登录且未锁屏，截图时不要遮挡窗口。

工具为本目录的 collect-render.ps1、trace-render.ps1。应用采集器拒绝以管理员启动，ETW 采集器要求管理员。下面 `$base`、`$app`、`$tools` 由王姐填成客机实际路径；每个模式用独立目录。Windows PowerShell 5.1 和 PowerShell 7 均用已有命令执行，不要求安装额外运行库。

先做 passive。管理员终端：

```powershell
& "$tools\trace-render.ps1" -Action start -OutDir "$base\passive-etw"
```

普通用户终端：

```powershell
& "$tools\collect-render.ps1" -AppDir $app -OutDir "$base\passive-app" -Mode passive
```

管理员终端立即停止同一个 ETW 会话：

```powershell
& "$tools\trace-render.ps1" -Action stop -OutDir "$base\passive-etw"
```

再按同样顺序把目录与模式改为 probe，收一次独立 probe-app / probe-etw。不要给 MTQA 传 InitialRect；开发机才使用该参数把窗口放到已核验 VDD。应用每轮采集约 20 秒，分别在找到 HWND 后第 4、8、18 秒抓 PrintWindow 和屏幕图；应用主动探针约在 Loaded 后第 5 秒提交、第 10 秒离屏渲染，精确先后以日志/QPC为准。

WPR 使用 XAMLActivity、DesktopComposition、GPU 内置 profile 和独立 instance。若任一 profile 不存在、权限不足或会话冲突，保留 wpr.log / trace-state.json 原样回传；不能运行全局 `wpr -cancel` 影响其他会话。stop 失败同样保留记录，不覆盖 ETL、不用其他会话冒充。ETW 启停尚未在开发侧实采，不能预称 MTQA 一定成功。

采集脚本默认只退出自己新建的 UI 进程；它先正常关闭，2 秒后仍存活才按保存的 PID 结束。不会按名称批量杀程序。采集失败也会写 manifest.json 和错误。主动模式可能改变白屏，因此必须先 passive 再 probe；如 active 后恢复，只能记“探针改变现象”，不能报修好。

## 必须原样回传的文件

- passive-app 与 probe-app 整目录：manifest.json、diagnostics/startup-*.log、t4/t8/t18 的 printwindow/screen PNG；probe 另有 diagnostics/xaml-offscreen-p<PID>.png（若生成失败，回传日志即可，不能补一张开发图）。
- passive-etw 与 probe-etw：render.etl、trace-state.json、wpr.log；失败时回传现有文件和错误，不删失败记录。
- 原有应用日志中同一时间段的运行异常，如有；不要求重测裸启动和老板键握手。保留包 DLL 哈希和机器标识，用 manifest 验证 PID/HWND/时间属于同一轮。

## 优先摘出的标记

1. `RenderDiag.Start`：模式、HWND、appWindowId、QPC frequency；manifest 有 PID、同单位 QPC、包哈希与截图时间。
2. `RenderDiag.XamlRoot`、`Islands`：根尺寸、scale、hostVisible；通过相同 appWindowId 对齐内容岛的 connected / closed / islandVisible / siteVisible / ActualSize。
3. `RenderDiag.Root/Frame/Page`、`RootVisual/FrameVisual`、`Tree`：Loaded、非零布局、Opacity、Visibility、clip 与 transform、树节点数量。祖先 Visual 的 Size=0 单独不能判错，开发正常时部分祖先也为 0；Tree.loaded 也不要求等于 nodes。
4. `RenderDiag.Sample`：秒级存活与累计渲染回调。即使帧数不增加也继续采样；只有回调仍不能证明显示。
5. probe 的 `Commit.begin/completed/timeout/failed` 和 `Bitmap.begin/completed/timeout/failed`，失败下面的 HRESULT/异常全文。timeout 只表示 5 秒未完成，不伪造 HRESULT；可能有迟到的 completed，不能漏读。

## 判定口径

| 实际证据 | 可以下的结论 | 下一步定位方向 |
| --- | --- | --- |
| 内容岛与窗口 appWindowId 一致，但 disconnected、closed 或 host/site 不可见，持续多个采样 | 存在具体连接/可见性异常 | 追对应内容岛宿主生命周期，不碰九项已排除特性 |
| 根/页面布局为零、页面缺失或根/祖先 opacity=0/visibility=False、异常裁剪 | 存在树/布局/视觉状态线索；须与正常开发值对照 | 沿命中元素及父链追来源；先证据核实再改 |
| XAML 离屏图有文字/控件，屏幕仍空白 | XAML 可生成离屏像素，尚不能证明桌面提交/呈现 | 重点关联同次 DWM/DComp/DXG 轨迹 |
| Commit.failed 且有 HRESULT，或超过5秒无 completed | 当前提交请求失败或持续挂起 | 根据真实 HRESULT 和同次 ETW 追管线失败；超时不能等同驱动故障 |
| Commit.completed，屏幕仍空白 | 提交请求完成；**不能判 DWM 已呈现内容** | 继续检查 ETW，不以 S_OK 结案 |
| passive 空白、probe 在提交/离屏后恢复 | 主动探针对现象有影响 | 比对 t4/t8/t18 和 QPC 定位触发时刻；不是正式修复 |
| ETW 明确关联目标 PID/窗口/合成资源的提交、表面更新与 DWM 消费/呈现事件，且日志时间匹配 | 可按实际事件判断提交到了哪一层 | 记录事件名/ID、资源或提交序号、时间、状态码，追最后一个成功阶段 |
| 只有全局 DWM 帧率/GPU 活跃、ETL 文件存在，或 provider 缺失、事件丢失、无目标资源映射 | **证据不足**，不能判断该窗口内容已提交或未提交 | 回传原始 ETL 与采集错误，再针对缺失 provider 定向补采 |

王姐无需凭 ETL 文件大小手判：回传原始轨迹即可，由开发侧继续分析。WPA 中先检查 trace diagnostics / lost events，再用 Generic Events、XAML Frame Analysis、GPU/DWM 表按目标 PID 与 manifest/QPC 区间过滤；不同系统事件版本可能不同，不能硬编一组事件 ID。必须给出目标 PID→内容岛/资源→提交→DWM 消费之间可核实的关联；找不到关联就判证据不足。DWM 合成/呈现也不证明屏幕图中一定包含对应控件，最终还须对照屏幕 PNG。

离屏 RenderTargetBitmap 不是屏幕抓图，对独立 Composition 或其他特殊表面可能有捕获限制；空离屏图单独不能判渲染树为空。截图像素继续沿用第 2 轮 analyze_capture.py（窗口裁剪：标题前44行，内容第44行到底，RGB 任一分量<245算非白）；深色主题的非白率不能和 MTQA 浅色 2.72%直接比较。新包若尺寸/DPI不同，要保留 manifest 原值，不能用改尺寸制造相同百分比。

## R8 工具返修补充（2026-12-10）

Windows PowerShell 5.1 现可解析两脚本。每次 collect 会在目标OutDir旁产生唯一 `*.collect-entry.*.log`，即使参数、包路径、权限等前置检查失败也会留下入口和错误；trace 会产生 `trace-<action>-entry.*.log`。两份 side log 都要连同原目录整份回传。collect 记录每个 t4/t8/t18 PrintWindow / screen 调用前后状态；若有 BEGIN 无 END，结合进程状态及对应屏幕抓图再判是否停在该调用，不把超时当作事实。

上轮资料没有两个 collect 对应的 `fw-passive-collect.log` / `fw-probe-collect.log`，故无法从回传证明客机 wrapper 被启动。等价 wrapper 在本机 PS 5.1 实测，即使 collect 因旧编码解析失败，外层也会写 START、解析错误、EXIT 1、DONE 和 done 文件。宿主驱动的 `task-started` 是无条件输出，schtasks 输出/返回码被丢弃，180秒仅是等待 done 文件的时长；**因此既有资料不能确定上轮具体是哪一步令外层日志缺失，也不能声称是 collect 脚本解析失败导致。** 重跑时请另回传该两步的 schtasks Create/Run 实际返回码与错误、任务最终状态/LastTaskResult、TaskScheduler Operational 对应时段事件；不要提供凭据。若 `fw-step` 的 START 仍不存在，这些信息用于区分任务注册失败、未启动或客机入口/日志目录异常。

## 官方 API 核实来源

Microsoft Learn：

- https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.compositor.requestcommitasync
- https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.content.contentisland
- https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.xamlroot.contentislandenvironment
- https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.media.imaging.rendertargetbitmap

成员经页面签名、当前依赖编译和开发机实际调用三层核实。应用未改 FirstFramePresenter；现有 first-frame 仍只作为应用事件时间标记使用。
