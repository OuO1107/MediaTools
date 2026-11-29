#!/usr/bin/env python3
"""重放原反例或正向回归；仅 Roslyn 小夹具和源码控制流，不调用构建/还原。"""
from datetime import datetime
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
R3 = ROOT / 'winui/evidence/tid-xc-winui-reconcile-1129r3'


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def section(text, start, end):
    return text[text.index(start):text.index(end, text.index(start))]


def button_checks(source=None):
    source = source or ROOT / 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs'
    page = source.read_text()
    scan = section(page, '        private async void OnScan(', '        private async void OnStart(')
    tail = scan[scan.rindex('            finally'):]
    sync = section(page, '        private void SyncSharedManifest(', '        private void RefreshOptions(')
    end = section(page, '        private void EndOperation(', '        private void OnProgressTick(')
    refresh = section(page, '        private void RefreshOptions(', '        private void OnOptionSelectionChanged(')
    sync_index = tail.index('SyncSharedManifest();')
    conditions = {
        'scan_ends_operation_before_sync': tail.index('EndOperation();') < sync_index,
        'end_clears_busy_before_refresh': end.index('_cancellation = null;') < end.index('RefreshOptions();'),
        'refresh_calls_update_controls': 'UpdateControls();' in refresh,
        'sync_reads_current_manifest_and_undone': '_manifestPath = _tasks.RecentManifest;' in sync
            and '_manifestUndone = _tasks.RecentUndone;' in sync,
        'scan_refreshes_controls_after_sync': 'UpdateControls();' in tail[sync_index:],
        'undo_gate_uses_current_manifest': bool(re.search(
            r'UndoButton\.IsEnabled\s*=\s*!IsLocked\s*&&\s*!_manifestUndone\s*&&\s*!string\.IsNullOrWhiteSpace\(_manifestPath\)', page)),
    }
    # 按实际 finally 调用序列驱动状态模型；模型不冒充真实 WinUI 控件运行。
    calls = re.findall(r'\b(EndOperation|SyncSharedManifest|UpdateControls)\(\);', tail)
    cases = []
    for old_name, old_manifest, old_undone in [('empty', '', False), ('undone', 'old.json', True)]:
        for new_name, new_manifest, new_undone in [('undoable', 'new.json', False), ('undone', 'new.json', True)]:
            state = {'busy': True, 'manifest': old_manifest, 'undone': old_undone, 'enabled': False}
            for call in calls:
                if call == 'EndOperation':
                    state['busy'] = False
                if call == 'SyncSharedManifest':
                    state['manifest'], state['undone'] = new_manifest, new_undone
                if call in ('EndOperation', 'UpdateControls'):
                    state['enabled'] = not state['busy'] and not state['undone'] and bool(state['manifest'])
            expected = not new_undone and bool(new_manifest)
            cases.append({'old': old_name, 'new': new_name, 'expected_enabled': expected,
                          'actual_enabled': state['enabled'], 'pass': state['enabled'] == expected})
    return {'kind': '当前源码控制流＋收尾状态模型，不是 Windows WinUI 运行',
            'source_sha256': digest(source), 'conditions': conditions, 'calls': calls, 'cases': cases,
            'pass': all(conditions.values()) and all(case['pass'] for case in cases)}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--expect', choices=['before', 'after'], required=True)
    args = parser.parse_args()
    work = BASE / (args.expect + '-' + datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f'))
    work.mkdir()
    report = {'task_id': 'tid-xc-winui-reconcile-1129r4', 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'expect': args.expect, 'steps': [], 'button': button_checks(),
              'not_run': ['Windows真实WinUI并发界面复现', 'MSBuild/XAML/全量构建/依赖还原']}
    try:
        original = R3 / 'seams-20261129-140623-484793/CoordinatorSeamSelfTest.rsp'
        lines = original.read_text().splitlines()
        fixture = BASE / 'original/ReportCollisionRepro.cs' if args.expect == 'before' else BASE / 'ReportIsolationSelfTest.cs'
        main_type = 'ReportCollisionRepro' if args.expect == 'before' else 'ReportIsolationSelfTest'
        output = work / (main_type + '.dll')
        lines = ['-out:"' + str(output) + '"' if line.startswith('-out:') else
                 '-main:' + main_type if line.startswith('-main:') else
                 '"' + str(fixture) + '"' if line.endswith('/CoordinatorSeamSelfTest.cs"') else line for line in lines]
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
            result = subprocess.run(list(map(str, command)), cwd=ROOT, env=env, text=True,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            report['steps'].append({'label': label, 'command': list(map(str, command)), 'rc': result.returncode, 'output': result.stdout})
            print(label, result.returncode, flush=True)
            print(result.stdout, end='', flush=True)
            assert result.returncode == 0, label
            if label == 'runtime':
                expected = 'REPRODUCED_WRONG_BATCH_CSV' if args.expect == 'before' else 'SAME_SECOND_REPORTS_ISOLATED'
                assert expected in result.stdout
        report['source_sha256'] = {str(path): digest(path) for path in [
            ROOT / 'src/MediaTools.Modules/Sorter/SorterService.cs',
            ROOT / 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs',
            ROOT / 'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs',
            ROOT / 'winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs', fixture]}
        if args.expect == 'before':
            assert not report['button']['pass'], '改前按钮反例没有变红'
            report['result'] = 'EXPECTED_BEFORE_DEFECTS_REPRODUCED_NOT_PASS'
        else:
            report['button_baseline'] = button_checks(BASE / 'backups/winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs')
            assert report['button_baseline']['conditions']['undo_gate_uses_current_manifest'], '旧门禁提取失败'
            assert not report['button_baseline']['conditions']['scan_refreshes_controls_after_sync'], '改前控制流没有变红'
            assert sum(not case['pass'] for case in report['button_baseline']['cases']) == 2, '改前状态模型未复现两个按钮反例'
            assert report['button']['pass'], '扫描收尾按钮控制流未通过'
            report['result'] = 'PASS_REPORT_ISOLATION_AND_BUTTON_SOURCE_ONLY'
        code = 0
    except (OSError, AssertionError, subprocess.TimeoutExpired) as error:
        report.update(result='FAIL_OR_INCONCLUSIVE', error=str(error))
        code = 1
    (work / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print(report['result'], work / 'report.json')
    return code


if __name__ == '__main__':
    raise SystemExit(main())
