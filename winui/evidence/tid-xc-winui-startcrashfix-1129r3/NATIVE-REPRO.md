# 下一轮：保留原失败产物，捕获 stowed 异常现场

- 任务：`tid-xc-winui-startcrashfix-1129r3`
- 口径：这是待王姐在家里 PC 执行的原生取证步骤，**本 VM 未执行、未验 Windows 命令**。不是生产修复，不要求重新构建，不更改 WER/注册表/系统配置，不下载安装工具。
- 原因：`0xC000027B` 是 WinRT stowed 外层异常码。需要异常参数指向的原始 HRESULT 和回溯，单靠 host trace/退出码不能还原。

## 1. 条件与身份

先确认所有 MediaTools.WinUI 实例已手动退出。保留本轮失败的 exe、DLL、PDB，不清理 bin/obj、不重新构建覆盖它们。

仅使用 PC **已经安装的 x64** WinDbg/CDB。没有则停止，回报“缺 x64 原生调试器”，不要自行安装、改注册表或把 full dump 上传公共站点。

下面以现有 Windows SDK 的 CDB 为例，在普通权限 PowerShell 中逐段执行。若实际 SDK 路径不同，王姐只替换为已经存在的 x64 cdb.exe 路径。

```powershell
$exe = (Resolve-Path -LiteralPath 'D:\muse\MediaTools\winui\src\MediaTools.WinUI\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\MediaTools.WinUI.exe').Path
$cdb = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Debuggers\x64\cdb.exe'
if (-not (Test-Path -LiteralPath $cdb -PathType Leaf)) { throw '缺现有 x64 CDB；停止，不安装。' }
if (@(Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue).Count -gt 0) { throw '请先手动退出旧实例。' }
$stamp = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('yyyyMMdd-HHmmss-fffffff')
$out = 'D:\muse\MediaTools\winui\artifacts\tid-xc-winui-startcrashfix-1129r3\native-' + $stamp
New-Item -ItemType Directory -Path $out | Out-Null
$dir = Split-Path -Parent $exe
Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Extension -in @('.exe', '.dll', '.pdb', '.json') } | Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $out 'file-hashes.json') -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $dir 'MediaTools.WinUI.runtimeconfig.json'), (Join-Path $dir 'MediaTools.WinUI.deps.json') -Destination $out
Write-Output ('NATIVE_EVIDENCE=' + $out)
Push-Location -LiteralPath $dir
try { & $cdb -logo (Join-Path $out 'native-debugger.txt') $exe }
finally { Pop-Location }
```

不要将 CDB 自己的返回值当作应用返回码。此轮不注入新 startup hook，不变更原失败产物。

## 2. CDB 初始断点

CDB 出现 `0:000>` 等提示符后输入：

```text
sxe 0xc000027b
sxe 0xc000027c
g
```

这只设置当前调试会话的异常断点，不把异常标为已处理，不改系统配置。若此时出现其他未处理异常，记录真实代码并按下一节保存，不能强行解释为相同根因。

## 3. 异常停住时保存

等 `c000027b` / `c000027c` 或真正的未处理异常停住，先不要继续运行。执行：

```text
.exr -1
.ecxr
kv
~* kv
lm
.dump /ma /u D:\muse\MediaTools\winui\artifacts\tid-xc-winui-startcrashfix-1129r3\startup-native.dmp
```

`.dump` 路径固定在本项目内；`/u` 加唯一标识，不覆盖已有转储。确认调试器明确输出写入成功后，再执行 `.logclose`。不要使用 `gh` 吞异常。dump 成功后如需继续原错误路径，用 `gn`；仍在调试的进程由王姐决定如何结束，不拿调试器退出当“启动成功”。

若超过原 10 秒观察窗仍未崩且主窗出现：留屏幕截图、时间、完整 debugger log，说明“调试器下未复现”，不要伪造故障栈；调试运行本身可能改变时序。

## 4. 回传最小集合

1. `native-<时间>/native-debugger.txt`、`file-hashes.json`、两份配置 JSON。
2. 上述唯一命名的 `startup-native_*.dmp`（以调试器打印的真实文件名为准），并保留对应 exe/DLL/PDB 供离线映射。
3. 此轮 PID、是否显示主窗、精确断下来的异常码；截图须含调试器异常输出，而不是只有构建 RC。
4. 若方便，原失败构建对应的生成入口源：obj 下 `App.g.cs`/`App.g.i.cs`、生成的自动初始化源码；只复制相关件，不重建来制造一份不对应的生成文件。

**隐私**：`/ma` 含进程内存，可能带路径、环境或用户数据。不要贴全文、不要传公开 issue/网盘；在既有受控渠道交王姐。诊断仍不需要凭据、令牌值或外部付费接口。

## 5. 原症状与修后判据

- 原症状复现：同一失败产物在 Windows 启动，无主窗；原采集器记录 `FAIL_PROCESS_EXITED` 与 `0xC000027B`，原生异常断点另有可读异常记录/转储。调试器下没有同样症状就标“未复现”。
- 根因坐实：从 stowed 记录读取原始 HRESULT/错误文本/回溯，落到具体模块和调用链；再以单变量最小改动让同一失败回路转绿。
- 修后通过：王姐构建 RC=0 后，沿用 `Collect-StartupCrash.ps1` 观察至少 10 秒，`process_exited=false`、`window_seen=true`、`verdict=WINDOW_OBSERVED_NAVIGATION_PENDING`；另外真看主窗、五页导航并截图。该 verdict 本身不是全部验收通过。
- 修后仍失败：回传同一集合的 result/preapp/host/native log、dump、产物哈希/PDB，不以“清配置、管理员运行、更新运行时”替代证据。

## 官方依据（已核对语义；不是现场 DLL 精确二进制证明）

```text
https://learn.microsoft.com/en-us/shows/inside/c000027b
https://learn.microsoft.com/en-us/windows-hardware/drivers/debuggercmds/sx--sxd--sxe--sxi--sxn--sxr--sx---set-exceptions-
https://learn.microsoft.com/en-us/windows-hardware/drivers/debuggercmds/-dump--create-dump-file-
```

不要求安装 PDE 扩展。有现成扩展时 `.exr -1` 与 `!pde.dse` 可辅助展开；没有时保留 full dump，由具备符号/工具的受控环境离线分析。
