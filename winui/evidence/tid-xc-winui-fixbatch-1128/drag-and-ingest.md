# 标题栏、文件夹拖放与收卡完成选项

任务：`tid-xc-winui-fixbatch-1128`。开始定位：2026-11-28 21:28，Asia/Shanghai（UTC+08:00）。分支 `feat/winui-1127`，沿用当前工作树。只交源码，不构建、不提交。

## 状态与证据边界

**分项源码交付，待主线程验收；Windows 未复现、未真机构建。** 最后源码检查：2026-11-28 22:01，Asia/Shanghai。Linux 无 WinUI 窗口，不能构造真实的资源管理器拖放或标题栏鼠标命中回路。跳过诊断技能的真机复现阶段是本单明确授权的限制，不以 XML、源码断言、局部 csc 或模拟事件替代真机验收。不制作 HTML 仿图。

## 修改前确认

- `MainWindow.xaml.cs` 已有一次 `ExtendsContentIntoTitleBar = true` / `SetTitleBar(AppTitleBar)`。官方 TitleBar 用法相同。不会另行注册窗口标题栏、手工重写 Caption/Passthrough 区域或反复 SetTitleBar。
- `MainWindow.xaml` 保留原生 Mica 与 `TitleBar.LeftHeader` 真 Button；可见 `TitleBar.IconSource` 和 exe `ApplicationIcon` 是不同入口，只删除前者。
- 收卡页根 Grid 没有 `AllowDrop`、`DragOver`、`Drop`，没有自己的目录处理；外壳根 Grid 的 S0 处理仅修改窗口标题并打印“仅验证”，不会选目录。此处能从源码确定，但没有 Windows 复现。
- 整理页根 Grid 已有透明背景、`AllowDrop=True`、两事件、Copy 接受、`GetStorageItemsAsync`、单个 StorageFolder 校验和 deferral；页方法已有 `Handled=true`。不能把缺少 AllowDrop 或缺少异步等待硬说成整理页根因。
- `IngestSession.AllVerified` 已包含完整枚举、未取消、会话无错、清单无错且已保存、每项 Verified；不得改服务判据或清单格式。
- Timeline 在服务成功且无取消请求、开启选项时自动打开；收卡沿用该收尾时机，但必须使用收卡现有更严格的 `AllVerified`。

## 排序假设与可证伪点

1. **收卡根本未接线**：只有 S0 外壳回执，目的地不变。新增页面目标后，单文件夹只改变自定义目的地；不改变来源盘、不启动任务。
2. **整理页子控件吃掉路由事件**：如果有，鼠标在空白 Grid 和 ListView/TextBlock 上拖放会出现不同结果；Windows 需用相同载荷对比路由。源码未证明现场命中该分支，不先加 handledEventsToo 抢接线。
3. **主进程实际被提权**：从普通 Explorer 投入被禁止，页面两事件均不到；用普通启动与“以管理员运行”对比。manifest 的 asInvoker 不能证明现场进程是普通权限。不能通过改页面或开放消息过滤声称解决 UIPI。
4. **载荷不是单个有路径的 StorageFolder／数据获取失败**：事件能到而数量、类型或异常不同；应展示真实原因（含 HRESULT），不当作已选成功。

## 用法与实现草图

- 在收卡页任意空白／内容区拖入**一个本地文件夹**，语义与“选择文件夹”一致：设为自定义**拷入目的地**。界面明确写“拖入文件夹设为拷入目的地”。来源卡仍从既有可移动盘选择器选，必须另点“开始收卡”。
- 不新增共享适配层：已证缺口只需页面事件；整理页已有等价标准路径，不为未证原因新增一套系统拖放后端。
- 新增原生 CheckBox“完成后打开输出目录”，默认勾选。页面从 `SettingsService.Snapshot` 读取顶层 `IngestOpenOutputFolder`，单次点击用新 Snapshot + Save 保存，失败回滚勾选并显示错误。字段与 Copy 由主线程添加，本分项不改 Settings。
- 首轮收卡及逐项重拷均在服务返回、`EndOperation` 后调用 `AutoOpenVerifiedDirectoriesAsync(bool openAfter, bool cancellationRequested)`。只在 `AllVerified` 且没有晚到取消请求时打开本会话 `Directories`，不打开日期预览或来源卡。
- 删除外壳 S0 拖放“仅验证成功”处理，由各页面自己接收和拒绝；未支持的页面不再虚报接收成功。

## 官方 API／源码证据

- [TitleBar 控件官方用法](https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/title-bar)：`ExtendsContentIntoTitleBar=true` 后单次 `SetTitleBar(SimpleTitleBar)`；控件保留 min drag region。控件自己管理交互区。该页文档源提交 `92fcfa7049d566fefb6b2c6408d68d5120a3bf0a`。
- [固定 TitleBar.cpp](https://github.com/microsoft/microsoft-ui-xaml/blob/8463f45162149de0ec3ad7df752596893fe3e13e/controls/dev/TitleBar/TitleBar.cpp#L663-L811)：`UpdateDragRegion` 管 Passthrough；LeftHeader 单独加入交互区域。`OnApplyTemplate`、`OnSizeChanged`、属性变化都会更新。实际取回 SHA256 `f351e44b42fc33a2f07df34216155d45fd33d705111d8b9f5bab089ad1abb36c`，与既有 `evidence/tid-xc-winui-shellfix2-1128/official/titlebar-code/TitleBar.cpp` 一致。此为上游源码参考，不冒称项目 2.7.0 二进制实现实测。
- [拖放官方指南](https://learn.microsoft.com/en-us/windows/apps/develop/data/drag-and-drop)：接收目标需 AllowDrop + 非 null 背景；透明背景有效；DragOver 设置 AcceptedOperation；Drop 取 DataView.StorageItems。指南明确支持 desktop-to-app。文档源提交 `4134ac300ce17ec5937785a653de88e79cb36c62`。Context7 的 AllowDrop API 页还返回了不接受跨应用拖放的陈旧句子，与该专题指南冲突，不据其推断 Explorer 不受支持。
- [UIElement.Drop 路由语义](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.uielement.drop)：子控件可以通过类处理器标 Handled；必要时 AddHandler 可接已处理事件。但这是排查支路，不是现场根因证据。
- [官方仓库 #7690](https://github.com/microsoft/microsoft-ui-xaml/issues/7690#issuecomment-1512044140)：MEMBER 回复说明普通外部内容投向提权应用会显示禁止图标，是 Windows 行为。早期 SDK 问题记录只支持权限假设，不证明当前 2.7.0、当前现场发生同因。

API 查询使用 `context7-key`，其 2.7 文档未索引，返回当前文档；因此另用项目已有的固定 2.7.0 投影做局部编译。未调用未授权的插件 context7。

## 备份

四件改前文件独立保存在 `winui/backups/tid-xc-winui-fixbatch-1128/drag-and-ingest-ui/`，不覆盖主线程备份；各原件路径、备份路径、SHA256 与北京时间见该目录 `SHA256SUMS.json`。

## 自检与 Windows 待验

### 实际执行结果

本分项自检均从当前工作树根运行。独立目录 `winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/`，没有修改既有 tools。

```sh
python3 -I -B winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/verify_drag_and_ingest.py --baseline
python3 -I -B winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/verify_drag_and_ingest.py --mode source
python3 -I -B winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/verify_drag_and_ingest.py --mode api
python3 -I -B winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/verify_drag_and_ingest.py --mode behavior
pyright winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/verify_drag_and_ingest.py
git diff --check
```

| 验证 | 真正执行的对象与结果 | 证据（自检目录的 runs/ 下） |
| --- | --- | --- |
| 改前源码契约 | rc=1；确认 IconSource、S0 假回执、收卡无拖放/无选项等缺口；不是 Windows 故障复现 | `source-baseline-20261128-213820-829940/result.json` |
| 修后源码契约 | 13/13，rc=0；r4 三方法逐字对比、Mica、LeftHeader 真 Button、单次 SetTitleBar、页面拖放、持久化和自动打开守卫 | `source-20261128-215905-946522/result.json` |
| 最终真实 SDK 局部 csc | rc=0；实际 MainWindow/IngestPage C#、真实收卡与设置源码，引用固定 WinUI 2.7.0/Windows SDK 投影；仅补 XAML 字段与未纳入的宿主页存根。不执行 XAML、不调用 WinUI | `api-20261128-220107-836302/result.json` |
| API 负控 | 只在临时副本把 GetStorageItemsAsync 改成不存在的名字，csc rc=1、CS1061，验证真实引用确实拒绝错误 API | 同上 `steps` 中的负控命令与完整输出 |
| 页面方法模拟边界 + 真实 Settings IO | 29 组 PASS，rc=0。调用真实 IngestPage 方法；UI、DataPackageView、Launcher 是显式存根，不是 Windows 原生拖放测试 | `behavior-20261128-220055-548868/result.json` |
| Python 类型 | 0 errors / 0 warnings；已修 x:Class 可能为 None 的守卫 | 命令输出；源码在同自检目录 |
| 变更空白／残留 | git diff --check rc=0；MainWindow 中 OnShellDrop/OnShellDragOver/WinUI.S0.Drop/Debug. 搜索为零 | 命令输出；本分项四件文件逐件备份可比较 |
| XAML 机械检测 | impeccable detect --json 两件变更 XAML 输出 `[]`；无实际 XAML 渲染，不能说明视觉通过 | 命令输出 |

29 组包括：默认值、false/true 实际落盘与页面重建、只读禁用/回滚、真实保存失败回滚；单文件夹不改来源卡且不启动任务；空／文件／多目录／无路径／文本拒绝；异步载荷等待保持锁与 deferral，异常可见 HRESULT；任务／选择／打开期间拒绝；未勾选、晚到取消、枚举不全、会话错误、清单错误、未保存清单、每种非 Verified 状态不打开；全核验后只打开实际目的地且跨日去重；循环期间保持打开锁，仅最后一次启控；模拟 Launcher=false 时不改核验状态、显示错误。

初次模拟 csc 因测试存根命名空间相对限定（`Microsoft.Windows.Storage` 遮蔽 `Windows.Storage`）报错，修为 `global::Windows.Storage` 后重新通过；这是自检夹具错误，不是 Windows 应用故障。失败记录保留在 `behavior-20261128-215650-034525/`，未删改为成功。没有修改构建配置绕过错误。

### 最终文件与哈希

仅修改四件 UI 正文文件：

| 文件（相对工作树） | SHA256 |
| --- | --- |
| `winui/src/MediaTools.WinUI/MainWindow.xaml` | `a20a6ffb43be3f96f5191442c17d958cd5deb41d7427bb56fb08fd2f66361c4a` |
| `winui/src/MediaTools.WinUI/MainWindow.xaml.cs` | `73d659097312f4e2d26def83a2c62a6aa48c19df4c8b906d78dbf81b5d07e611` |
| `winui/src/MediaTools.WinUI/Pages/IngestPage.xaml` | `de8dac988dd53a23423502fad09e13ffad14bae52fc6204a555cba3421aea02d` |
| `winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs` | `9b8b79d0d02df6afdc6995edb2fe56e47436042762853b69742fb3d39a6db11e` |

另新增本报告和上述独立自检的 `verify_drag_and_ingest.py`、`RealSdkStubs.cs`、`BehaviorSmoke.cs` 及运行产物。未新增 UI helper，未改 Sorter、Settings、Timeline、Ingest/CardIngestService 或 Services；WinUiSettings 字段由主线程添加，测试只读使用。exe 的 `ApplicationIcon` 和图标资产未修改。

### 给 SorterPage 的最小建议

**当前没有已证实必须修改的接线。** 保留其透明根 Grid + AllowDrop/DragOver/Drop、Copy、异步 StorageItems 与单目录校验。不重复实现 OLE/WM_DROPFILES、不改 UIPI、不提权、不改服务。

在 Windows 先用普通权限 Explorer 和普通权限宿主拖同一个本地文件夹，分别落在页面空白、路径文字、结果列表区域，核对 DragOver/Drop 是否到达。只有日志证明子控件把事件标 Handled 时，才把**同一页面根目标**的同一处理方法改为 `AddHandler(UIElement.DragOverEvent/DropEvent, new DragEventHandler(...), true)`；先移除同一目标的 XAML 事件属性，避免重复消费。该方案能否覆盖实际控件路由须用项目固定 SDK 局部 csc 和 Windows 真拖放验证，不把建议当本轮已修复。如果两事件都不到，先查现场进程权限／载荷来源／命中目标，不能靠页面静态测试推断平台原因。

### Windows 待补，不宣称通过

1. **标题栏拖动未复现**：普通标题文字／留白拖动、双击最大化、Snap，LeftHeader Button 鼠标点击与键盘操作，系统按钮、高 DPI；深浅与系统主题保留 r4 表现；exe/任务栏图标仍有而可见标题栏图标消失。
2. **Sorter 外部拖放未复现**：先记录现场权限和落点是否命中，普通 Explorer 单目录投放；文件／多目录拒绝，忙时不改变路径。
3. **Ingest 外部拖放未真验**：界面明确目的地语义；单目录只更新自定义目的地，来源卡和任务均不变；异步异常、取消选目录、任务／打开中拒绝；无需拖动来源卡。
4. **完成后打开未调用 Windows API 真验**：选项默认 true、关闭后重启保持 false；完整校验及清单保存后自动打开实际日期目录；失败／冲突／取消／清单错误／晚取消不自动打开；最终重拷补齐后再打开；跨日多个目录保持锁到全部打开请求完成；Launcher 失败不篡改核验结果。

## 状态、记忆写回与交接

本分项写入范围不含全局状态 journal、WORKLOG 或成员记忆，未越权改写；已通过主线程消息回报当前“源码交付待验收”、真实检查与未真机边界，请主线程统一推进台账。可写回的事实：原生 TitleBar 已有单次 SetTitleBar，不应再手工覆盖其区域；收卡原先只有外壳 S0 回执，没有页面拖放；固定 SDK 局部 csc 及模拟 UI 边界均不能替代 Windows Explorer 复现。

未新建工作树、未安装全局软件、未 MSBuild/restore/build/publish、未提交。成果留在 `feat/winui-1127` 当前工作树，交主线程复核后决定验收。

还没合并
