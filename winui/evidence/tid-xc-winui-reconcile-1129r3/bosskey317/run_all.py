#!/usr/bin/env python3
"""r3 原断言 275 项＋r5 原断言 42 项；合后主树复验；不运行 MSBuild、全量构建或 Windows API。"""
from pathlib import Path
from datetime import datetime
from zoneinfo import ZoneInfo
import hashlib
import json
import os
import subprocess
import sys

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[2]
CASES = [
    ('r3 基线139项', ['run_checks.py', '--mode', 'logic'], 0, '139 assertions PASS', 139),
    ('r3 退出持久化80项', ['run_checks.py', '--mode', 'recovery'], 0, '新增退出/账本断言 80，失败 0', 80),
    ('r3 身份fail-closed5项', ['run_regressions.py'], 0, 'PASS identity=1460: sent=0, pending=1', 5),
    ('r3 隐藏恢复守卫51项', ['run_race_checks.py'], 0, '原文方法竞态断言 51，失败 0', 51),
    ('平台局部类型检查', ['run_checks.py', '--mode', 'platform-types'], 0, '证据：', 0),
    ('UI局部类型检查', ['run_checks.py', '--mode', 'ui-types'], 0, '证据：', 0),
    ('r3 改前身份负控', ['run_regressions.py', '--baseline'], 1, 'FAIL identity=5: sent=1, pending=0', 0),
    ('r3 改前退出丢账负控', ['run_checks.py', '--mode', 'exit-baseline'], 1, '新增退出/账本断言 15，失败 5', 0),
    ('r3 改前隐藏守卫负控', ['run_race_checks.py', '--baseline'], 1, '原文方法竞态断言 2，失败 1', 0),
    ('r5 两处新回归42项', ['run_new_checks.py'], 0, 'R5_PAUSE assertions=16 failed=0', 42),
    ('r5 改前两处缺陷负控', ['run_new_checks.py', '--baseline'], 1, 'R5_PAUSE assertions=16 failed=12', 0),
]


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    sources = {str(p.relative_to(WINUI)): sha(p) for folder in ('src', 'tests', 'tools')
               for p in (WINUI / folder).rglob('*') if p.is_file() and '.deja' not in p.parts and '__pycache__' not in p.parts}
    start = json.loads((HERE / 'START.json').read_text())
    copied_suite_unchanged = all(sha(HERE / path) == digest for path, digest in start['copied_suite'].items())
    old_root = WINUI.parent.parent / 'wt-bosskey/winui/evidence/tid-xc-winui-bosskeyfix-1129r3'
    old_evidence = {str(p.relative_to(old_root)): sha(p) for p in old_root.rglob('*') if p.is_file() and '.deja' not in p.parts}
    report = {'task_id': 'tid-xc-winui-reconcile-1129r3', 'at': stamp, 'sources': sources, 'steps': [],
              'adapted_local_suite_hashes_unchanged': copied_suite_unchanged,
              'r3_evidence_before': old_evidence,
              'copied_report_task_id_note': 'C# 测试及负控字节未改；Python 只适配合后主树路径、现成托盘引用、完整事件字段生成器及本轮归属。子报告保留历史 task_id，实际输入与产物由本轮聚合核验。',
              'not_run': ['MSBuild/全量构建/依赖还原/XAML编译', 'Win32/COM/真实命名管道/UAC/热键/Windows ACL', 'WinUI 实交互与截图']}
    env = dict(os.environ)
    env.update(PYTHONDONTWRITEBYTECODE='1', TZ='Asia/Shanghai')
    for index, (label, argv, expected, marker, assertions) in enumerate(CASES, 1):
        before = set(HERE.glob('*/report.json'))
        command = [sys.executable, '-B', '-I', str(HERE / argv[0]), *argv[1:]]
        try:
            result = subprocess.run(command, cwd=WINUI.parent, env=env, text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=300)
            output, rc = result.stdout, result.returncode
        except subprocess.TimeoutExpired as error:
            output, rc = str(error), 124
        paths = sorted(set(HERE.glob('*/report.json')) - before)
        child_reports = [json.loads(p.read_text()) for p in paths]
        passed = rc == expected and marker in output and len(child_reports) == 1
        if child_reports:
            child = child_reports[0]
            if expected == 0:
                passed &= child.get('result') == 'PASS_NON_WINDOWS_ONLY'
                if argv[0] == 'run_new_checks.py':
                    passed &= [(s.get('assertions'), s.get('failed')) for s in child.get('suites', [])] == [(26, 0), (16, 0)]
            elif argv[0] == 'run_new_checks.py':
                suites = child.get('suites', [])
                passed &= [(s.get('assertions'), s.get('failed')) for s in suites] == [(26, 9), (16, 12)]
                passed &= all(s.get('compiled') and len(s['steps']) == 2 and s['steps'][1]['returncode'] == 1 for s in suites)
            else:
                steps = child.get('steps', [])
                passed &= len(steps) == 2 and steps[0]['returncode'] == 0 and steps[1]['returncode'] == 1
        log = HERE / f'full-step-{stamp}-{index:02d}.log'
        log.write_text(output)
        report['steps'].append({'label': label, 'command': command, 'returncode': rc, 'expected_returncode': expected,
                                'expected_marker': marker, 'passed': bool(passed), 'positive_assertions': assertions,
                                'reports': [str(p.relative_to(HERE)) for p in paths], 'output_log': log.name, 'output': output})
        print(('PASS ' if passed else 'FAIL ') + label + ' rc=' + str(rc), flush=True)
        if not passed:
            print(output, flush=True)
    report['positive_assertions'] = sum(s['positive_assertions'] for s in report['steps'] if s['passed'])
    report['sources_unchanged_during_run'] = all((WINUI / p).is_file() and sha(WINUI / p) == value for p, value in sources.items())
    old_after = {str(p.relative_to(old_root)): sha(p) for p in old_root.rglob('*') if p.is_file() and '.deja' not in p.parts}
    report['r3_evidence_unchanged'] = old_evidence == old_after
    report['result'] = 'PASS_NON_WINDOWS_ONLY' if all([
        copied_suite_unchanged, report['sources_unchanged_during_run'], report['r3_evidence_unchanged'],
        report['positive_assertions'] == 317, all(s['passed'] for s in report['steps'])]) else 'FAIL'
    target = HERE / ('RUN-ALL-' + stamp + '.json')
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print(report['result'] + ' positive_assertions=' + str(report['positive_assertions']) + ' ' + str(target), flush=True)
    return 0 if report['result'] == 'PASS_NON_WINDOWS_ONLY' else 1


if __name__ == '__main__':
    sys.exit(main())
