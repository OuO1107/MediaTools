# 静态审计排序与回传判据（首轮，无根因定论）

- 时间：2026-11-29 16:36 +08:00。
- 基线：`748fa53`；重点核查 `2892249`、`4d9c98b` 的启动可达部分。
- 重要限制：本机不能运行 WinUI；尚未取得“已亲测、对原闪退红/绿”的反馈回路。本轮按任务书明确许可先插桩和静态排序，未进入凭候选修业务的阶段。
- `2892249` 里 App/MainWindow/若干业务件显示整件新增，因为此前文件未跟踪。不能把 `git added` 等同于“00:44 正常包不含此实现”。当前没有旧正常包与源码的一一映射。

## 当前启动链

`App 类型初始化/字段构造 → App.InitializeComponent → 设置读取（失败转只读） → OnLaunched → AccentResources → 首次 ApplyTheme → MainWindow.InitializeComponent → 原生标题栏 → BossKeyController → 默认选择收卡台 → Frame.Navigate/IngestPage 构造/OnNavigatedTo → SetIcon → 外观事件订阅 → 托盘构造（同步异常有 catch） → 第二次 ApplyTheme → Hide/Activate → AppLog → OnLaunched 返回 → 首次 Loaded/后续回调`。

**Loaded 与 Activated 的实际到达次序以真机日志为准，不凭静态图写死。** `Frame.Navigated` 也不等于页面 Loaded 或已经呈现在屏幕上。

## 排序（全部待真机，非概率结论）

| 排名 | 候选/静态依据 | 如果是它，应该看到什么 | 排除/降级判据 |
| --- | --- | --- | --- |
| 1 | 新增强调色资源与系统取色。`AccentResources.cs:15–25` 创建三个字典/UISettings；`:28–83` 取色并写资源。首次发生在主窗前，类内无 catch。未发现必然非法操作。 | `App.AccentResources.begin` 后没有 `.end`，或 `App.ApplyTheme.before-window.begin` 后出现异常，堆栈指向该类/资源/API。 | 两阶段均 `.end`，进入 `MainWindow.ctor.begin`：排除其同步初始化是当次中断点。后续主题回调仍需看异常。 |
| 2 | 主窗 XAML／首次收卡台。MainWindow 初始化和默认页选择在 Activate 前；Frame 将构造与导航错误转交 WinUI。收卡台构造含 XAML、服务路径、选项同步。 | `MainWindow.InitializeComponent` / `MainWindow.FirstNavigation` / `Frame.Navigate page=...IngestPage` / `IngestPage.InitializeComponent` 某一步只有 begin 或 `.throw`；Frame.NavigationFailed/WinUI 原异常给具体内层。 | `.end`、`Frame.Navigated`、`MainWindow.ctor.end` 连续出现：排除这些同步阶段；仍不保证 Loaded 后无异常。 |
| 3 | MainWindow 同步构造 BossKeyController。`BossKeyController.cs:25–43 → BossKeyPreferences.cs:100–121` 读配置；路径组合在内部 catch 外。文件/JSON/校验常见错误已有兜底。 | `MainWindow.BossKeyController.begin` 后无 end，异常指向 Preferences/路径/API。 | `.end` 可排除同步构造。`WatchAsync` 首次延迟 1 秒；未主动启动 helper 时 `_process=null`/`Connected=false`，见 `BossKeyController.cs:189–226`。不能把原生恢复链凭空排前。 |
| 4 | 托盘、图标、激活及后续 UI 回调。`TrayApplicationIcon.cs:24–42` 有原生对象；整个 new 被 App 原 catch 保护。SetIcon、第二次 ApplyTheme、激活和日志在其外。 | `App.TrayApplicationIcon.throw` 后 `App.RuntimeFailure` 应继续启动；若之后再失败，用 `App.SetIcon`、`App.ApplyTheme.before-activate`、`App.Activate`、`App.StartupAppLog` 与 UnhandledException 区分。 | 托盘同步异常本身不等于致命异常。后续回调不在同步 catch 保证内。出现 `App.StartHidden.end` 且进程未退出只解释后台运行，不能解释 0xC000027B。 |
| 5 | App 类之前的启动引导、程序集加载/依赖或 App 基类原生初始化。App 当前也在字段阶段创建系统对象，探针保留原顺序并包住它们。 | 若进入托管 App，至少应见 `App.static.begin`，之后可分 UISettings/AccessibilitySettings、App XAML；两个候选目录均无本轮日志则边界尚未到达或落盘失败。 | 无日志不能单独证明“bootstrap 出错”，还需确认正确 exe/dll、时间/PID、目录权限/备用目录。必要时需 Windows 原生调试/转储，非本机能定。 |

## 已降级的方向与围栏

- 全新设置仍崩为任务书提供的对照；未在本机会话复测。主设置读取异常原本转只读，不把“设置迁移”当首要结论。
- `StartupRegistration` 的 COM/计划任务实际调用在设置页事件 `SettingsPage.xaml.cs:136–146`，未见默认启动自动执行；不修改自启注册。
- `BossKeyNative` / `BossKeySession` 实例化在 helper 入口 `BossKeyAgentLoop.cs:29–30`，不是 MainWindow 的 Controller 构造；不动恢复/ACL/友元授权。
- `4d9c98b` 的 `SorterService` 报告命名只在整理报告落盘触发；`SorterPage` 的补刷新在扫描收尾。不在默认收卡台启动的已识别同步调用链上；未修改它们。
- `748fa53` 只改现有 friend metadata；不改可见性/友元，不猜它是运行时致因。
- Ingest 的选项 Toggled 处理在 `IngestPage.xaml.cs:194` 已有 `_settings is null` 守卫；没有以“XAML 回调必然空引用”为由盲加补丁。只在构造插桩，校验与业务逻辑未改。

## 观察点的边界

- AppDomain/TaskScheduler/WinUI 事件不保证能收下所有原生 stowed/fail-fast；没有堆栈不等于没有异常。
- 没有订阅全局 FirstChanceException，避免把正常已处理异常灌成主因。
- 日志器不吞业务异常；`.Create/.Run` 原样重抛，Frame/WinUI 不设 Handled，TaskScheduler 不 SetObserved。两处文件目录都不可写时仅 Debug，仍可能没有文件。
- `ProcessExit` 的 `Environment.ExitCode` 是托管观测值，不替代外部启动器拿到的真实退出码。以 Collect 脚本 `exit_code_signed/hex` 为准。

## 证据

- `relevant-commits.txt`、`codegraph-startup.txt`、`baseline-sha256.txt`。
- `winui/backups/tid-xc-winui-startcrash-1129/BACKUP-MANIFEST.json`。
- `verify-first.log` / `verify-20261129-163135-684616/report.json`：分程序集 csc 与日志器夹具通过；非原 WinUI 崩溃复现。
- 官方 API 查询：Context7 微软 Windows App SDK 文档（2026-11-29，库无 2.7 索引返回当前版）；事件语义再以本地固定 2.7.0 `Microsoft.WinUI.dll` 的真实引用 csc 核对。
