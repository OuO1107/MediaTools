# Studio 净机修复第 2 轮 · 工作记录（2026-12-10）

任务：`studio-repair-1210-r2` · 短名：`Studio修C`
基线：`feat/studio-ui-refactor @ 35c4509`（第 1 轮交付，未合主线）
工作目录：`D:\muse\MediaTools-studio-ui`
本记录只写本单新增事实；第 1 轮结论见 `winui/evidence/studio-repair-1210/DELIVERY.md` 与 `WORKLOG.md`。

## 一、动第一笔代码前的受查面（CodeGraph 留痕）

本机仍未安装 CodeGraph CLI，也没有挂载 CodeGraph 查询工具；本轮沿用第 1 轮的等价口径：
用工作区全文索引查询调用关系与影响面，查询原文和命中写入
`winui/evidence/studio-repair-1210-r2/codegraph-queries.txt`。

| 查询原文 | 命中要点 |
| --- | --- |
| `rg -n "FirstFramePresenter|CompositionTarget\.Rendering|DwmSetWindowAttribute|DWMWA_CLOAK|BeforeShow|AfterShow" winui/src` | 首显链只有 `MainWindow.Startup.cs:16/47` 调 `BeforeShow/AfterShow`；`FirstFramePresenter.cs:58` 订阅 `CompositionTarget.Rendering`；`:51` cloak、`:70` first-frame、`:79` timeout、`:93` reattach。窗口内容能否显示被这条链直接控制。 |
| `rg -n "ShellBackdrop|MicaController|SystemBackdrop|IsSupported|IsRemoteSession" winui/src` | 唯一窗口背景路径：`MainWindow.xaml.cs:73-111 ConfigureBackdrop/OnShellLoaded`；`ShellBackdrop.cs:28-46 OnTargetConnected` 内 `new MicaController` + `AddSystemBackdropTarget`；远程会话跳过 Mica，但没有“无硬件 GPU”判定。 |
| `rg -n "CompositionEngine|TrySetProcessEngine|DISABLE_XAML_GENERATED_MAIN|static void Main|Application\.Start" winui/src winui/Directory.Build.props winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj` | **零命中**。当前入口是 WinUI 生成的 Main，没有在 XAML 初始化前选择 Composition Engine 的位置。 |
| `rg -n "HardwareAccelerationProbe|D3D11CreateDevice|CanvasDevice|GetSharedDevice|ForceSoftwareRenderer|GpuAccelerationEnabled" winui/src` | `Win2D/HardwareAccelerationProbe.cs` 已能探测 `CanvasDevice.GetSharedDevice()` + `D3D11CreateDevice(Hardware)`；但只服务 Win2D/ONNX 的软件渲染开关，不参与 XAML 内容岛。`CanvasAcceleration.ForceSoftwareRenderer` 只影响 Win2D Canvas。 |
| `rg -n "OnLaunched|new App\(\)|StartupTrace|ShowAtStartup|ConfigureBackdrop" winui/src/MediaTools.WinUI` | 启动顺序：`App.OnLaunched` → `new MainWindow()`（构造期 `ConfigureBackdrop` + `FirstFramePresenter`）→ `ShowAtStartup`（cloak/Activate/AfterShow）→ `ShellRoot.Loaded`。XAML 初始化前没有可插手的进程级入口。 |

**影响面结论**：本轮只碰首显呈现链（`FirstFramePresenter`、`ShellBackdrop`、`ConfigureBackdrop`）
和必要的启动入口；不碰老板键协议、计划任务、页面业务、数据/设置格式。第 1 轮的 A/B 两条
（自包含裸启动、老板键握手）除非被 C 的改动直接牵连，否则不回炉。

## 二、开发侧复现“无独显”条件

### 2.1 先排除的两种轻量办法

| 办法 | 操作 | 结果 |
| --- | --- | --- |
| 按 dxcpl 的 per-app 口径强制 WARP | 在 `HKCU\Software\Microsoft\Direct3D\Application0` 写 `Name=<exe 全路径>`、`Size=<exe 字节>`、`D3DBehaviors=...ForceWARP=1...`、`ForceWARP=1` | 应用仍出首帧、仍渲染（`repro-warp-before*`）。该口径对 WinUI 2.7 的合成设备不生效或不覆盖 DWM 合成。 |
| 按 D3D 运行时的 `SoftwareOnly` 口径强制软件渲染 | 临时写 `HKCU\Software\Microsoft\Direct3D\Drivers\SoftwareOnly=1`，跑完立即还原 | 应用仍出首帧、仍渲染（`repro-softwareonly`）。只让应用侧 D3D 走软件，DWM 仍用独显合成，和 VM 的“整机无独显”不是同一条件。 |

两种办法都在跑完后还原了注册表；`Application0` 已删除，`SoftwareOnly` 已恢复原值。

### 2.2 自建 Hyper-V 复现机

按派单允许的“自建 Hyper-V 虚拟机”方式，本单新建独立 VM `StudioReproR2`：

- 位置：`winui/evidence/studio-repair-1210-r2/vm/`（本项目目录内）。
- 配置：Gen2、2 vCPU、4 GB 固定内存、64 GB 动态 VHDX、无网络适配器、Secure Boot 关闭。
- 安装源：`D:\muse\MediaTools-qa-baseline\installers\Win11_Chinese_Simplified_x64.iso`（只读挂载）。
- 无人值守：把 QA 的 `answer-autounattend.iso` **复制**到本项目目录后只读挂载；原 answer ISO
  与 MTQA 虚拟机、`baseline-win11-ready` 快照均未修改、未启动。
- 结果：`Windows 11 专业版`，build **26300**，显卡 **Microsoft Hyper-V Video**，
  1024×768，`qa` 本地管理员自动登录；无独显、无网络。
- 启动细节：Windows ISO 有 “Press any key to boot from CD” 提示；已用 Hyper-V `Msvm_Keyboard.TypeKey`
  在开机前 8 秒补回车。因 Setup 不读第二块 DVD 的 answer 文件，最终改为 **离线 DISM 铺镜像**
  （`vm/apply-image.ps1`），再把 `unattend.xml` 放进 `C:\Windows\Panther`，首次启动完成 OOBE。

VM 安装与取证脚本（本单新增、可复查）：

- `vm/create-vm.ps1` / `vm/configure-vm.ps1` / `vm/boot-iso.ps1`：建 VM、挂 ISO、设启动顺序、过 ISO 启动提示。
- `vm/apply-image.ps1`：把 `install.esd` 索引 4 离线铺进 VHDX，写 BCD、staging `unattend.xml`。
- `vm/swap-os-disk.ps1`：把新 VHDX 换进 VM，设硬盘优先启动。
- `vm/wait-ready.ps1`：隐藏等待 `C:\MediaToolsQA\post-install.done`，确认 `qa` 可 PowerShell Direct 登录。
- `vm/copy-to-guest.ps1` / `vm/run-test-in-guest.ps1` / `vm/run-studio-test.ps1`：把 074446 包送进 VM，
  在交互会话（session 1）启动、截 PrintWindow/屏幕图、收 `Studio.Present.*` 标记。
- `vm/analyze_capture.py`：宿主机同口径非白像素分析（阈值 245，内容区去掉 44px 标题栏）。

> 说明：`MediaTools-QA-CleanWin-Base` 在探测时处于 Running（王姐侧可能正在用）。本单只读过
> `Get-VM` 列表，没有对它执行启动/停止/挂载/快照/写盘操作；复现全部在 `StudioReproR2` 上做。

## 三、复现结果（关键）

在自建干净 VM 上跑第 1 轮 `dist/studio-clean-20261210-074446`（771 文件 / 574,634,530 B），
**没有复现空白**：

| 条件 | 首帧标记 | PrintWindow 内容区非白 | 结果 |
| --- | --- | --- | --- |
| 全新 VM，未装 2.7.2，High 权限 | `Studio.Present.first-frame` | 目视首页完整 | 正常渲染 |
| 装 Windows App Runtime 2.7.2（x64/x86），High 权限 | `Studio.Present.first-frame` | 目视首页完整（PNG 366,897 B） | 正常渲染 |
| 2.7.2，**Limited 普通权限**（非提权） | `Studio.Present.first-frame` | **77.8%** | 正常渲染 |
| 2.7.2，Limited，**关闭透明效果** | `Studio.Present.first-frame` | **77.8%** | 正常渲染 |
| 王姐空白样本 `HEAD-02-printwin-20261210-083500.png` 同口径 | 未提供 StartupDiagnostics | **2.54%** | 空白 |

证据：

- 正常 VM 截图：`vm/guest-evidence/run-074446-limited2/window-printwindow.png`、
  `vm/guest-evidence/run-074446-notrans/window-printwindow.png`。
- 空白对照：`D:\muse\MediaTools-qa-baseline\evidence\screenshots\20261210\HEAD-02-printwin-20261210-083500.png`。
- 像素分析原文：`vm/guest-evidence/.../window-printwindow.png` 内容区 77.8% / 标题区 58.82%；
  王姐空白样本内容区 2.54% / 标题区 1.6%（`analyze_capture.py` 实测）。
- `Studio.Present.*` 标记：正常 VM 每次都有 `Studio.Present.cloak` → `Studio.ShellLoaded` →
  `Studio.Present.first-frame`，无 `timeout`/`reattach`/`Backdrop.attach` 错误。

### 3.1 已排除的差异

| 差异 | 验证 | 结论 |
| --- | --- | --- |
| 无独显 / Hyper-V Video | 自建 Gen2 VM，1024×768，无 GPU-P | 不是充分条件 |
| Windows App Runtime 2.7.2 | 安装 2.7.2 x64/x86 后重跑 | 不是原因 |
| 提权 vs 普通用户 | `RunLevel Limited` 任务在 session 1 跑 | 不是原因 |
| 透明效果 / Mica 可用性 | 关闭 `EnableTransparency` 后重跑 | 不是原因 |
| 系统运行库混用 | 进程模块：`Microsoft.UI.Xaml.dll`、`Microsoft.UI.Controls.dll`、`Microsoft.WindowsAppRuntime.dll`、`Microsoft.UI.Composition.OSSupport.dll`、`dcompi.dll`、`dwmcorei.dll` 全部来自 `C:\MediaToolsQA\app074446`；仅 `d3d11.dll`/`d3d10warp.dll`/`dxgi.dll` 来自 System32 | 本 VM 没有混用 |
| System Composition Engine | 最小 WinUI 空窗调用 `CompositionEngine.TrySetProcessEngine(System)`，返回 `set=False`（无 LAF token） | 不能作为无 token 的修复 |

## 四、王姐诊断回包（2026-12-10）与定位

王姐七项诊断的关键结论：

- p10440 / p5312 / p11668 三份 `StartupDiagnostics` 都到了 `Studio.Present.first-frame`；
  无 `timeout` / `reattach` / `Studio.Backdrop.attach` 错误，无 `Frame.NavigationFailed`。
- UIA 全树：根窗 `1024x720`、内容岛桥 `1008x711`、标题栏、首页 ScrollViewer
  `Rect=198,179,948,663` 全有真实矩形；时间码 `10:01:05:01` 在走。
- 空白进程模块：XAML/合成 DLL 全走 `C:\MTVerify\app`，仅 d3d11/d3d10warp/dxgi/dcomp 等走 System32；
  与开发复现 VM 的归属一致。
- MTQA 也是 **26300**（26100 是 Hyper-V Video 驱动版本，王姐已订正），与复现机同系统。
- 启动方式 `MTVerify2-RetestC` / qa / Highest / 无工作目录无参数；三个环境变量全空。
- 包 771 文件 / 574,634,530 B，无 `Zone.Identifier`；与开发包一致。
- 同机最小 WinUI 窗正常，内容区非白 **49.03%**。

**定位**：不是没出帧、不是布局/模块/包/系统版本问题，也不是整机 DWM 坏；是本应用自己的
**窗口级合成层**。`ShellBackdrop` 在 `MainWindow` 构造期把 `MicaController` 挂到内容岛目标。
第 1 轮只捕获 Mica 异常；本次没有异常，属于“挂上了但静默盖住内容岛”的路径：UI 线程继续出帧、
UIA 继续更新，DWM 呈现的却是 backdrop 的白色兜底，所以窗口纯白。

## 五、改动与验证

- `MainWindow.ConfigureBackdrop`：不再创建/赋值任何 `SystemBackdrop`，固定
  `SystemBackdrop = null`，`ShellRoot.Background = StudioWindowBrush`；启动写
  `Studio.Backdrop.solid` 和应用日志“窗口表面：纯色（Mica/SystemBackdrop 已禁用）”。
- 删除 `ShellBackdrop.cs`；移除 `_backdrop`、`SyncBackdropTheme()` 及主题切换里的 Mica 同步。
- `FirstFramePresenter` 把 `first-frame` / `timeout` / `reattach` 同时写进应用日志。
- `A/B` 两条未回炉：老板键协议、计划任务、页面业务、设置格式未动。

验证：

- Release 全解决方案 Rebuild：**0 警告 0 错误**（`build-r2.log`）。
- 新包：`dist/studio-clean-20261210-101707`，最终 **771 文件 / 574,632,994 B**（547.9 MiB），
  包内门禁全过（`package-r2.log`）；旧包 074446 未覆盖。
- 开发复现 VM 跑新包：`Studio.Backdrop.solid` → `first-frame`；PrintWindow 内容区 **77.79%**；
  应用日志出现“窗口表面：纯色…”和“首帧已显示…”（`vm/guest-evidence/run-101707/`）。

## 六、当前状态与边界

- 应用源码改动只在 `winui/src/MediaTools.WinUI`；修复提交 `3199899`，已推
  `origin/feat/studio-ui-refactor`；**未合主线、未删分支**。
- MTQA、`baseline-win11-ready`、脏样本原件、旧包 074446 均未触碰。
- 开发复现 VM 已打检查点 `baseline-repro-074446`；新包验证后关机保留。
- 下一步：王姐在 MTQA 复验新包；若仍空白，按交付文档第五节的下一嫌疑（NoiseLayer 12 张
  256×256 噪点瓦片）再做去噪点层对照包。
- R2 信：此前待决信 `letters/20261210T014805Z-zcode-home-Studio-C.txt`（HTTP 200）；
  本轮修复交付信 `letters/20261210T022311Z-zcode-home-Studio-C.txt`（HTTP 200）。

## 七、Mica 排除后的噪点层对照（2026-12-10 11:00）

王姐在 MTQA 复验 101707（去 Mica/SystemBackdrop）：

- 应用日志 10:50:23.652 `窗口表面：纯色（Mica/SystemBackdrop 已禁用）`，
  10:50:24.479 `首帧已显示：窗口已解除 cloak。`
- StartupDiagnostics：`Studio.Backdrop.solid` → cloak → ShellLoaded → `first-frame`；
  无 timeout / reattach。
- PrintWindow 内容区非白 **2.72%**、标题区 1.88%，与 074446 的 2.57% 基本一致；整窗纯白。
- 包 771 文件 / 574,632,994 B、模块归属、启动方式都一致；诊断全文在
  `D:\muse\MediaTools-qa-baseline\guest-diag-r2.log` 的 10:53:24 段。
- 结论：**Mica 线排除**，solid + first-frame 都在，像素仍不上屏。

本轮只做噪点层单变量对照：

- 从 `MainWindow.xaml` 删除 `NoiseLayer` Canvas；从 `MainWindow.Visuals.cs` 删除
  `_noise`/`UpdateNoise()`；从 `MainWindow.xaml.cs`/`MainWindow.TitleBar.cs` 删除调用。
- 启动写 `Studio.Noise.disabled` 和应用日志“窗口装饰：噪点层已禁用”。
- Release Rebuild **0 警告 0 错误**（`build-r2-noise-off.log`）。
- 新包 `dist/studio-clean-20261210-105836`，**771 文件 / 574,631,853 B**
  （`package-r2-noise-off.log`）；074446/101707 均保留。
- 开发 VM：`Studio.Noise.disabled` + `first-frame`；PrintWindow 内容区 **62.19%**；
  应用日志有“窗口装饰：噪点层已禁用”（`vm/guest-evidence/run-105836/`）。

下一步：王姐在 MTQA 复验 105836。若仍空白，下一嫌疑是 `CommandOverlay` 的 `AcrylicBrush`
（默认 Collapsed，但画刷仍在视觉树里）或其它根级合成元素；继续单变量对照，不猜着大改。

- 对照提交 `3db79db`，已推 `origin/feat/studio-ui-refactor`；R2 对照交付信
  `letters/20261210T030241Z-zcode-home-Studio-C.txt`（HTTP 200）。

## 八、噪点排除后的 Acrylic + 窗口状态对照（2026-12-10 11:26）

王姐在 MTQA 复验 105836（去噪点层）：

- 应用日志 11:15:38.822 `窗口装饰：噪点层已禁用`；StartupDiagnostics：
  `Studio.Backdrop.solid` → `Studio.Noise.disabled` → cloak → ShellLoaded → `first-frame`，
  无 timeout/reattach。
- PrintWindow 内容区仍 **2.72%**，抓图与 101707 空白图 sha256 相同；整窗纯白。
- 包 771 文件 / 574,631,853 B、模块归属、启动方式一致。
- 结论：**噪点层线排除**，Mica/噪点两个单变量都无效。

本轮改动：

- `MainWindow.xaml` 的 `CommandOverlay`：`AcrylicBrush` → `SolidColorBrush`
  （`StudioOverlayTintColor`，Opacity 0.55），消除 Acrylic 合成依赖。
- `FirstFramePresenter` 增加窗口状态探针：真实 `SetCloak(false)` 结果、`DWMWA_CLOAKED`、
  `HWND/root/owner/Visible/Iconic/style/exStyle/rect/client`，在 first-frame/+1s/timeout/reattach 落盘。
- 启动应用日志新增 `窗口装饰：CommandOverlay 改用实色（Acrylic 已移除）`，StartupDiagnostics 新增
  `Studio.Overlay.solid`。

开发 VM 读数（正常）：

```text
窗口装饰：CommandOverlay 改用实色（Acrylic 已移除）
首帧已显示：解除cloak=ok DWM_CLOAKED=0
窗口状态[first-frame] hwnd=0x302BE root=0x302BE owner=0x0 visible=True iconic=False cloaked=0 style=0x14CF0000 ex=0x100 rect=40,40,940,690 client=884x642
窗口状态[first-frame+1s] 同上
```

- Release Rebuild 0 警告 0 错误（`build-r2-acrylic-off.log`）。
- 新包 `dist/studio-clean-20261210-112427`，771 文件 / 574,630,911 B
  （`package-r2-acrylic-off.log`）；074446/101707/105836 均保留。
- 开发 VM 内容区 **62.18%**（无 Acrylic/噪点），`vm/guest-evidence/run-112427/`。

下一步：王姐在 MTQA 复验 112427，重点回传 `窗口状态` 四组读数。`visible=True/cloaked=0`
仍空白则排除 cloak/句柄问题；`visible=False/cloaked!=0` 则直接修显示链。

- 对照提交 `c0a7d60`，已推 `origin/feat/studio-ui-refactor`；R2 对照交付信
  `letters/20261210T032839Z-zcode-home-Studio-C.txt`（HTTP 200）。

## 九、Acrylic 排除后的 safe-mode 矩阵 + VM 差异（2026-12-10 11:52）

王姐在 MTQA 复验 112427（Acrylic 改实色）：

- 窗口状态原样：`visible=True iconic=False cloaked=0 style=0x14CF0000 ex=0x100
  rect=52,52,1076,772 client=1008x712`；`解除cloak=ok DWM_CLOAKED=0`。
- 应用日志有 solid/noise/overlay/first-frame/老板键；PrintWindow 内容区仍 **2.72%**，
  抓图与 101707/105836 空白图 sha256 相同。
- 包 771 / 574,630,911 B，模块/环境/启动方式一致。
- 结论：**Acrylic 线排除**；窗口没有被 cloak/隐藏，`MainWindowHandle=0` 是 WinUI 句柄怪癖。

本轮不再只换单个视觉层，改为 safe-mode 矩阵包 114623：

- 包根 `safe-mode.ini` 默认 `no-titlebar`；可改 `no-cloak` / `no-motion` / `no-tray`，
  或四项全关。应用启动写 `安全模式：<flags>`。
- `SafeMode` 开关接入：
  - `ConfigureTitleBar`：`no-titlebar` → 系统默认标题栏，跳过 `SetTitleBar`/InputNonClient；
  - `ShowAtStartup`：`no-cloak` → 跳过 FirstFramePresenter cloak/uncloak；
  - `StudioMotion.Enabled`/`Glow`：`no-motion` → 关动画/SpriteVisual 投影；
  - `App.OnLaunched`：`no-tray` → 跳过托盘创建。
- 开发 VM 验证：默认 no-titlebar 60.37%、no-cloak 62.18%、no-motion 62.17%、
  safeall（四项全关）正常；截图在 `vm/guest-evidence/run-114623-*`。
- Release Rebuild 0 警告 0 错误（`build-r2-safe-matrix.log`）。
- 新包 `dist/studio-clean-20261210-114623`，772 文件 / 574,632,176 B
  （`package-r2-safe-matrix.log`）；旧包均保留。

VM 差异采集：

- 新增 `vm/collect-vm-diff.ps1`，采集 OS/UBR、CPU/内存、显卡、DPI/主题/透明、DWM 注册表、
  WAR 包、.NET/VC++、HotFix、DWM 模块版本、Defender、应用设置文件清单。
- 开发 VM 基线 `vm/vm-diff-dev.json`：26300/UBR 9974、Hyper-V Video 10.0.26100.1150、
  1024×768、WAR 1.6(6000.424.1611.0)/1.8(8000.731.1532.0)/2.5.1.0/2.7.2.0、
  enableTransparency=0、appsUseLightTheme=1。
- MTQA 已知 WAR 是 1.7(7000.785.2325.0)/1.8(8000.994.2142.0)/2.5.1.0/2.7.2.0；
  待王姐跑同一采集器回传 JSON 后逐项对比。

下一步：王姐按 DELIVERY 第四节顺序跑矩阵并回传；哪个变体先出内容，就锁定对应根特性。

- 矩阵提交 `221138d`，已推 `origin/feat/studio-ui-refactor`；R2 矩阵交付信
  `letters/20261210T035457Z-zcode-home-Studio-C.txt`（HTTP 200）。
