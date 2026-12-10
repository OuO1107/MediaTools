# 第一段诊断用法与设计

时间：2026-12-10 14:48 +08:00。替代口径，主人 2026-12-10 批准。

王姐在 MTQA 使用同一个新包分别启动两次：先 passive，后 probe；普通启动不开诊断。使用随交付的 `collect-render.ps1 -AppDir <新包> -OutDir <新证据目录> -Mode passive|probe`，每次输出唯一目录，收集 20 秒，不改变窗口尺寸、主题、九项已排除特性。环境变量只传给本次创建的进程。

- `MEDIATOOLS_RENDER_DIAGNOSTICS=passive`：Loaded 后每秒读取根/Frame/页面布局、XamlRoot、内容岛、Composition visual 祖先属性、回调计数。最多 30 秒，Closed 释放。失败逐项记录 HRESULT，不能让诊断异常杀应用。
- `MEDIATOOLS_RENDER_DIAGNOSTICS=probe`：包含被动采样；5 秒时仅一次 RequestCommitAsync；10 秒时仅一次 RenderTargetBitmap，并保存离屏 PNG。各等最多 5 秒，超时不伪造 HRESULT、不取消底层管线；单次任务不重入。主动探针可能改变现象，因此 passive 必须先收集并独立保存。
- `MEDIATOOLS_DIAGNOSTICS_DIRECTORY=<目录>`：复用 StartupTrace 日志和探针 PNG。每条诊断带北京时间、PID、HWND、QPC 和 frequency，与采集 manifest 及 ETL 对齐。

候选一仅增加 Rendering 日志，无法区分既有首帧假阳性；不采用。候选二分层采样＋可选主动探针＋系统 ETW，增加一个独立类及 Loaded/Closed 两处挂接，采用。

核心类型：`RenderPipelineDiagnostics.TryStart(Window, FrameworkElement, Frame)` 返回可释放诊断实例或 null；`Sample()` 每秒采样；`ProbeCommitAsync()` 与 `ProbeBitmapAsync()` 各执行一次；`Dispose()` 解注册。不触碰 FirstFramePresenter、布局、画刷、标题栏或渲染开关。读取属性不设置 Composition visual。

系统直接证据由王姐同次 WPR XAMLActivity/DesktopComposition/GPU 轨迹提供。采集器使用独立 instance，不取消任何既有录制；应用以普通用户运行，提权只用于系统轨迹。ETW 会话不可用时显式记录失败，不能把不完整证据判为呈现成功。

判定边界：树存活≠提交；RequestCommitAsync 完成≠屏幕呈现；离屏图有像素≠DWM 已显示；ETL 文件存在≠有目标进程的提交/呈现。须关联 PID/HWND、QPC、内容岛/视觉树标记和系统事件后才决定第二段修改。未找到目标系统事件时只能判证据不足。

API 按 Microsoft Learn 页面签名核实（2026-12-10，用 Invoke-WebRequest 读取）：`Compositor.RequestCommitAsync`、`XamlRoot.ContentIslandEnvironment`、`ContentIsland.FindAllForCurrentThread`；编译和实际运行再次验证成员。API 文档说明摘录与具体限制将在取证清单补齐。
