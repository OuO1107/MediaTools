#!/usr/bin/env python3
"""串行复跑四套，限制局部检查时长，原始失败/阻项不改写为通过。"""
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
    report = {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'steps': []}
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE='1', TZ='Asia/Shanghai')

    def run(label, argv, expected=0):
        command = [sys.executable, '-B', '-I', *map(str, argv)]
        log = BASE / (label + '.log')
        with log.open('x') as stream:
            try:
                result = subprocess.run(command, cwd=ROOT, env=env, text=True, stdout=stream,
                                        stderr=subprocess.STDOUT, timeout=590)
                rc = result.returncode
            except subprocess.TimeoutExpired:
                rc = 124
        step = {'label': label, 'command': command, 'rc': rc, 'expected_rc': expected,
                'expected_exit': rc == expected, 'log': str(log.relative_to(BASE)),
                'finished': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat()}
        report['steps'].append(step)
        (BASE / 'suite-progress.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
        print(label, 'rc=' + str(rc), 'expected=' + str(expected), flush=True)
        return rc == expected

    ok = run('bosskey317-run', [BASE / 'bosskey317/run_all.py'])
    ok = run('settings-production-run', [BASE / 'run_settings_checks.py', '--mode', 'production']) and ok
    restore_ok = run('sorttl-restore-run', [BASE / 'verify_restore.py', '--settings-ui', ROOT / 'winui/src/MediaTools.WinUI'])
    ok = restore_ok and ok
    if restore_ok:
        reports = sorted(BASE.glob('check-*/report.json'))
        assert len(reports) == 1
        baseline = reports[0]
        ok = run('sorttl-extra-run', [BASE / 'verify_extra.py', '--baseline-report', baseline]) and ok
        ok = run('sorttl-review-run', [BASE / 'verify_review.py', '--baseline-report', baseline, '--phase', 'green']) and ok
    ok = run('ingest-service-run', [BASE / 'run_ingest_checks.py', '--mode', 'service'], expected=2) and ok
    ok = run('ingest-ui-types-run', [BASE / 'run_ingest_checks.py', '--mode', 'ui-types']) and ok
    report['result'] = 'EXPECTED_EXITS_RECORDED_NOT_ALL_TESTS_GREEN' if ok else 'UNEXPECTED_FAILURE'
    (BASE / 'suites.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    return 0 if ok else 1


if __name__ == '__main__':
    raise SystemExit(main())
