# Studio 净机修复第 2 轮 · 交付（2026-12-10）

- 任务：`studio-repair-1210-r2`（短名 `Studio修C`）
- 基线：`feat/studio-ui-refactor @ 35c4509`（第 1 轮交付，未合主线）
- 结论：定位到**窗口级 Mica/SystemBackdrop 接管内容岛目标**。空白运行首帧已出、UIA 树/时间码都活，
  但 DWM 只画了 backdrop 的白色兜底，内容像素不上屏；最小 WinUI 窗同机正常。已移除
  `SystemBackdrop`/Mica，统一走应用自己的纯色外壳，并出新包。开发复现 VM 已验证正常，
  MTQA 干净机复验由王姐做。

## 一、定位（依据王姐补的七项诊断）

三份空白运行（p10440 / p5312 / p11668）的 `StartupDiagnostics` 都到了 `Studio.Present.first-frame`：
`cloak` → `ShellLoaded` → `first-frame`，无 `timeout` / `reattach` / `Studio.Backdrop.attach` 错误，
无 `Frame.NavigationFailed`。UIA 全树显示根窗 `1024x720`、内容岛桥、标题栏、首页 ScrollViewer
都有真实矩形，时间码 `10:01:05:01` 仍在走。模块归属、OS build 26300、包 771 文件 /
574,634,530 B、启动方式均与开发复现 VM 一致；最小 WinUI 窗同机内容区非白 **49.03%**。

因此排除：没出帧、布局坏、模块/系统运行库混用、包缺损、整机合成坏。
剩下的差异是本应用自己的**窗口级合成层**：`ShellBackdrop` 在窗口构造期把 `MicaController`
挂到内容岛目标。第 1 轮只捕获了 Mica 异常；这次没有异常，属于“挂上了但静默盖住内容岛”的路径：
UI 线程继续出帧、UIA 继续更新，DWM 呈现的却是 backdrop 的白色兜底，于是窗口纯白。

## 二、复现条件与方法

- 失败现场：MTQA 活机（Win11 26300 / Microsoft Hyper-V Video / 无独显 / 4 vCPU 8 GB），
  包 `C:\MTVerify\app`，计划任务 `MTVerify2-RetestC`（qa / Highest / 无参数），
  三空白运行均 `first-frame`，同口径内容区非白 **2.54%**。
- 开发对照：本项目自建 `StudioReproR2`（Win11 26300 / Hyper-V Video / 无独显 / 2 vCPU 4 GB），
  同包正常 `first-frame`、PrintWindow 内容区 **77.8%**；这是“同包同系统但开发 VM 不复现”的对照，
  说明不能只靠开发机；定位以 MTQA 诊断为准。
- 平台对照：同机最小 WinUI 窗（520 文件 / 245,172,876 B）正常渲染，内容区 **49.03%**；
  说明不是整机 DWM/合成坏，是本应用路径。
- 复现/取证工具：`vm/run-studio-test.ps1`（起窗口 + PrintWindow + 屏幕截图 + StartupDiagnostics）、
  `vm/run-test-in-guest.ps1`（guest 交互会话计划任务）、`vm/check-modules.ps1`（模块归属）、
  `vm/analyze_capture.py`（同口径非白像素）。

## 三、改动

1. `MainWindow.ConfigureBackdrop`：不再创建/赋值任何 `SystemBackdrop`，固定
   `SystemBackdrop = null`，`ShellRoot.Background = StudioWindowBrush`，启动即写
   `Studio.Backdrop.solid` 和应用日志“窗口表面：纯色（Mica/SystemBackdrop 已禁用）”。
2. 删除 `ShellBackdrop.cs`；移除 `MainWindow` 的 `_backdrop`、`SyncBackdropTheme()`、
   `App.ApplyTheme`/主题切换里的 Mica 同步调用。
3. `FirstFramePresenter` 把 `first-frame` / `timeout` / `reattach` 同时写进应用日志
   （`%APPDATA%\MediaTools\logs\yyyy-MM-dd.log`），下一次干净机复验不需要再翻 StartupDiagnostics
   才能判断是否出帧。
4. 不动老板键协议、计划任务、页面业务、设置格式；A/B 两条不回炉。

## 四、构建、出包、验证

| 项 | 结果 | 证据 |
| --- | --- | --- |
| Release 全解决方案 Rebuild | **0 警告 0 错误** | `winui/evidence/studio-repair-1210-r2/build-r2.log` |
| 新自包含包 | `dist/studio-clean-20261210-101707`，最终 **771 文件 / 574,632,994 B**（547.9 MiB；脚本统计 769 个后再加 `SHA256SUMS.txt`/`build-report.txt` 两个报告） | `package-r2.log`、`build-report.txt` |
| 包内门禁 | 5 个 FFmpeg DLL / orientation.onnx / bosskey-agent coreclr / 图标 / 主程序 + pri/xbf 全过；旧包 074446 未覆盖 | `package-r2.log` |
| 开发复现 VM 验证 | 新包 `Studio.Backdrop.solid` → `first-frame`；PrintWindow 内容区 **77.79%**；应用日志有“窗口表面：纯色…”和“首帧已显示…” | `vm/guest-evidence/run-101707/` |

## 五、请王姐复验

1. 取 `dist/studio-clean-20261210-101707\` **整个目录**，拷到 MTQA 任意路径，双击/按原计划任务启动。
2. 预期应用日志（`%APPDATA%\MediaTools\logs\2026-12-10.log`）新增：
   `窗口表面：纯色（Mica/SystemBackdrop 已禁用）` 和 `首帧已显示：窗口已解除 cloak。`
3. 预期窗口正常显示首页；PrintWindow 内容区非白应接近开发 VM 的 77% 量级，不再是 2.5%。
4. 若仍空白，请回传这次的 `StartupDiagnostics`、应用日志、截图和进程模块清单；
   下一步怀疑对象是 `NoiseLayer` 的 12 张 256×256 噪点瓦片（UIA 全树里它们正好铺满整窗），
   会再做“去噪点层”的对照包。

## 六、边界与状态

- 应用源码改动只在 `winui/src/MediaTools.WinUI`；修复提交 `3199899`，已推
  `origin/feat/studio-ui-refactor`，**未合主线、未删分支**。
- MTQA、`baseline-win11-ready`、脏样本原件、旧包 074446 均未触碰。
- 开发复现 VM 已打检查点 `baseline-repro-074446`；新包验证后可关机保留。
- R2 修复交付信：已发，key `letters/20261210T022311Z-zcode-home-Studio-C.txt`（HTTP 200）。
