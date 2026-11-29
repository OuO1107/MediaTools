# 启动闪退定位 · 首轮交付

- FLEET-TASK-ID：`tid-xc-winui-startcrash-1129`
- 时间：2026-11-29 16:47 +08:00（Asia/Shanghai）。
- **状态：首轮插桩已改并本地验证；整单卡在②真机复现/坐实，未报修好。**
- 板行 1131 仍「已接活」（16:38 核）。状态板不在本单可写范围，未越界改；请王姐侧更新为「卡住：等家里 PC 启动日志」，首轮插桩可单独验收。
- 成果：`~/workspace/fish/wt-mediatools-winui`，分支 `feat/winui-1127`，起点 `748fa53`；本地提交与最终核对信息交件时补齐。不推送、不合并。

## ① 定位：当前结论与证据

**根因尚未坐实。** `0xC000027B` 不能单独指认设置、老板键或托盘。没有静态发现必然错误，因此本轮不盲改业务。

首轮候选按标记排查：
1. 强调色资源构造／首次 Apply：在主窗前执行，新资源写入缺少可见故障证据。
2. 主窗 XAML／首次收卡台导航：主窗、Frame、页面构造分别留 begin/end/throw。
3. BossKeyController 配置构造：同步可达；常见坏配置已兜底。原生恢复链不在默认启动同步路径上。
4. 托盘／激活／后续 UI 回调：同步托盘失败已有 catch，需原异常判断后续链。
5. App 之前的引导／运行时／产物来源：两个目录都无本轮日志时才进一步核查；仍须排除目录不可写，不以无文件直接定病因。

详细可达链、排序依据和逐条证伪判据：`winui/evidence/tid-xc-winui-startcrash-1129/STATIC-AUDIT.md`。

**发现证据错配：** VM 的 `~/workspace/fish/build-final-1129.log:40–48` 仍是友元修复前两项 CS1061 失败记录，不是本次成功日志。任务书提供的 `BUILD_RC=0` 暂按现场回报引用；请另回传新的成功全文。

`2892249` 将多件原先未跟踪文件纳入 git。“该提交新增”不等于“00:44 正常包没有此代码”；旧包源码尚未精确映射，不能据此假称已完成二分。

## ② 复现／坐实：需要家里 PC 回传

本机没有 Windows SDK/WinUI 运行环境，**未运行 exe，未亲手复现原闪退**。任务书已允许首轮交插桩，本轮到此等待 Windows 证据，不假称复现完成。

普通权限 PowerShell，在 `D:\muse\MediaTools\winui` 按原流程构建后，用同一命令首轮/修复后复跑：

```powershell
powershell -NoProfile -File .\evidence\tid-xc-winui-startcrash-1129\Collect-StartupCrash.ps1 -ExePath .\src\MediaTools.WinUI\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\MediaTools.WinUI.exe
```

采证脚本只观察 10 秒，记录真实退出码与主窗口句柄，收该 PID 日志；不构建、不改设置、不杀进程。**VM 无 PowerShell，脚本仅静态审阅，Windows 首跑未验。** 若策略拒绝/脚本出错，回传原错，不改策略；可直接运行 exe 手工取日志。

请回传：
- 新的构建成功全文及最终 RC；采证输出 `winui\artifacts\tid-xc-winui-startcrash-1129\run-*\` 全部文件，内含 exe/dll SHA-256、PID、时间、退出码。
- `%LOCALAPPDATA%\MediaTools.WinUI\StartupDiagnostics\startup-*-p<PID>.log`。
- `%TEMP%\MediaTools.WinUI-StartupDiagnostics\startup-*-p<PID>.log`；两处均无文件也明确回报。
- 有无主窗口／托盘、启动方式与退出时刻。若能启动，人工点五页并截图，再取导航结束后的该 PID 最终原日志（脚本早先复制的是十秒快照）。
- 若可取得，保留 00:44 旧正常包及 exe/dll 校验和、源码清单，勿覆盖旧包。

脚本窗口句柄检查通过只报 `WINDOW_OBSERVED_NAVIGATION_PENDING`，不是五页验收。完整回传说明在同目录 `README.md`。

## ③ 修复：本轮范围及验证层级

**业务根因修复未做。已做的是诊断插桩，160 行新增／31 行删除，生产仅三件：**
- `winui/src/MediaTools.WinUI/App.xaml.cs:28`：App 静态/实例、系统对象、设置、强调色、主窗、图标、托盘、激活、AppLog 分步落盘；WinUI/AppDomain/TaskScheduler 异常原文；同文件 `:141` 为临时日志器。
- `winui/src/MediaTools.WinUI/MainWindow.xaml.cs:24`：主窗初始化、标题栏、BossKeyController、首次导航、Frame 成功/失败、Loaded/Activated。
- `winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs:40`：仅构造中的 XAML/服务/选项/预览/控件边界。构造外逐字不变，未动校验流程。

不设 Handled/Observed，不吞业务异常，包装后仍原异常重抛；日志器不依赖 AppLog，首选目录失败退 TEMP，两处都失败不影响原业务结果。前缀 `[DEBUG-tid-xc-winui-startcrash-1129]` 便于最终清理；本轮等采证，暂保留。

未改成员可见性／748fa53 友元授权、Ingest 校验、SorterService 报告命名及扫描修复；原 `.gitignore` 改动与既有未跟踪文件未动，`.deja` 未作门禁。

### 已亲测的本地证据

命令：

```sh
python3 -I winui/evidence/tid-xc-winui-startcrash-1129/verify_startup_probe.py
```

最终 RC=0：
- Shared、Services、Windows、WinUI 四个**分程序集真实引用 csc** 均 RC=0；保留程序集边界，不将全部源码塞一程序集躲过跨程序集错误。
- 抽取生产日志类 csc RC=0。五轮日志器夹具 PASS：正常两次、首选阻断退 TEMP、双目录均阻断、故意未处理异常。
- 故意致命夹具 RC=-6 为预期，原异常原文已落盘；**不是原 Windows 0xC000027B 复现**。
- Python AST、备份与最终检查源码/引用一致性、围栏核对通过。MainWindow 保留原 CRLF；`git -c core.whitespace=cr-at-eol diff --check` RC=0，未改配置文件。

证据：
- `winui/evidence/tid-xc-winui-startcrash-1129/verify-final.log`
- `winui/evidence/tid-xc-winui-startcrash-1129/verify-20261129-164057-976857/report.json`
- `winui/evidence/tid-xc-winui-startcrash-1129/FINAL-AUDIT.json`
- 三件改前备份及 SHA-256：`winui/backups/tid-xc-winui-startcrash-1129/BACKUP-MANIFEST.json`。

**未验：** PowerShell 采证脚本 Windows 执行、整包 MSBuild/XAML 编译与部署、原闪退红/绿对照、主窗口实显、五页导航及截图。全量构建/真机终验仍归王姐。

## 记忆写回

- 本单新确认：VM 的指定 build 日志是旧失败记录；git 新增不能替代旧正常包源码映射。这些是本单项目证据，已实时写 `WORK-NOTES.md`，不重复抄入长期记忆。
- 全局/成员记忆及 WORKLOG 在本单可写范围外，未越界修改；需王姐侧按需接续归档。无跨项目长期规则新增。

还没合并
