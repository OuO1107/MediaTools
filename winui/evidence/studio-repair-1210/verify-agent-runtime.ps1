# 老板键守护进程运行时 A/B：
#   同一份 agent 源码、同一个 apphost，只切 SelfContained；
#   manifest 临时改成 asInvoker，好在非提权会话里直接启动观测（生产 manifest 不动）。
#   DOTNET_ROOT 指向空目录，模拟干净机上没有 .NET。
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$RepoRoot,
    [Parameter(Mandatory = $true)][string]$OutDir
)

$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class AgentWin32 {
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr p);
    public static string[] Windows(uint pid) {
        var list = new System.Collections.Generic.List<string>();
        EnumWindows((h, p) => {
            uint owner; GetWindowThreadProcessId(h, out owner);
            if (owner != pid || !IsWindowVisible(h)) return true;
            var title = new StringBuilder(256); GetWindowText(h, title, title.Capacity);
            var cls = new StringBuilder(128); GetClassName(h, cls, cls.Capacity);
            list.Add(cls + "|" + title);
            return true;
        }, IntPtr.Zero);
        return list.ToArray();
    }
}
'@

$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$emptyRoot = Join-Path $OutDir 'empty-dotnet-root'
New-Item -ItemType Directory -Force -Path $emptyRoot | Out-Null

$manifest = Join-Path $OutDir 'test-asinvoker.manifest'
@'
<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="MediaTools.BossKeyAgent" />
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3">
    <security>
      <requestedPrivileges>
        <requestedExecutionLevel level="asInvoker" uiAccess="false" />
      </requestedPrivileges>
    </security>
  </trustInfo>
</assembly>
'@ | Set-Content -LiteralPath $manifest -Encoding utf8

$project = Join-Path $RepoRoot 'winui/src/MediaTools.BossKeyAgent/MediaTools.BossKeyAgent.csproj'
$report = [ordered]@{ at = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'); emptyDotnetRoot = $emptyRoot; steps = @() }

function Publish-Agent([string]$dir, [string]$selfContained) {
    & dotnet publish $project -c Release -p:Platform=x64 -p:SelfContained=$selfContained `
        -p:ApplicationManifest=$manifest -p:PublishSingleFile=false -p:DebugType=None `
        -o $dir --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "agent publish 失败（SelfContained=$selfContained）：$LASTEXITCODE" }
}

function Invoke-Agent([string]$label, [string]$exe) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.WorkingDirectory = Split-Path -Parent $exe
    $psi.UseShellExecute = $false
    $psi.Environment['DOTNET_ROOT'] = $emptyRoot
    $psi.Environment['DOTNET_ROOT(x86)'] = $emptyRoot
    $psi.Environment['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    $process = [System.Diagnostics.Process]::Start($psi)
    $windows = @()
    for ($i = 0; $i -lt 24 -and -not $process.HasExited; $i++) {
        Start-Sleep -Milliseconds 250
        $windows = [AgentWin32]::Windows([uint32]$process.Id)
        if ($windows.Count -gt 0) { break }
    }
    $exited = $process.WaitForExit(5000)
    if (-not $exited) { $process.Kill($true); $process.WaitForExit(3000) | Out-Null }
    return [ordered]@{
        label = $label; exe = $exe; dialogs = $windows; exited = $exited
        exitCode = if ($exited) { $process.ExitCode } else { 'killed-after-dialog' }
    }
}

Publish-Agent (Join-Path $OutDir 'agent-fd') 'false'
Publish-Agent (Join-Path $OutDir 'agent-sc') 'true'
$report.steps += Invoke-Agent 'framework-dependent' (Join-Path $OutDir 'agent-fd/MediaTools.BossKeyAgent.exe')
$report.steps += Invoke-Agent 'self-contained' (Join-Path $OutDir 'agent-sc/MediaTools.BossKeyAgent.exe')

$scDir = Join-Path $OutDir 'agent-sc'
$report.selfContainedRuntime = foreach ($name in 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll') {
    [ordered]@{ name = $name; present = Test-Path (Join-Path $scDir $name) }
}
$report.frameworkRuntimeConfig = Get-Content (Join-Path $OutDir 'agent-fd/MediaTools.BossKeyAgent.runtimeconfig.json') -Raw
$report.selfContainedRuntimeConfig = Get-Content (Join-Path $scDir 'MediaTools.BossKeyAgent.runtimeconfig.json') -Raw

# 真正的生产输出（requireAdministrator）也核一遍静态依赖。
$prodDir = Join-Path $RepoRoot 'winui/src/MediaTools.BossKeyAgent/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64'
$report.productionOutput = [ordered]@{
    dir = $prodDir
    runtime = foreach ($name in 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll') {
        [ordered]@{ name = $name; present = Test-Path (Join-Path $prodDir $name) }
    }
    runtimeConfig = Get-Content (Join-Path $prodDir 'MediaTools.BossKeyAgent.runtimeconfig.json') -Raw
}

$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutDir 'agent-runtime-report.json') -Encoding utf8
$report | ConvertTo-Json -Depth 8
