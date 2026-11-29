# 启动闪退定位 · 首轮采证包

时间：2026-11-29 16:43 +08:00。任务 `tid-xc-winui-startcrash-1129`。

**当前只有插桩，没有已坐实的根因或业务修复。** 本地不构建 WinUI、不把 csc 通过等同真机启动通过。

## 王姐在家里 PC 怎么复跑

1. 按既有流程把本轮提交带到 `D:\muse\MediaTools`，保留完整构建输出目录，按原命令构建。不要只复制 exe、不要从旧目录双击，不改 SDK/友元授权/设置/启动参数，不提权运行 UI。
2. 先手动退出同名旧进程。普通权限 PowerShell 切到 `D:\muse\MediaTools\winui`，执行同一条采证命令：

```powershell
powershell -NoProfile -File .\evidence\tid-xc-winui-startcrash-1129\Collect-StartupCrash.ps1 -ExePath .\src\MediaTools.WinUI\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\MediaTools.WinUI.exe
```

- 实际产物路径若不同，只替换 `-ExePath`；不要猜路径后从旧包启动。
- 脚本只观察 10 秒，**不构建、不改设置、不清日志、不杀进程、不自动验证五页**。VM 没有 PowerShell，采证脚本本身尚未 Windows 运行。
- 若脚本被既有执行策略拒绝或采证本身报错，保留原报错回传；不要改策略绕过。本轮插桩仍可直接双击 exe 后按下节手工取日志。
- 输出 `FAIL_PROCESS_EXITED` 表示 10 秒内退出；真实退出码见 `result.json`，预期能核到原症状 `0xC000027B`。`FAIL_NO_MAIN_WINDOW` 仅代表观察期末没有主窗口句柄，仍要区分正常隐藏/其他原因。
- `WINDOW_OBSERVED_NAVIGATION_PENDING` 只证明进程在观察期末存活且有窗口句柄，**不证明窗口可见、五页可用或后续稳定**。人工看主窗，逐页点击「收卡台／素材整理／时间线转换／老板键／设置」，各截图并确认无异常退出。
- 脚本复制的是第 10 秒日志快照。若之后人工完成五页导航/正常退出，请再从下列源目录取该 PID 原日志，另存 `post-navigation-*`，不要仅回传早先快照；截图一并回传。

## 回传清单（请不要只回“还是闪退”）

1. 新的 **构建成功全文日志**（含结尾 RC=0），不是 VM 现有 `build-final-1129.log`。该副本是前一轮 CS1061 失败记录。
2. 采证输出目录 `winui\artifacts\tid-xc-winui-startcrash-1129\run-*\` 全部文件：`result.json`、`local-startup-*` / `temp-startup-*`。JSON 含 exe 与四个 dll 的 SHA-256、PID、北京时间、真实退出码。
3. 两个源目录本轮新增日志；若都没有，明确写“两个目录均无该 PID 日志”：
   - `%LOCALAPPDATA%\MediaTools.WinUI\StartupDiagnostics\startup-*-p<PID>.log`
   - `%TEMP%\MediaTools.WinUI-StartupDiagnostics\startup-*-p<PID>.log`
4. 现象：直接启动还是经快捷方式、有无窗口/托盘、出现/退出大致时刻。保留原有设置状态；若另做新设置对照，请标明是哪一轮，不混文件。
5. 若窗口出现：五页截图与操作结论、导航后最终日志；若设置为启动隐藏，说明进程是否仍在运行，不把隐藏当异常退出。
6. 如方便提供 00:44 正常旧包的 exe/dll 校验和与打包时源码清单，供后续精确差分；不为此覆盖旧包，也不用现在先试猜测性回滚。

如果新包仍闪退，依据最后一个 `.begin/.end/.throw` 与异常内层堆栈再做②坐实和③最小修复。没有捕获到原生异常时，下一步由王姐用 Windows 调试/转储补证；本机不根据退出码猜病因。

## 本地证据与复跑

```sh
python3 -I winui/evidence/tid-xc-winui-startcrash-1129/verify_startup_probe.py
```

- `verify-sealed.log` / `verify-20261129-164919-034644/report.json`：Shared、Services、Windows、WinUI **分程序集真实引用 csc** RC=0；生产日志类抽取 csc RC=0；五轮日志器夹具 PASS（normal 两轮、fallback、blocked、fatal）。
- fatal 夹具故意抛 `.NET InvalidOperationException`，退出 -6、原文已落盘；这不是原 Windows stowed exception 的复现。VM 已禁 core，不改系统设置。
- csc 使用已有固定 2.7.0 WinUI 及托盘 DLL，原有 1701/1702 兼容引用警告口径不变；用生成的真实类型字段检查 C#，**未跑 XAML 编译器、资源解析、MSBuild 部署或 Windows 运行时**。
- `STATIC-AUDIT.md`：五项排序、同步可达链、每条证伪判据。
- `PROBE-DESIGN.md`：使用方式和日志器接口。
- `WORK-NOTES.md`：状态、旧日志不匹配、逐次结果、围栏及接续要求。
- `winui/backups/tid-xc-winui-startcrash-1129/BACKUP-MANIFEST.json`：三件改前原件校验和。

## 临时性与清理

仅改 App.xaml.cs、MainWindow.xaml.cs 和 IngestPage 构造；未改页面视觉/XAML、成员可见性、友元授权、Ingest 校验、SorterService 报告命名。探针前缀 `[DEBUG-tid-xc-winui-startcrash-1129]`。因本轮就是待回传的采证轮，探针暂留；真机坐实并验证最小修复后再清理。日志不会自动上传或删除。
