# 素材工作台（WinUI Studio）

当前维护入口是 `winui/MediaTools.WinUI.sln`，界面定版稿为 `docs/studio-ui/index.html`。

收卡按 `视频素材\YYMM\YYMMDD` 保存。关闭自动整理时只收文件，开启后按后缀整理本次收下的文件，原卡不动。拖入只选择路径，由用户手动扫描或开始。

素材整理默认按后缀移动，同名冲突不覆盖。按后缀、按方向 · 快速、按方向 · 准确（ONNX）三种整理完成后都能在结果区一键撤销，按钮常驻结果区。撤销会把本批移动的文件移回原位；原位置已有文件、目标已不存在等冲突项逐项跳过并报告，不覆盖、不删除。按后缀整理的位置与撤销记录复用同一份 `locations` 结果 JSON，重启应用后仍可撤销上一批。切到「按方向 · 快速」后按视频显示尺寸分类，选「按方向 · 准确（ONNX）」会额外核对画面。图片和 RAW 仍按后缀。方向整理会核验分类副本，再把原件归档到批次的「原素材」目录。拿不准的文件留在原地。

老板键页可选窗口、保存场景、点键帽录制，再点「应用热键」。保存、候选和实际注册状态分别显示。首次导入的无效热键需要重新录制。旧版开机启动只在设置页明确确认接管后变更。

识别或选中存储卡只显示卷容量等元数据；点击「开始收卡」后才递归枚举并统计本批文件。源卡卷 GUID 与防换卡校验继续启用。

轻量版解压后双击 `素材工作台.exe`。它先检查 .NET 10 和 Windows App Runtime 2.7 x64，仅在缺少且你同意时从微软下载、校验并安装。启动器使用 Windows 自带的 .NET Framework 4.8。收卡、按后缀整理无需下载额外工具。

请解压到普通 Windows 文件夹。低完整性文件夹会让系统拒绝注册托盘图标。开启「关闭窗口时退到托盘」后，关窗仍保留程序，双击托盘图标或右键选「显示主窗口」可恢复，右键选「退出」可关掉程序。

打开「设置 → 外部工具 → 一键配置」。已有工具可以选本地文件夹、包含 `bin` 的目录或原完整包目录。缺工具时勾选视频工具或方向模型，点「下载缺失项」。下载可取消。只在校验成功后保存路径，单个文件可以展开「手动指定路径」选择。用户缓存位于 `%LOCALAPPDATA%\MediaTools\Dependencies`，更新轻量包后仍能复用。视频工具来自 [Gyan FFmpeg 8.0.1 Essentials](https://github.com/GyanD/codexffmpeg/releases/tag/8.0.1)，模型来自 [方向识别模型 v2](https://github.com/duartebarbosadev/deep-image-orientation-detection/releases/tag/v2)。

在 Windows x64、PowerShell 7、.NET 10 SDK 环境中构建轻量版，发布目录与 ZIP 均在 `dist` 下，校验清单在 `evidence` 下。

```powershell
dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 --nologo -v minimal
./tools/package_studio_lite.ps1
```

如需完整包，使用 `./tools/package_studio_clean.ps1`。运行 `dist/studio-clean-日期时间/MediaTools.WinUI.exe`，保持整个目录完整。完整包自带 .NET、Windows App SDK、FFmpeg 共享库及老板键进程。完整包发布前按 `winui/src/MediaTools.WinUI/Assets/Models/SHA256SUMS.txt` 和 `Assets/ffmpeg-shared/SHA256SUMS.txt` 补齐并核对二进制资源。

生产算法均使用 C#，运行无需 Python。轻量版的方向整理使用外部视频工具，准确模式还需方向模型。完整包可使用自带 FFmpeg 运行库读取方向。视频 LUT 抽帧需要 FFmpeg，相机时间码读取需要 ffprobe。加密草稿需要兼容的剪映组件。

当前验证入口：

```powershell
dotnet run --project winui/tests/StudioOverhaulSelfTest.csproj -c Release -- <专用夹具目录>
dotnet run --project winui/tests/TimelineReworkSelfTest.csproj -c Release
./tools/check_studio.ps1 all
```

在中文 Windows 11 桌面测试托盘时，先用 `./tools/smoke_studio.ps1 -Package <发布目录>` 启动一个测试实例，再在新的 PowerShell 7 进程中运行 `./tools/check_studio_tray.ps1 -Package <同一发布目录>`。需开启关闭进托盘。脚本会移动鼠标操作真实图标和菜单，临时使用 F24 及隔离恢复账本测试老板键隐藏和恢复，最后从托盘退出测试实例。结果在 `evidence/tray-ui-日期时间/tray.log`。

完整自检需要本机 FFmpeg 生成短视频样本、Python 3 检查老板键 XAML 接线，并按上述清单准备本地模型和五个 DLL。结果写到 `evidence/日期时间/`。单独运行 `./tools/check_studio.ps1 download` 可联网验证下载、缓存、加载及路径保存。运行 `./tools/smoke_studio.ps1 -Package <发布目录>` 检查启动和切页。真实加密测试可用 `MEDIATOOLS_TEST_DRAFT` 指向测试副本。运行源码归入 `winui/src` 下的 Shared、Services、Windows、BossKeyAgent 和 WinUI 五个项目。

历史快照、证据、备份、临时验收脚本与退役 WPF 入口已先归档、逐文件核对 SHA256 后移出仓库。本机恢复索引及本轮审计、构建输出、实屏截图位于 `[LOCAL_PATH] 测试项目与必要构建部署脚本。
