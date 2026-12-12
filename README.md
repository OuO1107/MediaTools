# 素材工作台（WinUI Studio）

当前维护入口是 `winui/MediaTools.WinUI.sln`，界面定版稿为 `docs/studio-ui/index.html`。

收卡按 `视频素材\YYMM\YYMMDD` 保存。关闭自动整理时只收文件，开启后按后缀整理本次收下的文件，原卡不动。拖入只选择路径，由用户手动扫描或开始。

素材整理默认按后缀移动，同名冲突不覆盖，本批没有撤销。切到「按方向 · 快速」后按视频显示尺寸分类，选「按方向 · 准确（ONNX）」会额外核对画面。图片和 RAW 仍按后缀。方向整理会核验分类副本，再把原件归档到批次的「原素材」目录。拿不准的文件留在原地。有可撤销清单时，点「一键撤销」并确认即可恢复。

老板键页可选窗口、保存场景、点键帽录制，再点「应用热键」。保存、候选和实际注册状态分别显示。首次导入的无效热键需要重新录制。旧版开机启动只在设置页明确确认接管后变更。

识别或选中存储卡只显示卷容量等元数据；点击「开始收卡」后才递归枚举并统计本批文件。源卡卷 GUID 与防换卡校验继续启用。

在 Windows x64、PowerShell 7、.NET 10 SDK 环境中构建及出包：

```powershell
dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal
./tools/package_studio_clean.ps1
```

运行 `dist/studio-clean-日期时间/MediaTools.WinUI.exe`，保持整个目录完整。包内自带 .NET、Windows App SDK、FFmpeg 共享库及老板键进程。发布前必须按 `winui/src/MediaTools.WinUI/Assets/Models/SHA256SUMS.txt` 和 `Assets/ffmpeg-shared/SHA256SUMS.txt` 补齐并核对二进制资源；出包入口会检查缺件。

生产算法均使用 C#，运行无需 Python。方向整理找不到外部命令时使用包内 FFmpeg 运行库。视频 LUT 抽帧需要 FFmpeg，相机时间码读取需要 ffprobe。加密草稿需要兼容的剪映组件。组件缺失或版本不支持时会给出提示。

当前验证入口：

```powershell
dotnet run --project winui/tests/StudioOverhaulSelfTest.csproj -c Release -- <专用夹具目录>
dotnet run --project winui/tests/TimelineReworkSelfTest.csproj -c Release
./tools/check_studio.ps1 all
```

完整自检需要本机 FFmpeg 生成短视频样本、Python 3 检查老板键 XAML 接线，并按上述清单准备本地模型和五个 DLL。结果写到 `evidence/日期时间/`。真实加密测试可用 `MEDIATOOLS_TEST_DRAFT` 指向测试副本。运行源码归入 `winui/src` 下的 Shared、Services、Windows、BossKeyAgent 和 WinUI 五个项目。

历史快照、证据、备份、临时验收脚本与退役 WPF 入口已先归档、逐文件核对 SHA256 后移出仓库。本机恢复索引及本轮审计、构建输出、实屏截图位于 `D:\muse\MediaTools-studio-ui-archive\studio-slim-r2-1212`；恢复时先解压到独立目录核对哈希。仓库保留当前代码、必要资源、接口说明、C# 测试项目与必要构建部署脚本。
