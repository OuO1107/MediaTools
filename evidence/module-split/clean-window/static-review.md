# MediaTools 拆模块第一单静态审查

- 审查时间：2026-12-20 14:16（Asia/Shanghai）
- 工作树：C:\Users\Administrator\orca\workspaces\MediaTools-debug\module-split-165
- 分支：refactor/module-split-165
- 对照基线：888489d67c7cd1bd184c93856304620d4ea20905
- 范围：Services 拼版模块、WinUI 拼版页、MainWindow 导航反馈、WIC exporter、拼版模块自测项目和 Session 1 验证入口。
- 本轮只读审查。没有运行构建、自测或桌面程序，没有修改源码、断言或 runner，没有提交、推送、发布，也没有访问固定安装目录。

## 结论

没有发现阻止本单静态验收的高严重度边界或逻辑问题。布局算法仍调用 PhotoLayoutBatchPlanner，横拼、竖拼、网格、等高行的导出准备沿用原路径。水印仍由页面更新预览与控件，设置状态经 workspace 保存。拖动换序目标槽位算法与基线一致，原生拖放入口和 Ctrl 滚轮分支仍在页面。

有一项低严重度接口约定风险。workspace 的公开 tile 操作接收任意 IPhotoLayoutTile，但偏移、裁切和重定位方法会直接转换为该 workspace 的私有 Tile 类型。当前页面只传本 workspace 的 tile，静态范围内没有发现现行入口会触发异常。若以后有跨 workspace 或独立接口调用者，可能抛出 InvalidCastException。见 PhotoLayoutWorkspace.cs 第 284–315 行。

## 模块边界与版本

- MediaTools.Services.csproj 第 89–98 行显式编入 StateStore、Workspace、ExportWorkflow、FaultBoundary 及原拼版模型和算法。拼版服务目录未发现 Microsoft.UI、XAML、Page、WinUI 控件或 PhotoLayoutPage 引用。
- Workspace 在 PhotoLayoutWorkspace.cs 第 23–86 行以 tile 只读视图和 workspace 接口对外提供状态、布局、导入、历史及导出操作。构造注入 raster exporter 和图片探测委托见第 136–143 行。
- 项目依赖方向为 Services → Shared、Windows → Shared + Services、WinUI → Services + Windows，见各项目文件的 ProjectReference。没有发现反向的 Services → Windows 或循环引用。
- Release 版本仍由 winui/Directory.Build.props 第 11 行的 VersionPrefix=1.0.65 决定。静态审查未发现版本号变动。

## 页面行为接线

- 四种布局的选择、间距及网格尺寸在 PhotoLayoutPage.xaml.cs 第 843–879 行处理，工作区计算仍转发至 PhotoLayoutBatchPlanner，见 PhotoLayoutWorkspace.cs 第 222–236 行。基线中的模式变更会记录撤销、重排并保存。当前页面仍在第 873–879 行执行同一顺序。
- 横竖照片组切换仍保留独立组状态并保存，见 PhotoLayoutWorkspace.cs 第 246–251 行及页面第 882–894 行。与基线第 1054–1063 行行为一致，切组本身不新增撤销记录。
- 水印字段由页面通过 EditWatermark 修改，workspace 对设置读写使用副本，见 PhotoLayoutWorkspace.cs 第 160–175 行。分割比例、控件位置和设置保存接线在页面第 920–990、1098–1137 行。未发现页面直接改动 GetWatermark() 返回的副本。
- 原生文件拖放仍在页面构造时挂载 DragOver 与 Drop，见 PhotoLayoutPage.xaml.cs 第 127–129 行。事件处理仍检查 StorageItems、允许 Copy、取得 deferral 并把文件或目录交给导入逻辑，见第 518–562 行。此项是静态接线核查，尚无本轮物理拖放实测。
- 拖动时仍只移动预览，松手时才提交顺序。FindTarget 以当前布局方向决定插入槽位，见第 1257–1283 行。FinishDrag 在第 1311–1347 行提交顺序、记录撤销并保存。workspace 第 284–292 行把目标槽位转换为移除后的索引，与基线页面第 1461–1469 行一致。
- Ctrl 滚轮缩放保留线程键状态检查、缩放倍率和鼠标锚点回算，见 PhotoLayoutPage.xaml.cs 第 1406–1431 行。照片内滚轮在 Ctrl 按下时仍转到画布滚轮，见第 1451–1468 行。该项尚无本轮桌面实测。

## 故障反馈和验证入口

- 页面所有权由 _workspace 与 _faultBoundary 注入，见 PhotoLayoutPage.xaml.cs 第 48–61、106–111 行。同步和异步边界都按先记录异常、再通知页面的顺序运行，见 PhotoLayoutFaultBoundary.cs 第 10–33 行。页面 ShowFailure 同时更新反馈文字并显示 toast，见 PhotoLayoutPage.xaml.cs 第 201–210 行。
- MainWindow 仅对拼版页导航失败加专项日志和警告 toast，后续通用 Host.ReportRuntimeFailure 负责运行状态记录，见 MainWindow.xaml.cs 第 294–303 行。静态检查未发现两个用户可见 toast 叠加。
- 故障探针只在测试隔离目录中启用，并通过拼版页按钮注入异常、检查提示、导航后截图及退出，见 PhotoLayoutPage.Verify.cs 第 20–76 行。外层 Session 1 runner 核对真实进程退出码，见 verify-desktop.py 第 65–82 行，使用独立桌面并要求被测 PID 属于 Session 1，见第 84–129 行。
- 四模式 runner 要求应用 verify.log 末行通过标记，要求 Explorer 抑制 marker 恰好一次、真实 Explorer 启动为零且 FATAL 为零，再调用原 verifier 的八张图和逐格色样校验，见 verify-desktop.py 第 155–188 行。底层 verifier 仍检查 FATAL 和真实 PID 或抑制标记，见 tools/verify_photolayout_desktop.py 第 106–116 行。本轮未运行这些入口，因此不报告运行通过。
- PhotoLayoutModuleSelfTest.csproj 第 11–12 行只引用 Services 并编入模块自测源码，没有 WinUI/Page 引用。全量 runner 对项目数量、原始退出码、PASS/FAIL 行和跳过原因分别落日志，见 run-self-tests.ps1 第 28–82、160–199、289–290 行。脚本会将缺少仓内独立项目的检查明确记为跳过，不把它们计为通过。

## 交付与授权边界

证据文件位于 evidence/module-split/clean-window/static-review.md。仓库 .gitignore 第 81 行忽略整个 evidence/ 目录，因此普通 git status 和常规归档不会包含此文件。此审查没有 stage、commit 或归档该证据，也没有授予合并、归档、发布或部署授权。Release 构建、全量自测、Session 1 故障证伪、四模式回放及真实拖放和 Ctrl 滚轮仍需各自运行并留证。

## 后续复核

2026-12-20 14:23（Asia/Shanghai）复读了类型所有权修复。IPhotoLayoutWorkspace 的三个 mutator 现在显式返回 bool，见 PhotoLayoutWorkspace.cs 第 79–82 行。SetPhotoOffset、SetPhotoCrop 和 Relink 在第 295–315 行先拒绝非本 workspace 的 tile 或不属于两组列表的 tile，再修改状态，拒绝路径返回 false 且不记录或改变状态。新增模块自测在 PhotoLayoutModuleSelfTest.cs 第 68–76 行创建第二个 workspace，并断言三个调用都返回 false，同时验证模块不暴露内部类型。此前记录的低严重度类型/所有权接口风险已消除。此次仍只做代码复读，没有运行构建、自测或桌面程序。
