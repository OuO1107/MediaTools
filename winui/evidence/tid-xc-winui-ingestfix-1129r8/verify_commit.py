#!/usr/bin/env python3
"""提交后只读复核：提交内五件源码须与明确指定的最终审计一致，且提交只含本单范围。"""
import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import subprocess
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]


def git(*args):
    return subprocess.check_output(['git', *args], cwd=ROOT)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--audit', type=Path, required=True)
    parser.add_argument('--commit', default='HEAD')
    args = parser.parse_args()
    audit = json.loads(args.audit.read_text(encoding='utf-8'))
    commit = git('rev-parse', args.commit).decode().strip()
    branch = git('branch', '--show-current').decode().strip()
    expected = {str(Path('winui') / path): digest for path, digest in audit['sources'].items()}
    checks = [{'name': '最终审计本身通过', 'passed': audit['result'] == 'PASS_NON_WINDOWS_ONLY'},
              {'name': '目标分支', 'passed': branch == 'feat/winui-1127'}]
    for path, digest in expected.items():
        committed = hashlib.sha256(git('show', commit + ':' + path)).hexdigest()
        current = hashlib.sha256((ROOT / path).read_bytes()).hexdigest()
        checks.append({'name': path, 'passed': committed == digest == current,
                       'committed_sha256': committed, 'audit_sha256': digest, 'current_sha256': current})
    files = git('diff-tree', '--no-commit-id', '--name-only', '-r', commit).decode().splitlines()
    prefix = str(HERE.relative_to(ROOT)) + '/'
    allowed_sources = {'winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs',
                       'winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs', 'winui/tests/IngestVerifySelfTest.cs'}
    outside = [path for path in files if path not in allowed_sources and not path.startswith(prefix)]
    checks.append({'name': '提交范围', 'passed': bool(files) and not outside, 'outside': outside, 'file_count': len(files)})
    merged = subprocess.run(['git', 'merge-base', '--is-ancestor', commit, 'master'], cwd=ROOT, check=False)
    checks.append({'name': '未合并master', 'passed': merged.returncode == 1})
    result = {'task_id': HERE.name, 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'branch': branch, 'commit': commit, 'audit': str(args.audit.resolve()), 'files': files, 'checks': checks,
              'result': 'PASS' if all(row['passed'] for row in checks) else 'FAIL'}
    target = HERE / ('postcommit-' + datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f') + '.json')
    target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(json.dumps({'result': result['result'], 'commit': commit, 'checks': len(checks),
                      'failures': [row for row in checks if not row['passed']], 'report': str(target)}, ensure_ascii=False, indent=2))
    return 0 if result['result'] == 'PASS' else 1


if __name__ == '__main__':
    raise SystemExit(main())
