"""独立临时应用实跑生产替换脚本；每次只停止本次脚本创建的精确 PID。"""
import ctypes
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase2'
PWSH = Path(shutil.which('pwsh'))
DOTNET = Path(shutil.which('dotnet'))
FLAGS = subprocess.CREATE_NO_WINDOW


def run(command, log, timeout=70):
    result = subprocess.run(list(map(str, command)), capture_output=True, timeout=timeout, creationflags=FLAGS)
    log.write_bytes(result.stdout + result.stderr)
    return result.returncode


def stop_fixture(pid):
    kernel = ctypes.windll.kernel32
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = kernel.OpenProcess(0x00100001, False, pid)
    if handle:
        try:
            kernel.TerminateProcess(ctypes.c_void_p(handle), 0)
            kernel.WaitForSingleObject(ctypes.c_void_p(handle), 5000)
        finally:
            kernel.CloseHandle(ctypes.c_void_p(handle))


def main():
    workspace = OUT / ('installer-fixture-' + uuid.uuid4().hex)
    source = workspace / 'fixture-app'
    source.mkdir(parents=True)
    # 夹具是独立的无窗口 .NET 程序，阻止继承仓库旧 WPF 的目录属性。
    (source / 'Directory.Build.props').write_text('<Project />', encoding='utf-8')
    (source / 'Fixture.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>WinExe</OutputType><AssemblyName>MediaTools.WinUI</AssemblyName><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>''', encoding='utf-8')
    (source / 'Program.cs').write_text('''using System.Diagnostics;
File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "starts.txt"), Environment.ProcessId + "|" + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "version.txt")).Trim() + Environment.NewLine);
if (File.Exists(Path.Combine(AppContext.BaseDirectory, "fail-start.flag"))) return;
Thread.Sleep(30000);
''', encoding='utf-8')
    publish = workspace / 'publish'
    assert run([DOTNET, 'publish', source / 'Fixture.csproj', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-o', publish, '--verbosity', 'minimal'], workspace / 'fixture-build.log') == 0
    results = []
    for mode in ('success', 'locked-copy', 'early-exit'):
        case = workspace / mode
        install, work = case / 'application', case / 'work'
        stage = work / 'staged'
        shutil.copytree(publish, install)
        shutil.copytree(publish, stage)
        (install / 'version.txt').write_text('old', encoding='utf-8')
        (stage / 'version.txt').write_text('new', encoding='utf-8')
        if mode == 'early-exit':
            (stage / 'fail-start.flag').write_text('fixture only', encoding='utf-8')
        plan = work / 'install-plan.json'
        plan.write_text(json.dumps({'ProcessId': 2147483647, 'ProcessStartUtcTicks': '0', 'InstallDirectory': str(install), 'WorkingDirectory': str(work), 'StageDirectory': str(stage), 'Executable': 'MediaTools.WinUI.exe'}), encoding='utf-8')
        lock = None
        if mode == 'locked-copy':
            # 共享读允许备份，但拒绝覆盖写；生产脚本必须保留旧字节并重新拉起旧版。
            kernel = ctypes.windll.kernel32
            kernel.CreateFileW.restype = ctypes.c_void_p
            lock = kernel.CreateFileW(str(install / 'version.txt'), 0x80000000, 1, None, 3, 0, None)
            assert lock != ctypes.c_void_p(-1).value
        try:
            exit_code = run([PWSH, '-NoProfile', '-NonInteractive', '-WindowStyle', 'Hidden', '-File', ROOT / 'winui/src/MediaTools.Services/Updates/Install-Update.ps1', '-Plan', plan], case / 'helper-output.log')
        finally:
            if lock:
                ctypes.windll.kernel32.CloseHandle(ctypes.c_void_p(lock))
        starts_file = install / 'starts.txt'
        deadline = time.monotonic() + 5
        while not starts_file.exists() and time.monotonic() < deadline:
            time.sleep(.1)
        lines = starts_file.read_text(encoding='utf-8').splitlines() if starts_file.exists() else []
        try:
            version = (install / 'version.txt').read_text(encoding='utf-8')
            log = (work / 'install.log').read_text(encoding='utf-8-sig')
            if mode == 'success':
                assert exit_code == 0 and version == 'new' and lines[-1].endswith('|new'), (mode, exit_code, log)
                assert not stage.exists() and (work / 'backup.bak/version.txt').read_text(encoding='utf-8') == 'old'
            else:
                assert exit_code == 1 and version == 'old' and lines[-1].endswith('|old'), (mode, exit_code, log, lines)
                assert 'Rollback complete; old application restarted' in log
                assert not (install / 'fail-start.flag').exists()
            results.append({'case': mode, 'result': 'PASS', 'helper_exit': exit_code, 'version': version, 'starts': lines, 'log': str(work / 'install.log')})
        finally:
            for line in lines:
                stop_fixture(int(line.split('|')[0]))
    report = {'at': datetime.now().astimezone().isoformat(), 'workspace': str(workspace), 'cases': results}
    (OUT / 'installer-results.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
