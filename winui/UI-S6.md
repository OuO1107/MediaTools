# UI 续修（r3）

任务 `tid-xc-winui-s6r3-1127`。2026-11-27，Asia/Shanghai（+08:00）。

**源码已改；Windows 实际呈现未验。** 不把 XML、局部 csc、检测器或服务夹具当作 Windows 界面验收。

## 用法与层次

| 页面 | 先做的事 | 后退的信息 |
| --- | --- | --- |
| 收卡台 | 来源卡、拷入目的地、开始收卡放在同一卡片 | 有任务才显示逐文件列表；完成后显示本批结果、日期夹、清单和后续两钮 |
| 素材整理 | 目录、选择文件夹、开始整理 | 选项是只读摘要；结果、清单和撤销在后部，服务日志折叠 |
| 时间线转换 | 草稿目录、发现列表、转换所选时间线 | 生效输出路径与转换按钮固定在底部可见操作区；时间码、目录编辑和完成后打开置于「转换设置」折叠区；异常仍展开原转换日志 |
| 老板键 | 生命周期、启动/停止、实际热键状态 | 录制和应用仍保留；候选与已保存相同时不重复显示 |
| 设置 | 标签和控件同行 | 常驻教程段落全部移除，错误即时出现，设置路径仍可复制 |

不添加服务接口、配置键或第三方 UI 库。不更改源卡只读、不覆盖、零点确认、撤销确认、取消、工具拒绝、热键事务和权限协议。没有删除或伪造功能入口。

六页共用系统字阶、主题画刷、原生模板与 24px 页边距；不抽一套强迫所有页同构的页面模具。原生卡片按任务组织，不嵌套卡片。使用系统标题栏与 Mica，不自绘窗口按钮。

## 原生写法与证据边界

官方 Gallery 固定 commit：`6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a`。

- [ButtonBuiltInStyles.txt](https://github.com/microsoft/WinUI-Gallery/blob/6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a/WinUIGallery/Samples/Button/ButtonBuiltInStyles.txt)：普通 Button 用 `Style="{StaticResource AccentButtonStyle}"`。本单保留该写法和原生模板，并在主按钮本地显式使用 `AccentFillColorDefaultBrush` / `TextOnAccentFillColorPrimaryBrush`，没有写死蓝/黑/白或复制模板。
- [App.xaml](https://github.com/microsoft/WinUI-Gallery/blob/6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a/WinUIGallery/App.xaml)：官方通过 `XamlControlsResources` 合并控件字典；本项目开工前已有，未重复添加。
- [MainWindow.xaml](https://github.com/microsoft/WinUI-Gallery/blob/6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a/WinUIGallery/MainWindow.xaml)：`Window.SystemBackdrop` 下使用 `MicaBackdrop`。
- [NavigationViewPage.xaml](https://github.com/microsoft/WinUI-Gallery/blob/6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a/WinUIGallery/Samples/NavigationView/NavigationViewPage.xaml#L502-L519)：显式 `PaneDisplayMode="Left"` 示例，项目在有效宽度 ≥720 DIP 时常展开左栏，窄窗使用 LeftMinimal 原生覆盖栏与菜单按钮，打开后仍显示文字，不把图标挤在残缺窄栏。720 DIP 阈值与 `OpenPaneLength="240"` 是本应用尺寸，不冒称 Gallery 默认值。不裁剪或改模板。
- [SettingsPage.xaml](https://github.com/microsoft/WinUI-Gallery/blob/6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a/WinUIGallery/Pages/SettingsPage.xaml)：参考标签/控件行式密度，不引 Toolkit 只为包装现有六个设置控件。

强调色资源链补查：官方 WinUI commit `49da8644f9ee6388e606f8927197bae9cd755f3f` 的 `controls/dev/CommonStyles/Button_themeresources.xaml` / `Common_themeresources_any.xaml` 使用主题强调色变体；框架自身提供 `SystemAccentColorDark1`、`SystemAccentColorLight2` 等。**“应用未手写强调色”不是已证实的黑块根因。** 原项目 Style 已是官方写法；本单的本地主题画刷绑定仍待真机复验，不能宣称两主题黑块已修复。

## 状态显示如何续接

- 收卡 `DrivesText`：有盘不再重复报告数量及扫描说明；无盘仍报真实未发现状态。`StatusText` 保留进度/取消/结果，未开工没有指导语。`EmptyResultsText` 保留运行中读取、空卡与枚举不完整状态；异常未取得会话时明确显示失败和未取得清单，不再留下正在读取；新增 `ResultsPanel` 只控制显示，不参与服务条件。
- 收卡 `CompletionPanel` 由 StackPanel 改为 Border，原子项放入内部 StackPanel；代码仍只写其 Visibility，不改任何业务判据。逐项失败颜色、重拷、所有已校验才可去整理均保留。
- 整理：`OptionsText`、`ManifestLabel`、`ManifestPathText` 和所有结果/错误承载仍在；只缩短「目录已就绪」文字。撤销确认的作用范围、安全核验及默认不执行仍在事发对话框保留。
- 转换：`StatusText`、`DraftsEmptyText`、`SelectedDraftText`、`OutputPreviewText`、`ResultFeedback`、`ResultText` 和原名 `DetailsExpander` 均保留；只去掉空闲指导语/“尚未转换”的重复声明。转换设置与原日志不是同一个 Expander，运行中的错误展开仍指向日志。
- 老板键：独立 `StateDetailText` 移入 `ConnectionInfo` 内容；未启动时不显示解释段，实际生命周期详情和 Windows 错误仍显示、换行可复制并保留 LiveSetting。默认/已保存、实际注册、候选三种值不混同；候选值没有丢，录制或有差异时显示。
- 设置：原六控件名、选项、限制和事件原样保留；Header 移到同行 TextBlock，AutomationProperties.Name 不删；`SettingsPage.xaml.cs` 完整字节未改，保存失败回退及只读行为不变。

## 可复用的 Linux 自检

在工作树根执行：

```sh
python3 -I -B winui/tools/verify_ui_s6.py --api --legacy
python3 -I -B -m unittest discover -s winui/tools -p 'test_verify_ui_s6.py' -v
python3 -I -B winui/tools/run_bosskey_checks.py --mode ui-types
pyright winui/tools/verify_ui_s6.py winui/tools/test_verify_ui_s6.py winui/tools/collect_task_usage.py
```

`verify_ui_s6.py` 比对改前备份、全部按钮/事件/状态命名、选择值/输入限制和五页代码的非显示语句。它不修改旧门禁；会把原样整理/转换文案断言的失败列出。`--legacy` 还会留档前段总门禁的原始失败；`PASS_SOURCE_INVARIANTS_ONLY` **不是整体门禁通过**。

`--api` 仅对新 Mica/NavigationView/InfoBar API 做真实 SDK 引用的局部 csc；既有 ui-types 入口另查整个页面 C#、命名字段和事件签名。两者均不运行 XAML 或控件。既有报告的 sources 多以工作树为根，部分 references 以 winui 为根；复算哈希时须先确认各入口的路径口径，不能一律拼工作树根。

生产逻辑复用既有 `run_settings_selftest.py`、`run_sorter_selftest.py`、`run_ingest_checks.py --mode service`、`run_timeline_checks.py --mode support`、`run_bosskey_checks.py --mode logic`。不跑全量构建、不还原、不安装。

## 必须在 Windows 补验

由王姐沿用 `BUILD-ON-WINDOWS.md` 的已有流程操作，不由本单构建。真启动后：

1. 浅/深主题各打开五页，保存原窗口截图；导航用 UIA `SelectionItemPattern.Select()`，不拿 Invoke 失败认定导航坏了。
2. 收卡主按钮分别核对可用、禁用、hover、pressed、焦点状态；检查系统强调色、文字对比和实际资源链。黑块若仍在，先取实际资源和可视树，不继续猜色补丁。
3. 默认与窄窗、150% DPI 核对导航图标/标签完整、同行设置无重叠、长路径可换行/复制、滚动到页底。
4. 实际任务核对运行/取消/失败/冲突/空卡/空草稿、转换错误自动展开日志；老板键默认/已保存/实际/录制候选可分辨。

本单没有上述 Windows 截图，也没有用 HTML 仿图、旧图或检测器输出代替。当前 Linux 能力核实证据：`evidence/tid-xc-winui-s6r3-1127/run-capability.json`。

## 留档与后续

实际删除文字、逐件新旧 SHA、旧门禁冲突和本轮证据见同任务 evidence 与指定交付 `DELIVERY-winui-s6-1127.md` 的 r3 续完段。全局 WORKLOG、成员记忆、状态 journal 不在本单可写范围，未越权修改；可由王姐据交付同步。
