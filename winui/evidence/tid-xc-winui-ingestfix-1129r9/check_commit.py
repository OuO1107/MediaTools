#!/usr/bin/env python3
"""只读复核指定提交、最终证据哈希与范围；结果另存，不构建、不修改源码。"""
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


def sha(data):
    return hashlib.sha256(data).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--commit', default='HEAD')
    args = parser.parse_args()
    commit = git('rev-parse', args.commit).decode().strip()
    selection = json.loads((HERE / 'selected-evidence.json').read_text())
    manifest = json.loads((HERE / 'commit-files.json').read_text())
    audit_path = ROOT / selection['audit']['path']
    audit = json.loads(audit_path.read_text())
    checks = []

    def check(name, passed, detail=None):
        checks.append({'name': name, 'passed': bool(passed), 'detail': detail})

    check('目标分支', git('branch', '--show-current').decode().strip() == 'feat/winui-1127')
    check('最终审计通过', audit['result'] == 'PASS_NON_WINDOWS_ONLY'
          and len(audit['checks']) == 572 and all(row['passed'] for row in audit['checks']))
    for label, info in {**selection['reports'], 'audit': selection['audit']}.items():
        check('指定证据未变:' + label, sha((ROOT / info['path']).read_bytes()) == info['sha256'])
    for path, expected in audit['sources'].items():
        name = 'winui/' + path
        check('源码三方哈希:' + name,
              sha(git('show', commit + ':' + name)) == expected == sha((ROOT / name).read_bytes()))
    files = git('diff-tree', '--no-commit-id', '--name-only', '-z', '-r', commit).decode().rstrip('\0').split('\0')
    check('提交精确文件集', sorted(files) == sorted(manifest['files']), {'count': len(files)})
    for path, expected in manifest['files'].items():
        check('提交证据字节:' + path,
              sha(git('show', commit + ':' + path)) == expected == sha((ROOT / path).read_bytes()))
    baseline = json.loads((ROOT / 'winui/evidence/tid-xc-winui-ingestfix-1129r8/baseline.json').read_text())
    protected = [path for path, digest in baseline['protected_sources'].items()
                 if sha((ROOT / path).read_bytes()) != digest]
    check('非收卡源码未变', not protected, {'count': len(baseline['protected_sources']), 'changed': protected})
    check('范围外gitignore未变', sha((ROOT / '.gitignore').read_bytes()) == selection['out_of_scope_gitignore_sha256'])
    check('master未移动', git('rev-parse', 'master').decode().strip() == manifest['master_before'])
    merged = subprocess.run(['git', 'merge-base', '--is-ancestor', commit, 'master'], cwd=ROOT, check=False)
    check('未合并master', merged.returncode == 1)
    result = {'task_id': HERE.name, 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'commit': commit, 'audit': selection['audit'], 'checks': checks,
              'result': 'PASS' if all(row['passed'] for row in checks) else 'FAIL'}
    target = HERE / ('postcommit-' + datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f') + '.json')
    target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n')
    print(json.dumps({'result': result['result'], 'commit': commit, 'checks': len(checks),
                      'failures': [row for row in checks if not row['passed']],
                      'report': str(target.relative_to(ROOT))}, ensure_ascii=False, indent=2))
    return 0 if result['result'] == 'PASS' else 1


if __name__ == '__main__':
    raise SystemExit(main())
