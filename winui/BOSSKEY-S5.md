# 老板键页 · 段 5 行为契约

任务：tid-xc-winui-s5-1127。2026-11-27 +08:00。状态：实施合同；Windows 验收另列，不以源码推断运行结果。

## 先盘旧行为（实现前只读盘点）

依据当前工作树 `src/`，不是 `baseline/`，也不是 WPF 运行保证。

| 实际源码行为 | 定位（相对工作树根） | 本段取舍 |
| --- | --- | --- |
| 默认 Ctrl + Alt + H；修饰符 Ctrl/Alt/Shift/Win；不带修饰符只录 F1–F24；Esc、再次点击、切页取消录制 | `src/MediaTools.Modules/BossKey/Models/SettingsModels.cs:91–118`；`src/MediaTools.App/Views/BossKeyView.cs:301–388` | 保留虚拟键语义、显示顺序、取消路径；不用 WPF Key/KeyInterop。F12 为系统调试保留键，明确拒绝。录制期间显式暂挂注册，避免按原键把录制页藏掉；取消/切页恢复，失败可见。 |
| 原注册先卸旧键，MOD_NOREPEAT 失败还会无该位重试；注册失败只通知/记日志，View 仍会保存“已更新”，且未找到 Notify 订阅 | `BossKey/BossKeyService.cs:84–135`（位于 Modules）；`Views/BossKeyView.cs:349–356` | 不移植静默成功缺口。新键先注册成功再卸旧键；失败保留旧注册并返回 Win32 错误码。始终 MOD_NOREPEAT，不静默去掉防连发。 |
| 原对象是 BoundWindows 外窗；HiddenCount 是 LastHiddenWindows 记录数，不是 OS 成功数。恢复用上次隐藏快照；移除绑定不移除恢复记录 | `BossKeyService.cs:139–145,423–561` | 本任务明确收窄为唯一 HWND＋所属主进程 PID，不枚举/绑定外窗，不按进程重绑。页面只显示本窗口可见性确认后的 0/1，不沿用旧计数口径。 |
| 隐藏前记可见/最小化/前台等；恢复 best-effort，不含完整最大化/尺寸快照；底层异步请求未确认最终状态 | `BossKeyService.cs:455–464`；`BossKey/Interop/WindowShowRestore.cs:10–83` | 新进程保留本窗 WINDOWPLACEMENT；恢复最小化/最大化原状态。普通恢复请求不等于抢前台保证，前台失败单独说明。 |
| RestoreOnExit、HideSelf 仅 DTO/界面读写，未找到业务消费；退出直接 ReleaseAll，无开关条件 | `src/MediaTools.Core/Settings/AppSettings.cs:86–90`；`BossKeyView.cs:196–214`；`BossKeyService.cs:526–555`；`src/MediaTools.App/App.cs:571–589` | 不摆这两个假开关。停止、正常断联固定尝试恢复，不作为可关闭的设置；强杀可靠恢复不作保证。 |
| HideTray 有实际消费：按目标 PID 操作 Explorer ToolbarWindow32、跨进程内存、保存/恢复托盘记录；另有 App 自身 WinForms NotifyIcon＋WPF ContextMenu | `BossKeyService.cs:471–480,632–650`；`BossKey/Services/TrayIconManager.cs:100–237`；`App.cs:492–568` | 与“只隐藏本 WinUI 窗口”不等价，不搬外部托盘、不引入 WinForms。段5不提供托盘图标或关闭到托盘设置。恢复入口是同一全局热键；断联主界面尝试自救。 |
| 外窗隐藏另有暂停媒体、静音音频等进程级副作用 | `BossKeyService.cs:455–473,596–617` | 不迁移、不新增这些选项，不碰其他进程业务。 |
| 旧页“管理员”入口是 runas 整个 GUI 后退出原 GUI；manifest 实为 asInvoker | `BossKeyView.cs:261–289`；`src/MediaTools.App/app.manifest:7–9` | 禁用此结构；新 GUI 始终 asInvoker，只显式 runas 无界面的 BossKeyAgent。 |
| WPF 启动先 ReleaseAll，HWND 初始化时注册；默认关闭隐藏到自身托盘；显式退出/注销尝试恢复 | `App.cs:212–270,571–589`；`MainWindow.cs:533–622,1372–1383` | 不搬旧生命周期、不读取 BossKeyRaw/真实旧绑定；WinUI 关闭仍沿用现行退出语义。 |

## 用法先行

1. 从第四个导航“老板键”进入。初始显示“小进程未启动”，默认键可见。进入页面或启动 GUI 都不触发 UAC。
2. 点击“启动小进程（需授权）”。只有 helper 已完成进程身份核验、协议握手后才显示“运行中”；热键是否注册另显示。UAC 取消显示“提权被拒”；文件缺失、超时、非当前账号授权、协议错误如实报告，不假称连接。
3. 点击“录制新热键”，按组合；Esc、再点按钮、离页取消。候选键与已保存/实际注册的键分开显示。点击“应用热键”：在线先注册候选，冲突保留旧键；离线只保存，明确尚未注册。
4. 按生效的全局热键切换本 WinUI 主窗口隐藏/恢复。主进程不提权、不退出，收卡/整理/转换不被调用。按钮“恢复本窗口”是安全手动恢复命令，不给不可逆隐藏按钮。
5. “停止并恢复”通知 helper 恢复、释放热键并退出。异常断联或进程退出会显示状态，普通主进程尝试 ShowWindow 自救。旧进程确认退出前不能启动第二个；重启必须用户再点，不自动循环弹 UAC。
6. 本页只有一个持久设置：热键，写独立 `bosskey.json`，与 WinUI `settings.json` 同一隔离目录，不改旧设置、模型或服务。不导入旧绑定。保存失败不冒称落盘；若在线注册已成功，会同时展示生效键与保存错误，重启可能回到旧键。

## 接口草图与决策

已定权限结构不重选；只比较本机 IPC：A 命名管道（采用）/ B 回环 TCP（不采用）。A 可设用户 SID ACL、拒绝远程客户端、核验真实对端进程；B 额外占端口和做认证，无必要收益。

- `BossKeyChord(Modifiers, Key)`：纯虚拟键、固定校验/显示，不含 WPF 类型。
- `BossKeyPacket` / `BossKeyWire.ReadAsync/WriteAsync`：版本1、有界长度前缀 JSON，最大4096字节，只状态、热键和命令，没有素材路径/业务数据/任意 HWND 或任意执行文本。
- `BossKeySession(IBossKeyPlatform)`：线程内注册事务、暂挂/恢复、唯一窗口的切换/恢复/释放。纯逻辑可注入平台夹具验证，不以夹具当 Win32 真运行。
- `BossKeyNative` / `BossKeyAgentLoop`：Win32 消息线程接 WM_HOTKEY、MOD_NOREPEAT，所有注册/切换/释放在同一线程；pipe I/O 不阻塞 UI 或消息循环。
- `BossKeyController`：普通主进程全窗生命周期拥有唯一实例，负责显式 runas、握手、串行请求、心跳、进程看护、退出前禁止重拉及普通权限窗口自救。页面切换不销毁它。
- `BossKeyPreferences`：独立文件、版本/组合校验、原子替换。坏文件不覆盖，不静默回默认并保存。

### IPC 与高权限边界

GUI 先创建随机命名的唯一 pipe。服务端使用当前用户 SID 专用 DACL、FirstPipeInstance、PIPE_REJECT_REMOTE_CLIENTS、非继承句柄；不使用 CurrentUserOnly（它在 Windows 还核验完整性/提权级别，跨 UAC 会误拒）。helper 只连接 `.`，使用 Identification SQOS，不能让普通 pipe server 冒用高权限客户端令牌。

命令行只含管道名、主 PID、进程启动 UTC ticks、主 HWND。管道名是非秘密定位符，不靠命令行口令鉴权。GUI 核验 GetNamedPipeClientProcessId 等于本次 ShellExecute 返回进程；helper 核验 GetNamedPipeServerProcessId、主 PID/start time/用户 SID/同一交互会话、IsWindow/GetWindowThreadProcessId。每次窗口操作再核验 PID；不按窗口标题或 PID 搜索替代 HWND。

允许命令仅 `ping/apply/suspend/resume/restore/stop`，握手为 `hello`，回复为 `status`，请求 ID 精确匹配；版本/大小/字段/命令不合法则断开清理。没有 shell 命令、文件读写请求或窗口枚举接口。

### 生命周期与故障语义

- 未启动 → 启动中（UAC）→ 已握手运行中；注册结果独立，冲突可能“运行中但未布防”。
- UAC Win32 1223 → 提权被拒；其余启动错误 → 已退出/启动失败，不把超时叫作拒绝。
- GUI 约1秒心跳；单次I/O有超时。helper 最长约6秒收不到下一命令则恢复并退出；主进程退出、管道 EOF、协议错同样进入 finally 释放。
- 主进程心跳失败/检测退出 → 不再显示运行中，普通权限恢复本窗。若旧 helper 仍存活，明确“连接中断，进程仍在”，不发新 UAC；待其退出后可重启。
- 强杀 helper、GUI 忙/挂起、系统关机、PID/HWND 重用、窗口拒绝前台都有实机边界；恢复仅报告真实结果，不能保证全部强杀情形。
- 程序集分发：UI 对 helper 只有 `ReferenceOutputAssembly=false` 构建引用；构建/发布复制完整 helper 输出到 `bosskey-agent/`。不把 helper 当主界面启动器。

## Direction contract（沿用既有原生 Operate 世界）

THESIS：看清“已保存”和“真布防”，再一按隐藏/恢复；拒绝假的安全开关。
OWN-WORLD：现行原生 WinUI 官方字阶、主题画刷、Button/InfoBar/ProgressRing；不造控件皮肤，不写固定品牌色。
STORY：先状态与启动，再实际键/候选录制，最后退出/恢复边界；每个可操作项都接到可追踪方法。
FIRST VIEWPORT：单列自适应滚动布局；标题、运行状态与启动按钮在上，热键录制/应用在中，生命周期说明在下；900×620 保持可达，长错误换行可复制。
FORM：明确任务的窄范围原生实装，继承段0–4，不另做视觉世界选择。seed: none (brief-pinned)。
MOTION：只用系统默认按钮反馈、真实启动期间的 ProgressRing 和 NavigationView 原生过渡；不加循环装饰或手写弹跳，减少动效交给系统。
FINISH：VM 不运行 WinUI，不伪造浏览器替身截图；真实布局、动效、主题、焦点和可达性留 Windows 截图复核。

## 验证与交接边界

VM：新 verify_bosskey.py 静态合同/精确增补/范围与 SHA；纯生产 C#（注入假平台）注册事务、暂停、恢复、协议限长、坏包与保存自检；真实 SDK 引用局部 csc 只检类型/事件，另编 helper C#，不跑 MSBuild/XAML。verify_bosskey_all.py 跑本段及段0–4现行入口和门禁负控，证据归本段目录，不拿历史 PASS 替代。

Windows 未验：完整构建、XAML加载、helper随 build/publish 分发、同账号UAC允许/取消/改账号、普通权限拖放、真实热键冲突/长按/录制暂停与恢复、原窗口最小化/最大化恢复、agent强杀/断链/重拉、主进程退出清理、深浅/系统/高对比/减少动效、900×620/1180×800/高DPI与长错误截图。由王姐办公电脑终验。测试只操作本次WinUI测试窗口，不使用任何旧外窗绑定。

本单不改状态板、WORKLOG、全局/成员记忆；交接事实留本文件及交付文件。token 未采集时如实写未采集。
