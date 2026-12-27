# 素材工作台 UI 静态交互盘点

## 批量水印入口（2026-12-16 02:23 UTC+08）

`WatermarkPage` 支持拖入静态图片或目录，横竖槽可分别拖入透明 PNG。以下 AutomationId 共用 `Watermark` 前缀。

| 区域 | 标识后缀 | 交互 |
|---|---|---|
| 队列 | Stats、PickImages、PickFolder、Queue、Override_、Remove_、Clear | 按整行滚动，行内方向与移除按钮带独立行 ID，清空不删除原图 |
| 预览 | Preview、Zoom、Original、Drag、SourcePath、ExportPath | 滚轮放大后拖动照片平移，点击缩放比例复位。局部水印可独立拖动。当前图片和导出路径可选中复制 |
| 预设 | Preset、SavePreset、PresetName、RenamePreset、DeletePreset、Landscape、Portrait、ClearLandscape、ClearPortrait | 上传后可预览和导出，横竖两张配齐后点保存预设。同名更新当前预设，改名另存 |
| 布局 | Mode、Fit、Opacity、Direction、Anchor0 至 Anchor8、Scale、Margin、OffsetX、OffsetY、Reset | 两种全画幅适配，局部独立位置 |
| 导出 | OutputSettings、Destination、OutputFolder、Format、Quality、KeepMetadata、AutoOpen、Feedback、Progress、Start、Cancel、Open | 原格式或统一输出，JPG/TIFF 可选标准 EXIF/GPS，保存前可整批取消 |

默认导出到原图旁的 `水印` 文件夹，扫描时跳过 `水印` 与旧版 `已加水印` 文件夹。导出同名文件自动追加序号，页面显示实际成片路径。

侧栏 `NavWatermark`、顶栏 `TopNavWatermark` 在分离 LUT 后，批量水印和老板键均不带编号。`Ctrl+K` 可搜“批量水印”或 `watermark`。键盘直达按 `StudioPages.Order`：`Alt+1` 概览、`Alt+2` 收卡台、`Alt+3` 素材整理、`Alt+4` 时间线转换、`Alt+5` 分离 LUT、`Alt+6` 批量水印、`Alt+7` 老板键、`Alt+8` 设置、`Alt+9` 媒体解析、`Alt+0` 照片拼版、`Alt+-` 格式转换。

概览流程按钮 `HomeFlowWatermark` 和卡片 `HomeWatermarkTile` 均打开批量水印。卡片展示当前预设 `HomeWatermarkName` 和横竖水印状态 `HomeWatermarkStatus`，拖入图片或文件夹后把路径数组传给水印页。概览空白区域拖入单个目录仍打开素材整理。入口由 `StudioShellSelfTest` 校验静态接线，原有页面的复核日期和口径见下文。

## 复核记录

- 复核时间：2026-12-27（中国标准时间 UTC+08）。
- 范围：当前工作树十一页 XAML 及其页面代码中与动态自动化 ID、事件接线和运行时对话框创建有关的部分；主导航页序为概览、收卡台、素材整理、时间线转换、分离 LUT、批量水印、老板键、设置、媒体解析、照片拼版、格式转换。
- 十一页快捷键：`Alt+1`～`Alt+8` 保持原绑定，`Alt+9` 媒体解析，`Alt+0` 照片拼版，`Alt+-` 格式转换。帮助浮层文案为 `Alt + 1 ~ 9 / 0 / -`。
- 此处只记录静态声明和代码接线；没有启动 UI、构建、运行 Runner、截图或执行交互。Runner 状态不影响本次静态复核。
- 每页状态：**未实测**。所有 UIA Pattern、运行时 AutomationId/Name 树、控件可见/可用状态、定位唯一性和操作结果均未测；本文不表示任何验收通过。

## 计数口径

“交互端点”按当前页内一个可单独输入、选择、展开、触发或接收指针/拖放操作的固定 XAML 控件/输入表面计 1。计数包括固定 selector 父控件及其静态子选项、XAML 静态声明的 Flyout/Dialog 内部交互控件、默认折叠/隐藏的静态控件，以及直接绑定在页面元素上的拖放/指针输入表面。同一控件绑定多个事件仍计 1；后台代码后置订阅的固定控件事件也计入。

计数不含仅作容器的 Page/对话框节点、只读展示、进度条、布局/尺寸事件、DataTemplate/列表行运行时重复实例、代码临时创建的控件及系统 Picker 内部控件。纯静态 Border/StackPanel 等不因承载布局而单独计数；仅当其自身绑定可识别的输入事件时，作为独立输入表面计数。运行时创建的 Dialog/Flyout 子控件另列，不折算入固定页数。状态只描述静态定义；不代表运行时真实出现、可操作或支持任何 UIA Pattern。

| 页面 | 固定交互端点数 | 复核状态 |
|---|---:|---|
| 概览 | 11 | 静态复核；未实测 |
| 收卡台 | 19 | 静态复核；未实测 |
| 素材整理 | 24 | 静态复核；未实测 |
| 时间线转换 | 20 | 静态复核；未实测 |
| 分离 LUT | 35 | 静态复核；未实测 |
| 批量水印 | 37 | 静态复核；未实测 |
| 老板键 | 29 | 静态复核；未实测 |
| 设置 | 45 | 静态复核；未实测 |
| 媒体解析 | 31 | 静态复核；未实测 |
| 照片拼版 | 40 | 静态复核；未实测 |
| 格式转换 | 23 | 静态复核；未实测 |

## 逐页静态端点

### 1. 概览（11）

源码：`[LOCAL_PATH]

1. `Button`“01 插卡收卡”；AutomationId `HomeFlowIngest`；`Click=OnNavigate`。
2. `Button`“02 横竖分类”；AutomationId `HomeFlowSorter`；`Click=OnNavigate`。
3. `Button`“03 剪映转达芬奇”；AutomationId `HomeFlowTimeline`；`Click=OnNavigate`。
4. `Button`“04 分离 LUT 调色”；AutomationId `HomeFlowLut`；`Click=OnNavigate`。
5. `Button`“素材整理，拖入目录以设置目标”；AutomationId `HomeSorterTile`；`Click=OnNavigate`、`DragOver=OnFolderDragOver`、`Drop=OnFolderDrop`，同一节点计 1。
6. `Button`“收卡台，查看存储卡并前往收卡”；AutomationId `HomeIngestTile`；`Click=OnNavigate`。
7. `Button`“分离 LUT，打开颜色与光影处理”；AutomationId `HomeLutTile`；`Click=OnNavigate`。
8. `Button`“最近草稿入口，打开当前显示草稿的转换页”；AutomationId `HomeDraftTile`；`Click=OnRecentDraft`。
9. `Button`“老板键，查看热键与绑定窗口状态”；AutomationId `HomeBossKeyTile`；`Click=OnNavigate`。
10. `Button`“批量水印”，AutomationId `HomeFlowWatermark`，`Click=OnNavigate`。
11. `Button`“批量水印”，AutomationId `HomeWatermarkTile`，`Click=OnNavigate`、`DragOver=OnFolderDragOver`、`Drop=OnWatermarkDrop`。

静态非交互 AutomationId：Page `HomePage`；只读文本 `HomeCardName`、`HomeDraftName`、`HomeDraftDetail`。`HomePage.xaml.cs` 另运行时插入最近草稿封面 Image，未给其 AutomationId；不计固定交互端点。

### 2. 收卡台（19）

源码：`[LOCAL_PATH]

1. `StackPanel` 页面拖放区；未显式 ID；`DragOver=OnPageDragOver`、`Drop=OnPageDrop`。
2. `Button`“从应用数据目录读取上次收卡结果”；AutomationId `IngestLoadManifestButton`；`Click=OnLoadManifest`。
3. `Button`“继续本轮后缀整理”；AutomationId `IngestContinueVerificationButton`；`Click=OnContinueVerification`。
4. `Button`“刷新可移动盘列表”；AutomationId `IngestRefreshButton`；`Click=OnRefreshDrives`。
5. `ListView`“选择要收卡的可移动盘”；AutomationId `IngestDriveSelector`；`SelectionChanged=OnDriveChanged`。
6. `Button`“恢复按当天日期自动计算收卡目的地”；AutomationId `IngestResetDestinationButton`；`Click=OnResetDestination`。
7. `Button`“为本次收卡选择自定义目的地文件夹”；AutomationId `IngestPickDestinationButton`；`Click=OnPickDestination`。
8. `TextBox`“项目后缀，实时更新最终目的地”；AutomationId `IngestProjectSuffixBox`；`TextChanged=OnProjectSuffixChanged`、`LostFocus=OnProjectSuffixLostFocus`。
9. `ToggleSwitch`“拷贝并整理，仅整理本轮拷入文件”；AutomationId `IngestCopyAndSortToggle`；`Toggled=OnIngestOptionChanged`。
10. `ToggleButton`“更多收卡选项”；AutomationId `IngestMoreOptions`；`Checked/Unchecked=OnMoreOptionsChanged`。
11. `ToggleSwitch`“拷贝 XML 元数据”；AutomationId `IngestCopyXmlBox`；`Toggled=OnIngestOptionChanged`。
12. `ToggleSwitch`“拷贝完成后打开输出目录”；AutomationId `IngestOpenAfterBox`；`Toggled=OnOpenAfterChanged`。
13. `Button`“开始拷入本轮文件；拷完按选项按后缀整理”；AutomationId `IngestStartButton`；`Click=OnStart`。该动作会开始收卡；列项不代表允许或已执行。
14. `Button`“停止当前拷贝或后台任务，保留已拷入文件与应用内记录”；AutomationId `IngestCancelButton`；`Click=OnCancel`。
15. `Expander` Header“收卡详情”；未显式 ID；静态 XAML 的展开/折叠端点。
16. `ComboBox` Header“实际目的地”；AutomationId `IngestResultDirectorySelector`；`SelectionChanged=OnResultDirectoryChanged`。
17. `Button`“打开文件夹”；AutomationId `IngestOpenFolderButton`；`Click=OnOpenFolder`。
18. `Button`“去素材整理 →”；AutomationId `IngestGoSorterButton`；`Click=OnGoSorter`。
19. 可关闭 `InfoBar` `PageFeedback`；无显式 AutomationId；页面内唯一 `InfoBar`，按 ControlType 与页面上下文定位。

静态非交互 AutomationId：`IngestLiveRows` 使用 `SelectionMode=None`，行内只有只读文本，因此不计为交互端点；详情列表 `IngestResultsList` 的 DataTemplate 含动态“重拷”按钮，不是本页固定端点，见“动态模板”。

静态非交互 AutomationId：Page `IngestPage`；进度 `IngestOperationProgress`、`IngestVerificationProgress`；列表 `IngestResultsList`。静态 ID 只说明源码声明，不表明页面运行时状态。

### 3. 素材整理（24）

源码：`[LOCAL_PATH]

1. 页面根 `Grid` 拖放区；未显式 ID；`DragOver=OnPageDragOver`、`DragLeave=OnPageDragLeave`、`Drop=OnPageDrop`。
2. `Button`“CSV 报告”；AutomationId `SorterOpenCsvReportButton`；`Click=OnOpenCsvReport`。
3. `Button`“运行日志”；AutomationId `SorterOpenRunLogButton`；`Click=OnOpenRunLog`。
4. `Button`“一键撤销”；AutomationId `SorterUndoButton`；`Click=OnUndo`。
5. `Button`“更换”（目标目录行）；AutomationId `SorterPickFolderButton`；`Click=OnPickFolder`。
6. `ComboBox`“分类方式”；AutomationId `SorterModeSelector`；`SelectionChanged=OnOptionSelectionChanged`。
7. `ComboBoxItem`“按后缀”；无独立 AutomationId；以父 selector `SorterModeSelector` + ControlType + 完整选项文本定位。
8. `ComboBoxItem`“按方向 · 快速”；无独立 AutomationId；以父 selector `SorterModeSelector` + ControlType + 完整选项文本定位。
9. `ComboBoxItem`“按方向 · 准确（ONNX）”；无独立 AutomationId；以父 selector `SorterModeSelector` + ControlType + 完整选项文本定位。
10. `ComboBox`“分组方式”；AutomationId `SorterGroupSelector`；`SelectionChanged=OnOptionSelectionChanged`。
11. `ComboBoxItem`“自动识别日期文件夹”；无独立 AutomationId；以父 selector `SorterGroupSelector` + ControlType + 完整选项文本定位。
12. `ComboBoxItem`“整个选中目录一组”；无独立 AutomationId；以父 selector `SorterGroupSelector` + ControlType + 完整选项文本定位。
13. `ComboBoxItem`“按日期分组”；无独立 AutomationId；以父 selector `SorterGroupSelector` + ControlType + 完整选项文本定位。
14. `ToggleButton`“高级设置”；AutomationId `SorterAdvancedExpander`；`Click=OnAdvancedToggle`。
15. `NumberBox`“方向识别并发数”；AutomationId `SorterWorkersInput`；`ValueChanged=OnWorkersChanged`。
16. `ToggleSwitch`“完成后打开输出目录”；AutomationId `SorterOpenOutputCheck`；`Toggled=OnOpenOutputChanged`。
17. `Button`“事前扫描”；AutomationId `SorterScanButton`；`Click=OnScan`。
18. `Button`“开始整理”；AutomationId `SorterStartButton`；`Click=OnStart`。该动作会整理素材；列项不代表允许或已执行。
19. `Button`“取消任务”；AutomationId `SorterCancelButton`；`Click=OnCancel`。
20. `RadioButtons` selector；AutomationId `SorterViewModeSelector`；`SelectionChanged=OnViewModeChanged`。
21. 子 `RadioButton`“全部”；无独立 AutomationId；以父 selector `SorterViewModeSelector` + ControlType + Name/Content 定位。
22. 子 `RadioButton`“按文件夹”；无独立 AutomationId；以父 selector `SorterViewModeSelector` + ControlType + Name/Content 定位。
23. `CategoryBlocksCanvas` `VisualizationHost`；未显式 AutomationId；`Tapped=OnVisualizationTapped`、`PointerEntered=OnVisualizationPointerEntered`、`PointerExited=OnVisualizationPointerExited`。
24. `Expander` Header“服务日志与最近清单”；AutomationId `SorterDetailsExpander`。

静态非交互 AutomationId：Page `SorterPage`；只读提示 `SorterMoveHint`、`SorterVisualizationHostText`；结果列表 `SorterScanGroups`；进度 `SorterOperationProgress`。`OpenCsvReportButton2`、`OpenRunLogButton2` 不存在于当前 `SorterPage.xaml`，不列入清单。运行时撤销确认对话框另列。

### 4. 时间线转换（20）

源码：`[LOCAL_PATH]

1. `Grid` `PageRoot` 页面拖放区；未显式 ID；`DragOver=OnPageDragOver`、`Drop=OnPageDrop`。
2. `Button`“发现草稿”；AutomationId `TimelineScanButton`；`Click=OnScan`。
3. `Button`“选择草稿目录”；AutomationId `TimelinePickRootButton`；`Click=OnPickRoot`。
4. `TextBox`“搜索真实草稿”；AutomationId `TimelineDraftSearch`；`TextChanged=OnDraftSearch`。
5. `ListView`“剪映草稿列表”；AutomationId `TimelineDraftList`；`SelectionChanged=OnDraftSelectionChanged`。
6. `RadioButtons`“时间码模式”；AutomationId `TimelineTimecodeBox`；构造时由代码后置订阅 `SelectionChanged=OnTimecodeChanged`。
7. 子 `RadioButton`“59.94 DF 丢帧”；AutomationId `TimelineDfSegment`；父 selector 的静态选项。
8. 子 `RadioButton`“NDF 补偿”；AutomationId `TimelineNdfSegment`；父 selector 的静态选项。
9. `CanvasControl`“Win2D 时间线轨道，拖动预览位置”；AutomationId `TimelineBoard`；`PointerPressed/Moved/Released/Canceled/CaptureLost` 连接轨道拖动处理。
10. 完成卡片内 `Button`“打开 XML 输出目录”；AutomationId `TimelineDoneOpenOutputButton`；`Click=OnOpenOutput`。
11. 完成卡片内 `Button`“复制 XML 路径”；AutomationId `TimelineCopyOutputButton`；`Click=OnCopyOutput`。
12. `Button`“输出目录与日志设置（默认草稿内 resolve_output）”；AutomationId `TimelineAdvancedToggle`；`Click=OnToggleAdvanced`。
13. `TextBox` Header“草稿来源”；AutomationId `TimelineRootPathBox`；可编辑输入；XAML 未声明控件事件处理器。
14. `TextBox` Placeholder“留空使用草稿 resolve_output 目录”；AutomationId `TimelineOutputPathBox`；`TextChanged=OnOutputPathChanged`。
15. `Button`“浏览”（输出目录行）；AutomationId `TimelinePickOutputButton`；`Click=OnPickOutput`。
16. `ToggleSwitch`“完成后自动打开输出目录”；AutomationId `TimelineOpenAfterBox`；代码后置订阅 `Toggled=OnOpenAfterToggled`。
17. `Button`“查看诊断日志”；AutomationId `TimelineDetailsToggle`；`Click=OnToggleDetails`。
18. `Button`“打开输出目录”；AutomationId `TimelineOpenOutputButton`；`Click=OnOpenOutput`。
19. `Button`“取消转换”；AutomationId `TimelineCancelButton`；`Click=OnCancel`。
20. `Button`“转换所选时间线”；AutomationId `TimelineConvertButton`；`Click=OnConvert`。

静态非交互 AutomationId：Page `TimelinePage`；草稿展示 `TimelineDraftTitle`、`TimelineDraftTag`；元数据 `TimelineDurationText`、`TimelineFpsText`、`TimelineResolutionText`、`TimelineClipsText`、`TimelineFlagsText`；状态/路径展示 `TimelineOutputPreviewText`、`TimelineStatusText`；进度 `TimelineOperationProgress`。`DraftList` 的行是动态模板，另列。

### 5. 分离 LUT（35）

源码：`[LOCAL_PATH]

1. `Grid` `PageRoot` 页面拖放区；未显式 ID；`DragOver=OnPageDragOver`、`DragLeave=OnPageDragLeave`、`Drop=OnPageDrop`。
2. `Button`“处理日志”；AutomationId `LutDetailsButton`；静态 XAML 附着 Flyout，未声明 Click 处理器。
3. `Button`“工具设置”；AutomationId `LutGoSettingsButton`；`Click=OnGoSettings`。
4. `Button`“选择图片 / 视频”；AutomationId `LutPickImageButton`；`Click=OnPickImage`。
5. 预览区外层 `Border` 拖放表面；未显式 ID；`DragOver=OnViewportDragOver`、`DragLeave=OnPageDragLeave`、`Drop=OnPageDrop`。
6. `ToggleButton`“分屏对比”；AutomationId `LutWipeButton`；`Click=OnComparisonMode`。
7. `ToggleButton`“纯效果”；AutomationId `LutResultButton`；`Click=OnComparisonMode`。
8. `ToggleButton`“原图”；AutomationId `LutCompareButton`；Name“原图与当前效果切换”；`Click=OnComparisonMode`。
9. `Grid` `Viewport`；未显式 AutomationId；`PointerPressed/Moved/Released/Canceled/CaptureLost` 与 `DoubleTapped` 接线。
10. `Button`“向后步进”；AutomationId `LutPreviousFrameButton`；`Click=OnPreviousFrame`。
11. `Button`“播放参考视频”；AutomationId `LutPlayPauseButton`；`Click=OnPlayPause`；Name 会由代码后置更新。
12. `Slider`“视频进度，毫秒”；AutomationId `LutPositionSlider`；`ValueChanged=OnPositionChanged`、`PointerWheelChanged=OnVideoWheel`。
13. `Button`“向前步进”；AutomationId `LutNextFrameButton`；`Click=OnNextFrame`。
14. `Button`“刷新预览”；AutomationId `LutRefreshButton`；`Click=OnRefresh`。
15. `Border` `LutDropZone`；未显式 AutomationId；`DragOver=OnLutDragOver`、`DragLeave=OnPageDragLeave`、`Drop=OnLutDrop`。
16. `Button`“选择 LUT”；AutomationId `LutPickLutButton`；`Click=OnPickLut`。
17. `ToggleButton`“只保留颜色”；AutomationId `LutColorModeButton`；`Click=OnModeChanged`。
18. `ToggleButton`“只保留光影”；AutomationId `LutLightModeButton`；`Click=OnModeChanged`。
19. `ToggleButton`“原 LUT 效果”；AutomationId `LutOriginalModeButton`；`Click=OnModeChanged`。
20. `ToggleButton`“颜色＋光影重组”；AutomationId `LutRebuildModeButton`；`Click=OnModeChanged`。
21. `TextBlock` `ColorValueText`；AutomationId `LutColorValueText`；指针按下/移动/释放、滚轮和双击处理器。
22. `TextBox` `ColorEditor`；AutomationId `LutColorEditor`；`KeyDown=OnEditorKeyDown`、`LostFocus=OnEditorLostFocus`。
23. `Slider` `ColorSlider`；AutomationId `LutColorSlider`；值变更、滚轮和双击处理器。
24. `TextBlock` `LightValueText`；AutomationId `LutLightValueText`；指针按下/移动/释放、滚轮和双击处理器。
25. `TextBox` `LightEditor`；AutomationId `LutLightEditor`；`KeyDown=OnEditorKeyDown`、`LostFocus=OnEditorLostFocus`。
26. `Slider` `LightSlider`；AutomationId `LutLightSlider`；值变更、滚轮和双击处理器。
27. `TextBlock` `ProtectValueText`；AutomationId `LutProtectValueText`；指针按下/移动/释放、滚轮和双击处理器。
28. `TextBox` `ProtectEditor`；AutomationId `LutProtectEditor`；`KeyDown=OnEditorKeyDown`、`LostFocus=OnEditorLostFocus`。
29. `Slider` `ProtectSlider`；AutomationId `LutProtectSlider`；值变更、滚轮和双击处理器。
30. `ToggleSwitch`“启用 S-Log 保守模式”；AutomationId `LutSlogBox`；`Toggled=OnSlogChanged`。
31. `Button`“重置”；AutomationId `LutResetButton`；`Click=OnReset`。
32. `Button`“导出当前”；AutomationId `LutExportButton`；`Click=OnExport`。
33. `Button`“导出全部”；AutomationId `LutExportAllButton`；`Click=OnExportAll`。
34. `Button`“取消处理”；AutomationId `LutCancelButton`；Name“取消当前 LUT 处理操作，输出可能不完整”；`Click=OnCancel`。
35. 可关闭 `InfoBar` `PageFeedback`；无显式 AutomationId；页面内唯一 `InfoBar`，按 ControlType 与页面上下文定位。

静态非交互 AutomationId：Page `LutPage`；视频显示 `LutVideoPlayer`；LUT 路径文字 `LutPathText`；进度 `LutOperationProgress`。处理日志 Flyout 的静态内容是可选文本 `DetailsText`；未发现静态 Flyout 子按钮。

### 6. 批量水印（37）

源码：`winui/src/MediaTools.WinUI/Pages/WatermarkPage.xaml`

1. Page 拖放区；AutomationId `WatermarkPage`；`DragOver=OnDragOver`、`Drop=OnDrop`。
2. `Button`“清空队列”；AutomationId `WatermarkClear`；`Click=OnClear`。
3. `Button`“打开输出目录”；AutomationId `WatermarkOpen`；`Click=OnOpen`。
4. `ScrollViewer` 预览；AutomationId `WatermarkPreview`。
5. 水印拖动表面；AutomationId `WatermarkDrag`；指针与双击复位。
6. `Button`“选择图片”；AutomationId `WatermarkPickImages`；`Click=OnPickPhotos`。
7. `Button`“选择文件夹”；AutomationId `WatermarkPickFolder`；`Click=OnPickFolder`。
8. `Button` 缩放复位；AutomationId `WatermarkZoom`；`Click=OnResetZoom`。
9. `ToggleButton`“原图”；AutomationId `WatermarkOriginal`；`Click=OnOriginal`。
10. `ListView` 队列；AutomationId `WatermarkQueue`；`SelectionChanged=OnSelected`。
11. `ComboBox` 预设；AutomationId `WatermarkPreset`；`SelectionChanged=OnSwitchPreset`。
12. `Button`“保存预设”；AutomationId `WatermarkSavePreset`。
13. `Button` 重命名；AutomationId `WatermarkRenamePreset`。
14. `Button` 删除预设；AutomationId `WatermarkDeletePreset`。
15. 横版水印槽；AutomationId `WatermarkLandscape`。
16. 竖版水印槽；AutomationId `WatermarkPortrait`。
17. 清除横版；AutomationId `WatermarkClearLandscape`。
18. 清除竖版；AutomationId `WatermarkClearPortrait`。
19. `ComboBox` 叠放模式；AutomationId `WatermarkMode`。
20. `ComboBox` 适配方式；AutomationId `WatermarkFit`。
21. `ComboBox` 调节方向；AutomationId `WatermarkDirection`。
22. `Slider` 不透明度；AutomationId `WatermarkOpacity`。
23. 锚点容器；AutomationId `WatermarkAnchor`（子锚点运行时生成，见动态模板口径）。
24. `Slider` 相对图宽；AutomationId `WatermarkScale`。
25. `Slider` 边距；AutomationId `WatermarkMargin`。
26. `NumberBox` 水平偏移；AutomationId `WatermarkOffsetX`。
27. `NumberBox` 垂直偏移；AutomationId `WatermarkOffsetY`。
28. `Button`“重置”；AutomationId `WatermarkReset`。
29. `Expander`“输出设置”；AutomationId `WatermarkOutputSettings`。
30. `ComboBox` 输出位置；AutomationId `WatermarkDestination`。
31. `Button` 自定义文件夹；AutomationId `WatermarkOutputFolder`。
32. `ComboBox` 输出格式；AutomationId `WatermarkFormat`。
33. `Slider` JPG 画质；AutomationId `WatermarkQuality`。
34. `CheckBox` 保留元数据；AutomationId `WatermarkKeepMetadata`。
35. `CheckBox` 完成后打开；AutomationId `WatermarkAutoOpen`。
36. `Button`“开始加水印”；AutomationId `WatermarkStart`。
37. `Button`“取消”；AutomationId `WatermarkCancel`。

静态非交互 AutomationId：`WatermarkStats`、`WatermarkSourcePath`、`WatermarkExportPath`、`WatermarkFeedback`、`WatermarkProgress`。队列行内方向与移除按钮为动态模板。

### 7. 老板键（29）

源码：`[LOCAL_PATH]

1. Page 键盘输入表面；AutomationId `BossKeyPage`；`PreviewKeyDown=OnPreviewKeyDown`、`PreviewKeyUp=OnPreviewKeyUp`。
2. `Button`“停止并恢复”；AutomationId `BossKeyStopButton`；`Click=OnStop`。
3. `Button`“恢复本次隐藏”；AutomationId `RestoreButton`；`Click=OnRestore`。
4. `Button`“启动守护（需授权）”；AutomationId `StartButton`；`Click=OnStart`。
5. `Button`“守护状态与热键详情”；AutomationId `BossKeyHeaderStatusPill`；`Click=OnStatusDetailsTapped`，打开静态状态 Flyout。
6. 状态 Flyout 内 `Button`“录制新热键”；AutomationId `BossKeyRecordButton`；`Click=OnRecord`。
7. 状态 Flyout 内 `Button`“应用热键”；AutomationId `BossKeyApplyButton`；`Click=OnApply`。
8. `ComboBox`“待重新绑定的旧版窗口”；AutomationId `BossKeyPendingWindows`；选项由代码设置为数据源，属动态选项。
9. `Button`“为选中项重新绑定窗口”；AutomationId `BossKeyRebindLegacyButton`；`Click=OnRebindLegacy`。
10. `Border` `KeyStage`；未显式 AutomationId；`Tapped=OnKeyStageTapped`。
11. `Button`“应用热键”（候选动作）；AutomationId `BossKeyApplyCandidateButton`；`Click=OnApply`。
12. `Button`“放弃”（候选动作）；AutomationId `BossKeyDiscardCandidateButton`；`Click=OnDiscardCandidate`。
13. `ToggleSwitch`“按进程名记住绑定（重启软件仍自动识别）”；AutomationId `BossKeyMatchProcessSwitch`；`Toggled=OnProtectionChanged`。
14. `Button`“多选窗口”；AutomationId `BossKeyChooseWindowButton`；`Click=OnChooseWindow`。
15. `Button`“3秒追加前台”；AutomationId `BossKeyBindForegroundButton`；`Click=OnBindForeground`。
16. `Button`“隐藏全部”；AutomationId `ToggleButton`；`Click=OnToggle`。
17. `TextBox` Placeholder“场景名称”；AutomationId `BossKeyPresetNameBox`；静态 XAML 输入端点，未声明输入事件处理器。
18. `Button`“保存为新场景”；AutomationId `BossKeySavePresetButton`；`Click=OnSavePreset`。
19. `Button`“重命名所选场景”；AutomationId `BossKeyRenamePresetButton`；`Click=OnRenamePreset`。
20. `Button`“删除所选场景”；AutomationId `BossKeyDeletePresetButton`；`Click=OnDeletePreset`。
21. `ToggleSwitch`“隐藏时暂停媒体声音”；AutomationId `BossKeyPauseAudioSwitch`；`Toggled=OnProtectionChanged`。
22. `ToggleSwitch`“退出时自动恢复所有隐藏窗口”；AutomationId `BossKeyRestoreOnExitSwitch`；`Toggled=OnProtectionChanged`。
23. `ToggleSwitch`“隐藏时同时隐藏本程序窗口”；AutomationId `BossKeyHideSelfSwitch`；`Toggled=OnProtectionChanged`。
24. `ToggleSwitch`“隐藏其他程序的托盘图标”；AutomationId `BossKeyHideTraySwitch`；`Toggled=OnProtectionChanged`。
25. 静态 `WindowPickerDialog` 内 `TextBox`“搜索窗口，点击勾选可多选…”；AutomationId `BossKeyWindowSearchBox`；`TextChanged=OnWindowSearchChanged`。
26. 静态 `WindowPickerDialog` 内 `ListView`“多选目标窗口”；AutomationId `BossKeyWindowPickerList`；`SelectionChanged=OnWindowPickerSelectionChanged`；候选行动态生成。
27. 静态 `WindowPickerDialog` 内 `Button`“清空”；无显式 ID；`Click=OnClearWindowSelection`；以对话框 `BossKeyWindowPickerDialog` 下唯一 `Button`“清空”定位。
28. 静态 `WindowPickerDialog` 内 `Button`“完成”；无显式 ID；`Click=OnWindowPickerCompleted`；以对话框 `BossKeyWindowPickerDialog` 下唯一 `Button`“完成”定位。
29. 可关闭 `InfoBar` `ActionInfo`；无显式 AutomationId；页面内唯一 `InfoBar`，按 ControlType 与页面上下文定位。

静态非交互/容器 AutomationId：对话框容器 `BossKeyWindowPickerDialog`；列表容器 `BossKeyBoundWindowsList`（其逐行“移除窗口”模板按钮另列为动态模板，不将容器本身计作交互端点）。动态 `DataTemplate` 的场景按钮、已绑定窗口行及其移除按钮、键帽按钮、录制取消按钮、窗口候选行均不计入固定数，详见“动态模板”。页面对话框虽然在 XAML 静态声明，但何时打开、运行时是否启用尚未测；代码路径可能创建的重新绑定对话框另列。

### 8. 设置（45）

源码：`[LOCAL_PATH]

1. `RadioButtons`“主题”；AutomationId `SettingsThemeSelector`；`SelectionChanged=OnThemeChanged`。
2. 子 `RadioButton`“系统”；AutomationId `SettingsThemeSystem`。
3. 子 `RadioButton`“浅色”；AutomationId `SettingsThemeLight`。
4. 子 `RadioButton`“深色”；AutomationId `SettingsThemeDark`。
5. `ToggleSwitch`“跟随 Windows 系统强调色”；AutomationId `SettingsAccentFollowToggle`；`Toggled=OnAccentFollowToggled`。
6. `Button`“Windows 蓝色 #0078D4”；AutomationId `SettingsAccentBlueButton`；`Click=OnAccentPresetClick`。
7. `Button`“青色 #0F7B6C”；AutomationId `SettingsAccentTealButton`；`Click=OnAccentPresetClick`。
8. `Button`“信号橙 #FF6B35”；AutomationId `SettingsAccentOrangeButton`；`Click=OnAccentPresetClick`。
9. `Button`“紫罗兰 #8B5CF6”；AutomationId `SettingsAccentVioletButton`；`Click=OnAccentPresetClick`。
10. `Button`“绯红 #E11D48”；AutomationId `SettingsAccentRoseButton`；`Click=OnAccentPresetClick`。
11. `Button`“明黄 #EAB308”；AutomationId `SettingsAccentYellowButton`；`Click=OnAccentPresetClick`。
12. `TextBox`“强调色 HEX 颜色”；AutomationId `SettingsAccentHexBox`；`TextChanged=OnAccentHexChanged`、`KeyDown=OnAccentHexKeyDown`、`LostFocus=OnAccentHexLostFocus`。
13. `Button`“打开颜色选择器”；AutomationId `SettingsAccentColorPickerButton`；静态 XAML 附着 Flyout。
14. Flyout 内 `ColorPicker`；AutomationId `SettingsAccentColorPicker`；`ColorChanged=OnAccentColorPickerChanged`。
15. `ToggleSwitch`“开机自启”；AutomationId `SettingsStartWithWindowsToggle`；`Toggled=OnStartWithWindowsToggled`。
16. `ToggleSwitch`“启动后最小化到托盘”；AutomationId `SettingsStartMinimizedToggle`；`Toggled=OnStartMinimizedToggled`。
17. `ToggleSwitch`“关闭窗口时退到托盘”；AutomationId `SettingsCloseToTrayToggle`；`Toggled=OnCloseToTrayToggled`。
18. `ToggleSwitch`“启用 GPU 硬件加速”；AutomationId `SettingsGpuAccelerationToggle`；`Toggled=OnGpuAccelerationToggled`。
19. `Button`“一键配置”；AutomationId `ConfigureTools`；`Click=OnConfigureTools`。
20. `Expander`“手动指定路径”；AutomationId `SettingsManualTools`。
21. `TextBox`“方向识别模型路径”；AutomationId `SettingsOnnxModelPathBox`；`KeyDown=OnOnnxModelPathKeyDown`、`LostFocus=OnOnnxModelPathLostFocus`。
22. `Button`“选择模型”；AutomationId `SettingsChooseModelButton`；`Click=OnChooseOnnxModel`。
23. `Button`“选择文件”（ffprobe 行）；AutomationId `SettingsChooseFfprobeButton`；`Click=OnChooseTool`。
24. `Button`“自动探测”（ffprobe 行）；AutomationId `SettingsResetFfprobeButton`；`Click=OnResetTool`。
25. `Button`“选择文件”（ffmpeg 行）；AutomationId `SettingsChooseFfmpegButton`；`Click=OnChooseTool`。
26. `Button`“自动探测”（ffmpeg 行）；AutomationId `SettingsResetFfmpegButton`；`Click=OnResetTool`。
27. `Button`“检查更新”；AutomationId `SettingsCheckUpdateButton`；`Click=OnCheckUpdate`。
28. `Button`“发布页”；AutomationId `SettingsOpenReleasesButton`；`Click=OnOpenReleases`。
29. 更新卡 `Button`“立即下载并更新”；AutomationId `SettingsDownloadUpdateButton`；`Click=OnDownloadUpdate`。
30. 更新卡 `Button`“重启并安装”；AutomationId `SettingsInstallUpdateButton`；`Click=OnInstallUpdate`。
31. 更新卡 `Button`“取消下载”；AutomationId `SettingsCancelUpdateButton`；`Click=OnCancelUpdate`。
32. 更新卡 `Button`“跳过此版本”；AutomationId `SettingsSkipUpdateButton`；`Click=OnSkipUpdate`。
33. 更新卡 `Button`“前往浏览器手动下载”；AutomationId `SettingsManualDownloadButton`；`Click=OnOpenReleases`。
34. `ToggleSwitch`“启动时自动检查更新”；AutomationId `SettingsAutoUpdateToggle`；`Toggled=OnAutoUpdateToggled`。
35. `ToggleButton`“正式版”；AutomationId `SettingsStableChannel`；Name“正式版更新通道”；`Click=OnUpdateChannelClick`。
36. `ToggleButton`“尝鲜版”；AutomationId `SettingsPrereleaseChannel`；Name“尝鲜版更新通道”；`Click=OnUpdateChannelClick`。
37. `Expander`“私仓访问令牌（仅 Private 仓库需要，公开仓库留空）”；AutomationId `SettingsTokenExpander`。
38. `PasswordBox`“新的 GitHub 访问令牌”；AutomationId `SettingsTokenPassword`；`LostFocus=OnTokenLostFocus`。
39. `Button`“…”（访问令牌操作）；无显式 ID；静态 XAML 附着 Flyout；以 `SettingsTokenExpander` 下唯一 Name“访问令牌操作”的 `Button` 定位。
40. Token Flyout 内 `Button`“保存令牌”；AutomationId `SettingsSaveTokenButton`；`Click=OnSaveToken`。
41. Token Flyout 内 `Button`“重设”；AutomationId `SettingsResetTokenButton`；`Click=OnResetToken`。
42. Token Flyout 内 `Button`“清除”；AutomationId `SettingsClearTokenButton`；`Click=OnClearToken`。
43. `Button`“打开设置文件”；AutomationId `SettingsOpenSettingsFileButton`；`Click=OnOpenSettingsFile`。
44. `Button`“打开日志文件夹”；AutomationId `SettingsOpenLogsButton`；`Click=OnOpenLogsFolder`。
45. 可关闭 `InfoBar` `SettingsFeedback`；无显式 AutomationId；页面内唯一 `InfoBar`，按 ControlType 与页面上下文定位。

静态非交互 AutomationId：Page `SettingsPage`；更新进度 `SettingsUpdateProgress`。Token Flyout 内状态文本 `TokenStatus` 只读。页面运行时可能禁用或折叠某些静态控件；本次只按源码声明计数，未观察运行状态。

### 9. 媒体解析（31）

源码：`winui/src/MediaTools.WinUI/Pages/AssetParserPage.xaml`

1. `Button`“账号管理”；AutomationId `AssetParserOpenSettings`；`Click=OnManageParserAccount`。
2. `TextBox` 链接输入；AutomationId `AssetParserLinksInput`。
3. `Button`“粘贴”；AutomationId `AssetParserPaste`；`Click=OnPasteClick`。
4. `Button`“解析链接”；AutomationId `AssetParserParse`；`Click=OnParseClick`。
5. `Button`“停止”；AutomationId `AssetParserStopParse`；`Click=OnStopParse`。
6. `Button`“清空”；AutomationId `AssetParserClear`；`Click=OnClearInput`。
7. 解析源 `parse-video`；AutomationId `ParserSourceParseVideo`。
8. 解析源 `flyparse`；AutomationId `ParserSourceFlyparse`。
9. 下载模式手动；AutomationId `ParserModeManual`。
10. 下载模式自动；AutomationId `ParserModeAuto`。
11. 自动下载音频；AutomationId `ParserAutoAudio`。
12. 自动下载视频；AutomationId `ParserAutoVideo`。
13. 自动下载图片；AutomationId `ParserAutoImage`。
14. 自动下载文案；AutomationId `ParserAutoText`。
15. `Button`“更改”下载目录；AutomationId `AssetParserChooseDirectory`。
16. `CheckBox`“下载完成后打开”；`Click=OnOpenFolderSettingChanged`。
17. 错误 `InfoBar`；AutomationId `AssetParserErrorBar`。
18. 账号 `InfoBar`；AutomationId `AssetParserAccountBar`。
19. `Button`“新解析”；AutomationId `AssetParserNewParse`。
20. `Button`“下载已选”；AutomationId `AssetParserDownloadSelected`。
21. 筛选“全部”；AutomationId `ParserFilterAll`。
22. 筛选“图片”；AutomationId `ParserFilterImages`。
23. 筛选“视频”；AutomationId `ParserFilterVideos`。
24. 筛选“音频”；AutomationId `ParserFilterAudio`。
25. `Button`“全选”；AutomationId `ParserSelectAll`。
26. `Button`“清空选择”；AutomationId `ParserClearSelection`。
27. `Button`“只选视频”；AutomationId `ParserSelectVideos`。
28. `Button`“只选图片”；AutomationId `ParserSelectImages`。
29. `Button`“复制文案”；`Click=OnCopyText`。
30. `Button`“保存文案”；`Click=OnSaveText`。
31. `Button`“刷新历史”；AutomationId `AssetParserInlineRefreshHistory`。

静态非交互：Page `AssetParserPage`；只读下载目录 `AssetParserDownloadDirectory`；平台提示 `ParserSupportedPlatforms`。结果卡与历史卡内按钮为动态模板。

### 10. 照片拼版（40）

源码：`winui/src/MediaTools.WinUI/Pages/PhotoLayoutPage.xaml`

1. `RadioButton` 横向拼接；AutomationId `PhotoLayoutHorizontal`。
2. `RadioButton` 纵向拼接；AutomationId `PhotoLayoutVertical`。
3. `RadioButton` 网格；AutomationId `PhotoLayoutGrid`。
4. `RadioButton` 等高行；AutomationId `PhotoLayoutJustified`。
5. `Button`“导入照片”；AutomationId `PhotoLayoutPickPhotos`。
6. `Button`“导入文件夹”；AutomationId `PhotoLayoutPickFolder`。
7. `Button`“适应窗口”；AutomationId `PhotoLayoutFit`。
8. `Button`“撤销”；AutomationId `PhotoLayoutUndo`。
9. `Button`“重做”；AutomationId `PhotoLayoutRedo`。
10. `Button`“清空画布”；AutomationId `PhotoLayoutClear`。
11. 画布指针表面；AutomationId `PhotoLayoutCanvas`。
12. `Button` 缩小；AutomationId `PhotoLayoutZoomOut`。
13. `Button` 放大；AutomationId `PhotoLayoutZoomIn`。
14. 横图组；AutomationId `PhotoLayoutLandscape`。
15. 竖图组；AutomationId `PhotoLayoutPortrait`。
16. 复制导入路径；AutomationId `PhotoLayoutCopyImportPath`。
17. 复制导出路径；AutomationId `PhotoLayoutCopyOutputPath`。
18. 更改输出目录；AutomationId `PhotoLayoutOutputFolder`。
19. `CheckBox` 完成后打开；AutomationId `PhotoLayoutOpenFolder`。
20. `NumberBox` 行；AutomationId `PhotoLayoutRows`。
21. `NumberBox` 列；AutomationId `PhotoLayoutColumns`。
22. `Button`“自动”；AutomationId `PhotoLayoutAutoGrid`。
23. `NumberBox` 间距；AutomationId `PhotoLayoutGap`。
24. `NumberBox` 宽度；AutomationId `PhotoLayoutWidth`。
25. `Button` 背景颜色；AutomationId `PhotoLayoutBackgroundColor`。
26. `ComboBox` 格式；AutomationId `PhotoLayoutFormat`。
27. `NumberBox` 单张上限；AutomationId `PhotoLayoutMaxMegabytes`。
28. `NumberBox` PPI；AutomationId `PhotoLayoutPpi`。
29. `CheckBox` 透明背景；AutomationId `PhotoLayoutTransparentBackground`。
30. 水印预设；AutomationId `PhotoLayoutWatermarkSource`。
31. 导入水印；AutomationId `PhotoLayoutImportWatermark`。
32. 水印预览拖动分割线。
33. 顶部水印；AutomationId `PhotoLayoutWatermarkTop`。
34. 底部水印；AutomationId `PhotoLayoutWatermarkBottom`。
35. 水印大小；AutomationId `PhotoLayoutWatermarkWidth`。
36. 顶部水平位置滑条。
37. 顶部垂直位置滑条。
38. 底部水平位置滑条。
39. 底部垂直位置滑条。
40. `Button` 导出；AutomationId `PhotoLayoutExport`。

### 11. 格式转换（23）

源码：`winui/src/MediaTools.WinUI/Pages/FormatConvertPage.xaml`

1. Page 拖放区；AutomationId `FormatConvertPage`；`Drop=OnPageDrop`。
2. 拖放卡片；AutomationId `FormatConvertDropZone`；`Tapped=OnDropZoneTapped`。
3. ffmpeg 缺失提示按钮；AutomationId `FormatConvertFfmpegMissing`。
4. `Button` 选择文件；AutomationId `FormatConvertPickFiles`。
5. `Button` 选择文件夹；AutomationId `FormatConvertPickFolder`。
6. 筛选全部；AutomationId `FormatFilterAll`。
7. 筛选音频；AutomationId `FormatFilterAudio`。
8. 筛选视频；AutomationId `FormatFilterVideo`。
9. 筛选图片；AutomationId `FormatFilterImage`。
10. 筛选加密音乐；AutomationId `FormatFilterEncrypted`。
11. 预设全部无损；AutomationId `FormatPresetAllLossless`。
12. 预设提取 MP3；AutomationId `FormatPresetExtractMp3`。
13. 预设提取 FLAC；AutomationId `FormatPresetExtractFlac`。
14. 预设视频 MP4；AutomationId `FormatPresetVideoMp4`。
15. 预设图片 PNG；AutomationId `FormatPresetImagePng`。
16. 选择输出目录；AutomationId `FormatConvertChooseOutputDir`。
17. 恢复默认输出目录；AutomationId `FormatConvertResetOutputDir`。
18. 打开输出目录；AutomationId `FormatConvertOpenOutputDir`。
19. `CheckBox` 完成后打开；AutomationId `FormatConvertOpenAfter`。
20. 清空队列；AutomationId `FormatConvertClearQueue`。
21. 全部取消；AutomationId `FormatConvertCancelAll`。
22. 开始转换；AutomationId `FormatConvertStart`。
23. 清空历史；AutomationId `FormatConvertClearHistory`。

队列行与历史行内按钮为动态模板，不计固定数。

## 动态模板与运行时生成项（不计入固定页数）

- 收卡台：`DriveSelector` 的存储卡行由代码加载；`IngestDrive_…` 由 `StudioAutomationIds.Hook` 按行数据生成。结果目录 ComboBoxItem 由 `ForPath` 生成 `IngestResultDirectory_…`。失败项 DataTemplate 中的“重拷”按钮使用数据绑定 ID（`IngestRetry_…`），动作连接 `OnRetry`；每行实例数量取决于数据。
- 素材整理：扫描分组行由 `StudioAutomationIds.Hook` 生成 `SorterGroup_…` ID。报告卡旧占位名 `OpenCsvReportButton2`、`OpenRunLogButton2` 不在当前 XAML 中；本清单不保留旧行。
- 时间线转换：草稿行由 `StudioAutomationIds.Hook` 生成 `TimelineDraft_…` ID；ID 源键是草稿 JsonPath。草稿行数量和实际 Name 由运行数据决定。
- 老板键：`BossKeyPresetTemplate` 的场景 ToggleButton 使用数据绑定 AutomationId/Name，ID 前缀 `BossPreset_`；已绑定窗口列表的行容器使用 `BossBinding_`，行内“移除窗口”按钮使用数据绑定 ID；WindowPicker 候选行前缀 `BossCandidate_`，以进程 ID、进程启动 ticks 和 HWND 识别窗口实例。热键键帽按钮在渲染时创建，ID 为 `HotkeyCapButton_<key>`；录制时创建的取消按钮 ID 为 `CancelRecording`。这些行/按钮运行时数量与状态不预设。
- 设置：更新卡五个按钮是 XAML 静态定义，已计入固定数；显示/启用取决于更新状态。工具配置对话框内的 CheckBox 与按钮由代码运行时创建，不在页面固定数内。
- 上述 `…` 表示动态值，不是可直接定位的字面 AutomationId。本节只记录静态代码中的 ID 生成方式，不声称运行时元素已出现或可被唯一定位。

## Flyout、静态 Dialog 与代码创建 Dialog

### XAML 中静态声明的 Flyout / Dialog

- LUT“处理日志”按钮 `LutDetailsButton` 附有静态 Flyout，内容为滚动区与日志文本 `DetailsText`；本次不推断 Flyout 内部 UIA 树。
- 老板键 `BossKeyHeaderStatusPill` 的状态 Flyout 静态含状态/候选文本、`BossKeyRecordButton` 与 `BossKeyApplyButton`；两个按钮分别独立计入老板键固定端点小计。
- 老板键 `BossKeyWindowPickerDialog` 是 XAML 静态 `ContentDialog`，AutomationId 如此；其搜索框、列表、“清空”、“完成”静态子项独立计入老板键固定端点小计。它的实际显示条件、候选内容和隔离状态未测。
- 设置颜色选择器 Flyout 静态含 `SettingsAccentColorPicker`；颜色变更事件接线可见，但运行时展开和结果未测。
- 设置令牌操作 Flyout 静态含状态文本、保存/重设/清除三个按钮；三个按钮分别独立计入设置页固定端点小计。没有读取或输入任何令牌。

### 代码运行时创建的 Dialog / Picker

- 素材整理：`OnUndo` 创建 `ContentDialog`，标题“撤销这一批整理？”，按钮“确认撤销”“保留整理结果”。静态 XAML 中只有入口 `SorterUndoButton`；Dialog 和按钮不计固定数。
- 老板键：旧版窗口重新绑定路径创建标题“选择要重新绑定的窗口”的 `ContentDialog`，含动态候选 `ListView` 与“绑定/取消”按钮。静态入口为 `BossKeyRebindLegacyButton`；运行时对话框未测。
- 设置：`OnConfigureTools` 创建“一键配置”对话框，含说明、视频工具与方向模型 CheckBox，以及“选择本地目录”“下载缺失项”“取消”动作；选择本地目录后另开系统 FolderPicker。对话框子项运行时创建，不计固定数；未打开、未下载、未选择目录。
- 设置：开机自启迁移待处理时可能创建“接管旧版开机启动？”确认对话框，按钮为“接管/取消”。条件、显示和操作均未测。
- 收卡、整理根目录、草稿根/输出目录、LUT/参考素材、模型/ffmpeg/ffprobe 等系统 FolderPicker/FilePicker/FileSavePicker 不是十一页静态 XAML 的子树；本文不统计 Picker 内部控件，也没有打开或选择路径。

## 结果状态与限制

- 静态 XAML/XML 解析：十一页均通过解析；这是文本结构检查，不是构建或 UI 验收。
- AutomationId：只抄录 XAML 字面常量或标明动态绑定/生成方式；未验证运行时树、重复 ID、Name、唯一定位或 Pattern。
- 事件：只记录 XAML 事件属性及静态页面代码中可确认的订阅；不把事件接线当成点击/输入已成功。
- 实机启动、页面可见性、控件启用状态、Flyout/Dialog 显示、Picker 行为、UIA Pattern、键盘/鼠标操作、布局截图、构建和 Runner 均**未测**。
- 固定端点数是按上述定义从当前源码复核所得，不延用旧小计，也不推算跨页总数。
