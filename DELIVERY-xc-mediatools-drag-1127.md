# 管理员拖放修复交付

FLEET-TASK-ID: `tid-xc-mediatools-drag-1127`

**结论：源码修复及本机校验已完成，待王姐重构建、主人真机终验。未编译 C#，未运行 Windows/WPF，不称真机通过。**

工作树：`~/workspace/fish/wt-mediatools-fix`；分支 `fix/admin-drag-1127`，基线 `b836b16817718f306f0479ab460821fe5f499f89`。未执行 git 写操作，未写 VM 主克隆或办公室电脑。

证据目录（下文相对路径均指本工作树）：`docs/evidence-xc-mediatools-drag-1127/`，简称 `E/`。留档时间采用带 `+00:00` 的 UTC；任务书“2026-11-27 02:25”真机实测时间沿用原文，不混作本机测试时间。

## 1. 定位

问题在 **主窗口 HWND 的拖放传输注册层**，发生在页面目录检查之前。

- 改前 `MainWindow.cs:532–565` 的 `OnSourceInitialized` 已放行 `WM_DROPFILES / WM_COPYDATA / 0x0049`，并调用 `DragAcceptFiles`，但完全没有 `RevokeDragDrop`。`AllowDrop = true` 和 WPF 事件也仍在。
- WPF 官方 `v10.0.0` 源码（匹配项目 `net10.0-windows` 目标的基准版本，非本 VM 运行时实测）：`HwndSource.cs:329–335` 在构造时自动注册 OLE 目标；`DragDrop.cs:446–458` 最终调用 OLE `RegisterDragDrop`。这不是加一个 Shell 接收标志就能取消的注册。
- `Window.cs:2525` 创建 `HwndSource`，到 `:2597` 才发 `SourceInitialized`。因此应用回调中已存在 OLE 目标，现有实现没有移除它。
- 改前备份：`src/MediaTools.App/backups/tid-xc-mediatools-drag-1127/MainWindow.cs.bak`，SHA-256 `1282aaca99d7660b9f21caa8eb8b482e41ce14f707b3453765c3dbaffadc87fc`。备份与原件校验一致，见 `E/backup-mainwindow.json`。

Windows 官方依据：

1. [DoDragDrop](https://learn.microsoft.com/en-us/windows/win32/api/ole2/nf-ole2-dodragdrop)：OLE 根据已注册的目标调用 `IDropTarget`，并根据拖放效果提供光标反馈。
2. [UAC / UIPI 原理](https://learn.microsoft.com/en-us/previous-versions/technet-magazine/cc138019(v=msdn.10))：普通交互进程与提升进程有不同完整性级别，较低级别的 UI 交互受限制。
3. [ChangeWindowMessageFilterEx](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-changewindowmessagefilterex)：调整的是指定窗口的消息筛选；它不会撤销 OLE 的 `IDropTarget` 注册。
4. [RevokeDragDrop](https://learn.microsoft.com/en-us/windows/win32/api/ole2/nf-ole2-revokedragdrop) / [DragAcceptFiles](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-dragacceptfiles)：分别撤销 OLE 注册、登记 Shell 文件接收，是两件独立的事。
5. [WindowsPrincipal.IsInRole](https://learn.microsoft.com/en-us/dotnet/api/system.security.principal.windowsprincipal.isinrole?view=net-10.0)：UAC 过滤令牌不因用户属于管理员组就被当作有效管理员角色；检查不弹提权提示。

WPF 四份源码节选及实际源文件行号在 `E/references/WPF-*.excerpt.txt`；对应官方 GitHub URL、HTTP 200、响应 SHA-256 在 `E/references/index.json`。另外两项 OLE API 元数据在 `additional-api-index.json`。

## 2. 复现 / 论证

本机没有 dotnet、C# 编译器或 Windows GUI。按任务书采用代码级证据与平台文档，不伪造桌面复现。

1. 主人已给出同一程序普通权限成功、管理员权限禁止光标的真机对照。这是本单输入证据，不是成员实测。
2. 沿真实启动链核对：WPF 先注册 OLE → 应用加消息筛选与 Shell HDROP → OLE 注册仍在。资源管理器碰到已注册的 OLE 目标时，仍走 OLE 目标协商；跨完整性协商受阻，得到无可用拖放效果，出现禁止光标。单独放行消息不能使这次协商改走 `WM_DROPFILES`，页面的 `PreviewDragOver / PreviewDrop` 也没有机会补救。
3. 第 2 步是官方注册/调用机制与现行代码、主人症状相互印证的定位结论；本 VM 没有捕获真机的 HRESULT 或消息序列，仍须真机定案，不称已观测到某个具体 Windows 错误码。
4. 改前先运行旧套件：`--phase all` **173/173**、`--phase c2` **51/51** 均绿，证明旧套件的“Shell 接线存在”断言不能覆盖这个故障。见 `E/before-results.json` 和两份 `*-before.stdout.log`。
5. 新增可复用的 `tools/verify_admin_drag.py`，对同一份改前备份运行：**11/20，RC1**。失败项明确包括缺少管理员分支撤销、撤销时序和 HRESULT 处理。改后同一脚本 **20/20，RC0**。这是源码接线检查，不是 Windows 行为测试。

## 3. 改动

| 文件 | 改动与理由 |
|---|---|
| `src/MediaTools.App/MainWindow.cs:555–577` | 消息筛选就绪后读取当前有效 Windows 身份；仅有效管理员角色调用本 HWND 的 `RevokeDragDrop`，然后沿用原 `DragAcceptFiles` 登记。普通权限跳过撤销，保留 WPF/OLE。 |
| 同文件 `:718–721` | 增加 `ole32.dll` 原生调用及 `DRAGDROP_E_NOTREGISTERED`。保留 HRESULT 为 `int`；失败记录异常，已未登记的情况可幂等继续。老板键注册仍在异常边界外无条件执行。 |
| `tools/verify_admin_drag.py` | 新增 20 项静态接线/保护检查；复用既有 C# 方法提取器，检查有效权限守卫、时序、HRESULT、原路由逐字不变及既有文件哈希。没有改旧套件或识别逻辑。 |
| `docs/evidence-xc-mediatools-drag-1127/` | 新增定位、原始备份校验、官方源码依据、改前/改后结果、差异和交接。运行旧冒烟另有旧证据输出更新；覆盖前已在其同目录 `backups/tid-xc-mediatools-drag-1127/` 备份并记 SHA-256。 |

完整产品差异只有一个文件、三个局部块，见 `E/MainWindow.diff`。原 `WndProc`（含 WM_HOTKEY）、`OnWindowClosed`、`HandleShellDrop`、`CanAcceptFileDrop`、`OnFileDragOver`、`OnFileDrop` 全部逐字保留。28 个受保护文件哈希无变化，`app.manifest`、老板键、启动链、Python 脚本及 Sorter 服务均未改，见 `E/scope-and-syntax.json`。

**机制及代价：** 新增的是 Windows 自带 `ole32.dll` 的一项 COM 拖放注册管理调用，没有辅助进程、COM 服务、包依赖或后台线程；不降权、不改 `asInvoker`、不改进程级消息筛选。管理员主窗口的外部文件拖放改走既有 Shell HDROP；因此不再有该窗口的 WPF OLE 拖入高亮、悬停预检或非文件数据拖放。放下后仍调用同一套页面校验与 `TryAcceptRoot`，只做原有扫描/载入动作。普通权限的 WPF 事件代码不变。

接收范围也保持原状：素材整理页只收**单个目录**；时间线转换页收单个目录或 `draft_content.json`；忙碌时和其他页仍按原校验拒绝。没有把本单扩成任意散文件或批量文件导入。

关闭时沿用 HDROP 注销和窗口 Hook 清理；WPF 自己销毁 HWND 时仍会做一次 OLE 撤销。官方 `DragDrop.RevokeDropTarget` 不使用该返回值，因此已撤销的情况不需要反射修改 WPF 内部计数。此为源码核对，实际关闭稳定性仍待真机检查。

## 4. 实跑校验

均在指定工作树执行，所有改后命令 RC0；完整命令、起止 UTC、耗时见 `E/after-results.json`。

| 命令 | 结果 | 证据（E/ 下） |
|---|---:|---|
| `python3 -B tools/verify_recognition_static.py --phase all` | **173/173** | `static-all-after.stdout.log` |
| `python3 -B tools/verify_recognition_static.py --phase c2` | **51/51** | `static-c2-after.stdout.log` |
| `python3 -B tools/verify_sorter_threefix.py --phase smoke` | **25/25** | `threefix-smoke.json` / `.stdout.log` |
| `python3 -B tools/verify_sorter_c3.py smoke` | **25/25** | `c3-smoke.json` / `.stdout.log` |
| `python3 -B tools/verify_sorter_c2.py` | **15/15** | `c2-archive-smoke.json` / `.stdout.log` |
| `python3 -B tools/verify_admin_drag.py` | **20/20** | `admin-drag-after.stdout.log` |

新增 Python 脚本 AST 语法通过；旧静态套件中 C# 分隔符检查通过；新增差异无尾随空白。均不能替代 C# 编译。冒烟只操作工作树内的合成素材，不接触用户素材。

## 5. 真机待验（全部未验）

由王姐构建后请主人执行：

- 管理员桌面启动、最高权限计划任务启动各拖一次有效目录；落到素材整理页任意主窗口位置应进入原只读扫描，不能再在传输入口全窗禁止。
- 管理员时间线页拖目录及 `draft_content.json`，应沿原入口载入；忙碌、其他页面、无效文件和多路径仍按原规则拒绝，不启动额外执行动作。
- 普通权限复验同一拖放；两种权限各验老板键隐藏/恢复、托盘隐藏/再显示后的拖放、退出重开，无回退或关闭异常。
- 看日志是否出现“管理员窗口已切换为 Shell 文件拖放接收”；若有“过滤器登记失败”或“Shell 文件拖放接收初始化失败”，连同具体异常交回，不据本机静态绿灯判真机成功。

## 6. 状态、记忆写回及花费

本单工作内容已交付，待王姐构建与主人真机终验。为守当单可写范围，公共状态板及 `member-memory/codex.md` 未越界修改；启动器原行仍为“已接活”。可供王姐同步的进度、三条新确认的项目交接事实已落 `E/handoff.json`，其中真机结论明确标为未验。

本环境未提供可核验的本单计费读数，不能精确报数，未编造金额或 token 数。
