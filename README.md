# 素材工作台（WinUI Studio）

当前维护入口是 `winui/MediaTools.WinUI.sln`，界面定版稿为 `docs/studio-ui/index.html`。

收卡按 `视频素材\YYMM\YYMMDD` 保存，可选择收卡后自动整理。素材按后缀分类，拖入只选择路径，由用户手动扫描或开始。时间线转换、LUT 分离和老板键保留各自完整工作流。

识别或选中存储卡只显示卷容量等元数据；点击「开始收卡」后才递归枚举并统计本批文件。源卡卷 GUID 与防换卡校验继续启用。

在 Windows x64、PowerShell 7、.NET 10 SDK 环境中构建及出包：

```powershell
dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal
./tools/package_studio_clean.ps1
```

运行 `dist/studio-clean-日期时间/MediaTools.WinUI.exe`，保持整个目录完整。包内自带 .NET、Windows App SDK、FFmpeg 共享库及老板键进程。发布前必须按 `winui/src/MediaTools.WinUI/Assets/Models/SHA256SUMS.txt` 和 `Assets/ffmpeg-shared/SHA256SUMS.txt` 补齐并核对二进制资源；出包入口会检查缺件。

剪映转换需要 Python 3.10+；加密草稿还需要受支持的剪映解密组件。五个功能 Python 脚本保持原实现，C# 迁移另行立项。组件缺失或版本不支持会显示实际错误。

当前验证入口：

```powershell
dotnet run --project winui/tests/StudioOverhaulSelfTest.csproj -c Release -- <专用夹具目录>
dotnet run --project winui/tests/TimelineReworkSelfTest.csproj -c Release
```

真实加密测试用 `MEDIATOOLS_TEST_DRAFT` 指向测试副本；不要选择原始项目做破坏性验证。`src/MediaTools.Core` 和 `src/MediaTools.Modules` 仍由 WinUI 显式链接，属于运行代码。

历史快照、证据、备份、临时验收脚本与退役 WPF 入口已先归档、逐文件核对 SHA256 后移出仓库。本机恢复索引及本轮审计、构建输出、实屏截图位于 `D:\muse\MediaTools-studio-ui-archive\studio-slim-r2-1212`；恢复时先解压到独立目录核对哈希。仓库保留当前代码、必要资源、接口说明、C# 测试项目与必要构建部署脚本。
