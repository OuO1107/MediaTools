#!/usr/bin/env python3
"""只在本轮夹具运行评审反例，证明错误而非报修好，不写生产文件。"""
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]


def main():
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    work = BASE / ('review-repro-' + stamp)
    work.mkdir()
    report = {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'steps': [],
              'not_run': ['Windows真实WinUI并发界面复现', 'MSBuild/XAML/全量构建']}
    source = ROOT / 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs'
    page = source.read_text()
    scan = page[page.index('        private async void OnScan('):page.index('        private async void OnStart(')]
    sync = page[page.index('        private void SyncSharedManifest('):page.index('        private void RefreshOptions(')]
    end = page[page.index('        private void EndOperation('):page.index('        private void OnProgressTick(')]
    refresh = page[page.index('        private void RefreshOptions('):page.index('        private void OnOptionSelectionChanged(')]
    report['button_source_only'] = {
        'scan_finally_end_before_sync': scan.index('EndOperation();') < scan.index('SyncSharedManifest();'),
        'end_clears_busy_then_refreshes': end.index('_cancellation = null;') < end.index('RefreshOptions();'),
        'refresh_updates_controls': 'UpdateControls();' in refresh,
        'sync_changes_manifest_but_does_not_update_controls': '_manifestPath = _tasks.RecentManifest;' in sync and 'UpdateControls();' not in sync,
        'no_refresh_after_scan_sync': 'UpdateControls();' not in scan[scan.index('SyncSharedManifest();'):],
        'kind': '当前源码控制流核查，不是WinUI运行复现',
    }
    try:
        original = BASE / 'seams-20261129-140623-484793/CoordinatorSeamSelfTest.rsp'
        lines = original.read_text().splitlines()
        output = work / 'ReportCollisionRepro.dll'
        lines = ['-out:"' + str(output) + '"' if line.startswith('-out:') else
                 '-main:ReportCollisionRepro' if line.startswith('-main:') else
                 '"' + str(BASE / 'ReportCollisionRepro.cs') + '"' if line.endswith('/CoordinatorSeamSelfTest.cs"') else line for line in lines]
        lines.append('"' + str(ROOT / 'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs') + '"')
        rsp = work / 'compile.rsp'
        rsp.write_text('\n'.join(lines) + '\n')
        sdk = ROOT / 'winui/.tools/dotnet-10.0.100'
        host = sdk / 'dotnet'
        compiler = sdk / 'sdk/10.0.100/Roslyn/bincore/csc.dll'
        output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions': {
            'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}))
        env = dict(os.environ, DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1', TZ='Asia/Shanghai', PYTHONDONTWRITEBYTECODE='1')
        for name in ['HOME', 'APPDATA', 'LOCALAPPDATA', 'XDG_CONFIG_HOME', 'XDG_DATA_HOME', 'DOTNET_CLI_HOME', 'TMPDIR']:
            directory = work / name.lower()
            directory.mkdir()
            env[name] = str(directory)
        for label, command in [('compile', [host, compiler, '-noconfig', '@' + str(rsp)]),
                               ('runtime', [host, output, work / 'fixtures'])]:
            result = subprocess.run(list(map(str, command)), cwd=work, env=env, text=True,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            report['steps'].append({'label': label, 'command': list(map(str, command)), 'rc': result.returncode, 'output': result.stdout})
            print(label, result.returncode, flush=True)
            print(result.stdout, end='', flush=True)
            assert result.returncode == 0, label
            if label == 'runtime':
                assert 'REPRODUCED_WRONG_BATCH_CSV' in result.stdout
        report['source_sha256'] = {str(path): hashlib.sha256(path.read_bytes()).hexdigest() for path in [
            source, ROOT / 'src/MediaTools.Modules/Sorter/SorterService.cs',
            ROOT / 'winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs', BASE / 'ReportCollisionRepro.cs']}
        report['result'] = 'CONFIRMED_REPORT_COLLISION_NOT_FIXED'
        code = 0
    except (OSError, AssertionError, subprocess.TimeoutExpired) as error:
        report.update(result='REPRO_INCONCLUSIVE', error=str(error))
        code = 1
    (work / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print(report['result'], work / 'report.json')
    return code


if __name__ == '__main__':
    raise SystemExit(main())
