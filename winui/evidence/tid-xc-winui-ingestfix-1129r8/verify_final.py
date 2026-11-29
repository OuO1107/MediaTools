#!/usr/bin/env python3
"""核对明确指定的最终报告、源码快照和范围；不以旧报告或文件名新旧推断通过。"""
import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[1]
ROOT = WINUI.parent


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for mode in ('service', 'legacy', 'ui-types', 'controls'):
        parser.add_argument('--' + mode, type=Path, required=True)
    args = parser.parse_args()
    checks = []

    def check(name, condition, detail=None):
        checks.append({'name': name, 'passed': bool(condition), 'detail': detail})

    def load(path):
        return json.loads(path.read_text(encoding='utf-8'))

    def report_sources(data, label, mutated=False):
        records = data.get('sources', {})
        check(label + '有源码快照', bool(records))
        for path, info in records.items():
            original = Path(path)
            expected = info.get('final_sha256', info.get('sha256'))
            snapshot = Path(info['snapshot'])
            check(label + '最终源码哈希:' + original.name, sha(original) == expected)
            check(label + '快照字节哈希:' + original.name,
                  sha(snapshot) == info.get('snapshot_sha256', expected))
            if not mutated:
                check(label + '无故障注入:' + original.name, sha(snapshot) == expected)
        check(label + '运行期间源码未变化', not data.get('source_changed_after_snapshot', []))

    reports = {}
    for mode in ('service', 'legacy', 'ui_types'):
        path = getattr(args, mode).resolve()
        data = load(path)
        reports[mode] = data
        check(mode + '结果通过', data.get('result') == 'PASS_NON_WINDOWS_ONLY')
        check(mode + '所有步骤通过', bool(data.get('steps')) and all(step['returncode'] == 0 for step in data['steps']))
        check(mode + '无失败项', not data.get('failures', []))
        report_sources(data, mode)
        for path, expected in data.get('references', {}).items():
            check(mode + '引用未变:' + Path(path).name, sha(Path(path)) == expected)

    service = reports['service']['service_results']
    cases = service['cases']
    check('服务所有用例真实通过', len(cases) == 22 and all(case['result'] == 'PASS' for case in cases))
    check('服务断言逐项对账', service['assertions'] == sum(case['assertions'] for case in cases))
    reopened = reports['service']['reopen_results']
    check('六类独立进程重开通过', len(reopened) == 6 and all(item['result'] == 'PASS' for item in reopened))
    legacy_text = '\n'.join(step['output'] for step in reports['legacy']['steps'])
    match = re.search(r'PASS (\d+) assertions', legacy_text)
    check('旧安全回归断言存在', match is not None)

    control_summary = load(args.controls)
    expected_names = {name + '-' + kind for name in ('badfile', 'cancel', 'opens') for kind in ('positive', 'negative')}
    rows = control_summary['results']
    check('三组正负控完整通过', control_summary['result'] == 'PASS'
          and {row['name'] for row in rows} == expected_names and len(rows) == 6
          and all(row['passed'] for row in rows))
    controls = {}
    for row in rows:
        data = load(Path(row['report']))
        controls[row['name']] = data
        negative = row['name'].endswith('-negative')
        check(row['name'] + '结论', data['result'] == ('EXPECTED_REJECTION' if negative else 'PASS_NON_WINDOWS_ONLY'))
        report_sources(data, row['name'], negative)
        if negative:
            patch = Path(row['report']).parent / 'mutation.patch'
            check(row['name'] + '实际注入留diff', patch.is_file() and patch.stat().st_size > 0)
            check(row['name'] + '生产快照确有变化', any(info['snapshot_sha256'] != info['final_sha256'] for info in data['sources'].values()))
        if 'trace_sha256' in data:
            trace = Path(row['report']).parent / 'openat.strace'
            check(row['name'] + '原始系统调用证据未变', sha(trace) == data['trace_sha256'])
    check('坏项零读回与双哈希负控精确值',
          controls['badfile-positive']['observed_read_opens'] == {'Source': 1, 'Destination': 0, 'CorruptBackup': 0}
          and controls['badfile-negative']['observed_read_opens'] == {'Source': 1, 'Destination': 1, 'CorruptBackup': 1})
    opens = controls['opens-positive']['observed_read_opens']
    extra = controls['opens-negative']['observed_read_opens']
    check('连续重开负控逐文件精确1对2', len(opens) == 4 and opens.keys() == extra.keys()
          and all(value == 1 for value in opens.values()) and all(value == 2 for value in extra.values()))

    baseline = load(HERE / 'baseline.json')
    changed_protected = [path for path, expected in baseline['protected_sources'].items() if sha(ROOT / path) != expected]
    check('非收卡源码未变', not changed_protected, {'count': len(baseline['protected_sources']), 'changed': changed_protected})
    for info in baseline['sources'].values():
        check('r6原样备份未变:' + Path(info['backup']).name, sha(ROOT / info['backup']) == info['sha256'])

    ui = WINUI / 'src/MediaTools.WinUI/Pages'
    cs = (ui / 'IngestPage.xaml.cs').read_text(encoding='utf-8')
    xaml = (ui / 'IngestPage.xaml').read_text(encoding='utf-8')
    service_text = (WINUI / 'src/MediaTools.WinUI/Ingest/CardIngestService.cs').read_text(encoding='utf-8')
    tree = ET.fromstring(xaml)
    key = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
    controls_xaml = {node.attrib[key]: node for node in tree.iter() if key in node.attrib}
    check('页面复制与核验结果分开', all(name in controls_xaml for name in ('CopySummaryText', 'VerificationSummaryText')))
    check('页面进度含无障碍名称', all('AutomationProperties.Name' in controls_xaml[name].attrib for name in ('OperationProgress', 'VerificationProgress')))
    complete = cs[cs.index('private async Task CompleteCopyAsync'):cs.index('private async Task AutoOpenCopiedDirectoriesAsync')]
    check('拷贝结果先于后台核验', complete.index('ShowResult()') < complete.index('UpdateControls()') < complete.index('_service.VerifyAsync'))
    check('自动打开不等核验通过', complete.index('_service.VerifyAsync') < complete.index('await AutoOpenCopiedDirectoriesAsync') < complete.index('await verification'))
    check('继续入口共用已回归的状态谓词', '_session?.CanContinueVerification == true' in cs
          and 'CanContinueVerification => Files.Any(file => file.State == IngestState.Copied)' in service_text
          and '|| (AllCopied && VerificationState == IngestVerificationState.Incomplete);' in service_text)
    check('保留源卡及坏项补救提示', '保持原卡连接' in xaml and '源卡不在' in xaml and 'Click="OnRetry"' in xaml)
    check('有原生清单选择与继续事件接线', all(token in cs for token in ('FileOpenPicker', 'LoadManifestAsync', 'OnContinueVerification')))
    check('XAML未变，未重设计界面', sha(ui / 'IngestPage.xaml') == baseline['sources']['src/MediaTools.WinUI/Pages/IngestPage.xaml']['sha256'])
    diff = subprocess.run(['git', 'diff', '--check', '--', 'winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs',
                           'winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs', 'winui/tests/IngestVerifySelfTest.cs'],
                          cwd=ROOT, capture_output=True, text=True, check=False)
    check('精确补丁空白检查', diff.returncode == 0, diff.stdout + diff.stderr)
    for command in ([sys.executable, '-I', str(HERE / 'test_evidence_parser.py'), '-v'],
                    ['pyright', str(HERE / 'run_checks.py'), str(HERE / 'test_evidence_parser.py'), str(Path(__file__))]):
        result = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, timeout=90, check=False)
        check('验证脚本自检:' + str(command[0]), result.returncode == 0,
              {'command': command, 'returncode': result.returncode, 'output': result.stdout + result.stderr})
    final_sources = {name: sha(WINUI / name) for name in baseline['sources']}
    result = {'task_id': HERE.name, 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'result': 'PASS_NON_WINDOWS_ONLY' if all(item['passed'] for item in checks) else 'FAIL',
              'sources': final_sources, 'service_cases': len(cases), 'service_assertions': service['assertions'],
              'legacy_assertions': int(match.group(1)) if match else None, 'reopen_results': reopened,
              'protected_source_count': len(baseline['protected_sources']), 'checks': checks,
              'reports': {mode: str(getattr(args, mode).resolve()) for mode in ('service', 'legacy', 'ui_types', 'controls')},
              'not_run': ['Windows/WinUI/XAML 构建', 'Windows 原生界面和截图', '真实卡/读卡器/拔插/冷盘吞吐']}
    target = HERE / ('audit-' + datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f') + '.json')
    target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    failures = [item for item in checks if not item['passed']]
    print(json.dumps({'result': result['result'], 'checks': len(checks), 'failures': failures, 'report': str(target)}, ensure_ascii=False, indent=2))
    return 1 if failures else 0


if __name__ == '__main__':
    raise SystemExit(main())
