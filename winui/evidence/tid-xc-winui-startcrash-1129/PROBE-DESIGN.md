# 首轮探针用法与设计

时间：2026-11-29 16:25 +08:00。任务书已明确授权本轮启动路径插桩；不是新业务模块。

## 从用法倒推

1. 王姐把本地提交带到家里 PC，按原有流程构建；不更换 SDK/包、不清设置、不改为管理员启动。
2. 用同一个 exe 直接启动。探针不需要命令行开关；不读配置，不依赖 AppLog。
3. 每个进程写一个 `startup-<北京时间>-p<PID>.log`：
   - 首选 `%LOCALAPPDATA%\MediaTools.WinUI\StartupDiagnostics\`；
   - 首选落盘失败才退 `%TEMP%\MediaTools.WinUI-StartupDiagnostics\`。
4. 标记格式含固定前缀 `[DEBUG-tid-xc-winui-startcrash-1129]`、北京时间、PID、托管线程号、阶段。先写 `.begin`，完成才写 `.end`。异常含原始类型、HRESULT、ToString（含 inner/stack），不写设置内容、命令行或环境变量全集。
5. 回传两个候选目录本轮新文件、exe/dll 校验和、退出码、主窗是否出现；无文件也要明确报告“两个目录均无本轮文件”，不能推断为业务根因。
6. 若能启动，依次导航五页；Frame 开始/成功/失败、ShellRoot.Loaded/Activated 标记帮助核对，但不能代替截图与实显终验。

## 核心签名

全部放在已允许的 `App.xaml.cs` 内，不新增生产源文件：

```csharp
internal static class StartupTrace
{
    internal static void Install();
    internal static void Mark(string stage);
    internal static void Failure(string stage, Exception? error, string? detail = null);
    internal static T Create<T>(string stage, Func<T> create);
    internal static void Run(string stage, Action action);
}
```

- `App` 静态构造安装 AppDomain/TaskScheduler 未处理异常与退出观察；实例构造尽早订阅 WinUI UnhandledException。原有 UISettings/AccessibilitySettings 字段初始化顺序不变，只用 Create 包住以记录构造异常。
- `Create/Run` 只记边界与原异常，再 `throw;`，不改变异常结果。WinUI/Frame 事件不设 `Handled`，TaskScheduler 不设 `Observed`。
- 文件写入以 .NET File.AppendAllText 每条打开/写入/关闭；同进程 lock 串行、不同进程独立文件。日志失败输出 Debug，不允许诊断本身使启动失败；备选文件注明首选落盘错误。
- MainWindow 覆盖 XAML、标题栏、BossKeyController 构造、默认页选择与 Frame 导航。IngestPage 只改构造中标记，不改校验和业务处理。
- 本轮结束仍保留明确打标的临时插桩，等根因被真机坐实后在最终修复轮移除；不能在尚未收证时按通用清理规则先删掉。

## 验证层级

- 本地：真实固定 WinUI DLL 引用 csc（仅改动启动文件及所需类型声明/已编译业务程序集）；日志器脱离 UI 的隔离写入、异常原文、原异常重抛、备选目录、双路径失败不抛出等冒烟。
- 真机：只有王姐 Windows 构建并运行才可确认这次闪退；本地不运行整包 build，不宣称已修复。
