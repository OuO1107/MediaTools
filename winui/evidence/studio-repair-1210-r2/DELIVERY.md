# Studio 净机修复第 2 轮 · 交付（2026-12-10）

- 任务：`studio-repair-1210-r2`（短名 `Studio修C`）
- 基线：`feat/studio-ui-refactor @ 35c4509`
- 当前结论：105836（去噪点层）在 MTQA **仍未通过**，噪点线排除。按约定进入下一轮：
  把 `CommandOverlay` 的 `AcrylicBrush` 换成实色（唯一视觉变量），同时给应用加窗口状态探针，
  用 MTQA 自己报出的 `visible/iconic/DWMWA_CLOAKED/style/rect` 判断 `MainWindowHandle=0`
  是句柄怪癖还是窗口仍被 cloak/隐藏。

## 一、MTQA 对 105836 的复验（王姐 2026-12-10 11:15）

- 应用日志 11:15:38.822 `窗口装饰：噪点层已禁用`；StartupDiagnostics：
  `Studio.Backdrop.solid` → `Studio.Noise.disabled` → cloak → ShellLoaded → `first-frame`；
  无 timeout / reattach。
- 单实例 WinUI pid 6952；包 771 文件 / 574,631,853 B；模块归属、启动方式、环境变量都一致。
- PrintWindow ok=True，内容区非白 **2.72%**、标题区 1.88%；抓图与 101707 空白图 **sha256 相同**。
- 截图：`D:\muse\MediaTools-qa-baseline\evidence\screenshots\20261210\HEAD-05-retestC3-20261210.png`。
- 诊断全文：`D:\muse\MediaTools-qa-baseline\guest-diag-r2.log`（11:18:52 段）。

## 二、本轮改动

视觉变量只动一个：`CommandOverlay` 的 `AcrylicBrush` 改为无合成依赖的实色画刷：

```xml
<Grid.Background><SolidColorBrush Color="{ThemeResource StudioOverlayTintColor}" Opacity="0.55" /></Grid.Background>
```

同时给 `FirstFramePresenter` 加窗口状态探针（非行为改动）：

- 记录真实 `SetCloak(false)` 结果和 `DWMWA_CLOAKED`；
- 记录 `HWND / root / owner / IsWindowVisible / IsIconic / style / exStyle / windowRect / clientSize`；
- 在 `first-frame`、`first-frame+1s`、`timeout`、`reattach` 各落一条应用日志。

Mica 与噪点层继续保持上一版的移除状态，不回退。

## 三、复现条件与方法

- 失败现场：MTQA（Win11 26300 / Hyper-V Video / 无独显 / 4 vCPU 8 GB），
  计划任务 `MTVerify2-RetestC3`（qa / Highest / 无参数）；空白像素 2.72%。
- 开发对照：`StudioReproR2`（Win11 26300 / Hyper-V Video / 无独显 / 2 vCPU 4 GB）；
  同包正常；最小 WinUI 窗同机 49.03%。开发 VM 不能复现空白，定位以 MTQA 现场为准。
- 取证：同一套 `vm/run-studio-test.ps1` + `analyze_capture.py`；窗口状态由应用自己写进
  `%APPDATA%\MediaTools\logs\2026-12-10.log`。

## 四、构建、出包、开发 VM 验证

| 项 | 结果 | 证据 |
| --- | --- | --- |
| Release Rebuild | **0 警告 0 错误** | `build-r2-acrylic-off.log` |
| 新对照包 | `dist/studio-clean-20261210-112427`，**771 文件 / 574,630,911 B** | `package-r2-acrylic-off.log`、`build-report.txt` |
| 旧包 | `074446` / `101707` / `105836` 均保留未覆盖 | dist 目录 |
| 开发 VM | `Studio.Overlay.solid` + `first-frame`；内容区 **62.18%** | `vm/guest-evidence/run-112427/` |

开发 VM 的应用日志关键读数：

```text
窗口装饰：CommandOverlay 改用实色（Acrylic 已移除）
首帧已显示：解除cloak=ok DWM_CLOAKED=0
窗口状态[first-frame] hwnd=0x302BE root=0x302BE owner=0x0 visible=True iconic=False cloaked=0 style=0x14CF0000 ex=0x100 rect=40,40,940,690 client=884x642
窗口状态[first-frame+1s] ... visible=True iconic=False cloaked=0 ...
```

## 五、请王姐复验 112427

1. 取 `dist/studio-clean-20261210-112427\` 整个目录，拷到 MTQA，按原计划任务启动。
2. 预期应用日志新增 `窗口装饰：CommandOverlay 改用实色（Acrylic 已移除）`，以及
   `窗口状态[first-frame] ...` / `[first-frame+1s] ...` 两条。
3. 请把这四条读数原样回传：`visible=`、`iconic=`、`cloaked=`、`style=`/`ex=`、`rect=`/`client=`。
   - 若 `visible=True iconic=False cloaked=0` 且窗口仍纯白：`MainWindowHandle=0` 是 WinUI 句柄怪癖，
     继续查其它根级合成元素/页面呈现；
   - 若 `visible=False` 或 `cloaked!=0`：说明窗口仍被 cloak/隐藏，下一轮直接修 uncloak/显示链。
4. 若仍空白，请同时回传 StartupDiagnostics、应用日志全文和新截图。

## 六、状态

- 应用源码改动只在 `winui/src/MediaTools.WinUI`；对照提交 `c0a7d60`，已推
  `origin/feat/studio-ui-refactor`；**未合主线、未删分支**。
- MTQA、`baseline-win11-ready`、脏样本原件、旧包均未触碰。
- 开发复现 VM 已打检查点并关机。
- R2 对照交付信：已发，key `letters/20261210T032839Z-zcode-home-Studio-C.txt`（HTTP 200）。
