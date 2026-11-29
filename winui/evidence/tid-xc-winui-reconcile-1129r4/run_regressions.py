#!/usr/bin/env python3
"""按原口径顺序执行三个轻量回归入口；保留阻项/旧失败，不并行挤占内存。"""
from datetime import datetime
import json
import os
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]


def main():
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    work = BASE / ('regression-' + stamp)
    work.mkdir()
    steps = [
        ('restore-48-sorter-60', [sys.executable, '-I', '-B', BASE / 'verify_restore.py', '--sdk-winui', ROOT / 'winui'], 0),
        ('ingest-new-and-legacy', [sys.executable, '-I', '-B', BASE / 'run_ingest_checks.py', '--mode', 'service'], 2),
        ('ui-types', [sys.executable, '-I', '-B', BASE / 'run_ingest_checks.py', '--mode', 'ui-types'], 0),
    ]
    report = {'task_id': 'tid-xc-winui-reconcile-1129r4', 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'steps': [], 'expected_rc2_reason': '收卡既有 1 BLOCKED_WINDOWS＋5 OBSOLETE_ASSERTION_NOT_PASS，未计全绿'}
    success = True
    for name, command, expected in steps:
        result = subprocess.run(list(map(str, command)), cwd=ROOT,
                                env=dict(os.environ, PYTHONDONTWRITEBYTECODE='1', TZ='Asia/Shanghai'),
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=480)
        log = work / (name + '.log')
        log.write_text(result.stdout)
        report['steps'].append({'name': name, 'command': list(map(str, command)), 'expected_rc': expected,
                                'actual_rc': result.returncode, 'log': str(log.relative_to(BASE))})
        print(name, 'rc=' + str(result.returncode), 'expected=' + str(expected), flush=True)
        print(result.stdout, end='', flush=True)
        success &= result.returncode == expected
    report['result'] = 'EXPECTED_EXITS_RECORDED_NOT_ALL_TESTS_GREEN' if success else 'UNEXPECTED_FAILURE'
    (work / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print('回归聚合：', work / 'report.json', flush=True)
    return 0 if success else 1


if __name__ == '__main__':
    raise SystemExit(main())
