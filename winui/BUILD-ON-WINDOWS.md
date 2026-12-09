# WinUI：办公室 Windows 验收（段 0 历史口径＋段 1 补充）

- **2026-12-10 部署口径更新（`studio-repair-1210`）**：交付物改为**整目录自包含**。
  `MediaTools.WinUI` 与 `MediaTools.BossKeyAgent` 都设 `SelfContained=true`，
  主程序另设 `WindowsAppSDKSelfContained=true` + `WindowsAppSdkBootstrapInitialize=false`。
  验收方直接拷贝 `src\MediaTools.WinUI\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\`
  整个目录到干净机双击 `MediaTools.WinUI.exe` 即可，不再需要预装 .NET 或 Windows App Runtime。
  下文第 7 节的 framework-dependent 发布步骤是段 0 历史口径，已被本条取代。
- 任务：`tid-xc-winui-s0-1127`；源码基线：`278c1e4`。
- 编写日期：2026-11-27（Asia/Shanghai，+08:00）。
- **段 0 历史说明**：以下第 1–9 节保留段 0 最初验收清单；办公电脑段 0 已由王姐于 2026-11-27 真机复核（记录在 `~/workspace/fish/WINUI-S0-WINDOWS-VERIFY-1127.md`）。这不是本段重新实测的声明。
- **段 1 当前状态**：设置页源码和 VM 静态/无 UI 存储自测已交付；**VM 上未构建、待王姐在办公电脑复核**。段 1 以第 10 节为准；旧清单中的“四个标题空页/没有设置落盘”只描述段 0。
- 使用者：王姐在办公室 Windows x64 机验收；不要运行仓库根 `build.ps1`，不要构建旧 `MediaTools.sln`。

## 1. 将来怎么用与本段边界

1. 在普通权限桌面会话启动 `MediaTools.WinUI.exe`，系统标题栏下是原生 `NavigationView + Frame`。点「素材整理 / 时间线转换 / 老板键 / 设置」只能看到对应标题。
2. 把 Explorer 中的合成文件拖进内容空白区，标题栏显示接收数量；Debug 输出包含接收的路径。这里只验证传输，不扫描、复制、移动、删除或转换文件。
3. 手工通过 UAC 启动独立 `MediaTools.BossKeyAgent.exe`，入口打印「骨架」并以 0 退出。**它还不监听热键、不藏/露窗口、不建立 IPC，也不会由主程序自动启动。**
4. 首轮发布是 **unpackaged / framework-dependent / x64 / 完整目录**，不是 MSIX、不是自包含、不是单文件。

### 已批准结构与接口边界

```text
MediaTools.WinUI ──> MediaTools.Services ──> MediaTools.Shared
               └─> MediaTools.Windows ───> MediaTools.Shared
MediaTools.BossKeyAgent ──────────────────> MediaTools.Windows
```

- 页面只含标题，不定义新业务接口，不引用旧 WPF 项目。
- `Shared` 显式链接 `AppSettings`、路径、日志和进程/工具模型的必要闭包；保留原命名空间，防止复制分叉。
- `Services` 显式链接 Sorter 四文件、Probing 三文件、Python 进度解析一文件；设置类型经 `Shared` 引用获得，只编译一份。两份整理脚本也按文件名显式分发。
- `Windows` 只有空项目和职责说明。老板键平台实现、IPC 消息/鉴权/生命周期、主程序拉起及取消 UAC 的错误处理，下一段再定。
- **不启用旧 SettingsStore / AppPaths / AppLog 或任何业务服务。** 现有 `AppPaths.AppFolder` 仍指向旧 `%APPDATA%\MediaTools`；本段只链接、不调用，没有设置落盘或导入。接业务之前必须先解决新旧设置/日志隔离，不能把本骨架当作隔离存储已经实现。

## 2. SDK 与工具前置

| 项目 | 本段固定口径 |
| --- | --- |
| Windows App SDK NuGet | `Microsoft.WindowsAppSDK` **2.7.0**（精确版本，不用 `*` 或 Preview） |
| Windows SDK 构建工具 NuGet | `Microsoft.Windows.SDK.BuildTools` **10.0.26100.9457**，`PrivateAssets=all` |
| .NET | **.NET 10 SDK**；业务库 `net10.0`，Windows 宿主 `net10.0-windows10.0.26100.0` |
| Windows API 目标 / 声明最低版本 | 10.0.26100.0 / 10.0.17763.0；最低版本声明不是旧 Windows 兼容性实测 |
| 首验架构 | Windows x64；不承诺本段已验证 x86 / ARM64 |
| 办公室工具 | 支持 .NET 10 的 Visual Studio / MSBuild（VS 2026 或更高），Windows 应用开发工具与 Windows SDK；Developer PowerShell 中可调用 `MSBuild.exe` |

选择依据（2026-11-27 +08:00 查询）：微软 release-channels 将 **2.7.0（2026-11-17 发布）**列为最新 Stable；官方 GitHub `v2.7.0` 的 `prerelease=false`，NuGet 索引也含精确版本 `2.7.0`。不把旧 1.x 日期式包号沿用成新包号。构建工具选 NuGet 已列出的 26100 系列非预览版本，与 API 目标同系列；它不是 Windows App Runtime 版本。

包引用使用 NuGet 单版本闭区间 `Version="[2.7.0]"` 与 `Version="[10.0.26100.9457]"`，而不是只有下限的裸版本；版本不可用时必须失败，不回退到更高包。微软页面的「2026-11-17」是官方发行日期标签；GitHub 发布时间换算本地为 **2026-11-18 07:18:48 +08:00**。

参考的是微软 WinUI Gallery 的 `NavigationView` / `Frame.Navigate` 用法及官方 unpackaged 工程约定，没有复制 Gallery 页面、视觉工厂或其整套依赖。Gallery 查询快照 commit：`6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a`；WindowsAppSDK-Samples 查询快照 commit：`36e10c2e780e5937090e5eb3dea3c720df03a77b`。主分支示例仅参考已稳定 API，实际 NuGet 由本项目锁定。

### 首先留环境证据

下面命令全部由王姐在 **非管理员 Developer PowerShell** 执行；目录按办公室实际仓库替换一次。输出和截图都放在 `winui\artifacts\windows-s0\`。不要输出环境变量或凭据。

```powershell
Set-Location 'D:\muse\MediaTools\winui'
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force '.\artifacts\windows-s0' | Out-Null
Start-Transcript '.\artifacts\windows-s0\acceptance.txt'
Get-Date -Format o
Get-ComputerInfo | Select-Object WindowsProductName, WindowsVersion, OsBuildNumber, OsArchitecture
dotnet --info
if ($LASTEXITCODE -ne 0) { throw '.NET SDK 不可用，停止。' }
MSBuild.exe -version
if ($LASTEXITCODE -ne 0) { throw 'MSBuild 不可用，停止。' }
whoami /groups
Get-AppxPackage '*WindowsAppRuntime*' | Select-Object Name, Version, Architecture
```

如果缺 SDK / 工具 / 运行时，先记录卡点，由王姐按现有流程安装；不要改旧工程配置或偷偷换低版本 SDK 使测试变绿。Windows App Runtime 和 .NET 10 运行时是两项前置；框架依赖不等于干净机零依赖。Runtime 包族名和内部版本不能直接按 NuGet `2.7.0` 猜，记录实际 `Get-AppxPackage` 结果。

## 3. 真实 MSBuild 求值与构建

### 3.1 证明没有继承根 WPF 默认值

MSBuild 从各 `.csproj` 向上找到最近的 `winui\Directory.Build.props` 就停止默认搜索；本文件不再 Import 根 props，并显式置 `UseWPF=false` / `UseWindowsForms=false`。这是静态设计；以下才是真实求值证据。

```powershell
# Restore 只作用于新解决方案。保留完整日志，失败即停。
MSBuild.exe '.\MediaTools.WinUI.sln' /t:Restore /m:1 /p:Configuration=Debug /p:Platform=x64 /v:minimal /fl '/flp:logfile=artifacts\windows-s0\restore.log;verbosity=normal'
if ($LASTEXITCODE -ne 0) { throw 'Restore 失败；记录原因，不改旧工程绕过。' }

$projects = @('MediaTools.WinUI', 'MediaTools.Shared', 'MediaTools.Services', 'MediaTools.Windows', 'MediaTools.BossKeyAgent')
foreach ($name in $projects) {
    $project = ".\src\$name\$name.csproj"
    MSBuild.exe $project /p:Configuration=Debug /p:Platform=x64 '-getProperty:DirectoryBuildPropsPath,UseWPF,UseWindowsForms,UseWinUI,TargetFramework,RuntimeIdentifier,WindowsPackageType,WindowsAppSDKSelfContained,SelfContained,WindowsAppSdkBootstrapInitialize,ApplicationManifest' | Tee-Object ".\artifacts\windows-s0\$name.properties.json"
    if ($LASTEXITCODE -ne 0) { throw "$name 求值失败。" }
    MSBuild.exe $project /p:Configuration=Debug /p:Platform=x64 "-pp:artifacts\windows-s0\$name.preprocessed.xml"
    if ($LASTEXITCODE -ne 0) { throw "$name 预处理失败。" }
}
MSBuild.exe '.\src\MediaTools.Services\MediaTools.Services.csproj' /p:Configuration=Debug /p:Platform=x64 '-getItem:Compile,ProjectReference' | Tee-Object '.\artifacts\windows-s0\services.items.json'
if ($LASTEXITCODE -ne 0) { throw '业务 Compile 项求值失败。' }
```

核对：五项目两个桌面框架开关均为 false；WinUI 才有 `UseWinUI=true`、`WindowsPackageType=None`、自动 bootstrap=true；Services/Shared 没有 UI / WindowsDesktop 框架。`DirectoryBuildPropsPath` 只能是本 `winui` 下文件；预处理文件不应导入仓库根 `Directory.Build.props`。Services 的源码输入仅八个具名链接，不得混入旧 View / Theme / BossKey。

### 3.2 唯一新解决方案构建命令

```powershell
MSBuild.exe '.\MediaTools.WinUI.sln' /t:Build /m:1 /p:Configuration=Debug /p:Platform=x64 /v:minimal /fl '/flp:logfile=artifacts\windows-s0\build-debug.log;verbosity=normal'
if ($LASTEXITCODE -ne 0) { throw '新解决方案构建失败，停止启动验收。' }

$tfm = 'net10.0-windows10.0.26100.0'
$uiExe = (Resolve-Path ".\src\MediaTools.WinUI\bin\x64\Debug\$tfm\win-x64\MediaTools.WinUI.exe").Path
$agentExe = (Resolve-Path ".\src\MediaTools.BossKeyAgent\bin\x64\Debug\$tfm\win-x64\MediaTools.BossKeyAgent.exe").Path
Get-FileHash $uiExe, $agentExe -Algorithm SHA256
```

只允许在办公室验收时执行。若实机输出目录与 SDK 求值不符，先用 `MSBuild.exe <项目路径> -getProperty:TargetPath,OutputPath -p:Configuration=Debug -p:Platform=x64` 记录原因，不把不存在的 exe 当作启动成功。不要调用全仓构建或把 Linux 静态检查写成此项通过。

## 4. 普通权限真启动、导航与原生窗口检查

```powershell
# 本 PowerShell 也必须是普通权限；不要 RunAs 启动 UI。
$ui = Start-Process -FilePath $uiExe -PassThru
$ui.Id
```

- [ ] 没有 UAC；任务管理器「详细信息」添加「已提升」列：UI 为「否」。`asInvoker` 从已提权父进程启动仍会继承权限，因此必须确认启动终端也未提升。
- [ ] 窗口真实可见，默认约 1180×800；标题栏最小化、最大化/还原、关闭是系统按钮。可拖动、贴靠，不见自绘按钮或旧 WPF 窗口。
- [ ] 段 0 历史目标为四个页名；段 1 是三个占位页＋真实设置页。自动验导航必须用 UIA `SelectionItemPattern.Select()`；`InvokePattern` 和自动鼠标点击不生效不能据此报导航坏了。重复选择不堆叠返回历史。
- [ ] 1180×800、900×620、窄窗，125% / 150% / 200% DPI 下导航能原生收缩；无文字截断、溢出或遮挡。
- [ ] 系统浅色/深色各实拍一组；原生焦点可见，高对比可读。未做 Mica；本段不用自定义主题、字体、模板或动效。
- [ ] 关闭后进程退出，无托盘、后台 Agent、计划任务、热键或真实设置读写。旧 WPF 不启动、不同时访问素材目录。

截图建议：`artifacts\windows-s0\navigation-light.png`、`navigation-dark.png`、`narrow-focus.png`，另记 OS / DPI / 缩放 / 时间。**本清单不是这些截图已经存在的声明。**

## 5. Explorer → 普通空壳窗口拖放

### 合成夹具（只在新工程目录内创建）

```powershell
$dropRoot = (New-Item -ItemType Directory -Force '.\artifacts\windows-s0\拖放夹具').FullName
New-Item -ItemType Directory -Force (Join-Path $dropRoot '空目录') | Out-Null
Set-Content -LiteralPath (Join-Path $dropRoot '中文 sample.txt') -Value '仅用于 WinUI 第0段拖放，不是真实素材。' -Encoding utf8
Set-Content -LiteralPath (Join-Path $dropRoot 'second.txt') -Value '第二个合成文件。' -Encoding utf8
Get-ChildItem $dropRoot -File | Get-FileHash -Algorithm SHA256 | Tee-Object '.\artifacts\windows-s0\drop-before.txt'
Start-Process explorer.exe -ArgumentList ('"' + $dropRoot + '"')
```

- [ ] 确认 Explorer 与 UI 都是普通权限。
- [ ] 依次拖单文件、多文件、目录、中文/空格路径到**页面标题下的空白区域**；四个占位页分别试一次。
- [ ] 拖入时指针允许 Copy；松开后**系统标题栏**显示 `已接收拖放：N 项（仅验证）`。Copy 只是 OLE 接收操作标记，不执行文件复制。
- [ ] 用普通权限 Visual Studio 附加 Debug 程序（.NET 调试器），输出窗口查看 `[WinUI.S0.Drop]` 路径与数量；其内容来自 `GetStorageItemsAsync`。不读取文件内容，不建立素材清单。
- [ ] 拖纯文本/网页链接不应被当作 StorageItems 接收；接收失败会在标题栏报「拖放验证失败」并向 Debug 输出错误。
- [ ] 截图或录屏同时包含 Explorer、接收标题及进程「已提升=否」。记录调试输出与实际选择的文件名/目录名，不能只凭光标形状判定通过。

```powershell
Get-ChildItem $dropRoot -File | Get-FileHash -Algorithm SHA256 | Tee-Object '.\artifacts\windows-s0\drop-after.txt'
Compare-Object (Get-Content '.\artifacts\windows-s0\drop-before.txt') (Get-Content '.\artifacts\windows-s0\drop-after.txt')
```

还需确认夹具未被移动、未产生副本/整理目录。普通权限拖放不通过就暂停后续页面，报告 OS / SDK / 完整性级别 / HRESULT，不搬旧 WPF 的 OLE/HDROP 钩子、不关闭 UAC、不放宽消息过滤策略。**不把提权整个 UI 作为替代验收路径。**

## 6. BossKeyAgent 独立提权启动（仅入口）

选型：Agent 自身 manifest 为 `requireAdministrator`，主 UI 为 `asInvoker`。本段手动 `ShellExecute` 的 `runas`（PowerShell `Start-Process -Verb RunAs`）触发 UAC；不自动提权主 UI，不申请 UIAccess，不注册提权计划任务/服务。Agent 目前不依赖 Windows App SDK，仅依赖 .NET 与空 Windows/Shared 库。

```powershell
# 从普通终端触发，只运行独立 Agent；入口打印骨架说明、PID、实际管理员令牌状态并立即退出。
$agent = Start-Process -FilePath $agentExe -Verb RunAs -Wait -PassThru
$agent.Refresh()
$agent.ExitCode
if ($agent.ExitCode -ne 0) { throw 'Agent 入口未以 0 退出。' }
```

- [ ] UAC 显示的目标只有 Agent；同意后 Agent 控制台可见、打印实际管理员状态为 True、退出码 0。短命窗口可录屏；也可在**单独已提权终端**直接运行该 exe 留控制台证据。
- [ ] 再试「取消 UAC」：没有 Agent 常驻，主 UI 仍正常、权限不变。`Start-Process` 的取消错误是预期结果，不改策略绕过。
- [ ] 不注册真实热键，不触碰任何真实绑定窗口、恢复状态、音频、托盘。
- [ ] **下一段待验**：主程序受控拉起、UAC 拒绝/进程崩溃/退出恢复、消息鉴权（同用户/会话、客户端 PID 与权限边界）、命令白名单、授权 HWND 校验、热键冲突与释放。当前没有 IPC 端点，不能写“提权通信已通过”。

Agent 的管理员令牌诊断仅用于启动证明；不实现热键、隐藏/恢复或 IPC，也不读取旧设置。

## 7. unpackaged / framework-dependent 最小发布证明

在前述新工程 Debug 构建后，由王姐在办公室执行 Release Publish；这不是要求成员在 Linux 跑全量构建。

```powershell
MSBuild.exe '.\src\MediaTools.WinUI\MediaTools.WinUI.csproj' /restore /t:Publish /m:1 /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=false /p:WindowsAppSDKSelfContained=false /p:WindowsPackageType=None /p:PublishSingleFile=false /p:PublishTrimmed=false /p:PublishReadyToRun=false /p:PublishDir=..\..\artifacts\publish\ui\ /fl '/flp:logfile=artifacts\windows-s0\publish-ui.log;verbosity=normal'
if ($LASTEXITCODE -ne 0) { throw 'UI Publish 失败。' }
MSBuild.exe '.\src\MediaTools.BossKeyAgent\MediaTools.BossKeyAgent.csproj' /restore /t:Publish /m:1 /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=false /p:PublishSingleFile=false /p:PublishTrimmed=false /p:PublishReadyToRun=false /p:PublishDir=..\..\artifacts\publish\agent\ /fl '/flp:logfile=artifacts\windows-s0\publish-agent.log;verbosity=normal'
if ($LASTEXITCODE -ne 0) { throw 'Agent Publish 失败。' }
```

`PublishDir` 相对各项目目录，以上路径落到 `winui\artifacts\publish\ui` 与 `agent`；如果实机 SDK 求值不同，先记录求值并停止，不把两个目录的 DLL 混在一起。主 UI 不自动拷贝/拉起 Agent；先分别证明两个输出目录可独立启动，后续 IPC 阶段再决定产品布局。

- [ ] `ui\` 有 UI exe / dll / deps.json / runtimeconfig.json、Shared/Services/Windows DLL 与 `scripts\sort_selected_folder_by_orientation.py`、`scripts\sort_manifest.py`。`agent\` 有独立 Agent 及其依赖。缺任一项就记录复制链阻塞。
- [ ] 不产生 MSIX/安装器；输出没有携带整套 .NET / Windows App Runtime，不只取 exe；两份 self-contained 属性均为 false，单文件/裁剪/R2R 均为 false。
- [ ] 把**两个完整目录**分别复制到测试机带中文与空格的路径。机上无源码、无 VS；先安装已批准的 .NET 10 x64 运行时，以及微软官方下载页对应 2.7.0 的 Windows App Runtime x64（记录下载来源、签名、版本与实际安装包名称）。如启动提示 VC++ 运行时缺失，按官方前置处理并记录，不宣称零依赖。
- [ ] 从普通 Explorer 启动发布 UI，无 UAC、四页导航与标题栏正常；关闭 VS 后也正常。缺运行时时应记录 bootstrap 的真实错误，不加手工重复初始化掩盖。
- [ ] 通过 `runas` 独立启动发布 Agent，UAC 只作用于 Agent、退出码 0；UI 无自动提权。
- [ ] 记录压缩/解压尺寸、额外运行时安装占用、首次启动及空闲内存实测。**本段不预填 MB、启动时间或内存数值。** 没有打包 Python、OpenCV、ffmpeg/ffprobe，不能把壳启动当作准确整理功能发布通过。
- [ ] 结束 `Stop-Transcript`，交回日志、SHA-256、截图/录屏与逐项结论。任一平台门槛失败就暂停第 1 段，不直接迁业务页。

## 8. 本地静态检查（不能代替 Windows 验收）

仓库根执行：

```sh
python3 -I -B -m unittest discover -s winui/tools -p 'test_verify_skeleton.py'
python3 -I -B winui/tools/verify_skeleton.py
```

仅验证 XML、链接文件存在/无通配/无 WPF 引入、依赖图、四页与权限声明、固定发布属性及旧受管文件未改。单测覆盖重复脚本、非严格包版本、范围外旁路文件三个负控，正向用例只检结构，不把它当作范围门禁通过。脚本不运行项目源码、不还原包、不调用编译器，证据落在 `winui/evidence/`。本地没有 `dotnet` 时，C# 语法/类型检查同样必须写「未验」。

前段复审曾因未跟踪的 `.deja/live_rules.jsonl` 未通过范围门禁。王姐已核清它是成员会话的规则提取副产物并清除（2026-11-27 续段桥接）；该项不再是待核卡点。续段补齐 `test_verify_skeleton.py` 后重新执行上述两条命令，以新生成的证据为准；保留历史失败 JSON，不将其改写为通过。验证器仍拒绝范围外旁路文件，**不能把隔离单测或结构通过写成真实范围门禁通过，也不能把 0 个测试当作通过**。

## 9. 一手依据

以下是配置/选型依据，不是构建成功证据：

- 稳定通道：`https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/release-channels`
- 固定发行：`https://github.com/microsoft/WindowsAppSDK/releases/tag/v2.7.0`
- SDK 版本索引：`https://api.nuget.org/v3-flatcontainer/microsoft.windowsappsdk/index.json`
- BuildTools 版本索引：`https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.buildtools/index.json`
- unpackaged 部署：`https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/deploy-unpackaged-apps`
- 自动初始化：`https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/use-windows-app-sdk-run-time`
- MSBuild 最近目录查找规则：`https://learn.microsoft.com/en-us/visualstudio/msbuild/customize-by-directory`
- manifest 权限语义：`https://learn.microsoft.com/en-us/windows/win32/sbscs/application-manifests#requestedexecutionlevel`
- 原生导航示例：`https://github.com/microsoft/WinUI-Gallery/blob/6da9e3ab57e4bdfd00082d47b151ac96b5d7ce9a/WinUIGallery/Samples/NavigationView/NavigationViewPage.xaml.cs`

## 10. 段 1：设置页专项复核（2026-11-27 +08:00）

**VM 上未构建、待王姐在办公电脑复核。** VM 没有 Windows 目标框架；只在 `winui/.tools/` 放置校验过官方 SHA-512 的便携 .NET 10.0.100，直接调用 Roslyn 编译五个无 UI 文件并运行自测。没有用 MSBuild 构建 WinUI、旧 WPF 或整个解决方案；没有改系统配置或安装全局软件。

### 10.1 段 1 新行为与不变量

- 设置页：系统 / 浅色 / 深色；快速 / 准确；分组、1–32 并发、3/5/8/10 抽帧、核验后删除开关（默认关）。模式、分组等均映射原有 `SorterOptions`。其他三页还是原来的占位，整理设置只是将来的默认值，当前没有扫描/搬运/删除行为。
- 本地存储：`Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI").LocalPath` 下的 `settings.json`，常规位置 `%LOCALAPPDATA%\MediaTools\MediaTools.WinUI\settings.json`。实际路径以设置页底部显示为准。不使用注册表支持的 `LocalSettings`，不访问旧 `%APPDATA%\MediaTools`，不导入旧配置。
- 同目录临时文件 → 写入并 flush → 替换；写失败时回退控件和主题，显示 InfoBar。JSON 损坏、版本不支持、目录/权限异常则设置只读，保留原文件。修复文件/权限后重启可重试。
- 完整 `MainWindow.xaml` / `.xaml.cs`、三个其他页面、五项目文件、SDK `[2.7.0]` / `[10.0.26100.9457]`、未打包属性都保持段 0 字节不变；由 `verify_settings.py` 比较开工哈希证明。
- 暂不接强调色、自启/托盘、工具路径/检测、日志/旧设置入口。不要把不存在的宿主能力当作本段功能验收。

### 10.2 VM 可重跑项

在仓库根执行（所有夹具、日志和产物都在 `winui/`）：

```sh
python3 -I -B -m unittest discover -s winui/tools -p 'test_verify_*.py'
python3 -I -B winui/tools/verify_skeleton.py
python3 -I -B winui/tools/verify_settings.py
python3 -I -B winui/tools/run_settings_selftest.py
pyright winui/tools/verify_settings.py winui/tools/test_verify_settings.py winui/tools/run_settings_selftest.py
```

最后的自测查找 PATH 的 .NET 10，或本机的 `winui/.tools/dotnet-10.0.100/dotnet`；也可传 `--dotnet <现有主机路径>`。没有 .NET 时明确 FAIL，不以 Python 模拟存储代替。自测直接编译生产 `WinUiSettings/JsonSettingsStore/SettingsService`、旧 `AppSettings` 模型和 C# 测试入口，不引入测试包，不恢复 Windows 依赖。用独立写进程退出和新读进程启动检验模拟重启。

证据：`winui/evidence/tid-xc-winui-s1-1127/`。成功结果分别为 `PASS_STATIC_ONLY` 和 `PASS_PRODUCTION_STORE_NON_UI`，**都不是 WinUI 构建或 Windows 视觉验收**。

### 10.3 办公电脑构建与启动（只由王姐执行）

不运行根 `build.ps1`，不更换 SDK。按段 0 已验证的开发者终端与 2.7.0 运行时环境：

```powershell
Set-Location 'D:\muse\MediaTools\winui'
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force '.\artifacts\windows-s1' | Out-Null
Start-Transcript '.\artifacts\windows-s1\acceptance.txt'
Get-Date -Format o
dotnet msbuild '.\MediaTools.WinUI.sln' /t:Restore /m:1 /p:Configuration=Debug /p:Platform=x64 /v:minimal
if ($LASTEXITCODE -ne 0) { throw '还原失败，保留日志并停止，不调低 SDK。' }
dotnet msbuild '.\MediaTools.WinUI.sln' /t:Build /m:1 /p:Configuration=Debug /p:Platform=x64 /v:minimal /fl '/flp:logfile=artifacts\windows-s1\build-debug.log;verbosity=normal'
if ($LASTEXITCODE -ne 0) { throw '构建失败，停止启动验收。' }
$uiExe = (Resolve-Path '.\src\MediaTools.WinUI\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\MediaTools.WinUI.exe').Path
Get-FileHash $uiExe -Algorithm SHA256
$ui = Start-Process -FilePath $uiExe -PassThru
$ui.Id
```

- [ ] 普通权限真启动；如启动通道给提权令牌，注明限制，不把它混同于 `asInvoker` 错误。段 0 运行时修复口径仍适用：版本化 2.7.0 官方安装器，不重跑安装步骤冒充本段功能通过。
- [ ] 四页导航回归：整理 → 转换 → 老板键 → 设置 → 整理；前三页仍只有标题，设置页真实可见。使用 UIA **`SelectionItemPattern.Select()`**，不能用 `InvokePattern` 或自动鼠标点击失败来判断导航故障。

UIA 片段（先等窗口可见；同名匹配不足或多于一项都停止）：

```powershell
Add-Type -AssemblyName UIAutomationClient
$ui.Refresh()
$root = [System.Windows.Automation.AutomationElement]::FromHandle($ui.MainWindowHandle)
foreach ($name in @('素材整理','时间线转换','老板键','设置','素材整理')) {
    $condition = New-Object System.Windows.Automation.AndCondition -ArgumentList @(
        (New-Object System.Windows.Automation.PropertyCondition -ArgumentList @([System.Windows.Automation.AutomationElement]::NameProperty, $name)),
        (New-Object System.Windows.Automation.PropertyCondition -ArgumentList @([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))
    )
    $items = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($items.Count -ne 1) { throw "导航匹配数量异常：$name，实际 $($items.Count)；检查 UIA 树，不改用 Invoke。" }
    $pattern = $items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $pattern.Select()
    # 每步另核对可见页面并截图；Select() 返回不等于视觉验收。
}
```

### 10.4 真机功能和视觉矩阵

- [ ] 系统 / 浅色 / 深色逐一选择：内容与导航立即一致；切到其他页仍保持选择的主题。系统模式下，在 Windows 设置中改变应用主题，确认会跟随。不把标题栏的系统配色当作内容区主题依据。
- [ ] 准确 → 抽帧可编辑，快速 → 抽帧禁用但原值保留；分组 0/1/2、并发 1/32、3/5/8/10 抽帧、删除开/关逐一保存。输入空值、分数或越界值有合理回退，不把旧模型不存在的值写盘。
- [ ] 正常关闭进程再启动：先观察首屏主题，再进设置确认上次全部选择。选回系统、快速、删除关闭，重启再读回，排除“只保存开启/非默认值”的缺陷。
- [ ] 路径位于新的本地目录；没有创建/改写旧 WPF 的设置文件，也没有注册自启/托盘/热键。本页操作期间无素材文件读写。
- [ ] 保存失败与坏 JSON：**仅在备份新 WinUI 设置文件、关闭应用后用隔离测试账户/夹具操作**。保留备份及哈希，测试结束恢复。坏 JSON 应显示只读错误且原文件不变；模拟目录不可写时 UI 应回退并显示错误，不报成功。不得动真实旧设置或用关闭 UAC/改系统策略作为测试手段。
- [ ] 同机浅色、深色各全页截图；150% DPI 下至少 1180×800 与较窄窗口，并滚到底部。检查标签/值/控件不重叠、长路径换行无横向滚动、滚动可到删除开关和存储位置。
- [ ] 键盘 Tab/方向键/空格可改值，焦点可见；高对比主题、系统减少动效下可读可操作。只使用控件自身动效与错误栏原生重排，无自绘滑块/自定义进场。
- [ ] 每张截图附 OS、DPI、主题、时间；`Select()` 导航日志、保存/重启结果与截图放在 `winui\artifacts\windows-s1\`。收尾 `Stop-Transcript`。VM 没有生成上述截图，不拿段 0 图冒充段 1。

### 10.5 设置存储和主题的一手依据

- 未打包目录与注册表设置容器的区别：`https://github.com/microsoft/WindowsAppSDK/blob/main/specs/applicationdata/ApplicationData.md`
- 实际 API：`https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.windows.storage.applicationdata.getforunpackaged`
- 根元素主题：`https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.frameworkelement.requestedtheme`
- Gallery 只参考布局和原生主题切换方式，不引入其 Toolkit 依赖：`https://github.com/microsoft/WinUI-Gallery/blob/main/WinUIGallery/Pages/SettingsPage.xaml`、`https://github.com/microsoft/WinUI-Gallery/blob/main/WinUIGallery/Helpers/ThemeHelper.cs`

