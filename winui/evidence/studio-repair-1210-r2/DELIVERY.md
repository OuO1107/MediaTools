# Studio 净机修复第 2 轮 · 交付（2026-12-10）

- 任务：`studio-repair-1210-r2`（短名 `Studio修C`）
- 基线：`feat/studio-ui-refactor @ 35c4509`
- 当前结论：101707（去 Mica/SystemBackdrop）在 MTQA 复验**仍未通过**；solid/first-frame 都在，
  内容区仍 2.72%。Mica 线排除，按上一版约定进入**去噪点层**对照包 105836。

## 一、MTQA 对 101707 的复验（王姐 2026-12-10 10:50）

- 应用日志有 `窗口表面：纯色（Mica/SystemBackdrop 已禁用）` 和 `首帧已显示：窗口已解除 cloak。`
- StartupDiagnostics：`Studio.Backdrop.solid` → cloak → ShellLoaded → `first-frame`；无 timeout / reattach。
- 单实例 WinUI pid 9836，BossKeyAgent 握手/热键都成功；包 771 文件 / 574,632,994 B，模块归属不变。
- PrintWindow ok=True，**内容区非白 2.72%、标题区 1.88%**，与 074446 的 2.57% 基本一致；
  整窗纯白，仅标题栏三键。截图：
  `D:\muse\MediaTools-qa-baseline\evidence\screenshots\20261210\HEAD-04-retestC2-20261210.png`。
- 诊断全文：`D:\muse\MediaTools-qa-baseline\guest-diag-r2.log`（10:53:24 段）。

## 二、本轮改动：噪点层对照

只动一个变量，验证 `NoiseLayer` 的 12 张 256×256 瓦片是否是内容岛不上屏的触发点：

1. 从 `MainWindow.xaml` 删除 `<Canvas x:Name="NoiseLayer" .../>`。
2. 从 `MainWindow.Visuals.cs` 删除 `_noise`、`_noiseColumns/_noiseRows`、`UpdateNoise()`，
   不再创建任何噪点 `Image` 子元素。
3. 删除 `MainWindow.xaml.cs` / `MainWindow.TitleBar.cs` 里的 `UpdateNoise()` 调用。
4. 启动时同时写 `Studio.Noise.disabled` 和应用日志“窗口装饰：噪点层已禁用”。
5. Mica 线保持上一版的纯色外壳，不回退。

## 三、复现条件与方法

- 失败现场：MTQA（Win11 26300 / Hyper-V Video / 无独显 / 4 vCPU 8 GB），
  计划任务 `MTVerify2-RetestC2`（qa / Highest / 无参数）；空白像素 2.72%。
- 开发对照：`StudioReproR2`（Win11 26300 / Hyper-V Video / 无独显 / 2 vCPU 4 GB），
  同包正常；最小 WinUI 窗同机 49.03%。开发 VM 不能复现空白，定位以 MTQA 现场为准。
- 取证工具：`vm/run-studio-test.ps1`、`vm/run-test-in-guest.ps1`、`vm/check-modules.ps1`、
  `vm/analyze_capture.py`；失败现场与开发对照使用同一套 PrintWindow/像素口径。

## 四、构建、出包、开发 VM 验证

| 项 | 结果 | 证据 |
| --- | --- | --- |
| Release Rebuild | **0 警告 0 错误** | `build-r2-noise-off.log` |
| 新对照包 | `dist/studio-clean-20261210-105836`，**771 文件 / 574,631,853 B** | `package-r2-noise-off.log`、`build-report.txt` |
| 旧包 | `074446`、`101707` 均保留未覆盖 | dist 目录 |
| 开发 VM | `Studio.Noise.disabled` + `first-frame`；PrintWindow 内容区 **62.19%**（去掉噪点纹理后自然低于 77.79%）；应用日志有“窗口装饰：噪点层已禁用” | `vm/guest-evidence/run-105836/` |

## 五、请王姐复验 105836

1. 取 `dist/studio-clean-20261210-105836\` 整个目录，拷到 MTQA，按原计划任务启动。
2. 预期应用日志新增 `窗口装饰：噪点层已禁用`；StartupDiagnostics 有 `Studio.Noise.disabled`。
3. 若窗口正常显示，说明噪点瓦片就是内容岛不上屏的触发点，后续再把噪点以更安全的方式（例如
   内容后面的单层低透明度画刷）加回或直接去掉。
4. 若仍纯白，请回传本次 StartupDiagnostics/应用日志/截图；下一轮同时查 `CommandOverlay` 的
   `AcrylicBrush`（默认 Collapsed，但画刷仍在视觉树里）和 pid 9836 的
   `MainWindowHandle=0`/`DWMWA_CLOAKED` 状态（窗口看得见但句柄为 0，需确认是否 cloak/宿主窗口问题），
   继续做单变量对照。

## 六、状态

- 应用源码改动只在 `winui/src/MediaTools.WinUI`；对照提交 `3db79db`，已推
  `origin/feat/studio-ui-refactor`；**未合主线、未删分支**。
- MTQA、`baseline-win11-ready`、脏样本原件、旧包 074446/101707 均未触碰。
- 开发复现 VM 已打检查点并关机。
- R2 对照交付信：已发，key `letters/20261210T030241Z-zcode-home-Studio-C.txt`（HTTP 200）。
